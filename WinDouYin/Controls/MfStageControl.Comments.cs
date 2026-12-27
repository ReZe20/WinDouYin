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
    // ItemsControl 会为每一行立即建卡。完整列表供快照、置顶和 @ 搜索，界面按需追加。
    private const int CommentBatchSize = 7;
    private ObservableCollection<ViewModels.CommentRowViewModel> VisibleCommentRows { get; } = [];

    private void OnCommentRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            VisibleCommentRows.Clear();
            return;
        }

        // 单行删除、插入和置顶移动都只同步已经显示的部分。
        int count = VisibleCommentRows.Count;
        if (e.OldStartingIndex >= 0 && e.OldStartingIndex < count)
        {
            VisibleCommentRows.RemoveAt(e.OldStartingIndex);
        }

        if (e.NewStartingIndex >= 0 && e.NewStartingIndex < count)
        {
            VisibleCommentRows.Insert(e.NewStartingIndex, CommentRows[e.NewStartingIndex]);
        }

        ShowCommentRows(Math.Max(count, CommentBatchSize));
    }

    private void ShowCommentRows(int limit)
    {
        while (VisibleCommentRows.Count < limit && VisibleCommentRows.Count < CommentRows.Count)
        {
            VisibleCommentRows.Add(CommentRows[VisibleCommentRows.Count]);
        }
    }

    private void OnCommentViewportChanged(object sender, SizeChangedEventArgs args)
    {
        if (CommentScroll.ActualHeight > 0 && CommentList.ActualHeight < CommentScroll.ActualHeight + 80)
        {
            ShowCommentRows(VisibleCommentRows.Count + 2);
        }
    }

    /// <summary>
    /// 评论列表回到顶上（ScrollView 版的 ChangeView(null,0,null,true)：横向禁用、纵向无动画）。
    /// ScrollView 只认 <see cref="ScrollView.ScrollTo(double, double, ScrollingScrollOptions)"/>，
    /// 没有 ScrollViewer 那种“传 null 表示不动”的写法：两个轴向都得给值。
    /// </summary>
    private void ResetCommentScroll() =>
        CommentScroll.ScrollTo(0, 0, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));

    /// <summary>
    /// 把当前评论账收进本舞台的快照缓存。离场（Teardown）与换条（SwitchItem）在清行前各调一次；
    /// 缓存上限/套数跟着设置页「内存占用」三档走（见 <see cref="CommentSnapshotCache.TierCaps"/>）。
    /// </summary>
    private void StashCommentSnapshot(string id)
    {
        if (_commentRowsEpoch != CommentSnapshotCacheHub.Epoch || id.Length == 0 || CommentRows.Count == 0 || _pinnedFallbackRow is not null)
        {
            return;
        }

        _commentCache.Store(new CommentSnapshot(
            id,
            [.. CommentRows],
            _commentCursor,
            _commentHasMore,
            _commentTotal,
            _sidePage == SidePage.Comments
                ? CommentScroll?.VerticalOffset ?? 0
                : _sideScrollOffsets.GetValueOrDefault(SidePage.Comments),
            CommentSnapshotCache.EstimateBytes(CommentRows),
            Environment.TickCount64,
            _commentRowsEpoch));
    }

    /// <summary>
    /// 命中快照就原地还原：行、游标、总数、滚动位置一起回来，不铺骨架、不发 comment/list。
    /// 返回 false 表示这条没有快照（或已过期/已作废），调用方照旧走 <c>LoadCommentsAsync(reset:true)</c>。
    /// </summary>
    private bool TryRestoreCommentSnapshot(string id)
    {
        int epoch = CommentSnapshotCacheHub.Epoch;
        if (!_commentCache.TryTake(id, out CommentSnapshot? snapshot) || snapshot is null)
        {
            CommentPage? page = _commentCache.TakePrefetch(id);
            if (page is null || page.Items.Count == 0) return false;

            snapshot = new CommentSnapshot(
                id, BuildCommentRows(id, page.Items), page.Cursor, page.HasMore, page.Total,
                0, 0, Environment.TickCount64, epoch);
        }

        if (snapshot.Epoch != CommentSnapshotCacheHub.Epoch) return false;

        // 还原是整批换行：把在飞的那一发（第一页/续页/骨架）作废，否则它回来还会往这份快照上再叠一页。
        CancelCommentRequest();
        HideUserCard();
        CommentRows.Clear();
        foreach (ViewModels.CommentRowViewModel row in snapshot.Rows)
        {
            CommentRows.Add(row);
        }

        _commentFor = id;
        _commentRowsEpoch = snapshot.Epoch;
        _commentCursor = snapshot.Cursor;
        _commentHasMore = snapshot.HasMore;
        _commentTotal = snapshot.Total;
        _pinnedFallbackRow = null;   // 带兜底置顶行的账不收（见 Stash），这里也不该有
        _pinnedReplyRevealKey = string.Empty;
        ClearReplyTarget();
        _commentSkeletonFill = false;
        CommentScroll.Opacity = 1;
        HideCommentSkeleton();
        ApplyPinnedCommentRow();   // 置顶那条在缓存里就摆回最上面（可能顺带把滚动归零，下面再还原偏移）
        ApplyCommentTotal();
        SetCommentStatus(CommentRows.Count == 0 ? "这条还没评论" : string.Empty);

        if (snapshot.ScrollOffset > 0.5)
        {
            ShowCommentRows(CommentRows.Count);
            _sideScrollOffsets[SidePage.Comments] = snapshot.ScrollOffset;
            RestoreSideScroll(SidePage.Comments);
        }
        else
        {
            _sideScrollOffsets.Remove(SidePage.Comments);
            ResetCommentScroll();
        }

        MfLog.Write($"app: 评论还原 {id} · {snapshot.Rows.Count}条 · 总 {_commentTotal} · 回跳 {snapshot.ScrollOffset:F0}px");
        return true;
    }

    /// <summary>
    /// 把一页 <see cref="CommentItem"/> 铺成行 VM（赞态按本机账覆盖）。
    /// 正常取数与评论预取共用这一处，保证两边行对象完全同形。
    /// </summary>
    private List<ViewModels.CommentRowViewModel> BuildCommentRows(string id, IReadOnlyList<CommentItem> items)
    {
        var rows = new List<ViewModels.CommentRowViewModel>(items.Count);
        foreach (CommentItem c in items)
        {
            // 服务端不记这族动作（见 API-MAP），读回来的赞态一律以本机账为准；本机没记过才用服务端的
            (bool liked, bool buried, int digg) = (c.Liked, c.Buried, c.Digg);
            if (CommentVoteStore.TryGet(Douyin.Feed.MyUid, id, c.Id, out CommentVoteRecord local))
            {
                (liked, buried, digg) = (local.Liked, local.Buried, local.Digg);
            }

            var row = new ViewModels.CommentRowViewModel(
                c.Author.Length > 0 ? c.Author : "抖音用户",
                c.Text,
                CommentMeta(c.CreateTime, c.IpLabel),
                c.Id,
                c.Avatar,
                c.ReplyTotal,
                c.Images,
                c.Sticker,
                digg,
                liked,
                buried,
                c.Status,
                CommentIsMine(c.AuthorUid),
                c.AuthorSecUid,
                c.AuthorUid,
                c.Mentions,
                c.ReplyPreview is { Count: > 0 } preview ? [.. preview.Select(static r => r.Id)] : null,
                badge: c.Badge is null ? null : new CommentBadge(c.Badge.Text, c.Badge.Type),
                authorReplied: c.AuthorReplied);
            // 官网在 reply_comment 带预览时直接铺出来（不点展开，2026-12-14 探针实测）
            if (c.ReplyPreview is { Count: > 0 } seeded)
            {
                row.SeedPreview(seeded);
                FillReplyRows(row);
            }
            rows.Add(row);
        }

        return rows;
    }

    /// <summary>
    /// 幕外那页的下一条评论预取（每个内存档位都做，低档没有视频预载也照取）。
    /// 只取第一页、只建行 VM；BitmapImage 在没进可视树前不解码，所以不占快照缓存预算。
    /// </summary>
    public void PrefetchComments(string id)
    {
        id ??= string.Empty;
        if (id.Length == 0 || _commentCache.HasPrefetch(id) || _commentCache.HasSnapshot(id))
        {
            return;
        }

        // 正在显示这条、面板也开着：正常取数那条链会负责，别抢一发
        if (CommentSplit.IsPaneOpen && string.Equals(id, ItemId ?? string.Empty, StringComparison.Ordinal))
        {
            return;
        }

        // 同一条还在飞就不重发
        if (string.Equals(_commentPrefetchFor, id, StringComparison.Ordinal) && _commentPrefetchCts is not null)
        {
            return;
        }

        CancelCommentPrefetch();
        var cts = new CancellationTokenSource();
        _commentPrefetchCts = cts;
        _commentPrefetchFor = id;
        _ = PrefetchCommentsAsync(id, cts);
    }

    private async Task PrefetchCommentsAsync(string id, CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;
        string uid = Douyin.Feed.MyUid;
        int epoch = CommentSnapshotCacheHub.Epoch;   // 换号中途回来：这一发的赞态属于旧号，不收
        try
        {
            await Task.Delay(CommentPrefetchDelayMs, ct);
            CommentPage page = await Task.Run(
                () => Douyin.Feed.CommentsAsync(id, 0, 20, ct), ct);
            ct.ThrowIfCancellationRequested();
            await EnsureEmojiAsync();   // 预热表情表，实际展示时再建行
            ct.ThrowIfCancellationRequested();

            if (_tornDown || epoch != CommentSnapshotCacheHub.Epoch || uid != Douyin.Feed.MyUid) return;
            if (page.Items.Count == 0) return;
            _ = Service.CommentDiskCache.SaveAsync(uid, id, page, epoch);
            _commentCache.PutPrefetch(id, page, epoch);
        }
        catch (OperationCanceledException)
        {
            // 换条/换目标/开始正常取数：这一发作废
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 评论预取失败 " + id + " · " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_commentPrefetchCts, cts))
            {
                _commentPrefetchCts = null;
                _commentPrefetchFor = string.Empty;
            }

            cts.Dispose();
        }
    }

    /// <summary>取消本舞台在飞的评论预取（换目标、开始正常取数时用；不 Dispose 在飞那一发，交给它自己的 finally）。</summary>
    private void CancelCommentPrefetch(string? onlyFor = null)
    {
        if (onlyFor is not null && !string.Equals(_commentPrefetchFor, onlyFor, StringComparison.Ordinal))
        {
            return;   // 在飞的是别的条目：留着它，别白扔一页
        }

        CancellationTokenSource? cts = _commentPrefetchCts;
        _commentPrefetchCts = null;
        _commentPrefetchFor = string.Empty;
        cts?.Cancel();
    }

    private void OnCommentScrollChanged(ScrollView sender, object args)
    {
        if (_commentLoading || CommentRows.Count == 0)
        {
            return;
        }

        double remaining = sender.ScrollableHeight - sender.VerticalOffset;
        if (remaining < sender.ViewportHeight + 40)
        {
            if (VisibleCommentRows.Count < CommentRows.Count)
            {
                if (sender.VerticalOffset > 0)
                {
                    ShowCommentRows(VisibleCommentRows.Count + CommentBatchSize);
                }
            }
            else if (_commentHasMore)
            {
                _ = LoadCommentsAsync(reset: false);
            }
        }
    }

    /// <summary>
    /// 取评论：reset=true 取第一页（行先清掉），false 顺着 <c>_commentCursor</c> 续页。
    /// 游标没往前走的应答当作"到底了"（防同一页取起来没完）；尾部那行字如实写这一页的结果。
    /// <c>insertIds</c> 只在发完带图/带贴纸那一发后带（服务端把刚发的排回第一页；不带就常掉在综合排序窗外）。
    /// </summary>
    private async Task LoadCommentsAsync(bool reset, string insertIds = "", bool allowDisk = false)
    {
        string id = ItemId ?? string.Empty;
        if (_tornDown || id.Length == 0 || (!reset && _commentLoading))
        {
            return;
        }

        CancelCommentRequest();
        if (_commentRowsEpoch != CommentSnapshotCacheHub.Epoch)
        {
            reset = true;
            _commentCursor = 0;
        }
        int gen = _commentGen;
        string uid = Douyin.Feed.MyUid;
        int epoch = CommentSnapshotCacheHub.Epoch;
        using var request = new CancellationTokenSource();
        _commentRequest = request;
        CancellationToken ct = request.Token;
        bool Stale() => _tornDown || gen != _commentGen || epoch != CommentSnapshotCacheHub.Epoch || uid != Douyin.Feed.MyUid
            || !string.Equals(ItemId, id, StringComparison.Ordinal);
        _commentLoading = true;
        if (reset)
        {
            _commentCursor = 0;
            _commentFor = string.Empty;
            CancelCommentPrefetch(id);   // 正常取首页了：这条的预取没必要再飞
            _commentCache.Drop(id);   // 第一页重取：这条的旧快照作废，别再拿它还原
            HideUserCard();   // 行要整个换掉：弹在旧行上的资料卡先收，别让它挂在一个已经不在的可视元素上
            CommentRows.Clear();
            _pinnedFallbackRow = null;
            _pinnedReplyRevealKey = string.Empty;   // 行对象整批重建，置顶回复要允许在新楼里重新展开
            ClearReplyTarget();
        }

        if (reset)
        {
            ShowCommentSkeleton();
        }

        try
        {
            long asked = _commentCursor;
            Task<IReadOnlyList<EmojiItem>> emojiTask = EnsureEmojiAsync();
            // 置顶的评论用 insert_ids 请服务端排回第一页（网页版发完评论也走这一枚）：@通知/分享卡的
            // 来源评论常常在热门排序两百条之外，光靠往下翻翻不到。置顶的是二级回复时，服务端不会把回复
            // 当一级评论返回，而是把它所属的一级楼排到第一页、在楼的 reply_comment 里带上这枚回复——
            // ApplyPinnedCommentRow 按这个预览反查楼并展开（见 EnsurePinnedReplyVisibleAsync）。
            string pins = reset ? _pinnedCommentId : string.Empty;
            string merged = insertIds.Length == 0 ? pins
                : pins.Length == 0 ? insertIds
                : insertIds + "," + pins;
            // 签名与 JSON 解析都是同步 CPU 活；从 UI 直接 await 会一路续在 UI 线程上，整发放线程池。
            CommentPage? cached = null;
            if (allowDisk && merged.Length == 0 && VideoDiskCache.Enabled)
            {
                cached = await Task.Run(() => Service.CommentDiskCache.Load(uid, id), ct);
                if (Stale()) return;
            }
            CommentPage page = cached ?? await Task.Run(
                () => Douyin.Feed.CommentsAsync(id, asked, 20, ct, merged), ct);
            if (Stale())
            {
                return;
            }

            // 评论/回复正文要把 [码] 铺成官方表情图；表没到就晚一点再铺这一页
            await emojiTask;
            if (Stale()) return;

            var fresh = BuildCommentRows(id, page.Items);

            // 第一页落盘（续页不覆盖）：冷启动打开这条时先铺它，不等网络。
            if (cached is null && reset && asked == 0 && fresh.Count > 0)
            {
                _ = Service.CommentDiskCache.SaveAsync(uid, id, page, epoch);
            }

            int previousCount = VisibleCommentRows.Count;
            foreach (ViewModels.CommentRowViewModel row in fresh)
            {
                CommentRows.Add(row);
            }

            ShowCommentRows(previousCount + CommentBatchSize);
            _commentFor = id;
            _commentRowsEpoch = epoch;
            _commentCursor = page.Cursor > asked ? page.Cursor : asked;
            _commentHasMore = page.HasMore && page.Items.Count > 0 && page.Cursor > asked;
            _commentTotal = page.Total;
            ApplyPinnedCommentRow();   // 置顶那条可能正好在这一页落地
            ApplyCommentTotal();
            SetCommentStatus(CommentRows.Count == 0 ? "这条还没评论" : string.Empty);
            AnimateCommentFill(fresh);   // 新落地的这一批逐条淡入（续页只演新那几页，不动已在屏上的）
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            if (gen == _commentGen)
            {
                _commentRequest = null;
                _commentLoading = false;
                // 有数据 / 空 / 失败 / 取数抛了：骨架一律在这一拍收掉——除非它正在"长成真卡"（那一条自己收）
                if (!_commentSkeletonFill)
                {
                    HideCommentSkeleton();
                }

            }
        }
    }

    /// <summary>
    /// 评论落卡后的"填充"：**以骨架屏为底**——骨架当场按每张真卡的高度"长高/压扁"，
    /// 同时骨架淡出、真内容淡入（<see cref="CommentFillMs"/>，EaseOut）。不是逐条往上叠的瀑布。
    /// 续页 / 自己发的那条没有骨架在铺：只让新落的那几条淡入，已在屏上的一根手指都不碰。
    /// 骨架行高对齐用的是一次性 <see cref="Storyboard"/>（Height 是布局属性，必须 EnableDependentAnimation）；
    /// 演完把行高清回 Auto，下次铺骨架还是天然行高。
    /// </summary>
    /// <summary>
    /// 评论落卡后的"填充"：**以骨架屏为底**——骨架按每张真卡的高度"长高/压扁"，同时骨架淡出、真内容淡入。
    /// 不是逐条往上叠的瀑布（用户否过）。
    /// </summary>
    private void AnimateCommentFill(IReadOnlyList<ViewModels.CommentRowViewModel> fresh)
    {
        if (_tornDown || fresh.Count == 0)
        {
            return;
        }

        Storyboard? board = BuildSkeletonFill(
            CommentSkeleton, CommentSkeletonList, CommentList, CommentScroll, fresh,
            ref _commentSkeletonPulse, out bool fromSkeleton);

        if (board is null)
        {
            if (fromSkeleton)
            {
                EndCommentSkeletonFill();   // 一条都没演成（量不出高度）：别把真内容按在 0 透明度上
            }

            return;
        }

        _commentFillBoard = board;
        if (fromSkeleton)
        {
            _commentSkeletonFill = true;
            board.Completed += (_, _) => EndCommentSkeletonFill();
        }

        board.Begin();
    }

    /// <summary>合集落行后的"填充"：与评论同一套（骨架长成真行 + 交叉渐显）。</summary>
    private void AnimateMixFill(IReadOnlyList<MixEpisodeRow> fresh)
    {
        if (_tornDown || fresh.Count == 0)
        {
            return;
        }

        Storyboard? board = BuildSkeletonFill(
            MixSkeleton, MixSkeletonList, MixList, MixScroll, fresh,
            ref _mixSkeletonPulse, out bool fromSkeleton);

        if (board is null)
        {
            if (fromSkeleton)
            {
                EndMixSkeletonFill();
            }

            return;
        }

        _mixFillBoard = board;
        if (fromSkeleton)
        {
            _mixSkeletonFill = true;
            board.Completed += (_, _) => EndMixSkeletonFill();
        }

        board.Begin();
    }

    /// <summary>
    /// 骨架"长成真内容"（评论 / 合集共用）：骨架第 i 行的高度动画到第 i 个真条目的高度，
    /// 同一条 Storyboard 里骨架淡出、真内容淡入；骨架没在铺（续页 / 自己发的）时只让新那几条各自渐显，
    /// 不位移、不错开。返回的 Storyboard 由调用方存着：Height 是布局属性，默认 HoldEnd 会一直按着它，
    /// 收尾/中断时必须 Stop 再还原（否则骨架行高会停在上一次的条目高度上）。
    /// </summary>
    private Storyboard? BuildSkeletonFill(
        ScrollViewer skeleton, ItemsControl slots, ItemsControl list, FrameworkElement scroll,
        IReadOnlyList<object> fresh, ref Storyboard? pulse, out bool fromSkeleton)
    {
        list.UpdateLayout();   // 非虚拟化：量这一下真条目容器就都在了

        var board = new Storyboard();
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        fromSkeleton = skeleton.Visibility == Visibility.Visible && skeleton.IsLoaded;

        if (!fromSkeleton)
        {
            int order = 0;
            foreach (object row in fresh)
            {
                if (order >= CommentMorphRows)
                {
                    break;
                }

                if (list.ContainerFromItem(row) is FrameworkElement item)
                {
                    AddFade(board, item, 0, 1, ease);   // 只渐显，不位移、不错开
                }

                order++;
            }

            return board.Children.Count > 0 ? board : null;
        }

        // 骨架的呼吸表先停、透明度摆回 1（0.55↔1 的循环跟淡出打架）；真内容先按住，这一拍还没渲染，不会闪
        pulse?.Stop();
        skeleton.Opacity = 1;
        scroll.Opacity = 0;

        skeleton.UpdateLayout();
        Panel? panel = slots.ItemsPanelRoot;
        int pairs = Math.Min(fresh.Count, Math.Min(CommentMorphRows, panel?.Children.Count ?? 0));
        for (int i = 0; i < pairs; i++)
        {
            if (panel!.Children[i] is not FrameworkElement slot
                || list.ContainerFromItem(fresh[i]) is not FrameworkElement item)
            {
                continue;
            }

            double to = item.ActualHeight;
            double from = slot.ActualHeight;
            if (double.IsNaN(to) || double.IsNaN(from) || to <= 0 || Math.Abs(to - from) < 2)
            {
                continue;
            }

            slot.Height = from;   // 先把起点钉住，免得动画从 Auto 起跳
            var grow = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = TimeSpan.FromMilliseconds(CommentFillMs),
                EasingFunction = ease,
                EnableDependentAnimation = true,
            };
            Storyboard.SetTarget(grow, slot);
            Storyboard.SetTargetProperty(grow, "Height");
            board.Children.Add(grow);
        }

        AddFade(board, skeleton, 1, 0, ease);
        AddFade(board, scroll, 0, 1, ease);
        return board;
    }

    private static void AddFade(Storyboard board, FrameworkElement target, double from, double to, EasingFunctionBase ease)
    {
        var fade = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(CommentFillMs),
            EasingFunction = ease,
        };

        Storyboard.SetTarget(fade, target);
        Storyboard.SetTargetProperty(fade, "Opacity");
        board.Children.Add(fade);
    }

    /// <summary>
    /// 骨架填充演完：收骨架（顺带 Stop 掉那条 Storyboard、把行高清回 Auto），再把真内容摆回不透明。
    /// 淡入淡出刻意用 HoldEnd 而不是 FillBehavior.Stop：Stop 会在最后一拍把 Opacity 弹回基准值
    ///（真列表基准是 0），会闪一下透明；收尾在同一拍里 Stop + 摆定值就不会渲染到中间态。
    /// </summary>
    private void EndCommentSkeletonFill()
    {
        _commentSkeletonFill = false;
        HideCommentSkeleton();
        CommentScroll.Opacity = 1;
    }

    /// <summary>合集那一份收尾：与评论同形。</summary>
    private void EndMixSkeletonFill()
    {
        _mixSkeletonFill = false;
        HideMixSkeleton();
        MixScroll.Opacity = 1;
    }

    /// <summary>评论尾注：相对时间（赞数与"赞过没有"在尾注右边那颗心+数字里）。</summary>
    private static string CommentMeta(int createTime, string ipLabel)
    {
        string time = RelativeTime.Format(createTime);
        string ip = ipLabel.Trim();
        if (ip.Length == 0)
        {
            return time;
        }

        return time.Length > 0 ? time + " · " + ip : ip;
    }

    /// <summary>
    /// 一级评论底下那颗"展开N条回复"：再点一次收起。
    /// 第一次展开才去取（20 条一页）；回空/失败给重试提示——别把空当成"没有回复"。
    /// （2026-10-17 以前一直回空的根因是 a_bogus 50 格模板旧了，已在画像里更新，见 NativeFeed.CommentRepliesAsync。）
    /// </summary>
    private async void OnReplyExpandClick(object sender, RoutedEventArgs e)
    {
        var source = sender as FrameworkElement;
        MfLog.Write($"app: 展开回复入口 torn={_tornDown} sender={source?.GetType().Name} dc={source?.DataContext?.GetType().Name}");
        if (_tornDown || source?.DataContext is not ViewModels.CommentRowViewModel row)
        {
            return;
        }

        MfLog.Write($"app: 展开回复点击 cid={row.Id} expanded={row.IsExpanded} replies={row.Replies.Count}");
        if (row.IsExpanded)
        {
            // 收起会把回复区高度减掉；如果这块内容在视口上方，ScrollView 不补滚动就会把一级评论顶出去。
            KeepTopCommentVisibleWhileCollapsing(sender, row);
            row.CollapseReplies();
            return;
        }

        string id = ItemId ?? string.Empty;
        if (id.Length == 0 || row.Id.Length == 0)
        {
            return;
        }

        if (row.Replies.Count > 0)
        {
            MfLog.Write($"app: 展开回复走缓存 tree={row.Replies.Count}");
            row.CompleteRepliesLoad();   // 上一轮已经取到了，收起后再开直接摆回来
            return;
        }

        if (!row.BeginRepliesLoad())
        {
            return;
        }

        try
        {
            ReplyPage page = await Task.Run(
                () => Douyin.Feed.CommentRepliesAsync(id, row.Id, 0, 20, CancellationToken.None));
            if (_tornDown || !CommentRows.Contains(row))
            {
                return;   // 期间换了条/清了列表：这一发回来没用了
            }

            MfLog.Write($"app: 展开回复取回 page={page.Items.Count} ok={page.Ok} hasMore={page.HasMore}");
            row.ReplyItems.Clear();
            row.ReplyItems.AddRange(page.Items);
            FillReplyRows(row);
            row.SetReplyPage(page.Cursor, page.HasMore && page.Items.Count > 0, page.Total, loading: false);

            if (row.Replies.Count == 0)
            {
                MfLog.Write("app: 展开回复树为空，按失败收起");
                row.FailRepliesLoad();
                Toast("二级评论没取到（服务端回空），再点一次试试");
                return;
            }

            row.CompleteRepliesLoad();
        }
        catch (Exception ex)
        {
            row.FailRepliesLoad();
            MfLog.Write("app: 取二级评论出错 " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>
    /// 折叠一级评论的回复时，按宿主正在减少的高度同步回滚 ScrollView：
    /// 一级评论顶已经滚到视口上方时，减掉多少回复高度就把列表往上带多少，
    /// 让评论顶在收起过程中重新回到视口；评论顶本来就在视口里时不动，避免把评论往下推。
    /// </summary>
    private void KeepTopCommentVisibleWhileCollapsing(object? sender, ViewModels.CommentRowViewModel row)
    {
        if (_tornDown || sender is not FrameworkElement source)
        {
            return;
        }

        ExpandCollapseHost? host = ExpandCollapseHost.FindFor(row);
        if (host is null)
        {
            return;
        }

        double removedTotal = host.ActualHeight;
        if (removedTotal <= 0.5)
        {
            return;
        }

        FrameworkElement? card = FindTopLevelCommentCard(source, row);
        if (card is null)
        {
            return;
        }

        double cardTop;
        try
        {
            // 用内容坐标系比 VerticalOffset：滚动偏移在 ScrollView 模板里，直接 Transform 到 ScrollView
            // 在不同 WinUI 版本上是否含滚动量并不稳，和 VerticalOffset 同坐标系比较才可靠。
            UIElement relativeTo = CommentScroll.Content as UIElement ?? CommentScroll;
            cardTop = card.TransformToVisual(relativeTo).TransformPoint(new Point(0, 0)).Y;
        }
        catch
        {
            return;
        }

        double startOffset = CommentScroll.VerticalOffset;
        if (startOffset <= 0.5 || cardTop >= startOffset - 0.5)
        {
            return;
        }

        double targetOffset = Math.Max(0, startOffset - removedTotal);
        MfLog.Write($"app: 收起补偿 cardTop={cardTop:F0} host={removedTotal:F0} offset={startOffset:F0} target={targetOffset:F0}");

        // 不要每帧 ScrollTo：逐帧调用会把 ScrollView 钉在目标偏移上，收起结束后还继续抢滚动，
        // 用户就完全滚不动，只有重新展开（宿主恢复）才解套。这里只发一次可被用户手势打断的动画滚动，
        // 让 ScrollView 自己和回复高度动画并行跑。
        CommentScroll.ScrollTo(0, targetOffset,
            new ScrollingScrollOptions(ScrollingAnimationMode.Enabled));
    }

    /// <summary>从按钮往上找这张一级评论卡的根元素（DataContext 是这一行、再往上就换行的最高一层）。</summary>
    private static FrameworkElement? FindTopLevelCommentCard(FrameworkElement source, object row)
    {
        FrameworkElement? card = null;
        DependencyObject? node = source;
        while (node is not null)
        {
            if (node is FrameworkElement element && ReferenceEquals(element.DataContext, row))
            {
                card = element;
            }

            DependencyObject? parent = VisualTreeHelper.GetParent(node);
            if (parent is null)
            {
                break;
            }

            if (parent is FrameworkElement parentElement && !ReferenceEquals(parentElement.DataContext, row))
            {
                break;
            }

            node = parent;
        }

        return card;
    }

    private void OnCommentSendClick(object sender, RoutedEventArgs e) => _ = SendCommentAsync();

    /// <summary>
    /// 一级评论那颗心：先本地翻转（乐观更新），写接口失败再翻回来。
    /// 官方 digg_type 是四态（1 赞 / 2 取消赞 / 3 踩 / 4 取消踩），这里按当前状态决定发哪一枚。
    /// </summary>
    private void OnCommentLikeClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown || (sender as FrameworkElement)?.DataContext is not ViewModels.CommentRowViewModel row)
        {
            return;
        }

        _ = SendCommentVoteAsync(row, row.Liked ? CommentVote.Unlike : CommentVote.Like);
    }

    /// <summary>一级评论那颗倒拇指：与赞互斥（踩上去官方会把挂着的赞顶掉，本地镜像跟着算）。</summary>
    private void OnCommentBuryClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown || (sender as FrameworkElement)?.DataContext is not ViewModels.CommentRowViewModel row)
        {
            return;
        }

        _ = SendCommentVoteAsync(row, row.Buried ? CommentVote.Undislike : CommentVote.Dislike);
    }

    /// <summary>点折叠提示：只把这一条评论的内容放出来，赞踩状态不动（再点碎心才取消踩）。</summary>
    private void OnCommentFoldClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown || (sender as FrameworkElement)?.DataContext is not ViewModels.CommentRowViewModel row)
        {
            return;
        }

        row.ExpandFold();
    }

    /// <summary>
    /// 评论动作那一发（写）：形状 2026-10-27 改回官方口径——参数全在 query、body 空，
    /// 一级评论 <c>level=1</c>（旧写法把参数塞 body，服务端回 0 却不动账，赞谁都落不了）。
    /// </summary>
    private async Task SendCommentVoteAsync(ViewModels.CommentRowViewModel row, CommentVote vote)
    {
        string id = ItemId ?? string.Empty;
        if (_tornDown || id.Length == 0 || row.Id.Length == 0 || !_commentLikeBusy.Add(row.Id))
        {
            return;
        }

        (bool Liked, bool Buried, int Digg) before = row.VoteState();
        row.ApplyVote(vote);
        try
        {
            (bool ok, string note) = await Task.Run(() => Douyin.Feed.CommentDiggAsync(
                id, row.Id, vote, CommentVoteLevel.FirstLevel, CancellationToken.None));
            if (_tornDown)
            {
                return;
            }

            if (!ok)
            {
                row.RestoreVote(before);
                Toast(note);
            }
            else
            {
                // 服务端这族写一律不落账（官方网页也一样，见 API-MAP），所以本机自己记住：
                // 下次重取列表时按这本账覆盖，用户点过的赞不会一刷新就没。
                (bool nowLiked, bool nowBuried, int nowDigg) = row.VoteState();
                CommentVoteStore.Remember(Douyin.Feed.MyUid, id, row.Id, nowLiked, nowBuried, nowDigg);
            }
        }
        catch (Exception ex)
        {
            row.RestoreVote(before);
            MfLog.Write("app: 评论动作抛了 " + ex.GetType().Name + " · " + ex.Message);
            Toast(VoteFailedNote(vote));
        }
        finally
        {
            _commentLikeBusy.Remove(row.Id);
        }
    }

    /// <summary>动作没成时给人说的话（赞与踩分开，别都写成"点赞"）。</summary>
    private static string VoteFailedNote(CommentVote vote) =>
        vote is CommentVote.Dislike or CommentVote.Undislike ? "点踩没发出去（网络？）" : "点赞失败";

    /// <summary>这条评论是不是当前登录号自己发的。报文没带回作者 uid 时一律按"不是"——宁可少露一颗钮。</summary>
    private bool CommentIsMine(string authorUid) =>
        authorUid.Length > 0 && string.Equals(authorUid, Douyin.Feed.MyUid, StringComparison.Ordinal);

    /// <summary>一级评论行上的"删除"（模板里按 <c>Mine</c> 决定露不露）。</summary>
    private void OnCommentDeleteClick(object sender, RoutedEventArgs e)
    {
        MfLog.Write("app: 点了评论行的删除");
        if (_tornDown || (sender as FrameworkElement)?.DataContext is not ViewModels.CommentRowViewModel row)
        {
            MfLog.Write("app: 删评论钮没接上行（torn=" + _tornDown + " 上下文=" + (sender as FrameworkElement)?.DataContext?.GetType().Name + "）");
            return;
        }

        _ = DeleteCommentAsync(row.Id, null);
    }

    /// <summary>回复卡上的"删除"（ReplyCardControl 把节点抛上来）。</summary>
    private void DeleteReplyRow(ViewModels.CommentReplyRowViewModel reply) => _ = DeleteCommentAsync(reply.Id, reply);

    private string _deleteArmedCid = string.Empty;
    private DateTimeOffset _deleteArmedAt = DateTimeOffset.MinValue;

    /// <summary>
    /// 删除的二次确认——"同一条按两下"。第一下只上弦（并如实提示），10 秒内再按同一条才真删；
    /// 中途按到别条，弦就挪到那一条上（旧那条自动作废）。为什么不用 ContentDialog：见
    /// <see cref="DeleteCommentAsync"/> 里那段实测记录。
    /// </summary>
    private bool TakeDeleteArmed(string cid)
    {
        bool armed = string.Equals(_deleteArmedCid, cid, StringComparison.Ordinal)
            && DateTimeOffset.Now - _deleteArmedAt < TimeSpan.FromSeconds(10);
        _deleteArmedCid = armed ? string.Empty : cid;
        _deleteArmedAt = DateTimeOffset.Now;
        return armed;
    }

    /// <summary>
    /// 删一条评论/回复（写）。删了不可撤，所以先二次确认；删成就地摘掉那一行、把总数扣回去，
    /// 并把本机赞踩账上那行一起抹掉；没删成那一行留着，说清楚服务端怎么回的。
    /// </summary>
    private async Task DeleteCommentAsync(string cid, ViewModels.CommentReplyRowViewModel? reply)
    {
        string id = ItemId ?? string.Empty;
        if (_tornDown || id.Length == 0 || cid.Length == 0)
        {
            return;
        }

        // 二次确认做成"同一条按两下"，不用 ContentDialog：本窗口的登录面板是 ContentDialog，
        // ShowAsync 在里头顶着，第二个 ShowAsync 只会排进那条看不见的队（2026-10-28 实测——
        // 确认框从没露过面，await 既不返回也不抛，日志停在"点了删除"那一行）。
        if (!TakeDeleteArmed(cid))
        {
            Toast("再次点击以确认删除");
            return;
        }

        try
        {
            (bool ok, string note) = await Task.Run(() => Douyin.Feed.CommentDeleteAsync(id, cid, CancellationToken.None));
            if (_tornDown)
            {
                return;
            }

            if (!ok)
            {
                Toast(note.Length > 0 ? note : "这条没删掉");
                return;
            }

            if (reply is null)
            {
                for (int i = 0; i < CommentRows.Count; i++)
                {
                    if (string.Equals(CommentRows[i].Id, cid, StringComparison.Ordinal))
                    {
                        CommentRows.RemoveAt(i);
                        break;
                    }
                }

                // 只有删一级评论才动那个"评论（N）"的总数；删回复动的是那栋楼自己的回复数（ForgetReply 里扣）
                _commentTotal = _commentTotal > 0 ? _commentTotal - 1 : 0;
                ApplyCommentTotal();
            }
            else
            {
                RemoveReplyNode(reply.Owner.Replies, reply);
                reply.Owner.ForgetReply(cid);
            }

            CommentVoteStore.Forget(Douyin.Feed.MyUid, id, cid);
            _commentCache.Drop(id);   // 有评论被删：这条的快照账已经旧了
            Toast("删除成功");
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 删评论抛了 " + ex.GetType().Name + " · " + ex.Message);
            Toast("删评论没成：" + ex.Message);
        }
    }

    /// <summary>在回复树里找到那个节点、从它挂着的集合上摘掉（回复可以嵌到第三层）。</summary>
    private static bool RemoveReplyNode(
        ObservableCollection<ViewModels.CommentReplyRowViewModel> pool,
        ViewModels.CommentReplyRowViewModel node)
    {
        for (int i = 0; i < pool.Count; i++)
        {
            if (ReferenceEquals(pool[i], node))
            {
                pool.RemoveAt(i);
                return true;
            }

            if (RemoveReplyNode(pool[i].Children, node))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>回复那颗心：与一级同一条写链，只是 level 换 3（官方对回复传的就是 3）。</summary>
    private void LikeReplyRow(ViewModels.CommentReplyRowViewModel reply) =>
        _ = SendReplyVoteAsync(reply, reply.Liked ? CommentVote.Unlike : CommentVote.Like);

    /// <summary>回复那颗倒拇指。</summary>
    private void BuryReplyRow(ViewModels.CommentReplyRowViewModel reply) =>
        _ = SendReplyVoteAsync(reply, reply.Buried ? CommentVote.Undislike : CommentVote.Dislike);

    /// <summary>回复的动作发出去并把本地状态压进所属一级评论的缓存（重铺回复树时按它还原）。</summary>
    private async Task SendReplyVoteAsync(ViewModels.CommentReplyRowViewModel reply, CommentVote vote)
    {
        string id = ItemId ?? string.Empty;
        if (_tornDown || id.Length == 0 || reply.Id.Length == 0 || !_commentLikeBusy.Add(reply.Id))
        {
            return;
        }

        (bool Liked, bool Buried, int Digg) before = reply.VoteState();
        reply.ApplyVote(vote);
        reply.Owner.ReplyVoteState[reply.Id] = (reply.Liked, reply.Buried, reply.DiggValue);
        try
        {
            (bool ok, string note) = await Task.Run(() => Douyin.Feed.CommentDiggAsync(
                id, reply.Id, vote, CommentVoteLevel.ReplyLevel, CancellationToken.None));
            if (_tornDown)
            {
                return;
            }

            if (!ok)
            {
                reply.RestoreVote(before);
                reply.Owner.ReplyVoteState[reply.Id] = (reply.Liked, reply.Buried, reply.DiggValue);
                Toast(note);
            }
            else
            {
                // 与一级评论同一本账：服务端不落，本机记住，重取回复树时按它覆盖回来。
                CommentVoteStore.Remember(
                    Douyin.Feed.MyUid, id, reply.Id, reply.Liked, reply.Buried, reply.DiggValue);
            }
        }
        catch (Exception ex)
        {
            reply.RestoreVote(before);
            reply.Owner.ReplyVoteState[reply.Id] = (reply.Liked, reply.Buried, reply.DiggValue);
            MfLog.Write("app: 回复动作抛了 " + ex.GetType().Name + " · " + ex.Message);
            Toast(VoteFailedNote(vote));
        }
        finally
        {
            _commentLikeBusy.Remove(reply.Id);
        }
    }

    /// <summary>
    /// 点一级评论（含置顶的来源评论）的头像或昵称：交给宿主开这个人的主页。
    /// sec_uid 从 <c>comment/list</c> 的 <c>user.sec_uid</c> 一路带下来；真拿不到就如实说，
    /// 别硬开——<c>user/profile/other</c> 只认 sec_user_id，空着去只会落到一个空主页。
    /// </summary>
    private void OnCommentAuthorClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ViewModels.CommentRowViewModel row)
        {
            OpenCommentUser(row.AuthorSecUid, row.Author);
        }
    }

    /// <summary>回复卡上的头像/昵称：卡片逐层传上来，与一级评论汇到同一个出口。</summary>
    private void OnReplyAuthorTapped(object? sender, ViewModels.CommentReplyRowViewModel reply) =>
        OpenCommentUser(reply.AuthorSecUid, reply.Author);

    /// <summary>一级评论正文块挂上"点 @提及"的回调（EmojiText 建链接时只拿得到正文块）。</summary>
    private void OnCommentTextLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is RichTextBlock block)
        {
            EmojiText.SetMentionTapped(block, OpenCommentUser);
        }
    }

    /// <summary>回复卡正文里的 @提及：与头像/昵称走同一个开主页出口。</summary>
    private void OnReplyMentionTapped(object? sender, ReplyCardControl.MentionTappedEventArgs e) =>
        OpenCommentUser(e.SecUid, e.Nickname);

    /// <summary>评论区里"进谁的主页"的唯一出口：空 sec_uid 一律不开。</summary>
    private void OpenCommentUser(string secUid, string nickname)
    {
        if (_tornDown)
        {
            return;
        }

        if (secUid.Length == 0)
        {
            Toast("这条评论没带上作者的 sec_uid，主页开不了");
            return;
        }

        CommentUserOpenRequested?.Invoke(this, new AuthorOpenEventArgs(secUid, nickname));
    }

    // ── 评论区的资料卡（悬停在头像/昵称上满 1 秒弹出；内容与直播聊天那张卡同一份，锚点与卡面按评论区口径）──────────

    /// <summary>
    /// 资料卡开着时的滚轮：就地吃掉，不换台。
    /// 视频页这只滚轮是「换台」手势——没被处理的一路冒到 ForYouPage / FollowingPage 的 HandleWheel；
    /// 卡片开着还顺手切走视频，看起来就是「一悬停弹出卡片，滚一下就换了条」。
    /// 卡面那一层另挂一条（见 <see cref="OnUserCardWheel"/>）：弹层是独立弹出树，事件冒不到这里。
    /// </summary>
    private void OnStageWheelWithUserCard(object sender, PointerRoutedEventArgs e)
    {
        if (_userCard is { IsOpen: true })
        {
            e.Handled = true;
        }
    }

    /// <summary>卡面上的滚轮同样吃掉：卡里没有可滚内容，不拦的话整页会拿它去换台（与音量小窗同一条规矩）。</summary>
    private void OnUserCardWheel(object sender, PointerRoutedEventArgs e) => e.Handled = true;

    /// <summary>
    /// 骨架屏上的滚轮就地吃掉：骨架本身不滚（宿主禁滚），不拦的话这一发会一路冒到舞台 → 宿主页的
    /// HandleWheel，把视频切走——「加载中顺手滚一下就换条」。
    /// 骨架是列表位置上的整块占位、命中是开着的，所以指针压在骨架范围内时滚轮落不到视频那套手势上
    /// （骨架收起后这块命中随 Visibility 一起消失，列表照常滚）。
    /// </summary>
    private void OnSkeletonWheel(object sender, PointerRoutedEventArgs e) => e.Handled = true;

    /// <summary>指针进了一级评论（含置顶的来源评论）的头像或昵称：记下"弹谁、哪一行"，等悬停表到点。</summary>
    private void OnCommentAuthorPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ViewModels.CommentRowViewModel row } anchor)
        {
            QueueUserCard(anchor, row.AuthorSecUid, row.Author, row.Avatar);
        }
    }

    /// <summary>指针离开：起收卡表。移进卡片本身的那一下不算走开（卡片自己会报 PointerInside）。</summary>
    private void OnCommentAuthorPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _userCardOpenTimer.Stop();   // 还没弹就走开了：这一发直接取消（否则"停 990ms 再离开"会闪一下）
        _userCardCloseTimer.Start();
    }

    /// <summary>回复卡上的头像/昵称：卡片把"行 + 真正悬停的那枚元素"一路传上来，与一级评论汇到同一处。</summary>
    private void OnReplyAuthorPointerEntered(object? sender, ReplyCardControl.AuthorHoverEventArgs e) =>
        QueueUserCard(e.Anchor, e.Row.AuthorSecUid, e.Row.Author, e.Row.Avatar);

    private void OnReplyAuthorPointerExited(object? sender, ReplyCardControl.AuthorHoverEventArgs e)
    {
        _userCardOpenTimer.Stop();   // 同上：没弹就走开，这一发取消
        _userCardCloseTimer.Start();
    }

    /// <summary>
    /// 记下"要弹谁、贴在哪儿弹"再等悬停表到点。
    /// 锚点是这一行所属的**一级评论卡**，不是悬停的那枚名字/头像：卡片才相对评论区居中（见 <see cref="UserCardPoint"/>）。
    /// 没有 sec_uid 的行压根不弹——卡片读不到资料就只剩头像和昵称，还不如让它保持安静（点的时候另有提示）。
    /// </summary>
    private void QueueUserCard(FrameworkElement anchor, string secUid, string nickname, ImageSource? avatar)
    {
        if (_tornDown || secUid.Length == 0)
        {
            return;
        }

        _userCardCloseTimer.Stop();

        FrameworkElement card = FindOwnerCommentCard(anchor) ?? anchor;

        if (_userCard is { IsOpen: true } && string.Equals(_userCardSecUid, secUid, StringComparison.Ordinal))
        {
            // 同一个人的另一枚元素（头像 ↔ 昵称）：卡已经开着，换个锚点就行，别再弹一遍
            _userCardCard = card;
            _userCardHovered = anchor;
            return;
        }

        _userCardCard = card;
        _userCardHovered = anchor;
        _userCardSecUid = secUid;
        _userCardName = nickname;
        _userCardAvatar = avatar;
        _userCardOpenTimer.Stop();
        _userCardOpenTimer.Start();
    }

    /// <summary>
    /// 从悬停的头像/昵称往上找这一行所属的那张一级评论卡：
    /// DataContext 是 <see cref="ViewModels.CommentRowViewModel"/> 的最高一层（就是列表里这一行的容器），
    /// 回复卡里往上走会先跨过回复自己的容器，最后仍旧落到同一张一级卡上。
    /// </summary>
    private FrameworkElement? FindOwnerCommentCard(FrameworkElement source)
    {
        FrameworkElement? card = null;
        DependencyObject? node = source;

        for (int depth = 0; depth < 64 && node is not null; depth++)
        {
            if (ReferenceEquals(node, CommentScroll))
            {
                break;   // 已经走出这一行：再往上就不是评论卡了
            }

            if (node is FrameworkElement { DataContext: ViewModels.CommentRowViewModel } element)
            {
                card = element;
            }

            node = VisualTreeHelper.GetParent(node);
        }

        return card;
    }

    /// <summary>
    /// 资料卡的落点（相对锚卡左上角）：X 取卡宽一半 = 评论区中线，弹层水平居中；
    /// Y 跟着真正悬停的那枚头像/昵称走（再上抬 4 留一口气），长楼里悬停楼下的回复时卡片也不会飞到整栋楼的顶上。
    /// </summary>
    private Point UserCardPoint(FrameworkElement card)
    {
        double x = card.ActualWidth / 2;

        double y = 0;
        if (_userCardHovered is { } hovered)
        {
            try
            {
                y = hovered.TransformToVisual(card).TransformPoint(new Point(0, 0)).Y;
            }
            catch (Exception)
            {
                y = 0;   // 还没布局 / 已经在树外：退回卡顶，宁可贴着卡头也别不弹
            }
        }

        return new Point(Math.Max(0, x), Math.Max(0, y - 4));
    }

    /// <summary>
    /// 把资料卡弹在这一行的一级评论卡上：水平居中于评论区，纵向就在悬停的那枚头像/昵称上方（见 <see cref="UserCardPoint"/>）。
    /// 卡面跟「播放页背景板」同一档材质（底子是系统浮层那支磨砂，上面叠当前背景板那一档薄纱），
    /// 内容见 <see cref="UserHoverCard"/>。一上来只有手上现成的（头像、昵称）；抖音号 / IP 属地 / 认证 /
    /// 粉丝·获赞·作品 / 简介要读一发 <c>user/profile/other</c>，读到再填——悬停只是"看一眼"，中间态是一枚小转圈。
    /// Transient 不抢焦点：从悬停发起的浮层走默认那档会被焦点逻辑当场收掉。
    /// </summary>
    private void ShowUserCard()
    {
        if (_tornDown || _userCardCard is not { } anchorCard || _userCardSecUid.Length == 0)
        {
            return;
        }

        // 换到别人身上：上一发还在路上的资料作废（同一时间只留一发）
        _userCardVersion++;
        _userCardCts.Cancel();
        _userCardCts = new CancellationTokenSource();

        string secUid = _userCardSecUid;
        string name = _userCardName;
        var card = new UserHoverCard(name, string.Empty, string.Format(Strings.Get("UserCard_OpenProfile"), name), followStageBackdrop: true);
        card.SetAvatar(_userCardAvatar);

        // 卡面自己吃滚轮：弹层在独立弹出树里，舞台那层（OnStageWheelWithUserCard）收不到
        card.Root.PointerWheelChanged += OnUserCardWheel;

        card.PointerInside += inside =>
        {
            if (inside)
            {
                _userCardCloseTimer.Stop();
            }
            else
            {
                _userCardCloseTimer.Start();
            }
        };
        card.OpenProfileRequested += () =>
        {
            HideUserCard();
            OpenCommentUser(secUid, name);
        };

        if (_userCard is null)
        {
            _userCard = new Flyout { Placement = FlyoutPlacementMode.Top, ShowMode = FlyoutShowMode.Transient };

            // 卡面由内容自己画（见 UserHoverCard.BuildStageSurface）：系统浮层那圈内边距与描边让出来，
            // 否则薄纱/描边会缩在浮层自己的框里，看着像卡里套卡。样式见 App.xaml。
            if (Application.Current.Resources.TryGetValue("UserCardFlyoutPresenterStyle", out object? presenterStyle)
                && presenterStyle is Style style)
            {
                _userCard.FlyoutPresenterStyle = style;
            }

            // 代码造的弹层挂在独立顶层，不跟主窗根元素的运行期主题翻，开一次补一次
            _userCard.Opened += (_, e) => App.ApplyFlyoutTheme(_userCard, e);
        }

        // 已经开在别的头像上：先收再开，才会重新按新的锚点定位
        if (_userCard.IsOpen)
        {
            _userCard.Hide();
        }

        _userCard.Content = card.Root;

        // 锚在整张一级评论卡上、落点取卡宽一半：弹层相对评论区居中（Position 是相对锚点的 DIP）。
        // **ShowMode 必须在 options 里再写一次**：传了 FlyoutShowOptions 就以 options 为准，
        // 不写等于回到 Standard——悬停发起的浮层没有焦点可接，那一套焦点/light-dismiss 会当场把卡收掉
        // （用户实测「打开后又迅速关闭」，与音量条那条同一个坑，见 OnVolumePointerEntered）。
        Point point = UserCardPoint(anchorCard);
        MfLog.Write($"app: 资料卡 落点=({point.X:F0},{point.Y:F0}) 锚宽={anchorCard.ActualWidth:F0} 锚={anchorCard.GetType().Name}");
        _userCard.ShowAt(anchorCard, new FlyoutShowOptions
        {
            Placement = FlyoutPlacementMode.Top,
            Position = point,
            ShowMode = FlyoutShowMode.Transient,
        });

        _ = LoadUserCardProfileAsync(card, secUid);
    }

    /// <summary>
    /// 卡片的资料面：命中缓存立刻填（来回扫同一批人不必反复打接口）；没命中就一边转圈一边读一发。
    /// 卡片收了 / 换了人（代数变了）/ 控件拆了，回来的结果一律丢掉。
    /// </summary>
    private async Task LoadUserCardProfileAsync(UserHoverCard card, string secUid)
    {
        if (UserHoverCardCache.Get(secUid) is { } cached)
        {
            card.ApplyProfile(cached);
            return;
        }

        card.ShowLoading();

        int version = _userCardVersion;
        CancellationToken token = _userCardCts.Token;

        try
        {
            UserProfile profile = await Task.Run(
                () => Douyin.Feed.UserProfileOtherAsync(secUid, token), token);

            UserHoverCardCache.Remember(secUid, profile);

            if (version == _userCardVersion && !_tornDown)
            {
                card.ApplyProfile(profile);
            }
        }
        catch (OperationCanceledException)
        {
            // 卡片收了 / 换人了 / 离场了：正常路径，不必留痕
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 评论卡片资料没读到 " + ex.GetType().Name + " · " + ex.Message);
            if (version == _userCardVersion && !_tornDown)
            {
                card.ShowUnavailable();
            }
        }
    }

    /// <summary>收起资料卡（换人、面板收起、离场都走这一条）：两张表停掉，在路上的资料一并作废。</summary>
    private void HideUserCard()
    {
        _userCardOpenTimer.Stop();
        _userCardCloseTimer.Stop();
        _userCardSecUid = string.Empty;

        // 锚点一起清掉：卡片已经收了，再留着那枚元素只会挂在旧行上
        _userCardCard = null;
        _userCardHovered = null;

        // 卡片一收，还在路上的资料请求与它的结果一起作废
        _userCardVersion++;
        _userCardCts.Cancel();
        _userCardCts = new CancellationTokenSource();

        if (_userCard is { IsOpen: true })
        {
            _userCard.Hide();
        }
    }

    /// <summary>
    /// @ 按钮：先在当前光标/选区落一个裸 "@"，再把绑在输入框上的最近联系人 Flyout 打开。
    /// 面板里的候选人来自官方 <c>familiar/atlist</c>；取不到才退回本页作者。
    /// </summary>
    private async void OnCommentMentionClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown)
        {
            return;
        }

        if (CommentMentionFlyout.IsOpen)
        {
            CommentMentionFlyout.Hide();
            return;
        }

        if (!InsertCommentMentionMarker())
        {
            return;
        }

        await OpenCommentMentionFlyoutAsync();
    }

    /// <summary>
    /// 把 "@" 插到当前选区；返回 false 表示控件这拍不让改正文（已弹提示）。
    /// 插入范围记下来，选人时用同一位点把 "@" 换成 "@昵称 "。
    /// </summary>
    private bool InsertCommentMentionMarker()
    {
        try
        {
            ITextSelection selection = CommentInput.Document.Selection;
            int start = Math.Max(0, selection.StartPosition);
            int end = Math.Max(start, selection.EndPosition);
            // 先把锚点记上：SetText 会同步触发 TextChanged，自动识别那一路见到已有锚点就不再抢着开。
            _mentionInsertStart = start;
            _mentionInsertEnd = start + 1;
            CommentInput.Focus(FocusState.Programmatic);
            ITextRange range = CommentInput.Document.GetRange(start, end);
            range.SetText(TextSetOptions.None, "@");
            int caret = start + 1;
            selection.SetRange(caret, caret);
            _mentionInsertEnd = caret;
            return true;
        }
        catch (Exception ex)
        {
            _mentionInsertStart = -1;
            _mentionInsertEnd = -1;
            MfLog.Write("app: 插入 @ 符号失败 " + ex.GetType().Name + " · " + ex.Message);
            Toast("这个 @ 插不进输入框");
            return false;
        }
    }

    /// <summary>打开 @ 面板并把焦点留在输入框上；最近联系人先摆缓存、再按需刷新。</summary>
    private async Task OpenCommentMentionFlyoutAsync()
    {
        Task recent = ShowRecentCommentMentionUsersAsync();
        CommentMentionFlyout.ShowAt(CommentInput);
        FocusCommentInputAfterMentionFlyout();
        await recent;
    }

    /// <summary>
    /// 键盘自己敲出来的 "@"：光标前一枚就是它，且面板没开，就以这个位置起一个提及。
    /// 按钮插入那一路会先落下锚点，因此这里不会再把同一发 @ 当成用户键入。
    /// </summary>
    private bool TryOpenCommentMentionFromTypedAt()
    {
        if (_tornDown || _emojiInserting || CommentMentionFlyout.IsOpen || _mentionInsertStart >= 0)
        {
            return false;
        }

        CommentInput.Document.GetText(TextGetOptions.None, out string raw);
        int caret = CommentInput.Document.Selection.StartPosition;
        if (caret <= 0 || caret > raw.Length || raw[caret - 1] != '@')
        {
            return false;
        }

        _mentionInsertStart = caret - 1;
        _mentionInsertEnd = caret;
        _ = OpenCommentMentionFlyoutAsync();
        return true;
    }

    private void OnCommentMentionFlyoutOpened(object? sender, object e)
    {
        App.ApplyFlyoutTheme(sender!, e);
        FocusCommentInputAfterMentionFlyout();
    }

    private void OnCommentMentionFlyoutClosed(object? sender, object e)
    {
        StopCommentMentionSearch();
        _mentionLoadGen++;
        _mentionLoadCts?.Cancel();
        _mentionLoadCts = null;
        _mentionUsersLoading = false;
        _mentionInsertStart = -1;
        _mentionInsertEnd = -1;
    }

    private void OnCommentMentionItemClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown || sender is not FrameworkElement { Tag: ViewModels.CommentMentionCandidate candidate })
        {
            return;
        }

        int start = _mentionInsertStart;
        int end = start >= 0 ? CommentMentionTokenEnd(start) : -1;
        if (start < 0 || end < start)
        {
            ITextSelection current = CommentInput.Document.Selection;
            start = Math.Max(0, current.StartPosition);
            end = Math.Max(start, current.EndPosition);
        }

        CommentMentionFlyout.Hide();
        try
        {
            string insert = $"@{candidate.Name} ";
            ITextRange range = CommentInput.Document.GetRange(start, end);
            range.SetText(TextSetOptions.None, insert);
            int caret = start + insert.Length;
            CommentInput.Document.Selection.SetRange(caret, caret);
            _commentMentions.Add(new CommentMentionDraft(
                candidate.Name, candidate.Uid, candidate.SecUid));
            DispatcherQueue.TryEnqueue(() =>
            {
                CommentInput.Document.Selection.SetRange(caret, caret);
                CommentInput.Focus(FocusState.Programmatic);
            });
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 插入 @ 提及失败 " + ex.GetType().Name + " · " + ex.Message);
            Toast("这个 @ 插不进输入框");
        }
        finally
        {
            _mentionInsertStart = -1;
            _mentionInsertEnd = -1;
        }
    }

    /// <summary>
    /// 选中账号时要替换的终点：从 "@" 后一直吃到第一个空白。用户键入的搜索词
    /// 都在这段里，选中账号后不能让它残留在 "@新名字" 后面。
    /// </summary>
    private int CommentMentionTokenEnd(int marker)
    {
        CommentInput.Document.GetText(TextGetOptions.None, out string raw);
        if (marker >= raw.Length || raw[marker] != '@')
        {
            return -1;
        }

        int end = Math.Min(raw.Length, marker + 1);
        while (end < raw.Length
            && !char.IsWhiteSpace(raw[end])
            && raw[end] != '\r'
            && raw[end] != '\n')
        {
            end++;
        }

        return end;
    }

    /// <summary>
    /// 打开 @ 面板后把焦点还给输入框：Flyout 设了 AllowFocusOnInteraction=False，不应自己抢焦点；
    /// 这里再补一次，保证接着敲的字落在 "@" 后面。
    /// </summary>
    private void FocusCommentInputAfterMentionFlyout()
    {
        int marker = _mentionInsertStart;
        int caret = _mentionInsertEnd;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_tornDown)
            {
                return;
            }

            if (marker >= 0 && caret >= 0
                && CommentInput.Document.Selection.StartPosition <= marker)
            {
                CommentInput.Document.Selection.SetRange(caret, caret);
            }

            CommentInput.Focus(FocusState.Programmatic);
        });
    }

    /// <summary>
    /// 输入框每变一次：@ 面板开着时，按光标到 "@" 之间那段实时刷新用户。
    /// 空格表示这段提及已经结束，面板收起；删掉 "@" 或把光标移出这段也一样。
    /// </summary>
    private void UpdateCommentMentionSearchFromInput()
    {
        if (!CommentMentionFlyout.IsOpen || _mentionInsertStart < 0)
        {
            return;
        }

        if (!TryReadCommentMentionQuery(out string query))
        {
            StopCommentMentionSearch();
            CommentMentionFlyout.Hide();
            return;
        }

        if (query.Length == 0)
        {
            _ = ShowRecentCommentMentionUsersAsync();
            return;
        }

        _mentionSearchQuery = query;
        _mentionSearchGen++;
        _mentionSearchCts?.Cancel();
        _mentionLoadGen++;
        _mentionLoadCts?.Cancel();
        CommentMentionTitle.Text = "搜索用户";
        CommentMentionHint.Text = $"正在搜索“{query}”…";
        CommentMentionHint.Visibility = Visibility.Visible;
        CommentMentionEmpty.Visibility = Visibility.Collapsed;
        CommentMentionList.IsHitTestVisible = false;   // 防手快点到上一词的旧结果
        DispatcherQueueTimer timer = EnsureCommentMentionSearchTimer();
        timer.Stop();
        timer.Start();
    }

    private DispatcherQueueTimer EnsureCommentMentionSearchTimer()
    {
        if (_mentionSearchTimer is not null)
        {
            return _mentionSearchTimer;
        }

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(180);
        timer.IsRepeating = false;
        timer.Tick += OnCommentMentionSearchTick;
        _mentionSearchTimer = timer;
        return timer;
    }

    private async void OnCommentMentionSearchTick(DispatcherQueueTimer sender, object args)
    {
        string query = _mentionSearchQuery;
        if (query.Length == 0 || !CommentMentionFlyout.IsOpen)
        {
            return;
        }

        await SearchCommentMentionUsersAsync(query);
    }

    /// <summary>读光标前那段 "@输入词"；返回 false 表示已经不在有效的 @ 输入上下文里。</summary>
    private bool TryReadCommentMentionQuery(out string query)
    {
        query = string.Empty;
        if (_mentionInsertStart < 0)
        {
            return false;
        }

        CommentInput.Document.GetText(TextGetOptions.None, out string raw);
        int marker = _mentionInsertStart;
        if (marker >= raw.Length || raw[marker] != '@')
        {
            return false;
        }

        int caret = CommentInput.Document.Selection.StartPosition;
        if (caret < marker + 1)
        {
            return false;
        }

        int end = Math.Min(caret, raw.Length);
        string segment = EmojiBoxText(raw.Substring(marker + 1, end - marker - 1));
        if (segment.Length == 0)
        {
            return true;
        }

        if (segment.Any(char.IsWhiteSpace))
        {
            return false;
        }

        query = segment.Trim();
        return query.Length > 0;
    }

    private void StopCommentMentionSearch()
    {
        _mentionSearchTimer?.Stop();
        _mentionSearchCts?.Cancel();
        _mentionSearchGen++;
        _mentionSearchQuery = string.Empty;
    }

    /// <summary>
    /// 最近联系人滚到底后续页。搜索结果的接口没有游标，所以只在空搜索词、且当前是
    /// 这条视频的官方最近联系人时触发；ViewChanged 会连着来，靠 _mentionUsersLoading 挡重入。
    /// </summary>
    private void OnCommentMentionScrollChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_tornDown || _mentionUsersLoading || !_mentionUsersHasMore
            || _mentionSearchQuery.Length > 0 || !CommentMentionFlyout.IsOpen
            || _mentionUsersCache.Count == 0
            || !string.Equals(_mentionUsersFor, ItemId ?? string.Empty, StringComparison.Ordinal))
        {
            return;
        }

        double room = CommentMentionScroll.ScrollableHeight
            - CommentMentionScroll.VerticalOffset
            - CommentMentionScroll.ViewportHeight;
        if (room < 40)
        {
            _ = LoadMoreCommentMentionUsersAsync();
        }
    }

    /// <summary>查询为空时回到官方最近联系人；有缓存先摆缓存，同一页新鲜期内不重复打接口。</summary>
    private async Task ShowRecentCommentMentionUsersAsync()
    {
        StopCommentMentionSearch();
        string id = ItemId ?? string.Empty;
        bool cached = _mentionUsersFor.Length > 0 && string.Equals(_mentionUsersFor, id, StringComparison.Ordinal);
        bool fresh = cached && Environment.TickCount64 - _mentionUsersLoadedAtMs < 60_000;
        CommentMentionTitle.Text = "最近联系人";
        if (cached && _mentionUsersCache.Count > 0)
        {
            ShowCommentMentionCandidates(_mentionUsersCache, showHint: false);
        }
        else if (fresh)
        {
            ShowCommentMentionEmpty("最近联系人里还没有可提及的人");
        }
        else
        {
            ShowCommentMentionLoading();
        }

        if (fresh)
        {
            return;
        }

        await LoadCommentMentionUsersAsync(id);
    }

    /// <summary>
    /// 边打边搜：走官方 <c>api/suggest_words</c> 的 at-user 档。请求放线程池；每次键入都会取消上一发，
    /// 回来的结果再按查询词 + 代次 + 面板开合三重对账，旧结果不许盖新面板。
    /// </summary>
    private async Task SearchCommentMentionUsersAsync(string query)
    {
        if (!CommentMentionFlyout.IsOpen
            || !string.Equals(_mentionSearchQuery, query, StringComparison.Ordinal))
        {
            return;
        }

        _mentionSearchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _mentionSearchCts = cts;
        int gen = ++_mentionSearchGen;
        _mentionLoadCts?.Cancel();
        _mentionLoadGen++;

        CommentMentionTitle.Text = "搜索用户";
        CommentMentionHint.Text = $"正在搜索“{query}”…";
        CommentMentionHint.Visibility = Visibility.Visible;
        CommentMentionList.ItemsSource = null;
        CommentMentionList.Visibility = Visibility.Collapsed;
        CommentMentionEmpty.Visibility = Visibility.Collapsed;
        CommentMentionLoading.IsActive = true;
        CommentMentionLoading.Visibility = Visibility.Visible;
        try
        {
            CommentMentionUserPage page = await Task.Run(
                () => Douyin.Feed.CommentMentionSearchAsync(query, 20, cts.Token), cts.Token);
            if (_tornDown || gen != _mentionSearchGen || !CommentMentionFlyout.IsOpen
                || !string.Equals(_mentionSearchQuery, query, StringComparison.Ordinal))
            {
                return;
            }

            CommentMentionTitle.Text = "搜索结果";
            if (!page.Ok)
            {
                ShowCommentMentionEmpty("搜索联系人失败，请稍后再试");
                return;
            }

            IReadOnlyList<ViewModels.CommentMentionCandidate> candidates =
                MentionCandidatesOf(page.Items, Douyin.Feed.MyUid);
            if (candidates.Count == 0)
            {
                ShowCommentMentionEmpty("未搜索到相关用户");
                return;
            }

            ShowCommentMentionCandidates(candidates, showHint: false);
        }
        catch (OperationCanceledException)
        {
            /* 又敲了一个字/面板关了：这一发不再有人要 */
        }
        catch (Exception ex)
        {
            if (_tornDown || gen != _mentionSearchGen || !CommentMentionFlyout.IsOpen
                || !string.Equals(_mentionSearchQuery, query, StringComparison.Ordinal))
            {
                return;
            }

            MfLog.Write("app: 搜索 @ 用户失败 " + ex.GetType().Name + " · " + ex.Message);
            CommentMentionTitle.Text = "搜索结果";
            ShowCommentMentionEmpty("搜索联系人失败，请稍后再试");
        }
        finally
        {
            if (ReferenceEquals(_mentionSearchCts, cts))
            {
                _mentionSearchCts = null;
            }

            cts.Dispose();
        }
    }

    private void ShowCommentMentionLoading()
    {
        _mentionLoadGen++;
        CommentMentionList.ItemsSource = null;
        CommentMentionList.Visibility = Visibility.Collapsed;
        CommentMentionEmpty.Visibility = Visibility.Collapsed;
        CommentMentionHint.Text = "正在加载最近联系人…";
        CommentMentionHint.Visibility = Visibility.Visible;
        CommentMentionLoading.IsActive = true;
        CommentMentionLoading.Visibility = Visibility.Visible;
    }

    private void ShowCommentMentionEmpty(string message)
    {
        CommentMentionList.ItemsSource = null;
        CommentMentionList.Visibility = Visibility.Collapsed;
        CommentMentionLoading.IsActive = false;
        CommentMentionLoading.Visibility = Visibility.Collapsed;
        CommentMentionHint.Visibility = Visibility.Collapsed;
        CommentMentionEmpty.Text = message;
        CommentMentionEmpty.Visibility = Visibility.Visible;
    }

    private void ShowCommentMentionCandidates(
        IReadOnlyList<ViewModels.CommentMentionCandidate> candidates, bool showHint, string hint = "")
    {
        CommentMentionList.ItemsSource = candidates;
        CommentMentionList.Visibility = candidates.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CommentMentionList.IsHitTestVisible = true;
        CommentMentionLoading.IsActive = false;
        CommentMentionLoading.Visibility = Visibility.Collapsed;
        CommentMentionEmpty.Visibility = candidates.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        if (candidates.Count == 0)
        {
            CommentMentionEmpty.Text = "最近联系人里还没有可提及的人";
        }

        CommentMentionHint.Text = hint;
        CommentMentionHint.Visibility = showHint && hint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 官方最近联系人：<c>familiar/atlist/</c> 的 <c>user_list[]</c>。数据与 JSON 解析放线程池，
    /// UI 线程只装候选卡；换条、关面板或重开面板都会让旧回应作废（代次 + 当前 ItemId 双判）。
    /// </summary>
    private async Task LoadCommentMentionUsersAsync(string id)
    {
        _mentionLoadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _mentionLoadCts = cts;
        int gen = ++_mentionLoadGen;
        _mentionUsersLoading = true;
        if (id.Length == 0)
        {
            ShowCommentMentionFallback("这条视频的最近联系人取不到，先显示本页作者");
            _mentionUsersHasMore = false;
            _mentionUsersCursor = 0;
            if (ReferenceEquals(_mentionLoadCts, cts))
            {
                _mentionLoadCts = null;
                _mentionUsersLoading = false;
            }

            cts.Dispose();
            return;
        }

        try
        {
            CommentMentionUserPage page = await Task.Run(
                () => Douyin.Feed.CommentMentionUsersAsync(id, 0, MentionUsersPageSize, cts.Token), cts.Token);
            if (_tornDown || gen != _mentionLoadGen
                || !string.Equals(ItemId ?? string.Empty, id, StringComparison.Ordinal))
            {
                return;
            }

            if (!page.Ok)
            {
                if (_mentionUsersFor.Length > 0
                    && string.Equals(_mentionUsersFor, id, StringComparison.Ordinal)
                    && _mentionUsersCache.Count > 0)
                {
                    ShowCommentMentionCandidates(_mentionUsersCache, showHint: false);
                }
                else
                {
                    ShowCommentMentionFallback("最近联系人没加载出来，先显示本页作者");
                    _mentionUsersHasMore = false;
                    _mentionUsersCursor = 0;
                }

                return;
            }

            IReadOnlyList<ViewModels.CommentMentionCandidate> candidates =
                MentionCandidatesOf(page.Items, Douyin.Feed.MyUid);
            _mentionUsersFor = id;
            _mentionUsersCache.Clear();
            AppendCommentMentionUsers(candidates);
            _mentionUsersCursor = page.Cursor;
            _mentionUsersHasMore = page.HasMore && page.Cursor != 0;
            _mentionUsersLoadedAtMs = Environment.TickCount64;
            if (_mentionUsersCache.Count == 0)
            {
                ShowCommentMentionEmpty("最近联系人里还没有可提及的人");
                return;
            }

            ShowCommentMentionCandidates(_mentionUsersCache, showHint: false);
        }
        catch (OperationCanceledException)
        {
            /* 面板关了/换条/重开：这一发的结果不再有人要 */
        }
        catch (Exception ex)
        {
            if (_tornDown || gen != _mentionLoadGen
                || !string.Equals(ItemId ?? string.Empty, id, StringComparison.Ordinal))
            {
                return;
            }

            MfLog.Write("app: 最近联系人取不到 " + ex.GetType().Name + " · " + ex.Message);
            if (_mentionUsersFor.Length > 0
                && string.Equals(_mentionUsersFor, id, StringComparison.Ordinal)
                && _mentionUsersCache.Count > 0)
            {
                ShowCommentMentionCandidates(_mentionUsersCache, showHint: false);
            }
            else
            {
                ShowCommentMentionFallback("最近联系人没加载出来，先显示本页作者");
            }
        }
        finally
        {
            if (ReferenceEquals(_mentionLoadCts, cts))
            {
                _mentionLoadCts = null;
                _mentionUsersLoading = false;
            }

            cts.Dispose();
        }
    }

    /// <summary>
    /// 顺着最近联系人的 <c>cursor</c> 取下一页并追加，保持当前滚动位置。
    /// 游标没前进就当作到底，避免服务端原样回同一页时无限续页。
    /// </summary>
    private async Task LoadMoreCommentMentionUsersAsync()
    {
        string id = _mentionUsersFor;
        long cursor = _mentionUsersCursor;
        if (_tornDown || _mentionUsersLoading || !_mentionUsersHasMore
            || id.Length == 0 || cursor <= 0
            || _mentionSearchQuery.Length > 0 || !CommentMentionFlyout.IsOpen
            || !string.Equals(ItemId ?? string.Empty, id, StringComparison.Ordinal))
        {
            return;
        }

        _mentionLoadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _mentionLoadCts = cts;
        int gen = ++_mentionLoadGen;
        _mentionUsersLoading = true;
        CommentMentionHint.Text = "正在加载更多…";
        CommentMentionHint.Visibility = Visibility.Visible;
        try
        {
            CommentMentionUserPage page = await Task.Run(
                () => Douyin.Feed.CommentMentionUsersAsync(id, cursor, MentionUsersPageSize, cts.Token),
                cts.Token);
            if (_tornDown || gen != _mentionLoadGen || !CommentMentionFlyout.IsOpen
                || _mentionSearchQuery.Length > 0
                || !string.Equals(ItemId ?? string.Empty, id, StringComparison.Ordinal)
                || !string.Equals(_mentionUsersFor, id, StringComparison.Ordinal))
            {
                return;
            }

            if (!page.Ok)
            {
                CommentMentionHint.Text = "加载更多失败，继续滑动可重试";
                return;
            }

            IReadOnlyList<ViewModels.CommentMentionCandidate> candidates =
                MentionCandidatesOf(page.Items, Douyin.Feed.MyUid);
            AppendCommentMentionUsers(candidates);
            bool advanced = page.Cursor != cursor;
            _mentionUsersCursor = page.Cursor;
            _mentionUsersHasMore = page.HasMore && advanced;
            _mentionUsersLoadedAtMs = Environment.TickCount64;
            CommentMentionList.Visibility = Visibility.Visible;
            CommentMentionEmpty.Visibility = Visibility.Collapsed;
            CommentMentionHint.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            /* 面板关了/换了搜索词/换了视频：这一页结果不再有人要 */
        }
        catch (Exception ex)
        {
            if (_tornDown || gen != _mentionLoadGen || !CommentMentionFlyout.IsOpen
                || _mentionSearchQuery.Length > 0
                || !string.Equals(ItemId ?? string.Empty, id, StringComparison.Ordinal))
            {
                return;
            }

            MfLog.Write("app: @ 最近联系人续页失败 " + ex.GetType().Name + " · " + ex.Message);
            CommentMentionHint.Text = "加载更多失败，继续滑动可重试";
            CommentMentionHint.Visibility = Visibility.Visible;
        }
        finally
        {
            if (ReferenceEquals(_mentionLoadCts, cts))
            {
                _mentionLoadCts = null;
                _mentionUsersLoading = false;
            }

            cts.Dispose();
        }
    }

    private void AppendCommentMentionUsers(
        IReadOnlyList<ViewModels.CommentMentionCandidate> candidates)
    {
        var seen = new HashSet<string>(
            _mentionUsersCache.Select(static c => c.SecUid), StringComparer.Ordinal);
        foreach (ViewModels.CommentMentionCandidate candidate in candidates)
        {
            if (seen.Add(candidate.SecUid))
            {
                _mentionUsersCache.Add(candidate);
            }
        }
    }

    private void ShowCommentMentionFallback(string hint)
    {
        IReadOnlyList<ViewModels.CommentMentionCandidate> candidates = LocalMentionCandidates();
        if (candidates.Count > 0)
        {
            ShowCommentMentionCandidates(candidates, showHint: true, hint);
        }
        else
        {
            ShowCommentMentionEmpty("最近联系人没加载出来，这条视频也还没有可提及的作者");
        }
    }

    private static IReadOnlyList<ViewModels.CommentMentionCandidate> MentionCandidatesOf(
        IReadOnlyList<CommentMentionUser> users, string me)
    {
        var list = new List<ViewModels.CommentMentionCandidate>(users.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (CommentMentionUser user in users)
        {
            string remark = user.RemarkName.Trim();
            string name = remark.Length > 0 ? remark : user.Nickname.Trim();
            if (name.Length == 0 || user.Uid.Length == 0 || user.SecUid.Length == 0
                || (me.Length > 0 && string.Equals(user.Uid, me, StringComparison.Ordinal))
                || !seen.Add(user.SecUid))
            {
                continue;
            }

            string meta = user.Label.Trim();
            if (meta.Length == 0)
            {
                meta = remark.Length > 0 ? "备注名" : "最近联系人";
            }

            list.Add(new ViewModels.CommentMentionCandidate(
                name, user.Uid, user.SecUid,
                MentionAvatarOf(user.AvatarUrl), meta));
        }

        return list;
    }

    /// <summary>
    /// suggest_words 的 rich_sug_avatar_uri 有时不是可直接打开的绝对地址；不是 http(s) 就退回首字头像，
    /// 别让 <see cref="BitmapImage"/> 在 UI 线程上抛 Uri 格式异常。
    /// </summary>
    private static ImageSource? MentionAvatarOf(string url)
    {
        string value = url.Trim();
        if (value.StartsWith("//", StringComparison.Ordinal))
        {
            value = "https:" + value;
        }

        return value.Length > 0
            && Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? ViewModels.CommentRowViewModel.AvatarFrom(value)
            : null;
    }

    /// <summary>
    /// 官方最近联系人取不到时的兜底：视频作者 + 一级评论作者 + 已展开回复的作者。
    /// </summary>
    private IReadOnlyList<ViewModels.CommentMentionCandidate> LocalMentionCandidates()
    {
        var list = new List<ViewModels.CommentMentionCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string me = Douyin.Feed.MyUid;

        void Add(string name, string uid, string secUid, ImageSource? avatar, string meta)
        {
            name = name.Trim();
            if (name.Length == 0 || uid.Length == 0 || secUid.Length == 0
                || (me.Length > 0 && string.Equals(uid, me, StringComparison.Ordinal))
                || !seen.Add(secUid))
            {
                return;
            }

            list.Add(new ViewModels.CommentMentionCandidate(name, uid, secUid, avatar, meta));
        }

        void AddReplies(IEnumerable<ViewModels.CommentReplyRowViewModel> replies)
        {
            foreach (ViewModels.CommentReplyRowViewModel reply in replies)
            {
                Add(reply.Author, reply.AuthorUid, reply.AuthorSecUid, reply.Avatar, "评论者");
                AddReplies(reply.Children);
            }
        }

        if (_replyToReply is { } target)
        {
            Add(target.Author, target.AuthorUid, target.AuthorSecUid, target.Avatar, "正在回复");
        }

        if (_replyRootRow is { } root)
        {
            Add(root.Author, root.AuthorUid, root.AuthorSecUid, root.Avatar, "正在回复");
        }

        Add(
            Author ?? string.Empty,
            AuthorId ?? string.Empty,
            AuthorSecUid ?? string.Empty,
            ViewModels.CommentRowViewModel.AvatarFrom(Avatar ?? string.Empty),
            "视频作者");

        foreach (ViewModels.CommentRowViewModel row in CommentRows)
        {
            Add(row.Author, row.AuthorUid, row.AuthorSecUid, row.Avatar, "评论者");
            AddReplies(row.Replies);
        }

        return list;
    }

    /// <summary>
    /// 把本框里选过的 @ 人按最终发送正文重新定位。正文可能经过表情码替换与 Trim，
    /// 所以不在插入时记下标，而是在发送这一刻按 "@昵称" 顺序找回位置。
    /// </summary>
    private IReadOnlyList<CommentMentionItem> CommentMentionsOf(string text)
    {
        if (_commentMentions.Count == 0 || text.Length == 0)
        {
            return [];
        }

        var list = new List<CommentMentionItem>(_commentMentions.Count);
        var used = new HashSet<int>();
        foreach (CommentMentionDraft draft in _commentMentions)
        {
            string needle = "@" + draft.Name;
            int start = text.IndexOf(needle, StringComparison.Ordinal);
            while (start >= 0)
            {
                int end = start + needle.Length;
                if (!used.Contains(start) && (end == text.Length || !IsNameChar(text[end])))
                {
                    used.Add(start);
                    list.Add(new CommentMentionItem(start, end, draft.SecUid, draft.Uid));
                    break;
                }

                start = text.IndexOf(needle, start + 1, StringComparison.Ordinal);
            }
        }

        list.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        return list;
    }

    /// <summary>点了评论里的图片/表情包（一级卡上的按钮）：按原图地址弹大图。</summary>
    private void OnCommentImageClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string url } && url.Length > 0)
        {
            ShowCommentImage(url);
        }
    }

    /// <summary>回复卡（<see cref="ReplyCardControl"/>）里的图：卡片把原图地址抛上来。</summary>
    private void OnCommentImageTapped(object? sender, string url) => ShowCommentImage(url);

    /// <summary>弹大图：原图可能是几 MB 的长截图，这里才真正去取（缩略图早就画在卡里了）。</summary>
    private void ShowCommentImage(string url)
    {
        if (_tornDown || url.Length == 0)
        {
            return;
        }

        CommentImageViewerImage.Source = new BitmapImage(new Uri(url));
        CommentImageViewer.Visibility = Visibility.Visible;
    }

    /// <summary>点任意处/右上 × 关掉大图；顺手把位图放开（几百 KB 到几 MB，不必端着）。</summary>
    private void OnCommentImageViewerTapped(object sender, TappedRoutedEventArgs e) => HideCommentImage();

    private void OnCommentImageViewerCloseClick(object sender, RoutedEventArgs e) => HideCommentImage();

    private void HideCommentImage()
    {
        CommentImageViewer.Visibility = Visibility.Collapsed;
        CommentImageViewerImage.Source = null;
    }

    /// <summary>
    /// 正文一变就扫一遍有没有<b>外来</b>内联图元（拖到框上、粘富文本都可能带进来）。逐字敲键盘那一趟
    /// 只是读一次文本查一个字符，不贵；自己 SetText 引起的那一回由 _sweepingInlineImages 挡住，
    /// 自己插表情那一拍由 <see cref="_emojiInserting"/> 挡住（图与标签分两下落地，中途那一次读到的是半成品）。
    /// </summary>
    private void OnCommentInputTextChanged(object sender, RoutedEventArgs e)
    {
        if (_emojiInserting)
        {
            return;   // 表情正在插：图已经进来了、标签还没跟上，这时候扫就是把刚插的表情当外来图抹掉
        }

        if (_commentMentions.Count > 0)
        {
            string current = CommentBoxText();
            _commentMentions.RemoveAll(
                m => current.IndexOf("@" + m.Name, StringComparison.Ordinal) < 0);
        }

        if (!TryOpenCommentMentionFromTypedAt())
        {
            UpdateCommentMentionSearchFromInput();
        }

        _ = SweepInlineImagesAsync();
    }

    /// <summary>Enter 直接发：单行输入框里 Enter 没有别的含义。</summary>
    private void OnCommentInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && CommentMentionFlyout.IsOpen)
        {
            e.Handled = true;
            CommentMentionFlyout.Hide();
            return;
        }

        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            _ = SendCommentAsync();
        }
    }

    /// <summary>
    /// 一次退格删掉一枚表情（弹幕框与评论框共用这一手）。图（U+FFFC）与紧跟它右边那枚 1px 透明标签
    /// 是两枚字符，控件自己只会先吃掉看不见的那枚——第一下画面一动不动，看着像按键没反应。
    /// 这里只把两枚一起圈进选区、不拦事件，删交给控件走它最拿手的"选中一段再退格"：
    /// 不能自己删，SetText("") 盖不住对象字符（InsertEmojiAsync 里实测过，标签当初就是这么落到图左边的）。
    /// 挂 PreviewKeyDown：退格归控件处理，冒泡那一路轮不到实例处理器（与多行框拦 Enter 同理）。
    /// </summary>
    private void OnEmojiBoxPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Back || sender is not RichEditBox box)
        {
            return;
        }

        var selection = box.Document.Selection;
        int caret = selection.StartPosition;
        if (caret != selection.EndPosition || caret < 2)
        {
            return;   // 用户已经在选字／光标前凑不齐"图＋标签"这一对，别插手
        }

        var before = box.Document.GetRange(caret - 1, caret);
        before.GetText(TextGetOptions.None, out string head);
        if (EmojiCatalog.CodeAt(head.Length > 0 ? head[0] - EmojiTagBase : -1).Length == 0)
        {
            return;   // 左边不是表情标签：普通退格
        }

        selection.SetRange(caret - 2, caret);
    }

    /// <summary>
    /// 发评论：走 comment/publish 写链。发成功把这条插到列表头上（最新在前），不重取第一页。
    /// 回执绿只说明"这一发被接受了"——真正的到位以这条出现在服务端列表里为准；
    /// 所以状态行只如实写"发出去了"，等下次重开面板重取时对账。
    /// </summary>
    private async Task SendCommentAsync()
    {
        if (_tornDown || _commentSending)
        {
            return;
        }

        string id = ItemId ?? string.Empty;
        string rawText = CommentBoxText();
        // 正文原样发（不 Trim）：@ 提及那一路的 end 是按"@昵称"算的，网页版插入 "@昵称 " 带尾空格才发，
        // 端上校验 text_extra 区间要求 end < text.Length——Trim 掉尾空格会让 end==长度而被边缘层 403（2026-11-24 实证）。
        string text = rawText;
        string check = rawText.Trim();
        IReadOnlyList<CommentMentionItem> mentions = CommentMentionsOf(text);

        // 待发的那枚（图或表情包）：三条入口都把它放到 CommentPendingCard 上，发送这一拍才取走。
        byte[]? pendingBytes = _commentPendingBytes;
        ImSticker? pendingSticker = _commentPendingSticker;

        if (id.Length == 0)
        {
            Toast("这条还没拿到 id，评论发不了");
            return;
        }

        if (check.Length == 0 && pendingBytes is null && pendingSticker is null)
        {
            return;
        }

        if (check.Length > 200)
        {
            Toast("评论最多 200 字");
            return;
        }

        if (NoAccount)
        {
            Toast("登录之后才能发表评论");
            return;
        }

        string replyId = _replyRootRow?.Id ?? string.Empty;
        string replyToId = _replyToReply?.Id ?? string.Empty;

        _commentSending = true;
        CommentSendButton.IsEnabled = false;
        try
        {
            // 带图先走 ImageX 三跳换资源号（这一发不往账号上落东西，纯传图）。
            // 传不上去不再只弹一句就走（2026-10-28）：先自己退一档重编码再撞一次（太大/格式不对吃这一招），
            // 仍不成就把出路摆出来——话说明白并把「只发文字」上弦，10 秒内再点一次发送就只发文字。
            CommentDraftImage? draft = null;
            if (pendingBytes is not null)
            {
                SetCommentStatus("图片上传中…");
                (draft, string unote) = await UploadCommentImageWithFallbackAsync(pendingBytes, _commentPendingName);
                if (draft is null)
                {
                    SetCommentStatus(string.Empty);
                    if (!AskImageUploadFailed(unote, text.Length > 0))
                    {
                        return;     // 先不发：图和字都原地留着
                    }

                    draft = null;   // 只发文字：这一发不带资源号，正文照发（成功后照旧清待发条）
                }
            }

            // 正文照输入框里打的字带（网页版也是把框里的内容原样发），贴纸/图只是往同一发里追加那组参数。
            // 快照本次参数：若服务端要求短信验证，弹窗验证通过后用它原样重发（draft 此时已就绪）。
            _verifyRetry = new CommentVerifyRetry(id, text, replyId, replyToId, draft, pendingSticker, mentions);

            (bool ok, string cid, string note) = await Task.Run(
                () => Douyin.Feed.CommentPublishAsync(id, text,
                    CancellationToken.None, replyId, replyToId, draft, pendingSticker, mentions));
            if (_tornDown)
            {
                return;
            }

            if (ok)
            {
                // 热力图的“评论”那格：发出去一条记一条（带图/贴纸的同一发也算）。
                UsageStore.AddComment();
                _commentMentions.Clear();
                CommentInput.Document.SetText(TextSetOptions.None, string.Empty);
                ClearCommentPending();
                if (draft is not null || pendingSticker is not null)
                {
                    // 带图/带贴纸这条不本地插：评论列表回来的那枚地址才是画得出来的图，
                    // 直接重取第一页与服务端对账（网页版发完也是重取列表）。
                    // cid 要塞进 insert_ids——综合排序只给到前 200 条，刚发那枚不带它就翻不到（2026-10-27 活会话实录：
                    // 图片评论掉在第 10 页、表情包评论根本不在窗内，带上 insert_ids 才回到第一页）。
                    _commentCursor = 0;
                    await LoadCommentsAsync(true, cid);
                }
                else
                {
                    InsertCommentLocally(text, cid, mentions);
                    if (_commentTotal >= 0)
                    {
                        _commentTotal++;
                        ApplyCommentTotal();
                    }
                }

                _commentFor = id;
                _commentCache.Drop(id);   // 文本评论本地插入：这条的快照账已经旧了
                SetCommentStatus(string.Empty);
            }

            Toast(note);
        }
        finally
        {
            CommentSendButton.IsEnabled = true;
            _commentSending = false;
        }
    }

    /// <summary>评论验证事件挂在哪枚门面上（热切换时摘旧挂新，按实例对账）。</summary>
    private Contracts.IDouyinFeed? _verifyFeed;

    /// <summary>把 CommentVerifyRequired 挂到当前门面上；重复调安全。</summary>
    private void WireCommentVerifyRequired()
    {
        if (!Douyin.Attached)
        {
            return;
        }

        Contracts.IDouyinFeed feed = Douyin.Feed;
        if (ReferenceEquals(_verifyFeed, feed))
        {
            return;
        }

        if (_verifyFeed is not null)
        {
            _verifyFeed.CommentVerifyRequired -= OnCommentVerifyRequired;
        }

        _verifyFeed = feed;
        feed.CommentVerifyRequired += OnCommentVerifyRequired;
    }

    /// <summary>摘下当前挂着的评论验证事件（Unloaded 时）。</summary>
    private void UnwireCommentVerifyRequired()
    {
        if (_verifyFeed is null)
        {
            return;
        }

        _verifyFeed.CommentVerifyRequired -= OnCommentVerifyRequired;
        _verifyFeed = null;
    }

    /// <summary>宿主热切换取数后端：把评论验证事件重挂到新门面上（只在 Loaded 期间挂着）。</summary>
    private void OnBackendFeedChanged()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(OnBackendFeedChanged);
            return;
        }

        if (!IsLoaded)
        {
            return;
        }

        WireCommentVerifyRequired();
    }

    /// <summary>评论触发身份验证：封送回 UI 线程弹六格验证窗，通过后用快照原样重发。</summary>
    private void OnCommentVerifyRequired(string decisionHeader)
    {
        _ui.TryEnqueue(async () =>
        {
            // 无快照（不是本页刚发的那条）或已有一张验证窗在开：不重复弹，避免死循环
            CommentVerifyRetry? retry = _verifyRetry;
            if (retry is null || _verifyDialogOpen || XamlRoot is null)
            {
                return;
            }

            _verifyDialogOpen = true;
            _verifyRetry = null;    // 消费掉：重发那发若又被要求验证，不再弹窗
            try
            {
                var dialog = new CommentVerifyDialog(Douyin.Feed.CommentVerify, decisionHeader)
                {
                    XamlRoot = XamlRoot,
                };
                await dialog.ShowAsync();
                if (!dialog.Verified)
                {
                    Toast("身份验证没完成，评论还没发出去");
                    return;
                }

                await RetryCommentAfterVerifyAsync(retry);
            }
            catch (Exception ex)
            {
                Toast("评论验证失败：" + ex.Message);
            }
            finally
            {
                _verifyDialogOpen = false;
            }
        });
    }

    /// <summary>验证通过后原样重发那条评论，并按有无图/贴纸走与首次相同的本地落地。</summary>
    private async Task RetryCommentAfterVerifyAsync(CommentVerifyRetry retry)
    {
        SetCommentStatus("验证通过，正在重新发布…");
        (bool ok, string cid, string note) = await Task.Run(() =>
            Douyin.Feed.CommentPublishAsync(retry.Id, retry.Text, CancellationToken.None,
                retry.ReplyId, retry.ReplyToId, retry.Image, retry.Sticker, retry.Mentions));
        if (_tornDown)
        {
            return;
        }

        SetCommentStatus(string.Empty);
        if (!ok)
        {
            Toast(note);
            return;
        }

        // 验证通过后重发的这一条：第一次那发被拦下了没记，记在这里。
        UsageStore.AddComment();
        _commentMentions.Clear();
        CommentInput.Document.SetText(TextSetOptions.None, string.Empty);
        ClearCommentPending();
        if (retry.Image is not null || retry.Sticker is not null)
        {
            _commentCursor = 0;
            await LoadCommentsAsync(true, cid);
        }
        else
        {
            InsertCommentLocally(retry.Text, cid, retry.Mentions);
            if (_commentTotal >= 0)
            {
                _commentTotal++;
                ApplyCommentTotal();
            }
        }

        _commentFor = retry.Id;
        _commentCache.Drop(retry.Id);
        Toast(note);
    }

    /// <summary>
    /// 发成功后本地先插一条：一级评论插到列表头；回复插到对应一级评论的 Replies 头（未展开则展开）。
    /// 这样用户点了"回复"后立刻能在目标楼层看到自己刚发的那条。
    /// ⚠ 两档都必须把回执里的 <paramref name="cid"/> 带进行对象的 <c>Id</c>：那颗心与"回复"都按 cid 发写请求，
    /// 空 id 的行点上去直接 return——这就是"自己刚发的评论点不动赞"的根因（2026-10-27）。
    /// </summary>
    private void InsertCommentLocally(string text, string cid, IReadOnlyList<CommentMentionItem> mentions)
    {
        string meta = "刚发的";
        if (_replyRootRow is null)
        {
            var mine = new ViewModels.CommentRowViewModel(
                "我", text, meta, id: cid, mine: true, authorSecUid: Douyin.Feed.MySecUid,
                authorUid: Douyin.Feed.MyUid, mentions: mentions);
            CommentRows.Insert(0, mine);
            AnimateCommentFill([mine]);
            return;
        }

        ViewModels.CommentRowViewModel root = _replyRootRow;
        string replyToLabel = _replyToReply is null
            ? (root.Author.Length > 0 ? $"回复 @{root.Author}" : string.Empty)
            : (_replyToName.Length > 0 ? $"回复 @{_replyToName}" : string.Empty);

        var vm = new ViewModels.CommentReplyRowViewModel(
            "我", text, meta, cid, root,
            avatarUrl: "",
            replyTo: replyToLabel,
            hasChildren: false,
            isExpanded: false,
            toggle: ToggleReplyRow,
            images: null,
            sticker: null,
            like: LikeReplyRow,
            digg: 0,
            liked: false,
            buried: false,
            reply: ReplyToRow,
            bury: BuryReplyRow,
            mine: true,
            delete: DeleteReplyRow,
            authorSecUid: Douyin.Feed.MySecUid,
            authorUid: Douyin.Feed.MyUid,
            mentions: mentions);

        root.IncrementReplyTotal();
        if (!root.IsExpanded)
        {
            root.CompleteRepliesLoad();
        }

        root.Replies.Insert(0, vm);
        ClearReplyTarget();
    }

    // ── 评论带图 / 带表情包（2026-10-27）──────────────────────────────────
    // 三条发图入口照私信那一套走：命令钮开选择器、Ctrl+V、拖进来——都汇到输入框上方那枚待发图卡。
    // 表情包用的是同一组官方资源链（最近 / 收藏 / 热门 / 搜索——私信面板那四页就是这条链），点一枚也落进那枚卡。
    // 形状侧：图先走 ImageX 三跳换回资源号（见 NativeFeed.CommentUpload.cs），正文按网页版拼 image_* 四枚；
    // 表情包不传任何东西，正文拼 sticker_* 七枚，且带贴纸时 text 留空（网页版亦然）。
    // 网页版一条评论只带一张图，这里跟着它走：已经有一枚待发时，再选就顶掉它。

    // 发图钮的文件筛选（2026-11-22 用户指定）：png / webp / jpeg / pjpeg / bmp / jpg。
    // 拖拽与剪贴板文件也共用这张表；BMP 会在待发条那一步转成 JPEG（comment/publish 不认 BMP）。
    private static readonly string[] CommentImageExt = [".png", ".webp", ".jpeg", ".pjpeg", ".bmp", ".jpg"];
    private const string CommentImageExtLabel = "png / webp / jpeg / pjpeg / bmp / jpg";

    private byte[]? _commentPendingBytes;
    private string _commentPendingName = string.Empty;
    private ImSticker? _commentPendingSticker;

    private static bool CommentIsImageName(string name) =>
        CommentImageExt.Any(ext => name.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

    private async void OnCommentImagePickClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            // WinUI 3 桌面：不把本窗口的 hwnd 递给选择器，PickSingleFileAsync 直接抛 COMException。
            InitializeWithWindow.Initialize(picker,
                Microsoft.UI.Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId));
            foreach (string ext in CommentImageExt)
            {
                picker.FileTypeFilter.Add(ext);
            }

            Windows.Storage.StorageFile? file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            await StageCommentImageAsync(await CommentReadFileBytesAsync(file), file.Name);
        }
        catch (Exception ex)
        {
            Toast("选图失败：" + ex.Message);
        }
    }

    private void OnCommentPendingRemoveClick(object sender, RoutedEventArgs e) => ClearCommentPending();

    private void OnCommentComposerDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = CommentDropAccepts(e.DataView)
            ? Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy
            : Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
    }

    private async void OnCommentComposerDrop(object sender, DragEventArgs e)
        => await StageFromDataViewAsync(e.DataView);

    /// <summary>
    /// 输入框自己也要接拖放：RichEditBox 默认会把拖进来的图片文件**吃进正文**当内联图，
    /// 而官方一条评论最多一张外挂图、正文里根本不该有图。这里先它一步把图拦到待发条上。
    /// </summary>
    private void OnCommentInputDragOver(object sender, DragEventArgs e)
    {
        OnCommentComposerDragOver(sender, e);
        e.Handled = true;
    }

    private async void OnCommentInputDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        await StageFromDataViewAsync(e.DataView);
    }

    /// <summary>这堆数据里有没有能直接发的图片文件（按文件名后缀判，与待发条同一口径）。</summary>
    private bool CommentDropAccepts(Windows.ApplicationModel.DataTransfer.DataPackageView view)
    {
        try
        {
            return _commentPendingBytes is null
                && view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)
                && view.Properties.TryGetValue("FileName", out object? name)
                && name is string text && CommentIsImageName(text);
        }
        catch
        {
            return false;
        }
    }

    private async Task StageFromDataViewAsync(Windows.ApplicationModel.DataTransfer.DataPackageView view)
    {
        try
        {
            if (!view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            {
                Toast($"拖进来的不是能发的图片（收 {CommentImageExtLabel}）");
                return;
            }

            IReadOnlyList<Windows.Storage.IStorageItem> items = await view.GetStorageItemsAsync();
            foreach (Windows.Storage.IStorageItem item in items)
            {
                if (item is Windows.Storage.StorageFile file && CommentIsImageName(file.Name))
                {
                    await StageCommentImageAsync(await CommentReadFileBytesAsync(file), file.Name);
                    return;
                }
            }

            Toast($"拖进来的不是能发的图片（收 {CommentImageExtLabel}）");
        }
        catch (Exception ex)
        {
            Toast("拖放失败：" + ex.Message);
        }
    }

    /// <summary>Ctrl+V：剪贴板里是图片就先上待发条，纯文字仍交给输入框自己粘（照私信那格的判法）。</summary>
    private void OnCommentInputPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // 这一格两个口径共用一条 PreviewKeyDown：XAML 里同一枚属性不许赋值两遍（WMC0035），
        // 所以退格删表情那一手由这里转给 DanmakuInput 也在用的 <see cref="OnEmojiBoxPreviewKeyDown"/>。
        // 两不相犯：它只认 Back，这一手只认 Ctrl+V。
        OnEmojiBoxPreviewKeyDown(sender, e);

        if (e.Key != Windows.System.VirtualKey.V
            || !Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            return;
        }

        if (!CommentClipboardCarriesImage())
        {
            return;
        }

        e.Handled = true;
        _ = StageFromClipboardAsync();
    }

    private static bool CommentClipboardCarriesImage()
    {
        try
        {
            Windows.ApplicationModel.DataTransfer.DataPackageView view =
                Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();

            // 只按格式与文件名提示判，不在 UI 线程上等异步取项（私信那格也是这个口径）。
            if (view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Bitmap))
            {
                return true;
            }

            return view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)
                && view.Properties.TryGetValue("FileName", out object? name)
                && name is string text && CommentIsImageName(text);
        }
        catch
        {
            return false;
        }
    }

    private bool _sweepingInlineImages;

    /// <summary>正在往框里插表情（图先落、标签后落）。这一拍评论框那道外来图扫描别插手，
    /// 否则半成品那一次会把刚插进去的表情当外来图抹掉。</summary>
    private bool _emojiInserting;

    /// <summary>
    /// 内联图兜底（2026-10-28）。先记一句踩过的坑：WinUI 3 这份 <c>ITextRange</c> **没有** <c>GetSpecial</c>
    /// （实测元数据里没有这枚，UWP 才有），所以"已经被吃进正文的图元"取不回本体。
    /// 于是这一路改成两件事——**别让它进正文**，以及**进来了绝不带着它发**：
    ///   · 拖图到框上：框自己的 Drop 先接住，走发图钮那条外挂图通道（<see cref="OnCommentInputDrop"/>）；
    ///   · 粘富文本带图：先抠剪贴板 HTML 里那枚 img，拿到字节就同样外挂（<see cref="StageClipboardHtmlImageAsync"/>）；
    ///   · 还漏进来（Word 那种只给 RTF 图的）：把正文里的对象占位符 U+FFFC 扫掉并如实说一句。
    /// <b>自己插的官方表情不算漏进来的图</b>：表情在框里就是一张真内联图（图 + 紧跟右边那枚 1px 透明标签，
    /// 见 <see cref="InsertEmojiAsync"/>）。这一路早先按"看见 U+FFFC 就剔"办，把刚插进去的表情当场抹掉——
    /// 屏上就是"点了表情、框里没东西"。私信那格压根不在 TextChanged 上扫图，只在外来图落地时整篇写回；
    /// 这里按同一口径改成"只剔没人认领的那几枚"。
    /// </summary>
    private async Task SweepInlineImagesAsync()
    {
        if (_tornDown || _sweepingInlineImages)
        {
            return;
        }

        _sweepingInlineImages = true;
        try
        {
            CommentInput.Document.GetText(TextGetOptions.None, out string raw);
            if (raw.Length == 0 || raw.IndexOf('\uFFFC') < 0)
            {
                return;     // 正文里没有对象占位符——绝大多数这一拍就走
            }

            string kept = DropForeignInlineImages(raw);
            if (kept.Length == raw.Length)
            {
                return;     // 框里每一张图都是自己的表情：正文一个字都不动
            }

            // 外来图元已经进来了。先趁剪贴板还热着，从那段 HTML 里把图捞出来挂上待发条——
            // 这一步成了就是用户要的"框里检测到图 → 转成外挂图"。
            bool staged = await StageClipboardHtmlImageAsync();

            // 只剔外来那几枚占位符，其余原样写回；RichEditBox 末尾总挂一个段落符，写回前剪掉。
            // 整篇 SetText 会把表情图压成普通占位字符（标签照旧在，发送正文照旧带 [码]）——
            // 与私信那格同一笔代价，只有"这一轮粘进了外来图"才付。
            CommentInput.Document.SetText(TextSetOptions.None, kept.TrimEnd('\r', '\n'));

            Toast(staged
                ? "输入框里的图已挪到待发图（官方一条最多一张）"
                : "输入框里那张图不能直接发，已从正文里去掉——发图请用旁边那枚图片钮");
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 扫输入框里的图元没成功 " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            _sweepingInlineImages = false;
        }
    }

    /// <summary>剔掉"不是自己表情"的内联图占位符，其余原样留下。
    /// 认领的凭据是紧跟在图右边那枚表情标签——<see cref="InsertEmojiAsync"/> 落的正是"图 + 标签"这一对，
    /// 外来图（拖进来/粘富文本带进来的）右边跟的是普通文字或段落符。</summary>
    private static string DropForeignInlineImages(string raw)
    {
        var kept = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '\uFFFC'
                && (i + 1 >= raw.Length || EmojiCatalog.CodeAt(raw[i + 1] - EmojiTagBase).Length == 0))
            {
                continue;
            }

            kept.Append(c);
        }

        return kept.ToString();
    }

    /// <summary>
    /// 从剪贴板那段 HTML 里把图抠出来挂上待发条：data: 就地解 base64，file: 读本地文件，
    /// http(s) 走 <see cref="EmojiImage"/> 那条现成的"下载并转 PNG"链（浏览器"复制图片"给的就是这种）。
    /// 成则回 true；抠不到、下不动一律回 false，让调用方只把占位符剔掉。
    /// </summary>
    private async Task<bool> StageClipboardHtmlImageAsync()
    {
        try
        {
            string html = await Windows.ApplicationModel.DataTransfer.Clipboard.GetContent().GetHtmlFormatAsync();
            string src = CommentFirstImageSrc(html);
            if (src.Length == 0)
            {
                return false;
            }

            byte[]? bytes = null;
            if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                int comma = src.IndexOf(',');
                if (comma > 0 && src[..comma].Contains("base64", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        bytes = Convert.FromBase64String(src[(comma + 1)..]);
                    }
                    catch (FormatException)
                    {
                        bytes = null;
                    }
                }
            }
            else if (src.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(src, UriKind.Absolute, out Uri? fileUri) && fileUri.IsFile
                && File.Exists(fileUri.LocalPath))
            {
                bytes = await File.ReadAllBytesAsync(fileUri.LocalPath);
            }
            else if (src.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                bytes = await EmojiImage.LoadPngAsync(src);
            }

            if (bytes is null || bytes.Length == 0)
            {
                return false;
            }

            await StageCommentImageAsync(bytes, $"粘贴的图 {DateTimeOffset.Now:HHmmss}.png");
            return true;
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 从剪贴板 HTML 取图没成功 " + ex.GetType().Name + " · " + ex.Message);
            return false;
        }
    }

    /// <summary>抠剪贴板 HTML 里第一枚 img 的 src；那种 1x1 追踪点不当图算。</summary>
    private static string CommentFirstImageSrc(string html)
    {
        foreach (Match m in Regex.Matches(html, "<img[^>]*?src\\s*=\\s*[\"']?([^\"'\\s>]+)", RegexOptions.IgnoreCase))
        {
            string src = m.Groups[1].Value.Trim();
            if (src.Length > 0 && !src.StartsWith("data:image/gif", StringComparison.OrdinalIgnoreCase))
            {
                return src;
            }
        }

        return string.Empty;
    }

    private async Task StageFromClipboardAsync()
    {
        try
        {
            Windows.ApplicationModel.DataTransfer.DataPackageView view =
                Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();

            if (view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            {
                IReadOnlyList<Windows.Storage.IStorageItem> items = await view.GetStorageItemsAsync();
                foreach (Windows.Storage.IStorageItem item in items)
                {
                    if (item is Windows.Storage.StorageFile file && CommentIsImageName(file.Name))
                    {
                        await StageCommentImageAsync(await CommentReadFileBytesAsync(file), file.Name);
                        return;
                    }
                }
            }

            if (view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Bitmap))
            {
                using Windows.Storage.Streams.IRandomAccessStream raw =
                    await (await view.GetBitmapAsync()).OpenReadAsync();
                byte[] bytes = await CommentReadBytesAsync(raw);
                await StageCommentImageAsync(bytes, $"剪贴板图片 {DateTimeOffset.Now:HHmmss}.jpg");
                return;
            }

            Toast("剪贴板里没有能发的图");
        }
        catch (Exception ex)
        {
            Toast("粘图没成功：" + ex.Message);
        }
    }

    /// <summary>把一张图摆进输入框上方那枚待发卡（图先解成缩略，解不了也不拦着发）。</summary>
    private async Task StageCommentImageAsync(byte[] data, string name)
    {
        if (data.Length == 0)
        {
            Toast("这张图是空的");
            return;
        }

        _textOnlyArmed = false;     // 换了一张图，上一张留下的"只发文字"弦就作废
        // 兜底（2026-10-28 补全）：超大图与 BMP 先本地重编码成 JPEG 再上。
        // BMP 必须转（comment/publish 不认 BMP）；转不出来就明确拒发，别把原 BMP 直接送进上传链。
        bool isBmp = data.Length > 1 && data[0] == (byte)'B' && data[1] == (byte)'M';
        if (data.Length > CommentImageSoftMaxBytes || isBmp)
        {
            (byte[] shrunk, uint edge) = await CommentShrinkAsync(data, forceJpeg: isBmp);
            if (isBmp && edge == 0)
            {
                Toast("这张 BMP 无法转换成可发送的图片，换一张试试");
                return;
            }

            if (edge > 0)
            {
                MfLog.Write($"app: 评论图重编码 {data.Length / 1024}KB → {shrunk.Length / 1024}KB"
                    + $"（最长边 {edge} · {name}）");
                data = shrunk;
                name = Path.GetFileNameWithoutExtension(name) + ".jpg";
                isBmp = false;
            }
        }

        if (data.Length > CommentImageHardMaxBytes)
        {
            // 阶梯全走完还是压不进硬上限（多半是压根解不开的图）：如实说清楚差多少，别让人以为按了没反应
            Toast($"图片太大（{data.Length / 1024 / 1024}MB，上限 {CommentImageHardMaxBytes / 1024 / 1024}MB），"
                + "本机压不动它，换一张试试");
            return;
        }

        if (_commentPendingBytes is not null || _commentPendingSticker is not null)
        {
            // 官方一条最多一枚，这里也不堆：换图就说换成这张，别让人以为两张都在发
            Toast("已经有一枚待发的图，换成这张了");
        }

        _commentPendingSticker = null;
        _commentPendingBytes = data;
        _commentPendingName = name;
        CommentPendingName.Text = name;
        CommentPendingSize.Text = $"{data.Length / 1024:N0} KB · 点发送发出";
        CommentPendingThumb.Source = await CommentDecodeToLocalAsync(data);
        CommentPendingCard.Visibility = Visibility.Visible;
    }

    /// <summary>评论图的硬上限：官方那口也没给更大的余地，20MB 以上一律先试重编码再拒。</summary>
    private const long CommentImageHardMaxBytes = 20 * 1024 * 1024;

    /// <summary>
    /// 软目标：官方没写数字，实测几 MB 以内一次直传很稳，所以超过这个数就先往下压，
    /// 而不是等到 20MB 那条硬线才动手——真撞上"服务端嫌大"的往往就是三五 MB 的长截图。
    /// </summary>
    private const long CommentImageSoftMaxBytes = 3 * 1024 * 1024;

    /// <summary>重编码阶梯：一档压不到软目标就退一档，最后一档 720 足够看清聊天里的一张图。</summary>
    private static readonly uint[] CommentImageEdgeLadder = [2048, 1600, 1200, 900, 720];

    /// <summary>重编码后允许的最长边（超过就等比缩）：截图/照片 2048 足够看清，字节数能掉一个量级。</summary>
    private const uint CommentImageMaxEdge = 2048;

    /// <summary>
    /// 沿阶梯往下压，压进 <see cref="CommentImageSoftMaxBytes"/> 就收手；一路都压不动就回最小的那枚
    /// （调用方自己拿硬上限判该不该拒）。解不开图时原样退回，字节数不变。
    /// <paramref name="forceJpeg"/> 只给 BMP 用：服务端不认 BMP，哪怕 JPEG 比原文件大也要换；
    /// 一张都没编码成功时 <c>Edge</c> 仍是 0，调用方据此拒发。
    /// </summary>
    private static async Task<(byte[] Data, uint Edge)> CommentShrinkAsync(byte[] data, bool forceJpeg = false)
    {
        byte[] best = data;
        uint bestEdge = 0;
        foreach (uint edge in CommentImageEdgeLadder)
        {
            byte[]? shot = await CommentReencodeJpegAsync(data, edge);
            if (shot is null || shot.Length == 0)
            {
                break;      // 解不开/编不出：再退档也没意义
            }

            if ((forceJpeg && bestEdge == 0) || shot.Length < best.Length)
            {
                (best, bestEdge) = (shot, edge);
            }

            if (best.Length <= CommentImageSoftMaxBytes)
            {
                return (best, edge);
            }
        }

        return (best, bestEdge);
    }

    /// <summary>
    /// 传图这一发带一档自愈：第一次没上去就把图退到最长边 1200 重编码再撞一次，
    /// 压不动（或压完反而更大）就不白撞第二回。两次都不成才回 null，话术里把两回的判决都写上。
    /// </summary>
    private async Task<(CommentDraftImage? Draft, string Note)> UploadCommentImageWithFallbackAsync(
        byte[] data, string name)
    {
        (CommentDraftImage? draft, string note) = await Douyin.Feed.CommentUploadImageAsync(
            data, name, CancellationToken.None);
        if (draft is not null)
        {
            return (draft, note);
        }

        byte[]? smaller = await CommentReencodeJpegAsync(data, 1200);
        if (smaller is null || smaller.Length == 0 || smaller.Length >= data.Length)
        {
            return (null, note);
        }

        MfLog.Write($"app: 评论图第一发没上去（{ShortenNote(note)}）· 压到 {smaller.Length / 1024}KB 再试");
        SetCommentStatus("图片压小后重传…");
        (CommentDraftImage? retry, string retryNote) = await Douyin.Feed.CommentUploadImageAsync(
            smaller, Path.GetFileNameWithoutExtension(name) + ".jpg", CancellationToken.None);
        return retry is not null
            ? (retry, retryNote)
            : (null, $"{note}；压到 {smaller.Length / 1024}KB 仍没上去：{retryNote}");
    }

    private bool _textOnlyArmed;
    private DateTimeOffset _textOnlyArmedAt = DateTimeOffset.MinValue;

    /// <summary>
    /// 图传不上去时给人的一条出路（不用 ContentDialog，理由见 <see cref="DeleteCommentAsync"/> 里那段实测）。
    /// 有正文：第一下只把话说明白并把"只发文字"上弦，10 秒内再点一次发送就真只发文字；
    /// 没正文（纯图那一式）发了就是空评论，所以只把该怎么办说清楚。回 true 表示这一次只发文字。
    /// </summary>
    private bool AskImageUploadFailed(string note, bool hasText)
    {
        if (!hasText)
        {
            _textOnlyArmed = false;
            MfLog.Write("app: 图片没传上去（纯图）· " + ShortenNote(note));
            Toast("图片发送失败");
            return false;
        }

        bool armed = _textOnlyArmed && DateTimeOffset.Now - _textOnlyArmedAt < TimeSpan.FromSeconds(10);
        _textOnlyArmed = !armed;
        _textOnlyArmedAt = DateTimeOffset.Now;
        if (!armed)
        {
            MfLog.Write("app: 图片没传上去（有正文）· " + ShortenNote(note));
            Toast("图片发送失败");
        }

        return armed;
    }

    /// <summary>判决话术有时整段是服务端原文，塞进 Toast/对话框前剪短，别把界面撑破。</summary>
    private static string ShortenNote(string note)
    {
        string one = note.ReplaceLineEndings(" ").Trim();
        return one.Length <= 90 ? one : one[..90] + "…";
    }

    /// <summary>
    /// 把任意能解开的图重编码成 JPEG（必要时等比缩到 <paramref name="maxEdge"/>）。
    /// 解不开/编不出回 null——调用方自己决定是"用原字节"还是"如实拒"。
    /// GIF 不走这条路（重编码会把动画编没），只在超大时才被叫到。
    /// </summary>
    private static async Task<byte[]?> CommentReencodeJpegAsync(byte[] data, uint maxEdge = CommentImageMaxEdge)
    {
        try
        {
            using InMemoryRandomAccessStream src = new();
            await src.WriteAsync(data.AsBuffer());
            src.Seek(0);
            BitmapDecoder dec = await BitmapDecoder.CreateAsync(src);

            uint w = dec.PixelWidth;
            uint h = dec.PixelHeight;
            if (w == 0 || h == 0)
            {
                return null;
            }

            double scale = Math.Min(1d, (double)maxEdge / Math.Max(w, h));
            uint nw = Math.Max(1u, (uint)Math.Round(w * scale));
            uint nh = Math.Max(1u, (uint)Math.Round(h * scale));

            byte[] pixels = await CommentGetPixelsAsync(dec, nw, nh);
            using InMemoryRandomAccessStream dst = new();
            BitmapEncoder enc = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, dst);
            enc.SetPixelData(BitmapPixelFormat.Rgba8, BitmapAlphaMode.Ignore, nw, nh, 96, 96, pixels);
            await enc.FlushAsync();

            dst.Seek(0);
            return await CommentReadBytesAsync(dst);
        }
        catch (Exception ex)
        {
            // 解码器抛的多半是这张图本身解不动（损坏/格式没带解码扩展），如实记一笔
            MfLog.Write("app: 评论图重编码失败 " + ex.GetType().Name + " · " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 取解码后的像素。走 <c>GetPixelDataAsync</c>（老库的 <c>SoftwareBitmap</c> 转换在 WinUI 3 这版上不稳，
    /// 且 RGBA/BGRA 会跟着平台字节序变，这里固定要 Rgba8）。
    /// </summary>
    private static async Task<byte[]> CommentGetPixelsAsync(BitmapDecoder dec, uint width, uint height)
    {
        BitmapTransform transform = new()
        {
            ScaledWidth = width,
            ScaledHeight = height,
            InterpolationMode = BitmapInterpolationMode.Fant,
        };
        PixelDataProvider provider = await dec.GetPixelDataAsync(
            BitmapPixelFormat.Rgba8, BitmapAlphaMode.Ignore, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        return provider.DetachPixelData();
    }

    /// <summary>把一枚表情包摆进同一枚待发卡（网页版带贴纸就没有正文，这里也不带文字）。</summary>
    private void StageCommentSticker(ViewModels.StickerItem item)
    {
        _commentPendingBytes = null;
        _commentPendingName = string.Empty;
        _commentPendingSticker = item.Sticker;
        CommentPendingName.Text = item.DisplayName;
        CommentPendingSize.Text = "表情包 · 点发送发出";
        CommentPendingThumb.Source = item.Image;
        CommentPendingCard.Visibility = Visibility.Visible;

        // 面板由控件自己收（它知道自己挂在哪枚钮上）。
    }

    private void ClearCommentPending()
    {
        _commentPendingBytes = null;
        _commentPendingName = string.Empty;
        _commentPendingSticker = null;
        CommentPendingThumb.Source = null;
        CommentPendingCard.Visibility = Visibility.Collapsed;
    }

    private static async Task<byte[]> CommentReadFileBytesAsync(Windows.Storage.StorageFile file)
    {
        Windows.Storage.Streams.IBuffer buffer = await Windows.Storage.FileIO.ReadBufferAsync(file);
        return buffer.ToArray();
    }

    private static async Task<byte[]> CommentReadBytesAsync(Windows.Storage.Streams.IRandomAccessStream stream)
    {
        using var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)stream.Size);
        byte[] bytes = new byte[stream.Size];
        reader.ReadBytes(bytes);
        return bytes;
    }

    private static async Task<ImageSource?> CommentDecodeToLocalAsync(byte[] data)
    {
        try
        {
            using var ms = new InMemoryRandomAccessStream();
            await ms.WriteAsync(data.AsBuffer());
            ms.Seek(0);
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(ms);
            return bmp;
        }
        catch
        {
            return null;   // 解不了也不拦着发，名字与大小照样列全
        }
    }

    // ── 评论区表情面板：面板本体在共享控件 CommentEmojiPicker 里（形态与私信那枚逐项对齐）。
    //    这里只接两件事：表情插到评论光标处、贴纸交出去暂存。面板的取数/页签/搜索/收藏/改名/记忆都在控件那头。

    /// <summary>表情：走原来那根插入链（真图 + 1px 透明标签），目标还是评论输入框。</summary>
    private void OnCommentEmojiPicked(object? sender, EmojiItem emoji) => _ = InsertEmojiAsync(emoji, CommentInput);

    /// <summary>贴纸：<b>这里不发送</b>——交进与本地图片共用的那张待发卡，等用户点发送（控件自己收面板）。</summary>
    private void OnCommentStickerPicked(object? sender, ViewModels.StickerItem item) => StageCommentSticker(item);
}
