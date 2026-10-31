namespace WinDouYin.Service;

/// <summary>
/// 找 MCP 可执行文件，并生成可直接粘贴的客户端配置。
/// 查找顺序：本机发布位（LocalAppData\WinDouYin\mcp）→ 应用同目录 → 开发树里的构建产物。
/// </summary>
internal static class McpLocator
{
    private static readonly Lazy<string?> Resolved = new(Find);

    private static readonly string LocalFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    public static string ExpectedPath => Path.Combine(LocalFolder, "mcp", "WinDouYin.Mcp.exe");

    public static string ExePath => Resolved.Value ?? ExpectedPath;

    public static bool Found => Resolved.Value is not null;

    private static string? Find()
    {
        string[] candidates =
        [
            ExpectedPath,
            Path.Combine(AppContext.BaseDirectory, "WinDouYin.Mcp.exe"),
            Path.Combine(AppContext.BaseDirectory, "WinDouYin.Mcp", "WinDouYin.Mcp.exe"),
        ];

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        for (int depth = 0; depth < 8 && directory is not null; depth++, directory = directory.Parent)
        {
            if (!File.Exists(Path.Combine(directory.FullName, "WinDouYin.slnx")))
            {
                continue;
            }

            foreach (string platform in new[] { "", "x64" })
            {
                foreach (string configuration in new[] { "Debug", "Release" })
                {
                    string dev = Path.Combine(
                        directory.FullName, "WinDouYin.Mcp", "bin", platform, configuration, "net10.0",
                        "WinDouYin.Mcp.exe");
                    if (File.Exists(dev))
                    {
                        return dev;
                    }
                }
            }
        }

        return null;
    }
}
