namespace WinDouYin.Contracts;

/// <summary>一枚工具碰的是哪一层数据、是读还是写。界面按这四档摆总闸，MCP 进程按同一本账判权。</summary>
public enum McpDataBoundary
{
    /// <summary>只读本机档案/会话状态，不联网。</summary>
    LocalRead,

    /// <summary>改动本机数据；当前没有工具落在这里，预留给以后的本地账本与本地设置。</summary>
    LocalWrite,

    /// <summary>从抖音服务器取内容，不改账号下的任何数据。</summary>
    CloudRead,

    /// <summary>改动抖音账号下的内容，或真的把消息发出去。</summary>
    CloudWrite,
}

/// <summary>一枚数据边界：id 落在策略的分组上，名称与说明由界面与 MCP 进程共用。</summary>
public readonly record struct McpBoundaryInfo(string Id, McpDataBoundary Boundary, string Title, string Description);

/// <summary>
/// 数据边界表：功能能力决定"能做什么"，这里决定"碰本机还是云端、是读还是写"。
/// 两道闸都开，工具才放行；id 一旦改了，盘上旧分组勾的边界会全部失效。
/// </summary>
public static class McpBoundaries
{
    public const string LocalRead = "local.read";
    public const string LocalWrite = "local.write";
    public const string CloudRead = "cloud.read";
    public const string CloudWrite = "cloud.write";

    public static readonly IReadOnlyList<McpBoundaryInfo> Table =
    [
        new(LocalRead, McpDataBoundary.LocalRead, "本地读", "读取本机保存的登录状态、账号列表与内置分类清单，不访问抖音服务器。"),
        new(LocalWrite, McpDataBoundary.LocalWrite, "本地写", "写入本机保存的数据。本组目前没有可用工具，为后续的本地账本与本地设置预留。"),
        new(CloudRead, McpDataBoundary.CloudRead, "云端读", "从抖音服务器读取内容，不改变账号下的任何数据。"),
        new(CloudWrite, McpDataBoundary.CloudWrite, "云端写", "改动抖音账号下的内容，或向其他账号发送消息。"),
    ];

    public static readonly IReadOnlyList<string> All = [.. Table.Select(static row => row.Id)];

    /// <summary>新建分组默认开什么：两枚读。写云端/写本机都必须由用户亲手打开。</summary>
    public static IReadOnlyList<string> DefaultScopes { get; } = [LocalRead, CloudRead];

    public static McpBoundaryInfo? Find(string? id)
    {
        if (id is not { Length: > 0 })
        {
            return null;
        }

        foreach (McpBoundaryInfo row in Table)
        {
            if (string.Equals(row.Id, id, StringComparison.Ordinal))
            {
                return row;
            }
        }

        return null;
    }

    public static string IdOf(McpDataBoundary boundary) => boundary switch
    {
        McpDataBoundary.LocalRead => LocalRead,
        McpDataBoundary.LocalWrite => LocalWrite,
        McpDataBoundary.CloudRead => CloudRead,
        _ => CloudWrite,
    };

    public static string TitleOf(string? id) => Find(id)?.Title ?? id ?? string.Empty;

    public static bool IsValid(string? id) =>
        id is { Length: > 0 } && Table.Any(row => string.Equals(row.Id, id, StringComparison.Ordinal));

    /// <summary>过滤认不出的旧 id，并按表顺序排好；空数组原样保留（用户就是要全关）。</summary>
    public static IReadOnlyList<string> Normalize(IEnumerable<string> ids)
    {
        HashSet<string> granted = new(StringComparer.Ordinal);
        foreach (string id in ids)
        {
            if (IsValid(id))
            {
                granted.Add(id);
            }
        }

        return [.. All.Where(granted.Contains)];
    }
}
