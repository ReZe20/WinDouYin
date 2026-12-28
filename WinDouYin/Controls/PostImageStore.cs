#if !HAS_UNO
using System.Net.Http;
using WinDouYin.Contracts;
using WinDouYin.Memory;

namespace WinDouYin.Controls;

/// <summary>
/// 图文帖的**编码字节**缓存（JPEG/WebP 原样），相当于 Linux 的 zswap：
/// 淘汰时不留解码后的整幅位图，只留压缩过的那一份，要用再解。
///
/// 为什么单独一层：图文帖一次二十几张，1080×1920 的 BGRA 每张 8MB，整组解完就是 190MB 的尖峰。
/// 同一组图的编码字节加起来通常只有几 MB——留它、丢位图，是这笔账里性价比最高的一刀。
///
/// 预算 32MB，LRU。命中是零拷贝返回同一根数组（只读使用），调用方不要改它。
/// </summary>
internal static class PostImageStore
{
    /// <summary>编码字节的硬上限。要调内存只改这一个数。</summary>
    public const long BudgetBytes = 32L * 1024 * 1024;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, LinkedListNode<Entry>> Index = new(StringComparer.Ordinal);
    private static readonly LinkedList<Entry> Lru = new();
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private static long _bytes;

    /// <summary>当前留着的编码字节。任务管理器里"编码"那一格。</summary>
    public static long ResidentBytes
    {
        get
        {
            lock (Gate)
            {
                return _bytes;
            }
        }
    }

    /// <summary>取一张图的编码字节：命中直接返回，未命中下载后入账。失败返回 null（调用方按坏图处理）。</summary>
    public static async Task<byte[]?> GetAsync(string url)
    {
        lock (Gate)
        {
            if (Index.TryGetValue(url, out LinkedListNode<Entry>? node))
            {
                Lru.Remove(node);
                Lru.AddFirst(node);
                return node.Value.Bytes;
            }
        }

        byte[]? bytes = await DownloadAsync(url).ConfigureAwait(false);
        if (bytes is null || bytes.Length == 0)
        {
            return null;
        }

        // 单张就超预算：照样能用，但不进缓存（否则一次就把整本账撑破）
        if (bytes.Length > BudgetBytes)
        {
            return bytes;
        }

        lock (Gate)
        {
            if (Index.TryGetValue(url, out LinkedListNode<Entry>? existing))
            {
                Lru.Remove(existing);
                Lru.AddFirst(existing);
                return existing.Value.Bytes;
            }

            Index[url] = Lru.AddFirst(new Entry(url, bytes));
            _bytes += bytes.Length;
        }

        MemoryGovernor.Charge(MemoryZone.Encoded, bytes.Length);
        Trim();
        return bytes;
    }

    /// <summary>把最久没用的编码字节退到预算以内。</summary>
    private static void Trim()
    {
        List<int> evicted = [];

        lock (Gate)
        {
            while (_bytes > BudgetBytes && Lru.Last is { } node)
            {
                Lru.RemoveLast();
                Index.Remove(node.Value.Url);
                _bytes -= node.Value.Bytes.Length;
                evicted.Add(node.Value.Bytes.Length);
            }
        }

        foreach (int size in evicted)
        {
            MemoryGovernor.Release(MemoryZone.Encoded, size);
        }
    }

    private static async Task<byte[]?> DownloadAsync(string url)
    {
        try
        {
            byte[]? viaPlugin = await WinDouYin.Service.ResourceFetcher.TryGetBytesAsync(
                WinDouYin.Contracts.ResourceKind.Image, url).ConfigureAwait(false);
            if (viaPlugin is not null)
            {
                return viaPlugin;
            }

            using HttpRequestMessage request = new(HttpMethod.Get, url);
            Douyin.Feed.ApplyMediaHeaders(request);
            using HttpResponseMessage response = await Http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }
        catch
        {
            // 图取不到不影响播放：调用方会把它当坏图跳过
            return null;
        }
    }

    private sealed class Entry(string url, byte[] bytes)
    {
        public string Url { get; } = url;

        public byte[] Bytes { get; } = bytes;
    }
}
#endif
