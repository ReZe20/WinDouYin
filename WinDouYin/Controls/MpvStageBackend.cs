using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Windows.Media.Playback;
using WinDouYin.Mpv;
using WinDouYin.Service;

namespace WinDouYin.Controls;

/// <summary>
/// mpv 播放核：libmpv 直连取流，硬解帧以 D3D11 纹理经 ANGLE/EGL 直接交给
/// <see cref="MpvAnglePresenter"/> 的 SwapChainPanel（零拷贝，不经系统内存）。
///
/// 本类只管 mpv 会话与事件；GL 渲染循环跑在 presenter 的 UI 线程上。
/// 2026-11-25 起 VLC/MF 软解档全部清退，这里不再有软件出帧线程与 XAML 位图上屏路径。
///
/// 2026-11-27（docs/mpv-switch-fix-plan.md）：
///   · 装载带上播放意图（前台自动播／前台保持暂停／候场暂停），候场不再“先播再停”；
///   · 换台命令全部交给 <see cref="MpvClient"/> 的异步顺序泵，UI 不等原生回复；
///   · 揭幕判据收在这里：当前代、当前画口有有效帧、非 seek/缓冲，
///     自动起播还要求“起播后确有新内容帧且位置真的前进”——首帧到了不等于开始走。
/// </summary>
public sealed partial class MpvStageBackend : IDisposable
{
    /// <summary>自动起播揭幕要求位置相对本次起点至少前进这么多秒。</summary>
    private const double RevealAdvanceSeconds = 0.10;

    /// <summary>暂停档揭幕允许的落点误差（start= 落地后 time-pos 的读数抖动）。</summary>
    private const double PausedRevealSlackSeconds = 1.0;

    private readonly DispatcherQueue _ui;
    private readonly MpvClient _client;
    private readonly int _traceCore;
    private readonly MpvAvTrace? _avTrace;
    private long _lastTracePositionTick;

    private static int _liveSessions;

    /// <summary>进程内还活着的 mpv 会话数（含推荐页槽位、实况核、预览卡）：验收时按这个数。</summary>
    public static int LiveSessions => Volatile.Read(ref _liveSessions);

    private MpvAnglePresenter? _anglePresenter;
    private Action<string>? _presenterFailed;
    private volatile bool _disposed;
    private bool _firstFrameSent;
    private string _openedUrl = string.Empty;

    /// <summary>
    /// 等 render context 的挂起装载。mpv 的 vo=libmpv 要先有 render context 才能开文件：
    /// 没有它时 loadfile 会 fatal「No render context set」、该文件永远没画面（音频照走）。
    /// 换台时后一发覆盖前一发（只认最新的目标）。
    /// </summary>
    private PendingLoad? _pendingLoad;

    private sealed record PendingLoad(string Url, double StartSeconds, StagePlayIntent Intent, bool ForceReload);
    private bool _audioEnabled = true;
    private string _videoSuperResolution = VideoSuperResolutions.OffTag;
    private bool _videoSuperResolutionApplied;

    // VSR 的 d3d11vpp 输出倍率由我们控制；动态调整只改倍率，不改“是否超分”。
    private float _vsrScale = 2f;
    private long _lastRenderSizeChangeTick;
    private long _lastVsrScaleChangeTick;
    private uint _lastRenderPixelWidth;
    private uint _lastRenderPixelHeight;

    // 窗口尺寸稳定后再切倍率；阈值带滞回，避免 1.75 附近来回抖动。
    private const long VsrScaleStableMs = 700;
    private const long VsrScaleCooldownMs = 1200;
    private const double VsrScaleUpRatio = 1.90;
    private const double VsrScaleDownRatio = 1.55;

    // ── 自动去黑边：每条会话一套检测器；缓存按 itemId/去参 URL 存归一化比例 ──
    private readonly VideoBorderDetector _borderDetector = new()
    {
        MinSamples = 3,
        PreferredSamples = 6,
        MaxSamples = 12,
    };
    private static readonly ConcurrentDictionary<string, VideoCropRatio?> AutoCropCache = new(StringComparer.Ordinal);

    /// <summary>
    /// 设置页「清除视频裁剪缓存」调用：丢掉本进程里按 URL 记下的 mpv 自动裁剪结果。
    /// 只清内存；磁盘上的 crop-cache 由 <see cref="CropCacheService"/> 一起删。
    /// </summary>
    public static void ClearAutoCropCache() => AutoCropCache.Clear();
    private DispatcherQueueTimer? _probeTimer;
    private string _autoCropKey = string.Empty;
    private bool _autoCropEnabled;

    /// <summary>全局默认值：设置页关闭后，后续懒建/池建的会话也必须继承，不能回到默认 true。</summary>
    public static bool AutoCropPreference { get; set; } = true;
    private VideoCropRatio? _pendingCropRatio;
    private bool _hasPendingCrop;
    private int _probeRequests;
    private long _probeStartedTick;
    private readonly object _probeAnalyzeGate = new();
    private volatile bool _probeFinished;
    private int _probeDecisionQueued;
    private bool _cropAppliedForGeneration;
    private VideoCrop? _appliedCrop;
    private bool _vsrProbeSuspended;

    /// <summary>本次装载已经为重解码报错重建过几次音轨（见 <see cref="OnMpvLog"/>）。</summary>
    private int _audioRecoveries;
    private volatile MediaPlaybackState _lastState = MediaPlaybackState.None;

    // ── 揭幕判据状态（§3.1）：事件线程与 UI 线程都写，统一走 _revealGate ──
    private readonly object _revealGate = new();
    private long _revealGeneration;
    private double _revealBaseSeconds;
    private double _maxPositionSeconds;
    private int _freshPresents;
    private long _restartSeen;
    private bool _sawRestart;
    private bool _startSeekTried;
    private double _loadStartSeconds;
    private bool _pausedDesired;

    public MpvStageBackend(DispatcherQueue ui, bool stageVideoSuperResolution = false, bool? autoCropEnabled = null)
    {
        _ui = ui;
        _autoCropEnabled = autoCropEnabled ?? AutoCropPreference;
        if (stageVideoSuperResolution)
        {
            // 主舞台才看这枚设置；预览卡/直播/小窗用默认 Off，别让多枚 mpv 一起跑超分。
            _videoSuperResolution = VideoSuperResolutions.Normalize(VideoSuperResolutions.CurrentPlaybackTag);
            _vsrScale = VideoSuperResolutions.ResolveScale(VideoSuperResolutions.CurrentScaleTag);
        }
#if HAS_UNO
        // Linux libmpv 要求 LC_NUMERIC=C；启动后 .NET 可能已重置，建实例前再压一次。
        MpvLocaleGuard.Ensure();
#endif
        _client = new MpvClient(CreateOptions());
        if (MpvSwitchTrace.Enabled)
        {
            _traceCore = MpvSwitchTrace.IdFor(_client);
            if (Environment.GetEnvironmentVariable("WDY_MPV_SWITCH_AV") != "0")
            {
                _avTrace = new(_client, _traceCore);
            }
        }
        _client.SnapshotChanged += OnSnapshot;
        _client.EndFile += OnEndFile;
        _client.LogMessage += OnMpvLog;
        Interlocked.Increment(ref _liveSessions);
#if HAS_UNO
        MfLog.Write($"mpv: SW 出帧档（vaapi-copy + Skia） · 会话 {LiveSessions}");
#else
        MfLog.Write("mpv: ANGLE 零拷贝档（hwdec=d3d11va + gpu-hwdec-interop=d3d11-egl）"
            + $" · 会话 {LiveSessions}");
#endif
        MfLog.Write("mpv: 缓存上限 前 32MiB / 回 8MiB（demuxer-max-bytes / demuxer-max-back-bytes）");
        if (_videoSuperResolution != VideoSuperResolutions.OffTag)
        {
            string effective = VideoSuperResolutions.Resolve(_videoSuperResolution);
            if ((_videoSuperResolution == VideoSuperResolutions.NvidiaTag
                    || _videoSuperResolution == VideoSuperResolutions.AutoTag)
                && VideoSuperResolutions.HasNvidiaRtx
                && !VideoSuperResolutions.IsNvidiaDriverSuperResolutionEnabled)
            {
                MfLog.Write("mpv: NVIDIA 驱动超分未开启，回退 FSR 1.0");
            }

            MfLog.Write($"mpv: 超分档 {_videoSuperResolution} → 实际 {effective}");
        }

        if (UsePresenterGpuCrop)
        {
            MfLog.Write("mpv-crop: D3D11 presenter GPU 裁剪模式（VO 探针与应用层探针关闭）");
        }
        else if (UseMpvAutoCropForCurrent)
        {
            MfLog.Write(_autoCropEnabled
                ? "mpv-crop: VO 自动裁剪模式（video-auto-crop=yes，应用层探针关闭）"
                : "mpv-crop: 自动裁剪关闭（video-auto-crop=no，应用层探针关闭）");
        }
        else if (UseMpvAutoCrop && _videoSuperResolution != VideoSuperResolutions.OffTag)
        {
            MfLog.Write(_autoCropEnabled
                ? "mpv-crop: 超分会话用应用层探针（VO 自动裁剪关闭，避免 VSR 改变帧尺寸后探针失效）"
                : "mpv-crop: 自动裁剪关闭（VSR 会话不启动应用层探针）");
        }
    }

    /// <summary>首帧已提交给正确宿主：宿主拿它揭幕。参数是这次装载的 URL，用来挡掉迟到的旧首帧。</summary>
    public event Action<string>? FirstFrame;

    public event Action<string>? Failed;

    public event Action? Ended;

    public event Action? StateChanged;

    /// <summary>自动去黑边：只对主舞台设置；预览卡/直播不打开，避免每条预览都做探针。</summary>
    public bool AutoCropEnabled
    {
        get => _autoCropEnabled;
        set
        {
            if (_autoCropEnabled == value)
            {
                return;
            }

            _autoCropEnabled = value;
            if (UsePresenterGpuCrop)
            {
                _anglePresenter?.GpuCropEnabled = value;
                MfLog.Write(value
                    ? "mpv-crop: D3D11 presenter GPU 裁剪（VO 探针与应用层探针关闭）"
                    : "mpv-crop: D3D11 presenter GPU 裁剪关闭");
                return;
            }
            if (UseMpvAutoCropForCurrent)
            {
                // 自定义 libmpv 的 VO 层自动裁剪：应用层不再跑小帧探针。
                try
                {
                    _client.SetPropertyString("video-auto-crop", value ? "yes" : "no");
                    MfLog.Write($"mpv-crop: VO 自动裁剪 → {(value ? "开" : "关")}");
                }
                catch (Exception ex)
                {
                    MfLog.Write("mpv-crop: 切换 VO 自动裁剪失败 · " + ex.GetType().Name + " · " + ex.Message);
                }

                return;
            }

            if (!value)
            {
                StopProbeTimer();
                _borderDetector.Reset();
                _hasPendingCrop = false;
                _pendingCropRatio = null;
                ClearVideoCrop();
                MfLog.Write("mpv-crop: 已关闭");
                return;
            }

            MfLog.Write("mpv-crop: 已开启");
            TryApplyPendingCrop();
            BeginAutoCropProbeIfNeeded();
        }
    }

    /// <summary>
    /// 自定义 libmpv 的 VO 自动裁剪开关；旧包没有这个选项时保持应用层探针。
    /// Windows 档默认走 VO 路径（packaged libmpv 已带 video-auto-crop），
    /// 需要回退时可显式设 WDY_MPV_AUTO_CROP=0。Uno 档仍用应用层探针，
    /// 因为 Uno 的 libmpv 包尚未同步这枚扩展选项。
    /// </summary>
    private static bool UseMpvAutoCrop =>
#if HAS_UNO
        false;
#else
        Environment.GetEnvironmentVariable("WDY_MPV_AUTO_CROP") != "0";
#endif

    /// <summary>D3D11 presenter 内的 GPU 统计+裁剪；默认关闭，显式设 WDY_GPU_PRESENTER_CROP=1 才启用。</summary>
    private static bool UsePresenterGpuCrop =>
#if HAS_UNO
        false;
#else
        Environment.GetEnvironmentVariable("WDY_GPU_PRESENTER_CROP") == "1";
#endif

    /// <summary>动态倍率开关；默认开，WDY_VSR_DYNAMIC_SCALE=0 可做静态 2× A/B。</summary>
    private static bool DynamicVsrScaleEnabled =>
        Environment.GetEnvironmentVariable("WDY_VSR_DYNAMIC_SCALE") != "0";

    private static bool DynamicVsrScaleActive =>
        DynamicVsrScaleEnabled && VideoSuperResolutions.IsAutoScale(VideoSuperResolutions.CurrentScaleTag);

    /// <summary>
    /// 当前会话能否用 native VO 自动裁剪。实测 VSR（vf=d3d11vpp）会把
    /// 帧尺寸改成 2x，native 探针在竖屏带黑边素材上会先采到几个候选、随后
    /// 全部失效并最终 apply 全画幅；超分会话改走应用层 VideoBorderDetector +
    /// video-crop，避免“开超分后不裁”。
    /// </summary>
    private bool UseMpvAutoCropForCurrent =>
        UseMpvAutoCrop && !UsePresenterGpuCrop &&
        _videoSuperResolution == VideoSuperResolutions.OffTag;

    /// <summary>
    /// 当前超分档是否走 d3d11vpp（NVIDIA/Intel VSR）。倍率由 _vsrScale 控制；
    /// 有裁剪时 crop 前移到 vf 链（先裁后超分），不再走输出阶段的 video-crop。
    /// </summary>
    private bool IsVsrActive =>
        _videoSuperResolution != VideoSuperResolutions.OffTag &&
        VideoSuperResolutions.Resolve(_videoSuperResolution) is VideoSuperResolutions.NvidiaTag
            or VideoSuperResolutions.IntelTag;

    /// <summary>
    /// VSR 的滤镜链。crop 是 <b>源坐标</b>；有裁剪时把 crop 放在 d3d11vpp 前面，
    /// 让驱动级超分只处理裁后的内容（先裁后超分），而不是先放大整帧再裁掉黑边。
    /// </summary>
    private string BuildVsrFilterChain(VideoCrop? crop)
    {
        string mode = VideoSuperResolutions.Resolve(_videoSuperResolution) is VideoSuperResolutions.NvidiaTag
            ? "nvidia"
            : "intel";
        string scale = _vsrScale.ToString("0.##", CultureInfo.InvariantCulture);
        string vsr = $"@vsr:d3d11vpp=scale={scale}:scaling-mode={mode}";
        return crop is { } c && !c.IsEmpty
            ? $"@pre:crop={c.Width}:{c.Height}:{c.X}:{c.Y},{vsr}"
            : vsr;
    }

    /// <summary>
    /// 画口尺寸稳定后，按当前内容尺寸选择 1.5×/2×。这里只改 VSR 输出倍率，
    /// 不会把 VSR 关掉，也不会按窗口大小决定“是否需要超分”。
    /// </summary>
    private void MaybeUpdateVsrScaleForStableWindow(MpvAnglePresenter presenter)
    {
#if HAS_UNO
        _ = presenter;
        return;
#else
        if (!IsVsrActive || !DynamicVsrScaleActive || _probeTimer is not null || _vsrProbeSuspended)
        {
            return;
        }

        uint renderWidth = presenter.RenderPixelWidth;
        uint renderHeight = presenter.RenderPixelHeight;
        if (renderWidth < 2 || renderHeight < 2)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (renderWidth != _lastRenderPixelWidth || renderHeight != _lastRenderPixelHeight)
        {
            _lastRenderPixelWidth = renderWidth;
            _lastRenderPixelHeight = renderHeight;
            _lastRenderSizeChangeTick = now;
            return;
        }

        // 窗格拖动/评论面板动画期间会连续改尺寸；稳定 700ms 才落倍率。
        if (now - _lastRenderSizeChangeTick < VsrScaleStableMs)
        {
            return;
        }

        MpvSnapshot snapshot = _client.Snapshot;
        int contentWidth = _appliedCrop?.Width ?? snapshot.VideoWidth;
        int contentHeight = _appliedCrop?.Height ?? snapshot.VideoHeight;
        if (contentWidth <= 0 || contentHeight <= 0)
        {
            return;
        }

        double ratio = VsrScaleRatioForDisplay(contentWidth, contentHeight, renderWidth, renderHeight);
        // 1.5 -> 2 要越过 1.90，2 -> 1.5 要跌破 1.55；中间保留 0.35 的滞回带。
        if (_vsrScale < 1.75f && ratio < VsrScaleUpRatio)
        {
            return;
        }

        if (_vsrScale >= 1.75f && ratio > VsrScaleDownRatio)
        {
            return;
        }

        if (now - _lastVsrScaleChangeTick < VsrScaleCooldownMs)
        {
            return;
        }

        float desired = ratio < 1.75 ? 1.5f : 2f;
        if (Math.Abs(desired - _vsrScale) < 0.01f)
        {
            return;
        }

        float previous = _vsrScale;
        _vsrScale = desired;
        string chain = BuildVsrFilterChain(_appliedCrop);
        if (!TrySetVsrChain(chain, "动态倍率"))
        {
            // 失败时退回旧倍率，别让播放链停在没 VSR 的状态。
            _vsrScale = previous;
            TrySetVsrChain(BuildVsrFilterChain(_appliedCrop), "恢复动态倍率");
            return;
        }

        _lastVsrScaleChangeTick = now;
        MfLog.Write($"mpv-crop: 动态倍率 {desired:0.##}× · 画口 {renderWidth}x{renderHeight} · 内容 {contentWidth}x{contentHeight} · vf={chain}");
#endif
    }

#if !HAS_UNO
    private static double VsrScaleRatioForDisplay(int contentWidth, int contentHeight, uint renderWidth, uint renderHeight)
    {
        // Uniform 布局下，画口里真正能放内容的宽度不是整个 renderWidth；
        // 先按内容比例算可用内容宽，再拿它和源内容宽比较。
        double contentAspect = (double)contentWidth / contentHeight;
        double renderAspect = (double)renderWidth / renderHeight;
        double targetContentWidth = renderAspect > contentAspect
            ? renderHeight * contentAspect
            : renderWidth;

        return targetContentWidth / contentWidth;
    }
#endif

    public void AttachAngleSink(MpvAnglePresenter? presenter)
    {
        if (ReferenceEquals(_anglePresenter, presenter))
        {
            return;
        }

        using var measured = TraceSpan("mpv.sink-change");
        _avTrace?.SetSink(0);
        if (_anglePresenter is not null)
        {
            _anglePresenter.Rendered -= OnAngleRendered;
            _anglePresenter.RenderContextReady -= OnRenderContextReady;
            _anglePresenter.ProbeFrameReady -= OnProbeFrameReady;
            if (_presenterFailed is not null)
            {
                _anglePresenter.Failed -= _presenterFailed;
            }

            _anglePresenter.Detach();
        }

        _presenterFailed = null;
        _anglePresenter = presenter;
        _avTrace?.SetSink(_audioEnabled ? presenter?.TraceSinkId ?? 0 : 0);
        _firstFrameSent = false;
        if (presenter is null)
        {
            StopProbeTimer();
            return;
        }

        presenter.Rendered += OnAngleRendered;
        presenter.RenderContextReady += OnRenderContextReady;
        presenter.ProbeFrameReady += OnProbeFrameReady;
        _presenterFailed = message => _ui.TryEnqueue(() => Failed?.Invoke(message));
        presenter.Failed += _presenterFailed;
        presenter.GpuCropEnabled = UsePresenterGpuCrop && _autoCropEnabled;
        presenter.Attach(_client);
        presenter.RequestRedraw();

        // 换上的 presenter 若已经有 context（比如页面回场重挂），把等着的装载立刻放行。
        if (presenter.IsRenderContextReady)
        {
            _ = _ui.TryEnqueue(FlushPendingLoad);
        }
    }

    /// <summary>render context 建好了（渲染线程）：把挂起的装载放回 UI 线程重放。</summary>
    private void OnRenderContextReady() => _ = _ui.TryEnqueue(FlushPendingLoad);

    private void FlushPendingLoad()
    {
        PendingLoad? pending = _pendingLoad;
        _pendingLoad = null;
        if (pending is null || _disposed)
        {
            return;
        }

        MfLog.Write($"mpv: render context 就绪，重放挂起的装载 · {SafeUrl(pending.Url)}");
        Open(pending.Url, pending.StartSeconds, pending.Intent, pending.ForceReload);
    }

    /// <summary>已经装到这条会话上的文件地址；空串＝没有文件。</summary>
    public string LoadedUrl => _openedUrl;

    /// <summary>当前文件是否已经 file-loaded（暂停中仍为真；Stop 之后为假）。</summary>
    public bool IsFileLoaded => !_disposed && _openedUrl.Length != 0 && _client.Snapshot.FileLoaded;

    /// <summary>这一代装载的首帧是否已经落在这块画布上（幕布只认这个判据）。</summary>
    public bool PresentedNow => !_disposed && _openedUrl.Length != 0 && _anglePresenter?.HasPresentedFrame == true;

    internal bool HasPresentedFrame(string url) => !_disposed && url.Length != 0
        && string.Equals(_openedUrl, url, StringComparison.Ordinal) && _anglePresenter?.HasPresentedFrame == true;

    /// <summary>前向缓存时长（秒）；看门狗判「mpv 自取流还在长」用。</summary>
    public double CacheSeconds => _client.Snapshot.CacheSeconds;

    /// <summary>
    /// 揭幕判据（§3.2 的唯一判定点）：
    ///   · 当前装载代次、当前出画口已经提交过有效帧；
    ///   · 不在 seek、不在缓存暂停；未知状态不算“没问题”；
    ///   · 自动起播：本代已提交过“新内容帧”（重画/换画口不算），且位置相对本次起点前进过；
    ///   · 暂停档：目标落点对应的帧已提交、seek 收尾即可，不要求位置前进。
    /// </summary>
    public bool IsRevealReady()
    {
        if (_disposed || _openedUrl.Length == 0)
        {
            return false;
        }

        MpvAnglePresenter? presenter = _anglePresenter;
        if (presenter is null || !presenter.HasPresentedFrame)
        {
            return false;
        }

        MpvSnapshot snapshot = _client.Snapshot;
        if (!snapshot.FileLoaded || snapshot.Generation != _client.Generation)
        {
            return false;
        }

        if (snapshot.Seeking == true || snapshot.PausedForCache == true)
        {
            return false;
        }

        lock (_revealGate)
        {
            if (_revealGeneration != snapshot.Generation)
            {
                return false;
            }

            if (_pausedDesired)
            {
                // 暂停档：不要求位置前进，只要求画面上这一帧就是目标落点。
                if (_loadStartSeconds > 0.5)
                {
                    return snapshot.PositionObserved
                        && snapshot.PositionSeconds >= _loadStartSeconds - PausedRevealSlackSeconds;
                }

                return true;
            }

            // 揭幕要"新内容帧"实证；但暖槽复用（同 URL 二次装载/切清晰度）后 presenter 的
            // LastPresentFresh 可能一直不置位、_freshPresents 卡在 0——此时视频明明在播、
            // 首帧已上屏、位置也走了，却要等 20 多秒才等来一次偶然重画才揭幕（用户报"卡首帧"）。
            // 位置相对本次起点前进 0.1s 以上是比 LastPresentFresh 更强的"真在放新内容"实证，
            // 且已过 generation/hasFrame/FileLoaded/非seek 各关，不会放旧帧——直接放行。
            if (_freshPresents == 0
                && _maxPositionSeconds < _revealBaseSeconds + RevealAdvanceSeconds)
            {
                return false;
            }

            // 缓冲/seek 状态还没确认时，至少要有本代的 PLAYBACK_RESTART 实证；
            // 明确为 no 才可以直接看位置前进。
            if ((snapshot.Seeking is null || snapshot.PausedForCache is null) && !_sawRestart)
            {
                return false;
            }

            return snapshot.State == MpvPlaybackState.Playing
                && _maxPositionSeconds >= _revealBaseSeconds + RevealAdvanceSeconds;
        }
    }

    /// <summary>
    /// 装载一条源。
    /// <paramref name="intent"/> 决定 per-file 选项：候场 = pause=yes,aid=no；
    /// 前台自动播 = pause=no,aid=auto；前台保持暂停 = pause=yes,aid=auto。
    /// <paramref name="forceReload"/> 区分「暖槽复用」与「用户/看门狗要求真重开」：
    /// 后者必须走新装载代次，不能被同 URL 快路径吞掉。
    /// </summary>
    public void Open(string url, double startSeconds = 0, StagePlayIntent intent = StagePlayIntent.Play,
        bool forceReload = false, string? cacheKey = null)
    {
        using var measured = TraceSpan("mpv.open", intent == StagePlayIntent.Standby ? "standby=1" : "standby=0");
        bool sameUrl = string.Equals(_openedUrl, url, StringComparison.Ordinal);
        bool fileLoaded = _client.Snapshot.FileLoaded;
        if (!_disposed && !forceReload && sameUrl && (fileLoaded || _client.IsLoadInFlight))
        {
            // 槽位轮转 / 回滑到刚放过的上一条 / 已下发但文件还没打开：都不重新 loadfile。
            // 文件已打开时位置原样保留（这条是「留着的上一帧」的全部价值）；
            // 还在途中时只更新意图，暂停/音轨由泵等 FILE_LOADED 后再落地。
            _firstFrameSent = false;
            _pausedDesired = intent != StagePlayIntent.Play;
            _audioEnabled = intent != StagePlayIntent.Standby;
            ResetRevealForWarm(_client.Generation, startSeconds);
            if (fileLoaded && startSeconds > 0
                && Math.Abs(_client.Snapshot.PositionSeconds - startSeconds) > 1.0)
            {
                _client.Seek(startSeconds);
            }

            _client.SetAudioEnabled(_audioEnabled);
            if (_pausedDesired)
            {
                _client.Pause();
            }
            else
            {
                _client.Play();
            }

            _anglePresenter?.RequestRedraw();
            MfLog.Write($"mpv: 续用已装载文件 {SafeUrl(url)} · 起点 {startSeconds:F2}s · {(intent == StagePlayIntent.Play ? "起播" : intent == StagePlayIntent.Paused ? "暂停" : "候场")}{(fileLoaded ? string.Empty : "（装载中）")}");
            // 不在这里补 FirstFrame：RequestRedraw 会让渲染循环提交一帧，OnAngleRendered 再统一报。
            // 两处都报的话，声音探测、时长日志这些「开出来只做一次」的事会做两遍。
            return;
        }

        if (!_disposed && _openedUrl.Length > 0
            && Environment.GetEnvironmentVariable("WDY_SLOT_AUDIT") == "1")
        {
            // 诊断：回滑本该续用却没续上时，分清是地址变了还是 fileLoaded 掉了。
            MfLog.Write($"mpv: 不续用 · 同一地址={sameUrl} · fileLoaded={_client.Snapshot.FileLoaded}"
                + $" · 强制重开={forceReload} · 已装={SafeUrl(_openedUrl)} · 新={SafeUrl(url)}");
        }

        _firstFrameSent = false;
        _audioRecoveries = 0;
        _openedUrl = string.Empty;
        PrepareAutoCropForNewFile(url, cacheKey);

        // mpv 的 vo=libmpv 必须先有 render context 才能开文件；否则 loadfile 会 fatal
        // 「No render context set」、这条永远没画面（音频照走）。context 要等布局出尺寸后
        // 才在渲染线程建好，所以这里没就绪就先挂起，等 RenderContextReady 再重放。
        if (_anglePresenter is not null && !_anglePresenter.IsRenderContextReady)
        {
            _pendingLoad = new PendingLoad(url, startSeconds, intent, forceReload);
            MfLog.Write($"mpv: 装载挂起（render context 未就绪）· {SafeUrl(url)}");
            return;
        }

        // 先把上一帧从交换链上抹掉：新文件解码前 render_update 可能还是旧内容，
        // 幕布万一没盖住，用户就会看到上一条的最后一帧闪一下。
        _anglePresenter?.Clear();

        MpvOpenIntent mpvIntent = intent switch
        {
            StagePlayIntent.Play => MpvOpenIntent.Play,
            StagePlayIntent.Paused => MpvOpenIntent.Paused,
            _ => MpvOpenIntent.Standby,
        };

        long generation;
#if !HAS_UNO
        // 有些调用会在 mpv 还没配置视频链时先挂超分（槽位刚借出、还没装载）；命令可能被
        // mpv 拒掉而 _videoSuperResolutionApplied 仍是 false。这里在真正 loadfile 前补一次，
        // 保证首个文件就按当前档起播，而不是等下一次设置变更。
        if (!_videoSuperResolutionApplied && _videoSuperResolution != VideoSuperResolutions.OffTag)
        {
            SetVideoSuperResolution(_videoSuperResolution);
        }
#endif

        using (TraceSpan("mpv.loadfile"))
        {
            generation = _client.BeginLoad(url, startSeconds, mpvIntent);
        }

        _openedUrl = url;
        _pausedDesired = intent != StagePlayIntent.Play;
        _audioEnabled = intent != StagePlayIntent.Standby;
        ResetRevealForLoad(generation, startSeconds);
        MpvSwitchTrace.Current?.Mark("mpv.load-sent", _anglePresenter?.TraceSinkId ?? 0, _traceCore,
            generation, _audioEnabled ? "standby=0" : "standby=1");
        MfLog.Write($"mpv: 装载 {SafeUrl(url)} · 起点 {startSeconds:F2}s · {(intent == StagePlayIntent.Play ? "起播" : intent == StagePlayIntent.Paused ? "暂停" : "候场暂停")}");
    }

    public void Play()
    {
        using var measured = TraceSpan("mpv.play");
        _pausedDesired = false;
        ResetRevealForResume();
        _client.Play();
    }

    /// <summary>
    /// 换台日志里的缓存读数：mpv 前向缓存时长/字节。取不到（属性不存在、会话已停）就返回空串。
    /// </summary>
    public string CacheNote()
    {
        using var measured = TraceSpan("mpv.cache-note");
        try
        {
            // 只有「前向缓存时长」这一个标量属性可靠；字节数只在 demuxer-cache-state 节点里，
            // 这一层没有节点读取接口，硬拼 cache-size 只会得到 "?"。
            string? secs = _client.GetPropertyString("demuxer-cache-duration");
            if (string.IsNullOrEmpty(secs))
            {
                return string.Empty;
            }

            return double.TryParse(secs, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double value)
                ? $" · mpv缓存 {value:F1}s"
                : $" · mpv缓存 {secs}s";
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>循环播放（mpv 的 loop-file）：候选页这种静音循环预览用它；舞台连播档不要开。</summary>
    public void SetLoop(bool loop) => _client.SetPropertyString("loop-file", loop ? "inf" : "no");

    /// <summary>
    /// 打开/关掉这一枚 mpv 的音轨。候场页在预载时就必须关掉（aid=no）：
    /// 它一旦建了 WASAPI 音频流、又被 ApplyVolume 写成 0，Windows 会把这条会话的合成音量压到 0，
    /// 同一进程里的前台实例也会跟着没声（2026-11-25 实测 session volume=0.00）。
    /// 上台时再 aid=auto，AO 才按当前音量建流。
    /// </summary>
    public void SetAudioEnabled(bool on)
    {
        if (_disposed || _audioEnabled == on)
        {
            return;
        }

        using var measured = TraceSpan("mpv.audio-track", on ? "aid=auto" : "aid=no");
        _audioEnabled = on;
        _avTrace?.SetSink(on ? _anglePresenter?.TraceSinkId ?? 0 : 0);
        _client.SetAudioEnabled(on);
        MfLog.Write("mpv: 音轨 → " + (on ? "auto" : "no（候场）"));
    }

    public void Pause()
    {
        using var measured = TraceSpan("mpv.pause");
        _pausedDesired = true;
        _client.Pause();
    }

    public void Seek(TimeSpan position)
    {
        using var measured = TraceSpan("mpv.seek");
        double seconds = Math.Max(0, position.TotalSeconds);
        ResetRevealForSeek(seconds);
        _client.Seek(seconds);
    }

    /// <summary>0..1，与 StagePlayer 的 Volume 口径一致；mpv 内部是 0..100。</summary>
    public double Volume
    {
        set
        {
            using var measured = TraceSpan("mpv.volume");
            _client.SetVolume(Math.Clamp(value, 0, 1) * 100.0);
        }
    }

    public double Rate
    {
        get => _client.Snapshot.Speed;
        set
        {
            if (value > 0)
            {
                _client.SetSpeed(value);
            }
        }
    }

    /// <summary>停止不算自然播完：end-file 的 Stop 不触发 <see cref="Ended"/>。</summary>
    public void Stop()
    {
        using var measured = TraceSpan("mpv.stop");
        _openedUrl = string.Empty;
        _firstFrameSent = false;
        StopProbeTimer();
        _borderDetector.Reset();
        _hasPendingCrop = false;
        _pendingCropRatio = null;
        _cropAppliedForGeneration = false;
        ClearVideoCrop();
        _client.Stop();
        lock (_revealGate)
        {
            _revealGeneration = _client.Generation;
            _freshPresents = 0;
            _revealBaseSeconds = 0;
            _maxPositionSeconds = 0;
        }
    }

    public TimeSpan Position => TimeSpan.FromSeconds(Math.Max(0, _client.Snapshot.PositionSeconds));

    public TimeSpan Duration => TimeSpan.FromSeconds(Math.Max(0, _client.Snapshot.DurationSeconds));

    public MediaPlaybackState State => MapState(_client.Snapshot.State);

    public uint VideoWidth
    {
        get
        {
            MpvSnapshot snapshot = _client.Snapshot;
            return (uint)Math.Max(0, MpvDisplaySize.Read(_client, snapshot.VideoWidth, snapshot.VideoHeight).Width);
        }
    }

    public uint VideoHeight
    {
        get
        {
            MpvSnapshot snapshot = _client.Snapshot;
            return (uint)Math.Max(0, MpvDisplaySize.Read(_client, snapshot.VideoWidth, snapshot.VideoHeight).Height);
        }
    }

    public bool CanSeek => _client.Snapshot.Seekable && _client.Snapshot.DurationSeconds > 0;

    // ── 揭幕状态 ────────────────────────────────────────────────────────────

    private void ResetRevealForLoad(long generation, double startSeconds)
    {
        lock (_revealGate)
        {
            _revealGeneration = generation;
            _loadStartSeconds = Math.Max(0, startSeconds);
            _revealBaseSeconds = _loadStartSeconds;
            _maxPositionSeconds = _loadStartSeconds;
            _freshPresents = 0;
            _restartSeen = 0;
            _sawRestart = false;
            _startSeekTried = _loadStartSeconds <= 0.5;
        }
    }

    private void ResetRevealForWarm(long generation, double startSeconds)
    {
        double position = Math.Max(0, _client.Snapshot.PositionSeconds);
        lock (_revealGate)
        {
            _revealGeneration = generation;
            _loadStartSeconds = Math.Max(0, startSeconds);
            _revealBaseSeconds = _loadStartSeconds > 0 ? _loadStartSeconds : position;
            _maxPositionSeconds = _revealBaseSeconds;
            _freshPresents = 0;
            _startSeekTried = _loadStartSeconds <= 0.5;
            _sawRestart = true;   // 暖槽已经有过一次成功装载/重启，不必再等新的 PLAYBACK_RESTART
        }
    }

    private void ResetRevealForResume()
    {
        double position = Math.Max(0, _client.Snapshot.PositionSeconds);
        lock (_revealGate)
        {
            _revealGeneration = _client.Generation;
            _revealBaseSeconds = position;
            _maxPositionSeconds = position;
            _freshPresents = 0;
            _sawRestart = true;
        }
    }

    private void ResetRevealForSeek(double seconds)
    {
        lock (_revealGate)
        {
            _revealGeneration = _client.Generation;
            _loadStartSeconds = seconds;
            _revealBaseSeconds = seconds;
            _maxPositionSeconds = seconds;
            _freshPresents = 0;
            _startSeekTried = true;
        }
    }

    private void OnAngleRendered()
    {
        MpvAnglePresenter? presenter = _anglePresenter;
        if (presenter is null)
        {
            return;
        }

        long generation = _client.Generation;
        if (presenter.LastPresentFresh)
        {
            lock (_revealGate)
            {
                if (_revealGeneration == generation)
                {
                    _freshPresents++;
                }
            }
        }

        if (presenter.HasPresentedFrame)
        {
            TryApplyPendingCrop();
            BeginAutoCropProbeIfNeeded();
            MaybeUpdateVsrScaleForStableWindow(presenter);
        }

        if (_firstFrameSent || !HasPresentedFrame(_openedUrl))
        {
            return;
        }

        _firstFrameSent = true;
        string url = _openedUrl;
        var current = presenter;
        string hwdec = _client.GetPropertyString("hwdec-current") ?? "(none)";
        string pixel = _client.GetPropertyString("video-format") ?? "(none)";
        MpvSwitchTrace.Current?.Mark("mpv.video-ready", current?.TraceSinkId ?? 0, _traceCore, generation,
            $"hwdec={hwdec} format={pixel} width={VideoWidth} height={VideoHeight}");
        MfLog.Write($"mpv: 首帧已上屏（ANGLE）· gen={generation} · hwdec="
            + hwdec
            + " · pixel=" + pixel
            + " · codec=" + (_client.GetPropertyString("video-codec") ?? "(none)")
            + " · 音轨=" + (_client.GetPropertyString("audio-codec-name") ?? "(none)")
            + " · aid=" + (_client.GetPropertyString("aid") ?? "(none)")
            + " · 音量=" + (_client.GetPropertyString("volume") ?? "?")
            + " · mute=" + (_client.GetPropertyString("mute") ?? "?")
            + " · audio-device=" + (_client.GetPropertyString("audio-device") ?? "?")
            + " · ao=" + (_client.GetPropertyString("ao") ?? "(none)")
            + " · out=" + (_client.GetPropertyString("audio-out-params") ?? "(none)"));
        // 排队期间可能换了装载或换了出画口：认账前再对一次。
        _ui.TryEnqueue(() =>
        {
            if (ReferenceEquals(_anglePresenter, current) && _client.Generation == generation
                && HasPresentedFrame(url))
            {
                FirstFrame?.Invoke(url);
            }
        });
    }

    /// <summary>
    /// mpv 日志转发。顺带做一件自愈的事：AAC（尤其隐式 SBR 的 HE-AAC）被坏帧打挂时，
    /// ffmpeg 会吐 `ffmpeg/audio: aac: … invalid`，之后就表现为「有画面没声音」——
    /// 每轮装载最多重建一次音轨（aid no → auto），强制换一个干净的音频解码器与输出。
    /// </summary>
    private void OnMpvLog(string message)
    {
        if (MpvSwitchTrace.Current is { } trace)
        {
            bool underrun = message.Contains("Under-run", StringComparison.OrdinalIgnoreCase);
            bool decode = message.Contains("ffmpeg/audio", StringComparison.Ordinal);
            if (underrun || decode)
            {
                trace.Mark("mpv.audio.warn", core: _traceCore, gen: _client.Generation,
                    data: underrun ? "kind=underrun" : "kind=decode");
            }
            else if (message.Contains("not being called or stuck", StringComparison.OrdinalIgnoreCase))
            {
                trace.Mark("mpv.vo.warn", core: _traceCore, gen: _client.Generation, data: "kind=render-wait");
            }
            else if (message.Contains("desynchron", StringComparison.OrdinalIgnoreCase))
            {
                trace.Mark("mpv.vo.warn", core: _traceCore, gen: _client.Generation, data: "kind=av-desync");
            }
        }
        MfLog.Write("mpv: " + message);

        if (_audioRecoveries > 0 || !_audioEnabled
            || !message.Contains("ffmpeg/audio", StringComparison.Ordinal))
        {
            return;
        }

        _audioRecoveries++;
        MfLog.Write("mpv: 音频解码报错 → 重建音轨（aid no → auto）");
        _client.SetAudioEnabled(false);
        _ = Task.Delay(160).ContinueWith(_ => _ui.TryEnqueue(() =>
        {
            if (_disposed || !_audioEnabled)
            {
                return;
            }

            _client.SetAudioEnabled(true);
            MfLog.Write("mpv: 音轨已重建 · aid=" + (_client.GetPropertyString("aid") ?? "?")
                + " · ao=" + (_client.GetPropertyString("ao") ?? "?")
                + " · out=" + (_client.GetPropertyString("audio-out-params") ?? "(none)"));
        }));
    }

    /// <summary>
    /// 硬件解码开关（对应设置里的「硬件解码」）。mpv 档恒为
    /// <c>d3d11va</c> + <c>gpu-hwdec-interop=d3d11-egl</c>：解码与出画都在 GPU 内，不看这个开关；
    /// 诊断可用 <c>WDY_MPV_HWDEC</c> 覆盖。
    /// </summary>
    public void SetHardwareDecoding(bool enabled)
    {
        _ = enabled;   // 开关对零拷贝档无效，保留参数只为门面口径统一
#if HAS_UNO
        string mode = Environment.GetEnvironmentVariable("WDY_MPV_HWDEC") ?? "vaapi-copy";
        _client.SetPropertyString("hwdec", mode);
#else
        string mode = Environment.GetEnvironmentVariable("WDY_MPV_HWDEC") ?? "d3d11va";
        _client.SetPropertyString("hwdec", mode);
        _client.SetPropertyString("gpu-hwdec-interop", "d3d11-egl");
#endif
        MfLog.Write("mpv: hwdec → " + mode);
    }

    // ── mpv 事件 ────────────────────────────────────────────────────────────

    private void OnSnapshot(MpvSnapshot snapshot)
    {
        lock (_revealGate)
        {
            if (snapshot.Generation == _client.Generation)
            {
                if (snapshot.PositionObserved && snapshot.PositionSeconds > _maxPositionSeconds)
                {
                    _maxPositionSeconds = snapshot.PositionSeconds;
                }

                if (snapshot.PlaybackRestarts > _restartSeen)
                {
                    _restartSeen = snapshot.PlaybackRestarts;
                    _sawRestart = true;
                }
            }
        }

        CheckStartSeek(snapshot);

        MediaPlaybackState next = MapState(snapshot.State);
        if (MpvSwitchTrace.Current is { } trace)
        {
            long generation = _client.Generation;
            if (next != _lastState)
            {
                trace.Mark("mpv.state", core: _traceCore, gen: generation,
                    data: FormattableString.Invariant($"state={snapshot.State} pos={snapshot.PositionSeconds:F3} loaded={(snapshot.FileLoaded ? 1 : 0)}"));
            }
            if (snapshot.Generation == generation && snapshot.FileLoaded && snapshot.State == MpvPlaybackState.Playing
                && !_ui.HasThreadAccess)
            {
                long now = Stopwatch.GetTimestamp();
                long last = Volatile.Read(ref _lastTracePositionTick);
                if (Stopwatch.GetElapsedTime(last, now).TotalMilliseconds >= 50
                    && Interlocked.CompareExchange(ref _lastTracePositionTick, now, last) == last)
                {
                    trace.Record("mpv.clock", now, now, core: _traceCore, gen: generation,
                        data: FormattableString.Invariant($"pos={snapshot.PositionSeconds:F3} state={snapshot.State}"));
                }
            }
        }
        if (next == _lastState)
        {
            return;
        }

        _lastState = next;
        _ui.TryEnqueue(() => StateChanged?.Invoke());
    }

    /// <summary>
    /// start= 没落地才补一次 seek（计划 §2.2）：先等 time-pos 的真实读数，
    /// 落到起点附近就销账；明显没落（仍停在 0）才发一次，避免和 per-file start 打架。
    /// </summary>
    private void CheckStartSeek(MpvSnapshot snapshot)
    {
        if (_disposed || !snapshot.FileLoaded || snapshot.Generation != _client.Generation)
        {
            return;
        }

        double start;
        lock (_revealGate)
        {
            if (_startSeekTried)
            {
                return;
            }

            start = _loadStartSeconds;
            if (start <= 0.5 || !snapshot.PositionObserved)
            {
                return;
            }

            if (snapshot.PositionSeconds >= start - 1.0)
            {
                _startSeekTried = true;
                return;
            }

            _startSeekTried = true;
        }

        MfLog.Write($"mpv: 起播点未落（{snapshot.PositionSeconds:F2}s < {start:F2}s）→ 补一次 seek");
        _client.Seek(start);
    }

    private void OnEndFile(MpvEndFileReason reason, int error)
    {
        long generation = _client.Generation;
        MpvSwitchTrace.Current?.Mark("mpv.end", core: _traceCore, gen: generation,
            data: $"reason={reason} error={error}");
        MfLog.Write($"mpv: end-file reason={reason} error={error}");
        switch (reason)
        {
            case MpvEndFileReason.Eof:
                _ui.TryEnqueue(() => Ended?.Invoke());
                break;

            case MpvEndFileReason.Error:
                string detail = "mpv end-file error=" + error;
                // 槽池把旧会话从页上摘下时 mpv 也会报 end-file Error(-15)；这条事件经 UI
                // 队列迟到，正好落在新条目的装载窗口里，曾被当成"新条播不出"上屏。
                // 代次变了（同一会话已装新文件）或会话已被摘下（没人订阅 Failed）都不上报。
                _ui.TryEnqueue(() => ReportFailure(detail, generation, error));
                break;

            // Stop / Quit / Redirect 都不是自然播完：换了源或用户停了，不推页面。
        }
    }

    /// <summary>Error 的 end-file 可能来自已退场的旧会话：代次/归属对不上就只记日志。</summary>
    private void ReportFailure(string detail, long generation, int error)
    {
        bool stale = _disposed || _client.Generation != generation || Failed is null;
        if (stale)
        {
            MfLog.Write($"mpv: 丢弃旧会话 end-file error={error}"
                + $"（gen {generation}→{_client.Generation} · 订阅 {(Failed is null ? "无" : "有")}）");
            return;
        }

        Failed?.Invoke(detail);
    }

    // ── 自动去黑边 ──────────────────────────────────────────────────────────

    private void PrepareAutoCropForNewFile(string url, string? cacheKey)
    {
        StopProbeTimer();
        _borderDetector.Reset();
        _probeRequests = 0;
        _cropAppliedForGeneration = false;
        _lastRenderSizeChangeTick = 0;
        _lastVsrScaleChangeTick = 0;
        _lastRenderPixelWidth = 0;
        _lastRenderPixelHeight = 0;
        _autoCropKey = string.IsNullOrWhiteSpace(cacheKey) ? CacheKeyOf(url) : cacheKey;

        if (UsePresenterGpuCrop)
        {
            // presenter 必须拿到完整源帧，不能沿用 video-crop 缓存。
            _hasPendingCrop = false;
            _pendingCropRatio = null;
            ClearVideoCrop();
            return;
        }

        _hasPendingCrop = AutoCropCache.TryGetValue(_autoCropKey, out VideoCropRatio? ratio);
        _pendingCropRatio = ratio;
        // video-crop 会跨 loadfile 保留；新文件必须先清，否则拿上一条的裁剪框。
        ClearVideoCrop();
        if (_hasPendingCrop)
        {
            MfLog.Write($"mpv-crop: 命中缓存 {_autoCropKey} → {(ratio is null ? "无黑边" : ratio.ToString())}");
        }
    }

    private void TryApplyPendingCrop()
    {
        if (UsePresenterGpuCrop)
        {
            return;
        }
        if (!_autoCropEnabled || !_hasPendingCrop || _cropAppliedForGeneration)
        {
            return;
        }

        MpvSnapshot snapshot = _client.Snapshot;
        if (snapshot.VideoWidth <= 0 || snapshot.VideoHeight <= 0)
        {
            return;
        }

        _cropAppliedForGeneration = true;
        if (_pendingCropRatio is { } ratio)
        {
            ApplyVideoCrop(ratio.ToCrop(snapshot.VideoWidth, snapshot.VideoHeight));
        }
    }

    private void BeginAutoCropProbeIfNeeded()
    {
        if (UseMpvAutoCropForCurrent || UsePresenterGpuCrop)
        {
            return;
        }

        if (!_autoCropEnabled || _disposed || _hasPendingCrop || _borderDetector.HasDecision || _probeTimer is not null)
        {
            return;
        }

        MpvAnglePresenter? presenter = _anglePresenter;
        if (presenter is null || !presenter.HasPresentedFrame)
        {
            return;
        }

        MpvSnapshot snapshot = _client.Snapshot;
        if (!snapshot.FileLoaded || snapshot.VideoWidth <= 0)
        {
            return;
        }

        // VSR 会把整帧先放大；检测器要拿 VSR 之前的源帧判断黑边。
        // 只在这轮 6 个探针帧期间临时摘掉 VSR，拿到裁剪框后立刻按
        // 先裁后超分链恢复（见 ApplyVideoCrop / StopProbeTimer）。
        if (IsVsrActive)
        {
            try
            {
                _client.Command("vf", "set", string.Empty);
                _vsrProbeSuspended = true;
                MfLog.Write("mpv-crop: 源帧采样临时关闭 VSR");
            }
            catch (Exception ex)
            {
                MfLog.Write("mpv-crop: 源帧采样关 VSR 失败 · " + ex.GetType().Name + " · " + ex.Message);
            }
        }

        _probeRequests = 0;
        _probeStartedTick = Environment.TickCount64;
        _probeFinished = false;
        _probeTimer = _ui.CreateTimer();
        // 探针只取开播初期几帧；50ms 一拍比 100ms 少一半起播等待，
        // 仍高于 30fps 的新帧间隔，不会在同一帧上重复采样。
        _probeTimer.Interval = TimeSpan.FromMilliseconds(50);
        _probeTimer.IsRepeating = true;
        _probeTimer.Tick += (_, _) => OnProbeTick();
        _probeTimer.Start();
        MfLog.Write($"mpv-crop: 开始采样 {_autoCropKey} · {snapshot.VideoWidth}x{snapshot.VideoHeight}");
    }

    private void OnProbeTick()
    {
        if (_disposed || !_autoCropEnabled || _anglePresenter is null)
        {
            StopProbeTimer();
            return;
        }

        if (_borderDetector.HasDecision)
        {
            // 分析已在线程池算出结论：直接按这个结论收口，不能只停表，
            // 否则默认 StopProbeTimer 会先恢复整帧 VSR，再被队列里的
            // 最终裁后链覆盖，又多一次大纹理重建。
            VideoBorderDecision? decided = _borderDetector.Decision;
            if (decided is { } final)
            {
                FinishAutoCrop(final);
            }
            else
            {
                StopProbeTimer();
            }

            return;
        }

        if (_probeRequests >= 16 || Environment.TickCount64 - _probeStartedTick >= 5000)
        {
            FinishAutoCrop(_borderDetector.Finalize());
            return;
        }

        if (_anglePresenter.RequestProbeFrame())
        {
            _probeRequests++;
        }
    }

    private void OnProbeFrameReady(VideoProbeFrame frame)
    {
        if (_disposed || !_autoCropEnabled || _probeFinished
            || frame.Generation != _client.Generation)
        {
            return;
        }

        // 1024 长边的四边扫描放在线程池：探针帧回调原本在 UI 线程，
        // 6 帧逐像素分析会和舞台出画抢同一个线程，起播时看起来就是一拍卡顿。
        _ = Task.Run(() =>
        {
            if (_disposed || !_autoCropEnabled || _probeFinished
                || frame.Generation != _client.Generation)
            {
                return;
            }

            VideoBorderDecision? decision;
            lock (_probeAnalyzeGate)
            {
                if (_probeFinished)
                {
                    return;
                }

                decision = _borderDetector.Accept(frame);
            }

            if (decision is { Status: not VideoBorderStatus.Pending } final
                && !_probeFinished
                && Interlocked.Exchange(ref _probeDecisionQueued, 1) == 0)
            {
                _ui.TryEnqueue(() => FinishAutoCrop(final));
            }
        });
    }

    private void FinishAutoCrop(VideoBorderDecision decision)
    {
        if (_probeFinished)
        {
            return;
        }

        _probeFinished = true;
        _probeDecisionQueued = 0;
        long probeMs = _probeStartedTick > 0
            ? Environment.TickCount64 - _probeStartedTick
            : 0;
        MfLog.Write($"mpv-crop: 采样结束 {probeMs}ms · {decision.Status} · 样本 {decision.Samples} · {_autoCropKey}");

        // 检测结束时不要先恢复整帧 VSR 再裁：那会让 mpv 配置一次
        // 整帧 VSR（1440x2574 -> 2880x5148），随后又切裁后 VSR
        // （2880x1616），多了一次大纹理重建。这里只停止探针，最终链由
        // 下面的分支一次提交：有黑边直接上裁后 VSR，无黑边才恢复整帧。
        StopProbeTimer(restoreVsr: false);
        if (!_autoCropEnabled)
        {
            RestoreVsrAfterProbe();
            return;
        }

        bool wasVsrSuspended = _vsrProbeSuspended;
        MpvSnapshot snapshot = _client.Snapshot;
        switch (decision.Status)
        {
            case VideoBorderStatus.Cropped when decision.Crop is { } crop:
                MfLog.Write($"mpv-crop: 判定裁边 {crop} · 样本 {decision.Samples} · {_autoCropKey}");
                ApplyVideoCrop(crop);
                _vsrProbeSuspended = false;
                if (wasVsrSuspended && IsVsrActive)
                {
                    MfLog.Write("mpv-crop: 源帧采样结束，直接提交裁后 VSR（跳过整帧 VSR）");
                }
                if (snapshot.VideoWidth > 0 && snapshot.VideoHeight > 0 && _autoCropKey.Length > 0)
                {
                    AutoCropCache[_autoCropKey] = VideoCropRatio.FromCrop(crop, snapshot.VideoWidth, snapshot.VideoHeight);
                }

                break;

            case VideoBorderStatus.NoBars:
                if (_autoCropKey.Length > 0)
                {
                    AutoCropCache[_autoCropKey] = null;
                }

                MfLog.Write($"mpv-crop: 判定无黑边 · 样本 {decision.Samples} · {_autoCropKey}");
                RestoreVsrAfterProbe();
                break;

            default:
                MfLog.Write($"mpv-crop: 放弃（{decision.Reason}）· 样本 {decision.Samples} · {_autoCropKey}");
                RestoreVsrAfterProbe();
                break;
        }
    }

    private void ApplyVideoCrop(VideoCrop crop)
    {
        if (_appliedCrop == crop && (!IsVsrActive || _videoSuperResolutionApplied))
        {
            return;
        }

        if (IsVsrActive)
        {
            // 先裁后超分：crop 放在 d3d11vpp 前面，VSR 只处理裁后的内容。
            // video-crop 是 VO 输出阶段的第二道裁剪，必须先清掉，否则它会
            // 盖住滤镜链里 crop 的结果。
            string chain = BuildVsrFilterChain(crop);
            try
            {
                _client.SetPropertyString("video-crop", string.Empty);
                _client.SetPropertyString("vf", chain);
                _appliedCrop = crop;
                _vsrProbeSuspended = false;
                _videoSuperResolutionApplied = true;
                _anglePresenter?.RequestRedraw();
                MfLog.Write($"mpv-crop: 应用（先裁后超分） {crop} → vf={chain}");
            }
            catch (Exception ex)
            {
                // 某些片源的 crop 尺寸/帧格式会让 vf 重建失败；这时绝不能把
                // VSR 留空（用户看到的就是“裁剪后没有超分”）。回退整帧 VSR，
                // 宁可暂时保留黑边，也不要把超分功能丢掉。
                MfLog.Write("mpv-crop: 先裁后超分失败，回退整帧 VSR · " + ex.GetType().Name + " · " + ex.Message);
                _appliedCrop = null;
                _vsrProbeSuspended = false;
                _videoSuperResolutionApplied = false;
                TrySetVsrChain(BuildVsrFilterChain(null), "回退整帧 VSR");
                _anglePresenter?.RequestRedraw();
            }

            return;
        }

        try
        {
            _client.SetPropertyString("video-crop", crop.ToString());
            _appliedCrop = crop;
            _anglePresenter?.RequestRedraw();
            MfLog.Write($"mpv-crop: 应用 {crop} · dwidth={_client.GetPropertyString("dwidth") ?? "?"} dheight={_client.GetPropertyString("dheight") ?? "?"}");
        }
        catch (Exception ex)
        {
            MfLog.Write("mpv-crop: 应用失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private bool TrySetVsrChain(string chain, string label)
    {
        try
        {
            _client.SetPropertyString("vf", chain);
            _videoSuperResolutionApplied = true;
            MfLog.Write($"mpv-crop: {label} 成功 · vf={chain}");
            return true;
        }
        catch (Exception ex)
        {
            _videoSuperResolutionApplied = false;
            MfLog.Write($"mpv-crop: {label} 失败 · " + ex.GetType().Name + " · " + ex.Message);
            return false;
        }
    }

    private void ClearVideoCrop()
    {
        if (_appliedCrop is null)
        {
            return;
        }

        try
        {
            _client.SetPropertyString("video-crop", string.Empty);
            if (IsVsrActive && !TrySetVsrChain(BuildVsrFilterChain(null), "恢复 VSR 整帧链"))
            {
                MfLog.Write("mpv-crop: 清除后 VSR 恢复失败");
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("mpv-crop: 清除失败 " + ex.GetType().Name + " · " + ex.Message);
        }

        _appliedCrop = null;
        _anglePresenter?.RequestRedraw();
    }

    private void StopProbeTimer(bool restoreVsr = true)
    {
        _probeTimer?.Stop();
        _probeTimer = null;

        if (restoreVsr)
        {
            RestoreVsrAfterProbe();
        }
    }

    /// <summary>
    /// 源帧探针期间 VSR 被临时摘掉；只有本轮结论是“无黑边/放弃”时才
    /// 恢复整帧 VSR。有黑边的路径由 ApplyVideoCrop 直接提交裁后 VSR。
    /// </summary>
    private void RestoreVsrAfterProbe()
    {
        if (!_vsrProbeSuspended)
        {
            return;
        }

        _vsrProbeSuspended = false;
        if (!IsVsrActive)
        {
            return;
        }

        TrySetVsrChain(BuildVsrFilterChain(null), "源帧采样结束，恢复 VSR 整帧链");
    }

    private static string CacheKeyOf(string url)
    {
        // 抖音播放地址的 query 里有 video_id；只拿 ? 前面的路径会把所有视频
        // 归成同一个 https://www.douyin.com/aweme/v1/play/ —— 上一条视频的
        // 裁边比例会命中到下一条（实测把 576x1030 的上下黑边视频误命中成
        // 1024x558 的比例，最终只裁掉顶部 32px）。优先用 video_id/item_id，
        // 没有稳定字段时退回完整 URL，宁可多探测一次也不跨视频复用。
        int query = url.IndexOf('?', StringComparison.Ordinal);
        if (query < 0 || query + 1 >= url.Length)
        {
            return url;
        }

        foreach (string pair in url[(query + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                continue;
            }

            string key = pair[..eq];
            if (key is "video_id" or "item_id" or "aweme_id")
            {
                string value = Uri.UnescapeDataString(pair[(eq + 1)..]);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }
        }

        return url;
    }

    // ── 选项与清理 ──────────────────────────────────────────────────────────

    private MpvOptions CreateOptions()
    {
        // Headless(audio:true, video:true) 已给 vo=libmpv / idle=yes / 输入禁用。
        // ao 显式点名 wasapi：实测这个 libmpv 的 ao=auto 选不中任何驱动
        // （日志 "Audio output auto not found"），而 wasapi 驱动本身在包里。
        var options = MpvOptions.Headless(audio: true, video: true)
#if HAS_UNO
            // Linux：Pulse/PipeWire 由 mpv 自己探。默认 vaapi-copy：解码在 GPU、
            // 回拷内存；GL sink 再把这一帧直画进共享纹理（渲染侧零拷贝）。
            // 直出 vaapi(dmabuf) 需要 X11/DRM interop，LGPL 构建暂不可用。
            .Set("ao", "auto,pulse,alsa")
            .Set("hwdec", Environment.GetEnvironmentVariable("WDY_MPV_HWDEC")
                ?? "vaapi-copy")
#else
            .Set("ao", "wasapi,dsound,sdl")
            .Set("hwdec", Environment.GetEnvironmentVariable("WDY_MPV_HWDEC") ?? "d3d11va")
            .Set("gpu-hwdec-interop", "d3d11-egl")
#endif
            // 别把 UA 塞进 http-header-fields：那条选项按逗号分隔，UA 里的 "(KHTML, like Gecko)"
            // 会被劈成两半，请求立即变成 400 Bad Request（2026-11-25 实测）。UA 走 mpv 自己的选项。
            .Set("user-agent", MediaHttp.UserAgent)
            .Set("http-header-fields", $"Referer: {MediaHttp.Origin}")
            .Set("cache", "yes")
            // 之前只开 cache 不设上限，mpv 默认前/后缓存按百 MB 级走；三个 client（台上/候下/预览）
            // 就能把提交推到 1GB 以上，而这些页里大半是已经播过的旧数据。上限按 1080p 每段几秒估算：
            // 64MB 前向足够扛突发，16MB 回退够拖动回看；实测换台/拖动是否回退见 mf.log 的 Under-run。
            .Set("demuxer-max-bytes", "32MiB")
            .Set("demuxer-max-back-bytes", "8MiB");

        // 自定义 libmpv 才有 video-auto-crop；用环境变量隔离，旧包默认不进这条路。
        // 超分会话不用 native 自动裁剪（VSR 改变帧尺寸后 native probe 会失效），
        // 改由 MpvStageBackend 的应用层探针 + video-crop 接。
        if (UseMpvAutoCropForCurrent)
        {
            // 显式写 no，避免自定义 libmpv 的默认值/上一次会话状态让关闭不彻底。
            options.Set("video-auto-crop", _autoCropEnabled ? "yes" : "no");
        }

        // mpv 自己发 HTTP（不经 HttpRangeStream），媒体范畴勾上时单独给它挂代理。
        if (ProxyConfig.IsEnabled(ProxyConfig.ScopeMedia) && ProxyConfig.Address is { } proxy)
        {
            options.Set("http-proxy", proxy.ToString());
        }

        // 诊断开关：WDY_MPV_LOG=info 时可看到 "VO: [libmpv] ... d3d11[nv12]" 这类信息
        string? logLevel = Environment.GetEnvironmentVariable("WDY_MPV_LOG");
        if (!string.IsNullOrWhiteSpace(logLevel))
        {
            options.LogAt(logLevel);
        }

        AppendVideoSuperResolutionOptions(options);
        return options;
    }

    /// <summary>
    /// 创建 mpv 实例时把超分挂上。主舞台的档在构造函数里已定；预览卡/直播默认 Off。
    /// VSR 走 <c>d3d11vpp</c>（NVIDIA/Intel 驱动级），通用档走随包的 FSR/Anime4K 着色器。
    /// </summary>
    private void AppendVideoSuperResolutionOptions(MpvOptions options)
    {
#if HAS_UNO
        // Uno 档主舞台默认走 SW 出帧，没有 gl_video 的 GL 着色器链；这一档不接超分。
        _ = options;
#else
        string effective = VideoSuperResolutions.Resolve(_videoSuperResolution);
        if (effective is VideoSuperResolutions.NvidiaTag or VideoSuperResolutions.IntelTag)
        {
            string mode = effective == VideoSuperResolutions.NvidiaTag ? "nvidia" : "intel";
            string chain = BuildVsrFilterChain(null);
            options.Set("vf", chain);
            _videoSuperResolutionApplied = true;
            MfLog.Write($"mpv: 超分装配 VSR · vf={chain}");
            return;
        }

        IReadOnlyList<string> shaderPaths = VideoSuperResolutions.ShaderPathsFor(effective);
        if (shaderPaths.Count == 0)
        {
            return;
        }

        string? missing = null;
        foreach (string path in shaderPaths)
        {
            if (!File.Exists(path))
            {
                missing = path;
                break;
            }
        }

        if (missing is not null)
        {
            MfLog.Write("mpv: 超分着色器不存在，保持关闭 · " + missing);
            return;
        }

        options.Set("glsl-shaders", string.Join(";", shaderPaths));
        _videoSuperResolutionApplied = true;
        MfLog.Write($"mpv: 超分装配 {ShaderLabel(effective)} · " + string.Join(";", shaderPaths));
#endif
    }

    private static string ShaderLabel(string effective) => effective switch
    {
        VideoSuperResolutions.Anime4KEfficiencyTag => "Anime4K·效率",
        VideoSuperResolutions.Anime4KQualityTag => "Anime4K·画质",
        _ => "FSR",
    };

    /// <summary>
    /// 运行期切换超分档：清掉上一档再挂新的。VSR 与 FSR 互斥，避免两条链一起抢 GPU。
    /// 返回的 rc 只用于日志，不抛——播放中换档失败应该退回原样，而不是把视频打停。
    /// </summary>
    public void SetVideoSuperResolution(string tag)
    {
#if HAS_UNO
        _ = tag;
        return;
#else
        if (_disposed)
        {
            return;
        }

        string normalized = VideoSuperResolutions.Normalize(tag);
        string before = VideoSuperResolutions.Resolve(_videoSuperResolution);
        string after = VideoSuperResolutions.Resolve(normalized);
        _videoSuperResolution = normalized;
        if (_videoSuperResolutionApplied && string.Equals(before, after, StringComparison.Ordinal))
        {
            return;
        }

        if ((normalized == VideoSuperResolutions.NvidiaTag
                || normalized == VideoSuperResolutions.AutoTag)
            && VideoSuperResolutions.HasNvidiaRtx
            && !VideoSuperResolutions.IsNvidiaDriverSuperResolutionEnabled)
        {
            MfLog.Write("mpv: NVIDIA 驱动超分未开启，回退 FSR 1.0");
        }

        try
        {
            // 先清两条链；命令失败（例如视频尚未配置）只记 rc，不阻断后续设置。
            int vfClear = _client.Command("vf", "set", string.Empty);
            int glslClear = _client.Command("change-list", "glsl-shaders", "clr", string.Empty);
            _videoSuperResolutionApplied = false;
            // 离开 VSR 时 _appliedCrop 还是旧 VSR 的源坐标；清掉这个缓存，
            // 否则切到 FSR/Anime4K 后 ApplyVideoCrop 会因相同 crop 早退，
            // 着色器链下没有裁剪，黑边会回来。
            ClearVideoCrop();

            if (after is VideoSuperResolutions.NvidiaTag or VideoSuperResolutions.IntelTag)
            {
                string mode = after == VideoSuperResolutions.NvidiaTag ? "nvidia" : "intel";
                int rc = _client.Command("vf", "set", BuildVsrFilterChain(_appliedCrop));
                _videoSuperResolutionApplied = rc >= 0;
                MfLog.Write($"mpv: 超分 → VSR({mode}) · rc={rc} · vf={_client.GetPropertyString("vf") ?? "?"}");
            }
            else if (after is VideoSuperResolutions.ShaderTag
                or VideoSuperResolutions.Anime4KEfficiencyTag
                or VideoSuperResolutions.Anime4KQualityTag)
            {
                IReadOnlyList<string> shaderPaths = VideoSuperResolutions.ShaderPathsFor(after);
                string? missing = null;
                foreach (string path in shaderPaths)
                {
                    if (!File.Exists(path))
                    {
                        missing = path;
                        break;
                    }
                }

                if (missing is not null)
                {
                    MfLog.Write($"mpv: 超分 → {ShaderLabel(after)} 跳过，着色器不存在 · {missing}");
                }
                else
                {
                    int rc = 0;
                    foreach (string path in shaderPaths)
                    {
                        rc = Math.Max(rc, _client.Command("change-list", "glsl-shaders", "append", path));
                    }

                    _videoSuperResolutionApplied = rc >= 0;
                    MfLog.Write($"mpv: 超分 → {ShaderLabel(after)} · rc={rc} · glsl={_client.GetPropertyString("glsl-shaders") ?? "?"}");
                }
            }
            else
            {
                MfLog.Write($"mpv: 超分 → 关闭 · vfClear={vfClear} glslClear={glslClear}");
            }

            SyncAutoCropModeForVideoSuperResolution();
        }
        catch (Exception ex)
        {
            MfLog.Write("mpv: 超分切换抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
#endif
    }

    /// <summary>设置页改 VSR 倍率：固定档立即重挂；Auto 交给窗口稳定逻辑。</summary>
    public void SetVideoSuperResolutionScale(string tag)
    {
        string normalized = VideoSuperResolutions.NormalizeScale(tag);
        _vsrScale = VideoSuperResolutions.ResolveScale(normalized);
        if (!IsVsrActive)
        {
            return;
        }

        // 固定档不等待窗口稳定/动态倍率条件：只要选的是 VSR 档，就把当前倍率
        // 直接落进 vf 链。_videoSuperResolutionApplied 还是 false 时（槽位刚借出、
        // 视频链还没配置）补一次完整装配，避免固定 2× 看起来没开超分。
        if (!_videoSuperResolutionApplied)
        {
            SetVideoSuperResolution(_videoSuperResolution);
            return;
        }

        TrySetVsrChain(BuildVsrFilterChain(_appliedCrop), "设置倍率");
    }

    /// <summary>
    /// 超分档变化后切换自动裁剪来源：VSR/着色器会话走应用层小帧探针，
    /// 关掉超分再回到 native VO 自动裁剪。已经在放的文件立即重开一轮检测。
    /// </summary>
    private void SyncAutoCropModeForVideoSuperResolution()
    {
        if (!UseMpvAutoCrop || UsePresenterGpuCrop)
        {
            return;
        }

        // 用户把“去除黑边”关掉时，切超分档也不能把 native 自动裁剪重新打开。
        bool useNative = UseMpvAutoCropForCurrent && _autoCropEnabled;
        try
        {
            _client.SetPropertyString("video-auto-crop", useNative ? "yes" : "no");
        }
        catch (Exception ex)
        {
            MfLog.Write("mpv-crop: 切换超分/自动裁剪组合失败 · " + ex.GetType().Name + " · " + ex.Message);
            return;
        }

        StopProbeTimer();
        _borderDetector.Reset();
        _hasPendingCrop = false;
        _pendingCropRatio = null;
        _cropAppliedForGeneration = false;
        if (useNative)
        {
            // 从应用层 video-crop 切回 native 自动裁剪时，先把手动 crop 清掉；
            // apply_video_crop() 对 manual crop 优先，残留会把 native 结果盖住。
            ClearVideoCrop();
        }
        else if (_autoCropEnabled && _anglePresenter is { HasPresentedFrame: true })
        {
            BeginAutoCropProbeIfNeeded();
        }
    }

    /// <summary>日志只留媒体代号：签名查询串不进日志。</summary>
    private static string SafeUrl(string url)
    {
        int cut = url.IndexOf('?', StringComparison.Ordinal);
        string bare = cut > 0 ? url[..cut] : url;
        return bare.Length > 90 ? bare[..90] + "…" : bare;
    }

    private static MediaPlaybackState MapState(MpvPlaybackState state) => state switch
    {
        MpvPlaybackState.Loading => MediaPlaybackState.Opening,
        MpvPlaybackState.Playing => MediaPlaybackState.Playing,
        MpvPlaybackState.Paused => MediaPlaybackState.Paused,
        _ => MediaPlaybackState.None,
    };

    private MpvSwitchTrace.Span TraceSpan(string name, string data = "") =>
        MpvSwitchTrace.Current?.Measure(name, _anglePresenter?.TraceSinkId ?? 0, _traceCore, _client.Generation, data) ?? default;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        using var measured = TraceSpan("mpv.dispose-ui");
        _avTrace?.SetSink(0);
        _disposed = true;
        _pendingLoad = null;
        StopProbeTimer();
        Interlocked.Decrement(ref _liveSessions);
        MfLog.Write("mpv: 释放会话 · 剩 " + LiveSessions);
        if (_anglePresenter is not null)
        {
            _anglePresenter.Rendered -= OnAngleRendered;
            _anglePresenter.RenderContextReady -= OnRenderContextReady;
            _anglePresenter.ProbeFrameReady -= OnProbeFrameReady;
            if (_presenterFailed is not null)
            {
                _anglePresenter.Failed -= _presenterFailed;
            }

            _anglePresenter.Detach();
        }

        _anglePresenter = null;
        _presenterFailed = null;
        _client.SnapshotChanged -= OnSnapshot;
        _client.EndFile -= OnEndFile;
        _client.LogMessage -= OnMpvLog;
        if (_avTrace is null) _client.Dispose();
        else _avTrace.Close(_client.Dispose);
    }
}
