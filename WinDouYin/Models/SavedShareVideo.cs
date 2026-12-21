namespace WinDouYin.Models;

/// <summary>
/// 自动保存到本机的一条分享视频：本地文件路径 + 保存时取到的详情卡片元数据快照。
/// 聊天里点分享卡时优先用它拼 <see cref="Views.VideoEntry"/>，离线/下架也能直接播本地文件；
/// 没存过才回落到官网详情接口。
/// </summary>
public sealed record SavedShareVideo(
    string ConversationId,
    string VideoId,
    string FilePath,
    string Title,
    string Desc,
    string Author,
    string AuthorId,
    string SecUid,
    string Avatar,
    string Cover,
    string Kind,
    int Width,
    int Height,
    int DurationMs,
    int Digg,
    int Comment,
    int Collect,
    int Share,
    long CreateTime,
    long SavedAtSeconds)
{
    public bool HasFile => !string.IsNullOrEmpty(FilePath) && File.Exists(FilePath);
}
