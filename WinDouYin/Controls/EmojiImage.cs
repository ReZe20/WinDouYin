using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinDouYin.Contracts;
using WinDouYin.Memory;

namespace WinDouYin.Controls;

/// <summary>
/// 官方表情图 → **PNG 字节**。RichEditBox 的 <c>InsertImage</c> 只认 PNG/JPEG，
/// 而抖音图床对这批表情一律回 <c>image/webp</c>（试过 Accept、x-image-process、加后缀，都不给换格式）。
/// 本机装了 Microsoft.WebpImageExtension（1.2.31，实测），所以 BitmapDecoder 能解 webp，就在本地转一道 PNG。
/// 一次运行一份缓存：同一个表情反复插也不重复下载/转码。
/// 这条链整个是 WIC 的（BitmapDecoder / BitmapEncoder / DataReader 在 Skia 档都是抛桩），而 Skia 档的
/// 输入框不插图（见 <see cref="ChatInputBox"/>）、替身舞台也没引用它，所以那一档不编这枚类。
/// </summary>
#if !HAS_UNO
internal static class EmojiImage
{
    private static readonly HttpClient Http = new();
    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, byte[]> Cache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, LinkedListNode<string>> Nodes = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> Order = new();

    private static long _bytes;

    /// <summary>表情很小（PNG 几 KB），但条目数没有上限时会随面板浏览一直涨；8MB 足够装下整套 214 枚。</summary>
    private const long BudgetBytes = 8L * 1024 * 1024;

    /// <summary>Order=22：和动图同档（编码字节），比封面便宜、比位图贵。</summary>
    public static IMemoryReclaimer Reclaimer { get; } = new DelegateReclaimer(
        name: "表情",
        zone: MemoryZone.Encoded,
        order: 22,
        floorBytes: 2L * 1024 * 1024,
        reclaimable: () => Math.Max(0, Interlocked.Read(ref _bytes) - 2L * 1024 * 1024),
        reclaim: Trim);

    private static long Trim(long targetBytes)
    {
        long released = 0;

        lock (CacheGate)
        {
            while (released < targetBytes && _bytes > 2L * 1024 * 1024 && Order.Last is { } last)
            {
                Order.RemoveLast();
                Nodes.Remove(last.Value);
                if (Cache.Remove(last.Value, out byte[]? removed))
                {
                    _bytes -= removed.Length;
                    released += removed.Length;
                }
            }
        }

        if (released > 0)
        {
            MemoryGovernor.Release(MemoryZone.Encoded, released);
        }

        return released;
    }

    /// <summary>取回并转成 PNG；拿不到返回 null（调用方如实提示，不假装插上了）。</summary>
    public static async Task<byte[]?> LoadPngAsync(string url)
    {
        if (url.Length == 0)
        {
            return null;
        }

        lock (CacheGate)
        {
            if (Cache.TryGetValue(url, out byte[]? cached))
            {
                if (Nodes.TryGetValue(url, out LinkedListNode<string>? node))
                {
                    Order.Remove(node);
                    Order.AddFirst(node);
                }

                return cached;
            }
        }

        try
        {
            byte[]? viaPlugin = await WinDouYin.Service.ResourceFetcher.TryGetBytesAsync(
                WinDouYin.Contracts.ResourceKind.Image, url);
            byte[] webp;
            if (viaPlugin is not null)
            {
                webp = viaPlugin;
            }
            else
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                Douyin.Feed.ApplyMediaHeaders(request);
                request.Headers.TryAddWithoutValidation("Accept", "image/*");
                using HttpResponseMessage response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                webp = await response.Content.ReadAsByteArrayAsync();
            }

            // webp→PNG 这一整段是 WIC 的解码 + 重编码（软件路径，纯 CPU）。调用方 await 回来的是 UI 线程的
            // 同步上下文，不另起一线程的话这枚表情的转码就整段压在 UI 那一拍上。
            // 流与解码器都是线程自由的（不是 DependencyObject），只有回写 Cache 留在调用方那一拍：
            // Cache 是普通 Dictionary，多线程同时转两枚不同表情就会撞。
            byte[] png = await Task.Run(async () =>
            {
                using var source = new InMemoryRandomAccessStream();
                await source.WriteAsync(webp.AsBuffer());
                source.Seek(0);

                BitmapDecoder decoder = await BitmapDecoder.CreateAsync(source);
                using SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync();

                using var output = new InMemoryRandomAccessStream();
                BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
                encoder.SetSoftwareBitmap(bitmap);
                await encoder.FlushAsync();
                output.Seek(0);

                using var reader = new DataReader(output.GetInputStreamAt(0));
                await reader.LoadAsync((uint)output.Size);
                var bytes = new byte[output.Size];
                reader.ReadBytes(bytes);
                return bytes;
            });

            long released = 0;
            bool added = false;

            lock (CacheGate)
            {
                if (!Cache.ContainsKey(url))
                {
                    Nodes[url] = Order.AddFirst(url);
                    Cache[url] = png;
                    _bytes += png.Length;
                    added = true;

                    while (_bytes > BudgetBytes && Order.Last is { } last)
                    {
                        Order.RemoveLast();
                        Nodes.Remove(last.Value);
                        if (Cache.Remove(last.Value, out byte[]? removed))
                        {
                            _bytes -= removed.Length;
                            released += removed.Length;
                        }
                    }
                }
            }

            if (added)
            {
                MemoryGovernor.Charge(MemoryZone.Encoded, png.Length);
            }

            if (released > 0)
            {
                MemoryGovernor.Release(MemoryZone.Encoded, released);
            }

            return png;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("[EmojiImage] 转码失败：" + ex.Message + " | " + url);
            return null;
        }
    }
}
#endif
