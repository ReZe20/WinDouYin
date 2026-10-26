using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using WinDouYin.Contracts;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 短剧页外壳：顶格 21 枚分类的 SelectorBar + 分类内容 Frame，写法照 <see cref="FeaturedPage"/>。
/// 一个分类一页（<see cref="SeriesFeedPage"/>），切分类按索引方向走 <see cref="SlideNavigationTransitionInfo"/>，
/// 首屏与登录态翻转不带动画。取数、翻页、分类账都在 <see cref="SeriesViewModel"/>，
/// 页面只是账面的一面镜像——换分类把页面重建了也不丢滚动与已翻到的那些剧。
///
/// 点卡这一发由壳页代劳（与精选页把 OpenVideo 交给内容页不同，这里改走账面上的事件）：
/// 播放页要开在**主** Frame 上，子 Frame 里那颗返回键不归顶栏。开之前要先换一次逐集列表
/// （<c>series/aweme</c>），因为列表回包只给了第一集的 id，「上下文」得由逐集那一发凑出来——
/// 这样视频页里上下滚就是第 1 集→第 2 集，而不是退回短剧页。
/// </summary>
public sealed partial class SeriesPage : Page
{
    /// <summary>逐集那一发取几集当上下文。实测一页 20 集约 1.9MB；<c>count=100</c> 能一次拿全集（68 集 / 1.9MB→6MB 上下），
    /// 点一下卡等好几秒不值当，所以照合集那条口径只给首页 20 集，翻到第 20 集就到底。</summary>
    private const int EpisodeContextCount = 20;

    private readonly DispatcherQueueTimer _prefetchTimer;

    private SeriesCategory? _prefetchWanted;
    private bool _suppressCategory;
    private bool _ready;
    private bool _lastLoggedIn;
    private bool _opening;
    private int _selectedIndex = -1;

    public SeriesPage()
    {
        InitializeComponent();

        _prefetchTimer = DispatcherQueue.CreateTimer();
        _prefetchTimer.Interval = TimeSpan.FromMilliseconds(320);
        _prefetchTimer.IsRepeating = false;
        _prefetchTimer.Tick += OnPrefetchTimerTick;

        foreach (SeriesCategory category in ViewModel.Categories)
        {
            var item = new SelectorBarItem { Text = category.Label, Tag = category.Tag };
            item.PointerEntered += (_, _) => SchedulePrefetch(category);
            item.PointerExited += (_, _) => CancelPrefetch(category);
            item.GotFocus += (_, _) => _ = ViewModel.StateOf(category).PrefetchAsync();
            CategoryBar.Items.Add(item);
        }

        ViewModel.OpenRequested += OnOpenRequested;
        SelectCategorySilently(0);
        Loaded += OnPageLoaded;
    }

    public SeriesViewModel ViewModel => SeriesViewModel.Shared;

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        if (FeedHost.Content is SeriesFeedPage feed)
        {
            feed.SaveScrollNow();
        }
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        UpdateCategoryScrollButtons();
        bool loggedIn = Douyin.Feed.IsLoggedIn;

        // 首次进场：只负责把首屏那一页打开（账可能还空着，进去自己会取第一页）。
        if (!_ready)
        {
            _ready = true;
            _lastLoggedIn = loggedIn;
            SelectCategorySilently(0);
            NavigateTo(0, animate: false);
            return;
        }

        // 上次进来没登录、这次登录了：同一分类重开一页（预览与逐集那两发要认登录态）。
        if (loggedIn != _lastLoggedIn)
        {
            _lastLoggedIn = loggedIn;
            NavigateTo(_selectedIndex < 0 ? 0 : _selectedIndex, animate: false);
            return;
        }

        // 壳页在 Frame 里缓存：回来时子 Frame 里那一页还活着，不重建；滚动位置顺手对一次。
        if (FeedHost.Content is null)
        {
            NavigateTo(_selectedIndex < 0 ? 0 : _selectedIndex, animate: false);
            return;
        }

        if (FeedHost.Content is SeriesFeedPage feed)
        {
            feed.RestoreScrollFrom(ViewModel.Current.ScrollOffset);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _prefetchTimer.Stop();
        _prefetchWanted = null;

        // 子 Frame 不跟着主 Frame 导航，内容页的 OnNavigatedFrom 不会来：离开这一页时收一下滚动。
        if (FeedHost.Content is SeriesFeedPage feed)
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

        SeriesCategory category = ViewModel.Categories[index];
        _prefetchTimer.Stop();
        _prefetchWanted = null;
        NavigateTo(index, animate: true);
        BringSelectedCategoryIntoView();
    }

    /// <summary>
    /// 换内容页。同一分类也能重开（登录态翻转就走强开一发这条路，不带转场）。
    /// 旧页在 <see cref="SeriesFeedPage.OnNavigatedFrom"/> 里把滚动位置写回自己那本账。
    /// </summary>
    private void NavigateTo(int index, bool animate)
    {
        if (index < 0 || index >= ViewModel.Categories.Count)
        {
            return;
        }

        NavigationTransitionInfo transition = animate
            ? new SlideNavigationTransitionInfo
            {
                Effect = index > _selectedIndex
                    ? SlideNavigationTransitionEffect.FromRight
                    : SlideNavigationTransitionEffect.FromLeft,
            }
            : new SuppressNavigationTransitionInfo();

        _selectedIndex = index;
        FeedHost.Navigate(typeof(SeriesFeedPage), new SeriesFeedArgs(ViewModel.Categories[index]), transition);
        FeedHost.BackStack.Clear();
    }

    /// <summary>刷新钮：内容页在就让它重取当前分类第一页，不在就按当前分类重开一页。</summary>
    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (FeedHost.Content is SeriesFeedPage page)
        {
            await page.RefreshAsync();
        }
        else
        {
            NavigateTo(_selectedIndex < 0 ? 0 : _selectedIndex, animate: false);
        }
    }

    /// <summary>
    /// 内容页点了某张卡：先换逐集，再把那一集交给现成的视频标准页（<see cref="SharedVideoPage"/>）。
    /// 短剧**不再另做播放页**——正片就是普通 aweme，标准页的进度/点赞/评论全都用得的上。
    /// </summary>
    private async void OnOpenRequested(object? sender, SeriesRow row)
    {
        if (Frame is null || _opening)
        {
            return;
        }

        _opening = true;
        ViewModel.IsOpening = true;
        SeriesCategoryState state = ViewModel.StateOf(row.Category);
        state.Tip(Strings.Get("Series_Opening"));
        try
        {
            PlayletEpisodePage page = await Task.Run(() => Douyin.Feed.PlayletEpisodesAsync(
                row.SeriesId, 0, EpisodeContextCount, CancellationToken.None));

            if (page.Items.Count == 0)
            {
                state.Tip(Strings.Get("Series_OpenEmpty"));
                return;
            }

            // 列表带来的那个 aweme_id 就是第一集（实测逐字相同）；对不上就退回首集，别开个空白页。
            PlayletEpisode entry = page.Items
                .FirstOrDefault(x => string.Equals(x.Card.Id, row.AwemeId, StringComparison.Ordinal))
                ?? page.Items[0];

            List<SharedVideoRef> context = page.Items
                .Where(static x => x.Card.Id.Length > 0)
                .Select(static x => new SharedVideoRef(x.Card.Id, null))
                .ToList();

            if (!Frame.Navigate(typeof(SharedVideoPage),
                    new SharedVideoArgs(VideoEntry.From(entry.Card), null, context)))
            {
                state.Tip(Strings.Get("Series_OpenFailed"));
                MfLog.Write("app: 短剧点开后导航失败 " + row.SeriesId);
            }
        }
        catch (Exception ex)
        {
            state.Tip(Strings.Get("Series_OpenFailed") + "：" + ex.Message);
            MfLog.Write("app: 短剧打开失败 " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            _opening = false;
            ViewModel.IsOpening = false;
            state.Tip(string.Empty);
        }
    }

    private void SchedulePrefetch(SeriesCategory category)
    {
        if (ReferenceEquals(category, ViewModel.Current.Category))
        {
            return;
        }

        _prefetchWanted = category;
        _prefetchTimer.Stop();
        _prefetchTimer.Start();
    }

    private void CancelPrefetch(SeriesCategory category)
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
        SeriesCategory? category = _prefetchWanted;
        _prefetchWanted = null;
        if (category is not null)
        {
            _ = ViewModel.StateOf(category).PrefetchAsync();
        }
    }

    /// <summary>
    /// 分类条窄窗口会溢出（SelectorBar 自己不会重排）：两枚滚动钮只在真放不下时出现，
    /// 滚到哪头就禁用哪头。判溢出时把钮本身占的宽加回去——否则钮一出现视口变窄，永远都「放不下」。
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

        // 窗口一变，选中那枚可能被裁到视口外：拉回来（已经完整可见时 StartBringIntoView 不动）。
        BringSelectedCategoryIntoView(animate: false);
    }

    private void OnCategoryScrollBack(object sender, RoutedEventArgs e) =>
        ScrollCategoryBy(-CategoryScroll.ViewportWidth * 0.66);

    private void OnCategoryScrollForward(object sender, RoutedEventArgs e) =>
        ScrollCategoryBy(CategoryScroll.ViewportWidth * 0.66);

    /// <summary>分类条上的滚轮横着滚（一格 = delta 像素，与精选页同一口径）；滚不动就不吃事件。</summary>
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

    private void BringSelectedCategoryIntoView(bool animate = true)
    {
        if (CategoryBar.SelectedItem is UIElement item)
        {
            item.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = animate });
        }
    }
}
