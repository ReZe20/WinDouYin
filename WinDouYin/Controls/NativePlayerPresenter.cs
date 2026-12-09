#if !HAS_UNO
using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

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

    private readonly DispatcherQueue? _ui;
    private readonly BlockingCollection<Action> _commands = new();
    private readonly Thread _worker;
    private readonly object _snapshotGate = new();

    private NativePlayer? _player;
    private NativePlayer? _preloaded;
    private string _preloadedPath = string.Empty;
    private uint _preloadedWidth;
    private uint _preloadedHeight;
    private float _preloadedScaleX = 1f;
    private float _preloadedScaleY = 1f;
    private volatile bool _stopping;
    private volatile bool _ready;
    private volatile bool _paused;
    private volatile bool _renderErrorReported;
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
    private bool _pendingPaused;
    private double _volume = 1.0;
    private int _superResolutionMode;
    private float _superResolutionScale;
    private uint _width;
    private uint _height;
    private float _scaleX = 1f;
    private float _scaleY = 1f;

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
        SizeChanged += (_, _) => ApplySize();
        _panel.CompositionScaleChanged += (_, _) => ApplySize();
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
                return _snapshotPosition;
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

    public void Open(string path)
    {
        Open(path, 0.0, false);
    }

    public void Open(string path, double startSeconds, bool paused)
    {
        Interlocked.Increment(ref _generation);
        _hasPendingContentRect = false;
        _openPosted = false;
        _opening = true;
        _opened = false;
        _firstFrameNotified = false;
        _endNotified = false;
        _paused = paused;
        _pendingPath = path;
        _pendingSeekSeconds = startSeconds;
        _pendingPaused = paused;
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
        _paused = paused;
        long generation = Volatile.Read(ref _generation);
        _commands.Add(() =>
        {
            if (generation != Volatile.Read(ref _generation))
            {
                return;
            }
            _player?.SetPaused(paused);
            UpdateSnapshot();
        });
    }

    public void Seek(double seconds)
    {
        long generation = Volatile.Read(ref _generation);

        // 用户/业务把播放点拉回正常区间时，重新武装结束事件：同一会话内
        // LoopBack、ReplayLiveClip、FeaturedPreview.OnEnded 都靠这条才能第二次触发 Ended。
        double duration;
        lock (_snapshotGate)
        {
            duration = _snapshotDuration;
        }

        if (_endNotified && (seconds <= 0.05 || (duration > 0.1 && seconds < duration - 0.5)))
        {
            _endNotified = false;
        }

        _commands.Add(() =>
        {
            if (generation != Volatile.Read(ref _generation))
            {
                return;
            }
            _player?.Seek(seconds);
            _player?.Render();
            UpdateSnapshot();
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
            return;
        }
        long generation = Volatile.Read(ref _generation);
        uint width = _width;
        uint height = _height;
        float scaleX = _scaleX;
        float scaleY = _scaleY;
        _commands.Add(() => WorkerPreload(generation, path, width, height, scaleX, scaleY));
    }

    public void SetVolume(double volume)
    {
        _volume = Math.Clamp(volume, 0.0, 1.0);
        long generation = Volatile.Read(ref _generation);
        _commands.Add(() =>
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
        _commands.Add(() =>
        {
            NativePlayer? player = _player;
            if (player is null)
            {
                return;
            }
            ApplySuperResolution(player);
        });
    }

    private void ApplySuperResolution(NativePlayer player)
    {
        player.SetSuperResolution(_superResolutionMode, _superResolutionScale);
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
        MfLog.Write($"native-presenter: super resolution · {modeText} · scale {scaleText}");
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
        _commands.Add(() =>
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
        _commands.Add(() =>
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
        _commands.Add(() =>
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
        _commands.Add(() =>
        {
            if (generation != Volatile.Read(ref _generation))
            {
                return;
            }
            _player?.Resize(width, height, scaleX, scaleY);
            UpdateSnapshot();
        });
    }

    public void Stop()
    {
        Interlocked.Increment(ref _generation);
        _opening = false;
        _openPosted = false;
        _opened = false;
        _paused = true;
        _pendingPath = string.Empty;
        _pendingSeekSeconds = 0.0;
        // If the worker is currently blocked in avio_open2/av_read_frame, let
        // FFmpeg's interrupt callback abort it before the queued Stop runs.
        _player?.Cancel();
        _commands.Add(() =>
        {
            _ready = false;
            _player?.Stop();
            _preloaded?.Dispose();
            _preloaded = null;
            _preloadedPath = string.Empty;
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
        _commands.Add(() => { });
        _commands.CompleteAdding();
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
        _commands.Add(() => WorkerOpen(generation, request));
    }

    private void WorkerLoop()
    {
        try
        {
            while (!_stopping)
            {
                if (_commands.TryTake(out Action? command, 5))
                {
                    try
                    {
                        command();
                    }
                    catch (Exception ex)
                    {
                        ReportWorkerError(ex);
                    }
                    continue;
                }
                if (_ready && !_paused && _player is { } player)
                {
                    try
                    {
                        player.Render();
                        UpdateSnapshot();
                        _frameCount++;
                        if (_frameCount % 120 == 0)
                        {
                            MfLog.Write($"native-presenter: tick {_frameCount} · pos {_snapshotPosition:F2}s · frame {_snapshotHasFrame}");
                        }
                        if (!_firstFrameNotified && _snapshotHasFrame)
                        {
                            NotifyFirstFrame();
                        }
                        if (!_endNotified && _snapshotHasFrame && _snapshotDuration > 0.1
                            && _snapshotPosition >= _snapshotDuration - 0.15)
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
        }
    }

    private void WorkerPreload(long generation, string path, uint width, uint height, float scaleX, float scaleY)
    {
        if (generation != Volatile.Read(ref _generation) || _stopping)
        {
            return;
        }
        if (path == _preloadedPath && _preloaded?.HasFrame == true)
        {
            return;
        }
        try
        {
            _preloaded?.Dispose();
            _preloaded = null;
            _preloadedPath = string.Empty;
            var player = new NativePlayer();
            player.SetVolume(_volume * 100.0);
            ApplySuperResolution(player);
            player.Open(path, width, height, scaleX, scaleY);
            player.SetPaused(true);
            player.Seek(0.0);
            _preloaded = player;
            _preloadedPath = path;
            _preloadedWidth = width;
            _preloadedHeight = height;
            _preloadedScaleX = scaleX;
            _preloadedScaleY = scaleY;
            MfLog.Write($"native-presenter: preloaded {DescribeUrl(path)} · frame={player.HasFrame}");
        }
        catch (Exception ex)
        {
            _preloaded?.Dispose();
            _preloaded = null;
            _preloadedPath = string.Empty;
            MfLog.Write("native-presenter: preload 失败 · " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private void WorkerOpen(long generation, OpenRequest request)
    {
        if (generation != Volatile.Read(ref _generation) || _stopping)
        {
            return;
        }
        try
        {
            _ready = false;
            _opening = true;
            _opened = false;
            _firstFrameNotified = false;
            _endNotified = false;
            if (_preloaded is not null
                && _preloadedPath == request.Path
                && _preloadedWidth == request.Width
                && _preloadedHeight == request.Height
                && _preloadedScaleX == request.ScaleX
                && _preloadedScaleY == request.ScaleY)
            {
                _player?.Stop();
                _player?.Dispose();
                _player = _preloaded;
                _preloaded = null;
                _preloadedPath = string.Empty;
                _player.SetVolume(request.Volume * 100.0);
                if (request.StartSeconds > 0.0)
                {
                    _player.Seek(request.StartSeconds);
                }
                _player.SetPaused(request.Paused);
                UpdateSnapshot();
                ApplyPendingContentRect();
                _paused = request.Paused;
                _ready = true;
                IntPtr adoptedSwapChain = _player.GetSwapChain();
                MfLog.Write("native-presenter: adopt preloaded");
                _ui?.TryEnqueue(() => FinishOpen(generation, request, adoptedSwapChain));
                return;
            }
            if (_preloaded is not null)
            {
                _preloaded.Dispose();
                _preloaded = null;
                _preloadedPath = string.Empty;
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
            ApplySuperResolution(_player);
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

            IntPtr swapChain = _player.GetSwapChain();
            MfLog.Write("native-presenter: player open ok");
            _ui?.TryEnqueue(() => FinishOpen(generation, request, swapChain));
        }
        catch (Exception ex)
        {
            _ui?.TryEnqueue(() => FailOpen(generation, ex));
        }
    }

    private void FinishOpen(long generation, OpenRequest request, IntPtr swapChain)
    {
        if (generation != Volatile.Read(ref _generation))
        {
            Marshal.Release(swapChain);
            return;
        }
        try
        {
            MfLog.Write($"native-presenter: swap chain 0x{swapChain.ToInt64():X}");
            AttachToPanel(swapChain);
            if (_width != request.Width || _height != request.Height)
            {
                Resize(_width, _height, _scaleX, _scaleY);
            }
            _opened = true;
            _opening = false;
            MfLog.Write("native-presenter: attached to SwapChainPanel");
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
        if (generation != Volatile.Read(ref _generation) || _firstFrameNotified)
        {
            return;
        }
        _firstFrameNotified = true;
        MfLog.Write("native-presenter: first frame");
        Rendered?.Invoke();
        FirstFrame?.Invoke();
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
        _ui?.TryEnqueue(() => Failed?.Invoke("native-player: " + message));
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
        return uri.GetLeftPart(UriPartial.Path);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetSwapChainFn(IntPtr thisPtr, IntPtr swapChain);
}
#endif
