using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using WinDouYin.Contracts;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 直播页外壳（见 XAML 顶部说明）：
/// · SelectorBar 选官方 9 个一级分类，子 Frame 换二级页，方向转场与精选页同一口径；
/// · 取数/分页/滚动账都在 LiveViewModel 的分类账上，壳与二级页都不持有数据；
/// · 点卡由这里把 LiveRoomPage 开到主 ContentFrame，顶栏返回键才会亮；
/// · CacheShellPage / CacheSectionPages 是 MVVM 暴露的缓存开关，改变时重建子 Frame。
/// </summary>
public sealed partial class LivePage : Page
{
    private Frame _sectionHost;
    private bool _building;
    private int _selectedIndex = -1;

    public LivePage()
    {
        InitializeComponent();
        _sectionHost = SectionHost;

        // 壳页自己是否进主 Frame 的缓存由 MVVM 开关决定（默认 Required）
        NavigationCacheMode = ViewModel.ShellCacheMode;
        BuildSections();
    }

    public LiveViewModel ViewModel => LiveViewModel.Shared;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        SyncSelected();
        EnsureContent();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        // 壳页在缓存里来回挂载：事件订阅做幂等
        ViewModel.RoomOpenRequested -= OnRoomOpenRequested;
        ViewModel.RoomOpenRequested += OnRoomOpenRequested;
        ViewModel.CachePolicyChanged -= OnCachePolicyChanged;
        ViewModel.CachePolicyChanged += OnCachePolicyChanged;

        SyncSelected();
        EnsureContent();
        UpdateSectionScrollButtons();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.RoomOpenRequested -= OnRoomOpenRequested;
        ViewModel.CachePolicyChanged -= OnCachePolicyChanged;
    }

    private void BuildSections()
    {
        _building = true;
        try
        {
            SectionBar.Items.Clear();
            foreach (LiveSection section in ViewModel.Sections)
            {
                SectionBar.Items.Add(new SelectorBarItem
                {
                    Text = section.DisplayName,
                    Tag = section.Tag,
                });
            }

            SyncSelected();
        }
        finally
        {
            _building = false;
        }
    }

    private void SyncSelected()
    {
        SelectorBarItem? item = null;
        foreach (SelectorBarItem candidate in SectionBar.Items)
        {
            if (candidate.Tag is string tag && string.Equals(tag, ViewModel.SelectedTag, StringComparison.Ordinal))
            {
                item = candidate;
                break;
            }
        }

        if (item is null)
        {
            return;
        }

        _building = true;
        try
        {
            SectionBar.SelectedItem = item;
        }
        finally
        {
            _building = false;
        }

        BringSelectedSectionIntoView();
    }

    /// <summary>首次进场/缓存回场：子 Frame 没有内容就把当前分类铺上去（不带转场）。</summary>
    private void EnsureContent()
    {
        if (_sectionHost.Content is not null)
        {
            return;
        }

        LiveSection section = ViewModel.Find(ViewModel.SelectedTag);
        ViewModel.Select(section);
        NavigateSection(section, animate: false, direction: 1);
    }

    private void OnSectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_building
            || sender.SelectedItem is not SelectorBarItem item
            || item.Tag is not string tag)
        {
            return;
        }

        LiveSection section = ViewModel.Find(tag);
        int index = IndexOf(section);
        if (index < 0 || index == _selectedIndex)
        {
            return;
        }

        if (_sectionHost.Content is LiveFeedPage current
            && string.Equals(current.State.Section.Tag, section.Tag, StringComparison.Ordinal))
        {
            ViewModel.Select(section);
            return;
        }

        // 与精选页同一口径：点页签一律走滑动转场，往右翻 FromRight、往左翻 FromLeft；
        // 首屏/换号重铺才用 Suppress（见 EnsureContent / OnCachePolicyChanged）。
        int direction = index > _selectedIndex ? 1 : -1;
        ViewModel.Select(section);
        NavigateSection(section, animate: true, direction);
        BringSelectedSectionIntoView();
        UpdateSectionScrollButtons();
    }

    private int IndexOf(LiveSection section)
    {
        for (int i = 0; i < ViewModel.Sections.Count; i++)
        {
            if (ReferenceEquals(ViewModel.Sections[i], section))
            {
                return i;
            }
        }

        return 0;
    }

    private void NavigateSection(LiveSection section, bool animate, int direction)
    {
        NavigationTransitionInfo transition = animate
            ? new SlideNavigationTransitionInfo
            {
                Effect = direction >= 0
                    ? SlideNavigationTransitionEffect.FromRight
                    : SlideNavigationTransitionEffect.FromLeft,
            }
            : new SuppressNavigationTransitionInfo();

        _selectedIndex = IndexOf(section);
        _sectionHost.Navigate(typeof(LiveFeedPage), new LiveFeedArgs(section), transition);
        _sectionHost.BackStack.Clear();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (_sectionHost.Content is LiveFeedPage page)
        {
            await page.RefreshAsync();
        }
        else
        {
            EnsureContent();
        }
    }

    /// <summary>点卡：把观看页开到主 ContentFrame 上（子 Frame 里返回键不归顶栏）。</summary>
    private void OnRoomOpenRequested(object? sender, LiveRoom room) =>
        Frame?.Navigate(typeof(LiveRoomPage), new LiveRoomPageArgs(room));

    /// <summary>
    /// 缓存策略变了：壳页自己的 NavigationCacheMode 当场重设；子 Frame 整枚重建，
    /// 这样新的二级页拿到的才是改过之后的口径（旧 Frame 里 Required 缓存的页面不会跟着改）。
    /// </summary>
    private void OnCachePolicyChanged(object? sender, EventArgs e)
    {
        NavigationCacheMode = ViewModel.ShellCacheMode;

        LiveSection section = ViewModel.Find(ViewModel.SelectedTag);
        var host = new Frame();
        SectionHostContainer.Children.Clear();
        SectionHostContainer.Children.Add(host);
        _sectionHost = host;

        ViewModel.Select(section);
        NavigateSection(section, animate: false, direction: 1);
    }

    /// <summary>
    /// 分类条窄窗口会溢出（SelectorBar 自己不会重排）：两枚滚动钮只在真放不下时出现，
    /// 滚到哪头就禁用哪头。判溢出时把钮本身占的宽加回去 —— 否则钮一出现，视口变窄，
    /// 明明够宽也会一直留着钮。
    /// </summary>
    private void UpdateSectionScrollButtons()
    {
        double buttonSpace =
            (SectionScrollBack.Visibility == Visibility.Visible ? 36 : 0)
            + (SectionScrollForward.Visibility == Visibility.Visible ? 36 : 0);

        if (SectionScroll.ExtentWidth <= SectionScroll.ViewportWidth + buttonSpace + 0.5)
        {
            SectionScrollBack.Visibility = Visibility.Collapsed;
            SectionScrollForward.Visibility = Visibility.Collapsed;
            return;
        }

        SectionScrollBack.Visibility = Visibility.Visible;
        SectionScrollForward.Visibility = Visibility.Visible;

        double max = SectionScroll.ScrollableWidth;
        SectionScrollBack.IsEnabled = SectionScroll.HorizontalOffset > 0.5;
        SectionScrollForward.IsEnabled = SectionScroll.HorizontalOffset < max - 0.5;
    }

    private void OnSectionScrollChanged(object sender, ScrollViewerViewChangedEventArgs e) =>
        UpdateSectionScrollButtons();

    private void OnSectionScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateSectionScrollButtons();

        // 窗口一变，选中的那枚可能被裁到视口外：拉回来（已经完整可见时 StartBringIntoView 不动）。
        // 这一发不用动画，连续拖窗口尺寸时不跟着一跳一跳。
        BringSelectedSectionIntoView(animate: false);
    }

    private void OnSectionScrollBack(object sender, RoutedEventArgs e) =>
        ScrollSectionsBy(-SectionScroll.ViewportWidth * 0.66);

    private void OnSectionScrollForward(object sender, RoutedEventArgs e) =>
        ScrollSectionsBy(SectionScroll.ViewportWidth * 0.66);

    /// <summary>分类条上的滚轮横着滚（一格 = delta 像素，与精选页同一口径）；滚不动就不吃事件。</summary>
    private void OnSectionWheel(object sender, PointerRoutedEventArgs e)
    {
        if (SectionScroll.ScrollableWidth <= 0.5)
        {
            return;
        }

        int delta = e.GetCurrentPoint(SectionScroll).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        ScrollSectionsBy(-delta);
        e.Handled = true;
    }

    private void ScrollSectionsBy(double pixels)
    {
        double target = Math.Clamp(SectionScroll.HorizontalOffset + pixels, 0, SectionScroll.ScrollableWidth);
        SectionScroll.ChangeView(target, null, null, disableAnimation: false);
    }

    /// <summary>键盘换分类或换号重铺到别处时，把选中那枚滚回可见区。</summary>
    private void BringSelectedSectionIntoView(bool animate = true)
    {
        if (SectionBar.SelectedItem is UIElement item)
        {
            item.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = animate });
        }
    }
}
