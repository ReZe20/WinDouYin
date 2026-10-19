using WinDouYin.Native;

namespace WinDouYin.Views;

/// <summary>
/// 舞台要的一条视频。推荐流和消息分享卡的数据结构不同，进页面之前都在这里摊平成同一份，
/// <see cref="VideoPage"/> 只认它，不再反过来依赖某个列表的 ViewModel。
/// </summary>
public sealed record VideoEntry(
    string Id, string Source, string Cover, int Width, int Height,
    string Author, string Desc, string Avatar, string TimeText,
    int Digg, int Comment, int Collect, int Share,
    NativeQualities Qualities, string Music = "", string AuthorId = "")
{
    /// <summary>还没装条目时的占位，避免 x:Bind 先撞 null。</summary>
    public static VideoEntry Empty { get; } = new(
        string.Empty, string.Empty, string.Empty, 0, 0, string.Empty, string.Empty,
        string.Empty, string.Empty, 0, 0, 0, 0, NativeQualities.Empty);

    public string DiggText => CountText.Format(Digg);

    public string CommentText => CountText.Format(Comment);

    public string CollectText => CountText.Format(Collect);

    public string ShareText => CountText.Format(Share);

    public static VideoEntry From(NativeCard card) => new(
        card.Id, card.Play, card.Cover, card.Width, card.Height, card.Author, card.Desc, card.Avatar,
        RelativeTime.Format(card.CreateTime), card.Digg, card.Comment, card.Collect, card.Share,
        card.Qualities, card.Music, card.AuthorId);

    public static VideoEntry TakenDown(string id) => new(
        id, string.Empty, string.Empty, 0, 0, string.Empty, "这条视频已下架或不存在，无法播放",
        string.Empty, string.Empty, 0, 0, 0, 0, NativeQualities.Empty);
}
