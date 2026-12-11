namespace WinDouYin;

/// <summary>候场预载候选能否被前台 Open 接管的纯决策；不依赖播放器类型。</summary>
public enum PreloadAdoptDecision
{
    /// <summary>候选不存在、未出首帧、代次过期、地址或 DPI 对不上：不得接管。</summary>
    Reject,

    /// <summary>接管候选，尺寸已经一致，不需要 Resize。</summary>
    AdoptNoResize,

    /// <summary>接管候选，但先把候选 Resize 到前台请求尺寸。</summary>
    AdoptWithResize,

    /// <summary>候选 Resize 失败：释放候选并改走干净冷开，禁止 attach 旧尺寸交换链。</summary>
    ColdOpenAfterResizeFailure,
}

public static class PreloadAdoptPolicy
{
    public static PreloadAdoptDecision Decide(
        bool candidatePresent,
        bool candidateHasFrame,
        long candidateGeneration,
        long currentPreloadGeneration,
        string candidatePath,
        string requestPath,
        float candidateScaleX,
        float requestScaleX,
        float candidateScaleY,
        float requestScaleY,
        uint candidateWidth,
        uint candidateHeight,
        uint requestWidth,
        uint requestHeight,
        bool? resizeSucceeded = null)
    {
        if (!candidatePresent || !candidateHasFrame)
        {
            return PreloadAdoptDecision.Reject;
        }
        if (candidateGeneration != currentPreloadGeneration)
        {
            return PreloadAdoptDecision.Reject;
        }
        if (!string.Equals(candidatePath, requestPath, StringComparison.Ordinal))
        {
            return PreloadAdoptDecision.Reject;
        }
        if (candidateScaleX != requestScaleX || candidateScaleY != requestScaleY)
        {
            return PreloadAdoptDecision.Reject;
        }

        bool needsResize = candidateWidth != requestWidth || candidateHeight != requestHeight;
        if (!needsResize)
        {
            return PreloadAdoptDecision.AdoptNoResize;
        }
        return resizeSucceeded == false
            ? PreloadAdoptDecision.ColdOpenAfterResizeFailure
            : PreloadAdoptDecision.AdoptWithResize;
    }
}
