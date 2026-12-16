#if !HAS_UNO
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace WinDouYin.Controls;

/// <summary>
/// D3D11 max-union crop analyzer worker. It launches the Rust
/// <c>blackbar_max_probe.exe</c> on the 540p shadow URL and returns one static
/// content rectangle. Unlike the NVDEC B2 worker, this path reads the Y plane
/// directly (no BGRA/VideoProcessor) and is cross-vendor.
/// </summary>
public sealed partial class D3d11MaxCropService : IDisposable
{
    private static readonly Regex ShadowPattern =
        new(@"shadow:\s*(\d+)x(\d+)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex FullFramePattern =
        new(@"full_frame=(true|false)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CropPattern =
        new(@"crop\(max-union\):\s*x=(\d+)\s+y=(\d+)\s+w=(\d+)\s+h=(\d+)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex FramesPattern =
        new(@"scan:\s*frames=(\d+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private Process? _process;
    private int _generation;
    private bool _ownsWorkGate;
    private uint _shadowWidth;
    private uint _shadowHeight;
    private bool _fullFrame;
    private int _frames;

    public readonly record struct CropResult(
        uint X, uint Y, uint Width, uint Height,
        uint ShadowWidth, uint ShadowHeight, bool FullFrame, int Frames);

    public event Action<CropResult>? CropReady;

    /// <summary>Worker process is currently alive (or starting).</summary>
    public bool IsRunning => _process is not null;

    public void Start(string input) => StartCore(input, manageWorkGate: true);

    /// <summary>Precompute owns the work gate around this call.</summary>
    internal void StartPrecompute(string input) => StartCore(input, manageWorkGate: false);

    private void StartCore(string input, bool manageWorkGate)
    {
        Stop();
        if (string.IsNullOrWhiteSpace(input))
        {
            return;
        }
        string? worker = FindWorker();
        if (worker is null)
        {
            MfLog.Write("d3d11-max: worker 未找到 · 设 WDY_D3D11MAX_WORKER");
            return;
        }

        // 当前视频扫描优先：等预计算把 gate 交出来后再启动，避免两个探针
        // 同时抢 GPU/解码器。Precompute 自己调用 StartPrecompute，不再重复拿 gate。
        if (manageWorkGate)
        {
            CropPrecomputeStartup.CancelAll();
            D3d11CropWorkGate.Wait();
            _ownsWorkGate = true;
        }

        string workerInput = input;
        if (Uri.TryCreate(input, UriKind.Absolute, out Uri? inputUri) && inputUri.IsFile)
        {
            workerInput = inputUri.LocalPath;
        }

        int generation = ++_generation;
        _shadowWidth = 0;
        _shadowHeight = 0;
        _fullFrame = false;
        _frames = 0;

        var startInfo = new ProcessStartInfo
        {
            FileName = worker,
            WorkingDirectory = Path.GetDirectoryName(worker)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        startInfo.ArgumentList.Add(workerInput);
        // 默认扫描整条视频的 strict max；调试起播可用
        // WDY_D3D11MAX_MAX_FRAMES=<n> 限制前 n 帧（例如 600）。
        string maxFrames = Environment.GetEnvironmentVariable("WDY_D3D11MAX_MAX_FRAMES") ?? "0";
        startInfo.ArgumentList.Add("--frames");
        startInfo.ArgumentList.Add(maxFrames);
        string? density = Environment.GetEnvironmentVariable("WDY_D3D11MAX_EDGE_DENSITY_PCT");
        if (!string.IsNullOrWhiteSpace(density))
        {
            startInfo.ArgumentList.Add("--edge-density-pct");
            startInfo.ArgumentList.Add(density);
        }
        string? hitPct = Environment.GetEnvironmentVariable("WDY_D3D11MAX_EDGE_HIT_PCT");
        if (!string.IsNullOrWhiteSpace(hitPct))
        {
            startInfo.ArgumentList.Add("--edge-hit-pct");
            startInfo.ArgumentList.Add(hitPct);
        }
        string? adapter = Environment.GetEnvironmentVariable("WDY_D3D11MAX_ADAPTER");
        if (string.IsNullOrWhiteSpace(adapter))
        {
            adapter = WinDouYin.CropGpuChoices.AdapterArgument;
        }
        if (!string.IsNullOrWhiteSpace(adapter))
        {
            startInfo.ArgumentList.Add("--adapter");
            startInfo.ArgumentList.Add(adapter);
        }
        MfLog.Write(string.IsNullOrWhiteSpace(adapter)
            ? "d3d11-max: adapter=auto"
            : $"d3d11-max: adapter={adapter}");
        string? pace = Environment.GetEnvironmentVariable("WDY_D3D11MAX_PACE_MS");
        if (!string.IsNullOrWhiteSpace(pace))
        {
            startInfo.ArgumentList.Add("--pace-ms");
            startInfo.ArgumentList.Add(pace);
        }
        string? ffmpegDir = FindFfmpegDir();
        if (ffmpegDir is not null)
        {
            startInfo.Environment["WDY_FFMPEG_DIR"] = ffmpegDir;
        }

        try
        {
            var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => OnLine(generation, e.Data);
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    MfLog.Write("d3d11-max: " + e.Data);
                }
            };
            process.Exited += (_, _) =>
            {
                if (generation == _generation)
                {
                    MfLog.Write($"d3d11-max: worker exit · {process.ExitCode}");
                    Stop();
                }
            };
            if (!process.Start())
            {
                MfLog.Write("d3d11-max: worker 启动失败");
                process.Dispose();
                Stop();
                return;
            }
            _process = process;
                        try
                        {
                            process.PriorityClass = ProcessPriorityClass.BelowNormal;
                        }
                        catch
                        {
                            // Priority is best-effort; the scan still works at normal priority.
                        }
                        process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            MfLog.Write("d3d11-max: worker 启动 · " + Describe(input));
        }
        catch (Exception ex)
        {
            MfLog.Write("d3d11-max: 启动异常 · " + ex.GetType().Name + " · " + ex.Message);
            Stop();
        }
    }

    public void Stop()
    {
        _generation++;
        Process? process = _process;
        _process = null;
        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(500);
                }
            }
            catch (Exception ex)
            {
                MfLog.Write("d3d11-max: stop 异常 · " + ex.Message);
            }
            finally
            {
                process.Dispose();
            }
        }

        if (_ownsWorkGate)
        {
            _ownsWorkGate = false;
            D3d11CropWorkGate.Release();
        }
    }

    private void OnLine(int generation, string? line)
    {
        if (generation != _generation || string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        Match shadow = ShadowPattern.Match(line);
        if (shadow.Success)
        {
            _shadowWidth = uint.Parse(shadow.Groups[1].Value, CultureInfo.InvariantCulture);
            _shadowHeight = uint.Parse(shadow.Groups[2].Value, CultureInfo.InvariantCulture);
            Match full = FullFramePattern.Match(line);
            if (full.Success)
            {
                _fullFrame = full.Groups[1].Value == "true";
            }
            return;
        }

        Match frames = FramesPattern.Match(line);
        if (frames.Success)
        {
            _frames = int.Parse(frames.Groups[1].Value, CultureInfo.InvariantCulture);
            return;
        }

        Match crop = CropPattern.Match(line);
        if (!crop.Success)
        {
            return;
        }
        uint x = uint.Parse(crop.Groups[1].Value, CultureInfo.InvariantCulture);
        uint y = uint.Parse(crop.Groups[2].Value, CultureInfo.InvariantCulture);
        uint width = uint.Parse(crop.Groups[3].Value, CultureInfo.InvariantCulture);
        uint height = uint.Parse(crop.Groups[4].Value, CultureInfo.InvariantCulture);
        MfLog.Write($"d3d11-max: final {width}x{height}+{x}+{y}"
            + $" · shadow {_shadowWidth}x{_shadowHeight}"
            + $" · full={_fullFrame} · frames={_frames}");
        CropReady?.Invoke(new CropResult(x, y, width, height,
            _shadowWidth, _shadowHeight, _fullFrame, _frames));
    }

    private static string? FindWorker()
    {
        string? env = Environment.GetEnvironmentVariable("WDY_D3D11MAX_WORKER");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
        {
            return env;
        }
        string local = Path.Combine(AppContext.BaseDirectory, "blackbar_max_probe.exe");
        if (File.Exists(local))
        {
            return local;
        }
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            string debug = Path.Combine(dir.FullName, "rust", "target", "debug", "examples",
                "blackbar_max_probe.exe");
            if (File.Exists(debug))
            {
                return debug;
            }
            string release = Path.Combine(dir.FullName, "rust", "target", "release", "examples",
                "blackbar_max_probe.exe");
            if (File.Exists(release))
            {
                return release;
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
        for (int i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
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