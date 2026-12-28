using System.Collections.Concurrent;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using WinDouYin.Service;

namespace WinDouYin;

/// <summary>
/// 主页封面与头像的小图磁盘缓存：下载后先 AES-256-GCM 加密再落盘，下次再进同一个主页时
/// <see cref="Decode"/> 在后台解密并解码成 <see cref="BitmapImage"/>，省掉一次网络往返；
/// 没命中就照旧走网络地址，同时在后台补落一份密文。
///
/// 为什么不按整条 URL 分键：抖音图床的地址带 <c>x-expires</c> / <c>x-signature</c>，同一个对象
/// 每次取都可能换一串签名，按整串存等于永远不命中。这里只取 <see cref="Uri.AbsolutePath"/>——
/// 实测同一张封面跨进程只有 query 在变，path 一字不差（与 <see cref="VideoDiskCache"/> 用
/// <c>/video/tos/…</c> 后缀认人是同一口径）。
///
/// 三条约束：
/// - **只当优化**：下载失败、文件坏了、目录不可写，全都静默回落到网络地址，不影响主页功能；
/// - **有上限**：默认 256MB，超了按文件最后写入时间挤掉最旧的（命中时刷新那枚时间，近似 LRU）；
/// - **可关**：<see cref="Enabled"/> 置 false 后不再读也不再写，已有文件留着不删（再打开接着用）。
///
/// 与 <see cref="ImImageCache"/> 的区别：那一枚解私信里 AES-GCM 加密的图、带 <c>photo_skey</c>；
/// 这里只服务主页对外可见的公开图，不碰任何凭据。
/// </summary>
internal static class ImageDiskCache
{
    static ImageDiskCache()
    {
        _ = Task.Run(PurgeLegacy);
    }

    /// <summary>磁盘硬上限（字节）。张封面几十 KB，256MB 够存几万张。</summary>
    private const long BudgetBytes = 256L * 1024 * 1024;

    /// <summary>清理时降到这个水位，免得每写一张就扫一遍目录。</summary>
    private const long TrimToBytes = 200L * 1024 * 1024;

    /// <summary>两次清理之间至少隔这么久。</summary>
    private const long TrimIntervalMs = 10 * 60 * 1000;

    /// <summary>单张图的上限：超过当异常回包，不落盘（正常封面 20~300KB）。</summary>
    private const int MaxBytes = 8 * 1024 * 1024;

    private static readonly ConcurrentDictionary<string, byte> InFlight = new(StringComparer.Ordinal);

    /// <summary>
    /// 已解码位图的内存缓存（只在内存，不落盘）。加密缓存把「命中」变成了
    /// 「读盘 → AES 解密 → 重新解码」，而一张头像在聊天里会被几十行共用、
    /// 每次重建行还会再来一遍；没有这一层，进会话那一下就是几十份重复解码堆在 UI 线程。
    /// 键 = 磁盘键 + 解码宽度（同一张图在小头像与大封面要各留一份）。
    /// </summary>
    private const long MemoryBudgetBytes = 32L * 1024 * 1024;

    /// <summary>同一张图并发来要时共用一枚位图：50 行同头像只解一次，不是 50 次。</summary>
    private static readonly ConcurrentDictionary<string, BitmapImage> Building = new(StringComparer.Ordinal);

    private sealed class MemEntry
    {
        public required string Key { get; init; }

        public required BitmapImage Image { get; init; }

        public required long Bytes { get; init; }
    }

    private static readonly object MemGate = new();
    private static readonly Dictionary<string, LinkedListNode<MemEntry>> MemIndex = new(StringComparer.Ordinal);
    private static readonly LinkedList<MemEntry> MemOrder = new();
    private static long _memBytes;

    private static BitmapImage? MemoryGet(string key)
    {
        lock (MemGate)
        {
            if (!MemIndex.TryGetValue(key, out LinkedListNode<MemEntry>? node))
            {
                return null;
            }

            MemOrder.Remove(node);
            MemOrder.AddLast(node);   // 命中的挪到队尾，挤掉时先丢最久没用的
            return node.Value.Image;
        }
    }

    private static void MemoryPut(string key, BitmapImage image)
    {
#if HAS_UNO
        // Uno 档不落这份公开图缓存，也就没有重复解密要省；别去碰 Skia 档的位图尺寸属性。
        return;
#else
        int width = image.PixelWidth;
        int height = image.PixelHeight;
        if (width <= 0 || height <= 0)
        {
            return;   // 没解出来：不进缓存
        }

        long bytes = (long)width * height * 4;
        if (bytes > MemoryBudgetBytes / 4)
        {
            return;   // 单张就吃掉四分之一预算的大图别进内存，留位置给几十张头像
        }

        lock (MemGate)
        {
            if (MemIndex.TryGetValue(key, out LinkedListNode<MemEntry>? old))
            {
                MemOrder.Remove(old);
                _memBytes -= old.Value.Bytes;
                MemIndex.Remove(key);
            }

            LinkedListNode<MemEntry> node = MemOrder.AddLast(
                new MemEntry { Key = key, Image = image, Bytes = bytes });
            MemIndex[key] = node;
            _memBytes += bytes;
            while (_memBytes > MemoryBudgetBytes && MemOrder.First is { } first)
            {
                MemOrder.RemoveFirst();
                MemIndex.Remove(first.Value.Key);
                _memBytes -= first.Value.Bytes;
            }
        }
#endif
    }

    /// <summary>内存位图缓存当前占用字节数（诊断探针读）。</summary>
    public static long MemoryBytes
    {
        get
        {
            lock (MemGate)
            {
                return _memBytes;
            }
        }
    }

    /// <summary>清空内存里已解码的位图（清理本地缓存后调，免得刚删完还拿旧的顶着）。</summary>
    public static void ClearMemory()
    {
        lock (MemGate)
        {
            MemIndex.Clear();
            MemOrder.Clear();
            _memBytes = 0;
        }

        Building.Clear();
    }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    private static long _lastTrimMs;

    /// <summary>与设置里「主页封面与头像」那枚开关联动；关掉只是停读写，不删已有文件。</summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>
    /// 清掉盘上所有公开图缓存（设置→消息「清理本地聊天数据」的勾选项之一）。
    /// 这个目录不按账号分——键只取 URL 的 AbsolutePath，看不出归属，所以是全局清理；
    /// 它同时服务主页封面/头像与聊天里的公开图（表情、分享封面），下次访问会重新落盘。
    /// 正在下载中的那几张可能在清理后才写完，属正常竞态，再清一次即可。
    /// </summary>
    public static void ClearAll()
    {
        try
        {
            if (!Directory.Exists(FolderPath))
            {
                return;
            }

            foreach (string file in Directory.EnumerateFiles(FolderPath, "*.img"))
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                    // 单张删不掉（句柄占用/权限）不影响其余的
                }
            }

            ClearMemory();     // 盘上删了，内存里那几枚已解码的也别再摆着
            _lastTrimMs = 0;   // 水位归零，下一写不用再等那 10 分钟清理间隔
        }
        catch
        {
            // 缓存故障不许影响主链路
        }
    }

    private static readonly string FolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin", "images");

    /// <summary>
    /// 给一张网络图地址，返回一枚 <see cref="BitmapImage"/>：
    /// 命中磁盘就在后台解密再解码；没命中照原地址走网络，同时排一次后台落盘（密文）。
    /// </summary>
    public static BitmapImage? Decode(string url, int decodeWidth)
    {
        if (url.Length == 0)
        {
            return null;
        }

        if (!Enabled)
        {
            return NetworkDecode(url, decodeWidth);
        }

#if HAS_UNO
        // Uno/Skia 档不落这份公开图缓存，直接走网络，避免引入 Windows-only 的密钥链。
        return NetworkDecode(url, decodeWidth);
#else
        // 一张图只算一次键、一次 stat：进一页 120 张封面时这省下来的是可感的几十毫秒。
        string key = KeyOf(url);
        string memKey = key + "|" + decodeWidth;
        if (MemoryGet(memKey) is { } cached)
        {
            return cached;
        }

        string path = PathOf(key);
        if (TryHit(path))
        {
            var fresh = new BitmapImage { DecodePixelWidth = decodeWidth };
            BitmapImage shared = Building.GetOrAdd(memKey, fresh);
            if (!ReferenceEquals(shared, fresh))
            {
                return shared;   // 同一张图正在解：几十行共用这一枚，别再各解一遍
            }

            _ = LoadCachedAsync(shared, path, url, memKey);
            return shared;
        }

        Enqueue(key, url, path);
        return NetworkDecode(url, decodeWidth);
#endif
    }

    /// <summary>
    /// 把已经解密的图片字节解码成 <see cref="BitmapImage"/>；解码在后台完成，调用方不必等。
    /// <paramref name="cacheKey"/> 给了稳定键（同一张图在多次重建行之间不变）就进内存缓存，
    /// 换会话再回来、后台补洞重建行时不用再解一遍。
    /// </summary>
    public static BitmapImage? DecodeBytes(byte[] plain, int decodeWidth, string? cacheKey = null)
    {
        if (plain.Length == 0)
        {
            return null;
        }

        if (cacheKey is not { Length: > 0 })
        {
            var bitmap = new BitmapImage { DecodePixelWidth = decodeWidth };
            _ = SetBitmapAsync(bitmap, plain);
            return bitmap;
        }

        string memKey = cacheKey + "|" + decodeWidth;
        if (MemoryGet(memKey) is { } cached)
        {
            return cached;
        }

        var fresh = new BitmapImage { DecodePixelWidth = decodeWidth };
        BitmapImage shared = Building.GetOrAdd(memKey, fresh);
        if (!ReferenceEquals(shared, fresh))
        {
            return shared;
        }

        _ = LoadBytesAsync(shared, plain, memKey);
        return shared;
    }

    private static async Task LoadBytesAsync(BitmapImage bitmap, byte[] plain, string memKey)
    {
        try
        {
            if (await SetBitmapAsync(bitmap, plain))
            {
                MemoryPut(memKey, bitmap);
            }
        }
        finally
        {
            Building.TryRemove(memKey, out _);
        }
    }

#if !HAS_UNO
    private static async Task LoadCachedAsync(BitmapImage bitmap, string path, string url, string memKey)
    {
        try
        {
            byte[]? plain = await Task.Run(() => ReadAndDecrypt(path));
            if (plain is null)
            {
                // 旧明文/坏密文：删掉当没命中，退回网络并重落一份。
                TryDelete(path);
                Enqueue(KeyOf(url), url, path);
                try
                {
                    bitmap.UriSource = new Uri(url);
                }
                catch (UriFormatException)
                {
                    // 脏地址：保持空白
                }

                return;
            }

            if (await SetBitmapAsync(bitmap, plain))
            {
                MemoryPut(memKey, bitmap);
                return;
            }

            // 密文解得开但图本身坏了：删缓存，退回网络再落一份。
            TryDelete(path);
            Enqueue(KeyOf(url), url, path);
            try
            {
                bitmap.UriSource = new Uri(url);
            }
            catch (UriFormatException)
            {
            }
        }
        finally
        {
            Building.TryRemove(memKey, out _);
        }
    }

    private static byte[]? ReadAndDecrypt(string path)
    {
        try
        {
            byte[] blob = File.ReadAllBytes(path);
            byte[]? plain = ImImageFileCrypto.Decrypt(blob, "public", IdentityOf(path));
            if (plain is not null && ImImageFileCrypto.IsLegacy(blob))
            {
                RewriteBound(path, plain);   // 老格式顺手升级，不清缓存也不重下
            }

            return plain;
        }
        catch
        {
            return null;   // 读不到 / 密钥不可用 / 密文坏了：都当没命中
        }
    }

    /// <summary>把老格式（AAD 是常量）就地重写成 v2；失败只是下次再写一遍。</summary>
    private static void RewriteBound(string path, byte[] plain)
    {
        // 升级发生在读路径上：两个读可能同时命中同一份老密文，临时名必须各自唯一。
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            byte[] blob = ImImageFileCrypto.Encrypt(plain, "public", IdentityOf(path));
            File.WriteAllBytes(temp, blob);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            // 缓存是优化，不是功能
            try
            {
                File.Delete(temp);
            }
            catch
            {
            }
        }
    }
#endif

    private static async Task<bool> SetBitmapAsync(BitmapImage bitmap, byte[] plain)
    {
        InMemoryRandomAccessStream? stream = null;
        try
        {
            stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(plain.AsBuffer());
            stream.Seek(0);
            await bitmap.SetSourceAsync(stream);
            return true;
        }
        catch
        {
            // 解码失败：控件保持空白，不影响其它图
            return false;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    private static BitmapImage? NetworkDecode(string url, int decodeWidth)
    {
        try
        {
            var bitmap = new BitmapImage { DecodePixelWidth = decodeWidth };
            bitmap.UriSource = new Uri(url);
            return bitmap;
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    /// <summary>旧版本落的是明文 .img，一次性删掉；它们都能重下。</summary>
    private static void PurgeLegacy()
    {
        try
        {
            if (!Directory.Exists(FolderPath))
            {
                return;
            }

            Span<byte> head = stackalloc byte[5];
            foreach (string file in Directory.EnumerateFiles(FolderPath, "*.img"))
            {
                try
                {
                    using FileStream fs = File.OpenRead(file);
                    int read = fs.Read(head);
                    if (read < head.Length || !ImImageFileCrypto.IsEncrypted(head))
                    {
                        File.Delete(file);
                    }
                }
                catch
                {
                    // 单张删不掉不影响其余的
                }
            }
        }
        catch
        {
            // 清理失败不挡图片显示
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // 被占用就留到下一轮清理
        }
    }

    /// <summary>没命中时排一次后台下载；同一张图在飞的只留一发。</summary>
    public static void Request(string url)
    {
        if (!Enabled || url.Length == 0)
        {
            return;
        }

        string key = KeyOf(url);
        string path = PathOf(key);
        if (File.Exists(path))
        {
            return;
        }

        Enqueue(key, url, path);
    }

    private static void Enqueue(string key, string url, string path)
    {
        if (!InFlight.TryAdd(key, 0))
        {
            return;
        }

        _ = Task.Run(() => FetchAsync(key, url, path));
    }

    /// <summary>
    /// 命中就把那枚"最后用到"的时间往后挪（清理按它排最旧，近似 LRU），但**一天只写一次元数据**：
    /// 进一页要问 120 张图，每张都 SetLastWriteTime 会在 UI 线程上压出几十毫秒的写。
    /// </summary>
    private static bool TryHit(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return false;
        }

        try
        {
            if ((DateTime.UtcNow - info.LastWriteTimeUtc).TotalHours >= 24)
            {
                info.LastWriteTimeUtc = DateTime.UtcNow;
            }
        }
        catch
        {
            // 只读目录/被占用：不挡命中
        }

        return true;
    }

    /// <summary>图片地址的稳定键：只认 path，签名与 CDN 节点都不进键。</summary>
    public static string KeyOf(string url)
    {
        string stable = url;
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.AbsolutePath.Length > 1)
        {
            stable = uri.AbsolutePath;
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(stable)))[..32];
    }

    /// <summary>按预算把最旧的挤掉；返回删了几个文件（给探针/自测看）。</summary>
    public static int Trim()
    {
        try
        {
            if (!Directory.Exists(FolderPath))
            {
                return 0;
            }

            var files = new DirectoryInfo(FolderPath)
                .GetFiles("*.img")
                .OrderBy(static f => f.LastWriteTimeUtc)
                .ToList();

            long total = 0;
            foreach (FileInfo file in files)
            {
                total += file.Length;
            }

            int removed = 0;
            foreach (FileInfo file in files)
            {
                if (total <= TrimToBytes)
                {
                    break;
                }

                long size = file.Length;
                try
                {
                    file.Delete();
                    total -= size;
                    removed++;
                }
                catch
                {
                    // 被占用就跳过，下一轮再说
                }
            }

            return removed;
        }
        catch
        {
            return 0;
        }
    }

    private static async Task FetchAsync(string key, string url, string path)
    {
        try
        {
            byte[]? bytes = await WinDouYin.Service.ResourceFetcher.TryGetBytesAsync(
                WinDouYin.Contracts.ResourceKind.Image, url).ConfigureAwait(false);
            if (bytes is null)
            {
                using HttpResponseMessage response = await Http
                    .GetAsync(url, HttpCompletionOption.ResponseHeadersRead)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return;   // 4xx 多半是签名过期：不记 Missing，下次进来还会用新签名试一遍
                }

                bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            }
            if (bytes.Length == 0 || bytes.Length > MaxBytes)
            {
                return;
            }

            // 先加密再落盘；密钥不可用时宁可不缓存，也绝不写明文。
            byte[] encrypted = ImImageFileCrypto.Encrypt(bytes, "public", IdentityOf(path));
            Directory.CreateDirectory(FolderPath);
            string temp = path + ".tmp";
            await File.WriteAllBytesAsync(temp, encrypted).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
            MaybeTrim();
        }
        catch
        {
            // 缓存是优化，不是功能：网络断、盘满、目录被删都当没发生过
            try
            {
                File.Delete(path + ".tmp");
            }
            catch
            {
                // 临时文件清不掉不影响主文件
            }
        }
        finally
        {
            InFlight.TryRemove(key, out _);
        }
    }

    private static void MaybeTrim()
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastTrimMs) < TrimIntervalMs)
        {
            return;
        }

        Interlocked.Exchange(ref _lastTrimMs, now);
        long total = 0;
        try
        {
            if (!Directory.Exists(FolderPath))
            {
                return;
            }

            foreach (FileInfo file in new DirectoryInfo(FolderPath).GetFiles("*.img"))
            {
                total += file.Length;
            }
        }
        catch
        {
            return;
        }

        if (total > BudgetBytes)
        {
            _ = Task.Run(Trim);
        }
    }

    private static string PathOf(string key) => Path.Combine(FolderPath, key + ".img");

    /// <summary>
    /// 落盘身份：文件名去扩展名。写/读两侧必须一致——它进 AAD，改名就解不开。
    /// 放在条件编译外面：Windows 档的读路径与两档共用的写路径都要用它。
    /// </summary>
    private static string IdentityOf(string path) => Path.GetFileNameWithoutExtension(path);
}
