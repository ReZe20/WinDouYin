namespace WinDouYin.Service;

/// <summary>本机数据目录里的一类数据。设置→数据那页按这个粒度分条显示。</summary>
public enum AppDataKind
{
    /// <summary><c>video-cache\blocks.bin</c> / <c>index.json</c>：起播块缓存。</summary>
    VideoBlocks,

    /// <summary><c>preview-cache\</c>：进度条悬停预览的雪碧图（旧版在 video-cache\preview）。</summary>
    PreviewSprites,

    /// <summary><c>images\</c>、<c>im-images\</c> 与通知/媒体卡片留的图。</summary>
    Images,

    /// <summary><c>comment-disk\</c>：评论区首页落盘。</summary>
    Comments,

    /// <summary><c>danmaku-disk\</c>：弹幕首页落盘。</summary>
    Danmaku,

    /// <summary><c>im-*.db</c> / <c>im-recall.*</c> / <c>im-name.*</c> 等：本机聊天记录与索引。</summary>
    Chat,

    /// <summary><c>crop-cache*.json</c>：黑边裁剪结果。</summary>
    Crop,

    /// <summary><c>accounts.json</c>、<c>session.cookies.json</c>、<c>guard-materials.json</c>、<c>profiles\</c>：账号凭据，删了要重新登录。</summary>
    AccountCredentials,

    /// <summary><c>webview2-login*\</c>（含旧 profile 与空壳）、<c>mintjar-profile\</c>：登录/铸罐的网页缓存，可重建。</summary>
    WebLoginCache,

    /// <summary>设置、推荐流去重账、搜索历史、观看统计等本机记录。</summary>
    Records,

    /// <summary>运行日志（<c>*.log</c>）。</summary>
    Logs,

    /// <summary>认不出归属的文件与目录（探针/调试留下的也算在这里）。</summary>
    Other,
}

/// <summary>一类数据的统计结果。只报大小，不碰内容。</summary>
public sealed record AppDataCategory(AppDataKind Kind, string Label, long Bytes);

/// <summary>
/// 一次统计的全貌：数据目录总量、所在磁盘的容量与可用量、各分类大小。
/// 磁盘那几项读不到时全为 0（网络盘、权限不足），界面按「不可用」显示。
/// </summary>
public sealed record AppDataUsageReport(
    string RootPath,
    string DriveName,
    long DriveTotalBytes,
    long DriveFreeBytes,
    long TotalBytes,
    IReadOnlyList<AppDataCategory> Categories);

/// <summary>
/// 设置→数据那页的唯一数据源：扫一遍 <c>%LOCALAPPDATA%\WinDouYin</c>，按顶层条目归类求和。
///
/// 为什么要按顶层条目分类而不是逐文件判：数据目录里的东西按「一个文件或一整棵目录」归属，
/// 目录本身就能定类（<c>video-cache</c> 下的分片全是视频缓存）；逐文件判既慢，还要为每个
/// 子路径重复写规则。
///
/// 三条约束：
/// - **只读**：只 stat 大小，不打开、不改动、不删除任何文件；
/// - **不抛**：权限不足、被占用、目录不存在都当 0，界面不能被统计带崩；
/// - **后台跑**：整棵树可能有几十万个文件，调用方必须放在线程池上。
/// </summary>
public static class AppDataUsage
{
    /// <summary>与 ConfigService / 各缓存同一处；本类不缓存这个值，改路径时两边要一起改。</summary>
    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    /// <summary>递归枚举的公共选项：不可访问的跳过，重解析点（junction/符号链接）不跟，隐藏文件要算。</summary>
    private static readonly EnumerationOptions Walk = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = System.IO.FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    /// <summary>扫一遍。取消只影响这一发的结果完整性，调用方拿到半截也要能显示。</summary>
    public static AppDataUsageReport Scan(CancellationToken cancellation = default)
    {
        string root = Root;
        var totals = new Dictionary<AppDataKind, long>();
        long total = 0;

        try
        {
            foreach (FileSystemInfo entry in new DirectoryInfo(root).EnumerateFileSystemInfos())
            {
                if (cancellation.IsCancellationRequested)
                {
                    break;
                }

                if (entry is DirectoryInfo dir)
                {
                    // video-cache 里混着两类东西：根下的 blocks.bin/index.json 是起播块，
                    // 历史遗留的 preview 子目录是悬停预览雪碧图（新版已迁到 preview-cache）。
                    if (dir.Name.Equals("video-cache", StringComparison.OrdinalIgnoreCase))
                    {
                        long blocks = 0;
                        foreach (FileInfo file in dir.EnumerateFiles())
                        {
                            blocks += FileSize(file);
                        }

                        foreach (DirectoryInfo sub in dir.EnumerateDirectories())
                        {
                            long subSize = DirectorySize(sub, cancellation);
                            if (sub.Name.Equals("preview", StringComparison.OrdinalIgnoreCase))
                            {
                                Add(AppDataKind.PreviewSprites, subSize);
                            }
                            else
                            {
                                blocks += subSize;
                            }
                        }

                        Add(AppDataKind.VideoBlocks, blocks);
                        continue;
                    }

                    if (dir.Name.Equals("preview-cache", StringComparison.OrdinalIgnoreCase))
                    {
                        Add(AppDataKind.PreviewSprites, DirectorySize(dir, cancellation));
                        continue;
                    }

                    // native 播放核的起播块（FFmpeg prefix 文件），与 video-cache 同属起播缓存。
                    if (dir.Name.Equals("video-cache-native", StringComparison.OrdinalIgnoreCase))
                    {
                        Add(AppDataKind.VideoBlocks, DirectorySize(dir, cancellation));
                        continue;
                    }

                    Add(ClassifyFolder(dir.Name), DirectorySize(dir, cancellation));
                    continue;
                }

                Add(ClassifyFile(entry.Name), FileSize(entry));
            }

            void Add(AppDataKind kind, long bytes)
            {
                if (bytes <= 0)
                {
                    return;
                }

                totals[kind] = totals.GetValueOrDefault(kind) + bytes;
                total += bytes;
            }
        }
        catch (Exception ex)
        {
            // 目录不存在或整棵枚举失败：给出 0，界面照常画「还没有数据」
            MfLog.Write("data-usage: 统计失败 " + ex.Message);
        }

        (string driveName, long driveTotal, long driveFree) = DriveOf(root);

        return new AppDataUsageReport(root, driveName, driveTotal, driveFree, total, Build(totals));
    }

    /// <summary>分类按大小从大到小排，认不出那份（其他）固定压最后——它最不容易有人去找。</summary>
    private static List<AppDataCategory> Build(Dictionary<AppDataKind, long> totals)
    {
        var list = new List<AppDataCategory>(totals.Count);
        foreach ((AppDataKind kind, long bytes) in totals)
        {
            if (bytes > 0 && kind != AppDataKind.Other)
            {
                list.Add(new AppDataCategory(kind, LabelOf(kind), bytes));
            }
        }

        list.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));

        if (totals.TryGetValue(AppDataKind.Other, out long other) && other > 0)
        {
            list.Add(new AppDataCategory(AppDataKind.Other, LabelOf(AppDataKind.Other), other));
        }

        return list;
    }

    /// <summary>界面上的分类名。与 <see cref="ImDataCleanup.LabelOf"/> 同一口径：中文写在服务层，界面不再抄一份。</summary>
    public static string LabelOf(AppDataKind kind) => kind switch
    {
        AppDataKind.VideoBlocks => "视频起播缓存",
        AppDataKind.PreviewSprites => "预览图缓存",
        AppDataKind.Images => "图片缓存",
        AppDataKind.Comments => "评论缓存",
        AppDataKind.Danmaku => "弹幕缓存",
        AppDataKind.Chat => "聊天记录",
        AppDataKind.Crop => "裁剪缓存",
        AppDataKind.AccountCredentials => "账号凭据",
        AppDataKind.WebLoginCache => "网页登录缓存",
        AppDataKind.Records => "设置与本机记录",
        AppDataKind.Logs => "运行日志",
        _ => "其他文件",
    };

    /// <summary>顶层目录的归属。没列到的目录一律算其他，不要在这些名字上做模糊匹配。</summary>
    private static AppDataKind ClassifyFolder(string name) => name switch
    {
        "images" or "im-images" or "avatars" or "notify-avatars" or "notify-images" or "smtc-cover" => AppDataKind.Images,
        "comment-disk" => AppDataKind.Comments,
        "danmaku-disk" => AppDataKind.Danmaku,
        // MCP 接入记录（客户端登记与用量）：小、属于本机记录，不该落进「其他文件」
        "mcp" => AppDataKind.Records,
        // WebView2 登录/铸罐 profile 是网页缓存，可重建；账号档案与凭据另算。
        _ => name.StartsWith("webview2-login", StringComparison.OrdinalIgnoreCase) || name == "mintjar-profile"
            ? AppDataKind.WebLoginCache
            : name == "profiles"
                ? AppDataKind.AccountCredentials
                : AppDataKind.Other,
    };

    /// <summary>顶层文件的归属。顺序有意义：<c>im-db.key</c> 属于账号，先于 <c>im-</c> 前缀判定。</summary>
    private static AppDataKind ClassifyFile(string name)
    {
        if (name.EndsWith(".log", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".log.prev", StringComparison.OrdinalIgnoreCase))
        {
            return AppDataKind.Logs;
        }

        if (name.StartsWith("accounts.json", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("session.cookies.json", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("guard-materials.json", StringComparison.OrdinalIgnoreCase)
            || name is "im-db.key" or "ticket-guard.json" or "mint-jar.json" or "anon.empty.json"
            || name.StartsWith("webprobe.cookies.json", StringComparison.OrdinalIgnoreCase))
        {
            return AppDataKind.AccountCredentials;
        }

        if (name.StartsWith("crop-cache", StringComparison.OrdinalIgnoreCase))
        {
            return AppDataKind.Crop;
        }

        if (name.StartsWith("settings", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("feed_seen", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("feed_unplayed", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("search_history", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("comment_votes", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("usage.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("nav-relay", StringComparison.OrdinalIgnoreCase)
            || name is "emoji_catalog.tsv" or "mcp-access.json")
        {
            return AppDataKind.Records;
        }

        if (name.StartsWith("im-", StringComparison.OrdinalIgnoreCase))
        {
            return AppDataKind.Chat;
        }

        return AppDataKind.Other;
    }

    /// <summary>一条文件的大小；读不到当 0。</summary>
    private static long FileSize(FileSystemInfo entry)
    {
        try
        {
            return entry is FileInfo file ? file.Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>一棵目录里所有文件的总字节数（递归、不跟重解析点）。</summary>
    private static long DirectorySize(DirectoryInfo folder, CancellationToken cancellation)
    {
        long total = 0;
        try
        {
            int sinceCheck = 0;
            foreach (FileInfo file in folder.EnumerateFiles("*", Walk))
            {
                if (++sinceCheck >= 256)
                {
                    sinceCheck = 0;
                    if (cancellation.IsCancellationRequested)
                    {
                        return total;
                    }
                }

                try
                {
                    total += file.Length;
                }
                catch
                {
                    // 单个文件读不到就跳过，不中断整棵
                }
            }
        }
        catch
        {
            // 半棵树枚举失败：手里已有的字节仍然有用
        }

        return total;
    }

    /// <summary>数据目录落在哪块盘、那块盘多大、还剩多少。</summary>
    private static (string Name, long Total, long Free) DriveOf(string root)
    {
        try
        {
            string? pathRoot = Path.GetPathRoot(root);
            if (string.IsNullOrEmpty(pathRoot))
            {
                return (string.Empty, 0, 0);
            }

            var drive = new DriveInfo(pathRoot);
            if (!drive.IsReady)
            {
                return (string.Empty, 0, 0);
            }

            return (drive.Name.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    drive.TotalSize,
                    drive.AvailableFreeSpace);
        }
        catch
        {
            return (string.Empty, 0, 0);
        }
    }
}
