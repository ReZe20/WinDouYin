using System;
using Windows.Media.Core;
using Windows.Media.Playback;
using Microsoft.UI.Dispatching;

namespace WinDouYin.Controls;

/// <summary>
/// 播放核门面。MfStageControl 那 9000 多行里 35 处读的是 <c>_player.PlaybackSession</c>，
/// 若为了换软解后端把它们逐个改成接口，弹幕/续播/倍速这些老逻辑全要回归一遍。
/// 这里让门面同时长得像 MediaPlayer：硬解时转发 WinRT PlaybackSession，软解时转发 VlcPlayback，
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
/// 双后端播放核：
/// · 开硬解 → WinRT MediaPlayer + MediaPlayerElement（系统可以走 DXVA）；
/// · 关硬解 → libVLC --avcodec-hw=none，MF 那条源**必须清掉**，否则它还在后台硬解，
///   任务管理器的 Video Decode 不会归零（上一版 frame server 就是栽在这里）。
///
/// 事件统一在 UI 线程抛出，MF / libVLC 两条链的事件形状在这里抹平。
/// </summary>
public sealed class StagePlayer
{
    private readonly DispatcherQueue _ui;
    private readonly object _sourceMarker = new();
    private bool _suppressMf;
    private bool _hasSource;
    private string _url = string.Empty;

    /// <summary>硬解档那枚真正的 WinRT 播放器；MediaPlayerElement 只认它。</summary>
    public MediaPlayer Mf { get; } = new();

    public VlcPlayback Vlc { get; }

    /// <summary>
    /// 故意沿用 MediaPlayer 的属性名：MfStageControl 里 35 处 <c>_player.PlaybackSession</c>
    /// 原样保留即可，返回的这枚门面在硬解/软解下分别转发后端。
    /// </summary>
    public StageSession PlaybackSession { get; }

    public bool Software { get; private set; }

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
                Open(media, _url);
            }
        }
    }

    public void Open(MediaSource media, string url)
    {
        _url = url;
        _hasSource = true;
        if (Software)
        {
            Vlc.Open(url);
        }
        else
        {
            Mf.Source = media;
        }
    }

    public void Close()
    {
        _hasSource = false;
        _url = string.Empty;
        if (Software)
        {
            Vlc.Close();
        }
        else
        {
            _suppressMf = true;
            Mf.Source = null;
            _suppressMf = false;
        }
    }

    public void Play()
    {
        if (Software)
        {
            Vlc.Play();
        }
        else
        {
            Mf.Play();
        }
    }

    public void Pause()
    {
        if (Software)
        {
            Vlc.Pause();
        }
        else
        {
            Mf.Pause();
        }
    }

    public double Volume
    {
        set
        {
            Mf.Volume = value;
            // 无条件转发：InitializeComponent() 期间 Volume 的初值回调也会来一发，
            // 那时 SetMode 还没跑、Software 还是 false，带条件会把软解后端漏掉。
            // VLC 后端没就绪时它自己只记一个 pending，播放开始再补设，不会误伤硬解。
            Vlc.Volume = value;
        }
    }

    /// <summary>
    /// 切后端。切到软解时把 MF 的源清掉（关键，否则 MF 还在后台硬解），并后台预热 libVLC；
    /// 切回硬解时停掉 VLC。启动时定一次，运行期改开关也走这里（热切换）。
    /// </summary>
    public void SetMode(bool software)
    {
        if (Software == software)
        {
            return;
        }

        Software = software;
        if (software)
        {
            _suppressMf = true;
            Mf.Pause();
            Mf.Source = null;
            _suppressMf = false;
            _ = Vlc.EnsureAsync();   // 惰性 + 后台，不占 UI 线程
            MfLog.Write("app: 解码模式 → libVLC 纯 CPU 软解（MF 源已清）");
        }
        else
        {
            Vlc.Stop();
            MfLog.Write("app: 解码模式 → 系统默认（可用硬解）");
        }
    }

    public void AttachSink(VlcFramePresenter? sink) => Vlc.AttachSink(sink);

    internal TimeSpan GetPosition() => Software ? Vlc.Position : Mf.PlaybackSession.Position;

    internal void SetPosition(TimeSpan value)
    {
        if (Software)
        {
            Vlc.Seek(value);
        }
        else
        {
            Mf.PlaybackSession.Position = value;
        }
    }

    internal TimeSpan GetDuration() => Software ? Vlc.Duration : Mf.PlaybackSession.NaturalDuration;

    internal MediaPlaybackState GetState() => Software ? Vlc.State : Mf.PlaybackSession.PlaybackState;

    internal double GetRate() => Software ? Vlc.Rate : Mf.PlaybackSession.PlaybackRate;

    internal void SetRate(double value)
    {
        if (Software)
        {
            Vlc.Rate = value;
        }
        else
        {
            Mf.PlaybackSession.PlaybackRate = value;
        }
    }

    internal uint GetVideoWidth() => Software ? Vlc.VideoWidth : Mf.PlaybackSession.NaturalVideoWidth;

    internal uint GetVideoHeight() => Software ? Vlc.VideoHeight : Mf.PlaybackSession.NaturalVideoHeight;

    internal bool GetCanSeek() => Software ? Vlc.CanSeek : Mf.PlaybackSession.CanSeek;

    private void Post(Action? handler)
    {
        if (handler is null || _suppressMf)
        {
            return;
        }

        _ui.TryEnqueue(() => handler());
    }
}
