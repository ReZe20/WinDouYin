using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using WinDouYin.Contracts;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 精选页外壳：顶格的 17 枚分类 SelectorBar（取数环与它同一行）+ 分类内容 Frame。
/// 一个分类一页（<see cref="FeaturedFeedPage"/>），切分类时按索引方向走
/// <see cref="SlideNavigationTransitionInfo"/>（向后 FromRight、向前 FromLeft），
/// 首屏、换号重铺与登录态刷新不带动画（<see cref="SuppressNavigationTransitionInfo"/>）。
/// 取数、分页、分类缓存与预取仍在 <see cref="FeaturedViewModel"/>；每个内容页各持自己的镜像列表、
/// 悬停浮层、大卡预览与滚动位置（经参数进出，见 <see cref="FeaturedFeedArgs"/>）。
/// 返回键归左栏那颗 NavigationView BackButton；子 Frame 的 BackStack 每次导航后清掉，不参与回退。
/// </summary>
public sealed partial class FeaturedPage : Page
{
    /// <summary>每个分类各记各的滚动位置：来回切的时候回到上次看到的那一屏。内容页在离开/卸载时回写。</summary>
    private readonly Dictionary<string, double> _scrollOffsets = new(StringComparer.Ordinal);

    /// <summary>鼠标在页签上停一下才预取：扫过去一排不该压出十几发 3MB 的请求。</summary>
    private readonly DispatcherQueueTimer _prefetchTimer;

    private FeaturedCategory? _prefetchWanted;
    private string _accountUid = string.Empty;
    private bool _suppressCategory;
    private bool _ready;
    private bool _lastLoggedIn;
    private int _selectedIndex = -1;

    public FeaturedPage()
    {
        InitializeComponent();

        _prefetchTimer = DispatcherQueue.CreateTimer();
        _prefetchTimer.Interval = TimeSpan.FromMilliseconds(320);
        _prefetchTimer.IsRepeating = false;
        _prefetchTimer.Tick += OnPrefetchTimerTick;

        foreach (FeaturedCategory category in ViewModel.Categories)
        {
            var item = new SelectorBarItem { Text = category.Label, Tag = category.Tag };
            item.PointerEntered += (_, _) => SchedulePrefetch(category);
            item.PointerExited += (_, _) => CancelPrefetch(category);
            item.GotFocus += (_, _) => ViewModel.Prefetch(category);
            CategoryBar.Items.Add(item);
        }

        SelectCategorySilently(0);
        Loaded += OnPageLoaded;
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
        _lastLoggedIn = Douyin.Feed.IsLoggedIn;
        _scrollOffsets.Clear();
        ViewModel.ResetForAccount(uid);
        SelectCategorySilently(0);
        NavigateTo(0, animate: false);
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        ViewModel.SetPageVisible(true);
        UpdateCategoryScrollButtons();

        bool loggedIn = Douyin.Feed.IsLoggedIn;
        string uid = Douyin.Feed.MyUid.Length > 0 ? Douyin.Feed.MyUid : Douyin.Feed.CurrentAccountUid;

        // 换号（或首次登录）后整本账作废：缓存按号分，导出的旧内容不许铺到新号上。
        if (!string.Equals(uid, _accountUid, StringComparison.Ordinal))
        {
            _accountUid = uid;
            _lastLoggedIn = loggedIn;
            _scrollOffsets.Clear();
            ViewModel.ResetForAccount(uid);
            _ready = true;
            SelectCategorySilently(0);
            NavigateTo(0, animate: false);
            return;
        }

        // 首次进场：账面可能已经被启动预取认到当前号上，这里只负责把首屏那一页打开。
        if (!_ready)
        {
            _ready = true;
            _lastLoggedIn = loggedIn;
            SelectCategorySilently(0);
            NavigateTo(0, animate: false);
            return;
        }

        // 账面被账号回调清空（Current 没了），或子 Frame 还没有内容：重新铺一次「全部」。
        if (ViewModel.Current is null || FeedHost.Content is null)
        {
            _lastLoggedIn = loggedIn;
            SelectCategorySilently(0);
            NavigateTo(0, animate: false);
            return;
        }

        // 上次进来还没登录、这次登录了：同一分类重开一页（SelectAsync 会按新的登录态对账）。
        if (loggedIn != _lastLoggedIn)
        {
            _lastLoggedIn = loggedIn;
            int index = _selectedIndex < 0 ? 0 : _selectedIndex;
            SelectCategorySilently(index);
            NavigateTo(index, animate: false);
            return;
        }

        // 页面在 Frame 里缓存：回来时子 Frame 里那一页还活着，不重建内容；
        // 滚动位置顺手对一次，窗口重排后 ScrollViewer 自己不一定还停在原处。
        if (FeedHost.Content is FeaturedFeedPage feed
            && ViewModel.Current is { } shown
            && _scrollOffsets.TryGetValue(shown.Tag, out double offset))
        {
            feed.RestoreScrollFrom(offset);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.SetPageVisible(false);

        _prefetchTimer.Stop();
        _prefetchWanted = null;

        // 子 Frame 不跟着主 Frame 导航，内容页的 OnNavigatedFrom 不会来：
        // 离开精选页时在这一拍把滚动位置收下来，回场再补回去。
        if (FeedHost.Content is FeaturedFeedPage feed)
        {
            feed.SaveScrollNow();
        }
    }

    private void SelectCategorySilently(int index)
    {
        if (index < 0 || index >= CategoryBar.Items.Count)
        {
            return;
        }

        _suppressCategory = true;
        try
        {
            CategoryBar.SelectedItem = CategoryBar.Items[index];
        }
        finally
        {
            _suppressCategory = false;
        }

        BringSelectedCategoryIntoView();
    }

    private void OnCategoryChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_suppressCategory || !_ready
            || sender.SelectedItem is not SelectorBarItem item || item.Tag is not string tag)
        {
            return;
        }

        int index = sender.Items.IndexOf(item);
        if (index < 0 || index == _selectedIndex)
        {
            return;
        }

        FeaturedCategory? category = ViewModel.Categories.FirstOrDefault(c => c.Tag == tag);
        if (category is null)
        {
            return;
        }

        _prefetchTimer.Stop();
        _prefetchWanted = null;
        NavigateTo(index, animate: true);
        BringSelectedCategoryIntoView();
    }

    /// <summary>
    /// 换内容页。同一分类也能重开（登录态刷新/换号重铺走这条路，不带转场）。
    /// 旧页在 OnNavigatedFrom 里回写自己的滚动位置；新页拿到的初始位置就是那一刻存下的值。
    /// </summary>
    private void NavigateTo(int index, bool animate)
    {
        if (index < 0 || index >= ViewModel.Categories.Count)
        {
            return;
        }

        FeaturedCategory category = ViewModel.Categories[index];
        double offset = _scrollOffsets.TryGetValue(category.Tag, out double saved) ? saved : 0;
        var args = new FeaturedFeedArgs(category, ViewModel.Epoch, OpenVideo, SaveScroll, offset, this);

        NavigationTransitionInfo transition = animate
            ? new SlideNavigationTransitionInfo
            {
                Effect = index > _selectedIndex
                    ? SlideNavigationTransitionEffect.FromRight
                    : SlideNavigationTransitionEffect.FromLeft,
            }
            : new SuppressNavigationTransitionInfo();

        _selectedIndex = index;
        FeedHost.Navigate(typeof(FeaturedFeedPage), args, transition);
        FeedHost.BackStack.Clear();
    }

    private void SaveScroll(string tag, double offset) => _scrollOffsets[tag] = offset;

    /// <summary>刷新钮：内容页在就让它重取当前分类第一页，不在就按当前分类重开一页。</summary>
    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (FeedHost.Content is FeaturedFeedPage page)
        {
            await page.RefreshAsync();
        }
        else
        {
            NavigateTo(_selectedIndex < 0 ? 0 : _selectedIndex, animate: false);
        }
    }

    /// <summary>进播放页：内容页在子 Frame 里拿不到主窗口那枚 Frame，由外壳代劳。
    /// 上下文用内容页自己那份 Rows（转场里 ViewModel.Items 可能已经是新分类的）。</summary>
    private void OpenVideo(FeaturedRow row, IReadOnlyList<FeaturedRow> rows)
    {
        if (Frame is null)
        {
            return;
        }

        List<SharedVideoRef> context = rows
            .Where(r => r.Id.Length > 0)
            .Select(r => new SharedVideoRef(r.Id, null))
            .ToList();
        Frame.Navigate(typeof(SharedVideoPage), new SharedVideoArgs(VideoEntry.From(row.Card), null, context));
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
    /// 分类条窄窗口会溢出（SelectorBar 自己不会重排）：两枚滚动钮只在真放不下时出现，
    /// 滚到哪头就禁用哪头。判溢出时把钮本身占的宽加回去 —— 否则钮一出现，视口变窄，
    /// 明明够宽也会一直留着钮。
    /// </summary>
    private void UpdateCategoryScrollButtons()
    {
        double buttonSpace =
            (CategoryScrollBack.Visibility == Visibility.Visible ? 36 : 0)
            + (CategoryScrollForward.Visibility == Visibility.Visible ? 36 : 0);

        if (CategoryScroll.ExtentWidth <= CategoryScroll.ViewportWidth + buttonSpace + 0.5)
        {
            CategoryScrollBack.Visibility = Visibility.Collapsed;
            CategoryScrollForward.Visibility = Visibility.Collapsed;
            return;
        }

        CategoryScrollBack.Visibility = Visibility.Visible;
        CategoryScrollForward.Visibility = Visibility.Visible;

        double max = CategoryScroll.ScrollableWidth;
        CategoryScrollBack.IsEnabled = CategoryScroll.HorizontalOffset > 0.5;
        CategoryScrollForward.IsEnabled = CategoryScroll.HorizontalOffset < max - 0.5;
    }

    private void OnCategoryScrollChanged(object sender, ScrollViewerViewChangedEventArgs e) =>
        UpdateCategoryScrollButtons();

    private void OnCategoryScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateCategoryScrollButtons();

        // 窗口一变，选中的那枚可能被裁到视口外：拉回来（已经完整可见时 StartBringIntoView 不动）。
        // 这一发不用动画，连续拖窗口尺寸时不跟着一跳一跳。
        BringSelectedCategoryIntoView(animate: false);
    }

    private void OnCategoryScrollBack(object sender, RoutedEventArgs e) =>
        ScrollCategoryBy(-CategoryScroll.ViewportWidth * 0.66);

    private void OnCategoryScrollForward(object sender, RoutedEventArgs e) =>
        ScrollCategoryBy(CategoryScroll.ViewportWidth * 0.66);

    /// <summary>分类条上的滚轮横着滚（一格 = delta 像素，与舞台页换台同一口径）；滚不动就不吃事件。</summary>
    private void OnCategoryWheel(object sender, PointerRoutedEventArgs e)
    {
        if (CategoryScroll.ScrollableWidth <= 0.5)
        {
            return;
        }

        int delta = e.GetCurrentPoint(CategoryScroll).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        ScrollCategoryBy(-delta);
        e.Handled = true;
    }

    private void ScrollCategoryBy(double pixels)
    {
        double target = Math.Clamp(CategoryScroll.HorizontalOffset + pixels, 0, CategoryScroll.ScrollableWidth);
        CategoryScroll.ChangeView(target, null, null, disableAnimation: false);
    }

    /// <summary>键盘换分类或换号重铺到别处时，把选中那枚滚回可见区。</summary>
    private void BringSelectedCategoryIntoView(bool animate = true)
    {
        if (CategoryBar.SelectedItem is UIElement item)
        {
            item.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = animate });
        }
    }
}
