using LibVLCSharp.Platforms.Windows;
using LibVLCSharp.Shared;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using WinDouYin.Native;
using WinRT.Interop;

namespace WinDouYin.Controls;

/// <summary>
/// VLC 版舞台（实验分支）：播放核从 Media Foundation 换成 libvlc。
///
/// 与 MF 版的三处本质差别，正是这条分支要验证的东西：
/// - **生命周期确定**：libvlc 的 Media/LibVLC/MediaPlayer 都是可 Dispose 的原生句柄包装，
///   换台时当场放掉上一条；MF 版我们不敢 Dispose（一关源就是 0xC000027B 存根异常），
///   只能等 GC 终结 RCW，于是几十条解码管线叠在进程里，峰值冲到几百 MB。
/// - **取数交给它**：libvlc 自己做 HTTP + Range + seek，不再有托管 Stream 跨 WinRT 边界，
///   HttpRangeStream/MediaCache 整层退出播放路径，那一整类悬空读取的风险跟着消失。
/// - **内存有明确旋钮**：缓冲量按时间给（<see cref="NetworkCachingMilliseconds"/>），
///   字节数≈码率×这个毫秒数，要压占用只改这一个数。
///
/// 单实例、瞬时换台：候场预载与滑窗动效这轮先不做。**一条视频一个页面**（Views/VideoPage）——
/// 页面被换掉时整个控制件跟着卸载，正好把这条的原生句柄当场放掉（见 Teardown）。
/// </summary>
public sealed partial class VlcStageControl : UserControl
{
    private const string PlayGlyph = "";
    private const string PauseGlyph = "";

    /// <summary>libvlc 的网络缓冲时长（毫秒）：这条分支唯一的内存旋钮，字节占用≈码率×它。
    /// 别往小里调：应用启动那几秒很忙（拉流、算封面模糊、建页面），缓冲垫厚一点才不会被这些挤掉帧。</summary>
    private const int NetworkCachingMilliseconds = 3000;

    /// <summary>装载发起后到 Playing 之间的兜底上限：卡住太久不该把滚轮一起锁死。</summary>
    private const long SwitchGuardMilliseconds = 5000;

    /// <summary>看过这么久以内不值得记续播点，也别往回跳。</summary>
    private const double ResumeMinSeconds = 5;

    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source),
        typeof(string),
        typeof(VlcStageControl),
        new PropertyMetadata(null, OnSourceChanged));

    public static readonly DependencyProperty CoverProperty = DependencyProperty.Register(
        nameof(Cover),
        typeof(string),
        typeof(VlcStageControl),
        new PropertyMetadata(null, OnCoverChanged));

    /// <summary>
    /// 画面原始宽高（像素），来自 feed 的 video.width/height。
    /// libvlc 3.0 没有"画面自然尺寸"的回调，想按比例缩元素只能从数据侧带进来：
    /// 元素铺满整个舞台的话，libvlc 在自己画布上补的那块黑边会把模糊背景板整个盖掉。
    /// </summary>
    public static readonly DependencyProperty VideoWidthProperty = DependencyProperty.Register(
        nameof(VideoWidth),
        typeof(int),
        typeof(VlcStageControl),
        new PropertyMetadata(0, OnVideoSizeChanged));

    public static readonly DependencyProperty VideoHeightProperty = DependencyProperty.Register(
        nameof(VideoHeight),
        typeof(int),
        typeof(VlcStageControl),
        new PropertyMetadata(0, OnVideoSizeChanged));

    // 右侧竖排：头像地址 + 四个已格式化的计数，只搬家，不参与播放
    public static readonly DependencyProperty AvatarProperty = DependencyProperty.Register(
        nameof(Avatar),
        typeof(string),
        typeof(VlcStageControl),
        new PropertyMetadata(null, OnRailChanged));

    public static readonly DependencyProperty DiggTextProperty = DependencyProperty.Register(
        nameof(DiggText),
        typeof(string),
        typeof(VlcStageControl),
        new PropertyMetadata("0", OnRailChanged));

    public static readonly DependencyProperty CommentTextProperty = DependencyProperty.Register(
        nameof(CommentText),
        typeof(string),
        typeof(VlcStageControl),
        new PropertyMetadata("0", OnRailChanged));

    public static readonly DependencyProperty CollectTextProperty = DependencyProperty.Register(
        nameof(CollectText),
        typeof(string),
        typeof(VlcStageControl),
        new PropertyMetadata("0", OnRailChanged));

    public static readonly DependencyProperty ShareTextProperty = DependencyProperty.Register(
        nameof(ShareText),
        typeof(string),
        typeof(VlcStageControl),
        new PropertyMetadata("0", OnRailChanged));

    // 音量：页面双向绑到共享设置 VM（改即防抖落盘），控件这边把它交给 libvlc
    public static readonly DependencyProperty VolumeProperty = DependencyProperty.Register(
        nameof(Volume),
        typeof(int),
        typeof(VlcStageControl),
        new PropertyMetadata(100, OnVolumeSettingChanged));

    // 信息区数据：只往子控件上搬
    public static readonly DependencyProperty AuthorProperty = DependencyProperty.Register(
        nameof(Author),
        typeof(string),
        typeof(VlcStageControl),
        new PropertyMetadata(null, OnInfoChanged));
    public static readonly DependencyProperty TimeTextProperty = DependencyProperty.Register(
        nameof(TimeText),
        typeof(string),
        typeof(VlcStageControl),
        new PropertyMetadata(null, OnInfoChanged));

    public static readonly DependencyProperty DescProperty = DependencyProperty.Register(
        nameof(Desc),
        typeof(string),
        typeof(VlcStageControl),
        new PropertyMetadata(null, OnInfoChanged));

    private readonly DispatcherQueue _ui;
    private readonly DispatcherQueueTimer _transport;

    /// <summary>
    /// LibVLC 得等 VideoView 报出交换链选项才建得起来：那两个选项是它自建交换链和 D3D 设备的指针，
    /// 库里文档的原话是"不传进 LibVLC 构造函数，画面就不会显示在你的应用里"——
    /// 实测（vlc.log）不传的表现就是 vout 找不到窗口模块、`Win32VoutCreateWindow` 另开一个
    /// "VLC (Direct3D11 output)" 顶层窗口，画面全在那边，应用里只剩花屏和掉帧。
    /// </summary>
    private LibVLC? _libVlc;
    private MediaPlayer? _player;

    /// <summary>页面被换掉时整套拆干净（一条视频一个页面，见 Views/VideoPage），
    /// 之后迟到的媒体线程回调一律不许再碰 XAML。</summary>
    private bool _tornDown;

    /// <summary>当前正在播的那条 Media；换台时放掉上一条（libvlc 自己会再加一次引用，我们这份当场还）。</summary>
    private Media? _media;

    private string _playing = string.Empty;
    private int _coverVersion;
    private bool _opening;
    private long _switchStartedMs;
    private long _lastStatMs;
    private int _lateMessages;
    private bool _scrubbing;

    // 面板本地能力：连播开关、倍速当前档、切全屏前留住的那个 presenter
    private bool _autoPlay;
    private bool _cleared;
    private int _rateIndex = 1;
    private OverlappedPresenter? _normalPresenter;
    private static readonly double[] Rates = [0.75, 1, 1.25, 1.5, 2];

    /// <summary>会话内续播：按播放地址记秒数，切回来时跳回去（关进程即清空，不落盘）。</summary>
    private readonly Dictionary<string, double> _progress = [];

    /// <summary>播放核还没建起来时先来的地址，等 Initialized 补放。</summary>
    private string _pendingUrl = string.Empty;

    // 底部浮动面板：鼠标进入热区滑上来，移出滑下去
    private bool _panelVisible;
    private Storyboard? _panelBoard;

    /// <summary>标题区收起时的底部留白，与 VideoInfoControl.xaml 里 Margin 的底边值一致。</summary>
    private const double InfoRestInset = 16;

    public VlcStageControl()
    {
        InitializeComponent();
        _ui = DispatcherQueue;

        // 渲染问题的线索只在 libvlc 自己的日志里（它选了哪个 vout、交换链给到没给到），
        // 而调试输出用户那边看不见，所以同一条日志同时落到文件
        VlcLog.Open();

        // 桌面端要先把 libvlc.dll 加载进来：VideoLAN.LibVLC.Windows 的 targets 已把整包
        // 拷到输出的 libvlc\win-x64，Core.Initialize 就是按这个约定路径找的
        Core.Initialize();

        // 交换链选项只有 Initialized 事件给得出（SwapChainOptions 属性在未加载时会抛 InvalidOperationException），
        // 所以 LibVLC/MediaPlayer 都在这个回调里现建；地址比它先到就先攒着。
        Video.Initialized += (_, e) =>
        {
            VlcLog.Write($"app: VideoView Initialized，交换链选项 {e.SwapChainOptions?.Length ?? -1} 个");
            StartPlayer(e.SwapChainOptions);
            if (_pendingUrl.Length > 0)
            {
                string pending = _pendingUrl;
                _pendingUrl = string.Empty;
                PlayUrl(pending);
            }
        };
        Video.Loaded += (_, _) => VlcLog.Write($"app: VideoView Loaded {Video.ActualWidth:F0}x{Video.ActualHeight:F0}");

        // 面板尺寸一变，libvlc 就得重建它的交换链资源——那一下必然掉帧。
        // 记下来：如果播放中还在反复报尺寸，说明是布局在动，不关 libvlc 的事。
        Video.SizeChanged += (_, e) =>
            VlcLog.Write($"app: 面板 {e.PreviousSize.Width:F0}x{e.PreviousSize.Height:F0} → {e.NewSize.Width:F0}x{e.NewSize.Height:F0}");

        // 可用区尺寸变了就重算视频元素的大小（画面比例固定，窗口随便拉）
        VideoHost.SizeChanged += (_, _) => LayoutVideo();

        // 进度不靠 libvlc 的事件：3.0 版 TimeChanged 大约一秒才来一次，滑块会一格一格跳。
        // 播放器活着的时候按 250ms 主动读 Time/Length，观感和 MF 版对齐，停播即停表。
        _transport = _ui.CreateTimer();
        _transport.Interval = TimeSpan.FromMilliseconds(250);
        _transport.Tick += (_, _) => RefreshTransport();

        // 一条视频一个页面：页面被换掉就该把整套原生句柄放掉，不留到 GC
        Unloaded += (_, _) => Teardown();

        // Slider 模板里的 Thumb 会把指针事件标记为已处理，XAML 上挂的 Pointer* 收不到——拖完松手不 seek 就栽在这
        ProgressSlider.AddHandler(PointerPressedEvent, new PointerEventHandler(OnProgressPressed), true);
        ProgressSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnProgressReleased), true);
        ProgressSlider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnProgressCaptureLost), true);
        ProgressSlider.ThumbToolTipValueConverter = new SecondsToolTipConverter();

        // 用 Root.PointerMoved 判断鼠标 Y 坐标：在底部区域内→面板滑上来，离开→滑下去
        Root.AddHandler(PointerMovedEvent, new PointerEventHandler(OnRootPointerMoved), true);

        // 初始隐藏面板：把面板推到屏底以下（+16 是底部 margin）
        PanelTransform.Y = (ControlPanel.ActualHeight > 0 ? ControlPanel.ActualHeight : 60) + 16;
        ControlPanel.Opacity = 0;
    }

    /// <summary>
    /// 建播放核。<paramref name="swapChainOptions"/> **必须原样进 LibVLC 构造函数**（见 _libVlc 字段注释），
    /// 自己的取数参数跟在它们后面。
    /// </summary>
    private void StartPlayer(string[]? swapChainOptions)
    {
        if (_player is not null)
        {
            return;
        }

        var options = new List<string>();
        if (swapChainOptions is not null)
        {
            options.AddRange(swapChainOptions);
        }

        options.AddRange(VlcArguments());

        _libVlc = new LibVLC(options.ToArray());
        // 渲染走哪条路、取流为什么失败，libvlc 只写自己的日志，界面上什么痕迹都没有，
        // 所以它和我们的关键节点一起落到 %LocalAppData%\WinDouYin\vlc.log。
        // 但**迟到帧那两行不能逐条落盘**：卡顿时它们一秒能来几十条，而日志回调是在 libvlc 自己的
        // 线程上同步跑的，落盘 + Debug 输出会把那些线程按在原地，越卡越刷、越刷越卡。
        // 只计数，由 250ms 那一拍定期汇报（见 RefreshTransport）。
        _libVlc.Log += (_, e) =>
        {
            string line = e.Message;
            if (line.Contains("too late", StringComparison.Ordinal)
                || line.Contains("displayed late", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _lateMessages);
                return;
            }

            VlcLog.Write(line);
        };

        var player = new MediaPlayer(_libVlc);

        // libvlc 的事件从它自己的事件线程抛出，一律转回 UI 线程再碰 XAML
        player.Playing += (_, _) => _ui.TryEnqueue(OnPlaying);
        player.Paused += (_, _) => _ui.TryEnqueue(OnPaused);
        player.Stopped += (_, _) => _ui.TryEnqueue(OnStopped);
        player.EndReached += (_, _) => _ui.TryEnqueue(OnEndReached);
        player.EncounteredError += (_, _) => _ui.TryEnqueue(OnError);
        player.Opening += (_, _) => _ui.TryEnqueue(() => SetLoading(true));
        player.Buffering += (_, e) => _ui.TryEnqueue(() => SetLoading(e.Cache < 100));

        _player = player;
        Video.MediaPlayer = player;
        ApplyVolume();
    }

    /// <summary>幕外候场中（见 <see cref="Standby"/>）。</summary>
    private bool _standby;

    /// <summary>
    /// 候场态：静音 + 起播即停。幕外那条页面用它预热下一条——缓冲垫满、首帧解出来停在那儿，
    /// 轮到它时解除候场就直接续播，不用等网络。
    /// </summary>
    public bool Standby
    {
        get => _standby;
        set
        {
            if (_standby == value)
            {
                return;
            }

            _standby = value;
            if (_player is not MediaPlayer player)
            {
                return;
            }

            player.Volume = _standby ? 0 : Math.Clamp(Volume, 0, 100);
            if (_standby)
            {
                if (player.IsPlaying)
                {
                    player.Pause();
                }
            }
            else
            {
                player.Play();
            }
        }
    }

    /// <summary>
    /// 页面被换掉：停表、放原生句柄。MediaPlayer/LibVLC 的 Dispose 是确定性的，这正是当初
    /// 从 Media Foundation 换过来的理由，别改成"留给 GC"——一关源就抛 0xC000027B 的老路。
    /// </summary>
    private void Teardown()
    {
        _tornDown = true;
        _transport.Stop();
        _player?.Dispose();
        _player = null;
        _media?.Dispose();
        _media = null;
        _libVlc?.Dispose();
        _libVlc = null;
    }

    /// <summary>
    /// 起播参数一次给全，**必须走 argv 而不是 media 选项**：
    /// libvlc_media_add_option 会按空格把选项串切成多个选项，而抖音的 UA 里全是空格
    /// （"Mozilla/5.0 (Windows NT 10.0; Win64; x64) …"），当 media 选项传进去只剩 "=Mozilla/5.0"，
    /// CDN 收到残缺 UA 直接 403——libvlc_new 的 argv 是真正的参数数组，不二次分词，空格才保得住。
    /// 日志开 verbose=2 并接走 Log 事件：取流失败时 libvlc 只往日志里写原因，界面这边看不到。
    /// </summary>
    private static string[] VlcArguments() =>
    [
        "--verbose=2",
        "--no-interact",
        "--no-media-library",
        "--no-video-title-show",
        "--no-osd",
        // 钉死视频输出模块：交换链没接上时它应当报错（日志里看得见），而不是退回自建顶层窗口
        "--vout=direct3d11",
        "--network-caching=" + NetworkCachingMilliseconds,
        "--live-caching=" + NetworkCachingMilliseconds,
        "--file-caching=" + NetworkCachingMilliseconds,
        "--http-user-agent=" + DouyinClient.DefaultUserAgent,
        "--http-referrer=" + DouyinClient.Origin,
    ];

    /// <summary>播放地址（play_addr 里 www.douyin.com/aweme/v1/play/ 那条）。</summary>
    public string? Source
    {
        get => (string?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <summary>封面地址，只用来给非视频区域做模糊铺底。</summary>
    public string? Cover
    {
        get => (string?)GetValue(CoverProperty);
        set => SetValue(CoverProperty, value);
    }

    /// <summary>画面原始宽度（像素）。</summary>
    public int VideoWidth
    {
        get => (int)GetValue(VideoWidthProperty);
        set => SetValue(VideoWidthProperty, value);
    }

    /// <summary>画面原始高度（像素）。</summary>
    public int VideoHeight
    {
        get => (int)GetValue(VideoHeightProperty);
        set => SetValue(VideoHeightProperty, value);
    }

    /// <summary>信息区：作者昵称（不含 @）。</summary>
    public string? Author
    {
        get => (string?)GetValue(AuthorProperty);
        set => SetValue(AuthorProperty, value);
    }

    /// <summary>信息区：预格式化的相对时间文本。</summary>
    public string? TimeText
    {
        get => (string?)GetValue(TimeTextProperty);
        set => SetValue(TimeTextProperty, value);
    }

    /// <summary>信息区：描述原文，#话题由信息区解析成黄字。</summary>
    public string? Desc
    {
        get => (string?)GetValue(DescProperty);
        set => SetValue(DescProperty, value);
    }

    /// <summary>竖排：作者头像地址。</summary>
    public string? Avatar
    {
        get => (string?)GetValue(AvatarProperty);
        set => SetValue(AvatarProperty, value);
    }

    /// <summary>竖排：点赞数，已按抖音口径格式化（"12.4w"）。</summary>
    public string? DiggText
    {
        get => (string?)GetValue(DiggTextProperty);
        set => SetValue(DiggTextProperty, value);
    }

    public string? CommentText
    {
        get => (string?)GetValue(CommentTextProperty);
        set => SetValue(CommentTextProperty, value);
    }

    public string? CollectText
    {
        get => (string?)GetValue(CollectTextProperty);
        set => SetValue(CollectTextProperty, value);
    }

    public string? ShareText
    {
        get => (string?)GetValue(ShareTextProperty);
        set => SetValue(ShareTextProperty, value);
    }

    /// <summary>播放音量，0~100 整数百分比。</summary>
    public int Volume
    {
        get => (int)GetValue(VolumeProperty);
        set => SetValue(VolumeProperty, value);
    }

    /// <summary>前台这条播到底了（只在开了连播且页面在台上时抛）：由页面决定去取下一条。</summary>
    public event EventHandler? Ended;

    /// <summary>
    /// 换台是否还挂着：从发起装载到 libvlc 报 Playing 之前。
    /// 页面用它挡滚轮——上一次没落地就再滚，装载会被一路打断，每条都从头开始拉流，看着反而更慢。
    /// 卡住的装载不该拉滚轮陪葬：超过 <see cref="SwitchGuardMilliseconds"/> 就放手。
    /// </summary>
    public bool IsSwitching => _opening && Environment.TickCount64 - _switchStartedMs <= SwitchGuardMilliseconds;

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((VlcStageControl)d).Load((string?)e.NewValue ?? string.Empty);

    private static void OnCoverChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        _ = ((VlcStageControl)d).SetCoverAsync((string?)e.NewValue ?? string.Empty);

    private static void OnVideoSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((VlcStageControl)d).LayoutVideo();

    private static void OnInfoChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var stage = (VlcStageControl)d;
        stage.Info.Author = stage.Author;
        stage.Info.TimeText = stage.TimeText;
        stage.Info.Desc = stage.Desc;
    }

    private static void OnRailChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((VlcStageControl)d).RefreshRail();

    private static void OnVolumeSettingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((VlcStageControl)d).ApplyVolume();

    private void RefreshRail()
    {
        LikeCount.Text = DiggText ?? "0";
        CommentCount.Text = CommentText ?? "0";
        FavoriteCount.Text = CollectText ?? "0";
        RepostCount.Text = ShareText ?? "0";
        _ = LoadAvatarAsync();
    }

    /// <summary>头像是网络图：取回来可能已经换到下一条了，所以对不上地址就不往画布上盖。</summary>
    private async Task LoadAvatarAsync()
    {
        string url = Avatar ?? string.Empty;
        SoftwareBitmapSource? source = url.Length > 0 ? await BlurCover.LoadAvatarAsync(url) : null;
        if (Avatar == url)
        {
            AuthorAvatarBrush.ImageSource = source;
        }
    }

    private async Task SetCoverAsync(string url)
    {
        int version = ++_coverVersion;
        SoftwareBitmapSource? bitmap = url.Length > 0 ? await BlurCover.LoadAsync(url) : null;
        if (version == _coverVersion)
        {
            CoverImage.Source = bitmap;
        }
    }

    /// <summary>
    /// 换台：新 Media 交给 libvlc，上一条当场 Dispose。
    /// Play 内部会对 Media 再加一次原生引用，所以我们这份托管引用可以立刻还——
    /// MF 版缺的正是这个确定性，才让解码管线一直堆到 GC 才散。
    /// </summary>
    private void Load(string url)
    {
        if (url.Length == 0 || url == _playing)
        {
            return;
        }

        if (_player is null)
        {
            // 播放核还没建（等 VideoView 报出交换链选项）：现在放只会让 libvlc 把画面送进自建窗口
            _pendingUrl = url;
            return;
        }

        PlayUrl(url);
    }

    /// <summary>
    /// 日志里的地址标识：query 里只挑 video_id 出来，别把带签名的整条地址落盘。
    /// 一条视频一个页面，每页都以 host+path 开头，没有这个 id 日志里就分不出是哪一条。
    /// </summary>
    private static string UrlStub(string url)
    {
        int cut = url.IndexOf('?');
        if (cut <= 0)
        {
            return url;
        }

        const string Key = "video_id=";
        string query = url[(cut + 1)..];
        int at = query.IndexOf(Key, StringComparison.Ordinal);
        if (at < 0)
        {
            return url[..cut];
        }

        int end = query.IndexOf('&', at);
        string id = end > at ? query[at..end] : query[at..];
        return url[..cut] + "?" + id;
    }

    private void PlayUrl(string url)
    {
        if (_player is not MediaPlayer player || _libVlc is not LibVLC libVlc)
        {
            return;
        }

        _playing = url;
        _opening = true;
        _switchStartedMs = Environment.TickCount64;

        StageError.Visibility = Visibility.Collapsed;
        SetLoading(true);
        ProgressSlider.Value = 0;

        Media? previous = _media;
        // 必须走 Uri 重载：LibVLCSharp 3.10.1 的 Media(libVlc, string) 把字符串当**本地路径**建媒体，
        // 抖音这条 https 直链被它整串百分号编码成文件名，日志里就是 "looking for access module matching file"。
        // Uri 重载才走 libvlc_media_new_location。无窗工装 tools/VlcCheck 三组对照实测过：
        // Uri 重载能拿到时长 814800ms 并正常走位，字符串重载必失败。
        var media = new Media(libVlc, new Uri(url));
        _media = media;

        VlcLog.Write("app: Play " + UrlStub(url));

        player.Play(media);
        previous?.Dispose();
    }

    // ===== libvlc 事件（已转回 UI 线程） =====

    private void OnPlaying()
    {
        if (_tornDown || _player is not MediaPlayer player)
        {
            return;
        }

        VlcLog.Write($"app: Playing 事件到手，位置 {player.Time / 1000.0:F1}s / 总长 {player.Length / 1000.0:F1}s");
        _transport.Start();

        if (!_opening && player.IsPlaying)
        {
            // 暂停后续播：不该把续播点、倍速这些"起播时才做一次"的事再走一遍
            SetLoading(false);
            UpdatePlayPauseGlyph();
            return;
        }

        _opening = false;
        SetLoading(false);
        UpdatePlayPauseGlyph();
        ApplyRate();

        // 续播：这个地址本会话内看过就回到上次进度，太短的记录不值得跳
        if (_progress.TryGetValue(_playing, out double seconds) && seconds > ResumeMinSeconds)
        {
            player.Time = (long)(seconds * 1000);
        }

        // 候场：缓冲垫已经满了、首帧也出来了，停在这一帧上等上场
        if (_standby)
        {
            player.Pause();
        }
    }

    private void OnPaused()
    {
        if (_tornDown)
        {
            return;
        }

        _transport.Stop();
        UpdatePlayPauseGlyph();
    }

    private void OnStopped()
    {
        if (_tornDown)
        {
            return;
        }

        _opening = false;
        _transport.Stop();
        SetLoading(false);
        UpdatePlayPauseGlyph();
    }

    private void OnEndReached()
    {
        if (_tornDown)
        {
            return;
        }

        _opening = false;
        _transport.Stop();
        SetLoading(false);
        // 候场那条也可能播到底（短视频），它不是场上的，别拿它去推列表
        if (_autoPlay && IsLoaded && !_standby)
        {
            Ended?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnError()
    {
        if (_tornDown)
        {
            return;
        }

        _transport.Stop();
        if (!_opening)
        {
            return;
        }

        _opening = false;
        SetLoading(false);
        VlcLog.Write("app: EncounteredError，地址 " + UrlStub(_playing));
        StageError.Text = "libvlc 播不出这条：" + _playing;
        StageError.Visibility = Visibility.Visible;
    }

    /// <summary>250ms 一拍：主动读播放器的秒数刷滑块和时间，顺带记下续播点。</summary>
    private void RefreshTransport()
    {
        if (_tornDown || _player is not MediaPlayer player)
        {
            return;
        }

        double total = player.Length / 1000.0;
        if (total > 0)
        {
            ProgressSlider.Maximum = total;
        }

        double seconds = player.Time / 1000.0;
        if (_playing.Length > 0 && seconds > 0)
        {
            _progress[_playing] = seconds;
        }

        // 每 2 秒记一行时钟：位置跟不上墙钟 = 取数/解码供不上；位置跟得上但画面卡 = 出画这一环在丢帧。
        // 迟到条数只在这里出现，是判断"这两秒里到底迟了多少帧"的唯一依据。
        if (Environment.TickCount64 - _lastStatMs >= 2000)
        {
            _lastStatMs = Environment.TickCount64;
            int late = Interlocked.Exchange(ref _lateMessages, 0);
            VlcLog.Write($"app: 时钟 {seconds:F1}s / {total:F1}s（{player.Position:P0}）· 迟到 {late} 条");
        }

        if (!_scrubbing)
        {
            ProgressSlider.Value = seconds;
        }

        UpdateTimeLabel();
    }

    // ===== 传输控制 =====

    private void UpdatePlayPauseGlyph()
    {
        PlayPauseIcon.Glyph = _player is MediaPlayer player && player.IsPlaying ? PauseGlyph : PlayGlyph;
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown || _player is not MediaPlayer player)
        {
            return;
        }

        if (player.IsPlaying)
        {
            player.Pause();
        }
        else
        {
            player.Play();
        }

        UpdatePlayPauseGlyph();
    }

    private void UpdateTimeLabel()
    {
        if (_player is not MediaPlayer player)
        {
            return;
        }

        double total = player.Length / 1000.0;
        double seconds = player.Time / 1000.0;
        TimeLabel.Text = total > 0 ? FormatTime(seconds) + " / " + FormatTime(total) : FormatTime(seconds);
    }

    /// <summary>秒 → mm:ss，满一小时给 h:mm:ss。</summary>
    private static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0)
        {
            seconds = 0;
        }

        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1
            ? string.Format("{0:0}:{1:00}:{2:00}", (int)span.TotalHours, span.Minutes, span.Seconds)
            : string.Format("{0:00}:{1:00}", span.Minutes, span.Seconds);
    }

    private void SetLoading(bool on)
    {
        StageLoading.IsActive = on;
        StageLoading.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 把视频元素缩到画面实际比例并居中，四周让给模糊背景板——和 MF 版一个观感。
    /// 尺寸没变就不动宽高：写一次就是一次交换链重设，libvlc 得重建资源，白掉一帧。
    /// </summary>
    private void LayoutVideo()
    {
        double vw = VideoWidth;
        double vh = VideoHeight;
        double availW = VideoHost.ActualWidth;
        double availH = VideoHost.ActualHeight;

        if (vw > 0 && vh > 0 && availW > 0 && availH > 0)
        {
            double scale = Math.Min(availW / vw, availH / vh);
            double w = Math.Round(vw * scale);
            double h = Math.Round(vh * scale);
            if (Math.Abs(Video.Width - w) < 0.5 && Math.Abs(Video.Height - h) < 0.5)
            {
                return;
            }

            Video.HorizontalAlignment = HorizontalAlignment.Center;
            Video.VerticalAlignment = VerticalAlignment.Center;
            Video.Width = w;
            Video.Height = h;
        }
        else if (!double.IsNaN(Video.Width))
        {
            // 尺寸还不知道（或舞台还没布局）：先铺满，等数据/布局到了再收
            Video.HorizontalAlignment = HorizontalAlignment.Stretch;
            Video.VerticalAlignment = VerticalAlignment.Stretch;
            Video.Width = double.NaN;
            Video.Height = double.NaN;
        }
    }

    // ===== 进度条拖拽 =====

    private void OnProgressPressed(object sender, PointerRoutedEventArgs e) => _scrubbing = true;

    private void OnProgressReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_scrubbing)
        {
            SeekToSlider();
        }
    }

    private void OnProgressCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_scrubbing)
        {
            SeekToSlider();
        }
    }

    /// <summary>libvlc 的 seek 走它自己的分段请求，落点直接给毫秒，不需要我们预热任何字节。</summary>
    private void SeekToSlider()
    {
        _scrubbing = false;
        if (_player is MediaPlayer player)
        {
            player.Time = (long)(ProgressSlider.Value * 1000);
        }

        UpdateTimeLabel();
    }

    // ===== 底部面板显隐 =====

    private void OnRootPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        // Flyout 打开时不隐藏面板（鼠标可能移到 Flyout 上）
        if (VolumeFlyout.IsOpen || DanmakuSettingsFlyout.IsOpen)
        {
            return;
        }

        double y = e.GetCurrentPoint(Root).Position.Y;
        double threshold = Root.ActualHeight - 100;
        if (y >= threshold)
        {
            ShowPanel();
        }
        else
        {
            TryHidePanel();
        }
    }

    private void ShowPanel()
    {
        if (_panelVisible)
        {
            return;
        }

        double h = (ControlPanel.ActualHeight > 0 ? ControlPanel.ActualHeight : 60) + 16;
        var board = new Storyboard();

        var slide = new DoubleAnimation { From = h, To = 0, Duration = TimeSpan.FromMilliseconds(200) };
        Storyboard.SetTarget(slide, PanelTransform);
        Storyboard.SetTargetProperty(slide, "Y");
        board.Children.Add(slide);

        var fade = new DoubleAnimation { From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(200) };
        Storyboard.SetTarget(fade, ControlPanel);
        Storyboard.SetTargetProperty(fade, "Opacity");
        board.Children.Add(fade);

        // 标题区跟着面板一起上浮，否则两行描述正好被面板压住
        var lift = new DoubleAnimation { From = 0, To = -InfoLift(h), Duration = TimeSpan.FromMilliseconds(200) };
        Storyboard.SetTarget(lift, InfoTransform);
        Storyboard.SetTargetProperty(lift, "Y");
        board.Children.Add(lift);

        board.Completed += (_, _) =>
        {
            if (ReferenceEquals(_panelBoard, board))
            {
                _panelBoard = null;
            }
        };
        _panelBoard = board;
        board.Begin();
        _panelVisible = true;
    }

    private void TryHidePanel()
    {
        // 鼠标在面板内拖动进度条时不隐藏
        if (_scrubbing || !_panelVisible)
        {
            return;
        }

        double h = (ControlPanel.ActualHeight > 0 ? ControlPanel.ActualHeight : 60) + 16;
        var board = new Storyboard();

        var slide = new DoubleAnimation { From = 0, To = h, Duration = TimeSpan.FromMilliseconds(300) };
        Storyboard.SetTarget(slide, PanelTransform);
        Storyboard.SetTargetProperty(slide, "Y");
        board.Children.Add(slide);

        var fade = new DoubleAnimation { From = 1, To = 0, Duration = TimeSpan.FromMilliseconds(300) };
        Storyboard.SetTarget(fade, ControlPanel);
        Storyboard.SetTargetProperty(fade, "Opacity");
        board.Children.Add(fade);

        var lift = new DoubleAnimation { From = -InfoLift(h), To = 0, Duration = TimeSpan.FromMilliseconds(300) };
        Storyboard.SetTarget(lift, InfoTransform);
        Storyboard.SetTargetProperty(lift, "Y");
        board.Children.Add(lift);

        board.Completed += (_, _) =>
        {
            if (ReferenceEquals(_panelBoard, board))
            {
                _panelBoard = null;
            }
        };
        _panelBoard = board;
        board.Begin();
        _panelVisible = false;
    }

    /// <summary>
    /// 标题区该抬多高：panelTop 是面板顶缘距舞台底的距离（16 底边距 + 面板实测高），
    /// 抬到它上面再留 12 间隙；信息区收起时本来就占着 InfoRestInset 那段底距，所以要扣掉。
    /// </summary>
    private static double InfoLift(double panelTop) => Math.Max(0, panelTop + 12 - InfoRestInset);

    // ===== 面板功能按钮 =====

    private void OnDanmakuToggle(object sender, RoutedEventArgs e) { }

    private void OnDanmakuSend(object sender, RoutedEventArgs e)
    {
        string text = DanmakuInput.Text.Trim();
        if (text.Length == 0)
        {
            return;
        }

        // TODO: 发送弹幕（text）
        DanmakuInput.Text = string.Empty;
    }

    // 恢复默认：不透明 80%、显示区域两行、字体适中、速度适中
    private void OnDanmakuReset(object sender, RoutedEventArgs e)
    {
        DanmakuOpacitySlider.Value = 80;
        DanmakuAreaSlider.Value = 1;
        DanmakuFontSlider.Value = 1;
        DanmakuSpeedSlider.Value = 1;
    }

    private void OnDanmakuOpacityChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (DanmakuOpacityText is null)
        {
            return;
        }

        DanmakuOpacityText.Text = ((int)e.NewValue) + "%";
    }

    private void OnDanmakuAreaChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (DanmakuAreaText is null)
        {
            return;
        }

        DanmakuAreaText.Text = ((int)e.NewValue) switch
        {
            0 => "单行",
            1 => "两行",
            _ => "三行",
        };
    }

    private void OnDanmakuFontChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (DanmakuFontText is null)
        {
            return;
        }

        DanmakuFontText.Text = ((int)e.NewValue) switch
        {
            0 => "较小",
            1 => "适中",
            _ => "较大",
        };
    }

    private void OnDanmakuSpeedChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (DanmakuSpeedText is null)
        {
            return;
        }

        DanmakuSpeedText.Text = ((int)e.NewValue) switch
        {
            0 => "较慢",
            1 => "适中",
            _ => "较快",
        };
    }

    private void OnDanmakuList(object sender, RoutedEventArgs e) { }

    private void OnAutoPlayToggled(object sender, RoutedEventArgs e) => _autoPlay = ((ToggleSwitch)sender).IsOn;

    private void OnSpeedClick(object sender, RoutedEventArgs e)
    {
        _rateIndex = (_rateIndex + 1) % Rates.Length;
        ApplyRate();
    }

    /// <summary>倍速是 player 级状态，换台后 libvlc 会回到 1x，所以起播时也补一遍。</summary>
    private void ApplyRate()
    {
        double rate = Rates[_rateIndex];
        _player?.SetRate((float)rate);
        SpeedLabel.Text = rate.ToString("0.##") + "x";
    }

    private void OnClearScreenToggled(object sender, RoutedEventArgs e)
    {
        _cleared = ((ToggleSwitch)sender).IsOn;
        Info.Visibility = _cleared ? Visibility.Collapsed : Visibility.Visible;
        RightRail.Visibility = _cleared ? Visibility.Collapsed : Visibility.Visible;
        if (_cleared)
        {
            TryHidePanel();
        }
    }

    private void OnFullscreenClick(object sender, RoutedEventArgs e)
    {
        AppWindow window = AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(WindowNative.GetWindowHandle(this)));
        if (window.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            // 切回时复用切走前那个 presenter 实例：新建会把标题栏延伸、Tall 高度这些既有设置丢掉
            window.SetPresenter(_normalPresenter ??= OverlappedPresenter.Create());
        }
        else
        {
            _normalPresenter = window.Presenter as OverlappedPresenter;
            window.SetPresenter(FullScreenPresenter.Create());
        }
    }

    private void OnSmartClick(object sender, RoutedEventArgs e) { }

    private void OnSettingsClick(object sender, RoutedEventArgs e) { }

    // Windows App SDK 没有画中画：既无 IsPictureInPictureEnabled 也无 TryNewPictureInPictureAsync
    private void OnPipClick(object sender, RoutedEventArgs e) { }

    // 点赞/收藏/发评论都是写接口：匿名 ttwid 没有 sessionid，必吃登录墙，等登录态再按真实报文接
    private void OnAuthorClick(object sender, RoutedEventArgs e) { }

    private void OnLikeClick(object sender, RoutedEventArgs e) { }

    private void OnCommentClick(object sender, RoutedEventArgs e) { }

    private void OnFavoriteClick(object sender, RoutedEventArgs e) { }

    private void OnRepostClick(object sender, RoutedEventArgs e) { }

    /// <summary>滑块只写依赖属性：值经页面的双向绑定回到共享设置 VM，由它防抖落盘。</summary>
    private void OnVolumeChanged(object sender, RangeBaseValueChangedEventArgs e) => Volume = (int)e.NewValue;

    /// <summary>libvlc 的音量是 0~100 整数百分比，正好和设置里存的那个数一致，不再换算成 0~1。</summary>
    private void ApplyVolume()
    {
        int percent = Math.Clamp(Volume, 0, 100);
        if (_player is MediaPlayer player)
        {
            // 候场那条一律静音：音量条管的是场上这条
            player.Volume = _standby ? 0 : percent;
        }

        if (VolumeSlider.Value != percent)
        {
            VolumeSlider.Value = percent;
        }

        VolumeText.Text = percent + "%";
        VolumeIcon.Glyph = percent <= 0 ? "" : "";
    }

    /// <summary>进度条拖拽气泡的值转换：秒数显示成 mm:ss。</summary>
    private sealed class SecondsToolTipConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language) =>
            FormatTime(System.Convert.ToDouble(value));

        public object ConvertBack(object value, Type targetType, object parameter, string language) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// libvlc 的日志 + 我们的关键节点，落到 %LocalAppData%\WinDouYin\vlc.log。
    /// 每次运行从头覆盖：渲染这条路的线索是"本次启动到底挑了哪个 vout"，留着历史只会看错。
    /// 写文件失败（目录被占、盘满）不该把播放一起带走，所以整体吞掉。
    /// </summary>
    private static class VlcLog
    {
        private static readonly object Gate = new();
        private static readonly string FilePath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin", "vlc.log");

        /// <summary>一直开着的写入器：日志回调跑在 libvlc 的线程上，每行开/关一次文件那是给人添堵。</summary>
        private static System.IO.StreamWriter? _writer;

        public static void Open()
        {
            lock (Gate)
            {
                // 一条视频一个页面：每个页面都会来开一次日志。进程内只截一次，
                // 否则换台就把上一段日志截掉了——排查时正被这个坑过。
                if (_writer is not null)
                {
                    _writer.WriteLine($"=== {DateTime.Now:O} 新播放页 ===");
                    return;
                }
            }

            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
                lock (Gate)
                {
                    _writer = new System.IO.StreamWriter(FilePath, append: false) { AutoFlush = true };
                    _writer.WriteLine($"=== {DateTime.Now:O} ===");
                }
            }
            catch (Exception e)
            {
                System.Diagnostics.Debug.WriteLine("vlc.log 打不开：" + e.Message);
            }
        }

        public static void Write(string line)
        {
            try
            {
                // 行首带毫秒时间戳：libvlc 的 verbose 是按线程缓冲的，跨线程的先后在文件里本来就乱，
                // 判断"卡顿时谁在等谁"只能靠自己的时间戳
                string stamped = DateTime.Now.ToString("HH:mm:ss.fff") + " " + line;
                lock (Gate)
                {
                    _writer?.WriteLine(stamped);
                }
            }
            catch (Exception e)
            {
                System.Diagnostics.Debug.WriteLine("vlc.log 写不进：" + e.Message);
            }
        }
    }
}
