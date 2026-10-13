using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;
using WinDouYin.Native;
using WinRT.Interop;

namespace WinDouYin.Controls;

/// <summary>
/// MediaPlayerElement 版舞台（实验分支）：播放核换成 WinUI3 自带的 MediaPlayerElement，
/// 和 feat/libvlc-stage 上的 <c>VlcStageControl</c> 同接口、并排对照试效果。
///
/// 内存这条线**自己管，且尽量不在 UI 线程上做**（2026-10-13 第三版）：
/// - 换下来的 <see cref="MediaSource"/> 不能当场 Dispose（MF 还在读最后几块，RO_E_CLOSED 会裹成
///   0xC000027B 把进程带走），也不能不管（终结 RCW 时机不可控，几十条管线叠进程里）。
///   收尸队列**加锁跨线程**：UI 只负责入队，到期后的 Dispose 与删落地文件在线程池上的
///   <see cref="ReapLoopAsync"/> 里做，全程不占 UI；万一对象是线程亲和的，异常会被接住并转 UI 兜底一次；
/// - 块缓存记账（<see cref="MediaCache.FreeBehind"/>）同样丢线程池——它自带锁，不需要 UI；
/// - 取数端的异步段一律 ConfigureAwait(false)（见 HttpRangeStream）：网络续体不弹回 UI；
/// - 留在 UI 的只有真正必须 UI 的：元素尺寸、滑条/文字、以及媒体事件回灌后的收尾。
///
/// 取数其余部分沿用老 MF 版验证过的路：HttpRangeStream（UA/Referer 自备、PrimeAsync 先对质 CDN）、
/// 不行再回退整段落地。单实例、瞬时换台：宿主（ForYouPage）用两个 VideoPage 乒乓驱动。
/// </summary>
public sealed partial class MfStageControl : UserControl
{
    private const string PlayGlyph = "\uE768";
    private const string PauseGlyph = "\uE769";

    /// <summary>装载发起后到 Playing 之间的兜底上限：卡住太久不该把滚轮一起锁死。</summary>
    private const long SwitchGuardMilliseconds = 5000;

    /// <summary>看过这么久以内不值得记续播点，也别往回跳。</summary>
    private const double ResumeMinSeconds = 5;

    /// <summary>播放源从播放器上摘下来之后，隔这么久再显式 Dispose：给 MF 最后几块读干净的时间。</summary>
    private const long SourceReapDelayMs = 3000;

    /// <summary>续播两张表的键上限：看过几百条后不许无限攒。</summary>
    private const int SeenCap = 200;

    /// <summary>工作集修剪阈值（整进程工作集，含共享页）：任务管理器那条"内存"读数要守住的线在它下面。
    /// 32GB 物理内存上热力图约 1%（≈330MB）起步泛黄，这里按整工作集 350MB 掐线，
    /// 专用工作集（TM 显示的那条）天然比它低一档，落在线内。</summary>
    private const long TrimThresholdBytes = 350L * 1024 * 1024;

    /// <summary>两次修剪之间至少隔这么久：别把播放中要用的帧页反复抖进 standby。</summary>
    private const long TrimIntervalMs = 5000;

    /// <summary>尺寸变化日志最快 500ms 记一条：拖拽缩放时它每帧都来，而 MfLog 是同步写盘，逐条落盘会把 resize 循环拖慢。</summary>
    private const long SizeLogIntervalMs = 500;

    /// <summary>窗口缩放停止后多久才允许修剪：缩放期间（或刚停下）不做页表活，免得帧上添堵。</summary>
    private const long ResizeQuietMs = 1500;

    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(null, OnSourceChanged));

    public static readonly DependencyProperty CoverProperty = DependencyProperty.Register(
        nameof(Cover),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(null, OnCoverChanged));

    /// <summary>
    /// 画面原始宽高（像素），来自 feed 的 video.width/height。
    /// 按比例缩元素由数据侧带进来——元素铺满整个舞台的话，播放器自己补的那块黑边会把模糊背景板整个盖掉。
    /// </summary>
    public static readonly DependencyProperty VideoWidthProperty = DependencyProperty.Register(
        nameof(VideoWidth),
        typeof(int),
        typeof(MfStageControl),
        new PropertyMetadata(0, OnVideoSizeChanged));

    public static readonly DependencyProperty VideoHeightProperty = DependencyProperty.Register(
        nameof(VideoHeight),
        typeof(int),
        typeof(MfStageControl),
        new PropertyMetadata(0, OnVideoSizeChanged));

    // 右侧竖排：头像地址 + 四个已格式化的计数，只搬家，不参与播放
    public static readonly DependencyProperty AvatarProperty = DependencyProperty.Register(
        nameof(Avatar),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(null, OnRailChanged));

    public static readonly DependencyProperty DiggTextProperty = DependencyProperty.Register(
        nameof(DiggText),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata("0", OnRailChanged));

    public static readonly DependencyProperty CommentTextProperty = DependencyProperty.Register(
        nameof(CommentText),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata("0", OnRailChanged));

    public static readonly DependencyProperty CollectTextProperty = DependencyProperty.Register(
        nameof(CollectText),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata("0", OnRailChanged));

    public static readonly DependencyProperty ShareTextProperty = DependencyProperty.Register(
        nameof(ShareText),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata("0", OnRailChanged));

    // 音量：页面双向绑到共享设置 VM（改即防抖落盘），控件这边把它交给播放器
    public static readonly DependencyProperty VolumeProperty = DependencyProperty.Register(
        nameof(Volume),
        typeof(int),
        typeof(MfStageControl),
        new PropertyMetadata(100, OnVolumeSettingChanged));

    // 信息区数据：只往子控件上搬
    public static readonly DependencyProperty AuthorProperty = DependencyProperty.Register(
        nameof(Author),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(null, OnInfoChanged));
    public static readonly DependencyProperty TimeTextProperty = DependencyProperty.Register(
        nameof(TimeText),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(null, OnInfoChanged));

    public static readonly DependencyProperty DescProperty = DependencyProperty.Register(
        nameof(Desc),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(null, OnInfoChanged));

    private readonly DispatcherQueue _ui;
    private readonly DispatcherQueueTimer _transport;

    /// <summary>常驻整理拍：每 5 秒看一眼工作集，越线就修剪（见 TrimWorkingSetIfHigh）。</summary>
    private readonly DispatcherQueueTimer _housekeep;
    private long _lastTrimMs;

    /// <summary>视频元素的落位合拍器：拖拽缩放期间不逐帧重配视频面（那是帧成本大头），停下 220ms 落一次最终位置。</summary>
    private readonly DispatcherQueueTimer _layoutSettle;
    private long _lastHostResizeMs;
    private long _lastSizeLogMs;

    /// <summary>上一次修剪还在路上？页表活丢给了线程池，同时只许一单。</summary>
    private volatile bool _trimBusy;

    /// <summary>最近一次窗口尺寸变动的时刻（MainWindow 每有 SizeChanged 就标进来）。</summary>
    private static long _lastWindowResizeMs = long.MinValue;

    /// <summary>宿主在 RootLayout 每次尺寸变动时调这里：缩放进行中不修剪——缩放的帧比页表账重要。</summary>
    internal static void NoteWindowResize() => _lastWindowResizeMs = Environment.TickCount64;

    /// <summary>
    /// WinUI3 自带的播放核：MediaPlayerElement + Windows.Media.Playback.MediaPlayer（Media Foundation）。
    /// 不需要 libvlc 那套"交换链选项必须喂给 LibVLC 构造函数"的仪式——组合由 MediaPlayerElement 自己管。
    /// </summary>
    private readonly MediaPlayer _player = new();

    /// <summary>页面被换掉时整套拆干净（一条视频一个页面，见 Views/VideoPage），
    /// 之后迟到的媒体线程回调一律不许再碰 XAML。</summary>
    private bool _tornDown;

    /// <summary>当前这条的播放源 / 取数流 / 落地文件。</summary>
    private MediaSource? _media;
    private HttpRangeStream? _stream;
    private string? _tempPath;

    /// <summary>
    /// 换台松手的旧源收进这里延后处理。**不许改成当场 Dispose**：MF 还在读最后几块，
    /// 一关源就是从 XAML 里返回 RO_E_CLOSED，裹成 0xC000027B 存根异常把进程带走（老 MF 版的旧账）。
    /// 也**不许改成只松引用**：终结 RCW 的时机不可控，几十条解码管线叠在进程里，内存就是那么涨的。
    /// 队列是跨线程的（UI 入队 / 线程池收尸），用锁守着；Dispose 全程不在 UI 线程上做。
    /// </summary>
    private readonly object _corpseGate = new();
    private readonly Queue<(MediaSource? Source, string? Temp, long RetiredMs)> _corpses = new();

    /// <summary>收尸循环：只在队列非空时活着，线程池上跑，空了自己退场，下次入队再起。</summary>
    private Task? _reaper;

    /// <summary>装载版本号：MF 的装载是异步的，晚到的旧装载不许把新装载顶掉。</summary>
    private int _loadVersion;

    private string _playing = string.Empty;
    private int _coverVersion;
    private bool _opening;
    private long _switchStartedMs;
    private bool _scrubbing;

    // 面板本地能力：连播开关、倍速当前档、切全屏前留住的那个 presenter
    private bool _autoPlay;
    private bool _cleared;
    private int _rateIndex = 1;
    private OverlappedPresenter? _normalPresenter;
    private static readonly double[] Rates = [0.75, 1, 1.25, 1.5, 2];

    /// <summary>会话内续播：按播放地址记秒数，切回来时跳回去（关进程即清空，不落盘）。
    /// 总时长另记一份：装载时要用"进度/总时长"换成字节偏移，提前把 seek 落点那块取进内存。
    /// 两张表的键自己设上限（<see cref="SeenCap"/>），看过几百条后由 <see cref="_seenOrder"/> 顺次回收。</summary>
    private readonly Dictionary<string, double> _progress = [];
    private readonly Dictionary<string, double> _duration = [];
    private readonly Queue<string> _seenOrder = [];

    // 底部浮动面板：鼠标进入热区滑上来，移出滑下去
    private bool _panelVisible;
    private Storyboard? _panelBoard;

    /// <summary>标题区收起时的底部留白，与 VideoInfoControl.xaml 里 Margin 的底边值一致。</summary>
    private const double InfoRestInset = 16;

    public MfStageControl()
    {
        InitializeComponent();
        _ui = DispatcherQueue;

        MfLog.Open();

        // 播放核现在就建：MediaPlayerElement 不等任何初始化回调，组合它自己管
        Video.SetMediaPlayer(_player);
        Video.Loaded += (_, _) => MfLog.Write($"app: 舞台 Loaded {Video.ActualWidth:F0}x{Video.ActualHeight:F0}");

        // MediaPlayer 的事件从媒体线程抛出，一律转回 UI 线程再碰 XAML
        _player.MediaOpened += (_, _) => _ui.TryEnqueue(OnMediaOpened);
        _player.MediaFailed += (_, e) => _ui.TryEnqueue(() => OnMediaFailed(e));
        _player.MediaEnded += (_, _) => _ui.TryEnqueue(OnEndReached);
        _player.PlaybackSession.PlaybackStateChanged += (_, _) => _ui.TryEnqueue(OnPlaybackState);

        // 面板尺寸变化记一笔就够——拖拽缩放时它每帧都来，逐条同步落盘会把 resize 循环拖慢
        Video.SizeChanged += (_, e) =>
        {
            long now = Environment.TickCount64;
            if (now - _lastSizeLogMs < SizeLogIntervalMs)
            {
                return;
            }

            _lastSizeLogMs = now;
            MfLog.Write($"app: 面板 {e.PreviousSize.Width:F0}x{e.PreviousSize.Height:F0} → {e.NewSize.Width:F0}x{e.NewSize.Height:F0}");
        };

        // 可用区尺寸变了：先裁 VideoHost 防溢，再决定视频元素动不动。
        // 量尺结论：拖拽缩放时应用代码自占 0ms、帧率却只有 20~40——大头在"视频面逐帧重配"这类帧成本上，
        // 所以骤发期间冻结视频元素，停下 220ms 由合拍器落一次最终位置。
        _layoutSettle = _ui.CreateTimer();
        _layoutSettle.Interval = TimeSpan.FromMilliseconds(220);
        _layoutSettle.IsRepeating = false;
        _layoutSettle.Tick += (_, _) => LayoutVideo();
        VideoHost.SizeChanged += (_, _) =>
        {
            if (!MainWindow.ResizeWorkEnabled)
            {
                // 诊断实验：窗口缩放时只把新尺寸应用一次；冻结/合拍/裁剪全不跑
                LayoutVideo();
                return;
            }

            UpdateVideoHostClip();
            bool midBurst = Environment.TickCount64 - _lastHostResizeMs < 250;
            _lastHostResizeMs = Environment.TickCount64;
            if (!midBurst)
            {
                // 骤发的第一拍照常落位，免得单击式变化也要等合拍
                LayoutVideo();
            }

            _layoutSettle.Stop();
            _layoutSettle.Start();
        };

        // 进度不靠媒体事件：PositionChanged 的频率看解码器心情，统一按 250ms 主动读，停播即停表。
        // 表被暂停停过之后，恢复播放的 Playing 那一档必须把它拉回来（见 OnPlaybackState），
        // 不然就是"进度条有概率不动"。
        _transport = _ui.CreateTimer();
        _transport.Interval = TimeSpan.FromMilliseconds(250);
        _transport.Tick += (_, _) => RefreshTransport();

        // 常驻整理拍：每 5 秒看一眼工作集，越线就修剪——目的是让任务管理器那条"内存"读数稳定在阈值下，
        // 和播放逻辑无关；拆台时一起停掉
        _housekeep = _ui.CreateTimer();
        _housekeep.Interval = TimeSpan.FromSeconds(5);
        _housekeep.Tick += (_, _) => TrimWorkingSetIfHigh();
        _housekeep.Start();

        // 一条视频一个页面：页面被换掉就该把播放源松掉，不留给 GC 拖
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

    /// <summary>幕外候场中（见 <see cref="Standby"/>）。</summary>
    private bool _standby;

    /// <summary>
    /// 候场态：静音 + 起播即停。幕外那条页面用它预热下一条——媒体开出来、首帧解好停在那儿，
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
            ApplyVolume();
            if (_standby)
            {
                if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
                {
                    _player.Pause();
                }
            }
            else if (_player.Source is not null)
            {
                _player.Play();
            }
        }
    }

    /// <summary>
    /// 页面被换掉：停表、松掉播放源（源交给延后收尸，见 <see cref="_corpses"/>）。
    /// </summary>
    private void Teardown()
    {
        _tornDown = true;
        _transport.Stop();
        _housekeep.Stop();
        try
        {
            _player.Pause();
        }
        catch (Exception e)
        {
            MfLog.Write("app: 拆台时 Pause 抛了：" + e.Message);
        }

        _player.Source = null;
        Retire(_media, _tempPath);
        _media = null;
        _stream = null;
        _tempPath = null;
    }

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
    /// 换台是否还挂着：从发起装载到播放器报 Playing 之前。
    /// 页面用它挡滚轮——上一次没落地就再滚，装载会被一路打断，每条都从头开始拉流，看着反而更慢。
    /// 卡住的装载不该拉滚轮陪葬：超过 <see cref="SwitchGuardMilliseconds"/> 就放手。
    /// </summary>
    public bool IsSwitching => _opening && Environment.TickCount64 - _switchStartedMs <= SwitchGuardMilliseconds;

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((MfStageControl)d).Load((string?)e.NewValue ?? string.Empty);

    private static void OnCoverChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        _ = ((MfStageControl)d).SetCoverAsync((string?)e.NewValue ?? string.Empty);

    private static void OnVideoSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((MfStageControl)d).LayoutVideo();

    private static void OnInfoChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var stage = (MfStageControl)d;
        stage.Info.Author = stage.Author;
        stage.Info.TimeText = stage.TimeText;
        stage.Info.Desc = stage.Desc;
    }

    private static void OnRailChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((MfStageControl)d).RefreshRail();

    private static void OnVolumeSettingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((MfStageControl)d).ApplyVolume();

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
    /// 换台：地址变了就重新装载，上一条的源按"延后收尸"处理（见 LoadAsync 末尾）。
    /// </summary>
    private void Load(string url)
    {
        if (url.Length == 0 || url == _playing)
        {
            return;
        }

        _ = LoadAsync(url);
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

    /// <summary>
    /// 换台装载：取数走 HttpRangeStream（自带 UA/Referer，先 PrimeAsync 确认 CDN 接受分段请求），
    /// 交媒体用 MediaSource.CreateFromStream；Range 这条路走不通再回退整段落地（老的保底路）。
    /// </summary>
    private async Task LoadAsync(string url)
    {
        int version = ++_loadVersion;
        _playing = url;
        _opening = true;
        _switchStartedMs = Environment.TickCount64;

        StageError.Visibility = Visibility.Collapsed;
        SetLoading(true);
        ProgressSlider.Value = 0;

        MediaSource media;
        string? tempPath = null;
        HttpRangeStream? stream = null;
        try
        {
            // PrimeAsync 会同步确认 CDN 接受分段请求（/play/ 那条会先 302 到 weba 节点），
            // 失败在这里就能抓到——CreateFromStream 本身不碰网络，MF 要到自己的线程上读数据才报错，那时已经来不及回退。
            stream = new HttpRangeStream(url);
            await stream.PrimeAsync();

            // 回看带着续播点起播：先把 seek 落点附近取进内存再交给播放器，
            // 否则 MF 落到那个偏移的第一读就是同步 HTTP（100~300ms 断供），那一下就是往回切的掉帧。
            if (_progress.TryGetValue(url, out double resume) && _duration.TryGetValue(url, out double total) && total > 0.5)
            {
                await stream.WarmAsync((long)(resume / total * stream.Length), CancellationToken.None);
            }

            media = MediaSource.CreateFromStream(stream.AsRandomAccessStream(), "video/mp4");
        }
        catch (Exception rangeFailure)
        {
            // 回退到整段落地：这是最早真正播出来过的那条路，代价是要等下载完。
            try
            {
                tempPath = await HttpRangeStream.DownloadToTempFileAsync(url);
                media = MediaSource.CreateFromUri(new Uri(tempPath));
            }
            catch (Exception fileFailure)
            {
                if (version == _loadVersion)
                {
                    OnError("range: " + rangeFailure.Message + " | file: " + fileFailure.Message);
                }

                return;
            }
        }

        if (version != _loadVersion || _tornDown)
        {
            // 已被后续装载取代（或页面已拆），这条作废
            DeleteTempFile(tempPath);
            return;
        }

        MediaSource? previous = _media;
        string? previousTemp = _tempPath;
        _media = media;
        _stream = stream;
        _tempPath = tempPath;
        MfLog.Write("app: Play " + UrlStub(url));
        _player.Source = media;
        _player.Play();

        // 上一条现在才真正松手：按延后收尸的规矩处理（线程池上关管线、删落地文件）
        Retire(previous, previousTemp);

        // 诊断时间线：每换一条记一行内存读数，配合 VS 快照判断坡从第几条起爬
        int corpses;
        lock (_corpseGate)
        {
            corpses = _corpses.Count;
        }

        MfLog.Write($"app: 换台后内存 " + MemNote() + $" · 待葬 {corpses}");
    }

    /// <summary>
    /// 换下来的播放源进待葬队列。UI 线程只做这一下入队；到点后的 Dispose 在线程池上跑（见 <see cref="ReapLoopAsync"/>）。
    /// 不 Dispose 会叠管线、当场 Dispose 会炸 RO_E_CLOSED——延后 + 异步是这两个约束之间的落点。
    /// </summary>
    private void Retire(MediaSource? source, string? tempPath)
    {
        if (source is null && tempPath is null)
        {
            return;
        }

        lock (_corpseGate)
        {
            _corpses.Enqueue((source, tempPath, Environment.TickCount64));
            if (_reaper is null)
            {
                _reaper = Task.Run(ReapLoopAsync);
            }
        }
    }

    /// <summary>
    /// 收尸循环：睡 500ms 看一眼队头，到期就连 Dispose 带删落地文件一起做——全程线程池，不占 UI。
    /// 队列空了自己退场（在锁里置空，和 Retire 的"空就起"配成一对，不留真空窗口）。
    /// </summary>
    private async Task ReapLoopAsync()
    {
        while (true)
        {
            await Task.Delay(500).ConfigureAwait(false);

            long now = Environment.TickCount64;
            var due = new List<(MediaSource? Source, string? Temp)>();
            lock (_corpseGate)
            {
                while (_corpses.Count > 0 && now - _corpses.Peek().RetiredMs >= SourceReapDelayMs)
                {
                    (MediaSource? source, string? temp, _) = _corpses.Dequeue();
                    due.Add((source, temp));
                }
            }

            if (due.Count == 0)
            {
                lock (_corpseGate)
                {
                    if (_corpses.Count == 0)
                    {
                        _reaper = null;
                        return;
                    }
                }

                continue;
            }

            foreach ((MediaSource? source, string? temp) in due)
            {
                if (source is not null)
                {
                    try
                    {
                        // 关源会让 WinRT 适配器回收 HttpRangeStream，它租的 1MB 工作缓冲在这里才真正归还
                        source.Dispose();
                    }
                    catch (Exception ex)
                    {
                        // 多数是线程亲和问题：这一具转回 UI 兜底一次，其余照旧不往上抛
                        MfLog.Write("app: 线程池回收被拒（" + ex.GetType().Name + "），转 UI 兜底：" + ex.Message);
                        _ui.TryEnqueue(() =>
                        {
                            try
                            {
                                source.Dispose();
                            }
                            catch (Exception inner)
                            {
                                MfLog.Write("app: UI 兜底回收也失败：" + inner.Message);
                            }
                        });
                    }
                }

                DeleteTempFile(temp);
            }

            MfLog.Write($"app: 收尸 {due.Count} 具后内存 " + MemNote());
        }
    }

    // ===== 媒体事件（已转回 UI 线程） =====

    /// <summary>媒体开出来了（时长/自然尺寸就绪）。</summary>
    private void OnMediaOpened()
    {
        if (_tornDown)
        {
            return;
        }

        var session = _player.PlaybackSession;
        MfLog.Write($"app: MediaOpened 总长 {session.NaturalDuration.TotalSeconds:F1}s · 画面 {session.NaturalVideoWidth}x{session.NaturalVideoHeight}");
    }

    /// <summary>播放状态变了：Playing 那一档里做起播收尾（续播跳点、倍速、候场即停）。</summary>
    private void OnPlaybackState()
    {
        if (_tornDown)
        {
            return;
        }

        MediaPlaybackState state = _player.PlaybackSession.PlaybackState;

        if (state == MediaPlaybackState.Playing)
        {
            // 不管是新装载落地，还是从暂停/候场恢复：250ms 刷表这一拍都必须活着。
            // 它被 Paused 停过表，这里不拉回来就是"进度条有概率不动"——恢复播放永远会走到这一档。
            _transport.Start();

            if (!_opening)
            {
                // 暂停后续播：不该把续播点、倍速这些"起播时才做一次"的事再走一遍
                SetLoading(false);
                UpdatePlayPauseGlyph();
                RefreshTransport();
                return;
            }

            _opening = false;
            SetLoading(false);
            UpdatePlayPauseGlyph();
            ApplyRate();

            // 续播：这个地址本会话内看过就回到上次进度，太短的记录不值得跳
            if (_progress.TryGetValue(_playing, out double seconds) && seconds > ResumeMinSeconds)
            {
                _player.PlaybackSession.Position = TimeSpan.FromSeconds(seconds);
            }

            // 候场：媒体已经开出来、首帧解好了，停在这一帧上等上场
            if (_standby)
            {
                _player.Pause();
            }

            return;
        }

        if (state == MediaPlaybackState.Opening || state == MediaPlaybackState.Buffering)
        {
            SetLoading(true);
            return;
        }

        // Paused / None：停表；装载中撞上就收掉加载提示（别把转圈亮到下一帧）
        _transport.Stop();
        UpdatePlayPauseGlyph();
        if (_opening)
        {
            _opening = false;
            SetLoading(false);
        }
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

    private void OnMediaFailed(MediaPlayerFailedEventArgs e)
    {
        OnError(e.Error + " · " + e.ErrorMessage);
    }

    /// <summary>播不出来：原文上屏（装载阶段的失败才报，后面偶发的一律吞掉）。</summary>
    private void OnError(string detail)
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
        MfLog.Write("app: 播不出 " + UrlStub(_playing) + " —— " + detail);
        StageError.Text = "MediaPlayer 播不出这条：" + detail;
        StageError.Visibility = Visibility.Visible;
    }

    /// <summary>250ms 一拍：读播放会话的秒数刷滑块和时间，顺带记下续播点、回收身后的块。</summary>
    private void RefreshTransport()
    {
        if (_tornDown)
        {
            return;
        }

        var session = _player.PlaybackSession;
        double total = session.NaturalDuration.TotalSeconds;
        if (total > 0)
        {
            ProgressSlider.Maximum = total;
        }

        double seconds = session.Position.TotalSeconds;
        if (double.IsNaN(seconds))
        {
            return;
        }

        if (_playing.Length > 0 && seconds > 0)
        {
            if (!_progress.ContainsKey(_playing))
            {
                // 新地址入表：超上限就从最早那条开始自己回收，不让这两张表无限攒
                _seenOrder.Enqueue(_playing);
                while (_seenOrder.Count > SeenCap)
                {
                    string oldest = _seenOrder.Dequeue();
                    _progress.Remove(oldest);
                    _duration.Remove(oldest);
                }
            }

            _progress[_playing] = seconds;
            if (total > 0)
            {
                _duration[_playing] = total;

                // 播放点往前走了：身后的块该让位了。这笔记账自带锁、不碰 UI，直接丢线程池
                string url = _playing;
                _ = Task.Run(() => MediaCache.FreeBehind(url, seconds, total));
            }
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
        PlayPauseIcon.Glyph = _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing ? PauseGlyph : PlayGlyph;
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown || _player.Source is null)
        {
            return;
        }

        if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
        {
            _player.Pause();
        }
        else
        {
            _player.Play();
        }

        UpdatePlayPauseGlyph();
    }

    private void UpdateTimeLabel()
    {
        if (_tornDown)
        {
            return;
        }

        double total = _player.PlaybackSession.NaturalDuration.TotalSeconds;
        double seconds = _player.PlaybackSession.Position.TotalSeconds;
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

    /// <summary>把视频宿主裁到自身边界：拖拽期间视频元素冻结在旧尺寸，裁一刀防止它探进信息区。</summary>
    private void UpdateVideoHostClip()
    {
        double w = VideoHost.ActualWidth;
        double h = VideoHost.ActualHeight;
        if (w <= 0 || h <= 0)
        {
            VideoHost.Clip = null;
            return;
        }

        if (VideoHost.Clip is RectangleGeometry clip)
        {
            clip.Rect = new Rect(0, 0, w, h);
        }
        else
        {
            VideoHost.Clip = new RectangleGeometry { Rect = new Rect(0, 0, w, h) };
        }
    }

    /// <summary>
    /// 把视频元素缩到画面实际比例并居中，四周让给模糊背景板——和 libvlc 版一个观感。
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

    /// <summary>MF 的 seek 落点直接给播放会话；读不到源（已拆台/未装载）就什么都不做。</summary>
    private void SeekToSlider()
    {
        _scrubbing = false;
        if (_tornDown || _player.Source is null)
        {
            return;
        }

        _player.PlaybackSession.Position = TimeSpan.FromSeconds(ProgressSlider.Value);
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

    /// <summary>倍速是播放会话级状态，换台后新源会回到 1x，所以起播时也补一遍。</summary>
    private void ApplyRate()
    {
        double rate = Rates[_rateIndex];
        _player.PlaybackSession.PlaybackRate = rate;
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

    /// <summary>MF 的音量是 0~1 浮点，设置里存的是 0~100 整数百分比，这里换算；候场那条一律静音。</summary>
    private void ApplyVolume()
    {
        int percent = Math.Clamp(Volume, 0, 100);
        _player.Volume = _standby ? 0 : percent / 100.0;

        if (VolumeSlider.Value != percent)
        {
            VolumeSlider.Value = percent;
        }

        VolumeText.Text = percent + "%";
        VolumeIcon.Glyph = percent <= 0 ? "\uE784" : "\uE767";
    }

    /// <summary>进度条拖拽气泡的值转换：秒数显示成 mm:ss。</summary>
    private sealed class SecondsToolTipConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language) =>
            FormatTime(System.Convert.ToDouble(value));

        public object ConvertBack(object value, Type targetType, object parameter, string language) =>
            throw new NotSupportedException();
    }

    /// <summary>诊断用一行的"私有内存 / 工作集 / 托管堆"读数：任务管理器那条"内存"≈工作集那一档。</summary>
    private static string MemNote()
    {
        long priv = System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64;
        long ws = Environment.WorkingSet;
        long managed = GC.GetTotalMemory(false);
        return $"私有 {priv / 1048576}MB · 工作集 {ws / 1048576}MB · 托管 {managed / 1048576}MB";
    }

    [System.Runtime.InteropServices.DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    /// <summary>
    /// 工作集修剪：整进程工作集超过阈值就把页挪回 standby（EmptyWorkingSet——任务管理器自己打开时干的
    /// 也是同一件事）。这是**显示层的治理**：它不释放内存，真实 commit 不因此下降；被挪走的页在需要时
    /// 软缺页回来（微秒级），对播放无感，但任务管理器那条"内存"（专用工作集）能稳定压在阈值下。
    ///
    /// 三条刹车（2026-10-13 掉帧事故后加）：**页表活丢线程池**——EmptyWorkingSet 是同步全量走的，
    /// 几百 MB 的账在 UI 线程上做就是一次肉眼可见的顿帧；**窗口缩放期间不修剪**（含刚停下 1.5 秒），
    /// 否则拖拽时也被插一刀、且修剪后每个重绘帧都要软缺页回填；**同时只许一单**，别叠着做。
    /// </summary>
    private void TrimWorkingSetIfHigh()
    {
        long now = Environment.TickCount64;
        if (now - _lastTrimMs < TrimIntervalMs
            || now - _lastWindowResizeMs < ResizeQuietMs
            || _trimBusy
            || Environment.WorkingSet <= TrimThresholdBytes)
        {
            return;
        }

        _lastTrimMs = now;
        long before = Environment.WorkingSet;
        _trimBusy = true;

        _ = Task.Run(() =>
        {
            try
            {
                EmptyWorkingSet(System.Diagnostics.Process.GetCurrentProcess().Handle);
            }
            catch (Exception e)
            {
                MfLog.Write("app: 工作集修剪失败：" + e.Message);
            }
            finally
            {
                _trimBusy = false;
            }

            MfLog.Write($"app: 工作集修剪 {before / 1048576}MB → {Environment.WorkingSet / 1048576}MB");
        });
    }

    private static void DeleteTempFile(string? path)
    {
        if (path is null)
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            /* 播放器还占着就留给进程退出后清理 */
        }
    }

    /// <summary>
    /// 舞台的关键节点，落到 %LocalAppData%\WinDouYin\mf.log。
    /// 每次运行从头覆盖：这条分支要看的正是"本次启动 Media Foundation 走到哪一步"，留着历史只会看错。
    /// 写文件失败（目录被占、盘满）不该把播放一起带走，所以整体吞掉。
    /// </summary>
    private static class MfLog
    {
        private static readonly object Gate = new();
        private static readonly string FilePath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin", "mf.log");

        /// <summary>一直开着的写入器。</summary>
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
                System.Diagnostics.Debug.WriteLine("mf.log 打不开：" + e.Message);
            }
        }

        public static void Write(string line)
        {
            try
            {
                // 行首带毫秒时间戳：跨线程的先后在文件里本来就乱，判断"卡顿时谁在等谁"只能靠自己的时间戳
                string stamped = DateTime.Now.ToString("HH:mm:ss.fff") + " " + line;
                lock (Gate)
                {
                    _writer?.WriteLine(stamped);
                }
            }
            catch (Exception e)
            {
                System.Diagnostics.Debug.WriteLine("mf.log 写不进：" + e.Message);
            }
        }
    }
}
