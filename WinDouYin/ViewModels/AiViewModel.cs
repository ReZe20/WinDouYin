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
public sealed partial class AiTurnVideo : INotifyPropertyChanged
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
public sealed partial class AiTurn : INotifyPropertyChanged
{
    private readonly AiViewModel _owner;
    private readonly StringBuilder _answer = new();

    private bool _streaming = true;
    private bool _failed;
    private bool _mediaPending;
    private string _status = string.Empty;
    private IReadOnlyList<string> _suggestions = [];
    private int _mediaVersion;

    internal AiTurn(AiViewModel owner, string question, bool deepThink, DateTimeOffset? askedAt = null)
    {
        _owner = owner;
        Question = question;
        DeepThink = deepThink;
        AskedAt = askedAt ?? DateTimeOffset.Now;
    }

    /// <summary>
    /// 从服务端历史重建一格：正文、视频卡、追问一次给齐，直接按"答完"落定，不演流式那一段。
    /// 图先不拉（一开页可能就摊开几十张封面），等这段会话真被翻开时由 <see cref="LoadPendingMedia"/> 补。
    /// 深度思考那一档历史报文里没带，回来就不标——它只影响回答抬头的角标，不影响内容。
    /// </summary>
    internal static AiTurn Restored(AiViewModel owner, AiHistoryRound round)
    {
        AiTurn turn = new(owner, round.Query, false, DateTimeOffset.FromUnixTimeMilliseconds(round.AskedAtMs));
        turn.EnterPending = false;   // 历史重建的那一排不演进场（一开页几十条一起抬，不像回答，像掉帧）
        turn._streaming = false;
        turn.Append(round.Answer);
        turn.SetSuggestions(round.Suggestions);
        turn.SetVideos(round.Videos, loadMedia: false);
        turn.RaiseState();
        return turn;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// 这一发是"当场问出去"的、还没演过进场。视图消费一次就落掉，
    /// 所以从服务端重建的历史、侧栏翻回来的旧会话、同一个容器重新 Loaded 都不会重演。
    /// </summary>
    internal bool EnterPending { get; set; } = true;

    public string Question { get; }

    /// <summary>这一问发出去的时刻。侧栏那行给的是这段会话的"最新时间"，按最后一问算，
    /// 不是你什么时候点进/切出这段会话。</summary>
    public DateTimeOffset AskedAt { get; }

    /// <summary>
    /// 这一问的时刻摆成人话，三档与侧栏那段会话的 <see cref="AiConversation.DateText"/> 同一套 resw 键：
    /// 今天只给钟点，昨天给「昨天」，更早给「M月d日」。
    /// <b>但昨天与更早那两档一律在后面带上钟点</b>：侧栏一行只代表一段会话可以只说"昨天"，
    /// 对话区里同一段的三问全写"昨天"就互相分不开了，看着不像省字、像坏了。
    /// </summary>
    public string TimeText
    {
        get
        {
            DateTime local = AskedAt.LocalDateTime;
            string clock = local.ToString("HH:mm");
            if (local.Date == DateTime.Today)
            {
                return clock;
            }

            return (local.Date == DateTime.Today.AddDays(-1)
                ? Strings.Get("Ai_HistoryYesterday")
                : local.ToString(Strings.Get("Ai_HistoryDateFormat"))) + " " + clock;
        }
    }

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

    internal void SetVideos(IReadOnlyList<AiVideoCard> cards, bool loadMedia = true)
    {
        Videos.Clear();
        foreach (AiVideoCard card in cards)
        {
            Videos.Add(new AiTurnVideo(card));
        }

        Raise(nameof(VideosVisibility));
        _mediaPending = !loadMedia && Videos.Count > 0;
        if (Videos.Count > 0 && loadMedia)
        {
            _ = LoadMediaAsync(Videos.ToArray());
        }
    }

    /// <summary>历史重建时欠着的图：这段会话被翻开时补一次。</summary>
    internal void LoadPendingMedia()
    {
        if (!_mediaPending)
        {
            return;
        }

        _mediaPending = false;
        _ = LoadMediaAsync(Videos.ToArray());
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
/// 侧栏里的一段历史对话。标题取第一问；日期按这段自己的最新时刻。
/// 两个来源：本次运行里归档的那段（<c>Turns</c> 就是界面上刚用过的那批对象），
/// 和开机时从服务端 <c>/ai/history/</c> 拉回来重建的那段——整段回答与卡片一起回，所以点得开、也接着问。
/// 切回来时 <see cref="Turns"/> 原样接回界面，会话身份三件套一起带回——
/// 接着问还是同一段服务端会话（conversation_id / pre_search_id / rank 都不重置）。
/// </summary>
public sealed partial class AiConversation : INotifyPropertyChanged
{
    private readonly List<AiTurn> _turns;
    private bool _isActive;
    private bool _running;
    private bool _newResult;
    private DateTimeOffset _updatedAt;

    /// <summary>侧栏当下搜的词（空就是不搜）。行是自己存这份的：第一问晚一步落进来时
    /// 要照当下这个词重算一次高亮，不能拿建行之前的旧词。</summary>
    private string _query = string.Empty;

    /// <summary>这一行的第二排当下摆的是命中片段还是时间。</summary>
    private bool _snippetOn;

    /// <summary>摘片段时顺手记下的"命中在哪一问"，由 <see cref="MatchedTurn"/> 交出去。</summary>
    private AiTurn? _hitTurn;

    /// <summary>命中片段以命中处为中心，前后各留这么多字。栏宽 276、第二排限两行，
    /// 再长就被自己的省略号裁掉，所以给的是两行装得下的量。</summary>
    private const int SnippetBeforeCharacters = 10;

    private const int SnippetAfterCharacters = 24;

    public AiConversation(
        IReadOnlyList<AiTurn> turns,
        string conversationId,
        string preSearchId,
        int rank,
        DateTimeOffset updatedAt)
        : this(conversationId, updatedAt)
    {
        _turns.AddRange(turns);
        PreSearchId = preSearchId;
        Rank = rank;
    }

    /// <summary>刚问出第一句、还没有任何归档的新段：先挂进侧栏再往里加轮次，
    /// 所以列表里"正在看的那段"从一开始就在（按下新建对话时空这一段没标题可摆，不进列表）。</summary>
    public AiConversation(string conversationId, DateTimeOffset updatedAt)
    {
        _turns = [];
        ConversationId = conversationId;
        PreSearchId = string.Empty;
        _updatedAt = updatedAt;
    }

    /// <summary>这段自己的轮次账。在屏上时界面与它是同一批对象（切回来原样接回），
    /// 切走后流式还在往里写，所以它是可长的，不是归档那一刻的快照。</summary>
    public IReadOnlyList<AiTurn> Turns => _turns;

    public string ConversationId { get; }

    /// <summary>会话身份两件套：流式收尾时由那一发写回<b>它自己这段</b>，不写全局——
    /// 切走了还在跑的流不该把身份落到用户当下看的那段上。</summary>
    public string PreSearchId { get; internal set; }

    public int Rank { get; internal set; }

    /// <summary>这一段在飞的请求（没有就是 null）。停一段只停那一段，切会话不停。</summary>
    internal CancellationTokenSource? Cts { get; set; }

    internal void AddTurn(AiTurn turn)
    {
        _turns.Add(turn);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));

        // 空的那一行是先挂进列表、后落下第一问的：标题这时才有，高亮得按当下的词重算
        RecomputeMarked();
    }

    /// <summary>这一段正在回答中（列表行右端那枚 ProgressRing 就跟着它）。</summary>
    public bool IsRunning
    {
        get => _running;
        internal set
        {
            if (_running == value)
            {
                return;
            }

            _running = value;
            Raise(nameof(IsRunning));
            Raise(nameof(RunningVisibility));
        }
    }

    public Visibility RunningVisibility => _running ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 答完了、但用户当时不在这段里 —— 列表行给一枚"有新结果"的点，点开就清。
    /// 在屏上答完的不算（他亲眼看着写完，再点个红点属于打扰）。
    /// </summary>
    public bool HasNewResult
    {
        get => _newResult;
        internal set
        {
            if (_newResult == value)
            {
                return;
            }

            _newResult = value;
            Raise(nameof(HasNewResult));
            Raise(nameof(NewResultVisibility));
        }
    }

    public Visibility NewResultVisibility => _newResult ? Visibility.Visible : Visibility.Collapsed;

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

    public string Title => _turns.Count > 0 ? _turns[0].Question : string.Empty;

    /// <summary>行第一排：标题原文 + 当下命中的查询词（没命中就空，渲染端退化成纯文本）。
    /// 拆几处、怎么高亮都在 <see cref="HighlightText"/> 那一头，这一行只负责把两样递出去。</summary>
    public HighlightedText TitleMarked { get; private set; } = new(string.Empty, string.Empty);

    /// <summary>行第二排：搜着、且命中的位置在内容里时，这一排放的是<b>命中片段带上下文</b>（顶掉时间那一排）；
    /// 只在标题命中、或没在搜时，这一排空着，时间照摆。</summary>
    public HighlightedText SnippetMarked { get; private set; } = new(string.Empty, string.Empty);

    public Visibility SnippetVisibility => _snippetOn ? Visibility.Visible : Visibility.Collapsed;

    public Visibility DateVisibility => _snippetOn ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>当下这个词在这段会话里命中的<b>那几问中的哪一问</b>：点开这一行时界面要跳到那一格并闪一下。
    /// 没在搜、或没命中就是 null（跳到底部照旧）。内容命中以摘片段那一处为准，只在标题命中就落在第一问上。</summary>
    internal AiTurn? MatchedTurn { get; private set; }

    /// <summary>
    /// 按当下查询词过一遍这一行，返回这一行该不该留在列表里。
    /// 口径是整段会话：标题（第一问）、后面每一问、每一答正文、挂在回答里的视频卡标题与作者。
    /// 涂色两处：标题里命中的涂在标题上；内容里命中的另摘一段带上下文的话，摆到第二排（顶掉时间）。
    /// </summary>
    internal bool ApplyQuery(string query)
    {
        _query = query;
        return RecomputeMarked();
    }

    private bool RecomputeMarked()
    {
        string title = Title;
        bool titleHit = _query.Length > 0 && title.Contains(_query, StringComparison.OrdinalIgnoreCase);
        TitleMarked = new HighlightedText(title, titleHit ? _query : string.Empty);

        _hitTurn = null;
        string snippet = _query.Length > 0 ? FindSnippet(_query) : string.Empty;
        bool snippetOn = snippet.Length > 0;
        SnippetMarked = new HighlightedText(snippet, snippetOn ? _query : string.Empty);
        _snippetOn = snippetOn;

        MatchedTurn = _query.Length == 0
            ? null
            : _hitTurn ?? (titleHit && _turns.Count > 0 ? _turns[0] : null);

        Raise(nameof(TitleMarked));
        Raise(nameof(SnippetMarked));
        Raise(nameof(SnippetVisibility));
        Raise(nameof(DateVisibility));

        // 没在搜时"命中"恒真——侧栏那枚列表摆的就是全量，两排高亮都留空、排起来跟纯文本一样
        return _query.Length == 0 || titleHit || snippetOn;
    }

    /// <summary>内容里第一处命中摘出来的那一段。顺序：后面每一问 → 那一问的回答正文 → 挂在回答里的视频卡标题与作者。
    /// <b>第一问不摘</b>——它就是标题那一排，再摆一遍是重复。命中就早退：一屏几十段、每段上千字，
    /// 扫到底的代价是按一次按键乘上整列，不该付。</summary>
    private string FindSnippet(string query)
    {
        for (int i = 0; i < _turns.Count; i++)
        {
            AiTurn turn = _turns[i];

            string? cut = i == 0 ? null : Window(turn.Question, query) ?? Window(turn.Answer, query);
            if (cut is not null)
            {
                _hitTurn = turn;
                return cut;
            }

            foreach (AiTurnVideo video in turn.Videos)
            {
                cut = Window(video.Title, query) ?? Window(video.Author, query);
                if (cut is not null)
                {
                    _hitTurn = turn;
                    return cut;
                }
            }
        }

        return string.Empty;
    }

    /// <summary>以命中处为中心取一小段：前 <see cref="SnippetBeforeCharacters"/> 字、后 <see cref="SnippetAfterCharacters"/> 字，
    /// 裁掉的那两头各补一枚省略号。回答正文里全是换行与连排空格（markdown 的账），照原样摘出来会是断口的白，
    /// 所以整段压成单空格再摆。</summary>
    private static string? Window(string text, string query)
    {
        if (text.Length == 0)
        {
            return null;
        }

        int at = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return null;
        }

        int from = Math.Max(0, at - SnippetBeforeCharacters);
        int to = Math.Min(text.Length, at + query.Length + SnippetAfterCharacters);
        string cut = Collapse(text[from..to]);

        return (from > 0 ? "…" : string.Empty) + cut + (to < text.Length ? "…" : string.Empty);
    }

    /// <summary>换行与连排空白压成一个空格（只动这一小段，不碰原文）。</summary>
    private static string Collapse(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool space = false;

        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                space = true;
                continue;
            }

            if (space && sb.Length > 0)
            {
                sb.Append(' ');
            }

            space = false;
            sb.Append(c);
        }

        return sb.ToString();
    }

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

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// AI 页的账：一问一发、正文/卡片/追问、停止与重开，以及空态的推荐问题。
///
/// 会话身份（conversation_id / 第几问 / 上一发的 search_id）全在这里：
/// 一问开一条流，Done 里带回的 search_id 留给下一问当 pre_search_id；新对话重生成 UUID、
/// 把序号清零。<see cref="ResetForAccount"/> 在换号时把整段对话清掉——上一号的回答不该
/// 挂在新号名下，换号后也直接按新 cookie 重取一组推荐问题。
/// </summary>
public sealed partial class AiViewModel : INotifyPropertyChanged
{
    /// <summary>侧栏最多留这么多段；再多就挤掉最旧的，内存里不留无底洞。</summary>
    private const int MaxHistory = 30;

    /// <summary>历史一页拉这么多张卡（一问一答两张，服务端按张数给）。</summary>
    private const int AiHistoryPageSize = 40;

    /// <summary>最多往前翻这么多页就收手：再老的会话也放不进侧栏。</summary>
    private const int AiHistoryMaxPages = 4;

    private string _draft = string.Empty;
    private string _search = string.Empty;

    /// <summary>对话区这一阵子要涂成命中色的那个词：只在"从搜索落点跳进来"那一下有值，
    /// 点开一段没命中的、或新起一段就清空。它不参与筛选（那是 <see cref="Search"/>）——
    /// 改搜索框不重画整段对话，只有跳进来那一下刷一遍。</summary>
    private string _highlightWord = string.Empty;

    /// <summary>涂色那一处落在哪一格、这一格里第几处（-1=不涂）。只由查找条与侧栏命中那一发挪动。</summary>
    private AiTurn? _markTurn;
    private int _markLocal = -1;
    private bool _deepThink;
    private bool _streaming;
    private bool _promptsLoading;
    private bool _historyLoading;
    private bool _historyLoaded;

    /// <summary>换号代次：历史是好几发拉回来的，中途换了号就把旧号那批丢掉，别挂到新号名下。</summary>
    private int _historyEpoch;
    private string _conversationId = Guid.NewGuid().ToString();
    private string _preSearchId = string.Empty;
    private int _rank;

    /// <summary>
    /// 界面上正在看的那段在侧栏里对应的那一行。第一次问出去才建（空段没标题可摆，不进列表），
    /// 从侧栏点开一段时就是那一段。<b>切走不销毁</b>：那一发的流继续往它自己的 AiTurn 身上写，
    /// 跑完由收尾把这一行标成"有新结果"——这就是"回答进行中也能切会话"的前提。
    /// </summary>
    private AiConversation? _active;

    /// <summary>悬停浮层起播用的播放直链账（id → 直链）。CDN 那条地址本身就带签名，一次会话里够用。</summary>
    private readonly Dictionary<string, string> _playUrls = new(StringComparer.Ordinal);

    private AiViewModel()
    {
        Turns.CollectionChanged += (_, _) => RaiseConversation();
        History.CollectionChanged += (_, _) => RebuildShown();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>点开视频卡：页面拿主窗口的 Frame 开播放页（页面自己不持有那枚 Frame）。</summary>
    public event EventHandler<AiVideoOpenArgs>? VideoOpenRequested;

    /// <summary>悬停满 1 秒要浮卡：浮层画在页面那层（滚动视口之外），所以由 <see cref="AiTurnView"/> 造好、经这里递给页面。</summary>
    public event EventHandler<AiGrowArgs>? VideoGrowRequested;

    /// <summary>指针离开那枚卡（或浮层自己）：页面按"换卡还是收手"决定接下来演哪一动。</summary>
    public event EventHandler<FrameworkElement>? VideoGrowCanceled;

    /// <summary>从搜索结果点开一段会话：这一发要跳到命中的那一格并高亮一下。
    /// 跳与闪都是"页面才做得了"的事（要量容器、要滚那枚 ScrollViewer），所以这里只递那一格。</summary>
    public event EventHandler<AiTurn>? TurnJumpRequested;

    public static AiViewModel Shared { get; } = new();

    public ObservableCollection<AiTurn> Turns { get; } = [];

    /// <summary>侧栏历史：正在看的那段也在里面（点了不消失，只标成当前），新起的一段有内容才落进来。</summary>
    public ObservableCollection<AiConversation> History { get; } = [];

    /// <summary>侧栏真正摆出来的那一批：没搜就是 <see cref="History"/> 的全量，搜起来只留命中的。
    /// 列表另开一枚是因为排序、运行态、"有新结果"都记在 <see cref="History"/> 上，
    /// 筛的时候不能真去动那份账（一筛就把在飞的会话筛没，跑完没地方亮）。</summary>
    public ObservableCollection<AiConversation> Shown { get; } = [];

    /// <summary>对话区当下要涂成命中色的那个词（空=不涂）。渲染时现取，不参与筛选，也不随搜索框改动重画对话。</summary>
    public string HighlightWord => _highlightWord;

    /// <summary>当下涂色落在哪一格（null=没涂）。与 <see cref="HighlightWord"/> 是一对：
    /// 词决定"涂什么"，这一对决定"涂哪一处"——查找要的就是"搜到哪一处，屏幕上只有那一处上色"，
    /// 所以对话区不再一次性把每个命中都涂出来。</summary>
    public AiTurn? MarkTurn => _markTurn;

    /// <summary>那一格里的第几处（0 起，-1=不涂）。序号由那一格自己按文档顺序数出来，见 <c>AiTurnView.MarkCount</c>。</summary>
    public int MarkLocal => _markLocal;

    /// <summary>把涂色挪到某一格的第几处。返回有没有真变——没变就别白重画那一格。</summary>
    public bool SetMark(AiTurn? turn, int local)
    {
        if (ReferenceEquals(_markTurn, turn) && _markLocal == local)
        {
            return false;
        }

        _markTurn = turn;
        _markLocal = local;
        return true;
    }

    /// <summary>换掉那个词（Ctrl+F 查找条那一手）。返回有没有真变——没变就别白重画一遍对话。
    /// 词一换，原先站的那一处就不作数了（新一串"处"由页面重数）。</summary>
    public bool SetHighlightWord(string word)
    {
        if (string.Equals(_highlightWord, word, StringComparison.Ordinal))
        {
            return false;
        }

        _highlightWord = word;
        ClearMark();
        return true;
    }

    /// <summary>收掉涂色那一处（换词、关条、换会话都走这里；页面重数完再自己把落点递回来）。</summary>
    public void ClearMark()
    {
        _markTurn = null;
        _markLocal = -1;
    }

    /// <summary>侧栏搜索词。两端都裁空白（只打了空格等于没搜）。每次改动重筛一遍列表。</summary>
    public string Search
    {
        get => _search;
        set
        {
            string next = value?.Trim() ?? string.Empty;
            if (string.Equals(_search, next, StringComparison.Ordinal))
            {
                return;
            }

            _search = next;
            RebuildShown();
        }
    }

    /// <summary>
    /// 按当下的词重摆列表：命中的行才进来，顺便把词写到每一行身上（高亮那一段由行自己算）。
    /// History 一有增减也走这里，所以在飞的段刚问出去、列表就会带上它。
    /// </summary>
    private void RebuildShown()
    {
        Shown.Clear();
        foreach (AiConversation row in History)
        {
            if (row.ApplyQuery(_search))
            {
                Shown.Add(row);
            }
        }

        Raise(nameof(HistoryVisibility));
        Raise(nameof(HistoryEmptyVisibility));
        Raise(nameof(SearchEmptyVisibility));
    }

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

    /// <summary>列表那枚：摆的是筛过的量，全被筛掉时列表自己收起（底下换「没有匹配」那句）。</summary>
    public Visibility HistoryVisibility => Shown.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>一句没历史：只在真的一条没有、且当下没在搜时说话。</summary>
    public Visibility HistoryEmptyVisibility =>
        History.Count == 0 && _search.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>搜到空手：跟"还没历史"是两件事，分开说，免得搜一个词就把「新建第一条对话」那句喊出来。</summary>
    public Visibility SearchEmptyVisibility =>
        _search.Length > 0 && Shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>没登录时空态顶部那条提示（登录按钮由页面喊宿主弹面板）。</summary>
    public Visibility LoginHintVisibility =>
        Douyin.Attached && Douyin.Feed.IsLoggedIn ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>空态第一次进来时取推荐问题；已经有一组就不再打扰服务端。</summary>
    public Task EnsurePromptsAsync() => LoadPromptsAsync(force: false);

    /// <summary>换号/退出：停掉<b>所有</b>在飞的流（上一号的回答不该挂到新号名下）、清空对话与侧栏历史、重取推荐问题与历史。</summary>
    public void ResetForAccount()
    {
        BeginNew(cancelRunning: true);
        History.Clear();
        _historyEpoch++;
        _historyLoaded = false;
        _ = LoadPromptsAsync(force: true);
        _ = LoadHistoryAsync(force: true);
        RefreshLoginHint();
    }

    /// <summary>侧栏第一次进来时拉账号的历史会话；拉过就不打扰服务端（换号时才重拉）。</summary>
    public Task EnsureHistoryAsync() => LoadHistoryAsync(force: false);

    /// <summary>
    /// 拉账号历史：首屏拿当下时刻当游标，之后按这一页最早一问的时刻往前续（服务端只回更早的轮次），
    /// 直到没有下一页、或游标不动了（服务端没照游标筛，别原地转圈）。
    /// 没登录不发这一发；失败就留空侧栏，不报错占位。
    /// </summary>
    private async Task LoadHistoryAsync(bool force)
    {
        if (_historyLoading || (_historyLoaded && !force) ||
            !Douyin.Attached || !Douyin.Feed.IsLoggedIn)
        {
            return;
        }

        _historyLoading = true;
        int epoch = _historyEpoch;
        try
        {
            List<AiHistoryRound> rounds = [];
            long cursor = DateTimeOffset.Now.ToUnixTimeMilliseconds();
            for (int page = 0; page < AiHistoryMaxPages; page++)
            {
                AiHistoryPage result = await Task.Run(() => Douyin.Feed.AiHistoryAsync(cursor, AiHistoryPageSize));
                rounds.AddRange(result.Rounds);
                if (!result.HasMore || result.Rounds.Count == 0 ||
                    result.OldestTs <= 0 || result.OldestTs >= cursor)
                {
                    break;
                }

                cursor = result.OldestTs;
            }

            if (epoch == _historyEpoch)
            {
                _historyLoaded = true;
                MergeServerHistory(rounds);
            }
        }
        finally
        {
            _historyLoading = false;
        }
    }

    /// <summary>
    /// 服务端那一串轮次按 conversation_id 归成一段段会话再进侧栏（历史回的是散着的轮次）。
    /// 已经在列表里的段不动——本次运行里问过/点开过的那份带着界面正在用的身份三件套，
    /// 服务端那份只是它的镜像，换过去反而会把在飞的 pre_search_id 顶掉。
    /// 时刻缺失的轮次不进侧栏：它排不了序，日期也摆不出来。
    /// </summary>
    private void MergeServerHistory(IReadOnlyList<AiHistoryRound> rounds)
    {
        Dictionary<string, List<AiHistoryRound>> groups = new(StringComparer.Ordinal);
        foreach (AiHistoryRound round in rounds)
        {
            if (round.AskedAtMs <= 0 || round.ConversationId.Length == 0)
            {
                continue;
            }

            if (!groups.TryGetValue(round.ConversationId, out List<AiHistoryRound>? list))
            {
                groups[round.ConversationId] = list = [];
            }

            list.Add(round);
        }

        foreach (KeyValuePair<string, List<AiHistoryRound>> group in groups)
        {
            string id = group.Key;
            if (string.Equals(id, _conversationId, StringComparison.Ordinal) || ContainsConversation(id))
            {
                continue;
            }

            List<AiHistoryRound> list = group.Value;
            list.Sort(static (a, b) => a.Rank.CompareTo(b.Rank));
            AiHistoryRound last = list[^1];

            List<AiTurn> turns = new(list.Count);
            foreach (AiHistoryRound round in list)
            {
                turns.Add(AiTurn.Restored(this, round));
            }

            InsertSorted(new AiConversation(
                turns,
                id,
                last.SearchId,
                last.Rank,
                DateTimeOffset.FromUnixTimeMilliseconds(last.AskedAtMs)));
        }
    }

    private bool ContainsConversation(string id)
    {
        foreach (AiConversation row in History)
        {
            if (string.Equals(row.ConversationId, id, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public void RefreshLoginHint() => Raise(nameof(LoginHintVisibility));

    /// <summary>停止钮那一下：只停界面上这一段。后台还在跑的另一段不受影响（它有自己的 cts）。</summary>
    public void Stop() => _active?.Cts?.Cancel();

    /// <summary>
    /// 开新对话：界面上这段留在侧栏里（第一次问出去那拍就已经在列，见 <see cref="EnsureActiveRow"/>），
    /// 这里只换一组会话身份。<b>在飞的流不停</b>：它写的是自己那一段的 AiTurn，
    /// 跑完由收尾把那一行标成"有新结果"，用户回来点开就能接着看。
    /// </summary>
    public void NewChat() => BeginNew(cancelRunning: false);

    /// <summary>
    /// 从侧栏切回一段历史：手上那段收尾（不停它的流），再把那段接回界面与身份三件套。
    /// <b>回答进行中也能切</b>——以前这里第一句就 return，点别的会话毫无反馈，像整个列表被冻住。
    ///
    /// 点开的那条留在列表里、只标成"正在看"（旧口径是先把它 Remove 掉、再塞"刚被切走的那段"，
    /// 点一下会话就从列表里消失，看着像把那条弄丢了）。
    /// </summary>
    public void OpenHistory(AiConversation conversation)
    {
        // 点的就是正在看的那条：不重排、不重装载（重装载会把输入框里没发的草稿一起清掉）。
        // 但**从搜索落点进来的那一发不能就这么回去**——他点的是列表里另一条命中，界面该跳到那一格。
        if (ReferenceEquals(_active, conversation))
        {
            if (conversation.MatchedTurn is { } same)
            {
                // 界面本来就装着这批对象，词得先换掉，再由页面把每一格重数一遍并站到命中的那一处
                _highlightWord = _search;
                ClearMark();
                TurnJumpRequested?.Invoke(this, same);
            }

            return;
        }

        ArchiveActive();

        _active = conversation;
        _conversationId = conversation.ConversationId;
        _preSearchId = conversation.PreSearchId;
        _rank = conversation.Rank;
        conversation.IsActive = true;
        conversation.HasNewResult = false;   // 点开了就把"有新结果"那枚提示清掉

        // 涂哪个词：只有从搜索命中跳进来那一下才涂，点开一段没命中的就收干净。
        // 必须在重装载那一排之前落定——每一格是 attach 的时候现取这个词渲染的。
        // 那"一处"由页面重数完再递回来（序号是新装载这一批自己按文档顺序数出来的，旧那一段的对不上）。
        _highlightWord = conversation.MatchedTurn is null ? string.Empty : _search;
        ClearMark();

        Turns.Clear();
        foreach (AiTurn turn in conversation.Turns)
        {
            Turns.Add(turn);

            // 从服务端拉回来的那段，封面是欠着的：翻开这一段才补图
            turn.LoadPendingMedia();
        }

        // 那段还在跑：停止钮照它摆，新一问也被 CanSend 拦着（一段同时只跑一条流）
        IsStreaming = conversation.IsRunning;
        Draft = string.Empty;
        RaiseConversation();

        // 从搜索结果点进来的：递那一格过去，页面把它滚到视口上沿并闪一下（没命中就是 null，一切照旧）
        if (conversation.MatchedTurn is { } hit)
        {
            TurnJumpRequested?.Invoke(this, hit);
        }
    }

    /// <summary>
    /// 界面上这段离开时的收尾：它第一次问出去那拍就已经在列表里了，所以这里只剩两件事——
    /// 把"正在看"的标记交出去，以及把"按了新建却一句没问"的那段（零轮次、没标题可摆）摘掉。
    /// </summary>
    private void ArchiveActive()
    {
        if (_active is not { } row)
        {
            return;
        }

        row.IsActive = false;
        if (row.Turns.Count == 0)
        {
            History.Remove(row);
        }
    }

    /// <summary>
    /// 界面上这段在侧栏里的那一行：第一次问出去才建（空段没标题可摆），建好就一直在列表里。
    /// 这就是"列表实时长出这一段"的落点——旧口径要等切走才归档进去，正在聊的那段在列表里根本不存在。
    /// </summary>
    private AiConversation EnsureActiveRow()
    {
        if (_active is { } existing)
        {
            return existing;
        }

        var row = new AiConversation(_conversationId, DateTimeOffset.Now) { IsActive = true };
        _active = row;
        InsertSorted(row);
        return row;
    }

    /// <summary>按这一行自己的时刻回到该待的格（时间前推了却还排在旧条目后面，看着就是列表没排序）。</summary>
    private void Resort(AiConversation row)
    {
        if (History.Remove(row))
        {
            InsertSorted(row);
        }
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

    /// <summary>
    /// 挤尾巴时跳过"正在看的那段"与"还在跑的那几段"：宁可临时多留两行，
    /// 也不把一条在飞的会话从列表里挤没——它跑完该亮"有新结果"，人却找不到了。
    /// </summary>
    private void TrimHistory()
    {
        while (History.Count > MaxHistory)
        {
            int victim = -1;
            for (int i = History.Count - 1; i >= 0; i--)
            {
                if (!ReferenceEquals(History[i], _active) && !History[i].IsRunning)
                {
                    victim = i;
                    break;
                }
            }

            if (victim < 0)
            {
                return;
            }

            History.RemoveAt(victim);
        }
    }

    /// <summary>
    /// 换到一段新会话：界面上那段收尾、清屏、换 UUID。<paramref name="cancelRunning"/> 只在换号时用——
    /// 上一号在飞的流必须掐掉，不然它会往旧账号那一段里继续写；同账号下切会话不停流。
    /// </summary>
    private void BeginNew(bool cancelRunning)
    {
        if (cancelRunning)
        {
            foreach (AiConversation row in History)
            {
                row.IsRunning = false;
                row.Cts?.Cancel();
                row.Cts = null;
            }
        }

        ArchiveActive();

        Turns.Clear();
        Draft = string.Empty;
        _highlightWord = string.Empty;   // 新起一段就没有"跳进来的那个词"了，别把颜色带过去
        ClearMark();
        _active = null;
        _conversationId = Guid.NewGuid().ToString();
        _preSearchId = string.Empty;
        _rank = 0;
        IsStreaming = false;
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

        int rank = ++_rank;
        bool deepThink = _deepThink;
        var turn = new AiTurn(this, question, deepThink);

        // 这一问落进"它自己那一段"那一行：第一次问就在这里把行建出来并实时挂进侧栏，
        // 之后即使切走了，流式也照原样往这一行的 AiTurn 上写（回来点开就能看到）。
        AiConversation row = EnsureActiveRow();
        row.Rank = rank;
        row.AddTurn(turn);

        // 行是空标题时先挂进了列表，筛着词的那一路当场过不了；第一问落下后再筛一遍，
        // 命中就立刻长在列表里（没在搜就别动，重摆一遍整列会把每行的容器重建一次）
        if (_search.Length > 0)
        {
            RebuildShown();
        }

        Turns.Add(turn);
        if (row.Touch(turn.AskedAt))
        {
            Resort(row);
        }

        IsStreaming = true;
        row.IsRunning = true;
        Draft = string.Empty;

        var cts = new CancellationTokenSource();
        row.Cts = cts;

        try
        {
            await foreach (AiStreamEvent item in Douyin.Feed.AiAskAsync(
                               new AiAsk(row.ConversationId, row.PreSearchId, rank, question, deepThink),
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
                        // 写回它自己那一段：用户可能早就切到别的会话了，往全局写会把身份落错段
                        if (item.SearchId.Length > 0)
                        {
                            row.PreSearchId = item.SearchId;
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
            // 只收尾自己这一发：这一段被停止或被新一问顶掉时 cts 已经不是它，别替别人复位
            if (ReferenceEquals(row.Cts, cts))
            {
                row.Cts = null;
                row.IsRunning = false;

                if (ReferenceEquals(_active, row))
                {
                    IsStreaming = false;   // 用户就在这段看着它写完，不打扰
                }
                else
                {
                    // 用户当时在别的段里：这一行回到该待的格，并亮一枚"有新结果"，点开就清
                    row.HasNewResult = true;
                    row.Touch(DateTimeOffset.Now);
                    Resort(row);
                }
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
            (VideoCard? card, bool takenDown) = await Task.Run(() => Douyin.Feed.VideoDetailProbeAsync(awemeId, CancellationToken.None));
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
            IReadOnlyList<AiPrompt> items = await Task.Run(() => Douyin.Feed.AiPromptsAsync());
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
