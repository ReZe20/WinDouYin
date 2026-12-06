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
    private bool _autoCropEnabled = MpvStageBackend.AutoCropPreference;
    private string _b2LiteShadowUrl = string.Empty;

    public NativeStageBackend()
    {
        _shadow.Activity += OnShadowActivity;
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
        _shadow.Stop();
        if (_autoCropEnabled)
        {
            _shadow.Start(_b2LiteShadowUrl.Length != 0 ? _b2LiteShadowUrl : path);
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

    public void SetAutoCropEnabled(bool enabled)
    {
        _autoCropEnabled = enabled;
        if (!enabled)
        {
            _shadow.Stop();
        }
        else if (_loadedUrl.Length != 0)
        {
            _shadow.Start(_loadedUrl);
        }
    }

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
