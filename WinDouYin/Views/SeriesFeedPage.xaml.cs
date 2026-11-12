using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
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
using WinDouYin.Contracts;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>壳页给二级页的分类参数。</summary>
public sealed record SeriesFeedArgs(SeriesCategory Category);

/// <summary>
/// 短剧页的二级内容页（一枚分类一份账）。页面本身不缓存（21 枚分类共用这一个类型，
/// Frame 的缓存按类型复用，Required 就等于所有分类挤同一枚实例、切分类没有转场可演）；
/// 行、翻页指针、状态文案与滚动位置都在 <see cref="SeriesCategoryState"/> 上，换页不丢。
///
/// 悬停详情卡整套照精选页 <see cref="FeaturedFeedPage"/> 的口径（与直播页同一份节奏）：
/// 满 0.5 秒浮起、缩放 1.0↔1.16、原点在封面中心、位置永远取格子；换卡由替身演收缩，
/// 浮层上的滚轮转给列表。「动怎么动」共用 <see cref="HoverGrowKit"/>，不再抄第二本账。
///
/// 浮层里那一枚预览播的是**第一集**，而列表回包只有 aweme_id、没有 video——所以预览地址是
/// 悬停这一发才去 <c>multi/aweme/detail</c> 取的，取过就记在行上（扫过去没停住的卡一分钱不花）。
/// 点卡开播放页不在本页导航：交给壳页在**主** Frame 上开现成的视频标准页（SharedVideoPage），
/// 短剧不另做播放页。
/// </summary>
public sealed partial class SeriesFeedPage : Page, INotifyPropertyChanged
{
    private const double LoadMoreThreshold = 320;

    /// <summary>信息块那一档高度，与 <see cref="SeriesGridLayout.InfoHeight"/> 同值：
    /// 骨架屏与浮层都按这份账排，改一处就要改齐。</summary>
    private const double InfoBlockHeight = 82;

    // ===== 悬停详情卡（与精选页/直播页/音乐页同一套）=====
    // 满 0.5 秒浮详情卡；已经浮着一张时滑到邻卡只等 0.1 秒就换，旧的那一枚搬到 GrowGhost 上继续收缩。
    // 展开/收起只走缩放（原点在封面中心），位置永远取格子：第一帧必须与固态卡逐像素重合。
    // 卡面上没有的那块（简介/收藏/观看提示）包在 GrowExtra 里，第一帧收成 0 再撑到实测高度。
    private const double GrowCardScale = 1.16;
    private const double GrowCardRestScale = 1.0;
    private const int HoverGrowDelayMilliseconds = 500;
    private const int HoverGrowSwitchDelayMilliseconds = 100;
    private const int HoverGrowMilliseconds = 800;
    private const int HoverCollapseMilliseconds = 1000;

    /// <summary>GrowExtra 撑开/收回的时长：盒子涨到哪儿字就露到哪儿，不做淡入。</summary>
    private const int GrowExtraOpenMilliseconds = 420;

    /// <summary>封面上那几枚叠层（渐隐/播放数/集数）打开时淡出的时长，与撑开同一档；
    /// 预览起播后海报面保持干净，信息由下面的 GrowExtra 给整份。</summary>
    private const int GrowCoverFadeMilliseconds = 420;

    /// <summary>打开时淡出的封面叠层。第一帧它们必须与固态卡上那几枚逐像素重合。</summary>
    private static readonly string[] GrowCoverOverlayNames = { "GrowCoverFade", "GrowPlayBadge", "GrowEpisodeBadge" };

    /// <summary>展开时被"撑开"的那一截的名字：交接给替身时要按名字把当下的高度搬过去。</summary>
    private static readonly string[] GrowOpenNames = { "GrowExtra" };

    /// <summary>浮层海报里唯一那一枚预览：全页只此一份，模板里只摆 GrowVideoHost 占位。
    /// 替身用同一张模板，写进来就是换一次卡多起一枚播放器；关闭/换卡收源，替身那一秒演的是封面。
    /// 复用精选页那枚控件（同一条 mp4 装载链 + 时间/进度覆盖层），不再造第二枚。</summary>
    private readonly FeaturedPreviewControl _growVideo = new()
    {
        IsHitTestVisible = false,
    };

    private readonly DispatcherQueueTimer _hoverGrowTimer;
    private FrameworkElement? _hoveredCard;
    private FrameworkElement? _hoverGrowCard;
    private FrameworkElement? _growCard;

    /// <summary>这一发浮层动画（展开/收起共用，换卡时先停掉上一发）。</summary>
    private Storyboard? _growBoard;

    /// <summary>这一发里被撑开的那一截：Closed 是第一帧的高度，Full 是展开到位的高度。</summary>
    private readonly List<(FrameworkElement Element, string Name, double Closed, double Full)> _growOpenParts = new();

    private Storyboard? _ghostBoard;
    private int _ghostVersion;
    private FrameworkElement? _ghostCard;

    /// <summary>浮层现在是展开的（含弹出动画期间）。收起动画期间为 false，但 GrowHost 还亮着。</summary>
    private bool _growShowing;
    private bool _growClosing;
    private FrameworkElement? _growClosingCard;

    /// <summary>动画代次：收起的 Completed 只认自己那一代，别把刚展开的新卡又收掉。</summary>
    private int _growAnimVersion;

    /// <summary>被浮卡压住收透明的那枚卡面（收缩一开始先归位）。</summary>
    private UIElement? _growFace;

    /// <summary>浮层此刻摆的是哪一行：预览地址晚到时只认这一行，别的行的回音一律丢掉。</summary>
    private SeriesRow? _growRow;

    private SeriesCategoryState _state = SeriesViewModel.Shared.Current;
    private Storyboard? _skeletonPulse;
    private bool _skeletonActive;
    private bool _loaded;

    public SeriesFeedPage()
    {
        InitializeComponent();

        _state.PropertyChanged += OnStateChanged;

        _hoverGrowTimer = DispatcherQueue.CreateTimer();
        _hoverGrowTimer.Interval = TimeSpan.FromMilliseconds(HoverGrowDelayMilliseconds);
        _hoverGrowTimer.IsRepeating = false;
        _hoverGrowTimer.Tick += OnHoverGrowTimerTick;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public SeriesCategoryState State
    {
        get => _state;
        private set
        {
            if (ReferenceEquals(_state, value))
            {
                return;
            }

            _state.PropertyChanged -= OnStateChanged;
            _state = value;
            _state.PropertyChanged += OnStateChanged;
            Raise();
            UpdateSkeleton();
        }
    }

    /// <summary>骨架屏的占位格子（模板不读内容，只用来撑出格子）；数量按视口现算。</summary>
    public ObservableCollection<int> SkeletonSlots { get; } = [0, 1, 2, 3, 4, 5, 6, 7];

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not SeriesFeedArgs args)
        {
            return;
        }

        StopPageTransients();
        State = SeriesViewModel.Shared.StateOf(args.Category);
        SeriesViewModel.Shared.Select(args.Category);

        if (!State.LoadedOnce && !State.IsBusy)
        {
            _ = State.LoadAsync(refresh: true);
        }

        UpdateSkeleton();
        RestoreScrollSoon();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        SaveScroll();
        StopPageTransients();
        base.OnNavigatedFrom(e);
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        UpdateSkeleton();
        QueueSkeletonFit();
        RestoreScrollSoon();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        SaveScroll();
        StopPageTransients();
    }

    /// <summary>壳页那颗刷新按钮：重取当前分类第一页并回到顶端。</summary>
    public async Task RefreshAsync()
    {
        await State.LoadAsync(refresh: true);
        FeedScroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    /// <summary>壳页离开/回来时代收的滚动位置（子 Frame 的页面不缓存，位置只能记在账上）。</summary>
    public void SaveScrollNow() => SaveScroll();

    public void RestoreScrollFrom(double offset)
    {
        if (offset <= 0)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() => FeedScroll.ChangeView(null, offset, null, disableAnimation: true));
    }

    private void OnStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SeriesCategoryState.SkeletonVisibility))
        {
            UpdateSkeleton();
        }
    }

    /// <summary>
    /// 骨架屏的开合由代码摆（与精选页同一写法）：等第一页那段空窗摆着，数据一到整层收掉。
    /// 心跳只在页面真挂上视觉树之后起——没挂上时 Begin 的 Storyboard 不会跑，白转一圈。
    /// </summary>
    private void UpdateSkeleton()
    {
        bool show = State.SkeletonVisibility == Visibility.Visible;
        SkeletonRepeater.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        if (show)
        {
            QueueSkeletonFit();
            if (_loaded && !_skeletonActive)
            {
                _skeletonActive = true;
                BeginSkeletonPulse();
            }
        }
        else
        {
            StopSkeletonPulse();
        }
    }

    /// <summary>呼吸节拍与精选/直播/音乐三页同一个数：整层透明度 0.55↔1、单程 800ms、来回不停。</summary>
    private void BeginSkeletonPulse()
    {
        if (_skeletonPulse is null)
        {
            var fade = new DoubleAnimation
            {
                From = 0.55,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(800),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
            };
            Storyboard.SetTarget(fade, SkeletonRepeater);
            Storyboard.SetTargetProperty(fade, "Opacity");
            _skeletonPulse = new Storyboard();
            _skeletonPulse.Children.Add(fade);
        }

        _skeletonPulse.Begin();
    }

    private void StopSkeletonPulse()
    {
        if (!_skeletonActive)
        {
            return;
        }

        _skeletonActive = false;
        _skeletonPulse?.Stop();
        SkeletonRepeater.Opacity = 1;
    }

    /// <summary>
    /// 骨架屏铺满视口：列数与真宫格共用 <see cref="SeriesGridLayout.ColumnsFor"/>，
    /// 行数按 <see cref="SeriesGridLayout.HeightFor"/> 反推（不是整行加），再真量一次 ExtentHeight 补到不再留白。
    /// 视口把 ScrollViewer 的内边距算在哪一侧不对外承诺，所以不靠猜——差多少补一行。
    /// </summary>
    private void QueueSkeletonFit() =>
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, FitSkeletonSlots);

    private void FitSkeletonSlots()
    {
        if (!_loaded || SkeletonRepeater.Visibility != Visibility.Visible)
        {
            return;
        }

        double width = SeriesRepeater.ActualWidth;
        if (width <= 0)
        {
            width = FeedScroll.ViewportWidth > 48 ? FeedScroll.ViewportWidth - 48 : FeedScroll.ActualWidth - 48;
        }

        double viewport = FeedScroll.ViewportHeight > 0 ? FeedScroll.ViewportHeight : FeedScroll.ActualHeight;
        if (width <= 0 || viewport <= 0)
        {
            return;
        }

        const double bottomPadding = 24;
        int columns = SeriesGridLayout.ColumnsFor(width);
        int count = Math.Max(8, columns * 2);
        while (count < 90 && SeriesGridLayout.HeightFor(count, width) + bottomPadding < viewport)
        {
            count += columns;
        }

        SetSkeletonSlotCount(count);
        FeedScroll.UpdateLayout();

        for (int guard = 0; guard < 3 && FeedScroll.ExtentHeight + 1 < FeedScroll.ViewportHeight; guard++)
        {
            SetSkeletonSlotCount(count + columns);
            count += columns;
            FeedScroll.UpdateLayout();
        }
    }

    private void SetSkeletonSlotCount(int count)
    {
        count = Math.Max(1, count);
        while (SkeletonSlots.Count > count)
        {
            SkeletonSlots.RemoveAt(SkeletonSlots.Count - 1);
        }

        while (SkeletonSlots.Count < count)
        {
            SkeletonSlots.Add(SkeletonSlots.Count);
        }
    }

    private void OnFeedSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 窗口一动，浮着的详情卡就找不到北了（它是按被悬停那张卡的格子摆的）
        HideGrowCard();
        if (SkeletonRepeater.Visibility == Visibility.Visible)
        {
            QueueSkeletonFit();
        }
    }

    private void SaveScroll() => State.ScrollOffset = FeedScroll.VerticalOffset;

    private void RestoreScrollSoon()
    {
        double offset = State.ScrollOffset;
        if (offset <= 0)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() => FeedScroll.ChangeView(null, offset, null, disableAnimation: true));
    }

    private void OnFeedScrollChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        // 浮层与替身都不在滚动面里：列表一动就补一次位，收缩那一秒才跟着卡片走，不会收在半空。
        RepositionGrowOverlays();
        ClearHoveredCard();

        if (State.Rows.Count == 0 || !State.HasMore || State.IsBusy)
        {
            return;
        }

        if (FeedScroll.VerticalOffset + FeedScroll.ViewportHeight < FeedScroll.ExtentHeight - LoadMoreThreshold)
        {
            return;
        }

        _ = State.LoadMoreAsync();
    }

    private async void OnRetryClick(object sender, RoutedEventArgs e) => await State.LoadAsync(refresh: true);

    // ===== 打开这部剧 =====

    private void OnCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SeriesRow row })
        {
            SeriesViewModel.Shared.RequestOpen(row);
        }
    }

    private void OnCopySeriesLink(object sender, RoutedEventArgs e)
    {
        if (RowById(sender) is { } row && row.ShareUrl.Length > 0)
        {
            CopyText(row.ShareUrl);
        }
    }

    /// <summary>弹层挂在独立顶层、不跟着主窗根元素的运行期主题翻，开一次补一次（算法在 App.ApplyFlyoutTheme）。</summary>
    private void ThemeRefresh_Opened(object sender, object e) => App.ApplyFlyoutTheme(sender, e);

    private async void OnOpenSeriesInBrowser(object sender, RoutedEventArgs e)
    {
        // 官方没有 /series/<id> 这枚网页路由（实测 404 模板页），能开的就是那条 playlet 分享链
        if (RowById(sender) is { } row && row.ShareUrl.Length > 0
            && Uri.IsWellFormedUriString(row.ShareUrl, UriKind.Absolute))
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri(row.ShareUrl));
        }
    }

    private void OnCopySeriesId(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0)
        {
            CopyText(id);
        }
    }

    /// <summary>Flyout 里的 x:Bind 只挂得出值类型，所以整行要靠 id 回本账找一次。</summary>
    private SeriesRow? RowById(object sender) =>
        sender is FrameworkElement { Tag: string id } && id.Length > 0
            ? State.Rows.FirstOrDefault(r => string.Equals(r.SeriesId, id, StringComparison.Ordinal))
            : null;

    private static void CopyText(string text)
    {
        DataPackage package = new();
        package.SetText(text);
        Clipboard.SetContent(package);
    }

    // ===== 悬停详情卡（照精选页逐项移植）=====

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
    private static SeriesRow? RowOf(FrameworkElement? element)
    {
        for (FrameworkElement? node = element; node is not null; node = VisualTreeHelper.GetParent(node) as FrameworkElement)
        {
            if (node.Tag is SeriesRow row)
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

    /// <summary>
    /// 浮详情卡：框就压在被悬停那枚卡的格子上（等大、同位，第一帧与固态卡逐像素重合），画在 GrowHost 这一层——
    /// 盖得住邻卡，也不会被 ScrollViewer 的视口切掉。缩放原点在封面中心，长出去的是下面与两侧；
    /// 整页塞不下时把原点偏到有空间的那一侧（<see cref="HoverGrowKit.BiasOrigin"/>），位置一动不动。
    /// </summary>
    private void ShowGrowCard(FrameworkElement card, SeriesRow row)
    {
        if (card.ActualWidth <= 0 || card.ActualHeight <= 0)
        {
            MfLog.Write("app: 短剧浮卡早退 · 卡尺寸为 0");
            return;
        }

        MfLog.Write($"app: 短剧浮卡展示 {row.SeriesId} · {card.ActualWidth:F0}x{card.ActualHeight:F0}");

        // 先收掉上一发的预览源：控件搬进新树时会再走一次 Loaded，Loaded 那拍只要源还在就会把
        // 旧片重连一遍；这里先收空，新源在下面注入之后才给。
        _growVideo.Source = string.Empty;

        // 同一张卡已经展开着（浮层本来就该是"封面叠层淡掉"的终态）；其余场合模板树可能是复用的，
        // 那几枚的基准值还停在上一发落点，不先归位，第一帧就与固态卡对不上。
        bool reopening = _growShowing && ReferenceEquals(_growCard, card);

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

        if (!reopening)
        {
            ResetGrowCoverOverlays(GrowFloat);
        }

        // 模板树会被复用：上一张量完之后 GrowExtra 被钉在它当时的高度上。不先撒手，这一张量到的还是那个数。
        if (FindByName(GrowFloat, "GrowExtra") is { } reusedExtra)
        {
            reusedExtra.Height = double.NaN;
        }

        // 先把缩放摆回"还没弹出来"再显示，免得露一帧上一发的终态。
        // 整层的透明度不参与动画（浮层必须是实心的），多出来的那一截只长高度。
        if (GrowFloat.RenderTransform is ScaleTransform rest)
        {
            rest.ScaleX = GrowCardRestScale;
            rest.ScaleY = GrowCardRestScale;
        }

        // 展开那一路不裁（浮层要能盖到列表之外）；上一发收缩留的裁框在这里摘掉
        GrowFloat.Clip = null;

        GrowHost.Visibility = Visibility.Visible;
        GrowFloat.UpdateLayout();

        // 浮层打开的那一眼 = 悬停高亮：常态层收起、高亮层满上。
        var (restFill, highlightFill) = GrowFills(GrowFloat);
        if (restFill is not null)
        {
            restFill.Opacity = 0;
        }

        if (highlightFill is not null)
        {
            highlightFill.Opacity = 1;
        }

        // 浮层封面与固态卡封面等高等宽：第一帧才逐像素重合（量不到实物就按「卡高 - 信息块」垫一份）。
        if (FindByName(GrowFloat, "GrowCover") is FrameworkElement growCover)
        {
            growCover.Height =
                FindByName(card, "CardCover") is FrameworkElement cardCover && cardCover.ActualHeight > 0
                    ? cardCover.ActualHeight
                    : Math.Max(120, card.ActualHeight - InfoBlockHeight - 4);
        }

        GrowFloat.UpdateLayout();

        // 浮层打开即起播：把那一枚预览注进这棵新树的占位。列表回包里没有 video，
        // 首集地址得单条详情换一次——已经取到就直接给，没取到就先空着，到了这一行会喊一声。
        if (FindByName(GrowFloat, "GrowVideoHost") is ContentPresenter videoHost)
        {
            videoHost.Content = _growVideo;
        }
        else
        {
            MfLog.Write("app: 短剧预览占位没找到");
        }

        // 主地址还没到就先只演封面，别停上一张的源；换主人放在这一行之后，
        // 免得迟到的那一发先把源写好、再被这里用空串盖回去。
        _growVideo.Source = row.Preview;
        SetGrowRow(row);

        // 展开到位比卡面多的那一截先量出来：简介/收藏/观看提示（第一帧收成 0）。
        if (FindByName(GrowFloat, "GrowExtra") is { } extraBlock && extraBlock.ActualHeight > 0)
        {
            _growOpenParts.Add((extraBlock, "GrowExtra", 0, extraBlock.ActualHeight));
        }

        GrowFloat.UpdateLayout();   // 钉过封面高再排一次：下面的分账与缩放原点都按展开到位的尺寸算

        double width = GrowFloat.ActualWidth;
        double height = GrowFloat.ActualHeight;   // 撑到位之后的盒子高度

        // 缩放原点：理想值在封面中心（封面钉住、只有下面与两侧长出去）
        Point ideal = CoverCenterOrigin(height);
        Rect slot = card.TransformToVisual(PreviewHost)
            .TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));

        // 位置永远取格子；放大塞不进整页时把原点往有地方的那一侧偏，位置不动
        Rect page = new(0, 0, PreviewHost.ActualWidth, PreviewHost.ActualHeight);
        Point origin = HoverGrowKit.BiasOrigin(ideal, slot, width, height, page, GrowCardScale);
        GrowFloat.RenderTransformOrigin = origin;
        Canvas.SetLeft(GrowFloat, slot.X);
        Canvas.SetTop(GrowFloat, slot.Y);

        // 第一帧：把多出来那一截收回去 —— 盒子正好等于卡面。随后由 AnimateGrowFloat 撑到 Full。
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
    /// 换卡时把当前这一枚浮层原样交接给 <c>GrowGhost</c>，让旧的那张把收缩演完：缩放与撑开的那一截
    /// 都按当下的值接过去。读当下值必须在停动画之前 —— 一停手 HoldEnd 撒手，读到的就只是基准值了。
    /// 只留一枚替身：连换几张时，中间那发的收缩作废，由最新那发接管。
    /// </summary>
    private void RetireIntoGhost()
    {
        if (GrowFloat.RenderTransform is not ScaleTransform live)
        {
            return;
        }

        double currentScale = live.ScaleX;

        var openHandoff = GrowOpenNames
            .Select(name => (Name: name, Element: FindByName(GrowFloat, name)))
            .Select(item => (item.Name, Height: item.Element?.Height ?? double.NaN))
            .ToList();

        var (liveRest, liveHighlight) = GrowFills(GrowFloat);
        double restNow = liveRest?.Opacity ?? 1;
        double highlightNow = liveHighlight?.Opacity ?? 0;

        var overlayHandoff = GrowCoverOverlayNames
            .Select(name => (Name: name, Opacity: FindByName(GrowFloat, name)?.Opacity ?? 1.0))
            .ToList();

        _growBoard?.Stop();
        _growBoard = null;

        // 上一发替身还缩着的话先撒手 —— 它的 HoldEnd 会把下面写进去的基准值全压住
        _ghostBoard?.Stop();
        _ghostBoard = null;

        GrowGhost.Content = GrowFloat.Content;
        GrowGhost.Width = GrowFloat.Width;
        GrowGhost.Clip = null;   // 上一发替身收缩留下的切口先摘掉
        Canvas.SetLeft(GrowGhost, Canvas.GetLeft(GrowFloat));
        Canvas.SetTop(GrowGhost, Canvas.GetTop(GrowFloat));
        GrowGhost.RenderTransformOrigin = GrowFloat.RenderTransformOrigin;
        _ghostCard = _growCard ?? _growClosingCard;   // 替身跟着这张卡走（滚动时补位置用）
        if (GrowGhost.RenderTransform is not ScaleTransform ghost)
        {
            return;
        }

        ghost.ScaleX = currentScale;
        ghost.ScaleY = currentScale;
        GrowGhost.Visibility = Visibility.Visible;
        GrowGhost.UpdateLayout();

        // 替身的封面高按浮层当下那一份抄（模板默认 336 只对标准格宽生效，这里以实物为准）
        if (FindByName(GrowGhost, "GrowCover") is FrameworkElement ghostCover
            && FindByName(GrowFloat, "GrowCover") is FrameworkElement liveCover)
        {
            ghostCover.Height = liveCover.Height;
            GrowGhost.UpdateLayout();
        }

        // 撑到一半就换卡：那一半接着收，别一搬就整块撑满（NaN = 本来就没撑开过，交给自动）
        foreach (var part in openHandoff)
        {
            if (!double.IsNaN(part.Height) && FindByName(GrowGhost, part.Name) is { } openedTarget)
            {
                openedTarget.Height = part.Height;
            }
        }

        var ghostOpenParts = new List<(FrameworkElement Element, double Closed)>();
        foreach (var part in _growOpenParts)
        {
            if (FindByName(GrowGhost, part.Name) is { } target)
            {
                ghostOpenParts.Add((target, part.Closed));
            }
        }

        var (ghostRest, ghostHighlight) = GrowFills(GrowGhost);
        if (ghostRest is not null)
        {
            ghostRest.Opacity = restNow;
        }

        if (ghostHighlight is not null)
        {
            ghostHighlight.Opacity = highlightNow;
        }

        var ghostOverlays = new List<(FrameworkElement Element, double From)>();
        foreach (var overlay in overlayHandoff)
        {
            if (FindByName(GrowGhost, overlay.Name) is { } target)
            {
                target.Opacity = overlay.Opacity;
                ghostOverlays.Add((target, overlay.Opacity));
            }
        }

        // 替身也要渐裁：交接的那些高度都钉完了，先排一次再量当下这一格
        GrowGhost.UpdateLayout();
        TranslateTransform? ghostClip = ArmRetractClip(GrowGhost, _ghostCard);

        int version = ++_ghostVersion;
        var board = new Storyboard();

        foreach (string property in new[] { "ScaleX", "ScaleY" })
        {
            Timeline timeline = GrowTimeline(currentScale, GrowCardRestScale, HoverCollapseMilliseconds, 0, entering: false);
            Storyboard.SetTarget(timeline, ghost);
            Storyboard.SetTargetProperty(timeline, property);
            board.Children.Add(timeline);
        }

        // 替身那一发也带渐裁：与浮层本体同一口径，收缩到位就只剩卡面露得出的那一块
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

        foreach (var overlay in ghostOverlays)
        {
            Timeline fade = new DoubleAnimation
            {
                From = overlay.From,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(GrowCoverFadeMilliseconds),
            };
            Storyboard.SetTarget(fade, overlay.Element);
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

            foreach (var part in ghostOpenParts)
            {
                part.Element.Height = part.Closed;   // 钉在收回后的位置，下次撒手不闪回
            }

            if (ghostRest is not null)
            {
                ghostRest.Opacity = 1;
            }

            if (ghostHighlight is not null)
            {
                ghostHighlight.Opacity = 0;
            }

            foreach (var overlay in ghostOverlays)
            {
                overlay.Element.Opacity = 1;
            }

            GrowGhost.Clip = null;   // 裁框摘掉：下一次交接重用时别把上一张的切口压在下一张上
            GrowGhost.Visibility = Visibility.Collapsed;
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
    /// 把浮层与正在收缩的替身各自按那张卡的当下格子重摆一次。
    /// 这两枚画在列表之外、不参与滚动：列表一动，框还停在旧坐标上，收缩就收成了"飘在半空、落不回卡面"。
    /// </summary>
    private void RepositionGrowOverlays()
    {
        PlaceGrowOverlay(GrowFloat, _growCard ?? _growClosingCard);
        PlaceGrowOverlay(GrowGhost, _ghostCard);
    }

    private void PlaceGrowOverlay(ContentPresenter presenter, FrameworkElement? card)
    {
        // 卡片已经不在树上（换批、换分类把元素收走了）就别再量它：TransformToVisual 会抛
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
    /// 给收回那一路装"渐裁"：卡片被列表视口切掉时，浮层画在列表之外的 Canvas 上不会跟着被裁，
    /// 收缩的最后一帧就会比底下的静态卡多露一块（看着就是没对齐）。把该被切的那条边装成 Clip，
    /// 由动画演回 0，撤层那一帧的可见区正好与卡面逐像素一致（与精选/直播/用户三页同一口径）。
    /// 卡没被切、或同一根轴两头都被切（一枚刚性平移演不出两条边各自的量）就退回不裁。
    /// </summary>
    private TranslateTransform? ArmRetractClip(ContentPresenter presenter, FrameworkElement? card)
    {
        if (card is null || card.ActualWidth <= 0 || card.ActualHeight <= 0)
        {
            presenter.Clip = null;
            return null;
        }

        Rect slot = new(Canvas.GetLeft(presenter), Canvas.GetTop(presenter), card.ActualWidth, card.ActualHeight);
        return HoverGrowKit.RetractClip(
            presenter, slot, HoverGrowKit.ListViewport(card, PreviewHost), presenter.ActualWidth, presenter.ActualHeight);
    }

    /// <summary>换分类这种"整页瞬态作废"的场合：替身直接切掉，不等它演完收缩。</summary>
    private void ResetGrowGhost()
    {
        _ghostVersion++;
        _ghostBoard?.Stop();
        _ghostBoard = null;
        _ghostCard = null;
        GrowGhost.Clip = null;   // 整页瞬态作废：连裁框一起摘，下次交接别接着上一张的切口
        GrowGhost.Visibility = Visibility.Collapsed;
        if (GrowGhost.RenderTransform is ScaleTransform scale)
        {
            scale.ScaleX = GrowCardRestScale;
            scale.ScaleY = GrowCardRestScale;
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

        // 收缩一开始就把预览源收掉：换卡交接那条路控件离树 Unloaded 也停在这一拍，两边同口径 ——
        // 收缩这一秒演的是封面。不停它，收完之后 Content 还留在树里，视频就在看不见的地方接着跑。
        _growVideo.Source = string.Empty;
        SetGrowRow(null);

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
    /// 所以悬停态得在这条路上一起收掉。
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
        if (GrowFloat.Content is not SeriesRow row)
        {
            return;
        }

        HideGrowCard();
        ClearHoveredCard();
        SeriesViewModel.Shared.RequestOpen(row);
    }

    /// <summary>
    /// 浮在卡上滚滚轮：浮层画在列表之外（GrowHost 是 ScrollViewer 的兄弟），滚轮事件冒泡不到 ScrollViewer，
    /// 所以这一发要手动转给列表 —— 一格（标准 delta 120）推 120 像素。
    /// 转完当场把浮层收掉（一滚就收）：收缩动画照跑，而 GrowHost 一关命中测试，
    /// 下一发滚轮就落回底下的列表，走系统自己那套手感。
    /// </summary>
    private void OnGrowFloatWheel(object sender, PointerRoutedEventArgs e)
    {
        double delta = e.GetCurrentPoint(GrowFloat).Properties.MouseWheelDelta
            * HoverGrowKit.WheelPixelsPerNotch / HoverGrowKit.WheelNotch;
        double target = FeedScroll.VerticalOffset - delta;

        FeedScroll.ChangeView(null, Math.Max(0, target), null, true);
        ClearHoveredCard();
        e.Handled = true;
    }

    /// <summary>
    /// 浮层的展开/收缩动画：缩放 1.0↔1.16（曲线见 <see cref="GrowTimeline"/>），展开时把多出来那一截的
    /// 高度（0 ↔ 实测）撑到位——盒子涨到哪儿字就露到哪儿，透明度全程不动。整层也不参与透明度动画：
    /// 浮层是实心卡片，淡入那一段会让底下邻卡透上来。收缩走同一套的反向。
    /// </summary>
    private void AnimateGrowFloat(bool show)
    {
        if (GrowFloat.RenderTransform is not ScaleTransform scale)
        {
            if (!show)
            {
                CollapseGrowHostWhenIdle();
            }

            return;
        }

        // 动画进行中读到的是动画当前值，正好当收缩的起点；读完再停上一发
        double currentScale = scale.ScaleX;
        var currentOpen = _growOpenParts
            .Select(part => (part.Element, Height: part.Element.Height))
            .ToList();

        // 封面叠层（渐隐/播放数/集数）的透明度同理：淡到一半被打断的，接着那半个透明度走
        var currentOverlays = GrowCoverOverlays(GrowFloat);

        // 两层底的当前值：收缩到一半被打断时接着那一半走
        var (restFill, highlightFill) = GrowFills(GrowFloat);
        double restNow = restFill?.Opacity ?? 1;
        double highlightNow = highlightFill?.Opacity ?? 0;

        _growBoard?.Stop();
        _growBoard = null;

        // 上一发的 HoldEnd 一停就撒手，那一截的高度基准值先钉在当前，收缩时才不会整块闪回
        foreach (var part in currentOpen)
        {
            part.Element.Height = part.Height;
        }

        foreach (var overlay in currentOverlays)
        {
            overlay.Element.Opacity = overlay.Opacity;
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

        // 动画把值写在属性之上，基准值先钉在起点，停掉动画时才不会闪回
        scale.ScaleX = fromScale;
        scale.ScaleY = fromScale;

        var board = new Storyboard();

        Timeline scaleX = GrowTimeline(fromScale, toScale, ms, 0, show);
        Storyboard.SetTarget(scaleX, scale);
        Storyboard.SetTargetProperty(scaleX, "ScaleX");
        board.Children.Add(scaleX);

        Timeline scaleY = GrowTimeline(fromScale, toScale, ms, 0, show);
        Storyboard.SetTarget(scaleY, scale);
        Storyboard.SetTargetProperty(scaleY, "ScaleY");
        board.Children.Add(scaleY);

        // 收回那一路把"渐裁"装上并演回 0（与缩放同曲线同 ms）：浮层一路落回卡面的可见区，
        // 撤层那一帧不会被列表边缘切出一块、与底下的静态卡错开。展开那一路不装。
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

        if (show)
        {
            // 展开：高亮满上（浮层打开的那一眼就是悬停档），两层都不做透明度动画
            if (restFill is not null)
            {
                restFill.Opacity = 0;
            }

            if (highlightFill is not null)
            {
                highlightFill.Opacity = 1;
            }

            // 盒子从卡面大小撑到实测高度：涨多少露多少，那一行不做淡入
            foreach (var part in _growOpenParts)
            {
                part.Element.Height = part.Closed;

                Timeline open = DependentTimeline(part.Closed, part.Full, GrowExtraOpenMilliseconds, 0);
                Storyboard.SetTarget(open, part.Element);
                Storyboard.SetTargetProperty(open, "Height");
                board.Children.Add(open);
            }
        }
        else
        {
            // 收缩要把撑开的那块一起收回去（高度落回 Closed，与整层缩小同时跑，透明度一律不动）
            AddGrowRetract(board, _growOpenParts.Select(part => (part.Element, part.Closed)).ToList());

            // 高亮消失也走动画：高亮层淡出、常态层同时淡入，落地正好是底下那张卡的常态
            AddGrowFillFade(board, restFill, highlightFill, restNow, highlightNow);
        }

        // 封面三枚叠层：打开时淡出（海报面让给预览，简介与集数由 GrowExtra 给整份）、收起时淡回。
        foreach (var overlay in currentOverlays)
        {
            Timeline fade = new DoubleAnimation
            {
                From = overlay.Opacity,
                To = show ? 0.0 : 1.0,
                Duration = TimeSpan.FromMilliseconds(GrowCoverFadeMilliseconds),
            };
            Storyboard.SetTarget(fade, overlay.Element);
            Storyboard.SetTargetProperty(fade, "Opacity");
            board.Children.Add(fade);
        }

        board.Completed += (_, _) =>
        {
            if (show)
            {
                if (version == _growAnimVersion)
                {
                    // 撑到位之后把高度钉成展开值（不还 Auto：短内容 Auto 比实测小，一还盒子就往回缩）
                    foreach (var part in _growOpenParts)
                    {
                        part.Element.Height = part.Full;
                    }

                    // 叠层钉在淡完的 0：HoldEnd 早晚要撒手，基准值不钉好就会闪回 1
                    foreach (var overlay in currentOverlays)
                    {
                        overlay.Element.Opacity = 0;
                    }

                    if (restFill is not null)
                    {
                        restFill.Opacity = 0;
                    }

                    if (highlightFill is not null)
                    {
                        highlightFill.Opacity = 1;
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

            // 收回去的那一截钉在 Closed：HoldEnd 早晚要撒手，基准值不钉好就会闪回撑开的位置
            foreach (var part in _growOpenParts)
            {
                part.Element.Height = part.Closed;
            }

            foreach (var overlay in currentOverlays)
            {
                overlay.Element.Opacity = 1;
            }

            if (restFill is not null)
            {
                restFill.Opacity = 1;
            }

            if (highlightFill is not null)
            {
                highlightFill.Opacity = 0;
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

    /// <summary>收缩时的反向那一段：撑开的那一截高度落回 <c>Closed</c>，与整层缩小同时跑；透明度一律不动。
    /// 基准值在调用前已经钉成当前值，所以这里从"当前高度"起收，不是从 Full 起收。</summary>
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

    /// <summary>浮层/替身的两层底：常态层与悬停高亮层。元组元素名别叫 Rest——那是 Roslyn 保留名。</summary>
    private static (FrameworkElement? RestLayer, FrameworkElement? HighlightLayer) GrowFills(DependencyObject host) =>
        (FindByName(host, "GrowRestFill"), FindByName(host, "GrowHighlight"));

    /// <summary>浮层/替身封面上那几枚叠层与它们当下的透明度。</summary>
    private static List<(FrameworkElement Element, double Opacity)> GrowCoverOverlays(DependencyObject host) =>
        GrowCoverOverlayNames
            .Select(name => FindByName(host, name))
            .Where(element => element is not null)
            .Select(element => (Element: element!, Opacity: element!.Opacity))
            .ToList();

    /// <summary>把封面叠层归位到"与固态卡重合"的满透明度：复用的模板树在第一帧之前要先把上一发的终态擦掉。</summary>
    private static void ResetGrowCoverOverlays(DependencyObject host)
    {
        foreach (string name in GrowCoverOverlayNames)
        {
            if (FindByName(host, name) is { } element)
            {
                element.Opacity = 1;
            }
        }
    }

    /// <summary>高亮消失：高亮层淡出、常态层淡入，与整层缩小同一时长、同一条"直接退出"曲线。</summary>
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

    /// <summary>布局属性（Height 这一类）用的补间：必须开 EnableDependentAnimation，否则这一发根本不动。</summary>
    private static Timeline DependentTimeline(double from, double to, int milliseconds, int delayMilliseconds) =>
        HoverGrowKit.Dependent(from, to, milliseconds, delayMilliseconds);

    /// <summary>Fluent motion 那两条三次贝塞尔：展开 = "点到点"，收起 = "直接退出"。</summary>
    private static Timeline GrowTimeline(double from, double to, int milliseconds, int delayMilliseconds, bool entering) =>
        HoverGrowKit.Timeline(from, to, milliseconds, delayMilliseconds, entering);

    /// <summary>缩放原点 = 封面那一格的中心（横向居中、纵向取封面中心）；拿不到封面就退回整张中心。</summary>
    private Point CoverCenterOrigin(double floatHeight) =>
        HoverGrowKit.CoverCenterOrigin(GrowFloat, FindByName(GrowFloat, "GrowCover"), floatHeight);

    /// <summary>
    /// 浮层换了主人：退掉上一行的回音，改听这一行的。预览地址是悬停才取的那一发，
    /// 晚到的时候浮层可能已经换到别的卡上——只认 <see cref="_growRow"/>，别的行不改源。
    /// </summary>
    private void SetGrowRow(SeriesRow? row)
    {
        if (ReferenceEquals(_growRow, row))
        {
            return;
        }

        if (_growRow is not null)
        {
            _growRow.PropertyChanged -= OnGrowRowPropertyChanged;
        }

        _growRow = row;

        if (_growRow is not null)
        {
            _growRow.PropertyChanged += OnGrowRowPropertyChanged;
            _ = _growRow.EnsurePreviewAsync();
        }
    }

    private void OnGrowRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 只认浮层当前这一行：换卡后旧行迟到的回音不许把新卡的封面盖掉
        if (e.PropertyName is not nameof(SeriesRow.Preview)
            || sender is not SeriesRow row
            || !ReferenceEquals(row, _growRow))
        {
            return;
        }

        // 浮层还亮着才换源；已经收掉了就别让一发迟到的预览地址把它重新点亮
        if ((_growShowing || _growClosing) && _growVideo.Source.Length == 0)
        {
            _growVideo.Source = row.Preview;
        }
    }

    /// <summary>停掉会自己跑的那几样：悬停等待、浮层与替身、预览、骨架呼吸。</summary>
    private void StopPageTransients()
    {
        _hoverGrowTimer.Stop();
        _hoverGrowCard = null;
        _hoveredCard = null;

        _growAnimVersion++;
        _growBoard?.Stop();
        _growBoard = null;
        ResetGrowGhost();

        _growVideo.Source = string.Empty;
        SetGrowRow(null);

        if (_growFace is { } face)
        {
            face.Opacity = 1;
        }

        _growFace = null;
        _growCard = null;
        _growShowing = false;
        _growClosing = false;
        _growClosingCard = null;
        GrowHost.IsHitTestVisible = false;
        GrowHost.Visibility = Visibility.Collapsed;

        foreach (var part in _growOpenParts)
        {
            part.Element.Height = part.Closed;
        }

        _growOpenParts.Clear();
        ResetGrowCoverOverlays(GrowFloat);
        StopSkeletonPulse();
    }

    /// <summary>按 x:Name 在子树里找一件浮卡部件——与精选页/AI 页共用 <see cref="HoverGrowKit.FindByName"/>。</summary>
    private static FrameworkElement? FindByName(DependencyObject root, string name) =>
        HoverGrowKit.FindByName(root, name);

    private void Raise([CallerMemberName] string name = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
