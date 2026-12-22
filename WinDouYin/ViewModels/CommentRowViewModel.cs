using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinDouYin.Contracts;

namespace WinDouYin.ViewModels;

/// <summary>
/// 评论面板里的一行：头像 + 昵称 + 正文 + 尾注（"3小时前 · 黑龙江"）+ 二级回复。
/// 头像是 <c>user.avatar_thumb.url_list[0]</c>，直接 <see cref="BitmapImage"/> 取（签名链不带任何头）。
/// 用可写属性而不是 record 的位置参数（init-only）：XamlTypeInfo 生成器要给模板里的类型建 setter，init-only 会编译不过。
/// </summary>
public sealed partial class CommentRowViewModel : INotifyPropertyChanged
{
    private bool _expanded;
    private bool _expanding;
    private bool _moreLoading;
    private bool _hasMoreReplies;
    private string _expandLabel;
    private int _digg;
    private bool _liked;
    private bool _buried;
    private int _status = 1;
    private bool _pinned;
    private bool _mine;

    public CommentRowViewModel(string author, string text, string meta, string id = "", string avatarUrl = "", int replyTotal = 0,
        IReadOnlyList<CommentImageItem>? images = null, CommentStickerItem? sticker = null, int digg = 0, bool liked = false,
        bool buried = false, int status = 1, bool mine = false, string authorSecUid = "",
        string authorUid = "", IReadOnlyList<CommentMentionItem>? mentions = null,
        IReadOnlyList<string>? replyPreviewIds = null, CommentBadge? badge = null,
        bool authorReplied = false)
    {
        Id = id;
        Author = author;
        Text = text;
        Meta = meta;
        ReplyTotal = replyTotal;
        Avatar = AvatarFrom(avatarUrl);
        AuthorSecUid = authorSecUid;
        AuthorUid = authorUid;
        Mentions = mentions ?? [];
        ReplyPreviewIds = replyPreviewIds ?? [];
        Initials = author.Length > 0 ? author[..1] : "?";
        _expandLabel = replyTotal > 0 ? $"展开{replyTotal}条回复" : string.Empty;
        Images = CommentImageViewModel.From(images);
        Sticker = CommentStickerViewModel.From(sticker);
        _digg = digg;
        _liked = liked;
        _buried = buried;
        _status = status;
        _mine = mine;
        Badge = badge;
        AuthorReplied = authorReplied;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>身份标识（作者 / 作者赞过 / 互相关注）；服务端没给就是 null。</summary>
    public CommentBadge? Badge { get; }

    /// <summary>作者是否回复过这条一级评论（sort_tags.author_reply=1，官网据此把作者回复顶上来）。</summary>
    public bool AuthorReplied { get; }

    /// <summary>
    /// 徽章文案：服务端给了身份标识就用它；否则若作者回复过这条一级评论（sort_tags.author_reply=1），
    /// 显示程序自定的「作者回复」——官网不画这枚，但数据在，产品自己补（用户 2026-12-15 拍板）。
    /// </summary>
    public string BadgeText => Badge?.Text ?? (AuthorReplied ? "作者回复" : string.Empty);

    public Visibility BadgeVisibility =>
        Badge is null && !AuthorReplied ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>徽章配色档：服务端类型号；自定的「作者回复」用 2（次级色，与作者赞过同档）。</summary>
    public int BadgeType => Badge?.Type ?? (AuthorReplied ? 2 : -1);

    /// <summary>一级评论 cid（展开二级评论要用）。</summary>
    public string Id { get; }

    /// <summary>昵称（报文里没有就由铺行的一方填个默认）。</summary>
    public string Author { get; set; }

    /// <summary>正文，原样（含换行）。</summary>
    public string Text { get; set; }

    /// <summary>正文里的 @提及段（<c>text_extra</c> type=0）：渲染时把这几段画成可点的链接。</summary>
    public IReadOnlyList<CommentMentionItem> Mentions { get; }

    /// <summary>
    /// 回包 <c>reply_comment</c> 预览里带的回复 cid。@通知落在二级回复时，服务端把这一楼排到第一页
    /// 并在这里带上目标回复——置顶就靠它从回复 cid 反查所属的一级楼。
    /// </summary>
    public IReadOnlyList<string> ReplyPreviewIds { get; }

    /// <summary>尾注：相对时间，后面跟评论的 IP 属地（没有 IP 时只剩时间）。</summary>
    public string Meta { get; set; }

    /// <summary>没有头像时 PersonPicture 摆的字。</summary>
    public string Initials { get; }

    public ImageSource? Avatar { get; }

    /// <summary>评论作者的 sec_uid：只有「分享这条评论」用得上（105 正文里那格 <c>comment_secuid</c>），
    /// 界面不画它，拿不到就留空串，不影响任何一处显示。</summary>
    public string AuthorSecUid { get; }

    /// <summary>评论作者 uid：发 @ 提及时 <c>text_extra</c> 的 <c>user_id</c> 用它。</summary>
    public string AuthorUid { get; }

    /// <summary>图片评论的图（一张以上走方网格，见 <see cref="ImageGridVisibility"/>）。</summary>
    public List<CommentImageViewModel> Images { get; }

    /// <summary>表情包评论的那张图（没有就是 null）。</summary>
    public CommentStickerViewModel? Sticker { get; }

    /// <summary>单图评论：按原比例画，点开看原图。</summary>
    public Visibility SingleImageVisibility => Images.Count == 1 ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? SingleImageSource => Images.Count == 1 ? Images[0].Source : null;

    public double SingleImageWidth => Images.Count == 1 ? Images[0].DisplayWidth : 0;

    public double SingleImageHeight => Images.Count == 1 ? Images[0].DisplayHeight : 0;

    public string SingleImageUrl => Images.Count == 1 ? Images[0].Url : string.Empty;

    /// <summary>多图评论：3 列方网格（缩略），点开看原图。</summary>
    public Visibility ImageGridVisibility => Images.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility StickerVisibility => Sticker is not null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>正文要不要露：表情包评论服务端给的正文就是「[图片表情]」这枚占位，贴纸画出来就别再露这行字。</summary>
    public Visibility TextVisibility => Sticker is not null ? Visibility.Collapsed : Visibility.Visible;

    public ImageSource? StickerSource => Sticker?.Source;

    public double StickerWidth => Sticker?.DisplayWidth ?? 0;

    public double StickerHeight => Sticker?.DisplayHeight ?? 0;

    public string StickerUrl => Sticker?.Url ?? string.Empty;

    /// <summary>这条评论被置顶（分享卡详情里的来源评论）：列表移到最上面，卡头多一行“置顶”。</summary>
    public bool IsPinned => _pinned;

    public Visibility PinnedVisibility => _pinned ? Visibility.Visible : Visibility.Collapsed;

    internal void SetPinned(bool pinned)
    {
        if (_pinned == pinned)
        {
            return;
        }

        _pinned = pinned;
        Notify(nameof(IsPinned));
        Notify(nameof(PinnedVisibility));
    }

    /// <summary>这条评论的赞数（点赞按钮上那个数字）。</summary>
    public string LikeLabel => WinDouYin.CountText.Format(_digg);

    /// <summary>当前会话赞过没有（列表接口的 <c>user_digged</c>）：心形空心/实心由它定。</summary>
    public bool Liked => _liked;

    /// <summary>当前会话踩没踩过（<c>user_buried</c>）。与赞互斥——官方那发就是两个状态一起算的。</summary>
    public bool Buried => _buried;

    private bool _foldExpanded;

    /// <summary>折叠提示文案（一级评论与回复共用）。</summary>
    internal const string FoldText = "该评论已折叠 · 点击展开";

    /// <summary>踩过的评论整条折成一行提示；点过"展开"就临时放开，踩态不变。</summary>
    public bool IsFolded => _buried && !_foldExpanded;

    public Visibility FoldVisibility => IsFolded ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>头像、昵称、正文、尾注、回复区在折叠时一起隐藏，整张卡只剩提示那一行。</summary>
    public Visibility ContentVisibility => IsFolded ? Visibility.Collapsed : Visibility.Visible;

    public string FoldLabel => FoldText;

    /// <summary>点折叠提示：只放开这一条的显示，不动赞踩状态；再点一次踩会重新折上。</summary>
    public void ExpandFold()
    {
        if (!_buried || _foldExpanded)
        {
            return;
        }

        _foldExpanded = true;
        Notify(nameof(FoldVisibility));
        Notify(nameof(ContentVisibility));
    }

    /// <summary>官方评论状态（1 正常；分享门控照官方 <c>![5,1].includes(status)</c>）。报文没带时按 1。</summary>
    public int Status => _status;

    /// <summary>这条是不是当前登录号自己发的——官方也只给自己的评论挂"删除"，别人的删不了。</summary>
    public bool Mine => _mine;

    /// <summary>删除那颗钮：只在本人那条评论上露出来。</summary>
    public Visibility DeleteVisibility => _mine ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 赞/踩的本地镜像，逐字照官方调用点那三行：<c>userDigged</c>/<c>userBuried</c> 互斥地翻，
    /// 计数只跟赞走（踩不加数，把赞顶掉时才 -1）。写接口失败由调用方拿 <see cref="VoteState"/> 翻回去。
    /// </summary>
    public void ApplyVote(Contracts.CommentVote vote)
    {
        switch (vote)
        {
            case Contracts.CommentVote.Like:
                if (_liked)
                {
                    return;
                }

                _liked = true;
                _digg++;
                _buried = false;      // 踩着的再点赞：官方直接把 userBuried 顶成 false
                break;
            case Contracts.CommentVote.Unlike:
                if (!_liked)
                {
                    return;
                }

                _liked = false;
                _digg = Math.Max(0, _digg - 1);
                break;
            case Contracts.CommentVote.Dislike:
                if (_buried)
                {
                    return;
                }

                if (_liked)
                {
                    _liked = false;
                    _digg = Math.Max(0, _digg - 1);     // 官方：踩只会把挂着的赞顶掉，自己不加分
                }

                _buried = true;
                _foldExpanded = false;      // 每次点踩都重新折上（哪怕上次展开过）
                break;
            default:
                if (!_buried)
                {
                    return;
                }

                _buried = false;
                break;
        }

        Notify(nameof(Liked));
        Notify(nameof(Buried));
        Notify(nameof(FoldVisibility));
        Notify(nameof(ContentVisibility));
        Notify(nameof(LikeLabel));
    }

    /// <summary>发写之前的状态快照。</summary>
    public (bool Liked, bool Buried, int Digg) VoteState() => (_liked, _buried, _digg);

    /// <summary>写接口没成：把三个状态原样翻回去。</summary>
    public void RestoreVote((bool Liked, bool Buried, int Digg) state)
    {
        _liked = state.Liked;
        _buried = state.Buried;
        _digg = state.Digg;
        Notify(nameof(Liked));
        Notify(nameof(Buried));
        Notify(nameof(FoldVisibility));
        Notify(nameof(ContentVisibility));
        Notify(nameof(LikeLabel));
    }

    /// <summary>
    /// 点赞状态与计数一起改：点亮 +1、取消 -1（不低于 0）。
    /// 界面先乐观更新，写接口失败再原地翻回来。
    /// </summary>
    public void ApplyLike(bool liked) => ApplyVote(liked ? Contracts.CommentVote.Like : Contracts.CommentVote.Unlike);

    /// <summary>这条一级评论下面一共有多少条回复（报文里的 <c>reply_comment_total</c>）。</summary>
    public int ReplyTotal { get; private set; }

    /// <summary>本地追加一条回复（发成功后直接插到列表头）时同步总数与展开标签。</summary>
    public void IncrementReplyTotal()
    {
        ReplyTotal++;
        Notify(nameof(ExpandVisibility));
        if (!_expanded)
        {
            _expandLabel = $"展开{ReplyTotal}条回复";
            Notify(nameof(ExpandLabel));
        }
    }

    /// <summary>
    /// 删掉一条回复后对账：总数扣回去，**平铺缓存里那枚也一起摘掉**——不然整楼收起再展开时
    /// 会照 ReplyItems 重铺，把刚删掉的那条又铺回来（服务端已经没有了）。
    /// </summary>
    public void ForgetReply(string cid)
    {
        ReplyItems.RemoveAll(r => string.Equals(r.Id, cid, StringComparison.Ordinal));
        ReplyVoteState.Remove(cid);
        if (ReplyTotal > 0)
        {
            ReplyTotal--;
        }

        Notify(nameof(ExpandVisibility));
        if (!_expanded)
        {
            _expandLabel = ReplyTotal > 0 ? $"展开{ReplyTotal}条回复" : string.Empty;
            Notify(nameof(ExpandLabel));
        }
    }

    /// <summary>
    /// 官网在 <c>reply_comment</c> 非空时直接铺预览、不点「展开」（2026-12-14 探针实测）。
    /// 舞台铺行后调这枚，把预览灌进 <see cref="ReplyItems"/> 并置展开态；后续点开只补拉剩余页。
    /// </summary>
    internal void SeedPreview(IReadOnlyList<ReplyItem> preview)
    {
        if (preview.Count == 0 || ReplyItems.Count > 0)
        {
            return;
        }

        foreach (ReplyItem r in preview)
        {
            ReplyItems.Add(r);
        }

        _expanded = true;
        _expandLabel = "收起回复";
        Notify(nameof(ExpandLabel));
        Notify(nameof(RepliesVisibility));
    }

    /// <summary>展开后取回来的直接回复；更深的回复挂在各自的 <see cref="CommentReplyRowViewModel.Children"/> 里。</summary>
    public ObservableCollection<CommentReplyRowViewModel> Replies { get; } = [];

    /// <summary>原始回复（接口是平铺一串，三级也在里面；按 reply_to 链在代码里拼树后铺进 <see cref="Replies"/>）。</summary>
    internal List<ReplyItem> ReplyItems { get; } = [];

    /// <summary>已点开"展开回复"的那几条回复 cid（逐层展开；整楼收起再开时保留）。</summary>
    internal HashSet<string> ExpandedReplyIds { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 回复那两颗心/拇指的本地状态（cid → 赞态、踩态、当时赞数）：回复树每次重铺都会按原始
    /// <see cref="ReplyItem"/> 重建 VM，这里把用户点过的状态压上去，免得"展开/收起"一下又空了。
    /// 服务端读回（换视频重开面板）时以接口为准。
    /// </summary>
    internal Dictionary<string, (bool Liked, bool Buried, int Digg)> ReplyVoteState { get; } = new(StringComparer.Ordinal);

    /// <summary>回复列表的续页游标（接口回的是 offset）。</summary>
    public long ReplyCursor { get; set; }

    /// <summary>服务端回的回复总数（<c>total</c>，可能比一级的 reply_comment_total 多一枚）。</summary>
    public int ReplyServerTotal { get; set; }

    /// <summary>没有回复就不摆"展开"那颗按钮。</summary>
    public Visibility ExpandVisibility => ReplyTotal > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>只有真的展开了（且取到了东西）才摆回复列表。</summary>
    public Visibility RepliesVisibility => _expanded && Replies.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>展开着且服务端说还有下一页，才摆"加载更多回复"。</summary>
    public Visibility MoreRepliesVisibility => _expanded && _hasMoreReplies ? Visibility.Visible : Visibility.Collapsed;

    public string MoreRepliesLabel => _moreLoading
        ? "正在取更多回复…"
        : ReplyServerTotal > ReplyItems.Count ? $"加载更多回复（还有 {ReplyServerTotal - ReplyItems.Count} 条）" : "加载更多回复";

    public string ExpandLabel
    {
        get => _expandLabel;
        private set
        {
            _expandLabel = value;
            Notify(nameof(ExpandLabel));
        }
    }

    public bool IsExpanded => _expanded;

    /// <summary>点"展开"→ 正在取：返回 false 表示已经有一发在飞，别再来第二下。</summary>
    public bool BeginRepliesLoad()
    {
        if (_expanding)
        {
            return false;
        }

        _expanding = true;
        ExpandLabel = "正在加载";
        return true;
    }

    /// <summary>取到了：摆出列表，标签变"收起回复"。</summary>
    public void CompleteRepliesLoad()
    {
        _expanding = false;
        _expanded = true;
        ExpandLabel = "收起回复";
        Notify(nameof(IsExpanded));
        Notify(nameof(RepliesVisibility));
        Notify(nameof(MoreRepliesVisibility));
    }

    /// <summary>没取到（200 空体/失败）：保持收起，标签给重试提示——别把空当"没有回复"。</summary>
    public void FailRepliesLoad()
    {
        _expanding = false;
        _expanded = false;
        ExpandLabel = $"展开{ReplyTotal}条回复（没取到，再点一次）";
        Notify(nameof(IsExpanded));
        Notify(nameof(RepliesVisibility));
        Notify(nameof(MoreRepliesVisibility));
    }

    public void CollapseReplies()
    {
        _expanded = false;
        ExpandLabel = $"展开{ReplyTotal}条回复";
        Notify(nameof(IsExpanded));
        Notify(nameof(RepliesVisibility));
        Notify(nameof(MoreRepliesVisibility));
    }

    /// <summary>记下这一页的游标/还有没有下一页；<paramref name="loading"/> 只改"加载更多"那颗按钮的字。</summary>
    public void SetReplyPage(long cursor, bool hasMore, int total, bool loading)
    {
        ReplyCursor = cursor;
        _hasMoreReplies = hasMore;
        ReplyServerTotal = total;
        _moreLoading = loading;
        Notify(nameof(MoreRepliesVisibility));
        Notify(nameof(MoreRepliesLabel));
    }

    // 头像按 URL 共用一份 BitmapImage：回复树重铺/列表回收时不再重新下载+解码，
    // 否则展开收起会看到头像闪一下。上限 256 个（评论头像 100×100 量级，占用很小）。
    private const int AvatarCacheLimit = 256;
    private static readonly object AvatarGate = new();
    private static readonly Dictionary<string, ImageSource> AvatarCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> AvatarLru = new();

    internal static ImageSource? AvatarFrom(string url)
    {
        if (url.Length == 0)
        {
            return null;
        }

        lock (AvatarGate)
        {
            if (AvatarCache.TryGetValue(url, out ImageSource? cached))
            {
                LinkedListNode<string>? hit = AvatarLru.Find(url);
                if (hit is not null)
                {
                    AvatarLru.Remove(hit);
                    AvatarLru.AddFirst(hit);
                }

                return cached;
            }

            var bitmap = CommentImageViewModel.Decode(url, 36, 0);
            AvatarCache[url] = bitmap;
            AvatarLru.AddFirst(url);
            if (AvatarLru.Count > AvatarCacheLimit)
            {
                string oldest = AvatarLru.Last!.Value;
                AvatarLru.RemoveLast();
                AvatarCache.Remove(oldest);
            }

            return bitmap;
        }
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 回复节点：头像 + 昵称 + 正文 + 尾注 + 自己的"展开回复"；展开后的子回复放在 <see cref="Children"/>。
/// 界面把它画成一张圆角卡，父级的卡会把子级的卡包在里面；<see cref="ReplyToLabel"/> 是"回复 @某人"。
/// </summary>
[Microsoft.UI.Xaml.Data.Bindable]
public sealed partial class CommentReplyRowViewModel : INotifyPropertyChanged
{
    private int _digg;
    private bool _liked;
    private bool _buried;
    private int _status = 1;
    private readonly bool _mine;

    public CommentReplyRowViewModel(string author, string text, string meta, string id, CommentRowViewModel owner,
        string avatarUrl = "", string replyTo = "", bool hasChildren = false, bool isExpanded = false,
        Action<CommentReplyRowViewModel>? toggle = null, IReadOnlyList<CommentImageItem>? images = null,
        CommentStickerItem? sticker = null, Action<CommentReplyRowViewModel>? like = null, int digg = 0, bool liked = false,
        bool buried = false, Action<CommentReplyRowViewModel>? reply = null, Action<CommentReplyRowViewModel>? share = null,
        Action<CommentReplyRowViewModel>? bury = null, int status = 1,
        bool mine = false, Action<CommentReplyRowViewModel>? delete = null, string authorSecUid = "",
        string authorUid = "", IReadOnlyList<CommentMentionItem>? mentions = null, CommentBadge? badge = null)
    {
        Id = id;
        Owner = owner;
        Toggle = toggle;
        Like = like;
        Bury = bury;
        Reply = reply;
        Share = share;
        Delete = delete;
        Author = author;
        Text = text;
        Meta = meta;
        Avatar = CommentRowViewModel.AvatarFrom(avatarUrl);
        AuthorSecUid = authorSecUid;
        AuthorUid = authorUid;
        Mentions = mentions ?? [];
        Initials = author.Length > 0 ? author[..1] : "?";
        ReplyToLabel = replyTo;
        ReplyToVisibility = replyTo.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ExpandVisibility = hasChildren ? Visibility.Visible : Visibility.Collapsed;
        ExpandLabel = isExpanded ? "收起回复" : "展开回复";
        Images = CommentImageViewModel.From(images);
        Sticker = CommentStickerViewModel.From(sticker);
        _digg = digg;
        _liked = liked;
        _buried = buried;
        _status = status;
        _mine = mine;
        Badge = badge;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>身份标识（作者 / 互相关注）；服务端没给就是 null。</summary>
    public CommentBadge? Badge { get; }

    public string BadgeText => Badge?.Text ?? string.Empty;

    public Visibility BadgeVisibility => Badge is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>徽章配色档（服务端类型号；没有徽章 -1）。</summary>
    public int BadgeType => Badge?.Type ?? -1;

    /// <summary>这条回复的 cid（逐层展开时记状态用）。</summary>
    internal string Id { get; }

    /// <summary>所属一级评论（点开/收起时重铺整棵显示树）。</summary>
    internal CommentRowViewModel Owner { get; }

    /// <summary>点"展开回复"/"收起回复"——回到一级评论那边重铺整棵显示树。</summary>
    internal Action<CommentReplyRowViewModel>? Toggle { get; }

    /// <summary>点这颗心：宿主拿这条回复的 cid 去发评论点赞写请求。</summary>
    internal Action<CommentReplyRowViewModel>? Like { get; }

    /// <summary>点这颗倒拇指：宿主发 digg_type=3/4（踩与赞互斥，官方同一端点）。</summary>
    internal Action<CommentReplyRowViewModel>? Bury { get; }

    /// <summary>点"分享"：宿主开分享面板，把这条回复发成一张评论卡。</summary>
    internal Action<CommentReplyRowViewModel>? Share { get; }

    /// <summary>点"回复"：宿主切到"回复 @这条"的输入状态。</summary>
    internal Action<CommentReplyRowViewModel>? Reply { get; }

    /// <summary>点"删除"：宿主二次确认后发 comment/delete（只有本人这条才露这颗钮）。</summary>
    internal Action<CommentReplyRowViewModel>? Delete { get; }

    /// <summary>删除那颗钮：只在本人那条回复上露出来。</summary>
    public Visibility DeleteVisibility => _mine ? Visibility.Visible : Visibility.Collapsed;

    public string Author { get; set; }

    public string Text { get; set; }

    /// <summary>正文里的 @提及段（<c>text_extra</c> type=0）：渲染时把这几段画成可点的链接。</summary>
    public IReadOnlyList<CommentMentionItem> Mentions { get; }

    public string Meta { get; set; }

    public string Initials { get; }

    public ImageSource? Avatar { get; }

    /// <summary>与一级那条同一格用途：只有「分享这条回复」会把它带进 105 正文的 <c>comment_secuid</c>。</summary>
    public string AuthorSecUid { get; }

    /// <summary>回复作者 uid：发 @ 提及时 <c>text_extra</c> 的 <c>user_id</c> 用它。</summary>
    public string AuthorUid { get; }

    /// <summary>回复里的图片（一张以上走方网格）。</summary>
    public List<CommentImageViewModel> Images { get; }

    /// <summary>回复里的表情包（没有就是 null）。</summary>
    public CommentStickerViewModel? Sticker { get; }

    public Visibility SingleImageVisibility => Images.Count == 1 ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? SingleImageSource => Images.Count == 1 ? Images[0].Source : null;

    public double SingleImageWidth => Images.Count == 1 ? Images[0].DisplayWidth : 0;

    public double SingleImageHeight => Images.Count == 1 ? Images[0].DisplayHeight : 0;

    public string SingleImageUrl => Images.Count == 1 ? Images[0].Url : string.Empty;

    public Visibility ImageGridVisibility => Images.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility StickerVisibility => Sticker is not null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>正文要不要露：表情包评论服务端给的正文就是「[图片表情]」这枚占位，贴纸画出来就别再露这行字。</summary>
    public Visibility TextVisibility => Sticker is not null ? Visibility.Collapsed : Visibility.Visible;

    public ImageSource? StickerSource => Sticker?.Source;

    public double StickerWidth => Sticker?.DisplayWidth ?? 0;

    public double StickerHeight => Sticker?.DisplayHeight ?? 0;

    public string StickerUrl => Sticker?.Url ?? string.Empty;

    /// <summary>这条回复的赞数（点赞按钮上那个数字）。</summary>
    public string LikeLabel => WinDouYin.CountText.Format(_digg);

    /// <summary>当前会话赞过没有（<c>user_digged</c>）。</summary>
    public bool Liked => _liked;

    /// <summary>当前会话踩没踩过（<c>user_buried</c>）；与赞互斥。</summary>
    public bool Buried => _buried;

    private bool _foldExpanded;

    /// <summary>踩过的回复整条折成一行提示；点过"展开"就临时放开，踩态不变。</summary>
    public bool IsFolded => _buried && !_foldExpanded;

    public Visibility FoldVisibility => IsFolded ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ContentVisibility => IsFolded ? Visibility.Collapsed : Visibility.Visible;

    public string FoldLabel => CommentRowViewModel.FoldText;

    /// <summary>点折叠提示：只放开这一条的显示，不动赞踩状态。</summary>
    public void ExpandFold()
    {
        if (!_buried || _foldExpanded)
        {
            return;
        }

        _foldExpanded = true;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FoldVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ContentVisibility)));
    }

    /// <summary>官方评论状态（1 正常；分享门控照官方）。报文没带时按 1。</summary>
    public int Status => _status;

    /// <summary>当前显示用的赞数（重铺时写回本地状态）。</summary>
    internal int DiggValue => _digg;

    /// <summary>点赞状态与计数一起改（乐观更新/失败回滚都走这里）。</summary>
    public void ApplyLike(bool liked) => ApplyVote(liked ? Contracts.CommentVote.Like : Contracts.CommentVote.Unlike);

    /// <summary>赞/踩的本地镜像，与一级评论那套同一份算法（互斥翻状态、计数只跟赞走）。</summary>
    public void ApplyVote(Contracts.CommentVote vote)
    {
        switch (vote)
        {
            case Contracts.CommentVote.Like:
                if (_liked)
                {
                    return;
                }

                _liked = true;
                _digg++;
                _buried = false;
                break;
            case Contracts.CommentVote.Unlike:
                if (!_liked)
                {
                    return;
                }

                _liked = false;
                _digg = Math.Max(0, _digg - 1);
                break;
            case Contracts.CommentVote.Dislike:
                if (_buried)
                {
                    return;
                }

                if (_liked)
                {
                    _liked = false;
                    _digg = Math.Max(0, _digg - 1);
                }

                _buried = true;
                _foldExpanded = false;      // 每次点踩都重新折上（哪怕上次展开过）
                break;
            default:
                if (!_buried)
                {
                    return;
                }

                _buried = false;
                break;
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Liked)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Buried)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FoldVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ContentVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LikeLabel)));
    }

    /// <summary>发写之前的状态快照。</summary>
    internal (bool Liked, bool Buried, int Digg) VoteState() => (_liked, _buried, _digg);

    /// <summary>写接口没成：原样翻回去。</summary>
    internal void RestoreVote((bool Liked, bool Buried, int Digg) state)
    {
        _liked = state.Liked;
        _buried = state.Buried;
        _digg = state.Digg;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Liked)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Buried)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FoldVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ContentVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LikeLabel)));
    }

    /// <summary>展开后铺在父卡内部的子回复（只有点开了才有内容）。</summary>
    public ObservableCollection<CommentReplyRowViewModel> Children { get; } = [];

    /// <summary>"回复 @某人"（只有父回复在本页且正文里没自带 @ 时才填）。</summary>
    public string ReplyToLabel { get; }

    public Visibility ReplyToVisibility { get; }

    /// <summary>手里已经取到它的子回复，才摆"展开回复"。</summary>
    public Visibility ExpandVisibility { get; }

    public string ExpandLabel { get; private set; }

    /// <summary>
    /// 这一支的展开标签（“展开回复 / 收起回复”）。以前靠整棵树重铺来翻标签，
    /// 现在只改这一支的 Children，标签必须自己发通知，x:Bind 才跟得上。
    /// </summary>
    public void SetExpanded(bool expanded)
    {
        string label = expanded ? "收起回复" : "展开回复";
        if (string.Equals(ExpandLabel, label, StringComparison.Ordinal))
        {
            return;
        }

        ExpandLabel = label;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ExpandLabel)));
    }
}

/// <summary>评论输入框 @ 面板里的一枚候选：昵称、头像、身份，以及发送 <c>text_extra</c> 需要的两枚号。</summary>
[Microsoft.UI.Xaml.Data.Bindable]
public sealed partial class CommentMentionCandidate
{
    public CommentMentionCandidate(
        string name, string uid, string secUid, ImageSource? avatar, string meta)
    {
        Name = name;
        Uid = uid;
        SecUid = secUid;
        Avatar = avatar;
        Meta = meta;
    }

    public string Name { get; }

    public string Uid { get; }

    public string SecUid { get; }

    public ImageSource? Avatar { get; }

    public string Meta { get; }

    public string Initials => Name.Length > 0 ? Name[..1] : "?";
}

/// <summary>
/// 评论里的一张图片：面板画 <see cref="Source"/>（中等缩略，载入快），点开看 <see cref="Url"/>（原图）。
/// <see cref="DisplayWidth"/>/<see cref="DisplayHeight"/> 是按原图比例塞进 200×200 框后的尺寸——
/// 单图不裁剪，竖长截图也能整张看到（点击再放大）。
/// </summary>
[Microsoft.UI.Xaml.Data.Bindable]
public sealed class CommentImageViewModel
{
    private const double MaxSide = 200;

    private CommentImageViewModel(string url, string thumbUrl, int width, int height)
    {
        Url = url;
        (DisplayWidth, DisplayHeight) = Fit(width, height, MaxSide, MaxSide);
        (DecodedWidth, DecodedHeight) = DecodedSize(DisplayWidth, DisplayHeight, width, height);
        Source = thumbUrl.Length > 0 ? Decode(thumbUrl, DisplayWidth, width) : null;
        DecodedBytes = Source is null ? 0 : (long)DecodedWidth * DecodedHeight * 4;
    }

    /// <summary>
    /// 面板里最多画 200 逻辑像素：缩略图按 2 倍 DPI 封顶解码，不按原缩略尺寸整张解。
    /// 一条长截图的缩略就有几 MB 解码内存，评论列表在缓存页里留着时这块最占地方。
    /// </summary>
    internal static BitmapImage Decode(string url, double displayWidth, int sourceWidth)
    {
        var bitmap = new BitmapImage { DecodePixelWidth = DecodeWidth(displayWidth, sourceWidth) };
        bitmap.UriSource = new Uri(url);
        return bitmap;
    }

    /// <summary>解码宽度：显示宽 ×2 DPI，封顶原图宽（与 <see cref="Decode"/> 同一口径）。</summary>
    internal static int DecodeWidth(double displayWidth, int sourceWidth)
    {
        int wanted = Math.Max(1, (int)Math.Ceiling(displayWidth * 2));
        if (sourceWidth > 0)
        {
            wanted = Math.Min(wanted, sourceWidth);
        }

        return wanted;
    }

    /// <summary>
    /// 解码面尺寸：宽按 <see cref="DecodeWidth"/>，高按原图比例；原图宽高缺失时退回显示尺寸 ×2。
    /// 评论快照缓存按这张面的大小记账（BGRA 4B/px），不拿原图尺寸吓自己。
    /// </summary>
    internal static (int Width, int Height) DecodedSize(
        double displayWidth, double displayHeight, int sourceWidth, int sourceHeight)
    {
        int width = DecodeWidth(displayWidth, sourceWidth);
        int height = sourceWidth > 0 && sourceHeight > 0
            ? Math.Max(1, (int)Math.Ceiling((double)sourceHeight * width / sourceWidth))
            : Math.Max(1, (int)Math.Ceiling(displayHeight * 2));
        return (width, height);
    }

    /// <summary>解码面的像素宽（缓存记账用）。</summary>
    public int DecodedWidth { get; }

    /// <summary>解码面的像素高（缓存记账用）。</summary>
    public int DecodedHeight { get; }

    /// <summary>解码面大约占多少字节（BGRA 4B/px）。</summary>
    public long DecodedBytes { get; }

    /// <summary>原图地址（点开大图用）。</summary>
    public string Url { get; }

    public ImageSource? Source { get; }

    public double DisplayWidth { get; }

    public double DisplayHeight { get; }

    internal static List<CommentImageViewModel> From(IReadOnlyList<CommentImageItem>? images)
    {
        if (images is null || images.Count == 0)
        {
            return [];
        }

        List<CommentImageViewModel> list = new(images.Count);
        foreach (CommentImageItem img in images)
        {
            list.Add(new CommentImageViewModel(img.Url, img.ThumbUrl, img.Width, img.Height));
        }

        return list;
    }

    /// <summary>按比例塞进 maxW×maxH（不放大）；宽高缺失就按上限画，宁可大一点也别 0。</summary>
    internal static (double Width, double Height) Fit(int width, int height, double maxW, double maxH)
    {
        if (width <= 0 || height <= 0)
        {
            return (maxW, maxH);
        }

        double scale = Math.Min(maxW / width, maxH / height);
        return (Math.Round(width * scale), Math.Round(height * scale));
    }
}

/// <summary>
/// 评论里的表情包（<c>sticker</c>）：面板里按原比例画，最大 140×140（抖音表情包多为 140×69 / 240×240）。
/// 只取静图——WinUI 3 的 Image 不播 webp 动画，动图那档画出来也只有第一帧。
/// </summary>
public sealed class CommentStickerViewModel
{
    private const double MaxSide = 140;

    private CommentStickerViewModel(string url, int width, int height)
    {
        Url = url;
        (DisplayWidth, DisplayHeight) = CommentImageViewModel.Fit(width, height, MaxSide, MaxSide);
        (DecodedWidth, DecodedHeight) = CommentImageViewModel.DecodedSize(DisplayWidth, DisplayHeight, width, height);
        DecodedBytes = (long)DecodedWidth * DecodedHeight * 4;
        Source = CommentImageViewModel.Decode(url, DisplayWidth, width);
    }

    /// <summary>解码面的像素宽（缓存记账用）。</summary>
    public int DecodedWidth { get; }

    /// <summary>解码面的像素高（缓存记账用）。</summary>
    public int DecodedHeight { get; }

    /// <summary>解码面大约占多少字节（BGRA 4B/px）。</summary>
    public long DecodedBytes { get; }

    public string Url { get; }

    public ImageSource? Source { get; }

    public double DisplayWidth { get; }

    public double DisplayHeight { get; }

    internal static CommentStickerViewModel? From(CommentStickerItem? sticker) =>
        sticker is null ? null : new CommentStickerViewModel(sticker.Url, sticker.Width, sticker.Height);
}

