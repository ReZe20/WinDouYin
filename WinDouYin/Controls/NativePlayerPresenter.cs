#if !HAS_UNO
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.Service;

namespace WinDouYin.Controls;

/// <summary>
/// WinUI composition surface for the Rust native player. It owns a
/// <see cref="SwapChainPanel"/>; all demux/decode/render/audio work runs on a
/// dedicated player thread. The UI thread only forwards commands, attaches the
/// composition swap chain and reads snapshots.
/// </summary>
public sealed partial class NativePlayerPresenter : Grid, IDisposable
{
    public readonly record struct B2LiteContentRect(
        uint X,
        uint Y,
        uint Width,
        uint Height,
        uint SourceWidth,
        uint SourceHeight);

    private readonly SwapChainPanel _panel = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
    };

    /// <summary>交换链是否还挂在 <see cref="_panel"/> 上：Dispose 前必须 SetSwapChain(null) 摘掉，
    /// 否则面板/合成层继续攥着已关播放器的那张交换链（实测退页后私有内存越攒越高）。</summary>
    private bool _swapChainAttached;

    private readonly DispatcherQueue? _ui;
    private readonly BlockingCollection<(Action Run, NativePlayer? Candidate)> _commands = new();
    private readonly Thread _worker;
    private readonly object _snapshotGate = new();

    private NativePlayer? _player;
    private NativePlayer? _preloaded;
    private NativePlayer? _preloadingPlayer;
    private readonly object _preloadGate = new();
    private string _currentPath = string.Empty;
    private string _preloadedPath = string.Empty;
    // Preload work has its own generation: an Open for the same URL must not
    // invalidate the in-flight candidate that the Open is about to adopt.
    private string _preloadingPath = string.Empty;
    private long _preloadGeneration;
    private long _preloadedGeneration;
    private uint _preloadedWidth;
    private uint _preloadedHeight;
    private float _preloadedScaleX = 1f;
    private float _preloadedScaleY = 1f;
    private volatile bool _stopping;
    private volatile bool _ready;
    private volatile bool _paused;
    private volatile bool _renderErrorReported;
    private volatile bool _renderFailed;
    private long _seekVersion;
    private double? _requestedPosition;
    private long _generation;
    private bool _opening;
    private bool _openPosted;
    private bool _opened;
    private bool _firstFrameNotified;
    // Open/WorkerOpen 时清零；用户 seek 回开头或播完后再 Play 必须能重新武装，
    // 否则同一会话第二次播到尾不会再发 Ended（单条循环/实况重播只生效一次）。
    private volatile bool _endNotified;
    private long _frameCount;
    private string _pendingPath = string.Empty;
    private double _pendingSeekSeconds;
    private bool _renderSeekNow;
    private bool _pendingPaused;
    private double _volume = 1.0;
    private int _superResolutionMode;
    private float _superResolutionScale;
    // VSR 的 Applied 账按 player 实例记：adopt 会换实例，只比较 mode/scale 会把旧实例的
    // 应用误当成新实例已经配好。
    private NativePlayer? _superResolutionAppliedPlayer;
    private int _superResolutionAppliedMode;
    private float _superResolutionAppliedScale;
    private uint _width;
    private uint _height;
    private float _scaleX = 1f;
    private float _scaleY = 1f;

    // ── 诊断：Resize 骤发聚合（面板开合/拖窗取证；只加日志，不改布局行为）──
    // XAML 每帧 SizeChanged 会连续入队多条 Resize，逐条刷屏看不出"一次开合请求了几次"。
    // UI 线程累计，静默 250ms 后打一行聚合，与应用侧逐条 applied 行对照即可区分
    // "XAML 每帧布局抖"与"原生反复重配导致抽动"。
    private int _resizeBurstRequests;
    private long _resizeBurstStartMs;
    private uint _resizeBurstFinalWidth;
    private uint _resizeBurstFinalHeight;
    private DispatcherQueueTimer? _resizeBurstTimer;

    /// <summary>最近一次交换链 attach 的墙钟时刻，只给首帧 trace 算 attach→首帧。</summary>
    private long _lastAttachTickMs;

    private uint _contentX;
    private uint _contentY;
    private uint _contentWidth;
    private uint _contentHeight;
    private bool _hasPendingContentRect;
    private double _snapshotPosition;
    private double _snapshotDuration;
    private bool _snapshotHasFrame;
    private int _snapshotVideoWidth;
    private int _snapshotVideoHeight;

    public event Action? Rendered;
    public event Action? ContentRectChanged;
    public event Action<B2LiteContentRect>? B2LiteContentRectComputed;
    public event Action<string>? Failed;
    public event Action? FirstFrame;
    public event Action? Ended;

    public NativePlayerPresenter()
    {
        _ui = DispatcherQueue.GetForCurrentThread();
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        Children.Add(_panel);
        MemoryProbe.Add("presenter.live", 1);
        SizeChanged += (_, _) => ApplySize();
        _panel.CompositionScaleChanged += (_, _) => ApplySize();
        // 诊断：Resize 骤发静默 flush（250ms，与舞台合拍窗口同量级）
        _resizeBurstTimer = _ui?.CreateTimer();
        if (_resizeBurstTimer is not null)
        {
            _resizeBurstTimer.Interval = TimeSpan.FromMilliseconds(250);
            _resizeBurstTimer.IsRepeating = false;
            _resizeBurstTimer.Tick += (_, _) => EmitResizeBurst("静默");
        }
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "native-player",
        };
        _worker.Start();
    }

    public bool HasFrame
    {
        get
        {
            lock (_snapshotGate)
            {
                return _snapshotHasFrame;
            }
        }
    }

    public bool HasPresentedFrame => HasFrame;

    public double Position
    {
        get
        {
            lock (_snapshotGate)
            {
                return _requestedPosition ?? _snapshotPosition;
            }
        }
    }

    public double Duration
    {
        get
        {
            lock (_snapshotGate)
            {
                return _snapshotDuration;
            }
        }
    }

    public int VideoWidth
    {
        get
        {
            lock (_snapshotGate)
            {
                return _snapshotVideoWidth;
            }
        }
    }

    public int VideoHeight
    {
        get
        {
            lock (_snapshotGate)
            {
                return _snapshotVideoHeight;
            }
        }
    }

    public int ContentWidth
    {
        get
        {
            lock (_snapshotGate)
            {
                return _hasPendingContentRect ? (int)_contentWidth : 0;
            }
        }
    }

    public int ContentHeight
    {
        get
        {
            lock (_snapshotGate)
            {
                return _hasPendingContentRect ? (int)_contentHeight : 0;
            }
        }
    }

    /// <summary>打开（含网络 demux）在播放线程进行；UI 线程只挂交换链。</summary>
    public bool IsOpening => _opening;

    /// <summary>Current open generation; stale Rendered callbacks must not
    /// start a B2 scan for the new video.</summary>
    public long OpenGeneration => Volatile.Read(ref _generation);

    /// <summary>诊断追踪用的 presenter 实例 id（仅 trace 开启时非 0）。</summary>
    internal int TraceId => StageSwitchTrace.IdFor(this);

    /// <summary>宿主舞台的 trace sink id（StageFrameHost 建好 presenter 时注入）。</summary>
    internal int TraceSink { get; set; }

    public void Open(string path)
    {
        Open(path, 0.0, false);
    }

    public void Open(string path, double startSeconds, bool paused)
    {
        Interlocked.Increment(ref _generation);
        StageSwitchTrace.Mark("open.request", sink: TraceSink, gen: Volatile.Read(ref _generation),
            data: $"target={DescribeUrl(path)} size={_width}x{_height} scale={_scaleX:F2}/{_scaleY:F2} paused={(paused ? 1 : 0)}");
        // 只有「确实有一发别的预载在飞」才取消它；_preloadingPath 在预载完成后会清空，
        // 不能把空串当成“目标不同”而递增 preload generation——那会让刚预热好的候选
        // 被自己的前台 Open 判成过期，adopt 全部退回冷开。
        string inFlightPreload = Volatile.Read(ref _preloadingPath);
        if (PreloadGenerationPolicy.ShouldCancelInFlight(inFlightPreload, path))
        {
            Volatile.Write(ref _preloadingPath, string.Empty);
            Interlocked.Increment(ref _preloadGeneration);
            CancelPreloadingPlayer();
        }
        _hasPendingContentRect = false;
        _openPosted = false;
        _opening = true;
        _opened = false;
        _firstFrameNotified = false;
        _endNotified = false;
        _paused = paused;
        _renderFailed = false;
        _renderErrorReported = false;
        lock (_snapshotGate) _requestedPosition = null;
        _pendingPath = path;
        _pendingSeekSeconds = startSeconds;
        _pendingPaused = paused;
        _currentPath = path;
        MfLog.Write($"native-presenter: queued {DescribeUrl(path)}");
        ApplySize();
        MaybeStartOpen();
    }

    public void Play()
    {
        // 播完后的 Play：Rust 播放核已经 EOF，单纯 SetPaused(false) 不会出帧也不会再发 Ended。
        // 这里补一个回零，保证用户点播放 / LoopBack / 实况重播都从开头重新走。
        if (_endNotified)
        {
            Seek(0);
        }

        SetPaused(false);
    }

    public void Pause() => SetPaused(true);

    public void SetPaused(bool paused)
    {
        if (!paused && _renderFailed)
        {
            Open(_currentPath, Position, false);
            return;
        }
        _paused = paused;
        long generation = Volatile.Read(ref _generation);
        PostCommand(() =>
        {
            if (generation != Volatile.Read(ref _generation))
            {
                return;
            }
            if (!paused && _player is { } suspendedPlayer && suspendedPlayer.IsSuspended)
            {
                long resumeStarted = Environment.TickCount64;
                bool resumed = suspendedPlayer.Resume();
                MfLog.Write($"native-presenter: resume suspended ok={resumed} · " +
                    $"{Environment.TickCount64 - resumeStarted}ms · {DescribeUrl(_currentPath)}");
                if (resumed)
                {
                    _ready = true;
                    WatchResumeTicket(suspendedPlayer, generation);
                }
                else
                {
                    // 票据重建失败（URL 过期/连接断了）：别让画面停在死页，
                    // 交回 UI 线程走正常 Open（续播点照旧从 _snapshotPosition 来）。
                    double resumeAt;
                    lock (_snapshotGate)
                    {
                        resumeAt = _snapshotPosition;
                    }
                    string resumePath = _currentPath;
                    MfLog.Write($"native-presenter: resume 失败，回退重开 · {DescribeUrl(resumePath)}");
                    PostResumeFallback(generation, resumePath, resumeAt);
                    return;
                }
            }
            _player?.SetPaused(paused);
            UpdateSnapshot();
        });
    }

    /// <summary>
    /// 候场挂起：把解码/解复用/音频释放掉，只留 swapchain 上的末帧（幕外页滑出时仍有画面）。
    /// 上台时由 Open（预载提升）或 Play（resume）重新建立管线。
    /// </summary>
    public void SetStandby(bool standby)
    {
        if (!standby)
        {
            return;
        }
        PostCommand(() =>
        {
            _ready = false;
            if (_player is { } player && !player.IsSuspended)
            {
                player.Suspend();
                UpdateSnapshot();
                MfLog.Write($"native-presenter: standby suspend · {DescribeUrl(_currentPath)} · pos {_snapshotPosition:F2}s");
            }
        });
    }

    private void PostResumeFallback(long generation, string path, double position)
    {
        _ui?.TryEnqueue(() =>
        {
            if (!_stopping && !_paused && generation == Volatile.Read(ref _generation))
                Open(path, position, false);
        });
    }

    /// <summary>
    /// 票据续播的异步看门狗：resume 只负责把管线重新装起来；如果票据随后被
    /// 网络侧判死（读错误不会同步返回），这里兜底改走正常 Open 重开，避免
    /// 画面停在不会出帧的死页。
    /// </summary>
    private void WatchResumeTicket(NativePlayer player, long generation)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(900).ConfigureAwait(false);
            try
            {
                PostCommand(() =>
                {
                    if (generation != Volatile.Read(ref _generation) || !ReferenceEquals(_player, player))
                    {
                        return;
                    }
                    string error = player.LastError();
                    if (error.Length == 0 || player.HasFrame)
                    {
                        return;
                    }
                    double resumeAt;
                    lock (_snapshotGate)
                    {
                        resumeAt = _snapshotPosition;
                    }
                    string resumePath = _currentPath;
                    MfLog.Write($"native-presenter: 票据续播随后失败，回退重开 · {error} · {DescribeUrl(resumePath)}");
                    PostResumeFallback(generation, resumePath, resumeAt);
                });
            }
            catch (InvalidOperationException)
            {
                // presenter 已 Dispose，看门狗作废。
            }
        });
    }

    public void Seek(double seconds)
    {
        long generation = Volatile.Read(ref _generation);

        if (_renderFailed)
        {
            Open(_currentPath, seconds, _paused);
            return;
        }

        // 用户/业务把播放点拉回正常区间时，重新武装结束事件：同一会话内
        // LoopBack、ReplayLiveClip、FeaturedPreview.OnEnded 都靠这条才能第二次触发 Ended。
        double duration;
        long version;
        lock (_snapshotGate)
        {
            duration = _snapshotDuration;
            // Repeated arrow presses can precede the worker's next snapshot.
            _requestedPosition = seconds;
            version = ++_seekVersion;
        }

        if (_endNotified && (seconds <= 0.05 || (duration > 0.1 && seconds < duration - 0.5)))
        {
            _endNotified = false;
        }

        PostCommand(() =>
        {
            if (generation != Volatile.Read(ref _generation))
            {
                return;
            }
            lock (_snapshotGate)
            {
                if (version != _seekVersion) return;
            }
            _player?.Seek(seconds);
            _renderSeekNow = App.Settings?.HighPerformancePlayback == true;
            UpdateSnapshot();
            lock (_snapshotGate)
            {
                if (version == _seekVersion) _requestedPosition = null;
            }
            MfLog.Write($"native-presenter: seek {seconds:F2}s → {_snapshotPosition:F2}s");
            string error = _player?.LastError() ?? string.Empty;
            if (error.Length != 0)
            {
                MfLog.Write("native-presenter: seek 失败 · " + error);
            }
        });
    }

    /// <summary>
    /// P3：在播放线程预开下一条并停在首帧；上台时 <see cref="Open"/> 直接
    /// 接管这枚播放器，不再重新走网络 open。
    /// </summary>
    public void Preload(string path)
    {
        ApplySize();
        if (path.Length == 0 || _width == 0 || _height == 0)
        {
            StageSwitchTrace.Mark("preload.skip", sink: TraceSink, data: $"reason=no-size path_len={path.Length} panel={_width}x{_height}");
            return;
        }
        if (string.Equals(Volatile.Read(ref _preloadingPath), path, StringComparison.Ordinal))
        {
            StageSwitchTrace.Mark("preload.skip", sink: TraceSink, gen: Volatile.Read(ref _preloadGeneration),
                data: $"reason=in-flight target={DescribeUrl(path)}");
            return;
        }
        MemoryProbe.Add("preload.start", 1);
        Volatile.Write(ref _preloadingPath, path);
        long preloadGeneration = Interlocked.Increment(ref _preloadGeneration);
        long openGenerationAtPreload = Volatile.Read(ref _generation);
        uint width = _width;
        uint height = _height;
        float scaleX = _scaleX;
        float scaleY = _scaleY;
        // 旧候场任务还在 Open 就先打断它；新任务在独立线程跑，前台 Open 不再排队等它。
        lock (_preloadGate)
        {
            NativePlayer? previousPreload = _preloadingPlayer;
            _preloadingPlayer = null;
            previousPreload?.Cancel();
        }
        StageSwitchTrace.Mark("preload.queue", sink: TraceSink, gen: preloadGeneration,
            data: $"target={DescribeUrl(path)} size={width}x{height} scale={scaleX:F2}/{scaleY:F2} q={_commands.Count}");
        _ = Task.Factory.StartNew(
            () => WorkerPreload(preloadGeneration, openGenerationAtPreload, path, width, height, scaleX, scaleY),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    /// <summary>取消正在 Open/预热的候场实例；只读引用，不持锁等 native。</summary>
    private void CancelPreloadingPlayer()
    {
        lock (_preloadGate)
        {
            _preloadingPlayer?.Cancel();
        }
    }

    /// <summary>清掉候场句柄再释放；与 Cancel/新 Preload 用同一把锁，避免对已销毁句柄再发 cancel。</summary>
    private void ReleasePreloadingPlayer(NativePlayer player)
    {
        lock (_preloadGate)
        {
            if (ReferenceEquals(_preloadingPlayer, player))
            {
                _preloadingPlayer = null;
            }
            player.Dispose();
        }
    }

    public void SetVolume(double volume)
    {
        _volume = Math.Clamp(volume, 0.0, 1.0);
        long generation = Volatile.Read(ref _generation);
        PostCommand(() =>
        {
            if (generation != Volatile.Read(ref _generation))
            {
                return;
            }
            _player?.SetVolume(_volume * 100.0);
            UpdateSnapshot();
        });
    }

    /// <summary>Applies a coded-source crop; zero dimensions restore full frame.</summary>
    /// <summary>超分档：0=off，1=FSR 1.0，2=NVIDIA VSR，3=Intel VSR；scale &lt;= 0 为 Auto。</summary>
    public void SetSuperResolution(int mode, float scale)
    {
        _superResolutionMode = mode;
        _superResolutionScale = scale;
        StageSwitchTrace.Mark("sr.desired", data: $"mode={mode} scale={scale:F2}");
        long generation = Volatile.Read(ref _generation);
        PostCommand(() =>
        {
            if (generation != Volatile.Read(ref _generation))
            {
                return;
            }
            NativePlayer? player = _player;
            if (player is null)
            {
                return;
            }
            // 换台/装载途中先记下 desired，等首帧落地后由 NotifyFirstFrameOnUi 补应用；
            // 不在这里抢在 adopt 前作用到旧实例，避免 VSR 管线重建拖住揭幕。
            if (_opening || !_ready || !_firstFrameNotified)
            {
                StageSwitchTrace.Mark("sr.defer", core: StageSwitchTrace.IdFor(player),
                    data: $"reason=opening mode={_superResolutionMode} scale={_superResolutionScale:F2}");
                return;
            }
            ApplySuperResolutionIfNeeded(player, "setting");
        });
    }

    /// <summary>
    /// 把当前 desired 配置应用到指定播放器实例；同一实例、同 mode/scale 不重复下发。
    /// 必须在播放器 worker 线程调用。
    /// </summary>
    private void ApplySuperResolutionIfNeeded(NativePlayer player, string reason, int attempt = 0)
    {
        if (ReferenceEquals(_superResolutionAppliedPlayer, player)
            && _superResolutionAppliedMode == _superResolutionMode
            && _superResolutionAppliedScale == _superResolutionScale)
        {
            StageSwitchTrace.Mark("sr.skip", core: StageSwitchTrace.IdFor(player),
                data: $"reason={reason} mode={_superResolutionMode} scale={_superResolutionScale:F2}");
            return;
        }

        if (!player.SetSuperResolution(_superResolutionMode, _superResolutionScale))
        {
            StageSwitchTrace.Mark("sr.fail", core: StageSwitchTrace.IdFor(player),
                data: $"reason={reason} mode={_superResolutionMode} scale={_superResolutionScale:F2} attempt={attempt}");
            // GPU/驱动忙时扩展可能暂时挂不上：只重试一次，避免无限重建管线。
            if (attempt == 0)
            {
                RetrySuperResolution(player);
            }
            return;
        }

        _superResolutionAppliedPlayer = player;
        _superResolutionAppliedMode = _superResolutionMode;
        _superResolutionAppliedScale = _superResolutionScale;
        StageSwitchTrace.Mark("sr.apply", core: StageSwitchTrace.IdFor(player),
            data: $"reason={reason} mode={_superResolutionMode} scale={_superResolutionScale:F2}");
        string scaleText = _superResolutionScale <= 0f
            ? "auto"
            : _superResolutionScale.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        string modeText = _superResolutionMode switch
        {
            1 => "fsr",
            2 => "nvidia-vsr",
            3 => "intel-vsr",
            4 => "anime4k-s",
            5 => "anime4k-vl",
            _ => "off",
        };
        MfLog.Write($"native-presenter: super resolution · {modeText} · scale {scaleText} · {reason}");
    }

    private void RetrySuperResolution(NativePlayer player)
    {
        long generation = Volatile.Read(ref _generation);
        _ = Task.Run(async () =>
        {
            await Task.Delay(300).ConfigureAwait(false);
            try
            {
                PostCommand(() =>
                {
                    if (generation != Volatile.Read(ref _generation) || !ReferenceEquals(_player, player))
                    {
                        return;
                    }
                    ApplySuperResolutionIfNeeded(player, "retry", attempt: 1);
                });
            }
            catch (InvalidOperationException)
            {
                // presenter 已 Dispose，重试作废。
            }
        });
    }

    /// <summary>首帧已在台上出画后，再向实际接管的实例补发最新 desired 配置。</summary>
    private void QueueSuperResolutionAfterFirstFrame()
    {
        long generation = Volatile.Read(ref _generation);
        PostCommand(() =>
        {
            if (generation != Volatile.Read(ref _generation))
            {
                return;
            }
            if (_player is { } player)
            {
                ApplySuperResolutionIfNeeded(player, "first-frame");
            }
        });
    }

    public void SetContentRect(uint x, uint y, uint width, uint height)
    {
        lock (_snapshotGate)
        {
            _contentX = x;
            _contentY = y;
            _contentWidth = width;
            _contentHeight = height;
            _hasPendingContentRect = true;
        }
        NotifyContentRectChanged();
        long generation = Volatile.Read(ref _generation);
        PostCommand(() =>
        {
            if (generation != Volatile.Read(ref _generation))
            {
                MfLog.Write($"native-presenter: content rect skipped · gen {generation} != {_generation}");
                return;
            }
            if (!ApplyPendingContentRect())
            {
                MfLog.Write("native-presenter: content rect deferred · player=null");
            }
        });
    }

    private bool ApplyPendingContentRect()
    {
        NativePlayer? player = _player;
        if (player is null)
        {
            return false;
        }
        uint x, y, width, height;
        lock (_snapshotGate)
        {
            if (!_hasPendingContentRect)
            {
                return true;
            }
            x = _contentX;
            y = _contentY;
            width = _contentWidth;
            height = _contentHeight;
        }
        MfLog.Write($"native-presenter: content rect command · player=ok · {width}x{height}+{x}+{y}");
        player.SetContentRect(x, y, width, height);
        return true;
    }

    private void NotifyContentRectChanged()
    {
        _ui?.TryEnqueue(() => ContentRectChanged?.Invoke());
    }

    /// <summary>B2-Lite stats stay on the player thread; arrays are copied before queueing.</summary>
    public void SetB2LiteActivity(uint sourceWidth, uint sourceHeight, float[] rowPct, float[] columnPct)
    {
        SetB2LiteActivity(sourceWidth, sourceHeight, rowPct, columnPct, null, 0, 0);
    }

    /// <summary>B2-Lite stats + optional shadow luma stay on the player thread; arrays are copied.</summary>
    public void SetB2LiteActivity(
        uint sourceWidth,
        uint sourceHeight,
        float[] rowPct,
        float[] columnPct,
        byte[]? luma,
        uint lumaWidth,
        uint lumaHeight)
    {
        float[] rows = (float[])rowPct.Clone();
        float[] columns = (float[])columnPct.Clone();
        byte[]? lumaCopy = luma is null ? null : (byte[])luma.Clone();
        long generation = Volatile.Read(ref _generation);
        PostCommand(() =>
        {
            if (generation != Volatile.Read(ref _generation))
            {
                return;
            }
            _player?.SetB2LiteActivity(sourceWidth, sourceHeight, rows, columns,
                lumaCopy, lumaWidth, lumaHeight);
        });
    }

    public void SetB2LiteCounts(
        uint sourceWidth,
        uint sourceHeight,
        ulong[] rowCounts,
        ulong[] columnCounts,
        ulong frames,
        byte[]? luma,
        uint lumaWidth,
        uint lumaHeight,
        byte[]? rowBright = null,
        byte[]? colBright = null)
    {
        ulong[] rows = (ulong[])rowCounts.Clone();
        ulong[] columns = (ulong[])columnCounts.Clone();
        byte[]? lumaCopy = luma is null ? null : (byte[])luma.Clone();
        byte[]? rowBrightCopy = rowBright is null ? null : (byte[])rowBright.Clone();
        byte[]? colBrightCopy = colBright is null ? null : (byte[])colBright.Clone();
        long generation = Volatile.Read(ref _generation);
        PostCommand(() =>
        {
            if (generation != Volatile.Read(ref _generation))
            {
                return;
            }
            _player?.SetB2LiteCounts(sourceWidth, sourceHeight, rows, columns,
                frames, lumaCopy, lumaWidth, lumaHeight);
            if (_player is { } applied
                && applied.TryGetContentRect(out uint x, out uint y, out uint width, out uint height))
            {
                uint targetWidth = applied.VideoWidth > 0 ? (uint)applied.VideoWidth : sourceWidth;
                uint targetHeight = applied.VideoHeight > 0 ? (uint)applied.VideoHeight : sourceHeight;
                if (rowBrightCopy is { Length: > 0 } rowMask
                    && colBrightCopy is { Length: > 0 } colMask
                    // Rust 返回的 rect 已按主视频分辨率缩放，而 row/col mask 是
                    // shadow 网格；必须用当前视频尺寸映射，不能改用 activity 的
                    // shadow 尺寸（720P 时 shadow 是 576x1030、主视频是 720x1288）。
                    && B2LiteEdgeRefine.Refine(x, y, width, height, rowMask, colMask,
                        targetWidth, targetHeight) is { } refined)
                {
                    MfLog.Write(
                        $"b2-edge: refine {width}x{height}+{x}+{y} → " +
                        $"{refined.Width}x{refined.Height}+{refined.X}+{refined.Y}");
                    SetContentRect(refined.X, refined.Y, refined.Width, refined.Height);
                    B2LiteContentRectComputed?.Invoke(new B2LiteContentRect(
                        refined.X, refined.Y, refined.Width, refined.Height,
                        targetWidth, targetHeight));
                }
                else
                {
                    if (rowBrightCopy is not null || colBrightCopy is not null)
                    {
                        MfLog.Write($"b2-edge: no refine · masks {rowBrightCopy?.Length}/{colBrightCopy?.Length}");
                    }
                    // Rust 已经算好并应用了；这里把矩形再走一次 SetContentRect 的
                    // 队列语义，保证它会在换源/重建后重新落到当前 presenter。
                    SetContentRect(x, y, width, height);
                    B2LiteContentRectComputed?.Invoke(new B2LiteContentRect(
                        x, y, width, height, targetWidth, targetHeight));
                }
            }
        });
    }

    public void Resize(uint width, uint height, float scaleX, float scaleY)
    {
        long generation = Volatile.Read(ref _generation);
        long queuedAt = Environment.TickCount64;
        // 诊断入队：骤发聚合计数 + 逐条序号（序号随本簇递增，代次看 drop 行）
        RecordResizeQueued(width, height, queuedAt);
        int seq = _resizeBurstRequests;
        PostCommand(() =>
        {
            if (generation != Volatile.Read(ref _generation))
            {
                MfLog.Write($"native-resize: drop seq={seq} {width}x{height} 代次过期");
                return;
            }
            long before = Stopwatch.GetTimestamp();
            _player?.Resize(width, height, scaleX, scaleY);
            long applyMs = (long)Stopwatch.GetElapsedTime(before).TotalMilliseconds;
            MfLog.Write($"native-resize: applied seq={seq} {width}x{height} 排队={Environment.TickCount64 - queuedAt}ms 耗时={applyMs}ms");
            UpdateSnapshot();
        });
    }

    // 诊断：UI 线程累计一簇 Resize；静默 250ms 由 timer flush，间隔超窗由新请求打断结算。
    private void RecordResizeQueued(uint width, uint height, long nowMs)
    {
        if (_resizeBurstRequests > 0 && nowMs - _resizeBurstStartMs > 250)
        {
            EmitResizeBurst("打断");
        }
        if (_resizeBurstRequests == 0)
        {
            _resizeBurstStartMs = nowMs;
        }
        _resizeBurstRequests++;
        _resizeBurstFinalWidth = width;
        _resizeBurstFinalHeight = height;
        _resizeBurstTimer?.Stop();
        _resizeBurstTimer?.Start();
    }

    private void EmitResizeBurst(string why)
    {
        if (_resizeBurstRequests == 0)
        {
            return;
        }
        MfLog.Write($"native-resize: burst[{why}] 请求={_resizeBurstRequests} 跨度={Environment.TickCount64 - _resizeBurstStartMs}ms 最终={_resizeBurstFinalWidth}x{_resizeBurstFinalHeight}");
        _resizeBurstRequests = 0;
    }

    public void CancelPreload()
    {
        InvalidatePreload();
        PostCommand(ReleasePreloaded);
    }

    private void InvalidatePreload()
    {
        Volatile.Write(ref _preloadingPath, string.Empty);
        Interlocked.Increment(ref _preloadGeneration);
        CancelPreloadingPlayer();
    }

    private void ReleasePreloaded()
    {
        _preloaded?.Dispose();
        _preloaded = null;
        _preloadedPath = string.Empty;
        _preloadedGeneration = 0;
    }

    public void Stop()
    {
        MemoryProbe.Add("presenter.stop", 1);
        DetachSwapChain();
        Interlocked.Increment(ref _generation);
        _renderFailed = false;
        lock (_snapshotGate) _requestedPosition = null;
        InvalidatePreload();
        _opening = false;
        _openPosted = false;
        _opened = false;
        _paused = true;
        _pendingPath = string.Empty;
        _pendingSeekSeconds = 0.0;
        // If the worker is currently blocked in avio_open2/av_read_frame, let
        // FFmpeg's interrupt callback abort it before the queued Stop runs.
        // 读 _player 走 Volatile：它由 worker 线程在 WorkerOpen 里换掉（旧实例 Stop+Dispose 后置空再 new），
        // 裸读可能拿到正在被释放的那一枚；NativePlayer 自己再用句柄门兜一层。
        Volatile.Read(ref _player)?.Cancel();
        PostCommand(() =>
        {
            _ready = false;
            _player?.Stop();
            ReleasePreloaded();
            _superResolutionAppliedPlayer = null;
            UpdateSnapshot();
        });
    }

    public void Clear() => Stop();

    public void Dispose()
    {
        if (_stopping)
        {
            return;
        }
        _stopping = true;
        Interlocked.Increment(ref _generation);
        Volatile.Read(ref _player)?.Cancel();
        DetachSwapChain();
        _resizeBurstTimer?.Stop();
        InvalidatePreload();
        _commands.CompleteAdding();
    }

    /// <summary>把交换链从 SwapChainPanel 上摘下来；必须在 UI 线程。防面板攥着旧
    /// 交换链/合成资源，换条与回场时由 Stop() 统一走这里。</summary>
    private void DetachSwapChain()
    {
        if (!_swapChainAttached)
        {
            return;
        }
        _swapChainAttached = false;
        try
        {
            AttachToPanel(IntPtr.Zero);
        }
        catch (Exception ex)
        {
            MfLog.Write("native-presenter: 摘交换链失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private readonly record struct OpenRequest(
        string Path,
        double StartSeconds,
        bool Paused,
        double Volume,
        uint Width,
        uint Height,
        float ScaleX,
        float ScaleY);

    private void ApplySize()
    {
        double width = ActualWidth;
        double height = ActualHeight;
        MfLog.Write($"native-presenter: size {width:F0}x{height:F0}");
        if (width <= 0 || height <= 0)
        {
            return;
        }
        _scaleX = (float)(_panel.CompositionScaleX <= 0 ? 1 : _panel.CompositionScaleX);
        _scaleY = (float)(_panel.CompositionScaleY <= 0 ? 1 : _panel.CompositionScaleY);
        uint pixelWidth = (uint)Math.Max(1, Math.Round(width * _scaleX));
        uint pixelHeight = (uint)Math.Max(1, Math.Round(height * _scaleY));
        bool sizeChanged = pixelWidth != _width || pixelHeight != _height;
        _width = pixelWidth;
        _height = pixelHeight;
        if (_opening)
        {
            MaybeStartOpen();
            return;
        }
        if (_opened && sizeChanged)
        {
            Resize(_width, _height, _scaleX, _scaleY);
        }
    }

    private void MaybeStartOpen()
    {
        if (!_opening || _openPosted || _pendingPath.Length == 0
            || _width == 0 || _height == 0)
        {
            return;
        }
        _openPosted = true;
        long generation = Volatile.Read(ref _generation);
        var request = new OpenRequest(
            _pendingPath,
            _pendingSeekSeconds,
            _pendingPaused,
            _volume,
            _width,
            _height,
            _scaleX,
            _scaleY);
        StageSwitchTrace.Mark("open.queue", sink: TraceSink, gen: generation,
            data: $"target={DescribeUrl(request.Path)} size={request.Width}x{request.Height} scale={request.ScaleX:F2}/{request.ScaleY:F2} q={_commands.Count}");
        PostCommand(() => WorkerOpen(generation, request));
    }

    private bool PostCommand(Action run, NativePlayer? candidate = null)
    {
        if (_stopping) return false;
        try
        {
            return _commands.TryAdd((run, candidate));
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void WorkerLoop()
    {
        try
        {
            while (!_commands.IsCompleted)
            {
                // A paused seek still needs ticks until its target frame is submitted.
                bool seeking = _ready && _player is { IsSeeking: true };
                int waitMs = Timeout.Infinite;
                if (!_stopping && _ready && _player is not null && (!_paused || seeking))
                {
                    waitMs = seeking ? 1 : 5;
                    // Drain any newer targets, then start this seek without a Windows timer tick.
                    if (seeking && _renderSeekNow) waitMs = 0;
                }
                if (_commands.TryTake(out var command, waitMs))
                {
                    try
                    {
                        if (_stopping) command.Candidate?.Dispose();
                        else command.Run();
                    }
                    catch (Exception ex)
                    {
                        ReportWorkerError(ex);
                    }
                    continue;
                }
                if (!_stopping && _ready && (!_paused || seeking) && _player is { } player)
                {
                    try
                    {
                        _renderSeekNow = false;
                        long renderGeneration = Volatile.Read(ref _generation);
                        bool rendered = player.Render();
                        UpdateSnapshot();
                        if (!rendered)
                        {
                            // Native retries are exhausted. A new Play/Seek rebuilds
                            // the pipeline, including a failed hardware decoder.
                            if (renderGeneration != Volatile.Read(ref _generation) || _opening) continue;
                            _ready = false;
                            _renderFailed = true;
                            ReportWorkerError(new InvalidOperationException(player.LastError()));
                            continue;
                        }
                        _frameCount++;
                        if (_frameCount % 120 == 0)
                        {
                            MfLog.Write($"native-presenter: tick {_frameCount} · pos {_snapshotPosition:F2}s · frame {_snapshotHasFrame}");
                        }
                        if (!_firstFrameNotified && _snapshotHasFrame)
                        {
                            NotifyFirstFrame();
                        }
                        if (!_paused && !_endNotified && _snapshotHasFrame && _snapshotDuration > 0.1
                            && _snapshotPosition >= _snapshotDuration - 0.15 && !player.IsSeeking)
                        {
                            _endNotified = true;
                            // EOF 后停住渲染循环：Rust 的 position_seconds 在 !paused 时按墙钟走，
                            // 不置暂停会让结束后的 Position 一直往上涨（日志里 54.5/47.9 就是它）。
                            _paused = true;
                            MfLog.Write($"native-presenter: ended at {_snapshotPosition:F2}/{_snapshotDuration:F2}s");
                            long generation = Volatile.Read(ref _generation);
                            _ui?.TryEnqueue(() =>
                            {
                                if (generation == Volatile.Read(ref _generation))
                                {
                                    Ended?.Invoke();
                                }
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        ReportWorkerError(ex);
                    }
                }
                // 不要再叠加 Thread.Sleep(4)：BlockingCollection.TryTake 的
                // 5ms 超时在 Windows 默认 15.6ms 时钟粒度下已经实际等待
                // ~15.6ms；再睡 4ms 会把渲染循环压到 ~31Hz，60fps 片源
                // 只能出 ~32 帧/秒（表现为 0.5x 慢放）。
            }
        }
        finally
        {
            try
            {
                _player?.Dispose();
                _preloaded?.Dispose();
            }
            catch
            {
                // 播放线程退出阶段不能把进程带走
            }
            _player = null;
            _preloaded = null;
            MemoryProbe.Add("presenter.live", -1);
        }
    }

    private void WorkerPreload(
        long preloadGeneration,
        long openGenerationAtPreload,
        string path,
        uint width,
        uint height,
        float scaleX,
        float scaleY)
    {
        long preloadStarted = Environment.TickCount64;
        int preloadRenders = 0;
        int playerId = 0;

        void TracePreloadEnd(string reason, bool hasFrame) =>
            StageSwitchTrace.Mark("preload.worker.end", sink: TraceSink, core: playerId, gen: preloadGeneration,
                data: $"target={DescribeUrl(path)} elapsed_ms={Environment.TickCount64 - preloadStarted} " +
                    $"renders={preloadRenders} has_frame={(hasFrame ? 1 : 0)} reason={reason}");

        if (preloadGeneration != Volatile.Read(ref _preloadGeneration) || _stopping)
        {
            TracePreloadEnd("stale", false);
            return;
        }

        NativePlayer? player = null;
        try
        {
            player = new NativePlayer();
            lock (_preloadGate)
            {
                if (preloadGeneration != Volatile.Read(ref _preloadGeneration) || _stopping)
                {
                    player.Dispose();
                    player = null;
                    TracePreloadEnd("stale", false);
                    return;
                }
                _preloadingPlayer = player;
            }
            playerId = StageSwitchTrace.IdFor(player);
            StageSwitchTrace.Mark("preload.worker.begin", sink: TraceSink, core: playerId, gen: preloadGeneration,
                data: $"target={DescribeUrl(path)} size={width}x{height} scale={scaleX:F2}/{scaleY:F2}");
            // 预载 Open 不能无限等 CDN：候场任务已经独立于 presenter worker；
            // capi 的 cancel 只在 state 已建立时才生效，Open 阻塞期间从别的线程
            // 调 cancel 既救不了这次 Open，又会和 Open 抢同一句柄。这里只做
            // 返回后的迟到判定，真正兜住前台的是“预载不再占用 presenter 队列”。
            int openTimeoutMs = ReadPreloadOpenTimeoutMs();
            long openDeadline = openTimeoutMs > 0 ? Environment.TickCount64 + openTimeoutMs : 0;
            // 候场候选一律不挂超分：后台多跑一条 VSR/FSR 会多一份 GPU 管线。
            player.SetSuperResolution(0, _superResolutionScale);
            StageSwitchTrace.Mark("sr.apply", sink: TraceSink, core: playerId,
                data: $"reason=preload mode=0 scale={_superResolutionScale:F2}");
            // 候场预载：迷你 6 面池解首帧并上屏，然后释放解码池，只留已打开的
            // demux + 有界包窗口 + 渲染表面（不再建完整播放管线）。
            long warmupStarted = Environment.TickCount64;
            player.OpenPreload(path, width, height, scaleX, scaleY);
            preloadRenders = 1;

            if (openDeadline != 0 && Environment.TickCount64 > openDeadline)
            {
                ReleasePreloadingPlayer(player);
                player = null;
                TracePreloadEnd("timeout", false);
                MfLog.Write($"native-presenter: preload open 超时 {openTimeoutMs}ms，丢弃候选 · {DescribeUrl(path)}");
                return;
            }

            if (preloadGeneration != Volatile.Read(ref _preloadGeneration) || _stopping)
            {
                ReleasePreloadingPlayer(player);
                player = null;
                TracePreloadEnd("cancelled", false);
                MfLog.Write("native-presenter: preload cancelled · " + DescribeUrl(path));
                return;
            }

            bool hasFrame = player.HasFrame;
            long warmupElapsed = Environment.TickCount64 - warmupStarted;
            MemoryProbe.Add(hasFrame ? "preload.ready" : "preload.noframe", 1);
            MfLog.Write($"native-presenter: preloaded(mini) {DescribeUrl(path)} · frame={hasFrame}"
                + $" · warmup={warmupElapsed}ms");
            if (!hasFrame)
            {
                ReleasePreloadingPlayer(player);
                player = null;
                TracePreloadEnd("no-frame", false);
                return;
            }

            player.SetVolume(_volume * 100.0);
            NativePlayer candidate = player;
            player = null;
            // 候选实例只在 preload 线程里碰过；把落槽动作交回 presenter worker，
            // 保证和前台 Open/Stop 对 _preloaded 的读写仍只有一条线程。
            if (!PostCommand(() => CommitPreloaded(
                candidate, path, width, height, scaleX, scaleY, preloadGeneration, openGenerationAtPreload), candidate))
            {
                ReleasePreloadingPlayer(candidate);
                TracePreloadEnd("stale", false);
                return;
            }
            lock (_preloadGate)
            {
                if (ReferenceEquals(_preloadingPlayer, candidate))
                {
                    _preloadingPlayer = null;
                }
            }
            TracePreloadEnd("ready", true);
        }
        catch (Exception ex)
        {
            if (player is not null)
            {
                ReleasePreloadingPlayer(player);
                player = null;
            }
            TracePreloadEnd("error", false);
            MfLog.Write("native-presenter: preload 失败 · " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            if (player is not null)
            {
                ReleasePreloadingPlayer(player);
                player = null;
            }
            if (preloadGeneration == Volatile.Read(ref _preloadGeneration))
            {
                Volatile.Write(ref _preloadingPath, string.Empty);
            }
        }
    }

    /// <summary>
    /// 在 presenter worker 上把候场候选落槽。openGeneration 对不上说明预载期间
    /// 已经发生过前台 Open，候选不再有接管价值，直接释放。
    /// </summary>
    private void CommitPreloaded(
        NativePlayer player,
        string path,
        uint width,
        uint height,
        float scaleX,
        float scaleY,
        long preloadGeneration,
        long openGenerationAtPreload)
    {
        if (_stopping
            || preloadGeneration != Volatile.Read(ref _preloadGeneration)
            || openGenerationAtPreload != Volatile.Read(ref _generation))
        {
            player.Dispose();
            return;
        }
        _preloaded?.Dispose();
        _preloaded = player;
        _preloadedPath = path;
        _preloadedWidth = width;
        _preloadedHeight = height;
        _preloadedScaleX = scaleX;
        _preloadedScaleY = scaleY;
        _preloadedGeneration = preloadGeneration;
    }

    private void WorkerOpen(long generation, OpenRequest request)
    {
        if (generation != Volatile.Read(ref _generation) || _stopping)
        {
            StageSwitchTrace.Mark("open.worker.skip", sink: TraceSink, gen: generation,
                data: $"target={DescribeUrl(request.Path)} reason={(_stopping ? "stopping" : "stale")}");
            return;
        }
        long workerStarted = Environment.TickCount64;
        string preloadedShape = _preloaded is null
            ? "none"
            : $"{_preloadedWidth}x{_preloadedHeight}/frame={(_preloaded.HasFrame ? 1 : 0)}";
        StageSwitchTrace.Mark("open.worker.begin", sink: TraceSink, gen: generation,
            data: $"target={DescribeUrl(request.Path)} size={request.Width}x{request.Height} " +
                $"scale={request.ScaleX:F2}/{request.ScaleY:F2} preloaded={preloadedShape} q={_commands.Count}");
        try
        {
            _ready = false;
            _renderFailed = false;
            _opening = true;
            _opened = false;
            _firstFrameNotified = false;
            _endNotified = false;
            PreloadAdoptDecision adoptDecision = PreloadAdoptPolicy.Decide(
                _preloaded is not null,
                _preloaded?.HasFrame == true,
                _preloadedGeneration,
                Volatile.Read(ref _preloadGeneration),
                _preloadedPath,
                request.Path,
                _preloadedScaleX,
                request.ScaleX,
                _preloadedScaleY,
                request.ScaleY,
                _preloadedWidth,
                _preloadedHeight,
                request.Width,
                request.Height);

            if (adoptDecision is PreloadAdoptDecision.AdoptNoResize or PreloadAdoptDecision.AdoptWithResize)
            {
                long adoptedPreloadGeneration = _preloadedGeneration;
                int adoptedPlayerId = StageSwitchTrace.IdFor(_preloaded!);
                uint oldWidth = _preloadedWidth;
                uint oldHeight = _preloadedHeight;
                bool resizePreloaded = adoptDecision == PreloadAdoptDecision.AdoptWithResize;
                if (resizePreloaded)
                {
                    try
                    {
                        _preloaded!.Resize(request.Width, request.Height, request.ScaleX, request.ScaleY);
                        MfLog.Write($"native-presenter: adopt preloaded · resized "
                            + $"{oldWidth}x{oldHeight}→{request.Width}x{request.Height}");
                    }
                    catch (Exception resizeEx)
                    {
                        StageSwitchTrace.Mark("open.adopt.resize-fail", sink: TraceSink, core: adoptedPlayerId, gen: generation,
                            data: $"old={oldWidth}x{oldHeight} new={request.Width}x{request.Height} error={resizeEx.GetType().Name}");
                        MfLog.Write("native-presenter: adopt preloaded · resize 失败，回退冷开 · " + resizeEx.Message);
                        _preloaded!.Dispose();
                        _preloaded = null;
                        _preloadedPath = string.Empty;
                        _preloadedGeneration = 0;
                        adoptDecision = PreloadAdoptDecision.ColdOpenAfterResizeFailure;
                    }
                }

                if (adoptDecision != PreloadAdoptDecision.ColdOpenAfterResizeFailure)
                {
                    NativePlayer adopted = _preloaded!;
                    bool canPromote = request.StartSeconds <= 0.05 && adopted.CanPromote;
                    bool promoted = false;
                    if (canPromote)
                    {
                        // 先放掉旧管线（台上下一条的完整解码池），再把预载票据提升成
                        // 完整解码器；顺序反了就会出现 old full + new full 双池峰值。
                        _player?.Stop();
                        _player?.Dispose();
                        _player = null;
                        long promoteStarted = Environment.TickCount64;
                        try
                        {
                            promoted = adopted.Promote(request.Volume);
                        }
                        catch (Exception promoteEx)
                        {
                            MfLog.Write("native-presenter: promote 抛了 · " + promoteEx.Message);
                            promoted = false;
                        }
                        MfLog.Write($"native-presenter: promote preloaded · ok={promoted} · {Environment.TickCount64 - promoteStarted}ms · {DescribeUrl(request.Path)}");
                        if (!promoted)
                        {
                            MfLog.Write("native-presenter: promote 失败，回退冷开 · " + adopted.LastError());
                            adopted.Dispose();
                            _preloaded = null;
                            _preloadedPath = string.Empty;
                            _preloadedGeneration = 0;
                        }
                    }
                    else if (request.StartSeconds <= 0.05)
                    {
                        // 包窗口超限 / 票据不完整：首帧不能直接接管，丢弃候选走冷开。
                        MfLog.Write($"native-presenter: preload 不可提升(handoff) · {DescribeUrl(request.Path)}");
                        adopted.Dispose();
                        _preloaded = null;
                        _preloadedPath = string.Empty;
                        _preloadedGeneration = 0;
                    }

                    if (promoted)
                    {
                        _player = adopted;
                        _preloaded = null;
                        _preloadedPath = string.Empty;
                        _preloadedGeneration = 0;
                        StageSwitchTrace.Mark("open.adopt", sink: TraceSink, core: adoptedPlayerId, gen: generation,
                            data: $"preload_gen={adoptedPreloadGeneration} old={oldWidth}x{oldHeight} " +
                                $"new={request.Width}x{request.Height} resize={(resizePreloaded ? 1 : 0)} promote=1");
                        if (!resizePreloaded)
                        {
                            MfLog.Write("native-presenter: adopt preloaded (promote)");
                        }
                        MemoryProbe.Add("open.adopt", 1);
                        adopted.SetVolume(request.Volume * 100.0);
                        adopted.SetPaused(request.Paused);
                        UpdateSnapshot();
                        ApplyPendingContentRect();
                        _paused = request.Paused;
                        _ready = true;
                        long swapStarted = Stopwatch.GetTimestamp();
                        IntPtr adoptedSwapChain = adopted.GetSwapChain();
                        long swapMs = (long)Stopwatch.GetElapsedTime(swapStarted).TotalMilliseconds;
                        StageSwitchTrace.Mark("open.worker.end", sink: TraceSink, core: adoptedPlayerId, gen: generation,
                            data: $"mode=adopt promote=1 preload_gen={adoptedPreloadGeneration} get_swapchain_ms={swapMs} " +
                                $"has_frame={(_snapshotHasFrame ? 1 : 0)} worker_ms={Environment.TickCount64 - workerStarted} q={_commands.Count}");
                        PostFinishOpen(generation, request, adoptedSwapChain);
                        return;
                    }
                }
            }
            if (_preloaded is not null)
            {
                _preloaded.Dispose();
                _preloaded = null;
                _preloadedPath = string.Empty;
                _preloadedGeneration = 0;
            }
            // Recreate the player object instead of reusing a disposed state;
            // the old D3D11 decoder/swap-chain can otherwise keep GPU
            // resources alive across quality switches.
            if (_player is not null)
            {
                _player.Stop();
                _player.Dispose();
                _player = null;
            }
            _player = new NativePlayer();
            int coldPlayerId = StageSwitchTrace.IdFor(_player);
            // 冷开同样先不挂 VSR：先把首帧解出来，NotifyFirstFrameOnUi 后再补最新 desired。
            _superResolutionAppliedPlayer = null;
            _superResolutionAppliedMode = 0;
            _superResolutionAppliedScale = 0f;
            _player.Stop();
            MfLog.Write($"native-presenter: open {DescribeUrl(request.Path)} · {request.Width}x{request.Height} scale {request.ScaleX:F2}/{request.ScaleY:F2}");
            _player.SetVolume(request.Volume * 100.0);
            _player.Open(request.Path, request.Width, request.Height, request.ScaleX, request.ScaleY);
            if (request.StartSeconds > 0.0)
            {
                _player.Seek(request.StartSeconds);
            }

            // 首帧也在播放线程预热，别让 UI 线程接第一帧时做 VideoProcessor
            // 初始化和首帧解码。
            _player.SetPaused(false);
            for (int i = 0; i < 8 && !_player.HasFrame; i++)
            {
                _player.Render();
            }
            _player.SetPaused(request.Paused);
            _paused = request.Paused;
            UpdateSnapshot();
            ApplyPendingContentRect();
            _ready = true;

            long coldSwapStarted = Stopwatch.GetTimestamp();
            IntPtr swapChain = _player.GetSwapChain();
            long coldSwapMs = (long)Stopwatch.GetElapsedTime(coldSwapStarted).TotalMilliseconds;
            MemoryProbe.Add("open.cold", 1);
            MfLog.Write("native-presenter: player open ok");
            StageSwitchTrace.Mark("open.worker.end", sink: TraceSink, core: coldPlayerId, gen: generation,
                data: $"mode=cold get_swapchain_ms={coldSwapMs} has_frame={(_snapshotHasFrame ? 1 : 0)} " +
                    $"worker_ms={Environment.TickCount64 - workerStarted} q={_commands.Count}");
            PostFinishOpen(generation, request, swapChain);
        }
        catch (Exception ex)
        {
            // 把失败的 URL 带上（Protocol not found 这类错误光看异常文本不知道是哪条地址）
            MfLog.Write($"native-presenter: open 异常 url={DescribeUrl(request.Path)} gen={generation} · {ex.GetType().Name} · {ex.Message}");
            _ui?.TryEnqueue(() => FailOpen(generation, ex));
        }
    }

    private void PostFinishOpen(long generation, OpenRequest request, IntPtr swapChain)
    {
        long posted = Environment.TickCount64;
        if (_ui?.TryEnqueue(() => FinishOpen(generation, request, swapChain, posted)) != true)
            Marshal.Release(swapChain);
    }

    private void FinishOpen(long generation, OpenRequest request, IntPtr swapChain, long uiEnqueuedAtMs)
    {
        if (_stopping || generation != Volatile.Read(ref _generation))
        {
            Marshal.Release(swapChain);
            return;
        }
        var trace = StageSwitchTrace.Current;
        int playerId = _player is null ? 0 : StageSwitchTrace.IdFor(_player);
        trace?.Mark("open.ui.dequeue", sink: TraceSink, core: playerId, gen: generation,
            data: $"wait_ms={Environment.TickCount64 - uiEnqueuedAtMs} target={DescribeUrl(request.Path)}");
        try
        {
            MfLog.Write($"native-presenter: swap chain 0x{swapChain.ToInt64():X}");
            long attachStarted = Stopwatch.GetTimestamp();
            AttachToPanel(swapChain);
            long resizeMs = 0;
            if (_width != request.Width || _height != request.Height)
            {
                long resizeStarted = Stopwatch.GetTimestamp();
                Resize(_width, _height, _scaleX, _scaleY);
                resizeMs = (long)Stopwatch.GetElapsedTime(resizeStarted).TotalMilliseconds;
            }
            long attachTotalMs = (long)Stopwatch.GetElapsedTime(attachStarted).TotalMilliseconds;
            _opened = true;
            _opening = false;
            _swapChainAttached = true;
            _lastAttachTickMs = Environment.TickCount64;
            MfLog.Write("native-presenter: attached to SwapChainPanel");
            if (trace is not null)
            {
                trace.Record("swap.attach", attachStarted, Stopwatch.GetTimestamp(), sink: TraceSink, core: playerId, gen: generation,
                    data: $"attach_ms={attachTotalMs} resize_enqueue_ms={resizeMs} panel={_width}x{_height} request={request.Width}x{request.Height}");
            }
            if (HasFrame)
            {
                NotifyFirstFrameOnUi(generation);
            }
        }
        catch (Exception ex)
        {
            FailOpen(generation, ex);
        }
        finally
        {
            Marshal.Release(swapChain);
        }
    }

    private void FailOpen(long generation, Exception ex)
    {
        if (generation != Volatile.Read(ref _generation))
        {
            return;
        }
        _opening = false;
        _openPosted = false;
        MfLog.Write($"native-presenter: FAILED {ex.GetType().Name} · {ex.Message}");
        Failed?.Invoke($"native-player: {ex.GetType().Name} · {ex.Message}");
    }

    private void UpdateSnapshot()
    {
        NativePlayer? player = _player;
        if (player is null)
        {
            return;
        }
        double position = player.Position;
        double duration = player.Duration;
        bool hasFrame = player.HasFrame;
        int width = player.VideoWidth;
        int height = player.VideoHeight;
        lock (_snapshotGate)
        {
            _snapshotPosition = position;
            _snapshotDuration = duration;
            _snapshotHasFrame = hasFrame;
            _snapshotVideoWidth = width;
            _snapshotVideoHeight = height;
        }
    }

    private void NotifyFirstFrame()
    {
        long generation = Volatile.Read(ref _generation);
        _ui?.TryEnqueue(() => NotifyFirstFrameOnUi(generation));
    }

    private void NotifyFirstFrameOnUi(long generation)
    {
        if (_stopping || generation != Volatile.Read(ref _generation) || _firstFrameNotified)
        {
            return;
        }
        _firstFrameNotified = true;
        MfLog.Write("native-presenter: first frame");
        StageSwitchTrace.Mark("first.frame", sink: TraceSink, core: _player is null ? 0 : StageSwitchTrace.IdFor(_player), gen: generation,
            data: $"after_attach_ms={(_lastAttachTickMs > 0 ? Environment.TickCount64 - _lastAttachTickMs : -1)}");
        Rendered?.Invoke();
        FirstFrame?.Invoke();
        // 先让候选首帧按已有管线出画；VSR/FSR 的管线重建排在这之后。
        QueueSuperResolutionAfterFirstFrame();
    }

    private void ReportWorkerError(Exception ex)
    {
        if (_renderErrorReported)
        {
            return;
        }
        _renderErrorReported = true;
        string message = $"{ex.GetType().Name} · {ex.Message}";
        MfLog.Write("native-presenter: worker FAILED · " + message);
        long generation = Volatile.Read(ref _generation);
        _ui?.TryEnqueue(() =>
        {
            if (!_stopping && generation == Volatile.Read(ref _generation))
                Failed?.Invoke("native-player: " + message);
        });
    }

    private void AttachToPanel(IntPtr swapChain)
    {
        IntPtr panelUnknown = IntPtr.Zero;
        try
        {
            try
            {
                panelUnknown = WinRT.MarshalInspectable<object>.FromManaged(_panel);
            }
            catch
            {
                panelUnknown = Marshal.GetIUnknownForObject(_panel);
            }
            if (panelUnknown == IntPtr.Zero)
            {
                throw new InvalidOperationException("拿不到 SwapChainPanel 的 IUnknown");
            }

            string[] guids = ["63AAD0B8-7C24-40FF-85A8-640D944CC325", "F92F19D2-3ADE-45A6-A20C-F6F1EA90554B"];
            foreach (string text in guids)
            {
                Guid iid = new(text);
                int hr = Marshal.QueryInterface(panelUnknown, in iid, out IntPtr native);
                if (hr < 0 || native == IntPtr.Zero)
                {
                    continue;
                }
                try
                {
                    IntPtr vtable = Marshal.ReadIntPtr(native);
                    IntPtr setSwapChain = Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size);
                    var fn = Marshal.GetDelegateForFunctionPointer<SetSwapChainFn>(setSwapChain);
                    int rc = fn(native, swapChain);
                    if (rc >= 0)
                    {
                        return;
                    }
                    throw new InvalidOperationException($"SetSwapChain 返回 0x{rc:X8}");
                }
                finally
                {
                    Marshal.Release(native);
                }
            }
            throw new InvalidOperationException("ISwapChainPanelNative 查询失败");
        }
        finally
        {
            if (panelUnknown != IntPtr.Zero)
            {
                Marshal.Release(panelUnknown);
            }
        }
    }

    private static string DescribeUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            || !uri.Scheme.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }
        string videoId = uri.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(static pair => pair.Split('=', 2))
            .FirstOrDefault(static pair => pair.Length == 2 && pair[0] == "video_id")?[1] ?? string.Empty;
        return videoId.Length == 0
            ? uri.GetLeftPart(UriPartial.Path)
            : $"{uri.GetLeftPart(UriPartial.Path)} · video_id={Uri.UnescapeDataString(videoId)}";
    }

    /// <summary>预载 Open 的最长等待：超时取消候场候选，别让前台 Open 排在慢 CDN 后面。</summary>
    private static int ReadPreloadOpenTimeoutMs() =>
        int.TryParse(Environment.GetEnvironmentVariable("WDY_PRELOAD_OPEN_TIMEOUT_MS"), out int ms) && ms >= 0
            ? ms
            : 3000;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetSwapChainFn(IntPtr thisPtr, IntPtr swapChain);
}
#endif
