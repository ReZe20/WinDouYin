using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinDouYin.Service;

/// <summary>
/// 表情包「最近」这一格的本机账本。
///
/// 为什么不走服务端：官方那一对是 <c>POST im/recent/sticker/record</c> + <c>GET .../fetch</c>。
/// 2026-10-28 四轮实测（<c>tools/LoginCheck --recent-record</c>）：record 全收（<c>status_code:0</c>；
/// <c>target</c> 不送就"参数不合法"，填会话 id / <c>douyin_pc</c> / <c>aweme_im</c> 都一样），
/// 可 fetch 永远读不出条目——type=2 只从 <c>null</c> 变成 <c>[]</c>，此外补 <c>target</c>/<c>count</c>/<c>limit</c>、
/// 换 <c>aid=1128/6383</c>、等三秒再读全无变化；连在官方网页版真发一枚之后，我们这边照样读不到，
/// 而手机端压根没有"最近"这一格。所以这一格改成纯本地：**点发送那一下就记，不等服务端回执**。
///
/// 落盘 <c>%LOCALAPPDATA%\WinDouYin\im-recent.&lt;账号键&gt;.json</c>，账号键＝uid 的 SHA256 前 16 位
/// （与 <see cref="UsageStore"/>、<see cref="ImRecallStore"/> 同一套，文件名里不摊账号 ID）。
/// 明文：里面只有表情 id、名字、图址和时间，不含任何身份材料。图址那串是带签名的 CDN 直链
/// （实测 <c>x-expires</c> 约一年后到期）——账本认的是 <b>id</b>，图址只是顺手缓存，免得每次现去收藏/热门里捞。
/// </summary>
public static class ImRecentStickerStore
{
    private const int CurrentVersion = 1;

    /// <summary>面板 4 列，40 枚＝10 行；超出丢最旧那枚。</summary>
    public const int Cap = 40;

    /// <summary>攒一下再写：连发表情时不必每点一次都落一次盘。</summary>
    private const int SaveDelayMs = 1500;

    private static readonly object Gate = new();
    private static readonly string FolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    private static string _accountKey = string.Empty;
    private static List<Entry>? _entries;
    private static bool _loaded;
    private static bool _saveScheduled;
    private static long _revision;

    /// <summary>
    /// 账本内容版本：换号或记一枚就往前走。面板用它判断缓存的整组格子能不能原样复用，
    /// 不必每次开「最近」都重建 BitmapImage 与动图控件。
    /// </summary>
    public static long Revision
    {
        get
        {
            lock (Gate)
            {
                return _revision;
            }
        }
    }

    /// <summary>一枚最近发过的表情包；<see cref="AtUnixMs"/> 只用来排新旧。</summary>
    public sealed record Entry(
        string Id,
        string Name,
        string Uri,
        string Url,
        int Width,
        int Height,
        bool Animated,
        long AtUnixMs,
        string AnimateUrl = "");

    /// <summary>切本子（登录/换号/退出，跟 <see cref="ImRecallStore.SetAccount"/> 一处叫）。
    /// 同一个号重复调是空操作；换号先把旧号没落盘的写掉。uid 空＝没登录，停记并清空。</summary>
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
            _revision++;
        }
    }

    /// <summary>记一枚（点发送那一下调）。同一个 id 顶到最前面，不重复占格。</summary>
    public static void Record(Entry entry)
    {
        lock (Gate)
        {
            if (_accountKey.Length == 0 || entry.Id.Length == 0)
            {
                return;
            }

            EnsureLoaded();
            List<Entry> items = _entries!;
            items.RemoveAll(e => string.Equals(e.Id, entry.Id, StringComparison.Ordinal));
            items.Insert(0, entry);
            if (items.Count > Cap)
            {
                items.RemoveAt(items.Count - 1);
            }

            _revision++;
            ScheduleSaveLocked();
        }
    }

    /// <summary>按"新→旧"给出整本（面板那一格直接吃它）。没登录＝空本。</summary>
    public static IReadOnlyList<Entry> Snapshot()
    {
        lock (Gate)
        {
            if (_accountKey.Length == 0)
            {
                return [];
            }

            EnsureLoaded();
            return [.. _entries!];
        }
    }

    /// <summary>关面板/退出前催一次落盘（与撤回留档同一条路）。</summary>
    public static void Flush()
    {
        lock (Gate)
        {
            if (_accountKey.Length > 0)
            {
                SaveLocked();
            }
        }
    }

    private static void EnsureLoaded()
    {
        if (_loaded || _accountKey.Length == 0)
        {
            return;
        }

        _loaded = true;
        _entries = new List<Entry>();
        string path = FilePathFor(_accountKey);
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            RecentFile? file = JsonSerializer.Deserialize(
                File.ReadAllText(path, Encoding.UTF8), RecentJsonContext.Default.RecentFile);
            if (file is null
                || file.Version != CurrentVersion
                || !string.Equals(file.Account, _accountKey, StringComparison.Ordinal))
            {
                return;   // 不是这个号的本子：当空本子，别把别人的最近翻出来
            }

            _entries = file.Items ?? new List<Entry>();
            if (_entries.Count > Cap)
            {
                _entries.RemoveRange(Cap, _entries.Count - Cap);
            }
        }
        catch
        {
            // 本子读坏了就当没有：下一次点发送会重新攒出来
        }
    }

    private static void ScheduleSaveLocked()
    {
        if (_saveScheduled)
        {
            return;
        }

        _saveScheduled = true;
        string key = _accountKey;
        _ = Task.Run(async () =>
        {
            await Task.Delay(SaveDelayMs);
            lock (Gate)
            {
                _saveScheduled = false;

                // 攒盘的后台任务可能在换号之后才醒：那时 _entries 已是新号的（或还没读），
                // 拿旧号的键去写会盖掉新号那份，所以键对不上就直接放弃这一次。
                if (string.Equals(key, _accountKey, StringComparison.Ordinal))
                {
                    SaveLocked();
                }
            }
        });
    }

    private static void SaveLocked()
    {
        if (_accountKey.Length == 0 || _entries is null)
        {
            return;
        }

        string path = FilePathFor(_accountKey);
        string temp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(FolderPath);
            var file = new RecentFile
            {
                Version = CurrentVersion,
                Account = _accountKey,
                Items = [.. _entries],
            };
            string text = JsonSerializer.Serialize(file, RecentJsonContext.Default.RecentFile);

            // 先写临时文件再原子替换：写到一半断电也不会留下半截 JSON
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
                // 临时文件清不掉也不影响账本本身
            }
        }
    }

    private static string FilePathFor(string accountKey) =>
        Path.Combine(FolderPath, "im-recent." + accountKey + ".json");

    private static string KeyOf(string uid) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(uid)))[..16];

    /// <summary>盘上那一份：版本 + 账号键 + 按新→旧排好的条目。</summary>
    internal sealed class RecentFile
    {
        public int Version { get; set; } = CurrentVersion;

        public string Account { get; set; } = string.Empty;

        public List<Entry>? Items { get; set; } = new();
    }
}

/// <summary>源生成序列化（Native AOT 下不用反射）。不缩进：这本子没人手改。</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ImRecentStickerStore.RecentFile))]
internal sealed partial class RecentJsonContext : JsonSerializerContext
{
}
