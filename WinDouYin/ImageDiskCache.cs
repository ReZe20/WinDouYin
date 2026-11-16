using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace WinDouYin;

/// <summary>
/// 主页封面与头像的小图磁盘缓存：把进过的主页那些图原样落一张文件，下次再进同一个主页时
/// <see cref="Resolve"/> 直接把 <c>file:///</c> 交给 <c>BitmapImage</c>，
/// 省掉一次网络往返；没命中就照旧走网络地址，同时在后台补落一份。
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
    /// <summary>磁盘硬上限（字节）。张封面几十 KB，256MB 够存几万张。</summary>
    private const long BudgetBytes = 256L * 1024 * 1024;

    /// <summary>清理时降到这个水位，免得每写一张就扫一遍目录。</summary>
    private const long TrimToBytes = 200L * 1024 * 1024;

    /// <summary>两次清理之间至少隔这么久。</summary>
    private const long TrimIntervalMs = 10 * 60 * 1000;

    /// <summary>单张图的上限：超过当异常回包，不落盘（正常封面 20~300KB）。</summary>
    private const int MaxBytes = 8 * 1024 * 1024;

    private static readonly ConcurrentDictionary<string, byte> InFlight = new(StringComparer.Ordinal);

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
    /// 给一张网络图地址，返回该喂给 <c>BitmapImage.UriSource</c> 的 Uri：
    /// 命中磁盘就是本地文件，否则是原地址（并顺手排一次后台落盘）。
    /// </summary>
    public static Uri Resolve(string url)
    {
        if (!Enabled || url.Length == 0)
        {
            return new Uri(url);
        }

        // 一张图只算一次键、一次 stat：进一页 120 张封面时这省下来的是可感的几十毫秒。
        string key = KeyOf(url);
        string path = PathOf(key);
        if (TryHit(path))
        {
            return LocalUri(path);
        }

        Enqueue(key, url, path);
        return new Uri(url);
    }

    /// <summary>命中磁盘的本地路径；没开缓存、没落过、读不到都是 null。</summary>
    public static string? TryGetPath(string url)
    {
        if (!Enabled || url.Length == 0)
        {
            return null;
        }

        string path = PathOf(KeyOf(url));
        return TryHit(path) ? path : null;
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
            using HttpResponseMessage response = await Http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return;   // 4xx 多半是签名过期：不记 Missing，下次进来还会用新签名试一遍
            }

            byte[] bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            if (bytes.Length == 0 || bytes.Length > MaxBytes)
            {
                return;
            }

            Directory.CreateDirectory(FolderPath);
            string temp = path + ".tmp";
            await File.WriteAllBytesAsync(temp, bytes).ConfigureAwait(false);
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

    private static Uri LocalUri(string path) => new("file:///" + path.Replace('\\', '/'));
}
