using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinDouYin.Service;

/// <summary>
/// 收藏表情包的<b>自定义名称</b>（本机覆写）。
///
/// 为什么只能自己存：服务端这一族压根没有"改名"的口——全站分包里表情族的写口只有
/// <c>im/resource/sticker/collect</c>（收藏/取消，参数只有 sticker_type/action/sticker_ids/sticker_uri/sticker_url）
/// 与 <c>recent/sticker/record</c>；<c>rename/update/set_name</c> 一类只出现在用户备注、账号设置、订单上。
/// 而且 596 枚收藏里 <b>571 枚连 display_name 都是空的</b>（官方网页版同样不显示名字，不是我们没画）。
///
/// 口径钉死：<b>只覆写显示，不动 <c>ImSticker</c> 本体</b>——发出去的消息正文里 <c>display_name</c>
/// 仍走服务端原值，不会把你私下的命名随消息发给对方。
///
/// 记账带图址那一套（不只是 id→名字），为的是<b>「按自己起的名字搜」不依赖任何缓存</b>：搜到就能直接画出来、
/// 直接发出去，不用那枚表情恰好还摆在收藏/热门里。代价是图址是带签名的 CDN 直链（实测约一年后到期），
/// 到期后那一格会画空——账本认的是 <b>id</b>，重新挑一次同一枚就把图址刷新了。
///
/// 落盘 <c>%LOCALAPPDATA%\WinDouYin\im-name.&lt;账号键&gt;.json</c>，账号键＝uid 的 SHA256 前 16 位
/// （与 <see cref="ImRecentStickerStore"/>、<see cref="ImRecallStore"/> 同一套）。明文：
/// 里面只有表情 id、你起的名字和图址，不含任何身份材料。
/// </summary>
public static class ImStickerNameStore
{
    private const int CurrentVersion = 1;

    /// <summary>名字上限：格子下面那行字最宽 68 像素，再长也只是被省略号吃掉，不如一开始就卡住。</summary>
    public const int MaxNameLength = 24;

    /// <summary>攒一下再写：连着给几枚起名时不必每枚都落一次盘。</summary>
    private const int SaveDelayMs = 1500;

    private static readonly object Gate = new();
    private static readonly string FolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    private static string _accountKey = string.Empty;
    private static Dictionary<string, Entry>? _entries;
    private static bool _loaded;
    private static bool _saveScheduled;

    /// <summary>一枚被起了名字的表情包。<see cref="AtUnixMs"/> 只用来排搜索结果的新旧（后改名的先出现）。</summary>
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

    /// <summary>切本子（登录/换号/退出，跟另外两本账一处叫）。同号重复调是空操作；换号先落旧号那份。</summary>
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
        }
    }

    /// <summary>这枚表情有没有被起过名字。空串＝没起过，界面就回落到服务端那份名字。</summary>
    public static string NameOf(string id)
    {
        lock (Gate)
        {
            if (_accountKey.Length == 0 || id.Length == 0)
            {
                return string.Empty;
            }

            EnsureLoaded();
            return _entries!.TryGetValue(id, out Entry? entry) ? entry.Name : string.Empty;
        }
    }

    /// <summary>
    /// 起名字。<paramref name="name"/> 空白＝<b>撤掉覆写</b>（回落到服务端原名）——
    /// 所以右键菜单里只需要一枚按钮，把框清空再确定就是"恢复原名"。
    /// 名字以外那几样是搜到之后要能直接上屏、直接发出去的本体，从 <c>ImSticker</c> 原样带过来。
    /// </summary>
    public static void SetName(Entry entry)
    {
        string trimmed = entry.Name.Trim();
        lock (Gate)
        {
            if (_accountKey.Length == 0 || entry.Id.Length == 0)
            {
                return;
            }

            EnsureLoaded();
            if (trimmed.Length == 0)
            {
                _entries!.Remove(entry.Id);
            }
            else
            {
                _entries![entry.Id] = trimmed.Length > MaxNameLength
                    ? entry with { Name = trimmed[..MaxNameLength] }
                    : entry with { Name = trimmed };
            }

            ScheduleSaveLocked();
        }
    }

    /// <summary>
    /// 按<b>自己起的名字</b>搜（服务端不知道这些名字，所以官方那一发搜不出来）。整本扫，不靠某一格还加载着。
    /// 关键词空白＝不搜（返回空表，免得空词把全部命名都摊上去）。命中的按后改名的先出现排。
    /// </summary>
    public static IReadOnlyList<Entry> Search(string keyword)
    {
        string want = keyword.Trim();
        lock (Gate)
        {
            if (_accountKey.Length == 0 || want.Length == 0)
            {
                return [];
            }

            EnsureLoaded();
            List<Entry> hits = [.. _entries!.Values
                .Where(e => e.Name.Contains(want, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(e => e.AtUnixMs)];
            return hits;
        }
    }

    /// <summary>整本，后改名的在前。</summary>
    public static IReadOnlyList<Entry> Snapshot()
    {
        lock (Gate)
        {
            if (_accountKey.Length == 0)
            {
                return [];
            }

            EnsureLoaded();
            return [.. _entries!.Values.OrderByDescending(e => e.AtUnixMs)];
        }
    }

    /// <summary>关面板/退出前催一次落盘。</summary>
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
        _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        string path = FilePathFor(_accountKey);
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            NameFile? file = JsonSerializer.Deserialize(
                File.ReadAllText(path, Encoding.UTF8), NameJsonContext.Default.NameFile);
            if (file is null
                || file.Version != CurrentVersion
                || !string.Equals(file.Account, _accountKey, StringComparison.Ordinal))
            {
                return;   // 不是这个号的本子：当空本子，别把别人的命名翻出来
            }

            foreach (Entry entry in file.Items ?? [])
            {
                if (entry.Id.Length > 0 && entry.Name.Trim().Length > 0)
                {
                    _entries[entry.Id] = entry with { Name = entry.Name.Trim() };
                }
            }
        }
        catch
        {
            // 本子读坏了就当没有：下一次改名会重新攒出来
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

                // 攒盘的后台任务可能在换号之后才醒：键对不上就放弃这一次，别拿旧号的词盖新号的本子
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
            var file = new NameFile
            {
                Version = CurrentVersion,
                Account = _accountKey,
                Items = [.. _entries.Values.OrderByDescending(e => e.AtUnixMs)],
            };
            string text = JsonSerializer.Serialize(file, NameJsonContext.Default.NameFile);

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
        Path.Combine(FolderPath, "im-name." + accountKey + ".json");

    private static string KeyOf(string uid) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(uid)))[..16];

    /// <summary>盘上那一份：版本 + 账号键 + 命名好的那一叠。</summary>
    internal sealed class NameFile
    {
        public int Version { get; set; } = CurrentVersion;

        public string Account { get; set; } = string.Empty;

        public List<Entry>? Items { get; set; } = [];
    }
}

/// <summary>源生成序列化（Native AOT 下不用反射）。不缩进：这本子没人手改。</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ImStickerNameStore.NameFile))]
internal sealed partial class NameJsonContext : JsonSerializerContext
{
}
