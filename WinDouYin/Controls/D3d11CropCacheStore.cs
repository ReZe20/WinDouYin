using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinDouYin.Controls;

/// <summary>
/// One D3D11 max-union crop result in coded-source pixels. Kept separate from
/// the B2/NVDEC cache so both analyzers can coexist when this branch merges
/// master: different file, different analyzer version, no cross-contamination.
/// </summary>
public readonly record struct D3d11CropRegion(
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
    [JsonIgnore]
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

    public D3d11CropRegion ScaleTo(int sourceWidth, int sourceHeight)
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

/// <summary>Persisted D3D11 crop cache. Never stores URLs or cookies.</summary>
public interface ID3d11CropCacheStore
{
    bool TryGet(string videoId, out D3d11CropRegion region);

    void Save(D3d11CropRegion region);

    int Clear();
}

/// <summary>
/// D3D11-specific JSON cache at
/// <c>%LOCALAPPDATA%\WinDouYin\crop-cache-d3d11.json</c>. The B2/NVDEC path
/// keeps its own <c>crop-cache.json</c> and analyzer version.
/// </summary>
public sealed class JsonD3d11CropCacheStore : ID3d11CropCacheStore
{
    public const string CurrentAnalyzerVersion = "d3d11-max-edge-v2";

    /// <summary>Upper bound for persisted crop rectangles.</summary>
    public const int MaxEntries = 2000;

    private readonly object _gate = new();
    private readonly Dictionary<string, D3d11CropRegion> _regions =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _lastUsedTicks =
        new(StringComparer.Ordinal);
    private readonly string _path;
    private bool _loaded;

    public static JsonD3d11CropCacheStore Default { get; } = new();

    public JsonD3d11CropCacheStore(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WinDouYin",
            "crop-cache-d3d11.json");
    }

    public bool TryGet(string videoId, out D3d11CropRegion region)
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

    public void Save(D3d11CropRegion region)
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
                    $"crop-cache-d3d11: save {region.VideoId} · " +
                    $"{region.Width}x{region.Height}+{region.X}+{region.Y} · " +
                    $"{region.SourceWidth}x{region.SourceHeight}" +
                    (evicted != 0 ? $" · evicted {evicted}" : string.Empty));
            }
            catch (Exception ex)
            {
                MfLog.Write(
                    "crop-cache-d3d11: save failed · " + ex.GetType().Name + " · " + ex.Message);
            }
        }
    }

    /// <summary>Delete the file and clear the in-process dictionary.</summary>
    public int Clear()
    {
        int removed = 0;
        lock (_gate)
        {
            _regions.Clear();
            _lastUsedTicks.Clear();
            _loaded = true;
            try
            {
                if (File.Exists(_path))
                {
                    File.Delete(_path);
                    removed = 1;
                }
                string temp = _path + ".tmp";
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                    removed++;
                }
            }
            catch (Exception ex)
            {
                MfLog.Write(
                    "crop-cache-d3d11: clear failed · " + ex.GetType().Name + " · " + ex.Message);
            }
        }
        return removed;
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
            Dictionary<string, D3d11CropRegion>? loaded =
                JsonSerializer.Deserialize(json, D3d11CropCacheStoreJsonContext.Default.Regions);
            if (loaded is null)
            {
                return;
            }
            foreach (KeyValuePair<string, D3d11CropRegion> pair in loaded)
            {
                D3d11CropRegion region = pair.Value;
                if (region.IsUsable
                    && region.AnalyzerVersion == CurrentAnalyzerVersion)
                {
                    _regions[pair.Key] = region;
                    _lastUsedTicks[pair.Key] = region.UpdatedAt.UtcTicks;
                }
            }
            int evicted = EvictIfNeeded();
            MfLog.Write(
                $"crop-cache-d3d11: loaded {_regions.Count} entries" +
                (evicted != 0 ? $" · trimmed {evicted}" : string.Empty) +
                $" · {_path}");
        }
        catch (Exception ex)
        {
            _regions.Clear();
            _lastUsedTicks.Clear();
            MfLog.Write(
                "crop-cache-d3d11: load failed · " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private int EvictIfNeeded()
    {
        int evicted = 0;
        while (_regions.Count > MaxEntries)
        {
            string? oldestKey = null;
            long oldestTicks = long.MaxValue;
            foreach (KeyValuePair<string, D3d11CropRegion> pair in _regions)
            {
                long ticks = _lastUsedTicks.TryGetValue(pair.Key, out long used)
                    ? used
                    : pair.Value.UpdatedAt.UtcTicks;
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
        string temp = _path + ".tmp";
        string json = JsonSerializer.Serialize(_regions, D3d11CropCacheStoreJsonContext.Default.Regions);
        File.WriteAllText(temp, json);
        File.Move(temp, _path, true);
    }
}

[JsonSerializable(typeof(Dictionary<string, D3d11CropRegion>), TypeInfoPropertyName = "Regions")]
internal sealed partial class D3d11CropCacheStoreJsonContext : JsonSerializerContext { }
