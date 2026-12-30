namespace WinDouYin;

/// <summary>
/// 程序数据路径。宿主根 <see cref="HostRoot"/> 默认 %LOCALAPPDATA%\WinDouYin（设置/托管日志/缓存），
/// 插件数据根 <see cref="DataRoot"/> 默认同宿主根，按插件隔离时指向 plugins-data\&lt;pluginId&gt;
/// （登录罐/账号/签名材料/IM 库/使用账本）。WINDOUYIN_DATA_DIR 可整体覆盖宿主根（无 GUI 后端/登录助手用）。
/// </summary>
public static class AppPaths
{
    /// <summary>宿主平台数据根（settings.json/mf.log/各缓存都在它下面）：进程内固定，不跟插件数据目录走。</summary>
    public static string HostRoot { get; } = ResolveRoot();

    /// <summary>插件数据根：插件自己的文件与 Core 静态库（IM/使用账本）都读写这里。</summary>
    public static string DataRoot { get; private set; } = HostRoot;

    /// <summary>运行日志（mf.log）目录：GUI 里宿主与插件共用一份 Core，日志仍落宿主根。</summary>
    public static string LogRoot { get; private set; } = HostRoot;

    /// <summary>无 GUI 后端在独立插件 ALC 里构造插件前，把该插件的数据目录设进去（日志跟着走）。</summary>
    public static void SetDataRoot(string root) => SetRoots(root, root);

    /// <summary>GUI 里宿主与插件共用同一份 Core：数据根指向插件隔离目录，日志根留在宿主根。</summary>
    public static void SetRoots(string dataRoot, string logRoot)
    {
        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            DataRoot = dataRoot;
        }

        if (!string.IsNullOrWhiteSpace(logRoot))
        {
            LogRoot = logRoot;
        }
    }

    public static string Combine(params string[] parts) => CombineUnder(DataRoot, parts);

    public static string CombineLog(params string[] parts) => CombineUnder(LogRoot, parts);

    private static string CombineUnder(string root, string[] parts)
    {
        if (parts.Length == 0)
        {
            return root;
        }

        string[] all = new string[parts.Length + 1];
        all[0] = root;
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
