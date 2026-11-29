using System.Collections.Specialized;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using WinDouYin.Contracts;
using WinDouYin.Controls;
using WinDouYin.ViewModels;
using Windows.UI.Core;
// Windows.System 整包引进来会和 Microsoft.UI.Dispatching 的 DispatcherQueueTimer 撞名，只借这一个枚举
using VirtualKey = Windows.System.VirtualKey;

namespace WinDouYin.Views;

/// <summary>
/// AI 抖音页。账与链路都在 <see cref="AiViewModel"/>，这一层只管四件"页面才做得了"的事：
/// 回车/按钮把问题交出去、回答增长时跟着滚到底、视频卡借主窗口的 Frame 开播放页、
/// 换号时把整段对话清掉重取推荐问题。
///
/// 页面缓存 Required：对话与滚动位置跟着页面活；账放在 <see cref="AiViewModel.Shared"/>，
/// 页面实例真被重建时也不会把正在收的那一发丢掉。
/// </summary>
public sealed partial class AiPage : Page
{
    private DispatcherQueueTimer? _scrollTimer;
    private LoginViewModel? _login;
    private bool _stickToBottom = true;
    private bool _hooked;
    private bool _openingVideo;

    /// <summary>这一发切会话是"从搜索落点进来的"：要跳命中的那一格，别再滚到底。</summary>
    private bool _jumpPending;

    /// <summary>当下要跳过去的那一格；null=没有欠着的跳转。</summary>
    private AiTurn? _jumpTurn;

    /// <summary>跳转要量的那枚块（真正涂色的那枚 TextBlock）。null=量整格。</summary>
    private FrameworkElement? _jumpHost;

    /// <summary>落点还差几发没补（每发跟着 150ms 那台滚动定时器走，见 <see cref="ApplyJumpTurn"/>）。</summary>
    private int _jumpTicks;

    /// <summary>落点最多补这么多发（10 × 150ms = 1.5 秒）：正文铺字与补图都在往里长，一发的量不够。</summary>
    private const int JumpSettleTicks = 10;

    /// <summary>落点那一格离视口上沿留的空白（0 就正好贴顶，看着像被切了一线）。</summary>
    private const double JumpTopGap = 16;

    /// <summary>当下这段对话里"处"的这一串：每一处 = 哪一格视图 + 这一格里的第几处，按文档顺序摊平。
    /// 处数是从每一格的渲染端要来的（它能涂几处才算几处），所以"第 3/12 处"那个分母不会和屏幕上对不上。</summary>
    private readonly List<(AiTurnView View, int Local)> _findCells = [];

    /// <summary>当下站在第几处（-1=没有）。</summary>
    private int _findIndex = -1;

    /// <summary>查找条开着而对话换了/长了：记一笔，等下一拍（150ms）统一重数一次，不在每次集合变动里重铺。</summary>
    private bool _findDirty;

    /// <summary>侧栏命中跳进来那一发欠着的"重数一遍并把涂色摆到那一处"。整段刚换过去时，
    /// 那一批视图还没 attach 上（<c>Loaded</c> 在布局之后才发），当场数会数出个空——跟着 150ms 那台定时器补几拍。</summary>
    private AiTurn? _pendingHit;

    /// <summary>那一处最多补这么多拍（8 × 150ms）：位就位了就不再补，别一直重铺整段。</summary>
    private const int HitSettleTicks = 8;

    private int _hitTicks;

    /// <summary>把查找框的字对齐成侧栏那个词时，别再触发一次重建（程序改写收的是同一个 TextChanged）。</summary>
    private bool _findSyncing;

    /// <summary>上一次 ViewChanged 看到的偏移。只拿它区分"内容长高了"和"视图被挪了"。</summary>
    private double _lastOffset;

    /// <summary>这次 ViewChanged 是我们自己那发 ChangeView 引起的，不算用户表态。</summary>
    private bool _programmaticScroll;

    /// <summary>下拉那枚选择是不是用户点的（初始化摆位时会补发一次 SelectionChanged，不能当表态）。</summary>
    private bool _enterModeReady;

    /// <summary>刻度条：一杠代表一问。杠与杠的间距上限——条数少时按这个走，多了按可用高度收窄。</summary>
    private const double RailPitchIdeal = 16;

    /// <summary>刻度条那一溜占掉的横向空档：正文列宽按视口夹住时多让出这一截，杠才不会压到最后一个字。</summary>
    private const double RailReserve = 14;

    /// <summary>刻度条自己能用的那一截高度要从对话面高里扣掉的：上 48 与 XAML 那枚 Margin 对齐，
    /// 下 56 是给右下角那枚「回到底」让位——不让，问得多了最后几根杠就压在钮底下。</summary>
    private const double RailVerticalInset = 48 + 56;

    /// <summary>刻度条当下摆到的间距/条数/站在第几杠（-1=没站）。只有数变了那一拍才重走一遍容器。</summary>
    private double _railPitch = -1;

    private int _railCount = -1;

    private int _railIndex = -1;

    /// <summary>上一次量刻度条时滚动面的偏移：视图没动就不逐格再量一遍落点。</summary>
    private double _railOffset = -1;

    /// <summary>刚点过一杠：这一杠先钉住亮着，等用户自己动视图再交还给"读到哪一杠"。
    /// 不钉的话，点到的那一问若已经在视口里，<see cref="ApplyJumpTurn"/> 那一句"已经看得见就不动"
    /// 压根不改偏移，亮的仍是视口上沿那一问——看着就是点下去没反应。</summary>
    private bool _railPinned;

    /// <summary>算"站在第几杠"的上沿判据。必须比 <see cref="JumpTopGap"/> 宽：跳转就是把那一问
    /// 停在视口上沿下 16 的位置上，卡着 16 以下才算"顶到上边"的话，跳过去亮的永远是它上面那一问。</summary>
    private const double RailTopEdge = JumpTopGap + 8;

    public AiPage()
    {
        InitializeComponent();
    }

    public AiViewModel ViewModel { get; } = AiViewModel.Shared;

    /// <summary>没登录时那枚「登录」：页面只喊一声，主窗口负责弹统一登录面板。</summary>
    public event Action? LoginRequested;

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (!_hooked)
        {
            _hooked = true;
            ViewModel.VideoOpenRequested += OnVideoOpenRequested;
            ViewModel.Turns.CollectionChanged += OnTurnsChanged;
            ViewModel.PropertyChanged += OnViewModelChanged;
            ViewModel.TurnJumpRequested += OnTurnJumpRequested;

            _login = ((App)Application.Current).ViewModel.LoginVM;
            _login.AccountChanged += OnAccountChanged;
        }

        ViewModel.RefreshLoginHint();
        _ = ViewModel.EnsurePromptsAsync();
        _ = ViewModel.EnsureHistoryAsync();
        DeepThinkToggle.IsChecked = ViewModel.DeepThink;
        ApplyEnterMode();
        ApplyPaneOpen(Settings().AiPaneOpen);   // 侧栏开合跨启动记住（XAML 那枚 True 只是没读过设置时的底）

        _scrollTimer ??= CreateScrollTimer();
        _scrollTimer.Start();
        HookGrow();

        _stickToBottom = true;
        ScrollToBottom();
        UpdateScrollLatest();
        DispatcherQueue.TryEnqueue(UpdateChatColumnWidth);
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _scrollTimer?.Stop();
        UnhookGrow();
        if (!_hooked)
        {
            return;
        }

        _hooked = false;
        ViewModel.VideoOpenRequested -= OnVideoOpenRequested;
        ViewModel.Turns.CollectionChanged -= OnTurnsChanged;
        ViewModel.PropertyChanged -= OnViewModelChanged;
        if (_login is not null)
        {
            _login.AccountChanged -= OnAccountChanged;
            _login = null;
        }
    }

    /// <summary>
    /// 对话列宽按视口夹在 860：一开始就是满宽。早先让 StackPanel 只给 MaxWidth，
    /// 骨架阶段内容没宽度，整张回答卡会缩成一小块，第一段字到了才撑开——跳一下很难看。
    /// </summary>
    private void UpdateChatColumnWidth()
    {
        // 48 = ChatScroll 左右 Padding（24+24），14 = 那枚自动收起的竖滚动条，RailReserve = 右边那列刻度条
        double available = ChatScroll.ActualWidth - 48 - 14 - RailReserve;
        if (available <= 0)
        {
            return;
        }

        ChatColumn.Width = Math.Min(860, Math.Max(280, available));
    }

    /// <summary>窗口/侧栏一改尺寸，浮着的详情卡就找不到北了（它是按被悬停那枚卡的格子摆的）——硬切。</summary>
    private void OnChatScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        CutGrow();
        UpdateChatColumnWidth();
        UpdateRail();
    }

    /// <summary>
    /// 回答在长的时候跟着底走，流收尾之后也一样——追问/视频卡会比正文晚一拍进树，
    /// 只按 IsStreaming 跟会在收流那一刻停手，最后一段永远差一点。用户往上翻过就停手，
    /// 等他点右下角那枚回到底部。
    /// </summary>
    private DispatcherQueueTimer CreateScrollTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(150);
        timer.IsRepeating = true;
        timer.Tick += (_, _) =>
        {
            if (!_hooked)
            {
                return;
            }

            // 查找条欠着的那一次重数（对话刚换/刚长，处数不能拿旧的）
            if (_findDirty)
            {
                _findDirty = false;
                RebuildFind(keepIndex: true);
            }

            // 侧栏命中欠着的那一处：视图就位了就数出来并只涂那一处，没就位下一拍再试
            if (_pendingHit is { } hit)
            {
                if (PaintHit(hit) || --_hitTicks <= 0)
                {
                    _pendingHit = null;
                }
            }

            // 搜索落点那一发：先补落点（这一拍正是"正文刚铺完一块"的那些拍），再管跟底
            if (_jumpTurn is not null)
            {
                if (--_jumpTicks <= 0)
                {
                    _jumpTurn = null;
                }
                else
                {
                    ApplyJumpTurn();
                }
            }

            // 刻度条：条数、间距、站在第几杠，都跟着这一拍补（刚点完一杠时那批容器还没就位，当场量会漏）
            UpdateRail();

            if (!_stickToBottom || !ViewModel.HasConversation ||
                ChatScroll.Visibility != Visibility.Visible)
            {
                return;
            }

            if (ChatScroll.ScrollableHeight - ChatScroll.VerticalOffset > 2)
            {
                ScrollToBottom();
            }
        };
        return timer;
    }

    /// <summary>滚到底（不走动画：动画会连着发好几发 ViewChanged，跟底判据会被自己那发搅浑）。</summary>
    private void ScrollToBottom()
    {
        // 一条新块刚进树时 ScrollableHeight 还是旧值，等这一帧布局完再滚
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ChatScroll.Visibility != Visibility.Visible)
            {
                return;
            }

            double target = ChatScroll.ScrollableHeight;
            if (Math.Abs(target - ChatScroll.VerticalOffset) < 0.5)
            {
                return; // 已经在底，不发这一下：发了也没有 ViewChanged，标记会挂在那里吃掉用户下一次滚动
            }

            _programmaticScroll = true;
            ChatScroll.ChangeView(null, target, null, disableAnimation: true);
            _lastOffset = ChatScroll.VerticalOffset;
        });
    }

    /// <summary>
    /// 跟底只看"用户有没有自己把视图挪走"，不拿内容增高反推：
    /// 新正文、视频卡、追问都会让 ScrollableHeight 变大，如果按剩余距离判，
    /// 一次内容增长就会把跟底关掉（实测第二次提问后停在半空）。
    /// 所以只对"偏移真的动了"的那次 ViewChanged 表态——增高只动 ScrollableHeight、不动偏移，
    /// 跟底留着；用户上翻、拖滚动条、点翻页箭头都会动偏移，那就撒手。
    /// 自己那发 ChangeView 也动偏移，但落点未必还在底（这 150ms 里又长出一块视频卡就是），
    /// 所以先用 <see cref="_programmaticScroll"/> 把它整个跳过，不让它替用户表态。
    /// </summary>
    private void OnChatViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        double offset = ChatScroll.VerticalOffset;

        if (_programmaticScroll)
        {
            _programmaticScroll = false;
            _lastOffset = offset;
            UpdateScrollLatest();
            return;
        }

        if (Math.Abs(offset - _lastOffset) >= 1.0)
        {
            _lastOffset = offset;
            // 阈值取得比一格滚轮（约 50px）还小：往上滚一格就该撒手，别等用户跟流抢那半屏
            _stickToBottom = ChatScroll.ScrollableHeight - offset <= 12;
            _jumpTurn = null;   // 用户自己动了视图，欠着的落点就别再补了
            _railPinned = false; // 同上：这一刻起"读到哪一杠"重新接管，点了那杠不再钉着
        }

        // 浮层与替身都不在滚动面里：对话一动就补一次位，并把当前那一枚收掉（锚卡已经不在原位了）
        FollowGrowOverlays();
        UpdateScrollLatest();
    }

    private void OnChatPointerWheel(object sender, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(ChatScroll).Properties.MouseWheelDelta;
        if (delta > 0)
        {
            _stickToBottom = false;
        }
        else if (ChatScroll.ScrollableHeight - ChatScroll.VerticalOffset <= 120)
        {
            _stickToBottom = true;
        }

        UpdateScrollLatest();
    }

    private void UpdateScrollLatest()
    {
        bool show = ViewModel.HasConversation &&
                    ChatScroll.Visibility == Visibility.Visible &&
                    !_stickToBottom &&
                    ChatScroll.ScrollableHeight - ChatScroll.VerticalOffset > 160;
        ScrollLatestButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnScrollLatestClick(object sender, RoutedEventArgs e)
    {
        _stickToBottom = true;
        _railPinned = false;    // 这一发是自己动的视图，点了那杠的钉该让位给"回到底"
        ScrollToBottom();
        UpdateScrollLatest();
    }

    private void OnTurnsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 刻度条那一杠得重认：换了一段会话（Reset）后偏移可能和上一段一模一样，
        // 不抹掉"站在第几杠"这笔，高亮会留在老位置上不动。
        _railIndex = -1;
        _railCount = -1;
        _railPinned = false;

        if (e.Action == NotifyCollectionChangedAction.Add)
        {
            // 新的一问进树：整段对话往下挪，浮着的那一枚锚卡已经不是原来那个位置了
            CutGrow();
            _stickToBottom = true;
            ScrollToBottom();
            DispatcherQueue.TryEnqueue(UpdateChatColumnWidth);
        }
        else if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            CutGrow();
        }

        // 查找条开着而对话换了/多了一问：词还在，处数与那一串"处"得重数——但不在集合变动里重铺，交给下一拍
        if (FindBar.Visibility == Visibility.Visible)
        {
            _findDirty = true;
        }

        UpdateScrollLatest();
    }

    private void OnViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AiViewModel.IsStreaming) &&
            !ViewModel.IsStreaming &&
            _stickToBottom)
        {
            ScrollToBottom();
        }
    }

    private async void OnSendClick(object sender, RoutedEventArgs e) => await SendDraftAsync();

    /// <summary>
    /// Enter 这一手归谁（挂在 PreviewKeyDown，理由写在 XAML 那枚输入框上）：
    /// 「Enter 发送」档 → 裸 Enter 发、Shift+Enter 换行；「Enter 换行」档 → 裸 Enter 换行、Ctrl+Enter 发。
    /// 该发的那一拍才标 Handled——不发的那一路整个交回给输入框，换行由它自己插。
    /// </summary>
    private async void OnComposerPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        // 中文输入法用回车选候选时也会走到这里；两档语义里"裸 Enter"归谁，看用户挑的那枚下拉。
        // 换行都让给 TextBox 自己（AcceptsReturn=True），所以只有该发的那一档才吃下这一拍。
        bool send = Settings().AiEnterSends
            ? !IsDown(VirtualKey.Shift)          // Enter 发送档：Shift+Enter 换行
            : IsDown(VirtualKey.Control);        // Enter 换行档：Ctrl+Enter 发送
        if (!send)
        {
            return;
        }

        e.Handled = true;
        await SendDraftAsync();
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    /// <summary>设置里那份共享账（AI 回车语义住在里面，跟其它设置一样由设置页那套防抖落盘）。</summary>
    private static AppSettingsViewModel Settings() => ((App)Application.Current).ViewModel.AppSettingsVM;

    /// <summary>
    /// 进页时把下拉摆到记住的那一档。<b>先关闸再选</b>：SelectedIndex 一落会补发一次 SelectionChanged，
    /// 不关闸就等于每次进这页都替用户"改"了一次设置。
    /// </summary>
    private void ApplyEnterMode()
    {
        _enterModeReady = false;
        EnterModeBox.SelectedIndex = Settings().AiEnterSends ? 0 : 1;
        _enterModeReady = true;
        PaintSendTip();
    }

    private void OnEnterModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_enterModeReady)
        {
            Settings().AiEnterSends = EnterModeBox.SelectedIndex == 0;
        }

        PaintSendTip();
    }

    /// <summary>发送钮的 tooltip 跟着这档走：说"发送（Enter）"却要点 Ctrl+Enter，是骗人。</summary>
    private void PaintSendTip() =>
        ToolTipService.SetToolTip(
            SendButton, Strings.Get(Settings().AiEnterSends ? "Ai_SendTipEnter" : "Ai_SendTipCtrl"));

    private async Task SendDraftAsync()
    {
        string question = Composer.Text.Trim();
        if (question.Length == 0 || ViewModel.IsStreaming)
        {
            return;
        }

        Composer.Text = string.Empty;
        ViewModel.Draft = string.Empty;
        _stickToBottom = true;
        ScrollToBottom();

        await ViewModel.SendAsync(question);
        if (_hooked)
        {
            Composer.Focus(FocusState.Programmatic);
        }
    }

    private void OnComposerTextChanged(object sender, TextChangedEventArgs e) =>
        ViewModel.Draft = Composer.Text;

    private void OnNewChatClick(object sender, RoutedEventArgs e)
    {
        ViewModel.NewChat();
        Composer.Text = string.Empty;
        DeepThinkToggle.IsChecked = ViewModel.DeepThink;
        _stickToBottom = true;
        Composer.Focus(FocusState.Programmatic);
    }

    private void OnPaneToggleClick(object sender, RoutedEventArgs e)
    {
        bool open = !AiSplit.IsPaneOpen;
        ApplyPaneOpen(open);

        // 只有用户点的这一下写它；进页按存着的值摆位那一路是读，不算表态（与评论面板开合同一条口径）。
        Settings().AiPaneOpen = open;
        DispatcherQueue.TryEnqueue(UpdateChatColumnWidth);
    }

    /// <summary>把侧栏摆到某一档：栏本体与那条接缝线一起走——收起后接缝就是页面左缘，
    /// 线留着就成了没人认领的竖线，所以这两笔不能分开写。</summary>
    private void ApplyPaneOpen(bool open)
    {
        AiSplit.IsPaneOpen = open;
        PaneDivider.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>侧栏点一段历史：账那边把当前这段归档、把那段接回界面，页面只管回到底并让输入框就位。</summary>
    private void OnHistoryClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AiConversation conversation })
        {
            return;
        }

        ViewModel.OpenHistory(conversation);
        if (_jumpPending)
        {
            // 从搜索落点进来的：排队里已经有 JumpToTurn 那一发，这里再滚一次会把落点盖掉
            _jumpPending = false;
        }
        else
        {
            _stickToBottom = true;
            ScrollToBottom();
        }

        DispatcherQueue.TryEnqueue(UpdateChatColumnWidth);
        Composer.Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// 搜索点进来那一发：账那边递来命中的那一格。这里先把查找框的字对齐成那个词（两处词不是一个，
    /// 下一处/上一处就会数一套涂一套），再把落点记下来——涂色那一处不能当场数：
    /// 整段刚换过去时那批视图还没 attach 上，得跟着 150ms 那台定时器补几拍（见 <see cref="PaintHit"/>）。
    /// </summary>
    private void OnTurnJumpRequested(object? sender, AiTurn turn)
    {
        _jumpPending = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            SyncFindBox();
            _pendingHit = turn;
            _hitTicks = HitSettleTicks;
            ScrollToTurn(turn);
        });
    }

    /// <summary>把命中那一格里的<b>第一处</b>涂出来（不是每一处一起亮）。返回有没有数到视图。</summary>
    private bool PaintHit(AiTurn turn)
    {
        if (!FindCells())
        {
            return false;
        }

        int at = _findCells.FindIndex(cell => ReferenceEquals(cell.View.Turn, turn));
        if (at < 0)
        {
            // 那一格里没有可涂的命中（比如只搜到作者那一行——作者不参与涂色）：不涂，滚动照旧
            FindCount.Text = string.Empty;
            return true;
        }

        GoToFind(at);
        return true;
    }

    /// <summary>侧栏命中跳进来时把查找框的字改成那个词。带闸门：改写会补发一次 TextChanged，
    /// 那一发会把人甩回第一处，正好把"站到命中的那一处"盖掉。</summary>
    private void SyncFindBox()
    {
        string word = ViewModel.HighlightWord;
        if (string.Equals(FindBox.Text, word, StringComparison.Ordinal))
        {
            return;
        }

        _findSyncing = true;
        FindBox.Text = word;
        _findSyncing = false;
    }

    /// <summary>把某一格摆进视口，并欠下"内容还在长，接着补几发"（补法见 <see cref="ApplyJumpTurn"/>）。
    /// <paramref name="anchor"/> 是真正涂色的那枚 TextBlock（有就量它，没有量整格）。</summary>
    private void ScrollToTurn(AiTurn turn, FrameworkElement? anchor = null)
    {
        _jumpTurn = turn;
        _jumpHost = anchor;
        _jumpTicks = JumpSettleTicks;
        TurnsList.UpdateLayout();
        ApplyJumpTurn();
    }

    /// <summary>把这一段的每一格按当下的词重涂（ItemsControl 的容器是 ContentPresenter，
    /// 它的 Content 是数据那一格，视图在容器底下——所以得从视觉树里收）。</summary>
    private void RefreshMarks()
    {
        var views = new List<AiTurnView>();
        CollectTemplateChildren(ChatColumn, views, 0);
        foreach (AiTurnView view in views)
        {
            view.RefreshMarks();
        }
    }

    /// <summary>
    /// 把命中那一截摆进视口。
    /// <b>锚的是涂色那枚 TextBlock，不是整格</b>：命中常在长回答的半腰里，按整格上沿跳，
    /// 人到了那一格、字还在视口外面（"只跳到对话泡"就是这么来的）。替身可能已被重铺换掉
    /// （Inlines 一刷就是新的一枚），不在树上了就退回整格。
    /// <b>已经在视口里就不动</b>：要的是"搜到的内容看得见"，不是"每次都顶到上沿"。
    /// <b>落点要连着补几发</b>：正文是 attach 之后按 70ms 合批才铺的，头一发量到的还是"没铺字"的高度，
    /// 跳过去自然停在错的地方（"要点两下才跳对"就是这么来的），而铺的每一拍都在把下面的格子往下挪。
    /// 补的节拍挂在 150ms 那台滚动定时器上（正是"刚铺完一块"的那些拍），落点对上了就不再补，
    /// 用户自己动了视图也不再补。
    /// <b>量的参照是 <c>ChatScroll.Content</c>，也就是被滚的那层本体（ChatColumn）</b>：
    /// ScrollViewer 是 ContentControl，它的 Content 就是我们塞进去的那个 StackPanel，不是模板里那层
    /// ScrollContentPresenter。所以这一手的 Y 已经是"内容坐标"（与滚到哪无关），
    /// 再叠一次 VerticalOffset 等于把它算两遍——target 直接爆到 ScrollableHeight 之外，被夹到底，
    /// 看着就是"跳了，但停在原地"。判可见的那一发才相对 ScrollViewer 本体量（那才是视口坐标）。
    /// </summary>
    private void ApplyJumpTurn()
    {
        if (_jumpTurn is not { } turn ||
            TurnsList.ContainerFromItem(turn) is not FrameworkElement node ||
            ChatScroll.Content is not FrameworkElement content)
        {
            return;
        }

        _stickToBottom = false;
        FrameworkElement anchor = _jumpHost is { } host && host.Parent is not null ? host : node;

        // 已整个在视口里就不动（带半像素容差）
        Rect boxInView = anchor.TransformToVisual(ChatScroll)
            .TransformBounds(new Rect(0, 0, anchor.ActualWidth, anchor.ActualHeight));
        if (boxInView.Y >= -0.5 && boxInView.Y + boxInView.Height <= ChatScroll.ViewportHeight + 0.5)
        {
            _jumpTicks = 0;
            return;
        }

        Rect box = anchor.TransformToVisual(content)
            .TransformBounds(new Rect(0, 0, anchor.ActualWidth, anchor.ActualHeight));
        double target = Math.Max(0, box.Y - JumpTopGap);
        if (Math.Abs(target - ChatScroll.VerticalOffset) < 0.5)
        {
            _jumpTicks = 0;   // 已经落在点上，欠的那几发不用补了
            return;
        }

        // 不走动画：动画会连着发好几发 ViewChanged，补的那几发会跟它抢
        _programmaticScroll = true;
        ChatScroll.ChangeView(null, target, null, disableAnimation: true);
        _lastOffset = ChatScroll.VerticalOffset;
    }

    /// <summary>
    /// 重排右侧那列刻度条。三件事一趟办完：
    /// <b>摆不摆</b>——不足两问就整条收起（一根杠没得跳），空态那一路也跟着收；
    /// <b>间距</b>——上限 <see cref="RailPitchIdeal"/>，问得多就按可用高度收窄，窄到比杠本身还薄就贴着排
    /// （几根并成一条，按小地图那套走，不额外做第二形态）；
    /// <b>站在第几杠</b>——从上往下找"上沿已经顶过视口上边"的最后一格，那一杠换成强调色。
    /// 容器是模板套出来的，刚加了一问时那一格还没生成，所以这一趟没走全（有容器取不到）就不落账，
    /// 下一拍（150ms）再来一遍——与跳转落点补几发同一个道理。
    /// </summary>
    private void UpdateRail()
    {
        int count = ViewModel.Turns.Count;
        double available = ChatScroll.ActualHeight - RailVerticalInset;
        if (count < 2 || ChatScroll.Visibility != Visibility.Visible || available <= 0)
        {
            TurnRail.Visibility = Visibility.Collapsed;
            _railIndex = -1;
            _railCount = -1;
            return;
        }

        TurnRail.Visibility = Visibility.Visible;
        double pitch = Math.Min(RailPitchIdeal, available / count);
        TurnRail.Height = pitch * count;

        if (_railCount != count || Math.Abs(_railPitch - pitch) > 0.5)
        {
            int missing = 0;
            for (int i = 0; i < count; i++)
            {
                if (RailButtonAt(i) is { } mark)
                {
                    mark.Height = pitch;
                }
                else
                {
                    missing++;
                }
            }

            if (missing > 0)
            {
                return; // 还有格子没生成：这一趟不算数，下一拍重来
            }

            _railPitch = pitch;
            _railCount = count;
        }

        double offset = ChatScroll.VerticalOffset;
        if (_railPinned && _railIndex >= 0)
        {
            return; // 点过一杠之后先亮那一杠，用户自己动了视图才交还（交还点见 OnChatViewChanged）
        }

        if (_railIndex >= 0 && Math.Abs(offset - _railOffset) < 0.5)
        {
            return; // 视图没挪，站在第几杠还是那个
        }

        _railOffset = offset;
        int at = 0;
        for (int i = 0; i < count; i++)
        {
            if (TurnsList.ContainerFromItem(ViewModel.Turns[i]) is not FrameworkElement node)
            {
                continue;
            }

            Rect box = node.TransformToVisual(ChatScroll)
                .TransformBounds(new Rect(0, 0, node.ActualWidth, node.ActualHeight));
            if (box.Y > RailTopEdge)
            {
                break; // 从上往下排的，这一格还没顶到上边，后面的更不用看
            }

            at = i;
        }

        PaintRail(_railIndex, current: false);
        PaintRail(at, current: true);
        _railIndex = at;
    }

    /// <summary>刻度条第 index 杠的那枚钮。容器是 ContentPresenter，本体重在它底下的模板里——
    /// 与对话区收 <c>AiTurnView</c> 同一双手（第 97 条：容器的 Content 是数据项，不是模板视图）。</summary>
    private Button? RailButtonAt(int index)
    {
        if (index >= ViewModel.Turns.Count ||
            TurnRail.ContainerFromItem(ViewModel.Turns[index]) is not DependencyObject container)
        {
            return null;
        }

        var marks = new List<Button>();
        CollectTemplateChildren(container, marks, 0);
        return marks.Count > 0 ? marks[0] : null;
    }

    /// <summary>把某一杠换成/换下亮档——只碰这两杠，不整列重铺。</summary>
    private void PaintRail(int index, bool current)
    {
        if (RailBarAt(index) is { } bar)
        {
            bar.Visibility = current ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>第 index 杠那枚"亮档"Border。取不到就是这一杠还没生成（或模板那两层改了）——
    /// 宁可这一拍不亮，也不拿现取资源的查找去试：那条路失败是静默的。</summary>
    private Border? RailBarAt(int index)
    {
        if (index < 0 || index >= ViewModel.Turns.Count ||
            RailButtonAt(index)?.Content is not Grid box || box.Children.Count < 2)
        {
            return null;
        }

        return box.Children[1] as Border;
    }

    /// <summary>点一杠 = 跳到那一问，并把这一杠当场点亮、钉住。落点、补发、"已经在视口里就不动"
    /// 全交回 <see cref="ScrollToTurn"/>，与 Ctrl+F 那一发同一条路——所以停在半腰里那种毛病不会在这儿再长一遍。
    /// <b>亮与钉都得在这儿自己来一发</b>：跳转不一定动偏移（那一问本来就看得见），
    /// 只等 150ms 那一拍按偏移反推，点的这一杠就永远轮不到亮。</summary>
    private void OnRailMarkClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AiTurn turn })
        {
            return;
        }

        int at = ViewModel.Turns.IndexOf(turn);
        ScrollToTurn(turn);

        if (at < 0)
        {
            return;
        }

        PaintRail(_railIndex, current: false);
        PaintRail(at, current: true);
        _railIndex = at;
        _railPinned = true;
        _railOffset = ChatScroll.VerticalOffset;
    }

    /// <summary>滚轮落在刻度条上：它画在滚动面之外，事件冒泡不到 ChatScroll，不手动转一下就滚不动
    /// （第 72 条同一件事，换算沿用浮层那档系数）。</summary>
    private void OnRailPointerWheel(object sender, PointerRoutedEventArgs e)
    {
        double delta = e.GetCurrentPoint(TurnRail).Properties.MouseWheelDelta *
            HoverGrowKit.WheelPixelsPerNotch / HoverGrowKit.WheelNotch;
        double target = Math.Clamp(
            ChatScroll.VerticalOffset - delta, 0, Math.Max(0, ChatScroll.ScrollableHeight));
        if (Math.Abs(target - ChatScroll.VerticalOffset) < 0.5)
        {
            // 已经滚到头的这一发不发：发了收不到 ViewChanged，_programmaticScroll 会挂在那里
            // 把用户下一次真滚动吃掉（跟 ScrollToBottom 那句早退同一件事）。
            return;
        }

        _programmaticScroll = true;
        ChatScroll.ChangeView(null, target, null, disableAnimation: true);
        _lastOffset = ChatScroll.VerticalOffset;
        _stickToBottom = ChatScroll.ScrollableHeight - ChatScroll.VerticalOffset <= 12;
        _railPinned = false;    // 这一发是自己派发的，ViewChanged 会被 _programmaticScroll 跳过，交还只能在这儿做
        UpdateScrollLatest();
        e.Handled = true;
    }

    /// <summary>从一棵子树里收齐模板里那块视图（命中即停在那一层往下不再走：一格套不進另一格）。
    /// 深度封到 4：容器的子树就是模板本身，再深已是别人的地盘。</summary>
    private static void CollectTemplateChildren<T>(DependencyObject root, List<T> into, int depth)
        where T : FrameworkElement
    {
        if (depth > 4)
        {
            return;
        }

        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T hit)
            {
                into.Add(hit);
            }
            else
            {
                CollectTemplateChildren(child, into, depth + 1);
            }
        }
    }

    /// <summary>Ctrl+F 开条、Esc 关条。整页都收得到：在输入框里按也一样，那一下的意思就是"我要找"。</summary>
    private void OnPagePreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.F && IsDown(VirtualKey.Control))
        {
            e.Handled = true;
            OpenFind();
            return;
        }

        if (e.Key == VirtualKey.Escape && FindBar.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            CloseFind();
        }
    }

    private void OpenFind()
    {
        FindBar.Visibility = Visibility.Visible;
        FindBox.Focus(FocusState.Programmatic);
        FindBox.SelectAll();
        RebuildFind(keepIndex: true);
    }

    private void CloseFind()
    {
        FindBar.Visibility = Visibility.Collapsed;
        _findCells.Clear();
        _findIndex = -1;
        FindCount.Text = string.Empty;
        if (ViewModel.SetHighlightWord(string.Empty))
        {
            RefreshMarks();
        }
    }

    private void OnFindTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_findSyncing)
        {
            return;
        }

        RebuildFind(keepIndex: false);
    }

    /// <summary>查找框里：Enter 下一处、Shift+Enter 上一处、Esc 关。
    /// 挂 PreviewKeyDown 才收得到 Enter（输入框自己会先吃这一手，第 95 条同一口径）。</summary>
    private void OnFindBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Enter when _findCells.Count > 0:
                e.Handled = true;
                GoToFind(IsDown(VirtualKey.Shift) ? _findIndex - 1 : _findIndex + 1);
                break;

            case VirtualKey.Escape when FindBar.Visibility == Visibility.Visible:
                e.Handled = true;
                CloseFind();
                break;
        }
    }

    private void OnFindPreviousClick(object sender, RoutedEventArgs e) => GoToFind(_findIndex - 1);

    private void OnFindNextClick(object sender, RoutedEventArgs e) => GoToFind(_findIndex + 1);

    private void OnFindCloseClick(object sender, RoutedEventArgs e) => CloseFind();

    /// <summary>
    /// 按当下这个词把整段对话重数一遍：处数是每一格渲染端实际认出来的（数与涂同一双手），
    /// 上一处/下一处就在摊平的这一串里绕圈走。站到哪一处由 <see cref="GoToFind"/> 定，
    /// 那里只重铺两格——上一处收色、这一处上色，不再整段一起亮。
    /// </summary>
    /// <param name="keepIndex">词没变、只是对话换了或长了一问的那一次重数（走 <c>_findDirty</c> 那一手）：
    /// 站在第几处就还站第几处，别把人甩回第一处；换词那一路才从第一处开始。</param>
    private void RebuildFind(bool keepIndex)
    {
        string word = FindBox.Text.Trim();
        int previous = _findIndex;
        _findCells.Clear();
        _findIndex = -1;

        bool wordChanged = ViewModel.SetHighlightWord(word);
        if (word.Length == 0)
        {
            FindCount.Text = string.Empty;
            if (wordChanged)
            {
                RefreshMarks();
            }

            return;
        }

        if (!FindCells())
        {
            FindCount.Text = string.Empty;
            return;
        }

        if (_findCells.Count == 0)
        {
            FindCount.Text = Strings.Get("Ai_FindNone");
            return;
        }

        GoToFind(keepIndex && previous >= 0 && previous < _findCells.Count ? previous : 0);
    }

    /// <summary>
    /// 把每一格按当下的词重铺一遍、把数出来的处数摊平。这一刻涂色那一处还没定（<c>MarkTurn</c> 空），
    /// 所以是"只数不涂"；页面随后挑一处上色。
    /// 返回有没有视图就位：整段刚换过去时那批 <c>AiTurnView</c> 还没 attach（<c>Loaded</c> 在布局之后才发），
    /// 当场数会数出个空——那一路欠着下一拍再数，别把"没就位"当成"没命中"。
    /// </summary>
    private bool FindCells()
    {
        _findCells.Clear();
        TurnsList.UpdateLayout();

        var views = new List<AiTurnView>();
        CollectTemplateChildren(ChatColumn, views, 0);
        bool realized = false;
        foreach (AiTurnView view in views)
        {
            if (view.Turn is not { } turn)
            {
                continue;
            }

            realized = true;
            int hits = view.RefreshMarks();
            for (int local = 0; local < hits; local++)
            {
                _findCells.Add((view, local));
            }
        }

        return realized;
    }

    /// <summary>走到第 index 处：越界就绕圈（末尾再点下一处回到第一处，跟系统查找那套一样）。
    /// <b>只重铺两格</b>——上一处那一格收色、这一处那一格上色；要的就是"搜到哪，哪里亮"。</summary>
    private void GoToFind(int index)
    {
        if (_findCells.Count == 0)
        {
            return;
        }

        int count = _findCells.Count;
        int next = ((index % count) + count) % count;
        int previous = _findIndex;
        (AiTurnView view, int local) = _findCells[next];

        _findIndex = next;
        ViewModel.SetMark(view.Turn, local);
        FindCount.Text = $"{next + 1}/{count}";

        if (previous >= 0 && previous < count)
        {
            AiTurnView leaving = _findCells[previous].View;
            if (!ReferenceEquals(leaving, view))
            {
                leaving.RefreshMarks();
            }
        }

        view.RefreshMarks();
        if (view.Turn is { } target)
        {
            ScrollToTurn(target, view.MarkHost);
        }
    }

    private void OnStopClick(object sender, RoutedEventArgs e) => ViewModel.Stop();

    private void OnDeepThinkChanged(object sender, RoutedEventArgs e) =>
        ViewModel.DeepThink = DeepThinkToggle.IsChecked == true;

    private async void OnPromptClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string question } || question.Trim().Length == 0)
        {
            return;
        }

        Composer.Text = question;
        ViewModel.Draft = question;
        await SendDraftAsync();
    }

    private void OnLoginClick(object sender, RoutedEventArgs e) => LoginRequested?.Invoke();

    /// <summary>换号/退出：上一号的对话不该挂在新号名下，推荐问题也按新 cookie 重取。</summary>
    /// <summary>侧栏搜索：词交给 ViewModel，由它重摆 <see cref="AiViewModel.Shown"/>——历史那份账（排序、
    /// 在跑的流、"有新结果"）不参与筛选，筛的时候只动摆出来的这一份。</summary>
    private void OnHistorySearchChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        ViewModel.Search = sender.Text;
    }

    private void OnAccountChanged()
    {
        ViewModel.ResetForAccount();
        Composer.Text = string.Empty;
        HistorySearch.Text = string.Empty;   // 上一号的筛词留着，新号的历史看着就像"一条没有"
    }

    /// <summary>
    /// 视频卡：先补一次详情（AI 卡只有 id/封面，没有播放地址），再走主窗口的 ContentFrame。
    /// 这一组卡按原顺序带进上下文，播放页的左右翻就在这组里走。
    /// </summary>
    private async void OnVideoOpenRequested(object? sender, AiVideoOpenArgs e)
    {
        if (_openingVideo || Frame is null)
        {
            return;
        }

        _openingVideo = true;
        try
        {
            (VideoCard? card, bool takenDown) = await Task.Run(() => Douyin.Feed.VideoDetailProbeAsync(
                e.Video.AwemeId,
                CancellationToken.None));

            List<SharedVideoRef> context = e.Siblings
                .Where(static video => video.AwemeId.Length > 0)
                .Select(static video => new SharedVideoRef(video.AwemeId, null))
                .ToList();

            SharedVideoArgs args = takenDown || card is null
                ? new SharedVideoArgs(VideoEntry.TakenDown(e.Video.AwemeId), null, context)
                : new SharedVideoArgs(VideoEntry.From(card), null, context);

            if (!Frame.Navigate(typeof(SharedVideoPage), args))
            {
                ShowNotice(Strings.Get("Ai_NoticeVideoTitle"), Strings.Get("Ai_NoticeVideoMessage"));
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: AI 视频打开失败 " + ex.GetType().Name + " · " + ex.Message);
            ShowNotice(Strings.Get("Ai_NoticeVideoTitle"), Strings.Get("Ai_NoticeVideoMessage"));
        }
        finally
        {
            _openingVideo = false;
        }
    }

    private void ShowNotice(string title, string message)
    {
        NoticeBar.Title = title;
        NoticeBar.Message = message;
        NoticeBar.Severity = InfoBarSeverity.Error;
        NoticeBar.IsOpen = true;
    }
}
