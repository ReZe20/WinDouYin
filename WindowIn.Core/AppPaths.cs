namespace WindowIn;

/// <summary>
/// 程序数据路径。宿主根 <see cref="HostRoot"/> 默认 %LOCALAPPDATA%\WindowIn（设置/托管日志/缓存），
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

    private const string FolderName = "WindowIn";
    private const string LegacyFolderName = "WinDouYin";

    private static string ResolveRoot()
    {
        // 新变量优先；旧 WINDOUYIN_DATA_DIR 保留兼容（无 GUI 后端/登录助手/探针仍在用）
        string? env = Environment.GetEnvironmentVariable("WINDOWIN_DATA_DIR");
        if (string.IsNullOrWhiteSpace(env))
        {
            env = Environment.GetEnvironmentVariable("WINDOUYIN_DATA_DIR");
        }

        if (!string.IsNullOrWhiteSpace(env))
        {
            return env;
        }

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string root = Path.Combine(local, FolderName);
        string legacy = Path.Combine(local, LegacyFolderName);

        MigrateLegacyRoot(legacy, root);
        return Directory.Exists(root) || !Directory.Exists(legacy) ? root : legacy;
    }

    /// <summary>
    /// 阶段 4 改名迁移：把旧 %LOCALAPPDATA%\WinDouYin 整份搬到 WindowIn。
    /// 新根不存在时直接整目录改名；新根已经存在（比如构建工具先落了 build/）就把旧根缺的条目逐项挪进去，
    /// 做完打 .migrated-from-windouyin 标记并尝试删掉旧的空壳，避免每次启动重复合并、把已删文件复活。
    /// 中途失败不写标记，下次启动重试；旧根还在时能读旧数据，不能把用户数据弄丢。
    /// </summary>
    private static void MigrateLegacyRoot(string legacy, string root)
    {
        if (!Directory.Exists(legacy)
            || string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string marker = Path.Combine(root, ".migrated-from-windouyin");
        if (File.Exists(marker))
        {
            try
            {
                Directory.Delete(legacy, true);
            }
            catch
            {
                // 旧壳删不掉也不影响新根
            }

            return;
        }

        try
        {
            if (!Directory.Exists(root))
            {
                Directory.Move(legacy, root);
            }
            else
            {
                MoveMissingEntries(legacy, root);
                TryDeleteEmptyTree(legacy);
            }

            try
            {
                Directory.CreateDirectory(root);
                File.WriteAllText(marker, "1");
            }
            catch
            {
                // 标记写不进顶多下次再合并一次
            }
        }
        catch
        {
            // 旧进程占着文件/权限：这次先只读旧根（由调用方判），下次启动再搬
        }
    }

    private static void MoveMissingEntries(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (string file in Directory.GetFiles(sourceDir))
        {
            string target = Path.Combine(targetDir, Path.GetFileName(file));
            if (!File.Exists(target))
            {
                File.Move(file, target);
            }
        }

        foreach (string dir in Directory.GetDirectories(sourceDir))
        {
            string target = Path.Combine(targetDir, Path.GetFileName(dir));
            if (!Directory.Exists(target))
            {
                Directory.Move(dir, target);
            }
            else
            {
                MoveMissingEntries(dir, target);
            }
        }
    }

    private static void TryDeleteEmptyTree(string dir)
    {
        try
        {
            foreach (string sub in Directory.GetDirectories(dir))
            {
                TryDeleteEmptyTree(sub);
            }

            if (Directory.GetFiles(dir).Length == 0 && Directory.GetDirectories(dir).Length == 0)
            {
                Directory.Delete(dir);
            }
        }
        catch
        {
            // 还有锁住的文件就留着
        }
    }
}
