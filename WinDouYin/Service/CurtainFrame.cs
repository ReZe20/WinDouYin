namespace WinDouYin.Service;

/// <summary>
/// 一条「这一条视频自己的第一帧」：留给换台幕布用。
///
/// 只存降采样后的 BGRA 原始像素（默认 480 宽），不存整条管线：
/// 1080p 全尺寸一帧是 8.3MB，480×270 只要 0.5MB——幕布是一张静止图，
/// 铺满视频区之后看不出差别，但内存差了一个数量级。
///
/// <see cref="VideoWidth"/>/<see cref="VideoHeight"/> 是**视频自身**的尺寸，不是位图尺寸：
/// 幕布要按它做与出画口一致的 Uniform 等比，构图才不会在揭开那一刻跳一下。
/// </summary>
public sealed class CurtainFrame
{
    public required string ItemId { get; init; }

    public required string Url { get; init; }

    /// <summary>BGRA8，行优先、自上而下；长度 = GrabWidth * GrabHeight * 4。</summary>
    public required byte[] Pixels { get; init; }

    public required int GrabWidth { get; init; }

    public required int GrabHeight { get; init; }

    public required int VideoWidth { get; init; }

    public required int VideoHeight { get; init; }

    /// <summary>这一帧对应的时间点（看过的那条是续播点附近，不是 0 秒）。</summary>
    public TimeSpan Position { get; init; }
}
