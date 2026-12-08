using System;
using Windows.Media.Core;
using Windows.Media.Playback;
using Microsoft.UI.Dispatching;
using WinDouYin.Mpv;

namespace WinDouYin.Controls;

/// <summary>两套播放后端。libVLC 3/4 与 MF Source Reader 实验档已清退（2026-11-25）。</summary>
public enum PlaybackBackend
{
    /// <summary>WinRT MediaPlayer + MediaPlayerElement，系统可以走 DXVA。</summary>
    MfHardware,

    /// <summary>libmpv（迁移档）：<c>WDY_PLAYBACK_BACKEND=mpv</c> 选中，出画走 ANGLE 零拷贝出口。</summary>
    Mpv,

    /// <summary>自研 Rust 播放核（P1）：<c>WDY_PLAYBACK_BACKEND=native</c> 选中，D3D11VA + composition swap chain。</summary>
    Native,
}

/// <summary>
/// 一次装载的播放意图（计划 §2.1）。候场页必须在装载时就停住：
/// 「先无条件起播、收到 Playing 再补停」会让同一条会话在 UI 线程上同步 pause，
/// 实测把前台出画顶出 150~180ms 的空档。
/// </summary>
public enum StagePlayIntent
{
    /// <summary>前台自动起播。</summary>
    Play,

    /// <summary>前台但保持用户暂停（暂停着换清晰度/重新加载）。</summary>
    Paused,

    /// <summary>候场：装载即暂停、不建音轨、不出声。</summary>
    Standby,
}

/// <summary>
/// 播放核门面。MfStageControl 那 9000 多行里 35 处读的是 <c>_player.PlaybackSession</c>，
/// 若为了换后端把它们逐个改成接口，弹幕/续播/倍速这些老逻辑全要回归一遍。
/// 这里让门面同时长得像 MediaPlayer：硬解时转发 WinRT PlaybackSession，mpv 时转发 MpvStageBackend，
/// 业务侧一行都不用动（只把字段类型换成本类）。
/// </summary>
public sealed class StageSession(StagePlayer owner)
{
    public TimeSpan Position
    {
        get => owner.GetPosition();
        set => owner.SetPosition(value);
    }

    public TimeSpan NaturalDuration => owner.GetDuration();

    public MediaPlaybackState PlaybackState => owner.GetState();

    public double PlaybackRate
    {
        get => owner.GetRate();
        set => owner.SetRate(value);
    }

    public uint NaturalVideoWidth => owner.GetVideoWidth();

    public uint NaturalVideoHeight => owner.GetVideoHeight();

    public bool CanSeek => owner.GetCanSeek();
}

/// <summary>
/// 两后端播放核：
/// · mpv 后端在手上 → libmpv（ANGLE 零拷贝出画，见 MpvStageBackend）；
/// · 否则 → WinRT MediaPlayer + MediaPlayerElement（系统可以走 DXVA）。
///
/// 2026-11-26 起 mpv 会话可以**由外面（槽位池）借入/退还**：MfStageControl 构造时先不建后端，
/// 推荐页按内存档位从池里领一枚接上；关注/朋友/分享这些没接池的宿主仍在首次装载时懒建一枚。
/// 一个 StagePlayer 同一时刻只接一个 mpv 会话，会话本身可在页面之间搬家（出画口跟着换）。
///
/// 软解时 MF 那条源**必须清掉**，否则它还在后台硬解，任务管理器的 Video Decode 不会归零。
///
/// 事件统一在 UI 线程抛出，两条链的事件形状在这里抹平。
/// </summary>
public sealed class StagePlayer
{
    /// <summary>
    /// mpv 是默认播放核（2026-11-25 起接管全部视频面）。<c>WDY_PLAYBACK_BACKEND=mf</c> 才退回
    /// 系统 MF（libmpv 初始化失败时也会自动落到这里，不让一面视频黑着）。
    /// </summary>
    private static readonly bool PreferMpv =
        !string.Equals(Environment.GetEnvironmentVariable("WDY_PLAYBACK_BACKEND"), "mf",
            StringComparison.OrdinalIgnoreCase);

    private readonly DispatcherQueue _ui;
    private readonly object _sourceMarker = new();
    private bool _suppressMf;
    private bool _hasSource;
    private string _url = string.Empty;
    private Stream? _rangeStream;
    private string? _localFallback;

    private MpvStageBackend? _mpv;
    private bool _mpvOwned;
    private NativeStageBackend? _native;
    private bool _nativeOwned;
    private MpvAnglePresenter? _angleSink;
    private bool _software;
    private bool _audioOn = true;
    private double _volume = 1;
    private bool _stageVideoSuperResolution;
    private string _videoSuperResolution = VideoSuperResolutions.OffTag;
    private string _videoSuperResolutionScale = VideoSuperResolutions.CurrentScaleTag;
    private bool _autoCropEnabled = MpvStageBackend.AutoCropPreference;
    private string _b2LiteShadowUrl = string.Empty;
    private IReadOnlyList<CropWorkCandidate> _playbackContext = Array.Empty<CropWorkCandidate>();

    /// <summary>硬解档那枚真正的 WinRT 播放器；MediaPlayerElement 只认它。</summary>
    public MediaPlayer Mf { get; } = new();

    /// <summary>
    /// 当前装到 Mf.Source 上的媒体项，带 SMTC 显示属性（标题/作者/封面）。
    /// 由装载链在 Open 之前用 SystemMediaSession.CreateItem 造好并赋上；SystemMediaSession
    /// 从活动舞台读它来更新元数据。mpv 档为 null（不走自动 SMTC）。
    /// </summary>
    public MediaPlaybackItem? SmtcItem { get; set; }

    /// <summary>
    /// mpv 会话。默认由构造/首次装载时创建；推荐页那套槽位池会先把它摘掉，改接池里的实例
    /// （见 <see cref="AttachMpv"/>）。为空时门面走 MF 回退档。
    /// </summary>
    public MpvStageBackend? Mpv => _mpv;

    /// <summary>P1 自研播放核（native 档）。</summary>
    public NativeStageBackend? Native => _native;

    /// <summary>当前是否有一枚外部播放核（mpv 或 native）。</summary>
    public bool HasMpv => _mpv is not null || _native is not null;

    /// <summary>当前外部后端（mpv/native）装载的地址。</summary>
    public string LoadedUrl => _mpv?.LoadedUrl ?? _native?.LoadedUrl ?? string.Empty;

    /// <summary>当前外部后端是否已经有上屏帧。</summary>
    public bool HasPresentedFrame(bool playing) =>
        _mpv?.HasPresentedFrame(_url) ?? _native?.HasPresentedFrame(playing) ?? false;

    public bool HasPresentedFrame(string url) =>
        _mpv?.HasPresentedFrame(url) ?? _native?.HasPresentedFrame(url) ?? false;

    /// <summary>当前外部后端的揭幕判据。</summary>
    public bool IsRevealReady => _mpv?.IsRevealReady() ?? _native?.IsRevealReady() ?? false;

    /// <summary>当前外部后端的缓存秒数（native 为 0）。</summary>
    public double CacheSeconds => _mpv?.CacheSeconds ?? _native?.CacheSeconds ?? 0;

    public string CacheNote() => _mpv?.CacheNote() ?? _native?.CacheNote() ?? string.Empty;

    /// <summary>
    /// 故意沿用 MediaPlayer 的属性名：MfStageControl 里 35 处 <c>_player.PlaybackSession</c>
    /// 原样保留即可，返回的这枚门面在两档下分别转发后端。
    /// </summary>
    public StageSession PlaybackSession { get; }

    /// <summary>
    /// 只要有 mpv 会话就走 mpv；没有就退回 MF。附件/摘除会当场改变这个值，
    /// 所以 MfStageControl 里的 <c>_player.Backend</c> 判断始终是当下真实的口径。
    /// </summary>
    public PlaybackBackend Backend => _native is not null
        ? PlaybackBackend.Native
        : (PreferMpv && _mpv is not null ? PlaybackBackend.Mpv : PlaybackBackend.MfHardware);

    /// <summary>业务侧仍在读这个 bool，保留语义：只要不是 MF 硬解就是"另一个出画口"。</summary>
    public bool Software => Backend != PlaybackBackend.MfHardware;

    /// <summary>
    /// 控件字段初始化器用：必须在 InitializeComponent() **之前**就建好。
    /// XAML 里弹幕速度滑块的初值 ValueChanged 会当场调到 ApplyDanmakuSpeed()，
    /// 那里要读 PlaybackSession；把门面挪进构造函数体会在那一刻撞上空引用（实测 NRE）。
    ///
    /// 默认建 mpv 后端：直播页/预览卡/小窗这些独立宿主都是 <c>new()</c>，它们没有槽位池。
    /// 舞台页用 <c>new(createBackend: false)</c>，等池子（或首次装载）再配会话。
    /// </summary>
    public StagePlayer() : this(DispatcherQueue.GetForCurrentThread()!, createBackend: true)
    {
    }

    public StagePlayer(bool createBackend) : this(DispatcherQueue.GetForCurrentThread()!, createBackend)
    {
    }

    public StagePlayer(DispatcherQueue ui) : this(ui, createBackend: true)
    {
    }

    public StagePlayer(DispatcherQueue ui, bool createBackend)
    {
        _ui = ui;
        PlaybackSession = new StageSession(this);

        // WinRT 的媒体事件从媒体线程抛，先转回 UI 线程
        Mf.MediaOpened += (_, _) => Post(Opened);
        Mf.MediaFailed += (_, e) =>
        {
            string detail = e.Error + " · " + e.ErrorMessage;
            Post(() => Failed?.Invoke(detail));
        };
        Mf.MediaEnded += (_, _) => Post(Ended);
        Mf.PlaybackSession.PlaybackStateChanged += (_, _) => Post(StateChanged);

        // SMTC 自动会话默认关：候场预载页/缓存页也有自己的 StagePlayer，若枚枚都注册，
        // 操作中心就会挂出一堆「未知应用 + 源码路径」的裸卡片（实测多出来那张就是这个）。
        // 只有被 SystemMediaSession.SetActive 选中的那枚才打开，保证只显示一张。
        // 注意这只影响 MfStageControl 这条链；直播页/图文页用的是自己的 MediaPlayer，不在此列。
        try
        {
            Mf.CommandManager.IsEnabled = false;
        }
        catch (Exception ex)
        {
            MfLog.Write("stage: 默认关 SMTC 会话抛了 " + ex.GetType().Name + " · " + ex.Message);
        }

        if (createBackend)
        {
            EnsureMpv(owned: true);
        }
    }

    public event Action? Opened;

    public event Action<string>? Failed;

    public event Action? Ended;

    public event Action? StateChanged;

    /// <summary>最近一次 mpv 首帧事件对应的 URL（MF 档为空）。宿主用它挡掉迟到的旧首帧事件。</summary>
    public string OpenedUrl { get; private set; } = string.Empty;

    /// <summary>
    /// 接一枚 mpv 会话（槽位池借出时用）。旧会话先解绑（出画口/事件），但不销毁——
    /// 它的所有者是池子；本门面只在 <paramref name="owned"/> 时负责 Dispose。
    /// </summary>
    public void AttachMpv(MpvStageBackend backend, bool owned = false)
    {
        if (ReferenceEquals(_mpv, backend))
        {
            ApplyMpvState();
            // 设置可能在两次接管之间才从磁盘加载完：同一枚会话也要补一次全局开关。
            _autoCropEnabled = MpvStageBackend.AutoCropPreference;
            _mpv.AutoCropEnabled = _autoCropEnabled;
            return;
        }

        DetachMpv(disposeOwned: true);
        _mpv = backend;
        _mpvOwned = owned;
        backend.FirstFrame += OnMpvFirstFrame;
        backend.Failed += OnMpvFailed;
        backend.Ended += OnMpvEnded;
        backend.StateChanged += OnMpvStateChanged;

        // 接上之前已经挂在门面上的音量/音轨/解码档，一律在这个会话上补一遍。
        ApplyMpvState();
        // 设置可能在后端创建后才从磁盘加载完；以全局偏好为准，避免 StagePlayer 的旧字段值把开关又打开。
        _autoCropEnabled = MpvStageBackend.AutoCropPreference;
        _mpv.AutoCropEnabled = _autoCropEnabled;
        if (_stageVideoSuperResolution)
        {
            _mpv.SetVideoSuperResolution(_videoSuperResolution);
            _mpv.SetVideoSuperResolutionScale(_videoSuperResolutionScale);
        }

        // 池里那枚会话可能已经装着同一个文件（暖槽）：把门面的“有源”账接回来。
        // 否则上台那一拍 `_player.Source is not null` 判 false，没人发 Play，
        // 画面就停在暖槽暂停的那一帧（计划 §2.4 的“升台只接管”）。
        if (!_hasSource && backend.LoadedUrl.Length > 0)
        {
            _hasSource = true;
        }

        // mpv 接管出画：MF 那条源必须清掉，否则 MF 还在后台硬解。
        if (Mf.Source is not null)
        {
            _suppressMf = true;
            try
            {
                Mf.Pause();
                Mf.Source = null;
            }
            finally
            {
                _suppressMf = false;
            }
        }

        MfLog.Write($"stage: mpv 会话接上 · 槽位来源={(owned ? "自建" : "池")} · url={Stub(_url)}");
    }

    /// <summary>摘掉当前 mpv 会话（不销毁池子借来的实例）。</summary>
    public void DetachMpv(bool disposeOwned = true)
    {
        MpvStageBackend? backend = _mpv;
        if (backend is null)
        {
            return;
        }

        backend.FirstFrame -= OnMpvFirstFrame;
        backend.Failed -= OnMpvFailed;
        backend.Ended -= OnMpvEnded;
        backend.StateChanged -= OnMpvStateChanged;
        backend.AttachAngleSink(null);
        _mpv = null;

        if (_mpvOwned && disposeOwned)
        {
            try
            {
                backend.Dispose();
            }
            catch (Exception ex)
            {
                MfLog.Write("stage: 释放自建 mpv 会话抛了 " + ex.GetType().Name + " · " + ex.Message);
            }
        }

        _mpvOwned = false;

        // 门面不再持有任何源：账上的「有源」如果还留着，页在换槽后调 Play/Standby 时会
        // 对着一枚没有文件的会话空放，或者让 `Source is not null` 这类老判断失真。
        _hasSource = false;
        _url = string.Empty;
        _rangeStream = null;
        _localFallback = null;
        SmtcItem = null;
        MfLog.Write("stage: mpv 会话摘下");
    }

    /// <summary>
    /// 懒建一枚 mpv 会话（没接池的宿主首次装载时走这里）。默认不重复建；
    /// 建不起来就留空，门面自动落回 MF，不让一面视频黑着。
    /// </summary>
    public bool EnsureMpv(bool owned = true)
    {
        if (_mpv is not null || _native is not null)
        {
            return true;
        }

        MfLog.Write("stage: backend env="
            + (Environment.GetEnvironmentVariable("WDY_PLAYBACK_BACKEND") ?? "(null)")
            + " nativeEnabled=" + NativeStageBackend.Enabled);

        if (NativeStageBackend.Enabled)
        {
            try
            {
                var backend = new NativeStageBackend();
                AttachNative(backend, owned);
                MfLog.Write("stage: native 后端就绪 · windouyin_player.dll");
                return true;
            }
            catch (Exception ex)
            {
                MfLog.Write("stage: native 后端初始化失败，回退 MF · "
                    + ex.GetType().Name + " · " + ex.Message);
                return false;
            }
        }

        if (!PreferMpv)
        {
            return false;
        }

        try
        {
            var backend = new MpvStageBackend(_ui, _stageVideoSuperResolution, MpvStageBackend.AutoCropPreference);
            AttachMpv(backend, owned);
            MfLog.Write("stage: mpv 后端就绪 · libmpv " + MpvClient.LoadedLibraryPath);
            return true;
        }
        catch (Exception ex)
        {
            MfLog.Write("stage: mpv 后端初始化失败，回退 MF · "
                + ex.GetType().Name + " · " + ex.Message);
            return false;
        }
    }

    /// <summary>接上 P1 自研播放核。</summary>
    public void AttachNative(NativeStageBackend backend, bool owned = false)
    {
        DetachNative(disposeOwned: true);
        _native = backend;
        _nativeOwned = owned;
        backend.FirstFrame += OnNativeFirstFrame;
        backend.Failed += OnNativeFailed;
        backend.Ended += OnNativeEnded;
        backend.StateChanged += OnNativeStateChanged;
        backend.AttachAngleSink(_angleSink);
        backend.SetAudioEnabled(_audioOn);
                backend.SetVolume(_volume);
                backend.SetAutoCropEnabled(_autoCropEnabled);
                backend.SetB2LiteShadowUrl(_b2LiteShadowUrl);
                backend.SetPlaybackContext(_playbackContext);
                MfLog.Write("stage: native 会话接上 · url=" + Stub(_url));
    }

    public void DetachNative(bool disposeOwned = true)
    {
        NativeStageBackend? backend = _native;
        if (backend is null)
        {
            return;
        }
        backend.FirstFrame -= OnNativeFirstFrame;
        backend.Failed -= OnNativeFailed;
        backend.Ended -= OnNativeEnded;
        backend.StateChanged -= OnNativeStateChanged;
        backend.AttachAngleSink(null);
        _native = null;
        if (_nativeOwned && disposeOwned)
        {
            try
            {
                backend.Dispose();
            }
            catch (Exception ex)
            {
                MfLog.Write("stage: 释放 native 会话抛了 " + ex.GetType().Name + " · " + ex.Message);
            }
        }
        _nativeOwned = false;
        _hasSource = false;
        _url = string.Empty;
        _rangeStream = null;
        _localFallback = null;
        SmtcItem = null;
        MfLog.Write("stage: native 会话摘下");
    }

    private void OnNativeFirstFrame()
    {
        if (_native is null)
        {
            return;
        }
        OpenedUrl = _native.LoadedUrl;
        Opened?.Invoke();
    }

    private void OnNativeFailed(string detail) => Post(() => Failed?.Invoke(detail));

    private void OnNativeEnded() => Post(Ended);

    private void OnNativeStateChanged() => Post(StateChanged);

    /// <summary>
    /// 保留旧代码里 `_player.Source is [not] null` 的写法；赋值 null 即拆台。
    /// </summary>
    public object? Source
    {
        get => _hasSource ? (Software ? _sourceMarker : Mf.Source) : null;
        set
        {
            if (value is null)
            {
                Close();
            }
            else if (value is MediaSource media)
            {
                Open(media, _url, _rangeStream, _localFallback);
            }
        }
    }

    /// <summary>
    /// 装一条源。mpv 档只认地址（mpv 自己取流），<paramref name="media"/> 给 null 即可；
    /// 硬解档必须给源。<paramref name="localFallback"/> 是 Range 失败时整段落地的临时文件路径（MF 档用）。
    ///
    /// <paramref name="startSeconds"/> 是续播落点：mpv 档把它作为 loadfile 的 per-file <c>start=</c>
    /// 一次带下去（不再先起播再从 0 跳），MF 档仍由舞台的 ApplyResumeSeek 链处理。
    /// <paramref name="intent"/> 是这一次装载的播放意图（前台自动播／保持暂停／候场）。
    /// <paramref name="forceReload"/> 要求真重开，不能命中同 URL 暖槽快路径。
    /// </summary>
    public void Open(MediaSource? media, string url, Stream? rangeStream = null, string? localFallback = null,
        MediaPlaybackItem? item = null, double startSeconds = 0, StagePlayIntent intent = StagePlayIntent.Play,
        bool forceReload = false, string? cacheKey = null)
    {
        _url = url;
        _rangeStream = rangeStream;
        _localFallback = localFallback;
        if (Backend == PlaybackBackend.Native)
        {
            _hasSource = true;
            _native!.Open(url, startSeconds, intent, forceReload, cacheKey);
            return;
        }
        if (Backend == PlaybackBackend.Mpv)
        {
            _hasSource = true;
            // mpv 自己取流：UA/Referer 走实例选项 http-header-fields（与旧 VLC 同口径）
            _mpv!.Open(url, startSeconds, intent, forceReload, cacheKey);
            return;
        }

        if (media is null)
        {
            return;
        }

        _hasSource = true;
        // 官方自动集成：给 MediaPlayer 一个带显示属性的 MediaPlaybackItem，系统 SMTC
        // 从它读标题/作者/封面。item 由 SystemMediaSession.CreateItem 造好并异步补封面。
        Mf.Source = item is not null ? (IMediaPlaybackSource)item : media;
    }

    public void Close()
    {
        _hasSource = false;
        _url = string.Empty;
        _rangeStream = null;   // 只是借用，不 Dispose；装载链自己在换台时收
        _localFallback = null;
        if (Backend == PlaybackBackend.Native)
        {
            _native!.Stop();
            return;
        }
        if (Backend == PlaybackBackend.Mpv)
        {
            _mpv!.Stop();
            return;
        }

        _suppressMf = true;
        Mf.Source = null;
        _suppressMf = false;
        SmtcItem = null;
    }

    /// <summary>
    /// 换源之前给 MF 一个明确的"拆旧拓扑"点：只把 <c>Mf.Source</c> 置 null，
    /// 不像 <see cref="Close"/> 那样重置 url / 流借用，也不 Dispose 任何源物。
    ///
    /// 为什么需要它：正常换台是 <c>Mf.Source = 新源</c> 直接覆盖，旧拓扑靠 WinRT 隐式异步拆除；
    /// 如果它拆不干净，DXVA/合成器表面就会一条条叠在进程里，而这正好落在分区记账看不见的地方。
    /// 旧 MediaSource 仍走待葬队列延后 Dispose，所以没有 RO_E_CLOSED 的风险。
    ///
    /// 默认不调用，由 <c>WDY_MEM_DETACH=1</c> 打开做对照；真机确认播放无回归前不要改成默认。
    /// </summary>
    public void Detach()
    {
        if (Backend != PlaybackBackend.MfHardware || Mf.Source is null)
        {
            return;
        }

        try
        {
            _suppressMf = true;
            Mf.Source = null;
        }
        catch (Exception ex)
        {
            MfLog.Write("stage: 换源前拆旧拓扑抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            _suppressMf = false;
        }
    }

    public void Play()
    {
        if (Backend == PlaybackBackend.Native)
        {
            _native!.Play();
            return;
        }
        if (Backend == PlaybackBackend.Mpv)
        {
            _mpv!.Play();
            return;
        }

        Mf.Play();
    }

    /// <summary>循环播放：MF 走 IsLoopingEnabled，mpv 走 loop-file（候选页静音预览用）。</summary>
    public void SetLoop(bool loop)
    {
        Mf.IsLoopingEnabled = loop;
        _mpv?.SetLoop(loop);
        _native?.SetLoop(loop);
    }

    public void Pause()
    {
        if (Backend == PlaybackBackend.Native)
        {
            _native!.Pause();
            return;
        }
        if (Backend == PlaybackBackend.Mpv)
        {
            _mpv!.Pause();
            return;
        }

        Mf.Pause();
    }

    /// <summary>
    /// 没有 mpv 会话时要不要把音量写到 MF 的 MediaPlayer 上。推荐页的池化页在没领到槽时
    /// 并不用 MF 放视频，写 Mf.Volume=0（候场静音）会把整个应用的音频会话组压到 0，
    /// 前台 mpv 跟着没声（2026-11-25 实测）。池化页把它关掉，音量只记账，等槽接上再落到 mpv。
    /// </summary>
    public bool MfVolumeAllowed { get; set; } = true;

    public double Volume
    {
        set
        {
            _volume = value;
            // mpv 档只写 mpv：同一进程里 MF 的 MediaPlayer 也要是 0.5 的话，候场页
            // 写 Mf.Volume=0 会把这条应用的音频会话组一起压到 0，前台 mpv 跟着没声
            // （2026-11-25 实测：前台 mpv 会话 volume=0.00，而 mpv 自己的 volume=50）。
            if (_native is not null)
            {
                _native.SetVolume(value);
                return;
            }
            if (_mpv is not null)
            {
                _mpv.Volume = value;
                return;
            }

            if (MfVolumeAllowed)
            {
                Mf.Volume = value;
            }
        }
    }

    /// <summary>
    /// 切后端。选中 mpv 时把 MF 的源清掉（关键，否则 MF 还在后台硬解）；
    /// 启动时定一次，运行期改开关也走这里（热切换）。
    /// </summary>
    public void SetMode(bool software)
    {
        _software = software;

        // mpv 档下「硬件解码」开关不再决定走不走 mpv，也不再影响 hwdec：
        // ANGLE 零拷贝档（angleSink: true）恒 d3d11va + gpu-hwdec-interop=d3d11-egl；
        // 只有软件帧档才看这个开关（d3d11va-copy / no）。
        _mpv?.SetHardwareDecoding(!software);

        // 优先级：显式开关 > 默认。mpv 只在 Mpv 真的建起来时才可选——初始化失败时自动落回 MF，
        // 不让一个环境变量把舞台钉死在起不来的后端上。
        if (Backend is PlaybackBackend.Mpv or PlaybackBackend.Native)
        {
            if (Mf.Source is not null)
            {
                _suppressMf = true;
                Mf.Pause();
                Mf.Source = null;
                _suppressMf = false;
            }
        }
    }

    /// <summary>mpv 零拷贝档的出画口（SwapChainPanel + ANGLE）。同一枚 presenter 全程复用。</summary>
    public void AttachAngleSink(MpvAnglePresenter? presenter)
    {
        _angleSink = presenter;
        _mpv?.AttachAngleSink(presenter);
        _native?.AttachAngleSink(presenter);
    }

    /// <summary>
    /// 主舞台专用：标记这枚门面要接管视频超分。预览卡/直播/小窗的门面不调，避免多个 mpv 实例
    /// 同时跑 VSR/着色器把 GPU 拉满。槽位池里的会话在挂上来时会按当前设置补一遍。
    /// </summary>
    public void EnableStageVideoSuperResolution() => _stageVideoSuperResolution = true;

    /// <summary>设置页改了超分档：落在这枚门面上；已经有 mpv 会话就当场重挂过滤链。</summary>
    public void SetVideoSuperResolution(string tag)
    {
        _videoSuperResolution = VideoSuperResolutions.Normalize(tag);
        if (_stageVideoSuperResolution)
        {
            _mpv?.SetVideoSuperResolution(_videoSuperResolution);
        }
    }

    /// <summary>设置页改自动去黑边：会话还没建时先记着，建/接会话时补应用。</summary>
    public void SetAutoCropEnabled(bool enabled)
    {
        _autoCropEnabled = enabled;
                MpvStageBackend.AutoCropPreference = enabled;
                _mpv?.AutoCropEnabled = enabled;
                _native?.SetAutoCropEnabled(enabled);
    }

    /// <summary>P4.5: native 档的静态内容裁剪；mpv 档由自己的自动裁剪链处理。</summary>
    public void SetContentRect(uint x, uint y, uint width, uint height)
        {
            _native?.SetContentRect(x, y, width, height);
        }

        /// <summary>给 native B2-Lite worker 的 540p/低码率 shadow 地址；空串回退主地址。</summary>
        public void SetB2LiteShadowUrl(string url)
        {
            _b2LiteShadowUrl = url ?? string.Empty;
            _native?.SetB2LiteShadowUrl(_b2LiteShadowUrl);
        }

        /// <summary>标准页维护的上下文；由 native 后端筛掉当前条并预计算邻居。</summary>
        public void SetPlaybackContext(IReadOnlyList<CropWorkCandidate>? context)
        {
            _playbackContext = context ?? Array.Empty<CropWorkCandidate>();
            _native?.SetPlaybackContext(_playbackContext);
        }

    /// <summary>设置页改 VSR 倍率：Auto 由舞台按窗口稳定逻辑处理，1.5/2 固定。</summary>
    public void SetVideoSuperResolutionScale(string tag)
    {
        _videoSuperResolutionScale = VideoSuperResolutions.NormalizeScale(tag);
        if (_stageVideoSuperResolution)
        {
            _mpv?.SetVideoSuperResolutionScale(_videoSuperResolutionScale);
        }
    }

    /// <summary>mpv 档音轨开关（候场预载时关掉，上台再开）。MF 档沿用音量静音，不走这条。</summary>
    public void SetAudioEnabled(bool on)
    {
        _audioOn = on;
        _mpv?.SetAudioEnabled(on);
        _native?.SetAudioEnabled(on);
    }

    internal TimeSpan GetPosition() => Backend switch
    {
        PlaybackBackend.Mpv => _mpv!.Position,
        PlaybackBackend.Native => TimeSpan.FromSeconds(_native!.Position),
        _ => Mf.PlaybackSession.Position,
    };

    internal void SetPosition(TimeSpan value)
    {
        if (Backend == PlaybackBackend.Native)
        {
            _native!.Seek(value.TotalSeconds);
            return;
        }
        if (Backend == PlaybackBackend.Mpv)
        {
            _mpv!.Seek(value);
            return;
        }

        Mf.PlaybackSession.Position = value;
    }

    internal TimeSpan GetDuration() => Backend switch
    {
        PlaybackBackend.Mpv => _mpv!.Duration,
        PlaybackBackend.Native => TimeSpan.FromSeconds(_native!.Duration),
        _ => Mf.PlaybackSession.NaturalDuration,
    };

    internal MediaPlaybackState GetState() => Backend switch
    {
        PlaybackBackend.Mpv => _mpv!.State,
        PlaybackBackend.Native => _native!.State,
        _ => Mf.PlaybackSession.PlaybackState,
    };

    internal double GetRate() => Backend switch
    {
        PlaybackBackend.Mpv => _mpv!.Rate,
        PlaybackBackend.Native => _native!.Rate,
        _ => Mf.PlaybackSession.PlaybackRate,
    };

    internal void SetRate(double value)
    {
        if (Backend == PlaybackBackend.Native)
        {
            _native!.Rate = value;
            return;
        }
        if (Backend == PlaybackBackend.Mpv)
        {
            _mpv!.Rate = value;
            return;
        }

        Mf.PlaybackSession.PlaybackRate = value;
    }

    internal uint GetVideoWidth() => Backend switch
    {
        PlaybackBackend.Mpv => _mpv!.VideoWidth,
        PlaybackBackend.Native => (uint)_native!.VideoWidth,
        _ => Mf.PlaybackSession.NaturalVideoWidth,
    };

    internal uint GetVideoHeight() => Backend switch
    {
        PlaybackBackend.Mpv => _mpv!.VideoHeight,
        PlaybackBackend.Native => (uint)_native!.VideoHeight,
        _ => Mf.PlaybackSession.NaturalVideoHeight,
    };

    internal bool GetCanSeek() => Backend switch
    {
        PlaybackBackend.Mpv => _mpv!.CanSeek,
        PlaybackBackend.Native => _native!.CanSeek,
        _ => Mf.PlaybackSession.CanSeek,
    };

    private void ApplyMpvState()
    {
        if (_mpv is null)
        {
            return;
        }

        _mpv.SetHardwareDecoding(!_software);
        _mpv.SetAudioEnabled(_audioOn);
        _mpv.Volume = _volume;
        _mpv.AttachAngleSink(_angleSink);
    }

    private void OnMpvFirstFrame(string url)
    {
        // 后端已在 UI 回调里复核该代次；不要再排队，让这枚首帧跨到下一次装载。
        if (_mpv is null)
        {
            return;
        }

        OpenedUrl = url;
        Opened?.Invoke();
    }

    private void OnMpvFailed(string detail) => Post(() => Failed?.Invoke(detail));

    private void OnMpvEnded() => Post(Ended);

    private void OnMpvStateChanged() => Post(StateChanged);

    private void Post(Action? handler)
    {
        if (handler is null || _suppressMf)
        {
            return;
        }

        _ui.TryEnqueue(() => handler());
    }

    private static string Stub(string url)
    {
        int cut = url.IndexOf('?', StringComparison.Ordinal);
        return cut > 0 ? url[..cut] : url;
    }

    /// <summary>
    /// 彻底释放（实况播放核这类自建门面，槽位池里的实例不归它管）。
    /// 先停源、摘出画口，再交给后端自己的 Dispose 关会话。
    /// </summary>
    public void Dispose()
    {
        DetachNative(disposeOwned: _nativeOwned);
        DetachMpv(disposeOwned: _mpvOwned);
        try
        {
            Mf.Pause();
            Mf.Source = null;
            Mf.Dispose();
        }
        catch (Exception ex)
        {
            MfLog.Write("stage: 释放 MF 播放器抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
    }
}