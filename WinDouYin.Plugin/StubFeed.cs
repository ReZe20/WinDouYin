using System.Net.Http;
using WinDouYin.Contracts;

namespace WinDouYin;

/// <summary>
/// 取数门面的**空实现**：没装取数后端插件、插件加载失败，或当前构建是 Native AOT
/// （进程内托管插件不可用）时由 <see cref="DouyinBoot"/> 挂上。用途写清楚，免得被当成能用：
/// <b>它只把应用撑起来并顺带把每一页的空态跑出来</b>。它不是测试替身，也不承诺任何线上行为——
/// 所有读都回空集合、所有写都回失败并带同一句话说明，登录、取流、guard 材料一律不工作。
/// </summary>
public sealed class StubFeed : IDouyinFeed
{
    private const string Msg = "没有加载到取数后端插件：这一档只能空着（装好插件后重启应用）。";

    public ISignIn SignIn { get; } = new StubSignIn();

    public ICommentVerify CommentVerify { get; } = new StubCommentVerify();

#pragma warning disable CS0067 // 空实现永远不会抬这个事件
    public event Action<string>? CommentVerifyRequired;
#pragma warning restore CS0067

    public string Session => string.Empty;

    public bool IsLoggedIn => false;

    /// <summary>没问过就是 null——别用 false 冒充"服务端说这号过期了"。</summary>
    public bool? LoginVerified => null;

    public string MyUid => string.Empty;

    public string MySecUid => string.Empty;

    public string MyAvatarUrl => string.Empty;

    public string MyNickname => string.Empty;

    public string CurrentAccountUid => string.Empty;

    public Task RefreshLoginStateAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task<string> EnsureMyIdentityAsync(CancellationToken ct) => Task.FromResult(string.Empty);

    // ── 信息流与条目 ────────────────────────────────────────────────
    public Task<IReadOnlyList<VideoCard>> NextBurstAsync(IReadOnlyList<string> presentedIds, int fanout, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<VideoCard>>([]);

    public Task<IReadOnlyList<VideoCard>> NextPageAsync(IReadOnlyList<string> presentedIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<VideoCard>>([]);

    public Task<VideoCard?> VideoDetailAsync(string id, CancellationToken ct) => Task.FromResult<VideoCard?>(null);

    public Task<(VideoCard? Card, bool TakenDown)> VideoDetailProbeAsync(string id, CancellationToken ct) =>
        Task.FromResult<(VideoCard?, bool)>((null, false));

    public Task<OpenResult> OpenAsync(string id, CancellationToken ct) =>
        Task.FromResult(new OpenResult(id, string.Empty, string.Empty, string.Empty, [], Msg));

    public Task<(string Url, string Note)> ShortLinkAsync(string awemeId, CancellationToken ct) =>
        Task.FromResult((string.Empty, Msg));

    public Task<FeaturedFeedPage> FeaturedFeedAsync(string tagId, int refreshIndex, CancellationToken ct = default) =>
        Task.FromResult(new FeaturedFeedPage([], false, 0, Msg));

    public Task<FollowFeedPage> FollowFeedAsync(long cursor, int pullType, CancellationToken ct = default) =>
        Task.FromResult(new FollowFeedPage([], [], 0, false, 0, Msg));

    public Task<FamiliarFeedPage> FamiliarFeedAsync(long cursor, int pullType, CancellationToken ct = default) =>
        Task.FromResult(new FamiliarFeedPage([], 0, false, 0, Msg));

    public Task<LiveFeedPage> LiveFeedAsync(long maxTime, CancellationToken ct = default) =>
        Task.FromResult(new LiveFeedPage([], false, 0, 0, Msg));

    public Task<LiveFeedPage> LiveCategoryFeedAsync(
        string partition, int partitionType, long offset, int count = 15, CancellationToken ct = default) =>
        Task.FromResult(new LiveFeedPage([], false, offset, 0, Msg));

    public Task<LiveRoomResult> LiveRoomEnterAsync(string webRid, CancellationToken ct = default) =>
        Task.FromResult(new LiveRoomResult(null, 0, Msg));

    public Task<LiveChatFrame> LiveChatAsync(
        string roomId, string cursor, string internalExt, CancellationToken ct = default) =>
        Task.FromResult(new LiveChatFrame([], cursor, internalExt, 0, 0, string.Empty, Msg));

    // ── AI 抖音 ────────────────────────────────────────────────────
    public Task<IReadOnlyList<AiPrompt>> AiPromptsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<AiPrompt>>([]);

    public async IAsyncEnumerable<AiStreamEvent> AiAskAsync(
        AiAsk ask,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.CompletedTask;
        yield return new AiStreamEvent(AiEventKind.Failed, Msg);
    }

    public Task<AiHistoryPage> AiHistoryAsync(long messageTs, int pageSize, CancellationToken ct = default) =>
        Task.FromResult(new AiHistoryPage([], false, 0));

    public Task<IReadOnlyList<AiWatchQuestion>> AiWatchSuggestionsAsync(string itemId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<AiWatchQuestion>>([]);

    public async IAsyncEnumerable<AiStreamEvent> AiWatchAskAsync(
        AiWatchAsk ask,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.CompletedTask;
        yield return new AiStreamEvent(AiEventKind.Failed, Msg);
    }

    // ── 点赞 / 收藏 / 历史 ─────────────────────────────────────────
    public Task<(bool Ok, bool Liked, string Note)> LikeAsync(string awemeId, bool like, CancellationToken ct, bool flush = true) =>
        Task.FromResult((false, false, Msg));

    public Task<(bool Ok, bool Liked, string Note)> DiggStateAsync(string awemeId, CancellationToken ct) =>
        Task.FromResult((false, false, Msg));

    public Task<(bool Ok, string Note)> CollectAsync(string awemeId, bool collect, CancellationToken ct) =>
        Task.FromResult((false, Msg));

    public Task<IReadOnlyList<CollectFolder>> CollectsFoldersAsync(bool force, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CollectFolder>>([]);

    public Task<(bool Ok, string Note)> CollectsMoveAsync(string awemeId, IReadOnlyList<CollectFolder> folders, CancellationToken ct) =>
        Task.FromResult((false, Msg));

    public Task<(bool Ok, string Note, string NewFolderId)> CollectsMaintainAsync(string name, bool secret, CancellationToken ct) =>
        Task.FromResult((false, Msg, string.Empty));

    public Task<(bool Ok, string Note)> WatchLaterAddAsync(string awemeId, CancellationToken ct) => Task.FromResult((false, Msg));

    public Task<(bool Ok, string Note)> WatchLaterRemoveAsync(string awemeId, CancellationToken ct) => Task.FromResult((false, Msg));

    public Task<CollectedPage> CollectsVideosAsync(string collectsId, long cursor, int count, CancellationToken ct) =>
        Task.FromResult(new CollectedPage([], 0, false));

    public Task<CollectedPage> CollectedVideosAsync(long cursor, int count, CancellationToken ct) =>
        Task.FromResult(new CollectedPage([], 0, false));

    public Task<WatchHistoryPage> HistoryPageAsync(long maxCursor, int count, CancellationToken ct) =>
            Task.FromResult(new WatchHistoryPage([], new Dictionary<string, long>(), 0, false,
                new Dictionary<string, string>(), new Dictionary<string, long>()));

    public Task<WatchLaterPage> WatchLaterPageAsync(long offset, CancellationToken ct) =>
        Task.FromResult(new WatchLaterPage([], 0, false, 0, new Dictionary<string, string>()));

    public Task<HistorySearchPage> HistorySearchAsync(string keyword, long offset, int count, string searchId, CancellationToken ct) =>
        Task.FromResult(new HistorySearchPage([], 0, false, string.Empty));

    public Task<(bool Ok, string Note)> HistoryWriteAsync(string awemeId, string authorId, string preItemId, CancellationToken ct) =>
        Task.FromResult((false, Msg));

    public Task<(bool Ok, string Note)> PlayProgressAsync(string awemeId, long durationMs, long progressMs, CancellationToken ct) =>
        Task.FromResult((false, Msg));

    // ── 评论与弹幕 ─────────────────────────────────────────────────
    public Task<CommentPage> CommentsAsync(string awemeId, long cursor, int count, CancellationToken ct, string insertIds = "") =>
        Task.FromResult(new CommentPage([], 0, false, 0));

    public Task<ReplyPage> CommentRepliesAsync(string awemeId, string commentId, long cursor, int count, CancellationToken ct) =>
        Task.FromResult(new ReplyPage([], 0, false, 0, Ok: false));

    public Task<CommentMentionUserPage> CommentMentionUsersAsync(
        string awemeId, long cursor, int count, CancellationToken ct) =>
        Task.FromResult(new CommentMentionUserPage([], 0, false, Ok: false));

    public Task<CommentMentionUserPage> CommentMentionSearchAsync(
        string query, int count, CancellationToken ct) =>
        Task.FromResult(new CommentMentionUserPage([], 0, false, Ok: false));

    public Task<(bool Ok, string Note)> CommentDiggAsync(string awemeId, string cid, CommentVote vote, int level, CancellationToken ct) =>
        Task.FromResult((false, Msg));

    public Task<(bool Ok, string Cid, string Note)> CommentPublishAsync(
        string awemeId, string text, CancellationToken ct, string replyId = "", string replyToId = "",
        CommentDraftImage? image = null, ImSticker? sticker = null,
        IReadOnlyList<CommentMentionItem>? mentions = null) =>
        Task.FromResult((false, string.Empty, Msg));

    public Task<(CommentDraftImage? Image, string Note)> CommentUploadImageAsync(
        byte[] data, string fileName, CancellationToken ct) =>
        Task.FromResult(((CommentDraftImage?)null, Msg));

    public Task<(bool Ok, string Note)> CommentDeleteAsync(string awemeId, string cid, CancellationToken ct) =>
        Task.FromResult((false, Msg));

    public Task<DanmakuPage> DanmakuPageAsync(string awemeId, long startMs, CancellationToken ct) =>
        Task.FromResult(new DanmakuPage([], 0));

    public Task<(bool Ok, string Id, string Note)> DanmakuPostAsync(string awemeId, string text, long offsetMs, CancellationToken ct) =>
        Task.FromResult((false, string.Empty, Msg));

    public Task<(bool Ok, string Note)> DanmakuDiggAsync(string awemeId, string danmakuId, bool like, CancellationToken ct) =>
        Task.FromResult((false, Msg));

    public Task<(bool Ok, string Note)> DanmakuDeleteAsync(string danmakuId, CancellationToken ct) =>
        Task.FromResult((false, Msg));

    public Task<IReadOnlyList<EmojiItem>> EmojiListAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<EmojiItem>>([]);

    // ── 人 / 主页 / 合集 ───────────────────────────────────────────
    public Task<UserInfoPage> FollowingAsync(long maxTime, int count, CancellationToken ct, int sourceType = 0, string secUserId = "") =>
        Task.FromResult(new UserInfoPage([], 0, false, 0));

    public Task<UserInfoPage> FollowersAsync(long maxTime, int count, CancellationToken ct, int sourceType = 0, string secUserId = "") =>
        Task.FromResult(new UserInfoPage([], 0, false, 0));

    public Task<UserInfoPage> FollowingSidebarAsync(long maxTime, int sourceType, int count, CancellationToken ct = default) =>
        Task.FromResult(new UserInfoPage([], 0, false, 0));

    public Task<(bool Ok, string Note)> FollowUserAsync(string userId, string secUserId, bool follow, CancellationToken ct) =>
        Task.FromResult((false, Msg));

    public Task<NoticeUnread> NoticeUnreadAsync(CancellationToken ct) =>
        Task.FromResult(new NoticeUnread([], 0));

    public Task<NoticePage> NoticeListAsync(int group, long maxTime, int count, CancellationToken ct) =>
        Task.FromResult(new NoticePage([], maxTime, false, 0, Msg));

    /// <summary>契约这里不给可空（界面按"必有一个资料对象"排的版），所以回一张全空的卡，字段一个都不填。</summary>
    public Task<UserProfile> UserProfileOtherAsync(string secUserId, CancellationToken ct) =>
        Task.FromResult(new UserProfile(
            string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty,
            string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, Msg,
            0, 0, 0, 0, 0, false, false, 0, false, 0, false, 0));

    public Task<UserPostPage> UserPostsAsync(string secUserId, long maxCursor, int count, CancellationToken ct, bool fromSelf = false) =>
        Task.FromResult(new UserPostPage([], 0, false));

    public Task<UserPostPage> ProfileRecommendAsync(string secUserId, long maxCursor, int count, CancellationToken ct) =>
        Task.FromResult(new UserPostPage([], 0, false));

    public Task<MixListPage> UserMixPageAsync(string kind, string secUserId, long cursor, int count, CancellationToken ct) =>
        Task.FromResult(new MixListPage([], [], 0, false, 0));

    public Task<MixListPage> FavoriteMixPageAsync(string kind, long cursor, int count, CancellationToken ct) =>
        Task.FromResult(new MixListPage([], [], 0, false, 0));

    public Task<MusicPage> FavoriteMusicsAsync(long cursor, int count, CancellationToken ct) =>
        Task.FromResult(new MusicPage([], 0, false));

    public Task<MusicTrack> MusicDetailAsync(string musicId, CancellationToken ct) =>
        Task.FromResult(new MusicTrack(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, 0));

    public Task<MusicAwemePage> MusicAwemesAsync(string musicId, int cursor, CancellationToken ct) =>
        Task.FromResult(new MusicAwemePage([], cursor, false));

    public Task<string> MusicAudioFallbackAsync(string musicId, CancellationToken ct) =>
        Task.FromResult(string.Empty);

    public Task<MixDetail> MixDetailAsync(string mixId, CancellationToken ct) =>
        Task.FromResult(new MixDetail(
            string.Empty, string.Empty, string.Empty, string.Empty, 0, 0, 0, 0, string.Empty, string.Empty, string.Empty,
            false));

    public Task<(bool Ok, string Note)> MixCollectAsync(string mixId, bool collect, string refererAwemeId, CancellationToken ct) =>
        Task.FromResult((false, Msg));

    public Task<MixEpisodePage> MixEpisodesAsync(string mixId, long cursor, int count, CancellationToken ct) =>
        Task.FromResult(new MixEpisodePage([], 0, false));

    // ── 短剧 ──────────────────────────────────────────────────────
    public Task<PlayletFeedPage> PlayletFeedAsync(string contentType, long offset, CancellationToken ct) =>
        Task.FromResult(new PlayletFeedPage([], 0, false, -1, Msg));

    public Task<PlayletFeedPage> PlayletHotAsync(CancellationToken ct) =>
        Task.FromResult(new PlayletFeedPage([], 0, false, -1, Msg));

    public Task<PlayletEpisodePage> PlayletEpisodesAsync(string seriesId, long cursor, int count, CancellationToken ct) =>
        Task.FromResult(new PlayletEpisodePage([], 0, false));

    public Task<UserPostPage> UserFavoritesAsync(string secUserId, long maxCursor, int count, CancellationToken ct) =>
        Task.FromResult(new UserPostPage([], 0, false));

    // ── 搜索 ──────────────────────────────────────────────────────
    public Task<SearchVideoPage> SearchAsync(SearchQuery request, CancellationToken ct) =>
        Task.FromResult(new SearchVideoPage([], 0, false, string.Empty, [], Msg));

    public Task<SearchUserPage> SearchUsersAsync(SearchQuery request, CancellationToken ct) =>
        Task.FromResult(new SearchUserPage([], 0, false, string.Empty, Msg));

    public Task<IReadOnlyList<HotWord>> HotSearchAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<HotWord>>([]);

    public Task<IReadOnlyList<string>> GuessWordsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<IReadOnlyList<string>> SugAsync(string keyword, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    // ── 私信推送 ──────────────────────────────────────────────────
    public bool ImPushConnected => false;

    public event Action<ImMessage>? ImMessagePushed
    {
        add { }
        remove { }
    }

    public event Action? ImPushStateChanged
    {
        add { }
        remove { }
    }

    public Task StartImPushAsync(CancellationToken ct = default) => Task.CompletedTask;

    public void StopImPush()
    {
    }

    public string ImPreview(ImMessage message) => message.Content;

    // ── 私信 ──────────────────────────────────────────────────────
    public Task<IReadOnlyList<ImConversation>> ImConversationsAsync(bool force, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ImConversation>>([]);

        public Task<ImSharePanel> ImSharePanelAsync(CancellationToken ct) =>
                Task.FromResult(new ImSharePanel([], [], [], [], false, 0, 0));

        public Task<ImConversation?> ImConversationWithUserAsync(string uid, string secUid, long userShortId, CancellationToken ct) =>
                    Task.FromResult<ImConversation?>(null);

    public Task<ImMessagePage> ImMessagesAsync(ImConversation conversation, long beforeSortUs, CancellationToken ct) =>
        Task.FromResult(new ImMessagePage([], 0, false));

    public Task<IReadOnlyList<ImShareCardState>> ImShareCardStatesAsync(
        string conversationShortId, IReadOnlyList<string> awemeIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ImShareCardState>>([]);

    public Task<bool?> ImCommentShareAvailableAsync(string awemeId, string commentId, CancellationToken ct) =>
        Task.FromResult<bool?>(null);

    public IReadOnlyList<ImMessage> ImCachedMessages(string conversationId) => [];

    public IReadOnlyDictionary<string, ImContact> ImCachedUsers(IReadOnlyList<string> secUids) =>
        new Dictionary<string, ImContact>();

    public Task<IReadOnlyDictionary<string, ImContact>> ImUsersAsync(
        IReadOnlyList<string> secUids, CancellationToken ct, bool refresh = false) =>
        Task.FromResult<IReadOnlyDictionary<string, ImContact>>(new Dictionary<string, ImContact>());

    public Task<(bool Ok, string Note)> ImMarkReadAsync(ImConversation conversation, CancellationToken ct) =>
        Task.FromResult((false, Msg));

    public Task<IReadOnlyList<ImReadIndex>> ImReadIndicesAsync(ImConversation conversation, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ImReadIndex>>([]);

    public Task<IReadOnlyList<ImMember>> ImGroupMembersAsync(ImConversation conversation, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ImMember>>([]);

    public Task<(bool Ok, string Note, bool IsMuted, bool IsPinned)> ImSetConversationSettingsAsync(
        ImConversation conversation, bool? mute, bool? pin, CancellationToken ct) =>
        Task.FromResult((false, Msg, conversation.IsMuted, conversation.IsPinned));

    public Task<(bool Ok, string Note)> ImAddGroupMembersAsync(
        ImConversation conversation, IReadOnlyList<string> userIds, CancellationToken ct) =>
        Task.FromResult((false, Msg));

    public Task<(bool Ok, string Note)> ImLeaveGroupAsync(ImConversation conversation, CancellationToken ct) =>
        Task.FromResult((false, Msg));

    public Task<(bool Ok, long ServerId, string Note)> ImSendTextAsync(ImConversation conversation, string text, CancellationToken ct) =>
        Task.FromResult((false, 0L, Msg));

    public Task<(bool Ok, long ServerId, string Note)> ImSendStickerAsync(ImConversation conversation, ImSticker sticker, CancellationToken ct) =>
        Task.FromResult((false, 0L, Msg));

    public Task<(bool Ok, long ServerId, string Note)> ImSendShareAsync(ImConversation conversation, ShareCard card, CancellationToken ct) =>
        Task.FromResult((false, 0L, Msg));

    public Task<(bool Ok, long ServerId, string Note, string Content)> ImSendImageAsync(
        ImConversation conversation, byte[] data, string fileName, CancellationToken ct) =>
        Task.FromResult((false, 0L, Msg, string.Empty));

    public Task<(bool Ok, long ServerId, string Note)> ImForwardAsync(
        ImConversation conversation, string contentJson, int messageType, CancellationToken ct) =>
        Task.FromResult((false, 0L, Msg));

    public Task<(bool Ok, long ServerId, string Note)> ImReplyAsync(
        ImConversation conversation, string text, ImRefer refer, CancellationToken ct) =>
        Task.FromResult((false, 0L, Msg));

    public Task<(bool Ok, string Note)> ImRecallAsync(
        ImConversation conversation, long serverMessageId, CancellationToken ct) =>
        Task.FromResult((false, Msg));

    public Task<(bool Ok, string Note)> ImDeleteAsync(
        ImConversation conversation, long messageId, CancellationToken ct) =>
        Task.FromResult((false, Msg));

    public Task<(bool Ok, long ServerId, string Note)> ImMergeForwardAsync(
        ImConversation conversation, IReadOnlyList<ImMergeItem> items, CancellationToken ct) =>
        Task.FromResult((false, 0L, Msg));

    public Task<(bool Ok, IReadOnlyList<ImMergeRecord> Items, string Note)> ImMergeOpenAsync(
        ImConversation conversation, ImMessage card, CancellationToken ct) =>
        Task.FromResult((false, (IReadOnlyList<ImMergeRecord>)[], Msg));

    public Task<IReadOnlyList<ImSticker>> ImStickersAsync(bool force, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ImSticker>>([]);

    public Task<IReadOnlyList<ImSticker>> ImFavoriteStickersAsync(bool force, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ImSticker>>([]);

    public Task<IReadOnlyList<ImSticker>> ImRecentStickersAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ImSticker>>([]);

    public Task<ImStickerPage> ImSearchStickersAsync(string keyword, long cursor, string convId, CancellationToken ct) =>
        Task.FromResult(new ImStickerPage([], 0, false));

    public Task<(bool Ok, string Note)> ImStickerCollectAsync(ImSticker sticker, bool collect, CancellationToken ct) =>
        Task.FromResult((false, Msg));

    public Task ImStickerRecentRecordAsync(ImSticker sticker, string target, CancellationToken ct) => Task.CompletedTask;

    public bool IsImStickerFavorite(string id) => false;

    public string ImTextContent(string text) => text;

    public string ImStickerContent(ImSticker sticker) => string.Empty;

    public string ImTypeLabel(int type) => "[消息]";

    // ── 会话与账号 ─────────────────────────────────────────────────
    public Task RestoreSessionAsync() => Task.CompletedTask;

    public Task<AccountResult> AdoptSessionAsync(IReadOnlyList<SessionCookie> cookies) =>
        Task.FromResult(new AccountResult(AccountOutcome.Failed, string.Empty, string.Empty, Msg));

    public Task<AccountResult> SwitchAccountAsync(string uid) =>
        Task.FromResult(new AccountResult(AccountOutcome.Failed, string.Empty, string.Empty, Msg));

    public Task<AccountResult> UseSavedAccountAsync(string uid) =>
        Task.FromResult(new AccountResult(AccountOutcome.Failed, uid, string.Empty, Msg));

    public Task<bool> PersistCurrentAccountAsync() => Task.FromResult(false);

    public void PersistCurrentAccountNow()
    {
    }

    public Task UpdateCurrentProfileAsync(string secUid, string nickname, string avatarUrl) => Task.CompletedTask;

    public Task SignOutAsync() => Task.CompletedTask;

    public void SyncUsageAccount()
    {
    }

    public void PrefetchCollects()
    {
    }

    public void PrefetchMessages()
    {
    }

    /// <summary>这一档不会真去取数，也就没有"资料补齐"这回事。</summary>
    public event EventHandler? ImProfilesRefreshed
    {
        add { }
        remove { }
    }

    // ── 取图/取流的头 ──────────────────────────────────────────────
    /// <summary>真实现里这里带 UA/Referer/cookie。空实现什么都不加：官方图床会按缺头拒（403），
    /// 表现就是图片与视频取不到——与"没有后端"这个前提一致，不额外装样子。</summary>
    public void ApplyMediaHeaders(HttpRequestMessage request)
    {
    }

    // ── guard 材料 ─────────────────────────────────────────────────
    public string GuardExtractScript => string.Empty;

    public string GuardDrainScript => string.Empty;

    public string DecodeGuardScript(string raw) => string.Empty;

    public bool AdoptGuardMaterials(string pageJson, string serverDataCookie = "") => false;

    public string GuardSummary => Msg;

    public string GuardKeyFingerprint => string.Empty;

    // ── 个人主页的本地快照 ────────────────────────────────────────
    public ProfileSnapshot? LoadProfileSnapshot(string secUid) => null;

    public ProfileSnapshot? LoadSelfSnapshot(string uid) => null;

    public void SaveProfileSnapshot(ProfileSnapshot snapshot)
    {
    }

    public string? LoadSelfSecUid(string uid) => null;

    public void SaveSelfSecUid(string uid, string secUid)
    {
    }

    /// <summary>0 = 永远不存（空实现不该往盘上写主页快照）。</summary>
    public int MaxProfileCacheRows => 0;

    public SavedAccountInfo? CurrentSavedAccount() => null;

    public IReadOnlyList<SavedAccountInfo> RecentSavedAccounts() => [];

    /// <summary>扫码那一档的空实现：发不出码，也不假装扫过了。</summary>
    private sealed class StubSignIn : ISignIn
    {
        public Task<SignInTicket> IssueAsync(CancellationToken ct) =>
            Task.FromResult(new SignInTicket(SignInStatus.Refused, string.Empty, null, Msg));

        public Task<SignInTicket> PollAsync(string ticket, CancellationToken ct) =>
            Task.FromResult(new SignInTicket(SignInStatus.Refused, ticket, null, Msg));

        public Task<OwnProfile> SelfAsync(CancellationToken ct) =>
            Task.FromResult(new OwnProfile(string.Empty, string.Empty, Msg));

        public Task<OwnProfile> ProfileAsync(CancellationToken ct) =>
            Task.FromResult(new OwnProfile(string.Empty, string.Empty, Msg));

        public Task<(bool? LoggedIn, string Uid)> CheckLoginAsync(CancellationToken ct) =>
            Task.FromResult<(bool?, string)>((false, string.Empty));

        public void SetPassportGuardSource(IPassportGuardSource? source)
        {
        }

        public Task<PassportTicket> BeginPassportAsync(IReadOnlyList<SessionCookie> jar, PassportBrowserSample? sample, CancellationToken ct) =>
            Task.FromResult(NoPassport());

        public Task<PassportTicket> IssuePassportAsync(CancellationToken ct) => Task.FromResult(NoPassport());

        public Task<PassportTicket> PollPassportAsync(CancellationToken ct) => Task.FromResult(NoPassport());

        public Task<PassportTicket> SelectPassportMethodAsync(string way, CancellationToken ct) => Task.FromResult(NoPassport());

        public Task<PassportTicket> SendPassportCodeAsync(CancellationToken ct) => Task.FromResult(NoPassport());

        public Task<PassportTicket> ResendPassportCodeAsync(CancellationToken ct) => Task.FromResult(NoPassport());

        public Task<PassportTicket> ValidatePassportCodeAsync(string code, CancellationToken ct) => Task.FromResult(NoPassport());

        public Task<PassportTicket> ConfirmPassportUpSmsAsync(CancellationToken ct) => Task.FromResult(NoPassport());

        public Task<PassportTicket> BeginPassportFaceAsync(CancellationToken ct) => Task.FromResult(NoPassport());

        public Task<PassportTicket> PollPassportFaceAsync(CancellationToken ct) => Task.FromResult(NoPassport());

        public void ResetPassport()
        {
        }

        private static PassportTicket NoPassport() => new(PassportStatus.Refused, Msg);
    }

    private sealed class StubCommentVerify : ICommentVerify
    {
        public CommentVerifyState Detect(string decisionHeader) => new(false, Msg);
        public void Begin(CommentVerifyState detected) { }
        public Task<CommentVerifyState> SendCodeAsync(CancellationToken ct) =>
            Task.FromResult(new CommentVerifyState(true, Msg));
        public Task<CommentVerifyState> ValidateCodeAsync(string digits, CancellationToken ct) =>
            Task.FromResult(new CommentVerifyState(true, Msg));
    }
}
