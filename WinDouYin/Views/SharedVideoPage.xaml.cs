using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.Foundation;
using WinDouYin.Controls;
using WinDouYin.Native;
using WinDouYin.Service;

namespace WinDouYin.Views;

/// <summary>分享卡点开后要喂给舞台的一条视频（详情接口解析出来的 NativeCard 摊平）。</summary>
public sealed record SharedVideo(
    string Id, string Source, string Cover, int Width, int Height, string Author, string Desc, string Avatar,
    int Digg, int Comment, int Collect, int Share, string TimeText, NativeQualities Qualities, string Music = "")
{
    /// <summary>导航参数还没下来时的占位，避免 x:Bind 先撞 null。</summary>
    public static SharedVideo Empty { get; } = new(
        string.Empty, string.Empty, string.Empty, 0, 0, string.Empty, string.Empty, string.Empty,
        0, 0, 0, 0, string.Empty, NativeQualities.Empty);

    public string DiggText => CountText.Format(Digg);

    public string CommentText => CountText.Format(Comment);

    public string CollectText => CountText.Format(Collect);

    public string ShareText => CountText.Format(Share);

    public static SharedVideo From(NativeCard card) => new(
        card.Id, card.Play, card.Cover, card.Width, card.Height, card.Author, card.Desc, card.Avatar,
        card.Digg, card.Comment, card.Collect, card.Share, RelativeTime.Format(card.CreateTime), card.Qualities, card.Music);

    public static SharedVideo TakenDown(string id) => new(
        id, string.Empty, string.Empty, 0, 0, string.Empty, "这条视频已下架或不存在，无法播放",
        string.Empty, 0, 0, 0, 0, string.Empty, NativeQualities.Empty);
}

public sealed record SharedReviewArgs(string Text, string Author, string CommentId, IReadOnlyList<ImageSource> Images, IReadOnlyList<ImageSource> Stickers, string ImageUrl = "");

/// <summary>消息上下文里的一条分享视频：详情页的上一/下一列表按它走（ReviewArgs 只对 105 评论分享卡非空）。</summary>
public sealed record SharedVideoRef(string VideoId, SharedReviewArgs? ReviewArgs);

public sealed record SharedVideoArgs(
    SharedVideo Video, SharedReviewArgs? Review = null, IReadOnlyList<SharedVideoRef>? Context = null)
{
    public SharedVideoArgs() : this(SharedVideo.Empty)
    {
    }
}

/// <summary>面板向宿主请求打开分享卡时携带的数据；Context 是当前会话里已加载的分享视频顺序。</summary>
public sealed record ShareOpenEventArgs(
    string VideoId, SharedReviewArgs? ReviewArgs = null, IReadOnlyList<SharedVideoRef>? Context = null);

/// <summary>
/// 聊天分享卡的视频详情页。舞台与主推荐页是同一个 <see cref="Controls.MfStageControl"/>，
/// 评论按钮、右排点赞/收藏/分享、清晰度菜单都照旧；本页只负责把详情数据接上。
/// 由主窗口 ContentFrame 导航进来（不再另开窗口），左上角返回走 Frame.GoBack。
/// </summary>
public sealed partial class SharedVideoPage : Page, INotifyPropertyChanged
{
    private const int WheelNotch = 120;
    private const long WheelCooldownMs = 260;

    /// <summary>两张卡之间的舞台底色缝，与推荐页一致。</summary>
    private const double CardGap = 12;

    private const double SwitchMilliseconds = 250;

    private readonly List<SharedVideoRef> _context = [];
    private readonly Dictionary<string, SharedVideo> _cache = new(StringComparer.Ordinal);

    private SharedVideoArgs _args = new(SharedVideo.Empty);
    private int _index;
    private int _wheelAccumulator;
    private long _lastSwitchMs;
    private bool _switching;
    private int _switchVersion;
    private bool _left;

    /// <summary>场上的那页。</summary>
    private MfStageControl _frontStage = null!;

    /// <summary>幕外那页：装着下一/上一条、静音预热好等着上场。</summary>
    private MfStageControl _backStage = null!;

    private SharedVideo _frontVideo = SharedVideo.Empty;
    private SharedVideo _backVideo = SharedVideo.Empty;

    /// <summary>滑页动效；持有引用防止被 GC 收走后动画中途停住。</summary>
    private Storyboard? _board;

    /// <summary>预热代次：换台/离开时 +1，作废还在取详情的幕外装载。</summary>
    private int _prepareVersion;

    public SharedVideoPage()
    {
        InitializeComponent();
        _frontStage = StageA;
        _backStage = StageB;

        // 幕外那页一开始就摆到台下（不用 Collapsed：让播放表面保持活着，预热才有地方落）
        ParkBack(1);
        SetStageClip(false);

        StageA.Ended += OnFrontEnded;
        StageB.Ended += OnFrontEnded;
        StageA.WheelRolled += OnFrontWheelRolled;
        StageB.WheelRolled += OnFrontWheelRolled;
        _frontStage.Loaded += (_, _) => DispatcherQueue.TryEnqueue(TryOpenComments);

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
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public SharedVideoArgs Args
    {
        get => _args;
        private set
        {
            _args = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Args)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsTakenDown)));
        }
    }

    /// <summary>视频下架/不存在：Source 为空即判定，占位层盖住舞台。</summary>
    public bool IsTakenDown => string.IsNullOrEmpty(Args.Video.Source);

    public ViewModels.SettingsViewModel Settings { get; } = ((App)Microsoft.UI.Xaml.Application.Current).ViewModel;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not SharedVideoArgs args)
        {
            return;
        }

        _left = false;
        if (_board is not null)
        {
            _board.Stop();
            _board = null;
        }

        _switching = false;
        Args = args;

        // 视频列表 = 这条消息所在的会话里已加载的分享视频（按聊天时间顺序）；
        // 没有上下文就退化成"只有这一条"。
        _cache.Clear();
        _cache[args.Video.Id] = args.Video;
        _context.Clear();
        if (args.Context is { Count: > 0 } context)
        {
            _context.AddRange(context);
        }
        else
        {
            _context.Add(new SharedVideoRef(args.Video.Id, args.Review));
        }

        _index = _context.FindIndex(r => string.Equals(r.VideoId, args.Video.Id, StringComparison.Ordinal));
        if (_index < 0)
        {
            _context.Insert(0, new SharedVideoRef(args.Video.Id, args.Review));
            _index = 0;
        }

        // 舞台：场上那页直接落位，幕外那页去预热下一条（拿不到的到换台时再补）。
        _frontVideo = args.Video;
        BindStage(_frontStage, args.Video, args.Review, standby: false);
        ((TranslateTransform)_frontStage.RenderTransform).Y = 0;
        _backVideo = SharedVideo.Empty;
        ParkBack(1);
        _ = PrepareBackAsync(1);

        // 等 DPs 落下去再开评论，否则 MfStageControl 还拿着空 ItemId。
        DispatcherQueue.TryEnqueue(TryOpenComments);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _left = true;
        _switchVersion++;
        _prepareVersion++;
        if (_board is not null)
        {
            _board.Stop();
            _board = null;
        }

        base.OnNavigatedFrom(e);
    }

    private void TryOpenComments()
    {
        if (!string.IsNullOrEmpty(_frontStage.ItemId))
        {
            _frontStage.OpenCommentsPanel();   // 来源评论已在 BindStage 里置顶
        }
    }

    /// <summary>连播（Stage.Ended 只在开了连播时抛）和滚轮都走这里：在消息上下文里前后切。</summary>
    private async Task SwitchAsync(int direction)
    {
        if (_switching || _left || _board is not null)
        {
            return;
        }

        int target = _index + direction;
        if (target < 0 || target >= _context.Count)
        {
            return;
        }

        _switching = true;
        _prepareVersion++;   // 还在飞的幕外预热作废，别让它改到这次要用的那页
        int version = ++_switchVersion;
        bool sliding = false;
        SharedVideoRef reference = _context[target];
        try
        {
            SharedVideo? video = await LoadVideoAsync(reference.VideoId);
            if (_left || version != _switchVersion || video is null)
            {
                return;
            }

            // 幕外那页预热的正好是它就直接滑；不是（往回翻/首次还没预热到）就先装上再滑
            if (!string.Equals(_backVideo.Id, video.Id, StringComparison.Ordinal))
            {
                BindStage(_backStage, video, reference.ReviewArgs, standby: true);
                _backVideo = video;
            }

            _index = target;
            Args = new SharedVideoArgs(video, reference.ReviewArgs, _context);
            sliding = StartSwitch(direction);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 消息视频上下文切换失败 " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            if (!sliding && version == _switchVersion)
            {
                _switching = false;
            }
        }
    }

    private async Task<SharedVideo?> LoadVideoAsync(string id)
    {
        if (_cache.TryGetValue(id, out SharedVideo? cached))
        {
            return cached;
        }

        try
        {
            (NativeCard? card, bool takenDown) =
                await FeedService.Feed.VideoDetailProbeAsync(id, CancellationToken.None);
            SharedVideo video = takenDown || card is null
                ? SharedVideo.TakenDown(id)
                : SharedVideo.From(card);
            _cache[id] = video;
            return video;
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 消息视频详情取失败 " + ex.GetType().Name + " · " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 幕外那页去装上下文里的下一条（按刚走过的方向），静音起播预热。
    /// 换台/离开之后回来的那些一律丢掉（代次对不上）。
    /// </summary>
    private async Task PrepareBackAsync(int direction)
    {
        if (_left)
        {
            return;
        }

        int target = _index + direction;
        if (target < 0 || target >= _context.Count)
        {
            return;
        }

        int version = ++_prepareVersion;
        SharedVideoRef reference = _context[target];
        SharedVideo? video = await LoadVideoAsync(reference.VideoId);
        if (_left || version != _prepareVersion || _switching || _board is not null
            || video is null || target != _index + direction)
        {
            return;
        }

        if (!string.Equals(_backVideo.Id, video.Id, StringComparison.Ordinal))
        {
            BindStage(_backStage, video, reference.ReviewArgs, standby: true);
            _backVideo = video;
        }

        ParkBack(1);
    }

    /// <summary>把一条视频的全部依赖属性落到舞台上（Source 放在 Music 之后，避免图文帖串上一帖的歌）。</summary>
    private static void BindStage(MfStageControl stage, SharedVideo video, SharedReviewArgs? review, bool standby)
    {
        stage.Standby = standby;
        stage.ItemId = video.Id;
        stage.Qualities = video.Qualities;
        stage.Music = video.Music;
        stage.Cover = video.Cover;
        stage.VideoWidth = video.Width;
        stage.VideoHeight = video.Height;
        stage.Author = video.Author;
        stage.TimeText = video.TimeText;
        stage.Desc = video.Desc;
        stage.Avatar = video.Avatar;
        stage.DiggText = video.DiggText;
        stage.CommentText = video.CommentText;
        stage.CollectText = video.CollectText;
        stage.ShareText = video.ShareText;
        stage.DiggRaw = video.Digg;
        stage.CommentRaw = video.Comment;
        stage.CollectRaw = video.Collect;
        stage.ShareRaw = video.Share;
        stage.Source = video.Source;

        // 来源评论跟着这一条走：有就置顶到评论列表最上面（接口没回这条时用消息自带内容兜底），没有就清掉
        if (review is null)
        {
            stage.ClearPinnedComment();
        }
        else
        {
            stage.SetPinnedComment(review.CommentId, review.Author, review.Text, review.ImageUrl);
        }
    }

    /// <summary>换台动效：旧页朝方向反侧滑出，新页从方向侧滑入，中途露 12px 舞台底色。</summary>
    private bool StartSwitch(int direction)
    {
        ParkBack(direction);

        var incoming = _backStage;
        var outgoing = _frontStage;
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
            if (ReferenceEquals(_board, board))
            {
                _board = null;
            }

            FinishSwitch(outgoing, incoming, direction);
        };
        _board = board;
        board.Begin();
        return true;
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

    /// <summary>收尾：旧页下场（静音停播、挪回台下基准位），场上/幕外对调，再接续预热。</summary>
    private void FinishSwitch(MfStageControl outgoing, MfStageControl incoming, int direction)
    {
        bool commentsOpen = outgoing.IsCommentsPaneOpen;

        outgoing.Standby = true;
        ((TranslateTransform)outgoing.RenderTransform).Y = 0;

        (_frontStage, _backStage) = (incoming, outgoing);
        (_frontVideo, _backVideo) = (_backVideo, _frontVideo);
        _switching = false;

        // 评论面板的开合跟着换到新的一页：开着就继续开着（面板内会按新 ItemId 重取）
        if (commentsOpen)
        {
            _frontStage.OpenCommentsPanel();
        }
        else
        {
            _frontStage.CloseCommentsPanel();
        }

        // 幕后那页停在台下（朝下的那一侧——朝上会探进上面的来源评论行）
        ParkBack(1);
        SetStageClip(false);
        _ = PrepareBackAsync(direction);
    }

    private void ParkBack(int direction)
    {
        double offset = Offset();
        ((TranslateTransform)_backStage.RenderTransform).Y = direction >= 0 ? offset : -offset;
    }

    private double Offset() => (Host.ActualHeight > 0 ? Host.ActualHeight : 640) + CardGap;

    /// <summary>滑页动效的裁剪开关：动效期间两页会滑出舞台边界，必须裁；静止时关掉省合成成本。</summary>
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

    private void OnFrontEnded(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _frontStage))
        {
            return;
        }

        _ = SwitchAsync(1);
    }

    private void OnFrontWheelRolled(object? sender, int delta)
    {
        if (!ReferenceEquals(sender, _frontStage))
        {
            return;
        }

        RollWheel(delta);
    }

    /// <summary>滚轮在视频区上下翻消息上下文里的分享视频；右侧评论面板上的滚轮留给评论列表。</summary>
    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
    {
        base.OnPointerWheelChanged(e);

        var point = e.GetCurrentPoint(_frontStage);
        if (_frontStage.IsCommentsPaneOpen
            && point.Position.X >= _frontStage.ActualWidth - _frontStage.CommentsPaneWidth)
        {
            return;
        }

        e.Handled = true;
        RollWheel(point.Properties.MouseWheelDelta);
    }

    /// <summary>换台那一滚：图文层截住滚轮之后也是走这里，攒格与冷却只有这一份。</summary>
    private void RollWheel(int delta)
    {
        if (_context.Count <= 1)
        {
            return;
        }

        if (_switching || _board is not null || _frontStage.IsSwitching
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
        int direction = _wheelAccumulator > 0 ? -1 : 1;
        _wheelAccumulator = 0;
        _ = SwitchAsync(direction);
    }

    private void OnBackClick(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack)
        {
            Frame.GoBack();
        }
        else
        {
            Frame.Navigate(typeof(ForYouPage));
        }
    }
}
