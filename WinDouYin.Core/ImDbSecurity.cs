using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace WinDouYin.Service;

/// <summary>
/// 本地私信 SQLite 库的加密收口：provider、主密钥、按账号派生密码、存量明文库一次性 rekey。
///
/// 落盘的 <c>im-db.key</c> 不是裸 key，而是 DPAPI(CurrentUser) 包过的密文；主体随机 32B，
/// 另带一枚 16B 盐给 HKDF 用。每个账号的 SQLite 密码 = HKDF-SHA256(主密钥, 盐, 账号键) 的 hex，
/// 所以一个 Windows 用户下能正常用，换用户或离线拷走库都打不开；换号后库也互相不通用。
/// <b>不提供恢复码</b>：key 文件或 DPAPI 上下文丢了，那些库就彻底读不出来。
///
/// 迁移只认文件头：现代 SQLite3MC 加密库的头 16 字节是随机盐，明文库是固定
/// <c>SQLite format 3\0</c>。老明文库显式 <c>PRAGMA rekey</c> 才加密——只设 key/Password
/// 打开明文库并不会把它变成密文。迁移失败时保留原文件、本进程禁用该账号的本地库，不回退明文。
/// </summary>
internal static class ImDbSecurity
{
    private const int KeySize = 32;
    private const int SaltSize = 16;
    private const int MarkerVersion = 1;
    private const string CipherName = "sqleet";

    private static readonly object Gate = new();
    private static readonly string FolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");
    private static readonly string KeyPath = Path.Combine(FolderPath, "im-db.key");

    // DPAPI 的 optionalEntropy 不是秘密，只把这份密文和别的 dpapi blob 区分开。
    private static readonly byte[] Entropy = SHA256.HashData(
        Encoding.UTF8.GetBytes("WinDouYin.ImDb.v1|dpapi-entropy"));

    private static readonly byte[] PlainHeader = "SQLite format 3\0"u8.ToArray();

    private static readonly HashSet<string> Disabled = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Ready = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> Passwords = new(StringComparer.Ordinal);

    /// <summary>图片缓存等旁路用途的子密钥：同一份主密钥按用途派生，算一次就缓存。</summary>
    private static readonly Dictionary<string, byte[]> Subkeys = new(StringComparer.Ordinal);

    private static bool _providerReady;
    private static byte[]? _masterKey;
    private static byte[]? _salt;
    private static string _lastError = string.Empty;

    /// <summary>最近一次密钥/迁移失败的简短原因；正常路径为空。给上层提示用，不写具体 key。</summary>
    public static string LastError
    {
        get { lock (Gate) { return _lastError; } }
    }

    /// <summary>provider 必须显式钉死：AOT 下靠反射按程序集探 native provider 会被裁掉。</summary>
    private static void EnsureProvider()
    {
        if (_providerReady)
        {
            return;
        }

        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3mc());
        _providerReady = true;
    }

    /// <summary>统一清池。加密库和明文库共用 M.D.S 的全局连接池，迁移/清库前都要放掉旧句柄。</summary>
    public static void ClearAllPools()
    {
        lock (Gate)
        {
            EnsureProvider();
            SqliteConnection.ClearAllPools();
        }
    }

    /// <summary>
    /// 业务侧统一从这里开连接。首次碰到某个账号时先完成一次性迁移；迁移失败的账号
    /// 本进程后续所有开关库都直接抛 <see cref="UnavailableException"/>，绝不降级成明文写。
    /// </summary>
    public static SqliteConnection Open(string path, string accountKey)
    {
        if (accountKey.Length == 0)
        {
            throw new ArgumentException("账号键不能为空", nameof(accountKey));
        }

        SqliteConnectionStringBuilder cs;
        lock (Gate)
        {
            // 迁移/派生只在首次碰到账号时做；conn.Open() 本身不占全局锁，避免进入聊天时
            // Page/GetRange/影子写几路开库互相排队。
            EnsureAccountReadyLocked(accountKey);
            cs = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = true,
                Password = PasswordOfLocked(accountKey),
            };
        }

        var conn = new SqliteConnection(cs.ToString());
        conn.Open();
        return conn;
    }

    private static void EnsureAccountReadyLocked(string accountKey)
    {
        if (Disabled.Contains(accountKey))
        {
            throw new UnavailableException(_lastError);
        }

        if (Ready.Contains(accountKey))
        {
            return;
        }

        try
        {
            EnsureProvider();
            EnsureKeyLocked();

            string[] paths =
            [
                Path.Combine(FolderPath, "im-msg." + accountKey + ".db"),
                Path.Combine(FolderPath, "im-fts." + accountKey + ".db"),
                Path.Combine(FolderPath, "im-conv." + accountKey + ".db"),
            ];

            // marker 在、但盘上又冒出明文库（例如旧备份覆盖回来）时也要再迁一次，
            // 不能因为有 marker 就跳过，否则后面用密码打开明文库必然失败。
            bool anyPlain = paths.Any(p => File.Exists(p) && LooksPlaintext(p));
            if (!paths.Any(File.Exists) || (HasValidMarker(accountKey) && !anyPlain))
            {
                Ready.Add(accountKey);
                return;
            }

            // 清掉可能还握着明文连接的池，免得 rekey 撞句柄。
            SqliteConnection.ClearAllPools();
            string password = PasswordOfLocked(accountKey);

            foreach (string path in paths)
            {
                if (!File.Exists(path) || !LooksPlaintext(path))
                {
                    continue;   // 空文件跳过；非明文头交给后面的加密打开校验
                }

                EncryptPlainDatabase(path, password);
            }

            // 逐个校验：任何一个库既不像明文又不能用密码读，就当迁移失败，不写 marker。
            foreach (string path in paths)
            {
                if (File.Exists(path) && !CanOpenEncrypted(path, password))
                {
                    throw new UnavailableException("加密库校验失败 · " + Path.GetFileName(path));
                }
            }

            WriteMarker(accountKey);
            Ready.Add(accountKey);
        }
        catch (Exception ex)
        {
            _lastError = "本地库加密不可用 · " + ex.GetType().Name + " · " + ex.Message;
            Disabled.Add(accountKey);
            throw new UnavailableException(_lastError, ex);
        }
    }

    private static void EncryptPlainDatabase(string path, string password)
    {
        using (SqliteConnection conn = OpenRaw(path, password: null))
        {
            // rekey 会重建整库页；先 checkpoint 再退出 WAL，别让日志里的旧明文页在半路回放。
            Exec(conn, "PRAGMA wal_checkpoint(TRUNCATE);", scalar: true);
            Exec(conn, "PRAGMA journal_mode=DELETE;", scalar: true);
            Exec(conn, "PRAGMA rekey='" + password + "';");
        }

        if (LooksPlaintext(path) || !CanOpenEncrypted(path, password))
        {
            throw new UnavailableException("明文库 rekey 失败 · " + Path.GetFileName(path));
        }
    }

    private static bool CanOpenEncrypted(string path, string password)
    {
        try
        {
            using SqliteConnection conn = OpenRaw(path, password);
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master;";
            cmd.ExecuteScalar();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static SqliteConnection OpenRaw(string path, string? password)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,   // 迁移路径不进池，避免把明文句柄留给后面的业务连接
        };
        if (!string.IsNullOrEmpty(password))
        {
            cs.Password = password;
        }

        var conn = new SqliteConnection(cs.ToString());
        conn.Open();
        return conn;
    }

    private static void Exec(SqliteConnection conn, string sql, bool scalar = false)
    {
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        if (scalar)
        {
            cmd.ExecuteScalar();
        }
        else
        {
            cmd.ExecuteNonQuery();
        }
    }

    private static bool LooksPlaintext(string path)
    {
        try
        {
            using FileStream fs = File.OpenRead(path);
            Span<byte> head = stackalloc byte[PlainHeader.Length];
            return fs.Read(head) == head.Length && head.SequenceEqual(PlainHeader);
        }
        catch
        {
            return false;
        }
    }

    // key / marker 都用三行纯文本，不走 System.Text.Json：Core 标了 IsTrimmable，
    // 反射序列化会在 AOT 下摇掉类型；这里的结构简单到没必要上 source generator。
    private static void EnsureKeyLocked()
    {
        if (_masterKey is not null && _salt is not null)
        {
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new UnavailableException("本地库加密只支持 Windows");
        }

        Directory.CreateDirectory(FolderPath);
        if (File.Exists(KeyPath))
        {
            string[] lines;
            try
            {
                lines = File.ReadAllLines(KeyPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new UnavailableException("密钥文件读不出来 · " + ex.Message, ex);
            }

            if (lines.Length != 3 || lines[0] != "v" + MarkerVersion
                || lines[1].Length != SaltSize * 2 || lines[2].Length == 0)
            {
                throw new UnavailableException("密钥文件版本不对或已损坏");
            }

            byte[] protectedKey;
            try
            {
                protectedKey = Convert.FromBase64String(lines[2]);
            }
            catch (FormatException ex)
            {
                throw new UnavailableException("密钥文件不是合法 Base64", ex);
            }

            try
            {
#pragma warning disable CA1416 // 上面已确认 Windows；Core 多档共用但 Uno 档账号键为空不会进来
                _masterKey = ProtectedData.Unprotect(protectedKey, Entropy, DataProtectionScope.CurrentUser);
#pragma warning restore CA1416
                _salt = Convert.FromHexString(lines[1]);
            }
            catch (CryptographicException ex)
            {
                throw new UnavailableException("DPAPI 解不开主密钥（换用户/重置配置？）", ex);
            }
            catch (FormatException ex)
            {
                throw new UnavailableException("密钥盐不是合法 hex", ex);
            }

            if (_masterKey.Length != KeySize || _salt.Length != SaltSize)
            {
                throw new UnavailableException("密钥材料长度不对");
            }

            return;
        }

        byte[] master = RandomNumberGenerator.GetBytes(KeySize);
        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        byte[] blob;
#pragma warning disable CA1416 // 同上：Windows-only DPAPI
        blob = ProtectedData.Protect(master, Entropy, DataProtectionScope.CurrentUser);
#pragma warning restore CA1416
        string tmp = KeyPath + ".tmp";
        File.WriteAllLines(tmp,
        [
            "v" + MarkerVersion,
            Convert.ToHexStringLower(salt),
            Convert.ToBase64String(blob),
        ]);
        File.Move(tmp, KeyPath, overwrite: true);
        _masterKey = master;
        _salt = salt;
    }

    /// <summary>
    /// 从主密钥派生一枚用途子密钥（图片缓存用）：不落盘，换用户/丢 key 同样不可恢复。
    /// 与数据库密码分开 info，图片缓存和聊天库互不通用。
    /// </summary>
    internal static byte[] DeriveSubkey(string purpose)
    {
        lock (Gate)
        {
            if (Subkeys.TryGetValue(purpose, out byte[]? cached))
            {
                return cached;
            }

            EnsureKeyLocked();
            byte[] derived = HKDF.DeriveKey(
                HashAlgorithmName.SHA256, _masterKey!, KeySize, _salt!,
                Encoding.UTF8.GetBytes("WinDouYin.Image.v1|" + purpose));
            Subkeys[purpose] = derived;
            return derived;
        }
    }

    private static string PasswordOfLocked(string accountKey)
    {
        if (Passwords.TryGetValue(accountKey, out string? cached))
        {
            return cached;
        }

        EnsureKeyLocked();
        byte[] info = Encoding.UTF8.GetBytes("WinDouYin.ImDb.v1|" + accountKey);
        byte[] derived = HKDF.DeriveKey(
            HashAlgorithmName.SHA256, _masterKey!, KeySize, _salt!, info);
        string password = Convert.ToHexStringLower(derived);
        Passwords[accountKey] = password;
        return password;
    }

    private static string MarkerPath(string accountKey) =>
        Path.Combine(FolderPath, "im-enc." + accountKey + ".marker");

    private static bool HasValidMarker(string accountKey)
    {
        try
        {
            string[] lines = File.ReadAllLines(MarkerPath(accountKey));
            return lines.Length == 3 && lines[0] == "v" + MarkerVersion
                && lines[1] == CipherName && long.TryParse(lines[2], out _);
        }
        catch
        {
            return false;
        }
    }

    private static void WriteMarker(string accountKey)
    {
        string path = MarkerPath(accountKey);
        string tmp = path + ".tmp";
        File.WriteAllLines(tmp,
        [
            "v" + MarkerVersion,
            CipherName,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(),
        ]);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>迁移失败是致命的本机库故障：调用方吞掉异常当「没有本地缓存」，但不会写明文。</summary>
    public sealed class UnavailableException : Exception
    {
        public UnavailableException(string message) : base(message) { }

        public UnavailableException(string message, Exception inner) : base(message, inner) { }
    }
}
