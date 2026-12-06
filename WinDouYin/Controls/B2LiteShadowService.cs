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
/// turns its final row/column activity into a source rectangle. The worker
/// runs outside the playback thread; this class never blocks the render loop.
/// </summary>
public sealed class B2LiteShadowService : IDisposable
{
    private Process? _process;
    private CancellationTokenSource? _cancel;
    private int _generation;

    public event Action<uint, uint, uint, uint>? ContentRect;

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
        startInfo.ArgumentList.Add(input);
        startInfo.ArgumentList.Add("--dll-dir");
        startInfo.ArgumentList.Add(dllDir);
        startInfo.ArgumentList.Add("--seconds");
        startInfo.ArgumentList.Add("12");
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
                || !root.TryGetProperty("col_pct", out JsonElement colElement)
                || !root.TryGetProperty("mb_grid", out JsonElement gridElement))
            {
                return;
            }
            float[] rows = rowElement.EnumerateArray().Select(v => v.GetSingle()).ToArray();
            float[] cols = colElement.EnumerateArray().Select(v => v.GetSingle()).ToArray();
            int mbWidth = gridElement[0].GetInt32();
            int mbHeight = gridElement[1].GetInt32();
            uint width = root.GetProperty("width").GetUInt32();
            uint height = root.GetProperty("height").GetUInt32();
            if (!TryRect(rows, cols, mbWidth, mbHeight, width, height,
                    out uint x, out uint y, out uint w, out uint h))
            {
                return;
            }
            MfLog.Write($"b2-shadow: rect {x},{y},{w},{h} · {width}x{height}");
            ContentRect?.Invoke(x, y, w, h);
        }
        catch (JsonException)
        {
            // Worker can print a partial line while stdout is closing.
        }
    }

    private static bool TryRect(float[] rows, float[] cols, int mbWidth, int mbHeight,
        uint width, uint height, out uint x, out uint y, out uint w, out uint h)
    {
        int firstRow = -1;
        int lastRow = -1;
        int firstCol = -1;
        int lastCol = -1;
        for (int i = 0; i < rows.Length && i < mbHeight; i++)
        {
            if (rows[i] > 5.0f)
            {
                if (firstRow < 0) firstRow = i;
                lastRow = i;
            }
        }
        for (int i = 0; i < cols.Length && i < mbWidth; i++)
        {
            if (cols[i] > 5.0f)
            {
                if (firstCol < 0) firstCol = i;
                lastCol = i;
            }
        }
        if (firstRow < 0 || firstCol < 0)
        {
            x = y = w = h = 0;
            return false;
        }
        x = (uint)(firstCol * 16);
        y = (uint)(firstRow * 16);
        w = (uint)((lastCol - firstCol + 1) * 16);
        h = (uint)((lastRow - firstRow + 1) * 16);
        if (x >= width || y >= height)
        {
            x = y = w = h = 0;
            return false;
        }
        w = Math.Min(w, width - x);
        h = Math.Min(h, height - y);
        return w > 0 && h > 0;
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