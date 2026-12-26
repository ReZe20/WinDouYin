namespace WinDouYin.Contracts;

/// <summary>
/// 取数门面：界面侧唯一允许依赖的取数入口。方法名与参数刻意和取数层保持同名同序
/// （只有返回类型换成本文件的开源类型），这样"从直连 NativeFeed 换成走门面"是纯 token 替换，
/// 不掺逻辑改动——真要把某档参数（服务端要的档位号、用户类型）藏回取数层，才单独改调用点。
/// </summary>
public interface IDouyinFeed
{
    /// <summary>扫码登录那一档（只有它自己知道 passport 的轮询节奏与状态码）。</summary>
    ISignIn SignIn { get; }

    /// <summary>评论被要求短信身份验证时的协议档（与登录二次验证同族、字段族不同）。</summary>
    ICommentVerify CommentVerify { get; }

    /// <summary>评论写入触发身份验证时抛出，参数＝决策头 JSON 原文（只进内存）。界面据此弹验证窗。</summary>
    event Action<string>? CommentVerifyRequired;

    string Session { get; }

    bool IsLoggedIn { get; }

    /// <summary>真问过服务端才有的结论；null = 还没问过。罐里有 sessionid 不等于没过期。</summary>
    bool? LoginVerified { get; }

    string MyUid { get; }

    string MySecUid { get; }

    string MyAvatarUrl { get; }

    /// <summary>自己的昵称（登录后取到才有，没取到是空串）。引用回复与合并转发那张卡的署名要用它，
    /// 不能拿界面上那枚「我」顶替——那字是给自己看的，发出去对方就看见一个「我」。</summary>
    string MyNickname { get; }

    Task RefreshLoginStateAsync(CancellationToken ct = default);

    Task<string> EnsureMyIdentityAsync(CancellationToken ct);

    // ── 信息流与条目 ────────────────────────────────────────────────
    Task<IReadOnlyList<VideoCard>> NextBurstAsync(IReadOnlyList<string> presentedIds, int fanout, CancellationToken ct);

    Task<IReadOnlyList<VideoCard>> NextPageAsync(IReadOnlyList<string> presentedIds, CancellationToken ct);

    Task<VideoCard?> VideoDetailAsync(string id, CancellationToken ct);

    Task<(VideoCard? Card, bool TakenDown)> VideoDetailProbeAsync(string id, CancellationToken ct);

    Task<OpenResult> OpenAsync(string id, CancellationToken ct);

    Task<(string Url, string Note)> ShortLinkAsync(string awemeId, CancellationToken ct);

    Task<FeaturedFeedPage> FeaturedFeedAsync(string tagId, int refreshIndex, CancellationToken ct = default);

    Task<FollowFeedPage> FollowFeedAsync(long cursor, int pullType, CancellationToken ct = default);

    Task<FamiliarFeedPage> FamiliarFeedAsync(long cursor, int pullType, CancellationToken ct = default);

    /// <summary>官方热门直播流（匿名即可，靠 live.douyin.com 自举的 ttwid）。maxTime=0 取首页。</summary>
    Task<LiveFeedPage> LiveFeedAsync(long maxTime, CancellationToken ct = default);

    /// <summary>
    /// 直播首页的分类流（全部/聊天/音乐/…）：partition 是不带类型前缀的 id（103），
    /// partitionType=4 是一级分类；续页把上一回的 NextMaxTime 当 offset 传回来。
    /// </summary>
    Task<LiveFeedPage> LiveCategoryFeedAsync(
        string partition, int partitionType, long offset, int count = 15, CancellationToken ct = default);

    /// <summary>按网页端 web_rid 进房，拿最新的 HLS 地址与房间信息。</summary>
    Task<LiveRoomResult> LiveRoomEnterAsync(string webRid, CancellationToken ct = default);

    /// <summary>
    /// 直播间聊天（<c>webcast/im/fetch/</c> 长轮询，protobuf）。
    /// 首页 <paramref name="cursor"/> 与 <paramref name="internalExt"/> 传空串；之后每一发都用上一发
    /// <see cref="LiveChatFrame.Cursor"/> 与 <see cref="LiveChatFrame.InternalExt"/> 原样回传。
    /// 一次只覆盖"从上个游标到现在"，页面按 <see cref="LiveChatFrame.FetchIntervalMs"/> 接着轮。
    /// </summary>
    Task<LiveChatFrame> LiveChatAsync(
        string roomId, string cursor, string internalExt, CancellationToken ct = default);

    // ── AI 抖音（so-landing 的 SSE）────────────────────────────────
    /// <summary>空态推荐问题（官方 aisearch/start）。拿不到就回空表，页面用自带那组兜底。</summary>
    Task<IReadOnlyList<AiPrompt>> AiPromptsAsync(CancellationToken ct = default);

    /// <summary>
    /// 发一问、按到达顺序吐流（正文增量 / 视频卡 / 追问 / 结束）。
    /// 身份只靠罐里 .douyin.com 那组会话 cookie，不挂 a_bogus。
    /// </summary>
    IAsyncEnumerable<AiStreamEvent> AiAskAsync(AiAsk ask, CancellationToken ct = default);

    /// <summary>
    /// 账号的 AI 历史，一页若干轮问答（问题气泡 + 整段答案一起回，不用另请详情）。
    /// <c>messageTs</c> 传上一页的 <see cref="AiHistoryPage.OldestTs"/> 就续更早的一页，首屏传当下毫秒。
    /// 身份同样只靠 .douyin.com 那组会话 cookie；拿不到就回空页。
    /// </summary>
    Task<AiHistoryPage> AiHistoryAsync(long messageTs, int pageSize, CancellationToken ct = default);

    // ── AI 抖音 · 右侧面板（跟着当前这条视频走）────────────────────
    /// <summary>
    /// 这条视频的推荐问（官方 <c>study/ai_assistant/watch/sug/get</c>）。不挂 a_bogus/msToken；
    /// 拿不到就回空表。返回的 <see cref="AiWatchQuestion.Kind"/>=2 那条是「视频总结」。
    /// </summary>
    Task<IReadOnlyList<AiWatchQuestion>> AiWatchSuggestionsAsync(string itemId, CancellationToken ct = default);

    /// <summary>
    /// 面板里发一问：<c>Summary</c>=true 是自动要的那份视频总结，false 是追问（带上一发的会话号与 search_id）。
    /// 走 <c>POST aweme/v1/flower/stream/</c>，正文按 A2UI 累计全文给 <see cref="AiEventKind.Replace"/>。
    /// </summary>
    IAsyncEnumerable<AiStreamEvent> AiWatchAskAsync(AiWatchAsk ask, CancellationToken ct = default);

    // ── 点赞 / 收藏 / 历史 ─────────────────────────────────────────
    Task<(bool Ok, bool Liked, string Note)> LikeAsync(string awemeId, bool like, CancellationToken ct, bool flush = true);

    Task<(bool Ok, bool Liked, string Note)> DiggStateAsync(string awemeId, CancellationToken ct);

    /// <summary>收藏/取消到默认夹。作品类型号由取数层自己认，界面上没有那一格。</summary>
    Task<(bool Ok, string Note)> CollectAsync(string awemeId, bool collect, CancellationToken ct);

    Task<IReadOnlyList<CollectFolder>> CollectsFoldersAsync(bool force, CancellationToken ct);

    Task<(bool Ok, string Note)> CollectsMoveAsync(string awemeId, IReadOnlyList<CollectFolder> folders, CancellationToken ct);

    /// <summary>创建收藏夹（写）。secret：true=非公开、false=公开。成功时 Note 是新夹 id。</summary>
    Task<(bool Ok, string Note, string NewFolderId)> CollectsMaintainAsync(string name, bool secret, CancellationToken ct);

    /// <summary>加入「稍后再看」（写）。官方 watchlater/upsert，status_code==0 即成功。</summary>
    Task<(bool Ok, string Note)> WatchLaterAddAsync(string awemeId, CancellationToken ct);

    /// <summary>从「稍后再看」移除（写）。官方 watchlater/remove，移除条数 &gt; 0 才算成功。</summary>
    Task<(bool Ok, string Note)> WatchLaterRemoveAsync(string awemeId, CancellationToken ct);

    Task<CollectedPage> CollectsVideosAsync(string collectsId, long cursor, int count, CancellationToken ct);

    Task<CollectedPage> CollectedVideosAsync(long cursor, int count, CancellationToken ct);

    Task<WatchHistoryPage> HistoryPageAsync(long maxCursor, int count, CancellationToken ct);

    /// <summary>
    /// 「稍后再看」列表（读）。<paramref name="offset"/> 首页给 0，续页把上一页回包的
    /// <see cref="WatchLaterPage.Cursor"/> 原样带回；官方这条没有 count 参数。
    /// </summary>
    Task<WatchLaterPage> WatchLaterPageAsync(long offset, CancellationToken ct);

    /// <summary>
    /// 观看历史搜索（读，服务端过滤）：网页版历史页「搜索你观看的作品」那一发。
    /// <paramref name="offset"/> 从 0 起（回包 <c>cursor</c> 就是下一页 offset），官方一页 10 条；
    /// <paramref name="searchId"/> 首页留空、续页填上一页回包的 <see cref="HistorySearchPage.SearchId"/>。
    /// </summary>
    Task<HistorySearchPage> HistorySearchAsync(string keyword, long offset, int count, string searchId, CancellationToken ct);

    Task<(bool Ok, string Note)> HistoryWriteAsync(string awemeId, string authorId, string preItemId, CancellationToken ct);

    /// <summary>
    /// 观看进度（写）。官方 <c>play/progress</c>：<paramref name="durationMs"/> 视频总时长、
    /// <paramref name="progressMs"/> 已播位置，均按毫秒；body 只带 item_duration/item_id/item_progress。
    /// </summary>
    Task<(bool Ok, string Note)> PlayProgressAsync(string awemeId, long durationMs, long progressMs, CancellationToken ct);

    // ── 评论与弹幕 ─────────────────────────────────────────────────
    /// <summary>
    /// 评论列表。<paramref name="insertIds"/> 是网页版发完评论自己带的那枚 cid（逗号分隔可为空）：
    /// 服务端把它排回第一页——刚发的图/贴纸评论在综合排序里常翻不到，界面发完带图那一发要靠它重取。
    /// </summary>
    Task<CommentPage> CommentsAsync(string awemeId, long cursor, int count, CancellationToken ct, string insertIds = "");

    Task<ReplyPage> CommentRepliesAsync(string awemeId, string commentId, long cursor, int count, CancellationToken ct);

    /// <summary>
    /// 评论输入框 @ 面板的最近联系人（读）。官方 <c>familiar/atlist</c>：query
    /// <c>need_page=true&amp;cursor=0&amp;count=…&amp;scene=2&amp;group_id=&lt;awemeId&gt;</c>；
    /// 回包 <c>user_list[]</c> 每项是标准用户对象，另外带 <c>cursor/has_more</c>。
    /// </summary>
    Task<CommentMentionUserPage> CommentMentionUsersAsync(
        string awemeId, long cursor, int count, CancellationToken ct);

    /// <summary>
    /// 评论输入框 @ 面板的实时用户搜索（读）。官方 <c>api/suggest_words</c> 的 at-user 档：
    /// <c>count=20&amp;query=&lt;输入词&gt;&amp;business_id=30101&amp;category_name=aweme_at_user</c>
    /// 以及 <c>words_source/pd=aweme_at_user</c>；回包 <c>data[0].words[]</c>，用户信息在
    /// <c>params.info</c> 的 JSON 串里。
    /// </summary>
    Task<CommentMentionUserPage> CommentMentionSearchAsync(
        string query, int count, CancellationToken ct);

    /// <summary>
    /// 评论/回复的赞与踩（写）。官方 <c>comment/digg</c> 的形状（2026-10-27 逐字读前端）：**参数全在 query**、
    /// body 是空对象；<paramref name="vote"/> 决定 digg_type 四态，<paramref name="level"/> 只能取
    /// <see cref="CommentVoteLevel"/> 的 1（一级）与 3（回复）——按字面传 2 服务端回 0 但不动账。
    /// </summary>
    Task<(bool Ok, string Note)> CommentDiggAsync(string awemeId, string cid, CommentVote vote, int level, CancellationToken ct);

    /// <summary>
    /// 发评论（写）。<paramref name="image"/> 是**直传换回来的资源号**（见 <see cref="CommentUploadImageAsync"/>），
    /// <paramref name="sticker"/> 是表情包面板选中那枚；两者都不带就是纯文字评论。
    /// <paramref name="mentions"/> 是正文里要通过 <c>text_extra</c> 标出来的 @ 段，空/null 时与旧形状一样发 <c>[]</c>。
    /// 网页版的口径是"一条评论最多带一张图"（image_uri_list 就一枚），表情包与文字也不能同发时的判据由界面把关，
    /// 取数层只管把带的东西照形状塞进 body。
    /// </summary>
    Task<(bool Ok, string Cid, string Note)> CommentPublishAsync(
        string awemeId, string text, CancellationToken ct, string replyId = "", string replyToId = "",
        CommentDraftImage? image = null, ImSticker? sticker = null,
        IReadOnlyList<CommentMentionItem>? mentions = null);

    /// <summary>
    /// 评论发图的第一步：把本地那张图直传上去，换回 <see cref="CommentDraftImage"/>（读+传，不往抖音发任何东西）。
    /// 链是 ImageX 三跳（取凭证 → ApplyImageUpload → TOS 直传 → CommitImageUpload），
    /// 形状与私信那条同构但网关不同，细节见 <c>NativeFeed.CommentUpload.cs</c>。
    /// 失败回 null，<c>Note</c> 给判决话术（不含凭证）。
    /// </summary>
    Task<(CommentDraftImage? Image, string Note)> CommentUploadImageAsync(byte[] data, string fileName, CancellationToken ct);

    Task<(bool Ok, string Note)> CommentDeleteAsync(string awemeId, string cid, CancellationToken ct);

    Task<DanmakuPage> DanmakuPageAsync(string awemeId, long startMs, CancellationToken ct);

    Task<(bool Ok, string Id, string Note)> DanmakuPostAsync(string awemeId, string text, long offsetMs, CancellationToken ct);

    Task<(bool Ok, string Note)> DanmakuDiggAsync(string awemeId, string danmakuId, bool like, CancellationToken ct);

    /// <summary>撤回自己发的那条（"哪一类用户"那一格由取数层自己填）。</summary>
    Task<(bool Ok, string Note)> DanmakuDeleteAsync(string danmakuId, CancellationToken ct);

    Task<IReadOnlyList<EmojiItem>> EmojiListAsync(CancellationToken ct);

    // ── 人 / 主页 / 合集 ───────────────────────────────────────────
    /// <summary>
    /// 关注列表一页。<paramref name="secUserId"/> 空＝自己的（<c>user_id</c>+<c>sec_user_id</c> 都带），
    /// 非空＝看别人的（只带 <c>sec_user_id</c>，他人主页回包里也只有这一枚）。
    /// <paramref name="sourceType"/> 0＝综合（按档默认）、3＝最早关注。
    /// </summary>
    Task<UserInfoPage> FollowingAsync(long maxTime, int count, CancellationToken ct, int sourceType = 0, string secUserId = "");

    /// <summary>粉丝列表一页。<paramref name="secUserId"/> 同 <see cref="FollowingAsync"/>：空＝自己，非空＝别人。</summary>
    Task<UserInfoPage> FollowersAsync(long maxTime, int count, CancellationToken ct, int sourceType = 0, string secUserId = "");

    Task<UserInfoPage> FollowingSidebarAsync(long maxTime, int sourceType, int count, CancellationToken ct = default);

    Task<(bool Ok, string Note)> FollowUserAsync(string userId, string secUserId, bool follow, CancellationToken ct);

    Task<UserProfile> UserProfileOtherAsync(string secUserId, CancellationToken ct);

    /// <summary>某个用户的一页作品；<paramref name="fromSelf"/> = 看自己（本人页与他人页是两套参数）。</summary>
    Task<UserPostPage> UserPostsAsync(string secUserId, long maxCursor, int count, CancellationToken ct, bool fromSelf = false);

    Task<MixListPage> UserMixPageAsync(string kind, string secUserId, long cursor, int count, CancellationToken ct);

    Task<MixListPage> FavoriteMixPageAsync(string kind, long cursor, int count, CancellationToken ct);

    Task<MusicPage> FavoriteMusicsAsync(long cursor, int count, CancellationToken ct);

    /// <summary>一条音乐的详情（标题/作者/封面/音频地址）；取不到回全空串，调用方按空判。</summary>
    Task<MusicTrack> MusicDetailAsync(string musicId, CancellationToken ct);

    /// <summary>这条音乐下的作品列表（music/aweme）；首页 cursor=0，后续回包带下一发 cursor。</summary>
    Task<MusicAwemePage> MusicAwemesAsync(string musicId, int cursor, CancellationToken ct);

    /// <summary>
    /// 只要这条音乐那支音频的直链（<c>music/aweme</c> 首条作品的 <c>music.play_url</c>）：
    /// 「原声」的 <c>music/detail</c> 不给地址，音乐页在没有入口直链时用它兜底；拿不到回空串。
    /// </summary>
    Task<string> MusicAudioFallbackAsync(string musicId, CancellationToken ct);

    Task<MixDetail> MixDetailAsync(string mixId, CancellationToken ct);

    /// <summary>收藏/取消收藏整个合集（<c>mix/collect</c>，action 1/0）。<paramref name="refererAwemeId"/>
    /// 只用于写请求的 Referer（官方那一发是从视频页发的），空串时按合集页发。</summary>
    Task<(bool Ok, string Note)> MixCollectAsync(string mixId, bool collect, string refererAwemeId, CancellationToken ct);

    Task<MixEpisodePage> MixEpisodesAsync(string mixId, long cursor, int count, CancellationToken ct);

    // ── 短剧（官方 /series 页） ────────────────────────────────────
    /// <summary>短剧瀑布流一页。<paramref name="contentType"/> 传空串就是「推荐」；
    /// 续页的 <paramref name="offset"/> 用上一页回包那枚，别按 count 自加。</summary>
    Task<PlayletFeedPage> PlayletFeedAsync(string contentType, long offset, CancellationToken ct);

    /// <summary>短剧「热榜」（<c>series/hot/list</c>，一发取全，条目没有卡级 aweme_id）。</summary>
    Task<PlayletFeedPage> PlayletHotAsync(CancellationToken ct);

    /// <summary>某部短剧的逐集一页（<c>series/aweme</c>，<c>cursor</c> 是集序号，<c>pull_type</c> 固定 2）。</summary>
    Task<PlayletEpisodePage> PlayletEpisodesAsync(string seriesId, long cursor, int count, CancellationToken ct);

    Task<UserPostPage> UserFavoritesAsync(string secUserId, long maxCursor, int count, CancellationToken ct);

    /// <summary>个人主页「推荐」页签（<c>familiar/recommend/feed</c>）；max_cursor 按条数累加，回包与作品档同形。</summary>
    Task<UserPostPage> ProfileRecommendAsync(string secUserId, long maxCursor, int count, CancellationToken ct);

    // ── 右上角通知（互动消息）─────────────────────────────────────
    /// <summary>各分组未读数（<c>notice/count</c>）；未登录或失败回空表 + 状态码。</summary>
    Task<NoticeUnread> NoticeUnreadAsync(CancellationToken ct);

    /// <summary>
    /// 通知列表一页（<c>notice/</c>）。<paramref name="group"/>：960=全部消息、401=粉丝、601=@我的、
    /// 2=评论、3=赞、961=推荐；续页传上一页 <see cref="NoticePage.NextMaxTime"/>。
    /// 与官网同口径：这一发会把该组标已读（is_mark_read=1）。
    /// </summary>
    Task<NoticePage> NoticeListAsync(int group, long maxTime, int count, CancellationToken ct);

    // ── 搜索 ──────────────────────────────────────────────────────
    Task<SearchVideoPage> SearchAsync(SearchQuery request, CancellationToken ct);

    Task<SearchUserPage> SearchUsersAsync(SearchQuery request, CancellationToken ct);

    Task<IReadOnlyList<HotWord>> HotSearchAsync(CancellationToken ct);

    Task<IReadOnlyList<string>> GuessWordsAsync(CancellationToken ct);

    Task<IReadOnlyList<string>> SugAsync(string keyword, CancellationToken ct);

    // ── 私信推送（frontier-im WebSocket） ─────────────────────────
    /// <summary>长连接是否在线。在线时界面可以把轮询降成慢速兜底。</summary>
    bool ImPushConnected { get; }

    /// <summary>
    /// 推送来的一条新消息。**在后台线程上抬**——界面收到后要自己切回 UI 线程再动集合。
    /// </summary>
    event Action<ImMessage>? ImMessagePushed;

    /// <summary>长连通断变化。**在后台线程上抬**。</summary>
    event Action? ImPushStateChanged;

    /// <summary>开长连接；登录后调，重复调只确保在跑。</summary>
    Task StartImPushAsync(CancellationToken ct = default);

    /// <summary>收长连接（退出登录/切号/面板关闭）。</summary>
    void StopImPush();

    /// <summary>把一条消息按会话列表的摘要口径做成一行字（[表情]/[图片]/[分享]…）。</summary>
    string ImPreview(ImMessage message);

    // ── 私信 ──────────────────────────────────────────────────────
        Task<IReadOnlyList<ImConversation>> ImConversationsAsync(bool force, CancellationToken ct);

        /// <summary>
            /// 官方视频分享面板的「完整数据」：<c>aweme/v1/web/im/spotlight/relation/</c> 一发大 JSON，
            /// 含互关好友、最近分享（人/群）、最近聊过（sorted_info）、手动移出名单与分页游标。
            /// 失败抛异常，由面板退化到空态。
            /// </summary>
            Task<ImSharePanel> ImSharePanelAsync(CancellationToken ct);

        /// <summary>
        /// 给一个好友拿（或建）临时单聊会话：官方分享面板对每个人先打 <c>v2/conversation/get_info_list</c>，
        /// 回包带会话 ticket，之后才发得出去。拿不到（对方关闭私信/风控）返回 null。
        /// </summary>
        Task<ImConversation?> ImConversationWithUserAsync(string uid, string secUid, long userShortId, CancellationToken ct);

        Task<ImMessagePage> ImMessagesAsync(ImConversation conversation, long beforeSortUs, CancellationToken ct);

        /// <summary>
        /// 聊天分享卡可用性（读）：按会话 short id 批量查 <c>multi/aweme/detail</c>
        /// （<c>origin_type=chat&amp;request_source=3</c>），filter_list / detail.status 折成同一套原因码。
        /// 失败回空表（调用方按“还没判出来”处理，卡片照旧画）。
        /// </summary>
        Task<IReadOnlyList<ImShareCardState>> ImShareCardStatesAsync(
            string conversationShortId, IReadOnlyList<string> awemeIds, CancellationToken ct);

        /// <summary>
        /// 聊天 105 评论分享卡：这条评论在我这一侧还看得见吗（读）。走官方
        /// <c>comment/list?count=1&amp;insert_ids=&lt;cid&gt;</c>，回包 comments 里有 cid
        /// 或 reply_comment[] 里有 cid 就算在；请求失败/报文异常回 null（别误判成不可见）。
        /// </summary>
        Task<bool?> ImCommentShareAvailableAsync(string awemeId, string commentId, CancellationToken ct);

    /// <summary>
    /// 本进程已经见过的该会话最近消息（init、推送、最近网络页）。只用于打开会话时先把首屏拼对，
    /// 不作为翻页事实源；返回按服务端排序升序的快照。
    /// </summary>
    IReadOnlyList<ImMessage> ImCachedMessages(string conversationId);

    /// <summary>
    /// 只读本进程联系人表中已有的资料（不发起网络请求）。群聊首屏先用它填发送者头像/昵称，
    /// 真正缺的才走 <see cref="ImUsersAsync"/>。
    /// </summary>
    IReadOnlyDictionary<string, ImContact> ImCachedUsers(IReadOnlyList<string> secUids);

    /// <summary>
    /// 私信联系人资料。默认优先用本进程缓存；群成员面板需要准确判断「互相关注」，
    /// 可传 <paramref name="refresh"/> = true 绕过缓存重新取一次。
    /// </summary>
    Task<IReadOnlyDictionary<string, ImContact>> ImUsersAsync(
        IReadOnlyList<string> secUids, CancellationToken ct, bool refresh = false);

    /// <summary>
    /// 把一个会话标成已读（写）：读指针推到这条最后一条消息的排序位，服务端那本未读账跟着清零，
    /// 对方端也会看到「已读」。与发消息同族（同壳同闸），形状/材料没过会被判 KICK，所以只在登录就绪时才报。
    /// </summary>
    Task<(bool Ok, string Note)> ImMarkReadAsync(ImConversation conversation, CancellationToken ct);

    /// <summary>
    /// 这条会话里每个参与者的已读位（读）。单聊两条（自己 + 对方），群聊每人一条——
    /// 自己发出的最后一条的排序位不超过谁的读位，谁就读到了。拿不到回空表，界面什么都不显。
    /// </summary>
    Task<IReadOnlyList<ImReadIndex>> ImReadIndicesAsync(ImConversation conversation, CancellationToken ct);

    /// <summary>完整群成员名单（含服务端角色：0=普通成员，1=群主，2=管理员）。</summary>
    Task<IReadOnlyList<ImMember>> ImGroupMembersAsync(ImConversation conversation, CancellationToken ct);

    /// <summary>改群聊设置：只写明确给出的 <paramref name="mute"/> / <paramref name="pin"/>。</summary>
    Task<(bool Ok, string Note, bool IsMuted, bool IsPinned)> ImSetConversationSettingsAsync(
        ImConversation conversation, bool? mute, bool? pin, CancellationToken ct);

    /// <summary>把联系人加进群（<paramref name="userIds"/> 是数字 uid）。</summary>
    Task<(bool Ok, string Note)> ImAddGroupMembersAsync(
        ImConversation conversation, IReadOnlyList<string> userIds, CancellationToken ct);

    /// <summary>退出群聊。调用方确认后才允许发。</summary>
    Task<(bool Ok, string Note)> ImLeaveGroupAsync(ImConversation conversation, CancellationToken ct);

    Task<(bool Ok, long ServerId, string Note)> ImSendTextAsync(ImConversation conversation, string text, CancellationToken ct);

    Task<(bool Ok, long ServerId, string Note)> ImSendStickerAsync(ImConversation conversation, ImSticker sticker, CancellationToken ct);

    Task<(bool Ok, long ServerId, string Note)> ImSendShareAsync(ImConversation conversation, ShareCard card, CancellationToken ct);

    /// <summary>
    /// 发一张图片消息（写）：先把字节直传到抖音的图床换资源号，再走和文本同一条发送链。
    /// 支持 png/jpg/jpeg/webp/gif（gif 按动图形状发）。失败时 Note 给判决话术，
    /// Content 是真正上线的那段正文 JSON（界面回显自己那条要用，省一次历史往返）。
    /// </summary>
    Task<(bool Ok, long ServerId, string Note, string Content)> ImSendImageAsync(
        ImConversation conversation, byte[] data, string fileName, CancellationToken ct);

    /// <summary>
    /// 转发一条已经存在的消息（写）：把它从服务端读回来的正文 JSON 与原 message_type 原样再发一遍。
    /// 正文形状是取数层的知识，界面只交回"这一条"，不自己拼形状。
    /// </summary>
    Task<(bool Ok, long ServerId, string Note)> ImForwardAsync(
        ImConversation conversation, string contentJson, int messageType, CancellationToken ct);

    /// <summary>
    /// 引用回复（官网菜单第一项「回复」）：正文仍是文本那具，只把 aweType 换成 703，
    /// 并带上 <paramref name="refer"/> 让服务端摊出被引用那条的灰条。发出去的样子以服务端读回为准。
    /// </summary>
    Task<(bool Ok, long ServerId, string Note)> ImReplyAsync(
        ImConversation conversation, string text, ImRefer refer, CancellationToken ct);

    /// <summary>撤回自己发的那条（imapi 命令 702）。能不能撤由服务端判，超窗那句原样上屏。</summary>
    Task<(bool Ok, string Note)> ImRecallAsync(ImConversation conversation, long serverMessageId, CancellationToken ct);

    /// <summary>只从自己这边删掉一条（imapi 命令 701），对方那条不动。服务端不删消息本体，
    /// 只给这一侧打上可见性名单，取数层读回来时筛掉，所以界面不需要知道这条是谁发的。</summary>
    Task<(bool Ok, string Note)> ImDeleteAsync(ImConversation conversation, long messageId, CancellationToken ct);

    /// <summary>
    /// 合并转发（官网多选那条）：先向 <c>im_communication/merge_msg_card/prepare/</c> 登记这一批
    /// 换回服务端校验过的正文与 send_id，再按 message_type=136 发那张"聊天记录"卡。
    /// 少第一步服务端不收，所以这一发没有"直接发 136"的捷径。
    /// </summary>
    Task<(bool Ok, long ServerId, string Note)> ImMergeForwardAsync(
        ImConversation conversation, IReadOnlyList<ImMergeItem> items, CancellationToken ct);

    /// <summary>
    /// 点开一张 136「聊天记录」卡（读）：卡片正文里的 <c>upload_key_list[].key</c> 逐枚向
    /// <c>im_communication/merge_msg_card/get_object_url/</c> 换下载地址，取回的密文按卡片自带的
    /// <c>skey</c> 解开（与私信图片同一套 AES-GCM 口径），得到这一批消息；正文里内联的那几条一并带回。
    /// 界面只交回这张卡片，地址、钥匙、分片怎么拼都由取数层管。
    /// </summary>
    Task<(bool Ok, IReadOnlyList<ImMergeRecord> Items, string Note)> ImMergeOpenAsync(
        ImConversation conversation, ImMessage card, CancellationToken ct);

    Task<IReadOnlyList<ImSticker>> ImStickersAsync(bool force, CancellationToken ct);

    Task<IReadOnlyList<ImSticker>> ImFavoriteStickersAsync(bool force, CancellationToken ct);

    Task<IReadOnlyList<ImSticker>> ImRecentStickersAsync(CancellationToken ct);

    Task<ImStickerPage> ImSearchStickersAsync(string keyword, long cursor, string convId, CancellationToken ct);

    Task<(bool Ok, string Note)> ImStickerCollectAsync(ImSticker sticker, bool collect, CancellationToken ct);

    Task ImStickerRecentRecordAsync(ImSticker sticker, string target, CancellationToken ct);

    bool IsImStickerFavorite(string id);

    /// <summary>自己发出去那条要回显时用的正文形状（形状本身是线上知识，界面只当黑盒串）。</summary>
    string ImTextContent(string text);

    string ImStickerContent(ImSticker sticker);

    /// <summary>没接渲染的消息类型给一句人话摘要（[图片]/[语音]/[聊天记录]…），界面兜底用。</summary>
    string ImTypeLabel(int type);

    // ── 会话与账号（登录交接、切号、落盘、预取）────────────────────
    string CurrentAccountUid { get; }

    Task RestoreSessionAsync();

    Task<AccountResult> AdoptSessionAsync(IReadOnlyList<SessionCookie> cookies);

    Task<AccountResult> SwitchAccountAsync(string uid);

    /// <summary>
    /// 只把档案里那个号装进**本进程**的会话罐，不写账号档案：给 MCP 按接入记录取数用。
    /// 与 <see cref="SwitchAccountAsync"/> 的区别就在"不写"——那一条会把桌面端的当前号一起改掉。
    /// </summary>
    Task<AccountResult> UseSavedAccountAsync(string uid);

    Task<bool> PersistCurrentAccountAsync();

    void PersistCurrentAccountNow();

    Task UpdateCurrentProfileAsync(string secUid, string nickname, string avatarUrl);

    Task SignOutAsync();

    void SyncUsageAccount();

    void PrefetchCollects();

    void PrefetchMessages();

    /// <summary>
    /// 会话资料（备注名 / 昵称 / 头像）在后台补齐后抬一发。冷启动时会话列表先用 init 包里那份
    /// （标题、头像大多本来就有）上屏，补资料那一发要过 900ms 取数闸、被限流时还退避到十几秒，
    /// 不能压在"点开消息"那一拍等。界面收到这一发做一次静默刷新即可，不重开面板、不转圈。
    /// 触发在后台线程，订阅方自己切回 UI 线程。
    /// </summary>
    event EventHandler? ImProfilesRefreshed;

    // ── 取图/取流那一发的头（域名、UA、Referer、cookie 全留在取数层）──
    void ApplyMediaHeaders(HttpRequestMessage request);

    // ── 登录那趟从活页面采回的 guard 材料：脚本与判定全在取数层，界面只当黑盒搬运 ──
    string GuardExtractScript { get; }

    string GuardDrainScript { get; }

    string DecodeGuardScript(string raw);

    /// <summary>
    /// 采用登录页采回的材料。<paramref name="serverDataCookie"/> 是同一拍种下的
    /// <c>bd_ticket_guard_server_data</c> cookie（一次性材料，base64 JSON）；有它就把里面的新票并进来——
    /// localStorage 那份可能还是上一次登录的旧票（2026-11-02 23:32 实录）。
    /// </summary>
    bool AdoptGuardMaterials(string pageJson, string serverDataCookie = "");

    string GuardSummary { get; }

    string GuardKeyFingerprint { get; }

    // ── 个人主页的本地快照：装的是开源类型，但落在哪个目录、什么格式归取数层 ──
    ProfileSnapshot? LoadProfileSnapshot(string secUid);

    ProfileSnapshot? LoadSelfSnapshot(string uid);

    void SaveProfileSnapshot(ProfileSnapshot snapshot);

    string? LoadSelfSecUid(string uid);

    void SaveSelfSecUid(string uid, string secUid);

    /// <summary>单档最多存多少行；超了整档不存（截断会跟游标对不上，留下看不到的空洞）。</summary>
    int MaxProfileCacheRows { get; }

    /// <summary>
    /// 存档里的一个号（只到"账号菜单能列、哪个是当前"这一层）。
    /// 那一整罐 cookie 与 guard 材料不在界面上出现——切号/加号一律回 <see cref="AccountResult"/>。
    /// </summary>
    SavedAccountInfo? CurrentSavedAccount();

    IReadOnlyList<SavedAccountInfo> RecentSavedAccounts();
}

/// <summary>扫码登录那一档。</summary>
public interface ISignIn
{
    Task<SignInTicket> IssueAsync(CancellationToken ct);

    Task<SignInTicket> PollAsync(string ticket, CancellationToken ct);

    Task<OwnProfile> SelfAsync(CancellationToken ct);

    Task<OwnProfile> ProfileAsync(CancellationToken ct);

    Task<(bool? LoggedIn, string Uid)> CheckLoginAsync(CancellationToken ct);

    // ── 产品化登录：隐藏铸罐灌进来，后续全走 passport 协议 ──────────────
    /// <summary>
    /// 挂上“登录页证书头”来源（隐藏 WebView2 的 securitySDK）：产品化登录的 provider 路径
    /// 带它当场生成的四枚 <c>bd-ticket-guard-*</c> 头，服务端回的 server-data 用它配对的私钥落 guard。
    /// 传 null 摘掉。
    /// </summary>
    void SetPassportGuardSource(IPassportGuardSource? source);

    /// <summary>
    /// 用一枚匿名引导罐（由界面侧的隐藏 WebView2 铸出）开始一趟登录：罐只带设备/风控 cookie，
    /// 不许带 sessionid；登录协议从此独立于刷信息的会话罐，失败也不会碰当前号。
    /// </summary>
    Task<PassportTicket> BeginPassportAsync(IReadOnlyList<SessionCookie> jar, PassportBrowserSample? sample, CancellationToken ct);

    /// <summary>要一张新码（过期/换码时点）。沿用 <see cref="BeginPassportAsync"/> 灌进来的那枚罐。</summary>
    Task<PassportTicket> IssuePassportAsync(CancellationToken ct);

    /// <summary>轮一次状态。界面按 5.5 秒节奏调；确认后回执里带整罐会话。</summary>
    Task<PassportTicket> PollPassportAsync(CancellationToken ct);

    /// <summary>二次验证：选定一种服务端下发的方式（当前只有短信链有实录）。</summary>
    Task<PassportTicket> SelectPassportMethodAsync(string way, CancellationToken ct);

    /// <summary>为本次扫码身份请求短信。只有显式点按钮才发，不自动发。</summary>
    Task<PassportTicket> SendPassportCodeAsync(CancellationToken ct);

    /// <summary>重发短信验证码：沿用本次二次验证材料，不重新选方式。</summary>
    Task<PassportTicket> ResendPassportCodeAsync(CancellationToken ct);

    /// <summary>校验六位验证码，通过后继续轮询完成登录交割。</summary>
    Task<PassportTicket> ValidatePassportCodeAsync(string code, CancellationToken ct);

    /// <summary>确认用户已按提示发出上行短信；服务端确认后继续轮询交割。</summary>
    Task<PassportTicket> ConfirmPassportUpSmsAsync(CancellationToken ct);

    /// <summary>开始手机刷脸验证：取 auth_ticket 并返回二维码深链。</summary>
    Task<PassportTicket> BeginPassportFaceAsync(CancellationToken ct);

    /// <summary>轮询手机刷脸结果；通过后继续轮询交割。</summary>
    Task<PassportTicket> PollPassportFaceAsync(CancellationToken ct);

    /// <summary>丢掉这一趟（面板关闭/换号）：清内存里的协议状态与罐，不动已登录的会话。</summary>
    void ResetPassport();
}

/// <summary>
/// 评论写入被要求短信身份验证时的协议档。与 <see cref="ISignIn"/> 的二次验证同族但字段族不同，
/// 且用当前已登录会话（validate_code 的凭证由 CookieContainer 自动落地）。界面拿到的只有状态话术。
/// </summary>
public interface ICommentVerify
{
    /// <summary>从决策头原文解析出验证要求；没有可发短信的方式时 Required=true 但 CanSend=false。</summary>
    CommentVerifyState Detect(string decisionHeader);

    /// <summary>记住本次决策材料，准备发码。先 Detect 且 Required 才调。</summary>
    void Begin(CommentVerifyState detected);

    /// <summary>请求短信验证码（显式点按钮才发）。</summary>
    Task<CommentVerifyState> SendCodeAsync(CancellationToken ct);

    /// <summary>校验六位码；Done=true 表示凭证已进会话罐，界面可原样重发评论。</summary>
    Task<CommentVerifyState> ValidateCodeAsync(string digits, CancellationToken ct);
}
