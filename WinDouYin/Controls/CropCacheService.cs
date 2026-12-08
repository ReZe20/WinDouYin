using System;
using System.IO;

namespace WinDouYin.Controls;

/// <summary>
/// 视频裁剪缓存的唯一清理入口。D3D11 max 与 B2-Lite 各有一份磁盘文件
/// （<c>crop-cache-d3d11.json</c> / <c>crop-cache.json</c>），mpv 路径另有
/// 一份按 URL 记在进程内的 <see cref="MpvStageBackend"/> 缓存；三处一起清，
/// 避免只删磁盘文件、当前进程仍拿旧矩形。
/// </summary>
public static class CropCacheService
{
    /// <summary>删除裁剪缓存文件并清空进程内缓存，返回删掉的文件数。</summary>
    public static int Clear()
    {
        int removed = 0;
        string directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WinDouYin");
        try
        {
            if (Directory.Exists(directory))
            {
                // crop-cache.json（B2）与 crop-cache-d3d11.json（D3D11 max）都要清。
                foreach (string path in Directory.EnumerateFiles(directory, "crop-cache*"))
                {
                    try
                    {
                        File.Delete(path);
                        removed++;
                    }
                    catch (Exception ex)
                    {
                        MfLog.Write($"settings: 删除裁剪缓存失败 · {Path.GetFileName(path)} · {ex.GetType().Name} · {ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            MfLog.Write($"settings: 枚举裁剪缓存失败 · {ex.GetType().Name} · {ex.Message}");
        }

        JsonCropRegionStore.Default.Clear();
        JsonD3d11CropCacheStore.Default.Clear();
        MpvStageBackend.ClearAutoCropCache();
        MfLog.Write($"settings: 清除视频裁剪缓存 · files={removed}");
        return removed;
    }
}