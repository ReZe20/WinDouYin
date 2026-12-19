using System.Collections.Specialized;
using Windows.Media.Core;
using Windows.Media.Playback;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using WinDouYin.Controls;
using WinDouYin.Service;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 音乐页入口参数：music_id 必带；封面是入口块顺手垫的那张（详情没回来前先有图）；
/// 音频是入口块自己带的直链（收藏 → 音乐的 <c>mc_list[]</c> 每枚都有 <c>play_url</c>，
/// 「原声」的 <c>music/detail</c> 反而不给地址），详情带了地址就以详情为准。
/// </summary>
public sealed record MusicDetailArgs(string MusicId, string Cover = "", string Audio = "");

/// <summary>
/// 音乐页：封面/曲名/作者 + 播放（裸 MediaPlayer，音频没有画面可挂）+ 复制音频链接。
/// 下半屏是这条音乐下的作品网格：进页三波逐步预载、滚动到离底 600px 就续拉（页面走在用户前面）；
/// 悬停满 0.5 秒浮起的详情卡整套照抄精选页（FeaturedFeedPage），取值逐项对齐。
/// 数据走 <see cref="MusicDetailViewModel"/>（music/detail）；音频地址是静态 CDN，拿来即放。
/// </summary>
public sealed partial class MusicDetailPage : Page
{
    private readonly MediaPlayer _player = new();
    private readonly DispatcherQueueTimer _tick;
    private bool _timerWriting;
    private bool _seeking;
    private bool _starting;

    // ==== 复制音频链接的符号反馈（不写字：状态行只留给"音频打不开""详情没读回来"这类话）====
    // 时间线照 WE Tool/Views/Papers.xaml.cs 的 PlayCopyCheckAnimationAsync 逐段搬过来，连 easing 都是同一条
    // cubic-bezier(0.17, 0.67, 0.83, 0.67)：
    //   复制图标淡出 150 → 换成勾、勾从左往右扫出（InsetClip RightInset 20→0）并淡入 300
    //   → 停留 900 → 勾淡出 150 → 换回复制图标淡入 150。
    // 与 WE Tool 只差两处，都是因为这儿没有可换的 Lottie 图标槽：勾不是换 Icon、而是同一格里两枚 FontIcon
    // 轮着显示；也不用记"按下/松开两段播完"的时刻（这枚按钮没有那两段 Lottie）。
    private const int CopyFadeMilliseconds = 150;
    private const int CopyCheckRevealMilliseconds = 300;
    private const int CopyCheckDwellMilliseconds = 900;

    /// <summary>勾扫出的备用起点（整格宽 20）：字形还没量过实测宽时按它起手；扫到 0 就是"整枚露出来"。</summary>
    private const float CopyCheckSweepInset = 20f;

    /// <summary>
    /// 反馈的代次。连按、离页都 +1：在飞的 await 续体看到代次不符就直接收手，
    /// 不会出现两轮动画叠着演（WE Tool 里同一处也是这么守的）。
    /// </summary>
    private int _copyFeedbackGeneration;

#if !HAS_UNO
    /// <summary>勾扫出时挂在那枚图标上的裁剪；换态与离页都要停掉再摘下来。</summary>
    private Microsoft.UI.Composition.InsetClip? _copyCheckClip;
#else
    /// <summary>Uno 档只有透明度补间（没有 Composition 的裁剪扫出），这条 Storyboard 留着好停。</summary>
    private Storyboard? _copyBoard;
#endif

    public MusicDetailViewModel ViewModel { get; } = new();

    // ===== 悬停展开卡（曲线/平移/渐裁的算法都在 HoverGrowKit，形状照 FeaturedGrowCardTemplate）=====
    // 本页与搜索页同属「ItemsRepeater + 系统 UniformGridLayout + 外层 ScrollViewer」这一族，所以行距尺子、
    // ListViewport 的用法与收层时机都逐项对齐 SearchPage；精选页用的是它自己的 RowPitch，不属这一族。
    // 悬停口径：满 0.5 秒浮详情卡（扫过去的一排不该每张都弹）；已经浮着一张时滑到邻卡只等 0.1 秒就换，
    // 旧的那一枚连同它当下的缩放搬到 GrowGhost 上继续收缩完 —— 浮卡只有 GrowFloat 一枚。
    // 展开/收起只走缩放（1.0↔1.16，原点在封面中心），第一帧仍压在卡面那一格；锚卡被列表任一条边切掉时
    // 沿 X/Y 平移进窗口，收回那一路再装"渐裁"落回卡面。
    // 展开到位比卡面多的那几截（标题超出 45 的部分、卡面上没有的计数行）各自包在 GrowTitle / GrowExtra
    // 里，第一帧按 45 与 0 收着；随后撑到实测高度，透明度全程不动。
    private const double GrowCardScale = 1.16;
    private const double GrowCardRestScale = 1.0;
    private const int HoverGrowDelayMilliseconds = 500;

    /// <summary>已经浮着一张时滑到邻卡：再等这 0.1 秒就换新的那张。要调"连滑换卡"的手感就改这个数。</summary>
    private const int HoverGrowSwitchDelayMilliseconds = 100;

    private const int HoverGrowMilliseconds = 800;
    private const int HoverCollapseMilliseconds = 1000;

    /// <summary>撑开那几截的时长（收缩时同档落回去）。涨出来一行露出一行，不做淡入。</summary>
    private const int GrowExtraOpenMilliseconds = HoverGrowKit.ExtraOpenMilliseconds;

    /// <summary>封面角标淡出与淡回的时长：与撑开同一拍。</summary>
    private const int GrowBadgeFadeMilliseconds = HoverGrowKit.BadgeFadeMilliseconds;

    /// <summary>标准鼠标滚轮一格 = delta 120（与舞台页换台用的同一口径）。</summary>
    private const int WheelNotch = HoverGrowKit.WheelNotch;

    /// <summary>在浮层上滚一格推多少像素。只有浮层亮着这一格走它 —— 收掉之后 GrowHost 关掉命中测试，
    /// 后面的滚轮落回列表自己。</summary>
    private const double GrowWheelPixelsPerNotch = HoverGrowKit.WheelPixelsPerNotch;

    /// <summary>卡面标题那格固定 45 高（信息区 = 12 + 45 + 6 + 20 + 12）。浮层第一帧要压在同一个数上，
    /// 展开时放开到整条标题的实际高度（受下面的限行尺子管，超出的由末尾省略号收）。</summary>
    private const double GrowCardTitleHeight = 45;

    /// <summary>卡面标题那一格钉的是两行：它是浮层限行的下限，再挤也不动第一帧。</summary>
    private const int GrowCardTitleLines = 2;

    /// <summary>标题的行数上限 = 列表视口里能完整看到几行卡 × 这个倍数（与搜索页同一把尺子；要收要放只改这个数）。</summary>
    private const int GrowTitleLinesPerVisibleRow = 2;

    /// <summary>与 XAML 里那枚 UniformGridLayout 的 MinRowSpacing 同值：本页的网格是系统那一枚（没有精选页
    /// 那种格高尺子），算"视口能看到几行卡"的行距按锚卡实测高 + 这一档现算。</summary>
    private const double GrowRowSpacing = 16;

    /// <summary>标题一行的实测高，量一次记账（都同一枚 BodyTextBlockStyle，与卡宽无关）。0 = 还没量。</summary>
    private double _growTitleLine;

    /// <summary>浮层挪进窗口时离页边留多少像素：取 0 = 只在卡片真的被切掉时才动（没被切的卡由原点偏置把放大
    /// 那一圈收在页内，平移正好是 0）。</summary>
    private const double GrowEdgeInset = 0;

    /// <summary>这一发展开到位后，浮层要沿 X/Y 各挪多少才整张进可见区（卡片被列表某条边切掉时非 0）。</summary>
    private Point _growShift;

    // ==== 头部折叠（照媒体播放器专辑页：滚 0 时最大，滚过这一档距离折到最小，中间逐像素跟着走）====
    // 最大档不在这里抄一份：构造期直接取 XAML 那几枚初值（HeaderCover/HeaderTitle/HeaderAuthor），改数只改一处。
    private const double HeaderCollapseDistance = 200;

    /// <summary>封面折到底的边长。封面与右列同一条顶线（两边都 Top 对齐），所以这一枚只要略小于整条高
    /// 就既不往下坠也不顶边：本条折到底约 69 高（曲名一行 27 + 8 + 播放行 34；状态行有字时再 +28）。</summary>
    private const double HeaderCoverMin = 64;
    private const double HeaderTitleMinFont = 20;
    private const double HeaderAuthorMinFont = 13;

    /// <summary>作者行从这一档起淡出，到最小档正好淡干净（封面与标题这中间还在继续缩）。</summary>
    private const double HeaderAuthorFadeFrom = 0.55;

    /// <summary>作者行头上那一档间距（XAML 里逐行记在自己 Margin 上）：折叠时跟着行高一起收掉。</summary>
    private const double HeaderAuthorRowGap = 8;

    private readonly double _coverMax;
    private readonly double _titleMax;
    private readonly double _authorMax;

    // 作者行的自然行高：第一次同步前就地取一发 ActualHeight（那时 Height 还没被代码钉过）。
    // 取不到（还没排版）就先不动它，等下一发 ViewChanged 再取。
    private double _authorRowHeight;

    /// <summary>展开时被"撑开"的那两截的名字：交接给替身时要按名字把当下的值搬过去。</summary>
    private static readonly string[] GrowOpenNames = { "GrowTitle", "GrowExtra" };

    /// <summary>浮层封面上的三枚角标：打开时淡出、收起时淡回，换卡时替身接着淡回。</summary>
    private static readonly string[] GrowBadgeNames = { "GrowLikeBadge", "GrowImageBadge", "GrowDurationBadge" };

    /// <summary>浮层打开即播的那枚视频：全页只一枚（与精选页/用户页/搜索页同家的 FeaturedPreviewControl），
    /// 模板里只摆 GrowVideoHost 占位、由 ShowGrowCard 按名字注进来 —— 替身同一张模板，写进模板就是
    /// 换一次卡多起一枚播放器、多连一路网。图文帖（<c>Play</c> 是 <c>imagepost://</c> 那串）与
    /// 没有播放地址的行连注都不注；<c>GrowGhost</c> 替身从不注入。</summary>
    private readonly FeaturedPreviewControl _growVideo = new()
    {
        IsHitTestVisible = false,
        ShowProgress = false,
    };

    private readonly DispatcherQueueTimer _hoverGrowTimer;
    private FrameworkElement? _hoveredCard;
    private FrameworkElement? _hoverGrowCard;
    private FrameworkElement? _growCard;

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
    private FrameworkElement? _growFace;

    public MusicDetailPage()
    {
        InitializeComponent();

        // 折叠的最大档就地取 XAML 初值（此刻还没被代码改过），最小档与距离是常量
        _coverMax = HeaderCover.Width;
        _titleMax = HeaderTitle.FontSize;
        _authorMax = HeaderAuthor.FontSize;

        _player.MediaFailed += OnMediaFailed;
        _player.PlaybackSession.PlaybackStateChanged += OnPlaybackStateChanged;
        _tick = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _tick.Interval = TimeSpan.FromMilliseconds(500);
        _tick.Tick += OnTick;

        _hoverGrowTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _hoverGrowTimer.IsRepeating = false;   // 一次性等待：到点浮起后不必再自己敲第二下
        _hoverGrowTimer.Tick += OnHoverGrowTimerTick;

        // 复制钮的可用档跟着"有没有音频地址"走（进页时还没有，先按禁用摆着）
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        SyncCopyButtonState();

        _growVideo.ProgressChanged += OnGrowVideoProgressChanged;

        // 换歌是同一实例被派去开另一条音乐：详情里 Works.Clear() 报一次 Reset，
        // 锚在旧那批卡上的浮层与还在缩的替身必须一起收掉（续拉只是往尾部追加，落进 Add 分支什么都不做）。
        ViewModel.Works.CollectionChanged += OnWorksCollectionChanged;

        // 本页 NavigationCacheMode=Required：离页时缓存页整棵树还活着，浮层与预览源不收干净的话，
        // 回场时屏上挂着上一趟那张卡、播放器还在看不见的地方连着网。
        Unloaded += OnPageUnloaded;
        Loaded += OnPageLoaded;
    }

    /// <summary>作品整批换新（换歌走的 Clear）：把锚在旧那批上的浮层与替身收掉。</summary>
    private void OnWorksCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            CollapseGrowOverlays();
        }
    }

    /// <summary>缓存页从树上卸下来（导航离开、主窗口切走这一页）：与 OnNavigatedFrom 同一收尾，
    /// 两条路都留着是因为换 Frame 卸载时未必有导航事件。
    /// 复制反馈这里只把代次推一格 —— 在飞的 await 续体当场作废，不会再往一枚已经离树的图标上写状态；
    /// 半截动画留在图标上的那点透明度，等回场的 <see cref="OnPageLoaded"/> 再收拾（那时才动得到 Composition）。</summary>
    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        CollapseGrowOverlays();
        _copyFeedbackGeneration++;
    }

    /// <summary>回场（首次进场也走这条）：把复制钮摆回"可以复制"的静止态，顺手清掉上一趟可能留下的半截动画。</summary>
    private void OnPageLoaded(object sender, RoutedEventArgs e) => ResetCopyFeedback();

    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            StatusText.Text = "音频打不开：" + args.ErrorMessage;
            SetGlyph(playing: false);
        });
    }

    private void OnPlaybackStateChanged(MediaPlaybackSession session, object sender)
    {
        bool playing = session.PlaybackState == MediaPlaybackState.Playing;
        _ = DispatcherQueue.TryEnqueue(() => SetGlyph(playing));
    }

    /// <summary>宿主导航入口（与其他二级页同款静态 Open）。<paramref name="audio"/> 是入口块自带的直链，没有就留空。</summary>
    public static void Open(Frame frame, string musicId, string cover = "", string audio = "")
    {
        if (!frame.Navigate(typeof(MusicDetailPage), new MusicDetailArgs(musicId, cover, audio)))
        {
            MfLog.Write("app: 音乐页导航失败 " + musicId);
        }
    }

    /// <summary>共享设置 VM（统一音量的音乐那路就读它）。</summary>
    private static ViewModels.AppSettingsViewModel AppSettings() =>
        ((App)Application.Current).ViewModel.AppSettingsVM;

    /// <summary>音乐页没有音量条：播放器音量直接吃音乐路的生效系数（总闸 × 副开关 × 音乐音量）。</summary>
    private void ApplyMusicVolume() => _player.Volume = Math.Clamp(AppSettings().MusicFactor, 0.0, 1.0);

    /// <summary>设置页改了总闸/音乐副开关/音乐音量：实时补给还在响的这一路。</summary>
    private void OnSoundSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ViewModels.AppSettingsViewModel.SoundOn)
            or nameof(ViewModels.AppSettingsViewModel.MasterVolume)
            or nameof(ViewModels.AppSettingsViewModel.MusicSoundOn)
            or nameof(ViewModels.AppSettingsViewModel.MusicVolume))
        {
            ApplyMusicVolume();
        }
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        // 统一音量：进页先按当前设置定音，页内随时监听设置页的改动；离页成对解挂（页面被 Frame 缓存，别拉常驻）
        ApplyMusicVolume();
        AppSettings().PropertyChanged += OnSoundSettingsChanged;

        if (e.Parameter is not MusicDetailArgs args || args.MusicId.Length == 0)
        {
            StatusText.Text = "没有带上音乐 id，开不了";
            return;
        }

        ViewModel.SetPreviewCover(args.Cover);
        ViewModel.SetPreviewAudio(args.Audio);

        // 旁路状态：页面实例被页面池淘汰过、这一趟是重建时，先照快照把作品列表铺上；详情仍会重取一发
        // （RestoreState 不接音频直链，它会过期）。实例还在缓存里时数据是活的，命中只为把那份快照丢掉，别双份。
        string stateKey = "music|" + args.MusicId;
        if (PageStateStore.TryTake(stateKey, out MusicDetailState saved))
        {
            bool live = string.Equals(ViewModel.Track.Id, args.MusicId, StringComparison.Ordinal)
                && ViewModel.Works.Count > 0;
            if (!live && ViewModel.RestoreState(saved))
            {
                MfLog.Write($"mem: 页状态接上 {stateKey} · 作品 {saved.Cards.Count} 条");
            }
        }

        _ = StartAsync(args.MusicId);

        // 二次进页是同一个实例：列表还停在走开时的那个偏移上，ViewChanged 不会自己补一发，
        // 等这一拍布局落定再按偏移给头部归位（不然滚过的回来还是最大档）
        DispatcherQueue.TryEnqueue(() => SyncHeaderWithScroll(WorksScroll));
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        AppSettings().PropertyChanged -= OnSoundSettingsChanged;
        _tick.Stop();
        _player.Pause();
        _hoverGrowTimer.Stop();

        // 旁路状态：把这一趟的作品列表/游标收起来。页面若只是进缓存，回来时会把它丢掉（不双份）；
        // 真被页面池淘汰了，重建那一趟才用得上。
        if (ViewModel.ExportState() is { } state)
        {
            PageStateStore.Put("music|" + state.MusicId, state, state.ApproxBytes);
        }

        // 缓存页离开时页面树还在内存里：浮卡是"会自己跑"的那几样之一，等待、浮层、替身与预览源一起收干净。
        CollapseGrowOverlays();
    }

    /// <summary>整页瞬态作废（换歌、离页、页从树上卸下来）：悬停等待、浮层与替身都收掉。
    /// ClearHoveredCard 一路会停掉计时器、撤掉还没到点的等待并把浮层送去收缩；替身那发不等它演完，直接切。</summary>
    private void CollapseGrowOverlays()
    {
        ClearHoveredCard();
        ResetGrowGhost();
    }

    /// <summary>
    /// 详情就绪就把音频架上开播；二次进页（返回栈回来）详情已在，直接续播。
    /// 作品列表不在这条路上等：详情一到就按三波起步预载（见 <see cref="WarmupWorksAsync"/>），
    /// 之后由 ViewChanged 续拉，走在用户前面。
    /// </summary>
    private async Task StartAsync(string musicId)
    {
        if (_starting)
        {
            return;
        }

        _starting = true;
        try
        {
            // 页面是 Required 缓存（返回栈回来不重建、详情与列表都在），同一实例也可能被派去开另一首歌：
            // 先把上一首的音频摘下来，别让旧曲在详情回来前接着放。
            if (ViewModel.Track.Id.Length > 0 && !string.Equals(ViewModel.Track.Id, musicId, StringComparison.Ordinal))
            {
                _tick.Stop();
                _player.Pause();
                _player.Source = null;
            }

            await ViewModel.LoadAsync(musicId);
            if (ViewModel.Works.Count == 0)
            {
                _ = WarmupWorksAsync();
            }

            if (!ViewModel.HasAudio)
            {
                return;
            }

            if (_player.Source is null)
            {
                string audio = ViewModel.Track.Audio;
                _player.Source = MediaSource.CreateFromUri(new Uri(audio));
                _player.Play();
                MfLog.Write("app: 音乐起播 " + (audio.Length > 90 ? audio[..90] + "…" : audio));
            }
            else
            {
                _player.Play();
            }

            _tick.Start();
        }
        finally
        {
            _starting = false;
        }
    }

    /// <summary>一进入先逐步加载三波：一波到货再叫下一波（ViewModel 内部有重入闸）。</summary>
    private async Task WarmupWorksAsync()
    {
        for (int wave = 0; wave < 3 && ViewModel.WorksHasMore; wave++)
        {
            await ViewModel.LoadWorksAsync();
        }

        await FillViewportAsync();
    }

    /// <summary>窗口太高、已载内容没填满一屏就接着拉（最多 3 次，防空转）：这种"没得滚"的场合 ViewChanged 请不动。</summary>
    private async Task FillViewportAsync()
    {
        for (int i = 0; i < 3 && ViewModel.WorksHasMore
            && WorksScroll.ExtentHeight <= WorksScroll.ViewportHeight + 240; i++)
        {
            await ViewModel.LoadWorksAsync();
        }
    }

    private void OnWorksScrollChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        // 浮层与替身都不在滚动面里：列表一动就补一次位，收缩的那一秒才跟着卡片走，不会收在半空
        RepositionGrowOverlays();

        // 滚动即收：指针未必还压在哪张卡上，悬停态与浮卡一起归位
        ClearHoveredCard();

        if (sender is not ScrollViewer viewer)
        {
            return;
        }

        // 头部跟着折叠：偏移就是它的进度尺
        SyncHeaderWithScroll(viewer);

        // 离底 600px 就续拉，让下一波永远在用户够到之前就位
        if (viewer.VerticalOffset + viewer.ViewportHeight >= viewer.ExtentHeight - 600)
        {
            _ = ViewModel.LoadWorksAsync();
        }
    }

    /// <summary>
    /// 头部按列表的纵向偏移逐像素折叠：进度 = 偏移 / <see cref="HeaderCollapseDistance"/>（夹 0..1），
    /// 封面边长与两行字号按这个进度线性插值，作者行过 <see cref="HeaderAuthorFadeFrom"/> 淡到 0 并把行高收干净。
    /// 这里不走 Storyboard：这一路要跟着手指/滚轮逐格到位，动画只会慢半拍；代价是每一发 ViewChanged
    /// 排一次小范围布局（动的就头部这几枚元素）。
    /// </summary>
    private void SyncHeaderWithScroll(ScrollViewer viewer)
    {
        // 自然行高要在动任何一笔之前取：FontSize 一改，量到的就是缩过之后的那一行了
        if (_authorRowHeight <= 0 && HeaderAuthor.ActualHeight > 0)
        {
            _authorRowHeight = HeaderAuthor.ActualHeight;
        }

        double t = Math.Clamp(viewer.VerticalOffset / HeaderCollapseDistance, 0, 1);

        // 封面折到底就是 HeaderCoverMin 这一枚常量，不去量右列：右列的宽是被封面的宽挤着的，一量就成回路
        // （封面宽 → 右列窄 → 标题/状态多折一行 → 右列更高 → 封面更高……实测折到底时封面顶到上下两条边）。
        double cover = Lerp(_coverMax, HeaderCoverMin, t);
        HeaderCover.Width = cover;
        HeaderCover.Height = cover;
        HeaderTitle.FontSize = Lerp(_titleMax, HeaderTitleMinFont, t);
        HeaderAuthor.FontSize = Lerp(_authorMax, HeaderAuthorMinFont, t);

        // 作者行淡出那一段，行高与头上那档间距一起收掉：只淡不收，折到底会留着一条空档，看着像没折干净
        // （WinUI 的 Visibility 没有 Hidden 那一档，直接 Collapsed 又会当场跳一格）。
        double fade = t <= HeaderAuthorFadeFrom
            ? 0
            : (t - HeaderAuthorFadeFrom) / (1 - HeaderAuthorFadeFrom);
        HeaderAuthor.Opacity = 1 - fade;
        if (_authorRowHeight > 0)
        {
            HeaderAuthor.Height = _authorRowHeight * (1 - fade);
            HeaderAuthor.Margin = new Thickness(0, HeaderAuthorRowGap * (1 - fade), 0, 0);
        }
    }

    private static double Lerp(double from, double to, double progress) => from + (to - from) * progress;

    private void OnPlayClick(object sender, RoutedEventArgs e)
    {
        if (_player.Source is null)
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
    }

    private void SetGlyph(bool playing) => PlayGlyph.Glyph = playing ? "\uE769" : "\uE768";

    private void OnTick(DispatcherQueueTimer sender, object args)
    {
        var session = _player.PlaybackSession;
        double total = session.NaturalDuration.TotalSeconds;
        if (total > 0)
        {
            ProgressSlider.Maximum = total;
        }

        _timerWriting = true;
        ProgressSlider.Value = session.Position.TotalSeconds;
        _timerWriting = false;
        TimeText.Text = Format(session.Position) + " / " + Format(session.NaturalDuration);
    }

    private static string Format(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}" : $"{t.Minutes}:{t.Seconds:D2}";

    private void OnProgressPointerPressed(object sender, PointerRoutedEventArgs e) => _seeking = true;

    private void OnProgressPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_seeking)
        {
            return;
        }

        _seeking = false;
        SeekHere();
    }

    /// <summary>没进拖拽态的 ValueChanged = 直接点在轨道上：也 seek。</summary>
    private void OnProgressValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_timerWriting && !_seeking)
        {
            SeekHere();
        }
    }

    private void SeekHere()
    {
        if (_player.Source is null)
        {
            return;
        }

        _player.Position = TimeSpan.FromSeconds(ProgressSlider.Value);
    }

    /// <summary>
    /// 复制音频直链。反馈只走符号、不往下面那行状态写字：按钮里那枚勾动画
    /// （<see cref="PlayCopyCheckFeedbackAsync"/>）演完自己落回复制图标 —— 播放行那一横条的高度全程不动，
    /// 状态行只留给"音频打不开""详情没读回来"这类真需要读一句话的场合。
    /// 没地址时按钮本身就是禁用的（<see cref="SyncCopyButtonState"/> 跟着 <see cref="MusicDetailViewModel.HasAudio"/> 拨），
    /// 这里再挡一道只为兜住"详情回来了但地址被抽走"的极端时序。
    /// 与 WE Tool 有一处不同：那边动画不看复制结果（菜单/快捷键没有按钮可演，只能挂在图标上），
    /// 这里挂在按钮自己身上，复制没成就不演勾 —— 演了才是骗人。
    /// </summary>
    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        string audio = ViewModel.Track.Audio;
        if (audio.Length == 0)
        {
            return;
        }

        try
        {
            var package = new DataPackage();
            package.SetText(audio);
            Clipboard.SetContent(package);
        }
        catch (Exception ex)
        {
            // 剪贴板被别的进程占着（某些剪贴板管理器、远程会话）会抛：这时候不能演"已复制"，那是骗人。
            MfLog.Write("app: 复制音频链接失败 " + ex.Message);
            return;
        }

        _ = PlayCopyCheckFeedbackAsync();
    }

    /// <summary>
    /// 复制成功后的整条勾动画，时间线照 WE Tool 的 <c>PlayCopyCheckAnimationAsync</c>：
    /// 复制图标淡出 150 → 换成勾、勾从左往右扫出并淡入 300 → 停 900 → 勾淡出 150 → 换回复制图标淡入 150。
    /// 全程只动透明度与裁剪，按钮宽高与播放行高度一动不动。
    /// 连按或离页时，旧的一轮由代次守卫当场作废，不会两轮叠着演。
    /// </summary>
    private async Task PlayCopyCheckFeedbackAsync()
    {
        int generation = ++_copyFeedbackGeneration;

        // 点击这一帧里有剪贴板这类同步变更，Composition 在这一帧起的动画会被丢掉或推迟
        // （WE Tool 那边踩过并定位过根因），所以整条动画排到下一拍再起跑。
        await NextTickAsync();
        if (generation != _copyFeedbackGeneration)
        {
            return;
        }

        StartCopyFade(CopyGlyphIcon, from: 1f, to: 0f, CopyFadeMilliseconds);
        await Task.Delay(CopyFadeMilliseconds);
        if (generation != _copyFeedbackGeneration)
        {
            return;
        }

        // 画面交给勾：先从"整枚被裁掉"起手，边扫出边淡入
        CopyGlyphIcon.Visibility = Visibility.Collapsed;
        CopyDoneIcon.Visibility = Visibility.Visible;
        StartCopyCheckReveal();

        await Task.Delay(CopyCheckRevealMilliseconds + CopyCheckDwellMilliseconds);
        if (generation != _copyFeedbackGeneration)
        {
            return;
        }

        StartCopyFade(CopyDoneIcon, from: 1f, to: 0f, CopyFadeMilliseconds);
        await Task.Delay(CopyFadeMilliseconds);
        if (generation != _copyFeedbackGeneration)
        {
            return;
        }

        CopyDoneIcon.Visibility = Visibility.Collapsed;
        CopyGlyphIcon.Visibility = Visibility.Visible;
        StartCopyFade(CopyGlyphIcon, from: 0f, to: 1f, CopyFadeMilliseconds);
    }

    /// <summary>把一段 UI 工作排到下一拍（Composition 动画在点击那一帧起跑会被丢或推迟）。</summary>
    private Task NextTickAsync()
    {
        var completion = new TaskCompletionSource();
        if (!DispatcherQueue.TryEnqueue(() => completion.TrySetResult()))
        {
            completion.TrySetResult();
        }

        return completion.Task;
    }

#if HAS_UNO
    // Uno 的 Skia 档没有 Composition 那套裁剪扫出（InsetClip 不参与画面），这一档退化成纯透明度：
    // 段长与停留仍照 WE Tool 那套，只是少了"从左往右扫出"那一截。
    private void StartCopyFade(UIElement element, float from, float to, int milliseconds)
    {
        _copyBoard?.Stop();
        element.Opacity = from;

        var fade = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(milliseconds)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, element);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var board = new Storyboard();
        board.Children.Add(fade);
        _copyBoard = board;
        board.Begin();
    }

    private void StartCopyCheckReveal() => StartCopyFade(CopyDoneIcon, from: 0f, to: 1f, CopyCheckRevealMilliseconds);
#else
    /// <summary>cubic-bezier(0.17, 0.67, 0.83, 0.67)：与 WE Tool 那条逐字同值，勾与淡出淡入共用一条曲线。</summary>
    private static readonly System.Numerics.Vector2 CopyEasePoint1 = new(0.17f, 0.67f);
    private static readonly System.Numerics.Vector2 CopyEasePoint2 = new(0.83f, 0.67f);

    /// <summary>透明度补间：写在这枚元素的 Composition visual 上（XAML 的 Opacity 就是它，两者同一份值）。</summary>
    private static void StartCopyFade(UIElement element, float from, float to, int milliseconds)
    {
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity");
        visual.Opacity = from;

        var compositor = visual.Compositor;
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, from);
        fade.InsertKeyFrame(1f, to, compositor.CreateCubicBezierEasingFunction(CopyEasePoint1, CopyEasePoint2));
        fade.Duration = TimeSpan.FromMilliseconds(milliseconds);
        visual.StartAnimation("Opacity", fade);
    }

    /// <summary>
    /// 勾从左往右扫出：裁剪装在勾自己的 visual 上，右内缩从整枚图标宽收到 0 —— 露出来的那一截宽度跟着
    /// 曲线走，就是"扫"。同时把这枚勾从透明淡到全可见，两条并行（与 WE Tool 完全一致）。
    /// </summary>
    private void StartCopyCheckReveal()
    {
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(CopyDoneIcon);
        var compositor = visual.Compositor;

        _copyCheckClip?.StopAnimation("RightInset");
        var clip = compositor.CreateInsetClip();

        // 起手那一档要盖住整枚图标：字形没占满格子时按实测宽收，拿不到实测才退回格子宽 20
        float sweep = CopyDoneIcon.ActualWidth > 0 ? (float)CopyDoneIcon.ActualWidth : CopyCheckSweepInset;
        clip.RightInset = sweep;
        visual.Clip = clip;
        _copyCheckClip = clip;

        var reveal = compositor.CreateScalarKeyFrameAnimation();
        reveal.InsertKeyFrame(0f, sweep);
        reveal.InsertKeyFrame(1f, 0f, compositor.CreateCubicBezierEasingFunction(CopyEasePoint1, CopyEasePoint2));
        reveal.Duration = TimeSpan.FromMilliseconds(CopyCheckRevealMilliseconds);
        clip.StartAnimation("RightInset", reveal);

        StartCopyFade(CopyDoneIcon, from: 0f, to: 1f, CopyCheckRevealMilliseconds);
    }
#endif

    /// <summary>把反馈收干净（回场时）：代次 +1 让在飞的续体作废，停动画、摘裁剪、摆回复制图标。</summary>
    private void ResetCopyFeedback()
    {
        _copyFeedbackGeneration++;

#if HAS_UNO
        _copyBoard?.Stop();
        _copyBoard = null;
        CopyDoneIcon.Opacity = 1;
        CopyGlyphIcon.Opacity = 1;
#else
        _copyCheckClip?.StopAnimation("RightInset");
        _copyCheckClip = null;

        var done = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(CopyDoneIcon);
        done.StopAnimation("Opacity");
        done.Clip = null;
        done.Opacity = 1f;

        var copy = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(CopyGlyphIcon);
        copy.StopAnimation("Opacity");
        copy.Clip = null;
        copy.Opacity = 1f;
#endif

        CopyDoneIcon.Visibility = Visibility.Collapsed;
        CopyGlyphIcon.Visibility = Visibility.Visible;
    }

    /// <summary>详情到货（HasAudio 会跟着报一次）：顺手把复制钮的可用档拨过去。</summary>
    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MusicDetailViewModel.HasAudio) or null)
        {
            SyncCopyButtonState();
        }
    }

    /// <summary>
    /// 复制钮的可用档：没音频地址时禁用，并整枚按 0.4 淡化（Fluent 禁用那一档的观感）。
    /// 淡化写在按钮自己身上、而不是指望模板的禁用态 —— 里面两枚字形图标自带前景色，
    /// 模板改的是 ContentPresenter.Foreground，改不到它们；整枚 Opacity 才盖得住。
    /// </summary>
    private void SyncCopyButtonState()
    {
        CopyButton.IsEnabled = ViewModel.HasAudio;
        CopyButton.Opacity = ViewModel.HasAudio ? 1 : 0.4;
    }

    /// <summary>作品行点开：进播放页（SharedVideoPage），整份已取到的列表当上下文，能左右翻。</summary>
    private void OnWorkClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: MusicWorkRow row } || row.Card.Id.Length == 0)
        {
            return;
        }

        OpenRow(row);
    }

    private void OpenRow(MusicWorkRow row)
    {
        List<SharedVideoRef> context = ViewModel.Works
            .Where(static r => r.Card.Id.Length > 0)
            .Select(static r => new SharedVideoRef(r.Card.Id, null))
            .ToList();

        if (!Frame.Navigate(typeof(SharedVideoPage), new SharedVideoArgs(VideoEntry.From(row.Card), null, context)))
        {
            MfLog.Write("app: 音乐作品点开导航失败 " + row.Card.Id);
        }
    }

    // ===== 悬停展开卡（照精选页 FeaturedFeedPage 逐项移植）=====

    private void OnCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement root)
        {
            return;
        }

        // 进来时浮层是不是已经展开着（或正在收起）—— 决定这次等待是 0.1 秒还是满 0.5 秒
        FrameworkElement? lastGrowCard = _growCard ?? _growClosingCard;
        bool wasGrown = (_growShowing || _growClosing) && !ReferenceEquals(lastGrowCard, root);

        // 同时只留一张悬停卡；上一张的 PointerExited 万一没来，这里兜掉
        if (!ReferenceEquals(_hoveredCard, root))
        {
            ClearHoveredCard();
        }

        _hoveredCard = root;

        if (RowOf(root) is not { } row)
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

    /// <summary>收掉当前悬停的卡：滚动、导航时 PointerExited 未必来；悬停态与浮卡一起归位。</summary>
    private void ClearHoveredCard()
    {
        CancelPendingGrow();
        HideGrowCard();

        _hoveredCard = null;
    }

    /// <summary>
    /// 元素 → 行。模板根把这一行的数据对象挂在 <c>Tag</c> 上（<c>Tag="{x:Bind}"</c>），
    /// 从任意后代往上找第一枚挂着的就行。
    /// </summary>
    private static MusicWorkRow? RowOf(FrameworkElement? element)
    {
        for (FrameworkElement? node = element; node is not null; node = VisualTreeHelper.GetParent(node) as FrameworkElement)
        {
            if (node.Tag is MusicWorkRow row)
            {
                return row;
            }
        }

        return null;
    }

    /// <summary>撤掉还没到点的浮起等待：等待期内离开、滚动、导航都走到这里。</summary>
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
    private static bool HasPreview(MusicWorkRow row) =>
        row.ImageBadgeVisibility != Visibility.Visible
        && row.Play.Length > 0
        // 图文/文章的伪协议没有可播地址：浮卡只出封面（预览核也会拒绝，这里是第二道）
        && !row.Play.StartsWith(MfStageControl.ImageScheme, StringComparison.Ordinal)
        && !row.Play.StartsWith(MfStageControl.ArticleScheme, StringComparison.Ordinal);

    /// <summary>
    /// 浮详情卡：框就压在被悬停那枚卡的格子上（等大、同位，第一帧与固态卡逐像素重合），画在 GrowHost 这一层——
    /// 盖得住邻卡，也不会被 ScrollViewer 的视口切掉。缩放原点默认在封面中心，长出去的是下面与两侧；
    /// 整页塞不下时把原点偏到有空间的那一侧（<see cref="BiasOrigin"/>），位置一动不动；
    /// 卡片被列表某条边切掉时另记一笔平移量（<see cref="_growShift"/>），由展开动画把整张挪进可见区。
    /// </summary>
    private void ShowGrowCard(FrameworkElement card, MusicWorkRow row)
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

        // 展开到位比卡面多的那两截先量出来：标题超出卡面那 45 的部分与计数行（GrowExtra）。
        // 整条标题超过"视口可见行数 × 2"时限行（长标题会把整张浮卡拉到窗口外面），末尾由模板那句
        // CharacterEllipsis 收；下限是卡面那两行 —— 再挤也不动第一帧。
        // 量完就把标题钉到 full —— 短标题也占满 45，第一帧才和卡面那 45 严丝合缝（顶对齐，字在上半）。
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
    /// 换卡时把当前这一枚浮层原样交接给 <c>GrowGhost</c>，让旧的那张把收缩演完：缩放、平移与撑开的那几截
    /// 都按当下的值接过去。读当下值必须在停动画之前 —— 一停手 HoldEnd 撒手，读到的就只是基准值了。
    /// 只留一枚替身：连换几张时，中间那发的收缩作废，由最新那发接管。替身从不注入预览控件（它只演收缩）。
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
        // 卡片已经不在树上（换歌把元素收走了）就别再量它：TransformToVisual 会抛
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

    /// <summary>换歌、离页这种"整页瞬态作废"的场合：替身直接切掉，不等它演完收缩（屏上不许留旧的那张卡）。</summary>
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

        // 收缩一开始就把视频的源收掉：收缩这一秒演的是封面。不停它，收完之后 Content 还留在树里，
        // 视频就在看不见的地方接着播。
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
        if (GrowFloat.Content is not MusicWorkRow row || row.Card.Id.Length == 0)
        {
            return;
        }

        HideGrowCard();
        ClearHoveredCard();
        OpenRow(row);
    }

    /// <summary>
    /// 浮在卡上滚滚轮：浮层画在列表之外（GrowHost 是 ScrollViewer 的兄弟），滚轮事件冒泡不到 ScrollViewer，
    /// 所以这一发要手动转给列表。转完当场把浮层收掉（一滚就收）：GrowHost 一关命中测试，
    /// 下一发滚轮就落回底下的列表，走系统自己那套手感。
    /// </summary>
    private void OnGrowFloatWheel(object sender, PointerRoutedEventArgs e)
    {
        double delta = e.GetCurrentPoint(GrowFloat).Properties.MouseWheelDelta * GrowWheelPixelsPerNotch / WheelNotch;
        double target = WorksScroll.VerticalOffset - delta;

        // ChangeView 自己会按 ExtentHeight 夹，这里只兜住负数（往上滚到头）
        WorksScroll.ChangeView(null, Math.Max(0, target), null, true);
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
        if (!(total > 0) && GrowFloat.Content is MusicWorkRow row)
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

        // 封面两枚角标：打开时淡出（视频起播后卡面干净）、收起时淡回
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

    /// <summary>浮层/替身的两层底：常态层与悬停高亮层（模板里的 GrowRestFill / GrowHighlight）。</summary>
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
    /// 本页只留名字，几页不许把曲线抄成两本账。</summary>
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

    /// <summary>
    /// 浮层的参照边界 = 整页，换算到浮层所在的那一格坐标系：本页的 GrowHost 排成 RowSpan 2、与 PreviewHost
    /// 重合，格子、平移与渐裁都按这一层记，参照边界必须先换算过来 —— 直接用页面那一条矩形就会往右下错开
    /// 一截，边缘那几张卡该挪的时候不挪。
    /// </summary>
    private Rect GrowPageBounds() =>
        this.TransformToVisual(PreviewHost).TransformBounds(new Rect(0, 0, ActualWidth, ActualHeight));

    /// <summary>
    /// 标题最多给几行：列表视口里能完整看到几行卡，就给它这么多行 × <see cref="GrowTitleLinesPerVisibleRow"/>，
    /// 下限是卡面那两行（第一帧要与卡面逐像素重合，再挤也不动它）。
    /// 本页的网格是系统那枚 UniformGridLayout（没有精选页那种格高尺子），行距按被悬停这张卡的实测高 +
    /// MinRowSpacing 那一档算。量不到视口或行距（还没布局）就回 0 —— 这一发不限行，照旧整条露出。
    /// </summary>
    private int GrowTitleLinesAllowed(FrameworkElement card)
    {
        double viewport = WorksScroll.ViewportHeight > 0 ? WorksScroll.ViewportHeight : WorksScroll.ActualHeight;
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

    /// <summary>按 x:Name 在子树里找一件浮卡部件（两层底、撑开那几截、视频占位都靠名字拿）。
    /// 浮层与替身共用同一张模板，所以每次都得从各自那棵子树里现找，不能记账——实现共用 <see cref="HoverGrowKit"/>。</summary>
    private static FrameworkElement? FindByName(DependencyObject root, string name) =>
        HoverGrowKit.FindByName(root, name);
}
