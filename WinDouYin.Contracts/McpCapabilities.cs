namespace WinDouYin.Contracts;

/// <summary>一条能力的归属分区：界面按这三段分组摆，勾选页的小标题也用它。</summary>
public enum McpCapabilitySection
{
    /// <summary>公开内容：不需要你的账号也能取。</summary>
    PublicContent,

    /// <summary>账号数据：只读，读到的是你自己账号里的东西。</summary>
    AccountData,

    /// <summary>写入操作：会改动你在抖音上的内容，或真的把消息发出去。</summary>
    Write,
}

/// <summary>
/// 一项能力：id 是落在接入策略里的字面值，名称与说明是界面与 MCP 进程共用的唯一一份文案。
/// </summary>
/// <param name="Id">盘上存的那枚 id；改了它等于把已有接入行的勾选清零。</param>
/// <param name="Section">归属分区（决定新接入行默认开不开；界面不再按它分组）。</param>
/// <param name="Boundary">该能力主要落在哪一枚数据边界上：设置页按这四档给能力分组。</param>
/// <param name="Title">界面与 MCP 拒绝话术里的那句名称。</param>
/// <param name="Description">界面上一行说明：这里面包含哪些工具。</param>
public readonly record struct McpCapabilityInfo(
    string Id,
    McpCapabilitySection Section,
    McpDataBoundary Boundary,
    string Title,
    string Description);

/// <summary>
/// MCP 的能力表：一项开关管一束工具，接入记录里逐行勾选。
/// 名称与说明只写在这里一份——桌面端界面与 MCP 进程的拒绝话术读同一本账，不许两边各抄一份。
/// </summary>
public static class McpCapabilities
{
    // ── 公开内容 ────────────────────────────────────────────────────────
    public const string FeedPublic = "feed.public";
    public const string ContentDetail = "content.detail";
    public const string DanmakuRead = "danmaku.read";
    public const string LiveRead = "live.read";
    public const string SeriesRead = "series.read";
    public const string MusicRead = "music.read";
    public const string MixRead = "mix.read";
    public const string ProfileRead = "profile.read";
    public const string SearchRead = "search.read";
    public const string AiAsk = "ai.ask";
    public const string AiHistory = "ai.history";

    // ── 账号数据（只读）──────────────────────────────────────────────────
    public const string AccountSession = "account.session";
    public const string FeedSubscribe = "feed.subscribe";
    public const string OwnRelations = "own.relations";
    public const string OwnCollects = "own.collects";
    public const string OwnFavorites = "own.favorites";
    public const string OwnHistory = "own.history";
    public const string ImRead = "im.read";
    public const string ImStickerCatalog = "im.stickers";

    // ── 写入操作 ────────────────────────────────────────────────────────
    public const string WriteInteract = "write.interact";
    public const string WriteComment = "write.comment";
    public const string WriteDanmaku = "write.danmaku";
    public const string WriteFollow = "write.follow";
    public const string WriteHistory = "write.history";
    public const string ImSend = "im.send";

    /// <summary>界面与统计的固定顺序：三段各自成块，段内按下面的排列摆；四枚数据边界的分组看 Boundary。</summary>
    public static readonly IReadOnlyList<McpCapabilityInfo> Table =
    [
        new(FeedPublic, McpCapabilitySection.PublicContent, McpDataBoundary.CloudRead, "推荐与精选信息流", "逐页获取推荐信息流，以及精选各分类的瀑布流内容。其中分类清单取自本机内置表，需同时开启「本地读」。"),
        new(ContentDetail, McpCapabilitySection.PublicContent, McpDataBoundary.CloudRead, "作品详情与评论", "单条作品的详情与热门评论，评论与回复的分页，评论可用的表情码，以及作品分享短链。"),
        new(DanmakuRead, McpCapabilitySection.PublicContent, McpDataBoundary.CloudRead, "弹幕浏览", "按时间窗获取指定作品的弹幕。"),
        new(LiveRead, McpCapabilitySection.PublicContent, McpDataBoundary.CloudRead, "直播", "直播热门列表、各分类的房间列表与单个房间的信息。其中分类清单取自本机内置表，需同时开启「本地读」。"),
        new(SeriesRead, McpCapabilitySection.PublicContent, McpDataBoundary.CloudRead, "短剧", "短剧推荐、热榜与分集列表。"),
        new(MusicRead, McpCapabilitySection.PublicContent, McpDataBoundary.CloudRead, "音乐", "音乐详情与使用该音乐的作品列表。"),
        new(MixRead, McpCapabilitySection.PublicContent, McpDataBoundary.CloudRead, "合集", "合集详情与合集内的作品列表。"),
        new(ProfileRead, McpCapabilitySection.PublicContent, McpDataBoundary.CloudRead, "用户主页与作品", "用户主页资料、作品列表、合集与短剧系列列表，以及公开展示的收藏。"),
        new(SearchRead, McpCapabilitySection.PublicContent, McpDataBoundary.CloudRead, "搜索与热榜", "关键词搜索（视频、综合、用户）、热搜榜、猜你想搜与输入提示。"),
        new(AiAsk, McpCapabilitySection.PublicContent, McpDataBoundary.CloudRead, "抖音 AI 问答", "向抖音 AI 提交问题，并获取回答与相关作品。"),
        new(AiHistory, McpCapabilitySection.PublicContent, McpDataBoundary.CloudRead, "抖音 AI 历史", "抖音 AI 的推荐问题与本人的历史问答记录。"),

        new(AccountSession, McpCapabilitySection.AccountData, McpDataBoundary.LocalRead, "会话状态与账号列表", "读取本机保存的登录状态与已存账号列表。其中重新验证当前会话要访问抖音服务器，需同时开启「云端读」。"),
        new(FeedSubscribe, McpCapabilitySection.AccountData, McpDataBoundary.CloudRead, "关注与朋友动态", "获取关注对象的动态信息流，以及互相关注好友的动态信息流。"),
        new(OwnRelations, McpCapabilitySection.AccountData, McpDataBoundary.CloudRead, "关注列表与粉丝列表", "获取本人关注的账号列表与本人的粉丝列表。"),
        new(OwnCollects, McpCapabilitySection.AccountData, McpDataBoundary.CloudRead, "收藏与收藏夹", "获取收藏夹列表、已收藏的作品、指定收藏夹内的作品，以及指定作品的点赞与收藏状态。"),
        new(OwnFavorites, McpCapabilitySection.AccountData, McpDataBoundary.CloudRead, "收藏的音乐与合集", "获取已收藏的音乐、合集与短剧系列。"),
        new(OwnHistory, McpCapabilitySection.AccountData, McpDataBoundary.CloudRead, "观看历史", "获取本人的观看历史，包含每条记录的观看时间。"),
        new(ImRead, McpCapabilitySection.AccountData, McpDataBoundary.CloudRead, "私信内容", "获取私信会话列表、消息记录与联系人资料。"),
        new(ImStickerCatalog, McpCapabilitySection.AccountData, McpDataBoundary.CloudRead, "表情包资源", "获取贴纸的全部分类、已收藏列表与最近使用记录，并支持按关键词检索。"),

        new(WriteInteract, McpCapabilitySection.Write, McpDataBoundary.CloudWrite, "点赞与收藏", "点赞与取消点赞、收藏与取消收藏，以及把作品移入指定收藏夹。"),
        new(WriteComment, McpCapabilitySection.Write, McpDataBoundary.CloudWrite, "评论发布与互动", "发布评论与回复、对评论或回复点赞与点踩，以及删除本人发布的评论。"),
        new(WriteDanmaku, McpCapabilitySection.Write, McpDataBoundary.CloudWrite, "弹幕发布与互动", "发布弹幕、为弹幕点赞，以及撤回本人发布的弹幕。"),
        new(WriteFollow, McpCapabilitySection.Write, McpDataBoundary.CloudWrite, "关注与取消关注", "关注或取消关注指定账号。"),
        new(WriteHistory, McpCapabilitySection.Write, McpDataBoundary.CloudWrite, "写入观看历史", "向本人的观看历史写入一条记录。"),
        new(ImSend, McpCapabilitySection.Write, McpDataBoundary.CloudWrite, "发送私信", "向指定会话发送文本、贴纸或作品分享卡，以及收藏或取消收藏贴纸。"),
    ];

    public static readonly IReadOnlyList<string> All = [.. Table.Select(static row => row.Id)];

    public static McpCapabilityInfo? Find(string? id)
    {
        if (id is not { Length: > 0 })
        {
            return null;
        }

        foreach (McpCapabilityInfo row in Table)
        {
            if (string.Equals(row.Id, id, StringComparison.Ordinal))
            {
                return row;
            }
        }

        return null;
    }

    public static string TitleOf(string? id) => Find(id)?.Title ?? id ?? string.Empty;

    public static bool IsValid(string? id) =>
        id is { Length: > 0 } && Table.Any(row => string.Equals(row.Id, id, StringComparison.Ordinal));

    public static IReadOnlyList<McpCapabilityInfo> In(McpCapabilitySection section) =>
        [.. Table.Where(row => row.Section == section)];

    /// <summary>落在某一枚数据边界下的能力：设置页的四组就是这么铺出来的。</summary>
    public static IReadOnlyList<McpCapabilityInfo> In(McpDataBoundary boundary) =>
        [.. Table.Where(row => row.Boundary == boundary)];

    /// <summary>该 id 是否属于「写入操作」分区：只读外科闸门与旧档位反推都只看这一条。</summary>
    public static bool IsWrite(string? id) => Find(id)?.Section == McpCapabilitySection.Write;

    public static int CountOf(McpCapabilitySection section) => In(section).Count;

    public static int CountOf(McpDataBoundary boundary) => In(boundary).Count;

    /// <summary>
    /// 一条新登记的接入默认开什么：只开「公开内容」那一段。
    /// 账号数据与任何写入动作都必须由用户在设置页逐项开启。
    /// </summary>
    public static IReadOnlyList<string> DefaultCapabilities =>
        [.. In(McpCapabilitySection.PublicContent).Select(static row => row.Id)];

    /// <summary>旧记录里的字段（read / data / blocked，以及上一版的六枚粗能力 id）翻成现在这张表。</summary>
    public static IReadOnlyList<string> FromLegacy(string? permission) => permission switch
    {
        "blocked" => [],
        // 旧 data 档的写动作里没有"发私信"这一项（那时还没有），升级不能凭空多出发送。
        "data" => [.. All.Where(static id => id != ImSend)],
        _ => [.. In(McpCapabilitySection.PublicContent).Concat(In(McpCapabilitySection.AccountData))
                  .Select(static row => row.Id)],
    };

    /// <summary>
    /// 上一版只有六枚粗能力 id，盘上可能还留着它们：按这张对照表铺开成细能力。
    /// 旧 `dm` 只铺成读侧两枚，旧 `write` 不含发送私信——升版不许凭空多出"能发出去"这件事。
    /// </summary>
    private static readonly Dictionary<string, string[]> CoarseAliases = new(StringComparer.Ordinal)
    {
        ["feed"] = [FeedPublic, ContentDetail, DanmakuRead, LiveRead, SeriesRead, MusicRead, MixRead],
        ["search"] = [SearchRead, AiAsk, AiHistory],
        ["people"] = [ProfileRead, MixRead],
        ["mine"] = [AccountSession, FeedSubscribe, OwnRelations, OwnCollects, OwnFavorites, OwnHistory],
        ["dm"] = [ImRead, ImStickerCatalog],
        ["write"] = [WriteInteract, WriteComment, WriteDanmaku, WriteFollow, WriteHistory],
    };

    /// <summary>
    /// 把盘上读到的一串 id 规整成现在这张表：认不出的旧 id 走 <see cref="CoarseAliases"/> 展开，
    /// 展开后仍不含发送私信（那是新加的，旧行没这个概念）。
    /// </summary>
    public static IReadOnlyList<string> Normalize(IEnumerable<string> ids)
    {
        HashSet<string> granted = new(StringComparer.Ordinal);

        foreach (string id in ids)
        {
            if (IsValid(id))
            {
                granted.Add(id);
                continue;
            }

            if (CoarseAliases.TryGetValue(id, out string[]? expanded))
            {
                foreach (string item in expanded)
                {
                    granted.Add(item);
                }
            }
        }

        return [.. All.Where(granted.Contains)];
    }

    /// <summary>
    /// 反推一枚旧档位写回盘上：还没更新的 MCP 进程只认 <c>Permission</c>，
    /// 少了这一行它会把已经勾好的行一律当只读。判断只看"有没有任何写入能力"。
    /// </summary>
    public static string ToLegacy(IReadOnlyList<string> capabilities)
    {
        if (capabilities.Count == 0)
        {
            return "blocked";
        }

        return capabilities.Any(IsWrite) ? "data" : "read";
    }
}
