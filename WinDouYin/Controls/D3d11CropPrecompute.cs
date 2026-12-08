#if !HAS_UNO
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace WinDouYin.Controls;

public sealed record D3d11CropAnalysisRequest(
    CropWorkCandidate Candidate,
    CropWorkPriority Priority,
    CancellationToken CancellationToken = default);

public interface ID3d11CropAnalyzer
{
    Task<D3d11CropRegion?> AnalyzeAsync(
        D3d11CropAnalysisRequest request,
        IProgress<double>? progress = null);
}

/// <summary>
/// Serializes the current-video scan and precompute scan. D3D11 max is a
/// GPU-heavy process; running two probes beside playback and each other makes
/// the switch latency worse, so the same single-flight rule as the NVDEC path
/// applies here.
/// </summary>
public static class D3d11CropWorkGate
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static void Wait() => Gate.Wait();

    public static Task WaitAsync(CancellationToken cancellationToken) =>
        Gate.WaitAsync(cancellationToken);

    public static void Release() => Gate.Release();
}

/// <summary>
/// Headless D3D11 max analyzer for the precompute queue. One probe process is
/// created per candidate; no player, swap chain or UI thread is involved.
/// </summary>
public sealed class D3d11CropAnalyzer : ID3d11CropAnalyzer
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    public async Task<D3d11CropRegion?> AnalyzeAsync(
        D3d11CropAnalysisRequest request,
        IProgress<double>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(request.Candidate.ShadowUrl)
            || request.Candidate.VideoId.Length == 0
            || request.Candidate.SourceWidth <= 0
            || request.Candidate.SourceHeight <= 0)
        {
            return null;
        }

        using var service = new D3d11MaxCropService();
        var completion = new TaskCompletionSource<D3d11MaxCropService.CropResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        void OnReady(D3d11MaxCropService.CropResult result) =>
            completion.TrySetResult(result);

        service.CropReady += OnReady;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            request.CancellationToken);
        timeout.CancelAfter(Timeout);
        using CancellationTokenRegistration registration = timeout.Token.Register(service.Stop);
        try
        {
            service.StartPrecompute(request.Candidate.ShadowUrl);
            if (!service.IsRunning)
            {
                return null;
            }
            D3d11MaxCropService.CropResult result =
                await completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            progress?.Report(Math.Max(1, result.Frames));
            return ToRegion(result, request.Candidate);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            MfLog.Write(
                "d3d11-precompute: analyze failed · " + request.Candidate.VideoId
                + " · " + ex.GetType().Name + " · " + ex.Message);
            return null;
        }
        finally
        {
            service.CropReady -= OnReady;
            service.Stop();
        }
    }

    private static D3d11CropRegion? ToRegion(
        D3d11MaxCropService.CropResult result,
        CropWorkCandidate candidate)
    {
        int sourceWidth = candidate.SourceWidth;
        int sourceHeight = candidate.SourceHeight;
        if (result.FullFrame)
        {
            return new D3d11CropRegion(
                candidate.VideoId, sourceWidth, sourceHeight,
                0, 0, (uint)sourceWidth, (uint)sourceHeight,
                DateTimeOffset.UtcNow,
                JsonD3d11CropCacheStore.CurrentAnalyzerVersion);
        }

        if (result.ShadowWidth == 0 || result.ShadowHeight == 0)
        {
            return null;
        }

        double sx = sourceWidth / (double)result.ShadowWidth;
        double sy = sourceHeight / (double)result.ShadowHeight;
        uint x = (uint)Math.Round(result.X * sx);
        uint y = (uint)Math.Round(result.Y * sy);
        uint width = (uint)Math.Round(result.Width * sx);
        uint height = (uint)Math.Round(result.Height * sy);
        if (x >= (uint)sourceWidth || y >= (uint)sourceHeight)
        {
            return null;
        }
        width = Math.Min(width, (uint)sourceWidth - x);
        height = Math.Min(height, (uint)sourceHeight - y);
        var region = new D3d11CropRegion(
            candidate.VideoId, sourceWidth, sourceHeight,
            x, y, width, height,
            DateTimeOffset.UtcNow,
            JsonD3d11CropCacheStore.CurrentAnalyzerVersion);
        return region.IsUsable ? region : null;
    }
}

/// <summary>
/// Single-flight, host-level D3D11 crop precomputer. It skips videos already
/// present in the D3D11 cache and stores successful results there; the playback
/// path reads the same cache on Open.
/// </summary>
public sealed class D3d11CropPrecomputeQueue : IDisposable
{
    private readonly ID3d11CropAnalyzer _analyzer;
    private readonly JsonD3d11CropCacheStore _store;
    private readonly ConcurrentQueue<QueuedCrop> _nextQueue = new();
    private readonly ConcurrentQueue<QueuedCrop> _backgroundQueue = new();
    private readonly HashSet<string> _queued = new(StringComparer.Ordinal);
    private readonly object _queueGate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private CancellationTokenSource? _current;
    private int _pumping;

    public D3d11CropPrecomputeQueue(
        ID3d11CropAnalyzer analyzer,
        JsonD3d11CropCacheStore? store = null)
    {
        _analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
        _store = store ?? JsonD3d11CropCacheStore.Default;
    }

    public void Enqueue(IEnumerable<CropWorkCandidate> candidates, CropWorkPriority priority)
    {
        foreach (CropWorkCandidate candidate in candidates)
        {
            if (candidate.VideoId.Length == 0
                || candidate.ShadowUrl.Length == 0
                || _store.TryGet(candidate.VideoId, out _))
            {
                continue;
            }

            lock (_queueGate)
            {
                if (!_queued.Add(candidate.VideoId))
                {
                    continue;
                }
                var item = new QueuedCrop(candidate, priority);
                if (priority == CropWorkPriority.Background)
                {
                    _backgroundQueue.Enqueue(item);
                }
                else
                {
                    _nextQueue.Enqueue(item);
                }
            }
            MfLog.Write(
                $"d3d11-precompute: queued {candidate.VideoId} · {priority} · " +
                $"{candidate.SourceWidth}x{candidate.SourceHeight}");
        }
        StartPump();
    }

    /// <summary>Current playback wins; cancel both queued and in-flight precompute.</summary>
    public void CancelAll()
    {
        lock (_queueGate)
        {
            while (_nextQueue.TryDequeue(out _))
            {
            }
            while (_backgroundQueue.TryDequeue(out _))
            {
            }
            _queued.Clear();
        }
        _current?.Cancel();
        MfLog.Write("d3d11-precompute: cancel all");
    }

    private void StartPump()
    {
        if (Interlocked.CompareExchange(ref _pumping, 1, 0) == 0)
        {
            _ = Task.Run(PumpAsync);
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested && TryDequeue(out QueuedCrop item))
            {
                CropWorkCandidate candidate = item.Candidate;
                lock (_queueGate)
                {
                    _queued.Remove(candidate.VideoId);
                }

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                    _shutdown.Token);
                _current = linked;
                try
                {
                    await D3d11CropWorkGate.WaitAsync(linked.Token).ConfigureAwait(false);
                    try
                    {
                        if (_store.TryGet(candidate.VideoId, out _))
                        {
                            continue;
                        }
                        D3d11CropRegion? region = await _analyzer.AnalyzeAsync(
                            new D3d11CropAnalysisRequest(candidate, item.Priority, linked.Token),
                            progress: null).ConfigureAwait(false);
                        if (region is { } value)
                        {
                            _store.Save(value);
                            MfLog.Write(
                                $"d3d11-precompute: saved {candidate.VideoId} · " +
                                $"{value.Width}x{value.Height}+{value.X}+{value.Y}");
                        }
                    }
                    finally
                    {
                        D3d11CropWorkGate.Release();
                    }
                }
                catch (OperationCanceledException)
                {
                    // New video / page changed: drop the rest; caller may enqueue again.
                    break;
                }
                catch (Exception ex)
                {
                    MfLog.Write(
                        "d3d11-precompute: failed · " + candidate.VideoId + " · " +
                        ex.GetType().Name + " · " + ex.Message);
                }
                finally
                {
                    _current = null;
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _pumping, 0);
            if (!_shutdown.IsCancellationRequested && HasPending)
            {
                StartPump();
            }
        }
    }

    private bool HasPending
    {
        get
        {
            lock (_queueGate)
            {
                return !_nextQueue.IsEmpty || !_backgroundQueue.IsEmpty;
            }
        }
    }

    private bool TryDequeue(out QueuedCrop item)
    {
        lock (_queueGate)
        {
            if (_nextQueue.TryDequeue(out QueuedCrop next))
            {
                item = next;
                return true;
            }
            if (_backgroundQueue.TryDequeue(out QueuedCrop background))
            {
                item = background;
                return true;
            }
            item = default;
            return false;
        }
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        CancelAll();
        _shutdown.Dispose();
    }

    private readonly record struct QueuedCrop(
        CropWorkCandidate Candidate,
        CropWorkPriority Priority);
}

/// <summary>Application-wide D3D11 crop precompute service.</summary>
public static class D3d11CropPrecomputeService
{
    public static D3d11CropPrecomputeQueue Default { get; } =
        new(new D3d11CropAnalyzer(), JsonD3d11CropCacheStore.Default);
}
#endif