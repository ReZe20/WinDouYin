namespace WinDouYin.Contracts;

/// <summary>
/// 评论里带的一张图。<c>Url</c> 原图、<c>ThumbUrl</c> 缩略（列表铺这一枚，点开才用原图）。
/// 宽高是给"按比例占位"用的，别自己猜。
/// </summary>
public sealed record CommentImageItem(string Url, string ThumbUrl, int Width, int Height);

/// <summary>
/// 评论里的一枚表情包。这里统一给**静图**地址：动图是 webp 动画，WinUI 的 Image 只画第一帧，
/// 摆静图反而不误导（宽高照原文带，占位用）。
/// </summary>
public sealed record CommentStickerItem(string Url, int Width, int Height);

/// <summary>
/// 评论正文里的一段 @提及。<see cref="Start"/>/<see cref="End"/> 是正文里的 UTF-16 下标（服务端
/// <c>text_extra</c> 里 <c>type=0</c> 那一族，网页版原样拿来切字符串）；<see cref="SecUid"/> 是被提及人的
/// 主页号——官网把这段文字渲染成指向 <c>/user/{sec_uid}</c> 的链接。
/// 作品描述里的 @提及与评论同源（同一条 <c>text_extra</c> 规则），<c>VideoCard.Mentions</c> 也用它。
/// </summary>
public sealed record CommentMentionItem(int Start, int End, string SecUid, string UserId = "");

/// <summary>
/// 评论输入框 @ 面板里的一个最近联系人（官方 <c>familiar/atlist</c> 的 <c>user_list[]</c>）。
/// <see cref="RemarkName"/> 与 <see cref="Label"/> 都可能为空；界面优先用备注名作显示名，
/// 用关系标签/认证文案作副标题。
/// </summary>
public sealed record CommentMentionUser(
    string Uid, string SecUid, string Nickname, string AvatarUrl = "",
    string RemarkName = "", string Label = "");

/// <summary>
/// 一页最近 @ 联系人。<see cref="Cursor"/> 是续页游标；<see cref="Ok"/>=false 表示这一发没拿到
/// 正经 JSON（网络失败/非 200/非零 status_code），界面可以退回本页作者。
/// </summary>
public sealed record CommentMentionUserPage(
    IReadOnlyList<CommentMentionUser> Items, long Cursor, bool HasMore, bool Ok = true);

/// <summary>
/// 评论的赞/踩动作。官方 <c>comment/digg</c> 的 <c>digg_type</c> 就这四态（2026-10-27 逐字读前端调用点：
/// 1 赞 / 2 取消赞 / 3 踩 / 4 取消踩），赞与踩互斥——踩上去会把赞顶掉，反过来也一样。
/// </summary>
public enum CommentVote
{
    /// <summary>点赞（digg_type=1）。</summary>
    Like,

    /// <summary>取消点赞（digg_type=2）。</summary>
    Unlike,

    /// <summary>点踩（digg_type=3）。</summary>
    Dislike,

    /// <summary>取消点踩（digg_type=4）。</summary>
    Undislike,
}

/// <summary>
/// 动作要报给接口的层级：一级评论传 1、二级回复传 3。官方那行是 <c>level: 1===b ? 1 : 3</c>——
/// 界面里回复组件的 level 标的是 2，进接口却换成 3。**按字面传 2 服务端照样回 status_code=0，但不动账**（2026-10-27 踩过）。
/// </summary>
public static class CommentVoteLevel
{
    /// <summary>一级评论那一层。</summary>
    public const int FirstLevel = 1;

    /// <summary>回复那一层（官方传 3）。</summary>
    public const int ReplyLevel = 3;
}

/// <summary>
/// 评论/回复旁边那枚身份标识（作者 / 作者赞过 / 互相关注）。服务端给两套字段：
/// <c>label_text</c>+<c>label_type</c>（作者=1、互相关注=8）与 <c>label_list[]</c>（作者赞过 type=20）。
/// <see cref="Text"/> 是官网文案，<see cref="Type"/> 是原始类型号（决定配色/语气）。
/// </summary>
public sealed record CommentBadge(string Text, int Type);

/// <summary>
/// 一条一级评论。<see cref="CreateTime"/> 是 unix 秒，相对时间由界面自己格式化（别在这儿拼字）。
/// <see cref="IpLabel"/> 是回包顶层的裸地区（如“黑龙江”），由界面拼在时间后面。
/// 带图或带表情包的评论正文可能**是空串**，所以判"这条有没有内容"不能只看 <see cref="Text"/>。
/// <see cref="Status"/> 是官方那条评论状态（1 正常）；分享门控照官方：<c>![5,1].includes(status)</c>
/// 之外的（如 5 已删）提示"此评论不支持分享"。报文没带时按 1。
/// </summary>
public sealed record CommentItem(
    string Id, string Author, string Text, int Digg, int CreateTime,
    string Avatar = "", int ReplyTotal = 0,
    IReadOnlyList<CommentImageItem>? Images = null, CommentStickerItem? Sticker = null,
    bool Liked = false, bool Buried = false, int Status = 1, string AuthorUid = "", string AuthorSecUid = "",
    IReadOnlyList<CommentMentionItem>? Mentions = null,
    IReadOnlyList<ReplyItem>? ReplyPreview = null, string IpLabel = "",
    CommentBadge? Badge = null, bool AuthorReplied = false);

/// <summary>
/// 一页评论。<see cref="Cursor"/> 是下一页要传回的游标；
/// <c>HasMore=false</c> 或游标没动就是到底了（两种都要认，服务端两种都发过）。
/// </summary>
public sealed record CommentPage(IReadOnlyList<CommentItem> Items, long Cursor, bool HasMore, int Total);

/// <summary>
/// 一条二级评论（回复）。与一级同形，另带 <see cref="ReplyToId"/>（在回复谁；空=直接回一级）与
/// <see cref="Level"/>。<see cref="IpLabel"/> 同二级回包的 <c>ip_label</c>，可能为空。
/// 接口回的是**按时间平铺的一整串**，三级也在里面，靠 reply_to 链在界面侧还原成树。
/// </summary>
public sealed record ReplyItem(
    string Id, string Author, string Text, int Digg, int CreateTime,
    string Avatar = "", string ReplyToId = "", int Level = 0,
    IReadOnlyList<CommentImageItem>? Images = null, CommentStickerItem? Sticker = null,
    bool Liked = false, bool Buried = false, int Status = 1, string AuthorUid = "", string AuthorSecUid = "",
    IReadOnlyList<CommentMentionItem>? Mentions = null, string IpLabel = "", CommentBadge? Badge = null);

/// <summary>
/// 评论要带的那张图——不是文件，是**直传完换回来的资源号**。
/// 网页版把 <c>uploadResult</c> 的 <c>Uri/ImageWidth/ImageHeight/ImageFormat</c> 四枚原样塞进
/// <c>comment/publish</c> 的 body（键名 image_uri_list / image_widths / image_heights / image_formats），
/// 所以这里也必须四枚齐带：<see cref="Uri"/> 是 ImageX 上的资源号（形如 <c>tos-cn-i-xxx/abc~tplv-yyy</c>，
/// 不是能直接打开的 URL），<see cref="Format"/> 是服务端认的格式名（jpeg/png/webp/gif）。
/// </summary>
public sealed record CommentDraftImage(string Uri, int Width, int Height, string Format);

/// <summary>一页回复。<see cref="Ok"/>=false 表示这一发没拿到正经内容（空体或网络失败），不等于"没有回复"。</summary>
public sealed record ReplyPage(IReadOnlyList<ReplyItem> Items, long Cursor, bool HasMore, int Total, bool Ok = true);

/// <summary>官方表情表里的一条：<see cref="Code"/> 就是正文里那个码（<c>[微笑]</c>），<see cref="ImageUrl"/> 是图。</summary>
public sealed record EmojiItem(string Code, string ImageUrl);
