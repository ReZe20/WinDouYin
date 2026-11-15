using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using WinDouYin.Contracts;

namespace WinDouYin.Service;

/// <summary>
/// 私信历史消息的本机影子库。当前阶段<b>只写不读</b>：界面仍以服务端为唯一事实源，
/// 这里只把见过的每条消息镜像下来，先把存储形态、账号隔离与全文索引跑通。
///
/// 落盘 <c>%LOCALAPPDATA%\WinDouYin\im-msg.&lt;账号键&gt;.db</c>（消息主库）与
/// <c>im-fts.&lt;账号键&gt;.db</c>（FTS5 派生索引，独立成库、可随时丢弃重建）。
/// 账号键沿用 <see cref="ImRecallStore"/> 的口径：uid 的 SHA256 前 16 位，文件名里不摊账号 ID。
///
/// 为什么是「影子库」而不是主本：抖音服务端有可一直向上翻的历史，本地库只是缓存镜像。
/// 所以不做损坏修复/备份迁移那一套（微信手机端是主本才需要 RepairKit）——
/// <c>integrity_check</c> 挂了直接删库重拉即可；FTS 索引同理可重建。
///
/// 隐私口径：这一步是<b>明文 SQLite + 用户目录 ACL 隔离</b>。FTS 索引里必然要放可搜索的文本，
/// 单独给正文加密又留一份明文索引等于自欺；整库加密（SQLCipher 类）要换 SQLitePCLRaw provider，
/// 在 Native AOT 下是另一笔成本，留到影子库验证完再做。撤回原文仍走 <see cref="ImRecallStore"/>
/// 那份 AES-GCM 留档，不在这里重复存。
///
/// 所有公开方法都吞异常并写 mf.log：影子库任何故障都不许把取数/展示链路带下水。
/// </summary>
public static class ImMessageStore
{
    private const int CurrentVersion = 1;
    private const int TrigramMinChars = 3;

    private static readonly object Gate = new();
    private static readonly string FolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    private static string _accountKey = string.Empty;
    private static bool _schemaReady;
    private static bool _ftsReady;
    private static bool _providerReady;

    /// <summary>一条待落库的消息 + 已经折好的可搜索文本（取数层按消息类型算，Core 不认识私信报文）。</summary>
    public readonly record struct ImRecord(ImMessage Message, string Preview);

    /// <summary>
    /// 搜索命中。<c>SortUs</c> 是**服务端排序序号**（以 2023-01-01 为原点、每条 +10000µs，
    /// 见 ImProto.SortEpochUs），只用来拼锚点那一屏与翻页游标，**绝不能当时间戳**；
    /// 显示时间一律用 <c>TimeMs</c>（Unix 毫秒，来自消息 create_time）。
    /// 早先拿 SortUs/1e6 当 Unix 秒，结果所有命中都显示「2023年1月1日」。
    /// </summary>
    public sealed record Hit(string ConversationId, long ServerId, long SortUs, long TimeMs, string Preview);

    /// <summary>本库已抓过的区间；<c>HasMore</c> 表示服务端那一侧还有更早的没回填。</summary>
    public sealed record Range(string ConversationId, long MinSortUs, long MaxSortUs, bool HasMore, long SyncedAtSeconds);

    // im_message 的列顺序。Read() 与 UpsertSql 必须严格对齐这一串，改一处要同时改另两处。
    private const string Columns = """
        conversation_id, server_id, type, message_type, sender_uid, sender_sec_uid,
        content, time_ms, sort_us, seq, client_message_id, is_mine,
        refer_type, refer_text, refer_sender_uid, refer_sender_sec_uid, refer_sender_name,
        refer_server_id, refer_sort_us, recalled, recall_target_server_id, recall_uid, preview
        """;

    private const string MainSchema = """
        CREATE TABLE IF NOT EXISTS im_message (
            conversation_id TEXT NOT NULL,
            server_id INTEGER NOT NULL,
            type INTEGER NOT NULL,
            message_type INTEGER NOT NULL,
            sender_uid TEXT NOT NULL,
            sender_sec_uid TEXT NOT NULL,
            content TEXT NOT NULL,
            time_ms INTEGER NOT NULL,
            sort_us INTEGER NOT NULL,
            seq INTEGER NOT NULL,
            client_message_id TEXT NOT NULL,
            is_mine INTEGER NOT NULL,
            refer_type INTEGER NOT NULL,
            refer_text TEXT NOT NULL,
            refer_sender_uid TEXT NOT NULL,
            refer_sender_sec_uid TEXT NOT NULL,
            refer_sender_name TEXT NOT NULL,
            refer_server_id INTEGER NOT NULL,
            refer_sort_us INTEGER NOT NULL,
            recalled INTEGER NOT NULL,
            recall_target_server_id INTEGER NOT NULL,
            recall_uid TEXT NOT NULL,
            preview TEXT NOT NULL,
            PRIMARY KEY (conversation_id, server_id)
        );
        CREATE INDEX IF NOT EXISTS ix_im_conv_sort ON im_message(conversation_id, sort_us DESC);
        CREATE INDEX IF NOT EXISTS ix_im_time ON im_message(time_ms DESC);
        CREATE TABLE IF NOT EXISTS im_sync_range (
            conversation_id TEXT PRIMARY KEY,
            min_sort_us INTEGER NOT NULL,
            max_sort_us INTEGER NOT NULL,
            has_more INTEGER NOT NULL,
            synced_at INTEGER NOT NULL
        );
        """;

    // rowid 直接用 server_id：服务端消息 id 全局唯一，撤回/删除按它打补丁时索引也能按 rowid 精确重写。
    // 定位列标 UNINDEXED——它们只用来回填结果，不该被 trigram 切成三字符碎片。
    private const string FtsSchema = """
        CREATE VIRTUAL TABLE IF NOT EXISTS im_fts USING fts5(
            text,
            conversation_id UNINDEXED,
            sort_us UNINDEXED,
            tokenize='trigram'
        );
        """;

    private const string UpsertSql = """
        INSERT INTO im_message(
            conversation_id, server_id, type, message_type, sender_uid, sender_sec_uid,
            content, time_ms, sort_us, seq, client_message_id, is_mine,
            refer_type, refer_text, refer_sender_uid, refer_sender_sec_uid, refer_sender_name,
            refer_server_id, refer_sort_us, recalled, recall_target_server_id, recall_uid, preview)
        VALUES(
            $cid, $sid, $type, $mtype, $uid, $sec,
            $content, $time, $sort, $seq, $cmid, $mine,
            $rtype, $rtext, $ruid, $rsec, $rname,
            $rsid, $rsort, $recalled, $rtarget, $ruid2, $preview)
        ON CONFLICT(conversation_id, server_id) DO UPDATE SET
            type=excluded.type, message_type=excluded.message_type,
            sender_uid=excluded.sender_uid, sender_sec_uid=excluded.sender_sec_uid,
            content=excluded.content, time_ms=excluded.time_ms, sort_us=excluded.sort_us,
            seq=excluded.seq, client_message_id=excluded.client_message_id, is_mine=excluded.is_mine,
            refer_type=excluded.refer_type, refer_text=excluded.refer_text,
            refer_sender_uid=excluded.refer_sender_uid, refer_sender_sec_uid=excluded.refer_sender_sec_uid,
            refer_sender_name=excluded.refer_sender_name, refer_server_id=excluded.refer_server_id,
            refer_sort_us=excluded.refer_sort_us, recalled=excluded.recalled,
            recall_target_server_id=excluded.recall_target_server_id, recall_uid=excluded.recall_uid,
            preview=excluded.preview;
        """;

    // ── 账号与 schema ────────────────────────────────────────────────

    /// <summary>当前有没有挂上账号。没登录时一切写入都是空操作，别把匿名浏览的消息塞进某个号名下。</summary>
    public static bool HasAccount
    {
        get { lock (Gate) { return _accountKey.Length > 0; } }
    }

    /// <summary>
    /// 切换归属（登录/换号/退出时由 FeedService.SyncUsageAccount 统一叫）。
    /// 这里只改钥匙，schema 预热丢后台；真有消息要写时 <see cref="EnsureReady"/> 会在锁内同步补齐，
    /// 所以启动路径不因建表卡 UI，也不会丢掉开头几条。
    /// </summary>
    public static void SetAccount(string uid)
    {
        string key = uid.Length == 0 ? string.Empty : KeyOf(uid);
        lock (Gate)
        {
            if (string.Equals(_accountKey, key, StringComparison.Ordinal))
            {
                return;
            }

            _accountKey = key;
            _schemaReady = false;
            _ftsReady = false;
        }

        if (key.Length > 0)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    lock (Gate)
                    {
                        if (string.Equals(_accountKey, key, StringComparison.Ordinal))
                        {
                            EnsureReady();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log("im-db 预热失败 · " + ex.GetType().Name + " · " + ex.Message);
                }
            });
        }
    }

    /// <summary>
    /// 影子库是后台静默写：播放页还没起来时 <c>MfLog</c> 尚未 Open，Write 是空操作，
    /// 出错会一点痕迹都不留。所以除了 mf.log，另 append 一份独立诊断日志
    /// （只在异常/降级时才有内容，正常路径不产生文件）。
    /// </summary>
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

    private static string MainPath => Path.Combine(FolderPath, "im-msg." + _accountKey + ".db");
    private static string FtsPath => Path.Combine(FolderPath, "im-fts." + _accountKey + ".db");

    /// <summary>与 UsageStore / ImRecallStore 同口径：uid 的 SHA256 前 16 位。</summary>
    private static string KeyOf(string uid) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(uid)))[..16];

    /// <summary>
    /// Native AOT 下不走 Batteries_V2.Init() 那种按程序集探 native provider 的路子，
    /// 直接把 e_sqlite3 钉死，避免 ILC 裁掉反射可达的那几枚类型。调用方必须持 Gate。
    /// </summary>
    private static void EnsureProvider()
    {
        if (_providerReady)
        {
            return;
        }

        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_e_sqlite3());
        _providerReady = true;
    }

    private static SqliteConnection Open(string path)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
        };
        var conn = new SqliteConnection(cs.ToString());
        conn.Open();
        return conn;
    }

    private static void Exec(SqliteConnection conn, string sql, SqliteTransaction? tx = null)
    {
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
    }

    /// <summary>调用方必须持 Gate。</summary>
    private static void EnsureReady()
    {
        if (_schemaReady)
        {
            return;
        }

        if (_accountKey.Length == 0)
        {
            return;
        }

        EnsureProvider();
        Directory.CreateDirectory(FolderPath);

        using (SqliteConnection main = Open(MainPath))
        {
            // journal_mode 会回一行结果，ExecuteScalar 才稳；其余 PRAGMA 用 Exec。
            using (SqliteCommand mode = main.CreateCommand())
            {
                mode.CommandText = "PRAGMA journal_mode=WAL;";
                mode.ExecuteScalar();
            }

            Exec(main, "PRAGMA synchronous=NORMAL;");
            Exec(main, "PRAGMA busy_timeout=5000;");
            Exec(main, "PRAGMA user_version=" + CurrentVersion + ";");
            Exec(main, MainSchema);
        }

        // trigram 是 SQLite 3.34+ 才有的 tokenizer；某些精简编译不带 FTS5。
        // 建不起来就整块降级：消息主库照写，搜索退到 LIKE（见 Search）。
        try
        {
            using SqliteConnection fts = Open(FtsPath);
            using (SqliteCommand mode = fts.CreateCommand())
            {
                mode.CommandText = "PRAGMA journal_mode=WAL;";
                mode.ExecuteScalar();
            }

            Exec(fts, "PRAGMA synchronous=NORMAL;");
            Exec(fts, FtsSchema);
            _ftsReady = true;
        }
        catch (Exception ex)
        {
            _ftsReady = false;
            Log("im-db FTS5/trigram 不可用，搜索回退 LIKE · " + ex.GetType().Name + " · " + ex.Message);
        }

        _schemaReady = true;
    }

    // ── 写 ──────────────────────────────────────────────────────────

    /// <summary>通用写入：推送补推、轮询最新一页这类不带覆盖区间信息的批次。</summary>
    public static void RecordMessages(IReadOnlyList<ImRecord> items) => Write(items, null, 0, 0, false);

    /// <summary>
    /// 历史页写入，顺带记覆盖区间。首屏/向上翻页/2.5 秒轮询都走 Facade.ImMessagesAsync 这一个出口，
    /// 区间合并取「更小的 min、更大的 max」，所以轮询那 50 条不会把已回填的更早区间缩回去。
    /// </summary>
    public static void RecordPage(
        string conversationId, IReadOnlyList<ImRecord> items, long minSortUs, long maxSortUs, bool hasMore) =>
        Write(items, conversationId, minSortUs, maxSortUs, hasMore);

    private static void Write(
        IReadOnlyList<ImRecord> items, string? rangeConversationId,
        long minSortUs, long maxSortUs, bool hasMore)
    {
        if (items.Count == 0)
        {
            return;
        }

        try
        {
            lock (Gate)
            {
                if (_accountKey.Length == 0)
                {
                    return;
                }

                EnsureReady();
                if (!_schemaReady)
                {
                    return;
                }

                using SqliteConnection main = Open(MainPath);
                using SqliteTransaction tx = main.BeginTransaction();
                using SqliteCommand upsert = main.CreateCommand();
                upsert.Transaction = tx;
                upsert.CommandText = UpsertSql;
                AddUpsertParameters(upsert);

                foreach (ImRecord item in items)
                {
                    ImMessage m = item.Message;
                    if (m.ServerId <= 0 || m.ConversationId.Length == 0)
                    {
                        continue;   // 本地占位（还没拿回执）不入库，等正式回执那条
                    }

                    Fill(upsert, m, item.Preview);
                    upsert.ExecuteNonQuery();
                }

                if (rangeConversationId is { Length: > 0 })
                {
                    MarkRangeLocked(main, tx, rangeConversationId, minSortUs, maxSortUs, hasMore);
                }

                tx.Commit();

                if (_ftsReady)
                {
                    WriteFts(items);
                }
            }
        }
        catch (Exception ex)
        {
            Log("im-db 写入失败 · " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private static void AddUpsertParameters(SqliteCommand cmd)
    {
        SqliteParameterCollection p = cmd.Parameters;
        p.Add("$cid", SqliteType.Text);
        p.Add("$sid", SqliteType.Integer);
        p.Add("$type", SqliteType.Integer);
        p.Add("$mtype", SqliteType.Integer);
        p.Add("$uid", SqliteType.Text);
        p.Add("$sec", SqliteType.Text);
        p.Add("$content", SqliteType.Text);
        p.Add("$time", SqliteType.Integer);
        p.Add("$sort", SqliteType.Integer);
        p.Add("$seq", SqliteType.Integer);
        p.Add("$cmid", SqliteType.Text);
        p.Add("$mine", SqliteType.Integer);
        p.Add("$rtype", SqliteType.Integer);
        p.Add("$rtext", SqliteType.Text);
        p.Add("$ruid", SqliteType.Text);
        p.Add("$rsec", SqliteType.Text);
        p.Add("$rname", SqliteType.Text);
        p.Add("$rsid", SqliteType.Integer);
        p.Add("$rsort", SqliteType.Integer);
        p.Add("$recalled", SqliteType.Integer);
        p.Add("$rtarget", SqliteType.Integer);
        p.Add("$ruid2", SqliteType.Text);
        p.Add("$preview", SqliteType.Text);
    }

    private static void Fill(SqliteCommand cmd, ImMessage m, string preview)
    {
        SqliteParameterCollection p = cmd.Parameters;
        p["$cid"].Value = m.ConversationId;
        p["$sid"].Value = m.ServerId;
        p["$type"].Value = m.Type;
        p["$mtype"].Value = m.MessageType;
        p["$uid"].Value = m.SenderUid;
        p["$sec"].Value = m.SenderSecUid;
        p["$content"].Value = m.Content;
        p["$time"].Value = m.TimeMs;
        p["$sort"].Value = m.SortUs;
        p["$seq"].Value = m.Seq;
        p["$cmid"].Value = m.ClientMessageId;
        p["$mine"].Value = m.IsMine ? 1 : 0;
        p["$rtype"].Value = m.ReferType;
        p["$rtext"].Value = m.ReferText;
        p["$ruid"].Value = m.ReferSenderUid;
        p["$rsec"].Value = m.ReferSenderSecUid;
        p["$rname"].Value = m.ReferSenderName;
        p["$rsid"].Value = m.ReferServerId;
        p["$rsort"].Value = m.ReferSortUs;
        p["$recalled"].Value = m.Recalled ? 1 : 0;
        p["$rtarget"].Value = m.RecallTargetServerId;
        p["$ruid2"].Value = m.RecallUid;
        p["$preview"].Value = preview;
    }

    private static void MarkRangeLocked(
        SqliteConnection conn, SqliteTransaction tx,
        string conversationId, long minSortUs, long maxSortUs, bool hasMore)
    {
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO im_sync_range(conversation_id, min_sort_us, max_sort_us, has_more, synced_at)
            VALUES($cid, $min, $max, $more, $now)
            ON CONFLICT(conversation_id) DO UPDATE SET
                min_sort_us = CASE
                    WHEN im_sync_range.min_sort_us = 0 OR ($min > 0 AND $min < im_sync_range.min_sort_us)
                    THEN $min ELSE im_sync_range.min_sort_us END,
                max_sort_us = CASE WHEN $max > im_sync_range.max_sort_us
                    THEN $max ELSE im_sync_range.max_sort_us END,
                has_more = $more,
                synced_at = $now;
            """;
        cmd.Parameters.AddWithValue("$cid", conversationId);
        cmd.Parameters.AddWithValue("$min", minSortUs);
        cmd.Parameters.AddWithValue("$max", maxSortUs);
        cmd.Parameters.AddWithValue("$more", hasMore ? 1 : 0);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.ExecuteNonQuery();
    }

    /// <summary>FTS 是独立库，跨库没法共用一个事务；索引落后一条最多让那条暂时搜不到，可重建。</summary>
    private static void WriteFts(IReadOnlyList<ImRecord> items)
    {
        using SqliteConnection fts = Open(FtsPath);
        using SqliteTransaction tx = fts.BeginTransaction();

        using SqliteCommand del = fts.CreateCommand();
        del.Transaction = tx;
        del.CommandText = "DELETE FROM im_fts WHERE rowid = $sid;";
        del.Parameters.Add("$sid", SqliteType.Integer);

        using SqliteCommand ins = fts.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
            INSERT INTO im_fts(rowid, text, conversation_id, sort_us)
            VALUES($sid, $text, $cid, $sort);
            """;
        ins.Parameters.Add("$sid", SqliteType.Integer);
        ins.Parameters.Add("$text", SqliteType.Text);
        ins.Parameters.Add("$cid", SqliteType.Text);
        ins.Parameters.Add("$sort", SqliteType.Integer);

        foreach (ImRecord item in items)
        {
            ImMessage m = item.Message;
            if (m.ServerId <= 0 || m.ConversationId.Length == 0)
            {
                continue;
            }

            del.Parameters["$sid"].Value = m.ServerId;
            del.ExecuteNonQuery();

            ins.Parameters["$sid"].Value = m.ServerId;
            ins.Parameters["$text"].Value = item.Preview;
            ins.Parameters["$cid"].Value = m.ConversationId;
            ins.Parameters["$sort"].Value = m.SortUs;
            ins.ExecuteNonQuery();
        }

        tx.Commit();
    }

    // ── 读 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 读路径只认已经建好的库：文件不在就直接当「没缓存」，绝不在首屏读盘这一拍同步建表。
    /// 建表交给写入路径 <c>Write</c> 与 <see cref="SetAccount"/> 的后台预热；读写共用
    /// <see cref="Gate"/>，所以等得到锁时库一定是完整的，不会看到建到一半的 schema。
    /// 这里刻意不碰 _schemaReady / _ftsReady：改了会让写入路径跳过建表补救，
    /// 万一磁盘上留着半个空文件，消息就再也写不进去了。
    /// </summary>
    private static bool EnsureReadable(string path)
    {
        if (_accountKey.Length == 0 || !File.Exists(path))
        {
            return false;
        }

        EnsureProvider();   // 打开连接仍要 provider；只钉死 native dll，不建任何表
        return true;
    }

    /// <summary>按会话 + 服务端排序序号游标取一页，返回升序，与 <c>ImMessagePage</c> 同序。
    /// 这里的 sort_us 是相对序号不是时间；真实时间另看 <c>time_ms</c>。</summary>
    public static IReadOnlyList<ImMessage> Page(string conversationId, long beforeSortUs, int count = 50)
    {
        try
        {
            lock (Gate)
            {
                if (!EnsureReadable(MainPath))
                {
                    return [];
                }

                using SqliteConnection conn = Open(MainPath);
                using SqliteCommand cmd = conn.CreateCommand();
                // Columns 那枚原始字符串结尾不带空白，拼接时前导空格必须自己补（少一个就是静默的空结果）。
                cmd.CommandText = "SELECT " + Columns +
                    " FROM im_message WHERE conversation_id = $cid AND ($before = 0 OR sort_us < $before)" +
                    " ORDER BY sort_us DESC LIMIT $n;";
                cmd.Parameters.AddWithValue("$cid", conversationId);
                cmd.Parameters.AddWithValue("$before", beforeSortUs);
                cmd.Parameters.AddWithValue("$n", count);

                var rows = new List<ImMessage>(count);
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read())
                {
                    rows.Add(Read(r));
                }

                rows.Reverse();
                return rows;
            }
        }
        catch (Exception ex)
        {
            Log("im-db 分页读取失败 · " + ex.GetType().Name + " · " + ex.Message);
            return [];
        }
    }

    /// <summary>搜索命中后定位：以 anchor 为中心拼出前后各半屏，而不是拉最新一页再滚。</summary>
    public static IReadOnlyList<ImMessage> Around(
        string conversationId, long anchorSortUs, int before = 25, int after = 25)
    {
        var rows = new List<ImMessage>(before + after);
        try
        {
            lock (Gate)
            {
                if (!EnsureReadable(MainPath))
                {
                    return rows;
                }

                using SqliteConnection conn = Open(MainPath);
                ReadWindow(conn, conversationId, anchorSortUs, before, descending: true, rows);
                ReadWindow(conn, conversationId, anchorSortUs, after, descending: false, rows);
            }
        }
        catch (Exception ex)
        {
            Log("im-db 定位读取失败 · " + ex.GetType().Name + " · " + ex.Message);
        }

        rows.Sort(static (a, b) => a.SortUs.CompareTo(b.SortUs));
        return rows;
    }

    private static void ReadWindow(
        SqliteConnection conn, string conversationId, long anchor, int count, bool descending, List<ImMessage> into)
    {
        string direction = descending
            ? "sort_us <= $anchor ORDER BY sort_us DESC"
            : "sort_us > $anchor ORDER BY sort_us ASC";
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT " + Columns +
            " FROM im_message WHERE conversation_id = $cid AND " + direction + " LIMIT $n;";
        cmd.Parameters.AddWithValue("$cid", conversationId);
        cmd.Parameters.AddWithValue("$anchor", anchor);
        cmd.Parameters.AddWithValue("$n", count);
        using SqliteDataReader r = cmd.ExecuteReader();
        while (r.Read())
        {
            into.Add(Read(r));
        }
    }

    /// <summary>
    /// 搜内容。trigram 按三字符滑窗切，中文没有词边界也能搜「一句话中间的一段」；
    /// 少于 3 字 trigram 回答不了，退回主库 LIKE（这是 QQ NT 那套索引的同一口径）。
    /// <paramref name="conversationId"/> 给了就只搜那一个会话（聊天页顶部的历史搜索），
    /// 不给就是跨会话（列表页那栏）。
    /// </summary>
    public static IReadOnlyList<Hit> Search(string keyword, int limit = 50, string? conversationId = null)
    {
        string kw = keyword.Trim();
        if (kw.Length == 0)
        {
            return [];
        }

        try
        {
            lock (Gate)
            {
                if (!EnsureReadable(MainPath))
                {
                    return [];
                }

                // FTS 索引是独立库；跨进程重启后 _ftsReady 归零，按文件在不在判断。
                // 万一那座库是「FTS5 不可用」降级路径留下的空壳，SearchFts 会抛，
                // 退回 LIKE，别让搜索直接变空。
                if (kw.Length >= TrigramMinChars && (_ftsReady || File.Exists(FtsPath)))
                {
                    try
                    {
                        return AttachTimes(SearchFts(kw, limit, conversationId));
                    }
                    catch (Exception ex)
                    {
                        Log("im-db FTS 查询回退 LIKE · " + ex.GetType().Name + " · " + ex.Message);
                    }
                }

                return AttachTimes(SearchLike(kw, limit, conversationId));
            }
        }
        catch (Exception ex)
        {
            Log("im-db 搜索失败 · " + ex.GetType().Name + " · " + ex.Message);
            return [];
        }
    }

    /// <summary>
    /// 把命中里的真实时间补齐并按它排序。FTS 派生库只存 rowid / 会话 / sort_us / 正文，
    /// 没有 time_ms（索引不该背这些列），所以那一路要回主库按 server_id 批量补一次。
    /// 顺带把两条搜索路径统一成「按真实时间倒序」，不再一条按 sort_us、一条按 time_ms。
    /// </summary>
    private static IReadOnlyList<Hit> AttachTimes(IReadOnlyList<Hit> raw)
    {
        if (raw.Count == 0)
        {
            return raw;
        }

        List<long> missing = raw.Where(static h => h.TimeMs <= 0)
            .Select(static h => h.ServerId).Distinct().ToList();
        var times = new Dictionary<long, long>(missing.Count);
        if (missing.Count > 0)
        {
            try
            {
                using SqliteConnection conn = Open(MainPath);
                using SqliteCommand cmd = conn.CreateCommand();
                var names = new List<string>(missing.Count);
                for (int i = 0; i < missing.Count; i++)
                {
                    string name = "$s" + i;
                    names.Add(name);
                    cmd.Parameters.AddWithValue(name, missing[i]);
                }

                cmd.CommandText = "SELECT server_id, time_ms FROM im_message WHERE time_ms > 0 AND server_id IN ("
                    + string.Join(",", names) + ");";
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read())
                {
                    times[r.GetInt64(0)] = r.GetInt64(1);
                }
            }
            catch (Exception ex)
            {
                Log("im-db 补消息时间失败 · " + ex.GetType().Name + " · " + ex.Message);
            }
        }

        return raw.Select(h => h.TimeMs > 0 ? h : h with { TimeMs = times.GetValueOrDefault(h.ServerId) })
            .OrderByDescending(static h => h.TimeMs)
            .ToArray();
    }

    private static IReadOnlyList<Hit> SearchFts(string keyword, int limit, string? conversationId)
    {
        // 短语查询：整串加双引号，内部的引号翻倍转义，别让用户输入拼进 MATCH 语法。
        string phrase = "\"" + keyword.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        bool scoped = conversationId is { Length: > 0 };
        using SqliteConnection conn = Open(FtsPath);
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT rowid, conversation_id, sort_us, text FROM im_fts"
            + " WHERE im_fts MATCH $q"
            + (scoped ? " AND conversation_id = $cid" : string.Empty)
            + " ORDER BY sort_us DESC LIMIT $n;";
        cmd.Parameters.AddWithValue("$q", phrase);
        cmd.Parameters.AddWithValue("$n", limit);
        if (scoped)
        {
            cmd.Parameters.AddWithValue("$cid", conversationId);
        }

        var hits = new List<Hit>(limit);
        using SqliteDataReader r = cmd.ExecuteReader();
        while (r.Read())
        {
            // FTS 派生库里没有 time_ms，留 0 由 AttachTimes 回主库补
            hits.Add(new Hit(r.GetString(1), r.GetInt64(0), r.GetInt64(2), 0L, r.GetString(3)));
        }

        return hits;
    }

    private static IReadOnlyList<Hit> SearchLike(string keyword, int limit, string? conversationId)
    {
        string escaped = keyword
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
        bool scoped = conversationId is { Length: > 0 };
        using SqliteConnection conn = Open(MainPath);
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT conversation_id, server_id, sort_us, time_ms, preview FROM im_message"
            + " WHERE (content LIKE $k ESCAPE '\\' OR preview LIKE $k ESCAPE '\\')"
            + (scoped ? " AND conversation_id = $cid" : string.Empty)
            + " ORDER BY time_ms DESC LIMIT $n;";
        cmd.Parameters.AddWithValue("$k", "%" + escaped + "%");
        cmd.Parameters.AddWithValue("$n", limit);
        if (scoped)
        {
            cmd.Parameters.AddWithValue("$cid", conversationId);
        }

        var hits = new List<Hit>(limit);
        using SqliteDataReader r = cmd.ExecuteReader();
        while (r.Read())
        {
            hits.Add(new Hit(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4)));
        }

        return hits;
    }

    public static Range? GetRange(string conversationId)
    {
        try
        {
            lock (Gate)
            {
                if (!EnsureReadable(MainPath))
                {
                    return null;
                }

                using SqliteConnection conn = Open(MainPath);
                using SqliteCommand cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT conversation_id, min_sort_us, max_sort_us, has_more, synced_at
                    FROM im_sync_range WHERE conversation_id = $cid;
                    """;
                cmd.Parameters.AddWithValue("$cid", conversationId);
                using SqliteDataReader r = cmd.ExecuteReader();
                return r.Read()
                    ? new Range(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3) != 0, r.GetInt64(4))
                    : null;
            }
        }
        catch (Exception ex)
        {
            Log("im-db 区间读取失败 · " + ex.GetType().Name + " · " + ex.Message);
            return null;
        }
    }

    /// <summary>导出/备份前调：WAL 里的帧落回主库，别只拷 .db（QQ 实测主库能落后 WAL 十几分钟）。</summary>
    public static void Checkpoint()
    {
        try
        {
            lock (Gate)
            {
                if (_accountKey.Length == 0)
                {
                    return;
                }

                // 维护路径同样不建库：下面每个文件都先 File.Exists，没建过就整段跳过。
                EnsureProvider();
                foreach (string path in new[] { MainPath, FtsPath })
                {
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    using SqliteConnection conn = Open(path);
                    using SqliteCommand cmd = conn.CreateCommand();
                    cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    cmd.ExecuteScalar();
                }
            }
        }
        catch (Exception ex)
        {
            Log("im-db checkpoint 失败 · " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private static ImMessage Read(SqliteDataReader r) => new(
        r.GetString(0), r.GetInt64(1), r.GetInt32(2), r.GetInt32(3),
        r.GetString(4), r.GetString(5), r.GetString(6),
        r.GetInt64(7), r.GetInt64(8), r.GetInt64(9), r.GetString(10), r.GetInt64(11) != 0,
        r.GetInt32(12), r.GetString(13), r.GetString(14), r.GetString(15), r.GetString(16),
        r.GetInt64(17), r.GetInt64(18), r.GetInt32(19) != 0, r.GetInt64(20), r.GetString(21));
}
