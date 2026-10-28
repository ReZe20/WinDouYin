using System.Security.Cryptography;
using System.Text;

namespace WinDouYin.Service;

/// <summary>本机记下的这条评论/回复的动作状态：赞、踩、以及点之后的赞数。</summary>
public sealed record CommentVoteRecord(bool Liked, bool Buried, int Digg);

/// <summary>
/// 评论赞/踩的本机账，落 <c>%LOCALAPPDATA%\WinDouYin\comment_votes.&lt;uid哈希&gt;.txt</c>。
///
/// 为什么要这本账（2026-10-28 定论，详见 API-MAP 的 comment/digg 那一行）：
/// <c>comment/digg</c> 这一族**服务端一律不回写**——回执 <c>status_code=0</c>，但读回的
/// <c>user_digged/user_buried/digg_count</c> 不动；官方网页自己也一样（同一页面点心形，DOM +1，
/// 刷新回到原值）。写我们照发（哪天平台认了就直接对齐），但界面状态必须自己记住，
/// 否则用户点完赞一刷新就"没点过"，看着像坏了。
///
/// 按 uid 分本：A 号点过的赞不该出现在 B 号眼里。文件明文，只挡"随手改"，不当可信输入。
/// </summary>
internal static class CommentVoteStore
{
    /// <summary>最多记多少条：滚出这个数的最老一条丢掉（评论赞是碎账，400 条够用好些天）。</summary>
    private const int Keep = 400;

    private static readonly string FolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    private static readonly object Gate = new();

    // 缓存的是"哪本账 + 那本账的内容"：换号（uid 变）就重读，不额外做失效策略。
    private static string _cachedUid = string.Empty;
    private static Dictionary<string, CommentVoteRecord> _cache = new(StringComparer.Ordinal);

    /// <summary>记住一次点过的赞/踩（新的在前，同一个 cid 只留最新一份）。</summary>
    public static void Remember(string uid, string awemeId, string cid, bool liked, bool buried, int digg)
    {
        if (awemeId.Length == 0 || cid.Length == 0)
        {
            return;
        }

        lock (Gate)
        {
            List<string> lines = ReadLines(uid);
            string prefix = awemeId + "|" + cid + "|";
            lines.RemoveAll(l => l.StartsWith(prefix, StringComparison.Ordinal));
            lines.Insert(0, prefix + (liked ? "1" : "0") + "|" + (buried ? "1" : "0") + "|" + digg);
            if (lines.Count > Keep)
            {
                lines.RemoveRange(Keep, lines.Count - Keep);
            }

            WriteLines(uid, lines);
            InvalidateLocked();
        }
    }

    /// <summary>
    /// 忘掉一条评论的本机账（删评论之后调用）。账上留着一条已经不存在于服务端的评论没坏处，
    /// 但也没必要——列表里再也不会出现它，攒久了只是本死账。
    /// </summary>
    public static void Forget(string uid, string awemeId, string cid)
    {
        if (awemeId.Length == 0 || cid.Length == 0)
        {
            return;
        }

        lock (Gate)
        {
            List<string> lines = ReadLines(uid);
            string prefix = awemeId + "|" + cid + "|";
            if (lines.RemoveAll(l => l.StartsWith(prefix, StringComparison.Ordinal)) == 0)
            {
                return;     // 本来就没记过，不必重写一遍文件
            }

            WriteLines(uid, lines);
            InvalidateLocked();
        }
    }

    /// <summary>这条评论本机点成什么样了；没记过返回 false。</summary>
    public static bool TryGet(string uid, string awemeId, string cid, out CommentVoteRecord record)
    {
        record = new CommentVoteRecord(false, false, 0);
        if (awemeId.Length == 0 || cid.Length == 0)
        {
            return false;
        }

        lock (Gate)
        {
            EnsureCacheLocked(uid);
            // TryGetValue 没命中时会把 out 写成 null——record 是不可空引用类型，直接递过去就是 CS8601。
            if (!_cache.TryGetValue(Key(awemeId, cid), out CommentVoteRecord? hit) || hit is null)
            {
                return false;
            }

            record = hit;
            return true;
        }
    }

    private static string Key(string awemeId, string cid) => awemeId + "|" + cid;

    private static void EnsureCacheLocked(string uid)
    {
        if (string.Equals(_cachedUid, uid, StringComparison.Ordinal))
        {
            return;
        }

        _cachedUid = uid;
        _cache = new Dictionary<string, CommentVoteRecord>(StringComparer.Ordinal);
        foreach (string line in ReadLines(uid))
        {
            string[] parts = line.Split('|');
            if (parts.Length < 5)
            {
                continue;
            }

            // 新的在前：先落的那条就是最新的一条，后面的同名条目直接跳过
            _cache.TryAdd(Key(parts[0], parts[1]), new CommentVoteRecord(
                parts[2] == "1", parts[3] == "1", int.TryParse(parts[4], out int d) ? d : 0));
        }
    }

    private static void InvalidateLocked()
    {
        _cachedUid = string.Empty;
        _cache = new Dictionary<string, CommentVoteRecord>(StringComparer.Ordinal);
    }

    private static List<string> ReadLines(string uid)
    {
        try
        {
            string path = FilePathFor(uid);
            return File.Exists(path) ? [.. File.ReadAllLines(path)] : [];
        }
        catch (IOException)
        {
            return [];
        }
    }

    private static void WriteLines(string uid, List<string> lines)
    {
        try
        {
            Directory.CreateDirectory(FolderPath);
            File.WriteAllLines(FilePathFor(uid), lines);
        }
        catch (IOException)
        {
            /* 记不上就不记，别拖评论面板 */
        }
    }

    private static string FilePathFor(string uid)
    {
        string key = uid.Length == 0
            ? "anonymous"
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(uid)))[..16];
        return Path.Combine(FolderPath, "comment_votes." + key + ".txt");
    }
}
