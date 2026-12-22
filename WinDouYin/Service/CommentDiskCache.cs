using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinDouYin.Contracts;

namespace WinDouYin.Service;

/// <summary>
/// 评论首页的落盘缓存：冷启动打开某条时先铺这份，不必转圈等 comment/list 回来。
/// <para>
/// 只存**纯数据**（CommentItem[] + 游标/总数），不存行 VM——行里有 Action 委托与已解码位图，
/// 跨进程没法还原。还原时走舞台的 BuildCommentRows 重建行，头像/图片交给各自的全局 LRU 现取。
/// </para>
/// 一份文件存最近若干条，按账号及 aweme_id 索引；评论会变（新评论/删除），TTL 到了就当没有、重发网络。
/// </summary>
internal static class CommentDiskCache
{
    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin", "comment-disk");

    // 评论会变，留太久不如重取；与进程内快照的 15 分钟同口径。
    private const int TtlMs = 15 * 60 * 1000;

    internal sealed record Entry(long StoredAtMs, long Cursor, bool HasMore, int Total, CommentItem[] Items);

    /// <summary>启动清扫：删掉超过 15 分钟 TTL 的落盘文件（缓存按 TTL 失效，但旧文件一直没人删）。</summary>
    public static void SweepExpired()
    {
        try
        {
            if (!Directory.Exists(Dir))
            {
                return;
            }

            DateTime cutoff = DateTime.UtcNow.AddMilliseconds(-TtlMs);
            foreach (string file in Directory.EnumerateFiles(Dir, "*.json"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
                    }
                }
                catch
                {
                    // 单个删不掉就下次再试
                }
            }
        }
        catch
        {
            // 清扫失败不影响评论/弹幕
        }
    }

    private static readonly SemaphoreSlim Writer = new(1, 1);

    public static async Task SaveAsync(string uid, string id, CommentPage page, int epoch)
    {
        if (!VideoDiskCache.Enabled || id.Length == 0 || page.Items.Count == 0) return;

        var entry = new Entry(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            page.Cursor, page.HasMore, page.Total, [.. page.Items]);
        await Writer.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(() => Save(uid, id, entry, epoch)).ConfigureAwait(false);
        }
        finally
        {
            Writer.Release();
        }
    }

    private static void Save(string uid, string id, Entry entry, int epoch)
    {
        bool Active() => VideoDiskCache.Enabled && epoch == CommentSnapshotCacheHub.Epoch;
        if (!Active()) return;
        string temporary = Path.Combine(Dir, Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(entry, CommentDiskJsonContext.Default.Entry));
            if (Active()) File.Move(temporary, PathFor(uid, id), overwrite: true);
        }
        catch (Exception)
        {
            // 缓存写入失败不影响评论展示。
        }
        finally
        {
            try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>命中且未过期就返回第一页数据；否则 null，调用方照旧走网络。</summary>
    public static CommentPage? Load(string uid, string id)
    {
        // 设置页那枚开关：关掉就不读盘。
        if (!VideoDiskCache.Enabled)
        {
            return null;
        }

        if (id.Length == 0)
        {
            return null;
        }

        try
        {
            string path = PathFor(uid, id);
            if (!File.Exists(path))
            {
                return null;
            }

            Entry? e = JsonSerializer.Deserialize(File.ReadAllText(path), CommentDiskJsonContext.Default.Entry);
            if (e is null || e.Items.Length == 0 ||
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - e.StoredAtMs is < 0 or > TtlMs)
            {
                return null;
            }

            return new CommentPage(e.Items, e.Cursor, e.HasMore, e.Total);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string PathFor(string uid, string id)
    {
        byte[] key = System.Text.Encoding.UTF8.GetBytes($"{uid.Length}:{uid}{id}");
        return Path.Combine(Dir, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(key)) + ".json");
    }
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Default)]
[JsonSerializable(typeof(CommentDiskCache.Entry))]
[JsonSerializable(typeof(CommentItem[]))]
[JsonSerializable(typeof(CommentItem))]
[JsonSerializable(typeof(CommentImageItem))]
[JsonSerializable(typeof(CommentStickerItem))]
[JsonSerializable(typeof(CommentMentionItem))]
[JsonSerializable(typeof(ReplyItem))]
[JsonSerializable(typeof(IReadOnlyList<CommentItem>))]
internal sealed partial class CommentDiskJsonContext : JsonSerializerContext
{
}
