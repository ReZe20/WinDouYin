using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinDouYin.Contracts;

namespace WinDouYin.ViewModels;

/// <summary>
/// 右侧「AI 抖音」面板里的一个追问轮（问题 + 正在长/已答完的正文）。
/// 与完整页的 <see cref="AiTurn"/> 不是同一样东西：那一枚挂视频卡、追问、查找涂色、深度思考，
/// 这里只有「问一句、答一段」——官方那块窄面板也就这些。
/// </summary>
public sealed partial class AiWatchTurn : INotifyPropertyChanged
{
    private readonly StringBuilder _answer = new();
    private string _status = string.Empty;
    private bool _streaming;

    public AiWatchTurn(string question) => Question = question;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Question { get; }

    /// <summary>自己那一问的抬头（昵称 + 头像，取登录态那一份）；头像与气泡同一列、名字在上。</summary>
    public string SelfName { get; private set; } = string.Empty;

    public ImageSource? SelfAvatar { get; private set; }

    public Visibility HeadVisibility =>
        SelfAvatar is null && SelfName.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

    public string Answer => _answer.ToString();

    public bool IsStreaming => _streaming;

    public string StatusText => _status;

    public Visibility StreamingVisibility => _streaming ? Visibility.Visible : Visibility.Collapsed;

    public Visibility StatusVisibility => _status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>把「我」的昵称/头像补上（登录态还没到时这两格空着，抬头整行收起）。</summary>
    internal void SetSelf(string name, ImageSource? avatar)
    {
        SelfName = name;
        SelfAvatar = avatar;
        Changed(nameof(SelfName), nameof(SelfAvatar), nameof(HeadVisibility));
    }

    internal void Append(string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        _answer.Append(text);
        Changed(nameof(Answer));
    }

    internal void Reset(string text)
    {
        _answer.Clear().Append(text);
        Changed(nameof(Answer));
    }

    internal void Begin()
    {
        _streaming = true;
        _status = "正在答…";
        Changed(nameof(IsStreaming), nameof(StreamingVisibility), nameof(StatusText), nameof(StatusVisibility));
    }

    internal void Complete()
    {
        _streaming = false;
        _status = string.Empty;
        Changed(nameof(IsStreaming), nameof(StreamingVisibility), nameof(StatusText), nameof(StatusVisibility));
    }

    internal void Fail(string message)
    {
        _streaming = false;
        _status = message.Length > 0 ? message : "没答上来";
        Changed(nameof(IsStreaming), nameof(StreamingVisibility), nameof(StatusText), nameof(StatusVisibility));
    }

    private void Changed(params string[] names)
    {
        foreach (string name in names)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}

/// <summary>
/// 右侧「AI 抖音」面板的一条账（跟着当前这条视频走）。链路是官方那两条：
/// <list type="bullet">
/// <item><c>study/ai_assistant/watch/sug/get</c> 取推荐问（Kind=2 那条是「视频总结」）；</item>
/// <item><c>POST aweme/v1/flower/stream/</c> 取总结与追问（A2UI：正文整段换）。</item>
/// </list>
/// 面板一打开/换到另一条视频时**自动**要一份「总结当前视频内容」；随后点推荐问或在输入行发的话，
/// 都带上这一发的 conversation_id / search_id（官方也是这么续的）。
/// <para>账按 aweme id 缓存（<see cref="For"/>）：换条再换回来不重打请求，正在流的也照旧长在原来那条上。
/// 流式刷新落在 UI 线程：调用方从 UI 线程发起、这里不加 ConfigureAwait(false)，与完整页同一口径。</para>
/// </summary>
public sealed partial class AiWatchPanel : INotifyPropertyChanged
{
    /// <summary>面板缓存上限：翻过去的那几条留着，翻太多就挤掉最旧的（不在流的先走）。</summary>
    private const int MaxCached = 8;

    private static readonly Dictionary<string, AiWatchPanel> Cached = new(StringComparer.Ordinal);

    private readonly StringBuilder _summary = new();
    private string _status = string.Empty;
    private bool _loading;
    private bool _streaming;
    private bool _failed;
    private bool _loaded;
    private bool _signedOut;
    private CancellationTokenSource? _cts;

    private AiWatchPanel(string itemId)
    {
        ItemId = itemId;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>这条视频那一份账（有就复用，没有就新建一个空壳）。</summary>
    public static AiWatchPanel For(string itemId)
    {
        lock (Cached)
        {
            if (Cached.TryGetValue(itemId, out AiWatchPanel? hit))
            {
                return hit;
            }

            if (Cached.Count >= MaxCached)
            {
                KeyValuePair<string, AiWatchPanel>? victimPair = null;
                foreach (KeyValuePair<string, AiWatchPanel> pair in Cached)
                {
                    if (!pair.Value.IsBusy)
                    {
                        victimPair = pair;
                        break;
                    }
                }

                if (victimPair is { } victim)
                {
                    victim.Value.Stop();
                    Cached.Remove(victim.Key);
                }
            }

            AiWatchPanel panel = new(itemId);
            Cached[itemId] = panel;
            return panel;
        }
    }

    /// <summary>换号时把整本账清掉（旧号的总结不能挂到新号名下）。</summary>
    public static void ClearCache()
    {
        lock (Cached)
        {
            foreach (AiWatchPanel panel in Cached.Values)
            {
                panel.Stop();
            }

            Cached.Clear();
        }
    }

    public string ItemId { get; }

    public string Summary => _summary.ToString();

    public ObservableCollection<string> Suggestions { get; } = [];

    public ObservableCollection<AiWatchTurn> Turns { get; } = [];

    public string ConversationId { get; private set; } = string.Empty;

    public string SearchId { get; private set; } = string.Empty;

    /// <summary>这一条问过几轮（总结算第 1 问，追问从 2 起，照官方 conversation_rank）。</summary>
    public int Rank { get; private set; }

    public bool IsBusy => _loading || _streaming;

    /// <summary>这一条已经自动试过一次总结没有（失败也算试过：重试只认「重新总结」那一手，别自动循环撞同一发）。</summary>
    public bool Attempted { get; private set; }

    public string StatusText => _status;

    public Visibility StatusVisibility => _status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility BusyVisibility => IsBusy ? Visibility.Visible : Visibility.Collapsed;

    public Visibility SummaryVisibility => _summary.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility EmptyVisibility =>
        !_loading && !_failed && _summary.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility SuggestionsVisibility => Suggestions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility RetryVisibility => _failed ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>没登录时整页写这句、输入行禁用。</summary>
    public bool SignedOut => _signedOut;

    public Visibility InputEnabledVisibility => _signedOut ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// 面板切到这一页时叫一次：没取过就自动要那份总结（不重复打）。<paramref name="force"/> 是重试那一发。
    /// </summary>
    public async Task EnsureAsync(IDouyinFeed feed, bool force = false)
    {
        if (!force && (_loaded || IsBusy))
        {
            return;
        }

        if (ItemId.Length == 0)
        {
            return;
        }

        if (!feed.IsLoggedIn)
        {
            _signedOut = true;
            _status = "登录后才能用 AI 抖音";
            NotifyAll();
            return;
        }

        _signedOut = false;
        _failed = false;
        _loading = true;
        Attempted = true;
        _summary.Clear();
        Suggestions.Clear();
        _status = "正在总结这条视频…";
        NotifyAll();

        CancellationTokenSource cts = ReplaceCts();
        // 推荐问与总结并行要：官方也是这样两发一起发（sug/get 不签名、总结那发签名，互不挡）
        Task<IReadOnlyList<AiWatchQuestion>> suggestions = feed.AiWatchSuggestionsAsync(ItemId, cts.Token);
        try
        {
            await foreach (AiStreamEvent item in feed.AiWatchAskAsync(
                               new AiWatchAsk(ItemId, "总结当前视频内容", Summary: true, Rank: 1), cts.Token))
            {
                Apply(item);
            }

            _loaded = true;
        }
        catch (OperationCanceledException)
        {
            _status = string.Empty;
        }
        catch (Exception ex)
        {
            MfLog.Write("app: AI 面板总结失败 " + ex.GetType().Name + " · " + ex.Message);
            _failed = true;
            _status = "总结没取到 · " + ex.Message;
        }
        finally
        {
            _loading = false;
            if (_status == "正在总结这条视频…")
            {
                _status = string.Empty;
            }

            NotifyAll();
        }

        try
        {
            IReadOnlyList<AiWatchQuestion> questions = await suggestions;
            FillSuggestions(questions);
        }
        catch (OperationCanceledException)
        {
            // 换条了，这发不算
        }
        catch (Exception ex)
        {
            MfLog.Write("app: AI 面板推荐问失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>面板输入行 / 点推荐问：接着这一条问一句（带上会话号与上一发的 search_id）。</summary>
    public async Task AskAsync(IDouyinFeed feed, string text)
    {
        string question = text.Trim();
        if (question.Length == 0 || IsBusy || _signedOut)
        {
            return;
        }

        AiWatchTurn turn = new(question);
        ApplySelfIdentity(turn);
        Turns.Add(turn);
        turn.Begin();
        Rank = Rank <= 0 ? 2 : Rank + 1;
        _streaming = true;
        _status = string.Empty;
        NotifyAll();

        CancellationTokenSource cts = ReplaceCts();
        try
        {
            await foreach (AiStreamEvent item in feed.AiWatchAskAsync(
                               new AiWatchAsk(ItemId, question, Summary: false, ConversationId, SearchId, Rank), cts.Token))
            {
                switch (item.Kind)
                {
                    case AiEventKind.Text:
                        turn.Append(item.Text);
                        break;
                    case AiEventKind.Replace:
                        turn.Reset(item.Text);
                        break;
                    case AiEventKind.Session:
                        TakeSession(item);
                        break;
                    case AiEventKind.Suggestions:
                        foreach (string suggestion in item.Suggestions ?? [])
                        {
                            if (!Suggestions.Contains(suggestion, StringComparer.Ordinal) && Suggestions.Count < 8)
                            {
                                Suggestions.Add(suggestion);
                            }
                        }

                        Changed(nameof(SuggestionsVisibility));
                        break;
                    case AiEventKind.Done:
                        TakeSession(item);
                        turn.Complete();
                        break;
                    case AiEventKind.Failed:
                        turn.Fail(item.Text);
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            turn.Fail("已取消");
        }
        catch (Exception ex)
        {
            MfLog.Write("app: AI 面板追问失败 " + ex.GetType().Name + " · " + ex.Message);
            turn.Fail(ex.Message);
        }
        finally
        {
            _streaming = false;
            NotifyAll();
        }
    }

    /// <summary>换条/换号：停掉在飞的那一发（已收到的正文留着）。</summary>
    public void Stop()
    {
        // 只 Cancel 不 Dispose：在飞的那一发可能正拿着一枚 token 读流，
        // Dispose 掉会把它变成 ObjectDisposedException（取消本身不是错误，别让它在日志里冒充错误）。
        _cts?.Cancel();
        _cts = null;
        _loading = false;
        _streaming = false;
    }

    private void Apply(AiStreamEvent item)
    {
        switch (item.Kind)
        {
            case AiEventKind.Text:
                _summary.Append(item.Text);
                Changed(nameof(Summary), nameof(SummaryVisibility), nameof(EmptyVisibility));
                break;
            case AiEventKind.Replace:
                _summary.Clear().Append(item.Text);
                Changed(nameof(Summary), nameof(SummaryVisibility), nameof(EmptyVisibility));
                break;
            case AiEventKind.Session:
                TakeSession(item);
                break;
            case AiEventKind.Suggestions:
                foreach (string suggestion in item.Suggestions ?? [])
                {
                    if (!Suggestions.Contains(suggestion, StringComparer.Ordinal) && Suggestions.Count < 8)
                    {
                        Suggestions.Add(suggestion);
                    }
                }

                Changed(nameof(SuggestionsVisibility));
                break;
            case AiEventKind.Done:
                TakeSession(item);
                _status = string.Empty;
                Changed(nameof(StatusText), nameof(StatusVisibility));
                break;
            case AiEventKind.Failed:
                _failed = true;
                _status = item.Text.Length > 0 ? item.Text : "总结没取到";
                Changed(nameof(StatusText), nameof(StatusVisibility), nameof(RetryVisibility));
                break;
        }
    }

    /// <summary>推荐问兜底：流里没带 chips 时用 sug/get 的那几条（跳过「视频总结」那条特殊项）。</summary>
    private void FillSuggestions(IReadOnlyList<AiWatchQuestion> questions)
    {
        if (Suggestions.Count > 0)
        {
            return;
        }

        foreach (AiWatchQuestion question in questions)
        {
            if (question.Kind == 2 || question.Content.Length == 0)
            {
                continue;
            }

            if (!Suggestions.Contains(question.Content, StringComparer.Ordinal) && Suggestions.Count < 6)
            {
                Suggestions.Add(question.Content);
            }
        }

        Changed(nameof(SuggestionsVisibility));
    }

    /// <summary>
    /// 用户那一问的抬头：与完整页 <c>AiTurnView.ApplySelfIdentity</c> 同源（登录态那一份现成的，
    /// 启动就预取过）。面板不问登录态要不要刷新——轮到哪条就用那一刻的值。
    /// </summary>
    private static void ApplySelfIdentity(AiWatchTurn turn)
    {
        try
        {
            LoginViewModel login = ((App)Application.Current).ViewModel.LoginVM;
            turn.SetSelf(login.Nickname, login.Avatar);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: AI 面板取自己身份失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private void TakeSession(AiStreamEvent item)
    {
        if (item.ConversationId.Length > 0)
        {
            ConversationId = item.ConversationId;
        }

        if (item.SearchId.Length > 0)
        {
            SearchId = item.SearchId;
        }
    }

    private CancellationTokenSource ReplaceCts()
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        return _cts;
    }

    /// <summary>整盘重算（换条/开流/收流/失败：这几处所有派生属性都可能变）。</summary>
    private void NotifyAll()
    {
        Changed(nameof(Summary), nameof(SummaryVisibility), nameof(EmptyVisibility), nameof(SuggestionsVisibility),
            nameof(StatusText), nameof(StatusVisibility), nameof(BusyVisibility), nameof(IsBusy),
            nameof(RetryVisibility), nameof(SignedOut), nameof(InputEnabledVisibility), nameof(Turns));
    }

    private void Changed(params string[] names)
    {
        foreach (string name in names)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
