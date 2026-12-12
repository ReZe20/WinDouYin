using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using WinDouYin.Controls;

namespace WinDouYin.Service;

/// <summary>一条待下载的播放流：URL 已经由舞台按当前清晰度设置从官方档位表里挑好。</summary>
public sealed record PlaybackCacheSpec(
    string VideoId, string QualityKey, string Url, byte Priority, int Distance,
    double TargetSeconds = 0, double DurationSeconds = 0);

/// <summary>
/// Phase 3 上下文预取：单条后台通道按"下一条优先"顺序下载 1MiB 块，写进 native 的共享范围缓存。
/// 不做第二套播放器，不解析时间戳，不整批下载候选；缓存失败/Range 不支持一律静默回退网络播放。
/// </summary>
internal static class PlaybackCachePrefetch
{
    private const long BlockSize = 1024L * 1024L;
    private const int MaxNextBlocks = 64; // 与 native 单视频软上限 64MB 同口径
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/154.0.0.0 Safari/537.36 Edg/154.0.0.0";
    private const string Referer = "https://www.douyin.com/";

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        Proxy = ProxyConfig.For(ProxyConfig.ScopeMedia),
        AutomaticDecompression = DecompressionMethods.All,
    });
    private static readonly object Gate = new();
    private static readonly List<QueuedJob> Queue = [];
    private static readonly SemaphoreSlim Signal = new(0);
    private static long _generation;
    private static bool _foreground;
    private static Task? _worker;

    private sealed record QueuedJob(PlaybackCacheSpec Spec, long Generation);

    /// <summary>新上下文到来：旧代次全部作废，按新优先级重排。</summary>
    public static void Enqueue(IReadOnlyList<PlaybackCacheSpec> specs)
    {
        lock (Gate)
        {
            _generation++;
            _foreground = false;
            Queue.Clear();
            foreach (PlaybackCacheSpec spec in specs)
            {
                if (spec.VideoId.Length == 0 || spec.Url.Length == 0)
                {
                    continue;
                }

                Queue.Add(new QueuedJob(spec, _generation));
            }
            _worker ??= Task.Run(RunAsync);
        }
        Signal.Release();
    }

    /// <summary>
    /// Phase 4 切清晰度：旧档的在飞请求按代次作废，新档只排一条最高优先级任务，
    /// 并把当前播放点附近的块提到队首。连续快点以最后一次为准。
    /// </summary>
    public static void SwitchTo(PlaybackCacheSpec spec)
    {
        lock (Gate)
        {
            _generation++;
            _foreground = false;
            Queue.Clear();
            Queue.Add(new QueuedJob(spec with { Priority = 3, Distance = 0 }, _generation));
            _worker ??= Task.Run(RunAsync);
        }
        Signal.Release();
    }

    /// <summary>换台/拖动进度/切清晰度：在飞任务会在下一块边界停下。</summary>
    public static void Cancel()
    {
        lock (Gate)
        {
            _generation++;
            Queue.Clear();
        }
    }

    /// <summary>前台有播放需求时，更远的候选让路。</summary>
    public static void Foreground()
    {
        lock (Gate)
        {
            _foreground = true;
        }
    }

    private static bool TryTake(out PlaybackCacheSpec? spec)
    {
        lock (Gate)
        {
            Queue.RemoveAll(static job => job.Generation != _generation);
            int bestIndex = -1;
            byte bestPriority = 0;
            for (int i = 0; i < Queue.Count; i++)
            {
                PlaybackCacheSpec candidate = Queue[i].Spec;
                if (_foreground && candidate.Priority < 2)
                {
                    continue;
                }
                if (candidate.Priority > bestPriority)
                {
                    bestPriority = candidate.Priority;
                    bestIndex = i;
                }
            }

            if (bestIndex < 0)
            {
                spec = null;
                return false;
            }

            spec = Queue[bestIndex].Spec;
            Queue.RemoveAt(bestIndex);
            return true;
        }
    }

    private static async Task RunAsync()
    {
        while (true)
        {
            await Signal.WaitAsync().ConfigureAwait(false);
            while (TryTake(out PlaybackCacheSpec? spec))
            {
                await DownloadAsync(spec!).ConfigureAwait(false);
            }
        }
    }

    private static async Task DownloadAsync(PlaybackCacheSpec spec)
    {
        (string videoId, string qualityKey, string objectId) = CacheIdentityOf(spec.Url);
        if (videoId.Length == 0 || objectId.Length == 0)
        {
            return;
        }

        long total;
        try
        {
            using var probe = new HttpRequestMessage(HttpMethod.Get, spec.Url);
            probe.Headers.Referrer = new Uri(Referer);
            probe.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            probe.Headers.Range = new RangeHeaderValue(0, 0);
            using HttpResponseMessage response =
                await Http.SendAsync(probe, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.PartialContent)
            {
                // CDN 不支持 Range：不做缓存，播放照旧走网络。
                return;
            }
            total = response.Content.Headers.ContentRange?.Length ?? 0;
        }
        catch
        {
            return;
        }

        if (total <= 0)
        {
            return;
        }

        long generation = Interlocked.Read(ref _generation);
        int maxBlocks = (int)Math.Min(MaxNextBlocks, (total + BlockSize - 1) / BlockSize);
        // 切档时先把播放点附近 8 块提到队首；时间→字节只是预取提示，真实落点仍由读穿 AVIO 决定。
        List<long> order = [];
        long targetBlock = -1;
        if (spec.TargetSeconds > 0 && spec.DurationSeconds > 0 && maxBlocks > 0)
        {
            targetBlock = (long)Math.Clamp(
                spec.TargetSeconds / spec.DurationSeconds * maxBlocks, 0, maxBlocks - 1);
            for (long near = Math.Max(0, targetBlock - 3);
                 near <= Math.Min(maxBlocks - 1, targetBlock + 4); near++)
            {
                order.Add(near);
            }
        }
        for (long block = 0; block < maxBlocks; block++)
        {
            if (!order.Contains(block))
            {
                order.Add(block);
            }
        }

        long written = 0;
        int skipped = 0;
        string reason = "done";
        foreach (long block in order)
        {
            if (Interlocked.Read(ref _generation) != generation)
            {
                reason = "generation";
                break;
            }
            lock (Gate)
            {
                if (_foreground && spec.Priority < 2)
                {
                    reason = "foreground";
                    break;
                }
            }

            if (NativePlayerApi.wdy_player_cache_has(videoId, qualityKey, objectId, (ulong)block) != 0)
            {
                skipped++;
                continue;
            }

            long start = block * BlockSize;
            long end = Math.Min(start + BlockSize, total) - 1;
            byte[] data = new byte[end - start + 1];
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, spec.Url);
                request.Headers.Referrer = new Uri(Referer);
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                request.Headers.Range = new RangeHeaderValue(start, end);
                using HttpResponseMessage response =
                    await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.PartialContent)
                {
                    reason = "range";
                    break;
                }

                await using Stream stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                int read = 0;
                while (read < data.Length)
                {
                    int n = await stream.ReadAsync(data.AsMemory(read)).ConfigureAwait(false);
                    if (n <= 0)
                    {
                        break;
                    }
                    read += n;
                }
                if (read != data.Length)
                {
                    reason = "short";
                    break;
                }

                int rc = NativePlayerApi.wdy_player_cache_put(
                    videoId, qualityKey, objectId, (ulong)total, (ulong)block,
                    data, (nuint)data.Length, spec.Priority, pinned: 0);
                if (rc != 0)
                {
                    reason = "put:" + rc;
                    break;
                }
                written += data.Length;
            }
            catch
            {
                reason = "io";
                break;
            }
        }

        // 只打身份，不打签名 query。
        MfLog.Write(
            $"cache-prefetch: id={spec.VideoId} q={spec.QualityKey} pri={spec.Priority} " +
            $"dist={spec.Distance} blocks={maxBlocks} target={targetBlock} " +
            $"written={written} skip={skipped} " +
            $"total={total} reason={reason} used={NativePlayerApi.wdy_player_cache_used_bytes()}");
    }

    /// <summary>与 Rust demux/range_cache.rs::cache_key_from_url 同一口径，绝不落签名。</summary>
    private static (string VideoId, string QualityKey, string ObjectId) CacheIdentityOf(string url)
    {
        int at = url.IndexOf("/video/tos/", StringComparison.Ordinal);
        if (at >= 0)
        {
            int q = url.IndexOf('?', at);
            string objectId = Sanitize(q < 0 ? url[at..] : url[at..q]);
            string videoId = Query(url, "video_id");
            string quality = Query(url, "ratio");
            return (videoId.Length == 0 ? objectId : videoId,
                    quality.Length == 0 ? "url" : quality, objectId);
        }

        if (url.Contains("/aweme/v1/play/", StringComparison.Ordinal))
        {
            // 主播放地址通常只有 video_id（它已绑死具体码流）；ratio 只在派生低清流时出现。
            string videoId = Query(url, "video_id");
            if (videoId.Length > 0)
            {
                string quality = Query(url, "ratio");
                return quality.Length == 0
                    ? (videoId, "url", Sanitize($"play_{videoId}"))
                    : (videoId, quality, Sanitize($"play_{videoId}_{quality}"));
            }
        }

        return (string.Empty, string.Empty, string.Empty);
    }

    private static string Query(string url, string name)
    {
        int start = url.IndexOf('?');
        if (start < 0)
        {
            return string.Empty;
        }
        foreach (string pair in url[(start + 1)..].Split('&'))
        {
            string[] parts = pair.Split('=', 2);
            if (parts.Length == 2 && string.Equals(parts[0], name, StringComparison.Ordinal))
            {
                return Sanitize(parts[1]);
            }
        }
        return string.Empty;
    }

    private static string Sanitize(string text)
    {
        var builder = new System.Text.StringBuilder(text.Length);
        foreach (char c in text)
        {
            builder.Append(char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
        }
        return builder.ToString();
    }
}
