using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using SkiaSharp.Views.Windows;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using WinDouYin.Memory;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinDouYin.Contracts;
using WinDouYin.Service;
using WinRT.Interop;

namespace WinDouYin.Controls;

public sealed partial class MfStageControl
{
    /// <summary>
    /// 接口把回复按时间平铺成一串（三级/更深也在里面），这里按 <c>reply_to_reply_id</c> 还原成树：
    /// 直接回复进一级评论的 <see cref="ViewModels.CommentRowViewModel.Replies"/>，
    /// 已展开的回复把子回复放进自己的 <see cref="ViewModels.CommentReplyRowViewModel.Children"/>，
    /// 界面据此把子卡嵌进父卡。父不在已取回的页里（被翻页截断）→ 当作这一层的根；成环的脏数据靠 visited 兜底。
    /// 只在首次取回/加载更多/置顶重铺时走整棵；单支展开收起走 <see cref="FillReplyChildren"/>。
    /// </summary>
    private void FillReplyRows(ViewModels.CommentRowViewModel row)
    {
        row.Replies.Clear();
        var byId = new Dictionary<string, ReplyItem>(StringComparer.Ordinal);
        foreach (ReplyItem r in row.ReplyItems)
        {
            if (r.Id.Length > 0)
            {
                byId[r.Id] = r;
            }
        }

        var children = new Dictionary<string, List<ReplyItem>>(StringComparer.Ordinal);
        var roots = new List<ReplyItem>();
        foreach (ReplyItem r in row.ReplyItems)
        {
            if (r.ReplyToId.Length > 0 && !string.Equals(r.ReplyToId, r.Id, StringComparison.Ordinal) && byId.ContainsKey(r.ReplyToId))
            {
                if (!children.TryGetValue(r.ReplyToId, out List<ReplyItem>? kids))
                {
                    children[r.ReplyToId] = kids = [];
                }

                kids.Add(r);
            }
            else
            {
                roots.Add(r);
            }
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        void Walk(ReplyItem r, ObservableCollection<ViewModels.CommentReplyRowViewModel>? target)
        {
            if (!visited.Add(r.Id))
            {
                return;
            }

            if (target is null)
            {
                // 父级折叠着：整棵子树只标"已到达"，别让末尾补漏循环把它们当根铺出来
                if (children.TryGetValue(r.Id, out List<ReplyItem>? hidden))
                {
                    foreach (ReplyItem k in hidden)
                    {
                        Walk(k, null);
                    }
                }

                return;
            }

            bool hasChildren = children.TryGetValue(r.Id, out List<ReplyItem>? kids) && kids.Count > 0;
            bool expanded = hasChildren && row.ExpandedReplyIds.Contains(r.Id);
            var vm = CreateReplyRowVm(row, r, hasChildren, expanded, byId);
            target.Add(vm);

            if (hasChildren)
            {
                foreach (ReplyItem k in kids!)
                {
                    Walk(k, expanded ? vm.Children : null);
                }
            }
        }

        foreach (ReplyItem r in roots)
        {
            Walk(r, row.Replies);
        }

        foreach (ReplyItem r in row.ReplyItems)
        {
            Walk(r, row.Replies);   // 成环/父缺失的漏网项：至少铺成根（visited 防重）
        }
    }

    /// <summary>
    /// 只铺/清某一支的子回复。展开收起不再重铺整棵树：整树重铺会把所有回复卡（连同头像）
    /// 重新建一遍，既费布局又看得见头像闪一下。
    /// </summary>
    private void FillReplyChildren(ViewModels.CommentRowViewModel row, ViewModels.CommentReplyRowViewModel parent)
    {
        parent.Children.Clear();

        var byId = new Dictionary<string, ReplyItem>(StringComparer.Ordinal);
        foreach (ReplyItem r in row.ReplyItems)
        {
            if (r.Id.Length > 0)
            {
                byId[r.Id] = r;
            }
        }

        var children = new Dictionary<string, List<ReplyItem>>(StringComparer.Ordinal);
        foreach (ReplyItem r in row.ReplyItems)
        {
            if (r.ReplyToId.Length == 0 || string.Equals(r.ReplyToId, r.Id, StringComparison.Ordinal)
                || !byId.ContainsKey(r.ReplyToId))
            {
                continue;
            }

            if (!children.TryGetValue(r.ReplyToId, out List<ReplyItem>? kids))
            {
                children[r.ReplyToId] = kids = [];
            }

            kids.Add(r);
        }

        var visited = new HashSet<string>(StringComparer.Ordinal) { parent.Id };
        void Walk(ReplyItem r, ObservableCollection<ViewModels.CommentReplyRowViewModel> target)
        {
            if (!visited.Add(r.Id))
            {
                return;
            }

            bool hasChildren = children.TryGetValue(r.Id, out List<ReplyItem>? kids) && kids.Count > 0;
            bool expanded = hasChildren && row.ExpandedReplyIds.Contains(r.Id);
            var vm = CreateReplyRowVm(row, r, hasChildren, expanded, byId);
            target.Add(vm);

            if (hasChildren && expanded)
            {
                foreach (ReplyItem k in kids!)
                {
                    Walk(k, vm.Children);
                }
            }
        }

        if (children.TryGetValue(parent.Id, out List<ReplyItem>? direct))
        {
            foreach (ReplyItem r in direct)
            {
                Walk(r, parent.Children);
            }
        }
    }

    /// <summary>把一条原始回复变成界面行（赞踩状态、回复对象、图片/表情、文本提及都在这一处收口）。</summary>
    private ViewModels.CommentReplyRowViewModel CreateReplyRowVm(
        ViewModels.CommentRowViewModel row,
        ReplyItem r,
        bool hasChildren,
        bool expanded,
        IReadOnlyDictionary<string, ReplyItem> byId)
    {
        string replyTo = string.Empty;
        if (r.ReplyToId.Length > 0 && !string.Equals(r.ReplyToId, r.Id, StringComparison.Ordinal)
            && byId.TryGetValue(r.ReplyToId, out ReplyItem? parent) && parent.Author.Length > 0
            && !r.Text.Contains("@" + parent.Author, StringComparison.Ordinal))
        {
            replyTo = "回复 @" + parent.Author;
        }

        // 重铺前先看本地点过的状态（赞过的回复不能因为展开/收起又变回空心；踩同理）
        bool likedState = r.Liked;
        bool buriedState = r.Buried;
        int diggState = r.Digg;
        if (row.ReplyVoteState.TryGetValue(r.Id, out (bool Liked, bool Buried, int Digg) saved))
        {
            likedState = saved.Liked;
            buriedState = saved.Buried;
            diggState = saved.Digg;
        }
        else if (CommentVoteStore.TryGet(
            Douyin.Feed.MyUid, ItemId ?? string.Empty, r.Id, out CommentVoteRecord localReply))
        {
            // 本会话没点过，但那本跨刷新的本机账记着：服务端不记这族动作，只能信自己
            (likedState, buriedState, diggState) = (localReply.Liked, localReply.Buried, localReply.Digg);
        }

        return new ViewModels.CommentReplyRowViewModel(
            r.Author.Length > 0 ? r.Author : "抖音用户",
            r.Text,
            CommentMeta(r.CreateTime, r.IpLabel),
            r.Id,
            row,
            r.Avatar,
            replyTo,
            hasChildren,
            expanded,
            ToggleReplyRow,
            r.Images,
            r.Sticker,
            LikeReplyRow,
            diggState,
            likedState,
            buriedState,
            ReplyToRow,
            null,
            BuryReplyRow,
            r.Status,
            mine: CommentIsMine(r.AuthorUid),
            badge: r.Badge is null ? null : new CommentBadge(r.Badge.Text, r.Badge.Type),
            delete: DeleteReplyRow,
            authorSecUid: r.AuthorSecUid,
            authorUid: r.AuthorUid,
            mentions: r.Mentions);
    }

    /// <summary>
    /// 回复卡上的"展开回复"/"收起回复"：只动这一支的 Children，不重铺整棵树。
    /// 收起时卡片已经先播完高度动画，这里只把子 VM 摘掉；展开时补上子 VM，卡片自己接着做展开动画。
    /// </summary>
    private void ToggleReplyRow(ViewModels.CommentReplyRowViewModel reply)
    {
        if (_tornDown)
        {
            return;
        }

        ViewModels.CommentRowViewModel row = reply.Owner;
        if (row.ExpandedReplyIds.Remove(reply.Id))
        {
            reply.Children.Clear();
            reply.SetExpanded(false);
            return;
        }

        row.ExpandedReplyIds.Add(reply.Id);
        FillReplyChildren(row, reply);
        reply.SetExpanded(reply.Children.Count > 0);
    }

    /// <summary>
    /// "加载更多回复"：顺着回复游标续一页（20 条），追加进 <see cref="ViewModels.CommentRowViewModel.ReplyItems"/> 后整棵树重铺。
    /// 游标没往前走就当作到底，别让按钮无限点。
    /// </summary>
    private async void OnMoreRepliesClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown || (sender as FrameworkElement)?.DataContext is not ViewModels.CommentRowViewModel row || !row.IsExpanded)
        {
            return;
        }

        string id = ItemId ?? string.Empty;
        if (id.Length == 0 || row.Id.Length == 0 || !_replyMoreLoading.Add(row.Id))
        {
            return;
        }

        long asked = row.ReplyCursor;
        row.SetReplyPage(asked, true, row.ReplyServerTotal, loading: true);
        try
        {
            ReplyPage page = await Task.Run(
                () => Douyin.Feed.CommentRepliesAsync(id, row.Id, asked, 20, CancellationToken.None));
            if (_tornDown || !CommentRows.Contains(row))
            {
                return;
            }

            HashSet<string> known = row.ReplyItems.Select(static r => r.Id).ToHashSet(StringComparer.Ordinal);
            int added = 0;
            foreach (ReplyItem reply in page.Items)
            {
                if (reply.Id.Length > 0 && known.Add(reply.Id))
                {
                    row.ReplyItems.Add(reply);
                    added++;
                }
            }

            FillReplyRows(row);

            // 追加回复时 IsExpanded 一直是 true，绑定不会触发 Expand；手动让宿主按新内容高度做一次揭幕。
            ExpandCollapseHost.AnimateGrowthFor(row);

            bool advanced = page.Cursor > asked;
            bool keepMore = !page.Ok || (page.HasMore && added > 0 && advanced);
            row.SetReplyPage(advanced ? page.Cursor : asked, keepMore, page.Total, loading: false);
            if (added == 0)
            {
                Toast(page.Ok ? "没有更多回复了" : "没取到更多回复，再点一次试试");
            }
        }
        catch (Exception ex)
        {
            row.SetReplyPage(asked, true, row.ReplyServerTotal, loading: false);
            MfLog.Write("app: 取更多回复出错 " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            _replyMoreLoading.Remove(row.Id);
        }
    }

    /// <summary>点了一级评论的"回复"：把输入框切到"回复 @作者"，发送时带 reply_id。</summary>
    private void OnCommentReplyClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown || (sender as FrameworkElement)?.DataContext is not ViewModels.CommentRowViewModel row)
        {
            return;
        }

        if (row.Id.Length == 0)
        {
            Toast("这条评论还没拿到 id，回复不了");
            return;
        }

        _replyRootRow = row;
        _replyToReply = null;
        _replyToName = row.Author;
        _replyToText = ReplyPreviewOf(row.Text, row.Images.Count > 0, row.Sticker is not null);
        UpdateReplyHint();
        CommentInput.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
    }

    /// <summary>点了回复卡的"回复"：输入框切到"回复 @这条回复的作者"，发送时 reply_id=楼根 + reply_to_reply_id=这条。</summary>
    private void ReplyToRow(ViewModels.CommentReplyRowViewModel reply)
    {
        if (_tornDown)
        {
            return;
        }

        if (reply.Id.Length == 0)
        {
            Toast("这条回复还没拿到 id，回复不了");
            return;
        }

        _replyRootRow = reply.Owner;
        _replyToReply = reply;
        _replyToName = reply.Author;
        _replyToText = ReplyPreviewOf(reply.Text, reply.Images.Count > 0, reply.Sticker is not null);
        UpdateReplyHint();
        CommentInput.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
    }

    /// <summary>取消回复，回到发一级评论。</summary>
    private void OnCancelReplyClick(object sender, RoutedEventArgs e) => ClearReplyTarget();

    private void ClearReplyTarget()
    {
        _replyRootRow = null;
        _replyToReply = null;
        _replyToName = string.Empty;
        _replyToText = string.Empty;
        UpdateReplyHint();
    }

    private void UpdateReplyHint()
    {
        bool hasTarget = _replyRootRow is not null;
        CommentReplyToPanel.Visibility = hasTarget ? Visibility.Visible : Visibility.Collapsed;
        CommentReplyToName.Text = hasTarget ? $"回复 @{_replyToName}" : string.Empty;
        CommentReplyToText.Text = hasTarget ? _replyToText : string.Empty;
        CommentInput.PlaceholderText = hasTarget ? $"回复 {_replyToName}…" : "发一条评论…";
    }

    private static string ReplyPreviewOf(string text, bool hasImages, bool hasSticker)
    {
        string body = text.Trim();
        if (body.Length > 0)
        {
            return body;
        }

        if (hasSticker)
        {
            return "[表情包]";
        }

        return hasImages ? "[图片]" : "原评论";
    }
}
