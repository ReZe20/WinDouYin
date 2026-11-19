using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;
// Windows.System 里那枚 UWP 的 DispatcherQueueTimer 与 WinUI 这枚同名，这里只认 WinUI 的（VirtualKey 仍借前者的包）
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using WinDouYin.Contracts;
using WinDouYin.Service;
using WinDouYin.ViewModels;
using WinDouYin.Views;

namespace WinDouYin.Controls;
/// 账号菜单 →「消息」右侧面板：会话列表 → 点进去是聊天窗（历史/翻页/发送），
/// 输入条上一枚表情键开官方表情与官方表情包。写链的材料来自登录时捞的 guard 材料。
/// </summary>
public sealed partial class MessagesPanel : UserControl
{
    private const int EmojiSize = 18;
    private const int EmojiAscent = 14;

    /// <summary>表情标签字符的起点：输入框里图后面跟一个 1px 透明字符，取正文时还原成码。</summary>
    private const char EmojiTagBase = '\uE000';

    private bool _emojiBuilt;
    private bool _sending;

    /// <summary>搜索框的防抖：整枚框一个节奏（不分页签），停手这么久才算提交一次。</summary>
    private const int PickerSearchDebounceMs = 150;

    private DispatcherQueueTimer? _searchDebounceTimer;

    /// <summary>
    /// 聊天跟底：只在「明确要贴底」那一刻跑有限几拍，把最新一行按进视口，然后自己停。
    /// 这里不保存「用户是否在底部」的持久状态：那个判定每次要用时直接读 ScrollViewer
    /// 的当前视口，数据层怎么增删改、布局怎么抖，都污染不了它。
    /// </summary>
    private DispatcherQueueTimer? _chatFollowTimer;
    private int _followTicks;

    /// <summary>
    /// "这一屏该贴底、但还没落定"。进会话的第一发跟底常常打在模板展开之前（列表还 Collapsed，
    /// 改集合不触发布局，ScrollViewer 的 VerticalOffset 还留着上一屏的值），ScrollIntoView 排的活
    /// 会空转；等 ScrollViewer 认领到手（AttachChatScrollBar）时看到这个标志就补一发。
    /// 贴到底、拍数用完、或用户自己动视口（StopFollow）都清掉，别让它常驻。
    /// </summary>
    private bool _chatSettleBottomPending;

#if !HAS_UNO
    /// <summary>聊天那面 ScrollViewer（自绘滚动条的数据源），由 <see cref="AttachChatScrollBar"/> 认领。</summary>
    private ScrollViewer? _chatScrollViewer;

    /// <summary>模板还没展开时挂了一次 LayoutUpdated 等它落成；认领成功即退订。</summary>
    private bool _chatAttachRetryHooked;

    /// <summary>
    /// 重试上限。<c>LayoutUpdated</c> 每帧都抬，真要是永远等不到（面板关着、列表没铺开），
    /// 一直每帧递归找一遍视觉树是白烧 CPU；几帧还没见着就认定这次不需要，等下次跟底再来。
    /// </summary>
    private int _chatAttachRetries;

    /// <summary>把 ScrollViewer 的值写进滚动条时置位，避免再把 ValueChanged 当成用户在拖。</summary>
    private bool _scrollBarSyncing;

    /// <summary>ScrollableHeight / VerticalOffset 的属性回调句柄（换 ScrollViewer 时要退订）。</summary>
    private long _chatExtentToken;
    private long _chatOffsetToken;

    /// <summary>
    /// 滚轮参数。手给你的输入是离散的「格」，屏上必须是连续的位移，所以这里不记"目标值"，
    /// 只记速度：每格往速度上注入一份冲量（= 位移 / 时间常数），之后每帧按速度积分、
    /// 速度自己按指数衰减。一格的总位移正好收敛到 <see cref="WheelNotchDip"/>。
    /// <para>
    /// 这样连滚两格时第二格是在还没衰减完的速度上叠加，滚得比两格分开滚更远（原生那种"越滚越快"）；
    /// 高精度滚轮/触控板发来的零碎 delta（不到 120）也走同一条路，等于天生的无极输入。
    /// 写死"每格跳 48 DIP"时，两格之间必然出现"起步—停住—再起步"，看着就是一格一格顿。
    /// </para>
    /// </summary>
    private const double WheelNotchDip = 96;     // 一格滚轮最终走过多少 DIP（约两行气泡）

    private const double WheelTauMs = 130;       // 速度衰减时间常数；一格滑行 ≈ 3τ ≈ 390ms 收住

    private const double WheelMaxSpeed = 4.2;    // DIP/ms 上限，连滚十几格也不会一冲几屏

    /// <summary>滚轮速度（DIP/ms，正 = 往更早那一端 = 偏移变大）。</summary>
    private double _wheelVelocity;

    /// <summary>
    /// 我们要求落到的偏移。<c>ChangeView</c> 下一帧才真改 <c>VerticalOffset</c>，
    /// 每帧拿实际值当基准会把上一帧要的那段位移吞掉，所以自己记账。
    /// </summary>
    private double _wheelOffset;

    private long _wheelFrameTick;

    /// <summary>是否已挂上合成帧回调（等价于"滚轮动画正在跑"）。</summary>
    private bool _wheelFrameHooked;

    /// <summary>
    /// 挂在 <c>ChatHost</c> 上的滚轮委托。挂一次就够（那一层不随模板重建），
    /// 所以不需要记"挂在哪"，只留委托本身。
    /// </summary>
    private PointerEventHandler? _chatWheelHandler;

    /// <summary>
    /// 触摸拖动：<c>ScrollMode.Disabled</c> 关的是"用户输入滚动"这一档，触摸平移也一起没了；
    /// 倒置列表的方向又不能交回系统（手指向下要看到更早），所以自己跟一组指针事件。
    /// 只认触摸——鼠标拖动仍留给行内文字选择、表情键这些。
    /// </summary>
    private ListView? _chatTouchTarget;
    private PointerEventHandler? _chatPointerPressedHandler;
    private PointerEventHandler? _chatPointerMovedHandler;
    private PointerEventHandler? _chatPointerReleasedHandler;
    private PointerEventHandler? _chatPointerCanceledHandler;

    /// <summary>正在跟的那根手指；0 表示没在跟。</summary>
    private uint _panPointerId;

    /// <summary>超过 <see cref="PanSlop"/> 才算拖动；没到这根线的移动一律不吃，点按/长按照常进列表项。</summary>
    private bool _panDragging;

    private Point _panPressPoint;
    private Point _panLastPoint;
    private long _panLastTick;
    private double _panVelocity;   // DIP/ms，正 = 往更早那一端（偏移变大）

    /// <summary>
    /// 拖动期间自己记的落点。<c>ChangeView</c> 要到下一帧才真改 <c>VerticalOffset</c>，
    /// 一帧里来两次 move 时按实际偏移累加会把前一次的位移吞掉（拖起来比手指慢半拍），所以自己记账。
    /// </summary>
    private double _panTarget;

    /// <summary>抬手后的收势：系统惯性跟着 Disabled 一起没了，这里自己按速度衰减。</summary>
    private DispatcherQueueTimer? _panTimer;

    private const double PanSlop = 8;
#endif

    /// <summary>
    /// 跳转落点（引用/搜索命中）：先按 Leading 贴顶，再等容器真生成。
    /// 虚拟化列表里 <c>ScrollIntoView</c> 只保证「进入视口」，容器要到下一趟布局才实例化——
    /// 原来滚完立刻 <c>GoToState(Flashed)</c>，<c>ContainerFromItem</c> 拿不到就静默 return，
    /// 高亮于是从来不出现（看着像「没跳准」）。这里跟跟底定时器一个写法：50ms 一拍，最多 12 拍。
    /// </summary>
    private DispatcherQueueTimer? _chatJumpTimer;
    private ChatMessageRow? _jumpRow;
    private Action? _jumpAfter;
    private int _jumpTicks;

    /// <summary>
    /// 居中后"期望停住的垂直偏移"，<see cref="double.NaN"/> 表示还没居中过。
    /// <c>ChangeView</c> 要到下一帧才真改 <c>VerticalOffset</c>，而虚拟化面板在 realize 一批行之后
    /// 还会按真实行高校正一次偏移、排队的 bring-into-view 也可能晚到——所以居中**不算完**，
    /// 要连着两拍读数都贴着这个值才算停稳，才去点高亮。
    /// </summary>
    private double _jumpTarget = double.NaN;

    /// <summary>连续几拍视口仍在 <see cref="_jumpTarget"/> 上。被外力挪走就归零、重新居中。</summary>
    private int _jumpHolds;

    /// <summary>面板收起闸。收起那一路 <see cref="Suspend"/> 不叫 CloseChat（下次打开要回到原来那个会话），
    /// 所以 ChatVisibility 仍是 Visible，拿它当"还能不能碰视觉树"的判据是空的；而祖先整条链 Collapsed 不升 Unloaded、
    /// WinUI 3 又没有 IsVisible/IsVisibleChanged 可挂（同 <see cref="AnimatedSticker.SetSuspended"/>），只能自己记这一笔。
    /// 在飞的那发轮询/推送回来会越过 Stop() 把跟底定时器重新点着，所以光停表不够，落点那几路都得看这面闸。</summary>
    private bool _suspended;

    /// <summary>面板开着时的实时刷新定时器（推送兜底轮询）；面板收起就停。</summary>
    private DispatcherQueueTimer? _liveTimer;
    private bool _liveBusy;
    private int _liveTick;

    /// <summary>推送事件只往 UI 线程转一次；换号会重挂门面，按实例对账，别只记一个 bool。</summary>
    private IDouyinFeed? _wiredFeed;

    /// <summary>
    /// 本轮连接里是否已经见过「在线」。启动后第一次连上不算重连，不该再补拉一版——
    /// PrepareBadgeAsync 刚预取过；断开时清掉，下一次连上才按重连补。
    /// </summary>
    private bool _pushSeenConnected;

    /// <summary>实时刷新节拍：聊天窗拉最新一页（每拍）、列表页拉会话摘要（每两拍）。想更勤/更省就改这一个数。</summary>
    private static readonly TimeSpan LiveInterval = TimeSpan.FromMilliseconds(2500);

    /// <summary>
    /// 推送在线时的对账节拍：2.5s × 48 = 2 分钟。
    /// 新消息本身由 frontier-im 推送即时上屏，这一拍只兜底「漏帧 / 另一台设备已读 / 资料变化」，
    /// 没必要每 30 秒把 1MB 的 init 整包重拉一遍。
    /// </summary>
    private const int LiveReconcileTicks = 48;

    /// <summary>当前正放着落点高亮的那一个列表项容器（换会话、关面板、重铺列表时都要掐回 Normal，免得留着半截动画）。</summary>
    private ListViewItem? _flashedItem;

    public MessagesPanel()
    {
        InitializeComponent();

        PickerContentHost.SizeChanged += (_, _) => UpdatePickerClip();

#if !HAS_UNO
        // 倒置列表：视觉底部就是列表原点（index 0 是最新一条）。整体翻转与行内容的反向翻转
        // 都写在 XAML 里（ChatList.RenderTransform、模板根的 SendRoot），不在这里补——
        // 逐容器补变换晚一帧，进某些会话会看到整屏文字倒着闪一下。
        // 内置垂直滚动条方向必然是反的，收掉，换成右侧自绘的 ChatScrollBar。
        ScrollViewer.SetVerticalScrollBarVisibility(ChatList, ScrollBarVisibility.Hidden);
        App.Log("MSG 倒序列表 · 已翻转");

        // 滚动条要等 ListView 的模板展开才有 ScrollViewer 可挂，Loaded 之后再认领一次。
        ChatList.Loaded += (_, _) => AttachChatScrollBar();
#endif

        // 会话行的右键菜单注册在列表一层（挂在这而不是每份模板上的理由见 OnChatRowContextRequested）。
        // 委托类型是投影后的 TypedEventHandler<UIElement, ContextRequestedEventArgs>：WinUI 3 没有
        // ContextRequestedEventHandler 这个名字（那枚是 UWP 的），照 XAML 挂法的签名写会编译不过。
        ChatList.AddHandler(
            UIElement.ContextRequestedEvent,
            new Windows.Foundation.TypedEventHandler<UIElement, ContextRequestedEventArgs>(OnChatRowContextRequested),
            handledEventsToo: false);

        // 面板收起时标题栏头像角标也要有数：登录/换号后在后台把会话未读预取进账，并挂上私信推送。
        Loaded += (_, _) => _ = PrepareBadgeAsync();

        // 会话资料（备注名/昵称/头像）在后台补齐后会抬一发：切回 UI 线程静默刷新一次列表。
        // 首屏用的是 init 包里那份（标题与头像大多本来就有），这一发只把"备注名/新头像"换上去。
        Douyin.Feed.ImProfilesRefreshed += OnImProfilesRefreshed;

        // 设置页清完本地聊天数据后抬一发：屏上那些消息已经从盘上删了，别继续留着。
        // 面板是常驻单例，跟 ImProfilesRefreshed 一样只挂一次、不退订。
        ImDataCleanup.Cleared += OnLocalDataCleared;

        // 历史分批补进**尾部**（倒序列表里越旧越靠后），而视口原点在另一端：
        // 补历史不再改变 VerticalOffset，所以过去那套「插入前记贴底、插完钉回底部」的补偿整段撤掉，
        // 这也正是倒置列表要解决的问题——不再依赖 KeepItemsInView 的估算锚点。

#if !HAS_UNO
        // 表情面板不许跑出窗口外。与原来 XAML 上那枚 ShouldConstrainToRootBounds="True" 同值，
        // 只是换了位置：Uno 没实现这枚属性（Uno0001），而 XAML 不能条件编译，所以只有 Windows 侧设它。
        PickerFlyout.ShouldConstrainToRootBounds = true;

        // 同一条道理：TextBox.IsTextPredictionEnabled 在 Uno 也是 Uno0001，只有 Windows 侧需要关掉输入预测。
        ChatInput.IsTextPredictionEnabled = false;

        // 气泡正文可选中之后，系统复制会把行内表情图丢掉（或写成 U+FFFC 占位符）。
        // 官方给的正规口子是替换文本控件默认的命令栏（SelectionFlyout / ContextFlyout，
        // 见 Command bar flyout 文档），在 OnChatBodyLoaded 里挂；Ctrl+C 没有「复制前」事件
        // （RichTextBlock 不像 TextBox 有 CopyingToClipboard），只能在键盘这一层直达。
        // AddHandler 的 handler 是 object，CsWinRT 会拿它去 QueryInterface 事件登记表里那枚委托的 IID：
        // KeyDown 登记的是 KeyEventHandler（sender 为 object），不是 TypedEventHandler<UIElement, …>。
        // 传错泛型委托编译期不报，运行时才抛 InvalidCastException 0x80004002（E_NOINTERFACE）。
        ChatList.AddHandler(
            UIElement.KeyDownEvent,
            new KeyEventHandler(OnChatCopyKeyDown),
            handledEventsToo: true);

        // 粘贴纯文字进输入框：官方给文本控件的接管口子是 Paste 事件，在 OnChatInputPaste 里
        // 把 [码] 换成表情图。挂在这里而不是 XAML 上：Uno 档的输入框是纯文本影子控件，
        // 那档没有 Paste、也画不出图，贴进来保持字面码即可。
        ChatInput.Paste += OnChatInputPaste;
#endif

    }

    public SettingsViewModel ViewModel { get; } = ((App)Application.Current).ViewModel;

    /// <summary>右侧面板与标题栏头像角标共用同一份账：角标读它的总未读，面板没开也要有数。</summary>
    public MessagesViewModel Messages => ViewModel.MessagesVM;

    public event EventHandler? CloseRequested;

    /// <summary>点开聊天里的分享卡：把视频 id 与可选的评论上下文交给宿主去取详情/开详情页。</summary>
    public event EventHandler<ShareOpenEventArgs>? ShareOpenRequested;

    public async Task OpenAsync()
    {
        _suspended = false;
        Messages.SetPanelOpen(true);
        PickerFlyout.Hide();
        AnimatedSticker.SetSuspended(false);
        WirePush();
        await Messages.LoadAsync();

        // 收起期间进来的新消息没跟上：本来就贴着底就补一发。判据读当前视口，不记状态。
        if (IsChatAtBottom())
        {
            FollowChatBottom();
        }

        _ = PrefetchPickerAsync();
        await Messages.StartPushAsync();
        StartLiveUpdates();
    }

    /// <summary>
    /// 后台补齐会话资料：切回 UI 线程静默换一版。`RefreshConversationsAsync` 命中的是同一份
    /// 两分钟缓存，不会多发网络；没有实质变化时它连整表都不重铺。
    /// </summary>
    private void OnImProfilesRefreshed(object? sender, EventArgs e)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            _ = Messages.RefreshConversationsAsync();
            return;
        }

        DispatcherQueue.TryEnqueue(() => _ = Messages.RefreshConversationsAsync());
    }

    /// <summary>
    /// 本地聊天数据被清掉：把聊天窗与会话列表里的旧行一起撤了。不清的话屏上还留着
    /// 已经从影子库删掉的消息，点历史搜索又搜不到，看起来像"清了没生效"。
    /// 面板还开着就顺手重拉一版远端列表（快照刚删，这一趟本来就要走网络）；
    /// 关着就只清状态，下次打开时自然重拉。
    /// </summary>
    private void OnLocalDataCleared(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        StopFlash();
        StopJump();
        StopFollow();
        Messages.Reset();
        if (Messages.ChatVisibility == Visibility.Visible)
        {
            _ = Messages.LoadAsync();
        }
    });

    /// <summary>
    /// 登录/换号后给标题栏头像角标备料：先把手里的推送事件挂上、再把会话列表（含未读）预取进账。
    /// 面板没开也要有数；开面板时这一份就是缓存，不会多拉。未登录直接跳过。
    /// </summary>
    public async Task PrepareBadgeAsync()
    {
        if (!Douyin.Feed.IsLoggedIn)
        {
            return;
        }

        WirePush();
        // 角标走独立预取，不走 LoadAsync：后者按面板代作废，面板收起时回来那一版会被丢掉，角标就没数了。
        await Messages.PrefetchUnreadAsync();   // 开推送放在后面，避免首包在飞的推送落空
        await Messages.StartPushAsync();
    }

    /// <summary>面板一开就把表情表/表情包取上（用户真去点表情时不再等）。失败就等打开时重试。</summary>
    private async Task PrefetchPickerAsync()
    {
        try
        {
            await Messages.EnsureEmojisAsync();
        }
        catch
        {
        }

        try
        {
            if (Douyin.Feed.IsLoggedIn)
            {
                await Messages.EnsureStickersAsync();
                await Messages.EnsureFavoritesAsync();
            }
        }
        catch
        {
        }
    }

    /// <summary>面板收起：停轮询、收表情弹层与高亮、拉上贴纸总闸，撤回留档顺手落盘（在后台线程上等它）。
    /// 聊天窗与输入框都不动——下次打开还回到原来那个会话。贴纸必须在这里点名停：祖先整条链
    /// Collapsed 不升 Unloaded，而 WinUI 3 的 UIElement 又没有 IsVisible/IsVisibleChanged 可挂
    /// （见 <see cref="AnimatedSticker.SetSuspended"/>）。重开由 <see cref="OpenAsync"/> 接上。
    /// 这里**不叫停私信长连接**：10-27 档位链实测，收它那一点会让 UI 线程被占 235–453ms（关面板的卡顿就是它），
    /// 而且连接一断，那面 2.5 秒兜底表不再休眠、每拍真拉网络，反而更费。断连在 <see cref="Reset"/>（换号/退出）。
    /// 跟底定时器同样要在这里点名停：它 50ms 一拍往 ChatList 下面摸 ScrollViewer，面板收起后那棵树已经不在布局里。
    /// </summary>
    public void Suspend()
    {
        _suspended = true;
        Messages.SetPanelOpen(false);
        Messages.CancelPendingWork();   // 先抬代：在飞的那几发回来就不许再动集合
        StopLiveUpdates();
        StopFollow();
#if !HAS_UNO
        StopChatPanInertia();   // 触摸收势别留到下一屏（Uno 档没有这一路）
        StopChatWheelScroll();
#endif
        StopJump();   // 落点定时器也别留到下一屏：它每拍都在碰 ChatList
        PickerFlyout.Hide();
        AnimatedSticker.SetHostSuspended("messages-picker", true);
        StopFlash();
        AnimatedSticker.SetSuspended(true);
        Messages.FlushLocalArchives();
    }

    /// <summary>收起面板：聊天窗也一并收掉，下次打开回到会话列表。</summary>
    public void Close()
    {
        Suspend();
        Messages.CloseChat();
        ClearInput();
    }

    /// <summary>换号/退出：整块作废。长连接必须在这里收——上一号的连接留着，
    /// 下一次开面板会拿它收上一个人的消息。</summary>
    public void Reset()
    {
        Suspend();
        Messages.StopPush();
        ClearInput();
        Messages.Reset();
    }

    private async void OnConversationClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not MessageRow row)
        {
            return;
        }

        await OpenConversationAsync(row);
    }

    /// <summary>
    /// 从外部（系统通知点击）按会话行进聊天窗。必须走这一条，不能直接调
    /// <c>Messages.OpenChatAsync</c>：那一发只把 ChatRows 重灌一遍，还得由界面把最新一条按进视口。
    /// </summary>
    public async Task OpenConversationAsync(MessageRow row)
    {
        PickerFlyout.Hide();
        StopFlash();
        StopJump();   // 上一屏的落点定时器作废，别追着旧行滚
        await Messages.OpenChatAsync(row);
        FollowChatBottom();   // 进会话一律从最新一条开始
    }

    private void OnChatBackClick(object sender, RoutedEventArgs e)
    {
        PickerFlyout.Hide();
        StopFlash();
        StopFollow();
#if !HAS_UNO
        StopChatWheelScroll();   // 面板要收起来了，别让帧回调继续刷一个 Collapsed 的视口
#endif
        Messages.CloseChat();
    }

    private void OnShareClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || id.Length == 0)
        {
            return;
        }

        // 视频列表取当前会话里已加载的分享卡（按聊天顺序、同一条视频只留一次），
        // 带着它进详情页，上一/下一就在这组上下文里走。
        var context = new List<SharedVideoRef>();
        SharedReviewArgs? review = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (ChatMessageRow row in Messages.ChatRows)
        {
            if (row.ShareVideoId.Length == 0 || !seen.Add(row.ShareVideoId))
            {
                continue;
            }

            context.Add(new SharedVideoRef(row.ShareVideoId, row.ReviewArgs));
            if (row.ShareVideoId == id)
            {
                review = row.ReviewArgs;
            }
        }

        ShareOpenRequested?.Invoke(this, new ShareOpenEventArgs(id, review, context));
    }

    /// <summary>点聊天记录卡（136）：把这张卡交回 ViewModel 换那一串分片、解密、拼回那一批消息，
    /// 取回的行铺在查看器那一格里（那一格盖住整个聊天窗，与官网那面 modal 同一层级）。</summary>
    private void OnMergeClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ChatMessageRow row })
        {
            _ = Messages.OpenMergeAsync(row);
        }
    }

    /// <summary>查看器里又点开一张卡时的「返回上一层」。</summary>
    private void OnMergeBackClick(object sender, RoutedEventArgs e) => Messages.MergeBack();

    /// <summary>收起查看器：栈与已取回的行一起清掉，下一次点卡重新取。</summary>
    private void OnMergeCloseClick(object sender, RoutedEventArgs e) => Messages.ExitMerge();

    private void OnPanelCloseClick(object sender, RoutedEventArgs e)
    {
        // 只报给宿主，收面板由宿主那一条路（CloseMessagesPane）统一做。
        // 这里以前还顺手调了一次 Close()：于是每点一次 × 走两遍收尾，而且 Close() 里的
        // CloseChat() 会 ChatRows.Clear()（Reset＝虚拟化列表把全部容器拆掉重建），
        // 那一下正好压在 SplitView 把宽度还给后面那页的第一帧上。
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 会话列表右上角刷新：只有用户手动按这一颗才 force 拉一版。
    /// 推送在线时定时器已经不再主动拉列表；拉取期间按住按钮，底部小圈由 ViewModel 的
    /// <c>RemoteLoading</c> 负责，失败也照常恢复。
    /// </summary>
    private async void OnRefreshConversationsClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
        {
            await Messages.RefreshConversationsAsync(force: true);
            return;
        }

        button.IsEnabled = false;
        try
        {
            await Messages.RefreshConversationsAsync(force: true);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    /// <summary>
    /// 翻更早：记住翻之前视觉最上面那一条（倒序列表里是最末一格），回来把同一行按回视口
    /// （尾部追加了新行，读的位置不能跳）。跳行会顺手停掉跟底，这一下之后就不自动往下拉了。
    /// </summary>
    private async void OnOlderClick(object sender, RoutedEventArgs e)
    {
        long anchorId = Messages.ChatRows.Count > 0 ? Messages.ChatRows[^1].ServerId : 0;
        await Messages.LoadOlderAsync();

        if (anchorId > 0 && Messages.ChatRows.FirstOrDefault(r => r.ServerId == anchorId) is { } anchor)
        {
            JumpToChatRow(anchor);
        }
    }

    /// <summary>搜索框：连打交给 ViewModel 的 200ms 防抖（靠 _searchGen 作废旧发）。</summary>
    private void OnMessageSearchTextChanged(object sender, TextChangedEventArgs args)
    {
        if (sender is TextBox box)
        {
            _ = Messages.SearchMessagesAsync(box.Text);
        }
    }

    /// <summary>回车不等防抖，立刻查一发。</summary>
    private void OnMessageSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && sender is TextBox box)
        {
            _ = Messages.SearchMessagesAsync(box.Text, immediate: true);
            e.Handled = true;
        }
    }

    // ── 聊天页顶部的会话内历史搜索 ────────────────────────────────────
    // 与上面那套列表页跨会话搜索是两回事：这里整面盖住聊天区，只搜当前会话。

    /// <summary>点头部那颗放大镜：翻出搜索面板并夺焦点。面板刚变可见时布局还没走完，夺焦点排下一拍。</summary>
    private void OnHistorySearchClick(object sender, RoutedEventArgs e)
    {
        Messages.OpenHistorySearch();
        DispatcherQueue.TryEnqueue(() => HistorySearchBox.Focus(FocusState.Programmatic));
    }

    private void OnHistorySearchCloseClick(object sender, RoutedEventArgs e) =>
        Messages.CloseHistorySearch();

    /// <summary>
    /// 面板上那几枚类型按钮：控件自己会把 IsChecked 翻一下，状态一律以 ViewModel 那份账为准——
    /// 这里只把「点的是哪一枚」告诉它，回头它用 OneWay 把五枚一起对齐（再点同一枚＝取消）。
    /// Tag 直接写死对照，不走 <c>Enum.TryParse</c>（发布档是 Native AOT，少一处反射入口）。
    /// </summary>
    private void OnHistoryFilterClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string tag })
        {
            return;
        }

        Messages.ToggleHistoryFilter(tag switch
        {
            "Text" => MessageKindFilter.Text,
            "Sticker" => MessageKindFilter.Sticker,
            "Photo" => MessageKindFilter.Photo,
            "Share" => MessageKindFilter.Share,
            "Merge" => MessageKindFilter.Merge,
            _ => MessageKindFilter.All,
        });
    }

    /// <summary>
    /// 缩略图那一格真上屏了才去取图（虚拟化回收后滚回来还会再来一次，Item 侧幂等）。
    /// 图片消息是密文，这一下背后要走下载 + AES 解密，所以不能在建行时就全铺开。
    /// </summary>
    private void OnHistoryMediaLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
        {
            PrimeHistoryThumb("loaded", MediaItemOf(element));
        }
    }

    /// <summary>
    /// ItemsRepeater 把一格准备好时按**数据索引**回集合取项——这条路不碰元素上的 Tag / DataContext
    /// （那两样在复用/新建元素上未必及时，之前就是栽在这儿：格子在、`Loaded` 也来了，但 DataContext
    /// 还是空，图一张都没取）。Item 侧幂等，和 `Loaded` 谁先到都行。
    /// </summary>
    private void OnHistoryMediaPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (Messages.HistoryMedia is { } items && args.Index >= 0 && args.Index < items.Count)
        {
            PrimeHistoryThumb("prepared", items[args.Index]);
        }
    }

    /// <summary>两条上屏事件都只是"该给这一格取图了"：记一条前几格的诊断，再交给幂等的 Item 侧。</summary>
    private void PrimeHistoryThumb(string path, HistoryMediaItem? item)
    {
        if (item is null)
        {
            return;
        }

        if (_mediaPathLogged < MediaPathLogCap)
        {
            _mediaPathLogged++;
            App.Log($"MSG 历史缩略图 {path} id={item.ServerId}");
        }

        item.EnsureThumbnail();
    }

    private const int MediaPathLogCap = 6;
    private int _mediaPathLogged;

    /// <summary>
    /// 元素 → 那一行数据。`Tag`（模板里 x:Bind 到数据本身）比 DataContext 可靠：
    /// ItemsRepeater 不保证在 Loaded/Click 之前把 DataContext 摆好，Tag 是编译期绑的。
    /// </summary>
    private static HistoryMediaItem? MediaItemOf(FrameworkElement element) =>
        element.Tag as HistoryMediaItem ?? element.DataContext as HistoryMediaItem;

    /// <summary>点一格缩略图：与点一条文字命中同一条路——收起面板、按锚点重开这一屏、定位高亮。</summary>
    private async void OnHistoryMediaClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && MediaItemOf(element) is { } item)
        {
            await OpenHitAsync(item.ServerId, () => Messages.OpenHistoryMediaHitAsync(item));
        }
    }

    private void OnHistorySearchTextChanged(object sender, TextChangedEventArgs args)
    {
        if (sender is TextBox box)
        {
            _ = Messages.SearchHistoryAsync(box.Text);
        }
    }

    /// <summary>回车立刻查；Esc 收起面板（与点返回同一手）。</summary>
    private void OnHistorySearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            Messages.CloseHistorySearch();
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Enter && sender is TextBox box)
        {
            _ = Messages.SearchHistoryAsync(box.Text, immediate: true);
            e.Handled = true;
        }
    }

    /// <summary>
    /// 点命中：收起面板 → 把这一会话按锚点重开（Around 拼出命中那条所在的一屏）→ 滚过去并高亮。
    /// 定位这一步与列表页搜索、点引用同一条路：OpenChatAsync 只负责铺行，落点是调用方的事。
    /// </summary>
    private async void OnHistoryResultClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not MessageSearchHit hit)
        {
            return;
        }

        await OpenHitAsync(hit.ServerId, () => Messages.OpenHistoryHitAsync(hit));
    }

    /// <summary>
    /// 文字命中与缩略图格的共同收尾：收起面板、按锚点重开这一屏，再滚到那一行并点高亮。
    /// 两条入口只差"从哪个对象取 server id"以及交给 ViewModel 的是哪一份命中，其余逐字相同。
    /// 铺出来的屏里没有这条（被删/被撤回/服务端也没翻到）就写一行日志，别让人以为是"没跳准"；
    /// 跨会话搜索那一栏还要求兜底贴底（那张屏可能是回落出来的最新一页，不贴底就停在半空）。
    /// </summary>
    private async Task OpenHitAsync(long serverId, Func<Task> reopen, bool fallbackToBottom = false)
    {
        StopFlash();
        await reopen();
        if (Messages.ChatRows.FirstOrDefault(r => r.ServerId == serverId) is { } target)
        {
            JumpToChatRow(target, () => FlashRow(target));
            return;
        }

        App.Log($"MSG 命中不在这一屏 · server={serverId} · 行数={Messages.ChatRows.Count}");
        if (fallbackToBottom)
        {
            FollowChatBottom();
        }
    }

    /// <summary>SelectorBar 换栏：两栏结果在输入时已一次算齐，这里只让 ViewModel 切可见性。</summary>
    private void OnSearchTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        Messages.SetSearchTab(ReferenceEquals(sender.SelectedItem, SearchChatTab)
            ? MessagesViewModel.TabChats
            : MessagesViewModel.TabUsers);
    }

    /// <summary>兜底：个别情况下第一次点击只落到焦点、没提交选择（表情面板那枚 SelectorBar 踩过）。
    /// 选中只写 SelectedItem 这一面，别碰 item.IsSelected。</summary>
    private void OnSearchTabItemTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is SelectorBarItem item && !ReferenceEquals(SearchTabs.SelectedItem, item))
        {
            SearchTabs.SelectedItem = item;
            // 有些档位 SelectedItem 不抬 SelectionChanged，这里补一刀（SetSearchTab 幂等）。
            Messages.SetSearchTab(ReferenceEquals(item, SearchChatTab)
                ? MessagesViewModel.TabChats
                : MessagesViewModel.TabUsers);
        }
    }

    /// <summary>点「用户」栏结果：这一行本来就是会话行，直接开对应聊天。</summary>
    private async void OnUserSearchResultClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is MessageRow row)
        {
            await OpenConversationAsync(row);
        }
    }

    /// <summary>点搜索结果：开会话并把命中那条滚进视野 + 高亮，不贴底。</summary>
    private async void OnMessageSearchResultClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not MessageSearchHit hit || hit.Row is null)
        {
            return;
        }

        await OpenConversationAtAsync(hit);
    }

    private Task OpenConversationAtAsync(MessageSearchHit hit)
    {
        PickerFlyout.Hide();
        if (hit.Row is not { } row)
        {
            // 调用方已经拦过这一档；留一道保险，别把 null 带进 OpenChatAsync。
            App.Log($"MSG 命中会话已不在列表 · cid={hit.ConversationId}");
            return Task.CompletedTask;
        }

        return OpenHitAsync(hit.ServerId, () => Messages.OpenChatAsync(row, hit.SortUs), fallbackToBottom: true);
    }

    /// <summary>点引用：跳到被回复那条（没加载就先往上翻几页），并把落点那一行淡入淡出高亮一下。</summary>
    private async void OnQuoteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ChatMessageRow source })
        {
            return;
        }

        if (!Messages.ChatRows.Contains(source))
        {
            // 聊天记录查看器里的那几行不在这面列表上：跳它等于翻一份看不见的会话，
            // 还会把聊天窗的翻页与高亮打在背后的列表上。这一手只在聊天窗里给。
            return;
        }

        ChatMessageRow? target = await Messages.LocateQuotedRowAsync(source);
        if (target is null)
        {
            // 找不到时 ViewModel 已经把话写在发送状态那一行。
            return;
        }

        JumpToChatRow(target, () => FlashRow(target));
    }

    /// <summary>点撤回提示：这一行在「名称 已撤销」与原文之间切换（原文只有本机缓存里有才展得开）。</summary>
    private void OnRecallClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ChatMessageRow row })
        {
            Messages.ToggleRecall(row.ServerId);
        }
    }

    /// <summary>
    /// 点「已读」：在那一行上方弹出读者账号表（20px 头像 + 名字，最多 20 条，超高内部滚动）。
    /// 名单是 VM 那一问（命令 2000）带回来的，只有章亮着的那条响应；名单空就不弹，不出空壳。
    /// </summary>
    private void OnReadClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ChatMessageRow row } || row.ReadVisibility != Visibility.Visible)
        {
            return;
        }

        IReadOnlyList<(ImageSource? Avatar, string Name)> accounts = Messages.CurrentReadAccounts;
        if (accounts.Count == 0)
        {
            return;
        }

        var list = new StackPanel { Spacing = 10 };
        foreach ((ImageSource? avatar, string name) in accounts)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            line.Children.Add(new PersonPicture
            {
                Width = 20,
                Height = 20,
                ProfilePicture = avatar,
                VerticalAlignment = VerticalAlignment.Center,
            });
            line.Children.Add(new TextBlock
            {
                Text = name,
                MaxWidth = 200,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            list.Children.Add(line);
        }

        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.Top,
            Content = new ScrollViewer
            {
                MaxHeight = 320,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = list,
            },
        };
        FlyoutBase.SetAttachedFlyout((FrameworkElement)sender, flyout);
        FlyoutBase.ShowAttachedFlyout((FrameworkElement)sender);
    }

    /// <summary>
    /// 高亮落点那一行：动画（淡入 180ms → 停 1.1s → 淡出 700ms）整个写在
    /// <c>ChatList.ItemContainerStyle</c> 的 <c>Flashed</c> 状态里，这里只把那个容器从 Normal 切到 Flashed。
    /// 状态挂在列表项容器上而不是会话行里，是因为 WinUI 3 的 <see cref="VisualStateManager.GoToState"/>
    /// 只接受 <see cref="Control"/>（包内 metadata 实测只有 GoToState(Control,…)、没有 UWP 的
    /// GoToElementState），而会话行的根是 Grid；<see cref="ListViewItem"/> 本身就是 Control。
    /// 先落一次 Normal：已经在 Flashed 的容器再切一次不会重播。
    /// </summary>
    private void FlashRow(ChatMessageRow target)
    {
        StopFlash();

        if (ChatList.ContainerFromItem(target) is not ListViewItem item)
        {
            App.Log("MSG 高亮失败 · 容器不在（虚拟化还没 realize 这一行）");
            return;
        }

        VisualStateManager.GoToState(item, "Normal", false);
        VisualStateManager.GoToState(item, "Flashed", true);
        _flashedItem = item;
    }

    /// <summary>掐掉落点高亮：切回 Normal 时那条动画会被系统停掉，Opacity 也就回到模板里写死的 0。</summary>
    private void StopFlash()
    {
        if (_flashedItem is not null)
        {
            VisualStateManager.GoToState(_flashedItem, "Normal", false);
            _flashedItem = null;
        }
    }

    /// <summary>表情面板挂在输入框上（以整条输入框为锚点，弹层水平居中）；按钮只负责开合。</summary>
    private void OnEmojiClick(object sender, RoutedEventArgs e)
    {
        if (PickerFlyout.IsOpen)
        {
            PickerFlyout.Hide();
            return;
        }

        ApplyPickerHeight();
        FlyoutBase.ShowAttachedFlyout(ChatInput);
    }

    // ── 弹层高度：按住顶部那条白条上下拖 ────────────────────────────────────────────
    // 记的是"内容高度"（页签+网格那一块，不含白条），这样默认 300 看上去和没做这功能之前一模一样。
    // 上下限只看常量（PickerMinHeight / PickerMaxHeight）：10-28 用户点名最大高度改固定值、小一点，
    // 原先第二道"输入框上沿到窗口顶"的实时夹子已去掉——窗口很矮时超出边界那截由系统裁。

    /// <summary>白条那一行占多高。</summary>
    private const double PickerBarRow = 14;

    /// <summary>顶部常驻搜索框那一行。32 不是挑的数：系统 TextBox 的 <c>MinHeight</c>（TextControlThemeMinHeight）
    /// 就是 32，XAML 里压到 28 会被顶回去，而上下内边距是我们自己写的 0——字贴到框子上沿，与右边那颗垂直居中的
    /// 清除钮错开。现在 XAML 不再写高与内边距，这里按系统那一档记账。</summary>
    private const double PickerSearchRow = 32;

    /// <summary>弹层四行之间共三道 RowSpacing。</summary>
    private const double PickerRowGap = 4;

    /// <summary>记的是"内容高度"（页签+网格），面板实高还要加上面这些把手＝58。</summary>
    private const double PickerChrome = PickerBarRow + PickerSearchRow + PickerRowGap * 3;

    private bool _pickerBarDragging;
    private double _pickerDragStartY;
    private double _pickerDragStartHeight;

    /// <summary>开面板之前把记着的高度落上去。别等 <c>Opened</c> 再设：那时弹层已经量过一遍，会看见它跳一下。</summary>
    private void ApplyPickerHeight() => SetPickerContentHeight(AppSettings().PickerHeight);

    private double PickerContentHeight() => PickerHost.Height - PickerChrome;

    private void SetPickerContentHeight(double want) => PickerHost.Height = ClampedPickerHeight(want) + PickerChrome;

    // 这里必须写全 Models.AppSettings：本文件有一枚同名方法 AppSettings()，裸写 AppSettings.X 会撞成 CS0119
    private double ClampedPickerHeight(double want) =>
        Math.Clamp(want, Models.AppSettings.PickerMinHeight, Models.AppSettings.PickerMaxHeight);

    private void OnPickerBarPressed(object sender, PointerRoutedEventArgs e)
    {
        _pickerDragStartY = e.GetCurrentPoint(null).Position.Y;
        _pickerDragStartHeight = PickerContentHeight();
        _pickerBarDragging = PickerResizeBar.CapturePointer(e.Pointer);
    }

    private void OnPickerBarMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_pickerBarDragging)
        {
            return;
        }

        // 面板挂在输入框上方，长高是往上顶，所以指针往上走（Y 变小）＝高度变大
        double y = e.GetCurrentPoint(null).Position.Y;
        SetPickerContentHeight(_pickerDragStartHeight + (_pickerDragStartY - y));
    }

    private void OnPickerBarReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_pickerBarDragging)
        {
            return;
        }

        _pickerBarDragging = false;
        PickerResizeBar.ReleasePointerCapture(e.Pointer);
        AppSettings().PickerHeight = PickerContentHeight();   // 只由真拖过这一下写（与页签记忆同口径）
    }

    /// <summary>指针被别处抢走（切窗口、被系统打断）：只断手感，不改已落定的高度。这枚事件是老式 PointerEventHandler，参数就是 PointerRoutedEventArgs。</summary>
    private void OnPickerBarCaptureLost(object sender, PointerRoutedEventArgs e) => _pickerBarDragging = false;

    /// <summary>Flyout 打开：把页签摆回上一次停的那一格，并按那一格取数据。
    /// 摆位与取数都走 <see cref="SelectTabAsync"/> 这一双手，不另开第二条刷新路。</summary>
    private async void OnPickerFlyoutOpened(object? sender, object e)
    {
        // 这枚弹层的 Opened 已被本处理器占住，主题补色写在最前面
        App.ApplyFlyoutTheme(sender!, e);
        AnimatedSticker.SetHostSuspended("messages-picker", false);
        await SelectTabAsync(TabFromSettings(AppSettings()), remember: false);
    }

    /// <summary>弹层挂在独立顶层、不跟着主窗根元素的运行期主题翻，开一次补一次（算法在 App.ApplyFlyoutTheme）。</summary>
    private void ThemeRefresh_Opened(object sender, object e) => App.ApplyFlyoutTheme(sender, e);

    private static ViewModels.AppSettingsViewModel AppSettings() =>
        ((App)Application.Current).ViewModel.AppSettingsVM;

    /// <summary>设置里那一枚键对应屏上哪一格；认不出的一律回表情格（设置那头也有一道同样的白名单）。</summary>
    private SelectorBarItem TabFromSettings(ViewModels.AppSettingsViewModel settings) => settings.PickerTab switch
    {
        "Recent" => RecentStickerTab,
        "Favorite" => FavoriteStickerTab,
        "Trending" => TrendingStickerTab,
        "Search" => SearchStickerTab,
        _ => EmojiTab,
    };

    /// <summary>只有用户亲手点页签这一下才写记忆（与评论面板开合同一条口径：程序摆位不写）。
    /// 盘上的键就是贴纸来源那枚枚举的名字（Recent / Favorite / Trending / Search）再加表情格的 "Emoji"——
    /// <b>改 <see cref="StickerSource"/> 的成员名等于改盘上的键</b>，要配套迁移。</summary>
    private void RememberTab(SelectorBarItem item) =>
        AppSettings().PickerTab = ReferenceEquals(item, EmojiTab) ? "Emoji" : StickerSourceOf(item).ToString();

    /// <summary>这一格对应表情包哪一个来源；认不出的都按热门（表情格不走这条路，见 <see cref="RenderTabAsync"/>）。</summary>
    private StickerSource StickerSourceOf(SelectorBarItem item)
    {
        if (ReferenceEquals(item, RecentStickerTab))
        {
            return StickerSource.Recent;
        }

        if (ReferenceEquals(item, FavoriteStickerTab))
        {
            return StickerSource.Favorite;
        }

        if (ReferenceEquals(item, SearchStickerTab))
        {
            return StickerSource.Search;
        }

        return StickerSource.Trending;
    }

    /// <summary>已经上屏的那一格。同一枚不再重复取数（重点同一格不该再发那一发请求）。</summary>
    private SelectorBarItem? _renderedTab;

    /// <summary>程序自己摆页签时立着的一枚闸：这一路抬起的 SelectionChanged 既不算"用户手点"（别写记忆），
    /// 也不许再刷第二遍（这一路自己负责取数）。</summary>
    private bool _pickerSetting;
    private Storyboard? _pickerMotion;

    private void OnPickerTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (PickerFlyout is null || !PickerFlyout.IsOpen || _pickerSetting)
        {
            return;
        }

        // 只认 SelectorBar 自己那一面：item 的 IsSelected 不作数（两枚同时亮就是这么来的）。
        SelectorBarItem? tab = sender.SelectedItem as SelectorBarItem;

        // 弹层首次显示时 SelectorBar 会补发一发 SelectionChanged，而且它比 Flyout.Opened 还早
        // （10-29 实测早 131ms），带的是 XAML 里钉死的那格＝表情。那一发不是用户点的：屏上本来就已经
        // 是表情，所以按"同值早退"挡掉。没上过屏时把 _renderedTab 当表情看，少了这一层它就会冒充手点
        // 把记忆顶成 Emoji——重启后第一页掉回表情正是这条（数字：存=Favorite → 那一发之后 存=Emoji）。
        if (tab is null || ReferenceEquals(tab, _renderedTab ?? EmojiTab))
        {
            return;
        }

        _ = SelectTabAsync(tab, remember: true);
    }

    /// <summary>兜底：个别情况下第一次点击只落到焦点、没提交选择。这一发是用户真点的，所以照写记忆。</summary>
    private void OnPickerTabItemTapped(object sender, TappedRoutedEventArgs e)
    {
        if (PickerFlyout is null || !PickerFlyout.IsOpen || _pickerSetting)
        {
            return;
        }

        if (sender is SelectorBarItem item && !ReferenceEquals(PickerTabs.SelectedItem, item))
        {
            _ = SelectTabAsync(item, remember: true);
        }
    }

    /// <summary>摆页签并按那一格取数。<b>选中只写 <c>SelectorBar.SelectedItem</c> 这一面</b>——
    /// 往 item 的 <c>IsSelected</c> 上写，页签栏不认，还会留下"两枚同时亮、SelectedItem 是空的"那种场面，
    /// 读回来就掉进默认那一格（10-29 探针实测）。这一路自己抬起的那发 SelectionChanged 由
    /// <see cref="_pickerSetting"/> 挡回去，所以同一拍只刷一遍；<see cref="_renderedTab"/> 是第二道夹，
    /// 管事件晚一拍才抬的情况。</summary>
    private async Task SelectTabAsync(SelectorBarItem tab, bool remember)
    {
        SelectorBarItem? previous = _renderedTab;
        bool animate = previous is not null;
        bool forward = PickerTabIndex(tab) >= PickerTabIndex(previous ?? EmojiTab);

        _pickerSetting = true;
        try
        {
            PickerTabs.SelectedItem = tab;
        }
        finally
        {
            _pickerSetting = false;
        }

        _renderedTab = tab;
        if (remember)
        {
            RememberTab(tab);
        }

        await RenderTabAsync(tab, animate, forward);
    }

    private int PickerTabIndex(SelectorBarItem tab)
    {
        if (ReferenceEquals(tab, EmojiTab))
        {
            return 0;
        }

        if (ReferenceEquals(tab, RecentStickerTab))
        {
            return 1;
        }

        if (ReferenceEquals(tab, FavoriteStickerTab))
        {
            return 2;
        }

        if (ReferenceEquals(tab, TrendingStickerTab))
        {
            return 3;
        }

        return ReferenceEquals(tab, SearchStickerTab) ? 4 : 0;
    }

    private void ResetPickerMotion()
    {
        _pickerMotion?.Stop();
        _pickerMotion = null;
        EmojiPane.Opacity = 1;
        StickerPane.Opacity = 1;
        EmojiPaneShift.X = 0;
        StickerPaneShift.X = 0;
    }

    private void UpdatePickerClip()
    {
        if (PickerContentHost.ActualWidth <= 0 || PickerContentHost.ActualHeight <= 0)
        {
            return;
        }

        PickerContentHost.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, PickerContentHost.ActualWidth, PickerContentHost.ActualHeight),
        };
    }

    private async Task RenderTabAsync(SelectorBarItem tab, bool animate, bool forward)
    {
        bool emoji = ReferenceEquals(tab, EmojiTab);
        FrameworkElement incoming = emoji ? EmojiPane : StickerPane;
        FrameworkElement outgoing = emoji ? StickerPane : EmojiPane;
        bool crossFade = animate && outgoing.Visibility == Visibility.Visible;

        ResetPickerMotion();
        incoming.Visibility = Visibility.Visible;
        if (crossFade)
        {
            UpdatePickerClip();
            _pickerMotion = TabPaneMotion.Slide(
                incoming,
                TabPaneMotion.ShiftOf(incoming),
                outgoing,
                TabPaneMotion.ShiftOf(outgoing),
                PickerContentHost.ActualWidth,
                forward);
            _pickerMotion.Begin();
        }
        else
        {
            outgoing.Visibility = Visibility.Collapsed;
            if (animate)
            {
                _pickerMotion = TabPaneMotion.Refresh(
                    incoming,
                    TabPaneMotion.ShiftOf(incoming),
                    forward);
                _pickerMotion.Begin();
            }
        }

        // 页签切回表情时贴纸容器只是 Collapsed，里面的 AnimatedSticker 不会收到
        // Unloaded；不点名停表它会在背后继续逐帧解码。
        AnimatedSticker.SetHostSuspended("messages-picker", emoji);
        if (emoji)
        {
            await ShowEmojiAsync();
        }
        else
        {
            await Messages.ShowStickerPaneAsync(StickerSourceOf(tab));
        }
    }

    private async void OnStickerMoreClick(object sender, RoutedEventArgs e) =>
        await Messages.LoadMoreStickersAsync();

    /// <summary>搜索框提交＝按<b>当前那一格</b>分流，防抖到期与回车走同一双手（回车只是不等防抖）：
    /// 「表情」＝在已装好的官方表情表里本地滤（官方没有关键词端点，一次给全 214 条，见 <see cref="ApplyEmojiFilter"/>）；
    /// 其余四格里有词＝切到「搜索」那一格发官方那一发，外加按自己起的名字搜本机那本账。
    /// 最近/收藏/热门那三格不吃这个词，照旧各自显示自己的列表——571/596 枚收藏连名字都没有，
    /// 拿关键词去滤它们基本滤不出东西，反而看着像坏了。</summary>
    private async Task SubmitPickerSearchAsync()
    {
        string word = PickerSearchBox.Text.Trim();

        if (ReferenceEquals(_renderedTab, EmojiTab))
        {
            // 空词也要理：那意味着"把整张表铺回来"
            await ShowEmojiAsync();
            return;
        }

        if (word.Length == 0)
        {
            return;   // 贴纸这一侧空词没得搜，别把人从当下那一格甩到搜索格
        }

        Messages.SetSearchKeyword(word);

        // 是搜索框把人送到搜索那一格的，不是他手点页签 → 按口径不写进"上次那一格"。
        await SelectTabAsync(SearchStickerTab, remember: false);
    }

    private async void OnPickerSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        e.Handled = true;
        _searchDebounceTimer?.Stop();   // 立刻提交，顺手掐掉还在排队的那一发
        await SubmitPickerSearchAsync();
    }

    /// <summary>弹层开着 AllowFocusOnInteraction（不然搜索框打不进字），点里面就会把焦点从主输入框拿走；
    /// 关掉时把焦点还回去，"选完表情接着打字"才不断。还在排队的防抖也一起掐掉：面板都关了，那一发没有读者。</summary>
    private void OnPickerFlyoutClosed(object? sender, object e)
    {
        AnimatedSticker.SetHostSuspended("messages-picker", true);
        _searchDebounceTimer?.Stop();
        ChatInput.Focus(FocusState.Programmatic);
    }

    private async void OnStickerClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id }
            && Messages.StickerItems.FirstOrDefault(s => s.Id == id) is { } item)
        {
            await SendStickerAsync(item.Sticker);
        }
    }

    private async void OnStickerFavoriteClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string id })
        {
            await Messages.ToggleStickerFavoriteAsync(id);
        }
    }

    // ── 会话行的右键菜单 ────────────────────────────────────────────────────────
#if !HAS_UNO
    /// <summary>会话行存盘那一手（下载）的挡重入——只在 Windows 档存在（Uno 没 FolderPicker，
    /// 菜单里也不摆这一枚；字段跟着方法一起留在 Windows 侧，免得在另一档落一枚从没用人）。
    /// 进度与取消都不再归它管：那一行现在挂在 <see cref="DownloadTracker"/> 的下载格上。</summary>
    private bool _savingChat;
#endif
    /// <summary>
    /// 整张菜单只在这一个地方挂：<see cref="UIElement.ContextRequestedEvent"/> 是冒泡事件，注册在
    /// <c>ChatList</c> 一层就盖住所有行——会话模板有好几份（普通行 / 系统行 / 撤回行，见
    /// <c>ChatTemplateSelector</c>），逐份去 XAML 里挂要吃两次"成对搬"（本文件的 XAML 有
    /// Windows 与 Skia 两份副本，改动必须同步）。弹层同样在代码里造：<see cref="ChatKind"/> 决定摆哪些项，
    /// 两边同源一份实现，比两份 XAML 各写一遍更不容易漂。贴纸那枚原先自挂在 Border 上的弹层已并进来。
    /// </summary>
    private void OnChatRowContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (_suspended || args.OriginalSource is not DependencyObject origin)
        {
            return;
        }

        ChatMessageRow? row = ChatRowOf(origin);
        if (row is null)
        {
            return;
        }

        MenuFlyout menu = BuildChatMenu(row);
        if (menu.Items.Count == 0)
        {
            // 空盒子比不弹还难看（贴纸那一手原本就是这个判据）。
            args.Handled = true;
            return;
        }

        FrameworkElement anchor = ChatRowContainerOf(origin) ?? ChatList;
        // WinUI 3 的 ContextRequestedEventArgs 只有 TryGetPosition（UWP 那枚 GetPosition 没投影过来），
        // 拿不到指针位置就退回贴着整行左边出。ShowMode 走 Transient：点别处即收，与音量/收藏夹那两枚同口径。
        var options = new FlyoutShowOptions { ShowMode = FlyoutShowMode.Transient, Placement = FlyoutPlacementMode.Bottom };
        if (args.TryGetPosition(anchor, out var where))
        {
            options.Position = where;
        }

        menu.ShowAt(anchor, options);
        args.Handled = true;
    }

    /// <summary>按行的种类与归属现摆菜单：能力判据全在 <see cref="ChatMessageRow"/> 那侧，
    /// 这里只负责"能不能摆"，不再判第二遍——两边各判一次迟早判出两个答案。缺项不摆假项。
    /// 项的次序照官网：回复、复制、分享、多选、下载、撤回、删除，表情包另有「收藏表情」。</summary>
    private MenuFlyout BuildChatMenu(ChatMessageRow row)
    {
        var menu = new MenuFlyout();

        void Add(string text, RoutedEventHandler onClick)
        {
            var item = new MenuFlyoutItem { Text = text, Tag = row };
            item.Click += onClick;
            menu.Items.Add(item);
        }

        // 表情包的 id 到右键这一刻才最后定：正文没带 image_id 的老消息要拿地址回认一次本机清单
        // （表情面板的资源可能比这条消息晚到）。认不出就不摆这一枚。
        bool canCollectSticker = row.Kind == ChatKind.Sticker && row.TryResolveStickerId();

        if (row.CanReply)
        {
            Add("回复", OnChatReplyClick);
        }

        if (row.CanCopy)
        {
            Add("复制", OnChatCopyClick);
        }

        if (row.CanShare)
        {
            AddShareSubmenu(menu, row);
        }

        if (row.CanSelect)
        {
            Add("多选", OnChatMultiSelectClick);
        }

        if (row.CanDownload && DiskSave.Supported)
        {
            Add("下载", OnChatDownloadClick);
        }

        if (row.CanRecall)
        {
            Add("撤回", OnChatRecallClick);
        }

        if (canCollectSticker)
        {
            Add(row.StickerFavoriteText, OnChatStickerFavoriteClick);
        }

        if (row.CanDelete)
        {
            Add("删除", OnChatDeleteClick);
        }

        // 一行右键出来是空的，光看界面永远猜不出为什么（是种类判错、还是地址/id 没解出来）。
        // 这一笔把三枚判据与种类一起落日志，下次现场一眼对账；日志写不下去不算事（App.Log 自己挡）。
        App.Log($"MSG 菜单 id={row.ServerId} kind={row.Kind} 项={menu.Items.Count}"
            + $" 复制={row.CanCopy} 下载={row.CanDownload}(存盘档={DiskSave.Supported})"
            + $" 收藏={canCollectSticker} 图址={(row.Kind == ChatKind.Photo ? row.PhotoSourceUrl.Length : 0)}"
            + $" 贴纸id={row.StickerId} 撤回={row.CanRecall} 删除={row.CanDelete}");
        return menu;
    }

    /// <summary>回复：把这一行设成输入框上方的引用条，不立刻发——官网也是点了之后回到输入框打字。</summary>
    private void OnChatReplyClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: ChatMessageRow row })
        {
            return;
        }

        Messages.BeginReply(row);
    }

    /// <summary>撤回：官网点一下就撤，不弹确认（菜单本身已经是一次有意的点按），结果写状态行。</summary>
    private async void OnChatRecallClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: ChatMessageRow row })
        {
            return;
        }

        await Messages.RecallRowAsync(row);
    }

    /// <summary>删除：只删自己这一侧，对方那条不动（服务端不推提示，所以界面当场摘行）。</summary>
    private async void OnChatDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: ChatMessageRow row })
        {
            return;
        }

        await Messages.DeleteRowAsync(row);
    }

    /// <summary>
    /// 下载这一行：图片存服务端那张原图的签名地址，分享卡先取一次详情拿播放链再存 mp4
    /// （聊天里的分享卡只带 id 与封面，播放地址不在正文里，这一步省不掉）。
    /// Uno 档不摆这一枚（<see cref="DiskSave.Supported"/> 为假），方法体整块留在 Windows 侧。
    /// </summary>
    private async void OnChatDownloadClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: ChatMessageRow row })
        {
            return;
        }

#if !HAS_UNO
        if (_savingChat)
        {
            Messages.NoteSendStatus("已经有一发在存盘，等它落地再点。");
            return;
        }

        _savingChat = true;
        try
        {
            string url;
            string title;
            string tail;
            string ext;
            bool pictures;
            byte[]? plainBytes = null;

            if (row.Kind == ChatKind.Photo)
            {
                url = row.PhotoSourceUrl;
                title = "抖音图片";
                tail = row.ServerId.ToString();
                ext = ImageExtOf(url);
                pictures = true;
                if (ImImageCrypto.HasKey(row.PhotoSkey))
                {
                    // 私信图片的地址取回来是密文（钥匙在正文 skey 里），照原样流式存会落一张打不开的"图"。
                    // 先解开落到本地缓存，再从那儿搬去用户挑的文件夹——文件名里的扩展名是按文件头认的。
                    Messages.NoteSendStatus("正在解这张图…");
                    plainBytes = await ImImageCache.ResolveBytesAsync(
                        url, row.PhotoSkey, CancellationToken.None, row.PhotoMd5, verifyContent: true);
                    if (plainBytes is null)
                    {
                        Messages.NoteSendStatus("这张图解不开（钥匙或地址不对），没存");
                        return;
                    }

                    ext = ImImageCache.ExtOf(plainBytes);
                }
            }
            else
            {
                Messages.NoteSendStatus("正在取这条视频的播放地址…");
                Contracts.VideoCard? card =
                    await Douyin.Feed.VideoDetailAsync(row.ShareVideoId, CancellationToken.None);
                if (card is null || card.Play.Length == 0)
                {
                    Messages.NoteSendStatus("这条视频的播放地址没取到，存不了");
                    return;
                }

                url = card.Play;
                title = card.Desc;
                tail = card.Id;
                ext = ".mp4";
                pictures = false;
            }

            // 进度不再写那行状态字（一次只存一句话，下一条提示就把"正在保存…"冲掉），
            // 改成在顶栏那张开着的下载进度表里挂一行，那行自带「取消」——几十兆的东西不能说停不下来。
            DownloadJob job = DownloadTracker.Begin(DiskSave.SafeBaseName(title, "抖音", tail) + ext);
            var progress = new Progress<DownloadTick>(job.Report);

            Messages.NoteSendStatus("选个文件夹就开始保存…");
            try
            {
                string? saved = plainBytes is null
                    ? await DiskSave.SaveFromUrlAsync(
                        XamlRoot, url, title, tail, ext, pictures, progress, job.Token)
                    : await DiskSave.SaveFromBytesAsync(XamlRoot, plainBytes, title, tail, ext, pictures);
                if (saved is null)
                {
                    DownloadTracker.Drop(job);   // 文件夹没选：这行没意义，别留在屏上
                    Messages.NoteSendStatus("没存（文件夹没选）");
                }
                else
                {
                    job.Finish(saved);
                    Messages.NoteSendStatus("已保存：" + saved);
                }
            }
            catch (Exception ex)
            {
                job.Fail(ex.Message);
                throw;
            }
        }
        catch (Exception ex)
        {
            App.Log("MSG 下载失败 " + ex.GetType().Name + " · " + ex.Message
                + " · 0x" + ex.HResult.ToString("X8")
                + " · " + (ex.StackTrace ?? string.Empty).ReplaceLineEndings(" ⏎ "));
            Messages.NoteSendStatus("保存失败：" + ex.Message);
        }
        finally
        {
            _savingChat = false;
        }
#endif
    }

    /// <summary>图片存盘用的扩展名：照地址尾段认（抖音图床给的是 .jpeg/.webp/.png 这类），认不出退回 .jpg。</summary>
    private static string ImageExtOf(string url)
    {
        string path = url.Split(['?', '#'])[0];
        int dot = path.LastIndexOf('.');
        if (dot < 0 || dot == path.Length - 1)
        {
            return ".jpg";
        }

        string ext = path[dot..].ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp" ? ext : ".jpg";
    }

    /// <summary>「分享」这一枚做成子菜单：点开就是最近 12 个能发出去的会话（照视频页分享面板同一份来源）。
    /// 会话列表还没装载时不摆这一枚——空子菜单比不摆更糟，点了什么也没有。</summary>
    private void AddShareSubmenu(MenuFlyout menu, ChatMessageRow row)
    {
        IReadOnlyList<ShareTargetRow> targets = Messages.ForwardTargets();
        if (targets.Count == 0)
        {
            return;
        }

        var sub = new MenuFlyoutSubItem { Text = "分享" };
        foreach (ShareTargetRow target in targets)
        {
            // 行 + 目标两个值一起要带进回调，Tag 只有一枚——用闭包捕获，不为这一手另造一种 Tag 形状
            // （面板里其余几手读的都是单值 Tag，混两种形状迟早读错）。
            MenuFlyoutItem item = new() { Text = target.Name };
            item.Click += async (_, _) => await Messages.ForwardRowAsync(row, target.Conversation, target.Name);
            sub.Items.Add(item);
        }

        menu.Items.Add(sub);
    }

    /// <summary>菜单里那枚「多选」：带着这一行进模式——第一下就把这一行勾上，点完不用再补一下。</summary>
    private void OnChatMultiSelectClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: ChatMessageRow row })
        {
            Messages.BeginSelect(row);
        }
    }

    /// <summary>行首勾选框：换勾选状态（ViewModel 里第一下进模式、最后一下自动退出，不留一条空命令条）。</summary>
    private void OnChatSelectClick(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { Tag: ChatMessageRow row })
        {
            Messages.ToggleSelect(row);
        }
    }

    /// <summary>命令条上的「转发」：弹会话清单（与单条分享同一份来源），点谁就把勾上的那些条逐条发给谁。</summary>
    private void OnForwardSelectedClick(object sender, RoutedEventArgs e) => ShowForwardTargetPicker(
        sender, static (m, conv, name) => m.ForwardSelectedAsync(conv, name), "转不了");

    /// <summary>命令条上的「合并转发」：目标清单与逐条转发同一份来源，但走 136 那一发——
    /// 一张「聊天记录」卡，不是 N 条散消息，所以是另一颗按钮而不是转发的一项。</summary>
    private void OnMergeForwardSelectedClick(object sender, RoutedEventArgs e) => ShowForwardTargetPicker(
        sender, static (m, conv, name) => m.MergeForwardSelectedAsync(conv, name), "合并转发发不出去");

    /// <summary>把"挑一个会话，然后把选中的那批发过去"这一手抽出来：两发只差最后调哪个方法。</summary>
    private void ShowForwardTargetPicker(
        object sender, Func<ViewModels.MessagesViewModel, Contracts.ImConversation, string, Task> pick, string failNote)
    {
        if (sender is not FrameworkElement anchor)
        {
            return;
        }

        IReadOnlyList<ShareTargetRow> targets = Messages.ForwardTargets();
        if (targets.Count == 0)
        {
            Messages.NoteSendStatus("会话列表没装载上，" + failNote + "。");
            return;
        }

        var menu = new MenuFlyout();
        foreach (ShareTargetRow target in targets)
        {
            MenuFlyoutItem item = new() { Text = target.Name };
            item.Click += async (_, _) => await pick(Messages, target.Conversation, target.Name);
            menu.Items.Add(item);
        }

        menu.ShowAt(anchor);
    }

    /// <summary>引用条上那颗 X：撤掉这一发的引用，输入框回到普通发送。</summary>
    private void OnReplyCancelClick(object sender, RoutedEventArgs e) => Messages.CancelReply();

    /// <summary>命令条上的「删除」：把勾上的那几条从自己这一侧删掉（一条一发，服务端没有批量口）。</summary>
    private async void OnDeleteSelectedClick(object sender, RoutedEventArgs e) => await Messages.DeleteSelectedAsync();

    /// <summary>命令条上的「取消」：退出多选模式，勾选账本清空。</summary>
    private void OnSelectCancelClick(object sender, RoutedEventArgs e) => Messages.ExitSelect();

    /// <summary>从命中元素往上找这一行的 <see cref="ChatMessageRow"/>：列表项容器里的元素 DataContext
    /// 就是那一行；走到 ChatList 还没找到就当没命中（不拿面板级的 DataContext 凑）。</summary>
    private ChatMessageRow? ChatRowOf(DependencyObject origin)
    {
        for (DependencyObject? o = origin; o is not null; o = VisualTreeHelper.GetParent(o))
        {
            if (o is FrameworkElement { DataContext: ChatMessageRow row })
            {
                return row;
            }

            if (ReferenceEquals(o, ChatList))
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>菜单的锚点用整行的容器（贴着那一行出，而不是贴着指针命中的那颗字）；摸不到容器退回列表。</summary>
    private FrameworkElement? ChatRowContainerOf(DependencyObject origin)
    {
        for (DependencyObject? o = origin; o is not null; o = VisualTreeHelper.GetParent(o))
        {
            if (o is ListViewItem)
            {
                return (FrameworkElement)o;
            }

            if (ReferenceEquals(o, ChatList))
            {
                return null;
            }
        }

        return null;
    }

#if !HAS_UNO
    /// <summary>
    /// 正文块装好文本命令栏。官方 <c>TextCommandBarFlyout</c> 的「复制」是内置命令、改不了内容，
    /// 所以按 Command bar flyout 文档的口径（"A CommandBarFlyout can be used to replace the default
    /// text commands on text controls" / "assign a flyout to SelectionFlyout"）把
    /// SelectionFlyout / ContextFlyout 换掉：复制走我们自己那份带 <c>[码]</c> 的选区文本。
    /// 这里用工程里右键菜单统一的 MenuFlyout（同为系统原生控件），两个属性各挂一份实例。
    /// </summary>
    private void OnChatBodyLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not RichTextBlock block)
        {
            return;
        }

        block.SelectionFlyout = MakeChatTextMenu(block);
        block.ContextFlyout = MakeChatTextMenu(block);
    }

    /// <summary>
    /// 图片消息那一格真正进入视觉树时才让行去取图。这里不能把它当成"每次滚回来都重试"：
    /// 行的 <see cref="ChatMessageRow.EnsurePhotoLoaded"/> 自己幂等，失败就留占位，重进会话再说。
    /// </summary>
    private void OnChatPhotoLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image { Tag: ChatMessageRow row })
        {
            row.EnsurePhotoLoaded();
        }
    }

    private static MenuFlyout MakeChatTextMenu(RichTextBlock block)
    {
        var menu = new MenuFlyout();

        var copy = new MenuFlyoutItem { Text = "复制" };
        copy.Click += (_, _) =>
        {
            string text = EmojiText.SelectionWithCodes(block);
            if (text.Length > 0)
            {
                WriteChatClipboard(text);
            }
        };
        menu.Items.Add(copy);

        var all = new MenuFlyoutItem { Text = "全选" };
        all.Click += (_, _) => block.SelectAll();
        menu.Items.Add(all);
        return menu;
    }

    /// <summary>Ctrl+C 直达：RichTextBlock 没有 TextBox 那种 CopyingToClipboard 事件，只能在键盘这一层拦。</summary>
    private void OnChatCopyKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.C
            || !InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down))
        {
            return;
        }

        string? wanted = EmojiText.ActiveSelectionWithCodes();
        if (string.IsNullOrEmpty(wanted))
        {
            return;
        }

        WriteChatClipboard(wanted);
        args.Handled = true;
    }

    private static void WriteChatClipboard(string text)
    {
        var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
        pkg.SetText(text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
        try
        {
            Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
        }
        catch (Exception flushEx)
        {
            App.Log("MSG 选区复制 Flush 没成（忽略）" + flushEx.GetType().Name);
        }
    }
#endif

    /// <summary>复制这一行的文字。表情码按原样进剪贴板（<c>[捂脸]</c> 这种），与输入框取正文同一口径，
    /// 粘到别处或粘回输入框都还能认。Flush 是免打包 WinUI3 那一步：不 Flush，关掉应用剪贴板就空了。</summary>
    private void OnChatCopyClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: ChatMessageRow row })
        {
            return;
        }

        try
        {
            var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
            pkg.SetText(row.Text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
            try
            {
                // Flush 只决定"关掉应用后剪贴板还在不在"，写成功这一手就算成了；
                // 它抛（免打包档实测会）不该把已经写进去的复制报成失败。
                Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
            }
            catch (Exception flushEx)
            {
                App.Log("MSG 复制 Flush 没成（忽略）" + flushEx.GetType().Name + " 0x" + flushEx.HResult.ToString("X8"));
            }

            string clip = row.Text.Length > 24 ? row.Text[..24] + "…" : row.Text;
            Messages.NoteSendStatus("已复制：" + clip);
        }
        catch (Exception ex)
        {
            App.Log("MSG 复制失败 " + ex.GetType().Name + " 0x" + ex.HResult.ToString("X8") + " · " + ex.Message);
            Messages.NoteSendStatus("复制没成：" + ex.GetType().Name + " 0x" + ex.HResult.ToString("X8"));
        }
    }

    /// <summary>聊天里对一枚贴纸点「收藏表情」：id/uri/图址是解这条正文时存下的（<see cref="ChatMessageRow.StickerId"/>），
    /// 走的是表情面板那一侧同一条 collect 写链，不另开第二条。</summary>
    private async void OnChatStickerFavoriteClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: ChatMessageRow row })
        {
            await Messages.CollectChatStickerAsync(row);
        }
    }

    /// <summary>卡一 realize 就自己把"按下"这一手挂上。<b>XAML 里写 <c>PointerPressed=</c> 是没用的</b>：
    /// ButtonBase 的类处理器会把 PointerPressed 标成已处理（它靠这一手抬 Click），同一元素上的实例处理器
    /// 压根轮不到——10-28 那枚探针一行都没落进日志就是这个原因，白误判一轮"右键没命中"。
    /// <c>AddHandler(..., handledEventsToo:true)</c> 才是这一族的正解（Uno 的 XAML 里连
    /// <c>PreviewPointerPressed</c> 都不给挂，闸门验过）。虚拟化会反复 Loaded，先 Remove 再 Add，别叠。</summary>
    private void OnStickerTileLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Button tile)
        {
            return;
        }

        var handler = new PointerEventHandler(OnStickerTilePointerPressed);
        tile.RemoveHandler(PointerPressedEvent, handler);
        tile.AddHandler(PointerPressedEvent, handler, handledEventsToo: true);
    }

    /// <summary>改名弹层要贴着的那枚卡：在这枚卡上**按下右键**那一刻记下它。
    /// 代价：Shift+F10 那一手不经过这里，<see cref="_renameAnchor"/> 是空的 → 弹层退回贴在面板上。</summary>
    private void OnStickerTilePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(null).Properties.IsRightButtonPressed)
        {
            return;
        }

        _renameAnchor = sender as FrameworkElement;
    }

    private StickerItem? _renaming;
    private FrameworkElement? _renameAnchor;

    /// <summary>右键「自定义名称」→ 弹层贴着这枚卡。框里只预填"自己起过的"那个名字，官方原名不填——
    /// 否则一保存就把原名钉成了一枚清不掉的覆写；留空＝撤掉覆写（服务端没有改名这个口，见 <see cref="ImStickerNameStore"/>）。</summary>
    private void OnStickerRenameClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: string id }
            || Messages.StickerItems.FirstOrDefault(s => s.Id == id) is not { } item)
        {
            return;
        }

        _renaming = item;
        RenamePreview.Source = item.Image;
        RenameBox.Text = item.CustomName;
        RenameBox.MaxLength = ImStickerNameStore.MaxNameLength;   // 上限只认账本那一枚常量，XAML 里不抄第二份

        // 整块面板只有那一份改名弹层（挂在 PickerHost 上，见 XAML 注释），显示时按当下这枚卡定位。
        // 填内容放在 ShowAt 之前、不挂 Opening：弹层里那几枚控件是面板加载时就建好的对象树，
        // 提前写一样能显示；而 <c>Opening</c> 那枚事件的 sender 两边声明不一致（WinUI 是 FlyoutBase、
        // Uno 是 object），共享文件里挂它必倒一边。
        FlyoutBase.GetAttachedFlyout(PickerHost)?.ShowAt(_renameAnchor ?? PickerHost);

        // 刚 ShowAt 那一下焦点还进不去弹层里的框；挪下一拍，顺手全选——改名就是要在原名上盖一层。
        DispatcherQueue.TryEnqueue(() =>
        {
            RenameBox.Focus(FocusState.Programmatic);
            RenameBox.SelectAll();
        });
    }

    private void OnRenameBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            CommitRename();
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            RenameFlyout.Hide();
        }
    }

    private void OnRenameSaveClick(object sender, RoutedEventArgs e) => CommitRename();

    private void OnRenameCancelClick(object sender, RoutedEventArgs e) => RenameFlyout.Hide();

    /// <summary>落名收弹层。留空＝撤掉自定义、回到官方原名（与 <see cref="ImStickerNameStore.SetName"/> 同口径）。</summary>
    private void CommitRename()
    {
        if (_renaming is { } item)
        {
            Messages.SetStickerName(item.Sticker, RenameBox.Text);
        }

        RenameFlyout.Hide();
    }

    private async Task ShowEmojiAsync()
    {
        if (_emojiBuilt)
        {
            // 表早就在内存里了，但词可能在「表情包」那一格期间改过：回到这一格按当下的词重铺一遍
            ApplyEmojiFilter();
            return;
        }

        SetPickerStatus("正在读取官方表情…");
        try
        {
            if (await Messages.EnsureEmojisAsync() is not { Count: > 0 })
            {
                SetPickerStatus("表情表是空的");
                return;
            }

            _emojiBuilt = true;
            ApplyEmojiFilter();
        }
        catch (Exception ex)
        {
            SetPickerStatus("表情读取失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 顶部搜索框的词落到「表情」这一格＝<b>纯本地过滤</b>：官方 <c>emoji/list</c> 一次给全（hide=0 那 214 条）、
    /// 根本没有关键词端点，所以表一装好就地按码里的中文滤（<c>[微笑]</c>），不走网络。
    /// 认的是<b>框里当下那串</b>；空词＝铺回整张表。
    /// </summary>
    private void ApplyEmojiFilter()
    {
        string word = PickerSearchBox.Text.Trim();
        IReadOnlyList<EmojiItem> hits = word.Length == 0
            ? EmojiCatalog.List
            : [.. EmojiCatalog.List.Where(e => e.Code.Contains(word, StringComparison.OrdinalIgnoreCase))];

        ShowEmojiTiles(hits);
        SetPickerStatus(word.Length > 0 && hits.Count == 0 ? $"没有名字里有「{word}」的表情" : string.Empty);
    }

    /// <summary>
    /// 搜索框的防抖打在<b>框</b>上，不挑页签：每次按键都把那一发定时器停掉重开，停手 <see cref="PickerSearchDebounceMs"/>
    /// 才算提交一次，到期走 <see cref="SubmitPickerSearchAsync"/>（按当下那一格分流）。
    /// 回车是同一条路，只是不等防抖。
    /// </summary>
    private void OnPickerSearchTextChanged(object sender, TextChangedEventArgs args)
    {
        if (_searchDebounceTimer is null)
        {
            _searchDebounceTimer = DispatcherQueue.CreateTimer();
            _searchDebounceTimer.Interval = TimeSpan.FromMilliseconds(PickerSearchDebounceMs);
            _searchDebounceTimer.IsRepeating = false;
            _searchDebounceTimer.Tick += async (_, _) =>
            {
                _searchDebounceTimer!.Stop();
                await SubmitPickerSearchAsync();
            };
        }

        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void ShowEmojiTiles(IReadOnlyList<EmojiItem> list)
    {
        var tiles = new List<EmojiTile>(list.Count);
        foreach (EmojiItem emoji in list)
        {
            tiles.Add(new EmojiTile(emoji));
        }

        EmojiRepeater.ItemsSource = tiles;
    }

    private void OnEmojiTileClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: EmojiItem emoji })
        {
            _ = InsertEmojiAsync(emoji);
        }
    }

    private void SetPickerStatus(string text)
    {
        PickerStatus.Text = text;
        PickerStatus.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 插一个官方表情（真图片 + 透明标签）。图先转 PNG——RichEditBox.InsertImage 不认图床给的 webp
    /// （见 <see cref="EmojiImage"/>）。Skia 档的输入框是纯文本，只能把官方码原样插进去。
    /// </summary>
    private async Task InsertEmojiAsync(EmojiItem emoji, byte[]? preparedPng = null)
    {
        int index = EmojiCatalog.IndexOf(emoji);
        if (index < 0 || index > char.MaxValue - EmojiTagBase)
        {
            return;
        }

#if HAS_UNO
        _ = index;
        _ = preparedPng;
        int caret = ChatInput.SelectionStart;
        ChatInput.Text = ChatInput.Text.Insert(caret, emoji.Code);
        ChatInput.SelectionStart = caret + emoji.Code.Length;
        ChatInput.Focus(FocusState.Programmatic);
        UpdateSendState();
        return;
#else
        // 粘贴那一路已经并行预热过所有图：直接复用字节，别再查一次缓存
        // （缓存按预算淘汰，预热到插入之间可能刚被挤掉，那时静默取不到就会把码吞掉）。
        byte[]? png = preparedPng ?? await EmojiImage.LoadPngAsync(emoji.ImageUrl);
        if (png is null)
        {
            SetPickerStatus("这个表情的图取不到");
            return;
        }

        try
        {
            ITextSelection selection = ChatInput.Document.Selection;
            // SetText 插完文字后，范围仍盖着刚插入的那段文字（TOM: ITextRange::SetText 不收起选区，
            // 只有 TypeText 才把选区收成插入点）。粘贴路径刚用 SetText 插过一段文字，这里若不先收起，
            // InsertImage 会把那段文字整个替换掉 —— 症状就是「粘 666[色] 只剩一枚表情」。
            // 表情面板那一路选区本来就是收起的，这一段对它没有作用。
            if (selection.StartPosition != selection.EndPosition)
            {
                int tail = selection.EndPosition;
                selection.SetRange(tail, tail);
            }

            // 光标处原本的字号/颜色，插完标签要照原样还回去。
            // 不能拿 Document.GetDefaultCharacterFormat() 当"原本"：那份文档默认不跟着 XAML 的 FontSize 走
            // （RichEditBox 里它回 0），照它还回去＝后面打的字全塌成 1 个点高——输入框看着是空的。
            float typingSize = selection.CharacterFormat.Size;
            var typingColor = selection.CharacterFormat.ForegroundColor;
            int caretBefore = selection.StartPosition;   // 图落在这一位，占一枚 U+FFFC
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(png.AsBuffer());
            stream.Seek(0);
            selection.InsertImage(EmojiSize, EmojiSize, EmojiAscent, VerticalCharacterAlignment.Baseline, emoji.Code, stream);

            // 实测（10-28 探针，mf.log）：InsertImage 之后插入点**留在图片之前**——标签直接写到了图的左边，
            // 光标也停在图前（就是用户看到的"表情前面一根小杠"），删图之后那枚标签没人认领（"残留"）。
            // 图片正好占一枚 U+FFFC，所以先把插入点挪到它右边，再落标签。
            int imageEnd = caretBefore + 1;
            selection.SetRange(imageEnd, imageEnd);
            selection.SetText(TextSetOptions.None, ((char)(EmojiTagBase + index)).ToString());

            // SetText 之后范围收起在标签后面，直接上格式只会改"待输入格式"（标签自己没吃到）——
            // 所以先把标签那一枚圈出来，再上 1 个点 + 透明。
            selection.SetRange(imageEnd, imageEnd + 1);
            selection.CharacterFormat.Size = 1;
            selection.CharacterFormat.ForegroundColor = Microsoft.UI.Colors.Transparent;
            selection.SetRange(imageEnd + 1, imageEnd + 1);   // 光标停在标签右边：接着打字打在表情后面

            if (typingSize <= 0f)
            {
                // 空框第一次插表情时光标处可能压根没字号：退回控件自己的 FontSize。
                // CharacterFormat.Size 的单位是「点」，XAML 的 FontSize 是 px（1px = 0.75pt）。
                typingSize = (float)ChatInput.FontSize * 72f / 96f;
            }

            if (typingColor.A == 0 && ChatInput.Foreground is SolidColorBrush typingBrush)
            {
                // 同一条地雷的另一半：空框里读回来的前景是全透明（A=0，跟 Size 回 0 是一族），
                // 照它还回去＝标签后面打的字全透明，输入框看着是空的、字其实都在。
                typingColor = typingBrush.Color;
            }

            selection.CharacterFormat.Size = typingSize;
            selection.CharacterFormat.ForegroundColor = typingColor;

            ChatInput.Focus(FocusState.Programmatic);
            UpdateSendState();
        }
        catch (Exception ex)
        {
            SetPickerStatus("这个表情插不进去：" + ex.Message);
        }
#endif
    }

#if !HAS_UNO
    /// <summary>
    /// 粘贴纯文字进输入框：官方给文本控件的接管口子是 <c>Paste</c> 事件，
    /// <c>Handled = true</c> 取消控件默认那一粘，再按官方表情码切段自己插 ——
    /// 码走 <see cref="InsertEmojiAsync"/> 那套「真图片 + 透明标签」，其余文字原样落进去。
    /// 于是复制出来的 <c>666[色]</c> 粘回来当下就是图，发送时 <see cref="ChatBoxText"/>
    /// 又把标签还原成 <c>[色]</c>，与气泡的复制口径闭环。
    /// <para>Handled 必须在第一个 await 之前设：async void 一 await 就把控制权还给控件，
    /// 之后再设来不及。带图剪贴板不进门，仍走 <see cref="OnChatInputPreviewKeyDown"/>
    /// 那套「取图到待发条 + 粘完贴回正文」。</para>
    /// </summary>
    private async void OnChatInputPaste(object sender, TextControlPasteEventArgs e)
    {
        if (ClipboardCarriesImage())
        {
            return;
        }

        e.Handled = true;
        try
        {
            ITextSelection caret = ChatInput.Document.Selection;
            int start = caret.StartPosition;      // 粘贴会替换这一段选区，先记下落点
            int replaced = caret.EndPosition - start;
            ChatInput.Document.GetText(TextGetOptions.None, out string baseline);

            string text = await ClipboardTextAsync();
            if (text.Length > 0)
            {
                await PasteChatTextAsync(text, baseline, start, replaced);
            }
        }
        catch (Exception ex)
        {
            App.Log("MSG 粘贴换图没成：" + ex.GetType().Name + " 0x" + ex.HResult.ToString("X8"));
        }
    }

    /// <summary>
    /// 控件如果没吃 <c>Handled</c>、照旧把字面码粘了一遍，把那一截删掉，免得按段插出两份。
    /// 只认「文档确实变了 + 落点处正是刚粘的文本 + 长度差也对得上」三个条件，识别不了就原样往下走，
    /// 绝不误删用户原有文字（单看长度差会碰上「选中 N 字、粘贴 N 字」这种巧合）。
    /// 放在图片预热之后、插入之前最后一刻检查：控件的默认粘贴有可能到这一步才落地。
    /// </summary>
    private void UndoDefaultPaste(string text, string baseline, int start, int replaced)
    {
        string normalized = text.Replace("\r\n", "\r").Replace('\n', '\r');
        ChatInput.Document.GetText(TextGetOptions.None, out string now);
        if (now == baseline)   // Handled 生效时文档没动，整段跳过
        {
            return;
        }

        ITextSelection caret = ChatInput.Document.Selection;
        if (start + text.Length <= now.Length
            && now.Length - baseline.Length == text.Length - replaced
            && string.CompareOrdinal(now, start, text, 0, text.Length) == 0)
        {
            caret.SetRange(start, start + text.Length);
            caret.SetText(TextSetOptions.None, string.Empty);
        }
        else if (start + normalized.Length <= now.Length
                 && now.Length - baseline.Length == normalized.Length - replaced
                 && string.CompareOrdinal(now, start, normalized, 0, normalized.Length) == 0)
        {
            caret.SetRange(start, start + normalized.Length);
            caret.SetText(TextSetOptions.None, string.Empty);
        }
    }

    /// <summary>按 <see cref="EmojiText"/> 那一份判据切段：码换成图，其余文字整段插入，不吞字。</summary>
    private async Task PasteChatTextAsync(string text, string baseline, int start, int replaced)
    {
        // 先扫一遍，把这一发要用的表情图并行热好：首次粘贴不必逐枚等网络，
        // 也免得 InsertEmojiAsync 在"图取不到"时静默 return、把那个码整枚吞掉。
        var hits = new List<(int Start, int End, EmojiItem Item)>();
        for (int i = 0; i < text.Length;)
        {
            if (text[i] == '['
                && EmojiText.TryEmojiAt(text, i, out int close, out string code, out string url))
            {
                // record 是值相等：码与图地址都对得上表里那一条，IndexOf 认得出。
                hits.Add((i, close + 1, new EmojiItem(code, url)));
                i = close + 1;
                continue;
            }

            i++;
        }

        var loads = new Task<byte[]?>[hits.Count];
        for (int k = 0; k < hits.Count; k++)
        {
            loads[k] = EmojiImage.LoadPngAsync(hits[k].Item.ImageUrl);
        }

        byte[]?[] pngs = await Task.WhenAll(loads);

        UndoDefaultPaste(text, baseline, start, replaced);

        int plain = 0;
        for (int k = 0; k < hits.Count; k++)
        {
            (int hitStart, int hitEnd, EmojiItem item) = hits[k];
            if (hitStart > plain)
            {
                InsertPastedRun(text[plain..hitStart]);
            }

            if (pngs[k] is not null)
            {
                await InsertEmojiAsync(item, pngs[k]);   // 直接复用预热好的字节
            }
            else
            {
                InsertPastedRun(item.Code);     // 图取不到就留字面码，绝不吞字
            }

            plain = hitEnd;
        }

        if (plain < text.Length)
        {
            InsertPastedRun(text[plain..]);
        }

        UpdateSendState();
    }

    /// <summary>文字段原样插入选区。剪贴板的 \r\n / \n 在文档里都是段落符 \r，别把 \n 单独塞进去。
    /// 插完必须把选区收起到文字末尾：ITextRange::SetText 之后范围仍盖着刚插入的文字，
    /// 不收起的话下一枚表情的 InsertImage 会把它整个替换掉（11-14 实测「粘 666[色] 只剩表情」）。</summary>
    private void InsertPastedRun(string text)
    {
        ITextSelection selection = ChatInput.Document.Selection;
        int start = selection.StartPosition;
        string run = text.Replace("\r\n", "\r").Replace('\n', '\r');
        selection.SetText(TextSetOptions.None, run);
        int end = start + run.Length;
        selection.SetRange(end, end);
    }
#endif

    /// <summary>
    /// 一次退格删掉一枚表情。图（U+FFFC）与紧跟它右边的透明标签是**两枚字符**，控件自己只会先吃掉
    /// 看不见的那枚——10-28 日志实测：第一发退格后 长度 3→2、只剩 [U+FFFC][CR]，画面一动不动
    /// （就是"要按两次"）。这里把两枚一起圈进选区、**不拦事件**，让控件照它最拿手的"选中一段再退格"去删：
    /// 不能自己删——SetText("") 盖不住对象字符（上面 InsertImage 那段实测过，标签就是这么落到图左边的）。
    /// 挂 PreviewKeyDown：退格归控件处理，冒泡那一路轮不到实例处理器（多行框 Enter 的同款地雷）。
    /// 同一枚处理器还管 Ctrl+V 带图：RichEditBox 的粘贴是它内部那套 Win32 加速键做的，XAML 里 Handled 拦不住
    /// （实测吞不掉：截图照样嵌进文档，输入框里凭空多出一张大图）。所以改成「让它粘，粘完按原样贴回去」：
    /// 按下这一刻先记下框里的正文，图取去待发条，等粘贴落地再把正文写回去——SetText 是整篇替换，
    /// 那张嵌进来的图（在正文里表现为一串段落符，实测 420×260 的截图占 550 个 \r）跟着一起没了。
    /// Skia 档两样都不掺和：那边的输入框是纯文本影子控件，图嵌不进去、标签也插不进去。
    /// </summary>
    private void OnChatInputPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
#if !HAS_UNO
        if (e.Key == VirtualKey.V
            && InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down)
            && ClipboardCarriesImage())
        {
            // 纯文字那一路不进门，照旧交给控件自己粘
            ChatInput.Document.GetText(TextGetOptions.None, out _docBeforePaste);
            _pasteUndoPending = true;
            _ = TakeClipboardAsync();
            return;
        }

        if (e.Key != VirtualKey.Back)
        {
            return;
        }

        var doc = ChatInput.Document;   // ITextDocument 在投影里是受限访问，别写类型名
        var selection = doc.Selection;
        int caret = selection.StartPosition;
        if (caret != selection.EndPosition || caret < 2)
        {
            return;   // 用户已经在选字／光标前凑不齐"图＋标签"这一对，别插手
        }

        doc.GetRange(caret - 1, caret).GetText(TextGetOptions.None, out string head);
        if (head.Length == 0 || !IsEmojiTag(head[0]))
        {
            return;   // 左边不是表情标签：普通退格
        }

        selection.SetRange(caret - 2, caret);
#endif
    }

    /// <summary>取输入框正文：标签字符还原成 [码]，图片占位符与段落符丢掉。Skia 档本来就是纯文本码。</summary>
#if HAS_UNO
    private static string ChatBoxText(ChatInputBox box)
#else
    private static string ChatBoxText(RichEditBox box)
#endif
    {
#if HAS_UNO
        return box.Text;
#else
        box.Document.GetText(TextGetOptions.None, out string raw);
        var text = new System.Text.StringBuilder();
        foreach (char c in raw)
        {
            int index = c - EmojiTagBase;
            string code = EmojiCatalog.CodeAt(index);
            if (code.Length > 0)
            {
                text.Append(code);
                continue;
            }

            if (c is '\r' or '\n' or '\uFFFC')
            {
                continue;
            }

            text.Append(c);
        }

        return text.ToString();
#endif
    }

    private void OnChatInputTextChanged(object sender, RoutedEventArgs e)
    {
#if !HAS_UNO
        RepairTypingFormat();
#endif
        UpdateSendState();
    }

#if !HAS_UNO
    /// <summary>
    /// 表情标签那一枚字符是 <b>1 个点高 + 全透明</b>的，光标停在它后面时，"接下来要打的字"会顺着左边那枚字符的格式走
    /// ——删掉表情之后接着打字，字就跟着塌成 1px 透明（框看着是空的，其实字都在）。
    /// 这里不追是哪一步把格式带偏的（插完标签那一下、删掉图之后、还是发送失败还字那一下），
    /// 只认这两枚签名：光标收起、待输入格式小于 2 个点或前景全透明 → 按控件自己的字号/前景纠正回来。
    /// 收着判定是为了绝不误伤：正常打字（14px＝10.5 点、不透明）一次都不会进这个分支。
    /// </summary>
    private void RepairTypingFormat()
    {
        ITextSelection caret = ChatInput.Document.Selection;
        if (caret.StartPosition != caret.EndPosition)
        {
            return;   // 有选区：那是用户在选字，别改他的格式
        }

        var format = caret.CharacterFormat;
        bool sizeCollapsed = format.Size < 2f;
        bool colorInvisible = format.ForegroundColor.A == 0;
        if (!sizeCollapsed && !colorInvisible)
        {
            return;
        }

        if (sizeCollapsed)
        {
            format.Size = (float)ChatInput.FontSize * 72f / 96f;   // Size 单位是「点」，XAML FontSize 是 px
        }

        if (colorInvisible && ChatInput.Foreground is SolidColorBrush brush)
        {
            format.ForegroundColor = brush.Color;
        }

        caret.CharacterFormat = format;

        // 光标这一头纠正好了，可"刚打进来的那一枚字"已经带着标签那套格式落进去了——不补它，用户看到的
        // 仍是"第一个字不见了"。但标签自己不能碰：它就是该藏着的那一枚（发送时靠它把 [码] 还回来）。
        if (caret.StartPosition > 0)
        {
            var previous = ChatInput.Document.GetRange(caret.StartPosition - 1, caret.StartPosition);
            previous.GetText(TextGetOptions.None, out string last);
            if (last.Length > 0 && !IsEmojiTag(last[0]))
            {
                previous.CharacterFormat = format;
            }
        }
    }

    /// <summary>这枚字符是不是表情标签（<see cref="EmojiTagBase"/> 起的连续码位，按表里的序号排）。</summary>
    private static bool IsEmojiTag(char c) =>
        c >= EmojiTagBase && c - EmojiTagBase < EmojiCatalog.Count;

    private static bool ClipboardCarriesImage()
    {
        try
        {
            IReadOnlyList<string> formats = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent().AvailableFormats;
            return formats.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Bitmap)
                || formats.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems);
        }
        catch (Exception)
        {
            return false;   // 判不出来就按纯文字走，别把正常粘贴吃了
        }
    }

    /// <summary>把剪贴板那张图取到待发条上；控件自己粘进文档的那一份由 UndoPastedImage 贴回去。</summary>
    private async Task TakeClipboardAsync()
    {
        string pasted = await ClipboardTextAsync();
        await TryStageFromClipboardAsync();
        for (int tick = 0; tick < 12 && _pasteUndoPending; tick++)
        {
            await Task.Delay(120);
            UndoPastedImage(pasted);
        }

        _pasteUndoPending = false;
    }

    private static async Task<string> ClipboardTextAsync()
    {
        try
        {
            return await Windows.ApplicationModel.DataTransfer.Clipboard.GetContent().GetTextAsync() ?? string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 粘贴落地了就把文档整篇换成「按下那一刻的正文 + 剪贴板里的文字」。
    /// 没落地（正文还和记下的一样）就什么都不做，等下一轮；代价是框里已插的官方表情图会退成
    /// 看不见的标签字符——发送正文照旧带 [码]，只是这一轮里看不见图。
    /// </summary>
    private void UndoPastedImage(string pastedText)
    {
        if (!_pasteUndoPending)
        {
            return;
        }

        try
        {
            ChatInput.Document.GetText(TextGetOptions.None, out string now);
            if (now == _docBeforePaste || now == _docBeforePaste + pastedText)
            {
                return;
            }

            ChatInput.Document.SetText(TextSetOptions.None, _docBeforePaste + pastedText);
            _pasteUndoPending = false;
            UpdateSendState();
        }
        catch (Exception ex)
        {
            _pasteUndoPending = false;
            Messages.NoteSendStatus("抹掉输入框里那张图失败：" + ex.Message);
        }
    }
#endif

    private async void OnChatInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        if (shift)
        {
            return;   // Shift+Enter 两档下都换行
        }

        // Ctrl+Enter 档：光按 Enter 交给控件换行，带着 Ctrl 才发（见设置→消息「发送键」）。
        if (App.Settings.MessageSendKey == MessageSendKeys.CtrlEnterTag
            && !InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down))
        {
            return;
        }

        e.Handled = true;
        await SendAsync();
    }

    private async void OnSendClick(object sender, RoutedEventArgs e) => await SendAsync();

    private async Task SendAsync()
    {
        if (_sending)
        {
            return;
        }

        string text = ChatBoxText(ChatInput).Trim();
        bool hasImage = _pendingBytes is not null;
        if (text.Length == 0 && !hasImage)
        {
            return;
        }

        _sending = true;
        UpdateSendState();
        // 贴底与否必须在集合改动**之前**读：VM 一进去就加了「发送中」占位行，改完再读
        // 就是「offset 没变、extent 变长」的假象，会把本来贴底判成用户翻上去了。
        bool atBottom = IsChatAtBottom();
        bool ok = true;
        if (text.Length > 0)
        {
            // VM 在第一个 await 之前就把"发送中"这条推到了列表：输入框立刻清，回执是之后的事
            //（回来换成正式条目；发不出去把字还给用户）。
            Task<bool> sendingText = Messages.SendTextAsync(text);
            ClearInput();
            PickerFlyout.Hide();
            PlaySentRowMotion();

            ok = await sendingText;
            if (!ok && ChatBoxText(ChatInput).Trim().Length == 0)
            {
                RestoreInput(text);
            }
        }

        // 图片是单独一条消息：文本先发、发成功了才接着发图，免得一次失败把两条都糊在屏上。
        if (ok && _pendingBytes is { } bytes)
        {
            string name = _pendingName;
            ok = await Messages.SendImageAsync(bytes, name);
            if (ok)
            {
                ClearPendingImage();
            }
        }

        if (ok && atBottom)
        {
            FollowChatBottom();   // 回执落定换了行对象，还贴着底就补一发
        }

        _sending = false;
        UpdateSendState();
    }

    private async Task SendStickerAsync(ImSticker sticker)
    {
        if (_sending)
        {
            return;
        }

        _sending = true;
        UpdateSendState();
        bool atBottom = IsChatAtBottom();

        Task<bool> sending = Messages.SendStickerAsync(sticker);
        PickerFlyout.Hide();
        PlaySentRowMotion();

        bool ok = await sending;
        if (ok && atBottom)
        {
            FollowChatBottom();
        }

        _sending = false;
        UpdateSendState();
    }

    private void ClearInput()
    {
#if HAS_UNO
        ChatInput.Text = string.Empty;
#else
        ChatInput.Document.SetText(TextSetOptions.None, string.Empty);
#endif
        UpdateSendState();
    }

    /// <summary>发送失败：把刚清掉的正文放回输入框（用户已经又打了字就不动，别覆盖他新写的）。</summary>
    private void RestoreInput(string text)
    {
#if HAS_UNO
        ChatInput.Text = text;
        ChatInput.SelectionStart = text.Length;
#else
        ChatInput.Document.SetText(TextSetOptions.None, text);
        ChatInput.Document.Selection.SetRange(text.Length, text.Length);
#endif
        UpdateSendState();
    }

    private void UpdateSendState()
    {
#if HAS_UNO
        string raw = ChatInput.Text;
#else
        ChatInput.Document.GetText(TextGetOptions.None, out string raw);
#endif
        bool hasContent = raw.Replace("\r", string.Empty).Replace("\n", string.Empty).Length > 0;
        SendButton.IsEnabled = !_sending && (hasContent || _pendingBytes is not null);
    }

    // ── 发图：选 / 粘 / 拖三条入口都汇到待发条上，发送时单独走一条图片消息 ──────

    private byte[]? _pendingBytes;
    private string _pendingName = string.Empty;

#if !HAS_UNO
    /// <summary>这一次 Ctrl+V 的剪贴板带图，等粘贴落地后把正文贴回去（见 UndoPastedImage）；记下的是按下那一刻的正文。</summary>
    private bool _pasteUndoPending;

    private string _docBeforePaste = string.Empty;
#endif

    /// <summary>官网私信只收这四种（webp/bmp 先转成 png 再发，转不动就明说）。</summary>
    private static readonly string[] NativeImageExt = [".jpg", ".jpeg", ".png", ".gif"];

    private static bool IsImageName(string name) =>
        NativeImageExt.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase))
        || name.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase);

    private async void OnImageClick(object sender, RoutedEventArgs e)
    {
        if (_pendingBytes is not null)
        {
            Messages.NoteSendStatus("已经有一张图在等发送，先发出去或点掉再选。");
            return;
        }

        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker { SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.PicturesLibrary };
#if !HAS_UNO
            // WinUI 3 桌面：不把自己所在窗口的 hwnd 递给选择器，PickSingleFileAsync 直接抛 COMException。
            WinRT.Interop.InitializeWithWindow.Initialize(picker,
                Microsoft.UI.Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId));
#endif
            foreach (string ext in NativeImageExt)
            {
                picker.FileTypeFilter.Add(ext);
            }

            picker.FileTypeFilter.Add(".webp");
            picker.FileTypeFilter.Add(".bmp");
            Windows.Storage.StorageFile? file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            await StageImageAsync(await ReadFileBytesAsync(file), file.Name);
        }
        catch (Exception ex)
        {
            Messages.NoteSendStatus("选图失败：" + ex.Message);
        }
    }

    private void OnRemoveImageClick(object sender, RoutedEventArgs e) => ClearPendingImage();

    private void OnComposerDragOver(object sender, DragEventArgs e)
    {
        Windows.ApplicationModel.DataTransfer.DataPackageOperation ok = _pendingBytes is null
            && e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)
            ? Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy
            : Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
        e.AcceptedOperation = ok;
    }

    private async void OnComposerDrop(object sender, DragEventArgs e)
    {
        try
        {
            IReadOnlyList<Windows.Storage.IStorageItem> items = await e.DataView.GetStorageItemsAsync();
            foreach (Windows.Storage.IStorageItem item in items)
            {
                if (item is Windows.Storage.StorageFile file && IsImageName(file.Name))
                {
                    await StageImageAsync(await ReadFileBytesAsync(file), file.Name);
                    return;
                }
            }

            Messages.NoteSendStatus("拖进来的不是能发的图片（收 jpg / png / gif / webp / bmp）。");
        }
        catch (Exception ex)
        {
            Messages.NoteSendStatus("拖放失败：" + ex.Message);
        }
    }

    /// <summary>Ctrl+V：剪贴板里是图片文件就先取文件，是位图（截图）就转成 png 再上待发条。</summary>
    private async Task<bool> TryStageFromClipboardAsync()
    {
        try
        {
            Windows.ApplicationModel.DataTransfer.DataPackageView view = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            if (view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            {
                IReadOnlyList<Windows.Storage.IStorageItem> items = await view.GetStorageItemsAsync();
                foreach (Windows.Storage.IStorageItem item in items)
                {
                    if (item is Windows.Storage.StorageFile file && IsImageName(file.Name))
                    {
                        await StageImageAsync(await ReadFileBytesAsync(file), file.Name);
                        return true;
                    }
                }
            }

            if (view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Bitmap))
            {
                Windows.Storage.Streams.RandomAccessStreamReference reference = await view.GetBitmapAsync();
                using Windows.Storage.Streams.IRandomAccessStream raw = await reference.OpenReadAsync();
                byte[] png = await ToPngBytesAsync(await ReadStreamBytesAsync(raw));
                string stamp = DateTimeOffset.Now.ToString("HHmmss");
                await StageImageAsync(png, $"剪贴板图片 {stamp}.png");
                return true;
            }
        }
        catch (Exception ex)
        {
            // Skia 档没有 WIC（BitmapDecoder 整族是抛桩），粘图在那一档只能明说。
            Messages.NoteSendStatus("粘图没成功：" + ex.Message);
            return true;
        }

        return false;
    }

    private static async Task<byte[]> ReadFileBytesAsync(Windows.Storage.StorageFile file)
    {
        Windows.Storage.Streams.IBuffer buffer = await Windows.Storage.FileIO.ReadBufferAsync(file);
        return buffer.ToArray();
    }

    /// <summary>把任意能解码的图统一转成 PNG（截图在剪贴板里常是 bmp，抖音私信不收）。</summary>
    private static async Task<byte[]> ToPngBytesAsync(byte[] data)
    {
        using var source = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        await source.WriteAsync(data.AsBuffer());
        source.Seek(0);
        Windows.Graphics.Imaging.BitmapDecoder decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(source);
        using Windows.Graphics.Imaging.SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync();
        using var output = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        Windows.Graphics.Imaging.BitmapEncoder encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
            Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, output);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();
        output.Seek(0);
        return await ReadStreamBytesAsync(output);
    }

    private static async Task<byte[]> ReadStreamBytesAsync(Windows.Storage.Streams.IRandomAccessStream stream)
    {
        using var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)stream.Size);
        byte[] bytes = new byte[stream.Size];
        reader.ReadBytes(bytes);
        return bytes;
    }

    /// <summary>把一张图挂到待发条上：不合规直接说，转码在这一步一并做完。</summary>
    private async Task StageImageAsync(byte[] data, string name)
    {
        if (data.Length == 0)
        {
            Messages.NoteSendStatus("这张图是空的。");
            return;
        }

        if (data.Length > 20 * 1024 * 1024)
        {
            Messages.NoteSendStatus("图片超过 20MB，抖音私信发不了。");
            return;
        }

        if (!NativeImageExt.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                data = await ToPngBytesAsync(data);
                name = Path.GetFileNameWithoutExtension(name) + ".png";
            }
            catch (Exception ex)
            {
                Messages.NoteSendStatus("这种格式转不成 png，换 jpg / png / gif 再发：" + ex.Message);
                return;
            }
        }

        _pendingBytes = data;
        _pendingName = name;
        PendingImageName.Text = name;
        PendingImageSize.Text = $"{data.Length / 1024:N0} KB · 点发送发出";
        try
        {
            var thumb = new BitmapImage();
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await stream.WriteAsync(data.AsBuffer());
            stream.Seek(0);
            await thumb.SetSourceAsync(stream);
            PendingImageThumb.Source = thumb;
        }
        catch
        {
            PendingImageThumb.Source = null;   // 缩略图解不了也不拦着发，名字与大小照样列全
        }

        PendingImageCard.Visibility = Visibility.Visible;
        UpdateSendState();
    }

    private void ClearPendingImage()
    {
        _pendingBytes = null;
        _pendingName = string.Empty;
        PendingImageThumb.Source = null;
        PendingImageCard.Visibility = Visibility.Collapsed;
        UpdateSendState();
    }

    /// <summary>
    /// 此刻视口贴不贴底。不缓存、不订阅 ViewChanged：每次要用时现读，
    /// 数据层怎么改集合、布局怎么抖，都不可能把「用户是不是在底部」记错。
    /// 拿不到 ScrollViewer（聊天窗还没量过）时按贴底算——进会话本来就要落在最新一条。
    /// </summary>
    private bool IsChatAtBottom()
    {
        if (FindChatScrollViewer(ChatList) is not { } viewer)
        {
            return true;
        }

        return viewer.VerticalOffset <= 24;   // 倒序列表：0 就是视觉底部（最新一条那端）
    }

#if !HAS_UNO
    /// <summary>
    /// 把自绘滚动条接到聊天那面 ScrollViewer 上：认领一次、挂 ViewChanged，之后每次
    /// 滚一动就把值同步过去。重复调用无副作用。
    /// <para>
    /// 拿不到 ScrollViewer 时说不上"还没落成"还是"模板还没展开"——第一次进会话就属于后者：
    /// ItemsSource 刚赋值那一拍 ListView 的模板还在路上，整棵子树里一个 ScrollViewer 都没有。
    /// 滚轮方向/内置滚动条已经由 XAML 的附加属性兜住（不依赖这次认领），但自绘滚动条要等它出现，
    /// 所以补一次 LayoutUpdated 重试；认领成功就立刻退订，不留常驻回调。
    /// </para>
    /// </summary>
    private void AttachChatScrollBar()
    {
        if (FindChatScrollViewer(ChatList) is not { } viewer)
        {
            if (!_chatAttachRetryHooked && _chatAttachRetries < 8)
            {
                _chatAttachRetryHooked = true;
                ChatList.LayoutUpdated += OnChatListLayoutUpdated;
            }

            return;
        }

        if (_chatAttachRetryHooked)
        {
            _chatAttachRetryHooked = false;
            ChatList.LayoutUpdated -= OnChatListLayoutUpdated;
        }

        _chatAttachRetries = 0;

        if (ReferenceEquals(_chatScrollViewer, viewer))
        {
            AttachChatWheel(viewer);   // 模板重铺后 Content 可能换了新实例
            SyncChatScrollBar();
            SettleChatBottomIfPending(viewer);
            return;
        }

        if (_chatScrollViewer is not null)
        {
            _chatScrollViewer.ViewChanged -= OnChatScrollChanged;
            if (_chatExtentToken != 0)
            {
                _chatScrollViewer.UnregisterPropertyChangedCallback(
                    ScrollViewer.ScrollableHeightProperty, _chatExtentToken);
            }

            if (_chatOffsetToken != 0)
            {
                _chatScrollViewer.UnregisterPropertyChangedCallback(
                    ScrollViewer.VerticalOffsetProperty, _chatOffsetToken);
            }
        }

        _chatScrollViewer = viewer;
        AttachChatWheel(viewer);
        viewer.ViewChanged += OnChatScrollChanged;
        // 内容高度变化（补历史、图片撑高、换会话）不会抬 ViewChanged，必须直接盯这两个依赖属性，
        // 否则滚动条会停在第一次挂上时的 0，永远不出现。
        _chatExtentToken = viewer.RegisterPropertyChangedCallback(
            ScrollViewer.ScrollableHeightProperty, OnChatViewerMetricChanged);
        _chatOffsetToken = viewer.RegisterPropertyChangedCallback(
            ScrollViewer.VerticalOffsetProperty, OnChatViewerMetricChanged);
        SyncChatScrollBar();
        SettleChatBottomIfPending(viewer);
    }

    /// <summary>
    /// 该贴底还没贴住就补一发。<c>ChangeView(0)</c> 而不是 <c>ScrollIntoView</c>：
    /// 走到这里说明 ScrollViewer 刚露头、一行都还没 realize，让面板自己去寻行反而要等一拍；
    /// 倒序列表里偏移 0 就是最新一条，直接清零最干脆。
    /// </summary>
    private void SettleChatBottomIfPending(ScrollViewer viewer)
    {
        if (!_chatSettleBottomPending || viewer.VerticalOffset <= 24)
        {
            return;
        }

        viewer.ChangeView(null, 0, null, disableAnimation: true);
        SyncChatScrollBar();
    }

    private void OnChatViewerMetricChanged(DependencyObject sender, DependencyProperty dp) => SyncChatScrollBar();

    private void OnChatListLayoutUpdated(object? sender, object e)
    {
        _chatAttachRetries++;
        if (_chatAttachRetries > 8 && _chatAttachRetryHooked)
        {
            _chatAttachRetryHooked = false;
            _chatAttachRetries = 0;   // 本轮放弃；下一次明确的跟底/认领再从头数，别在布局里死循环
            ChatList.LayoutUpdated -= OnChatListLayoutUpdated;
            return;
        }

        AttachChatScrollBar();
    }

    private void OnChatScrollChanged(object? sender, ScrollViewerViewChangedEventArgs e) => SyncChatScrollBar();

    /// <summary>
    /// 把滚轮挂到 <c>ChatHost</c>（列表 + 自绘滚动条那一层）上，并关掉 ScrollViewer 自己的用户滚动。
    /// <para>
    /// 为什么非关不可：ScrollViewer 处理 <c>PointerWheel</c> 时不看 <c>Handled</c>，
    /// 只挂事件的话每一格滚轮会被走两遍——我们先按视觉方向滚一次，它再按原方向滚回去，
    /// 屏幕上就是上下抽一下。关的是"用户输入滚动"这一档，<c>ChangeView</c> / <c>ScrollIntoView</c>
    /// 这类程序化滚动不受影响（本仓 <c>VideoInfoControl</c> 的 DescScroller 也是这个写法）。
    /// </para>
    /// <para>
    /// 为什么挂 ChatHost 而不是 ScrollViewer 里的 ScrollContentPresenter：那一层只覆盖"内容"，
    /// 指针落在列表 padding 边带、行间空白、内容比视口短时下方那片空区，或者右侧自绘滚动条上时，
    /// 命中目标是 ListView 模板的 Border / ScrollViewer 自己，事件路线压根不经过 ScrollContentPresenter，
    /// 于是"鼠标压着消息才滚得动"。ChatHost 是它们共同的祖先，怎么落都收得到。
    /// </para>
    /// </summary>
    private void AttachChatWheel(ScrollViewer viewer)
    {
        if (_chatWheelHandler is null)
        {
            // handledEventsToo：手指/鼠标可能落在行内控件上，那一发已被标过 Handled；
            // 漏掉就等于那块区域没翻方向。
            _chatWheelHandler = new PointerEventHandler(OnChatWheel);
            ChatHost.AddHandler(UIElement.PointerWheelChangedEvent, _chatWheelHandler, handledEventsToo: true);
        }

        viewer.VerticalScrollMode = ScrollMode.Disabled;
        HookChatTouch();   // 平移被上面这行一起关了，触摸自己接（只挂一次）
    }

    /// <summary>
    /// 把触摸拖动接到 ChatList 上。挂外层而不是 ScrollContentPresenter：拖动中途会
    /// <c>CapturePointer</c>，捕获后事件从 ChatList 往上走，挂在里层反而收不到。
    /// handledEventsToo：手指可能落在行内按钮上，那一发已被标过 Handled，但我们仍要能接管拖动。
    /// </summary>
    private void HookChatTouch()
    {
        if (ReferenceEquals(_chatTouchTarget, ChatList))
        {
            return;
        }

        _chatTouchTarget = ChatList;
        _chatPointerPressedHandler ??= new PointerEventHandler(OnChatPointerPressed);
        _chatPointerMovedHandler ??= new PointerEventHandler(OnChatPointerMoved);
        _chatPointerReleasedHandler ??= new PointerEventHandler(OnChatPointerReleased);
        _chatPointerCanceledHandler ??= new PointerEventHandler(OnChatPointerCanceled);
        ChatList.AddHandler(UIElement.PointerPressedEvent, _chatPointerPressedHandler, handledEventsToo: true);
        ChatList.AddHandler(UIElement.PointerMovedEvent, _chatPointerMovedHandler, handledEventsToo: true);
        ChatList.AddHandler(UIElement.PointerReleasedEvent, _chatPointerReleasedHandler, handledEventsToo: true);
        ChatList.AddHandler(UIElement.PointerCanceledEvent, _chatPointerCanceledHandler, handledEventsToo: true);
        // 不挂 PointerCaptureLost：捕获本来就是我们自己拿的，拿的那一刻会把 ScrollViewer / 行内按钮的
        // 捕获顶掉，那些 CaptureLost 全从子元素冒上来，分不清"自己抢的"和"被别人抢的"，一挂就误收。
    }

    /// <summary>手指落下：只记账，不动、不吃事件——动起来以后才算拖动。</summary>
    private void OnChatPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_suspended)
        {
            return;
        }

        var point = e.GetCurrentPoint(this);   // 面板本身没翻转，这里的 Y 就是屏幕方向
        if (point.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch)
        {
            return;   // 只认触摸：鼠标/笔的拖动留给行内文字选择、表情键这些
        }

        StopChatPanInertia();   // 手指一落，上一把的收势就停

        if (_panPointerId != 0)
        {
            // 上一把没收到抬手指（多指、或捕获被别的元素抢走）：先收干净再按这一根重新记账。
            EndChatPan(fling: false);
        }

        _panPointerId = point.PointerId;
        _panDragging = false;
        _panPressPoint = point.Position;
        _panLastPoint = point.Position;
        _panLastTick = Environment.TickCount64;
        _panVelocity = 0;
    }

    private void OnChatPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_panPointerId == 0)
        {
            return;
        }

        var point = e.GetCurrentPoint(this);
        if (point.PointerId != _panPointerId)
        {
            return;
        }

        if (_chatScrollViewer is not { } viewer)
        {
            return;
        }

        if (!_panDragging)
        {
            if (Math.Abs(point.Position.Y - _panPressPoint.Y) < PanSlop)
            {
                return;   // 还在点按的抖动范围里
            }

            _panDragging = true;
            _panTarget = viewer.VerticalOffset;   // 以系统当前落点为基准，后面自己记账
            StopFollow();                        // 用户自己拖了，别让跟底定时器把视图拽回去
            StopChatWheelScroll();               // 滚轮动画还在跑的话先收，不然两边抢
            ChatList.CapturePointer(e.Pointer);   // 手指滑出列表也要继续收 move
            // 真机上"拖不动"最可能的原因就是这一行压根没进（事件没到/设备类型不对），
            // 留一条日志：上线后拿到反馈时能一眼分清是"没触发"还是"触发了但方向/落点不对"。
            App.Log($"MSG 拖动 · 开始 · {point.PointerDeviceType} · 起点 {_panTarget:F0}");
        }

        double dy = point.Position.Y - _panLastPoint.Y;   // 屏幕方向：向下为正
        long now = Environment.TickCount64;
        long elapsed = now - _panLastTick;
        if (elapsed > 0)
        {
            // 简单低通：单帧抖动不至于把收势速度带飞
            _panVelocity = (_panVelocity * 0.7) + (dy / elapsed * 0.3);
        }

        _panLastTick = now;
        _panLastPoint = point.Position;

        // 倒置列表里偏移 0 在视觉底部：手指向下（dy > 0）要看到更早，偏移跟着变大 —— 内容与手指同向。
        double max = Math.Max(0, viewer.ScrollableHeight);
        double next = Math.Clamp(_panTarget + dy, 0, max);
        bool blocked = Math.Abs(next - _panTarget) < 0.01;
        _panTarget = next;
        e.Handled = true;
        if (blocked)
        {
            _panVelocity = 0;   // 顶住头/尾了，别再蓄力
            return;
        }

        viewer.ChangeView(null, _panTarget, null, disableAnimation: true);
    }

    private void OnChatPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_panPointerId == 0 || e.GetCurrentPoint(this).PointerId != _panPointerId)
        {
            return;
        }

        bool dragged = _panDragging;
        if (dragged && _chatScrollViewer is { } viewer)
        {
            // 记"我们要求落到哪"而不是 VerticalOffset：ChangeView 下一帧才生效，读实际值会少一帧。
            App.Log($"MSG 拖动 · 结束 · 目标 {_panTarget:F0} · 内容 {viewer.ScrollableHeight:F0} · 视口 {viewer.ViewportHeight:F0}");
        }

        EndChatPan(fling: dragged);
        if (dragged)
        {
            e.Handled = true;   // 拖完那一下别当成对某一行消息的点击
        }
    }

    private void OnChatPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        // 多指 / 系统手势（边缘滑动这类）会取消指针。这里不读 CurrentPoint：
        // 取消那一发指针可能已经失效，读点有抛异常的风险，而"停掉"本身就是安全的默认。
        if (_panPointerId == 0)
        {
            return;
        }

        EndChatPan(fling: false);   // 收干净，不甩惯性
    }

    private void EndChatPan(bool fling)
    {
        uint id = _panPointerId;
        bool dragged = _panDragging;
        _panPointerId = 0;
        _panDragging = false;
        _panPressPoint = default;
        _panLastPoint = default;

        if (id != 0)
        {
            ChatList.ReleasePointerCaptures();   // 只可能持有这一枚
        }

        if (fling && dragged)
        {
            StartChatPanInertia();
        }
        else
        {
            _panVelocity = 0;
        }
    }

    /// <summary>抬手收势：按最后一段速度继续滑，每拍衰减；慢拖（< 80 DIP/s）直接收住。</summary>
    private void StartChatPanInertia()
    {
        if (Math.Abs(_panVelocity) < 0.08)
        {
            _panVelocity = 0;
            return;
        }

        if (_panTimer is null)
        {
            _panTimer = DispatcherQueue.CreateTimer();
            _panTimer.Interval = TimeSpan.FromMilliseconds(16);
            _panTimer.IsRepeating = true;
            _panTimer.Tick += OnChatPanTick;
        }

        _panTimer.Start();
    }

    private void OnChatPanTick(DispatcherQueueTimer sender, object args)
    {
        if (_suspended || _panPointerId != 0 || _chatScrollViewer is not { } viewer)
        {
            StopChatPanInertia();
            return;
        }

        double max = Math.Max(0, viewer.ScrollableHeight);
        if (Math.Abs(_panTarget - viewer.VerticalOffset) > 64)
        {
            // 中途被别的力量挪过（换会话、面板重排）：以真实偏移为准，别把视图拽回去
            _panTarget = viewer.VerticalOffset;
        }

        double next = Math.Clamp(_panTarget + (_panVelocity * 16), 0, max);
        if (Math.Abs(next - _panTarget) < 0.01)
        {
            StopChatPanInertia();   // 到边就收，不反弹
            return;
        }

        _panTarget = next;
        viewer.ChangeView(null, _panTarget, null, disableAnimation: true);
        _panVelocity *= 0.92;   // 每拍衰减 8%，大约 0.5s 收住
        if (Math.Abs(_panVelocity) < 0.02)
        {
            StopChatPanInertia();
        }
    }

    private void StopChatPanInertia()
    {
        _panTimer?.Stop();
        _panVelocity = 0;
    }

    /// <summary>
    /// 倒置列表里 VerticalOffset 的方向与视觉相反：系统默认「轮子向上 = 偏移变小」会让整列
    /// 变成 macOS 那种自然滚动（轮子向下反而看到更早）。这里自己换算，按视觉来：
    /// 轮子向上 = 看更早 = 偏移变大，拇指跟着往上走，与右侧自绘滚动条一致。
    /// <para>
    /// 每一格只做一件事：往速度上注入一份冲量，位移交给 <see cref="OnChatWheelFrame"/> 逐帧积分。
    /// 不在这里直接堆"目标值"，也不在这里 ChangeView——手给你的是离散的格，
    /// 一旦按格去跳，中间那段时间就是不动的，连滚起来必然一顿一顿。
    /// </para>
    /// </summary>
    private void OnChatWheel(object sender, PointerRoutedEventArgs e)
    {
        if (_suspended)
        {
            return;
        }

        // 第一格进来时 _chatScrollViewer 还可能没认领（模板刚展开）：先补一次认领。
        // 不补的话下面靠局部变量能找到 viewer、动画也能起步，但帧回调读字段时又是 null，第一帧就自己停了。
        if (_chatScrollViewer is null)
        {
            AttachChatScrollBar();
        }

        if (_chatScrollViewer is not { } viewer)
        {
            return;
        }

        // Shift+滚轮是横向滚动，交回系统。
        if ((e.KeyModifiers & VirtualKeyModifiers.Shift) == VirtualKeyModifiers.Shift)
        {
            return;
        }

        int delta = e.GetCurrentPoint((UIElement)sender).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;   // 横向滚轮/触控板横滑
        }

        // delta 未必是整 120：高精度滚轮/触控板会发零碎值，这里照样按比例折成"格"，
        // 所以连续输入天生就是无级的，不需要另写一条分支。
        double notches = delta / 120.0;
        double impulse = notches * (WheelNotchDip / WheelTauMs);

        if (!_wheelFrameHooked)
        {
            _wheelOffset = viewer.VerticalOffset;   // 停着的时候以实际落点为基准
        }

        // 反向立刻掉头：不这么做的话，旧速度还要按原方向拖半拍，手感像"刹车不及"。
        if (_wheelVelocity * impulse < 0)
        {
            _wheelVelocity = 0;
        }

        _wheelVelocity = Math.Clamp(_wheelVelocity + impulse, -WheelMaxSpeed, WheelMaxSpeed);
        e.Handled = true;   // 不管有没有真的滚动，都别让系统再按反方向滚一次

        double max = Math.Max(0, viewer.ScrollableHeight);
        if ((_wheelVelocity < 0 && _wheelOffset <= 0.01)
            || (_wheelVelocity > 0 && _wheelOffset >= max - 0.01))
        {
            _wheelVelocity = 0;   // 已经在头/尾顶住，别再蓄力
            return;
        }

        StopFollow();   // 用户自己滚了，别让跟底定时器把视图抢回去
        StopChatPanInertia();   // 触摸那边的收势还在跑的话也停掉，两股力别打架
        StartChatWheelScroll();
    }

    /// <summary>挂上合成帧回调。<c>Rendering</c> 与 DWM 同一个节拍，一帧最多刷一次偏移。</summary>
    private void StartChatWheelScroll()
    {
        if (_wheelFrameHooked)
        {
            return;
        }

        _wheelFrameTick = Environment.TickCount64;
        CompositionTarget.Rendering += OnChatWheelFrame;
        _wheelFrameHooked = true;
    }

    /// <summary>
    /// 滚轮动画的一帧：位移 = 速度 × 实际帧间隔，速度再按同一段时间常数衰减。
    /// <para>
    /// 为什么不用 16ms 的 DispatcherQueueTimer：它和 DWM 的 16.67ms 不同拍，很快就会出现
    /// "这一帧走两步、下一帧走半步"，而且 UI 线程稍一忙它就被推后——看着就是一顿一顿、像掉帧。
    /// <c>CompositionTarget.Rendering</c> 由渲染循环直接抬，一帧恰好一次，位移按真实 dt 积分，
    /// 抖动时自动补上，不会把整段动画拖慢或抢拍。
    /// </para>
    /// </summary>
    private void OnChatWheelFrame(object? sender, object e)
    {
        if (_suspended || _chatScrollViewer is not { } viewer
            || _chatFollowTimer?.IsRunning == true || _chatJumpTimer?.IsRunning == true)
        {
            StopChatWheelScroll();   // 别的力量在动视图（跟底/跳落点），别两边抢
            return;
        }

        long now = Environment.TickCount64;
        double dt = Math.Clamp(now - _wheelFrameTick, 1, 50);   // 首帧/卡顿都不让一拍走太远
        _wheelFrameTick = now;

        double max = Math.Max(0, viewer.ScrollableHeight);
        double next = _wheelOffset + (_wheelVelocity * dt);
        double clamped = Math.Clamp(next, 0, max);
        if (Math.Abs(clamped - next) > 0.01)
        {
            _wheelVelocity = 0;   // 撞到两端就收速，别攒着等回弹
        }

        _wheelOffset = clamped;
        if (!viewer.ChangeView(null, _wheelOffset, null, disableAnimation: true))
        {
            // 被拒了（内容还没量出来、或别的东西正带视口）：以实际值重新对表，
            // 否则我们记的落点和真视口会越差越远，下一次滚轮像是从半空中起步。
            _wheelOffset = viewer.VerticalOffset;
        }

        _wheelVelocity *= Math.Exp(-dt / WheelTauMs);

        // 剩下的位移不足半像素：这一轮滑行算走完，退订回调别常驻。
        if (Math.Abs(_wheelVelocity) * WheelTauMs < 0.5)
        {
            StopChatWheelScroll();
        }
    }

    /// <summary>停滚轮动画。幂等，谁抢走视口谁负责调一下。</summary>
    private void StopChatWheelScroll()
    {
        if (_wheelFrameHooked)
        {
            _wheelFrameHooked = false;
            CompositionTarget.Rendering -= OnChatWheelFrame;
        }

        _wheelVelocity = 0;
    }

    /// <summary>
    /// 倒序列表里偏移 0 是视觉底部，所以套一层反向映射 <c>Value = ScrollableHeight - VerticalOffset</c>：
    /// 这样拇指贴轨道底部时正好是「最新消息」那一端，和用户的直觉一致。
    /// </summary>
    private void SyncChatScrollBar()
    {
        if (_chatScrollViewer is not { } viewer)
        {
            return;
        }

        _scrollBarSyncing = true;
        try
        {
            // 脏检查：滚轮动画期间这里是每帧一次，RangeBase 的 setter 会连带 coerce Value，
            // 值没变就别往里灌。
            double max = Math.Max(0, viewer.ScrollableHeight);
            if (Math.Abs(ChatScrollBar.Maximum - max) > 0.01)
            {
                ChatScrollBar.Maximum = max;
            }

            if (Math.Abs(ChatScrollBar.ViewportSize - viewer.ViewportHeight) > 0.01)
            {
                ChatScrollBar.ViewportSize = viewer.ViewportHeight;
            }

            double value = Math.Max(0, max - viewer.VerticalOffset);
            if (Math.Abs(ChatScrollBar.Value - value) > 0.01)
            {
                ChatScrollBar.Value = value;
            }

            Visibility wanted = max > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (ChatScrollBar.Visibility != wanted)
            {
                ChatScrollBar.Visibility = wanted;
            }
        }
        finally
        {
            _scrollBarSyncing = false;
        }
    }

    /// <summary>用户拖滚动条：换算回倒序坐标再 <c>ChangeView</c>；顺手停掉自动跟底，别抢回去。</summary>
    private void OnChatScrollBarValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_scrollBarSyncing || _chatScrollViewer is not { } viewer)
        {
            return;
        }

        double target = Math.Max(0, viewer.ScrollableHeight - e.NewValue);
        if (Math.Abs(target - viewer.VerticalOffset) < 0.5)
        {
            return;
        }

        StopFollow();
        StopChatWheelScroll();   // 拖滚动条期间别让滚轮动画把位置拽回去
        viewer.ChangeView(null, target, null, disableAnimation: true);
    }
#endif

    /// <summary>
    /// 跟底：把最新一行按进视口，跑有限几拍就自己停。虚拟化 ItemsStackPanel 的行高是估出来的，
    /// 图片/表情晚到还会再变，一发 ScrollIntoView 常常落在旧的估算范围里，所以要多跟几拍。
    /// 落点一律交给 ScrollIntoView 让面板自己 realize 那一行，不用 ChangeView(ScrollableHeight)
    /// ——估大了会冲过内容尾、留一截滚不完的空白。
    /// 重入只重置拍数、不叠加定时器；用户跳历史由 JumpToChatRow 直接停表。
    /// </summary>
    private void FollowChatBottom()
    {
        // 正在跳落点：谁也别在这 600ms 里把视图往底部拽（发送回执、轮询都会来这一发）。
        // 停在历史锚点那一屏时同理：那一屏的落点是用户点出来的，跟底会把它一脚踢回最新。
        if (_suspended || _jumpRow is not null || Messages.ChatAtHistoryAnchor
            || Messages.ChatVisibility != Visibility.Visible
            || Messages.ChatRows.Count == 0)
        {
            return;
        }

        _followTicks = 0;
        _chatSettleBottomPending = true;   // 这一屏要贴底；等 ScrollViewer 一露头就补（见 AttachChatScrollBar）
#if !HAS_UNO
        AttachChatScrollBar();   // 面板刚打开时 Loaded 可能早于 ScrollViewer 落成，这里补挂一次
        StopChatWheelScroll();   // 跟底要接管视口，滚轮动画让位
#endif
        if (_chatFollowTimer is null)
        {
            _chatFollowTimer = DispatcherQueue.CreateTimer();
            _chatFollowTimer.Interval = TimeSpan.FromMilliseconds(50);
            _chatFollowTimer.IsRepeating = true;
            _chatFollowTimer.Tick += OnChatFollowTick;
        }

        _chatFollowTimer.Start();
        // 不再在这里同步 UpdateLayout()：那一下会在点会话的这一拍里把 50 行的容器全量一遍，
        // 实测 Re 这种 50 条多图会话会多堵 ~100ms。ScrollIntoView 自己会排一次 realize，
        // 后面 50ms 一拍的定时器负责把虚拟化面板估偏的行高再跟准。
        long startedAt = Environment.TickCount64;
        ScrollLastChatRowIntoView();
        App.Log($"MSG 跟底 · {Messages.ChatRows.Count} 行 · {Environment.TickCount64 - startedAt}ms");
        if (FindChatScrollViewer(ChatList) is { } viewer)
        {
            App.Log($"MSG 跟底视口 · 内容 {viewer.ScrollableHeight:F0} · 偏移 {viewer.VerticalOffset:F0}" +
                $" · 视口 {viewer.ViewportHeight:F0}");
        }
    }

    private void StopFollow()
    {
        _chatFollowTimer?.Stop();
        _chatSettleBottomPending = false;   // 视口被用户（或跳落点）接管了，别再补底抢回来
    }

    private void OnChatFollowTick(DispatcherQueueTimer sender, object args)
    {
        if (_suspended || Messages.ChatVisibility != Visibility.Visible || Messages.ChatRows.Count == 0)
        {
            sender.Stop();
            _chatSettleBottomPending = false;
            return;
        }

        ScrollLastChatRowIntoView();
        _followTicks++;
        // 行高现在都按报文/cover 尺寸先钉住，贴到底后再反复 ScrollIntoView 只会让
        // 右侧滚动条来回抖；两拍确认已到底就收手，最多 6 拍兜底。
        if (_followTicks >= 2 && IsChatAtBottom())
        {
            sender.Stop();
            _chatSettleBottomPending = false;
            return;
        }

        if (_followTicks >= 6)
        {
            sender.Stop();
            _chatSettleBottomPending = false;
        }
    }

    private void ScrollLastChatRowIntoView() => ChatList.ScrollIntoView(Messages.ChatRows[0]);

    /// <summary>
    /// 跳到某一行并点高亮。三段走：
    /// ① 容器还没 realize 时只做一件事——<c>ScrollIntoView(Leading)</c> 把它催出来；
    /// ② 容器一出现就**不再碰 ScrollIntoView**（它排下的 bring-into-view 常常晚于居中那一发
    /// <c>ChangeView</c> 生效，会把视图从正中拽回贴顶——"高亮一闪又被刷走"就是这么来的），
    /// 改发一发瞬时 <c>ChangeView</c> 把行中心对到视口中心；
    /// ③ 虚拟化的行高在 realize 之后还会校正、滚动条 extent 也会重算，所以居中后要连看两拍：
    /// 视口仍贴着目标才点高亮，被挪走就重新居中。
    /// 12 拍（600ms）还没停稳就按当前位置高亮（有偏差也比不亮好），别让定时器常驻。
    /// 用户切会话/收面板时由 <see cref="StopJump"/> 立刻停掉。
    /// </summary>
    private void JumpToChatRow(ChatMessageRow row, Action? after = null)
    {
        StopFollow();
        StopJump();
#if !HAS_UNO
        StopChatWheelScroll();   // 滚轮动画会把跳转落点拽走
#endif

        _jumpRow = row;
        _jumpAfter = after;
        _jumpTicks = 0;
        _jumpTarget = double.NaN;
        _jumpHolds = 0;
        if (_chatJumpTimer is null)
        {
            _chatJumpTimer = DispatcherQueue.CreateTimer();
            _chatJumpTimer.Interval = TimeSpan.FromMilliseconds(50);
            _chatJumpTimer.IsRepeating = true;
            _chatJumpTimer.Tick += OnChatJumpTick;
        }

        ChatList.UpdateLayout();   // 先把容器逼出来，第一拍就能量准
        JumpOnce();
        _chatJumpTimer.Start();
    }

    private void OnChatJumpTick(DispatcherQueueTimer sender, object args)
    {
        if (_suspended || Messages.ChatVisibility != Visibility.Visible || _jumpRow is null)
        {
            StopJump();
            return;
        }

        _jumpTicks++;
        JumpOnce();
        if (_jumpRow is null)
        {
            return;   // JumpOnce 已经收尾（高亮或作废）
        }

        if (_jumpTicks < JumpMaxTicks)
        {
            return;
        }

        // 600ms 了还没停稳：容器在就按当前位置亮一下，至少让用户看见落点在哪。
        if (ChatList.ContainerFromItem(_jumpRow) is ListViewItem { ActualHeight: > 0 })
        {
            App.Log($"MSG 跳转落点未稳 · {_jumpTicks}拍 · 仍按当前位置高亮");
            AfterJump();
        }
        else
        {
            App.Log($"MSG 跳转落点超时 · {_jumpTicks} 拍没量到容器 · 行数={Messages.ChatRows.Count}");
            StopJump();
        }
    }

    /// <summary>跳转最多跑几拍（50ms 一拍）。</summary>
    private const int JumpMaxTicks = 12;

    /// <summary>视口与目标偏移差多少以内算"停住了"（DIP）。</summary>
    private const double JumpSettleTolerance = 4;

    /// <summary>
    /// 一拍：
    /// - 容器没量出来 → 用 <c>ScrollIntoView(Leading)</c> 催一下，这一阶段允许它排队；
    /// - 容器就位、还没居中 → 发一发居中的 <c>ChangeView</c>，**这一拍不点高亮**（偏移下一帧才生效）；
    /// - 已经居中 → 看偏移是否还贴着目标：连着两拍都贴住才算停稳，才点高亮；
    ///   被挪走（排队的 bring-into-view / 行高校正）就重新居中，重新数。
    /// </summary>
    private void JumpOnce()
    {
        if (_jumpRow is not { } row || !Messages.ChatRows.Contains(row))
        {
            StopJump();
            return;
        }

        if (ChatList.ContainerFromItem(row) is not ListViewItem item || item.ActualHeight <= 0)
        {
            _jumpTarget = double.NaN;
            _jumpHolds = 0;
            ChatList.ScrollIntoView(row, ScrollIntoViewAlignment.Leading);
            return;   // 容器还没量出来，下一拍再看
        }

        if (FindChatScrollViewer(ChatList) is not { } viewer || viewer.ViewportHeight <= 0)
        {
            // 量不到视口（还没布局）：退回贴顶，至少让人看见
            ChatList.ScrollIntoView(row, ScrollIntoViewAlignment.Leading);
            AfterJump();
            return;
        }

        if (double.IsNaN(_jumpTarget))
        {
            // 先把前面几拍攒下的 bring-into-view / 布局请求一口气消化掉，再量位置——
            // 否则居中那一发刚发出去，这些请求才姗姗生效。
            ChatList.UpdateLayout();
            _jumpTarget = CenterChatRow(item, row, viewer);
            _jumpHolds = 0;
            return;
        }

        if (Math.Abs(viewer.VerticalOffset - _jumpTarget) <= JumpSettleTolerance)
        {
            if (++_jumpHolds >= 2)
            {
                AfterJump();
            }

            return;
        }

        // 被外力挪走了：重新居中，重新数两拍。
        if (_jumpHolds > 0 || _jumpTicks > 1)
        {
            App.Log($"MSG 跳转落点被挪动 · 期望 {_jumpTarget:F0} 实际 {viewer.VerticalOffset:F0} · 重新居中");
        }

        _jumpHolds = 0;
        _jumpTarget = CenterChatRow(item, row, viewer);
    }

    /// <summary>收尾：停表、报一句日志、点高亮。<c>after</c> 要在 StopJump 之前取出来。</summary>
    private void AfterJump()
    {
        Action? after = _jumpAfter;
        int ticks = _jumpTicks;
        string where = FindChatScrollViewer(ChatList) is { } viewer
            ? $"偏移 {viewer.VerticalOffset:F0}/{viewer.ScrollableHeight:F0} · 期望 {_jumpTarget:F0}"
            : "视口量不到";
        StopJump();
        App.Log($"MSG 跳转落点就位 · {ticks + 1}拍 · {where}");
        after?.Invoke();   // 点高亮（Flashed 状态由 ItemContainerStyle 里的模板演）
    }

    /// <summary>
    /// 把一行的中心对到视口中心，返回**期望停住的垂直偏移**（<c>ChangeView</c> 是异步的，
    /// 当场读 <c>VerticalOffset</c> 拿到的还是旧值，所以不能返回它）。虚拟化列表没有"居中"这个 API——
    /// <c>ScrollIntoView</c> 只保证"进入视口"。量一次容器相对 ChatList 的位置，按差值补一发
    /// <c>ChangeView</c>；量不到就退回 <c>ScrollIntoView</c> 保底，至少是可见的。
    /// </summary>
    private double CenterChatRow(ListViewItem item, ChatMessageRow row, ScrollViewer viewer)
    {
        if (item.ActualHeight <= 0)
        {
            ChatList.ScrollIntoView(row);
            return double.NaN;
        }

        // 量中心点而不是左上角：翻转绕中心做、中心不动，倒置列表里这套照样成立
        // （把内容翻正的那层现在在模板根 SendRoot 上，容器本身不带变换了）。
        double centerY = item.TransformToVisual(ChatList)
            .TransformPoint(new Point(0, item.ActualHeight / 2)).Y;
        double delta = centerY - (viewer.ViewportHeight / 2);
        if (Math.Abs(delta) < 1)
        {
            return viewer.VerticalOffset;
        }

        double target = Math.Clamp(viewer.VerticalOffset + delta, 0, Math.Max(0, viewer.ScrollableHeight));
        if (Math.Abs(target - viewer.VerticalOffset) < 1)
        {
            return viewer.VerticalOffset;   // 已经在头/尾顶住了：命中那条本来就落在最早或最新那一屏
        }

        // 瞬时到位而不是带动画：动画这几百毫秒里 ListView 可能把容器回收重建，
        // 紧接着的 GoToState(Flashed) 就落在一个已经不显示的空壳上（"跳了但没高亮"）。
        viewer.ChangeView(null, target, null, disableAnimation: true);
        return target;
    }

    private void StopJump()
    {
        _chatJumpTimer?.Stop();
        _jumpRow = null;
        _jumpAfter = null;
        _jumpTarget = double.NaN;
        _jumpHolds = 0;
    }

    /// <summary>
    /// 自己发出去的那条进场：上浮 12px + 淡入整套写在 ItemContainerStyle 的 <c>SendIn</c> 状态里，
    /// 这里只负责把容器逼出来再切状态。布局不能省——容器要到下一趟布局才生成，晚一拍再切状态的话
    /// 那行会先以静止态画出来一下再"啪"地开演（闪一下）。滚到底由发送流程统一调 FollowChatBottom。
    /// </summary>
    private void PlaySentRowMotion()
    {
        if (Messages.ChatRows.Count == 0 || Messages.ChatVisibility != Visibility.Visible)
        {
            return;
        }

        ChatList.UpdateLayout();

        if (ChatList.ContainerFromItem(Messages.ChatRows[0]) is not ListViewItem item)
        {
            return;
        }

        VisualStateManager.GoToState(item, "SendRest", false);
        VisualStateManager.GoToState(item, "SendIn", true);
    }

    /// <summary>
    /// 私信长连接（frontier-im）的事件出口只接一次。事件在后台线程上抬，这里一律切回 UI 线程：
    /// 新消息补行；断线重连成功后补拉一发（断线那段可能漏了消息）。
    /// </summary>
    private void WirePush()
    {
        if (!Douyin.Attached)
        {
            return;
        }

        IDouyinFeed feed = Douyin.Feed;
        if (ReferenceEquals(_wiredFeed, feed))
        {
            return;
        }

        _wiredFeed = feed;
        feed.ImMessagePushed += OnImMessagePushed;
        feed.ImPushStateChanged += OnImPushStateChanged;
    }

    private void OnImMessagePushed(ImMessage message) => DispatcherQueue.TryEnqueue(() =>
    {
        bool atBottom = IsChatAtBottom();   // 补行进集合之前读，别拿改动后的 extent 判
        bool openHere = Messages.IsChatOpen(message.ConversationId);
        Messages.OnPushedMessage(message);

        // 停在搜索命中的历史那一屏时不跟底：那是用户点出来的落点，
        // 被一条推送拽回底部比"没跟上新消息"更难受（想看最新，退回列表重开一次会话）。
        if (openHere && atBottom && Messages.ChatVisibility == Visibility.Visible
            && !Messages.ChatAtHistoryAnchor)
        {
            FollowChatBottom();
        }
    });

    private void OnImPushStateChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!Messages.PushConnected)
        {
            _pushSeenConnected = false;   // 断开：下一次连上按重连补拉
            return;
        }

        bool firstConnect = !_pushSeenConnected;
        _pushSeenConnected = true;

        // 启动/登录后的第一次连上：PrepareBadgeAsync 刚预取过一版，Rows 已经有内容，
        // 这一发不重复拉；只有首次就连不上数据（Rows 空）才补。
        if (firstConnect && Messages.Rows.Count > 0)
        {
            return;
        }

        // 重连（或首次连接但列表还是空的）：断线期间可能漏了消息，补一发
        if (Messages.ChatVisibility == Visibility.Visible)
        {
            _ = Messages.PollChatAsync();
        }
        else if (Messages.ListVisibility == Visibility.Visible)
        {
            _ = Messages.PollConversationsAsync();
        }
    });

    /// <summary>
    /// 面板开着就跑：长连接在线时推送即时上屏，会话列表**不再自动拉**（只认右上角刷新钮）；
    /// 聊天页留 2 分钟一次兜底。长连接断着才回到 2.5 秒轮询（聊天拉最新一页、列表每两拍拉摘要）。
    /// </summary>
    private void StartLiveUpdates()
    {
        if (_liveTimer is null)
        {
            _liveTimer = DispatcherQueue.CreateTimer();
            _liveTimer.Interval = LiveInterval;
            _liveTimer.IsRepeating = true;
            _liveTimer.Tick += async (_, _) => await PollLiveAsync();
        }

        _liveTimer.Start();
    }

    private void StopLiveUpdates() => _liveTimer?.Stop();

    private async Task PollLiveAsync()
    {
        if (_liveBusy)
        {
            return;
        }

        _liveBusy = true;
        try
        {
            _liveTick++;
            // 火花按天算：跨过本地零点要把会话列表重拉一版（同一天里这一发直接返回）
            await Messages.RefreshStreaksAsync(force: false);
            if (Messages.PushConnected)
            {
                // 推送在线：会话列表不再自动拉，等用户点右上角刷新钮；
                // 聊天页仍留 2 分钟兜底（漏帧 / 半开连接），不至于一直停在旧一页。
                if (Messages.ChatVisibility != Visibility.Visible
                    || _liveTick % LiveReconcileTicks != 0)
                {
                    return;
                }
            }

            if (Messages.ChatVisibility == Visibility.Visible)
            {
                bool atBottom = IsChatAtBottom();   // 同样要在 PollChatAsync 改集合之前读
                if (await Messages.PollChatAsync() && atBottom)
                {
                    FollowChatBottom();
                }
            }
            else if (Messages.ListVisibility == Visibility.Visible && _liveTick % 2 == 0)
            {
                await Messages.PollConversationsAsync();
            }
        }
        catch
        {
            // 轮询失败不打扰用户，下一拍再来
        }
        finally
        {
            _liveBusy = false;
        }
    }

    // 这里**故意没有**「重建前记落点 / 重建后摆回去 / ViewChanged 静默期」那一套。
    // 三层补丁互相打架：由 ViewChanged 推断的贴底状态会被数据层 Clear 引起的布局事件改成 false，
    // 静默期过了又立刻反转，落点恢复那一拍还可能盖掉用户刚做的跳转。
    // 现在数据层（MessagesViewModel.SyncChatRows）保证集合永不发 Reset、稳态一个 Replace 都不发，
    // 视口本来就不需要人去救；界面只在明确要贴底时 FollowChatBottom，判据每次现读视口。

    /// <summary>取 ListView 模板里那面 ScrollViewer（会话行模板里没有别的 ScrollViewer，第一个就是它）。</summary>
    private static ScrollViewer? FindChatScrollViewer(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer viewer)
            {
                return viewer;
            }

            if (FindChatScrollViewer(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }
}

/// <summary>
/// 按消息种类挑模板：系统 tips 居中；撤回提示虽然也按系统行处理（不出头像/名字/时间），
/// 但必须走会话行模板，那颗「名称 已撤销」按钮才挂得出来、点得下去。
/// </summary>
public sealed partial class ChatTemplateSelector : DataTemplateSelector
{
    public DataTemplate? MessageTemplate { get; set; }

    public DataTemplate? SystemTemplate { get; set; }

    protected override DataTemplate SelectTemplateCore(object item) =>
        item is ChatMessageRow { IsSystem: true, IsRecallNotice: false }
            ? SystemTemplate ?? MessageTemplate!
            : MessageTemplate!;

    protected override DataTemplate SelectTemplateCore(object item, DependencyObject container) =>
        SelectTemplateCore(item);
}
