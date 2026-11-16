using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinDouYin.Service;

/// <summary>
/// 私信撤回原文的本机留档。服务端一撤回就把被撤那条的正文换成
/// <c>{"aweType":0,"text":"Recall Content Hided"}</c>，之后无论走推送还是历史接口都拿不回来；
/// 所以本机把见过的消息先算成"点开撤回提示要显示的那段文本"存一份，重启后还能展开。
///
/// 落盘 <c>%LOCALAPPDATA%\WinDouYin\im-recall.&lt;账号键&gt;.json</c>：账号键是 uid 的 SHA256 前 16 位
/// （与 <see cref="UsageStore"/> 同一套键），文件名与 <c>account</c> 字段对不上就不认。
/// 每条值用 <b>AES-256-GCM</b> 单独封装：钥匙现推不落盘
/// <c>HKDF-SHA256(IKM=应用胡椒, salt=账号键, info="im|recall")</c>，AAD 绑 <c>"v1|账号键|server id"</c>，
/// 把某条密文挪到别的账号或别的消息下，解密必失败。存盘串 = <c>Base64(nonce 12B | tag 16B | 密文)</c>。
///
/// 只留最近 <see cref="MaxMessages"/> 条（按 server id 取大的，越新越大）；
/// 换号/退出由 <see cref="SetAccount"/> 切本子，旧本子先落盘再换。
/// </summary>
public static class ImRecallStore
{
    private const int CurrentVersion = 1;
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    /// <summary>留档上限：私信频度下够覆盖最近的撤回场景，文件量也压得住（几十到几百 KB 量级）。</summary>
    private const int MaxMessages = 2000;

    /// <summary>攒一小会儿再写：连发消息时不必每条都落一次盘。</summary>
    private const int SaveDelayMs = 3000;

    private static readonly object Gate = new();
    private static readonly string FolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    /// <summary>HKDF 的 IKM：应用内固定胡椒，与 <see cref="UsageStore"/> 同一个口径——
    /// 不防脚本，只把我们的密文和"换个人照 RFC 抄一遍"区分开；钉住值的是 salt（账号键）与 AAD（server id）。</summary>
    private static readonly byte[] KeyPepper = SHA256.HashData(
        Encoding.UTF8.GetBytes("WinDouYin.ImRecall.v1|message-key"));

    private static string _accountKey = string.Empty;
    private static SortedDictionary<long, string>? _entries;
    private static bool _loaded;
    private static bool _saveScheduled;

    /// <summary>清理代次：清理后仍在飞的延迟写一发，靠对不上号直接放弃，别把原文写回来。</summary>
    private static int _generation;

    /// <summary>切换留档归属（登录/换号/退出时调，跟 <see cref="UsageStore.SetAccount"/> 一处叫）。
    /// 同一个号重复调是空操作；换号先把旧号没落盘的写掉。</summary>
    public static void SetAccount(string uid)
    {
        string key = uid.Length == 0 ? string.Empty : KeyOf(uid);
        lock (Gate)
        {
            if (string.Equals(_accountKey, key, StringComparison.Ordinal))
            {
                return;
            }

            if (_loaded && _accountKey.Length > 0)
            {
                SaveLocked();
            }

            _accountKey = key;
            _entries = null;
            _loaded = false;
            if (key.Length > 0)
            {
                _ = Task.Run(WarmUp);   // 整本 JSON 的解析挪到后台，别在第一次开聊天的那一拍卡 UI
            }
        }
    }

    private static void WarmUp()
    {
        lock (Gate)
        {
            LoadLocked();
        }
    }

    /// <summary>
    /// 记一条（以 server id 为准，先到先得：第一次见到的才是原文，撤回后被抹掉的版本不会顶掉它）。
    /// <paramref name="text"/> 由调用方按消息类型折好；空串（认不出的类型）不留。
    /// 调用方是 UI 线程上逐条见到的消息，所以封装（HKDF 现推钥匙 + AES-GCM）整段挪后台，
    /// 只有"进本子"那一下回 <see cref="Gate"/> 里做——先到先得那条判据不能换线程。
    /// </summary>
    public static void Remember(long serverId, string text)
    {
        if (serverId <= 0 || text.Length == 0)
        {
            return;
        }

        string accountKey;
        lock (Gate)
        {
            accountKey = _accountKey;
        }

        if (accountKey.Length == 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            string sealedText = Seal(accountKey, serverId, text);
            lock (Gate)
            {
                if (_accountKey.Length == 0 || !string.Equals(_accountKey, accountKey, StringComparison.Ordinal))
                {
                    return;   // 封完已经换到别的号本子上：这条不该进现在这本
                }

                SortedDictionary<long, string> entries = LoadLocked();
                if (entries.ContainsKey(serverId))
                {
                    return;
                }

                entries[serverId] = sealedText;
                PruneLocked(entries);
                if (!_saveScheduled)
                {
                    _saveScheduled = true;
                    _ = Task.Run(SaveSoonAsync);
                }
            }
        });
    }

    /// <summary>按 server id 取留档原文；没登录、没这条、密文解不开都回 false。</summary>
    public static bool TryGet(long serverId, out string text)
    {
        text = string.Empty;
        if (serverId <= 0)
        {
            return false;
        }

        lock (Gate)
        {
            if (_accountKey.Length == 0)
            {
                return false;
            }

            return LoadLocked().TryGetValue(serverId, out string? sealedText)
                && TryOpen(_accountKey, serverId, sealedText, out text);
        }
    }

    /// <summary>把这批改动落盘（离场/停推送时调，别把最后几条留在内存）。
    /// 整本 JSON 序列化 + 写文件 + 原子替换是磁盘活，调用方在 UI 线程那一拍：挪后台，
    /// 并且排到已经排队的那发存盘之后，免得两发抢同一枚临时文件。</summary>
    public static void Flush()
    {
        _ = Task.Run(SaveAfterQueuedAsync);
    }

    private static async Task SaveAfterQueuedAsync()
    {
        while (Volatile.Read(ref _saveScheduled))
        {
            await Task.Delay(50).ConfigureAwait(false);
        }

        lock (Gate)
        {
            if (!_loaded || _accountKey.Length == 0)
            {
                return;
            }

            SaveLocked();
        }
    }

    private static async Task SaveSoonAsync()
    {
        int gen = Volatile.Read(ref _generation);
        await Task.Delay(SaveDelayMs).ConfigureAwait(false);
        lock (Gate)
        {
            _saveScheduled = false;
            // 这 3 秒里用户点了「清理本地聊天数据」：内存已清空、文件已删，
            // 这一发要是照常 SaveLocked 会把旧原文整本写回来。
            if (gen != Volatile.Read(ref _generation))
            {
                return;
            }

            SaveLocked();
        }
    }

    /// <summary>
    /// 清掉当前账号的撤回留档（设置→消息「清理本地聊天数据」）。
    /// 除了删盘上那份，还要把内存本子清空、作废在飞的延迟写——SaveSoonAsync 睡 3 秒才醒，
    /// 不靠代次挡一下的话，清完没多久原文又被整本写回文件。
    /// </summary>
    public static void ClearAll()
    {
        try
        {
            lock (Gate)
            {
                if (_accountKey.Length == 0)
                {
                    return;
                }

                Interlocked.Increment(ref _generation);
                _entries = null;
                _loaded = false;
                _saveScheduled = false;
                string path = FilePathFor(_accountKey);
                foreach (string file in new[] { path, path + ".tmp" })
                {
                    try
                    {
                        if (File.Exists(file))
                        {
                            File.Delete(file);
                        }
                    }
                    catch
                    {
                        // 删不掉也不把清理动作带失败：界面照常提示完成
                    }
                }
            }
        }
        catch
        {
            // 与其余公开方法同一口径：留档的任何故障都不许影响主链路
        }
    }

    private static SortedDictionary<long, string> LoadLocked()
    {
        if (_loaded)
        {
            return _entries ??= new();
        }

        _loaded = true;
        _entries = new();
        if (_accountKey.Length == 0)
        {
            return _entries;
        }

        string path = FilePathFor(_accountKey);
        try
        {
            if (!File.Exists(path))
            {
                return _entries;
            }

            ImRecallFile? file = JsonSerializer.Deserialize(
                File.ReadAllText(path, Encoding.UTF8), ImRecallJsonContext.Default.ImRecallFile);
            if (file is null
                || file.Version != CurrentVersion
                || !string.Equals(file.Account, _accountKey, StringComparison.Ordinal))
            {
                return _entries;   // 不是这个号的本子：当空本子来，别把别人的原文翻出来
            }

            _entries = file.Messages ?? new();
        }
        catch (JsonException)
        {
            // 文件被改坏：按空本子来，下一次 Remember 会整本重写
        }
        catch
        {
            // 读不出来（IO/权限）就当没有留档，撤回提示照常写"原文已不可见"
        }

        return _entries;
    }

    private static void SaveLocked()
    {
        if (_accountKey.Length == 0)
        {
            return;
        }

        string path = FilePathFor(_accountKey);
        string temp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(FolderPath);
            // 先把本号盘上那份读进来再写：攒盘的后台任务可能在换号之后才醒，
            // 这时 _entries 已被置空——直接用空本子写会把新号盘上那份盖掉。
            var file = new ImRecallFile
            {
                Version = CurrentVersion,
                Account = _accountKey,
                Messages = LoadLocked(),
            };
            string text = JsonSerializer.Serialize(file, ImRecallJsonContext.Default.ImRecallFile);

            // 先写临时文件再原子替换：写到一半掉电也不会留下半截 JSON
            File.WriteAllText(temp, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch
            {
                // 临时文件清不掉也不影响留档本身
            }
        }
    }

    private static string FilePathFor(string accountKey) =>
        Path.Combine(FolderPath, "im-recall." + accountKey + ".json");

    /// <summary>与 <see cref="UsageStore"/> 同口径：uid 的 SHA256 前 16 位，文件名里不摊账号 ID。</summary>
    private static string KeyOf(string uid) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(uid)))[..16];

    private static void PruneLocked(SortedDictionary<long, string> entries)
    {
        int extra = entries.Count - MaxMessages;
        if (extra <= 0)
        {
            return;
        }

        foreach (long serverId in entries.Keys.Take(extra).ToArray())
        {
            entries.Remove(serverId);
        }
    }

    // ===== 逐条封装：AES-256-GCM，钥匙按账号现推、AAD 绑 server id =====

    private static byte[] DeriveKey(string accountKey) =>
        HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            KeyPepper,
            KeySize,
            Encoding.UTF8.GetBytes(accountKey),
            Encoding.UTF8.GetBytes("im|recall"));

    private static byte[] AadFor(string accountKey, long serverId) =>
        Encoding.UTF8.GetBytes("v1|" + accountKey + "|" + serverId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static string Seal(string accountKey, long serverId, string text)
    {
        byte[] plain = Encoding.UTF8.GetBytes(text);
        byte[] packed = new byte[NonceSize + TagSize + plain.Length];

        Span<byte> nonce = packed.AsSpan(0, NonceSize);
        Span<byte> tag = packed.AsSpan(NonceSize, TagSize);
        Span<byte> cipher = packed.AsSpan(NonceSize + TagSize);
        RandomNumberGenerator.Fill(nonce);

        using (var aes = new AesGcm(DeriveKey(accountKey), TagSize))
        {
            aes.Encrypt(nonce, plain, cipher, tag, AadFor(accountKey, serverId));
        }

        return Convert.ToBase64String(packed);
    }

    private static bool TryOpen(string accountKey, long serverId, string sealedText, out string text)
    {
        text = string.Empty;
        byte[] packed;
        try
        {
            packed = Convert.FromBase64String(sealedText);
        }
        catch (FormatException)
        {
            return false;
        }

        if (packed.Length < NonceSize + TagSize)
        {
            return false;
        }

        int size = packed.Length - NonceSize - TagSize;
        byte[] plain = new byte[size];
        try
        {
            using var aes = new AesGcm(DeriveKey(accountKey), TagSize);
            aes.Decrypt(
                packed.AsSpan(0, NonceSize),
                packed.AsSpan(NonceSize + TagSize, size),
                packed.AsSpan(NonceSize, TagSize),
                plain,
                AadFor(accountKey, serverId));
        }
        catch (CryptographicException)
        {
            return false;   // 被改过/挪过位置：这一条丢掉，别的照用
        }

        text = Encoding.UTF8.GetString(plain);
        return text.Length > 0;
    }

    /// <summary>盘上那一份：版本、账号键明文，值全是密文；键是 server id（字符串形式，便于人翻）。</summary>
    internal sealed class ImRecallFile
    {
        public int Version { get; set; } = CurrentVersion;

        public string Account { get; set; } = string.Empty;

        public SortedDictionary<long, string>? Messages { get; set; } = new();
    }
}

/// <summary>源生成序列化（Native AOT 下不用反射）。不缩进：这是逐条密文的本子，没人手改。</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ImRecallStore.ImRecallFile))]
internal sealed partial class ImRecallJsonContext : JsonSerializerContext
{
}
