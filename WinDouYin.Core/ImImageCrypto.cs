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
/// 图片缓存的落盘加密：AES-256-GCM，密钥从 DPAPI 主密钥按用途派生。
/// 文件格式 <c>WDIY | version(1) | nonce(12) | tag(16) | ciphertext</c>；
/// 旧明文缓存头不是 WDIY，调用方据此识别并删除/重下，不做原地迁移。
///
/// <para>
/// v2 起 AAD 绑定「用途 + 文件身份」：身份就是缓存键（文件名去扩展名）。这样把 A 图的
/// 密文改名冒充 B 图，tag 校验会直接失败。v1 的 AAD 是常量，只能证明"这是本机加密的"，
/// 挡不住同用途文件互换；v1 仍可读，读到后由调用方顺手重写成 v2，不为此清缓存、也不重下。
/// </para>
/// </summary>
public static class ImImageFileCrypto
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = 5 + NonceSize + TagSize;

    private static readonly byte[] Magic = "WDIY"u8.ToArray();

    /// <summary>v1：AAD 是常量，同一用途下任意两份密文可以互换。</summary>
    private const byte VersionLegacy = 1;
    private static readonly byte[] LegacyAad = "WDIY1"u8.ToArray();

    /// <summary>v2：AAD = 版本 + 用途 + 文件身份。</summary>
    private const byte VersionBound = 2;

    public static bool IsEncrypted(ReadOnlySpan<byte> blob) =>
        blob.Length >= 5
        && blob[..4].SequenceEqual(Magic)
        && (blob[4] == VersionLegacy || blob[4] == VersionBound);

    /// <summary>这份密文用的还是"不绑定身份"的老 AAD：读到了就该顺手重写一份。</summary>
    public static bool IsLegacy(ReadOnlySpan<byte> blob) =>
        blob.Length >= 5 && blob[..4].SequenceEqual(Magic) && blob[4] == VersionLegacy;

    /// <param name="identity">这份密文的身份（缓存键/文件名去扩展名），写进 AAD；改名即解不开。</param>
    public static byte[] Encrypt(ReadOnlySpan<byte> plain, string purpose, string identity)
    {
        byte[] key = ImDbSecurity.DeriveSubkey("image|" + purpose);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] cipher = new byte[plain.Length];
        byte[] tag = new byte[TagSize];
        byte[] aad = BuildAad(purpose, identity);
        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(nonce, plain, cipher, tag, aad);
        }

        byte[] blob = new byte[HeaderSize + cipher.Length];
        Magic.CopyTo(blob, 0);
        blob[4] = VersionBound;
        nonce.CopyTo(blob, 5);
        tag.CopyTo(blob, 17);
        cipher.CopyTo(blob, HeaderSize);
        return blob;
    }

    public static byte[]? Decrypt(ReadOnlySpan<byte> blob, string purpose, string identity)
    {
        if (blob.Length < HeaderSize || !IsEncrypted(blob))
        {
            return null;
        }

        // v1 用固定 AAD；v2 必须与写入时的「用途 + 身份」完全一致，否则 tag 校验失败。
        byte[] aad = blob[4] == VersionBound ? BuildAad(purpose, identity) : LegacyAad;
        try
        {
            byte[] key = ImDbSecurity.DeriveSubkey("image|" + purpose);
            ReadOnlySpan<byte> nonce = blob.Slice(5, NonceSize);
            ReadOnlySpan<byte> tag = blob.Slice(17, TagSize);
            ReadOnlySpan<byte> cipher = blob[HeaderSize..];
            byte[] plain = new byte[cipher.Length];
            using (var aes = new AesGcm(key, TagSize))
            {
                aes.Decrypt(nonce, cipher, tag, plain, aad);
            }

            return plain;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static byte[] BuildAad(string purpose, string identity) =>
        Encoding.UTF8.GetBytes($"WDIY|{VersionBound}|{purpose}|{identity}");
}

/// <summary>
/// 私信图片的密文缓存：文件落在 <c>%LOCALAPPDATA%\WinDouYin\im-images\</c>，内容用
/// <see cref="ImImageFileCrypto"/> 再包一层，**盘上不再有解密后的图片**。
/// 文件名取"对象路径+钥匙"的 SHA-256：同一条消息每次重读历史都会换签名地址，
/// host 也会轮换；只认路径与钥匙，同一张图不会因为 query 变了就存成几十份。
/// </summary>
public static class ImImageCache
{
    private static readonly string DefaultRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin", "im-images");

    /// <summary>探针用：把根目录改到临时目录；生产代码从不设置它。</summary>
    internal static string RootOverride = string.Empty;

    private static string FolderPath => RootOverride.Length > 0 ? RootOverride : DefaultRoot;

    /// <summary>
    /// 已解密字节的内存缓存：聊天里同一张图会随重建行反复要（补洞、推送、换会话再回来），
    /// 每次都「读密文 + AES 解密」纯属白烧 CPU；盘上仍是密文，这里只放进程内存。
    /// </summary>
    private const long MemoryBudgetBytes = 16L * 1024 * 1024;

    private sealed class MemEntry
    {
        public required string Key { get; init; }

        public required byte[] Plain { get; init; }
    }

    private static readonly object MemGate = new();
    private static readonly Dictionary<string, LinkedListNode<MemEntry>> MemIndex = new(StringComparer.Ordinal);
    private static readonly LinkedList<MemEntry> MemOrder = new();
    private static long _memBytes;

    private static byte[]? MemoryGet(string key)
    {
        lock (MemGate)
        {
            if (!MemIndex.TryGetValue(key, out LinkedListNode<MemEntry>? node))
            {
                return null;
            }

            MemOrder.Remove(node);
            MemOrder.AddLast(node);
            return node.Value.Plain;
        }
    }

    private static void MemoryPut(string key, byte[] plain)
    {
        if (plain.Length > MemoryBudgetBytes / 4)
        {
            return;   // 单张大图不占内存预算
        }

        lock (MemGate)
        {
            if (MemIndex.TryGetValue(key, out LinkedListNode<MemEntry>? old))
            {
                MemOrder.Remove(old);
                _memBytes -= old.Value.Plain.Length;
                MemIndex.Remove(key);
            }

            LinkedListNode<MemEntry> node = MemOrder.AddLast(new MemEntry { Key = key, Plain = plain });
            MemIndex[key] = node;
            _memBytes += plain.Length;
            while (_memBytes > MemoryBudgetBytes && MemOrder.First is { } first)
            {
                MemOrder.RemoveFirst();
                MemIndex.Remove(first.Value.Key);
                _memBytes -= first.Value.Plain.Length;
            }
        }
    }

    /// <summary>
    /// 清掉全部私信图片密文缓存（设置→消息「清理本地聊天数据」）。
    /// 这个目录不按账号分——文件名是「地址 + skey」的哈希，看不出归属，所以这里是全局清理；
    /// 下次打开历史里那张图会重新下载解密。正在 in-flight 的落盘仍会留一张，属正常竞态，
    /// 再点一次清理即可。
    /// </summary>
    public static void ClearAll()
    {
        lock (MemGate)
        {
            MemIndex.Clear();
            MemOrder.Clear();
            _memBytes = 0;
        }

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

    private static readonly object PurgeGate = new();
    private static string _purgedRoot = string.Empty;

    /// <summary>老键（path + skey）换成内容 md5 后的一次性清目录标记。</summary>
    private const string KeyMigrationMarker = ".keys-v4";

    private static int _keyMigrationStarted;

    /// <summary>
    /// 把一条加密图地址变成**已解密字节**：缓存也是密文，读出来在后台解密；
    /// 地址空、没钥匙（那本来就不是密文）、取不到或解不开都回 null，调用方退回占位。
    /// 不再往盘上写明文图片。
    /// <para>
    /// <paramref name="md5Hex"/> 是报文里的内容 md5（<c>resource_url.md5</c>）：给了就按"同一张图"认身份，
    /// 同一张图在不同消息里换了 skey、换了签名地址也只占一份；没给才退回老的「path + skey」。
    /// 注意它是**原图**的 md5，缓存里可能落的是 large/medium 转码，所以默认只当身份用、不校验字节；
    /// 传 <paramref name="verifyContent"/>＝true（另存原图 / 原图兜底）时才按它核一次完整性。
    /// </para>
    /// </summary>
    public static async Task<byte[]?> ResolveBytesAsync(
        string url, string skeyHex, CancellationToken ct, string md5Hex = "", bool verifyContent = false)
    {
        if (url.Length == 0 || !ImImageCrypto.HasKey(skeyHex))
        {
            return null;
        }

        EnsureLegacyPurged();
        EnsureKeysMigrated();

        string key = HashOf(url, skeyHex, md5Hex);
        string path = PathOf(key);
        if (MemoryGet(key) is { } warm)
        {
            return warm;
        }

        if (File.Exists(path))
        {
            byte[]? cached = await Task.Run(() => ReadEncrypted(path), ct).ConfigureAwait(false);
            if (cached is not null)
            {
                MemoryPut(key, cached);
                return cached;
            }

            TryDelete(path);   // 坏密文/旧格式：当没命中，重下重解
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
            if (plain is not null)
            {
                // 键是报文里的**原图** md5，缓存里落的可能是 large/medium 那档转码——
                // 两者字节不同，所以默认不校验，键只当"同一张图"的身份用。
                // 只有调用方明说要原图（另存、原图兜底）时才核一次：那一档的字节应当与 md5 一致。
                if (verifyContent && IsMd5(md5Hex) && !string.Equals(Md5Of(plain), md5Hex, StringComparison.OrdinalIgnoreCase))
                {
                    MfLog.Write("[im-images] 原图 md5 校验不过，这一发结果丢弃（不落盘）");
                    return null;
                }

                await Task.Run(() => SaveEncrypted(path, plain), ct).ConfigureAwait(false);
                MemoryPut(key, plain);
            }

            return plain;
        }
        catch (Exception ex) when (ex is HttpRequestException or FormatException or UriFormatException
            or OperationCanceledException or TaskCanceledException or IOException)
        {
            // 这一发只是"那张图没取到"，不该往上冒成一条崩溃；调用方拿到 null 会退回占位那一格。
            return null;
        }
    }

    private static string PathOf(string key) => Path.Combine(FolderPath, key + ".imgc");

    /// <summary>落盘身份的取法：文件名去扩展名。写/读两侧必须一致——它进 AAD。</summary>
    private static string IdentityOf(string path) => Path.GetFileNameWithoutExtension(path);

    /// <summary>
    /// 这张私信图的稳定键（与磁盘文件名同一个哈希）。界面拿它当已解码位图的内存键，
    /// 换签名地址、重建行都不会变，同一张图只解一次。
    /// </summary>
    public static string CacheKeyOf(string url, string skeyHex, string md5Hex = "") =>
        url.Length == 0 || !ImImageCrypto.HasKey(skeyHex) ? string.Empty : HashOf(url, skeyHex, md5Hex);

    private static byte[]? ReadEncrypted(string path)
    {
        try
        {
            byte[] blob = File.ReadAllBytes(path);
            byte[]? plain = ImImageFileCrypto.Decrypt(blob, "private", IdentityOf(path));
            if (plain is not null && ImImageFileCrypto.IsLegacy(blob))
            {
                // 老格式没把身份写进 AAD：趁着刚解开、字节还在手上，重写成 v2。
                // 这样不用清缓存也不用重下，用一次就补齐一处。
                SaveEncrypted(path, plain);
            }

            return plain;
        }
        catch
        {
            return null;   // 读不到 / 密钥不可用 / 密文坏了：都当没命中，重下重解
        }
    }

    private static void SaveEncrypted(string path, byte[] plain)
    {
        // 唯一临时名：升级是在读路径上做的，两个读同时命中同一份老密文时会各写一份，
        // 共用一个 .tmp 有可能互相截断。改名落盘仍是原子的。
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            byte[] blob = ImImageFileCrypto.Encrypt(plain, "private", IdentityOf(path));
            Directory.CreateDirectory(FolderPath);
            File.WriteAllBytes(temp, blob);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            // 密钥不可用/磁盘不让写：图照样能显示，只是不落缓存；绝不回退明文。
            TryDelete(temp);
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
            // 被占用就留到下次
        }
    }

    /// <summary>旧版本落的是明文图（.png/.jpg/.webp/.gif/.img），一次性删掉；它们都能重下。</summary>
    private static void EnsureLegacyPurged()
    {
        string root = FolderPath;
        lock (PurgeGate)
        {
            if (string.Equals(root, _purgedRoot, StringComparison.Ordinal))
            {
                return;
            }

            _purgedRoot = root;
        }

        _ = Task.Run(() => PurgeLegacy(root));
    }

    /// <summary>
    /// 一次性清掉老口径的缓存（文件名是 path+skey 的哈希）。换成内容 md5 当键以后，
    /// 老文件再也对不上任何一次查询，留着只会白占盘（实测 40 个 / 48.98 MB）；这里整目录清一次，
    /// 下次打开会话按需重建。标记写进目录里，之后不再扫。
    /// </summary>
    private static void EnsureKeysMigrated()
    {
        if (Interlocked.Exchange(ref _keyMigrationStarted, 1) != 0)
        {
            return;
        }

        _ = Task.Run(ResetLegacyKeys);
    }

    private static void ResetLegacyKeys()
    {
        try
        {
            if (!Directory.Exists(FolderPath))
            {
                return;
            }

            string marker = Path.Combine(FolderPath, KeyMigrationMarker);
            if (File.Exists(marker))
            {
                return;
            }

            long bytes = 0;
            int removed = 0;
            int failed = 0;
            foreach (string file in Directory.EnumerateFiles(FolderPath)
                .Where(static f => f.EndsWith(".imgc", StringComparison.OrdinalIgnoreCase)
                    || f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    long size = new FileInfo(file).Length;
                    File.Delete(file);
                    bytes += size;
                    removed++;
                }
                catch
                {
                    failed++;   // 正被读/占用的留给下一轮
                }
            }

            if (failed == 0)
            {
                // 上一版（按内容 md5 改名）留下的标记也没用了，一并清掉。
                TryDelete(Path.Combine(FolderPath, ".keys-v2"));
                File.WriteAllText(marker, DateTimeOffset.UtcNow.ToString("O"));
            }

            if (removed > 0)
            {
                MfLog.Write($"[im-images] 旧键缓存已清 · {removed} 个 · {bytes / 1024.0 / 1024.0:F2} MB（失败 {failed}）");
            }
        }
        catch
        {
            // 清理失败不影响读图，下次启动再来
        }
    }

    private static void PurgeLegacy(string root)
    {
        try
        {
            if (!Directory.Exists(root))
            {
                return;
            }

            foreach (string file in Directory.EnumerateFiles(root))
            {
                try
                {
                    using FileStream fs = File.OpenRead(file);
                    Span<byte> head = stackalloc byte[5];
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
            // 清理是隐私收口，失败不挡图片显示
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
    public static string ExtOf(ReadOnlySpan<byte> plain) => plain switch
    {
        { Length: >= 4 } when plain[0] == 0x89 && plain[1] == 0x50 && plain[2] == 0x4E && plain[3] == 0x47 => ".png",
        { Length: >= 3 } when plain[0] == 0xFF && plain[1] == 0xD8 && plain[2] == 0xFF => ".jpg",
        { Length: >= 6 } when plain[0] == 0x47 && plain[1] == 0x49 && plain[2] == 0x46 && plain[3] == 0x38 => ".gif",
        { Length: >= 12 } when plain[0] == 0x52 && plain[1] == 0x49 && plain[2] == 0x46 && plain[3] == 0x46
            && plain[8] == 0x57 && plain[9] == 0x45 && plain[10] == 0x42 && plain[11] == 0x50 => ".webp",
        _ => ".img",
    };

    private static string HashOf(string url, string skeyHex, string md5Hex)
    {
        // 对象路径：签名只换 query、host 也会轮换，只认 path。
        string identity = url;
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            identity = uri.AbsolutePath.TrimStart('/');
            if (identity.StartsWith("obj/", StringComparison.Ordinal))
            {
                identity = identity[4..];
            }
        }

        // 有报文 md5 就把它折进去：同一张图换了 skey、换了签名地址仍是同一个键。
        // 但**不能只用 md5**——path 里那截 `~tplv-...:large/medium/.image` 是转码档，
        // 原图与 two 档转码的字节不同（实测 168,162 / 15,828 / 10,138 B），
        // 只按 md5 存会让"另存原图"命中先缓存下来的 large，存出一张缩水图。
        string key = IsMd5(md5Hex) ? "md5:" + md5Hex + "|" + identity : identity + "|" + skeyHex;

        byte[] raw = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var sb = new StringBuilder(raw.Length * 2);
        foreach (byte b in raw)
        {
            sb.Append(b.ToString("x2"));
        }

        return sb.ToString();
    }

    private static bool IsMd5(string value)
    {
        if (value.Length != 32)
        {
            return false;
        }

        foreach (char ch in value)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static string Md5Of(byte[] plain)
    {
#pragma warning disable CA5351 // 只给"原图完整性"用，服务端本来就是按 md5 给的
        return Convert.ToHexStringLower(MD5.HashData(plain));
#pragma warning restore CA5351
    }
}
