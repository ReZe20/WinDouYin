using System.Net.Http;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using SkiaSharp.Views.Windows;
using WinDouYin.Contracts;
using WinDouYin.Memory;

namespace WinDouYin.Controls;

/// <summary>
/// 动图播放器：GIF / 动画 WebP 统一交给 SkiaSharp 的 SKCodec 流式解码，
/// 每个实例只保留一枚当前帧 SKBitmap，SKXamlCanvas 直接绘制。
/// 不再使用 WIC 的 BitmapFrame/SoftwareBitmap 逐帧路径——那条路会在划动时
/// 产生大量 WinRT RCW，GC 压力远高于这里的原生 Skia 帧。
/// </summary>
public sealed partial class AnimatedSticker : Grid
{
    public static readonly DependencyProperty UrlProperty = DependencyProperty.Register(
        nameof(Url),
        typeof(string),
        typeof(AnimatedSticker),
        new PropertyMetadata(string.Empty, static (d, e) =>
            ((AnimatedSticker)d).Apply(e.NewValue as string ?? string.Empty)));

    /// <summary>
    /// 解码尺寸上限：只保留当前帧，但源图动辄几百像素，按面板 58/96、
    /// 聊天 320 这一档解码就够，省下每帧的缩放和内存。0/负数按 320 处理。
    /// </summary>
    public static readonly DependencyProperty DecodePixelSizeProperty = DependencyProperty.Register(
        nameof(DecodePixelSize),
        typeof(int),
        typeof(AnimatedSticker),
        new PropertyMetadata(320));

    /// <summary>"messages" / "comments"：面板收起时只停自己那一组。</summary>
    public static readonly DependencyProperty HostKeyProperty = DependencyProperty.Register(
        nameof(HostKey),
        typeof(string),
        typeof(AnimatedSticker),
        new PropertyMetadata(string.Empty));

    private static readonly HashSet<string> SuspendedHosts = new(StringComparer.Ordinal);
    private static event Action? GateChanged;

    private static readonly List<AnimatedSticker> Active = [];
    private static DispatcherQueueTimer? _timer;

    private SKData? _data;
    private SKCodec? _codec;
    private SKBitmap? _frame;
    private SKCodecFrameInfo[]? _frameInfo;
    private int _frameIndex;
    private long _nextTickMs;
    private int _loadToken;
    private CancellationTokenSource? _download;

    private string _url = string.Empty;
    private string _playingUrl = string.Empty;
    private bool _loaded;

    /// <summary>
    /// Skia 下载/开图失败时的首帧兜底。聊天表情很多是动画 WebP，走 SKCodec 才能播；
    /// 但网络或解码任一步失败时不能让整格变成空白——WinUI 的 BitmapImage 还能先出一帧，
    /// 这也是从旧实现保留下来的行为。Skia 首帧画出来后由画布盖住它。
    /// </summary>
    private readonly Image _fallback = new()
    {
        Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform,
        IsHitTestVisible = false,
    };

    private readonly SKXamlCanvas _canvas = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
        IsHitTestVisible = false,
    };

    public AnimatedSticker()
    {
        // 兜底在下、Skia 画布在上：画布还没出帧时是透明的，用户先看到 BitmapImage 首帧。
        Children.Add(_fallback);
        Children.Add(_canvas);
        _canvas.PaintSurface += OnPaintSurface;
        SizeChanged += (_, _) => Invalidate();
        Loaded += (_, _) =>
        {
            // ItemsRepeater 回收/重挂时 Loaded 可能重复抬；不挡住就会把
            // GateChanged 订阅两次，Unloaded 只退一次，静态事件永远攥着这枚控件。
            if (_loaded)
            {
                return;
            }

            _loaded = true;
            GateChanged += OnGateChanged;
            Invalidate();
            StartPlayerIfReady();
        };
        Unloaded += (_, _) =>
        {
            if (!_loaded)
            {
                return;
            }

            _loaded = false;
            GateChanged -= OnGateChanged;
            StopPlayer();
            _fallback.Source = null;
        };
    }

    public string Url
    {
        get => (string)GetValue(UrlProperty);
        set => SetValue(UrlProperty, value);
    }

    public int DecodePixelSize
    {
        get => (int)GetValue(DecodePixelSizeProperty);
        set => SetValue(DecodePixelSizeProperty, value);
    }

    public string HostKey
    {
        get => (string)GetValue(HostKeyProperty);
        set => SetValue(HostKeyProperty, value);
    }

    private bool IsSuspended => HostKey.Length > 0 && SuspendedHosts.Contains(HostKey);

    /// <summary>兼容旧的全局闸门；默认宿主是 messages。</summary>
    public static void SetSuspended(bool suspended)
        => SetHostSuspended("messages", suspended);

    public static void SetHostSuspended(string host, bool suspended)
    {
        if (host.Length == 0)
        {
            return;
        }

        bool changed = suspended ? SuspendedHosts.Add(host) : SuspendedHosts.Remove(host);
        if (changed)
        {
            GateChanged?.Invoke();
        }
    }

    private void OnGateChanged()
    {
        if (IsSuspended)
        {
            StopPlayer();
        }
        else
        {
            StartPlayerIfReady();
        }
    }

    private void Apply(string url)
    {
        StopPlayer();
        _url = Normalize(url);
        _fallback.Source = null;
        _fallback.Visibility = Visibility.Collapsed;

        if (_url.Length == 0)
        {
            return;
        }

        StartPlayerIfReady();
    }

    private void StartPlayerIfReady()
    {
        if (!(_loaded && !IsSuspended && _url.Length > 0) || _playingUrl == _url)
        {
            return;
        }

        _playingUrl = _url;
        int token = ++_loadToken;
        _ = PlayAsync(_url, token);
    }

    private void StopPlayer()
    {
        _playingUrl = string.Empty;
        _loadToken++;
        _download?.Cancel();
        Unregister(this);
        _codec?.Dispose();
        _codec = null;
        _data?.Dispose();
        _data = null;
        _frame?.Dispose();
        _frame = null;
        _frameInfo = null;
        _frameIndex = 0;
        _nextTickMs = 0;
        if (_fallback.Source is not null)
        {
            // Skia 收手时把首帧兜底放回来；Unloaded 时反正不可见，Suspended 时则能继续看到静态图。
            _fallback.Visibility = Visibility.Visible;
        }

        if (_loaded)
        {
            Invalidate();
        }
    }

    /// <summary>
    /// 只在 Skia 下载/开图失败时补一张首帧，不再和正常播放并行抢同一地址。
    /// 主线程上只挂 UriSource；BitmapImage 自己会按需取首帧。
    /// </summary>
    private void ApplyFallback(string url)
    {
        _fallback.Source = null;
        _fallback.Visibility = Visibility.Visible;
        if (url.Length == 0)
        {
            return;
        }

        try
        {
            var image = new BitmapImage { DecodePixelWidth = DecodePixelSize > 0 ? DecodePixelSize : 160 };
            image.UriSource = new Uri(url);
            _fallback.Source = image;
        }
        catch (UriFormatException)
        {
            // 地址不合法就保持空白，后面的 Skia 路径也会自然失败并收手。
        }
    }

    private void Invalidate() => _canvas.Invalidate();

    private async Task PlayAsync(string url, int token)
    {
        using var download = new CancellationTokenSource();
        _download = download;
        try
        {
            byte[] bytes = await DownloadAsync(url, download.Token);
            if (token != _loadToken)
            {
                return;
            }

            SKData? data = null;
            SKCodec? codec = null;
            try
            {
                // 开图（读全文件 + 建帧索引）放后台，避免 ItemsRepeater 实化时卡 UI。
                (data, codec) = await Task.Run(() =>
                {
                    SKData d = SKData.CreateCopy(bytes);
                    try
                    {
                        return (d, SKCodec.Create(d));
                    }
                    catch
                    {
                        d.Dispose();
                        throw;
                    }
                });
            }
            catch
            {
                data?.Dispose();
                if (token != _loadToken) return;
                ApplyFallback(url);
                StopPlayer();
                return;
            }

            if (token != _loadToken || !_loaded)
            {
                codec?.Dispose();
                data?.Dispose();
                return;
            }

            if (codec is null)
            {
                data?.Dispose();
                ApplyFallback(url);
                StopPlayer();
                return;
            }

            _data = data;
            _codec = codec;
            _frameInfo = codec.FrameInfo;
            _frameIndex = 0;

            // 和旧 WIC 实现一样按显示尺寸解码：SKCodec 的 GetScaledDimensions
            // 对 GIF/动画 WebP 都返回可用的缩放档，帧矩形由 Skia 自己换算。
            SKSizeI decodeSize = codec.Info.Size;
            int maxSide = Math.Max(decodeSize.Width, decodeSize.Height);
            int desired = DecodePixelSize > 0 ? DecodePixelSize : 320;
            if (maxSide > desired)
            {
                SKSizeI scaled = codec.GetScaledDimensions(desired / (float)maxSide);
                if (scaled.Width > 0 && scaled.Height > 0)
                {
                    decodeSize = scaled;
                }
            }

            _frame = new SKBitmap(new SKImageInfo(
                decodeSize.Width, decodeSize.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
            // 首帧之前先铺透明：GIF 的帧矩形常常小于整张画布，未覆盖的区域
            // 如果留着 SKBitmap 的未初始化内存，就会看到黑块/花纹。
            _frame.Erase(SKColors.Transparent);
            DecodeFrame();
            _fallback.Visibility = Visibility.Collapsed;   // Skia 已出帧，别再让两层图同时合成
            Invalidate();

            if (codec.FrameCount > 1)
            {
                Register(this);
                _nextTickMs = Environment.TickCount64 + DurationOf(0);
            }
        }
        catch (Exception ex)
        {
            if (token != _loadToken) return;
            App.Log("动图加载失败 · " + ex.GetType().Name + " · " + ex.Message);
            ApplyFallback(url);
            StopPlayer();
        }
        finally
        {
            if (ReferenceEquals(_download, download)) _download = null;
        }
    }

    private int DurationOf(int index)
    {
        if (_frameInfo is { Length: > 0 } info && index < info.Length)
        {
            return Math.Clamp(info[index].Duration, 16, 1000);
        }

        return 80;
    }

    private void DecodeFrame()
    {
        if (_codec is null || _frame is null)
        {
            return;
        }

        var options = new SKCodecOptions
        {
            FrameIndex = _frameIndex,
            // GIF 的帧间合成依赖前一帧；WebP 走同一套选项时 Skia 会自行处理。
            PriorFrame = _frameIndex == 0
                ? (_codec.FrameCount > 1 ? _codec.FrameCount - 1 : -1)
                : _frameIndex - 1,
        };
        SKCodecResult result = _codec.GetPixels(_frame.Info, _frame.GetPixels(), options);
        if (result != SKCodecResult.Success && options.PriorFrame >= 0)
        {
            // 个别动图不接受“第一帧的前一帧是最后一帧”这种环绕写法；
            // 退回无前帧（Skia 会从 0 解到目标帧），至少不会停在空白/黑块。
            options.PriorFrame = -1;
            _codec.GetPixels(_frame.Info, _frame.GetPixels(), options);
        }
    }

    private void Tick(long now)
    {
        if (_codec is null || _frame is null || _codec.FrameCount <= 1 || now < _nextTickMs)
        {
            return;
        }

        _frameIndex = (_frameIndex + 1) % _codec.FrameCount;
        // 按绝对时间轴推进，而不是“现在 + 帧时长”：18/33/40ms 这类
        // 非 16ms 整数倍的帧间隔才不会每帧都多等一个 tick，越播越慢。
        _nextTickMs += DurationOf(_frameIndex);
        if (_nextTickMs < now - 1000)
        {
            // 面板挂起/系统休眠后不要一口气追几分钟的帧。
            _nextTickMs = now + DurationOf(_frameIndex);
        }
        DecodeFrame();
        Invalidate();
    }

    private void OnPaintSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        SKCanvas canvas = e.Surface.Canvas;
        canvas.Clear();
        if (_frame is null || _frame.Width <= 0 || _frame.Height <= 0)
        {
            return;
        }

        SKRect dest = new(0, 0, e.Info.Width, e.Info.Height);
        float scale = Math.Min(dest.Width / _frame.Width, dest.Height / _frame.Height);
        float width = _frame.Width * scale;
        float height = _frame.Height * scale;
        SKRect dst = new(
            (dest.Width - width) / 2,
            (dest.Height - height) / 2,
            (dest.Width + width) / 2,
            (dest.Height + height) / 2);
        SKRect src = new(0, 0, _frame.Width, _frame.Height);
#if HAS_UNO
        // Uno.Sdk 隐式带的 SkiaSharp 3.119 没有带 SKSamplingOptions 的 DrawBitmap 重载；
        // 退回双矩形版（不做采样选项），Windows 档仍走 4.x 的采样重载。
        canvas.DrawBitmap(_frame, src, dst);
#else
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        canvas.DrawBitmap(_frame, src, dst, sampling);
#endif
    }

    private static void Register(AnimatedSticker view)
    {
        if (!Active.Contains(view))
        {
            Active.Add(view);
        }

        if (_timer is not null)
        {
            return;
        }

        DispatcherQueue? queue = DispatcherQueue.GetForCurrentThread();
        if (queue is null)
        {
            return;
        }

        _timer = queue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(16);
        _timer.IsRepeating = true;
        _timer.Tick += OnTimerTick;
        _timer.Start();
    }

    private static void Unregister(AnimatedSticker view)
    {
        Active.Remove(view);
        if (Active.Count == 0 && _timer is not null)
        {
            _timer.Stop();
            _timer.Tick -= OnTimerTick;
            _timer = null;
        }
    }

    private static void OnTimerTick(DispatcherQueueTimer sender, object args)
    {
        long now = Environment.TickCount64;
        for (int i = Active.Count - 1; i >= 0; i--)
        {
            Active[i].Tick(now);
        }
    }

    private static string Normalize(string url)
    {
        if (url.Length == 0)
        {
            return string.Empty;
        }

        return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            ? "https://" + url[7..]
            : url;
    }

    // ===== 下载：同一张图反复进出会话不重下；只留字节，不留解码帧 =====

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, byte[]> Cache = new(StringComparer.Ordinal);
    private static readonly Queue<string> CacheOrder = new();
    private static long _cacheBytes;
    private const long CacheBudget = 24L * 1024 * 1024;
    private const int MaxEntryBytes = 6 * 1024 * 1024;
    private const long FloorBytes = 4L * 1024 * 1024;

    /// <summary>Order=20：编码字节，重建要重新下载，但比块缓存便宜，也不影响播放。</summary>
    public static IMemoryReclaimer Reclaimer { get; } = new DelegateReclaimer(
        name: "动图",
        zone: MemoryZone.Encoded,
        order: 20,
        floorBytes: FloorBytes,
        reclaimable: () => Math.Max(0, Interlocked.Read(ref _cacheBytes) - FloorBytes),
        reclaim: Trim);

    private static long Trim(long targetBytes)
    {
        long released = 0;
        lock (CacheGate)
        {
            while (released < targetBytes && _cacheBytes > FloorBytes && CacheOrder.Count > 0)
            {
                string oldest = CacheOrder.Dequeue();
                if (Cache.Remove(oldest, out byte[]? removed))
                {
                    _cacheBytes -= removed.Length;
                    released += removed.Length;
                }
            }
        }

        if (released > 0)
        {
            MemoryGovernor.Release(MemoryZone.Encoded, released);
        }

        return released;
    }

    private static async Task<byte[]> DownloadAsync(string url, CancellationToken cancellation)
    {
        string cacheKey = CacheKeyOf(url);
        lock (CacheGate)
        {
            if (Cache.TryGetValue(cacheKey, out byte[]? cached))
            {
                return cached;
            }
        }

        byte[] bytes;
        byte[]? viaPlugin = await WinDouYin.Service.ResourceFetcher.TryGetBytesAsync(
            WinDouYin.Contracts.ResourceKind.Sticker, url, cancellation).ConfigureAwait(false);
        if (viaPlugin is not null)
        {
            bytes = viaPlugin;
        }
        else
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            Douyin.Feed.ApplyMediaHeaders(request);
            using HttpResponseMessage response = await Http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            bytes = await response.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false);
        }
        cancellation.ThrowIfCancellationRequested();
        if (bytes.Length > MaxEntryBytes)
        {
            return bytes;
        }

        long released = 0;
        lock (CacheGate)
        {
            if (Cache.TryGetValue(cacheKey, out byte[]? existing)) return existing;
            while (_cacheBytes + bytes.Length > CacheBudget && CacheOrder.Count > 0)
            {
                string oldest = CacheOrder.Dequeue();
                if (Cache.Remove(oldest, out byte[]? removed))
                {
                    _cacheBytes -= removed.Length;
                    released += removed.Length;
                }
            }

            Cache[cacheKey] = bytes;
            CacheOrder.Enqueue(cacheKey);
            _cacheBytes += bytes.Length;
        }

        MemoryGovernor.Charge(MemoryZone.Encoded, bytes.Length);
        if (released > 0)
        {
            MemoryGovernor.Release(MemoryZone.Encoded, released);
        }

        return bytes;
    }

    private static string CacheKeyOf(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return url;
        }

        string path = uri.AbsolutePath.TrimStart('/');
        return path.StartsWith("obj/", StringComparison.Ordinal) ? path[4..] : path;
    }
}
