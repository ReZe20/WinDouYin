using System;
using Microsoft.UI.Dispatching;
using Windows.Media.Playback;
using WinDouYin.Mpv;

namespace WinDouYin.Controls;

/// <summary>
/// mpv 播放核：libmpv 直连取流，硬解帧以 D3D11 纹理经 ANGLE/EGL 直接交给
/// <see cref="MpvAnglePresenter"/> 的 SwapChainPanel（零拷贝，不经系统内存）。
///
/// 本类只管 mpv 会话与事件；GL 渲染循环跑在 presenter 的 UI 线程上。
/// 2026-11-25 起 VLC/MF 软解档全部清退，这里不再有软件出帧线程与 XAML 位图上屏路径。
/// </summary>
public sealed class MpvStageBackend : IDisposable
{
    private readonly DispatcherQueue _ui;
    private readonly MpvClient _client;

    private MpvAnglePresenter? _anglePresenter;
    private volatile bool _disposed;
    private bool _firstFrameSent;
    private MediaPlaybackState _lastState = MediaPlaybackState.None;

    public MpvStageBackend(DispatcherQueue ui)
    {
        _ui = ui;
        _client = new MpvClient(CreateOptions());
        _client.SnapshotChanged += OnSnapshot;
        _client.EndFile += OnEndFile;
        _client.LogMessage += message => MfLog.Write("mpv: " + message);
        MfLog.Write("mpv: ANGLE 零拷贝档（hwdec=d3d11va + gpu-hwdec-interop=d3d11-egl）");
    }

    /// <summary>首帧已提交给正确宿主：宿主拿它揭幕。</summary>
    public event Action? FirstFrame;

    public event Action<string>? Failed;

    public event Action? Ended;

    public event Action? StateChanged;

    /// <summary>ANGLE 零拷贝出画口：接上后由它自己（UI 线程）跑 GL 渲染循环。</summary>
    public void AttachAngleSink(MpvAnglePresenter? presenter)
    {
        if (ReferenceEquals(_anglePresenter, presenter))
        {
            return;
        }

        if (_anglePresenter is not null)
        {
            _anglePresenter.Rendered -= OnAngleRendered;
            _anglePresenter.Detach();
        }

        _anglePresenter = presenter;
        if (presenter is null)
        {
            return;
        }

        presenter.Rendered += OnAngleRendered;
        presenter.Failed += message => _ui.TryEnqueue(() => Failed?.Invoke(message));
        presenter.Attach(_client);
    }

    private void OnAngleRendered()
    {
        if (_firstFrameSent)
        {
            return;
        }

        _firstFrameSent = true;
        MfLog.Write("mpv: 首帧已上屏（ANGLE）· hwdec="
            + (_client.GetPropertyString("hwdec-current") ?? "(none)")
            + " · pixel=" + (_client.GetPropertyString("video-format") ?? "(none)")
            + " · codec=" + (_client.GetPropertyString("video-codec") ?? "(none)"));
        _ui.TryEnqueue(() => FirstFrame?.Invoke());
    }

    /// <summary>
    /// 硬件解码开关（对应设置里的「硬件解码」）。mpv 档恒为
    /// <c>d3d11va</c> + <c>gpu-hwdec-interop=d3d11-egl</c>：解码与出画都在 GPU 内，不看这个开关；
    /// 诊断可用 <c>WDY_MPV_HWDEC</c> 覆盖。
    /// </summary>
    public void SetHardwareDecoding(bool enabled)
    {
        _ = enabled;   // 开关对零拷贝档无效，保留参数只为门面口径统一
        string mode = Environment.GetEnvironmentVariable("WDY_MPV_HWDEC") ?? "d3d11va";
        _client.SetPropertyString("hwdec", mode);
        _client.SetPropertyString("gpu-hwdec-interop", "d3d11-egl");
        MfLog.Write("mpv: hwdec → " + mode);
    }

    public void Open(string url, double startSeconds = 0, bool paused = false)
    {
        _firstFrameSent = false;
        _client.Open(url, startSeconds, paused);
        MfLog.Write($"mpv: 装载 {SafeUrl(url)} · 起点 {startSeconds:F2}s · {(paused ? "暂停" : "起播")}");
    }

    public void Play() => _client.Play();

    /// <summary>循环播放（mpv 的 loop-file）：候选页这种静音循环预览用它；舞台连播档不要开。</summary>
    public void SetLoop(bool loop) => _client.SetPropertyString("loop-file", loop ? "inf" : "no");

    public void Pause() => _client.Pause();

    public void Seek(TimeSpan position) => _client.Seek(Math.Max(0, position.TotalSeconds));

    /// <summary>0..1，与 StagePlayer 的 Volume 口径一致；mpv 内部是 0..100。</summary>
    public double Volume
    {
        set => _client.SetVolume(Math.Clamp(value, 0, 1) * 100.0);
    }

    public double Rate
    {
        get => _client.Snapshot.Speed;
        set
        {
            if (value > 0)
            {
                _client.SetSpeed(value);
            }
        }
    }

    /// <summary>停止不算自然播完：end-file 的 Stop 不触发 <see cref="Ended"/>。</summary>
    public void Stop() => _client.Stop();

    public TimeSpan Position => TimeSpan.FromSeconds(Math.Max(0, _client.Snapshot.PositionSeconds));

    public TimeSpan Duration => TimeSpan.FromSeconds(Math.Max(0, _client.Snapshot.DurationSeconds));

    public MediaPlaybackState State => MapState(_client.Snapshot.State);

    public uint VideoWidth => (uint)Math.Max(0, _client.Snapshot.VideoWidth);

    public uint VideoHeight => (uint)Math.Max(0, _client.Snapshot.VideoHeight);

    public bool CanSeek => _client.Snapshot.Seekable && _client.Snapshot.DurationSeconds > 0;

    // ── mpv 事件 ────────────────────────────────────────────────────────────

    private void OnSnapshot(MpvSnapshot snapshot)
    {
        MediaPlaybackState next = MapState(snapshot.State);
        if (next == _lastState)
        {
            return;
        }

        _lastState = next;
        _ui.TryEnqueue(() => StateChanged?.Invoke());
    }

    private void OnEndFile(MpvEndFileReason reason, int error)
    {
        MfLog.Write($"mpv: end-file reason={reason} error={error}");
        switch (reason)
        {
            case MpvEndFileReason.Eof:
                _ui.TryEnqueue(() => Ended?.Invoke());
                break;

            case MpvEndFileReason.Error:
                string detail = "mpv end-file error=" + error;
                _ui.TryEnqueue(() => Failed?.Invoke(detail));
                break;

            // Stop / Quit / Redirect 都不是自然播完：换了源或用户停了，不推页面。
        }
    }

    // ── 选项与清理 ──────────────────────────────────────────────────────────

    private MpvOptions CreateOptions()
    {
        // Headless(audio:true, video:true) 已给 vo=libmpv / idle=yes / 输入禁用。
        // ao 显式点名 wasapi：实测这个 libmpv 的 ao=auto 选不中任何驱动
        // （日志 "Audio output auto not found"），而 wasapi 驱动本身在包里。
        var options = MpvOptions.Headless(audio: true, video: true)
            .Set("ao", "wasapi,dsound,sdl")
            .Set("hwdec", Environment.GetEnvironmentVariable("WDY_MPV_HWDEC") ?? "d3d11va")
            .Set("gpu-hwdec-interop", "d3d11-egl")
            // 别把 UA 塞进 http-header-fields：那条选项按逗号分隔，UA 里的 "(KHTML, like Gecko)"
            // 会被劈成两半，请求立即变成 400 Bad Request（2026-11-25 实测）。UA 走 mpv 自己的选项。
            .Set("user-agent", MediaHttp.UserAgent)
            .Set("http-header-fields", $"Referer: {MediaHttp.Origin}")
            .Set("cache", "yes");

        // 诊断开关：WDY_MPV_LOG=info 时可看到 "VO: [libmpv] ... d3d11[nv12]" 这类信息
        string? logLevel = Environment.GetEnvironmentVariable("WDY_MPV_LOG");
        if (!string.IsNullOrWhiteSpace(logLevel))
        {
            options.LogAt(logLevel);
        }

        return options;
    }

    /// <summary>日志只留媒体代号：签名查询串不进日志。</summary>
    private static string SafeUrl(string url)
    {
        int cut = url.IndexOf('?', StringComparison.Ordinal);
        string bare = cut > 0 ? url[..cut] : url;
        return bare.Length > 90 ? bare[..90] + "…" : bare;
    }

    private static MediaPlaybackState MapState(MpvPlaybackState state) => state switch
    {
        MpvPlaybackState.Loading => MediaPlaybackState.Opening,
        MpvPlaybackState.Playing => MediaPlaybackState.Playing,
        MpvPlaybackState.Paused => MediaPlaybackState.Paused,
        _ => MediaPlaybackState.None,
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _client.SnapshotChanged -= OnSnapshot;
        _client.EndFile -= OnEndFile;
        _client.Dispose();
    }
}