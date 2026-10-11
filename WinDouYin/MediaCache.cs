namespace WinDouYin;

/// <summary>
/// 视频字节的进程内缓存：按 URL 存 1MB 对齐块，整体 LRU，预算封顶。
/// 重开同一地址（往回滚、来回滚、快速滚动把预载顶掉再切回）时块直接从内存喂，网络请求归零。
/// 只做内存、不落盘：地址本身是带有效期的签名，跨会话没有复用价值。
/// </summary>
internal static class MediaCache
{
    public const int BlockSize = 1024 * 1024;

    private const long BudgetBytes = 128L * 1024 * 1024;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Entry> Map = new(StringComparer.Ordinal);
    private static readonly LinkedList<Entry> Lru = new();
    private static long _bytes;

    /// <summary>读一个块；命中会把它挪到 LRU 头部（最近用的先留住）。</summary>
    public static bool TryGet(string url, long block, out byte[] data, out int length, out long totalLength)
    {
        lock (Gate)
        {
            data = [];
            length = 0;
            totalLength = -1;
            if (!Map.TryGetValue(url, out Entry? entry) || !entry.Blocks.TryGetValue(block, out (byte[] Data, int Length) value))
            {
                return false;
            }

            Touch(entry);
            data = value.Data;
            length = value.Length;
            totalLength = entry.TotalLength;
            return true;
        }
    }

    /// <summary>存入一个完整块（短读的块不进：留着会让后续读取吃到空洞）。</summary>
    public static void Put(string url, long block, byte[] data, int length, long totalLength)
    {
        lock (Gate)
        {
            if (Map.TryGetValue(url, out Entry? entry))
            {
                Touch(entry);
            }
            else
            {
                entry = new Entry(url);
                entry.Node = Lru.AddFirst(entry);
                Map[url] = entry;
            }

            entry.TotalLength = totalLength;
            if (entry.Blocks.TryAdd(block, (data, length)))
            {
                _bytes += length;
            }

            Evict(keep: entry);
        }
    }

    private static void Touch(Entry entry)
    {
        if (entry.Node is { } node)
        {
            Lru.Remove(node);
            Lru.AddFirst(node);
        }
    }

    /// <summary>从 LRU 尾部逐出整条 URL，直到回到预算内；刚碰过的这条（keep）不逐。</summary>
    private static void Evict(Entry keep)
    {
        while (_bytes > BudgetBytes && Lru.Last is { } tail && !ReferenceEquals(tail.Value, keep))
        {
            Lru.RemoveLast();
            Map.Remove(tail.Value.Url);
            foreach (var (_, length) in tail.Value.Blocks.Values)
            {
                _bytes -= length;
            }
        }
    }

    private sealed class Entry(string url)
    {
        public string Url { get; } = url;

        public Dictionary<long, (byte[] Data, int Length)> Blocks { get; } = new();

        public long TotalLength { get; set; } = -1;

        public LinkedListNode<Entry>? Node { get; set; }
    }
}
