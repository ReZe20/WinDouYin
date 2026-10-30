using System.Text;
using System.Text.Json;
using WinDouYin.Contracts;

namespace WinDouYin.Service;

/// <summary>
/// 接入记录里的一个分组：一组账号 + 一组能力 + 四枚数据边界总闸。
/// 同一个账号只许待在一个组里（放行时"账号所在分组"必须唯一）。
/// </summary>
public sealed record McpAccessGroup(
    string Name,
    IReadOnlyList<string> Accounts,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> Scopes);

/// <summary>策略里的一条接入（机器级文件，只有管理员能写；桌面端只读）。</summary>
public sealed record McpPolicyClient(
    string Key,
    string Name,
    string Version,
    string TokenHash,
    long ApprovedUnix,
    string ApprovedVia,
    IReadOnlyList<McpAccessGroup> Groups,
    long FirstSeenUnix,
    long LastSeenUnix,
    int Sessions,
    int Calls,
    string LastTool,
    string LastUid);

/// <summary>策略快照：<see cref="Exists"/> 为 false 表示还没初始化；<see cref="Error"/> 非空表示文件在但读不出来。</summary>
public sealed record McpPolicySnapshot(
    bool Exists,
    int Revision,
    IReadOnlyList<McpPolicyClient> Clients,
    string Error)
{
    public static McpPolicySnapshot Missing { get; } = new(false, 0, [], string.Empty);
}

/// <summary>用量里的一行（MCP 进程写的统计与"待批准"线索）。</summary>
public sealed record McpUsageEntry(
    string Key,
    string Name,
    string Version,
    string Path,
    long FirstSeenUnix,
    long LastSeenUnix,
    int Sessions,
    int Calls,
    string LastTool,
    string LastUid,
    bool Pending,
    string LastDenial);

/// <summary>
/// 接入记录里的一行：策略（权限真值）与用量（统计与待批准）按接入键并起来。
/// <see cref="InPolicy"/> 为 false 表示这个客户端只出现在用量里——它还没有令牌，等着用户批准。
/// </summary>
public sealed record McpAccessEntry(
    string Key,
    string Name,
    string Version,
    IReadOnlyList<McpAccessGroup> Groups,
    long LastSeenUnix,
    int Sessions,
    int Calls,
    string LastTool,
    string LastUid,
    string Path,
    bool InPolicy,
    string TokenHash,
    long ApprovedUnix,
    string ApprovedVia,
    bool Pending);

/// <summary>
/// 设置页读接入的两份文件：机器级策略（只读）+ 用户级用量（只读）。
/// 写权限分别在管理员 CLI 与 MCP 进程手里——桌面端**不写**这两份文件：
/// 改分组经 UAC 拉起 <c>WinDouYin.Mcp.exe --admin apply</c>，移除同理。
/// </summary>
internal static class McpAccessStore
{
    /// <summary>读策略。文件不存在＝尚未初始化；解析失败给 Error 而不是假装空表。</summary>
    public static McpPolicySnapshot LoadPolicy()
    {
        string path = McpAccessPaths.PolicyFile;
        try
        {
            if (!File.Exists(path))
            {
                return McpPolicySnapshot.Missing;
            }

            using JsonDocument document = JsonDocument.Parse(
                File.ReadAllText(path, Encoding.UTF8),
                new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("Clients", out JsonElement array)
                || array.ValueKind != JsonValueKind.Array)
            {
                return new McpPolicySnapshot(true, 0, [], "策略文件缺少 Clients 数组。");
            }

            int revision = (int)GetLong(root, "Revision");
            List<McpPolicyClient> clients = [];
            HashSet<string> keys = new(StringComparer.Ordinal);

            foreach (JsonElement item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string key = GetString(item, "Key").Trim().ToLowerInvariant();
                string name = GetString(item, "Name").Trim();
                if (key.Length == 0)
                {
                    key = name.ToLowerInvariant();
                }

                if (key.Length == 0 || !keys.Add(key))
                {
                    continue;
                }

                if (name.Length == 0)
                {
                    name = key;
                }

                List<McpAccessGroup> groups = [];
                if (item.TryGetProperty("Groups", out JsonElement groupArray)
                    && groupArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement groupElement in groupArray.EnumerateArray())
                    {
                        if (groupElement.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        // v3 及更早的策略没有 Scopes：按全开显示，保存前不改动既有权限。
                        IReadOnlyList<string> scopes = groupElement.TryGetProperty("Scopes", out _)
                            ? McpBoundaries.Normalize(GetStrings(groupElement, "Scopes"))
                            : McpBoundaries.All;

                        groups.Add(new McpAccessGroup(
                            GetString(groupElement, "Name").Trim(),
                            [.. GetStrings(groupElement, "Accounts")],
                            [.. GetStrings(groupElement, "Capabilities")],
                            [.. scopes]));
                    }
                }

                clients.Add(new McpPolicyClient(
                    key,
                    name,
                    GetString(item, "Version").Trim(),
                    GetString(item, "TokenHash").Trim().ToLowerInvariant(),
                    GetLong(item, "ApprovedUnix"),
                    GetString(item, "ApprovedVia").Trim(),
                    groups,
                    GetLong(item, "FirstSeenUnix"),
                    GetLong(item, "LastSeenUnix"),
                    (int)GetLong(item, "Sessions"),
                    (int)GetLong(item, "Calls"),
                    GetString(item, "LastTool").Trim(),
                    GetString(item, "LastUid").Trim()));
            }

            return new McpPolicySnapshot(true, revision, clients, string.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new McpPolicySnapshot(true, 0, [], ex.Message);
        }
    }

    /// <summary>读用量。文件不在或解析失败都回空表：它只影响统计与待批准提示，不该挡住设置页。</summary>
    public static IReadOnlyList<McpUsageEntry> LoadUsage()
    {
        try
        {
            string path = McpAccessPaths.UsageFile;
            if (!File.Exists(path))
            {
                return [];
            }

            using JsonDocument document = JsonDocument.Parse(
                File.ReadAllText(path, Encoding.UTF8),
                new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (!document.RootElement.TryGetProperty("Clients", out JsonElement array)
                || array.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            List<McpUsageEntry> rows = [];
            foreach (JsonElement item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string key = GetString(item, "Key").Trim().ToLowerInvariant();
                if (key.Length == 0)
                {
                    continue;
                }

                rows.Add(new McpUsageEntry(
                    key,
                    GetString(item, "Name").Trim(),
                    GetString(item, "Version").Trim(),
                    GetString(item, "Path").Trim(),
                    GetLong(item, "FirstSeenUnix"),
                    GetLong(item, "LastSeenUnix"),
                    (int)GetLong(item, "Sessions"),
                    (int)GetLong(item, "Calls"),
                    GetString(item, "LastTool").Trim(),
                    GetString(item, "LastUid").Trim(),
                    item.TryGetProperty("Pending", out JsonElement pending) && pending.ValueKind == JsonValueKind.True,
                    GetString(item, "LastDenial").Trim()));
            }

            return rows;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    /// <summary>策略 + 用量并成页面要的行：策略行在前（按最后活跃），只出现在用量里的待批准行也列出来。</summary>
    public static IReadOnlyList<McpAccessEntry> LoadRows(McpPolicySnapshot policy)
    {
        IReadOnlyList<McpUsageEntry> usage = LoadUsage();
        Dictionary<string, McpUsageEntry> byKey = new(StringComparer.Ordinal);
        foreach (McpUsageEntry entry in usage)
        {
            byKey[entry.Key] = entry;
        }

        HashSet<string> seen = new(StringComparer.Ordinal);
        List<McpAccessEntry> rows = [];

        foreach (McpPolicyClient client in policy.Clients)
        {
            byKey.TryGetValue(client.Key, out McpUsageEntry? used);
            seen.Add(client.Key);
            rows.Add(new McpAccessEntry(
                client.Key,
                client.Name.Length > 0 ? client.Name : used?.Name ?? client.Key,
                client.Version.Length > 0 ? client.Version : used?.Version ?? string.Empty,
                client.Groups,
                Math.Max(used?.LastSeenUnix ?? 0, client.LastSeenUnix),
                Math.Max(used?.Sessions ?? 0, client.Sessions),
                Math.Max(used?.Calls ?? 0, client.Calls),
                used is { LastTool.Length: > 0 } ? used.LastTool : client.LastTool,
                used is { LastUid.Length: > 0 } ? used.LastUid : client.LastUid,
                used?.Path ?? string.Empty,
                InPolicy: true,
                client.TokenHash,
                client.ApprovedUnix,
                client.ApprovedVia,
                Pending: false));
        }

        foreach (McpUsageEntry entry in usage)
        {
            if (seen.Contains(entry.Key))
            {
                continue;
            }

            // 只在用量里出现：没有令牌，等用户批准。即使 LastDenial 不是 access_pending（例如策略被手动删掉），
            // 对界面来说仍然是"未批准"，可重新生成配置。
            rows.Add(new McpAccessEntry(
                entry.Key,
                entry.Name.Length > 0 ? entry.Name : entry.Key,
                entry.Version,
                [],
                entry.LastSeenUnix,
                entry.Sessions,
                entry.Calls,
                entry.LastTool,
                entry.LastUid,
                entry.Path,
                InPolicy: false,
                TokenHash: string.Empty,
                ApprovedUnix: 0,
                ApprovedVia: string.Empty,
                Pending: true));
        }

        return [.. rows.OrderByDescending(static r => r.Pending).ThenByDescending(static r => r.LastSeenUnix)];
    }

    /// <summary>账号 → 组名（不在这条接入的任何组里回空串）。界面上"这个号被哪个组占了"就查这一张。</summary>
    public static string GroupOf(IReadOnlyList<McpAccessGroup> groups, string uid)
    {
        foreach (McpAccessGroup group in groups)
        {
            if (group.Accounts.Contains(uid, StringComparer.OrdinalIgnoreCase))
            {
                return group.Name;
            }
        }

        return string.Empty;
    }

    private static string GetString(JsonElement item, string name) =>
        item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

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
}
