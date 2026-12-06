#if !HAS_UNO
using System;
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
/// scans the whole input in the background, streaming cumulative counts every
/// 30 frames; this class never blocks the render loop and never keeps per-frame
/// stats in memory.
/// </summary>
public sealed class B2LiteShadowService : IDisposable
{
    private Process? _process;
    private CancellationTokenSource? _cancel;
    private int _generation;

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
        uint LumaHeight);

    public event Action<B2LiteActivity>? Activity;

    public void Start(string input)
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

        try
        {
            var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => OnLine(generation, e.Data);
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
                    MfLog.Write($"b2-shadow: worker exit · {process.ExitCode}");
                }
            };
            if (!process.Start())
            {
                MfLog.Write("b2-shadow: worker 启动失败");
                process.Dispose();
                return;
            }
            _process = process;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            MfLog.Write("b2-shadow: worker 启动 · " + Describe(input));
        }
        catch (Exception ex)
        {
            MfLog.Write("b2-shadow: 启动异常 · " + ex.GetType().Name + " · " + ex.Message);
            Stop();
        }
    }

    public void Stop()
    {
        _generation++;
        _cancel?.Cancel();
        _cancel?.Dispose();
        _cancel = null;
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

    private void OnLine(int generation, string? line)
    {
        if (generation != _generation || string.IsNullOrWhiteSpace(line))
        {
            return;
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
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
            bool final = root.TryGetProperty("final", out JsonElement finalElement)
                && finalElement.ValueKind == JsonValueKind.True;
            MfLog.Write($"b2-shadow: activity {(final ? "final" : "partial")} {rows.Length}x{cols.Length} · {width}x{height}"
                + (luma is null ? "" : $" · luma {lumaWidth}x{lumaHeight}"));
            Activity?.Invoke(new B2LiteActivity(final, rows, cols, rowCounts, columnCounts,
                frames, width, height, luma, lumaWidth, lumaHeight));
        }
        catch (JsonException)
        {
            // Worker can print a partial line while stdout is closing.
        }
    }

    private static string? FindWorker()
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

    private static string? FindFfmpegDir()
    {
        string? env = Environment.GetEnvironmentVariable("WDY_FFMPEG_DIR");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(Path.Combine(env, "avformat-62.dll")))
        {
            return env;
        }
        string native = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native");
        if (File.Exists(Path.Combine(native, "avformat-62.dll")))
        {
            return native;
        }
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        for (int i = 0; i < 7 && dir is not null; i++, dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "WinDouYin.Mpv", "native", "win-x64");
            if (File.Exists(Path.Combine(candidate, "avformat-62.dll")))
            {
                return candidate;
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