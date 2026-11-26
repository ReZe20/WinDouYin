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
/// · 开硬解 → WinRT MediaPlayer + MediaPlayerElement（系统可以走 DXVA）；
/// · <c>WDY_PLAYBACK_BACKEND=mpv</c> → libmpv（ANGLE 零拷贝出画，见 MpvStageBackend）。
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

    /// <summary>硬解档那枚真正的 WinRT 播放器；MediaPlayerElement 只认它。</summary>
    public MediaPlayer Mf { get; } = new();

    /// <summary>
    /// 当前装到 Mf.Source 上的媒体项，带 SMTC 显示属性（标题/作者/封面）。
    /// 由装载链在 Open 之前用 SystemMediaSession.CreateItem 造好并赋上；SystemMediaSession
    /// 从活动舞台读它来更新元数据。mpv 档为 null（不走自动 SMTC）。
    /// </summary>
    public MediaPlaybackItem? SmtcItem { get; set; }

    /// <summary>
    /// mpv 迁移档。只有 <c>WDY_PLAYBACK_BACKEND=mpv</c> 时才创建（构造期可能因缺库失败，
    /// 失败时留 null 并回退 MF，不让整个舞台起不来）。
    /// </summary>
    public MpvStageBackend? Mpv { get; }

    /// <summary>
    /// 故意沿用 MediaPlayer 的属性名：MfStageControl 里 35 处 <c>_player.PlaybackSession</c>
    /// 原样保留即可，返回的这枚门面在两档下分别转发后端。
    /// </summary>
    public StageSession PlaybackSession { get; }

    /// <summary>把当前这一帧读回来（幕布用）。只有 mpv 后端有这条口。</summary>
    public bool TryCaptureFrame(int targetWidth, out byte[]? bgra, out int width, out int height,
        out int videoWidth, out int videoHeight)
    {
        if (Backend == PlaybackBackend.Mpv && Mpv is not null)
        {
            return Mpv.TryCaptureFrame(targetWidth, out bgra, out width, out height, out videoWidth, out videoHeight);
        }

        bgra = null;
        width = 0;
        height = 0;
        videoWidth = 0;
        videoHeight = 0;
        return false;
    }

    public PlaybackBackend Backend { get; private set; } = PlaybackBackend.MfHardware;

    /// <summary>业务侧仍在读这个 bool，保留语义：只要不是 MF 硬解就是"另一个出画口"。</summary>
    public bool Software => Backend != PlaybackBackend.MfHardware;

    /// <summary>
    /// 控件字段初始化器用：必须在 InitializeComponent() **之前**就建好。
    /// XAML 里弹幕速度滑块的初值 ValueChanged 会当场调到 ApplyDanmakuSpeed()，
    /// 那里要读 PlaybackSession；把门面挪进构造函数体会在那一刻撞上空引用（实测 NRE）。
    /// </summary>
    public StagePlayer() : this(DispatcherQueue.GetForCurrentThread()!)
    {
    }

    public StagePlayer(DispatcherQueue ui)
    {
        _ui = ui;
        PlaybackSession = new StageSession(this);

        if (PreferMpv)
        {
            try
            {
                Mpv = new MpvStageBackend(ui);
                // 后端已在 UI 回调里复核该代次；不要再排队，让这枚首帧跨到下一次装载。
                Mpv.FirstFrame += url =>
                {
                    if (Backend == PlaybackBackend.Mpv)
                    {
                        OpenedUrl = url;
                        Opened?.Invoke();
                    }
                };
                Mpv.Failed += detail => Post(() => Failed?.Invoke(detail));
                Mpv.Ended += () => Post(Ended);
                Mpv.StateChanged += () => Post(StateChanged);
                MfLog.Write("stage: mpv 后端就绪 · libmpv " + MpvClient.LoadedLibraryPath);
            }
            catch (Exception ex)
            {
                Mpv = null;
                MfLog.Write("stage: mpv 后端初始化失败，回退 MF · "
                    + ex.GetType().Name + " · " + ex.Message);
            }
        }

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
    }

    public event Action? Opened;

    public event Action<string>? Failed;

    public event Action? Ended;

    public event Action? StateChanged;

    /// <summary>最近一次 mpv 首帧事件对应的 URL（MF 档为空）。宿主用它挡掉迟到的旧首帧事件。</summary>
    public string OpenedUrl { get; private set; } = string.Empty;

    /// <summary>保留旧代码里 `_player.Source is [not] null` 的写法；赋值 null 即拆台。</summary>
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
    /// </summary>
    public void Open(MediaSource? media, string url, Stream? rangeStream = null, string? localFallback = null,
        MediaPlaybackItem? item = null)
    {
        _url = url;
        _rangeStream = rangeStream;
        _localFallback = localFallback;
        if (Backend == PlaybackBackend.Mpv)
        {
            _hasSource = true;
            // mpv 自己取流：UA/Referer 走实例选项 http-header-fields（与旧 VLC 同口径）
            Mpv!.Open(url);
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
        if (Backend == PlaybackBackend.Mpv)
        {
            Mpv!.Stop();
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
        if (Backend == PlaybackBackend.Mpv)
        {
            Mpv!.Play();
            return;
        }

        Mf.Play();
    }

    /// <summary>循环播放：MF 走 IsLoopingEnabled，mpv 走 loop-file（候选页静音预览用）。</summary>
    public void SetLoop(bool loop)
    {
        Mf.IsLoopingEnabled = loop;
        Mpv?.SetLoop(loop);
    }

    public void Pause()
    {
        if (Backend == PlaybackBackend.Mpv)
        {
            Mpv!.Pause();
            return;
        }

        Mf.Pause();
    }

    public double Volume
    {
        set
        {
            // mpv 档只写 mpv：同一进程里 MF 的 MediaPlayer 也要是 0.5 的话，候场页
            // 写 Mf.Volume=0 会把这条应用的音频会话组一起压到 0，前台 mpv 跟着没声
            // （2026-11-25 实测：前台 mpv 会话 volume=0.00，而 mpv 自己的 volume=50）。
            if (Mpv is not null)
            {
                Mpv.Volume = value;
                return;
            }

            Mf.Volume = value;
        }
    }

    /// <summary>
    /// 切后端。选中 mpv 时把 MF 的源清掉（关键，否则 MF 还在后台硬解）；
    /// 启动时定一次，运行期改开关也走这里（热切换）。
    /// </summary>
    public void SetMode(bool software)
    {
        // mpv 档下「硬件解码」开关不再决定走不走 mpv，也不再影响 hwdec：
        // ANGLE 零拷贝档（angleSink: true）恒 d3d11va + gpu-hwdec-interop=d3d11-egl；
        // 只有软件帧档才看这个开关（d3d11va-copy / no）。
        // 放在 early return 之前：同一个后端只改 hwdec 时也必须同步下去。
        Mpv?.SetHardwareDecoding(!software);

        // 优先级：显式开关 > 默认。mpv 只在 Mpv 真的建起来时才可选——初始化失败时自动落回 MF，
        // 不让一个环境变量把舞台钉死在起不来的后端上。
        PlaybackBackend next = PreferMpv && Mpv is not null
            ? PlaybackBackend.Mpv
            : PlaybackBackend.MfHardware;

        if (Backend == next)
        {
            return;
        }

        Backend = next;
        if (next == PlaybackBackend.Mpv)
        {
            _suppressMf = true;
            Mf.Pause();
            Mf.Source = null;
            _suppressMf = false;
            MfLog.Write("app: 解码模式 → libmpv（ANGLE 零拷贝，M3 迁移档）");
            return;
        }

        Mpv?.Stop();
        MfLog.Write("app: 解码模式 → 系统默认（可用硬解）");
    }

    /// <summary>mpv 零拷贝档的出画口（SwapChainPanel + ANGLE）。同一枚 presenter 全程复用。</summary>
    public void AttachAngleSink(MpvAnglePresenter? presenter) => Mpv?.AttachAngleSink(presenter);

    /// <summary>mpv 档音轨开关（候场预载时关掉，上台再开）。MF 档沿用音量静音，不走这条。</summary>
    public void SetAudioEnabled(bool on) => Mpv?.SetAudioEnabled(on);

    internal TimeSpan GetPosition() => Backend switch
    {
        PlaybackBackend.Mpv => Mpv!.Position,
        _ => Mf.PlaybackSession.Position,
    };

    internal void SetPosition(TimeSpan value)
    {
        if (Backend == PlaybackBackend.Mpv)
        {
            Mpv!.Seek(value);
            return;
        }

        Mf.PlaybackSession.Position = value;
    }

    internal TimeSpan GetDuration() => Backend switch
    {
        PlaybackBackend.Mpv => Mpv!.Duration,
        _ => Mf.PlaybackSession.NaturalDuration,
    };

    internal MediaPlaybackState GetState() => Backend switch
    {
        PlaybackBackend.Mpv => Mpv!.State,
        _ => Mf.PlaybackSession.PlaybackState,
    };

    internal double GetRate() => Backend switch
    {
        PlaybackBackend.Mpv => Mpv!.Rate,
        _ => Mf.PlaybackSession.PlaybackRate,
    };

    internal void SetRate(double value)
    {
        if (Backend == PlaybackBackend.Mpv)
        {
            Mpv!.Rate = value;
            return;
        }

        Mf.PlaybackSession.PlaybackRate = value;
    }

    internal uint GetVideoWidth() => Backend switch
    {
        PlaybackBackend.Mpv => Mpv!.VideoWidth,
        _ => Mf.PlaybackSession.NaturalVideoWidth,
    };

    internal uint GetVideoHeight() => Backend switch
    {
        PlaybackBackend.Mpv => Mpv!.VideoHeight,
        _ => Mf.PlaybackSession.NaturalVideoHeight,
    };

    internal bool GetCanSeek() => Backend switch
    {
        PlaybackBackend.Mpv => Mpv!.CanSeek,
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
}