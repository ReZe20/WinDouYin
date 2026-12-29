namespace WinDouYin;

/// <summary>
/// 程序数据目录。默认 %LOCALAPPDATA%\WinDouYin；设置环境变量 WINDOUYIN_DATA_DIR 可切到独立目录
/// （无 GUI 后端按插件/会话隔离登录罐、账号、签名材料与本地库时使用）。
/// </summary>
public static class AppPaths
{
    public static string DataRoot { get; private set; } = ResolveRoot();

    /// <summary>无 GUI 后端在独立插件 ALC 里构造插件前，把该插件的数据目录设进去。</summary>
    public static void SetDataRoot(string root)
    {
        if (!string.IsNullOrWhiteSpace(root))
        {
            DataRoot = root;
        }
    }

    public static string Combine(params string[] parts)
    {
        if (parts.Length == 0)
        {
            return DataRoot;
        }

        string[] all = new string[parts.Length + 1];
        all[0] = DataRoot;
        Array.Copy(parts, 0, all, 1, parts.Length);
        return Path.Combine(all);
    }

    private static string ResolveRoot()
    {
        string? env = Environment.GetEnvironmentVariable("WINDOUYIN_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return env;
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");
    }
}
