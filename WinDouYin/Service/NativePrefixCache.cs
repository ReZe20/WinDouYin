using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace WinDouYin.Service;

/// <summary>
/// native 播放核的「起播块缓存」：把每条视频开头最多 16 MB 预下载成本地 prefix 文件，
/// 下次打开同一条时 Rust 的 demux 先读本地、超出部分再走网络（见 demux/prefix_cache.rs）。
///
/// 和 C# 的 VideoDiskCache 是两套东西：
/// - VideoDiskCache 只服务 MF 回退与精选预览（HttpRangeStream），按 1MB 块存 blocks.bin；
/// - 这里服务 native（FFmpeg）主播放，按整段 prefix 存，只读开头；
/// 两者共用同一枚「媒体磁盘缓存」开关，目录分开。
///
/// 下载在后台线程、失败静默；同一 URL 只跑一发。文件写 `.part` 再改名，Rust 不会读到半截。
/// </summary>
public static class NativePrefixCache
{
    /// <summary>每条视频缓存多少字节。16 MB 覆盖常见码流的首帧 + 一小段回看。</summary>
    public const long PrefixBytes = 16L * 1024 * 1024;

    /// <summary>目录总预算；超出按最后写入时间删最旧。</summary>
    private const long BudgetBytes = 256L * 1024 * 1024;

    private const int MinUsefulBytes = 256 * 1024;

    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinDouYin", "video-cache-native");

    private static readonly HttpClient Http = CreateClient();

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> InFlight =
        new(StringComparer.Ordinal);

    /// <summary>看满 8 秒才算「真的在看」，再补开头；划走的视频不浪费带宽。</summary>
    private static readonly TimeSpan PrefetchDelay = TimeSpan.FromSeconds(8);

    /// <summary>后台补这一条的开头。已经有一份够大的就直接跳过。</summary>
    public static void Prefetch(string url)
    {
        if (!VideoDiskCache.Enabled || url.Length == 0)
        {
            return;
        }

        string key = VideoDiskCache.KeyOf(url);
        if (key.Length == 0)
        {
            return;
        }

        string file = Path.Combine(Dir, Sanitize(key) + ".prefix");
        try
        {
            if (File.Exists(file) && new FileInfo(file).Length >= MinUsefulBytes)
            {
                return;
            }
        }
        catch
        {
            return;
        }

        if (!InFlight.TryAdd(key, 0))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(PrefetchDelay).ConfigureAwait(false);
                if (File.Exists(file) && new FileInfo(file).Length >= MinUsefulBytes)
                {
                    return;
                }

                await DownloadAsync(url, file).ConfigureAwait(false);
            }
            catch
            {
                // 缓存只是优化，失败不影响播放
            }
            finally
            {
                InFlight.TryRemove(key, out _);
            }
        });
    }

    private static async Task DownloadAsync(string url, string target)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Referrer = new Uri("https://www.douyin.com/");
        req.Headers.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/154.0.0.0 Safari/537.36 Edg/154.0.0.0");
        req.Headers.Range = new RangeHeaderValue(0, PrefixBytes - 1);

        using HttpResponseMessage resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return;
        }

        Directory.CreateDirectory(Dir);
        string temp = target + ".part";
        long written = 0;
        await using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await using Stream source = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            byte[] buffer = new byte[128 * 1024];
            while (written < PrefixBytes)
            {
                int want = (int)Math.Min(buffer.Length, PrefixBytes - written);
                int read = await source.ReadAsync(buffer.AsMemory(0, want)).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                await file.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                written += read;
            }
        }

        if (written >= MinUsefulBytes)
        {
            File.Move(temp, target, overwrite: true);
            Prune();
        }
        else
        {
            try { File.Delete(temp); } catch { }
        }
    }

    /// <summary>目录超预算时按最后写入时间删最旧的 prefix。</summary>
    private static void Prune()
    {
        try
        {
            var files = new List<(string Path, DateTime Write, long Bytes)>();
            long total = 0;
            foreach (string path in Directory.EnumerateFiles(Dir, "*.prefix"))
            {
                var info = new FileInfo(path);
                files.Add((path, info.LastWriteTimeUtc, info.Length));
                total += info.Length;
            }

            if (total <= BudgetBytes)
            {
                return;
            }

            foreach ((string path, DateTime _, long bytes) in files.OrderBy(static f => f.Write))
            {
                if (total <= BudgetBytes)
                {
                    break;
                }

                try
                {
                    File.Delete(path);
                    total -= bytes;
                }
                catch
                {
                    // 单个删不掉就下次再试
                }
            }
        }
        catch
        {
            // 清理失败不影响播放
        }
    }

    /// <summary>与 Rust demux/prefix_cache.rs 的 sanitize 同一口径。</summary>
    private static string Sanitize(string key)
    {
        var builder = new System.Text.StringBuilder(key.Length);
        foreach (char c in key)
        {
            builder.Append(char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
        }

        return builder.ToString();
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            Proxy = ProxyConfig.For(ProxyConfig.ScopeMedia),
            AutomaticDecompression = DecompressionMethods.All,
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }
}
