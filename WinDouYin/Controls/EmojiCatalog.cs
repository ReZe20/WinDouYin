using System.Text;
using WinDouYin.Contracts;

namespace WinDouYin.Controls;

/// <summary>
/// 官方表情码 → 图。面板、输入框标签、评论正文三处共用同一份表：
/// 面板按 <see cref="IndexOf"/> 记序号，正文按码查图。
/// 表来自 <c>emoji/list</c>（hide=0 的那一套），一次运行只装一次。
/// 盘上留一份 <c>%LOCALAPPDATA%\WinDouYin\emoji_catalog.tsv</c>（码 + 图地址一行一条）：
/// 静态构造时先装盘上那份（零网络、第一帧就出图），网络那份回来再整表覆盖（见 <see cref="Set"/>）。
/// </summary>
internal static class EmojiCatalog
{
    private static List<EmojiItem> _list = [];
    private static Dictionary<string, string> _urls = new(StringComparer.Ordinal);

    private static readonly string CachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinDouYin", "emoji_catalog.tsv");

    /// <summary>盘上那份的指纹（码+地址拼起来）：网络表回来跟它一样就不重写。</summary>
    private static string _diskSignature = string.Empty;

    /// <summary>第一次碰到这张表就把盘上那份装上；读不到就当没有，不挡正文。</summary>
    static EmojiCatalog()
    {
        LoadFromDisk();
    }

    /// <summary>表里现有多少条（0 = 还没取到）。</summary>
    public static int Count => _list.Count;

    public static IReadOnlyList<EmojiItem> List => _list;

    /// <summary>
    /// 装网络表：只在真的拿到东西时替换；与盘上那份不一样才落盘。
    /// 表是面板打开后才异步预取的——晚到时正文里已经按字面量排好的表情码要重排一遍，
    /// 所以这里当场通知 <see cref="EmojiText"/> 把还活着的正文块全部重建（内容一模一样就不动，免得白闪）。
    /// </summary>
    public static void Set(IReadOnlyList<EmojiItem> list)
    {
        if (list.Count == 0)
        {
            return;
        }

        string signature = Signature(list);
        bool same = Count > 0 && signature == Signature(_list);
        Install(list);
        SaveIfChanged(signature);
        if (!same)
        {
            EmojiText.OnCatalogChanged();
        }
    }

    private static void Install(IReadOnlyList<EmojiItem> list)
    {
        _list = [.. list];
        _urls = new Dictionary<string, string>(list.Count, StringComparer.Ordinal);
        foreach (EmojiItem emoji in _list)
        {
            _urls.TryAdd(emoji.Code, emoji.ImageUrl);
        }
    }

    public static int IndexOf(EmojiItem emoji)
    {
        for (int i = 0; i < _list.Count; i++)
        {
            if (_list[i] == emoji)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>序号 → 码（输入框里的透明标签字符靠它还原成发送正文）。</summary>
    public static string CodeAt(int index) =>
        index >= 0 && index < _list.Count ? _list[index].Code : string.Empty;

    public static bool TryGetUrl(string code, out string url) => _urls.TryGetValue(code, out url!);

    /// <summary>读盘上那份（第一行是注释，带抓取时间；损坏的行跳过）。</summary>
    private static void LoadFromDisk()
    {
        try
        {
            if (!File.Exists(CachePath))
            {
                return;
            }

            var list = new List<EmojiItem>();
            foreach (string line in File.ReadLines(CachePath))
            {
                if (line.Length == 0 || line[0] == '#')
                {
                    continue;
                }

                int tab = line.IndexOf('\t');
                if (tab <= 0 || tab >= line.Length - 1)
                {
                    continue;
                }

                list.Add(new EmojiItem(line[..tab], line[(tab + 1)..]));
            }

            if (list.Count == 0)
            {
                return;
            }

            Install(list);
            _diskSignature = Signature(list);
            EmojiText.OnCatalogChanged();   // 极少见：正文块先按字面量排过、表才从盘上到
        }
        catch (IOException)
        {
            // 读不到就当没有，下次网络那份回来补
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void SaveIfChanged(string signature)
    {
        if (signature == _diskSignature)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            var sb = new StringBuilder();
            sb.Append("# fetched ").Append(DateTimeOffset.Now.ToString("O")).Append('\n');
            foreach (EmojiItem emoji in _list)
            {
                sb.Append(emoji.Code).Append('\t').Append(emoji.ImageUrl).Append('\n');
            }

            File.WriteAllText(CachePath, sb.ToString());
            _diskSignature = signature;
        }
        catch (IOException)
        {
            // 写不上就只存内存，下次运行再试
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string Signature(IReadOnlyList<EmojiItem> list)
    {
        var sb = new StringBuilder(list.Count * 64);
        foreach (EmojiItem emoji in list)
        {
            sb.Append(emoji.Code).Append('\t').Append(emoji.ImageUrl).Append('\n');
        }

        return sb.ToString();
    }
}
