using System;
using System.Collections.Generic;
using Windows.Media.Core;
using Windows.Media.Playback;
using Microsoft.UI.Dispatching;
using WinDouYin.Contracts;
using WinDouYin.Service;

#if HAS_UNO
using NativeStageBackend = WinDouYin.Controls.MpvStageBackend;
#endif

namespace WinDouYin.Controls;

/// <summary>播放后端。libmpv 档已于 2026-12-09 清退（发布包不再带 libmpv 及独占件）。</summary>
public enum PlaybackBackend
{
    /// <summary>WinRT MediaPlayer + MediaPlayerElement，系统可以走 DXVA。native 起不来时的回退档。</summary>
    MfHardware,

    /// <summary>自研 C++ 播放核（P1）：D3D11VA + composition swap chain，默认档。</summary>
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
/// 这里让门面同时长得像 MediaPlayer：硬解时转发 WinRT PlaybackSession，native 时转发
/// <see cref="NativeStageBackend"/>，业务侧一行都不用动（只把字段类型换成本类）。
/// </summary>
public sealed class StageSession(StagePlayer owner)
{
    // 用户亲手给的跳转目标，在播放器真正到位前就是权威位置。
    // 以前这里直接读后端：native 的 seek 是异步合并的（Player::seek 只记目标、下一拍才应用），
    // 250ms 刷表会在新位置落地前把旧位置写回滑块，肉眼就是"跳过去→弹回来→再跳过去"。
    // 把这件事收在门面这一层，所有写入口和读表口自动同一口径，不需要在各处加豁免标记。
    private const double ArrivalToleranceSeconds = 0.75;
    private const int PendingSeekTimeoutMs = 5000;
    private double? _pendingSeconds;
    private long _pendingSinceMs;

    public TimeSpan Position
    {
        get
        {
            TimeSpan actual = owner.GetPosition();
            if (_pendingSeconds is not double target)
            {
                return actual;
            }

            if (Math.Abs(actual.TotalSeconds - target) <= ArrivalToleranceSeconds
                || Environment.TickCount64 - _pendingSinceMs > PendingSeekTimeoutMs)
            {
                // 已落地（或后端迟迟不认这笔）：把位置权交还播放器。
                _pendingSeconds = null;
                return actual;
            }

            return TimeSpan.FromSeconds(target);
        }
        set
        {
            owner.SetPosition(value);
            _pendingSeconds = value.TotalSeconds;
            _pendingSinceMs = Environment.TickCount64;
        }
    }

    /// <summary>换源/拆台时作废未落地的目标：旧流的目标不能认到新流上。</summary>
    internal void ClearPendingSeek() => _pendingSeconds = null;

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
/// 双后端播放核：
/// · native 自研核在手上 → C++ <c>windouyin_player.dll</c>（D3D11VA + composition swap chain，见 NativeStageBackend）；
/// · 否则 → WinRT MediaPlayer + MediaPlayerElement（系统可以走 DXVA）。
///
/// native 是默认播放核；<c>WDY_PLAYBACK_BACKEND=mf</c> 仅保留作调试回退，
/// native 初始化失败时也自动落到 MF，不让一面视频黑着。
///
/// 软解时 MF 那条源**必须清掉**，否则它还在后台硬解，任务管理器的 Video Decode 不会归零。
///
/// 事件统一在 UI 线程抛出，两条链的事件形状在这里抹平。
/// </summary>
public sealed class StagePlayer
{
    /// <summary>
    /// native 自研核是默认播放核；<c>WDY_PLAYBACK_BACKEND=mf</c> 仅保留作调试回退，
    /// native 初始化失败时自动落到 MF，不让一面视频黑着。
    /// </summary>
    private static readonly bool PreferMf =
        string.Equals(Environment.GetEnvironmentVariable("WDY_PLAYBACK_BACKEND"), "mf",
            StringComparison.OrdinalIgnoreCase);

    private readonly DispatcherQueue _ui;
    private readonly object _sourceMarker = new();
    private bool _suppressMf;
    private bool _hasSource;
    private string _url = string.Empty;
    private Stream? _rangeStream;
    private string? _localFallback;

    private NativeStageBackend? _native;
    private bool _nativeOwned;
    private StageFrameHost? _angleSink;
    private bool _software;
    private bool _audioOn = true;
    private double _volume = 1;
#if !HAS_UNO
    private bool _stageVideoSuperResolution;
    private string _videoSuperResolution = VideoSuperResolutions.OffTag;
    private string _videoSuperResolutionScale = VideoSuperResolutions.CurrentScaleTag;
    private bool _autoCropEnabled = NativeStageBackend.AutoCropPreference;
    private string _b2LiteShadowUrl = string.Empty;
    private IReadOnlyList<CropCandidate> _playbackContext = Array.Empty<CropCandidate>();

#endif
    /// <summary>硬解档那枚真正的 WinRT 播放器；MediaPlayerElement 只认它。</summary>
    public MediaPlayer Mf { get; } = new();

    /// <summary>
    /// 当前装到 Mf.Source 上的媒体项，带 SMTC 显示属性（标题/作者/封面）。
    /// 由装载链在 Open 之前用 SystemMediaSession.CreateItem 造好并赋上；SystemMediaSession
    /// 从活动舞台读它来更新元数据。native 档为 null（不走自动 SMTC）。
    /// </summary>
    public MediaPlaybackItem? SmtcItem { get; set; }

    /// <summary>P1 自研播放核（native 档）。空时门面走 MF 回退档。</summary>
    public NativeStageBackend? Native => _native;

    /// <summary>当前是否有一枚外部播放核（native）。</summary>
    public bool HasBackend => _native is not null;

    /// <summary>候场挂起/恢复标记（native 档）：幕外页释放解码管线，只留末帧表面。</summary>
    public void SetStageStandby(bool standby) => _native?.SetStandby(standby);

    /// <summary>当前外部后端装载的地址。</summary>
    public string LoadedUrl => _native?.LoadedUrl ?? string.Empty;

    /// <summary>当前外部后端是否已经有上屏帧。</summary>
    public bool HasPresentedFrame(bool playing) => _native?.HasPresentedFrame(playing) ?? false;

    public bool HasPresentedFrame(string url) => _native?.HasPresentedFrame(url) ?? false;

    /// <summary>当前外部后端的揭幕判据。</summary>
    public bool IsRevealReady => _native?.IsRevealReady() ?? false;

    /// <summary>当前外部后端的缓存秒数（native 为 0）。</summary>
    public double CacheSeconds => _native?.CacheSeconds ?? 0;

    public string CacheNote() => _native?.CacheNote() ?? string.Empty;

    /// <summary>
    /// 故意沿用 MediaPlayer 的属性名：MfStageControl 里 35 处 <c>_player.PlaybackSession</c>
    /// 原样保留即可，返回的这枚门面在两档下分别转发后端。
    /// </summary>
    public StageSession PlaybackSession { get; }

    /// <summary>
    /// 只要有 native 会话就走 native；没有就退回 MF。附件/摘除会当场改变这个值，
    /// 所以 MfStageControl 里的 <c>_player.Backend</c> 判断始终是当下真实的口径。
    /// </summary>
    public PlaybackBackend Backend => _native is not null
        ? PlaybackBackend.Native
        : PlaybackBackend.MfHardware;

    /// <summary>业务侧仍在读这个 bool，保留语义：只要不是 MF 硬解就是"另一个出画口"。</summary>
    public bool Software => Backend != PlaybackBackend.MfHardware;

    /// <summary>
    /// 控件字段初始化器用：必须在 InitializeComponent() **之前**就建好。
    /// XAML 里弹幕速度滑块的初值 ValueChanged 会当场调到 ApplyDanmakuSpeed()，
    /// 那里要读 PlaybackSession；把门面挪进构造函数体会在那一刻撞上空引用（实测 NRE）。
    ///
    /// 默认建 native 后端：直播页/预览卡/小窗这些独立宿主都是 <c>new()</c>。
    /// 舞台页用 <c>new(createBackend: false)</c>，等首次装载再配会话。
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
            EnsureBackend(owned: true);
        }
    }

    public event Action? Opened;

    public event Action<string>? Failed;

    public event Action? Ended;

    public event Action? StateChanged;

    /// <summary>最近一次 native 首帧事件对应的 URL（MF 档为空）。宿主用它挡掉迟到的旧首帧事件。</summary>
    public string OpenedUrl { get; private set; } = string.Empty;

    /// <summary>
    /// 懒建一枚 native 会话（宿主首次装载时走这里）。默认不重复建；
    /// 建不起来就留空，门面自动落回 MF，不让一面视频黑着。
    /// </summary>
    public bool EnsureBackend(bool owned = true)
    {
        if (_native is not null)
        {
            return true;
        }

        MfLog.Write("stage: backend env="
            + (Environment.GetEnvironmentVariable("WDY_PLAYBACK_BACKEND") ?? "(null)")
            + " decodeGpu=" + (Environment.GetEnvironmentVariable("WDY_DECODE_ADAPTER") ?? "Auto")
            + " nativeEnabled=" + NativeStageBackend.Enabled);

        if (PreferMf || !NativeStageBackend.Enabled)
        {
            return false;
        }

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
#if !HAS_UNO
        backend.SetAutoCropEnabled(_autoCropEnabled);
        backend.SetB2LiteShadowUrl(_b2LiteShadowUrl);
        backend.SetPlaybackContext(_playbackContext);
        if (_stageVideoSuperResolution)
        {
            backend.SetVideoSuperResolution(_videoSuperResolution);
            backend.SetVideoSuperResolutionScale(_videoSuperResolutionScale);
        }
#endif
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
    /// 装一条源。native 档只认地址（C++ 核自己取流），<paramref name="media"/> 给 null 即可；
    /// 硬解档必须给源。<paramref name="localFallback"/> 是 Range 失败时整段落地的临时文件路径（MF 档用）。
    ///
    /// <paramref name="startSeconds"/> 是续播落点：native 档随装载一次带下去（不再先起播再从 0 跳），
    /// MF 档仍由舞台的 ApplyResumeSeek 链处理。
    /// <paramref name="intent"/> 是这一次装载的播放意图（前台自动播／保持暂停／候场）。
    /// <paramref name="forceReload"/> 要求真重开，不能命中同 URL 暖槽快路径。
    /// </summary>
    public void Open(MediaSource? media, string url, Stream? rangeStream = null, string? localFallback = null,
        MediaPlaybackItem? item = null, double startSeconds = 0, StagePlayIntent intent = StagePlayIntent.Play,
        bool forceReload = false, string? cacheKey = null)
    {
        PlaybackSession.ClearPendingSeek();
        _url = url;
        _rangeStream = rangeStream;
        _localFallback = localFallback;
        if (Backend == PlaybackBackend.Native)
        {
            _hasSource = true;
            _native!.Open(url, startSeconds, intent, forceReload, cacheKey);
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
        PlaybackSession.ClearPendingSeek();
        _hasSource = false;
        _url = string.Empty;
        _rangeStream = null;   // 只是借用，不 Dispose；装载链自己在换台时收
        _localFallback = null;
        if (Backend == PlaybackBackend.Native)
        {
            _native!.Stop();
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

        Mf.Play();
    }

    /// <summary>循环播放：MF 走 IsLoopingEnabled，native 走它自己的 loop（候选页静音预览用）。</summary>
    public void SetLoop(bool loop)
    {
        Mf.IsLoopingEnabled = loop;
        _native?.SetLoop(loop);
    }

    public void Pause()
    {
        if (Backend == PlaybackBackend.Native)
        {
            _native!.Pause();
            return;
        }

        Mf.Pause();
    }

    /// <summary>
    /// 没有 native 会话时要不要把音量写到 MF 的 MediaPlayer 上。
    /// 写 Mf.Volume=0（候场静音）会把整个应用的音频会话组压到 0，前台会话跟着没声
    /// （2026-11-25 实测）。候场页把它关掉，音量只记账，等 native 接上再落。
    /// </summary>
    public bool MfVolumeAllowed { get; set; } = true;

    public double Volume
    {
        set
        {
            _volume = value;
            // native 档只写 native：同一进程里 MF 的 MediaPlayer 也要是 0.5 的话，候场页
            // 写 Mf.Volume=0 会把这条应用的音频会话组一起压到 0，前台跟着没声
            // （2026-11-25 实测：前台会话 volume=0.00，而核自己的 volume=50）。
            if (_native is not null)
            {
                _native.SetVolume(value);
                return;
            }

            if (MfVolumeAllowed)
            {
                Mf.Volume = value;
            }
        }
    }

    /// <summary>
    /// 切后端。选中外部播放核时把 MF 的源清掉（关键，否则 MF 还在后台硬解）；
    /// 启动时定一次，运行期改开关也走这里（热切换）。
    /// </summary>
    public void SetMode(bool software)
    {
        _software = software;

        // native 档的解码档由 DecodeGpuChoices 通过环境变量交给 C++ 核；这里只负责
        // 把 MF 那条源在外部核接管时清掉。
        if (Backend == PlaybackBackend.Native)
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

    /// <summary>native 核的出画口（D3D11 纹理接收侧）。同一枚 presenter 全程复用。</summary>
    public void AttachAngleSink(StageFrameHost? presenter)
    {
        _angleSink = presenter;
        _native?.AttachAngleSink(presenter);
    }

#if !HAS_UNO
    /// <summary>
    /// 主舞台专用：标记这枚门面要接管视频超分。预览卡/直播/小窗的门面不调，
    /// 避免多个会话同时跑 VSR/着色器把 GPU 拉满。
    /// native 核用自研 FSR 1.0（EASU+RCAS）；驱动 VSR/Anime4K 档在 native 下统一回 FSR。
    /// </summary>
    public void EnableStageVideoSuperResolution() => _stageVideoSuperResolution = true;

    /// <summary>设置页改了超分档：落在门面上，native 核按档启用 FSR。</summary>
    public void SetVideoSuperResolution(string tag)
    {
        _videoSuperResolution = VideoSuperResolutions.Normalize(tag);
        if (_stageVideoSuperResolution)
        {
            _native?.SetVideoSuperResolution(_videoSuperResolution);
        }
    }

    /// <summary>设置页改自动去黑边：会话还没建时先记着，建/接会话时补应用。</summary>
    public void SetAutoCropEnabled(bool enabled)
    {
        _autoCropEnabled = enabled;
        NativeStageBackend.AutoCropPreference = enabled;
        _native?.SetAutoCropEnabled(enabled);
    }

    /// <summary>P4.5: native 档的静态内容裁剪。</summary>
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

    /// <summary>Host-maintained playback context; native backend decides which neighbors need B2 recognition.</summary>
    public void SetPlaybackContext(IReadOnlyList<CropCandidate>? context)
    {
        _playbackContext = context ?? Array.Empty<CropCandidate>();
        _native?.SetPlaybackContext(_playbackContext);
    }

    /// <summary>Phase 3：把解析好的播放流候选交给 native 的单后台预取通道。</summary>
    public void SetPlaybackCacheContext(IReadOnlyList<PlaybackCacheSpec> specs) =>
        _native?.SetPlaybackCacheContext(specs);

    /// <summary>设置页改 VSR 倍率：Auto 由舞台按窗口稳定逻辑处理，1.5/2 固定。native 核暂为空实现。</summary>
    public void SetVideoSuperResolutionScale(string tag)
    {
        _videoSuperResolutionScale = VideoSuperResolutions.NormalizeScale(tag);
        if (_stageVideoSuperResolution)
        {
            _native?.SetVideoSuperResolutionScale(_videoSuperResolutionScale);
        }
    }

#endif
    /// <summary>音轨开关（候场预载时关掉，上台再开）。MF 档沿用音量静音，不走这条。</summary>
    public void SetAudioEnabled(bool on)
    {
        _audioOn = on;
        _native?.SetAudioEnabled(on);
    }

    internal TimeSpan GetPosition() => Backend switch
    {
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

        Mf.PlaybackSession.Position = value;
    }

    internal TimeSpan GetDuration() => Backend switch
    {
        PlaybackBackend.Native => TimeSpan.FromSeconds(_native!.Duration),
        _ => Mf.PlaybackSession.NaturalDuration,
    };

    internal MediaPlaybackState GetState() => Backend switch
    {
        PlaybackBackend.Native => _native!.State,
        _ => Mf.PlaybackSession.PlaybackState,
    };

    internal double GetRate() => Backend switch
    {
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

        Mf.PlaybackSession.PlaybackRate = value;
    }

    internal uint GetVideoWidth() => Backend switch
    {
        PlaybackBackend.Native => (uint)_native!.VideoWidth,
        _ => Mf.PlaybackSession.NaturalVideoWidth,
    };

    internal uint GetVideoHeight() => Backend switch
    {
        PlaybackBackend.Native => (uint)_native!.VideoHeight,
        _ => Mf.PlaybackSession.NaturalVideoHeight,
    };

    internal bool GetCanSeek() => Backend switch
    {
        PlaybackBackend.Native => _native!.CanSeek,
        _ => Mf.PlaybackSession.CanSeek,
    };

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
    /// 彻底释放（实况播放核这类自建门面）。
    /// 先停源、摘出画口，再交给后端自己的 Dispose 关会话。
    /// </summary>
    public void Dispose()
    {
        DetachNative(disposeOwned: _nativeOwned);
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