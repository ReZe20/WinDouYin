namespace WinDouYin.Contracts;

/// <summary>
/// AI 抖音的一问。<c>ConversationId</c> 由客户端生成（官方前端也是随机 UUID），
/// <c>PreSearchId</c> 取上一发的 <see cref="AiStreamEvent.SearchId"/>，首问留空；
/// <c>Rank</c> 是这轮对话里的第几问（官方叫 conversation_rank，从 1 起）。
/// </summary>
public sealed record AiAsk(
    string ConversationId,
    string PreSearchId,
    int Rank,
    string Query,
    bool DeepThink);

/// <summary>空态推荐卡：官方 start 接口给的那一组（分类 + 表情 + 一句问题）。</summary>
public sealed record AiPrompt(string Topic, string Emoji, string Question);

/// <summary>回答里挂的视频卡。封面/头像都是 CDN 直链，点开走主窗口的视频页。</summary>
public sealed record AiVideoCard(
    string AwemeId,
    string Title,
    string Author,
    string Avatar,
    string Cover,
    int DiggCount);

public enum AiEventKind
{
    /// <summary>正文增量（typewriter 那一格，已经按到达顺序拼好的一段）。</summary>
    Text,

    /// <summary>
    /// 正文整段换（A2UI 那一档：服务端每次给的是**累计全文**，不是增量）。
    /// 界面收到它直接替换正文，不要再往上拼。
    /// </summary>
    Replace,

    /// <summary>视频卡整组换（官方是 Replace 语义，后到的覆盖先到的）。</summary>
    Videos,

    /// <summary>被追问的下一组问题。</summary>
    Suggestions,

    /// <summary>这一发开场的会话号（<see cref="AiStreamEvent.ConversationId"/> 与 search_id）：续问要用。</summary>
    Session,

    /// <summary>这一发答完（带回 search_id，下一问的 pre_search_id 用它）。</summary>
    Done,

    /// <summary>失败：<see cref="AiStreamEvent.Text"/> 是给人看的一句话。</summary>
    Failed,
}

/// <summary>
/// 历史里的一问一答（<c>/douyin/select/v1/ai/history/</c> 回的一轮，够界面原样重建一格）。
/// <c>SearchId</c> 是这一轮的 search_id，续问时当 <see cref="AiAsk.PreSearchId"/> 用；
/// <c>AskedAtMs</c> 是服务端记的发问时刻（毫秒），侧栏的日期按它排，不按"什么时候拉的回包"。
/// </summary>
public sealed record AiHistoryRound(
    string ConversationId,
    int Rank,
    string Query,
    long AskedAtMs,
    string SearchId,
    string Answer,
    IReadOnlyList<AiVideoCard> Videos,
    IReadOnlyList<string> Suggestions);

/// <summary>
/// 历史的一页。<c>OldestTs</c> 是这页里最早一问的时刻，拿它当游标续上一页——
/// 服务端只回比 <c>message_ts</c> 更早的轮次，所以它天然严格往前推。
/// </summary>
public sealed record AiHistoryPage(
    IReadOnlyList<AiHistoryRound> Rounds,
    bool HasMore,
    long OldestTs);

/// <summary>流式回答里的一格。Text 为空串以外的字段都是可选的，按 Kind 取。</summary>
public sealed record AiStreamEvent(
    AiEventKind Kind,
    string Text = "",
    IReadOnlyList<AiVideoCard>? Videos = null,
    IReadOnlyList<string>? Suggestions = null,
    string SearchId = "",
    string ConversationId = "");

/// <summary>
/// 右侧面板「AI 抖音」那一档的问题（官方 <c>study/ai_assistant/watch/sug/get</c> 回的一组）。
/// <c>Kind</c>：0 = 普通推荐问（不带时间）、1 = 挂时间点的问（<c>StartMs</c> 有值，点它官方是带着进度去问的）、
/// 2 = 那条特制的「视频总结」（带图标，点了才向 AI 要总结）。
/// <c>SubType</c> 是官方给的分类（剧情后续 / 视频内容拓扑 / 视频无关但评论相关 …），界面上不显示，留着排词用。
/// </summary>
public sealed record AiWatchQuestion(string Content, string SubType, int Kind, long StartMs = 0);

/// <summary>
/// 右侧面板「AI 抖音」的一问（官方 <c>POST aweme/v1/flower/stream/</c>，与完整页那条 SSE 同族但不同端点）。
/// <c>Summary</c>=true 是面板一打开就自动要的那发「总结当前视频内容」：<c>EnterMethod=video_summary</c>、
/// <c>SearchSource=comment_ai_analysis_first_default</c>、<c>YummeScene=video_summary</c>、<c>IsUserTriggered=0</c>；
/// 追问（用户点推荐问或在输入行发）走 <c>ai_input</c>，并把上一发拿到的 conversation_id / search_id 带上。
/// <c>Rank</c> 从 1 起：总结那发是 1，之后每问 +1。
/// </summary>
public sealed record AiWatchAsk(
    string ItemId,
    string Query,
    bool Summary,
    string ConversationId = "",
    string PreSearchId = "",
    int Rank = 1,
    int DurationMs = 0);
