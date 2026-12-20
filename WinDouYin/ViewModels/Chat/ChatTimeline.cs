using WinDouYin.Contracts;

namespace WinDouYin.ViewModels.Chat;

/// <summary>
/// 当前聊天窗口的唯一消息账本。旧代码里的 <c>_chatMessages</c> 只是它的可变视图；
/// 去重、排序、首屏拼接和增量合并统一从这里走，避免每个入口各写一套比较规则。
/// </summary>
internal sealed class ChatTimeline
{
    internal List<ImMessage> Items { get; } = [];

    public int Count => Items.Count;

    public ImMessage[] Snapshot() => [.. Items];

    public void Reset(IEnumerable<ImMessage> messages)
    {
        Items.Clear();
        Items.AddRange(messages);
        Items.Sort(ImMessageOrder.Compare);
    }

    /// <summary>关闭会话后释放消息账本，并把 List 的内部容量一并缩回，避免大历史清空后仍占着数组。</summary>
    public void Release()
    {
        Items.Clear();
        Items.TrimExcess();
    }

    public void Append(IEnumerable<ImMessage> messages)
    {
        foreach (ImMessage message in messages)
        {
            if (message.ServerId <= 0 || Items.All(m => m.ServerId != message.ServerId))
            {
                Items.Add(message);
            }
        }

        Items.Sort(ImMessageOrder.Compare);
    }

    public bool Insert(ImMessage message)
    {
        for (int i = 0; i < Items.Count; i++)
        {
            if (ImMessageOrder.Compare(Items[i], message) > 0)
            {
                Items.Insert(i, message);
                return true;
            }
        }

        Items.Add(message);
        return false;
    }

    public bool Remove(ImMessage message) => Items.Remove(message);

    public long OldestSortUs()
    {
        long oldest = 0;
        foreach (ImMessage message in Items)
        {
            if (message.SortUs > 0 && (oldest == 0 || message.SortUs < oldest))
            {
                oldest = message.SortUs;
            }
        }

        return oldest;
    }

    public long NewestSortUs()
    {
        long newest = 0;
        foreach (ImMessage message in Items)
        {
            if (message.SortUs > newest)
            {
                newest = message.SortUs;
            }
        }

        return newest;
    }

    /// <summary>
    /// 首屏合并影子库与 IM 已缓存消息。两边没有 server_id 交集时，不在“昨天的影子库”
    /// 和“今天的 IM 快照”之间硬拼一屏；优先显示与当前会话 LastSortUs 对得上的 IM 最新段。
    /// </summary>
    public static (List<ImMessage> Messages, bool LiveOnly) MergeBootstrap(
        IReadOnlyList<ImMessage> shadow,
        IReadOnlyList<ImMessage> live,
        long conversationLastSortUs)
    {
        if (live.Count == 0)
        {
            return ([.. shadow.OrderBy(static m => m, ImMessageOrder.Comparer)], false);
        }

        long liveMaxSortUs = 0;
        foreach (ImMessage message in live)
        {
            if (message.SortUs > liveMaxSortUs)
            {
                liveMaxSortUs = message.SortUs;
            }
        }

        bool liveIsFresh = conversationLastSortUs <= 0
            || liveMaxSortUs + 10_000 >= conversationLastSortUs;
        if (shadow.Count == 0)
        {
            return ([.. live.OrderBy(static m => m, ImMessageOrder.Comparer)], liveIsFresh);
        }

        var liveIds = live.Where(static m => m.ServerId > 0)
            .Select(static m => m.ServerId)
            .ToHashSet();
        bool overlaps = shadow.Any(m => m.ServerId > 0 && liveIds.Contains(m.ServerId));
        if (!overlaps && liveIsFresh)
        {
            return ([.. live.OrderBy(static m => m, ImMessageOrder.Comparer)], true);
        }

        var byId = new Dictionary<long, ImMessage>(shadow.Count + live.Count);
        var withoutId = new List<ImMessage>();
        foreach (ImMessage message in shadow.Concat(live))
        {
            if (message.ServerId > 0)
            {
                byId[message.ServerId] = message;
            }
            else
            {
                withoutId.Add(message);
            }
        }

        var merged = new List<ImMessage>(byId.Count + withoutId.Count);
        merged.AddRange(withoutId);
        merged.AddRange(byId.Values);
        merged.Sort(ImMessageOrder.Compare);
        return (merged, false);
    }

    /// <summary>
    /// 最新一页只用来校准已有消息并补齐离线期间的新消息；更早的当前列表原样保留。
    /// 返回值中的 Added 是追加到末尾的消息（用于 UI 只做尾部 Add）。
    /// </summary>
    public static (List<ImMessage> Messages, int Added, bool Changed) MergeLatest(
        IReadOnlyList<ImMessage> current,
        IReadOnlyList<ImMessage> page)
    {
        var freshById = new Dictionary<long, ImMessage>();
        foreach (ImMessage message in page)
        {
            if (message.ServerId > 0)
            {
                freshById[message.ServerId] = message;
            }
        }

        long currentMaxSortUs = 0;
        foreach (ImMessage message in current)
        {
            if (message.SortUs > currentMaxSortUs)
            {
                currentMaxSortUs = message.SortUs;
            }
        }

        var merged = new List<ImMessage>(current.Count + page.Count);
        var known = new HashSet<long>();
        bool changed = false;
        foreach (ImMessage message in current)
        {
            ImMessage kept = message.ServerId > 0
                && freshById.TryGetValue(message.ServerId, out ImMessage? fresh)
                    ? fresh
                    : message;
            merged.Add(kept);
            if (kept.ServerId > 0)
            {
                known.Add(kept.ServerId);
            }

            changed |= !ReferenceEquals(kept, message);
        }

        int common = 0;
        int max = Math.Min(current.Count, merged.Count);
        while (common < max && ReferenceEquals(current[common], merged[common]))
        {
            common++;
        }

        int added = 0;
        foreach (ImMessage message in page)
        {
            if (message.SortUs > currentMaxSortUs
                && message.ServerId > 0
                && known.Add(message.ServerId))
            {
                merged.Add(message);
                added++;
            }
        }

        if (added > 0 || changed)
        {
            merged.Sort(ImMessageOrder.Compare);
        }

        bool orderChanged = added > 0
            || merged.Count != current.Count
            || common != current.Count;
        return (merged, added, changed || orderChanged);
    }

    public static (List<ImMessage> Messages, int Added) MergeOlder(
        IReadOnlyList<ImMessage> current,
        IReadOnlyList<ImMessage> older)
    {
        var byKey = new Dictionary<string, ImMessage>(current.Count + older.Count, StringComparer.Ordinal);
        foreach (ImMessage message in current)
        {
            byKey[KeyOf(message)] = message;
        }

        int added = 0;
        foreach (ImMessage message in older)
        {
            if (byKey.TryAdd(KeyOf(message), message))
            {
                added++;
            }
        }

        var merged = byKey.Values.OrderBy(static m => m, ImMessageOrder.Comparer).ToList();
        return (merged, added);
    }

    public static string KeyOf(ImMessage message) =>
        message.ServerId > 0
            ? "s:" + message.ServerId
            : "c:" + message.SortUs + ":" + message.SenderUid + ":" + message.MessageType + ":" + message.Content;

}
