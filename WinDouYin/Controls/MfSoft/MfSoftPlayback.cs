using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Microsoft.UI.Dispatching;
using Windows.Media.Playback;
using WinDouYin.Memory;

namespace WinDouYin.Controls.MfSoft;

/// <summary>
/// 第三套播放后端：MF Source Reader 纯 CPU 解码 + 自做 NV12→BGRA。
///
/// 与 <see cref="VlcPlayback"/> 的公共面逐项对齐，<see cref="StagePlayer"/> 三态化后
/// 业务侧那 35 处 PlaybackSession 一行都不用改。
///
/// **软解的原理只有一句**：不给 Source Reader 设 MF_SOURCE_READER_D3D_MANAGER，
/// 解码器拿不到 D3D 设备，只能把帧解到系统内存。不需要任何"关硬解"的 flag。
/// 输出类型钉成 NV12（不是 RGB32），色度转换由 <see cref="Nv12Converter"/> 自己做，
/// 省掉 XVP 那条 110MB 的 RGB32 输出队列。
///
/// 数据入口优先用装载链已经建好的 <c>HttpRangeStream</c>（自带 UA/Referer、已 PrimeAsync、
/// 命中 MediaCache），由 <see cref="ManagedIStream"/> 包成 COM IStream 交给 MF；
/// 没传流时才退回本地文件或无鉴权 URL。
///
/// 线程模型：一条工作线程独占 IMFSourceReader（COM 对象不做跨线程封送），
/// 所有对外事件与 DrawFrame 都 Post 回 UI 线程。帧缓冲 3 块轮转，UI 画完归还，
/// 不每帧 new 8MB 数组冲 LOH。
///
/// 音频：Source Reader 把音频流输出钉成 16-bit PCM（默认是压缩 AAC），交给 Win32 waveOut；
/// waveOutGetPosition 返回「已播放字节数」，拿它当呈现钟，视频按这个钟走，A/V 同步不用另写。
///
/// **当前边界（实验档）**：
///   · 有音频时倍速不生效（呈现钟按真实播放速度走，waveOut 不做重采样）。
///   · 音频格式目前只验过 AAC → 44.1kHz / 立体声 / 16bit PCM；其它源自动按声道与采样率开设备。
///   · seek 只到关键帧（SetCurrentPosition 官方就不保证精确），目标前的帧由播放器丢弃。
///   · 播放中换分辨率：宏块对齐补齐只换 stride；真换分辨率会重新协商 NV12 并重建帧池/位图。
/// </summary>
/// <remarks>投影派生类必须 partial：CsWinRT 的裁剪/AOT 生成器要往里写接口实现（CsWinRT1028）。</remarks>
public sealed partial class MfSoftPlayback : IDisposable
{
    private const int FramePoolSize = 3;
    private const uint TicksPerSecond = 10_000_000;

    private readonly DispatcherQueue _ui;
    private readonly object _gate = new();
    private readonly ConcurrentBag<byte[]> _freeFrames = new();

    /// <summary>帧池当前记在治理器账上的字节数（三根整帧）。换尺寸/重开时要按它做差。</summary>
    private long _frameBytes;

    private Thread? _thread;
    private RunToken? _token;
    private volatile bool _paused;

    /// <summary>
    /// 每次 Open 换一枚停止标志。用单一 bool 会有竞态：快速换台时新线程把它设回 false，
    /// 旧线程（可能卡在网络 ReadSample 上）醒过来会以为自己还活着，继续往旧 reader 里读。
    /// </summary>
    private sealed class RunToken
    {
        public volatile bool Stop;
    }
    private double _pendingSeek = double.NaN;   // 用 Interlocked.Exchange 原子「取走」
    private double _discardBefore;              // seek 后丢掉目标位置之前的帧，不快进追赶
    private double _rate = 1.0;                 // volatile 不能修饰 double，用 Volatile.Read/Write
    private double _volume = 1.0;
    private volatile MediaPlaybackState _state = MediaPlaybackState.None;

    private VlcFramePresenter? _sink;
    private WaveOutAudio? _audio;
    private int _width;
    private int _height;
    /// <summary>当前这一版画帧所需的字节数。UI 回调归还帧缓冲时要按它过滤旧尺寸的数组。</summary>
    private volatile int _frameLength;
    private double _durationSeconds;
    private double _positionSeconds;
    private long _clockWall;
    private double _clockMedia;
    private int _frameSeq;
    private bool _disposed;

    public MfSoftPlayback(DispatcherQueue ui)
    {
        _ui = ui;
        ManagedIStream.Diagnostic = MfLog.Write;
    }

    // ===== 对外面：逐项对齐 VlcPlayback =====

    public event Action? Opened;
    public event Action? FirstFrame;
    public event Action<string>? Failed;
    public event Action? Ended;
    public event Action? StateChanged;

    public bool IsReady => _thread is not null;

    public bool HasSource => _thread is not null;

    public MediaPlaybackState State => _state;

    public TimeSpan Position
    {
        get => TimeSpan.FromSeconds(CurrentMediaSeconds());
        set => Seek(value);
    }

    public TimeSpan Duration => TimeSpan.FromSeconds(_durationSeconds);

    public double Rate
    {
        get => Volatile.Read(ref _rate);
        set
        {
            double next = value > 0 ? value : 1.0;
            double at = CurrentMediaSeconds();
            Volatile.Write(ref _rate, next);
            ResetClock(at);
        }
    }

    public double Volume
    {
        set
        {
            double next = Math.Clamp(value, 0, 1);
            if (Math.Abs(_volume - next) > 0.001)
            {
                MfLog.Write($"mfsoft: 音量设 {next:F2}（音频{(Volatile.Read(ref _audio) is { IsOpen: true } ? "已开" : "未开")}）");
            }

            _volume = next;
            WaveOutAudio? audio = _audio;
            if (audio is { IsOpen: true })
            {
                audio.Volume = next;
            }
        }
    }

    public uint VideoWidth => (uint)Math.Max(_width, 0);

    public uint VideoHeight => (uint)Math.Max(_height, 0);

    public bool CanSeek => _durationSeconds > 0;

    /// <summary>调试/回归用：本条源已交给 waveOut 的 PCM 字节数（0 = 没音轨或没送出去）。</summary>
    internal long AudioBytesWritten => _audio?.BytesWritten ?? 0;

    /// <summary>没有需要后台预热的东西：MFStartup 是毫秒级，工作线程里做即可。</summary>
    public System.Threading.Tasks.Task EnsureAsync() => System.Threading.Tasks.Task.CompletedTask;

    public void AttachSink(VlcFramePresenter? sink)
    {
        _sink = sink;
        if (sink is null)
        {
            return;
        }

        if (_width > 0 && _height > 0)
        {
            sink.SetFrameSize(_width, _height);
        }
    }

    /// <param name="url">地址或本地文件路径；传了流时它只用于日志。</param>
    /// <param name="startSeconds">起播位置。</param>
    /// <param name="rangeStream">装载链建好的 HttpRangeStream；由本后端借用它，不负责 Dispose。</param>
    public void Open(string url, double startSeconds = 0, Stream? rangeStream = null)
    {
        Thread? previous = StopThreadCore();
        RunToken token = new();

        lock (_gate)
        {
            _token = token;
            _paused = false;
            Interlocked.Exchange(ref _pendingSeek, double.NaN);
            Volatile.Write(ref _discardBefore, Math.Max(startSeconds, 0));
            _positionSeconds = Math.Max(startSeconds, 0);
            _durationSeconds = 0;
            _width = 0;
            _height = 0;
            _frameLength = 0;
            _frameSeq = 0;
            _freeFrames.Clear();
            ReaccountFramePoolLocked(0);
            _state = MediaPlaybackState.Opening;
            ResetClock(_positionSeconds);

            // 旧线程的收尾放到新线程里等，不占 UI；它自己的 finally 会释放上一套 COM 对象，
            // 之后本线程才碰新的 Range 流，避免两条管线同时读同一个 Stream。
            _thread = new Thread(() => DecodeLoop(url, startSeconds, rangeStream, token, previous))
            {
                IsBackground = true,
                Name = "MfSoftDecode",
            };
            _thread.Start();
        }

        Post(StateChanged);
    }

    public void Play()
    {
        if (_paused)
        {
            lock (_gate)
            {
                _paused = false;
                ResetClock(_positionSeconds);
                _state = MediaPlaybackState.Playing;
            }

            _audio?.Resume();
            Post(StateChanged);
        }
    }

    public void Pause()
    {
        if (_paused)
        {
            return;
        }

        lock (_gate)
        {
            _positionSeconds = CurrentMediaSeconds();
            _paused = true;
            _state = MediaPlaybackState.Paused;
        }

        _audio?.Pause();
        Post(StateChanged);
    }

    public void Stop() => CloseCore();

    public void Close() => CloseCore();

    /// <summary>
    /// 关掉这条软解链：停线程 + 把帧池松掉并在账上归零。
    /// 只停线程不清帧池的话，三根整帧（4K 100MB）会一直被 <see cref="_freeFrames"/> 引用着，
    /// 舞台已经拆了、账还挂着，治理器会以为还有 100MB 不可回收的 anon。
    /// </summary>
    private void CloseCore()
    {
        StopThread();

        lock (_gate)
        {
            _freeFrames.Clear();
            _frameLength = 0;
            ReaccountFramePoolLocked(0);
        }
    }

    public void Seek(TimeSpan value)
    {
        double target = Math.Max(value.TotalSeconds, 0);
        if (_durationSeconds > 0)
        {
            target = Math.Min(target, _durationSeconds);
        }

        Interlocked.Exchange(ref _pendingSeek, target);
        Volatile.Write(ref _discardBefore, target);
        _positionSeconds = target;
        // 播放钟必须一起拨过去；有音频时同步把在途 PCM 丢掉、重设呈现钟基准。
        ResetClock(target);
        _audio?.Reset(target);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CloseCore();
    }

    // ===== 播放钟 =====

    private void ResetClock(double mediaSeconds)
    {
        _clockWall = Stopwatch.GetTimestamp();
        _clockMedia = mediaSeconds;
    }

    private double CurrentMediaSeconds()
    {
        if (_paused)
        {
            return _positionSeconds;
        }

        // 有音频时以 waveOut 的「已播放字节」当呈现钟，视频跟着它走，A/V 天然同步；
        // 无声视频才回退到 Stopwatch 自走钟。
        WaveOutAudio? audio = _audio;
        if (audio is { IsOpen: true })
        {
            double played = audio.MediaSeconds;
            _positionSeconds = played;
            return played;
        }

        double elapsed = Stopwatch.GetElapsedTime(_clockWall).TotalSeconds;
        double now = _clockMedia + elapsed * Volatile.Read(ref _rate);
        _positionSeconds = now;
        return now;
    }

    // ===== 解码线程 =====

    private void StopThread()
    {
        StopThreadCore();
        Post(StateChanged);
    }

    /// <summary>只发停止信号并返回旧线程，不在这里 Join（UI 线程不能被网络读卡住）。</summary>
    private Thread? StopThreadCore()
    {
        lock (_gate)
        {
            if (_token is not null)
            {
                _token.Stop = true;
            }

            Thread? t = _thread;
            _thread = null;
            _state = MediaPlaybackState.None;
            WaveOutAudio? audio = _audio;
            _audio = null;
            audio?.Dispose();   // 立刻停声，不等解码线程收尾（Dispose 幂等）
            return t;
        }
    }

    private unsafe void DecodeLoop(
        string url, double startSeconds, Stream? rangeStream, RunToken token, Thread? previous)
    {
        // 等上一条管线彻底收干净（它自己的 finally 会 Release IStream / IMFByteStream，
        // 那时才会松开对上一条 HttpRangeStream 的 GCHandle）。最多等 2 秒。
        if (previous is { IsAlive: true })
        {
            previous.Join(2000);
        }

        if (token.Stop)
        {
            return;
        }

        int co = MfNative.CoInitializeEx(0, MfNative.CoInitMultithreaded);
        if (co < 0 && co != 1)   // 1 = S_FALSE，已在别的模式初始化过，照样能用
        {
            ReportFailure(token, $"CoInitializeEx 失败 {MfNative.HResult(co)}");
            return;
        }

        nint istream = 0, byteStream = 0, attributes = 0, reader = 0, targetType = 0, currentType = 0;
        WaveOutAudio? audio = null;
        try
        {
            MfNative.EnsureStarted();
            if (MfNative.MFCreateAttributes(out attributes, 4) < 0)
            {
                ReportFailure(token, "MFCreateAttributes 失败");
                return;
            }

            // 注意：**不设** MF_SOURCE_READER_D3D_MANAGER —— 这一句"什么都不做"就是纯软解。
            // 也不设 ENABLE_ADVANCED_VIDEO_PROCESSING，免得插 XVP 又建一条 RGB32 队列。
            int hr = CreateReader(url, rangeStream, attributes, ref istream, ref byteStream, out reader);
            if (hr < 0)
            {
                ReportFailure(token, $"建 SourceReader 失败 {MfNative.HResult(hr)} · {Describe(url, rangeStream)}");
                return;
            }

            // ReadSample(ANY_STREAM) 报回的是 0 起始的具体流索引，先把音视频认出来
            (uint videoStream, int audioIndex) = FindStreams(reader);
            MfNative.SetStreamSelection(reader, MfNative.AllStreams, false);
            MfNative.SetStreamSelection(reader, videoStream, true);
            if (audioIndex >= 0)
            {
                MfNative.SetStreamSelection(reader, (uint)audioIndex, true);
            }

            MfLog.Write("mfsoft: 数据入口 " + Describe(url, rangeStream));

            if (!ConfigureNv12(reader, videoStream, ref targetType, ref currentType,
                    out int width, out int height, out int stride,
                    out YuvMatrix matrix, out bool fullRange))
            {
                ReportFailure(token, "设 NV12 输出类型失败（这条流系统里可能没有解码器）");
                return;
            }

            if (audioIndex >= 0
                && ConfigurePcm(reader, (uint)audioIndex, out uint channels, out uint sampleRate))
            {
                var candidate = new WaveOutAudio();
                if (candidate.Open(channels, sampleRate, Math.Max(startSeconds, 0)))
                {
                    audio = candidate;
                    audio.Volume = _volume;
                    lock (_gate)
                    {
                        _audio = audio;
                    }
                }
                else
                {
                    candidate.Dispose();
                    MfLog.Write("mfsoft: waveOut 打开失败，本次静音播放");
                }
            }
            else
            {
                MfLog.Write(audioIndex >= 0
                    ? "mfsoft: 音频输出类型设 PCM 失败，本次静音播放"
                    : "mfsoft: 这条源没有音轨，按无声处理");
            }

            _width = width;
            _height = height;
            long durationTicks = MfNative.GetDuration(reader);
            _durationSeconds = durationTicks > 0 ? durationTicks / (double)TicksPerSecond : 0;

            if (startSeconds > 0.01)
            {
                MfNative.SetCurrentPosition(reader, (long)(startSeconds * TicksPerSecond));
                MfNative.Flush(reader, MfNative.AllStreams);
                ResetClock(startSeconds);
            }

            Post(() =>
            {
                _sink?.SetFrameSize(width, height);
                Opened?.Invoke();
            });

            PrepareFramePool(width, height, token);
            ReadLoop(reader, videoStream, audio is not null ? (uint)audioIndex : uint.MaxValue, audio,
                ref targetType, ref currentType,
                width, height, stride, matrix, fullRange, token);
        }
        catch (Exception ex)
        {
            ReportFailure(token, "解码线程异常 " + ex.GetType().Name + " " + ex.Message);
        }
        finally
        {
            audio?.Drain(400);   // 把队列里最后一点音频播完，别在结尾 abrupt 掐掉
            audio?.Dispose();
            lock (_gate)
            {
                if (ReferenceEquals(_audio, audio))
                {
                    _audio = null;
                }
            }

            Release(ref currentType);
            Release(ref targetType);
            Release(ref reader);
            Release(ref byteStream);
            Release(ref istream);
            Release(ref attributes);
            if (co >= 0)
            {
                MfNative.CoUninitialize();
            }
        }
    }

    private static string Describe(string url, Stream? rangeStream) =>
        rangeStream is not null
            ? "Range 流桥接（IStream）"
            : url.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? "裸 URL 未带 UA/Referer，抖音 CDN 大概率 403（应传 Range 流）"
                : "本地文件";

    /// <summary>
    /// 三种入口按优先级：① 装载链给的 Range 流（自带 UA/Referer，走 ManagedIStream 桥）；
    /// ② 本地文件（SHCreateStreamOnFileEx）；③ 裸 http（无鉴权，只给公开 URL 用）。
    /// </summary>
    private static int CreateReader(
        string url, Stream? rangeStream, nint attributes,
        ref nint istream, ref nint byteStream, out nint reader)
    {
        reader = 0;
        int hr;
        if (rangeStream is not null)
        {
            istream = ManagedIStream.Create(rangeStream);
            hr = MfNative.MFCreateMFByteStreamOnStream(istream, out byteStream);
            if (hr < 0)
            {
                return hr;
            }

            return MfNative.MFCreateSourceReaderFromByteStream(byteStream, attributes, out reader);
        }

        if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return MfNative.MFCreateSourceReaderFromURL(url, attributes, out reader);
        }

        string path = url;
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.IsFile)
        {
            path = uri.LocalPath;
        }

        hr = MfNative.SHCreateStreamOnFileEx(
            Path.GetFullPath(path), MfNative.StgmRead | MfNative.StgmShareDenyWrite, 0, false, 0, out istream);
        if (hr < 0)
        {
            return hr;
        }

        hr = MfNative.MFCreateMFByteStreamOnStream(istream, out byteStream);
        if (hr < 0)
        {
            return hr;
        }

        return MfNative.MFCreateSourceReaderFromByteStream(byteStream, attributes, out reader);
    }

    private static unsafe bool ConfigureNv12(
        nint reader, uint videoStream, ref nint targetType, ref nint currentType,
        out int width, out int height, out int stride,
        out YuvMatrix matrix, out bool fullRange)
    {
        width = height = stride = 0;
        matrix = YuvMatrix.Bt709;
        fullRange = false;

        // 播放中真换分辨率会再调一次本方法：先把上一套媒体类型对象放掉，别漏 COM 引用
        Release(ref currentType);
        Release(ref targetType);

        // 半成品媒体类型（只给 major+subtype）在本机会被拒：可靠写法是
        // GetNativeMediaType 取原生类型 → CopyAllItems 克隆 → 只把 subtype 改成 NV12。
        if (MfNative.GetNativeMediaType(reader, videoStream, 0, out nint native) < 0)
        {
            return false;
        }

        if (MfNative.MFCreateMediaType(out targetType) < 0)
        {
            MfNative.Release(native);
            return false;
        }

        MfNative.CopyAllItems(native, targetType);
        MfNative.Release(native);

        Guid subKey = MfNative.SubTypeKey;
        Guid nv12 = MfNative.VideoFormatNv12;
        MfNative.SetGuid(targetType, ref subKey, ref nv12);
        if (MfNative.SetCurrentMediaType(reader, videoStream, targetType) < 0)
        {
            return false;
        }

        if (MfNative.GetCurrentMediaType(reader, videoStream, out currentType) < 0)
        {
            return false;
        }

        Guid sizeKey = MfNative.FrameSizeKey;
        MfNative.GetUint64(currentType, ref sizeKey, out ulong packed);
        width = (int)(packed >> 32);
        height = (int)(packed & 0xFFFFFFFF);

        Guid strideKey = MfNative.DefaultStrideKey;
        if (MfNative.GetUint32(currentType, ref strideKey, out uint strideRaw) >= 0 && strideRaw > 0)
        {
            stride = (int)strideRaw;
        }

        if (stride <= 0)
        {
            stride = width;   // NV12 的 stride 是 Y 平面行宽，不是 4 字节/像素
        }

        Guid matrixKey = MfNative.YuvMatrixKey;
        if (MfNative.GetUint32(currentType, ref matrixKey, out uint matrixRaw) >= 0
            && matrixRaw == (uint)YuvMatrix.Bt601)
        {
            matrix = YuvMatrix.Bt601;
        }

        Guid rangeKey = MfNative.NominalRangeKey;
        if (MfNative.GetUint32(currentType, ref rangeKey, out uint rangeRaw) >= 0)
        {
            fullRange = rangeRaw == 1;   // MFNominalRange_0_255
        }

        MfLog.Write($"mfsoft: NV12 {width}x{height} stride={stride} matrix={matrix} range={(fullRange ? "full" : "limited")}");
        return width > 0 && height > 0 && width % 2 == 0 && height % 2 == 0;
    }

    /// <summary>
    /// 认出音视频的具体流索引。ReadSample(ANY_STREAM) 报回的是 0 起始索引，
    /// 不能用 FIRST_VIDEO_STREAM / FIRST_AUDIO_STREAM 这两个 0xFFFFFFFx 常量去比。
    /// 探测不到视频时保留特殊常量（只走视频的旧路径），探测不到音频就按无声处理。
    /// </summary>
    private static (uint Video, int Audio) FindStreams(nint reader)
    {
        uint video = MfNative.FirstVideoStream;
        int audio = -1;
        Guid majorKey = MfNative.MajorTypeKey;
        for (uint i = 0; i < 8; i++)
        {
            if (MfNative.GetCurrentMediaType(reader, i, out nint type) < 0 || type == 0)
            {
                break;
            }

            MfNative.GetGuid(type, ref majorKey, out Guid major);
            MfNative.Release(type);
            if (major == MfNative.MediaTypeAudio && audio < 0)
            {
                audio = (int)i;
            }
            else if (major == MfNative.MediaTypeVideo && video == MfNative.FirstVideoStream)
            {
                video = i;
            }
        }

        return (video, audio);
    }

    /// <summary>
    /// 把音频流输出类型钉成 16-bit PCM。Source Reader 默认给的是压缩 AAC
    /// （实测 1.37s 才 22KB，改成 PCM 后是 245760 字节，正好 1.39s×44100×4），
    /// waveOut 只吃未压缩 PCM。
    /// </summary>
    private static bool ConfigurePcm(nint reader, uint stream, out uint channels, out uint sampleRate)
    {
        channels = sampleRate = 0;
        nint native = 0, target = 0;
        try
        {
            if (MfNative.GetNativeMediaType(reader, stream, 0, out native) < 0
                || MfNative.MFCreateMediaType(out target) < 0)
            {
                return false;
            }

            MfNative.CopyAllItems(native, target);
            Guid majorKey = MfNative.MajorTypeKey;
            Guid audio = MfNative.MediaTypeAudio;
            Guid subKey = MfNative.SubTypeKey;
            Guid pcm = MfNative.AudioFormatPcm;
            MfNative.SetGuid(target, ref majorKey, ref audio);
            MfNative.SetGuid(target, ref subKey, ref pcm);

            Guid chKey = MfNative.AudioNumChannelsKey;
            Guid rateKey = MfNative.AudioSamplesPerSecondKey;
            MfNative.GetUint32(target, ref chKey, out channels);
            MfNative.GetUint32(target, ref rateKey, out sampleRate);
            channels = channels is 1 or 2 ? channels : 2;
            sampleRate = sampleRate is >= 8000 and <= 192000 ? sampleRate : 44100;

            Guid bitsKey = MfNative.AudioBitsPerSampleKey;
            Guid blockKey = MfNative.AudioBlockAlignmentKey;
            Guid avgKey = MfNative.AudioAvgBytesPerSecondKey;
            uint block = channels * 2u;
            MfNative.SetUint32(target, ref chKey, channels);
            MfNative.SetUint32(target, ref rateKey, sampleRate);
            MfNative.SetUint32(target, ref bitsKey, 16);
            MfNative.SetUint32(target, ref blockKey, block);
            MfNative.SetUint32(target, ref avgKey, sampleRate * block);

            return MfNative.SetCurrentMediaType(reader, stream, target) >= 0;
        }
        finally
        {
            Release(ref target);
            Release(ref native);
        }
    }

    private void PrepareFramePool(int width, int height, RunToken token)
    {        if (token.Stop)
        {
            return;   // 已被下一次 Open 取代，别把旧尺寸的数组塞进新池
        }

        RebuildFramePool(width, height);
    }

    /// <summary>
    /// 按新尺寸重建帧池、帧出口与对外尺寸。首帧装载和播放中真换分辨率都走这里。
    /// 旧尺寸的帧缓冲不主动回收：UI 回调归还时会用新的 <see cref="_frameLength"/> 过滤掉它们。
    /// </summary>
    internal void RebuildFramePool(int width, int height)
    {
        int length = width * height * 4;
        lock (_gate)
        {
            _freeFrames.Clear();
            _frameLength = length;
            _width = width;
            _height = height;
            for (int i = 0; i < FramePoolSize; i++)
            {
                _freeFrames.Add(new byte[length]);
            }

            ReaccountFramePoolLocked((long)FramePoolSize * length);
        }

        // SetFrameSize 碰的是 WriteableBitmap，必须在 UI 线程
        Post(() => _sink?.SetFrameSize(width, height));
        MfLog.Write($"mfsoft: 帧池重建 {width}x{height} · 每帧 {length / 1024}KB");
    }

    /// <summary>
    /// 帧池记账。软解的内存大头就是这三根（4K 每帧 33MB，三帧 100MB），而且它<b>不可回收</b>——
    /// 下一帧就要用。所以只记不回收：账准了，治理器才知道该从缓存那边让出多少。
    /// 换尺寸/重开时按差值记，别让已经不存在的帧永远挂在账上。
    /// </summary>
    private void ReaccountFramePoolLocked(long newBytes)
    {
        long old = _frameBytes;
        _frameBytes = newBytes;
        if (newBytes == old)
        {
            return;
        }

        if (newBytes > old)
        {
            MemoryGovernor.Charge(MemoryZone.Stage, newBytes - old);
        }
        else
        {
            MemoryGovernor.Release(MemoryZone.Stage, old - newBytes);
        }
    }

    private unsafe void ReadLoop(
        nint reader, uint videoStream, uint audioStream, WaveOutAudio? audio,
        ref nint targetType, ref nint currentType,
        int width, int height, int stride, YuvMatrix matrix, bool fullRange, RunToken token)
    {
        // 这些参数在播放中真换分辨率时会被重新赋值；每次投递上屏都把自己的尺寸复制一份，
        // 免得旧回调读到新尺寸、拿旧数组配新尺寸去画。
        int rebuilds = 0;
        int audioDrops = 0;
        bool reportedPadding = false;
        bool reportedAudio = false;
        // 归还时按「当前这一版」的长度过滤：上一次 Open 的 UI 回调晚到时，
        // 不能把旧尺寸的数组放进新池（TryTake 那边还有一道同样的检查）。
        void ReturnFrame(byte[] buffer)
        {
            if (buffer.Length == _frameLength)
            {
                _freeFrames.Add(buffer);
            }
        }

        bool first = true;
        while (!token.Stop)
        {
            if (_paused)
            {
                Thread.Sleep(20);
                continue;
            }

            // 原子取走并清空：Interlocked.Exchange(double,double) 是 .NET 自带的重载
            double seek = Interlocked.Exchange(ref _pendingSeek, double.NaN);
            if (!double.IsNaN(seek))
            {
                MfNative.SetCurrentPosition(reader, (long)(seek * TicksPerSecond));
                MfNative.Flush(reader, MfNative.AllStreams);
                ResetClock(seek);
            }

            int hr = MfNative.ReadSample(reader, MfNative.AnyStream,
                out uint actual, out uint flags, out long timestamp, out nint sample);
            if (hr < 0)
            {
                ReportFailure(token, $"ReadSample 失败 {MfNative.HResult(hr)}");
                return;
            }

            if ((flags & MfNative.ReaderFlagError) != 0)
            {
                // 0x1 是 ERROR 不是 EOS：以前把它当播完，真错误会被静默吞掉
                Release(ref sample);
                ReportFailure(token, $"Source Reader 报告流错误（flags 0x{flags:X}）");
                return;
            }

            if ((flags & MfNative.ReaderFlagEndOfStream) != 0)
            {
                Release(ref sample);
                token.Stop = true;
                lock (_gate)
                {
                    _state = MediaPlaybackState.None;
                }

                MfLog.Write("mfsoft: 流末尾");
                Post(() => Ended?.Invoke());
                Post(StateChanged);
                return;
            }

            if ((flags & MfNative.ReaderFlagCurrentMediaTypeChanged) != 0)
            {
                // 首帧以及 seek/Flush 之后都会来一发 0x20，是解码器敲定输出类型的正常通知。
                // 真机最常见的不是「换分辨率」，而是 H.264 把裁剪尺寸补齐到 16 的宏块边界：
                // 旧判据只容忍高度差，宽度或 stride 一变就报「本版未支持动态重建位图」，
                // 于是 810x576 / 1080x1920 / 1518x1080 这类视频一开播就被判播不出、直接换台。
                if (MfNative.TryGetFrameSize(reader, out int nw, out int nh, out int ns))
                {
                    if (IsAlignmentOnly(width, height, stride, nw, nh, ns))
                    {
                        // 最常见：H.264 把裁剪尺寸补齐到 16 的宏块边界。
                        // 宽高仍按裁剪尺寸画（多出来的是填充行），但 stride 必须换成新值，
                        // 否则 NV12 每行按错行宽读，画面会斜、色度会错位。
                        stride = ns;
                        if (!reportedPadding)
                        {
                            reportedPadding = true;
                            MfLog.Write($"mfsoft: 宏块对齐补齐 → {nw}x{nh}/stride {ns}，按新 stride 读帧");
                        }
                    }
                    else
                    {
                        Release(ref sample);
                        int oldW = width, oldH = height;
                        // 真换分辨率：重新协商 NV12 输出类型，重建帧池与帧出口，然后接着播。
                        // 设个上限，防止某些源反复抖动媒体类型把线程拖进死循环。
                        if (++rebuilds > 8 || !ConfigureNv12(reader, videoStream, ref targetType, ref currentType,
                                out int rw, out int rh, out int rs, out YuvMatrix rm, out bool rf)
                            || rw <= 0 || rh <= 0)
                        {
                            ReportFailure(token, $"分辨率重建失败 {oldW}x{oldH} → {nw}x{nh}/{ns}");
                            return;
                        }

                        width = rw;
                        height = rh;
                        stride = rs;
                        matrix = rm;
                        fullRange = rf;
                        RebuildFramePool(width, height);
                        MfLog.Write($"mfsoft: 分辨率重建 {oldW}x{oldH} → {width}x{height}/stride {stride}");
                        continue;
                    }
                }
            }

            if (sample == 0)
            {
                continue;   // STREAMTICK：这一刻没有样本
            }

            if (audio is not null && actual == audioStream)
            {
                // 音频样本：seek 目标之前的照丢，其余交给 waveOut。
                // 缓冲全忙时短暂等待重试，不直接丢——丢一块就是一声爆音。
                double audioAt = timestamp / (double)TicksPerSecond;
                if (audioAt >= Volatile.Read(ref _discardBefore) - 0.001)
                {
                    if (MfNative.ConvertToContiguousBuffer(sample, out nint audioBuffer) >= 0
                        && audioBuffer != 0)
                    {
                        if (MfNative.Lock(audioBuffer, out nint pcm, out _, out uint pcmLength) >= 0)
                        {
                            bool delivered = false;
                            for (int retry = 0; retry < 40 && !token.Stop; retry++)
                            {
                                if (audio.Write(pcm, pcmLength))
                                {
                                    delivered = true;
                                    if (!reportedAudio)
                                    {
                                        reportedAudio = true;
                                        MfLog.Write($"mfsoft: 音频已送 {audio.BytesWritten} 字节 PCM · 呈现钟 {audio.MediaSeconds:F2}s");
                                    }

                                    break;
                                }

                                Thread.Sleep(5);
                            }

                            if (!delivered && ++audioDrops % 20 == 1)
                            {
                                MfLog.Write($"mfsoft: 音频缓冲满，累计丢 {audioDrops} 块 PCM");
                            }

                            MfNative.Unlock(audioBuffer);
                        }

                        MfNative.Release(audioBuffer);
                    }
                }

                Release(ref sample);
                continue;
            }

            // SetCurrentPosition 只保证跳到「目标前最近的关键帧」，短视频常常直接回落到 0。
            // 目标之前的帧照样会被解出来，但不转换、不上屏，避免出现一段快进追赶。
            double mediaSeconds = timestamp / (double)TicksPerSecond;
            if (mediaSeconds < Volatile.Read(ref _discardBefore) - 0.001)
            {
                Release(ref sample);
                continue;
            }

            // 按样本时间戳走钟：先等到该显示的时刻，再解码转换，避免把整段视频瞬间抽干
            double wait = mediaSeconds - CurrentMediaSeconds();
            if (wait > 0.001)
            {
                Thread.Sleep((int)Math.Min(wait * 1000, 200));
            }

            if (!_freeFrames.TryTake(out byte[]? frame) || frame is null)
            {
                Release(ref sample);
                continue;   // UI 还没画完，丢这一帧，不堆积
            }

            if (frame.Length != _frameLength)
            {
                // 快速换台且前后分辨率不同时，上一次 Open 的 UI 回调可能刚把旧尺寸数组还进池。
                // 拿它当新尺寸的 dst 会让 Nv12Converter 直接写越界，必须丢掉且不归还。
                Release(ref sample);
                continue;
            }

            bool drawn = false;
            if (MfNative.ConvertToContiguousBuffer(sample, out nint buffer) >= 0 && buffer != 0)
            {
                if (MfNative.Lock(buffer, out nint pointer, out _, out uint current) >= 0)
                {
                    if (current > 0)
                    {
                        fixed (byte* dst = frame)
                        {
                            Nv12Converter.ToBgra(pointer, current, stride, width, height,
                                (nint)dst, width * 4, matrix, fullRange);
                        }

                        drawn = true;
                    }

                    MfNative.Unlock(buffer);
                }

                MfNative.Release(buffer);
            }

            MfNative.Release(sample);

            if (!drawn)
            {
                ReturnFrame(frame);
                continue;
            }

            int seq = ++_frameSeq;
            // 每帧把自己的尺寸与缓冲复制进闭包：播放中重建位图后，
            // 已投递但还没执行的旧回调不能读到新尺寸（否则旧数组 + 新尺寸会越界）
            int drawWidth = width, drawHeight = height;
            byte[] capturedFrame = frame;
            if (!_ui.TryEnqueue(() =>
                {
                    VlcFramePresenter? sink = _sink;
                    if (sink is not null && !token.Stop)
                    {
                        sink.DrawFrame(capturedFrame, drawWidth, drawHeight);
                    }

                    ReturnFrame(capturedFrame);
                }))
            {
                ReturnFrame(frame);
            }

            if (first)
            {
                first = false;
                lock (_gate)
                {
                    _state = MediaPlaybackState.Playing;
                }

                Post(() => FirstFrame?.Invoke());
                Post(StateChanged);
                MfLog.Write($"mfsoft: 首帧已出 · {width}x{height} · 帧序号 {seq}");
            }
        }
    }

    // ===== 辅助 =====

    /// <summary>
    /// 判断 <c>CURRENTMEDIATYPECHANGED</c> 报上来的尺寸是否只是 H.264 宏块对齐补齐，
    /// 而不是真的换了分辨率。真机样本：
    /// 810x576/810 → 816x576/816、1080x1920/1080 → 1088x1920/1088、
    /// 1518x1080/1518 → 1520x1088/1520。宽高各补 ≤16，stride 同步补齐。
    /// 这种情况下画面仍按裁剪尺寸画，只要把 stride 换成新值即可。
    /// </summary>
    internal static bool IsAlignmentOnly(
        int width, int height, int stride, int newWidth, int newHeight, int newStride)
    {
        if (newWidth <= 0 || newHeight <= 0 || newStride < newWidth)
        {
            return false;
        }

        return newWidth >= width && newWidth - width <= 16
            && newHeight >= height && newHeight - height <= 16
            && newStride >= stride && newStride - stride <= 16;
    }

    private void ReportFailure(RunToken token, string detail)
    {
        MfLog.Write("mfsoft: " + detail);
        token.Stop = true;
        lock (_gate)
        {
            _state = MediaPlaybackState.None;
        }

        Post(() => Failed?.Invoke(detail));
        Post(StateChanged);
    }

    private static void Release(ref nint instance)
    {
        if (instance != 0)
        {
            MfNative.Release(instance);
            instance = 0;
        }
    }

    private void Post(Action? handler)
    {
        if (handler is null || _disposed)
        {
            return;
        }

        _ui.TryEnqueue(() => handler());
    }
}
