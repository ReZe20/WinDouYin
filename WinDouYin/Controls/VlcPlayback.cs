using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using LibVLCSharp.Shared;
using Microsoft.UI.Dispatching;
using Windows.Media.Playback;
using Vlc = LibVLCSharp.Shared.LibVLC;
using VlcMedia = LibVLCSharp.Shared.Media;
using VlcPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace WinDouYin.Controls;

/// <summary>
/// 全进程共享的一枚 libVLC 实例。吸收 Uno 档早先的教训：每个舞台各 new 一枚会把
/// RSS 顶到 667MB / CPU 113%，实例必须共享、随进程活到退出。
///
/// **两个档共用这一个定义**，别再各抄一份：本文件在 Uno 档也由 glob 吃进去，而
/// <c>Platform\VlcFrameHost</c> 原先自己又写了一个同名同命名空间的 VlcRuntime，直接 CS0101
/// 编不过；更麻烦的是两份参数表（连 UA 串都各写一遍）要走"那边改了这里跟着改"，迟早对不齐。
/// 现在：Windows 档的 <see cref="VlcPlayback"/> 走异步 <see cref="GetAsync"/>，Uno 档的
/// VlcFrameHost 走同步 <see cref="Get"/>，实例只有一枚。
///
/// 另吸收 WinUI3 本文档 §5 的血泪：`new LibVLC(...)` 第一次要扫 422 个插件且包里没有
/// plugins.dat，实测冷启 78 秒 / 热起 12 秒。所以这里**惰性 + 后台线程**：只有用户真的关了
/// 硬解才初始化，且绝不占 UI 线程；耗时记进 mf.log 便于真机核对。
/// </summary>
internal static class VlcRuntime
{
    // 与 WinDouYin.Douyin/Native/DouyinClient.cs 的两枚常量逐字一致：那个类在另一个程序集里
    // 是 internal，取不到。抖音 CDN 裸 UA 一律 403，
    // 那边改了这里要跟着改，否则取数还通、播放会 403。
    private const string Origin = "https://www.douyin.com/";
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/154.0.0.0 Safari/537.36 Edg/154.0.0.0";

    private static readonly object Gate = new();
    private static Task<Vlc>? _init;

    public static Task<Vlc> GetAsync()
    {
        lock (Gate)
        {
            // 上一次失败（插件目录没就位、包没落地）不把后续调用一起钉死：Uno 的 VlcFrameHost
            // 是构造里同步取的，一枚已经 faulted 的任务放在那儿，重试只会重复抛同一个旧异常。
            if (_init is null || _init.IsFaulted || _init.IsCanceled)
            {
                _init = Task.Run(Create);
            }

            return _init;
        }
    }

    /// <summary>
    /// 同步档：Uno 的 VlcFrameHost 在构造里就要一枚实例（那一版原本就是同步 new 出来的）。
    /// 初始化仍在后台线程跑，这里只是等它 —— 不要从 UI 线程的热路径调它。
    /// </summary>
    public static Vlc Get() => GetAsync().GetAwaiter().GetResult();

    private static Vlc Create()
    {
#if !HAS_UNO
        // 只有 VideoLAN.LibVLC.Windows 这枚包需要指路（libvlc\win-x64\libvlc.dll）；
        // desktop 档（Linux/macOS）由系统装好的 libvlc 走 LibVLCSharp 默认探测，多调这一发反而抛。
        Core.Initialize();
#endif
        var sw = Stopwatch.StartNew();
        Vlc vlc = new(Arguments());
        MfLog.Write($"vlc[core]: 共享实例已建 · 耗时 {sw.ElapsedMilliseconds}ms · 后台线程");
        return vlc;
    }

    /// <summary>
    /// 参数只能走 libvlc_new 的 argv：WinUI3 旧档实测过，含空格的 UA/Referer 若用
    /// media.AddOption 会被按空格切开，CDN 收到残缺 UA 直接 403；Uno 档也确认 vlcrc 在这条路上不吃。
    /// </summary>
    private static string[] Arguments()
    {
        // 默认强制软解。WDY_VLC_HW=any|d3d11va|dxva2 可现场切档做对照。
        // Uno 档历史上用的是 WDY_HW（vaapi|vdpau|any|none），合并后两个名字都认，
        // 免得照旧文档设了 WDY_HW 却发现不起作用。
        string hw = Environment.GetEnvironmentVariable("WDY_VLC_HW")
            ?? Environment.GetEnvironmentVariable("WDY_HW")
            ?? "none";
        List<string> args =
        [
            $"--avcodec-hw={hw}",
            "--no-video-title-show",
            "--no-osd",
            "--no-media-library",
            "--no-interact",
            "--network-caching=1200",
            "--live-caching=1200",
            "--file-caching=1200",
            "--http-user-agent=" + UserAgent,
            "--http-referrer=" + Origin,
        ];

        if (Environment.GetEnvironmentVariable("WDY_VLC_VERBOSE") is { Length: > 0 } verbosity)
        {
            args.Add("--verbose=" + verbosity);
        }

        // 软解线程数默认 4：VLC 不指定时按核数开，每线程一套帧池。§42 实测同一条
        // 1080p HEVC，默认线程私有内存 334MB、4 线程 261MB（-22%），帧数一模一样；
        // 2 线程还能到 237MB，但 4K/高码率余量太小，不作默认。WDY_VLC_THREADS=0 恢复自动。
        string threads = Environment.GetEnvironmentVariable("WDY_VLC_THREADS") ?? "4";
        if (threads != "0")
        {
            args.Add("--avcodec-threads=" + threads);
        }

        // 真机排查软解无声时现场切音频输出模块：wasapi / mmdevice / directsound / waveout。
        // 默认不指定，交给 VLC 自动选（包里 audio_output 这几枚插件都在）。
        if (Environment.GetEnvironmentVariable("WDY_VLC_AOUT") is { Length: > 0 } aout)
        {
            args.Add("--aout=" + aout);
        }

        return [.. args];
    }
}

/// <summary>
/// 「不用显卡硬解」时的真软解播放核：libVLC（--avcodec-hw=none）+ vmem 回调拿系统内存 BGRA 帧，
/// 交给 <see cref="VlcFramePresenter"/> 画到 XAML Image。音频由 libVLC 自己出，不与 MF 双开一路流。
///
/// 与 §36 那条 frame server 路的本质区别：那条只是换呈现、MF 内部照样 DXVA；这条连解码器都换了，
/// 所以任务管理器的 Video Decode 引擎才会真正归零。
///
/// 五枚 vmem 委托必须用字段钉住（Uno 档实测：委托被 GC 收走后 VLC 回调到已释放的桩，随机崩溃）。
/// 帧回调在解码线程，上屏一律排到 UI 线程并用 _pending 合并（队列里最多挂一发，忙时直接丢帧）。
/// </summary>
/// <remarks>投影分析器要求 partial：CsWinRT1028，与 §36 的 SoftwareFramePresenter 同口径。</remarks>
public sealed partial class VlcPlayback : IDisposable
{
    /// <summary>日志用的实例编号：主舞台与幕外候场各建一枚，共用一个 LibVLC 实例，日志混在一起分不清是谁。</summary>
    private static int _nextId;
    private readonly int _id = Interlocked.Increment(ref _nextId);

    /// <summary>RV32：VLC 的 32 位「平台字节序 RGBA」，小端上落进内存就是 B,G,R,A，正好是 WriteableBitmap 的 BGRA。</summary>
    private const uint FourccRv32 = 'R' | ('V' << 8) | ('3' << 16) | ('2' << 24);

    private readonly DispatcherQueue _ui;
    private readonly object _gate = new();

    // 五枚委托钉成字段，理由见类注释
    private readonly VlcPlayer.LibVLCVideoLockCb _lockCb;
    private readonly VlcPlayer.LibVLCVideoUnlockCb _unlockCb;
    private readonly VlcPlayer.LibVLCVideoDisplayCb _displayCb;
    private readonly VlcPlayer.LibVLCVideoFormatCb _formatCb;
    private readonly VlcPlayer.LibVLCVideoCleanupCb _cleanupCb;

    private Vlc? _vlc;
    private VlcPlayer? _player;
    private VlcMedia? _media;
    private VlcFramePresenter? _sink;

    private Task? _ensure;
    private byte[]? _pixels;
    private byte[]? _snapshot;
    private GCHandle _pixelsHandle;
    private GCHandle _retiringHandle;
    private IntPtr _pixelsPtr;
    private int _width;
    private int _height;
    private int _length;
    private int _pending;
    private bool _justOpened;
    private int _displayCount;
    private long _displayWindowMs = Environment.TickCount64;
    private bool _firstFrameReported;
    private bool _stopped = true;   // Uno 档教训：拆台之后不能把刚停的流又叫起来
    private double _pendingVolume = 1.0;
    private long _audioWatchMs = Environment.TickCount64;
    private int _audioCorrections;
    private MediaPlaybackState _state = MediaPlaybackState.None;
    private string _pendingUrl = string.Empty;
    private double _pendingStart;

    public VlcPlayback(DispatcherQueue ui)
    {
        _ui = ui;
        _lockCb = OnLock;
        _unlockCb = OnUnlock;
        _displayCb = OnDisplay;
        _formatCb = OnFormat;
        _cleanupCb = OnCleanup;
    }

    /// <summary>媒体已经能出帧（等价于 MediaOpened，vmem 那条路不会自己抛这个事件）。</summary>
    public event Action? Opened;

    /// <summary>首帧到手：宿主拿它收转圈（Uno 档实测不收会白烧 40% CPU）。</summary>
    public event Action? FirstFrame;

    public event Action<string>? Failed;

    public event Action? Ended;

    public event Action? StateChanged;

    public bool IsReady => _player is not null;

    public bool HasSource => !_stopped || _media is not null;

    public MediaPlaybackState State => _state;

    public TimeSpan Position
    {
        get
        {
            long ms = _player?.Time ?? 0;
            return ms > 0 ? TimeSpan.FromMilliseconds(ms) : TimeSpan.Zero;
        }
        set => Seek(value);
    }

    public TimeSpan Duration
    {
        get
        {
            long ms = _player?.Length ?? 0;
            return ms > 0 ? TimeSpan.FromMilliseconds(ms) : TimeSpan.Zero;
        }
    }

    public double Rate
    {
        get => _player?.Rate ?? 1.0;
        set
        {
            if (_player is not null && value > 0)
            {
                _player.SetRate((float)value);
            }
        }
    }

    public double Volume
    {
        set
        {
            _pendingVolume = Math.Clamp(value, 0, 1);
            ApplyVolume();   // 后端还在后台初始化时自己直接返回
        }
    }

    /// <summary>
    /// 静音只用 <c>Volume = 0</c>（LibVLCSharp 文档：「0 = mute, 100 = 0dB」）。
    /// **绝不写 MediaPlayer.Mute**：官方文档给这个属性挂了警告——「This function does not
    /// always work … some audio output plugins do not support muting at all」，而它是 player 级状态，
    /// aout 重建后还会残留。实测 §41：幕外候场那枚把 Mute 写成 true 后，场上这枚出现
    /// 「音量 60 · 静音 True」，声音就再没回来。
    /// </summary>
    private void ApplyVolume()
    {
        VlcPlayer? player = _player;
        if (player is null)
        {
            return;
        }

        int percent = (int)Math.Round(_pendingVolume * 100);
        try
        {
            player.Volume = percent;
        }
        catch (Exception ex)
        {
            MfLog.Write($"vlc[{_id}]: 音量设置失败 " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>
    /// 音频看门狗：每 2 秒由出帧节拍 Post 到 UI 线程跑一次。
    /// 多个 VlcPlayback 共用一个 LibVLC 实例，音量/静音状态会被另一枚（幕外候场）改写；
    /// aout 因设备切换或缓冲重建也可能把音量丢掉。主舞台只在起播时补设过一次音量，
    /// 之后一旦被污染就再没人管——这正是「播放一会就没音频」。这里比对期望值与实测值并自愈。
    /// </summary>
    private void CheckAudio()
    {
        VlcPlayer? player = _player;
        if (player is null || _stopped)
        {
            return;   // 不挑 State：aout 重建时状态会抖，照样要巡检
        }

        try
        {
            int expected = (int)Math.Round(_pendingVolume * 100);
            int actual = player.Volume;
            bool muted = player.Mute;   // LibVLCSharp 实现是 == 1，不是 -1 误判
            int tracks = player.AudioTrackCount;
            bool drift = expected > 0 && (actual == 0 || muted);
            long now = Environment.TickCount64;
            bool log = drift || now - _audioWatchMs >= 10000;   // 异常每拍都记，正常 10 秒一行
            if (log)
            {
                _audioWatchMs = now;
            }

            if (drift)
            {
                _audioCorrections++;
                ApplyVolume();
                if (muted)
                {
                    // best effort：文档说某些 aout 不支持，解不掉时下一拍会再记一次纠正，日志会说明
                    player.Mute = false;
                }
            }

            if (log)
            {
                MfLog.Write($"vlc[{_id}]: 音频巡检 · 期望 {expected} · 实际 {actual} · 静音 {muted} · 音轨 {tracks}"
                    + (drift ? $" · 已纠正（第 {_audioCorrections} 次）" : string.Empty));
            }
        }
        catch (Exception ex)
        {
            MfLog.Write($"vlc[{_id}]: 音频巡检异常 " + ex.GetType().Name + " " + ex.Message);
        }
    }

    public uint VideoWidth => (uint)Math.Max(_width, 0);

    public uint VideoHeight => (uint)Math.Max(_height, 0);

    public bool CanSeek => Duration > TimeSpan.Zero;

    /// <summary>惰性建播放器。慢的那一段（插件扫描）在后台线程，回来后才在 UI 线程建 MediaPlayer。</summary>
    public Task EnsureAsync()
    {
        return _ensure ??= EnsureCoreAsync();
    }

    private async Task EnsureCoreAsync()
    {
        try
        {
            _vlc = await VlcRuntime.GetAsync().ConfigureAwait(true);
            if (_player is not null)
            {
                return;
            }

            VlcPlayer player = new(_vlc);
            player.SetVideoFormatCallbacks(_formatCb, _cleanupCb);
            player.SetVideoCallbacks(_lockCb, _unlockCb, _displayCb);
            player.Opening += (_, _) => Post(() => SetState(MediaPlaybackState.Opening));
            player.Playing += (_, _) => Post(OnPlaying);
            player.Paused += (_, _) => Post(() => SetState(MediaPlaybackState.Paused));
            player.Stopped += (_, _) => Post(() => SetState(MediaPlaybackState.None));
            player.EndReached += (_, _) => Post(() =>
            {
                SetState(MediaPlaybackState.Paused);
                Ended?.Invoke();
            });
            player.EncounteredError += (_, _) => Post(() => Failed?.Invoke("libVLC 取流或解码失败"));
            _player = player;
            Volume = _pendingVolume;   // 初始化期间改过音量就在这里补上
            MfLog.Write($"vlc[{_id}]: 播放器已建（vmem 回调已挂）");

            if (_pendingUrl.Length > 0)
            {
                string url = _pendingUrl;
                double start = _pendingStart;
                _pendingUrl = string.Empty;
                Open(url, start);
            }
        }
        catch (Exception ex)
        {
            _ensure = null;   // 失败别把后续调用全钉死
            MfLog.Write($"vlc[{_id}]: 初始化失败 " + ex.GetType().Name + " " + ex.Message);
            Post(() => Failed?.Invoke("软解内核没能启动：" + ex.Message));
        }
    }

    private void Post(Action action) => _ui.TryEnqueue(() => action());

    private void OnPlaying()
    {
        SetState(MediaPlaybackState.Playing);

        // aout 是媒体打开之后才创建的：EnsureCoreAsync 里那次设音量很可能被 libvlc 忽略，
        // 表现就是「画面有、声音没」。Playing 到手说明音频输出已经建好，这里补一发才作数。
        ApplyVolume();
        try
        {
            VlcPlayer? player = _player;
            int expected = (int)Math.Round(_pendingVolume * 100);
            if (player is not null && expected > 0 && player.Mute)
            {
                // 清掉外部/aout 留下的静音标记（本类已经不再写 Mute=true）
                player.Mute = false;
                MfLog.Write($"vlc[{_id}]: 起播时解掉残留静音");
            }

            MfLog.Write($"vlc[{_id}]: 音频 · 音轨 {player?.AudioTrackCount ?? -1} · 音量 {player?.Volume ?? -1} · 静音 {player?.Mute} · 期望 {expected}");
        }
        catch (Exception ex)
        {
            MfLog.Write($"vlc[{_id}]: 音频状态读不出 " + ex.GetType().Name + " " + ex.Message);
        }

        // vmem 不抛 MediaOpened，但续播/档位菜单都等这一下（Uno 档 NewVmemHost 的注释）
        MfLog.Write($"vlc[{_id}]: Playing · 位置 {Position.TotalSeconds:F1}s / 总长 {Duration.TotalSeconds:F1}s");
        Opened?.Invoke();
    }

    private void SetState(MediaPlaybackState state)
    {
        _state = state;
        StateChanged?.Invoke();
    }

    /// <summary>起播一条地址。后端还没就绪就先记着，初始化完成后自动补放。</summary>
    public void Open(string url, double startSeconds = 0)
    {
        if (_player is null)
        {
            _pendingUrl = url;
            _pendingStart = startSeconds;
            MfLog.Write($"vlc[{_id}]: 后端未就绪，地址先记下");
            return;
        }

        _stopped = false;
        VlcMedia? previous = _media;
        try
        {
            // 必须走 Uri 重载：LibVLCSharp 3.10.1 的 Media(libVlc, string) 把字符串当本地路径，
            // 抖音的 https 直链会被整串百分号编码成文件名（旧 WinUI3 档 tools/VlcCheck 三组对照实测）。
            VlcMedia media = new(_vlc!, new Uri(url));
            if (startSeconds > 0.5)
            {
                // 无空格，可以安全走 AddOption；UA/Referer 那种含空格的绝不能走这里（§5）
                media.AddOption(":start-time=" + startSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
            }

            _media = media;
            _firstFrameReported = false;
            _justOpened = true;
            SetState(MediaPlaybackState.Opening);
            _player.Play(media);
            previous?.Dispose();
            // 换台会重建 aout，音量可能退回默认；不能只等 Playing 事件（Post 也可能被丢）
            Post(ApplyVolume);
            MfLog.Write($"vlc[{_id}]: Play " + (url.Contains('?') ? url[..url.IndexOf('?')] : url));

            // 换台时新流若与旧流同尺寸，libVLC 不会再调 format callback，画面出口就没机会被
            // 重新激活（若中途被 Close/Clear 收起过，就会一直黑屏）。这里主动把尺寸补灌一次。
            if (_width > 0 && _height > 0)
            {
                int w = _width, h = _height;
                Post(() => _sink?.SetFrameSize(w, h));
            }
        }
        catch (Exception ex)
        {
            MfLog.Write($"vlc[{_id}]: 开媒体失败 " + ex.GetType().Name + " " + ex.Message);
            Failed?.Invoke("软解起播失败：" + ex.Message);
        }
    }

    public void Play()
    {
        // Open() 里已经 Play(media) 了。LoadAsync 那发通用 Play() 是给 MF「设完 Source 再起播」用的，
        // 对 VLC 是多余的一发：刚开媒体又点一次会把它打回 Opening，换台后就不出帧。
        if (_justOpened)
        {
            _justOpened = false;
            return;
        }

        if (_player is not null && _media is not null)
        {
            _stopped = false;
            _player.Play();
        }
    }

    public void Pause()
    {
        _justOpened = false;
        _player?.Pause();
    }

    public void Stop()
    {
        _stopped = true;
        _player?.Stop();
    }

    /// <summary>拆台/换图文：把源物放掉，但共享实例不动（Uno 档 VlcFrameHost.Dispose 同口径）。</summary>
    public void Close()
    {
        _stopped = true;
        _justOpened = false;
        _pendingUrl = string.Empty;
        _player?.Stop();
        _media?.Dispose();
        _media = null;
        _sink?.Clear();
        SetState(MediaPlaybackState.None);
    }

    public void Seek(TimeSpan value)
    {
        if (_player is null || value < TimeSpan.Zero)
        {
            return;
        }

        try
        {
            _player.Time = (long)value.TotalMilliseconds;
        }
        catch (Exception ex)
        {
            MfLog.Write($"vlc[{_id}]: 定位失败 " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>主舞台 ↔ 小窗换手：只换上屏出口，不动播放管线、不重开流。</summary>
    public void AttachSink(VlcFramePresenter? sink)
    {
        _sink = sink;
        if (sink is not null && _width > 0 && _height > 0)
        {
            sink.SetFrameSize(_width, _height);
        }
    }

    // ===== vmem 回调（全在解码线程） =====

    private uint OnFormat(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height, ref uint pitches, ref uint lines)
    {
        if (width == 0 || height == 0)
        {
            return 0;
        }

        Marshal.WriteInt32(chroma, (int)FourccRv32);
        pitches = width * 4;
        lines = height;
        EnsureBuffers((int)width, (int)height);

        bool first = !_firstFrameReported;
        _firstFrameReported = true;
        Post(() =>
        {
            _sink?.SetFrameSize(_width, _height);
            FirstFrame?.Invoke();
            if (first)
            {
                MfLog.Write($"vlc[{_id}]: 首帧 {_width}x{_height} · RV32/BGRA");
            }
        });
        return 1;
    }

    private void OnCleanup(ref IntPtr opaque)
    {
    }

    private IntPtr OnLock(IntPtr opaque, IntPtr plane)
    {
        IntPtr ptr;
        lock (_gate)
        {
            ptr = _pixelsPtr;
        }

        if (plane != IntPtr.Zero)
        {
            Marshal.WriteIntPtr(plane, ptr);
        }

        return ptr;
    }

    private void OnUnlock(IntPtr opaque, IntPtr picture, IntPtr plane)
    {
    }

    private void OnDisplay(IntPtr opaque, IntPtr picture)
    {
        // 每 2 秒一拍：真机排查「没画面」时，这一行能分清是 VLC 没出帧、还是出口没接上
        int count = Interlocked.Increment(ref _displayCount);
        long now = Environment.TickCount64;
        if (now - _displayWindowMs >= 2000)
        {
            MfLog.Write($"vlc[{_id}]: 出帧 {count * 1000.0 / (now - _displayWindowMs):F1}/秒 · sink={_sink is not null} · 缓冲 {_width}x{_height}");
            _displayCount = 0;
            _displayWindowMs = now;
            Post(CheckAudio);   // 同一节拍带一发音频巡检（UI 线程跑，别在解码线程碰 libvlc 音量）
        }

        // 上一帧还没画完就丢这一帧，绝不在解码线程上排队（前十轮卡死的教训）
        if (Interlocked.Exchange(ref _pending, 1) != 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_pixels is null || _snapshot is null)
            {
                Interlocked.Exchange(ref _pending, 0);
                return;
            }

            Buffer.BlockCopy(_pixels, 0, _snapshot, 0, _length);
        }

        if (!_ui.TryEnqueue(Publish))
        {
            Interlocked.Exchange(ref _pending, 0);
        }
    }

    private void Publish()
    {
        try
        {
            lock (_gate)
            {
                if (_snapshot is not null)
                {
                    _sink?.DrawFrame(_snapshot, _width, _height);
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _pending, 0);
        }
    }

    private void EnsureBuffers(int width, int height)
    {
        int length = width * height * 4;
        if (_pixels is not null && _width == width && _height == height)
        {
            return;
        }

        lock (_gate)
        {
            // 旧画布延后一拍再放：解码线程可能刚拿到旧指针（§36 换台时撞过）
            if (_retiringHandle.IsAllocated)
            {
                _retiringHandle.Free();
            }

            _retiringHandle = _pixelsHandle;
            _pixels = new byte[length];
            _snapshot = new byte[length];
            _pixelsHandle = GCHandle.Alloc(_pixels, GCHandleType.Pinned);
            _pixelsPtr = _pixelsHandle.AddrOfPinnedObject();
            _width = width;
            _height = height;
            _length = length;
        }
    }

    public void Dispose()
    {
        _player?.Stop();
        _player?.Dispose();
        _media?.Dispose();
        lock (_gate)
        {
            if (_pixelsHandle.IsAllocated)
            {
                _pixelsHandle.Free();
            }

            if (_retiringHandle.IsAllocated)
            {
                _retiringHandle.Free();
            }

            _pixels = null;
            _snapshot = null;
            _pixelsPtr = IntPtr.Zero;
        }

        // 故意不动 _vlc：共享实例随进程活到退出
    }
}
