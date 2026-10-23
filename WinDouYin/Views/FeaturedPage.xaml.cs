
using WinDouYin.Contracts;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using WinDouYin.Controls;
using WinDouYin.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace WinDouYin.Views;

/// <summary>
/// 精选页（官方 <c>/jingxuan</c> 的形态，见 FeaturedPage.xaml 顶部注释）。
/// 页面只做这几件事：灌 17 枚分类、按内容宽切大卡/统一网格、把悬停预览与大卡预览挂到该挂的封面格上，
/// 以及记住每个分类的滚动位置。取数、分页、分类缓存与预取全在 <see cref="FeaturedViewModel"/>。
/// </summary>
public sealed partial class FeaturedPage : Page
{
    private readonly FeaturedPreviewControl _heroPreview = new()
    {
        IsHitTestVisible = false,

        // 没有源时别把视频层露出来：MediaPlayerElement 的外部内容没有源也可能是一块黑面，
        // 会把封面盖掉。悬停时才 Visible + 给源。
        Visibility = Visibility.Collapsed,
    };

    /// <summary>
    /// 浮层里那一枚视频，全页面就这一份（与 <see cref="_heroPreview"/> 同一家）：浮起时注进当次模板树的
    /// GrowVideoHost 占位，关闭/换卡收源。不直接写进模板的原因见那边的注释——替身同一张模板，不能跟着各起一枚。
    /// 不吃命中测试：滚轮转列表、移出收层、点进播放页这些指针链不受它影响。
    /// 进度/时长那两行不摆：浮层封面的下角被点赞与时长角标占着（ShowProgress=false）。
    /// </summary>
    private readonly FeaturedPreviewControl _growVideo = new()
    {
        IsHitTestVisible = false,
        ShowProgress = false,
    };

    /// <summary>
    /// 悬停口径：满 <see cref="HoverGrowDelayMilliseconds"/> 浮详情卡（扫过去的一排不该每张都弹一张）；
    /// 已经浮着一张时换卡不再等，直接展开新的那张，旧的那一枚连同它当下的缩放搬到 <c>GrowGhost</c> 上
    /// 继续收缩完 —— 浮卡只有 GrowFloat 一枚，被新卡占用就看不见"上一张收回去"这一动。
    /// 展开/收起只走缩放：起点 <see cref="GrowCardRestScale"/> 就是卡面本身的大小（第一帧必须与固态卡重合），
    /// 终点 <see cref="GrowCardScale"/>；缩放原点在封面中心，所以封面钉在原地、只有下面长出去。
    /// 展开到位比卡面多的那两截（标题第三行、以及卡面上根本没有的计数与 BGM）各自包在
    /// <c>GrowTitle</c> / <c>GrowExtra</c> 里，第一帧按 <see cref="GrowCardTitleHeight"/> 与 0 收着，
    /// 盒子才正好等于卡面；随后用 <see cref="GrowExtraOpenMilliseconds"/> 撑到实测高度。
    /// 这两块的透明度全程不动。收缩是这套的反向：那两截的高度落回 Closed 与整层缩小同时跑。
    /// 曲线照 Fluent motion 规范：展开用"现有元素点到点" cubic-bezier(0.55,0.55,0,1)，
    /// 收起用"直接退出" cubic-bezier(0,0,0,1)。整层不动透明度（实心卡片，淡入会让邻卡透上来）；
    /// 封面上那两枚角标（<c>GrowLikeBadge</c> / <c>GrowDurationBadge</c>）打开时淡出、收起时淡回——
    /// 淡出后视频起播，卡面是干净的。淡的时候浮层是实心的、又比卡面大，全程把固态卡整个盖住，
    /// 淡的这份不会挨着一份看得见的"真的那份"，不会有错位双份。
    /// </summary>
    private const double GrowCardScale = 1.16;
    private const double GrowCardRestScale = 1.0;
    private const int HoverGrowDelayMilliseconds = 1000;
    private const int HoverGrowMilliseconds = 1000;
    private const int HoverCollapseMilliseconds = 1000;

    /// <summary>"更多信息"那一块把盒子撑开的时长（收缩时同档落回去）。撑开过程中里面的字被面板包着，
    /// 涨出来一行露出一行，不做淡入。</summary>
    private const int GrowExtraOpenMilliseconds = 420;

    /// <summary>封面两枚角标（点赞/时长）淡出与淡回的时长：与"更多信息"撑开同一拍。要改手感就改这个数。</summary>
    private const int GrowBadgeFadeMilliseconds = 420;

    /// <summary>标准鼠标滚轮一格 = delta 120（与舞台页换台用的同一口径）。</summary>
    private const int WheelNotch = 120;

    /// <summary>在浮层上滚一格推多少像素。这一发没法照抄列表自己的手感（ScrollViewer 那套按系统行高算，
    /// 不对外给），先按一格 120px 落；手感要调就改这个数。而且只有这一格走它 —— 收掉浮层之后
    /// GrowHost 关掉命中测试，后面的滚轮就落回列表自己了。</summary>
    private const double GrowWheelPixelsPerNotch = 120;

    /// <summary>卡面标题那格固定 40 高（小卡信息区 82 = 8 + 40 + 4 + 20 + 10）。浮层第一帧要压在同一个数上，
    /// 展开时才放开到三行的高度。</summary>
    private const double GrowCardTitleHeight = 40;

    /// <summary>展开时被"撑开"的那两截的名字：交接给替身时要按名字把当下的高度搬过去。</summary>
    private static readonly string[] GrowOpenNames = { "GrowTitle", "GrowExtra" };

    /// <summary>浮层封面上的两枚角标：打开时淡出、收起时淡回，换卡时替身接着淡回。淡出后视频起播，卡面是干净的。</summary>
    private static readonly string[] GrowBadgeNames = { "GrowLikeBadge", "GrowDurationBadge" };

    private readonly Dictionary<string, double> _scrollOffsets = new(StringComparer.Ordinal);
    private readonly DispatcherQueueTimer _prefetchTimer;
    private readonly DispatcherQueueTimer _hoverGrowTimer;
    private FrameworkElement? _hoveredCard;
    private FrameworkElement? _hoverGrowCard;
    private FrameworkElement? _growCard;

    /// <summary>这一发浮层动画（展开/收起共用，换卡时先停掉上一发）。</summary>
    private Storyboard? _growBoard;

    /// <summary>这一发里被"撑开"的那两截：标题（40 ↔ 三行的实测高）与"更多信息"那块（0 ↔ 实测高）。
    /// Closed 就是第一帧的高度，Full 是展开到位的高度，都是按当前这一行量出来的。</summary>
    private readonly List<(FrameworkElement Element, string Name, double Closed, double Full)> _growOpenParts = new();

    /// <summary>换卡时旧浮层的替身：GrowFloat 被新卡占用，收缩这一动改打在 GrowGhost 上。</summary>
    private Storyboard? _ghostBoard;

    private int _ghostVersion;

    /// <summary>替身身上那张卡（收缩期间跟着它走，列表滚动了才不会收在半空）。</summary>
    private FrameworkElement? _ghostCard;

    /// <summary>浮层现在是展开的（含弹出动画期间）。收起动画期间为 false，但 GrowHost 还亮着。</summary>
    private bool _growShowing;

    /// <summary>收起动画正在跑。指针在浮层刚离开时就滑到邻卡上，靠它免掉那 1 秒等待。</summary>
    private bool _growClosing;

    /// <summary>正在收起的那张卡（判"换卡"还是"同一张卡"用）。</summary>
    private FrameworkElement? _growClosingCard;

    /// <summary>动画代次：收起的 Completed 只认自己那一代，别把刚展开的新卡又收掉。</summary>
    private int _growAnimVersion;

    /// <summary>浮起时被收透明的那枚卡面（模板里的 CardFace）。收它、不收带指针处理的模板根：
    /// 根一收就退出命中测试，当场补一发 PointerExited，把刚浮起来的卡又顺路收掉。</summary>
    private UIElement? _growFace;
    private FeaturedCategory? _prefetchWanted;
    private string _accountUid = string.Empty;
    private bool _suppressCategory;
    private bool _started;
    private bool _switching;
    private bool _restoringScroll;
    private bool _lastLoggedIn;
    private bool _subscribed;
    private int _autoFill;
    private int _switchVersion;
    private int _scrollVersion;

    public FeaturedPage()
    {
        InitializeComponent();

        // 鼠标在页签上停一下才预取：扫过去一排不该压出十几发 3MB 的请求
        _prefetchTimer = DispatcherQueue.CreateTimer();
        _prefetchTimer.Interval = TimeSpan.FromMilliseconds(320);
        _prefetchTimer.IsRepeating = false;
        _prefetchTimer.Tick += OnPrefetchTimerTick;

        // 悬停满 1 秒才放大（同一枚计时器服务整页：同时只可能有一张卡在等）
        _hoverGrowTimer = DispatcherQueue.CreateTimer();
        _hoverGrowTimer.Interval = TimeSpan.FromMilliseconds(HoverGrowDelayMilliseconds);
        _hoverGrowTimer.IsRepeating = false;
        _hoverGrowTimer.Tick += OnHoverGrowTimerTick;

        foreach (FeaturedCategory category in ViewModel.Categories)
        {
            var item = new SelectorBarItem { Text = category.Label, Tag = category.Tag };
            item.PointerEntered += (_, _) => SchedulePrefetch(category);
            item.PointerExited += (_, _) => CancelPrefetch(category);
            item.GotFocus += (_, _) => ViewModel.Prefetch(category);
            CategoryBar.Items.Add(item);
        }

        Loaded += OnPageLoaded;
        SizeChanged += OnPageSizeChanged;
    }

    public FeaturedViewModel ViewModel => FeaturedViewModel.Shared;

    /// <summary>
    /// 账号换了而这一页正在前台：不靠 Frame 再导航一次（缓存页未必重新触发 Loaded），
    /// 直接把账面清到新号、回到「全部」重铺。主窗口在 AccountChanged 里调。
    /// </summary>
    public void ReloadForAccountChange()
    {
        string uid = Douyin.Feed.MyUid.Length > 0 ? Douyin.Feed.MyUid : Douyin.Feed.CurrentAccountUid;
        if (string.Equals(uid, _accountUid, StringComparison.Ordinal) && ViewModel.Current is not null)
        {
            return;   // 登录失败/加号没加成：号没变，账本留着
        }

        _accountUid = uid;
        ViewModel.ResetForAccount(uid);
        ResetTransientViewState();
        _started = true;
        _lastLoggedIn = Douyin.Feed.IsLoggedIn;
        SelectCategorySilently(0);
        _ = LoadFirstCategoryAsync();
    }

    /// <summary>
    /// 换号时把页面的瞬态一起作废：在飞的分类切换不许再恢复滚动，也不许把 _switching/_restoringScroll 留在 true。
    /// </summary>
    private void ResetTransientViewState()
    {
        _switchVersion++;
        _scrollVersion++;
        _switching = false;
        _restoringScroll = false;
        _autoFill = 0;
        _scrollOffsets.Clear();
        _prefetchTimer.Stop();
        _prefetchWanted = null;
        CancelPendingGrow();
        HideGrowCard();
        ResetGrowGhost();
    }

    private async Task LoadFirstCategoryAsync()
    {
        int version = ++_switchVersion;
        await ViewModel.SelectAsync(ViewModel.Categories[0]);
        if (version == _switchVersion)
        {
            RestoreScroll(0);
        }
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed)
        {
            // 账面是进程内单例，页面卸载时要退订，免得旧实例被事件拖着不放
            ViewModel.ItemsChanged += OnItemsChanged;
            _subscribed = true;
        }

        ViewModel.SetPageVisible(true);

        bool loggedIn = Douyin.Feed.IsLoggedIn;
        string uid = Douyin.Feed.MyUid.Length > 0 ? Douyin.Feed.MyUid : Douyin.Feed.CurrentAccountUid;

        // 换号（或首次登录）后整本账作废：缓存按号分，导出的旧内容不许铺到新号上。
        if (!string.Equals(uid, _accountUid, StringComparison.Ordinal))
        {
            _accountUid = uid;
            ViewModel.ResetForAccount(uid);
            ResetTransientViewState();
            _started = false;
        }

        // 账面被账号回调清空（Current 没了）时，哪怕 uid 没变也得重新铺一次
        if (!_started || ViewModel.Current is null)
        {
            _started = true;
            _lastLoggedIn = loggedIn;
            if (ViewModel.Current is null)
            {
                _scrollOffsets.Clear();
            }

            SelectCategorySilently(0);
            int version = ++_switchVersion;
            await ViewModel.SelectAsync(ViewModel.Categories[0]);
            if (version == _switchVersion)
            {
                RestoreScroll(0);
            }

            return;
        }

        // 上次进来还没登录、这次登录了：首屏那句"登录后才会出现精选内容"要自己让位
        if (loggedIn != _lastLoggedIn)
        {
            _lastLoggedIn = loggedIn;
            if (ViewModel.Current is { } current)
            {
                int version = ++_switchVersion;
                await ViewModel.SelectAsync(current);
                if (version == _switchVersion)
                {
                    RestoreScroll(_scrollOffsets.TryGetValue(current.Tag, out double offset) ? offset : 0);
                }

                return;
            }
        }

        _lastLoggedIn = loggedIn;

        // 页面在 Frame 里缓存：回来时把大卡预览重新挂上，缓存内容不重取；
        // 滚动位置顺手对一次，窗口重排后 ScrollViewer 自己不一定还停在原处。
        if (ViewModel.Current is { } shown)
        {
            // 首屏是在页面不在树上时取回来的（或上一次切页被卸载打断）：账上有内容但屏幕还是空的，
            // 这里补一次 Show；已经铺好的缓存不走这支，不重建列表。
            if (ViewModel.CurrentNeedsSelect)
            {
                int version = ++_switchVersion;
                await ViewModel.SelectAsync(shown);
                if (version == _switchVersion)
                {
                    RestoreScroll(_scrollOffsets.TryGetValue(shown.Tag, out double retryOffset) ? retryOffset : 0);
                }

                return;
            }

            AttachHeroPlayer();
            if (_scrollOffsets.TryGetValue(shown.Tag, out double saved))
            {
                RestoreScroll(saved);
            }

            return;
        }

        AttachHeroPlayer();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.SetPageVisible(false);

        if (_subscribed)
        {
            ViewModel.ItemsChanged -= OnItemsChanged;
            _subscribed = false;
        }

        _prefetchTimer.Stop();
        _prefetchWanted = null;

        // 页已经不在树上：在飞的切页/恢复不许再把滚动拉走，也不许把标志留在 true
        _switchVersion++;
        _switching = false;
        _restoringScroll = false;

        if (ViewModel.Current is { } current && ViewModel.Items.Count > 0)
        {
            _scrollOffsets[current.Tag] = FeedScroll.VerticalOffset;
        }

        // 指针跟着页面一起离开时 PointerExited 未必来：悬停态、等待里的放大、浮着的详情卡都要收干净
        DetachHeroPlayer();
        ClearHoveredCard();
    }

    private void SelectCategorySilently(int index)
    {
        _suppressCategory = true;
        try
        {
            CategoryBar.SelectedItem = CategoryBar.Items[index];
        }
        finally
        {
            _suppressCategory = false;
        }
    }

    private async void OnCategoryChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_suppressCategory || sender.SelectedItem is not SelectorBarItem item || item.Tag is not string tag)
        {
            return;
        }

        FeaturedCategory? category = ViewModel.Categories.FirstOrDefault(c => c.Tag == tag);
        if (category is null || ReferenceEquals(category, ViewModel.Current))
        {
            return;
        }

        _prefetchTimer.Stop();
        _prefetchWanted = null;

        // 每个分类各记各的滚动位置：来回切的时候回到上次看到的那一屏。
        // 上一页还在取数（Items 已清空）时不记——那会儿的偏移还是更早那一页留下的。
        if (ViewModel.Current is { } previous && ViewModel.Items.Count > 0)
        {
            _scrollOffsets[previous.Tag] = FeedScroll.VerticalOffset;
        }

        DetachHeroPlayer();
        ClearHoveredCard();
        _autoFill = 0;
        _switching = true;
        int version = ++_switchVersion;
        try
        {
            await ViewModel.SelectAsync(category);
            if (version == _switchVersion)
            {
                RestoreScroll(_scrollOffsets.TryGetValue(category.Tag, out double offset) ? offset : 0);
            }
        }
        finally
        {
            if (version == _switchVersion)
            {
                _switching = false;
            }
        }
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 窗口一动，浮着的详情卡就找不到北了（它是按被悬停那张卡的格子摆的）
        HideGrowCard();

        double width = FeaturedRepeater.ActualWidth;
        if (width <= 0)
        {
            return;
        }

        bool hero = FeaturedGridLayout.HeroFor(width);
        if (hero == ViewModel.HeroMode)
        {
            return;
        }

        ViewModel.SetHeroMode(hero);
        FeaturedRepeater.InvalidateMeasure();
        DispatcherQueue.TryEnqueue(AttachHeroPlayer);
    }

    private void OnItemsChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            AttachHeroPlayer();

            // MaybeFillViewport 读的是 ExtentHeight；不先量一遍，刚铺的 20 张卡会被当成"没铺满"，
            // 白花一次自动补页的机会
            FeedScroll.UpdateLayout();
            MaybeFillViewport();
        });
    }

    private void SchedulePrefetch(FeaturedCategory category)
    {
        if (ReferenceEquals(category, ViewModel.Current))
        {
            return;
        }

        _prefetchWanted = category;
        _prefetchTimer.Stop();
        _prefetchTimer.Start();
    }

    private void CancelPrefetch(FeaturedCategory category)
    {
        if (!ReferenceEquals(_prefetchWanted, category))
        {
            return;
        }

        _prefetchTimer.Stop();
        _prefetchWanted = null;
    }

    private void OnPrefetchTimerTick(DispatcherQueueTimer sender, object args)
    {
        FeaturedCategory? category = _prefetchWanted;
        _prefetchWanted = null;
        if (category is not null)
        {
            ViewModel.Prefetch(category);
        }
    }

    /// <summary>
    /// 把视图挪回该分类上次的位置。ItemsRepeater 不是虚拟化的，先 UpdateLayout 把新网格量出来，
    /// 再 ChangeView；ChangeView 自己会按 ExtentHeight 夹住超出范围的值。
    /// 位置当场落下去（不等下一拍），否则紧接着再点一枚页签时，存下来的还是上一页的偏移。
    /// </summary>
    private void RestoreScroll(double offset)
    {
        int version = ++_scrollVersion;
        _restoringScroll = true;
        FeedScroll.UpdateLayout();
        FeedScroll.ChangeView(null, Math.Max(0, offset), null, true);

        // 只把"恢复中"的标记留到下一拍，压住 ChangeView 自己引发的触底事件
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (version == _scrollVersion)
            {
                _restoringScroll = false;
            }
        });
    }

    private void OnElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Index == 0)
        {
            DispatcherQueue.TryEnqueue(AttachHeroPlayer);
        }
    }

    /// <summary>
    /// 大卡预览：把共享的预览控件塞进首卡的 HeroMediaHost（封面之上、文字之下），只此一枚。
    /// 这里不设源、不开播——大卡和小卡一样，指针悬停才播（见 <see cref="OnCardPointerEntered"/>）。
    /// </summary>
    private void AttachHeroPlayer()
    {
        if (!ViewModel.HasHero || ViewModel.Items.Count == 0)
        {
            DetachHeroPlayer();
            return;
        }

        if (FeaturedRepeater.TryGetElement(0) is not FrameworkElement container
            || FindByName(container, "HeroMediaHost") is not Grid host)
        {
            return;
        }

        if (!ReferenceEquals(_heroPreview.Parent, host))
        {
            if (_heroPreview.Parent is Panel old)
            {
                old.Children.Remove(_heroPreview);
            }

            host.Children.Add(_heroPreview);
        }

        // 换条/回场时只收掉上一次悬停留下的源，绝不在挂载时开播。
        // 悬停起播由 OnCardPointerEntered 给源，离开由 OnCardPointerExited 清源。
        string play = ViewModel.Items[0].Play;
        if (_heroPreview.Source.Length > 0
            && !string.Equals(_heroPreview.Source, play, StringComparison.Ordinal))
        {
            _heroPreview.Source = string.Empty;
        }

        if (_heroPreview.Source.Length == 0)
        {
            _heroPreview.Visibility = Visibility.Collapsed;
        }
    }

    private void DetachHeroPlayer()
    {
        _heroPreview.Source = string.Empty;
        _heroPreview.Visibility = Visibility.Collapsed;
        if (_heroPreview.Parent is Panel parent)
        {
            parent.Children.Remove(_heroPreview);
        }
    }

    private void OnFeedScrollChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        // 浮层与替身都不在滚动面里：列表一动就补一次位，收缩的那一秒才跟着卡片走，不会收在半空
        RepositionGrowOverlays();

        // 滚动后指针未必还压在大卡上；大卡那台播放器收掉，别让它在角落里自己放。
        _heroPreview.Source = string.Empty;
        _heroPreview.Visibility = Visibility.Collapsed;
        ClearHoveredCard();
        if (_switching || _restoringScroll || sender is not ScrollViewer viewer)
        {
            return;
        }

        if (viewer.VerticalOffset + viewer.ViewportHeight >= viewer.ExtentHeight - 600)
        {
            _ = ViewModel.LoadMoreAsync();
        }
    }

    /// <summary>窗口太高、一页没填满时自动再要一页（最多 3 次，防止空转）。</summary>
    private void MaybeFillViewport()
    {
        if (_autoFill >= 3 || !ViewModel.CanLoadMore)
        {
            return;
        }

        if (FeedScroll.ExtentHeight > FeedScroll.ViewportHeight + 240)
        {
            return;
        }

        _autoFill++;
        _ = ViewModel.LoadMoreAsync();
    }

    private void OnCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement root)
        {
            return;
        }

        // 进来时浮层是不是已经展开着（或正在收起）—— 决定要不要走"立即换卡"那条路
        // （ClearHoveredCard 会把它收掉，所以先记下；同一张卡不算换卡，仍按这 1 秒来）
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

        row.Hovered = true;

        // 大卡不浮起：它已经是整页最大的一张，浮起来只会把同排的小卡全盖掉。悬停时在卡内播。
        if (row.IsHero)
        {
            if (row.Play.Length == 0)
            {
                return;
            }

            _heroPreview.Visibility = Visibility.Visible;
            if (!string.Equals(_heroPreview.Source, row.Play, StringComparison.Ordinal))
            {
                _heroPreview.Source = row.Play;
            }

            return;
        }

        // 浮层已经浮着就换个位置继续浮：不再等。否则照旧满 1 秒才浮（扫过去的一排不该每张都浮）。
        _hoverGrowCard = root;
        _hoverGrowTimer.Stop();

        if (wasGrown)
        {
            App.Log($"[grow] 立即换卡 {row.Id}");   // 临时取证
            ShowGrowCard(root, row);
            return;
        }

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

            if (RowOf(root) is { } row)
            {
                row.Hovered = false;
                if (row.IsHero)
                {
                    _heroPreview.Source = string.Empty;   // 大卡离开也停，回到封面
                    _heroPreview.Visibility = Visibility.Collapsed;
                }
            }

            if (!current)
            {
                // 指针已经落到另一张卡上（exit 晚于 enter 的少见次序）：别把新卡的悬停态收掉
                return;
            }
        }
    }

    /// <summary>收掉当前悬停的卡：滚动、换分类、换页时 PointerExited 未必来；⋯ 按钮与浮卡一起归位。</summary>
    private void ClearHoveredCard()
    {
        CancelPendingGrow();
        HideGrowCard();

        if (_hoveredCard is not { } card)
        {
            return;
        }

        _hoveredCard = null;
        if (RowOf(card) is { } row)
        {
            row.Hovered = false;
        }
    }

    /// <summary>
    /// 元素 → 行。模板根把这一行的数据对象挂在 <c>Tag</c> 上（<c>Tag="{x:Bind}"</c>），
    /// 从任意后代往上找第一枚挂着的就行 —— ⋮ 的浮层目标在树里更深一层，走的也是这一路。
    /// 不再靠 ElementPrepared 记账：那本账在列表换批之后会缺条目（元素复用/未登记），
    /// 而且 ItemsRepeater 模板根的 DataContext 本来就不是行对象，兜不了底。
    /// </summary>
    private static FeaturedRow? RowOf(FrameworkElement? element)
    {
        for (FrameworkElement? node = element; node is not null; node = VisualTreeHelper.GetParent(node) as FrameworkElement)
        {
            if (node.Tag is FeaturedRow row)
            {
                return row;
            }
        }

        return element?.DataContext as FeaturedRow;
    }

    /// <summary>撤掉还没到点的浮起等待：这 1 秒内离开、滚动、换分类都走到这里。</summary>
    private void CancelPendingGrow(FrameworkElement? card = null)
    {
        if (_hoverGrowCard is null || (card is not null && !ReferenceEquals(_hoverGrowCard, card)))
        {
            return;
        }

        _hoverGrowTimer.Stop();
        _hoverGrowCard = null;
    }

    /// <summary>悬停满 1 秒：把详情卡浮到列表之上。</summary>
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
    /// 浮详情卡：框就压在被悬停那枚卡的格子上（等大、同位，第一帧与固态卡重合），画在 GrowHost 这一层——
    /// 盖得住邻卡与页签条，也不会被 ScrollViewer 的视口切掉。缩放原点默认在封面中心，长出去的是下面与两侧。
    /// 位置永远就是那个格子（第一帧逐像素压在卡面上）；放大那一圈塞不进整页时不挪位，改成把原点偏到有空间
    /// 的那一侧（<see cref="BiasOrigin"/>）—— 以前是整块往里挪，第一行那几张就是这么被推下去的。
    /// 第一帧把展开到位比卡面多的那两截收回去（标题收成卡面那一格的 40、"更多信息"整块收成 0）——
    /// 不这么做，盒子一上来就比卡面高出那一截，空出来的位置是"摆在那儿等信息来填"的，看着就是突变。
    /// </summary>
    private void ShowGrowCard(FrameworkElement card, FeaturedRow row)
    {
        if (card.ActualWidth <= 0 || card.ActualHeight <= 0)
        {
            App.Log("[grow] show 早退：卡尺寸为 0");   // 临时取证
            return;
        }

        // 先收掉上一发的视频源：控件搬进新树时会再走一次 Loaded，Loaded 那拍只要源还在就会把
        // 旧视频重连一遍；这里先收空， Loaded 落空，新源在下面注入之后才给。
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

        // 先把缩放摆回"还没弹出来"再显示，免得露一帧上一发的终态。
        // 整层的透明度不参与动画（浮层必须是实心的），多出来那两截只长高度。
        if (GrowFloat.RenderTransform is ScaleTransform rest)
        {
            rest.ScaleX = GrowCardRestScale;
            rest.ScaleY = GrowCardRestScale;
        }

        GrowHost.Visibility = Visibility.Visible;
        GrowFloat.UpdateLayout();

        // 浮层打开即起播：把那一枚视频注进这棵新树的占位，源落到这一行的直链
        // （HttpRangeStream 对质 CDN 那套照走）。没有视频的行（图文/直播卡）Play 是空串，控件自己停着。
        if (FindByName(GrowFloat, "GrowVideoHost") is ContentPresenter videoHost)
        {
            videoHost.Content = _growVideo;
        }

        _growVideo.Source = row.Play;

        // 展开到位比卡面多的那两截先量出来：标题的第三行（卡面那一格是死的 40）与"更多信息"整块。
        // 量完就把标题钉到 full —— 短标题也占满 40，第一帧才和卡面那 40 严丝合缝（顶对齐，字在上半）。
        if (FindByName(GrowFloat, "GrowTitle") is { } title)
        {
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
        double height = GrowFloat.ActualHeight;   // 撑到位（含第三行与"更多信息"）之后的盒子高度

        // 缩放原点：理想值在封面中心（封面钉住、只有下面与两侧长出去）
        Point ideal = CoverCenterOrigin(height);
        Rect slot = card.TransformToVisual(PreviewHost)
            .TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));

        // 位置永远取格子 —— 第一帧要逐像素压在卡面上。放大出去的那一圈塞不进整页时，
        // 以前是整块往里挪，挪完第一帧就错了（他点名的"第一行第二个"就是这条：那一格的浮层最高，
        // 往上要长出去的那几十像素比格子离顶边的距离还大，整张被往下推）。现在改成把原点往有地方的
        // 那一侧偏，让长不出去的那个方向少长一点，位置一动不动。
        Point origin = BiasOrigin(ideal, slot, width, height);
        GrowFloat.RenderTransformOrigin = origin;
        Canvas.SetLeft(GrowFloat, slot.X);
        Canvas.SetTop(GrowFloat, slot.Y);

        // 第一帧：把多出来那两截收回去 —— 盒子正好等于卡面。那两行随后由 AnimateGrowFloat 压成透明，
        // 撑到位之前不会露在框外面。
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
        // 只收卡面 Button，不收带指针处理的模板根 —— 根一 Opacity=0 就退出命中测试，
        // 悬停链当场断，浮卡会被跟着来的那条路顺路收掉。WinUI 的 Visibility 也没有 Hidden，
        // 用 Collapsed 会连格子一起收、同排卡片挪位。
        _growFace = FindByName(card, "CardFace");
        if (_growFace is { } face)
        {
            face.Opacity = 0;
        }

        // 临时取证：撑开那两截各自从多少到多少、这一张的盒子满高比卡面高多少，一眼能核对第一帧对不对。
        App.Log($"[grow] show {row.Id} 卡面={(_growFace is null ? "没找到" : "已收")} 满高={height:F1} 卡高={card.ActualHeight:F1} "
            + $"撑开[{string.Join(" ", _growOpenParts.Select(part => $"{part.Name}:{part.Closed:F0}→{part.Full:F0}"))}]");
    }

    /// <summary>
    /// 换卡时把当前这一枚浮层原样交接给 <c>GrowGhost</c>，让旧的那张把收缩演完：缩放与向下撑开的那两截
    /// 都按当下的值接过去，走的还是"离手收缩"那一条（高度落回去，透明度一律不动）。
    /// 读当下值必须在停动画之前 —— 一停手 HoldEnd 撒手，读到的就只是基准值了。
    /// 只留一枚替身：连换几张时，中间那发的收缩作废，由最新那发接管。
    /// </summary>
    private void RetireIntoGhost()
    {
        if (GrowFloat.RenderTransform is not ScaleTransform live)
        {
            return;
        }

        double currentScale = live.ScaleX;

        // 按名字交接：撑到一半的那两截，此刻的值是动画值，必须在 Stop 之前读完
        // —— 一停手 HoldEnd 撒手，读到的就只是基准值了。角标的透明度同理，替身接着淡回。
        var openHandoff = GrowOpenNames
            .Select(name => (Name: name, Element: FindByName(GrowFloat, name)))
            .Select(item => (item.Name, Height: item.Element?.Height ?? double.NaN))
            .ToList();

        var badgeHandoff = GrowBadgeNames
            .Select(name => (Name: name, Opacity: FindByName(GrowFloat, name)?.Opacity ?? 1.0))
            .ToList();

        _growBoard?.Stop();
        _growBoard = null;

        // 上一发替身还缩着的话先撒手 —— 它的 HoldEnd 会把下面写进去的基准值全压住，看着就是"交接没生效"
        _ghostBoard?.Stop();
        _ghostBoard = null;

        GrowGhost.Content = GrowFloat.Content;
        GrowGhost.Width = GrowFloat.Width;
        Canvas.SetLeft(GrowGhost, Canvas.GetLeft(GrowFloat));
        Canvas.SetTop(GrowGhost, Canvas.GetTop(GrowFloat));
        GrowGhost.RenderTransformOrigin = GrowFloat.RenderTransformOrigin;
        _ghostCard = _growCard ?? _growClosingCard;   // 替身跟着这张卡走（滚动时补位置用）
        if (GrowGhost.RenderTransform is not ScaleTransform ghost)
        {
            return;   // XAML 里就带着一枚 ScaleTransform，走不到这条
        }

        ghost.ScaleX = currentScale;
        ghost.ScaleY = currentScale;
        GrowGhost.Visibility = Visibility.Visible;
        GrowGhost.UpdateLayout();

        // 撑到一半就换卡：那一半接着收，别一搬就整块撑满（NaN = 本来就没撑开过，交给自动）
        foreach (var part in openHandoff)
        {
            if (!double.IsNaN(part.Height) && FindByName(GrowGhost, part.Name) is { } openedTarget)
            {
                openedTarget.Height = part.Height;
            }
        }

        // 替身也要把向下撑开的那块收回去：哪些截要收、收到哪，照被交接那一发的账（元素换成替身这一枚的）
        var ghostOpenParts = new List<(FrameworkElement Element, double Closed)>();
        foreach (var part in _growOpenParts)
        {
            if (FindByName(GrowGhost, part.Name) is { } target)
            {
                ghostOpenParts.Add((target, part.Closed));
            }
        }

        // 角标先钉在被交接那一刻的透明度上，再从那里淡回 1：淡到一半换卡的，替身接着那半个透明度走
        var ghostBadges = new List<(FrameworkElement Element, double From)>();
        foreach (var badge in badgeHandoff)
        {
            if (FindByName(GrowGhost, badge.Name) is { } target)
            {
                target.Opacity = badge.Opacity;
                ghostBadges.Add((target, badge.Opacity));
            }
        }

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

        AddGrowRetract(board, ghostOpenParts);

        // 替身的角标淡回：与整层缩小同时跑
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

            foreach (var part in ghostOpenParts)
            {
                part.Element.Height = part.Closed;   // 钉在收回后的位置，下次撒手不闪回
            }

            // 角标钉回 1：这枚替身下次被交接重用时，基准值才是干净的
            foreach (var badge in ghostBadges)
            {
                badge.Element.Opacity = 1;
            }

            GrowGhost.Visibility = Visibility.Collapsed;   // Content 留着不清：这一枚已经看不见了，下次交接会被覆盖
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
    /// 所以每一发 ViewChanged 都补一次位 —— 收回去的那一秒里它跟着卡片一起走，终点还是那张卡的格子。
    /// </summary>
    private void RepositionGrowOverlays()
    {
        PlaceGrowOverlay(GrowFloat, _growCard ?? _growClosingCard);
        PlaceGrowOverlay(GrowGhost, _ghostCard);
    }

    /// <summary>按卡片的当下格子摆一枚浮层（与 ShowGrowCard 第一次摆放同一口径：左上角直接取格子）。</summary>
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

    /// <summary>换号这种"整页瞬态作废"的场合：替身直接切掉，不等它演完收缩（屏上不许留旧账号那张卡）。</summary>
    private void ResetGrowGhost()
    {
        _ghostVersion++;
        _ghostBoard?.Stop();
        _ghostBoard = null;
        _ghostCard = null;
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

        // 收缩一开始就把视频的源收掉：换卡交接那条路控件离树 Unloaded 也停在这一拍，两边同口径 ——
        // 收缩这一秒演的是封面。不停它，收完之后 Content 还留在树里，视频就在看不见的地方接着播。
        _growVideo.Source = string.Empty;

        if (_growFace is { } face)
        {
            face.Opacity = 1;   // 被浮卡压住的那一层先归位，让下面的卡在收缩动画里就回来
        }

        _growFace = null;

        // 临时取证（浮层这一轮定位完就拆）：谁把浮卡收掉的，一眼看出是不是"刚浮起就被顺路收"。
        App.Log($"[grow] hide ← {new System.Diagnostics.StackTrace().GetFrame(1)?.GetMethod()?.Name}");

        _growShowing = false;
        _growClosing = true;
        _growClosingCard = source;

        // 收缩这一秒里这一层还在，先关掉命中测试，别让它挡着指针进底下的卡
        GrowHost.IsHitTestVisible = false;
        AnimateGrowFloat(show: false);
    }

    /// <summary>
    /// 指针离开浮卡。被压住的那一层是透明的、收不到自己的 PointerExited，
    /// 所以悬停态（⋮、卡面预览）得在这条路上一起收掉。
    /// 只在指针还没落到别的卡上时收 —— 换卡时新卡已经把自己登记进 _hoveredCard 了，别误伤。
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
        if (GrowFloat.Content is not FeaturedRow row)
        {
            return;
        }

        HideGrowCard();
        ClearHoveredCard();
        OpenRow(row);
    }

    /// <summary>
    /// 浮在卡上滚滚轮：浮层画在列表之外（GrowHost 是 ScrollViewer 的兄弟），滚轮事件冒泡不到 ScrollViewer，
    /// 所以这一发要手动转给列表 —— 一格（标准 delta 120）推 <see cref="GrowWheelPixelsPerNotch"/> 像素。
    /// 转完当场把浮层收掉（一滚就收）：收缩动画照跑，而 GrowHost 一关命中测试，
    /// 下一发滚轮就落回底下的列表，走系统自己那套手感。
    /// </summary>
    private void OnGrowFloatWheel(object sender, PointerRoutedEventArgs e)
    {
        double delta = e.GetCurrentPoint(GrowFloat).Properties.MouseWheelDelta * GrowWheelPixelsPerNotch / WheelNotch;
        double target = FeedScroll.VerticalOffset - delta;

        // ChangeView 自己会按 ExtentHeight 夹，这里只兜住负数（往上滚到头）
        FeedScroll.ChangeView(null, Math.Max(0, target), null, true);
        ClearHoveredCard();
        e.Handled = true;
    }

    /// <summary>
    /// 浮层的展开/收缩动画：缩放 <see cref="GrowCardRestScale"/> ↔ <see cref="GrowCardScale"/>（曲线见
    /// <see cref="GrowTimeline"/>），展开时把多出来那两截的高度（标题 40 ↔ 三行、"更多信息"0 ↔ 实测）
    /// 撑到位（<see cref="DependentTimeline"/>，布局属性只能这么走）—— 盒子涨到哪儿字就露到哪儿，
    /// 这两块的透明度全程不动。整层也不参与透明度动画：浮层是实心卡片，淡入那一段会让底下邻卡透上来。
    /// 收缩走同一套的反向（<see cref="AddGrowRetract"/>）：那两截落回 Closed 与整层缩小同时跑 ——
    /// 只缩整层的话，向下展开的那块会一直撑在外面。
    /// 收缩要等 Completed 才把 GrowHost 收起来；代次兜住"动画没跑完又被叫去展开新卡"，
    /// 否则旧那发的收尾会把刚展开的新浮层收掉。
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

        // 两枚角标的透明度同理：淡到一半被打断的，接着那半个透明度走
        var currentBadges = GrowBadgeNames
            .Select(name => FindByName(GrowFloat, name))
            .Where(element => element is not null)
            .Select(element => (Element: element!, Opacity: element!.Opacity))
            .ToList();

        _growBoard?.Stop();
        _growBoard = null;

        // 上一发的 HoldEnd 一停就撒手，那两截的高度基准值先钉在当前，收缩时才不会整块闪回
        foreach (var part in currentOpen)
        {
            part.Element.Height = part.Height;
        }

        // 角标的基准值也钉回当下：否则一撒手就闪回上一发淡完的 0 或 1
        foreach (var badge in currentBadges)
        {
            badge.Element.Opacity = badge.Opacity;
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

        // 整层的透明度一动不动：浮层是实心卡片，淡入那一段会让底下的邻卡透上来。
        // 多出来的那两截（标题第三行、计数与 BGM）也只长高度，不动透明度。
        if (show)
        {
            // 盒子从卡面大小撑到实测高度：涨多少露多少，那两行不做淡入
            foreach (var part in _growOpenParts)
            {
                part.Element.Height = part.Closed;   // 第一帧：这块占 Closed，盒子正好等于卡面（ShowGrowCard 也这么摆）

                Timeline open = DependentTimeline(part.Closed, part.Full, GrowExtraOpenMilliseconds, 0);
                Storyboard.SetTarget(open, part.Element);
                Storyboard.SetTargetProperty(open, "Height");
                board.Children.Add(open);
            }
        }
        else
        {
            // 收缩要把向下撑开的那块一起收回去（高度落回 Closed，与整层缩小同时跑，透明度一律不动）
            AddGrowRetract(board, _growOpenParts.Select(part => (part.Element, part.Closed)).ToList());
        }

        // 封面两枚角标：打开时淡出（视频起播后卡面干净）、收起时淡回。淡全程浮层是实心的、又比卡面大，
        // 固态卡被整个盖住，这份淡的角标旁边没有第二份看得见的同类。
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
                    // 撑到位之后把高度钉成展开值（不还 Auto：短标题的 Auto 比 40 小，一还盒子就往回缩一格）
                    foreach (var part in _growOpenParts)
                    {
                        part.Element.Height = part.Full;
                    }

                    // 角标钉在淡完的 0：HoldEnd 早晚要撒手，基准值不钉好就会闪回 1
                    foreach (var badge in currentBadges)
                    {
                        badge.Element.Opacity = 0;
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

            // 收回去的那两截钉在 Closed：HoldEnd 早晚要撒手，基准值不钉好就会闪回撑开的位置
            foreach (var part in _growOpenParts)
            {
                part.Element.Height = part.Closed;
            }

            // 角标钉回 1：下次展开第一帧要与卡面重合
            foreach (var badge in currentBadges)
            {
                badge.Element.Opacity = 1;
            }

            _growBoard = null;
            _growClosing = false;
            _growClosingCard = null;
            CollapseGrowHostWhenIdle();
        };

        _growBoard = board;
        board.Begin();
    }

    /// <summary>
    /// 收缩时的反向那一段：撑开的那两截高度落回 <c>Closed</c>（<paramref name="openParts"/>，标题 40 /
    /// "更多信息" 0），与整层缩小同时跑；透明度一律不动。
    /// 基准值在调用前已经钉成当前值，所以这里从"当前高度"起收，不是从 Full 起收 ——
    /// 撑到一半就被叫去收缩的，接着那一半收。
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

    /// <summary>
    /// 布局属性（Height 这一类）用的补间：必须开 <see cref="DoubleAnimation.EnableDependentAnimation"/>，
    /// 否则这一发根本不动（MainWindow 的 AnimateDependent 同一口径）。
    /// 样条关键帧吃不下布局属性，曲线只能在 <see cref="EasingFunction"/> 家族里挑，
    /// 取 CubicEase 的 EaseOut 近似规范那条"点到点"（起点近线性、结尾强减速）。
    /// </summary>
    private static Timeline DependentTimeline(double from, double to, int milliseconds, int delayMilliseconds)
        => new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(milliseconds),
            BeginTime = TimeSpan.FromMilliseconds(delayMilliseconds),
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

    /// <summary>
    /// Fluent motion 规范那两条三次贝塞尔，用 <see cref="SplineDoubleKeyFrame.KeySpline"/> 落进 Storyboard：
    /// 展开 = "现有元素点到点" cubic-bezier(0.55,0.55,0,1)，收起 = "直接退出" cubic-bezier(0,0,0,1)。
    /// <see cref="DoubleAnimation"/> 的 EasingFunction 家族里没有这两条，只有样条关键帧吃得下
    /// （FollowingPage 的拖拽跟手用的也是这一张）。每条动画各造一份，关键帧对象不共享。
    /// </summary>
    private static Timeline GrowTimeline(double from, double to, int milliseconds, int delayMilliseconds, bool entering)
    {
        var board = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(milliseconds),
            BeginTime = TimeSpan.FromMilliseconds(delayMilliseconds),
        };

        board.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
            Value = from,
        });
        board.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(milliseconds)),
            Value = to,
            KeySpline = entering
                ? new KeySpline { ControlPoint1 = new Point(0.55, 0.55), ControlPoint2 = new Point(0, 1) }
                : new KeySpline { ControlPoint1 = new Point(0, 0), ControlPoint2 = new Point(0, 1) },
        });

        return board;
    }

    /// <summary>
    /// 把缩放原点按"整页塞不塞得下"偏一偏：多出来那一圈往有空间的那侧长，位置一动不动。
    /// 区间容得下理想值（封面中心）就一点都不偏 —— 绝大多数卡片走的是这一条，观感与原来一致。
    /// 两头都不够（卡片本来就快占满一页）时保持理想值：宁可被窗口切掉一点，也不动第一帧。
    /// 可用区间一律夹在 0..1 内 —— 原点跑到元素外面，整张就会跟着平移，等于把老毛病换个方向再犯一遍。
    /// </summary>
    private Point BiasOrigin(Point ideal, Rect slot, double width, double height)
    {
        Rect page = Root.TransformToVisual(PreviewHost)
            .TransformBounds(new Rect(0, 0, Root.ActualWidth, Root.ActualHeight));

        return new Point(
            BiasAxis(ideal.X, slot.X, slot.X + width, page.X, page.X + page.Width, width * (GrowCardScale - 1)),
            BiasAxis(ideal.Y, slot.Y, slot.Y + height, page.Y, page.Y + page.Height, height * (GrowCardScale - 1)));
    }

    /// <summary>单轴的原点区间：往负方向最多吃掉"这一侧还剩多少页"，往正方向同理（都是按放大多出来那圈分的账）。</summary>
    private static double BiasAxis(double ideal, double from, double to, double pageFrom, double pageTo, double extra)
    {
        if (extra <= 0)
        {
            return ideal;
        }

        double max = Math.Clamp((from - pageFrom) / extra, 0, 1);
        double min = Math.Clamp(1 - (pageTo - to) / extra, 0, 1);
        if (min > max)
        {
            return ideal;
        }

        return Math.Clamp(ideal, min, max);
    }

    /// <summary>缩放原点 = 封面那一格的中心（横向居中、纵向取封面中心）。这样展开时封面钉在原地，
    /// 只有下面与两侧长出去；拿不到封面（模板没实例化）就退回整张的中心。</summary>
    private Point CoverCenterOrigin(double floatHeight)
    {
        if (floatHeight <= 0 || FindByName(GrowFloat, "GrowCover") is not FrameworkElement cover
            || cover.ActualHeight <= 0)
        {
            return new Point(0.5, 0.5);
        }

        Rect box = cover.TransformToVisual(GrowFloat)
            .TransformBounds(new Rect(0, 0, cover.ActualWidth, cover.ActualHeight));
        return new Point(0.5, Math.Clamp((box.Y + box.Height / 2) / floatHeight, 0, 1));
    }

    private void OnMoreFlyoutOpening(object? sender, object e)
    {
        if (sender is MenuFlyout { Target: FrameworkElement target } && RowOf(target) is { } row)
        {
            row.MenuOpen = true;
        }
    }

    private void OnMoreFlyoutClosed(object? sender, object e)
    {
        if (sender is MenuFlyout { Target: FrameworkElement target } && RowOf(target) is { } row)
        {
            row.MenuOpen = false;
        }
    }

    private void OnCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || id.Length == 0)
        {
            return;
        }

        FeaturedRow? row = ViewModel.Items.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
        if (row is not null)
        {
            OpenRow(row);
        }
    }

    /// <summary>进播放页：把当前这一页的 id 串成上下文带过去（左右键换条就沿这条链走）。</summary>
    private void OpenRow(FeaturedRow row)
    {
        if (Frame is null)
        {
            return;
        }

        List<SharedVideoRef> context = ViewModel.Items
            .Where(r => r.Id.Length > 0)
            .Select(r => new SharedVideoRef(r.Id, null))
            .ToList();
        Frame.Navigate(typeof(SharedVideoPage), new SharedVideoArgs(VideoEntry.From(row.Card), null, context));
    }

    private void OnCopyVideoLink(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0)
        {
            CopyText("https://www.douyin.com/video/" + id);
        }
    }

    private async void OnOpenVideoInBrowser(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0)
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri("https://www.douyin.com/video/" + id));
        }
    }

    private void OnCopyVideoId(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0)
        {
            CopyText(id);
        }
    }

    private static void CopyText(string text)
    {
        DataPackage package = new();
        package.SetText(text);
        Clipboard.SetContent(package);
    }

    private static FrameworkElement? FindByName(DependencyObject root, string name)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement element && element.Name == name)
            {
                return element;
            }

            if (FindByName(child, name) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }
}
