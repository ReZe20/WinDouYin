using System;
using System.Collections.Generic;
using System.Linq;

namespace WinDouYin.Controls;

#if !HAS_UNO
/// <summary>
/// 预计算启动的唯一入口。NativeStageBackend/页面只调用
/// <see cref="Enqueue"/>；具体用 D3D11 max 还是 NVDEC B2 由
/// <c>WDY_CROP_ENGINE</c> 决定。NVDEC 侧在合并 master 时通过
/// <see cref="RegisterNvdec"/> 注册现有 CropPrecomputeService，不需要再改调用方。
/// </summary>
public static class CropPrecomputeStartup
{
    public static void Enqueue(
        IEnumerable<CropCandidate> candidates,
        CropPriority priority)
    {
        List<CropCandidate> list = candidates.ToList();
        if (list.Count == 0 || IsCropEngineOff())
        {
            return;
        }

        if (IsD3d11CropEngine())
        {
            D3d11CropPrecomputeService.Default.Enqueue(list, priority);
        }
        else
        {
            CropPrecomputeService.Default.Enqueue(list, priority);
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
            CropPrecomputeService.Default.CancelAll();
        }
    }

    private static bool IsD3d11CropEngine() =>
        CropEngineChoices.IsD3d11(CropEngineChoices.RuntimeTag);

    private static bool IsCropEngineOff() =>
        CropEngineChoices.IsOff(CropEngineChoices.RuntimeTag);
}
#endif