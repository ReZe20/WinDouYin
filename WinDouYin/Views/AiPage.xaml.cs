using System.Collections.Specialized;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using WinDouYin.Contracts;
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

    /// <summary>上一次 ViewChanged 看到的偏移。只拿它区分"内容长高了"和"视图被挪了"。</summary>
    private double _lastOffset;

    /// <summary>这次 ViewChanged 是我们自己那发 ChangeView 引起的，不算用户表态。</summary>
    private bool _programmaticScroll;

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

            _login = ((App)Application.Current).ViewModel.LoginVM;
            _login.AccountChanged += OnAccountChanged;
        }

        ViewModel.RefreshLoginHint();
        _ = ViewModel.EnsurePromptsAsync();
        DeepThinkToggle.IsChecked = ViewModel.DeepThink;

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
        double available = ChatScroll.ActualWidth - 48 - 14;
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
            if (!_hooked || !_stickToBottom || !ViewModel.HasConversation ||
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
        ScrollToBottom();
        UpdateScrollLatest();
    }

    private void OnTurnsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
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

    private async void OnComposerKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        // 中文输入法用回车选候选时也会走到这里；Shift+Enter 明确是换行，发送只认裸回车
        bool shift = InputKeyboardSource
            .GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(CoreVirtualKeyStates.Down);
        if (shift)
        {
            return;
        }

        e.Handled = true;
        await SendDraftAsync();
    }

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
        AiSplit.IsPaneOpen = !AiSplit.IsPaneOpen;
        // 侧栏收起后接缝就是页面左缘，那条线留着就成了没人认领的竖线
        PaneDivider.Visibility = AiSplit.IsPaneOpen ? Visibility.Visible : Visibility.Collapsed;
        DispatcherQueue.TryEnqueue(UpdateChatColumnWidth);
    }

    /// <summary>侧栏点一段历史：账那边把当前这段归档、把那段接回界面，页面只管回到底并让输入框就位。</summary>
    private void OnHistoryClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AiConversation conversation })
        {
            return;
        }

        ViewModel.OpenHistory(conversation);
        _stickToBottom = true;
        ScrollToBottom();
        DispatcherQueue.TryEnqueue(UpdateChatColumnWidth);
        Composer.Focus(FocusState.Programmatic);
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
    private void OnAccountChanged()
    {
        ViewModel.ResetForAccount();
        Composer.Text = string.Empty;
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
            (VideoCard? card, bool takenDown) = await Douyin.Feed.VideoDetailProbeAsync(
                e.Video.AwemeId,
                CancellationToken.None);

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
