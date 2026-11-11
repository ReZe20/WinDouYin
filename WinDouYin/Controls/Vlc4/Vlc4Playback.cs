#if HAS_UNO
using System;
using Microsoft.UI.Dispatching;
using Windows.Media.Playback;

namespace WinDouYin.Controls.Vlc4;

/// <summary>
/// Uno 档没有 D3D11 输出回调，这一档整体不编；留一枚同形状的空壳，
/// 让共享的 StagePlayer 在两个 target 下都能过类型检查。
/// </summary>
public sealed class Vlc4Playback
{
    public Vlc4Playback(DispatcherQueue ui)
    {
        _ = ui;
    }

    public event Action? Opened;
    public event Action? FirstFrame;
    public event Action<string>? Failed;
    public event Action? Ended;
    public event Action? StateChanged;

    public bool IsReady => false;

    public bool HasSource => false;

    public MediaPlaybackState State => MediaPlaybackState.None;

    public TimeSpan Duration => TimeSpan.Zero;

    public bool CanSeek => false;

    public uint VideoWidth => 0;

    public uint VideoHeight => 0;

    public TimeSpan Position { get; set; }

    public double Rate { get; set; } = 1.0;

    public double Volume { get; set; } = 1.0;

    public void AttachPresenter(Controls.Vlc4Presenter? presenter) => _ = presenter;

    public void Open(string url, double startSeconds = 0) => _ = (url, startSeconds);

    public void Play() => _ = Opened ?? FirstFrame ?? Ended;

    public void Pause()
    {
    }

    public void Seek(TimeSpan value) => _ = value;

    public void Stop() => _ = Failed;

    public void ReleaseTarget()
    {
    }

    public void Close()
    {
    }

    public void Dispose()
    {
    }
}
#else
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Playback;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static WinDouYin.Controls.Vlc4.Vlc4Native;

namespace WinDouYin.Controls.Vlc4;

/// <summary>
/// 第四套播放后端：libVLC 4.0 + D3D11 输出回调（GPU 零拷贝，画面进我们自己的纹理）。
///
/// 与 <see cref="VlcPlayback"/>（libVLC 3 + vmem 系统内存帧）的本质区别：
/// 3.x 的 vmem 只能拿 CPU 帧，表面池在 VLC 内部、不开放；4.0 的 <c>libvlc_video_set_output_callbacks</c>
/// 把「往哪张纹理画」交给宿主，于是输出表面与队列深度都归我们——这正是 §94/§95 量出来的
/// 「每换一条多留一套 3MB 输出面」那笔钱的去处。
///
/// 三条硬约束（都是实测踩出来的，改动前先读）：
/// 1. **换源必须销毁重建 player**（<c>stop_async</c> + <c>release</c>）。复用 player 只 <c>set_media</c>
///    会让旧解码会话的表面攒在里面（探针实测 ≥8M 桶 154MB → 530MB）。
/// 2. **window_cb 里不上报尺寸，VLC 就不建 vout**（回调全零、state 停在 Paused）。
/// 3. 4.0 删掉了 <c>libvlc_media_player_event_attach</c>，事件改走 <c>libvlc_media_player_new</c> 的
///    cbs 结构。这里不碰那套 ABI，状态/时间一律轮询（200ms 一拍），够用且少一处踩坑面。
/// </summary>
public sealed class Vlc4Playback : IDisposable
{
    private static readonly object InitGate = new();
    private static IntPtr _instance;
    private static bool _initFailed;
    private static string _initDetail = string.Empty;

    private readonly DispatcherQueue _ui;
    private readonly object _gate = new();

    /// <summary>
    /// 只给 VLC 的 vout 回调（setup/update_output/select_plane/swap）用，UI 线程<b>绝不</b>持它去调 libvlc。
    /// 与 _gate 分开是为了斩断「UI 等 vout 退出、vout 等 UI 手里的锁」这个环。
    /// </summary>
    private readonly object _renderGate = new();

    private Vlc4Presenter? _presenter;
    private IntPtr _player;
    private IntPtr _media;
    private IntPtr _contextMutex;

    private ID3D11Texture2D? _target;
    private ID3D11RenderTargetView? _rtv;
    private uint _targetWidth;
    private uint _targetHeight;

    // 直画模式：VLC 直接往交换链后缓冲画。_directRtv 归 presenter 所有，这里只借指针，
    // 拆台时由 presenter.Reset() 收，本类绝不去 Dispose 它。
    private ID3D11RenderTargetView? _directRtv;
    private bool _directFailed;

    private DispatcherQueueTimer? _timer;
    private MediaPlaybackState _state = MediaPlaybackState.None;
    private TimeSpan _position;
    private TimeSpan _duration;
    private uint _videoWidth;
    private uint _videoHeight;
    private double _rate = 1.0;
    private double _volume = 1.0;
    private bool _opened;
    private bool _firstFrame;
    private bool _endedFired;
    private bool _disposed;

    // 时间单位自校准：4.0 把 libvlc_time_t 从毫秒改成微秒，但不同 nightly 不一定一致。
    // 播放中用两次采样做差，第一次拿到 ≥0.7 秒的间隔就把刻度钉死。
    private long _ticksPerSecond = 1_000_000;
    private bool _ticksCalibrated;
    private long _lastRawTime;
    private long _lastRawAtMs;

    // 委托必须用字段钉住：被 GC 收走后原生侧回调到已释放的壳，随机崩
    private SetupCb? _setupCb;
    private CleanupCb? _cleanupCb;
    private WindowCb? _windowCb;
    private UpdateOutputCb? _updateCb;
    private SwapCb? _swapCb;
    private MakeCurrentCb? _makeCurrentCb;
    private GetProcAddressCb? _getProcCb;
    private MetadataCb? _metadataCb;
    private SelectPlaneCb? _selectPlaneCb;
    private ResizeReportCb? _reportResize;
    private IntPtr _reportOpaque;

    private int _swapCount;
    private int _setupCount;
    private int _updateCount;
    private int _pollCount;

    public Vlc4Playback(DispatcherQueue ui)
    {
        _ui = ui;
    }

    public event Action? Opened;

    public event Action? FirstFrame;

    public event Action<string>? Failed;

    public event Action? Ended;

    public event Action? StateChanged;

    public bool IsReady => _instance != IntPtr.Zero;

    public bool HasSource => _player != IntPtr.Zero;

    public MediaPlaybackState State => _state;

    public TimeSpan Duration => _duration;

    public bool CanSeek => _duration > TimeSpan.Zero;

    public uint VideoWidth => _videoWidth;

    public uint VideoHeight => _videoHeight;

    public TimeSpan Position
    {
        get => _position;
        set => Seek(value);
    }

    public double Rate
    {
        get => _rate;
        set
        {
            _rate = value <= 0 ? 1.0 : value;
            IntPtr player = SnapshotPlayer();
            if (player == IntPtr.Zero) return;
            try
            {
                Vlc4Native.libvlc_media_player_set_rate(player, (float)_rate);
            }
            catch (Exception e)
            {
                MfLog.Write("vlc4: 设速率失败 " + e.GetType().Name);
            }
        }
    }

    public double Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0, 1);
            IntPtr player = SnapshotPlayer();
            if (player == IntPtr.Zero) return;
            try
            {
                Vlc4Native.libvlc_audio_set_volume(player, (int)Math.Round(_volume * 100));
            }
            catch
            {
                // 还没到音频输出阶段时设音量会失败，下一次 Open 会重新套用
            }
        }
    }

    /// <summary>舞台换台时挂上自己的出画口；同一枚 presenter 全程复用。</summary>
    public void AttachPresenter(Vlc4Presenter? presenter)
    {
        if (ReferenceEquals(_presenter, presenter))
        {
            return;
        }

        if (_presenter is not null)
        {
            _presenter.SurfaceSizeChanged -= OnSurfaceSizeChanged;
        }

        _presenter = presenter;
        if (_presenter is not null)
        {
            _presenter.SurfaceSizeChanged += OnSurfaceSizeChanged;
        }
    }

    /// <summary>
    /// 装一条源。与 MF 那条不同，这里只认地址：libVLC 自己取流（自带 UA/Referer 参数，
    /// 见 <see cref="BuildArgs"/>），不走主工程那条 HttpRangeStream。
    /// </summary>
    public void Open(string url, double startSeconds = 0)
    {
        if (_disposed)
        {
            return;
        }

        if (_presenter is null)
        {
            Post(() => Failed?.Invoke("vlc4: 没有挂出画口（Vlc4Presenter）"));
            return;
        }

        if (!EnsureInstance(out string detail))
        {
            Post(() => Failed?.Invoke("vlc4: " + detail));
            return;
        }

        ClosePlayer();

        // 新 player 会重新走一遍 update_output：直画的目标与「退不退」的判断都从头来
        lock (_renderGate)
        {
            _directRtv = null;
            _directFailed = false;
        }

        lock (_gate)
        {
            try
            {
                _presenter.EnsureDevice();
                _presenter.ApplySize();

                _media = NewMedia(url);
                if (_media == IntPtr.Zero)
                {
                    throw new InvalidOperationException("libvlc_media_new_location 返回空");
                }

                _player = libvlc_media_player_new(_instance, IntPtr.Zero, IntPtr.Zero);
                if (_player == IntPtr.Zero)
                {
                    throw new InvalidOperationException("libvlc_media_player_new 返回空");
                }

                InstallCallbacks();
                libvlc_media_player_set_media(_player, _media);
                libvlc_audio_set_volume(_player, (int)Math.Round(_volume * 100));
                if (Math.Abs(_rate - 1.0) > 0.01)
                {
                    libvlc_media_player_set_rate(_player, (float)_rate);
                }

                // play 会启动 vout 线程，setup/swap 回调随时可能回来，所以必须在**锁外**调：
                // 曾在这里持 _gate 调 play，vout 线程在 OnSetup 等 _gate，UI 线程又在等 vout 退出 → 死锁（刷到第 24 条卡死）。
                _opened = false;
                _firstFrame = false;
                _endedFired = false;
                _swapCount = 0;
                _updateCount = 0;
                _setupCount = 0;
                _duration = TimeSpan.Zero;
                _position = TimeSpan.Zero;
                _videoWidth = 0;
                _videoHeight = 0;
                _ticksCalibrated = false;
                _lastRawTime = 0;
            }
            catch (Exception e)
            {
                Post(() => Failed?.Invoke("vlc4: 起播失败 " + e.GetType().Name + " · " + e.Message));
                return;
            }
        }

        IntPtr player;
        lock (_gate)
        {
            player = _player;
        }

        if (player == IntPtr.Zero)
        {
            return;
        }

        int rc = libvlc_media_player_play(player);
        MfLog.Write($"vlc4: 起播 rc={rc} · {Shorten(url)}");
        if (startSeconds > 0.5)
        {
            _ = SeekLater(startSeconds);
        }

        StartTimer();
    }

    public void Play()
    {
        IntPtr player = SnapshotPlayer();
        if (player == IntPtr.Zero) return;
        try
        {
            libvlc_media_player_set_pause(player, 0);
            if (!_opened)
            {
                libvlc_media_player_play(player);
            }
        }
        catch (Exception e)
        {
            MfLog.Write("vlc4: Play 抛了 " + e.GetType().Name);
        }
    }

    public void Pause()
    {
        IntPtr player = SnapshotPlayer();
        if (player == IntPtr.Zero) return;
        try
        {
            libvlc_media_player_set_pause(player, 1);
        }
        catch (Exception e)
        {
            MfLog.Write("vlc4: Pause 抛了 " + e.GetType().Name);
        }
    }

    public void Seek(TimeSpan value)
    {
        IntPtr player = SnapshotPlayer();
        if (player == IntPtr.Zero) return;
        try
        {
            long raw = (long)Math.Max(0, value.TotalSeconds * _ticksPerSecond);
            libvlc_media_player_set_time(player, raw);
            _position = value;
        }
        catch (Exception e)
        {
            MfLog.Write("vlc4: Seek 抛了 " + e.GetType().Name);
        }
    }

    public void Stop() => Close();

    /// <summary>拆台：停表、停流、释放 player 与 media。表面纹理留着复用（尺寸没变就不重建）。</summary>
    /// <summary>
    /// 舞台拆台时松掉这枚舞台独占的目标纹理与 RTV（设备是进程级共享的，不动）。
    /// 换台时不调它：纹理按尺寸复用正是这条链省内存的地方，只在页面离场才还。
    /// 调用方必须先停掉 player，否则 vout 还在 select_plane 上拿这张 RTV。
    /// </summary>
    public void ReleaseTarget()
    {
        lock (_renderGate)
        {
            // 直画目标归 presenter 所有，这里只松引用，绝不 Dispose
            _directRtv = null;
            _rtv?.Dispose();
            _rtv = null;
            _target?.Dispose();
            _target = null;
            _targetWidth = 0;
            _targetHeight = 0;
        }
    }

    public void Close()
    {
        StopTimer();
        ClosePlayer();
        _state = MediaPlaybackState.None;
        _position = TimeSpan.Zero;
        _duration = TimeSpan.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Close();
        AttachPresenter(null);

        lock (_renderGate)
        {
            _directRtv = null;
            _rtv?.Dispose();
            _rtv = null;
            _target?.Dispose();
            _target = null;

            if (_contextMutex != IntPtr.Zero)
            {
                CloseHandle(_contextMutex);
                _contextMutex = IntPtr.Zero;
            }
        }
    }

    // ── 内部 ────────────────────────────────────────────────────

    private static bool EnsureInstance(out string detail)
    {
        lock (InitGate)
        {
            detail = _initDetail;
            if (_instance != IntPtr.Zero)
            {
                return true;
            }

            if (_initFailed)
            {
                return false;
            }

            if (!Vlc4Native.EnsureLoaded(out string loadDetail))
            {
                _initFailed = true;
                _initDetail = loadDetail;
                detail = loadDetail;
                return false;
            }

            try
            {
                // 控制台探针里必须手工 CoInitializeEx；WinUI 的 UI 线程已是 STA，
                // 但 VLC 的解码/音频线程是它自己起的，这里仍补一发（已初始化会返回 S_FALSE，无害）
                Vlc4Native.CoInitializeEx(IntPtr.Zero, 2);

                Interlocked.Exchange(ref _instance, CreateInstance());
                if (_instance == IntPtr.Zero)
                {
                    _initFailed = true;
                    _initDetail = "libvlc_new 返回空";
                    detail = _initDetail;
                    return false;
                }

                MfLog.Write("vlc4: 共享实例已建 · " + loadDetail);
                _initDetail = loadDetail;
                detail = loadDetail;
                return true;
            }
            catch (Exception e)
            {
                _initFailed = true;
                _initDetail = e.GetType().Name + " · " + e.Message;
                detail = _initDetail;
                return false;
            }
        }
    }

    private static IntPtr CreateInstance()
    {
        string[] args = BuildArgs();
        IntPtr[] pinned = new IntPtr[args.Length];
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                pinned[i] = Marshal.StringToHGlobalAnsi(args[i]);
            }

            IntPtr block = Marshal.AllocHGlobal(IntPtr.Size * args.Length);
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    Marshal.WriteIntPtr(block, i * IntPtr.Size, pinned[i]);
                }

                return libvlc_new_raw(args.Length, block);
            }
            finally
            {
                Marshal.FreeHGlobal(block);
            }
        }
        finally
        {
            foreach (IntPtr p in pinned)
            {
                if (p != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(p);
                }
            }
        }
    }

    /// <summary>
    /// 与 3.x 那套参数同口径：UA / Referer 必须走实例级 argv（含空格时用 media 级 option 会被切开，
    /// CDN 收到残缺 UA 直接 403）。4.0 起硬解默认就由我们在 setup 里给设备，不再需要 --avcodec-hw。
    /// </summary>
    private static string[] BuildArgs()
    {
        List<string> args =
        [
            "--no-video-title-show",
            "--no-media-library",
            "--no-interact",
            "--no-osd",
            "--http-user-agent=" + HttpUserAgent,
            "--http-referrer=https://www.douyin.com/",
        ];

        if (Environment.GetEnvironmentVariable("WDY_VLC4_VERBOSE") is { Length: > 0 } v)
        {
            args.Add("--verbose=" + v);
        }

        if (Environment.GetEnvironmentVariable("WDY_VLC4_AVCODEC_HW") is { Length: > 0 } hw)
        {
            args.Add("--avcodec-hw=" + hw);
        }

        return [.. args];
    }

    /// <summary>抖音 CDN 认这枚 UA；与 3.x 那条链保持同一个字符串。</summary>
    private const string HttpUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) "
        + "Chrome/131.0.0.0 Safari/537.36";

    private static IntPtr NewMedia(string url)
    {
        IntPtr utf8 = Vlc4Native.Utf8(url);
        try
        {
            // http(s) 是 MRL，用 new_location；本地文件才用 new_path
            return url.Contains("://", StringComparison.Ordinal)
                ? libvlc_media_new_location(utf8)
                : libvlc_media_new_path(utf8);
        }
        finally
        {
            Marshal.FreeHGlobal(utf8);
        }
    }

    private void InstallCallbacks()
    {
        _setupCb ??= OnSetup;
        _cleanupCb ??= OnCleanup;
        _windowCb ??= OnWindow;
        _updateCb ??= OnUpdateOutput;
        _swapCb ??= OnSwap;
        _makeCurrentCb ??= OnMakeCurrent;
        _getProcCb ??= OnGetProcAddress;
        _metadataCb ??= OnMetadata;
        _selectPlaneCb ??= OnSelectPlane;

        int ok = libvlc_video_set_output_callbacks(
            _player, EngineD3D11,
            Ptr(_setupCb), Ptr(_cleanupCb), Ptr(_windowCb),
            Ptr(_updateCb), Ptr(_swapCb), Ptr(_makeCurrentCb),
            Ptr(_getProcCb), Ptr(_metadataCb), Ptr(_selectPlaneCb),
            IntPtr.Zero);

        if (ok == 0)
        {
            MfLog.Write("vlc4: set_output_callbacks 失败，画面不会出来");
        }

        static IntPtr Ptr(Delegate d) => Marshal.GetFunctionPointerForDelegate(d);
    }

    private bool OnSetup(ref IntPtr opaque, in SetupDeviceCfg cfg, out SetupDeviceInfo info)
    {
        info = default;
        try
        {
            ID3D11DeviceContext? context = _presenter?.Context;
            if (context is null)
            {
                return false;
            }

            lock (_renderGate)
            {
                if (_contextMutex == IntPtr.Zero)
                {
                    _contextMutex = CreateMutexW(IntPtr.Zero, false, null);
                }

                info.DeviceContext = context.NativePointer;
                info.ContextMutex = _contextMutex;
            }

            _setupCount++;
            return true;
        }
        catch (Exception e)
        {
            MfLog.Write("vlc4: setup 抛了 " + e.GetType().Name + " · " + e.Message);
            return false;
        }
    }

    private void OnCleanup(IntPtr opaque)
    {
    }

    private void OnWindow(
        IntPtr opaque, IntPtr reportResize, IntPtr reportMouseMove,
        IntPtr reportMousePress, IntPtr reportMouseRelease, IntPtr reportOpaque)
    {
        // 不上报尺寸 VLC 就不建 vout：探针里实测回调全零、state 停在 Paused
        _reportResize = reportResize == IntPtr.Zero
            ? null
            : Marshal.GetDelegateForFunctionPointer<ResizeReportCb>(reportResize);
        _reportOpaque = reportOpaque;
        ReportCurrentSize();
    }

    private void ReportCurrentSize()
    {
        ResizeReportCb? report = _reportResize;
        if (report is null || _presenter is null)
        {
            return;
        }

        (uint w, uint h) = _presenter.PixelSize;
        if (w < 2 || h < 2)
        {
            w = 720;
            h = 1280;
        }

        report(_reportOpaque, w, h);
        MfLog.Write($"vlc4: 上报画布 {w}x{h}");
    }

    private void OnSurfaceSizeChanged(uint width, uint height) => ReportCurrentSize();

    private bool OnUpdateOutput(IntPtr opaque, in RenderCfg cfg, ref OutputCfg output)
    {
        lock (_renderGate)
        {
            try
            {
                if (cfg.Width < 2 || cfg.Height < 2)
                {
                    return false;
                }

                // 直画：让 VLC 直接画进交换链后缓冲，省掉中间纹理与每帧一次全屏拷贝。
                // 失败（尺寸对不上/交换链没建好）就退回自建纹理那条路，本 player 不再试。
                if (!_directFailed && _presenter is not null && Vlc4Presenter.DirectMode)
                {
                    if (_presenter.TryAcquireDirectTarget(cfg.Width, cfg.Height, out ID3D11RenderTargetView? direct)
                        && direct is not null)
                    {
                        _directRtv = direct;
                        _rtv?.Dispose();
                        _rtv = null;
                        _target?.Dispose();
                        _target = null;
                        _targetWidth = cfg.Width;
                        _targetHeight = cfg.Height;
                        _updateCount++;
                        FillOutputCfg(ref output);
                        MfLog.Write($"vlc4: 直画 {cfg.Width}x{cfg.Height}");
                        return true;
                    }

                    _directFailed = true;
                    MfLog.Write("vlc4: 直画不可用，退回拷贝模式");
                }

                bool sizeChanged = _target is null || cfg.Width != _targetWidth || cfg.Height != _targetHeight;
                if (sizeChanged)
                {
                    _rtv?.Dispose();
                    _rtv = null;
                    _target?.Dispose();
                    _target = null;

                    ID3D11Device device = _presenter!.Context!.Device;
                    _target = device.CreateTexture2D(new Texture2DDescription
                    {
                        Width = cfg.Width,
                        Height = cfg.Height,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.B8G8R8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                        CPUAccessFlags = CpuAccessFlags.None,
                        MiscFlags = ResourceOptionFlags.None,
                    });
                    _rtv = device.CreateRenderTargetView(_target);
                    _targetWidth = cfg.Width;
                    _targetHeight = cfg.Height;
                    MfLog.Write($"vlc4: 目标纹理 {cfg.Width}x{cfg.Height} BGRA8");
                }

                _updateCount++;
                FillOutputCfg(ref output);
                return true;
            }
            catch (Exception e)
            {
                MfLog.Write("vlc4: update_output 抛了 " + e.GetType().Name + " · " + e.Message);
                return false;
            }
        }
    }

    private static void FillOutputCfg(ref OutputCfg output)
    {
        output.DxgiFormat = DxgiFormatBGRA8;
        output.FullRange = true;
        output.Colorspace = 2;   // BT709
        output.Primaries = 3;    // BT709
        output.Transfer = 2;     // SRGB
        output.Orientation = 0;  // top-left
    }

    private void OnSwap(IntPtr opaque)
    {
        ID3D11Texture2D? target;
        bool direct;
        lock (_renderGate)
        {
            target = _target;
            direct = _directRtv is not null;
        }

        if (direct)
        {
            _presenter?.PresentDirect();
        }
        else if (target is not null)
        {
            _presenter?.Present(target);
        }

        int n = Interlocked.Increment(ref _swapCount);
        if (n == 1)
        {
            Post(() =>
            {
                if (!_firstFrame)
                {
                    _firstFrame = true;
                    FirstFrame?.Invoke();
                }
            });
        }
    }

    private bool OnMakeCurrent(IntPtr opaque, bool enter) => true;

    private IntPtr OnGetProcAddress(IntPtr opaque, string name) => IntPtr.Zero;

    private void OnMetadata(IntPtr opaque, int type, IntPtr metadata)
    {
    }

    private bool OnSelectPlane(IntPtr opaque, UIntPtr plane, IntPtr output)
    {
        if (plane != 0 || output == IntPtr.Zero)
        {
            return false;
        }

        lock (_renderGate)
        {
            if (_directRtv is not null)
            {
                // out 参数是 ID3D11RenderTargetView**：后缓冲的视图，VLC 往里画就是直接画到屏幕。
                Marshal.WriteIntPtr(output, _directRtv.NativePointer);
                return true;
            }

            if (_rtv is null)
            {
                return false;
            }

            // out 参数是 ID3D11RenderTargetView**：把我们的 RTV 写进去，VLC 就往这张纹理画
            Marshal.WriteIntPtr(output, _rtv.NativePointer);
            return true;
        }
    }

    /// <summary>UI 线程调 libvlc 之前只取一个句柄快照，绝不在持锁期间调原生函数。</summary>
    private IntPtr SnapshotPlayer()
    {
        lock (_gate)
        {
            return _player;
        }
    }

    private void StartTimer()
    {
        if (_timer is not null)
        {
            _timer.Start();
            return;
        }

        _timer = _ui.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(200);
        _timer.Tick += (_, _) => Poll();
        _timer.Start();
    }

    private void StopTimer() => _timer?.Stop();

    /// <summary>
    /// 状态与时间轮询。4.0 没有 <c>event_attach</c> 了，接管 cbs 结构要按它那套 ABI 排一整个表，
    /// 这里只读几个标量，够用且不会因为结构体排错而崩。
    /// </summary>
    private void Poll()
    {
        IntPtr player;
        lock (_gate)
        {
            player = _player;
        }

        if (player == IntPtr.Zero)
        {
            return;
        }

        try
        {
            int raw = libvlc_media_player_get_state(player);
            // VLC 4 在网络流上会长期停在 Buffering(2)，只要帧在出、位置在走就该算 Playing；
            // 否则舞台的看门狗会一直当它「装载中」，到点重开当前流（实测冒烟里 25s 都是 Opening）。
            MediaPlaybackState next = raw switch
            {
                4 => MediaPlaybackState.Paused,
                1 => _swapCount > 0 ? MediaPlaybackState.Playing : MediaPlaybackState.Opening,
                2 or 3 => MediaPlaybackState.Playing,
                _ => MediaPlaybackState.None,
            };

            if (next != _state)
            {
                _state = next;
                StateChanged?.Invoke();
            }

            if (!_opened && (raw == 3 || Interlocked.CompareExchange(ref _swapCount, 0, 0) > 0))
            {
                _opened = true;
                Opened?.Invoke();
            }

            if (raw == StateEnded && !_endedFired)
            {
                _endedFired = true;
                Ended?.Invoke();
            }

            if (raw == 7)   // libvlc_Error
            {
                Post(() => Failed?.Invoke("vlc4: 播放器报错（state=Error）"));
                StopTimer();
                return;
            }

            long length = libvlc_media_player_get_length(player);
            long time = libvlc_media_player_get_time(player);

            if (length > 0 && _duration == TimeSpan.Zero)
            {
                _duration = TimeSpan.FromSeconds(length / (double)_ticksPerSecond);
                MfLog.Write($"vlc4: 时长原值 {length} → {_duration.TotalSeconds:F1}s（刻度 {_ticksPerSecond}）");
            }

            CalibrateTicks(time);
            _position = TimeSpan.FromSeconds(time / (double)_ticksPerSecond);

            uint w = 0, h = 0;
            if (_videoWidth == 0 && libvlc_video_get_size(player, 0, out w, out h) == 0 && w > 0)
            {
                _videoWidth = w;
                _videoHeight = h;
                MfLog.Write($"vlc4: 视频尺寸 {w}x{h}");
            }

            // 每 5 秒一行：帧数是不是在涨，直接决定「有没有真的上屏」
            if (++_pollCount % 25 == 0)
            {
                MfLog.Write($"vlc4: raw={raw} · 帧 {_swapCount} · 位置 {_position.TotalSeconds:F1}s"
                    + $" · 时长 {_duration.TotalSeconds:F1}s · 刻度 {_ticksPerSecond}");
            }
        }
        catch (Exception e)
        {
            MfLog.Write("vlc4: 轮询抛了 " + e.GetType().Name + " · " + e.Message);
            StopTimer();
        }
    }

    /// <summary>用两次采样做差把「一秒等于多少个 libvlc_time_t」钉死（4.0 是微秒，3.x 是毫秒）。</summary>
    private void CalibrateTicks(long raw)
    {
        if (_ticksCalibrated || _state != MediaPlaybackState.Playing)
        {
            _lastRawTime = raw;
            _lastRawAtMs = Environment.TickCount64;
            return;
        }

        long now = Environment.TickCount64;
        long dt = now - _lastRawAtMs;
        long dr = raw - _lastRawTime;
        if (dt >= 700 && dr > 0)
        {
            double guess = dr * 1000.0 / dt;
            // 只接受落在毫秒/微秒两档附近的估算值，其它（seek、变速）一律忽略
            if (guess > 300 && guess < 3000)
            {
                _ticksPerSecond = 1000;
            }
            else if (guess > 300_000 && guess < 3_000_000)
            {
                _ticksPerSecond = 1_000_000;
            }
            else
            {
                return;
            }

            _ticksCalibrated = true;
            MfLog.Write($"vlc4: 时间刻度自校准 → {_ticksPerSecond}/秒（估 {guess:F0}）");
            if (_duration > TimeSpan.Zero)
            {
                // 刻度改了，之前按旧刻度算出来的时长要重算
                _duration = TimeSpan.Zero;
            }
        }

        _lastRawTime = raw;
        _lastRawAtMs = now;
    }

    private async System.Threading.Tasks.Task SeekLater(double seconds)
    {
        await System.Threading.Tasks.Task.Delay(300);
        Seek(TimeSpan.FromSeconds(seconds));
    }

    private void ClosePlayer()
    {
        IntPtr player;
        IntPtr media;
        lock (_gate)
        {
            player = _player;
            media = _media;
            _player = IntPtr.Zero;
            _media = IntPtr.Zero;
            _reportResize = null;
            _reportOpaque = IntPtr.Zero;
        }

        // **release 必须在锁外**：libvlc_media_player_release 会等 vout 线程退出，
        // 而 vout 线程可能正卡在 OnSwap/OnSelectPlane 里等 _gate —— 那就是「刷着刷着整个 UI 卡死」。
        // 2026-11-10 实测：锁内 release 时刷到第 24 条必现。
        if (player != IntPtr.Zero)
        {
            try
            {
                libvlc_media_player_stop_async(player);
                libvlc_media_player_release(player);
            }
            catch (Exception e)
            {
                MfLog.Write("vlc4: 释放 player 抛了 " + e.GetType().Name);
            }
        }

        if (media != IntPtr.Zero)
        {
            try
            {
                libvlc_media_release(media);
            }
            catch
            {
                // 已随 player 一起没了
            }
        }
    }

    private void Post(Action action) => _ui.TryEnqueue(() => action());

    private static string Shorten(string url)
    {
        int at = url.IndexOf("?", StringComparison.Ordinal);
        string head = at > 0 ? url[..at] : url;
        return head.Length > 80 ? head[..80] : head;
    }
}
#endif
