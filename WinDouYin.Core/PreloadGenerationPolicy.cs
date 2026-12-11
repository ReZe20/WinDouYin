namespace WinDouYin;

/// <summary>
/// 前台 Open 到底要不要取消在飞预载的纯判定。
/// 关键：预载完成时 _preloadingPath 已清空；此时 Open 必须保留已完成的候选，
/// 不能把空串当成“目标不同”而递增预载代次。
/// </summary>
public static class PreloadGenerationPolicy
{
    public static bool ShouldCancelInFlight(string inFlightPath, string openPath) =>
        inFlightPath.Length != 0
        && !string.Equals(inFlightPath, openPath, StringComparison.Ordinal);
}
