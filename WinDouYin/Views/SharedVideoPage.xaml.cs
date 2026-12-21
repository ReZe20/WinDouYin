using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.Foundation;
using WinDouYin.Contracts;
using WinDouYin.Controls;
using WinDouYin.Service;

namespace WinDouYin.Views;

public sealed record SharedReviewArgs(string Text, string Author, string CommentId, string ImageUrl = "", string AuthorSecUid = "");

/// <summary>
/// 消息上下文里的一条分享视频：详情页的上一/下一列表按它走（ReviewArgs 只对 105 评论分享卡非空）。
/// Title/Cover/Author 是消息正文自带的元数据兜底，本地已保存的旧账缺字段时拼 VideoEntry 用。
/// </summary>
public sealed record SharedVideoRef(
    string VideoId, SharedReviewArgs? ReviewArgs,
    string Title = "", string Cover = "", string Author = "");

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

    /// <summary>
    /// 合集入口：非空＝这一页是「合集」二级页，换台上下文换成该合集的逐集（<c>mix/aweme</c>，
    /// 一页 15；续页 cursor 是「已消费集数」，不是时间戳）。
    /// <para><see cref="MixEpisode"/> 是进页时正在放的这一条在该合集的集号（1 基，来自卡片的
    /// <c>mix_info.statis.current_episode</c>）；<see cref="MixTotal"/> 是合集总集数
    /// （<c>statis.updated_to_episode</c>），用来把刻度条先铺到位——没取回来的格子留空。</para>
    /// <para>换条之后 <see cref="SharedVideoArgs"/> 不再带这三项：合集身份记在页面自己的字段上，
    /// 换到的每一条视频卡片自带 mix_info（见 <see cref="VideoEntry.MixTitle"/>）。</para>
    /// </summary>
    public string MixId { get; init; } = string.Empty;

    public int MixEpisode { get; init; }

    public int MixTotal { get; init; }

    /// <summary>
    /// 合集入口已经取好的当前页（<c>mix/aweme</c> 一发）：从主页/收藏的合集卡进来时，
    /// 那一发本来就要取（要拿第一集才能开播），顺手带给合集页填格 + 塞缓存，
    /// 免得它为了同一页再打一发。普通入口为 null。
    /// </summary>
    public IReadOnlyList<MixEpisode>? MixSeed { get; init; }

    /// <summary>
    /// 进页就展开右侧面板的「合集」页：从主页/收藏的合集卡进来时置 true——用户点的是合集，
    /// 右边那本目录应当当场铺开（等 ItemId 落位后调 <see cref="VideoPage.OpenMixPanel"/>，
    /// 见 <c>TryOpenMixPanel</c>）。普通入口 false，评论那套开合逻辑照旧。
    /// </summary>
    public bool AutoOpenMix { get; init; }

    /// <summary>来源会话 ID（消息分享卡入口带进来）；上下文上一/下一靠它查本地自动保存的副本。</summary>
    public string ConversationId { get; init; } = string.Empty;
}

/// <summary>面板向宿主请求打开分享卡时携带的数据；Context 是当前会话里已加载的分享视频顺序。</summary>
public sealed record ShareOpenEventArgs(
    string VideoId, SharedReviewArgs? ReviewArgs = null, IReadOnlyList<SharedVideoRef>? Context = null,
    string ConversationId = "");

/// <summary>
/// 聊天分享卡的视频详情页：双页轮换直接用标准 <see cref="VideoPage"/>（和推荐页同一种舞台），
/// 本页只负责把详情数据与来源评论接上。由主窗口 ContentFrame 导航进来（不另开窗口）。
/// 页面在 Frame 里缓存：离场时显式 Suspend 两页（释放播放源），回场先 Bind 再 Resume，只装新条目一次。
/// </summary>
public sealed partial class SharedVideoPage : Page, INotifyPropertyChanged
{
    /// <summary>
    /// 从一条「在某个合集里」的视频进合集二级页（各宿主的统一入口）。
    /// 集号/总集数取条目自带的 <c>mix_info</c>，进页就落在它自己的位置上；
    /// 名字/封面那一发不必打，条目已经带着。
    /// </summary>
    public static void OpenMix(Frame frame, VideoEntry video, string mixId)
    {
        if (mixId.Length == 0 || video.Id.Length == 0)
        {
            return;
        }

        var args = new SharedVideoArgs(video)
        {
            MixId = mixId,
            MixEpisode = video.MixEpisode,
            MixTotal = video.MixTotal,
            AutoOpenMix = true,   // 从合集卡进来的：右边那本目录当场铺开
        };

        if (!frame.Navigate(typeof(SharedVideoPage), args))
        {
            MfLog.Write("app: 合集页导航失败 " + mixId);
        }
    }

    private const int WheelNotch = 120;
    private const long WheelCooldownMs = 260;

    /// <summary>两张卡之间的舞台底色缝，与推荐页一致。</summary>
    private const double CardGap = 12;

    private const double SwitchMilliseconds = 250;

    private readonly List<SharedVideoRef> _context = [];
    private readonly Dictionary<string, VideoEntry> _cache = new(StringComparer.Ordinal);
    private string _conversationId = string.Empty;

    private SharedVideoArgs _args = new(VideoEntry.Empty);
    private int _index;
    private int _wheelAccumulator;
    private long _lastSwitchMs;
    private bool _switching;
    private int _switchVersion;
    private bool _left;

    /// <summary>TryOpenComments 在 ItemId 落位前的重试计数（见 <see cref="TryOpenComments"/>）。</summary>
    private int _openCommentsAttempts;

    /// <summary>这一趟要不要进门就展开右侧「合集」页（从主页/收藏的合集卡进来时 true）。</summary>
    private bool _autoOpenMix;

    /// <summary>TryOpenMixPanel 在 ItemId 落位前的重试计数（见 <see cref="TryOpenMixPanel"/>）。</summary>
    private int _openMixAttempts;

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

    /// <summary>幕外那页是不是已拆台（无源、无管线）。省内存档下常驻拆台，换台时才架回来。</summary>
    private bool _backTornDown;

    /// <summary>省内存档：只留一条播放管线。口径与推荐页换台同一枚（见 <see cref="MemoryHost.SinglePipeline"/>）。</summary>
    private static bool SinglePipeline => MemoryHost.SinglePipeline;

    /// <summary>历史链上的上一条：pre_item_id 照本次来访的浏览顺序串。</summary>
    private string _historyPrevId = "";

    /// <summary>「作者作品」二级页：非空时播放列表按这个人的作品走（推荐页作者作品栏 push 进来的那一趟）。</summary>
    private string _authorSecUid = string.Empty;

    /// <summary>
    /// 「合集」二级页：非空时播放列表按这个合集的逐集走（信息区那行合集点进来的那一趟）。
    /// 与作者作品那本账的区别是**稀疏**：按集号铺格，没取回来的格子 VideoId 留空，
    /// 当前这条落在自己的集号上（不用"从第 1 集翻到第 100 集"）。
    /// </summary>
    private string _mixId = string.Empty;

    /// <summary>合集总集数（刻度条先铺到这么多格）。0 = 不知道，退化成"只铺当前这一格"。</summary>
    private int _mixTotal;

    /// <summary>已经填过的集号（1 基）。换台到空格时靠它判断要不要去取那一页。</summary>
    private readonly HashSet<int> _mixLoaded = [];

    /// <summary>合集的取页是否在飞（一页 15 集，~1.2MB，连滚时别叠着发）。</summary>
    private bool _mixLoading;

    /// <summary>取自的页码（-1 = 没有待补的）：用户在未加载的格子上滚了一下 / 点了刻度条，
    /// 那一页回来之后自动补这一格。</summary>
    private int _mixPendingIndex = -1;

    /// <summary>合集一页多少集：官方 <c>mix/aweme</c> 实录 count=20 回 15 条，页首按 15 对齐最稳。</summary>
    private const int MixPageSize = 15;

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
        }
    }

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

        // 右侧「合集」页点了某一集：按集号在本页上下文里跳（合集模式下那一格可能还没取，SwitchToIndex 会先取页）
        StageA.MixEpisodeSelected += (_, e) => OnMixEpisodeSelected(e.Card);
        StageB.MixEpisodeSelected += (_, e) => OnMixEpisodeSelected(e.Card);

        // 右缘那列播放列表刻度条：钉在本页上（不跟着两页滑），所以只有一枚，点一杠直接交给宿主。
        // 第一个参数点名写死（不叫 _）：这里要扔掉 SwitchToIndex 那发 Task，`_ =` 得是真丢弃、不能撞上同名参数。
        // 右侧「上下按钮」那一档：两枚箭头只报方向，换台仍走下面那条滚轮/键盘路径。
        Steps.DirectionRequested += OnPlaylistStepRequested;
        Playlist.MarkClicked += (object? origin, int index) => _ = SwitchToIndex(index);

        // Esc 退回上一级：只在作者作品二级页认（普通入口的 Esc 不归本页）
        AddHandler(PreviewKeyDownEvent, new KeyEventHandler(OnPageKeyDown), true);

        // 沉浸（程序内全屏）时右缘那条播放列表带整条收起（与另外三个播放页同一条口径）。
        // 本页不是常驻缓存页（NavigationCacheMode=Enabled），静态事件在 Unloaded 成对退订。
        Loaded += (_, _) =>
        {
            Chrome.ImmersiveChanged -= OnPlaylistImmersiveChanged;
            Chrome.ImmersiveChanged += OnPlaylistImmersiveChanged;
            SyncPlaylistPaneForImmersive(Chrome.Immersive);
        };
        Unloaded += (_, _) => Chrome.ImmersiveChanged -= OnPlaylistImmersiveChanged;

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
        _conversationId = args.ConversationId;
        Args = args;

        // 作者作品二级页：这一趟的播放列表按该作者的作品走（普通入口是空串，后面一切照旧）
        _authorSecUid = args.AuthorSecUid;
        _authorCursor = 0;
        _authorHasMore = args.AuthorSecUid.Length > 0;
        _authorLoading = false;
        _authorMorePending = 0;

        // 合集二级页：同样的入口约定（作者与合集互斥，两个都空就是普通入口）
        _mixId = args.MixId;
        _mixTotal = args.MixTotal;
        _mixLoaded.Clear();
        _mixLoading = false;
        _mixPendingIndex = -1;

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
            _context.Add(new SharedVideoRef(
                args.Video.Id, args.Review, args.Video.Desc, args.Video.Cover, args.Video.Author));
        }

        _index = _context.FindIndex(r => string.Equals(r.VideoId, args.Video.Id, StringComparison.Ordinal));
        if (_index < 0)
        {
            _context.Insert(0, new SharedVideoRef(
                args.Video.Id, args.Review, args.Video.Desc, args.Video.Cover, args.Video.Author));
            _index = 0;
        }

        // 合集：整本账换成"按集号铺格"，当前这条落在自己的集号上（上面那本是紧凑列表，这里不用）
        if (_mixId.Length > 0)
        {
            BuildMixContext(args);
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

        // 省内存档：幕外页保持拆台，真要换过去时 ArmBack 再架（多开一条就是多一份解码面，
        // 口径与推荐页 ResumePlayback 一致）。
        if (SinglePipeline)
        {
            _backTornDown = true;
        }
        else
        {
            _backStage.Resume();
            _backTornDown = false;
        }

        // 用户记忆/入口默认要求收起时，把缓存页上一次留下的展开状态也收掉；
        // 要展开的那一路交给 TryOpenComments（等 DPs 落位后再开）。
        if (!args.RevealComments && !(SavedCommentsOpen() ?? args.OpenComments))
        {
            _frontStage.CloseCommentsPanel();
            _backStage.CloseCommentsPanel();
        }

        UpdatePlaylistRail();

        // 合集二级页：取当前集所在的那一页（一页 15 集）。前后没取到的格子先留空，
        // 用户滚到那儿再补——177 集不能进页就整本拉（14MB）。
        // 入口已经带过这一页（MixSeed）时这一格就在 _mixLoaded 里，不再白发一发。
        if (_mixId.Length > 0)
        {
            if (_mixTotal <= 0)
            {
                _ = FillMixTotalAsync();
            }

            if (!_mixLoaded.Contains(_index + 1))
            {
                _ = LoadMixPageAsync(_index + 1);
            }
        }

        _ = PrepareBackAsync(1);

        // 作者作品二级页：把播放列表整本换成该作者的作品（先连取几页，让正在放的那条对上号）。
        // 舞台已经在放 Args.Video 了，这一发只在后面铺列表，不挡画面。
        if (_authorSecUid.Length > 0)
        {
            _ = LoadAuthorWorksAsync(_authorSecUid, reset: true, AuthorFirstPages);
        }

        // 等 DPs 落下去再开评论，否则 MfStageControl 还拿着空 ItemId。
        DispatcherQueue.TryEnqueue(TryOpenComments);

        // 合集卡进来的那一趟：右边那本合集目录要当场铺开。同样等 ItemId 落位（RetryOpenMixPanelAsync）；
        // 这一趟评论的自动开合让位给合集页——两者共用同一块右侧面板，最后说话的应当是合集。
        _autoOpenMix = args.AutoOpenMix && _mixId.Length > 0;
        if (_autoOpenMix)
        {
            DispatcherQueue.TryEnqueue(TryOpenMixPanel);
        }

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
        _backTornDown = true;

        base.OnNavigatedFrom(e);
    }

    private void TryOpenComments()
    {
        if (_left || _autoOpenMix)
        {
            // 合集卡那一趟右边归合集页：评论的自动开合整段让位（用户亲手点的评论按钮不受影响）。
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

    /// <summary>
    /// 合集卡进来的那一趟：等 <c>ItemId</c>（连带 MixId 绑定）落位后，把右侧面板展开并停在「合集」页。
    /// 重试节奏与 <see cref="TryOpenComments"/> 一致（50ms × 20 次）；面板没开就开、
    /// 已经开着（比如评论记忆是开）就直接切页——OpenMixPanel 两种情况都管。
    /// </summary>
    private void TryOpenMixPanel()
    {
        if (_left || !_autoOpenMix)
        {
            return;
        }

        if (string.IsNullOrEmpty(_frontStage.ItemId))
        {
            if (_openMixAttempts++ < 20)
            {
                _ = RetryOpenMixPanelAsync();
            }

            return;
        }

        _openMixAttempts = 0;
        _autoOpenMix = false;   // 只在进页那一下自动展开；换台不再抢面板
        _frontStage.OpenMixPanel();
    }

    private async Task RetryOpenMixPanelAsync()
    {
        await Task.Delay(50);
        TryOpenMixPanel();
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

    // ===== 合集二级页：按集号铺格、缺的页现取 =====

    /// <summary>
    /// 合集那本账：按集号预铺 <see cref="_mixTotal"/> 格，没取到的格子 VideoId 留空；
    /// 当前这条落在它自己的集号上 —— 刻度条一亮就在正确的位置，也不必"从第 1 集翻到第 100 集"。
    /// 总集数不知道（卡片没带 mix_info）时只铺这一格，取回一页再按回来的集号扩容。
    /// </summary>
    private void BuildMixContext(SharedVideoArgs args)
    {
        int episode = Math.Max(args.MixEpisode, 1);
        int total = Math.Max(_mixTotal, episode);
        _context.Clear();
        for (int i = 0; i < total; i++)
        {
            _context.Add(new SharedVideoRef(string.Empty, null));
        }

        // 入口顺手带过来的那一页（主页/收藏的合集卡）：直接填格 + 进缓存，别再为同一页打一发。
        // 只在"从头进"那一趟认（MixEpisode<=1）：从中间进来时那一页是别的区间，按它填会错格。
        if (args.MixSeed is { Count: > 0 } seed && args.MixEpisode <= 1)
        {
            foreach (MixEpisode one in seed)
            {
                if (one.Number <= 0 || one.Number > _context.Count || one.Card.Id.Length == 0)
                {
                    continue;
                }

                // 已经在缓存里的那条别覆盖：入口那一条可能带着来源评论（Review），
                // 被同一 id 的裸卡片顶掉，滚回来就不置顶了
                _cache.TryAdd(one.Card.Id, VideoEntry.From(one.Card));
                _context[one.Number - 1] = new SharedVideoRef(one.Card.Id, null);
                _mixLoaded.Add(one.Number);
            }
        }

        // 当前这条落在它自己的格上（seed 之后写，保证它在）
        int at = Math.Min(episode, total) - 1;
        _context[at] = new SharedVideoRef(args.Video.Id, args.Review);
        _mixLoaded.Add(at + 1);
        _index = at;
    }

    /// <summary>
    /// 取「<paramref name="episode"/> 这一集所在的那一页」填进账。页首按 <see cref="MixPageSize"/> 对齐
    /// （cursor 语义是"已消费集数"，对齐后服务端即便只认页边界也不会错位）。
    /// <para>这一发把整卡（含播放地址）都拿回来了，直接进 <see cref="_cache"/>：换到那一集不必再打一发详情。</para>
    /// <para>用户是在空格子上滚/点的（<see cref="_mixPendingIndex"/>）就先记下来，这一页回来接着补那一格。</para>
    /// </summary>
    private async Task LoadMixPageAsync(int episode)
    {
        if (_mixLoading || _left || _mixId.Length == 0 || _context.Count == 0)
        {
            return;
        }

        int pageStart = ((Math.Max(episode, 1) - 1) / MixPageSize) * MixPageSize + 1;
        _mixLoading = true;
        try
        {
            string mixId = _mixId;
            MixEpisodePage page = await Task.Run(
                () => Douyin.Feed.MixEpisodesAsync(mixId, pageStart - 1, MixPageSize, CancellationToken.None));

            // 页面被别的入口复用（换合集/离场）：这一发作废
            if (_left || !string.Equals(_mixId, mixId, StringComparison.Ordinal))
            {
                return;
            }

            foreach (MixEpisode one in page.Items)
            {
                if (one.Number <= 0)
                {
                    continue;
                }

                // 回来的集号可能比预铺的多（total 猜小了）：补格，别把这一集丢了
                while (_context.Count < one.Number)
                {
                    _context.Add(new SharedVideoRef(string.Empty, null));
                }

                int at = one.Number - 1;

                // 同上：入口那条已经带着来源评论，别被裸卡片顶掉
                _cache.TryAdd(one.Card.Id, VideoEntry.From(one.Card));
                _context[at] = new SharedVideoRef(one.Card.Id, null);
                _mixLoaded.Add(one.Number);
            }

            UpdatePlaylistRail();

            if (!_switching && _board is null)
            {
                _ = PrepareBackAsync(1);
            }

            // 滚到空格子那一下：这一页接上了就补给他，不用再滚第二下
            int pending = _mixPendingIndex;
            _mixPendingIndex = -1;
            if (pending >= 0 && pending < _context.Count && _context[pending].VideoId.Length > 0)
            {
                _ = SwitchToIndex(pending);
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 合集逐集取数抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            _mixLoading = false;
        }
    }

    /// <summary>
    /// 右侧「合集」页点了某一集：本页是合集模式（<c>_mixId</c> 非空）就按集号在稀疏账里跳——
    /// 那一格可能还没取回来，<see cref="SwitchToIndex"/> 会先取那一页；不是合集模式（消息分享 / 搜索进来的）
    /// 就把卡片插到当前条后面再跳，与本页其它入口同一本账。
    /// </summary>
    private void OnMixEpisodeSelected(VideoCard card)
    {
        if (card.Play.Length == 0 || _left)
        {
            return;
        }

        if (_mixId.Length > 0)
        {
            int at = FindRef(_context, card.Id);
            if (at >= 0)
            {
                _ = SwitchToIndex(at);
            }

            return;
        }

        _cache[card.Id] = VideoEntry.From(card);
        _context.Insert(_index + 1, new SharedVideoRef(card.Id, null));
        _ = SwitchAsync(1);
    }

    /// <summary>
    /// 总集数没随条目带过来（少数回包没给 <c>mix_info</c>）：补一发 <c>mix/detail</c>
    /// （实测 11KB，比逐集一页 1.2MB 轻得多）。拿到就把账补齐——多出来的格子留空，
    /// 刻度条与「共 N 集」这才对得上，否则只能在这一条上原地打转。
    /// </summary>
    private async Task FillMixTotalAsync()
    {
        string mixId = _mixId;
        try
        {
            MixDetail detail = await Task.Run(() => Douyin.Feed.MixDetailAsync(mixId, CancellationToken.None));
            if (_left || !string.Equals(_mixId, mixId, StringComparison.Ordinal) || detail.EpisodeCount <= _mixTotal)
            {
                return;
            }

            _mixTotal = detail.EpisodeCount;
            while (_context.Count < _mixTotal)
            {
                _context.Add(new SharedVideoRef(string.Empty, null));
            }

            UpdatePlaylistRail();
            if (!_switching && _board is null)
            {
                _ = PrepareBackAsync(1);
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 合集资料取数抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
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

    /// <summary>Esc 退回上一级（作者作品与合集两档二级页认；别的入口 Esc 仍归舞台/别处）。</summary>
    private void OnPageKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if ((_authorSecUid.Length > 0 || _mixId.Length > 0) && e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            if (Frame.CanGoBack)
            {
                Frame.GoBack();
            }
        }
    }

    /// <summary>刻度条那一杠 = 上下文里第 index 条。本页只有相对切换，绝对落位换算成方向差递给它；
    /// 同值与越界在这里挡掉——SwitchAsync 拿到 0 会"切到自己"那一发白走一遍。
    /// 合集里点到还没取过的格子：先记下来取那一页，回来再往那一格走。</summary>
    private Task SwitchToIndex(int index)
    {
        if (index < 0 || index >= _context.Count || index == _index)
        {
            return Task.CompletedTask;
        }

        if (_mixId.Length > 0 && _context[index].VideoId.Length == 0)
        {
            _mixPendingIndex = index;
            _ = LoadMixPageAsync(index + 1);
            return Task.CompletedTask;
        }

        return SwitchAsync(index - _index);
    }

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

        // 合集：那一格还没取过 → 先取那一页，回来再补这一格。
        // 这一发不占 _switching：取页有网络延迟，占了会让滚轮/连播在这一整段里都不响。
        if (_mixId.Length > 0 && _context[target].VideoId.Length == 0)
        {
            _mixPendingIndex = target;
            _ = LoadMixPageAsync(target + 1);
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

            // 省内存档：幕外页平时是拆台的，真要上场时先架回来（Bind 在 Suspend 期间只落属性，
            // 架回来之后 Resume 才按新属性装源）。
            ArmBack();

            _index = target;
            UpdatePlaylistRail();
            Args = new SharedVideoArgs(video, reference.ReviewArgs, _context)
            {
                OpenComments = Args.OpenComments,

                // 作者身份要跟着走：作者作品二级页里换条只是换视频，播放列表还是这个人的
                AuthorSecUid = _authorSecUid,
                ConversationId = _conversationId,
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
        // 合集里还没取回来的格子：VideoId 是空串，别拿它去打详情（那一发只会回"下架"）
        if (id.Length == 0)
        {
            return null;
        }

        if (_cache.TryGetValue(id, out VideoEntry? cached))
        {
            return cached;
        }

        try
        {
            SharedVideoRef? reference = null;
            foreach (SharedVideoRef item in _context)
            {
                if (string.Equals(item.VideoId, id, StringComparison.Ordinal))
                {
                    reference = item;
                    break;
                }
            }

            VideoEntry video = await ShareVideoResolver.ResolveAsync(
                _conversationId, id,
                reference?.Title ?? string.Empty,
                reference?.Cover ?? string.Empty,
                reference?.Author ?? string.Empty,
                CancellationToken.None);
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

        // 省内存档：幕外那页不留管线（实测见 HANDOVER §91：那份内存只能靠“别开第二条”省）。
        // 换台时 SwitchAsync 会 Bind + ArmBack 现架。
        if (SinglePipeline)
        {
            DisarmBack();
            ParkBack(1);
            return;
        }
        int version = ++_prepareVersion;
        SharedVideoRef reference = _context[target];

        // 合集里幕外那格还没取过：这一发预热作废，顺手把那一页取回来
        // （取回之后 LoadMixPageAsync 会自己再预热一次下一条）
        if (reference.VideoId.Length == 0)
        {
            _ = LoadMixPageAsync(target + 1);
            return;
        }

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
    private void BindStage(VideoPage stage, VideoEntry video, SharedReviewArgs? review, bool standby)
    {
        stage.Standby = standby;
        stage.Bind(video);
        PushPlaybackContext();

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

    /// <summary>
    /// 标准视频页维护的上下文：只把已经取到详情的条目交给播放器做 B2
    /// 识别；没取到 ShadowUrl 的格子不编造地址。
    /// </summary>
    private IReadOnlyList<CropCandidate> BuildPlaybackContext()
    {
        List<CropCandidate> candidates = [];
        foreach (SharedVideoRef reference in _context)
        {
            if (reference.VideoId.Length == 0
                || !_cache.TryGetValue(reference.VideoId, out VideoEntry? entry)
                || entry.CropShadowUrl.Length == 0)
            {
                continue;
            }
            candidates.Add(new CropCandidate(
                entry.Id, entry.CropShadowUrl, entry.Width, entry.Height));
        }
        return candidates;
    }

    private IReadOnlyList<PlaybackCacheCandidate> BuildPlaybackCacheContext()
    {
        List<PlaybackCacheCandidate> candidates = [];
        string current = _frontStage.Entry.Id;
        int currentIndex = -1;
        for (int i = 0; i < _context.Count; i++)
        {
            if (string.Equals(_context[i].VideoId, current, StringComparison.Ordinal))
            {
                currentIndex = i;
                break;
            }
        }
        for (int i = 0; i < _context.Count; i++)
        {
            SharedVideoRef reference = _context[i];
            if (reference.VideoId.Length == 0
                || !_cache.TryGetValue(reference.VideoId, out VideoEntry? entry)
                || entry.Id.Length == 0 || entry.Source.Length == 0 || entry.Qualities.Items.Count == 0)
            {
                continue;
            }
            int offset = currentIndex < 0 ? 1 : i - currentIndex;
            int direction = offset > 0 ? 1 : offset < 0 ? 3 : 0;
            candidates.Add(new PlaybackCacheCandidate(
                entry.Id, entry.Qualities, entry.Source, direction, Math.Abs(offset)));
        }
        return candidates;
    }

    private void PushPlaybackContext()
    {
        IReadOnlyList<CropCandidate> context = BuildPlaybackContext();
        _frontStage.SetPlaybackContext(context);
        _backStage.SetPlaybackContext(context);
        IReadOnlyList<PlaybackCacheCandidate> cacheContext = BuildPlaybackCacheContext();
        _frontStage.SetPlaybackCacheContext(cacheContext);
        _backStage.SetPlaybackCacheContext(cacheContext);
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

    /// <summary>幕外页要真上场了：拆台状态先架回来。省内存档专用，幂等。</summary>
    private void ArmBack()
    {
        if (!_backTornDown)
        {
            return;
        }

        _backTornDown = false;
        _backStage.Resume();
    }

    /// <summary>幕外页拆台：松源、停管线，停在场下。省内存档专用，幂等（照推荐页那套）。</summary>
    private void DisarmBack()
    {
        if (!SinglePipeline || _backTornDown)
        {
            return;
        }

        _backStage.Standby = true;
        _backStage.Suspend();
        _backTornDown = true;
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
