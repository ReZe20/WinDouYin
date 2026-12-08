#if !HAS_UNO
using System;
using System.Threading;
using System.Threading.Tasks;

namespace WinDouYin.Controls;

/// <summary>
/// Process-wide B2/NVDEC arbitration. Playback shadows take priority; context
/// precompute waits for playback shadows to drain and is cancelled as soon as a
/// playback shadow starts. The gate only serializes B2/NVDEC jobs, not the
/// D3D11VA playback decoder.
/// </summary>
internal static partial class B2NvdecCoordinator
{
    private static readonly object Sync = new();
    private static int _playback;
    private static int _precompute;
    private static TaskCompletionSource _playbackIdle = NewCompletion();
    private static TaskCompletionSource _precomputeIdle = NewCompletion();

    public static bool PlaybackActive
    {
        get
        {
            lock (Sync)
            {
                return _playback != 0;
            }
        }
    }

    public static void BeginPlayback()
    {
        lock (Sync)
        {
            if (_playback++ == 0)
            {
                _playbackIdle = NewCompletion();
            }
        }
        try
        {
            CropPrecomputeService.Default.CancelAll();
        }
        catch (Exception ex)
        {
            MfLog.Write("b2-gate: cancel precompute failed · " + ex.GetType().Name);
        }
    }

    public static void EndPlayback()
    {
        lock (Sync)
        {
            if (_playback == 0)
            {
                return;
            }
            if (--_playback == 0)
            {
                _playbackIdle.TrySetResult();
            }
        }
    }

    public static async Task WaitForPlaybackAsync(CancellationToken token)
    {
        while (true)
        {
            Task wait;
            lock (Sync)
            {
                if (_playback == 0)
                {
                    return;
                }
                wait = _playbackIdle.Task;
            }
            await wait.WaitAsync(token).ConfigureAwait(false);
        }
    }

    public static async Task WaitForPrecomputeAsync(CancellationToken token)
    {
        while (true)
        {
            Task wait;
            lock (Sync)
            {
                if (_precompute == 0)
                {
                    return;
                }
                wait = _precomputeIdle.Task;
            }
            await wait.WaitAsync(token).ConfigureAwait(false);
        }
    }

    public static IDisposable EnterPrecompute()
    {
        lock (Sync)
        {
            if (_precompute++ == 0)
            {
                _precomputeIdle = NewCompletion();
            }
        }
        return new PrecomputeLease();
    }

    private static TaskCompletionSource NewCompletion() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed partial class PrecomputeLease : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }
            lock (Sync)
            {
                if (_precompute == 0)
                {
                    return;
                }
                if (--_precompute == 0)
                {
                    _precomputeIdle.TrySetResult();
                }
            }
        }
    }
}
#endif