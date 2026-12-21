using WinDouYin.Contracts;
using WinDouYin.Models;
using WinDouYin.Views;

namespace WinDouYin.Service;

/// <summary>
/// 聊天分享卡的视频来源解析：先认「分享自动保存」落到本机的那一份（直接本地播放，
/// 离线/下架也能放），没有本地文件才走官网详情接口。
/// 点击分享卡与上下文上一/下一共用这一条，不在各入口重复判本地文件。
/// </summary>
public static class ShareVideoResolver
{
    /// <summary>
    /// 只查本地：命中并文件还在就拼成可播放的 VideoEntry。未命中或文件已被删返回 false，
    /// 调用方继续走官网详情。消息正文自带的标题/封面/作者作为旧账缺元数据时的兜底。
    /// </summary>
    public static bool TryBuildLocal(
        string conversationId, string videoId, out VideoEntry video,
        string fallbackTitle = "", string fallbackCover = "", string fallbackAuthor = "")
    {
        video = VideoEntry.Empty;
        if (!ShareAutoSaveService.TryGetSavedVideo(conversationId, videoId, out SavedShareVideo saved))
        {
            return false;
        }

        video = VideoEntry.FromSaved(saved, fallbackTitle, fallbackCover, fallbackAuthor);
        MfLog.Write("app: 分享卡走本地播放 · " + videoId + " · " + saved.FilePath);
        return true;
    }

    /// <summary>
    /// 解析一条分享视频：本地已保存就立刻返回本地版（不碰网络）；否则取官网详情，
    /// 取不到/下架回 <see cref="VideoEntry.TakenDown"/>（与原先的点击链一致）。
    /// </summary>
    public static async Task<VideoEntry> ResolveAsync(
        string conversationId, string videoId,
        string fallbackTitle = "", string fallbackCover = "", string fallbackAuthor = "",
        CancellationToken ct = default)
    {
        await ShareAutoSaveService.EnsureSavedIndexReadyAsync();
        if (TryBuildLocal(conversationId, videoId, out VideoEntry local, fallbackTitle, fallbackCover, fallbackAuthor))
        {
            return local;
        }

        (VideoCard? card, bool takenDown) =
            await Task.Run(() => Douyin.Feed.VideoDetailProbeAsync(videoId, ct), ct);
        return takenDown || card is null ? VideoEntry.TakenDown(videoId) : VideoEntry.From(card);
    }
}
