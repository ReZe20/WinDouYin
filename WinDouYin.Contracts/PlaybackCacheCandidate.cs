using System.Collections.Generic;

namespace WinDouYin.Contracts;

/// <summary>
/// 播放缓存预取候选：一条件目 + 它的官方清晰度表。方向由宿主实际换台方向给出，
/// <c>Distance</c> 是离当前条的相对距离（0 = 当前，1 = 紧邻下一条）。
/// <para>这里不带 ShadowUrl，也不带签名 URL 之外的任何认证信息；
/// 实际下载哪一档由舞台按当前设置从 <see cref="Qualities"/> 里挑。</para>
/// </summary>
public sealed record PlaybackCacheCandidate(
    string VideoId,
    VideoQualitySet Qualities,
    string DefaultUrl,
    int Direction,
    int Distance);

/// <summary>
/// 清晰度选档纯逻辑，与 <c>MfStageControl.PickKey</c> 同一口径。
/// 预取不能拿最高码率瞎猜，必须复用用户在设置里选的那一档及其缺档回退方向。
/// </summary>
public static class QualityPicker
{
    public static string Pick(
        IReadOnlyList<VideoQuality> items,
        string selectedKey,
        bool originalUsable,
        bool preferHigher)
    {
        if (items.Count == 0 || selectedKey.Length == 0)
        {
            return string.Empty;
        }

        if (items.Any(q => q.Key == selectedKey)
            && (selectedKey != VideoQuality.OriginalKey || originalUsable))
        {
            return selectedKey;
        }

        // 原画缺失/本会话失败：退到最高数字档，不往低档掉。
        if (selectedKey == VideoQuality.OriginalKey)
        {
            return items.FirstOrDefault(static q => q.Key != VideoQuality.OriginalKey)?.Key
                ?? string.Empty;
        }

        if (!int.TryParse(selectedKey, out _))
        {
            return string.Empty;
        }

        // 端点只在数字档里取，不把没打算看原画的视频抬到原画流量。
        List<VideoQuality> numeric = [.. items.Where(static q => q.Key != VideoQuality.OriginalKey)];
        if (numeric.Count == 0)
        {
            return string.Empty;
        }

        return preferHigher ? numeric[0].Key : numeric[^1].Key;
    }
}
