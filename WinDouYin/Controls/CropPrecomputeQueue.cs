#if !HAS_UNO
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace WinDouYin.Controls;

/// <summary>
/// Host-level, single-flight crop precompute queue. The current player and
/// the precompute queue must not run two NVDEC analyses at the same time.
/// </summary>
public sealed partial class CropPrecomputeQueue : ICropPrecomputeQueue, IDisposable
{
    private readonly ICropAnalyzer _analyzer;
    private readonly ICropRegionStore _store;
    private readonly ConcurrentQueue<QueuedCrop> _nextQueue = new();
    private readonly ConcurrentQueue<QueuedCrop> _backgroundQueue = new();
    private readonly HashSet<string> _queued = new(StringComparer.Ordinal);
    private readonly object _queueGate = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private CancellationTokenSource? _current;
    private int _pumping;

    public CropPrecomputeQueue(ICropAnalyzer analyzer, ICropRegionStore? store = null)
    {
        _analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
        _store = store ?? JsonCropRegionStore.Default;
    }

    public void Enqueue(IEnumerable<CropCandidate> candidates, CropPriority priority)
    {
        foreach (CropCandidate candidate in candidates)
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
                if (priority == CropPriority.Background)
                {
                    _backgroundQueue.Enqueue(item);
                }
                else
                {
                    _nextQueue.Enqueue(item);
                }
            }
            MfLog.Write(
                $"crop-precompute: queued {candidate.VideoId} · {priority} · " +
                $"{candidate.SourceWidth}x{candidate.SourceHeight}");
        }
        StartPump();
    }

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
        MfLog.Write("crop-precompute: cancel all");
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
            while (!_shutdown.IsCancellationRequested
                && TryDequeue(out QueuedCrop item))
            {
                CropCandidate candidate = item.Candidate;
                CropPriority priority = item.Priority;
                lock (_queueGate)
                {
                    _queued.Remove(candidate.VideoId);
                }

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                    _shutdown.Token);
                _current = linked;
                try
                {
                    // Playback shadows always win. BeginPlayback already
                    // cancelled in-flight precompute; wait until it drains.
                    await B2NvdecCoordinator
                        .WaitForPlaybackAsync(linked.Token)
                        .ConfigureAwait(false);

                    using IDisposable precomputeLease =
                        B2NvdecCoordinator.EnterPrecompute();
                    await _runGate.WaitAsync(linked.Token).ConfigureAwait(false);
                    try
                    {
                        if (_store.TryGet(candidate.VideoId, out _))
                        {
                            continue;
                        }
                        CropRegion? region = await _analyzer.AnalyzeAsync(
                            new CropAnalysisRequest(candidate, priority, linked.Token),
                            progress: null).ConfigureAwait(false);
                        if (region is { } value)
                        {
                            _store.Save(value);
                            MfLog.Write(
                                $"crop-precompute: saved {candidate.VideoId} · " +
                                $"{value.Width}x{value.Height}+{value.X}+{value.Y}");
                        }
                    }
                    finally
                    {
                        _runGate.Release();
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
                        "crop-precompute: failed · " + candidate.VideoId + " · " +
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
        _runGate.Dispose();
        _shutdown.Dispose();
    }

    private readonly record struct QueuedCrop(CropCandidate Candidate, CropPriority Priority);
}

/// <summary>Application-wide precompute service, intentionally opt-in.</summary>
public static class CropPrecomputeService
{
    public static CropPrecomputeQueue Default { get; } =
        new(new B2LiteCropAnalyzer(), JsonCropRegionStore.Default);
}
#endif
