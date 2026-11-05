using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Microsoft.UI.Dispatching;
using Windows.Media.Playback;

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
/// 线程模型：一条工作线程独占 IMFSourceReader（COM 对象不做跨线程封送），
/// 所有对外事件与 DrawFrame 都 Post 回 UI 线程。帧缓冲 3 块轮转，UI 画完归还，
/// 不每帧 new 8MB 数组冲 LOH。
///
/// **当前边界（实验档，别当正式软解用）**：
///   · 无音频输出。音频要走 MFCreateAudioRenderer + SAR 呈现钟，尚未接。
///   · 网络流走 MFCreateSourceReaderFromURL，带不了 UA/Referer，抖音 CDN 会 403；
///     正式接入要走 CreateStreamOverRandomAccessStream 把自家 HttpRangeStream 桥成 IStream。
///   · seek 只到关键帧（SetCurrentPosition 官方就不保证精确），之后由时间戳走钟自然对齐。
/// </summary>
/// <remarks>投影派生类必须 partial：CsWinRT 的裁剪/AOT 生成器要往里写接口实现（CsWinRT1028）。</remarks>
public sealed partial class MfSoftPlayback : IDisposable
{
    private const int FramePoolSize = 3;
    private const uint TicksPerSecond = 10_000_000;

    private readonly DispatcherQueue _ui;
    private readonly object _gate = new();
    private readonly ConcurrentBag<byte[]> _freeFrames = new();

    private Thread? _thread;
    private volatile bool _stop;
    private volatile bool _paused;
    private double _pendingSeek = double.NaN;   // 用 Interlocked.Exchange 原子「取走」
    private double _discardBefore;              // seek 后丢掉目标位置之前的帧，不快进追赶
    private double _rate = 1.0;                 // volatile 不能修饰 double，用 Volatile.Read/Write
    private double _volume = 1.0;
    private volatile MediaPlaybackState _state = MediaPlaybackState.None;

    private VlcFramePresenter? _sink;
    private int _width;
    private int _height;
    private double _durationSeconds;
    private double _positionSeconds;
    private long _clockWall;
    private double _clockMedia;
    private int _frameSeq;
    private bool _reportedNoAudio;
    private bool _disposed;

    public MfSoftPlayback(DispatcherQueue ui)
    {
        _ui = ui;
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
            _volume = Math.Clamp(value, 0, 1);
            if (!_reportedNoAudio)
            {
                _reportedNoAudio = true;
                MfLog.Write("mfsoft: 实验后端当前无音频输出（SAR 未接），音量只记账");
            }
        }
    }

    public uint VideoWidth => (uint)Math.Max(_width, 0);

    public uint VideoHeight => (uint)Math.Max(_height, 0);

    public bool CanSeek => _durationSeconds > 0;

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

    public void Open(string url, double startSeconds = 0)
    {
        StopThread();

        lock (_gate)
        {
            _stop = false;
            _paused = false;
            Interlocked.Exchange(ref _pendingSeek, double.NaN);
            Volatile.Write(ref _discardBefore, Math.Max(startSeconds, 0));
            _positionSeconds = Math.Max(startSeconds, 0);
            _durationSeconds = 0;
            _width = 0;
            _height = 0;
            _frameSeq = 0;
            _freeFrames.Clear();
            _state = MediaPlaybackState.Opening;
            ResetClock(_positionSeconds);

            _thread = new Thread(() => DecodeLoop(url, startSeconds))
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

        Post(StateChanged);
    }

    public void Stop() => StopThread();

    public void Close() => StopThread();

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
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopThread();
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

        double elapsed = Stopwatch.GetElapsedTime(_clockWall).TotalSeconds;
        double now = _clockMedia + elapsed * Volatile.Read(ref _rate);
        _positionSeconds = now;
        return now;
    }

    // ===== 解码线程 =====

    private void StopThread()
    {
        Thread? t;
        lock (_gate)
        {
            t = _thread;
            _thread = null;
            _stop = true;
            _state = MediaPlaybackState.None;
        }

        if (t is not null && t.IsAlive)
        {
            // ReadSample 可能卡在网络读上，不能无限等；线程是 background，退出后自己收干净
            t.Join(300);
        }

        Post(StateChanged);
    }

    private unsafe void DecodeLoop(string url, double startSeconds)
    {
        int co = MfNative.CoInitializeEx(0, MfNative.CoInitMultithreaded);
        if (co < 0 && co != 1)   // 1 = S_FALSE，已在别的模式初始化过，照样能用
        {
            ReportFailure($"CoInitializeEx 失败 {MfNative.HResult(co)}");
            return;
        }

        nint stream = 0, byteStream = 0, attributes = 0, reader = 0, targetType = 0, currentType = 0;
        try
        {
            MfNative.EnsureStarted();
            if (MfNative.MFCreateAttributes(out attributes, 4) < 0)
            {
                ReportFailure("MFCreateAttributes 失败");
                return;
            }

            // 注意：**不设** MF_SOURCE_READER_D3D_MANAGER —— 这一句"什么都不做"就是纯软解。
            // 也不设 ENABLE_ADVANCED_VIDEO_PROCESSING，免得插 XVP 又建一条 RGB32 队列。
            int hr = CreateReader(url, attributes, ref stream, ref byteStream, out reader);
            if (hr < 0)
            {
                ReportFailure($"建 SourceReader 失败 {MfNative.HResult(hr)} · {Describe(url)}");
                return;
            }

            MfNative.SetStreamSelection(reader, MfNative.AllStreams, false);
            MfNative.SetStreamSelection(reader, MfNative.FirstVideoStream, true);

            if (!ConfigureNv12(reader, ref targetType, ref currentType, out int width, out int height,
                    out int stride, out YuvMatrix matrix, out bool fullRange))
            {
                ReportFailure("设 NV12 输出类型失败（这条流系统里可能没有解码器）");
                return;
            }

            _width = width;
            _height = height;
            long durationTicks = MfNative.GetDuration(reader);
            _durationSeconds = durationTicks > 0 ? durationTicks / (double)TicksPerSecond : 0;

            if (startSeconds > 0.01)
            {
                MfNative.SetCurrentPosition(reader, (long)(startSeconds * TicksPerSecond));
                MfNative.Flush(reader, MfNative.FirstVideoStream);
                ResetClock(startSeconds);
            }

            Post(() =>
            {
                _sink?.SetFrameSize(width, height);
                Opened?.Invoke();
            });

            PrepareFramePool(width, height);
            ReadLoop(reader, width, height, stride, matrix, fullRange);
        }
        catch (Exception ex)
        {
            ReportFailure("解码线程异常 " + ex.GetType().Name + " " + ex.Message);
        }
        finally
        {
            Release(ref currentType);
            Release(ref targetType);
            Release(ref reader);
            Release(ref byteStream);
            Release(ref stream);
            Release(ref attributes);
            if (co >= 0)
            {
                MfNative.CoUninitialize();
            }
        }
    }

    private static string Describe(string url) =>
        url.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? "网络流未带 UA/Referer，抖音 CDN 大概率 403（正式接入要走 HttpRangeStream 桥接）"
            : "本地文件";

    private static int CreateReader(string url, nint attributes, ref nint stream, ref nint byteStream, out nint reader)
    {
        reader = 0;
        bool isHttp = url.StartsWith("http", StringComparison.OrdinalIgnoreCase);
        if (isHttp)
        {
            return MfNative.MFCreateSourceReaderFromURL(url, attributes, out reader);
        }

        string path = url;
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.IsFile)
        {
            path = uri.LocalPath;
        }

        int hr = MfNative.SHCreateStreamOnFileEx(
            Path.GetFullPath(path), MfNative.StgmRead | MfNative.StgmShareDenyWrite, 0, false, 0, out stream);
        if (hr < 0)
        {
            return hr;
        }

        hr = MfNative.MFCreateMFByteStreamOnStream(stream, out byteStream);
        if (hr < 0)
        {
            return hr;
        }

        return MfNative.MFCreateSourceReaderFromByteStream(byteStream, attributes, out reader);
    }

    private static unsafe bool ConfigureNv12(
        nint reader, ref nint targetType, ref nint currentType,
        out int width, out int height, out int stride,
        out YuvMatrix matrix, out bool fullRange)
    {
        width = height = stride = 0;
        matrix = YuvMatrix.Bt709;
        fullRange = false;

        // 半成品媒体类型（只给 major+subtype）在本机会被拒：可靠写法是
        // GetNativeMediaType 取原生类型 → CopyAllItems 克隆 → 只把 subtype 改成 NV12。
        if (MfNative.GetNativeMediaType(reader, MfNative.FirstVideoStream, 0, out nint native) < 0)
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
        if (MfNative.SetCurrentMediaType(reader, MfNative.FirstVideoStream, targetType) < 0)
        {
            return false;
        }

        if (MfNative.GetCurrentMediaType(reader, MfNative.FirstVideoStream, out currentType) < 0)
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

    private void PrepareFramePool(int width, int height)
    {
        int length = width * height * 4;
        for (int i = 0; i < FramePoolSize; i++)
        {
            _freeFrames.Add(new byte[length]);
        }
    }

    private unsafe void ReadLoop(
        nint reader, int width, int height, int stride, YuvMatrix matrix, bool fullRange)
    {
        bool first = true;
        while (!_stop)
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
                MfNative.Flush(reader, MfNative.FirstVideoStream);
                ResetClock(seek);
            }

            int hr = MfNative.ReadSample(reader, MfNative.FirstVideoStream,
                out _, out uint flags, out long timestamp, out nint sample);
            if (hr < 0)
            {
                ReportFailure($"ReadSample 失败 {MfNative.HResult(hr)}");
                return;
            }

            if ((flags & MfNative.ReaderFlagEndOfStream) != 0)
            {
                Release(ref sample);
                _stop = true;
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
                // 首帧以及 seek/Flush 之后都会来一发 0x20，是解码器敲定输出类型的正常通知，
                // 不是错误（探针里"标志位 0x20"就是它）。只有尺寸真的变了才需要重建位图。
                // 注意 H.264 会把 1080 报成 1088（宏块对齐），NV12 缓冲本来也按 16 行对齐，
                // 所以 ≤16 行的高度差不是真的换了分辨率，别误判成失败。
                if (MfNative.TryGetFrameSize(reader, out int nw, out int nh, out int ns)
                    && (nw != width || nh < height || nh - height > 16 || ns != stride))
                {
                    Release(ref sample);
                    ReportFailure($"播放中尺寸变化 {width}x{height}/{stride} → {nw}x{nh}/{ns}，本版未支持动态重建位图");
                    return;
                }
            }

            if (sample == 0)
            {
                continue;   // STREAMTICK：这一刻没有样本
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
                _freeFrames.Add(frame);
                continue;
            }

            int seq = ++_frameSeq;
            if (!_ui.TryEnqueue(() =>
                {
                    VlcFramePresenter? sink = _sink;
                    if (sink is not null && !_stop)
                    {
                        sink.DrawFrame(frame, width, height);
                    }

                    _freeFrames.Add(frame);
                }))
            {
                _freeFrames.Add(frame);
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

    private void ReportFailure(string detail)
    {
        MfLog.Write("mfsoft: " + detail);
        _stop = true;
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
