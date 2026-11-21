using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using WinDouYin.Contracts;

namespace WinDouYin.Service;

/// <summary>
/// 会话列表的本机快照：备注名（<c>Title</c>）/ 原始昵称（<c>Nickname</c>）/ 头像 / 最后一条摘要 /
/// 时间 / 未读 / 火花 / 成员表 / 群成员上限与设置，冷启动先铺这一份，远端那一版到了再整份覆盖。
///
/// 与 <see cref="ImMessageStore"/> 同一套口径：落盘
/// <c>%LOCALAPPDATA%\WinDouYin\im-conv.&lt;账号键&gt;.db</c>，账号键是 uid 的 SHA256 前 16 位
/// （文件名里不摊账号 ID）；只是缓存镜像，服务端才是事实源，坏了删库重拉即可。
/// 与消息库一样整库加密：主密钥 DPAPI 保护、每账号独立派生密码，provider 和迁移都收在
/// <see cref="ImDbSecurity"/>。所有公开方法吞异常并写 mf.log：快照任何故障都不许把
/// "打开消息面板"这条链路带下水。
///
/// 为什么不跟消息挤一个库：会话是「整份替换」的元数据（几十行），消息是「增量 upsert」的大宗数据。
/// 分成两个文件，重写快照不会去抢消息库的写锁，删快照也碰不到消息。
///
/// <c>Ticket</c> 也一起存：它是打开会话拉消息要带的凭据，可能已经过期——但这一份只用于
/// 第一帧上屏，远端那版回来就会换新；过期了最坏是点开那一发失败再点一次。
/// </summary>
public static class ImConversationStore
{
    private static readonly object Gate = new();
    private static readonly string FolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    // 成员表与火花要整块塞进一列。用 ASCII 的单元/记录分隔符拼，正常昵称里不会出现这两个字符。
    private const char UnitSep = '\u001e';
    private const char RecordSep = '\u001f';

    private static string _accountKey = string.Empty;

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS im_conversation (
            ordinal INTEGER NOT NULL,
            id TEXT NOT NULL PRIMARY KEY,
            short_id INTEGER NOT NULL,
            type INTEGER NOT NULL,
            title TEXT NOT NULL,
            avatar_url TEXT NOT NULL,
            preview TEXT NOT NULL,
            last_time_ms INTEGER NOT NULL,
            last_sort_us INTEGER NOT NULL,
            ticket TEXT NOT NULL,
            unread INTEGER NOT NULL,
            peer_uid TEXT NOT NULL,
            peer_sec_uid TEXT NOT NULL,
            badge_count INTEGER NOT NULL,
            read_index_v2 INTEGER NOT NULL,
            nickname TEXT NOT NULL,
            member_limit INTEGER NOT NULL,
            member_count INTEGER NOT NULL,
            is_muted INTEGER NOT NULL,
            is_pinned INTEGER NOT NULL,
            my_role INTEGER NOT NULL,
            members TEXT NOT NULL,
            streak TEXT NOT NULL,
            saved_at INTEGER NOT NULL
        );
        """;

    public static bool HasAccount
    {
        get { lock (Gate) { return _accountKey.Length > 0; } }
    }

    /// <summary>
    /// 切换归属（登录/换号/退出时由 FeedService.SyncUsageAccount 统一叫）。
    /// 只改钥匙；建表留给写入路径，读路径按文件在不在判断，别在打开面板那一拍同步建库。
    /// </summary>
    public static void SetAccount(string uid)
    {
        string key = uid.Length == 0 ? string.Empty : KeyOf(uid);
        lock (Gate)
        {
            _accountKey = key;
        }
    }

    /// <summary>
    /// 整份替换。远端每拉到一版就写一次：几十行的 DELETE + INSERT 在一个事务里，
    /// 中途崩了要么旧版要么新版，不会留下半张表。
    /// <para>
    /// <paramref name="uid"/> 是取这一版时的账号。落盘前要跟当前归属对一次：换号恰好撞上
    /// 一发还在飞的补资料时，不能把上一个号的会话写进新号的文件（那是跨号泄露）。
    /// 对不上就整份丢弃——新号下一发 init 自己会写。
    /// </para>
    /// </summary>
    public static void Save(IReadOnlyList<ImConversation> list, string uid)
    {
        if (list.Count == 0 || uid.Length == 0)
        {
            return;
        }

        try
        {
            lock (Gate)
            {
                if (!string.Equals(KeyOf(uid), _accountKey, StringComparison.Ordinal))
                {
                    return;   // 期间换过号（或已退出）：这一版不属于当前账号
                }

                Directory.CreateDirectory(FolderPath);
                using SqliteConnection conn = Open(PathOf(_accountKey));
                EnsureSchema(conn);

                using SqliteTransaction tx = conn.BeginTransaction();
                Exec(conn, "DELETE FROM im_conversation;", tx);

                using SqliteCommand cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT OR REPLACE INTO im_conversation (
                        ordinal, id, short_id, type, title, avatar_url, preview, last_time_ms,
                        last_sort_us, ticket, unread, peer_uid, peer_sec_uid, badge_count,
                        read_index_v2, nickname, member_limit, member_count, is_muted,
                        is_pinned, my_role, members, streak, saved_at)
                    VALUES ($ordinal, $id, $short, $type, $title, $avatar, $preview, $time,
                        $sort, $ticket, $unread, $peer, $peerSec, $badge,
                        $readV2, $nickname, $memberLimit, $memberCount, $isMuted,
                        $isPinned, $myRole, $members, $streak, $savedAt);
                    """;
                SqliteParameter pOrdinal = cmd.Parameters.Add("$ordinal", SqliteType.Integer);
                SqliteParameter pId = cmd.Parameters.Add("$id", SqliteType.Text);
                SqliteParameter pShort = cmd.Parameters.Add("$short", SqliteType.Integer);
                SqliteParameter pType = cmd.Parameters.Add("$type", SqliteType.Integer);
                SqliteParameter pTitle = cmd.Parameters.Add("$title", SqliteType.Text);
                SqliteParameter pAvatar = cmd.Parameters.Add("$avatar", SqliteType.Text);
                SqliteParameter pPreview = cmd.Parameters.Add("$preview", SqliteType.Text);
                SqliteParameter pTime = cmd.Parameters.Add("$time", SqliteType.Integer);
                SqliteParameter pSort = cmd.Parameters.Add("$sort", SqliteType.Integer);
                SqliteParameter pTicket = cmd.Parameters.Add("$ticket", SqliteType.Text);
                SqliteParameter pUnread = cmd.Parameters.Add("$unread", SqliteType.Integer);
                SqliteParameter pPeer = cmd.Parameters.Add("$peer", SqliteType.Text);
                SqliteParameter pPeerSec = cmd.Parameters.Add("$peerSec", SqliteType.Text);
                SqliteParameter pBadge = cmd.Parameters.Add("$badge", SqliteType.Integer);
                SqliteParameter pReadV2 = cmd.Parameters.Add("$readV2", SqliteType.Integer);
                SqliteParameter pNickname = cmd.Parameters.Add("$nickname", SqliteType.Text);
                SqliteParameter pMemberLimit = cmd.Parameters.Add("$memberLimit", SqliteType.Integer);
                SqliteParameter pMemberCount = cmd.Parameters.Add("$memberCount", SqliteType.Integer);
                SqliteParameter pIsMuted = cmd.Parameters.Add("$isMuted", SqliteType.Integer);
                SqliteParameter pIsPinned = cmd.Parameters.Add("$isPinned", SqliteType.Integer);
                SqliteParameter pMyRole = cmd.Parameters.Add("$myRole", SqliteType.Integer);
                SqliteParameter pMembers = cmd.Parameters.Add("$members", SqliteType.Text);
                SqliteParameter pStreak = cmd.Parameters.Add("$streak", SqliteType.Text);
                SqliteParameter pSavedAt = cmd.Parameters.Add("$savedAt", SqliteType.Integer);

                pSavedAt.Value = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                for (int i = 0; i < list.Count; i++)
                {
                    ImConversation c = list[i];
                    pOrdinal.Value = i;
                    pId.Value = c.Id;
                    pShort.Value = c.ShortId;
                    pType.Value = c.Type;
                    pTitle.Value = c.Title;
                    pAvatar.Value = c.AvatarUrl;
                    pPreview.Value = c.Preview;
                    pTime.Value = c.LastTimeMs;
                    pSort.Value = c.LastSortUs;
                    pTicket.Value = c.Ticket;
                    pUnread.Value = c.Unread;
                    pPeer.Value = c.PeerUid;
                    pPeerSec.Value = c.PeerSecUid;
                    pBadge.Value = c.BadgeCount;
                    pReadV2.Value = c.ReadIndexV2;
                    pNickname.Value = c.Nickname;
                    pMemberLimit.Value = c.MemberLimit;
                    pMemberCount.Value = c.MemberCount;
                    pIsMuted.Value = c.IsMuted ? 1 : 0;
                    pIsPinned.Value = c.IsPinned ? 1 : 0;
                    pMyRole.Value = c.MyRole;
                    pMembers.Value = EncodeMembers(c.Members);
                    pStreak.Value = EncodeStreak(c.Streak);
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
            }
        }
        catch (Exception ex)
        {
            Log("im-conv 写快照失败 · " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>
    /// 读快照。文件或表不在就是「没存过」，回空——绝不在首屏这一拍建库。
    /// 顺序按落盘时的 <c>ordinal</c>，也就是服务端给的那版顺序。
    /// </summary>
    public static IReadOnlyList<ImConversation> Load()
    {
        try
        {
            lock (Gate)
            {
                if (_accountKey.Length == 0)
                {
                    return [];
                }

                string path = PathOf(_accountKey);
                if (!File.Exists(path))
                {
                    return [];
                }

                using SqliteConnection conn = Open(path);
                if (!HasTable(conn))
                {
                    return [];
                }

                EnsureSchema(conn);

                using SqliteCommand cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT id, short_id, type, title, avatar_url, preview, last_time_ms, last_sort_us,
                           ticket, unread, peer_uid, peer_sec_uid, badge_count, read_index_v2,
                           nickname, member_limit, member_count, is_muted, is_pinned, my_role,
                           members, streak
                    FROM im_conversation ORDER BY ordinal;
                    """;

                var list = new List<ImConversation>();
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read())
                {
                    list.Add(new ImConversation(
                        r.GetString(0),
                        r.GetInt64(1),
                        r.GetInt32(2),
                        r.GetString(3),
                        r.GetString(4),
                        r.GetString(5),
                        r.GetInt64(6),
                        r.GetInt64(7),
                        r.GetString(8),
                        r.GetInt32(9),
                        r.GetString(10),
                        r.GetString(11),
                        r.GetInt32(12),
                        r.GetInt64(13),
                        DecodeMembers(r.GetString(20)),
                        DecodeStreak(r.GetString(21)),
                        r.GetString(14),
                        r.GetInt32(15),
                        r.GetInt32(16),
                        r.GetInt32(17) != 0,
                        r.GetInt32(18) != 0,
                        r.GetInt32(19)));
                }

                return list;
            }
        }
        catch (Exception ex)
        {
            Log("im-conv 读快照失败 · " + ex.GetType().Name + " · " + ex.Message);
            return [];
        }
    }

    /// <summary>
    /// 清掉当前账号的会话列表快照（设置→消息「清理本地聊天数据」）。
    /// 与消息库同一口径：Open 带 Pooling=true，先用 ClearAllPools 把池里握着的句柄放掉，
    /// 再连 .db-wal / .db-shm 一起删——只删 .db 的话 SQLite 会回放孤儿 WAL，旧列表又回来。
    /// 下一发 init 会重写这一份，所以不需要在这里建空库。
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

                ImDbSecurity.ClearAllPools();
                string path = PathOf(_accountKey);
                foreach (string suffix in new[] { string.Empty, "-wal", "-shm", "-journal" })
                {
                    string file = path + suffix;
                    try
                    {
                        if (File.Exists(file))
                        {
                            File.Delete(file);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log("im-conv 清理删文件失败 · " + Path.GetFileName(file) + " · " + ex.Message);
                    }
                }

                Log("im-conv 已清理 · 账号 " + _accountKey);
            }
        }
        catch (Exception ex)
        {
            Log("im-conv 清理失败 · " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private static string PathOf(string key) => Path.Combine(FolderPath, "im-conv." + key + ".db");

    private static string KeyOf(string uid) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(uid)))[..16];

    private static bool HasTable(SqliteConnection conn)
    {
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='im_conversation';";
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }

    /// <summary>
    /// 建表 / 给旧库补列。会话快照只是缓存，但旧库里已经有会话身份与成员表，
    /// 不能为了加几格元数据就整份丢掉；缺的列按 0 补齐，下一次远端 init 会写新值。
    /// </summary>
    private static void EnsureSchema(SqliteConnection conn)
    {
        Exec(conn, Schema);

        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (SqliteCommand cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA table_info(im_conversation);";
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
            {
                columns.Add(r.GetString(1));
            }
        }

        AddColumn(conn, columns, "member_limit", "INTEGER NOT NULL DEFAULT 0");
        AddColumn(conn, columns, "member_count", "INTEGER NOT NULL DEFAULT 0");
        AddColumn(conn, columns, "is_muted", "INTEGER NOT NULL DEFAULT 0");
        AddColumn(conn, columns, "is_pinned", "INTEGER NOT NULL DEFAULT 0");
        AddColumn(conn, columns, "my_role", "INTEGER NOT NULL DEFAULT 0");
    }

    private static void AddColumn(SqliteConnection conn, HashSet<string> columns, string name, string declaration)
    {
        if (columns.Add(name))
        {
            Exec(conn, $"ALTER TABLE im_conversation ADD COLUMN {name} {declaration};");
        }
    }

    private static SqliteConnection Open(string path) => ImDbSecurity.Open(path, _accountKey);

    private static void Exec(SqliteConnection conn, string sql, SqliteTransaction? tx = null)
    {
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string EncodeMembers(IReadOnlyList<ImMember>? members) =>
        members is not { Count: > 0 }
            ? string.Empty
            : string.Join(RecordSep, members.Select(
                static m => m.Uid + UnitSep + m.SecUid + UnitSep + m.Role
                    + UnitSep + m.SortOrder + UnitSep + m.Alias));

    private static IReadOnlyList<ImMember>? DecodeMembers(string raw)
    {
        if (raw.Length == 0)
        {
            return null;
        }

        string[] parts = raw.Split(RecordSep);
        var list = new List<ImMember>(parts.Length);
        foreach (string part in parts)
        {
            string[] fields = part.Split(UnitSep);
            if (fields.Length < 2 || fields[0].Length == 0)
            {
                continue;
            }

            if (fields.Length >= 4
                && int.TryParse(fields[2], out int role4)
                && long.TryParse(fields[3], out long sort4))
            {
                string alias = fields.Length > 4
                    ? string.Join(UnitSep, fields.Skip(4))
                    : string.Empty;
                list.Add(new ImMember(fields[0], fields[1], role4, sort4, alias));
            }
            else if (fields.Length >= 3 && int.TryParse(fields[2], out int role3))
            {
                list.Add(new ImMember(fields[0], fields[1], role3));
            }
            else
            {
                list.Add(new ImMember(fields[0], fields[1]));
            }
        }

        return list.Count > 0 ? list : null;
    }

    private static string EncodeStreak(ImStreak? streak) => streak is null
        ? string.Empty
        : string.Join(RecordSep, streak.Days, streak.Level, streak.State, streak.Text, streak.Label ? 1 : 0);

    private static ImStreak? DecodeStreak(string raw)
    {
        if (raw.Length == 0)
        {
            return null;
        }

        string[] parts = raw.Split(RecordSep);
        if (parts.Length < 5
            || !int.TryParse(parts[0], out int days)
            || !int.TryParse(parts[2], out int state))
        {
            return null;
        }

        return new ImStreak(days, parts[1], state, parts[3], parts[4] == "1");
    }

    private static void Log(string line)
    {
        MfLog.Write(line);
        try
        {
            Directory.CreateDirectory(FolderPath);
            File.AppendAllText(
                Path.Combine(FolderPath, "im-db.log"),
                DateTime.Now.ToString("HH:mm:ss.fff") + " " + line + Environment.NewLine);
        }
        catch
        {
            // 日志写不进也不许把调用方带下水
        }
    }
}
