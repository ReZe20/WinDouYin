using System;
using System.Collections.Generic;
using System.Linq;

namespace WinDouYin.Controls;

/// <summary>预计算请求的公共形态；B2/NVDEC 与 D3D11 共用。</summary>
public sealed record CropWorkCandidate(
    string VideoId,
    string ShadowUrl,
    int SourceWidth,
    int SourceHeight);

public enum CropWorkPriority
{
    Next,
    Background,
}

#if !HAS_UNO
/// <summary>
/// 预计算启动的唯一入口。NativeStageBackend/页面只调用
/// <see cref="Enqueue"/>；具体用 D3D11 max 还是 NVDEC B2 由
/// <c>WDY_CROP_ENGINE</c> 决定。NVDEC 侧在合并 master 时通过
/// <see cref="RegisterNvdec"/> 注册现有 CropPrecomputeService，不需要再改调用方。
/// </summary>
public static class CropPrecomputeStartup
{
    private static Action<IReadOnlyList<CropWorkCandidate>, CropWorkPriority>? _nvdecEnqueue;
    private static Action? _nvdecCancel;

    /// <summary>由 NVDEC/B2 宿主注册；D3D11-only 树可以不注册。</summary>
    public static void RegisterNvdec(
        Action<IReadOnlyList<CropWorkCandidate>, CropWorkPriority> enqueue,
        Action? cancel = null)
    {
        _nvdecEnqueue = enqueue;
        _nvdecCancel = cancel;
    }

    public static void Enqueue(
        IEnumerable<CropWorkCandidate> candidates,
        CropWorkPriority priority)
    {
        List<CropWorkCandidate> list = candidates.ToList();
        if (list.Count == 0 || IsCropEngineOff())
        {
            return;
        }

        if (IsD3d11CropEngine())
        {
            D3d11CropPrecomputeService.Default.Enqueue(list, priority);
            return;
        }

        if (_nvdecEnqueue is not null)
        {
            _nvdecEnqueue(list, priority);
        }
    }

    public static void CancelAll()
    {
        if (IsCropEngineOff())
        {
            return;
        }

        if (IsD3d11CropEngine())
        {
            D3d11CropPrecomputeService.Default.CancelAll();
        }
        else
        {
            _nvdecCancel?.Invoke();
        }
    }

    private static bool IsD3d11CropEngine() =>
        CropEngineChoices.IsD3d11(CropEngineChoices.RuntimeTag);

    private static bool IsCropEngineOff() =>
        CropEngineChoices.IsOff(CropEngineChoices.RuntimeTag);
}
#endif