namespace WinDouYin.Service;

/// <summary>设置→消息「清理本地聊天数据」里可以勾选的一类。</summary>
public enum ImCleanupItem
{
    /// <summary>消息正文 + 全文索引（当前账号），清完历史搜索就搜不到已存的消息。</summary>
    Messages,

    /// <summary>会话列表快照（当前账号）：备注名/原名/头像地址/最后一条摘要。</summary>
    Conversations,

    /// <summary>撤回原文留档（当前账号，AES-GCM 那份）。</summary>
    Recall,

    /// <summary>图片缓存：公开图与已解密的私信图，按文件名看不出归属，是全局清理。</summary>
    Images,
}

/// <summary>一类清理的结果，给对话框汇总"清掉了多少"。</summary>
public sealed record ImCleanupResult(ImCleanupItem Item, string Label, long FreedBytes);

/// <summary>
/// 把散在 Core 各个 Store 里的清理口收在一处，给设置页一个入口。
/// <para>
/// 各 Store 自己负责"安全删"的细节（SQLite 连接池、WAL 伴生文件、延迟写作废），这里只做编排、
/// 估大小、抬事件。Core 不认识 UI，所以界面刷新走 <see cref="Cleared"/>：MessagesPanel 订阅后
/// 把聊天和会话列表状态一起归零，免得屏上还留着刚被删掉的消息。
/// </para>
/// 清理是「当前账号」维度的（图片缓存除外）；没登录时 <see cref="HasAccount"/> 为 false，
/// 调用方应先提示登录，别清到匿名那一份。
/// </summary>
public static class ImDataCleanup
{
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    private static readonly string PublicImages = Path.Combine(Folder, "images");
    private static readonly string ChatImages = Path.Combine(Folder, "im-images");

    /// <summary>清完后抬一发，让聊天面板把屏上的旧消息/旧会话撤掉。</summary>
    public static event EventHandler? Cleared;

    public static bool HasAccount => ImMessageStore.HasAccount;

    public static string LabelOf(ImCleanupItem item) => item switch
    {
        ImCleanupItem.Messages => "聊天记录与全文索引",
        ImCleanupItem.Conversations => "会话列表快照",
        ImCleanupItem.Recall => "撤回原文留档",
        ImCleanupItem.Images => "图片缓存",
        _ => string.Empty,
    };

    /// <summary>对话框里显示"预计可释放"用。只 stat 文件，不建库、不读正文。</summary>
    public static long Estimate(ImCleanupItem item)
    {
        string key = ImMessageStore.AccountKey;
        try
        {
            return item switch
            {
                ImCleanupItem.Messages => SizeOf(
                    Path.Combine(Folder, "im-msg." + key + ".db"),
                    Path.Combine(Folder, "im-msg." + key + ".db-wal"),
                    Path.Combine(Folder, "im-msg." + key + ".db-shm"),
                    Path.Combine(Folder, "im-fts." + key + ".db"),
                    Path.Combine(Folder, "im-fts." + key + ".db-wal"),
                    Path.Combine(Folder, "im-fts." + key + ".db-shm")),
                ImCleanupItem.Conversations => SizeOf(
                    Path.Combine(Folder, "im-conv." + key + ".db"),
                    Path.Combine(Folder, "im-conv." + key + ".db-wal"),
                    Path.Combine(Folder, "im-conv." + key + ".db-shm")),
                ImCleanupItem.Recall => SizeOf(Path.Combine(Folder, "im-recall." + key + ".json")),
                ImCleanupItem.Images => DirectorySize(PublicImages) + DirectorySize(ChatImages),
                _ => 0,
            };
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>按勾选执行清理，返回每一类实际释放的字节数。</summary>
    public static IReadOnlyList<ImCleanupResult> Clear(IReadOnlyList<ImCleanupItem> items)
    {
        var result = new List<ImCleanupResult>(items.Count);
        foreach (ImCleanupItem item in items)
        {
            long before = Estimate(item);
            switch (item)
            {
                case ImCleanupItem.Messages:
                    ImMessageStore.ClearAll();
                    break;
                case ImCleanupItem.Conversations:
                    ImConversationStore.ClearAll();
                    break;
                case ImCleanupItem.Recall:
                    ImRecallStore.ClearAll();
                    break;
                case ImCleanupItem.Images:
                    ClearImages();
                    break;
            }

            long after = Estimate(item);
            result.Add(new ImCleanupResult(item, LabelOf(item), Math.Max(0, before - after)));
        }

        // 就算某项一个字节都没删（库本来就不存在），内存本子也可能已清空，一样让界面归零。
        Cleared?.Invoke(null, EventArgs.Empty);
        return result;
    }

    private static void ClearImages()
    {
        ImageDiskCache.ClearAll();   // images\ 下的公开图
        ImImageCache.ClearAll();     // im-images\ 下私信图的密文缓存
    }

    private static long SizeOf(params string[] paths)
    {
        long total = 0;
        foreach (string path in paths)
        {
            try
            {
                if (File.Exists(path))
                {
                    total += new FileInfo(path).Length;
                }
            }
            catch
            {
                // 文件被占用/权限不足就当 0，不能把对话框带崩
            }
        }

        return total;
    }

    private static long DirectorySize(string folder)
    {
        long total = 0;
        try
        {
            if (!Directory.Exists(folder))
            {
                return 0;
            }

            foreach (string file in Directory.EnumerateFiles(folder))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch
                {
                    // 单个文件读不到就跳过
                }
            }
        }
        catch
        {
            // 枚举失败就当 0
        }

        return total;
    }
}
