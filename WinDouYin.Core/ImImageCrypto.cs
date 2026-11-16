using System.Security.Cryptography;
using System.Text;

namespace WinDouYin.Service;

/// <summary>
/// 私信图片正文里那三组地址（medium/large/origin_url_list）取回来的**不是图，是密文**：
/// 官方网页也不把地址直接交给 &lt;img&gt;，它走 worker 的 <c>imageDecryptor(url, skey)</c>
/// （chunk <c>__federation_expose_default_export</c> 里那发 <c>getDecryptImageBase64</c>）。
///
/// 形状是 2026-10-30 对着自己发出去的一条实测钉死的：上传 14564 字节的 PNG，origin 地址回
/// 14592 字节（正好差 12+16），按
/// <c>前 12 字节 = AES-GCM nonce ‖ 中间 = 密文 ‖ 尾 16 字节 = tag</c>、
/// 钥匙取正文 <c>resource_url.skey</c>（64 位十六进制 = 32 字节）解出来与原图**逐字一致**。
/// 拿 md5 当钥匙、或把 IV 当全零的 AES-CBC 那几族常见组合都试过，全部不过 tag。
/// </summary>
public static class ImImageCrypto
{
    private const int NonceBytes = 12;

    private const int TagBytes = 16;

    private const int KeyHexChars = 64;

    /// <summary>这条正文带钥匙吗——没钥匙就压根不该按密文去解（对方从别端发来的可能本来就是明文）。</summary>
    public static bool HasKey(string skeyHex) => skeyHex.Length == KeyHexChars;

    /// <summary>
    /// 取一发 im 密文资源的原始字节（合并转发分片走这一发；图片那条自己有一份，不动它以免一处改坏两处）。
    /// CDN 认浏览器 UA（空 UA 会被拒），非 2xx 与网络故障一律回 <see langword="null"/>，不抛。
    /// </summary>
    public static async Task<byte[]?> FetchAsync(string url, CancellationToken ct)
    {
        if (url.Length == 0)
        {
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", ImImageCache.BrowserAgent);
            request.Headers.TryAddWithoutValidation("Referer", "https://www.douyin.com/");
            using HttpResponseMessage response = await ImImageCache.Http
                .SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or FormatException or UriFormatException
            or OperationCanceledException or TaskCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// 解一发密文。长度不够、钥匙不成形、tag 校验不过一律回 <see langword="null"/>，
    /// 不抛——界面按"这张取不到"处理，别把一条消息的坏图变成一次崩溃。
    /// </summary>
    public static byte[]? Decrypt(ReadOnlyMemory<byte> payload, string skeyHex)
    {
        if (payload.Length <= NonceBytes + TagBytes || !HasKey(skeyHex))
        {
            return null;
        }

        byte[] key;
        try
        {
            key = Convert.FromHexString(skeyHex);
        }
        catch (FormatException)
        {
            return null;
        }

        int body = payload.Length - NonceBytes - TagBytes;
        byte[] plain = new byte[body];
        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Decrypt(
                payload.Span[..NonceBytes],
                payload.Span.Slice(NonceBytes, body),
                payload.Span[(payload.Length - TagBytes)..],
                plain);
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            // AesGcm 对钥匙长度挑剔（不是 16/24/32 就抛），也算"解不开"的一种
            return null;
        }

        return plain;
    }
}

/// <summary>
/// 解出来的图落在 <c>%LOCALAPPDATA%\WinDouYin\im-images\</c>，文件名取"地址+钥匙"的 SHA-256：
/// 同一条消息每次重读历史都会换一枚签名地址，钥匙也跟着正文走，所以只认这两枚拼出来的哈希，
/// 认地址前缀会把同一张图存成几十份。与官方那发 <c>bigDataCacheManager</c> 的缓存是同一件事。
/// </summary>
public static class ImImageCache
{
    private static readonly string DefaultRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin", "im-images");

    /// <summary>探针用：把根目录改到临时目录；生产代码从不设置它。</summary>
    internal static string RootOverride = string.Empty;

    private static string FolderPath => RootOverride.Length > 0 ? RootOverride : DefaultRoot;

    /// <summary>
    /// 清掉全部已解密的私信图片（设置→消息「清理本地聊天数据」）。
    /// 这个目录不按账号分——文件名是「地址 + skey」的哈希，看不出归属，所以这里是全局清理；
    /// 下次打开历史里那张图会重新下载解密。正在 in-flight 的解码落盘后仍会留一张，属正常竞态，
    /// 再点一次清理即可；不引入"清完锁住目录"那种复杂状态。
    /// </summary>
    public static void ClearAll()
    {
        try
        {
            if (!Directory.Exists(FolderPath))
            {
                return;
            }

            foreach (string file in Directory.EnumerateFiles(FolderPath))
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
        }
        catch
        {
            // 与其余公开方法同一口径：图片缓存的故障不许影响主链路
        }
    }

    /// <summary>已经解好落在盘上就回全路径，没落回 null。</summary>
    public static string? TryGet(string url, string skeyHex)
    {
        string stem = Path.Combine(FolderPath, HashOf(url, skeyHex));
        foreach (string ext in new[] { ".png", ".jpg", ".webp", ".gif", ".img" })
        {
            string path = stem + ext;
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>把解出来的字节存好并回全路径；磁盘不让写就回 null（图照样能"取到"，只是下回还得解一遍）。</summary>
    public static string? Save(string url, string skeyHex, ReadOnlySpan<byte> plain)
    {
        string path = Path.Combine(FolderPath, HashOf(url, skeyHex) + ExtOf(plain));
        try
        {
            if (File.Exists(path))
            {
                return path;
            }

            Directory.CreateDirectory(FolderPath);
            string temp = path + ".tmp";
            File.WriteAllBytes(temp, plain);
            File.Move(temp, path, overwrite: false);
            return path;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// 把一条加密图地址变成能画的本地文件：先命中缓存，再取网络、解开、落盘。
    /// 回本地全路径；地址空、没钥匙（那本来就不是密文）、取不到或解不开都回 null，
    /// 由调用方决定是退回普通地址还是摆"取不到"。
    /// </summary>
    public static async Task<string?> ResolveAsync(string url, string skeyHex, CancellationToken ct)
    {
        if (url.Length == 0 || !ImImageCrypto.HasKey(skeyHex))
        {
            return null;
        }

        string? hit = TryGet(url, skeyHex);
        if (hit is not null)
        {
            return hit;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", BrowserAgent);
            request.Headers.TryAddWithoutValidation("Referer", "https://www.douyin.com/");
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            byte[] payload = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            byte[]? plain = ImImageCrypto.Decrypt(payload, skeyHex);
            return plain is null ? null : Save(url, skeyHex, plain);
        }
        catch (Exception ex) when (ex is HttpRequestException or FormatException or UriFormatException
            or OperationCanceledException or TaskCanceledException or IOException)
        {
            // 这一发只是"那张图没取到"，不该往上冒成一条崩溃；调用方拿到 null 会退回占位那一格。
            return null;
        }
    }

    internal static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    // 图片 CDN 认浏览器 UA（与 HttpRangeStream 取视频那条同一条坑），空 UA 会被拒。
    internal const string BrowserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    /// <summary>按文件头认扩展名（解出来的是 PNG 还是 JPEG，只有字节自己知道）。</summary>
    private static string ExtOf(ReadOnlySpan<byte> plain) => plain switch
    {
        { Length: >= 4 } when plain[0] == 0x89 && plain[1] == 0x50 && plain[2] == 0x4E && plain[3] == 0x47 => ".png",
        { Length: >= 3 } when plain[0] == 0xFF && plain[1] == 0xD8 && plain[2] == 0xFF => ".jpg",
        { Length: >= 6 } when plain[0] == 0x47 && plain[1] == 0x49 && plain[2] == 0x46 && plain[3] == 0x38 => ".gif",
        { Length: >= 12 } when plain[0] == 0x52 && plain[1] == 0x49 && plain[2] == 0x46 && plain[3] == 0x46
            && plain[8] == 0x57 && plain[9] == 0x45 && plain[10] == 0x42 && plain[11] == 0x50 => ".webp",
        _ => ".img",
    };

    private static string HashOf(string url, string skeyHex)
    {
        byte[] raw = SHA256.HashData(Encoding.UTF8.GetBytes(url + "|" + skeyHex));
        var sb = new StringBuilder(raw.Length * 2);
        foreach (byte b in raw)
        {
            sb.Append(b.ToString("x2"));
        }

        return sb.ToString();
    }
}
