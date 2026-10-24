using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>壳页给二级页的分类参数。</summary>
public sealed record LiveFeedArgs(LiveSection Section);

/// <summary>
/// 直播首页的二级内容页（一个分类一份账）。页面本身可能被缓存复用，也可能每次重建；
/// 行、分页指针、状态文案与滚动位置都在 <see cref="LiveSectionState"/> 上，换页不丢。
/// </summary>
public sealed partial class LiveFeedPage : Page, INotifyPropertyChanged
{
    private const double LoadMoreThreshold = 320;

    private LiveSectionState _state = LiveViewModel.Shared.Current;
    private Storyboard? _skeletonPulse;
    private bool _skeletonActive;
    private bool _loaded;

    public LiveFeedPage()
    {
        InitializeComponent();

        // 开关在 MVVM 上：壳页改策略后重建子 Frame，新页面按新的 NavigationCacheMode 落地
        NavigationCacheMode = LiveViewModel.Shared.SectionCacheMode;
        _state.PropertyChanged += OnStateChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public LiveSectionState State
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

    /// <summary>骨架屏的 8 个占位格子（模板不读内容，只用来撑出格子）。</summary>
    public ObservableCollection<int> SkeletonSlots { get; } = [0, 1, 2, 3, 4, 5, 6, 7];

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not LiveFeedArgs args)
        {
            return;
        }

        State = LiveViewModel.Shared.StateOf(args.Section);
        LiveViewModel.Shared.Select(args.Section);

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
        StopSkeletonPulse();
        base.OnNavigatedFrom(e);
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        UpdateSkeleton();
        RestoreScrollSoon();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        SaveScroll();
        StopSkeletonPulse();
    }

    /// <summary>壳页那颗刷新按钮：重取当前分类第一页并回到顶端。</summary>
    public async Task RefreshAsync()
    {
        await State.LoadAsync(refresh: true);
        FeedScroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void OnStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LiveSectionState.SkeletonVisibility))
        {
            UpdateSkeleton();
        }
    }

    /// <summary>
    /// 骨架屏的开合由代码摆（与精选页同一写法）：等第一页的那段空窗摆着，Rows 一到整层收掉。
    /// 心跳只在页面真挂上视觉树之后起——没挂上时 Begin 的 Storyboard 不会跑，白转一圈。
    /// </summary>
    private void UpdateSkeleton()
    {
        bool show = State.SkeletonVisibility == Visibility.Visible;
        SkeletonRepeater.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        if (show && _loaded)
        {
            if (!_skeletonActive)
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

    private async void OnRetryClick(object sender, RoutedEventArgs e)
    {
        await State.LoadAsync(refresh: true);
        FeedScroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void OnCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LiveRoomRow row })
        {
            return;
        }

        // 观看页归壳页开到主 ContentFrame 上：开在子 Frame 里的话顶栏的返回键不会亮
        LiveViewModel.Shared.RequestOpenRoom(row.Room);
    }

    private void Raise([CallerMemberName] string name = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
