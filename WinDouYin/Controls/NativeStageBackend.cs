#if !HAS_UNO
using System;
using System.Collections.Generic;
using System.Linq;
using Windows.Media.Playback;
using WinDouYin.Service;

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
    private StageFrameHost? _presenter;
    private string _loadedUrl = string.Empty;
    private string _pendingPath = string.Empty;
    private double _pendingSeekSeconds;
    private double _queuedSeekSeconds = double.NaN;
    private bool _firstFrameSent;
    // Opening 期间用户按的暂停/播放先记在这里，首帧后再落到 presenter；
    // 直接 return 会让“加载中按暂停”无效，也会让候场页在 Open 未完成时继续在幕后解码。
    private bool? _pendingPlayState;
    private long _openGeneration;
    private bool _audioOn = true;
    private double _volume = 1.0;
    private MediaPlaybackState _state = MediaPlaybackState.None;
    private readonly B2LiteShadowService _shadow = new();
    private readonly D3d11MaxCropService _d3d11Max = new();
    private readonly ICropRegionStore _cropStore = JsonCropRegionStore.Default;
    private readonly ID3d11CropCacheStore _d3d11CropStore = JsonD3d11CropCacheStore.Default;
    private bool _autoCropEnabled = AutoCropPreference;

    /// <summary>全局默认值：设置页关闭后，后续懒建/接上的会话也必须继承，不能回到默认 true。</summary>
    public static bool AutoCropPreference { get; set; } = true;
    private string _b2LiteShadowUrl = string.Empty;
    private string _videoSuperResolution = VideoSuperResolutions.DefaultTag;
    private string _videoSuperResolutionScale = VideoSuperResolutions.DefaultScaleTag;
    private IReadOnlyList<CropCandidate> _playbackContext = Array.Empty<CropCandidate>();
    private string _cropCacheKey = string.Empty;
    private CropRegion? _cachedCrop;
    private bool _cachedCropApplied;
    private bool _cropAnalysisStarted;
    private CancellationTokenSource? _cropAnalysisStartCts;
    private bool _contextQueueReady;
    private D3d11MaxCropService.CropResult? _pendingD3d11Crop;
    private string _d3d11CropKey = string.Empty;
    private string _d3d11CropRequestKey = string.Empty;
    private D3d11CropRegion? _cachedD3d11Crop;
    private bool _cachedD3d11CropApplied;
    private bool _loop;

    public NativeStageBackend()
    {
        _shadow.Activity += OnShadowActivity;
        _d3d11Max.CropReady += OnD3d11MaxCropReady;
    }

    public event Action? FirstFrame;
    public event Action<string>? Failed;
    public event Action? Ended;
    public event Action? StateChanged;

    /// <summary>
    /// native 自研核是默认播放核；<c>WDY_PLAYBACK_BACKEND=mf</c> 仅保留作调试回退
    /// （libmpv 档 2026-12-09 已清退，<c>=mpv</c> 不再被识别）。
    /// 具体解码显卡由 <see cref="DecodeGpuChoices"/> 通过环境变量交给 C++ 播放核。
    /// </summary>
#if WDY_MF_ONLY
    public static bool Enabled => false;
#else
    public static bool Enabled =>
        !string.Equals(Environment.GetEnvironmentVariable("WDY_PLAYBACK_BACKEND"), "mf",
            StringComparison.OrdinalIgnoreCase);

#endif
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

    public void AttachAngleSink(StageFrameHost? presenter)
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
            _presenter.B2LiteContentRectComputed -= OnB2LiteContentRectComputed;
            _presenter.DetachNative();
        }
        _presenter = presenter;
        if (presenter is not null)
        {
            presenter.AttachNative();
            ApplySuperResolution();
            presenter.NativeSetVolume(_audioOn ? _volume : 0.0);
            presenter.Failed += OnPresenterFailed;
            presenter.NativeEnded += OnPresenterEnded;
            presenter.Rendered += OnRendered;
            presenter.B2LiteContentRectComputed += OnB2LiteContentRectComputed;
            if (_pendingPath.Length != 0)
            {
                presenter.OpenNative(_pendingPath, _pendingSeekSeconds,
                    _state == MediaPlaybackState.Paused);
                _openGeneration = presenter.OpenGeneration;
            }
        }
    }

    public void Open(string url, double startSeconds, StagePlayIntent intent, bool forceReload, string? cacheKey)
    {
        // 读穿范围缓存已经接进 native AVIO：命中块读本地，缺块从网络取整块并回填。
        // 旧的"开头 16MB prefix 预下载"不再启动，避免第二套下载重复占同一份 256MB 预算。
        PlaybackCachePrefetch.CancelScrub(_loadedUrl);
        PlaybackCachePrefetch.Foreground();
        CancelPendingCropStart();

        // 主路径直接打开真实 feed URL；FFmpeg 的 http 协议已带 TLS/跳转。
        string path = url;
        _loadedUrl = path;
        _pendingPath = path;
        _pendingSeekSeconds = startSeconds;
        _queuedSeekSeconds = double.NaN;
        _pendingPlayState = null;
        _firstFrameSent = false;
        _cropCacheKey = cacheKey ?? string.Empty;
        _cachedCrop = null;
        _cachedCropApplied = false;
        _cropAnalysisStarted = false;
        _contextQueueReady = false;
        _pendingD3d11Crop = null;
        _d3d11CropKey = cacheKey ?? string.Empty;
        _d3d11CropRequestKey = string.Empty;
        _cachedD3d11Crop = null;
        _cachedD3d11CropApplied = false;
        bool useD3d11 = CropEngineChoices.IsD3d11(CropEngineChoices.RuntimeTag);
        if (useD3d11)
        {
            if (_autoCropEnabled && _d3d11CropKey.Length != 0
                && _d3d11CropStore.TryGet(_d3d11CropKey, out D3d11CropRegion cachedD3d11))
            {
                _cachedD3d11Crop = cachedD3d11;
                MfLog.Write(
                    $"crop-cache-d3d11: hit {_d3d11CropKey} · " +
                    $"{cachedD3d11.Width}x{cachedD3d11.Height}+{cachedD3d11.X}+{cachedD3d11.Y} · " +
                    $"{cachedD3d11.SourceWidth}x{cachedD3d11.SourceHeight}");
            }
            else if (_autoCropEnabled && _d3d11CropKey.Length != 0)
            {
                MfLog.Write($"crop-cache-d3d11: miss {_d3d11CropKey}");
            }
        }
        else if (_autoCropEnabled && _cropCacheKey.Length != 0
            && _cropStore.TryGet(_cropCacheKey, out CropRegion cached))
        {
            _cachedCrop = cached;
            MfLog.Write(
                $"crop-cache: hit {_cropCacheKey} · " +
                $"{cached.Width}x{cached.Height}+{cached.X}+{cached.Y} · " +
                $"{cached.SourceWidth}x{cached.SourceHeight}");
        }
        else if (_cropCacheKey.Length != 0)
        {
            MfLog.Write($"crop-cache: miss {_cropCacheKey}");
        }
        MfLog.Write("native-backend: Open " + DescribeUrl(path));
        _state = intent is StagePlayIntent.Standby or StagePlayIntent.Paused
            ? MediaPlaybackState.Paused
            : MediaPlaybackState.Playing;
        _presenter?.OpenNative(path, startSeconds, _state == MediaPlaybackState.Paused);
        _openGeneration = _presenter?.OpenGeneration ?? 0;
        ApplyDebugContentRect();
        _shadow.Stop();
        _d3d11Max.Stop();
        CropPrecomputeStartup.CancelAll();
        // Do not start the full B2 scan before the player has a frame: NVDEC
        // full-scan and D3D11VA opening compete for the same fixed-function
        // decoder, and the log showed switch-to-first-frame rising to 5-8s.
        // StartCropAnalysis is kicked from OnRendered after the first frame.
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

    /// <summary>候场（幕外页）：挂起当前管线，只留 swapchain 末帧，等上台时 Open/Play 重建。</summary>
    public void SetStandby(bool standby)
    {
        if (standby) PlaybackCachePrefetch.CancelScrub(_loadedUrl);
        _presenter?.NativeSetStandby(standby);
    }

    public void Play()
    {
        if (Opening)
        {
            _pendingPlayState = true;
            return;
        }
        _presenter?.NativePlay();
        SetState(MediaPlaybackState.Playing);
    }

    public void Pause()
    {
        if (Opening)
        {
            _pendingPlayState = false;
            return;
        }
        _presenter?.NativePause();
        SetState(MediaPlaybackState.Paused);
    }

    public void Stop()
    {
        PlaybackCachePrefetch.CancelScrub(_loadedUrl);
        CancelPendingCropStart();
        _shadow.Stop();
        _presenter?.NativeStop();
        _pendingPlayState = null;
        _loadedUrl = string.Empty;
        _pendingPath = string.Empty;
        _firstFrameSent = false;
        _cropCacheKey = string.Empty;
        _cachedCrop = null;
        _cachedCropApplied = false;
        _cropAnalysisStarted = false;
        _contextQueueReady = false;
        _pendingD3d11Crop = null;
        _d3d11CropKey = string.Empty;
        _d3d11CropRequestKey = string.Empty;
        _cachedD3d11Crop = null;
        _cachedD3d11CropApplied = false;
        _d3d11Max.Stop();
        CropPrecomputeStartup.CancelAll();
        SetState(MediaPlaybackState.None);
    }

    public void Seek(double seconds)
    {
        PlaybackCachePrefetch.Cancel();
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

    public void SetLoop(bool loop) => _loop = loop;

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

    public void SetVideoSuperResolution(string tag)
    {
        _videoSuperResolution = tag ?? VideoSuperResolutions.DefaultTag;
        ApplySuperResolution();
    }

    public void SetVideoSuperResolutionScale(string tag)
    {
        _videoSuperResolutionScale = tag ?? VideoSuperResolutions.DefaultScaleTag;
        ApplySuperResolution();
    }

    /// <summary>
    /// 档位 → 渲染核：Off=关；Nvidia/Intel 档交给驱动 VSR（VP 出画 + 扩展），
    /// 其余（Shader/Auto 回退/Anime4K）走自研 FSR 1.0（AMD 固定走 FSR 路径）。
    /// 显卡不匹配时 Rust 侧会把厂商档降级回 FSR。
    /// </summary>
    private void ApplySuperResolution()
    {
        string resolved = VideoSuperResolutions.Resolve(_videoSuperResolution);
        int mode = resolved switch
        {
            VideoSuperResolutions.NvidiaTag => 2,
            VideoSuperResolutions.IntelTag => 3,
            VideoSuperResolutions.Anime4KEfficiencyTag => 4,
            VideoSuperResolutions.Anime4KQualityTag => 5,
            VideoSuperResolutions.OffTag => 0,
            _ => 1,
        };
        float scale = VideoSuperResolutions.IsAutoScale(_videoSuperResolutionScale)
            ? 0f
            : VideoSuperResolutions.ResolveScale(_videoSuperResolutionScale);
        _presenter?.SetSuperResolution(mode, scale);
    }

    public void SetB2LiteShadowUrl(string url)
    {
        _b2LiteShadowUrl = url ?? string.Empty;
    }

    /// <summary>
    /// The standard video page hands its maintained context here. The native
    /// player owns recognition: it enqueues loaded neighbors for headless B2
    /// analysis, excluding the current item whose shadow worker is already
    /// running.
    /// </summary>
    public void SetPlaybackContext(IReadOnlyList<CropCandidate>? context)
    {
        _playbackContext = context ?? Array.Empty<CropCandidate>();
        if (_cropCacheKey.Length != 0 && _contextQueueReady)
        {
            QueueContextPrecompute();
        }
    }

    /// <summary>
    /// Phase 3：舞台解析好的播放流候选。前台一旦换台/拖动就取消在飞预取，
    /// 新上下文到来再由预取通道按优先级重排。
    /// </summary>
    public void SetPlaybackCacheContext(IReadOnlyList<PlaybackCacheSpec> specs)
    {
        PlaybackCachePrefetch.Enqueue(specs);
    }

    private void QueueContextPrecompute()
    {
        if (!_autoCropEnabled || _playbackContext.Count == 0)
        {
            return;
        }
        int currentIndex = -1;
        for (int i = 0; i < _playbackContext.Count; i++)
        {
            if (string.Equals(_playbackContext[i].VideoId, _cropCacheKey, StringComparison.Ordinal))
            {
                currentIndex = i;
                break;
            }
        }

        var near = new List<CropCandidate>(2);
        var far = new List<CropCandidate>(2);
        for (int i = 0; i < _playbackContext.Count; i++)
        {
            CropCandidate candidate = _playbackContext[i];
            if (candidate.VideoId.Length == 0
                || candidate.ShadowUrl.Length == 0
                || string.Equals(candidate.VideoId, _cropCacheKey, StringComparison.Ordinal))
            {
                continue;
            }
            int distance = currentIndex < 0 ? 0 : Math.Abs(i - currentIndex);
            (distance <= 1 ? near : far).Add(candidate);
        }
        if (near.Count != 0)
        {
            CropPrecomputeStartup.Enqueue(near, CropPriority.Next);
        }
        if (far.Count != 0)
        {
            CropPrecomputeStartup.Enqueue(far, CropPriority.Background);
        }
    }

    private void StartCropAnalysis(string fallbackPath)
    {
        if (!_autoCropEnabled || _cropAnalysisStarted || _loadedUrl.Length == 0)
        {
            return;
        }
        string engine = CropEngineChoices.RuntimeTag;
        if (CropEngineChoices.IsOff(engine))
        {
            MfLog.Write("native-backend: crop engine=off · 不启动检测");
            return;
        }
        _cropAnalysisStarted = true;
        string input = _b2LiteShadowUrl.Length != 0 ? _b2LiteShadowUrl : fallbackPath;
        if (input.Length == 0)
        {
            return;
        }
        if (CropEngineChoices.IsNvdec(engine))
        {
            _shadow.Start(input);
            return;
        }
        _d3d11CropRequestKey = _d3d11CropKey;

        // 黑边扫描不要再占 UI 线程：D3d11MaxCropService.Start 会等 D3d11CropWorkGate，
        // 上一轮全片扫描没退时会把换台/揭幕整段卡住（实测 7.5s）。
        // 同时延后 350ms：先让 VSR 在首帧后把 video processor 建好，避免 GPU 忙时
        // 扩展调用失败导致 NVIDIA VSR 标志时有时无。
        _cropAnalysisStartCts?.Cancel();
        var cts = new CancellationTokenSource();
        _cropAnalysisStartCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (cts.IsCancellationRequested)
            {
                return;
            }
            _d3d11Max.Start(input);
        });
    }

    private void CancelPendingCropStart()
    {
        _cropAnalysisStartCts?.Cancel();
        _cropAnalysisStartCts = null;
    }

    private void TryApplyCachedCrop()
    {
        if (!_autoCropEnabled || _cachedCrop is not { } cached || _cachedCropApplied
            || _presenter is null)
        {
            return;
        }
        int currentWidth = _presenter.NativeVideoWidth;
        int currentHeight = _presenter.NativeVideoHeight;
        if (currentWidth <= 0 || currentHeight <= 0)
        {
            return;
        }
        double cachedAspect = cached.SourceWidth / (double)cached.SourceHeight;
        double currentAspect = currentWidth / (double)currentHeight;
        if (Math.Abs(cachedAspect - currentAspect) > 0.02)
        {
            MfLog.Write(
                $"crop-cache: aspect mismatch {cached.SourceWidth}x{cached.SourceHeight} → " +
                $"{currentWidth}x{currentHeight} · reanalyze");
            _cachedCrop = null;
            StartCropAnalysis(_loadedUrl);
            return;
        }
        CropRegion scaled = cached.ScaleTo(currentWidth, currentHeight);
        if (!scaled.IsUsable)
        {
            _cachedCrop = null;
            StartCropAnalysis(_loadedUrl);
            return;
        }
        _cachedCropApplied = true;
        MfLog.Write(
            $"crop-cache: apply {_cropCacheKey} · " +
            $"{scaled.Width}x{scaled.Height}+{scaled.X}+{scaled.Y} · " +
            $"{currentWidth}x{currentHeight}");
        SetContentRect(scaled.X, scaled.Y, scaled.Width, scaled.Height);
    }

    private void OnB2LiteContentRectComputed(NativePlayerPresenter.B2LiteContentRect rect)
    {
        if (_cropCacheKey.Length == 0 || rect.SourceWidth == 0 || rect.SourceHeight == 0)
        {
            return;
        }
        _cropStore.Save(new CropRegion(
            _cropCacheKey,
            (int)rect.SourceWidth,
            (int)rect.SourceHeight,
            rect.X,
            rect.Y,
            rect.Width,
            rect.Height,
            DateTimeOffset.Now,
            JsonCropRegionStore.CurrentAnalyzerVersion));
    }

    public void SetAutoCropEnabled(bool enabled)
    {
        _autoCropEnabled = enabled;
        if (CropEngineChoices.IsD3d11(CropEngineChoices.RuntimeTag))
        {
            if (!enabled)
            {
                _d3d11Max.Stop();
                _pendingD3d11Crop = null;
                _cachedD3d11Crop = null;
                _cachedD3d11CropApplied = false;
            }
            return;
        }
        if (!enabled)
        {
            _shadow.Stop();
            return;
        }
        if (_loadedUrl.Length == 0)
        {
            return;
        }
        if (_cachedCrop is null && _cropCacheKey.Length != 0
            && _cropStore.TryGet(_cropCacheKey, out CropRegion cached))
        {
            _cachedCrop = cached;
            MfLog.Write(
                $"crop-cache: hit {_cropCacheKey} · " +
                $"{cached.Width}x{cached.Height}+{cached.X}+{cached.Y} · " +
                $"{cached.SourceWidth}x{cached.SourceHeight}");
        }
        if (_cachedCrop is not null)
        {
            TryApplyCachedCrop();
        }
        else
        {
            StartCropAnalysis(_loadedUrl);
        }
        _contextQueueReady = true;
        QueueContextPrecompute();
    }

    private void MarkD3d11CropReady()
    {
        _contextQueueReady = true;
        QueueContextPrecompute();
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
        if (activity.FullFrame)
        {
            ApplyFullFrame(activity.Width, activity.Height);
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
                activity.LumaHeight,
                activity.RowBright,
                activity.ColBright);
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

    private void ApplyFullFrame(uint shadowWidth, uint shadowHeight)
    {
        if (shadowWidth == 0 || shadowHeight == 0)
        {
            return;
        }
        int sourceWidth = _presenter?.NativeVideoWidth ?? 0;
        int sourceHeight = _presenter?.NativeVideoHeight ?? 0;
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            sourceWidth = (int)shadowWidth;
            sourceHeight = (int)shadowHeight;
        }
        var full = new CropRegion(
            _cropCacheKey,
            sourceWidth,
            sourceHeight,
            0u,
            0u,
            (uint)sourceWidth,
            (uint)sourceHeight,
            DateTimeOffset.Now,
            JsonCropRegionStore.CurrentAnalyzerVersion);
        _cachedCrop = full;
        _cachedCropApplied = true;
        if (_cropCacheKey.Length != 0)
        {
            _cropStore.Save(full);
        }
        SetContentRect(0, 0, (uint)sourceWidth, (uint)sourceHeight);
        MfLog.Write(
            $"b2-shadow: full frame shadow {shadowWidth}x{shadowHeight} · " +
            $"source {sourceWidth}x{sourceHeight} · skip remaining scan");
    }

    private void OnPresenterEnded()
    {
        if (_state == MediaPlaybackState.Playing)
        {
            if (_loop)
            {
                // 候选预览靠 StagePlayer.SetLoop(true) 循环：native 没有 mpv 的 loop-file，
                // 这里在结束后回零再放，保持 State=Playing 且不向宿主抛 Ended。
                MfLog.Write("native-backend: loop restart");
                _presenter?.NativeSeek(0);
                _presenter?.NativePlay();
                return;
            }

            MfLog.Write("native-backend: presenter ended");
            SetState(MediaPlaybackState.None);
            Ended?.Invoke();
        }
    }

    private void OnRendered()
    {
        // A presenter can still fire Rendered for its previous open while
        // Open() has already queued the next URL. Do not let that stale frame
        // start a B2 scan before the new player has a real first frame.
        if (_presenter is null || _presenter.OpenGeneration != _openGeneration)
        {
            return;
        }
        if (CropEngineChoices.IsD3d11(CropEngineChoices.RuntimeTag))
        {
            TryApplyCachedD3d11Crop();
        }
        else
        {
            TryApplyCachedCrop();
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

        if (_pendingPlayState is bool pendingPlay)
        {
            _pendingPlayState = null;
            if (pendingPlay)
            {
                _presenter?.NativePlay();
                SetState(MediaPlaybackState.Playing);
            }
            else
            {
                _presenter?.NativePause();
                SetState(MediaPlaybackState.Paused);
            }
        }

        double duration = _presenter?.NativeDuration ?? 0.0;
        double position = _presenter?.NativePosition ?? 0.0;
        if (_state == MediaPlaybackState.Playing && duration > 0
            && position >= duration - 0.15)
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
        App.RecordFirstFrame();
        FirstFrame?.Invoke();
        // The player has a real frame now; a full scan can no longer delay
        // Opening/first-frame with decoder contention.
        if (CropEngineChoices.IsD3d11(CropEngineChoices.RuntimeTag))
        {
            if (_cachedD3d11Crop is null)
            {
                StartCropAnalysis(_loadedUrl);
            }
        }
        else if (_cachedCrop is null)
        {
            StartCropAnalysis(_loadedUrl);
        }
    }

    private void OnPresenterFailed(string detail)
    {
        _pendingPlayState = null;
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
        CancelPendingCropStart();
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
