using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinDouYin.Contracts;

namespace WinDouYin;

/// <summary>
/// 启动空当的垫底货：从服务端取回、但 <c>Current</c> 从未指向过的可播卡片。
/// <para>
/// 与 <c>feed_seen.txt</c> 分工：那份记「取回过」（presented_ids 去重），这份记「没播过」（启动填充）。
/// 一旦某条被真正播放，就从这份缓存里划掉——所以缓存里剩下的天然是"没看过且可播"的。
/// </para>
/// </summary>
internal static class FeedUnplayedCache
{
    private static readonly string CachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin", "feed_unplayed.json");

    // 缓存只垫启动那一小段；留一页左右即可，避免每次启动先播一大堆旧货。
    internal const int Cap = 12;

    public static List<VideoItem> Load()
    {
        // 设置页那枚开关：关掉就不读盘（已有文件留着，再打开接着用）。
        if (!VideoDiskCache.Enabled)
        {
            return [];
        }

        try
        {
            if (!File.Exists(CachePath))
            {
                return [];
            }

            StoredItem[]? arr = JsonSerializer.Deserialize(
                File.ReadAllText(CachePath), FeedUnplayedJsonContext.Default.StoredItemArray);
            if (arr is null)
            {
                return [];
            }

            List<VideoItem> items = [];
            foreach (StoredItem s in arr)
            {
                if (s.Id.Length == 0 || s.PlayUrl.Length == 0)
                {
                    continue;
                }

                // 签名 URL 会过期，雪碧图字节另存在 video-cache/preview；这里只恢复形状，启动时照样能出预览。
                SeekPreview? preview = s.Preview is { } p && p.Sheets.Length > 0
                    ? new SeekPreview(p.Sheets, p.Frames, p.DurationMs, p.Cols, p.Rows,
                        p.CellWidth, p.CellHeight, p.IntervalMs)
                    : null;
                items.Add(new VideoItem(
                    s.Id, s.Desc, s.Author, s.PlayUrl, s.CoverUrl, s.CreateTime,
                    s.SecUid, s.AuthorId, s.Avatar, s.Digg, s.Comment, s.Collect, s.Share, s.Width, s.Height,
                    new VideoQualitySet(s.Qualities, s.DefaultQualityKey),
                    s.Music, s.FriendRecommender, s.MusicId, s.MusicCover, s.DurationMs, s.Liked,
                    s.MixId, s.MixName, s.MixEpisode, s.MixTotal, PreviewSprite: preview, IsAd: s.IsAd));
            }

            return items;
        }
        catch (Exception)
        {
            // 缓存坏了就当没有：启动不该被一份进度文件绊住。
            return [];
        }
    }

    public static void Save(IReadOnlyList<VideoItem> items)
    {
        // 设置页那枚开关：关掉就不写盘（已有文件留着）。
        if (!VideoDiskCache.Enabled)
        {
            return;
        }

        try
        {
            List<StoredItem> arr = [];
            int start = Math.Max(0, items.Count - Cap);
            for (int i = start; i < items.Count; i++)
            {
                VideoItem v = items[i];
                arr.Add(new StoredItem(
                    v.Id, v.Desc, v.Author, v.PlayUrl, v.CoverUrl, v.CreateTime,
                    v.SecUid, v.AuthorId, v.Avatar, v.Digg, v.Comment, v.Collect, v.Share, v.Width, v.Height,
                    [.. v.Qualities.Items], v.Qualities.DefaultKey,
                    v.Music, v.FriendRecommender, v.MusicId, v.MusicCover, v.DurationMs, v.Liked,
                    v.MixId, v.MixName, v.MixEpisode, v.MixTotal,
                    // URL 照存：磁盘还没落好时，启动阶段可在签名有效期内再取一次；字节落好后不再用它们。
                    v.PreviewSprite is { } p
                        ? new StoredSeekPreview([.. p.Sheets], p.Frames, p.DurationMs, p.Cols, p.Rows,
                            p.CellWidth, p.CellHeight, p.IntervalMs)
                        : null,
                    v.IsAd));
            }

            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            File.WriteAllText(CachePath, JsonSerializer.Serialize(arr, FeedUnplayedJsonContext.Default.ListStoredItem));
        }
        catch (Exception)
        {
            // 进度记录而已，写失败不影响播放。
        }
    }

    /// <summary>可播卡片的落盘形状：档位摊平成数组，避开 IReadOnlyList 在源生成下的接口形状。</summary>
    internal sealed record StoredItem(
        string Id, string Desc, string Author, string PlayUrl, string CoverUrl, long CreateTime,
        string SecUid, string AuthorId, string Avatar, int Digg, int Comment, int Collect, int Share, int Width, int Height,
        VideoQuality[] Qualities, string DefaultQualityKey,
        string Music, string FriendRecommender, string MusicId, string MusicCover, int DurationMs, bool Liked,
        string MixId, string MixName, int MixEpisode, int MixTotal, StoredSeekPreview? Preview = null, bool IsAd = false);

    /// <summary>雪碧图形状：URL 只作记录（多半已过期），真正能用的是 video-cache/preview 里的字节。</summary>
    internal sealed record StoredSeekPreview(
        string[] Sheets, int Frames, int DurationMs, int Cols, int Rows,
        int CellWidth, int CellHeight, int IntervalMs);
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Default)]
[JsonSerializable(typeof(FeedUnplayedCache.StoredItem[]))]
[JsonSerializable(typeof(List<FeedUnplayedCache.StoredItem>))]
[JsonSerializable(typeof(VideoQuality[]))]
[JsonSerializable(typeof(VideoQuality))]
[JsonSerializable(typeof(FeedUnplayedCache.StoredSeekPreview))]
[JsonSerializable(typeof(FeedUnplayedCache.StoredSeekPreview[]))]
internal sealed partial class FeedUnplayedJsonContext : JsonSerializerContext
{
}
