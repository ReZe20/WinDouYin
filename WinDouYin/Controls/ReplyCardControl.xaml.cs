
using WinDouYin.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.ViewModels;

namespace WinDouYin.Controls;

public sealed partial class ReplyCardControl : UserControl
{
    public ReplyCardControl()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Bindings.Update();
    }

    /// <summary>模板里的数据行。x:Bind 走它，避免每张回复卡二十多条反射绑定。</summary>
    public CommentReplyRowViewModel? Row => DataContext as CommentReplyRowViewModel;

    /// <summary>点了卡里的图片/表情包：把原图地址抛给宿主（评论面板那边负责弹大图）。</summary>
    public event EventHandler<string>? ImageTapped;

    /// <summary>点了"分享"：把这张卡与它所在元素一起抛给宿主（分享浮层要锚在按钮边上）。</summary>
    public event EventHandler<CommentReplyRowViewModel>? ShareTapped;

    private void OnExpandClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CommentReplyRowViewModel reply)
        {
            reply.Toggle?.Invoke(reply);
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

    /// <summary>子回复卡上的"分享"：锚点换成子卡自己（浮层贴着点的那张卡弹）。</summary>
    private void OnChildShareTapped(object? sender, CommentReplyRowViewModel reply) =>
        ShareTapped?.Invoke(sender as ReplyCardControl ?? this, reply);
}
