namespace WinDouYin;

/// <summary>
/// 舞台层候场预载幂等的纯判定：只跳过“候场身份下、同一个已请求过的 URL”的重复 Load。
/// 前台（standby=false）的真实目标、URL 改变、空地址都必须放行。
/// </summary>
public static class StandbyPreloadDedupPolicy
{
    public static bool ShouldSkip(bool standby, string requestUrl, string preloadedUrl) =>
        standby
        && requestUrl.Length != 0
        && string.Equals(requestUrl, preloadedUrl, StringComparison.Ordinal);
}
