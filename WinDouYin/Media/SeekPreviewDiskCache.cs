using System.Net;
using System.Net.Http;
using System.Text;
using WinDouYin.Contracts;
using WinDouYin.Service;

namespace WinDouYin;

/// <summary>
/// 雪碧图的磁盘小缓存：跟视频块缓存同一枚开关（<see cref="VideoDiskCache.Enabled"/>），
/// 落在 <c>video-cache/preview/&lt;awemeId&gt;/</c>，存的是已经下下来的 JPEG 字节。
///
/// 启动垫底的 <c>feed_unplayed.json</c> 条目只有过期的签名 URL；有了这份字节，
/// 缓存视频在下次启动时照样能出进度条预览，不必再等网络。上限 64MB，超了按目录最后写入时间挤最旧的。
/// </summary>
internal static class SeekPreviewDiskCache
{
    private const long BudgetBytes = 64L * 1024 * 1024;
    private const long TrimToBytes = 48L * 1024 * 1024;
    private const long TrimIntervalMs = 10 * 60 * 1000;

    private static long _lastTrimMs;

    private static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinDouYin", "preview-cache");

    /// <summary>旧版把雪碧图塞在 video-cache\preview 下；这里只用于一次性迁移。</summary>
    private static string LegacyRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinDouYin", "video-cache", "preview");

    /// <summary>
    /// 按 aweme id 读回一组雪碧图字节 + 元数据；没命中/开关关了/文件坏了都返回 false，调用方照常走网络。
    /// 读盘量大（一组可达 1~2MB），调用方要在线程池上调。
    /// </summary>
    public static bool TryLoad(string videoId, out SeekPreview? info, out byte[]?[] sheets)
    {
        info = null;
        sheets = [];
        if (!VideoDiskCache.Enabled || videoId.Length == 0)
        {
            return false;
        }

        try
        {
            string dir = PathOf(videoId);
            string metaPath = Path.Combine(dir, "meta.txt");
            if (!File.Exists(metaPath))
            {
                return false;
            }

            Dictionary<string, string> map = [];
            foreach (string line in File.ReadAllLines(metaPath))
            {
                int eq = line.IndexOf('=');
                if (eq > 0)
                {
                    map[line[..eq]] = line[(eq + 1)..];
                }
            }

            int frames = IntOf(map, "frames");
            int durationMs = IntOf(map, "dur");
            int cols = IntOf(map, "cols");
            int rows = IntOf(map, "rows");
            int cellW = IntOf(map, "cellw");
            int cellH = IntOf(map, "cellh");
            int intervalMs = IntOf(map, "interval");
            int count = IntOf(map, "sheets");
            if (frames <= 1 || cols <= 0 || rows <= 0 || cellW <= 0 || cellH <= 0 || intervalMs <= 0 || count <= 0)
            {
                return false;
            }

            var bytes = new byte[]?[count];
            var urls = new string[count];
            for (int i = 0; i < count; i++)
            {
                string file = Path.Combine(dir, $"sheet_{i}.jpg");
                if (!File.Exists(file))
                {
                    return false;
                }

                bytes[i] = File.ReadAllBytes(file);
                urls[i] = "disk:";
            }

            sheets = bytes;
            info = new SeekPreview(urls, frames, durationMs, cols, rows, cellW, cellH, intervalMs);
            try
            {
                File.SetLastWriteTimeUtc(dir, DateTime.UtcNow);   // 近似 LRU；目录时间改不动也不该让整次读回失败
            }
            catch
            {
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把这次真在网上取到的雪碧图落盘；后台写、失败静默。</summary>
    public static void Save(string videoId, SeekPreview info, byte[]?[] sheets)
    {
        if (!VideoDiskCache.Enabled || videoId.Length == 0 || sheets.Length == 0)
        {
            return;
        }

        // 一组不齐就不落盘：TryLoad 要求每张都在，半组写下去只会让下次启动永远命中失败。
        if (sheets.Any(static bytes => bytes is null))
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                string dir = PathOf(videoId);
                Directory.CreateDirectory(dir);
                for (int i = 0; i < sheets.Length; i++)
                {
                    if (sheets[i] is { } bytes)
                    {
                        File.WriteAllBytes(Path.Combine(dir, $"sheet_{i}.jpg"), bytes);
                    }
                }

                var meta = new StringBuilder();
                meta.AppendLine($"frames={info.Frames}");
                meta.AppendLine($"dur={info.DurationMs}");
                meta.AppendLine($"cols={info.Cols}");
                meta.AppendLine($"rows={info.Rows}");
                meta.AppendLine($"cellw={info.CellWidth}");
                meta.AppendLine($"cellh={info.CellHeight}");
                meta.AppendLine($"interval={info.IntervalMs}");
                meta.AppendLine($"sheets={sheets.Length}");
                File.WriteAllText(Path.Combine(dir, "meta.txt"), meta.ToString());
                File.SetLastWriteTimeUtc(dir, DateTime.UtcNow);
                Trim(dir);
            }
            catch
            {
                // 缓存只是优化：写失败不影响预览/播放
            }
        });
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _prefetching = new();

    /// <summary>
    /// 给“只取回、还没播过”的垫底条目补雪碧图：这些条目不会走舞台的进条预取，
    /// 不补的话下次启动虽然有元数据、却没有图。后台顺序跑（每张图并发 2），失败静默。
    /// </summary>
    public static void Prefetch(IEnumerable<(string Id, SeekPreview Info)> items)
    {
        if (!VideoDiskCache.Enabled)
        {
            return;
        }

        (string Id, SeekPreview Info)[] list = items
            .Where(static e => e.Id.Length > 0 && e.Info.Sheets.Count > 0
                && e.Info.Frames > 1 && e.Info.IntervalMs > 0
                && e.Info.Cols > 0 && e.Info.Rows > 0)
            .ToArray();
        if (list.Length == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var handler = new SocketsHttpHandler
                {
                    Proxy = ProxyConfig.For(ProxyConfig.ScopeMedia),
                    AutomaticDecompression = DecompressionMethods.All,
                };
                using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };

                foreach ((string id, SeekPreview info) in list)
                {
                    if (!VideoDiskCache.Enabled || TryLoad(id, out _, out _)
                        || info.Sheets.All(static url => url.StartsWith("disk:", StringComparison.Ordinal))
                        || !_prefetching.TryAdd(id, 0))
                    {
                        continue;
                    }

                    try
                    {
                        byte[]?[] sheets = await DownloadSheetsAsync(info, http, CancellationToken.None)
                            .ConfigureAwait(false);
                        if (sheets.All(static bytes => bytes is not null))
                        {
                            Save(id, info, sheets);
                        }
                    }
                    catch
                    {
                        // 单条失败不影响别的条目；下次 Save 还会再试
                    }
                    finally
                    {
                        _prefetching.TryRemove(id, out _);
                    }
                }
            }
            catch
            {
                // 预取只是优化
            }
        });
    }

    private static async Task<byte[]?[]> DownloadSheetsAsync(SeekPreview info, HttpClient http, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(2, 2);

        async Task<byte[]?> OneAsync(string url)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                byte[]? viaPlugin = await WinDouYin.Service.ResourceFetcher.TryGetBytesAsync(
                    WinDouYin.Contracts.ResourceKind.PreviewSheet, url, ct).ConfigureAwait(false);
                if (viaPlugin is not null)
                {
                    return viaPlugin;
                }

                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Referrer = new Uri("https://www.douyin.com/");
                req.Headers.TryAddWithoutValidation("User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36");
                using HttpResponseMessage resp = await http
                    .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                return resp.IsSuccessStatusCode
                    ? await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false)
                    : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                gate.Release();
            }
        }

        return await Task.WhenAll(info.Sheets.Select(OneAsync)).ConfigureAwait(false);
    }

    /// <summary>
    /// 启动清扫：把旧版塞在 video-cache\preview 的目录搬到 preview-cache，
    /// 再不管有没有新写入，按 64MB 预算强制裁一次（Trim 的 10 分钟节流在这里清零）。
    /// 启动时播放器/WebView2 都还没起来，删目录不会被占用。
    /// </summary>
    public static void SweepOnStartup()
    {
        try
        {
            if (Directory.Exists(LegacyRoot))
            {
                Directory.CreateDirectory(Root);
                foreach (string dir in Directory.EnumerateDirectories(LegacyRoot))
                {
                    string target = Path.Combine(Root, Path.GetFileName(dir));
                    if (!Directory.Exists(target))
                    {
                        Directory.Move(dir, target);
                    }
                }

                Directory.Delete(LegacyRoot, recursive: true);
                MfLog.Write("preview-cache: 旧 video-cache/preview 已迁移");
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("preview-cache: 迁移旧目录失败 " + ex.GetType().Name + " · " + ex.Message);
        }

        try
        {
            Interlocked.Exchange(ref _lastTrimMs, 0);
            Trim(string.Empty);
        }
        catch (Exception ex)
        {
            MfLog.Write("preview-cache: 启动裁剪失败 " + ex.GetType().Name);
        }
    }

    /// <summary>总大小超预算时挤最旧的目录（当前刚写的那份跳过）；每 10 分钟最多扫一次。</summary>
    private static void Trim(string currentDir)
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastTrimMs) < TrimIntervalMs)
        {
            return;
        }

        Interlocked.Exchange(ref _lastTrimMs, now);
        if (!Directory.Exists(Root))
        {
            return;
        }

        List<(string Dir, DateTime Write, long Bytes)> entries = [];
        long total = 0;
        foreach (string dir in Directory.EnumerateDirectories(Root))
        {
            long size = 0;
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir))
                {
                    size += new FileInfo(file).Length;
                }
            }
            catch
            {
                continue;
            }

            entries.Add((dir, Directory.GetLastWriteTimeUtc(dir), size));
            total += size;
        }

        if (total <= BudgetBytes)
        {
            return;
        }

        foreach ((string dir, DateTime _, long bytes) in entries.OrderBy(static e => e.Write))
        {
            if (total <= TrimToBytes || string.Equals(dir, currentDir, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                Directory.Delete(dir, recursive: true);
                total -= bytes;
            }
            catch
            {
                // 单目录删不掉就下次再试
            }
        }
    }

    private static string PathOf(string videoId)
    {
        var safe = new StringBuilder(videoId.Length);
        foreach (char c in videoId)
        {
            safe.Append(char.IsLetterOrDigit(c) ? c : '_');
        }

        return Path.Combine(Root, safe.ToString());
    }

    private static int IntOf(Dictionary<string, string> map, string key) =>
        map.TryGetValue(key, out string? text) && int.TryParse(text, out int value) ? value : 0;
}