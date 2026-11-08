using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.Foundation;
using WinDouYin.Contracts;
using WinDouYin.Service;

namespace WinDouYin.Views;

public sealed record SharedReviewArgs(string Text, string Author, string CommentId, string ImageUrl = "", string AuthorSecUid = "");

/// <summary>消息上下文里的一条分享视频：详情页的上一/下一列表按它走（ReviewArgs 只对 105 评论分享卡非空）。</summary>
public sealed record SharedVideoRef(string VideoId, SharedReviewArgs? ReviewArgs);

public sealed record SharedVideoArgs(
    VideoEntry Video, SharedReviewArgs? Review = null, IReadOnlyList<SharedVideoRef>? Context = null)
{
    public SharedVideoArgs() : this(VideoEntry.Empty)
    {
    }

    /// <summary>
    /// 入口默认是否展开评论：只有消息分享卡传 true，其余入口默认收起。
    /// 用户手动开/关过之后以共享设置里的记忆为准，手动选择覆盖入口默认。
    /// </summary>
    public bool OpenComments { get; init; }

    /// <summary>
    /// 入口强制展开评论（@我的通知）：本条的意义就是那条评论，压过共享设置里记着的开合。
    /// 进页后用户仍可按 × 收起，记忆照旧只由手动那一下写。
    /// </summary>
    public bool RevealComments { get; init; }

    /// <summary>
    /// 作者作品入口：非空＝这一页是「作者作品」二级页，右缘刻度条与换台上下文都换成该作者的作品
    /// （<c>aweme/post</c>，一页 18、走到末尾续页）。空串＝普通入口（消息分享 / 搜索 / 主页 / 音乐 / 短剧），
    /// 行为与以前一模一样。
    /// </summary>
    public string AuthorSecUid { get; init; } = string.Empty;
}

/// <summary>面板向宿主请求打开分享卡时携带的数据；Context 是当前会话里已加载的分享视频顺序。</summary>
public sealed record ShareOpenEventArgs(
    string VideoId, SharedReviewArgs? ReviewArgs = null, IReadOnlyList<SharedVideoRef>? Context = null);

/// <summary>
/// 聊天分享卡的视频详情页：双页轮换直接用标准 <see cref="VideoPage"/>（和推荐页同一种舞台），
/// 本页只负责把详情数据与来源评论接上。由主窗口 ContentFrame 导航进来（不另开窗口）。
/// 页面在 Frame 里缓存：离场时显式 Suspend 两页（释放播放源），回场先 Bind 再 Resume，只装新条目一次。
/// </summary>
public sealed partial class SharedVideoPage : Page, INotifyPropertyChanged
{
    private const int WheelNotch = 120;
    private const long WheelCooldownMs = 260;

    /// <summary>两张卡之间的舞台底色缝，与推荐页一致。</summary>
    private const double CardGap = 12;

    private const double SwitchMilliseconds = 250;

    private readonly List<SharedVideoRef> _context = [];
    private readonly Dictionary<string, VideoEntry> _cache = new(StringComparer.Ordinal);

    private SharedVideoArgs _args = new(VideoEntry.Empty);
    private int _index;
    private int _wheelAccumulator;
    private long _lastSwitchMs;
    private bool _switching;
    private int _switchVersion;
    private bool _left;

    /// <summary>TryOpenComments 在 ItemId 落位前的重试计数（见 <see cref="TryOpenComments"/>）。</summary>
    private int _openCommentsAttempts;

    /// <summary>场上的那页。</summary>
    private VideoPage _frontStage = null!;

    /// <summary>幕外那页：装着下一/上一条、静音预热好等着上场。</summary>
    private VideoPage _backStage = null!;

    private VideoEntry _frontVideo = VideoEntry.Empty;
    private VideoEntry _backVideo = VideoEntry.Empty;

    /// <summary>滑页动效；持有引用防止被 GC 收走后动画中途停住。</summary>
    private Storyboard? _board;

    /// <summary>预热代次：换台/离开时 +1，作废还在取详情的幕外装载。</summary>
    private int _prepareVersion;

    /// <summary>历史链上的上一条：pre_item_id 照本次来访的浏览顺序串。</summary>
    private string _historyPrevId = "";

    /// <summary>「作者作品」二级页：非空时播放列表按这个人的作品走（推荐页作者作品栏 push 进来的那一趟）。</summary>
    private string _authorSecUid = string.Empty;

    /// <summary>作者作品的第一页一进来连取几页：尽量把"正在放的那条"对上号，刻度条一亮就在正确的位置。</summary>
    private const int AuthorFirstPages = 3;

    private const int AuthorPageSize = 18;

    private long _authorCursor;
    private bool _authorHasMore;
    private bool _authorLoading;

    /// <summary>滚到已取到的末尾时记下方向：续页回来接上了就补这一格（0＝没有待补的）。</summary>
    private int _authorMorePending;

    /// <summary>
    /// 全应用共享的设置视图模型：播放页背景板那层材质经它 x:Bind（与推荐页、<see cref="VideoPage.Settings"/>
    /// 同一个实例）。本页自己不写这枚值，只把它接到 <see cref="Controls.StageBackdropLayer"/>。
    /// </summary>
    public ViewModels.SettingsViewModel Settings { get; } = ((App)Application.Current).ViewModel;

    public SharedVideoPage()
    {
        InitializeComponent();
        _frontStage = StageA;
        _backStage = StageB;
#if HAS_UNO
        // Skia 档的 Control.OnPointerWheelChanged 是空实现，重写永远不会被调，只能挂路由事件
        PointerWheelChanged += OnWheel;
        // 同 ForYouPage：Uno 不登记 <Grid.Clip> 里那枚具名几何，字段为 null，缺就自造一枚。
        HostClip ??= new RectangleGeometry();
#endif

        // 幕外那页一开始就摆到台下（不用 Collapsed：让播放表面保持活着，预热才有地方落）
        ParkBack(1);
        SetStageClip(false);

        StageA.Ended += OnFrontEnded;
        StageB.Ended += OnFrontEnded;
        StageA.WheelRolled += OnFrontWheelRolled;
        StageB.WheelRolled += OnFrontWheelRolled;
        StageA.SwitchRequested += OnFrontSwitchRequested;
        StageB.SwitchRequested += OnFrontSwitchRequested;

        // 点作者头像 → 用本页的 Frame 开用户主页（两页轮流上场，所以两边都挂）
        StageA.AuthorOpenRequested += (_, e) => UserProfilePage.Open(Frame, e.SecUid, e.Nickname);
        StageB.AuthorOpenRequested += (_, e) => UserProfilePage.Open(Frame, e.SecUid, e.Nickname);
        // 评论区里点头像/昵称 → 同一个主页入口
        StageA.CommentUserOpenRequested += (_, e) => UserProfilePage.Open(Frame, e.SecUid, e.Nickname);
        StageB.CommentUserOpenRequested += (_, e) => UserProfilePage.Open(Frame, e.SecUid, e.Nickname);
        StageA.MusicOpenRequested += (_, e) => MusicDetailPage.Open(Frame, e.MusicId);
        StageB.MusicOpenRequested += (_, e) => MusicDetailPage.Open(Frame, e.MusicId);

        // 右缘那列播放列表刻度条：钉在本页上（不跟着两页滑），所以只有一枚，点一杠直接交给宿主。
        // 第一个参数点名写死（不叫 _）：这里要扔掉 SwitchToIndex 那发 Task，`_ =` 得是真丢弃、不能撞上同名参数。
        // 右侧「上下按钮」那一档：两枚箭头只报方向，换台仍走下面那条滚轮/键盘路径。
        Steps.DirectionRequested += OnPlaylistStepRequested;
        Playlist.MarkClicked += (object? origin, int index) => _ = SwitchToIndex(index);

        // Esc 退回上一级：只在作者作品二级页认（普通入口的 Esc 不归本页）
        AddHandler(PreviewKeyDownEvent, new KeyEventHandler(OnPageKeyDown), true);

        // 清屏只有舞台知道，这一列画在舞台之外看不见，得跟着收。只认前台那页的：
        // 幕外页留的是它上一次上场时的旧档，拿它说话会把正在放的那一页摆错。
        // 评论面板的开合不用递：面板在缩进后的舞台里挤压，碰不到这一列。
        StageA.ClearedChanged += (_, cleared) =>
        {
            if (ReferenceEquals(_frontStage, StageA))
            {
                SyncEdgeChrome(cleared);
            }
        };
        StageB.ClearedChanged += (_, cleared) =>
        {
            if (ReferenceEquals(_frontStage, StageB))
            {
                SyncEdgeChrome(cleared);
            }
        };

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
        _openCommentsAttempts = 0;
        Args = args;

        // 作者作品二级页：这一趟的播放列表按该作者的作品走（普通入口是空串，后面一切照旧）
        _authorSecUid = args.AuthorSecUid;
        _authorCursor = 0;
        _authorHasMore = args.AuthorSecUid.Length > 0;
        _authorLoading = false;
        _authorMorePending = 0;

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

        // 舞台：场上那页直接落位，幕外那页先清空（缓存页上可能还挂着上一次来访的条目）。
        // 顺序很重要：Bind 在 Suspend 期间只落属性不开源，Resume 再按新属性装一次，只开一路。
        _frontVideo = args.Video;
        _backVideo = VideoEntry.Empty;
        BindStage(_frontStage, args.Video, args.Review, standby: false);
        BindStage(_backStage, VideoEntry.Empty, null, standby: true);
        ((TranslateTransform)_frontStage.RenderTransform).Y = 0;
        ParkBack(1);
        ReportHistory(args.Video);

        _frontStage.Resume();
        _backStage.Resume();

        // 用户记忆/入口默认要求收起时，把缓存页上一次留下的展开状态也收掉；
        // 要展开的那一路交给 TryOpenComments（等 DPs 落位后再开）。
        if (!args.RevealComments && !(SavedCommentsOpen() ?? args.OpenComments))
        {
            _frontStage.CloseCommentsPanel();
            _backStage.CloseCommentsPanel();
        }

        UpdatePlaylistRail();

        _ = PrepareBackAsync(1);

        // 作者作品二级页：把播放列表整本换成该作者的作品（先连取几页，让正在放的那条对上号）。
        // 舞台已经在放 Args.Video 了，这一发只在后面铺列表，不挡画面。
        if (_authorSecUid.Length > 0)
        {
            _ = LoadAuthorWorksAsync(_authorSecUid, reset: true, AuthorFirstPages);
        }

        // 等 DPs 落下去再开评论，否则 MfStageControl 还拿着空 ItemId。
        DispatcherQueue.TryEnqueue(TryOpenComments);

        // 进页把键盘交给场上那页：焦点落在 VideoPage 上，方向键才会经过它的 PreviewKeyDown。
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_left)
            {
                _frontStage.Focus(FocusState.Programmatic);
            }
        });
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

        // 页面留在 Frame 缓存里：两页的播放源与订阅当场松掉，回来再按新条目重装
        _frontStage.Suspend();
        _backStage.Suspend();

        base.OnNavigatedFrom(e);
    }

    private void TryOpenComments()
    {
        if (_left)
        {
            return;
        }

        if (string.IsNullOrEmpty(_frontStage.ItemId))
        {
            // Bind 写在 x:Bind 把 ItemId 落下来之前：条目还没换过来的这一发什么也开不了。
            // 隔 50ms 再问，最多 20 次（约一秒）；真没有条目就自然停。
            if (_openCommentsAttempts++ < 20)
            {
                _ = RetryOpenCommentsAsync();
            }

            return;
        }

        _openCommentsAttempts = 0;

        // 手动记忆优先于入口默认；没有记忆时才看消息分享卡那枚 true。@ 通知的强制档压在两者之上。
        if (!Args.RevealComments && !(SavedCommentsOpen() ?? Args.OpenComments))
        {
            _frontStage.CloseCommentsPanel();
            return;
        }

        // 已经开着就别再调 OpenCommentsPanel：那会按“账面不是这一条”重取第一页，
        // 把 SwitchItem 刚发起的那一路顶掉。
        if (!_frontStage.IsCommentsPaneOpen)
        {
            _frontStage.OpenCommentsPanel();   // 来源评论已在 BindStage 里置顶
        }
    }

    private async Task RetryOpenCommentsAsync()
    {
        await Task.Delay(50);
        TryOpenComments();
    }

    /// <summary>用户手动开/关过的评论面板状态；null = 还没选过（按入口默认）。</summary>
    private static bool? SavedCommentsOpen() =>
        (Application.Current as App)?.ViewModel.AppSettingsVM.CommentsPaneOpen;

    /// <summary>
    /// 浏览即发：轮到一条就往 history/write 记一发（pre_item_id 照本次来访的浏览顺序串）。
    /// 与推荐页 <see cref="ForYouPage"/> 同一套：只认"罐里有会话 + 服务端没说没登录"，
    /// 写失败不打扰界面（历史是背景账），留一行日志。
    /// </summary>
    private void ReportHistory(VideoEntry video)
    {
        string pre = _historyPrevId;
        _historyPrevId = video.Id;
        if (video.Id.Length == 0 || video.AuthorId.Length == 0
            || !Douyin.Feed.IsLoggedIn || Douyin.Feed.LoginVerified == false)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Douyin.Feed.HistoryWriteAsync(video.Id, video.AuthorId, pre, CancellationToken.None);
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 历史写抛了 " + ex.GetType().Name + " · " + ex.Message);
            }
        });
    }

    /// <summary>右缘那列播放列表刻度条：这一组共几条、在放第几条。这一枚钉在页面上、不在两张视频页里，
    /// 所以一次只刷一处。上下文里只带 <c>VideoId</c>：没有作者与标题，短名不给（杠上只报「第 N 条」，不编名字）；
    /// 也没有封面与播放地址，悬停那张卡就不摆（缺项比假项好）。
    /// 赞与藏按 id 问得到本会话那两本账，照递。</summary>
    private void UpdatePlaylistRail()
    {
        // 换条了就把手里的卡收掉（这一页没有卡，把刻度条的悬停账清干净就够）
        Playlist.CancelHover();
        Playlist.SetPlaylist(
            _context.Count,
            _index,
            liked: i => VideoPage.IsLikedInSession(_context[i].VideoId),
            collected: i => VideoPage.IsCollectedInSession(_context[i].VideoId));
    }

    // ===== 作者作品二级页：视频列表换成该作者的作品 =====

    /// <summary>
    /// 取该作者的作品铺进上下文（<c>aweme/post</c>，一页 18）。
    /// <para><paramref name="reset"/>＝刚进页：新建一本，连取 <paramref name="maxPages"/> 页，
    /// 直到把"正在放的那条"对上号（对上了刻度条一亮就在正确位置），**取齐了再一次性换掉**旧账——
    /// 中途用户滚轮换台，走的还是原来那本，不会出现"账已清空、索引悬空"的那一拍。</para>
    /// <para>不 reset＝滚到已取到的末尾时续一页，直接接在账尾；整卡顺手塞进 <see cref="_cache"/>，
    /// 换台不必再为每一条打一发详情（这一发已经把播放地址给全了）。</para>
    /// </summary>
    private async Task LoadAuthorWorksAsync(string secUid, bool reset, int maxPages)
    {
        if (_authorLoading || _left)
        {
            return;
        }

        _authorLoading = true;
        try
        {
            List<SharedVideoRef> fresh = reset ? [] : _context;
            if (reset)
            {
                _authorCursor = 0;
                _authorHasMore = true;
            }

            for (int page = 0; page < maxPages && _authorHasMore; page++)
            {
                long cursor = _authorCursor;
                UserPostPage result = await Task.Run(
                    () => Douyin.Feed.UserPostsAsync(secUid, cursor, AuthorPageSize, CancellationToken.None));

                // 页面被别的入口复用、或者人已经走开：这一发作废（作者换了 / 页面离场）
                if (_left || !string.Equals(_authorSecUid, secUid, StringComparison.Ordinal))
                {
                    return;
                }

                _authorCursor = result.MaxCursor;
                _authorHasMore = result.HasMore;

                foreach (VideoCard card in result.Items)
                {
                    // 这一本账要"点一下就播"：没有直链的（图文帖）列进来只会点了没反应
                    if (card.Id.Length == 0 || card.Play.Length == 0 || FindRef(fresh, card.Id) >= 0)
                    {
                        continue;
                    }

                    _cache[card.Id] = VideoEntry.From(card);
                    fresh.Add(new SharedVideoRef(card.Id, null));
                }

                if (FindRef(fresh, Args.Video.Id) >= 0)
                {
                    break;   // 正在放的那条已经对上号，后面的等续页
                }
            }

            int at = FindRef(fresh, Args.Video.Id);
            if (at < 0 && reset)
            {
                // 老视频不在这几页里（作者作品多、它排在后面）：顶到最前，画面不动、刻度条亮第一根
                fresh.Insert(0, new SharedVideoRef(Args.Video.Id, Args.Review));
                at = 0;
            }

            if (reset)
            {
                _context.Clear();
                _context.AddRange(fresh);
            }

            if (at >= 0)
            {
                _index = at;
            }

            UpdatePlaylistRail();

            // 幕外那页照新上下文预热下一条（正在滑页/切条时让那次收尾自己算）
            if (!_switching && _board is null)
            {
                _ = PrepareBackAsync(1);
            }

            // 上一次滚到末尾那一下，用户其实是想换条：这一页接上了就补给他，不用再滚第二下
            if (_authorMorePending != 0)
            {
                int direction = _authorMorePending;
                _authorMorePending = 0;
                if (_index + direction >= 0 && _index + direction < _context.Count)
                {
                    _ = SwitchAsync(direction);
                }
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 作者作品取数抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            _authorLoading = false;
        }
    }

    private static int FindRef(List<SharedVideoRef> list, string id)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].VideoId, id, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Esc 退回上一级（只在作者作品二级页认；别的入口 Esc 仍归舞台/别处）。</summary>
    private void OnPageKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_authorSecUid.Length > 0 && e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            if (Frame.CanGoBack)
            {
                Frame.GoBack();
            }
        }
    }

    /// <summary>刻度条那一杠 = 上下文里第 index 条。本页只有相对切换，绝对落位换算成方向差递给它；
    /// 同值与越界在这里挡掉——SwitchAsync 拿到 0 会"切到自己"那一发白走一遍。</summary>
    private Task SwitchToIndex(int index) =>
        index >= 0 && index < _context.Count && index != _index
            ? SwitchAsync(index - _index)
            : Task.CompletedTask;

    /// <summary>连播（Stage.Ended 只在开了连播时抛）和滚轮都走这里：在消息上下文里前后切。</summary>
    private async Task SwitchAsync(int direction)
    {
        if (_switching || _left || _board is not null)
        {
            return;
        }

        int target = _index + direction;
        if (target < 0)
        {
            return;
        }

        if (target >= _context.Count)
        {
            // 作者作品二级页：走到已取到的末尾就再取一页，回来补这一格
            if (_authorSecUid.Length > 0 && _authorHasMore && !_authorLoading)
            {
                _authorMorePending = direction;
                _ = LoadAuthorWorksAsync(_authorSecUid, reset: false, maxPages: 1);
            }

            return;
        }

        _switching = true;
        _prepareVersion++;   // 还在飞的幕外预热作废，别让它改到这次要用的那页
        int version = ++_switchVersion;
        bool sliding = false;
        SharedVideoRef reference = _context[target];
        try
        {
            VideoEntry? video = await LoadVideoAsync(reference.VideoId);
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
            UpdatePlaylistRail();
            Args = new SharedVideoArgs(video, reference.ReviewArgs, _context)
            {
                OpenComments = Args.OpenComments,

                // 作者身份要跟着走：作者作品二级页里换条只是换视频，播放列表还是这个人的
                AuthorSecUid = _authorSecUid,
            };
            ReportHistory(video);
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

    private async Task<VideoEntry?> LoadVideoAsync(string id)
    {
        if (_cache.TryGetValue(id, out VideoEntry? cached))
        {
            return cached;
        }

        try
        {
            (VideoCard? card, bool takenDown) =
                await Douyin.Feed.VideoDetailProbeAsync(id, CancellationToken.None);
            VideoEntry video = takenDown || card is null
                ? VideoEntry.TakenDown(id)
                : VideoEntry.From(card);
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
        VideoEntry? video = await LoadVideoAsync(reference.VideoId);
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

    /// <summary>把一条视频交给标准舞台页。</summary>
    private static void BindStage(VideoPage stage, VideoEntry video, SharedReviewArgs? review, bool standby)
    {
        stage.Standby = standby;
        stage.Bind(video);

        // 来源评论跟着这一条走：有就置顶到评论列表最上面（接口没回这条时用消息自带内容兜底），没有就清掉
        if (review is null)
        {
            stage.ClearPinnedComment();
        }
        else
        {
            stage.SetPinnedComment(review.CommentId, review.Author, review.Text, review.ImageUrl, review.AuthorSecUid);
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

            if (!_left)
            {
                FinishSwitch(outgoing, incoming, direction);
            }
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
    private void FinishSwitch(VideoPage outgoing, VideoPage incoming, int direction)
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

        // 刻度条钉在页面上，两张页轮流上场：落位之后按新前台那一页的清屏档重摆一次
        // （幕外页留的是它上次上场的旧档，那一发事件不该说话）。
        SyncEdgeChrome(_frontStage.IsCleared);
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
        // 临时探针（查"动图播完不推进"）
        MfLog.Write($"app: 分享页收到 Ended 前场={ReferenceEquals(sender, _frontStage)}");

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

    /// <summary>
    /// 键盘上下键换条：与滚轮同一套护栏（换台动效里、条与条之间那点冷却都不接），
    /// 但方向是明确的——上键 = 上一条，下键 = 下一条，不攒格。
    /// </summary>
    private void OnFrontSwitchRequested(object? sender, int direction)
    {
        if (!ReferenceEquals(sender, _frontStage))
        {
            return;
        }

        if (_switching || _board is not null || _frontStage.IsSwitching
            || Environment.TickCount64 - _lastSwitchMs < WheelCooldownMs)
        {
            return;
        }

        _lastSwitchMs = Environment.TickCount64;
        _ = SwitchAsync(direction);
    }

    /// <summary>右侧「上下按钮」档：与键盘上下键同一条换台路，但不带 sender 守卫——
    /// 按钮挂在宿主页的 Pane 里、不是 VideoPage，OnFrontSwitchRequested 只认前台那一页。</summary>
    private void OnPlaylistStepRequested(object? sender, int direction)
    {
        if (_switching || _board is not null || _frontStage.IsSwitching
            || Environment.TickCount64 - _lastSwitchMs < WheelCooldownMs)
        {
            return;
        }

        _lastSwitchMs = Environment.TickCount64;
        _ = SwitchAsync(direction);
    }

    /// <summary>清屏那一档：刻度条与上下按钮一起收；两层容器的显隐仍由 VM 按档位管。</summary>
    private void SyncEdgeChrome(bool cleared)
    {
        Playlist.ChromeHidden = cleared;
        Steps.ChromeHidden = cleared;
    }

    /// <summary>滚轮在视频区上下翻消息上下文里的分享视频；右侧评论面板上的滚轮留给评论列表。</summary>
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
}
