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
/// 舞台：播放核是 <see cref="StagePlayer"/>，2026-11-25 起默认为 libmpv（ANGLE 零拷贝出画）；
/// MediaPlayerElement 只在 libmpv 起不来时回退。libVLC 3/4 与 MF Source Reader 档已全部清退。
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
        // 随 Loaded/Unloaded 成对挂解（推荐页是缓存页，切走再回来会重建订阅）。
        Loaded += (_, _) => Douyin.Feed.CommentVerifyRequired += OnCommentVerifyRequired;
        Unloaded += (_, _) => Douyin.Feed.CommentVerifyRequired -= OnCommentVerifyRequired;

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
        _commentGen++;
        _commentLoading = false;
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
                _ = LoadCommentsAsync(reset: true);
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

    private int ImageCount() => _imageFrameCount;

    /// <summary>
    /// 解码宽度：按舞台实际宽度乘 DPI 缩放，夹在 320~1600 之间。
    /// 这一条决定了图片区的上限——1080 宽解到 800 宽，像素少四成，内存也少四成。
    /// </summary>
    private int ImageMaxWidth()
    {
        double width = ImageGallery.ActualWidth > 0 ? ImageGallery.ActualWidth : ActualWidth;
        double scale = XamlRoot?.RasterizationScale ?? 1.0;
        int pixels = (int)Math.Round(width * scale);
        return Math.Clamp(pixels > 0 ? pixels : 900, 320, ImagePostDecoder.MaxDecodeWidth);
    }

    /// <summary>把解码窗口外的帧全放掉（当前页 ±1 之外）。UI 线程调用。</summary>
    private void TrimImageWindow(int center)
    {
        for (int i = 0; i < _imageFrames.Length; i++)
        {
            if (Math.Abs(i - center) <= 1 || _imageFrames[i] is not { } stale)
            {
                continue;
            }

            _imageFrames[i] = null;
            stale.Release(closeSource: true);
        }
    }

    /// <summary>整帖丢弃：先把三处图源摘掉，再逐张还账（Close 有线程亲和，只能在这条线程上做）。</summary>
    private void ClearImageFrames()
    {
        ImageStill.Source = null;
        ImageIncoming.Source = null;
        LiveStill.Source = null;

        for (int i = 0; i < _imageFrames.Length; i++)
        {
            _imageFrames[i]?.Release(closeSource: true);
        }

        _imageFrames = [];
        _imageFrameCount = 0;
        _imageUrls = [];
    }

    /// <summary>一张图横向滑过多少毫秒（缓动与换台同一套 ease）。</summary>
    private const int ImageSlideMilliseconds = 260;

    /// <summary>进行中的翻页动画（持有 Storyboard，防止被 GC 收走后动画中途停住）。</summary>
    private Storyboard? _imageSlide;

    /// <summary>
    /// 翻页：新图从侧面滑进来、旧图滑出去，落定后把新图落到主图上。
    /// 图怎么缩放由 XAML 的 Stretch 负责，这里只搬内容。
    /// </summary>
    private void StartImageSlide(ImageSource next, int direction)
    {
        CancelImageSlide();

        ImageIncoming.Source = next;
        ImageIncoming.Visibility = Visibility.Visible;

        double offset = ImageGallery.ActualWidth;
        var outgoing = ImageStillTransform;
        var incoming = ImageIncomingTransform;

        // 与换台同一套：基准先改成终点，FillBehavior=Stop 停回基准正好停在终点，不会闪回
        outgoing.X = -direction * offset;
        incoming.X = 0;

        var board = new Storyboard();
        AddImageSlide(board, outgoing, 0, -direction * offset);
        AddImageSlide(board, incoming, direction * offset, 0);
        board.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_imageSlide, board))
            {
                return;
            }

            _imageSlide = null;
            ImageStill.Source = ImageIncoming.Source;
            ImageIncoming.Source = null;
            ImageIncoming.Visibility = Visibility.Collapsed;
            ImageStillTransform.X = 0;
            ImageIncomingTransform.X = 0;

            if (!_tornDown)
            {
                UpdateLiveVideo();   // 落页：装这一页的实况
            }
        };
        _imageSlide = board;
        board.Begin();
    }

    private static void AddImageSlide(Storyboard board, TranslateTransform transform, double from, double to)
    {
        var slide = new DoubleAnimationUsingKeyFrames
        {
            Duration = new Duration(TimeSpan.FromMilliseconds(ImageSlideMilliseconds)),
            FillBehavior = FillBehavior.Stop,
        };
        slide.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
            Value = from,
        });
        slide.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ImageSlideMilliseconds)),
            Value = to,
            KeySpline = new KeySpline { ControlPoint1 = new Point(0.25, 0.1), ControlPoint2 = new Point(0.25, 1) },
        });
        Storyboard.SetTarget(slide, transform);
        Storyboard.SetTargetProperty(slide, "X");
        board.Children.Add(slide);
    }

    /// <summary>停下翻页动画并把纸面落定：中途再翻、切视频、换帖都不能让半张图挂在屏幕上。</summary>
    private void CancelImageSlide()
    {
        if (_imageSlide is { } slide)
        {
            _imageSlide = null;
            slide.Stop();
        }

        ImageStillTransform.X = 0;
        ImageIncomingTransform.X = 0;
        if (ImageIncoming.Visibility == Visibility.Visible)
        {
            // 上一次切到一半：纸面落到已经滑进来的那张上，下一次从这里继续
            ImageStill.Source = ImageIncoming.Source;
            ImageIncoming.Source = null;
            ImageIncoming.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>翻页指示、作者行的切换按钮状态，以及底部按图文数分段的进度条。</summary>
    private void ApplyImagePager(int page, int count)
    {
        ImagePagerText.Text = count > 1 ? $"{page + 1} / {count}" : string.Empty;
        Info.ImageCount = count;
        Info.ImagePage = page;

        ProgressSlider.Visibility = Visibility.Collapsed;
        ImageProgressBar.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateImageProgress(count, page);
    }

    /// <summary>
    /// 底部图文进度：每张一段，当前段点亮主题强调色、其余压暗；段本身是点击热区，点哪段去第几张。
    /// 实况页的当前段不整段点亮，而是按片内进度从 0 长起（见 <see cref="RefreshLiveProgress"/>），
    /// 按住这段左右拖还能定位（见 <see cref="OnImageSegmentPointerPressed"/>）。
    /// </summary>
    private void UpdateImageProgress(int count, int page)
    {
        // 实况页的亮条由实拍播放驱动（见 RefreshLiveProgress）；静态页的"当前段"就是整段点亮
        double pageFill = LiveUrlOf(page).Length > 0 ? _liveFill : 1;

        if (count != _imageProgressCount)
        {
            _imageProgressCount = count;
            ImageProgressBar.ColumnDefinitions.Clear();
            ImageProgressBar.Children.Clear();
            for (int i = 0; i < count; i++)
            {
                ImageProgressBar.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(1, GridUnitType.Star),
                });

                // 热区占整格（24 高），看得见的那根 4 高的条缩在中间；
                // 亮的那截是它里面的子层，用 ScaleX 拉长（只重画不重排）
                var segment = new Border
                {
                    Background = TransparentBrush,
                    Tag = i,
                };
                ToolTipService.SetToolTip(segment, "第 " + (i + 1) + " 张");
                segment.Tapped += OnImageSegmentTapped;
                segment.PointerPressed += OnImageSegmentPointerPressed;
                segment.PointerMoved += OnImageSegmentPointerMoved;
                segment.PointerReleased += OnImageSegmentPointerReleased;
                segment.PointerCanceled += OnImageSegmentPointerReleased;
                segment.PointerCaptureLost += OnImageSegmentPointerCaptureLost;
                segment.Child = new Border
                {
                    Style = (Style)Resources["ImageProgressPillStyle"],
                    Child = new Border
                    {
                        Style = (Style)Resources["ImageProgressPillFillStyle"],
                        RenderTransformOrigin = new Point(0, 0.5),
                        RenderTransform = new ScaleTransform(),
                    },
                };
                Grid.SetColumn(segment, i);
                ImageProgressBar.Children.Add(segment);
            }
        }

        for (int i = 0; i < ImageProgressBar.Children.Count; i++)
        {
            if (ImageProgressBar.Children[i] is Border { Child: Border { Child: Border fill } }
                && fill.RenderTransform is ScaleTransform scale)
            {
                scale.ScaleX = i == page ? Math.Clamp(pageFill, 0, 1) : 0;
            }
        }
    }

    /// <summary>把当前页那截亮条按 _liveFill 重画（实况进度与拖拽都走它）。</summary>
    private void RefreshImageProgressFill()
    {
        if (_imagePage < 0 || _imagePage >= ImageProgressBar.Children.Count)
        {
            return;
        }

        if (ImageProgressBar.Children[_imagePage] is Border { Child: Border { Child: Border fill } }
            && fill.RenderTransform is ScaleTransform scale)
        {
            scale.ScaleX = Math.Clamp(_liveFill, 0, 1);
        }
    }

    /// <summary>实况片的片内进度：亮条 = 实拍播到哪。拖拽中不刷，免得跟手指抢位置。</summary>
    private void RefreshLiveProgress()
    {
        if (_tornDown || _liveSeeking || _liveCore is not { } player
            || LiveVideo.Visibility != Visibility.Visible)
        {
            return;
        }

        var session = player.PlaybackSession;
        double total = session.NaturalDuration.TotalSeconds;
        double seconds = session.Position.TotalSeconds;
        if (!(total > 0) || double.IsNaN(seconds))
        {
            return;
        }

        _liveFill = Math.Clamp(seconds / total, 0, 1);
        RefreshImageProgressFill();
    }

    /// <summary>
    /// 实况正在台上、且确实在放才谈得上拖进度：播完等翻页的那一秒（状态已不是 Playing）不接，
    /// 免得拖回去的实拍和"播完推进"那条链打架。
    /// </summary>
    private bool CanSeekLive() =>
        _liveCore is { } player
        && LiveVideo.Visibility == Visibility.Visible
        && player.PlaybackSession.NaturalDuration > TimeSpan.Zero
        && player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;

    /// <summary>
    /// 按住当前页那段：实况页才认——先把实拍暂停，再按手指位置跳（按下即跳，接着拖就是连续调整）。
    /// 别的段照旧只走 Tapped（点哪段去第几张）。
    /// </summary>
    private void OnImageSegmentPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Border { Tag: int index } segment || index != _imagePage || !CanSeekLive())
        {
            return;
        }

        var point = e.GetCurrentPoint(segment);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;   // 右键那条路留给上下文菜单，不拖进度
        }

        segment.CapturePointer(e.Pointer);
        _liveSeeking = true;
        try
        {
            _liveCore?.Pause();
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 实况拖拽暂停失败 " + ex.GetType().Name + " " + ex.Message);
        }

        SeekLiveTo(segment, point.Position.X);
        e.Handled = true;
    }

    private void OnImageSegmentPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_liveSeeking || sender is not Border { Tag: int index } segment || index != _imagePage)
        {
            return;
        }

        SeekLiveTo(segment, e.GetCurrentPoint(segment).Position.X);
        e.Handled = true;
    }

    private void OnImageSegmentPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_liveSeeking)
        {
            return;
        }

        EndLiveSeek();
        if (sender is UIElement element)
        {
            element.ReleasePointerCapture(e.Pointer);
        }

        e.Handled = true;
    }

    private void OnImageSegmentPointerCaptureLost(object sender, PointerRoutedEventArgs e) => EndLiveSeek();

    /// <summary>手指松了：接着放（按下去时它一定在放，见 <see cref="CanSeekLive"/>），进度表自己接回去。</summary>
    private void EndLiveSeek()
    {
        if (!_liveSeeking)
        {
            return;
        }

        _liveSeeking = false;
        if (_liveCore is not { } player)
        {
            return;
        }

        try
        {
            player.Play();
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 实况拖拽后续播失败 " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>手指横向位置 → 实拍时间（段宽即整段片长），顺手把亮条画到手指那儿。</summary>
    private void SeekLiveTo(FrameworkElement segment, double x)
    {
        if (_liveCore is not { } player || segment.ActualWidth <= 0)
        {
            return;
        }

        double total = player.PlaybackSession.NaturalDuration.TotalSeconds;
        if (!(total > 0))
        {
            return;
        }

        double fraction = Math.Clamp(x / segment.ActualWidth, 0, 1);
        try
        {
            player.PlaybackSession.Position = TimeSpan.FromSeconds(fraction * total);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 实况拖拽定位失败 " + ex.GetType().Name + " " + ex.Message);
        }

        _liveFill = fraction;
        RefreshImageProgressFill();
    }

    /// <summary>点分段进度条：翻到这一段对应的那张。</summary>
    private void OnImageSegmentTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is Border { Tag: int index })
        {
            GoToImage(index);
        }
    }

    /// <summary>图文模式收起播放/时间/整条进度与整组弹幕，换成按图分段的进度条。</summary>
    private void SetImageModeChrome(bool image)
    {
        ProgressSlider.Visibility = image ? Visibility.Collapsed : Visibility.Visible;
        PlayPauseButton.Visibility = image ? Visibility.Collapsed : Visibility.Visible;
        TimeLabel.Visibility = image ? Visibility.Collapsed : Visibility.Visible;

        // 主视频在图文里已经卸了源（见 Load），整块收起来：图文层现在是透明的，
        // 别让它那块没有画面的元素垫在底下（有没有底色不该靠猜）
        SyncVideoVisibility(image);

        // 图文帖没有弹幕：开关、输入框、表情、发送、设置（含弹幕列表）与右侧「清屏」整组收起
        Visibility danmaku = image ? Visibility.Collapsed : Visibility.Visible;
        DanmakuToggle.Visibility = danmaku;
        DanmakuInput.Visibility = danmaku;
        EmojiButton.Visibility = danmaku;
        DanmakuSendButton.Visibility = danmaku;
        DanmakuSettingsButton.Visibility = danmaku;
        ClearScreenGroup.Visibility = danmaku;

        // 图文帖专有那两枚：自动播放、循环播放（视频走「连播」与单条循环那套管）
        ImageAutoGroup.Visibility = image ? Visibility.Visible : Visibility.Collapsed;
        ImageLoopGroup.Visibility = image ? Visibility.Visible : Visibility.Collapsed;

        if (image)
        {
            // 别的页面可能改过这两枚（真值在共享设置里）：进图文这一拍重新对一次
            _imageAutoAdvance = AppSettings().ImageAutoPlay;
            _imageLoop = AppSettings().ImageLoop;
            SyncImagePlaybackToggles();
        }
        else
        {
            _imageDwell.Stop();
            StopImageMusic();   // 换了视频：图文帖那首 BGM 收掉，别跟着视频一起响
            ImageProgressBar.Visibility = Visibility.Collapsed;
            Info.ImageCount = 0;
            Info.ImagePage = 0;
        }

        UpdateBarOverflow();   // 两组的项数变了（图文多两枚、弹幕区整组收起）：重新算一遍放不放得下
    }

    /// <summary>
    /// 文章页的控件脸：先按图文那一档收（进度条/播放键/时间/弹幕整组），再把图文专有的
    /// 「自动播放/循环」与播放相关的那几枚（倍速/清晰度）一并收掉，信息区也让位给正文——
    /// 标题、作者、时间在阅读层里已经有了，再叠一层信息区就是同一段字压两遍。
    /// </summary>
    private void SetArticleModeChrome(bool article)
    {
        SetImageModeChrome(article);

        Visibility more = article ? Visibility.Collapsed : Visibility.Visible;
        // 图文那两枚（自动播放/循环）在文章页也收：文章不翻页，摆着只会让人以为能点什么。
        // 它们本来只在图文档可见，这里两档都收成 Collapsed 是安全的（视频档由 SetImageModeChrome(false) 收过一遍）。
        ImageAutoGroup.Visibility = Visibility.Collapsed;
        ImageLoopGroup.Visibility = Visibility.Collapsed;
        SpeedButton.Visibility = more;
        QualityButton.Visibility = more;

        _articleMode = article;
        Info.Visibility = article || _cleared ? Visibility.Collapsed : Visibility.Visible;
        UpdateBarOverflow();
    }

    /// <summary>把这一篇铺到阅读层。正文空着（列表流里没有 article_info）只显示标题与署名，不装成有正文。</summary>
    private void ShowArticle()
    {
        if (ArticleView is null)
        {
            return;
        }

        // 栏头三行分开给：来源单独一色（红字小标），时间走署名行。原来把两者拼成一句，
        // 阅读器就没法把"哪个是刊物、哪个是时间"分出来排。
        ArticleView.Render(
            Desc ?? string.Empty,
            Author ?? string.Empty,
            TimeText ?? string.Empty,
            Article ?? string.Empty);
        ArticleView.Visibility = Visibility.Visible;
        SetArticleModeChrome(true);

        // 长文自带的原声：阅读层上台这一拍才起（Music 常常先到，那时 _articleMode 还是 false 会被劝退）
        ApplyImageMusic();
    }

    /// <summary>收掉阅读层：交给下一条上台，顺便把正文里那些图从树上摘掉。</summary>
    private void HideArticle()
    {
        if (ArticleView is null || ArticleView.Visibility == Visibility.Collapsed)
        {
            return;
        }

        ArticleView.Visibility = Visibility.Collapsed;
        ArticleView.Clear();
    }

    /// <summary>底栏右侧那一组，按栏内顺序排；放不下时从尾巴开始收进「更多」。</summary>
    private FrameworkElement[] BarRightItems() =>
    [
        ImageLoopGroup, ImageAutoGroup, AutoPlayGroup, ClearScreenGroup,
        SpeedButton, QualityButton, WatchLaterButton, PipButton, VolumeButton, ImmersiveButton, FullscreenButton,
    ];

    /// <summary>弹幕输入区（输入框+表情+发送）当前是否收在弹层里。</summary>
    private bool _danmakuInputCollapsed;

    /// <summary>
    /// 弹幕输入区在"栏内 / 弹层里"两种形态间切换：搬的是控件本体——输入框、表情、发送
    /// 两种形态下都是同一组三枚（做第二套状态必不同步）。收进去后栏里只剩一枚铅笔按钮，
    /// 点开弹层接着敲；宽回来时按原顺序搬回弹幕开关之后。
    /// </summary>
    private void SetDanmakuInputCollapsed(bool collapsed)
    {
        if (_danmakuInputCollapsed == collapsed)
        {
            return;
        }
        _danmakuInputCollapsed = collapsed;

        if (collapsed)
        {
            BarLeft.Children.Remove(DanmakuInput);
            BarLeft.Children.Remove(EmojiButton);
            BarLeft.Children.Remove(DanmakuSendButton);
            DanmakuInputHost.Children.Add(DanmakuInput);
            DanmakuInputHost.Children.Add(EmojiButton);
            DanmakuInputHost.Children.Add(DanmakuSendButton);
        }
        else
        {
            if (DanmakuInputFlyout.IsOpen)
            {
                DanmakuInputFlyout.Hide();   // 输入框搬回栏里了，空弹层别留在屏上
            }
            DanmakuInputHost.Children.Remove(DanmakuInput);
            DanmakuInputHost.Children.Remove(EmojiButton);
            DanmakuInputHost.Children.Remove(DanmakuSendButton);
            int index = BarLeft.Children.IndexOf(DanmakuInputButton);
            BarLeft.Children.Insert(index, DanmakuInput);
            BarLeft.Children.Insert(index + 1, EmojiButton);
            BarLeft.Children.Insert(index + 2, DanmakuSendButton);
        }

        DanmakuInputButton.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 面板窄到第二行放不下时先收弹幕输入区（比右侧组提前一步）：输入框+表情+发送整行
    /// 收进铅笔按钮的弹层；还放不下才把右侧那组从右往左收进「更多」，栏里只留量得下的那几项。
    /// 量的是各项的自然宽度（无限宽量一次，在栏里或在弹层里都一样）；
    /// 收进去的是控件本体——搬进/搬出 MoreHost，开关、菜单、事件都还是原来那一枚，不做第二套。
    /// </summary>
    private void UpdateBarOverflow()
    {
        double avail = ControlPanel.ActualWidth - ControlPanel.Padding.Left - ControlPanel.Padding.Right;
        if (avail <= 0)
        {
            return;
        }

        // 「更多」按钮自己也要占一格：Collapsed 量出来是 0，量之前先露出来（同一拍里再收回去，不上屏）
        MoreButton.Visibility = Visibility.Visible;
        double more = NaturalWidth(MoreButton);

        FrameworkElement[] items = BarRightItems();

        // 量的是"在栏里"的样子：说明字先都收起来，收进「更多」的那几行最后再露出来。
        // 不收的话，收进去过的那几项会带着说明字的宽度参与比较，栏一宽回来也挤不回来。
        foreach (FrameworkElement item in items)
        {
            ShowOverflowCaption(item, false);
        }

        double sum = 0;
        foreach (FrameworkElement item in items)
        {
            sum += NaturalWidth(item);
        }

        // 弹幕输入区先收：整行（左组+右组自然宽）放不下就收，不等右侧组让位。
        // 输入区收着时左组量出来的是铅笔按钮那一档，要补回"输入框+表情+发送换按钮"的差才是展开态的宽度。
        bool danmakuActive = DanmakuToggle.Visibility == Visibility.Visible;
        bool collapseInput = false;
        if (danmakuActive)
        {
            DanmakuInputButton.Visibility = Visibility.Visible;
            double inputButton = NaturalWidth(DanmakuInputButton);
            DanmakuInputButton.Visibility = _danmakuInputCollapsed ? Visibility.Visible : Visibility.Collapsed;

            double cluster = NaturalWidth(DanmakuInput) + NaturalWidth(EmojiButton) + NaturalWidth(DanmakuSendButton);
            double leftInline = NaturalWidth(BarLeft) + 8 + (_danmakuInputCollapsed ? cluster - inputButton : 0);
            collapseInput = leftInline + sum > avail;
        }

        // 图文/文章档弹幕整组收起（danmakuActive=false）：输入区也搬回栏里跟着 Collapsed，铅笔按钮不露
        SetDanmakuInputCollapsed(collapseInput);
        double left = NaturalWidth(BarLeft) + 8;   // 8：左右两组之间至少留一口气，别贴在一起

        int keep = items.Length;
        while (keep > 0 && left + sum + (keep < items.Length ? more : 0) > avail)
        {
            keep--;
            sum -= NaturalWidth(items[keep]);
        }

        for (int i = 0; i < items.Length; i++)
        {
            FrameworkElement item = items[i];
            bool inBar = i < keep;
            bool currently = !MoreHost.Children.Contains(item);
            if (inBar == currently)
            {
                continue;
            }

            if (inBar)
            {
                MoreHost.Children.Remove(item);
                item.HorizontalAlignment = HorizontalAlignment.Stretch;
                BarRight.Children.Insert(BarRight.Children.IndexOf(MoreButton), item);
            }
            else
            {
                BarRight.Children.Remove(item);
                item.HorizontalAlignment = HorizontalAlignment.Left;   // 竖排里按各自宽度靠左站，别拉成整行
                MoreHost.Children.Add(item);
            }
        }

        // 收在「更多」里的那几行才露说明字（开关行本来就带字，这里对它们是空操作）
        foreach (FrameworkElement item in items)
        {
            ShowOverflowCaption(item, MoreHost.Children.Contains(item));
        }

        MoreButton.Visibility = keep < items.Length ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 「更多」那几行把说明字露出来：栏里那几个按钮只有图标或数值，收进去以后光看图标认不出是什么。
    /// 开关行本来就带字（循环/自动/连播/清屏），这里只管图标与数值那几枚。
    /// </summary>
    private void ShowOverflowCaption(FrameworkElement item, bool shown)
    {
        TextBlock? caption = item switch
        {
            _ when item == SpeedButton => SpeedCaption,
            _ when item == QualityButton => QualityCaption,
            _ when item == WatchLaterButton => WatchLaterCaption,
            _ when item == PipButton => PipCaption,
            _ when item == VolumeButton => VolumeCaption,
            _ when item == ImmersiveButton => ImmersiveCaption,
            _ when item == FullscreenButton => FullscreenCaption,
            _ => null,
        };

        if (caption is not null)
        {
            caption.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>
    /// 「更多」弹层跟底栏一起跟随应用主题：内容是从底栏搬进来的原控件（图标/文字都走 ThemeResource），
    /// 这里只把弹层容器刷成当前主题，整棵弹出的树就跟着翻档。早先强制深色是为配合恒深色底栏，
    /// 底栏既然跟随主题了，这里也走全站同一条 <see cref="App.ApplyFlyoutTheme"/> 口径。
    /// </summary>
    private void OnMoreFlyoutOpened(object sender, object e) => App.ApplyFlyoutTheme(sender, e);

    /// <summary>输入区弹层跟「更多」同一规矩：跟应用主题走；打开即聚焦输入框，点开就能接着敲。</summary>
    private void OnDanmakuInputFlyoutOpened(object sender, object e)
    {
        App.ApplyFlyoutTheme(sender, e);
        DanmakuInput.Focus(FocusState.Programmatic);
    }

    /// <summary>自然宽度：按无限宽量一次。缩着的项（图文那两枚在视频里）不占位，直接算 0。</summary>
    private static double NaturalWidth(FrameworkElement element)
    {
        if (element.Visibility == Visibility.Collapsed)
        {
            return 0;
        }

        element.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        return element.DesiredSize.Width;
    }

    private void NavigateImage(int direction) => GoToImage(_imagePage + direction);

    /// <summary>
    /// 翻到第 index 张：作者行的按钮、底部分段进度条、自动切换三处共用这一条。
    /// 越界夹回范围内，目标就是脚下这张就什么都不做。图怎么缩放由 XAML Stretch 负责。
    /// </summary>
    private void GoToImage(int index, bool animate = true)
    {
        if (ImageGallery.Visibility != Visibility.Visible)
        {
            return;
        }

        int count = ImageCount();
        if (count <= 0)
        {
            return;
        }

        int page = Math.Clamp(index, 0, count - 1);
        if (page == _imagePage)
        {
            return;
        }

        _handoffStalled = false;   // 手翻了一页：上一帖"等循环开关"那笔账不再作数

        int direction = page > _imagePage ? 1 : -1;

        // 上一张的实况先收掉；落定后再装新页的，滑动期间不让它盖在图上
        StopLiveVideo();
        _imagePage = page;
        _liveFill = LiveUrlOf(page).Length > 0 ? 0 : 1;   // 实况页从 0 起，静态页整段点亮
        ApplyImagePager(page, count);

        DecodedFrame? frame = _imageFrames[page];
        if (animate && frame is not null)
        {
            StartImageSlide(frame.Source, direction);
        }
        else
        {
            CancelImageSlide();
            ImageStill.Source = frame?.Source;
            UpdateLiveVideo();
        }

        if (frame is null)
        {
            // 这一页还没解：先把盘子摆好（页码/进度/实况都对了），解码回来再填图
            _ = FillImagePageAsync(page);
        }

        TrimImageWindow(page);   // 窗口只留当前 ±1，翻过去的当场还账
        ArmImageDwell();   // 静态三秒从切换这一拍起算；实况等播完
    }

    /// <summary>某一页没解出来时按需补解；回来时已经翻走或换帖就丢掉。</summary>
    private async Task FillImagePageAsync(int page)
    {
        int version = _imagePostVersion;
        DecodedFrame? frame = await EnsureImageAsync(page, version, ImageMaxWidth());
        if (frame is null || _tornDown || version != _imagePostVersion || page != _imagePage)
        {
            return;
        }

        if (ImageStill.Source is null)
        {
            ImageStill.Source = frame.Source;
            UpdateLiveVideo();
        }
    }

    /// <summary>预热一张（预取失败不影响播放）。</summary>
    private async Task PrefetchImageAsync(int page, int version, int maxWidth)
    {
        DecodedFrame? frame = await EnsureImageAsync(page, version, maxWidth);
        if (frame is null || _tornDown || version != _imagePostVersion)
        {
            return;
        }

        TrimImageWindow(_imagePage);
    }

    /// <summary>
    /// 取某一页的帧：窗口里有就直接用，没有就解一张（编码字节走 PostImageStore，重复翻页不重下）。
    /// 解码回来时若这一帖已经换掉/拆台，这张不进窗口、当场还账。
    /// </summary>
    private async Task<DecodedFrame?> EnsureImageAsync(int page, int version, int maxWidth)
    {
        if (page < 0 || page >= _imageFrameCount || page >= _imageUrls.Length)
        {
            return null;
        }

        if (_imageFrames[page] is { } cached)
        {
            return cached;
        }

        string url = _imageUrls[page];
        if (url.Length == 0)
        {
            return null;
        }

        long started = Environment.TickCount64;
        DecodedFrame? frame = await ImagePostDecoder.LoadAsync(url, maxWidth);
        long waited = Environment.TickCount64 - started;
        if (waited >= 100)
        {
            // 翻页等图的时间就是最直观的一笔"内存压力"：图在窗口里的话这一下是 0
            MemoryGovernor.NoteStall(MemoryStall.Image, (int)waited);
        }

        if (frame is null)
        {
            return null;
        }

        if (_tornDown || version != _imagePostVersion || page >= _imageFrames.Length)
        {
            frame.Release(closeSource: true);
            return null;
        }

        // 同一页可能被"补解"和"预热"同时叫到：谁先落地谁的为准，晚到的那张当场还账，
        // 否则账上会留下永远没人释放的一份（位图还活着，数字却对不上）
        if (_imageFrames[page] is { } raced)
        {
            frame.Release(closeSource: true);
            return raced;
        }

        _imageFrames[page] = frame;
        return frame;
    }

    /// <summary>
    /// 图文帖盖着整层，滚轮由 <see cref="GestureLayer"/> 截下转到这里（见 OnGestureWheel）：
    /// 图文页不认滚轮翻图，这一发当"换台"交回宿主。
    /// </summary>
    private void OnImageWheel(int delta) => WheelRolled?.Invoke(this, delta);

    /// <summary>图文帖源的 scheme 前缀（NativeFeed.ParseCards 编码，Load 解码）。</summary>
    internal const string ImageScheme = "imagepost://";

    /// <summary>当前页对应的实拍地址（无实况=空串）。翻页/离开图文时对它的播放负责。</summary>
    private string _liveUrl = string.Empty;

    /// <summary>实况的播放核（mpv 默认；StagePlayer 门面，事件随核订一次）。</summary>
    private StagePlayer? _liveCore;

    /// <summary>静态图盖住尾帧的那段渐显（翻页/离开要停掉，别让动画值粘到新一页上）。</summary>
    private Storyboard? _liveFade;

    /// <summary>实况图循环代次：翻页/离开时 +1，作废还在等的那一秒静态画面。</summary>
    private int _liveVersion;

    /// <summary>
    /// 图文帖代次：换条（视频或另一帖图文）就 +1。ShowImagePost 要解码再铺图，
    /// 解码回来时这一帖可能已经不在台上了——代次对不上就不许再动舞台。
    /// </summary>
    private int _imagePostVersion;

    /// <summary>当前图文页索引（翻页切实况视频用）。</summary>
    private int _imagePage;

    /// <summary>当前图文帖的图地址（编码字节在 PostImageStore 里按 LRU 留着，解码按页按需做）。</summary>
    private string[] _imageUrls = [];

    /// <summary>
    /// 已解码的帧：只有"窗口内"（当前页 ±1）才有值，其余是 null——这就是位图窗口。
    /// 一帖二十几张全解是 190MB 的尖峰，窗口化之后常驻只三张。
    /// </summary>
    private DecodedFrame?[] _imageFrames = [];

    /// <summary>这一帖有几张（与 <see cref="_imageFrames"/> 等长，独立记一份免得每次都查数组）。</summary>
    private int _imageFrameCount;

    /// <summary>分段进度条的热区底色：全透明但非 null——不铺黑底，命中测试照样落在它身上。</summary>
    private static readonly SolidColorBrush TransparentBrush = new(Microsoft.UI.Colors.Transparent);
    private int _imageProgressCount = -1;

    /// <summary>图文页里解出来的图与实拍一一对应（没有实拍的那格是空串）。</summary>
    private IReadOnlyList<string> _liveUrls = Array.Empty<string>();

    /// <summary>静态那张停多久自动往后切（用户点名：静态三秒、实况播完就切）。</summary>
    private const int ImageDwellMilliseconds = 3000;

    /// <summary>交回宿主后等多久算"没人接"（换条只需几百毫秒，留足一次详情请求的余量）。</summary>
    private const int HandoffGraceMilliseconds = 1200;

    /// <summary>图文自动切换的表：每落到一张静态图上起一发。</summary>
    private readonly DispatcherQueueTimer _imageDwell;

    /// <summary>交回宿主后的观察窗（见 <see cref="OnImageHandoffDue"/>）。</summary>
    private readonly DispatcherQueueTimer _imageHandoff;

    /// <summary>交回宿主那一刻的帖代次/页/实况地址：观察窗到点时对不上就是宿主换条了。</summary>
    private int _handoffVersion;
    private int _handoffPage;
    private string _handoffUrl = string.Empty;

    /// <summary>观察窗到点、宿主没接住、循环又关着：这一帖就停在尾帧，等用户开循环或换条。</summary>
    private bool _handoffStalled;

    /// <summary>实况片的片内进度表：播放时 100ms 一拍把亮条重画（见 RefreshLiveProgress）。</summary>
    private readonly DispatcherQueueTimer _liveProgress;

    /// <summary>当前图文页那截亮条的比例：实况页=片内进度（0..1），静态页恒为 1；拖拽时跟手指走。</summary>
    private double _liveFill = 1;

    /// <summary>正在拖实况进度（按下且还没松手）。</summary>
    private bool _liveSeeking;

    /// <summary>临时探针计数（实况每 2 秒记一行会话状态，查完删）。</summary>
    private int _liveProbeTicks;

    /// <summary>
    /// 图文层把滚轮截下来了（不截就成横向翻页）：换台这件事交回宿主，与页面自己那条滚轮路同一套节奏。
    /// 参数是滚轮增量。
    /// </summary>
    public event EventHandler<int>? WheelRolled;

    /// <summary>第 page 张带的实拍地址（没有实况=空串）。</summary>
    private string LiveUrlOf(int page) => page >= 0 && page < _liveUrls.Count ? _liveUrls[page] : string.Empty;

    /// <summary>图文自动切换能不能动：拆台、幕外候场、图列已收起的时候都不动。</summary>
    private bool CanAutoAdvance() =>
        !_tornDown && !_standby && ImageGallery is { Visibility: Visibility.Visible };

    /// <summary>
    /// 摆好这一张的自动切换：静态的停三秒（到点见 OnImageCycleDue），实况的交给 MediaEnded——
    /// 播完即推进，所以这里不起表（单张实况那样没什么可切的也照此，回零重播由 OnLiveEnded 收尾）。
    /// asStill：实拍没装载起来的那张当静态处理，别被上面那条"实况不起表"挡住。
    /// 「自动播放」关掉时一律不起表——图文停在当前这张，只认手动翻页。
    /// </summary>
    private void ArmImageDwell(bool asStill = false)
    {
        _imageDwell.Stop();
        if (!_imageAutoAdvance || !CanAutoAdvance() || WaitForSingleImageMusicEnd()
            || (!asStill && LiveUrlOf(_imagePage).Length > 0))
        {
            return;
        }

        _imageDwell.Start();
    }

    /// <summary>静态那张的三秒到点：往后推一拍。</summary>
    private void OnImageCycleDue()
    {
        _imageDwell.Stop();
        if (CanAutoAdvance())
        {
            AdvanceImageCycle();
        }
    }

    /// <summary>
    /// 图文自动推进一拍（静态到点、实况播完都走这里）：没到末张就翻过去；
    /// 末张按「连播 → 循环」的次序决定——连播开着就交回宿主换条（进下一条就不谈循环），
    /// 连播关着时循环开着绕回第一张、关着就停在末张。
    /// 返回 false = 还在原地（单张实况由调用方按循环开关决定回零重播还是停住）。
    /// </summary>
    private bool AdvanceImageCycle()
    {
        int count = ImageCount();

        // 临时探针（查"动图播完不推进"）：这一拍走了哪条支路
        MfLog.Write($"app: 图文推进 count={count} page={_imagePage} 连播={_autoPlay} 循环={_imageLoop}");

        if (count <= 1)
        {
            if (count == 1 && _autoPlay && _imageAutoAdvance)
            {
                if (WaitForSingleImageMusicEnd())
                {
                    _imageDwell.Stop();
                    MfLog.Write("app: 单图连播等待 BGM 曲终");
                    return false;
                }

                MfLog.Write("app: 图文推进 → 交回宿主换条（单张）");   // 临时探针
                RaiseImageCycleEnded();
                return true;
            }

            MfLog.Write("app: 图文推进 → 原地（单张/无图）");   // 临时探针
            return false;
        }

        int page = Math.Clamp(_imagePage, 0, count - 1);
        if (page < count - 1)
        {
            MfLog.Write("app: 图文推进 → 下一张");   // 临时探针
            GoToImage(page + 1);
            return true;
        }

        if (_autoPlay)
        {
            MfLog.Write("app: 图文推进 → 交回宿主换条（末张）");   // 临时探针
            RaiseImageCycleEnded();
            return true;
        }

        if (!_imageLoop)
        {
            MfLog.Write("app: 图文推进 → 停在末张");   // 临时探针
            return false;   // 循环关：停在末张
        }

        MfLog.Write("app: 图文推进 → 绕回第一张");   // 临时探针
        GoToImage(0, animate: false);
        return true;
    }

    /// <summary>
    /// 把这一帖交给宿主换条：先记下交出去的是哪一帖、哪一页、哪段实况，再抛 Ended。
    /// 宿主接住了（换了条）观察窗到点会发现对不上；没接住由 <see cref="OnImageHandoffDue"/> 收尾。
    /// </summary>
    private void RaiseImageCycleEnded()
    {
        // 交出去了：还在飞的那一发"播完结算"就此作废（开关恰好在那一秒里动过也不会再交第二遍）
        _liveVersion++;
        _handoffVersion = _imagePostVersion;
        _handoffPage = _imagePage;
        _handoffUrl = LiveUrlOf(_imagePage);
        _handoffStalled = false;
        _imageHandoff.Stop();
        _imageHandoff.Start();
        Ended?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 观察窗到点：还是原来这一帖这一页，说明宿主没有下一条可换（单条的分享页、列表见底、
    /// 详情没取到）。这时不再干等——「循环播放」开着就照它的意思自己续上，关着就停在尾帧。
    /// </summary>
    private void OnImageHandoffDue()
    {
        _imageHandoff.Stop();
        if (_tornDown || _standby || !_imageAutoAdvance
            || _imagePostVersion != _handoffVersion
            || _imagePage != _handoffPage
            || !string.Equals(LiveUrlOf(_imagePage), _handoffUrl, StringComparison.Ordinal))
        {
            return;
        }

        if (_imageLoop)
        {
            MfLog.Write("app: 交回宿主没人接 · 循环开着 → 自己续");   // 临时探针
            RestartImageCycle();
        }
        else
        {
            MfLog.Write("app: 交回宿主没人接 · 循环关着 → 停在尾帧");   // 临时探针
            _handoffStalled = true;   // 循环开着那一刻才续（见 OnImageLoopToggled）
        }
    }

    private void RestartEndedImageMusic()
    {
        if (!_imageBgmEnded || _imageBgmFailed || _bgm.Source is null)
        {
            return;
        }

        try
        {
            _imageBgmEnded = false;
            _imageBgmReady = true;
            AttachImageMusicEvents(++_imageBgmGeneration);
            RefreshImageMusicPlaybackPolicy(rearmStatic: false);
            _bgm.PlaybackSession.Position = TimeSpan.Zero;
            _bgm.Play();
            MfLog.Write("app: 宿主无下一条 · 循环重播单图 BGM");
        }
        catch (Exception ex)
        {
            _imageBgmReady = false;
            _imageBgmFailed = true;
            MfLog.Write("app: 单图 BGM 重播失败 " + ex.GetType().Name + " " + ex.Message);
            RefreshImageMusicPlaybackPolicy(rearmStatic: true);
        }
    }

    /// <summary>
    /// 这一帖从头再走一遍（循环用）：多张绕回第一张；单张只有实况能原地回零重播，
    /// 静态图没有"再来一遍"这回事，保持停在原处。
    /// </summary>
    private void RestartImageCycle()
    {
        // 循环关着就不续：这一帖的意思本来就是"停在末张"，宿主没下一条也一样
        if (!_imageLoop || !CanAutoAdvance())
        {
            return;
        }

        _handoffStalled = false;
        RestartEndedImageMusic();

        if (ImageCount() > 1)
        {
            GoToImage(0, animate: false);
            return;
        }

        ReplayLiveClip();
    }

    /// <summary>
    /// 这一页的实况已经播完收起来了（尾帧后的静态图停着）：三秒表没在跑、视频层已经收掉。
    /// 「循环播放」「自动播放」回头打开时按这个判断要不要当场重放（见两个 Toggled）。
    /// </summary>
    private bool LiveClipSettled() =>
        !_tornDown && !_standby && CanAutoAdvance()
        && _liveCore is not null && _liveUrl.Length > 0
        && LiveVideo.Visibility != Visibility.Visible
        && !_imageDwell.IsRunning;

    /// <summary>
    /// 单张实况原地回零再放一遍：先把盖在尾帧上的静态图收掉——它停在不透明那一档，
    /// 不收掉重播的画面全被它盖着，看着就是"卡住不动"。
    /// </summary>
    private void ReplayLiveClip()
    {
        if (_liveCore is null
            || !string.Equals(_liveUrl, LiveUrlOf(_imagePage), StringComparison.Ordinal)
            || _liveUrl.Length == 0)
        {
            return;
        }

        try
        {
            _liveVersion++;   // 还在飞的那一发"播完结算"就此作废，别让它把刚起来的重播再收掉
            // 先回零再露面，别让上一轮尾帧闪一下
            _liveCore.PlaybackSession.Position = TimeSpan.Zero;
            CancelLiveFade();   // 盖在尾帧上的静态图一并收掉（不透明那一档会挡住重播）
            LiveVideo.Visibility = Visibility.Visible;
            _liveFill = 0;
            RefreshImageProgressFill();
            _liveProgress.Start();
            _liveCore.Play();
            MfLog.Write("app: 实况到尾 → 回零重播");   // 临时探针
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 图文实况重播失败 " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>当前图文页第几张（翻页指示与切实况用）。</summary>
    private int CurrentImagePage => _imagePage;

    // ===== 图文帖 / 长文的 BGM =====
    // 抖音的图文帖是"图 + 一首 BGM"：画面本身没有声轨，出声全在 music.play_url 上
    // （feed 与 detail 两路都带，静态 CDN 地址、不用签名——NativeCheck --music-scan 实测）。
    // 长文同理：article_info 那篇没有声轨，但作品自带的 music 是一首完整的原声（实测 243 秒的 mp3），
    // 读文章时该有声音——2026-11-06 补。
    // 翻图不重头放：整帖一首歌，切到下一张接着放。

    /// <summary>Music 依赖属性到齐（或换了条作品）：图文/文章在台上就换歌，视频条目不碰。</summary>
    private static void OnMusicChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((MfStageControl)d).ApplyImageMusic();

    private bool WaitForSingleImageMusicEnd() =>
        ImagePostPlaybackPolicy.WaitForMusicEnd(
            _autoPlay,
            _imageAutoAdvance,
            ImageCount(),
            _bgmUrl.Length > 0 && !_imageBgmFailed && !_imageBgmEnded);

    private void RefreshImageMusicPlaybackPolicy(bool rearmStatic)
    {
        bool waitForMusic = WaitForSingleImageMusicEnd();
        _bgm.IsLoopingEnabled = !waitForMusic;
        if (waitForMusic)
        {
            if (_imagePlaybackTimersReady)
            {
                _imageDwell.Stop();
            }
        }
        else if (rearmStatic && _imagePlaybackTimersReady && _imageAutoAdvance
            && CanAutoAdvance() && CurrentImageFrame() is not null
            && LiveUrlOf(_imagePage).Length == 0)
        {
            ArmImageDwell(asStill: true);
        }
    }

    private void AttachImageMusicEvents(int generation)
    {
        DetachImageMusicEvents();

        _imageBgmOpenedHandler = (sender, _) =>
            _ui.TryEnqueue(() => OnImageBgmOpened(generation, sender));
        _imageBgmEndedHandler = (_, _) =>
            _ui.TryEnqueue(() => OnImageBgmEnded(generation));
        _imageBgmFailedHandler = (_, e) =>
        {
            string reason = e.Error + " · " + e.ErrorMessage;
            _ui.TryEnqueue(() => OnImageBgmFailed(generation, reason));
        };

        _bgm.MediaOpened += _imageBgmOpenedHandler;
        _bgm.MediaEnded += _imageBgmEndedHandler;
        _bgm.MediaFailed += _imageBgmFailedHandler;
    }

    private void DetachImageMusicEvents()
    {
        if (_imageBgmOpenedHandler is not null)
        {
            _bgm.MediaOpened -= _imageBgmOpenedHandler;
            _imageBgmOpenedHandler = null;
        }
        if (_imageBgmEndedHandler is not null)
        {
            _bgm.MediaEnded -= _imageBgmEndedHandler;
            _imageBgmEndedHandler = null;
        }
        if (_imageBgmFailedHandler is not null)
        {
            _bgm.MediaFailed -= _imageBgmFailedHandler;
            _imageBgmFailedHandler = null;
        }
    }

    private void OnImageBgmOpened(int generation, MediaPlayer sender)
    {
        if (generation != _imageBgmGeneration || sender.Source is null)
        {
            return;
        }

        _imageBgmReady = true;
        MfLog.Write($"app: 图文 BGM 开出来了 · 时长 {sender.PlaybackSession.NaturalDuration} · {sender.PlaybackSession.PlaybackState}");
        if (!_standby && sender.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
        {
            sender.Play();
        }
    }

    private void OnImageBgmEnded(int generation)
    {
        if (generation != _imageBgmGeneration || !_imageBgmReady || _imageBgmEnded
            || !WaitForSingleImageMusicEnd() || !CanAutoAdvance())
        {
            return;
        }

        _imageBgmEnded = true;
        _imageBgmReady = false;
        _imageDwell.Stop();
        MfLog.Write("app: 单图 BGM 播完，交回宿主连播");
        RaiseImageCycleEnded();
    }

    private void ResumeSingleImageAfterMusicUnavailable(bool wasWaitingForMusic)
    {
        if (!wasWaitingForMusic || !_imageAutoAdvance || !CanAutoAdvance())
        {
            return;
        }

        if (LiveClipSettled())
        {
            if (!AdvanceImageCycle() && _imageLoop)
            {
                RestartImageCycle();
            }
            return;
        }

        if (CurrentImageFrame() is not null)
        {
            ArmImageDwell(asStill: LiveVideo.Visibility != Visibility.Visible);
        }
    }

    private void OnImageBgmFailed(int generation, string reason)
    {
        if (generation != _imageBgmGeneration)
        {
            return;
        }

        bool wasWaitingForMusic = WaitForSingleImageMusicEnd();
        _imageBgmFailed = true;
        _imageBgmReady = false;
        MfLog.Write("app: 图文 BGM 播放失败 " + reason);
        RefreshImageMusicPlaybackPolicy(rearmStatic: false);
        ResumeSingleImageAfterMusicUnavailable(wasWaitingForMusic);
    }

    /// <summary>
    /// 把这条的 BGM 放起来。同一地址不重开（翻页/换帖都走这里）；不在图文/文章模式、没有地址、
    /// 或已拆台就收摊。候场那条只装不上声——上台那一拍由 <see cref="Standby"/> 接上。
    /// </summary>
    private void ApplyImageMusic()
    {
        string url = Music ?? string.Empty;

        // 文章页的 ImageGallery 是收着的（台上只有阅读层），所以"在不在台上"要连 _articleMode 一起看。
        bool onStage = ImageGallery.Visibility == Visibility.Visible || _articleMode;
        if (_tornDown || !onStage || url.Length == 0)
        {
            bool wasWaitingForMusic = url.Length == 0 && WaitForSingleImageMusicEnd();
            MfLog.Write($"app: 图文/文章 BGM 不适用 torn={_tornDown} vis={ImageGallery.Visibility} article={_articleMode} len={url.Length}");
            StopImageMusic();
            ResumeSingleImageAfterMusicUnavailable(wasWaitingForMusic);
            return;
        }

        if (string.Equals(url, _bgmUrl, StringComparison.Ordinal)
            && string.Equals(Source ?? string.Empty, _bgmOwnerSource, StringComparison.Ordinal)
            && _bgmOwnerImagePostVersion == _imagePostVersion
            && _bgm.Source is not null)
        {
            RefreshImageMusicPlaybackPolicy(rearmStatic: false);
            return;
        }

        int generation = ++_imageBgmGeneration;
        _imageBgmReady = false;
        _imageBgmFailed = false;
        _imageBgmEnded = false;
        _bgmUrl = url;
        _bgmOwnerSource = Source ?? string.Empty;
        _bgmOwnerImagePostVersion = _imagePostVersion;
        AttachImageMusicEvents(generation);
        RefreshImageMusicPlaybackPolicy(rearmStatic: false);
        try
        {
            _bgm.Source = Windows.Media.Core.MediaSource.CreateFromUri(new Uri(url));
            // 图文/文章没有视频流，音频那一行得读这条独立 BGM 的 mp3 帧头
            StartMediaProbe(url, video: false);
            // 与 ApplyVolume 同一口径：该路百分比 × 总闸（总开关×总音量×视频副开关），候场一律静音。
            // 候场这一拍不要写 Volume=0：MediaPlayer 的音量会落到应用的音频会话组上，
            // 把前台 mpv 一起压成 0（2026-11-25 实测 session volume=0.00、实际无声）。
            if (!_standby)
            {
                _bgm.Volume = Math.Clamp(Volume, 0, 100) / 100.0 * AppSettings().VideoOutFactor;
                _bgm.Play();
            }

            MfLog.Write($"app: 图文/文章 BGM 起播 vol={_bgm.Volume:F2} standby={_standby} · {UrlStub(url)}");
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 图文 BGM 装载失败 " + ex.GetType().Name + " " + ex.Message);
            _bgmUrl = string.Empty;
            _imageBgmFailed = true;
            _imageBgmReady = false;
            _imageBgmGeneration++;
            DetachImageMusicEvents();
            RefreshImageMusicPlaybackPolicy(rearmStatic: true);
        }
    }

    /// <summary>收掉 BGM（切到视频、拆台、或者这条本来就没有音乐）。</summary>
    private void StopImageMusic()
    {
        // 这首歌的探测连同结果一起作废：换到视频条由 MediaOpened 另起一发
        CancelMediaProbe();
        _imageBgmGeneration++;
        DetachImageMusicEvents();
        _imageBgmReady = false;
        _imageBgmFailed = false;
        _imageBgmEnded = false;
        _bgmOwnerSource = string.Empty;
        _bgmOwnerImagePostVersion = -1;
        _bgm.IsLoopingEnabled = true;

        if (_bgmUrl.Length == 0 && _bgm.Source is null)
        {
            return;
        }

        string old = _bgmUrl;
        _bgmUrl = string.Empty;
        try
        {
            MfLog.Write("app: 图文 BGM 收掉 · " + UrlStub(old));
            _bgm.Pause();
            _bgm.Source = null;
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 图文 BGM 停播失败 " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>图文帖：把解析出的图 URL 列表经 WIC 解码后铺到图文层（WebP 用 BitmapImage 常见空白）。
    /// URL 形如 img~live~mp4 的是实况图（live_photo_type=1），解码后把实拍叠上，播一遍停一秒静态图再循环。</summary>
    private async void ShowImagePost(string[] entries)
    {
        // async void 里逃出来的异常会直接打到调度器上（abort、无托管栈可看）。
        // 这里兜住并记账，先让问题可见，再决定怎么修。
        try
        {
            await ShowImagePostCore(entries);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 图文帖装载异常 " + ex.GetType().Name + " · " + ex.Message + " · h=0x" + ex.HResult.ToString("X8"));
        }
    }

    private async Task ShowImagePostCore(string[] entries)
    {
        if (entries.Length == 0 || entries[0].Length == 0)
        {
            OnError("图文帖没有可用的图片地址");
            return;
        }

        // 这一帖自己的代次：解码是异步的，回来时舞台可能已经换成别的条了（见 _imagePostVersion）。
        int version = ++_imagePostVersion;

        // 图 URL 与实拍 URL 分开收：~live~ 右边是实拍 mp4，左边是静态图
        string[] images = new string[entries.Length];
        var lives = new string[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            int at = entries[i].IndexOf("~live~", StringComparison.Ordinal);
            if (at >= 0)
            {
                images[i] = entries[i][..at];
                lives[i] = entries[i][(at + "~live~".Length)..];
            }
            else
            {
                images[i] = entries[i];
                lives[i] = string.Empty;
            }
        }

        _liveUrls = lives;
        _imagePage = 0;
        _liveUrl = lives[0];
        _liveFill = lives[0].Length > 0 ? 0 : 1;   // 新的一帖：实况页从 0 起，静态页整段点亮

        StageError.Visibility = Visibility.Collapsed;
        SetLoading(false);
        ImageGallery.Visibility = Visibility.Visible;
        SetImageModeChrome(true);
        ApplyImageMusic();   // 图文帖的声轨：这条作品带的 BGM（Music 还没到齐也没关系，DP 到了会再叫一次）

        // 换一条图文：先把上一条的图和翻页动画清掉（位图在这里当场还账），
        // 别让上一帖停在第三张的状态带过来。
        CancelImageSlide();
        ClearImageFrames();
        _imageUrls = images;
        _imageFrameCount = images.Length;
        RefreshImageMusicPlaybackPolicy(rearmStatic: false);
        _imageFrames = new DecodedFrame?[images.Length];
        ApplyImagePager(0, _imageFrameCount);
        UpdateLiveVideo();

        int maxWidth = ImageMaxWidth();
        MfLog.Write($"app: 图文帖 · {images.Length} 张 · 解码窗口 3 · 显示宽 {maxWidth}");

        // 只解当前这一张。整组一次解完是 1080×1920×4×23 ≈ 190MB 的尖峰，
        // 而现在常驻的是"编码字节 + 三张位图"。
        DecodedFrame? first = await EnsureImageAsync(0, version, maxWidth);
        if (_tornDown || version != _imagePostVersion)
        {
            // 解到一半换了条：这一帖的图不只不用铺，也不能把图文层重新露出来（那会把新视频盖住）
            MfLog.Write("app: 图文帖解码回来已过时，丢弃（" + entries.Length + " 张）");
            return;
        }

        if (first is null)
        {
            OnError("图文帖的图全部取不下来");
            return;
        }

        ImageStill.Source = first.Source;
        ApplyImagePager(0, _imageFrameCount);
        UpdateLiveVideo();
        ArmImageDwell();   // 第一张：静态三秒、实况等播完

        // 预热下一张：翻页那一刻就不必再等网络 + 解码（失败也不影响）
        _ = PrefetchImageAsync(1, version, maxWidth);
    }

    /// <summary>当前页带实拍就铺上去（播一遍 → 静态图停一秒 → 再循环）；没有就收掉。</summary>
    private void UpdateLiveVideo()
    {
        string url = _imagePage < _liveUrls.Count ? _liveUrls[_imagePage] : string.Empty;
        if (url.Length == 0)
        {
            StopLiveVideo();
            return;
        }

        _liveProgress.Start();

        // 临时探针（查"动图播完不推进"）
        MfLog.Write($"app: 实况装载判定 同址={string.Equals(url, _liveUrl, StringComparison.Ordinal)} 有源={_liveCore?.Source is not null} 有播放器={_liveCore is not null} ver={_liveVersion}");

        // 同一页已经装好就只确保露出来，别重复拉流（滑动落页时常见）
        if (string.Equals(url, _liveUrl, StringComparison.Ordinal)
            && _liveCore?.Source is not null)
        {
            LiveVideo.Visibility = Visibility.Visible;
            return;
        }

        CancelLiveFade();
        _liveVersion++;
        DetachLivePlayer();
        _liveUrl = url;
        LiveVideo.Visibility = Visibility.Visible;
        _handoffStalled = false;

        // 新的一页实况：亮条从 0 起，别把上一页的进度带过来
        _liveFill = 0;
        RefreshImageProgressFill();
        LayoutLiveVideo();   // 上一片的尺寸不作数：先退回铺满，等这一片开出来再收
        _ = LoadLiveAsync(url);
    }

    private async Task LoadLiveAsync(string url)
    {
        try
        {
            if (_tornDown || !string.Equals(_liveUrl, url, StringComparison.Ordinal))
            {
                return;
            }

            // 实况也走播放核门面：mpv 档从 LiveStageFrame 出画，MF 回退档才用元素自己那枚。
            StagePlayer core = EnsureLiveCore();
            bool mpv = core.Software;
            core.AttachAngleSink(mpv ? LiveStageFrame : null);
            core.Open(mpv ? null : Windows.Media.Core.MediaSource.CreateFromUri(new Uri(url)), url);
            core.Play();
        }
        catch (Exception ex)
        {
            // 实拍取失败：盖回静态图，别打断看图
            MfLog.Write("app: 图文实况装载失败 " + ex.GetType().Name + " " + ex.Message);
            _liveCore?.Close();
            LiveVideo.Visibility = Visibility.Collapsed;
            _liveProgress.Stop();
            _liveFill = 1;   // 这一段按静态算：当前段整段点亮
            RefreshImageProgressFill();

            // 这张就当静态的算（播完推进这条链断了，改由三秒表接上）。
            // 还在这一页才起表：已经翻走的话地址早就换/清了，别去动新那一页的计时。
            if (string.Equals(url, _liveUrl, StringComparison.Ordinal)
                && string.Equals(_liveUrl, LiveUrlOf(_imagePage), StringComparison.Ordinal))
            {
                ArmImageDwell(asStill: true);
            }
        }
    }

    /// <summary>实拍播到尾：尾帧保持不透明，静态图从上层渐显盖上去，停一秒，再往后切。</summary>
    private void OnLiveEnded()
    {
        // 版次在事件这一下就取走：排到 UI 线程之前要是已经翻页，这一发尾帧就作废。
        int version = _liveVersion;
        string url = _liveUrl;

        // 临时探针（查"动图播完不推进"）：这一发到底有没有来
        MfLog.Write($"app: 实况到尾 · {_liveCore?.PlaybackSession.PlaybackState} · {_liveCore?.PlaybackSession.Position.TotalSeconds:F2}s");

        DispatcherQueue.TryEnqueue(async () =>
        {
            bool Stale() => _tornDown || version != _liveVersion
                || !string.Equals(url, _liveUrl, StringComparison.Ordinal);

            if (Stale())
            {
                // 临时探针
                MfLog.Write($"app: 实况收尾作废(1) torn={_tornDown} ver={version}/{_liveVersion} url={string.Equals(url, _liveUrl, StringComparison.Ordinal)}");
                return;
            }

            // 尾帧不动，把同一页的静态图从上层渐显盖上去；盖满后再让静态图完整停一秒
            _liveFill = 1;   // 播到尾：亮条满格（最后一拍可能停在 99.x%）
            RefreshImageProgressFill();
            CancelLiveFade();
            if (CurrentImageFrame() is { } still)
            {
                LiveStill.Source = still;
                LiveStill.Opacity = 0;
                LiveStill.Visibility = Visibility.Visible;
                await FadeLiveStillInAsync();
                if (Stale())
                {
                    // 临时探针
                    MfLog.Write($"app: 实况收尾作废(2) torn={_tornDown} ver={version}/{_liveVersion} url={string.Equals(url, _liveUrl, StringComparison.Ordinal)}");
                    return;
                }
            }

            LiveVideo.Visibility = Visibility.Collapsed;
            await Task.Delay(1000);
            if (Stale())
            {
                // 临时探针
                MfLog.Write($"app: 实况收尾作废(3) torn={_tornDown} ver={version}/{_liveVersion} url={string.Equals(url, _liveUrl, StringComparison.Ordinal)}");
                return;
            }

            CancelLiveFade();

            // 临时探针：结算那一刻的四个开关与页位
            MfLog.Write($"app: 实况到尾结算 自动={_imageAutoAdvance} 循环={_imageLoop} 连播={_autoPlay} page={_imagePage} count={ImageCount()} standby={_standby} 图列={ImageGallery.Visibility}");

            // 「自动播放」关掉：不往下一张/下一条走。循环开着就只把这一张的实况重放一遍
            // （两个开关各管各的：一个管"往下走"，一个管"播完再来一遍"）
            if (!_imageAutoAdvance)
            {
                if (_imageLoop)
                {
                    ReplayLiveClip();
                }

                return;
            }

            if (WaitForSingleImageMusicEnd())
            {
                MfLog.Write("app: 单张实况结束，等待 BGM 曲终再交接");
                return;
            }

            // 图文自动切换：播完这一张（含上面那一秒静态图）就该往后推。
            // 推不动（就一张、末张且循环关、或者幕外候场那页）就看循环开关——
            // 循环关就停在末张，循环开着才回零再放一遍。
            if (CanAutoAdvance() && AdvanceImageCycle())
            {
                return;
            }

            if (!_imageLoop)
            {
                return;
            }

            ReplayLiveClip();
        });
    }

    /// <summary>
    /// 实拍开出来了：确认它真的在放。MediaPlayerElement 的 Source 是经元素转给内部播放器的，
    /// 设完源立刻 Play() 那一发偶尔会赶在源真正落地之前——结果停在第一帧不动。
    /// 这里在 MediaOpened 再兜一次；已经过了当前页/换了条的一律不管。
    /// </summary>
    private void OnLiveOpened() => _ui.TryEnqueue(() =>
    {
        if (_tornDown || _liveCore is not { } core
            || !string.Equals(_liveUrl, LiveUrlOf(_imagePage), StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            MfLog.Write($"app: 实况开出来了 · {core.PlaybackSession.PlaybackState} · 时长 {core.PlaybackSession.NaturalDuration.TotalSeconds:F2}s · 循环=false");   // 后半截是临时探针
            LayoutLiveVideo();   // 自然尺寸这一拍才有了：把元素缩到画面大小，画面外不再补黑
            if (core.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
            {
                LiveVideo.Visibility = Visibility.Visible;
                core.Play();
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 实况起播失败 " + ex.GetType().Name + " " + ex.Message);
        }
    });

    /// <summary>
    /// 实拍播不出来（媒体开出来才失败的：403、断流）：收掉覆盖层露出静态图，
    /// 这一张当静态的算——不然"播完推进"那条链断了，这张会一直卡着。
    /// </summary>
    private void OnLiveFailed(string detail) => _ui.TryEnqueue(() =>
    {
        if (_tornDown)
        {
            return;
        }

        MfLog.Write("app: 图文实况播放失败 " + detail);
        LiveVideo.Visibility = Visibility.Collapsed;
        _liveProgress.Stop();
        _liveFill = 1;   // 这一段按静态算：当前段整段点亮
        RefreshImageProgressFill();
        ArmImageDwell(asStill: true);
    });

    /// <summary>当前图文页已解码好的静态图（渐显用）；还没解好就没有介质，直接回落硬切。</summary>
    private ImageSource? CurrentImageFrame()
    {
        if (_imagePage < 0 || _imagePage >= _imageFrames.Length)
        {
            return null;
        }

        return _imageFrames[_imagePage]?.Source;
    }

    /// <summary>尾帧 → 静态图的过渡：尾帧不动，静态图从 0 渐显到 1 盖上去。</summary>
    private async Task FadeLiveStillInAsync()
    {
        try
        {
            var fade = new Storyboard();
            var anim = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(LiveFadeMilliseconds)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(anim, LiveStill);
            Storyboard.SetTargetProperty(anim, "Opacity");
            fade.Children.Add(anim);

            _liveFade = fade;
            fade.Begin();
        }
        catch (Exception ex)
        {
            // 动画起不来就直接盖满，别停在半透明
            MfLog.Write("app: 图文实况渐显失败 " + ex.GetType().Name + " " + ex.Message);
            _liveFade = null;
            LiveStill.Opacity = 1;
            return;
        }

        await Task.Delay(LiveFadeMilliseconds);
    }

    /// <summary>停掉渐显并收起介质层（下一轮从 0 重新盖）。</summary>
    private void CancelLiveFade()
    {
        if (_liveFade is { } fade)
        {
            _liveFade = null;
            fade.Stop();
        }

        LiveStill.Opacity = 0;
        LiveStill.Visibility = Visibility.Collapsed;
        LiveStill.Source = null;
    }

    /// <summary>把实况播放核停下来（事件订阅常驻，错位由版本号/地址作废）。</summary>
    private void DetachLivePlayer()
    {
        if (_liveCore is not { } core)
        {
            return;
        }

        try
        {
            core.Pause();
            core.Close();
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 图文实况停播失败 " + ex.GetType().Name + " " + ex.Message);
        }

        // 实况核是一条独立 mpv 会话：停完就还回去，别让它一直挂在页面里占解码资源。
        // 下一条实况再出现时 EnsureLiveCore 会按需重开。
        try
        {
            // MediaPlayerElement 上还挂着 core.Mf（EnsureLiveCore 里 SetMediaPlayer 挂的）。
            // 官方口径：SetMediaPlayer 挂上去的 MediaPlayer 由调用方负责关，但必须先
            // SetMediaPlayer(null) 从元素上摘下来；元素还拿着已 Dispose 的 MediaPlayer 时，
            // XAML 下一拍访问它就会抛 E_ABORT（0xC000027B 存根异常把进程带走）。
            try
            {
                LiveVideo.SetMediaPlayer(null!);
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 图文实况摘挂播放器失败 " + ex.GetType().Name + " " + ex.Message);
            }

            core.Dispose();
            _liveCore = null;
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 图文实况会话释放失败 " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>
    /// 实况播放核按需建一枚：mpv 是默认档，画面从 <c>LiveStageFrame</c> 出；
    /// MF 只作回退（元素自己的播放器）。
    /// </summary>
    private StagePlayer EnsureLiveCore()
    {
        if (_liveCore is { } existing)
        {
            return existing;
        }

        StagePlayer core = new(DispatcherQueue);
        LiveVideo.SetMediaPlayer(core.Mf);
        core.SetMode(!AppSettings().UseHardwareDecoding);
        core.SetLoop(false);
        core.Volume = 0;   // 实拍动态不出声，整帖只有上面那首 BGM
        core.Opened += OnLiveOpened;
        core.Ended += OnLiveEnded;
        core.Failed += OnLiveFailed;
        _liveCore = core;
        MfLog.Write("app: 实况播放核 → " + core.Backend);
        return core;
    }

    /// <summary>整块收起实况视频（回到图文帖静态图）。</summary>
    private void StopLiveVideo()
    {
        // 临时探针（查"动图播完不推进"）：谁在收实况
        if (_liveUrl.Length > 0)
        {
            MfLog.Write($"app: 收实况 · 在放={_liveCore?.PlaybackSession.PlaybackState}");
        }

        _liveProgress.Stop();
        _liveSeeking = false;   // 拖到一半翻页/拆台：手指那一路就此作废
        _liveVersion++;
        _liveUrl = string.Empty;
        CancelLiveFade();
        DetachLivePlayer();
        LiveVideo.Visibility = Visibility.Collapsed;
    }

    private void Load(string url)
    {
        StageSwitchTrace.Mark("stage.load", TraceSinkId,
            data: $"standby={(_standby ? 1 : 0)} torn={(_tornDown ? 1 : 0)} same={(!string.IsNullOrEmpty(url) && url == _playing ? 1 : 0)} url={UrlStub(url)}");

        // 候场阶段同一 URL 的重复 Load 是舞台层重复盖幕/重复预载的源头：
        // 判定必须发生在清 _pendingLoad、ShowCurtain、SetLoading 之前。
        if (StandbyPreloadDedupPolicy.ShouldSkip(_standby, url, _preloadUrl))
        {
            StageSwitchTrace.Mark("stage.preload.skip", TraceSinkId,
                data: $"reason=already-requested url={UrlStub(url)}");
            return;
        }
        _preloadUrl = string.Empty;

        // 这次目标取代旧的候场预约：即使回到已装载的地址、空地址或拆台态，
        // 也不能让上台时再补装旧的下一条（快下两条再回退会把第 2 条换成第 4 条）。
        _pendingLoad = string.Empty;

        // 拆台期间只落属性：Suspend 后宿主换条会改 Source，但媒体等 Resume 再开，
        // 否则缓存页每 Bind 一次就要白开一路源再马上扔掉。
        if (_tornDown)
        {
            return;
        }

        if (url.Length == 0)
        {
            return;
        }

        if (url == _playing)
        {
            StageSwitchTrace.Mark("stage.load.skip", TraceSinkId, data: "reason=same-playing");
            // 候场曾为别的条目盖幕，回到已装好的这一条时不用重装，
            // 但要恢复它的就绪状态，否则清掉旧预约后只能等硬兜底揭幕。
            if (!_opening && _player.Source is not null)
            {
                _curtainSourceReady = true;
                RequestReveal();
            }

            return;
        }

        // 图文/文章不需要播放会话，照常往下走。

        // 条目一变就先把画面遮住，且必须在下面所有分支之前：
        // 候场不预载、拖拽预览、图文/文章、回退落地这些路不一定走到 LoadAsync，可播放器上
        // 冻结的那一帧是「这一页上次播的内容」——台下页一旦滑进视口，露出的就是上一条甚至
        // 上几条（乒乓页复用时它连着 Bind 过多条却一直没机会装载）。
        // 上一轮只在 LoadAsync 开头盖幕，恰好把这些分支全漏了。
        // 图文/文章本身有满层画面，不拿封面当过渡（会盖在阅读层上）。
        _posterAllowed = !url.StartsWith(ImageScheme, StringComparison.Ordinal) && !IsArticleSource(url);
        ShowCurtain(true);

        // 候场 + 有压力：只记住地址，不装管线。一条 4K 解码面约 200MB，两条就是 745MB 那笔账；
        // 上台那一拍 Standby 翻 false 会回来补装，代价是一次约 700ms 的装载。
        if (_standby && !PreloadAllowed())
        {
            _preloadUrl = url;
            _pendingLoad = url;
            MfLog.Write("app: 候场不预载（内存压力）· " + UrlStub(url));
            // 不开第二条管线，但首块先取进缓存：上台时走缓存命中，别让换台白等 1.5~2.3 秒。
            // 用户自己在设置里关掉「候场预加载」时不预热——那是明确的省流量/省内存取舍。
            if (Service.MemoryHost.StandbyPreload)
            {
                StartLiteWarm(url);
            }

            return;
        }

        // native 档的候场预载：后台只开一枚 NativePlayer 并把首帧解好停住，
        // 不接交换链、不跑 render；上台时 NativePlayerPresenter 直接接管这枚实例。
        // 这条只走 StandbyPreload 允许的档位，内存压力和 SinglePipeline 仍由上面挡住。
        if (_standby && NativeStageBackend.Enabled
            && !url.StartsWith(ImageScheme, StringComparison.Ordinal) && !IsArticleSource(url))
        {
            if (_player.EnsureBackend(owned: true) && _player.Native is not null)
            {
                _preloadUrl = url;
                _pendingLoad = url;
                StageSwitchTrace.Mark("stage.preload.request", TraceSinkId, data: $"url={UrlStub(url)}");
                _player.Native.Preload(url);
                MfLog.Write("native: 候场预载 · " + UrlStub(url));
                return;
            }
        }

        // 换条了：图文帖那条解码链和实况链一律作废（见 _imagePostVersion）。
        // 不作废的话，上一帖解到一半的解码回来会把已经换成视频的舞台重新盖上图文层——
        // 实况还在上面放，底下的视频看不见；反过来也一样。
        _imagePostVersion++;
        CancelImageSlide();
        StopLiveVideo();

        // 换条先把阅读层收了：后面谁上台谁再露，别让上一篇文章盖在新视频上
        HideArticle();

        // 图文帖：Source 编码成 imagepost://url1|url2|…（见 NativeFeed.ParseCards）。
        // 不进 MF（它只吃 mp4），解出来铺到图文层，播放器停下来。
        if (url.StartsWith(ImageScheme, StringComparison.Ordinal))
        {
            _playing = url;
            _opening = false;
            _curtainSourceReady = true;   // 图文不进 MF：没有「新源」要等，图文层本身就是画面
            SetLoading(false);
            StageError.Visibility = Visibility.Collapsed;
            ShowImagePost(url[ImageScheme.Length..].Split('|'));
            _player.Source = null;
            _player.Pause();

            // 图文帖上台：上一条视频的源物当场退役（播放器已经松手，不用等下一次换条）
            Retire(_media, _mfStream, _stream, _tempPath);
            _media = null;
            _mfStream = null;
            _stream = null;
            _tempPath = null;
            return;
        }

        // 长文（文章）：Source 编码成 article://<id>（见 NativeFeed.TryBuildCard）。这类帖没有可播的
        // 视频流，正文随卡片带在 Article 这个依赖属性上，铺到文章层让用户读。播放器与图文层一律收掉。
        if (IsArticleSource(url))
        {
            _playing = url;
            _opening = false;
            _curtainSourceReady = true;   // 文章同理：阅读层铺好即可揭
            SetLoading(false);
            StageError.Visibility = Visibility.Collapsed;
            if (ImageGallery is not null && ImageGallery.Visibility == Visibility.Visible)
            {
                ImageGallery.Visibility = Visibility.Collapsed;
            }

            _player.Source = null;
            _player.Pause();

            // 同上：文章上台，上一条视频的源物当场退役
            Retire(_media, _mfStream, _stream, _tempPath);
            _media = null;
            _mfStream = null;
            _stream = null;
            _tempPath = null;

            ShowArticle();
            return;
        }

        if (ImageGallery is not null && ImageGallery.Visibility == Visibility.Visible)
        {
            ImageGallery.Visibility = Visibility.Collapsed;   // 实况在上面那发 StopLiveVideo 里已经收了
        }

        HideArticle();          // 从文章换到视频/图文：阅读层收掉，正文也别挂在树上
        SetArticleModeChrome(false);

        // 别的舞台开着小窗在放它那条：这边要开始播了，先把那个小窗收掉——
        // 两条声音一起响不是谁想要的。本页自己开的小窗（同一个播放器）不动，它会跟着换台一起变
        if (MiniPlayerWindow.Current is { } mini && !ReferenceEquals(mini.Player, _player))
        {
            mini.Close();
        }

        // 首次真正要放视频时才建 native 会话，不在构造期白占一条。
        if (_player.EnsureBackend(owned: true))
        {
            _player.MfVolumeAllowed = false;
            // 刚接上 native：出画口与可见性要重算，否则 StageFrame 还收着、MF 元素占着位。
            ApplyDecodingMode(reloadOnChange: false);
        }
        else
        {
            // native 起不来：这一页真走 MF，音量必须能写到 MF 上。
            // 之前储存在门面上的「候场=0」这一拍补写一次，否则候场页会按 MF 默认音量出声。
            _player.MfVolumeAllowed = true;
            ApplyVolume();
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

        string? id = VideoIdOf(url);
        return id is null ? url[..cut] : url[..cut] + "?video_id=" + id;
    }

    /// <summary>
    /// 从播放地址的 query 里取 <c>video_id</c>（原值，不解码）；没有就 null。
    /// 换档判"同一条视频"用它：转码档在 www.douyin.com、原画在 iesdouyin.com，
    /// 两边的 host/path 都不同，只有 video_id 是同一条视频的稳定标识。
    /// </summary>
    private static string? VideoIdOf(string url)
    {
        int cut = url.IndexOf('?');
        if (cut <= 0)
        {
            return null;
        }

        const string Key = "video_id=";
        string query = url[(cut + 1)..];
        int at = query.IndexOf(Key, StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }

        int start = at + Key.Length;
        int end = query.IndexOf('&', start);
        string raw = end > start ? query[start..end] : query[start..];
        // 原画那条是我们自己 Escape 过的；转码档的 video_id 是原样。两边都解一次再比，
        // 免得同一个 id 因为百分号编码不同被判成两条视频（那会把续播进度丢掉）。
        return Uri.UnescapeDataString(raw);
    }

    private string RoleTag() => (_standby ? "台下" : "台上") + "·v" + _loadVersion;

    /// <summary>
    /// 日志里的页身份：台上/台下 + 本条地址 + 装载版本。两个舞台页的事件交织在同一个 mf.log 里，
    /// 不带上这一截就分不清「这条 Opening 是前台在等，还是幕外那条在预热」——排查换台卡顿时正缺这个。
    /// </summary>
    private string PageTag() => RoleTag() + "·" + UrlStub(_playing);

    /// <summary>
    /// 候场被内存压力挡下时的折中：不开解码管线，只把首块（连同 moov 头）取进缓存。
    /// 实测上台时 PrimeAsync 走缓存命中只要 32~62ms，冷网络则要 1.5~2.3 秒——那 1.5~2.3 秒就是
    /// 关掉预载后「切换视频阻塞」的全部差价。代价只有几 MB 块缓存，不是 90~200MB 的第二条管线。
    /// </summary>
    private void StartLiteWarm(string url)
    {
        // 图文/文章不是网络视频，没有首块可预热
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // 这个地址的首块刚取过（回看、连着来回切）：不再惊动网络
        if (MediaCache.Has(url, 0))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            long began = Environment.TickCount64;
            try
            {
                using HttpRangeStream stream = new(url);
                await stream.PrimeAsync().ConfigureAwait(false);
                MfLog.Write($"net: 候场轻预热 {Environment.TickCount64 - began}ms · {UrlStub(url)}");
            }
            catch (Exception ex)
            {
                // 轻预热纯属优化：失败不影响上台后自己重装，也不该把页面推进错误态
                MfLog.Write($"net: 候场轻预热没成（不影响上台装载）{ex.GetType().Name} · {UrlStub(url)}");
            }
        });
    }

    /// <summary>
    /// 换台装载：取数走 HttpRangeStream（自带 UA/Referer，先 PrimeAsync 确认 CDN 接受分段请求），
    /// 交媒体用 MediaSource.CreateFromStream；Range 这条路走不通再回退整段落地（老的保底路）。
    /// </summary>
    private async Task LoadAsync(string url)
    {
        int version = ++_loadVersion;
        StageSwitchTrace.Mark("stage.load.async", TraceSinkId,
            data: $"version={version} standby={(_standby ? 1 : 0)} url={UrlStub(url)}");
        bool stayPaused = _pauseNextLoad;   // 这一发是不是"暂停着换的档"（认领后清掉，别漏给下一发）
        _pauseNextLoad = false;
        _playing = url;
        _opening = true;
        _ended = false;
        _switchStartedMs = Environment.TickCount64;

        StageError.Visibility = Visibility.Collapsed;
        // 幕布在 Load 换条那一刻已经盖上（含候场不预载分支），这里不再重复盖
        SetLoading(true);
        RestartLoadWatch();   // 加载圈本来就是亮的时候（连着换台），SetLoading 会直接返回，这里得补一次
        ProgressSlider.Value = 0;

        // 装载起点：后面要取首块（可能走网络）。这一行必须在取流之前——首块要是挂住了，
        // "app: Play" 那行根本不会出现，日志里就只剩一枚亮着的加载圈和一条来路不明的地址。
        long loadStarted = Environment.TickCount64;
        _loadStartedMs = loadStarted;
        MfLog.Write($"{RoleTag()} load: 起 · {UrlStub(url)}");

        // 续播点先算出来（切档那条是按**新地址**记的、回看那条是上次看到哪儿）：
        // 一路上它既要喂给 WarmAsync 预取，也要在装载落地后真跳过去。
        double resume = 0;
        double resumeTotal = 0;
        if (_progress.TryGetValue(url, out double saved) && _duration.TryGetValue(url, out double savedTotal)
            && savedTotal > 0.5 && saved > ResumeMinSeconds && saved < savedTotal - 0.5)
        {
            resume = saved;
            resumeTotal = savedTotal;
        }

        _resumeTarget = resume;
        _resumeMediaOpened = false;

        MediaSource? media = null;
        string? tempPath = null;
        HttpRangeStream? stream = null;
        IRandomAccessStream? mfStream = null;
        // mpv 自己直连取流（实例选项带 UA/Referer），MF 那条装载链一个都不建。
        // 之前无论后端都跑 HttpRangeStream + CreateFromStream + 临时文件兜底，而
        // StagePlayer.Open 的 mpv 分支只用 url，产出的 media/stream 全被丢弃——等于每条
        // 视频下两份，做完的缓冲只能等收尸，换台时内存大幅来回晃（586~704MB）。
        bool ownFetch = _player.Software;
        if (ownFetch)
        {
            MfLog.Write("load: mpv 直通 · 跳过 MF 装载链");
        }
        else
        {
            try
            {
                // PrimeAsync 会同步确认 CDN 接受分段请求（/play/ 那条会先 302 到 weba 节点），
                // 失败在这里就能抓到——CreateFromStream 本身不碰网络，MF 要到自己的线程上读数据才报错，那时已经来不及回退。
                stream = new HttpRangeStream(url);
                await stream.PrimeAsync();

                // 带续播点起播：先把 seek 落点附近取进内存再交给播放器，
                // 否则 MF 落到那个偏移的第一读就是同步 HTTP（100~300ms 断供），那一下就是往回切的掉帧。
                if (resumeTotal > 0)
                {
                    await stream.WarmAsync((long)(resume / resumeTotal * stream.Length), CancellationToken.None);
                }

                // 包装必须留住：换台收尸时要显式 Dispose，不能只赌 MediaSource.Dispose 会级联到它。
                mfStream = stream.AsRandomAccessStream();
                media = MediaSource.CreateFromStream(mfStream, "video/mp4");
            }
            catch (Exception rangeFailure)
            {
                // Range 这条路没走通：刚建好的流与包装还没挂到播放器上，当场松掉。
                // 原来这里只丢引用，1MB 工作缓冲要等 GC 才还、Block 区的账也一直挂着。
                try { mfStream?.Dispose(); } catch { /* 回退路径不因清理失败中断 */ }
                mfStream = null;
                try { stream?.Dispose(); } catch { /* 同上 */ }
                stream = null;

                // 回退到整段落地：这是最早真正播出来过的那条路，代价是要等下载完。
                // **原画不走这条**：原片可能几 GB，整段落地等于起播前先下完，比直接判失败更糟。
                try
                {
                    if (IsOriginalUrl(url))
                    {
                        throw new InvalidOperationException("原画不支持整段落地回退");
                    }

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

        }

        if (version != _loadVersion || _tornDown)
        {
            // 已被后续装载取代（或页面已拆），这条作废。
            // 它还没挂到播放器上，可以当场松：源物 + 分段流的 1MB 工作缓冲一起归还，不用进待葬队列。
            DeleteTempFile(tempPath);
            try
            {
                media?.Dispose();
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 作废装载的源物释放抛了 " + ex.GetType().Name + " · " + ex.Message);
            }

            if (mfStream is not null)
            {
                try
                {
                    mfStream.Dispose();
                }
                catch (Exception ex)
                {
                    MfLog.Write("app: 作废装载的流包装释放抛了 " + ex.GetType().Name + " · " + ex.Message);
                }
            }

            if (stream is not null)
            {
                try
                {
                    stream.Dispose();
                }
                catch (Exception ex)
                {
                    MfLog.Write("app: 作废装载的流释放抛了 " + ex.GetType().Name + " · " + ex.Message);
                }
            }

            return;
        }

        MediaSource? previous = _media;
        IRandomAccessStream? previousMfStream = _mfStream;
        HttpRangeStream? previousStream = _stream;
        string? previousTemp = _tempPath;
        _media = media;
        _mfStream = mfStream;
        _stream = stream;
        _tempPath = tempPath;
        _stayPaused = stayPaused;   // 暂停着换的档：交给 Playing 那一档收尾（位置跳完再停画面）
        MfLog.Write($"{RoleTag()} load: 源就绪 {Environment.TickCount64 - loadStarted}ms · {(ownFetch ? "mpv 直连" : tempPath is null ? "分段流" : "整段落地")} · {UrlStub(url)}");
        MfLog.Write($"{RoleTag()} app: Play " + UrlStub(url));
        // 软解档：MF 实验后端要复用这条已 PrimeAsync 的 Range 流（自己发 http 会 403），
        // Range 失败时的整段落地文件则作为本地兜底地址；libVLC 两条都不用，仍吃原 url。
        // 对照实验：默认走的还是直接覆盖 Mf.Source。开着 WDY_MEM_DETACH 时先摘旧拓扑，
        // 旧源物仍进待葬队列延后 Dispose，不碰「当场关源会炸 RO_E_CLOSED」那条红线。
        if (DetachBeforeOpen && !ownFetch)
        {
            _player.Detach();
            MfLog.Write("load: 换源前拆旧拓扑（WDY_MEM_DETACH）");
        }

        // 手动 SMTC 路线：卡片由 SystemMediaSession 的专用宿主统一发布，与本播放器无关。
        // 这里照常把源给 Mf；不包 MediaPlaybackItem 显示属性（自动集成已全关，设了也没用）。
        // 候场页连音轨都不建：否则它的 WASAPI 会话被音量 0 压住，前台实例会跟着没声。
        // 播放意图随装载一次带下去（计划 §2.1）：候场=装载即暂停，不再“先播再停”。
        StagePlayIntent intent = _standby ? StagePlayIntent.Standby
            : stayPaused ? StagePlayIntent.Paused
            : StagePlayIntent.Play;
        bool forceReload = _forceReloadNext;
        _forceReloadNext = false;
        _player.SetAudioEnabled(!_standby);
        if (_player.Software)
        {
            // 倍速是会话级属性：在解暂停前把当前用户值写进去，起播就不会先按 1x 跑一拍
            // （计划 §3.3）。MF 档仍在 Playing 那一拍由 ApplyRate 收尾。
            _player.PlaybackSession.PlaybackRate = Math.Clamp(_rate, SpeedMin, SpeedMax);
        }

        _player.SetB2LiteShadowUrl(PickShadowUrl(url));
                _player.Open(media, url, stream, tempPath, startSeconds: resume, intent: intent, forceReload: forceReload, cacheKey: ItemId);

        if (_player.Software)
        {
            // mpv 的暂停由 per-file pause=yes 落实，不会再有 Playing 那一拍来收尾。
            // 不清这笔账的话，用户点播放会被 _stayPaused 又按回去（计划 §2.2 的意图口径）。
            _stayPaused = false;
        }

        // 新源这才真正换上播放器。此前旧源在装载途中抛的 Playing 会把加载圈提前收掉
        // （快速划时几乎每轮都有，日志 `状态 Playing · 0.8s · 装载中`），那一发不能当揭幕依据。
        // 不在这里主动 RequestReveal：新源自己的 Opening→Playing 会再收一次灯，那才是可信的；
        // 万一没来，3 秒超时兜底也会接住。
        // mpv 例外：Open 只是下发 loadfile，此时还可能 Present 上一条残留的旧帧；
        // 源就绪要等它的 FirstFrame（file-loaded 之后真正出帧）再由 OnMediaOpened 置真。
        _curtainSourceReady = !_player.Software;
        MfLog.Write("幕布: 源就绪"
            + (_player.Software ? "（mpv 等首帧）" : string.Empty)
            + " · " + UrlStub(url));

        // 期限从"源落下"起算：装载自己花掉的网络时间不该吃掉这一跳的窗口
        _resumeDeadlineMs = Environment.TickCount64 + ResumeDeadlineMs;
        ApplyResumeSeek("Source 落下");   // 跳点最早的一次机会；管线不认还有 MediaOpened 与 Playing 两次
        if (intent == StagePlayIntent.Play)
        {
            // 候场/保持暂停的装载由 per-file 选项停住，不能再补一发 Play 把意图改回起播。
            _player.Play();
        }

        // 上一条现在才真正松手：按延后收尸的规矩处理（线程池上关管线、删落地文件）
        Retire(previous, previousMfStream, previousStream, previousTemp);

        // 诊断时间线：每换一条记一行内存读数，配合 VS 快照判断坡从第几条起爬
        int corpses;
        lock (_corpseGate)
        {
            corpses = _corpses.Count;
        }

        MfLog.Write($"app: 换台后内存 " + MemNote() + (_player.CacheNote()) + $" · 待葬 {corpses}");
    }

    /// <summary>
    /// 换下来的播放源进待葬队列。UI 线程只做这一下入队；到点后的 Dispose 在线程池上跑（见 <see cref="ReapLoopAsync"/>）。
    /// 不 Dispose 会叠管线、当场 Dispose 会炸 RO_E_CLOSED——延后 + 异步是这两个约束之间的落点。
    /// </summary>
    private void Retire(MediaSource? source, IRandomAccessStream? mfStream, HttpRangeStream? stream, string? tempPath)
    {
        if (source is null && mfStream is null && stream is null && tempPath is null)
        {
            return;
        }

        lock (_corpseGate)
        {
            EnqueueCorpse(new Corpse
            {
                Source = source,
                MfStream = mfStream,
                Stream = stream,
                Temp = tempPath,
                RetiredMs = Environment.TickCount64,
            });
        }
    }

    /// <summary>入队并按需起收尸线程。调用方必须已持有 <see cref="_corpseGate"/>。</summary>
    private void EnqueueCorpse(Corpse corpse)
    {
        _corpses.Enqueue(corpse);
        if (_reaper is null)
        {
            _reaper = Task.Run(ReapLoopAsync);
        }
    }

    /// <summary>
    /// 松开一具上的一条引用。任何一层抛异常都只记一行，后面几层照旧走——
    /// 原来只 try 了 source.Dispose()，一层炸了整条链就断在那儿。
    /// </summary>
    private static bool TryRelease(string what, Action? release)
    {
        if (release is null)
        {
            return true;
        }

        try
        {
            release();
            return true;
        }
        catch (ObjectDisposedException)
        {
            // 已被 MediaSource.Dispose() 级联释放：目的达到了，不算失败。
            // 不这么认的话，每具都会走「转 UI → 重试 3 次 → 放弃」，日志刷屏还看不出真相。
            return true;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // WinRT 适配器重复关源报 RO_E_CLOSED 一类，同上按"已经关掉了"处理
            return true;
        }
        catch (Exception ex)
        {
            MfLog.Write($"app: 收尸 {what} 释放抛了 {ex.GetType().Name} · {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 按序松开整条链：先关源（MF 停读），再关 WinRT 流适配器，最后关我们自己的分段流。
    /// 三层都幂等（HttpRangeStream 有 _released 保护，RCW 的 Dispose 也是），重试时重复调无副作用。
    /// </summary>
    private static bool ReleaseCorpse(Corpse corpse)
    {
        bool ok = true;
        ok &= TryRelease("源物", corpse.Source is null ? null : corpse.Source.Dispose);
        ok &= TryRelease("流包装", corpse.MfStream is null ? null : corpse.MfStream.Dispose);
        ok &= TryRelease("分段流", corpse.Stream is null ? null : corpse.Stream.Dispose);
        return ok;
    }

    /// <summary>
    /// Dispose 之后源是不是真的落到 Closed。实测（<c>tools/SourceStateProbe</c>）：Dispose 同步生效，
    /// 调用返回时 State 已经是 Closed。把它记进日志，用来证明「显式释放确实落地」，
    /// 而不是只关掉了一个托管壳——反过来，如果这一列长期是 0，就说明释放没真正发生。
    /// </summary>
    private static bool IsClosedAfterRelease(MediaSource? source)
    {
        if (source is null)
        {
            return false;
        }

        try
        {
            return source.State == MediaSourceState.Closed;
        }
        catch
        {
            // RCW 已经彻底废掉、连状态都读不出来：释放目的达到了，按已关闭算
            return true;
        }
    }

    /// <summary>
    /// 收尸循环：睡 500ms 看一眼队头，到期就连 Dispose 带删落地文件一起做——全程线程池，不占 UI。
    /// 队列空了自己退场（在锁里置空，和 Retire 的"空就起"配成一对，不留真空窗口）。
    /// 释放失败不再丢尸体：转 UI 兜底一次，仍失败就重试入队（最多 <see cref="MaxReapRetries"/> 轮）。
    /// </summary>
    private async Task ReapLoopAsync()
    {
        while (true)
        {
            await Task.Delay(100).ConfigureAwait(false);

            long now = Environment.TickCount64;
            var due = new List<Corpse>();
            long minWait = long.MaxValue, maxWait = 0;
            lock (_corpseGate)
            {
                while (_corpses.Count > 0 && now - _corpses.Peek().RetiredMs >= SourceReapDelayMs)
                {
                    Corpse corpse = _corpses.Dequeue();
                    long waited = now - corpse.RetiredMs;
                    minWait = Math.Min(minWait, waited);
                    maxWait = Math.Max(maxWait, waited);
                    due.Add(corpse);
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

            int sources = 0, wrappers = 0, streams = 0, retries = 0, closedConfirmed = 0;
            foreach (Corpse corpse in due)
            {
                if (ReleaseCorpse(corpse))
                {
                    sources += corpse.Source is null ? 0 : 1;
                    wrappers += corpse.MfStream is null ? 0 : 1;
                    streams += corpse.Stream is null ? 0 : 1;
                    closedConfirmed += IsClosedAfterRelease(corpse.Source) ? 1 : 0;
                    DeleteTempFile(corpse.Temp);
                    continue;
                }

                // 线程池上多半是线程亲和问题：整具转回 UI 再试一次，别的层也一起重来（都幂等）。
                // 原来 UI 兜底再失败就只写一行日志把这具永久丢了，那才是会线性累积的口子。
                void RetryOrDrop()
                {
                    lock (_corpseGate)
                    {
                        if (++corpse.Retries <= MaxReapRetries)
                        {
                            corpse.RetiredMs = Environment.TickCount64;
                            EnqueueCorpse(corpse);
                        }
                        else
                        {
                            MfLog.Write($"app: 收尸放弃一具（重试 {MaxReapRetries} 轮仍失败）"
                                + $" · 源 {corpse.Source is not null} · 包装 {corpse.MfStream is not null}");
                        }
                    }
                }

                bool posted = _ui.TryEnqueue(() =>
                {
                    if (ReleaseCorpse(corpse))
                    {
                        DeleteTempFile(corpse.Temp);
                        return;
                    }

                    RetryOrDrop();
                });

                if (!posted)
                {
                    RetryOrDrop();   // 窗口正在关，UI 队列不收了：别把尸体就这么丢了
                }

                retries++;
            }

            MfLog.Write($"app: 收尸 {due.Count} 具（待 {minWait}~{maxWait}ms · 确认关闭 {closedConfirmed}）后内存 " + MemNote()
                + $" · 显式释放 源{sources} 包装{wrappers} 流{streams} · 转UI {retries}");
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

        // 快速连划时上一发的首帧事件可能排在当前装载之后才到；它带的是旧 URL，
        // 拿它揭当前这层幕就会露出上一条。URL 对不上直接丢掉。
        if (_player.Software
            && (_player.HasPresentedFrame(_playing) != true
                || !string.Equals(_player.OpenedUrl, _playing, StringComparison.Ordinal)))
        {
            MfLog.Write("幕布: 忽略迟到的首帧 · 事件 " + UrlStub(_player.OpenedUrl) + " · 当前 " + UrlStub(_playing));
            return;
        }

        using var measured = StageSwitchTrace.Current?.Measure("stage.media-opened", StageFrame.TraceSinkId) ?? default;
        _firstFrameTickMs = Environment.TickCount64;
        StageSwitchTrace.Mark("stage.first-frame", StageFrame.TraceSinkId,
            data: $"standby={(_standby ? 1 : 0)} url={UrlStub(_playing)}");
        var session = _player.PlaybackSession;
        MfLog.Write($"{PageTag()} MediaOpened 总长 {session.NaturalDuration.TotalSeconds:F1}s · 画面 {session.NaturalVideoWidth}x{session.NaturalVideoHeight}");

        // 硬解管线占多少，MF 不对外暴露；按"宽高 × 1.5(NV12) × 8 张"估一个量级（1080p≈25MB，4K≈100MB）。
        // 只用来把 anon 抬到正确量级，让缓存知道该让位，不参与任何精确判断。
        AccountStageEstimate((int)session.NaturalVideoWidth, (int)session.NaturalVideoHeight);

        // 软解模式下画布由 vmem 的 OnFormat 按真实帧尺寸建，不在这里按 session 的自然尺寸猜
        // 媒体开出来 = 可以跳了：换档那条路的第二次机会（管线咽掉的那一跳在这里补上）
        _resumeMediaOpened = true;
        ApplyResumeSeek("MediaOpened");

        // 装载的账在 MediaOpened 就基本定了（_playing 早在 LoadAsync 开局就落了）：档位那几行在这里先对一次，
        // Playing 那一档不一定会再走到（换档就是这种情况），脸上不能一直空着
        SyncQualityMenu();

        // 当前播放流换了（切清晰度/换条）：详情页若正开着就重摊那两枚规格标签。
        // 页面停在详情档时没有别的事件会来，不补这一拍会一直留着上一条流的分辨率/码率。
        if (_sidePage == SidePage.Detail)
        {
            RefreshDetailPage();
        }

        // 压缩方式 / 音频两行：等首帧落地再探，别跟播放器抢首块带宽；只认 _playing 这条真在播的地址
        StartMediaProbe(_playing, video: true);

        // mpv 的首帧事件（FirstFrame）现在才代表新文件第一帧真的上屏了：
        // 换条时先开闸再揭幕，避免把上一条残留的最后一帧当成新画面放出来。
        if (_player.Software && _curtainOn)
        {
            _curtainSourceReady = true;
            MfLog.Write("幕布: 首帧落地 · " + UrlStub(_playing));
            RequestReveal();
        }
    }

    /// <summary>
    /// 起一发容器头探测（mp4 视频轨 + 音轨 / 图文 BGM 的 mp3 帧头，见 <see cref="MediaProbe"/>）。
    /// 结果只认发起那一刻的 url：换条或换歌会 cancel 上一发，晚到的旧包不许盖到新条上。
    /// <paramref name="video"/> 为 true 时「压缩方式」行走解析中转圈；图文 BGM 只解音频。
    /// </summary>
    private void StartMediaProbe(string url, bool video)
    {
        _mediaCts?.Cancel();
        _mediaCts?.Dispose();
        _mediaCts = null;
        _audioInfo = string.Empty;
        _videoCodecInfo = string.Empty;
        _videoCodecBusy = false;

        if (url.Length == 0 || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            if (_sidePage == SidePage.Detail)
            {
                RefreshDetailPage();
            }

            return;
        }

        _videoCodecBusy = video;
        if (_sidePage == SidePage.Detail)
        {
            RefreshDetailPage();   // 先把「压缩方式」那一行换成解析中的转圈
        }

        var cts = new CancellationTokenSource();
        _mediaCts = cts;
        _ = Task.Run(async () =>
        {
            MediaProbe.Details details;
            try
            {
                details = await MediaProbe.DescribeAsync(url, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 媒体参数解析失败 " + ex.GetType().Name + " · " + ex.Message);
                _ui.TryEnqueue(() =>
                {
                    if (_tornDown || !ReferenceEquals(cts, _mediaCts) || cts.IsCancellationRequested)
                    {
                        return;
                    }

                    _videoCodecBusy = false;
                    if (_sidePage == SidePage.Detail)
                    {
                        RefreshDetailPage();
                    }
                });
                return;
            }

            _ui.TryEnqueue(() =>
            {
                if (_tornDown || !ReferenceEquals(cts, _mediaCts) || cts.IsCancellationRequested)
                {
                    return;
                }

                _videoCodecBusy = false;
                _audioInfo = details.Audio;
                _videoCodecInfo = details.Video;
                if (_sidePage == SidePage.Detail)
                {
                    RefreshDetailPage();
                }
            });
        }, cts.Token);
    }

    /// <summary>收掉在飞的那一发（换条/拆台），免得旧结果回来盖住新条。</summary>
    private void CancelMediaProbe()
    {
        _mediaCts?.Cancel();
        _mediaCts?.Dispose();
        _mediaCts = null;
        _audioInfo = string.Empty;
        _videoCodecInfo = string.Empty;
        _videoCodecBusy = false;
        CancelOriginalSizeProbe();
    }

    /// <summary>收掉原画体积那一发（换条/拆台），并清掉账——下一条件不许继承上一条的体积。</summary>
    private void CancelOriginalSizeProbe()
    {
        _originalSizeCts?.Cancel();
        _originalSizeCts?.Dispose();
        _originalSizeCts = null;
        _originalBytes = 0;
        _originalSizeUrl = string.Empty;
        _originalSizeText = string.Empty;
    }

    /// <summary>
    /// 把画面接到 <see cref="_resumeTarget"/> 上（0 = 这一发从零起播）。装载的每个节点各来一次：
    /// Source 落下、MediaOpened、第一次 Playing——状态事件是连着来的，"换档重装"不一定再走到 Playing 那一档，
    /// 只在那一处跳的话，用户看到的就是"换了档又从零开始"。跳没跳成由 250ms 那一拍认账（见 <see cref="SettleResume"/>）。
    /// </summary>
    private void ApplyResumeSeek(string why)
    {
        if (_tornDown || _resumeTarget <= 0 || Environment.TickCount64 > _resumeDeadlineMs)
        {
            return;
        }

        if (_player.Software)
        {
            // mpv 的落点随 loadfile 的 start= 一次带下去（计划 §2.2）。这里再补 seek 会和
            // per-file start 打架、多一次缓冲；真正没落地由后端补一次受代次保护的 seek。
            return;
        }

        var session = _player.PlaybackSession;
        if (!session.CanSeek)
        {
            MfLog.Write($"app: 回跳 {_resumeTarget:F1}s（{why}）先放着 · 还跳不了");
            return;
        }

        try
        {
            session.Position = TimeSpan.FromSeconds(_resumeTarget);
            MfLog.Write($"app: 回跳 {_resumeTarget:F1}s（{why}）");
        }
        catch (Exception ex)
        {
            MfLog.Write($"app: 回跳 {_resumeTarget:F1}s（{why}）失败：{ex.GetType().Name} · {ex.Message}");
        }
    }

    /// <summary>
    /// 那一跳到底落没落地，250ms 那一拍认一次：这一发的媒体开出来之后、播放点进到跳点跟前就销账
    /// （这一刻起续播表按新位置记账）；过期还没落地也销账——不销的话续播表会被一直拦着不记，
    /// 后面的换档就接不上真位置了。落地那一下必须认这一发的 MediaOpened：换档时老流那边排队的
    /// 一跳也可能落到位，别把那一跳当成跳成了。
    /// </summary>
    private void SettleResume(double seconds)
    {
        if (_resumeTarget <= 0)
        {
            return;
        }

        if (_resumeMediaOpened && seconds >= _resumeTarget - ResumeLandedSlackSeconds)
        {
            MfLog.Write($"app: 回跳到位 {seconds:F1}s");
            _resumeTarget = 0;
        }
        else if (Environment.TickCount64 > _resumeDeadlineMs)
        {
            MfLog.Write($"app: 回跳没落地（过期，现在 {seconds:F1}s）");
            _resumeTarget = 0;
        }
    }

    /// <summary>播放状态变了：Playing 那一档里做起播收尾（续播跳点、倍速、候场即停）。</summary>
    private void OnPlaybackState()
    {
        if (_tornDown)
        {
            return;
        }

        MediaPlaybackState state = _player.PlaybackSession.PlaybackState;
        using var measured = StageSwitchTrace.Current?.Measure("stage.state-ui", StageFrame.TraceSinkId,
            data: $"state={state} standby={(_standby ? 1 : 0)}") ?? default;
        SyncDanmakuMotion();   // 暂停把在飞的弹幕按住、恢复再放开——弹幕跟视频时间走

        // 操作中心卡片的播放/暂停图标跟着状态变。暂停时刷表停了，得在这里补一发。
        SystemMediaSession.UpdateStatus(_player, state);

        // 状态是修"换档/换台跟不上"时唯一的现场记录：掉帧的、卡 loading 的、跳点落不地的，都从这几行看出来
        MfLog.Write($"{PageTag()} 状态 {state} · {_player.PlaybackSession.Position.TotalSeconds:F1}s · {(_opening ? "装载中" : "在放")}");

        if (state == MediaPlaybackState.Playing)
        {
            // 播完归零后，换台/候场轮换会让旧会话迟到一发 Playing，位置还停在末尾。
            // 实测：20:11:22.966 归零，20:11:25.324 同一条又抛 Playing · 600.7s/600s；
            // 若在这里解掉 _ended 闸，250ms 刷表会把刚归零的进度条用 session.Position
            // 再写回末尾——表现就是“连播切换时进度条没归位”。
            // 真正的新起播在 LoadAsync/LoopBack 里已清 _ended，这里拦的只会是迟到事件。
            // 只挡“解闸”这一步；候场 Pause 等收尾照常走（迟到的候场流仍必须停住）。
            var session = _player.PlaybackSession;
            double tailPos = session.Position.TotalSeconds;
            double tailTotal = session.NaturalDuration.TotalSeconds;
            bool staleTail = _ended && tailTotal > 0 && tailPos >= tailTotal - 1.0;

            // 真正重新起播了：解除播完时的刷表锁（LoopBack/LoadAsync 也会清，
            // 这里兜住从候场恢复、换清晰度等不经过 LoadAsync 的起播路径）。
            if (!staleTail)
            {
                _ended = false;
            }
            else
            {
                MfLog.Write($"{PageTag()} 状态 Playing 迟到末尾 {tailPos:F1}/{tailTotal:F1}s · 不解刷表闸");
            }

            // 候场：媒体开出来、首帧解好就停住。这一步必须放在 _opening 判断之前——
            // libVLC 缓冲恢复会重复抛 Playing，那时 _opening 已是 false，下面那条
            // 「!_opening → return」会把候场流放过去：它便一直解码、一直占着 aout，
            // 还周期性把音量压成 0（§41：软解播放一会没音频）。
            if (_standby)
            {
                // 候场这条是幕外的：它的加载圈没有任何人看得见，留着只会变成"上台后还挂着一枚圈"的隐患。
                // 这里必须显式收灯——下面的 `_opening` 收尾在 return 之后，走不到。
                SetLoading(false);

                if (_player.Software)
                {
                    // mpv 候场是 pause=yes,aid=no 装进来的（计划 §2.1）：不会走到 Playing，
                    // 也就没有“先播一截再补停”这一步。真走到这里也不能补 Pause——
                    // 那会把正在升台的新前台按停。
                    return;
                }

                _player.Pause();

                // 看过的那条要把画面停在续播点，而不是 0 秒首帧；下面 Playing 档的
                // ApplyResumeSeek 会被这个 return 跳过，所以这里补一次。
                ApplyResumeSeek("候场");
                return;
            }

            // 不管是新装载落地，还是从暂停/候场恢复：250ms 刷表这一拍都必须活着。
            // 它被 Paused 停过表，这里不拉回来就是"进度条有概率不动"——恢复播放永远会走到这一档。
            _transport.Start();

            // 候场转上台：这条才是现在在放的，抢过卡片发布权并把这条的元数据发出去。
            // （OnInfoChanged 在我们还是候场时被闸门挡掉了，这里有气口补一发。）
            if (!_opening)
            {
                PushSystemMedia();
            }

            if (!_opening)
            {
                // 暂停后续播：不该把续播点、倍速这些"起播时才做一次"的事再走一遍
                SetLoading(false);
                StageError.Visibility = Visibility.Collapsed;   // 真放起来了：之前那句"取不到数据"收掉
                UpdatePlayPauseGlyph();
                RefreshTransport();
                return;
            }

            _opening = false;
            SetLoading(false);
            if (_loadStartedMs > 0)
            {
                // 用户真正等的是这一段：装载起 → 首次 Playing（音频一般也在这前后出声）
                MfLog.Write($"{PageTag()} 起播 {Environment.TickCount64 - _loadStartedMs}ms（装载起 → Playing）");
            }

            UpdatePlayPauseGlyph();
            ApplyRate();

            // "正在放"到这一刻才算数：下拉框的选中行（与档位表）都以它为准——
            // 首条视频那一下同步发生在 _playing 落下来之前，这里不补一次，脸上就是空的
            SyncQualityMenu();

            // 续播/换档那一跳的最后一次机会：Source 落下与 MediaOpened 已经各试过一回
            ApplyResumeSeek("Playing");

            // 暂停着换的清晰度：位置已经跳到位，把画面停住——用户按过暂停，换档之后还得是暂停
            if (_stayPaused)
            {
                _stayPaused = false;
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
        ReportPlayProgress(ItemId, force: true);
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
        if (_tornDown || _ended)
        {
            return;
        }

        // 播完这一拍先锁住刷新：Ended 事件与 250ms 刷表可能同一帧排队，
        // 后者会把 ProgressSlider 从刚清零的 0 再写回末尾。
        _ended = true;
        _opening = false;
        _transport.Stop();
        SetLoading(false);
        UpdatePlayPauseGlyph();   // 结束后底栏/中间播放键都回到“可重播”

        // 候场那条也可能播到底（短视频），它不是场上的：不推列表，也不循环（停在那儿等上场）
        if (!IsLoaded || _standby)
        {
            return;
        }

        // 播完这一条：先把完整进度记上，再交给宿主换下一条/回卷。
        ReportPlayProgress(ItemId, force: true, atEnd: true);

        // 播完就把续播账归零：连播换台时不能让下一条按末尾续播，
        // 非连播回卷时也不能让同一地址下次装载又跳到末尾。
        ResetResumePoint(_playing);

        // 播完这一拍再对齐一次共享设置：页面缓存/绑定回灌都可能让 _autoPlay
        // 停在构造时的默认值，不能让播放行为跟着旧镜像走。
        SyncAutoPlayFromSettings();
        if (_autoPlay)
        {
            // 连播换台前先把画面上的进度条归零；宿主随后推列表换下一条。
            ResetEndedProgress();
            Ended?.Invoke(this, EventArgs.Empty);   // 连播：交给宿主推列表，换下一条
            return;
        }

        LoopBack();
    }

    /// <summary>
    /// 媒体自己播到结尾时，进度条还停在总时长上；换条/回卷前先把进度条与时间字归零。
    /// 只动显示，不碰续播账（<see cref="ResetResumePoint"/> 单独负责）。
    /// </summary>
    private void ResetEndedProgress()
    {
        if (_tornDown)
        {
            return;
        }

        ProgressSlider.Value = 0;
        double total = _player.PlaybackSession.NaturalDuration.TotalSeconds;
        TimeLabel.Text = total > 0
            ? FormatTime(0) + " / " + FormatTime(total)
            : FormatTime(0);
        MfLog.Write("app: 播完进度归零 " + UrlStub(_playing));
    }

    /// <summary>
    /// 没开连播时播到底：回到 0 秒接着放（单条循环）——用户点名的行为，别停在最后一帧。
    /// 弹幕跟着回卷：<see cref="SeekDanmaku"/> 把在飞的对回视频钟、游标重新摆到开头，
    /// 之后按 0 重新吐。续播表从这一拍起按新位置记——和用户自己把进度条拖回开头是同一条路。
    /// </summary>
    private void LoopBack()
    {
        MfLog.Write("app: 播完循环 " + UrlStub(_playing));
        _ended = false;
        _resumeTarget = 0;
        _player.PlaybackSession.Position = TimeSpan.Zero;
        ResetEndedProgress();
        SeekDanmaku(0);
        _transport.Start();
        _player.Play();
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
        _curtainSourceReady = true;   // 装载失败：错误层要露出来，别让幕布一直盖着
        SetLoading(false);
        MfLog.Write("app: 播不出 " + UrlStub(_playing) + " —— " + detail);

        // 原画失败只影响本条：记下这条视频别再试原画，然后按回退档重装一次（不改盘上的 QualityKey）。
        // 原画是原始上传文件，失败原因多是节点/大文件，回退到普通转码档基本都能放出来。
        string itemId = ItemId ?? string.Empty;
        if (IsPlayingOriginal() && itemId.Length > 0 && _originalBlockedFor != itemId)
        {
            _originalBlockedFor = itemId;
            MfLog.Write("app: 原画播不出，本条回退 · " + UrlStub(_playing));
            Toast("原画播放失败，已切回普通画质");
            ApplyQuality();
            return;
        }

        StageError.Text = "MediaPlayer 播不出这条：" + detail;
        StageError.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 把当前这条推给 Windows 操作中心的媒体卡片。幕外候场那条不动——否则两条页面
    /// 乒乓时会来回抢卡片。谁在放谁调 <see cref="SystemMediaSession.SetActive"/> 拿发布权。
    /// </summary>
    private void PushSystemMedia()
    {
        if (_standby || _tornDown)
        {
            return;
        }

        try
        {
            SystemMediaSession.SetActive(_player, _ui);
            SystemMediaSession.Publish(_player, Desc, Author, Cover);
            SystemMediaSession.UpdateStatus(_player, _player.PlaybackSession.PlaybackState);
        }
        catch (Exception ex)
        {
            MfLog.Write("smtc: 舞台推送抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>250ms 一拍：读播放会话的秒数刷滑块和时间，顺带记下续播点、回收身后的块。</summary>
    private void RefreshTransport()
    {
        if (_tornDown || _ended)
        {
            return;
        }

        var trace = StageSwitchTrace.Current;
        using var measured = trace?.Measure("stage.transport-ui", StageFrame.TraceSinkId) ?? default;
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

        using (trace?.Measure("stage.danmaku-ui", StageFrame.TraceSinkId) ?? default)
        {
            PumpDanmaku(seconds);
        }
        SettleResume(seconds);

        // 播放中按 15s 节流补进度；切台/暂停另有强制上报。
        ReportPlayProgress(ItemId, force: false);

        // 跳点还没落地的那几拍先不记账：这会儿 seconds 是"从零起步"的那点秒数，记下去就把换档前的真进度盖掉了
        if (_playing.Length > 0 && seconds > 0 && _resumeTarget <= 0)
        {
            // 新地址入表在这里：超上限就从最早那条开始回收，不让这两张表无限攒
            RememberProgress(_playing, seconds, total);

            if (total > 0)
            {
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

        // 操作中心卡片的进度条跟着走。UpdateTimeline 内有"当前发布者"闸门，
        // 候场那条的刷表不会把正在播的那张卡拽回去。
        try
        {
            SystemMediaSession.UpdateTimeline(_player, session.Position, session.NaturalDuration);
        }
        catch (Exception ex)
        {
            MfLog.Write("smtc: 时间轴推送抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>
    /// 把当前播放位置发给官方的 <c>play/progress</c>。只对真实视频条生效（图文/文章跳过），
    /// 非强制路径按 <see cref="PlayProgressIntervalMs"/> 节流；切条/暂停/拆台走 force。
    /// </summary>
    private void ReportPlayProgress(string? itemId, bool force, bool atEnd = false)
    {
        if (_tornDown || _standby || _opening || string.IsNullOrEmpty(itemId) || !Douyin.Attached)
        {
            return;
        }

        if (_playing.Length == 0 || _playing.StartsWith(ImageScheme, StringComparison.Ordinal) || IsArticleSource(_playing))
        {
            return;
        }

        if (!Douyin.Feed.IsLoggedIn || Douyin.Feed.LoginVerified == false)
        {
            return;
        }

        var session = _player.PlaybackSession;
        double total = session.NaturalDuration.TotalSeconds;
        double seconds = session.Position.TotalSeconds;
        if (!(total > 0.5) && DurationMs > 0)
        {
            total = DurationMs / 1000.0;
        }

        if (atEnd && total > 0)
        {
            seconds = total;
        }

        if (!(total > 0.5) || double.IsNaN(seconds) || seconds <= 0)
        {
            return;
        }

        long durationMs = (long)Math.Round(total * 1000);
        long progressMs = (long)Math.Round(Math.Clamp(seconds, 0, total) * 1000);
        if (durationMs <= 0)
        {
            return;
        }

        long now = Environment.TickCount64;
        bool same = string.Equals(itemId, _lastPlayProgressItemId, StringComparison.Ordinal);
        if (!force && same && now - _lastPlayProgressSentMs < PlayProgressIntervalMs)
        {
            return;
        }

        if (!force && same && Math.Abs(progressMs - _lastPlayProgressValue) < 1000)
        {
            return;
        }

        _lastPlayProgressSentMs = now;
        _lastPlayProgressItemId = itemId;
        _lastPlayProgressValue = progressMs;
        string id = itemId;
        _ = Task.Run(async () =>
        {
            try
            {
                (bool ok, string note) = await Douyin.Feed.PlayProgressAsync(id, durationMs, progressMs, CancellationToken.None);
                if (!ok)
                {
                    MfLog.Write($"app: 进度没记上 {id} · {note}");
                }
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 进度上报抛了 " + ex.GetType().Name + " · " + ex.Message);
            }
        });
    }

    /// <summary>
    /// 把"这条地址看到第几秒"记进续播表（两张表自己设了上限，超了从最早那条回收）。
    /// 250ms 那一拍与换清晰度转场共用：换档前先按**新地址**记一笔，LoadAsync 才能把 seek 落点预取好。
    /// </summary>
    private void RememberProgress(string url, double seconds, double total)
    {
        if (!_progress.ContainsKey(url))
        {
            _seenOrder.Enqueue(url);
            while (_seenOrder.Count > SeenCap)
            {
                string oldest = _seenOrder.Dequeue();
                _progress.Remove(oldest);
                _duration.Remove(oldest);
            }
        }

        _progress[url] = seconds;
        if (total > 0)
        {
            _duration[url] = total;
        }
    }

    /// <summary>
    /// 这条播到底了：续播点归零。只改账不动画面——离场那页保持尾帧，新地址自己从零起播。
    /// 不归零的话续播表停在总时长上，下次再轮到这一条（往上滚回去、或者列表里重复出现）时
    /// LoadAsync 会按它跳到末尾，落到位又是一发 Ended：连播开着就成了自动跳过，像这条没播过。
    /// 这里不摘键而是置零：<see cref="RememberProgress"/> 按 ContainsKey 判"新地址"入队，
    /// 摘了下次再看会重复入队，白白吃掉 <see cref="SeenCap"/> 的名额。
    /// </summary>
    private void ResetResumePoint(string url)
    {
        if (url.Length > 0 && _progress.ContainsKey(url))
        {
            _progress[url] = 0;
        }
    }

    /// <summary>这条在本会话被赞过 / 收藏过（刻度条那两档色吃它）。两本账都在会话内、按视频 id。</summary>
    public static bool IsLikedInSession(string id) => _likedVideos.Contains(id);

    public static bool IsCollectedInSession(string id) => _collectedVideos.Contains(id);

    /// <summary>这条在不在本会话的稍后再看账里（按钮亮灭与外部读取共用）。</summary>
    public static bool IsWatchLaterInSession(string id) => _watchLaterVideos.Contains(id);

    /// <summary>「稍后再看」列表读回来时把 id 记进本会话账：从那一页点开的视频，按钮一上来就是亮的。</summary>
    public static void MarkWatchLaterInSession(IEnumerable<string> ids)
    {
        foreach (string id in ids)
        {
            if (id.Length > 0)
            {
                _watchLaterVideos.Add(id);
            }
        }
    }

    /// <summary>
    /// 使用账本：按墙钟累计实际播放时长。倍速按实际耗时算；暂停、缓冲、幕外候场都不记。
    /// 主播放器在放视频，或图文帖的 BGM 在放，都算“在看”（图文没有可读的视频进度，BGM 就是它的在场信号）。
    /// 小窗接管画面时主窗口这边跳开，避免同一条被两边各记一遍（小窗自己记，见 MiniPlayerWindow.Refresh）。
    /// </summary>
    private void AccumulateWatchTime()
    {
        bool active = !_tornDown
            && !_standby
            && _miniWindow is null
            && (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing
                || _bgm.PlaybackSession.PlaybackState == MediaPlaybackState.Playing);

        if (!active)
        {
            _watchLastMs = 0;   // 停过一段：下次起播重新取基准，别把暂停的空档记进去
            return;
        }

        long now = Environment.TickCount64;
        if (_watchLastMs == 0)
        {
            _watchLastMs = now;
            return;
        }

        long delta = now - _watchLastMs;
        _watchLastMs = now;
        if (delta <= 0)
        {
            return;
        }

        // UI 被长任务卡住时别把整段停顿都算成观看；正常一拍就是 1 秒上下
        if (delta > 5000)
        {
            delta = 5000;
        }

        UsageStore.AddWatch(TimeSpan.FromMilliseconds(delta));
    }

    // ===== 传输控制 =====

    private void UpdatePlayPauseGlyph()
    {
        // 播完后 native 的 State 会回到 None、旧会话有时还会迟到一发 Playing；
        // _ended 为 true 时一律按“可播放/可重播”显示，别让脸和实际状态打两套。
        PlayPauseIcon.Glyph = !_ended && _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing
            ? PauseGlyph
            : PlayGlyph;
        SyncCenterPlay();
    }

    /// <summary>
    /// 画面正中的播放键：只在"真视频停着"时亮——候场、图文/文章、装载中、出错、拆台都不算。
    /// 这是纯视图状态，XAML 经 BoolToVisibility 绑 <see cref="ShowCenterPlay"/>，不在这里戳按钮的脸。
    /// </summary>
    private void SyncCenterPlay()
    {
        bool video = !_tornDown
            && !_standby
            && !_opening
            && _player.Source is not null
            && _playing.Length > 0
            && !IsArticleSource(_playing)
            && !_playing.StartsWith(ImageScheme, StringComparison.Ordinal)
            && ImageGallery.Visibility == Visibility.Collapsed
            && ArticleView.Visibility == Visibility.Collapsed
            && StageError.Visibility == Visibility.Collapsed;
        ShowCenterPlay = video && (_ended || _player.PlaybackSession.PlaybackState == MediaPlaybackState.Paused);
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e) => TogglePlayPause();

    private void OnCenterPlayClick(object sender, RoutedEventArgs e) => TogglePlayPause();

    /// <summary>弹层挂在独立顶层、不跟着主窗根元素的运行期主题翻，开一次补一次（算法在 App.ApplyFlyoutTheme）。</summary>
    private void ThemeRefresh_Opened(object sender, object e) => App.ApplyFlyoutTheme(sender, e);

    // ===== 视频画面右键菜单 =====
    /// <summary>图文帖没有视频文件，保存与重载置灰；其余操作照常。</summary>
    private void OnVideoContextMenuOpening(object? sender, object e)
    {
        if (_tornDown)
        {
            VideoContextMenu.Hide();
            return;
        }

        bool video = ImageGallery.Visibility != Visibility.Visible
            && _playing.Length > 0
            && !_playing.StartsWith(ImageScheme, StringComparison.Ordinal);
        CtxSaveVideo.IsEnabled = video;
        CtxReload.IsEnabled = video;
    }

    /// <summary>
    /// 视频信息：标题 / 分割线 + 两枚规格标签 / 作者 / ID / 画面 / 时长 / 清晰度 / 音频 / 发布时间 / 计数 / 链接，
    /// 主按钮复制链接、次按钮复制 ID。与右侧「详情」页共用 TopicText 与 PlaySpec，不另立口径。
    /// </summary>
    private async void OnContextVideoInfoClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown)
        {
            return;
        }

        bool image = ImageGallery.Visibility == Visibility.Visible;
        double total = _player.PlaybackSession.NaturalDuration.TotalSeconds;
        string quality = Quality.CurrentLabel;
        if (quality.Length == 0 || quality == "清晰度")
        {
            quality = "默认";
        }

        string id = ItemId ?? string.Empty;
        string title = OrDash(Desc);
        bool hasTitle = !string.IsNullOrWhiteSpace(Desc);

        // 标题里的 #话题：主题强调色、可点（点了去顶栏搜索），与画面左下 / 右侧「详情」页同一份解析。
        // 有话题就关掉选中——可选中那一档会把指针先交给选择器，链接点不动。
        InfoTitleText.IsTextSelectionEnabled = !TopicText.HasTag(title);
        TopicText.Fill(InfoTitleText, title, plain: null, onTopic: OnInfoTopicClick);

        // 标题下方那条 WinUI 分割线随标题在；两枚主题色实底标签只认「当前正在播的那条流」，
        // 分辨率与它对应的码率都齐才一起摆（认不出/图文帖/没给码率就整排不摆，不拿卡片声明值凑）。
        (string resolution, string bitRate) = VideoDetailPanel.PlaySpec(Qualities, _playing, Source);
        IReadOnlyList<VideoQualityTag> qualityTags = VideoDetailPanel.QualityTagsOf(Qualities, _playing, Source);
        // 原画没有码率：分辨率那枚单摆（「原始上传文件」），码率那枚收掉
        bool original = VideoDetailPanel.CurrentKey(Qualities, _playing, Source) == VideoQuality.OriginalKey;
        bool specs = resolution.Length > 0 && (bitRate.Length > 0 || original);
        InfoResolutionTagText.Text = specs ? resolution : string.Empty;
        InfoBitRateTagText.Text = specs ? bitRate : string.Empty;
        InfoResolutionTag.Visibility = specs ? Visibility.Visible : Visibility.Collapsed;
        InfoBitRateTag.Visibility = bitRate.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        InfoSpecTags.Visibility = specs ? Visibility.Visible : Visibility.Collapsed;
        InfoQualityTags.SetTags(qualityTags);
        InfoTitleDivider.Visibility = hasTitle ? Visibility.Visible : Visibility.Collapsed;
        InfoSpecBlock.Visibility = hasTitle || specs || qualityTags.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        InfoAuthorText.Text = OrDash(Author);
        InfoIdText.Text = OrDash(id);
        // 视频条的分辨率已经由上面那枚标签按「当前播放流」展示，这行只留给图文帖的图片张数
        InfoFrameText.Text = image ? "图文帖 · " + ImageCount() + " 张" : string.Empty;
        Visibility frameVisibility = image ? Visibility.Visible : Visibility.Collapsed;
        InfoFrameLabel.Visibility = frameVisibility;
        InfoFrameText.Visibility = frameVisibility;
        InfoDurationText.Text = image || total <= 0 ? "—" : FormatTime(total);
        // 有档位表就让上面那排标签说事（当前档主题色实底）；没有档位数据时留这行文字兜底
        InfoQualityText.Text = image ? "—" : quality;
        Visibility qualityRowVisibility = qualityTags.Count > 0
            ? Visibility.Collapsed
            : Visibility.Visible;
        InfoQualityLabel.Visibility = qualityRowVisibility;
        InfoQualityText.Visibility = qualityRowVisibility;
        // 视频压缩方式来自容器解析（mp4 视频轨）：解析中 label 常驻、内容区转圈；
        // 解析完成但认不出时保留 label，用「—」占位；图文/文章帖整行不摆。
        bool codecVideo = !image && _playing.Length > 0 && !IsArticleSource(_playing);
        InfoCodecText.Text = !codecVideo
            ? string.Empty
            : _videoCodecBusy
                ? string.Empty
                : _videoCodecInfo.Length > 0 ? _videoCodecInfo : "—";
        Visibility codecRowVisibility = codecVideo ? Visibility.Visible : Visibility.Collapsed;
        Visibility codecRingVisibility = codecVideo && _videoCodecBusy
            ? Visibility.Visible
            : Visibility.Collapsed;
        InfoCodecLabel.Visibility = codecRowVisibility;
        InfoCodecRing.IsActive = codecRingVisibility == Visibility.Visible;
        InfoCodecRing.Visibility = codecRingVisibility;
        InfoCodecText.Visibility = codecVideo && !_videoCodecBusy
            ? Visibility.Visible
            : Visibility.Collapsed;
        // 音频参数来自容器解析（mp4 音轨 / 图文 BGM 的 mp3 帧头），没解析出来整行不摆
        InfoAudioText.Text = _audioInfo;
        Visibility audioVisibility = string.IsNullOrWhiteSpace(_audioInfo)
            ? Visibility.Collapsed
            : Visibility.Visible;
        InfoAudioLabel.Visibility = audioVisibility;
        InfoAudioText.Visibility = audioVisibility;
        InfoTimeText.Text = OrDash(TimeText);
        InfoStatsText.Text = "赞 " + CountText.Format(DiggRaw)
            + " · 评 " + CountText.Format(CommentRaw)
            + " · 藏 " + CountText.Format(CollectRaw)
            + " · 转 " + CountText.Format(ShareRaw);
        InfoLinkText.Text = id.Length > 0 ? "https://www.douyin.com/video/" + id : "—";

        // 原画体积：只认「正在播的那条就是原画」且探测有结果；两枚一起收放，不留「—」占位
        string originalSize = IsPlayingOriginal() ? _originalSizeText : string.Empty;
        Visibility originalVisibility = originalSize.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        InfoOriginalSizeText.Text = originalSize;
        InfoOriginalSizeLabel.Visibility = originalVisibility;
        InfoOriginalSizeText.Visibility = originalVisibility;

        if (VideoInfoDialog.XamlRoot is null)
        {
            VideoInfoDialog.XamlRoot = XamlRoot;
        }

        try
        {
            // 对话框不跟主窗运行期主题翻：显示前刷一次（Uno 的 ContentDialog 没有 Opening 事件，两档统一走这条）
            VideoInfoDialog.RequestedTheme = App.GetPopupTheme();
            ContentDialogResult result = await VideoInfoDialog.ShowAsync();
            if (_tornDown)
            {
                return;
            }

            if (result == ContentDialogResult.Primary)
            {
                CopyShareLink();
            }
            else if (result == ContentDialogResult.Secondary)
            {
                CopyVideoId();
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 视频信息弹窗打不开 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>
    /// 信息对话框里点了 #话题：先把这张卡收掉（与作者名那条同一个口径，别盖在新页上面），
    /// 再走外壳那条搜索老路——词填进顶栏、收建议面板、记历史、进搜索页。
    /// </summary>
    private void OnInfoTopicClick(string topic)
    {
        try
        {
            VideoInfoDialog.Hide();   // WinUI 的 ContentDialog 没有 IsOpen，没开着时 Hide 也无害
        }
        catch (InvalidOperationException)
        {
        }

        (App.Shell as MainWindow)?.SearchFromShell(topic);
    }

    private static string OrDash(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "—" : value;

    private void OnContextOpenBrowserClick(object sender, RoutedEventArgs e)
    {
        if (!TryShareLink(out string link))
        {
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 打不开浏览器 " + ex.GetType().Name + " · " + ex.Message);
            Toast("打不开浏览器：" + ex.Message);
        }
    }

    /// <summary>
    /// 保存视频：先弹「下载视频」对话框挑清晰度与保存位置，再按选中的那条流整段拉下来。
    /// 下载走 HttpRangeStream 同一套 UA/Referer，Range 不吃时的远端地址也能整段拉；
    /// 进度与取消挂在顶栏那颗下载图标上（<see cref="DownloadTracker"/>），界面这边只报两句话。
    /// </summary>
    private async void OnContextSaveVideoClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown)
        {
            return;
        }

        string url = _playing;
        if (url.Length == 0 || url.StartsWith(ImageScheme, StringComparison.Ordinal))
        {
            Toast("这条没有可保存的视频文件");
            return;
        }

        try
        {
            // 档位表与保存位置都归对话框那边的 VM 管：界面只摆控件，值一律 x:Bind 到 VM。
            // 正在播的那条不在档位表里（缓存地址、默认流对不上）时，ForVideo 会补一档「当前播放」。
            ViewModels.DownloadDialogViewModel vm = ViewModels.DownloadDialogViewModel.ForVideo(
                Qualities, url, Source, DurationMs, Desc, Author, ItemId, AppSettings().DownloadFolder,
                IsOriginalUrl(url) ? _originalBytes : 0);
            if (vm.Options.Count == 0)
            {
                Toast("这条没有可保存的视频文件");
                return;
            }

            var dialog = new DownloadDialog(vm)
            {
                // UserControl 里弹对话框必须显式给 XamlRoot；主题在 ShowAsync 之前刷一次
                // （Uno 的 ContentDialog 没有 Opening 事件，两档统一走这条）。
                XamlRoot = XamlRoot,
                RequestedTheme = App.GetPopupTheme(),
            };

            ContentDialogResult result = await dialog.ShowAsync();
            if (_tornDown || result != ContentDialogResult.Primary || vm.Selected is not { } choice)
            {
                return;
            }

            // 用户挑过的目录记住，下一发默认还落这里；切预设不该把它拽回系统「视频」。
            AppSettings().DownloadFolder = vm.FolderPath;

            string path = DiskSave.UniquePath(vm.FolderPath, vm.BaseName, ".mp4");
            // 进度与取消都交给顶栏那颗下载图标（点开是进度表）：一条 35 分钟的视频能下几十兆，只靠 2.5 秒就收的 Toast
            // 既看不见走到哪，也没有一处能把它停下（上一版只能关程序）。
            DownloadJob job = DownloadTracker.Begin(Path.GetFileName(path));
            var progress = new Progress<WinDouYin.Service.DownloadTick>(job.Report);

            ToastBusy("正在保存视频");
            try
            {
                await HttpRangeStream.DownloadToFileAsync(choice.Url, path, progress, job.Token);
                job.Finish(path);
                if (!_tornDown)
                {
                    Toast("视频已保存：" + path);
                }
            }
            catch (Exception ex)
            {
                job.Fail(ex.Message);
                throw;
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 保存视频失败 " + ex.GetType().Name + " · " + ex.Message);
            if (!_tornDown)
            {
                Toast("保存失败：" + ex.Message);
            }
        }
    }

    private void CopyVideoId()
    {
        string id = ItemId ?? string.Empty;
        if (id.Length == 0)
        {
            Toast("这条还没拿到 id");
            return;
        }

        Windows.ApplicationModel.DataTransfer.DataPackage pkg = new();
        pkg.SetText(id);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
        Toast("视频 ID 已复制：" + id);
    }

    private void OnContextSystemShareClick(object sender, RoutedEventArgs e) => _ = OpenSystemShareAsync();

    /// <summary>重新装载当前地址：先记住位置与播/停状态，再让 Load 走一遍完整开流（缓存命中会很快）。</summary>
    private void OnContextReloadClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown)
        {
            return;
        }

        string url = _playing;
        if (url.Length == 0 || url.StartsWith(ImageScheme, StringComparison.Ordinal))
        {
            Toast("这条没有可重载的视频");
            return;
        }

        // 重载的进行中由舞台中央那枚 StageLoading 圈表示（Load() 会亮），这里不再弹一句话，
        // 免得画面上同时出现两枚转圈。
        ReloadCurrent();
    }

    /// <summary>记住位置与播/停状态后重开一遍当前地址（右键重载、硬解热切换都走它）。</summary>
    private void ReloadCurrent(double? positionOverride = null, double? totalOverride = null, bool? pausedOverride = null)
    {
        string url = _playing;
        var session = _player.PlaybackSession;
        double position = positionOverride ?? session.Position.TotalSeconds;
        double total = totalOverride ?? session.NaturalDuration.TotalSeconds;
        if (_ended || session.PlaybackState == MediaPlaybackState.None)
        {
            // 播完后 native 的 Position 是墙钟值，可能已经超过总时长；
            // 继续按它记续播会让重载/切档直接 seek 回末尾，又立刻 Ended。
            position = 0;
        }

        if (position > 0 && total > 0.5 && position < total - 0.5)
        {
            RememberProgress(url, position, total);
        }

        _pauseNextLoad = pausedOverride ?? (session.PlaybackState == MediaPlaybackState.Paused);
        _forceReloadNext = true;   // 重开就是重开：同 URL 暖槽复用不能把它吞掉
        _playing = string.Empty;
        Load(url);
    }

    private void OnContextCopyLinkClick(object sender, RoutedEventArgs e) => CopyShareLink();

    private void TogglePlayPause()
    {
        if (_tornDown || _player.Source is null)
        {
            return;
        }

        var session = _player.PlaybackSession;
        if (session.PlaybackState == MediaPlaybackState.Playing && !_ended)
        {
            // 用户主动暂停：趁位置还在，先把进度发出去。
            ReportPlayProgress(ItemId, force: true);
            _player.Pause();
        }
        else
        {
            // 用户点播放：这一发“保持暂停”的收尾账就此作废，别在 Playing 那一拍又按回去。
            _stayPaused = false;

            // 播完后的恢复入口：清闸、回零、重新起表。否则 _ended 会一直挡着
            // RefreshTransport，画面就算被 native presenter 重新渲染，进度条也不动。
            if (_ended || session.PlaybackState == MediaPlaybackState.None)
            {
                _ended = false;
                session.Position = TimeSpan.Zero;
                ResetEndedProgress();
                _transport.Start();
            }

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

    /// <summary>
    /// 加载圈的唯一开关。只在状态跳变时记日志（同一个状态会被 250ms 那拍反复报到这儿）。
    /// <paramref name="from"/> 由编译器填调用方方法名：下一行日志就能看出是谁点的灯。
    /// </summary>
    private void SetLoading(bool on, [System.Runtime.CompilerServices.CallerMemberName] string from = "")
    {
        if (_loading == on)
        {
            // 重复收灯也得补一次揭幕请求：上一轮盖的幕可能正等着这一拍（连着换台时
            // 加载圈本来就是亮的，SetLoading(true) 会早退，但幕布是 Load 单独盖的）。
            if (!on)
            {
                RequestReveal();
            }

            return;
        }

        _loading = on;
        SyncCenterPlay();

        if (on)
        {
            _loadSinceMs = Environment.TickCount64;
            _loadTicks = 0;
            _loadLastPos = -1;
            _loadGaveUp = false;
            _loadWatch?.Start();
            StartLoadingRingDelay();
            MfLog.Write($"load: 亮 · {from} · {_player.Backend} · {_player.PlaybackSession.PlaybackState} · {NetTrace.Snapshot()}");
            return;
        }

        _loadWatch?.Stop();
        HideLoadingRing();

        // 这一轮已经开始走（或已判失败）：自救名额给回下一轮。
        // 名额只在"收灯"时发还——重开过一次仍旧卡住的那一轮，名额已经用掉，不会变成无限重开。
        _loadRetries = 0;

        long cost = Environment.TickCount64 - _loadSinceMs;
        if (cost >= 300)
        {
            MfLog.Write($"load: 收 · {from} · 亮了 {cost}ms · {NetTrace.Snapshot()}");
        }

        // 收灯＝首帧已就位（或出错/换图文）：不是当场揭幕，而是登记一次请求，
        // 由 UI 帧驱动的表等合成器把新帧提交上来再揭（见 RequestReveal）。
        RequestReveal();

        // mpv 幕布还盖着（等“真正开始走”）：看门狗继续跑，
        // 否则「首帧到了但缓存停摆」会变成一枚永远盖着的幕布（计划 §3.2 第 5 条）。
        if (WatchRevealPending)
        {
            _loadWatch?.Start();
        }
    }

    /// <summary>
    /// 亮圈前的静默期：短装载不闪圈。装载期间只起一次，重复的 SetLoading(true) 不把计时往后推。
    /// </summary>
    private void StartLoadingRingDelay()
    {
        if (_loadingRingShown || _tornDown)
        {
            return;
        }

        if (_loadingRingDelay is null)
        {
            _loadingRingDelay = _ui.CreateTimer();
            _loadingRingDelay.Interval = TimeSpan.FromMilliseconds(LoadingRingDelayMs);
            _loadingRingDelay.IsRepeating = false;
            _loadingRingDelay.Tick += (_, _) =>
            {
                _loadingRingDelay?.Stop();
                if (!_loading || _tornDown || _loadingRingShown)
                {
                    return;
                }

                _loadingRingShown = true;
                StageLoading.Visibility = Visibility.Visible;
                StageLoading.IsActive = true;
                MfLog.Write($"load: 圈亮 · 已等 {Environment.TickCount64 - _loadSinceMs}ms");
            };
        }

        if (!_loadingRingDelay.IsRunning)
        {
            _loadingRingDelay.Start();
        }
    }

    /// <summary>收灯立即生效：圈一旦看见过，收的时候不再等。</summary>
    private void HideLoadingRing()
    {
        _loadingRingDelay?.Stop();
        if (!_loadingRingShown)
        {
            return;
        }

        _loadingRingShown = false;
        StageLoading.IsActive = false;
        StageLoading.Visibility = Visibility.Collapsed;
    }

    /// <summary>装载封面：封面已挂上、且当前这条是可播视频时才用它挡黑幕。</summary>
    private bool _posterAllowed = true;

    private BitmapImage? _posterImage;

    /// <summary>上一次盖幕时铺的是封面还是黑幕，只用于日志去重。</summary>
    private bool _posterVeilShown;

    private bool _posterVeilKnown;

    /// <summary>幕布是否盖着。</summary>
    private bool _curtainOn;

    /// <summary>
    /// 本轮幕布对应的新源是否已经换到播放器上（LoadAsync 里 _player.Open 之后才置真）。
    /// 快速划时旧播放器会在新装载途中抛 Playing（日志 `状态 Playing · 0.8s · 装载中`），
    /// 被当成「新装载落地」收了灯——那时 MPE 还显示着上一条的冻结帧，揭开就闪一下旧画面。
    /// 源没落地前所有收灯都不算揭幕依据。
    /// </summary>
    private bool _curtainSourceReady;

    /// <summary>已收到收灯信号，等 UI 拍数攒够就揭。</summary>
    private bool _revealArmed;

    /// <summary>盖幕后经过的 UI 拍数（32ms 一拍）；台下页不计数。</summary>
    private int _revealTicks;

    /// <summary>收到收灯信号那一拍的拍数：从收灯起再等 4 拍，而不是从盖幕起算。</summary>
    private int _armedAtTick;

    /// <summary>盖幕时刻，只用于日志读数。</summary>
    private long _curtainSinceMs;

    /// <summary>本轮首帧落地时刻（native 的 OnMediaOpened / MF 的 MediaOpened），只给换台 trace 算首帧→揭幕。</summary>
    private long _firstFrameTickMs;

    private DispatcherQueueTimer? _revealTimer;

    /// <summary>收灯后再等 4 个 UI 拍（约 128ms）：Playing 到合成器提交首帧还差不止一拍。</summary>
    private const int RevealTicks = 4;

    /// <summary>约 3 秒：装载彻底没消息也不能让幕布永久盖着。</summary>
    private const int MaxCurtainTicks = 94;

    /// <summary>封面变化时刷新装载封面层（Bind 时封面可能晚于 Source 到达）。</summary>
    private static void OnCoverChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MfStageControl stage)
        {
            stage.SyncLoadingPoster();
        }
    }

    /// <summary>
    /// 把当前条目的封面挂到「装载封面」层。封面变化时先建好 BitmapImage（即使暂时藏着，
    /// 换台盖幕那一刻就已经在解码/命中缓存），是否真的显示由 <see cref="SyncCurtainVeil"/> 决定。
    /// </summary>
    private void SyncLoadingPoster()
    {
        if (LoadingPoster is null)
        {
            return;   // Cover 可能在 InitializeComponent 之前就被赋值
        }

        string cover = Cover ?? string.Empty;
        if (cover.Length == 0)
        {
            _posterImage = null;
            LoadingPoster.Source = null;
        }
        else if (!string.Equals(_posterImage?.UriSource?.OriginalString, cover, StringComparison.Ordinal))
        {
            _posterImage = new BitmapImage
            {
                DecodePixelWidth = 720,   // 只是过渡封面，不必按原图分辨率解
                UriSource = new Uri(cover),
            };
            LoadingPoster.Source = _posterImage;
        }

        SyncCurtainVeil();
    }

    /// <summary>
    /// 盖幕时二选一：有封面就显示封面（不透明底压住旧帧），没封面才退回黑幕。
    /// 封面按 UniformToFill 铺满视频区，避免四周漏出上一帧。
    /// </summary>
    private void SyncCurtainVeil()
    {
        bool poster = _curtainOn && _posterAllowed && !Service.MemoryHost.SinglePipeline
            && LoadingPoster.Source is not null;
        LoadingPosterHost.Visibility = poster ? Visibility.Visible : Visibility.Collapsed;
        VideoCurtain.Visibility = _curtainOn && !poster ? Visibility.Visible : Visibility.Collapsed;

        if (!_posterVeilKnown || poster != _posterVeilShown)
        {
            _posterVeilKnown = true;
            _posterVeilShown = poster;
            if (_curtainOn)
            {
                MfLog.Write(poster ? "幕布: 盖 · 封面" : "幕布: 盖 · 黑幕");
            }
        }
    }

    /// <summary>
    /// 换台期间把播放器画面整层藏掉。MediaPlayerElement 换源会冻结上一帧，
    /// 新源首帧提交前那一两帧就把上一条的画面串到新页上（2026-11-08 用户报的残影）。
    ///
    /// 盖幕时机是 <c>Load</c> 里「条目一变」那一拍，不是 LoadAsync——候场不预载、拖拽预览、
    /// 图文/文章、回退落地这些分支根本不进 LoadAsync，却正是台下页滑入视口的时刻。
    /// 除了不透明幕布，还会把 Video 的 Opacity 置 0 做双保险：不依赖 XAML 覆盖层
    /// 能否压住 DComp 呈现的视频表面；有封面时幕布位置改铺封面（见 SyncCurtainVeil）。
    ///
    /// 播放中途 Buffering 不走幕布（那时只有 SetLoading(true)，保留当前帧比黑屏好）。
    /// </summary>
    private void ShowCurtain(bool on)
    {
        if (!on)
        {
            RequestReveal();
            return;
        }

        if (_curtainOn)
        {
            // 新一轮换条：上一轮的「源就绪」与收灯信号一律作废。
            // 台下页连着被 Bind 多条时尤其要清——残留的 true 会让旧源的状态事件提前揭幕。
            _revealArmed = false;
            _curtainSourceReady = false;
            _firstFrameTickMs = 0;

            if (!_standby)
            {
                // 台下盖的幕当时没启表（防兜底在台下把幕揭开）。这一拍已经上台，
                // 补上表并重置拍数：装不出来还有超时兜底。
                _revealTicks = 0;
                _curtainSinceMs = Environment.TickCount64;
                StartRevealTimer();
            }

            SyncLoadingPoster();   // 连条时封面换成新的那条
            return;   // 已经盖着：别重铺画面，也别把 Opacity 再刷一遍
        }

        _curtainOn = true;
        _curtainSinceMs = Environment.TickCount64;
        _revealTicks = 0;
        _revealArmed = false;
        _curtainSourceReady = false;
        _firstFrameTickMs = 0;
        Video.Opacity = 0;
        SyncLoadingPoster();

        // 台下页不启表：它一直盖着正好，等上台那一拍 RequestReveal 再起。
        // 否则兜底会在台下等满 3 秒把幕布揭开，旧帧又露出来。
        if (!_standby)
        {
            StartRevealTimer();
        }

        MfLog.Write("幕布: 盖 · " + (_standby ? "台下" : "台上"));
    }

    /// <summary>
    /// 登记揭幕请求。候场页不揭（台下保持盖着），上台时 Standby setter 会再来一次。
    /// 真机日志里 Playing 紧跟 Opening 只差几十毫秒、位置还是 0.0s——当拍揭开必然露旧帧。
    ///
    /// mpv 走 <see cref="ExternalRevealReady"/> 的统一判据（计划 §3.2）：首帧落地、暖槽升台、
    /// Playing/Paused 状态事件都只算“候选”，谁都不能绕过它直接揭幕。
    /// </summary>
    private void RequestReveal()
    {
        if (!_curtainOn || _standby || !_curtainSourceReady)
        {
            return;
        }

        if (IsExternalVideoSource)
        {
            if (!ExternalRevealReady())
            {
                // 帧到了/状态变了都可能只是“还没开始走”：表继续走，条件一满足就揭。
                StartRevealTimer();
                return;
            }

            RevealNow("起播");
            return;
        }

        if (!_revealArmed)
        {
            _armedAtTick = _revealTicks;   // 从收灯这一拍重新数；重复收灯不把揭幕往后推
        }

        _revealArmed = true;
        StartRevealTimer();
    }

    /// <summary>
    /// 当前这一条是不是 mpv 直出的视频。图文/文章的画面由各自的层负责，
    /// 没有 mpv 帧可等：它们的揭幕必须继续走原来的收灯拍数，不能被 mpv 判据卡住。
    /// </summary>
    private bool IsExternalVideoSource =>
        _player.Software
        && _playing.Length > 0
        && !_playing.StartsWith(ImageScheme, StringComparison.Ordinal)
        && !IsArticleSource(_playing);

    /// <summary>
    /// mpv 的揭幕判据（后端统一判定）：当前代、当前画口有效帧、非 seek/缓冲，
    /// 自动起播还要求起播后确有新内容帧且位置真的前进。UI 不自己查原生属性。
    /// </summary>
    private bool ExternalRevealReady() =>
        _player.Software && _player.IsRevealReady;

    private void StartRevealTimer()
    {
        if (_revealTimer is null)
        {
            _revealTimer = _ui.CreateTimer();
            _revealTimer.Interval = TimeSpan.FromMilliseconds(32);
            _revealTimer.IsRepeating = true;
            _revealTimer.Tick += (_, _) => OnRevealTick();
        }

        if (!_revealTimer.IsRunning)
        {
            _revealTimer.Start();
        }
    }

    private void OnRevealTick()
    {
        if (!_curtainOn)
        {
            _revealTimer?.Stop();
            return;
        }

        if (_standby)
        {
            return;   // 台下不计数：上台后重新攒够拍数才揭
        }

        _revealTicks++;

        if (IsExternalVideoSource)
        {
            // 计划 §3.2：mpv 只认这一条判据，条件满足当拍就揭（不再固定等 4 拍）。
            // 超时兜底也不再放旧帧/冻结帧：失败由错误层与看门狗收场。
            if (_curtainSourceReady && ExternalRevealReady())
            {
                RevealNow("起播");
            }

            return;
        }

        if (_revealArmed && _revealTicks - _armedAtTick >= RevealTicks)
        {
            RevealNow("首帧");
            return;
        }

        // 兜底只管「收灯没来、加载圈也灭了」的状态不一致；正常装载中（_loading 为 true）
        // 哪怕慢过 3 秒也不该提前揭幕——那会正好把冻结的旧帧放出来。
        if (_revealTicks >= MaxCurtainTicks && !_loading && _curtainSourceReady)
        {
            RevealNow("超时兜底");
            return;
        }

        // 源一直没落地（装载作废、异常路径）：翻倍时间硬兜底，宁可露黑也不能永久盖着。
        if (_revealTicks >= MaxCurtainTicks * 2 && !_loading)
        {
            RevealNow("硬兜底");
        }
    }

    private void RevealNow(string why)
    {
        if (!_curtainOn)
        {
            return;
        }

        _curtainOn = false;
        _revealArmed = false;
        _revealTimer?.Stop();

        // 幕布收了，看门狗不再需要替“还没开始走”盯梢。
        if (!_loading)
        {
            _loadWatch?.Stop();
        }
        LoadingPosterHost.Visibility = Visibility.Collapsed;
        VideoCurtain.Visibility = Visibility.Collapsed;
        Video.Opacity = 1;

        long held = Environment.TickCount64 - _curtainSinceMs;
        if (!_standby && !_tornDown)
        {
            long firstToReveal = _firstFrameTickMs > 0 ? Environment.TickCount64 - _firstFrameTickMs : -1;
            StageSwitchTrace.Mark("stage.reveal", StageFrame.TraceSinkId,
                data: $"reason={why} held_ms={held} first_to_reveal_ms={firstToReveal}");
        }
        MfLog.Write($"幕布: 揭 · {why} · 盖了 {held}ms · {_revealTicks} 拍 · 源就绪 {(_curtainSourceReady ? "是" : "否")}"
            + (_player.CacheNote()));
        Revealed?.Invoke(why, held);
    }

    /// <summary>
    /// mpv 幕布还盖着、正等「真正开始走」：加载圈可以灭，看门狗不能停——
    /// 否则「首帧已提交但缓存停摆」会变成一枚永远盖着的幕布（计划 §3.2 第 5 条）。
    /// </summary>
    private bool WatchRevealPending =>
        _curtainOn && !_standby && !_tornDown && IsExternalVideoSource;

    /// <summary>
    /// 看门狗一拍：把"播放器状态 + 取流账 + 流位置"写进日志；彻底没动静就自动重开一次。
    ///
    /// 判据刻意用两条一起：位置不往前走，**并且**取流层这段时间既没在飞、也没完成过块。
    /// 只看位置的话，一条正在被下载的视频会被误判（首块就要等好几秒）；
    /// 只看网络的话，libVLC 那条链根本不走我们的取流层，永远"安静"。
    /// </summary>
    private void OnLoadWatchTick()
    {
        if (_tornDown || !IsLoaded || _standby || (!_loading && !WatchRevealPending))
        {
            _loadWatch?.Stop();
            return;
        }

        // 这是个诊断用的表：它自己出任何岔子都不许把播放页带走（定时器回调里的异常会直接掀掉调度队列）
        try
        {
            LoadWatchCore();
        }
        catch (Exception ex)
        {
            MfLog.Write("load: 看门狗自己抛了 " + ex.GetType().Name + " · " + ex.Message);
            _loadWatch?.Stop();
        }
    }

    private void LoadWatchCore()
    {
        _loadTicks++;
        long elapsed = Environment.TickCount64 - _loadSinceMs;
        MediaPlaybackState state = _player.PlaybackSession.PlaybackState;
        double pos = _player.PlaybackSession.Position.TotalSeconds;
        bool moved = _loadLastPos >= 0 && Math.Abs(pos - _loadLastPos) > 0.05;
        _loadLastPos = pos;

        // mpv 自己取流，NetTrace 永远“安静”；判活要看本代前向缓存是否还在长
        // （计划 §3.2：不用 MF 的网络计数充当 mpv 的证据）。
        double cache = _player.CacheSeconds;
        bool cacheGrowing = cache > _loadLastCache + 0.25;
        _loadLastCache = cache;
        bool fetchStalled = _player.Software
            ? !cacheGrowing
            : NetTrace.Quiet(NetQuietMs);

        // 前 40 秒每 5 秒一行，之后每 15 秒一行：够看清走势，又不至于把日志刷满
        int every = elapsed < 40_000 ? 5 : 15;
        if (_loadTicks % every == 0)
        {
            string stream = _stream is null ? "无分段流（后端自取）" : _stream.Describe();
            MfLog.Write($"load: 已 {elapsed / 1000}s · 状态 {state} · 位置 {pos:F1}s{(moved ? " 在走" : " 不动")} · {NetTrace.Snapshot()} · {stream}"
                + (_player.CacheNote()));
        }

        // 用户/舞台自己按了暂停：位置当然不动、网络也安静，但这不是“装载停摆”。
        // 以前看门狗会每 30s 把同一条视频自动重开一次，退到别的页面后仍在后台
        // 重开、重建 native 管线，内存一直不落（2026-12-19 实测日志）。
        if (state == MediaPlaybackState.Paused)
        {
            if (_loadTicks % 15 == 0)
            {
                MfLog.Write("load: 暂停中，跳过停摆判定");
            }
            return;
        }

        if (elapsed < LoadStallMs || moved || !fetchStalled)
        {
            return;
        }

        if (_loadRetries >= 1)
        {
            // 重开过一次还是这样：不再自作主张。把加载圈收掉、把话说明白——
            // 一枚永远转的圈是最糟的形态，它既不告诉用户出了什么事，也不给出路。
            if (!_loadGaveUp)
            {
                _loadGaveUp = true;
                MfLog.Write($"load: 放弃等待 · 卡住 {(elapsed / 1000)}s · 自动重开过一次仍未起来 · 状态 {state} · {NetTrace.Snapshot()}");
                _opening = false;
                SetLoading(false);
                StageError.Text = "这条视频一直没取到数据（连接停摆），右键「重新加载」可以再试一次";
                StageError.Visibility = Visibility.Visible;
            }

            return;
        }

        _loadRetries++;
        MfLog.Write($"load: 卡住 {(elapsed / 1000)}s 且取流已停摆 {NetQuietMs / 1000}s · 自动重开一次 · 状态 {state} · {NetTrace.Snapshot()}");
        _loadAutoRetry = true;
        try
        {
            ReloadCurrent();
        }
        finally
        {
            _loadAutoRetry = false;
        }
    }

    /// <summary>
    /// 看门狗的账跟着"这一发装载"重来。用户连着换台时加载圈一直亮着，
    /// 时钟要是接着上一发算，新视频还没到该等的时间就会被判成卡住。
    /// 自救名额只有用户发起的装载才补满——自动重开那一发要是也补满，就成了无限重开。
    /// </summary>
    private void RestartLoadWatch()
    {
        _loadSinceMs = Environment.TickCount64;
        _loadTicks = 0;
        _loadLastPos = -1;
        _loadLastCache = -1;
        _loadGaveUp = false;
        if (!_loadAutoRetry)
        {
            _loadRetries = 0;
        }

        _loadWatch?.Start();
    }

    /// <summary>
    /// 把弹幕 Canvas 裁到自身边界：弹幕从右边界外进场，未进场的那一截不该探进右侧透明 Pane。
    /// WinUI 3 的 <c>UIElement.Clip</c> 只认 <see cref="RectangleGeometry"/>；尺寸变了就地改同一枚，
    /// 不每帧新建（与 <see cref="UpdateVideoHostClip"/> 同一套写法）。
    /// </summary>
    private void UpdateDanmakuClip()
    {
        double w = DanmakuLayer.ActualWidth;
        double h = DanmakuLayer.ActualHeight;
        if (w <= 0 || h <= 0)
        {
            DanmakuLayer.Clip = null;
            return;
        }

        if (DanmakuLayer.Clip is RectangleGeometry clip)
        {
            clip.Rect = new Rect(0, 0, w, h);
        }
        else
        {
            DanmakuLayer.Clip = new RectangleGeometry { Rect = new Rect(0, 0, w, h) };
        }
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
    /// 可用区尺寸变了：先裁 VideoHost 防溢，再决定视频元素动不动。
    /// ResizeWorkEnabled=false 是"缩放卡顿到底是不是我们自己的代码"那一轮留下的诊断档：整段只把新尺寸应用一次。
    /// </summary>
    private void OnHostResized()
    {
        if (!MainWindow.ResizeWorkEnabled)
        {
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
    }

    /// <summary>
    /// 把视频元素缩到画面实际比例并居中，四周让给页面底（模糊封面铺底 2026-10-30 删除）。
    /// </summary>
    private void LayoutVideo()
    {
        LayoutLiveVideo();   // 实况元素同理：铺满整层时播放器自己补的黑边会把页面底盖掉

        // mpv 出画口有自己一套 SyncFit：评论面板开合/窗口拖宽后让它在合拍点按新宿主重摆一次。
        StageFrame.Reflow();

        double vw = VideoWidth;
        double vh = VideoHeight;
        double availW = VideoHost.ActualWidth;
        double availH = VideoHost.ActualHeight;

        if (vw > 0 && vh > 0 && availW > 0 && availH > 0)
        {
            double scale = Math.Min(availW / vw, availH / vh);
            double w = Math.Round(vw * scale);
            double h = Math.Round(vh * scale);
            if (Math.Abs(Video.Width - w) >= 0.5 || Math.Abs(Video.Height - h) >= 0.5)
            {
                Video.HorizontalAlignment = HorizontalAlignment.Center;
                Video.VerticalAlignment = VerticalAlignment.Center;
                Video.Width = w;
                Video.Height = h;
            }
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

    /// <summary>
    /// 把实况元素缩到片子的实际比例并居中（与主视频同一条规矩）：铺满整层的话，
    /// 画面之外那一圈是播放器自己补的死黑，会把透明的图文层整片盖掉。
    /// 自然尺寸要 MediaOpened 之后才有；没拿到之前先铺满，到了再收。
    /// </summary>
    private void LayoutLiveVideo()
    {
        double vw = _liveCore?.PlaybackSession.NaturalVideoWidth ?? 0;
        double vh = _liveCore?.PlaybackSession.NaturalVideoHeight ?? 0;
        double availW = ImageGallery.ActualWidth;
        double availH = ImageGallery.ActualHeight;

        if (vw > 0 && vh > 0 && availW > 0 && availH > 0)
        {
            double scale = Math.Min(availW / vw, availH / vh);
            double w = Math.Round(vw * scale);
            double h = Math.Round(vh * scale);
            if (Math.Abs(LiveVideo.Width - w) < 0.5 && Math.Abs(LiveVideo.Height - h) < 0.5)
            {
                return;
            }

            MirrorLiveBox(HorizontalAlignment.Center, VerticalAlignment.Center, w, h);
        }
        else if (!double.IsNaN(LiveVideo.Width))
        {
            // 换了片/自然尺寸还没出来：先退回铺满，等 OnLiveOpened 再收
            MirrorLiveBox(HorizontalAlignment.Stretch, VerticalAlignment.Stretch, double.NaN, double.NaN);
        }
    }

    /// <summary>实况两块出画层同尺寸同对齐：MediaPlayerElement 与 ANGLE 出口各一份。</summary>
    private void MirrorLiveBox(HorizontalAlignment horizontal, VerticalAlignment vertical, double width, double height)
    {
        LiveVideo.HorizontalAlignment = horizontal;
        LiveVideo.VerticalAlignment = vertical;
        LiveVideo.Width = width;
        LiveVideo.Height = height;
        LiveStageFrame.HorizontalAlignment = horizontal;
        LiveStageFrame.VerticalAlignment = vertical;
        LiveStageFrame.Width = width;
        LiveStageFrame.Height = height;
    }

    // ===== 进度条拖拽 =====

    private void OnProgressPressed(object sender, PointerRoutedEventArgs e) => _scrubbing = true;

    private void OnProgressReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_scrubbing)
        {
            SeekToSlider();
        }

        // 按住的指针可能被拖到条外：松手时按真实坐标判要不要留卡片，不认 capture 期间的旧标记
        Point p = e.GetCurrentPoint(ProgressSlider).Position;
        bool inside = ProgressSlider is not null
            && p.X >= 0 && p.X <= ProgressSlider.ActualWidth
            && p.Y >= -2 && p.Y <= ProgressSlider.ActualHeight + 2;
        _progressHover = inside;
        _progressHoverX = p.X;

        if (inside && _previewSpriteReady)
        {
            CancelSeekPreviewHide();
            ShowSeekPreview(ProgressSlider!.Value, p.X);
        }
        else
        {
            ScheduleHideSeekPreview();
        }
    }

    private void OnProgressCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_scrubbing)
        {
            SeekToSlider();
        }

        // capture 丢了（点空白、Thumb 交接）不代表指针离开条：还在条上就留着，离开才延时收
        if (!_progressHover)
        {
            ScheduleHideSeekPreview();
        }
    }

    // ===== 进度条帧预览（官方 video.big_thumbs 雪碧图）=====

    private static void OnPreviewSpriteChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => (d as MfStageControl)?.PrefetchSeekPreview();

    private void OnProgressPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _progressHover = true;
        CancelSeekPreviewHide();
        ProbeLog("pointer entered");
    }

    private void OnProgressPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        _progressHover = true;
        CancelSeekPreviewHide();
        Point p = e.GetCurrentPoint(ProgressSlider).Position;
        _progressHoverX = p.X;

        if (!_previewSpriteReady || _previewSpriteInfo is null)
        {
            return;
        }

        // 拖动中 Value 就是落点（Thumb 有偏移，别再拿 x 反算）；悬停才按轨道宽度折算时间。
        ShowSeekPreview(_scrubbing ? ProgressSlider.Value : TimeAtProgressX(p.X), p.X);
    }

    private void OnProgressPointerExited(object sender, PointerRoutedEventArgs e)
    {
        ProbeLog("pointer exited");
        _progressHover = false;
        if (!_scrubbing)
        {
            ScheduleHideSeekPreview();
        }
    }

    /// <summary>悬停位置 → 秒数；两侧各留半个 Thumb（默认 20）的余量，免得边缘差一格。</summary>
    private double TimeAtProgressX(double x)
    {
        if (ProgressSlider is null)
        {
            return 0;
        }

        const double pad = 10;
        double width = ProgressSlider.ActualWidth - pad * 2;
        double max = ProgressSlider.Maximum > 1
            ? ProgressSlider.Maximum
            : (_previewSpriteInfo?.DurationMs ?? 0) / 1000.0;
        if (width <= 1 || max <= 0)
        {
            return 0;
        }

        double fraction = Math.Clamp((x - pad) / width, 0, 1);
        return ProgressSlider.Minimum + fraction * (max - ProgressSlider.Minimum);
    }

    private void ShowSeekPreview(double seconds, double pointerX)
    {
        if (_tornDown || SeekPreviewCard is null || ProgressSlider is null || !_previewSpriteReady
            || _previewSpriteInfo is null || _previewSheets is null
            || ProgressSlider.Visibility != Visibility.Visible)
        {
            return;
        }

        SeekPreview info = _previewSpriteInfo;
        int index = (int)Math.Floor(seconds / Math.Max(0.001, info.IntervalMs / 1000.0));
        index = Math.Clamp(index, 0, Math.Max(0, info.Frames - 1));
        int perSheet = Math.Max(1, info.Cols * info.Rows);
        int sheet = index / perSheet;
        int cell = index % perSheet;
        int col = cell % Math.Max(1, info.Cols);
        int row = cell / Math.Max(1, info.Cols);

        _previewRequestedSheet = sheet;
        _previewPaintCol = col;
        _previewPaintRow = row;
        EnsurePreviewSheetBitmap(sheet);

        if (_previewDrawnSheet != sheet || _previewDrawnCol != col || _previewDrawnRow != row)
        {
            _previewDrawnSheet = sheet;
            _previewDrawnCol = col;
            _previewDrawnRow = row;
            SeekPreviewCanvas?.Invalidate();
        }

        int wholeSecond = (int)Math.Floor(seconds);
        if (wholeSecond != _lastPreviewSecond)
        {
            _lastPreviewSecond = wholeSecond;
            SeekPreviewTime.Text = FormatTime(wholeSecond);
        }

        // 卡片底边压在进度条上方，水平跟指针、夹在舞台内（宽高按这一格的原始比例）
        Point origin = ProgressSlider.TransformToVisual(Root).TransformPoint(new Point(0, 0));
        double cardW = _previewCardW;
        double cardH = _previewCardH;
        double x = Math.Clamp(origin.X + pointerX - cardW / 2, 8, Math.Max(8, Root.ActualWidth - cardW - 8));
        double y = Math.Max(8, origin.Y - cardH - 6);
        SeekPreviewMove.X = x;
        SeekPreviewMove.Y = y;

        CancelSeekPreviewHide();
        SeekPreviewCard.Visibility = Visibility.Visible;
        if (SeekPreviewCard.ActualWidth <= 0)
        {
            SeekPreviewCard.UpdateLayout();   // 第一次显形时先把卡片实际宽高量出来，别让首帧空着
        }

        ProbeVisual("show");
    }

    /// <summary>当前要的第 N 张雪碧图已经解过就切过去；没解过就丢给线程池（一张只解一次）。</summary>
    private void EnsurePreviewSheetBitmap(int sheet)
    {
        if (_previewSheetBitmaps.TryGetValue(sheet, out SKBitmap? cached))
        {
            if (!ReferenceEquals(_previewPaintSheet, cached))
            {
                _previewPaintSheet = cached;
                _previewPaintSheetIndex = sheet;
            }

            return;
        }

        if (!_previewSheetLoading.Add(sheet))
        {
            return;   // 这一张已经在解
        }

        _ = Task.Run(() => DecodeSheetBitmapAsync(sheet));
    }

    private async Task DecodeSheetBitmapAsync(int sheet)
    {
        SKBitmap? bitmap = null;
        try
        {
            if (_previewSheets is not null && sheet >= 0 && sheet < _previewSheets.Length
                && _previewSheets[sheet] is { } bytes)
            {
                bitmap = SKBitmap.Decode(bytes);
            }
        }
        catch
        {
            bitmap = null;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            _previewSheetLoading.Remove(sheet);
            if (bitmap is null || _tornDown || _previewSheets is null
                || sheet < 0 || sheet >= _previewSheets.Length || _previewSheets[sheet] is null)
            {
                bitmap?.Dispose();
                return;
            }

            _previewSheetBitmaps[sheet] = bitmap;
            _previewSheetOrder.Enqueue(sheet);
            while (_previewSheetOrder.Count > 2)
            {
                int old = _previewSheetOrder.Dequeue();
                if (old == _previewRequestedSheet)
                {
                    continue;   // 当前正在看的那张不挤掉
                }

                if (_previewSheetBitmaps.Remove(old, out SKBitmap? stale))
                {
                    if (ReferenceEquals(_previewPaintSheet, stale))
                    {
                        _previewPaintSheet = null;
                        _previewPaintSheetIndex = -1;
                    }

                    stale.Dispose();
                }
            }

            if (sheet == _previewRequestedSheet)
            {
                _previewPaintSheet = bitmap;
                _previewPaintSheetIndex = sheet;
                SeekPreviewCanvas?.Invalidate();
            }

            ProbeLog($"sheet {sheet} decoded {bitmap.Width}x{bitmap.Height}");
        });
    }

    /// <summary>画布绘制：从整张 SKBitmap 里取当前格（源矩形）铺满 160×90 卡片。</summary>
    private void OnSeekPreviewPaintSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        SKCanvas canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Black);
        SKBitmap? sheet = _previewPaintSheet;
        if (sheet is null || _previewSpriteInfo is not { } info)
        {
            return;
        }

        double cellW = Math.Max(1, info.CellWidth);
        double cellH = Math.Max(1, info.CellHeight);
        float sx = (float)(_previewPaintCol * cellW);
        float sy = (float)(_previewPaintRow * cellH);
        // 整格都画（竖屏不再只取顶部 16:9 一条）
        var src = new SKRect(sx, sy, sx + (float)cellW, sy + (float)cellH);
        var dst = new SKRect(0, 0, e.Info.Width, e.Info.Height);
        canvas.DrawBitmap(sheet, src, dst, PreviewSampling);
    }

    private void ScheduleHideSeekPreview()
    {
        if (DispatcherQueue is null)
        {
            HideSeekPreview();
            return;
        }

        if (_seekPreviewHideTimer is null)
        {
            DispatcherQueueTimer timer = DispatcherQueue.CreateTimer();
            timer.IsRepeating = false;
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (!_progressHover && !_scrubbing)
                {
                    HideSeekPreview();
                }
            };
            _seekPreviewHideTimer = timer;
        }

        _seekPreviewHideTimer.Stop();
        _seekPreviewHideTimer.Interval = TimeSpan.FromMilliseconds(220);
        _seekPreviewHideTimer.Start();
    }

    private void CancelSeekPreviewHide() => _seekPreviewHideTimer?.Stop();

    private void HideSeekPreview([System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        _seekPreviewHideTimer?.Stop();
        ProbeLog("hide ← " + caller);
        if (SeekPreviewCard is not null)
        {
            SeekPreviewCard.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>探针：卡片/图片的真实布局与 Source 状态落一行（定位"黑卡"用，稳定后删）。</summary>
    private void ProbeVisual(string tag)
    {
        if (!ProbeOn || SeekPreviewCard is null || SeekPreviewCanvas is null)
        {
            return;
        }

        ProbeLog($"{tag}: card={SeekPreviewCard.Visibility} "
            + $"canvas={SeekPreviewCanvas.ActualWidth:F0}x{SeekPreviewCanvas.ActualHeight:F0} "
            + $"sheet={_previewPaintSheetIndex} cell={_previewPaintCol},{_previewPaintRow} "
            + $"cardPos={SeekPreviewMove.X:F0},{SeekPreviewMove.Y:F0}");
    }

    private static readonly bool ProbeOn =
        Environment.GetEnvironmentVariable("WDY_SEEK_PREVIEW_PROBE") == "1";

    private static void ProbeLog(string line)
    {
        if (!ProbeOn)
        {
            return;
        }

        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "seek-preview-probe.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
        }
        catch
        {
            // 探针失败不影响业务
        }
    }

    /// <summary>
    /// 进条就预取整组预览雪碧图的字节（用户拍板：预取，不等悬停）。
    /// 先查 video-cache/preview 里的磁盘字节（启动垫底的缓存条目就靠这份），没命中才走签名 URL；
    /// 在线取到的组顺手落盘。失败静默——滑块退回系统秒数气泡，不影响播放。
    /// </summary>
    private void PrefetchSeekPreview()
    {
        SeekPreview? shown = PreviewSprite;
        string itemId = ItemId ?? string.Empty;
        ProbeLog(shown is null
            ? $"dp: null id={itemId}"
            : $"dp: frames={shown.Frames} durMs={shown.DurationMs} sheets={shown.Sheets.Count} "
              + $"grid={shown.Cols}x{shown.Rows} cell={shown.CellWidth}x{shown.CellHeight} itv={shown.IntervalMs}ms id={itemId}");

        _previewSpriteCts?.Cancel();
        _previewSpriteCts = null;
        _previewSheets = null;
        _previewSpriteReady = false;
        _previewSpriteInfo = null;
        _previewRequestedSheet = -1;
        _previewPaintSheet = null;
        _previewPaintSheetIndex = -1;
        _previewDrawnSheet = -1;
        _previewDrawnCol = -1;
        _previewDrawnRow = -1;
        _lastPreviewSecond = -1;
        _previewSheetLoading.Clear();
        foreach (SKBitmap bitmap in _previewSheetBitmaps.Values)
        {
            bitmap.Dispose();
        }

        _previewSheetBitmaps.Clear();
        _previewSheetOrder.Clear();
        SeekPreviewCanvas?.Invalidate();

        HideSeekPreview();
        if (ProgressSlider is not null)
        {
            ProgressSlider.IsThumbToolTipEnabled = true;
        }

        // 没有元数据但有条目 id 也可能命中磁盘（老缓存/刚落盘的组）；两样都没有才收手。
        if (shown is null && itemId.Length == 0)
        {
            return;
        }

        if (shown is not null && (shown.Sheets.Count == 0 || shown.Frames <= 1
            || shown.IntervalMs <= 0 || shown.Cols <= 0 || shown.Rows <= 0))
        {
            return;
        }

        _previewSpriteInfo = shown;
        var cts = new CancellationTokenSource();
        _previewSpriteCts = cts;
        _ = PrefetchSeekPreviewAsync(shown, itemId, cts.Token);
    }

    private async Task PrefetchSeekPreviewAsync(SeekPreview? info, string itemId, CancellationToken ct)
    {
        // 先吃磁盘：启动垫底的条目只有过期签名 URL，字节在这儿。
        if (itemId.Length > 0)
        {
            (SeekPreview? Info, byte[]?[] Sheets)? disk = await Task.Run(() =>
            {
                return SeekPreviewDiskCache.TryLoad(itemId, out SeekPreview? diskInfo, out byte[]?[] diskSheets)
                    ? (diskInfo, diskSheets)
                    : ((SeekPreview?)null, Array.Empty<byte[]?>());
            }, ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested)
            {
                return;
            }

            if (disk is { Info: not null } hit && hit.Sheets.Any(static s => s is not null))
            {
                ProbeLog($"disk hit id={itemId} sheets={hit.Sheets.Length}");
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }

                    _previewSpriteInfo = hit.Info;
                    ApplySeekPreview(hit.Info, hit.Sheets);
                });
                return;
            }
        }

        if (info is null)
        {
            return;   // 磁盘也没有，且没有可用的签名 URL：这一条就没有预览
        }

        if (info.Sheets.All(static url => url.StartsWith("disk:", StringComparison.Ordinal)))
        {
            ProbeLog($"disk placeholder id={itemId} no bytes");
            return;   // 落盘只存形状不存 URL：磁盘没命中就别拿占位串发请求
        }

        try
        {
            using var handler = new System.Net.Http.SocketsHttpHandler
            {
                Proxy = ProxyConfig.For(ProxyConfig.ScopeMedia),
                AutomaticDecompression = System.Net.DecompressionMethods.All,
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            using var gate = new SemaphoreSlim(2, 2);

            async Task<byte[]?> DownloadAsync(string url)
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Referrer = new Uri("https://www.douyin.com/");
                    req.Headers.TryAddWithoutValidation("User-Agent",
                        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36");

                    using HttpResponseMessage resp = await http
                        .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        ProbeLog($"http: {(int)resp.StatusCode} {ShortUrl(url)}");
                        return null;
                    }

                    byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                    ProbeLog($"sheet bytes={bytes.Length} head={(bytes.Length >= 2 ? $"{bytes[0]:X2}{bytes[1]:X2}" : "--")}");
                    return bytes;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    ProbeLog($"http: {ex.GetType().Name} {ShortUrl(url)}");
                    return null;
                }
                finally
                {
                    gate.Release();
                }
            }

            byte[]?[] sheets = await Task.WhenAll(info.Sheets.Select(DownloadAsync)).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            int ok = sheets.Count(static s => s is not null);
            ProbeLog($"sheets: {ok}/{sheets.Length}");
            if (ok == 0)
            {
                MfLog.Write("app: 预览图全取失败 · " + ShortUrl(info.Sheets[0]));
                return;
            }

            SeekPreviewDiskCache.Save(itemId, info, sheets);   // 下次启动直接吃磁盘，不等签名 URL
            DispatcherQueue.TryEnqueue(() => ApplySeekPreview(info, sheets));
        }
        catch (OperationCanceledException)
        {
            // 换条/拆台取消：正常路径
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 预览图取失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private void ApplySeekPreview(SeekPreview info, byte[]?[] sheets)
    {
        if (!ReferenceEquals(info, _previewSpriteInfo) || ProgressSlider is null || SeekPreviewCanvas is null)
        {
            return;   // 换条了（或控件还没初始化），这一发丢掉
        }

        int cols = info.Cols > 0 ? info.Cols : 5;
        int rows = info.Rows > 0 ? info.Rows : 5;
        int cellW = info.CellWidth;
        int cellH = info.CellHeight;

        // 老报文可能不带 img_x_size/img_y_size：用第一张图的实际像素除格数补一次
        byte[]? first = sheets.FirstOrDefault(static s => s is not null);
        if ((cellW <= 0 || cellH <= 0) && first is not null && TryReadJpegSize(first, out int sheetW, out int sheetH))
        {
            cellW = sheetW / Math.Max(1, cols);
            cellH = sheetH / Math.Max(1, rows);
        }

        if (cellW < 8 || cellH < 8)
        {
            MfLog.Write($"app: 预览图尺寸异常 {cellW}x{cellH} frames={info.Frames}");
            return;
        }

        _previewSpriteInfo = info with { Cols = cols, Rows = rows, CellWidth = cellW, CellHeight = cellH };
        _previewSheets = sheets;
        _previewSpriteReady = true;

        // 卡片按格子的实际比例：长边固定 160，短边自然缩（竖屏就是竖卡）
        double drawScale = Math.Min(160.0 / cellW, 160.0 / cellH);
        _previewCardW = Math.Max(40, cellW * drawScale);
        _previewCardH = Math.Max(40, cellH * drawScale);
        if (SeekPreviewCard is not null)
        {
            SeekPreviewCard.Width = _previewCardW;
            SeekPreviewCard.Height = _previewCardH;
        }

        if (ProgressSlider is not null)
        {
            ProgressSlider.IsThumbToolTipEnabled = false;   // 自绘卡片里带时间，别再叠系统气泡
        }

        ProbeLog($"ready: sheets={sheets.Length} grid={cols}x{rows} cell={cellW}x{cellH}");
        MfLog.Write($"app: 预览图就绪 sheets={sheets.Length} frames={info.Frames} grid={cols}x{rows} cell={cellW}x{cellH}");

        // 自测探针（无人值守验证悬停卡）：WDY_SEEK_PREVIEW_PROBE=1 时把面板摆上来、
        // 在固定时间点亮一次卡片，截图核对切图与时间码。正常启动不带这个环境变量。
        if (Environment.GetEnvironmentVariable("WDY_SEEK_PREVIEW_PROBE") == "1")
        {
            ShowPanel();
            PanelTransform.Y = 0;
            ControlPanel.Opacity = 1;
            _progressHover = true;
            ShowSeekPreview(Math.Min(30, info.DurationMs / 1000.0), Math.Max(40, ProgressSlider!.ActualWidth / 2));
        }
        else if (_progressHover)
        {
            ShowSeekPreview(_scrubbing ? ProgressSlider!.Value : TimeAtProgressX(_progressHoverX), _progressHoverX);
        }
    }

    private static string ShortUrl(string url) => url.Length <= 60 ? url : url[..60] + "…";

    /// <summary>只认 JPEG 的 SOF 段（big_thumbs 实测 fext=jpg）；读不出来就不出预览。</summary>
    private static bool TryReadJpegSize(byte[] data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
        {
            return false;
        }

        int i = 2;
        while (i + 9 < data.Length)
        {
            if (data[i] != 0xFF)
            {
                i++;
                continue;
            }

            byte marker = data[i + 1];
            if (marker is 0xD8 or 0xD9 || marker is >= 0xD0 and <= 0xD7)
            {
                i += 2;
                continue;
            }

            int length = (data[i + 2] << 8) | data[i + 3];
            if (length < 2 || i + 2 + length > data.Length)
            {
                return false;
            }

            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
            {
                height = (data[i + 5] << 8) | data[i + 6];
                width = (data[i + 7] << 8) | data[i + 8];
                return width > 0 && height > 0;
            }

            i += 2 + length;
        }

        return false;
    }

    /// <summary>MF 的 seek 落点直接给播放会话；读不到源（已拆台/未装载）就什么都不做。</summary>
    private void SeekToSlider()
    {
        _scrubbing = false;
        if (_tornDown || (_player.Source is null && !_player.Software))
        {
            MfLog.Write($"seek: 跳过 · torn={_tornDown} source={(_player.Source is null ? "null" : "有")} software={_player.Software}");
            return;
        }

        bool wasEnded = _ended;
        _player.PlaybackSession.Position = TimeSpan.FromSeconds(ProgressSlider.Value);
        if (wasEnded)
        {
            _ended = false;
            _transport.Start();
            if (_player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
            {
                _player.Play();
            }
        }

        UpdateTimeLabel();

        // 跳转后把在飞的弹幕按新位置摆好（位置 = 视频时间 − 这条的时间）
        SeekDanmaku(ProgressSlider.Value);
    }

    /// <summary>
    /// 键盘左右键：在当前播放点上前后拨 <paramref name="seconds"/> 秒（夹在 0..总长之间）。
    /// 只拨视频——图文帖/长文没有主播放源，直播没有总长，都直接不动。落点与拖进度条那一发同一个：
    /// 进度条、时间字、弹幕表一起对齐；换档还没落地的那笔续播账当场销掉（用户亲手给的落点优先）。
    /// </summary>
    /// <summary>
    /// 快捷键入口：按动作 Tag 走与点那颗按钮完全相同的路（Tag 与键位的唯一事实源见 <see cref="ShortcutActions"/>）。
    /// 开关类一律拨控件自己那一枚，让它的 Checked/Toggled 走原处理器——写设置、弹提示、同步两页都在那条路上。
    /// 认不出的 Tag、以及这一档还没有对应能力的（关注 / 不感兴趣 / 相关推荐）回 false，由调用方把键放走。
    /// </summary>
    public bool InvokeShortcut(string tag)
    {
        if (_tornDown)
        {
            return false;
        }

        switch (tag)
        {
            case "like":
                _ = ToggleLikeAsync();
                return true;

            case "collect":
                OnFavoriteClick(FavoriteButton, new RoutedEventArgs());
                return true;

            case "author":
                OpenAuthor();
                return true;

            case "comment":
                OnCommentClick(CommentButton, new RoutedEventArgs());
                return true;

            case "copy-share":
                CopyShareLink();
                return true;

            // 「推荐给朋友」就是点分享那枚：面板里是好友列表 + 复制 + 系统分享
            case "recommend-friend":
                ShareFlyout.ShowAt(RepostButton);
                return true;

            case "danmaku":
                DanmakuToggle.IsChecked = !(DanmakuToggle.IsChecked == true);
                return true;

            case "clear-screen":
                ClearScreenToggle.IsOn = !ClearScreenToggle.IsOn;
                return true;

            case "auto-play":
                AutoPlayToggle.IsOn = !AutoPlayToggle.IsOn;
                return true;

            case "page-fullscreen":
                Chrome.SetImmersive(!Chrome.Immersive);
                return true;

            case "fullscreen":
                OnFullscreenClick(FullscreenButton, new RoutedEventArgs());
                return true;

            case "watch-later":
                OnWatchLaterClick(WatchLaterButton, new RoutedEventArgs());
                return true;

            case "mini-player":
                ToggleMiniPlayer();
                return true;

            case "pause":
                TogglePlayPause();
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Shift + / Shift -：按 5 一档调视频音量。写的是共享设置那一枚（与音量条、滚轮、静音图标同一个值），
    /// 「统一音量」的联动扇出照旧由设置 VM 负责。
    /// </summary>
    public void AdjustVolume(int delta) =>
        AppSettings().VideoVolume = Math.Clamp(AppSettings().VideoVolume + delta, 0, 100);

    public double SeekBy(double seconds, bool quiet = false)
    {
        if (_tornDown || seconds == 0 || (_player.Source is null && !_player.Software))
        {
            return 0;
        }

        var session = _player.PlaybackSession;
        double total = session.NaturalDuration.TotalSeconds;
        if (total <= 0 || !session.CanSeek)
        {
            return 0;
        }

        // 播完后的位置是“尾帧/墙钟”，不是用户想继续看的位置；从 0 起算更符合重播直觉。
        double from = _ended ? 0 : session.Position.TotalSeconds;
        double target = Math.Clamp(from + seconds, 0, Math.Max(0, total - 0.25));
        if (Math.Abs(target - from) < 0.05)
        {
            return 0;   // 已经在头/尾上了：不动，也不弹那句假话
        }

        _resumeTarget = 0;

        try
        {
            session.Position = TimeSpan.FromSeconds(target);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 键盘跳转失败 " + ex.GetType().Name + " · " + ex.Message);
            return 0;
        }

        if (_ended)
        {
            _ended = false;
            _transport.Start();
            if (session.PlaybackState != MediaPlaybackState.Playing)
            {
                _player.Play();
            }
        }

        ProgressSlider.Value = target;
        UpdateTimeLabel();
        SeekDanmaku(target);

        // quiet：手柄连拨时由调用方统一报"这一整段累计拨了多少"，这里不逐发弹
        if (!quiet)
        {
            Toast(target > from ? $"快进 {target - from:0} 秒" : $"后退 {from - target:0} 秒");
        }

        return target - from;
    }

    /// <summary>
    /// 手柄连拨进度时的累计提示：一次连续拨动里报"总共拨了多少"，不是每一发都重新报一遍。
    /// 由调用方把每发实际拨动的秒数累加后传进来（带符号：正＝快进，负＝后退）。
    /// </summary>
    public void ShowSeekToast(double accumulatedSeconds)
    {
        if (Math.Abs(accumulatedSeconds) < 0.5)
        {
            return;
        }

        Toast(accumulatedSeconds > 0
            ? $"快进 {accumulatedSeconds:0} 秒"
            : $"后退 {-accumulatedSeconds:0} 秒");
    }

    // ===== 底部面板显隐 =====

    private void OnGesturePressed(object sender, PointerRoutedEventArgs e)
    {
        // 位置必须取窗口坐标：GestureLayer 本身随视频页一起被拖动，
        // 相对它取点等于在移动坐标系里量位移，会和页面位移互相抵消（拖起来一顿一顿）。
        var point = e.GetCurrentPoint(null);
        if (!point.Properties.IsLeftButtonPressed || _gesturePressed)
        {
            return;
        }

        // 点在画面上＝把键盘收回这一页：从评论框里点回视频时焦点要跟着回来，
        // 不然后面敲的方向键还在输入框里当光标用（见 Views\VideoPage.xaml.cs 的 OnPreviewKeyDown）。
        Focus(FocusState.Pointer);

        // 正在等第二次点击时又按下了：这是双击序列，先掐掉单击计时
        if (_clickCount == 1)
        {
            _clickTimer.Stop();
        }

        _gestureOrigin = point.Position;
        _gesturePressed = true;
        _gestureDragging = false;
        _gestureMoved = false;
        _gestureOffset = 0;
        _gestureReported = 0;
        _gestureVelocity = 0;
        _gestureLastY = point.Position.Y;
        _gestureLastTimestamp = point.Timestamp;
        _gestureLastMoveMs = Environment.TickCount64;

        // 按住就抓指针：拖出视频区、拖到面板上甚至拖出窗口，Move/Release 都还回到这一层，
        // 画面不会在半路丢跟手（这是"拖动灵活"的前提，不能靠指针恰好停在视频上）。
        GestureLayer.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnGestureMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_gesturePressed)
        {
            return;
        }

        // 窗口坐标（同上：不能取随页面移动的 GestureLayer）
        var point = e.GetCurrentPoint(null);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        double dx = point.Position.X - _gestureOrigin.X;
        double dy = point.Position.Y - _gestureOrigin.Y;

        if (!_gestureDragging)
        {
            if (Math.Abs(dx) < DragThresholdPx && Math.Abs(dy) < DragThresholdPx)
            {
                return;
            }

            // 动过就不算单击了：横向划走后松手不能误触暂停
            _gestureMoved = true;

            // 竖向意图：横向分量更大时宁可什么都不做，也别把视频斜着拽出去
            if (Math.Abs(dy) < Math.Abs(dx) * DragHorizontalRatio)
            {
                return;
            }

            _gestureDragging = true;
            _gestureOffset = 0;
            _gestureReported = 0;
            _gestureVelocity = 0;

            // 速度从真正越过死区这一拍起算：按下后先停住再拖，不能被那段静止时间稀释
            _gestureLastY = point.Position.Y;
            _gestureLastTimestamp = point.Timestamp;
            _gestureLastMoveMs = Environment.TickCount64;
            DragStarted?.Invoke(this, EventArgs.Empty);
        }

        // 死区以内不动；越过死区后 1:1 跟手（先扣掉死区那几像素，起手不跳）
        _gestureOffset = dy - Math.Sign(dy) * DragThresholdPx;
        RecordGestureMove(point);
        DragDelta?.Invoke(this, new DragDeltaEventArgs(_gestureOffset, _gestureOffset - _gestureReported));
        _gestureReported = _gestureOffset;
        e.Handled = true;
    }

    private void OnGestureReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_gesturePressed)
        {
            return;
        }

        // 窗口坐标（同上）
        var point = e.GetCurrentPoint(null);
        double dy = point.Position.Y - _gestureOrigin.Y;
        double offset = _gestureDragging ? dy - Math.Sign(dy) * DragThresholdPx : 0;
        bool wasDragging = _gestureDragging;
        bool moved = _gestureMoved;
        double velocity = wasDragging ? CurrentGestureVelocity() : 0;

        // 先落状态再回调：宿主的吸附动画一开始，这一发旧手势就结束了
        _gesturePressed = false;
        _gestureDragging = false;
        _gestureMoved = false;
        _gestureOffset = 0;
        GestureLayer.ReleasePointerCapture(e.Pointer);
        e.Handled = true;

        if (wasDragging)
        {
            ResetClick();
            DragCompleted?.Invoke(this, new DragCompletedEventArgs(offset, velocity, false));
            return;
        }

        if (moved)
        {
            ResetClick();
            return;
        }

        _clickCount++;
        if (_clickCount == 1)
        {
            _clickTimer.Start();
        }
        else
        {
            _clickTimer.Stop();
            _clickCount = 0;
            OnDoubleClick();
        }
    }

    private void OnGestureCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_gesturePressed && !_gestureDragging)
        {
            return;
        }

        bool wasDragging = _gestureDragging;
        double offset = _gestureOffset;
        double velocity = wasDragging ? CurrentGestureVelocity() : 0;

        _gesturePressed = false;
        _gestureDragging = false;
        _gestureMoved = false;
        _gestureOffset = 0;
        ResetClick();

        if (wasDragging)
        {
            DragCompleted?.Invoke(this, new DragCompletedEventArgs(offset, velocity, true));
        }
    }

    private void OnGestureWheel(object sender, PointerRoutedEventArgs e)
    {
        // 图文帖被手势层盖住，滚轮在这里转交宿主当"换台"；普通视频不拦，继续冒泡给页面。
        if (ImageGallery.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            OnImageWheel(e.GetCurrentPoint(GestureLayer).Properties.MouseWheelDelta);
        }
    }

    /// <summary>速度用相邻两次 Move 的时间/位移估，再平滑一下；指针停住就不再算速度。</summary>
    private void RecordGestureMove(Microsoft.UI.Input.PointerPoint point)
    {
        long now = Environment.TickCount64;
        if (point.Timestamp > _gestureLastTimestamp)
        {
            double dt = (point.Timestamp - _gestureLastTimestamp) / 1_000_000.0;
            if (dt > 0)
            {
                double v = (point.Position.Y - _gestureLastY) / dt;
                _gestureVelocity = _gestureVelocity * 0.4 + v * 0.6;
            }
        }

        _gestureLastY = point.Position.Y;
        _gestureLastTimestamp = point.Timestamp;
        _gestureLastMoveMs = now;
    }

    private double CurrentGestureVelocity() =>
        Environment.TickCount64 - _gestureLastMoveMs <= FlickWindowMs ? _gestureVelocity : 0;

    private void ResetClick()
    {
        _clickCount = 0;
        _clickTimer.Stop();
    }

    private void FlushClick()
    {
        if (_clickCount == 1)
        {
            OnSingleClick();
        }

        _clickCount = 0;
    }

    private void OnSingleClick() => TogglePlayPause();

    private void OnDoubleClick() => _ = ToggleLikeAsync();

    private void OnRootPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        // Flyout 打开时不隐藏面板（鼠标可能移到 Flyout 上）
        if (VolumeFlyout.IsOpen || DanmakuSettingsFlyout.IsOpen)
        {
            return;
        }

        double y = e.GetCurrentPoint(Root).Position.Y;

        // 只认贴底那一条窄带：面板收起时它落在底距里，不会碰到上方的标题；
        // 面板上来后手往面板里挪，由下面那条"停在面板上"的判定接住。
        if (y >= Root.ActualHeight - PanelShowBand)
        {
            ShowPanel();
            return;
        }

        if (_panelVisible && IsPointerOverPanel(y))
        {
            return;
        }

        TryHidePanel();
    }

    /// <summary>指针是不是压在面板上（含一格余量）：面板底边距 InfoRestInset，顶缘还要加它自己实测的那截高。</summary>
    private bool IsPointerOverPanel(double y)
    {
        double h = ControlPanel.ActualHeight;
        return h > 0 && y >= Root.ActualHeight - InfoRestInset - h - PanelHoverSlack;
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
        ShowMusicTile(show: false);   // 面板正好压住右下角那枚音频块
    }

    /// <summary>音频入口让位：底部控制面板上浮时它那一角被压住，淡出并停用；面板收起再淡回。</summary>
    private void ShowMusicTile(bool show)
    {
        MusicTileButton.IsEnabled = show;

        var fade = new DoubleAnimation
        {
            From = show ? 0 : 1,
            To = show ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(show ? 300 : 200),
        };
        Storyboard.SetTarget(fade, MusicTileHost);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var board = new Storyboard();
        board.Children.Add(fade);
        board.Begin();
    }

    private void TryHidePanel()
    {
        // 鼠标在面板内拖动进度条时不隐藏
        if (_scrubbing || !_panelVisible)
        {
            return;
        }

        // 弹幕输入框正在编辑时也不隐藏（2026-10-28 修"输入文字后输入框看不见"）：
        // 面板一淡出，那格输入框跟着没了，用户看到的是"我打的字凭空消失"。
        // 有焦点、或框里还有字，就把它留在屏上；发完弹幕（清空那格）下一轮指针移动自然收回。
        // 输入区收在弹层里时同理：弹层开着（哪怕还没敲字）面板不能先撤，锚点没了弹层就飘了。
        if (DanmakuInput.FocusState != FocusState.Unfocused || DanmakuText().Trim().Length > 0 || DanmakuInputFlyout.IsOpen)
        {
            return;
        }

        HideSeekPreview();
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
        ShowMusicTile(show: true);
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

    /// <summary>插进正文的表情图边长（DIP）与它高出基线多少（见 InsertImage 的 ascent）。</summary>
    private const int EmojiSize = 18;
    private const int EmojiAscent = 14;

    /// <summary>
    /// 表情"标签字符"的基码位：图片后面紧跟一个 1px 全透明的私用区字符，值 = 0xE000 + 表情序号。
    /// 图片本身不记来源（RichEditBox 也没给"读回图片"的口子），取发送文本时靠这个标签把码还回来。
    /// </summary>
    private const char EmojiTagBase = '\uE000';

    /// <summary>弹幕表情格子建过没（一次运行建一次：214 个 Image 不必每次开面板重来）。</summary>
    private bool _emojiBuilt;

    /// <summary>发送弹幕在飞（手快点两下别发两条）。</summary>
    private bool _danmakuSending;

    /// <summary>取表情表那一发（在飞的共用同一个任务，别各点各的）。</summary>
    private Task<IReadOnlyList<EmojiItem>>? _emojiTask;

    /// <summary>
    /// 表情面板打开：第一次去要官方表情表（371 条里 hide=0 的 214 条），摆成每行 8 个的格子。
    /// 图直接 BitmapImage 取（实测那些签名链不用带任何头，200 + webp，CDN 缓存一年）。
    /// </summary>
    private async void OnEmojiFlyoutOpened(object? sender, object e)
    {
        // 这枚弹层的 Opened 已被本处理器占住，主题补色就写在最前面——早退那一拍不能让它带着旧配色出场
        App.ApplyFlyoutTheme(sender!, e);

        if (_emojiBuilt)
        {
            return;
        }

        IReadOnlyList<EmojiItem> list = await EnsureEmojiAsync();
        if (_tornDown || list.Count == 0)
        {
            MfLog.Write("app: 表情面板开不起来（表情表是空的）");
            return;   // 没拿到：下次开面板再试（_emojiBuilt 仍是 false）
        }

        _emojiBuilt = true;
        ShowEmojiTiles(list);
        MfLog.Write($"app: 表情面板 {list.Count} 个");
    }

    /// <summary>
    /// 表情表：一次运行取一次（在飞的共用同一个任务）。表放在 <see cref="EmojiCatalog"/> 里，
    /// 两个舞台实例与评论正文共用；别的实例已经取到就直接用，不再发第二发。
    /// </summary>
    private Task<IReadOnlyList<EmojiItem>> EnsureEmojiAsync()
    {
        if (EmojiCatalog.Count > 0)
        {
            return Task.FromResult(EmojiCatalog.List);
        }

        return _emojiTask ??= LoadEmojiAsync();
    }

    private async Task<IReadOnlyList<EmojiItem>> LoadEmojiAsync()
    {
        try
        {
            // 表情表跟评论同一发签名链；拉取也放线程池，回到 UI 再装表（EmojiCatalog 只许 UI 线程写）。
            IReadOnlyList<EmojiItem> list = await Task.Run(
                () => Douyin.Feed.EmojiListAsync(CancellationToken.None));
            EmojiCatalog.Set(list);   // 评论正文按这张表把 [码] 换成图
            return EmojiCatalog.List;
        }
        catch (Exception ex)
        {
            _emojiTask = null;   // 放开：下次再试
            MfLog.Write("app: 表情表取不到：" + ex.GetType().Name + " · " + ex.Message);
            return EmojiCatalog.List;
        }
    }

    private void ShowEmojiTiles(IReadOnlyList<EmojiItem> list)
    {
        var tiles = new List<EmojiTile>(list.Count);
        foreach (EmojiItem emoji in list)
        {
            tiles.Add(new EmojiTile(emoji));
        }

        EmojiRepeater.ItemsSource = tiles;
    }

    private void OnDanmakuEmojiTileClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: EmojiItem emoji })
        {
            _ = InsertEmojiAsync(emoji, DanmakuInput);
        }
    }

    /// <summary>
    /// 往输入框里插一个官方表情（**真图片**，不是码）：图用 RichEditBox 的 InsertImage 插到光标处，
    /// 紧跟一个 1px 透明的标签字符带走"这是第几个表情"。图得先转成 PNG——抖音图床只给 webp，
    /// 而 InsertImage 只认 PNG/JPEG（见 EmojiImage）。
    /// </summary>
    private async Task InsertEmojiAsync(EmojiItem emoji, RichEditBox target)
    {
        int index = EmojiCatalog.IndexOf(emoji);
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
            Toast("获取表情失败");
            return;
        }

        try
        {
            // 图与标签分两下落地，中间那一次 TextChanged 读到的是"有图无标签"的半成品；
            // 评论框那道外来图扫描会把它当外来图抹掉＝点了表情框里没东西。整拍抬着，落完再放（finally）。
            _emojiInserting = true;

            ITextSelection selection = target.Document.Selection;
            // 光标处原本的字号/颜色，插完标签要照原样还回去。
            // 不能拿 Document.GetDefaultCharacterFormat() 当「原本」：那份文档默认不跟着 XAML 的 FontSize 走
            // （RichEditBox 里它回 0），照它还回去＝后面打的字全塌成 1 个点高。
            float typingSize = selection.CharacterFormat.Size;
            var typingColor = selection.CharacterFormat.ForegroundColor;
            int caretBefore = selection.StartPosition;   // 图落在这一位，占一枚 U+FFFC
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(png.AsBuffer());
            stream.Seek(0);
            selection.InsertImage(EmojiSize, EmojiSize, EmojiAscent, VerticalCharacterAlignment.Baseline, emoji.Code, stream);

            // 标签字符：1px、全透明，用户看不见；取发送文本时它把码还回来。
            // 实测（10-28 探针）InsertImage 之后插入点留在图片**之前**——不先挪到图右边，标签会跑到图左边，
            // 光标也停在表情前面（看着像一根多余的小杠），删掉图之后标签没人认领。
            int imageEnd = caretBefore + 1;
            selection.SetRange(imageEnd, imageEnd);
            selection.SetText(TextSetOptions.None, ((char)(EmojiTagBase + index)).ToString());

            // SetText 之后范围收起在标签后面，直接上格式只会改"待输入格式"——先把那一枚圈出来再上
            selection.SetRange(imageEnd, imageEnd + 1);
            selection.CharacterFormat.Size = 1;
            selection.CharacterFormat.ForegroundColor = Microsoft.UI.Colors.Transparent;
            selection.SetRange(imageEnd + 1, imageEnd + 1);   // 光标停在标签右边：接着打字打在表情后面

            // 光标停在标签后面：把插入点的字号/颜色还回插表情之前那一份，别让后面打的字也变成 1px 透明
            if (typingSize <= 0f)
            {
                typingSize = (float)target.FontSize * 72f / 96f;   // Size 单位是「点」，XAML FontSize 是 px
            }

            if (typingColor.A == 0 && target.Foreground is SolidColorBrush typingBrush)
            {
                // 空框里光标处读回来的前景是全透明（跟 Size 回 0 一族），照它还回去＝后面打的字看不见
                typingColor = typingBrush.Color;
            }

            selection.CharacterFormat.Size = typingSize;
            selection.CharacterFormat.ForegroundColor = typingColor;

            target.Focus(FocusState.Programmatic);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 插表情失败：" + ex.GetType().Name + " · " + ex.Message);
            Toast("这个表情插不进去");
        }
        finally
        {
            _emojiInserting = false;
        }
    }

    /// <summary>
    /// 取 RichEditBox 的正文（发送要用）：标签字符换回表情码，图片占位符与段落符丢掉。
    /// 弹幕和评论两条输入都走这里——它们的图一个字符都不占（只有一个对象符 + 一个标签）。
    /// </summary>
    private static string EmojiBoxText(RichEditBox box)
    {
        box.Document.GetText(TextGetOptions.None, out string raw);
        return EmojiBoxText(raw);
    }

    private static string EmojiBoxText(string raw)
    {
        var text = new StringBuilder();
        foreach (char c in raw)
        {
            int index = c - EmojiTagBase;
            string code = EmojiCatalog.CodeAt(index);
            if (code.Length > 0)
            {
                text.Append(code);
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

    private string DanmakuText() => EmojiBoxText(DanmakuInput);

    private string CommentBoxText() => EmojiBoxText(CommentInput);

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
            (bool ok, string id, string note) = await Douyin.Feed.DanmakuPostAsync(
                ItemId ?? string.Empty, text, (long)(position * 1000), CancellationToken.None);
            if (_tornDown)
            {
                return;
            }

            if (!ok)
            {
                MfLog.Write("app: 发弹幕没成 " + note);
                Toast("弹幕发送失败");
                return;
            }

            DanmakuInput.Document.SetText(TextSetOptions.None, string.Empty);
            PushMineDanmaku(new DanmakuItem(position, text, Douyin.Feed.MyUid, id, 0, false));
            MfLog.Write($"app: 弹幕发出去了 id={id} · uid已记={Douyin.Feed.MyUid.Length > 0}");
            Toast("弹幕成功发送");
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 发弹幕报错 " + ex.GetType().Name + " · " + ex.Message);
            Toast("弹幕发送失败");
        }
        finally
        {
            _danmakuSending = false;
        }
    }

    // 恢复默认：不透明 80%、显示区域两行、字体适中、速度适中
    private static string RowsStepText(int value) => value switch
    {
        0 => "单行",
        1 => "两行",
        _ => "三行",
    };

    private static string FontStepText(int value) => value switch
    {
        0 => "较小",
        1 => "适中",
        _ => "较大",
    };

    private static string SpeedStepText(int value) => value switch
    {
        0 => "较慢",
        1 => "适中",
        _ => "较快",
    };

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

        DanmakuAreaText.Text = RowsStepText((int)e.NewValue);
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

        DanmakuFontText.Text = FontStepText((int)e.NewValue);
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

        DanmakuSpeedText.Text = SpeedStepText((int)e.NewValue);
        _danmakuSpeed = (int)e.NewValue;
        ApplyDanmakuSettings();

        // 速度是唯一"新字才生效就不算数"的一项：场上这批当场换过去（见 ApplyDanmakuSpeed），
        // 否则改完得等它们在旧速度上飞完，看上去就是这个滑块不管用
        ApplyDanmakuSpeed();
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
    /// 弹幕列表：把取到的摊开看（行样全在 XAML 那条 DanmakuListFlyout 里，数据铺进 DanmakuListRows）。
    /// 位置钉在"弹幕设置"那颗按钮正上方（同一个锚点）；设置那个浮出层先收起来再开这个（两个 flyout 会互踩），
    /// 并且挪到下一拍再 Show——Hide 与 Show 挤在同一拍里，新的那个会被 light-dismiss 连带收掉。
    /// </summary>
    private void OnDanmakuList(object sender, RoutedEventArgs e)
    {
        DanmakuListRows.Clear();
        foreach (DanmakuItem item in _danmakuItems)
        {
            DanmakuListRows.Add(new ViewModels.DanmakuRowViewModel(
                item,
                FormatTime(item.Seconds),
                item.Liked || _likedDanmakuIds.Contains(DanmakuKey(item))));
        }

        DanmakuSettingsFlyout.Hide();
        _ui.TryEnqueue(() => FlyoutBase.ShowAttachedFlyout(DanmakuSettingsButton));
    }

    /// <summary>空列表那行字：条数一变函数绑定自己重来（见 DanmakuListFlyout 里那两处 x:Bind）。</summary>
    private string DanmakuListHint(int count) =>
        _danmakuFor.Length == 0 ? "这条还没取弹幕" : "这条还没弹幕（或者还在取的路上）";

    /// <summary>同上：空不空的换算（参数是条数——它的作用就是给绑定一条能跟着变的路径）。</summary>
    private Visibility DanmakuListHintVisible(int count) =>
        count == 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 列表里那颗心的点赞：跟场上按钮同一个核（写接口 danmaku/digg + <see cref="_likedDanmakuIds"/> 一本账）。
    /// 界面全交给绑定：行 VM 的 Liked 一变，字形（EB51↔EB52）与颜色自己跟着转（转换器在 Converters/ 下）。
    /// 服务端说成了才改，不假装赞上了。
    /// </summary>
    private async void OnDanmakuRowLike(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not ViewModels.DanmakuRowViewModel row)
        {
            return;
        }

        if (NoAccount)
        {
            Toast("登录之后才能操作弹幕");
            return;
        }

        string danmakuId = row.Item.DanmakuId;
        string awemeId = ItemId ?? string.Empty;
        if (danmakuId.Length == 0 || awemeId.Length == 0)
        {
            Toast("拿不到这条的身份（弹幕 id / 视频 id），赞不了");
            return;
        }

        string key = DanmakuKey(row.Item);
        bool wasLiked = row.Liked;
        button.IsEnabled = false;
        try
        {
            (bool ok, string note) = await Douyin.Feed.DanmakuDiggAsync(awemeId, danmakuId, !wasLiked, CancellationToken.None);
            if (_tornDown)
            {
                return;
            }

            if (!ok)
            {
                Toast(note);
                return;
            }

            if (wasLiked)
            {
                _likedDanmakuIds.Remove(key);
            }
            else
            {
                _likedDanmakuIds.Add(key);
            }

            row.Liked = !wasLiked;
            Toast(note);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    // ===== 弹幕层 =====

    /// <summary>弹幕进层的门：PumpDanmaku 按播放进度往这儿送（手工插一条也走它：uid/id/赞数都空）。</summary>
    public void PushDanmaku(string text) =>
        PushDanmaku(new DanmakuItem(_player.PlaybackSession.Position.TotalSeconds, text, string.Empty, string.Empty, 0, false));

    /// <summary>
    /// 自己刚发出去的那条进层：先塞进**时间轴**（拖回到这个点再播会照常出现），再立刻上屏一次——
    /// 上屏碰不上空道就挂在等待队列里由每拍来捞（自己发的必须看得见，不按"没道就丢"办）。
    /// </summary>
    private void PushMineDanmaku(DanmakuItem item)
    {
        if (_tornDown)
        {
            return;
        }

        if (item.DanmakuId.Length > 0)
        {
            _danmakuMineIds.Add(item.DanmakuId);   // 在册：uid 判据失手（没查成登录态/应答形状变了）时靠它认"我发的"
        }

        int at = _danmakuItems.FindIndex(x => x.Seconds > item.Seconds);
        if (at < 0)
        {
            at = _danmakuItems.Count;
        }

        _danmakuItems.Insert(at, item);
        if (at <= _danmakuCursorIndex)
        {
            _danmakuCursorIndex++;   // 插在游标前：已经手动上过屏，别让游标再吐一遍
        }
        else
        {
            _danmakuPostedIds.Add(item.DanmakuId);   // 落在游标后面（罕见）：吐到它那一拍跳过
        }

        PushDanmaku(item);
    }

    /// <summary>
    /// 一条弹幕上屏：文字放进层里，运动交给**合成器动画**——一个 Storyboard 改它自己的
    /// TranslateTransform.X，跑在合成线程上，UI 线程再忙也不掉帧（原来 33ms 手搓位移那套又抖又跟不住视频）。
    /// 起点在右边界外、终点完全滑出左边界，时长 = 距离 ÷ 速度；SpeedRatio 跟着倍速。
    /// 位置由视频时间决定 ⇒ 暂停、拖拽、倍速三种情况都能精确对回去（见 SeekDanmaku / SyncDanmakuMotion）。
    /// </summary>
    private void PushDanmaku(DanmakuItem item) => PushDanmakuCore(item, allowQueue: true);

    /// <summary>
    /// 上屏的实体。别人发的：没空道就丢（比叠成一团强）。自己发的：<paramref name="allowQueue"/> 为真时先挂进
    /// _danmakuMineWaiting 等下一拍；等够 6 秒还挤就挑最闲的道硬上——自己刚发的必须看得见。
    /// </summary>
    private void PushDanmakuCore(DanmakuItem item, bool allowQueue)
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

        bool mine = IsMine(item);
        var label = new DanmakuText
        {
            Text = text,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            FontSize = DanmakuFontSize(),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Opacity = _danmakuOpacity,
        };

        // 背景板实际是浅色时（应用主题浅色，或自定义下背景板显式设浅色），白字压在亮底上几乎看不见：
        // 给别人的弹幕垫一层深色底。深色背景板保持原来的白字裸字观感，不加任何底。
        // 自己的弹幕：文字外再套一圈高亮框（抖音红描边 + 红轻底），活视频里一眼认出是自己刚发的。
        // 壳里的文字单独留一份引用：悬停变色、改字号都落在它身上（Border 没有 Foreground）。
        bool lightBackdrop = Settings.IsStageBackdropLight;
        FrameworkElement view = label;
        if (mine || lightBackdrop)
        {
            view = new Border
            {
                Child = label,
                BorderBrush = mine ? new SolidColorBrush(DanmakuAccent) : null,
                BorderThickness = mine ? new Thickness(2) : new Thickness(0),
                CornerRadius = new CornerRadius(mine ? 10 : 6),
                Background = new SolidColorBrush(mine
                    ? Windows.UI.Color.FromArgb(0x40, 0xFE, 0x2C, 0x55)
                    : Windows.UI.Color.FromArgb(0x99, 0x00, 0x00, 0x00)),
                Padding = mine ? new Thickness(8, 0, 8, 2) : new Thickness(6, 0, 6, 2),
            };
        }

        // 宽度先自己量：动画终点（完全滑出左边）与"挑哪条道"都要用它，等布局回填太晚。
        // 同台词+同字号+同壳形直接吃缓存（见 DanmakuText.WidthCache），量宽同步排版只跑新形状；
        // 表情表没到时不进缓存——那会儿量的是字面量宽，表一到全变（表落地时整表作废）。
        label.PrepareForMeasure();
        int widthKind = mine ? 2 : lightBackdrop ? 1 : 0;
        double fontSize = DanmakuFontSize();
        double width;
        if (EmojiCatalog.Count > 0
            && WinDouYin.Controls.DanmakuText.TryCachedWidth(text, fontSize, widthKind, out double cachedWidth))
        {
            width = cachedWidth;
        }
        else
        {
            view.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            width = view.DesiredSize.Width;
            if (EmojiCatalog.Count > 0)
            {
                WinDouYin.Controls.DanmakuText.CacheWidth(text, fontSize, widthKind, width);
            }
        }

        // 暂停里发出的字（只有自己发的那条会这么来）：视频时钟没在走，它"现在就该在"的地方就是右缘外——
        // 那样暂停时既看不见、也点不到。把锚点前挪"一条字宽 + 空当"，让它停在屏内（下面那拍会把它停住：
        // 视频停字就停），恢复播放从那儿接着飞。时间轴里那份仍按真实时间：拖回去再播照常从右缘进场。
        if (mine && _player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
        {
            item = item with { Seconds = position - ((width + DanmakuGap) / speed) };
            from = DanmakuLayer.ActualWidth - ((position - item.Seconds) * speed);
        }

        if (from + width <= 0)
        {
            return;   // 已经整条滑出去了（推送积压时会有）：不补放，跳过去
        }

        // 挑一条不会跟前一条叠上的道
        int lane = PickDanmakuLane(item.Seconds, width, speed);
        if (lane < 0 && mine)
        {
            if (allowQueue)
            {
                if (!_danmakuMineWaiting.Contains(item))
                {
                    _danmakuMineWaiting.Add(item);   // 自己发的：没道先不丢，下一拍再来（见 FlushMineDanmaku）
                }

                return;
            }

            lane = ForcedMineDanmakuLane();   // 等够久了还挤：挑最闲的道硬上（宁可短暂擦肩也不静默消失）
        }

        if (lane < 0)
        {
            return;   // 别人的：三条道都挤着就先不显示这条（比叠成一团强）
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
        var run = new DanmakuRun(view, label, slide, story, move, item, lane, width, speed);
        story.Completed += (_, _) => RetireDanmaku(run);
        view.SizeChanged += (_, e) => ResizeDanmaku(run, e.NewSize.Width);

        DanmakuLayer.Children.Add(view);
        _danmakuRuns.Add(run);
        _danmakuMineWaiting.Remove(item);
        _danmakuLanes[lane].Last = run;
        _lastDanmakuLane = lane;   // 下一条从下一条道开始轮（显示区域那几行才都会被用到）
        story.Begin();

        // 视频没在播（暂停里刚发的字、缓冲中推到的一拍）：起表就叫停——弹幕跟视频时钟走，视频停字就停。
        // 位置就停在 from 上（它等于"视频时间该在的位置"，命中/钉住也是这个数）；恢复播放由
        // SyncDanmakuMotion 接着放，和拖拽那条路（RetargetDanmaku）同一套路数。
        if (_player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
        {
            story.Stop();
            slide.X = from;
            run.Frozen = true;
            run.FrozenAtSeconds = position;
        }

        if (!_danmakuPushed)
        {
            _danmakuPushed = true;
            MfLog.Write($"app: 弹幕首次上屏 · 层 {DanmakuLayer.ActualWidth:F0}x{DanmakuLayer.ActualHeight:F0} · 字宽 {width:F0} · 速率 {DanmakuRate():0.##}");
        }
    }

    /// <summary>表情表晚到、字号改变时更新宽度；动画终点和命中范围一起换，当前位置不动。</summary>
    private void ResizeDanmaku(DanmakuRun run, double width)
    {
        if (!_danmakuRuns.Contains(run) || width <= 0 || Math.Abs(width - run.Width) < 0.5)
        {
            return;
        }

        double x = DanmakuX(run);
        run.Width = width;
        run.Move.To = -width;
        if (!run.Frozen)
        {
            run.Story.Stop();
            run.Slide.X = x;
            ResumeFromCurrent(run);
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
        _danmakuMineWaiting.Clear();   // 自己发的那几条还没上台的一并作废（关开关/换台都算"这一屏收摊"）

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

        // 从"上一条用过的道"的下一条开始轮：总从 0 号道找的话，三条道里永远只有第一条在干活，
        // "显示区域"改成两行/三行也看不出区别（用户报的"不管用"就是这个）
        for (int step = 0; step < rows; step++)
        {
            int lane = (_lastDanmakuLane + 1 + step) % rows;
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
    /// 是不是自己发的：① 发送者 uid 跟登录账号对上（服务端翻页把同一条带回来也算，一起高亮）；
    /// ② 本次运行里自己发出去、id 在册的（uid 没记下时的兜底）。
    /// </summary>
    private bool IsMine(DanmakuItem item) =>
        (item.UserId.Length > 0 && string.Equals(item.UserId, Douyin.Feed.MyUid, StringComparison.Ordinal))
        || (item.DanmakuId.Length > 0 && _danmakuMineIds.Contains(item.DanmakuId));

    /// <summary>
    /// 只给自己的弹幕用的兜底落道：正常的"没空道就丢"不适用——挑那条最闲的道（最后一条最早入场的），
    /// 宁可短暂擦肩也不让"自己刚发的"静默消失。
    /// </summary>
    private int ForcedMineDanmakuLane()
    {
        int rows = DanmakuRows();
        int hoverLane = _hoverRun?.Lane ?? -1;
        int best = -1;
        double earliest = double.PositiveInfinity;
        for (int lane = 0; lane < rows; lane++)
        {
            if (lane == hoverLane)
            {
                continue;
            }

            DanmakuRun? last = _danmakuLanes[lane].Last;
            if (last is null)
            {
                return lane;
            }

            if (last.Item.Seconds < earliest)
            {
                earliest = last.Item.Seconds;
                best = lane;
            }
        }

        return best >= 0 ? best : 0;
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
        double layerHeight = DanmakuLayer.ActualHeight;
        double laneHeight = DanmakuFontSize() + 10;

        // 指针不在这一层里就当没指着。右侧评论面板是同一条 SplitView 的另一棵子树，
        // Pane 上的移动/点击也会冒到 Root（那里挂的是 handledEventsToo），坐标换算到本层后
        // x 已经越过右边界；而刚进场那条弹幕的 x 从右边界外起算、右缘能伸进 Pane 里，
        // 不加这道界限，鼠标在页签/列表上划一下就会把某条弹幕钉住点亮（点一下还会弹操作面板）。
        if (p.X < 0 || p.Y < 0 || p.X > layerWidth || p.Y > layerHeight)
        {
            return null;
        }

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
        run.Label.Foreground = hot
            ? AppAccentBrush
            : new SolidColorBrush(Microsoft.UI.Colors.White);
        run.Label.FontWeight = hot ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.SemiBold;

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
    /// 两者都算没账号。凡是要号的动作（发弹幕 / 点赞 / 删弹幕 / 稍后再看）先过这一道：
    /// 罐里有枚过期的 sessionid 时，光看 <c>IsLoggedIn</c> 会一直以为有账号，于是"没账号还照有账号的规矩弹面板"。
    /// </summary>
    private static bool NoAccount =>
        !Douyin.Feed.IsLoggedIn || Douyin.Feed.LoginVerified == false;

    /// <summary>
    /// 点开一条弹幕：上面一行内容，下面一行小按钮、**靠右**（点赞；自己的再加删除）。没账号就别弹这个面板——
    /// 弹了也只能拿服务端那句"用户未登录"，不如当场说清楚。
    /// </summary>
    private void ShowDanmakuActions(DanmakuRun run)
    {
        if (NoAccount)
        {
            Toast("登录之后才能操作弹幕");
            return;
        }

        var text = new RichTextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 3,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontSize = 13,
            IsTextSelectionEnabled = false,
        };
        EmojiText.SetInlineSize(text, text.FontSize);
        EmojiText.SetText(text, run.Item.Text);

        var panel = new StackPanel { Spacing = 8, Width = 224 };
        panel.Children.Add(text);
        var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.Top };
        flyout.Opened += (_, e) => App.ApplyFlyoutTheme(flyout, e);   // 每次悬停新建一枚，同样得自己补主题
        _danmakuFlyoutOpen = true;
        flyout.Closed += (_, _) =>
        {
            _danmakuFlyoutOpen = false;
            ClearDanmakuHover();   // 面板收了才放开：开着的时候这条一直停着
        };

        // 赞过没有：接口的 digg_type 说一半，本次运行里刚点的说另一半
        bool liked = run.Item.Liked || _likedDanmakuIds.Contains(DanmakuKey(run.Item));
        var like = Small(LikeLabel(run.Item.Digg, liked));
        like.Click += (_, _) => ToggleDanmakuLike(run, like);

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        row.Children.Add(like);

        // 自己的弹幕：点赞 + 删除；别人的只有点赞——网页版那颗"举报"实测是安慰弹窗（点击只弹提示、连请求都不发，
        // 2026-10-16 十次全链路取证），不做假动作，已撤掉；细节见 API-MAP.md「举报」节。
        if (IsMine(run.Item) && run.Item.DanmakuId.Length > 0)
        {
            var del = Small("删除");
            del.Click += async (_, _) =>
            {
                if (await DeleteMineDanmaku(run, del))
                {
                    flyout.Hide();   // 删成了才收面板（没删成就留着，那行服务端原话还在）
                }
            };

            row.Children.Add(del);
        }

        panel.Children.Add(row);
        flyout.ShowAt(run.View);

        static Button Small(string label) => new()
        {
            Content = label,
            FontSize = 12,
            Padding = new Thickness(8, 3, 8, 3),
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
            (bool ok, string note) = await Douyin.Feed.DanmakuDiggAsync(awemeId, danmakuId, !liked, CancellationToken.None);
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
    /// 删掉自己发的那条（写接口 delete_v2，user_type=1——我发的都是 1）：删成了才把本地痕迹一并清掉
    /// （在飞的即刻退场、时间轴不留给回放、身份册销号，见 ForgetMineDanmaku）；没删成就照实弹服务端原话。
    /// </summary>
    private async Task<bool> DeleteMineDanmaku(DanmakuRun run, Button button)
    {
        string danmakuId = run.Item.DanmakuId;
        if (danmakuId.Length == 0)
        {
            Toast("拿不到这条的身份（弹幕 id），删不了");
            return false;
        }

        button.IsEnabled = false;
        try
        {
            (bool ok, string note) = await Douyin.Feed.DanmakuDeleteAsync(danmakuId, CancellationToken.None);
            if (_tornDown)
            {
                return false;
            }

            if (!ok)
            {
                Toast(note);
                button.IsEnabled = true;
                return false;
            }

            MfLog.Write($"app: 弹幕删掉了 id={danmakuId}");
            Toast("已删除");
            ForgetMineDanmaku(danmakuId);
            return true;
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 删弹幕报错 " + ex.GetType().Name + " · " + ex.Message);
            Toast("删弹幕报错：" + ex.Message);
            button.IsEnabled = true;
            return false;
        }
    }

    /// <summary>
    /// 一条自己发的弹幕在服务端删掉之后，把本地痕迹清干净：在飞的即刻退场（先停表再摘）、
    /// 时间轴里别留着（拖回去不再出现；游标跟着挪）、身份册（_danmakuMineIds / _danmakuPostedIds）销号。
    /// </summary>
    private void ForgetMineDanmaku(string danmakuId)
    {
        foreach (DanmakuRun run in _danmakuRuns.ToArray())
        {
            if (string.Equals(run.Item.DanmakuId, danmakuId, StringComparison.Ordinal))
            {
                run.Story.Stop();
                RetireDanmaku(run);
            }
        }

        int at = _danmakuItems.FindIndex(x => string.Equals(x.DanmakuId, danmakuId, StringComparison.Ordinal));
        while (at >= 0)
        {
            _danmakuItems.RemoveAt(at);
            if (at < _danmakuCursorIndex)
            {
                _danmakuCursorIndex--;   // 摘掉的是游标前头那条：游标跟着往前挪一格
            }

            at = _danmakuItems.FindIndex(at, x => string.Equals(x.DanmakuId, danmakuId, StringComparison.Ordinal));
        }

        _danmakuMineIds.Remove(danmakuId);
        _danmakuPostedIds.Remove(danmakuId);
        _danmakuMineWaiting.RemoveAll(x => string.Equals(x.DanmakuId, danmakuId, StringComparison.Ordinal));
    }

    /// <summary>
    /// 点赞键上的字：操作名 + 点赞数，数来自接口的 digg_count。
    /// 赞成了才在这里 +1（服务端那份数要等下次拉弹幕才带上）；没成就照实弹服务端原话，数不动。
    /// </summary>
    private static string LikeLabel(int digg, bool liked) =>
        (liked ? "已赞 " : "点赞 ") + (liked ? digg + 1 : digg);

    /// <summary>弹幕的身份证：优先后端给的 danmaku_id，退而用文字。</summary>
    private static string DanmakuKey(DanmakuItem item) =>
        item.DanmakuId.Length > 0 ? item.DanmakuId : item.Text;

    // ===== 弹幕取数：换条重取第一页，之后跟着播放往后续 =====

    private static void OnItemIdChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var stage = (MfStageControl)d;
        // 换条第一拍：先把离开那条的播放位置补发出去（播放器还停在旧源上）。
        stage.ReportPlayProgress((string?)e.OldValue, force: true);
        stage.SwitchItem((string?)e.NewValue ?? string.Empty);
        // PreviewSprite 还没来（启动垫底的老条目就没有这枚 DP）：先按条目 id 试一次磁盘缓存。
        // 只有 PreviewSprite 为 null 才试，避免拿上一条的 URL 去存到新 id 名下。
        if (stage.PreviewSprite is null && !string.IsNullOrEmpty((string?)e.NewValue))
        {
            stage.PrefetchSeekPreview();
        }
    }

    /// <summary>
    /// 换了一条：弹幕清空重取（先要第一页，剩下的随播放进度要），右侧那排的"我点过没有"跟着重对
    /// （计数文字可能两条一模一样，光靠 OnRailChanged 触发不了，所以在这里主动对一次）。
    /// </summary>
    private void SwitchItem(string id)
    {
        // 换条：原画体积账属于上一条，先清（新的一条若也在原画档，LoadEffectiveSource/AttachBackend 会重探）。
        // 原画"失败过"的标记按条记，不用清——PickKey 是按 id 比对的。
        CancelOriginalSizeProbe();

        // 合集列表里"播放中"那一行的标记跟着换条走（列表可能还没取回来，遍历是空的也无妨）
        SyncMixCurrent(id);

        if (_collectFlyout.IsOpen)
        {
            _collectClosingVideoId = _collectFlyoutVideoId;
            _collectClosingSnapshot = _collectContent.SelectedFolders;
            _collectFlyout.Hide();
        }

        if (CommentMentionFlyout.IsOpen)
        {
            CommentMentionFlyout.Hide();
        }

        _mentionLoadCts?.Cancel();
        _mentionLoadGen++;
        _mentionInsertStart = -1;
        _mentionInsertEnd = -1;
        _collectLoadGen++;
        HideUserCard();   // 换条：评论列表要清空，弹在旧评论上的资料卡不能留着
        StashCommentSnapshot(_commentFor);   // 换走前先把上一条的评论收起来（同一舞台来回切还能命中）
        CommentRows.Clear();

        // 宿主的 Bind 先写置顶、x:Bind 把 ItemId 落下来才走到这里：条 id 对得上就说明这条置顶
        // 是给新条目的（置顶写在条目落位之前），保留并在新列表上重摆；对不上才是上一条留下的，清掉。
        bool keepPin = _pinnedCommentId.Length > 0
            && _pinnedItemId.Length > 0
            && string.Equals(_pinnedItemId, id, StringComparison.Ordinal);
        if (!keepPin)
        {
            _pinnedItemId = string.Empty;
            _pinnedReplyRevealKey = string.Empty;
            _pinnedCommentId = string.Empty;
            _pinnedAuthor = string.Empty;
            _pinnedText = string.Empty;
            _pinnedImageUrl = string.Empty;
            _pinnedAuthorSecUid = string.Empty;
        }

        _pinnedFallbackRow = null;

        ClearReplyTarget();
        _commentFor = string.Empty;
        _commentCursor = 0;
        _commentHasMore = false;
        _commentTotal = -1;
        ApplyCommentTotal();
        SetCommentStatus(string.Empty);
        _commentSkeletonFill = false;
        CommentScroll.Opacity = 1;
        HideCommentSkeleton();   // 换条：上一条的骨架先收，新的那一发会在 LoadCommentsAsync 里重新铺
        ApplyCommentsPreference();   // 用户手动开/关过就按记忆来；没选过就保持入口默认
        if (CommentSplit.IsPaneOpen && !TryRestoreCommentSnapshot(id))
        {
            _ = LoadCommentsAsync(reset: true);     // 面板开着就换这条的评论（有快照就还原，不发请求）
        }

        RefreshRail();
        ResetDanmaku(id);

        // 右侧「AI抖音」：换成这条视频的账（按 id 缓存；换回来时接着上次的总结与追问）
        AiWatch = id.Length > 0 ? ViewModels.AiWatchPanel.For(id) : null;

        // 幕外页拿到下一条：顺手预取它的评论首页（每个内存档位都做；预取不占快照缓存预算）
        if (Standby && !CommentSplit.IsPaneOpen)
        {
            PrefetchComments(id);
        }
    }

    /// <summary>换了一条：弹幕清空重取（先要第一页，剩下的随播放进度要）。</summary>
    private void ResetDanmaku(string id)
    {
        _danmakuItems.Clear();
        _danmakuPostedIds.Clear();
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

        // 冷启动先铺磁盘里的第一页（0ms 起），让头 32 秒的弹幕在动画一开始就位，
        // 不必等 danmaku/get_v2。网络那一发仍照常发，回来按 DanmakuId 去重合并。
        DanmakuPage? disk = Service.DanmakuDiskCache.Load(id);
        if (disk is not null && disk.Items.Count > 0)
        {
            _danmakuItems.AddRange(disk.Items);
            _danmakuItems.Sort(static (a, b) => a.Seconds.CompareTo(b.Seconds));
            _danmakuNextStart = disk.NextStartMs;
        }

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
            // 与弹幕并行取表情表，不要求先打开评论/表情面板；表晚到时 EmojiText 会刷新场上的码。
            _ = EnsureEmojiAsync();
            DanmakuPage page = await Task.Run(() => Douyin.Feed.DanmakuPageAsync(id, startMs, CancellationToken.None));
            if (_tornDown || !string.Equals(_danmakuFor, id, StringComparison.Ordinal))
            {
                return;   // 已经换到别的条了，这一页作废
            }

            if (page.Items.Count > 0)
            {
                // 磁盘可能已铺了第一页：按 DanmakuId 去重，只补没有的（续页 id 一般不重，但首屏会重叠）。
                HashSet<string> have = new(_danmakuItems.Select(static x => x.DanmakuId), StringComparer.Ordinal);
                foreach (DanmakuItem item in page.Items)
                {
                    if (item.DanmakuId.Length == 0 || have.Add(item.DanmakuId))
                    {
                        _danmakuItems.Add(item);
                    }
                }

                _danmakuItems.Sort(static (a, b) => a.Seconds.CompareTo(b.Seconds));
                // 第一页（0ms 起）落盘：冷启动先铺它，不等网络。续页不覆盖。
                if (startMs == 0)
                {
                    Service.DanmakuDiskCache.Save(id, page);
                }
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
    /// 捞等待队列里"自己的弹幕"：还有空道就正常落道；落后播放钟超过 6 秒还挤着，就走兜底硬上。
    /// 每 250ms 一拍由 PumpDanmaku 调；落道成功的那条在 PushDanmakuCore 里出队，失败的自留队里。
    /// </summary>
    private void FlushMineDanmaku(double positionSeconds)
    {
        foreach (DanmakuItem item in _danmakuMineWaiting.ToArray())
        {
            PushDanmakuCore(item, allowQueue: positionSeconds - item.Seconds <= 6);
        }
    }

    /// <summary>
    /// 250ms 一拍的吐字：把"时间到了"的推进层里（一跳最多 6 条，拖到远处也不会一次糊满屏）；
    /// 往回拖（seek）就把游标重摆；手里的快放完了（离末尾不足 30 秒）顺手去要下一页。
    /// 候场那条页面不上屏，但游标照样跟着走，免得它上台时把攒下的全吐出来。
    /// </summary>
    private void PumpDanmaku(double positionSeconds)
    {
        if (_tornDown || !_danmakuOn)
        {
            return;
        }

        // 等道的那几条"自己的弹幕"：每拍来捞一次（没取到弹幕的视频也要捞——所以放在条数判断前面）
        if (_danmakuMineWaiting.Count > 0)
        {
            FlushMineDanmaku(positionSeconds);
        }

        if (_danmakuItems.Count == 0)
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
            DanmakuItem due = _danmakuItems[_danmakuCursorIndex];
            if (due.DanmakuId.Length == 0 || !_danmakuPostedIds.Remove(due.DanmakuId))
            {
                if (!_standby)
                {
                    PushDanmaku(due);
                }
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

    /// <summary>
    /// 四项设置改了就落到在飞的那些字上：字号与不透明度当场改；行数与速度另走两条路
    /// （挑道轮着来——见 <see cref="PickDanmakuLane"/>；场上这批当场换速——见 <see cref="ApplyDanmakuSpeed"/>）。
    /// </summary>
    private void ApplyDanmakuSettings()
    {
        if (_tornDown)
        {
            return;
        }

        double size = DanmakuFontSize();
        foreach (DanmakuRun run in _danmakuRuns)
        {
            run.Label.FontSize = size;
            run.Label.Opacity = _danmakuOpacity;
        }

        DanmakuLayer.Visibility = _danmakuOn ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 速度档改了：**场上这批**也当场换到新速度。每条的入场速度跟着换，然后从它现在的位置接着飞。
    /// 不按视频钟重摆（那就是 <see cref="RetargetDanmaku"/>）——那样改速度的一瞬间整屏的字会横向跳一下。
    /// 两边差出来的那截记进滞后：<c>位置 = 视频时间该在的位置 + 滞后</c>（见 <see cref="DanmakuX"/>），
    /// 于是命中、钉住、接着飞用的还是同一个数，脚底下也不动。
    /// 被钉住的那条只换速度：它停着是正常状态（按住/面板开着/视频停着），放开时自会按新速度走。
    /// </summary>
    private void ApplyDanmakuSpeed()
    {
        if (_tornDown)
        {
            return;
        }

        double speed = DanmakuSpeed();
        double position = _player.PlaybackSession.Position.TotalSeconds;
        double layerWidth = DanmakuLayer.ActualWidth;
        foreach (DanmakuRun run in _danmakuRuns.ToArray())   // 接着飞可能顺手摘掉该出屏的：照快照走
        {
            // 动画正写在 X 上（停着的也有基准值）：读回来就是它此刻在屏上的位置
            double x = run.Slide.X;
            run.Speed = speed;

            // 账要按新速度重算一笔，位置才仍然等于像素（"位置 = 视频钟 + 滞后"，命中/钉住都读这一个数）。
            // 停着的那条也一样要算：它的像素不动，但命中框算出来不能跟它停的地方差一截。
            run.LagPx = x - layerWidth + ((position - run.Item.Seconds) * speed);

            if (!run.Frozen)
            {
                ResumeFromCurrent(run);   // 从原地接着飞（不重摆）：整屏不跳，速度当场就变
            }
        }
    }

    /// <summary>在飞的一条：一条合成器动画 + 它属于视频里的第几秒（同步与交互都靠它）。</summary>
    private sealed class DanmakuRun(
        FrameworkElement view,
        DanmakuText label,
        TranslateTransform slide,
        Storyboard story,
        DoubleAnimation move,
        DanmakuItem item,
        int lane,
        double width,
        double speed)
    {
        /// <summary>层里那个壳（普通弹幕就是文字本身；自己的弹幕是套了高亮框的 Border）。</summary>
        public FrameworkElement View { get; } = view;

        /// <summary>壳里的文字：悬停变色、改字号都落在它身上（Border 没有 Foreground）。</summary>
        public DanmakuText Label { get; } = label;

        public TranslateTransform Slide { get; } = slide;

        public Storyboard Story { get; } = story;

        /// <summary>改 X 的那条动画：从"当前位置"接着飞时要改它的 From 与 Duration。</summary>
        public DoubleAnimation Move { get; } = move;

        public DanmakuItem Item { get; } = item;

        /// <summary>它在第几条道上（命中测试要按道的上沿算）。</summary>
        public int Lane { get; } = lane;

        /// <summary>入场时量下来的字宽。</summary>
        public double Width { get; set; } = width;

        /// <summary>
        /// 这条的入场速度（px/s）。默认入场时量下来就定了；**改速度档时要连它带位置一起换**
        /// （<see cref="ApplyDanmakuSpeed"/> 里先改它、再 RetargetDanmaku 重摆）——
        /// 只改一边的话，算出来的位置跟动画就不是一个数了。
        /// </summary>
        public double Speed { get; set; } = speed;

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

    /// <summary>「自动播放」动了：写设置，并决定这一张贴现在要不要重新起表。</summary>
    private void OnImageAutoToggled(object sender, RoutedEventArgs e)
    {
        if (_imagePlaybackSyncing)
        {
            return;
        }

        _imageAutoAdvance = ImageAutoToggle.IsOn;
        AppSettings().ImageAutoPlay = _imageAutoAdvance;
        RefreshImageMusicPlaybackPolicy(rearmStatic: false);

        _imageDwell.Stop();
        if (!_imageAutoAdvance || ImageGallery.Visibility != Visibility.Visible)
        {
            return;
        }

        // 交回宿主没人接、就等这一下开关的：当场续，别再走三秒表 → 交回宿主那一圈
        if (_handoffStalled)
        {
            RestartImageCycle();
            return;
        }

        // 实况已经播完停在尾帧：连播但只有一张图且带 BGM 时，等曲终事件再交接。
        if (LiveClipSettled())
        {
            if (WaitForSingleImageMusicEnd())
            {
                return;
            }

            if (!AdvanceImageCycle())
            {
                RestartImageCycle();
            }

            return;
        }

        // 实况正在台上就等它播完自己推进；其余（静态、实况还没装载）按静态重新起三秒表
        ArmImageDwell(asStill: LiveVideo.Visibility != Visibility.Visible);
    }

    /// <summary>「循环播放」动了：写设置；已经停在尾帧等它的（宿主没下一条）当场续上。</summary>
    private void OnImageLoopToggled(object sender, RoutedEventArgs e)
    {
        if (_imagePlaybackSyncing)
        {
            return;
        }

        _imageLoop = ImageLoopToggle.IsOn;
        AppSettings().ImageLoop = _imageLoop;

        if (!_imageLoop)
        {
            return;
        }

        // 已经停在尾帧等它的：宿主没下一条的那笔账走整帖续上；单这一张播完收起来的就地重放
        if (_handoffStalled)
        {
            RestartImageCycle();
        }
        else if (LiveClipSettled() && !WaitForSingleImageMusicEnd())
        {
            ReplayLiveClip();
        }
    }

    /// <summary>把图文那两枚开关的勾与镜像字段对齐（启动装载那一路，回灌不写回设置）。</summary>
    private void SyncImagePlaybackToggles()
    {
        _imagePlaybackSyncing = true;
        ImageAutoToggle.IsOn = _imageAutoAdvance;
        ImageLoopToggle.IsOn = _imageLoop;
        _imagePlaybackSyncing = false;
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
        stage.RefreshImageMusicPlaybackPolicy(rearmStatic: true);
    }

    /// <summary>
    /// 连播的唯一真值在共享设置；舞台的 _autoPlay 是显示/分支用的镜像。
    /// 页面缓存、x:Bind 回灌和设置页改动都可能让镜像落后，统一从这里对齐。
    /// </summary>
    private void SyncAutoPlayFromSettings()
    {
        bool autoPlay = AppSettings().AutoPlay;
        _autoPlay = autoPlay;
        if (AutoPlay != autoPlay)
        {
            AutoPlay = autoPlay;
        }
        SyncAutoPlayToggle();
        RefreshImageMusicPlaybackPolicy(rearmStatic: true);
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

    /// <summary>倍速滑杆动了：拖动过程中每一拍都当场应用到播放会话，按钮与弹层里的数值跟着走。</summary>
    private void OnSpeedSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_speedSyncing)
        {
            return;
        }

        _rate = Math.Clamp(Math.Round(e.NewValue, 1), SpeedMin, SpeedMax);
        ApplyRate();
    }

    /// <summary>倍速是播放会话级状态，换台后新源会回到 1x，所以起播时也补一遍。</summary>
    private void ApplyRate()
    {
        double rate = Math.Clamp(_rate, SpeedMin, SpeedMax);

        try
        {
            _player.PlaybackSession.PlaybackRate = rate;
        }
        catch (Exception ex)
        {
            // 片子/解码器不吃这个速率：界面照实报当前值，别因为一次设置失败把交互打断
            MfLog.Write("app: 倍速设置失败 " + ex.GetType().Name + " · " + ex.Message);
        }

        string text = rate.ToString("0.##") + "x";
        SpeedLabel.Text = text;
        SpeedValueText.Text = text;

        // 回灌滑杆别再触发一次 ValueChanged（拖动中的值可能带浮点尾巴，按 0.1 抹平后写回）
        _speedSyncing = true;
        SpeedSlider.Value = rate;
        _speedSyncing = false;

        // 在飞的弹幕按新速率重新对表（SpeedRatio 跟着倍速，位置用视频时间重算）
        SeekDanmaku(_player.PlaybackSession.Position.TotalSeconds);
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
        PlaybackCachePrefetch.SwitchTo(new PlaybackCacheSpec(
            wasId ?? string.Empty, QualityKey ?? string.Empty, url, 3, 0, target, duration));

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
            if (open && comments && !string.Equals(_commentFor, ItemId ?? string.Empty, StringComparison.Ordinal))
            {
                if (!TryRestoreCommentSnapshot(ItemId ?? string.Empty))
                {
                    ResetCommentScroll();
                    _commentCursor = 0;
                    _commentHasMore = true;
                    _ = LoadCommentsAsync(reset: true);
                }
            }

            return;
        }

        // 诊断：面板翻转相位标记——与 stage-frame: SizeChanged / native-resize: applied 对齐，
        // 判视频跳转发生在动画开始(flip 时刻)还是结束(flip+0.2s)。验证完删除。
        MfLog.Write($"app: 面板相位 flip open={open} 翻前宿主={VideoHost.ActualWidth:F0}x{VideoHost.ActualHeight:F0}");
        CommentSplit.IsPaneOpen = open;
        if (open)
        {
            ResetCommentScroll();
            _ui.TryEnqueue(LogSideTabsState);   // 面板铺开这一拍把四条页签的实际状态记一行（诊断用）
            if (comments && !string.Equals(_commentFor, ItemId ?? string.Empty, StringComparison.Ordinal))
            {
                if (!TryRestoreCommentSnapshot(ItemId ?? string.Empty))
                {
                    _commentCursor = 0;
                    _commentHasMore = true;
                    _ = LoadCommentsAsync(reset: true);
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

        _ui.TryEnqueue(() => _ui.TryEnqueue(() =>
        {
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

    /// <summary>
    /// 评论列表回到顶上（ScrollView 版的 ChangeView(null,0,null,true)：横向禁用、纵向无动画）。
    /// ScrollView 只认 <see cref="ScrollView.ScrollTo(double, double, ScrollingScrollOptions)"/>，
    /// 没有 ScrollViewer 那种“传 null 表示不动”的写法：两个轴向都得给值。
    /// </summary>
    private void ResetCommentScroll() =>
        CommentScroll.ScrollTo(0, 0, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));

    /// <summary>
    /// 把当前评论账收进本舞台的快照缓存。离场（Teardown）与换条（SwitchItem）在清行前各调一次；
    /// 缓存上限/套数跟着设置页「内存占用」三档走（见 <see cref="CommentSnapshotCache.TierCaps"/>）。
    /// </summary>
    private void StashCommentSnapshot(string id)
    {
        if (id.Length == 0 || CommentRows.Count == 0 || _pinnedFallbackRow is not null)
        {
            return;
        }

        _commentCache.Store(new CommentSnapshot(
            id,
            [.. CommentRows],
            _commentCursor,
            _commentHasMore,
            _commentTotal,
            _sidePage == SidePage.Comments
                ? CommentScroll?.VerticalOffset ?? 0
                : _sideScrollOffsets.GetValueOrDefault(SidePage.Comments),
            CommentSnapshotCache.EstimateBytes(CommentRows),
            Environment.TickCount64,
            CommentSnapshotCacheHub.Epoch));
    }

    /// <summary>
    /// 命中快照就原地还原：行、游标、总数、滚动位置一起回来，不铺骨架、不发 comment/list。
    /// 返回 false 表示这条没有快照（或已过期/已作废），调用方照旧走 <c>LoadCommentsAsync(reset:true)</c>。
    /// </summary>
    private bool TryRestoreCommentSnapshot(string id)
    {
        if (!_commentCache.TryTake(id, out CommentSnapshot? snapshot) || snapshot is null)
        {
            // 没有正经快照就看看有没有预取首页（幕外下一条预先取回来的那一页）
            if (!_commentCache.TryTakePrefetch(id, out snapshot) || snapshot is null)
            {
                // 冷启动：进程内两份都没有，查落盘的第一页（纯数据，重建行后走同一段还原）。
                CommentPage? disk = Service.CommentDiskCache.Load(id);
                if (disk is null || disk.Items.Count == 0)
                {
                    return false;
                }

                snapshot = new CommentSnapshot(
                    id, BuildCommentRows(id, disk.Items), disk.Cursor, disk.HasMore, disk.Total,
                    0, 0, Environment.TickCount64, CommentSnapshotCacheHub.Epoch);
            }
        }

        // 还原是整批换行：把在飞的那一发（第一页/续页/骨架）作废，否则它回来还会往这份快照上再叠一页。
        _commentGen++;
        _commentLoading = false;
        HideUserCard();
        CommentRows.Clear();
        foreach (ViewModels.CommentRowViewModel row in snapshot.Rows)
        {
            CommentRows.Add(row);
        }

        _commentFor = id;
        _commentCursor = snapshot.Cursor;
        _commentHasMore = snapshot.HasMore;
        _commentTotal = snapshot.Total;
        _pinnedFallbackRow = null;   // 带兜底置顶行的账不收（见 Stash），这里也不该有
        _pinnedReplyRevealKey = string.Empty;
        ClearReplyTarget();
        _commentSkeletonFill = false;
        CommentScroll.Opacity = 1;
        HideCommentSkeleton();
        ApplyPinnedCommentRow();   // 置顶那条在缓存里就摆回最上面（可能顺带把滚动归零，下面再还原偏移）
        ApplyCommentTotal();
        SetCommentStatus(CommentRows.Count == 0 ? "这条还没评论" : string.Empty);

        if (snapshot.ScrollOffset > 0.5)
        {
            _sideScrollOffsets[SidePage.Comments] = snapshot.ScrollOffset;
            RestoreSideScroll(SidePage.Comments);
        }
        else
        {
            _sideScrollOffsets.Remove(SidePage.Comments);
            ResetCommentScroll();
        }

        MfLog.Write($"app: 评论还原 {id} · {snapshot.Rows.Count}条 · 总 {_commentTotal} · 回跳 {snapshot.ScrollOffset:F0}px");
        return true;
    }

    /// <summary>
    /// 把一页 <see cref="CommentItem"/> 铺成行 VM（赞态按本机账覆盖）。
    /// 正常取数与评论预取共用这一处，保证两边行对象完全同形。
    /// </summary>
    private List<ViewModels.CommentRowViewModel> BuildCommentRows(string id, IReadOnlyList<CommentItem> items)
    {
        var rows = new List<ViewModels.CommentRowViewModel>(items.Count);
        foreach (CommentItem c in items)
        {
            // 服务端不记这族动作（见 API-MAP），读回来的赞态一律以本机账为准；本机没记过才用服务端的
            (bool liked, bool buried, int digg) = (c.Liked, c.Buried, c.Digg);
            if (CommentVoteStore.TryGet(Douyin.Feed.MyUid, id, c.Id, out CommentVoteRecord local))
            {
                (liked, buried, digg) = (local.Liked, local.Buried, local.Digg);
            }

            var row = new ViewModels.CommentRowViewModel(
                c.Author.Length > 0 ? c.Author : "抖音用户",
                c.Text,
                CommentMeta(c.CreateTime, c.IpLabel),
                c.Id,
                c.Avatar,
                c.ReplyTotal,
                c.Images,
                c.Sticker,
                digg,
                liked,
                buried,
                c.Status,
                CommentIsMine(c.AuthorUid),
                c.AuthorSecUid,
                c.AuthorUid,
                c.Mentions,
                c.ReplyPreview is { Count: > 0 } preview ? [.. preview.Select(static r => r.Id)] : null,
                badge: c.Badge is null ? null : new CommentBadge(c.Badge.Text, c.Badge.Type),
                authorReplied: c.AuthorReplied);
            // 官网在 reply_comment 带预览时直接铺出来（不点展开，2026-12-14 探针实测）
            if (c.ReplyPreview is { Count: > 0 } seeded)
            {
                row.SeedPreview(seeded);
                FillReplyRows(row);
            }
            rows.Add(row);
        }

        return rows;
    }

    /// <summary>
    /// 幕外那页的下一条评论预取（每个内存档位都做，低档没有视频预载也照取）。
    /// 只取第一页、只建行 VM；BitmapImage 在没进可视树前不解码，所以不占快照缓存预算。
    /// </summary>
    public void PrefetchComments(string id)
    {
        id ??= string.Empty;
        if (id.Length == 0 || _commentCache.HasPrefetch(id) || _commentCache.HasSnapshot(id))
        {
            return;
        }

        // 正在显示这条、面板也开着：正常取数那条链会负责，别抢一发
        if (CommentSplit.IsPaneOpen && string.Equals(id, ItemId ?? string.Empty, StringComparison.Ordinal))
        {
            return;
        }

        // 同一条还在飞就不重发
        if (string.Equals(_commentPrefetchFor, id, StringComparison.Ordinal) && _commentPrefetchCts is not null)
        {
            return;
        }

        CancelCommentPrefetch();
        var cts = new CancellationTokenSource();
        _commentPrefetchCts = cts;
        _commentPrefetchFor = id;
        _ = PrefetchCommentsAsync(id, cts);
    }

    private async Task PrefetchCommentsAsync(string id, CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;
        int epoch = CommentSnapshotCacheHub.Epoch;   // 换号中途回来：这一发的赞态属于旧号，不收
        try
        {
            await Task.Delay(CommentPrefetchDelayMs, ct);
            CommentPage page = await Task.Run(
                () => Douyin.Feed.CommentsAsync(id, 0, 20, ct), ct);
            ct.ThrowIfCancellationRequested();
            await EnsureEmojiAsync();   // 与正常取数同一拍：表情表到位后再建行
            ct.ThrowIfCancellationRequested();

            List<ViewModels.CommentRowViewModel> rows = BuildCommentRows(id, page.Items);
            if (rows.Count == 0)
            {
                MfLog.Write($"app: 评论预取 {id} · 空页（0 条），不收");
                return;
            }

            // 纯数据第一页落盘：冷启动打开这条时先铺它，不等网络。
            Service.CommentDiskCache.Save(id, page.Items, page.Cursor, page.HasMore, page.Total);

            _commentCache.PutPrefetch(new CommentSnapshot(
                id,
                rows,
                page.Cursor,
                page.HasMore,
                page.Total,
                0,
                CommentSnapshotCache.EstimateBytes(rows),
                Environment.TickCount64,
                epoch));
        }
        catch (OperationCanceledException)
        {
            // 换条/换目标/开始正常取数：这一发作废
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 评论预取失败 " + id + " · " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_commentPrefetchCts, cts))
            {
                _commentPrefetchCts = null;
                _commentPrefetchFor = string.Empty;
            }

            cts.Dispose();
        }
    }

    /// <summary>取消本舞台在飞的评论预取（换目标、开始正常取数时用；不 Dispose 在飞那一发，交给它自己的 finally）。</summary>
    private void CancelCommentPrefetch(string? onlyFor = null)
    {
        if (onlyFor is not null && !string.Equals(_commentPrefetchFor, onlyFor, StringComparison.Ordinal))
        {
            return;   // 在飞的是别的条目：留着它，别白扔一页
        }

        CancellationTokenSource? cts = _commentPrefetchCts;
        _commentPrefetchCts = null;
        _commentPrefetchFor = string.Empty;
        cts?.Cancel();
    }

            /// <summary>滚到底（留 40px 提前量）且还有下一页就续页；ViewChanged 一页里连发，靠 _commentLoading 挡重入。</summary>
    private void OnCommentScrollChanged(ScrollView sender, object args)
    {
        if (_commentLoading || !_commentHasMore || CommentRows.Count == 0)
        {
            return;
        }

        double room = CommentScroll.ScrollableHeight - CommentScroll.VerticalOffset - CommentScroll.ViewportHeight;
        if (room < 40)
        {
            _ = LoadCommentsAsync(reset: false);
        }
    }

    /// <summary>
    /// 取评论：reset=true 取第一页（行先清掉），false 顺着 <c>_commentCursor</c> 续页。
    /// 游标没往前走的应答当作"到底了"（防同一页取起来没完）；尾部那行字如实写这一页的结果。
    /// <c>insertIds</c> 只在发完带图/带贴纸那一发后带（服务端把刚发的排回第一页；不带就常掉在综合排序窗外）。
    /// </summary>
    private async Task LoadCommentsAsync(bool reset, string insertIds = "")
    {
        string id = ItemId ?? string.Empty;
        if (_tornDown || id.Length == 0 || (!reset && _commentLoading))
        {
            return;
        }

        int gen = ++_commentGen;        // 换条/重开会翻一发，老的那发回来对不上就当没发生
        _commentLoading = true;
        if (reset)
        {
            CancelCommentPrefetch(id);   // 正常取首页了：这条的预取没必要再飞
            _commentCache.Drop(id);   // 第一页重取：这条的旧快照作废，别再拿它还原
            HideUserCard();   // 行要整个换掉：弹在旧行上的资料卡先收，别让它挂在一个已经不在的可视元素上
            CommentRows.Clear();
            _pinnedFallbackRow = null;
            _pinnedReplyRevealKey = string.Empty;   // 行对象整批重建，置顶回复要允许在新楼里重新展开
            ClearReplyTarget();
        }

        if (reset)
        {
            ShowCommentSkeleton();
        }

        try
        {
            long asked = _commentCursor;
            Task<IReadOnlyList<EmojiItem>> emojiTask = EnsureEmojiAsync();
            // 置顶的评论用 insert_ids 请服务端排回第一页（网页版发完评论也走这一枚）：@通知/分享卡的
            // 来源评论常常在热门排序两百条之外，光靠往下翻翻不到。置顶的是二级回复时，服务端不会把回复
            // 当一级评论返回，而是把它所属的一级楼排到第一页、在楼的 reply_comment 里带上这枚回复——
            // ApplyPinnedCommentRow 按这个预览反查楼并展开（见 EnsurePinnedReplyVisibleAsync）。
            string pins = reset ? _pinnedCommentId : string.Empty;
            string merged = insertIds.Length == 0 ? pins
                : pins.Length == 0 ? insertIds
                : insertIds + "," + pins;
            // 签名与 JSON 解析都是同步 CPU 活；从 UI 直接 await 会一路续在 UI 线程上，整发放线程池。
            CommentPage page = await Task.Run(
                () => Douyin.Feed.CommentsAsync(id, asked, 20, CancellationToken.None, merged));
            if (_tornDown || gen != _commentGen || !string.Equals(ItemId ?? string.Empty, id, StringComparison.Ordinal))
            {
                return;
            }

            // 评论/回复正文要把 [码] 铺成官方表情图；表没到就晚一点再铺这一页
            await emojiTask;

            var fresh = BuildCommentRows(id, page.Items);

            // 第一页落盘（续页不覆盖）：冷启动打开这条时先铺它，不等网络。
            if (reset && asked == 0 && fresh.Count > 0)
            {
                Service.CommentDiskCache.Save(id, page.Items, page.Cursor, page.HasMore, page.Total);
            }

            foreach (ViewModels.CommentRowViewModel row in fresh)
            {
                CommentRows.Add(row);
            }

            _commentFor = id;
            _commentCursor = page.Cursor > asked ? page.Cursor : asked;
            _commentHasMore = page.HasMore && page.Items.Count > 0 && page.Cursor > asked;
            _commentTotal = page.Total;
            ApplyPinnedCommentRow();   // 置顶那条可能正好在这一页落地
            ApplyCommentTotal();
            SetCommentStatus(CommentRows.Count == 0 ? "这条还没评论" : string.Empty);
            AnimateCommentFill(fresh);   // 新落地的这一批逐条淡入（续页只演新那几页，不动已在屏上的）
        }
        finally
        {
            if (gen == _commentGen)
            {
                _commentLoading = false;
                // 有数据 / 空 / 失败 / 取数抛了：骨架一律在这一拍收掉——除非它正在"长成真卡"（那一条自己收）
                if (!_commentSkeletonFill)
                {
                    HideCommentSkeleton();
                }

            }
        }
    }

    /// <summary>
    /// 评论落卡后的"填充"：**以骨架屏为底**——骨架当场按每张真卡的高度"长高/压扁"，
    /// 同时骨架淡出、真内容淡入（<see cref="CommentFillMs"/>，EaseOut）。不是逐条往上叠的瀑布。
    /// 续页 / 自己发的那条没有骨架在铺：只让新落的那几条淡入，已在屏上的一根手指都不碰。
    /// 骨架行高对齐用的是一次性 <see cref="Storyboard"/>（Height 是布局属性，必须 EnableDependentAnimation）；
    /// 演完把行高清回 Auto，下次铺骨架还是天然行高。
    /// </summary>
    /// <summary>
    /// 评论落卡后的"填充"：**以骨架屏为底**——骨架按每张真卡的高度"长高/压扁"，同时骨架淡出、真内容淡入。
    /// 不是逐条往上叠的瀑布（用户否过）。
    /// </summary>
    private void AnimateCommentFill(IReadOnlyList<ViewModels.CommentRowViewModel> fresh)
    {
        if (_tornDown || fresh.Count == 0)
        {
            return;
        }

        Storyboard? board = BuildSkeletonFill(
            CommentSkeleton, CommentSkeletonList, CommentList, CommentScroll, fresh,
            ref _commentSkeletonPulse, out bool fromSkeleton);

        if (board is null)
        {
            if (fromSkeleton)
            {
                EndCommentSkeletonFill();   // 一条都没演成（量不出高度）：别把真内容按在 0 透明度上
            }

            return;
        }

        _commentFillBoard = board;
        if (fromSkeleton)
        {
            _commentSkeletonFill = true;
            board.Completed += (_, _) => EndCommentSkeletonFill();
        }

        board.Begin();
    }

    /// <summary>合集落行后的"填充"：与评论同一套（骨架长成真行 + 交叉渐显）。</summary>
    private void AnimateMixFill(IReadOnlyList<MixEpisodeRow> fresh)
    {
        if (_tornDown || fresh.Count == 0)
        {
            return;
        }

        Storyboard? board = BuildSkeletonFill(
            MixSkeleton, MixSkeletonList, MixList, MixScroll, fresh,
            ref _mixSkeletonPulse, out bool fromSkeleton);

        if (board is null)
        {
            if (fromSkeleton)
            {
                EndMixSkeletonFill();
            }

            return;
        }

        _mixFillBoard = board;
        if (fromSkeleton)
        {
            _mixSkeletonFill = true;
            board.Completed += (_, _) => EndMixSkeletonFill();
        }

        board.Begin();
    }

    /// <summary>
    /// 骨架"长成真内容"（评论 / 合集共用）：骨架第 i 行的高度动画到第 i 个真条目的高度，
    /// 同一条 Storyboard 里骨架淡出、真内容淡入；骨架没在铺（续页 / 自己发的）时只让新那几条各自渐显，
    /// 不位移、不错开。返回的 Storyboard 由调用方存着：Height 是布局属性，默认 HoldEnd 会一直按着它，
    /// 收尾/中断时必须 Stop 再还原（否则骨架行高会停在上一次的条目高度上）。
    /// </summary>
    private Storyboard? BuildSkeletonFill(
        ScrollViewer skeleton, ItemsControl slots, ItemsControl list, FrameworkElement scroll,
        IReadOnlyList<object> fresh, ref Storyboard? pulse, out bool fromSkeleton)
    {
        list.UpdateLayout();   // 非虚拟化：量这一下真条目容器就都在了

        var board = new Storyboard();
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        fromSkeleton = skeleton.Visibility == Visibility.Visible && skeleton.IsLoaded;

        if (!fromSkeleton)
        {
            int order = 0;
            foreach (object row in fresh)
            {
                if (order >= CommentMorphRows)
                {
                    break;
                }

                if (list.ContainerFromItem(row) is FrameworkElement item)
                {
                    AddFade(board, item, 0, 1, ease);   // 只渐显，不位移、不错开
                }

                order++;
            }

            return board.Children.Count > 0 ? board : null;
        }

        // 骨架的呼吸表先停、透明度摆回 1（0.55↔1 的循环跟淡出打架）；真内容先按住，这一拍还没渲染，不会闪
        pulse?.Stop();
        skeleton.Opacity = 1;
        scroll.Opacity = 0;

        skeleton.UpdateLayout();
        Panel? panel = slots.ItemsPanelRoot;
        int pairs = Math.Min(fresh.Count, Math.Min(CommentMorphRows, panel?.Children.Count ?? 0));
        for (int i = 0; i < pairs; i++)
        {
            if (panel!.Children[i] is not FrameworkElement slot
                || list.ContainerFromItem(fresh[i]) is not FrameworkElement item)
            {
                continue;
            }

            double to = item.ActualHeight;
            double from = slot.ActualHeight;
            if (double.IsNaN(to) || double.IsNaN(from) || to <= 0 || Math.Abs(to - from) < 2)
            {
                continue;
            }

            slot.Height = from;   // 先把起点钉住，免得动画从 Auto 起跳
            var grow = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = TimeSpan.FromMilliseconds(CommentFillMs),
                EasingFunction = ease,
                EnableDependentAnimation = true,
            };
            Storyboard.SetTarget(grow, slot);
            Storyboard.SetTargetProperty(grow, "Height");
            board.Children.Add(grow);
        }

        AddFade(board, skeleton, 1, 0, ease);
        AddFade(board, scroll, 0, 1, ease);
        return board;
    }

    private static void AddFade(Storyboard board, FrameworkElement target, double from, double to, EasingFunctionBase ease)
    {
        var fade = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(CommentFillMs),
            EasingFunction = ease,
        };

        Storyboard.SetTarget(fade, target);
        Storyboard.SetTargetProperty(fade, "Opacity");
        board.Children.Add(fade);
    }

    /// <summary>
    /// 骨架填充演完：收骨架（顺带 Stop 掉那条 Storyboard、把行高清回 Auto），再把真内容摆回不透明。
    /// 淡入淡出刻意用 HoldEnd 而不是 FillBehavior.Stop：Stop 会在最后一拍把 Opacity 弹回基准值
    ///（真列表基准是 0），会闪一下透明；收尾在同一拍里 Stop + 摆定值就不会渲染到中间态。
    /// </summary>
    private void EndCommentSkeletonFill()
    {
        _commentSkeletonFill = false;
        HideCommentSkeleton();
        CommentScroll.Opacity = 1;
    }

    /// <summary>合集那一份收尾：与评论同形。</summary>
    private void EndMixSkeletonFill()
    {
        _mixSkeletonFill = false;
        HideMixSkeleton();
        MixScroll.Opacity = 1;
    }

    /// <summary>评论尾注：相对时间（赞数与"赞过没有"在尾注右边那颗心+数字里）。</summary>
    private static string CommentMeta(int createTime, string ipLabel)
    {
        string time = RelativeTime.Format(createTime);
        string ip = ipLabel.Trim();
        if (ip.Length == 0)
        {
            return time;
        }

        return time.Length > 0 ? time + " · " + ip : ip;
    }

    /// <summary>
    /// 一级评论底下那颗"展开N条回复"：再点一次收起。
    /// 第一次展开才去取（20 条一页）；回空/失败给重试提示——别把空当成"没有回复"。
    /// （2026-10-17 以前一直回空的根因是 a_bogus 50 格模板旧了，已在画像里更新，见 NativeFeed.CommentRepliesAsync。）
    /// </summary>
    private async void OnReplyExpandClick(object sender, RoutedEventArgs e)
    {
        var source = sender as FrameworkElement;
        MfLog.Write($"app: 展开回复入口 torn={_tornDown} sender={source?.GetType().Name} dc={source?.DataContext?.GetType().Name}");
        if (_tornDown || source?.DataContext is not ViewModels.CommentRowViewModel row)
        {
            return;
        }

        MfLog.Write($"app: 展开回复点击 cid={row.Id} expanded={row.IsExpanded} replies={row.Replies.Count}");
        if (row.IsExpanded)
        {
            // 收起会把回复区高度减掉；如果这块内容在视口上方，ScrollView 不补滚动就会把一级评论顶出去。
            KeepTopCommentVisibleWhileCollapsing(sender, row);
            row.CollapseReplies();
            return;
        }

        string id = ItemId ?? string.Empty;
        if (id.Length == 0 || row.Id.Length == 0)
        {
            return;
        }

        if (row.Replies.Count > 0)
        {
            MfLog.Write($"app: 展开回复走缓存 tree={row.Replies.Count}");
            row.CompleteRepliesLoad();   // 上一轮已经取到了，收起后再开直接摆回来
            return;
        }

        if (!row.BeginRepliesLoad())
        {
            return;
        }

        try
        {
            ReplyPage page = await Task.Run(
                () => Douyin.Feed.CommentRepliesAsync(id, row.Id, 0, 20, CancellationToken.None));
            if (_tornDown || !CommentRows.Contains(row))
            {
                return;   // 期间换了条/清了列表：这一发回来没用了
            }

            MfLog.Write($"app: 展开回复取回 page={page.Items.Count} ok={page.Ok} hasMore={page.HasMore}");
            row.ReplyItems.Clear();
            row.ReplyItems.AddRange(page.Items);
            FillReplyRows(row);
            row.SetReplyPage(page.Cursor, page.HasMore && page.Items.Count > 0, page.Total, loading: false);

            if (row.Replies.Count == 0)
            {
                MfLog.Write("app: 展开回复树为空，按失败收起");
                row.FailRepliesLoad();
                Toast("二级评论没取到（服务端回空），再点一次试试");
                return;
            }

            row.CompleteRepliesLoad();
        }
        catch (Exception ex)
        {
            row.FailRepliesLoad();
            MfLog.Write("app: 取二级评论出错 " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>
    /// 折叠一级评论的回复时，按宿主正在减少的高度同步回滚 ScrollView：
    /// 一级评论顶已经滚到视口上方时，减掉多少回复高度就把列表往上带多少，
    /// 让评论顶在收起过程中重新回到视口；评论顶本来就在视口里时不动，避免把评论往下推。
    /// </summary>
    private void KeepTopCommentVisibleWhileCollapsing(object? sender, ViewModels.CommentRowViewModel row)
    {
        if (_tornDown || sender is not FrameworkElement source)
        {
            return;
        }

        ExpandCollapseHost? host = ExpandCollapseHost.FindFor(row);
        if (host is null)
        {
            return;
        }

        double removedTotal = host.ActualHeight;
        if (removedTotal <= 0.5)
        {
            return;
        }

        FrameworkElement? card = FindTopLevelCommentCard(source, row);
        if (card is null)
        {
            return;
        }

        double cardTop;
        try
        {
            // 用内容坐标系比 VerticalOffset：滚动偏移在 ScrollView 模板里，直接 Transform 到 ScrollView
            // 在不同 WinUI 版本上是否含滚动量并不稳，和 VerticalOffset 同坐标系比较才可靠。
            UIElement relativeTo = CommentScroll.Content as UIElement ?? CommentScroll;
            cardTop = card.TransformToVisual(relativeTo).TransformPoint(new Point(0, 0)).Y;
        }
        catch
        {
            return;
        }

        double startOffset = CommentScroll.VerticalOffset;
        if (startOffset <= 0.5 || cardTop >= startOffset - 0.5)
        {
            return;
        }

        double targetOffset = Math.Max(0, startOffset - removedTotal);
        MfLog.Write($"app: 收起补偿 cardTop={cardTop:F0} host={removedTotal:F0} offset={startOffset:F0} target={targetOffset:F0}");

        // 不要每帧 ScrollTo：逐帧调用会把 ScrollView 钉在目标偏移上，收起结束后还继续抢滚动，
        // 用户就完全滚不动，只有重新展开（宿主恢复）才解套。这里只发一次可被用户手势打断的动画滚动，
        // 让 ScrollView 自己和回复高度动画并行跑。
        CommentScroll.ScrollTo(0, targetOffset,
            new ScrollingScrollOptions(ScrollingAnimationMode.Enabled));
    }

    /// <summary>从按钮往上找这张一级评论卡的根元素（DataContext 是这一行、再往上就换行的最高一层）。</summary>
    private static FrameworkElement? FindTopLevelCommentCard(FrameworkElement source, object row)
    {
        FrameworkElement? card = null;
        DependencyObject? node = source;
        while (node is not null)
        {
            if (node is FrameworkElement element && ReferenceEquals(element.DataContext, row))
            {
                card = element;
            }

            DependencyObject? parent = VisualTreeHelper.GetParent(node);
            if (parent is null)
            {
                break;
            }

            if (parent is FrameworkElement parentElement && !ReferenceEquals(parentElement.DataContext, row))
            {
                break;
            }

            node = parent;
        }

        return card;
    }

    /// <summary>
    /// 接口把回复按时间平铺成一串（三级/更深也在里面），这里按 <c>reply_to_reply_id</c> 还原成树：
    /// 直接回复进一级评论的 <see cref="ViewModels.CommentRowViewModel.Replies"/>，
    /// 已展开的回复把子回复放进自己的 <see cref="ViewModels.CommentReplyRowViewModel.Children"/>，
    /// 界面据此把子卡嵌进父卡。父不在已取回的页里（被翻页截断）→ 当作这一层的根；成环的脏数据靠 visited 兜底。
    /// 只在首次取回/加载更多/置顶重铺时走整棵；单支展开收起走 <see cref="FillReplyChildren"/>。
    /// </summary>
    private void FillReplyRows(ViewModels.CommentRowViewModel row)
    {
        row.Replies.Clear();
        var byId = new Dictionary<string, ReplyItem>(StringComparer.Ordinal);
        foreach (ReplyItem r in row.ReplyItems)
        {
            if (r.Id.Length > 0)
            {
                byId[r.Id] = r;
            }
        }

        var children = new Dictionary<string, List<ReplyItem>>(StringComparer.Ordinal);
        var roots = new List<ReplyItem>();
        foreach (ReplyItem r in row.ReplyItems)
        {
            if (r.ReplyToId.Length > 0 && !string.Equals(r.ReplyToId, r.Id, StringComparison.Ordinal) && byId.ContainsKey(r.ReplyToId))
            {
                if (!children.TryGetValue(r.ReplyToId, out List<ReplyItem>? kids))
                {
                    children[r.ReplyToId] = kids = [];
                }

                kids.Add(r);
            }
            else
            {
                roots.Add(r);
            }
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        void Walk(ReplyItem r, ObservableCollection<ViewModels.CommentReplyRowViewModel>? target)
        {
            if (!visited.Add(r.Id))
            {
                return;
            }

            if (target is null)
            {
                // 父级折叠着：整棵子树只标"已到达"，别让末尾补漏循环把它们当根铺出来
                if (children.TryGetValue(r.Id, out List<ReplyItem>? hidden))
                {
                    foreach (ReplyItem k in hidden)
                    {
                        Walk(k, null);
                    }
                }

                return;
            }

            bool hasChildren = children.TryGetValue(r.Id, out List<ReplyItem>? kids) && kids.Count > 0;
            bool expanded = hasChildren && row.ExpandedReplyIds.Contains(r.Id);
            var vm = CreateReplyRowVm(row, r, hasChildren, expanded, byId);
            target.Add(vm);

            if (hasChildren)
            {
                foreach (ReplyItem k in kids!)
                {
                    Walk(k, expanded ? vm.Children : null);
                }
            }
        }

        foreach (ReplyItem r in roots)
        {
            Walk(r, row.Replies);
        }

        foreach (ReplyItem r in row.ReplyItems)
        {
            Walk(r, row.Replies);   // 成环/父缺失的漏网项：至少铺成根（visited 防重）
        }
    }

    /// <summary>
    /// 只铺/清某一支的子回复。展开收起不再重铺整棵树：整树重铺会把所有回复卡（连同头像）
    /// 重新建一遍，既费布局又看得见头像闪一下。
    /// </summary>
    private void FillReplyChildren(ViewModels.CommentRowViewModel row, ViewModels.CommentReplyRowViewModel parent)
    {
        parent.Children.Clear();

        var byId = new Dictionary<string, ReplyItem>(StringComparer.Ordinal);
        foreach (ReplyItem r in row.ReplyItems)
        {
            if (r.Id.Length > 0)
            {
                byId[r.Id] = r;
            }
        }

        var children = new Dictionary<string, List<ReplyItem>>(StringComparer.Ordinal);
        foreach (ReplyItem r in row.ReplyItems)
        {
            if (r.ReplyToId.Length == 0 || string.Equals(r.ReplyToId, r.Id, StringComparison.Ordinal)
                || !byId.ContainsKey(r.ReplyToId))
            {
                continue;
            }

            if (!children.TryGetValue(r.ReplyToId, out List<ReplyItem>? kids))
            {
                children[r.ReplyToId] = kids = [];
            }

            kids.Add(r);
        }

        var visited = new HashSet<string>(StringComparer.Ordinal) { parent.Id };
        void Walk(ReplyItem r, ObservableCollection<ViewModels.CommentReplyRowViewModel> target)
        {
            if (!visited.Add(r.Id))
            {
                return;
            }

            bool hasChildren = children.TryGetValue(r.Id, out List<ReplyItem>? kids) && kids.Count > 0;
            bool expanded = hasChildren && row.ExpandedReplyIds.Contains(r.Id);
            var vm = CreateReplyRowVm(row, r, hasChildren, expanded, byId);
            target.Add(vm);

            if (hasChildren && expanded)
            {
                foreach (ReplyItem k in kids!)
                {
                    Walk(k, vm.Children);
                }
            }
        }

        if (children.TryGetValue(parent.Id, out List<ReplyItem>? direct))
        {
            foreach (ReplyItem r in direct)
            {
                Walk(r, parent.Children);
            }
        }
    }

    /// <summary>把一条原始回复变成界面行（赞踩状态、回复对象、图片/表情、文本提及都在这一处收口）。</summary>
    private ViewModels.CommentReplyRowViewModel CreateReplyRowVm(
        ViewModels.CommentRowViewModel row,
        ReplyItem r,
        bool hasChildren,
        bool expanded,
        IReadOnlyDictionary<string, ReplyItem> byId)
    {
        string replyTo = string.Empty;
        if (r.ReplyToId.Length > 0 && !string.Equals(r.ReplyToId, r.Id, StringComparison.Ordinal)
            && byId.TryGetValue(r.ReplyToId, out ReplyItem? parent) && parent.Author.Length > 0
            && !r.Text.Contains("@" + parent.Author, StringComparison.Ordinal))
        {
            replyTo = "回复 @" + parent.Author;
        }

        // 重铺前先看本地点过的状态（赞过的回复不能因为展开/收起又变回空心；踩同理）
        bool likedState = r.Liked;
        bool buriedState = r.Buried;
        int diggState = r.Digg;
        if (row.ReplyVoteState.TryGetValue(r.Id, out (bool Liked, bool Buried, int Digg) saved))
        {
            likedState = saved.Liked;
            buriedState = saved.Buried;
            diggState = saved.Digg;
        }
        else if (CommentVoteStore.TryGet(
            Douyin.Feed.MyUid, ItemId ?? string.Empty, r.Id, out CommentVoteRecord localReply))
        {
            // 本会话没点过，但那本跨刷新的本机账记着：服务端不记这族动作，只能信自己
            (likedState, buriedState, diggState) = (localReply.Liked, localReply.Buried, localReply.Digg);
        }

        return new ViewModels.CommentReplyRowViewModel(
            r.Author.Length > 0 ? r.Author : "抖音用户",
            r.Text,
            CommentMeta(r.CreateTime, r.IpLabel),
            r.Id,
            row,
            r.Avatar,
            replyTo,
            hasChildren,
            expanded,
            ToggleReplyRow,
            r.Images,
            r.Sticker,
            LikeReplyRow,
            diggState,
            likedState,
            buriedState,
            ReplyToRow,
            null,
            BuryReplyRow,
            r.Status,
            mine: CommentIsMine(r.AuthorUid),
            badge: r.Badge is null ? null : new CommentBadge(r.Badge.Text, r.Badge.Type),
            delete: DeleteReplyRow,
            authorSecUid: r.AuthorSecUid,
            authorUid: r.AuthorUid,
            mentions: r.Mentions);
    }

    /// <summary>
    /// 回复卡上的"展开回复"/"收起回复"：只动这一支的 Children，不重铺整棵树。
    /// 收起时卡片已经先播完高度动画，这里只把子 VM 摘掉；展开时补上子 VM，卡片自己接着做展开动画。
    /// </summary>
    private void ToggleReplyRow(ViewModels.CommentReplyRowViewModel reply)
    {
        if (_tornDown)
        {
            return;
        }

        ViewModels.CommentRowViewModel row = reply.Owner;
        if (row.ExpandedReplyIds.Remove(reply.Id))
        {
            reply.Children.Clear();
            reply.SetExpanded(false);
            return;
        }

        row.ExpandedReplyIds.Add(reply.Id);
        FillReplyChildren(row, reply);
        reply.SetExpanded(reply.Children.Count > 0);
    }

    /// <summary>
    /// "加载更多回复"：顺着回复游标续一页（20 条），追加进 <see cref="ViewModels.CommentRowViewModel.ReplyItems"/> 后整棵树重铺。
    /// 游标没往前走就当作到底，别让按钮无限点。
    /// </summary>
    private async void OnMoreRepliesClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown || (sender as FrameworkElement)?.DataContext is not ViewModels.CommentRowViewModel row || !row.IsExpanded)
        {
            return;
        }

        string id = ItemId ?? string.Empty;
        if (id.Length == 0 || row.Id.Length == 0 || !_replyMoreLoading.Add(row.Id))
        {
            return;
        }

        long asked = row.ReplyCursor;
        row.SetReplyPage(asked, true, row.ReplyServerTotal, loading: true);
        try
        {
            ReplyPage page = await Task.Run(
                () => Douyin.Feed.CommentRepliesAsync(id, row.Id, asked, 20, CancellationToken.None));
            if (_tornDown || !CommentRows.Contains(row))
            {
                return;
            }

            HashSet<string> known = row.ReplyItems.Select(static r => r.Id).ToHashSet(StringComparer.Ordinal);
            int added = 0;
            foreach (ReplyItem reply in page.Items)
            {
                if (reply.Id.Length > 0 && known.Add(reply.Id))
                {
                    row.ReplyItems.Add(reply);
                    added++;
                }
            }

            FillReplyRows(row);

            // 追加回复时 IsExpanded 一直是 true，绑定不会触发 Expand；手动让宿主按新内容高度做一次揭幕。
            ExpandCollapseHost.AnimateGrowthFor(row);

            bool advanced = page.Cursor > asked;
            bool keepMore = !page.Ok || (page.HasMore && added > 0 && advanced);
            row.SetReplyPage(advanced ? page.Cursor : asked, keepMore, page.Total, loading: false);
            if (added == 0)
            {
                Toast(page.Ok ? "没有更多回复了" : "没取到更多回复，再点一次试试");
            }
        }
        catch (Exception ex)
        {
            row.SetReplyPage(asked, true, row.ReplyServerTotal, loading: false);
            MfLog.Write("app: 取更多回复出错 " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            _replyMoreLoading.Remove(row.Id);
        }
    }

    private void OnCommentSendClick(object sender, RoutedEventArgs e) => _ = SendCommentAsync();

    /// <summary>
    /// 一级评论那颗心：先本地翻转（乐观更新），写接口失败再翻回来。
    /// 官方 digg_type 是四态（1 赞 / 2 取消赞 / 3 踩 / 4 取消踩），这里按当前状态决定发哪一枚。
    /// </summary>
    private void OnCommentLikeClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown || (sender as FrameworkElement)?.DataContext is not ViewModels.CommentRowViewModel row)
        {
            return;
        }

        _ = SendCommentVoteAsync(row, row.Liked ? CommentVote.Unlike : CommentVote.Like);
    }

    /// <summary>一级评论那颗倒拇指：与赞互斥（踩上去官方会把挂着的赞顶掉，本地镜像跟着算）。</summary>
    private void OnCommentBuryClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown || (sender as FrameworkElement)?.DataContext is not ViewModels.CommentRowViewModel row)
        {
            return;
        }

        _ = SendCommentVoteAsync(row, row.Buried ? CommentVote.Undislike : CommentVote.Dislike);
    }

    /// <summary>点折叠提示：只把这一条评论的内容放出来，赞踩状态不动（再点碎心才取消踩）。</summary>
    private void OnCommentFoldClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown || (sender as FrameworkElement)?.DataContext is not ViewModels.CommentRowViewModel row)
        {
            return;
        }

        row.ExpandFold();
    }

    /// <summary>
    /// 评论动作那一发（写）：形状 2026-10-27 改回官方口径——参数全在 query、body 空，
    /// 一级评论 <c>level=1</c>（旧写法把参数塞 body，服务端回 0 却不动账，赞谁都落不了）。
    /// </summary>
    private async Task SendCommentVoteAsync(ViewModels.CommentRowViewModel row, CommentVote vote)
    {
        string id = ItemId ?? string.Empty;
        if (_tornDown || id.Length == 0 || row.Id.Length == 0 || !_commentLikeBusy.Add(row.Id))
        {
            return;
        }

        (bool Liked, bool Buried, int Digg) before = row.VoteState();
        row.ApplyVote(vote);
        try
        {
            (bool ok, string note) = await Task.Run(() => Douyin.Feed.CommentDiggAsync(
                id, row.Id, vote, CommentVoteLevel.FirstLevel, CancellationToken.None));
            if (_tornDown)
            {
                return;
            }

            if (!ok)
            {
                row.RestoreVote(before);
                Toast(note);
            }
            else
            {
                // 服务端这族写一律不落账（官方网页也一样，见 API-MAP），所以本机自己记住：
                // 下次重取列表时按这本账覆盖，用户点过的赞不会一刷新就没。
                (bool nowLiked, bool nowBuried, int nowDigg) = row.VoteState();
                CommentVoteStore.Remember(Douyin.Feed.MyUid, id, row.Id, nowLiked, nowBuried, nowDigg);
            }
        }
        catch (Exception ex)
        {
            row.RestoreVote(before);
            MfLog.Write("app: 评论动作抛了 " + ex.GetType().Name + " · " + ex.Message);
            Toast(VoteFailedNote(vote));
        }
        finally
        {
            _commentLikeBusy.Remove(row.Id);
        }
    }

    /// <summary>动作没成时给人说的话（赞与踩分开，别都写成"点赞"）。</summary>
    private static string VoteFailedNote(CommentVote vote) =>
        vote is CommentVote.Dislike or CommentVote.Undislike ? "点踩没发出去（网络？）" : "点赞失败";

    /// <summary>这条评论是不是当前登录号自己发的。报文没带回作者 uid 时一律按"不是"——宁可少露一颗钮。</summary>
    private bool CommentIsMine(string authorUid) =>
        authorUid.Length > 0 && string.Equals(authorUid, Douyin.Feed.MyUid, StringComparison.Ordinal);

    /// <summary>一级评论行上的"删除"（模板里按 <c>Mine</c> 决定露不露）。</summary>
    private void OnCommentDeleteClick(object sender, RoutedEventArgs e)
    {
        MfLog.Write("app: 点了评论行的删除");
        if (_tornDown || (sender as FrameworkElement)?.DataContext is not ViewModels.CommentRowViewModel row)
        {
            MfLog.Write("app: 删评论钮没接上行（torn=" + _tornDown + " 上下文=" + (sender as FrameworkElement)?.DataContext?.GetType().Name + "）");
            return;
        }

        _ = DeleteCommentAsync(row.Id, null);
    }

    /// <summary>回复卡上的"删除"（ReplyCardControl 把节点抛上来）。</summary>
    private void DeleteReplyRow(ViewModels.CommentReplyRowViewModel reply) => _ = DeleteCommentAsync(reply.Id, reply);

    private string _deleteArmedCid = string.Empty;
    private DateTimeOffset _deleteArmedAt = DateTimeOffset.MinValue;

    /// <summary>
    /// 删除的二次确认——"同一条按两下"。第一下只上弦（并如实提示），10 秒内再按同一条才真删；
    /// 中途按到别条，弦就挪到那一条上（旧那条自动作废）。为什么不用 ContentDialog：见
    /// <see cref="DeleteCommentAsync"/> 里那段实测记录。
    /// </summary>
    private bool TakeDeleteArmed(string cid)
    {
        bool armed = string.Equals(_deleteArmedCid, cid, StringComparison.Ordinal)
            && DateTimeOffset.Now - _deleteArmedAt < TimeSpan.FromSeconds(10);
        _deleteArmedCid = armed ? string.Empty : cid;
        _deleteArmedAt = DateTimeOffset.Now;
        return armed;
    }

    /// <summary>
    /// 删一条评论/回复（写）。删了不可撤，所以先二次确认；删成就地摘掉那一行、把总数扣回去，
    /// 并把本机赞踩账上那行一起抹掉；没删成那一行留着，说清楚服务端怎么回的。
    /// </summary>
    private async Task DeleteCommentAsync(string cid, ViewModels.CommentReplyRowViewModel? reply)
    {
        string id = ItemId ?? string.Empty;
        if (_tornDown || id.Length == 0 || cid.Length == 0)
        {
            return;
        }

        // 二次确认做成"同一条按两下"，不用 ContentDialog：本窗口的登录面板是 ContentDialog，
        // ShowAsync 在里头顶着，第二个 ShowAsync 只会排进那条看不见的队（2026-10-28 实测——
        // 确认框从没露过面，await 既不返回也不抛，日志停在"点了删除"那一行）。
        if (!TakeDeleteArmed(cid))
        {
            Toast("再次点击以确认删除");
            return;
        }

        try
        {
            (bool ok, string note) = await Task.Run(() => Douyin.Feed.CommentDeleteAsync(id, cid, CancellationToken.None));
            if (_tornDown)
            {
                return;
            }

            if (!ok)
            {
                Toast(note.Length > 0 ? note : "这条没删掉");
                return;
            }

            if (reply is null)
            {
                for (int i = 0; i < CommentRows.Count; i++)
                {
                    if (string.Equals(CommentRows[i].Id, cid, StringComparison.Ordinal))
                    {
                        CommentRows.RemoveAt(i);
                        break;
                    }
                }

                // 只有删一级评论才动那个"评论（N）"的总数；删回复动的是那栋楼自己的回复数（ForgetReply 里扣）
                _commentTotal = _commentTotal > 0 ? _commentTotal - 1 : 0;
                ApplyCommentTotal();
            }
            else
            {
                RemoveReplyNode(reply.Owner.Replies, reply);
                reply.Owner.ForgetReply(cid);
            }

            CommentVoteStore.Forget(Douyin.Feed.MyUid, id, cid);
            _commentCache.Drop(id);   // 有评论被删：这条的快照账已经旧了
            Toast("删除成功");
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 删评论抛了 " + ex.GetType().Name + " · " + ex.Message);
            Toast("删评论没成：" + ex.Message);
        }
    }

    /// <summary>在回复树里找到那个节点、从它挂着的集合上摘掉（回复可以嵌到第三层）。</summary>
    private static bool RemoveReplyNode(
        ObservableCollection<ViewModels.CommentReplyRowViewModel> pool,
        ViewModels.CommentReplyRowViewModel node)
    {
        for (int i = 0; i < pool.Count; i++)
        {
            if (ReferenceEquals(pool[i], node))
            {
                pool.RemoveAt(i);
                return true;
            }

            if (RemoveReplyNode(pool[i].Children, node))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>回复那颗心：与一级同一条写链，只是 level 换 3（官方对回复传的就是 3）。</summary>
    private void LikeReplyRow(ViewModels.CommentReplyRowViewModel reply) =>
        _ = SendReplyVoteAsync(reply, reply.Liked ? CommentVote.Unlike : CommentVote.Like);

    /// <summary>回复那颗倒拇指。</summary>
    private void BuryReplyRow(ViewModels.CommentReplyRowViewModel reply) =>
        _ = SendReplyVoteAsync(reply, reply.Buried ? CommentVote.Undislike : CommentVote.Dislike);

    /// <summary>回复的动作发出去并把本地状态压进所属一级评论的缓存（重铺回复树时按它还原）。</summary>
    private async Task SendReplyVoteAsync(ViewModels.CommentReplyRowViewModel reply, CommentVote vote)
    {
        string id = ItemId ?? string.Empty;
        if (_tornDown || id.Length == 0 || reply.Id.Length == 0 || !_commentLikeBusy.Add(reply.Id))
        {
            return;
        }

        (bool Liked, bool Buried, int Digg) before = reply.VoteState();
        reply.ApplyVote(vote);
        reply.Owner.ReplyVoteState[reply.Id] = (reply.Liked, reply.Buried, reply.DiggValue);
        try
        {
            (bool ok, string note) = await Task.Run(() => Douyin.Feed.CommentDiggAsync(
                id, reply.Id, vote, CommentVoteLevel.ReplyLevel, CancellationToken.None));
            if (_tornDown)
            {
                return;
            }

            if (!ok)
            {
                reply.RestoreVote(before);
                reply.Owner.ReplyVoteState[reply.Id] = (reply.Liked, reply.Buried, reply.DiggValue);
                Toast(note);
            }
            else
            {
                // 与一级评论同一本账：服务端不落，本机记住，重取回复树时按它覆盖回来。
                CommentVoteStore.Remember(
                    Douyin.Feed.MyUid, id, reply.Id, reply.Liked, reply.Buried, reply.DiggValue);
            }
        }
        catch (Exception ex)
        {
            reply.RestoreVote(before);
            reply.Owner.ReplyVoteState[reply.Id] = (reply.Liked, reply.Buried, reply.DiggValue);
            MfLog.Write("app: 回复动作抛了 " + ex.GetType().Name + " · " + ex.Message);
            Toast(VoteFailedNote(vote));
        }
        finally
        {
            _commentLikeBusy.Remove(reply.Id);
        }
    }

    /// <summary>
    /// 点一级评论（含置顶的来源评论）的头像或昵称：交给宿主开这个人的主页。
    /// sec_uid 从 <c>comment/list</c> 的 <c>user.sec_uid</c> 一路带下来；真拿不到就如实说，
    /// 别硬开——<c>user/profile/other</c> 只认 sec_user_id，空着去只会落到一个空主页。
    /// </summary>
    private void OnCommentAuthorClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ViewModels.CommentRowViewModel row)
        {
            OpenCommentUser(row.AuthorSecUid, row.Author);
        }
    }

    /// <summary>回复卡上的头像/昵称：卡片逐层传上来，与一级评论汇到同一个出口。</summary>
    private void OnReplyAuthorTapped(object? sender, ViewModels.CommentReplyRowViewModel reply) =>
        OpenCommentUser(reply.AuthorSecUid, reply.Author);

    /// <summary>一级评论正文块挂上"点 @提及"的回调（EmojiText 建链接时只拿得到正文块）。</summary>
    private void OnCommentTextLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is RichTextBlock block)
        {
            EmojiText.SetMentionTapped(block, OpenCommentUser);
        }
    }

    /// <summary>回复卡正文里的 @提及：与头像/昵称走同一个开主页出口。</summary>
    private void OnReplyMentionTapped(object? sender, ReplyCardControl.MentionTappedEventArgs e) =>
        OpenCommentUser(e.SecUid, e.Nickname);

    /// <summary>评论区里"进谁的主页"的唯一出口：空 sec_uid 一律不开。</summary>
    private void OpenCommentUser(string secUid, string nickname)
    {
        if (_tornDown)
        {
            return;
        }

        if (secUid.Length == 0)
        {
            Toast("这条评论没带上作者的 sec_uid，主页开不了");
            return;
        }

        CommentUserOpenRequested?.Invoke(this, new AuthorOpenEventArgs(secUid, nickname));
    }

    // ── 评论区的资料卡（悬停在头像/昵称上满 1 秒弹出；内容与直播聊天那张卡同一份，锚点与卡面按评论区口径）──────────

    /// <summary>
    /// 资料卡开着时的滚轮：就地吃掉，不换台。
    /// 视频页这只滚轮是「换台」手势——没被处理的一路冒到 ForYouPage / FollowingPage 的 HandleWheel；
    /// 卡片开着还顺手切走视频，看起来就是「一悬停弹出卡片，滚一下就换了条」。
    /// 卡面那一层另挂一条（见 <see cref="OnUserCardWheel"/>）：弹层是独立弹出树，事件冒不到这里。
    /// </summary>
    private void OnStageWheelWithUserCard(object sender, PointerRoutedEventArgs e)
    {
        if (_userCard is { IsOpen: true })
        {
            e.Handled = true;
        }
    }

    /// <summary>卡面上的滚轮同样吃掉：卡里没有可滚内容，不拦的话整页会拿它去换台（与音量小窗同一条规矩）。</summary>
    private void OnUserCardWheel(object sender, PointerRoutedEventArgs e) => e.Handled = true;

    /// <summary>
    /// 骨架屏上的滚轮就地吃掉：骨架本身不滚（宿主禁滚），不拦的话这一发会一路冒到舞台 → 宿主页的
    /// HandleWheel，把视频切走——「加载中顺手滚一下就换条」。
    /// 骨架是列表位置上的整块占位、命中是开着的，所以指针压在骨架范围内时滚轮落不到视频那套手势上
    /// （骨架收起后这块命中随 Visibility 一起消失，列表照常滚）。
    /// </summary>
    private void OnSkeletonWheel(object sender, PointerRoutedEventArgs e) => e.Handled = true;

    /// <summary>指针进了一级评论（含置顶的来源评论）的头像或昵称：记下"弹谁、哪一行"，等悬停表到点。</summary>
    private void OnCommentAuthorPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ViewModels.CommentRowViewModel row } anchor)
        {
            QueueUserCard(anchor, row.AuthorSecUid, row.Author, row.Avatar);
        }
    }

    /// <summary>指针离开：起收卡表。移进卡片本身的那一下不算走开（卡片自己会报 PointerInside）。</summary>
    private void OnCommentAuthorPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _userCardOpenTimer.Stop();   // 还没弹就走开了：这一发直接取消（否则"停 990ms 再离开"会闪一下）
        _userCardCloseTimer.Start();
    }

    /// <summary>回复卡上的头像/昵称：卡片把"行 + 真正悬停的那枚元素"一路传上来，与一级评论汇到同一处。</summary>
    private void OnReplyAuthorPointerEntered(object? sender, ReplyCardControl.AuthorHoverEventArgs e) =>
        QueueUserCard(e.Anchor, e.Row.AuthorSecUid, e.Row.Author, e.Row.Avatar);

    private void OnReplyAuthorPointerExited(object? sender, ReplyCardControl.AuthorHoverEventArgs e)
    {
        _userCardOpenTimer.Stop();   // 同上：没弹就走开，这一发取消
        _userCardCloseTimer.Start();
    }

    /// <summary>
    /// 记下"要弹谁、贴在哪儿弹"再等悬停表到点。
    /// 锚点是这一行所属的**一级评论卡**，不是悬停的那枚名字/头像：卡片才相对评论区居中（见 <see cref="UserCardPoint"/>）。
    /// 没有 sec_uid 的行压根不弹——卡片读不到资料就只剩头像和昵称，还不如让它保持安静（点的时候另有提示）。
    /// </summary>
    private void QueueUserCard(FrameworkElement anchor, string secUid, string nickname, ImageSource? avatar)
    {
        if (_tornDown || secUid.Length == 0)
        {
            return;
        }

        _userCardCloseTimer.Stop();

        FrameworkElement card = FindOwnerCommentCard(anchor) ?? anchor;

        if (_userCard is { IsOpen: true } && string.Equals(_userCardSecUid, secUid, StringComparison.Ordinal))
        {
            // 同一个人的另一枚元素（头像 ↔ 昵称）：卡已经开着，换个锚点就行，别再弹一遍
            _userCardCard = card;
            _userCardHovered = anchor;
            return;
        }

        _userCardCard = card;
        _userCardHovered = anchor;
        _userCardSecUid = secUid;
        _userCardName = nickname;
        _userCardAvatar = avatar;
        _userCardOpenTimer.Stop();
        _userCardOpenTimer.Start();
    }

    /// <summary>
    /// 从悬停的头像/昵称往上找这一行所属的那张一级评论卡：
    /// DataContext 是 <see cref="ViewModels.CommentRowViewModel"/> 的最高一层（就是列表里这一行的容器），
    /// 回复卡里往上走会先跨过回复自己的容器，最后仍旧落到同一张一级卡上。
    /// </summary>
    private FrameworkElement? FindOwnerCommentCard(FrameworkElement source)
    {
        FrameworkElement? card = null;
        DependencyObject? node = source;

        for (int depth = 0; depth < 64 && node is not null; depth++)
        {
            if (ReferenceEquals(node, CommentScroll))
            {
                break;   // 已经走出这一行：再往上就不是评论卡了
            }

            if (node is FrameworkElement { DataContext: ViewModels.CommentRowViewModel } element)
            {
                card = element;
            }

            node = VisualTreeHelper.GetParent(node);
        }

        return card;
    }

    /// <summary>
    /// 资料卡的落点（相对锚卡左上角）：X 取卡宽一半 = 评论区中线，弹层水平居中；
    /// Y 跟着真正悬停的那枚头像/昵称走（再上抬 4 留一口气），长楼里悬停楼下的回复时卡片也不会飞到整栋楼的顶上。
    /// </summary>
    private Point UserCardPoint(FrameworkElement card)
    {
        double x = card.ActualWidth / 2;

        double y = 0;
        if (_userCardHovered is { } hovered)
        {
            try
            {
                y = hovered.TransformToVisual(card).TransformPoint(new Point(0, 0)).Y;
            }
            catch (Exception)
            {
                y = 0;   // 还没布局 / 已经在树外：退回卡顶，宁可贴着卡头也别不弹
            }
        }

        return new Point(Math.Max(0, x), Math.Max(0, y - 4));
    }

    /// <summary>
    /// 把资料卡弹在这一行的一级评论卡上：水平居中于评论区，纵向就在悬停的那枚头像/昵称上方（见 <see cref="UserCardPoint"/>）。
    /// 卡面跟「播放页背景板」同一档材质（底子是系统浮层那支磨砂，上面叠当前背景板那一档薄纱），
    /// 内容见 <see cref="UserHoverCard"/>。一上来只有手上现成的（头像、昵称）；抖音号 / IP 属地 / 认证 /
    /// 粉丝·获赞·作品 / 简介要读一发 <c>user/profile/other</c>，读到再填——悬停只是"看一眼"，中间态是一枚小转圈。
    /// Transient 不抢焦点：从悬停发起的浮层走默认那档会被焦点逻辑当场收掉。
    /// </summary>
    private void ShowUserCard()
    {
        if (_tornDown || _userCardCard is not { } anchorCard || _userCardSecUid.Length == 0)
        {
            return;
        }

        // 换到别人身上：上一发还在路上的资料作废（同一时间只留一发）
        _userCardVersion++;
        _userCardCts.Cancel();
        _userCardCts = new CancellationTokenSource();

        string secUid = _userCardSecUid;
        string name = _userCardName;
        var card = new UserHoverCard(name, string.Empty, string.Format(Strings.Get("UserCard_OpenProfile"), name), followStageBackdrop: true);
        card.SetAvatar(_userCardAvatar);

        // 卡面自己吃滚轮：弹层在独立弹出树里，舞台那层（OnStageWheelWithUserCard）收不到
        card.Root.PointerWheelChanged += OnUserCardWheel;

        card.PointerInside += inside =>
        {
            if (inside)
            {
                _userCardCloseTimer.Stop();
            }
            else
            {
                _userCardCloseTimer.Start();
            }
        };
        card.OpenProfileRequested += () =>
        {
            HideUserCard();
            OpenCommentUser(secUid, name);
        };

        if (_userCard is null)
        {
            _userCard = new Flyout { Placement = FlyoutPlacementMode.Top, ShowMode = FlyoutShowMode.Transient };

            // 卡面由内容自己画（见 UserHoverCard.BuildStageSurface）：系统浮层那圈内边距与描边让出来，
            // 否则薄纱/描边会缩在浮层自己的框里，看着像卡里套卡。样式见 App.xaml。
            if (Application.Current.Resources.TryGetValue("UserCardFlyoutPresenterStyle", out object? presenterStyle)
                && presenterStyle is Style style)
            {
                _userCard.FlyoutPresenterStyle = style;
            }

            // 代码造的弹层挂在独立顶层，不跟主窗根元素的运行期主题翻，开一次补一次
            _userCard.Opened += (_, e) => App.ApplyFlyoutTheme(_userCard, e);
        }

        // 已经开在别的头像上：先收再开，才会重新按新的锚点定位
        if (_userCard.IsOpen)
        {
            _userCard.Hide();
        }

        _userCard.Content = card.Root;

        // 锚在整张一级评论卡上、落点取卡宽一半：弹层相对评论区居中（Position 是相对锚点的 DIP）。
        // **ShowMode 必须在 options 里再写一次**：传了 FlyoutShowOptions 就以 options 为准，
        // 不写等于回到 Standard——悬停发起的浮层没有焦点可接，那一套焦点/light-dismiss 会当场把卡收掉
        // （用户实测「打开后又迅速关闭」，与音量条那条同一个坑，见 OnVolumePointerEntered）。
        Point point = UserCardPoint(anchorCard);
        MfLog.Write($"app: 资料卡 落点=({point.X:F0},{point.Y:F0}) 锚宽={anchorCard.ActualWidth:F0} 锚={anchorCard.GetType().Name}");
        _userCard.ShowAt(anchorCard, new FlyoutShowOptions
        {
            Placement = FlyoutPlacementMode.Top,
            Position = point,
            ShowMode = FlyoutShowMode.Transient,
        });

        _ = LoadUserCardProfileAsync(card, secUid);
    }

    /// <summary>
    /// 卡片的资料面：命中缓存立刻填（来回扫同一批人不必反复打接口）；没命中就一边转圈一边读一发。
    /// 卡片收了 / 换了人（代数变了）/ 控件拆了，回来的结果一律丢掉。
    /// </summary>
    private async Task LoadUserCardProfileAsync(UserHoverCard card, string secUid)
    {
        if (UserHoverCardCache.Get(secUid) is { } cached)
        {
            card.ApplyProfile(cached);
            return;
        }

        card.ShowLoading();

        int version = _userCardVersion;
        CancellationToken token = _userCardCts.Token;

        try
        {
            UserProfile profile = await Task.Run(
                () => Douyin.Feed.UserProfileOtherAsync(secUid, token), token);

            UserHoverCardCache.Remember(secUid, profile);

            if (version == _userCardVersion && !_tornDown)
            {
                card.ApplyProfile(profile);
            }
        }
        catch (OperationCanceledException)
        {
            // 卡片收了 / 换人了 / 离场了：正常路径，不必留痕
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 评论卡片资料没读到 " + ex.GetType().Name + " · " + ex.Message);
            if (version == _userCardVersion && !_tornDown)
            {
                card.ShowUnavailable();
            }
        }
    }

    /// <summary>收起资料卡（换人、面板收起、离场都走这一条）：两张表停掉，在路上的资料一并作废。</summary>
    private void HideUserCard()
    {
        _userCardOpenTimer.Stop();
        _userCardCloseTimer.Stop();
        _userCardSecUid = string.Empty;

        // 锚点一起清掉：卡片已经收了，再留着那枚元素只会挂在旧行上
        _userCardCard = null;
        _userCardHovered = null;

        // 卡片一收，还在路上的资料请求与它的结果一起作废
        _userCardVersion++;
        _userCardCts.Cancel();
        _userCardCts = new CancellationTokenSource();

        if (_userCard is { IsOpen: true })
        {
            _userCard.Hide();
        }
    }

    /// <summary>点了一级评论的"回复"：把输入框切到"回复 @作者"，发送时带 reply_id。</summary>
    private void OnCommentReplyClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown || (sender as FrameworkElement)?.DataContext is not ViewModels.CommentRowViewModel row)
        {
            return;
        }

        if (row.Id.Length == 0)
        {
            Toast("这条评论还没拿到 id，回复不了");
            return;
        }

        _replyRootRow = row;
        _replyToReply = null;
        _replyToName = row.Author;
        _replyToText = ReplyPreviewOf(row.Text, row.Images.Count > 0, row.Sticker is not null);
        UpdateReplyHint();
        CommentInput.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
    }

    /// <summary>点了回复卡的"回复"：输入框切到"回复 @这条回复的作者"，发送时 reply_id=楼根 + reply_to_reply_id=这条。</summary>
    private void ReplyToRow(ViewModels.CommentReplyRowViewModel reply)
    {
        if (_tornDown)
        {
            return;
        }

        if (reply.Id.Length == 0)
        {
            Toast("这条回复还没拿到 id，回复不了");
            return;
        }

        _replyRootRow = reply.Owner;
        _replyToReply = reply;
        _replyToName = reply.Author;
        _replyToText = ReplyPreviewOf(reply.Text, reply.Images.Count > 0, reply.Sticker is not null);
        UpdateReplyHint();
        CommentInput.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
    }

    /// <summary>取消回复，回到发一级评论。</summary>
    private void OnCancelReplyClick(object sender, RoutedEventArgs e) => ClearReplyTarget();

    private void ClearReplyTarget()
    {
        _replyRootRow = null;
        _replyToReply = null;
        _replyToName = string.Empty;
        _replyToText = string.Empty;
        UpdateReplyHint();
    }

    private void UpdateReplyHint()
    {
        bool hasTarget = _replyRootRow is not null;
        CommentReplyToPanel.Visibility = hasTarget ? Visibility.Visible : Visibility.Collapsed;
        CommentReplyToName.Text = hasTarget ? $"回复 @{_replyToName}" : string.Empty;
        CommentReplyToText.Text = hasTarget ? _replyToText : string.Empty;
        CommentInput.PlaceholderText = hasTarget ? $"回复 {_replyToName}…" : "发一条评论…";
    }

    private static string ReplyPreviewOf(string text, bool hasImages, bool hasSticker)
    {
        string body = text.Trim();
        if (body.Length > 0)
        {
            return body;
        }

        if (hasSticker)
        {
            return "[表情包]";
        }

        return hasImages ? "[图片]" : "原评论";
    }

    /// <summary>
    /// @ 按钮：先在当前光标/选区落一个裸 "@"，再把绑在输入框上的最近联系人 Flyout 打开。
    /// 面板里的候选人来自官方 <c>familiar/atlist</c>；取不到才退回本页作者。
    /// </summary>
    private async void OnCommentMentionClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown)
        {
            return;
        }

        if (CommentMentionFlyout.IsOpen)
        {
            CommentMentionFlyout.Hide();
            return;
        }

        if (!InsertCommentMentionMarker())
        {
            return;
        }

        await OpenCommentMentionFlyoutAsync();
    }

    /// <summary>
    /// 把 "@" 插到当前选区；返回 false 表示控件这拍不让改正文（已弹提示）。
    /// 插入范围记下来，选人时用同一位点把 "@" 换成 "@昵称 "。
    /// </summary>
    private bool InsertCommentMentionMarker()
    {
        try
        {
            ITextSelection selection = CommentInput.Document.Selection;
            int start = Math.Max(0, selection.StartPosition);
            int end = Math.Max(start, selection.EndPosition);
            // 先把锚点记上：SetText 会同步触发 TextChanged，自动识别那一路见到已有锚点就不再抢着开。
            _mentionInsertStart = start;
            _mentionInsertEnd = start + 1;
            CommentInput.Focus(FocusState.Programmatic);
            ITextRange range = CommentInput.Document.GetRange(start, end);
            range.SetText(TextSetOptions.None, "@");
            int caret = start + 1;
            selection.SetRange(caret, caret);
            _mentionInsertEnd = caret;
            return true;
        }
        catch (Exception ex)
        {
            _mentionInsertStart = -1;
            _mentionInsertEnd = -1;
            MfLog.Write("app: 插入 @ 符号失败 " + ex.GetType().Name + " · " + ex.Message);
            Toast("这个 @ 插不进输入框");
            return false;
        }
    }

    /// <summary>打开 @ 面板并把焦点留在输入框上；最近联系人先摆缓存、再按需刷新。</summary>
    private async Task OpenCommentMentionFlyoutAsync()
    {
        Task recent = ShowRecentCommentMentionUsersAsync();
        CommentMentionFlyout.ShowAt(CommentInput);
        FocusCommentInputAfterMentionFlyout();
        await recent;
    }

    /// <summary>
    /// 键盘自己敲出来的 "@"：光标前一枚就是它，且面板没开，就以这个位置起一个提及。
    /// 按钮插入那一路会先落下锚点，因此这里不会再把同一发 @ 当成用户键入。
    /// </summary>
    private bool TryOpenCommentMentionFromTypedAt()
    {
        if (_tornDown || _emojiInserting || CommentMentionFlyout.IsOpen || _mentionInsertStart >= 0)
        {
            return false;
        }

        CommentInput.Document.GetText(TextGetOptions.None, out string raw);
        int caret = CommentInput.Document.Selection.StartPosition;
        if (caret <= 0 || caret > raw.Length || raw[caret - 1] != '@')
        {
            return false;
        }

        _mentionInsertStart = caret - 1;
        _mentionInsertEnd = caret;
        _ = OpenCommentMentionFlyoutAsync();
        return true;
    }

    private void OnCommentMentionFlyoutOpened(object? sender, object e)
    {
        App.ApplyFlyoutTheme(sender!, e);
        FocusCommentInputAfterMentionFlyout();
    }

    private void OnCommentMentionFlyoutClosed(object? sender, object e)
    {
        StopCommentMentionSearch();
        _mentionLoadGen++;
        _mentionLoadCts?.Cancel();
        _mentionLoadCts = null;
        _mentionUsersLoading = false;
        _mentionInsertStart = -1;
        _mentionInsertEnd = -1;
    }

    private void OnCommentMentionItemClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown || sender is not FrameworkElement { Tag: ViewModels.CommentMentionCandidate candidate })
        {
            return;
        }

        int start = _mentionInsertStart;
        int end = start >= 0 ? CommentMentionTokenEnd(start) : -1;
        if (start < 0 || end < start)
        {
            ITextSelection current = CommentInput.Document.Selection;
            start = Math.Max(0, current.StartPosition);
            end = Math.Max(start, current.EndPosition);
        }

        CommentMentionFlyout.Hide();
        try
        {
            string insert = $"@{candidate.Name} ";
            ITextRange range = CommentInput.Document.GetRange(start, end);
            range.SetText(TextSetOptions.None, insert);
            int caret = start + insert.Length;
            CommentInput.Document.Selection.SetRange(caret, caret);
            _commentMentions.Add(new CommentMentionDraft(
                candidate.Name, candidate.Uid, candidate.SecUid));
            DispatcherQueue.TryEnqueue(() =>
            {
                CommentInput.Document.Selection.SetRange(caret, caret);
                CommentInput.Focus(FocusState.Programmatic);
            });
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 插入 @ 提及失败 " + ex.GetType().Name + " · " + ex.Message);
            Toast("这个 @ 插不进输入框");
        }
        finally
        {
            _mentionInsertStart = -1;
            _mentionInsertEnd = -1;
        }
    }

    /// <summary>
    /// 选中账号时要替换的终点：从 "@" 后一直吃到第一个空白。用户键入的搜索词
    /// 都在这段里，选中账号后不能让它残留在 "@新名字" 后面。
    /// </summary>
    private int CommentMentionTokenEnd(int marker)
    {
        CommentInput.Document.GetText(TextGetOptions.None, out string raw);
        if (marker >= raw.Length || raw[marker] != '@')
        {
            return -1;
        }

        int end = Math.Min(raw.Length, marker + 1);
        while (end < raw.Length
            && !char.IsWhiteSpace(raw[end])
            && raw[end] != '\r'
            && raw[end] != '\n')
        {
            end++;
        }

        return end;
    }

    /// <summary>
    /// 打开 @ 面板后把焦点还给输入框：Flyout 设了 AllowFocusOnInteraction=False，不应自己抢焦点；
    /// 这里再补一次，保证接着敲的字落在 "@" 后面。
    /// </summary>
    private void FocusCommentInputAfterMentionFlyout()
    {
        int marker = _mentionInsertStart;
        int caret = _mentionInsertEnd;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_tornDown)
            {
                return;
            }

            if (marker >= 0 && caret >= 0
                && CommentInput.Document.Selection.StartPosition <= marker)
            {
                CommentInput.Document.Selection.SetRange(caret, caret);
            }

            CommentInput.Focus(FocusState.Programmatic);
        });
    }

    /// <summary>
    /// 输入框每变一次：@ 面板开着时，按光标到 "@" 之间那段实时刷新用户。
    /// 空格表示这段提及已经结束，面板收起；删掉 "@" 或把光标移出这段也一样。
    /// </summary>
    private void UpdateCommentMentionSearchFromInput()
    {
        if (!CommentMentionFlyout.IsOpen || _mentionInsertStart < 0)
        {
            return;
        }

        if (!TryReadCommentMentionQuery(out string query))
        {
            StopCommentMentionSearch();
            CommentMentionFlyout.Hide();
            return;
        }

        if (query.Length == 0)
        {
            _ = ShowRecentCommentMentionUsersAsync();
            return;
        }

        _mentionSearchQuery = query;
        _mentionSearchGen++;
        _mentionSearchCts?.Cancel();
        _mentionLoadGen++;
        _mentionLoadCts?.Cancel();
        CommentMentionTitle.Text = "搜索用户";
        CommentMentionHint.Text = $"正在搜索“{query}”…";
        CommentMentionHint.Visibility = Visibility.Visible;
        CommentMentionEmpty.Visibility = Visibility.Collapsed;
        CommentMentionList.IsHitTestVisible = false;   // 防手快点到上一词的旧结果
        DispatcherQueueTimer timer = EnsureCommentMentionSearchTimer();
        timer.Stop();
        timer.Start();
    }

    private DispatcherQueueTimer EnsureCommentMentionSearchTimer()
    {
        if (_mentionSearchTimer is not null)
        {
            return _mentionSearchTimer;
        }

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(180);
        timer.IsRepeating = false;
        timer.Tick += OnCommentMentionSearchTick;
        _mentionSearchTimer = timer;
        return timer;
    }

    private async void OnCommentMentionSearchTick(DispatcherQueueTimer sender, object args)
    {
        string query = _mentionSearchQuery;
        if (query.Length == 0 || !CommentMentionFlyout.IsOpen)
        {
            return;
        }

        await SearchCommentMentionUsersAsync(query);
    }

    /// <summary>读光标前那段 "@输入词"；返回 false 表示已经不在有效的 @ 输入上下文里。</summary>
    private bool TryReadCommentMentionQuery(out string query)
    {
        query = string.Empty;
        if (_mentionInsertStart < 0)
        {
            return false;
        }

        CommentInput.Document.GetText(TextGetOptions.None, out string raw);
        int marker = _mentionInsertStart;
        if (marker >= raw.Length || raw[marker] != '@')
        {
            return false;
        }

        int caret = CommentInput.Document.Selection.StartPosition;
        if (caret < marker + 1)
        {
            return false;
        }

        int end = Math.Min(caret, raw.Length);
        string segment = EmojiBoxText(raw.Substring(marker + 1, end - marker - 1));
        if (segment.Length == 0)
        {
            return true;
        }

        if (segment.Any(char.IsWhiteSpace))
        {
            return false;
        }

        query = segment.Trim();
        return query.Length > 0;
    }

    private void StopCommentMentionSearch()
    {
        _mentionSearchTimer?.Stop();
        _mentionSearchCts?.Cancel();
        _mentionSearchGen++;
        _mentionSearchQuery = string.Empty;
    }

    /// <summary>
    /// 最近联系人滚到底后续页。搜索结果的接口没有游标，所以只在空搜索词、且当前是
    /// 这条视频的官方最近联系人时触发；ViewChanged 会连着来，靠 _mentionUsersLoading 挡重入。
    /// </summary>
    private void OnCommentMentionScrollChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_tornDown || _mentionUsersLoading || !_mentionUsersHasMore
            || _mentionSearchQuery.Length > 0 || !CommentMentionFlyout.IsOpen
            || _mentionUsersCache.Count == 0
            || !string.Equals(_mentionUsersFor, ItemId ?? string.Empty, StringComparison.Ordinal))
        {
            return;
        }

        double room = CommentMentionScroll.ScrollableHeight
            - CommentMentionScroll.VerticalOffset
            - CommentMentionScroll.ViewportHeight;
        if (room < 40)
        {
            _ = LoadMoreCommentMentionUsersAsync();
        }
    }

    /// <summary>查询为空时回到官方最近联系人；有缓存先摆缓存，同一页新鲜期内不重复打接口。</summary>
    private async Task ShowRecentCommentMentionUsersAsync()
    {
        StopCommentMentionSearch();
        string id = ItemId ?? string.Empty;
        bool cached = _mentionUsersFor.Length > 0 && string.Equals(_mentionUsersFor, id, StringComparison.Ordinal);
        bool fresh = cached && Environment.TickCount64 - _mentionUsersLoadedAtMs < 60_000;
        CommentMentionTitle.Text = "最近联系人";
        if (cached && _mentionUsersCache.Count > 0)
        {
            ShowCommentMentionCandidates(_mentionUsersCache, showHint: false);
        }
        else if (fresh)
        {
            ShowCommentMentionEmpty("最近联系人里还没有可提及的人");
        }
        else
        {
            ShowCommentMentionLoading();
        }

        if (fresh)
        {
            return;
        }

        await LoadCommentMentionUsersAsync(id);
    }

    /// <summary>
    /// 边打边搜：走官方 <c>api/suggest_words</c> 的 at-user 档。请求放线程池；每次键入都会取消上一发，
    /// 回来的结果再按查询词 + 代次 + 面板开合三重对账，旧结果不许盖新面板。
    /// </summary>
    private async Task SearchCommentMentionUsersAsync(string query)
    {
        if (!CommentMentionFlyout.IsOpen
            || !string.Equals(_mentionSearchQuery, query, StringComparison.Ordinal))
        {
            return;
        }

        _mentionSearchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _mentionSearchCts = cts;
        int gen = ++_mentionSearchGen;
        _mentionLoadCts?.Cancel();
        _mentionLoadGen++;

        CommentMentionTitle.Text = "搜索用户";
        CommentMentionHint.Text = $"正在搜索“{query}”…";
        CommentMentionHint.Visibility = Visibility.Visible;
        CommentMentionList.ItemsSource = null;
        CommentMentionList.Visibility = Visibility.Collapsed;
        CommentMentionEmpty.Visibility = Visibility.Collapsed;
        CommentMentionLoading.IsActive = true;
        CommentMentionLoading.Visibility = Visibility.Visible;
        try
        {
            CommentMentionUserPage page = await Task.Run(
                () => Douyin.Feed.CommentMentionSearchAsync(query, 20, cts.Token), cts.Token);
            if (_tornDown || gen != _mentionSearchGen || !CommentMentionFlyout.IsOpen
                || !string.Equals(_mentionSearchQuery, query, StringComparison.Ordinal))
            {
                return;
            }

            CommentMentionTitle.Text = "搜索结果";
            if (!page.Ok)
            {
                ShowCommentMentionEmpty("搜索联系人失败，请稍后再试");
                return;
            }

            IReadOnlyList<ViewModels.CommentMentionCandidate> candidates =
                MentionCandidatesOf(page.Items, Douyin.Feed.MyUid);
            if (candidates.Count == 0)
            {
                ShowCommentMentionEmpty("未搜索到相关用户");
                return;
            }

            ShowCommentMentionCandidates(candidates, showHint: false);
        }
        catch (OperationCanceledException)
        {
            /* 又敲了一个字/面板关了：这一发不再有人要 */
        }
        catch (Exception ex)
        {
            if (_tornDown || gen != _mentionSearchGen || !CommentMentionFlyout.IsOpen
                || !string.Equals(_mentionSearchQuery, query, StringComparison.Ordinal))
            {
                return;
            }

            MfLog.Write("app: 搜索 @ 用户失败 " + ex.GetType().Name + " · " + ex.Message);
            CommentMentionTitle.Text = "搜索结果";
            ShowCommentMentionEmpty("搜索联系人失败，请稍后再试");
        }
        finally
        {
            if (ReferenceEquals(_mentionSearchCts, cts))
            {
                _mentionSearchCts = null;
            }

            cts.Dispose();
        }
    }

    private void ShowCommentMentionLoading()
    {
        _mentionLoadGen++;
        CommentMentionList.ItemsSource = null;
        CommentMentionList.Visibility = Visibility.Collapsed;
        CommentMentionEmpty.Visibility = Visibility.Collapsed;
        CommentMentionHint.Text = "正在加载最近联系人…";
        CommentMentionHint.Visibility = Visibility.Visible;
        CommentMentionLoading.IsActive = true;
        CommentMentionLoading.Visibility = Visibility.Visible;
    }

    private void ShowCommentMentionEmpty(string message)
    {
        CommentMentionList.ItemsSource = null;
        CommentMentionList.Visibility = Visibility.Collapsed;
        CommentMentionLoading.IsActive = false;
        CommentMentionLoading.Visibility = Visibility.Collapsed;
        CommentMentionHint.Visibility = Visibility.Collapsed;
        CommentMentionEmpty.Text = message;
        CommentMentionEmpty.Visibility = Visibility.Visible;
    }

    private void ShowCommentMentionCandidates(
        IReadOnlyList<ViewModels.CommentMentionCandidate> candidates, bool showHint, string hint = "")
    {
        CommentMentionList.ItemsSource = candidates;
        CommentMentionList.Visibility = candidates.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CommentMentionList.IsHitTestVisible = true;
        CommentMentionLoading.IsActive = false;
        CommentMentionLoading.Visibility = Visibility.Collapsed;
        CommentMentionEmpty.Visibility = candidates.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        if (candidates.Count == 0)
        {
            CommentMentionEmpty.Text = "最近联系人里还没有可提及的人";
        }

        CommentMentionHint.Text = hint;
        CommentMentionHint.Visibility = showHint && hint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 官方最近联系人：<c>familiar/atlist/</c> 的 <c>user_list[]</c>。数据与 JSON 解析放线程池，
    /// UI 线程只装候选卡；换条、关面板或重开面板都会让旧回应作废（代次 + 当前 ItemId 双判）。
    /// </summary>
    private async Task LoadCommentMentionUsersAsync(string id)
    {
        _mentionLoadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _mentionLoadCts = cts;
        int gen = ++_mentionLoadGen;
        _mentionUsersLoading = true;
        if (id.Length == 0)
        {
            ShowCommentMentionFallback("这条视频的最近联系人取不到，先显示本页作者");
            _mentionUsersHasMore = false;
            _mentionUsersCursor = 0;
            if (ReferenceEquals(_mentionLoadCts, cts))
            {
                _mentionLoadCts = null;
                _mentionUsersLoading = false;
            }

            cts.Dispose();
            return;
        }

        try
        {
            CommentMentionUserPage page = await Task.Run(
                () => Douyin.Feed.CommentMentionUsersAsync(id, 0, MentionUsersPageSize, cts.Token), cts.Token);
            if (_tornDown || gen != _mentionLoadGen
                || !string.Equals(ItemId ?? string.Empty, id, StringComparison.Ordinal))
            {
                return;
            }

            if (!page.Ok)
            {
                if (_mentionUsersFor.Length > 0
                    && string.Equals(_mentionUsersFor, id, StringComparison.Ordinal)
                    && _mentionUsersCache.Count > 0)
                {
                    ShowCommentMentionCandidates(_mentionUsersCache, showHint: false);
                }
                else
                {
                    ShowCommentMentionFallback("最近联系人没加载出来，先显示本页作者");
                    _mentionUsersHasMore = false;
                    _mentionUsersCursor = 0;
                }

                return;
            }

            IReadOnlyList<ViewModels.CommentMentionCandidate> candidates =
                MentionCandidatesOf(page.Items, Douyin.Feed.MyUid);
            _mentionUsersFor = id;
            _mentionUsersCache.Clear();
            AppendCommentMentionUsers(candidates);
            _mentionUsersCursor = page.Cursor;
            _mentionUsersHasMore = page.HasMore && page.Cursor != 0;
            _mentionUsersLoadedAtMs = Environment.TickCount64;
            if (_mentionUsersCache.Count == 0)
            {
                ShowCommentMentionEmpty("最近联系人里还没有可提及的人");
                return;
            }

            ShowCommentMentionCandidates(_mentionUsersCache, showHint: false);
        }
        catch (OperationCanceledException)
        {
            /* 面板关了/换条/重开：这一发的结果不再有人要 */
        }
        catch (Exception ex)
        {
            if (_tornDown || gen != _mentionLoadGen
                || !string.Equals(ItemId ?? string.Empty, id, StringComparison.Ordinal))
            {
                return;
            }

            MfLog.Write("app: 最近联系人取不到 " + ex.GetType().Name + " · " + ex.Message);
            if (_mentionUsersFor.Length > 0
                && string.Equals(_mentionUsersFor, id, StringComparison.Ordinal)
                && _mentionUsersCache.Count > 0)
            {
                ShowCommentMentionCandidates(_mentionUsersCache, showHint: false);
            }
            else
            {
                ShowCommentMentionFallback("最近联系人没加载出来，先显示本页作者");
            }
        }
        finally
        {
            if (ReferenceEquals(_mentionLoadCts, cts))
            {
                _mentionLoadCts = null;
                _mentionUsersLoading = false;
            }

            cts.Dispose();
        }
    }

    /// <summary>
    /// 顺着最近联系人的 <c>cursor</c> 取下一页并追加，保持当前滚动位置。
    /// 游标没前进就当作到底，避免服务端原样回同一页时无限续页。
    /// </summary>
    private async Task LoadMoreCommentMentionUsersAsync()
    {
        string id = _mentionUsersFor;
        long cursor = _mentionUsersCursor;
        if (_tornDown || _mentionUsersLoading || !_mentionUsersHasMore
            || id.Length == 0 || cursor <= 0
            || _mentionSearchQuery.Length > 0 || !CommentMentionFlyout.IsOpen
            || !string.Equals(ItemId ?? string.Empty, id, StringComparison.Ordinal))
        {
            return;
        }

        _mentionLoadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _mentionLoadCts = cts;
        int gen = ++_mentionLoadGen;
        _mentionUsersLoading = true;
        CommentMentionHint.Text = "正在加载更多…";
        CommentMentionHint.Visibility = Visibility.Visible;
        try
        {
            CommentMentionUserPage page = await Task.Run(
                () => Douyin.Feed.CommentMentionUsersAsync(id, cursor, MentionUsersPageSize, cts.Token),
                cts.Token);
            if (_tornDown || gen != _mentionLoadGen || !CommentMentionFlyout.IsOpen
                || _mentionSearchQuery.Length > 0
                || !string.Equals(ItemId ?? string.Empty, id, StringComparison.Ordinal)
                || !string.Equals(_mentionUsersFor, id, StringComparison.Ordinal))
            {
                return;
            }

            if (!page.Ok)
            {
                CommentMentionHint.Text = "加载更多失败，继续滑动可重试";
                return;
            }

            IReadOnlyList<ViewModels.CommentMentionCandidate> candidates =
                MentionCandidatesOf(page.Items, Douyin.Feed.MyUid);
            AppendCommentMentionUsers(candidates);
            bool advanced = page.Cursor != cursor;
            _mentionUsersCursor = page.Cursor;
            _mentionUsersHasMore = page.HasMore && advanced;
            _mentionUsersLoadedAtMs = Environment.TickCount64;
            CommentMentionList.Visibility = Visibility.Visible;
            CommentMentionEmpty.Visibility = Visibility.Collapsed;
            CommentMentionHint.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            /* 面板关了/换了搜索词/换了视频：这一页结果不再有人要 */
        }
        catch (Exception ex)
        {
            if (_tornDown || gen != _mentionLoadGen || !CommentMentionFlyout.IsOpen
                || _mentionSearchQuery.Length > 0
                || !string.Equals(ItemId ?? string.Empty, id, StringComparison.Ordinal))
            {
                return;
            }

            MfLog.Write("app: @ 最近联系人续页失败 " + ex.GetType().Name + " · " + ex.Message);
            CommentMentionHint.Text = "加载更多失败，继续滑动可重试";
            CommentMentionHint.Visibility = Visibility.Visible;
        }
        finally
        {
            if (ReferenceEquals(_mentionLoadCts, cts))
            {
                _mentionLoadCts = null;
                _mentionUsersLoading = false;
            }

            cts.Dispose();
        }
    }

    private void AppendCommentMentionUsers(
        IReadOnlyList<ViewModels.CommentMentionCandidate> candidates)
    {
        var seen = new HashSet<string>(
            _mentionUsersCache.Select(static c => c.SecUid), StringComparer.Ordinal);
        foreach (ViewModels.CommentMentionCandidate candidate in candidates)
        {
            if (seen.Add(candidate.SecUid))
            {
                _mentionUsersCache.Add(candidate);
            }
        }
    }

    private void ShowCommentMentionFallback(string hint)
    {
        IReadOnlyList<ViewModels.CommentMentionCandidate> candidates = LocalMentionCandidates();
        if (candidates.Count > 0)
        {
            ShowCommentMentionCandidates(candidates, showHint: true, hint);
        }
        else
        {
            ShowCommentMentionEmpty("最近联系人没加载出来，这条视频也还没有可提及的作者");
        }
    }

    private static IReadOnlyList<ViewModels.CommentMentionCandidate> MentionCandidatesOf(
        IReadOnlyList<CommentMentionUser> users, string me)
    {
        var list = new List<ViewModels.CommentMentionCandidate>(users.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (CommentMentionUser user in users)
        {
            string remark = user.RemarkName.Trim();
            string name = remark.Length > 0 ? remark : user.Nickname.Trim();
            if (name.Length == 0 || user.Uid.Length == 0 || user.SecUid.Length == 0
                || (me.Length > 0 && string.Equals(user.Uid, me, StringComparison.Ordinal))
                || !seen.Add(user.SecUid))
            {
                continue;
            }

            string meta = user.Label.Trim();
            if (meta.Length == 0)
            {
                meta = remark.Length > 0 ? "备注名" : "最近联系人";
            }

            list.Add(new ViewModels.CommentMentionCandidate(
                name, user.Uid, user.SecUid,
                MentionAvatarOf(user.AvatarUrl), meta));
        }

        return list;
    }

    /// <summary>
    /// suggest_words 的 rich_sug_avatar_uri 有时不是可直接打开的绝对地址；不是 http(s) 就退回首字头像，
    /// 别让 <see cref="BitmapImage"/> 在 UI 线程上抛 Uri 格式异常。
    /// </summary>
    private static ImageSource? MentionAvatarOf(string url)
    {
        string value = url.Trim();
        if (value.StartsWith("//", StringComparison.Ordinal))
        {
            value = "https:" + value;
        }

        return value.Length > 0
            && Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? ViewModels.CommentRowViewModel.AvatarFrom(value)
            : null;
    }

    /// <summary>
    /// 官方最近联系人取不到时的兜底：视频作者 + 一级评论作者 + 已展开回复的作者。
    /// </summary>
    private IReadOnlyList<ViewModels.CommentMentionCandidate> LocalMentionCandidates()
    {
        var list = new List<ViewModels.CommentMentionCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string me = Douyin.Feed.MyUid;

        void Add(string name, string uid, string secUid, ImageSource? avatar, string meta)
        {
            name = name.Trim();
            if (name.Length == 0 || uid.Length == 0 || secUid.Length == 0
                || (me.Length > 0 && string.Equals(uid, me, StringComparison.Ordinal))
                || !seen.Add(secUid))
            {
                return;
            }

            list.Add(new ViewModels.CommentMentionCandidate(name, uid, secUid, avatar, meta));
        }

        void AddReplies(IEnumerable<ViewModels.CommentReplyRowViewModel> replies)
        {
            foreach (ViewModels.CommentReplyRowViewModel reply in replies)
            {
                Add(reply.Author, reply.AuthorUid, reply.AuthorSecUid, reply.Avatar, "评论者");
                AddReplies(reply.Children);
            }
        }

        if (_replyToReply is { } target)
        {
            Add(target.Author, target.AuthorUid, target.AuthorSecUid, target.Avatar, "正在回复");
        }

        if (_replyRootRow is { } root)
        {
            Add(root.Author, root.AuthorUid, root.AuthorSecUid, root.Avatar, "正在回复");
        }

        Add(
            Author ?? string.Empty,
            AuthorId ?? string.Empty,
            AuthorSecUid ?? string.Empty,
            ViewModels.CommentRowViewModel.AvatarFrom(Avatar ?? string.Empty),
            "视频作者");

        foreach (ViewModels.CommentRowViewModel row in CommentRows)
        {
            Add(row.Author, row.AuthorUid, row.AuthorSecUid, row.Avatar, "评论者");
            AddReplies(row.Replies);
        }

        return list;
    }

    /// <summary>
    /// 把本框里选过的 @ 人按最终发送正文重新定位。正文可能经过表情码替换与 Trim，
    /// 所以不在插入时记下标，而是在发送这一刻按 "@昵称" 顺序找回位置。
    /// </summary>
    private IReadOnlyList<CommentMentionItem> CommentMentionsOf(string text)
    {
        if (_commentMentions.Count == 0 || text.Length == 0)
        {
            return [];
        }

        var list = new List<CommentMentionItem>(_commentMentions.Count);
        var used = new HashSet<int>();
        foreach (CommentMentionDraft draft in _commentMentions)
        {
            string needle = "@" + draft.Name;
            int start = text.IndexOf(needle, StringComparison.Ordinal);
            while (start >= 0)
            {
                int end = start + needle.Length;
                if (!used.Contains(start) && (end == text.Length || !IsNameChar(text[end])))
                {
                    used.Add(start);
                    list.Add(new CommentMentionItem(start, end, draft.SecUid, draft.Uid));
                    break;
                }

                start = text.IndexOf(needle, start + 1, StringComparison.Ordinal);
            }
        }

        list.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        return list;
    }

    /// <summary>点了评论里的图片/表情包（一级卡上的按钮）：按原图地址弹大图。</summary>
    private void OnCommentImageClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string url } && url.Length > 0)
        {
            ShowCommentImage(url);
        }
    }

    /// <summary>回复卡（<see cref="ReplyCardControl"/>）里的图：卡片把原图地址抛上来。</summary>
    private void OnCommentImageTapped(object? sender, string url) => ShowCommentImage(url);

    /// <summary>弹大图：原图可能是几 MB 的长截图，这里才真正去取（缩略图早就画在卡里了）。</summary>
    private void ShowCommentImage(string url)
    {
        if (_tornDown || url.Length == 0)
        {
            return;
        }

        CommentImageViewerImage.Source = new BitmapImage(new Uri(url));
        CommentImageViewer.Visibility = Visibility.Visible;
    }

    /// <summary>点任意处/右上 × 关掉大图；顺手把位图放开（几百 KB 到几 MB，不必端着）。</summary>
    private void OnCommentImageViewerTapped(object sender, TappedRoutedEventArgs e) => HideCommentImage();

    private void OnCommentImageViewerCloseClick(object sender, RoutedEventArgs e) => HideCommentImage();

    private void HideCommentImage()
    {
        CommentImageViewer.Visibility = Visibility.Collapsed;
        CommentImageViewerImage.Source = null;
    }

    /// <summary>
    /// 正文一变就扫一遍有没有<b>外来</b>内联图元（拖到框上、粘富文本都可能带进来）。逐字敲键盘那一趟
    /// 只是读一次文本查一个字符，不贵；自己 SetText 引起的那一回由 _sweepingInlineImages 挡住，
    /// 自己插表情那一拍由 <see cref="_emojiInserting"/> 挡住（图与标签分两下落地，中途那一次读到的是半成品）。
    /// </summary>
    private void OnCommentInputTextChanged(object sender, RoutedEventArgs e)
    {
        if (_emojiInserting)
        {
            return;   // 表情正在插：图已经进来了、标签还没跟上，这时候扫就是把刚插的表情当外来图抹掉
        }

        if (_commentMentions.Count > 0)
        {
            string current = CommentBoxText();
            _commentMentions.RemoveAll(
                m => current.IndexOf("@" + m.Name, StringComparison.Ordinal) < 0);
        }

        if (!TryOpenCommentMentionFromTypedAt())
        {
            UpdateCommentMentionSearchFromInput();
        }

        _ = SweepInlineImagesAsync();
    }

    /// <summary>Enter 直接发：单行输入框里 Enter 没有别的含义。</summary>
    private void OnCommentInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && CommentMentionFlyout.IsOpen)
        {
            e.Handled = true;
            CommentMentionFlyout.Hide();
            return;
        }

        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            _ = SendCommentAsync();
        }
    }

    /// <summary>
    /// 一次退格删掉一枚表情（弹幕框与评论框共用这一手）。图（U+FFFC）与紧跟它右边那枚 1px 透明标签
    /// 是两枚字符，控件自己只会先吃掉看不见的那枚——第一下画面一动不动，看着像按键没反应。
    /// 这里只把两枚一起圈进选区、不拦事件，删交给控件走它最拿手的"选中一段再退格"：
    /// 不能自己删，SetText("") 盖不住对象字符（InsertEmojiAsync 里实测过，标签当初就是这么落到图左边的）。
    /// 挂 PreviewKeyDown：退格归控件处理，冒泡那一路轮不到实例处理器（与多行框拦 Enter 同理）。
    /// </summary>
    private void OnEmojiBoxPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Back || sender is not RichEditBox box)
        {
            return;
        }

        var selection = box.Document.Selection;
        int caret = selection.StartPosition;
        if (caret != selection.EndPosition || caret < 2)
        {
            return;   // 用户已经在选字／光标前凑不齐"图＋标签"这一对，别插手
        }

        var before = box.Document.GetRange(caret - 1, caret);
        before.GetText(TextGetOptions.None, out string head);
        if (EmojiCatalog.CodeAt(head.Length > 0 ? head[0] - EmojiTagBase : -1).Length == 0)
        {
            return;   // 左边不是表情标签：普通退格
        }

        selection.SetRange(caret - 2, caret);
    }

    /// <summary>
    /// 发评论：走 comment/publish 写链。发成功把这条插到列表头上（最新在前），不重取第一页。
    /// 回执绿只说明"这一发被接受了"——真正的到位以这条出现在服务端列表里为准；
    /// 所以状态行只如实写"发出去了"，等下次重开面板重取时对账。
    /// </summary>
    private async Task SendCommentAsync()
    {
        if (_tornDown || _commentSending)
        {
            return;
        }

        string id = ItemId ?? string.Empty;
        string rawText = CommentBoxText();
        // 正文原样发（不 Trim）：@ 提及那一路的 end 是按"@昵称"算的，网页版插入 "@昵称 " 带尾空格才发，
        // 端上校验 text_extra 区间要求 end < text.Length——Trim 掉尾空格会让 end==长度而被边缘层 403（2026-11-24 实证）。
        string text = rawText;
        string check = rawText.Trim();
        IReadOnlyList<CommentMentionItem> mentions = CommentMentionsOf(text);

        // 待发的那枚（图或表情包）：三条入口都把它放到 CommentPendingCard 上，发送这一拍才取走。
        byte[]? pendingBytes = _commentPendingBytes;
        ImSticker? pendingSticker = _commentPendingSticker;

        if (id.Length == 0)
        {
            Toast("这条还没拿到 id，评论发不了");
            return;
        }

        if (check.Length == 0 && pendingBytes is null && pendingSticker is null)
        {
            return;
        }

        if (check.Length > 200)
        {
            Toast("评论最多 200 字");
            return;
        }

        if (NoAccount)
        {
            Toast("登录之后才能发表评论");
            return;
        }

        string replyId = _replyRootRow?.Id ?? string.Empty;
        string replyToId = _replyToReply?.Id ?? string.Empty;

        _commentSending = true;
        CommentSendButton.IsEnabled = false;
        try
        {
            // 带图先走 ImageX 三跳换资源号（这一发不往账号上落东西，纯传图）。
            // 传不上去不再只弹一句就走（2026-10-28）：先自己退一档重编码再撞一次（太大/格式不对吃这一招），
            // 仍不成就把出路摆出来——话说明白并把「只发文字」上弦，10 秒内再点一次发送就只发文字。
            CommentDraftImage? draft = null;
            if (pendingBytes is not null)
            {
                SetCommentStatus("图片上传中…");
                (draft, string unote) = await UploadCommentImageWithFallbackAsync(pendingBytes, _commentPendingName);
                if (draft is null)
                {
                    SetCommentStatus(string.Empty);
                    if (!AskImageUploadFailed(unote, text.Length > 0))
                    {
                        return;     // 先不发：图和字都原地留着
                    }

                    draft = null;   // 只发文字：这一发不带资源号，正文照发（成功后照旧清待发条）
                }
            }

            // 正文照输入框里打的字带（网页版也是把框里的内容原样发），贴纸/图只是往同一发里追加那组参数。
            // 快照本次参数：若服务端要求短信验证，弹窗验证通过后用它原样重发（draft 此时已就绪）。
            _verifyRetry = new CommentVerifyRetry(id, text, replyId, replyToId, draft, pendingSticker, mentions);

            (bool ok, string cid, string note) = await Task.Run(
                () => Douyin.Feed.CommentPublishAsync(id, text,
                    CancellationToken.None, replyId, replyToId, draft, pendingSticker, mentions));
            if (_tornDown)
            {
                return;
            }

            if (ok)
            {
                // 热力图的“评论”那格：发出去一条记一条（带图/贴纸的同一发也算）。
                UsageStore.AddComment();
                _commentMentions.Clear();
                CommentInput.Document.SetText(TextSetOptions.None, string.Empty);
                ClearCommentPending();
                if (draft is not null || pendingSticker is not null)
                {
                    // 带图/带贴纸这条不本地插：评论列表回来的那枚地址才是画得出来的图，
                    // 直接重取第一页与服务端对账（网页版发完也是重取列表）。
                    // cid 要塞进 insert_ids——综合排序只给到前 200 条，刚发那枚不带它就翻不到（2026-10-27 活会话实录：
                    // 图片评论掉在第 10 页、表情包评论根本不在窗内，带上 insert_ids 才回到第一页）。
                    _commentCursor = 0;
                    await LoadCommentsAsync(true, cid);
                }
                else
                {
                    InsertCommentLocally(text, cid, mentions);
                    if (_commentTotal >= 0)
                    {
                        _commentTotal++;
                        ApplyCommentTotal();
                    }
                }

                _commentFor = id;
                _commentCache.Drop(id);   // 文本评论本地插入：这条的快照账已经旧了
                SetCommentStatus(string.Empty);
            }

            Toast(note);
        }
        finally
        {
            CommentSendButton.IsEnabled = true;
            _commentSending = false;
        }
    }

    /// <summary>评论触发身份验证：封送回 UI 线程弹六格验证窗，通过后用快照原样重发。</summary>
    private void OnCommentVerifyRequired(string decisionHeader)
    {
        _ui.TryEnqueue(async () =>
        {
            // 无快照（不是本页刚发的那条）或已有一张验证窗在开：不重复弹，避免死循环
            CommentVerifyRetry? retry = _verifyRetry;
            if (retry is null || _verifyDialogOpen || XamlRoot is null)
            {
                return;
            }

            _verifyDialogOpen = true;
            _verifyRetry = null;    // 消费掉：重发那发若又被要求验证，不再弹窗
            try
            {
                var dialog = new CommentVerifyDialog(Douyin.Feed.CommentVerify, decisionHeader)
                {
                    XamlRoot = XamlRoot,
                };
                await dialog.ShowAsync();
                if (!dialog.Verified)
                {
                    Toast("身份验证没完成，评论还没发出去");
                    return;
                }

                await RetryCommentAfterVerifyAsync(retry);
            }
            catch (Exception ex)
            {
                Toast("评论验证失败：" + ex.Message);
            }
            finally
            {
                _verifyDialogOpen = false;
            }
        });
    }

    /// <summary>验证通过后原样重发那条评论，并按有无图/贴纸走与首次相同的本地落地。</summary>
    private async Task RetryCommentAfterVerifyAsync(CommentVerifyRetry retry)
    {
        SetCommentStatus("验证通过，正在重新发布…");
        (bool ok, string cid, string note) = await Task.Run(() =>
            Douyin.Feed.CommentPublishAsync(retry.Id, retry.Text, CancellationToken.None,
                retry.ReplyId, retry.ReplyToId, retry.Image, retry.Sticker, retry.Mentions));
        if (_tornDown)
        {
            return;
        }

        SetCommentStatus(string.Empty);
        if (!ok)
        {
            Toast(note);
            return;
        }

        // 验证通过后重发的这一条：第一次那发被拦下了没记，记在这里。
        UsageStore.AddComment();
        _commentMentions.Clear();
        CommentInput.Document.SetText(TextSetOptions.None, string.Empty);
        ClearCommentPending();
        if (retry.Image is not null || retry.Sticker is not null)
        {
            _commentCursor = 0;
            await LoadCommentsAsync(true, cid);
        }
        else
        {
            InsertCommentLocally(retry.Text, cid, retry.Mentions);
            if (_commentTotal >= 0)
            {
                _commentTotal++;
                ApplyCommentTotal();
            }
        }

        _commentFor = retry.Id;
        _commentCache.Drop(retry.Id);
        Toast(note);
    }

    /// <summary>
    /// 发成功后本地先插一条：一级评论插到列表头；回复插到对应一级评论的 Replies 头（未展开则展开）。
    /// 这样用户点了"回复"后立刻能在目标楼层看到自己刚发的那条。
    /// ⚠ 两档都必须把回执里的 <paramref name="cid"/> 带进行对象的 <c>Id</c>：那颗心与"回复"都按 cid 发写请求，
    /// 空 id 的行点上去直接 return——这就是"自己刚发的评论点不动赞"的根因（2026-10-27）。
    /// </summary>
    private void InsertCommentLocally(string text, string cid, IReadOnlyList<CommentMentionItem> mentions)
    {
        string meta = "刚发的";
        if (_replyRootRow is null)
        {
            var mine = new ViewModels.CommentRowViewModel(
                "我", text, meta, id: cid, mine: true, authorSecUid: Douyin.Feed.MySecUid,
                authorUid: Douyin.Feed.MyUid, mentions: mentions);
            CommentRows.Insert(0, mine);
            AnimateCommentFill([mine]);
            return;
        }

        ViewModels.CommentRowViewModel root = _replyRootRow;
        string replyToLabel = _replyToReply is null
            ? (root.Author.Length > 0 ? $"回复 @{root.Author}" : string.Empty)
            : (_replyToName.Length > 0 ? $"回复 @{_replyToName}" : string.Empty);

        var vm = new ViewModels.CommentReplyRowViewModel(
            "我", text, meta, cid, root,
            avatarUrl: "",
            replyTo: replyToLabel,
            hasChildren: false,
            isExpanded: false,
            toggle: ToggleReplyRow,
            images: null,
            sticker: null,
            like: LikeReplyRow,
            digg: 0,
            liked: false,
            buried: false,
            reply: ReplyToRow,
            bury: BuryReplyRow,
            mine: true,
            delete: DeleteReplyRow,
            authorSecUid: Douyin.Feed.MySecUid,
            authorUid: Douyin.Feed.MyUid,
            mentions: mentions);

        root.IncrementReplyTotal();
        if (!root.IsExpanded)
        {
            root.CompleteRepliesLoad();
        }

        root.Replies.Insert(0, vm);
        ClearReplyTarget();
    }

    // ── 评论带图 / 带表情包（2026-10-27）──────────────────────────────────
    // 三条发图入口照私信那一套走：命令钮开选择器、Ctrl+V、拖进来——都汇到输入框上方那枚待发图卡。
    // 表情包用的是同一组官方资源链（最近 / 收藏 / 热门 / 搜索——私信面板那四页就是这条链），点一枚也落进那枚卡。
    // 形状侧：图先走 ImageX 三跳换回资源号（见 NativeFeed.CommentUpload.cs），正文按网页版拼 image_* 四枚；
    // 表情包不传任何东西，正文拼 sticker_* 七枚，且带贴纸时 text 留空（网页版亦然）。
    // 网页版一条评论只带一张图，这里跟着它走：已经有一枚待发时，再选就顶掉它。

    // 发图钮的文件筛选（2026-11-22 用户指定）：png / webp / jpeg / pjpeg / bmp / jpg。
    // 拖拽与剪贴板文件也共用这张表；BMP 会在待发条那一步转成 JPEG（comment/publish 不认 BMP）。
    private static readonly string[] CommentImageExt = [".png", ".webp", ".jpeg", ".pjpeg", ".bmp", ".jpg"];
    private const string CommentImageExtLabel = "png / webp / jpeg / pjpeg / bmp / jpg";

    private byte[]? _commentPendingBytes;
    private string _commentPendingName = string.Empty;
    private ImSticker? _commentPendingSticker;

    private static bool CommentIsImageName(string name) =>
        CommentImageExt.Any(ext => name.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

    private async void OnCommentImagePickClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            // WinUI 3 桌面：不把本窗口的 hwnd 递给选择器，PickSingleFileAsync 直接抛 COMException。
            InitializeWithWindow.Initialize(picker,
                Microsoft.UI.Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId));
            foreach (string ext in CommentImageExt)
            {
                picker.FileTypeFilter.Add(ext);
            }

            Windows.Storage.StorageFile? file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            await StageCommentImageAsync(await CommentReadFileBytesAsync(file), file.Name);
        }
        catch (Exception ex)
        {
            Toast("选图失败：" + ex.Message);
        }
    }

    private void OnCommentPendingRemoveClick(object sender, RoutedEventArgs e) => ClearCommentPending();

    private void OnCommentComposerDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = CommentDropAccepts(e.DataView)
            ? Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy
            : Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
    }

    private async void OnCommentComposerDrop(object sender, DragEventArgs e)
        => await StageFromDataViewAsync(e.DataView);

    /// <summary>
    /// 输入框自己也要接拖放：RichEditBox 默认会把拖进来的图片文件**吃进正文**当内联图，
    /// 而官方一条评论最多一张外挂图、正文里根本不该有图。这里先它一步把图拦到待发条上。
    /// </summary>
    private void OnCommentInputDragOver(object sender, DragEventArgs e)
    {
        OnCommentComposerDragOver(sender, e);
        e.Handled = true;
    }

    private async void OnCommentInputDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        await StageFromDataViewAsync(e.DataView);
    }

    /// <summary>这堆数据里有没有能直接发的图片文件（按文件名后缀判，与待发条同一口径）。</summary>
    private bool CommentDropAccepts(Windows.ApplicationModel.DataTransfer.DataPackageView view)
    {
        try
        {
            return _commentPendingBytes is null
                && view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)
                && view.Properties.TryGetValue("FileName", out object? name)
                && name is string text && CommentIsImageName(text);
        }
        catch
        {
            return false;
        }
    }

    private async Task StageFromDataViewAsync(Windows.ApplicationModel.DataTransfer.DataPackageView view)
    {
        try
        {
            if (!view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            {
                Toast($"拖进来的不是能发的图片（收 {CommentImageExtLabel}）");
                return;
            }

            IReadOnlyList<Windows.Storage.IStorageItem> items = await view.GetStorageItemsAsync();
            foreach (Windows.Storage.IStorageItem item in items)
            {
                if (item is Windows.Storage.StorageFile file && CommentIsImageName(file.Name))
                {
                    await StageCommentImageAsync(await CommentReadFileBytesAsync(file), file.Name);
                    return;
                }
            }

            Toast($"拖进来的不是能发的图片（收 {CommentImageExtLabel}）");
        }
        catch (Exception ex)
        {
            Toast("拖放失败：" + ex.Message);
        }
    }

    /// <summary>Ctrl+V：剪贴板里是图片就先上待发条，纯文字仍交给输入框自己粘（照私信那格的判法）。</summary>
    private void OnCommentInputPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // 这一格两个口径共用一条 PreviewKeyDown：XAML 里同一枚属性不许赋值两遍（WMC0035），
        // 所以退格删表情那一手由这里转给 DanmakuInput 也在用的 <see cref="OnEmojiBoxPreviewKeyDown"/>。
        // 两不相犯：它只认 Back，这一手只认 Ctrl+V。
        OnEmojiBoxPreviewKeyDown(sender, e);

        if (e.Key != Windows.System.VirtualKey.V
            || !Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            return;
        }

        if (!CommentClipboardCarriesImage())
        {
            return;
        }

        e.Handled = true;
        _ = StageFromClipboardAsync();
    }

    private static bool CommentClipboardCarriesImage()
    {
        try
        {
            Windows.ApplicationModel.DataTransfer.DataPackageView view =
                Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();

            // 只按格式与文件名提示判，不在 UI 线程上等异步取项（私信那格也是这个口径）。
            if (view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Bitmap))
            {
                return true;
            }

            return view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)
                && view.Properties.TryGetValue("FileName", out object? name)
                && name is string text && CommentIsImageName(text);
        }
        catch
        {
            return false;
        }
    }

    private bool _sweepingInlineImages;

    /// <summary>正在往框里插表情（图先落、标签后落）。这一拍评论框那道外来图扫描别插手，
    /// 否则半成品那一次会把刚插进去的表情当外来图抹掉。</summary>
    private bool _emojiInserting;

    /// <summary>
    /// 内联图兜底（2026-10-28）。先记一句踩过的坑：WinUI 3 这份 <c>ITextRange</c> **没有** <c>GetSpecial</c>
    /// （实测元数据里没有这枚，UWP 才有），所以"已经被吃进正文的图元"取不回本体。
    /// 于是这一路改成两件事——**别让它进正文**，以及**进来了绝不带着它发**：
    ///   · 拖图到框上：框自己的 Drop 先接住，走发图钮那条外挂图通道（<see cref="OnCommentInputDrop"/>）；
    ///   · 粘富文本带图：先抠剪贴板 HTML 里那枚 img，拿到字节就同样外挂（<see cref="StageClipboardHtmlImageAsync"/>）；
    ///   · 还漏进来（Word 那种只给 RTF 图的）：把正文里的对象占位符 U+FFFC 扫掉并如实说一句。
    /// <b>自己插的官方表情不算漏进来的图</b>：表情在框里就是一张真内联图（图 + 紧跟右边那枚 1px 透明标签，
    /// 见 <see cref="InsertEmojiAsync"/>）。这一路早先按"看见 U+FFFC 就剔"办，把刚插进去的表情当场抹掉——
    /// 屏上就是"点了表情、框里没东西"。私信那格压根不在 TextChanged 上扫图，只在外来图落地时整篇写回；
    /// 这里按同一口径改成"只剔没人认领的那几枚"。
    /// </summary>
    private async Task SweepInlineImagesAsync()
    {
        if (_tornDown || _sweepingInlineImages)
        {
            return;
        }

        _sweepingInlineImages = true;
        try
        {
            CommentInput.Document.GetText(TextGetOptions.None, out string raw);
            if (raw.Length == 0 || raw.IndexOf('\uFFFC') < 0)
            {
                return;     // 正文里没有对象占位符——绝大多数这一拍就走
            }

            string kept = DropForeignInlineImages(raw);
            if (kept.Length == raw.Length)
            {
                return;     // 框里每一张图都是自己的表情：正文一个字都不动
            }

            // 外来图元已经进来了。先趁剪贴板还热着，从那段 HTML 里把图捞出来挂上待发条——
            // 这一步成了就是用户要的"框里检测到图 → 转成外挂图"。
            bool staged = await StageClipboardHtmlImageAsync();

            // 只剔外来那几枚占位符，其余原样写回；RichEditBox 末尾总挂一个段落符，写回前剪掉。
            // 整篇 SetText 会把表情图压成普通占位字符（标签照旧在，发送正文照旧带 [码]）——
            // 与私信那格同一笔代价，只有"这一轮粘进了外来图"才付。
            CommentInput.Document.SetText(TextSetOptions.None, kept.TrimEnd('\r', '\n'));

            Toast(staged
                ? "输入框里的图已挪到待发图（官方一条最多一张）"
                : "输入框里那张图不能直接发，已从正文里去掉——发图请用旁边那枚图片钮");
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 扫输入框里的图元没成功 " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            _sweepingInlineImages = false;
        }
    }

    /// <summary>剔掉"不是自己表情"的内联图占位符，其余原样留下。
    /// 认领的凭据是紧跟在图右边那枚表情标签——<see cref="InsertEmojiAsync"/> 落的正是"图 + 标签"这一对，
    /// 外来图（拖进来/粘富文本带进来的）右边跟的是普通文字或段落符。</summary>
    private static string DropForeignInlineImages(string raw)
    {
        var kept = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '\uFFFC'
                && (i + 1 >= raw.Length || EmojiCatalog.CodeAt(raw[i + 1] - EmojiTagBase).Length == 0))
            {
                continue;
            }

            kept.Append(c);
        }

        return kept.ToString();
    }

    /// <summary>
    /// 从剪贴板那段 HTML 里把图抠出来挂上待发条：data: 就地解 base64，file: 读本地文件，
    /// http(s) 走 <see cref="EmojiImage"/> 那条现成的"下载并转 PNG"链（浏览器"复制图片"给的就是这种）。
    /// 成则回 true；抠不到、下不动一律回 false，让调用方只把占位符剔掉。
    /// </summary>
    private async Task<bool> StageClipboardHtmlImageAsync()
    {
        try
        {
            string html = await Windows.ApplicationModel.DataTransfer.Clipboard.GetContent().GetHtmlFormatAsync();
            string src = CommentFirstImageSrc(html);
            if (src.Length == 0)
            {
                return false;
            }

            byte[]? bytes = null;
            if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                int comma = src.IndexOf(',');
                if (comma > 0 && src[..comma].Contains("base64", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        bytes = Convert.FromBase64String(src[(comma + 1)..]);
                    }
                    catch (FormatException)
                    {
                        bytes = null;
                    }
                }
            }
            else if (src.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(src, UriKind.Absolute, out Uri? fileUri) && fileUri.IsFile
                && File.Exists(fileUri.LocalPath))
            {
                bytes = await File.ReadAllBytesAsync(fileUri.LocalPath);
            }
            else if (src.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                bytes = await EmojiImage.LoadPngAsync(src);
            }

            if (bytes is null || bytes.Length == 0)
            {
                return false;
            }

            await StageCommentImageAsync(bytes, $"粘贴的图 {DateTimeOffset.Now:HHmmss}.png");
            return true;
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 从剪贴板 HTML 取图没成功 " + ex.GetType().Name + " · " + ex.Message);
            return false;
        }
    }

    /// <summary>抠剪贴板 HTML 里第一枚 img 的 src；那种 1x1 追踪点不当图算。</summary>
    private static string CommentFirstImageSrc(string html)
    {
        foreach (Match m in Regex.Matches(html, "<img[^>]*?src\\s*=\\s*[\"']?([^\"'\\s>]+)", RegexOptions.IgnoreCase))
        {
            string src = m.Groups[1].Value.Trim();
            if (src.Length > 0 && !src.StartsWith("data:image/gif", StringComparison.OrdinalIgnoreCase))
            {
                return src;
            }
        }

        return string.Empty;
    }

    private async Task StageFromClipboardAsync()
    {
        try
        {
            Windows.ApplicationModel.DataTransfer.DataPackageView view =
                Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();

            if (view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            {
                IReadOnlyList<Windows.Storage.IStorageItem> items = await view.GetStorageItemsAsync();
                foreach (Windows.Storage.IStorageItem item in items)
                {
                    if (item is Windows.Storage.StorageFile file && CommentIsImageName(file.Name))
                    {
                        await StageCommentImageAsync(await CommentReadFileBytesAsync(file), file.Name);
                        return;
                    }
                }
            }

            if (view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Bitmap))
            {
                using Windows.Storage.Streams.IRandomAccessStream raw =
                    await (await view.GetBitmapAsync()).OpenReadAsync();
                byte[] bytes = await CommentReadBytesAsync(raw);
                await StageCommentImageAsync(bytes, $"剪贴板图片 {DateTimeOffset.Now:HHmmss}.jpg");
                return;
            }

            Toast("剪贴板里没有能发的图");
        }
        catch (Exception ex)
        {
            Toast("粘图没成功：" + ex.Message);
        }
    }

    /// <summary>把一张图摆进输入框上方那枚待发卡（图先解成缩略，解不了也不拦着发）。</summary>
    private async Task StageCommentImageAsync(byte[] data, string name)
    {
        if (data.Length == 0)
        {
            Toast("这张图是空的");
            return;
        }

        _textOnlyArmed = false;     // 换了一张图，上一张留下的"只发文字"弦就作废
        // 兜底（2026-10-28 补全）：超大图与 BMP 先本地重编码成 JPEG 再上。
        // BMP 必须转（comment/publish 不认 BMP）；转不出来就明确拒发，别把原 BMP 直接送进上传链。
        bool isBmp = data.Length > 1 && data[0] == (byte)'B' && data[1] == (byte)'M';
        if (data.Length > CommentImageSoftMaxBytes || isBmp)
        {
            (byte[] shrunk, uint edge) = await CommentShrinkAsync(data, forceJpeg: isBmp);
            if (isBmp && edge == 0)
            {
                Toast("这张 BMP 无法转换成可发送的图片，换一张试试");
                return;
            }

            if (edge > 0)
            {
                MfLog.Write($"app: 评论图重编码 {data.Length / 1024}KB → {shrunk.Length / 1024}KB"
                    + $"（最长边 {edge} · {name}）");
                data = shrunk;
                name = Path.GetFileNameWithoutExtension(name) + ".jpg";
                isBmp = false;
            }
        }

        if (data.Length > CommentImageHardMaxBytes)
        {
            // 阶梯全走完还是压不进硬上限（多半是压根解不开的图）：如实说清楚差多少，别让人以为按了没反应
            Toast($"图片太大（{data.Length / 1024 / 1024}MB，上限 {CommentImageHardMaxBytes / 1024 / 1024}MB），"
                + "本机压不动它，换一张试试");
            return;
        }

        if (_commentPendingBytes is not null || _commentPendingSticker is not null)
        {
            // 官方一条最多一枚，这里也不堆：换图就说换成这张，别让人以为两张都在发
            Toast("已经有一枚待发的图，换成这张了");
        }

        _commentPendingSticker = null;
        _commentPendingBytes = data;
        _commentPendingName = name;
        CommentPendingName.Text = name;
        CommentPendingSize.Text = $"{data.Length / 1024:N0} KB · 点发送发出";
        CommentPendingThumb.Source = await CommentDecodeToLocalAsync(data);
        CommentPendingCard.Visibility = Visibility.Visible;
    }

    /// <summary>评论图的硬上限：官方那口也没给更大的余地，20MB 以上一律先试重编码再拒。</summary>
    private const long CommentImageHardMaxBytes = 20 * 1024 * 1024;

    /// <summary>
    /// 软目标：官方没写数字，实测几 MB 以内一次直传很稳，所以超过这个数就先往下压，
    /// 而不是等到 20MB 那条硬线才动手——真撞上"服务端嫌大"的往往就是三五 MB 的长截图。
    /// </summary>
    private const long CommentImageSoftMaxBytes = 3 * 1024 * 1024;

    /// <summary>重编码阶梯：一档压不到软目标就退一档，最后一档 720 足够看清聊天里的一张图。</summary>
    private static readonly uint[] CommentImageEdgeLadder = [2048, 1600, 1200, 900, 720];

    /// <summary>重编码后允许的最长边（超过就等比缩）：截图/照片 2048 足够看清，字节数能掉一个量级。</summary>
    private const uint CommentImageMaxEdge = 2048;

    /// <summary>
    /// 沿阶梯往下压，压进 <see cref="CommentImageSoftMaxBytes"/> 就收手；一路都压不动就回最小的那枚
    /// （调用方自己拿硬上限判该不该拒）。解不开图时原样退回，字节数不变。
    /// <paramref name="forceJpeg"/> 只给 BMP 用：服务端不认 BMP，哪怕 JPEG 比原文件大也要换；
    /// 一张都没编码成功时 <c>Edge</c> 仍是 0，调用方据此拒发。
    /// </summary>
    private static async Task<(byte[] Data, uint Edge)> CommentShrinkAsync(byte[] data, bool forceJpeg = false)
    {
        byte[] best = data;
        uint bestEdge = 0;
        foreach (uint edge in CommentImageEdgeLadder)
        {
            byte[]? shot = await CommentReencodeJpegAsync(data, edge);
            if (shot is null || shot.Length == 0)
            {
                break;      // 解不开/编不出：再退档也没意义
            }

            if ((forceJpeg && bestEdge == 0) || shot.Length < best.Length)
            {
                (best, bestEdge) = (shot, edge);
            }

            if (best.Length <= CommentImageSoftMaxBytes)
            {
                return (best, edge);
            }
        }

        return (best, bestEdge);
    }

    /// <summary>
    /// 传图这一发带一档自愈：第一次没上去就把图退到最长边 1200 重编码再撞一次，
    /// 压不动（或压完反而更大）就不白撞第二回。两次都不成才回 null，话术里把两回的判决都写上。
    /// </summary>
    private async Task<(CommentDraftImage? Draft, string Note)> UploadCommentImageWithFallbackAsync(
        byte[] data, string name)
    {
        (CommentDraftImage? draft, string note) = await Douyin.Feed.CommentUploadImageAsync(
            data, name, CancellationToken.None);
        if (draft is not null)
        {
            return (draft, note);
        }

        byte[]? smaller = await CommentReencodeJpegAsync(data, 1200);
        if (smaller is null || smaller.Length == 0 || smaller.Length >= data.Length)
        {
            return (null, note);
        }

        MfLog.Write($"app: 评论图第一发没上去（{ShortenNote(note)}）· 压到 {smaller.Length / 1024}KB 再试");
        SetCommentStatus("图片压小后重传…");
        (CommentDraftImage? retry, string retryNote) = await Douyin.Feed.CommentUploadImageAsync(
            smaller, Path.GetFileNameWithoutExtension(name) + ".jpg", CancellationToken.None);
        return retry is not null
            ? (retry, retryNote)
            : (null, $"{note}；压到 {smaller.Length / 1024}KB 仍没上去：{retryNote}");
    }

    private bool _textOnlyArmed;
    private DateTimeOffset _textOnlyArmedAt = DateTimeOffset.MinValue;

    /// <summary>
    /// 图传不上去时给人的一条出路（不用 ContentDialog，理由见 <see cref="DeleteCommentAsync"/> 里那段实测）。
    /// 有正文：第一下只把话说明白并把"只发文字"上弦，10 秒内再点一次发送就真只发文字；
    /// 没正文（纯图那一式）发了就是空评论，所以只把该怎么办说清楚。回 true 表示这一次只发文字。
    /// </summary>
    private bool AskImageUploadFailed(string note, bool hasText)
    {
        if (!hasText)
        {
            _textOnlyArmed = false;
            MfLog.Write("app: 图片没传上去（纯图）· " + ShortenNote(note));
            Toast("图片发送失败");
            return false;
        }

        bool armed = _textOnlyArmed && DateTimeOffset.Now - _textOnlyArmedAt < TimeSpan.FromSeconds(10);
        _textOnlyArmed = !armed;
        _textOnlyArmedAt = DateTimeOffset.Now;
        if (!armed)
        {
            MfLog.Write("app: 图片没传上去（有正文）· " + ShortenNote(note));
            Toast("图片发送失败");
        }

        return armed;
    }

    /// <summary>判决话术有时整段是服务端原文，塞进 Toast/对话框前剪短，别把界面撑破。</summary>
    private static string ShortenNote(string note)
    {
        string one = note.ReplaceLineEndings(" ").Trim();
        return one.Length <= 90 ? one : one[..90] + "…";
    }

    /// <summary>
    /// 把任意能解开的图重编码成 JPEG（必要时等比缩到 <paramref name="maxEdge"/>）。
    /// 解不开/编不出回 null——调用方自己决定是"用原字节"还是"如实拒"。
    /// GIF 不走这条路（重编码会把动画编没），只在超大时才被叫到。
    /// </summary>
    private static async Task<byte[]?> CommentReencodeJpegAsync(byte[] data, uint maxEdge = CommentImageMaxEdge)
    {
        try
        {
            using InMemoryRandomAccessStream src = new();
            await src.WriteAsync(data.AsBuffer());
            src.Seek(0);
            BitmapDecoder dec = await BitmapDecoder.CreateAsync(src);

            uint w = dec.PixelWidth;
            uint h = dec.PixelHeight;
            if (w == 0 || h == 0)
            {
                return null;
            }

            double scale = Math.Min(1d, (double)maxEdge / Math.Max(w, h));
            uint nw = Math.Max(1u, (uint)Math.Round(w * scale));
            uint nh = Math.Max(1u, (uint)Math.Round(h * scale));

            byte[] pixels = await CommentGetPixelsAsync(dec, nw, nh);
            using InMemoryRandomAccessStream dst = new();
            BitmapEncoder enc = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, dst);
            enc.SetPixelData(BitmapPixelFormat.Rgba8, BitmapAlphaMode.Ignore, nw, nh, 96, 96, pixels);
            await enc.FlushAsync();

            dst.Seek(0);
            return await CommentReadBytesAsync(dst);
        }
        catch (Exception ex)
        {
            // 解码器抛的多半是这张图本身解不动（损坏/格式没带解码扩展），如实记一笔
            MfLog.Write("app: 评论图重编码失败 " + ex.GetType().Name + " · " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 取解码后的像素。走 <c>GetPixelDataAsync</c>（老库的 <c>SoftwareBitmap</c> 转换在 WinUI 3 这版上不稳，
    /// 且 RGBA/BGRA 会跟着平台字节序变，这里固定要 Rgba8）。
    /// </summary>
    private static async Task<byte[]> CommentGetPixelsAsync(BitmapDecoder dec, uint width, uint height)
    {
        BitmapTransform transform = new()
        {
            ScaledWidth = width,
            ScaledHeight = height,
            InterpolationMode = BitmapInterpolationMode.Fant,
        };
        PixelDataProvider provider = await dec.GetPixelDataAsync(
            BitmapPixelFormat.Rgba8, BitmapAlphaMode.Ignore, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        return provider.DetachPixelData();
    }

    /// <summary>把一枚表情包摆进同一枚待发卡（网页版带贴纸就没有正文，这里也不带文字）。</summary>
    private void StageCommentSticker(ViewModels.StickerItem item)
    {
        _commentPendingBytes = null;
        _commentPendingName = string.Empty;
        _commentPendingSticker = item.Sticker;
        CommentPendingName.Text = item.DisplayName;
        CommentPendingSize.Text = "表情包 · 点发送发出";
        CommentPendingThumb.Source = item.Image;
        CommentPendingCard.Visibility = Visibility.Visible;

        // 面板由控件自己收（它知道自己挂在哪枚钮上）。
    }

    private void ClearCommentPending()
    {
        _commentPendingBytes = null;
        _commentPendingName = string.Empty;
        _commentPendingSticker = null;
        CommentPendingThumb.Source = null;
        CommentPendingCard.Visibility = Visibility.Collapsed;
    }

    private static async Task<byte[]> CommentReadFileBytesAsync(Windows.Storage.StorageFile file)
    {
        Windows.Storage.Streams.IBuffer buffer = await Windows.Storage.FileIO.ReadBufferAsync(file);
        return buffer.ToArray();
    }

    private static async Task<byte[]> CommentReadBytesAsync(Windows.Storage.Streams.IRandomAccessStream stream)
    {
        using var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)stream.Size);
        byte[] bytes = new byte[stream.Size];
        reader.ReadBytes(bytes);
        return bytes;
    }

    private static async Task<ImageSource?> CommentDecodeToLocalAsync(byte[] data)
    {
        try
        {
            using var ms = new InMemoryRandomAccessStream();
            await ms.WriteAsync(data.AsBuffer());
            ms.Seek(0);
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(ms);
            return bmp;
        }
        catch
        {
            return null;   // 解不了也不拦着发，名字与大小照样列全
        }
    }

    // ── 评论区表情面板：面板本体在共享控件 CommentEmojiPicker 里（形态与私信那枚逐项对齐）。
    //    这里只接两件事：表情插到评论光标处、贴纸交出去暂存。面板的取数/页签/搜索/收藏/改名/记忆都在控件那头。

    /// <summary>表情：走原来那根插入链（真图 + 1px 透明标签），目标还是评论输入框。</summary>
    private void OnCommentEmojiPicked(object? sender, EmojiItem emoji) => _ = InsertEmojiAsync(emoji, CommentInput);

    /// <summary>贴纸：<b>这里不发送</b>——交进与本地图片共用的那张待发卡，等用户点发送（控件自己收面板）。</summary>
    private void OnCommentStickerPicked(object? sender, ViewModels.StickerItem item) => StageCommentSticker(item);

    /// <summary>
    /// 收藏按钮的悬停面板：指针在按钮上停满 <see cref="CollectOpenDelayMs"/> 才开（滑过不弹）；
    /// 直接点按钮仍走默认收藏（面板里没提交的勾选在这条路上作废）。
    /// </summary>
    private void OnFavoritePointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _collectPointerInButton = true;
        _collectHoverTimer.Stop();
        if (!_collectFlyout.IsOpen)
        {
            _collectOpenTimer.Stop();
            _collectOpenTimer.Start();
        }
    }

    private void OnFavoritePointerExited(object sender, PointerRoutedEventArgs e)
    {
        _collectPointerInButton = false;
        _collectOpenTimer.Stop();
        if (_collectFlyout.IsOpen)
        {
            _collectHoverTimer.Start();
        }
    }

    private void OnCollectFlyoutPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _collectPointerInFlyout = true;
        _collectHoverTimer.Stop();
    }

    private void OnCollectFlyoutPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _collectPointerInFlyout = false;
        if (_collectFlyout.IsOpen)
        {
            _collectHoverTimer.Start();
        }
    }

    private void ShowCollectFlyout()
    {
        if (_tornDown || NoAccount)
        {
            return;
        }

        string id = ItemId ?? string.Empty;
        if (id.Length == 0)
        {
            return;
        }

        if (!_collectFlyout.IsOpen)
        {
            _collectClosingSnapshot = null;   // 上一回 Hide 没等到 Closed 就留下的陈快照，别带进这一轮
        }

        if (_collectFlyout.IsOpen)
        {
            if (string.Equals(_collectFlyoutVideoId, id, StringComparison.Ordinal))
            {
                return;
            }

            // 换了一条：先把上一轮面板收掉（Closed 里会把它的勾选安排写入）
            _collectClosingVideoId = _collectFlyoutVideoId;
            _collectClosingSnapshot = _collectContent.SelectedFolders;
            _collectFlyout.Hide();
        }

        // 350ms 防抖窗口里又回到这条：撤掉待写快照，勾选留着让用户接着改。
        // 别的视频的待写不动，它们自己的防抖照常走。
        int resumed = _collectWrites.FindIndex(w => string.Equals(w.VideoId, id, StringComparison.Ordinal));
        if (resumed >= 0)
        {
            _collectWrites.RemoveAt(resumed);
            if (_collectWrites.Count == 0)
            {
                _collectFlushTimer.Stop();
            }
        }
        else
        {
            _collectContent.ResetSelection();
            if (_collectFolderCache.Count > 0)
            {
                _collectContent.SetFolders(_collectFolderCache);
            }
            else
            {
                _collectContent.SetLoading();
            }
        }

        _collectFlyoutVideoId = id;
        _collectFlyout.ShowAt(FavoriteButton, new FlyoutShowOptions { ShowMode = FlyoutShowMode.Transient });
        _ = LoadCollectFoldersAsync(force: false);
    }

    /// <summary>面板关掉：把勾选快照排进待写队列，350ms 内没有再打开才真正写。</summary>
    private void OnCollectFlyoutClosed(object? sender, object e)
    {
        string closingId = _collectClosingVideoId;
        _collectClosingVideoId = string.Empty;
        _collectPointerInFlyout = false;
        _collectHoverTimer.Stop();
        if (_tornDown)
        {
            return;
        }

        // 程序化收起时用收面板那一刻的快照；用户自己关（悬停离开/点别处）时快照为空，读当前勾选
        IReadOnlyList<CollectFolder> selected = _collectClosingSnapshot ?? _collectContent.SelectedFolders;
        _collectClosingSnapshot = null;

        string vid = closingId.Length > 0 ? closingId : _collectFlyoutVideoId;
        if (vid.Length == 0)
        {
            return;
        }

        // 同一条重开又关：新的勾选覆盖旧的快照
        _collectWrites.RemoveAll(w => string.Equals(w.VideoId, vid, StringComparison.Ordinal));
        if (selected.Count > 0)
        {
            _collectWrites.Add(new CollectWrite(vid, selected.ToList()));
        }

        _collectFlushTimer.Stop();
        if (_collectWrites.Count > 0)
        {
            _collectFlushTimer.Start();
        }
    }

    /// <summary>面板里点"新建收藏夹"：写接口 + 强制刷新列表。写入串行归一，失败只在 Toast 说。</summary>
    private void OnCollectFolderCreateRequested(object? sender, (string Name, bool Secret) req)
    {
        if (NoAccount)
        {
            Toast("登录之后才能创建收藏夹");
            return;
        }

        if (!_tornDown)
        {
            _ = CreateCollectFolderAsync(req.Name, req.Secret);
        }
    }

    private async Task CreateCollectFolderAsync(string name, bool secret)
    {
        if (_tornDown)
        {
            return;
        }

        try
        {
            (bool ok, string note, string newId) =
                await Douyin.Feed.CollectsMaintainAsync(name, secret, CancellationToken.None);
            if (_tornDown)
            {
                return;
            }

            Toast(note);
            if (ok && newId.Length > 0)
            {
                // 本地插一行立刻上屏：不重开列表、不丢当前勾选、不另发全量 GET。
                var folder = new CollectFolder(newId, name, 0);
                if (!_collectFolderCache.Any(f => string.Equals(f.Id, newId, StringComparison.Ordinal)))
                {
                    var updated = new System.Collections.Generic.List<CollectFolder>(_collectFolderCache.Count + 1);
                    updated.Add(folder);
                    updated.AddRange(_collectFolderCache);
                    _collectFolderCache = updated;
                }

                _collectContent.AppendFolder(folder);
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 创建收藏夹抛了 " + ex.GetType().Name + " · " + ex.Message);
            if (!_tornDown)
            {
                Toast("创建收藏夹失败");
            }
        }
    }

    private async Task LoadCollectFoldersAsync(bool force)
    {
        string id = _collectFlyoutVideoId;
        int gen = ++_collectLoadGen;
        try
        {
            IReadOnlyList<CollectFolder> folders = await Task.Run(() => Douyin.Feed.CollectsFoldersAsync(force, CancellationToken.None));
            if (_tornDown || gen != _collectLoadGen
                || !string.Equals(id, _collectFlyoutVideoId, StringComparison.Ordinal))
            {
                return;
            }

            _collectFolderCache = folders;
            if (_collectFlyout.IsOpen && _collectContent.SelectedCount == 0)
            {
                _collectContent.SetFolders(folders);
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 收藏夹读取失败 " + ex);
            if (_tornDown || gen != _collectLoadGen || !_collectFlyout.IsOpen || _collectFolderCache.Count > 0)
            {
                return;
            }

            _collectContent.SetError("收藏夹没读回来：" + ex.Message);
        }
    }

    /// <summary>防抖到点：把队列里的待写逐条落下去（写入仍是串行的）。</summary>
    private async Task FlushPendingCollectWritesAsync()
    {
        if (_tornDown || _collectWrites.Count == 0)
        {
            return;
        }

        CollectWrite[] batch = _collectWrites.ToArray();
        _collectWrites.Clear();
        foreach (CollectWrite write in batch)
        {
            if (_tornDown)
            {
                return;
            }

            await FlushCollectWriteAsync(write.VideoId, write.Folders);
        }
    }

    /// <summary>一条待写落地：先确认视频被收藏（没收藏的先发 aweme/collect），再逐个夹发 move。</summary>
    private async Task FlushCollectWriteAsync(string id, IReadOnlyList<CollectFolder> folders)
    {
        if (_tornDown || id.Length == 0 || folders.Count == 0)
        {
            return;
        }

        if (NoAccount)
        {
            Toast("登录之后才能收藏");
            return;
        }

        await _collectWriteGate.WaitAsync();
        try
        {
            if (!_collectedVideos.Contains(id))
            {
                (bool ok, string note) = await Douyin.Feed.CollectAsync(id, true, CancellationToken.None);
                if (_tornDown)
                {
                    return;
                }

                if (!ok)
                {
                    Toast(note);
                    return;
                }

                _collectedVideos.Add(id);
                // 拖进收藏夹时那条视频如果还没收藏，上面这一发就是一次真收藏：同样记进热力图。
                UsageStore.AddCollect();
                if (string.Equals(ItemId ?? string.Empty, id, StringComparison.Ordinal))
                {
                    RefreshRail();
                }
            }

            (_, string moveNote) = await Douyin.Feed.CollectsMoveAsync(id, folders, CancellationToken.None);
            if (_tornDown)
            {
                return;
            }

            Toast(moveNote);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 加入收藏夹抛了 " + ex.GetType().Name + " · " + ex.Message);
            Toast("加入收藏失败");
        }
        finally
        {
            _collectWriteGate.Release();
        }
    }

    private void OnFavoriteClick(object sender, RoutedEventArgs e)
    {
        // 直接点星 = 默认收藏夹（和以前一样）。这条路上把当前视频还没落地的"加入收藏夹"撤掉，
        // 免得"点星取消收藏"和"写入收藏夹"两发相反动作交叉。
        _collectOpenTimer.Stop();   // 悬停计时还没到点就点了：别再补弹面板
        string current = ItemId ?? string.Empty;
        _collectWrites.RemoveAll(w => string.Equals(w.VideoId, current, StringComparison.Ordinal));
        if (_collectWrites.Count == 0)
        {
            _collectFlushTimer.Stop();
        }

        _collectClosingSnapshot = null;   // 这条路上勾选作废，Closed 不该再拿快照
        _collectContent.ResetSelection();
        if (_collectFlyout.IsOpen)
        {
            _collectFlyout.Hide();
        }

        _ = ToggleCollectAsync();
    }

    /// <summary>
    /// 收藏：走真接口（aweme/collect，形状照页面 JS）。判据只有 status_code——回执不带状态字段，
    /// 所以"收上了没有"以服务端的 status_code 为准，界面上的星星跟着本地那本账走。
    /// </summary>
    private async Task ToggleCollectAsync()
    {
        if (_tornDown)
        {
            return;
        }

        string id = ItemId ?? string.Empty;
        if (id.Length == 0)
        {
            Toast("这条还没拿到 id，收藏不了");
            return;
        }

        if (NoAccount)
        {
            Toast("登录之后才能收藏");
            return;
        }

        bool collect = !_collectedVideos.Contains(id);
        ToastBusy(collect ? "正在收藏" : "正在取消收藏");

        // 与"加入收藏夹"的写链串行：收藏这族有滞后一拍，交叉发会互相刷
        await _collectWriteGate.WaitAsync();
        try
        {
            // aweme_type 照页面 JS 的默认给普通视频（0）；卡片上是图文时服务端会自己挑毛病，
            // 到时候把类型从报文里带出来再传（见 VideoCard）
            (bool ok, _) = await Douyin.Feed.CollectAsync(id, collect, CancellationToken.None);
            if (_tornDown)
            {
                return;
            }

            if (ok)
            {
                if (collect)
                {
                    _collectedVideos.Add(id);
                    // 热力图的“收藏”那格：只认收进去这一下（取消收藏不扣）。
                    UsageStore.AddCollect();
                }
                else
                {
                    _collectedVideos.Remove(id);
                }
            }

            if (string.Equals(ItemId ?? string.Empty, id, StringComparison.Ordinal))
            {
                RefreshRail();
            }

            Toast(ok ? (collect ? "收藏成功" : "已取消收藏") : "收藏失败");
        }
        finally
        {
            _collectWriteGate.Release();
        }
    }

    /// <summary>
    /// 分享面板：应用内会话（发文本链）、复制链接、Windows 系统分享。
    /// 站点没有普通视频"取分享链接"的接口——网页端也是前端拼 <c>https://www.douyin.com/video/&lt;aweme_id&gt;</c>。
    /// </summary>
    private IReadOnlyList<ViewModels.ShareTargetRow> _shareTargets = Array.Empty<ViewModels.ShareTargetRow>();
    private Task<IReadOnlyList<ViewModels.ShareTargetRow>>? _shareTargetsLoading;
    private DateTimeOffset _shareTargetsAt;
    private string _shareTargetsError = string.Empty;

    /// <summary>分享列表一页多少行（划到底再续下一批，跟官网一样动态加载）。</summary>
    private const int SharePageSize = 15;

    /// <summary>面板当前挂出去的那批行；每次开面板先只摆一页，滚到底再追。</summary>
    private readonly ObservableCollection<ViewModels.ShareTargetRow> _shareTargetsView = [];

    /// <summary>当前筛选后的完整名单（搜索时是全量的子集），分页都从这份里取。</summary>
    private IReadOnlyList<ViewModels.ShareTargetRow> _shareTargetsActive =
        Array.Empty<ViewModels.ShareTargetRow>();

    private int _shareTargetsShown;
    private bool _shareMoreBusy;
    private bool _shareScrollWired;

    /// <summary>
    /// 非空 = 这次开分享面板是"分享这条评论"（只给会话列表，链接区照官方 hideShareContent 关掉）。
    /// 点会话发出评论卡（message_type=105），发完或面板关掉就清空。
    /// </summary>
    private CommentShare? _pendingCommentShare;

    /// <summary>分享浮层标题在视频模式下的那份默认字（第一次开面板时从 XAML 的 x:Uid 结果里取走存着）。</summary>
    private string _shareHeaderDefault = string.Empty;

    /// <summary>悬停就先把会话列表拉上（NativeFeed 里还有 2 分钟缓存），点开面板不再干等。</summary>
    private void OnRepostPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_tornDown || !Douyin.Feed.IsLoggedIn || _shareTargets.Count > 0)
        {
            return;
        }

        _ = LoadShareTargetsAsync();
    }

    private async void OnShareFlyoutOpening(object? sender, object e)
    {
        if (_tornDown)
        {
            return;
        }

        // 两种面板同一枚浮层：带评论 = 评论分享（照官方 hideShareContent 关链接区），否则 = 视频分享。
        // 标题的默认字取自 XAML 那份 x:Uid（不重查资源：那枚键在 PRI 里是 "…​.Text"，
        // 用裸键名查会抛 0x80073B17 找不到 NamedResource，整个 Opening 一炸，面板就是"点了没反应"）。
        bool commentMode = _pendingCommentShare is not null;
        if (_shareHeaderDefault.Length == 0)
        {
            _shareHeaderDefault = ShareFlyoutHeader.Text;
        }

        ShareFlyoutHeader.Text = commentMode ? "把这条评论发给好友" : _shareHeaderDefault;
        ShareCopyRow.Visibility = commentMode ? Visibility.Collapsed : Visibility.Visible;
        ShareMoreButton.Visibility = commentMode ? Visibility.Collapsed : Visibility.Visible;
        // 分享按钮常驻（评论/视频两种模式都要多选后点它才发），链接区才按模式收起。
        ShareActionBar.Visibility = Visibility.Visible;
        ShareActionDivider.Visibility = Visibility.Visible;
        ShareTargetList.SelectedItems.Clear();
        ShareSelectedButton.IsEnabled = false;
        _shareTargetsView.Clear();
        _shareTargetsShown = 0;
        _shareTargetsActive = Array.Empty<ViewModels.ShareTargetRow>();
        ShareMoreRow.Visibility = Visibility.Collapsed;
        ShareMoreRing.IsActive = false;
        ShareNoMoreRow.Visibility = Visibility.Collapsed;
        ShareSearchBox.Text = string.Empty;
        _shareMoreBusy = false;
        ShareTargetList.ItemsSource = null;
        ShareTargetList.Visibility = Visibility.Collapsed;
        ShareTargetStatus.Text = string.Empty;
        ShareTargetStatus.Visibility = Visibility.Collapsed;
        ShareTargetRing.IsActive = false;
        ShareLoadingRow.Visibility = Visibility.Collapsed;

        if (!Douyin.Feed.IsLoggedIn)
        {
            ShareTargetStatus.Text = commentMode ? "登录后可以把这条评论发给朋友" : "登录后可以把视频分享给朋友";
            ShareTargetStatus.Visibility = Visibility.Visible;
            return;
        }

        ShareLoadingRow.Visibility = Visibility.Visible;
        ShareTargetRing.IsActive = true;
        IReadOnlyList<ViewModels.ShareTargetRow> rows = await LoadShareTargetsAsync();
        if (_tornDown)
        {
            return;
        }

        ShareTargetRing.IsActive = false;
        ShareLoadingRow.Visibility = Visibility.Collapsed;
        _shareTargetsActive = rows;
        ShareTargetList.ItemsSource = _shareTargetsView;
                AppendShareTargetPage(rows);
                ShareTargetList.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                // Loaded 触发时列表还是 Collapsed，ListView 的模板/内部 ScrollViewer 还没实例化。
                // 填完首屏并可见后强制模板+布局落地，再挂一次监听；不等下一次打开。
                if (rows.Count > 0)
                {
                    ShareTargetList.ApplyTemplate();
                    ShareTargetList.UpdateLayout();
                    WireShareScroll();
                }
        if (rows.Count == 0)
        {
            ShareTargetStatus.Text = _shareTargetsError.Length > 0
                ? "朋友列表没读回来：" + _shareTargetsError
                : "还没有可以分享的会话";
            ShareTargetStatus.Visibility = Visibility.Visible;
        }
    }

    private Task<IReadOnlyList<ViewModels.ShareTargetRow>> LoadShareTargetsAsync()
    {
        if (_shareTargets.Count > 0 && DateTimeOffset.UtcNow - _shareTargetsAt < TimeSpan.FromMinutes(2))
        {
            return Task.FromResult(_shareTargets);
        }

        return _shareTargetsLoading ??= LoadShareTargetsCoreAsync();
    }

    private async Task<IReadOnlyList<ViewModels.ShareTargetRow>> LoadShareTargetsCoreAsync()
    {
        // 官方面板的数据只吃 spotlight/relation 这一发；IM 会话列表只用来补名字/头像/会话 ticket。
        ImSharePanel panel;
        try
        {
            panel = await Task.Run(() => Douyin.Feed.ImSharePanelAsync(CancellationToken.None));
        }
        catch (Exception ex)
        {
            _shareTargetsError = ex.GetType().Name + " · " + ex.Message;
            MfLog.Write("app: 分享面板数据读取失败 " + ex.GetType().Name + " · " + ex.Message);
            _shareTargetsLoading = null;
            return Array.Empty<ViewModels.ShareTargetRow>();
        }

        var conversations = new List<ImConversation>();
        try
        {
            conversations.AddRange(await Task.Run(() => Douyin.Feed.ImConversationsAsync(false, CancellationToken.None)));
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 分享面板补会话失败 " + ex.GetType().Name + " · " + ex.Message);
        }

        IReadOnlyList<string> wantSecs = ViewModels.SharePanelComposer.WantedSecUids(panel);
        IReadOnlyDictionary<string, ImContact> contacts;
        try
        {
            contacts = await Task.Run(() => Douyin.Feed.ImUsersAsync(wantSecs, CancellationToken.None));
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 分享面板补资料失败 " + ex.GetType().Name + " · " + ex.Message);
            contacts = Douyin.Feed.ImCachedUsers(wantSecs);
        }

        var rows = ViewModels.SharePanelComposer.Build(panel, conversations, contacts).ToList();
        _shareTargets = rows;
        _shareTargetsAt = DateTimeOffset.UtcNow;
        _shareTargetsError = string.Empty;
        _shareTargetsLoading = null;
        return rows;
    }

        /// <summary>先摆一页；滚到底再 <see cref="LoadMoreShareTargetsAsync"/> 追下一页。</summary>
    private void AppendShareTargetPage(IReadOnlyList<ViewModels.ShareTargetRow> all)
    {
        int next = Math.Min(_shareTargetsShown + SharePageSize, all.Count);
        for (; _shareTargetsShown < next; _shareTargetsShown++)
        {
            _shareTargetsView.Add(all[_shareTargetsShown]);
        }

        // 全部装完就露出“暂时没有更多了”（与官网一致）；还有下一页时先收着。
        ShareNoMoreRow.Visibility = all.Count > 0 && _shareTargetsShown >= all.Count
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>列表模板落地后挂 ScrollViewer 监听（模板没落地时直接跳过，由上面填完首屏后再挂）。</summary>
        private void OnShareTargetListLoaded(object sender, RoutedEventArgs e) => WireShareScroll();

        private void WireShareScroll()
        {
            if (_shareScrollWired || _tornDown)
            {
                return;
            }

            ScrollViewer? viewer = FindDescendant<ScrollViewer>(ShareTargetList);
            if (viewer is null)
            {
                return;
            }

            _shareScrollWired = true;
            viewer.ViewChanged += OnShareTargetListScrolled;
        }

    private async void OnShareTargetListScrolled(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (e.IsIntermediate || sender is not ScrollViewer viewer || _shareMoreBusy
            || _shareTargetsShown >= _shareTargetsActive.Count)
        {
            return;
        }

        // 离底还有 80px 就提前接下一批，滚到底时已经铺好（官网也是这个手感）。
        if (viewer.ScrollableHeight - (viewer.VerticalOffset + viewer.ViewportHeight) > 80)
        {
            return;
        }

        await LoadMoreShareTargetsAsync();
    }

    private async Task LoadMoreShareTargetsAsync()
    {
        if (_shareMoreBusy || _shareTargetsShown >= _shareTargetsActive.Count)
        {
            return;
        }

        _shareMoreBusy = true;
        ShareMoreRing.IsActive = true;
        ShareMoreRow.Visibility = Visibility.Visible;
        ShareNoMoreRow.Visibility = Visibility.Collapsed;
        try
        {
            // 给加载行一拍可见的时间；本机列表是内存里的，下一批几乎立刻到。
            await Task.Delay(160);
            if (!_tornDown)
            {
                AppendShareTargetPage(_shareTargetsActive);
            }
        }
        finally
        {
            ShareMoreRing.IsActive = false;
            ShareMoreRow.Visibility = Visibility.Collapsed;
            _shareMoreBusy = false;
        }
    }

    /// <summary>搜索框：按显示名过滤（备注名优先的那枚就是 <see cref="ViewModels.ShareTargetRow.Name"/>）。</summary>
    private void OnShareSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
        {
            return;
        }

        string query = sender.Text.Trim();
        IReadOnlyList<ViewModels.ShareTargetRow> source = query.Length == 0
            ? _shareTargets
            : _shareTargets
                .Where(r => r.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();
        _shareTargetsActive = source;
        _shareTargetsView.Clear();
        ShareTargetList.SelectedItems.Clear();
        ShareSelectedButton.IsEnabled = false;
        _shareTargetsShown = 0;
        ShareMoreRow.Visibility = Visibility.Collapsed;
        ShareMoreRing.IsActive = false;
        ShareNoMoreRow.Visibility = Visibility.Collapsed;
        AppendShareTargetPage(source);
        ShareTargetList.Visibility = source.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShareTargetStatus.Text = source.Count == 0 ? "没有找到相关好友" : string.Empty;
        ShareTargetStatus.Visibility = source.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            if (FindDescendant<T>(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    /// <summary>多选状态变化：没选人时分享按钮置灰，选了一个以上才接。</summary>
    private void OnShareTargetSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_tornDown)
        {
            return;
        }

        ShareSelectedButton.IsEnabled = ShareTargetList.SelectedItems.Count > 0;
    }

    /// <summary>
    /// 左下「分享」：把当前选中的好友一次发一张卡。带评论 = 评论卡（105），否则 = 视频卡（8）；
    /// 每个好友都先走 609 换/续会话 ticket，再走同一条 message/send。逐条发，失败只影响那一条。
    /// </summary>
    private async void OnShareSelectedClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown)
        {
            return;
        }

        List<ViewModels.ShareTargetRow> rows = ShareTargetList.SelectedItems
            .OfType<ViewModels.ShareTargetRow>()
            .ToList();
        if (rows.Count == 0)
        {
            Toast("先选择要分享的好友");
            return;
        }

        CommentShare? comment = _pendingCommentShare;
        _pendingCommentShare = null;
        if (!TryShareLink(out _) && comment is null)
        {
            return;
        }

        ShareFlyout.Hide();
        var card = new ShareCard(
            ItemId ?? string.Empty,
            ShareTitle(),
            Cover ?? string.Empty,
            VideoWidth,
            VideoHeight,
            AuthorId ?? string.Empty,
            Avatar ?? string.Empty,
            comment);
        ToastBusy(rows.Count == 1 ? "正在分享给 " + rows[0].Name + "…" : "正在分享给 " + rows.Count + " 位好友…");

        int okCount = 0;
        var failed = new List<string>();
        foreach (ViewModels.ShareTargetRow row in rows)
        {
            if (_tornDown)
            {
                return;
            }

            ImConversation? conversation = await OpenShareConversationAsync(row);
            if (conversation is null)
            {
                failed.Add(row.Name);
                continue;
            }

            try
            {
                var (ok, _, note) = await Douyin.Feed.ImSendShareAsync(
                    conversation, card, CancellationToken.None);
                if (_tornDown)
                {
                    return;
                }

                if (ok)
                {
                    okCount++;
                    UsageStore.AddShare();
                }
                else
                {
                    failed.Add(row.Name + ShareNoteTail(note));
                }
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 分享给 " + row.Name + " 失败 " + ex.GetType().Name + " · " + ex.Message);
                failed.Add(row.Name);
            }
        }

        ShareTargetList.SelectedItems.Clear();
        ShareSelectedButton.IsEnabled = false;
        if (failed.Count == 0)
        {
            Toast(rows.Count == 1 ? "已分享给 " + rows[0].Name : "已分享给 " + okCount + " 位好友");
        }
        else
        {
            Toast("分享完成：成功 " + okCount + " 位，失败 " + failed.Count + " 位（" + failed[0] + "）");
        }
    }

    /// <summary>分享前给这一行换/续会话 ticket：群走已有会话，单聊先走 609（已有也刷新）。</summary>
    private async Task<ImConversation?> OpenShareConversationAsync(ViewModels.ShareTargetRow row)
    {
        ImConversation? conversation = row.Conversation;
        if (conversation is not null && conversation.Type == 2)
        {
            return conversation;
        }

        try
        {
            ImConversation? opened = await Douyin.Feed.ImConversationWithUserAsync(
                row.Uid, row.SecUid, row.UserShortId, CancellationToken.None);
            if (opened is not null)
            {
                return opened;
            }
        }
        catch (TaskCanceledException)
        {
            MfLog.Write("app: 分享打开会话超时 " + row.Uid);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 分享打开会话失败 " + row.Uid + " · " + ex.GetType().Name + " · " + ex.Message);
        }

        return conversation;
    }

    /// <summary>面板关掉没发：评论模式退出，下次打开回到视频分享。</summary>
    private void OnShareFlyoutClosed(object? sender, object e) => _pendingCommentShare = null;

    /// <summary>
    /// 分享成功那声里要不要补一句形状上的交代：<see cref="Douyin.Feed"/> 正常发出去只回"发出去（id=…）"，
    /// 这句不必上屏；评论卡被平台拒、改发文本那一类才会带回人话，得让用户看见到底发出去的是个什么。
    /// </summary>
    private static string ShareNoteTail(string note) =>
        note.Length == 0 || note.StartsWith("发出去", StringComparison.Ordinal) ? string.Empty : " · " + note;

    /// <summary>
    /// 评论行/回复卡上的"分享"：照官方网页的门控——<c>status</c> 不在 {1, 5} 里就提示"此评论不支持分享"
    /// （官方 chunk 里的原判式是 <c>![5,1].includes(status)</c>）。
    /// 过了门控就切到评论模式开分享浮层，锚在点下去那枚按钮边上。
    /// </summary>
    private void OnCommentShareClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown || (sender as FrameworkElement)?.DataContext is not ViewModels.CommentRowViewModel row)
        {
            return;
        }

        if (!CommentShareable(row.Status))
        {
            Toast("此评论不支持分享");
            return;
        }

        _pendingCommentShare = new CommentShare(
            row.Id, row.Text, row.Author, row.SingleImageUrl.Length > 0 ? row.SingleImageUrl : row.StickerUrl,
            row.AuthorSecUid);
        ShareFlyout.ShowAt((FrameworkElement)sender);
    }

    /// <summary>回复卡的"分享"（卡片把整张卡与锚点一起抛上来）：与一级评论同一套门控与面板。</summary>
    private void OnReplyShareTapped(object? sender, ViewModels.CommentReplyRowViewModel reply)
    {
        if (_tornDown || sender is not FrameworkElement anchor)
        {
            return;
        }

        if (!CommentShareable(reply.Status))
        {
            Toast("此评论不支持分享");
            return;
        }

        _pendingCommentShare = new CommentShare(
            reply.Id, reply.Text, reply.Author, reply.SingleImageUrl.Length > 0 ? reply.SingleImageUrl : reply.StickerUrl,
            reply.AuthorSecUid);
        ShareFlyout.ShowAt(anchor);
    }

    /// <summary>官方那道门：status ∈ {1, 5} 才能分享，其余一律"此评论不支持分享"。</summary>
    private static bool CommentShareable(int status) => status is 1 or 5;

    private void OnShareCopyClick(object sender, RoutedEventArgs e)
    {
        ShareFlyout.Hide();
        CopyShareLink();
    }

    /// <summary>「更多」菜单：复制视频源地址（走抖音官方 web_shorten 换短链，失败回退长链）。</summary>
    private void OnShareCopyVideoSourceClick(object sender, RoutedEventArgs e)
    {
        ShareFlyout.Hide();
        CopyShareLink();
    }

    /// <summary>「更多」菜单：复制这条作品的 BGM 直链（music.play_url）。</summary>
    private void OnShareCopyMusicUrlClick(object sender, RoutedEventArgs e)
    {
        ShareFlyout.Hide();
        string music = Music ?? string.Empty;
        if (music.Length == 0)
        {
            Toast("这条没有音乐地址");
            return;
        }

        CopyText(music);
        Toast("音乐地址已复制：" + music);
    }

    /// <summary>复制视频链接：先走官网 copy_link 同一条 web_shorten；失败才回退规范长链。</summary>
    private void CopyShareLink() => _ = CopyShareLinkAsync();

    private async Task CopyShareLinkAsync()
    {
        if (!TryShareLink(out string fallback))
        {
            return;
        }

        string id = ItemId ?? string.Empty;
        string link = fallback;
        if (id.Length > 0)
        {
            ToastBusy("正在生成分享链接");
            (string shortUrl, string note) = await Douyin.Feed.ShortLinkAsync(id, CancellationToken.None);
            if (_tornDown)
            {
                return;
            }

            if (shortUrl.Length > 0)
            {
                link = shortUrl;
            }
            else
            {
                MfLog.Write("app: 复制链接短链生成失败，回退长链 · " + note);
            }
        }

        CopyText(link);
        Toast("分享链接已复制：" + link);
    }

    private static void CopyText(string text)
    {
        Windows.ApplicationModel.DataTransfer.DataPackage pkg = new();
        pkg.SetText(text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
    }

    /// <summary>
    /// Windows 系统分享（分享面板与右键菜单共用）：先把视频 id 换成官网同款
    /// <c>v.douyin.com</c> 短链，失败才回退规范长链；复制链接走同一条 web_shorten。
    /// </summary>
    private async Task OpenSystemShareAsync()
    {
        if (!TryShareLink(out string link))
        {
            return;
        }

        // 标题/长链在等待短链之前就定格：请求途中换台也不能把旧链接配上新标题
        string title = ShareTitle();
        string id = ItemId ?? string.Empty;
        if (id.Length > 0)
        {
            ToastBusy("正在生成分享链接");
            (string shortUrl, string note) = await Douyin.Feed.ShortLinkAsync(id, CancellationToken.None);
            if (_tornDown)
            {
                return;
            }

            if (shortUrl.Length > 0)
            {
                link = shortUrl;
            }
            else
            {
                MfLog.Write("app: 短链生成失败，系统分享回退长链 · " + note);
            }
        }

        try
        {
            IntPtr hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(HostWindow().Id);
            // 只有系统报“分享完成”（DataPackage.ShareCompleted）才回调记账：
            // 打开面板、取消、只复制链接都不算转发。
            SystemShare.Show(hwnd, title, link, "抖音视频", UsageStore.AddShare);
            Toast("已打开系统分享");
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 系统分享打不开 " + ex.GetType().Name + " · " + ex.Message);
            Toast("系统分享打不开：" + ex.Message);
        }
    }

    private bool TryShareLink(out string link)
    {
        string id = ItemId ?? string.Empty;
        if (id.Length == 0)
        {
            link = string.Empty;
            Toast("这条还没拿到 id，分享不了");
            return false;
        }

        link = "https://www.douyin.com/video/" + id;
        return true;
    }

    /// <summary>分享文本的标题：优先后半段描述，没有就用作者，再兜底一句通用文案。</summary>
    private string ShareTitle()
    {
        string desc = (Desc ?? string.Empty).Trim().ReplaceLineEndings(" ");
        if (desc.Length > 0)
        {
            return desc.Length > 60 ? desc[..60] + "…" : desc;
        }

        string author = (Author ?? string.Empty).Trim();
        return author.Length > 0 ? "@" + author + " 的视频" : "分享一条视频";
    }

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
    /// 滚轮调音量：鼠标停在音量图标上、或停在音量小窗里都能滚（向上＝大声，一格 <see cref="VolumeWheelStep"/>）。
    /// 小窗是独立的弹出树，事件不会冒到按钮上，所以两处各挂一条；滑块自己也挂——它若先把滚轮标成已处理，
    /// 上面那条就收不到了。**这一发必须 Handled 置真**：视频页这只滚轮是"换台"的
    /// （宿主 ForYouPage/FollowingPage 的 HandleWheel 收的就是未处理的滚轮），不拦住整页会跟着上下翻。
    /// </summary>
    private void OnVolumeWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(null).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        e.Handled = true;
        CommitVolume(Volume + (delta > 0 ? VolumeWheelStep : -VolumeWheelStep));
    }

    /// <summary>
    /// 把音量落实：依赖属性（播放器 + 页面那条绑定）与共享设置 VM（落盘）一起写。
    /// 滑块拖动、点图标静音/解静音都走这一条，别各自写一套。
    /// 落盘写的是视频那路自己的 <see cref="ViewModels.AppSettingsViewModel.VideoVolume"/>；
    /// 总闸（总开关/总音量/副开关）不归这条管，它们变了走 <see cref="OnSoundSettingsChanged"/>。
    /// </summary>
    private void CommitVolume(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        Volume = percent;
        AppSettings().VideoVolume = percent;
    }

    /// <summary>MF 的音量是 0~1 浮点：该路自己的百分比（0~100）乘上总闸门
    /// （总开关×总音量×视频副开关，见 AppSettingsViewModel.VideoOutFactor），候场那条一律静音。
    /// 页面上的滑块只表现“该路音量”那一枚，总闸不在这枚控件上出面。</summary>
    private void ApplyVolume()
    {
        int percent = Math.Clamp(Volume, 0, 100);
        double gate = AppSettings().VideoOutFactor;
        double applied = _standby ? 0 : percent / 100.0 * gate;
        _player.Volume = applied;
        // 候场页不要把 BGM 的 MediaPlayer 也写成 0：那枚控件和前台共用应用的音频会话组，
        // 写 0 会把整组静音（前台 mpv 的 WASAPI 会话显示 volume=0.00，实际没声）。
        if (!_standby)
        {
            _bgm.Volume = applied;
        }

        // 音量这条链横跨两套后端，且「候场那条一律 0」很容易把正在播的那条也压成 0。
        // 这行日志是排查「视频没声音」的第一现场：档位、总闸、候场三样一次看全。
        MfLog.Write($"app: 音量 → {applied:F2}（档 {percent} · 闸 {gate:F2} · 候场 {( _standby ? "是" : "否")}）");

        // 这条灌下去不会再被当成用户操作：ValueChanged 直接丢（见 OnVolumeSliderChanged），写设置走滑块或点图标
        if (VolumeSlider.Value != percent)
        {
            VolumeSlider.Value = percent;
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
