namespace WinDouYin.Service;

/// <summary>
/// 接入策略与用量在桌面端的落点。策略在机器级目录（只有管理员能写，MCP 只读），
/// 用量在用户目录（MCP 每次调用写统计，失败也不影响判权）。
/// 路径口径必须与 WinDouYin.Mcp 的 McpPaths 一致；两边改一处就要一起改。
/// </summary>
internal static class McpAccessPaths
{
    private static readonly string LocalRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    /// <summary>机器级策略目录：Windows 是 ProgramData，Linux 是 /etc，macOS 是 /Library/Application Support。</summary>
    public static string PolicyDirectory => OperatingSystem.IsWindows()
        ? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "WinDouYin", "mcp")
        : OperatingSystem.IsMacOS()
            ? Path.Combine("/Library/Application Support", "WinDouYin", "mcp")
            : Path.Combine("/etc", "windouyin", "mcp");

    public static string PolicyFile => Path.Combine(PolicyDirectory, "policy.json");

    public static string UsageFile => Path.Combine(LocalRoot, "mcp", "usage.json");

    /// <summary>旧账本（v2）。只给 init --import-legacy 读；初始化之后界面不再看它。</summary>
    public static string LegacyLedgerFile => Path.Combine(LocalRoot, "mcp-access.json");

    public static string EnrollDirectory => Path.Combine(LocalRoot, "mcp", "enroll");

    public static string ConfigFile(string key) =>
        Path.Combine(EnrollDirectory, SafeFileName(key) + ".config.json");

    public static string TokenFile(string key) =>
        Path.Combine(EnrollDirectory, SafeFileName(key) + ".token.txt");

    /// <summary>接入键压成文件名，规则与 McpPaths.SafeFileName 一致（MCP 那边写出、这边读回）。</summary>
    public static string SafeFileName(string key)
    {
        string trimmed = (key ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return "client";
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        char[] buffer = new char[Math.Min(trimmed.Length, 40)];
        int length = 0;
        foreach (char ch in trimmed)
        {
            if (length >= buffer.Length)
            {
                break;
            }

            buffer[length++] = Array.IndexOf(invalid, ch) >= 0 ? '_' : ch;
        }

        string name = new string(buffer, 0, length).Trim();
        return name.Length == 0 ? "client" : name;
    }
}
