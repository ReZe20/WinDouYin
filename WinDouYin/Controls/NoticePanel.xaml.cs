using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinDouYin.Contracts;
using WinDouYin.ViewModels;

namespace WinDouYin.Controls;

/// <summary>
/// 通知面板（头像菜单「通知」打开的那一面）。分页与未读的账全在 <see cref="NoticesViewModel"/>：
/// 首开铺三页由 ShowCategoryAsync 做；这里只接三件事——分类下拉、列表滚到近底续页、行点击。
/// 导航归宿主窗口（它拿得到 ContentFrame），这里只报事件。
/// </summary>
public sealed partial class NoticePanel : UserControl
{
    /// <summary>离底这么多像素就续一页：别等真见底，滚到底的人才不用停一下等新行。</summary>
    private const double LoadMoreThreshold = 160;

    private bool _syncingCategory;
    private ScrollViewer? _listScroll;

    public SettingsViewModel ViewModel { get; } = ((App)Application.Current).ViewModel;

    private NoticesViewModel Notices => ViewModel.NoticesVM;

    /// <summary>
    /// 某条通知点进了作品：宿主导航到视频页。整行交出去而不是只给 id——
    /// @我的那一族要拿评论 id/正文/作者把对应评论摆进评论区。
    /// </summary>
    public event Action<NoticeRow>? VideoRequested;

    /// <summary>点了没有作品的通知：宿主导航到他的主页。</summary>
    public event Action<string, string>? UserRequested;

    /// <summary>未登录时面板里的「立即登录」。</summary>
    public event Action? LoginRequested;

    public NoticePanel()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    /// <summary>宿主每次开面板调一发：先把下拉对齐当前分类，再重新取该分类（官网开面板这一发顺便标已读）。</summary>
    public async Task OpenAsync()
    {
        SyncCategorySelection();
        ArmScrollHook();
        await Notices.ShowCategoryAsync(Notices.CurrentCategory);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        SyncCategorySelection();
        ArmScrollHook();
    }

    /// <summary>
    /// ListView 的模板要到第一次排版才落地，内层 ScrollViewer 那时可能还没有；弹层一开一关也可能换掉它。
    /// 每次开面板都重新挂一次找它的探子，找到即摘。
    /// </summary>
    private void ArmScrollHook()
    {
        LayoutUpdated -= OnLayoutUpdatedHook;
        LayoutUpdated += OnLayoutUpdatedHook;
        FindListScroll();
    }

    private void SyncCategorySelection()
    {
        if (CategoryBox.Items.Count != NoticesViewModel.Categories.Count)
        {
            return;
        }

        int index = 0;
        for (int i = 0; i < NoticesViewModel.Categories.Count; i++)
        {
            if (NoticesViewModel.Categories[i].Group == Notices.CurrentCategory.Group)
            {
                index = i;
                break;
            }
        }

        if (CategoryBox.SelectedIndex == index)
        {
            return;
        }

        _syncingCategory = true;
        CategoryBox.SelectedIndex = index;
        _syncingCategory = false;
    }

    private async void OnCategoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCategory || CategoryBox.SelectedIndex < 0)
        {
            return;
        }

        await Notices.ShowCategoryAsync(NoticesViewModel.Categories[CategoryBox.SelectedIndex]);
    }

    private void OnLayoutUpdatedHook(object? sender, object e)
    {
        if (FindListScroll() is not null)
        {
            LayoutUpdated -= OnLayoutUpdatedHook;
        }
    }

    private ScrollViewer? FindListScroll()
    {
        ScrollViewer? viewer = FindScrollViewer(NoticeList);
        if (viewer is null || ReferenceEquals(viewer, _listScroll))
        {
            return viewer;
        }

        if (_listScroll is not null)
        {
            _listScroll.ViewChanged -= OnListScrolled;
        }

        _listScroll = viewer;
        _listScroll.ViewChanged += OnListScrolled;
        return viewer;
    }

    private void OnListScrolled(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_listScroll is null || !Notices.HasMore || Notices.IsLoading)
        {
            return;
        }

        if (_listScroll.ScrollableHeight - _listScroll.VerticalOffset > LoadMoreThreshold)
        {
            return;
        }

        // LoadMoreAsync 自己按 _loading 去重：滚动过程中这一发连响几次也只取一页。
        _ = Notices.LoadMoreAsync();
    }

    private void OnNoticeClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not NoticeRow row)
        {
            return;
        }

        if (row.Source.AwemeId.Length > 0)
        {
            VideoRequested?.Invoke(row);
            return;
        }

        if (row.Source.User.SecUid.Length > 0)
        {
            UserRequested?.Invoke(row.Source.User.SecUid, row.Source.User.Nickname);
        }
    }

    private async void OnFollowClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not NoticeRow row)
        {
            return;
        }

        NoticeUser user = row.Source.User;
        try
        {
            (bool ok, _) = await Douyin.Feed.FollowUserAsync(user.Uid, user.SecUid, follow: true, CancellationToken.None);
            if (ok)
            {
                row.MarkFollowed();
            }
        }
        catch (Exception ex)
        {
            App.Log("notice: 回关失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private void OnLoginClick(object sender, RoutedEventArgs e) => LoginRequested?.Invoke();

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer viewer)
            {
                return viewer;
            }

            ScrollViewer? nested = FindScrollViewer(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
