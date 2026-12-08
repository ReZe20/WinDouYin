
using WinDouYin.Contracts;
using WinDouYin.Controls;
using WinDouYin.Service;
using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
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

    /// <summary>
    /// 「作者作品」那一栏的宽度（DIP，固定这一枚）。与 <c>ForYouPage.xaml</c> 里 <c>Works</c> 的 Width
    /// 与外层 <c>AuthorSplit</c> 的 OpenPaneLength 三处是一对（同一枚 440）。
    /// 440 是为放下三列竖封面算的（3×120 封面 + 2×10 列距 + 左右各 12 内边 + 滚动条 ~12），
    /// 每格 ~128；条目几何见 AuthorWorksPane.xaml。
    /// </summary>
    private const double WorksPaneWidth = 440;

    private int _wheelAccumulator;
    private long _lastSwitchMs;
    private int _direction = 1;
    private bool _started;
    private bool _suspended;
    private Storyboard? _board;

    /// <summary>上一条报过历史的 id：history/write 的 pre_item_id 串链用它（照页面实录的连播链）。</summary>
    private string _historyPrevId = string.Empty;

    /// <summary>「作者作品」栏是不是开着。开合只走 <see cref="SetWorksOpen"/>：那里同时管外层
    /// AuthorSplit 的 Pane 开合、悬停弹卡与播放列表那本账，别在别处直接改 Works.Visibility
    /// 或 AuthorSplit.IsPaneOpen。</summary>
    private bool _worksOpen;

    /// <summary>场上的那条。</summary>
    private VideoPage _front;

    /// <summary>幕外那条：装着下一条、静音预热好等着上场。</summary>
    private VideoPage _back;

    /// <summary>
    /// 推荐页的 mpv 槽位池（2026-11-26）：容量按内存档位 1/2/3，页面是壳、槽才是真资源。
    /// 池子不可用（libmpv 起不来）时整条路线关掉，退回到每页自建/MF 回退的老路。
    /// </summary>
    private readonly StageSlotPool? _pool;

    /// <summary>台前那一页手上的槽。</summary>
    private StageSlot? _frontSlot;

    /// <summary>幕外那一页手上的槽（轮转方向上的下一条）。</summary>
    private StageSlot? _backSlot;

    /// <summary>暂停留存的上一条（容量 3；挂在预载面或完全脱手）。</summary>
    private StageSlot? _spareSlot;

    /// <summary>最近一次换台方向：+1 下一条、-1 上一条。后台预载按它选邻条。</summary>
    private int _lastDirection = 1;

    private bool _poolEnabled;

    /// <summary>这一发换台从什么时候开始、换到哪条：揭幕完成时落一行「出画多少 ms」。</summary>
    private long _switchStartedMs;
    private string _switchTargetId = string.Empty;

    /// <summary>换台后延迟多久再给后台页装下一条：前台刚起播那一秒最脆，别抢它的 IO/解码。</summary>
    private static readonly int PrepareBackDelayMs = ReadPrepareBackDelay();

    private DispatcherQueueTimer? _prepareBackDelay;
    private DispatcherQueueTimer? _switchTracePulse;

    /// <summary>每 2 秒看一次真实内存：越线立即退槽，回落要连续 5 拍（10 秒）才敢加回来。</summary>
    private DispatcherQueueTimer? _poolGovernor;

    // 审计计时器必须存成字段：只放局部变量会被 GC 收走，WDY_SLOT_AUDIT=1 一行都不会落。
    private DispatcherQueueTimer? _slotAuditTimer;

    private int _pressureGrowTicks;
    private int _pressureShrinkTicks;

    /// <summary>
    /// 幕外那页此刻是不是「已拆台」（无源、无管线）。省内存档下它常驻这个状态：
    /// 换台时才 <see cref="VideoPage.Resume"/> 现装，装完 <see cref="VideoPage.Suspend"/> 收掉。
    /// 拆台期间 <c>Bind</c> 不会真的装载（舞台的 Load 在拆台态直接返回），回场由 Rearm 补，所以顺序是
    /// 「先 Bind 把条目落定，再 Resume 让它按新条目装」。
    /// </summary>
    private bool _backTornDown;

    /// <summary>
    /// 省内存档（最低档）＝只留一条播放管线：幕外那页不预装、换台后立刻拆台。
    /// 每次用到时现问 <see cref="MemoryHost.SinglePipeline"/>——设置页改档当场生效，不用重启页面。
    /// </summary>
    private static bool SinglePipeline => MemoryHost.SinglePipeline;

    /// <summary>
    /// 滑页裁剪自己攥一枚：Uno 不把 &lt;Grid.Clip&gt; 里那枚具名 RectangleGeometry 登记进
    /// NameScope，生成的字段恒为 null（换台那发 SetStageClip(true) 当场 NRE，后面的 Storyboard
    /// 与起播全被跳过，表现是"一直转圈"；2026-10-31 实测）。两档共用同一枚，行为与原来一致。
    /// </summary>
    private readonly RectangleGeometry _hostClip = new();

    public ForYouViewModel ViewModel { get; } = new();

    /// <summary>
    /// 全应用共享的设置视图模型：播放页背景板那层材质经它 x:Bind（与 <see cref="VideoPage.Settings"/>
    /// 同一个实例，页面不自建）。换档写在 <see cref="AppSettingsViewModel.StageBackdrop"/> 上，
    /// 这一页只负责把它接到 <see cref="Controls.StageBackdropLayer"/>。
    /// </summary>
    public ViewModels.SettingsViewModel Settings { get; } = ((App)Application.Current).ViewModel;

    public ForYouPage()
    {
        InitializeComponent();
        _front = PageA;
        _back = PageB;

        // 槽位池：推荐页先试这一条路线，池子起不来（libmpv 缺库）就整页退回每页自建。
        // P1 native 档不跑 libmpv 槽位池，直接走 StagePlayer 的 native 会话。
        _pool = NativeStageBackend.Enabled ? null : new StageSlotPool(DispatcherQueue, PreloadSurface);
        _poolEnabled = _pool?.Enabled == true;
        PageA.UsePooledSlots = _poolEnabled;
        PageB.UsePooledSlots = _poolEnabled;

        _prepareBackDelay = DispatcherQueue.CreateTimer();
        _prepareBackDelay.Interval = TimeSpan.FromMilliseconds(PrepareBackDelayMs);
        _prepareBackDelay.IsRepeating = false;
        _prepareBackDelay.Tick += (_, _) =>
        {
            _prepareBackDelay?.Stop();
            MpvSwitchTrace.Current?.Mark("preload.fire", data: $"delay_ms={PrepareBackDelayMs}");
            PrepareBack(_lastDirection);
        };

        if (MpvSwitchTrace.Enabled)
        {
            MpvSwitchTrace.Arm();
            _switchTracePulse = DispatcherQueue.CreateTimer();
            _switchTracePulse.Interval = TimeSpan.FromMilliseconds(40);
            _switchTracePulse.IsRepeating = true;
            _switchTracePulse.Tick += (_, _) =>
            {
                if (MpvSwitchTrace.Current is { } trace) trace.Mark("ui.pulse");
                else _switchTracePulse?.Stop();
            };
        }

        // WDY_SLOT_AUDIT=1：每 2 秒把「实际上还活着几条 mpv 会话」落一行，
        // 三档验收直接按这一行数（不要拿 Playing 状态代替会话数）。
        if (Environment.GetEnvironmentVariable("WDY_SLOT_AUDIT") == "1")
        {
            _slotAuditTimer = DispatcherQueue.CreateTimer();
            _slotAuditTimer.Interval = TimeSpan.FromSeconds(2);
            _slotAuditTimer.IsRepeating = true;
            _slotAuditTimer.Tick += (_, _) =>
            {
                if (_pool is null)
                {
                    return;
                }

                MfLog.Write($"slot: 审计 · 池内 {_pool.Count}/{_pool.Capacity} · 进程内 mpv {MpvStageBackend.LiveSessions}"
                    + $" · {_pool.Describe()} · {MemoryHost.Summary()}");
                if (_pool.Count > _pool.Capacity)
                {
                    MfLog.Write("slot: 审计警告 · 实际会话数超过容量");
                }
            };
            _slotAuditTimer.Start();
        }

        if (_poolEnabled)
        {
            _poolGovernor = DispatcherQueue.CreateTimer();
            _poolGovernor.Interval = TimeSpan.FromSeconds(2);
            _poolGovernor.IsRepeating = true;
            _poolGovernor.Tick += (_, _) => GovernPoolPressure();
            _poolGovernor.Start();
        }
#if HAS_UNO
        PointerWheelChanged += OnWheel;
#endif

        // 幕外那条一开始就摆到台下（不用 Collapsed：让播放表面保持活着，预热才有地方落）
        ParkBack(1);

        // 裁剪只在滑页动效里开：静止时两页都在界内，关掉裁剪能让每帧（尤其缩放时）少一层合成成本
        SetStageClip(false);

        ViewModel.PropertyChanged += OnViewModelChanged;
        Host.SizeChanged += (_, _) =>
        {
            if (_board is not null)
            {
                _hostClip.Rect = new Rect(0, 0, Host.ActualWidth, Host.ActualHeight);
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
        PageA.Revealed += (why, held) => OnStageRevealed(PageA, why, held);
        PageB.Revealed += (why, held) => OnStageRevealed(PageB, why, held);

        // 沉浸（程序内全屏）时右缘那条播放列表/作者栏整条收起：与舞台里那条上下文边栏同一条口径
        Chrome.ImmersiveChanged += OnPlaylistImmersiveChanged;

        // 点作者头像 → 右侧展开「作者作品」那一栏（不是跳主页）。要开主页走栏头那一行，见 OnWorksProfileRequested。
        // 两页轮流上场，所以两边都挂。
        PageA.AuthorOpenRequested += (_, e) => ToggleAuthorWorks(e.SecUid, e.Nickname);
        PageB.AuthorOpenRequested += (_, e) => ToggleAuthorWorks(e.SecUid, e.Nickname);
        // 评论区里点头像/昵称：这里与作者头像不同——评论里的人没有「作者作品栏」可开，直接进他的主页。
        PageA.CommentUserOpenRequested += (_, e) => UserProfilePage.Open(Frame, e.SecUid, e.Nickname);
        PageB.CommentUserOpenRequested += (_, e) => UserProfilePage.Open(Frame, e.SecUid, e.Nickname);
        PageA.MusicOpenRequested += (_, e) => MusicDetailPage.Open(Frame, e.MusicId);
        PageB.MusicOpenRequested += (_, e) => MusicDetailPage.Open(Frame, e.MusicId);

        // 右侧「合集」页点了某一集：插进推荐流这本账再跳过去（本页不 push，面板还在原处）
        PageA.MixEpisodeSelected += (_, e) => PlayMixEpisode(e.Card);
        PageB.MixEpisodeSelected += (_, e) => PlayMixEpisode(e.Card);

        // 作者作品栏：点一条作品 / 栏头那枚「播放作者作品列表」＝ push 二级页（视频列表换成该作者的作品）；
        // 栏头作者那一行＝进主页，×＝收栏。
        Works.WorkSelected += OnWorkSelected;
        Works.ChannelRequested += (_, _) => OpenAuthorChannel();
        Works.ProfileRequested += OnWorksProfileRequested;
        Works.CloseRequested += (_, _) => SetWorksOpen(false);

        // 悬停预览大卡挂在页面根层的 Canvas 上：栏只负责"什么时候弹、弹哪一条"，
        // 位置与可见性由它自己按这一层的坐标摆（Popup 那套相对父容器的偏移会跑到右侧被栏挡住）。
        Works.PreviewHost = PreviewCard;

        // 带宽（设置里那条带）变了要重算列表条那枚 Pane（见 ApplyPaneLength）；
        // 作者栏住在外层 AuthorSplit，不进这笔账。
        Settings.AppSettingsVM.PropertyChanged += OnSettingsChanged;
        ApplyPaneLength();

        // Esc 收栏：方向键是舞台的（它在 Preview 里先看），Esc 只归这一栏用。
        AddHandler(PreviewKeyDownEvent, new KeyEventHandler(OnHostKeyDown), true);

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

        StartAutoSwipeProbe();
    }

    /// <summary>
    /// 真机回归用的自动换台：<c>WDY_AUTO_SWIPE=N</c> 时进页后自动换 N 条。
    ///
    /// 存在的理由只有一个：无人值守时键鼠注入进不了 WinUI（前台锁挡掉 SetForegroundWindow，
    /// 滚轮/键盘消息根本到不了 XAML），换台、收尸、幕布这些链路就只能靠人手动刷。
    /// 不设这个环境变量时一行行为都没有。
    ///
    /// 三个可选旋钮，都只为「表面累积」那组对照实验服务（见 HANDOVER §90）：
    /// <list type="bullet">
    /// <item><c>WDY_AUTO_SWIPE_MODE</c>：
    ///   <c>next</c>（默认，一直往下换新条目）／
    ///   <c>loop</c>（在第 0、1 条之间来回滑——两页都已经装着它们，所以<b>只滑不重装</b>）／
    ///   <c>reload</c>（同一条 <c>Suspend</c>+<c>Resume</c>，逼舞台把同一个地址<b>重新装一遍</b>）。
    ///   <c>suspend</c>（刷到第 N 条后把两页一起拆台、然后停手——量「主动拆台能不能把解码面还回去」）。
    ///   三者比一比就能把「每条新内容多一批解码面」和「每装一次就漏一点」分开。</item>
    /// <item><c>WDY_AUTO_SWIPE_MS</c>：步进间隔，默认 2000。换太快解码面还没铺开就换走了。</item>
    /// <item>每一拍动手前先落一行 <c>vq[换台n]:</c>，把「哪一条、多大分辨率」和那一刻的地址空间钉在一起。</item>
    /// </list>
    /// </summary>
    private void StartAutoSwipeProbe()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("WDY_AUTO_SWIPE"), out int total) || total <= 0)
        {
            return;
        }

        string mode = (Environment.GetEnvironmentVariable("WDY_AUTO_SWIPE_MODE") ?? "next").Trim().ToLowerInvariant();
        if (mode is not ("loop" or "reload" or "suspend"))
        {
            mode = "next";
        }

        int stepMs = int.TryParse(Environment.GetEnvironmentVariable("WDY_AUTO_SWIPE_MS"), out int ms) && ms >= 500
            ? ms
            : 2000;

        int done = 0;
        int direction = 1;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(stepMs);
        timer.Tick += (_, _) =>
        {
            if (ViewModel.Current is null)
            {
                return;   // 列表还没到，这一拍不算数
            }

            if (done >= total)
            {
                timer.Stop();

                if (mode == "suspend")
                {
                    // 换满 N 条之后再两页一起拆台、就此停手：之后定时器不再动画面，
                    // vq 的周期采样会告诉我们「旧条留下的解码面」到底攥在页面手里，还是攥在 MF/DXGI 手里。
                    _front.Suspend();
                    _back.Suspend();
                    MfLog.Write($"app: 自动换台结束 · {done} 次 · 模式 {mode} → 两页已拆台，转入静置观察");
                }
                else
                {
                    MfLog.Write($"app: 自动换台结束 · {done} 次 · 模式 {mode}");
                }

                MemoryHost.SampleVqNow("换台结束");
                return;
            }

            VideoItem current = ViewModel.Current;

            // 换之前先拍一拍：这一行代表「上一条已经放稳之后」的地址空间，
            // 和下一行（下一条放稳之后）相减就是这一条的成本。
            MemoryHost.SampleVqNow($"换台{done}");

            done++;
            MfLog.Write($"app: 自动换台 {done}/{total} · 模式 {mode}"
                + $" · 索引 {ViewModel.CurrentIndex}/{ViewModel.Count}"
                + $" · {current.Width}x{current.Height} · {current.Id}");

            if (mode == "reload")
            {
                // 同一条原地重装：拆台松源、回场按当前 Entry 再装一遍（见 MfStageControl.Rearm）。
                // 内容、分辨率、缓存命中全都不变——变多的只可能是「又装了一次」本身。
                _front.Suspend();
                _front.Resume();
                return;
            }

            OnPlaylistStepRequested(null, direction);

            if (mode == "loop")
            {
                direction = -direction;   // 在第 0、1 条之间来回：两页都装着，只滑不重装
            }
        };

        timer.Start();
        MfLog.Write($"app: 自动换台已启动 · 目标 {total} 次 · 模式 {mode} · 间隔 {stepMs}ms");
    }

    /// <summary>推荐条目摊平给标准舞台页。</summary>
    /// <remarks>
    /// <c>AuthorId</c>/<c>AuthorSecUid</c> 一定要带上：点右侧竖排那枚作者头像要开「作者作品」栏，
    /// 而 <c>aweme/post</c> 只认 sec_user_id。这两格早前漏了，头像点下去只会得到一句
    /// "这条没带上作者的 sec_uid"（阶段探针在 2026-11-06 复现）。
    /// </remarks>
    private static VideoEntry ToEntry(VideoItem item) => new(
        item.Id, item.PlayUrl, item.CoverUrl, item.Width, item.Height,
        item.Author, item.Desc, item.Avatar, RelativeTime.Format(item.CreateTime),
        item.Digg, item.Comment, item.Collect, item.Share, item.Qualities, item.Music,
        item.AuthorId, item.SecUid, item.FriendRecommender,
        MusicId: item.MusicId, MusicCover: item.MusicCover,
        MixId: item.MixId, MixName: item.MixName, MixEpisode: item.MixEpisode, MixTotal: item.MixTotal,
        DurationMs: item.DurationMs);

    private static bool IsShowing(VideoPage page, VideoItem item) =>
        string.Equals(page.ItemId, item.Id, StringComparison.Ordinal);

    /// <summary>把当前条前后各两条交给 native 后端预计算裁剪；页面不另开 worker。</summary>
    private void PushPlaybackContext()
    {
        IReadOnlyList<Controls.CropWorkCandidate> context =
            VideoPage.BuildPlaybackContext(2, ViewModel.ItemAt, ToEntry);
        _front.SetPlaybackContext(context);
        _back.SetPlaybackContext(context);
    }

    /// <summary>
    /// 离场：松开两页的播放源，并把拖拽/换台动效收干净。
    /// 推荐页是缓存页（NavigationCacheMode=Required），控件不会重建，不清的话两路视频会一直占着内存。
    /// </summary>
    private void SuspendPlayback()
    {
        if (_suspended)
        {
            return;
        }

        _suspended = true;
        _prepareBackDelay?.Stop();
        _switchTracePulse?.Stop();
        MpvSwitchTrace.End();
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

        // 收成一致的静止态：回场时前页出声、后页静音预热（有换台被打断时也不会让幕外页先出声）。
        // 先 Suspend 再设，避免这一拍把正要停的播放器又 Play 起来。
        _front.Suspend();
        _back.Suspend();
        if (_poolEnabled)
        {
            ReleaseSlotsOnSuspend();
        }

        _backTornDown = true;
        _front.Standby = false;
        _back.Standby = true;
    }

    /// <summary>
    /// 离场把会话一起还回去（缓存页在别的页面待着时，没有理由继续占 1~3 条 mpv 会话）。
    /// 被小窗接管的那一枚不能动：它还在别的窗口里出声。
    /// </summary>
    private void ReleaseSlotsOnSuspend()
    {
        _pool?.DisposeAll();
        _frontSlot = _frontSlot is { Pinned: true } ? _frontSlot : null;
        _backSlot = null;
        _spareSlot = null;
        MfLog.Write("slot: 离场释放 · " + (_pool?.Describe() ?? "无池"));
    }

    /// <summary>
    /// 回场：重架播放链路。列表在离场期间可能已经推进（连播/预取），画面要追到 Current。
    /// </summary>
    private void ResumePlayback()
    {
        if (!_suspended)
        {
            return;
        }

        _suspended = false;
        if (_poolEnabled)
        {
            EnsureFrontSlotForCurrent("回场");
        }

        _front.Resume();

        if (!_poolEnabled)
        {
            // 省内存档：幕外页保持拆台，等真要换过去时 ArmBack 再架（多开一条就是多一份解码面）
            if (!SinglePipeline)
            {
                _back.Resume();
                _backTornDown = false;
            }
        }
        else
        {
            // 池化档：后台页等 PrepareBack 分到槽再 Resume，免得它先按旧条目白装一遍
            _backTornDown = true;
            _back.Standby = true;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            // 离场期间列表照常推进（连播/预取），回场先把刻度条的账对齐——下面要不要补一发滑页另说
            UpdatePlaylistRail();

            VideoItem? item = ViewModel.Current;
            if (_suspended || item is null || IsShowing(_front, item))
            {
                if (!_suspended && _poolEnabled)
                {
                    SchedulePrepareBack(1, immediate: true);
                }

                return;
            }

            _direction = 1;
            Advance();
            PushPlaybackContext();
        });
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        SuspendPlayback();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        // 首次进场：订阅(:213)已建好，这时才推首条。Current 变化走 OnViewModelChanged → Advance，
        // 单条装载不撞车。放在 ResumePlayback 之前——回场(_suspended)时 Resume 自己会对齐，不重复推。
        if (!_started && ViewModel.Current is null)
        {
            _ = ViewModel.StartAsync();
        }

        ResumePlayback();

        // 刻度条对齐首条账
        UpdatePlaylistRail();

        // 进页把键盘交给场上那页：焦点落在 VideoPage 上，方向键才会经过它的 PreviewKeyDown。
        // 等布局这一拍过去再点（导航当口页面还没量过，Focus 会落空）。
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_suspended)
            {
                _front.Focus(FocusState.Programmatic);
            }
        });
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 页面离场期间列表照常推进，但这里不动画面：回场时 Resume 再对齐到 Current
        if (_suspended)
        {
            return;
        }

        // 用户 2026-11-23：左上角那行"抓流"诊断（Feed.Session 里的并发/HTTP 状态/字节/条数）不再上屏。
        // 推荐页不再把 ViewModel.Status 灌进 VideoPage；关注/朋友页的真错提示仍照走 StatusText 那条路。

        if (e.PropertyName != nameof(ForYouViewModel.Current))
        {
            return;
        }

        // 列表是在 awaits 之后落地的：续体万一不在 UI 线程，换页必须转回去再做
        if (!DispatcherQueue.HasThreadAccess)
        {
            // 刻度条那一发也在 UI 线程才碰：它要重铺那列杠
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

    /// <summary>点了一杠：把账面索引挪过去，换台照旧走 Current 通知 → <see cref="Advance"/> 那套滑页
    /// （与滚轮、连播同一条路）。方向按序号差给：往下跳从下面进、往上跳从上面进；越界与同值由 GoToIndex 自己挡。</summary>
    private void JumpToPlaylistIndex(int index)
    {
        if (index == ViewModel.CurrentIndex)
        {
            return;
        }

        _direction = index > ViewModel.CurrentIndex ? 1 : -1;
        ViewModel.GoToIndex(index);
    }

    /// <summary>
    /// 评论面板开合持久化：两页轮流上场、各自带一套 SplitView，一页变了另一页立刻跟上。
    /// 这样换台时面板不用"现开"——右栏在滑页前后保持同一个开合，新视频的评论也能提前取。
    /// </summary>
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

    /// <summary>当前条目变了就换台：滚轮、连播和拖拽落位都汇到这里。</summary>
    private void Advance()
    {
        // 离场期间不动画面；回场时 ResumePlayback 会主动补这一发
        if (_suspended)
        {
            return;
        }

        VideoItem? item = ViewModel.Current;
        if (item is null || IsShowing(_front, item))
        {
            return;
        }

        // 滚到别人家的视频了：这一栏列的是上一个作者的作品，留着就是在指错人
        if (_worksOpen && !Works.IsShowing(item.SecUid))
        {
            SetWorksOpen(false);
        }

        // 拖拽落位：两页在拖拽动效里已经摆到位了，这里只记历史。
        // 不拦的话 GoToIndex 触发的这发通知会再起一次整页滑页，画面连滑两遍。
        if (_suppressAdvance)
        {
            ReportHistory(item);
            return;
        }

        // 拖拽/换台动效期间 Current 又变了（连播推来下一条、在途的推列表刚回来）：
        // 先记下，等这一发收尾再换。两套动画同时改同一对 TranslateTransform，
        // 页面索引和前后台会对不上——快滑时尤其容易撞上。
        if (_isDragging || _board is not null)
        {
            _deferredItem = item;
            _deferredDirection = _direction;
            return;
        }

        ReportHistory(item);

        // 作者作品栏里"播放中"那一格跟着走（栏没开时是个空转）
        Works.SetPlaying(item.Id);

        if (!_started)
        {
            // 首条：没有旧页可滑，直接落位
            _started = true;
            _front.Standby = false;
            if (_poolEnabled)
            {
                EnsureFrontSlotForCurrent("首条");
            }

            _front.Bind(ToEntry(item));
            ((TranslateTransform)_front.RenderTransform).Y = 0;
            if (_poolEnabled)
            {
                SchedulePrepareBack(1, immediate: true);
            }
            else
            {
                PrepareBack();
            }

            return;
        }

        SwitchTo(item);
    }

    /// <summary>场上的那条播到底了：连播由宿主推列表，推完 Current 一变自然就换台。</summary>
    private void OnFrontEnded(object? sender, EventArgs e)
    {
        // 临时探针（查"动图播完不推进"）
        MfLog.Write($"app: 推荐页收到 Ended 前场={ReferenceEquals(sender, _front)} 拖={_isDragging} 动效={_board is not null}");

        if (!ReferenceEquals(sender, _front))
        {
            return;
        }

        // 拖到一半不换源：等松手回弹（或落位）之后再续下一条
        if (_isDragging)
        {
            _endedWhileDragging = true;
            return;
        }

        // 换台动效里旧页还在场：它播完正好轮到新页，不再往前推一条
        if (_board is not null)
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

    /// <summary>
    /// 换到 <paramref name="item"/>：幕外那条装着它就直接滑，没装着（往回滚、或还没轮到）就先装上。
    /// 方向取 <see cref="_direction"/>——+1 下一条从下方入，-1 上一条从上方入。
    /// </summary>
    private void SwitchTo(VideoItem item)
    {
        int direction = _direction;
        _lastDirection = direction;
        _prepareBackDelay?.Stop();
        _switchStartedMs = Environment.TickCount64;
        _switchTargetId = item.Id;
        BeginSwitchTrace("step", direction);

        if (_poolEnabled)
        {
            // 槽位池：先把要来那条的会话接到幕外页（已经预载好的直接接管，没有就现领/现装）。
            PrepareIncomingForSwitch(item, direction);
        }
        else
        {
            // 省内存档下幕外页多半是拆台态：ArmBack 会先 Bind 把条目落定、再 Resume 让它按新条目装载。
            // 默认档下它装着同一条时 IsShowing 为真，Bind 与 Resume 都是空转。
            ArmBack(item);
        }

        ParkBack(direction);

        var incoming = _back;
        var outgoing = _front;
        double offset = Offset();
        double sign = direction >= 0 ? 1 : -1;
        var inTransform = (TranslateTransform)incoming.RenderTransform;
        var outTransform = (TranslateTransform)outgoing.RenderTransform;

        // 声音交接必须先静音旧的、再放开新的：反过来的话新的一条已经按 100% 起播，旧的那条还没
        // 执行到静音（ApplyVolume/Pause 都在下一行），中间有一小段两路满音量同时出声——听感就是
        // 换台头几帧"爆一下/卡一下"。画面照滑，顺序不影响动效。
        outgoing.Standby = true;
        incoming.Standby = false;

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

            if (_suspended)
            {
                return;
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
        var trace = MpvSwitchTrace.Current;
        trace?.Mark("switch.finish", data: $"pool={_pool?.Count ?? 0}/{_pool?.Capacity ?? 0}");
        using var measured = trace?.Measure("switch.finish-ui") ?? default;
        outgoing.Standby = true;
        outgoing.Visibility = Visibility.Visible;
        ((TranslateTransform)outgoing.RenderTransform).Y = 0;

        StageSlot? oldFrontSlot = _frontSlot;
        StageSlot? oldBackSlot = _backSlot;
        (_front, _back) = (incoming, outgoing);

        if (_poolEnabled)
        {
            // 换台后槽的角色也跟着换：新前台接住幕外页那枚，旧前台那枚落到幕后。
            _frontSlot = oldBackSlot;
            _backSlot = oldFrontSlot;

            // 角色要当场对齐，不能等 800ms 后的 PrepareBack：那段时间里旧前台
            // 还挂着 Current，审计日志会出现两枚 Current，压力降级也不敢动它。
            if (_frontSlot is { } newFrontSlot)
            {
                newFrontSlot.Role = StageSlotRole.Current;
            }

            if (_backSlot is { } newBackSlot && !ReferenceEquals(newBackSlot, _frontSlot))
            {
                newBackSlot.Role = _lastDirection >= 0 ? StageSlotRole.Behind : StageSlotRole.Ahead;
            }

            // 旧页必须先挪回台下：不先挪走的话它会在 y=0 和前台叠着，屏幕上就是两层画面。
            ParkBack(1);

            if (_pool is { Capacity: <= 1 })
            {
                // 一条管线：台前那枚是唯一的会话，换台后要从旧页挪到新页再装这条（黑幕过渡）。
                MoveSingleSlotToFront(ViewModel.Current);
                _pool!.Trim();   // 档位/实验口径若把容量压到 1，多出来的槽在这里真释放
            }
            else
            {
                SchedulePrepareBack(_lastDirection);
            }
        }
        else
        {
            ParkBack(1);
            PrepareBack();
        }

        // 预载好的那一发在滑页开始前就揭了幕（页当时还是幕外页，OnStageRevealed 不认）。
        // 换到台前之后按它记下的时刻补一行，三档的「首帧已 Present」才有同一把尺子。
        if (_front.LastRevealTick >= _switchStartedMs)
        {
            TryLogSwitchReveal(_front, _front.LastRevealWhy, _front.LastRevealHeldMs, _front.LastRevealTick);
        }

        // 刻度条钉在页面上，两张页轮流上场：落位之后按新前台那一页的清屏档重摆一次
        // （幕外页留的是它上次上场的旧档，那一发事件不该说话）。
        SyncEdgeChrome(_front.IsCleared);

        // 收尾完成：幕外页已停到场下，关掉裁剪
        SetStageClip(false);

        // 这一发期间被推迟的 Current 变化在这里补上（通常会再起一次对滑）
        ApplyDeferred();
    }

    /// <summary>幕外那条去装列表里的下一条，静音起播预热；没有下一条就空着停在台下。</summary>
    private void PrepareBack() => PrepareBack(_lastDirection);

    private void PrepareBack(int direction)
    {
        using var measured = MpvSwitchTrace.Current?.Measure("preload.prepare", data: $"direction={direction} pool={_pool?.Count ?? 0}/{_pool?.Capacity ?? 0}") ?? default;
        _lastDirection = direction;

        // 评论预取和视频预载分开算：每个内存档位（含省内存档的单管线）都先把下一条首页取回来。
        // 只建行 VM，图片没进可视树不解码，因此不占快照缓存预算。
        VideoItem? prefetchItem = ViewModel.ItemAt(direction);
        if (prefetchItem is not null)
        {
            _back.PrefetchComments(prefetchItem.Id);
        }

        if (_poolEnabled)
        {
            PreparePoolBack(direction);
            return;
        }

        // 省内存档：幕外那页不留管线（实测见 HANDOVER §91——那份内存只能靠"别开第二条"省）
        if (SinglePipeline)
        {
            DisarmBack();
            ParkBack(1);
            return;
        }

        VideoItem? next = ViewModel.Next;
        if (next is not null && !IsShowing(_back, next))
        {
            _back.Standby = true;
            _back.Bind(ToEntry(next));
        }

        ParkBack(1);
    }

    /// <summary>
    /// 换台后的预载延时：前台刚起播那一秒正在 restart + 开音频设备，
    /// 这时候再给后台 loadfile 一条新源，实测会把前台的出画顶出 200~400ms 的卡顿。
    /// <c>WDY_PREPARE_BACK_MS</c> 可做 A/B（0＝不延后）。
    /// </summary>
    private void SchedulePrepareBack(int direction, bool immediate = false)
    {
        _lastDirection = direction;
        if (immediate || _prepareBackDelay is null)
        {
            PrepareBack(direction);
            return;
        }

        _prepareBackDelay.Stop();
        MpvSwitchTrace.Current?.Mark("preload.schedule", data: $"delay_ms={PrepareBackDelayMs} direction={direction}");
        _prepareBackDelay.Start();
    }

    private void BeginSwitchTrace(string input, int direction)
    {
        if (_switchTracePulse is null) return;
        string suffix = _switchTargetId[^Math.Min(6, _switchTargetId.Length)..];
        MpvSwitchTrace.Begin(PrepareBackDelayMs, suffix, input, direction);
        if (!_switchTracePulse.IsRunning) _switchTracePulse.Start();
    }

    /// <summary>
    /// 幕外页「整装」：把一条挂上去，并且<b>真的架起管线</b>（拆台态先回场，Rearrange 会按新条目装载）。
    /// 换台真正要换过去时用这个。
    /// </summary>
    private void ArmBack(VideoItem item)
    {
        _back.Standby = true;
        if (!IsShowing(_back, item))
        {
            _back.Bind(ToEntry(item));
        }

        if (_backTornDown)
        {
            _backTornDown = false;
            _back.Resume();
        }
    }

    /// <summary>
    /// 幕外页「只挂画面不算力」：把条目落定（封面/文案/评论按它走），但<b>不架管线</b>。
    /// 跟手拖拽预览用——拖到一半就偷偷开第二条解码器，正是这一档要避免的事。
    /// </summary>
    private void ArmBackView(VideoItem item)
    {
        _back.Standby = true;
        if (!IsShowing(_back, item))
        {
            _back.Bind(ToEntry(item));
        }

        if (_poolEnabled && _backSlot is { Disposed: false } slot)
        {
            // 拖拽预览挂上去的那条，账也跟着改：否则下一拍会按旧 id 找槽、重复开一条。
            slot.ItemId = item.Id;
            slot.Url = item.PlayUrl;
        }
    }

    /// <summary>幕外页拆台：松源、停管线，停在场下。省内存档专用，幂等。</summary>
    private void DisarmBack()
    {
        if (!SinglePipeline || _backTornDown)
        {
            return;
        }

        _back.Standby = true;
        _back.Suspend();
        _backTornDown = true;
    }

    // ===== 槽位池（推荐页专用） =====

    /// <summary>这条条目要不要一条视频管线（图文帖/文章不要）。</summary>
    private static bool NeedsVideo(VideoItem item) =>
        item.PlayUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase);

    private static bool SlotHas(StageSlot? slot, string? itemId) =>
        slot is not null && itemId is { Length: > 0 }
        && string.Equals(slot.ItemId, itemId, StringComparison.Ordinal);

    private static string SlotItem(VideoItem item) =>
        item.Id.Length > 6 ? "…" + item.Id[^6..] : item.Id;

    /// <summary>某个槽换到前台/幕后之后，别再让「上一条」那本账指着它。</summary>
    private void ForgetSpareIf(StageSlot slot)
    {
        if (ReferenceEquals(_spareSlot, slot))
        {
            _spareSlot = null;
        }
    }

    /// <summary>
    /// 换台揭幕：从发起换台到当前条有效帧真正上屏的墙钟时间（三档 p50/p95 的原始读数）。
    /// 只认台前页、只认这一次的目标条目；拆台时的「揭」不算数。
    /// </summary>
    private void OnStageRevealed(VideoPage page, string why, long heldMs)
    {
        if (!ReferenceEquals(page, _front) || _switchTargetId.Length == 0)
        {
            return;
        }

        TryLogSwitchReveal(page, why, heldMs, Environment.TickCount64);
    }

    /// <summary>
    /// 落一行换台出画：只认「这次要换到的条目」「台前那一页」「不是拆台时揭的幕」。
    /// 预载好的那一发往往在滑页开始前就揭了（页还没换到前台），所以 FinishSwitch 换完页也要来对一次。
    /// </summary>
    private void TryLogSwitchReveal(VideoPage page, string why, long heldMs, long revealTick)
    {
        if (_switchTargetId.Length == 0 || !ReferenceEquals(page, _front)
            || string.Equals(why, "拆台", StringComparison.Ordinal))
        {
            return;
        }

        if (!string.Equals(page.ItemId, _switchTargetId, StringComparison.Ordinal))
        {
            return;
        }

        long total = Math.Max(0, revealTick - _switchStartedMs);
        MfLog.Write($"slot: 换台出画 {total}ms · 揭幕={why} · 幕布 {heldMs}ms"
            + $" · 目标={_switchTargetId[^Math.Min(6, _switchTargetId.Length)..]}"
            + $" · 会话 {_pool?.Count ?? 0}/{_pool?.Capacity ?? 0}");
        _switchTargetId = string.Empty;
    }

    /// <summary>台前页保证有一枚会话：没有就领一枚接上（首条/回场）。</summary>
    private void EnsureFrontSlotForCurrent(string why)
    {
        StageSlotPool? pool = _pool;
        if (pool is null)
        {
            return;
        }

        VideoItem? current = ViewModel.Current;
        StageSlot? slot = _frontSlot;
        if (slot is null || slot.Disposed)
        {
            slot = pool.FindByItem(current?.Id ?? string.Empty) ?? pool.Acquire(why);
            if (slot is null)
            {
                MfLog.Write("slot: 前台领不到会话 · " + why);
                return;
            }

            _frontSlot = slot;
        }

        // 先把这枚槽「装的是哪条」记上再接页：AttachBackend 只会在页要放的流
        // 与槽一致时补装，否则会把回滑要用的上一条冲掉。
        if (current is not null)
        {
            slot.ItemId = current.Id;
            slot.Url = current.PlayUrl;
        }

        if (!ReferenceEquals(slot.Page, _front) || !_front.HasBackend)
        {
            pool.AttachSlotToPage(slot, _front);
        }

        slot.Role = StageSlotRole.Current;
        if (ReferenceEquals(_backSlot, slot))
        {
            _backSlot = null;
        }

        ForgetSpareIf(slot);

        MfLog.Write($"slot: 前台就位 · {pool.Describe()} · {why}");
    }

    /// <summary>
    /// 换台前把目标条目的会话接到幕外页：优先拿已经预载好的槽（直接滑），
    /// 没有再拿幕外页手上那枚/空槽现装（黑幕过渡）。只换出画口，不重开文件。
    /// </summary>
    private void PrepareIncomingForSwitch(VideoItem item, int direction)
    {
        StageSlotPool pool = _pool!;

        if (_back.IsPinnedToMini)
        {
            // 旧台前页开着小窗：这一枚会话还在小窗里出声，不能被换台抽走。
            // 不接会话、也不暂停它；等小窗关掉、下一轮换台再走正常路。
            MfLog.Write("slot: 幕外页被小窗接管，这一发换台不抢会话 · " + SlotItem(item));
            _backTornDown = _back.IsTornDown;
            return;
        }

        _back.Standby = true;

        if (pool.Capacity <= 1)
        {
            // 一条管线：幕外页先只挂画面（封面/文案），会话等滑完再从旧页挪过来（见 MoveSingleSlotToFront）。
            // 拆台页先回场再 Bind：这样 Load 会走「池化页暂无会话」的推迟分支，把封面幕布铺出来，
            // 滑动过程中看到的不是一块空白。真正的 loadfile 发生在会话搬过来之后。
            if (_back.IsTornDown)
            {
                _back.Resume();
            }

            if (!IsShowing(_back, item))
            {
                _back.Bind(ToEntry(item));
            }

            _backTornDown = _back.IsTornDown;
            return;
        }

        if (!NeedsVideo(item))
        {
            // 图文帖/文章不占 mpv 会话：直接挂到幕外页，拆台态就回场让它按图文层装载。
            if (!IsShowing(_back, item))
            {
                _back.Bind(ToEntry(item));
            }

            if (_back.IsTornDown)
            {
                _back.Resume();
            }

            _backTornDown = false;
            return;
        }

        StageSlot? target = pool.FindByItem(item.Id);
        if (ReferenceEquals(target, _frontSlot))
        {
            target = null;
        }

        if (target is null)
        {
            target = _backSlot ?? _spareSlot ?? pool.FindSlotOtherThan(_frontSlot);
            if (target is null)
            {
                target = pool.Acquire("换台补槽");
            }
        }

        if (target is null)
        {
            MfLog.Write("slot: 换台时没有可用会话，幕外页先空着 · " + SlotItem(item));
            if (!IsShowing(_back, item))
            {
                _back.Bind(ToEntry(item));
            }

            return;
        }

        bool wasTorn = _back.IsTornDown;

        // 幕外页原来那枚不用的槽先摘下（容量 3 时它能充当上一条）。
        if (_backSlot is not null && !ReferenceEquals(_backSlot, target))
        {
            if (!wasTorn && _back.HasBackend)
            {
                _back.ParkForSlotMove();
                wasTorn = true;
            }

            pool.DetachFromPage(_backSlot);
            pool.ParkDetached(_backSlot);
            if (SlotHas(_backSlot, ViewModel.ItemAt(-direction)?.Id))
            {
                _spareSlot = _backSlot;
            }
            else
            {
                ForgetSpareIf(_backSlot);
            }

            _backSlot = null;
        }

        if (!ReferenceEquals(target.Page, _back) || !_back.HasBackend)
        {
            if (!wasTorn)
            {
                // 幕外页要先停放：哪怕它现在只是一页图文（没有会话），也要把图文的计时/轮播收干净。
                _back.ParkForSlotMove();
                wasTorn = true;
            }

            target.ItemId = item.Id;
            target.Url = item.PlayUrl;
            pool.AttachSlotToPage(target, _back);
        }

        _backSlot = target;
        ForgetSpareIf(target);
        target.Role = StageSlotRole.Ahead;
        target.ItemId = item.Id;
        target.Url = item.PlayUrl;

        if (!IsShowing(_back, item))
        {
            _back.Bind(ToEntry(item));
        }

        if (wasTorn)
        {
            _back.Resume();
        }

        _backTornDown = _back.IsTornDown;
        MfLog.Write($"slot: 幕外页装 {SlotItem(item)} · {pool.Describe()}");
    }

    /// <summary>
    /// 一条管线（容量 1）换台：滑完之后把唯一那枚会话从旧页摘下来、接到新页，
    /// 再按新条目 loadfile（黑幕遮住装载）。旧页在滑动期间还保持画面，不会中途变黑。
    /// </summary>
    private void MoveSingleSlotToFront(VideoItem? current)
    {
        StageSlotPool? pool = _pool;
        if (pool is null || current is null)
        {
            return;
        }

        StageSlot? slot = _frontSlot;
        if (slot is null || slot.Disposed)
        {
            slot = pool.FindByItem(current.Id);

            // 容量 1：换完台后 _frontSlot 已被 swap 成 null，唯一那枚会话挂在
            // 旧台前页上（现在落在 _backSlot）。必须先认它，不能指望 Acquire
            // 从「当前在播」的那枚里再抢一条。
            if (slot is null && _backSlot is { Disposed: false } backSlot)
            {
                slot = backSlot;
            }

            if (slot is null)
            {
                slot = pool.Acquire("换台补槽");
            }

            if (slot is null)
            {
                MfLog.Write($"slot: 单槽换台没有会话可搬 · 池内 {pool.Count}/{pool.Capacity} · {pool.Describe()}");
                return;
            }

            _frontSlot = slot;
        }

        VideoPage outgoing = _back;   // 已经换过 _front/_back：旧台前页现在是幕外页
        if (outgoing.IsPinnedToMini)
        {
            MfLog.Write("slot: 旧页被小窗接管，单槽不搬（这一发换台跳过）");
            return;
        }

        if (!outgoing.IsTornDown)
        {
            outgoing.ParkForSlotMove();
        }

        slot.ItemId = current.Id;
        slot.Url = current.PlayUrl;
        pool.DetachFromPage(slot);
        pool.AttachSlotToPage(slot, _front);
        slot.Role = StageSlotRole.Current;
        _frontSlot = slot;
        _backSlot = null;
        _spareSlot = null;
        _backTornDown = true;
        _back.Standby = true;

        if (_front.IsTornDown)
        {
            _front.Resume();
        }
        else if (!IsShowing(_front, current))
        {
            _front.Bind(ToEntry(current));
        }

        MfLog.Write($"slot: 单槽搬到台前 · {pool.Describe()}");
    }

    /// <summary>
    /// 池化档的后台页预载：把「轮转方向上的下一条」放进幕外页，把「上一条」暂停留在一枚空槽里。
    /// 容量 2 只做前者；容量 3 两者都做；压力上来先丢上一条，再停下一条。
    /// </summary>
    private void PreparePoolBack(int direction)
    {
        StageSlotPool pool = _pool!;
        if (_frontSlot?.Disposed == true)
        {
            _frontSlot = null;
        }

        if (_backSlot?.Disposed == true)
        {
            _backSlot = null;
        }

        if (_spareSlot?.Disposed == true)
        {
            _spareSlot = null;
        }

        VideoItem? current = ViewModel.Current;
        if (current is null)
        {
            return;
        }

        EnsureFrontSlotForCurrent("准备下一条");

        if (_back.IsPinnedToMini)
        {
            MfLog.Write("slot: 幕外页被小窗接管，后台预载暂停");
            return;
        }

        int capacity = pool.Capacity;
        if (capacity <= 1)
        {
            if (_backSlot is not null)
            {
                _back.Standby = true;
                if (!_back.IsTornDown)
                {
                    _back.ParkForSlotMove();
                }

                pool.DetachFromPage(_backSlot);
                pool.ParkDetached(_backSlot);
                ForgetSpareIf(_backSlot);
                _backSlot = null;
                _spareSlot = null;   // 容量 1 不保留上一条
                pool.Trim();   // 放下来之后再压一次，把多出来的会话真释放掉
            }

            StopBackPage();
            return;
        }

        VideoItem? ahead = ViewModel.ItemAt(direction);
        VideoItem? behind = capacity >= 3 ? ViewModel.ItemAt(-direction) : null;
        bool aheadVideo = ahead is not null && NeedsVideo(ahead);
        bool behindVideo = behind is not null && NeedsVideo(behind);

        StageSlot? aheadSlot = null;

        if (!aheadVideo)
        {
            // 没有下一条（或图文帖）：幕外页不占会话；手里那枚若正好是上一条就留着。
            if (_backSlot is not null)
            {
                if (!_back.IsTornDown)
                {
                    _back.Standby = true;
                    _back.ParkForSlotMove();
                }

                pool.DetachFromPage(_backSlot);
                pool.ParkDetached(_backSlot);
                if (behindVideo && SlotHas(_backSlot, behind!.Id))
                {
                    _backSlot.Role = StageSlotRole.Behind;
                    _spareSlot = _backSlot;
                }
                else
                {
                    ForgetSpareIf(_backSlot);
                }

                _backSlot = null;
            }

            if (ahead is not null)
            {
                // 图文/文章：不需要会话也能预装（图先解出来，轮到它时不用现等）。
                _back.Standby = true;
                if (!IsShowing(_back, ahead))
                {
                    _back.Bind(ToEntry(ahead));
                }

                if (_back.IsTornDown)
                {
                    _back.Resume();
                }

                _backTornDown = false;
                ParkBack(1);
            }
            else
            {
                StopBackPage();
            }
        }
        else
        {
            aheadSlot = pool.FindByItem(ahead!.Id);
            if (ReferenceEquals(aheadSlot, _frontSlot))
            {
                aheadSlot = null;
            }

            bool backHoldsBehind = _backSlot is not null && behindVideo && SlotHas(_backSlot, behind!.Id);
            if (aheadSlot is null)
            {
                aheadSlot = backHoldsBehind
                    ? pool.FindSlotOtherThan(_frontSlot, _backSlot)
                    : _backSlot ?? pool.FindSlotOtherThan(_frontSlot);
                aheadSlot ??= pool.Acquire("下一条");
            }

            if (aheadSlot is null)
            {
                MfLog.Write("slot: 没有空槽给下一条，幕外页先空着");
                StopBackPage();
            }
            else
            {
                bool wasTorn = _back.IsTornDown;
                if (_backSlot is not null && !ReferenceEquals(_backSlot, aheadSlot))
                {
                    if (!wasTorn && _back.HasBackend)
                    {
                        _back.Standby = true;
                        _back.ParkForSlotMove();
                        wasTorn = true;
                    }

                    pool.DetachFromPage(_backSlot);
                    pool.ParkDetached(_backSlot);
                    if (behindVideo && SlotHas(_backSlot, behind!.Id))
                    {
                        _backSlot.Role = StageSlotRole.Behind;
                        _spareSlot = _backSlot;
                    }
                    else
                    {
                        ForgetSpareIf(_backSlot);
                    }

                    _backSlot = null;
                }

                if (!ReferenceEquals(aheadSlot.Page, _back) || !_back.HasBackend)
                {
                    if (!wasTorn)
                    {
                        _back.ParkForSlotMove();
                        wasTorn = true;
                    }

                    aheadSlot.ItemId = ahead!.Id;
                    aheadSlot.Url = ahead.PlayUrl;
                    pool.AttachSlotToPage(aheadSlot, _back);
                }

                _backSlot = aheadSlot;
                ForgetSpareIf(aheadSlot);
                aheadSlot.Role = StageSlotRole.Ahead;
                aheadSlot.ItemId = ahead!.Id;
                aheadSlot.Url = ahead.PlayUrl;
                _back.Standby = true;

                if (!IsShowing(_back, ahead))
                {
                    _back.Bind(ToEntry(ahead));
                }

                if (wasTorn)
                {
                    _back.Resume();
                }

                _backTornDown = _back.IsTornDown;
                ParkBack(1);
            }
        }

        // 上一条（容量 3）：暂停留在一枚槽里；没有会话就挂到预载面，把首帧先解出来。
        if (behindVideo)
        {
            StageSlot? behindSlot = pool.FindByItem(behind!.Id);
            if (ReferenceEquals(behindSlot, _frontSlot) || ReferenceEquals(behindSlot, aheadSlot))
            {
                behindSlot = null;
            }

            if (behindSlot is null)
            {
                behindSlot = pool.FindSlotOtherThan(_frontSlot, aheadSlot, _backSlot);
                if (behindSlot is not null)
                {
                    pool.DetachFromPage(behindSlot);
                    if (MemoryHost.StandbyPreload)
                    {
                        pool.ParkOnPreload(behindSlot);
                        pool.Preload(behindSlot, behind.Id, behind.PlayUrl);
                    }
                    else
                    {
                        // 用户关了候场预加载：上一条只记在账上，不白开一条会话装它。
                        pool.ParkDetached(behindSlot);
                    }
                }
            }
            else
            {
                pool.DetachFromPage(behindSlot);
                pool.ParkDetached(behindSlot);
            }

            if (behindSlot is not null)
            {
                behindSlot.Role = StageSlotRole.Behind;
                _spareSlot = behindSlot;
            }
        }
        else if (_spareSlot is not null && !_spareSlot.Pinned)
        {
            pool.StopAndIdle(_spareSlot);
            _spareSlot = null;
        }

        pool.StopExtraSlots(_frontSlot, aheadSlot, _spareSlot);
        MfLog.Write($"slot: 重排 · 方向 {direction} · {pool.Describe()} · 现有 {pool.Count}/{pool.Capacity}");
    }

    /// <summary>幕外页收成拆台态，停在场下（没有可预载的条目时）。</summary>
    private void StopBackPage()
    {
        _back.Standby = true;
        if (!_back.IsTornDown)
        {
            _back.Suspend();
        }

        _backTornDown = true;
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
            _hostClip.Rect = new Rect(0, 0, Host.ActualWidth, Host.ActualHeight);
            Host.Clip = _hostClip;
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

    /// <summary><c>WDY_PREPARE_BACK_MS</c>：换台后延迟多久装下一条（0＝立刻）。</summary>
    private static int ReadPrepareBackDelay() =>
        int.TryParse(Environment.GetEnvironmentVariable("WDY_PREPARE_BACK_MS"), out int ms) && ms >= 0
            ? ms
            : 800;

    /// <summary>
    /// WinUI 3 没有 UWP 的 PointerWheelEventArgs，delta 要从 GetCurrentPoint 拿到的
    /// Microsoft.UI.Input.PointerPoint.Properties.MouseWheelDelta 读。
    /// 平滑滚轮一次惯性会连发几十个事件，攒满一格才换一条，否则会瞬间跳过十几条。
    /// 上一次换台没落地就再滚，动效会被一路打断，看着反而更糟。
    /// </summary>
#if !HAS_UNO
    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        HandleWheel(e);
    }
#endif

    /// <summary>
    /// Skia 档的 <c>Control.OnPointerWheelChanged</c> 是空实现（Uno 只留一条空壳虚方法、永远不会回调），
    /// 所以那一档改成挂路由事件；两条路进的都是同一个 HandleWheel，攒格与冷却只有一份。
    /// </summary>
#if HAS_UNO
    private void OnWheel(object sender, RoutedEventArgs e) => HandleWheel((PointerRoutedEventArgs)e);
#endif

    private void HandleWheel(PointerRoutedEventArgs e)
    {
        e.Handled = true;
        RollWheel(e.GetCurrentPoint(this).Properties.MouseWheelDelta);
    }

    /// <summary>
    /// 换台那一滚：图文层截住滚轮之后也是走这里（<see cref="VideoPage.WheelRolled"/>），
    /// 与页面自己收的这条同一条路、同一套攒格与冷却。
    /// </summary>
    private void RollWheel(int delta)
    {
#if HAS_UNO
        // 临时判据（Linux 这条链定位用）：滚轮到了页面却没换台时，看是哪一个守卫把它丢的
        if (_board is not null || _front.IsSwitching || _isDragging)
        {
            MfLog.Write($"wheel: 丢弃 board={_board is not null} switching={_front.IsSwitching} dragging={_isDragging}");
        }
#endif

        if (_board is not null || _front.IsSwitching || _isDragging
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

    /// <summary>
    /// 键盘上下键换条：与滚轮走同一条（<see cref="RollWheel"/> 的攒格、冷却、方向与换台路都复用），
    /// 只是把"一格滚轮"直接当成一格给进去——上键 = 上一格（上一条），下键 = 下一格。
    /// 只认场上那页：幕外那页也挂着这一手，它报的意图不算数。
    /// </summary>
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

        // 清屏是"画面之外什么都不留"那一档：作者作品栏也是一列程序的东西，跟着收
        if (cleared)
        {
            SetWorksOpen(false);
        }
    }

    // ===== 作者作品右栏（点右侧竖排那枚作者头像） =====

    /// <summary>
    /// 点作者头像：同一个人再点一次＝收起来，换个人＝整栏换成他的作品。
    /// 拿不到 sec_uid 时不硬开——舞台那边已经吐过一句"这条没带上作者的 sec_uid"，
    /// <c>aweme/post</c> 只认 sec_user_id，拿 uid 去问只会得到一页空。
    /// </summary>
    private void ToggleAuthorWorks(string secUid, string nickname)
    {
        if (secUid.Length == 0)
        {
            return;
        }

        if (_worksOpen)
        {
            if (Works.IsShowing(secUid))
            {
                SetWorksOpen(false);
                return;
            }

            // 换人：整栏换成他的作品（第二次点别人的头像，栏不闪、只换内容）
        }

        // 头像先用当前这条的（同一作者，图上就是同一个人），资料那一发回来再校正昵称/粉丝/作品数
        VideoItem? current = ViewModel.Current;
        Works.Open(secUid, nickname, current?.Avatar ?? string.Empty, current?.Id ?? string.Empty);
        SetWorksOpen(true);
    }

    // ===== 进「作者作品」二级页（栏顶那枚按钮 / 点栏里某一条作品） =====

    /// <summary>
    /// 栏顶那枚「播放作者作品列表」：从**正在放的这一条**进二级页。
    /// 二级页的视频列表换成该作者的作品（<see cref="SharedVideoPage"/> 的作者模式），
    /// 本页照旧 Suspend，退回来自动接着播原来这条（<see cref="ResumePlayback"/>）。
    /// </summary>
    private void OpenAuthorChannel()
    {
        if (Works.SecUid.Length == 0 || ViewModel.Current is not { } current)
        {
            return;
        }

        NavigateAuthorChannel(ToEntry(current), null);
    }

    /// <summary>
    /// 栏里点了一条作品：同一套逻辑，只是从**那一条**进二级页（它不一定正在放）。
    /// 整卡直接当 <see cref="VideoEntry"/> 递过去，二级页第一页取回来之前就能先播起来。
    /// </summary>
    private void OnWorkSelected(object? sender, VideoCard card)
    {
        if (card.Play.Length == 0)
        {
            return;
        }

        NavigateAuthorChannel(VideoEntry.From(card), null);
    }

    /// <summary>两条入口合流：带上作者身份 push 一页标准视频页；那一页的刻度条按作者作品铺。</summary>
    private void NavigateAuthorChannel(VideoEntry entry, SharedReviewArgs? review)
    {
        var args = new SharedVideoArgs(entry, review)
        {
            AuthorSecUid = Works.SecUid,
        };

        if (!Frame.Navigate(typeof(SharedVideoPage), args))
        {
            MfLog.Write("app: 作者作品页导航失败 " + Works.SecUid);
        }
    }

    // ===== 右侧「合集」页点某一集 =====

    /// <summary>
    /// 合集目录里点了某一集：交回推荐流那本账（<see cref="ForYouViewModel.PlayExternal"/>）——
    /// 不在这条流里就插到当前条后面再跳，已经在账上就直接跳。画面走常规换台路，右侧面板不动。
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
    /// 开合那一处。两件事绑在一起改，别在别处单独动它们：
    /// ① 作者栏的显隐与外层 AuthorSplit 的 Pane 开合（翻转 IsPaneOpen，走 SplitView 自带的
    ///    滑入挤压动画——作者栏是独立 Pane，不再挤内层 PlaylistSplit 的宽度账）；
    /// ② 刻度条的悬停弹卡——它按"带左缘"往左弹，作者栏开着时会整张压在列表上，所以这一档里不许弹。
    /// </summary>
    private void SetWorksOpen(bool open)
    {
        if (_worksOpen == open)
        {
            return;
        }

        _worksOpen = open;
        // Pane 开合与栏显隐一起给：IsPaneOpen 翻转演动画，Visibility 收起时不吃命中。
        // Works 住在外层 AuthorSplit 的 Pane 里，Pane 关着时它整个在外面。
        AuthorSplit.IsPaneOpen = open;
        Works.Visibility = open ? Visibility.Visible : Visibility.Collapsed;

        if (open)
        {
            Playlist.CancelHover();
            GrowCard.Hide();
        }
        else
        {
            // 收栏：作者作品栏只在本页当"预览/选择器"，刻度条一直是推荐流那本账，
            // 所以这里除了藏栏没有别的账要还（真正的二级页是 push 出去的那一页，退出由它自己 GoBack）
            Works.Close();
        }
    }

    /// <summary>
    /// 列表条那枚 SplitView 的开合与宽度口径：设置里那条带的宽度（列表 / 关闭 26，上下按钮 36）。
    /// 「作者作品」栏住在外层 AuthorSplit，不进这笔账。构造函数、设置变更、沉浸切换三处调用
    /// （<see cref="SetWorksOpen"/> 不再走这里——它只翻 AuthorSplit.IsPaneOpen）。
    /// </summary>
    private void ApplyPaneLength()
    {
        // 沉浸（程序内全屏）里一律收起：全屏只留视频（与舞台那条上下文边栏同一条口径）。
        // 退出沉浸时这一段会再被叫一次，把设置与作者栏那笔账原样算回来——_worksOpen 只是没画出来，没丢。
        if (Chrome.Immersive)
        {
            PlaylistSplit.IsPaneOpen = false;
            GrowCard.Visibility = Visibility.Collapsed;
            return;
        }

        ViewModels.AppSettingsViewModel settings = Settings.AppSettingsVM;
        double band = settings.PlaylistPaneLength;
        bool bandOpen = settings.PlaylistPaneOpen;

        // 列表条那枚 SplitView 回归纯带宽：作者栏住在外层 AuthorSplit 里，与本枚不再共账。
        // OpenPaneLength/IsPaneOpen 照其余三页同口径按设置档给；作者栏开着与否不影响这里。
        PlaylistSplit.OpenPaneLength = band;
        PlaylistSplit.IsPaneOpen = bandOpen;

        // x:Bind 会在设置变更时把 GrowCard.Visibility 写回"按档位"，这里补一手"作者栏开着就不弹"
        GrowCard.Visibility = _worksOpen
            ? Visibility.Collapsed
            : settings.PlaylistCardVisibility;
    }

    /// <summary>
    /// 沉浸态变了：右缘那条带整条收起/还原。收起本身交给 <see cref="ApplyPaneLength"/> 的守卫，
    /// 这里只把悬停弹卡与刻度条的悬停态一起收掉，再走同一路把账重算。
    /// </summary>
    private void OnPlaylistImmersiveChanged(bool on)
    {
        if (on)
        {
            Playlist.CancelHover();
            GrowCard.Hide();
        }

        ApplyPaneLength();
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModels.AppSettingsViewModel.PlaylistPaneLength)
            || e.PropertyName == nameof(ViewModels.AppSettingsViewModel.PlaylistPaneOpen))
        {
            ApplyPaneLength();
        }
        else if (e.PropertyName == nameof(ViewModels.AppSettingsViewModel.SelectedMemoryTier))
        {
            OnMemoryTierChanged();
        }
    }

    /// <summary>设置页改了内存档：容量当场缩/放，手上的槽按「先上一条、再下一条」的顺序退。</summary>
    private void OnMemoryTierChanged()
    {
        if (_poolEnabled && _pool is not null)
        {
            ApplyPoolCapacity(_pool.PressureCapacity(_pool.Capacity));
        }
    }

    /// <summary>
    /// 压力巡检：真实进程内存越线就立即退槽；回落要连续 5 拍（10 秒）才加回去，
    /// 避免一次解码峰值把第三槽来回开关。顺序仍是「先上一条，再下一条」。
    /// </summary>
    private void GovernPoolPressure()
    {
        if (_suspended || !_started || _pool is null || _board is not null || _isDragging)
        {
            return;   // 滑页/拖拽中不动槽，免得把正在进场的那一页的会话挪走
        }

        int target = _pool.PressureCapacity(_pool.Capacity);
        if (target < _pool.Capacity)
        {
            _pressureGrowTicks = 0;
            if (++_pressureShrinkTicks >= 2)   // 越线 4 秒才退，瞬时峰值不动槽
            {
                _pressureShrinkTicks = 0;
                ApplyPoolCapacity(target);
            }
        }
        else if (target > _pool.Capacity)
        {
            _pressureShrinkTicks = 0;
            if (++_pressureGrowTicks >= 5)   // 回落 10 秒才加
            {
                _pressureGrowTicks = 0;
                ApplyPoolCapacity(target);
            }
        }
        else
        {
            _pressureGrowTicks = 0;
            _pressureShrinkTicks = 0;
        }
    }

    /// <summary>把池容量落到 <paramref name="target"/>；缩小立即，放大后的填充交给 PrepareBack。</summary>
    private void ApplyPoolCapacity(int target)
    {
        if (!_poolEnabled || _pool is null)
        {
            return;
        }

        if (_board is not null || _isDragging)
        {
            MfLog.Write("slot: 容量调整推迟（滑页/拖拽中）");
            return;
        }

        target = Math.Clamp(target, 1, 3);
        bool changed = target != _pool.Capacity || _pool.Count > target;
        if (!changed)
        {
            return;
        }

        int before = _pool.Capacity;
        using var resize = MpvSwitchTrace.Current?.Measure("pool.capacity", data: $"before={before} target={target}") ?? default;
        _pool.SetCapacity(target);
        MfLog.Write($"slot: 容量调整 · {before} → {_pool.Capacity} · 现有 {_pool.Count}/{_pool.Capacity} · 压力口径 {target}");

        if (_spareSlot?.Disposed == true)
        {
            _spareSlot = null;
        }

        if (_backSlot?.Disposed == true)
        {
            _backSlot = null;
        }

        if (_suspended || !_started)
        {
            return;
        }

        if (_pool.Capacity <= 1)
        {
            if (_backSlot is not null)
            {
                _back.Standby = true;
                if (!_back.IsTornDown)
                {
                    _back.ParkForSlotMove();
                }

                _pool.DetachFromPage(_backSlot);
                _pool.ParkDetached(_backSlot);
                ForgetSpareIf(_backSlot);
                _backSlot = null;
                _spareSlot = null;   // 容量 1 不保留上一条
                _pool.Trim();
            }

            StopBackPage();
            return;
        }

        PrepareBack(_lastDirection);
    }

    /// <summary>栏头那一行（头像 + 昵称）：还是原来那条路——用本页的 Frame 开主页。</summary>
    private void OnWorksProfileRequested(object? sender, EventArgs e)
    {
        string secUid = Works.SecUid;
        if (secUid.Length == 0)
        {
            return;
        }

        UserProfilePage.Open(Frame, secUid, Works.Nickname);
    }

    /// <summary>Esc 收起作者栏。方向键归舞台（它在 Preview 里先看），这一手只认 Esc。</summary>
    private void OnHostKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && _worksOpen)
        {
            e.Handled = true;
            SetWorksOpen(false);
        }
    }

    // ===== 鼠标跟手拖拽换台 =====
    private bool _isDragging;
    private int _dragDirection;   // 0=未定向；+1=下一条从下方入（向上拖），-1=上一条从上方入（向下拖）
    private int _dragEdgeSign;    // 到头了：指针往这个方向拖没有邻居，只给阻尼
    private bool _suppressAdvance;
    private bool _endedWhileDragging;

    /// <summary>拖拽/动效期间 Current 变过但还没换台：收尾时补这一发。</summary>
    private VideoItem? _deferredItem;
    private int _deferredDirection = 1;

    /// <summary>松手时越过舞台高度的这个比例就落位；没到也可以靠速度甩过去。</summary>
    private const double DragCommitRatio = 0.22;

    /// <summary>松手速度（px/s）超过这个数就按"甩"落位，不用非得拖够距离。</summary>
    private const double DragFlickVelocity = 650;

    /// <summary>到头了还继续拖：位移压到这么点，给一点"拉到头"的手感。</summary>
    private const double EdgeDragRatio = 0.22;

    private const double DragSwitchMilliseconds = 170;
    private const double DragSnapBackMilliseconds = 190;

    private void OnDragStarted(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _front) || _isDragging)
        {
            return;
        }

        // 首条还没落位、或这条还没开出来：先不接拖拽（换源/换台会打架）
        if (_suspended || _board is not null || _front.ItemId.Length == 0 || _front.IsSwitching)
        {
            return;
        }

        _isDragging = true;
        _dragDirection = 0;
        _dragEdgeSign = 0;
        _endedWhileDragging = false;
        _wheelAccumulator = 0;
        _prepareBackDelay?.Stop();   // 拖拽可能在预览另一条：别让后台预载跟手指抢那一页
        SetStageClip(true);
    }

    private void OnDragDelta(object? sender, Controls.MfStageControl.DragDeltaEventArgs e)
    {
        if (!_isDragging || !ReferenceEquals(sender, _front))
        {
            return;
        }

        double dy = e.CumulativeY;

        // 先定方向：有邻居才真换台；没有就只做一点压扁的位移。
        // 方向一旦定下不再改——反向拖只把页停在 0，不露出没有内容的黑边。
        if (_dragDirection == 0)
        {
            int sign = Math.Sign(dy);
            if (sign == 0)
            {
                return;
            }

            if (_dragEdgeSign != 0 && sign != _dragEdgeSign)
            {
                // 反向了：重看另一边有没有邻居
                _dragEdgeSign = 0;
            }

            if (_dragEdgeSign == 0)
            {
                // 指针向上（sign<0）→ 下一条从下方入（direction=+1）
                int direction = -sign;
                VideoItem? neighbor = ViewModel.ItemAt(direction);
                if (neighbor is null)
                {
                    _dragEdgeSign = sign;
                }
                else
                {
                    _dragDirection = direction;

                    // 只把条目挂上去给拖拽露一帧（封面/文案），先不开第二条管线：
                    // 松手真要换过去时 AnimateDragSwitch 会补 Resume 把它架起来。
                    ArmBackView(neighbor);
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

        // 松手点和最后一次 Move 可能差几像素：落位从松手那一点接上，不跳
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
        _prepareBackDelay?.Stop();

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
            // 输入事件里抛出去会被 WinRT 裹成 0xC000027B 把进程带走，这里先落日志再复位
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

    /// <summary>
    /// 松手后落位：旧页继续滑出、新页补完最后一段。
    /// 基准值必须先摆到终点——FillBehavior=Stop，动画一停就落回基准，
    /// 不摆的话会从终点弹回拖拽位置，松手瞬间画面闪一下再跳走。
    /// </summary>
    private void AnimateDragSwitch(double fromOffset, int direction, int newIndex)
    {
        double page = Offset();
        var outgoing = _front;
        var incoming = _back;
        _lastDirection = direction;
        _switchStartedMs = Environment.TickCount64;
        if (ViewModel.ItemAt(direction) is { } dragTarget)
        {
            _switchTargetId = dragTarget.Id;
        }
        BeginSwitchTrace("drag", direction);

        if (_poolEnabled)
        {
            // 拖拽预览只挂了画面：落位要真播了，先把来条目的会话接到幕外页（预载好的直接接管）。
            VideoItem? target = ViewModel.ItemAt(direction);
            if (target is not null)
            {
                PrepareIncomingForSwitch(target, direction);
            }
        }
        else if (_backTornDown)
        {
            // 拖拽预览只挂了条目、没架管线（省内存档），落位要真播了，这里补上回场
            _backTornDown = false;
            incoming.Resume();
        }

        var outTransform = (TranslateTransform)outgoing.RenderTransform;
        var inTransform = (TranslateTransform)incoming.RenderTransform;

        // 声音交接同滚轮那条：先静音旧页、再放开新页（反过来会有一小段两路满音量同时出声）
        outgoing.Standby = true;
        incoming.Standby = false;

        // 旧页沿拖拽方向继续滑出（向上拖 → 旧页去 -page），新页从拖到的位置补到 0。
        // 符号不能写反：旧页终点是 -direction*page，写反会松手后反向穿过屏幕，看着像又播了一遍滚轮换台。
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

                // ViewModel 的索引跟界面一起落位。GoToIndex 会发 Current 通知，
                // Advance 靠 _suppressAdvance 只记历史、不再起第二遍滑页。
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
            // 回弹前幕外页可能停在"上方"那一侧（向下拖时）；关裁剪前先收回台下，
            // 否则它会探到舞台上面去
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
            // 到头了：只把前页弹回去，幕外页不动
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

        // 回弹/落位没换台：把拖拽开始前停掉的预载补回来（落位真换了台的话 SwitchTo 会自己排）。
        if (_poolEnabled && !_suspended)
        {
            SchedulePrepareBack(_lastDirection);
        }
    }

    /// <summary>把拖拽/动效期间推迟的那一条补上；返回是否真的起了一次换台。</summary>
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

    /// <summary>拖动期间场上的视频播完了：等画面回位再续下一条，不在拖到一半时换源。</summary>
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

    /// <summary>拖拽收尾动画：比滚轮换台短、ease-out 收住，接在跟手位移后面不显得顿。</summary>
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
}
