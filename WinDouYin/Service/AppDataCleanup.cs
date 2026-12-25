using System.IO;

namespace WinDouYin.Service;

/// <summary>
/// 设置→数据页的清理动作：只动可重建的缓存，不碰账号凭据、聊天记录和本机设置。
/// 每个动作都在后台线程执行，返回实际释放的字节数；文件被占用时跳过，页面重新统计即可看到剩余量。
/// </summary>
public static class AppDataCleanup
{
    /// <summary>探针用：把根目录改到临时目录；生产代码从不设置它。</summary>
    internal static string RootOverride = string.Empty;

    private static string Root => RootOverride.Length > 0 ? RootOverride : AppDataUsage.Root;

    /// <summary>哪些分类能在这里清。</summary>
    public static bool CanClear(AppDataKind kind) => kind is
        AppDataKind.VideoBlocks or
        AppDataKind.PreviewSprites or
        AppDataKind.Images or
        AppDataKind.Comments or
        AppDataKind.Danmaku or
        AppDataKind.WebLoginCache or
        AppDataKind.Logs;

    /// <summary>后台清理一类，返回实际释放的字节数。</summary>
    public static Task<long> ClearAsync(AppDataKind kind) => Task.Run(() => Clear(kind));

    /// <summary>确认框里的「预计释放」：只 stat，不删；网页登录缓存只算旧档与空壳。</summary>
    public static long EstimateClearable(AppDataKind kind) => kind switch
    {
        AppDataKind.VideoBlocks => DirectorySize(Path.Combine(Root, "video-cache"))
            + DirectorySize(Path.Combine(Root, "video-cache-native")),
        AppDataKind.PreviewSprites => DirectorySize(Path.Combine(Root, "preview-cache")),
        AppDataKind.Images => DirectorySize(Path.Combine(Root, "images"))
            + DirectorySize(Path.Combine(Root, "im-images"))
            + DirectorySize(Path.Combine(Root, "notify-avatars"))
            + DirectorySize(Path.Combine(Root, "notify-images"))
            + DirectorySize(Path.Combine(Root, "smtc-cover")),
        AppDataKind.Comments => DirectorySize(Path.Combine(Root, "comment-disk")),
        AppDataKind.Danmaku => DirectorySize(Path.Combine(Root, "danmaku-disk")),
        AppDataKind.WebLoginCache => EstimateLegacyLoginCache(),
        AppDataKind.Logs => EstimateLogs(),
        _ => 0,
    };

    /// <summary>同步清理入口（页面在后台线程上调用）。</summary>
    public static long Clear(AppDataKind kind) => kind switch
    {
        AppDataKind.VideoBlocks => ClearVideoBlocks(),
        AppDataKind.PreviewSprites => DeleteDirectory(Path.Combine(Root, "preview-cache")),
        AppDataKind.Images => ClearImages(),
        AppDataKind.Comments => DeleteDirectory(Path.Combine(Root, "comment-disk")),
        AppDataKind.Danmaku => DeleteDirectory(Path.Combine(Root, "danmaku-disk")),
        AppDataKind.WebLoginCache => ClearWebLoginCache(),
        AppDataKind.Logs => ClearLogs(),
        _ => 0,
    };

    /// <summary>
    /// video-cache 的 blocks.bin 有常驻写句柄，先让 VideoDiskCache 放掉再删；
    /// 原生块由播放核在索引锁内清理，旧前缀文件随后一并清理。
    /// </summary>
    private static long ClearVideoBlocks()
    {
        try
        {
            VideoDiskCache.Shutdown();
        }
        catch
        {
            // 关句柄失败也继续尝试删，能删多少算多少
        }

#if !HAS_UNO
        if (RootOverride.Length == 0 && Controls.NativeStageBackend.Enabled)
        {
            PlaybackCachePrefetch.Cancel();
            string native = Path.Combine(Root, "video-cache-native");
            long before = DirectorySize(native);
            int result = Controls.NativePlayerApi.wdy_player_cache_clear();
            if (result != 0) MfLog.Write("cache: native clear failed");
            if (Directory.Exists(native))
            {
                foreach (string file in Directory.EnumerateFiles(native))
                {
                    try { File.Delete(file); } catch (IOException) { }
                }
                DeleteDirectory(Path.Combine(native, "range"));
            }

            return DeleteDirectory(Path.Combine(Root, "video-cache"))
                 + Math.Max(0, before - DirectorySize(native));
        }
#endif
        return DeleteDirectory(Path.Combine(Root, "video-cache"))
             + DeleteDirectory(Path.Combine(Root, "video-cache-native"));
    }

    /// <summary>图片分三处：公开图 images、私信图 im-images、通知与 SMTC 小图。</summary>
    private static long ClearImages()
    {
        try
        {
            ImageDiskCache.ClearAll();
        }
        catch
        {
            // 缓存清理失败不影响其余目录
        }

        try
        {
            ImImageCache.ClearAll();
        }
        catch
        {
            // 同上
        }

        return DeleteDirectory(Path.Combine(Root, "images"))
             + DeleteDirectory(Path.Combine(Root, "im-images"))
             + DeleteDirectory(Path.Combine(Root, "notify-avatars"))
             + DeleteDirectory(Path.Combine(Root, "notify-images"))
             + DeleteDirectory(Path.Combine(Root, "smtc-cover"));
    }

    /// <summary>
    /// 网页登录缓存：删旧 profile 与空壳，当前 `webview2-login\` 保留。
    /// 当前目录在登录/铸罐时被 WebView2 占用，运行中硬删会删一半；旧档才是纯历史残留。
    /// mintjar-profile 只清可重建缓存，保留 Local Storage 里的 guard 私钥。
    /// </summary>
    private static long ClearWebLoginCache()
    {
        long freed = 0;
        try
        {
            foreach (DirectoryInfo dir in new DirectoryInfo(Root).EnumerateDirectories())
            {
                if (!dir.Name.StartsWith("webview2-login", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (dir.Name.Equals("webview2-login", StringComparison.OrdinalIgnoreCase))
                {
                    continue;   // 当前登录/铸罐用的 profile：保留
                }

                freed += DeleteDirectory(dir.FullName);
            }
        }
        catch
        {
            // 目录不存在或不可访问：当作没有旧档
        }

        freed += MintJar.ClearProfileCache(Path.Combine(Root, "mintjar-profile"));
        return freed;
    }

    /// <summary>运行日志：只删根目录的 .log / .log.prev；正在写的文件删不掉就跳过。</summary>
    private static long ClearLogs()
    {
        long freed = 0;
        foreach (string pattern in new[] { "*.log", "*.log.prev" })
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(Root, pattern, SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        long length = new FileInfo(file).Length;
                        File.Delete(file);
                        freed += length;
                    }
                    catch
                    {
                        // mf.log 这类正被写入的文件留到下次启动
                    }
                }
            }
            catch
            {
                // 根目录不可访问：当作没有日志
            }
        }

        return freed;
    }

    private static long EstimateLegacyLoginCache()
    {
        long total = 0;
        try
        {
            foreach (DirectoryInfo dir in new DirectoryInfo(Root).EnumerateDirectories())
            {
                if (dir.Name.StartsWith("webview2-login", StringComparison.OrdinalIgnoreCase)
                    && !dir.Name.Equals("webview2-login", StringComparison.OrdinalIgnoreCase))
                {
                    total += DirectorySize(dir.FullName);
                }
            }
        }
        catch
        {
            // 目录不存在：0
        }

        return total + MintJar.ProfileCacheSize(Path.Combine(Root, "mintjar-profile"));
    }

    private static long EstimateLogs()
    {
        long total = 0;
        foreach (string pattern in new[] { "*.log", "*.log.prev" })
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(Root, pattern, SearchOption.TopDirectoryOnly))
                {
                    try { total += new FileInfo(file).Length; } catch { }
                }
            }
            catch
            {
                // 根目录不可访问：0
            }
        }

        return total;
    }

    private static long DirectorySize(string path)
    {
        long total = 0;
        try
        {
            if (!Directory.Exists(path))
            {
                return 0;
            }

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = System.IO.FileAttributes.ReparsePoint,
                ReturnSpecialDirectories = false,
            };

            foreach (string file in Directory.EnumerateFiles(path, "*", options))
            {
                try { total += new FileInfo(file).Length; } catch { }
            }
        }
        catch
        {
            // 目录不可访问：0
        }

        return total;
    }

    /// <summary>递归删一棵目录；重解析点不跟，单文件失败不影响其余。</summary>
    private static long DeleteDirectory(string path)
    {
        long freed = 0;
        try
        {
            if (!Directory.Exists(path))
            {
                return 0;
            }

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = System.IO.FileAttributes.ReparsePoint,
                ReturnSpecialDirectories = false,
            };

            foreach (string file in Directory.EnumerateFiles(path, "*", options))
            {
                try
                {
                    long length = new FileInfo(file).Length;
                    File.Delete(file);
                    freed += length;
                }
                catch
                {
                    // 被占用/权限不足：跳过
                }
            }

            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch
            {
                // 还有删不掉的文件时保留空壳，下次再试
            }
        }
        catch
        {
            // 整棵目录不可访问：当作没删
        }

        return freed;
    }
}
