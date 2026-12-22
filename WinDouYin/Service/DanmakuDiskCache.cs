using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinDouYin.Contracts;

namespace WinDouYin.Service;

/// <summary>
/// 弹幕首页的落盘缓存：冷启动打开某条时先把 0ms 起的第一页（32 秒窗口）铺上，
/// 不必等 danmaku/get_v2 回来；续页仍由播放进度照常驱动。
/// <para>
/// 只存纯数据 DanmakuItem[] + 下一页游标，不存跑着的动画/道位。关掉磁盘缓存开关后不读写。
/// 弹幕会变（新弹幕/点赞），TTL 到了就当没有、重发网络。
/// </para>
/// </summary>
internal static class DanmakuDiskCache
{
    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin", "danmaku-disk");

    private const int TtlMs = 15 * 60 * 1000;

    internal sealed record Entry(long StoredAtMs, long NextStartMs, DanmakuItem[] Items);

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

    public static void Save(string id, DanmakuPage page)
    {
        if (!VideoDiskCache.Enabled || id.Length == 0 || page.Items.Count == 0)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Dir);
            var entry = new Entry(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), page.NextStartMs, [.. page.Items]);
            File.WriteAllText(PathFor(id), JsonSerializer.Serialize(entry, DanmakuDiskJsonContext.Default.Entry));
        }
        catch (Exception)
        {
            // 进度记录而已，写失败不影响弹幕。
        }
    }

    /// <summary>命中且未过期就返回首页；否则 null，调用方照旧走网络。</summary>
    public static DanmakuPage? Load(string id)
    {
        if (!VideoDiskCache.Enabled || id.Length == 0)
        {
            return null;
        }

        try
        {
            string path = PathFor(id);
            if (!File.Exists(path))
            {
                return null;
            }

            Entry? e = JsonSerializer.Deserialize(File.ReadAllText(path), DanmakuDiskJsonContext.Default.Entry);
            if (e is null || e.Items.Length == 0 ||
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - e.StoredAtMs is < 0 or > TtlMs)
            {
                return null;
            }

            return new DanmakuPage(e.Items, e.NextStartMs);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string PathFor(string id) => Path.Combine(Dir, id + ".json");
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Default)]
[JsonSerializable(typeof(DanmakuDiskCache.Entry))]
[JsonSerializable(typeof(DanmakuItem[]))]
[JsonSerializable(typeof(DanmakuItem))]
[JsonSerializable(typeof(IReadOnlyList<DanmakuItem>))]
internal sealed partial class DanmakuDiskJsonContext : JsonSerializerContext
{
}
