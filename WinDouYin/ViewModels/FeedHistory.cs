using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinDouYin.Contracts;

namespace WinDouYin;

/// <summary>刻度条使用常驻摘要。旧条目的档位和雪碧图只在回访时还原。</summary>
internal sealed class FeedHistory
{
    private const int RecentCount = 400;
    private readonly List<VideoItem> _items = [];
    private readonly Dictionary<string, byte[]> _packed = new(StringComparer.Ordinal);

    public int Count => _items.Count;
    public long EstimatedBytes { get; private set; }
    public VideoItem Summary(int index) => _items[index];

    public VideoItem this[int index]
    {
        get
        {
            VideoItem item = _items[index];
            if (!_packed.TryGetValue(item.Id, out byte[]? bytes)) return item;
            using var source = new MemoryStream(bytes, writable: false);
            using var stream = new BrotliStream(source, CompressionMode.Decompress);
            var details = JsonSerializer.Deserialize(stream, FeedHistoryJsonContext.Default.PlaybackDetails)!;
            return item with { Qualities = details.Qualities, PreviewSprite = details.Preview };
        }
    }

    public void Add(VideoItem item) => Insert(Count, item);

    public void Insert(int index, VideoItem item)
    {
        _items.Insert(index, item);
        EstimatedBytes += 2L * (item.Id.Length + item.Desc.Length + item.Author.Length + item.PlayUrl.Length
            + item.CoverUrl.Length + item.SecUid.Length + item.AuthorId.Length + item.Avatar.Length
            + item.Music.Length + item.MusicId.Length + item.FriendRecommender.Length + item.MusicCover.Length
            + item.MixId.Length + item.MixName.Length + 256) + DetailBytes(item);
        if (Count <= RecentCount) return;

        int cold = Math.Min(index, Count - RecentCount - 1);
        VideoItem older = _items[cold];
        long size = DetailBytes(older);
        if (size == 0) return;

        using var buffer = new MemoryStream();
        using (var stream = new BrotliStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            JsonSerializer.Serialize(stream, new PlaybackDetails(older.Qualities, older.PreviewSprite),
                FeedHistoryJsonContext.Default.PlaybackDetails);
        }
        if (buffer.Length >= size) return;

        _packed.Add(older.Id, buffer.ToArray());
        _items[cold] = older with { Qualities = VideoQualitySet.Empty, PreviewSprite = null };
        EstimatedBytes += buffer.Length - size;
    }

    private static long DetailBytes(VideoItem item) =>
        2L * (item.Qualities.Items.Sum(q => q.Key.Length + q.Label.Length + q.Url.Length)
            + (item.PreviewSprite?.Sheets.Sum(url => url.Length) ?? 0));
}

internal sealed record PlaybackDetails(VideoQualitySet Qualities, SeekPreview? Preview);

[JsonSerializable(typeof(PlaybackDetails))]
internal sealed partial class FeedHistoryJsonContext : JsonSerializerContext { }
