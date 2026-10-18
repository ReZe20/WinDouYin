using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace WinDouYin.Views;

/// <summary>
/// 推荐页的宿主：常驻两个 <see cref="VideoPage"/> 轮流上场。
/// 场上一页在播、幕外一页候场预热下一条——换台就是把两页按滚轮方向对滑，
/// 轮到的那条早就缓冲好停在首帧上了，不用等网络。
///
/// 这也是为什么不用 Frame 导航：页面切换自带的 SlideNavigationTransitionInfo 只有
/// FromBottom/FromLeft/FromRight 三档（**没有 FromTop**），往上的那一格做不出方向感，
/// 而且导航出来的页面在场上之前没机会预热。
/// </summary>
public sealed partial class ForYouPage : Page
{
    private const int WheelNotch = 120;

    /// <summary>手速护栏，略大于换台动效：上一次滑完之前连着来的第二格不该钻进去。</summary>
    private const long WheelCooldownMs = 260;

    /// <summary>两张卡之间的舞台底色缝，和官方一致（实测 12px）。</summary>
    private const double CardGap = 12;

    private const double SwitchMilliseconds = 250;

    private int _wheelAccumulator;
    private long _lastSwitchMs;
    private int _direction = 1;
    private bool _started;
    private Storyboard? _board;

    /// <summary>上一条报过历史的 id：history/write 的 pre_item_id 串链用它（照页面实录的连播链）。</summary>
    private string _historyPrevId = string.Empty;

    /// <summary>场上的那条。</summary>
    private VideoPage _front;

    /// <summary>幕外那条：装着下一条、静音预热好等着上场。</summary>
    private VideoPage _back;

    public ForYouViewModel ViewModel { get; } = new();

    public ForYouPage()
    {
        InitializeComponent();
        _front = PageA;
        _back = PageB;

        // 幕外那条一开始就摆到台下（不用 Collapsed：让播放表面保持活着，预热才有地方落）
        ParkBack(1);

        // 裁剪只在滑页动效里开：静止时两页都在界内，关掉裁剪能让每帧（尤其缩放时）少一层合成成本
        SetStageClip(false);

        ViewModel.PropertyChanged += OnViewModelChanged;
        Host.SizeChanged += (_, _) =>
        {
            if (_board is not null)
            {
                HostClip.Rect = new Rect(0, 0, Host.ActualWidth, Host.ActualHeight);
            }

            // 窗口尺寸变了，幕外那页的停机位要跟着重算，否则窗口一变大它可能露进画面
            if (_board is null)
            {
                ParkBack(1);
            }
        };
        PageA.Ended += OnFrontEnded;
        PageB.Ended += OnFrontEnded;
        PageA.WheelRolled += OnFrontWheelRolled;
        PageB.WheelRolled += OnFrontWheelRolled;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ForYouViewModel.Current))
        {
            return;
        }

        // 列表是在 awaits 之后落地的：续体万一不在 UI 线程，换页必须转回去再做
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(Advance);
            return;
        }

        Advance();
    }

    /// <summary>当前条目变了就换台：滚轮和连播两条路都汇到这里。</summary>
    private void Advance()
    {
        VideoItem? item = ViewModel.Current;
        if (item is null || ReferenceEquals(_front.Item, item))
        {
            return;
        }

        ReportHistory(item);

        if (!_started)
        {
            // 首条：没有旧页可滑，直接落位
            _started = true;
            _front.Standby = false;
            _front.Bind(new VideoPageArgs(ViewModel, item));
            ((TranslateTransform)_front.RenderTransform).Y = 0;
            PrepareBack();
            return;
        }

        SwitchTo(item);
    }

    /// <summary>场上的那条播到底了：连播由宿主推列表，推完 Current 一变自然就换台。</summary>
    private void OnFrontEnded(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _front))
        {
            return;
        }

        _direction = 1;
        _ = ViewModel.MoveNextAsync();
    }

    /// <summary>
    /// 浏览即发：轮到一条就往 history/write 记一发（pre_item_id 串上一条，照页面连播链）。
    /// 只认"罐里有会话 + 服务端没说没登录"；写失败不打扰界面（历史是背景账），留一行日志。
    /// </summary>
    private void ReportHistory(VideoItem item)
    {
        string pre = _historyPrevId;
        _historyPrevId = item.Id;
        if (item.Id.Length == 0 || item.AuthorId.Length == 0
            || !FeedService.Feed.IsLoggedIn || FeedService.Feed.LoginVerified == false)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await FeedService.Feed.HistoryWriteAsync(item.Id, item.AuthorId, pre, CancellationToken.None);
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 历史写抛了 " + ex.GetType().Name + " · " + ex.Message);
            }
        });
    }

    /// <summary>
    /// 换到 <paramref name="item"/>：幕外那条装着它就直接滑，没装着（往回滚、或还没轮到）就先装上。
    /// 方向取 <see cref="_direction"/>——+1 下一条从下方入，-1 上一条从上方入。
    /// </summary>
    private void SwitchTo(VideoItem item)
    {
        int direction = _direction;

        if (!ReferenceEquals(_back.Item, item))
        {
            _back.Standby = true;
            _back.Bind(new VideoPageArgs(ViewModel, item));
        }

        ParkBack(direction);

        var incoming = _back;
        var outgoing = _front;
        double offset = Offset();
        double sign = direction >= 0 ? 1 : -1;
        var inTransform = (TranslateTransform)incoming.RenderTransform;
        var outTransform = (TranslateTransform)outgoing.RenderTransform;

        // 声音当场交给新的一条；旧的那条立刻静音（画面照滑，只是不出声）
        incoming.Standby = false;
        outgoing.Standby = true;

        // 动效期间两页会滑出边界，先开裁剪
        SetStageClip(true);

        var board = new Storyboard();
        // 旧页：基准值先改成终点——FillBehavior=Stop 停回基准时正好停在终点，不会闪回原位
        outTransform.Y = -sign * offset;
        AddSlide(board, outTransform, 0, -sign * offset);
        // 新页：基准值保持 0，起点由关键帧给出，停回 0 正好是终点
        inTransform.Y = 0;
        AddSlide(board, inTransform, sign * offset, 0);

        board.Completed += (_, _) =>
        {
            // _board 这根字段必须在动画跑完前把 Storyboard 引用住，否则它可能被 GC 收走、动画中途停住
            if (ReferenceEquals(_board, board))
            {
                _board = null;
            }

            FinishSwitch(outgoing, incoming);
        };
        _board = board;
        board.Begin();
    }

    /// <summary>
    /// 一根 Storyboard 里两根动画同时开跑：旧的从 0 滑到 ∓(高+12)，新的从 ±(高+12) 滑到 0，
    /// 中途两卡之间露出 12px 舞台底色，和官方一致。
    /// </summary>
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
        // KeySpline 就是 CSS 的 cubic-bezier：官方网页实测缓动是 ease=(0.25,0.1)(0.25,1)，这里逐字复刻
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

    /// <summary>收尾：旧页下场（静音停播、挪回台下基准位），换上来的那条接续预热再下一条。</summary>
    private void FinishSwitch(VideoPage outgoing, VideoPage incoming)
    {
        outgoing.Standby = true;
        outgoing.Visibility = Visibility.Visible;
        ((TranslateTransform)outgoing.RenderTransform).Y = 0;

        (_front, _back) = (incoming, outgoing);
        PrepareBack();

        // 收尾完成：幕外页已停到场下，关掉裁剪
        SetStageClip(false);
    }

    /// <summary>幕外那条去装列表里的下一条，静音起播预热；没有下一条就空着停在台下。</summary>
    private void PrepareBack()
    {
        VideoItem? next = ViewModel.Next;
        if (next is not null && !ReferenceEquals(_back.Item, next))
        {
            _back.Standby = true;
            _back.Bind(new VideoPageArgs(ViewModel, next));
        }

        ParkBack(1);
    }

    /// <summary>
    /// 滑页动效的裁剪开关：动效期间两页会滑出舞台边界（往上那股会探进标题栏），必须裁；
    /// 静止时不裁——两页一个在场内、一个停在场下，天然不露，每帧少一层合成成本。
    /// </summary>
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
    /// WinUI 3 没有 UWP 的 PointerWheelEventArgs，delta 要从 GetCurrentPoint 拿到的
    /// Microsoft.UI.Input.PointerPoint.Properties.MouseWheelDelta 读。
    /// 平滑滚轮一次惯性会连发几十个事件，攒满一格才换一条，否则会瞬间跳过十几条。
    /// 上一次换台没落地就再滚，动效会被一路打断，看着反而更糟。
    /// </summary>
    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
    {
        base.OnPointerWheelChanged(e);

        e.Handled = true;
        RollWheel(e.GetCurrentPoint(this).Properties.MouseWheelDelta);
    }

    /// <summary>
    /// 换台那一滚：图文层截住滚轮之后也是走这里（<see cref="VideoPage.WheelRolled"/>），
    /// 与页面自己收的这条同一条路、同一套攒格与冷却。
    /// </summary>
    private void RollWheel(int delta)
    {
        if (_board is not null || _front.IsSwitching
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
        if (!ReferenceEquals(sender, _front))
        {
            return;
        }

        RollWheel(delta);
    }
}
