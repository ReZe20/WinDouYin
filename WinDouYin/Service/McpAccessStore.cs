using System.Text.Json;
using WinDouYin.Contracts;

namespace WinDouYin.Service;

/// <summary>接入账本里的一行（形状由 WinDouYin.Mcp 的 McpAccessRegistry 写）。</summary>
internal sealed record McpAccessEntry(
    string Key,
    string Name,
    string Version,
    // 这一行勾中的能力分组（见 McpCapabilities）；空表 = 全挡。旧文件里只有 Permission 一列时按映射翻一次。
    IReadOnlyList<string> Capabilities,
    long FirstSeenUnix,
    long LastSeenUnix,
    int Sessions,
    int Calls,
    string LastTool,
    string LastUid,
    // LastProfile 只是盘上的诊断 leftovers（全局能力档位删掉了，界面上不再摆）；
    // Account 是用户给这条接入钉的账号 uid，空串 = 跟随本机当前账号。
    string LastProfile,
    string Account);

/// <summary>
/// 设置页读的接入账本：<c>%LOCALAPPDATA%\WinDouYin\mcp-access.json</c>。
/// 每个 AI 客户端各拉一枚 MCP 进程，记录由那些进程写；这里只读记录，写回用户挑的能力与账号、以及"移除"。
/// 读-改-写与 MCP 端共用同一把进程间锁（同名互斥体），整档临时文件替换，避免两边同时写把对方那笔冲掉。
/// </summary>
internal static class McpAccessStore
{
    private const int Version = 1;
    private const string MutexName = @"Local\WinDouYin.McpAccess";

    /// <summary>设置页改勾选是同步落盘的，锁等太久会卡 UI；MCP 那侧的写只有几毫秒，300ms 足够。</summary>
    private const int MutexTimeoutMs = 300;

    private static readonly string FolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    public static readonly string FilePath = Path.Combine(FolderPath, "mcp-access.json");

    public static IReadOnlyList<McpAccessEntry> Load()
    {
        if (!TryRead(out List<Row> rows))
        {
            return [];
        }

        return [.. rows.Select(static r => new McpAccessEntry(
            r.Key, r.Name, r.Version, r.Granted, r.FirstSeenUnix, r.LastSeenUnix,
            r.Sessions, r.Calls, r.LastTool, r.LastUid, r.LastProfile, r.Account))];
    }

    /// <summary>这一行能做哪几项能力（空表就是「禁止」）；立刻落盘，MCP 下一次调用就按新值走。</summary>
    public static bool SetCapabilities(string key, IReadOnlyList<string> capabilities)
    {
        bool found = false;
        Mutate(rows =>
        {
            Row? row = Find(rows, key);
            if (row is null)
            {
                return;
            }

            row.Apply(capabilities);
            found = true;
        });

        return found;
    }

    /// <summary>钉给这条接入的账号（空串 = 跟随本机当前账号）。MCP 下次连上来才换人。</summary>
    public static bool SetAccount(string key, string uid)
    {
        bool found = false;
        Mutate(rows =>
        {
            Row? row = Find(rows, key);
            if (row is null)
            {
                return;
            }

            row.Account = uid;
            found = true;
        });

        return found;
    }

    public static bool Remove(string key)
    {
        bool removed = false;
        Mutate(rows => removed = rows.RemoveAll(r => string.Equals(r.Key, key, StringComparison.Ordinal)) > 0);
        return removed;
    }

    private static Row? Find(List<Row> rows, string key) =>
        rows.FirstOrDefault(r => string.Equals(r.Key, key, StringComparison.Ordinal));

    private static bool Mutate(Action<List<Row>> change)
    {
        bool applied = false;
        WithFileLock(() =>
        {
            if (!TryRead(out List<Row> rows))
            {
                return;
            }

            change(rows);
            applied = Write(rows);
        });

        return applied;
    }

    private static void WithFileLock(Action action)
    {
        try
        {
            using Mutex mutex = new(false, MutexName);
            bool owned;
            try
            {
                owned = mutex.WaitOne(MutexTimeoutMs);
            }
            catch (AbandonedMutexException)
            {
                owned = true;
            }

            try
            {
                action();
            }
            finally
            {
                if (owned)
                {
                    mutex.ReleaseMutex();
                }
            }
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or UnauthorizedAccessException or IOException)
        {
            action();
        }
    }

    private static bool TryRead(out List<Row> rows)
    {
        rows = [];
        try
        {
            if (!File.Exists(FilePath))
            {
                return true;
            }

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(FilePath));
            if (!document.RootElement.TryGetProperty("Connections", out JsonElement array)
                || array.ValueKind != JsonValueKind.Array)
            {
                return true;
            }

            foreach (JsonElement item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string key = GetString(item, "Key");
                string name = GetString(item, "Name");
                if (key.Length == 0)
                {
                    key = name.Trim().ToLowerInvariant();
                }

                if (key.Length == 0)
                {
                    continue;
                }

                string permission = GetString(item, "Permission");
                Row row = new()
                {
                    Key = key,
                    Name = name,
                    Version = GetString(item, "Version"),
                    FirstSeenUnix = GetLong(item, "FirstSeenUnix"),
                    LastSeenUnix = GetLong(item, "LastSeenUnix"),
                    Sessions = (int)GetLong(item, "Sessions"),
                    Calls = (int)GetLong(item, "Calls"),
                    LastTool = GetString(item, "LastTool"),
                    LastUid = GetString(item, "LastUid"),
                    LastProfile = GetString(item, "LastProfile"),
                    Account = GetString(item, "Account"),
                    LastPid = (int)GetLong(item, "LastPid"),
                };

                // 真值是 Capabilities 数组——空数组是一项都没开；只有整列不存在（旧那份文件）才按 Permission 翻。
                // 读到的旧粗 id（feed/search/people/mine/dm/write）由 Normalize 展开成现在的细 id。
                List<string>? granted = GetStrings(item, "Capabilities");
                row.Apply(granted is null
                    ? McpCapabilities.FromLegacy(permission)
                    : McpCapabilities.Normalize(granted));

                rows.Add(row);
            }

            return true;
        }
        catch
        {
            // 解析不了就显示空表；写回也按"不覆盖"处理，别把 MCP 侧那份冲掉。
            return false;
        }
    }

    private static bool Write(List<Row> rows)
    {
        try
        {
            Directory.CreateDirectory(FolderPath);
            string temp = FilePath + ".tmp";
            using (FileStream stream = new(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (Utf8JsonWriter writer = new(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteNumber("Version", Version);
                writer.WriteStartArray("Connections");
                foreach (Row row in rows)
                {
                    writer.WriteStartObject();
                    writer.WriteString("Key", row.Key);
                    writer.WriteString("Name", row.Name);
                    writer.WriteString("Version", row.Version);

                    // 能力数组是真值；Permission 那列按它反推一枚，为的是让还没更新的旧 exe 至少保住档位语义。
                    writer.WriteStartArray("Capabilities");
                    foreach (string capability in row.Granted)
                    {
                        writer.WriteStringValue(capability);
                    }

                    writer.WriteEndArray();
                    writer.WriteString("Permission", McpCapabilities.ToLegacy(row.Granted));
                    writer.WriteNumber("FirstSeenUnix", row.FirstSeenUnix);
                    writer.WriteNumber("LastSeenUnix", row.LastSeenUnix);
                    writer.WriteNumber("Sessions", row.Sessions);
                    writer.WriteNumber("Calls", row.Calls);
                    writer.WriteString("LastTool", row.LastTool);
                    writer.WriteString("LastUid", row.LastUid);
                    writer.WriteString("LastProfile", row.LastProfile);
                    writer.WriteString("Account", row.Account);
                    writer.WriteNumber("LastPid", row.LastPid);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            File.Move(temp, FilePath, overwrite: true);
            return true;
        }
        catch
        {
            try
            {
                File.Delete(FilePath + ".tmp");
            }
            catch
            {
                // 临时文件清不掉不影响主档
            }

            return false;
        }
    }

    private static string GetString(JsonElement item, string name) =>
        item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    /// <summary>一串 id；属性不是数组（旧那份文件没这一列）就回空表。</summary>
    private static List<string> GetStrings(JsonElement item, string name)
    {
        List<string> values = [];
        if (!item.TryGetProperty(name, out JsonElement array) || array.ValueKind != JsonValueKind.Array)
        {
            return values;
        }

        foreach (JsonElement element in array.EnumerateArray())
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                values.Add(element.GetString() ?? string.Empty);
            }
        }

        return values;
    }

    private static long GetLong(JsonElement item, string name) =>
        item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out long number)
                ? number
                : 0;

    private sealed class Row
    {
        /// <summary>这一行勾中的能力分组（按 All 的顺序存，来回改不乱序）。</summary>
        public List<string> Granted = [.. McpCapabilities.FromLegacy("read")];

        public string Key = string.Empty;
        public string Name = string.Empty;
        public string Version = string.Empty;
        public long FirstSeenUnix;
        public long LastSeenUnix;
        public int Sessions;
        public int Calls;
        public string LastTool = string.Empty;
        public string LastUid = string.Empty;
        public string LastProfile = string.Empty;
        public string Account = string.Empty;
        public int LastPid;

        public void Apply(IReadOnlyList<string> capabilities) =>
            Granted = [.. McpCapabilities.All.Where(capabilities.Contains)];
    }
}
