using WinDouYin.Contracts;
using WinDouYin.Models;

namespace WinDouYin.Views;

/// <summary>
/// 舞台要的一条视频。推荐流和消息分享卡的数据结构不同，进页面之前都在这里摊平成同一份，
/// <see cref="VideoPage"/> 只认它，不再反过来依赖某个列表的 ViewModel。
/// </summary>
/// <param name="StartPositionMs">进页后第一发装源前要跳到的位置（毫秒）；0 = 从头放。历史档由 play_progress 带进来。</param>
public sealed record VideoEntry(
    string Id, string Source, string Cover, int Width, int Height,
    string Author, string Desc, string Avatar, string TimeText,
    int Digg, int Comment, int Collect, int Share,
    VideoQualitySet Qualities, string Music = "", string AuthorId = "", string AuthorSecUid = "",
    string FriendRecommender = "", string MusicId = "", string MusicCover = "",
    string Kind = "", string Article = "",
    string MixId = "", string MixName = "", int MixEpisode = 0, int MixTotal = 0,
    int DurationMs = 0, IReadOnlyList<CommentMentionItem>? Mentions = null, int StartPositionMs = 0,
    SeekPreview? PreviewSprite = null)
{
    /// <summary>时长文案（「01:23」/「1:02:03」）；不知道时长就是空串，详情页整行不摆。</summary>
    public string DurationText
    {
        get
        {
            if (DurationMs <= 0)
            {
                return string.Empty;
            }

            TimeSpan span = TimeSpan.FromMilliseconds(DurationMs);
            return span.TotalHours >= 1
                ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
                : $"{span.Minutes:00}:{span.Seconds:00}";
        }
    }

    /// <summary>还没装条目时的占位，避免 x:Bind 先撞 null。</summary>
    public static VideoEntry Empty { get; } = new(
        string.Empty, string.Empty, string.Empty, 0, 0, string.Empty, string.Empty,
        string.Empty, string.Empty, 0, 0, 0, 0, VideoQualitySet.Empty);

    /// <summary>这条视频在不在某个合集里（<see cref="MixId"/> 非空即算）。</summary>
    public bool HasMix => MixId.Length > 0;

    /// <summary>合集入口卡的标题：合集名（没名字时用「合集」兜；不在合集里就空串，整卡不摆）。</summary>
    public string MixTitle => MixId.Length == 0
        ? string.Empty
        : MixName.Length > 0 ? MixName : "合集";

    /// <summary>合集入口卡的副行：「第 5 集 / 共 177 集」。集号缺就只报总数，两样都缺就空。</summary>
    public string MixProgress
    {
        get
        {
            if (MixId.Length == 0)
            {
                return string.Empty;
            }

            if (MixEpisode <= 0)
            {
                return MixTotal > 0 ? $"共 {MixTotal} 集" : string.Empty;
            }

            return MixTotal > 0 ? $"第 {MixEpisode} 集 / 共 {MixTotal} 集" : $"第 {MixEpisode} 集";
        }
    }

    /// <summary>这条是不是长文（<c>article://</c>）：舞台上不装播放器，只有阅读层；
    /// 阅读层与视频页同口径：不铺底色，透出窗口那层亚克力。
    /// 前缀与 <c>NativeFeed.ArticleScheme</c> 同值（那一枚是 internal，视图这层只能自己写一份）。</summary>
    public bool IsArticle => Source.StartsWith("article://", StringComparison.Ordinal);

    /// <summary>
    /// Shadow URL used by the host-side crop precomputer. Prefer a real
    /// ~540p rendition; if none exists, derive ratio=540p from the play URL.
    /// This never opens a player.
    /// </summary>
    public string CropShadowUrl
    {
        get
        {
            VideoQuality? nearest = null;
            int nearestDistance = int.MaxValue;
            foreach (VideoQuality quality in Qualities.Items)
            {
                if (quality.Url.Length == 0 || quality.Height <= 0)
                {
                    continue;
                }
                int distance = Math.Abs(quality.Height - 540);
                if (distance < nearestDistance)
                {
                    nearestDistance = distance;
                    nearest = quality;
                }
            }
            if (nearest is not null)
            {
                return nearest.Url;
            }
            if (Source.Contains("douyin.com/aweme/v1/play/", StringComparison.Ordinal)
                && Source.Contains("video_id=", StringComparison.Ordinal))
            {
                string derived = System.Text.RegularExpressions.Regex.Replace(
                    Source, @"([?&])ratio=[^&]*", "$1ratio=540p",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!derived.Contains("ratio=", StringComparison.Ordinal))
                {
                    derived += (derived.Contains('?') ? "&" : "?") + "ratio=540p";
                }
                return derived;
            }
            return string.Empty;
        }
    }

    public string DiggText => CountText.Format(Digg);
    public string CommentText => CountText.Format(Comment);

    public string CollectText => CountText.Format(Collect);

    public string ShareText => CountText.Format(Share);

    /// <summary>AuthorSecUid 是给「点作者进主页」用的：<c>user/profile/other</c> 只认 sec_user_id，
    /// 光有 uid（AuthorId）进不去，所以这里把它一起摊平带过来。</summary>
    public static VideoEntry From(VideoCard card) => new(
        card.Id, card.Play, card.Cover, card.Width, card.Height, card.Author, card.Desc, card.Avatar,
        RelativeTime.Format(card.CreateTime), card.Digg, card.Comment, card.Collect, card.Share,
        card.Qualities, card.Music, card.AuthorId, card.SecUid, card.FriendRecommender,
        card.MusicId, card.MusicCover, card.Kind, card.Article,
        card.MixId, card.MixName, card.MixEpisode, card.MixTotal, card.DurationMs, card.Mentions,
        PreviewSprite: card.PreviewSprite);

    public static VideoEntry TakenDown(string id) => new(
        id, string.Empty, string.Empty, 0, 0, string.Empty, "这条视频已下架或不存在，无法播放",
        string.Empty, string.Empty, 0, 0, 0, 0, VideoQualitySet.Empty);

    /// <summary>
    /// 自动保存到本机的那一份：Source 直接指向本地文件，Qualities 留空让舞台直接播 Source；
    /// 元数据优先用保存时落账的详情快照，旧账缺字段时用消息正文里的标题/封面/作者兜底。
    /// </summary>
    public static VideoEntry FromSaved(
        SavedShareVideo saved, string fallbackTitle = "", string fallbackCover = "", string fallbackAuthor = "")
    {
        string title = saved.Title.Length > 0 ? saved.Title : fallbackTitle;
        string desc = saved.Desc.Length > 0 ? saved.Desc : title;
        string cover = saved.Cover.Length > 0 ? saved.Cover : fallbackCover;
        string author = saved.Author.Length > 0 ? saved.Author : fallbackAuthor;
        return new VideoEntry(
            saved.VideoId, saved.FilePath, cover, saved.Width, saved.Height,
            author, desc, saved.Avatar,
            saved.CreateTime > 0 ? RelativeTime.Format(saved.CreateTime) : string.Empty,
            saved.Digg, saved.Comment, saved.Collect, saved.Share,
            VideoQualitySet.Empty,
            AuthorId: saved.AuthorId,
            AuthorSecUid: saved.SecUid,
            Kind: saved.Kind,
            DurationMs: saved.DurationMs);
    }
}
