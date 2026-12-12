
using WinDouYin.Contracts;
using WinDouYin.Controls;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.Foundation;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 关注页的宿主：一枚 `CompactInline` 档的 SplitView 包住两页轮换的全屏视频舞台。
/// 舞台换台沿用推荐页那套（两页常驻、幕外预热、按滚轮方向对滑 250ms）；
/// 左栏走 SplitView.Pane：打开 208 整列表、收起只剩窄条（`FollowRailWidth`），都是挤压内容、不遮盖视频。
/// 层级上这枚 SplitView 在 VideoPage 之上、窗口那枚消息 SplitView 之内（消息面板仍压过整页）。
/// </summary>
public sealed partial class FollowingPage : Page
{
    private const int WheelNotch = 120;
    private const long WheelCooldownMs = 260;
    private const double CardGap = 12;
    private const double SwitchMilliseconds = 250;

    private int _wheelAccumulator;    private long _lastSwitchMs;
    private int _direction = 1;
    private bool _started;
    private bool _suspended;
    private bool _loadedOnce;
    private bool _lastLoggedIn;
    private Storyboard? _board;
    private ScrollViewer? _followScroll;
    private ScrollViewer? _railScroll;
    private VideoItem? _deferredItem;
    private int _deferredDirection = 1;
    private string _historyPrevId = string.Empty;
    private VideoPage _front;
    private VideoPage _back;

    // ===== 鼠标跟手拖拽换台（与推荐页同一套手感） =====
    private const double DragCommitRatio = 0.22;
    private const double DragFlickVelocity = 650;
    private const double EdgeDragRatio = 0.22;
    private const double DragSwitchMilliseconds = 170;
    private const double DragSnapBackMilliseconds = 190;

    private bool _isDragging;
    private int _dragDirection;
    private int _dragEdgeSign;
    private bool _suppressAdvance;
    private bool _endedWhileDragging;

    public FollowingPage()
    {
        InitializeComponent();
        _front = PageA;
        _back = PageB;
#if HAS_UNO
        // Skia 档的 Control.OnPointerWheelChanged 是空实现，重写永远不会被调，只能挂路由事件
        PointerWheelChanged += OnWheel;
        // 同 ForYouPage：Uno 不登记 <Grid.Clip> 里那枚具名几何，字段为 null，缺就自造一枚。
        HostClip ??= new RectangleGeometry();
#endif
        ParkBack(1);
        SetStageClip(false);

        UserList.ItemsSource = ViewModel.ListItems;
        RailList.ItemsSource = ViewModel.RailItems;

        Loaded += OnPageLoaded;
        ViewModel.PropertyChanged += OnViewModelChanged;
        Host.SizeChanged += (_, _) =>
        {
            if (_board is not null)
            {
                HostClip.Rect = new Rect(0, 0, Host.ActualWidth, Host.ActualHeight);
            }
            else
            {
                ParkBack(1);
            }
        };

        PageA.Ended += OnFrontEnded;
        PageB.Ended += OnFrontEnded;
        PageA.WheelRolled += OnFrontWheelRolled;
        PageB.WheelRolled += OnFrontWheelRolled;
        PageA.SwitchRequested += OnFrontSwitchRequested;
        PageB.SwitchRequested += OnFrontSwitchRequested;
        PageA.DragStarted += OnDragStarted;
        PageB.DragStarted += OnDragStarted;
        PageA.DragDelta += OnDragDelta;
        PageB.DragDelta += OnDragDelta;
        PageA.DragCompleted += OnDragCompleted;
        PageB.DragCompleted += OnDragCompleted;
        PageA.CommentsPaneChanged += OnCommentsPaneChanged;
        PageB.CommentsPaneChanged += OnCommentsPaneChanged;
        PageA.AuthorOpenRequested += (_, e) => UserProfilePage.Open(Frame, e.SecUid, e.Nickname);
        PageB.AuthorOpenRequested += (_, e) => UserProfilePage.Open(Frame, e.SecUid, e.Nickname);
        // 评论区里点头像/昵称：评论里的人没有「作者作品栏」，一律进主页（两页轮流上场，两边都挂）
        PageA.CommentUserOpenRequested += (_, e) => UserProfilePage.Open(Frame, e.SecUid, e.Nickname);
        PageB.CommentUserOpenRequested += (_, e) => UserProfilePage.Open(Frame, e.SecUid, e.Nickname);
        PageA.MusicOpenRequested += (_, e) => MusicDetailPage.Open(Frame, e.MusicId);
        PageB.MusicOpenRequested += (_, e) => MusicDetailPage.Open(Frame, e.MusicId);
        // 右侧「合集」页点了某一集：插进本页这本账再跳过去（不 push，面板留在原处）
        PageA.MixEpisodeSelected += (_, e) => PlayMixEpisode(e.Card);
        PageB.MixEpisodeSelected += (_, e) => PlayMixEpisode(e.Card);

        // 右缘那列播放列表刻度条：钉在本页上（不跟着两页滑），所以只有一枚，点一杠直接交给宿主。
        // 右侧「上下按钮」那一档：两枚箭头只报方向，换台仍走下面那条滚轮/键盘路径。
        Steps.DirectionRequested += OnPlaylistStepRequested;
        Playlist.MarkClicked += (_, index) =>
        {
            Playlist.CancelHover();
            JumpToPlaylistIndex(index);
        };

        // 悬停弹卡：刻度条问数据、报"该弹在哪一格"，卡自己摆自己播；两边互报落点/离开，收与不收由这一对接说定。
        Playlist.HoverStarted += (_, e) => GrowCard.Show(e.Info, e.CenterY);
        Playlist.HoverEnded += (_, _) => GrowCard.Hide();
        GrowCard.Landed += (_, _) => Playlist.HoldCard();
        GrowCard.Left += (_, _) => Playlist.CancelHover();

        // 清屏把舞台里的 chrome 收掉了，画在舞台之外这一列也得跟着收。只认前台那一页的：
        // 幕外页留的是它上一次上场时的旧档，拿它说话会把正在放的那一页的杠误放出来。
        PageA.ClearedChanged += (_, cleared) =>
        {
            if (ReferenceEquals(_front, PageA))
            {
                SyncEdgeChrome(cleared);
            }
        };
        PageB.ClearedChanged += (_, cleared) =>
        {
            if (ReferenceEquals(_front, PageB))
            {
                SyncEdgeChrome(cleared);
            }
        };

        UserList.Loaded += OnUserListLoaded;
        RailList.Loaded += OnRailListLoaded;
    }

    public FollowingViewModel ViewModel { get; } = new();

    /// <summary>
    /// 右侧「合集」页点了某一集：交回本页那本账（<see cref="FollowingViewModel.PlayExternal"/>）——
    /// 已经在账上就直接跳，不在就插到当前条后面。画面走常规换台路，右侧面板不动。
    /// </summary>
    private void PlayMixEpisode(VideoCard card)
    {
        if (card.Play.Length == 0)
        {
            return;
        }

        ViewModel.PlayExternal(card);
    }

    /// <summary>
    /// 全应用共享的设置视图模型：播放页背景板那层材质经它 x:Bind（与推荐页、<see cref="VideoPage.Settings"/>
    /// 同一个实例）。本页只把值接到 <see cref="Controls.StageBackdropLayer"/>。
    /// </summary>
    public ViewModels.SettingsViewModel Settings { get; } = ((App)Application.Current).ViewModel;

    private static VideoEntry ToEntry(VideoItem item) => new(
        item.Id, item.PlayUrl, item.CoverUrl, item.Width, item.Height,
        item.Author, item.Desc, item.Avatar, RelativeTime.Format(item.CreateTime),
        item.Digg, item.Comment, item.Collect, item.Share, item.Qualities, item.Music,
        MusicId: item.MusicId, MusicCover: item.MusicCover, PreviewSprite: item.PreviewSprite);

    private static bool IsShowing(VideoPage page, VideoItem item) =>
        string.Equals(page.ItemId, item.Id, StringComparison.Ordinal);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ResumePlayback();

        // 第一发的 Current 通知有可能早于本页订阅（VM 构造就把取数踢出去），进场这里补一发对齐
        UpdatePlaylistRail();
        PushPlaybackContext();

        // 进页把键盘交给场上那页（方向键换条/拨进度要它拿住焦点）；等布局这一拍再点。
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_suspended)
            {
                _front.Focus(FocusState.Programmatic);
            }
        });
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        SuspendPlayback();
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        // 沉浸（程序内全屏）时右缘那条播放列表带整条收起（与另外三个播放页同一条口径）
        Chrome.ImmersiveChanged -= OnPlaylistImmersiveChanged;
        Chrome.ImmersiveChanged += OnPlaylistImmersiveChanged;
        SyncPlaylistPaneForImmersive(Chrome.Immersive);

        bool loggedIn = Douyin.Feed.IsLoggedIn;
        if (!_loadedOnce)
        {
            _loadedOnce = true;
            _lastLoggedIn = loggedIn;
            await ViewModel.EnsureLoadedAsync();
            return;
        }

        if (loggedIn && !_lastLoggedIn)
        {
            _lastLoggedIn = true;
            await ViewModel.RefreshAsync();
            return;
        }

        _lastLoggedIn = loggedIn;

        if (_suspended)
        {
            ResumePlayback();
        }
        else if (!_started && ViewModel.Current is { } item)
        {
            Advance();
        }
    }

    private void OnPlaylistImmersiveChanged(bool on) => SyncPlaylistPaneForImmersive(on);

    /// <summary>
    /// 沉浸（程序内全屏）时右缘那条播放列表带整条收起——全屏只留视频；退出时按设置里的档位还原
    /// （本页 Pane 的开合本来就 x:Bind 到那笔设置，这里只是在沉浸期间临时压住）。
    /// </summary>
    private void SyncPlaylistPaneForImmersive(bool on)
    {
        PlaylistSplit.IsPaneOpen = !on && Settings.AppSettingsVM.PlaylistPaneOpen;

        if (on)
        {
            Playlist.CancelHover();
            GrowCard.Hide();
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        Chrome.ImmersiveChanged -= OnPlaylistImmersiveChanged;
        SuspendPlayback();
        if (_followScroll is not null)
        {
            _followScroll.ViewChanged -= OnFollowListScrolled;
            _followScroll = null;
        }

        if (_railScroll is not null)
        {
            _railScroll.ViewChanged -= OnFollowListScrolled;
            _railScroll = null;
        }
    }

    private void SuspendPlayback()
    {
        if (_suspended)
        {
            return;
        }

        _suspended = true;
        _wheelAccumulator = 0;
        _deferredItem = null;
        _endedWhileDragging = false;
        _suppressAdvance = false;
        _isDragging = false;
        _dragDirection = 0;
        _dragEdgeSign = 0;
        if (_board is not null)
        {
            _board.Stop();
            _board = null;
        }

        ((TranslateTransform)_front.RenderTransform).Y = 0;
        ParkBack(1);
        SetStageClip(false);

        _front.Suspend();
        _back.Suspend();
        _front.Standby = false;
        _back.Standby = true;
    }

    private void ResumePlayback()
    {
        if (!_suspended)
        {
            return;
        }

        _suspended = false;
        _front.Resume();
        _back.Resume();

        DispatcherQueue.TryEnqueue(() =>
        {
            // 离场期间列表照常推进（连播/预取），回场先把刻度条的账对齐——下面要不要补一发滑页另说
            UpdatePlaylistRail();

            VideoItem? item = ViewModel.Current;
            if (_suspended || item is null || IsShowing(_front, item))
            {
                return;
            }

            _direction = 1;
            Advance();
        });
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suspended)
        {
            return;
        }

        if (e.PropertyName == nameof(FollowingViewModel.StatusText))
        {
            _front.StatusText = ViewModel.StatusText;
            _back.StatusText = ViewModel.StatusText;
            return;
        }

        if (e.PropertyName != nameof(FollowingViewModel.Current))
        {
            return;
        }

        // 刻度条那一发要在 UI 线程才碰（它重铺那列杠）：续体不在 UI 线程时跟换页一起转回去
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                UpdatePlaylistRail();
                Advance();
                PushPlaybackContext();
            });
            return;
        }

        // 刻度条跟着账面索引走：拖拽落位那一路（_suppressAdvance）也发这一发，不然亮的是上一条。
        UpdatePlaylistRail();
        Advance();
        PushPlaybackContext();
    }

    private void PushPlaybackContext()
    {
        IReadOnlyList<CropCandidate> context =
            VideoPage.BuildPlaybackContext(2, ViewModel.ItemAt, ToEntry);
        _front.SetPlaybackContext(context);
        _back.SetPlaybackContext(context);
        IReadOnlyList<PlaybackCacheCandidate> cacheContext =
            VideoPage.BuildPlaybackCacheContext(2, ViewModel.ItemAt, ToEntry);
        _front.SetPlaybackCacheContext(cacheContext);
        _back.SetPlaybackCacheContext(cacheContext);
    }

    /// <summary>右缘那列播放列表刻度条的账：这一组共几条、当下在放第几条，杠上的短名取那条的作者，
    /// 动作档取赞与藏，悬停弹卡取那条的封面/标题/播放地址。这一枚钉在页面上、不在两张视频页里，所以一次只刷一处；
    /// 列表变长（续页回来）要等下一次换条才带上——少画的那几根只是还没露出来，序号本身不会错位。</summary>
    private void UpdatePlaylistRail()
    {
        // 换条了就把手里的卡收掉：卡上播的是上一条，留着会响着两条
        Playlist.CancelHover();

        // 刻度条只问绝对序号，ViewModel.ItemAt 按偏移取——换算写在这一个闭包里，
        // 而且是每次调用才现读 CurrentIndex，所以刷过一次之后窗口挪到哪儿都对得上。
        VideoItem? At(int index) => ViewModel.ItemAt(index - ViewModel.CurrentIndex);
        string Label(int index) => At(index)?.Author ?? string.Empty;

        // 赞：报文带的 user_digged 是本列表的初值，本会话点过的那本账补上"刚点完这一下"（写链有滞后一拍，回执绿不等于落账）
        bool Liked(int index) => At(index) is VideoItem v && (v.Liked || VideoPage.IsLikedInSession(v.Id));

        // 藏：只认本会话那本账——服务端态没有已实测的字段（写回执的 collects_flag 两向都是 false），不拿没验的凑
        bool Collected(int index) => At(index) is VideoItem v && VideoPage.IsCollectedInSession(v.Id);

        // 弹卡的数据：VideoItem 手里封面、标题、播放地址、时长都是现成的，不用再去解一次直链
        Controls.PlaylistCardInfo? Card(int index) => At(index) is not VideoItem v
            ? null
            : new Controls.PlaylistCardInfo(v.Desc, v.Author, v.CoverUrl, v.PlayUrl, v.DurationMs);

        Playlist.SetPlaylist(ViewModel.Count, ViewModel.CurrentIndex, Label, Liked, Collected, Card);
    }

    /// <summary>点了一杠：把账面索引挪过去，换台照旧走 Current 通知 → Advance 那套滑页（与滚轮、连播同一条路）。
    /// 方向按序号差给：往下跳从下面进、往上跳从上面进；越界与同值由 GoToIndex 自己挡。</summary>
    private void JumpToPlaylistIndex(int index)
    {
        if (index == ViewModel.CurrentIndex)
        {
            return;
        }

        _direction = index > ViewModel.CurrentIndex ? 1 : -1;
        ViewModel.GoToIndex(index);
    }

    private void Advance()
    {
        if (_suspended)
        {
            return;
        }

        VideoItem? item = ViewModel.Current;
        if (item is null || IsShowing(_front, item))
        {
            return;
        }

        // 拖拽落位：两页已经摆到位，这里只记历史；否则 GoToIndex 会再起一遍整页滑页。
        if (_suppressAdvance)
        {
            ReportHistory(item);
            return;
        }

        if (_isDragging || _board is not null)
        {
            _deferredItem = item;
            _deferredDirection = _direction;
            return;
        }

        ReportHistory(item);

        if (!_started)
        {
            _started = true;
            _front.Standby = false;
            _front.Bind(ToEntry(item), ViewModel.StatusText);
            ((TranslateTransform)_front.RenderTransform).Y = 0;
            PrepareBack();
            return;
        }

        SwitchTo(item);
    }

    private void OnFrontEnded(object? sender, EventArgs e)
    {
        // 临时探针（查"动图播完不推进"）
        MfLog.Write($"app: 关注页收到 Ended 前场={ReferenceEquals(sender, _front)} 挂起={_suspended} 拖={_isDragging} 动效={_board is not null}");

        if (!ReferenceEquals(sender, _front) || _suspended)
        {
            return;
        }

        if (_isDragging)
        {
            _endedWhileDragging = true;
            return;
        }

        if (_board is not null)
        {
            return;
        }

        _direction = 1;
        _ = ViewModel.MoveNextAsync();
    }

    private void SwitchTo(VideoItem item)
    {
        int direction = _direction;
        if (!IsShowing(_back, item))
        {
            _back.Standby = true;
            _back.Bind(ToEntry(item), ViewModel.StatusText);
        }

        ParkBack(direction);

        VideoPage incoming = _back;
        VideoPage outgoing = _front;
        double offset = Offset();
        double sign = direction >= 0 ? 1 : -1;
        var inTransform = (TranslateTransform)incoming.RenderTransform;
        var outTransform = (TranslateTransform)outgoing.RenderTransform;

        incoming.Standby = false;
        outgoing.Standby = true;
        SetStageClip(true);

        var board = new Storyboard();
        outTransform.Y = -sign * offset;
        AddSlide(board, outTransform, 0, -sign * offset);
        inTransform.Y = 0;
        AddSlide(board, inTransform, sign * offset, 0);

        board.Completed += (_, _) =>
        {
            if (ReferenceEquals(_board, board))
            {
                _board = null;
            }

            if (_suspended)
            {
                return;
            }

            FinishSwitch(outgoing, incoming);
        };
        _board = board;
        board.Begin();
    }

    private static void AddSlide(Storyboard board, TranslateTransform transform, double from, double to)
    {
        var slide = new DoubleAnimationUsingKeyFrames
        {
            Duration = new Duration(TimeSpan.FromMilliseconds(SwitchMilliseconds)),
            FillBehavior = FillBehavior.Stop,
        };
        slide.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
            Value = from,
        });
        slide.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(SwitchMilliseconds)),
            Value = to,
            KeySpline = new KeySpline { ControlPoint1 = new Point(0.25, 0.1), ControlPoint2 = new Point(0.25, 1) },
        });
        Storyboard.SetTarget(slide, transform);
        Storyboard.SetTargetProperty(slide, "Y");
        board.Children.Add(slide);
    }

    private void FinishSwitch(VideoPage outgoing, VideoPage incoming)
    {
        outgoing.Standby = true;
        ((TranslateTransform)outgoing.RenderTransform).Y = 0;
        (_front, _back) = (incoming, outgoing);
        PrepareBack();
        SetStageClip(false);

        // 刻度条钉在页面上，两张页轮流上场：落位之后按新前台那一页的清屏档重摆一次
        // （幕外页留的是它上次上场的旧档，那一发事件不该说话）。
        SyncEdgeChrome(_front.IsCleared);

        ApplyDeferred();
    }

    private void PrepareBack()
    {
        VideoItem? next = ViewModel.Next;
        if (next is not null && !IsShowing(_back, next))
        {
            _back.Standby = true;
            _back.Bind(ToEntry(next), ViewModel.StatusText);
        }

        ParkBack(1);
    }

    private void SetStageClip(bool on)
    {
        if (on)
        {
            HostClip.Rect = new Rect(0, 0, Host.ActualWidth, Host.ActualHeight);
            Host.Clip = HostClip;
        }
        else
        {
            Host.Clip = null;
        }
    }

    private void ParkBack(int direction)
    {
        double offset = Offset();
        ((TranslateTransform)_back.RenderTransform).Y = direction >= 0 ? offset : -offset;
    }

    private double Offset() => (Host.ActualHeight > 0 ? Host.ActualHeight : 640) + CardGap;

    /// <summary>
    /// 页面级滚轮（和推荐页同一条）：舞台整条都算换台区；
    /// 指针落在左栏（SplitView 的 Pane，含收起后的头像条）上时不接，让列表自己的 ScrollViewer 照常滚。
    /// 播放器自己截走的那几发由 <see cref="OnFrontWheelRolled"/> 补进来。
    /// </summary>
#if !HAS_UNO
    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        HandleWheel(e);
    }
#else
    private void OnWheel(object sender, RoutedEventArgs e) => HandleWheel((PointerRoutedEventArgs)e);
#endif

    private void HandleWheel(PointerRoutedEventArgs e)
    {
        // 栏当下占多宽由 SplitView 自己那两个数给（208 / FollowRailWidth），不另立账。
        double paneWidth = FollowSplit.IsPaneOpen ? FollowSplit.OpenPaneLength : FollowSplit.CompactPaneLength;
        if (e.GetCurrentPoint(this).Position.X < paneWidth)
        {
            return;
        }

        e.Handled = true;
        RollWheel(e.GetCurrentPoint(this).Properties.MouseWheelDelta);
    }

    private void RollWheel(int delta)
    {
        if (_board is not null || _front.IsSwitching || _isDragging || _suspended
            || Environment.TickCount64 - _lastSwitchMs < WheelCooldownMs)
        {
            _wheelAccumulator = 0;
            return;
        }

        _wheelAccumulator += delta;
        if (Math.Abs(_wheelAccumulator) < WheelNotch)
        {
            return;
        }

        _lastSwitchMs = Environment.TickCount64;
        if (_wheelAccumulator > 0)
        {
            _direction = -1;
            ViewModel.MovePrevious();
        }
        else
        {
            _direction = 1;
            _ = ViewModel.MoveNextAsync();
        }

        _wheelAccumulator = 0;
    }

    private void OnFrontWheelRolled(object? sender, int delta)
    {
        if (ReferenceEquals(sender, _front))
        {
            RollWheel(delta);
        }
    }

    /// <summary>键盘上下键换条：与滚轮同一条（攒格/冷却/方向/换台路全复用），一格滚轮当一格给。
    /// 只认场上那页——幕外那页也挂着这一手。</summary>
    private void OnFrontSwitchRequested(object? sender, int direction)
    {
        if (!ReferenceEquals(sender, _front))
        {
            return;
        }

        // 键盘这一发是整格：先把鼠标攒了一半的那点滚轮清掉，别让它跟这一格拼成两格
        _wheelAccumulator = 0;
        RollWheel(direction > 0 ? -WheelNotch : WheelNotch);
    }

    /// <summary>右侧「上下按钮」档：与键盘上下键同一条换台路，但不带 sender 守卫——
    /// 按钮挂在宿主页的 Pane 里、不是 VideoPage，OnFrontSwitchRequested 只认前台那一页。</summary>
    private void OnPlaylistStepRequested(object? sender, int direction)
    {
        _wheelAccumulator = 0;
        RollWheel(direction > 0 ? -WheelNotch : WheelNotch);
    }

    /// <summary>清屏那一档：刻度条与上下按钮一起收；两层容器的显隐仍由 VM 按档位管。</summary>
    private void SyncEdgeChrome(bool cleared)
    {
        Playlist.ChromeHidden = cleared;
        Steps.ChromeHidden = cleared;
    }

    // ===== 鼠标跟手拖拽换台：与推荐页同一套（阈值/甩速/到头阻尼都一样） =====

    private void OnDragStarted(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _front) || _isDragging)
        {
            return;
        }

        if (_suspended || _board is not null || _front.ItemId.Length == 0 || _front.IsSwitching)
        {
            return;
        }

        _isDragging = true;
        _dragDirection = 0;
        _dragEdgeSign = 0;
        _endedWhileDragging = false;
        _wheelAccumulator = 0;
        SetStageClip(true);
    }

    private void OnDragDelta(object? sender, Controls.MfStageControl.DragDeltaEventArgs e)
    {
        if (!_isDragging || !ReferenceEquals(sender, _front))
        {
            return;
        }

        double dy = e.CumulativeY;
        if (_dragDirection == 0)
        {
            int sign = Math.Sign(dy);
            if (sign == 0)
            {
                return;
            }

            if (_dragEdgeSign != 0 && sign != _dragEdgeSign)
            {
                _dragEdgeSign = 0;
            }

            if (_dragEdgeSign == 0)
            {
                int direction = -sign;
                VideoItem? neighbor = ViewModel.ItemAt(direction);
                if (neighbor is null)
                {
                    _dragEdgeSign = sign;
                }
                else
                {
                    _dragDirection = direction;
                    _back.Standby = true;
                    if (!IsShowing(_back, neighbor))
                    {
                        _back.Bind(ToEntry(neighbor), ViewModel.StatusText);
                    }

                    ParkBack(direction);
                }
            }
        }

        double offset;
        if (_dragDirection != 0)
        {
            offset = _dragDirection > 0 ? Math.Min(dy, 0) : Math.Max(dy, 0);
        }
        else
        {
            offset = (_dragEdgeSign < 0 ? Math.Min(dy, 0) : Math.Max(dy, 0)) * EdgeDragRatio;
        }

        ((TranslateTransform)_front.RenderTransform).Y = offset;
        if (_dragDirection != 0)
        {
            ((TranslateTransform)_back.RenderTransform).Y = _dragDirection * Offset() + offset;
        }
    }

    private void OnDragCompleted(object? sender, Controls.MfStageControl.DragCompletedEventArgs e)
    {
        if (!_isDragging || !ReferenceEquals(sender, _front))
        {
            return;
        }

        double dy = e.CumulativeY;
        double threshold = Offset() * DragCommitRatio;
        bool commit = !e.Canceled && _dragDirection != 0
            && (_dragDirection > 0
                ? dy <= -threshold || e.VelocityY <= -DragFlickVelocity
                : dy >= threshold || e.VelocityY >= DragFlickVelocity);

        double startOffset = 0;
        if (_dragDirection != 0)
        {
            startOffset = _dragDirection > 0 ? Math.Min(dy, 0) : Math.Max(dy, 0);
        }
        else if (_dragEdgeSign != 0)
        {
            startOffset = (_dragEdgeSign < 0 ? Math.Min(dy, 0) : Math.Max(dy, 0)) * EdgeDragRatio;
        }

        _isDragging = false;
        int direction = _dragDirection;
        _dragDirection = 0;
        _dragEdgeSign = 0;

        MfLog.Write($"app: 拖拽结束 dir={direction} dy={dy:F0} v={e.VelocityY:F0} commit={commit}");

        try
        {
            if (commit)
            {
                AnimateDragSwitch(startOffset, direction, ViewModel.CurrentIndex + direction);
            }
            else
            {
                AnimateDragSnapBack(startOffset, direction);
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 拖拽落位抛了 " + ex);
            _board = null;
            ResetDragVisuals();
        }
    }

    private void ResetDragVisuals()
    {
        _isDragging = false;
        _dragDirection = 0;
        _dragEdgeSign = 0;
        ((TranslateTransform)_front.RenderTransform).Y = 0;
        ParkBack(1);
        SetStageClip(false);
    }

    private void AnimateDragSwitch(double fromOffset, int direction, int newIndex)
    {
        double page = Offset();
        var outgoing = _front;
        var incoming = _back;
        var outTransform = (TranslateTransform)outgoing.RenderTransform;
        var inTransform = (TranslateTransform)incoming.RenderTransform;

        incoming.Standby = false;
        outgoing.Standby = true;
        outTransform.Y = -direction * page;
        inTransform.Y = 0;

        var board = new Storyboard();
        AddDragSlide(board, outTransform, fromOffset, -direction * page, DragSwitchMilliseconds);
        AddDragSlide(board, inTransform, direction * page + fromOffset, 0, DragSwitchMilliseconds);

        board.Completed += (_, _) =>
        {
            try
            {
                if (ReferenceEquals(_board, board))
                {
                    _board = null;
                }

                if (_suspended)
                {
                    return;
                }

                _suppressAdvance = true;
                try
                {
                    ViewModel.GoToIndex(newIndex);
                }
                finally
                {
                    _suppressAdvance = false;
                }

                _endedWhileDragging = false;
                FinishSwitch(outgoing, incoming);
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 拖拽换台收尾抛了 " + ex);
                ResetDragVisuals();
            }
        };
        _board = board;
        board.Begin();
    }

    private void AnimateDragSnapBack(double fromOffset, int direction)
    {
        if (fromOffset == 0)
        {
            if (direction != 0)
            {
                ParkBack(1);
            }

            SetStageClip(false);
            SettleDragEnd();
            return;
        }

        var front = (TranslateTransform)_front.RenderTransform;
        var board = new Storyboard();
        front.Y = 0;

        if (direction == 0)
        {
            AddDragSlide(board, front, fromOffset, 0, DragSnapBackMilliseconds);
        }
        else
        {
            double page = Offset();
            var back = (TranslateTransform)_back.RenderTransform;
            back.Y = direction * page;
            AddDragSlide(board, front, fromOffset, 0, DragSnapBackMilliseconds);
            AddDragSlide(board, back, direction * page + fromOffset, direction * page, DragSnapBackMilliseconds);
        }

        board.Completed += (_, _) =>
        {
            try
            {
                if (ReferenceEquals(_board, board))
                {
                    _board = null;
                }

                if (_suspended)
                {
                    return;
                }

                if (direction != 0)
                {
                    ParkBack(1);
                }

                SetStageClip(false);
                SettleDragEnd();
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 拖拽回弹收尾抛了 " + ex);
                ResetDragVisuals();
            }
        };
        _board = board;
        board.Begin();
    }

    /// <summary>拖拽结束结账：先落位被推迟的 Current 变化，没有再把"拖到一半播完"的那条接上。</summary>
    private void SettleDragEnd()
    {
        if (ApplyDeferred())
        {
            _endedWhileDragging = false;
            return;
        }

        ResumeEnded();
    }

    private bool ApplyDeferred()
    {
        VideoItem? item = _deferredItem;
        _deferredItem = null;

        if (item is null || _isDragging || _board is not null
            || !ReferenceEquals(ViewModel.Current, item)
            || IsShowing(_front, item))
        {
            return false;
        }

        _direction = _deferredDirection;
        ReportHistory(item);
        SwitchTo(item);
        return true;
    }

    /// <summary>拖动期间场上的视频播完了：等画面回位再续下一条。</summary>
    private void ResumeEnded()
    {
        if (!_endedWhileDragging)
        {
            return;
        }

        _endedWhileDragging = false;
        _direction = 1;
        _ = ViewModel.MoveNextAsync();
    }

    private static void AddDragSlide(Storyboard board, TranslateTransform transform, double from, double to, double milliseconds)
    {
        var slide = new DoubleAnimationUsingKeyFrames
        {
            Duration = new Duration(TimeSpan.FromMilliseconds(milliseconds)),
            FillBehavior = FillBehavior.Stop,
        };
        slide.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
            Value = from,
        });
        slide.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(milliseconds)),
            Value = to,
            KeySpline = new KeySpline { ControlPoint1 = new Point(0.1, 0.9), ControlPoint2 = new Point(0.2, 1) },
        });
        Storyboard.SetTarget(slide, transform);
        Storyboard.SetTargetProperty(slide, "Y");
        board.Children.Add(slide);
    }

    private void OnCommentsPaneChanged(object? sender, bool open)
    {
        VideoPage other = ReferenceEquals(sender, _front) ? _back : _front;
        if (other.IsCommentsPaneOpen == open)
        {
            return;
        }

        if (open)
        {
            other.OpenCommentsPanel();
        }
        else
        {
            other.CloseCommentsPanel();
        }
    }

    private void ReportHistory(VideoItem item)
    {
        string pre = _historyPrevId;
        _historyPrevId = item.Id;
        if (item.Id.Length == 0 || item.AuthorId.Length == 0
            || !Douyin.Feed.IsLoggedIn || Douyin.Feed.LoginVerified == false)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Douyin.Feed.HistoryWriteAsync(item.Id, item.AuthorId, pre, CancellationToken.None);
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 历史写抛了 " + ex.GetType().Name + " · " + ex.Message);
            }
        });
    }

    // 两层内容都住在同一枚 Pane 里（PaneRoot 恒按 208 布局，收起态由模板裁到 72），
    // 所以换层就在开关栏这一下里做；先换层再动 IsPaneOpen，收缩那 350ms 里露出来的是
    // 同色的 PaneBackground，不是一道空白。
    private void OnCollapseClick(object sender, RoutedEventArgs e)
    {
        Sidebar.Visibility = Visibility.Collapsed;
        CollapsedRail.Visibility = Visibility.Visible;
        FollowSplit.IsPaneOpen = false;
    }

    private void OnExpandClick(object sender, RoutedEventArgs e)
    {
        CollapsedRail.Visibility = Visibility.Collapsed;
        Sidebar.Visibility = Visibility.Visible;
        FollowSplit.IsPaneOpen = true;
        FollowSearch.Focus(FocusState.Programmatic);
    }

    private void OnRailSearchClick(object sender, RoutedEventArgs e) => OnExpandClick(sender, e);

    private void OnFollowSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        ViewModel.SetSearch(sender.Text);
    }

    private async void OnSortCompositeClick(object sender, RoutedEventArgs e) => await ViewModel.SetSortAsync(4);

    private async void OnSortRecentClick(object sender, RoutedEventArgs e) => await ViewModel.SetSortAsync(1);

    private async void OnSortEarliestClick(object sender, RoutedEventArgs e) => await ViewModel.SetSortAsync(3);

    /// <summary>弹层挂在独立顶层、不跟着主窗根元素的运行期主题翻，开一次补一次（算法在 App.ApplyFlyoutTheme）。</summary>
    private void ThemeRefresh_Opened(object sender, object e) => App.ApplyFlyoutTheme(sender, e);

    private void OnUserItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not FollowUserRow row || row.IsLive || Frame is null || row.SecUid.Length == 0)
        {
            return;
        }

        UserProfilePage.Open(Frame, row.SecUid, row.Nickname);
    }

    private void OnUserListLoaded(object sender, RoutedEventArgs e)
    {
        if (_followScroll is not null)
        {
            return;
        }

        _followScroll = FindDescendant<ScrollViewer>(UserList);
        if (_followScroll is not null)
        {
            _followScroll.ViewChanged += OnFollowListScrolled;
        }

        // 列表没填满一屏时也要有下一发（否则 20 行用户的关注列表看不到更多）
        DispatcherQueue.TryEnqueue(() => _ = ViewModel.LoadMoreFollowsAsync());
    }

    private void OnRailListLoaded(object sender, RoutedEventArgs e)
    {
        if (_railScroll is not null)
        {
            return;
        }

        _railScroll = FindDescendant<ScrollViewer>(RailList);
        if (_railScroll is not null)
        {
            _railScroll.ViewChanged += OnFollowListScrolled;
        }
    }

    private void OnFollowListScrolled(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (sender is ScrollViewer viewer
            && viewer.VerticalOffset + viewer.ViewportHeight >= viewer.ExtentHeight - 240)
        {
            _ = ViewModel.LoadMoreFollowsAsync();
        }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            if (FindDescendant<T>(child) is { } nested)
            {
                return nested;
            }
        }

#if HAS_UNO
        // default! 而不是 null：Windows 档那边编译器能证明 T 一定是引用类型（where T : DependencyObject），
        // Uno 的同一份投影里证不了，于是报 CS0403。T 是引用类型时 default(T) 就是 null，
        // 调用侧全部走 `is { }` 这个排除 null 的模式匹配，语义一字不差。
        return default!;
#else
        return null;
#endif
    }
}
