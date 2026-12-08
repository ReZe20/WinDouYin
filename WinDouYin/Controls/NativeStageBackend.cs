#if !HAS_UNO
using System;
using Windows.Media.Playback;

namespace WinDouYin.Controls;

/// <summary>
/// P1 C# host for the Rust <c>windouyin_player.dll</c> core. It deliberately
/// mirrors the mpv backend surface used by <see cref="StagePlayer"/> so the
/// main C# app can switch with <c>WDY_PLAYBACK_BACKEND=native</c> while the
/// existing MF/mpv paths remain untouched. All native calls are owned by
/// <see cref="NativePlayerPresenter"/>'s player thread; this class only keeps
/// state and delegates commands.
/// </summary>
public sealed partial class NativeStageBackend : IDisposable
{
    private MpvAnglePresenter? _presenter;
    private string _loadedUrl = string.Empty;
    private string _pendingPath = string.Empty;
    private double _pendingSeekSeconds;
    private double _queuedSeekSeconds = double.NaN;
    private bool _firstFrameSent;
    private bool _audioOn = true;
    private double _volume = 1.0;
    private MediaPlaybackState _state = MediaPlaybackState.None;
    private readonly B2LiteShadowService _shadow = new();
    private readonly D3d11MaxCropService _d3d11Max = new();
    private bool _autoCropEnabled = MpvStageBackend.AutoCropPreference;
    private string _b2LiteShadowUrl = string.Empty;
    private D3d11MaxCropService.CropResult? _pendingD3d11Crop;
    private bool _cropAnalysisStarted;
    private readonly ID3d11CropCacheStore _d3d11CropStore = JsonD3d11CropCacheStore.Default;
    private string _d3d11CropKey = string.Empty;
    private string _d3d11CropRequestKey = string.Empty;
    private D3d11CropRegion? _cachedD3d11Crop;
    private bool _cachedD3d11CropApplied;
    private IReadOnlyList<CropWorkCandidate> _playbackContext =
        Array.Empty<CropWorkCandidate>();
    private bool _contextQueueReady;

    public NativeStageBackend()
    {
        _shadow.Activity += OnShadowActivity;
        _d3d11Max.CropReady += OnD3d11MaxCropReady;
    }

    public event Action? FirstFrame;
    public event Action<string>? Failed;
    public event Action? Ended;
    public event Action? StateChanged;

    public static bool Enabled =>
        string.Equals(Environment.GetEnvironmentVariable("WDY_PLAYBACK_BACKEND"), "native",
            StringComparison.OrdinalIgnoreCase);

    public string LoadedUrl => _loadedUrl;

    private bool Opening => _presenter?.IsOpening == true;

    public bool HasPresentedFrame(string url) =>
        !Opening && url.Length != 0 && string.Equals(url, _loadedUrl, StringComparison.Ordinal)
        && _presenter?.NativeHasFrame == true;

    public bool HasPresentedFrame(bool _) => !Opening && _presenter?.NativeHasFrame == true;

    public bool IsRevealReady() => !Opening && _presenter?.NativeHasFrame == true && _loadedUrl.Length != 0;

    public double CacheSeconds => 0;

    public string CacheNote() => string.Empty;

    public bool CanSeek => _presenter is not null && !Opening;

    public double Position => Opening ? 0 : _presenter?.NativePosition ?? 0.0;

    public double Duration => Opening ? 0 : _presenter?.NativeDuration ?? 0.0;

    public MediaPlaybackState State => _state;

    public double Rate
    {
        get => 1.0;
        set { }
    }

    public int VideoWidth => Opening ? 0 : _presenter?.NativeVideoWidth ?? 0;

    public int VideoHeight => Opening ? 0 : _presenter?.NativeVideoHeight ?? 0;

    public void AttachAngleSink(MpvAnglePresenter? presenter)
    {
        if (ReferenceEquals(_presenter, presenter))
        {
            return;
        }
        if (_presenter is not null)
        {
            _presenter.Rendered -= OnRendered;
            _presenter.NativeEnded -= OnPresenterEnded;
            _presenter.Failed -= OnPresenterFailed;
            _presenter.DetachNative();
        }
        _presenter = presenter;
        if (presenter is not null)
        {
            presenter.AttachNative();
            presenter.NativeSetVolume(_audioOn ? _volume : 0.0);
            presenter.Failed += OnPresenterFailed;
            presenter.NativeEnded += OnPresenterEnded;
            presenter.Rendered += OnRendered;
            if (_pendingPath.Length != 0)
            {
                presenter.OpenNative(_pendingPath, _pendingSeekSeconds,
                    _state == MediaPlaybackState.Paused);
            }
        }
    }

    public void Open(string url, double startSeconds, StagePlayIntent intent, bool forceReload, string? cacheKey)
    {
        // 主路径直接打开真实 feed URL；FFmpeg 的 http 协议已带 TLS/跳转。
        string path = url;
        _loadedUrl = path;
        _pendingPath = path;
        _pendingSeekSeconds = startSeconds;
        _queuedSeekSeconds = double.NaN;
        _firstFrameSent = false;
        MfLog.Write("native-backend: Open " + DescribeUrl(path));
        _state = intent is StagePlayIntent.Standby or StagePlayIntent.Paused
            ? MediaPlaybackState.Paused
            : MediaPlaybackState.Playing;
        _presenter?.OpenNative(path, startSeconds, _state == MediaPlaybackState.Paused);
        ApplyDebugContentRect();
        _pendingD3d11Crop = null;
        _cropAnalysisStarted = false;
        _cachedD3d11Crop = null;
        _cachedD3d11CropApplied = false;
        _d3d11CropKey = cacheKey?.Trim() ?? string.Empty;
        _d3d11CropRequestKey = string.Empty;
        _contextQueueReady = false;
        _shadow.Stop();
        _d3d11Max.Stop();
        CropPrecomputeStartup.CancelAll();
        // 保留 NVDEC/B2 分支的原有行为：Open 即启动 shadow；D3D11 分支则等首帧后再起扫。
        if (_autoCropEnabled && !IsD3d11CropEngine() && !IsCropEngineOff())
        {
            _shadow.Start(_b2LiteShadowUrl.Length != 0 ? _b2LiteShadowUrl : path);
            _cropAnalysisStarted = true;
        }
        if (_autoCropEnabled
            && IsD3d11CropEngine()
            && _d3d11CropKey.Length != 0
            && _d3d11CropStore.TryGet(_d3d11CropKey, out D3d11CropRegion cached))
        {
            _cachedD3d11Crop = cached;
            MfLog.Write(
                $"crop-cache-d3d11: hit {_d3d11CropKey} · " +
                $"{cached.Width}x{cached.Height}+{cached.X}+{cached.Y} · " +
                $"{cached.SourceWidth}x{cached.SourceHeight}");
        }
        else if (_autoCropEnabled && _d3d11CropKey.Length != 0 && IsD3d11CropEngine())
        {
            MfLog.Write($"crop-cache-d3d11: miss {_d3d11CropKey}");
        }
        StateChanged?.Invoke();
    }

    /// <summary>P3：后台预开下一条，不改变当前 active 的账。</summary>
    public void Preload(string url)
    {
        if (url.Length == 0)
        {
            return;
        }
        MfLog.Write("native-backend: Preload " + DescribeUrl(url));
        _presenter?.PreloadNative(url);
    }

    public void Play()
    {
        if (Opening)
        {
            return;
        }
        _presenter?.NativePlay();
        SetState(MediaPlaybackState.Playing);
    }

    public void Pause()
    {
        if (Opening)
        {
            return;
        }
        _presenter?.NativePause();
        SetState(MediaPlaybackState.Paused);
    }

    public void Stop()
    {
        _shadow.Stop();
        _d3d11Max.Stop();
        _pendingD3d11Crop = null;
        _cropAnalysisStarted = false;
        _cachedD3d11Crop = null;
        _cachedD3d11CropApplied = false;
        _d3d11CropKey = string.Empty;
        _d3d11CropRequestKey = string.Empty;
        _contextQueueReady = false;
        CropPrecomputeStartup.CancelAll();
        _presenter?.NativeStop();
        _loadedUrl = string.Empty;
        _pendingPath = string.Empty;
        _firstFrameSent = false;
        SetState(MediaPlaybackState.None);
    }

    public void Seek(double seconds)
    {
        MfLog.Write($"native-backend: seek {seconds:F2}s · opening={Opening}");
        if (!Opening)
        {
            _presenter?.NativeSeek(seconds);
        }
        else
        {
            // The user often drags the slider while the new video is still
            // opening. Keep the request and apply it after the first render,
            // otherwise it is silently lost and the slider and video diverge.
            _queuedSeekSeconds = seconds;
            MfLog.Write($"native-backend: seek 排队 {seconds:F2}s（Opening）");
        }
    }

    public void SetLoop(bool loop) { }

    public void SetAudioEnabled(bool on)
    {
        _audioOn = on;
        _presenter?.NativeSetVolume(on ? _volume : 0.0);
    }

    public void SetVolume(double volume)
    {
        _volume = Math.Clamp(volume, 0.0, 1.0);
        _presenter?.NativeSetVolume(_audioOn ? _volume : 0.0);
    }

    /// <summary>P4.5: applies a coded-source content rectangle to the native renderer.</summary>
    public void SetContentRect(uint x, uint y, uint width, uint height)
    {
        MfLog.Write($"native-backend: content rect {x},{y},{width},{height}");
        _presenter?.NativeSetContentRect(x, y, width, height);
    }

    private void ApplyDebugContentRect()
    {
        // Local-only visual check hook: WDY_B2_LITE_RECT="x,y,width,height".
        string? raw = Environment.GetEnvironmentVariable("WDY_B2_LITE_RECT");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }
        string[] parts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length == 4
            && uint.TryParse(parts[0], out uint x)
            && uint.TryParse(parts[1], out uint y)
            && uint.TryParse(parts[2], out uint width)
            && uint.TryParse(parts[3], out uint height))
        {
            SetContentRect(x, y, width, height);
        }
        else
        {
            MfLog.Write("native-backend: WDY_B2_LITE_RECT 格式应为 x,y,width,height");
        }
    }

    public void SetVideoSuperResolution(string tag) { }

    public void SetVideoSuperResolutionScale(string tag) { }

    public void SetB2LiteShadowUrl(string url)
    {
        _b2LiteShadowUrl = url ?? string.Empty;
    }

    /// <summary>
    /// Standard page hands its maintained context here. D3D11 precompute filters
    /// out the current item and queues the neighbors after the current scan has
    /// completed; it never opens a player for those neighbors.
    /// </summary>
    public void SetPlaybackContext(IReadOnlyList<CropWorkCandidate>? context)
    {
        _playbackContext = context ?? Array.Empty<CropWorkCandidate>();
        if (_d3d11CropKey.Length != 0 && _contextQueueReady)
        {
            QueueContextPrecompute();
        }
    }

    private void QueueContextPrecompute()
    {
        if (!_autoCropEnabled || _d3d11CropKey.Length == 0 || _playbackContext.Count == 0)
        {
            return;
        }
        int currentIndex = -1;
        for (int i = 0; i < _playbackContext.Count; i++)
        {
            if (string.Equals(_playbackContext[i].VideoId, _d3d11CropKey, StringComparison.Ordinal))
            {
                currentIndex = i;
                break;
            }
        }

        var near = new List<CropWorkCandidate>(2);
        var far = new List<CropWorkCandidate>(2);
        for (int i = 0; i < _playbackContext.Count; i++)
        {
            CropWorkCandidate candidate = _playbackContext[i];
            if (candidate.VideoId.Length == 0
                || candidate.ShadowUrl.Length == 0
                || string.Equals(candidate.VideoId, _d3d11CropKey, StringComparison.Ordinal))
            {
                continue;
            }
            int distance = currentIndex < 0 ? 0 : Math.Abs(i - currentIndex);
            (distance <= 1 ? near : far).Add(candidate);
        }
        if (near.Count != 0)
        {
            CropPrecomputeStartup.Enqueue(near, CropWorkPriority.Next);
        }
        if (far.Count != 0)
        {
            CropPrecomputeStartup.Enqueue(far, CropWorkPriority.Background);
        }
    }

    private void MarkD3d11CropReady()
    {
        _contextQueueReady = true;
        QueueContextPrecompute();
    }

    public void SetAutoCropEnabled(bool enabled)
    {
        _autoCropEnabled = enabled;
        if (!enabled)
        {
            _shadow.Stop();
            _d3d11Max.Stop();
            _pendingD3d11Crop = null;
            _cachedD3d11Crop = null;
            _cachedD3d11CropApplied = false;
        }
        else if (_firstFrameSent && _loadedUrl.Length != 0)
        {
            StartCropAnalysis(_b2LiteShadowUrl.Length != 0 ? _b2LiteShadowUrl : _loadedUrl);
        }
    }

    private void StartCropAnalysis(string fallbackPath)
    {
        _shadow.Stop();
        _d3d11Max.Stop();
        if (!_autoCropEnabled || fallbackPath.Length == 0 || _cropAnalysisStarted)
        {
            return;
        }
        // 命中磁盘缓存的这条视频等首帧直接应用，不再起扫描。
        if (_cachedD3d11Crop is not null && !_cachedD3d11CropApplied && IsD3d11CropEngine())
        {
            return;
        }
        _cropAnalysisStarted = true;
        string engine = CropEngineChoices.RuntimeTag;
        MfLog.Write($"native-backend: crop start · auto={_autoCropEnabled} · engine={engine}"
            + $" · shadow={( _b2LiteShadowUrl.Length != 0 ? "yes" : "no")}");
                if (string.Equals(engine, "off", StringComparison.OrdinalIgnoreCase))
                {
                    MfLog.Write("native-backend: crop engine=off · 不启动检测");
                    return;
                }
                if (string.Equals(engine, "nvdec", StringComparison.OrdinalIgnoreCase))
        {
            _shadow.Start(fallbackPath);
        }
        else
        {
            _d3d11CropRequestKey = _d3d11CropKey;
            _d3d11Max.Start(fallbackPath);
        }
    }

    private void OnD3d11MaxCropReady(D3d11MaxCropService.CropResult result)
    {
        if (!_autoCropEnabled)
        {
            return;
        }
        if (!string.Equals(_d3d11CropRequestKey, _d3d11CropKey, StringComparison.Ordinal))
        {
            MfLog.Write("d3d11-max: 忽略过期任务结果");
            return;
        }
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WDY_B2_LITE_RECT")))
        {
            return;
        }
        if (VideoWidth <= 0 || VideoHeight <= 0)
        {
            _pendingD3d11Crop = result;
            MfLog.Write("d3d11-max: 等待首帧后再应用矩形");
            return;
        }
        ApplyD3d11Crop(result);
    }

    private bool TryApplyCachedD3d11Crop()
    {
        if (!_autoCropEnabled || _cachedD3d11Crop is not { } cached
            || _cachedD3d11CropApplied || !IsD3d11CropEngine())
        {
            return false;
        }
        int mainWidth = VideoWidth;
        int mainHeight = VideoHeight;
        if (mainWidth <= 0 || mainHeight <= 0)
        {
            return false;
        }
        double cachedAspect = cached.SourceWidth / (double)cached.SourceHeight;
        double targetAspect = mainWidth / (double)mainHeight;
        if (Math.Abs(cachedAspect - targetAspect) > 0.02)
        {
            MfLog.Write(
                $"crop-cache-d3d11: aspect mismatch · cache {cached.SourceWidth}x{cached.SourceHeight} " +
                $"vs main {mainWidth}x{mainHeight} · 重新扫描");
            _cachedD3d11Crop = null;
            return false;
        }
        D3d11CropRegion scaled = cached.ScaleTo(mainWidth, mainHeight);
        if (!scaled.IsUsable)
        {
            MfLog.Write("crop-cache-d3d11: scaled rect invalid · 重新扫描");
            _cachedD3d11Crop = null;
            return false;
        }
        _cachedD3d11CropApplied = true;
        _cropAnalysisStarted = true;
        if (scaled.X == 0 && scaled.Y == 0
            && scaled.Width == (uint)mainWidth && scaled.Height == (uint)mainHeight)
        {
            MfLog.Write("crop-cache-d3d11: hit full frame · 不裁剪");
            MarkD3d11CropReady();
            return true;
        }
        MfLog.Write(
            $"crop-cache-d3d11: apply {scaled.Width}x{scaled.Height}+{scaled.X}+{scaled.Y} " +
            $"· main {mainWidth}x{mainHeight}");
        SetContentRect(scaled.X, scaled.Y, scaled.Width, scaled.Height);
        MarkD3d11CropReady();
        return true;
    }

    private void SaveD3d11Crop(int mainWidth, int mainHeight, uint x, uint y, uint width, uint height)
    {
        if (!IsD3d11CropEngine() || _d3d11CropKey.Length == 0
            || mainWidth <= 0 || mainHeight <= 0)
        {
            return;
        }
        _d3d11CropStore.Save(new D3d11CropRegion(
            _d3d11CropKey,
            mainWidth,
            mainHeight,
            x,
            y,
            width,
            height,
            DateTimeOffset.UtcNow,
            JsonD3d11CropCacheStore.CurrentAnalyzerVersion));
    }

    private void ApplyD3d11Crop(D3d11MaxCropService.CropResult result)
    {
        int mainWidth = VideoWidth;
        int mainHeight = VideoHeight;
        if (mainWidth <= 0 || mainHeight <= 0)
        {
            return;
        }
        if (result.FullFrame)
        {
            SaveD3d11Crop(mainWidth, mainHeight, 0, 0, (uint)mainWidth, (uint)mainHeight);
            MfLog.Write("d3d11-max: full frame · 不裁剪");
            MarkD3d11CropReady();
            return;
        }
        uint x = 0;
        uint y = 0;
        uint width = (uint)mainWidth;
        uint height = (uint)mainHeight;
        if (result.Width != 0 && result.Height != 0
            && result.ShadowWidth != 0 && result.ShadowHeight != 0)
        {
            double sx = mainWidth / (double)result.ShadowWidth;
            double sy = mainHeight / (double)result.ShadowHeight;
            x = (uint)Math.Round(result.X * sx);
            y = (uint)Math.Round(result.Y * sy);
            width = (uint)Math.Round(result.Width * sx);
            height = (uint)Math.Round(result.Height * sy);
            if (x >= (uint)mainWidth || y >= (uint)mainHeight)
            {
                x = 0;
                y = 0;
                width = (uint)mainWidth;
                height = (uint)mainHeight;
            }
            if (x + width > (uint)mainWidth)
            {
                width = (uint)mainWidth - x;
            }
            if (y + height > (uint)mainHeight)
            {
                height = (uint)mainHeight - y;
            }
        }
        if (x == 0 && y == 0 && width == (uint)mainWidth && height == (uint)mainHeight)
        {
            SaveD3d11Crop(mainWidth, mainHeight, x, y, width, height);
            MfLog.Write("d3d11-max: 矩形等于全幅 · 不裁剪");
            MarkD3d11CropReady();
            return;
        }
        SaveD3d11Crop(mainWidth, mainHeight, x, y, width, height);
        MfLog.Write($"d3d11-max: apply {width}x{height}+{x}+{y}"
            + $" · main {mainWidth}x{mainHeight}");
        SetContentRect(x, y, width, height);
        MarkD3d11CropReady();
    }

    private static bool IsCropEngineOff() =>
        CropEngineChoices.IsOff(CropEngineChoices.RuntimeTag);

    private static bool IsD3d11CropEngine() =>
        CropEngineChoices.IsD3d11(CropEngineChoices.RuntimeTag);

    private void OnShadowActivity(B2LiteShadowService.B2LiteActivity activity)
    {
        // 调试用：WDY_B2_LITE_RECT 固定矩形时，不让全片统计把它覆盖掉。
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WDY_B2_LITE_RECT")))
        {
            return;
        }
        // 裁剪尺寸必须等全片统计完成；中间流只用于观察进度，不能提前裁。
        if (!activity.Final)
        {
            return;
        }
        if (!_autoCropEnabled)
        {
            return;
        }
        if (activity.RowCounts.Length != 0
            && activity.ColumnCounts.Length != 0
            && activity.Frames != 0)
        {
            _presenter?.NativeSetB2LiteCounts(
                activity.Width,
                activity.Height,
                activity.RowCounts,
                activity.ColumnCounts,
                activity.Frames,
                activity.Luma,
                activity.LumaWidth,
                activity.LumaHeight);
            return;
        }
        _presenter?.NativeSetB2LiteActivity(
            activity.Width,
            activity.Height,
            activity.Rows,
            activity.Columns,
            activity.Luma,
            activity.LumaWidth,
            activity.LumaHeight);
    }

    private void OnPresenterEnded()
    {
        if (_state == MediaPlaybackState.Playing)
        {
            MfLog.Write("native-backend: presenter ended");
            SetState(MediaPlaybackState.None);
            Ended?.Invoke();
        }
    }

    private void OnRendered()
    {
        if (_pendingD3d11Crop is { } pendingCrop)
        {
            _pendingD3d11Crop = null;
            ApplyD3d11Crop(pendingCrop);
        }
        if (!double.IsNaN(_queuedSeekSeconds))
        {
            double seek = _queuedSeekSeconds;
            _queuedSeekSeconds = double.NaN;
            MfLog.Write($"native-backend: 补排队 seek {seek:F2}s");
            _presenter?.NativeSeek(seek);
        }
        if (Opening)
        {
            return;
        }
        double duration = _presenter?.NativeDuration ?? 0.0;
        double position = _presenter?.NativePosition ?? 0.0;
        if (_state == MediaPlaybackState.Playing && duration > 0
            && position >= duration - 0.2)
        {
            MfLog.Write($"native-backend: ended · pos {position:F2}/{duration:F2}s");
            SetState(MediaPlaybackState.None);
            Ended?.Invoke();
        }
        if (_firstFrameSent || _presenter?.NativeHasFrame != true)
        {
            return;
        }
        _firstFrameSent = true;
        FirstFrame?.Invoke();
        if (_cachedD3d11Crop is not null && !_cachedD3d11CropApplied
            && TryApplyCachedD3d11Crop())
        {
            return;
        }
        if (!_cropAnalysisStarted && _autoCropEnabled)
        {
            StartCropAnalysis(_b2LiteShadowUrl.Length != 0 ? _b2LiteShadowUrl : _loadedUrl);
        }
    }

    private void OnPresenterFailed(string detail)
    {
        MfLog.Write("native-backend: presenter 报错 · " + detail);
        Failed?.Invoke(detail);
    }

    private void SetState(MediaPlaybackState state)
    {
        if (_state == state)
        {
            return;
        }
        _state = state;
        StateChanged?.Invoke();
    }

    private static string DescribeUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            || !uri.Scheme.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }
        return uri.GetLeftPart(UriPartial.Path);
    }

    public void Dispose()
    {
        _shadow.Activity -= OnShadowActivity;
        _shadow.Dispose();
        _d3d11Max.CropReady -= OnD3d11MaxCropReady;
        _d3d11Max.Dispose();
        if (_presenter is not null)
        {
            _presenter.Rendered -= OnRendered;
            _presenter.NativeEnded -= OnPresenterEnded;
            _presenter.Failed -= OnPresenterFailed;
            _presenter.DetachNative();
            _presenter = null;
        }
    }
}
#endif
