using System.Net.Http;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinDouYin.Contracts;
using WinDouYin.Memory;
#if !HAS_UNO
using Microsoft.UI.Dispatching;
using System.Text;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
#endif

namespace WinDouYin.Controls;

/// <summary>
/// 聊天里的表情包：动画 WebP 自己逐帧播。
/// XAML 的 Image/BitmapImage 只自动播 GIF 那一套——消息里 141 帧的动画表情实测纹丝不动，
/// 所以这里先照旧挂 BitmapImage 当首帧兜底，再走系统 WIC（BitmapDecoder）把每帧解成
/// SoftwareBitmapSource，按文件里 ANMF 记的每帧时长轮播；静态图、取不到帧或 Uno 档都保持 BitmapImage。
/// 一帧一解不缓存解码结果：240×240 的一百多帧全摊开会吃掉几十 MB，留在当前帧就够。
/// </summary>
public sealed partial class AnimatedSticker : Grid
{
    public static readonly DependencyProperty UrlProperty = DependencyProperty.Register(
        nameof(Url),
        typeof(string),
        typeof(AnimatedSticker),
        new PropertyMetadata(string.Empty, static (d, e) => ((AnimatedSticker)d).Apply(e.NewValue as string ?? string.Empty)));

    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private string _url = string.Empty;
    private string _playingUrl = string.Empty;
    private bool _loaded;

    // 祖先整条链一起 Collapsed 时不升 Unloaded：消息面板收起走 SplitView 的 Visibility，只认
    // Loaded/Unloaded 的话，面板关着时那十几行里的贴纸还在逐帧解码。WinUI 3 的 UIElement 上既没有
    // IsVisible 也没有 IsVisibleChanged（那是 UWP 的成员，2.3.9 元数据里查不到），所以这笔账自己记：
    // 面板置闸，在册的贴纸各自应闸。枚类只被消息面板用，全局一枚闸够用。
    private static bool _suspended;
    private static event Action? GateChanged;

#if !HAS_UNO
    private DispatcherQueueTimer? _timer;
    private BitmapDecoder? _decoder;
    private IReadOnlyList<int>? _durations;
    private int _index;
    private int _version;
    private bool _ticking;

    private const int DefaultFrameMs = 80;
#endif

    public AnimatedSticker()
    {
        Children.Add(_image);
        Loaded += (_, _) =>
        {
            _loaded = true;
            GateChanged += OnGateChanged;
            StartPlayerIfReady();
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            GateChanged -= OnGateChanged;
            StopPlayer();
        };
    }

    /// <summary>宿主面板收起时叫停全部在册贴纸。</summary>
    public static void SetSuspended(bool suspended)
    {
        if (_suspended == suspended)
        {
            return;
        }

        _suspended = suspended;
        GateChanged?.Invoke();
    }

    private void OnGateChanged()
    {
        if (_suspended)
        {
            StopPlayer();
        }
        else
        {
            StartPlayerIfReady();
        }
    }

    /// <summary>表情图址（消息正文里的 url）；空串不显示。</summary>
    public string Url
    {
        get => (string)GetValue(UrlProperty);
        set => SetValue(UrlProperty, value);
    }

    private void Apply(string url)
    {
        StopPlayer();
        _url = Normalize(url);
        _image.Source = null;
        if (_url.Length == 0)
        {
            return;
        }

        try
        {
            // 静态图直接靠它；动画 WebP 也先出这帧当占位，WIC 那边解好再接手
            _image.Source = new BitmapImage(new Uri(_url));
        }
        catch (UriFormatException)
        {
            return;
        }

        StartPlayerIfReady();
    }

    private void StartPlayerIfReady()
    {
        if (!(_loaded && !_suspended && _url.Length > 0) || _playingUrl == _url)
        {
            return;   // 不在树上、闸拉着、没图址都不播；同一张图不解两遍
        }

        _playingUrl = _url;
        _ = PlayAsync(_url);
    }

    private void StopPlayer()
    {
        _playingUrl = string.Empty;
#if !HAS_UNO
        _version++;
        if (_timer is not null)
        {
            _timer.Stop();
            _timer.Tick -= OnTick;
            _timer = null;
        }

        _decoder = null;
        _durations = null;
        _index = 0;
        _ticking = false;
#endif
    }

    private async Task PlayAsync(string url)
    {
#if !HAS_UNO
        int version = ++_version;
        try
        {
            byte[] bytes = await DownloadAsync(url);
            if (version != _version)
            {
                return;
            }

            (BitmapDecoder decoder, IReadOnlyList<int> durations) = await OpenAsync(bytes);
            if (version != _version)
            {
                return;
            }

            if (decoder.FrameCount <= 1)
            {
                return;   // 静态图：BitmapImage 已经挂着了
            }

            _decoder = decoder;
            _durations = durations;
            _index = 0;
            await ShowAsync(0);
            if (version != _version)
            {
                return;
            }

            _timer = DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(DelayOf(0));
            _timer.IsRepeating = true;
            _timer.Tick += OnTick;
            _timer.Start();
        }
        catch
        {
            // 播不了就停在首帧，不往界面弹错
            _decoder = null;
        }
#else
        _ = url;
        await Task.CompletedTask;
#endif
    }

    private static string Normalize(string url)
    {
        if (url.Length == 0)
        {
            return string.Empty;
        }

        return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "https://" + url[7..] : url;
    }

#if !HAS_UNO
    private async void OnTick(DispatcherQueueTimer sender, object args)
    {
        if (_decoder is null || _ticking)
        {
            return;
        }

        _ticking = true;
        try
        {
            int next = (_index + 1) % (int)_decoder.FrameCount;
            await ShowAsync(next);
            _index = next;
            sender.Interval = TimeSpan.FromMilliseconds(DelayOf(next));
        }
        catch
        {
            // 单帧解失败就让它继续走下一拍
        }
        finally
        {
            _ticking = false;
        }
    }

    private async Task ShowAsync(int index)
    {
        BitmapFrame frame = await _decoder!.GetFrameAsync((uint)index);
        using SoftwareBitmap bitmap = await frame.GetSoftwareBitmapAsync();
        var source = new SoftwareBitmapSource();
        await source.SetBitmapAsync(bitmap);
        _image.Source = source;
    }

    private int DelayOf(int index)
    {
        if (_durations is { Count: > 0 } durations && index < durations.Count)
        {
            return Math.Clamp(durations[index], 20, 1000);
        }

        return DefaultFrameMs;
    }

    private static async Task<(BitmapDecoder Decoder, IReadOnlyList<int> Durations)> OpenAsync(byte[] bytes)
    {
        var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }

        stream.Seek(0);
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
        // ANMF 那一趟是对整只 webp 的字节扫描（一枚贴纸几百 KB 到几 MB），纯 CPU；
        // 这一发是在 UI 线程上 await 回来的，不另起线程就等于压在贴纸进场那一拍。
        List<int> durations = await Task.Run(() => ReadDurations(bytes));
        return (decoder, durations);
    }

    /// <summary>从 RIFF 容器里捡每个 ANMF 帧的时长（毫秒，payload 偏移 12 处的 3 字节）。
    /// WIC 那条路只给帧不给时长，所以时长得自己读；读不出条数就退回固定 80ms。</summary>
    private static List<int> ReadDurations(byte[] bytes)
    {
        var durations = new List<int>();
        int offset = 12;   // RIFF(4) + size(4) + WEBP(4)
        while (offset + 8 <= bytes.Length)
        {
            string fourcc = Encoding.ASCII.GetString(bytes, offset, 4);
            int size = BitConverter.ToInt32(bytes, offset + 4);
            if (size < 0 || offset + 8 + size > bytes.Length)
            {
                break;
            }

            if (fourcc == "ANMF" && size >= 16)
            {
                int payload = offset + 8;
                durations.Add(bytes[payload + 12] | (bytes[payload + 13] << 8) | (bytes[payload + 14] << 16));
            }

            offset += 8 + size + (size & 1);
        }

        return durations;
    }

    // ===== 下载：同一张图反复进出会话不重下；只留字节，不留解码帧 =====

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, byte[]> Cache = new(StringComparer.Ordinal);
    private static readonly Queue<string> CacheOrder = new();
    private static long _cacheBytes;
    private const long CacheBudget = 24L * 1024 * 1024;
    private const int MaxEntryBytes = 6 * 1024 * 1024;

    /// <summary>地板：压力大时也只退到这个量，免得同一条消息里的表情反复重下。</summary>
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

    private static async Task<byte[]> DownloadAsync(string url)
    {
        lock (CacheGate)
        {
            if (Cache.TryGetValue(url, out byte[]? cached))
            {
                return cached;
            }
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        Douyin.Feed.ApplyMediaHeaders(request);
        using HttpResponseMessage response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        byte[] bytes = await response.Content.ReadAsByteArrayAsync();
        if (bytes.Length > MaxEntryBytes)
        {
            return bytes;
        }

        long released = 0;
        bool added = false;

        lock (CacheGate)
        {
            while (_cacheBytes + bytes.Length > CacheBudget && CacheOrder.Count > 0)
            {
                string oldest = CacheOrder.Dequeue();
                if (Cache.Remove(oldest, out byte[]? removed))
                {
                    _cacheBytes -= removed.Length;
                    released += removed.Length;
                }
            }

            if (!Cache.ContainsKey(url))
            {
                Cache[url] = bytes;
                CacheOrder.Enqueue(url);
                _cacheBytes += bytes.Length;
                added = true;
            }
        }

        if (added)
        {
            MemoryGovernor.Charge(MemoryZone.Encoded, bytes.Length);
        }

        if (released > 0)
        {
            MemoryGovernor.Release(MemoryZone.Encoded, released);
        }

        return bytes;
    }
#endif
}
