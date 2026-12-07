#if !HAS_UNO
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WinDouYin.Controls;

/// <summary>
/// Long-lived B2 shadow worker host. The process stays alive across crop
/// precompute jobs; each job is one input path line on stdin and one final
/// JSONL line on stdout. A cancellation or timeout kills the process so the
/// next job cannot inherit a half-decoded NVDEC state.
/// </summary>
internal sealed partial class B2LiteShadowWorker : IDisposable
{
    private static readonly TimeSpan JobTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan IdleTimeout = ReadIdleTimeout();

    /// <summary>
    /// One serve process for both current-video B2 and crop precompute. Two
    /// owners used to create two NVDEC scans at the same time; sharing the
    /// worker makes cancellation and the single-process invariant real.
    /// </summary>
    internal static B2LiteShadowWorker Shared { get; } = new();

    private static B2LiteShadowWorker? _active;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private Process? _process;
    private StreamWriter? _stdin;
    private Timer? _idleTimer;
    private TaskCompletionSource<B2LiteShadowService.B2LiteActivity>? _pending;
    private CancellationToken _pendingToken;
    private int _generation;

    static B2LiteShadowWorker()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
    }

    private static TimeSpan ReadIdleTimeout()
    {
        string? raw = Environment.GetEnvironmentVariable("WDY_B2_IDLE_SECONDS");
        return int.TryParse(raw, out int seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromSeconds(60);
    }

    public B2LiteShadowWorker()
    {
        _active = this;
    }

    /// <summary>
    /// Current B2 has priority over a previous current-video job. Only an
    /// in-flight job is killed; an idle serve process is kept for reuse.
    /// </summary>
    internal void CancelCurrentJob()
    {
        bool busy;
        lock (_sync)
        {
            busy = _pending is not null;
        }
        if (busy)
        {
            Stop();
        }
    }

    /// <summary>
    /// Cancel only if the in-flight job belongs to this caller. A stale
    /// backend's Stop must not kill a newer current-video job.
    /// </summary>
    internal void CancelCurrentJob(CancellationToken owner)
    {
        bool busy;
        lock (_sync)
        {
            busy = _pending is not null && _pendingToken == owner;
        }
        if (busy)
        {
            Stop();
        }
    }

    public async Task<B2LiteShadowService.B2LiteActivity> AnalyzeAsync(
        string input, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            throw new ArgumentException("input is empty", nameof(input));
        }

        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Start();
            var completion = new TaskCompletionSource<B2LiteShadowService.B2LiteActivity>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            int generation;
            lock (_sync)
            {
                if (_pending is not null)
                {
                    throw new InvalidOperationException("B2 shadow worker is already busy");
                }
                generation = ++_generation;
                _pending = completion;
                _pendingToken = token;
            }

            try
            {
                await _stdin!.WriteLineAsync(input.AsMemory(), token).ConfigureAwait(false);
                await _stdin.FlushAsync(token).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(JobTimeout);
                return await completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                StopIfOwns(completion);
                throw;
            }
            catch (Exception)
            {
                StopIfOwns(completion);
                throw;
            }
            finally
            {
                lock (_sync)
                {
                    if (generation == _generation)
                    {
                        _pending = null;
                        _pendingToken = default;
                    }
                }
            }
        }
        finally
        {
            _gate.Release();
            TouchIdle();
        }
    }

    private void Start()
    {
        if (_process is { HasExited: false })
        {
            return;
        }
        Stop();

        string? worker = B2LiteShadowService.FindWorker();
        string? dllDir = B2LiteShadowService.FindFfmpegDir();
        if (worker is null || dllDir is null)
        {
            throw new InvalidOperationException("B2 shadow worker or FFmpeg DLL missing");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = worker,
            WorkingDirectory = Path.GetDirectoryName(worker)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
        };
        startInfo.ArgumentList.Add("--serve");
        startInfo.ArgumentList.Add("--dll-dir");
        startInfo.ArgumentList.Add(dllDir);
        startInfo.ArgumentList.Add("--seconds");
        startInfo.ArgumentList.Add("0");
        startInfo.ArgumentList.Add("--max-frames");
        startInfo.ArgumentList.Add("0");

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                MfLog.Write("b2-shadow: " + e.Data);
            }
        };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("B2 shadow worker failed to start");
        }

        lock (_sync)
        {
            _process = process;
            _stdin = process.StandardInput;
            _generation++;
        }
        process.BeginErrorReadLine();
        _ = Task.Run(() => ReadLoopAsync(process.StandardOutput, process));
        MfLog.Write("b2-shadow: serve 启动 · " + worker);
        TouchIdle();
    }

    private async Task ReadLoopAsync(StreamReader stdout, Process process)
    {
        try
        {
            while (await stdout.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }
                if (!line.Contains("\"final\":true", StringComparison.Ordinal))
                {
                    continue;
                }
                B2LiteShadowService.B2LiteActivity? activity = ParseFinal(line);
                TaskCompletionSource<B2LiteShadowService.B2LiteActivity>? pending;
                lock (_sync)
                {
                    pending = _pending;
                    _pending = null;
                }
                if (activity is { } value)
                {
                    pending?.TrySetResult(value);
                }
                else
                {
                    pending?.TrySetException(new InvalidDataException("B2 shadow final line invalid"));
                }
            }
        }
        catch (Exception ex)
        {
            FailPending(ex, process);
        }
        finally
        {
            FailPending(new IOException("B2 shadow worker exited"), process);
            process.Dispose();
            lock (_sync)
            {
                if (ReferenceEquals(_process, process))
                {
                    _process = null;
                    _stdin = null;
                }
            }
        }
    }

    private void FailPending(Exception error, Process? owner = null)
    {
        TaskCompletionSource<B2LiteShadowService.B2LiteActivity>? pending;
        lock (_sync)
        {
            // An old worker's stdout closes after a new job has started. It
            // must not fail the new job's completion source.
            if (owner is not null && !ReferenceEquals(_process, owner))
            {
                return;
            }
            pending = _pending;
            _pending = null;
        }
        pending?.TrySetException(error);
    }

    private static B2LiteShadowService.B2LiteActivity? ParseFinal(string line)
    {
        using JsonDocument doc = JsonDocument.Parse(line);
        JsonElement root = doc.RootElement;
        if (!root.TryGetProperty("final", out JsonElement finalElement)
            || !finalElement.GetBoolean())
        {
            return null;
        }
        uint width = root.TryGetProperty("width", out JsonElement widthElement)
            ? widthElement.GetUInt32()
            : 0;
        uint height = root.TryGetProperty("height", out JsonElement heightElement)
            ? heightElement.GetUInt32()
            : 0;
        ulong frames = root.TryGetProperty("frames", out JsonElement framesElement)
            ? framesElement.GetUInt64()
            : 0;
        if (root.TryGetProperty("full_frame", out JsonElement fullFrameElement)
            && fullFrameElement.GetBoolean())
        {
            return new B2LiteShadowService.B2LiteActivity(
                true,
                Array.Empty<float>(),
                Array.Empty<float>(),
                Array.Empty<ulong>(),
                Array.Empty<ulong>(),
                frames,
                width,
                height,
                null,
                0,
                0,
                null,
                null,
                FullFrame: true);
        }
        if (!root.TryGetProperty("row_pct", out JsonElement rowElement)
            || !root.TryGetProperty("col_pct", out JsonElement colElement))
        {
            return null;
        }

        float[] rows = rowElement.EnumerateArray().Select(v => v.GetSingle()).ToArray();
        float[] cols = colElement.EnumerateArray().Select(v => v.GetSingle()).ToArray();
        if (rows.Length == 0 || cols.Length == 0)
        {
            return null;
        }
        byte[]? luma = null;
        uint lumaWidth = 0;
        uint lumaHeight = 0;
        if (root.TryGetProperty("luma", out JsonElement lumaElement)
            && root.TryGetProperty("luma_width", out JsonElement lumaWidthElement)
            && root.TryGetProperty("luma_height", out JsonElement lumaHeightElement))
        {
            luma = lumaElement.EnumerateArray().Select(v => v.GetByte()).ToArray();
            lumaWidth = lumaWidthElement.GetUInt32();
            lumaHeight = lumaHeightElement.GetUInt32();
        }
        byte[]? rowBright = root.TryGetProperty("row_bright", out JsonElement rowBrightElement)
            ? rowBrightElement.EnumerateArray().Select(v => v.GetByte()).ToArray()
            : null;
        byte[]? colBright = root.TryGetProperty("col_bright", out JsonElement colBrightElement)
            ? colBrightElement.EnumerateArray().Select(v => v.GetByte()).ToArray()
            : null;
        ulong[] rowCounts = root.TryGetProperty("row_counts", out JsonElement rowCountsElement)
            ? rowCountsElement.EnumerateArray().Select(v => v.GetUInt64()).ToArray()
            : Array.Empty<ulong>();
        ulong[] colCounts = root.TryGetProperty("col_counts", out JsonElement colCountsElement)
            ? colCountsElement.EnumerateArray().Select(v => v.GetUInt64()).ToArray()
            : Array.Empty<ulong>();
        return new B2LiteShadowService.B2LiteActivity(
            true, rows, cols, rowCounts, colCounts, frames, width, height,
            luma, lumaWidth, lumaHeight, rowBright, colBright);
    }

    private void TouchIdle()
    {
        lock (_sync)
        {
            if (_process is null)
            {
                return;
            }
            _idleTimer ??= new Timer(_ => StopIfIdle(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _idleTimer.Change(IdleTimeout, Timeout.InfiniteTimeSpan);
        }
    }

    private void StopIfIdle()
    {
        if (_gate.CurrentCount == 0)
        {
            return;
        }
        lock (_sync)
        {
            if (_pending is not null || _process is null)
            {
                return;
            }
        }
        MfLog.Write("b2-shadow: serve 空闲退场");
        Stop();
    }

    private void StopIfOwns(
        TaskCompletionSource<B2LiteShadowService.B2LiteActivity> completion)
    {
        lock (_sync)
        {
            // A precompute job cancelled after a newer current-video job
            // started must not kill the newer serve process.
            if (!ReferenceEquals(_pending, completion))
            {
                return;
            }
        }
        Stop();
    }

    private void Stop()
    {
        Process? process;
        StreamWriter? stdin;
        Timer? idleTimer;
        TaskCompletionSource<B2LiteShadowService.B2LiteActivity>? pending;
        lock (_sync)
        {
            _generation++;
            process = _process;
            stdin = _stdin;
            idleTimer = _idleTimer;
            _process = null;
            _stdin = null;
            _idleTimer = null;
            pending = _pending;
            _pending = null;
            _pendingToken = default;
        }
        // A killed job must not keep AnalyzeAsync waiting until JobTimeout:
        // it holds the shared semaphore, which would block the next current job.
        pending?.TrySetCanceled();
        idleTimer?.Dispose();
        try
        {
            stdin?.Dispose();
        }
        catch
        {
        }
        if (process is null)
        {
            return;
        }
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("b2-shadow: serve stop 异常 · " + ex.Message);
        }
        finally
        {
            process.Dispose();
        }
    }

    private static void Shutdown()
    {
        _active?.Stop();
    }

    public void Dispose() => Stop();
}
#endif