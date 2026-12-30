using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using Windows.Graphics.Imaging;
using Windows.Security.Cryptography;
using Windows.Storage.Streams;
using WinDouYin.Contracts;
using WinDouYin.Memory;

namespace WinDouYin.Controls;

/// <summary>
/// 模糊封面铺底：拉封面图 → 缩到 128 宽 → 三趟盒式模糊（近似高斯）→ SoftwareBitmapSource。
/// 同一条取图+解码管线也服务作者头像（<see cref="LoadAvatarAsync"/>，缩到 96 宽、不模糊）
/// 与列表缩略图（<see cref="LoadThumbAsync"/>，320 宽、不模糊）。
/// WinUI 3 没有内置模糊特效（Microsoft.WinUI.xml 里既没有 BlurEffect 也没有 CompositionEffectBrush），
/// Win2D 又不在依赖里，所以走这套 CPU 方案：128 宽的图铺满上千像素的舞台，本身就是重糊，盒式模糊只是再抹掉残余细节。
/// </summary>
internal static class BlurCover
{
    private const int TargetWidth = 128;
    private const int AvatarWidth = 96;
    private const int ThumbWidth = 320;
    private const int BlurRadius = 6;
    private const int MaxEntries = 48;

    /// <summary>字节上限。封面/头像都很小（128 宽约 110KB），条目数才是真正的约束，字节只防意外。</summary>
    private const long MaxBytes = 12L * 1024 * 1024;

    /// <summary>地板：压力再大也留着最近几十张，否则往回切一次要重新下载 + 模糊一遍。</summary>
    private const long FloorBytes = 4L * 1024 * 1024;

    private static readonly HttpClient Http = new();

    /// <summary>
    /// 缓存按 ImageSource 存，不按 SoftwareBitmapSource：Windows 档产的是 SoftwareBitmapSource，
    /// Skia 档没有 WIC、只能交给框架的图片管线（BitmapImage），两头都要能进同一本账。
    /// 取到的一侧只管往 Image.Source / ImageBrush.ImageSource 上盖，没人再要回具体类型。
    ///
    /// 淘汰从 FIFO 改成"命中即刷新"的 LRU：纯 FIFO 下滚一遍列表就把整批换掉，
    /// 回头看第二条时封面全是冷的——这正是 Linux 用 active/inactive 双链要避免的扫描污染。
    /// </summary>
    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, ImageSource> Cache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, int> Sizes = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, LinkedListNode<string>> Nodes = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> Order = new();

    private static long _bytes;

    /// <summary>
    /// Order=30：比解码位图贵（要重新下载），比块缓存便宜（不影响播放）。
    /// UI 亲和：ImageSource 的关闭只能在 UI 线程做。
    /// </summary>
    public static IMemoryReclaimer Reclaimer { get; } = new DelegateReclaimer(
        name: "封面",
        zone: MemoryZone.Image,
        order: 30,
        floorBytes: FloorBytes,
        reclaimable: () => Math.Max(0, Interlocked.Read(ref _bytes) - FloorBytes),
        reclaim: Trim,
        requiresUiThread: true);

    /// <summary>模糊铺底封面。必须在 UI 线程调用；拿不到返回 null，铺底退化成黑。</summary>
    public static Task<ImageSource?> LoadAsync(string url) => LoadCoreAsync(url, TargetWidth, blur: true);

    /// <summary>
    /// 作者/账号头像：Windows 档只缩小、不模糊。同样必须从 UI 线程调用。
    /// 头像原图字节落一份本地缓存（<c>%LOCALAPPDATA%\WinDouYin\avatars</c>）：盘上有当前这张就直接解码上屏，
    /// 不再每次开程序都去 CDN 拉一趟；<paramref name="cacheKey"/> 传账号 uid 这类稳定键时，
    /// 头像换过（签名 URL 的路径变了）而新图没拉下来，还能退回这枚账号的上一张，不留占位字形。
    /// </summary>
    public static Task<ImageSource?> LoadAvatarAsync(string url, string cacheKey = "") =>
        LoadAvatarCoreAsync(url, cacheKey);

    /// <summary>
    /// 列表缩略图（AI 回答里的视频卡）：320 宽、不模糊。与铺底封面同一个 URL 时不能共用缓存条目，
    /// 否则缩略图会拿到那张 128 宽的糊图——缓存键带宽度与模糊档。
    /// </summary>
    public static Task<ImageSource?> LoadThumbAsync(string url) => LoadCoreAsync(url, ThumbWidth, blur: false);

    private static async Task<ImageSource?> LoadCoreAsync(string url, int width, bool blur)
    {
        if (url.Length == 0)
        {
            return null;
        }

        string key = KeyOf(url, width, blur);
        lock (CacheGate)
        {
            if (Cache.TryGetValue(key, out ImageSource? cached))
            {
                TouchLocked(key);
                return cached;
            }
        }

#if HAS_UNO
        // Skia 档没有 WIC：BitmapDecoder.CreateAsync 与 SoftwareBitmapSource.SetBitmapAsync 都是当场抛的桩。
        // 这条链的产物本来就只是"往画布上盖一张图"，所以直接把地址交给框架自己的图片管线；
        // 代价是这一档不缩到 128/96、也不做盒式模糊（表现：铺底不糊、头像按原图排），取不到图照样是 null。
        _ = width;
        _ = blur;
        var quick = new BitmapImage(new Uri(url));
        Remember(key, quick, 0);
        return quick;
#else
        try
        {
            SoftwareBitmap? bitmap = await Task.Run(() => FetchAndDecodeAsync(url, width, blur));
            if (bitmap is null)
            {
                App.Log($"取图失败 · {width}px · {HostOf(url)} · 解码返回 null");
                return null;
            }

            return await PublishAsync(key, bitmap);
        }
        catch (Exception ex)
        {
            // 封面拿不到不影响播放；只记域名与失败原因（签名 URL 不整条落盘）
            App.Log($"取图失败 · {width}px · {HostOf(url)} · {ex.GetType().Name}: {ex.Message}");
            return null;
        }
#endif
    }

    private static async Task<ImageSource?> LoadAvatarCoreAsync(string url, string cacheKey)
    {
        if (url.Length == 0)
        {
            return null;
        }

        string key = KeyOf(url, AvatarWidth, blur: false);
        lock (CacheGate)
        {
            if (Cache.TryGetValue(key, out ImageSource? cached))
            {
                TouchLocked(key);
                return cached;
            }
        }

#if HAS_UNO
        var quick = new BitmapImage(new Uri(url));
        Remember(key, quick, 0);
        return quick;
#else
        string stable = StablePathOf(url);
        string diskKey = cacheKey.Length > 0 ? cacheKey : stable;
        CachedAvatar? onDisk = ReadAvatarCache(diskKey);
        if (onDisk is not null && string.Equals(onDisk.Path, stable, StringComparison.Ordinal))
        {
            // 盘上就是当前这张：直接解码，不走网络
            SoftwareBitmap? cachedBitmap = await Task.Run(() => DecodeBytesAsync(onDisk.Bytes, AvatarWidth, false));
            if (cachedBitmap is not null)
            {
                if (cacheKey.Length > 0)
                {
                    App.Log("头像缓存命中 · " + HostOf(url));
                }

                return await PublishAsync(key, cachedBitmap);
            }
        }

        if (cacheKey.Length > 0)
        {
            App.Log("头像缓存未命中，拉取 · " + HostOf(url));
        }

        try
        {
            byte[] bytes = await Task.Run(() => FetchBytesAsync(url));
            SoftwareBitmap? bitmap = await Task.Run(() => DecodeBytesAsync(bytes, AvatarWidth, false));
            if (bitmap is not null)
            {
                WriteAvatarCache(diskKey, stable, bytes);
                return await PublishAsync(key, bitmap);
            }
        }
        catch (Exception ex)
        {
            if (onDisk is not null)
            {
                // 新图没拉下来（网络抖动/换过头像）：同一账号上一张在盘上就先用着
                SoftwareBitmap? old = await Task.Run(() => DecodeBytesAsync(onDisk.Bytes, AvatarWidth, false));
                if (old is not null)
                {
                    App.Log($"头像取图失败，先用本地上一张 · {HostOf(url)} · {ex.GetType().Name}: {ex.Message}");
                    return await PublishAsync(key, old);
                }
            }

            App.Log($"头像取图失败 · {HostOf(url)} · {ex.GetType().Name}: {ex.Message}");
            return null;
        }

        App.Log($"头像取图失败 · {HostOf(url)} · 解码返回 null");
        return null;
#endif
    }

#if !HAS_UNO
    private static async Task<ImageSource> PublishAsync(string key, SoftwareBitmap bitmap)
    {
        var source = new SoftwareBitmapSource();
        await source.SetBitmapAsync(bitmap);
        // 这里绝不能 Dispose 掉 bitmap：SetBitmapAsync 没有"拷贝/不拷贝"两种重载，无法假定它把像素抄走了，
        // SoftwareBitmapSource 是把这张位图当图源留着，Image 每次重新挂上这个 source 都要回去读它一次。
        // 读到已 Close 的位图就是从 Microsoft.UI.Xaml.dll 里返回 RO_E_CLOSED(0x80000013)，
        // 再被裹成 0xC000027B 存根异常带走进程——而"重新挂上"恰恰只发生在缓存命中那一侧（往回切），
        // 首次挂载（往前切）时位图还在 SetBitmapAsync 刚上传的当口，所以表现为往回切必崩、往前切不崩。
        // 128 宽的位图约 110KB，跟着下面的缓存活到被淘汰为止。
        Remember(key, source, bitmap.PixelWidth * bitmap.PixelHeight * 4);
        return source;
    }

    private static async Task<SoftwareBitmap?> FetchAndDecodeAsync(string url, int width, bool blur)
    {
        byte[] bytes = await FetchBytesAsync(url);
        try
        {
            return await DecodeBytesAsync(bytes, width, blur);
        }
        catch (Exception) when (url.Contains("webp", StringComparison.Ordinal) && !url.Contains('?'))
        {
            // 抖音封面模板后缀多为 webp，而 Windows 的 WebP 解码支持是要另装的可选组件；
            // 换 jpeg 后缀让图床转码再解一次，WIC 对 JPEG 是必装能力。
            // 带 ? 的签名图（头像/profile 链就是）签名绑了路径，换后缀只会拿回 403，别白试。
            int at = url.LastIndexOf("webp", StringComparison.Ordinal);
            byte[] jpeg = await FetchBytesAsync(url[..at] + "jpeg" + url[(at + 4)..]);
            return await DecodeBytesAsync(jpeg, width, blur);
        }
    }

    private static async Task<byte[]> FetchBytesAsync(string url)
    {
        byte[]? viaPlugin = await WinDouYin.Service.ResourceFetcher.TryGetBytesAsync(
            WinDouYin.Contracts.ResourceKind.Cover, url);
        if (viaPlugin is not null)
        {
            return viaPlugin;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        Douyin.Feed.ApplyMediaHeaders(request);
        request.Headers.TryAddWithoutValidation("Accept", "image/*");
        using HttpResponseMessage response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        if (!response.IsSuccessStatusCode)
        {
            System.Diagnostics.Debug.WriteLine("[BlurCover] HTTP " + (int)response.StatusCode + " · " + url);
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync();
    }

    private static async Task<SoftwareBitmap?> DecodeBytesAsync(byte[] bytes, int width, bool blur)
    {
        using var random = new InMemoryRandomAccessStream();
        await random.WriteAsync(bytes.AsBuffer());
        random.Seek(0);
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(random);

        int height = Math.Max(1, (int)Math.Round(decoder.PixelHeight * (double)width / decoder.PixelWidth));
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)width,
            ScaledHeight = (uint)height,
            InterpolationMode = BitmapInterpolationMode.Fant,
        };
        PixelDataProvider data = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);

        byte[] pixels = data.DetachPixelData();
        if (blur)
        {
            Blur(pixels, width, height);
        }

        return SoftwareBitmap.CreateCopyFromBuffer(
            CryptographicBuffer.CreateFromByteArray(pixels),
            BitmapPixelFormat.Bgra8,
            width,
            height,
            BitmapAlphaMode.Premultiplied);
    }

    // ---- 头像本地缓存 ----

    private const string AvatarCacheMagic = "WDY-AV-1";

    /// <summary>缓存文件大小上限（原图字节，正常十几 KB），防坏文件被整份读进内存。</summary>
    private const int AvatarCacheMaxBytes = 4 * 1024 * 1024;

    private sealed record CachedAvatar(string Path, byte[] Bytes);

    private static string AvatarCacheFolder => Path.Combine(AppPaths.HostRoot, "avatars");

    private static string AvatarCacheFile(string key) =>
        Path.Combine(AvatarCacheFolder, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24] + ".bin");

    /// <summary>签到 URL 去掉签名 query：同一张图每次签出来的 query 不同，路径才是稳定身份。</summary>
    private static string StablePathOf(string url)
    {
        int q = url.IndexOf('?');
        return q >= 0 ? url[..q] : url;
    }

    private static CachedAvatar? ReadAvatarCache(string key)
    {
        try
        {
            string file = AvatarCacheFile(key);
            if (!File.Exists(file))
            {
                return null;
            }

            byte[] all = File.ReadAllBytes(file);
            if (all.Length < 32 || all.Length > AvatarCacheMaxBytes)
            {
                return null;
            }

            // 头两行：魔数 + 图片路径（不含签名 query）；后面是原图字节（webp/jpeg）
            int first = Array.IndexOf(all, (byte)'\n');
            if (first <= 0)
            {
                return null;
            }

            int second = Array.IndexOf(all, (byte)'\n', first + 1);
            if (second <= first)
            {
                return null;
            }

            string magic = Encoding.UTF8.GetString(all, 0, first).TrimEnd('\r');
            if (!string.Equals(magic, AvatarCacheMagic, StringComparison.Ordinal))
            {
                return null;
            }

            string path = Encoding.UTF8.GetString(all, first + 1, second - first - 1).TrimEnd('\r');
            byte[] bytes = all[(second + 1)..];
            return bytes.Length == 0 ? null : new CachedAvatar(path, bytes);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteAvatarCache(string key, string path, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(AvatarCacheFolder);
            string file = AvatarCacheFile(key);
            string temp = file + ".tmp";
            byte[] head = Encoding.UTF8.GetBytes(AvatarCacheMagic + "\n" + path + "\n");
            byte[] all = new byte[head.Length + bytes.Length];
            System.Buffer.BlockCopy(head, 0, all, 0, head.Length);
            System.Buffer.BlockCopy(bytes, 0, all, head.Length, bytes.Length);
            File.WriteAllBytes(temp, all);
            File.Move(temp, file, overwrite: true);
        }
        catch
        {
            // 缓存写不进去不影响这次显示（下次再拉）
        }
    }
#endif

    /// <summary>三趟横竖盒式模糊，等效高斯；BGRA8 预乘格式直接对四通道滑窗求均值就是对的。</summary>
    private static void Blur(byte[] pixels, int width, int height)
    {
        var scratch = new byte[pixels.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            BlurHorizontal(pixels, scratch, width, height);
            BlurVertical(scratch, pixels, width, height);
        }
    }

    private static void BlurHorizontal(byte[] src, byte[] dst, int width, int height)
    {
        int window = 2 * BlurRadius + 1;
        for (int y = 0; y < height; y++)
        {
            int row = y * width * 4;
            int b = 0;
            int g = 0;
            int r = 0;
            int a = 0;
            for (int i = -BlurRadius; i <= BlurRadius; i++)
            {
                int o = row + Math.Clamp(i, 0, width - 1) * 4;
                b += src[o];
                g += src[o + 1];
                r += src[o + 2];
                a += src[o + 3];
            }

            for (int x = 0; x < width; x++)
            {
                int o = row + x * 4;
                dst[o] = (byte)(b / window);
                dst[o + 1] = (byte)(g / window);
                dst[o + 2] = (byte)(r / window);
                dst[o + 3] = (byte)(a / window);

                int leaving = row + Math.Clamp(x - BlurRadius, 0, width - 1) * 4;
                int entering = row + Math.Clamp(x + BlurRadius + 1, 0, width - 1) * 4;
                b += src[entering] - src[leaving];
                g += src[entering + 1] - src[leaving + 1];
                r += src[entering + 2] - src[leaving + 2];
                a += src[entering + 3] - src[leaving + 3];
            }
        }
    }

    private static void BlurVertical(byte[] src, byte[] dst, int width, int height)
    {
        int window = 2 * BlurRadius + 1;
        int stride = width * 4;
        for (int x = 0; x < width; x++)
        {
            int column = x * 4;
            int b = 0;
            int g = 0;
            int r = 0;
            int a = 0;
            for (int i = -BlurRadius; i <= BlurRadius; i++)
            {
                int o = column + Math.Clamp(i, 0, height - 1) * stride;
                b += src[o];
                g += src[o + 1];
                r += src[o + 2];
                a += src[o + 3];
            }

            for (int y = 0; y < height; y++)
            {
                int o = column + y * stride;
                dst[o] = (byte)(b / window);
                dst[o + 1] = (byte)(g / window);
                dst[o + 2] = (byte)(r / window);
                dst[o + 3] = (byte)(a / window);

                int leaving = column + Math.Clamp(y - BlurRadius, 0, height - 1) * stride;
                int entering = column + Math.Clamp(y + BlurRadius + 1, 0, height - 1) * stride;
                b += src[entering] - src[leaving];
                g += src[entering + 1] - src[leaving + 1];
                r += src[entering + 2] - src[leaving + 2];
                a += src[entering + 3] - src[leaving + 3];
            }
        }
    }

    /// <summary>日志里只留域名：签名 URL 的 query 带有效期与签名，不整条落盘。</summary>
    private static string HostOf(string url) => Uri.TryCreate(url, UriKind.Absolute, out Uri? u) ? u.Host : "?";

    private static string KeyOf(string url, int width, bool blur) =>
        url + "\u0001" + width + (blur ? "b" : "n");

    private static void Remember(string key, ImageSource source, int bytes)
    {
        // 单张就超上限的（理论上没有）：不缓存，直接交出去，别把整本账撑破
        if (bytes > MaxBytes)
        {
            return;
        }

        long released = 0;
        bool kept;

        lock (CacheGate)
        {
            if (Cache.ContainsKey(key))
            {
                TouchLocked(key);
                return;
            }

            Nodes[key] = Order.AddFirst(key);
            Cache[key] = source;
            Sizes[key] = bytes;
            _bytes += bytes;

            while (Order.Count > MaxEntries || _bytes > MaxBytes)
            {
                if (Order.Last is not { } last)
                {
                    break;
                }

                Order.RemoveLast();
                Nodes.Remove(last.Value);
                Cache.Remove(last.Value);
                if (Sizes.Remove(last.Value, out int size))
                {
                    _bytes -= size;
                    released += size;
                }
            }

            kept = Cache.ContainsKey(key);
        }

        if (kept && bytes > 0)
        {
            MemoryGovernor.Charge(MemoryZone.Image, bytes);
        }

        if (released > 0)
        {
            MemoryGovernor.Release(MemoryZone.Image, released);
        }
    }

    /// <summary>按 LRU 从最久没用的那头退到 <paramref name="targetBytes"/> 以下，返回实际退掉的字节。</summary>
    private static long Trim(long targetBytes)
    {
        long released = 0;

        lock (CacheGate)
        {
            while (released < targetBytes && _bytes > FloorBytes && Order.Last is { } last)
            {
                Order.RemoveLast();
                Nodes.Remove(last.Value);
                Cache.Remove(last.Value);
                if (Sizes.Remove(last.Value, out int size))
                {
                    _bytes -= size;
                    released += size;
                }
            }
        }

        if (released > 0)
        {
            MemoryGovernor.Release(MemoryZone.Image, released);
        }

        return released;
    }

    private static void TouchLocked(string key)
    {
        if (Nodes.TryGetValue(key, out LinkedListNode<string>? node))
        {
            Order.Remove(node);
            Order.AddFirst(node);
        }
    }
}
