#if HAS_UNO
using System;

namespace WinDouYin.Controls;

/// <summary>
/// Uno 档没有 DXGI（Vortice.DXGI 是 Windows 专用包）：同名空壳只让共享代码过类型检查，
/// 读数恒为空，调用方照旧省略这一段。Windows 档见 #else 分支。
/// </summary>
internal static class GpuMemory
{
    /// <summary>Skia 档没有 DXGI 适配器读数。</summary>
    public static (long DedicatedMb, long SharedMb)? UsageMb() => null;

    /// <summary>日志片段：Skia 档恒空串。</summary>
    public static string Note() => string.Empty;
}
#else
using System;
using Vortice.DXGI;

namespace WinDouYin.Controls;

/// <summary>
/// 进程级显存读数（DXGI 1.4 QueryVideoMemoryInfo）。
///
/// Task Manager 的"内存"列只算 CPU 侧工作集，ANGLE/D3D11 的纹理、交换链和驱动池都不在里面；
/// 排查 mpv 那 1GB 提交到底花在哪时，必须把这一半单列出来。
/// 查询失败（老驱动、无适配器、远程桌面）返回 null，调用方只省略这一段，不影响播放。
/// </summary>
internal static class GpuMemory
{
    private static readonly object Gate = new();
    private static IDXGIAdapter3? _adapter;
    private static bool _failed;

    /// <summary>专用显存 / 共享内存（都已按进程统计），单位 MB；取不到为 null。</summary>
    public static (long DedicatedMb, long SharedMb)? UsageMb()
    {
        try
        {
            IDXGIAdapter3? adapter = GetAdapter();
            if (adapter is null)
            {
                return null;
            }

            QueryVideoMemoryInfo local = adapter.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
            QueryVideoMemoryInfo shared = adapter.QueryVideoMemoryInfo(0, MemorySegmentGroup.NonLocal);
            return ((long)(local.CurrentUsage / 1048576), (long)(shared.CurrentUsage / 1048576));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>日志片段：` · 显存 专用512MB/共享64MB`；取不到就是空串。</summary>
    public static string Note()
    {
        (long DedicatedMb, long SharedMb)? usage = UsageMb();
        return usage is { } u ? $" · 显存 专用{u.DedicatedMb}MB/共享{u.SharedMb}MB" : string.Empty;
    }

    private static IDXGIAdapter3? GetAdapter()
    {
        lock (Gate)
        {
            if (_adapter is not null || _failed)
            {
                return _adapter;
            }

            try
            {
                using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
                if (factory.EnumAdapters1(0, out IDXGIAdapter1? adapter1).Failure || adapter1 is null)
                {
                    _failed = true;
                    return null;
                }

                using (adapter1)
                {
                    _adapter = adapter1.QueryInterface<IDXGIAdapter3>();
                }

                return _adapter;
            }
            catch
            {
                _failed = true;
                return null;
            }
        }
    }
}
#endif
