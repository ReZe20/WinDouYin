using System.ComponentModel;
using System.Linq;
using System.Numerics;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;
using WinDouYin.Contracts;
using WinDouYin.Controls;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 导航到用户主页带的参数：要打开谁的 <c>sec_uid</c>、来路给的昵称
/// （资料接口还没回来之前头部靠它先占位），以及是不是底部「账号」的本人模式
/// （本人模式不带 sec_uid，进去以后现取自己的）。
/// </summary>
public sealed record UserProfileArgs(string SecUid, string Nickname = "", bool Self = false);

/// <summary>
/// 用户主页：头部一份资料 + 「作品 / 推荐 / 喜欢」（本人页多一档「观看历史」），作品下再分「作品 / 合集 / 短剧」。
/// 他人视角与底部「账号」（本人视角）共用同一份页面与取数：本人模式只是先补自己的 sec_uid，
/// 之后的资料/作品/合集/喜欢全走同一条通道（见 <see cref="UserProfileViewModel.LoadSelfAsync"/>），
/// 观看历史是账号侧 <c>history/read</c>，只有本人页摆。
/// </summary>
public sealed partial class UserProfilePage : Page
{
    /// <summary>
    /// 宿主页面（推荐页 / 分享视频页 / 搜索页）用它导航到某个作者的主页：
    /// 入口散在三处，判据与失败日志就收在这一枚里，免得各处各写一遍。
    /// <para>
    /// 点到的若是自己（评论区里自己的头像/昵称、搜索里搜到自己），走本人那一档：
    /// 他人视角那套会给自己挂「关注」「私信」，页签也不是本人页那几本。自己的 sec_uid 还没取回来时
    /// （<see cref="IDouyinFeed.MySecUid"/> 空串）无从判断，就按传入的 sec_uid 正常开。
    /// </para>
    /// </summary>
    public static void Open(Frame frame, string secUid, string nickname = "")
    {
        if (secUid.Length == 0)
        {
            return;
        }

        string mine = Douyin.Feed.MySecUid;
        if (mine.Length > 0 && string.Equals(secUid, mine, StringComparison.Ordinal))
        {
            OpenSelf(frame);
            return;
        }

        if (!frame.Navigate(typeof(UserProfilePage), new UserProfileArgs(secUid, nickname)))
        {
            MfLog.Write("app: 用户主页导航失败 " + secUid);
        }
    }

    /// <summary>底部「账号」：本人主页。自己的 sec_uid 由页面进去以后现取，入口这里不带身份。</summary>
    public static void OpenSelf(Frame frame)
    {
        if (!frame.Navigate(typeof(UserProfilePage), new UserProfileArgs(string.Empty, Self: true)))
        {
            MfLog.Write("app: 本人主页导航失败");
        }
    }

    public UserProfileViewModel ViewModel { get; } = new();

    /// <summary>
    /// 顶栏搜索框停在本页时的本地命中（2026-11-02 拍板 1甲：滤本地，不发服务端那一发）。
    /// 范围是**所有已经加载过的账**，不只当前页签那一本——站在观看历史档时也要搜得到「喜欢」里的东西，
    /// 实现见 <see cref="UserProfileViewModel.SearchLoaded"/>。没翻到过的页不在候选里。
    /// </summary>
    internal List<ScopedSearchHit> SearchLoaded(string query) => ViewModel.SearchLoaded(query);

    /// <summary>眼下能搜的条数（所有已加载账之和）：段标题那句「共 N 条」用它，让人看得见这一面的边界。</summary>
    internal int LoadedCount => ViewModel.LoadedCount;

    /// <summary>
    /// 把命中的那一条滚进视口，并交出它当下那一格元素——宿主窗口按它的矩形摆落点圈。
    /// 行对象按引用回四本账找格号（这四类行都是普通 class，不是 record，<c>IndexOf</c> 走的正是引用相等）。
    /// </summary>
    internal FrameworkElement? LocateLoadedHit(object row)
    {
        ItemsRepeater? owner = null;
        int index = -1;

        switch (row)
        {
            case UserProfilePostRow post:
                (owner, index) = (PostsList, ViewModel.Posts.IndexOf(post));
                break;
            case UserProfileMixRow mix:
                (owner, index) = (MixesList, ViewModel.Mixes.IndexOf(mix));
                break;
            case UserProfileMusicRow music:
                (owner, index) = (MusicsList, ViewModel.Musics.IndexOf(music));
                break;
            case UserProfileCollectFolderRow folder:
                (owner, index) = (FoldersList, ViewModel.CollectFolders.IndexOf(folder));
                break;
        }

        if (owner is null || index < 0 || owner.ActualWidth <= 0)
        {
            return null;
        }

        if (owner.GetOrCreateElement(index) is not FrameworkElement target)
        {
            return null;
        }

        // AnimationDesired=false：滚动作还没停就量落点会量到半路上的位置，瞬时到位再由宿主补拍
        target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        return target;
    }

    /// <summary>
    /// 骨架屏的占位格子（模板不读内容，只用来撑出 8 格）：列数与卡宽不由这里管，
    /// 四台替身各挂一套与真列表同参数的 UniformGridLayout，窗口多宽就排几列。
    /// </summary>
    public ObservableCollection<int> SkeletonSlots { get; } = [0, 1, 2, 3, 4, 5, 6, 7];

    /// <summary>
    /// 骨架屏呼吸一圈的墙钟（透明度 0.45→1→0.45），单腿是它的一半。
    /// 1600 是为了跟精选页那枚骨架屏同拍（它 800ms 一腿、AutoReverse 回来也是 1600）。
    /// </summary>
    private const int SkeletonPulseCycleMs = 1600;

    private Storyboard? _skeletonPulse;
    private bool _skeletonActive;

    /// <summary>本人主页闸门里的「登录」：页面不自己弹面板，交给宿主（主窗口）开统一那张登录框。</summary>
    public event Action? LoginRequested;

    /// <summary>当前页是不是底部「账号」的本人模式——主窗口用它避免重复导航与登录后刷新。</summary>
    public bool IsSelfProfile => ViewModel.IsSelfProfile;

    /// <summary>
    /// 顶部搜索要不要走「本人那一套范围」（作品 / 喜欢 / 收藏 / 观看历史四档）：本人页**且已登录**才是。
    /// 未登录时那条历史端点（本账号看过的视频）读不出任何东西，不给入口好过给一个必然报错的入口。
    /// </summary>
    public bool CanSearchHistory => IsSelfProfile && ViewModel.SelfLoginGateVisibility == Visibility.Collapsed;

    /// <summary>搜索页那三档本地账要的料：作品 / 喜欢 / 收藏视频，只装已经翻到过的卡。</summary>
    internal ProfileSearchSnapshot SearchSnapshot() => ViewModel.SearchSnapshot();

    private string _secUid = string.Empty;

    /// <summary>
    /// 进他人主页那一刻就起跑的两份名单预取（关注 / 粉丝第一页）。点入口前据此判权限，
    /// 真能看时整枚交给二级页面当第一页用。自己的主页不预取（不存在"对方隐私"）。
    /// </summary>
    private RelationListProbe? _relationProbe;

    /// <summary>导航代次：等预取结论那一小会儿里翻到别处去了，这一发点击就作废。</summary>
    private int _relationProbeGen;

    /// <summary>连点两下只开一扇二级页面。</summary>
    private bool _openingRelation;

    private bool _selfLoaded;
    private bool _selfStale;
    private DispatcherQueueTimer? _tipTimer;
    private bool _openingMix;

    // ===== 悬停展开卡（照精选页 FeaturedFeedPage / 音乐页 MusicDetailPage 逐项移植；曲线、平移、渐裁的算法都在 HoverGrowKit）=====
    // 悬停口径：满 0.5 秒浮详情卡（扫过去的一排不该每张都弹）；已经浮着一张时滑到邻卡只等 0.1 秒就换，
    // 旧的那一枚连同它当下的缩放搬到 GrowGhost 上继续收缩完 —— 浮卡只有 GrowFloat 一枚。
    // 展开/收起只走缩放（1.0↔1.16，原点在封面中心），第一帧仍压在卡面那一格；卡片被列表任一条边切掉时
    // 沿 X/Y 平移进可见区，展开与收起成对演。
    // 展开到位比卡面多的那几截（标题超出 45 的部分、作者行/计数行）各自包在 GrowTitle / GrowExtra 里，
    // 第一帧按 45 与 0 收着，随后撑到实测高度 —— 这两块的透明度全程不动。
    private const double GrowCardScale = 1.16;
    private const double GrowCardRestScale = 1.0;
    private const int HoverGrowDelayMilliseconds = 500;

    /// <summary>已经浮着一张时滑到邻卡：再等这 0.1 秒就换新的那张。要调"连滑换卡"的手感就改这个数。</summary>
    private const int HoverGrowSwitchDelayMilliseconds = 100;

    private const int HoverGrowMilliseconds = 800;
    private const int HoverCollapseMilliseconds = 1000;

    /// <summary>撑开那几截的时长（收缩时同档落回去）。涨出来一行露出一行，不做淡入。</summary>
    private const int GrowExtraOpenMilliseconds = HoverGrowKit.ExtraOpenMilliseconds;

    /// <summary>封面上那几枚叠层淡出与淡回的时长：与撑开同一拍。</summary>
    private const int GrowBadgeFadeMilliseconds = HoverGrowKit.BadgeFadeMilliseconds;

    /// <summary>标准鼠标滚轮一格 = delta 120（与舞台页换台用的同一口径）。</summary>
    private const int WheelNotch = HoverGrowKit.WheelNotch;

    /// <summary>在浮层上滚一格推多少像素。只有浮层亮着这一格走它 —— 收掉之后 GrowHost 关掉命中测试，
    /// 后面的滚轮落回列表自己。</summary>
    private const double GrowWheelPixelsPerNotch = HoverGrowKit.WheelPixelsPerNotch;

    /// <summary>卡面标题那格固定 45 高（信息区 = 12 + 45 + 6 + 20 + 12）。浮层第一帧要压在同一个数上，
    /// 展开时放开到整条标题的实际高度 —— 但上限是"视口能看到几行 × <see cref="GrowTitleLinesPerVisibleRow"/>"，
    /// 长标题不再把整张浮卡拉到窗口外面。</summary>
    private const double GrowCardTitleHeight = 45;

    /// <summary>卡面标题的两行，也是浮层标题的行数下限（少于这两行，第一帧就对不上卡面那 45）。</summary>
    private const int GrowCardTitleLines = 2;

    /// <summary>标题的行数上限 = 列表视口里能完整看到几行 × 这个倍数（与精选页同一把尺子；要收要放只改这个数）。</summary>
    private const int GrowTitleLinesPerVisibleRow = 2;

    /// <summary>与 XAML 里那枚 UniformGridLayout 的 MinRowSpacing 同值：算"视口能看到几行卡"时照这份账。</summary>
    private const double GrowRowSpacing = 16;

    /// <summary>标题一行的实测高，量一次记账（都同一枚 BodyTextBlockStyle，与卡宽无关）。0 = 还没量。</summary>
    private double _growTitleLine;

    /// <summary>
    /// 浮层挪进窗口时离页边留多少像素：取 0 = 只在卡片真的被切掉时才动（没被切的卡由 BiasOrigin 把放大
    /// 那一圈收在页内，平移正好是 0）。
    /// </summary>
    private const double GrowEdgeInset = 0;

    /// <summary>这一发展开到位后，浮层要沿 X/Y 各挪多少才整张进可见区（卡片被列表某条边切掉时非 0）。</summary>
    private Point _growShift;

    /// <summary>展开时被"撑开"的那几截的名字：交接给替身时要按名字把当下的值搬过去。
    /// GrowCountsHost 是卡底点赞右侧的评论/收藏/转发三项（§108 起不另起一行，§109 起点赞不再淡出，只让这三项长出来）。</summary>
    private static readonly string[] GrowOpenNames = { "GrowTitle", "GrowExtra", "GrowCountsHost" };

    /// <summary>浮层上"展开后要收掉"的那几枚叠层：打开时淡出、收起时淡回，换卡时替身接着淡回。
    /// 五枚封面角标（含历史档的「看过 · …」与稍后再看那枚「已看xx%」）；卡底点赞**不在此列**——它卡面上就有，
    /// 展开前后原地亮着才不闪（§109），三项计数从它右边长出来。</summary>
    private static readonly string[] GrowBadgeNames = { "GrowPinnedBadge", "GrowImageBadge", "GrowWatchedBadge", "GrowNoteBadge", "GrowDurationBadge" };

    /// <summary>浮层打开即播的那枚视频：全页只一枚（与精选页/音乐页同家的 FeaturedPreviewControl），
    /// 模板里只摆 GrowVideoHost 占位由 ShowGrowCard 注入 —— 替身同一张模板，写进模板就是换一次卡多起一枚播放器。
    /// 图文帖改注 <see cref="_growImages"/>，没有播放地址的行注 null。
    /// 画面按原比例整幅露出来、空缺交给封面糊图（FitToVideo + CoverSource，与精选页浮层同一口径）；
    /// 声音跟视频播放页那一路走（FollowVideoVolume）：右下角那枚声音开关切的是卡片自己的独立开关
    /// （VideoPreviewSoundOn，不写 VideoVolume），出声时音量大小仍按视频那路。</summary>
    private readonly FeaturedPreviewControl _growVideo = new()
    {
        IsHitTestVisible = false,
        ShowProgress = false,
        FitToVideo = true,
        FollowVideoVolume = true,
    };

    /// <summary>
    /// 图文帖的浮卡预览，同样是全页唯一一枚，与 <see cref="_growVideo"/> 二选一注进 GrowVideoHost。
    /// 图列表就在 row.Play 的 imagepost:// 串里（取数层 ParseCards 已抽好），不另发接口；
    /// 控件自己逐张解码、3 秒轮播、换页还内存账，页面只在换卡/收起时调 Clear。
    /// </summary>
    private readonly GrowImagePreview _growImages = new();

    /// <summary>声音按钮滑出/滑入的位移：静态基准藏在右缘内这一截（不越出卡沿），展开滑到 0 贴边亮相。</summary>
    private const double GrowSoundSlideOut = 8.0;

    /// <summary>展开态时长角标往左让出的距离 = 声音按钮 20 宽 + 4 间距；静态 0（与卡面贴边重合）。</summary>
    private const double GrowSoundSlot = 24.0;

    private readonly DispatcherQueueTimer _hoverGrowTimer;
    private FrameworkElement? _hoveredCard;
    private FrameworkElement? _hoverGrowCard;
    private FrameworkElement? _growCard;

    // ===== 收藏 → 音乐那套展卡：与作品卡/精选页同一套约定（等比放大 + 下面撑开 + 替身交接） =====

    /// <summary>指针离开卡面到挪进浮卡之间的宽限：不给就会在"正要移过去"的那一下把卡收掉。</summary>
    private const int MusicGrowHideGraceMilliseconds = 220;

    private readonly DispatcherQueueTimer _musicGrowTimer;
    private readonly DispatcherQueueTimer _musicGrowHideTimer;
    private readonly DispatcherQueueTimer _musicTick;

    /// <summary>展卡里试听用的那枚播放器：全页一枚，换卡换源、收起停住。</summary>
    private readonly MediaPlayer _musicGrowAudio = new();

    /// <summary>悬停中的那张音乐卡（判"同一张"）、它对应的行，以及浮层此刻压在谁身上（含正在收缩的那张）。</summary>
    private FrameworkElement? _musicGrowFace;
    private UserProfileMusicRow? _musicGrowRow;
    private FrameworkElement? _musicGrowCard;
    private FrameworkElement? _musicClosingCard;

    /// <summary>音乐展卡压住的那枚静态卡面。音乐卡原先收透明时没留引用，换卡交班后旧卡就再也还原不了。</summary>
    private FrameworkElement? _musicCardFace;

    /// <summary>指针此刻在浮卡里（卡面 exit 与浮卡 enter 的先后不定，靠它决定宽限到点要不要真收）。</summary>
    private bool _musicGrowPointerInside;

    /// <summary>这一发浮层动画；以及撑开到位时整张要不要往左挪（顶出窗口那截）。</summary>
    private Storyboard? _musicGrowBoard;
    private Point _musicGrowShift;

    /// <summary>换卡时旧浮层的替身：浮卡只有一枚，被新卡占用就演不出"上一张收回去"这一动。</summary>
    private Storyboard? _musicGhostBoard;
    private FrameworkElement? _musicGhostCard;
    private int _musicGhostVersion;
    private int _musicAnimVersion;
    private bool _musicShowing;
    private bool _musicClosing;
    private bool _musicSeeking;

    /// <summary>这一发浮层动画（展开/收起共用，换卡时先停掉上一发）。</summary>
    private Storyboard? _growBoard;

    /// <summary>这一发里被"撑开"的那两截：Closed 是第一帧的高度，Full 是展开到位的高度。</summary>
    private readonly List<(FrameworkElement Element, string Name, double Closed, double Full)> _growOpenParts = new();

    /// <summary>换卡时旧浮层的替身：GrowFloat 被新卡占用，收缩这一动改打在 GrowGhost 上。</summary>
    private Storyboard? _ghostBoard;

    private int _ghostVersion;

    /// <summary>替身身上那张卡（收缩期间跟着它走，列表滚动了才不会收在半空）。</summary>
    private FrameworkElement? _ghostCard;

    /// <summary>浮层现在是展开的（含弹出动画期间）。收起动画期间为 false，但 GrowHost 还亮着。</summary>
    private bool _growShowing;

    /// <summary>收起动画正在跑。指针在浮层刚离开时就滑到邻卡上，靠它把换卡等待缩短。</summary>
    private bool _growClosing;

    /// <summary>正在收起的那张卡（判"换卡"还是"同一张卡"用）。</summary>
    private FrameworkElement? _growClosingCard;

    /// <summary>动画代次：收起的 Completed 只认自己那一代，别把刚展开的新卡又收掉。</summary>
    private int _growAnimVersion;

    /// <summary>被浮卡压住收透明的那枚卡面（收缩一开始先归位）。</summary>
    private UIElement? _growFace;

    /// <summary>浮卡当前锚在哪一批列表上（换档与换号会换成另一个集合实例，见 OnViewModelPropertyChanged）。</summary>
    private object? _postsBatch;

    /// <summary>收藏夹格子上一轮是不是可见：只在"可见 → 不可见"这一跳作废浮卡。
    /// 夹内页每次取数都会整轮通知（那时它一直是不可见），别把正在浮着的作品卡也掐掉。</summary>
    private bool _folderGridWasVisible;

    // ===== 收藏 → 收藏夹那套展卡：与作品卡/精选页同一套口径，只是封面换 FlipView、额外内容写当前页标题 =====

    private readonly DispatcherQueueTimer _folderGrowTimer;
    private readonly DispatcherQueueTimer _folderGrowHideTimer;

    /// <summary>悬停中的卡、浮层压着的那张卡、正在收缩的那张卡，以及替身跟着谁。</summary>
    private FrameworkElement? _folderGrowFace;
    private FrameworkElement? _folderGrowCard;
    private FrameworkElement? _folderClosingCard;
    private FrameworkElement? _folderGhostCard;
    private UserProfileCollectFolderRow? _folderGrowRow;

    /// <summary>指针此刻在浮卡里（卡面 exit 与浮卡 enter 的先后不定，靠它决定宽限到点要不要真收）。</summary>
    private bool _folderGrowPointerInside;

    private Storyboard? _folderGrowBoard;
    private Storyboard? _folderGhostBoard;
    private int _folderAnimVersion;
    private int _folderGhostVersion;
    private bool _folderShowing;
    private bool _folderClosing;

    /// <summary>这一发浮层要沿 X/Y 挪多少才整张进可见区（卡片被列表某条边切掉时非 0）。</summary>
    private Point _folderShift;

    /// <summary>额外内容那一截撑到位的高，也是它那枚裁窗的高度。</summary>
    private double _folderExtraFull;

    /// <summary>被浮卡压住收透明的那枚卡面。</summary>
    private UIElement? _folderFace;

    /// <summary>热力图那一发"滚到最右"已经排进 dispatcher、还没落地（集合换批会连发几百声，只排一发）。</summary>
    private bool _heatmapScrollPending;

    /// <summary>这一发指标切换的目标档：连点同一项不重演，点回原项只淡回来。</summary>
    private UsageHeatmapMetric _heatmapSwitchTarget = UsageHeatmapMetric.Watch;

    /// <summary>指标切换的代数：连点几项时只让最后那一发收尾（旧那一发回来看到号不对就直接退出）。</summary>
    private int _heatmapSwitchGen;

    /// <summary>上一次点选的档位序号：只用来判过场方向（往右点，新图就从右边进）。</summary>
    private int _heatmapMetricIndex;

    /// <summary>列表宿主（ListPages）此刻挂着哪一张卡列表：四张互斥，换档就是换 Children。</summary>
    private UIElement? _listPage;

    /// <summary>上一次换档时这一档的序号（见 <see cref="ListRank"/>）：只用来判滑入方向。</summary>
    private int _listRank = -1;

    /// <summary>二级页签条当前挂着哪一条（null＝这一档没有二级页签条）。</summary>
    private Grid? _sectionRow;

    /// <summary>二级页签条的自然高（收放动画的终点）：换档要用时现量一次就缓存，不挂 SizeChanged。</summary>
    private double _sectionHeight;

    /// <summary>这一发收放要收掉的那条（展开时为 null）。</summary>
    private Grid? _sectionPrevious;

    /// <summary>收放这 160ms 里挂着 CompositionTarget.Rendering 跟帧更新裁剪（跑完摘掉）。</summary>
    private bool _sectionClipHooked;

    /// <summary>这一发滑入的位移（带符号，正＝从右侧进来）。</summary>
    private double _listSlideOffset;

    /// <summary>换档滑入那一段的裁剪计时器：跑完就摘，不常挂着。</summary>
    private DispatcherQueueTimer? _listClipTimer;

    public UserProfilePage()
    {
        InitializeComponent();

        // 诊断裁剪链（"正文留前几块"与"热力图卡内留前几块"两档）2026-10-21 结案后拆干净了。
        // 那颗点页尾「账号」时的 0xC0000005 定死在"Viewbox 缩放宿主 + 这台 repeater"这棵树上：
        // 标签一枚都不喂、集合一次都不改也必崩 ⇒ 与数据与线程无关；摘掉任一样都确定不崩。
        // 现在外层是定高横向 ScrollView（宽窗不出滚动条、窄窗整年可滚），不碰 Viewbox。
        // 结论与那三步确定结果记在 XAML 上那段注释与仓库笔记里。

        // 热力图的底色全走 ThemeResource，换主题由系统自己重取，不必重建那一年几百个格子。

        // 热力图内容换了一整批（进页/换年/窗口跨档）就把横向偏移摆回最右：
        // 条带右边永远是"今天/那年 12/31"，不主动摆的话 ScrollView 默认停在最左（最旧那几周）。
        ViewModel.Heatmap.Days.CollectionChanged += OnHeatmapDaysChanged;

        // 骨架屏的收放走 XAML 绑定，心跳却起停不了（VisualState 那套只吃 Control），
        // 所以听一声 SkeletonVisibility 的通知，在代码里配一对 Begin/Stop。
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;


        // 换档滑入那一段的裁剪：400ms 后摘掉（要建在 ShowListPage 首次落位之前）
        _listClipTimer = DispatcherQueue.CreateTimer();
        _listClipTimer.Interval = TimeSpan.FromMilliseconds(400);
        _listClipTimer.IsRepeating = false;
        _listClipTimer.Tick += (_, _) =>
        {
            _listClipTimer.Stop();
            ListPages.Clip = null;
        };

        // 四张卡列表里只留当前这一档挂在宿主上（XAML 里四张是先铺好的，这里当场把另外三张摘掉，
        // 首帧不会叠在一起、也不演动画）。之后换页签＝换 Children，滑入动画由 PlayListSlide 手摆。
        ShowListPage(animate: false, ListRank());
        SyncSectionBar(animate: false);

        // 视口高度要等上屏才有值：进页再垫一次
        Loaded += (_, _) => SyncListAreaFill();

        // 收藏夹展卡画在列表之外的 Canvas 上，格子靠 TransformToVisual 一次量定。
        // 页面初打开时列表从空/骨架切到有内容，ExtentHeight 与滚动位置还会再稳一次，
        // 只等 ViewChanged 补位就会先偏一拍（"下沉然后恢复"）。布局一稳定就复量一次。
        PreviewHost.LayoutUpdated += OnPreviewHostLayoutUpdated;

        // 悬停计时器：首次满 0.5 秒才放大，已经浮着一张时滑到邻卡只等 0.1 秒（进每张卡时重设，
        // 同一枚计时器服务整页：同时只可能有一张卡在等）
        _hoverGrowTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _hoverGrowTimer.Interval = TimeSpan.FromMilliseconds(HoverGrowDelayMilliseconds);
        _hoverGrowTimer.IsRepeating = false;
        _hoverGrowTimer.Tick += OnHoverGrowTimerTick;

        // 浮层封面底边那条进度标尺跟着预览走（标尺在模板里，数值由这一支送过去）
        _growVideo.ProgressChanged += OnGrowVideoProgressChanged;

        // 收藏 → 音乐那套展卡：悬停等待（同一枚 0.5 秒口径）+ 离开宽限（给指针挪进浮卡的时间）+ 播放心跳
        _musicGrowTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _musicGrowTimer.Interval = TimeSpan.FromMilliseconds(HoverGrowDelayMilliseconds);
        _musicGrowTimer.IsRepeating = false;
        _musicGrowTimer.Tick += OnMusicGrowTimerTick;

        _musicGrowHideTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _musicGrowHideTimer.Interval = TimeSpan.FromMilliseconds(MusicGrowHideGraceMilliseconds);
        _musicGrowHideTimer.IsRepeating = false;
        _musicGrowHideTimer.Tick += (_, _) =>
        {
            // 宽限到点：指针已经落进浮卡就继续放着，否则收起
            if (_musicGrowPointerInside)
            {
                return;
            }

            HideMusicGrowCard();
        };

        _musicTick = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _musicTick.Interval = TimeSpan.FromMilliseconds(250);
        _musicTick.Tick += (_, _) => UpdateMusicGrowProgress();

        // 收藏夹那套展卡：悬停等待（与作品/音乐同一枚 0.5 秒口径）+ 离开宽限
        _folderGrowTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _folderGrowTimer.Interval = TimeSpan.FromMilliseconds(HoverGrowDelayMilliseconds);
        _folderGrowTimer.IsRepeating = false;
        _folderGrowTimer.Tick += OnFolderGrowTimerTick;

        _folderGrowHideTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _folderGrowHideTimer.Interval = TimeSpan.FromMilliseconds(MusicGrowHideGraceMilliseconds);
        _folderGrowHideTimer.IsRepeating = false;
        _folderGrowHideTimer.Tick += (_, _) =>
        {
            if (!_folderGrowPointerInside)
            {
                HideFolderGrowCard();
            }
        };

        // 音频只有这一枚播放器：换卡先换源，收起就停（不 Disposed——页面是 Required 缓存，来回都复用它）
        // 媒体这几枚事件**不在 UI 线程上**（Media Foundation 的线程回调）。回调里要按名字去浮层那棵
        // 可视树里取控件，跨线程一碰就是 0x8001010E（RPC_E_WRONG_THREAD）——所以一律切回本线程再动。
        _musicGrowAudio.MediaOpened += (_, _) => OnUi(UpdateMusicGrowProgress);
        _musicGrowAudio.MediaFailed += (_, args) =>
        {
            // 参数先在回调线程上读完（args 出了这一发就不能再用），再整块切回 UI 线程
            string detail = $"{args.Error} · {args.ErrorMessage} · {(args.ExtendedErrorCode?.Message ?? "-")}";
            OnUi(() =>
            {
                _musicTick.Stop();
                SetMusicGrowTime("无法读取到对应音频");
                SetMusicGrowGlyph();

                // 地址在、但播放器打不开（CDN 4xx/5xx、格式不认、断网）：把原因留进日志，便于区分是「没地址」还是「地址废了」
                MfLog.Write("app: 音乐试听打不开 " + detail);
            });
        };
        _musicGrowAudio.PlaybackSession.PlaybackStateChanged += (_, _) => OnUi(SetMusicGrowGlyph);
    }

    /// <summary>
    /// 把一件事切到本页所在的 UI 线程上做：媒体那几枚事件是后台线程回调的，
    /// 而浮层元素（找按钮字形、改进度条）只能在 UI 线程上碰。
    /// 页已经不在树上时 <c>TryEnqueue</c> 会落空，正好连"改完再找元素"的竞态一起躲掉。
    /// </summary>
    private void OnUi(Action action)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            action();
            return;
        }

        DispatcherQueue.TryEnqueue(() => action());
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(UserProfileViewModel.SkeletonVisibility)
            or nameof(UserProfileViewModel.ProfileHeaderSkeletonVisibility))
        {
            UpdateSkeletonPulse();
        }

        // 换档（作品/喜欢/历史/收藏/夹内）与换号会换成另一个集合实例：锚着旧卡的浮层与还在缩的替身必须
        // 一起收掉，屏上不许留上一批那张卡。续拉是同一实例往后追加，不该把浮卡打断。
        if (e.PropertyName == nameof(UserProfileViewModel.Posts)
            && !ReferenceEquals(_postsBatch, ViewModel.Posts))
        {
            _postsBatch = ViewModel.Posts;
            DismissAllGrowCardsImmediately();
        }

        // 收藏夹格子收起来（切页签 / 点进某个夹 / 换人）时，压在格子上的那张展卡要当拍消失，
        // 不能一边换列表一边把旧卡缩小演完。这一条同时兜住 OpenFolderAsync 内部那轮同步通知。
        // 必须只认"从可见变不可见"这一跳：夹内页每次续页/刷新都会整轮通知，那时它恒为不可见，
        // 若只看当前值就会把夹内列表里正浮着的那张作品卡也一并掐掉。
        if (e.PropertyName == nameof(UserProfileViewModel.FolderGridVisibility))
        {
            bool visible = ViewModel.FolderGridVisibility == Visibility.Visible;
            if (_folderGridWasVisible && !visible)
            {
                DismissAllGrowCardsImmediately();
            }

            _folderGridWasVisible = visible;
        }

        // 四张卡列表该谁上场由这几条通知定：换页签 / 换二级页签 / 进·退收藏夹 / 换号都会走一轮 NotifyEverything。
        // 序号与列表都没变时 ShowListPage 自己早退，所以一轮几十条通知里最多只换一次 Children、只演一次。
        if (e.PropertyName is nameof(UserProfileViewModel.PostsViewVisibility)
            or nameof(UserProfileViewModel.MixViewVisibility)
            or nameof(UserProfileViewModel.MusicViewVisibility)
            or nameof(UserProfileViewModel.FolderGridVisibility))
        {
            ShowListPage(animate: true, ListRank());
        }

        // 二级页签条跟的是「作品 / 收藏」这两档：换档时收起或展开（程序化换档也不漏）
        if (e.PropertyName is nameof(UserProfileViewModel.IsWorksTab)
            or nameof(UserProfileViewModel.IsFavoriteTab))
        {
            SyncSectionBar(animate: true);
        }
    }

    /// <summary>替身层刚进树的那一刻补一次心跳：Begin 要打在已加载的元素上，早一步是哑的。</summary>
    private void OnSkeletonHostLoaded(object sender, RoutedEventArgs e) => UpdateSkeletonPulse();

    /// <summary>两层替身（列表与头部）共用一根心跳：任一层在亮就得转。</summary>
    private bool SkeletonAnyVisible =>
        ViewModel.SkeletonVisibility == Visibility.Visible
        || ViewModel.ProfileHeaderSkeletonVisibility == Visibility.Visible;

    private void UpdateSkeletonPulse()
    {
        if (SkeletonAnyVisible)
        {
            if (_skeletonActive)
            {
                // 空窗期里 NotifyEverything 一轮能发好几遍，重复 Begin 会把心跳一直顶回起点，
                // 看着就像不呼吸；已经在跑就什么都不做。
                return;
            }

            _skeletonActive = true;
            BeginSkeletonPulse();
        }
        else
        {
            StopSkeletonPulse();
        }
    }

    private void BeginSkeletonPulse()
    {
        _skeletonPulse ??= BuildSkeletonPulse();
        _skeletonPulse.Begin();
    }

    /// <summary>
    /// 呼吸的两层替身（列表 + 头部）共用一套参数、各打一层，见 <see cref="BuildFade"/>。
    /// 起停由 <see cref="UpdateSkeletonPulse"/> 管，一圈 <see cref="SkeletonPulseCycleMs"/>ms。
    /// </summary>
    private Storyboard BuildSkeletonPulse()
        => new() { Children = { BuildFade(SkeletonHost), BuildFade(HeaderSkeletonHost) } };

    /// <summary>
    /// 一层替身的呼吸：曲线走 WinUI 3 官方"现有元素 点到点"那条三次贝塞尔 (0.55,0.55,0,1)，
    /// 透明度只在 0.45↔1 之间走，一圈 <see cref="SkeletonPulseCycleMs"/>ms（单腿一半），与精选页那枚骨架屏同拍。
    /// 写成 0→半圈→整圈三段关键帧而不是 DoubleAnimation+AutoReverse：AutoReverse 在 Uno 没实现
    /// （白多一条 Uno0001），显式回环也不依赖"倒放"这种系统没给的行为。
    /// 一枚 KeySpline 只喂一条关键帧、一条 Timeline 只打一个目标——动画零件一次一用，
    /// 共享实例第二发就抛 ArgumentException（Value does not fall within the expected range），
    /// 与精选页 GrowTimeline 同一口径。
    /// </summary>
    private static DoubleAnimationUsingKeyFrames BuildFade(FrameworkElement target)
    {
        var fade = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(SkeletonPulseCycleMs),
            RepeatBehavior = RepeatBehavior.Forever,
        };

        fade.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
            Value = 0.45,
        });
        fade.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(SkeletonPulseCycleMs / 2)),
            Value = 1,
            KeySpline = new KeySpline { ControlPoint1 = new Point(0.55, 0.55), ControlPoint2 = new Point(0, 1) },
        });
        fade.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(SkeletonPulseCycleMs)),
            Value = 0.45,
            KeySpline = new KeySpline { ControlPoint1 = new Point(0.55, 0.55), ControlPoint2 = new Point(0, 1) },
        });

        Storyboard.SetTarget(fade, target);
        Storyboard.SetTargetProperty(fade, "Opacity");
        return fade;
    }

    private void StopSkeletonPulse()
    {
        if (!_skeletonActive)
        {
            return;
        }

        _skeletonActive = false;
        _skeletonPulse?.Stop();

        // Stop 会把 HoldEnd 的属性撒回基准，两层各钉一次，收完不留半透明的那层
        SkeletonHost.Opacity = 1;
        HeaderSkeletonHost.Opacity = 1;
    }

    /// <summary>
    /// 热力图右边那颗年份选项。走事件而不是 <c>x:Bind Mode=TwoWay</c> 顶 <c>SelectedItem</c>：
    /// 年份集合刷新（换号、账本跨年）会让选项被程序改选一次，两条路并存就是一场自转——
    /// <c>SelectYear</c> 那头也按"与当前相同就当没这回事"再收一道。
    /// sender 必须写 <c>object</c>：ComboBox.SelectionChanged 是老式委托
    /// <c>SelectionChangedEventHandler(object, SelectionChangedEventArgs)</c>，第一个参数不认具体类型
    /// （写成 ComboBox 就是实测那条 CS0123）；上面 <see cref="OnTabChanged"/> 能写 SelectorBar，
    /// 是因为那个事件走的是 TypedEventHandler&lt;TSender,TArgs&gt;。
    /// </summary>
    private void OnHeatmapYearSelected(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedItem: int year })
        {
            ViewModel.Heatmap.SelectYear(year);
        }
    }

    /// <summary>
    /// 热力图顶上那排指标（观看时长 / 点赞 / 收藏 / 评论 / 转发）。换一项就让 VM 重画同一年的条带，
    /// 并演一段过场：旧图淡出、往点选方向退 10px → 等新那一批格子真正落地 → 从另一侧 10px 淡入。
    /// 用条目 <c>Tag</c> 里的枚举名认档，不靠序号——XAML 顺序改了也不会把点赞画成收藏。
    /// 事件走 <c>TypedEventHandler&lt;SelectorBar, …&gt;</c>，第一个参数可以写具体类型（与 OnTabChanged 同）。
    /// </summary>
    private async void OnHeatmapMetricChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if ((sender.SelectedItem as FrameworkElement)?.Tag is not string tag
            || !Enum.TryParse(tag, out UsageHeatmapMetric metric))
        {
            return;
        }

        int index = sender.Items.IndexOf(sender.SelectedItem);
        bool forward = index >= _heatmapMetricIndex;
        _heatmapMetricIndex = Math.Max(index, 0);

        if (metric == _heatmapSwitchTarget)
        {
            return;   // 同一项连点：不重演
        }

        _heatmapSwitchTarget = metric;
        int gen = ++_heatmapSwitchGen;

        if (metric == ViewModel.Heatmap.Metric)
        {
            // 点回“正在画的那一项”（多半是上一发还没落地）：不换账，只把画面淡回来
            await RestoreHeatmapAsync(gen);
            return;
        }

        await AnimateHeatmapSwitchAsync(metric, forward, gen);
    }

    /// <summary>
    /// 换指标那一发过场。用 <c>UIElement.OpacityTransition</c> / <c>TranslationTransition</c> 的隐式过渡：
    /// 只改 Opacity 与 Translation，值一变自己就animate；中途又点别的一项时从当前值接着走，不跳帧。
    /// 格子仍是原来那台 repeater——不碰 Viewbox 那条 0xC0000005 老坑。
    /// </summary>
    private async Task AnimateHeatmapSwitchAsync(UsageHeatmapMetric metric, bool forward, int gen)
    {
        const int OutMs = 100;
        const int InMs = 170;
        float outX = forward ? -10f : 10f;

        SetHeatmapTransitions(OutMs);
        HeatmapScroll.Opacity = 0;
        HeatmapSummary.Opacity = 0;
        HeatmapScroll.Translation = new Vector3(outX, 0, 0);

        await Task.Delay(OutMs);
        if (gen != _heatmapSwitchGen)
        {
            return;   // 又点了别的一项：让新那一发收尾，这里不再碰画面
        }

        // 等这一本账真的换上来（RefreshAsync 落地才发 Applied）——不能拿上一本的格子先亮一下
        Task applied = WaitForHeatmapAppliedAsync(metric);
        ViewModel.Heatmap.SelectMetric(metric);
        await applied;
        if (gen != _heatmapSwitchGen)
        {
            return;
        }

        // 入场位在另一侧：此刻不可见，先把 Translation 跳过去再开过渡，
        // 免得把“退场位 → 入场位”那一段横移也演出来。
        HeatmapScroll.TranslationTransition = null;
        HeatmapScroll.Translation = new Vector3(-outX, 0, 0);
        SetHeatmapTransitions(InMs);
        HeatmapScroll.Opacity = 1;
        HeatmapSummary.Opacity = 1;
        HeatmapScroll.Translation = new Vector3(0, 0, 0);

        await Task.Delay(InMs);
        if (gen != _heatmapSwitchGen)
        {
            return;
        }

        FinishHeatmapSwitch();
    }

    /// <summary>点回正在画的那一项：不换账，把画面从半透明/偏出去的位置淡回原位。</summary>
    private async Task RestoreHeatmapAsync(int gen)
    {
        const int Ms = 150;
        SetHeatmapTransitions(Ms);
        HeatmapScroll.Opacity = 1;
        HeatmapSummary.Opacity = 1;
        HeatmapScroll.Translation = new Vector3(0, 0, 0);

        await Task.Delay(Ms);
        if (gen != _heatmapSwitchGen)
        {
            return;
        }

        FinishHeatmapSwitch();
    }

    /// <summary>过场收尾：把过渡摘掉（平日换年、拖窗沿改宽不该跟着演动画），位置钉回原点。</summary>
    private void FinishHeatmapSwitch()
    {
        ClearHeatmapTransitions();
        HeatmapScroll.Opacity = 1;
        HeatmapSummary.Opacity = 1;
        HeatmapScroll.Translation = new Vector3(0, 0, 0);
        _heatmapSwitchTarget = ViewModel.Heatmap.Metric;
    }

    /// <summary>给热力图那两截挂上隐式过渡（淡入淡出 + 位移）。</summary>
    private void SetHeatmapTransitions(int milliseconds)
    {
        TimeSpan duration = TimeSpan.FromMilliseconds(milliseconds);
        HeatmapScroll.OpacityTransition = new ScalarTransition { Duration = duration };
        HeatmapSummary.OpacityTransition = new ScalarTransition { Duration = duration };
        HeatmapScroll.TranslationTransition = new Vector3Transition { Duration = duration };
    }

    private void ClearHeatmapTransitions()
    {
        HeatmapScroll.OpacityTransition = null;
        HeatmapSummary.OpacityTransition = null;
        HeatmapScroll.TranslationTransition = null;
    }

    /// <summary>等这一条指标的重算真正落地（<see cref="UsageHeatmapViewModel.Applied"/>）。
    /// 万一那一发被顶掉或账本读不出来，最多等 500ms——宁可早一点淡入，也不让图一直停在看不见。</summary>
    private async Task WaitForHeatmapAppliedAsync(UsageHeatmapMetric metric)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnApplied(object? sender, UsageHeatmapMetric applied)
        {
            if (applied == metric)
            {
                done.TrySetResult();
            }
        }

        ViewModel.Heatmap.Applied += OnApplied;
        try
        {
            await Task.WhenAny(done.Task, Task.Delay(500));
        }
        finally
        {
            ViewModel.Heatmap.Applied -= OnApplied;
        }
    }

    /// <summary>
    /// 热力图那张卡量到宽了：把可用宽交给 <see cref="UsageHeatmapViewModel.SetAvailableWidth"/>——
    /// 宽窗换成"往左画几周"，窄窗换成"整年照建、条带比视口宽、交给 ScrollView 滚"。
    /// 这是"界面尺寸的出处"唯一进热力图 ViewModel 的一道口子——格子固定 16 DIP 不缩放，
    /// 宽度只决定画几天与滚不滚（2026-10-22 口述"左边空缺的继续用过去的事格子填充"，
    /// 2026-11-26 口述"宽度不够显示一年时，使用 scrollview 的滚动来展示剩余部分"），
    /// 纯 XAML 那头表达不了这两件事，只能报个数进去；列数没变时 VM 那头不重建格子，只对一次 ScrollView 的宽。
    /// 量完还要把横向偏移摆回最右：窗口一窄，ScrollView 的视口变了，停在旧偏移就不再贴右。
    /// 事件是老式 <c>SizeChangedEventHandler(object, SizeChangedEventArgs)</c>，sender 只能写 object。
    /// </summary>
    private void OnHeatmapSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ViewModel.Heatmap.SetAvailableWidth(e.NewSize.Width);
        QueueHeatmapScrollToEnd();
    }

    /// <summary>热力图那一批格子换完（进页 / 换年 / 窗口跨档）后把横向偏移摆回最右。
    /// 集合是"Clear + 逐条 Add"，会连发几百声 <c>CollectionChanged</c>：只排一发、排过了就不再排。
    /// 排到下一拍再量：集合刚换完还没排版时 <c>ScrollableWidth</c> 还是旧值，先 <c>UpdateLayout()</c> 逼一次。</summary>
    private void OnHeatmapDaysChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueHeatmapScrollToEnd();

    /// <summary>进树时补一发落位：页面是缓存页，集合可能在上一次离树期间就换好了，
    /// 那一批的 <c>CollectionChanged</c> 因未加载被跳过，回到树里要靠这一发把偏移摆回最右。</summary>
    private void OnHeatmapScrollLoaded(object sender, RoutedEventArgs e) => QueueHeatmapScrollToEnd();

    private void QueueHeatmapScrollToEnd()
    {
        if (_heatmapScrollPending)
        {
            return;
        }

        _heatmapScrollPending = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _heatmapScrollPending = false;
            if (!HeatmapScroll.IsLoaded)
            {
                return;
            }

            HeatmapScroll.UpdateLayout();
            double end = HeatmapScroll.ScrollableWidth;
            if (end > 0)
            {
                // 落位不要动画：这是"一进页右边就是今天"，不是用户按了一下。
                HeatmapScroll.ScrollTo(end, 0, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
            }
        });
    }

    /// <summary>共享设置 VM（统一音量的音乐那路就读它）。</summary>
    private static ViewModels.AppSettingsViewModel AppSettings() =>
        ((App)Application.Current).ViewModel.AppSettingsVM;

    /// <summary>音乐卡展开试听没有音量条：试听播放器直接吃音乐路的生效系数（总闸 × 副开关 × 音乐音量）。</summary>
    private void ApplyMusicGrowVolume() => _musicGrowAudio.Volume = Math.Clamp(AppSettings().MusicFactor, 0.0, 1.0);

    /// <summary>设置页改了总闸/音乐副开关/音乐音量：展开卡正在响的话实时跟上。
    /// 作品浮卡那枚声音开关（VideoPreviewSoundOn）变了也在这里摆一次图标——同一份 VM 监听，不另挂。</summary>
    private void OnSoundSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ViewModels.AppSettingsViewModel.SoundOn)
            or nameof(ViewModels.AppSettingsViewModel.MasterVolume)
            or nameof(ViewModels.AppSettingsViewModel.MusicSoundOn)
            or nameof(ViewModels.AppSettingsViewModel.MusicVolume))
        {
            ApplyMusicGrowVolume();
        }

        if (e.PropertyName == nameof(ViewModels.AppSettingsViewModel.VideoPreviewSoundOn))
        {
            SyncGrowSoundIcon();
        }
    }

    /// <summary>作品浮卡右下角声音开关的图标口径：开 E767（Volume）、静音 E74F（Mute，与精选页同一枚）。</summary>
    private void SyncGrowSoundIcon()
    {
        if (FindByName(GrowFloat, "GrowSoundIcon") is FontIcon icon)
        {
            icon.Glyph = AppSettings().VideoPreviewSoundOn ? "\uE767" : "\uE74F";
        }
    }

    /// <summary>
    /// 点作品浮卡右下角的声音开关：只切预览出不出声。写的是卡片自己的独立开关
    /// （VideoPreviewSoundOn，随 settings.json 跨启动记住），<b>不写</b> VideoVolume——
    /// 播放页的音量条/静音钮不被卡片牵动；预览出声时的音量大小仍跟视频那路
    /// （播放页调音量，卡片跟着变）。Tapped 在这里截住，不冒到浮层那枚"点卡进播放页"。
    /// </summary>
    private void OnGrowSoundTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;

        ViewModels.AppSettingsViewModel vm = AppSettings();
        vm.VideoPreviewSoundOn = !vm.VideoPreviewSoundOn;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        // 页面被 Frame 缓存（NavigationCacheMode=Required）：换人/重进都算新的一趟，
        // 上一趟的预取结论不能留着判这一趟的入口。
        _relationProbeGen++;
        _relationProbe = null;
        RelationBlockedTip.IsOpen = false;

        // 统一音量：进页按当前设置定音，页内监听设置页改动；离页成对解挂（页面被 Frame 缓存，别拉常驻）
        ApplyMusicGrowVolume();
        AppSettings().PropertyChanged += OnSoundSettingsChanged;

        if (e.Parameter is UserProfileArgs { Self: true })
        {
            if (_selfLoaded && !_selfStale)
            {
                // 同一趟本人主页重复进来：保住已翻到的页与滚动，只把热力图对一遍最新账本，
                // 再向服务端取一发资料 + 第一页。当前档若是盘上快照铺的占位，VM 会以这一发整档重建。
                ViewModel.RefreshUsageHeatmap();
                _ = ViewModel.RefreshAsync();
                return;
            }

            _selfLoaded = true;
            _selfStale = false;
            _secUid = string.Empty;
            _ = ViewModel.LoadSelfAsync();
            return;
        }

        _selfLoaded = false;
        string secUid = e.Parameter switch
        {
            UserProfileArgs a => a.SecUid,
            string s => s,
            _ => string.Empty,
        };

        if (secUid.Length == 0)
        {
            return;
        }

        if (string.Equals(secUid, _secUid, StringComparison.Ordinal))
        {
            // 同一个人重复进来：已翻到的页与滚动都保住（本次会话真取过的档只补新条目）；
            // 若这一档还是盘上快照铺的占位，则以服务端第一页整档重建。
            _ = ViewModel.RefreshAsync();
            StartRelationProbe(secUid);   // 对方可能刚改过隐私，结论要重问一次
            return;
        }

        _secUid = secUid;
        _ = ViewModel.LoadAsync(secUid);
        StartRelationProbe(secUid);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        AppSettings().PropertyChanged -= OnSoundSettingsChanged;
        RelationBlockedTip.IsOpen = false;

        // 浮卡是"会自己跑"的那几样之一：离页时把等待、浮层、替身与预览源一起收干净，
        // 否则缓存页（NavigationCacheMode=Required）回场时屏上还挂着上一趟那张卡。
        // 整页都走了，不演收起动画 —— 动画的落点（底下那张卡）已经不在这一页。
        DismissAllGrowCardsImmediately();
    }

    /// <summary>
    /// 登录/退出后由主窗口喊一声：本人主页要按新会话重取，不能还挂着上一个号的资料。
    /// 页面不在前台时只记脏，等下次导航回来自动重载（保住"看视频看到一半退出登录"那条路）。
    /// </summary>
    public void MarkSelfProfileStale() => _selfStale = true;

    public void ReloadSelfProfile()
    {
        if (_selfLoaded)
        {
            _selfStale = false;
            _ = ViewModel.LoadSelfAsync();
        }
    }

    private void OnLoginRequested(object sender, RoutedEventArgs e) => LoginRequested?.Invoke();

    /// <summary>滚到底（留 600px 提前量，照搜索页那档）就续当前这一页签的下一页。</summary>
    private void OnScrollChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        // 浮层与替身都不在滚动面里：列表一动就补一次位，收缩的那一秒才跟着卡片走，不会收在半空
        RepositionGrowOverlays();
        RepositionMusicGrowOverlays();
        RepositionFolderGrowOverlays();

        // 滚动即收：指针未必还压在哪张卡上，悬停态与浮卡一起归位
        ClearHoveredCard();

        double room = PageScroll.ScrollableHeight - PageScroll.VerticalOffset - PageScroll.ViewportHeight;
        if (room < 600)
        {
            _ = ViewModel.LoadMoreAsync();
        }
    }

    private void OnTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        DismissAllGrowCardsImmediately();   // 换页签：列表整档作废，浮卡当拍消失，不演缩小
        UserProfileTab tab = ReferenceEquals(sender.SelectedItem, WatchLaterTabItem)
            ? UserProfileTab.WatchLater
            : ReferenceEquals(sender.SelectedItem, HistoryTabItem)
                ? UserProfileTab.History
                : ReferenceEquals(sender.SelectedItem, FavoriteTabItem)
                    ? UserProfileTab.Favorite
                    : ReferenceEquals(sender.SelectedItem, LikesTabItem)
                        ? UserProfileTab.Likes
                        : ReferenceEquals(sender.SelectedItem, RecommendTabItem)
                            ? UserProfileTab.Recommend
                            : UserProfileTab.Works;
        _ = ViewModel.SelectTabAsync(tab);
    }

    private void OnSectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        DismissAllGrowCardsImmediately();
        UserProfileSection section = ReferenceEquals(sender.SelectedItem, SeriesSectionItem)
            ? UserProfileSection.Series
            : ReferenceEquals(sender.SelectedItem, MixSectionItem)
                ? UserProfileSection.Mix
                : UserProfileSection.Posts;
        _ = ViewModel.SelectSectionAsync(section);
    }

    private void OnFavoriteSectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        DismissAllGrowCardsImmediately();
        UserFavoriteSection section = ReferenceEquals(sender.SelectedItem, FavoriteVideosSectionItem)
            ? UserFavoriteSection.Videos
            : ReferenceEquals(sender.SelectedItem, FavoriteMusicSectionItem)
                ? UserFavoriteSection.Music
                : ReferenceEquals(sender.SelectedItem, FavoriteCompilationSectionItem)
                    ? UserFavoriteSection.Compilation
                    : ReferenceEquals(sender.SelectedItem, FavoritePlayletSectionItem)
                        ? UserFavoriteSection.Playlet
                        : UserFavoriteSection.Folders;
        _ = ViewModel.SelectFavoriteSectionAsync(section);
    }

    /// <summary>
    /// 当前这一档在页签里的位置：一级页签按栏里的次序排（作品 0 / 推荐 10 / 喜欢 20 / 收藏 30 /
    /// 历史 40 / 稍后再看 50），「作品」「收藏」下的二级页签接着自己那一档往下数。
    /// 只用来比大小定滑入方向，不参与任何取数——序号撞不上，才敢拿它当"同一档"的判据。
    /// </summary>
    private int ListRank()
    {
        if (ViewModel.IsWorksTab)
        {
            return Math.Max(0, SectionsBar.Items.IndexOf(SectionsBar.SelectedItem));
        }

        if (ViewModel.IsFavoriteTab)
        {
            return 30 + Math.Max(0, FavoriteSectionsBar.Items.IndexOf(FavoriteSectionsBar.SelectedItem));
        }

        return ViewModel.IsRecommendTab ? 10
            : ViewModel.IsLikesTab ? 20
            : ViewModel.IsHistoryTab ? 40
            : ViewModel.IsWatchLaterTab ? 50
            : 0;
    }

    /// <summary>
    /// 把当前该摆的那张卡列表换进 <see cref="ListPages"/>。只有换 Children 这一拍才会触发 XAML 上挂的
    /// 内容转场预设（<c>ContentThemeTransition</c>）——所以同一张列表换档（作品↔推荐↔喜欢…）也要先摘再挂，
    /// 动画才有得演。方向按两档的序号比大小：往后换从右侧滑进来、往回换从左侧（与视频页右侧面板同一口径）。
    /// 序号与列表都没变就直接返回：初始化那一发 SelectionChanged 不会把首帧再演一遍。
    /// </summary>
    private void ShowListPage(bool animate, int rank)
    {
        UIElement next = ViewModel.MixViewVisibility == Visibility.Visible
            ? MixesList
            : ViewModel.MusicViewVisibility == Visibility.Visible
                ? MusicsList
                : ViewModel.FolderGridVisibility == Visibility.Visible
                    ? FoldersList
                    : PostsList;

        if (rank == _listRank && ReferenceEquals(next, _listPage))
        {
            return;
        }

        // 序号变大＝往后点（从右侧进）；同序号的只有收藏夹那一处钻取——进夹内算往后、退回夹列表算往回
        bool forward = _listRank < 0 || rank > _listRank || (rank == _listRank && !ReferenceEquals(next, FoldersList));
        _listRank = rank;

        // 距离按宿主当下的宽度取（窄了也不至于只挪几像素）；正＝从右侧进来，负＝从左侧
        double distance = Math.Clamp(ListPages.ActualWidth * 0.18, 24, 72);
        _listSlideOffset = animate && IsLoaded ? (forward ? distance : -distance) : 0;

        ListPages.Children.Clear();
        ListPages.Children.Add(next);
        _listPage = next;

        if (_listSlideOffset != 0)
        {
            PlayListSlide(_listSlideOffset);
            PlayEmptyHintEnter(_listSlideOffset);
        }

        SyncListAreaFill();

        // 这一档有没有二级页签条：有就展开、没有就收下去
        SyncSectionBar(animate: true);
    }

    /// <summary>
    /// 这一档有没有二级页签条（作品 › / 收藏 ›）：有就展开、没有就收下去。
    /// 直接 Collapsed 会让下面整块瞬移一条页签条的高度——看着像页面自己往上滚了一下，所以摊成 160ms：
    /// 展开＝先挂上再长高，收起＝先收矮再撤掉；两条都有条的档之间换（作品 ↔ 收藏）同高，直接换人、不演。
    /// 自然高在换档这一刻现量（<c>UpdateLayout()</c> 逼一次布局），不再靠 SizeChanged 常量。
    /// </summary>
    private void SyncSectionBar(bool animate)
    {
        Grid? next = ViewModel.IsWorksTab ? WorksSectionsRow
            : ViewModel.IsFavoriteTab ? FavoritesSectionsRow
            : null;

        if (ReferenceEquals(next, _sectionRow))
        {
            return;
        }

        Grid? previous = _sectionRow;
        _sectionRow = next;

        if (next is not null)
        {
            next.Visibility = Visibility.Visible;
            if (_sectionHeight <= 0)
            {
                next.UpdateLayout();
                _sectionHeight = next.ActualHeight > 0 ? next.ActualHeight : 54;
            }
        }

        // 两条都有：同高，直接换人
        if (previous is not null && next is not null)
        {
            previous.Visibility = Visibility.Collapsed;
            SectionsHost.Height = double.NaN;
            StopSectionAnimation();
            return;
        }

        if (!animate || !IsLoaded || _sectionHeight <= 0)
        {
            previous?.Visibility = Visibility.Collapsed;
            SectionsHost.Height = next is null ? 0 : double.NaN;
            return;
        }

        StopSectionAnimation();

        double from = SectionsHost.ActualHeight;
        if (from <= 0)
        {
            from = previous is not null ? _sectionHeight : 0;
        }

        double to = next is not null ? _sectionHeight : 0;
        if (Math.Abs(to - from) < 0.5)
        {
            previous?.Visibility = Visibility.Collapsed;
            SectionsHost.Height = next is null ? 0 : double.NaN;
            return;
        }

        // 起点就是当下的高度（XAML 里只写时长/缓动，终点 To 现填）
        _sectionPrevious = previous;
        SectionsHost.Height = from;
        ((DoubleAnimation)SectionBarGrow.Children[0]).To = to;

        SectionBarGrow.Stop();
        Storyboard.SetTarget(SectionBarGrow.Children[0], SectionsHost);
        SectionBarGrow.Completed -= OnSectionGrowCompleted;
        SectionBarGrow.Completed += OnSectionGrowCompleted;
        BeginSectionClip();
        SectionBarGrow.Begin();
    }

    private void StopSectionAnimation()
    {
        SectionBarGrow.Stop();
        _sectionPrevious = null;
        EndSectionClip();
    }

    private void OnSectionGrowCompleted(object? sender, object e)
    {
        SectionBarGrow.Stop();
        _sectionPrevious?.Visibility = Visibility.Collapsed;
        _sectionPrevious = null;
        SectionsHost.Height = _sectionRow is null ? 0 : double.NaN;   // 展开态回 Auto，跟着内容走
        EndSectionClip();
    }

    /// <summary>
    /// 收放这 160ms 里按帧把宿主裁剪框摆成它当下的尺寸（收矮时那条要跟着被切掉）。
    /// 只在动画期间挂，平时不挂——常挂在改窗口尺寸时每帧重裁，列表项会闪。
    /// </summary>
    private void BeginSectionClip()
    {
        if (_sectionClipHooked)
        {
            return;
        }

        _sectionClipHooked = true;
        CompositionTarget.Rendering += OnSectionClipFrame;
    }

    private void OnSectionClipFrame(object? sender, object e)
    {
        SectionsHost.Clip = SectionsHost.ActualWidth > 0 && SectionsHost.ActualHeight > 0
            ? new RectangleGeometry { Rect = new Rect(0, 0, SectionsHost.ActualWidth, SectionsHost.ActualHeight) }
            : null;
    }

    private void EndSectionClip()
    {
        if (!_sectionClipHooked)
        {
            return;
        }

        _sectionClipHooked = false;
        CompositionTarget.Rendering -= OnSectionClipFrame;
        SectionsHost.Clip = null;
    }

    /// <summary>
    /// 空档那行「暂无内容」跟列表同一发、同一方向进场（手摆，参数与 <see cref="PlayListSlide"/> 一致）。
    /// 空档时列表本身是空的（高度 0），动画落在这一行上才看得见；非空档这里是空操作。
    /// </summary>
    private void PlayEmptyHintEnter(double offset)
    {
        if (offset == 0 || EmptyHint.Visibility != Visibility.Visible
            || EmptyHintHost.ActualWidth <= 0 || EmptyHintHost.ActualHeight <= 0)
        {
            return;
        }

        // 横移会画到页面留白上：这一发期间把宿主裁上，跑完摘掉
        EmptyHintHost.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, EmptyHintHost.ActualWidth, EmptyHintHost.ActualHeight),
        };

        EmptyHintSlide.X = offset;
        EmptyHint.Opacity = 0;

        EmptyHintEnter.Stop();
        Storyboard.SetTarget(EmptyHintEnter.Children[0], EmptyHintSlide);
        Storyboard.SetTarget(EmptyHintEnter.Children[1], EmptyHint);
        EmptyHintEnter.Completed -= OnEmptyHintCompleted;
        EmptyHintEnter.Completed += OnEmptyHintCompleted;
        EmptyHintEnter.Begin();
    }

    private void OnEmptyHintCompleted(object? sender, object e)
    {
        EmptyHintEnter.Stop();
        EmptyHint.Opacity = 1;
        EmptyHintSlide.X = 0;
        EmptyHintHost.Clip = null;
    }

    /// <summary>
    /// 换档滑入：新列表横向从 ±distance 补到 0、同时淡入，250ms 缓出。
    /// 不用 <c>ChildrenTransitions</c> 里的 ContentThemeTransition——那枚在这页（虚拟化列表 + 宽度连续变化）
    /// 上会让卡片在改窗口尺寸时频闪（已二分到它，见 HANDOVER）；手摆这一发只在换档那一拍跑。
    /// </summary>
    private void PlayListSlide(double offset)
    {
        ShowListClip();

        // 起点先摆好（XAML 里只写"补到 0 / 淡到 1"）
        ListPageSlide.X = offset;
        ListPages.Opacity = 0;

        ListSlideIn.Stop();
        Storyboard.SetTarget(ListSlideIn.Children[0], ListPageSlide);
        Storyboard.SetTarget(ListSlideIn.Children[1], ListPages);
        ListSlideIn.Completed -= OnListSlideCompleted;
        ListSlideIn.Completed += OnListSlideCompleted;
        ListSlideIn.Begin();
    }

    private void OnListSlideCompleted(object? sender, object e)
    {
        ListSlideIn.Stop();
        ListPages.Opacity = 1;
        ListPageSlide.X = 0;
    }

    /// <summary>
    /// 列表区垫一屏：换到没有项（或只有一两张卡）的档时，内容比视口矮，ScrollViewer 会把垂直偏移
    /// 夹回去——表现就是切档时页面自己往上滚一下。把这一块的最小高度钉在视口高度上就不塌了。
    /// 只在「进页 / 换档」这两拍算，不挂 SizeChanged。
    /// </summary>
    private void SyncListAreaFill()
    {
        double viewport = PageScroll.ViewportHeight;
        if (viewport > 0)
        {
            ListArea.MinHeight = viewport;
        }
    }

    /// <summary>滑入那一两帧会画到页面留白上：只在换档这一段裁，400ms 后由 _listClipTimer 摘掉。</summary>
    private void ShowListClip()
    {
        if (ListPages.ActualWidth <= 0 || ListPages.ActualHeight <= 0)
        {
            return;
        }

        ListPages.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, ListPages.ActualWidth, ListPages.ActualHeight),
        };
        _listClipTimer?.Stop();
        _listClipTimer?.Start();
    }

    /// <summary>点收藏夹卡：换到那一夹的夹内列表（同一张卡模板，游标从头）。</summary>
    private void OnFolderClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || id.Length == 0)
        {
            return;
        }

        UserProfileCollectFolderRow? row = ViewModel.CollectFolders.FirstOrDefault(
            r => string.Equals(r.Id, id, StringComparison.Ordinal));
        if (row is not null)
        {
            // 格子这一拍就要换成夹内列表，浮卡不能带着旧封面在这上面演缩小
            DismissAllGrowCardsImmediately();
            _ = ViewModel.OpenFolderAsync(row);
        }
    }

    /// <summary>夹内列表退回收藏夹格子：账面还在，不重取。</summary>
    private void OnFolderBackClick(object sender, RoutedEventArgs e)
    {
        DismissAllGrowCardsImmediately();
        ViewModel.CloseFolder();
    }

    /// <summary>
    /// 点收藏音乐卡进音乐页：只认一个参数 music_id，卡上的 <see cref="UserProfileMusicRow.Id"/> 就是它
    /// （mc_list 的 id_str 与 music/detail 回包的 id_str 实测逐字同值）。
    /// 封面与音频一起带过去：封面当垫图，音频是 mc_list 每枚自带的 play_url ——「原声」的 music/detail
    /// 不给播放地址，没这一枚进页就只有壳没声。
    /// </summary>
    private void OnMusicClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || id.Length == 0)
        {
            return;
        }

        UserProfileMusicRow? row = ViewModel.Musics.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
        if (row is null)
        {
            return;
        }

        DismissAllGrowCardsImmediately();
        MusicDetailPage.Open(Frame, row.Id, row.Music.Cover, row.Music.Play);
    }

    /// <summary>点作品卡进视频页：上下文就用主页已经翻到的这批，滚轮能在里头前后切（照搜索页那条）。</summary>
    private void OnPostClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || id.Length == 0)
        {
            return;
        }

        UserProfilePostRow? row = ViewModel.Posts.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
        if (row is null)
        {
            return;
        }

        DismissAllGrowCardsImmediately();
        OpenRow(row);
    }

    /// <summary>把一行交给标准播放页（点卡面与点浮卡共用这一条路，上下文都是本页当前这批）。</summary>
    private void OpenRow(UserProfilePostRow row)
    {
        List<SharedVideoRef> context = ViewModel.Posts
            .Where(r => r.Id.Length > 0)
            .Select(r => new SharedVideoRef(r.Id, null))
            .ToList();

        VideoEntry entry = VideoEntry.From(row.Card);
        // 历史档带回了官方 play_progress（毫秒）；设置里开着「从观看历史继续播放」就把它交给播放页，
        // 由舞台在装源前塞进进度表，MediaOpened 后按同一条回跳链恢复。其它档的 ProgressMs 是 0。
        if (row.ProgressMs > 0 && AppSettings().HistoryResume)
        {
            entry = entry with { StartPositionMs = (int)Math.Min(row.ProgressMs, int.MaxValue) };
        }

        if (!Frame.Navigate(typeof(SharedVideoPage), new SharedVideoArgs(entry, null, context)))
        {
            MfLog.Write("app: 主页点开后导航失败 " + row.Id);
        }
    }

    /// <summary>简介「更多 / 收起」：MaxLines 3 ↔ 不限（0）。</summary>
    private void OnSignatureToggle(object sender, RoutedEventArgs e) => ViewModel.ToggleSignature();

    /// <summary>关注数 → 关注列表。点之前先问预取结论：对方设了隐私就在本页提示，不进二级页面。</summary>
    private async void OnFollowingListClick(object sender, RoutedEventArgs e) =>
        await OpenRelationListAsync(sender, followers: false);

    /// <summary>粉丝数 → 粉丝列表。口径同关注档。</summary>
    private async void OnFollowersListClick(object sender, RoutedEventArgs e) =>
        await OpenRelationListAsync(sender, followers: true);

    /// <summary>
    /// 进他人主页时两张名单已经在预取了（<see cref="StartRelationProbe"/>）。这里等那一发结论：
    /// 隐私不可见 → 就地弹系统 TeachingTip，不导航；能看 → 把整枚预取连同第一页交给二级页面。
    /// 预取还没回来也会跟着它等完，所以不会出现"点早了就漏判、跳进去才看到空态"。
    /// </summary>
    private async Task OpenRelationListAsync(object sender, bool followers)
    {
        if (_openingRelation)
        {
            return;
        }

        _openingRelation = true;
        try
        {
            // 自己的主页没有预取（也不存在"对方隐私"），照旧直接进
            RelationListProbe? probe = IsSelfProfile ? null : _relationProbe;
            int gen = _relationProbeGen;

            if (probe is not null)
            {
                RelationListProbe.Outcome outcome = await probe.GetAsync(followers);
                if (gen != _relationProbeGen || !IsLoaded)
                {
                    return;   // 等结论这一小会儿里已经翻到别处
                }

                if (outcome.Hidden)
                {
                    ShowRelationBlockedTip(sender as FrameworkElement);
                    return;
                }
            }

            Frame.Navigate(typeof(UserRelationPage), new UserRelationArgs(
                Followers: followers,
                OwnerNickname: IsSelfProfile ? string.Empty : ViewModel.Nickname,
                // 他人页用导航带进来的这一枚：预取就是按它打的，资料回包还没到也不至于读成自己的名单
                OwnerSecUid: IsSelfProfile ? ViewModel.SecUid : _secUid,
                Probe: probe));
        }
        finally
        {
            _openingRelation = false;
        }
    }

    /// <summary>
    /// 进他人主页就把关注 / 粉丝第一页一起抓回来。
    /// 只有服务端明确说"没登录"才不打这两发（<c>LoginVerified</c> 为 null 只是还没问过，不能当没登录，
    /// 与 FeedService 同一口径）；真没登录时点入口照旧进二级页面，由那边显示取数失败。
    /// </summary>
    private void StartRelationProbe(string secUid)
    {
        if (Douyin.Feed.LoginVerified != false)
        {
            _relationProbe = new RelationListProbe(secUid);
        }
    }

    /// <summary>隐私不可见：系统 TeachingTip 挂在被点那一枚数字上，就地提示。</summary>
    private void ShowRelationBlockedTip(FrameworkElement? target)
    {
        // 不做 false→true 的重开：关闭动画还没演完时同一拍再置 true 会被吞掉。
        // 已经开着（连着点了两个数字）就只换挂点，让这一枚继续亮着。
        RelationBlockedTip.Target = target;
        RelationBlockedTip.IsOpen = true;
    }

    /// <summary>
    /// 关注 / 取关：写链形状实测过（commit/follow/user · POST form type=1|0），
    /// 成功后账面会重取资料，以读回的 follow_status 为准（见 ViewModel）。
    /// </summary>
    private async void OnFollowClick(object sender, RoutedEventArgs e) => await ViewModel.ToggleFollowAsync();

    /// <summary>
    /// 分享主页：优先走 Windows 系统分享面板（<see cref="Service.SystemShare"/> 绑窗口句柄）；
    /// 拿不到窗口句柄就回退复制链接。Skia 档（Linux/macOS）没有分享面板，<see cref="Service.SystemShare"/>
    /// 自己改成「复制链接进剪贴板 + 交给默认浏览器」，所以这里不需要额外的分支逻辑。链接是本页实测能直接开的
    /// <c>douyin.com/user/&lt;sec_uid&gt;</c>——视频那条 web_shorten 短链只对作品有效，不掺到这里。
    /// </summary>
    private void OnShareClick(object sender, RoutedEventArgs e)
    {
        string link = ViewModel.ShareUrl;
        if (link.Length == 0)
        {
            ShowTip("主页地址还没取到");
            return;
        }

        try
        {
#if HAS_UNO
            // Skia 档没有窗口句柄可取：Uno 的投影允许 ContentIslandEnvironment 为空，硬解引用既吃
            // CS8602 也是白绕一次异常。SystemShare 在这一档本来就是「剪贴板 + 默认浏览器」，hwnd 只是签名占位。
            IntPtr hwnd = IntPtr.Zero;
#else
            Microsoft.UI.Windowing.AppWindow window = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(
                XamlRoot.ContentIslandEnvironment.AppWindowId);
            IntPtr hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(window.Id);
#endif
            Service.SystemShare.Show(hwnd, ViewModel.Nickname + " 的抖音主页", link, "抖音用户主页");
            return;
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 系统分享主页失败，回退复制：" + ex.GetType().Name + " · " + ex.Message);
        }

        CopyText(link);
    }

    /// <summary>作品卡右键：复制长链（浏览器实测可直接开）。</summary>
    private void OnCopyVideoLink(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0)
        {
            CopyText("https://www.douyin.com/video/" + id);
        }
    }

    /// <summary>弹层挂在独立顶层、不跟着主窗根元素的运行期主题翻，开一次补一次（算法在 App.ApplyFlyoutTheme）。</summary>
    private void ThemeRefresh_Opened(object sender, object e) => App.ApplyFlyoutTheme(sender, e);

    /// <summary>作品卡右键：交给系统浏览器打开。</summary>
    private async void OnOpenVideoInBrowser(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0)
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri("https://www.douyin.com/video/" + id));
        }
    }

    /// <summary>作品卡右键：复制作品 ID（调试/对账用）。</summary>
    private void OnCopyVideoId(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0)
        {
            CopyText(id);
        }
    }

    private void CopyText(string text)
    {
        DataPackage pkg = new();
        pkg.SetText(text);
        Clipboard.SetContent(pkg);
        ShowTip("已复制：" + text);
    }

    /// <summary>
    /// 点合集卡：进合集二级页（官方 /collection/{id}/1 实测就是 302 到 /video/{第一集 id}，没有独立落地页）。
    /// 这一发取的第一页顺手当 <see cref="SharedVideoArgs.MixSeed"/> 带给二级页：它要拿第一集才能开播，
    /// 取都取了，别让二级页为同一页再打一发。177 集的续页/缺页由那一页自己按集号补。
    /// 短剧档的内容端点还没验，点了只给说明，不假装能开。
    /// </summary>
    private async void OnMixClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || id.Length == 0 || _openingMix)
        {
            return;
        }

        UserProfileMixRow? row = ViewModel.Mixes.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
        if (row is null)
        {
            return;
        }

        if (!row.IsMix)
        {
            ShowTip("短剧内容端点还没验，暂不能打开");
            return;
        }

        _openingMix = true;
        try
        {
            ShowTip("合集读取中…");
            MixEpisodePage page = await Task.Run(() => Douyin.Feed.MixEpisodesAsync(id, 0, 20, CancellationToken.None));
            if (page.Items.Count == 0)
            {
                ShowTip("这个合集还没取到内容");
                return;
            }

            MixEpisode first = page.Items[0];
            var args = new SharedVideoArgs(VideoEntry.From(first.Card))
            {
                MixId = id,
                MixEpisode = 1,
                MixTotal = row.MixSource?.UpdatedToEpisode ?? 0,
                MixSeed = page.Items,
                AutoOpenMix = true,   // 点的是合集：进页右边那本目录当场铺开
            };

            if (!Frame.Navigate(typeof(SharedVideoPage), args))
            {
                ShowTip("合集打开失败");
                MfLog.Write("app: 合集点开后导航失败 " + id);
            }
        }
        catch (Exception ex)
        {
            ShowTip("合集没打开：" + ex.Message);
            MfLog.Write("app: 合集打开失败 " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            _openingMix = false;
        }
    }

    /// <summary>页内轻提示：没有现成 Toast 帮手，就一枚自己收的文本（三秒后撤）。</summary>
    private void ShowTip(string text)
    {
        TipText.Text = text;
        TipText.Visibility = Visibility.Visible;
        _tipTimer ??= DispatcherQueue.GetForCurrentThread().CreateTimer();
        _tipTimer.Interval = TimeSpan.FromSeconds(3);   // DispatcherQueueTimer 默认不重复，没有 IsOneShot 这枚属性
        _tipTimer.Stop();
        _tipTimer.Tick -= OnTipExpired;
        _tipTimer.Tick += OnTipExpired;
        _tipTimer.Start();
    }

    private void OnTipExpired(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) =>
        TipText.Visibility = Visibility.Collapsed;

    // ===== 悬停展开卡（逐项照精选页 FeaturedFeedPage 与音乐页 MusicDetailPage；曲线/平移/渐裁的算法都在 HoverGrowKit）=====

    private void OnCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement root)
        {
            return;
        }

        // 进来时浮层是不是已经展开着（或正在收起）—— 决定这次等待是 0.1 秒还是满 0.5 秒
        // （ClearHoveredCard 会把它收掉，所以先记下；同一张卡不算换卡，仍按这 0.5 秒来）
        FrameworkElement? lastGrowCard = _growCard ?? _growClosingCard;
        bool wasGrown = (_growShowing || _growClosing) && !ReferenceEquals(lastGrowCard, root);

        // 同时只留一张悬停卡；上一张的 PointerExited 万一没来，这里兜掉
        if (!ReferenceEquals(_hoveredCard, root))
        {
            ClearHoveredCard();
        }

        _hoveredCard = root;

        if (RowOf(root) is null)
        {
            return;
        }

        _hoverGrowCard = root;
        _hoverGrowTimer.Stop();
        _hoverGrowTimer.Interval = TimeSpan.FromMilliseconds(
            wasGrown ? HoverGrowSwitchDelayMilliseconds : HoverGrowDelayMilliseconds);
        _hoverGrowTimer.Start();
    }

    private void OnCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement root)
        {
            bool current = ReferenceEquals(_hoveredCard, root);
            if (current)
            {
                _hoveredCard = null;
            }

            CancelPendingGrow(root);

            if (!current)
            {
                // 指针已经落到另一张卡上（exit 晚于 enter 的少见次序）：别把新卡的悬停态收掉
                return;
            }
        }
    }

    /// <summary>
    /// 交互式收起：指针离开 / 滚轮 / 滚动。底下那张卡还在页面上，缩回去有落点，所以演完整动画。
    /// PointerExited 未必来，滚动、换档时靠它兜底；三套浮卡一起归位。
    /// 与 <see cref="DismissAllGrowCardsImmediately"/> 的区别见那边。
    /// </summary>
    private void ClearHoveredCard()
    {
        HidePostAndMusicGrowCards();
        CancelPendingFolderGrow();
        HideFolderGrowCard();
        ResetFolderGrowGhost();
    }

    /// <summary>只让作品卡 / 音乐卡那两套让位（收藏夹卡进指针时用，别把收藏夹自己那张收掉）。</summary>
    private void HidePostAndMusicGrowCards()
    {
        CancelPendingGrow();
        HideGrowCard();
        HideMusicGrowCard();
        ResetMusicGrowGhost();

        _hoveredCard = null;
    }

    /// <summary>
    /// 整页瞬态作废：点卡进下一级（夹内页 / 视频页 / 音乐页）、换页签、换档、换号、离页。
    /// <para>
    /// 这一拍底下那张卡已经换成新内容了，收起动画的"锚"与"落点"都不存在 —— 再演 1 秒缩小，
    /// 只会把上一页那张浮卡的残影拖到新页面上（收藏夹点进夹内页时左上角挂着的那张就是它）。
    /// 所以这类场合浮层**立即消失、不演动画**：停动画、代次作废、所有可变属性钉回未展开基准、整层收掉。
    /// </para>
    /// 口径沿用项目里 <c>ResetGrowGhost</c> 那句「换档、离页这种整页瞬态作废，替身直接切掉，不等它演完」——
    /// 现在把浮卡本体也纳入同一条。幂等，VM 一轮通知里被喊几次都无妨。
    /// </summary>
    private void DismissAllGrowCardsImmediately()
    {
        DismissGrowCardImmediately();
        DismissMusicGrowCardImmediately();
        DismissFolderGrowCardImmediately();

        _hoveredCard = null;
        _hoverGrowCard = null;
        _hoverGrowTimer.Stop();
    }

    private void DismissGrowCardImmediately()
    {
        _growAnimVersion++;   // 旧 board 的 Completed 一律作废，别把状态改回去、别把层又亮起来
        _growBoard?.Stop();
        _growBoard = null;

        // 视频源、进度标尺：页面都换了，别在看不见的地方接着播 / 接着轮播
        _growVideo.Source = string.Empty;
        _growImages.Clear();
        if (FindByName(GrowFloat, "GrowSeekHost") is { } seekHost)
        {
            seekHost.Visibility = Visibility.Collapsed;
        }

        HideGrowSeekTip();

        if (_growFace is { } face)
        {
            face.Opacity = 1;
        }

        _growFace = null;

        if (HoverGrowKit.ScaleOf(GrowFloat) is { } scale)
        {
            scale.ScaleX = GrowCardRestScale;
            scale.ScaleY = GrowCardRestScale;
        }

        if (HoverGrowKit.ShiftOf(GrowFloat) is { } shift)
        {
            shift.X = 0;
            shift.Y = 0;
        }

        GrowFloat.Clip = null;

        // 撑开的那几截钉回第一帧；标题限行数撒回不限行（ShowGrowCard 会重新按窗口量）
        foreach (var part in _growOpenParts)
        {
            part.Element.Height = part.Closed;
        }

        _growOpenParts.Clear();
        if (FindByName(GrowFloat, "GrowTitle") is TextBlock title)
        {
            title.MaxLines = 0;
        }

        foreach (string name in GrowBadgeNames)
        {
            if (FindByName(GrowFloat, name) is { } badge)
            {
                badge.Opacity = 1;
            }
        }

        var (restFill, highlightFill) = GrowFills(GrowFloat);
        if (restFill is not null)
        {
            restFill.Opacity = 1;
        }

        if (highlightFill is not null)
        {
            highlightFill.Opacity = 0;
        }

        GrowHost.Visibility = Visibility.Collapsed;
        GrowHost.IsHitTestVisible = false;
        ResetGrowGhost();

        _growCard = null;
        _growClosingCard = null;
        _growShowing = false;
        _growClosing = false;
    }

    private void DismissMusicGrowCardImmediately()
    {
        _musicAnimVersion++;
        _musicGrowBoard?.Stop();
        _musicGrowBoard = null;
        _musicGrowTimer.Stop();
        _musicGrowHideTimer.Stop();
        _musicTick.Stop();
        _musicGrowAudio.Pause();
        _musicGrowAudio.Source = null;

        if ((_musicGrowCard ?? _musicClosingCard) is { } source
            && FindByName(source, "CardFace") is { } face)
        {
            face.Opacity = 1;
        }

        if (HoverGrowKit.ShiftOf(MusicGrowFloat) is { } shift)
        {
            shift.X = 0;
            shift.Y = 0;
        }

        MusicGrowFloat.Clip = null;

        // 帘子必须推回窗外的起点：ShowMusicGrowCard 只在 Clip 不是 RectangleGeometry 时才重装，
        // 不复位 X 的话下一次展开一上来整栏就是全开的。
        if (MusicPart<FrameworkElement>(MusicGrowFloat, "GrowPanelContent") is { } panel)
        {
            ArmMusicPanelClip(panel, closed: true);
        }

        var (restFill, highlightFill) = GrowFills(MusicGrowFloat);
        if (restFill is not null)
        {
            restFill.Opacity = 1;
        }

        if (highlightFill is not null)
        {
            highlightFill.Opacity = 0;
        }

        MusicGrowHost.Visibility = Visibility.Collapsed;
        MusicGrowHost.IsHitTestVisible = false;
        ResetMusicGrowGhost();

        _musicGrowCard = null;
        _musicGrowRow = null;
        _musicGrowFace = null;
        _musicClosingCard = null;
        _musicShowing = false;
        _musicClosing = false;
        _musicGrowPointerInside = false;
        _musicSeeking = false;
    }

    private void DismissFolderGrowCardImmediately()
    {
        _folderAnimVersion++;
        _folderGrowBoard?.Stop();
        _folderGrowBoard = null;
        _folderGrowTimer.Stop();
        _folderGrowHideTimer.Stop();

        // 卡面归还：不依赖缓存的那一枚引用（模板元素可能已被 ItemsRepeater 回收复用）
        RestoreFolderCardFaces(_folderGrowCard ?? _folderClosingCard);

        if (HoverGrowKit.ScaleOf(FolderGrowFloat) is { } scale)
        {
            scale.ScaleX = GrowCardRestScale;
            scale.ScaleY = GrowCardRestScale;
        }

        if (HoverGrowKit.ShiftOf(FolderGrowFloat) is { } shift)
        {
            shift.X = 0;
            shift.Y = 0;
        }

        FolderGrowFloat.Clip = null;

        // 额外内容那一截收成 0 并把裁窗推到窗外（0 高的盒子不裁会露出里面那两行标题）
        if (FindByName(FolderGrowFloat, "GrowExtra") is { } extra)
        {
            extra.Height = 0;
            ArmFolderExtraClip(extra, closed: true);
        }

        if (FindByName(FolderGrowFloat, "GrowFlip") is FlipView flip)
        {
            flip.Opacity = 0;
            flip.SelectedIndex = 0;
        }

        var (restFill, highlightFill) = GrowFills(FolderGrowFloat);
        if (restFill is not null)
        {
            restFill.Opacity = 1;
        }

        if (highlightFill is not null)
        {
            highlightFill.Opacity = 0;
        }

        FolderGrowHost.Visibility = Visibility.Collapsed;
        FolderGrowHost.IsHitTestVisible = false;
        ResetFolderGrowGhost();

        _folderGrowCard = null;
        _folderGrowRow = null;
        _folderGrowFace = null;
        _folderClosingCard = null;
        _folderGhostCard = null;
        _folderShowing = false;
        _folderClosing = false;
        _folderGrowPointerInside = false;
    }

    /// <summary>
    /// 元素 → 行。模板根把这一行的数据对象挂在 <c>Tag</c> 上（<c>Tag="{x:Bind}"</c>），
    /// 从任意后代往上找第一枚挂着的就行（悬停事件拿到的模板根就是它）。
    /// 不靠 ElementPrepared 记 element→行 的表：列表换批那本账会缺条目（当年"连弹两张后第三张不弹"的真凶）。
    /// </summary>
    private static UserProfilePostRow? RowOf(FrameworkElement? element)
    {
        for (FrameworkElement? node = element; node is not null; node = VisualTreeHelper.GetParent(node) as FrameworkElement)
        {
            if (node.Tag is UserProfilePostRow row)
            {
                return row;
            }
        }

        return null;
    }

    /// <summary>撤掉还没到点的浮起等待：等待期内离开、滚动、换档都走到这里。</summary>
    private void CancelPendingGrow(FrameworkElement? card = null)
    {
        if (_hoverGrowCard is null || (card is not null && !ReferenceEquals(_hoverGrowCard, card)))
        {
            return;
        }

        _hoverGrowTimer.Stop();
        _hoverGrowCard = null;
    }

    /// <summary>悬停等待到点：把详情卡浮到列表之上。</summary>
    private void OnHoverGrowTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (_hoverGrowCard is not { } card || !ReferenceEquals(_hoveredCard, card))
        {
            _hoverGrowCard = null;
            return;
        }

        _hoverGrowCard = null;
        if (RowOf(card) is { } row)
        {
            ShowGrowCard(card, row);
        }
    }

    /// <summary>
    /// 能喂给播放器的源：图文帖的 <c>imagepost://</c> 与长文的 <c>article://</c> 都不是视频，
    /// 喂进去只会白装载一次；没有播放地址的行同样不注。
    /// 判据用 Play 方案而不是 Kind —— 取数层 Classify 给图文帖落的是中文「视频」。
    /// </summary>
    private static bool HasPreview(UserProfilePostRow row) =>
        !row.IsImagePost
        && row.Play.Length > 0
        && !row.Play.StartsWith("article://", StringComparison.Ordinal);

    /// <summary>
    /// 浮详情卡：框就压在被悬停那枚卡的格子上（等大、同位，第一帧与固态卡逐像素重合），画在 GrowHost 这一层——
    /// 盖得住邻卡，也不会被 ScrollViewer 的视口切掉。缩放原点默认在封面中心，长出去的是下面与两侧；
    /// 整页塞不下时把原点偏到有空间的那一侧（<see cref="BiasOrigin"/>），位置一动不动；
    /// 卡片被列表某条边切掉时另记一笔平移量（<see cref="_growShift"/>），由展开动画把整张挪进可见区。
    /// </summary>
    private void ShowGrowCard(FrameworkElement card, UserProfilePostRow row)
    {
        if (card.ActualWidth <= 0 || card.ActualHeight <= 0)
        {
            return;
        }

        // 换卡起手先归还旧卡面：RetireIntoGhost 之后 _growFace 会被新卡顶掉，
        // 旧卡那枚 Opacity=0 就没人还原了（与收藏夹同一处漏）。
        RestoreAllCardFaces();

        // 先收掉上一发的视频源：控件搬进新树时会再走一次 Loaded，Loaded 那拍只要源还在就会把
        // 旧视频重连一遍；这里先收空，Loaded 落空，新源在下面注入之后才给。
        // 图文那一路同样先停表、还掉上一张解码帧，免得换卡后旧图后到盖在新卡上。
        _growVideo.Source = string.Empty;
        _growImages.Clear();

        // 上一张还浮着（或正在缩）：先把它交接给替身去演收缩，这一枚才腾出来装新卡。
        // 交接必须在改 Content / 摆缩放之前 —— 它读的就是这一枚当下的值。
        FrameworkElement? liveCard = _growCard ?? _growClosingCard;
        if ((_growShowing || _growClosing) && liveCard is not null && !ReferenceEquals(liveCard, card))
        {
            RetireIntoGhost();
        }
        else
        {
            // 同一张卡重浮（或上一发已经收完）：动画先撒手，否则量到的是上一张撑到一半的高度
            _growBoard?.Stop();
            _growBoard = null;
        }

        // 上一张撑开的高度先撒手，这一张的满高度才量得准
        foreach (var stale in _growOpenParts)
        {
            stale.Element.Height = double.NaN;
        }

        _growOpenParts.Clear();

        // Content 一换，上一张的模板树被顶掉：控件不在树里了（Unloaded 收过一遍，源已空），再注进新树
        GrowFloat.Content = row;
        GrowFloat.Width = card.ActualWidth;

        // 模板树会被复用：上一张量完之后标题被钉在它当时的高度上。不先撒手，这一张量到的还是那个数；
        // 标题的限行数一起撒回不限行（MaxLines=0 就是 Auto），上一张被窗口挤掉的行数不许带到这一张上。
        if (FindByName(GrowFloat, "GrowTitle") is TextBlock reusedTitle)
        {
            reusedTitle.Height = double.NaN;
            reusedTitle.MaxLines = 0;
        }

        if (FindByName(GrowFloat, "GrowExtra") is { } reusedExtra)
        {
            reusedExtra.Height = double.NaN;
        }

        // 评论/收藏/转发那一格：上一张量完会被撑到当时的高度（可能已经换成两行），
        // 不撒手这一张量到的还是旧数，展开到位就会短一截或多一截。
        if (FindByName(GrowFloat, "GrowCountsHost") is { } reusedCounts)
        {
            reusedCounts.Height = double.NaN;
        }

        // 先把缩放摆回"还没弹出来"、平移归零（第一帧要在卡面那一格）再显示，免得露一帧上一发的终态。
        // 整层的透明度不参与动画（浮层必须是实心的），多出来那几截只长高度。
        if (HoverGrowKit.ScaleOf(GrowFloat) is { } rest)
        {
            rest.ScaleX = GrowCardRestScale;
            rest.ScaleY = GrowCardRestScale;
        }

        if (HoverGrowKit.ShiftOf(GrowFloat) is { } restShift)
        {
            restShift.X = 0;
            restShift.Y = 0;
        }

        // 展开那一路不裁：浮层要能盖到列表之外（这正是平移换来的能力）。裁只在收回那一路装上去。
        GrowFloat.Clip = null;

        GrowHost.Visibility = Visibility.Visible;
        GrowFloat.UpdateLayout();

        // 浮层打开的那一眼 = 悬停高亮：常态层收起、高亮层满上。复用到一半的模板树基准值可能还停在
        // 上一发落点，这里先钉回去。
        var (restFill, highlightFill) = GrowFills(GrowFloat);
        if (restFill is not null)
        {
            restFill.Opacity = 0;
        }

        if (highlightFill is not null)
        {
            highlightFill.Opacity = 1;
        }

        // 浮层打开即起播 / 即轮播：视频与图文二选一注进这棵新树的占位。
        // 两种都不是（没有播放地址、长文）就注 null，封面照旧摆着。
        bool playable = HasPreview(row);
        bool imagePost = row.IsImagePost;
        if (FindByName(GrowFloat, "GrowVideoHost") is ContentPresenter videoHost)
        {
            if (imagePost)
            {
                videoHost.Content = _growImages;
            }
            else if (playable)
            {
                videoHost.Content = _growVideo;
            }
            else
            {
                videoHost.Content = null;
            }
        }

        // 进度标尺先收起、归零；真有进度（PlaybackSession 报位置）再露出来 —— 第一帧与卡面重合的那一拍不带这条线。
        if (FindByName(GrowFloat, "GrowSeekHost") is { } seekHost)
        {
            seekHost.Visibility = Visibility.Collapsed;
            if (FindByName(seekHost, "GrowSeekBar") is ProgressBar seekBar)
            {
                seekBar.Value = 0;
            }
        }

        HideGrowSeekTip();

        // 声音开关的图标按当下那枚开关摆（模板树刚建好，XAML 里是写死的开态，
        // 上次用完若是静音档，这里不补一拍图标就是错的）
        SyncGrowSoundIcon();

        // 模糊铺底跟着这一行走：视频按原比例居中后，四周那块空缺就是这张封面的糊图
        // （BlurCover，与播放页铺底共用一条 LRU）。先给图再给源，出帧那一拍就能直接露出来。
        // row.Cover 是解码好的位图（卡面在用），铺底要的是原始地址，从原条目上拿。
        _growVideo.CoverSource = row.Card.Cover;
        _growVideo.Source = playable ? row.Play : string.Empty;

        // 图文帖：把 imagepost:// 那串交给全页唯一一枚预览控件，由它拆图、解码、轮播；
        // 同时把这条帖的 BGM（music.play_url）一起给过去——图文帖自己没有音轨，
        // 右下角那枚声音开关要能出声就靠这一路（与视频预览同一套开关与音量口径）。
        // 非图文这条路上控件已在开头 Clear，不会留着上一张卡的表、帧与声。
        if (imagePost)
        {
            _growImages.SetSource(row.Play, row.Card.Music);
        }

        // 展开到位比卡面多的那几截先量出来：标题超出卡面那 45 的部分、GrowExtra（作者行）
        // 与 GrowCountsHost（点赞右侧的评论/收藏/转发三项，展开时长出来）。
        // 整条标题超过"视口可见行数 × 2"时限行（长标题会把整张浮卡拉到窗口外面），末尾由模板那句
        // CharacterEllipsis 收；下限是卡面那两行 —— 再挤也不动第一帧。
        if (FindByName(GrowFloat, "GrowTitle") is TextBlock title)
        {
            double titleNatural = title.ActualHeight;
            double line = GrowTitleLineHeight(title);
            int lines = GrowTitleLinesAllowed(card);
            if (lines > 0 && line > 0 && titleNatural > lines * line)
            {
                title.MaxLines = lines;
                GrowFloat.UpdateLayout();   // 限过行再排一次：下面钉的 Height 要的是限行后的实测高
            }

            double titleFull = Math.Max(GrowCardTitleHeight, title.ActualHeight);
            title.Height = titleFull;
            if (titleFull > GrowCardTitleHeight)
            {
                _growOpenParts.Add((title, "GrowTitle", GrowCardTitleHeight, titleFull));
            }
        }

        if (FindByName(GrowFloat, "GrowExtra") is { } extraBlock && extraBlock.ActualHeight > 0)
        {
            _growOpenParts.Add((extraBlock, "GrowExtra", 0, extraBlock.ActualHeight));
        }

        // 评论/收藏/转发三项：跟在点赞右侧（不另起一行、点赞也不淡出），高度从 0 撑到实测值
        // （剩余宽度够就一行 20，不够就折行 40+）
        if (FindByName(GrowFloat, "GrowCountsHost") is { } countsBlock && countsBlock.ActualHeight > 0)
        {
            _growOpenParts.Add((countsBlock, "GrowCountsHost", 0, countsBlock.ActualHeight));
        }

        GrowFloat.UpdateLayout();   // 钉过标题再排一次：下面的分账与缩放原点都按展开到位的尺寸算

        double width = GrowFloat.ActualWidth;
        double height = GrowFloat.ActualHeight;   // 撑到位之后的盒子高度

        // 缩放原点：理想值在封面中心（封面钉住、只有下面与两侧长出去）
        Point ideal = CoverCenterOrigin(height);
        Rect slot = card.TransformToVisual(PreviewHost)
            .TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));

        // 位置永远取格子；放大塞不进整页时把原点往有地方的那一侧偏，位置不动
        Point origin = BiasOrigin(ideal, slot, width, height);
        GrowFloat.RenderTransformOrigin = origin;
        Canvas.SetLeft(GrowFloat, slot.X);
        Canvas.SetTop(GrowFloat, slot.Y);

        // 第一帧仍压在卡面上；卡片被列表某条边切掉时，展开到位会有一截露到页外，
        // 这里把"要挪多少"记下来，由展开动画顺带把整张挪进可见区（收起再挪回卡面）。
        _growShift = GrowSlideShift(slot, width, height, origin);

        // 第一帧：把多出来那两截收回去 —— 盒子正好等于卡面。随后由 AnimateGrowFloat 撑到 Full。
        foreach (var part in _growOpenParts)
        {
            part.Element.Height = part.Closed;
        }

        _growCard = card;
        _growShowing = true;
        _growClosing = false;
        _growClosingCard = null;
        GrowHost.IsHitTestVisible = true;
        AnimateGrowFloat(show: true);

        // 原本那一层收掉：浮卡压在它上面又比它大，两层一起画就是重影。
        // 只收卡面 Button，不收带指针处理的模板根 —— 根一 Opacity=0 就退出命中测试，悬停链当场断。
        _growFace = FindByName(card, "CardFace");
        if (_growFace is { } face)
        {
            face.Opacity = 0;
        }
    }

    /// <summary>
    /// 换卡时把当前这一枚浮层原样交接给 <c>GrowGhost</c>，让旧的那张把收缩演完：缩放、平移与撑开的那两截
    /// 都按当下的值接过去。读当下值必须在停动画之前 —— 一停手 HoldEnd 撒手，读到的就只是基准值了。
    /// 只留一枚替身：连换几张时，中间那发的收缩作废，由最新那发接管。
    /// </summary>
    private void RetireIntoGhost()
    {
        if (HoverGrowKit.ScaleOf(GrowFloat) is not { } live)
        {
            return;
        }

        double currentScale = live.ScaleX;

        // 平移的当下值同样要在 Stop 之前读 —— 一停手就撒回这一发动画起点的基准值，读到的是"开始挪在哪"，
        // 不是"挪到一半在哪"。
        Point currentShift = HoverGrowKit.ShiftOf(GrowFloat) is { } liveShift
            ? new Point(liveShift.X, liveShift.Y)
            : default;

        // 按名字交接：撑到一半的那两截与角标、两层底，此刻的值都是动画值，必须在 Stop 之前读完
        var openHandoff = GrowOpenNames
            .Select(name => (Name: name, Element: FindByName(GrowFloat, name)))
            .Select(item => (item.Name, Height: item.Element?.Height ?? double.NaN))
            .ToList();

        var badgeHandoff = GrowBadgeNames
            .Select(name => (Name: name, Opacity: FindByName(GrowFloat, name)?.Opacity ?? 1.0))
            .ToList();

        // 右下角这一组（时长 + 声音）按当下交接：时长让到哪儿、声音亮到哪儿，替身接着演完
        var durationShiftLive = (FindByName(GrowFloat, "GrowDurationBadge") as FrameworkElement)?.RenderTransform as TranslateTransform;
        var soundBadgeLive = FindByName(GrowFloat, "GrowSoundBadge");
        var soundShiftLive = soundBadgeLive?.RenderTransform as TranslateTransform;
        double durationShiftNow = durationShiftLive?.X ?? 0;
        double soundOpacityNow = soundBadgeLive?.Opacity ?? 0;
        double soundShiftNow = soundShiftLive?.X ?? 0;

        var (liveRest, liveHighlight) = GrowFills(GrowFloat);
        double restNow = liveRest?.Opacity ?? 1;
        double highlightNow = liveHighlight?.Opacity ?? 0;

        _growBoard?.Stop();
        _growBoard = null;

        // 上一发替身还缩着的话先撒手 —— 它的 HoldEnd 会把下面写进去的基准值全压住
        _ghostBoard?.Stop();
        _ghostBoard = null;

        GrowGhost.Content = GrowFloat.Content;
        GrowGhost.Width = GrowFloat.Width;
        Canvas.SetLeft(GrowGhost, Canvas.GetLeft(GrowFloat));
        Canvas.SetTop(GrowGhost, Canvas.GetTop(GrowFloat));
        GrowGhost.RenderTransformOrigin = GrowFloat.RenderTransformOrigin;
        _ghostCard = _growCard ?? _growClosingCard;   // 替身跟着这张卡走（滚动时补位置用）
        if (HoverGrowKit.ScaleOf(GrowGhost) is not { } ghost)
        {
            return;   // 模板根上带着缩放，走不到这条
        }

        ghost.ScaleX = currentScale;
        ghost.ScaleY = currentScale;

        // 平移也照当下接过：浮层因为卡片被列表切掉而挪进可见区时，替身从同一个位置接着演，
        // 收缩结束要落回卡面那一格 —— 下面那一发动画把它拉回 0。
        TranslateTransform? ghostShift = HoverGrowKit.ShiftOf(GrowGhost);
        if (ghostShift is not null)
        {
            ghostShift.X = currentShift.X;
            ghostShift.Y = currentShift.Y;
        }

        GrowGhost.Visibility = Visibility.Visible;
        GrowGhost.UpdateLayout();

        var (ghostRest, ghostHighlight) = GrowFills(GrowGhost);
        if (ghostRest is not null)
        {
            ghostRest.Opacity = restNow;
        }

        if (ghostHighlight is not null)
        {
            ghostHighlight.Opacity = highlightNow;
        }

        // 撑到一半就换卡：那一半接着收，别一搬就整块撑满（NaN = 本来就没撑开过，交给自动）
        foreach (var part in openHandoff)
        {
            if (!double.IsNaN(part.Height) && FindByName(GrowGhost, part.Name) is { } openedTarget)
            {
                openedTarget.Height = part.Height;
            }
        }

        // 替身也要把撑开的那块收回去：哪些截要收、收到哪，照被交接那一发的账（元素换成替身这一枚的）
        var ghostOpenParts = new List<(FrameworkElement Element, double Closed)>();
        foreach (var part in _growOpenParts)
        {
            if (FindByName(GrowGhost, part.Name) is { } target)
            {
                ghostOpenParts.Add((target, part.Closed));
            }
        }

        // 角标先钉在被交接那一刻的透明度上，再从那里淡回 1
        var ghostBadges = new List<(FrameworkElement Element, double From)>();
        foreach (var badge in badgeHandoff)
        {
            if (FindByName(GrowGhost, badge.Name) is { } target)
            {
                target.Opacity = badge.Opacity;
                ghostBadges.Add((target, badge.Opacity));
            }
        }

        // 右下角这组钉在被交接那一刻的值上（Content 是同一棵树，元素就是原来那两枚，
        // 这里钉的是"Stop 撒手之后"的基准值），替身接着演：时长滑回贴边、声音被挤出去
        var ghostDurationShift = (FindByName(GrowGhost, "GrowDurationBadge") as FrameworkElement)?.RenderTransform as TranslateTransform;
        var ghostSoundBadge = FindByName(GrowGhost, "GrowSoundBadge");
        var ghostSoundShift = ghostSoundBadge?.RenderTransform as TranslateTransform;
        if (ghostDurationShift is not null)
        {
            ghostDurationShift.X = durationShiftNow;
        }

        if (ghostSoundBadge is not null)
        {
            ghostSoundBadge.Opacity = soundOpacityNow;
        }

        if (ghostSoundShift is not null)
        {
            ghostSoundShift.X = soundShiftNow;
        }

        // 替身也要渐裁：交接的那些高度都钉完了，先排一次再量当下这一格（量早了会把起点算小，裁口一上来就露）
        GrowGhost.UpdateLayout();
        TranslateTransform? ghostClip = ArmRetractClip(GrowGhost, _ghostCard);

        int version = ++_ghostVersion;
        var board = new Storyboard();

        foreach (string property in new[] { "ScaleX", "ScaleY" })
        {
            Timeline timeline = GrowTimeline(
                currentScale, GrowCardRestScale, HoverCollapseMilliseconds, 0, entering: false);
            Storyboard.SetTarget(timeline, ghost);
            Storyboard.SetTargetProperty(timeline, property);
            board.Children.Add(timeline);
        }

        // 平移那一路跟着收缩一起落回 0（与缩放同一条曲线、同一个时长）
        if (ghostShift is not null)
        {
            foreach ((string axis, double from) in new[] { ("X", currentShift.X), ("Y", currentShift.Y) })
            {
                if (Math.Abs(from) <= 0.5)
                {
                    continue;
                }

                Timeline slide = GrowTimeline(from, 0, HoverCollapseMilliseconds, 0, entering: false);
                Storyboard.SetTarget(slide, ghostShift);
                Storyboard.SetTargetProperty(slide, axis);
                board.Children.Add(slide);
            }
        }

        if (ghostClip is not null)
        {
            foreach ((string axis, double from) in new[] { ("X", ghostClip.X), ("Y", ghostClip.Y) })
            {
                if (Math.Abs(from) <= 0.5)
                {
                    continue;
                }

                Timeline cut = GrowTimeline(from, 0, HoverCollapseMilliseconds, 0, entering: false);
                Storyboard.SetTarget(cut, ghostClip);
                Storyboard.SetTargetProperty(cut, axis);
                board.Children.Add(cut);
            }
        }

        AddGrowRetract(board, ghostOpenParts);
        AddGrowFillFade(board, ghostRest, ghostHighlight, restNow, highlightNow);

        foreach (var badge in ghostBadges)
        {
            Timeline fade = new DoubleAnimation
            {
                From = badge.From,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(GrowBadgeFadeMilliseconds),
            };
            Storyboard.SetTarget(fade, badge.Element);
            Storyboard.SetTargetProperty(fade, "Opacity");
            board.Children.Add(fade);
        }

        // 右下角这组：替身把"时长滑回贴边、声音被挤出去"演完（与角标淡回同拍、同一条收缩曲线）
        if (ghostDurationShift is not null && Math.Abs(durationShiftNow) > 0.5)
        {
            Timeline move = GrowTimeline(durationShiftNow, 0, GrowBadgeFadeMilliseconds, 0, entering: false);
            Storyboard.SetTarget(move, ghostDurationShift);
            Storyboard.SetTargetProperty(move, "X");
            board.Children.Add(move);
        }

        if (ghostSoundBadge is not null)
        {
            Timeline appear = new DoubleAnimation
            {
                From = soundOpacityNow,
                To = 0.0,
                Duration = TimeSpan.FromMilliseconds(GrowBadgeFadeMilliseconds),
            };
            Storyboard.SetTarget(appear, ghostSoundBadge);
            Storyboard.SetTargetProperty(appear, "Opacity");
            board.Children.Add(appear);
        }

        if (ghostSoundShift is not null && Math.Abs(GrowSoundSlideOut - soundShiftNow) > 0.5)
        {
            Timeline slide = GrowTimeline(soundShiftNow, GrowSoundSlideOut, GrowBadgeFadeMilliseconds, 0, entering: false);
            Storyboard.SetTarget(slide, ghostSoundShift);
            Storyboard.SetTargetProperty(slide, "X");
            board.Children.Add(slide);
        }

        board.Completed += (_, _) =>
        {
            if (version != _ghostVersion)
            {
                return;   // 又换了一次卡：这一代的收尾不算，新的替身还在跑
            }

            _ghostBoard = null;
            _ghostCard = null;
            ghost.ScaleX = GrowCardRestScale;
            ghost.ScaleY = GrowCardRestScale;

            // 平移钉回 0：替身落在卡面那一格；下一发交接若不带平移，基准值也是干净的
            if (ghostShift is not null)
            {
                ghostShift.X = 0;
                ghostShift.Y = 0;
            }

            foreach (var part in ghostOpenParts)
            {
                part.Element.Height = part.Closed;   // 钉在收回后的位置，下次撒手不闪回
            }

            foreach (var badge in ghostBadges)
            {
                badge.Element.Opacity = 1;
            }

            // 右下角这组钉回静态：时长贴边、声音收没了（这枚替身下次被交接重用时，基准值才是干净的）
            if (ghostDurationShift is not null)
            {
                ghostDurationShift.X = 0;
            }

            if (ghostSoundBadge is not null)
            {
                ghostSoundBadge.Opacity = 0;
            }

            if (ghostSoundShift is not null)
            {
                ghostSoundShift.X = GrowSoundSlideOut;
            }

            if (ghostRest is not null)
            {
                ghostRest.Opacity = 1;
            }

            if (ghostHighlight is not null)
            {
                ghostHighlight.Opacity = 0;
            }

            GrowGhost.Clip = null;   // 裁框摘掉：下一次交接重用时别把上一张的切口压在下一张上
            GrowGhost.Visibility = Visibility.Collapsed;   // Content 留着不清：下次交接会被覆盖
            CollapseGrowHostWhenIdle();
        };

        _ghostBoard = board;
        board.Begin();
    }

    /// <summary>浮层与替身都收完了才关这一层：替身还在缩的时候先别把它切了。</summary>
    private void CollapseGrowHostWhenIdle()
    {
        if (_growShowing || _growClosing || GrowGhost.Visibility == Visibility.Visible)
        {
            return;
        }

        GrowHost.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 给收回那一路装"渐裁"：把浮层落回卡面时该被列表切到的那一块装成 Clip，返回要演回 0 的那枚平移。
    /// 目的只有一个 —— 撤层那一帧，浮层的可见区与底下那张固态卡逐像素一致，不再有"少一块"的切割感。
    /// 卡没被切、或同一根轴两头都被切（一枚刚性平移演不出两条边各自的量），就返回 null 退回不裁。
    /// </summary>
    private TranslateTransform? ArmRetractClip(ContentPresenter presenter, FrameworkElement? card)
    {
        if (card is null || card.ActualWidth <= 0 || card.ActualHeight <= 0)
        {
            presenter.Clip = null;
            return null;
        }

        // 终点格子 = 卡面那一格（Canvas.Left/Top 全程不动，落回去就是它）；宽取浮层当下、高取当下撑开的那一格
        Rect slot = new(Canvas.GetLeft(presenter), Canvas.GetTop(presenter), card.ActualWidth, card.ActualHeight);
        return HoverGrowKit.RetractClip(
            presenter, slot, HoverGrowKit.ListViewport(card, PreviewHost), presenter.ActualWidth, presenter.ActualHeight);
    }

    /// <summary>按卡片的当下格子摆一枚浮层（与 ShowGrowCard 第一次摆放同一口径：左上角直接取格子）。</summary>
    private void PlaceGrowOverlay(ContentPresenter presenter, FrameworkElement? card)
    {
        // 卡片已经不在树上（换批、换档把元素收走了）就别再量它：TransformToVisual 会抛
        if (card is null || card.ActualWidth <= 0 || VisualTreeHelper.GetParent(card) is null)
        {
            return;
        }

        Rect slot = card.TransformToVisual(PreviewHost)
            .TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));
        Canvas.SetLeft(presenter, slot.X);
        Canvas.SetTop(presenter, slot.Y);
    }

    /// <summary>
    /// 把浮层与正在收缩的替身各自按那张卡的当下格子重摆一次。这两枚画在列表之外、不参与滚动：
    /// 每一发 ViewChanged 都补一次位 —— 收回去的那一秒里它跟着卡片一起走，终点还是那张卡的格子。
    /// </summary>
    private void RepositionGrowOverlays()
    {
        PlaceGrowOverlay(GrowFloat, _growCard ?? _growClosingCard);
        PlaceGrowOverlay(GrowGhost, _ghostCard);
        SyncPostGrowPlacement();
    }

    /// <summary>换档、离页这种"整页瞬态作废"的场合：替身直接切掉，不等它演完收缩（屏上不许留旧的那张卡）。</summary>
    private void ResetGrowGhost()
    {
        _ghostVersion++;
        _ghostBoard?.Stop();
        _ghostBoard = null;
        _ghostCard = null;
        GrowGhost.Clip = null;
        GrowGhost.Visibility = Visibility.Collapsed;
        if (HoverGrowKit.ScaleOf(GrowGhost) is { } scale)
        {
            scale.ScaleX = GrowCardRestScale;
            scale.ScaleY = GrowCardRestScale;
        }

        if (HoverGrowKit.ShiftOf(GrowGhost) is { } shift)
        {
            shift.X = 0;
            shift.Y = 0;
        }
    }

    private void HideGrowCard()
    {
        FrameworkElement? source = _growCard;
        if (source is null && !_growShowing)
        {
            return;   // 没浮着、也没在收：什么都不用做
        }

        _growCard = null;

        // 收缩一开始就把视频的源收掉：换卡交接那条路控件离树 Unloaded 也停在这一拍，两边同口径 ——
        // 收缩这一秒演的是封面。不停它，收完之后 Content 还留在树里，视频就在看不见的地方接着播。
        // 图文预览同样在这一拍停表还账。
        _growVideo.Source = string.Empty;
        _growImages.Clear();

        // 进度标尺跟着收：收缩/换卡这一秒演的是封面，不该挂着一条停在半截的进度
        if (FindByName(GrowFloat, "GrowSeekHost") is { } seekHost)
        {
            seekHost.Visibility = Visibility.Collapsed;
        }

        HideGrowSeekTip();

        if (_growFace is { } face)
        {
            face.Opacity = 1;   // 被浮卡压住的那一层先归位，让下面的卡在收缩动画里就回来
        }

        _growFace = null;

        _growShowing = false;
        _growClosing = true;
        _growClosingCard = source;

        // 收缩这一秒里这一层还在，先关掉命中测试，别让它挡着指针进底下的卡
        GrowHost.IsHitTestVisible = false;
        AnimateGrowFloat(show: false);
    }

    /// <summary>
    /// 指针离开浮卡。被压住的那一层是透明的、收不到自己的 PointerExited，
    /// 所以悬停态得在这条路上一起收掉。只在指针还没落到别的卡上时收。
    /// </summary>
    private void OnGrowCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        FrameworkElement? source = _growCard;
        HideGrowCard();
        if (source is not null && ReferenceEquals(_hoveredCard, source))
        {
            ClearHoveredCard();
        }
    }

    private void OnGrowCardTapped(object sender, TappedRoutedEventArgs e)
    {
        if (GrowFloat.Content is not UserProfilePostRow row || row.Id.Length == 0)
        {
            return;
        }

        // 点浮卡进视频页：整页作废，浮层当拍消失。若在这里演收起，动画会跟着导航跑，
        // 回场时缓存页上还挂着上一趟那张卡。
        DismissAllGrowCardsImmediately();
        OpenRow(row);
    }

    /// <summary>
    /// 浮在卡上滚滚轮：浮层画在列表之外（GrowHost 是 PageScroll 的兄弟），滚轮事件冒泡不到 ScrollViewer，
    /// 所以这一发要手动转给列表。转完当场把浮层收掉（一滚就收）：GrowHost 一关命中测试，
    /// 下一发滚轮就落回底下的列表，走系统自己那套手感。
    /// </summary>
    private void OnGrowFloatWheel(object sender, PointerRoutedEventArgs e)
    {
        double delta = e.GetCurrentPoint(GrowFloat).Properties.MouseWheelDelta * GrowWheelPixelsPerNotch / WheelNotch;
        double target = PageScroll.VerticalOffset - delta;

        // ChangeView 自己会按 ExtentHeight 夹，这里只兜住负数（往上滚到头）
        PageScroll.ChangeView(null, Math.Max(0, target), null, true);
        ClearHoveredCard();
        e.Handled = true;
    }

    /// <summary>浮层视频的播放进度：标尺跟着走。有进度说明真有画面，这一拍才把标尺露出来。</summary>
    private void OnGrowVideoProgressChanged(object? sender, double ratio)
    {
        if (!_growShowing || _growClosing)
        {
            return;
        }

        if (FindByName(GrowFloat, "GrowSeekHost") is not { } host
            || FindByName(host, "GrowSeekBar") is not ProgressBar bar)
        {
            return;
        }

        if (host.Visibility != Visibility.Visible)
        {
            host.Visibility = Visibility.Visible;
        }

        bar.Value = ratio;
    }

    /// <summary>浮层进度条：按下即定位，按住拖动持续跟手，拖动期间在标尺上方跟一枚时长提示。</summary>
    private void OnGrowSeekPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement strip)
        {
            return;
        }

        strip.CapturePointer(e.Pointer);
        SeekGrowVideo(strip, e);
        e.Handled = true;
    }

    private void OnGrowSeekMoved(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement strip || strip.PointerCaptures is not { Count: > 0 })
        {
            return;
        }

        SeekGrowVideo(strip, e);
        e.Handled = true;
    }

    private void OnGrowSeekReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement strip)
        {
            strip.ReleasePointerCapture(e.Pointer);
        }

        HideGrowSeekTip();
        e.Handled = true;
    }

    /// <summary>指针捕获被系统收走（切窗口/触控取消）：提示别挂在屏上。</summary>
    private void OnGrowSeekCaptureLost(object sender, PointerRoutedEventArgs e) => HideGrowSeekTip();

    /// <summary>点进度条只定位，不冒到浮层那枚"点卡进播放页"。</summary>
    private void OnGrowSeekTapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;

    private void SeekGrowVideo(FrameworkElement strip, PointerRoutedEventArgs e)
    {
        double width = strip.ActualWidth;
        if (width <= 0)
        {
            return;
        }

        double x = Math.Clamp(e.GetCurrentPoint(strip).Position.X, 0, width);
        double ratio = x / width;
        _growVideo.Seek(ratio);
        if (FindByName(GrowFloat, "GrowSeekBar") is ProgressBar bar)
        {
            bar.Value = ratio;
        }

        UpdateGrowSeekTip(x, ratio, width);
    }

    /// <summary>拖动提示：这一格对应的时长；横向跟着指针，夹在封面里别飘出去。</summary>
    private void UpdateGrowSeekTip(double x, double ratio, double width)
    {
        if (FindByName(GrowFloat, "GrowSeekTip") is not { } tip
            || FindByName(tip, "GrowSeekTipText") is not TextBlock text)
        {
            return;
        }

        // 总时长优先取预览真实量到的；还没量到就退回卡面那枚时长角标的数
        double total = _growVideo.DurationSeconds;
        if (!(total > 0) && GrowFloat.Content is UserProfilePostRow row)
        {
            total = row.Card.DurationMs / 1000.0;
        }

        text.Text = SeekClock(total * ratio);
        tip.Visibility = Visibility.Visible;
        tip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double tipWidth = tip.DesiredSize.Width;
        if (tip.RenderTransform is TranslateTransform move)
        {
            move.X = Math.Clamp(x - tipWidth / 2, 0, Math.Max(0, width - tipWidth));
        }
    }

    private void HideGrowSeekTip()
    {
        if (FindByName(GrowFloat, "GrowSeekTip") is { } tip)
        {
            tip.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>拖动提示的时长口径：过 1 小时才带小时，其余 mm:ss。</summary>
    private static string SeekClock(double seconds)
    {
        int whole = (int)Math.Max(0, seconds);
        int hours = whole / 3600;
        int minutes = whole % 3600 / 60;
        int secs = whole % 60;
        return hours > 0 ? $"{hours}:{minutes:00}:{secs:00}" : $"{minutes:00}:{secs:00}";
    }

    /// <summary>
    /// 浮层的展开/收缩动画：缩放 1.0↔1.16（曲线见 <see cref="GrowTimeline"/>），展开时把多出来那两截的高度
    /// 撑到位（<see cref="DependentTimeline"/>，布局属性只能这么走）—— 盒子涨到哪儿字就露到哪儿，
    /// 这两块的透明度全程不动。收缩走同一套的反向：那两截落回 Closed 与整层缩小同时跑。
    /// 平移与渐裁都只在"卡片被列表切掉"那一路才加上；代次兜住"动画没跑完又被叫去展开新卡"。
    /// </summary>
    private void AnimateGrowFloat(bool show)
    {
        if (HoverGrowKit.ScaleOf(GrowFloat) is not { } scale)
        {
            if (!show)
            {
                CollapseGrowHostWhenIdle();
            }

            return;
        }

        // 动画进行中读到的是动画当前值，正好当收缩的起点；读完再停上一发
        double currentScale = scale.ScaleX;

        // 平移那一路：展开时从卡面（0,0）挪到"整张进可见区"的位置，收起时挪回卡面
        TranslateTransform? shift = HoverGrowKit.ShiftOf(GrowFloat);
        double shiftNowX = shift?.X ?? 0;
        double shiftNowY = shift?.Y ?? 0;
        var currentOpen = _growOpenParts
            .Select(part => (part.Element, Height: part.Element.Height))
            .ToList();

        var currentBadges = GrowBadgeNames
            .Select(name => FindByName(GrowFloat, name))
            .Where(element => element is not null)
            .Select(element => (Element: element!, Opacity: element!.Opacity))
            .ToList();

        // 右下角这一组（时长 + 声音）的位移与显隐当下值也要在 Stop 之前读 —— 打断续接同一条口径
        var durationShift = (FindByName(GrowFloat, "GrowDurationBadge") as FrameworkElement)?.RenderTransform as TranslateTransform;
        var soundBadge = FindByName(GrowFloat, "GrowSoundBadge");
        var soundShift = soundBadge?.RenderTransform as TranslateTransform;
        double durationShiftNow = durationShift?.X ?? 0;
        double soundOpacityNow = soundBadge?.Opacity ?? 0;
        double soundShiftNow = soundShift?.X ?? 0;

        var (restFill, highlightFill) = GrowFills(GrowFloat);
        double restNow = restFill?.Opacity ?? 1;
        double highlightNow = highlightFill?.Opacity ?? 0;

        _growBoard?.Stop();
        _growBoard = null;

        // 上一发的 HoldEnd 一停就撒手，基准值先钉在当前，收缩时才不会整块闪回
        foreach (var part in currentOpen)
        {
            part.Element.Height = part.Height;
        }

        foreach (var badge in currentBadges)
        {
            badge.Element.Opacity = badge.Opacity;
        }

        // 右下角这组的基准值同样钉回当下，停掉上一发时不闪回
        if (durationShift is not null)
        {
            durationShift.X = durationShiftNow;
        }

        if (soundBadge is not null)
        {
            soundBadge.Opacity = soundOpacityNow;
        }

        if (soundShift is not null)
        {
            soundShift.X = soundShiftNow;
        }

        if (restFill is not null)
        {
            restFill.Opacity = restNow;
        }

        if (highlightFill is not null)
        {
            highlightFill.Opacity = highlightNow;
        }

        int version = ++_growAnimVersion;
        double fromScale = show ? GrowCardRestScale : currentScale;
        double toScale = show ? GrowCardScale : GrowCardRestScale;
        int ms = show ? HoverGrowMilliseconds : HoverCollapseMilliseconds;
        double toShiftX = show ? _growShift.X : 0;
        double toShiftY = show ? _growShift.Y : 0;

        // 动画把值写在属性之上，基准值先钉在起点，停掉动画时才不会闪回
        scale.ScaleX = fromScale;
        scale.ScaleY = fromScale;

        if (shift is not null)
        {
            shift.X = shiftNowX;
            shift.Y = shiftNowY;
        }

        var board = new Storyboard();

        Timeline scaleX = GrowTimeline(fromScale, toScale, ms, 0, show);
        Storyboard.SetTarget(scaleX, scale);
        Storyboard.SetTargetProperty(scaleX, "ScaleX");
        board.Children.Add(scaleX);

        Timeline scaleY = GrowTimeline(fromScale, toScale, ms, 0, show);
        Storyboard.SetTarget(scaleY, scale);
        Storyboard.SetTargetProperty(scaleY, "ScaleY");
        board.Children.Add(scaleY);

        // 卡片被列表某条边切掉时，浮层边展开边挪进可见区 —— 与缩放同一条曲线、同一个时长；
        // 收起走反向，落回卡面那一格。变换属性是独立动画，不走 EnableDependentAnimation。
        if (shift is not null)
        {
            foreach ((string axis, double from, double to) in
                     new[] { ("X", shiftNowX, toShiftX), ("Y", shiftNowY, toShiftY) })
            {
                if (Math.Abs(to - from) <= 0.5)
                {
                    continue;
                }

                Timeline slide = GrowTimeline(from, to, ms, 0, show);
                Storyboard.SetTarget(slide, shift);
                Storyboard.SetTargetProperty(slide, axis);
                board.Children.Add(slide);
            }
        }

        // 收回那一路把"渐裁"装上并演回 0（与缩放同时长同曲线）；展开那一路不装（ShowGrowCard 把 Clip 摘了）。
        TranslateTransform? clip = show ? null : ArmRetractClip(GrowFloat, _growClosingCard ?? _growCard);
        if (clip is not null)
        {
            foreach ((string axis, double from) in new[] { ("X", clip.X), ("Y", clip.Y) })
            {
                if (Math.Abs(from) <= 0.5)
                {
                    continue;
                }

                Timeline cut = GrowTimeline(from, 0, ms, 0, show);
                Storyboard.SetTarget(cut, clip);
                Storyboard.SetTargetProperty(cut, axis);
                board.Children.Add(cut);
            }
        }

        // 整层的透明度一动不动：浮层是实心卡片，淡入那一段会让底下的邻卡透上来。
        if (show)
        {
            if (restFill is not null)
            {
                restFill.Opacity = 0;
            }

            if (highlightFill is not null)
            {
                highlightFill.Opacity = 1;
            }

            foreach (var part in _growOpenParts)
            {
                part.Element.Height = part.Closed;   // 第一帧：这块占 Closed，盒子正好等于卡面

                Timeline open = DependentTimeline(part.Closed, part.Full, GrowExtraOpenMilliseconds, 0);
                Storyboard.SetTarget(open, part.Element);
                Storyboard.SetTargetProperty(open, "Height");
                board.Children.Add(open);
            }
        }
        else
        {
            // 收缩要把撑开的那块一起收回去（高度落回 Closed，与整层缩小同时跑）
            AddGrowRetract(board, _growOpenParts.Select(part => (part.Element, part.Closed)).ToList());
            AddGrowFillFade(board, restFill, highlightFill, restNow, highlightNow);
        }

        // 那几枚叠层：打开时淡出（视频起播后卡面是干净的）、收起时淡回
        foreach (var badge in currentBadges)
        {
            Timeline fade = new DoubleAnimation
            {
                From = badge.Opacity,
                To = show ? 0.0 : 1.0,
                Duration = TimeSpan.FromMilliseconds(GrowBadgeFadeMilliseconds),
            };
            Storyboard.SetTarget(fade, badge.Element);
            Storyboard.SetTargetProperty(fade, "Opacity");
            board.Children.Add(fade);
        }

        // 右下角这一组（时长 + 声音）：展开时长往左挪给声音腾位置（随后照常淡出），声音从右缘滑进来；
        // 收缩时长滑回贴边、把声音挤出右缘（声音往右滑的同时隐掉）。位移与缩放同曲线，显隐与角标同拍。
        if (durationShift is not null)
        {
            double toX = show ? -GrowSoundSlot : 0;
            if (Math.Abs(toX - durationShiftNow) > 0.5)
            {
                Timeline move = GrowTimeline(durationShiftNow, toX, GrowBadgeFadeMilliseconds, 0, show);
                Storyboard.SetTarget(move, durationShift);
                Storyboard.SetTargetProperty(move, "X");
                board.Children.Add(move);
            }
        }

        if (soundBadge is not null)
        {
            Timeline appear = new DoubleAnimation
            {
                From = soundOpacityNow,
                To = show ? 1.0 : 0.0,
                Duration = TimeSpan.FromMilliseconds(GrowBadgeFadeMilliseconds),
            };
            Storyboard.SetTarget(appear, soundBadge);
            Storyboard.SetTargetProperty(appear, "Opacity");
            board.Children.Add(appear);
        }

        if (soundShift is not null)
        {
            double toX = show ? 0 : GrowSoundSlideOut;
            if (Math.Abs(toX - soundShiftNow) > 0.5)
            {
                Timeline slide = GrowTimeline(soundShiftNow, toX, GrowBadgeFadeMilliseconds, 0, show);
                Storyboard.SetTarget(slide, soundShift);
                Storyboard.SetTargetProperty(slide, "X");
                board.Children.Add(slide);
            }
        }

        board.Completed += (_, _) =>
        {
            if (show)
            {
                if (version == _growAnimVersion)
                {
                    // 撑到位之后把高度钉成展开值（不还 Auto：短标题的 Auto 比 45 小，一还盒子就往回缩一格）
                    foreach (var part in _growOpenParts)
                    {
                        part.Element.Height = part.Full;
                    }

                    foreach (var badge in currentBadges)
                    {
                        badge.Element.Opacity = 0;
                    }

                    // 右下角这组钉在展开态：时长让完位、声音贴边满上
                    if (durationShift is not null)
                    {
                        durationShift.X = -GrowSoundSlot;
                    }

                    if (soundBadge is not null)
                    {
                        soundBadge.Opacity = 1;
                    }

                    if (soundShift is not null)
                    {
                        soundShift.X = 0;
                    }

                    if (restFill is not null)
                    {
                        restFill.Opacity = 0;
                    }

                    if (highlightFill is not null)
                    {
                        highlightFill.Opacity = 1;
                    }

                    // 平移钉在展开到位的那一格：HoldEnd 撒手之后位置不变
                    if (shift is not null)
                    {
                        shift.X = toShiftX;
                        shift.Y = toShiftY;
                    }
                }

                return;
            }

            if (version != _growAnimVersion || _growShowing)
            {
                return;
            }

            scale.ScaleX = 1;
            scale.ScaleY = 1;

            foreach (var part in _growOpenParts)
            {
                part.Element.Height = part.Closed;
            }

            foreach (var badge in currentBadges)
            {
                badge.Element.Opacity = 1;
            }

            // 右下角这组钉回静态：时长贴边（与卡面重合）、声音收没了
            if (durationShift is not null)
            {
                durationShift.X = 0;
            }

            if (soundBadge is not null)
            {
                soundBadge.Opacity = 0;
            }

            if (soundShift is not null)
            {
                soundShift.X = GrowSoundSlideOut;
            }

            if (restFill is not null)
            {
                restFill.Opacity = 1;
            }

            if (highlightFill is not null)
            {
                highlightFill.Opacity = 0;
            }

            // 平移钉回 0：收完之后浮层的基准位置就是卡面那一格
            if (shift is not null)
            {
                shift.X = 0;
                shift.Y = 0;
            }

            // 裁框摘掉：这一枚 ContentPresenter 会被下一张卡复用，留着就是把上一张的切口压在下一张上
            GrowFloat.Clip = null;

            _growBoard = null;
            _growClosing = false;
            _growClosingCard = null;
            CollapseGrowHostWhenIdle();
        };

        _growBoard = board;
        board.Begin();
    }

    /// <summary>
    /// 收缩时的反向那一段：撑开的那两截高度落回 Closed，与整层缩小同时跑；透明度一律不动。
    /// 从"当前高度"起收，不是从 Full 起收 —— 撑到一半就被叫去收缩的，接着那一半收。
    /// </summary>
    private static void AddGrowRetract(
        Storyboard board,
        IReadOnlyList<(FrameworkElement Element, double Closed)> openParts)
    {
        foreach (var part in openParts)
        {
            double from = part.Element.Height;
            if (double.IsNaN(from) || from <= part.Closed)
            {
                continue;   // 这一截压根没撑开过（Auto 或已经占 Closed）
            }

            Timeline close = DependentTimeline(from, part.Closed, GrowExtraOpenMilliseconds, 0);
            Storyboard.SetTarget(close, part.Element);
            Storyboard.SetTargetProperty(close, "Height");
            board.Children.Add(close);
        }
    }

    /// <summary>浮层/替身的两层底：常态层与悬停高亮层（模板里的 GrowRestFill / GrowHighlight）。
    /// 元组元素名别叫 Rest —— 那是 Roslyn 保留名，任何位置都报 CS8126。</summary>
    private static (FrameworkElement? RestLayer, FrameworkElement? HighlightLayer) GrowFills(DependencyObject host) =>
        (FindByName(host, "GrowRestFill"), FindByName(host, "GrowHighlight"));

    /// <summary>高亮消失：高亮层淡出、常态层淡入，与整层缩小同一时长。落点那一帧浮层就等于底下那张卡的常态。</summary>
    private static void AddGrowFillFade(
        Storyboard board, FrameworkElement? rest, FrameworkElement? highlight, double restFrom, double highlightFrom)
    {
        if (highlight is not null)
        {
            Timeline fade = GrowTimeline(highlightFrom, 0, HoverCollapseMilliseconds, 0, entering: false);
            Storyboard.SetTarget(fade, highlight);
            Storyboard.SetTargetProperty(fade, "Opacity");
            board.Children.Add(fade);
        }

        if (rest is not null)
        {
            Timeline fade = GrowTimeline(restFrom, 1, HoverCollapseMilliseconds, 0, entering: false);
            Storyboard.SetTarget(fade, rest);
            Storyboard.SetTargetProperty(fade, "Opacity");
            board.Children.Add(fade);
        }
    }

    /// <summary>布局属性（Height 这一类）的补间与 Fluent motion 那两条曲线都在 <see cref="HoverGrowKit"/>：
    /// 本页只留名字，两页不许把曲线抄成两本账。</summary>
    private static Timeline DependentTimeline(double from, double to, int milliseconds, int delayMilliseconds) =>
        HoverGrowKit.Dependent(from, to, milliseconds, delayMilliseconds);

    private static Timeline GrowTimeline(double from, double to, int milliseconds, int delayMilliseconds, bool entering) =>
        HoverGrowKit.Timeline(from, to, milliseconds, delayMilliseconds, entering);

    /// <summary>
    /// 把缩放原点按"整页塞不塞得下"偏一偏（算法在 <see cref="HoverGrowKit.BiasOrigin"/>）：
    /// 多出来那一圈往有空间的那侧长，位置一动不动。两头都不够时保持理想值：宁可被窗口切掉一点，也不动第一帧。
    /// 不许改成 clamp Canvas.Left/Top —— 挪位置就是把第一行那几张卡推下去。
    /// </summary>
    private Point BiasOrigin(Point ideal, Rect slot, double width, double height) =>
        HoverGrowKit.BiasOrigin(ideal, slot, width, height, GrowPageBounds(), GrowCardScale);

    /// <summary>浮层的参照边界 = 本页这块内容区（浮层画在列表之外、不裁，往上长时可以盖过页头那一行）。</summary>
    private Rect GrowPageBounds() => new(0, 0, PreviewHost.ActualWidth, PreviewHost.ActualHeight);

    /// <summary>
    /// 标题最多给几行：列表视口里能完整看到几行卡，就给它这么多行 × <see cref="GrowTitleLinesPerVisibleRow"/>，
    /// 下限是卡面那两行（第一帧要与卡面逐像素重合，再挤也不动它）。
    /// 本页的网格是系统那枚 UniformGridLayout（没有精选页那种格高尺子），行距就按被悬停这张卡的实测高 +
    /// MinRowSpacing 算。量不到视口或行距（还没布局）就回 0 —— 这一发不限行，照旧整条露出。
    /// </summary>
    private int GrowTitleLinesAllowed(FrameworkElement card)
    {
        double viewport = PageScroll.ViewportHeight > 0 ? PageScroll.ViewportHeight : PageScroll.ActualHeight;
        double pitch = card.ActualHeight > 0 ? card.ActualHeight + GrowRowSpacing : 0;
        if (viewport <= 0 || pitch <= 0)
        {
            return 0;
        }

        return Math.Max(GrowCardTitleLines, (int)Math.Floor(viewport / pitch) * GrowTitleLinesPerVisibleRow);
    }

    /// <summary>
    /// 标题一行的实测高（BodyTextBlockStyle 的行高，与卡宽无关）：临时限成一行、排一次、读高度，
    /// 再撒回不限行补排一次。这几拍都在 <c>ShowGrowCard</c> 同一发里同步走完，不会露出中间帧；
    /// 量到一次就记进 <see cref="_growTitleLine"/>，之后每次悬停只是读个数。
    /// </summary>
    private double GrowTitleLineHeight(TextBlock title)
    {
        if (_growTitleLine > 0)
        {
            return _growTitleLine;
        }

        title.MaxLines = 1;
        GrowFloat.UpdateLayout();
        _growTitleLine = title.ActualHeight;
        title.MaxLines = 0;
        GrowFloat.UpdateLayout();
        return _growTitleLine;
    }

    /// <summary>缩放原点 = 封面那一格的中心（算法在 <see cref="HoverGrowKit.CoverCenterOrigin"/>）：这样展开时
    /// 封面钉在原地，只有下面与两侧长出去；拿不到封面（模板没实例化）就退回整张的中心。</summary>
    private Point CoverCenterOrigin(double floatHeight) =>
        HoverGrowKit.CoverCenterOrigin(GrowFloat, FindByName(GrowFloat, "GrowCover"), floatHeight);

    // ===== 收藏 → 音乐：悬停横向展卡（封面原地不动，右边一栏从 0 撑开，展开即开声） =====
    // 与作品卡/精选页共用同一套浮层骨架：两层底 crossfade、替身交接、滑移、滚轮转发、滚动补位；
    // 差别只在撑开的维度 —— 那两枚是等比放大 + 向下长，这一枚只往右长：卡宽从 W 撑到 W + 196。

    /// <summary>右边那一栏撑开后的宽（播放键 + 进度 + 时间）。与模板里那块定宽内容同值。</summary>
    private const double MusicGrowPanelWidth = 196;

    /// <summary>撑开/收回的时长：与"多出来那几截"同一档（Fluent 的"点到点"曲线，布局属性走依赖动画）。</summary>
    private const int MusicGrowExpandMilliseconds = HoverGrowKit.ExtraOpenMilliseconds;

    /// <summary>
    /// 悬停事件拿到的模板根，<c>Tag</c> 挂的是这一行的数据对象（<c>Tag="{x:Bind}"</c>）；
    /// 卡面 Button 上那份 <c>Tag</c> 才是音乐 id（点卡进页用它）。两种都认，免得两处口径打架。
    /// </summary>
    private UserProfileMusicRow? MusicRowOf(FrameworkElement card) => card.Tag switch
    {
        UserProfileMusicRow row => row,
        string id when id.Length > 0 => ViewModel.Musics.FirstOrDefault(
            r => string.Equals(r.Id, id, StringComparison.Ordinal)),
        _ => null,
    };

    private void OnMusicCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement card)
        {
            return;
        }

        _musicGrowHideTimer.Stop();
        _musicGrowPointerInside = false;

        // 同一张卡又进来（指针在浮卡与卡面之间来回）：已经在放了，别再重来一遍
        if (_musicGrowRow is not null && ReferenceEquals(_musicGrowFace, card))
        {
            return;
        }

        // 作品那张详情卡让位；换到另一张音乐卡时，旧浮层在这里开始收（新卡起浮时再交给替身）
        bool wasGrown = _musicShowing || _musicClosing;
        ClearHoveredCard();

        if (MusicRowOf(card) is null)
        {
            return;
        }

        _musicGrowFace = card;
        _musicGrowTimer.Stop();
        _musicGrowTimer.Interval = TimeSpan.FromMilliseconds(
            wasGrown ? HoverGrowSwitchDelayMilliseconds : HoverGrowDelayMilliseconds);
        _musicGrowTimer.Start();
    }

    private void OnMusicCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement card || !ReferenceEquals(_musicGrowFace, card))
        {
            return;
        }

        _musicGrowTimer.Stop();

        // 指针很可能正是"从卡面挪进浮卡"：给一小段宽限，浮卡那边 PointerEntered 会把它撤掉
        if (_musicGrowRow is not null)
        {
            _musicGrowHideTimer.Start();
        }
    }

    private void OnMusicGrowTimerTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (_musicGrowFace is not { } card || MusicRowOf(card) is not { } row)
        {
            return;
        }

        ShowMusicGrowCard(card, row);
    }

    /// <summary>
    /// 浮起展卡：框压在卡面那一格（等大同位），第一帧栏宽 0、帘子在窗外 —— 盒子正好等于卡面；
    /// 随后整张往右撑到"卡宽 + 196"，帘子同步拉开，露出播放/进度/时间。
    /// </summary>
    private void ShowMusicGrowCard(FrameworkElement card, UserProfileMusicRow row)
    {
        if (card.ActualWidth <= 0 || card.ActualHeight <= 0)
        {
            return;
        }

        // 换卡起手先归还旧卡面：音乐卡原先收透明时连引用都没留，交班给替身后旧卡就永远回不来。
        RestoreAllCardFaces();

        // 上一张还浮着（或正在收）：先把它交给替身去演完，这一枚才腾出来装新卡
        FrameworkElement? live = _musicGrowCard ?? _musicClosingCard;
        if ((_musicShowing || _musicClosing) && live is not null && !ReferenceEquals(live, card))
        {
            RetireIntoMusicGhost();
        }
        else
        {
            _musicGrowBoard?.Stop();
            _musicGrowBoard = null;
        }

        MusicGrowFloat.Content = row;
        MusicGrowFloat.Width = card.ActualWidth;

        if (HoverGrowKit.ShiftOf(MusicGrowFloat) is { } restShift)
        {
            restShift.X = 0;
            restShift.Y = 0;
        }

        MusicGrowFloat.Clip = null;
        MusicGrowHost.Visibility = Visibility.Visible;
        MusicGrowFloat.UpdateLayout();

        // 卡面那一份的宽 = 卡宽 − 2（模板里那层 1px 描边），与底下那张卡逐像素同宽；展开栏此刻宽 0
        if (MusicPart<FrameworkElement>(MusicGrowFloat, "GrowBody") is { } body)
        {
            body.Width = Math.Max(1, card.ActualWidth - 2);
        }

        // 帘子先关到底：定宽内容此刻全在窗外，第一帧与卡面重合的那一拍看不见它。
        // 复用同一棵模板树（同一张卡又浮起来）时帘子保持当下位置，动画从那儿接着开，不闪一下。
        if (MusicPart<FrameworkElement>(MusicGrowFloat, "GrowPanelContent") is { } panelContent &&
            panelContent.Clip is not RectangleGeometry)
        {
            ArmMusicPanelClip(panelContent, closed: true);
        }

        // 浮层打开的那一眼 = 悬停高亮：常态层收起、高亮层满上
        var (restFill, highlightFill) = GrowFills(MusicGrowFloat);
        if (restFill is not null)
        {
            restFill.Opacity = 0;
        }

        if (highlightFill is not null)
        {
            highlightFill.Opacity = 1;
        }

        MusicGrowFloat.UpdateLayout();

        Rect slot = card.TransformToVisual(PreviewHost)
            .TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));
        Canvas.SetLeft(MusicGrowFloat, slot.X);
        Canvas.SetTop(MusicGrowFloat, slot.Y);

        // 撑开到位的整张比窗口多出多少：顶出右边时由展开动画顺带往左挪进去（第一帧位移为 0）
        _musicGrowShift = MusicSlideShift(slot, card.ActualWidth + MusicGrowPanelWidth);

        _musicGrowCard = card;
        _musicGrowRow = row;
        _musicShowing = true;
        _musicClosing = false;
        _musicClosingCard = null;
        MusicGrowHost.IsHitTestVisible = true;

        StartMusicGrowAudio(row);   // 展开即试听
        AnimateMusicGrow(show: true);

        // 卡面那一层收掉：浮卡压在它上面又比它大，两层一起画就是重影。
        // 留引用给 RestoreAllCardFaces —— 换卡交班、收起、当拍消失都要把它钉回去。
        _musicCardFace = FindByName(card, "CardFace");
        if (_musicCardFace is { } face)
        {
            face.Opacity = 0;
        }
    }

    /// <summary>
    /// 给展开栏那块定宽内容装"帘子"：矩形裁窗 196 宽、可以左右平移。
    /// 平移到 −196 = 整栏在窗外（第一帧看不见），到 0 = 全开。动画直接改这枚平移的 X。
    /// </summary>
    private static void ArmMusicPanelClip(FrameworkElement content, bool closed)
    {
        content.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, MusicGrowPanelWidth, 4096),
            Transform = new TranslateTransform { X = closed ? -MusicGrowPanelWidth : 0 },
        };
    }

    /// <summary>展开到位后整张比可见区多出多少：正数就往左挪（右边被切），塞得下就是 0。</summary>
    private Point MusicSlideShift(Rect slot, double width)
    {
        Rect page = GrowPageBounds();
        double overflow = Math.Max(0, slot.X + width - (page.X + page.Width));
        return new Point(-overflow, 0);
    }

    /// <summary>
    /// 换卡时把当前这一枚浮层原样交给 <c>MusicGrowGhost</c>，让旧的那张把"收回"演完：
    /// 宽度、帘子位置、平移都按当下的值接过去。读值必须在停动画之前——一停手就撒回基准值了。
    /// </summary>
    private void RetireIntoMusicGhost()
    {
        if (HoverGrowKit.ShiftOf(MusicGrowFloat) is not { } liveShift)
        {
            return;
        }

        Point shiftNow = new(liveShift.X, liveShift.Y);
        double widthNow = MusicGrowFloat.ActualWidth;
        double curtainNow = MusicPart<FrameworkElement>(MusicGrowFloat, "GrowPanelContent")?.Clip
            is RectangleGeometry { Transform: TranslateTransform liveCurtain }
                ? liveCurtain.X
                : -MusicGrowPanelWidth;

        var (liveRest, liveHighlight) = GrowFills(MusicGrowFloat);
        double restNow = liveRest?.Opacity ?? 1;
        double highlightNow = liveHighlight?.Opacity ?? 0;

        _musicGrowBoard?.Stop();
        _musicGrowBoard = null;
        _musicGhostBoard?.Stop();
        _musicGhostBoard = null;

        MusicGrowGhost.Content = MusicGrowFloat.Content;
        MusicGrowGhost.Width = widthNow;
        Canvas.SetLeft(MusicGrowGhost, Canvas.GetLeft(MusicGrowFloat));
        Canvas.SetTop(MusicGrowGhost, Canvas.GetTop(MusicGrowFloat));
        _musicGhostCard = _musicGrowCard ?? _musicClosingCard;
        MusicGrowGhost.Visibility = Visibility.Visible;

        // 卡面那一份的宽照抄：替身这边是同一张模板，得自己摆一次
        if (MusicPart<FrameworkElement>(MusicGrowGhost, "GrowBody") is { } ghostBody &&
            MusicPart<FrameworkElement>(MusicGrowFloat, "GrowBody") is { } liveBody)
        {
            ghostBody.Width = liveBody.Width;
        }

        // 替身的帘子按当下位置摆好，别一搬就整栏撑满
        if (MusicPart<FrameworkElement>(MusicGrowGhost, "GrowPanelContent") is { } ghostPanel)
        {
            ArmMusicPanelClip(ghostPanel, closed: false);
            if (ghostPanel.Clip is RectangleGeometry { Transform: TranslateTransform ghostCurtain })
            {
                ghostCurtain.X = curtainNow;
            }
        }

        MusicGrowGhost.UpdateLayout();

        var (ghostRest, ghostHighlight) = GrowFills(MusicGrowGhost);
        if (ghostRest is not null)
        {
            ghostRest.Opacity = restNow;
        }

        if (ghostHighlight is not null)
        {
            ghostHighlight.Opacity = highlightNow;
        }

        if (HoverGrowKit.ShiftOf(MusicGrowGhost) is { } ghostShift)
        {
            ghostShift.X = shiftNow.X;
            ghostShift.Y = shiftNow.Y;
        }

        // 收回到"卡面那一份"的宽：按替身自己的 GrowBody 算，别拿当下宽度减 196——
        // 撑到一半就换卡时，当下宽度还不到"满宽"，减出来会是个更窄的数。
        double ghostBodyWidth = MusicPart<FrameworkElement>(MusicGrowGhost, "GrowBody")?.Width ?? 0;
        double closedWidth = ghostBodyWidth > 0 ? ghostBodyWidth + 2 : Math.Max(1, widthNow - MusicGrowPanelWidth);
        int version = ++_musicGhostVersion;
        var board = new Storyboard();

        Timeline close = DependentTimeline(widthNow, closedWidth, MusicGrowExpandMilliseconds, 0);
        Storyboard.SetTarget(close, MusicGrowGhost);
        Storyboard.SetTargetProperty(close, "Width");
        board.Children.Add(close);

        if (MusicPart<FrameworkElement>(MusicGrowGhost, "GrowPanelContent")?.Clip
            is RectangleGeometry { Transform: TranslateTransform ghostSlide })
        {
            Timeline hide = GrowTimeline(curtainNow, -MusicGrowPanelWidth, MusicGrowExpandMilliseconds, 0, entering: false);
            Storyboard.SetTarget(hide, ghostSlide);
            Storyboard.SetTargetProperty(hide, "X");
            board.Children.Add(hide);
        }

        if (HoverGrowKit.ShiftOf(MusicGrowGhost) is { } ghostSlideBack && Math.Abs(shiftNow.X) > 0.5)
        {
            Timeline slide = GrowTimeline(shiftNow.X, 0, MusicGrowExpandMilliseconds, 0, entering: false);
            Storyboard.SetTarget(slide, ghostSlideBack);
            Storyboard.SetTargetProperty(slide, "X");
            board.Children.Add(slide);
        }

        AddGrowFillFade(board, ghostRest, ghostHighlight, restNow, highlightNow);

        board.Completed += (_, _) =>
        {
            if (version != _musicGhostVersion)
            {
                return;
            }

            MusicGrowGhost.Visibility = Visibility.Collapsed;
            _musicGhostBoard = null;
            _musicGhostCard = null;
            CollapseMusicGrowHostWhenIdle();
        };

        _musicGhostBoard = board;
        board.Begin();
    }

    /// <summary>
    /// 撑开/收回那一发：卡宽（布局属性，依赖动画）与帘子平移同步走同一条曲线，
    /// 顶出窗口时再带上那一截平移。整层透明度不动——浮层是实心卡片，淡入会让底下的邻卡透上来。
    /// </summary>
    private void AnimateMusicGrow(bool show)
    {
        _musicGrowBoard?.Stop();

        double bodyWidth = MusicPart<FrameworkElement>(MusicGrowFloat, "GrowBody")?.Width ?? 0;
        if (bodyWidth <= 0)
        {
            return;
        }

        double closedWidth = bodyWidth + 2;
        double openWidth = closedWidth + MusicGrowPanelWidth;
        double fromWidth = MusicGrowFloat.ActualWidth > 0 ? MusicGrowFloat.ActualWidth : closedWidth;
        double toWidth = show ? openWidth : closedWidth;

        TranslateTransform? curtain = MusicPart<FrameworkElement>(MusicGrowFloat, "GrowPanelContent")?.Clip
            is RectangleGeometry { Transform: TranslateTransform panelCurtain }
                ? panelCurtain
                : null;
        double curtainTo = show ? 0 : -MusicGrowPanelWidth;

        TranslateTransform? shift = HoverGrowKit.ShiftOf(MusicGrowFloat);
        double shiftFrom = shift?.X ?? 0;
        double shiftTo = show ? _musicGrowShift.X : 0;

        int version = ++_musicAnimVersion;
        int ms = MusicGrowExpandMilliseconds;

        // 基准值先钉在起点：动画一停手（HoldEnd）不会闪回
        MusicGrowFloat.Width = fromWidth;
        double curtainFrom = curtain?.X ?? (show ? -MusicGrowPanelWidth : 0);
        if (curtain is not null)
        {
            curtain.X = curtainFrom;
        }

        if (shift is not null)
        {
            shift.X = shiftFrom;
            shift.Y = 0;
        }

        var board = new Storyboard();

        Timeline grow = DependentTimeline(fromWidth, toWidth, ms, 0);
        Storyboard.SetTarget(grow, MusicGrowFloat);
        Storyboard.SetTargetProperty(grow, "Width");
        board.Children.Add(grow);

        if (curtain is not null)
        {
            Timeline reveal = GrowTimeline(curtainFrom, curtainTo, ms, 0, show);
            Storyboard.SetTarget(reveal, curtain);
            Storyboard.SetTargetProperty(reveal, "X");
            board.Children.Add(reveal);
        }

        if (shift is not null && Math.Abs(shiftTo - shiftFrom) > 0.5)
        {
            Timeline slide = GrowTimeline(shiftFrom, shiftTo, ms, 0, show);
            Storyboard.SetTarget(slide, shift);
            Storyboard.SetTargetProperty(slide, "X");
            board.Children.Add(slide);
        }

        if (!show)
        {
            var (restFill, highlightFill) = GrowFills(MusicGrowFloat);
            double restNow = restFill?.Opacity ?? 1;
            double highlightNow = highlightFill?.Opacity ?? 0;

            if (restFill is not null)
            {
                restFill.Opacity = restNow;
            }

            if (highlightFill is not null)
            {
                highlightFill.Opacity = highlightNow;
            }

            AddGrowFillFade(board, restFill, highlightFill, restNow, highlightNow);
        }

        board.Completed += (_, _) =>
        {
            if (version != _musicAnimVersion)
            {
                return;
            }

            MusicGrowFloat.Width = toWidth;

            if (curtain is not null)
            {
                curtain.X = curtainTo;
            }

            if (shift is not null)
            {
                shift.X = shiftTo;
            }

            _musicGrowBoard = null;

            if (!show)
            {
                _musicClosing = false;
                _musicClosingCard = null;
                CollapseMusicGrowHostWhenIdle();
            }
        };

        _musicGrowBoard = board;
        board.Begin();
    }

    /// <summary>浮层与替身都收完了才关这一层：替身还在收的时候先别把它切了。</summary>
    private void CollapseMusicGrowHostWhenIdle()
    {
        if (_musicShowing || _musicClosing || MusicGrowGhost.Visibility == Visibility.Visible)
        {
            return;
        }

        MusicGrowHost.Visibility = Visibility.Collapsed;
    }

    /// <summary>按卡片当下的格子摆一枚浮层；浮层停着时顺手重算一次"要不要往左挪"。</summary>
    private void PlaceMusicOverlay(ContentPresenter presenter, FrameworkElement? card)
    {
        if (card is null || card.ActualWidth <= 0 || VisualTreeHelper.GetParent(card) is null)
        {
            return;
        }

        Rect slot = card.TransformToVisual(PreviewHost)
            .TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));
        Canvas.SetLeft(presenter, slot.X);
        Canvas.SetTop(presenter, slot.Y);
    }

    /// <summary>列表一动就补一次位：收回那一秒里浮层跟着卡片走，终点还是那张卡的格子。</summary>
    private void RepositionMusicGrowOverlays()
    {
        PlaceMusicOverlay(MusicGrowFloat, _musicGrowCard ?? _musicClosingCard);
        PlaceMusicOverlay(MusicGrowGhost, _musicGhostCard);
        SyncMusicGrowPlacement();
    }

    /// <summary>换档、离页这种"整页瞬态作废"的场合：替身直接切掉，不等它演完。</summary>
    private void ResetMusicGrowGhost()
    {
        _musicGhostVersion++;
        _musicGhostBoard?.Stop();
        _musicGhostBoard = null;
        _musicGhostCard = null;
        MusicGrowGhost.Visibility = Visibility.Collapsed;

        if (HoverGrowKit.ShiftOf(MusicGrowGhost) is { } shift)
        {
            shift.X = 0;
            shift.Y = 0;
        }
    }

    /// <summary>收起：停声、把那一栏的宽度与帘子一起收回去，演完才隐层。</summary>
    private void HideMusicGrowCard()
    {
        _musicGrowTimer.Stop();
        _musicGrowHideTimer.Stop();

        FrameworkElement? source = _musicGrowCard;
        if (source is null && !_musicShowing)
        {
            return;
        }

        _musicGrowCard = null;
        _musicGrowRow = null;
        _musicGrowFace = null;
        _musicGrowPointerInside = false;
        _musicSeeking = false;

        // 收起这一秒演的是封面：声音先停，别在看不见的地方接着播
        _musicTick.Stop();
        _musicGrowAudio.Pause();
        _musicGrowAudio.Source = null;

        if (source is not null && FindByName(source, "CardFace") is { } face)
        {
            face.Opacity = 1;   // 被浮卡压住的那一层先归位，收回动画里就能看见它回来
        }

        _musicShowing = false;
        _musicClosing = true;
        _musicClosingCard = source;

        MusicGrowHost.IsHitTestVisible = false;
        AnimateMusicGrow(show: false);
    }

    /// <summary>展开即试听：<c>mc_list</c> 自带的 play_url 直接喂播放器；没有地址就先说"正在读取"，补一发再起播。</summary>
    private void StartMusicGrowAudio(UserProfileMusicRow row)
    {
        _musicTick.Stop();
        _musicGrowAudio.Pause();
        _musicGrowAudio.Source = null;

        SetMusicGrowProgress(0);
        SetMusicGrowTime("0:00 / 0:00");

        string audio = row.Music.Play;
        if (audio.Length > 0)
        {
            PlayMusicGrowAudio(audio);
            return;
        }

        if (MusicPart<Button>(MusicGrowFloat, "GrowPlayButton") is { } button)
        {
            button.IsEnabled = false;
        }

        SetMusicGrowTime("正在读取音频…");
        SetMusicGrowGlyph();
        _ = FetchMusicGrowAudioAsync(row);
    }

    /// <summary>
    /// 给没有地址的那一行补一发：走 music/aweme 首条作品的 music.play_url（原声这一档最稳的一路，
    /// 详情端点对「原声」多半不给 play_url）。补到的地址写回行里，随缓存一起落盘，下次不再多发。
    /// </summary>
    private async Task FetchMusicGrowAudioAsync(UserProfileMusicRow row)
    {
        string audio = string.Empty;
        try
        {
            audio = await Task.Run(() => Douyin.Feed.MusicAudioFallbackAsync(row.Id, CancellationToken.None));
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 音乐音频读取失败 " + ex.Message);
        }

        if (audio.Length == 0)
        {
            OnUi(() =>
            {
                if (!ReferenceEquals(_musicGrowRow, row))
                {
                    return;
                }

                if (MusicPart<Button>(MusicGrowFloat, "GrowPlayButton") is { } button)
                {
                    button.IsEnabled = false;
                }

                SetMusicGrowTime("无法读取到对应音频");
            });

            return;
        }

        // 不管卡还在不在，这一行都补上：缓存下次落盘就带着它
        row.SetPlay(audio);

        // 回来时浮卡已经换了/收了：只补行，不起播
        OnUi(() =>
        {
            if (!ReferenceEquals(_musicGrowRow, row))
            {
                return;
            }

            PlayMusicGrowAudio(audio);
        });
    }

    private void PlayMusicGrowAudio(string audio)
    {
        if (MusicPart<Button>(MusicGrowFloat, "GrowPlayButton") is { } button)
        {
            button.IsEnabled = true;
        }

        _musicGrowAudio.Source = MediaSource.CreateFromUri(new Uri(audio));
        ApplyMusicGrowVolume();   // 每次起播前按当前设置定音，免得上一页改了总闸这里还拿旧值
        _musicGrowAudio.Play();
        _musicTick.Start();
        SetMusicGrowGlyph();
    }

    private void OnMusicGrowPlayClick(object sender, RoutedEventArgs e)
    {
        if (_musicGrowAudio.Source is null)
        {
            return;
        }

        if (_musicGrowAudio.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
        {
            _musicGrowAudio.Pause();
        }
        else
        {
            _musicGrowAudio.Play();
        }

        SetMusicGrowGlyph();
    }

    private void UpdateMusicGrowProgress()
    {
        MediaPlaybackSession session = _musicGrowAudio.PlaybackSession;
        double total = session.NaturalDuration.TotalSeconds;
        double position = session.Position.TotalSeconds;

        SetMusicGrowProgress(total > 0 ? Math.Clamp(position / total, 0, 1) : 0);
        SetMusicGrowTime(FormatClock(position) + " / " + FormatClock(total));
        SetMusicGrowGlyph();
    }

    private void SetMusicGrowTime(string text)
    {
        if (MusicPart<TextBlock>(MusicGrowFloat, "GrowTime") is { } label)
        {
            label.Text = text;
        }
    }

    private void SetMusicGrowProgress(double ratio)
    {
        if (MusicPart<ProgressBar>(MusicGrowFloat, "GrowSeekBar") is { } bar)
        {
            bar.Value = ratio;
        }
    }

    /// <summary>秒 → m:ss（过一小时补到 h:mm:ss）；时长还没量出来时（0）照 0:00 说。</summary>
    private static string FormatClock(double seconds) =>
        seconds <= 0
            ? "0:00"
            : TimeSpan.FromSeconds(seconds).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss");

    private void SetMusicGrowGlyph()
    {
        bool playing = _musicGrowAudio.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
        if (MusicPart<FontIcon>(MusicGrowFloat, "GrowPlayGlyph") is { } glyph)
        {
            glyph.Glyph = playing ? "\uE769" : "\uE768";
        }
    }

    /// <summary>点展卡（不是播放按钮/进度条）进音乐页，与点卡面同一条路。</summary>
    private void OnMusicGrowTapped(object sender, TappedRoutedEventArgs e)
    {
        // 播放按钮的 Tapped 也会冒上来：从原始命中点往上走，碰到按钮就当作"只按了按钮"
        for (DependencyObject? node = e.OriginalSource as DependencyObject; node is not null;
             node = VisualTreeHelper.GetParent(node))
        {
            if (node is Button)
            {
                return;
            }

            if (ReferenceEquals(node, MusicGrowFloat))
            {
                break;
            }
        }

        if (_musicGrowRow is not { } row)
        {
            return;
        }

        DismissAllGrowCardsImmediately();
        MusicDetailPage.Open(Frame, row.Id, row.Music.Cover, row.Music.Play);
    }

    private void OnMusicGrowPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _musicGrowPointerInside = true;
        _musicGrowHideTimer.Stop();
    }

    /// <summary>指针离开浮卡：先给一段宽限（可能正要挪回卡面），到点还没回来才收。</summary>
    private void OnMusicGrowPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _musicGrowPointerInside = false;
        if (_musicGrowRow is not null)
        {
            _musicGrowHideTimer.Start();
        }
    }

    // ---- 播进度条：按下即定位、按住跟手；点/拖都截住，不冒到"点卡进音乐页" ----

    private void OnMusicGrowSeekPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement host)
        {
            return;
        }

        _musicSeeking = true;
        host.CapturePointer(e.Pointer);
        SeekMusicGrow(host, e);
        e.Handled = true;
    }

    private void OnMusicGrowSeekMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_musicSeeking || sender is not FrameworkElement host)
        {
            return;
        }

        SeekMusicGrow(host, e);
        e.Handled = true;
    }

    private void OnMusicGrowSeekReleased(object sender, PointerRoutedEventArgs e)
    {
        _musicSeeking = false;
        if (sender is FrameworkElement host)
        {
            host.ReleasePointerCapture(e.Pointer);
        }

        e.Handled = true;
    }

    private void OnMusicGrowSeekCaptureLost(object sender, PointerRoutedEventArgs e) => _musicSeeking = false;

    private void OnMusicGrowSeekTapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;

    private void SeekMusicGrow(FrameworkElement host, PointerRoutedEventArgs e)
    {
        MediaPlaybackSession session = _musicGrowAudio.PlaybackSession;
        double total = session.NaturalDuration.TotalSeconds;
        if (total <= 0 || host.ActualWidth <= 0)
        {
            return;
        }

        double x = Math.Clamp(e.GetCurrentPoint(host).Position.X, 0, host.ActualWidth);
        session.Position = TimeSpan.FromSeconds(total * (x / host.ActualWidth));
        UpdateMusicGrowProgress();
    }

    /// <summary>
    /// 按名字从浮层这棵模板树里取一件（模板实例没有字段，每次现找）。
    /// 不在 UI 线程上时直接回空：可视树只能在 UI 线程上走，跨线程一碰就是 0x8001010E。
    /// 调用方本来就按"取不到就跳过"写的，所以这里退空是安全的兜底。
    /// </summary>
    private T? MusicPart<T>(DependencyObject root, string name)
        where T : FrameworkElement =>
        DispatcherQueue.HasThreadAccess ? FindByName(root, name) as T : null;

    /// <summary>按 x:Name 在子树里找一件浮卡部件（两层底、撑开那几截、视频占位都靠名字拿）。
    /// 浮层与替身共用同一张模板，所以每次都得从各自那棵子树里现找，不能记账——实现共用 <see cref="HoverGrowKit"/>。</summary>
    private static FrameworkElement? FindByName(DependencyObject root, string name) =>
        HoverGrowKit.FindByName(root, name);

    // ===== 收藏 → 收藏夹：悬停展卡 =====
    // 骨架逐项照精选页 / 本页作品卡：悬停 0.5 秒（已浮着换卡 0.1 秒）、1.0→1.16 等比缩放（原点在封面中心）、
    // 第一帧与卡面逐像素重合、下面那一截从 0 撑到实测高、两层底 crossfade、边缘偏移 / 渐裁 /
    // 滚动补位 / 换卡替身 / 滚轮转发。差别只有两处：
    //   · 展开那一拍把封面交给 FlipView（静态封面垫在底下，第一帧不会多出翻页键）；
    //   · 额外内容写的是 FlipView 当前这页的作品标题，翻页即换（行上的 CurrentPreviewTitle）。

    private static UserProfileCollectFolderRow? FolderRowOf(FrameworkElement? element)
    {
        for (FrameworkElement? node = element; node is not null;
             node = VisualTreeHelper.GetParent(node) as FrameworkElement)
        {
            if (node.Tag is UserProfileCollectFolderRow row)
            {
                return row;
            }
        }

        return null;
    }

    private void CancelPendingFolderGrow()
    {
        _folderGrowTimer.Stop();
        _folderGrowFace = null;
    }

    private void OnFolderCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement card)
        {
            return;
        }

        _folderGrowHideTimer.Stop();
        _folderGrowPointerInside = false;

        // 同一张卡又进来（指针在卡面与浮卡之间来回）：已经在放着就别重来
        if (_folderShowing && ReferenceEquals(_folderGrowCard, card))
        {
            return;
        }

        bool wasGrown = _folderShowing || _folderClosing;
        HidePostAndMusicGrowCards();

        if (FolderRowOf(card) is not { } row)
        {
            return;
        }

        _folderGrowFace = card;
        _folderGrowTimer.Stop();
        _folderGrowTimer.Interval = TimeSpan.FromMilliseconds(
            wasGrown ? HoverGrowSwitchDelayMilliseconds : HoverGrowDelayMilliseconds);
        _folderGrowTimer.Start();

        // 先按"真被悬停的这一把夹"取第一页封面 + 标题；结果挂在那一行上。
        // 悬停这 0.5 秒正好当预取窗口；展卡真浮起后 ShowFolderGrowCard 会再续拉余下页。
        _ = ViewModel.EnsureFolderPreviewsAsync(row);
    }

    private void OnFolderCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement card || !ReferenceEquals(_folderGrowFace, card))
        {
            return;
        }

        _folderGrowTimer.Stop();
        if (_folderGrowRow is not null)
        {
            _folderGrowHideTimer.Start();   // 给指针从卡面挪进浮卡留一点宽限
        }
    }

    private void OnFolderGrowTimerTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (_folderGrowFace is not { } card || FolderRowOf(card) is not { } row)
        {
            return;
        }

        ShowFolderGrowCard(card, row);
    }

    /// <summary>额外内容那一截的裁窗：第一帧整块推到盒子上沿之外，随高度一起拉开，字不会从 0 高的盒子里溢出来。</summary>
    private void ArmFolderExtraClip(FrameworkElement extra, bool closed)
    {
        double full = Math.Max(1, _folderExtraFull);
        extra.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, 100000, full),
            Transform = new TranslateTransform { Y = closed ? -full : 0 },
        };
    }

    private static TranslateTransform? FolderExtraClipShift(FrameworkElement? extra) =>
        extra?.Clip is RectangleGeometry { Transform: TranslateTransform shift } ? shift : null;

    private static double FolderExtraHeightNow(FrameworkElement? extra) =>
        extra is not null && !double.IsNaN(extra.Height) ? extra.Height : 0;

    /// <summary>
    /// 浮起展卡：框压在卡面那一格（等大同位），第一帧只有卡面那两截、静态封面亮着；
    /// 随后缩放 1.0→1.16、额外内容从 0 撑到实测高、FlipView 淡上来接管封面。
    /// </summary>
    private void ShowFolderGrowCard(FrameworkElement card, UserProfileCollectFolderRow row)
    {
        if (card.ActualWidth <= 0 || card.ActualHeight <= 0)
        {
            return;
        }

        // 换卡起手就归还旧卡面：下面 RetireIntoFolderGhost 把浮层交给替身后，
        // _folderFace 这一格马上会被新卡顶掉；等下次收起再还原就晚了 —— 旧卡会空白一整段。
        // 同卡重浮也走这里，无副作用（随后再把这一枚重新收透明）。
        RestoreAllCardFaces();

        // 上一张还浮着（或正在收）：先交给替身把收缩演完，这一枚才腾出来装新卡
        FrameworkElement? live = _folderGrowCard ?? _folderClosingCard;
        if ((_folderShowing || _folderClosing) && live is not null && !ReferenceEquals(live, card))
        {
            RetireIntoFolderGhost();
        }
        else
        {
            _folderGrowBoard?.Stop();
            _folderGrowBoard = null;
        }

        FolderGrowFloat.Content = row;
        FolderGrowFloat.Width = card.ActualWidth;

        // 先亮层并排一次：Canvas 之前是 Collapsed，模板树要实例化之后按名字才找得着部件。
        // 下面这一串复位与量尺寸都在同一发里走完，不会露出中间帧。
        FolderGrowHost.Visibility = Visibility.Visible;
        FolderGrowFloat.UpdateLayout();

        if (HoverGrowKit.ScaleOf(FolderGrowFloat) is { } scale)
        {
            scale.ScaleX = GrowCardRestScale;
            scale.ScaleY = GrowCardRestScale;
        }

        if (HoverGrowKit.ShiftOf(FolderGrowFloat) is { } shift)
        {
            shift.X = 0;
            shift.Y = 0;
        }

        FolderGrowFloat.Clip = null;

        // 模板树会被复用：上一张留下的撑开高度、FlipView 页码与淡入值都得先归位
        if (FindByName(FolderGrowFloat, "GrowExtra") is { } reusedExtra)
        {
            reusedExtra.Height = double.NaN;
            reusedExtra.Clip = null;
        }

        if (FindByName(FolderGrowFloat, "GrowFlip") is FlipView flip)
        {
            flip.Opacity = 0;
            flip.SelectedIndex = 0;   // 第一格就是卡面那张封面
        }

        row.SetPreviewIndex(0);

        FolderGrowFloat.UpdateLayout();

        var (restFill, highlightFill) = GrowFills(FolderGrowFloat);
        if (restFill is not null)
        {
            restFill.Opacity = 0;
        }

        if (highlightFill is not null)
        {
            highlightFill.Opacity = 1;
        }

        // 先按"撑到位"量盒子：缩放原点、边缘偏移都按展开到位的尺寸算。
        FrameworkElement? extra = FindByName(FolderGrowFloat, "GrowExtra");
        _folderExtraFull = extra?.ActualHeight ?? 0;
        double width = FolderGrowFloat.ActualWidth;
        double height = FolderGrowFloat.ActualHeight;

        Point ideal = HoverGrowKit.CoverCenterOrigin(
            FolderGrowFloat, FindByName(FolderGrowFloat, "GrowCover"), height);
        Rect slot = card.TransformToVisual(PreviewHost)
            .TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));
        Point origin = BiasOrigin(ideal, slot, width, height);
        FolderGrowFloat.RenderTransformOrigin = origin;
        Canvas.SetLeft(FolderGrowFloat, slot.X);
        Canvas.SetTop(FolderGrowFloat, slot.Y);

        _folderShift = GrowSlideShift(slot, width, height, origin);

        // 第一帧：额外那一截收成 0，裁窗整块推到盒子上沿之外 —— 盒子正好等于卡面。
        if (extra is not null && _folderExtraFull > 0)
        {
            ArmFolderExtraClip(extra, closed: true);
            extra.Height = 0;
        }

        _folderGrowCard = card;
        _folderGrowRow = row;
        _folderShowing = true;
        _folderClosing = false;
        _folderClosingCard = null;
        FolderGrowHost.IsHitTestVisible = true;
        AnimateFolderGrow(show: true);

        // 展卡真浮起来了才深挖这一把夹：悬停那发只拉了第一页，这里续拉到「夹内条数 / 100 条 / 10 页」
        // 里最先到的上限。新封面走 ObservableCollection 增量进 FlipView，SelectedIndex 不动。
        _ = ViewModel.ExpandFolderPreviewsAsync(row);

        // 卡面那一层收掉：浮卡压在它上面又比它大，两层一起画就是重影
        _folderFace = FindByName(card, "CardFace");
        if (_folderFace is { } face)
        {
            face.Opacity = 0;
        }
    }

    /// <summary>展开 / 收起那一发：缩放、平移、额外内容的高度与裁窗、FlipView 淡入淡出、两层底同一拍走。</summary>
    private void AnimateFolderGrow(bool show)
    {
        if (HoverGrowKit.ScaleOf(FolderGrowFloat) is not { } scale)
        {
            if (!show)
            {
                CollapseFolderGrowHostWhenIdle();
            }

            return;
        }

        // 读当下值必须在停上一发动画之前（一停手 HoldEnd 撒手，读到的只是基准值）
        double currentScale = scale.ScaleX;
        TranslateTransform? shift = HoverGrowKit.ShiftOf(FolderGrowFloat);
        double shiftNowX = shift?.X ?? 0;
        double shiftNowY = shift?.Y ?? 0;

        FrameworkElement? extra = FindByName(FolderGrowFloat, "GrowExtra");
        FrameworkElement? flip = FindByName(FolderGrowFloat, "GrowFlip");
        TranslateTransform? clipShift = FolderExtraClipShift(extra);
        double heightNow = FolderExtraHeightNow(extra);
        double clipNow = clipShift?.Y ?? (show ? -_folderExtraFull : 0);
        double flipNow = flip?.Opacity ?? 0;

        var (restFill, highlightFill) = GrowFills(FolderGrowFloat);
        double restNow = restFill?.Opacity ?? 1;
        double highlightNow = highlightFill?.Opacity ?? 0;

        _folderGrowBoard?.Stop();
        _folderGrowBoard = null;

        scale.ScaleX = currentScale;
        scale.ScaleY = currentScale;
        if (shift is not null)
        {
            shift.X = shiftNowX;
            shift.Y = shiftNowY;
        }

        if (extra is not null)
        {
            extra.Height = heightNow;
        }

        if (clipShift is not null)
        {
            clipShift.Y = clipNow;
        }

        if (flip is not null)
        {
            flip.Opacity = flipNow;
        }

        if (restFill is not null)
        {
            restFill.Opacity = restNow;
        }

        if (highlightFill is not null)
        {
            highlightFill.Opacity = highlightNow;
        }

        int version = ++_folderAnimVersion;
        double fromScale = show ? GrowCardRestScale : currentScale;
        double toScale = show ? GrowCardScale : GrowCardRestScale;
        int ms = show ? HoverGrowMilliseconds : HoverCollapseMilliseconds;
        double toShiftX = show ? _folderShift.X : 0;
        double toShiftY = show ? _folderShift.Y : 0;
        double toHeight = show ? _folderExtraFull : 0;
        double toClip = show ? 0 : -_folderExtraFull;
        double toFlip = show ? 1 : 0;

        var board = new Storyboard();

        Timeline scaleX = GrowTimeline(fromScale, toScale, ms, 0, show);
        Storyboard.SetTarget(scaleX, scale);
        Storyboard.SetTargetProperty(scaleX, "ScaleX");
        board.Children.Add(scaleX);

        Timeline scaleY = GrowTimeline(fromScale, toScale, ms, 0, show);
        Storyboard.SetTarget(scaleY, scale);
        Storyboard.SetTargetProperty(scaleY, "ScaleY");
        board.Children.Add(scaleY);

        if (shift is not null)
        {
            foreach ((string axis, double from, double to) in
                     new[] { ("X", shiftNowX, toShiftX), ("Y", shiftNowY, toShiftY) })
            {
                if (Math.Abs(to - from) <= 0.5)
                {
                    continue;
                }

                Timeline slide = GrowTimeline(from, to, ms, 0, show);
                Storyboard.SetTarget(slide, shift);
                Storyboard.SetTargetProperty(slide, axis);
                board.Children.Add(slide);
            }
        }

        // 额外内容：高度与裁窗用同一条曲线、同一时长，盒子涨到哪儿字就露到哪儿。
        if (extra is not null && _folderExtraFull > 0)
        {
            Timeline open = DependentTimeline(heightNow, toHeight, GrowExtraOpenMilliseconds, 0);
            Storyboard.SetTarget(open, extra);
            Storyboard.SetTargetProperty(open, "Height");
            board.Children.Add(open);
        }

        if (clipShift is not null)
        {
            Timeline reveal = DependentTimeline(clipNow, toClip, GrowExtraOpenMilliseconds, 0);
            Storyboard.SetTarget(reveal, clipShift);
            Storyboard.SetTargetProperty(reveal, "Y");
            board.Children.Add(reveal);
        }

        // 封面换班：静态封面始终垫着，FlipView 淡上来坐封面那一格；
        // 它自带的原生导航键跟着这一拍一起出现，显隐全由控件自己管。
        if (flip is not null)
        {
            Timeline fade = GrowTimeline(flipNow, toFlip, GrowExtraOpenMilliseconds, 0, show);
            Storyboard.SetTarget(fade, flip);
            Storyboard.SetTargetProperty(fade, "Opacity");
            board.Children.Add(fade);
        }

        if (show)
        {
            if (restFill is not null)
            {
                restFill.Opacity = 0;
            }

            if (highlightFill is not null)
            {
                highlightFill.Opacity = 1;
            }
        }
        else
        {
            AddFolderFillFade(board, restFill, highlightFill, restNow, highlightNow, ms);

            // 收回那一路的"渐裁"：落回卡面那一格时与底下的固态卡可见区一致
            TranslateTransform? retract = ArmRetractClip(FolderGrowFloat, _folderClosingCard ?? _folderGrowCard);
            if (retract is not null)
            {
                foreach ((string axis, double from) in new[] { ("X", retract.X), ("Y", retract.Y) })
                {
                    if (Math.Abs(from) <= 0.5)
                    {
                        continue;
                    }

                    Timeline cut = GrowTimeline(from, 0, ms, 0, false);
                    Storyboard.SetTarget(cut, retract);
                    Storyboard.SetTargetProperty(cut, axis);
                    board.Children.Add(cut);
                }
            }
        }

        board.Completed += (_, _) =>
        {
            if (version != _folderAnimVersion)
            {
                return;
            }

            scale.ScaleX = toScale;
            scale.ScaleY = toScale;
            if (shift is not null)
            {
                shift.X = toShiftX;
                shift.Y = toShiftY;
            }

            if (extra is not null)
            {
                extra.Height = toHeight;
            }

            if (clipShift is not null)
            {
                clipShift.Y = toClip;
            }

            if (flip is not null)
            {
                flip.Opacity = toFlip;
            }

            _folderGrowBoard = null;
            if (!show)
            {
                _folderClosing = false;
                _folderClosingCard = null;
                FolderGrowFloat.Clip = null;
                CollapseFolderGrowHostWhenIdle();
            }
        };

        _folderGrowBoard = board;
        board.Begin();
    }

    private static void AddFolderFillFade(
        Storyboard board, FrameworkElement? rest, FrameworkElement? highlight,
        double restFrom, double highlightFrom, int ms)
    {
        if (highlight is not null)
        {
            Timeline fade = GrowTimeline(highlightFrom, 0, ms, 0, entering: false);
            Storyboard.SetTarget(fade, highlight);
            Storyboard.SetTargetProperty(fade, "Opacity");
            board.Children.Add(fade);
        }

        if (rest is not null)
        {
            Timeline fade = GrowTimeline(restFrom, 1, ms, 0, entering: false);
            Storyboard.SetTarget(fade, rest);
            Storyboard.SetTargetProperty(fade, "Opacity");
            board.Children.Add(fade);
        }
    }

    /// <summary>换卡时把当前这枚浮层原样交给替身：缩放、平移、撑开高度、裁窗、FlipView 页码与两层底都按当下值接过去。</summary>
    private void RetireIntoFolderGhost()
    {
        if (HoverGrowKit.ScaleOf(FolderGrowFloat) is not { } live)
        {
            return;
        }

        double scaleNow = live.ScaleX;
        Point shiftNow = HoverGrowKit.ShiftOf(FolderGrowFloat) is { } liveShift
            ? new Point(liveShift.X, liveShift.Y)
            : default;
        FrameworkElement? extra = FindByName(FolderGrowFloat, "GrowExtra");
        double heightNow = FolderExtraHeightNow(extra);
        double clipNow = FolderExtraClipShift(extra)?.Y ?? -_folderExtraFull;
        double flipNow = FindByName(FolderGrowFloat, "GrowFlip")?.Opacity ?? 0;
        int flipIndex = FindByName(FolderGrowFloat, "GrowFlip") is FlipView liveFlip ? liveFlip.SelectedIndex : 0;
        var (liveRest, liveHighlight) = GrowFills(FolderGrowFloat);
        double restNow = liveRest?.Opacity ?? 1;
        double highlightNow = liveHighlight?.Opacity ?? 0;

        _folderGrowBoard?.Stop();
        _folderGrowBoard = null;
        _folderGhostBoard?.Stop();
        _folderGhostBoard = null;

        FolderGrowGhost.Content = FolderGrowFloat.Content;
        FolderGrowGhost.Width = FolderGrowFloat.ActualWidth;
        Canvas.SetLeft(FolderGrowGhost, Canvas.GetLeft(FolderGrowFloat));
        Canvas.SetTop(FolderGrowGhost, Canvas.GetTop(FolderGrowFloat));
        FolderGrowGhost.RenderTransformOrigin = FolderGrowFloat.RenderTransformOrigin;
        FolderGrowGhost.Clip = null;
        _folderGhostCard = _folderGrowCard ?? _folderClosingCard;
        FolderGrowGhost.Visibility = Visibility.Visible;
        FolderGrowGhost.UpdateLayout();

        ScaleTransform? ghostScale = HoverGrowKit.ScaleOf(FolderGrowGhost);
        if (ghostScale is null)
        {
            FolderGrowGhost.Visibility = Visibility.Collapsed;
            return;
        }

        ghostScale.ScaleX = scaleNow;
        ghostScale.ScaleY = scaleNow;

        if (HoverGrowKit.ShiftOf(FolderGrowGhost) is { } ghostShift)
        {
            ghostShift.X = shiftNow.X;
            ghostShift.Y = shiftNow.Y;
        }

        if (FindByName(FolderGrowGhost, "GrowExtra") is { } ghostExtra)
        {
            ghostExtra.Height = heightNow;
            ArmFolderExtraClip(ghostExtra, closed: false);
            if (FolderExtraClipShift(ghostExtra) is { } ghostClip)
            {
                ghostClip.Y = clipNow;
            }
        }

        if (FindByName(FolderGrowGhost, "GrowFlip") is FlipView ghostFlip)
        {
            ghostFlip.SelectedIndex = Math.Max(0, flipIndex);
            ghostFlip.Opacity = flipNow;
        }

        var (ghostRest, ghostHighlight) = GrowFills(FolderGrowGhost);
        if (ghostRest is not null)
        {
            ghostRest.Opacity = restNow;
        }

        if (ghostHighlight is not null)
        {
            ghostHighlight.Opacity = highlightNow;
        }

        int version = ++_folderGhostVersion;
        int ms = GrowExtraOpenMilliseconds;
        var board = new Storyboard();

        Timeline close = GrowTimeline(scaleNow, GrowCardRestScale, ms, 0, entering: false);
        Storyboard.SetTarget(close, ghostScale);
        Storyboard.SetTargetProperty(close, "ScaleX");
        board.Children.Add(close);

        Timeline closeY = GrowTimeline(scaleNow, GrowCardRestScale, ms, 0, entering: false);
        Storyboard.SetTarget(closeY, ghostScale);
        Storyboard.SetTargetProperty(closeY, "ScaleY");
        board.Children.Add(closeY);

        if (HoverGrowKit.ShiftOf(FolderGrowGhost) is { } slide && (Math.Abs(shiftNow.X) > 0.5 || Math.Abs(shiftNow.Y) > 0.5))
        {
            foreach ((string axis, double from, double to) in
                     new[] { ("X", shiftNow.X, 0d), ("Y", shiftNow.Y, 0d) })
            {
                if (Math.Abs(from - to) <= 0.5)
                {
                    continue;
                }

                Timeline back = GrowTimeline(from, to, ms, 0, entering: false);
                Storyboard.SetTarget(back, slide);
                Storyboard.SetTargetProperty(back, axis);
                board.Children.Add(back);
            }
        }

        if (FindByName(FolderGrowGhost, "GrowExtra") is { } targetExtra && _folderExtraFull > 0)
        {
            Timeline shrink = DependentTimeline(heightNow, 0, ms, 0);
            Storyboard.SetTarget(shrink, targetExtra);
            Storyboard.SetTargetProperty(shrink, "Height");
            board.Children.Add(shrink);
        }

        if (FolderExtraClipShift(FindByName(FolderGrowGhost, "GrowExtra")) is { } targetClip)
        {
            Timeline curtain = DependentTimeline(clipNow, -_folderExtraFull, ms, 0);
            Storyboard.SetTarget(curtain, targetClip);
            Storyboard.SetTargetProperty(curtain, "Y");
            board.Children.Add(curtain);
        }

        if (FindByName(FolderGrowGhost, "GrowFlip") is { } targetFlip)
        {
            Timeline outFade = GrowTimeline(flipNow, 0, ms, 0, entering: false);
            Storyboard.SetTarget(outFade, targetFlip);
            Storyboard.SetTargetProperty(outFade, "Opacity");
            board.Children.Add(outFade);
        }

        AddFolderFillFade(board, ghostRest, ghostHighlight, restNow, highlightNow, ms);

        board.Completed += (_, _) =>
        {
            if (version != _folderGhostVersion)
            {
                return;
            }

            FolderGrowGhost.Visibility = Visibility.Collapsed;
            FolderGrowGhost.Clip = null;
            _folderGhostBoard = null;
            _folderGhostCard = null;
            CollapseFolderGrowHostWhenIdle();
        };

        _folderGhostBoard = board;
        board.Begin();
    }

    /// <summary>换档、离页这种"整页瞬态作废"的场合：替身直接切掉，不等它演完。</summary>
    private void ResetFolderGrowGhost()
    {
        _folderGhostVersion++;
        _folderGhostBoard?.Stop();
        _folderGhostBoard = null;
        _folderGhostCard = null;
        FolderGrowGhost.Visibility = Visibility.Collapsed;
        FolderGrowGhost.Clip = null;

        if (HoverGrowKit.ScaleOf(FolderGrowGhost) is { } scale)
        {
            scale.ScaleX = GrowCardRestScale;
            scale.ScaleY = GrowCardRestScale;
        }

        if (HoverGrowKit.ShiftOf(FolderGrowGhost) is { } shift)
        {
            shift.X = 0;
            shift.Y = 0;
        }
    }

    /// <summary>浮层与替身都收完了才关这一层。</summary>
    private void CollapseFolderGrowHostWhenIdle()
    {
        if (_folderShowing || _folderClosing || FolderGrowGhost.Visibility == Visibility.Visible)
        {
            return;
        }

        FolderGrowHost.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 三套展卡共用的边缘平移（作品卡 / 收藏夹；音乐卡另有 MusicSlideShift，Y 恒 0）。
    /// 浮层都画在列表之外的 Canvas 里，ScrollViewer 裁不到它们：HoverGrowKit.SlideShift
    /// 那支「卡片被页面顶边切掉 → 把浮层往下推」在这里是错的，只会让浮层相对锚卡下沉。
    /// 页面初打开时列表从骨架切到真数据、滚动位置还要再稳一次，这一拍量到的格子偏上
    /// 就推出一个正 Y，布局稳了又被补位重算成 0 ——「下沉然后恢复」正是这一推一收；
    /// 滚得越多推得越多。所以只保留「被页面底边切时往上挪」，Y 不许为正。
    /// </summary>
    private Point GrowSlideShift(Rect slot, double width, double height, Point origin)
    {
        Point wanted = HoverGrowKit.SlideShift(
            slot, width, height, origin, GrowPageBounds(), GrowCardScale, GrowEdgeInset);
        return new Point(wanted.X, Math.Min(0, wanted.Y));
    }

    /// <summary>布局每稳一次，三套浮层各自按锚卡的当下格子复量一次（不再只等 ViewChanged）。</summary>
    private void OnPreviewHostLayoutUpdated(object? sender, object e)
    {
        SyncPostGrowPlacement();
        SyncMusicGrowPlacement();
        SyncFolderGrowPlacement();
    }

    /// <summary>
    /// 复量一枚浮层：位置只在真变了才写（否则这次写入又会触发下一发 LayoutUpdated），
    /// 平移只在这一枚没演动画时同步。返回这次采用的平移，调用方拿它更新自己的账本。
    /// </summary>
    private Point? SyncPlacement(
        ContentPresenter presenter, FrameworkElement card, Storyboard? board,
        Func<Rect, Point> wantedShift)
    {
        if (card.ActualWidth <= 0 || VisualTreeHelper.GetParent(card) is null ||
            presenter.ActualHeight <= 0)
        {
            return null;
        }

        Rect slot = card.TransformToVisual(PreviewHost)
            .TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));

        double left = Canvas.GetLeft(presenter);
        double top = Canvas.GetTop(presenter);
        if (double.IsNaN(left) || double.IsNaN(top) ||
            Math.Abs(left - slot.X) > 0.5 || Math.Abs(top - slot.Y) > 0.5)
        {
            Canvas.SetLeft(presenter, slot.X);
            Canvas.SetTop(presenter, slot.Y);
        }

        if (board is not null || HoverGrowKit.ShiftOf(presenter) is not { } shift)
        {
            return null;   // 动画在跑：平移交给那一发，别抢
        }

        Point wanted = wantedShift(slot);
        if (Math.Abs(shift.X - wanted.X) <= 0.5 && Math.Abs(shift.Y - wanted.Y) <= 0.5)
        {
            return null;   // 已经对齐：不写，也不动账本
        }

        shift.X = wanted.X;
        shift.Y = wanted.Y;
        return wanted;
    }

    private void SyncPostGrowPlacement()
    {
        if (!_growShowing || _growCard is not { } card)
        {
            return;
        }

        if (SyncPlacement(GrowFloat, card, _growBoard,
                slot => GrowSlideShift(slot, GrowFloat.ActualWidth, GrowFloat.ActualHeight,
                    GrowFloat.RenderTransformOrigin)) is { } wanted)
        {
            _growShift = wanted;
        }
    }

    private void SyncMusicGrowPlacement()
    {
        if (!_musicShowing || _musicGrowCard is not { } card)
        {
            return;
        }

        if (SyncPlacement(MusicGrowFloat, card, _musicGrowBoard,
                slot => MusicSlideShift(slot, MusicGrowFloat.ActualWidth)) is { } wanted)
        {
            _musicGrowShift = wanted;
        }
    }

    private void SyncFolderGrowPlacement()
    {
        if (!_folderShowing || _folderGrowCard is not { } card)
        {
            return;
        }

        if (SyncPlacement(FolderGrowFloat, card, _folderGrowBoard,
                slot => GrowSlideShift(slot, FolderGrowFloat.ActualWidth, FolderGrowFloat.ActualHeight,
                    FolderGrowFloat.RenderTransformOrigin)) is { } wanted)
        {
            _folderShift = wanted;
        }
    }

    private void RepositionFolderGrowOverlays()
    {
        PlaceGrowOverlay(FolderGrowFloat, _folderGrowCard ?? _folderClosingCard);
        PlaceGrowOverlay(FolderGrowGhost, _folderGhostCard);
        SyncFolderGrowPlacement();
    }

    private void HideFolderGrowCard()
    {
        _folderGrowTimer.Stop();
        _folderGrowHideTimer.Stop();

        FrameworkElement? source = _folderGrowCard;
        if (source is null && !_folderShowing)
        {
            return;
        }

        _folderGrowCard = null;
        _folderGrowRow = null;
        _folderGrowFace = null;
        _folderGrowPointerInside = false;

        // 卡面归还：同一条兜底路径（缓存引用 + 锚卡现找 + 当前树上所有卡面）
        RestoreFolderCardFaces(source);
        _folderShowing = false;
        _folderClosing = true;
        _folderClosingCard = source;
        FolderGrowHost.IsHitTestVisible = false;
        AnimateFolderGrow(show: false);
    }

    /// <summary>FlipView 换页 → 行上的当前标题换字 → 浮层与替身里那行额外内容跟着换。</summary>
    private void OnFolderGrowFlipSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not FlipView flip || flip.DataContext is not UserProfileCollectFolderRow row)
        {
            return;
        }

        // 替身那枚不吃命中，也不该改行上的当前页（它只是旧卡的一张定格）
        for (DependencyObject? node = flip; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, FolderGrowFloat))
            {
                row.SetPreviewIndex(flip.SelectedIndex);
                return;
            }
        }
    }

    private void OnFolderGrowPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _folderGrowPointerInside = true;
        _folderGrowHideTimer.Stop();
    }

    private void OnFolderGrowPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _folderGrowPointerInside = false;
        if (_folderGrowRow is not null)
        {
            _folderGrowHideTimer.Start();
        }
    }

    /// <summary>
    /// 指针停在收藏夹展卡上滚滚轮：**这一发直接吞掉，既不转给外部列表，也不收层**。
    /// FolderGrowHost 与 PageScroll 是兄弟，滚轮本来冒泡不到 ScrollViewer；以前这里手动
    /// PageScroll.ChangeView 转一发、再 ClearHoveredCard()「一滚就收」，表现就是卡片还展开着
    /// 底下列表却跟着滚、展卡当场消失。这枚展卡里压着 FlipView 要翻页，指针在卡上时
    /// 滚轮不该驱动列表；想滚列表把指针移出浮层即可（PointerExited 照常收层，之后落回系统手感）。
    /// e.Handled 同时挡住冒泡，免得页面上别的滚轮链接手。
    /// 与作品卡 / 音乐卡那两套 OnGrowFloatWheel（转发 + 一滚就收）刻意不同，别顺手统一回去。
    /// </summary>
    private void OnFolderGrowFloatWheel(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
    }

    /// <summary>
    /// 点展卡进夹：**封面（FlipView 那一片）与信息区都算"点开这个夹"**，只有左右切换键（Button）算翻页。
    /// 上一版把 FlipView / FlipViewItem 整片排除掉了，结果点封面毫无反应 —— 用户点得最多的正是封面。
    /// FlipView 自己也挂了这一发（防止控件把 Tapped 吃掉），两处靠 e.Handled + _folderGrowRow 判空防重入。
    /// </summary>
    private void OnFolderGrowTapped(object sender, TappedRoutedEventArgs e)
    {
        for (DependencyObject? node = e.OriginalSource as DependencyObject;
             node is not null && !ReferenceEquals(node, FolderGrowFloat);
             node = VisualTreeHelper.GetParent(node))
        {
            if (node is Button)
            {
                // 翻页键：只翻页，不进夹。这里不标 Handled —— 让它照常冒泡到外层 handler
                // 再判一次即可，免得影响 Button 自己的 Click（Click 先于 Tapped，但不必赌时序）。
                return;
            }
        }

        if (_folderGrowRow is not { } row)
        {
            return;   // 同一发点击已经进过夹，或浮层已收
        }

        e.Handled = true;
        // 先当拍收掉浮层，再换列表：这一步不演缩小，底下那张卡马上就没了
        DismissAllGrowCardsImmediately();
        _ = ViewModel.OpenFolderAsync(row);
    }

    /// <summary>
    /// 卡面 Button 每次被 ItemsRepeater 重新挂回树上：把浮卡可能留下的 Opacity=0 钉回 1。
    /// 三套展卡的静态卡面共用这一枚兜底 —— 模板元素被回收复用时，手动设过的本地值不会自动复位。
    /// </summary>
    private void OnCardFaceLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement face)
        {
            face.Opacity = 1;
        }
    }

    /// <summary>
    /// 把整页所有静态卡面钉回不透明。
    /// 三套展卡换卡交班时，唯一那格"当前压住的卡面"引用会被新卡顶掉，旧卡那枚就永久留在 Opacity=0：
    /// 「替身」演的是浮层，静态卡从未被回收过，Loaded 兜底也不会触发 —— 截图里那块空白正是它。
    /// 因此换卡起手、收起、当拍消失三条路都走这里：缓存引用 + 整树兜底，节点数有限且不在每帧跑。
    /// </summary>
    private void RestoreAllCardFaces()
    {
        if (_growFace is { } postFace)
        {
            postFace.Opacity = 1;
        }

        if (_folderFace is { } folderFace)
        {
            folderFace.Opacity = 1;
        }

        if (_musicCardFace is { } musicFace)
        {
            musicFace.Opacity = 1;
        }

        _growFace = null;
        _folderFace = null;
        _musicCardFace = null;

        RestoreCardFacesInTree(this);
    }

    /// <summary>收起时归还卡面：缓存引用 + 锚卡现找 + 整页兜底，三条一起走。</summary>
    private void RestoreFolderCardFaces(FrameworkElement? anchor)
    {
        RestoreAllCardFaces();

        if (anchor is not null && FindByName(anchor, "CardFace") is { } anchorFace)
        {
            anchorFace.Opacity = 1;
        }
    }

    private static void RestoreCardFacesInTree(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement { Name: "CardFace" } face)
            {
                face.Opacity = 1;
            }

            RestoreCardFacesInTree(child);
        }
    }

}
