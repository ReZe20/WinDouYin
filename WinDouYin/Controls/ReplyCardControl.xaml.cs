
using WinDouYin.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using WinDouYin.ViewModels;

namespace WinDouYin.Controls;

public sealed partial class ReplyCardControl : UserControl
{
    public ReplyCardControl()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            Bindings.Update();
            if (IsLoaded)
            {
                SyncChildrenHost();
            }
        };
        Loaded += OnCardLoaded;
    }

    /// <summary>模板里的数据行。x:Bind 走它，避免每张回复卡二十多条反射绑定。</summary>
    public CommentReplyRowViewModel? Row => DataContext as CommentReplyRowViewModel;

    /// <summary>点了卡里的图片/表情包：把原图地址抛给宿主（评论面板那边负责弹大图）。</summary>
    public event EventHandler<string>? ImageTapped;

    /// <summary>点了头像或昵称：把这一行的 VM 抛给宿主（宿主拿它的 sec_uid 去开主页）。
    /// 与 <see cref="ImageTapped"/> 同一套：卡片自己不认识 Frame，只负责把"谁被点了"传出去。</summary>
    public event EventHandler<CommentReplyRowViewModel>? AuthorTapped;

    /// <summary>点了正文里的 @提及：把被提及人的 sec_uid / 昵称抛给宿主（子卡逐层往上传）。</summary>
    public event EventHandler<MentionTappedEventArgs>? MentionTapped;

    /// <summary>指针进了头像/昵称：宿主拿它排"停够时间才弹"的那张资料卡（卡片锚在整张一级评论卡上，这枚元素只定纵向位置）。</summary>
    public event EventHandler<AuthorHoverEventArgs>? AuthorPointerEntered;

    /// <summary>指针离开头像/昵称：宿主起收卡表（移进卡片本身不算离开，那一段由卡片自己报）。</summary>
    public event EventHandler<AuthorHoverEventArgs>? AuthorPointerExited;

    /// <summary>点了"分享"：把这张卡与它所在元素一起抛给宿主（分享浮层要锚在按钮边上）。</summary>
    public event EventHandler<CommentReplyRowViewModel>? ShareTapped;

    private void OnAuthorClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CommentReplyRowViewModel reply)
        {
            AuthorTapped?.Invoke(this, reply);
        }
    }

    /// <summary>正文块挂上"点 @提及"的回调：链接是 EmojiText 在建行内元素时造的，只有这里拿得到正文块。</summary>
    private void OnTextLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is RichTextBlock block)
        {
            EmojiText.SetMentionTapped(block, (secUid, nickname) =>
                MentionTapped?.Invoke(this, new MentionTappedEventArgs(secUid, nickname)));
        }
    }

    /// <summary>指针进/出头像或昵称：连同"悬停的是哪一枚元素"一起抛给宿主，宿主那边只管起停悬停表。</summary>
    private void OnAuthorPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CommentReplyRowViewModel reply } anchor)
        {
            AuthorPointerEntered?.Invoke(this, new AuthorHoverEventArgs(reply, anchor));
        }
    }

    private void OnAuthorPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CommentReplyRowViewModel reply } anchor)
        {
            AuthorPointerExited?.Invoke(this, new AuthorHoverEventArgs(reply, anchor));
        }
    }

    /// <summary>点折叠提示：放开这条回复的全文，赞踩状态不动。</summary>
    private void OnFoldClick(object sender, RoutedEventArgs e) => Row?.ExpandFold();

    private bool _toggling;
    private CommentReplyRowViewModel? _syncedRow;

    /// <summary>
    /// 展开/收起这一支子回复：只增删这一支的 Children，卡片本身不重铺。
    /// 收起先让 ChildrenHost 播完高度动画再摘子 VM；展开先补子 VM，等一拍布局后再量高播动画。
    /// </summary>
    private async void OnExpandClick(object sender, RoutedEventArgs e)
    {
        if (_toggling || (sender as FrameworkElement)?.DataContext is not CommentReplyRowViewModel reply)
        {
            return;
        }

        _toggling = true;
        try
        {
            if (reply.Children.Count > 0)
            {
                await ChildrenHost.CollapseAsync();
                if (!IsLoaded)
                {
                    return;   // 收动画期间这张卡被拆了（换条/整楼收起）：不要再动
                }

                reply.Toggle?.Invoke(reply);   // 只摘这一支的子 VM，卡片本身不重铺
            }
            else
            {
                reply.Toggle?.Invoke(reply);   // 只补这一支的子 VM
                if (reply.Children.Count > 0)
                {
                    // 等这一拍布局把子卡铺出来再量高度，否则展开宿主会量到 0
                    DispatcherQueue.TryEnqueue(() => ChildrenHost.Expand());
                }
            }
        }
        finally
        {
            _toggling = false;
        }
    }

    /// <summary>卡片进树时按账面摆子回复块：有子就摆开、没有就收起，不在这里做动画。</summary>
    private void OnCardLoaded(object sender, RoutedEventArgs e) => SyncChildrenHost();

    /// <summary>按当前行摆子回复块；同一行只认第一次（Loaded 与 DataContextChanged 谁先到都行）。</summary>
    private void SyncChildrenHost()
    {
        if (Row is not { } row || ReferenceEquals(row, _syncedRow))
        {
            return;
        }

        _syncedRow = row;
        if (row.Children.Count == 0)
        {
            ChildrenHost.SnapCollapsed();
        }
        else
        {
            ChildrenHost.SnapExpanded();
        }
    }

    private void OnImageClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string url } && url.Length > 0)
        {
            ImageTapped?.Invoke(this, url);
        }
    }

    /// <summary>点这颗心：回复卡的 VM 自带回调（宿主负责发写请求），卡片不碰网络。</summary>
    private void OnLikeClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CommentReplyRowViewModel reply)
        {
            reply.Like?.Invoke(reply);
        }
    }

    /// <summary>点"回复"：把这条回复的 VM 抛给宿主，宿主切到"回复 @这条"的输入状态。</summary>
    private void OnReplyClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CommentReplyRowViewModel reply)
        {
            reply.Reply?.Invoke(reply);
        }
    }

    /// <summary>点这颗倒拇指：回复卡的 VM 自带回调（宿主发 digg_type=3/4），卡片不碰网络。</summary>
    private void OnBuryClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CommentReplyRowViewModel reply)
        {
            reply.Bury?.Invoke(reply);
        }
    }

    /// <summary>点"分享"：整张卡抛给宿主开分享面板（评论卡只发应用内会话）。</summary>
    private void OnShareClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CommentReplyRowViewModel reply)
        {
            ShareTapped?.Invoke(this, reply);
        }
    }

    /// <summary>点"删除"：VM 自带回调（宿主二次确认后发 comment/delete），卡片不碰网络。</summary>
    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CommentReplyRowViewModel reply)
        {
            reply.Delete?.Invoke(reply);
        }
    }

    /// <summary>子回复卡里的图：逐层往上传（子卡不会自己冒到宿主控件）。</summary>
    private void OnChildImageTapped(object? sender, string url) => ImageTapped?.Invoke(this, url);

    /// <summary>子回复卡上的头像/昵称：同样逐层往上传，宿主只看"点了谁"。</summary>
    private void OnChildAuthorTapped(object? sender, CommentReplyRowViewModel reply) => AuthorTapped?.Invoke(this, reply);

    /// <summary>子卡（含更深几层）的悬停：锚点原样带上——弹的卡片要贴着真正被悬停的那枚头像/昵称。</summary>
    private void OnChildAuthorPointerEntered(object? sender, AuthorHoverEventArgs e) =>
        AuthorPointerEntered?.Invoke(this, e);

    private void OnChildAuthorPointerExited(object? sender, AuthorHoverEventArgs e) =>
        AuthorPointerExited?.Invoke(this, e);

    /// <summary>子回复卡上的"分享"：锚点换成子卡自己（浮层贴着点的那张卡弹）。</summary>
    private void OnChildShareTapped(object? sender, CommentReplyRowViewModel reply) =>
        ShareTapped?.Invoke(sender as ReplyCardControl ?? this, reply);

    /// <summary>子回复卡里的 @提及：逐层往上传，最后由宿主开主页。</summary>
    private void OnChildMentionTapped(object? sender, MentionTappedEventArgs e) => MentionTapped?.Invoke(this, e);

    /// <summary>被点的那段 @提及：sec_uid 去开主页，昵称是正文里 @ 后面那截。</summary>
    public sealed class MentionTappedEventArgs(string secUid, string nickname) : EventArgs
    {
        public string SecUid { get; } = secUid;

        public string Nickname { get; } = nickname;
    }

    /// <summary>指针进出卡里的头像/昵称：行 + 真正悬停的那枚元素（宿主的资料卡按它定纵向位置）。</summary>
    public sealed class AuthorHoverEventArgs(CommentReplyRowViewModel row, FrameworkElement anchor) : EventArgs
    {
        public CommentReplyRowViewModel Row { get; } = row;

        public FrameworkElement Anchor { get; } = anchor;
    }
}
