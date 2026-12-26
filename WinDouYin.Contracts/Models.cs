namespace WinDouYin.Contracts;

// 这一文件是界面侧唯一认得的"数据形状"。字段名与顺序和取数层一一对上，但**不含任何线上知识**：
// 哪个字段来自报文哪一格、哪种游标形式、哪种参数是服务端要的，全都留在取数层里。

/// <summary>
/// 进度条悬停/拖动预览（官方 <c>video.big_thumbs[0]</c>）：若干张雪碧图 + 网格/间隔元数据。
/// 每张图是 <see cref="Cols"/>×<see cref="Rows"/> 格、单格 <see cref="CellWidth"/>×<see cref="CellHeight"/>；
/// <see cref="Sheets"/> 按顺序拼起整条时间轴，第 i 帧落在第 i/(Cols*Rows) 张图的格子里；
/// <see cref="IntervalMs"/> 是相邻两帧的时间间隔（报文 <c>interval</c>，实测 2~3 秒）。
/// 网页端只换 background-position 切格，不另发请求；没有这一格的条目为 null。
/// </summary>
public sealed record SeekPreview(
    IReadOnlyList<string> Sheets, int Frames, int DurationMs,
    int Cols, int Rows, int CellWidth, int CellHeight, int IntervalMs);

/// <summary>一条作品（视频/图文/合集首集都用它）。<see cref="Kind"/> 用来分档："video" / "imagepost" / …</summary>
public sealed record VideoCard(
    string Id, string Kind, string Desc, string Author, string Cover, string Play, string Stats, long CreateTime,
    string SecUid, string AuthorId, string Avatar, int Digg, int Comment, int Collect, int Share, int Width, int Height,
    VideoQualitySet Qualities, string Music = "", bool Pinned = false, int DurationMs = 0, string FriendRecommender = "",
    string MusicId = "", string MusicCover = "", bool Liked = false, string Article = "",
    string MixId = "", string MixName = "", int MixEpisode = 0, int MixTotal = 0,
    IReadOnlyList<CommentMentionItem>? Mentions = null, SeekPreview? PreviewSprite = null,
    bool IsAd = false);

/// <summary>一条音乐的详情（音乐页头部与播放器用）；时长单位线上不稳，界面以播放器实测为准。</summary>
public sealed record MusicTrack(string Id, string Title, string Author, string Cover, string Audio, int DurationMs);

/// <summary>这条音乐下的作品列表：music/aweme 的分页形状（cursor 是条数偏移）。</summary>
public sealed record MusicAwemePage(IReadOnlyList<VideoCard> Items, int NextCursor, bool HasMore);

/// <summary>一张视频分享卡（私信里发的那种），以及它的作者格。</summary>
public sealed record ShareCard(
    string Id, string Title, string Cover, int Width, int Height, string AuthorId, string AuthorAvatar,
    CommentShare? Comment = null);

/// <summary>
/// 要分享的**那一条评论**：带上它，分享卡就发成官方的 105（评论卡：评论原文在上、视频卡在下）。
/// <see cref="ImageUrl"/> 是评论带图时那张图的地址（没有就空，纯文字评论卡）。
/// </summary>
public sealed record CommentShare(string Cid, string Text, string Author, string ImageUrl, string SecUid = "");

/// <summary>"直接打开这条"的结果：拿得到的播放地址 + 头几条评论 + 一句话说明。</summary>
public sealed record OpenResult(string Id, string Desc, string Play, string Stats, IReadOnlyList<string> Comments, string Note);

/// <summary>一个人（关注/粉丝/搜索用户页签同形）。<see cref="FollowStatus"/> 是服务端原值：1=我关注 TA，2=TA 关注我，3=互关。</summary>
public sealed record UserInfo(
    string Uid, string SecUid, string Nickname, string Avatar, string Signature,
    int FollowerCount, int FollowingCount, int AwemeCount, int FollowStatus, string Handle,
    int TotalFavorited = 0);

/// <summary>一页人。翻页把 <see cref="NextMaxTime"/> 原样当下一页的时间游标传回去。</summary>
public sealed record UserInfoPage(IReadOnlyList<UserInfo> Items, long NextMaxTime, bool HasMore, int Total);

/// <summary>某个用户的一页作品，另带回包自带的月份表（主页「日期筛选」的数据源）。</summary>
public sealed record UserPostPage(IReadOnlyList<VideoCard> Items, long MaxCursor, bool HasMore, IReadOnlyList<string>? Months = null);

/// <summary>他人主页的资料卡。IP 属地服务端已带前缀；年龄是纯数字，「岁」由界面补。</summary>
public sealed record UserProfile(
    string Uid, string SecUid, string Nickname, string Avatar, string Handle, string Signature,
    string IpLocation, string Age, string Area, string Cover, string CoverColor, string VerifyLabel,
    int FollowerCount, int FollowingCount, int AwemeCount, int TotalFavorited, int FollowStatus,
    bool ShowFavoriteList, bool IsMixUser, int MixCount, bool IsSeriesUser, int SeriesCount,
    bool IsLiving, long RoomId);

/// <summary>登录态下"我是谁"。</summary>
public sealed record OwnProfile(string Nickname, string AvatarUrl, string Note);

public enum SignInStatus
{
    Idle,
    /// <summary>码已给出，等手机扫。</summary>
    Waiting,
    /// <summary>手机上已扫，等用户在 App 里点确认。</summary>
    Scanned,
    /// <summary>确认完成，会话已落进罐子。</summary>
    Confirmed,
    /// <summary>服务端换了新码，图要重画。</summary>
    Refreshed,
    Expired,
    /// <summary>被风控/参数不过，带着一句原文。</summary>
    Refused,
    /// <summary>没见过的状态：继续轮，别当失败收场。</summary>
    Unknown,
}

/// <summary>扫码这一拍。<see cref="Token"/> 是这一张码的身份（轮询要带回）；<see cref="ErrorCode"/> 是「太频繁」那类要退避的码。</summary>
public sealed record SignInTicket(SignInStatus Status, string Token, byte[]? Png, string Note, int ErrorCode = 0);

/// <summary>
/// 产品化登录（隐藏铸罐 + 纯 C# passport 协议）的阶段。与 <see cref="SignInStatus"/> 分开：
/// 那一套是"只要一张码"的瘦流程，这一套还要演二次验证和人机验证，状态多了两档。
/// </summary>
public enum PassportStatus
{
    Idle,
    /// <summary>正在准备登录环境/请求二维码（铸罐、出码都算这一档）。</summary>
    Working,
    /// <summary>码已给出，等手机扫。</summary>
    Waiting,
    /// <summary>手机上已扫，等 App 里点确认。</summary>
    Scanned,
    /// <summary>服务端要求二次验证：先选方式（短信等），再发码/输码。</summary>
    Verify,
    /// <summary>短信请求已被接口接受，等用户输入六位验证码。</summary>
    Code,
    /// <summary>确认完成、会话已拿到并通过身份查询。</summary>
    Confirmed,
    /// <summary>这张码过期了，要重新出码。</summary>
    Expired,
    /// <summary>被风控/参数不过，带着一句服务端原文。</summary>
    Refused,
    /// <summary>服务端要求安全/人机验证。本机不猜答案，只能转 WebView2 兜底。</summary>
    Challenge,
}

/// <summary>服务端下发的一种二次验证方式；<see cref="Way"/> 是协议值，<see cref="Label"/> 是给人看的名字。</summary>
public sealed record PassportMethod(
    string Way,
    string Label,
    string Mobile = "",
    string SmsContent = "",
    string ChannelMobile = "",
    string Scene = "",
    string CertAppId = "",
    string Flow = "",
    string AuthTicket = "",
    string VerifyScene = "");

/// <summary>
/// 隐藏铸罐从真实浏览器里抓到的一发 passport 轮询样本（只留签名所需的 URL/UA/提示头）。
/// 产品侧用它重建登录专用的 a_bogus 画像；**不带 cookie、二维码或会话**。
/// </summary>
public sealed record PassportBrowserSample(
    string Url,
    string UserAgent,
    IReadOnlyDictionary<string, string> ClientHints);

/// <summary>
/// 隐藏页里 <c>window.securitySDK.generateCertHeaderWithAutoKey</c> 当场生成的一次性登录证书：
/// 四枚 <c>bd-ticket-guard-*</c> 头和配套的 P-256 密钥对。服务端在登录成功响应里回的
/// <c>bd-ticket-guard-server-data</c> 会绑到这一把公钥上，所以私钥必须跟这次请求配对使用。
/// 材料只在内存里传给协议层/取数层，绝不进日志或界面。
/// </summary>
public sealed record PassportCertHeader(
    IReadOnlyDictionary<string, string> Headers,
    string PrivateKey,
    string PublicKey);

/// <summary>
/// 产品化登录的可选“页面证书头”来源（由界面侧的隐藏 WebView2 实现）：
/// 逐发为 provider 路径生成登录证书头，并在响应带回 guard server-data 时落成 guard 材料。
/// </summary>
public interface IPassportGuardSource
{
    Task<PassportCertHeader?> IssueCertHeaderAsync(string path, CancellationToken ct);

    Task<bool> AcceptGuardResponseAsync(PassportCertHeader used, string rawHeaders, CancellationToken ct);
}

/// <summary>
/// 产品化登录这一拍的回执。<see cref="Png"/> 只在出码/换码时带；<see cref="Session"/> 只在
/// <see cref="PassportStatus.Confirmed"/> 时带（整罐 cookie，交给 AdoptSessionAsync 落档）。
/// </summary>
public sealed record PassportTicket(
    PassportStatus Status,
    string Note,
    byte[]? Png = null,
    int ErrorCode = 0,
    IReadOnlyList<PassportMethod>? Methods = null,
    bool CanSend = false,
    bool CanCode = false,
    IReadOnlyList<SessionCookie>? Session = null,
    bool CodeRejected = false,
    string FacePayload = "",
    string FaceAuthTicket = "",
    string FaceScene = "",
    string FaceCertAppId = "",
    string FaceFlow = "");

/// <summary>评论写入被要求短信身份验证时的一拍状态（界面只看到这些，决策材料不浮上来）。</summary>
public sealed record CommentVerifyState(
    bool Required,
    string Note,
    string Mobile = "",
    bool CanSend = false,
    bool CanCode = false,
    bool Done = false);

/// <summary>一个收藏夹。<see cref="Count"/> 是夹内作品数。</summary>
public sealed record CollectFolder(string Id, string Name, int Count, string Cover = "");

/// <summary>一页收藏夹。</summary>
public sealed record FolderPage(IReadOnlyList<CollectFolder> Items, long Cursor, bool HasMore);

/// <summary>收藏的一页作品（夹内或全账号平铺）。</summary>
public sealed record CollectedPage(IReadOnlyList<VideoCard> Items, long Cursor, bool HasMore);

/// <summary>一页观看历史。<see cref="WatchedAt"/> 是作品 id → 观看时刻（毫秒），与发布时间不是一回事；
/// <see cref="Progress"/> 是作品 id → 官方那行「已看14%」，没有这一项的条目不在字典里；
/// <see cref="PlayedMs"/> 是作品 id → 已播毫秒（<c>play_progress.play_progress</c>），用于进页自动跳转。</summary>
public sealed record WatchHistoryPage(
    IReadOnlyList<VideoCard> Items, IReadOnlyDictionary<string, long> WatchedAt, long MaxCursor, bool HasMore,
    IReadOnlyDictionary<string, string> Progress, IReadOnlyDictionary<string, long> PlayedMs);

/// <summary>
/// 一页「稍后再看」（<c>watchlater/list</c>）。<see cref="Cursor"/> 是续页要回传的 <c>offset</c>；
/// <see cref="Total"/> 是账号里一共存了多少条（回包 <c>list_num</c>）；
/// <see cref="Progress"/> 是作品 id → 官方那行「已看81%」，没有这一项的条目不在字典里。
/// </summary>
public sealed record WatchLaterPage(
    IReadOnlyList<VideoCard> Items, long Cursor, bool HasMore, int Total,
    IReadOnlyDictionary<string, string> Progress);

/// <summary>
/// 一页「观看历史搜索」。网页版历史页顶栏那个「搜索你观看的作品」不是给 history/read 加参数，
/// 而是 `home/search/item` + `search_channel=aweme_viewed_video`（**服务端**只在本账号看过的视频里过滤，
/// 一页 10 条、offset 翻页）。<see cref="HeaderText"/> 是服务端给的原句
/// 「找到你最近看过的 68 个相关视频（仅你可搜）」，计数由服务端算，别自己数当前页；
/// <see cref="SearchId"/> 是首页 `extra.logid`，续页必须回传，否则第二页会被挡成空页。
/// 搜索结果卡片没有 `aweme_date`（官方也不显示"什么时候看过"），所以这一档没有观看时间。
/// </summary>
public sealed record HistorySearchPage(
    IReadOnlyList<VideoCard> Items, long Cursor, bool HasMore, string SearchId, string HeaderText = "");

/// <summary>主页「合集」卡：<see cref="UpdatedToEpisode"/> 是更到第几集，<see cref="PlayCount"/> 是热度。</summary>
public sealed record MixCard(string Id, string Name, string Desc, string Cover, int PlayCount, int UpdatedToEpisode, long UpdateTime);

/// <summary>主页「短剧」卡（字段与合集同构，没有正经样本前先按空处理）。</summary>
public sealed record SeriesCard(string Id, string Name, string Desc, string Cover, int EpisodeCount, long UpdateTime);

/// <summary>一页合集/短剧。两档各管一侧，用不上的那侧给空表。</summary>
public sealed record MixListPage(IReadOnlyList<MixCard> Mixes, IReadOnlyList<SeriesCard> Series, long Cursor, bool HasMore, int Total);

/// <summary>合集二级页的资料；<see cref="IsCollected"/> 是当前账号收没收藏这个合集。</summary>
public sealed record MixDetail(
    string Id, string Name, string Desc, string Cover, int PlayCount, int EpisodeCount,
    long CreateTime, long UpdateTime, string Author, string AuthorSecUid, string AuthorAvatar,
    bool IsCollected);

/// <summary>合集里的一集：卡片 + 服务端给的集序号。</summary>
public sealed record MixEpisode(VideoCard Card, int Number);

/// <summary>合集逐集一页。</summary>
public sealed record MixEpisodePage(IReadOnlyList<MixEpisode> Items, long Cursor, bool HasMore);

/// <summary>
/// 短剧页那张海报卡（官方 <c>series/card/feed</c> 的一枚 <c>series</c>）。
/// 一卡一部剧：<see cref="AwemeId"/> 是第一集的 aweme_id（实测与 <c>series/aweme</c> 首页首条同值），
/// <see cref="ShareUrl"/> 是「这部剧」的短链（iesdouyin 的 playlet 分享页）。
/// 播放数/收藏数用 long：<c>play_vv</c> 实测破 20 亿，int 装不下。
/// </summary>
public sealed record PlayletCard(
    string SeriesId, string AwemeId, string Name, string Desc, string Cover,
    string Author, string AuthorAvatar, string AuthorSecUid,
    string StatusText, string TagText, long PlayCount, long CollectCount, int TotalEpisode,
    bool IsCharge, string ShareUrl, long UpdateTime);

/// <summary>短剧一页（瀑布流或热榜共用这个形状；热榜没有卡级 aweme_id，那栏给空串）。</summary>
public sealed record PlayletFeedPage(
    IReadOnlyList<PlayletCard> Items, long Offset, bool HasMore, int StatusCode, string Note);

/// <summary>短剧的一集：卡片 + 集序号 +「第 N 集」文案。</summary>
public sealed record PlayletEpisode(VideoCard Card, int Number, string NumberText);

/// <summary>短剧逐集一页。<see cref="Cursor"/> 是下一发的集序号，不是时间戳。</summary>
public sealed record PlayletEpisodePage(IReadOnlyList<PlayletEpisode> Items, long Cursor, bool HasMore);

/// <summary>
/// 「收藏 → 音乐」一条。<see cref="Play"/> 是回包自带的音频直链（<c>mc_list[].play_url.url_list[0]</c>，
/// 实测 9/9 条都有、206 audio/mpeg 可播）——「原声」的 <c>music/detail</c> 反而不给地址，所以这条得跟着卡片走。
/// </summary>
public sealed record MusicCard(string Id, string Title, string Author, string Cover, string Play = "");

/// <summary>收藏音乐一页（实测一发取全，字段仍在）。</summary>
public sealed record MusicPage(IReadOnlyList<MusicCard> Items, long Cursor, bool HasMore);

/// <summary>热搜榜上的一条词。</summary>
public sealed record HotWord(string Word, int HotValue);

/// <summary>搜索页签。直播那档服务端有回包，但应用还没有直播播放。</summary>
public enum SearchKind
{
    General,
    Video,
    User,
    Live,

    /// <summary>
    /// 观看历史（只在本人账号页发起搜索时出现，见 <see cref="SearchQuery"/> 之外那条
    /// <c>IDouyinFeed.HistorySearchAsync</c>）：服务端在本账号看过的视频里过滤，不走通用搜索端点。
    /// </summary>
    History,

    /// <summary>本人的作品：拿 <see cref="ProfileSearchSnapshot"/> 里已加载的那本账过滤，不发请求。</summary>
    Works,

    /// <summary>本人点过赞的视频：同上（本地账）。</summary>
    Likes,

    /// <summary>本人收藏的视频：同上（本地账）。</summary>
    Favorites,
}

/// <summary>
/// 从本人账号页带进搜索页的本地快照：只装**已经翻到过**的那三本账（作品 / 喜欢 / 收藏视频）。
///
/// 这三档是本地过滤而不是换一个端点——抖音没有"按作者搜关键词"的公开接口（全站搜索会把范围放大），
/// 所以边界就是这里的条数：没在主页点开过的栏在这三档里搜不到，页面会把这句话写进头文案。
/// </summary>
public sealed record ProfileSearchSnapshot(
    IReadOnlyList<VideoCard> Works, IReadOnlyList<VideoCard> Likes, IReadOnlyList<VideoCard> Favorites);

/// <summary>一次搜索：页签 + 词 + 续页游标 + 筛选 + 多列/单列。筛选两组值的编码分流由取数层处理。</summary>
public sealed record SearchQuery(
    SearchKind Kind, string Keyword, long Offset, int Count,
    string SearchId = "", int SortType = 0, int PublishTime = 0, bool MultiColumn = true);

/// <summary>
/// 一页关键词搜索。<see cref="SearchId"/> 必须原样带回下一发，否则第二页会被挡（那时 <see cref="NilType"/> 说清了原因）。
/// <see cref="GuideWords"/> 是官方第二行那排相关词。
/// </summary>
public sealed record SearchVideoPage(
    IReadOnlyList<VideoCard> Items, long Cursor, bool HasMore, string SearchId,
    IReadOnlyList<string> GuideWords = default!, string NilType = "");

/// <summary>一页「用户」页签结果。</summary>
public sealed record SearchUserPage(IReadOnlyList<UserInfo> Items, long Cursor, bool HasMore, string SearchId, string NilType = "");

/// <summary>精选卡：一条作品 + "作者是不是我关注的"（官方卡上那枚绿标）。</summary>
public sealed record FeaturedCard(VideoCard Card, bool Followed);

/// <summary>精选一页。<see cref="StatusCode"/> 用服务端原值；<see cref="Note"/> 给空态/被挡时的一句话。</summary>
public sealed record FeaturedFeedPage(IReadOnlyList<FeaturedCard> Items, bool HasMore, int StatusCode, string Note);

/// <summary>关注流里的一条直播（只进列表，不进舞台）。</summary>
public sealed record LiveCard(
    string RoomId, string Title, string Uid, string SecUid, string Nickname, string Avatar, int UserCount);

/// <summary>关注流一页：视频与直播分开摊。</summary>
public sealed record FollowFeedPage(
    IReadOnlyList<VideoCard> Videos, IReadOnlyList<LiveCard> Lives,
    long NextCursor, bool HasMore, int StatusCode, string Note);

/// <summary>朋友流一页（推荐人已摊进 <see cref="VideoCard.FriendRecommender"/>）。</summary>
public sealed record FamiliarFeedPage(
    IReadOnlyList<VideoCard> Videos, long NextCursor, bool HasMore, int StatusCode, string Note);

/// <summary>
/// 热门直播里的一间直播间。WebRid 是网页端进房键；HlsUrl 是可直接交给 MediaPlayer 的拉流地址。
/// 热门流条目服务端给 status=0（不是"下播"），解析时归一成 2；单房间 enter 的 4 才是已结束。
/// </summary>
public sealed record LiveRoom(
    string WebRid, string RoomId, string Title,
    string OwnerUid, string OwnerSecUid, string OwnerName, string OwnerAvatar,
    int UserCount, string Cover, string HlsUrl, int Status,
    string PreviewHlsUrl = "", IReadOnlyList<LiveQuality>? Qualities = null)
{
    /// <summary>能起播的判据：在播（status=2）且拿到了 HLS 地址。</summary>
    public bool IsPlayable => Status == 2 && HlsUrl.Length > 0;
}

/// <summary>一页热门直播。NextMaxTime 原样带回下一发；HasMore 只在服务端说还有时置真。</summary>
public sealed record LiveFeedPage(
    IReadOnlyList<LiveRoom> Items, bool HasMore, long NextMaxTime, int StatusCode, string Note);

/// <summary>单房间进房结果。Room 为空时 <see cref="Note"/> 说明是下播还是被挡。</summary>
public sealed record LiveRoomResult(LiveRoom? Room, int StatusCode, string Note);

/// <summary>私信的一个会话。<see cref="Ticket"/> 与 <see cref="LastSortUs"/> 是发下一条与拉历史要带的东西。
/// <see cref="Unread"/> 是真未读（badge − 已读的 badge 数），<see cref="BadgeCount"/>/<see cref="ReadIndexV2"/>
/// 是上报已读要原样带回的两格，<see cref="Members"/> 是参与者（uid ↔ sec_uid，群里认已读头像用）。</summary>
public sealed record ImConversation(
    string Id, long ShortId, int Type, string Title, string AvatarUrl, string Preview,
    long LastTimeMs, long LastSortUs, string Ticket, int Unread, string PeerUid, string PeerSecUid,
    int BadgeCount = 0, long ReadIndexV2 = 0, IReadOnlyList<ImMember>? Members = null,
    ImStreak? Streak = null, string Nickname = "",
    int MemberLimit = 0, int MemberCount = 0, bool IsMuted = false, bool IsPinned = false, int MyRole = 0);

/// <summary>会话当前这一档「火花」（连续聊天天数）。<see cref="Level"/> 是官方等级名
/// （normal/green/blue/purple/closeFriend/new_friend，重燃档为 to_recover / recover_*），
/// <see cref="State"/> 1=亮 2=灰 3=待重燃或重燃中，
/// <see cref="Label"/> 表示 <c>text_styles</c> 要的是「可点亮」「重燃中 x/y」那种胶囊小字。</summary>
public sealed record ImStreak(int Days, string Level, int State, string Text, bool Label);

/// <summary>会话参与者：数字 uid ↔ sec_uid，<see cref="Role"/> 为服务端原值
/// （0=普通成员，1=群主，2=管理员），<see cref="SortOrder"/> 是服务端 `sort_order`，
/// 官网在同角色内按它升序排成员；<see cref="Alias"/> 是群昵称，官网显示名优先于普通昵称。</summary>
public sealed record ImMember(
    string Uid, string SecUid, int Role = 0, long SortOrder = 0, string Alias = "")
{
    public bool IsOwner => Role == 1;

    public bool IsAdmin => Role == 2;

    public bool IsManager => IsOwner || IsAdmin;
}

/// <summary>一个参与者在这条会话里的已读位（uid + 读到哪条消息的排序值）。</summary>
public sealed record ImReadIndex(string Uid, long ReadIndexUs, long ReadIndexV2);

/// <summary>一条私信。<see cref="Content"/> 是原始内容串（类型不同形状不同，由界面/摘要映射去解）；
/// Refer* 是引用回复那几格，<see cref="ReferServerId"/>/<see cref="ReferSortUs"/> 用来点引用跳回原位。
/// 撤回：原消息自己带 <see cref="Recalled"/>（正文已被服务端换成 "Recall Content Hided"）；
/// 随后那条 type=40001 的提示带 <see cref="RecallTargetServerId"/> 指向原消息，
/// <see cref="RecallUid"/> 是撤回操作人。</summary>
public sealed record ImMessage(
    string ConversationId, long ServerId, int Type, int MessageType, string SenderUid, string SenderSecUid,
    string Content, long TimeMs, long SortUs, long Seq, string ClientMessageId, bool IsMine,
    int ReferType = 0, string ReferText = "", string ReferSenderUid = "",
    string ReferSenderSecUid = "", string ReferSenderName = "",
    long ReferServerId = 0, long ReferSortUs = 0,
    bool Recalled = false, long RecallTargetServerId = 0, string RecallUid = "");

/// <summary>一页历史消息 + 下一页游标（这一页最老那条的排序时间）。</summary>
public sealed record ImMessagePage(IReadOnlyList<ImMessage> Items, long MinSortUs, bool HasMore);

/// <summary>
/// 引用回复要交给服务端的那几格：被引用那条的 server id 与正文、按类型做成的一行摘要、
/// 发送者三件套，以及"是不是自己那条"（官网据此在 hint 里记 scene_type 1/2）。
/// 界面只交回"这一条"，形状由取数层拼——与 <see cref="IDouyinFeed.ImForwardAsync"/> 同一口径。
/// </summary>
public sealed record ImRefer(
    long ServerId, int MessageType, string ContentJson, string Summary,
    string SenderUid, string SenderSecUid, string SenderName, bool IsMine, long Index = 0);

/// <summary>合并转发选中的那一条：消息本体 + 界面上显示的那个发送者名字（备注优先，
/// 与聊天窗口里看到的一致——卡片预览行照它写，不让取数层再猜一遍人名）。</summary>
public sealed record ImMergeItem(ImMessage Message, string NickName);

/// <summary>
/// 点开一张 136「聊天记录」卡读出的一条。<see cref="Message"/> 是那条消息的本体（正文与原
/// <see cref="ImMessage.MessageType"/> 都照线上那具带回来，界面按普通消息那一套画），
/// <see cref="NickName"/> 是卡片索引 <c>list_content</c> 里给的那个名字（认不到就是空串），
/// <see cref="Summary"/> 非空代表这一条按官网口径**不画正文**、只出这一行
/// （被撤回、对我不可见、服务端标了降级/隐藏的那几种）。
/// </summary>
public sealed record ImMergeRecord(ImMessage Message, string NickName, string Summary);

/// <summary>私信对象资料。备注优先上屏。</summary>
public sealed record ImContact(
    string Uid, string SecUid, string Nickname, string RemarkName, string AvatarUrl,
    int FollowStatus = 0, long UserShortId = 0)
{
    public string DisplayName => RemarkName.Length > 0 ? RemarkName : Nickname.Length > 0 ? Nickname : "抖音用户";

    /// <summary>服务端 <c>follow_status</c> 为 2/3 时双方互关（与官方群成员卡的「互相关注」同口径）。</summary>
    public bool IsMutual => FollowStatus is 2 or 3;
}

/// <summary>
/// 官方分享面板的「可分享好友」（<c>aweme/v1/web/im/spotlight/relation</c> 的 followings 一条）：
/// 名字/头像直接来自回包；<c>UserShortId</c> 只是对方主页 short_id，不是会话 short_id。
/// </summary>
public sealed record ImShareFriend(
    string Uid, string SecUid, string Nickname, string RemarkName, string AvatarUrl,
    long UserShortId = 0, int FollowStatus = 0)
{
    public string DisplayName => RemarkName.Length > 0 ? RemarkName : Nickname;
}

/// <summary>官方面板里的一条“最近分享”目标：conv_type=1 是单聊（uid/sec_uid），=2 是群（conv_id）。</summary>
public sealed record ImSharePanelTarget(
    string Uid, string SecUid, string ConvId, int ConvType, long Timestamp);

/// <summary>
/// 官网 <c>aweme/v1/web/im/spotlight/relation</c> 一发的完整数据：互关好友 + 最近分享（人/群）
/// + 是否还有下一页。面板列表只吃这一份，不再用 IM 会话列表拼接。
/// </summary>
public sealed record ImSharePanel(
    IReadOnlyList<ImShareFriend> Friends,
    IReadOnlyList<ImSharePanelTarget> Recent,
    IReadOnlyList<ImSharePanelTarget> Sorted,
    IReadOnlyList<ImSharePanelTarget> Removed,
    bool HasMore,
    long MaxTime,
    long MinTime);

/// <summary>
/// 表情包资源。私信发送用静图（<see cref="Url"/>），<see cref="Animated"/> 只用来标"官方那份是动图"。
/// 后面四枚是**评论发表情包**才用得上的（网页版 comment/publish 的 sticker_* 那组就认这些）：
/// <see cref="AnimateUri"/> = <c>animate_url.uri</c>（评论正文里的 sticker_uri 取它，不是静图那枚）、
/// <see cref="StickerType"/> = <c>sticker_type</c>、<see cref="AnimateFormat"/> = <c>animate_type</c>
/// （sticker_format）、<see cref="AuthorSecUid"/> = <c>author.sec_uid</c>。
/// 私信那几条链不读这四枚，取不到就留空/零，不影响发送。
/// </summary>
public sealed record ImSticker(
    string Id, string DisplayName, string Uri, IReadOnlyList<string> UrlList, int Width, int Height, bool Animated,
    string AnimateUri = "", int StickerType = 0, string AnimateFormat = "", string AuthorSecUid = "",
    IReadOnlyList<string>? AnimateUrlList = null)
{
    public string Url => UrlList.Count > 0 ? UrlList[0] : string.Empty;

    /// <summary>动图那一档的直链（<c>animate_url.url_list[0]</c>）；没有就空串，面板只能拿静图顶。</summary>
    public string AnimateUrl => AnimateUrlList is { Count: > 0 } ? AnimateUrlList[0] : string.Empty;

    /// <summary>评论正文的 sticker_uri：动图 uri 优先（照网页版），没有就退回静图那枚。</summary>
    public string CommentUri => AnimateUri.Length > 0 ? AnimateUri : Uri;
}

/// <summary>一页表情搜索结果（热门/收藏只有首页，不影响）。</summary>
public sealed record ImStickerPage(IReadOnlyList<ImSticker> Items, long NextCursor, bool HasMore);

/// <summary>
/// 一枚会话 cookie 的形状。它就是浏览器/WebView2 里那一格，不含任何站点知识；
/// 登录那趟要把采到的 cookie 交给取数层，靠它搬运。
/// </summary>
public readonly record struct SessionCookie(string Name, string Value, string Domain, string Path, long ExpiresUnix);

/// <summary>
/// 守卫材料要认的 cookie 名。登录交割那一拍服务端种下 <see cref="ServerData"/>（一次性材料：
/// base64 JSON 的 ticket/ts_sign/client_cert/log_id/create_time），页面 JS 约 0.5 秒后删掉；
/// 登录框（界面侧）与材料解析（取数侧）都得认这个名字，放这里免得各写一份。
/// 2026-11-02 23:32 实录：localStorage 里可能还是上一次登录的旧票，新票只在这枚 cookie 里。
/// </summary>
public static class GuardCookies
{
    public const string ServerData = "bd_ticket_guard_server_data";
}

/// <summary>交接/切号那一趟的结果。<see cref="Expired"/> = 服务端明说这个号没登着，档案已抹掉；
/// <see cref="Failed"/> = 问不出结论（网络断了/回包不像 JSON），会话回滚到上一个号。</summary>
public enum AccountOutcome
{
    Success,
    Expired,
    Failed,
}

/// <summary>切号/加号的回执。<see cref="Uid"/> 与 <see cref="Nickname"/> 只在 <c>Success</c> 时有意义。</summary>
public sealed record AccountResult(AccountOutcome Kind, string Uid, string Nickname, string Message);

/// <summary>
/// 个人主页的一份本地快照：资料 + 各档已取到的那一段。它是**盘上的形状**而不是报文形状——
/// 字段名沿用旧档案，所以先前存的快照还能直接读。存与取都走取数门面（只有它知道该落在哪个目录）。
/// </summary>
public sealed class ProfileSnapshot
{
    public int Version { get; set; } = 1;

    public string SecUid { get; set; } = string.Empty;

    public long SavedAtMs { get; set; }

    public UserProfile? Profile { get; set; }

    /// <summary>按档名存的第一屏。档名由主页那边自己定，这里只当键。</summary>
    public Dictionary<string, FeedSnapshot> States { get; set; } = [];
}

/// <summary>快照里一档的行与游标；只填这一档用得上的那几个集合。</summary>
public sealed class FeedSnapshot
{
    public long Cursor { get; set; }

    public bool HasMore { get; set; }

    public List<VideoCard> Cards { get; set; } = [];

    public Dictionary<string, long> WatchedAt { get; set; } = [];

    public List<string> Months { get; set; } = [];

    public List<MixCard> Mixes { get; set; } = [];

    public List<SeriesCard> Series { get; set; } = [];

    public List<MusicCard> Musics { get; set; } = [];

    public List<CollectFolder> Folders { get; set; } = [];
}


/// <summary>
/// 存档里的一个号（只到"账号菜单要能列、能认当前是哪个"这一层）。
/// 那一整罐 cookie 与 guard 材料不在这里——它们留在取数层，界面拿不到也不该拿。
/// </summary>
public sealed record SavedAccountInfo(string Uid, string SecUid, string Nickname, string AvatarUrl, long LastUsedUnix);
