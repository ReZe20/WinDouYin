using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

public sealed partial class FollowingPage : Page
{
    private bool _ready;

    public FollowingViewModel ViewModel { get; } = new();

    public FollowingPage()
    {
        InitializeComponent();
        DataContext = this;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ready = true;
        await ViewModel.LoadAsync(ViewModel.IsFollowing);
    }

    private async void OnModeBarSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_ready)
        {
            return;
        }

        await ViewModel.LoadAsync(!ReferenceEquals(sender.SelectedItem, FollowerItem));
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) =>
        await ViewModel.LoadAsync(ViewModel.IsFollowing, force: true);

    private async void OnLoadMoreClick(object sender, RoutedEventArgs e) =>
        await ViewModel.LoadMoreAsync();

    private async void OnUserSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (UserList.SelectedItem is RelationUserRow row)
        {
            await ViewModel.SelectUserAsync(row);
        }
    }

    private async void OnMorePostsClick(object sender, RoutedEventArgs e) =>
        await ViewModel.LoadMorePostsAsync();
}
