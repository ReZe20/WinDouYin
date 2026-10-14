using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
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
using Windows.Graphics;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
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

    // 连播：持久化设置（settings.json 的 AutoPlay），两条视频页共享同一个值——
    // 页面把它双向绑到共享设置 VM 上（改即防抖落盘），控件这边只管把开关和播放行为对上
    public static readonly DependencyProperty AutoPlayProperty = DependencyProperty.Register(
        nameof(AutoPlay),
        typeof(bool),
        typeof(MfStageControl),
        new PropertyMetadata(false, OnAutoPlaySettingChanged));

    // 弹幕开关：页面双向绑到共享设置 VM（跨启动记住），控件这边把值落到层上
    public static readonly DependencyProperty DanmakuOnProperty = DependencyProperty.Register(
        nameof(DanmakuOn),
        typeof(bool),
        typeof(MfStageControl),
        new PropertyMetadata(true, OnDanmakuOnSettingChanged));

    // 这条视频的 id：加入稍后再看要用它（那个接口按 aweme_id 走），弹幕也按它取（换条就重取）
    public static readonly DependencyProperty ItemIdProperty = DependencyProperty.Register(
        nameof(ItemId),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(null, OnItemIdChanged));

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

    /// <summary>面板本地能力：倍速当前档、切全屏前留住的那个 presenter</summary>
    private bool _autoPlay;

    /// <summary>正在从设置回灌开关？回灌那一下也会触发 Toggled，不掐断就和"开关改动写回设置"踢成环。</summary>
    private bool _autoPlaySyncing;
    private bool _cleared;
    private int _rateIndex = 1;

    /// <summary>进真全屏前是不是已经沉浸着（退出全屏要还原成那样，别把程序内全屏一起关了）。</summary>
    private bool _immersiveBeforeFullscreen;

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

    // ===== 弹幕层 =====
    // 开关与四项设置都是"真作用在这一层上"的：关掉整层收起并清空，四项改的是正在飞的那些字。
    // 数据走 danmaku/get_v2（NativeFeed.DanmakuPageAsync）：换条清空重取第一页，之后随播放进度续页、吐字。

    /// <summary>弹幕开着吗（对应面板那枚「弹」开关，默认开）。</summary>
    private bool _danmakuOn = true;

    /// <summary>显示区域：0/1/2 → 一行/两行/三行。</summary>
    private int _danmakuRows = 1;

    /// <summary>不透明度 0~1（面板给的是百分比）。</summary>
    private double _danmakuOpacity = 0.8;

    /// <summary>字体档：0/1/2 → 较小/适中/较大，换算成 px 见 DanmakuFontSize。</summary>
    private int _danmakuFont = 1;

    /// <summary>速度档：0/1/2 → 较慢/适中/较快，换算成 px/s 见 DanmakuSpeed。</summary>
    private int _danmakuSpeed = 1;

    /// <summary>
    /// 在飞的弹幕。每条一条合成器动画（Storyboard，跑在合成线程上，不跟 UI 线程抢帧），
    /// 位置由"视频时间 − 这条的时间"决定，所以暂停、拖拽、倍速都跟着视频走（见 SeekDanmaku / SyncDanmakuMotion）。
    /// </summary>
    private readonly List<DanmakuRun> _danmakuRuns = [];

    /// <summary>本会话点"点赞"过的弹幕 id（界面状态，服务端那一发等写接口接线）。</summary>
    private readonly HashSet<string> _likedDanmakuIds = [];

    /// <summary>弹幕被指到时的颜色（抖音红）。</summary>
    private static readonly Windows.UI.Color DanmakuAccent = Windows.UI.Color.FromArgb(0xFF, 0xFE, 0x2C, 0x55);

    /// <summary>弹幕开关的勾是我们自己拨的（装载/另一页改的）：那一路别写回设置、也别弹提示。</summary>
    private bool _danmakuSyncing;

    /// <summary>
    /// 四项弹幕设置的装载标志：初值就是 true——XAML 里那四个滑块建树时各自会先响一次 ValueChanged，
    /// 那时候要是往设置里写，就把刚读进来的真值冲回默认了（音量那一轮踩过同一个坑）。
    /// 收尾的 LoadDanmakuSettings 才把它放下。
    /// </summary>
    private bool _danmakuSettingsLoading = true;

    /// <summary>这条视频第一次上屏记一笔（层尺寸、字宽），弹幕不显示时先从日志看这一行。</summary>
    private bool _danmakuPushed;

    /// <summary>这条视频的弹幕，按时间排好。接口一页只给 32 秒窗口，跟着播放往后续（见 PumpDanmaku）。</summary>
    private readonly List<NativeDanmaku> _danmakuItems = [];

    /// <summary>游标：下一条该吐的是哪一条。只往前走；往回拖就重新摆（见 SyncDanmakuCursor）。</summary>
    private int _danmakuCursorIndex;

    /// <summary>已经挂上号的 aweme id：换条就换它，取数回来对不上就丢掉（别把上一条的弹幕吐到这条上）。</summary>
    private string _danmakuFor = string.Empty;

    /// <summary>下一页弹幕从哪个毫秒开始；0 = 到头了。</summary>
    private long _danmakuNextStart;

    /// <summary>正在取一页？一次只放一发，别叠请求。</summary>
    private bool _danmakuLoading;

    /// <summary>同一条道上前后两条之间留的空当（像素），免得字挨着字。</summary>
    private const double DanmakuGap = 24;

    /// <summary>鼠标命中的宽容度（像素）：字很细，不放宽根本点不着。</summary>
    private const double DanmakuHitSlop = 5;

    /// <summary>一条道上的记账：最后放上去的那一条（滞后是活的，所以存 run 而不是抄下来的数）。</summary>
    private sealed class DanmakuLane
    {
        public DanmakuRun? Last { get; set; }
    }

    /// <summary>三条道的占用情况（显示区域设成几行就只用前几条）。</summary>
    private readonly DanmakuLane[] _danmakuLanes = [new(), new(), new()];

    /// <summary>指针下正指着的那条（指着就按住不动），以及它被冻住时的左沿。</summary>
    private DanmakuRun? _hoverRun;
    private double _hoverX;

    /// <summary>弹幕动作面板开着没（开着的时候点住的那条一直停着，指针划过也不换）。</summary>
    private bool _danmakuFlyoutOpen;

    /// <summary>一句话提示的计时器（加入稍后再看的结果、小窗切换都走它）。</summary>
    private readonly DispatcherQueueTimer _toastTimer;

    /// <summary>音量条的自动收表（鼠标移开后 350ms）。</summary>
    private readonly DispatcherQueueTimer _volumeHoverTimer;

    /// <summary>点静音之前是多少（只活这一次运行；临时状态不落盘）。</summary>
    private int _volumeBeforeMute = 100;

    // ===== 小窗模式 =====
    /// <summary>这条舞台开着的小窗（我们自己开的那一个）。</summary>
    private MiniPlayerWindow? _miniWindow;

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

        // 弹幕的运动不在这儿起表：每条弹幕上屏时自己带一条合成器动画（见 PushDanmaku），
        // 暂停/拖拽/倍速靠 SyncDanmakuMotion 与 SeekDanmaku 对回去。

        // 一句话提示：2.5 秒后自己收
        _toastTimer = _ui.CreateTimer();
        _toastTimer.Interval = TimeSpan.FromMilliseconds(2500);
        _toastTimer.IsRepeating = false;
        _toastTimer.Tick += (_, _) => StageToast.Visibility = Visibility.Collapsed;

        // 音量条：鼠标离开图标/条之后 350ms 才收——这段空档够你从图标挪到条上
        _volumeHoverTimer = _ui.CreateTimer();
        _volumeHoverTimer.Interval = TimeSpan.FromMilliseconds(350);
        _volumeHoverTimer.IsRepeating = false;
        _volumeHoverTimer.Tick += (_, _) => VolumeFlyout.Hide();

        // 沉浸态是跨控件共享的：外壳去收顶栏/藏侧边栏，舞台这颗按钮换个意思（图标点亮）。
        // 静态事件必须成对退订，否则拆掉的页面会被事件表留住
        Chrome.ImmersiveChanged += OnImmersiveChanged;

        // 一条视频一个页面：页面被换掉就该把播放源松掉，不留给 GC 拖
        Unloaded += (_, _) => Teardown();

        // Slider 模板里的 Thumb 会把指针事件标记为已处理，XAML 上挂的 Pointer* 收不到——拖完松手不 seek 就栽在这
        ProgressSlider.AddHandler(PointerPressedEvent, new PointerEventHandler(OnProgressPressed), true);
        ProgressSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnProgressReleased), true);
        ProgressSlider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnProgressCaptureLost), true);
        ProgressSlider.ThumbToolTipValueConverter = new SecondsToolTipConverter();

        // 用 Root.PointerMoved 判断鼠标 Y 坐标：在底部区域内→面板滑上来，离开→滑下去
        Root.AddHandler(PointerMovedEvent, new PointerEventHandler(OnRootPointerMoved), true);

        // 弹幕交互：层的留白不吃鼠标（Canvas 没有 Background），所以"指针下是哪条"得在 Root 这一层自己算
        Root.AddHandler(PointerMovedEvent, new PointerEventHandler(OnDanmakuPointerMoved), true);
        Root.AddHandler(PointerExitedEvent, new PointerEventHandler(OnDanmakuPointerExited), true);
        Root.AddHandler(TappedEvent, new TappedEventHandler(OnDanmakuTapped), true);

        // 初始隐藏面板：把面板推到屏底以下（+16 是底部 margin）
        PanelTransform.Y = (ControlPanel.ActualHeight > 0 ? ControlPanel.ActualHeight : 60) + 16;
        ControlPanel.Opacity = 0;

        // 收尾对齐一次连播开关：依赖属性可能比开关先到位（见 SyncAutoPlayToggle）
        SyncAutoPlayToggle();

        // 弹幕开关同理（依赖属性先到位那一下层还没建出来，这里补一次）
        ApplyDanmakuOn(_danmakuOn);
        SyncDanmakuToggle();

        // 弹幕那四项设置从共享设置摆到位（滑块初值先自己响过一轮，这里覆盖成记住的值）
        LoadDanmakuSettings();

        // 音量滑块：事件在树建好之后才接（XAML 里那条会在载入时先响一次）。
        // 判定"是不是用户在动"交给 OnVolumeSliderChanged 里的"小窗开着没"，这条路更实。
        VolumeSlider.ValueChanged += OnVolumeSliderChanged;

        // 音量条一律不抢焦点：悬停打开、点按钮（Button 自带 Flyout 那一路）都会用它
        VolumeFlyout.ShowMode = FlyoutShowMode.Transient;

        AutoPlayToggle.Toggled += OnAutoPlayToggled;
        ApplyVolume();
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
            else
            {
                // 上台这条可能是提前建好的（那期间用户改过设置）：四项弹幕设置按当下的共享设置再对齐一次。
                // 值没变就写不进去（ObservableProperty 相等不触发），所以不会凭空多落一次盘。
                LoadDanmakuSettings();

                if (_player.Source is not null)
                {
                    _player.Play();
                }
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
        _toastTimer.Stop();
        _volumeHoverTimer.Stop();
        ClearDanmaku();

        // 静态事件成对退订：不退订的话拆掉的页面会被事件表留住（每换一次台留一份）
        Chrome.ImmersiveChanged -= OnImmersiveChanged;

        // 小窗还开着：这条视频整套交给它继续放（播放器挂在它那儿，源物件也交过去）。
        // 这里只拆页面自己的计时器与订阅，**绝不能碰播放器**——一 Pause 或 Source=null 就把小窗里的画面掐了。
        // 用户点名的要求：切程序内页面时当前视频要能接着播。
        if (_miniWindow is not null)
        {
            _miniWindow.AdoptPlayback(_media, _tempPath);
            _media = null;
            _tempPath = null;
            _stream = null;
            return;
        }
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

    /// <summary>这条视频的 id（aweme_id）：加入稍后再看按它走。</summary>
    public string? ItemId
    {
        get => (string?)GetValue(ItemIdProperty);
        set => SetValue(ItemIdProperty, value);
    }

    /// <summary>自动连播（持久化设置）。开关的勾与这个值永远一致，两条页面也不会各说各话。</summary>
    public bool AutoPlay
    {
        get => (bool)GetValue(AutoPlayProperty);
        set => SetValue(AutoPlayProperty, value);
    }

    /// <summary>弹幕开关（持久化设置）。同上：它是真值，控件的 <c>_danmakuOn</c> 只是镜像。</summary>
    public bool DanmakuOn
    {
        get => (bool)GetValue(DanmakuOnProperty);
        set => SetValue(DanmakuOnProperty, value);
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

        // 别的舞台开着小窗在放它那条：这边要开始播了，先把那个小窗收掉——
        // 两条声音一起响不是谁想要的。本页自己开的小窗（同一个播放器）不动，它会跟着换台一起变
        if (MiniPlayerWindow.Current is { } mini && !ReferenceEquals(mini.Player, _player))
        {
            mini.Close();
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
        SyncDanmakuMotion();   // 暂停把在飞的弹幕按住、恢复再放开——弹幕跟视频时间走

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

        PumpDanmaku(seconds);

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

        // 跳转后把在飞的弹幕按新位置摆好（位置 = 视频时间 − 这条的时间）
        SeekDanmaku(ProgressSlider.Value);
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

    /// <summary>
    /// 弹幕开关：开=层亮着，来的字照飞；关=整层收掉并把在飞的一起清空
    /// （不清的话再开时那些字会从半路接着飞，看着像没关过）。
    /// 给一句话提示是因为层里可能暂时没字——开关有没有生效得让人看得见。
    /// 真人点的那一路顺手写进共享设置（跨启动记住），跟我们自己拨勾的那一路分开。
    /// </summary>
    private void OnDanmakuToggle(object sender, RoutedEventArgs e)
    {
        bool on = DanmakuToggle.IsChecked == true;
        ApplyDanmakuOn(on);

        if (_danmakuSyncing)
        {
            return;   // 是我们自己拨的勾（装载或另一页改的）：别写回设置、也别弹提示
        }

        AppSettings().DanmakuOn = on;
        Toast(on ? "弹幕已开" : "弹幕已关");
    }

    /// <summary>表情格子里一行摆几个。</summary>
    private const int EmojiPerRow = 8;

    /// <summary>插进正文的表情图边长（DIP）与它高出基线多少（见 InsertImage 的 ascent）。</summary>
    private const int EmojiSize = 18;
    private const int EmojiAscent = 14;

    /// <summary>
    /// 表情"标签字符"的基码位：图片后面紧跟一个 1px 全透明的私用区字符，值 = 0xE000 + 表情序号。
    /// 图片本身不记来源（RichEditBox 也没给"读回图片"的口子），取发送文本时靠这个标签把码还回来。
    /// </summary>
    private const char EmojiTagBase = '\uE000';

    /// <summary>表情格子建过没（一次运行建一次：214 个 Image 不必每次开面板重来）。</summary>
    private bool _emojiBuilt;

    /// <summary>发送弹幕在飞（手快点两下别发两条）。</summary>
    private bool _danmakuSending;

    /// <summary>官方表情，一次运行一份：面板按这个顺序摆，标签字符里的序号也是它的下标。</summary>
    private List<NativeEmoji> _emojiList = [];

    /// <summary>取表情表那一发（在飞的共用同一个任务，别各点各的）。</summary>
    private Task<List<NativeEmoji>>? _emojiTask;

    /// <summary>
    /// 表情面板打开：第一次去要官方表情表（371 条里 hide=0 的 214 条），摆成每行 8 个的格子。
    /// 图直接 BitmapImage 取（实测那些签名链不用带任何头，200 + webp，CDN 缓存一年）。
    /// </summary>
    private async void OnEmojiFlyoutOpened(object? sender, object e)
    {
        if (_emojiBuilt)
        {
            return;
        }

        List<NativeEmoji> list = await EnsureEmojiAsync();
        if (_tornDown || list.Count == 0)
        {
            MfLog.Write("app: 表情面板开不起来（表情表是空的）");
            return;   // 没拿到：下次开面板再试（_emojiBuilt 仍是 false）
        }

        _emojiBuilt = true;
        EmojiHost.Children.Add(BuildEmojiRows(list));
        MfLog.Write($"app: 表情面板 {list.Count} 个");
    }

    /// <summary>表情表：一次运行取一次（在飞的共用同一个任务）。</summary>
    private Task<List<NativeEmoji>> EnsureEmojiAsync() => _emojiTask ??= LoadEmojiAsync();

    private async Task<List<NativeEmoji>> LoadEmojiAsync()
    {
        try
        {
            IReadOnlyList<NativeEmoji> list = await FeedService.Feed.EmojiListAsync(CancellationToken.None);
            if (!_tornDown)
            {
                _emojiList = [.. list];
            }

            return _emojiList;
        }
        catch (Exception ex)
        {
            _emojiTask = null;   // 放开：下次再试
            MfLog.Write("app: 表情表取不到：" + ex.GetType().Name + " · " + ex.Message);
            return _emojiList;
        }
    }

    /// <summary>把表情摆成每行 8 个的格子：每个是一枚无边框小按钮，点一下把表情插进输入框。</summary>
    private Panel BuildEmojiRows(List<NativeEmoji> list)
    {
        var rows = new StackPanel { Spacing = 2 };
        StackPanel? row = null;
        for (int i = 0; i < list.Count; i++)
        {
            if (i % EmojiPerRow == 0)
            {
                row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
                rows.Children.Add(row);
            }

            NativeEmoji emoji = list[i];
            var button = new Button
            {
                Width = 34,
                Height = 34,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = new Image
                {
                    Width = 24,
                    Height = 24,
                    Source = new BitmapImage(new Uri(emoji.ImageUrl)),
                },
            };
            ToolTipService.SetToolTip(button, emoji.Code);
            button.Click += (_, _) => _ = InsertEmojiAsync(emoji);
            row!.Children.Add(button);
        }

        return rows;
    }

    /// <summary>
    /// 往输入框里插一个官方表情（**真图片**，不是码）：图用 RichEditBox 的 InsertImage 插到光标处，
    /// 紧跟一个 1px 透明的标签字符带走"这是第几个表情"。图得先转成 PNG——抖音图床只给 webp，
    /// 而 InsertImage 只认 PNG/JPEG（见 EmojiImage）。
    /// </summary>
    private async Task InsertEmojiAsync(NativeEmoji emoji)
    {
        int index = _emojiList.IndexOf(emoji);
        if (index < 0 || index > char.MaxValue - EmojiTagBase)
        {
            return;
        }

        byte[]? png = await EmojiImage.LoadPngAsync(emoji.ImageUrl);
        if (_tornDown)
        {
            return;
        }

        if (png is null)
        {
            Toast("这个表情的图取不到");
            return;
        }

        try
        {
            ITextSelection selection = DanmakuInput.Document.Selection;
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(png.AsBuffer());
            stream.Seek(0);
            selection.InsertImage(EmojiSize, EmojiSize, EmojiAscent, VerticalCharacterAlignment.Baseline, emoji.Code, stream);

            // 标签字符：1px、全透明，用户看不见；取发送文本时它把码还回来
            selection.SetText(TextSetOptions.None, ((char)(EmojiTagBase + index)).ToString());
            selection.CharacterFormat.Size = 1;
            selection.CharacterFormat.ForegroundColor = Microsoft.UI.Colors.Transparent;
            selection.Collapse(false);
            DanmakuInput.Focus(FocusState.Programmatic);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 插表情失败：" + ex.GetType().Name + " · " + ex.Message);
            Toast("这个表情插不进去");
        }
    }

    /// <summary>
    /// 取输入框的正文（发送要用）：标签字符换回表情码，图片占位符与段落符丢掉。
    /// 别的路径都别去读 <c>DanmakuInput</c> 的"文本"——它那些图一个字符都不占（只有一个对象符 + 一个标签）。
    /// </summary>
    private string DanmakuText()
    {
        DanmakuInput.Document.GetText(TextGetOptions.None, out string raw);
        var text = new StringBuilder();
        foreach (char c in raw)
        {
            int index = c - EmojiTagBase;
            if (index >= 0 && index < _emojiList.Count)
            {
                text.Append(_emojiList[index].Code);
                continue;
            }

            if (c is '\r' or '\n' or '\uFFFC')
            {
                continue;   // 段落符 / 图片占位符：跳过（码由标签带上）
            }

            text.Append(c);
        }

        return text.ToString();
    }

    /// <summary>
    /// 发送弹幕：正文走 <see cref="DanmakuText"/>（表情图换回码），位置取当前播放时间（毫秒，接口按这个定位），
    /// 接口 <c>danmaku/post_v2/</c>（见 <see cref="NativeFeed.DanmakuPostAsync"/>）。
    /// 成了就清空输入框，并把自己这条推上屏（自己的弹幕服务端要等下次翻页窗口才带回来，先自己贴一条）；
    /// 没成弹服务端原话——**输入框里的字留着**，别让人白打一遍。
    /// </summary>
    private async void OnDanmakuSend(object sender, RoutedEventArgs e)
    {
        string text = DanmakuText().Trim();
        if (text.Length == 0)
        {
            return;
        }

        if (NoAccount)
        {
            Toast("登录之后才能发弹幕");
            return;
        }

        if (_danmakuSending)
        {
            return;   // 手快点两下别发两条
        }

        double position = _player.PlaybackSession.Position.TotalSeconds;
        _danmakuSending = true;
        try
        {
            (bool ok, string id, string note) = await FeedService.Feed.DanmakuPostAsync(
                ItemId ?? string.Empty, text, (long)(position * 1000), CancellationToken.None);
            if (_tornDown)
            {
                return;
            }

            if (!ok)
            {
                MfLog.Write("app: 发弹幕没成 " + note);
                Toast(note);
                return;
            }

            DanmakuInput.Document.SetText(TextSetOptions.None, string.Empty);
            PushDanmaku(new NativeDanmaku(position, text, string.Empty, id, 0, false));
            MfLog.Write($"app: 弹幕发出去了 id={id}");
            Toast("弹幕发出去了");
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 发弹幕报错 " + ex.GetType().Name + " · " + ex.Message);
            Toast("发弹幕报错：" + ex.Message);
        }
        finally
        {
            _danmakuSending = false;
        }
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
        _danmakuOpacity = e.NewValue / 100.0;
        ApplyDanmakuSettings();
        PersistDanmakuSettings();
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

        _danmakuRows = (int)e.NewValue;
        ApplyDanmakuSettings();
        PersistDanmakuSettings();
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

        _danmakuFont = (int)e.NewValue;
        ApplyDanmakuSettings();
        PersistDanmakuSettings();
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

        _danmakuSpeed = (int)e.NewValue;
        PersistDanmakuSettings();
    }

    /// <summary>
    /// 把四项设置从共享设置摆到滑块上（装载时走一次）。摆的过程会触发各自的 ValueChanged，
    /// 那条路会把字段、标签、层都对齐好——所以这里不用再手动 ApplyDanmakuSettings。
    /// </summary>
    private void LoadDanmakuSettings()
    {
        ViewModels.AppSettingsViewModel s = AppSettings();
        try
        {
            DanmakuOpacitySlider.Value = Math.Clamp(s.DanmakuOpacity, 0, 100);
            DanmakuAreaSlider.Value = Math.Clamp(s.DanmakuRows, 0, 2);
            DanmakuFontSlider.Value = Math.Clamp(s.DanmakuFont, 0, 2);
            DanmakuSpeedSlider.Value = Math.Clamp(s.DanmakuSpeed, 0, 2);
        }
        finally
        {
            _danmakuSettingsLoading = false;
        }
    }

    /// <summary>
    /// 四项设置写回共享设置（防抖落盘由 SettingsViewModel 兜）。
    /// 装载那一趟不写：那一路的值本来就是从设置读进来的，写回去等于拿 XAML 初值冲掉人家记住的
    /// （音量那一轮就是这么冲的——见 OnVolumeSliderChanged 上的注释）。
    /// </summary>
    private void PersistDanmakuSettings()
    {
        if (_danmakuSettingsLoading)
        {
            return;
        }

        ViewModels.AppSettingsViewModel s = AppSettings();
        s.DanmakuOpacity = (int)Math.Round(_danmakuOpacity * 100);
        s.DanmakuRows = _danmakuRows;
        s.DanmakuFont = _danmakuFont;
        s.DanmakuSpeed = _danmakuSpeed;
    }

    /// <summary>
    /// 弹幕列表：把取到的摊开看（时间 + 文字）。设置那个浮出层先收起来再开这个（两个 flyout 会互踩），
    /// 并且挪到下一拍再 Show——Hide 与 Show 挤在同一拍里，新的那个会被 light-dismiss 连带收掉。
    /// </summary>
    private void OnDanmakuList(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel { Spacing = 6, Width = 340 };
        if (_danmakuItems.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = _danmakuFor.Length == 0 ? "这条还没取弹幕" : "这条还没弹幕（或者还在取的路上）",
                TextWrapping = TextWrapping.Wrap,
            });
        }
        else
        {
            foreach (NativeDanmaku item in _danmakuItems)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = FormatTime(item.Seconds) + "   " + item.Text,
                    TextWrapping = TextWrapping.Wrap,
                });
            }
        }

        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.Top,
            Content = new ScrollViewer
            {
                Content = panel,
                MaxHeight = 320,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            },
        };

        DanmakuSettingsFlyout.Hide();
        _ui.TryEnqueue(() => flyout.ShowAt(DanmakuToggle));
    }

    // ===== 弹幕层 =====

    /// <summary>弹幕进层的门：PumpDanmaku 按播放进度往这儿送（手工插一条也走它：uid/id/赞数都空）。</summary>
    public void PushDanmaku(string text) =>
        PushDanmaku(new NativeDanmaku(_player.PlaybackSession.Position.TotalSeconds, text, string.Empty, string.Empty, 0, false));

    /// <summary>
    /// 一条弹幕上屏：文字放进层里，运动交给**合成器动画**——一个 Storyboard 改它自己的
    /// TranslateTransform.X，跑在合成线程上，UI 线程再忙也不掉帧（原来 33ms 手搓位移那套又抖又跟不住视频）。
    /// 起点在右边界外、终点完全滑出左边界，时长 = 距离 ÷ 速度；SpeedRatio 跟着倍速。
    /// 位置由视频时间决定 ⇒ 暂停、拖拽、倍速三种情况都能精确对回去（见 SeekDanmaku / SyncDanmakuMotion）。
    /// </summary>
    private void PushDanmaku(NativeDanmaku item)
    {
        string text = item.Text;
        if (_tornDown || !_danmakuOn || _standby || text.Length == 0 || DanmakuLayer.ActualWidth <= 1)
        {
            return;
        }

        double speed = DanmakuSpeed();
        double position = _player.PlaybackSession.Position.TotalSeconds;

        // 入场位置**按视频时间算**：这条"现在就该在"哪儿，就从哪儿起步。
        // 老写法一律从右边界外开始，可推送是 250ms 一拍——晚一拍就落后视频钟约 35px，
        // 一按住把它掰回"视频时间该在的位置"就是用户看到的那下抽动。
        // 这样动画位置 == 命中用的位置 == 按住钉住的位置，一个数，怎么摆都不跳。
        double from = DanmakuLayer.ActualWidth - ((position - item.Seconds) * speed);
        if (from + 1 >= DanmakuLayer.ActualWidth)
        {
            from = DanmakuLayer.ActualWidth;   // 还没到点（余量很小）：从右边界外进
        }

        var view = new TextBlock
        {
            Text = text,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            FontSize = DanmakuFontSize(),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Opacity = _danmakuOpacity,
        };

        // 宽度先自己量：动画终点（完全滑出左边）与"挑哪条道"都要用它，等布局回填太晚
        view.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        double width = view.DesiredSize.Width;
        if (from + width <= 0)
        {
            return;   // 已经整条滑出去了（推送积压时会有）：不补放，跳过去
        }

        // 挑一条不会跟前一条叠上的道；三条道都挤着就先不显示这条（比叠成一团强）
        int lane = PickDanmakuLane(item.Seconds, width, speed);
        if (lane < 0)
        {
            return;
        }

        var slide = new TranslateTransform { X = from };
        view.RenderTransform = slide;
        Canvas.SetLeft(view, 0);
        Canvas.SetTop(view, DanmakuLaneTop(lane));

        var move = new DoubleAnimation
        {
            From = from,
            To = -width,
            Duration = TimeSpan.FromSeconds((from + width) / speed),
        };
        Storyboard.SetTarget(move, slide);
        Storyboard.SetTargetProperty(move, "X");

        var story = new Storyboard { SpeedRatio = DanmakuRate() };
        story.Children.Add(move);

        // 交互不挂在字上：层的留白不吃鼠标，命中统一在 Root 那层按"指针位置 + 视频时间"算
        // （见 DanmakuAt）——这样重叠时也只认真正被指着的那条。
        var run = new DanmakuRun(view, slide, story, move, item, lane, width, speed);
        story.Completed += (_, _) => RetireDanmaku(run);

        DanmakuLayer.Children.Add(view);
        _danmakuRuns.Add(run);
        _danmakuLanes[lane].Last = run;
        story.Begin();

        if (!_danmakuPushed)
        {
            _danmakuPushed = true;
            MfLog.Write($"app: 弹幕首次上屏 · 层 {DanmakuLayer.ActualWidth:F0}x{DanmakuLayer.ActualHeight:F0} · 字宽 {width:F0} · 速率 {DanmakuRate():0.##}");
        }
    }

    /// <summary>一条飞完了：从层里摘掉（合成器跑完自己回调，不用计时器轮询）。</summary>
    private void RetireDanmaku(DanmakuRun run)
    {
        if (ReferenceEquals(run, _hoverRun))
        {
            _hoverRun = null;
            _hoverX = 0;
        }

        _danmakuRuns.Remove(run);
        DanmakuLayer.Children.Remove(run.View);
    }

    /// <summary>清空弹幕层：在飞的动画一个个停掉（关开关和拆台都走它），道上的记账也归零。</summary>
    private void ClearDanmaku()
    {
        ClearDanmakuHover();

        foreach (DanmakuRun run in _danmakuRuns)
        {
            run.Story.Stop();
        }

        _danmakuRuns.Clear();
        DanmakuLayer.Children.Clear();

        foreach (DanmakuLane lane in _danmakuLanes)
        {
            lane.Last = null;
        }
    }

    /// <summary>当前播放速率（弹幕跟视频时间走：1.5 倍速时字也快 1.5 倍）。</summary>
    private double DanmakuRate()
    {
        double rate = _player.PlaybackSession.PlaybackRate;
        return double.IsFinite(rate) && rate > 0.1 ? rate : 1.0;
    }

    /// <summary>
    /// 播放状态对上：暂停就把在飞的动画全体按住，恢复播放再放开。
    /// 原来那套是靠墙上时钟自己飞，视频停了字还在走——这就是"不跟视频时间走"。
    /// </summary>
    private void SyncDanmakuMotion()
    {
        if (_tornDown)
        {
            return;
        }

        bool playing = _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
        foreach (DanmakuRun run in _danmakuRuns.ToArray())   // 放开可能顺手摘掉出屏的那条：照快照走
        {
            if (ReferenceEquals(run, _hoverRun))
            {
                continue;   // 指针正压着它：保持钉住，别把字从指针底下放跑
            }

            if (playing)
            {
                UnfreezeDanmaku(run);
            }
            else
            {
                FreezeDanmaku(run);
            }
        }
    }

    /// <summary>
    /// 跳转 / 改倍速之后，把每条动画拨回它该在的位置：位置 = 视频时间 − 这条的时间。
    /// 这是"跟着视频时间走"的正解——拖到哪儿、什么速率，都是算出来的，不靠积分慢慢推。
    /// 顺带把游标也摆到当前位置（往回拖不补中间那段）。
    /// </summary>
    private void SeekDanmaku(double positionSeconds)
    {
        if (_tornDown)
        {
            return;
        }

        ClearDanmakuHover();   // 位置全变了，指着的那条冻住的坐标也就作废了

        foreach (DanmakuRun run in _danmakuRuns.ToArray())   // 对表可能顺手摘掉该出屏的：照快照走
        {
            RetargetDanmaku(run, positionSeconds);
        }

        SyncDanmakuCursor(positionSeconds);
    }

    /// <summary>
    /// 挑一条不会跟人叠上的道。同一条道上，新字的头必须落在前一条的尾后面（字挨字，留 DanmakuGap 的空当）；
    /// 速度比前一条快时，还要保证在前一条飞出屏之前追不上它。三条道都挤着就返回 -1（那条先不显示，
    /// 比叠成一团强）。全部按**视频时间**算：弹幕本来就跑在视频时钟上，两边同一套坐标。
    /// </summary>
    private int PickDanmakuLane(double seconds, double width, double speed)
    {
        double layerWidth = DanmakuLayer.ActualWidth;
        int rows = DanmakuRows();
        int hoverLane = _hoverRun?.Lane ?? -1;
        for (int lane = 0; lane < rows; lane++)
        {
            if (lane == hoverLane)
            {
                continue;   // 那条道上有一条被鼠标按着不动：别往它身上送新的
            }

            DanmakuRun? last = _danmakuLanes[lane].Last;
            if (last is null)
            {
                return lane;   // 这条道还空着
            }

            // 前一条被按住过就会落后一段（滞后），它的尾巴也在更右边——把这一段一并算进空当
            if (speed <= last.Speed)
            {
                // 不快于前一条：只要头挨着尾后面放，之后就永远不会追上
                if (seconds >= last.Item.Seconds + ((last.Width + DanmakuGap + last.LagPx) / last.Speed))
                {
                    return lane;
                }
            }
            else
            {
                // 快字：算到前一条完全飞出屏那一刻，它还没追进 DanmakuGap 里才安全
                // （追尾只可能发生在前一条还在屏上的时候，所以判据是"到那一刻还差多少时间"）
                double exit = last.Item.Seconds + ((layerWidth + last.Width + last.LagPx) / last.Speed);
                if (exit - seconds <= (layerWidth - DanmakuGap) / speed)
                {
                    return lane;
                }
            }
        }

        return -1;
    }

    /// <summary>
    /// 指针底下是哪条弹幕：层的留白不吃鼠标，所以命中自己算——位置 = 视频时间 − 这条的时间
    /// （动画本身回答不了"现在在哪儿"：动的是 RenderTransform，读回来的是基准值）。
    /// 从最后放的那条往前找（后放的压在上层），横向纵向都给 DanmakuHitSlop 的宽容。
    /// </summary>
    private DanmakuRun? DanmakuAt(Point p, out double left)
    {
        left = 0;
        if (_tornDown || !_danmakuOn || _danmakuRuns.Count == 0 || DanmakuLayer.ActualWidth <= 1)
        {
            return null;
        }

        double layerWidth = DanmakuLayer.ActualWidth;
        double laneHeight = DanmakuFontSize() + 10;

        for (int i = _danmakuRuns.Count - 1; i >= 0; i--)
        {
            DanmakuRun run = _danmakuRuns[i];

            // 正被指着的那条停着：用它冻住的位置；别的一律按"视频时间 − 这条的时间 + 滞后"算
            // （每条用自己的入场速度 run.Speed，跟它那条动画是同一个数）
            double x = DanmakuX(run);
            if (x > layerWidth + 1 || x + run.Width < -1)
            {
                continue;
            }

            double top = DanmakuLaneTop(run.Lane);
            if (p.X >= x - DanmakuHitSlop && p.X <= x + run.Width + DanmakuHitSlop
                && p.Y >= top - DanmakuHitSlop && p.Y <= top + laneHeight + DanmakuHitSlop)
            {
                left = x;
                return run;
            }
        }

        return null;
    }

    /// <summary>鼠标一动就重新认一次指针下是哪条：指着的那条按住并点亮，别的一律放开。</summary>
    private void OnDanmakuPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_danmakuFlyoutOpen)
        {
            return;   // 动作面板开着：点住的那条一直停着，别被鼠标划过就抢走
        }

        DanmakuRun? hit = DanmakuAt(e.GetCurrentPoint(DanmakuLayer).Position, out double left);
        if (ReferenceEquals(hit, _hoverRun))
        {
            return;
        }

        ClearDanmakuHover();
        if (hit is not null)
        {
            _hoverRun = hit;
            _hoverX = left;
            SetDanmakuHover(hit, true);
        }
    }

    /// <summary>鼠标离开舞台：把指着的那条放开——但动作面板开着的时候不许放（那条要一直停着）。</summary>
    private void OnDanmakuPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_danmakuFlyoutOpen)
        {
            return;   // 面板弹出/收回都会带一次"指针离开"，那条正被点着呢
        }

        ClearDanmakuHover();
    }

    /// <summary>点在弹幕上：这条**停住**、开它的动作面板，并且把这一下吃掉（别让视频那边再处理一次）。</summary>
    private void OnDanmakuTapped(object sender, TappedRoutedEventArgs e)
    {
        DanmakuRun? hit = DanmakuAt(e.GetPosition(DanmakuLayer), out double left);
        if (hit is null)
        {
            return;
        }

        e.Handled = true;

        // 悬停时它就已经钉住了：指针还压在同一条上就什么都别动。
        // 一放一按（Unfreeze → Retarget）会让它瞬间跳到"视频时间该在的位置"——悬停那几秒
        // 位置一直在背后算着，所以看起来就是"单击后它瞬移过去、flyout 也在新位置打开"。
        if (ReferenceEquals(_hoverRun, hit))
        {
            ShowDanmakuActions(hit);
            return;
        }

        // 指针没在上面（没动过鼠标就点、或换了一条）：显式钉一次。位置按视频时间算，
        // 跟它那条动画同一个数，所以这一下是原地钉住，不动。
        ClearDanmakuHover();
        _hoverRun = hit;
        _hoverX = left;
        SetDanmakuHover(hit, true);
        MfLog.Write($"app: 弹幕按住 x={left:F0}（层宽 {DanmakuLayer.ActualWidth:F0}，字宽 {hit.Width:F0}）");
        ShowDanmakuActions(hit);
    }

    /// <summary>点亮/放开一条：颜色与字重在这儿，"动/停"交给 FreezeDanmaku。</summary>
    private void SetDanmakuHover(DanmakuRun run, bool hot)
    {
        run.View.Foreground = new SolidColorBrush(hot ? DanmakuAccent : Microsoft.UI.Colors.White);
        run.View.FontWeight = hot ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.SemiBold;

        if (hot)
        {
            FreezeDanmaku(run);
        }
        else if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
        {
            UnfreezeDanmaku(run);
        }
    }

    /// <summary>
    /// 把这条钉住：动画 Stop 掉、再把它的基准 X 设成"此刻该在的位置"，字就停在那儿不动了。
    /// **不用 <c>Storyboard.Pause()</c>**：那是时钟层的东西，对合成器动画不保证看得见停住；Stop + 基准值是硬的。
    /// 位置取自 <see cref="DanmakuX"/>（含滞后），所以这一下是**原地**钉住。
    /// </summary>
    private void FreezeDanmaku(DanmakuRun run)
    {
        if (run.Frozen)
        {
            return;
        }

        double x = DanmakuX(run);
        run.Story.Stop();
        run.Slide.X = x;
        run.Frozen = true;
        run.FrozenAtSeconds = _player.PlaybackSession.Position.TotalSeconds;
        if (ReferenceEquals(run, _hoverRun))
        {
            _hoverX = x;
        }
    }

    /// <summary>
    /// 放开：**从原地接着飞**（不往回弹）。按住这段时间视频时钟照走，欠下的位移记进滞后
    /// （<c>LagPx</c>）——这样它既没有瞬移，命中和钉住用的位置也仍然是一个数。
    /// 视频停着就继续钉着（媒体时钟没走，所以暂停本身不产生滞后）。
    /// </summary>
    private void UnfreezeDanmaku(DanmakuRun run)
    {
        if (!run.Frozen)
        {
            return;
        }

        double held = _player.PlaybackSession.Position.TotalSeconds - run.FrozenAtSeconds;
        if (held > 0)
        {
            run.LagPx += held * run.Speed;
        }

        run.Frozen = false;
        if (_player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
        {
            FreezeDanmaku(run);   // 视频没播，弹幕也不该走
            return;
        }

        ResumeFromCurrent(run);
    }

    /// <summary>
    /// 从字现在的位置接着飞：把动画的 From 改成当前位置再 Begin（不 Seek——Seek 会把它拉回
    /// "视频时间该在的位置"，那就是用户看到的那下瞬移）。
    /// </summary>
    private void ResumeFromCurrent(DanmakuRun run)
    {
        double x = run.Slide.X;
        if (x + run.Width <= 0)
        {
            RetireDanmaku(run);   // 按住期间已经整条出屏了
            return;
        }

        run.Move.From = x;
        run.Move.Duration = TimeSpan.FromSeconds((x + run.Width) / run.Speed);
        run.Story.SpeedRatio = DanmakuRate();
        run.Story.Begin();
    }

    /// <summary>
    /// 对回视频时间：滞后清零，从"视频时间该在的位置"重新起表。拖进度条、切倍速走它——
    /// 这两种情况本来就该让它回到视频钟上，所以这里的位移是**要**的。
    /// </summary>
    private void RetargetDanmaku(DanmakuRun run, double positionSeconds)
    {
        run.LagPx = 0;
        run.Frozen = false;

        double x = DanmakuLayer.ActualWidth - ((positionSeconds - run.Item.Seconds) * run.Speed);
        if (x + run.Width <= 0)
        {
            RetireDanmaku(run);   // 这一跳之后它早该出屏了
            return;
        }

        run.Move.From = x;
        run.Move.Duration = TimeSpan.FromSeconds((x + run.Width) / run.Speed);
        run.Story.SpeedRatio = DanmakuRate();
        run.Story.Begin();

        if (_player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
        {
            // 视频停着：起表就叫停，钉在这个位置（媒体时钟不走，滞后仍然是 0）
            run.Story.Stop();
            run.Slide.X = x;
            run.Frozen = true;
            run.FrozenAtSeconds = positionSeconds;
        }
    }

    /// <summary>
    /// 这条此刻该在的左沿：<c>视频时间 − 这条的时间 + 滞后</c>。
    /// 命中测试、钉住、接着飞全用这一个算法——三处是同一个数，就不会有"按住时跳一下"这种事。
    /// </summary>
    private double DanmakuX(DanmakuRun run) =>
        ReferenceEquals(run, _hoverRun) && run.Frozen
            ? _hoverX
            : DanmakuLayer.ActualWidth
                - ((_player.PlaybackSession.Position.TotalSeconds - run.Item.Seconds) * run.Speed)
                + run.LagPx;

    /// <summary>放开当前指着的那条（换条、指针移开、拆台都走它）。</summary>
    private void ClearDanmakuHover()
    {
        if (_hoverRun is null)
        {
            return;
        }

        DanmakuRun run = _hoverRun;
        _hoverRun = null;
        _hoverX = 0;
        SetDanmakuHover(run, false);
    }

    /// <summary>
    /// "这边到底有没有账号"：罐里没 sessionid，或者**真问过服务端**说没登（<see cref="NativeFeed.LoginVerified"/> 为 false）——
    /// 两者都算没账号。凡是要号的动作（发弹幕 / 点赞 / 举报 / 稍后再看）先过这一道：
    /// 罐里有枚过期的 sessionid 时，光看 <c>IsLoggedIn</c> 会一直以为有账号，于是"没账号还照有账号的规矩弹面板"。
    /// </summary>
    private static bool NoAccount =>
        !FeedService.Feed.IsLoggedIn || FeedService.Feed.LoginVerified == false;

    /// <summary>
    /// 点开一条弹幕：上面一行是内容，下面两颗小按钮（点赞 / 举报）。没账号就别弹这个面板——
    /// 弹了也只能拿服务端那句"用户未登录"，不如当场说清楚。
    /// </summary>
    private void ShowDanmakuActions(DanmakuRun run)
    {
        if (NoAccount)
        {
            Toast("登录之后才能点赞 / 举报");
            return;
        }

        var text = new TextBlock
        {
            Text = run.Item.Text,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 3,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontSize = 13,
        };

        // 赞过没有：接口的 digg_type 说一半，本次运行里刚点的说另一半
        bool liked = run.Item.Liked || _likedDanmakuIds.Contains(DanmakuKey(run.Item));
        var like = Small(LikeLabel(run.Item.Digg, liked));
        like.Click += (_, _) => ToggleDanmakuLike(run, like);

        var report = Small("举报");
        report.Click += (_, _) => Toast("举报要写接口，报文还没抓到（跟收藏同门）");

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        row.Children.Add(like);
        row.Children.Add(report);

        var panel = new StackPanel { Spacing = 8, Width = 200 };
        panel.Children.Add(text);
        panel.Children.Add(row);

        var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.Top };
        _danmakuFlyoutOpen = true;
        flyout.Closed += (_, _) =>
        {
            _danmakuFlyoutOpen = false;
            ClearDanmakuHover();   // 面板收了才放开：开着的时候这条一直停着
        };

        flyout.ShowAt(run.View);

        static Button Small(string label) => new()
        {
            Content = label,
            FontSize = 12,
            Padding = new Thickness(10, 3, 10, 3),
            MinWidth = 0,
            CornerRadius = new CornerRadius(6),
        };
    }

    /// <summary>
    /// 点赞键：真发接口（GET danmaku/digg，action_type=1 赞 / 0 取消，见 DouyinClient.DanmakuDiggUrl）。
    /// 服务端 <c>status_code == 0</c> 才改界面状态，失败就把服务端原话弹出来——不假装赞上了。
    /// 成功的这一下只在界面上 +1：接口回的 digg_count 是"别人赞的数"，我们自己那一发要等下次拉弹幕才带上。
    /// </summary>
    private async void ToggleDanmakuLike(DanmakuRun run, Button button)
    {
        string danmakuId = run.Item.DanmakuId;
        string awemeId = ItemId ?? string.Empty;
        if (danmakuId.Length == 0 || awemeId.Length == 0)
        {
            Toast("拿不到这条的身份（弹幕 id / 视频 id），赞不了");
            return;
        }

        string key = DanmakuKey(run.Item);
        bool liked = _likedDanmakuIds.Contains(key) || run.Item.Liked;

        button.IsEnabled = false;
        try
        {
            (bool ok, string note) = await FeedService.Feed.DanmakuDiggAsync(awemeId, danmakuId, !liked, CancellationToken.None);
            if (!ok)
            {
                Toast(note);
                return;
            }

            if (liked)
            {
                _likedDanmakuIds.Remove(key);
            }
            else
            {
                _likedDanmakuIds.Add(key);
            }

            button.Content = LikeLabel(run.Item.Digg, !liked);
            Toast(note);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    /// <summary>
    /// 点赞键上的字：操作名 + 点赞数，数来自接口的 digg_count。
    /// 赞成了才在这里 +1（服务端那份数要等下次拉弹幕才带上）；没成就照实弹服务端原话，数不动。
    /// </summary>
    private static string LikeLabel(int digg, bool liked) =>
        (liked ? "已赞 " : "点赞 ") + (liked ? digg + 1 : digg);

    /// <summary>弹幕的身份证：优先后端给的 danmaku_id，退而用文字。</summary>
    private static string DanmakuKey(NativeDanmaku item) =>
        item.DanmakuId.Length > 0 ? item.DanmakuId : item.Text;

    // ===== 弹幕取数：换条重取第一页，之后跟着播放往后续 =====

    private static void OnItemIdChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((MfStageControl)d).ResetDanmaku((string?)e.NewValue ?? string.Empty);

    /// <summary>换了一条：弹幕清空重取（先要第一页，剩下的随播放进度要）。</summary>
    private void ResetDanmaku(string id)
    {
        _danmakuItems.Clear();
        _danmakuCursorIndex = 0;
        _danmakuNextStart = 0;
        _danmakuFor = string.Empty;
        _danmakuPushed = false;
        ClearDanmaku();

        if (_tornDown || id.Length == 0)
        {
            return;
        }

        _danmakuFor = id;
        _ = FetchDanmakuAsync(id, 0);
    }

    /// <summary>
    /// 取一页弹幕（startMs 起，接口一页给 32 秒窗口）。回来时还认这条才收下：按时间插进表里、
    /// 记下下一页从哪儿起。取不到只写进 mf.log，界面上不吵——弹幕没有就是没有。
    /// </summary>
    private async Task FetchDanmakuAsync(string id, long startMs)
    {
        if (_danmakuLoading || _tornDown)
        {
            return;
        }

        _danmakuLoading = true;
        try
        {
            NativeDanmakuPage page = await FeedService.Feed.DanmakuPageAsync(id, startMs, CancellationToken.None);
            if (_tornDown || !string.Equals(_danmakuFor, id, StringComparison.Ordinal))
            {
                return;   // 已经换到别的条了，这一页作废
            }

            if (page.Items.Count > 0)
            {
                _danmakuItems.AddRange(page.Items);
                _danmakuItems.Sort(static (a, b) => a.Seconds.CompareTo(b.Seconds));
            }

            _danmakuNextStart = page.NextStartMs;
            MfLog.Write($"app: 弹幕 +{page.Items.Count} 条（共 {_danmakuItems.Count}）· 下一页 {(page.NextStartMs > 0 ? page.NextStartMs + "ms" : "到头")}");
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 弹幕取不到：" + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            _danmakuLoading = false;
        }
    }

    /// <summary>
    /// 250ms 一拍的吐字：把"时间到了"的推进层里（一跳最多 6 条，拖到远处也不会一次糊满屏）；
    /// 往回拖（seek）就把游标重摆；手里的快放完了（离末尾不足 30 秒）顺手去要下一页。
    /// 候场那条页面不上屏，但游标照样跟着走，免得它上台时把攒下的全吐出来。
    /// </summary>
    private void PumpDanmaku(double positionSeconds)
    {
        if (_tornDown || !_danmakuOn || _danmakuItems.Count == 0)
        {
            return;
        }

        if (_danmakuCursorIndex > 0 && _danmakuCursorIndex <= _danmakuItems.Count
            && _danmakuItems[_danmakuCursorIndex - 1].Seconds > positionSeconds + 0.5)
        {
            SyncDanmakuCursor(positionSeconds);   // 往回拖了：不补中间的
            return;
        }

        int pushed = 0;
        while (_danmakuCursorIndex < _danmakuItems.Count
            && _danmakuItems[_danmakuCursorIndex].Seconds <= positionSeconds
            && pushed < 6)
        {
            if (!_standby)
            {
                PushDanmaku(_danmakuItems[_danmakuCursorIndex]);
            }

            _danmakuCursorIndex++;
            pushed++;
        }

        // 手里的窗口快放完了（下一页的起点离当前位置不足 20 秒）才去要下一段。
        // 判据必须看**窗口**（_danmakuNextStart），不能看"最后一条弹幕的时间"：
        // 没人打弹幕的那段视频里，最后一条永远停在开头，那个判据会每秒触发一发（实测爬到 608000ms）。
        if (_danmakuNextStart > 0 && !_danmakuLoading && _danmakuFor.Length > 0
            && _danmakuNextStart - (positionSeconds * 1000) < 20000)
        {
            _ = FetchDanmakuAsync(_danmakuFor, _danmakuNextStart);
        }
    }

    /// <summary>把游标摆到该从哪儿接着吐：第一条时间 ≥ 当前位置的。</summary>
    private void SyncDanmakuCursor(double positionSeconds)
    {
        int index = 0;
        while (index < _danmakuItems.Count && _danmakuItems[index].Seconds < positionSeconds)
        {
            index++;
        }

        _danmakuCursorIndex = index;
    }

    /// <summary>行数：设置那一档 0/1/2 → 1/2/3 行。</summary>
    private int DanmakuRows() => Math.Clamp(_danmakuRows + 1, 1, 3);

    /// <summary>字体：较小/适中/较大 → 14/17/21 px。</summary>
    private double DanmakuFontSize() => _danmakuFont switch { 0 => 14, 1 => 17, _ => 21 };

    /// <summary>速度：较慢/适中/较快 → 90/140/200 px/s。</summary>
    private double DanmakuSpeed() => _danmakuSpeed switch { 0 => 90, 1 => 140, _ => 200 };

    /// <summary>第 n 行的上沿：贴画面上缘 12px 起，行高跟着字体走。</summary>
    private double DanmakuLaneTop(int lane) => 12 + lane * (DanmakuFontSize() + 10);

    /// <summary>四项设置改了就落到在飞的那些字上（新字按新设置入场；速度只影响之后的路，不追改已经飞出去的）。</summary>
    private void ApplyDanmakuSettings()
    {
        if (_tornDown)
        {
            return;
        }

        double size = DanmakuFontSize();
        foreach (DanmakuRun run in _danmakuRuns)
        {
            run.View.FontSize = size;
            run.View.Opacity = _danmakuOpacity;
        }

        DanmakuLayer.Visibility = _danmakuOn ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>在飞的一条：一条合成器动画 + 它属于视频里的第几秒（同步与交互都靠它）。</summary>
    private sealed class DanmakuRun(
        TextBlock view,
        TranslateTransform slide,
        Storyboard story,
        DoubleAnimation move,
        NativeDanmaku item,
        int lane,
        double width,
        double speed)
    {
        public TextBlock View { get; } = view;

        public TranslateTransform Slide { get; } = slide;

        public Storyboard Story { get; } = story;

        /// <summary>改 X 的那条动画：从"当前位置"接着飞时要改它的 From 与 Duration。</summary>
        public DoubleAnimation Move { get; } = move;

        public NativeDanmaku Item { get; } = item;

        /// <summary>它在第几条道上（命中测试要按道的上沿算）。</summary>
        public int Lane { get; } = lane;

        /// <summary>入场时量下来的字宽。</summary>
        public double Width { get; } = width;

        /// <summary>这条入场时的速度（px/s）。速度档中途改了也不动它——不然算出来的位置跟动画不是一个数。</summary>
        public double Speed { get; } = speed;

        /// <summary>现在是不是被钉住不动（鼠标压着、面板开着、或者视频暂停中）。</summary>
        public bool Frozen { get; set; }

        /// <summary>
        /// 被按住这段时间攒下的**滞后**（像素）：位置 = 视频时间该在的位置 + 滞后。
        /// 放开时就从原地接着走，不把欠的位移一次性补上（不然会看到往回弹一下）。
        /// </summary>
        public double LagPx { get; set; }

        /// <summary>钉住那一刻的视频时间（秒）：放开时用它算滞后（视频暂停期间媒体时钟不走，所以暂停不产生滞后）。</summary>
        public double FrozenAtSeconds { get; set; }
    }

    /// <summary>开关动了：先把值写进 MVVM（持久化那一侧），依赖属性再跟着走。</summary>
    private void OnAutoPlayToggled(object sender, RoutedEventArgs e)
    {
        if (_autoPlaySyncing)
        {
            return;
        }

        AppSettings().AutoPlay = AutoPlayToggle.IsOn;
        AutoPlay = AutoPlayToggle.IsOn;
    }

    /// <summary>
    /// 全应用共享的设置视图模型。XAML 里那几个**只读显示**（音量百分比之类）直接 x:Bind 它，
    /// 值变了自己会动——不在代码里戳控件（用户 2026-10-14 点名要求）。
    /// </summary>
    public ViewModels.AppSettingsViewModel Settings => AppSettings();

    /// <summary>
    /// 全应用共享的设置视图模型：音量/连播这些持久化项直接写它。
    /// 页面那边还挂着双向绑定（把设置灌回控件这条方向），这里只是把"用户改的值"这条路走实，
    /// 不指望绑定的回写方向——2026-10-13 用户点名要求"要写进 MVVM"。
    /// </summary>
    private static ViewModels.AppSettingsViewModel AppSettings() =>
        ((App)Application.Current).ViewModel.AppSettingsVM;

    /// <summary>
    /// 连播设置变了（含启动装载、另一条页面改的、设置页改的）：把开关的勾和播放行为一起对上。
    /// 换台时新上场那页正是靠这条把勾补齐——以前它是页面本地字段，所以会"有时候显示不对"。
    /// </summary>
    private static void OnAutoPlaySettingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var stage = (MfStageControl)d;
        stage._autoPlay = (bool)e.NewValue;
        stage.SyncAutoPlayToggle();
    }

    /// <summary>
    /// 把开关的勾与 <see cref="_autoPlay"/> 对齐。构造函数收尾也要调一次：
    /// 依赖属性是 x:Bind 装的，可能比开关本身先到位，那一下开关还没建出来，只能等树建好再补。
    /// </summary>
    private void SyncAutoPlayToggle()
    {
        if (AutoPlayToggle is null || AutoPlayToggle.IsOn == _autoPlay)
        {
            return;
        }

        _autoPlaySyncing = true;
        AutoPlayToggle.IsOn = _autoPlay;
        _autoPlaySyncing = false;
    }

    /// <summary>
    /// 弹幕开关设置变了（启动装载、另一页改的、设置页改的）：把镜像字段与层一起对上。
    /// 跟连播一个套路——控件里那个 bool 只是镜像，真值在共享设置 VM 里。
    /// </summary>
    private static void OnDanmakuOnSettingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var stage = (MfStageControl)d;
        stage.ApplyDanmakuOn((bool)e.NewValue);
        stage.SyncDanmakuToggle();
    }

    /// <summary>把开关的勾与 <see cref="_danmakuOn"/> 对齐（我们自己拨的勾，_danmakuSyncing 挡住写回）。</summary>
    private void SyncDanmakuToggle()
    {
        if (DanmakuToggle is null || DanmakuToggle.IsChecked == _danmakuOn)
        {
            return;
        }

        _danmakuSyncing = true;
        DanmakuToggle.IsChecked = _danmakuOn;
        _danmakuSyncing = false;
    }

    /// <summary>
    /// 开关的真动作：层亮/收、在飞的清掉、再开时从当前播放点接着吐。
    /// 树还没建出来就只记值——构造函数收尾会再调一次（依赖属性有可能比控件先到位）。
    /// </summary>
    private void ApplyDanmakuOn(bool on)
    {
        _danmakuOn = on;

        if (DanmakuLayer is null)
        {
            return;
        }

        DanmakuLayer.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on)
        {
            ClearDanmaku();
            return;
        }

        // 再开时从当前播放点接着吐：不然关这一会儿攒下的会一次性糊满屏
        SyncDanmakuCursor(_player.PlaybackSession.Position.TotalSeconds);
    }

    /// <summary>Flyout 里点了某一档：记下来应用到播放会话，按钮上的标签跟着换。</summary>
    private void OnSpeedPick(object sender, RoutedEventArgs e)
    {
        if (sender is RadioMenuFlyoutItem item
            && int.TryParse(item.Tag?.ToString(), out int index)
            && index >= 0
            && index < Rates.Length)
        {
            _rateIndex = index;
            ApplyRate();
        }
    }

    /// <summary>倍速是播放会话级状态，换台后新源会回到 1x，所以起播时也补一遍。</summary>
    private void ApplyRate()
    {
        double rate = Rates[_rateIndex];
        _player.PlaybackSession.PlaybackRate = rate;
        SpeedLabel.Text = rate.ToString("0.##") + "x";
        SyncSpeedFlyout();

        // 在飞的弹幕按新速率重新对表（SpeedRatio 跟着倍速，位置用视频时间重算）
        SeekDanmaku(_player.PlaybackSession.Position.TotalSeconds);
    }

    /// <summary>菜单里那枚勾跟着当前档走：起播时补的这一遍也要对上，别让按钮和菜单说两套话。</summary>
    private void SyncSpeedFlyout()
    {
        if (SpeedButton.Flyout is not MenuFlyout menu)
        {
            return;
        }

        foreach (object entry in menu.Items)
        {
            if (entry is RadioMenuFlyoutItem radio && int.TryParse(radio.Tag?.ToString(), out int index))
            {
                radio.IsChecked = index == _rateIndex;
            }
        }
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

    /// <summary>
    /// 全屏 = **视频全屏**：窗口满屏 + 把侧边栏与顶栏一起收掉（复用沉浸那一套）。
    /// 用户点名的要求："不要同时将侧边栏和顶部栏包含其中"。退出时把沉浸还原成进来前的样子，
    /// 别把人家本来开着的程序内全屏一并关了。presenter 的存取在 Chrome 里（Esc / 关闭按钮那条出口也要用）。
    /// </summary>
    private void OnFullscreenClick(object sender, RoutedEventArgs e)
    {
        AppWindow window = HostWindow();
        if (window.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            Chrome.LeaveFullscreen(window);
            Chrome.SetImmersive(_immersiveBeforeFullscreen);
            return;
        }

        _immersiveBeforeFullscreen = Chrome.Immersive;
        Chrome.EnterFullscreen(window);
        Chrome.SetImmersive(true);
    }

    /// <summary>
    /// 加入稍后再看。抖音那边它是一把系统收藏夹（collects/list 里那把椅子），得先读出来再往里头放。
    /// 这条链今天被 Argus 签名墙挡着：纯 C# 的 a_bogus 在这个端点族不被认（403 Blocked by ArgusSecurityPlugin
    /// Signature Not Found），写接口另需 path 绑定的 x-tt-session-dtrait。所以点下去把服务端的原话弹在屏上，
    /// 不装作加成功了；签名那一档解开后这条链就是现成的（见 NativeFeed.WatchLaterAddAsync）。
    /// </summary>
    private async void OnWatchLaterClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown)
        {
            return;
        }

        string id = ItemId ?? string.Empty;
        if (id.Length == 0)
        {
            Toast("这条还没拿到 id，加不了");
            return;
        }

        if (NoAccount)
        {
            Toast("登录之后才能加入稍后再看");
            return;
        }

        Toast("正在加入稍后再看…");
        string note;
        try
        {
            note = await FeedService.Feed.WatchLaterAddAsync(id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            note = "加入失败：" + ex.Message;
        }

        if (_tornDown)
        {
            return;
        }

        bool ok = note.StartsWith("已加入", StringComparison.Ordinal);
        WatchLaterIcon.Foreground = new SolidColorBrush(
            ok ? Microsoft.UI.ColorHelper.FromArgb(255, 254, 44, 85) : Microsoft.UI.ColorHelper.FromArgb(204, 255, 255, 255));
        Toast(note);
    }

    /// <summary>程序内全屏：状态在窗口外壳那边（Chrome），这里只翻开关；按钮点亮由 OnImmersiveChanged 接。</summary>
    private void OnImmersiveClick(object sender, RoutedEventArgs e) => Chrome.SetImmersive(!Chrome.Immersive);

    /// <summary>沉浸态变了：把按钮点亮/收回——图标和外框的实际状态不许说两套话。</summary>
    private void OnImmersiveChanged(bool on) =>
        ImmersiveIcon.Foreground = new SolidColorBrush(
            on ? Microsoft.UI.ColorHelper.FromArgb(255, 254, 44, 85) : Microsoft.UI.ColorHelper.FromArgb(204, 255, 255, 255));

    // 「小窗」= 开一个**独立的置顶小窗口**把这条视频挪进去（见 MiniPlayerWindow），不是把主窗口缩小：
    // 主窗口留着不动，画面过去、声音与进度不断；再点一次就把它收回主窗口这一页。

    /// <summary>
    /// 这个控件所在窗口的 AppWindow。
    /// **别再用 `WindowNative.GetWindowHandle(this)`**：那个要求传进去的对象自己实现 IWindowNative，
    /// UserControl 不实现，于是 CsWinRT 建 CCW 时直接抛
    /// InvalidCastException（HResult 0x80004002，IID EECDBF0E-…）——小窗与全屏两颗按钮都会炸在这。
    /// 从内容岛要 AppWindowId 才是任意元素拿窗口的正路。
    /// </summary>
    private AppWindow HostWindow() => AppWindow.GetFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId);

    private void OnPipClick(object sender, RoutedEventArgs e) => ToggleMiniPlayer();

    /// <summary>
    /// 小窗：开一个独立的置顶小窗口，把**这条播放器**挪进去渲染（画面过去、声音与进度不断，主窗口留着不动）。
    /// 再点一次（或在小窗里点还原 / Esc）就把它收回来。
    /// 一个 MediaPlayer 同时只能挂一个 MediaPlayerElement，所以这边先把画面松手（松不掉也不算错，小窗一挂上去渲染面自然跟着走）。
    /// </summary>
    private void ToggleMiniPlayer()
    {
        if (_miniWindow is not null)
        {
            _miniWindow.Close(); // 关的时候它的回调会把播放器挂回来
            return;
        }

        MiniPlayerWindow.Current?.Close(); // 一次只留一个小窗：别的舞台开着的那个先收掉

        _miniWindow = new MiniPlayerWindow(
            _player,
            (Author ?? string.Empty).Trim(),
            AppSettings().MiniWidth,
            AppSettings().MiniHeight,
            OnMiniPlayerClosed,
            (width, height) =>
            {
                // 小窗拖过尺寸就记进设置：写的是共享设置 VM，落盘由它防抖（500ms）
                AppSettings().MiniWidth = width;
                AppSettings().MiniHeight = height;
            });

        try
        {
            // MediaPlayer 这个属性在 WinUI 里是只读的，松手得走 SetMediaPlayer；
            // 传 null 就是"从这块元素上摘下来"（小窗那边再挂上去）
            Video.SetMediaPlayer(null!);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 主窗口松播放器失败（不算致命）：" + ex.Message);
        }

        _miniWindow.Activate();
        UpdatePipIcon();
        Toast("已开小窗：画面挪到屏幕右下角，切页面也不断");
    }

    /// <summary>小窗关了：把播放器挂回主窗口这一页（页面已经在拆就不挂了）。</summary>
    private void OnMiniPlayerClosed()
    {
        _miniWindow = null;
        if (_tornDown)
        {
            return;
        }

        Video.SetMediaPlayer(_player);
        UpdatePipIcon();
    }

    /// <summary>小窗开着就把那颗图标点亮：图标与实际状态不许说两套话。</summary>
    private void UpdatePipIcon() =>
        PipIcon.Foreground = new SolidColorBrush(_miniWindow is null
            ? Microsoft.UI.ColorHelper.FromArgb(204, 255, 255, 255)
            : Microsoft.UI.ColorHelper.FromArgb(255, 254, 44, 85));

    /// <summary>屏上留一句话（2.5 秒后自己收）。</summary>
    private void Toast(string text)
    {
        if (_tornDown)
        {
            return;
        }

        StageToastText.Text = text;
        StageToast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // 点赞/收藏/发评论都是写接口：匿名 ttwid 没有 sessionid，必吃登录墙，等登录态再按真实报文接
    private void OnAuthorClick(object sender, RoutedEventArgs e) { }

    private void OnLikeClick(object sender, RoutedEventArgs e) { }

    private void OnCommentClick(object sender, RoutedEventArgs e) { }

    private void OnFavoriteClick(object sender, RoutedEventArgs e) { }

    private void OnRepostClick(object sender, RoutedEventArgs e) { }

    /// <summary>
    /// 音量滑块变了：拖动途中就把值写进设置（MVVM），好让播放器实时跟着变。
    ///
    /// **判定"这是不是用户在动它"靠音量小窗开没开**：
    /// - 一律写不行——XAML 初值、布局期内部纠偏、Flyout 挂载拆卸都会动滑块的值，那些经双向绑定会把设置冲掉
    ///   （2026-10-13 实测：连续启动三次，Volume 被冲成 0、0、99）；
    /// - 只认松手事件也不行——要指望 Thumb 把已处理的指针事件放行，而且真松手那一刻的值还要再读一次。
    /// 滑块只在那个小窗里，所以"小窗开着"就是"用户在动它"的充分判据。
    /// </summary>
    private void OnVolumeSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        int percent = (int)Math.Round(e.NewValue);

        if (!VolumeFlyout.IsOpen)
        {
            return; // 小窗没开：这一发是载入/布局来的，不是用户
        }

        CommitVolume(percent);
    }

    /// <summary>
    /// 鼠标停在音量图标上就把滑块条亮出来（抖音网页端就是这个手感）。
    /// **必须用 <see cref="FlyoutShowMode.Transient"/>**：默认那档（Standard）会把焦点抓进浮出层，
    /// 而这一发是从悬停里发起的——按钮没被点过、没有焦点，那一套焦点/light-dismiss 逻辑会当场把条收掉
    /// （用户实测"一打开就关闭"）。Transient 不抢焦点，收条交给下面那只悬停表。
    /// </summary>
    private void OnVolumePointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _volumeHoverTimer.Stop();
        if (!VolumeFlyout.IsOpen)
        {
            VolumeFlyout.ShowAt(VolumeButton, new FlyoutShowOptions { ShowMode = FlyoutShowMode.Transient });
        }
    }

    private void OnVolumePointerExited(object sender, PointerRoutedEventArgs e) => _volumeHoverTimer.Start();

    private void OnVolumeFlyoutPointerEntered(object sender, PointerRoutedEventArgs e) => _volumeHoverTimer.Stop();

    private void OnVolumeFlyoutPointerExited(object sender, PointerRoutedEventArgs e) => _volumeHoverTimer.Start();

    /// <summary>
    /// 点音量图标 = 在"静音 / 上一次的音量"之间来回（用户 2026-10-14 点名的行为）。
    /// 记住的那个数只在控件里、只活这一次运行；解静音时它要是 0 就给回 100。
    /// </summary>
    private void OnVolumeClick(object sender, RoutedEventArgs e)
    {
        int now = Math.Clamp(Volume, 0, 100);
        if (now > 0)
        {
            _volumeBeforeMute = now;
            CommitVolume(0);
            return;
        }

        CommitVolume(_volumeBeforeMute > 0 ? _volumeBeforeMute : 100);
    }

    /// <summary>
    /// 把音量落实：依赖属性（播放器 + 页面那条绑定）与共享设置 VM（落盘）一起写。
    /// 滑块拖动、点图标静音/解静音都走这一条，别各自写一套。
    /// </summary>
    private void CommitVolume(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        Volume = percent;
        AppSettings().Volume = percent;
    }

    /// <summary>MF 的音量是 0~1 浮点，设置里存的是 0~100 整数百分比，这里换算；候场那条一律静音。</summary>
    private void ApplyVolume()
    {
        int percent = Math.Clamp(Volume, 0, 100);
        _player.Volume = _standby ? 0 : percent / 100.0;

        // 这条灌下去不会再被当成用户操作：ValueChanged 直接丢（见 OnVolumeSliderChanged），写设置走滑块或点图标
        if (VolumeSlider.Value != percent)
        {
            VolumeSlider.Value = percent;
        }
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
