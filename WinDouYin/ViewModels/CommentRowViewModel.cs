using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinDouYin.Native;

namespace WinDouYin.ViewModels;

/// <summary>
/// 评论面板里的一行：头像 + 昵称 + 正文 + 尾注（"赞 1.2w · 3小时前"）+ 二级回复。
/// 头像是 <c>user.avatar_thumb.url_list[0]</c>，直接 <see cref="BitmapImage"/> 取（签名链不带任何头）。
/// 用可写属性而不是 record 的位置参数（init-only）：XamlTypeInfo 生成器要给模板里的类型建 setter，init-only 会编译不过。
/// </summary>
public sealed class CommentRowViewModel : INotifyPropertyChanged
{
    private bool _expanded;
    private bool _expanding;
    private bool _moreLoading;
    private bool _hasMoreReplies;
    private string _expandLabel;

    public CommentRowViewModel(string author, string text, string meta, string id = "", string avatarUrl = "", int replyTotal = 0)
    {
        Id = id;
        Author = author;
        Text = text;
        Meta = meta;
        ReplyTotal = replyTotal;
        Avatar = AvatarFrom(avatarUrl);
        Initials = author.Length > 0 ? author[..1] : "?";
        _expandLabel = replyTotal > 0 ? $"展开{replyTotal}条回复" : string.Empty;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>一级评论 cid（展开二级评论要用）。</summary>
    public string Id { get; }

    /// <summary>昵称（报文里没有就由铺行的一方填个默认）。</summary>
    public string Author { get; set; }

    /// <summary>正文，原样（含换行）。</summary>
    public string Text { get; set; }

    /// <summary>尾注（点赞数与相对时间；没有赞时就只剩时间）。</summary>
    public string Meta { get; set; }

    /// <summary>没有头像时 PersonPicture 摆的字。</summary>
    public string Initials { get; }

    public ImageSource? Avatar { get; }

    /// <summary>这条一级评论下面一共有多少条回复（报文里的 <c>reply_comment_total</c>）。</summary>
    public int ReplyTotal { get; }

    /// <summary>展开后取回来的直接回复；更深的回复挂在各自的 <see cref="CommentReplyRowViewModel.Children"/> 里。</summary>
    public ObservableCollection<CommentReplyRowViewModel> Replies { get; } = [];

    /// <summary>原始回复（接口是平铺一串，三级也在里面；按 reply_to 链在代码里拼树后铺进 <see cref="Replies"/>）。</summary>
    internal List<NativeReply> ReplyItems { get; } = [];

    /// <summary>已点开"展开回复"的那几条回复 cid（逐层展开；整楼收起再开时保留）。</summary>
    internal HashSet<string> ExpandedReplyIds { get; } = new(StringComparer.Ordinal);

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
        ExpandLabel = "正在取回复…";
        return true;
    }

    /// <summary>取到了：摆出列表，标签变"收起回复"。</summary>
    public void CompleteRepliesLoad()
    {
        _expanding = false;
        _expanded = true;
        ExpandLabel = "收起回复";
        Notify(nameof(RepliesVisibility));
        Notify(nameof(MoreRepliesVisibility));
    }

    /// <summary>没取到（200 空体/失败）：保持收起，标签给重试提示——别把空当"没有回复"。</summary>
    public void FailRepliesLoad()
    {
        _expanding = false;
        _expanded = false;
        ExpandLabel = $"展开{ReplyTotal}条回复（没取到，再点一次）";
        Notify(nameof(RepliesVisibility));
        Notify(nameof(MoreRepliesVisibility));
    }

    public void CollapseReplies()
    {
        _expanded = false;
        ExpandLabel = $"展开{ReplyTotal}条回复";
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

    internal static ImageSource? AvatarFrom(string url) =>
        url.Length > 0 ? new BitmapImage(new Uri(url)) : null;

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 回复节点：头像 + 昵称 + 正文 + 尾注 + 自己的"展开回复"；展开后的子回复放在 <see cref="Children"/>。
/// 界面把它画成一张圆角卡，父级的卡会把子级的卡包在里面；<see cref="ReplyToLabel"/> 是"回复 @某人"。
/// </summary>
public sealed class CommentReplyRowViewModel
{
    public CommentReplyRowViewModel(string author, string text, string meta, string id, CommentRowViewModel owner,
        string avatarUrl = "", string replyTo = "", bool hasChildren = false, bool isExpanded = false,
        Action<CommentReplyRowViewModel>? toggle = null)
    {
        Id = id;
        Owner = owner;
        Toggle = toggle;
        Author = author;
        Text = text;
        Meta = meta;
        Avatar = CommentRowViewModel.AvatarFrom(avatarUrl);
        Initials = author.Length > 0 ? author[..1] : "?";
        ReplyToLabel = replyTo;
        ReplyToVisibility = replyTo.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ExpandVisibility = hasChildren ? Visibility.Visible : Visibility.Collapsed;
        ExpandLabel = isExpanded ? "收起回复" : "展开回复";
    }

    /// <summary>这条回复的 cid（逐层展开时记状态用）。</summary>
    internal string Id { get; }

    /// <summary>所属一级评论（点开/收起时重铺整棵显示树）。</summary>
    internal CommentRowViewModel Owner { get; }

    /// <summary>点"展开回复"/"收起回复"——回到一级评论那边重铺整棵显示树。</summary>
    internal Action<CommentReplyRowViewModel>? Toggle { get; }

    public string Author { get; set; }

    public string Text { get; set; }

    public string Meta { get; set; }

    public string Initials { get; }

    public ImageSource? Avatar { get; }

    /// <summary>展开后铺在父卡内部的子回复（只有点开了才有内容）。</summary>
    public ObservableCollection<CommentReplyRowViewModel> Children { get; } = [];

    /// <summary>"回复 @某人"（只有父回复在本页且正文里没自带 @ 时才填）。</summary>
    public string ReplyToLabel { get; }

    public Visibility ReplyToVisibility { get; }

    /// <summary>手里已经取到它的子回复，才摆"展开回复"。</summary>
    public Visibility ExpandVisibility { get; }

    public string ExpandLabel { get; }
}

