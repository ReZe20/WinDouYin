using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace WinDouYin.Controls;

/// <summary>
/// One static crop result in <b>coded-source pixel coordinates</b>.
/// The result is independent from the renderer backend (D3D11/D3D12) and from
/// the worker resolution; applying it only scales these source coordinates to
/// the video size that is currently open.
/// </summary>
public readonly record struct CropRegion(
    string VideoId,
    int SourceWidth,
    int SourceHeight,
    uint X,
    uint Y,
    uint Width,
    uint Height,
    DateTimeOffset UpdatedAt,
    string AnalyzerVersion)
{
    public bool IsUsable =>
        VideoId.Length != 0
        && SourceWidth > 0
        && SourceHeight > 0
        && Width > 0
        && Height > 0
        && X < SourceWidth
        && Y < SourceHeight
        && (ulong)X + Width <= (ulong)SourceWidth
        && (ulong)Y + Height <= (ulong)SourceHeight;

    public CropRegion ScaleTo(int sourceWidth, int sourceHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || SourceWidth <= 0 || SourceHeight <= 0)
        {
            return this with { Width = 0, Height = 0 };
        }

        double sx = sourceWidth / (double)SourceWidth;
        double sy = sourceHeight / (double)SourceHeight;
        uint x = (uint)Math.Round(X * sx);
        uint y = (uint)Math.Round(Y * sy);
        uint width = (uint)Math.Round(Width * sx);
        uint height = (uint)Math.Round(Height * sy);
        if (x >= sourceWidth || y >= sourceHeight)
        {
            return this with { Width = 0, Height = 0 };
        }
        width = Math.Min(width, (uint)sourceWidth - x);
        height = Math.Min(height, (uint)sourceHeight - y);
        return this with
        {
            SourceWidth = sourceWidth,
            SourceHeight = sourceHeight,
            X = x,
            Y = y,
            Width = width,
            Height = height,
        };
    }
}

/// <summary>
/// Persisted crop cache. Implementations must treat the video id as the
/// identity and must never store signed playback URLs or cookies.
/// </summary>
public interface ICropRegionStore
{
    bool TryGet(string videoId, out CropRegion region);

    void Save(CropRegion region);
}

/// <summary>
/// Small JSON cache at <c>%LOCALAPPDATA%\\WinDouYin\\crop-cache.json</c>.
/// Writes are atomic; a malformed cache file is treated as empty and is
/// replaced on the next save. Kept deliberately dependency-free for the
/// WinUI host.
/// </summary>
public sealed class JsonCropRegionStore : ICropRegionStore
{
    public const string CurrentAnalyzerVersion = "b2-lite-edge-v3";

    /// <summary>Upper bound for persisted crop rectangles (about 600KB-1MB JSON).</summary>
    public const int MaxEntries = 2000;

    private readonly object _gate = new();
    private readonly Dictionary<string, CropRegion> _regions =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _lastUsedTicks =
        new(StringComparer.Ordinal);
    private readonly string _path;
    private bool _loaded;

    public static JsonCropRegionStore Default { get; } = new();

    public JsonCropRegionStore(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WinDouYin",
            "crop-cache.json");
    }

    public bool TryGet(string videoId, out CropRegion region)
    {
        if (string.IsNullOrWhiteSpace(videoId))
        {
            region = default;
            return false;
        }

        lock (_gate)
        {
            EnsureLoaded();
            if (_regions.TryGetValue(videoId, out region)
                && region.IsUsable
                && region.AnalyzerVersion == CurrentAnalyzerVersion)
            {
                _lastUsedTicks[videoId] = DateTimeOffset.UtcNow.Ticks;
                return true;
            }
            region = default;
            return false;
        }
    }

    /// <summary>清空内存表；磁盘文件由 <see cref="CropCacheService"/> 统一删除。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _regions.Clear();
            _lastUsedTicks.Clear();
            _loaded = true;
        }
    }

    public void Save(CropRegion region)
    {
        region = region with { AnalyzerVersion = CurrentAnalyzerVersion };
        if (!region.IsUsable)
        {
            return;
        }

        lock (_gate)
        {
            EnsureLoaded();
            _regions[region.VideoId] = region;
            _lastUsedTicks[region.VideoId] = DateTimeOffset.UtcNow.Ticks;
            int evicted = EvictIfNeeded();
            try
            {
                WriteAll();
                MfLog.Write(
                    $"crop-cache: save {region.VideoId} · " +
                    $"{region.Width}x{region.Height}+{region.X}+{region.Y} · " +
                    $"{region.SourceWidth}x{region.SourceHeight}" +
                    (evicted != 0 ? $" · evicted {evicted}" : string.Empty));
            }
            catch (Exception ex)
            {
                MfLog.Write(
                    "crop-cache: save failed · " + ex.GetType().Name + " · " + ex.Message);
            }
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }
        _loaded = true;
        try
        {
            if (!File.Exists(_path))
            {
                return;
            }
            string json = File.ReadAllText(_path);
            Dictionary<string, CropRegion>? loaded =
                JsonSerializer.Deserialize(json, CropRegionStoreJsonContext.Default.Regions);
            if (loaded is null)
            {
                return;
            }
            foreach (KeyValuePair<string, CropRegion> pair in loaded)
            {
                CropRegion region = pair.Value;
                if (region.IsUsable
                    && region.AnalyzerVersion == CurrentAnalyzerVersion)
                {
                    _regions[pair.Key] = region;
                    _lastUsedTicks[pair.Key] = region.UpdatedAt.UtcDateTime.Ticks;
                }
            }
            int evicted = EvictIfNeeded();
            MfLog.Write(
                $"crop-cache: loaded {_regions.Count} entries" +
                (evicted != 0 ? $" · trimmed {evicted}" : string.Empty) +
                $" · {_path}");
        }
        catch (Exception ex)
        {
            MfLog.Write(
                "crop-cache: load failed · " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private int EvictIfNeeded()
    {
        int evicted = 0;
        while (_regions.Count > MaxEntries)
        {
            string? oldestKey = null;
            long oldestTicks = long.MaxValue;
            foreach (KeyValuePair<string, CropRegion> pair in _regions)
            {
                long ticks = _lastUsedTicks.TryGetValue(pair.Key, out long used)
                    ? used
                    : pair.Value.UpdatedAt.UtcDateTime.Ticks;
                if (ticks < oldestTicks)
                {
                    oldestTicks = ticks;
                    oldestKey = pair.Key;
                }
            }
            if (oldestKey is null)
            {
                break;
            }
            _regions.Remove(oldestKey);
            _lastUsedTicks.Remove(oldestKey);
            evicted++;
        }
        return evicted;
    }

    private void WriteAll()
    {
        string? directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        string json = JsonSerializer.Serialize(_regions, CropRegionStoreJsonContext.Default.Regions);
        string temp = _path + ".tmp";
        File.WriteAllText(temp, json);
        try
        {
            File.Move(temp, _path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Replace(temp, _path, null);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
        }
    }
}

/// <summary>Priority used when the host feeds neighbouring videos to the crop precomputer.</summary>
public enum CropPriority
{
    Current,
    Next,
    Background,
}

/// <summary>
/// A video that can be analysed without opening a visible player. The host
/// supplies the already-selected shadow URL; the crop service never stores
/// that URL or any signed query in the cache.
/// </summary>
public sealed record CropCandidate(
    string VideoId,
    string ShadowUrl,
    int SourceWidth,
    int SourceHeight);

public sealed record CropAnalysisRequest(
    CropCandidate Candidate,
    CropPriority Priority,
    CancellationToken CancellationToken = default);

/// <summary>
/// Headless B2/CUDA analysis boundary. B2LiteShadowService can implement it
/// now; a CUDA implementation can replace it later without touching cache,
/// playback or UI code.
/// </summary>
public interface ICropAnalyzer
{
    Task<CropRegion?> AnalyzeAsync(
        CropAnalysisRequest request,
        IProgress<double>? progress = null);
}

/// <summary>
/// Host-level precompute boundary. Implementations run one analysis at a
/// time because this machine has a single NVDEC engine.
/// </summary>
public interface ICropPrecomputeQueue
{
    void Enqueue(IEnumerable<CropCandidate> candidates, CropPriority priority);

    void CancelAll();
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(Dictionary<string, CropRegion>), TypeInfoPropertyName = "Regions")]
internal sealed partial class CropRegionStoreJsonContext : JsonSerializerContext { }
