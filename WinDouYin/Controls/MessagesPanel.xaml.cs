using System.Diagnostics;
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
using ElementFactoryGetArgs = Microsoft.UI.Xaml.ElementFactoryGetArgs;
using ElementFactoryRecycleArgs = Microsoft.UI.Xaml.ElementFactoryRecycleArgs;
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
    private int _sendGeneration;

    /// <summary>搜索框的防抖：整枚框一个节奏（不分页签），停手这么久才算提交一次。</summary>
    private const int PickerSearchDebounceMs = 150;

    /// <summary>历史本地页每次只放行这么几行，给 ListView 留出完成虚拟化布局的间隙。</summary>
    private const int ChatRevealBatchSize = 4;

    /// <summary>滚到距顶部这么近（DIP）才认为用户想看更早的消息。</summary>
    private const double ChatOlderTriggerThreshold = 120;

    /// <summary>离顶部还有这么远就先取下一页，把网络等待藏到用户真正到顶之前。</summary>
    private const double ChatOlderPrefetchThreshold = 520;

    /// <summary>顶部自适应补载本地旧行时，一次放这么多条结果。</summary>
    private const int ChatOlderRevealBatchSize = 4;

    /// <summary>跟底时允许的像素误差，避免高度回写时来回追一两像素。</summary>
    private const double ChatBottomPinTolerance = 4;

    private DispatcherQueueTimer? _searchDebounceTimer;

    private enum ChatViewportPhase
    {
        Idle,
        Following,
        Revealing,
    }

    /// <summary>
    /// 聊天列表只有这一个视口 owner：跟底和历史推进串行，任何时刻最多一个循环改 ChatList。
    /// 用户跳转/翻历史/收起面板先作废这一代，不再出现两个定时器互抢滚动位置。
    /// </summary>
    private DispatcherQueueTimer? _chatViewportTimer;
    private ChatViewportPhase _chatViewportPhase;
    private int _chatViewportTicks;
    private int _chatFillDelayTicks;
    private bool _chatFillRequested;
    private bool _chatRevealInFlight;
    private int _chatViewportGeneration;
    private bool _chatBottomPinPending;
    private double _chatBottomPinTarget = double.NaN;
    private bool _chatBottomFollowActive;
    private bool _chatBottomFollowCancelled;
    private bool _chatDirectManipulating;
    private int _chatUserScrollDirection;
    private double _chatUserScrollStartOffset;
    private int _chatLayoutGeneration;
    private bool _chatRevealAwaitingLayout;
    private int _chatRevealLayoutGeneration;

    /// <summary>
    /// 聊天列表外层的 ScrollViewer。顶部自适应分页只看它；ItemsRepeater 不自带滚动，
    /// 模板尚未生成时挂一次 LayoutUpdated 补挂，绝不靠 ViewChanged 推断数据状态。
    /// </summary>
    private ScrollViewer? _chatScroll;
    private bool _chatScrollHookWatching;

    /// <summary>首屏定位完成前不自动翻历史，免得集合刚铺进空列表就被当成“用户滚到了顶部”。</summary>
    private bool _chatAutoLoadArmed;

    /// <summary>顶部那一发（本地放行或服务端翻页）在飞时挡住滚动事件的连发。</summary>
    private bool _chatOlderLoading;

    /// <summary>换会话/收起面板时抬代，在飞的那一发回来不许再去滚新会话。</summary>
    private int _chatOlderGeneration;

    /// <summary>接近顶部时提前取回、但还没放行的更早页。</summary>
    private Task<int>? _chatOlderPrefetch;
    private int _chatOlderPrefetchGeneration;

    /// <summary>
    /// 搜索与引用跳转按布局累计行高定位目标，再等目标容器实化并确认偏移稳定。
    /// </summary>
    private DispatcherQueueTimer? _chatJumpTimer;
    private ChatMessageRow? _jumpRow;
    private long _jumpServerId;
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

    /// <summary>会话资料刷新事件按门面实例对账（热切换后要摘旧挂新）。</summary>
    private IDouyinFeed? _profilesFeed;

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
    private ChatRowContainer? _flashedItem;

    private bool _panelLoaded;
    private bool _chatFrameReady;
    private bool _chatFrameUnavailable;
    private bool _chatFrameShowingChat;
    private bool _chatViewPresented;
    private ChatDetailView? _chatView;
    private DispatcherQueueTimer? _chatReleaseTimer;
    private int _chatReleaseGeneration;

    /// <summary>
    /// 正常路径由退场页的 Unloaded 释放；这枚只兜导航异常时页面不卸载的底，
    /// 不能压到 Slide 转场尾帧上，否则聊天页会在滑出去前先被拆空。
    /// </summary>
    private static readonly TimeSpan ChatReturnReleaseDelay = TimeSpan.FromMilliseconds(1200);

    public MessagesPanel()
    {
        InitializeComponent();

        // 面板收起时标题栏头像角标也要有数：登录/换号后在后台把会话未读预取进账，并挂上私信推送。
        // 首帧挂上后再把两块内容托进 Frame，避免构造期 IsDetached 尚未由宿主定档时先搬一遍。
        Loaded += (_, _) =>
        {
            _panelLoaded = true;
            EnsureChatFrame();
            ApplyDetachedMode();
            _ = PrepareBadgeAsync();
        };

        // 会话列表/聊天页的可见性：单列模式跟 VM 的互斥切换，两栏模式强制两块常显。
        // XAML 不再绑 VM 的可见性，统一在这里应用——避免点会话时 OneWay 绑定把两栏模式的列表压掉。
        Messages.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MessagesViewModel.ChatVisibility)
                && Messages.ChatVisibility != Visibility.Visible)
            {
                CancelPendingSend();
                ClearPendingChatState();
            }

            if (e.PropertyName is nameof(MessagesViewModel.ListVisibility)
                or nameof(MessagesViewModel.ChatPageVisibility)
                or nameof(MessagesViewModel.ChatVisibility))
            {
                ApplyDetachedMode();
            }
            if (e.PropertyName == nameof(MessagesViewModel.HistorySearchVisibility))
            {
                ApplyHistorySearchMode();   // 历史页在 Pane 的 Frame 里，开合走那一扇
            }
        };
        ApplyDetachedMode();

        // 返回时让当前页跟着 Pane 一起滑出去（系统关闭动画），播完再收内容；
        // 若在 ShowRightPane(None) 里当场 Collapse，内容瞬间消失，看起来就是"没有动画"。
        RightSplit.PaneClosed += (_, _) =>
        {
            // 关闭动画那几百毫秒里又点开了某一页：别把刚打开的内容收掉。
            if (_rightPane != RightPanePage.None) return;
            GroupPaneFrame.Visibility = Visibility.Collapsed;
            RightPaneFrame.Visibility = Visibility.Collapsed;
        };

        // 会话资料（备注名/昵称/头像）在后台补齐后会抬一发：切回 UI 线程静默刷新一次列表。
        // 首屏用的是 init 包里那份（标题与头像大多本来就有），这一发只把"备注名/新头像"换上去。
        // 面板是常驻单例：订阅不随页面卸，但热切换门面时要摘旧挂新（见 OnBackendFeedChanged）。
        WireProfilesRefreshed();
        Douyin.FeedChanged += OnBackendFeedChanged;

        // 设置页清完本地聊天数据后抬一发：屏上那些消息已经从盘上删了，别继续留着。
        // 面板是常驻单例，跟 ImProfilesRefreshed 一样只挂一次、不退订。
        ImDataCleanup.Cleared += OnLocalDataCleared;
    }

    public SettingsViewModel ViewModel { get; } = ((App)Application.Current).ViewModel;

    /// <summary>右侧面板与标题栏头像角标共用同一份账：角标读它的总未读，面板没开也要有数。</summary>
    public MessagesViewModel Messages => ViewModel.MessagesVM;

    /// <summary>
    /// 「在独立窗口中打开」只在主窗那一档露脸：独立窗本身已经是 --chat 进程，
    /// 再开一个没有意义。纯视图换算，XAML 里 x:Bind 这一枚。
    /// </summary>
    public Visibility OpenWindowVisibility =>
        Environment.GetCommandLineArgs().Contains("--chat", StringComparer.Ordinal)
            ? Visibility.Collapsed
            : Visibility.Visible;

    /// <summary>
    /// 两栏模式：独立聊天窗整块复用本控件时置 true。会话列表与聊天页从"互斥切换"改为左右并排，
    /// 其余功能（表情/引用/分享卡/撤回/已读/多选/群信息）原样复用。主窗不设，保持单列。
    /// </summary>
    public static readonly DependencyProperty IsDetachedProperty = DependencyProperty.Register(
        nameof(IsDetached), typeof(bool), typeof(MessagesPanel),
        new PropertyMetadata(false, static (s, e) => ((MessagesPanel)s).ApplyDetachedMode()));

    public bool IsDetached
    {
        get => (bool)GetValue(IsDetachedProperty);
        set => SetValue(IsDetachedProperty, value);
    }


    private void ApplyDetachedMode()
    {
        bool showChat = Messages.ChatVisibility == Visibility.Visible;

        if (IsDetached)
        {
            // 独立窗保持双栏直排：列表常驻左列；聊天页按需挂到右列，关闭后整棵释放。
            ReleaseChatFrame();
            if (ConversationPane is not null)
            {
                ConversationPane.Visibility = Visibility.Visible;
                Grid.SetColumn(ConversationPane, 0);
                Grid.SetRow(ConversationPane, 0);
            }

            if (showChat)
            {
                ChatDetailView view = EnsureChatView();
                if (!_chatViewPresented)
                {
                    PrepareChatViewForOpen(view);
                    _chatViewPresented = true;
                }
                AttachChatView(ChatHostGrid, view, column: 1);
                view.Visibility = Visibility.Visible;
            }
            else
            {
                _chatViewPresented = false;
                ReleaseChatViewNow();
            }

            if (ChatFrame is not null)
            {
                ChatFrame.Visibility = Visibility.Collapsed;
            }

            ListColumn.Width = new GridLength(360);
            ChatColumn.Width = new GridLength(1, GridUnitType.Star);
            RightSplit.DisplayMode = SplitViewDisplayMode.Inline;
            RightSplit.OpenPaneLength = 380;   // 构造先跑过一次主窗分支设成 2000，这里必须重置回 380
            return;
        }

        if (_panelLoaded && !_chatFrameReady && !_chatFrameUnavailable)
        {
            EnsureChatFrame();
        }

        if (_chatFrameReady)
        {
            // 列表页始终缓存；聊天页不缓存，进出由 Frame 的 Slide 转场决定。
            if (ConversationPane is not null)
            {
                ConversationPane.Visibility = Visibility.Visible;
                Grid.SetColumn(ConversationPane, 0);
                Grid.SetRow(ConversationPane, 0);
            }

            if (ChatFrame is not null)
            {
                ChatFrame.Visibility = Visibility.Visible;
            }

            SyncChatFrame(animate: !_suspended);
            if (_chatView is { } view)
            {
                view.Visibility = _rightPane == RightPanePage.None
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (!showChat)
            {
                ScheduleChatViewRelease(_suspended ? TimeSpan.Zero : ChatReturnReleaseDelay);
            }
        }
        else if (_chatFrameUnavailable)
        {
            // 极端情况下 Frame.Navigate 失败：退回原来的单列直排，不能把聊天页塞进宽度为 0 的第二列。
            if (ConversationPane is not null)
            {
                ConversationPane.Visibility = Messages.ListVisibility;
                Grid.SetColumn(ConversationPane, 0);
                Grid.SetRow(ConversationPane, 0);
            }

            if (showChat)
            {
                ChatDetailView view = EnsureChatView();
                if (!_chatViewPresented)
                {
                    PrepareChatViewForOpen(view);
                    _chatViewPresented = true;
                }
                AttachChatView(ChatHostGrid, view, column: 0);
                view.Visibility = Messages.ChatPageVisibility;
            }
            else
            {
                _chatViewPresented = false;
                ScheduleChatViewRelease(TimeSpan.Zero);
            }

            if (ChatFrame is not null)
            {
                ChatFrame.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            // Loaded 之前仍按 VM 的互斥可见性摆，避免首帧先露错误的一面。
            if (ConversationPane is not null)
            {
                ConversationPane.Visibility = Messages.ListVisibility;
                Grid.SetColumn(ConversationPane, 0);
                Grid.SetRow(ConversationPane, 0);
            }

            if (ChatFrame is not null)
            {
                ChatFrame.Visibility = Visibility.Collapsed;
            }
        }

        ListColumn.Width = new GridLength(1, GridUnitType.Star);
        ChatColumn.Width = new GridLength(0);
        // 主窗：这扇 Pane 是 380 宽消息区内的页面切换，不是模态弹层。Inline 在面板宽
        // 380 时会把内容列压到 0、Pane 正好占满；Overlay 则带 light-dismiss 遮罩，
        // 会拦截主页面点击，即使取消 PaneClosing 也挡不住遮罩吃指针。
        // 长度取面板宽度 380 即可——写成 2000 会让 SplitView 的 DesiredSize 撑宽外层 Pane，
        // 实测把主窗消息面板从 380 撑到 454。
        RightSplit.DisplayMode = SplitViewDisplayMode.Inline;
        RightSplit.OpenPaneLength = 380;
    }

    /// <summary>
    /// 单列模式首次装载后，把现成的会话列表/聊天页交给两枚缓存 Frame 页承载。
    /// 独立窗保持两块直接并排，不搬。
    /// </summary>
    private void EnsureChatFrame()
    {
        if (!_panelLoaded || IsDetached || _chatFrameReady || _chatFrameUnavailable
            || ChatFrame is null || ChatHostGrid is null)
        {
            return;
        }

        ChatHostGrid.Children.Remove(ConversationPane);
        if (_chatView is not null)
        {
            DetachFromPanelParent(_chatView);
        }
        ChatFrame.Visibility = Visibility.Visible;

        bool showChat = Messages.ChatVisibility == Visibility.Visible;
        ChatDetailView? view = null;
        if (showChat)
        {
            view = EnsureChatView();
            if (!_chatViewPresented)
            {
                PrepareChatViewForOpen(view);
                _chatViewPresented = true;
            }
        }

        object parameter = view is not null
            ? new ChatDetailNavigationArgs(this, view)
            : this;
        bool navigated = ChatFrame.Navigate(
            showChat ? typeof(ChatDetailFramePage) : typeof(ChatListFramePage),
            parameter,
            new SuppressNavigationTransitionInfo());
        if (!navigated)
        {
            _chatFrameUnavailable = true;
            ChatFrame.Visibility = Visibility.Collapsed;
            RestorePaneToChatHost(ConversationPane, 0);
            ConversationPane.Visibility = Messages.ListVisibility;
            if (showChat && view is not null)
            {
                AttachChatView(ChatHostGrid, view, column: 0);
                view.Visibility = Messages.ChatPageVisibility;
            }
            else
            {
                _chatViewPresented = false;
            }
            return;
        }

        _chatFrameReady = true;
        _chatFrameShowingChat = showChat;
        ChatFrame.BackStack.Clear();
    }

    /// <summary>
    /// 单列模式进出聊天页：进用 FromRight、返回用 FromLeft，与历史/设置二级页同一套
    /// SlideNavigationTransition；冷启动首屏不播动画。
    /// </summary>
    private void SyncChatFrame(bool animate)
    {
        if (!_chatFrameReady || IsDetached || ChatFrame is null)
        {
            return;
        }

        bool showChat = Messages.ChatVisibility == Visibility.Visible;
        if (showChat == _chatFrameShowingChat)
        {
            return;
        }

        Type target = showChat ? typeof(ChatDetailFramePage) : typeof(ChatListFramePage);
        ChatDetailView? view = null;
        object parameter;
        bool wasPresented = _chatViewPresented;
        if (showChat)
        {
            view = CreateChatViewForEntry();
            if (!_chatViewPresented)
            {
                PrepareChatViewForOpen(view);
                _chatViewPresented = true;
            }
            ChatFrame.BackStack.Clear();
            parameter = new ChatDetailNavigationArgs(this, view);
        }
        else
        {
            CancelChatViewRelease();
            _chatViewPresented = false;
            parameter = this;
        }

        NavigationTransitionInfo transition = animate
            ? new SlideNavigationTransitionInfo
            {
                Effect = showChat
                    ? SlideNavigationTransitionEffect.FromRight
                    : SlideNavigationTransitionEffect.FromLeft,
            }
            : new SuppressNavigationTransitionInfo();
        _chatFrameShowingChat = showChat;
        if (!ChatFrame.Navigate(target, parameter, transition))
        {
            _chatFrameShowingChat = !showChat;
            _chatViewPresented = wasPresented;
            return;
        }

        if (showChat)
        {
            CancelChatViewRelease();
            if (view is not null)
            {
                view.Visibility = _rightPane == RightPanePage.None
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }
        else
        {
            ScheduleChatViewRelease(animate ? ChatReturnReleaseDelay : TimeSpan.Zero);
        }
    }

    internal void AttachConversationPane(Grid host) =>
        AttachPaneToFrameHost(host, ConversationPane);

    internal void AttachGroupInfoPane(Grid host)
    {
        GroupInfoPage.Visibility = Visibility.Visible;
        AttachPaneToFrameHost(host, GroupInfoPage);
    }

    internal void AttachGroupMemberListPane(Grid host)
    {
        GroupMemberListPage.Visibility = Visibility.Visible;
        AttachPaneToFrameHost(host, GroupMemberListPage);
    }

    internal void AttachChatView(Grid host, ChatDetailView view, int column = 0)
    {
        if (!IsCurrentChatView(view) || view.IsReleased)
        {
            return;
        }

        if (ReferenceEquals(view.Parent, host))
        {
            Grid.SetColumn(view, column);
            Grid.SetRow(view, 0);
            return;
        }

        DetachFromPanelParent(view);
        for (int i = host.Children.Count - 1; i >= 0; i--)
        {
            if (host.Children[i] is ChatDetailView old && !ReferenceEquals(old, view))
            {
                old.DetachForRelease();
                host.Children.RemoveAt(i);
            }
        }
        Grid.SetColumn(view, column);
        Grid.SetRow(view, 0);
        host.Children.Add(view);
    }

    private static void AttachPaneToFrameHost(Grid host, FrameworkElement pane)
    {
        if (ReferenceEquals(pane.Parent, host))
        {
            return;
        }

        if (pane.Parent is Panel oldParent)
        {
            oldParent.Children.Remove(pane);
        }

        host.Children.Clear();
        Grid.SetColumn(pane, 0);
        Grid.SetRow(pane, 0);
        host.Children.Add(pane);
    }

    private static void DetachFromPanelParent(FrameworkElement element)
    {
        if (element.Parent is Panel parent)
        {
            parent.Children.Remove(element);
        }
    }

    /// <summary>从 Frame 页切回独立双栏时，把列表搬回主网格；聊天页改由右列按需承接。</summary>
    private void ReleaseChatFrame()
    {
        if (!_chatFrameReady)
        {
            return;
        }

        if (_chatView is not null)
        {
            DetachFromPanelParent(_chatView);
        }
        RestorePaneToChatHost(ConversationPane, 0);
        if (ChatFrame is not null)
        {
            ChatFrame.Visibility = Visibility.Collapsed;
            ChatFrame.BackStack.Clear();
            ChatFrame.Content = null;
        }

        _chatFrameReady = false;
        _chatFrameShowingChat = false;
    }

    private void RestorePaneToChatHost(FrameworkElement pane, int index)
    {
        if (!ReferenceEquals(pane.Parent, ChatHostGrid))
        {
            if (pane.Parent is Panel oldParent)
            {
                oldParent.Children.Remove(pane);
            }

            ChatHostGrid.Children.Insert(Math.Min(index, ChatHostGrid.Children.Count), pane);
        }

        Grid.SetColumn(pane, 0);
        Grid.SetRow(pane, 0);
    }

    private void RetireChatView()
    {
        CancelChatViewRelease();
        if (_chatView is { } previous)
        {
            if (!previous.IsReleased)
            {
                StopChatViewRuntime(previous);
                previous.DetachForRelease();
            }
            _chatView = null;
            _chatViewPresented = false;
        }
    }

    private ChatDetailView CreateChatViewForEntry()
    {
        RetireChatView();
        var view = new ChatDetailView(this);
        view.WireEvents();
        _chatView = view;
        return view;
    }

    private ChatDetailView EnsureChatView()
    {
        CancelChatViewRelease();
        if (_chatView is { IsReleased: false } existing)
        {
            return existing;
        }

        if (_chatView is { } stale)
        {
            stale.DetachForRelease();
            DetachFromPanelParent(stale);
        }

        var view = new ChatDetailView(this);
        view.WireEvents();
        _chatView = view;
        return view;
    }

    internal bool IsCurrentChatView(ChatDetailView view) =>
        ReferenceEquals(_chatView, view) && !view.IsReleased;

    private void CancelPendingSend()
    {
        _sendGeneration++;
        _sending = false;
    }

    private bool IsCurrentSend(int sendGeneration, int sessionVersion, ChatDetailView view) =>
        sendGeneration == _sendGeneration
        && sessionVersion == Messages.CurrentChatSessionVersion
        && IsCurrentChatView(view);

    /// <summary>每次从列表重新进会话时清掉输入侧的临时状态，避免上一轮待发图/正文串进新视图。</summary>
    private void PrepareChatViewForOpen(ChatDetailView view)
    {
        CancelPendingSend();
        ClearPendingImage(view);
        ClearInput(view);
        UpdateSendState();
    }

    internal void UpdatePickerClip(ChatDetailView view)
    {
        if (!IsCurrentChatView(view)
            || view.PickerContent.ActualWidth <= 0
            || view.PickerContent.ActualHeight <= 0)
        {
            return;
        }

        view.PickerContent.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, view.PickerContent.ActualWidth, view.PickerContent.ActualHeight),
        };
    }

    private void CancelChatViewRelease()
    {
        _chatReleaseGeneration++;
        _chatReleaseTimer?.Stop();
        _chatReleaseTimer = null;
    }

    private void ScheduleChatViewRelease(TimeSpan delay)
    {
        if (_chatView is null || Messages.ChatVisibility == Visibility.Visible)
        {
            return;
        }

        if (_chatReleaseTimer is not null)
        {
            return;
        }

        if (delay <= TimeSpan.Zero)
        {
            ReleaseChatViewNow();
            return;
        }

        int generation = ++_chatReleaseGeneration;
        DispatcherQueueTimer timer = DispatcherQueue.CreateTimer();
        _chatReleaseTimer = timer;
        timer.Interval = delay;
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (generation != _chatReleaseGeneration || !ReferenceEquals(_chatReleaseTimer, timer))
            {
                return;
            }

            _chatReleaseTimer = null;
            if (_chatView is { } view && Messages.ChatVisibility != Visibility.Visible)
            {
                ReleaseChatView(view);
            }
        };
        timer.Start();
    }

    private void ReleaseChatViewNow()
    {
        CancelChatViewRelease();
        if (_chatView is { } view)
        {
            ReleaseChatView(view);
        }
    }

    private void ReleaseChatView(ChatDetailView view)
    {
        if (!ReferenceEquals(_chatView, view) || view.IsReleased)
        {
            return;
        }

        StopChatViewRuntime(view);
        view.DetachForRelease();
        DetachFromPanelParent(view);
        _chatView = null;
        _chatViewPresented = false;

        Messages.ReleaseChatData();
        if (_chatFrameReady && !_chatFrameShowingChat && ChatFrame is not null)
        {
            ChatFrame.BackStack.Clear();
        }
    }

    private void StopChatViewRuntime(ChatDetailView view)
    {
        _chatBottomFollowActive = false;
        _chatBottomFollowCancelled = false;
        _chatDirectManipulating = false;
        _chatUserScrollDirection = 0;
        CancelChatViewRelease();
        StopFlash();
        StopJump();
        StopChatViewport();
        StopChatOlder();
        StopFollow();
        StopChatFill();
        _chatAutoLoadArmed = false;

        if (_chatScrollHookWatching)
        {
            view.MessageList.LayoutUpdated -= OnChatListLayoutUpdated;
            _chatScrollHookWatching = false;
        }

        if (_chatScroll is not null)
        {
            _chatScroll.ViewChanged -= OnChatScrollChanged;
            _chatScroll.DirectManipulationStarted -= OnChatDirectManipulationStarted;
            _chatScroll.DirectManipulationCompleted -= OnChatDirectManipulationCompleted;
            _chatScroll.RemoveHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnChatScrollWheel));
            _chatScroll.RemoveHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnChatScrollPointerPressed));
            _chatScroll.RemoveHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnChatScrollPointerReleased));
            _chatScroll = null;
        }

        _searchDebounceTimer?.Stop();
        _pickerMotion?.Stop();
        _pickerMotion = null;
        _pickerBarDragging = false;
        _renderedTab = null;
        _emojiBuilt = false;
        _renaming = null;
        _renameAnchor = null;
        ClearPendingChatState();
        AnimatedSticker.SetHostSuspended("messages-picker", true);
        view.HidePicker();
    }

    internal void OnChatDetailViewUnloaded(ChatDetailView view)
    {
        if (!ReferenceEquals(_chatView, view))
        {
            view.DetachForRelease();
            return;
        }

        if (Messages.ChatVisibility == Visibility.Visible)
        {
            return;
        }

        ReleaseChatView(view);
    }

    /// <summary>
    /// 右侧面板只有一扇：群信息 / 群成员列表 / 历史记录 / 单聊自动保存设置页互斥，共用第三列。
    /// 群信息/群成员由独立 Frame 的 Required 宿主页承接，历史页与自动保存设置页仍走 RightPaneFrame。
    /// 独立窗展开该列做分栏，主窗三页仍回 col0 整面覆盖（列宽恒 0）。
    /// </summary>
    private enum RightPanePage { None, GroupInfo, GroupMembers, History, AutoSave }
    private RightPanePage _rightPane = RightPanePage.None;
    private bool _rightPaneSyncing;

    private void ShowRightPane(RightPanePage page, bool syncVm = true)
    {
        _rightPane = page;
        _rightPaneSyncing = true;
        try
        {
            bool history = page == RightPanePage.History;
            bool autoSave = page == RightPanePage.AutoSave;
            if (page is RightPanePage.GroupInfo or RightPanePage.GroupMembers)
            {
                ShowGroupPanePage(page, animate: page == RightPanePage.GroupMembers);
                GroupPaneFrame.Visibility = Visibility.Visible;
                RightPaneFrame.Visibility = Visibility.Collapsed;
            }
            else if (history || autoSave)
            {
                GroupPaneFrame.Visibility = Visibility.Collapsed;
                RightPaneFrame.Visibility = Visibility.Visible;

                if (history && RightPaneFrame.Content is not ChatHistoryPanePage)
                {
                    // Page 声明 NavigationCacheMode=Required：Navigate 一次，之后切走切回都用缓存实例。
                    RightPaneFrame.Navigate(typeof(ChatHistoryPanePage));
                }

                if (history && RightPaneFrame.Content is ChatHistoryPanePage searchPage)
                {
                    // Required 缓存跨页存活：与自动保存设置页互切回来时别把事件挂两遍。
                    searchPage.TextHitRequested -= OnHistoryTextHit;
                    searchPage.MediaHitRequested -= OnHistoryMediaHit;
                    searchPage.ThumbRequested -= OnHistoryThumb;
                    searchPage.TextHitRequested += OnHistoryTextHit;
                    searchPage.MediaHitRequested += OnHistoryMediaHit;
                    searchPage.ThumbRequested += OnHistoryThumb;
                }
                else if (autoSave && RightPaneFrame.Content is not ChatAutoSaveSettingsPage)
                {
                    RightPaneFrame.Navigate(typeof(ChatAutoSaveSettingsPage));
                }

                if (autoSave && RightPaneFrame.Content is ChatAutoSaveSettingsPage settingsPage)
                {
                    // Page 是 Required 缓存，Navigate 只做一次；事件订阅一次，切走切回不重挂。
                    settingsPage.CloseRequested -= OnAutoSavePageClose;
                    settingsPage.CloseRequested += OnAutoSavePageClose;
                    settingsPage.SettingsRequested -= OnAutoSaveSettingsRequested;
                    settingsPage.SettingsRequested += OnAutoSaveSettingsRequested;
                }
            }

            // 单列 Frame 模式下，二级页开合不经过 VM 的 List/Chat 可见性通知：
            // 这里主动同步，打开时先收起聊天页，关闭时先把它放回滑出页的后面。
            ApplyDetachedMode();

            if (syncVm)
            {
                if (history)
                {
                    Messages.OpenHistorySearch();
                }
                else if (Messages.HistorySearchVisibility == Visibility.Visible)
                {
                    Messages.CloseHistorySearch();
                }
            }

            RightSplit.IsPaneOpen = page != RightPanePage.None;
        }
        finally
        {
            _rightPaneSyncing = false;
        }
    }

    /// <summary>
    /// 群信息与成员列表共用一扇独立 Frame：进入成员页压栈后从右滑入，返回时 GoBack
    /// 从左滑出。关闭整个右侧 Pane 后重开群信息，则无动画复位到第一页并清空返回栈。
    /// </summary>
    private void ShowGroupPanePage(RightPanePage page, bool animate)
    {
        bool toMembers = page == RightPanePage.GroupMembers;
        if (!toMembers)
        {
            if (GroupPaneFrame.CurrentSourcePageType == typeof(GroupInfoFramePage))
            {
                GroupPaneFrame.BackStack.Clear();
                return;
            }

            GroupPaneFrame.Navigate(
                typeof(GroupInfoFramePage),
                this,
                new SuppressNavigationTransitionInfo());
            GroupPaneFrame.BackStack.Clear();
            return;
        }

        if (GroupPaneFrame.CurrentSourcePageType != typeof(GroupInfoFramePage))
        {
            GroupPaneFrame.Navigate(
                typeof(GroupInfoFramePage),
                this,
                new SuppressNavigationTransitionInfo());
            GroupPaneFrame.BackStack.Clear();
        }

        NavigationTransitionInfo transition = animate
            ? new SlideNavigationTransitionInfo
            {
                Effect = SlideNavigationTransitionEffect.FromRight,
            }
            : new SuppressNavigationTransitionInfo();
        GroupPaneFrame.Navigate(typeof(GroupMemberListFramePage), this, transition);
    }

    /// <summary>VM 那侧的历史开关（点放大镜 / Esc / 换会话自动收）也回流到统一面板。</summary>
    private void ApplyHistorySearchMode()
    {
        if (_rightPaneSyncing) return;
        bool open = Messages.HistorySearchVisibility == Visibility.Visible;
        var target = open ? RightPanePage.History
                          : (_rightPane == RightPanePage.History ? RightPanePage.None : _rightPane);
        if (target != _rightPane || open)
        {
            ShowRightPane(target, syncVm: false);
        }
    }

    public event EventHandler? CloseRequested;

    /// <summary>点开聊天里的分享卡：把视频 id 与可选的评论上下文交给宿主去取详情/开详情页。</summary>
    public event EventHandler<ShareOpenEventArgs>? ShareOpenRequested;

    /// <summary>点群成员进主页：宿主拿着 ContentFrame 导航，控件手里没有 Frame。</summary>
    public event EventHandler<GroupMemberOpenEventArgs>? GroupMemberOpenRequested;

    /// <summary>「分享自动保存设置」入口：宿主把主窗切到 设置 → 消息 页，并定位到分享自动保存卡片。</summary>
    public event EventHandler? ShareAutoSaveSettingsRequested;

    /// <summary>群成员主页请求要带的是 sec_uid 与占位昵称，形状与评论区点人那一路一致。</summary>
    public sealed record GroupMemberOpenEventArgs(string SecUid, string Nickname);

    public async Task OpenAsync()
    {
        _suspended = false;
        Messages.SetPanelOpen(true);
        _chatView?.HidePicker();
        AnimatedSticker.SetSuspended(false);
        WirePush();
        await Messages.LoadAsync();

        // 收起期间进来的新消息没跟上：本来就贴着底就补一发。判据读当前视口，不记状态。
        if (IsChatAtBottom())
        {
            FollowChatBottom();
        }

        EnsureChatScrollHook();
        _chatAutoLoadArmed = Messages.ChatVisibility == Visibility.Visible;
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
        StopChatViewport();
        StopChatOlder();
        _chatAutoLoadArmed = false;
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
        _chatBottomFollowActive = false;
        _chatBottomFollowCancelled = false;
        _chatDirectManipulating = false;
        _chatUserScrollDirection = 0;
        CloseGroupPages();
        Messages.SetPanelOpen(false);
        Messages.CancelPendingWork();   // 先抬代：在飞的那几发回来就不许再动集合
        StopLiveUpdates();
        StopFollow();
        StopChatFill();
        StopChatOlder();
        _chatAutoLoadArmed = false;
        StopJump();   // 落点定时器也别留到下一屏：它每拍都在碰 ChatList
        _chatView?.HidePicker();
        AnimatedSticker.SetHostSuspended("messages-picker", true);
        StopFlash();
        AnimatedSticker.SetSuspended(true);
        Messages.FlushLocalArchives();
    }

    /// <summary>收起面板：聊天窗也一并收掉，下次打开回到会话列表。</summary>
    public void Close()
    {
        Suspend();
        Messages.CloseChat(deferDataRelease: true);
        ClearInput();
    }

    /// <summary>换号/退出：整块作废。长连接必须在这里收——上一号的连接留着，
    /// 下一次开面板会拿它收上一个人的消息。</summary>
    public void Reset()
    {
        Suspend();
        CancelPendingSend();
        ClearPendingChatState();
        Messages.StopPush();
        ClearInput();
        ReleaseChatViewNow();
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
        _chatHitGeneration++;
        _chatView?.HidePicker();
        CloseGroupPages();
        StopFlash();
        StopJump();   // 上一屏的落点定时器先作废，别追着旧行滚
        StopChatViewport();
        StopChatOlder();
        _chatBottomFollowActive = false;
        _chatBottomFollowCancelled = false;
        _chatUserScrollDirection = 0;
        _chatDirectManipulating = false;
        _chatAutoLoadArmed = false;
        if (Messages.ChatVisibility != Visibility.Visible)
        {
            RetireChatView();
        }
        Task opening = Messages.OpenChatAsync(row);
        int sessionVersion = Messages.CurrentChatSessionVersion;
        await opening;
        if (sessionVersion != Messages.CurrentChatSessionVersion
            || !string.Equals(Messages.CurrentChatConversationId, row.Conversation.Id, StringComparison.Ordinal))
        {
            return;
        }

        EnsureChatScrollHook();
        if (_chatBottomFollowCancelled)
        {
            _chatAutoLoadArmed = true;
            return;
        }

        FollowChatBottom();   // 进会话一律从最新一条开始
        StartChatFill();
    }

    internal void OnChatBackClick(object sender, RoutedEventArgs e)
    {
        _chatHitGeneration++;
        _chatView?.HidePicker();
        CloseGroupPages();
        StopFlash();
        StopChatViewport();
        StopChatOlder();
        _chatBottomFollowActive = false;
        _chatBottomFollowCancelled = false;
        _chatDirectManipulating = false;
        _chatAutoLoadArmed = false;
        Messages.CloseChat(deferDataRelease: true);
    }

    private void OnShareClick(object sender, RoutedEventArgs e)
    {
        string id;
        if (sender is FrameworkElement { Tag: ChatMessageRow shareRow })
        {
            if (shareRow.ShareRevealPending)
            {
                Messages.RevealShareMetadata(shareRow);
                return;
            }

            if (!shareRow.ShareClickable)
            {
                return;
            }

            id = shareRow.ShareVideoId;
        }
        else if (sender is FrameworkElement { Tag: string text })
        {
            id = text;
        }
        else
        {
            return;
        }

        if (id.Length == 0)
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

            context.Add(new SharedVideoRef(
                row.ShareVideoId, row.ReviewArgs, row.ShareTitle, row.ShareCoverUrl, row.ShareAuthorName));
            if (row.ShareVideoId == id)
            {
                review = row.ReviewArgs;
            }
        }

        ShareOpenRequested?.Invoke(this, new ShareOpenEventArgs(
            id, review, context, Messages.CurrentChatConversationId));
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
    internal void OnMergeBackClick(object sender, RoutedEventArgs e) => Messages.MergeBack();

    /// <summary>收起查看器：栈与已取回的行一起清掉，下一次点卡重新取。</summary>
    internal void OnMergeCloseClick(object sender, RoutedEventArgs e) => Messages.ExitMerge();

    /// <summary>
    /// 会话列表右上角「在独立窗口中打开」：用同一个 exe 带 --chat 拉起第二个进程——
    /// 独立 UI 线程、不共享主窗 Dispatcher（App.OnLaunched 那一支只开 ChatWindow）。
    /// 随即报 CloseRequested 收起主窗面板：两扇窗各有一条 IM 长连接，不收起同一条消息会收两遍。
    /// </summary>
    private void OnOpenWindowClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                App.Log("打开独立窗失败：拿不到 exe 路径");
                return;
            }

            Process.Start(new ProcessStartInfo(exe, "--chat") { UseShellExecute = false });
            App.Log("已拉起聊天独立窗");
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            App.Log("打开独立窗失败：" + ex.Message);
        }
    }

    internal void OnPanelCloseClick(object sender, RoutedEventArgs e)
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
    internal void OnHistorySearchClick(object sender, RoutedEventArgs e)
    {
        ShowRightPane(RightPanePage.History);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (RightPaneFrame.Content is ChatHistoryPanePage searchPage)
            {
                searchPage.FocusSearch();
            }
        });
    }

    /// <summary>
    /// 聊天头「更多」：群聊进整面群信息页；单聊进通用设置页（消息免打扰、置顶聊天与分享自动保存）。
    /// 两页都是二级页，开时把聊天窗让位，避免透明面板透出底下的消息文字。
    /// </summary>
    internal async void OnGroupMoreClick(object sender, RoutedEventArgs e)
    {
        if (!Messages.ChatIsGroup)
        {
            // 页实例常驻复用，进页前把当前会话的免打扰/置顶通知一发，绑定才会读到新会话的值。
            Messages.RefreshGroupInfo();
            Messages.SetGroupPageOpen(true);
            ShowRightPane(RightPanePage.AutoSave);
            return;
        }

        Messages.RefreshGroupInfo();
        RebindGroupMemberSource();
        Messages.SetGroupPageOpen(true);
        ShowRightPane(RightPanePage.GroupInfo);
        try
        {
            await Messages.EnsureGroupMembersAsync();
            RebindGroupMemberSource();
        }
        catch (Exception ex)
        {
            App.Log("MSG 群成员页打开失败 · " + ex.Message);
        }
    }

    /// <summary>单聊「更多」那扇设置页的返回：与群信息页同一套让位收尾。</summary>
    private void OnAutoSavePageClose()
    {
        ShowRightPane(RightPanePage.None);
        Messages.SetGroupPageOpen(false);
    }

    private void OnAutoSaveSettingsRequested() =>
        ShareAutoSaveSettingsRequested?.Invoke(this, EventArgs.Empty);

    private void OnGroupAutoSaveSettingsClick(object sender, RoutedEventArgs e) =>
        ShareAutoSaveSettingsRequested?.Invoke(this, EventArgs.Empty);

    private void OnGroupInfoBackClick(object sender, RoutedEventArgs e)
    {
        ShowRightPane(RightPanePage.None);
        Messages.SetGroupPageOpen(false);
    }

    private void OnGroupMemberListClick(object sender, RoutedEventArgs e) =>
        ShowGroupMemberListPage();

    /// <summary>
    /// 第一层成员格点成员进二级成员页；点「邀请成员」则打开邀请弹层。
    /// 二级页只有一个分组 ListView，等集合铺好后滚到点中的那一行。
    /// </summary>
    private void OnGroupMemberTileClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GroupMemberTile tile })
        {
            return;
        }

        if (tile.IsInvite)
        {
            OnGroupAddMemberClick(sender, e);
            return;
        }

        _pendingGroupMemberUid = tile.Uid;
        ShowGroupMemberListPage();
    }

    private void ShowGroupMemberListPage()
    {
        RebindGroupMemberSource();
        Messages.SetGroupPageOpen(true);
        ShowRightPane(RightPanePage.GroupMembers);
        if (_pendingGroupMemberUid.Length == 0)
        {
            return;
        }

        string uid = _pendingGroupMemberUid;
        _pendingGroupMemberUid = string.Empty;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (Messages.GroupMemberTiles
                    .Select(static tile => tile.Member)
                    .FirstOrDefault(member => member is not null && member.Uid == uid) is { } target)
            {
                GroupMemberList.ScrollIntoView(target);
            }
        });
    }

    /// <summary>
    /// 官方分组写法：每次把已经填好成员的组列表整体交给 CollectionViewSource。
    /// 不往空 ObservableCollection 里逐组追加，避免分组视图在“先建空组、后填行”时不刷新。
    /// </summary>
    private void RebindGroupMemberSource()
    {
        IReadOnlyList<GroupMemberGroup> groups = Messages.CreateGroupMemberGroups();
        GroupMemberCVS.Source = groups;
        if (GroupMemberCVS.View is { } view)
        {
            GroupMemberList.ItemsSource = view;
        }
    }

    private void OnGroupMemberListBackClick(object sender, RoutedEventArgs e)
    {
        if (GroupPaneFrame.CanGoBack
            && GroupPaneFrame.BackStack[^1].SourcePageType == typeof(GroupInfoFramePage))
        {
            _rightPane = RightPanePage.GroupInfo;
            GroupPaneFrame.GoBack(new SlideNavigationTransitionInfo
            {
                Effect = SlideNavigationTransitionEffect.FromLeft,
            });
            return;
        }

        ShowRightPane(RightPanePage.GroupInfo);
    }

    /// <summary>
    /// 二级成员页整行可点：点谁进谁的主页。sec_uid 缺着就先补一发资料映射（群里第一眼
    /// 常只有 uid），拿到的是空串说明连映射都没认出来，落日志不跳。
    /// </summary>
    private async void OnGroupMemberItemClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is not GroupMemberItem member || member.Uid.Length == 0)
        {
            return;
        }

        try
        {
            string secUid = await Messages.EnsureGroupMemberSecUidAsync(member.Uid);
            if (secUid.Length == 0)
            {
                App.Log("MSG 群成员进主页缺 sec_uid · " + member.Name);
                return;
            }

            GroupMemberOpenRequested?.Invoke(this, new GroupMemberOpenEventArgs(secUid, member.Name));
        }
        catch (Exception ex)
        {
            App.Log("MSG 群成员进主页失败 · " + ex.Message);
        }
    }

    private string _pendingGroupMemberUid = string.Empty;

    private void CloseGroupPages()
    {
        _pendingGroupMemberUid = string.Empty;
        // 历史搜索与群页都是聊天区的替代视图：换会话/返回/收面板时一并让位回聊天窗。
        Messages.CloseHistorySearch();
        ShowRightPane(RightPanePage.None);
        Messages.SetGroupPageOpen(false);
    }

    private bool _groupSettingUiSyncing;

    private async void OnGroupMuteToggled(object sender, RoutedEventArgs e)
    {
        if (_groupSettingUiSyncing || sender is not ToggleSwitch toggle
            || toggle.IsOn == Messages.ChatGroupMuted)
        {
            return;
        }

        _groupSettingUiSyncing = true;
        try
        {
            await Messages.SetGroupMutedAsync(toggle.IsOn);
        }
        finally
        {
            _groupSettingUiSyncing = false;
        }
    }

    private async void OnGroupPinToggled(object sender, RoutedEventArgs e)
    {
        if (_groupSettingUiSyncing || sender is not ToggleSwitch toggle
            || toggle.IsOn == Messages.ChatGroupPinned)
        {
            return;
        }

        _groupSettingUiSyncing = true;
        try
        {
            await Messages.SetGroupPinnedAsync(toggle.IsOn);
        }
        finally
        {
            _groupSettingUiSyncing = false;
        }
    }

    private async void OnGroupAddMemberClick(object sender, RoutedEventArgs e)
    {
        if (!Messages.GroupAddMemberEnabled)
        {
            await ShowGroupInfoAsync("邀请成员", "群成员已满时请先移除成员，或换一个群。");
            return;
        }

        Messages.PrepareGroupInviteCandidates();
        if (Resources["GroupInviteDialog"] is not ContentDialog dialog)
        {
            return;
        }

        dialog.XamlRoot = XamlRoot;
        var root = dialog.Content as FrameworkElement;
        var list = root?.FindName("GroupInviteList") as ListView;
        var empty = root?.FindName("GroupInviteEmpty") as TextBlock;
        if (list is not null)
        {
            list.ItemsSource = Messages.GroupInviteCandidates;
            list.SelectedItems.Clear();
        }

        if (empty is not null)
        {
            empty.Visibility = Messages.GroupInviteCandidates.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        dialog.IsPrimaryButtonEnabled = Messages.GroupInviteCandidates.Count > 0;
        ContentDialogResult result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary || list is null)
        {
            return;
        }

        string[] uids = [.. list.SelectedItems.OfType<GroupInviteCandidate>().Select(static c => c.Uid)];
        if (uids.Length == 0)
        {
            await ShowGroupInfoAsync("邀请成员", "请至少选择一位联系人。");
            return;
        }

        bool ok = await Messages.AddGroupMembersAsync(uids);
        if (!ok)
        {
            await ShowGroupInfoAsync("邀请成员", Messages.GroupSettingsStatus);
        }
    }

    private async void OnGroupReportClick(object sender, RoutedEventArgs e) =>
        await ShowGroupInfoAsync("举报群聊", "请到抖音移动端举报。网页版群聊暂不提供举报提交入口。");

    private async void OnGroupLeaveClick(object sender, RoutedEventArgs e)
    {
        if (Resources["LeaveGroupDialog"] is not ContentDialog dialog)
        {
            return;
        }

        dialog.XamlRoot = XamlRoot;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        bool ok = await Messages.LeaveGroupAsync();
        if (!ok)
        {
            await ShowGroupInfoAsync("退出群聊", Messages.GroupSettingsStatus);
            return;
        }

        CloseGroupPages();
    }

    private async Task ShowGroupInfoAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 340,
            },
            CloseButtonText = "我知道了",
            DefaultButton = ContentDialogButton.Close,
        };
        await dialog.ShowAsync();
    }

    /// <summary>Page 抛上来的三条历史事件：落点仍是这一份 OpenHitAsync，缩略图账也留在宿主。</summary>
    private void OnHistoryTextHit(MessageSearchHit hit) =>
        _ = OpenHitAsync(hit.ConversationId, hit.ServerId, () => Messages.OpenHistoryHitAsync(hit));

    private void OnHistoryMediaHit(HistoryMediaItem item) =>
        _ = OpenHitAsync(item.ConversationId, item.ServerId, () => Messages.OpenHistoryMediaHitAsync(item));

    private void OnHistoryThumb(string path, HistoryMediaItem item)
    {
        if (_mediaPathLogged < MediaPathLogCap)
        {
            _mediaPathLogged++;
            App.Log($"MSG 历史缩略图 {path} id={item.ServerId}");
        }

        item.EnsureThumbnail();
    }

    private const int MediaPathLogCap = 6;
    private int _mediaPathLogged;
    private int _chatHitGeneration;

    /// <summary>
    /// 文字命中与缩略图格的共同收尾：收起面板、按锚点重开这一屏，再滚到那一行并点高亮。
    /// 两条入口只差"从哪个对象取 server id"以及交给 ViewModel 的是哪一份命中，其余逐字相同。
    /// 铺出来的屏必须包含同一条消息 ID，确认后才执行定位与高亮。
    /// </summary>
    private async Task OpenHitAsync(string conversationId, long serverId, Func<Task> reopen)
    {
        int generation = ++_chatHitGeneration;
        int sessionVersion = 0;
        _chatBottomFollowActive = false;
        _chatBottomFollowCancelled = true;
        _chatUserScrollDirection = 0;
        _chatDirectManipulating = false;
        StopChatViewport();
        StopJump();
        StopChatOlder();
        _chatAutoLoadArmed = false;
        StopFlash();
        try
        {
            Task opening = reopen();
            sessionVersion = Messages.CurrentChatSessionVersion;
            await opening;
            if (generation != _chatHitGeneration
                || sessionVersion != Messages.CurrentChatSessionVersion
                || !string.Equals(Messages.CurrentChatConversationId, conversationId, StringComparison.Ordinal))
            {
                return;
            }

            if (Messages.ChatRows.FirstOrDefault(r => r.ServerId == serverId) is { } target)
            {
                JumpToChatRow(target, () => FlashRowByServerId(target));
                return;
            }

            App.Log($"MSG 命中不在这一屏 · server={serverId} · 行数={Messages.ChatRows.Count}");
            Messages.ReportChatNavigationFailure("聊天记录已不在可定位的范围内");
        }
        finally
        {
            if (generation == _chatHitGeneration
                && sessionVersion == Messages.CurrentChatSessionVersion
                && string.Equals(Messages.CurrentChatConversationId, conversationId, StringComparison.Ordinal))
            {
                EnsureChatScrollHook();
                _chatAutoLoadArmed = true;
            }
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
        _chatView?.HidePicker();
        if (hit.Row is not { } row)
        {
            // 调用方已经拦过这一档；留一道保险，别把 null 带进 OpenChatAsync。
            App.Log($"MSG 命中会话已不在列表 · cid={hit.ConversationId}");
            return Task.CompletedTask;
        }

        return OpenHitAsync(
            hit.ConversationId,
            hit.ServerId,
            () => Messages.OpenChatAsync(row, hit.SortUs, hit.ServerId));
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

        JumpToChatRow(target, () => FlashRowByServerId(target));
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
    /// <c>ChatRowContainer</c> 的 <c>Flashed</c> 状态里，这里只把那个容器从 Normal 切到 Flashed。
    /// 状态挂在列表项容器上而不是会话行里，是因为 WinUI 3 的 <see cref="VisualStateManager.GoToState"/>
    /// 只接受 <see cref="Control"/>（包内 metadata 实测只有 GoToState(Control,…)、没有 UWP 的
    /// GoToElementState），而会话行的根是 Grid；<see cref="ChatRowContainer"/> 本身就是 Control。
    /// 先落一次 Normal：已经在 Flashed 的容器再切一次不会重播。
    /// </summary>
    private void FlashRow(ChatMessageRow target)
    {
        StopFlash();

        if (ContainerForChatRow(target) is not ChatRowContainer item)
        {
            App.Log("MSG 高亮失败 · 容器不在（虚拟化还没 realize 这一行）");
            return;
        }

        VisualStateManager.GoToState(item, "Normal", false);
        VisualStateManager.GoToState(item, "Flashed", true);
        _flashedItem = item;
    }

    private void FlashRowByServerId(ChatMessageRow original)
    {
        ChatMessageRow target = original.ServerId > 0
            ? Messages.ChatRows.FirstOrDefault(row => row.ServerId == original.ServerId) ?? original
            : original;
        FlashRow(target);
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
    internal void OnEmojiClick(object sender, RoutedEventArgs e)
    {
        if (_chatView is not { } view)
        {
            return;
        }

        if (view.PickerMenu.IsOpen)
        {
            view.PickerMenu.Hide();
            return;
        }

        ApplyPickerHeight(view);
        FlyoutBase.ShowAttachedFlyout(view.Input);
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
    private void ApplyPickerHeight(ChatDetailView view) =>
        SetPickerContentHeight(view, AppSettings().PickerHeight);

    private static double PickerContentHeight(ChatDetailView view) =>
        view.PickerPanel.Height - PickerChrome;

    private void SetPickerContentHeight(ChatDetailView view, double want) =>
        view.PickerPanel.Height = ClampedPickerHeight(want) + PickerChrome;

    // 这里必须写全 Models.AppSettings：本文件有一枚同名方法 AppSettings()，裸写 AppSettings.X 会撞成 CS0119
    private double ClampedPickerHeight(double want) =>
        Math.Clamp(want, Models.AppSettings.PickerMinHeight, Models.AppSettings.PickerMaxHeight);

    internal void OnPickerBarPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_chatView is not { } view)
        {
            _pickerBarDragging = false;
            return;
        }

        _pickerDragStartY = e.GetCurrentPoint(null).Position.Y;
        _pickerDragStartHeight = PickerContentHeight(view);
        _pickerBarDragging = view.PickerBar.CapturePointer(e.Pointer);
    }

    internal void OnPickerBarMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_pickerBarDragging || _chatView is not { } view)
        {
            return;
        }

        // 面板挂在输入框上方，长高是往上顶，所以指针往上走（Y 变小）＝高度变大
        double y = e.GetCurrentPoint(null).Position.Y;
        SetPickerContentHeight(view, _pickerDragStartHeight + (_pickerDragStartY - y));
    }

    internal void OnPickerBarReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_pickerBarDragging || _chatView is not { } view)
        {
            _pickerBarDragging = false;
            return;
        }

        _pickerBarDragging = false;
        view.PickerBar.ReleasePointerCapture(e.Pointer);
        AppSettings().PickerHeight = PickerContentHeight(view);   // 只由真拖过这一下写（与页签记忆同口径）
    }

    /// <summary>指针被别处抢走（切窗口、被系统打断）：只断手感，不改已落定的高度。这枚事件是老式 PointerEventHandler，参数就是 PointerRoutedEventArgs。</summary>
    internal void OnPickerBarCaptureLost(object sender, PointerRoutedEventArgs e) => _pickerBarDragging = false;

    /// <summary>Flyout 打开：把页签摆回上一次停的那一格，并按那一格取数据。
    /// 摆位与取数都走 <see cref="SelectTabAsync"/> 这一双手，不另开第二条刷新路。</summary>
    internal async void OnPickerFlyoutOpened(object? sender, object e)
    {
        if (_chatView is not { } view || !ReferenceEquals(sender, view.PickerMenu))
        {
            return;
        }

        // 这枚弹层的 Opened 已被本处理器占住，主题补色写在最前面
        App.ApplyFlyoutTheme(sender!, e);
        AnimatedSticker.SetHostSuspended("messages-picker", false);
        await SelectTabAsync(view, TabFromSettings(view, AppSettings()), remember: false);
    }

    /// <summary>弹层挂在独立顶层、不跟着主窗根元素的运行期主题翻，开一次补一次（算法在 App.ApplyFlyoutTheme）。</summary>
    private void ThemeRefresh_Opened(object sender, object e) => App.ApplyFlyoutTheme(sender, e);

    private static ViewModels.AppSettingsViewModel AppSettings() =>
        ((App)Application.Current).ViewModel.AppSettingsVM;

    /// <summary>设置里那一枚键对应屏上哪一格；认不出的一律回表情格（设置那头也有一道同样的白名单）。</summary>
    private static SelectorBarItem TabFromSettings(ChatDetailView view, ViewModels.AppSettingsViewModel settings) =>
        settings.PickerTab switch
    {
        "Recent" => view.RecentStickerTabItem,
        "Favorite" => view.FavoriteStickerTabItem,
        "Trending" => view.TrendingStickerTabItem,
        "Search" => view.SearchStickerTabItem,
        _ => view.EmojiTabItem,
    };

    /// <summary>只有用户亲手点页签这一下才写记忆（与评论面板开合同一条口径：程序摆位不写）。
    /// 盘上的键就是贴纸来源那枚枚举的名字（Recent / Favorite / Trending / Search）再加表情格的 "Emoji"——
    /// <b>改 <see cref="StickerSource"/> 的成员名等于改盘上的键</b>，要配套迁移。</summary>
    private void RememberTab(ChatDetailView view, SelectorBarItem item) =>
        AppSettings().PickerTab = ReferenceEquals(item, view.EmojiTabItem)
            ? "Emoji"
            : StickerSourceOf(view, item).ToString();

    /// <summary>这一格对应表情包哪一个来源；认不出的都按热门（表情格不走这条路，见 <see cref="RenderTabAsync"/>）。</summary>
    private static StickerSource StickerSourceOf(ChatDetailView view, SelectorBarItem item)
    {
        if (ReferenceEquals(item, view.RecentStickerTabItem))
        {
            return StickerSource.Recent;
        }

        if (ReferenceEquals(item, view.FavoriteStickerTabItem))
        {
            return StickerSource.Favorite;
        }

        if (ReferenceEquals(item, view.SearchStickerTabItem))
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

    internal void OnPickerTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_chatView is not { } view
            || !ReferenceEquals(sender, view.PickerTabsBar)
            || !view.PickerMenu.IsOpen
            || _pickerSetting)
        {
            return;
        }

        // 只认 SelectorBar 自己那一面：item 的 IsSelected 不作数（两枚同时亮就是这么来的）。
        SelectorBarItem? tab = sender.SelectedItem as SelectorBarItem;

        // 弹层首次显示时 SelectorBar 会补发一发 SelectionChanged，而且它比 Flyout.Opened 还早
        // （10-29 实测早 131ms），带的是 XAML 里钉死的那格＝表情。那一发不是用户点的：屏上本来就已经
        // 是表情，所以按"同值早退"挡掉。没上过屏时把 _renderedTab 当表情看，少了这一层它就会冒充手点
        // 把记忆顶成 Emoji——重启后第一页掉回表情正是这条（数字：存=Favorite → 那一发之后 存=Emoji）。
        if (tab is null || ReferenceEquals(tab, _renderedTab ?? view.EmojiTabItem))
        {
            return;
        }

        _ = SelectTabAsync(view, tab, remember: true);
    }

    /// <summary>兜底：个别情况下第一次点击只落到焦点、没提交选择。这一发是用户真点的，所以照写记忆。</summary>
    internal void OnPickerTabItemTapped(object sender, TappedRoutedEventArgs e)
    {
        if (_chatView is not { } view || !view.PickerMenu.IsOpen || _pickerSetting)
        {
            return;
        }

        if (sender is SelectorBarItem item && !ReferenceEquals(view.PickerTabsBar.SelectedItem, item))
        {
            _ = SelectTabAsync(view, item, remember: true);
        }
    }

    /// <summary>摆页签并按那一格取数。<b>选中只写 <c>SelectorBar.SelectedItem</c> 这一面</b>——
    /// 往 item 的 <c>IsSelected</c> 上写，页签栏不认，还会留下"两枚同时亮、SelectedItem 是空的"那种场面，
    /// 读回来就掉进默认那一格（10-29 探针实测）。这一路自己抬起的那发 SelectionChanged 由
    /// <see cref="_pickerSetting"/> 挡回去，所以同一拍只刷一遍；<see cref="_renderedTab"/> 是第二道夹，
    /// 管事件晚一拍才抬的情况。</summary>
    private async Task SelectTabAsync(ChatDetailView view, SelectorBarItem tab, bool remember)
    {
        if (!IsCurrentChatView(view))
        {
            return;
        }

        SelectorBarItem? previous = _renderedTab;
        bool animate = previous is not null;
        bool forward = PickerTabIndex(view, tab) >= PickerTabIndex(view, previous ?? view.EmojiTabItem);

        _pickerSetting = true;
        try
        {
            view.PickerTabsBar.SelectedItem = tab;
        }
        finally
        {
            _pickerSetting = false;
        }

        _renderedTab = tab;
        if (remember)
        {
            RememberTab(view, tab);
        }

        await RenderTabAsync(view, tab, animate, forward);
    }

    private static int PickerTabIndex(ChatDetailView view, SelectorBarItem tab)
    {
        if (ReferenceEquals(tab, view.EmojiTabItem))
        {
            return 0;
        }

        if (ReferenceEquals(tab, view.RecentStickerTabItem))
        {
            return 1;
        }

        if (ReferenceEquals(tab, view.FavoriteStickerTabItem))
        {
            return 2;
        }

        if (ReferenceEquals(tab, view.TrendingStickerTabItem))
        {
            return 3;
        }

        return ReferenceEquals(tab, view.SearchStickerTabItem) ? 4 : 0;
    }

    private void ResetPickerMotion(ChatDetailView view)
    {
        _pickerMotion?.Stop();
        _pickerMotion = null;
        view.EmojiScroll.Opacity = 1;
        view.StickerPanel.Opacity = 1;
        view.EmojiShift.X = 0;
        view.StickerShift.X = 0;
    }

    private async Task RenderTabAsync(ChatDetailView view, SelectorBarItem tab, bool animate, bool forward)
    {
        if (!IsCurrentChatView(view))
        {
            return;
        }

        bool emoji = ReferenceEquals(tab, view.EmojiTabItem);
        FrameworkElement incoming = emoji ? view.EmojiScroll : view.StickerPanel;
        FrameworkElement outgoing = emoji ? view.StickerPanel : view.EmojiScroll;
        bool crossFade = animate && outgoing.Visibility == Visibility.Visible;

        ResetPickerMotion(view);
        incoming.Visibility = Visibility.Visible;
        if (crossFade)
        {
            UpdatePickerClip(view);
            _pickerMotion = TabPaneMotion.Slide(
                incoming,
                TabPaneMotion.ShiftOf(incoming),
                outgoing,
                TabPaneMotion.ShiftOf(outgoing),
                view.PickerContent.ActualWidth,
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
            await ShowEmojiAsync(view);
        }
        else
        {
            await Messages.ShowStickerPaneAsync(StickerSourceOf(view, tab));
        }
    }

    internal async void OnStickerMoreClick(object sender, RoutedEventArgs e) =>
        await Messages.LoadMoreStickersAsync();

    /// <summary>搜索框提交＝按<b>当前那一格</b>分流，防抖到期与回车走同一双手（回车只是不等防抖）：
    /// 「表情」＝在已装好的官方表情表里本地滤（官方没有关键词端点，一次给全 214 条，见 <see cref="ApplyEmojiFilter"/>）；
    /// 其余四格里有词＝切到「搜索」那一格发官方那一发，外加按自己起的名字搜本机那本账。
    /// 最近/收藏/热门那三格不吃这个词，照旧各自显示自己的列表——571/596 枚收藏连名字都没有，
    /// 拿关键词去滤它们基本滤不出东西，反而看着像坏了。</summary>
    private async Task SubmitPickerSearchAsync(ChatDetailView view)
    {
        if (!IsCurrentChatView(view))
        {
            return;
        }

        string word = view.PickerSearch.Text.Trim();

        if (ReferenceEquals(_renderedTab, view.EmojiTabItem))
        {
            // 空词也要理：那意味着"把整张表铺回来"
            await ShowEmojiAsync(view);
            return;
        }

        if (word.Length == 0)
        {
            return;   // 贴纸这一侧空词没得搜，别把人从当下那一格甩到搜索格
        }

        Messages.SetSearchKeyword(word);

        // 是搜索框把人送到搜索那一格的，不是他手点页签 → 按口径不写进"上次那一格"。
        await SelectTabAsync(view, view.SearchStickerTabItem, remember: false);
    }

    internal async void OnPickerSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        e.Handled = true;
        _searchDebounceTimer?.Stop();   // 立刻提交，顺手掐掉还在排队的那一发
        if (_chatView is { } view)
        {
            await SubmitPickerSearchAsync(view);
        }
    }

    /// <summary>弹层开着 AllowFocusOnInteraction（不然搜索框打不进字），点里面就会把焦点从主输入框拿走；
    /// 关掉时把焦点还回去，"选完表情接着打字"才不断。还在排队的防抖也一起掐掉：面板都关了，那一发没有读者。</summary>
    internal void OnPickerFlyoutClosed(object? sender, object e)
    {
        AnimatedSticker.SetHostSuspended("messages-picker", true);
        _searchDebounceTimer?.Stop();
        if (_chatView is { } view && ReferenceEquals(sender, view.PickerMenu))
        {
            view.Input.Focus(FocusState.Programmatic);
        }
    }

    internal async void OnStickerClick(object sender, RoutedEventArgs e)
    {
        if (_chatView is null)
        {
            return;
        }

        if (sender is Button { Tag: string id }
            && Messages.StickerItems.FirstOrDefault(s => s.Id == id) is { } item)
        {
            await SendStickerAsync(item.Sticker);
        }
    }

    internal async void OnStickerFavoriteClick(object sender, RoutedEventArgs e)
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
    internal void OnChatRowContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (_suspended || _chatView is not { } view || args.OriginalSource is not DependencyObject origin)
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

        FrameworkElement anchor = ChatRowContainerOf(origin) ?? view.MessageList;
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
    /// 下载这一行：视频分享卡先取一次详情（播放链与清晰度档位都在里面），再走「下载视频」
    /// 对话框挑清晰度与保存位置；图片没有清晰度可言，仍旧挑个文件夹直接存服务端那张原图
    /// （私信图片是密文，解不开的不落盘）。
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
            return;
        }

        _savingChat = true;
        try
        {
            if (row.Kind == ChatKind.Photo)
            {
                await SaveChatPhotoAsync(row);
                return;
            }

            Contracts.VideoCard? card =
                await Task.Run(() => Douyin.Feed.VideoDetailAsync(row.ShareVideoId, CancellationToken.None));
            if (card is null || card.Play.Length == 0)
            {
                return;
            }

            // 长文没有可下载的媒体文件；图文帖没有清晰度档位（Play 是 imagepost:// 那串图），
            // 直接走「只选位置」的图文模式，逐张存图。
            if (card.Play.StartsWith("article://", StringComparison.Ordinal))
            {
                return;
            }

            // 和视频页右键「保存视频」同一张对话框：档位表、默认选中、上次目录全由 VM 那边管。
            DownloadDialogViewModel vm = card.Play.StartsWith("imagepost://", StringComparison.Ordinal)
                ? DownloadDialogViewModel.ForImagePost(card.Play, card.Desc, "抖音", card.Id, AppSettings().DownloadFolder)
                : DownloadDialogViewModel.ForVideo(
                    card.Qualities, card.Play, card.Play, card.DurationMs, card.Desc, "抖音", card.Id,
                    AppSettings().DownloadFolder);
            if (!vm.IsImagePost && vm.Options.Count == 0)
            {
                return;
            }

            if (vm.IsImagePost && vm.ImageUrls.Count == 0)
            {
                return;
            }

            var dialog = new DownloadDialog(vm)
            {
                // UserControl 里弹对话框必须显式给 XamlRoot；主题在 ShowAsync 之前刷一次。
                XamlRoot = XamlRoot,
                RequestedTheme = App.GetPopupTheme(),
            };

            ContentDialogResult result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary)
            {
                return;
            }

            // 用户挑过的目录记住（与视频页右键那枚共用同一格），下一发默认还落这里。
            AppSettings().DownloadFolder = vm.FolderPath;

            if (vm.IsImagePost)
            {
                await SaveChatImagesAsync(vm);
                return;
            }

            if (vm.Selected is not { } choice)
            {
                return;
            }

            string path = DiskSave.UniquePath(vm.FolderPath, vm.BaseName, ".mp4");
            // 进度与取消挂在顶栏那张下载进度表上，不写在会话状态行里（一次只存一句话会被下一条冲掉）。
            DownloadJob job = DownloadTracker.Begin(Path.GetFileName(path));
            var progress = new Progress<DownloadTick>(job.Report);

            try
            {
                await HttpRangeStream.DownloadToFileAsync(choice.Url, path, progress, job.Token);
                job.Finish(path);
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
        }
        finally
        {
            _savingChat = false;
        }
#endif
    }

#if !HAS_UNO
    /// <summary>
    /// 聊天里的图文帖存盘：一张一张按序落盘，每张单独挂一行下载账（各自能取消）。
    /// 文件名照「标题 - id」起，图不止一张时后面挂序号；扩展名按地址尾段认，认不出退 .jpg。
    /// </summary>
    private async Task SaveChatImagesAsync(DownloadDialogViewModel vm)
    {
        int count = vm.ImageUrls.Count;
        for (int i = 0; i < count; i++)
        {
            string url = vm.ImageUrls[i];
            string ext = ImageExtOf(url);
            string baseName = count > 1 ? vm.BaseName + " (" + (i + 1) + ")" : vm.BaseName;
            string path = DiskSave.UniquePath(vm.FolderPath, baseName, ext);
            DownloadJob job = DownloadTracker.Begin(Path.GetFileName(path));
            var progress = new Progress<DownloadTick>(job.Report);

            try
            {
                await HttpRangeStream.DownloadToFileAsync(url, path, progress, job.Token);
                job.Finish(path);
            }
            catch (Exception ex)
            {
                job.Fail(ex.Message);
                throw;
            }
        }
    }

    /// <summary>
    /// 聊天图片存盘：服务端那张原图的签名地址（加密的先用 skey 解开），落用户挑的文件夹。
    /// 图片没有清晰度档位，所以不进「下载视频」对话框——那枚的档位表对一张图没有意义。
    /// </summary>
    private async Task SaveChatPhotoAsync(ChatMessageRow row)
    {
        string url = row.PhotoSourceUrl;
        string title = "抖音图片";
        string tail = row.ServerId.ToString();
        string ext = ImageExtOf(url);
        byte[]? plainBytes = null;

        if (ImImageCrypto.HasKey(row.PhotoSkey))
        {
            // 私信图片的地址取回来是密文（钥匙在正文 skey 里），照原样流式存会落一张打不开的"图"。
            // 先解开落到本地缓存，再从那儿搬去用户挑的文件夹——文件名里的扩展名是按文件头认的。
            plainBytes = await ImImageCache.ResolveBytesAsync(
                url, row.PhotoSkey, CancellationToken.None, row.PhotoMd5, verifyContent: true);
            if (plainBytes is null)
            {
                return;
            }

            ext = ImImageCache.ExtOf(plainBytes);
        }

        DownloadJob job = DownloadTracker.Begin(DiskSave.SafeBaseName(title, "抖音", tail) + ext);
        var progress = new Progress<DownloadTick>(job.Report);

        try
        {
            string? saved = plainBytes is null
                ? await DiskSave.SaveFromUrlAsync(
                    XamlRoot, url, title, tail, ext, true, progress, job.Token)
                : await DiskSave.SaveFromBytesAsync(XamlRoot, plainBytes, title, tail, ext, true);
            if (saved is null)
            {
                DownloadTracker.Drop(job);   // 文件夹没选：这行没意义，别留在屏上
            }
            else
            {
                job.Finish(saved);
            }
        }
        catch (Exception ex)
        {
            job.Fail(ex.Message);
            throw;
        }
    }
#endif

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
            item.Click += async (_, _) => await Messages.ForwardRowAsync(row, target.Conversation!, target.Name);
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
    internal void OnForwardSelectedClick(object sender, RoutedEventArgs e) => ShowForwardTargetPicker(
        sender, static (m, conv, name) => m.ForwardSelectedAsync(conv, name), "转不了");

    /// <summary>命令条上的「合并转发」：目标清单与逐条转发同一份来源，但走 136 那一发——
    /// 一张「聊天记录」卡，不是 N 条散消息，所以是另一颗按钮而不是转发的一项。</summary>
    internal void OnMergeForwardSelectedClick(object sender, RoutedEventArgs e) => ShowForwardTargetPicker(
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
            item.Click += async (_, _) => await pick(Messages, target.Conversation!, target.Name);
            menu.Items.Add(item);
        }

        menu.ShowAt(anchor);
    }

    /// <summary>引用条上那颗 X：撤掉这一发的引用，输入框回到普通发送。</summary>
    internal void OnReplyCancelClick(object sender, RoutedEventArgs e) => Messages.CancelReply();

    /// <summary>命令条上的「删除」：把勾上的那几条从自己这一侧删掉（一条一发，服务端没有批量口）。</summary>
    internal async void OnDeleteSelectedClick(object sender, RoutedEventArgs e) => await Messages.DeleteSelectedAsync();

    /// <summary>命令条上的「取消」：退出多选模式，勾选账本清空。</summary>
    internal void OnSelectCancelClick(object sender, RoutedEventArgs e) => Messages.ExitSelect();

    /// <summary>从命中元素往上找这一行的 <see cref="ChatMessageRow"/>：列表项容器里的元素 DataContext
    /// 就是那一行；走到 ChatList 还没找到就当没命中（不拿面板级的 DataContext 凑）。</summary>
    private ChatMessageRow? ChatRowOf(DependencyObject origin)
    {
        ItemsRepeater? list = _chatView?.MessageList;
        if (list is null)
        {
            return null;
        }

        for (DependencyObject? o = origin; o is not null; o = VisualTreeHelper.GetParent(o))
        {
            if (o is FrameworkElement { DataContext: ChatMessageRow row })
            {
                return row;
            }

            if (ReferenceEquals(o, list))
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>菜单的锚点用整行的容器（贴着那一行出，而不是贴着指针命中的那颗字）；摸不到容器退回列表。</summary>
    private FrameworkElement? ChatRowContainerOf(DependencyObject origin)
    {
        ItemsRepeater? list = _chatView?.MessageList;
        if (list is null)
        {
            return null;
        }

        for (DependencyObject? o = origin; o is not null; o = VisualTreeHelper.GetParent(o))
        {
            if (o is ChatRowContainer)
            {
                return (FrameworkElement)o;
            }

            if (ReferenceEquals(o, list))
            {
                return null;
            }
        }

        return null;
    }

    private int ChatRowIndex(ChatMessageRow row)
    {
        for (int i = 0; i < Messages.ChatRows.Count; i++)
        {
            if (ReferenceEquals(Messages.ChatRows[i], row))
            {
                return i;
            }
        }

        return -1;
    }

    private ChatRowContainer? ContainerForChatRow(ChatMessageRow row)
    {
        if (_chatView is not { } view)
        {
            return null;
        }

        int index = ChatRowIndex(row);
        return index >= 0
            && view.MessageList.TryGetElement(index) is ChatRowContainer container
            && ReferenceEquals(container.DataContext, row)
                ? container
                : null;
    }

    private void ScrollChatRowIntoView(ChatMessageRow row, bool leading)
    {
        if (_chatView is not { } view)
        {
            return;
        }

        int index = ChatRowIndex(row);
        if (index < 0)
        {
            return;
        }

        UIElement element = view.MessageList.GetOrCreateElement(index);
        element.StartBringIntoView(new BringIntoViewOptions
        {
            AnimationDesired = false,
            VerticalAlignmentRatio = leading ? 0 : 1,
        });
    }

    internal void OnChatRowElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is not ChatRowContainer container)
        {
            return;
        }

        VisualStateManager.GoToState(container, "Normal", false);
        VisualStateManager.GoToState(container, "SendRest", false);
        container.Opacity = 1;
        if (ReferenceEquals(_flashedItem, container))
        {
            _flashedItem = null;
        }
    }

#if !HAS_UNO
    /// <summary>正文第一次收到指针/右键时再建两套文本菜单（首屏每行预建会白造二十来个 MenuFlyout）。</summary>
    private void OnChatBodyMenuPrepare(object sender, PointerRoutedEventArgs e)
    {
        if (sender is RichTextBlock block)
        {
            EnsureChatTextMenus(block);
        }
    }

    private void OnChatBodyMenuContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is RichTextBlock block)
        {
            EnsureChatTextMenus(block);
        }
    }

    private void EnsureChatTextMenus(RichTextBlock block)
    {
        if (block.ContextFlyout is not null)
        {
            return;
        }

        block.SelectionFlyout = MakeChatTextMenu(block);
        block.ContextFlyout = MakeChatTextMenu(block);
        block.PointerPressed -= OnChatBodyMenuPrepare;
        block.ContextRequested -= OnChatBodyMenuContextRequested;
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
    internal void OnChatCopyKeyDown(object sender, KeyRoutedEventArgs args)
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

    /// <summary>
    /// 正文块装好文本命令栏。官方 <c>TextCommandBarFlyout</c> 的「复制」是内置命令、改不了内容，
    /// 所以按 Command bar flyout 文档的口径（"A CommandBarFlyout can be used to replace the default
    /// text commands on text controls" / "assign a flyout to SelectionFlyout"）把
    /// SelectionFlyout / ContextFlyout 换掉：复制走我们自己那份带 <c>[码]</c> 的选区文本。
    /// 这里用工程里右键菜单统一的 MenuFlyout（同为系统原生控件），两个属性各挂一份实例。
    /// </summary>
    private void OnChatBodyLoaded(object sender, RoutedEventArgs e)
    {
#if !HAS_UNO
        if (sender is not RichTextBlock block)
        {
            return;
        }

        // 两套文本菜单只在用户第一次碰这块正文时再建：首屏 10 行文字若每行都预建
        // 一份 SelectionFlyout + ContextFlyout，会白造二十来个 MenuFlyout 和菜单项。
        block.PointerPressed -= OnChatBodyMenuPrepare;
        block.PointerPressed += OnChatBodyMenuPrepare;
        block.ContextRequested -= OnChatBodyMenuContextRequested;
        block.ContextRequested += OnChatBodyMenuContextRequested;
#else
        // Skia 档没有 TextCommandBarFlyout / 选区命令这套，正文菜单不装。
        _ = sender;
        _ = e;
#endif
    }

    private void OnChatAvatarLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is PersonPicture { Tag: ChatMessageRow row })
        {
            EnsureChatAvatarLoaded(row);
        }
    }

    private void OnChatAvatarDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (args.NewValue is ChatMessageRow row)
        {
            EnsureChatAvatarLoaded(row);
        }
    }

    internal void OnChatRowElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Index >= 0
            && args.Index < Messages.ChatRows.Count)
        {
            EnsureChatAvatarLoaded(Messages.ChatRows[args.Index]);
        }
    }

    private static void EnsureChatAvatarLoaded(ChatMessageRow row)
    {
        if (row.PeerAvatarVisibility == Visibility.Visible
            || row.MineAvatarVisibility == Visibility.Visible)
        {
            row.EnsureAvatarLoaded();
        }
    }

    private void OnChatShareCoverLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image { Tag: ChatMessageRow row })
        {
            row.EnsureShareCoverLoaded();
        }
    }

    private void OnChatShareCoverDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (args.NewValue is ChatMessageRow row)
        {
            row.EnsureShareCoverLoaded();
        }
    }

    private void OnChatReviewImageLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image { Tag: ChatMessageRow row })
        {
            row.EnsureReviewImageLoaded();
        }
    }

    private void OnChatReviewImageDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (args.NewValue is ChatMessageRow row)
        {
            row.EnsureReviewImageLoaded();
        }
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

    /// <summary>
    /// 虚拟化容器会复用到另一行：Image 一直留在树里，Loaded 不会为新的 DataContext 再发一次。
    /// 图片的下载/解密必须跟着数据上下文走，否则滚到旧图时那一格永远是空的。
    /// </summary>
    private void OnChatPhotoDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (args.NewValue is ChatMessageRow row)
        {
            row.EnsurePhotoLoaded();
        }
    }

    private void OnChatPhotoFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (sender is Image { Tag: ChatMessageRow row })
        {
            row.RetryPhotoFromSource();
        }
    }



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
    internal void OnStickerTileLoaded(object sender, RoutedEventArgs e)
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
    internal void OnStickerRenameClick(object sender, RoutedEventArgs e)
    {
        if (_chatView is not { } view
            || sender is not MenuFlyoutItem { Tag: string id }
            || Messages.StickerItems.FirstOrDefault(s => s.Id == id) is not { } item)
        {
            return;
        }

        _renaming = item;
        view.RenameImage.Source = item.Image;
        view.RenameInput.Text = item.CustomName;
        view.RenameInput.MaxLength = ImStickerNameStore.MaxNameLength;   // 上限只认账本那一枚常量，XAML 里不抄第二份

        // 整块面板只有那一份改名弹层（挂在 PickerHost 上，见 XAML 注释），显示时按当下这枚卡定位。
        // 填内容放在 ShowAt 之前、不挂 Opening：弹层里那几枚控件是面板加载时就建好的对象树，
        // 提前写一样能显示；而 <c>Opening</c> 那枚事件的 sender 两边声明不一致（WinUI 是 FlyoutBase、
        // Uno 是 object），共享文件里挂它必倒一边。
        FlyoutBase.GetAttachedFlyout(view.PickerPanel)?.ShowAt(_renameAnchor ?? view.PickerPanel);

        // 刚 ShowAt 那一下焦点还进不去弹层里的框；挪下一拍，顺手全选——改名就是要在原名上盖一层。
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsCurrentChatView(view))
            {
                return;
            }

            view.RenameInput.Focus(FocusState.Programmatic);
            view.RenameInput.SelectAll();
        });
    }

    internal void OnRenameBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_chatView is not { } view)
        {
            return;
        }

        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            CommitRename();
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            view.RenamePopup.Hide();
        }
    }

    internal void OnRenameSaveClick(object sender, RoutedEventArgs e) => CommitRename();

    internal void OnRenameCancelClick(object sender, RoutedEventArgs e) =>
        _chatView?.RenamePopup.Hide();

    /// <summary>落名收弹层。留空＝撤掉自定义、回到官方原名（与 <see cref="ImStickerNameStore.SetName"/> 同口径）。</summary>
    private void CommitRename()
    {
        if (_chatView is not { } view)
        {
            return;
        }

        if (_renaming is { } item)
        {
            Messages.SetStickerName(item.Sticker, view.RenameInput.Text);
        }

        view.RenamePopup.Hide();
    }

    private async Task ShowEmojiAsync(ChatDetailView view)
    {
        if (!IsCurrentChatView(view))
        {
            return;
        }

        if (_emojiBuilt)
        {
            // 表早就在内存里了，但词可能在「表情包」那一格期间改过：回到这一格按当下的词重铺一遍
            ApplyEmojiFilter(view);
            return;
        }

        SetPickerStatus(view, "正在读取官方表情…");
        try
        {
            IReadOnlyList<EmojiItem> emojis = await Messages.EnsureEmojisAsync();
            if (!IsCurrentChatView(view))
            {
                return;
            }

            if (emojis is not { Count: > 0 })
            {
                SetPickerStatus(view, "表情表是空的");
                return;
            }

            _emojiBuilt = true;
            ApplyEmojiFilter(view);
        }
        catch (Exception ex)
        {
            if (IsCurrentChatView(view))
            {
                SetPickerStatus(view, "表情读取失败：" + ex.Message);
            }
        }
    }

    /// <summary>
    /// 顶部搜索框的词落到「表情」这一格＝<b>纯本地过滤</b>：官方 <c>emoji/list</c> 一次给全（hide=0 那 214 条）、
    /// 根本没有关键词端点，所以表一装好就地按码里的中文滤（<c>[微笑]</c>），不走网络。
    /// 认的是<b>框里当下那串</b>；空词＝铺回整张表。
    /// </summary>
    private void ApplyEmojiFilter(ChatDetailView view)
    {
        if (!IsCurrentChatView(view))
        {
            return;
        }

        string word = view.PickerSearch.Text.Trim();
        IReadOnlyList<EmojiItem> hits = word.Length == 0
            ? EmojiCatalog.List
            : [.. EmojiCatalog.List.Where(e => e.Code.Contains(word, StringComparison.OrdinalIgnoreCase))];

        ShowEmojiTiles(view, hits);
        SetPickerStatus(view, word.Length > 0 && hits.Count == 0 ? $"没有名字里有「{word}」的表情" : string.Empty);
    }

    /// <summary>
    /// 搜索框的防抖打在<b>框</b>上，不挑页签：每次按键都把那一发定时器停掉重开，停手 <see cref="PickerSearchDebounceMs"/>
    /// 才算提交一次，到期走 <see cref="SubmitPickerSearchAsync"/>（按当下那一格分流）。
    /// 回车是同一条路，只是不等防抖。
    /// </summary>
    internal void OnPickerSearchTextChanged(object sender, TextChangedEventArgs args)
    {
        if (_chatView is not { } view)
        {
            return;
        }

        if (_searchDebounceTimer is null)
        {
            _searchDebounceTimer = DispatcherQueue.CreateTimer();
            _searchDebounceTimer.Interval = TimeSpan.FromMilliseconds(PickerSearchDebounceMs);
            _searchDebounceTimer.IsRepeating = false;
            _searchDebounceTimer.Tick += async (_, _) =>
            {
                _searchDebounceTimer!.Stop();
                if (_chatView is { } current)
                {
                    await SubmitPickerSearchAsync(current);
                }
            };
        }

        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private static void ShowEmojiTiles(ChatDetailView view, IReadOnlyList<EmojiItem> list)
    {
        var tiles = new List<EmojiTile>(list.Count);
        foreach (EmojiItem emoji in list)
        {
            tiles.Add(new EmojiTile(emoji));
        }

        view.EmojiList.ItemsSource = tiles;
    }

    internal void OnEmojiTileClick(object sender, RoutedEventArgs e)
    {
        if (_chatView is { } view && sender is Button { Tag: EmojiItem emoji })
        {
            _ = InsertEmojiAsync(view, emoji);
        }
    }

    private static void SetPickerStatus(ChatDetailView view, string text)
    {
        view.PickerStatusText.Text = text;
        view.PickerStatusText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 插一个官方表情（真图片 + 透明标签）。图先转 PNG——RichEditBox.InsertImage 不认图床给的 webp
    /// （见 <see cref="EmojiImage"/>）。Skia 档的输入框是纯文本，只能把官方码原样插进去。
    /// </summary>
    private async Task InsertEmojiAsync(ChatDetailView view, EmojiItem emoji, byte[]? preparedPng = null)
    {
        if (!IsCurrentChatView(view))
        {
            return;
        }

        int index = EmojiCatalog.IndexOf(emoji);
        if (index < 0 || index > char.MaxValue - EmojiTagBase)
        {
            return;
        }

#if HAS_UNO
        _ = index;
        _ = preparedPng;
        int caret = view.Input.SelectionStart;
        view.Input.Text = view.Input.Text.Insert(caret, emoji.Code);
        view.Input.SelectionStart = caret + emoji.Code.Length;
        view.Input.Focus(FocusState.Programmatic);
        UpdateSendState();
        return;
#else
        // 粘贴那一路已经并行预热过所有图：直接复用字节，别再查一次缓存
        // （缓存按预算淘汰，预热到插入之间可能刚被挤掉，那时静默取不到就会把码吞掉）。
        byte[]? png = preparedPng ?? await EmojiImage.LoadPngAsync(emoji.ImageUrl);
        if (!IsCurrentChatView(view))
        {
            return;
        }

        if (png is null)
        {
            SetPickerStatus(view, "这个表情的图取不到");
            return;
        }

        try
        {
            ITextSelection selection = view.Input.Document.Selection;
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
            if (!IsCurrentChatView(view))
            {
                return;
            }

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
                typingSize = (float)view.Input.FontSize * 72f / 96f;
            }

            if (typingColor.A == 0 && view.Input.Foreground is SolidColorBrush typingBrush)
            {
                // 同一条地雷的另一半：空框里读回来的前景是全透明（A=0，跟 Size 回 0 是一族），
                // 照它还回去＝标签后面打的字全透明，输入框看着是空的、字其实都在。
                typingColor = typingBrush.Color;
            }

            selection.CharacterFormat.Size = typingSize;
            selection.CharacterFormat.ForegroundColor = typingColor;

            view.Input.Focus(FocusState.Programmatic);
            UpdateSendState();
        }
        catch (Exception ex)
        {
            if (IsCurrentChatView(view))
            {
                SetPickerStatus(view, "这个表情插不进去：" + ex.Message);
            }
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
    internal async void OnChatInputPaste(object sender, TextControlPasteEventArgs e)
    {
        if (_chatView is not { } view)
        {
            return;
        }

        if (ClipboardCarriesImage())
        {
            return;
        }

        e.Handled = true;
        try
        {
            ITextSelection caret = view.Input.Document.Selection;
            int start = caret.StartPosition;      // 粘贴会替换这一段选区，先记下落点
            int replaced = caret.EndPosition - start;
            view.Input.Document.GetText(TextGetOptions.None, out string baseline);

            string text = await ClipboardTextAsync();
            if (text.Length > 0 && IsCurrentChatView(view))
            {
                await PasteChatTextAsync(view, text, baseline, start, replaced);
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
    private static void UndoDefaultPaste(ChatDetailView view, string text, string baseline, int start, int replaced)
    {
        string normalized = text.Replace("\r\n", "\r").Replace('\n', '\r');
        view.Input.Document.GetText(TextGetOptions.None, out string now);
        if (now == baseline)   // Handled 生效时文档没动，整段跳过
        {
            return;
        }

        ITextSelection caret = view.Input.Document.Selection;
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
    private async Task PasteChatTextAsync(
        ChatDetailView view, string text, string baseline, int start, int replaced)
    {
        if (!IsCurrentChatView(view))
        {
            return;
        }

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
        if (!IsCurrentChatView(view))
        {
            return;
        }

        UndoDefaultPaste(view, text, baseline, start, replaced);

        int plain = 0;
        for (int k = 0; k < hits.Count; k++)
        {
            (int hitStart, int hitEnd, EmojiItem item) = hits[k];
            if (hitStart > plain)
            {
                InsertPastedRun(view, text[plain..hitStart]);
            }

            if (pngs[k] is not null)
            {
                await InsertEmojiAsync(view, item, pngs[k]);   // 直接复用预热好的字节
                if (!IsCurrentChatView(view))
                {
                    return;
                }
            }
            else
            {
                InsertPastedRun(view, item.Code);     // 图取不到就留字面码，绝不吞字
            }

            plain = hitEnd;
        }

        if (plain < text.Length)
        {
            InsertPastedRun(view, text[plain..]);
        }

        UpdateSendState();
    }

    /// <summary>文字段原样插入选区。剪贴板的 \r\n / \n 在文档里都是段落符 \r，别把 \n 单独塞进去。
    /// 插完必须把选区收起到文字末尾：ITextRange::SetText 之后范围仍盖着刚插入的文字，
    /// 不收起的话下一枚表情的 InsertImage 会把它整个替换掉（11-14 实测「粘 666[色] 只剩表情」）。</summary>
    private static void InsertPastedRun(ChatDetailView view, string text)
    {
        ITextSelection selection = view.Input.Document.Selection;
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
    internal void OnChatInputPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_chatView is not { } view)
        {
            return;
        }

#if !HAS_UNO
        if (e.Key == VirtualKey.V
            && InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down)
            && ClipboardCarriesImage())
        {
            // 纯文字那一路不进门，照旧交给控件自己粘
            view.Input.Document.GetText(TextGetOptions.None, out _docBeforePaste);
            _pasteUndoPending = true;
            _ = TakeClipboardAsync(view);
            return;
        }

        if (e.Key != VirtualKey.Back)
        {
            return;
        }

        var doc = view.Input.Document;   // ITextDocument 在投影里是受限访问，别写类型名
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

    internal void OnChatInputTextChanged(object sender, RoutedEventArgs e)
    {
#if !HAS_UNO
        if (_chatView is { } view)
        {
            RepairTypingFormat(view);
        }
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
    private static void RepairTypingFormat(ChatDetailView view)
    {
        ITextSelection caret = view.Input.Document.Selection;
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
            format.Size = (float)view.Input.FontSize * 72f / 96f;   // Size 单位是「点」，XAML FontSize 是 px
        }

        if (colorInvisible && view.Input.Foreground is SolidColorBrush brush)
        {
            format.ForegroundColor = brush.Color;
        }

        caret.CharacterFormat = format;

        // 光标这一头纠正好了，可"刚打进来的那一枚字"已经带着标签那套格式落进去了——不补它，用户看到的
        // 仍是"第一个字不见了"。但标签自己不能碰：它就是该藏着的那一枚（发送时靠它把 [码] 还回来）。
        if (caret.StartPosition > 0)
        {
            var previous = view.Input.Document.GetRange(caret.StartPosition - 1, caret.StartPosition);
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
    private async Task TakeClipboardAsync(ChatDetailView view)
    {
        string pasted = await ClipboardTextAsync();
        if (!IsCurrentChatView(view))
        {
            return;
        }

        await TryStageFromClipboardAsync(view);
        for (int tick = 0; tick < 12 && _pasteUndoPending && IsCurrentChatView(view); tick++)
        {
            await Task.Delay(120);
            if (IsCurrentChatView(view))
            {
                UndoPastedImage(view, pasted);
            }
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
    private void UndoPastedImage(ChatDetailView view, string pastedText)
    {
        if (!_pasteUndoPending || !IsCurrentChatView(view))
        {
            return;
        }

        try
        {
            view.Input.Document.GetText(TextGetOptions.None, out string now);
            if (now == _docBeforePaste || now == _docBeforePaste + pastedText)
            {
                return;
            }

            view.Input.Document.SetText(TextSetOptions.None, _docBeforePaste + pastedText);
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

    internal async void OnChatInputKeyDown(object sender, KeyRoutedEventArgs e)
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

    internal async void OnSendClick(object sender, RoutedEventArgs e) => await SendAsync();

    private async Task SendAsync()
    {
        if (_sending || _chatView is not { } view || Messages.CurrentChatSessionVersion == 0)
        {
            return;
        }

        string text = ChatBoxText(view.Input).Trim();
        byte[]? pendingBytes = _pendingBytes;
        string pendingName = _pendingName;
        bool hasImage = pendingBytes is not null;
        if (text.Length == 0 && !hasImage)
        {
            return;
        }

        int sendGeneration = ++_sendGeneration;
        int sessionVersion = Messages.CurrentChatSessionVersion;
        _sending = true;
        UpdateSendState();
        try
        {
            // 贴底与否必须在集合改动**之前**读：VM 一进去就加了「发送中」占位行，改完再读
            // 就是「offset 没变、extent 变长」的假象，会把本来贴底判成用户翻上去了。
            bool atBottom = IsChatAtBottom();
            bool ok = true;
            if (text.Length > 0)
            {
                // VM 在第一个 await 之前就把"发送中"这条推到了列表：输入框立刻清，回执是之后的事
                //（回来换成正式条目；发不出去把字还给用户）。
                Task<bool> sendingText = Messages.SendTextAsync(text);
                ClearInput(view);
                UpdateSendState();
                view.PickerMenu.Hide();
                PlaySentRowMotion();
                if (atBottom)
                {
                    PinChatToBottomOnce();
                }

                ok = await sendingText;
                if (!IsCurrentSend(sendGeneration, sessionVersion, view))
                {
                    return;
                }

                if (!ok && ChatBoxText(view.Input).Trim().Length == 0)
                {
                    RestoreInput(view, text);
                }
            }

            // 图片是单独一条消息：文本先发、发成功了才接着发图，免得一次失败把两条都糊在屏上。
            if (ok && pendingBytes is { } bytes && ReferenceEquals(_pendingBytes, bytes))
            {
                ok = await Messages.SendImageAsync(bytes, pendingName);
                if (!IsCurrentSend(sendGeneration, sessionVersion, view))
                {
                    return;
                }

                if (ok && ReferenceEquals(_pendingBytes, bytes))
                {
                    ClearPendingImage(view);
                }
            }

            if (ok && atBottom && IsCurrentSend(sendGeneration, sessionVersion, view))
            {
                FollowChatBottom();   // 回执落定换了行对象，还贴着底就补一发
            }
        }
        finally
        {
            if (sendGeneration == _sendGeneration)
            {
                _sending = false;
                UpdateSendState();
            }
        }
    }

    private async Task SendStickerAsync(ImSticker sticker)
    {
        if (_sending || _chatView is not { } view || Messages.CurrentChatSessionVersion == 0)
        {
            return;
        }

        int sendGeneration = ++_sendGeneration;
        int sessionVersion = Messages.CurrentChatSessionVersion;
        _sending = true;
        UpdateSendState();
        try
        {
            bool atBottom = IsChatAtBottom();
            Task<bool> sending = Messages.SendStickerAsync(sticker);
            view.PickerMenu.Hide();
            PlaySentRowMotion();
            if (atBottom)
            {
                PinChatToBottomOnce();
            }

            bool ok = await sending;
            if (ok && atBottom && IsCurrentSend(sendGeneration, sessionVersion, view))
            {
                FollowChatBottom();
            }
        }
        finally
        {
            if (sendGeneration == _sendGeneration)
            {
                _sending = false;
                UpdateSendState();
            }
        }
    }

    private void ClearInput() => ClearInput(_chatView);

    private static void ClearInput(ChatDetailView? view)
    {
        if (view is null || view.IsReleased)
        {
            return;
        }

#if HAS_UNO
        view.Input.Text = string.Empty;
#else
        view.Input.Document.SetText(TextSetOptions.None, string.Empty);
#endif
    }

    /// <summary>发送失败：把刚清掉的正文放回输入框（用户已经又打了字就不动，别覆盖他新写的）。</summary>
    private static void RestoreInput(ChatDetailView view, string text)
    {
        if (view.IsReleased)
        {
            return;
        }

#if HAS_UNO
        view.Input.Text = text;
        view.Input.SelectionStart = text.Length;
#else
        view.Input.Document.SetText(TextSetOptions.None, text);
        view.Input.Document.Selection.SetRange(text.Length, text.Length);
#endif
    }

    private void UpdateSendState()
    {
        if (_chatView is not { IsReleased: false } view)
        {
            return;
        }

#if HAS_UNO
        string raw = view.Input.Text;
#else
        view.Input.Document.GetText(TextGetOptions.None, out string raw);
#endif
        bool hasContent = raw.Replace("\r", string.Empty).Replace("\n", string.Empty).Length > 0;
        view.SendActionButton.IsEnabled = !_sending && (hasContent || _pendingBytes is not null);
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

    internal async void OnImageClick(object sender, RoutedEventArgs e)
    {
        if (_chatView is not { } view)
        {
            return;
        }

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

            byte[] bytes = await ReadFileBytesAsync(file);
            if (!IsCurrentChatView(view))
            {
                return;
            }

            await StageImageAsync(view, bytes, file.Name);
        }
        catch (Exception ex)
        {
            if (IsCurrentChatView(view))
            {
                Messages.NoteSendStatus("选图失败：" + ex.Message);
            }
        }
    }

    internal void OnRemoveImageClick(object sender, RoutedEventArgs e)
    {
        if (_chatView is { } view)
        {
            ClearPendingImage(view);
        }
        else
        {
            ClearPendingChatState();
        }
    }

    internal void OnComposerDragOver(object sender, DragEventArgs e)
    {
        Windows.ApplicationModel.DataTransfer.DataPackageOperation ok = _pendingBytes is null
            && e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)
            ? Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy
            : Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
        e.AcceptedOperation = ok;
    }

    internal async void OnComposerDrop(object sender, DragEventArgs e)
    {
        if (_chatView is not { } view)
        {
            return;
        }

        try
        {
            IReadOnlyList<Windows.Storage.IStorageItem> items = await e.DataView.GetStorageItemsAsync();
            if (!IsCurrentChatView(view))
            {
                return;
            }

            foreach (Windows.Storage.IStorageItem item in items)
            {
                if (item is Windows.Storage.StorageFile file && IsImageName(file.Name))
                {
                    byte[] bytes = await ReadFileBytesAsync(file);
                    if (!IsCurrentChatView(view))
                    {
                        return;
                    }

                    await StageImageAsync(view, bytes, file.Name);
                    return;
                }
            }

            Messages.NoteSendStatus("拖进来的不是能发的图片（收 jpg / png / gif / webp / bmp）。");
        }
        catch (Exception ex)
        {
            if (IsCurrentChatView(view))
            {
                Messages.NoteSendStatus("拖放失败：" + ex.Message);
            }
        }
    }

    /// <summary>Ctrl+V：剪贴板里是图片文件就先取文件，是位图（截图）就转成 png 再上待发条。</summary>
    private async Task<bool> TryStageFromClipboardAsync(ChatDetailView view)
    {
        if (!IsCurrentChatView(view))
        {
            return false;
        }

        try
        {
            Windows.ApplicationModel.DataTransfer.DataPackageView package = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            if (package.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            {
                IReadOnlyList<Windows.Storage.IStorageItem> items = await package.GetStorageItemsAsync();
                if (!IsCurrentChatView(view))
                {
                    return false;
                }

                foreach (Windows.Storage.IStorageItem item in items)
                {
                    if (item is Windows.Storage.StorageFile file && IsImageName(file.Name))
                    {
                        byte[] bytes = await ReadFileBytesAsync(file);
                        if (!IsCurrentChatView(view))
                        {
                            return false;
                        }

                        await StageImageAsync(view, bytes, file.Name);
                        return true;
                    }
                }
            }

            if (package.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Bitmap))
            {
                Windows.Storage.Streams.RandomAccessStreamReference reference = await package.GetBitmapAsync();
                if (!IsCurrentChatView(view))
                {
                    return false;
                }

                using Windows.Storage.Streams.IRandomAccessStream raw = await reference.OpenReadAsync();
                byte[] png = await ToPngBytesAsync(await ReadStreamBytesAsync(raw));
                if (!IsCurrentChatView(view))
                {
                    return false;
                }

                string stamp = DateTimeOffset.Now.ToString("HHmmss");
                await StageImageAsync(view, png, $"剪贴板图片 {stamp}.png");
                return true;
            }
        }
        catch (Exception ex)
        {
            // Skia 档没有 WIC（BitmapDecoder 整族是抛桩），粘图在那一档只能明说。
            if (IsCurrentChatView(view))
            {
                Messages.NoteSendStatus("粘图没成功：" + ex.Message);
            }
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
    private async Task StageImageAsync(ChatDetailView view, byte[] data, string name)
    {
        if (!IsCurrentChatView(view))
        {
            return;
        }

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
                if (!IsCurrentChatView(view))
                {
                    return;
                }

                name = Path.GetFileNameWithoutExtension(name) + ".png";
            }
            catch (Exception ex)
            {
                if (IsCurrentChatView(view))
                {
                    Messages.NoteSendStatus("这种格式转不成 png，换 jpg / png / gif 再发：" + ex.Message);
                }
                return;
            }
        }

        _pendingBytes = data;
        _pendingName = name;
        view.PendingName.Text = name;
        view.PendingSize.Text = $"{data.Length / 1024:N0} KB · 点发送发出";
        try
        {
            var thumb = new BitmapImage();
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await stream.WriteAsync(data.AsBuffer());
            if (!IsCurrentChatView(view))
            {
                return;
            }

            stream.Seek(0);
            await thumb.SetSourceAsync(stream);
            if (!IsCurrentChatView(view))
            {
                return;
            }

            view.PendingThumb.Source = thumb;
        }
        catch
        {
            if (IsCurrentChatView(view))
            {
                view.PendingThumb.Source = null;   // 缩略图解不了也不拦着发，名字与大小照样列全
            }
        }

        if (!IsCurrentChatView(view))
        {
            return;
        }

        view.PendingCard.Visibility = Visibility.Visible;
        UpdateSendState();
    }

    private void ClearPendingImage(ChatDetailView view)
    {
        ClearPendingChatState();
        if (!view.IsReleased)
        {
            view.PendingThumb.Source = null;
            view.PendingCard.Visibility = Visibility.Collapsed;
        }

        UpdateSendState();
    }

    private void ClearPendingChatState()
    {
        _pendingBytes = null;
        _pendingName = string.Empty;
#if !HAS_UNO
        _pasteUndoPending = false;
        _docBeforePaste = string.Empty;
#endif
    }

    internal void OnChatListLoaded(object sender, RoutedEventArgs e)
    {
        if (_chatView is { } view && ReferenceEquals(sender, view.MessageList))
        {
            EnsureChatScrollHook();
        }
    }

    private void EnsureChatScrollHook()
    {
        if (_chatView is not { } view || view.IsReleased)
        {
            return;
        }

        if (!_chatScrollHookWatching)
        {
            _chatScrollHookWatching = true;
            view.MessageList.LayoutUpdated += OnChatListLayoutUpdated;
        }

        TryAttachChatScroll();
    }

    private void OnChatListLayoutUpdated(object? sender, object e)
    {
        if (_chatView is not { } view)
        {
            _chatScrollHookWatching = false;
            return;
        }

        _chatLayoutGeneration++;
        if (_chatBottomFollowActive)
        {
            PinChatToBottomOnce();
        }

        if (!TryAttachChatScroll())
        {
            if (!ReferenceEquals(sender, view.MessageList))
            {
                _chatScrollHookWatching = false;
            }
            return;
        }

    }

    private bool TryAttachChatScroll()
    {
        if (_chatView is not { } view || FindChatScrollViewer(view.MessageList) is not { } viewer)
        {
            return false;
        }

        if (ReferenceEquals(viewer, _chatScroll))
        {
            return true;
        }

        if (_chatScroll is not null)
        {
            _chatScroll.ViewChanged -= OnChatScrollChanged;
            _chatScroll.DirectManipulationStarted -= OnChatDirectManipulationStarted;
            _chatScroll.DirectManipulationCompleted -= OnChatDirectManipulationCompleted;
            _chatScroll.RemoveHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnChatScrollWheel));
            _chatScroll.RemoveHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnChatScrollPointerPressed));
            _chatScroll.RemoveHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnChatScrollPointerReleased));
        }

        _chatScroll = viewer;
        viewer.ViewChanged += OnChatScrollChanged;
        viewer.DirectManipulationStarted += OnChatDirectManipulationStarted;
        viewer.DirectManipulationCompleted += OnChatDirectManipulationCompleted;
        viewer.AddHandler(
            UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(OnChatScrollWheel),
            handledEventsToo: true);
        viewer.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(OnChatScrollPointerPressed),
            handledEventsToo: true);
        viewer.AddHandler(
            UIElement.PointerReleasedEvent,
            new PointerEventHandler(OnChatScrollPointerReleased),
            handledEventsToo: true);
        return true;
    }

    private void OnChatDirectManipulationStarted(object? sender, object e)
    {
        if (sender is not ScrollViewer viewer)
        {
            return;
        }

        _chatDirectManipulating = true;
        _chatUserScrollDirection = 0;
        _chatUserScrollStartOffset = viewer.VerticalOffset;
        CancelChatFollowForUser();
    }

    private void OnChatDirectManipulationCompleted(object? sender, object e)
    {
        if (sender is not ScrollViewer viewer || !_chatDirectManipulating)
        {
            return;
        }

        CompleteChatUserScroll(viewer);
    }

    private void OnChatScrollWheel(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not ScrollViewer viewer)
        {
            return;
        }

        int delta = e.GetCurrentPoint(viewer).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        _chatUserScrollStartOffset = viewer.VerticalOffset;
        _chatUserScrollDirection = delta > 0 ? -1 : 1;
        if (delta > 0 && viewer.VerticalOffset <= ChatOlderTriggerThreshold)
        {
            CancelChatFollowForUser();
            _ = LoadOlderAtTopAsync();
            _chatUserScrollDirection = 0;
        }
        else if (delta > 0)
        {
            CancelChatFollowForUser();
        }
        else if (IsChatScrollAtBottom(viewer))
        {
            _chatBottomFollowCancelled = false;
            FollowChatBottom();
        }
    }

    private void OnChatScrollPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not ScrollViewer viewer)
        {
            return;
        }

        for (DependencyObject? current = e.OriginalSource as DependencyObject;
             current is not null && !ReferenceEquals(current, viewer);
             current = VisualTreeHelper.GetParent(current))
        {
            if (current is ScrollBar)
            {
                _chatDirectManipulating = true;
                _chatUserScrollDirection = 0;
                _chatUserScrollStartOffset = viewer.VerticalOffset;
                CancelChatFollowForUser();
                return;
            }
        }
    }

    private void OnChatScrollPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_chatDirectManipulating && sender is ScrollViewer viewer)
        {
            CompleteChatUserScroll(viewer);
        }
    }

    private void CompleteChatUserScroll(ScrollViewer viewer)
    {
        _chatDirectManipulating = false;
        if (_chatUserScrollDirection < 0
            && viewer.VerticalOffset <= ChatOlderTriggerThreshold
            && Messages.CanLoadOlder)
        {
            _ = LoadOlderAtTopAsync();
        }

        if (IsChatScrollAtBottom(viewer) && _chatUserScrollDirection > 0)
        {
            _chatBottomFollowCancelled = false;
            FollowChatBottom();
        }

        _chatUserScrollDirection = 0;
    }

    private void CancelChatFollowForUser()
    {
        _chatBottomFollowCancelled = true;
        _chatBottomFollowActive = false;
        _chatFillRequested = false;
        _chatRevealAwaitingLayout = false;
        if (Messages.ChatVisibility == Visibility.Visible && Messages.ChatRows.Count > 0)
        {
            _chatAutoLoadArmed = true;
        }
        if (_chatViewportPhase != ChatViewportPhase.Idle)
        {
            StopChatViewport();
        }
    }

    /// <summary>
    /// 顶部自适应分页：只认视口真实偏移，不摆按钮。到顶后一次补一小段本地旧行；
    /// 本地已经全铺开才向服务端要下一页。补完把原来的首行按回视口，用户正在读的位置不跳。
    /// </summary>
    private void OnChatScrollChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_suspended
            || _chatView is null
            || !_chatAutoLoadArmed
            || _jumpRow is not null
            || _chatOlderLoading
            || Messages.ChatVisibility != Visibility.Visible)
        {
            return;
        }

        ScrollViewer? viewer = sender as ScrollViewer ?? _chatScroll;
        if (viewer is null)
        {
            return;
        }

        if (_chatDirectManipulating)
        {
            double movement = viewer.VerticalOffset - _chatUserScrollStartOffset;
            if (movement < -2)
            {
                _chatUserScrollDirection = -1;
                _chatBottomFollowCancelled = true;
                _chatBottomFollowActive = false;
            }
            else if (movement > 2 && IsChatScrollAtBottom(viewer))
            {
                _chatUserScrollDirection = 1;
                _chatBottomFollowCancelled = false;
            }
        }

        if (!_chatDirectManipulating && _chatUserScrollDirection > 0 && IsChatScrollAtBottom(viewer))
        {
            _chatBottomFollowCancelled = false;
            _chatBottomFollowActive = true;
        }

        // 内容测量或自动 ChangeView 引起的偏移变化，不能当成用户翻历史。
        if (_chatBottomFollowActive)
        {
            if (_chatViewportPhase == ChatViewportPhase.Idle
                && Messages.CanRevealAtBottom
                && IsChatNearBottom())
            {
                StartChatFill();
            }

            if (!e.IsIntermediate && !_chatDirectManipulating)
            {
                _chatUserScrollDirection = 0;
            }

            return;
        }

        // 惯性滑动中不往视口里插历史行/重启填充：集合一变，虚拟化布局就得重排，
        // 正好压在用户甩动的帧上。预取只碰后台时间线，不碰 ChatRows，可以继续。
        if (e.IsIntermediate)
        {
            if (_chatUserScrollDirection < 0
                && viewer.VerticalOffset <= ChatOlderPrefetchThreshold
                && Messages.CanPrefetchOlder)
            {
                _ = PrefetchOlderPageAsync();
            }

            return;
        }

        if (viewer.VerticalOffset <= ChatOlderTriggerThreshold && _chatUserScrollDirection < 0)
        {
            if (!Messages.CanLoadOlder || _chatViewportPhase == ChatViewportPhase.Following)
            {
                _chatUserScrollDirection = 0;
                return;
            }

            if (_chatViewportPhase == ChatViewportPhase.Revealing)
            {
                StopChatFill();
            }

            _ = LoadOlderAtTopAsync();
            if (!_chatDirectManipulating)
            {
                _chatUserScrollDirection = 0;
            }
            return;
        }

        if (_chatUserScrollDirection < 0
            && viewer.VerticalOffset <= ChatOlderPrefetchThreshold
            && Messages.CanPrefetchOlder)
        {
            _ = PrefetchOlderPageAsync();
            _chatUserScrollDirection = 0;
            return;
        }

        if (!_chatDirectManipulating)
        {
            _chatUserScrollDirection = 0;
        }
    }

    private async Task LoadOlderAtTopAsync()
    {
        if (_chatOlderLoading
            || !_chatAutoLoadArmed
            || _suspended
            || !Messages.CanLoadOlder)
        {
            return;
        }

        int generation = _chatOlderGeneration;
        _chatOlderLoading = true;
        StopChatFill();
        ChatMessageRow? anchor = Messages.ChatRows.FirstOrDefault();
        int beforeRows = Messages.ChatRows.Count;
        int beforeRemaining = Messages.ChatRenderRemaining;
        try
        {
            // 旧的那一帧放行可能刚进后台构建；等它落地再决定这一发补哪一段，
            // 避免两个任务都拿同一个 _chatRenderStart 去 Insert。
            for (int i = 0; i < 10 && _chatRevealInFlight; i++)
            {
                await Task.Delay(20);
            }

            if (generation != _chatOlderGeneration
                || _suspended
                || !_chatAutoLoadArmed
                || Messages.ChatVisibility != Visibility.Visible
                || !Messages.CanLoadOlder)
            {
                return;
            }

            if (Messages.ChatRenderRemaining <= 0)
            {
                await PrefetchOlderPageAsync();
                if (generation != _chatOlderGeneration
                    || _suspended
                    || !_chatAutoLoadArmed
                    || Messages.ChatVisibility != Visibility.Visible)
                {
                    return;
                }

                if (Messages.ChatRenderRemaining <= 0)
                {
                    return;
                }
            }

            // 网络那段用户可能已经往下滚了：预取只藏在左侧，这里不要再把他拽回顶部。
            if (!IsChatNearTop())
            {
                return;
            }

            // 一批只放几条；如果这一批全是被撤回等不可见行，继续再放一小批，
            // 但最多三批，绝不把一整页同步灌进 ListView。
            for (int pass = 0; pass < 3 && Messages.ChatRenderRemaining > 0; pass++)
            {
                int rowsBefore = Messages.ChatRows.Count;
                int remainingBefore = Messages.ChatRenderRemaining;
                await Messages.RevealOlderChatRowsAsync(ChatOlderRevealBatchSize);
                if (generation != _chatOlderGeneration
                    || _suspended
                    || !_chatAutoLoadArmed
                    || Messages.ChatVisibility != Visibility.Visible)
                {
                    return;
                }

                if (Messages.ChatRows.Count > rowsBefore
                    || Messages.ChatRenderRemaining >= remainingBefore)
                {
                    break;
                }
            }

            bool changed = Messages.ChatRows.Count > beforeRows
                || Messages.ChatRenderRemaining < beforeRemaining;
            if (!changed || FindChatAnchor(Messages.ChatRows, anchor) is not { } keep)
            {
                return;
            }

            AnchorChatRowAfterOlder(keep);
            App.Log($"MSG 顶部分页 · +{Messages.ChatRows.Count - beforeRows} 行"
                + $" · 剩余本地 {Messages.ChatRenderRemaining}");

            // 当前页最后一小批已经放完：趁用户还在往上翻，把再前一页先取回来藏着。
            if (Messages.ChatRenderRemaining <= 0 && Messages.CanPrefetchOlder)
            {
                _ = PrefetchOlderPageAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // 换会话/收起面板主动作废。
        }
        catch (Exception ex)
        {
            App.Log("MSG 顶部分页失败 · " + ex.Message);
        }
        finally
        {
            if (generation == _chatOlderGeneration)
            {
                _chatOlderLoading = false;
            }
        }
    }

    private Task<int> PrefetchOlderPageAsync()
    {
        if (_chatOlderPrefetch is { IsCompleted: false } running
            && _chatOlderPrefetchGeneration == _chatOlderGeneration)
        {
            return running;
        }

        if (!_chatAutoLoadArmed
            || _suspended
            || !Messages.CanPrefetchOlder)
        {
            return Task.FromResult(0);
        }

        int generation = _chatOlderGeneration;
        Task<int> task = PrefetchOlderPageCoreAsync(generation);
        _chatOlderPrefetch = task;
        _chatOlderPrefetchGeneration = generation;
        return task;
    }

    private async Task<int> PrefetchOlderPageCoreAsync(int generation)
    {
        try
        {
            int added = await Messages.LoadOlderPageAsync();
            if (generation == _chatOlderGeneration && added > 0)
            {
                App.Log($"MSG 前页预取 · {added} 条");
            }

            return added;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            if (generation == _chatOlderGeneration)
            {
                App.Log("MSG 前页预取失败 · " + ex.Message);
            }

            return 0;
        }
    }

    /// <summary>
    /// 顶部插入新行后只把旧首行贴回视口上沿，不再调用会强制同步整窗布局的
    /// <see cref="JumpToChatRow"/>。用户继续上滚即可看到刚放行的那一小段。
    /// </summary>
    private void AnchorChatRowAfterOlder(ChatMessageRow anchor) =>
        ScrollChatRowIntoView(anchor, leading: true);

    private bool IsChatNearTop()
    {
        if (_chatView is not { } view)
        {
            return true;
        }

        ScrollViewer? viewer = _chatScroll ?? FindChatScrollViewer(view.MessageList);
        return viewer is null || viewer.VerticalOffset <= ChatOlderTriggerThreshold;
    }

    private static ChatMessageRow? FindChatAnchor(
        IReadOnlyList<ChatMessageRow> rows,
        ChatMessageRow? anchor)
    {
        if (anchor is null)
        {
            return null;
        }

        if (rows.Contains(anchor))
        {
            return anchor;   // 本地放行只往头部插，原对象还在
        }

        if (anchor.ServerId > 0)
        {
            foreach (ChatMessageRow row in rows)
            {
                if (row.ServerId == anchor.ServerId)
                {
                    return row;
                }
            }

            return null;
        }

        if (anchor.SortUs > 0)
        {
            foreach (ChatMessageRow row in rows)
            {
                if (row.SortUs == anchor.SortUs
                    && string.Equals(row.SourceSenderUid, anchor.SourceSenderUid, StringComparison.Ordinal))
                {
                    return row;
                }
            }
        }

        return null;
    }

    private void StopChatOlder()
    {
        _chatOlderGeneration++;
        _chatOlderLoading = false;
        _chatOlderPrefetch = null;
        _chatOlderPrefetchGeneration = 0;
    }

    /// <summary>
    /// 视口位置与用户明确的上翻操作共同决定是否贴底。数据源改动引起的 extent 变化
    /// 只更新滚动坐标，不会撤销当前跟底意图。
    /// </summary>
    private bool IsChatAtBottom()
    {
        if (_chatBottomFollowCancelled)
        {
            return false;
        }

        if (_chatView is not { } view || FindChatScrollViewer(view.MessageList) is not { } viewer)
        {
            return true;
        }

        return viewer.ScrollableHeight - viewer.VerticalOffset <= 24;
    }

    /// <summary>
    /// 跟随当前会话底部。滚动范围变化后持续贴合最新 extent，直到用户主动上翻或跳到历史行。
    /// 重入只重置当前调度，不叠加定时器。
    /// </summary>
    private void FollowChatBottom()
    {
        // 正在跳落点：谁也别在这 600ms 里把视图往底部拽（发送回执、轮询都会来这一发）。
        // 停在历史锚点那一屏时同理：那一屏的落点是用户点出来的，跟底会把它一脚踢回最新。
        if (_suspended || _chatView is not { } view || _jumpRow is not null || Messages.ChatAtHistoryAnchor
            || Messages.ChatVisibility != Visibility.Visible
            || Messages.ChatRows.Count == 0)
        {
            return;
        }

        _chatBottomFollowCancelled = false;
        _chatBottomFollowActive = true;
        _chatUserScrollDirection = 0;
        StopChatViewport();
        _chatViewportPhase = ChatViewportPhase.Following;
        _chatViewportTicks = 0;
        EnsureChatViewportTimer().Start();
        long startedAt = Environment.TickCount64;
        PinChatToBottomOnce();
        App.Log($"MSG 跟底 · {Messages.ChatRows.Count} 行 · {Environment.TickCount64 - startedAt}ms");
        if (FindChatScrollViewer(view.MessageList) is { } viewer)
        {
            App.Log($"MSG 跟底视口 · 内容 {viewer.ScrollableHeight:F0} · 偏移 {viewer.VerticalOffset:F0}" +
                $" · 视口 {viewer.ViewportHeight:F0}");
        }
    }

    private DispatcherQueueTimer EnsureChatViewportTimer()
    {
        if (_chatViewportTimer is null)
        {
            _chatViewportTimer = DispatcherQueue.CreateTimer();
            _chatViewportTimer.Interval = TimeSpan.FromMilliseconds(50);
            _chatViewportTimer.IsRepeating = true;
            _chatViewportTimer.Tick += OnChatViewportTick;
        }

        return _chatViewportTimer;
    }

    private void StopChatViewport()
    {
        _chatViewportGeneration++;
        _chatViewportTimer?.Stop();
        _chatViewportPhase = ChatViewportPhase.Idle;
        _chatViewportTicks = 0;
        _chatFillDelayTicks = 0;
        _chatBottomPinPending = false;
        _chatBottomPinTarget = double.NaN;
        _chatRevealAwaitingLayout = false;
    }

    private void StopFollow()
    {
        if (_chatViewportPhase == ChatViewportPhase.Following)
        {
            StopChatViewport();
        }
    }

    private void StartChatFill()
    {
        StopChatFill();
        if (!Messages.CanRevealAtBottom)
        {
            return;
        }

        _chatFillRequested = true;
        if (_chatViewportPhase == ChatViewportPhase.Idle)
        {
            BeginChatReveal();
        }
    }

    private void StopChatFill()
    {
        _chatFillRequested = false;
        if (_chatViewportPhase == ChatViewportPhase.Revealing)
        {
            StopChatViewport();
        }
    }

    private void BeginChatReveal()
    {
        if (!_chatFillRequested)
        {
            StopChatViewport();
            return;
        }

        if (!Messages.CanRevealAtBottom)
        {
            // 最后一批已经放完，但贴底滚动还没落地：再多跑一拍把它收干净。
            if (_chatBottomPinPending && !PinChatToBottomOnce())
            {
                return;
            }

            StopChatViewport();
            return;
        }

        _chatViewportPhase = ChatViewportPhase.Revealing;
        _chatViewportTicks = 0;
        _chatFillDelayTicks = 2;
        EnsureChatViewportTimer().Start();
    }

    private async void OnChatViewportTick(DispatcherQueueTimer sender, object args)
    {
        if (_suspended
            || Messages.ChatVisibility != Visibility.Visible
            || Messages.ChatRows.Count == 0)
        {
            StopChatViewport();
            return;
        }

        if (_chatViewportPhase == ChatViewportPhase.Following)
        {
            _chatViewportTicks++;
            if (_chatViewportTicks >= 2 && PinChatToBottomOnce())
            {
                _chatAutoLoadArmed = true;
                if (_chatFillRequested)
                {
                    BeginChatReveal();
                }
                else
                {
                    StopChatViewport();
                }

                return;
            }

            return;
        }

        if (_chatViewportPhase != ChatViewportPhase.Revealing)
        {
            StopChatViewport();
            return;
        }

        if (!_chatFillRequested)
        {
            StopChatViewport();
            return;
        }

        if (_chatRevealAwaitingLayout)
        {
            if (_chatLayoutGeneration == _chatRevealLayoutGeneration)
            {
                return;
            }

            _chatRevealAwaitingLayout = false;
        }

        if (!Messages.CanRevealAtBottom)
        {
            if (!PinChatToBottomOnce())
            {
                return;
            }

            StopChatViewport();
            return;
        }

        if (_chatFillDelayTicks > 0)
        {
            _chatFillDelayTicks--;
            return;
        }

        if (_chatRevealInFlight)
        {
            return;
        }

        // 上一批头部插行后先把最后一行的底边真正量回视口底，再放下一批；
        // 否则 StackLayout 的高度估算还在修，连续 BringIntoView 会来回抽。
        if (!PinChatToBottomOnce())
        {
            return;
        }

        int generation = _chatViewportGeneration;
        int layoutGeneration = _chatLayoutGeneration;
        int rowsBefore = Messages.ChatRows.Count;
        _chatRevealInFlight = true;
        _chatViewportTicks++;
        try
        {
            await Messages.RevealOlderChatRowsAsync(ChatRevealBatchSize);
            if (generation != _chatViewportGeneration || _chatViewportPhase != ChatViewportPhase.Revealing)
            {
                return;
            }

            _chatRevealAwaitingLayout = Messages.ChatRows.Count != rowsBefore
                && _chatLayoutGeneration == layoutGeneration;
            _chatRevealLayoutGeneration = layoutGeneration;

            if (_chatViewportTicks >= 60)
            {
                StopChatViewport();
            }
        }
        catch (Exception ex)
        {
            if (generation == _chatViewportGeneration)
            {
                StopChatViewport();
            }

            App.Log("MSG 历史填充调度失败 · " + ex.Message);
        }
        finally
        {
            _chatRevealInFlight = false;
        }
    }

    private bool IsChatNearBottom()
    {
        if (_chatView is not { } view || FindChatScrollViewer(view.MessageList) is not { } viewer)
        {
            return true;
        }

        return viewer.ScrollableHeight - viewer.VerticalOffset <= 160;
    }

    private static bool IsChatScrollAtBottom(ScrollViewer viewer) =>
        viewer.ScrollableHeight - viewer.VerticalOffset <= 24;

    /// <summary>
    /// 跟底的一拍：直接把视口推到滚动上限。WinUI 自己会把目标夹到真实 extent，不会冲过内容尾；
    /// 虚拟化布局的 extent 还是估值时会短一节，下一拍再补即可（逐拍收敛）。
    /// <para>
    /// **不再拿末行的 TransformToVisual 量差值**：ItemsRepeater + 自定义虚拟化布局下，
    /// 末行相对视口的 y 实测会给出 -1 万像素这种假值（内容 1524/视口 565），delta 永远为负，
    /// 于是既不滚也不判贴底——起步填充卡在首屏 10 行、往上也翻不动（2026-11-29 真机取证）。
    /// 滚动上限 / VerticalOffset / ViewportHeight 这三个数是自洽的，只认它们。
    /// </para>
    /// 返回 true 表示已经贴住视口底。
    /// </summary>
    private bool PinChatToBottomOnce()
    {
        if (Messages.ChatRows.Count == 0)
        {
            _chatBottomPinPending = false;
            return true;
        }

        if (_chatView is not { } view
            || FindChatScrollViewer(view.MessageList) is not { } viewer
            || viewer.ViewportHeight <= 0)
        {
            _chatBottomPinPending = true;
            return false;
        }

        double bottom = viewer.ScrollableHeight;
        bool pinned = bottom - viewer.VerticalOffset <= ChatBottomPinTolerance;
        _chatBottomPinPending = !pinned;
        if (pinned)
        {
            _chatBottomPinTarget = double.NaN;
        }
        else if (double.IsNaN(_chatBottomPinTarget)
                 || Math.Abs(_chatBottomPinTarget - bottom) > ChatBottomPinTolerance)
        {
            _chatBottomPinTarget = bottom;
            viewer.ChangeView(null, bottom, null, disableAnimation: true);
        }

        return pinned;
    }

    /// <summary>
    /// 依据虚拟布局的累计行高定位目标索引。目标容器实化后，随实测行高校正偏移并等待稳定，
    /// 再执行高亮。用户切会话或收起面板时由 <see cref="StopJump"/> 停止定位。
    /// </summary>
    private void JumpToChatRow(ChatMessageRow row, Action? after = null)
    {
        _chatBottomFollowCancelled = true;
        _chatBottomFollowActive = false;
        _chatUserScrollDirection = 0;
        StopChatViewport();
        StopJump();

        _jumpRow = row;
        _jumpServerId = row.ServerId;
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

        App.Log($"MSG 跳转落点超时 · {_jumpTicks}拍 · server={_jumpServerId} · 行数={Messages.ChatRows.Count}");
        Messages.ReportChatNavigationFailure("聊天记录位置尚未稳定，请重新点选搜索结果");
        StopJump();
    }

    /// <summary>行高与容器实化后允许的最大定位等待拍数。</summary>
    private const int JumpMaxTicks = 60;

    /// <summary>视口与目标偏移差多少以内算"停住了"（DIP）。</summary>
    private const double JumpSettleTolerance = 4;

    /// <summary>
    /// 根据目标索引和当前布局前缀定位。后续布局测量改变累计高度时重新计算绝对偏移，
    /// 目标容器绑定到目标行并连续两拍保持落点后才点亮高亮。
    /// </summary>
    private void JumpOnce()
    {
        if (_chatView is not { } view || _jumpRow is not { } row)
        {
            StopJump();
            return;
        }

        if (!Messages.ChatRows.Contains(row))
        {
            ChatMessageRow? replacement = _jumpServerId > 0
                ? Messages.ChatRows.FirstOrDefault(candidate => candidate.ServerId == _jumpServerId)
                : null;
            if (replacement is null)
            {
                Messages.ReportChatNavigationFailure("目标聊天记录已从当前列表移除");
                StopJump();
                return;
            }

            _jumpRow = row = replacement;
        }

        if (FindChatScrollViewer(view.MessageList) is not { } viewer || viewer.ViewportHeight <= 0)
        {
            return;
        }

        int index = ChatRowIndex(row);
        double top;
        double height;
        if (view.MessageList.Layout is ChatVirtualizingStackLayout layout)
        {
            if (!layout.TryGetItemBounds(index, out top, out height))
            {
                return;
            }

            _jumpTarget = ChatRowCenterOffset(view, viewer, top, height);
        }
        else if (ContainerForChatRow(row) is ChatRowContainer item && item.ActualHeight > 0)
        {
            double y = item.TransformToVisual(view.MessageList).TransformPoint(new Point(0, 0)).Y;
            _jumpTarget = ChatRowCenterOffset(view, viewer, y, item.ActualHeight);
        }
        else
        {
            _jumpTarget = double.NaN;
            _jumpHolds = 0;
            ScrollChatRowIntoView(row, leading: true);
            return;
        }

        if (double.IsNaN(_jumpTarget))
        {
            return;
        }

        if (Math.Abs(viewer.VerticalOffset - _jumpTarget) > JumpSettleTolerance)
        {
            _jumpHolds = 0;
            viewer.ChangeView(null, _jumpTarget, null, disableAnimation: true);
            return;
        }

        if (ContainerForChatRow(row) is not ChatRowContainer { ActualHeight: > 0 })
        {
            _jumpHolds = 0;
            return;
        }

        if (++_jumpHolds >= 2)
        {
            AfterJump();
        }
    }

    private static double ChatRowCenterOffset(
        ChatDetailView view, ScrollViewer viewer, double top, double height) =>
        Math.Clamp(
            top + view.MessageScroll.Padding.Top + (height / 2) - (viewer.ViewportHeight / 2),
            0,
            Math.Max(0, viewer.ScrollableHeight));

    /// <summary>收尾：停表、报一句日志、点高亮。<c>after</c> 要在 StopJump 之前取出来。</summary>
    private void AfterJump()
    {
        Action? after = _jumpAfter;
        int ticks = _jumpTicks;
        string where = _chatView is { } view && FindChatScrollViewer(view.MessageList) is { } viewer
            ? $"偏移 {viewer.VerticalOffset:F0}/{viewer.ScrollableHeight:F0} · 期望 {_jumpTarget:F0}"
            : "视口量不到";
        StopJump();
        App.Log($"MSG 跳转落点就位 · {ticks + 1}拍 · {where}");
        after?.Invoke();   // 点高亮（Flashed 状态由 ChatRowContainerStyle 里的模板演）
    }

    private void StopJump()
    {
        _chatJumpTimer?.Stop();
        _jumpRow = null;
        _jumpServerId = 0;
        _jumpAfter = null;
        _jumpTarget = double.NaN;
        _jumpHolds = 0;
    }

    /// <summary>
    /// 自己发出去的那条进场：上浮 12px + 淡入整套写在 ChatRowContainerStyle 的 <c>SendIn</c> 状态里，
    /// 这里只负责把容器逼出来再切状态。布局不能省——容器要到下一趟布局才生成，晚一拍再切状态的话
    /// 那行会先以静止态画出来一下再"啪"地开演（闪一下）。滚到底由发送流程统一调 FollowChatBottom。
    /// </summary>
    private void PlaySentRowMotion()
    {
        if (_chatView is not { } view
            || Messages.ChatRows.Count == 0
            || Messages.ChatVisibility != Visibility.Visible)
        {
            return;
        }

        view.MessageList.UpdateLayout();

        if (ContainerForChatRow(Messages.ChatRows[^1]) is not { } item)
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

        if (_wiredFeed is not null)
        {
            _wiredFeed.ImMessagePushed -= OnImMessagePushed;
            _wiredFeed.ImPushStateChanged -= OnImPushStateChanged;
        }

        _wiredFeed = feed;
        feed.ImMessagePushed += OnImMessagePushed;
        feed.ImPushStateChanged += OnImPushStateChanged;
    }

    /// <summary>会话资料刷新事件按门面实例对账：摘旧的、挂新的（热切换后新插件才会抬这一发）。</summary>
    private void WireProfilesRefreshed()
    {
        if (!Douyin.Attached)
        {
            return;
        }

        IDouyinFeed feed = Douyin.Feed;
        if (ReferenceEquals(_profilesFeed, feed))
        {
            return;
        }

        if (_profilesFeed is not null)
        {
            _profilesFeed.ImProfilesRefreshed -= OnImProfilesRefreshed;
        }

        _profilesFeed = feed;
        feed.ImProfilesRefreshed += OnImProfilesRefreshed;
    }

    /// <summary>
    /// 宿主热切换取数后端（<see cref="Douyin.FeedChanged"/>）后重挂事件：推送两条 + 资料刷新。
    /// 切回 UI 线程做（事件回调在切换那一拍的后台/UI 线程都可能来）。
    /// </summary>
    private void OnBackendFeedChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        WirePush();
        WireProfilesRefreshed();
    });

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
    // 现在数据层（MessagesViewModel.RebuildChatRowsAsync）保证集合永不发 Reset、稳态一个 Replace 都不发，
    // 视口本来就不需要人去救；界面只在明确要贴底时 FollowChatBottom，判据每次现读视口。

    /// <summary>聊天列表的滚动宿主：ItemsRepeater 不自带 ScrollViewer，统一认 ChatScroll。</summary>
    private ScrollViewer? FindChatScrollViewer(DependencyObject root)
    {
        if (_chatView is not { } view)
        {
            return null;
        }

        if (ReferenceEquals(root, view.MessageList))
        {
            return view.MessageScroll;
        }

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

    public DataTemplate SelectTemplateForRow(ChatMessageRow row) =>
        row is { IsSystem: true, IsRecallNotice: false }
            ? SystemTemplate ?? MessageTemplate!
            : MessageTemplate!;

    protected override DataTemplate SelectTemplateCore(object item) =>
        item is ChatMessageRow row
            ? SelectTemplateForRow(row)
            : MessageTemplate!;

    protected override DataTemplate SelectTemplateCore(object item, DependencyObject container) =>
        SelectTemplateCore(item);
}

/// <summary>ItemsRepeater 的元素工厂：沿用 ChatTemplateSelector 分流，元素池只归当前 ChatDetailView。</summary>
public sealed partial class ChatMessageElementFactory : IElementFactory
{
    private const int MaxRecycledPerTemplate = 64;

    private readonly Dictionary<UIElement, DataTemplate> _templates = [];
    private readonly Dictionary<DataTemplate, Stack<UIElement>> _recycled = [];

    public ChatTemplateSelector? Selector { get; set; }

    public UIElement GetElement(ElementFactoryGetArgs args)
    {
        DataTemplate template = args.Data is ChatMessageRow row
            ? Selector?.SelectTemplateForRow(row) ?? throw new InvalidOperationException("聊天行模板未配置")
            : throw new InvalidOperationException("聊天行数据源类型不正确");
        UIElement element = TakeRecycled(template)
            ?? template.LoadContent() as UIElement
            ?? throw new InvalidOperationException("聊天行模板没有生成 UIElement");
        if (element is FrameworkElement root)
        {
            root.DataContext = args.Data;
        }

        _templates[element] = template;
        return element;
    }

    public void RecycleElement(ElementFactoryRecycleArgs args)
    {
        if (args.Element is not { } element || !_templates.Remove(element, out DataTemplate? template))
        {
            return;
        }

        if (element is FrameworkElement root)
        {
            RecycleTemplateBindings(root);
            root.DataContext = null;
        }

        // 转场时旧 ItemsRepeater 可能还没把元素从自己的子级摘掉；这类元素宁可丢掉，
        // 也不能放进池里再交给布局。模板本身跨 ChatDetailView 共用，不能把回收权交回
        // DataTemplate，否则新页会从它的共享池拿到仍挂在旧页下面的元素。
        if (HasParent(element))
        {
            return;
        }

        if (!_recycled.TryGetValue(template, out Stack<UIElement>? pool))
        {
            pool = [];
            _recycled[template] = pool;
        }
        if (pool.Count < MaxRecycledPerTemplate)
        {
            pool.Push(element);
        }
    }

    /// <summary>聊天页整棵释放时清掉模板对行控件的反向引用，别让已离开页面的元素被工厂留住。</summary>
    public void Reset()
    {
        foreach (UIElement element in _templates.Keys.ToArray())
        {
            if (element is FrameworkElement root)
            {
                RecycleTemplateBindings(root);
            }
            ClearDataContext(element);
        }
        foreach (Stack<UIElement> pool in _recycled.Values)
        {
            foreach (UIElement element in pool)
            {
                ClearDataContext(element);
            }
        }

        _templates.Clear();
        _recycled.Clear();
    }

    private UIElement? TakeRecycled(DataTemplate template)
    {
        if (!_recycled.TryGetValue(template, out Stack<UIElement>? pool))
        {
            return null;
        }

        while (pool.Count > 0)
        {
            UIElement element = pool.Pop();
            if (!HasParent(element))
            {
                return element;
            }
        }

        return null;
    }

    private static bool HasParent(UIElement element) =>
        element is FrameworkElement { Parent: not null }
        || VisualTreeHelper.GetParent(element) is not null;

    private static void ClearDataContext(UIElement element)
    {
        if (element is FrameworkElement root)
        {
            root.DataContext = null;
        }
    }

    private static void RecycleTemplateBindings(FrameworkElement root)
    {
        if (DataTemplate.GetExtensionInstance(root) is Microsoft.UI.Xaml.Markup.IDataTemplateComponent bindings)
        {
            bindings.Recycle();
        }
    }
}

/// <summary>聊天行在 ItemsRepeater 里的容器：承接原 ListViewItem 的高亮与发送进场状态。</summary>
public sealed partial class ChatRowContainer : ContentControl
{
}

/// <summary>按 ChatKind 只实例化当前消息真正需要的正文模板，避免每个文字行也建分享卡和图片管线。</summary>
public sealed partial class ChatBodyTemplateSelector : DataTemplateSelector
{
    public DataTemplate? TextTemplate { get; set; }

    public DataTemplate? PlainTextTemplate { get; set; }

    public DataTemplate? PhotoTemplate { get; set; }

    public DataTemplate? StickerTemplate { get; set; }

    public DataTemplate? ShareTemplate { get; set; }

    public DataTemplate? MergeTemplate { get; set; }

    public DataTemplate? RecallTemplate { get; set; }

    protected override DataTemplate SelectTemplateCore(object item)
    {
        if (item is not ChatMessageRow row)
        {
            return TextTemplate!;
        }

        return row.Kind switch
        {
            ChatKind.Text when row.UsesPlainTextBody => PlainTextTemplate ?? TextTemplate!,
            ChatKind.Photo => PhotoTemplate!,
            ChatKind.Sticker => StickerTemplate!,
            ChatKind.Share => ShareTemplate!,
            ChatKind.Merge => MergeTemplate!,
            ChatKind.Recall => RecallTemplate!,
            _ => TextTemplate!,
        };
    }

    protected override DataTemplate SelectTemplateCore(object item, DependencyObject container) =>
        SelectTemplateCore(item);
}
