using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.RegularExpressions;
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
using SkiaSharp;
using SkiaSharp.Views.Windows;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using WinDouYin.Memory;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinDouYin.Contracts;
using WinDouYin.Service;
using WinRT.Interop;

namespace WinDouYin.Controls;

/// <summary>
/// 舞台通过 <see cref="StagePlayer"/> 使用 C++ 原生播放核，保留 Media Foundation 调试回退。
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

    /// <summary>换档那一跳的期限：到这个点还没跳到位就作罢（并放开续播表记账）。状态事件是连着来的，
    /// 跳点要是被管线咽掉了，不能一直挂着等。</summary>
    private const long ResumeDeadlineMs = 5000;

    /// <summary>播放点进到续播点这个宽限以内就算"跳到位"（播放器不会分毫不差地停在目标上）。</summary>
    private const double ResumeLandedSlackSeconds = 1.0;

    /// <summary>实况尾帧到静态图的渐显时长。</summary>
    private const int LiveFadeMilliseconds = 180;

    /// <summary>
    /// 播放源从播放器上摘下来之后，隔这么久再显式 Dispose。
    ///
    /// 2026-11-09 实测（<c>tools/SourceStateProbe</c>）：本地文件 / 慢速流 / 连滑覆盖三种场景下，
    /// 换源后**立刻**释放旧源与旧流都不抛异常，新源照常打开；而 <c>MediaSource.State</c>
    /// 在播放器放手后**不会**自己变成 <c>Closed</c>（4 秒内始终是 Opened），所以没法用状态当判据。
    /// 原来那个 3000ms 是为躲 RO_E_CLOSED 拍出来的，代价是快速连滑时队列里同时压着 3~6 具没释放的源。
    /// 收到 200ms（一个 UI 拍多一点）既给 MF 留缓冲，又不再叠尸体；要回老行为做对照：WDY_MEM_REAP_MS=3000。
    /// </summary>
    private static readonly long SourceReapDelayMs = ReadReapDelay();

    private static long ReadReapDelay()
        => long.TryParse(Environment.GetEnvironmentVariable("WDY_MEM_REAP_MS"), out long custom) && custom >= 0
            ? custom
            : 200;

    /// <summary>
    /// 换源前先显式把 <c>Mf.Source</c> 置 null 的对照开关，默认关。
    /// 用来在真机上判定「直接覆盖 Source 有没有把旧拓扑拆干净」：开了之后私有内存明显回落，就是没拆干净。
    /// 没验证过播放无回归，所以不进设置页、也不默认开。
    /// </summary>
    private static readonly bool DetachBeforeOpen =
        string.Equals(Environment.GetEnvironmentVariable("WDY_MEM_DETACH"), "1", StringComparison.Ordinal);

    /// <summary>续播两张表的键上限：看过几百条后不许无限攒。</summary>
    private const int SeenCap = 200;

    /// <summary>
    /// 工作集修剪的余量：阈值 = 治理器总预算 + 这一截。
    /// 原来钉死 350MB，和"进程现在到底该占多少"没关系；挂到预算上之后，换省内存档阈值会跟着降。
    /// 另外还要求"当前不在内存压力中"才修剪——EmptyWorkingSet 只挪页不减 commit，
    /// 真压力下做它只是拿软缺页换一个好看的读数。
    /// </summary>
    private const long TrimAboveBudgetBytes = 160L * 1024 * 1024;

    /// <summary>
    /// 自动工作集修剪开关，**默认关**（2026-11-08）。
    /// EmptyWorkingSet 不减 commit，只把页挪到 standby：任务管理器的「专用工作集」会瞬间掉到
    /// 几十 MB 再靠软缺页慢慢涨回来，看起来像「内存被释放了」，实际是假象加抖动。
    /// 现在只在设置页「立即释放」里手动做一次；<c>WDY_MEM_TRIM=1</c> 可开回来做对照。
    /// </summary>
    private static readonly bool AutoTrimWorkingSet =
        string.Equals(Environment.GetEnvironmentVariable("WDY_MEM_TRIM"), "1", StringComparison.Ordinal);

    /// <summary>两次修剪之间至少隔这么久：别把播放中要用的帧页反复抖进 standby。</summary>
    private const long TrimIntervalMs = 5000;

    /// <summary>尺寸变化日志最快 500ms 记一条：拖拽缩放时它每帧都来，而 MfLog 是同步写盘，逐条落盘会把 resize 循环拖慢。</summary>
    private const long SizeLogIntervalMs = 500;

    /// <summary>播放中每 15 秒补一发观看进度；切台/暂停/拆台另有强制上报（见 ReportPlayProgress）。</summary>
    private const long PlayProgressIntervalMs = 15_000;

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
    /// 进度条帧预览（契约层 <see cref="SeekPreview"/>，来自官方 video.big_thumbs）。
    /// 进条即预取整张雪碧图，悬停/拖动只算行列，不再发请求；null = 这条没有预览。
    /// </summary>
    public static readonly DependencyProperty PreviewSpriteProperty = DependencyProperty.Register(
        nameof(PreviewSprite),
        typeof(SeekPreview),
        typeof(MfStageControl),
        new PropertyMetadata(null, OnPreviewSpriteChanged));

    /// <summary>
    /// 长文正文（<c>article_info.article_content.markdown</c>，见 NativeFeed.TryBuildCard）。
    /// 只有 <see cref="Source"/> 是 <c>article://</c> 时才上台；空串表示这条不是文章。
    /// 依赖属性可能比 Source 先到、也可能后到，两处都走 <see cref="ShowArticle"/> 补一次。
    /// </summary>
    public static readonly DependencyProperty ArticleProperty = DependencyProperty.Register(
        nameof(Article),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(null, OnArticleChanged));

    /// <summary>这条作品的 BGM（music.play_url）：图文帖的画面没有声轨，出声就靠它；视频条目不用。</summary>
    public static readonly DependencyProperty MusicProperty = DependencyProperty.Register(
        nameof(Music),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(null, OnMusicChanged));

    /// <summary>
    /// 画面原始宽高（像素），来自 feed 的 video.width/height。
    /// 按比例缩元素由数据侧带进来——元素铺满整个舞台的话，播放器自己补的那块黑边会把页面底整片盖成死黑。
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

    // 四个**原始**计数（没格式化的整数）：只为本会话自己点的那一下 +1 用——
    // 显示仍以格式化好的那几个为准（值有出处），只有点过的那一条才用原始数重算那一格
    public static readonly DependencyProperty DiggRawProperty = DependencyProperty.Register(
        nameof(DiggRaw),
        typeof(int),
        typeof(MfStageControl),
        new PropertyMetadata(0, OnRailChanged));

    public static readonly DependencyProperty CommentRawProperty = DependencyProperty.Register(
        nameof(CommentRaw),
        typeof(int),
        typeof(MfStageControl),
        new PropertyMetadata(0, OnRailChanged));

    public static readonly DependencyProperty CollectRawProperty = DependencyProperty.Register(
        nameof(CollectRaw),
        typeof(int),
        typeof(MfStageControl),
        new PropertyMetadata(0, OnRailChanged));

    public static readonly DependencyProperty ShareRawProperty = DependencyProperty.Register(
        nameof(ShareRaw),
        typeof(int),
        typeof(MfStageControl),
        new PropertyMetadata(0, OnRailChanged));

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

    // 作者 uid：分享卡（message_type=8）内容 JSON 的 uid 字段，播放链不碰
    public static readonly DependencyProperty AuthorIdProperty = DependencyProperty.Register(
        nameof(AuthorId),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(null));

    // 作者 sec_uid：点作者头像进主页要用（user/profile/other 只认 sec_user_id，uid 进不去）
    public static readonly DependencyProperty AuthorSecUidProperty = DependencyProperty.Register(
        nameof(AuthorSecUid),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(null));

    // 音频入口块：这条作品的 music_id 与封面（feed 报文 music.id_str / cover_*，原声帖封面是作者头像）。
    // music_id 空说明这条没解出 BGM——整块不摆，不放假入口。
    public static readonly DependencyProperty MusicIdProperty = DependencyProperty.Register(
        nameof(MusicId),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(null, OnMusicTileChanged));

    public static readonly DependencyProperty MusicCoverProperty = DependencyProperty.Register(
        nameof(MusicCover),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(null, OnMusicTileChanged));

    // 音量：页面双向绑到共享设置 VM（改即防抖落盘），控件这边把它交给播放器
    public static readonly DependencyProperty VolumeProperty = DependencyProperty.Register(
        nameof(Volume),
        typeof(int),
        typeof(MfStageControl),
        new PropertyMetadata(100, OnVolumeSettingChanged));

    // 清晰度档（空串=默认）：页面双向绑到共享设置 VM，控件这边照它挑流、点菜单也写回它
    public static readonly DependencyProperty QualityKeyProperty = DependencyProperty.Register(
        nameof(QualityKey),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(string.Empty, OnQualitySettingChanged));

    // 暂停时画面正中的播放键：纯视图状态（不是设置），由 SyncCenterPlay 从播放状态推出来，XAML 单向绑定
    public static readonly DependencyProperty ShowCenterPlayProperty = DependencyProperty.Register(
        nameof(ShowCenterPlay),
        typeof(bool),
        typeof(MfStageControl),
        new PropertyMetadata(false));

    // 这条视频的清晰度档位（从高到低 + 默认流属于哪一档）：干净的数据管道——页面把条目上那份绑进来，控件只读不取
    public static readonly DependencyProperty QualitiesProperty = DependencyProperty.Register(
        nameof(Qualities),
        typeof(VideoQualitySet),
        typeof(MfStageControl),
        new PropertyMetadata(null, OnQualitiesChanged));

    // 信息区数据：只往子控件上搬
    public static readonly DependencyProperty AuthorProperty = DependencyProperty.Register(
        nameof(Author),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(null, OnInfoChanged));

    // 时长（毫秒）：右侧「详情」页那一行；0 = 不知道，整行不摆（图文帖、拆台的卡片）
    public static readonly DependencyProperty DurationMsProperty = DependencyProperty.Register(
        nameof(DurationMs),
        typeof(int),
        typeof(MfStageControl),
        new PropertyMetadata(0, OnInfoChanged));

    // 进页起播位置（毫秒）：历史档把官方 play_progress 从这里带进来；0 = 从头放。
    // 只在首次装源时塞进 _progress/_duration，之后仍走原来的回跳链，不另造一套 seek 状态。
    public static readonly DependencyProperty StartPositionMsProperty = DependencyProperty.Register(
        nameof(StartPositionMs),
        typeof(int),
        typeof(MfStageControl),
        new PropertyMetadata(0, OnStartPositionChanged));

    // 合集归属：MixId 只在点那张卡时回抛宿主（不需要回调），另两枚是卡上的两行文案（走信息区）。
    public static readonly DependencyProperty MixIdProperty = DependencyProperty.Register(
        nameof(MixId),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(string.Empty, OnMixIdChanged));
    public static readonly DependencyProperty MixTitleProperty = DependencyProperty.Register(
        nameof(MixTitle),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(string.Empty, OnInfoChanged));
    public static readonly DependencyProperty MixProgressProperty = DependencyProperty.Register(
        nameof(MixProgress),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(string.Empty, OnMixProgressChanged));

    // 当前这条在合集里的集号（1 基，0 = 不知道）：合集页靠它从当前那一页铺起，而不是永远从第 1 集铺
    public static readonly DependencyProperty MixEpisodeProperty = DependencyProperty.Register(
        nameof(MixEpisode),
        typeof(int),
        typeof(MfStageControl),
        new PropertyMetadata(0, OnMixIdChanged));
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

    /// <summary>信息区：描述里的 @提及（服务端 text_extra 的 type=0 那族，形状见 CommentMentionItem）。
    /// 与 Desc 同下标（UTF-16、含前导 @）；信息区拿它把对应区间画成可点的主页链接。</summary>
    public static readonly DependencyProperty DescMentionsProperty = DependencyProperty.Register(
        nameof(DescMentions),
        typeof(object),
        typeof(MfStageControl),
        new PropertyMetadata(null, OnInfoChanged));

    /// <summary>朋友推荐人（已排版好的名字串；空 = 不是朋友推荐）。</summary>
    public static readonly DependencyProperty FriendRecommenderProperty = DependencyProperty.Register(
        nameof(FriendRecommender),
        typeof(string),
        typeof(MfStageControl),
        new PropertyMetadata(null, OnInfoChanged));

    private readonly DispatcherQueue _ui;
    private readonly DispatcherQueueTimer _transport;

    /// <summary>常驻整理拍：每 5 秒看一眼工作集，越线就修剪（见 TrimWorkingSetIfHigh）。</summary>
    private readonly DispatcherQueueTimer _housekeep;
    private long _lastTrimMs;

    /// <summary>使用账本的心跳：每秒看一眼主播放器与图文 BGM，谁在放就把这一段墙钟时间记进去。</summary>
    private readonly DispatcherQueueTimer _watch;
    private long _watchLastMs;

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
    /// 播放核门面：默认 libmpv（ANGLE 零拷贝），libmpv 起不来才回退 MediaPlayerElement。
    /// 业务侧一律读写 <see cref="StagePlayer.PlaybackSession"/>，两种后端的差异由门面抹平。
    /// </summary>
    private readonly StagePlayer _player = new(createBackend: false);

    /// <summary>
    /// 图文帖的 BGM 专用播放器：纯音频，不挂任何元素。**不能借上面那个 <see cref="_player"/> 放**——
    /// 那条链上挂着装载/换档/续播/缓冲提示/弹幕游标一大串"视频才有的事"，灌一条 m4a 进去会全被惊动；
    /// 而且 MediaFailed 会被判成"这条视频播不出来"。音量与候场静音跟主播放器同一份（见 ApplyVolume）。
    /// </summary>
    private readonly MediaPlayer _bgm = new();

    /// <summary>当前在放的 BGM 地址（换个图文帖要换歌，同一地址不重开）。</summary>
    private string _bgmUrl = string.Empty;
    private string _bgmOwnerSource = string.Empty;
    private int _bgmOwnerImagePostVersion = -1;
    private int _imageBgmGeneration;
    private bool _imageBgmReady;
    private bool _imageBgmFailed;
    private bool _imageBgmEnded;
    private bool _imagePlaybackTimersReady;
    private Windows.Foundation.TypedEventHandler<MediaPlayer, object>? _imageBgmOpenedHandler;
    private Windows.Foundation.TypedEventHandler<MediaPlayer, object>? _imageBgmEndedHandler;
    private Windows.Foundation.TypedEventHandler<MediaPlayer, MediaPlayerFailedEventArgs>? _imageBgmFailedHandler;

    /// <summary>
    /// 详情页「压缩方式 / 音频」两行：视频条解 mp4 的视频轨与音轨，图文/文章条解 BGM 的 mp3 帧头
    /// （见 Controls/MediaProbe.cs）。结果只属这一条流/这一首歌，换条就 cancel 上一发，晚到的旧包不许盖到新条上。
    /// </summary>
    private string _audioInfo = string.Empty;
    private string _videoCodecInfo = string.Empty;
    private bool _videoCodecBusy;
    private CancellationTokenSource? _mediaCts;

    /// <summary>
    /// 原画（原始上传文件）的体积：选中原画那条流时才探测，按 url 认账，换条/换档作废。
    /// 0 = 还没探到 / 探不出来（界面就不摆这一行）。原片可能是几 GB，只探总长、不预取正文。
    /// </summary>
    private long _originalBytes;
    private string _originalSizeUrl = string.Empty;
    private string _originalSizeText = string.Empty;
    private CancellationTokenSource? _originalSizeCts;

    /// <summary>
    /// 本会话里「原画播不出」的那条视频 id：<see cref="PickKey"/> 见到它就当这条没有原画，
    /// 不再原地重试（失败只影响本条，不改盘上记住的 <c>QualityKey</c>）。
    /// </summary>
    private string _originalBlockedFor = string.Empty;

    /// <summary>页面被换掉时整套拆干净（一条视频一个页面，见 Views/VideoPage），
    /// 之后迟到的媒体线程回调一律不许再碰 XAML。</summary>
    /// <summary>评论落卡填充：骨架淡出 / 真内容淡入 / 骨架长成真卡的时长（用户嫌 160ms 那档像闪现）。</summary>
    private const int CommentFillMs = 360;

    /// <summary>评论落卡填充：最多演几行（骨架对齐 / 续页淡入都按这个封顶）。</summary>
    private const int CommentMorphRows = 12;

    private bool _tornDown;

    /// <summary>评论首屏那一次"骨架长成真卡"还在演：这期间别让 finally 把骨架直接收掉。</summary>
    private bool _commentSkeletonFill;

    /// <summary>首屏"骨架长成真卡"那条 Storyboard：收骨架前必须 Stop，否则 Height/Opacity 停在 HeldEnd 的值上
    /// （骨架行高会永远停在上一条视频的卡片高度上——用户报的"骨架屏卡片高度不统一"就是这么来的）。</summary>
    private Storyboard? _commentFillBoard;

    /// <summary>合集那一份的"骨架长成真行"标记 / Storyboard（与评论同一套）。</summary>
    private bool _mixSkeletonFill;
    private Storyboard? _mixFillBoard;

    /// <summary>当前这条的播放源 / WinRT 流包装 / 分段流 / 落地文件。</summary>
    private MediaSource? _media;
    private IRandomAccessStream? _mfStream;
    private HttpRangeStream? _stream;
    private string? _tempPath;

    /// <summary>
    /// 换台松手的旧源收进这里延后处理。**不许改成当场 Dispose**：MF 还在读最后几块，
    /// 一关源就是从 XAML 里返回 RO_E_CLOSED，裹成 0xC000027B 存根异常把进程带走（老 MF 版的旧账）。
    /// 也**不许改成只松引用**：终结 RCW 的时机不可控，几十条解码管线叠在进程里，内存就是那么涨的。
    /// 队列是跨线程的（UI 入队 / 线程池收尸），用锁守着；Dispose 全程不在 UI 线程上做。
    ///
    /// 2026-11-08：一具现在把整条引用链都收齐（源物 / WinRT 流包装 / 分段流），
    /// 不再赌「关源会让 WinRT 适配器回收 HttpRangeStream」这个未证实的假设。
    /// </summary>
    private readonly object _corpseGate = new();
    private readonly Queue<Corpse> _corpses = new();

    /// <summary>释放失败最多重试几轮；超了写一行显眼日志，不再无限重排。</summary>
    private const int MaxReapRetries = 3;

    /// <summary>一具待葬源物：换台时把引用链一次性收齐，收尸按序松开。</summary>
    private sealed class Corpse
    {
        public MediaSource? Source;
        public IRandomAccessStream? MfStream;
        public HttpRangeStream? Stream;
        public string? Temp;
        public long RetiredMs;
        public int Retries;
    }

    /// <summary>收尸循环：只在队列非空时活着，线程池上跑，空了自己退场，下次入队再起。</summary>
    private Task? _reaper;

    /// <summary>装载版本号：MF 的装载是异步的，晚到的旧装载不许把新装载顶掉。</summary>
    private int _loadVersion;

    private string _playing = string.Empty;

    /// <summary>当前舞台已应用的解码显卡；设置页改显卡后回台/本页变更时据此重开一次。</summary>
    private string _appliedDecodeGpu = DecodeGpuChoices.CurrentTag;
    private bool _opening;

    /// <summary>
    /// 媒体已经播到结尾、正在归零/换条：250ms 刷表这一拍仍在队列里时，
    /// PlaybackSession.Position 还是总时长；若继续刷表会把刚清零的进度条再写回末尾。
    /// 从 OnEndReached 起挡住刷表，LoadAsync/LoopBack 重新起播时解锁。
    /// </summary>
    private bool _ended;
    private long _switchStartedMs;

    /// <summary>这一发装载的起点（TickCount64）。「装载起 → 首次 Playing」就是用户实际等的起播延迟。</summary>
    private long _loadStartedMs;
    private bool _scrubbing;

    // 进度条帧预览：整组雪碧图的 JPEG 字节在进条时预取，指针只做「时间→第几张图/哪一格」，
    // 真正解码过的位图只留最近三张（一张 1200×680 解码后约 3MB，全解会白占几十 MB）。
    private bool _progressHover;
    private double _progressHoverX;
    private SeekPreview? _previewSpriteInfo;
    private byte[]?[]? _previewSheets;
    // Skia 预览：一张雪碧图只解一次 SKBitmap（原生内存，不进 GC 堆）；鼠标移动只改源矩形并
    // 重绘画布，不再逐格建 WIC/SoftwareBitmap/WriteableBitmap。
    private static readonly SKSamplingOptions PreviewSampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);
    private readonly Dictionary<int, SKBitmap> _previewSheetBitmaps = [];
    private readonly Queue<int> _previewSheetOrder = new();
    private readonly HashSet<int> _previewSheetLoading = [];
    private SKBitmap? _previewPaintSheet;
    private int _previewPaintSheetIndex = -1;
    private int _previewRequestedSheet = -1;
    private int _previewPaintCol;
    private int _previewPaintRow;
    private int _previewDrawnSheet = -1;
    private int _previewDrawnCol = -1;
    private int _previewDrawnRow = -1;
    private double _previewCardW = 160;
    private double _previewCardH = 90;
    private int _lastPreviewSecond = -1;
    private bool _previewSpriteReady;
    private CancellationTokenSource? _previewSpriteCts;
    private DispatcherQueueTimer? _seekPreviewHideTimer;

    /// <summary>面板本地能力：倍速当前档、切全屏前留住的那个 presenter</summary>
    private bool _autoPlay;

    /// <summary>正在从设置回灌开关？回灌那一下也会触发 Toggled，不掐断就和"开关改动写回设置"踢成环。</summary>
    private bool _autoPlaySyncing;

    /// <summary>图文自动播放（共享设置 ImageAutoPlay 的镜像）：关掉后图不再自己往下走，只认手动翻页。</summary>
    private bool _imageAutoAdvance = true;

    /// <summary>图文循环播放（共享设置 ImageLoop 的镜像）：末张放完回到第一张；关掉就停在末张。</summary>
    private bool _imageLoop = true;

    /// <summary>图文那两枚开关的勾是程序摆的（启动回灌）：这一路别写回设置。</summary>
    private bool _imagePlaybackSyncing;
    private bool _cleared;

    /// <summary>这一页正在读文章：清屏那一路要据此决定信息区收不收（文章与清屏都收，别互相点亮）。</summary>
    private bool _articleMode;

    /// <summary>当前倍速（0.1 起、3 封顶）。播放会话级：换台后新源会回到 1x，起播那一拍由 ApplyRate 再补一遍。</summary>
    private double _rate = 1;

    /// <summary>滑杆的值是程序摆的：XAML 载入与回灌都会触发 ValueChanged，别让它反打回播放器。</summary>
    private bool _speedSyncing = true;

    private const double SpeedMin = 0.1;
    private const double SpeedMax = 3;

    /// <summary>
    /// 换档装载带过来的"还该停着"：播放器报 Playing、续播点跳完位之后把画面停回去。
    /// 不带这个，暂停着换清晰度就会自己播起来——用户按了暂停就得还是暂停。
    /// </summary>
    private bool _stayPaused;

    /// <summary>下一发装载是不是"暂停着换的档"（SwitchTo 置位，LoadAsync 认领时清掉）。</summary>
    private bool _pauseNextLoad;

    /// <summary>进真全屏前是不是已经沉浸着（退出全屏要还原成那样，别把程序内全屏一起关了）。</summary>
    private bool _immersiveBeforeFullscreen;

    /// <summary>会话内续播：按播放地址记秒数，切回来时跳回去（关进程即清空，不落盘）。
    /// 总时长另记一份：装载时要用"进度/总时长"换成字节偏移，提前把 seek 落点那块取进内存。
    /// 两张表的键自己设上限（<see cref="SeenCap"/>），看过几百条后由 <see cref="_seenOrder"/> 顺次回收。</summary>
    private readonly Dictionary<string, double> _progress = [];
    private readonly Dictionary<string, double> _duration = [];

    /// <summary>观看进度上报的节流账：当前条、上次发出去的毫秒、上次发包时刻（TickCount64）。</summary>
    private long _lastPlayProgressSentMs;
    private string _lastPlayProgressItemId = string.Empty;
    private long _lastPlayProgressValue = -1;

    /// <summary>
    /// 这一发装载要把画面从第几秒接上（0 = 从零起播）。切档时由 <see cref="SwitchTo"/> 按**新地址**记下续播点，
    /// LoadAsync 开局读进这里；装载路上每个节点都试着跳一次，直到 250ms 那一拍认掉（见 <see cref="SettleResume"/>）。
    /// 之所以要单独留一份：老写法只在 Playing 那一档里跳一次，而"换档重装"这条路的状态事件不一定再走到那儿。
    /// </summary>
    private double _resumeTarget;

    /// <summary>这一跳的期限（TickCount64）：过期没跳到就作废，免得续播表一直被拦着不记账。</summary>
    private long _resumeDeadlineMs;

    /// <summary>
    /// 这一发装载的媒体是不是已经开出来了（MediaOpened 到了）。换档时状态事件是连着来的：
    /// 老流那边排队的一跳可能落到位——没这个标记，那一跳会被当成"跳成了"，而真正的新流还在零秒上。
    /// </summary>
    private bool _resumeMediaOpened;
    private readonly Queue<string> _seenOrder = [];

    // 底部浮动面板：鼠标贴到底缘滑上来，离开面板区域滑下去
    private bool _panelVisible;
    private Storyboard? _panelBoard;

    // ===== 手势层 =====
    /// <summary>拖拽/点击状态：按住视频上下拽，画面跟着指针走；单击暂停，双击点赞。</summary>
    private readonly DispatcherQueueTimer _clickTimer;
    private Point _gestureOrigin;
    private bool _gesturePressed;
    private bool _gestureDragging;
    private bool _gestureMoved;
    private double _gestureOffset;
    private double _gestureReported;
    private double _gestureVelocity;
    private double _gestureLastY;
    private ulong _gestureLastTimestamp;
    private long _gestureLastMoveMs;
    private int _clickCount;
    private const double DragThresholdPx = 6;
    private const double DragHorizontalRatio = 1.2;

    /// <summary>松手前这么多毫秒内还在动，才把那一段速度算作"甩"。</summary>
    private const int FlickWindowMs = 120;

    private const int DoubleClickWindowMs = 300;

    /// <summary>拖拽跟手：按住越过死区后，每一次指针移动都实时把偏移报给宿主。</summary>
    public event EventHandler? DragStarted;
    public event EventHandler<DragDeltaEventArgs>? DragDelta;
    public event EventHandler<DragCompletedEventArgs>? DragCompleted;

    /// <summary>标题区收起时的底部留白，与 VideoInfoControl.xaml 里 Margin 的底边值一致。</summary>
    private const double InfoRestInset = 16;

    /// <summary>
    /// 唤起带：指针进到距底缘这么近才抬面板。宽度取的就是面板收起时那块底距（InfoRestInset），
    /// 再往上就是标题区——判定带压在文字上，鼠标去点标题时面板会弹出来把它顶走。
    /// </summary>
    private const double PanelShowBand = InfoRestInset;

    /// <summary>已经在面板上时上下多留一格余量：在按钮之间斜着挪不至于一闪一隐。</summary>
    private const double PanelHoverSlack = 8;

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

    /// <summary>品牌红常量：点赞/收藏点亮、自己弹幕描边仍吃它。</summary>
    private static readonly Windows.UI.Color DanmakuAccent = Windows.UI.Color.FromArgb(0xFF, 0xFE, 0x2C, 0x55);

    /// <summary>程序主题色画刷：跟 XAML 里 ThemeResource AccentFillColorDefaultBrush 是同一枚，每次取当前档，换主题色即时跟上。</summary>
    private static Brush AppAccentBrush =>
        Microsoft.UI.Xaml.Application.Current?.Resources["AccentFillColorDefaultBrush"] as Brush
        ?? new SolidColorBrush(Microsoft.UI.Colors.DodgerBlue);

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
    private readonly List<DanmakuItem> _danmakuItems = [];

    /// <summary>弹幕列表（XAML 那条 DanmakuListFlyout 的数据源）：打开时铺一版快照——行里的心点没点过，看各自的 Liked。</summary>
    public ObservableCollection<ViewModels.DanmakuRowViewModel> DanmakuListRows { get; } = [];

    /// <summary>
    /// 面板上那枚「清晰度」的界面状态：按钮脸上的当前档 + 菜单那几行。
    /// 显示值一律经它绑出去（x:Bind），代码不往控件上的 TextBlock 写字——用户的规矩。
    /// </summary>
    public ViewModels.QualityPickerViewModel Quality { get; } = new();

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

    /// <summary>
    /// 上一条弹幕落在哪条道上：挑道从它的下一条开始轮（见 <see cref="PickDanmakuLane"/>）。
    /// 不轮的话三条道里永远只有 0 号在干活——"显示区域"改成三行也看不出跟单行有什么区别。
    /// </summary>
    private int _lastDanmakuLane = -1;

    /// <summary>
    /// 自己的弹幕没道可落时先挂这儿（发送那条不能像别人的那样静默丢掉）：PumpDanmaku 每拍来捞，
    /// 等过 6 秒还挤就直接挑最闲的道硬上（见 FlushMineDanmaku）。
    /// </summary>
    private readonly List<DanmakuItem> _danmakuMineWaiting = [];

    /// <summary>已手动上过屏的弹幕 id：时间轴游标万一把它扫到，跳过那一遍别吐重。</summary>
    private readonly HashSet<string> _danmakuPostedIds = [];

    /// <summary>本次运行里自己发出去的弹幕 id：uid 还没记下（服务端应答形状变化/登录态没查成）时也能认出"这条是我发的"。</summary>
    private readonly HashSet<string> _danmakuMineIds = [];

    /// <summary>本会话点过赞的视频 id（界面状态；服务端那份状态只认回执里的 is_digg，不靠这本账）。
    /// 静态：两页轮流上场、四个宿主各一台舞台，同一本账要跨过去——刻度条问"第 i 条赞没赞"也只认这一本。</summary>
    private static readonly HashSet<string> _likedVideos = [];

    /// <summary>点赞在途：一次动作发两发（意图+刷子），双击会把这四发交叉掉，用它在途挡重入。</summary>
    private bool _likeBusy;

    /// <summary>本会话收藏过的视频 id（同上，也是静态一本跨舞台共享）。
    /// 收藏的服务端态没有已实测的字段（写回执那个 collects_flag 两向都是 false，映不出状态），
    /// 所以刻度条那档黄只认这本会话账：跨会话不保留，也不拿没验过的字段名去凑。</summary>
    private static readonly HashSet<string> _collectedVideos = [];

    /// <summary>本会话加入过「稍后再看」的视频 id（静态跨舞台共享）。detail 不带 watch_later_info，
    /// 服务端也没有「单条在不在」的读接口，所以按钮亮不亮只认这本会话账；跨会话不保留。</summary>
    private static readonly HashSet<string> _watchLaterVideos = [];

    /// <summary>本会话收藏过的合集 id。初始态来自 <c>mix/detail</c> 的 <c>status.is_collected</c>，
    /// 写回执成功也跟着改；面板抬头那枚星只认这一本（静态，跨舞台共享）。</summary>
    private static readonly HashSet<string> _collectedMixes = [];

    /// <summary>收藏那枚星的"已收藏"色：抖音的金黄（点赞那枚用 DanmakuAccent 的红）。</summary>
    private static readonly Windows.UI.Color CollectGold = Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xC3, 0x00);

    /// <summary>
    /// 底栏状态图标取消点亮时用的本地值：直接清掉，让 Foreground 回落到 XAML 里那支 ThemeResource
    /// （TextFillColorSecondaryBrush），主题翻档自动跟随。早先是在这里写死 204 白——浅色档下点一下
    /// 就变回白图标、落在浅色底栏上看不清。激活态走程序主题色（<see cref="AppAccentBrush"/>）。
    /// </summary>
    private static Brush LitBarIconBrush => AppAccentBrush;

    /// <summary>评论面板那几行（点评论按钮时现铺；滚到底续页）。</summary>
    public System.Collections.ObjectModel.ObservableCollection<ViewModels.CommentRowViewModel> CommentRows { get; } = [];

    /// <summary>
    /// 右侧面板「合集」页那几行（切到合集页时现铺，滚到底续页）。
    /// 一页 15 集：与 <c>mix/aweme</c> 的页边界对齐（cursor 是"已消费集数"）。
    /// </summary>
    private readonly System.Collections.ObjectModel.ObservableCollection<MixEpisodeRow> _mixRows = [];

    /// <summary>XAML 里那张列表绑它（集合本身会通知增删，不用重建 ItemsSource）。</summary>
    public System.Collections.ObjectModel.ObservableCollection<MixEpisodeRow> MixRows => _mixRows;

    /// <summary>
    /// 评论骨架屏铺几行：**一次铺到超过任何面板高度**（28 行 × 106 ≈ 2968 逻辑像素），多出来的由外面那层
    /// 禁滚宿主裁掉。不按面板高度现算、也不挂 SizeChanged——尺寸一变就改集合会让整屏重建，
    /// 拖窗口时就是频闪（与用户主页那次二分同一条教训，见 HANDOVER §157）。建好之后这本账不再动。
    /// x:Bind 只认控件自己的属性，所以挂在舞台上。
    /// </summary>
    public ObservableCollection<int> CommentSkeletonSlots { get; } = [.. Enumerable.Range(0, 28)];

    /// <summary>合集骨架屏铺几行：36 行 × 76 ≈ 2736，同样一次铺满、交给宿主裁。</summary>
    public ObservableCollection<int> MixSkeletonSlots { get; } = [.. Enumerable.Range(0, 36)];

    /// <summary>评论骨架屏的呼吸表（0.55↔1 / 800ms，与精选页、直播宫格同一拍）。</summary>
    private Storyboard? _commentSkeletonPulse;

    /// <summary>合集骨架屏的呼吸表。</summary>
    private Storyboard? _mixSkeletonPulse;

    private const int MixPageSize = 15;

    /// <summary>每次触发续页时额外多取的分组数（限速下先备货，往回/往下滚不用等）。</summary>
    private const int MixStockPages = 2;

    /// <summary>备货两发之间歇一拍：连打三发同族读请求，给限速留点余量。</summary>
    private const int MixStockGapMs = 120;

    /// <summary>右侧面板的那几页（SelectorBar 上的页签顺序：评论 / 详情 / AI抖音 / 合集）。</summary>
    private enum SidePage
    {
        Comments,
        Detail,
        Ai,
        Mix,
    }

    /// <summary>面板此刻停在哪一页。合集页签会被收起，用它在收起时判断"要不要把面板叫回评论页"。</summary>
    private SidePage _sidePage = SidePage.Comments;

    /// <summary>
    /// 四页各自滚到哪了。换页＝把上一页摘出 <see cref="SidePages"/>，滚动器重新进树会从 0 量起，
    /// 所以离开前记一笔、回来再摆回去（见 <see cref="SaveSideScroll"/> / <see cref="RestoreSideScroll"/>）。
    /// </summary>
    private readonly Dictionary<SidePage, double> _sideScrollOffsets = [];

    /// <summary>
    /// 进沉浸前右侧面板开没开：null＝这次进沉浸还没记过。真全屏是复用沉浸那套，
    /// 进出时这段会连着触发几次 "on"，只在第一次记、退出时消费一次，别被中间那几发覆盖。
    /// </summary>
    private bool? _paneOpenBeforeImmersive;

    /// <summary>进沉浸前右侧面板停在哪一页：退出时原样还原，不把页签拨回评论。</summary>
    private SidePage _sidePageBeforeImmersive = SidePage.Comments;

    /// <summary>
    /// 「AI抖音」页绑的那本账（跟着当前这条视频走，按 aweme id 缓存）。
    /// 换条时由 <c>SwitchItem</c> 换成新那条的账，然后 <see cref="Bindings"/> 重算一遍——
    /// **刻意不做成 DP**：<c>AiWatchPanel</c> 是托管类，WinUI 的 DP 类型表不认它（注册即抛），
    /// 而 x:Bind 对普通属性只要求宿主在变化时喊一声 Update。
    /// </summary>
    private ViewModels.AiWatchPanel? _aiWatch;

    public ViewModels.AiWatchPanel? AiWatch
    {
        get => _aiWatch;
        private set
        {
            if (ReferenceEquals(_aiWatch, value))
            {
                return;
            }

            HookAiWatch(_aiWatch, value);
            _aiWatch = value;
            Bindings.Update();
            RefreshAiPage();
            if (!_tornDown && _sidePage == SidePage.Ai)
            {
                LoadAiWatch();
            }
        }
    }

    /// <summary>流式时把 AI 页滚到底的那台表：只在页签停在 AI 页、且还在流式时跑。</summary>
    private DispatcherQueueTimer? _aiSideScroll;

    /// <summary>正在发的评论点赞（按 cid 挡重入：连点两下别发两发相反的写）。</summary>
    private readonly HashSet<string> _commentLikeBusy = new(StringComparer.Ordinal);

    /// <summary>评论面板此刻装的是哪条视频的评论、续页游标、还有没有下一页、有没有正在取的一发（代次挡老应答）。</summary>
    private string _commentFor = string.Empty;
    private long _commentCursor;
    private bool _commentHasMore;
    private bool _commentLoading;
    private bool _commentSending;
    private int _commentGen;
    private int _commentRowsEpoch;
    private CancellationTokenSource? _commentRequest;

    private void CancelCommentRequest()
    {
        _commentGen++;
        _commentRequest?.Cancel();
        _commentRequest = null;
        _commentLoading = false;
    }

    /// <summary>本舞台最近几条视频的评论快照（离场/换条前收起，回场/换回命中就还原；上限跟着内存三档走）。</summary>
    private readonly Service.CommentSnapshotCache _commentCache = new();

    /// <summary>幕外下一条的评论预取只跑一份；换目标/重取首页就取消，不占快照缓存预算。</summary>
    private CancellationTokenSource? _commentPrefetchCts;
    private string _commentPrefetchFor = string.Empty;

    /// <summary>预取往后挪一点：别和刚起播的视频抢网络/解码。</summary>
    private const int CommentPrefetchDelayMs = 1200;

    /// <summary>触发身份验证那条评论的参数快照——验证通过后用它原样重发（正文/@/图/回复关系都不变）。</summary>
    private sealed record CommentVerifyRetry(
        string Id, string Text, string ReplyId, string ReplyToId,
        CommentDraftImage? Image, ImSticker? Sticker, IReadOnlyList<CommentMentionItem> Mentions);
    private CommentVerifyRetry? _verifyRetry;
    private bool _verifyDialogOpen;

    /// <summary>要置顶的来源评论 cid（分享卡详情/@通知）：列表里找到就移到最上面并打“置顶”标。</summary>
    private string _pinnedCommentId = string.Empty;

    /// <summary>
    /// 这条置顶属于哪条视频。宿主的 Bind 与 x:Bind 落位不同拍：置顶常常写在 ItemId 还是空的时候，
    /// 随后 SwitchItem 换条会把账面清掉——条 id 对上才保留，等条目真落位后重摆一次。
    /// </summary>
    private string _pinnedItemId = string.Empty;

    /// <summary>
    /// 置顶落在二级回复时，已经为哪一枚回复展开过整楼（<c>一级cid:回复cid</c>）。
    /// 页面每落地一页都会重摆置顶，不能每拍都重新拉一遍回复。
    /// </summary>
    private string _pinnedReplyRevealKey = string.Empty;

    /// <summary>来源评论在分享消息里自带的内容：评论接口没回这条时用它兜底，先摆一条普通评论行置顶。</summary>
    private string _pinnedAuthor = string.Empty;
    private string _pinnedText = string.Empty;
    private string _pinnedImageUrl = string.Empty;

    /// <summary>来源评论作者的 sec_uid（105 分享卡正文里的 <c>comment_secuid</c>）：兜底行也要能点头像进主页。</summary>
    private string _pinnedAuthorSecUid = string.Empty;
    private ViewModels.CommentRowViewModel? _pinnedFallbackRow;

    /// <summary>服务端说这条视频一共有多少条评论（-1 = 还没取到）。</summary>
    private int _commentTotal = -1;

    /// <summary>右侧面板「合集」页：装的是哪个合集、续页游标、还有没有下一页、这一发在不在飞。</summary>
    private string _mixPanelFor = string.Empty;
    private long _mixPanelCursor;
    private bool _mixPanelHasMore;
    private bool _mixPanelLoading;

    /// <summary>
    /// 合集向上续页的页首游标（列表最上面那条之前「已消费集数」）；0 = 已经顶到第 1 集。
    /// 与 <see cref="_mixPanelCursor"/> 同一套语义，只是一头一尾：往前往后都插进同一张列表。
    /// </summary>
    private long _mixPanelTopCursor;

    /// <summary>合集播放数那一段文案（「8731.8万次播放」）；空串＝没取到/不摆。</summary>
    private string _mixPanelPlayText = string.Empty;

    /// <summary>按 mix_id 记住播放数文案：同一合集来回进出不必重打 mix/detail（11KB 一发）。
    /// 这一发同时读收藏态（<c>status.is_collected</c>），所以有这条缓存也就意味着认识这本合集的收藏态。</summary>
    private readonly Dictionary<string, string> _mixPlayTextCache = new(StringComparer.Ordinal);

    /// <summary>这一本合集取回第一页后还要不要滚到「播放中」那一行（按集号定位时置一次，滚完清掉）。</summary>
    private bool _mixScrollToCurrent;

    /// <summary>正在续取"更多回复"的评论行（按一级 cid 挡重入）。</summary>
    private readonly HashSet<string> _replyMoreLoading = new(StringComparer.Ordinal);

    /// <summary>当前输入框是回复哪条评论/回复：root 是一级评论，replyTo 是被点的那条（可为 null）。</summary>
    private ViewModels.CommentRowViewModel? _replyRootRow;
    private ViewModels.CommentReplyRowViewModel? _replyToReply;
    private string _replyToName = string.Empty;
    private string _replyToText = string.Empty;

    /// <summary>本输入框里由 @ 面板选过的人；发送时按正文里的 "@昵称" 重新定位并生成 text_extra。</summary>
    private readonly List<CommentMentionDraft> _commentMentions = [];
    private int _mentionInsertStart = -1;
    private int _mentionInsertEnd = -1;
    private string _mentionUsersFor = string.Empty;
    private readonly ObservableCollection<ViewModels.CommentMentionCandidate> _mentionUsersCache = [];
    private long _mentionUsersCursor;
    private bool _mentionUsersHasMore;
    private bool _mentionUsersLoading;
    private long _mentionUsersLoadedAtMs;
    private const int MentionUsersPageSize = 60;
    private int _mentionLoadGen;
    private CancellationTokenSource? _mentionLoadCts;
    private DispatcherQueueTimer? _mentionSearchTimer;
    private CancellationTokenSource? _mentionSearchCts;
    private int _mentionSearchGen;
    private string _mentionSearchQuery = string.Empty;

    private sealed record CommentMentionDraft(string Name, string Uid, string SecUid);

    /// <summary>指针下正指着的那条（指着就按住不动），以及它被冻住时的左沿。</summary>
    private DanmakuRun? _hoverRun;
    private double _hoverX;

    /// <summary>弹幕动作面板开着没（开着的时候点住的那条一直停着，指针划过也不换）。</summary>
    private bool _danmakuFlyoutOpen;

    // ===== 装载看门狗 =====
    /// <summary>装载中（逻辑状态，看门狗与揭幕都看它）。注意它不等于"圈在屏幕上"。</summary>
    private bool _loading;

    /// <summary>圈真的显示出来了没：亮灯延后到 LoadingRingDelayMs，短装载不闪圈。</summary>
    private bool _loadingRingShown;

    /// <summary>延迟亮圈的一次性计时器。</summary>
    private DispatcherQueueTimer? _loadingRingDelay;

    /// <summary>
    /// 装载超过这么久才亮圈。换台/换档常在 1s 内完成，这时闪一圈再收反而比直接切画面更像卡住；
    /// 真等久了才需要告诉用户"在装"。
    /// </summary>
    private const int LoadingRingDelayMs = 1_000;

    /// <summary>这一轮加载是什么时候亮的（TickCount64）。</summary>
    private long _loadSinceMs;

    /// <summary>看门狗拍数（1 秒一拍）。</summary>
    private int _loadTicks;

    /// <summary>上一拍看到的播放位置：位置不往前走 + 网络不进货，才叫真卡住。</summary>
    private double _loadLastPos = -1;

    /// <summary>上一拍的 mpv 前向缓存时长：mpv 自取流时 NetTrace 永远安静，缓存还在长才算“活着”。</summary>
    private double _loadLastCache = -1;

    /// <summary>
    /// 下一发装载是否必须真重开（右键重载 / 看门狗自动重开 / 硬解热切换）。
    /// mpv 的同 URL 暖槽复用只服务「回滑到刚放过的上一条」，不能把用户点名的重开吞掉。
    /// </summary>
    private bool _forceReloadNext;

    /// <summary>这一轮已经自动重开过几次（每次新的装载清零）。</summary>
    private int _loadRetries;

    /// <summary>这一轮已经放弃等待、把话摆到界面上了（只摆一次）。</summary>
    private bool _loadGaveUp;

    /// <summary>这一次 ReloadCurrent 是看门狗自己发起的（不是用户点的）。</summary>
    private bool _loadAutoRetry;

    /// <summary>看门狗：加载圈亮着时每秒看一次现场，卡住就自动重开一次。</summary>
    private DispatcherQueueTimer? _loadWatch;

    /// <summary>多久才算"该看一眼了"：30 秒还没播起来，一定不是正常起播该有的时长。</summary>
    private const int LoadStallMs = 30_000;

    /// <summary>"网络安静"的判定窗口：这么久没进过一个块、也没有在飞的请求。</summary>
    private const int NetQuietMs = 10_000;

    /// <summary>一句话提示的计时器（加入稍后再看的结果、小窗切换都走它）。</summary>
    private readonly DispatcherQueueTimer _toastTimer;

    // ===== 评论区的资料卡（悬停在头像/昵称上）=====
    /// <summary>
    /// 悬停多久才弹：<b>1 秒</b>（用户口径——扫过评论列表、顺手划过名字都不弹）。
    /// 挪到同一行另一枚入口（头像 ↔ 昵称）算另一次悬停，从头计时；卡已经开着时只换锚点，不重弹。
    /// </summary>
    private const int UserCardOpenDelayMs = 1000;

    /// <summary>离开后多久收：260ms，与直播聊天那张卡同一档（LiveRoomPage.CardCloseDelayMs）。</summary>
    private const int UserCardCloseDelayMs = 260;

    /// <summary>悬停卡的开关表：停满 <see cref="UserCardOpenDelayMs"/> 才弹、离开 <see cref="UserCardCloseDelayMs"/> 才收。</summary>
    private readonly DispatcherQueueTimer _userCardOpenTimer;
    private readonly DispatcherQueueTimer _userCardCloseTimer;

    /// <summary>弹在评论卡边上的那张资料卡（内容每次悬停现做，见 <see cref="ShowUserCard"/>）。</summary>
    private Flyout? _userCard;

    /// <summary>
    /// 弹层的锚：这一行所属的那张一级评论卡（不是名字/头像本身）。
    /// 锚在整张卡上、落点取卡宽一半，卡片才相对评论区居中——头像与昵称只是另一枚可悬停元素，不再各弹一处。
    /// </summary>
    private FrameworkElement? _userCardCard;

    /// <summary>真正悬停的那枚元素（头像 / 昵称）：只用来定纵向位置——卡片就落在它上方，不随整栋楼的高度跑远。</summary>
    private FrameworkElement? _userCardHovered;

    private string _userCardSecUid = string.Empty;
    private string _userCardName = string.Empty;
    private ImageSource? _userCardAvatar;

    /// <summary>这一发资料请求的取消源：收起 / 换人 / 离场都把它掐掉。</summary>
    private CancellationTokenSource _userCardCts = new();

    /// <summary>卡片代数：收起时 +1，回来晚了的资料对不上号就不往卡上填。</summary>
    private int _userCardVersion;

    /// <summary>换页滑入那一段的临时裁剪表（跑完就把 <c>SidePages.Clip</c> 摘掉，不常挂）。</summary>
    private readonly DispatcherQueueTimer _sideClipTimer;

    /// <summary>音量条的自动收表（鼠标移开后 350ms）。</summary>
    private readonly DispatcherQueueTimer _volumeHoverTimer;

    /// <summary>点静音之前是多少（只活这一次运行；临时状态不落盘）。</summary>
    private int _volumeBeforeMute = 100;

    /// <summary>滚一格音量走多少（与播放页 Shift +/− 的 <c>VolumeStep</c> 同档：5）。</summary>
    private const int VolumeWheelStep = 5;

    // ===== 收藏夹悬浮面板 =====
    /// <summary>收藏按钮悬停出来的收藏夹面板（复选框只改状态，关面板后才写）。</summary>
    private readonly CollectFlyoutContent _collectContent;
    private readonly Flyout _collectFlyout;
    private readonly DispatcherQueueTimer _collectHoverTimer;
    private readonly DispatcherQueueTimer _collectOpenTimer;
    private readonly DispatcherQueueTimer _collectFlushTimer;

    /// <summary>悬停多久才出收藏面板（用户 10-31 定为 1 秒：滑过按钮不弹，停住才开）。</summary>
    private const int CollectOpenDelayMs = 1000;

    /// <summary>收藏写入串行：默认收藏与"加入收藏夹"不要交叉发（视频收藏有滞后一拍，交叉会互相刷）。</summary>
    private readonly SemaphoreSlim _collectWriteGate = new(1, 1);

    private bool _collectPointerInButton;
    private bool _collectPointerInFlyout;
    private string _collectFlyoutVideoId = string.Empty;
    private string _collectClosingVideoId = string.Empty;

    /// <summary>程序化收面板（换条/切台）时先把勾选定住：Closed 万一来得晚，也不能读成下一轮已重置的空选择。</summary>
    private IReadOnlyList<CollectFolder>? _collectClosingSnapshot;
    private IReadOnlyList<CollectFolder> _collectFolderCache = [];

    /// <summary>面板关掉后攒下的写入（按视频排队）；350ms 防抖到点后逐条落。</summary>
    private readonly List<CollectWrite> _collectWrites = [];

    private sealed record CollectWrite(string VideoId, IReadOnlyList<CollectFolder> Folders);

    /// <summary>读夹代次：切视频/重试时让上一发的慢应答作废。</summary>
    private int _collectLoadGen;

    // ===== 小窗模式 =====
    /// <summary>这条舞台开着的小窗（我们自己开的那一个）。</summary>
    private MiniPlayerWindow? _miniWindow;

    public MfStageControl()
    {
        InitializeComponent();

        lock (LiveStages)
        {
            LiveStages.Add(new WeakReference<MfStageControl>(this));
        }

        // XAML 里滑杆那发初值 ValueChanged 到此为止：之后的值一律由 ApplyRate 摆
        _speedSyncing = false;
        _ui = DispatcherQueue;
        CommentRows.CollectionChanged += OnCommentRowsChanged;
        CommentList.SizeChanged += OnCommentViewportChanged;
        CommentScroll.SizeChanged += OnCommentViewportChanged;

        // 换页滑入那一小段挂的临时裁剪：跑完就摘。**不常挂、更不挂 SizeChanged**——每帧换一枚
        // RectangleGeometry 是拖窗口频闪的老病根（用户主页那次二分，见 HANDOVER §157）。
        _sideClipTimer = _ui.CreateTimer();
        _sideClipTimer.Interval = TimeSpan.FromMilliseconds(300);
        _sideClipTimer.IsRepeating = false;
        _sideClipTimer.Tick += (_, _) => SidePages.Clip = null;
        SidePageEnter.Completed += OnSidePageEnterCompleted;

        // 四页里只留评论页挂在 SidePages 上（其余三页 XAML 里是先铺好的，这里先摘掉，首帧不演动画）。
        // 之后换页＝换 Children + 手摆一发滑入（SidePageEnter），见 ShowSidePage。
        ShowSidePage(CommentsPage, _sidePage, animate: false);

        // 先关掉「没会话时把音量写给 MF」那条：舞台在第一次真正装载前还没有 mpv 会话，
        // 候场静音若写 Mf.Volume=0 会把整个应用的音频会话压到 0（前台刚起播的 mpv 一起没声）。
        _player.MfVolumeAllowed = false;

        MfLog.Open();

        // 设置页改超分/解码显卡要立即生效：不能等本页 Loaded——缓存页切到设置页
        // 期间是 Unloaded 的，原先 Loaded 订阅会被解掉，改动就落不下来（实测：
        // settings.json 已变但运行中的播放器从没收到 SetSuperResolution / 重开）。
        AppSettings().PropertyChanged += OnSoundSettingsChanged;

        // 启动时先按设置定一次模式（XAML 装载期间就要有正确状态）；
        // 运行期改开关由 ApplyDecodingMode 负责热切换。
        _player.SetMode(!AppSettings().UseHardwareDecoding);
        // 超分只挂主舞台；预览卡/直播的门面不调这一句。
        _player.EnableStageVideoSuperResolution();
        _player.SetVideoSuperResolution(AppSettings().VideoSuperResolution);
        _player.SetVideoSuperResolutionScale(AppSettings().VideoSuperResolutionScale);

        // 播放核现在就建：MediaPlayerElement 不等任何初始化回调，组合它自己管
        Video.SetMediaPlayer(_player.Mf);
        Video.Loaded += (_, _) => MfLog.Write($"app: 舞台 Loaded {Video.ActualWidth:F0}x{Video.ActualHeight:F0}");

        // mpv 零拷贝档的出画口：只挂不建，尺寸/会话到位时才建 ANGLE 上下文
        _player.AttachAngleSink(StageFrame);
        ApplyAutoCropSetting();

        // 统一音量的总闸那三枚（总开关/总音量/视频副开关）变了要重算播放器音量；
        // 挂/解随本控件 Loaded/Unloaded 成对走——页面实例不常驻，别给设置 VM 拉常驻引用
        Loaded += (_, _) =>
        {
            // 切页签回来只是把软帧出口接回；模式没变就不必重开正在播的流
            ApplyDecodingMode(reloadOnChange: false);
            // 设置页里可能改过解码显卡：回台时补一次，换了显卡才重开当前流。
            ApplyDecodeGpu();
            ApplyAutoCropSetting();
            // 停在别的页面时改过清晰度/退让方向：回来按当下的设置与档位表重认一次
            // （与正在放的是同一档就不动，不会白重装）
            ApplyQuality();
            // 设置页/预设里改过超分档再回来：订阅刚接上，补按当下设置重挂一次
            _player.SetVideoSuperResolution(_standby
                ? VideoSuperResolutions.OffTag
                : AppSettings().VideoSuperResolution);
            _player.SetVideoSuperResolutionScale(AppSettings().VideoSuperResolutionScale);
        };
        Unloaded += (_, _) =>
        {
            // 订阅保留（构造时挂上）：设置页改动要能实时落到后台的舞台上。
            _player.AttachAngleSink(null);
        };

        // 评论被要求身份验证：决策头原文从后台线程抛上来，封送回 UI 弹六格验证窗。
        // 随 Loaded/Unloaded 成对挂解（推荐页是缓存页，切走再回来会重建订阅）；
        // 热切换取数后端时还要把订阅改挂到新门面上（OnBackendFeedChanged）。
        Loaded += (_, _) =>
        {
            WireCommentVerifyRequired();
            Douyin.FeedChanged += OnBackendFeedChanged;
        };
        Unloaded += (_, _) =>
        {
            Douyin.FeedChanged -= OnBackendFeedChanged;
            UnwireCommentVerifyRequired();
        };

        // 两个后端的媒体事件都由门面统一转回 UI 线程再碰 XAML
        _player.Opened += () => _ui.TryEnqueue(OnMediaOpened);
        _player.Failed += detail => _ui.TryEnqueue(() => OnError(detail));
        _player.Ended += () => _ui.TryEnqueue(OnEndReached);
        _player.StateChanged += () => _ui.TryEnqueue(OnPlaybackState);

        // BGM：整首循环（图文帖可能比一首歌长），失败只记一行——图上不该为此弹任何东西
        _bgm.IsLoopingEnabled = true;
        // 图文 BGM 是一枚独立的 MediaPlayer，但它只是视频的配乐，不该在操作中心
        // 单独占一张媒体卡片（实测那张"未知应用 + 源码路径"的裸卡片就是它注册的）。
        // 关掉它的自动 SMTC 联动；主舞台 Mf 由 SystemMediaSession 接管，不受影响。
        try
        {
            _bgm.CommandManager.IsEnabled = false;
            _bgm.SystemMediaTransportControls.IsEnabled = false;
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 关 BGM SMTC 抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
        _bgm.PlaybackSession.PlaybackStateChanged += (s, _) => MfLog.Write($"app: 图文 BGM 状态 {s.PlaybackState}");
        _bgm.Volume = Math.Clamp(Volume, 0, 100) / 100.0 * AppSettings().VideoOutFactor;   // 总闸（总开关×总音量×视频副开关）乘在里面，详见 ApplyVolume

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

        // 弹幕层是 Canvas，默认不裁子元素：每条弹幕都从右边界外进场（PushDanmaku 把起点摆到
        // DanmakuLayer.ActualWidth），没进场那一截会画到舞台之外。右侧 SplitView 的 Pane 是透明的，
        // 那一截就直接落在面板上（用户 2026-11-06 截图："弹幕错误的出现在右侧面板上"）。
        // 给这枚 Canvas 装矩形 Clip，与 UpdateVideoHostClip 同一口径；尺寸变了就地改同一枚。
        DanmakuLayer.SizeChanged += (_, _) => UpdateDanmakuClip();
        UpdateDanmakuClip();

        // 可用区尺寸变了：先裁 VideoHost 防溢，再决定视频元素动不动。
        // 量尺结论：拖拽缩放时应用代码自占 0ms、帧率却只有 20~40——大头在"视频面逐帧重配"这类帧成本上，
        // 所以骤发期间冻结视频元素，停下 220ms 由合拍器落一次最终位置。
        _layoutSettle = _ui.CreateTimer();
        _layoutSettle.Interval = TimeSpan.FromMilliseconds(220);
        _layoutSettle.IsRepeating = false;
        _layoutSettle.Tick += (_, _) => LayoutVideo();
        VideoHost.SizeChanged += (_, _) => OnHostResized();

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

        // 使用账本：每秒一拍，按实际播放状态累计（见 AccumulateWatchTime）
        _watch = _ui.CreateTimer();
        _watch.Interval = TimeSpan.FromSeconds(1);
        _watch.Tick += (_, _) => AccumulateWatchTime();
        _watch.Start();

        // 装载看门狗：只在加载圈亮着时跑（SetLoading 里起停）。
        // 它存在的理由是一条一直查不动的现场问题：加载圈转着，任务管理器却没有网络。
        // 那一行日志把"播放器状态 / 取流账 / 流位置"三样摆在一起，是停摆还是解码饿死一眼就分得开；
        // 顺带在彻底没动静时自动重开一次——重开走的是新连接，停摆的那条就此丢掉。
        _loadWatch = _ui.CreateTimer();
        _loadWatch.Interval = TimeSpan.FromSeconds(1);
        _loadWatch.Tick += (_, _) => OnLoadWatchTick();

        // 弹幕的运动不在这儿起表：每条弹幕上屏时自己带一条合成器动画（见 PushDanmaku），
        // 暂停/拖拽/倍速靠 SyncDanmakuMotion 与 SeekDanmaku 对回去。

        // 一句话提示：2.5 秒后自己收（收＝Opacity 归 0，渐隐交给 OpacityTransition；不切 Visibility，
        // 切了过渡会被砍掉）
        _toastTimer = _ui.CreateTimer();
        _toastTimer.Interval = TimeSpan.FromMilliseconds(2500);
        _toastTimer.IsRepeating = false;
        _toastTimer.Tick += (_, _) =>
        {
            StageToast.Opacity = 0;
            StageToastRing.IsActive = false;
        };

        // 右侧「AI抖音」页：换条时换成那条视频的账（见 SwitchItem / AiWatch DP），
        // 流式增长时靠下面这台表把视口跟到底，只在页签停在 AI 页且还在流式时跑
        _aiSideScroll = _ui.CreateTimer();
        _aiSideScroll.Interval = TimeSpan.FromMilliseconds(150);
        _aiSideScroll.IsRepeating = true;
        _aiSideScroll.Tick += (_, _) => OnAiSideScrollTick();

        // 页签的初始形状：合集那枚跟着当前条走（XAML 里先收着，MixId 一到就摆出来）
        RefreshMixTab();

        // 评论区的资料卡：悬停头像/昵称满 UserCardOpenDelayMs 才弹，离开 260ms 才收——扫过去与来回挪都不闪
        _userCardOpenTimer = _ui.CreateTimer();
        _userCardOpenTimer.Interval = TimeSpan.FromMilliseconds(UserCardOpenDelayMs);
        _userCardOpenTimer.IsRepeating = false;
        _userCardOpenTimer.Tick += (_, _) => ShowUserCard();

        // 资料卡开着的时候滚轮不再换台（卡面自己那条见 ShowUserCard：弹层是独立弹出树，冒不到这一层）
        Root.PointerWheelChanged += OnStageWheelWithUserCard;

        _userCardCloseTimer = _ui.CreateTimer();
        _userCardCloseTimer.Interval = TimeSpan.FromMilliseconds(UserCardCloseDelayMs);
        _userCardCloseTimer.IsRepeating = false;
        _userCardCloseTimer.Tick += (_, _) => HideUserCard();

        // 音量条：鼠标离开图标/条之后 350ms 才收——这段空档够你从图标挪到条上
        _volumeHoverTimer = _ui.CreateTimer();
        _volumeHoverTimer.Interval = TimeSpan.FromMilliseconds(350);
        _volumeHoverTimer.IsRepeating = false;
        _volumeHoverTimer.Tick += (_, _) => VolumeFlyout.Hide();

        // 收藏夹面板：和音量条同一套悬停手感（Transient 不抢焦点，收面板交给悬停表）。
        _collectContent = new CollectFlyoutContent();
        _collectContent.RetryRequested += (_, _) => _ = LoadCollectFoldersAsync(force: true);
        _collectContent.CreateRequested += OnCollectFolderCreateRequested;
        _collectContent.PointerEntered += OnCollectFlyoutPointerEntered;
        _collectContent.PointerExited += OnCollectFlyoutPointerExited;
        _collectFlyout = new Flyout
        {
            Content = _collectContent,
            Placement = FlyoutPlacementMode.Left,
        };
        _collectFlyout.Opened += (_, e) => App.ApplyFlyoutTheme(_collectFlyout, e);   // 代码造的弹层同样不跟主窗主题翻（方法组转委托会在 sender 的可空性上报警，故用 lambda）
        _collectFlyout.Closed += OnCollectFlyoutClosed;

        _collectHoverTimer = _ui.CreateTimer();
        _collectHoverTimer.Interval = TimeSpan.FromMilliseconds(300);
        _collectHoverTimer.IsRepeating = false;
        _collectHoverTimer.Tick += (_, _) =>
        {
            if (!_collectPointerInButton && !_collectPointerInFlyout)
            {
                _collectFlyout.Hide();
            }
        };

        // 悬停 1 秒才出面板：指针还在按钮上才开（中途滑走就作废）。
        _collectOpenTimer = _ui.CreateTimer();
        _collectOpenTimer.Interval = TimeSpan.FromMilliseconds(CollectOpenDelayMs);
        _collectOpenTimer.IsRepeating = false;
        _collectOpenTimer.Tick += (_, _) =>
        {
            if (_collectPointerInButton)
            {
                ShowCollectFlyout();
            }
        };

        _collectFlushTimer = _ui.CreateTimer();
        _collectFlushTimer.Interval = TimeSpan.FromMilliseconds(350);
        _collectFlushTimer.IsRepeating = false;
        _collectFlushTimer.Tick += (_, _) => _ = FlushPendingCollectWritesAsync();

        // 作者行“图文”胶囊右侧的上一张/下一张：舞台负责真正翻页。
        Info.ImageStepRequested += (_, direction) => NavigateImage(direction);

        // 合集那一条：直接把右侧面板切到「合集」页——面板就在本控件里，不用惊动宿主。
        Info.MixOpenRequested += (_, _) => OpenMixPanel();

        // 标题里的 #话题：与作者头像/音频块同一个口径，本控件不导航——搜索框与搜索历史都在外壳手上，
        // 交给它把词填进顶栏再走那条搜索路（见 MainWindow.SearchFromShell）。
        Info.TopicSearchRequested += (_, topic) => (App.Shell as MainWindow)?.SearchFromShell(topic);

        // 标题里的 @提及：与评论区点头像同一个出口——都是"开这个人的主页"，宿主那几页接的是同一条路。
        // 作者头像不走这里（它开的是作者作品栏），所以别混进 AuthorOpenRequested。
        Info.MentionOpenRequested += (_, e) =>
            CommentUserOpenRequested?.Invoke(this, new AuthorOpenEventArgs(e.SecUid, e.Nickname));

        // 作者行那颗 @昵称：与右侧头像同一个出口（OpenAuthor 认 sec_uid、缺了弹一句）。
        Info.AuthorNameTapped += (_, _) => OpenAuthor();

        // 右侧「详情」页标题里的 #话题走同一条路（两个地方的解析与配色都在 TopicText 里）
        DetailPage.TopicSearchRequested += (_, topic) => (App.Shell as MainWindow)?.SearchFromShell(topic);

        // 图文自动切换的表：每落到一张静态图上起一发，翻页/换帖/拆台都会重摆或停掉
        _imageDwell = _ui.CreateTimer();
        _imageDwell.Interval = TimeSpan.FromMilliseconds(ImageDwellMilliseconds);
        _imageDwell.IsRepeating = false;
        _imageDwell.Tick += (_, _) => OnImageCycleDue();
        _imagePlaybackTimersReady = true;

        // 交回宿主换条之后的观察窗：宿主没有下一条可换（单条的分享页、列表见底）就没人接，
        // 这一帖会永远停在尾帧。窗口一到还是原来这一条、同一页，就按「循环播放」自己续。
        _imageHandoff = _ui.CreateTimer();
        _imageHandoff.Interval = TimeSpan.FromMilliseconds(HandoffGraceMilliseconds);
        _imageHandoff.IsRepeating = false;
        _imageHandoff.Tick += (_, _) => OnImageHandoffDue();

        // 实况片的片内进度：只跟 LiveVideo 的播放器走（与主播放器的 250ms 那拍无关），
        // 实况收起/播不出即停表。拖拽中不刷，免得和手指抢位置
        _liveProgress = _ui.CreateTimer();
        _liveProgress.Interval = TimeSpan.FromMilliseconds(100);
        _liveProgress.Tick += (_, _) =>
        {
            // 临时探针（查"动图播完不推进"）：表有没有在跑、播放器推没推进
            if (++_liveProbeTicks % 20 == 0)
            {
                MfLog.Write($"app: 实况探针 表在跑 torn={_tornDown} 拖={_liveSeeking} 播放器={_liveCore is not null} 在台={LiveVideo.Visibility} pos={_liveCore?.PlaybackSession.Position.TotalSeconds:F2} state={_liveCore?.PlaybackSession.PlaybackState}");
            }

            RefreshLiveProgress();
        };

        // 沉浸态是跨控件共享的：外壳去收顶栏/藏侧边栏，舞台这颗按钮换个意思（图标点亮）。
        // 静态事件必须成对退订，否则拆掉的页面会被事件表留住
        Chrome.ImmersiveChanged += OnImmersiveChanged;

        // 一条视频一个页面：页面被换掉就该把播放源松掉，不留给 GC 拖
        Unloaded += (_, _) => Teardown();

        // 页面又挂回来（推荐页是缓存页，切走再回来不重建控件）：把拆掉的架子重新架上并重装当前这条
        Loaded += (_, _) => Rearm();

        // 上场时要对一次评论面板顶距：控件可能是在沉浸态里新造的，那发事件它没赶上
        Loaded += (_, _) => ApplyCommentPanelTopInset();

        // Slider 模板里的 Thumb 会把指针事件标记为已处理，XAML 上挂的 Pointer* 收不到——拖完松手不 seek 就栽在这
        ProgressSlider.AddHandler(PointerPressedEvent, new PointerEventHandler(OnProgressPressed), true);
        ProgressSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnProgressReleased), true);
        ProgressSlider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnProgressCaptureLost), true);
        ProgressSlider.ThumbToolTipValueConverter = new SecondsToolTipConverter();

        // 进度条帧预览：Thumb 会把 Pointer* 标成已处理，和上面按下/松开一样用 handledEventsToo
        ProgressSlider.AddHandler(PointerEnteredEvent, new PointerEventHandler(OnProgressPointerEntered), true);
        ProgressSlider.AddHandler(PointerMovedEvent, new PointerEventHandler(OnProgressPointerMoved), true);
        ProgressSlider.AddHandler(PointerExitedEvent, new PointerEventHandler(OnProgressPointerExited), true);

        // 弹幕设置那四条滑块的气泡：显示的就是标题右边那个值（"适中"/"两行"/"78%"），不是滑块原始值 0/1/2
        DanmakuOpacitySlider.ThumbToolTipValueConverter = new DanmakuStepToolTipConverter(static v => v + "%");
        DanmakuAreaSlider.ThumbToolTipValueConverter = new DanmakuStepToolTipConverter(RowsStepText);
        DanmakuFontSlider.ThumbToolTipValueConverter = new DanmakuStepToolTipConverter(FontStepText);
        DanmakuSpeedSlider.ThumbToolTipValueConverter = new DanmakuStepToolTipConverter(SpeedStepText);

        // 用 Root.PointerMoved 判断鼠标 Y 坐标：在底部区域内→面板滑上来，离开→滑下去
        Root.AddHandler(PointerMovedEvent, new PointerEventHandler(OnRootPointerMoved), true);

        // 弹幕交互：层的留白不吃鼠标（Canvas 没有 Background），所以"指针下是哪条"得在 Root 这一层自己算
        Root.AddHandler(PointerMovedEvent, new PointerEventHandler(OnDanmakuPointerMoved), true);
        Root.AddHandler(PointerExitedEvent, new PointerEventHandler(OnDanmakuPointerExited), true);
        Root.AddHandler(TappedEvent, new TappedEventHandler(OnDanmakuTapped), true);

        // 初始隐藏面板：把面板推到屏底以下（+16 是底部 margin）
        PanelTransform.Y = (ControlPanel.ActualHeight > 0 ? ControlPanel.ActualHeight : 60) + 16;
        ControlPanel.Opacity = 0;

        // 面板窄到一行放不下时，右边那组从右往左收进「更多」（图文两枚开关的显隐也走这里重算）
        ControlPanel.SizeChanged += (_, _) => UpdateBarOverflow();

        // 收尾对齐一次连播开关：依赖属性可能比开关先到位（见 SyncAutoPlayToggle）。
        // 连播真值始终以共享设置为准，舞台里的 _autoPlay 只是镜像；DP 的 TwoWay
        // 绑定在部分宿主页（尤其缓存过的 VideoPage）可能只拿到默认 false。
        SyncAutoPlayFromSettings();

        // 图文那两枚开关同理：真值在共享设置里，控件这边只是镜像，勾由程序摆一次
        _imageAutoAdvance = AppSettings().ImageAutoPlay;
        _imageLoop = AppSettings().ImageLoop;
        SyncImagePlaybackToggles();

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

        // 清晰度：菜单与按钮脸先铺一次（依赖属性可能比树先到位，真值到齐时 OnSourceChanged/OnQualitySettingChanged 还会再来一遍）
        SyncQualityMenu();

        // 那枚点每次翻开菜单前再对一遍：RadioMenuFlyoutItem 的圆点是打开这一下才渲染的，
        // 摆早了（或在菜单关着时改的）它不一定认账——与倍速同一路，这里多给一道保险。
        QualityButton.Flyout.Opening += (_, _) => SyncQualityMenu();

        // 手势层：拖拽换台、单击暂停、双击点赞
        _clickTimer = _ui.CreateTimer();
        _clickTimer.Interval = TimeSpan.FromMilliseconds(DoubleClickWindowMs);
        _clickTimer.IsRepeating = false;
        _clickTimer.Tick += (_, _) => FlushClick();

        GestureLayer.AddHandler(PointerPressedEvent, new PointerEventHandler(OnGesturePressed), true);
        GestureLayer.AddHandler(PointerMovedEvent, new PointerEventHandler(OnGestureMoved), true);
        GestureLayer.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnGestureReleased), true);
        GestureLayer.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnGestureCaptureLost), true);
        GestureLayer.PointerWheelChanged += OnGestureWheel;
    }

    /// <summary>幕外候场中（见 <see cref="Standby"/>）。</summary>
    private bool _standby;

    /// <summary>因为内存压力被推迟的装载地址：上台那一拍补装（见 <see cref="Load"/>）。</summary>
    private string _pendingLoad = string.Empty;

    /// <summary>候场阶段已经发过预载的地址：同一 URL 的重复 Load 直接忽略，别重复盖幕/打 loading。</summary>
    private string _preloadUrl = string.Empty;

    /// <summary>
    /// 候场这条能不能开解码管线。默认可以；<c>WDY_MEM_STANDBY=0</c> 强制不预载（做对照用）。
    /// 省内存档（low，<see cref="Service.MemoryHost.SinglePipeline"/>）不预载：换台用黑幕；
    /// 均衡/宽松档保留候场首帧（高水位也保留），只有严重档才停，避免把进程推爆。
    /// </summary>
    private static bool PreloadAllowed()
    {
        // 设置页关掉就一律不预载（那是用户明确的取舍）
        if (!Service.MemoryHost.StandbyPreload)
        {
            return false;
        }

        if (string.Equals(Environment.GetEnvironmentVariable("WDY_MEM_STANDBY"), "0", StringComparison.Ordinal))
        {
            return false;
        }

        // 省内存档（low）只留一条管线：换台直接用黑幕遮装载。
        // 均衡/宽松档按用户要求保留候场首帧，只有到了严重档才停——否则高水位下
        // 永远不预载，换过去就必然是黑屏（这正是之前看到的现象）。
        if (Service.MemoryHost.SinglePipeline)
        {
            return false;
        }

        return !MemoryGovernor.Severe;
    }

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

            // 候场/退场：先把这一条看到哪儿补齐再暂停（进候场后播放位置就随新台走了）。
            if (value)
            {
                ReportPlayProgress(ItemId, force: true);
            }

            var trace = StageSwitchTrace.Current;
            int sink = StageFrame?.TraceSinkId ?? 0;
            trace?.SetStageRole(sink, value);
            using var measured = trace?.Measure("stage.handoff", sink,
                data: $"{ (value ? "standby=1" : "standby=0") } player={StageFrame?.NativeTraceId ?? 0}") ?? default;
            // 候场身份变了：上一轮预载地址不能继续参与幂等，否则上台时真正的 Load 会被误吞。
            _preloadUrl = string.Empty;
            _standby = value;
            // 超分只给台上那条会话：候场/后台槽不挂，避免多枚 mpv 同时跑 VSR/FSR。
            // 上台那一拍再从设置恢复；设置页在候场期间改动也走同一口径。
            _player.SetVideoSuperResolution(value
                ? VideoSuperResolutions.OffTag
                : AppSettings().VideoSuperResolution);
            _player.SetAudioEnabled(!value);
            ApplyVolume();

            // 候场页不要在后台跑 mpv render：它会在新文件首帧没到时把 UI 线程卡住，
            // 前台那条跟着 1~2 秒不出画。上台那一拍由本 setter 打开并补一次重画。
            if (StageFrame is not null)
            {
                StageFrame.RenderEnabled = !value;
            }
            if (_standby)
            {
                _imageDwell.Stop();   // 幕外那页别再自动翻图
                _bgm.Pause();         // 幕外那页的 BGM 也停（静音不够：整首还在空转）
                // 退场先让出 SMTC 卡片再暂停：否则「旧暂停 + 新播放」会同时挂两张卡，
                // 按键可能落到旧卡上（表现为按一下切到第二个卡片）。候场视频照常暂停。
                SystemMediaSession.Yield(_player);
                if (_player.Software)
                {
                    // mpv 是意图式暂停：装载还在路上也要先把意图改成“停”，
                    // 否则它会在滑走之后自己播起来（文件落地时按前台意图起播）。
                    _player.Pause();
                }
                else if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
                {
                    _player.Pause();
                }
                // native 档：幕外页释放解码管线（D3D11VA 池 + 线程 + 音频），只留
                // swapchain 上的末帧——滑走那一瞬仍有画面，稳态只剩台上一份 full 池。
                _player.SetStageStandby(true);
            }
            else
            {
                _player.SetStageStandby(false);
                // 上台这条可能是提前建好的（那期间用户改过设置）：四项弹幕设置按当下的共享设置再对齐一次。
                // 值没变就写不进去（ObservableProperty 相等不触发），所以不会凭空多落一次盘。
                LoadDanmakuSettings();

                // 有 _pendingLoad 时先别 Play 旧源：旧源可能已经在播完后停在尾帧，
                // 先 Play 会进入假 Playing；让下面的 Load(pending) 按新源起播。
                bool hasPendingLoad = _pendingLoad.Length > 0;
                if (!hasPendingLoad && _player.Source is not null)
                {
                    if (_ended || _player.PlaybackSession.PlaybackState == MediaPlaybackState.None)
                    {
                        _ended = false;
                        _player.PlaybackSession.Position = TimeSpan.Zero;
                        ResetEndedProgress();
                        _transport.Start();
                    }

                    _player.Play();
                }

                // 图文那两枚同理（候场期间另一页可能改过）：上台这一拍从共享设置重新对一次
                _imageAutoAdvance = AppSettings().ImageAutoPlay;
                _imageLoop = AppSettings().ImageLoop;
                SyncImagePlaybackToggles();

                ArmImageDwell();   // 图文这条：上台这一拍把当前这张的计时接上
                if (_bgm.Source is not null)
                {
                    _bgm.Play();   // 图文 BGM 跟着上台
                }

                // 候场期间因为压力没预载的那条，现在补上（这就是"省一条管线"的代价所在）
                if (hasPendingLoad)
                {
                    string pending = _pendingLoad;
                    _pendingLoad = string.Empty;
                    Load(pending);   // 重新走一遍装载，由它自己的收灯去揭幕
                }
                else
                {
                    // 已经预载好、没有新装载：候场收灯时特意不揭幕（台下页保持盖着），
                    // 这一拍得由上台主动请求，否则画面会一直黑着。
                    // 这里**不能**顺手放开源就绪闸门：上台常常发生在新源落地之前，
                    // 那时 _loading 还是 true，旧播放器抛的 Playing 正等着提前揭幕。
                    // 源落地（LoadAsync 里 _player.Open 之后）自己会置真。
                    // 台下盖幕时没启表（防兜底在台下揭幕），上台这一拍补上——
                    // 万一源一直不落地，硬兜底还有机会收场，不会永久黑屏。
                    // mpv 也走这一条：揭不揭由 ExternalRevealReady 统一判，暖槽“已出首帧”
                    // 不等于“画面已经开始走”（计划 §3.2）。
                    StartRevealTimer();
                    RequestReveal();
                }
            }
            SyncCenterPlay();
        }
    }

    /// <summary>
    /// 页面被换掉：停表、松掉播放源（源交给延后收尸，见 <see cref="_corpses"/>）。
    /// 幂等：宿主显式 Suspend 之后控件自己的 Unloaded 还会再来一次，重复拆不能把账拆乱。
    /// </summary>
    private void Teardown(bool keepSource = false)
    {
        if (_tornDown)
        {
            return;
        }

        // 拆台前先把最后的位置发出去（小窗接管 / 槽位停放都还能拿到这一拍）。
        ReportPlayProgress(ItemId, force: true);

        _tornDown = true;
        CancelCommentPrefetch();
        AppSettings().PropertyChanged -= OnSoundSettingsChanged;
        SyncCenterPlay();
        _pendingLoad = string.Empty;
        _preloadUrl = string.Empty;

        // 操作中心卡片：这条拆台就收卡（Release 内有"只有当前发布者能收"的闸门）。
        try
        {
            SystemMediaSession.Release(_player);
        }
        catch (Exception ex)
        {
            MfLog.Write("smtc: 拆台收卡抛了 " + ex.GetType().Name + " · " + ex.Message);
        }

        _transport.Stop();
        _housekeep.Stop();
        _watch.Stop();
        _watchLastMs = 0;
        _loadWatch?.Stop();
        CancelMediaProbe();

        // AI 页那台滚底表收掉（舞台换页后还会回来，别叠两发）；在飞的那一发也停掉，回来时按账上的进度接着看
        _aiSideScroll?.Stop();
        HookAiWatch(AiWatch, null);
        AiWatch?.Stop();

        // 拆台时幕布可能还盖着：把揭幕表停掉并当场复位，别让它在页面拆完之后
        // 回来操作已经失效的控件（也别把 Opacity=0 留到下一次 Rearm）。
        _revealTimer?.Stop();
        if (_curtainOn)
        {
            RevealNow("拆台");
        }

        // 舞台离场：把硬解管线的估算占用从账上撤掉
        AccountStageEstimate(0, 0);

        // 使用账本：离场这一下把内存里还没落盘的秒数写掉（小窗接管那条也在下面提前返回之前落）
        UsageStore.Flush();
        _toastTimer.Stop();
        HideSeekPreview();
        _volumeHoverTimer.Stop();
        HideUserCard();   // 评论区的资料卡：表停掉、浮层收掉（行马上也要清了）
        _collectHoverTimer.Stop();
        _collectOpenTimer.Stop();
        _collectFlushTimer.Stop();
        _imageDwell.Stop();
        _imageHandoff.Stop();
        StopImageMusic();

        // 图文帖的解码帧不小（按显示宽解也有几 MB 一张），离场时一并松掉——这里的 Release 会当场还账；        // 回场 Rearm 会按当前条目重新解码第一张。
        _imagePostVersion++;
        CancelImageSlide();
        ClearImageFrames();
        ImageGallery.Visibility = Visibility.Collapsed;

        // 评论行跟着松：先按本舞台的上限收一套快照（内存档位管着），再清行。
        // 回场 Rearm 命中同一条就还原，否则按当前条目重取（见 Rearm）。
        StashCommentSnapshot(_commentFor);
        CancelCommentRequest();
        _mentionLoadGen++;
        _mentionLoadCts?.Cancel();
        if (CommentMentionFlyout.IsOpen)
        {
            CommentMentionFlyout.Hide();
        }

        _deleteArmedCid = string.Empty;     // 列表一清，上过弦的那条就不存在了，别把弦留给下一条
        CommentRows.Clear();
        _pinnedFallbackRow = null;
        _commentFor = string.Empty;
        _commentCursor = 0;
        _commentHasMore = true;
        _commentTotal = -1;
        ClearReplyTarget();
        HideCommentImage();
        ApplyCommentTotal();
        SetCommentStatus(string.Empty);
        _commentSkeletonFill = false;
        CommentScroll.Opacity = 1;
        HideCommentSkeleton();   // 正在取的那条作废了：骨架别留在空列表上

        if (_collectFlyout.IsOpen)
        {
            _collectFlyout.Hide();
        }

        if (ShareFlyout.IsOpen)
        {
            ShareFlyout.Hide();
        }

        ClearDanmaku();
        StopLiveVideo();

        // 静态事件成对退订：不退订的话拆掉的页面会被事件表留住（每换一次台留一份）
        Chrome.ImmersiveChanged -= OnImmersiveChanged;

        // 小窗还开着：这条视频整套交给它继续放（播放器挂在它那儿，源物件也交过去）。
        // 这里只拆页面自己的计时器与订阅，**绝不能碰播放器**——一 Pause 或 Source=null 就把小窗里的画面掐了。
        // 用户点名的要求：切程序内页面时当前视频要能接着播。
        if (_miniWindow is not null)
        {
            _miniWindow.AdoptPlayback(_media, _tempPath);
            // 源物连同它内部持有的流包装一起交给小窗；这里只松页面侧引用，绝不能 Dispose。
            _media = null;
            _mfStream = null;
            _tempPath = null;
            _stream = null;
            return;
        }
        if (keepSource && _player.HasBackend)
        {
            // 槽位轮转：页面收掉，但会话连着文件一起留着（暂停，位置不动），池子下一拍再接给别的页。
            _player.Pause();
            MfLog.Write("app: 停放（会话留给槽位池）· " + UrlStub(_playing));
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
        Retire(_media, _mfStream, _stream, _tempPath);
        _media = null;
        _mfStream = null;
        _stream = null;
        _tempPath = null;
        MfLog.Write("app: 拆台释放 " + UrlStub(_playing) + " · " + MemNote());

    }

    /// <summary>
    /// 重新上场：把 <see cref="Teardown"/> 收掉的订阅与节拍重新架上，再按当前条目重装一遍。
    /// 推荐页是缓存页（NavigationCacheMode=Required），切走再回来控件不重建——不补这一下，
    /// 舞台就永远停在"拆过"的样子：条目照来、地址照给，却一声不响，只剩一片黑。
    /// </summary>
    private void Rearm()
    {
        if (!_tornDown)
        {
            return;
        }

        _tornDown = false;
        SyncCenterPlay();
        Chrome.ImmersiveChanged += OnImmersiveChanged;
        _transport.Start();
        _housekeep.Start();
        _watch.Start();

        // 回场先把开合对到共享设置：在别的页面改过，这里也要跟上
        ApplyCommentsPreference();

        // 离场时评论行已经清空：面板还开着就按当前条目重取第一页
        //（Bind 在 Suspend 期间先跑过的那一路已经在取，别重发）
        if (CommentSplit.IsPaneOpen && !_commentLoading)
        {
            if (!TryRestoreCommentSnapshot(ItemId ?? string.Empty))
            {
                ResetCommentScroll();
                _ = LoadCommentsAsync(reset: true, allowDisk: true);
            }
        }

        // 小窗还拿着这个播放器在放：回场只把页面的架子架好，别把源重新装进小窗那个播放器
        if (_miniWindow is not null)
        {
            UpdatePipIcon();
            return;
        }

        // 拆台时只松了源，没清"正在放哪条"的账：清掉这几笔，Load 才会真的重装一遍
        _playing = string.Empty;
        _opening = false;
        _loadVersion++;   // 拆台前可能还有一发在路上的装载，这一下让它彻底作废

        MfLog.Write("app: 重新上场 → " + UrlStub(PickUrl()));
        // Unloaded 时摘了 ANGLE 出画口，回场要重新挂上（尺寸由 presenter 自己的
        // Loaded/SizeChanged 补齐，这里只负责"挂回来"）。
        _player.AttachAngleSink(_player.Software ? StageFrame : null);
        SyncVideoVisibility();
        LoadEffectiveSource();
        ResetDanmaku(ItemId ?? string.Empty);
    }

    /// <summary>
    /// 宿主离场（缓存页面切走）：主动松开播放源。控件自己的 Unloaded 也会拆一次，这里只是把
    /// 释放时机钉死在导航上，不依赖框架是否真的把视觉树卸下来。
    /// </summary>
    public void Suspend() => Teardown();

    /// <summary>宿主回场：按当前依赖属性重新装载（顺序是先 Bind/Suspend 期间落属性，再 Resume 只装一次）。</summary>
    public void Resume() => Rearm();

    /// <summary>把当前视频上下文交给播放核；预计算/识别由 native backend 决定。</summary>
    public void SetPlaybackContext(IReadOnlyList<CropCandidate>? context) =>
        _player.SetPlaybackContext(context);

    /// <summary>
    /// Phase 3：按当前清晰度设置把上下文解析成真实播放流，交给 native 做下一条优先的块预取。
    /// 只送正向紧邻与再下一条；当前条由读穿缓存自己回填，反方向不主动下载。
    /// </summary>
    public void SetPlaybackCacheContext(IReadOnlyList<PlaybackCacheCandidate>? context)
    {
        List<PlaybackCacheSpec> specs = [];
        if (context is not null)
        {
            bool preferHigher = string.Equals(
                AppSettings().QualityFallback, QualityFallbacks.HigherTag, StringComparison.Ordinal);
            string key = QualityKey ?? string.Empty;
            foreach (PlaybackCacheCandidate candidate in context)
            {
                if (candidate.Direction < 1 || candidate.Direction > 2 || candidate.Distance < 1)
                {
                    continue;
                }
                string picked = QualityPicker.Pick(
                    candidate.Qualities.Items, key, originalUsable: true, preferHigher);
                string url = picked.Length == 0
                    ? candidate.DefaultUrl
                    : candidate.Qualities.Items.FirstOrDefault(q => q.Key == picked)?.Url ?? candidate.DefaultUrl;
                if (url.Length == 0)
                {
                    continue;
                }
                byte priority = candidate.Direction == 1 ? (byte)2 : (byte)1;
                specs.Add(new PlaybackCacheSpec(
                    candidate.VideoId, picked, url, priority, candidate.Distance));
            }
        }
        _player.SetPlaybackCacheContext(specs);
    }

    /// <summary>这一页的播放器是否被小窗接管：槽位移动绝不能把正在小窗里放的会话抽走。</summary>
    public bool IsPinnedToMini => _miniWindow is not null;

    /// <summary>本页当前 mpv 会话装载的地址（没接会话时为空串）。</summary>
    public string BackendUrl => _player.LoadedUrl ?? string.Empty;

    /// <summary>这一页手上有 mpv 会话吗（池子判断能不能直接滑/要不要先接）。</summary>
    public bool HasBackend => _player.HasBackend;

    /// <summary>诊断追踪的舞台 sink id（换台 trace 用；StageFrame 建好前为 0）。</summary>
    internal int TraceSinkId => StageFrame?.TraceSinkId ?? 0;

    /// <summary>揭幕完成（宿主量换台出画用）：参数＝原因、幕布盖了多久。</summary>
    internal event Action<string, long>? Revealed;

    /// <summary>页面当前是不是拆台态（停放着；Resume/Rearm 才会装载）。</summary>
    internal bool IsTornDown => _tornDown;

    private static readonly List<WeakReference<MfStageControl>> LiveStages = [];

    /// <summary>
    /// 空闲收尾：把已经拆台、也不在可视树上的舞台的 presenter/交换链彻底 Dispose。
    /// 这些舞台所属的页面可能还被 Frame 缓存（Required），只丢舞台出画口就能把
    /// 面板和合成资源还掉；回场时 AttachNative 会按需重建。只动 _tornDown 且
    /// !IsLoaded 的实例，正在看/正在装的舞台不碰。必须在 UI 线程调用。
    /// </summary>
    public static void ReleaseIdlePresenters()
    {
        lock (LiveStages)
        {
            for (int i = LiveStages.Count - 1; i >= 0; i--)
            {
                if (!LiveStages[i].TryGetTarget(out MfStageControl? stage))
                {
                    LiveStages.RemoveAt(i);
                    continue;
                }

                if (stage._tornDown && !stage.IsLoaded)
                {
                    // 先把 backend 对旧 StageFrameHost 的引用摘掉，回场时
                    // AttachAngleSink(StageFrame) 才会重新 AttachNative。
                    stage._player.AttachAngleSink(null);
                    stage.StageFrame.DisposeNative();
                    stage.LiveStageFrame.DisposeNative();
                }
            }
        }
    }

    /// <summary>播放地址（play_addr 里 www.douyin.com/aweme/v1/play/ 那条）；图文帖是 imagepost://url1|url2。</summary>
    public string? Source
    {
        get => (string?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <summary>封面地址：模糊铺底删掉之后，这一枚只喂分享卡（<c>ShareCard</c>）。</summary>
    public string? Cover
    {
        get => (string?)GetValue(CoverProperty);
        set => SetValue(CoverProperty, value);
    }

    /// <summary>进度条预览雪碧图（<c>video.big_thumbs[0]</c>）；null = 这条没有预览。</summary>
    public SeekPreview? PreviewSprite
    {
        get => (SeekPreview?)GetValue(PreviewSpriteProperty);
        set => SetValue(PreviewSpriteProperty, value);
    }

    /// <summary>长文正文（markdown）；只有 Source 是 article:// 时上台，其余为空串。</summary>
    public string? Article
    {
        get => (string?)GetValue(ArticleProperty);
        set => SetValue(ArticleProperty, value);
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

    /// <summary>时长（毫秒）：右侧「详情」页那一行；0 = 不知道。</summary>
    public int DurationMs
    {
        get => (int)GetValue(DurationMsProperty);
        set => SetValue(DurationMsProperty, value);
    }

    /// <summary>进页起播位置（毫秒）：历史档带回来的 play_progress；0 = 从头放。</summary>
    public int StartPositionMs
    {
        get => (int)GetValue(StartPositionMsProperty);
        set => SetValue(StartPositionMsProperty, value);
    }

    /// <summary>这条视频所属合集的 mix_id：空 = 不在合集里（信息区那一行不摆，点了也无处可去）。</summary>
    public string? MixId
    {
        get => (string?)GetValue(MixIdProperty);
        set => SetValue(MixIdProperty, value);
    }

    /// <summary>合集那张卡的标题（合集名）：空 = 不在合集里（整卡不摆，点了也无处可去）。</summary>
    public string? MixTitle
    {
        get => (string?)GetValue(MixTitleProperty);
        set => SetValue(MixTitleProperty, value);
    }

    /// <summary>合集那张卡的副行（「第 5 集 / 共 177 集」）：条目这边排好传进来，控件不重算。</summary>
    public string? MixProgress
    {
        get => (string?)GetValue(MixProgressProperty);
        set => SetValue(MixProgressProperty, value);
    }

    /// <summary>当前这条在合集里的集号（1 基；0 = 不知道）。合集页按它对齐到当前那一页。</summary>
    public int MixEpisode
    {
        get => (int)GetValue(MixEpisodeProperty);
        set => SetValue(MixEpisodeProperty, value);
    }

    /// <summary>这条作品的 BGM 地址（图文帖出声用；视频条目的音轨在流里，给了也不用）。</summary>
    public string? Music
    {
        get => (string?)GetValue(MusicProperty);
        set => SetValue(MusicProperty, value);
    }

    /// <summary>这条作品的 music_id（music.id_str）：音频入口块的钥匙，空 = 整块不摆。</summary>
    public string? MusicId
    {
        get => (string?)GetValue(MusicIdProperty);
        set => SetValue(MusicIdProperty, value);
    }

    /// <summary>音频入口块封面（cover_* 四档回退后的 URL；空 = 块里显示音符字形）。</summary>
    public string? MusicCover
    {
        get => (string?)GetValue(MusicCoverProperty);
        set => SetValue(MusicCoverProperty, value);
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

    /// <summary>信息区：描述里的 @提及（start/end 与 Desc 同下标；空 = 这条描述没有服务端下发的提及）。</summary>
    public IReadOnlyList<CommentMentionItem>? DescMentions
    {
        get => (IReadOnlyList<CommentMentionItem>?)GetValue(DescMentionsProperty);
        set => SetValue(DescMentionsProperty, value);
    }

    /// <summary>信息区：朋友推荐人（空串则整行不显示）。</summary>
    public string? FriendRecommender
    {
        get => (string?)GetValue(FriendRecommenderProperty);
        set => SetValue(FriendRecommenderProperty, value);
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

    /// <summary>点赞数的原始值（未格式化）：只为本会话点过的那一下 +1 重算用。</summary>
    public int DiggRaw
    {
        get => (int)GetValue(DiggRawProperty);
        set => SetValue(DiggRawProperty, value);
    }

    /// <summary>评论数的原始值（未格式化）。</summary>
    public int CommentRaw
    {
        get => (int)GetValue(CommentRawProperty);
        set => SetValue(CommentRawProperty, value);
    }

    /// <summary>收藏数的原始值（未格式化）：只为本会话收藏过的那一下 +1 重算用。</summary>
    public int CollectRaw
    {
        get => (int)GetValue(CollectRawProperty);
        set => SetValue(CollectRawProperty, value);
    }

    /// <summary>分享数的原始值（未格式化）。</summary>
    public int ShareRaw
    {
        get => (int)GetValue(ShareRawProperty);
        set => SetValue(ShareRawProperty, value);
    }

    /// <summary>播放音量，0~100 整数百分比。</summary>
    public int Volume
    {
        get => (int)GetValue(VolumeProperty);
        set => SetValue(VolumeProperty, value);
    }

    /// <summary>真视频停着时画面正中的播放键要不要亮（由 SyncCenterPlay 统一推导，XAML 绑定它）。</summary>
    public bool ShowCenterPlay
    {
        get => (bool)GetValue(ShowCenterPlayProperty);
        private set => SetValue(ShowCenterPlayProperty, value);
    }

    /// <summary>记住的清晰度档（空串=默认）。它是真值：两条视频页面、设置都看这一个。</summary>
    public string QualityKey
    {
        get => (string)GetValue(QualityKeyProperty);
        set => SetValue(QualityKeyProperty, value);
    }

    /// <summary>这条视频的清晰度档位（从高到低 + 默认流属于哪一档）；没绑就是空表，菜单那几行全置灰。</summary>
    public VideoQualitySet? Qualities
    {
        get => (VideoQualitySet?)GetValue(QualitiesProperty);
        set => SetValue(QualitiesProperty, value);
    }

    /// <summary>这条视频的 id（aweme_id）：加入稍后再看按它走。</summary>
    public string? ItemId
    {
        get => (string?)GetValue(ItemIdProperty);
        set => SetValue(ItemIdProperty, value);
    }

    /// <summary>作者 uid：分享卡内容 JSON 要带。</summary>
    public string? AuthorId
    {
        get => (string?)GetValue(AuthorIdProperty);
        set => SetValue(AuthorIdProperty, value);
    }

    /// <summary>作者 sec_uid：点作者头像进主页时交给宿主（控件自己不导航，宿主才有 Frame）。</summary>
    public string? AuthorSecUid
    {
        get => (string?)GetValue(AuthorSecUidProperty);
        set => SetValue(AuthorSecUidProperty, value);
    }

    /// <summary>点了作者头像：把 sec_uid 与昵称回抛给宿主页面去导航（宿主没有主页可开时也可以只更新提示）。</summary>
    public event EventHandler<AuthorOpenEventArgs>? AuthorOpenRequested;

    /// <summary>点了音频入口块：把 music_id 回抛给宿主去开音乐页（控件自己不导航）。</summary>
    public event EventHandler<MusicOpenEventArgs>? MusicOpenRequested;

    /// <summary>右侧「合集」页点了某一集：宿主拿 aweme_id 换条（舞台只管一条视频，换条是宿主的账）。</summary>
    public event EventHandler<MixEpisodeEventArgs>? MixEpisodeSelected;

    /// <summary>
    /// 点了"内容里的人"：评论区里某个人的头像或昵称（一级评论、回复、置顶的来源评论），
    /// 以及左下标题区描述里的 @提及——都把要开的人回抛给宿主。
    /// 与作者头像同一个口径（控件手里没有 Frame，导航归宿主），但目的地不同：
    /// 这里是个人主页，作者头像那边可能开作者作品栏。
    /// 参数类型仍用 <see cref="AuthorOpenEventArgs"/>：形状就是"开谁的哪个主页"，没有第二套。
    /// </summary>
    public event EventHandler<AuthorOpenEventArgs>? CommentUserOpenRequested;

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

    // 换条：先铺菜单，再按"记住的档"挑一条流装载（这条视频没有该档就自动降档，见 LoadEffectiveSource）
    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var stage = (MfStageControl)d;
        stage.Info.IsImagePost = IsImagePostSource(stage.Source);
        stage.LoadEffectiveSource();
    }

    private static bool IsImagePostSource(string? source) =>
        source is not null && source.StartsWith(ImageScheme, StringComparison.Ordinal);

    /// <summary>长文（文章）源的 scheme 前缀；与 NativeFeed.TryBuildCard 里编码的那条是一对，改一处要同时改另一处。</summary>
    internal const string ArticleScheme = "article://";

    /// <summary>这一条是不是长文（<c>article://</c>，见 NativeFeed.TryBuildCard）。</summary>
    private static bool IsArticleSource(string? source) =>
        source is not null && source.StartsWith(ArticleScheme, StringComparison.Ordinal);

    /// <summary>正文到了：正停在文章页就重铺一次。播放源先到、正文后到是常态（x:Bind 顺序不保证）。</summary>
    private static void OnArticleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var stage = (MfStageControl)d;
        if (stage.ArticleView is not null && IsArticleSource(stage.Source))
        {
            stage.ShowArticle();
        }
    }

    // 档位表到了（或换了一条）：按记住的档重挑一次；已经在放这一档就是个空转
    private static void OnQualitiesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((MfStageControl)d).ApplyQuality();

    // 记住的档变了（点了菜单、另一条页面改的、启动装载）：换流 + 把菜单对齐
    private static void OnQualitySettingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var stage = (MfStageControl)d;
        // 用户明确重选了档（含"再点一次原画"）：把本会话的失败标记清掉，给他一次重试的机会。
        // 失败回退那一路不走这里（它改的是 DP 之外的内部账），所以不会自己把标记抹掉。
        stage._originalBlockedFor = string.Empty;
        stage.ApplyQuality();
    }

    private static void OnVideoSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((MfStageControl)d).LayoutVideo();

    /// <summary>
    /// 进度文案也进合集抬头第二行：它与 MixEpisode 都是条目落位时一个个写下来的，先后不保证，
    /// 这里按值刷新抬头，换集那一路就不必赌 MixProgress 已经先到。
    /// </summary>
    private static void OnMixProgressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        OnInfoChanged(d, e);
        var stage = (MfStageControl)d;
        if (stage.MixPanelSubtitle is not null)
        {
            stage.RefreshMixHeader();
        }
    }

    private static void OnInfoChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var stage = (MfStageControl)d;
        stage.Info.Author = stage.Author;
        stage.Info.TimeText = stage.TimeText;
        stage.Info.Desc = stage.Desc;
        stage.Info.DescMentions = stage.DescMentions;
        stage.Info.FriendRecommender = stage.FriendRecommender;
        stage.Info.IsImagePost = IsImagePostSource(stage.Source);
        stage.Info.MixTitle = stage.MixTitle;
        stage.Info.MixProgress = stage.MixProgress;

        // 操作中心那张媒体卡片：换条就把新这条的标题/作者/封面发出去。
        // 分支内部有"候场那条不配占卡片"的闸门，幕外预载页不会来抢。
        stage.PushSystemMedia();

        // 停在详情页时跟着换条重摊一遍；别的页面上不动它（切过去时 ApplySidePage 会补）
        if (stage._sidePage == SidePage.Detail)
        {
            stage.RefreshDetailPage();
        }
    }

    private static void OnRailChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((MfStageControl)d).RefreshRail();

    /// <summary>
    /// 换到另一条视频（MixId 变了）：合集页那一本账整本作废——游标、行、认账的 id 全清。
    /// 面板正停在合集页就当场重取，否则等用户切过去再取（<see cref="EnsureMixPage"/> 认账）。
    /// 同一本合集里只换集、且新集已经在列表里：列表是连续一条账，不重铺，只挪「播放中」标记。
    /// </summary>
    private static void OnMixIdChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var stage = (MfStageControl)d;

        // 同一本合集里换了集、而这一集已经在列表里：这本账连续一条列表（两向翻页），
        // 不能因为换集就整本作废重铺；只把「播放中」标记挪过去，再把面板滚到它。
        if (e.Property == MixEpisodeProperty
            && stage._mixPanelFor.Length > 0
            && stage._mixRows.Any(r => r.Number == (int)e.NewValue))
        {
            stage.SyncMixCurrent();
            stage.RefreshMixHeader();
            stage.ScrollMixToCurrent();
            return;
        }

        stage._mixPanelFor = string.Empty;
        stage._mixRows.Clear();
        stage.HideMixSkeleton();   // 换了本（或这条没合集）：上一本的骨架不能留在空列表上
        stage._mixPanelCursor = 0;
        stage._mixPanelTopCursor = 0;
        stage._mixPanelPlayText = string.Empty;
        stage._mixPanelHasMore = true;
        stage._mixScrollToCurrent = false;

        // 页签跟着当前条走：不在合集里就整枚收起（这一步会把停在合集页的面板叫回评论页）
        stage.RefreshMixTab();

        // XAML 落位那一拍字段可能还没赋值（见 ApplySidePage 的同一条守卫）
        if (stage.SideTabs is not null
            && stage.CommentSplit is not null
            && stage.CommentSplit.IsPaneOpen
            && ReferenceEquals(stage.SideTabs.SelectedItem, stage.MixTab))
        {
            stage.EnsureMixPage();
        }
    }

    /// <summary>音频入口块跟着 music_id/封面走：有 id 才摆，有封面放封面、没封面露音符字形。</summary>
    private static void OnMusicTileChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var stage = (MfStageControl)d;
        string id = stage.MusicId ?? string.Empty;
        string cover = stage.MusicCover ?? string.Empty;
        bool has = id.Length > 0;
        stage.MusicTileButton.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        if (!has)
        {
            return;
        }

        bool hasCover = cover.Length > 0;
        stage.MusicTileImageFace.Visibility = hasCover ? Visibility.Visible : Visibility.Collapsed;
        stage.MusicTileGlyphFace.Visibility = hasCover ? Visibility.Collapsed : Visibility.Visible;
        stage.MusicTileBrush.ImageSource = hasCover ? new BitmapImage(new Uri(cover)) { DecodePixelWidth = 128 } : null;
    }

    private static void OnVolumeSettingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((MfStageControl)d).ApplyVolume();

    private void RefreshRail()
    {
        // "这一下是我点的"记在本会话那两本小账里：点过的这一格用**原始数 +1** 重算（格式化的那几个
        // 是 feed 下发的、不含我刚点的那一下），没点过的照旧用页面给的那份格式化文字（值有出处）。
        string id = ItemId ?? string.Empty;
        bool liked = id.Length > 0 && _likedVideos.Contains(id);
        bool collected = id.Length > 0 && _collectedVideos.Contains(id);
        LikeCount.Text = liked ? CountText.Format(DiggRaw + 1) : DiggText ?? "0";
        CommentCount.Text = CommentText ?? "0";
        FavoriteCount.Text = collected ? CountText.Format(CollectRaw + 1) : CollectText ?? "0";
        RepostCount.Text = ShareText ?? "0";
        LikeGlyph.Glyph = liked ? "\uEB52" : "\uEB51";                    // 爱心：实心/空心
        LikeGlyph.Foreground = new SolidColorBrush(liked ? DanmakuAccent : Microsoft.UI.Colors.White);
        FavoriteGlyph.Glyph = collected ? "\uE735" : "\uE734";            // 星：实心/空心
        FavoriteGlyph.Foreground = new SolidColorBrush(collected ? CollectGold : Microsoft.UI.Colors.White);
        _ = LoadAvatarAsync();
        SyncWatchLaterIcon();
    }

    /// <summary>「稍后再看」按钮亮不亮：本会话加过的那条亮品牌红，其余回落到 XAML 那支次要色。</summary>
    private void SyncWatchLaterIcon()
    {
        string id = ItemId ?? string.Empty;
        if (id.Length > 0 && _watchLaterVideos.Contains(id))
        {
            WatchLaterIcon.Foreground = LitBarIconBrush;
        }
        else
        {
            WatchLaterIcon.ClearValue(IconElement.ForegroundProperty);
        }
    }

    /// <summary>评论页签的文案：带上服务端总评论数；还没取到时只写页签名本身。</summary>
    private void ApplyCommentTotal()
    {
        // 页签名带上服务端的总评论数（取到第一页后才知道）；没有数就只写页签名本身
        string commentsLabel = Strings.Get("MfStage_SideTabComments/Text");
        CommentsTab.Text = _commentTotal >= 0
            ? $"{commentsLabel} {CountText.Format(_commentTotal)}"
            : commentsLabel;
    }

    /// <summary>列表上的临时状态（正在取 / 还没评论）；空字符串就收起，不占布局。</summary>
    private void SetCommentStatus(string text)
    {
        CommentStatus.Text = text;
        CommentStatus.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 评论首屏骨架：开面板 / 换条那一发在飞的时候铺着，回来（有数据、空、失败）就从 <c>finally</c> 收掉。
    /// 骨架顶上来的时候先把状态文字清掉——两者叠在同一块地方会打架。
    /// </summary>
    private void ShowCommentSkeleton()
    {
        SetCommentStatus(string.Empty);
        StopSkeletonFill(ref _commentFillBoard, CommentSkeletonList);   // 上一发没演完就换条：别带着旧行高显示
        SetSkeleton(CommentSkeleton, ref _commentSkeletonPulse, true);
    }

    private void HideCommentSkeleton()
    {
        _commentSkeletonFill = false;
        StopSkeletonFill(ref _commentFillBoard, CommentSkeletonList);
        SetSkeleton(CommentSkeleton, ref _commentSkeletonPulse, false);
        CommentScroll.Opacity = 1;   // 填充演到一半被别的路径收掉：别把真内容留在 0 透明度上
    }

    /// <summary>停掉骨架填充那条 Storyboard（HoldEnd 还按着 Height），再把骨架行高清回 Auto。</summary>
    private static void StopSkeletonFill(ref Storyboard? board, ItemsControl slots)
    {
        board?.Stop();
        board = null;
        ResetSkeletonRows(slots);
    }

    /// <summary>骨架行高清回 Auto（动画期间被逐行写死过，收骨架时必须还原）。</summary>
    private static void ResetSkeletonRows(ItemsControl slots)
    {
        if (slots?.ItemsPanelRoot is not Panel panel)
        {
            return;
        }

        foreach (UIElement child in panel.Children)
        {
            if (child is FrameworkElement slot)
            {
                slot.ClearValue(FrameworkElement.HeightProperty);
            }
        }
    }

    /// <summary>合集首屏骨架：只在"这一本还一行没铺出来"时铺；续页 / 往回补不铺（那时列表已经有内容顶着）。</summary>
    private void ShowMixSkeleton()
    {
        MixStatus.Text = string.Empty;
        MixStatus.Visibility = Visibility.Collapsed;
        StopSkeletonFill(ref _mixFillBoard, MixSkeletonList);
        SetSkeleton(MixSkeleton, ref _mixSkeletonPulse, true);
    }

    private void HideMixSkeleton()
    {
        _mixSkeletonFill = false;
        StopSkeletonFill(ref _mixFillBoard, MixSkeletonList);
        SetSkeleton(MixSkeleton, ref _mixSkeletonPulse, false);
        MixScroll.Opacity = 1;
    }

    /// <summary>
    /// 骨架屏的显隐与呼吸：显示那一段跑 0.55→1、800ms、自动往返、无限循环（与精选页、直播宫格、
    /// AI 回答同一拍）；收起时停表并把透明度摆回 1，免得下一次显示停在半透明上。
    /// 页面不在可视树上时（<c>SidePages</c> 只挂当前那一页）等它挂上再起表：这时铺骨架的是
    /// "停在别的页签上换条"那条路，起早了动画没有宿主。
    /// </summary>
    private static void SetSkeleton(FrameworkElement host, ref Storyboard? pulse, bool show)
    {
        host.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        if (!show)
        {
            pulse?.Stop();
            host.Opacity = 1;
            return;
        }

        Storyboard? storyboard = pulse;
        if (storyboard is null)
        {
            storyboard = pulse = BuildSkeletonPulse(host);

            // 页面被 SidePages 摘下来再挂回去时（换页签来回切）动画不跟着元素回来：挂上就按可见性再起一次。
            // 钩子只挂这一枚（跟着呼吸表一起只建一次），不随每次显示累加。
            Storyboard once = storyboard;
            host.Loaded += (_, _) =>
            {
                if (host.Visibility == Visibility.Visible)
                {
                    once.Begin();
                }
            };
        }

        if (host.IsLoaded)
        {
            storyboard.Begin();
        }
    }

    private static Storyboard BuildSkeletonPulse(FrameworkElement host)
    {
        var fade = new DoubleAnimation
        {
            From = 0.55,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(800),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
        };
        Storyboard.SetTarget(fade, host);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var storyboard = new Storyboard();
        storyboard.Children.Add(fade);
        return storyboard;
    }

    /// <summary>头像是网络图：取回来可能已经换到下一条了，所以对不上地址就不往画布上盖。</summary>
    private async Task LoadAvatarAsync()
    {
        string url = Avatar ?? string.Empty;
        ImageSource? source = url.Length > 0 ? await BlurCover.LoadAvatarAsync(url) : null;
        if (Avatar == url)
        {
            AuthorAvatarBrush.ImageSource = source;
        }
    }

    // ===== 清晰度 =====

    /// <summary>换条了：先把菜单铺成这条的样子，再按"记住的档"挑一条流去装载（该档没有就自动降档）。</summary>
    private void LoadEffectiveSource()
    {
        SyncQualityMenu();
        string url = PickUrl();
        SeedStartPosition(url);
        Load(url);

        // 换条就落在原画档（设置里选的就是原画）：体积要跟着探，别等用户再点一次菜单。
        // 按档位表认 url（Load 对同一地址会早退，_playing 这时还没更新，不能问 CurrentQualityKey）。
        if (IsOriginalUrl(url))
        {
            ProbeOriginalSize(url);
        }
    }

    /// <summary>
    /// 历史档带回来的起播位置：只在续播表里还没有这条地址时塞一笔，之后完全复用 LoadAsync 的
    /// 回跳链（预取 + MediaOpened/Playing 两拍补跳），不另造一套 seek 状态。地址已有记录时
    /// 尊重本机上次看到的进度——同一条视频这次已经在 App 里往后看过，不该被旧历史拉回去。
    /// </summary>
    private void SeedStartPosition(string url)
    {
        if (StartPositionMs <= 0 || DurationMs <= 0 || url.Length == 0 || _progress.ContainsKey(url))
        {
            return;
        }

        double total = DurationMs / 1000.0;
        double seconds = Math.Clamp(StartPositionMs / 1000.0, 0, Math.Max(0, total - 0.25));
        if (total <= 0.5 || seconds <= ResumeMinSeconds)
        {
            return;
        }

        RememberProgress(url, seconds, total);
        MfLog.Write($"app: 历史进度起播 {seconds:F1}s / {total:F1}s · {UrlStub(url)}");
    }

    /// <summary>
    /// 绑定顺序兜底：x:Bind 先落 Source、后落 StartPositionMs 时，LoadAsync 已经算过续播点了。
    /// 这里把这一笔补进账，并把回跳目标接上——源还没落下就在 Source/MediaOpened 那两拍跳，
    /// 已经落地就直接补一次 ApplyResumeSeek；已有本机进度的地址不抢（SeedStartPosition 会挡住）。
    /// </summary>
    private static void OnStartPositionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var stage = (MfStageControl)d;
        if (stage.StartPositionMs <= 0 || stage.DurationMs <= 0 || stage._playing.Length == 0
            || stage._progress.ContainsKey(stage._playing))
        {
            return;
        }

        double total = stage.DurationMs / 1000.0;
        double seconds = Math.Clamp(stage.StartPositionMs / 1000.0, 0, Math.Max(0, total - 0.25));
        if (total <= 0.5 || seconds <= ResumeMinSeconds)
        {
            return;
        }

        stage.SeedStartPosition(stage._playing);
        stage._resumeTarget = seconds;
        stage._resumeDeadlineMs = Math.Max(stage._resumeDeadlineMs, Environment.TickCount64 + ResumeDeadlineMs);
        stage.ApplyResumeSeek("StartPosition 补");
    }

    /// <summary>
    /// 这条视频该用哪一档：选中的档命中就是它；没有那一档就按设置退到这条视频的端点——
    /// 「优先更低」取这条视频**最低**那一档、「优先更高」取**最高**那一档；
    /// 这条视频没有档位数据时给空串，表示就用 feed 下发的那条。（档位键见 <see cref="QualityTiers"/>。）
    ///
    /// 原画（<see cref="VideoQuality.OriginalKey"/>）是特殊档：它不在 <c>bit_rate[]</c> 里，而是
    /// 原始上传文件。选中原画而这条没有原画（没 uri / 本会话已失败）时，退到**最高数字档**，
    /// 不按「优先更低」掉到 540P；反过来，数字档缺失时的端点退让只在数字档里挑，
    /// 免得"优先更高"把一条没打算看原画的视频推到几十倍流量上。
    /// </summary>
    private string PickKey()
    {
        IReadOnlyList<VideoQuality> items = Qualities?.Items ?? [];
        string key = QualityKey ?? string.Empty;
        string itemId = ItemId ?? string.Empty;
        bool originalUsable = _originalBlockedFor.Length == 0 || _originalBlockedFor != itemId;
        bool preferHigher = string.Equals(
            AppSettings().QualityFallback, QualityFallbacks.HigherTag, StringComparison.Ordinal);
        return QualityPicker.Pick(items, key, originalUsable, preferHigher);
    }

    /// <summary>这条视频该播哪条流：<see cref="PickKey"/> 挑出来的那一档；挑不出来就 feed 下发的那条。</summary>
    private string PickUrl()
        {
            // 图文/长文的 Source 是伪协议，不是视频流。档位表就算被脏报文塞进一条
            // “原画”（图文帖的 video.play_addr.uri 可能是 BGM 的 mp3），也不能拿它
            // 替换 Source；否则舞台会把 mp3 当视频交给原生 open。
            if (IsImagePostSource(Source) || IsArticleSource(Source))
            {
                return Source ?? string.Empty;
            }

            IReadOnlyList<VideoQuality> items = Qualities?.Items ?? [];
            string key = PickKey();
            return key.Length > 0
                ? items.FirstOrDefault(q => q.Key == key)?.Url ?? Source ?? string.Empty
                : Source ?? string.Empty;
        }

        /// <summary>B2-Lite shadow：优先使用档位表里的真实低档地址，没有再派生 540p。</summary>
            private string PickShadowUrl(string source)
            {
                // 先吃档位表里的真实 540p 地址；只有档位表里没有低档时才从主地址派生。
                // 不能反过来：play?video_id=... 的 video_id 已经绑死分辨率，单加
                // ratio=540p 在部分 CDN 上仍会回 1080p，导致 B2-Lite 的统计网格
                // 按 1080p 跑，既慢又不严格。
                IReadOnlyList<VideoQuality> items = Qualities?.Items ?? [];
                VideoQuality? pick = items
                    .Where(q => q.Url.Length != 0 && q.Height > 0)
                    .OrderBy(q => Math.Abs(q.Height - 540))
                    .ThenBy(q => q.BitRate)
                    .FirstOrDefault();
                if (pick is not null)
                {
                    MfLog.Write($"app: B2-Lite shadow {pick.Label} {pick.Width}x{pick.Height} · {pick.BitRate}bps");
                    return pick.Url;
                }
                if (source.Contains("douyin.com/aweme/v1/play/", StringComparison.Ordinal)
                    && source.Contains("video_id=", StringComparison.Ordinal))
                {
                    string derived = System.Text.RegularExpressions.Regex.Replace(
                        source, @"([?&])ratio=[^&]*", "$1ratio=540p",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (!derived.Contains("ratio=", StringComparison.Ordinal))
                    {
                        derived += (derived.Contains('?') ? "&" : "?") + "ratio=540p";
                    }
                    MfLog.Write("app: B2-Lite shadow 540P · 由主地址派生（档位表无低档）");
                    return derived;
                }
                return string.Empty;
            }

    /// <summary>
    /// 现在放的是哪一档（菜单那枚勾、按钮脸上的档位都以它为准，不认"记住的"那一档）。
    /// 先按地址在档位表里认；认不出再看播的是不是"默认流"——解析时拿 data_size 把默认流对到了某一档上
    /// （见 NativeFeed.QualitiesOf），对得上就报那一档；都对不上给空串，菜单谁都不勾。
    /// </summary>
    private string CurrentQualityKey()
    {
        if (_playing.Length == 0)
        {
            return string.Empty;
        }

        VideoQuality? byUrl = (Qualities?.Items ?? []).FirstOrDefault(q => q.Url == _playing);
        if (byUrl is not null)
        {
            return byUrl.Key;
        }

        return _playing == (Source ?? string.Empty) ? Qualities?.DefaultKey ?? string.Empty : string.Empty;
    }

    /// <summary>
    /// 记住的档变了（点了菜单、另一条页面改的、启动装载）：按新档重挑一条流，跟**正在放的**不是同一档就换过去。
    /// 同一档不重装（换台时档位表可能先到，或默认流本来就是那一档的文件）——白卡一下没有意义；
    /// 但设置照记：下一次、下一条视频按新档走。
    /// </summary>
    private void ApplyQuality()
    {
        if (_tornDown)
        {
            return;
        }

        IReadOnlyList<VideoQuality> items = Qualities?.Items ?? [];
        string target = PickKey();
        if (target.Length > 0 && target != CurrentQualityKey())
        {
            if (items.FirstOrDefault(q => q.Key == target) is { } tier)
            {
                SwitchTo(tier.Url);
            }
        }

        SyncQualityMenu();
    }

    /// <summary>
    /// 菜单里点了一档：写设置（防抖落盘）→ 依赖属性 → 由 <see cref="ApplyQuality"/> 去换流。
    /// 跟音量那颗 <see cref="CommitVolume"/> 一个规矩：依赖属性与共享设置 VM 一起写，
    /// 光靠 x:Bind 的回写方向不算持久化路径。
    /// </summary>
    private void OnQualityPick(object sender, RoutedEventArgs e)
    {
        if (_tornDown
            || sender is not RadioMenuFlyoutItem item
            || item.Tag?.ToString() is not { Length: > 0 } key)
        {
            return;
        }

        CommitQuality(key);
    }

    /// <summary>把清晰度档落实：依赖属性（页面那条绑定）与共享设置 VM（落盘）一起写。</summary>
    private void CommitQuality(string key)
    {
        key ??= string.Empty;
        QualityKey = key;
        AppSettings().QualityKey = key;
    }

    /// <summary>
    /// 换档装载：位置与"播/停"都带过去。先把当前位置按**新地址**记进续播表——LoadAsync 正是拿它
    /// 把 seek 落点附近预取进内存；没有这一下，切档就是从头起播再跳回去，那一下就是肉眼可见的卡顿。
    ///
    /// 只对**同一条视频**的档位切换做这件事：换台时档位表可能比 Source 早到一步（x:Bind 逐项刷），
    /// 那一路要是也搬位置，下一条视频就会带着上一条的进度起播——所以按 video_id 认亲，
    /// 不是同一条就干干净净从头放。
    /// </summary>
    private void SwitchTo(string url)
    {
        var session = _player.PlaybackSession;
        // 只比 video_id：转码档在 www.douyin.com、原画在 iesdouyin.com，host/path 都不同，
        // 但同一条视频的 video_id 是同一个（原画本来就是拿 play_addr.uri 拼出来的）。
        string? wasId = _playing.Length > 0 ? VideoIdOf(_playing) : null;
        bool sameVideo = wasId is not null && wasId == VideoIdOf(url);
        double position = session.Position.TotalSeconds;
        double total = session.NaturalDuration.TotalSeconds;
        if (sameVideo && !_ended && !double.IsNaN(position) && !double.IsNaN(total)
            && position > 0 && total > 0.5 && position < total - 0.5)
        {
            RememberProgress(url, position, total);
        }

        // 暂停着换的档：新流到货别自己播起来。只认明确的 Paused——Opening/Buffering 是
        // "马上要播还没到 Playing"，缓存条 mpv 直连 0ms 时清晰度第二发常赶在这个窗口，
        // 旧写法 `!= Playing` 把它误判成用户暂停，第二发就暂停着装、画面停首帧要手动点。
        // Phase 4：切档即换 variant。旧档的在飞预取按代次作废；新档优先补当前播放点附近，
        // 命不命中仍由读穿 AVIO 按新档身份自己判断，绝不拿旧档的块冒充。
        double target = sameVideo && !double.IsNaN(position) ? position : 0;
        double duration = sameVideo && !double.IsNaN(total) ? total : 0;
        if (!_standby && NativeStageBackend.Enabled)
        {
            PlaybackCachePrefetch.SwitchTo(new PlaybackCacheSpec(
                wasId ?? string.Empty, QualityKey ?? string.Empty, url, 3, 0, target, duration));
        }

        _pauseNextLoad = sameVideo && session.PlaybackState == MediaPlaybackState.Paused;
        MfLog.Write("app: 切清晰度 " + LabelOf(url));
        Load(url);

        // 切到原画：探一发体积（详情页/下载对话框要用）。探不到不影响播放，只是不摆那行字。
        // 用户主动切档时给一句回执；体积晚到会再补一句「原画 · 3.8 GB」。
        if (IsOriginalUrl(url))
        {
            ProbeOriginalSize(url);
            if (!_standby)
            {
                Toast("已切换到原画");
            }
        }
    }

    /// <summary>
    /// 原画体积探测：只发一发 <c>Range: bytes=0-0</c> 读总长，不拉正文。
    /// 结果按 url 认账（换条/换档/拆台后晚到的旧包一律丢掉），写进 <see cref="_originalSizeText"/> 后刷新详情页。
    /// </summary>
    private void ProbeOriginalSize(string url)
    {
        _originalSizeCts?.Cancel();
        _originalSizeCts?.Dispose();
        _originalSizeCts = null;
        _originalBytes = 0;
        _originalSizeUrl = url;
        _originalSizeText = string.Empty;

        var cts = new CancellationTokenSource();
        _originalSizeCts = cts;
        _ = Task.Run(async () =>
        {
            long bytes;
            try
            {
                bytes = await MediaProbe.ProbeTotalAsync(url, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 原画体积探测失败 " + ex.GetType().Name + " · " + ex.Message);
                return;
            }

            _ui.TryEnqueue(() =>
            {
                if (_tornDown || !ReferenceEquals(cts, _originalSizeCts) || cts.IsCancellationRequested
                    || !string.Equals(_originalSizeUrl, url, StringComparison.Ordinal))
                {
                    return;
                }

                _originalBytes = bytes;
                _originalSizeText = bytes > 0 ? ByteSize.Format(bytes) : string.Empty;
                SyncQualityMenu();
                if (_sidePage == SidePage.Detail)
                {
                    RefreshDetailPage();
                }

                // 切档那一下先报「已切换到原画」，体积晚到：补一句带体积的，别让用户以为没探到。
                // 幕外候场页不报——两页乒乓时它会跟着换档，那一声没人看得见还刷屏。
                if (bytes > 0 && !_standby && IsPlayingOriginal())
                {
                    Toast("原画 · " + _originalSizeText);
                }
            });
        }, cts.Token);
    }

    /// <summary>
    /// 按钮脸与菜单按"正在放哪一档"对齐：这条视频真有的档位键交给它（哪几行亮）、当前档交给脸
    /// （写进 Quality.CurrentLabel，脸上那条 x:Bind 自己会刷），那枚点从代码里摆——
    /// RadioMenuFlyoutItem 的点由绑定驱动时根本不渲染。
    /// 两份键表一律整份换掉，那五行是死档位表（XAML）。
    /// </summary>
    private void SyncQualityMenu()
    {
        IReadOnlyList<VideoQuality> items = Qualities?.Items ?? [];
        string current = CurrentQualityKey();
        // 本会话已判过原画播不出的这条：菜单那行置灰，别让人点了又原地失败一次。
        // 失败标记只在"当前页就是这条"时算数——重装页面时 ItemId 可能还没落，不能拿空串去比。
        string itemId = ItemId ?? string.Empty;
        bool originalBlocked = itemId.Length > 0 && _originalBlockedFor == itemId;
        Quality.Available = originalBlocked
            ? [.. items.Where(static q => q.Key != VideoQuality.OriginalKey).Select(static q => q.Key)]
            : [.. items.Select(static q => q.Key)];
        Quality.CurrentKey = current;
        Quality.CurrentLabel = items.FirstOrDefault(q => q.Key == current)?.Label ?? "清晰度";
        // 按钮脸带上原画体积（探到才有）：菜单标题不占位，这一行就是唯一的体积读数。
        if (current == VideoQuality.OriginalKey && _originalSizeText.Length > 0)
        {
            Quality.CurrentLabel += " · " + _originalSizeText;
        }

        if (QualityButton.Flyout is not MenuFlyout menu)
        {
            return;
        }

        foreach (object entry in menu.Items)
        {
            if (entry is RadioMenuFlyoutItem radio)
            {
                radio.IsChecked = radio.Tag?.ToString() == current;
            }
        }
    }

    /// <summary>这条地址是哪一档（切档那行日志用）：档位表里查一下，查不到就是"默认"那条。</summary>
    private string LabelOf(string url) =>
        (Qualities?.Items ?? []).FirstOrDefault(q => q.Url == url)?.Label ?? "默认";

    /// <summary>这条地址是不是原画档（档位表里认 url；认不出就不是）。</summary>
    private bool IsOriginalUrl(string url) =>
        (Qualities?.Items ?? []).FirstOrDefault(q => q.Url == url)?.Key == VideoQuality.OriginalKey;

    /// <summary>
    /// 播放器正在放/正在装的那条是不是原画。体积显示与失败回退都只认 <see cref="_playing"/>：
    /// 档位表里的 URL 是取数层拼的原文，而真正下发出去的那条可能被播放器/302 改写，
    /// 逐字比较个别节点上会不相等。
    /// </summary>
    private bool IsPlayingOriginal() => IsOriginalUrl(_playing);

    private void OnClearScreenToggled(object sender, RoutedEventArgs e)
    {
        _cleared = ((ToggleSwitch)sender).IsOn;
        Info.Visibility = _cleared || _articleMode ? Visibility.Collapsed : Visibility.Visible;
        RightRail.Visibility = _cleared ? Visibility.Collapsed : Visibility.Visible;
        MusicTileHost.Visibility = _cleared ? Visibility.Collapsed : Visibility.Visible;
        ClearedChanged?.Invoke(this, _cleared);   // 画在舞台之外的那几样（页面右缘刻度条）跟着收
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
            ApplyCommentPanelTopInset();   // 沉浸本来就开着时上面那发不发事件，这里补算一次
            return;
        }

        _immersiveBeforeFullscreen = Chrome.Immersive;
        Chrome.EnterFullscreen(window);
        Chrome.SetImmersive(true);
        ApplyCommentPanelTopInset();
    }

    /// <summary>
    /// 「稍后再看」开关：没加过的这一下加入（watchlater/upsert，action_type=1），
    /// 已在会话账里的这一下移除（watchlater/remove，remove_type=0）。形状是 2026-12-04
    /// WebView2 实录逐字对齐的（见 NativeFeed.WatchLaterAddAsync / WatchLaterRemoveAsync）。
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
            Toast("登录之后才能使用稍后再看");
            return;
        }

        bool add = !_watchLaterVideos.Contains(id);
        ToastBusy(add ? "正在加入稍后再看" : "正在移出稍后再看");
        (bool Ok, string Note) result;
        try
        {
            result = add
                ? await Douyin.Feed.WatchLaterAddAsync(id, CancellationToken.None)
                : await Douyin.Feed.WatchLaterRemoveAsync(id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            result = (false, "稍后再看操作失败：" + ex.Message);
        }

        if (_tornDown)
        {
            return;
        }

        if (result.Ok)
        {
            if (add)
            {
                _watchLaterVideos.Add(id);
            }
            else
            {
                _watchLaterVideos.Remove(id);
            }
        }

        SyncWatchLaterIcon();
        Toast(result.Note);
    }

    /// <summary>程序内全屏：状态在窗口外壳那边（Chrome），这里只翻开关；按钮点亮由 OnImmersiveChanged 接。</summary>
    private void OnImmersiveClick(object sender, RoutedEventArgs e) => Chrome.SetImmersive(!Chrome.Immersive);

    /// <summary>
    /// 沉浸（窗口内全屏）时面板顶到窗顶：标题行连同收起按钮会落在系统窗口按钮那一条上，
    /// 既重叠又点不动（那一条是非客户区拖动区）。把面板内容整体下移这么高，让标题行落到拖动条外。
    /// 数值与 MainWindow 的 Tall 标题栏（48）一致。
    /// </summary>
    private const double ImmersiveTopInset = 48;

    /// <summary>
    /// 评论面板内容要不要避开顶上那条系统拖动条：只在"沉浸 + 窗口没进真全屏"时要
    /// （真全屏没有那三颗窗口按钮）；其余情况恢复 XAML 里那份 12 的顶距。
    /// </summary>
    private void ApplyCommentPanelTopInset()
    {
        bool underCaptionBar = XamlRoot is not null
            && Chrome.Immersive
            && HostWindow().Presenter.Kind != AppWindowPresenterKind.FullScreen;
        CommentPanel.Padding = underCaptionBar
            ? new Thickness(16, 12 + ImmersiveTopInset, 16, 12)
            : new Thickness(16, 12, 16, 12);
    }

    /// <summary>沉浸态变了：把按钮点亮/收回——图标和外框的实际状态不许说两套话；右边那条边栏、评论区顶距跟着变。</summary>
    private void OnImmersiveChanged(bool on)
    {
        if (on)
        {
            ImmersiveIcon.Foreground = LitBarIconBrush;
        }
        else
        {
            ImmersiveIcon.ClearValue(IconElement.ForegroundProperty);
        }
        SyncCommentPaneForImmersive(on);
        ApplyCommentPanelTopInset();
    }

    /// <summary>
    /// 程序内全屏（沉浸）时，右侧那条上下文边栏（评论 / 详情 / AI抖音 / 合集）整条收起——
    /// 全屏只留视频，与外壳收顶栏、藏左栏同一条口径。状态在 <see cref="Chrome"/> 那边，
    /// 这里只跟着走：收起**不算用户改主意**，不写 <c>AppSettings().CommentsPaneOpen</c>；
    /// 退出沉浸按进之前记下的开合与页签原样还原（真全屏复用沉浸那套，所以进出都会走到这里）。
    /// 用户在沉浸里亲手开/关过面板的，<c>OnCommentClick</c> / <c>OnCommentCloseClick</c> 会把记录清掉，
    /// 退出时不再拿旧账替他做主。
    /// </summary>
    private void SyncCommentPaneForImmersive(bool on)
    {
        if (CommentSplit is null)
        {
            return;
        }

        if (on)
        {
            if (_paneOpenBeforeImmersive is null)
            {
                _paneOpenBeforeImmersive = CommentSplit.IsPaneOpen;
                _sidePageBeforeImmersive = CurrentSidePage;
            }

            if (CommentSplit.IsPaneOpen)
            {
                SetCommentPanel(false);
            }

            return;
        }

        if (_paneOpenBeforeImmersive is not bool wasOpen)
        {
            return;
        }

        _paneOpenBeforeImmersive = null;
        if (wasOpen)
        {
            SetCommentPanel(true, _sidePageBeforeImmersive);
        }
    }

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

        // ANGLE 出画口换手：主舞台那枚在小窗构造里会被摘掉（同一会话只能有一个出画口）
        // mpv 档：主舞台那枚 ANGLE 出口在小窗构造里已被摘掉；这块收起来，免得留一帧冻住
        StageFrame.Visibility = Visibility.Collapsed;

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
        Toast("小窗成功打开");
    }

    /// <summary>小窗关了：把播放器挂回主窗口这一页（页面已经在拆就不挂了）。</summary>
    private void OnMiniPlayerClosed()
    {
        _miniWindow = null;
        if (_tornDown)
        {
            return;
        }

        Video.SetMediaPlayer(_player.Mf);
        ApplyDecodingMode(reloadOnChange: false);   // 只是把软帧出口接回来，不必重开流
        UpdatePipIcon();
    }

    /// <summary>小窗开着就把那颗图标点亮：图标与实际状态不许说两套话。</summary>
    private void UpdatePipIcon()
    {
        if (_miniWindow is null)
        {
            PipIcon.ClearValue(IconElement.ForegroundProperty);
        }
        else
        {
            PipIcon.Foreground = LitBarIconBrush;
        }
    }

    /// <summary>屏上留一句话（2.5 秒后自己收；渐隐渐显由 OpacityTransition 做，连发不重播进场）。</summary>
    private void Toast(string text)
    {
        if (_tornDown)
        {
            return;
        }

        StageToastRing.IsActive = false;
        StageToastRing.Visibility = Visibility.Collapsed;
        StageToastText.Visibility = Visibility.Visible;
        StageToastText.Text = text;
        StageToast.Opacity = 1;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    /// <summary>进行中：一句话 + 转圈（文字里不留省略号，圈就是那个「…」）；结果回来由 Toast() 换掉。</summary>
    private void ToastBusy(string text)
    {
        if (_tornDown)
        {
            return;
        }

        StageToastText.Text = text;
        StageToastText.Visibility = Visibility.Visible;
        StageToastRing.Visibility = Visibility.Visible;
        StageToastRing.IsActive = true;
        StageToast.Opacity = 1;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // 点赞/收藏/发评论都是写接口：匿名 ttwid 没有 sessionid，必吃登录墙，等登录态再按真实报文接
    /// <summary>
    /// 点作者头像：带得上 sec_uid 就回抛给宿主开主页。
    /// 带不上就如实说——消息里那张分享卡的报文只有 uid 没有 sec_uid，
    /// 而 <c>user/profile/other</c> 只认 sec_user_id，硬去开只会拿到一个空主页。
    /// </summary>
    private void OnAuthorClick(object sender, RoutedEventArgs e) => OpenAuthor();

    /// <summary>信息对话框里的作者名也可点（官方那行就是入口）；先把对话框收掉，别挡在新页上面。</summary>
    private void OnInfoAuthorTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        try
        {
            VideoInfoDialog.Hide();   // WinUI 的 ContentDialog 没有 IsOpen，没开着时 Hide 也无害
        }
        catch (InvalidOperationException)
        {
        }

        OpenAuthor();
    }

    private void OpenAuthor()
    {
        string secUid = AuthorSecUid ?? string.Empty;
        if (secUid.Length == 0)
        {
            Toast("打开主页失败");
            return;
        }

        AuthorOpenRequested?.Invoke(this, new AuthorOpenEventArgs(secUid, Author ?? string.Empty));
    }

    /// <summary>点音频入口块：带得上 music_id 就回抛宿主开音乐页；这条没解出 BGM 就如实说（块本来也该是藏着的）。</summary>
    private void OnMusicClick(object sender, RoutedEventArgs e)
    {
        string musicId = MusicId ?? string.Empty;
        if (musicId.Length == 0)
        {
            Toast("打开音乐页面失败");
            return;
        }

        MusicOpenRequested?.Invoke(this, new MusicOpenEventArgs(musicId));
    }

    private void OnLikeClick(object sender, RoutedEventArgs e) => _ = ToggleLikeAsync();

    /// <summary>
    /// 点赞：走真接口（commit/item/digg，形状照页面自己的 JS），服务端说成就换实心红心、失败把服务端原话弹出来。
    /// 本机账按"意图"落：连续同向点击时回执的 is_digg 会落在上一拍（刷子排队的上一发先被应用），
    /// 不能当最终态；成对发完后的最终态等于意图。本会话点过的记在 _likedVideos 里，换台回来还认得。
    /// </summary>
    private async Task ToggleLikeAsync()
    {
        if (_tornDown || _likeBusy)
        {
            return;
        }

        string id = ItemId ?? string.Empty;
        if (id.Length == 0)
        {
            Toast("这条还没拿到 id，赞不了");
            return;
        }

        if (NoAccount)
        {
            Toast("登录之后才能点赞");
            return;
        }

        _likeBusy = true;
        try
        {
            bool like = !_likedVideos.Contains(id);
            ToastBusy(like ? "正在点赞" : "正在取消赞");
            (bool ok, bool liked, _) = await Douyin.Feed.LikeAsync(id, like, CancellationToken.None);
            if (_tornDown)
            {
                return;
            }

            // 连续同向点击时回执的 is_digg 会落在上一拍（刷子排队的上一发先被应用），不能当最终态；
            // 成对发完后的最终态等于意图，所以本机账按 like 落、不按 liked。is_digg 留给日志对账。
            MfLog.Write($"app: 点赞 intent={(like ? "赞" : "取消")} ok={ok} is_digg={liked}");
            if (ok)
            {
                if (like)
                {
                    _likedVideos.Add(id);
                    // 热力图的“点赞”那格：只认赞上去这一下（取消赞不扣），且只算本应用里点出来的。
                    UsageStore.AddLike();
                }
                else
                {
                    _likedVideos.Remove(id);
                }
            }

            if (string.Equals(ItemId ?? string.Empty, id, StringComparison.Ordinal))
            {
                RefreshRail();
            }

            Toast(ok ? (like ? "点赞成功" : "已取消点赞") : "点赞失败");
        }
        finally
        {
            _likeBusy = false;
        }
    }

    /// <summary>评论按钮：面板开着的就收起，没开的就展开并取第一页。</summary>
    private void OnCommentClick(object sender, RoutedEventArgs e)
    {
        // 面板开着但停在别的页（详情 / AI / 合集）：这一下是把评论叫出来，不是收起（收起由右上角那枚 × 负责）
        if (CommentSplit.IsPaneOpen && _sidePage != SidePage.Comments)
        {
            SetCommentPanel(true);
            return;   // 只是切页签，不算用户改了开合，不写记忆
        }

        bool open = !CommentSplit.IsPaneOpen;
        _paneOpenBeforeImmersive = null;         // 用户亲手开/关过：退出沉浸别再拿进之前那笔账替他做主
        SetCommentPanel(open);
        AppSettings().CommentsPaneOpen = open;   // 只有用户亲手点的这一下写进记忆
    }

    /// <summary>面板右上角那颗 ×：收起，并记住用户这次的选择。</summary>
    private void OnCommentCloseClick(object sender, RoutedEventArgs e)
    {
        _paneOpenBeforeImmersive = null;   // 同上：用户亲手收起，退出沉浸不再自动打开
        SetCommentPanel(false);
        AppSettings().CommentsPaneOpen = false;
    }

    /// <summary>评论面板是否展开（宿主处理滚轮时判断落点用）。</summary>
    public bool IsCommentsPaneOpen => CommentSplit.IsPaneOpen;

    /// <summary>
    /// 手柄滚评论：按像素滚一段（正＝往下翻，负＝往上翻），夹在 0..可滚高度之间。
    /// 回"有没有真的滚起来"——顶到顶/底时回 false，调用方据此给一发"顶住"的震动，
    /// 免得用户以为手柄失灵。评论面板没开时不动。
    /// </summary>
    public bool ScrollCommentsBy(double pixels)
    {
        if (!IsCommentsPaneOpen || pixels == 0)
        {
            return false;
        }

        double max = Math.Max(0, CommentScroll.ScrollableHeight);
        double target = Math.Clamp(CommentScroll.VerticalOffset + pixels, 0, max);
        if (Math.Abs(target - CommentScroll.VerticalOffset) < 0.5)
        {
            return false;
        }

        CommentScroll.ScrollTo(0, target, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
        return true;
    }

    /// <summary>评论面板展开宽度：面板贴着舞台右缘，落在这一条上的滚轮归评论列表。</summary>
    public double CommentsPaneWidth => CommentSplit.OpenPaneLength;



    /// <summary>外部宿主（分享卡详情页）进门就把评论面板展开：用户点分享卡多半是来看评论的。</summary>
    public void OpenCommentsPanel() => SetCommentPanel(true);

    /// <summary>信息区那条合集上点了一下：展开右侧面板并切到「合集」页（面板在本控件里，不走导航）。</summary>
    public void OpenMixPanel() => SetCommentPanel(true, SidePage.Mix);

    /// <summary>评论面板开合真的变了：宿主拿它把开合状态持久化到另一页（推荐页两页轮流上场）。</summary>
    public event EventHandler<bool>? CommentsPaneChanged;

    /// <summary>清屏开着没：信息区 + 右侧竖排 + 音频块一起收掉的那一档。</summary>
    public bool IsCleared => _cleared;

    /// <summary>清屏状态变了。页面右缘那列播放列表刻度条画在舞台之外，得跟着这一档一起收——
    /// 清屏之后画面外不该留任何程序的东西。</summary>
    public event EventHandler<bool>? ClearedChanged;

    /// <summary>
    /// 分享卡详情 / @通知：来源评论按 cid 置顶——评论列表里找到那一行后移到最上面、卡头显示“置顶”。
    /// 这一行仍是普通评论卡（头像/正文/图/赞/回复都在），只是位置和标记不同。
    /// 接口没回这条（或还没取到）时先用通知/分享消息自带的内容兜底摆一条，不会把来源评论弄丢。
    /// <paramref name="itemId"/> 是这条置顶所属的视频：x:Bind 把 ItemId 落下来的那一拍 SwitchItem
    /// 会清账面，条 id 对得上才保留（见 <see cref="SwitchItem"/>）。
    /// 换条时宿主重新喂一次，没有来源评论的条目用 <see cref="ClearPinnedComment"/>。
    /// </summary>
    public void SetPinnedComment(string itemId, string commentId, string author, string text, string imageUrl, string authorSecUid = "")
    {
        string id = commentId ?? string.Empty;
        _pinnedItemId = itemId ?? string.Empty;
        _pinnedAuthor = author ?? string.Empty;
        _pinnedText = text ?? string.Empty;
        _pinnedImageUrl = imageUrl ?? string.Empty;
        _pinnedAuthorSecUid = authorSecUid ?? string.Empty;
        if (!string.Equals(_pinnedCommentId, id, StringComparison.Ordinal))
        {
            RemovePinnedFallbackRow();
            UnpinCommentRow();
            _pinnedCommentId = id;
            _pinnedReplyRevealKey = string.Empty;
        }

        ApplyPinnedCommentRow();
        if (CommentSplit.IsPaneOpen && !_tornDown)
        {
            // 面板已经开着时，SwitchItem 那一发第一页多半在置顶 cid 落地之前就发出去了（没带 insert_ids）：
            // 这里用 insert_ids 重取一次第一页，让服务端把目标评论（或它的所属一级楼）排回来。
            _ = LoadCommentsAsync(reset: true);
            _ = EnsurePinnedCommentLoadedAsync();
        }
    }

    public void ClearPinnedComment()
    {
        _pinnedItemId = string.Empty;
        _pinnedReplyRevealKey = string.Empty;
        _pinnedCommentId = string.Empty;
        _pinnedAuthor = string.Empty;
        _pinnedText = string.Empty;
        _pinnedImageUrl = string.Empty;
        _pinnedAuthorSecUid = string.Empty;
        RemovePinnedFallbackRow();
        UnpinCommentRow();
    }

    /// <summary>
    /// 列表里找到置顶那条就移到最上面并打上标记，同时把兜底行撤掉；
    /// 还没取到就保证兜底行在最上面（见 LoadCommentsAsync 每页落地后调用）。
    /// </summary>
    private void ApplyPinnedCommentRow()
    {
        if (_pinnedCommentId.Length == 0)
        {
            return;
        }

        ViewModels.CommentRowViewModel? hit = CommentRows.FirstOrDefault(
            r => !ReferenceEquals(r, _pinnedFallbackRow) && r.Id == _pinnedCommentId);
        bool pinnedIsReply = false;
        if (hit is null)
        {
            // @通知的 cid 可能是一条二级回复：服务端用 insert_ids 把它所属的一级楼排到第一页，
            // 并在楼的 reply_comment 预览里带上这枚 cid。按预览反查，置顶整楼而不是另造一条假评论。
            hit = CommentRows.FirstOrDefault(
                r => !ReferenceEquals(r, _pinnedFallbackRow) && r.ReplyPreviewIds.Contains(_pinnedCommentId));
            pinnedIsReply = hit is not null;
        }

        if (hit is null)
        {
            ShowPinnedFallbackRow();
            return;
        }

        RemovePinnedFallbackRow();
        int at = CommentRows.IndexOf(hit);
        if (at > 0)
        {
            CommentRows.Move(at, 0);
            ResetCommentScroll();
        }

        hit.SetPinned(true);
        if (pinnedIsReply)
        {
            _ = EnsurePinnedReplyVisibleAsync(hit, _pinnedCommentId);
        }
    }

    /// <summary>
    /// 置顶的是二级回复：把整楼回复展开到那一条，让 @ 直接看得见（用户从 @ 通知进来时要求的效果）。
    /// 回复可能不止一页：从当前游标继续翻，最多 5 页；目标所在链上的父回复一并展开。
    /// </summary>
    private async Task EnsurePinnedReplyVisibleAsync(ViewModels.CommentRowViewModel row, string targetCid)
    {
        string item = ItemId ?? string.Empty;
        if (_tornDown || item.Length == 0 || row.Id.Length == 0 || targetCid.Length == 0)
        {
            return;
        }

        string key = row.Id + ":" + targetCid;
        if (string.Equals(_pinnedReplyRevealKey, key, StringComparison.Ordinal))
        {
            return;
        }

        _pinnedReplyRevealKey = key;
        bool started = row.ReplyItems.Count == 0;
        if (started && !row.BeginRepliesLoad())
        {
            _pinnedReplyRevealKey = string.Empty;
            return;
        }

        try
        {
            if (row.ReplyItems.Count > 0 && row.ReplyCursor == 0)
            {
                // 已经取过且没有续页：不再重取第一页（会把回复重复铺一遍），直接摆出已有的树
                ExpandReplyAncestors(row, targetCid);
                FillReplyRows(row);
                row.CompleteRepliesLoad();
                return;
            }

            long cursor = row.ReplyItems.Count > 0 ? row.ReplyCursor : 0;
            for (int page = 0; page < 5 && !row.ReplyItems.Any(r => r.Id == targetCid); page++)
            {
                long asked = cursor;
                ReplyPage replyPage = await Task.Run(
                    () => Douyin.Feed.CommentRepliesAsync(item, row.Id, cursor, 20, CancellationToken.None));
                if (_tornDown || !CommentRows.Contains(row)
                    || !string.Equals(_pinnedCommentId, targetCid, StringComparison.Ordinal))
                {
                    return;
                }

                if (asked == 0)
                {
                    row.ReplyItems.Clear();
                }

                row.ReplyItems.AddRange(replyPage.Items);
                row.SetReplyPage(replyPage.Cursor, replyPage.HasMore && replyPage.Items.Count > 0, replyPage.Total, loading: false);
                if (!replyPage.HasMore || replyPage.Items.Count == 0 || replyPage.Cursor == asked)
                {
                    break;
                }

                cursor = replyPage.Cursor;
            }

            if (row.ReplyItems.Count == 0)
            {
                row.FailRepliesLoad();
                _pinnedReplyRevealKey = string.Empty;
                return;
            }

            ExpandReplyAncestors(row, targetCid);
            FillReplyRows(row);
            row.CompleteRepliesLoad();
        }
        catch (Exception ex)
        {
            row.FailRepliesLoad();
            _pinnedReplyRevealKey = string.Empty;
            MfLog.Write("app: 展开置顶回复出错 " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>把目标回复上面那串父回复都标成展开，FillReplyRows 才会把目标铺到可见的层。</summary>
    private static void ExpandReplyAncestors(ViewModels.CommentRowViewModel row, string targetCid)
    {
        var byId = row.ReplyItems
            .Where(static r => r.Id.Length > 0)
            .GroupBy(static r => r.Id)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.Ordinal);
        if (!byId.TryGetValue(targetCid, out ReplyItem? target))
        {
            return;
        }

        string cur = target.ReplyToId;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (cur.Length > 0 && seen.Add(cur) && byId.TryGetValue(cur, out ReplyItem? parent))
        {
            row.ExpandedReplyIds.Add(parent.Id);
            cur = parent.ReplyToId;
        }
    }

    /// <summary>接口里没有这条时的兜底：用分享消息自带的作者/正文/图拼一条普通评论行，置顶显示。</summary>
    private void ShowPinnedFallbackRow()
    {
        if (_pinnedFallbackRow is not null || _pinnedCommentId.Length == 0
            || CommentRows.Any(r => r.Id == _pinnedCommentId))
        {
            return;
        }

        CommentImageItem[] images = _pinnedImageUrl.Length > 0
            ? [new CommentImageItem(_pinnedImageUrl, _pinnedImageUrl, 0, 0)]
            : [];

        var row = new ViewModels.CommentRowViewModel(
            _pinnedAuthor.Length > 0 ? _pinnedAuthor : "抖音用户",
            _pinnedText,
            string.Empty,
            _pinnedCommentId,
            string.Empty,
            0,
            images,
            null,
            0,
            false,
            authorSecUid: _pinnedAuthorSecUid,
            mentions: SelfMentions(_pinnedText));
        row.SetPinned(true);
        _pinnedFallbackRow = row;
        CommentRows.Insert(0, row);
    }

    /// <summary>
    /// 兜底行没有接口的 <c>text_extra</c>，只能拿通知正文里的 <c>@我的昵称</c> 自己切一段：
    /// 只有和一整枚昵称逐字相等、后面不是名字字符（更长的人名不会误命中）时才给 sec_uid。
    /// @通知必然是"我"被提到；分享卡正文里碰巧带了 @我 的，链到自己也没错。
    /// </summary>
    private static IReadOnlyList<CommentMentionItem> SelfMentions(string text)
    {
        string nickname = Douyin.Feed.MyNickname;
        string secUid = Douyin.Feed.MySecUid;
        if (text.Length == 0 || nickname.Length == 0 || secUid.Length == 0)
        {
            return [];
        }

        List<CommentMentionItem>? list = null;
        string needle = "@" + nickname;
        int at = text.IndexOf(needle, StringComparison.Ordinal);
        while (at >= 0)
        {
            int end = at + needle.Length;
            if (end == text.Length || !IsNameChar(text[end]))
            {
                (list ??= []).Add(new CommentMentionItem(at, end, secUid, Douyin.Feed.MyUid));
            }

            at = text.IndexOf(needle, at + 1, StringComparison.Ordinal);
        }

        return list ?? [];
    }

    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private void RemovePinnedFallbackRow()
    {
        if (_pinnedFallbackRow is null)
        {
            return;
        }

        CommentRows.Remove(_pinnedFallbackRow);
        _pinnedFallbackRow = null;
    }

    private void UnpinCommentRow()
    {
        foreach (ViewModels.CommentRowViewModel row in CommentRows)
        {
            row.SetPinned(false);
        }
    }

    /// <summary>置顶的那条不在第一页：顺着续页往下找（最多 8 页），找到就移上去。</summary>
    private async Task EnsurePinnedCommentLoadedAsync()
    {
        string target = _pinnedCommentId;
        string item = ItemId ?? string.Empty;
        if (target.Length == 0 || item.Length == 0)
        {
            return;
        }

        int loads = 0;
        for (int attempt = 0; attempt < 40 && loads < 3; attempt++)
        {
            if (_tornDown || !string.Equals(_pinnedCommentId, target, StringComparison.Ordinal)
                || !string.Equals(ItemId ?? string.Empty, item, StringComparison.Ordinal))
            {
                return;
            }

            if (_commentLoading)
            {
                await Task.Delay(200);
                continue;
            }

            if (CommentRows.Any(r => !ReferenceEquals(r, _pinnedFallbackRow)
                    && (r.Id == target || r.ReplyPreviewIds.Contains(target))))
            {
                ApplyPinnedCommentRow();
                return;
            }

            if (!_commentHasMore)
            {
                return;
            }

            _ = LoadCommentsAsync(reset: false);
            loads++;
            await Task.Delay(450);
        }
    }

    /// <summary>宿主换页时把评论面板收起来（双舞台保持开合状态一致）。</summary>
    public void CloseCommentsPanel() => SetCommentPanel(false);

    /// <summary>
    /// 按共享设置恢复评论面板：null = 用户还没手动开/关过，保持入口默认；
    /// true/false = 用户手动选过，换条/回场都照办。这里只改面板，不写回设置。
    /// 直接改 <see cref="CommentSplit"/> 而不走 <see cref="SetCommentPanel"/>：Bind 发生在
    /// Resume 之前（此时 <c>_tornDown=true</c>），SetCommentPanel 会被拆台守卫挡掉；
    /// Rearm 随后会按"面板开着"补取当前条目的评论。
    /// </summary>
    private void ApplyCommentsPreference()
    {
        // 沉浸中一律不许面板自己弹出来（换条、回场这两条路都会走到这里）：全屏只留视频，
        // 退出沉浸时由 SyncCommentPaneForImmersive 按进之前那笔账还原。
        if (Chrome.Immersive)
        {
            return;
        }

        if (AppSettings().CommentsPaneOpen is not bool open || open == CommentSplit.IsPaneOpen)
        {
            return;
        }

        CommentSplit.IsPaneOpen = open;
        CommentsPaneChanged?.Invoke(this, open);
    }

    /// <summary>
    /// 面板开合。开＝每次都从顶上开始看；里面要是别的视频的评论（或一条没有），就先取第一页。
    /// 关＝留着已经取到的行，下次开还是这条就直接看（换条时 SwitchItem 会把账面清掉）。
    /// 开合与挤压动画交给 SplitView 内联模式（2026-10-17 按用户要求换成 SplitView.Pane）：
    /// 面板从右滑入、内容整体让位（模板自带 0.2s 样条），不再手改 Margin。
    /// </summary>
    /// <summary>
    /// 开合右侧面板。<paramref name="mixPage"/>=true 时顺便把页签切到「合集」。
    /// 面板本来就开着也要切（用户可能在评论页上点了信息区那条合集）。
    /// </summary>
    private void SetCommentPanel(bool open, SidePage page = SidePage.Comments)
    {
        if (_tornDown)
        {
            return;
        }

        if (!open && CommentMentionFlyout.IsOpen)
        {
            CommentMentionFlyout.Hide();
        }

        bool comments = page == SidePage.Comments;
        if (open)
        {
            SelectSidePage(page);
        }

        if (open == CommentSplit.IsPaneOpen)
        {
            // 缓存页回场/换条后重开：面板还开着，但账面是上一条的（SwitchItem 已把行清空），重取第一页。
            // 只有评论页要重取——合集页那一本自己按 MixId 认账。
            if (open && comments && (_commentRowsEpoch != CommentSnapshotCacheHub.Epoch || _commentFor != ItemId))
            {
                if (!TryRestoreCommentSnapshot(ItemId ?? string.Empty))
                {
                    ResetCommentScroll();
                    _commentCursor = 0;
                    _commentHasMore = true;
                    _ = LoadCommentsAsync(reset: true, allowDisk: true);
                }
            }

            return;
        }

        // 诊断：面板翻转相位标记——与 stage-frame: SizeChanged / native-resize: applied 对齐，
        // 判视频跳转发生在动画开始(flip 时刻)还是结束(flip+0.2s)。验证完删除。
        MfLog.Write($"app: 面板相位 flip open={open} 翻前宿主={VideoHost.ActualWidth:F0}x{VideoHost.ActualHeight:F0}");
        CommentSplit.IsPaneOpen = open;
        if (!open)
        {
            CancelCommentRequest();
            CancelCommentPrefetch();
            HideCommentSkeleton();
        }
        if (open)
        {
            ResetCommentScroll();
            _ui.TryEnqueue(LogSideTabsState);   // 面板铺开这一拍把四条页签的实际状态记一行（诊断用）
            if (comments && (_commentRowsEpoch != CommentSnapshotCacheHub.Epoch || _commentFor != ItemId))
            {
                if (!TryRestoreCommentSnapshot(ItemId ?? string.Empty))
                {
                    _commentCursor = 0;
                    _commentHasMore = true;
                    _ = LoadCommentsAsync(reset: true, allowDisk: true);
                }
            }

            if (comments)
            {
                _ = EnsurePinnedCommentLoadedAsync();
            }
        }
        else
        {
            HideUserCard();   // 面板收起：弹在评论上的那张资料卡跟着收
        }

        CommentsPaneChanged?.Invoke(this, open);
    }

    // ===== 右侧面板的四页（评论 / 详情 / AI抖音 / 合集） =====

    /// <summary>页签切到哪一页（面板开不开由调用方管；这里只落页签与各页的显隐）。</summary>
    private void SelectSidePage(SidePage page)
    {
        SelectorBarItem target = page switch
        {
            SidePage.Mix => MixTab,
            SidePage.Detail => DetailTab,
            SidePage.Ai => AiTab,
            _ => CommentsTab,
        };

        if (SideTabs is not null && !ReferenceEquals(SideTabs.SelectedItem, target))
        {
            SideTabs.SelectedItem = target;   // 会再触发 OnSideTabChanged
        }

        ApplySidePage(page);
    }

    private void OnSideTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) =>
        ApplySidePage(CurrentSidePage);

    /// <summary>页签现在指着哪一页（按控件认，不另记一笔——两处账容易走岔）。</summary>
    private SidePage CurrentSidePage =>
        ReferenceEquals(SideTabs?.SelectedItem, MixTab) ? SidePage.Mix
        : ReferenceEquals(SideTabs?.SelectedItem, DetailTab) ? SidePage.Detail
        : ReferenceEquals(SideTabs?.SelectedItem, AiTab) ? SidePage.Ai
        : SidePage.Comments;

    /// <summary>
    /// 换到哪一页。<see cref="SidePages"/> 里始终只挂当前这一页（换页＝换 Children），
    /// 动画由 XAML 里挂好的系统内容转场预设（<c>ContentThemeTransition</c>）自己演：
    /// 新页从 <c>HorizontalOffset</c> 指的那一侧滑进来并淡入，旧页摘掉。
    /// 方向按页签次序（<see cref="SidePage"/> 的次序就是页签次序）：往后点从右边进、往回点从左边进。
    /// </summary>
    private void ApplySidePage(SidePage page)
    {
        if (CommentListHost is null || CommentComposer is null || MixPage is null
            || DetailPage is null || AiSidePage is null)
        {
            return;
        }

        if (page != SidePage.Comments && CommentMentionFlyout is not null && CommentMentionFlyout.IsOpen)
        {
            CommentMentionFlyout.Hide();
        }

        UIElement next = page switch
        {
            SidePage.Mix => MixPage,
            SidePage.Detail => DetailPage,
            SidePage.Ai => AiSidePage,
            _ => CommentsPage,
        };

        // 同一页再叫一遍不重演（SelectSidePage 拨页签会先让 SelectionChanged 走一遍，这里被叫两次）
        if (page != _sidePage)
        {
            // 旧页马上要被摘下：挂在上面的骨架填充 Storyboard 不会再有 Completed，就地收尾
            //（停表 + 收骨架 + 真内容摆回不透明），下次回来就是干净的已加载态
            if (_commentSkeletonFill)
            {
                EndCommentSkeletonFill();
            }

            if (_mixSkeletonFill)
            {
                EndMixSkeletonFill();
            }

            ShowSidePage(next, page, animate: IsLoaded);
        }

        _sidePage = page;

        switch (page)
        {
            case SidePage.Mix:
                EnsureMixPage();
                break;
            case SidePage.Detail:
                RefreshDetailPage();
                break;
            case SidePage.Ai:
                RefreshAiPage();
                break;
        }

        // 自动滚底那台表只在 AI 页上跑
        if (page == SidePage.Ai)
        {
            StartAiSideScroll();
        }
        else
        {
            _aiSideScroll?.Stop();
        }
    }

    /// <summary>
    /// 把 <paramref name="next"/> 摆成 <see cref="SidePages"/> 唯一的子元素，并按方向手摆一发滑入
    /// （<see cref="SidePageEnter"/>：X 从 ±距离 补到 0、同时淡入）。被摘下来的那一页滚动器会从 0 重新量，
    /// 所以离开前先记账。
    ///
    /// **为什么不用 ChildrenTransitions + ContentThemeTransition**：那枚系统内容转场在“跟着窗口改尺寸”
    /// 的容器上会被重演——拖窗口时整页频闪（用户主页那边已二分确认，见 HANDOVER §157）。手摆只在换页这一拍跑。
    /// </summary>
    private void ShowSidePage(UIElement next, SidePage page, bool animate)
    {
        SaveSideScroll(_sidePage);

        foreach (UIElement child in SidePages.Children)
        {
            if (!ReferenceEquals(child, next))
            {
                child.Visibility = Visibility.Collapsed;
            }
        }

        next.Visibility = Visibility.Visible;

        SidePageEnter.Stop();

        FrameworkElement? incoming = next as FrameworkElement;
        bool slide = animate && incoming is not null && SidePages.ActualWidth > 0;
        TranslateTransform? shift = null;
        if (slide)
        {
            // 距离按面板当下的宽度取（窄了也不至于只挪几像素）；正＝从右侧滑进来，负＝从左侧。
            double distance = Math.Clamp(SidePages.ActualWidth * 0.18, 24, 72);
            shift = new TranslateTransform { X = (int)page > (int)_sidePage ? distance : -distance };
            incoming!.RenderTransform = shift;
            incoming.Opacity = 0;
        }
        else if (incoming is not null)
        {
            // 首帧 / 未上屏：只落位，不演；顺手把上一次可能留下的位移与透明度收干净
            incoming.RenderTransform = null;
            incoming.Opacity = 1;
        }

        SidePages.Children.Clear();
        SidePages.Children.Add(next);

        if (slide)
        {
            ShowSideClip();   // 滑入那两帧会画到面板留白与视频上：只在这一段裁
            Storyboard.SetTarget(SidePageEnter.Children[0], shift);
            Storyboard.SetTarget(SidePageEnter.Children[1], next);
            SidePageEnter.Begin();
        }

        RestoreSideScroll(page);
    }

    /// <summary>滑入跑完：把临时挂在页上的位移与透明度收干净（X 已到 0，摘掉不会跳）。</summary>
    private void OnSidePageEnterCompleted(object? sender, object e)
    {
        SidePageEnter.Stop();

        foreach (UIElement child in SidePages.Children)
        {
            if (child is FrameworkElement element)
            {
                element.Opacity = 1;
                element.RenderTransform = null;
            }
        }
    }

    /// <summary>
    /// 滑入那两帧会画到面板留白与视频上：只在这一段裁，300ms 后由 <c>_sideClipTimer</c> 摘掉。
    /// **不要常挂**：拖窗口时每帧换一枚 RectangleGeometry 会把整棵子树反复重裁，正是频闪的老病根
    /// （用户主页那次二分，见 HANDOVER §157）。
    /// </summary>
    private void ShowSideClip()
    {
        if (SidePages.ActualWidth <= 0 || SidePages.ActualHeight <= 0)
        {
            return;
        }

        SidePages.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, SidePages.ActualWidth, SidePages.ActualHeight),
        };

        _sideClipTimer.Stop();
        _sideClipTimer.Start();
    }

    /// <summary>离开某一页之前记下它滚到哪了（没滚过就清掉那一笔）。</summary>
    private void SaveSideScroll(SidePage page)
    {
        double offset = page switch
        {
            SidePage.Comments => CommentScroll?.VerticalOffset ?? 0,
            SidePage.Mix => MixScroll?.VerticalOffset ?? 0,
            SidePage.Ai => AiSideScroll?.VerticalOffset ?? 0,
            _ => 0,
        };

        if (offset > 0.5)
        {
            _sideScrollOffsets[page] = offset;
        }
        else
        {
            _sideScrollOffsets.Remove(page);
        }
    }

    /// <summary>
    /// 把记下的滚动位置摆回去。等两跳是给滚动器留量范围的时间——新页刚进树时 ScrollableHeight 还是 0，
    /// 这一拍摆会被夹回 0。
    /// </summary>
    private void RestoreSideScroll(SidePage page)
    {
        if (!_sideScrollOffsets.TryGetValue(page, out double offset))
        {
            return;
        }

        string? item = ItemId;
        int epoch = CommentSnapshotCacheHub.Epoch;
        _ui.TryEnqueue(() => _ui.TryEnqueue(() =>
        {
            if (_tornDown || ItemId != item || _sidePage != page || !CommentSplit.IsPaneOpen
                || epoch != CommentSnapshotCacheHub.Epoch || !_sideScrollOffsets.TryGetValue(page, out double current)
                || current != offset) return;

            SidePages.UpdateLayout();
            switch (page)
            {
                case SidePage.Comments:
                    double commentMax = CommentScroll.ScrollableHeight;
                    if (commentMax > 0.5)
                    {
                        CommentScroll.ScrollTo(0, Math.Min(offset, commentMax),
                            new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
                    }

                    break;

                case SidePage.Mix:
                    double mixMax = MixScroll.ScrollableHeight;
                    if (mixMax > 0.5)
                    {
                        MixScroll.ChangeView(null, Math.Min(offset, mixMax), null, true);
                    }

                    break;

                case SidePage.Ai:
                    double aiMax = AiSideScroll.ScrollableHeight;
                    if (aiMax > 0.5)
                    {
                        AiSideScroll.ChangeView(null, Math.Min(offset, aiMax), null, true);
                    }

                    break;
            }
        }));
    }

    /// <summary>
    /// 页签条的实际状态（诊断用）：条目数、逐条的文案/可见性/实际宽高、条本身宽高。
    /// 只报事实，不修东西——页面出现"只剩一枚页签"时先看这一行，分清是没条目、没文案还是没 realize。
    /// </summary>
    private void LogSideTabsState()
    {
        if (SideTabs is null)
        {
            return;
        }

        var parts = new List<string>(SideTabs.Items.Count);
        foreach (var item in SideTabs.Items)
        {
            parts.Add($"[{item.Text}|{item.Visibility}|{item.ActualWidth:F0}x{item.ActualHeight:F0}]");
        }

        MfLog.Write($"app: 页签 count={SideTabs.Items.Count} bar={SideTabs.ActualWidth:F0}x{SideTabs.ActualHeight:F0} " + string.Join(" ", parts));
    }

    /// <summary>
    /// 合集页签跟着当前条走：不在任何合集里就整枚收起（并清掉那一页的账）。
    /// 面板正停在合集页时把它叫回评论页——不能把用户留在一枚已经收起的页签上。
    /// </summary>
    private void RefreshMixTab()
    {
        if (MixTab is null)
        {
            return;
        }

        bool has = (MixId ?? string.Empty).Length > 0;
        MixTab.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        RefreshMixCollectButton();

        if (!has)
        {
            _mixPanelFor = string.Empty;
            _mixRows.Clear();
            HideMixSkeleton();
            _mixPanelTopCursor = 0;
            _mixPanelPlayText = string.Empty;
            if (_sidePage == SidePage.Mix && CommentSplit is not null && CommentSplit.IsPaneOpen)
            {
                SelectSidePage(SidePage.Comments);
            }
        }
    }

    /// <summary>详情页：把舞台手上已有的字段摊成「标签 / 值」，不取数。</summary>
    private void RefreshDetailPage()
    {
        if (DetailPage is null)
        {
            return;
        }

        string author = Author ?? string.Empty;
        string mixTitle = MixTitle ?? string.Empty;
        string mixProgress = MixProgress ?? string.Empty;
        string mix = mixTitle.Length == 0
            ? string.Empty
            : mixProgress.Length > 0 ? $"{mixTitle} · {mixProgress}" : mixTitle;

        // 「压缩方式」只在视频流上摆：解析中显示 ProgressRing；解析完成但认不出时保留头部，用「—」占位。
        bool video = _playing.Length > 0
            && !_playing.StartsWith(ImageScheme, StringComparison.Ordinal)
            && !IsArticleSource(_playing);
        string codec = !video
            ? string.Empty
            : _videoCodecBusy
                ? string.Empty
                : _videoCodecInfo.Length > 0 ? _videoCodecInfo : "—";

        // 原画体积：只有正在播原画那条、且探测回来了才摆（探测不改变播放，只是这一行字）
        string originalSize = IsPlayingOriginal() ? _originalSizeText : string.Empty;

        // 规格标签与清晰度标签都只认「当前正在播的那条流」：以 _playing 在档位表里认档。
        // 切档换流后 _playing 一变，两枚规格标签与那一排清晰度标签（当前档主题色实底）一起跟着变；
        // 认档与格式化都在 VideoDetailPanel 里，两档舞台共用同一份。
        DetailPage.SetContent(
            Desc ?? string.Empty,
            [
                new VideoDetailRow("作者", author.Length > 0 ? "@" + author : string.Empty),
                new VideoDetailRow("发布", TimeText ?? string.Empty),
                new VideoDetailRow("时长", FormatDuration(DurationMs)),
                new VideoDetailRow("压缩方式", codec, video && _videoCodecBusy),
                new VideoDetailRow("音频", _audioInfo),
                new VideoDetailRow("原画体积", originalSize),
                new VideoDetailRow("点赞", FormatExact(DiggRaw)),
                new VideoDetailRow("评论", FormatExact(CommentRaw)),
                new VideoDetailRow("收藏", FormatExact(CollectRaw)),
                new VideoDetailRow("分享", FormatExact(ShareRaw)),
                new VideoDetailRow("音乐", Music ?? string.Empty),
                new VideoDetailRow("合集", mix),
                new VideoDetailRow("视频 ID", ItemId ?? string.Empty),
                new VideoDetailRow("作者 ID", AuthorId ?? string.Empty),
                new VideoDetailRow("sec_uid", AuthorSecUid ?? string.Empty),
            ],
            Qualities, _playing, Source);
    }

    /// <summary>毫秒 → 「01:23」/「1:02:03」；0 或负数给空串（详情页那一行就不摆）。</summary>
    private static string FormatDuration(int ms)
    {
        if (ms <= 0)
        {
            return string.Empty;
        }

        TimeSpan span = TimeSpan.FromMilliseconds(ms);
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes:00}:{span.Seconds:00}";
    }

    /// <summary>精确计数（详情页看的是真数，不是「6w」那个格式）。0 当没有。</summary>
    private static string FormatExact(int value) => value > 0 ? value.ToString("N0") : string.Empty;

    // 原先这里有一行 QualityLine()：「1080P（可选 1080P / 720P / 540P）」那种文字。
    // 已撤：每档一枚标签、当前档主题色实底，全部由 VideoDetailPanel.QualityTagsOf 摊（见那一页）。

    // ===== AI抖音页（跟着当前这条视频走：官方那块窄面板） =====

    /// <summary>
    /// 换本账时把订阅挪过去：忙碌态一变就重算输入行/发送钮（这两个按 <c>IsBusy</c> 收放，
    /// 而 <c>IsBusy</c> 不在 XAML 上直接绑，省得为它单开一枚转换器）。
    /// </summary>
    private void HookAiWatch(ViewModels.AiWatchPanel? oldPanel, ViewModels.AiWatchPanel? newPanel)
    {
        if (oldPanel is not null)
        {
            oldPanel.PropertyChanged -= OnAiWatchPropertyChanged;
        }

        if (newPanel is not null)
        {
            newPanel.PropertyChanged += OnAiWatchPropertyChanged;
        }
    }

    private void OnAiWatchPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ViewModels.AiWatchPanel.IsBusy) or nameof(ViewModels.AiWatchPanel.SignedOut))
        {
            _ui.TryEnqueue(RefreshAiPage);
        }
    }

    /// <summary>这一刻该显示的那本账（换条那一拍 DP 还没到也不要紧：ItemId 一变就会换）。</summary>
    private void LoadAiWatch()
    {
        if (AiWatch is not { } panel || panel.ItemId.Length == 0)
        {
            return;
        }

        _ = EnsureAiWatchAsync(panel);
    }

    private async Task EnsureAiWatchAsync(ViewModels.AiWatchPanel panel, bool force = false)
    {
        try
        {
            await panel.EnsureAsync(Douyin.Feed, force);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 面板 AI 取数抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            RefreshAiPage();
            StartAiSideScroll();
        }
    }

    /// <summary>切到 AI 页时：输入行可用性、滚动到底、没取过就发起总结。</summary>
    private void RefreshAiPage()
    {
        if (AiSidePage is null)
        {
            return;
        }

        ViewModels.AiWatchPanel? panel = AiWatch;
        bool noAccount = NoAccount || panel is null || panel.SignedOut;
        AiSideInput.IsEnabled = !noAccount && panel is not { IsBusy: true };
        AiSideSend.IsEnabled = !noAccount && panel is not { IsBusy: true };

        AiSideEmpty.Text = panel is null || panel.SignedOut
            ? "登录后才能用 AI 抖音"
            : "这条视频还没有 AI 总结 · 在下面问点什么";

        ScrollAiToBottom();

        // 换进来的是一个还没取过的账：这一页正开着就把总结发出去
        if (_sidePage == SidePage.Ai && panel is { } p && !p.Attempted && !p.IsBusy && p.Summary.Length == 0)
        {
            _ = EnsureAiWatchAsync(p);
        }
    }

    private void StartAiSideScroll() => _aiSideScroll?.Start();

    /// <summary>流式增长时跟到底：表每 150ms 一拍，流结束自己停（别一直拽着用户的视口）。</summary>
    private void OnAiSideScrollTick()
    {
        if (_sidePage != SidePage.Ai || AiWatch is not { IsBusy: true })
        {
            _aiSideScroll?.Stop();
        }

        ScrollAiToBottom();
    }

    private void ScrollAiToBottom() => AiSideScroll?.ChangeView(null, AiSideScroll.ScrollableHeight, null, true);

    private async void OnAiSideSendClick(object sender, RoutedEventArgs e) => await SendAiSideAsync();

    private void OnAiSideInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            _ = SendAiSideAsync();
        }
    }

    /// <summary>点官方那三条推荐问：直接在这一页追问（官方那一版是跳到搜索页，这里就地答更顺手）。</summary>
    private async void OnAiSuggestionClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string question } && question.Length > 0)
        {
            await AskAiWatchAsync(question);
        }
    }

    /// <summary>总结没取到：原样再要一发。</summary>
    private async void OnAiRetryClick(object sender, RoutedEventArgs e)
    {
        if (AiWatch is { } panel)
        {
            await EnsureAiWatchAsync(panel, force: true);
        }
    }

    /// <summary>面板输入行：接着这条视频问一句（带上会话号与上一发的 search_id，见 AiWatchPanel.AskAsync）。</summary>
    private async Task SendAiSideAsync()
    {
        string text = AiSideInput.Text.Trim();
        if (text.Length == 0)
        {
            return;
        }

        if (NoAccount || AiWatch is not { } panel)
        {
            return;
        }

        AiSideInput.Text = string.Empty;
        await AskAiWatchAsync(text);
    }

    private async Task AskAiWatchAsync(string question)
    {
        if (AiWatch is not { } panel || panel.SignedOut)
        {
            return;
        }

        AiSideSend.IsEnabled = false;
        StartAiSideScroll();
        try
        {
            await panel.AskAsync(Douyin.Feed, question);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 面板 AI 追问抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            AiSideSend.IsEnabled = !NoAccount;
            StartAiSideScroll();
        }
    }

    /// <summary>
    /// AI 正文里点了一枚 <c>&lt;timestamp-title&gt;</c> 小卡：把当前这条视频跳到那个位置
    /// （落点与拖进度条那一发同一个：进度条、时间字、弹幕表一起对齐）。
    /// </summary>
    private void OnAiSeekRequested(object? sender, AiSeekRequestedEventArgs e) => SeekTo(e.Seconds);

    /// <summary>绝对跳转（秒）。与 <see cref="SeekBy"/> 同一套收尾，只是落点是绝对值。</summary>
    public void SeekTo(double seconds)
    {
        if (_tornDown || (_player.Source is null && !_player.Software))
        {
            return;
        }

        var session = _player.PlaybackSession;
        double total = session.NaturalDuration.TotalSeconds;
        if (total <= 0 || !session.CanSeek)
        {
            return;
        }

        double target = Math.Clamp(seconds, 0, Math.Max(0, total - 0.25));
        _resumeTarget = 0;   // 用户亲手给的落点优先，换档还没落地的那笔续播账当场销掉

        try
        {
            session.Position = TimeSpan.FromSeconds(target);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 时间戳跳转失败 " + ex.GetType().Name + " · " + ex.Message);
            return;
        }

        ProgressSlider.Value = target;
        UpdateTimeLabel();
        SeekDanmaku(target);
        Toast("跳到 " + AiTimestamps.Format((int)target));
    }

    /// <summary>
    /// 合集页要摆的内容：标题/进度取条目自带的 <c>mix_info</c>，逐集现取（一页 15）。
    /// 同一条已经取过就不重取——在评论与合集之间来回切不该再打请求。
    /// </summary>
    private void EnsureMixPage()
    {
        string id = MixId ?? string.Empty;
        if (id.Length == 0)
        {
            _mixRows.Clear();
            _mixPanelTopCursor = 0;
            _mixPanelPlayText = string.Empty;
            MixPanelTitle.Text = Strings.Get("MfStage_SideTabMix/Text");
            MixPanelSubtitle.Text = string.Empty;
            MixStatus.Text = "这条视频不在合集里";
            MixStatus.Visibility = Visibility.Visible;
            HideMixSkeleton();   // 不在合集里：上一本可能还挂着骨架，一起收掉
            RefreshMixCollectButton();
            return;
        }

        if (string.Equals(_mixPanelFor, id, StringComparison.Ordinal)
            && (_mixRows.Count > 0 || _mixPanelLoading))
        {
            // 目录已经不重取，但播放数上一发可能抛了（没进缓存）：切回来时再补一次
            if (!_mixPlayTextCache.ContainsKey(id))
            {
                _ = LoadMixInfoAsync(id);
            }

            // 上一次离开时列表可能没铺满一屏（滚不动、两条触发都不来）：切回来补一次
            MaybeFillMixViewport();
            return;
        }

        _mixPanelFor = id;
        _mixRows.Clear();

        // 从第 100 集进合集不该从第 1 集铺起：cursor 是「已消费集数」，直接跳到当前集所在那一页
        // （一页 15，对齐到页边界：第 100 集 → cursor=90 → 回来的就是第 91…105 集）。
        int episode = MixEpisode;
        long start = episode > MixPageSize ? (long)(episode - 1) / MixPageSize * MixPageSize : 0;
        _mixPanelCursor = start;
        _mixPanelTopCursor = start;        // 页首也停在这一页；再往上是还没取过的集（滚到顶往回补）
        _mixScrollToCurrent = start > 0;   // 取回第一页后滚到「播放中」那一行
        _mixPanelHasMore = true;
        MixPanelTitle.Text = MixTitle ?? Strings.Get("MfStage_SideTabMix/Text");
        _mixPanelPlayText = _mixPlayTextCache.TryGetValue(id, out string? playText) ? playText : string.Empty;
        RefreshMixHeader();
        RefreshMixCollectButton();
        ShowMixSkeleton();   // 首屏在飞：先铺骨架（原来那行「正在取合集…」由它顶替），回来再收
        _ = LoadMixRowsAsync();
        _ = LoadMixInfoAsync(id);
    }

    /// <summary>
    /// 合集抬头第二行：进度（条目自带的 <c>mix_info</c>）+ 播放数（<c>mix/detail</c> 的 play_vv）。
    /// 两段谁有摆谁，都有就「·」隔开；换集只改进度这一段。
    /// </summary>
    private void RefreshMixHeader()
    {
        string progress = MixProgress ?? string.Empty;
        MixPanelSubtitle.Text = progress.Length == 0
            ? _mixPanelPlayText
            : _mixPanelPlayText.Length == 0 ? progress : progress + " · " + _mixPanelPlayText;
    }

    /// <summary>
    /// 补一发 <c>mix/detail</c>：抬头要的播放数（<c>statis.play_vv</c>，逐集回包只带集号）
    /// 与收藏态（<c>status.is_collected</c>，面板那枚星先按服务端摆）。
    /// 同一合集的结果按 id 记住；失败只记日志，不挡目录，也不在面板上摊错误。
    /// </summary>
    private async Task LoadMixInfoAsync(string mixId)
    {
        if (_mixPlayTextCache.ContainsKey(mixId))
        {
            return;
        }

        try
        {
            MixDetail detail = await Task.Run(() => Douyin.Feed.MixDetailAsync(mixId, CancellationToken.None));
            string text = detail.PlayCount > 0 ? CountText.FormatCn(detail.PlayCount) + "次播放" : string.Empty;
            _mixPlayTextCache[mixId] = text;
            if (detail.IsCollected)
            {
                _collectedMixes.Add(mixId);
            }

            // 这一发期间换合集了：数据已经进缓存，但别写到当前抬头
            if (!string.Equals(_mixPanelFor, mixId, StringComparison.Ordinal))
            {
                return;
            }

            _mixPanelPlayText = text;
            RefreshMixHeader();
            RefreshMixCollectButton();
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 面板合集资料取数抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>
    /// 合集抬头右上角那枚收藏键：只认当前合集；实心金星 E735＝已收藏，空心 E734＝未收藏。
    /// 没拿到 <c>mix/detail</c> 时按"未收藏"摆——点下去以写回执为准，不在界面上猜。
    /// </summary>
    private void RefreshMixCollectButton()
    {
        if (MixCollectButton is null)
        {
            return;
        }

        string id = MixId ?? string.Empty;
        MixCollectButton.Visibility = id.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        bool collected = id.Length > 0 && _collectedMixes.Contains(id);
        MixCollectGlyph.Glyph = collected ? "\uE735" : "\uE734";
        MixCollectGlyph.Foreground = new SolidColorBrush(collected ? CollectGold : Microsoft.UI.Colors.White);
        MixCollectText.Text = collected ? "已收藏" : "收藏";
    }

    private void OnMixCollectClick(object sender, RoutedEventArgs e) => _ = ToggleMixCollectAsync();

    /// <summary>
    /// 收藏整本合集：GET <c>aweme/v1/web/mix/collect/</c>（<c>mix_id</c> + <c>action</c>，1 收 / 0 取消）。
    /// 判据只有 status_code（与视频收藏同一条滞后一拍的写链），界面星跟着写回执走。
    /// </summary>
    private async Task ToggleMixCollectAsync()
    {
        string id = MixId ?? string.Empty;
        if (id.Length == 0 || _tornDown)
        {
            return;
        }

        if (NoAccount)
        {
            Toast("登录之后才能收藏");
            return;
        }

        bool collect = !_collectedMixes.Contains(id);
        ToastBusy(collect ? "正在收藏合集" : "正在取消收藏合集");
        MixCollectButton.IsEnabled = false;

        // 与视频收藏共用一条写链：这类写接口滞后一拍，两族交叉发会互相刷
        await _collectWriteGate.WaitAsync();
        try
        {
            (bool ok, string note) = await Douyin.Feed.MixCollectAsync(
                id, collect, ItemId ?? string.Empty, CancellationToken.None);
            if (_tornDown)
            {
                return;
            }

            if (ok)
            {
                if (collect)
                {
                    _collectedMixes.Add(id);
                }
                else
                {
                    _collectedMixes.Remove(id);
                }
            }

            Toast(note);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 合集收藏抛了 " + ex.GetType().Name + " · " + ex.Message);
            Toast("合集收藏没发出去（网络？）");
        }
        finally
        {
            MixCollectButton.IsEnabled = true;
            _collectWriteGate.Release();
        }

        if (!_tornDown && string.Equals(MixId ?? string.Empty, id, StringComparison.Ordinal))
        {
            RefreshMixCollectButton();
        }
    }

    /// <summary>把「正在放的是哪一集」落到列表行上（换条、取到新一页都调一次）。</summary>
    private void SyncMixCurrent(string? itemId = null)
    {
        string id = itemId ?? ItemId ?? string.Empty;
        foreach (MixEpisodeRow row in _mixRows)
        {
            row.IsCurrent = id.Length > 0 && string.Equals(row.Card.Id, id, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// 把「播放中」那一行滚进视口：按集号定位时（第 100 集 → 第 91…105 集那一页）它通常不在页首。
    /// 行高按封面 58 + 上下 8 + 行距 2 估 76——标题两行的行会高一点，这里只求"能看见"，不求贴顶。
    /// </summary>
    private int ScrollMixToCurrent()
    {
        int index = -1;
        for (int i = 0; i < _mixRows.Count; i++)
        {
            if (_mixRows[i].IsCurrent)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return index;
        }

        double offset = Math.Max(0, index * 76 - 38);
        // 这一发还在布局里：等一拍再滚，ChangeView 在布局之前可能被丢掉
        _ui.TryEnqueue(() => MixScroll.ChangeView(null, offset, null, true));
        return index;
    }

    /// <summary>
    /// 合集逐集续页：cursor 原样回传（实测是「已消费集数」），一页 15 集。
    /// 触发这一发顺带再备 <see cref="MixStockPages"/> 页——限速下先囤一两个分组，滚到底不用等下一发往返。
    /// </summary>
    private async Task LoadMixRowsAsync()
    {
        if (_mixPanelLoading || !_mixPanelHasMore || _mixPanelFor.Length == 0)
        {
            return;
        }

        string id = _mixPanelFor;
        _mixPanelLoading = true;
        try
        {
            for (int batch = 0; batch <= MixStockPages && _mixPanelHasMore; batch++)
            {
                if (batch > 0)
                {
                    await Task.Delay(MixStockGapMs);
                }

                // 备货的间隙里换条了：别拿清过零的游标给上一本再打一发
                if (!string.Equals(_mixPanelFor, id, StringComparison.Ordinal))
                {
                    return;
                }

                long cursor = _mixPanelCursor;
                MixEpisodePage page = await Task.Run(
                    () => Douyin.Feed.MixEpisodesAsync(id, cursor, MixPageSize, CancellationToken.None));

                // 这一发期间换条/换合集了：整页作废（别把上一本的集数并到这一本里）
                if (!string.Equals(_mixPanelFor, id, StringComparison.Ordinal))
                {
                    return;
                }

                bool firstPage = _mixRows.Count == 0;
                int oldest = int.MaxValue;
                var fresh = new List<MixEpisodeRow>(page.Items.Count);
                foreach (MixEpisode one in page.Items)
                {
                    if (one.Number > 0 && one.Number < oldest)
                    {
                        oldest = one.Number;
                    }

                    var row = new MixEpisodeRow(one.Number, one.Card);
                    _mixRows.Add(row);
                    fresh.Add(row);
                }

                // 首屏的页首以「回来的最小集号」为准：服务端页边界不一定正好落在请求的 cursor 上，
                // 按它往前续才不会漏集（第 91…105 集回来最小是 91 → 向上下一页取 76…90）。
                if (firstPage && oldest != int.MaxValue)
                {
                    _mixPanelTopCursor = Math.Max(0, oldest - 1);
                }

                // 第一页一落就收掉"正在取"与骨架：后面几发是备货，列表已经有内容顶着
                if (_mixRows.Count > 0)
                {
                    MixStatus.Text = string.Empty;
                    MixStatus.Visibility = Visibility.Collapsed;
                    AnimateMixFill(fresh);   // 首屏这批"长成真行"；后面几发备货没有骨架在铺，只渐显
                }

                // 这一页里可能就含着正在放的那一集（从第 100 集进、第一页正好盖住）：标记在这儿落一次
                SyncMixCurrent();

                if (_mixScrollToCurrent)
                {
                    // 当前集正好是这一页第一行时列表停在顶部，再往上滚不会再有 ViewChanged：
                    // 滚完由 MaybeFillMixViewport 看「停在顶部/铺不满一屏」再主动往回补。
                    _mixScrollToCurrent = false;
                    ScrollMixToCurrent();
                }

                // 游标没往前走就别再备货（服务端原样回同一页时会把同一页又接一遍）；
                // 触发这一发本身照旧信服务端的 has_more。
                bool advanced = page.Cursor != cursor;
                _mixPanelCursor = page.Cursor;
                _mixPanelHasMore = page.HasMore && (batch == 0 || advanced);
            }

            MixStatus.Text = _mixRows.Count == 0 ? "这个合集还没取到内容" : string.Empty;
            MixStatus.Visibility = _mixRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            MixStatus.Text = "合集没取回来：" + ex.Message;
            MixStatus.Visibility = Visibility.Visible;
            MfLog.Write("app: 面板合集取数抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            _mixPanelLoading = false;

            // 这一发结束（回来 / 失败 / 空）就收骨架；只有还停在这本上才动，别把新一本的骨架收掉
            if (string.Equals(_mixPanelFor, id, StringComparison.Ordinal) && !_mixSkeletonFill)
            {
                HideMixSkeleton();
            }
        }

        MaybeFillMixViewport();
    }

    /// <summary>
    /// 合集向上续页：从列表最上面那条再往前取一页（cursor 是「已消费集数」，页首 = 当前页首 - 15）。
    /// 不按集数分段：取回来的行直接插进同一张列表，插完把滚动位置补上新增高度——
    /// 用户眼前那一行留在原处，看着就是列表从上面长出来。
    /// 触发这一发同样顺带再备 <see cref="MixStockPages"/> 页（往回滚时上一两个分组已经在手）。
    /// </summary>
    private async Task LoadMixOlderRowsAsync()
    {
        if (_mixPanelLoading || _mixPanelFor.Length == 0 || _mixPanelTopCursor <= 0 || _mixRows.Count == 0)
        {
            return;
        }

        _mixPanelLoading = true;
        try
        {
            string id = _mixPanelFor;

            for (int batch = 0; batch <= MixStockPages && _mixPanelTopCursor > 0; batch++)
            {
                if (batch > 0)
                {
                    await Task.Delay(MixStockGapMs);
                }

                // 备货的间隙里换条了：别拿清过零的游标给上一本再打一发
                if (!string.Equals(_mixPanelFor, id, StringComparison.Ordinal))
                {
                    return;
                }

                long cursor = Math.Max(0, _mixPanelTopCursor - MixPageSize);
                MixEpisodePage page = await Task.Run(
                    () => Douyin.Feed.MixEpisodesAsync(id, cursor, MixPageSize, CancellationToken.None));

                // 这一发期间换条/换合集了：整页作废（别把上一本的集数并到这一本里）
                if (!string.Equals(_mixPanelFor, id, StringComparison.Ordinal))
                {
                    return;
                }

                // 服务端页边界不一定正好是 15：回来的可能和列表里已有的重叠。
                // 只认比当前页首更早的集号，按集号挡重复——不往前面的页里再插一遍。
                HashSet<int> known = [.. _mixRows.Select(static r => r.Number)];
                List<MixEpisodeRow> older = [];
                int oldest = int.MaxValue;
                foreach (MixEpisode one in page.Items)
                {
                    if (one.Number <= 0 || one.Card.Id.Length == 0 || one.Number > _mixPanelTopCursor)
                    {
                        continue;
                    }

                    if (one.Number < oldest)
                    {
                        oldest = one.Number;
                    }

                    if (known.Add(one.Number))
                    {
                        older.Add(new MixEpisodeRow(one.Number, one.Card));
                    }
                }

                // 一条更早的都没拿到（服务端没认这次 cursor / 已经回到第一页）：关掉向上这一路，别再打
                if (oldest == int.MaxValue)
                {
                    _mixPanelTopCursor = 0;
                    break;
                }

                older.Sort(static (a, b) => a.Number.CompareTo(b.Number));

                if (older.Count > 0)
                {
                    double anchor = MixScroll.VerticalOffset;
                    double before = MixScroll.ExtentHeight;
                    for (int i = 0; i < older.Count; i++)
                    {
                        _mixRows.Insert(i, older[i]);
                    }

                    // 插进来的行把后面的内容整体推下去：把高度差补回滚动位置，眼前那一行不动。
                    // 用 ExtentHeight 而不是 ScrollableHeight——内容还没占满一屏时后者恒 0，算不出真正长高了多少。
                    MixScroll.UpdateLayout();
                    double grown = MixScroll.ExtentHeight - before;
                    if (grown > 0)
                    {
                        MixScroll.ChangeView(null, anchor + grown, null, true);
                    }
                }

                // 下一页首 = 回来的最小集号 - 1；没往前走就收手，免得原地打转
                long next = oldest - 1L;
                if (next >= _mixPanelTopCursor)
                {
                    _mixPanelTopCursor = 0;
                    break;
                }

                _mixPanelTopCursor = next;
            }
        }
        catch (Exception ex)
        {
            MixStatus.Text = "合集没取回来：" + ex.Message;
            MixStatus.Visibility = Visibility.Visible;
            MfLog.Write("app: 面板合集向上取数抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            _mixPanelLoading = false;
        }

        MaybeFillMixViewport();
    }

    /// <summary>
    /// 续页之后看一眼列表停在哪：铺不满一屏＝根本滚不动、或自动滚完正停在顶部，这两种情况
    /// ViewChanged 都不会再来，主动把缺的那一头补上（上面还有集就先往上补，否则往下接），
    /// 补到能滚/离开顶部或者两头都到头为止。
    /// </summary>
    private void MaybeFillMixViewport()
    {
        _ui.TryEnqueue(() =>
        {
            // 面板不在合集页（或已收起）时不补：那时 ScrollableHeight 恒 0，会把整本合集一路取完
            if (_mixPanelLoading || _mixRows.Count == 0 || _mixPanelFor.Length == 0
                || _sidePage != SidePage.Mix || MixPage.Visibility != Visibility.Visible
                || CommentSplit is null || !CommentSplit.IsPaneOpen)
            {
                return;
            }

            MixScroll.UpdateLayout();
            bool scrollable = MixScroll.ScrollableHeight > 0;
            if (scrollable && MixScroll.VerticalOffset > 60)
            {
                return;
            }

            if (_mixPanelTopCursor > 0)
            {
                _ = LoadMixOlderRowsAsync();
            }
            else if (!scrollable && _mixPanelHasMore)
            {
                _ = LoadMixRowsAsync();
            }
        });
    }

    /// <summary>
    /// 两个方向都接页：滚到顶（离顶 60px 内）且上面还有没取的集，往回补一批（触发页 + 备货页）；
    /// 滚到底（离底 60px 内）且还有下一页，往后接一批。ViewChanged 连发，靠 _mixPanelLoading 挡重入。
    /// 列表本身铺不满一屏时这两条都不会来，改由 <see cref="MaybeFillMixViewport"/> 主动补。
    /// </summary>
    private void OnMixScrollChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_mixPanelLoading || _mixRows.Count == 0)
        {
            return;
        }

        double offset = MixScroll.VerticalOffset;
        if (offset <= 60 && _mixPanelTopCursor > 0)
        {
            _ = LoadMixOlderRowsAsync();
            return;
        }

        double scrollable = MixScroll.ScrollableHeight;
        if (_mixPanelHasMore && scrollable > 0 && offset >= scrollable - 60)
        {
            _ = LoadMixRowsAsync();
        }
    }

    /// <summary>点了集列表里某一集：把整张卡片交给宿主去换台（舞台只管一条视频，换条是宿主的账）。</summary>
    private void OnMixEpisodeClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MixEpisodeRow row } && row.Card.Id.Length > 0)
        {
            MixEpisodeSelected?.Invoke(this, new MixEpisodeEventArgs(row.Card));
        }
    }

    /// <summary>设置页改了总闸三枚（总开关/总音量/视频副开关），或统一音量联动下别处改了 VideoVolume：
    /// 它们不经过本控件自己的提交路径，走 VM 的 PropertyChanged 补一发 ApplyVolume（顺带把滑块灌回同步）。
    /// 挂/解随 Loaded/Unloaded 成对走，不占常驻。</summary>
    private void OnSoundSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // 硬解开关热切换：换后端 + 重开当前流（位置/时长/播停由 ApplyDecodingMode 先捞出来）
        if (e.PropertyName is nameof(ViewModels.AppSettingsViewModel.SoundOn)
            or nameof(ViewModels.AppSettingsViewModel.MasterVolume)
            or nameof(ViewModels.AppSettingsViewModel.VideoSoundOn)
            or nameof(ViewModels.AppSettingsViewModel.VideoVolume))
        {
            ApplyVolume();
        }
        else if (e.PropertyName == nameof(ViewModels.AppSettingsViewModel.UseHardwareDecoding))
        {
            ApplyDecodingMode();
        }
        else if (e.PropertyName == nameof(ViewModels.AppSettingsViewModel.DecodeGpu))
        {
            ApplyDecodeGpu();
        }
        else if (e.PropertyName == nameof(ViewModels.AppSettingsViewModel.VideoSuperResolution))
        {
            // 只换主舞台当前这枚会话的过滤链；候场页保持关闭，避免后台槽也跑超分。
            _player.SetVideoSuperResolution(_standby
                ? VideoSuperResolutions.OffTag
                : AppSettings().VideoSuperResolution);
        }
        else if (e.PropertyName == nameof(ViewModels.AppSettingsViewModel.VideoSuperResolutionScale))
        {
            _player.SetVideoSuperResolutionScale(AppSettings().VideoSuperResolutionScale);
        }
        else if (e.PropertyName is nameof(ViewModels.AppSettingsViewModel.SelectedMemoryTier)
            or nameof(ViewModels.AppSettingsViewModel.StandbyPreload))
        {
            if (_tornDown || !_standby || !NativeStageBackend.Enabled) return;
            if (!PreloadAllowed())
            {
                StageFrame.CancelPreload();
            }
            else if (_pendingLoad.Length > 0)
            {
                _preloadUrl = string.Empty;
                Load(_pendingLoad);
            }
        }
        else if (e.PropertyName == nameof(ViewModels.AppSettingsViewModel.QualityFallback))
        {
            // 退让方向变了：按新方向重挑当前这条流（档位命中时 PickKey 的结果不变，不会白换）
            ApplyQuality();
        }
        else if (e.PropertyName == nameof(ViewModels.AppSettingsViewModel.AutoCropBlackBars))
        {
            ApplyAutoCropSetting();
        }
    }

    /// <summary>把设置里的自动去黑边开关落到当前 mpv 会话；预览卡/直播不经过这里。</summary>
    private void ApplyAutoCropSetting()
    {
        // 会话可能还没建（推荐页首次装载前）：门面先把开关记下，建/接后端时补应用。
        _player.SetAutoCropEnabled(AppSettings().AutoCropBlackBars);
    }

    /// <summary>
    /// 视频层的可见性由两处共同决定：图文帖盖着它、关硬解时软帧出口接手，都得收起来。
    /// 参数给的是「正在切到图文/视频」；不给就读图文层当下的状态。
    /// </summary>
    private void SyncVideoVisibility(bool? imageMode = null)
    {
        bool image = imageMode ?? (ImageGallery.Visibility == Visibility.Visible);
        bool mpv = _player.Software;

        // mpv 档（ANGLE + SwapChainPanel）自己一块画面出口，与 MediaPlayerElement 互斥。
        // MediaPlayerElement 即使没源也会铺一块黑底；它留在可见层里就会在视频旁边露出“黑填充块”。
        Video.Visibility = _player.Software || image || mpv
            ? Visibility.Collapsed
            : Visibility.Visible;

        StageFrame.Visibility = mpv && !image
            ? Visibility.Visible
            : Visibility.Collapsed;
        MfLog.Write($"app: 可见性 backend={_player.Backend} image={image} video={Video.Visibility} mpvAngle={StageFrame.Visibility}");

        SyncCenterPlay();
    }

    /// <summary>
    /// 切换解码显卡：保存当前 native 播放的位置/播停，重建播放器后重开当前流。
    /// 非 native 档或当前没有源时只更新账，下一次 native 打开自然读取新环境变量。
    /// </summary>
    private void ApplyDecodeGpu()
    {
        string want = DecodeGpuChoices.CurrentTag;
        if (string.Equals(want, _appliedDecodeGpu, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _appliedDecodeGpu = want;
        if (_tornDown || _player.Native is null || _playing.Length == 0
            || _playing.StartsWith(ImageScheme, StringComparison.Ordinal))
        {
            return;
        }

        double position = 0;
        double total = 0;
        bool paused = false;
        var before = _player.PlaybackSession;
        if (_player.Source is not null)
        {
            position = before.Position.TotalSeconds;
            total = before.NaturalDuration.TotalSeconds;
            paused = before.PlaybackState != MediaPlaybackState.Playing;
        }

        ReloadCurrent(position, total, paused);
    }

    /// <summary>
    /// 解码模式落地：开 → MediaPlayerElement 自己渲染（系统可以走 DXVA）；
    /// 关 → 只有 MF 回退档受影响；mpv 档恒 d3d11va，MF 的源当场清掉（不清就还在后台硬解）。
    /// 启动时构造里已按设置定过一次，这里 changed=false 时只把画面出口接回，不打断播放；
    /// 运行期改开关（changed=true）才换内核并重开当前流。
    /// </summary>
    private void ApplyDecodingMode(bool reloadOnChange = true)
    {
        if (_tornDown)
        {
            return;
        }

        bool software = !AppSettings().UseHardwareDecoding;
        bool changed = _player.Software != software;
        // 切模式会把 PlaybackSession 指向另一套后端，先把旧后端的位置/时长/播停捞出来
        double position = 0;
        double total = 0;
        bool paused = false;
        if (changed)
        {
            var before = _player.PlaybackSession;
            position = before.Position.TotalSeconds;
            total = before.NaturalDuration.TotalSeconds;
            paused = before.PlaybackState != MediaPlaybackState.Playing;
        }

        _player.SetMode(software);
        // 出画口按后端实际状态挂：mpv 虽恒 d3d11va（零拷贝），画面仍走 ANGLE 出口。
        _player.AttachAngleSink(_player.Software ? StageFrame : null);
        ApplyAutoCropSetting();

        SyncVideoVisibility();

        // 换的是解码内核：重开当前地址，把捞出来的现场传进去，续播点和播/停都不丢
        if (reloadOnChange && changed && _player.Source is not null && _playing.Length > 0
            && !_playing.StartsWith(ImageScheme, StringComparison.Ordinal))
        {
            ReloadCurrent(position, total, paused);
        }
    }

    /// <summary>进度条拖拽气泡的值转换：秒数显示成 mm:ss。</summary>
    private sealed partial class SecondsToolTipConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language) =>
            FormatTime(System.Convert.ToDouble(value));

        public object ConvertBack(object value, Type targetType, object parameter, string language) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// 弹幕设置那四条滑块的拖动气泡（ThumbToolTip）：不带转换器时它显示的是滑块原始值（0/1/2），
    /// 用户报的就是这个"只有 0、1、2"。文字与标题右边那个值同一个出处，两处不会说两样话。
    /// </summary>
    private sealed partial class DanmakuStepToolTipConverter(Func<int, string> text) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language) =>
            text((int)Math.Round(System.Convert.ToDouble(value)));

        public object ConvertBack(object value, Type targetType, object parameter, string language) =>
            throw new NotSupportedException();
    }

    /// <summary>手势层拖拽增量：从按下开始的累计 Y 偏移（已扣掉起手死区）与本次增量。</summary>
    public sealed class DragDeltaEventArgs(double cumulativeY, double deltaY) : EventArgs
    {
        public double CumulativeY { get; } = cumulativeY;
        public double DeltaY { get; } = deltaY;
    }

    /// <summary>手势层拖拽结束：最终累计 Y 偏移、松手瞬间的 Y 速度（px/s）与是否被取消。</summary>
    public sealed class DragCompletedEventArgs(double cumulativeY, double velocityY, bool canceled) : EventArgs
    {
        public double CumulativeY { get; } = cumulativeY;
        public double VelocityY { get; } = velocityY;
        public bool Canceled { get; } = canceled;
    }

    /// <summary>诊断用一行的"私有内存 / 工作集 / 托管堆"读数：任务管理器那条"内存"≈工作集那一档。</summary>
    private static string MemNote()
    {
        long priv = System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64;
        long ws = Environment.WorkingSet;
        long managed = GC.GetTotalMemory(false);
        return $"私有 {priv / 1048576}MB · 工作集 {ws / 1048576}MB · 托管 {managed / 1048576}MB"
            + $" · anon {MemoryGovernor.AnonBytes / 1048576}MB · 缓存 {MemoryGovernor.CacheBytes / 1048576}MB"
            + GpuMemory.Note();
    }

    /// <summary>硬解管线自己的估算占用，见 <see cref="AccountStageEstimate"/>。</summary>
    private long _stageEstimateBytes;

    /// <summary>关掉舞台估算（做对照用）：<c>WDY_MEM_STAGE_EST=0</c>。</summary>
    private static readonly bool StageEstimateEnabled =
        !string.Equals(Environment.GetEnvironmentVariable("WDY_MEM_STAGE_EST"), "0", StringComparison.Ordinal);

    /// <summary>
    /// 硬解管线的占用估算。MF 不暴露 DXVA 表面数量，这里按"宽 × 高 × 1.5（NV12）× 8 张"估：
    /// 1080p 约 25MB，4K 约 100MB。是估算值，只用来说服水位"anon 已经这么大了、缓存该让位"，
    /// 不参与任何精确判断——精确的只有软解那条（帧池是实数）。
    /// </summary>
    private void AccountStageEstimate(int width, int height)
    {
        long next = StageEstimateEnabled && width > 0 && height > 0
            ? (long)width * height * 3 / 2 * 8
            : 0;

        long old = _stageEstimateBytes;
        if (next == old)
        {
            return;
        }

        _stageEstimateBytes = next;
        if (next > old)
        {
            MemoryGovernor.Charge(MemoryZone.Stage, next - old);
        }
        else
        {
            MemoryGovernor.Release(MemoryZone.Stage, old - next);
        }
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
        if (!AutoTrimWorkingSet)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (now - _lastTrimMs < TrimIntervalMs
            || now - _lastWindowResizeMs < ResizeQuietMs
            || _trimBusy
            || MemoryGovernor.UnderPressure
            || Environment.WorkingSet <= MemoryGovernor.Budget.TotalBytes + TrimAboveBudgetBytes)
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

    /// <summary>点作者头像回抛给宿主：要开的主页 sec_uid，和来路上先垫着的昵称。</summary>
    public sealed class AuthorOpenEventArgs(string secUid, string nickname) : EventArgs
    {
        public string SecUid { get; } = secUid;

        public string Nickname { get; } = nickname;
    }

    /// <summary>点音频入口块回抛给宿主：要开的音乐 music_id（标题/封面音乐页自己去取）。</summary>
    public sealed class MusicOpenEventArgs(string musicId) : EventArgs
    {
        public string MusicId { get; } = musicId;
    }

    /// <summary>合集目录里点了某一集：要播的那一整张卡片（宿主换条时直接用，不必再打一发详情）。</summary>
    public sealed class MixEpisodeEventArgs(Contracts.VideoCard card) : EventArgs
    {
        public Contracts.VideoCard Card { get; } = card;
    }
}
