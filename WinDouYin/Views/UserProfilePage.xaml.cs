using System.ComponentModel;
using System.Linq;
using System.Collections.ObjectModel;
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
    /// 顶栏搜索框停在本页时只搜「已经加载进来的这些卡」（2026-11-02 拍板 1甲：滤本地，不发服务端那一发；
    /// 官方也只在本人页工具行摆「搜索 Ta 的作品」，他人页根本没有这一枚，那一发的端点我们还没逆向）。
    /// 四本账按当下页签各亮一本：作品 / 喜欢 / 观看历史 / 收藏视频共用 <see cref="UserProfileViewModel.Posts"/>，
    /// 合集与短剧共用 <see cref="UserProfileViewModel.Mixes"/>，收藏音乐一份，收藏夹格一份——
    /// 所以搜得到的范围就是眼下这一档翻到的那些条，没翻到的页不在候选里。
    /// </summary>
    internal List<ScopedSearchHit> SearchLoaded(string query)
    {
        string word = (query ?? string.Empty).Trim();
        var hits = new List<ScopedSearchHit>();
        if (word.Length == 0)
        {
            return hits;
        }

        void Add(string haystack, string title, string subtitle, object row)
        {
            if (hits.Count >= ScopedHitCap)
            {
                return;   // 面板封顶十二行：号上翻了几百条、又搜个「1」这种短词时，弹层不该长成一面墙
            }

            if (title.Length > 0 && haystack.Contains(word, StringComparison.OrdinalIgnoreCase))
            {
                hits.Add(new ScopedSearchHit(title, subtitle, row));
            }
        }

        foreach (UserProfilePostRow row in ViewModel.Posts)
        {
            Add(row.Desc + " " + row.Card.Author, row.Desc, Join(
                row.WatchedAtText.Length > 0 ? row.WatchedAtText : row.PublishedText,
                row.LikeText.Length > 0 ? row.LikeText + "赞" : string.Empty), row);
        }

        foreach (UserProfileMixRow row in ViewModel.Mixes)
        {
            Add(row.Name + " " + row.Desc, row.Name, Join(row.BadgeText, row.EpisodeText), row);
        }

        foreach (UserProfileMusicRow row in ViewModel.Musics)
        {
            Add(row.Title + " " + row.Author, row.Title, row.Author, row);
        }

        foreach (UserProfileCollectFolderRow row in ViewModel.CollectFolders)
        {
            Add(row.Name, row.Name, row.CountText, row);
        }

        return hits;
    }

    /// <summary>眼下能搜的条数（四本账之和）：段标题那句「本页已加载的内容（共 N 条）」用它，让人看得见这一面的边界在哪。</summary>
    internal int LoadedCount => ViewModel.Posts.Count + ViewModel.Mixes.Count + ViewModel.Musics.Count + ViewModel.CollectFolders.Count;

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

    /// <summary>副文案那几段按有没有货拼，空段不留分隔点（否则会看见「 · 」开头的一截）。</summary>
    private static string Join(params string[] parts) => string.Join(" · ", parts.Where(p => p.Length > 0));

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

    /// <summary>顶栏搜索框在本页最多端几条命中（与抖音那一面的十条同量级，本页还要多给两条因为一行只装一条）。</summary>
    private const int ScopedHitCap = 12;

    private Storyboard? _skeletonPulse;
    private bool _skeletonActive;

    /// <summary>本人主页闸门里的「登录」：页面不自己弹面板，交给宿主（主窗口）开统一那张登录框。</summary>
    public event Action? LoginRequested;

    /// <summary>当前页是不是底部「账号」的本人模式——主窗口用它避免重复导航与登录后刷新。</summary>
    public bool IsSelfProfile => ViewModel.IsSelfProfile;

    private string _secUid = string.Empty;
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

    /// <summary>展开时被"撑开"的那两截的名字：交接给替身时要按名字把当下的值搬过去。</summary>
    private static readonly string[] GrowOpenNames = { "GrowTitle", "GrowExtra" };

    /// <summary>浮层上"卡面也有、展开后由 GrowExtra 接手"的那几枚叠层：打开时淡出、收起时淡回，换卡时替身接着淡回。
    /// 三枚封面角标之外还有卡底那半截点赞——计数行里带整份的赞，两处同时亮就是双份。</summary>
    private static readonly string[] GrowBadgeNames = { "GrowPinnedBadge", "GrowImageBadge", "GrowDurationBadge", "GrowLikeBadge" };

    /// <summary>浮层打开即播的那枚视频：全页只一枚（与精选页/音乐页同家的 FeaturedPreviewControl），
    /// 模板里只摆 GrowVideoHost 占位由 ShowGrowCard 注入 —— 替身同一张模板，写进模板就是换一次卡多起一枚播放器。
    /// 图文帖与没有播放地址的行连注都不注。</summary>
    private readonly FeaturedPreviewControl _growVideo = new()
    {
        IsHitTestVisible = false,
        ShowProgress = false,
    };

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

    public UserProfilePage()
    {
        InitializeComponent();

        // 诊断裁剪链（"正文留前几块"与"热力图卡内留前几块"两档）2026-10-21 结案后拆干净了。
        // 那颗点页尾「账号」时的 0xC0000005 定死在"Viewbox 缩放宿主 + 第二台并排 ItemsRepeater"这棵树上：
        // 标签一枚都不喂、集合一次都不改也必崩 ⇒ 与数据与线程无关；摘掉任一样都确定不崩。
        // 现在整张热力图只剩一台 repeater（月份标签并回列里），外层换成定高横向 ScrollView。
        // 结论与那三步确定结果记在 XAML 上那段注释与仓库笔记里。

        // 热力图的底色全走 ThemeResource，换主题由系统自己重取，不必重建那一年几百个格子。

        // 骨架屏的收放走 XAML 绑定，心跳却起停不了（VisualState 那套只吃 Control），
        // 所以听一声 SkeletonVisibility 的通知，在代码里配一对 Begin/Stop。
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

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
            ClearHoveredCard();
            ResetGrowGhost();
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
    /// 热力图那张卡量到宽了：把可用宽交给 <see cref="UsageHeatmapViewModel.SetAvailableWidth"/> 换成"往左画几周"。
    /// 这是"界面尺寸的出处"唯一进热力图 ViewModel 的一道口子——格子固定 16 DIP 不缩放，
    /// 宽度只决定画几天（2026-10-22 口述"左边空缺的继续用过去的事格子填充"），
    /// 纯 XAML 那头表达不了"缺出来的宽度用日子填"，只能报个数进去；列数没变时 VM 那头发空转，
    /// 拖窗沿不会重排格子，也不会顶出横向滚动条。
    /// 事件是老式 <c>SizeChangedEventHandler(object, SizeChangedEventArgs)</c>，sender 只能写 object。
    /// </summary>
    private void OnHeatmapSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ViewModel.Heatmap.SetAvailableWidth(e.NewSize.Width);
    }

    /// <summary>共享设置 VM（统一音量的音乐那路就读它）。</summary>
    private static ViewModels.AppSettingsViewModel AppSettings() =>
        ((App)Application.Current).ViewModel.AppSettingsVM;

    /// <summary>音乐卡展开试听没有音量条：试听播放器直接吃音乐路的生效系数（总闸 × 副开关 × 音乐音量）。</summary>
    private void ApplyMusicGrowVolume() => _musicGrowAudio.Volume = Math.Clamp(AppSettings().MusicFactor, 0.0, 1.0);

    /// <summary>设置页改了总闸/音乐副开关/音乐音量：展开卡正在响的话实时跟上。</summary>
    private void OnSoundSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ViewModels.AppSettingsViewModel.SoundOn)
            or nameof(ViewModels.AppSettingsViewModel.MasterVolume)
            or nameof(ViewModels.AppSettingsViewModel.MusicSoundOn)
            or nameof(ViewModels.AppSettingsViewModel.MusicVolume))
        {
            ApplyMusicGrowVolume();
        }
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        // 统一音量：进页按当前设置定音，页内监听设置页改动；离页成对解挂（页面被 Frame 缓存，别拉常驻）
        ApplyMusicGrowVolume();
        AppSettings().PropertyChanged += OnSoundSettingsChanged;

        if (e.Parameter is UserProfileArgs { Self: true })
        {
            if (_selfLoaded && !_selfStale)
            {
                // 同一趟本人主页重复进来：保住已翻到的页与滚动，只把热力图对一遍最新账本，
                // 再向服务端补一发增量（资料 + 当前档第一页里没见过的条目）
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
            // 同一个人重复进来：已翻到的页与滚动都保住，只做增量（缓存已在内存里，新条目补到最前）
            _ = ViewModel.RefreshAsync();
            return;
        }

        _secUid = secUid;
        _ = ViewModel.LoadAsync(secUid);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        AppSettings().PropertyChanged -= OnSoundSettingsChanged;

        // 浮卡是"会自己跑"的那几样之一：离页时把等待、浮层、替身与预览源一起收干净，
        // 否则缓存页（NavigationCacheMode=Required）回场时屏上还挂着上一趟那张卡。
        _hoverGrowTimer.Stop();
        _hoverGrowCard = null;
        ClearHoveredCard();
        ResetGrowGhost();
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
        UserProfileTab tab = ReferenceEquals(sender.SelectedItem, HistoryTabItem)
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
        UserProfileSection section = ReferenceEquals(sender.SelectedItem, SeriesSectionItem)
            ? UserProfileSection.Series
            : ReferenceEquals(sender.SelectedItem, MixSectionItem)
                ? UserProfileSection.Mix
                : UserProfileSection.Posts;
        _ = ViewModel.SelectSectionAsync(section);
    }

    private void OnFavoriteSectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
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
            _ = ViewModel.OpenFolderAsync(row);
        }
    }

    /// <summary>夹内列表退回收藏夹格子：账面还在，不重取。</summary>
    private void OnFolderBackClick(object sender, RoutedEventArgs e) => ViewModel.CloseFolder();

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

        OpenRow(row);
    }

    /// <summary>把一行交给标准播放页（点卡面与点浮卡共用这一条路，上下文都是本页当前这批）。</summary>
    private void OpenRow(UserProfilePostRow row)
    {
        List<SharedVideoRef> context = ViewModel.Posts
            .Where(r => r.Id.Length > 0)
            .Select(r => new SharedVideoRef(r.Id, null))
            .ToList();

        if (!Frame.Navigate(typeof(SharedVideoPage), new SharedVideoArgs(VideoEntry.From(row.Card), null, context)))
        {
            MfLog.Write("app: 主页点开后导航失败 " + row.Id);
        }
    }

    /// <summary>简介「更多 / 收起」：MaxLines 3 ↔ 不限（0）。</summary>
    private void OnSignatureToggle(object sender, RoutedEventArgs e) => ViewModel.ToggleSignature();

    /// <summary>自己的主页：关注数 → 关注列表。</summary>
    private void OnFollowingListClick(object sender, RoutedEventArgs e) =>
        Frame.Navigate(typeof(UserRelationPage), new UserRelationArgs(Followers: false));

    /// <summary>自己的主页：粉丝数 → 粉丝列表。</summary>
    private void OnFollowersListClick(object sender, RoutedEventArgs e) =>
        Frame.Navigate(typeof(UserRelationPage), new UserRelationArgs(Followers: true));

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
    /// 点合集卡：官方 /collection/{id}/1 实测就是 302 到 /video/{第一集 id}，所以这里先取逐集列表，
    /// 再把第一集交给标准视频页，上下文带本页集数——滚轮/连播能在合集里前后走。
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

            List<SharedVideoRef> context = page.Items
                .Where(static x => x.Card.Id.Length > 0)
                .Select(static x => new SharedVideoRef(x.Card.Id, null))
                .ToList();
            MixEpisode first = page.Items[0];
            if (!Frame.Navigate(typeof(SharedVideoPage), new SharedVideoArgs(VideoEntry.From(first.Card), null, context)))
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

    /// <summary>收掉当前悬停的卡：滚动、换档、导航时 PointerExited 未必来；悬停态与浮卡一起归位。</summary>
    private void ClearHoveredCard()
    {
        CancelPendingGrow();
        HideGrowCard();
        HideMusicGrowCard();
        ResetMusicGrowGhost();

        _hoveredCard = null;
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

    /// <summary>图文帖那串 Play 是 <c>imagepost://</c> 方案（不是空串），喂给播放器只会白装载一次；
    /// 没有播放地址的行同样不注。这两种都让封面照旧摆着。</summary>
    private static bool HasPreview(UserProfilePostRow row) =>
        row.ImageBadgeVisibility != Visibility.Visible && row.Play.Length > 0;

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

        // 先收掉上一发的视频源：控件搬进新树时会再走一次 Loaded，Loaded 那拍只要源还在就会把
        // 旧视频重连一遍；这里先收空，Loaded 落空，新源在下面注入之后才给。
        _growVideo.Source = string.Empty;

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

        // 浮层打开即起播：把那一枚视频注进这棵新树的占位；图文帖与没有播放地址的行连注都不注。
        bool playable = HasPreview(row);
        if (FindByName(GrowFloat, "GrowVideoHost") is ContentPresenter videoHost)
        {
            videoHost.Content = playable ? _growVideo : null;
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

        _growVideo.Source = playable ? row.Play : string.Empty;

        // 展开到位比卡面多的那两截先量出来：标题超出卡面那 45 的部分与 GrowExtra（作者/计数）。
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
        _growShift = HoverGrowKit.SlideShift(slot, width, height, origin, GrowPageBounds(), GrowCardScale, GrowEdgeInset);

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

        // 浮层还停着（没有动画在跑）时，卡片滚进/滚出视口会改变"要不要挪"：
        // 按新格子重算一次平移，别让它停在上一发的偏置上。收缩/展开那一路交给动画，不去抢。
        if (ReferenceEquals(presenter, GrowFloat) && _growBoard is null &&
            GrowFloat.ActualHeight > 0 && HoverGrowKit.ShiftOf(GrowFloat) is { } shift)
        {
            _growShift = HoverGrowKit.SlideShift(
                slot, GrowFloat.ActualWidth, GrowFloat.ActualHeight, GrowFloat.RenderTransformOrigin,
                GrowPageBounds(), GrowCardScale, GrowEdgeInset);
            shift.X = _growShift.X;
            shift.Y = _growShift.Y;
        }
    }

    /// <summary>
    /// 把浮层与正在收缩的替身各自按那张卡的当下格子重摆一次。这两枚画在列表之外、不参与滚动：
    /// 每一发 ViewChanged 都补一次位 —— 收回去的那一秒里它跟着卡片一起走，终点还是那张卡的格子。
    /// </summary>
    private void RepositionGrowOverlays()
    {
        PlaceGrowOverlay(GrowFloat, _growCard ?? _growClosingCard);
        PlaceGrowOverlay(GrowGhost, _ghostCard);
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
        _growVideo.Source = string.Empty;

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

        HideGrowCard();
        ClearHoveredCard();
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

        // 卡面那一层收掉：浮卡压在它上面又比它大，两层一起画就是重影
        if (FindByName(card, "CardFace") is { } face)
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

        if (ReferenceEquals(presenter, MusicGrowFloat) && _musicGrowBoard is null &&
            MusicGrowFloat.ActualWidth > 0 && HoverGrowKit.ShiftOf(MusicGrowFloat) is { } shift)
        {
            _musicGrowShift = MusicSlideShift(slot, MusicGrowFloat.ActualWidth);
            shift.X = _musicGrowShift.X;
        }
    }

    /// <summary>列表一动就补一次位：收回那一秒里浮层跟着卡片走，终点还是那张卡的格子。</summary>
    private void RepositionMusicGrowOverlays()
    {
        PlaceMusicOverlay(MusicGrowFloat, _musicGrowCard ?? _musicClosingCard);
        PlaceMusicOverlay(MusicGrowGhost, _musicGhostCard);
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

        HideMusicGrowCard();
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
}
