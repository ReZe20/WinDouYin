#if !HAS_UNO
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
    private static bool _enabled = true;

    public static void SetEnabled(bool enabled)
    {
        lock (Gate)
        {
            _enabled = enabled;
            if (!enabled) ResetQueue();
            NativePlayerApi.wdy_player_cache_set_enabled(enabled ? 1 : 0);
        }
    }

    private static long _generation;
    private static CancellationTokenSource? _active;
    private static PlaybackCacheSpec? _scrub;

    private static void ResetQueue()
    {
        _generation++;
        Queue.Clear();
        _context = [];
        _scrub = null;
        _active?.Cancel();
    }
    private static PlaybackCacheSpec[] _context = [];
    private static bool _foreground;
    private static Task? _worker;

    private sealed record QueuedJob(PlaybackCacheSpec Spec, long Generation, bool Scrub = false);

    /// <summary>新上下文到来：旧代次全部作废，按新优先级重排。</summary>
    public static void Enqueue(IReadOnlyList<PlaybackCacheSpec> specs)
    {
        lock (Gate)
        {
            if (!_enabled) return;
            if (_context.Length > 0 && _context.SequenceEqual(specs)) return;
            ResetQueue();
            _context = [.. specs];
            _foreground = false;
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
            if (!_enabled) return;
            ResetQueue();
            _foreground = false;
            Queue.Add(new QueuedJob(spec with { Priority = 3, Distance = 0 }, _generation));
            _worker ??= Task.Run(RunAsync);
        }
        Signal.Release();
    }

    public static void Scrub(PlaybackCacheSpec spec)
    {
        lock (Gate)
        {
            if (!_enabled || spec.DurationSeconds <= 0) return;
            if (_scrub?.Url == spec.Url && Math.Abs(_scrub.TargetSeconds - spec.TargetSeconds) < 0.5) return;
            ResetQueue();
            _scrub = spec;
            Queue.Add(new QueuedJob(spec, _generation, Scrub: true));
            _worker ??= Task.Run(RunAsync);
        }
        Signal.Release();
    }

    public static void CancelScrub(string url)
    {
        lock (Gate)
        {
            if (_scrub?.Url == url) ResetQueue();
        }
    }

    /// <summary>换台/拖动进度/切清晰度：立即取消在飞的网络读。</summary>
    public static void Cancel()
    {
        lock (Gate)
        {
            ResetQueue();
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

    private static bool TryTake(out QueuedJob? job)
    {
        lock (Gate)
        {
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
                _context = [];
                job = null;
                return false;
            }

            job = Queue[bestIndex];
            _active = new CancellationTokenSource();
            Queue.RemoveAt(bestIndex);
            return true;
        }
    }

    private static async Task RunAsync()
    {
        while (true)
        {
            await Signal.WaitAsync().ConfigureAwait(false);
            while (TryTake(out QueuedJob? job))
            {
                try
                {
                    CancellationToken token = _active!.Token;
                    if (job!.Scrub) await Task.Delay(80, token).ConfigureAwait(false);
                    await DownloadAsync(job, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_active!.IsCancellationRequested) { }
                finally
                {
                    lock (Gate)
                    {
                        _active!.Dispose();
                        _active = null;
                    }
                }
            }
        }
    }

    internal static List<long> BlockOrder(long total, double position, double duration, bool scrub = false)
    {
        long last = (total - 1) / BlockSize;
        long target = position > 0 && duration > 0
            ? Math.Clamp((long)(Math.Min(1, position / duration) * total / BlockSize), 0, last)
            : 0;
        List<long> order = [target];
        if (scrub)
        {
            // Approximate byte position, then the preceding keyframe region.
            if (target > 0) order.Add(target - 1);
            if (target > 1) order.Add(target - 2);
            if (target < last) order.Add(target + 1);
            return order;
        }
        long first = Math.Max(0, target - 3);
        for (long block = first; block <= last && order.Count < MaxNextBlocks; block++)
        {
            if (block != target) order.Add(block);
        }
        return order;
    }

    // ResponseHeadersRead 之后 HttpClient.Timeout 不再保护流读取，每次尝试覆盖整个块。
    private static async Task<long> ReadRangeAsync(string url, long start, byte[] data, long expectedTotal, CancellationToken ct)
    {
        long end = start + data.Length - 1;
        for (int attempt = 0; attempt < 2 && !ct.IsCancellationRequested; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Referrer = new Uri(Referer);
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                request.Headers.Range = new RangeHeaderValue(start, end);
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                    timeout.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500)
                    continue;

                var range = response.Content.Headers.ContentRange;
                if (response.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes" ||
                    range.From != start || range.To != end || range.Length is not long total ||
                    total <= end || (expectedTotal > 0 && total != expectedTotal))
                    return 0;

                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                await stream.ReadExactlyAsync(data.AsMemory(), timeout.Token).ConfigureAwait(false);
                return total;
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
            {
                // 仅瞬时网络失败重试一次，外部取消由循环条件处理。
            }
        }
        return 0;
    }

    private static async Task DownloadAsync(QueuedJob job, CancellationToken ct)
    {
        PlaybackCacheSpec spec = job.Spec;
        (string videoId, string qualityKey, string objectId) = CacheIdentityOf(spec.Url);
        if (videoId.Length == 0 || objectId.Length == 0)
        {
            return;
        }

        long total;
        try
        {
            total = await ReadRangeAsync(spec.Url, 0, new byte[1], 0, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is UriFormatException or InvalidOperationException or NotSupportedException)
        {
            return;
        }
        if (total <= 0)
        {
            return;
        }

        if (ct.IsCancellationRequested) return;
        List<long> order = BlockOrder(total, spec.TargetSeconds, spec.DurationSeconds, job.Scrub);
        long written = 0;
        int skipped = 0;
        string reason = "done";
        foreach (long block in order)
        {
            if (ct.IsCancellationRequested)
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
            long end = start + Math.Min(BlockSize, total - start) - 1;
            byte[] data = new byte[end - start + 1];
            try
            {
                if (await ReadRangeAsync(spec.Url, start, data, total, ct).ConfigureAwait(false) == 0)
                {
                    reason = "range";
                    break;
                }

                int rc;
                lock (Gate)
                {
                    if (job.Generation != _generation) return;
                    rc = NativePlayerApi.wdy_player_cache_put(
                        videoId, qualityKey, objectId, (ulong)total, (ulong)block,
                        data, (nuint)data.Length, spec.Priority, pinned: 0);
                }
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
            $"dist={spec.Distance} blocks={order.Count} target={order[0]} " +
            $"written={written} skip={skipped} " +
            $"total={total} reason={reason} used={NativePlayerApi.wdy_player_cache_used_bytes()}");
    }

    /// <summary>与 C++ demux/range_cache.cpp 同一口径，绝不落签名。</summary>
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
#endif
