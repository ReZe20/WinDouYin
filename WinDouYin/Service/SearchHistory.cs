namespace WinDouYin.Service;

/// <summary>
/// 本机搜索历史：一行一条，新的在前，最多留 20 条，落 <c>%LOCALAPPDATA%\WinDouYin\search_history.txt</c>。
///
/// 官方那本记在浏览器 localStorage 里、按 uid 分账且是加密串；这里只做"本机自用、下次还记得"这一件事，
/// 明文就够——按用户口径，本地数据只要挡得住随手改，不当可信输入，所以不为此上 DPAPI。
/// 也不按账号分：退出登录不会把上一号的搜索词带给下一个号看（同一台机器同一个 Windows 用户）。
/// </summary>
internal static class SearchHistory
{
    private const int Keep = 20;

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin", "search_history.txt");

    /// <summary>读盘（去重、按行序即时间序，新的在前）。文件不在/读不动都按"没有历史"处理。</summary>
    public static List<string> Load()
    {
        var words = new List<string>();
        try
        {
            if (!File.Exists(FilePath))
            {
                return words;
            }

            foreach (string line in File.ReadAllLines(FilePath))
            {
                string word = line.Trim();
                if (word.Length == 0 || words.Contains(word))
                {
                    continue;
                }

                words.Add(word);
                if (words.Count >= Keep)
                {
                    break;
                }
            }
        }
        catch (IOException)
        {
            /* 读不到就当没历史，不拖搜索框 */
        }

        return words;
    }

    /// <summary>记一条：同一个词只留最新那一份，滚出 20 条之外的丢掉。</summary>
    public static void Append(string keyword)
    {
        string word = keyword.Trim();
        if (word.Length == 0)
        {
            return;
        }

        List<string> words = Load();
        words.Remove(word);
        words.Insert(0, word);
        if (words.Count > Keep)
        {
            words.RemoveRange(Keep, words.Count - Keep);
        }

        Save(words);
    }

    public static void Clear() => Save([]);

    private static void Save(List<string> words)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllLines(FilePath, words);
        }
        catch (IOException)
        {
            /* 记不上就不记，别拖搜索 */
        }
    }
}
