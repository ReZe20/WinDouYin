#if !HAS_UNO
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WinDouYin.Controls;

/// <summary>
/// P4.5b: launches the C++ NVDEC shadow worker for a native playback URL and
/// turns its full-input row/column counts into a source rectangle. The worker
/// scans the whole input in the background, emits only a small frame-number
/// progress line every 30 frames, and emits the full cumulative result once at
/// EOF; this class never blocks the render loop and never keeps per-frame stats
/// in memory.
/// </summary>
public sealed class B2LiteShadowService : IDisposable
{
    private Process? _process;
    private CancellationTokenSource? _cancel;
    private CancellationTokenSource? _persistentCancel;
    private Task? _persistentTask;
    private static readonly B2LiteShadowWorker PersistentWorker = B2LiteShadowWorker.Shared;
    private int _generation;
    private bool _playbackGate;

    public readonly record struct B2LiteActivity(
        bool Final,
        float[] Rows,
        float[] Columns,
        ulong[] RowCounts,
        ulong[] ColumnCounts,
        ulong Frames,
        uint Width,
        uint Height,
        byte[]? Luma,
        uint LumaWidth,
        uint LumaHeight,
        byte[]? RowBright,
        byte[]? ColBright,
        bool FullFrame = false);

    public event Action<B2LiteActivity>? Activity;

    public void Start(string input, bool playback = true)
    {
        Stop();
        if (string.IsNullOrWhiteSpace(input))
        {
            return;
        }
        string? worker = FindWorker();
        if (worker is null)
        {
            MfLog.Write("b2-shadow: worker 未找到 · 设 WDY_NVDEC_WORKER");
            return;
        }
        string? dllDir = FindFfmpegDir();
        if (dllDir is null)
        {
            MfLog.Write("b2-shadow: FFmpeg DLL 目录未找到");
            return;
        }

        string workerInput = input;
        if (Uri.TryCreate(input, UriKind.Absolute, out Uri? inputUri) && inputUri.IsFile)
        {
            // Local probe / 本地回放会传 file:///…；NVDEC worker 的 avformat 要
            // 文件系统路径，不能吃百分号编码的 file URI（实测 -22）。
            workerInput = inputUri.LocalPath;
        }

        int generation = ++_generation;
        if (UsePersistentWorker() && playback)
        {
            StartPersistent(input, generation);
            return;
        }
        _cancel = new CancellationTokenSource();
        var startInfo = new ProcessStartInfo
        {
            FileName = worker,
            WorkingDirectory = Path.GetDirectoryName(worker)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("--input");
        startInfo.ArgumentList.Add(workerInput);
        startInfo.ArgumentList.Add("--dll-dir");
        startInfo.ArgumentList.Add(dllDir);
        startInfo.ArgumentList.Add("--seconds");
        startInfo.ArgumentList.Add("0");
        startInfo.ArgumentList.Add("--max-frames");
        startInfo.ArgumentList.Add("0");
        bool binary = !string.Equals(
            Environment.GetEnvironmentVariable("WDY_B2_PROTOCOL"),
            "json",
            StringComparison.OrdinalIgnoreCase);
        if (binary)
        {
            startInfo.ArgumentList.Add("--binary");
        }
        if (playback)
        {
            EnterPlaybackGate();
        }

        try
        {
            var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            if (!binary)
            {
                process.OutputDataReceived += (_, e) => OnLine(generation, e.Data);
            }
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    MfLog.Write("b2-shadow: " + e.Data);
                }
            };
            process.Exited += (_, _) =>
            {
                if (generation == _generation)
                {
                    LeavePlaybackGate();
                    MfLog.Write($"b2-shadow: worker exit · {process.ExitCode}");
                }
            };
            if (!process.Start())
            {
                MfLog.Write("b2-shadow: worker 启动失败");
                process.Dispose();
                LeavePlaybackGate();
                return;
            }
            _process = process;
            if (binary)
            {
                _ = Task.Run(() => ReadBinaryAsync(
                    generation, process.StandardOutput.BaseStream, _cancel.Token));
            }
            else
            {
                process.BeginOutputReadLine();
            }
            process.BeginErrorReadLine();
            MfLog.Write("b2-shadow: worker 启动 · " + Describe(input)
                + (binary ? " · binary" : " · json"));
        }
        catch (Exception ex)
        {
            MfLog.Write("b2-shadow: 启动异常 · " + ex.GetType().Name + " · " + ex.Message);
            Stop();
        }
    }

    /// <summary>
    /// Current-video analysis can share the long-lived serve process too. The
    /// one-shot binary path stays available with WDY_B2_CURRENT_PERSISTENT=0.
    /// Cancellation still kills the serve process: this keeps NVDEC from
    /// inheriting a half-decoded job, at the cost of a fresh process when the
    /// user changes video mid-analysis.
    /// </summary>
    private static bool UsePersistentWorker()
    {
        return !string.Equals(
            Environment.GetEnvironmentVariable("WDY_B2_CURRENT_PERSISTENT"),
            "0",
            StringComparison.Ordinal);
    }

    private void StartPersistent(string input, int generation)
    {
        // A new current item always wins over a still-running current job.
        // Stop() alone only cancels a token; if the old job was already in a
        // long NVDEC scan (or the old backend was replaced before its Stop
        // ran), the serve worker would otherwise queue the new job behind it.
        PersistentWorker.CancelCurrentJob();
        var cancel = new CancellationTokenSource();
        _persistentCancel = cancel;
        EnterPlaybackGate();
        _persistentTask = Task.Run(async () =>
        {
            try
            {
                // BeginPlayback cancelled precompute; wait for the old
                // precompute lease/process to actually drain before starting a
                // new NVDEC scan. Otherwise both workers overlap at switch.
                await B2NvdecCoordinator
                    .WaitForPrecomputeAsync(cancel.Token)
                    .ConfigureAwait(false);
                B2LiteActivity activity = await PersistentWorker
                    .AnalyzeAsync(input, cancel.Token)
                    .ConfigureAwait(false);
                if (generation == _generation)
                {
                    MfLog.Write(
                        $"b2-shadow: persistent final {activity.Width}x{activity.Height} · " +
                        $"{activity.Frames} frames");
                    Activity?.Invoke(activity);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (generation == _generation)
                {
                    MfLog.Write(
                        "b2-shadow: persistent job failed · " + ex.GetType().Name +
                        " · " + ex.Message);
                }
            }
            finally
            {
                if (generation == _generation)
                {
                    LeavePlaybackGate();
                    if (ReferenceEquals(_persistentCancel, cancel))
                    {
                        _persistentCancel = null;
                        _persistentTask = null;
                    }
                }
            }
        });
        MfLog.Write("b2-shadow: persistent 启动 · " + Describe(input));
    }

    public void Stop()
    {
        _generation++;
        LeavePlaybackGate();
        _cancel?.Cancel();
        _cancel?.Dispose();
        _cancel = null;
        CancellationToken persistentToken = _persistentCancel?.Token ?? default;
        _persistentCancel?.Cancel();
        _persistentCancel?.Dispose();
        _persistentCancel = null;
        _persistentTask = null;
        if (persistentToken.CanBeCanceled)
        {
            PersistentWorker.CancelCurrentJob(persistentToken);
        }
        Process? process = _process;
        _process = null;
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
            MfLog.Write("b2-shadow: stop 异常 · " + ex.Message);
        }
        finally
        {
            process.Dispose();
        }
    }

    private void EnterPlaybackGate()
    {
        if (_playbackGate)
        {
            return;
        }
        _playbackGate = true;
        B2NvdecCoordinator.BeginPlayback();
    }

    private void LeavePlaybackGate()
    {
        if (!_playbackGate)
        {
            return;
        }
        _playbackGate = false;
        B2NvdecCoordinator.EndPlayback();
    }

    private void OnLine(int generation, string? line)
    {
        if (generation != _generation || string.IsNullOrWhiteSpace(line))
        {
            return;
        }
        try
        {
            bool isFinal = line.Contains("\"final\":true", StringComparison.Ordinal);
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (!isFinal)
            {
                if (root.TryGetProperty("frames", out JsonElement progressFramesElement)
                    && progressFramesElement.GetUInt64() is ulong progressFrames
                    && progressFrames > 0)
                {
                    Activity?.Invoke(new B2LiteActivity(
                        false,
                        Array.Empty<float>(),
                        Array.Empty<float>(),
                        Array.Empty<ulong>(),
                        Array.Empty<ulong>(),
                        progressFrames,
                        0,
                        0,
                        null,
                        0,
                        0,
                        null,
                        null));
                }
                return;
            }
            if (root.TryGetProperty("full_frame", out JsonElement fullFrameElement)
                && fullFrameElement.GetBoolean())
            {
                uint fullWidth = root.TryGetProperty("width", out JsonElement fullWidthElement)
                    ? fullWidthElement.GetUInt32()
                    : 0;
                uint fullHeight = root.TryGetProperty("height", out JsonElement fullHeightElement)
                    ? fullHeightElement.GetUInt32()
                    : 0;
                ulong fullFrames = root.TryGetProperty("frames", out JsonElement fullFramesElement)
                    ? fullFramesElement.GetUInt64()
                    : 0;
                MfLog.Write(
                    $"b2-shadow: full frame {fullWidth}x{fullHeight} · {fullFrames} frames · skip scan");
                Activity?.Invoke(new B2LiteActivity(
                    true,
                    Array.Empty<float>(),
                    Array.Empty<float>(),
                    Array.Empty<ulong>(),
                    Array.Empty<ulong>(),
                    fullFrames,
                    fullWidth,
                    fullHeight,
                    null,
                    0,
                    0,
                    null,
                    null,
                    FullFrame: true));
                return;
            }
            if (!root.TryGetProperty("row_pct", out JsonElement rowElement)
                || !root.TryGetProperty("col_pct", out JsonElement colElement))
            {
                return;
            }
            float[] rows = rowElement.EnumerateArray().Select(v => v.GetSingle()).ToArray();
            float[] cols = colElement.EnumerateArray().Select(v => v.GetSingle()).ToArray();
            uint width = root.GetProperty("width").GetUInt32();
            uint height = root.GetProperty("height").GetUInt32();
            if (rows.Length == 0 || cols.Length == 0)
            {
                return;
            }
            byte[]? luma = null;
            uint lumaWidth = 0;
            uint lumaHeight = 0;
            bool final = true;
            byte[]? rowBright = null;
            byte[]? colBright = null;
            if (final)
            {
                if (root.TryGetProperty("row_bright", out JsonElement rowBrightElement))
                {
                    rowBright = rowBrightElement.EnumerateArray().Select(v => v.GetByte()).ToArray();
                }
                if (root.TryGetProperty("col_bright", out JsonElement colBrightElement))
                {
                    colBright = colBrightElement.EnumerateArray().Select(v => v.GetByte()).ToArray();
                }
            }
            if (root.TryGetProperty("luma", out JsonElement lumaElement)
                && root.TryGetProperty("luma_width", out JsonElement lumaWidthElement)
                && root.TryGetProperty("luma_height", out JsonElement lumaHeightElement))
            {
                luma = lumaElement.EnumerateArray().Select(v => v.GetByte()).ToArray();
                lumaWidth = lumaWidthElement.GetUInt32();
                lumaHeight = lumaHeightElement.GetUInt32();
            }
            ulong[] rowCounts = root.TryGetProperty("row_counts", out JsonElement rowCountsElement)
                ? rowCountsElement.EnumerateArray().Select(v => v.GetUInt64()).ToArray()
                : Array.Empty<ulong>();
            ulong[] columnCounts = root.TryGetProperty("col_counts", out JsonElement columnCountsElement)
                ? columnCountsElement.EnumerateArray().Select(v => v.GetUInt64()).ToArray()
                : Array.Empty<ulong>();
            ulong frames = root.TryGetProperty("frames", out JsonElement framesElement)
                ? framesElement.GetUInt64()
                : 0;
            MfLog.Write($"b2-shadow: activity {(final ? "final" : "partial")} {rows.Length}x{cols.Length} · {width}x{height}"
                + (luma is null ? "" : $" · luma {lumaWidth}x{lumaHeight}")
                + (rowBright is null ? "" : $" · edge {rowBright.Length}/{colBright?.Length}"));
            Activity?.Invoke(new B2LiteActivity(final, rows, cols, rowCounts, columnCounts,
                frames, width, height, luma, lumaWidth, lumaHeight, rowBright, colBright));
        }
        catch (JsonException)
        {
            // Worker can print a partial line while stdout is closing.
        }
    }

    private static async Task<bool> ReadExactAsync(
        Stream stream, Memory<byte> buffer, CancellationToken token)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer[offset..], token).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }
            offset += read;
        }
        return true;
    }

    private async Task ReadBinaryAsync(int generation, Stream stream, CancellationToken token)
    {
        const int HeaderSize = 72;
        const uint Magic = 0x32594457u;
        byte[] header = new byte[HeaderSize];
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!await ReadExactAsync(stream, header, token).ConfigureAwait(false))
                {
                    break;
                }
                if (generation != _generation)
                {
                    break;
                }
                if (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4)) != Magic)
                {
                    MfLog.Write("b2-shadow: binary 头无效");
                    break;
                }
                ushort version = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4, 2));
                ushort kind = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6, 2));
                if (version != 1 || (kind != 1 && kind != 2))
                {
                    MfLog.Write($"b2-shadow: binary 头不支持 · v{version} kind{kind}");
                    break;
                }
                uint payloadBytes = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
                uint width = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12, 4));
                uint height = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16, 4));
                ulong frames = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(36, 8));
                if (kind == 1)
                {
                    if (payloadBytes != 0)
                    {
                        MfLog.Write("b2-shadow: binary 进度包非法");
                        break;
                    }
                    if (frames > 0)
                    {
                        Activity?.Invoke(new B2LiteActivity(
                            false,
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
                            null));
                    }
                    continue;
                }

                byte[] payload = new byte[payloadBytes];
                if (!await ReadExactAsync(stream, payload, token).ConfigureAwait(false))
                {
                    break;
                }
                uint lumaWidth = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(44, 4));
                uint lumaHeight = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(48, 4));
                uint rowBrightBytes = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(52, 4));
                uint colBrightBytes = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(56, 4));
                uint rowCountBytes = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(60, 4));
                uint colCountBytes = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(64, 4));
                uint fullFlags = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(68, 4));
                bool fullFrame = (fullFlags & 1u) != 0;
                int lumaBytes = checked((int)(lumaWidth * lumaHeight));
                int expected = checked(lumaBytes + (int)rowBrightBytes + (int)colBrightBytes
                    + (int)rowCountBytes + (int)colCountBytes);
                if (expected != payload.Length || rowCountBytes % 8 != 0 || colCountBytes % 8 != 0)
                {
                    MfLog.Write($"b2-shadow: binary 载荷长度不符 · {payload.Length}/{expected}");
                    break;
                }
                int offset = 0;
                byte[]? luma = null;
                if (lumaBytes > 0)
                {
                    luma = payload.AsSpan(offset, lumaBytes).ToArray();
                    offset += lumaBytes;
                }
                byte[] rowBright = payload.AsSpan(offset, (int)rowBrightBytes).ToArray();
                offset += (int)rowBrightBytes;
                byte[] colBright = payload.AsSpan(offset, (int)colBrightBytes).ToArray();
                offset += (int)colBrightBytes;
                ulong[] rowCounts = new ulong[rowCountBytes / 8];
                for (int i = 0; i < rowCounts.Length; i++)
                {
                    rowCounts[i] = BinaryPrimitives.ReadUInt64LittleEndian(
                        payload.AsSpan(offset + i * 8, 8));
                }
                offset += (int)rowCountBytes;
                ulong[] colCounts = new ulong[colCountBytes / 8];
                for (int i = 0; i < colCounts.Length; i++)
                {
                    colCounts[i] = BinaryPrimitives.ReadUInt64LittleEndian(
                        payload.AsSpan(offset + i * 8, 8));
                }
                if (generation != _generation)
                {
                    break;
                }
                MfLog.Write($"b2-shadow: activity final {rowBright.Length}x{colBright.Length} · {width}x{height}"
                    + (luma is null ? "" : $" · luma {lumaWidth}x{lumaHeight}")
                    + $" · edge {rowBright.Length}/{colBright.Length}");
                Activity?.Invoke(new B2LiteActivity(
                    true,
                    Array.Empty<float>(),
                    Array.Empty<float>(),
                    rowCounts,
                    colCounts,
                    frames,
                    width,
                    height,
                    luma,
                    lumaWidth,
                    lumaHeight,
                    rowBright,
                    colBright,
                    FullFrame: fullFrame));
                break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (generation == _generation)
            {
                MfLog.Write("b2-shadow: binary 读异常 · " + ex.GetType().Name
                    + " · " + ex.Message);
            }
        }
    }

    internal static string? FindWorker()
    {
        string? env = Environment.GetEnvironmentVariable("WDY_NVDEC_WORKER");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
        {
            return env;
        }
        string local = Path.Combine(AppContext.BaseDirectory, "b2_lite_nvdec_worker.exe");
        if (File.Exists(local))
        {
            return local;
        }
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        for (int i = 0; i < 7 && dir is not null; i++, dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "tools", "nvdec-worker",
                "b2_lite_nvdec_worker.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    internal static string? FindFfmpegDir()
    {
        string? env = Environment.GetEnvironmentVariable("WDY_FFMPEG_DIR");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(Path.Combine(env, "avformat-62.dll")))
        {
            return env;
        }
        // 随包副本：WinDouYin.csproj 把 native/ffmpeg/win-x64 拷到输出根下的 ffmpeg/
        string bundled = Path.Combine(AppContext.BaseDirectory, "ffmpeg");
        if (File.Exists(Path.Combine(bundled, "avformat-62.dll")))
        {
            return bundled;
        }
        string native = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native");
        if (File.Exists(Path.Combine(native, "avformat-62.dll")))
        {
            return native;
        }
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        for (int i = 0; i < 7 && dir is not null; i++, dir = dir.Parent)
        {
            // 开发树：<repo>/native/ffmpeg/win-x64；旧的 WinDouYin.Mpv 位置留作回退
            string repoTree = Path.Combine(dir.FullName, "native", "ffmpeg", "win-x64");
            if (File.Exists(Path.Combine(repoTree, "avformat-62.dll")))
            {
                return repoTree;
            }
            string legacy = Path.Combine(dir.FullName, "WinDouYin.Mpv", "native", "win-x64");
            if (File.Exists(Path.Combine(legacy, "avformat-62.dll")))
            {
                return legacy;
            }
        }
        return null;
    }

    private static string Describe(string input)
    {
        return Uri.TryCreate(input, UriKind.Absolute, out Uri? uri)
            ? uri.GetLeftPart(UriPartial.Path)
            : input;
    }

    public void Dispose() => Stop();
}
#endif