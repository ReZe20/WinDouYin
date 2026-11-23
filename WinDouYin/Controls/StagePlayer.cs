using System;
using Windows.Media.Core;
using Windows.Media.Playback;
using Microsoft.UI.Dispatching;
using WinDouYin.Controls.MfSoft;
using WinDouYin.Controls.Vlc4;

namespace WinDouYin.Controls;

/// <summary>四套解码后端。默认仍是 MfHardware；关硬解时默认 VlcSoftware。</summary>
public enum PlaybackBackend
{
    /// <summary>WinRT MediaPlayer + MediaPlayerElement，系统可以走 DXVA。</summary>
    MfHardware,

    /// <summary>libVLC --avcodec-hw=none，功能齐全（音频/seek/倍速），代价是随包 106MB。</summary>
    VlcSoftware,

    /// <summary>MF Source Reader + NV12 自转换。无额外依赖，实验档（音频走 waveOut PCM）。</summary>
    MfSoftware,

    /// <summary>
    /// libVLC 4.0 + D3D11 输出回调：画面进我们自己分配的纹理，零拷贝上屏（§98 实验档）。
    /// 设 <c>WDY_VLC4=1</c> 且关掉硬解时选中。表面归我们，所以不会出现 MF 那条路
    /// 「每换一条留一套输出面」的累积——这是它存在的唯一理由。
    /// </summary>
    Vlc4,
}

/// <summary>
/// 播放核门面。MfStageControl 那 9000 多行里 35 处读的是 <c>_player.PlaybackSession</c>，
/// 若为了换软解后端把它们逐个改成接口，弹幕/续播/倍速这些老逻辑全要回归一遍。
/// 这里让门面同时长得像 MediaPlayer：硬解时转发 WinRT PlaybackSession，软解时转发对应后端，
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
/// 三后端播放核：
/// · 开硬解 → WinRT MediaPlayer + MediaPlayerElement（系统可以走 DXVA）；
/// · 关硬解 → 默认 libVLC 纯 CPU；设 <c>WDY_SOFT_BACKEND=mf</c> 改走 MF Source Reader 实验档。
///
/// 软解时 MF 那条源**必须清掉**，否则它还在后台硬解，任务管理器的 Video Decode 不会归零
/// （更早那版 frame server 就是栽在这里）。
///
/// 事件统一在 UI 线程抛出，三条链的事件形状在这里抹平。
/// </summary>
public sealed class StagePlayer
{
    /// <summary>实验后端开关：只读一次，运行期不热切（切后端仍走 SetMode 的软/硬逻辑）。</summary>
    private static readonly bool PreferMfSoft =
        string.Equals(Environment.GetEnvironmentVariable("WDY_SOFT_BACKEND"), "mf",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>第四套（libVLC 4 + D3D11 输出回调）：<c>WDY_VLC4=1</c> 且关硬解时用它。</summary>
    private static readonly bool PreferVlc4 =
        string.Equals(Environment.GetEnvironmentVariable("WDY_VLC4"), "1", StringComparison.Ordinal);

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
    /// 从活动舞台读它来更新元数据。软解档为 null（Mf 无源，不走自动 SMTC）。
    /// </summary>
    public MediaPlaybackItem? SmtcItem { get; set; }

    public VlcPlayback Vlc { get; }

    /// <summary>MF 软解实验档。始终存在，只有 Backend=MfSoftware 时才开流。</summary>
    public MfSoftPlayback MfSoft { get; }

    /// <summary>libVLC 4 那条。始终存在，只有 Backend=Vlc4 时才开流。</summary>
    public Vlc4Playback Vlc4 { get; }

    /// <summary>
    /// 故意沿用 MediaPlayer 的属性名：MfStageControl 里 35 处 <c>_player.PlaybackSession</c>
    /// 原样保留即可，返回的这枚门面在三档下分别转发后端。
    /// </summary>
    public StageSession PlaybackSession { get; }

    public PlaybackBackend Backend { get; private set; } = PlaybackBackend.MfHardware;

    /// <summary>业务侧 7 处仍在读这个 bool，保留语义：只要不是 MF 硬解就是软解。</summary>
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
        Vlc = new VlcPlayback(ui);
        MfSoft = new MfSoftPlayback(ui);
        Vlc4 = new Vlc4Playback(ui);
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

        // vmem 那条路不抛 MediaOpened（Uno 档实测），所以首帧与 Playing 都补一发 Opened
        Vlc.Opened += () => Post(Opened);
        Vlc.FirstFrame += () => Post(Opened);
        Vlc.Failed += detail => Post(() => Failed?.Invoke(detail));
        Vlc.Ended += () => Post(Ended);
        Vlc.StateChanged += () => Post(StateChanged);

        // MF 软解档：事件形状与 libVLC 对齐
        MfSoft.Opened += () => Post(Opened);
        MfSoft.FirstFrame += () => Post(Opened);
        MfSoft.Failed += detail => Post(() => Failed?.Invoke(detail));
        MfSoft.Ended += () => Post(Ended);
        MfSoft.StateChanged += () => Post(StateChanged);

        // libVLC 4 档：同样的四枚事件，形状照抄
        Vlc4.Opened += () => Post(Opened);
        Vlc4.FirstFrame += () => Post(Opened);
        Vlc4.Failed += detail => Post(() => Failed?.Invoke(detail));
        Vlc4.Ended += () => Post(Ended);
        Vlc4.StateChanged += () => Post(StateChanged);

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
    /// 装一条源。软解档只认地址（libVLC 自己取流）+ 可选的 Range 流（MF 软解桥接用），
    /// <paramref name="media"/> 给 null 即可——硬解档必须给源。
    /// <paramref name="localFallback"/> 是 Range 失败时整段落地的临时文件路径，只给 MF 软解用
    /// （libVLC 有 UA/Referer，仍走原地址）。
    /// </summary>
    public void Open(MediaSource? media, string url, Stream? rangeStream = null, string? localFallback = null,
        MediaPlaybackItem? item = null)
    {
        _url = url;
        _rangeStream = rangeStream;
        _localFallback = localFallback;
        switch (Backend)
        {
            case PlaybackBackend.MfSoftware:
                _hasSource = true;
                // Range 成功 → 桥那条流；Range 失败走了整段落地 → 只用本地文件，别再碰那条坏流
                MfSoft.Open(localFallback ?? url, 0, localFallback is null ? rangeStream : null);
                return;

            case PlaybackBackend.VlcSoftware:
                _hasSource = true;
                Vlc.Open(url);
                return;

            case PlaybackBackend.Vlc4:
                _hasSource = true;
                // libVLC 自己取流（实例级 argv 带 UA/Referer），不用那条 HttpRangeStream
                Vlc4.Open(url);
                return;

            default:
                if (media is null)
                {
                    return;
                }

                _hasSource = true;
                // 官方自动集成：给 MediaPlayer 一个带显示属性的 MediaPlaybackItem，系统 SMTC
                // 从它读标题/作者/封面。item 由 SystemMediaSession.CreateItem 造好并异步补封面。
                Mf.Source = item is not null ? (IMediaPlaybackSource)item : media;
                return;
        }
    }

    public void Close()
    {
        _hasSource = false;
        _url = string.Empty;
        _rangeStream = null;   // 只是借用，不 Dispose；装载链自己在换台时收
        _localFallback = null;
        switch (Backend)
        {
            case PlaybackBackend.MfSoftware:
                MfSoft.Close();
                break;

            case PlaybackBackend.VlcSoftware:
                Vlc.Close();
                break;

            case PlaybackBackend.Vlc4:
                Vlc4.Close();
                break;

            default:
                _suppressMf = true;
                Mf.Source = null;
                _suppressMf = false;
                SmtcItem = null;
                break;
        }
    }

    /// <summary>
    /// 换源之前给 MF 一个明确的"拆旧拓扑"点：只把 <c>Mf.Source</c> 置 null，
    /// 不像 <see cref="Close"/> 那样重置 url / 流借用 / 软解后端，也不 Dispose 任何源物。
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
        switch (Backend)
        {
            case PlaybackBackend.MfSoftware: MfSoft.Play(); break;
            case PlaybackBackend.VlcSoftware: Vlc.Play(); break;
            case PlaybackBackend.Vlc4: Vlc4.Play(); break;
            default: Mf.Play(); break;
        }
    }

    public void Pause()
    {
        switch (Backend)
        {
            case PlaybackBackend.MfSoftware: MfSoft.Pause(); break;
            case PlaybackBackend.VlcSoftware: Vlc.Pause(); break;
            case PlaybackBackend.Vlc4: Vlc4.Pause(); break;
            default: Mf.Pause(); break;
        }
    }

    public double Volume
    {
        set
        {
            Mf.Volume = value;
            // 无条件转发：InitializeComponent() 期间 Volume 的初值回调也会来一发，
            // 那时 SetMode 还没跑、Backend 还是硬解，带条件会把软解后端漏掉。
            Vlc.Volume = value;
            MfSoft.Volume = value;
            Vlc4.Volume = value;
        }
    }

    /// <summary>
    /// 切后端。切到软解时把 MF 的源清掉（关键，否则 MF 还在后台硬解），
    /// 并停掉另一条软解链。启动时定一次，运行期改开关也走这里（热切换）。
    /// </summary>
    public void SetMode(bool software)
    {
        PlaybackBackend next = !software
            ? PlaybackBackend.MfHardware
            : PreferVlc4 ? PlaybackBackend.Vlc4
            : PreferMfSoft ? PlaybackBackend.MfSoftware
            : PlaybackBackend.VlcSoftware;

        if (Backend == next)
        {
            return;
        }

        Backend = next;
        if (next == PlaybackBackend.MfHardware)
        {
            Vlc.Stop();
            MfSoft.Stop();
            Vlc4.Stop();
            MfLog.Write("app: 解码模式 → 系统默认（可用硬解）");
            return;
        }

        _suppressMf = true;
        Mf.Pause();
        Mf.Source = null;
        _suppressMf = false;

        if (next == PlaybackBackend.Vlc4)
        {
            Vlc.Stop();
            MfSoft.Stop();
            MfLog.Write("app: 解码模式 → libVLC 4 + D3D11 输出回调（零拷贝，表面归我们）");
            return;
        }

        Vlc4.Stop();
        if (next == PlaybackBackend.MfSoftware)
        {
            Vlc.Stop();
            _ = MfSoft.EnsureAsync();
            MfLog.Write("app: 解码模式 → MF Source Reader 软解（实验档，waveOut 音频）");
        }
        else
        {
            MfSoft.Stop();
            _ = Vlc.EnsureAsync();   // 惰性 + 后台，不占 UI 线程
            MfLog.Write("app: 解码模式 → libVLC 纯 CPU 软解（MF 源已清）");
        }
    }

    /// <summary>两枚软解出口都挂上：任一时刻只有当前 Backend 那条在出帧。</summary>
    public void AttachSink(VlcFramePresenter? sink)
    {
        Vlc.AttachSink(sink);
        MfSoft.AttachSink(sink);
    }

    /// <summary>libVLC 4 那条的出画口（SwapChainPanel）。同一枚 presenter 全程复用，只在舞台装载/卸载时挂解。</summary>
    public void AttachVlc4Sink(Vlc4Presenter? presenter) => Vlc4.AttachPresenter(presenter);

    internal TimeSpan GetPosition() => Backend switch
    {
        PlaybackBackend.MfSoftware => MfSoft.Position,
        PlaybackBackend.VlcSoftware => Vlc.Position,
        PlaybackBackend.Vlc4 => Vlc4.Position,
        _ => Mf.PlaybackSession.Position,
    };

    internal void SetPosition(TimeSpan value)
    {
        switch (Backend)
        {
            case PlaybackBackend.MfSoftware: MfSoft.Seek(value); break;
            case PlaybackBackend.VlcSoftware: Vlc.Seek(value); break;
            case PlaybackBackend.Vlc4: Vlc4.Seek(value); break;
            default: Mf.PlaybackSession.Position = value; break;
        }
    }

    internal TimeSpan GetDuration() => Backend switch
    {
        PlaybackBackend.MfSoftware => MfSoft.Duration,
        PlaybackBackend.VlcSoftware => Vlc.Duration,
        PlaybackBackend.Vlc4 => Vlc4.Duration,
        _ => Mf.PlaybackSession.NaturalDuration,
    };

    internal MediaPlaybackState GetState() => Backend switch
    {
        PlaybackBackend.MfSoftware => MfSoft.State,
        PlaybackBackend.VlcSoftware => Vlc.State,
        PlaybackBackend.Vlc4 => Vlc4.State,
        _ => Mf.PlaybackSession.PlaybackState,
    };

    internal double GetRate() => Backend switch
    {
        PlaybackBackend.MfSoftware => MfSoft.Rate,
        PlaybackBackend.VlcSoftware => Vlc.Rate,
        PlaybackBackend.Vlc4 => Vlc4.Rate,
        _ => Mf.PlaybackSession.PlaybackRate,
    };

    internal void SetRate(double value)
    {
        switch (Backend)
        {
            case PlaybackBackend.MfSoftware: MfSoft.Rate = value; break;
            case PlaybackBackend.VlcSoftware: Vlc.Rate = value; break;
            case PlaybackBackend.Vlc4: Vlc4.Rate = value; break;
            default: Mf.PlaybackSession.PlaybackRate = value; break;
        }
    }

    internal uint GetVideoWidth() => Backend switch
    {
        PlaybackBackend.MfSoftware => MfSoft.VideoWidth,
        PlaybackBackend.VlcSoftware => Vlc.VideoWidth,
        PlaybackBackend.Vlc4 => Vlc4.VideoWidth,
        _ => Mf.PlaybackSession.NaturalVideoWidth,
    };

    internal uint GetVideoHeight() => Backend switch
    {
        PlaybackBackend.MfSoftware => MfSoft.VideoHeight,
        PlaybackBackend.VlcSoftware => Vlc.VideoHeight,
        PlaybackBackend.Vlc4 => Vlc4.VideoHeight,
        _ => Mf.PlaybackSession.NaturalVideoHeight,
    };

    internal bool GetCanSeek() => Backend switch
    {
        PlaybackBackend.MfSoftware => MfSoft.CanSeek,
        PlaybackBackend.VlcSoftware => Vlc.CanSeek,
        PlaybackBackend.Vlc4 => Vlc4.CanSeek,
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
