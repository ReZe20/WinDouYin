using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinDouYin.Contracts;
using WinDouYin.Controls;

namespace WinDouYin.ViewModels;

/// <summary>
/// AI 回答里挂的一张视频卡。取数层只给 id/标题/作者/封面/点赞，界面这一层补：
/// 标题空时的一句兜底、点赞数的中文档，以及两张真图（封面 320 宽缩略图、头像 96 宽）。
/// 图片走 <see cref="BlurCover"/> 那条取图管线（带媒体头、webp 自动退 jpeg），
/// 不像裸 BitmapImage 那样依赖图床公开可读。
/// </summary>
public sealed class AiTurnVideo : INotifyPropertyChanged
{
    private ImageSource? _cover;
    private ImageSource? _avatar;

    public AiTurnVideo(AiVideoCard card)
    {
        Card = card;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public AiVideoCard Card { get; }

    public string Title => Card.Title.Length > 0 ? Card.Title : Strings.Get("Ai_VideoUntitled");

    public string Author => Card.Author;

    public string DiggText => CountText.FormatCn(Card.DiggCount);

    public Visibility AuthorVisibility => Card.Author.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility DiggVisibility => Card.DiggCount > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility AvatarVisibility => _avatar is not null ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? Cover
    {
        get => _cover;
        set
        {
            if (ReferenceEquals(_cover, value))
            {
                return;
            }

            _cover = value;
            Raise();
        }
    }

    public ImageSource? Avatar
    {
        get => _avatar;
        set
        {
            if (ReferenceEquals(_avatar, value))
            {
                return;
            }

            _avatar = value;
            Raise();
            Raise(nameof(AvatarVisibility));
        }
    }

    private void Raise([CallerMemberName] string name = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 一问一答。正文按到达顺序拼在 <see cref="Answer"/> 里，视频卡整组换、追问整组换，
/// 与取数层的事件语义一致。界面只订阅这一个对象，不碰 SSE 报文。
/// </summary>
public sealed class AiTurn : INotifyPropertyChanged
{
    private readonly AiViewModel _owner;
    private readonly StringBuilder _answer = new();

    private bool _streaming = true;
    private bool _failed;
    private string _status = string.Empty;
    private IReadOnlyList<string> _suggestions = [];
    private int _mediaVersion;

    internal AiTurn(AiViewModel owner, string question, bool deepThink)
    {
        _owner = owner;
        Question = question;
        DeepThink = deepThink;
        AskedAt = DateTimeOffset.Now;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Question { get; }

    /// <summary>这一问发出去的时刻。侧栏那行给的是这段会话的"最新时间"，按最后一问算，
    /// 不是你什么时候点进/切出这段会话。</summary>
    public DateTimeOffset AskedAt { get; }

    /// <summary>这一问是否勾了深度思考：回答抬头上挂一枚小标，解释它为什么慢。</summary>
    public bool DeepThink { get; }

    public string Answer => _answer.ToString();

    public bool HasAnswer => _answer.Length > 0;

    public ObservableCollection<AiTurnVideo> Videos { get; } = [];

    public IReadOnlyList<string> Suggestions => _suggestions;

    public bool IsStreaming => _streaming;

    public bool IsFailed => _failed;

    public string StatusText => _status;

    public Visibility StreamingVisibility => _streaming ? Visibility.Visible : Visibility.Collapsed;

    public Visibility StatusVisibility => _status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility VideosVisibility => Videos.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility SuggestionsVisibility => _suggestions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility DeepThinkVisibility => DeepThink ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>追问里点一句：交给宿主另起一发；正在答时宿主会自己拒掉。</summary>
    public void Ask(string question) => _ = _owner.SendAsync(question);

    /// <summary>失败/中断后重问：先把这一格撤掉，别在对话里留两条一样的问题。</summary>
    public void Retry()
    {
        if (_owner.IsStreaming)
        {
            return;
        }

        _owner.RemoveTurn(this);
        _ = _owner.SendAsync(Question);
    }

    /// <summary>点视频卡：把这一组卡一起带出去，播放页的左右翻就在这组里走。</summary>
    public void OpenVideo(AiTurnVideo video) =>
        _owner.RequestOpenVideo(video.Card, Videos.Select(static row => row.Card).ToList());

    /// <summary>浮卡是 <see cref="AiTurnView"/> 造的（样式住在那一格里），账的搬运由这一格代劳。</summary>
    internal AiViewModel Owner => _owner;

    internal void Append(string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        _answer.Append(text);
        Raise(nameof(Answer));
        Raise(nameof(HasAnswer));
    }

    internal void SetVideos(IReadOnlyList<AiVideoCard> cards)
    {
        Videos.Clear();
        foreach (AiVideoCard card in cards)
        {
            Videos.Add(new AiTurnVideo(card));
        }

        Raise(nameof(VideosVisibility));
        if (Videos.Count > 0)
        {
            _ = LoadMediaAsync(Videos.ToArray());
        }
    }

    internal void SetSuggestions(IReadOnlyList<string> queries)
    {
        _suggestions = queries;
        Raise(nameof(Suggestions));
        Raise(nameof(SuggestionsVisibility));
    }

    /// <summary>这一发正常收尾（is_end / event:done / 流自然结束都走这里）。</summary>
    internal void Complete()
    {
        _streaming = false;
        if (_answer.Length == 0 && Videos.Count == 0 && !_failed)
        {
            _failed = true;
            _status = Strings.Get("Ai_EmptyAnswer");
        }

        RaiseState();
    }

    internal void Fail(string reason)
    {
        _streaming = false;
        _failed = true;
        _status = reason.Length > 0
            ? Strings.Get("Ai_Failed") + " · " + reason
            : Strings.Get("Ai_Failed");
        RaiseState();
    }

    internal void Stop()
    {
        _streaming = false;
        _status = Strings.Get("Ai_Stopped");
        RaiseState();
    }

    /// <summary>宿主在收流之后补一刀：还挂在"正在答"就是没收到 Done，按自然结束算。</summary>
    internal void Finish()
    {
        if (_streaming)
        {
            Complete();
        }
    }

    /// <summary>
    /// 封面与头像一起取，取完再让列表重画一次（图源是 SoftwareBitmapSource，先放进占位再补图
    /// 要逐格找元素，代价比整组重画高）。取图期间换了一组卡就按版本号丢掉旧的。
    /// </summary>
    private async Task LoadMediaAsync(IReadOnlyList<AiTurnVideo> rows)
    {
        int version = ++_mediaVersion;
        List<Task> tasks = [];
        foreach (AiTurnVideo row in rows)
        {
            tasks.Add(LoadMediaOneAsync(row));
        }

        await Task.WhenAll(tasks);
        if (version == _mediaVersion)
        {
            Raise(nameof(Videos));
        }
    }

    private static async Task LoadMediaOneAsync(AiTurnVideo row)
    {
        try
        {
            if (row.Cover is null && row.Card.Cover.Length > 0)
            {
                row.Cover = await BlurCover.LoadThumbAsync(row.Card.Cover);
            }

            if (row.Avatar is null && row.Card.Avatar.Length > 0)
            {
                row.Avatar = await BlurCover.LoadAvatarAsync(row.Card.Avatar);
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: AI 视频卡图片取不到 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private void RaiseState()
    {
        Raise(nameof(IsStreaming));
        Raise(nameof(IsFailed));
        Raise(nameof(StatusText));
        Raise(nameof(StatusVisibility));
        Raise(nameof(StreamingVisibility));
    }

    private void Raise([CallerMemberName] string name = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>点开一条 AI 视频时带出去的上下文：这一组卡按原顺序做播放页的左右翻。</summary>
public sealed record AiVideoOpenArgs(AiVideoCard Video, IReadOnlyList<AiVideoCard> Siblings);

/// <summary>
/// 悬停浮卡交给页面时带的四样：被悬停那枚卡（摆位按它的格子量）、它的数据、已经造好的浮层
/// （浮层的样式与尺寸账都在 <see cref="AiTurnView"/> 那一格里，页面只管摆、动、起播），
/// 以及这一组卡的兄弟（点浮层进播放页时，左右翻的上下文要照原顺序带走）。
/// </summary>
public sealed record AiGrowArgs(
    FrameworkElement Card,
    AiTurnVideo Video,
    FrameworkElement Surface,
    IReadOnlyList<AiVideoCard> Siblings);

/// <summary>
/// 侧栏里的一段历史对话。标题取第一问；日期按归档那一刻的中文档。
/// 切回来时 <see cref="Turns"/> 原样接回界面，会话身份三件套一起带回——
/// 接着问还是同一段服务端会话（conversation_id / pre_search_id / rank 都不重置）。
/// 历史只活在本次运行：官方那边还有一份账号历史，但恢复整段回答要另一条详情接口，
/// 这里先不做半截（给得出标题却点不开内容的列表不如不给）。
/// </summary>
public sealed class AiConversation : INotifyPropertyChanged
{
    private bool _isActive;
    private DateTimeOffset _updatedAt;

    public AiConversation(
        IReadOnlyList<AiTurn> turns,
        string conversationId,
        string preSearchId,
        int rank,
        DateTimeOffset updatedAt)
    {
        Turns = turns;
        ConversationId = conversationId;
        PreSearchId = preSearchId;
        Rank = rank;
        _updatedAt = updatedAt;
    }

    public IReadOnlyList<AiTurn> Turns { get; }

    public string ConversationId { get; }

    public string PreSearchId { get; }

    public int Rank { get; }

    /// <summary>这段会话自己的最新时刻：归档时取最后一问的发问时间，在界面里接着问会往前推。</summary>
    public DateTimeOffset UpdatedAt => _updatedAt;

    /// <summary>只往前推，不往回拨（切进一段旧会话不该把它的时间改成"刚刚"）。推前了返回 true。</summary>
    public bool Touch(DateTimeOffset when)
    {
        if (when <= _updatedAt)
        {
            return false;
        }

        _updatedAt = when;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UpdatedAt)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DateText)));
        return true;
    }

    public string Title => Turns.Count > 0 ? Turns[0].Question : string.Empty;

    public string DateText
    {
        get
        {
            DateTime day = UpdatedAt.LocalDateTime.Date;
            DateTime today = DateTime.Today;
            if (day == today)
            {
                return Strings.Get("Ai_HistoryToday") + " " + UpdatedAt.LocalDateTime.ToString("HH:mm");
            }

            return day == today.AddDays(-1)
                ? Strings.Get("Ai_HistoryYesterday")
                : UpdatedAt.LocalDateTime.ToString(Strings.Get("Ai_HistoryDateFormat"));
        }
    }

    /// <summary>
    /// 这一行是不是就是界面上正在看的那段。点了列表里的一条，它不该从列表里消失（原来会：
    /// 开一段历史先把它 Remove 掉，再往列表里塞的是"刚被切走的那段"，看着就是点一下就没了）——
    /// 改成留在原位、只标成当前，切走时才由 <see cref="AiViewModel"/> 挪回最前。
    /// </summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value)
            {
                return;
            }

            _isActive = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// AI 页的账：一问一发、正文/卡片/追问、停止与重开，以及空态的推荐问题。
///
/// 会话身份（conversation_id / 第几问 / 上一发的 search_id）全在这里：
/// 一问开一条流，Done 里带回的 search_id 留给下一问当 pre_search_id；新对话重生成 UUID、
/// 把序号清零。<see cref="ResetForAccount"/> 在换号时把整段对话清掉——上一号的回答不该
/// 挂在新号名下，换号后也直接按新 cookie 重取一组推荐问题。
/// </summary>
public sealed class AiViewModel : INotifyPropertyChanged
{
    /// <summary>侧栏最多留这么多段；再多就挤掉最旧的，内存里不留无底洞。</summary>
    private const int MaxHistory = 30;

    private CancellationTokenSource? _cts;
    private string _draft = string.Empty;
    private bool _deepThink;
    private bool _streaming;
    private bool _promptsLoading;
    private string _conversationId = Guid.NewGuid().ToString();
    private string _preSearchId = string.Empty;
    private int _rank;
    private int _session;

    /// <summary>悬停浮层起播用的播放直链账（id → 直链）。CDN 那条地址本身就带签名，一次会话里够用。</summary>
    private readonly Dictionary<string, string> _playUrls = new(StringComparer.Ordinal);

    private AiViewModel()
    {
        Turns.CollectionChanged += (_, _) => RaiseConversation();
        History.CollectionChanged += (_, _) =>
        {
            Raise(nameof(HistoryVisibility));
            Raise(nameof(HistoryEmptyVisibility));
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>点开视频卡：页面拿主窗口的 Frame 开播放页（页面自己不持有那枚 Frame）。</summary>
    public event EventHandler<AiVideoOpenArgs>? VideoOpenRequested;

    /// <summary>悬停满 1 秒要浮卡：浮层画在页面那层（滚动视口之外），所以由 <see cref="AiTurnView"/> 造好、经这里递给页面。</summary>
    public event EventHandler<AiGrowArgs>? VideoGrowRequested;

    /// <summary>指针离开那枚卡（或浮层自己）：页面按"换卡还是收手"决定接下来演哪一动。</summary>
    public event EventHandler<FrameworkElement>? VideoGrowCanceled;

    public static AiViewModel Shared { get; } = new();

    public ObservableCollection<AiTurn> Turns { get; } = [];

    /// <summary>侧栏历史：正在看的那段也在里面（点了不消失，只标成当前），新起的一段有内容才落进来。</summary>
    public ObservableCollection<AiConversation> History { get; } = [];

    /// <summary>空态那组推荐问题（官方 start 接口给的，拿不到就用本地兜底）。</summary>
    public ObservableCollection<AiPrompt> Prompts { get; } = [];

    public string Draft
    {
        get => _draft;
        set
        {
            if (string.Equals(_draft, value, StringComparison.Ordinal))
            {
                return;
            }

            _draft = value;
            Raise();
            Raise(nameof(CanSend));
        }
    }

    public bool DeepThink
    {
        get => _deepThink;
        set
        {
            if (_deepThink == value)
            {
                return;
            }

            _deepThink = value;
            Raise();
        }
    }

    public bool IsStreaming
    {
        get => _streaming;
        private set
        {
            if (_streaming == value)
            {
                return;
            }

            _streaming = value;
            Raise();
            Raise(nameof(CanSend));
            Raise(nameof(SendVisibility));
            Raise(nameof(StopVisibility));
        }
    }

    public bool CanSend => !_streaming && _draft.Trim().Length > 0;

    public Visibility SendVisibility => _streaming ? Visibility.Collapsed : Visibility.Visible;

    public Visibility StopVisibility => _streaming ? Visibility.Visible : Visibility.Collapsed;

    public bool HasConversation => Turns.Count > 0;

    public Visibility ChatVisibility => HasConversation ? Visibility.Visible : Visibility.Collapsed;

    public Visibility EmptyVisibility => HasConversation ? Visibility.Collapsed : Visibility.Visible;

    public Visibility HistoryVisibility => History.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility HistoryEmptyVisibility => History.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>没登录时空态顶部那条提示（登录按钮由页面喊宿主弹面板）。</summary>
    public Visibility LoginHintVisibility =>
        Douyin.Attached && Douyin.Feed.IsLoggedIn ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>空态第一次进来时取推荐问题；已经有一组就不再打扰服务端。</summary>
    public Task EnsurePromptsAsync() => LoadPromptsAsync(force: false);

    /// <summary>换号/退出：停掉在飞的流、清空当前对话与侧栏历史、按新会话重取推荐问题。</summary>
    public void ResetForAccount()
    {
        BeginNew(archive: false);
        History.Clear();
        _ = LoadPromptsAsync(force: true);
        RefreshLoginHint();
    }

    public void RefreshLoginHint() => Raise(nameof(LoginHintVisibility));

    public void Stop() => _cts?.Cancel();

    /// <summary>
    /// 开新对话：把手上这段（有内容才）归档进侧栏，取消防在飞的流、清掉每一格、换会话 UUID。
    /// 旧流即使还在收尾也不会再写新会话的 pre_search_id（按 <see cref="_session"/> 拦），
    /// 新一问可以立刻发。
    /// </summary>
    public void NewChat() => BeginNew(archive: true);

    /// <summary>
    /// 从侧栏切回一段历史：手上这段先归档，再把那段搬回界面与身份三件套。
    /// 正在回答时不切（先停再切），避免一条流往另一段会话里写。
    ///
    /// 点开的那条留在列表里、只标成"正在看"。旧口径是先把它 Remove 掉、再往列表里塞"刚被切走
    /// 的那段"，界面上没内容时更是塞都不塞——点一下会话就从列表里消失，看着像把那条弄丢了。
    /// </summary>
    public void OpenHistory(AiConversation conversation)
    {
        if (_streaming)
        {
            return;
        }

        // 点的就是正在看的那条：不重排、不重装载（重装载会把输入框里没发的草稿一起清掉）
        if (Turns.Count > 0 &&
            string.Equals(conversation.ConversationId, _conversationId, StringComparison.Ordinal))
        {
            return;
        }

        ArchiveActive();

        _session++;
        _cts?.Cancel();
        _cts = null;
        IsStreaming = false;

        Turns.Clear();
        foreach (AiTurn turn in conversation.Turns)
        {
            Turns.Add(turn);
        }

        _conversationId = conversation.ConversationId;
        _preSearchId = conversation.PreSearchId;
        _rank = conversation.Rank;
        conversation.IsActive = true;
        Draft = string.Empty;
        RaiseConversation();
    }

    /// <summary>
    /// 把界面上这段归档到列表里：本来就在列表里（从列表点开的那段）先把原来那一行摘掉再插，
    /// 不在列表里（新起那段第一次归档）就直接插——两条路都不留两份。空的一段不进列表（没标题可摆）。
    ///
    /// 插的位置按"会话自己的最新时间"从新到旧排（不是无脑顶到最前）：切进一段旧会话再切出来，
    /// 它该回到原来那一格，而不是因为"刚刚点过它"就窜到第一条。
    /// </summary>
    private void ArchiveActive()
    {
        if (Turns.Count == 0)
        {
            return;
        }

        DateTimeOffset activity = LastActivityAt();

        for (int i = History.Count - 1; i >= 0; i--)
        {
            if (string.Equals(History[i].ConversationId, _conversationId, StringComparison.Ordinal))
            {
                History.RemoveAt(i);
            }
        }

        InsertSorted(new AiConversation(
            Turns.ToList(), _conversationId, _preSearchId, _rank, activity));
    }

    /// <summary>按"会话自己的最新时间"从新到旧插进列表，多了就从尾巴上挤掉。</summary>
    private void InsertSorted(AiConversation row)
    {
        int at = 0;
        while (at < History.Count && History[at].UpdatedAt >= row.UpdatedAt)
        {
            at++;
        }

        History.Insert(at, row);
        TrimHistory();
    }

    private void TrimHistory()
    {
        while (History.Count > MaxHistory)
        {
            History.RemoveAt(History.Count - 1);
        }
    }

    /// <summary>
    /// 这段会话的"最新时间"= 最后一问发出去的时刻。归档动的是"切走"这个动作，
    /// 拿它的 Now 当会话时间，结果就是点进一段旧会话再切出来，它立刻变成"刚刚"排到最前。
    /// </summary>
    private DateTimeOffset LastActivityAt() =>
        Turns.Count > 0 ? Turns[^1].AskedAt : DateTimeOffset.Now;

    private void BeginNew(bool archive)
    {
        _session++;
        CancellationTokenSource? old = _cts;
        _cts = null;
        IsStreaming = false;
        old?.Cancel();

        if (archive)
        {
            ArchiveActive();
        }

        Turns.Clear();
        Draft = string.Empty;
        _conversationId = Guid.NewGuid().ToString();
        _preSearchId = string.Empty;
        _rank = 0;
        RaiseConversation();
    }

    /// <summary>
    /// 发一问，按事件把正文、视频卡、追问、结束/失败落进 <see cref="AiTurn"/>。
    /// 同一时刻只放一条流（发送钮与追问入口都看 <see cref="IsStreaming"/>）。
    /// </summary>
    public async Task SendAsync(string question)
    {
        question = question.Trim();
        if (question.Length == 0 || _streaming)
        {
            return;
        }

        int session = _session;
        int rank = ++_rank;
        bool deepThink = _deepThink;
        var turn = new AiTurn(this, question, deepThink);
        Turns.Add(turn);

        // 在打开的历史会话里接着问：列表里那一行还挂着（点开不消失），把它的时刻推到这一问，
        // 并按新时刻回到该待的位置——时间往前走却还排在旧条目后面，看着就是列表没排序。
        for (int i = 0; i < History.Count; i++)
        {
            AiConversation row = History[i];
            if (!string.Equals(row.ConversationId, _conversationId, StringComparison.Ordinal))
            {
                continue;
            }

            if (row.Touch(turn.AskedAt))
            {
                History.RemoveAt(i);
                InsertSorted(row);
            }

            break;
        }

        IsStreaming = true;
        Draft = string.Empty;

        var cts = new CancellationTokenSource();
        _cts = cts;

        try
        {
            await foreach (AiStreamEvent item in Douyin.Feed.AiAskAsync(
                               new AiAsk(_conversationId, _preSearchId, rank, question, deepThink),
                               cts.Token))
            {
                switch (item.Kind)
                {
                    case AiEventKind.Text:
                        turn.Append(item.Text);
                        break;
                    case AiEventKind.Videos:
                        turn.SetVideos(item.Videos ?? []);
                        break;
                    case AiEventKind.Suggestions:
                        turn.SetSuggestions(item.Suggestions ?? []);
                        break;
                    case AiEventKind.Done:
                        if (session == _session && item.SearchId.Length > 0)
                        {
                            _preSearchId = item.SearchId;
                        }

                        break;
                    case AiEventKind.Failed:
                        turn.Fail(item.Text);
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            turn.Stop();
        }
        catch (Exception ex)
        {
            MfLog.Write("app: AI 问答失败 " + ex.GetType().Name + " · " + ex.Message);
            turn.Fail(ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_cts, cts))
            {
                _cts = null;
                IsStreaming = false;
            }

            cts.Dispose();
            turn.Finish();
        }
    }

    internal void RemoveTurn(AiTurn turn) => Turns.Remove(turn);

    internal void RequestOpenVideo(AiVideoCard video, IReadOnlyList<AiVideoCard> siblings) =>
        VideoOpenRequested?.Invoke(this, new AiVideoOpenArgs(video, siblings));

    internal void RequestVideoGrow(
        FrameworkElement card, AiTurnVideo video, FrameworkElement surface, IReadOnlyList<AiVideoCard> siblings) =>
        VideoGrowRequested?.Invoke(this, new AiGrowArgs(card, video, surface, siblings));

    internal void RequestVideoGrowCancel(FrameworkElement card) =>
        VideoGrowCanceled?.Invoke(this, card);

    /// <summary>
    /// 播放地址：AI 那条报文只给封面图地址，不给播放直链，所以浮层要起播就得现取一次详情。
    /// 取回来的按 id 记住（悬停一次一发网，同一条卡在对话里来回滚不该来回连网）；
    /// 取不到就交空串，浮层照样能看（停在封面上，只是不动）。
    /// </summary>
    public async Task<string> ResolvePlayAsync(string awemeId)
    {
        if (awemeId.Length == 0)
        {
            return string.Empty;
        }

        if (_playUrls.TryGetValue(awemeId, out string? hit))
        {
            return hit;
        }

        try
        {
            (VideoCard? card, bool takenDown) = await Douyin.Feed.VideoDetailProbeAsync(awemeId, CancellationToken.None);
            string play = takenDown || card is null ? string.Empty : card.Play;
            if (play.Length > 0)
            {
                _playUrls[awemeId] = play;
            }

            return play;
        }
        catch (Exception ex)
        {
            MfLog.Write("app: AI 播放地址取不到 " + ex.GetType().Name + " · " + ex.Message);
            return string.Empty;
        }
    }

    private async Task LoadPromptsAsync(bool force)
    {
        if (_promptsLoading || (!force && Prompts.Count > 0))
        {
            return;
        }

        _promptsLoading = true;
        try
        {
            IReadOnlyList<AiPrompt> items = await Douyin.Feed.AiPromptsAsync();
            if (items.Count == 0)
            {
                items = FallbackPrompts();
            }

            Prompts.Clear();
            foreach (AiPrompt item in items)
            {
                Prompts.Add(item);
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: AI 推荐问题取不到 " + ex.GetType().Name + " · " + ex.Message);
            if (Prompts.Count == 0)
            {
                foreach (AiPrompt item in FallbackPrompts())
                {
                    Prompts.Add(item);
                }
            }
        }
        finally
        {
            _promptsLoading = false;
        }
    }

    /// <summary>推荐接口拿不到时也别让空态只有一句问候：四档常见问法，文案在 resw。</summary>
    private static IReadOnlyList<AiPrompt> FallbackPrompts() =>
    [
        new(Strings.Get("Ai_FallbackTopic1"), string.Empty, Strings.Get("Ai_FallbackQuestion1")),
        new(Strings.Get("Ai_FallbackTopic2"), string.Empty, Strings.Get("Ai_FallbackQuestion2")),
        new(Strings.Get("Ai_FallbackTopic3"), string.Empty, Strings.Get("Ai_FallbackQuestion3")),
        new(Strings.Get("Ai_FallbackTopic4"), string.Empty, Strings.Get("Ai_FallbackQuestion4")),
    ];

    private void RaiseConversation()
    {
        Raise(nameof(HasConversation));
        Raise(nameof(ChatVisibility));
        Raise(nameof(EmptyVisibility));
    }

    private void Raise([CallerMemberName] string name = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
