using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WinDouYin.Controls;
using WinDouYin.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace WinDouYin.Views;

/// <summary>
/// 精选页（官方 <c>/jingxuan</c> 的形态，见 FeaturedPage.xaml 顶部注释）。
/// 页面只做三件事：灌 17 枚分类、按内容宽切大卡/统一网格、把悬停预览与大卡预览挂到该挂的封面格上。
/// 取数、分页、分类切换全在 <see cref="FeaturedViewModel"/>。
/// </summary>
public sealed partial class FeaturedPage : Page
{
    private readonly FeaturedPreviewControl _heroPreview = new() { IsHitTestVisible = false };
    private bool _suppressCategory;
    private bool _started;
    private bool _switching;
    private bool _lastLoggedIn;
    private int _autoFill;

    public FeaturedPage()
    {
        InitializeComponent();
        foreach (FeaturedCategory category in ViewModel.Categories)
        {
            CategoryBar.Items.Add(new SelectorBarItem { Text = category.Label, Tag = category.Tag });
        }

        Loaded += OnPageLoaded;
        SizeChanged += OnPageSizeChanged;
        ViewModel.ItemsChanged += OnItemsChanged;
    }

    public FeaturedViewModel ViewModel { get; } = new();

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        bool loggedIn = FeedService.Feed.IsLoggedIn;
        if (!_started)
        {
            _started = true;
            _lastLoggedIn = loggedIn;
            SelectCategorySilently(0);
            await ViewModel.RefreshAsync(ViewModel.Categories[0]);
            return;
        }

        // 上次进来还没登录、这次登录了：首屏那句"登录后才会出现精选内容"要自己让位
        if (loggedIn && !_lastLoggedIn && ViewModel.Current is { } current)
        {
            _lastLoggedIn = true;
            await ViewModel.RefreshAsync(current);
            return;
        }

        _lastLoggedIn = loggedIn;

        // 页面在 Frame 里缓存：回来时只把大卡预览重新挂上，不重取
        AttachHeroPlayer();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        HideHoverPreview();
        DetachHeroPlayer();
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

        HideHoverPreview();
        DetachHeroPlayer();
        _autoFill = 0;
        FeedScroll.ChangeView(null, 0, null, true);
        _switching = true;
        try
        {
            await ViewModel.RefreshAsync(category);
        }
        finally
        {
            _switching = false;
        }
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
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
            MaybeFillViewport();
        });
    }

    private void OnElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Index == 0)
        {
            DispatcherQueue.TryEnqueue(AttachHeroPlayer);
        }
    }

    /// <summary>大卡预览：把共享的预览控件塞进首卡的 HeroMediaHost（封面之上、文字之下），只此一枚。</summary>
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

        string play = ViewModel.Items[0].Play;
        if (play.Length > 0 && !string.Equals(_heroPreview.Source, play, StringComparison.Ordinal))
        {
            _heroPreview.Source = play;
        }
    }

    private void DetachHeroPlayer()
    {
        _heroPreview.Source = string.Empty;
        if (_heroPreview.Parent is Panel parent)
        {
            parent.Children.Remove(_heroPreview);
        }
    }

    private void OnFeedScrollChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        HideHoverPreview();
        if (_switching || sender is not ScrollViewer viewer)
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
        if (sender is not FrameworkElement root || root.DataContext is not FeaturedRow row || row.IsHero)
        {
            return;
        }

        row.Hovered = true;
        if (row.Play.Length == 0 || FindByName(root, "CoverBox") is not FrameworkElement cover)
        {
            return;
        }

        Rect bounds = cover.TransformToVisual(PreviewHost)
            .TransformBounds(new Rect(0, 0, cover.ActualWidth, cover.ActualHeight));
        if (bounds.Width < 40 || bounds.Y < 0 || bounds.Y + bounds.Height > PreviewHost.ActualHeight + 0.5)
        {
            return;   // 卡片露不全就不画预览，免得盖到页签条或页外
        }

        HoverPreview.Width = bounds.Width;
        HoverPreview.Height = bounds.Height;
        HoverPreview.Margin = new Thickness(bounds.X, bounds.Y, 0, 0);
        HoverPreview.Visibility = Visibility.Visible;
        if (!string.Equals(HoverPreview.Source, row.Play, StringComparison.Ordinal))
        {
            HoverPreview.Source = row.Play;
        }
    }

    private void OnCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement root && root.DataContext is FeaturedRow row)
        {
            row.Hovered = false;
        }

        HideHoverPreview();
    }

    private void OnMoreFlyoutOpening(object? sender, object e)
    {
        if (sender is MenuFlyout { Target: FrameworkElement { DataContext: FeaturedRow row } })
        {
            row.MenuOpen = true;
        }
    }

    private void OnMoreFlyoutClosed(object? sender, object e)
    {
        if (sender is MenuFlyout { Target: FrameworkElement { DataContext: FeaturedRow row } })
        {
            row.MenuOpen = false;
        }
    }

    private void HideHoverPreview()
    {
        HoverPreview.Source = string.Empty;
        HoverPreview.Visibility = Visibility.Collapsed;
    }

    private void OnCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || id.Length == 0)
        {
            return;
        }

        FeaturedRow? row = ViewModel.Items.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
        if (row is null || Frame is null)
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
