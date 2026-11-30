using WinDouYin.Memory;
using WinDouYin.ViewModels;

namespace WinDouYin.Service;

/// <summary>
/// 一套评论快照：行对象 + 游标 + 总数 + 滚动位置。行里攥着已解码的 BitmapImage，
/// 取回来直接铺列表即可，不用重发 comment/list，也不用重铺骨架。
/// </summary>
internal sealed record CommentSnapshot(
    string ItemId,
    List<CommentRowViewModel> Rows,
    long Cursor,
    bool HasMore,
    int Total,
    double ScrollOffset,
    long Bytes,
    long StoredAtMs,
    int Epoch);

/// <summary>
/// 评论快照缓存（每个舞台一份，挂在 <c>MfStageControl</c> 上）。
///
/// 为什么不做成全局静态字典：<see cref="CommentRowViewModel"/> 里的赞/踩/回复/删除是 Action 委托，
/// 抓着舞台实例；全局缓存会把已经销毁的舞台连同视觉树一起钉住。舞台没了，这份缓存跟着没了。
///
/// 删除逻辑跟着设置页「内存占用」三档走（读 <see cref="MemoryGovernor.Budget"/>）：
/// 省内存 4MB / 1 套，均衡 12MB / 3 套，宽松 24MB / 6 套；水位 high 上限减半，severe 全清。
/// 计时口径只算解码位图 + 每行 1KB 的对象开销，头像不计——头像走全局 256 人 LRU，跨视频共用。
/// </summary>
internal sealed class CommentSnapshotCache
{
    private const long Mb = 1024 * 1024;

    /// <summary>评论会变（新评论/删除/排序），缓存留太久不如重取。</summary>
    private const int TtlMs = 15 * 60 * 1000;

    /// <summary>预取只留最近两条（下一条/上一条各一份就够）；它是整页 JSON，不占缓存预算。</summary>
    private const int PrefetchMax = 2;

    /// <summary>预取结果等太久也会变旧；一般几秒到几分钟内就会被用掉。</summary>
    private const int PrefetchTtlMs = 10 * 60 * 1000;

    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<CommentSnapshot>> _byId = new(StringComparer.Ordinal);
    private readonly LinkedList<CommentSnapshot> _lru = new();

    /// <summary>
    /// 预取页：只放准备好但还没上场的第一页（行 VM 已建，图片/头像的 BitmapImage 尚未解码）。
    /// **不 Charge、不计入 _bytes/档位上限**——用户要求预取不占快照缓存的预算。
    /// </summary>
    private readonly Dictionary<string, CommentSnapshot> _prefetch = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _prefetchOrder = new();

    private long _bytes;
    private int _epoch = CommentSnapshotCacheHub.Epoch;

    public CommentSnapshotCache() => CommentSnapshotCacheHub.Register(this);

    /// <summary>这一档允许的「每舞台」上限。两个舞台各一份，全局约为 8 / 24 / 48MB。</summary>
    public static (long CapBytes, int MaxSets) TierCaps()
    {
        MemoryBudget budget = MemoryGovernor.Budget;
        if (budget.TotalBytes <= MemoryBudget.Low.TotalBytes)
        {
            return (4 * Mb, 1);
        }

        if (budget.TotalBytes >= MemoryBudget.High.TotalBytes)
        {
            return (24 * Mb, 6);
        }

        return (12 * Mb, 3);
    }

    /// <summary>这条已经有正经快照（访问过、可能带滚动位置）；预取就先不做了。</summary>
    public bool HasSnapshot(string itemId)
    {
        lock (_gate)
        {
            return _byId.ContainsKey(itemId);
        }
    }

    /// <summary>这条已经预取好（或正在等预取完成）？由舞台自己的进行中账去重。</summary>
    public bool HasPrefetch(string itemId)
    {
        lock (_gate)
        {
            return _prefetch.ContainsKey(itemId);
        }
    }

    /// <summary>把一套评论收进缓存。单套就超过这一档上限的直接不收（避免为了它挤掉几条普通视频）。</summary>
    public void Store(CommentSnapshot snapshot)
    {
        if (snapshot.Rows.Count == 0)
        {
            return;
        }

        (long cap, _) = TierCaps();
        bool tooBig = snapshot.Bytes > cap;
        lock (_gate)
        {
            int epoch = CommentSnapshotCacheHub.Epoch;
            if (epoch != _epoch)
            {
                _epoch = epoch;
                ClearLocked("换号");
            }

            // 同一条的旧快照无论如何都过期了：新的收不下（超上限）也要把旧的丢掉，
            // 否则下一次回来会还原出一份比刚才看到的更旧的账。
            DropLocked(snapshot.ItemId, "同条替换");
            DropPrefetchLocked(snapshot.ItemId);   // 正经快照（含更多页/滚动位置）取代预取页
            if (!tooBig)
            {
                LinkedListNode<CommentSnapshot> node = _lru.AddFirst(snapshot);
                _byId[snapshot.ItemId] = node;
                _bytes += snapshot.Bytes;

                // 记账放在同一把锁里：否则这一拍可能被后台 Trim 先淘汰（Release 被夹到 0），
                // 随后这发 Charge 又记上一笔，账就永远多出一套的字节。
                MemoryGovernor.Charge(MemoryZone.Image, snapshot.Bytes);
            }
        }

        if (tooBig)
        {
            MfLog.Write($"app: 评论缓存跳过 {Clip(snapshot.ItemId)} · {snapshot.Rows.Count}条 {MbText(snapshot.Bytes)} 超单套上限 {MbText(cap)}");
            return;
        }

        TrimIfNeeded();
        MfLog.Write($"app: 评论缓存存 {Clip(snapshot.ItemId)} · {snapshot.Rows.Count}条 {MbText(snapshot.Bytes)}"
            + $" · 本舞台共 {SnapshotText()}");
    }

    /// <summary>命中就取走：取出即变成活跃集（回到列表显示），不再受缓存上限约束。</summary>
    public bool TryTake(string itemId, out CommentSnapshot? snapshot)
    {
        TrimIfNeeded();

        CommentSnapshot taken;
        lock (_gate)
        {
            snapshot = null;
            if (!_byId.TryGetValue(itemId, out LinkedListNode<CommentSnapshot>? node))
            {
                return false;
            }

            if (node.Value.Epoch != CommentSnapshotCacheHub.Epoch)
            {
                EvictLocked(node, "换号");
                return false;
            }

            taken = node.Value;
            snapshot = taken;
            RemoveLocked(node);
        }

        MfLog.Write($"app: 评论缓存命中 {Clip(itemId)} · {taken.Rows.Count}条 {MbText(taken.Bytes)}"
            + $" · 回跳 {taken.ScrollOffset:F0}px · 余 {SnapshotText()}");
        return true;
    }

    /// <summary>某条视频的评论有写入（发布/删除/置顶重取）或要重取第一页时作废它的快照与预取。</summary>
    public void Drop(string itemId)
    {
        lock (_gate)
        {
            DropLocked(itemId, "写入作废");
            DropPrefetchLocked(itemId);
        }
    }

    /// <summary>
    /// 收一页预取（只做第一页）。预取不 Charge、不占 <see cref="TierCaps"/> 的预算，
    /// 只按条数/时效自然淘汰；舞台下一次要这条评论时直接取走铺行。
    /// </summary>
    public void PutPrefetch(CommentSnapshot snapshot)
    {
        if (snapshot.Rows.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (snapshot.Epoch != CommentSnapshotCacheHub.Epoch)
            {
                return;
            }

            DropPrefetchLocked(snapshot.ItemId);
            _prefetch[snapshot.ItemId] = snapshot;
            _prefetchOrder.AddFirst(snapshot.ItemId);
            PrunePrefetchLocked(Environment.TickCount64);
        }

        MfLog.Write($"app: 评论预取 {Clip(snapshot.ItemId)} · {snapshot.Rows.Count}条 · 首页游标 {snapshot.Cursor}");
    }

    /// <summary>取走一页预取；取出即上场（或等面板打开），之后不再按预取记账。</summary>
    public bool TryTakePrefetch(string itemId, out CommentSnapshot? snapshot)
    {
        CommentSnapshot? found = null;
        lock (_gate)
        {
            if (!_prefetch.TryGetValue(itemId, out found))
            {
                snapshot = null;
                return false;
            }

            DropPrefetchLocked(itemId);
            if (found.Epoch != CommentSnapshotCacheHub.Epoch
                || Environment.TickCount64 - found.StoredAtMs > PrefetchTtlMs)
            {
                snapshot = null;
                return false;
            }
        }

        snapshot = found;
        MfLog.Write($"app: 评论预取命中 {Clip(itemId)} · {found.Rows.Count}条 · 首页");
        return true;
    }

    /// <summary>只清预取（不动正经快照）。</summary>
    public void DropPrefetch(string itemId)
    {
        lock (_gate)
        {
            DropPrefetchLocked(itemId);
        }
    }

    /// <summary>全局一拍：档位换了、水位高了、换号了都在这收。</summary>
    public void TrimIfNeeded()
    {
        lock (_gate)
        {
            int epoch = CommentSnapshotCacheHub.Epoch;
            if (epoch != _epoch)
            {
                _epoch = epoch;
                ClearLocked("换号");
            }

            (long cap, int maxSets) = TierCaps();
            // 有真实进程读数时才按水位收缩（启动早期没读数，别拿缓存记账自己吓自己）
            if (MemoryGovernor.ProcessAware)
            {
                if (MemoryGovernor.Severe)
                {
                    cap = 0;
                }
                else if (MemoryGovernor.UnderPressure)
                {
                    cap /= 2;
                }
            }

            long now = Environment.TickCount64;
            PrunePrefetchLocked(now);   // 预取不占预算，只按自己的条数/时效收
            for (LinkedListNode<CommentSnapshot>? node = _lru.Last; node is not null;)
            {
                LinkedListNode<CommentSnapshot>? previous = node.Previous;
                if (now - node.Value.StoredAtMs > TtlMs)
                {
                    EvictLocked(node, "过期");
                }

                node = previous;
            }

            while (_lru.Last is { } tail && (_bytes > cap || _lru.Count > maxSets))
            {
                EvictLocked(tail, _bytes > cap ? "超上限" : "套数上限");
            }
        }
    }

    /// <summary>换号时由 Hub 统一叫：旧号的赞态/删除按钮不能带到新号。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            ClearLocked("换号");
        }
    }

    /// <summary>
    /// 一套快照大约占多少字节：每行 1KB（正文/VM/委托）＋ 评论图/表情包的解码面。
    /// 头像不计，避免和全局头像 LRU 重复记账。
    /// </summary>
    public static long EstimateBytes(IEnumerable<CommentRowViewModel> rows)
    {
        long total = 0;
        foreach (CommentRowViewModel row in rows)
        {
            total += 1024;
            foreach (CommentImageViewModel image in row.Images)
            {
                total += image.DecodedBytes;
            }

            if (row.Sticker is { } sticker)
            {
                total += sticker.DecodedBytes;
            }

            foreach (CommentReplyRowViewModel reply in row.Replies)
            {
                total += ReplyBytes(reply);
            }
        }

        return total;
    }

    private static long ReplyBytes(CommentReplyRowViewModel reply)
    {
        long total = 1024;
        foreach (CommentImageViewModel image in reply.Images)
        {
            total += image.DecodedBytes;
        }

        if (reply.Sticker is { } sticker)
        {
            total += sticker.DecodedBytes;
        }

        foreach (CommentReplyRowViewModel child in reply.Children)
        {
            total += ReplyBytes(child);
        }

        return total;
    }

    private void EvictLocked(LinkedListNode<CommentSnapshot> node, string why)
    {
        CommentSnapshot snapshot = node.Value;
        RemoveLocked(node);
        MfLog.Write($"app: 评论缓存淘汰 {Clip(snapshot.ItemId)} · {snapshot.Rows.Count}条 {MbText(snapshot.Bytes)} · {why}");
    }

    private void DropLocked(string itemId, string why)
    {
        if (_byId.TryGetValue(itemId, out LinkedListNode<CommentSnapshot>? node))
        {
            EvictLocked(node, why);
        }
    }

    private void ClearLocked(string why)
    {
        while (_lru.First is { } node)
        {
            EvictLocked(node, why);
        }

        _prefetch.Clear();
        _prefetchOrder.Clear();
    }

    /// <summary>预取的自我淘汰：只按 TTL 与条数，不参与档位/水位算账。</summary>
    private void PrunePrefetchLocked(long now)
    {
        for (LinkedListNode<string>? node = _prefetchOrder.Last; node is not null;)
        {
            LinkedListNode<string>? previous = node.Previous;
            if (!_prefetch.TryGetValue(node.Value, out CommentSnapshot? snapshot)
                || now - snapshot.StoredAtMs > PrefetchTtlMs)
            {
                DropPrefetchLocked(node.Value);
            }

            node = previous;
        }

        while (_prefetchOrder.Count > PrefetchMax && _prefetchOrder.Last is { } tail)
        {
            DropPrefetchLocked(tail.Value);
        }
    }

    private void DropPrefetchLocked(string itemId)
    {
        if (!_prefetch.Remove(itemId))
        {
            return;
        }

        for (LinkedListNode<string>? node = _prefetchOrder.First; node is not null; node = node.Next)
        {
            if (string.Equals(node.Value, itemId, StringComparison.Ordinal))
            {
                _prefetchOrder.Remove(node);
                break;
            }
        }
    }

    /// <summary>摘掉一个快照并还账（不写日志，日志由调用方按语义写）。</summary>
    private void RemoveLocked(LinkedListNode<CommentSnapshot> node)
    {
        _lru.Remove(node);
        _byId.Remove(node.Value.ItemId);
        _bytes -= node.Value.Bytes;
        if (_bytes < 0)
        {
            _bytes = 0;
        }

        MemoryGovernor.Release(MemoryZone.Image, node.Value.Bytes);
    }

    private string SnapshotText()
    {
        lock (_gate)
        {
            return $"{_lru.Count}套 {(long)_bytes / Mb}MB";
        }
    }

    private static string Clip(string id) => id.Length > 12 ? id[..8] + "…" : id;

    private static string MbText(long bytes) => (bytes / (double)Mb).ToString("F1") + "MB";
}

/// <summary>
/// 所有舞台的评论快照缓存登记处：只持弱引用，不把已销毁的舞台钉住。
/// <see cref="MemoryHost"/> 的 10 秒一拍叫 <see cref="TrimAll"/>；换号叫 <see cref="BumpEpoch"/>。
/// </summary>
internal static class CommentSnapshotCacheHub
{
    private static readonly object Gate = new();
    private static readonly List<WeakReference<CommentSnapshotCache>> Caches = [];
    private static int _epoch;

    public static int Epoch => Volatile.Read(ref _epoch);

    public static void Register(CommentSnapshotCache cache)
    {
        lock (Gate)
        {
            PruneLocked();
            Caches.Add(new WeakReference<CommentSnapshotCache>(cache));
        }
    }

    /// <summary>档位/水位/换号的统一收敛点：每 10 秒由 <see cref="MemoryHost"/> 叫一次。</summary>
    public static void TrimAll()
    {
        CommentSnapshotCache?[] live;
        lock (Gate)
        {
            PruneLocked();
            live = new CommentSnapshotCache?[Caches.Count];
            for (int i = 0; i < Caches.Count; i++)
            {
                live[i] = Caches[i].TryGetTarget(out CommentSnapshotCache? target) ? target : null;
            }
        }

        foreach (CommentSnapshotCache? cache in live)
        {
            cache?.TrimIfNeeded();
        }
    }

    /// <summary>换号/退出登录：代次 +1，旧代快照在下一拍 Trim / 下一次命中时丢。</summary>
    public static void BumpEpoch()
    {
        Interlocked.Increment(ref _epoch);
        TrimAll();
    }

    private static void PruneLocked()
    {
        for (int i = Caches.Count - 1; i >= 0; i--)
        {
            if (!Caches[i].TryGetTarget(out _))
            {
                Caches.RemoveAt(i);
            }
        }
    }
}
