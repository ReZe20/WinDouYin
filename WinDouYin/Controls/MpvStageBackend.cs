using System;
using System.Threading.Tasks;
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

    private static int _liveSessions;

    /// <summary>进程内还活着的 mpv 会话数（含推荐页槽位、实况核、预览卡）：验收时按这个数。</summary>
    public static int LiveSessions => Volatile.Read(ref _liveSessions);

    private MpvAnglePresenter? _anglePresenter;
    private Action<string>? _presenterFailed;
    private volatile bool _disposed;
    private bool _firstFrameSent;
    private string _openedUrl = string.Empty;
    private bool _audioEnabled = true;

    /// <summary>本次装载已经为重解码报错重建过几次音轨（见 <see cref="OnMpvLog"/>）。</summary>
    private int _audioRecoveries;
    private MediaPlaybackState _lastState = MediaPlaybackState.None;

    public MpvStageBackend(DispatcherQueue ui)
    {
        _ui = ui;
        _client = new MpvClient(CreateOptions());
        _client.SnapshotChanged += OnSnapshot;
        _client.EndFile += OnEndFile;
        _client.LogMessage += OnMpvLog;
        Interlocked.Increment(ref _liveSessions);
        MfLog.Write("mpv: ANGLE 零拷贝档（hwdec=d3d11va + gpu-hwdec-interop=d3d11-egl）"
            + $" · 会话 {LiveSessions}");
        MfLog.Write("mpv: 缓存上限 前 32MiB / 回 8MiB（demuxer-max-bytes / demuxer-max-back-bytes）");
    }

    /// <summary>首帧已提交给正确宿主：宿主拿它揭幕。参数是这次装载的 URL，用来挡掉迟到的旧首帧。</summary>
    public event Action<string>? FirstFrame;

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
            if (_presenterFailed is not null)
            {
                _anglePresenter.Failed -= _presenterFailed;
            }

            _anglePresenter.Detach();
        }

        _presenterFailed = null;
        _anglePresenter = presenter;
        _firstFrameSent = false;
        if (presenter is null)
        {
            return;
        }

        presenter.Rendered += OnAngleRendered;
        _presenterFailed = message => _ui.TryEnqueue(() => Failed?.Invoke(message));
        presenter.Failed += _presenterFailed;
        presenter.Attach(_client);
        presenter.RequestRedraw();
    }

    /// <summary>已经装到这条会话上的文件地址；空串＝没有文件。</summary>
    public string LoadedUrl => _openedUrl;

    /// <summary>当前文件是否已经 file-loaded（暂停中仍为真；Stop 之后为假）。</summary>
    public bool IsFileLoaded => !_disposed && _openedUrl.Length != 0 && _client.Snapshot.FileLoaded;

    /// <summary>这一代装载的首帧是否已经落在这块画布上（幕布只认这个判据）。</summary>
    public bool PresentedNow => !_disposed && _openedUrl.Length != 0 && _anglePresenter?.HasPresentedFrame == true;

    internal bool HasPresentedFrame(string url) => !_disposed && url.Length != 0
        && string.Equals(_openedUrl, url, StringComparison.Ordinal) && _anglePresenter?.HasPresentedFrame == true;

    private void OnAngleRendered()
    {
        if (_firstFrameSent || !HasPresentedFrame(_openedUrl))
        {
            return;
        }

        _firstFrameSent = true;
        string url = _openedUrl;
        long generation = _client.Generation;
        var presenter = _anglePresenter;
        MfLog.Write($"mpv: 首帧已上屏（ANGLE）· gen={generation} · hwdec="
            + (_client.GetPropertyString("hwdec-current") ?? "(none)")
            + " · pixel=" + (_client.GetPropertyString("video-format") ?? "(none)")
            + " · codec=" + (_client.GetPropertyString("video-codec") ?? "(none)")
            + " · 音轨=" + (_client.GetPropertyString("audio-codec-name") ?? "(none)")
            + " · aid=" + (_client.GetPropertyString("aid") ?? "(none)")
            + " · 音量=" + (_client.GetPropertyString("volume") ?? "?")
            + " · mute=" + (_client.GetPropertyString("mute") ?? "?")
            + " · audio-device=" + (_client.GetPropertyString("audio-device") ?? "?")
            + " · ao=" + (_client.GetPropertyString("ao") ?? "(none)")
            + " · out=" + (_client.GetPropertyString("audio-out-params") ?? "(none)"));
        // 排队期间可能换了装载或换了出画口：认账前再对一次。
        _ui.TryEnqueue(() =>
        {
            if (ReferenceEquals(_anglePresenter, presenter) && _client.Generation == generation
                && HasPresentedFrame(url))
            {
                FirstFrame?.Invoke(url);
            }
        });
    }

    /// <summary>
    /// mpv 日志转发。顺带做一件自愈的事：AAC（尤其隐式 SBR 的 HE-AAC）被坏帧打挂时，
    /// ffmpeg 会吐 `ffmpeg/audio: aac: … invalid`，之后就表现为「有画面没声音」——
    /// 每轮装载最多重建一次音轨（aid no → auto），强制换一个干净的音频解码器与输出。
    /// </summary>
    private void OnMpvLog(string message)
    {
        MfLog.Write("mpv: " + message);

        if (_audioRecoveries > 0 || !_audioEnabled
            || !message.Contains("ffmpeg/audio", StringComparison.Ordinal))
        {
            return;
        }

        _audioRecoveries++;
        MfLog.Write("mpv: 音频解码报错 → 重建音轨（aid no → auto）");
        _ui.TryEnqueue(() =>
        {
            _client.SetPropertyString("aid", "no");
            _ = Task.Delay(160).ContinueWith(_ => _ui.TryEnqueue(() =>
            {
                if (_disposed || !_audioEnabled)
                {
                    return;
                }

                _client.SetPropertyString("aid", "auto");
                MfLog.Write("mpv: 音轨已重建 · aid=" + (_client.GetPropertyString("aid") ?? "?")
                    + " · ao=" + (_client.GetPropertyString("ao") ?? "?")
                    + " · out=" + (_client.GetPropertyString("audio-out-params") ?? "(none)"));
            }));
        });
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
        bool sameUrl = string.Equals(_openedUrl, url, StringComparison.Ordinal);
        if (!_disposed && sameUrl && _client.Snapshot.FileLoaded)
        {
            // 槽位轮转 / 回滑到刚放过的上一条：会话里还是同一个文件，不重新 loadfile，
            // 位置也原样保留（这条是「留着的上一帧」的全部价值）。
            _firstFrameSent = false;
            if (startSeconds > 0)
            {
                _client.Seek(startSeconds);
            }

            if (paused)
            {
                _client.Pause();
            }
            else
            {
                _client.Play();
            }

            _anglePresenter?.RequestRedraw();
            MfLog.Write($"mpv: 续用已装载文件 {SafeUrl(url)} · 起点 {startSeconds:F2}s · {(paused ? "暂停" : "起播")}");
            // 不在这里补 FirstFrame：RequestRedraw 会让渲染循环提交一帧，OnAngleRendered 再统一报。
            // 两处都报的话，声音探测、时长日志这些「开出来只做一次」的事会做两遍。
            return;
        }

        if (!_disposed && _openedUrl.Length > 0
            && Environment.GetEnvironmentVariable("WDY_SLOT_AUDIT") == "1")
        {
            // 诊断：回滑本该续用却没续上时，分清是地址变了还是 fileLoaded 掉了。
            MfLog.Write($"mpv: 不续用 · 同一地址={sameUrl} · fileLoaded={_client.Snapshot.FileLoaded}"
                + $" · 已装={SafeUrl(_openedUrl)} · 新={SafeUrl(url)}");
        }

        _firstFrameSent = false;
        _audioRecoveries = 0;
        _openedUrl = string.Empty;

        // 先把上一帧从交换链上抹掉：新文件解码前 render_update 可能还是旧内容，
        // 幕布万一没盖住，用户就会看到上一条的最后一帧闪一下。
        _anglePresenter?.Clear();

        _client.Open(url, startSeconds, paused);
        _openedUrl = url;
        MfLog.Write($"mpv: 装载 {SafeUrl(url)} · 起点 {startSeconds:F2}s · {(paused ? "暂停" : "起播")}");
    }

    public void Play() => _client.Play();

    /// <summary>
    /// 换台日志里的缓存读数：mpv 前向缓存时长/字节。取不到（属性不存在、会话已停）就返回空串。
    /// </summary>
    public string CacheNote()
    {
        try
        {
            // 只有「前向缓存时长」这一个标量属性可靠；字节数只在 demuxer-cache-state 节点里，
            // 这一层没有节点读取接口，硬拼 cache-size 只会得到 "?"。
            string? secs = _client.GetPropertyString("demuxer-cache-duration");
            if (string.IsNullOrEmpty(secs))
            {
                return string.Empty;
            }

            return double.TryParse(secs, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double value)
                ? $" · mpv缓存 {value:F1}s"
                : $" · mpv缓存 {secs}s";
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>循环播放（mpv 的 loop-file）：候选页这种静音循环预览用它；舞台连播档不要开。</summary>
    public void SetLoop(bool loop) => _client.SetPropertyString("loop-file", loop ? "inf" : "no");

    /// <summary>
    /// 打开/关掉这一枚 mpv 的音轨。候场页在预载时就必须关掉（aid=no）：
    /// 它一旦建了 WASAPI 音频流、又被 ApplyVolume 写成 0，Windows 会把这条会话的合成音量压到 0，
    /// 同一进程里的前台实例也会跟着没声（2026-11-25 实测 session volume=0.00）。
    /// 上台时再 aid=auto，AO 才按当前音量建流。
    /// </summary>
    public void SetAudioEnabled(bool on)
    {
        if (_disposed || _audioEnabled == on)
        {
            return;
        }

        _audioEnabled = on;
        _client.SetPropertyString("aid", on ? "auto" : "no");
        MfLog.Write("mpv: 音轨 → " + (on ? "auto" : "no（候场）"));
    }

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
    public void Stop()
    {
        _openedUrl = string.Empty;
        _firstFrameSent = false;
        _client.Stop();
    }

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
            .Set("cache", "yes")
            // 之前只开 cache 不设上限，mpv 默认前/后缓存按百 MB 级走；三个 client（台上/候下/预览）
            // 就能把提交推到 1GB 以上，而这些页里大半是已经播过的旧数据。上限按 1080p 每段几秒估算：
            // 64MB 前向足够扛突发，16MB 回退够拖动回看；实测换台/拖动是否回退见 mf.log 的 Under-run。
            .Set("demuxer-max-bytes", "32MiB")
            .Set("demuxer-max-back-bytes", "8MiB");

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
        Interlocked.Decrement(ref _liveSessions);
        MfLog.Write("mpv: 释放会话 · 剩 " + LiveSessions);
        if (_anglePresenter is not null)
        {
            _anglePresenter.Rendered -= OnAngleRendered;
            if (_presenterFailed is not null)
            {
                _anglePresenter.Failed -= _presenterFailed;
            }

            _anglePresenter.Detach();
        }

        _anglePresenter = null;
        _presenterFailed = null;
        _client.SnapshotChanged -= OnSnapshot;
        _client.EndFile -= OnEndFile;
        _client.LogMessage -= OnMpvLog;
        _client.Dispose();
    }
}