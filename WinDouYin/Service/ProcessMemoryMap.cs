#if !HAS_UNO
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WinDouYin.Service;

/// <summary>
/// Windows 档专用：把进程的用户态虚拟地址空间按页类型分类，回答「<c>非GC≈</c> 那几百 MB 到底是什么」。
///
/// 为什么需要它：<c>mem:</c> 行能把进程私有字节拆成「GC 堆」与「非GC」两半，但非 GC 那一半是黑盒。
/// 治理器自己的分区记账只覆盖我们申请的缓存，XAML 视觉树、MF/DXGI 解码面、DComp 表面、运行时堆、
/// 线程栈、DLL 映像全都不在账上。<see cref="Sample"/> 用 VirtualQueryEx 遍历一遍区域，按
/// MEM_PRIVATE / MEM_IMAGE / MEM_MAPPED 分开，再挑出 ≥8MB 的私有大块（解码面与纹理的典型形态）。
///
/// 能力边界（别拿它当 UMDH 用）：它只能按**页的类型和保护属性**分类，不能告诉你是哪个 DLL、
/// 哪行代码分配的。要精确到调用栈得用 VMMap / UMDH / WPA+ETW。
///
/// 开销：遍历一次通常几百到几千个区域，60 秒一拍；<c>WDY_MEM_VQ=0</c> 可整个关掉。
/// </summary>
internal static class ProcessMemoryMap
{
    private const uint MemCommit = 0x1000;
    private const uint MemPrivate = 0x20000;
    private const uint MemImage = 0x1000000;
    private const uint MemMapped = 0x40000;

    private const long LargeRegionBytes = 8L * 1024 * 1024;
    private const long MaxUserAddress64 = 0x7FFF_FFFF_FFFF;
    private const long MaxUserAddress32 = 0x7FFE_FFFF;
    private const int MaxRegions = 200_000;

    /// <summary>
    /// x64 下 48 字节。LayoutKind.Sequential 会在 AllocationProtect 之后自动补 4 字节对齐
    /// RegionSize，与 SDK 的 MEMORY_BASIC_INFORMATION 一致；别手工加 PartitionId（那是 ..._EX 结构）。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public IntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualQueryEx(
        IntPtr process,
        IntPtr address,
        out MemoryBasicInformation info,
        IntPtr length);

    public readonly record struct Map(
        long PrivateBytes,
        long ImageBytes,
        long MappedBytes,
        long ExecutableBytes,
        long LargePrivateBytes,
        int LargeRegionCount,
        int RegionCount,
        int CommitRegions);

    public static Map Sample()
    {
        long priv = 0, image = 0, mapped = 0, executable = 0, large = 0;
        int largeCount = 0, regions = 0, committed = 0;

        try
        {
            using Process process = Process.GetCurrentProcess();
            IntPtr handle = process.Handle;
            int structSize = Marshal.SizeOf<MemoryBasicInformation>();
            long address = 0;
            long maxAddress = Environment.Is64BitProcess ? MaxUserAddress64 : MaxUserAddress32;

            while (address < maxAddress && regions < MaxRegions)
            {
                if (VirtualQueryEx(handle, (IntPtr)address, out MemoryBasicInformation info, (IntPtr)structSize) == IntPtr.Zero)
                {
                    break;
                }

                long size = info.RegionSize.ToInt64();
                if (size <= 0)
                {
                    break;   // 拿不到尺寸就别再走，免得原地打转
                }

                regions++;

                if (info.State == MemCommit)
                {
                    committed++;
                    switch (info.Type)
                    {
                        case MemPrivate:
                            priv += size;
                            if (size >= LargeRegionBytes)
                            {
                                large += size;
                                largeCount++;
                            }

                            break;
                        case MemImage:
                            image += size;
                            break;
                        case MemMapped:
                            mapped += size;
                            break;
                    }

                    // PAGE_EXECUTE / _READ / _READWRITE / _WRITECOPY 都落在 0xF0 这一段
                    if ((info.Protect & 0xF0) != 0)
                    {
                        executable += size;
                    }
                }

                long next = info.BaseAddress.ToInt64() + size;
                if (next <= address)
                {
                    break;
                }

                address = next;
            }
        }
        catch
        {
            /* 诊断失败不该影响播放：返回已经采到的部分 */
        }

        return new Map(priv, image, mapped, executable, large, largeCount, regions, committed);
    }

    /// <summary>拼成一行日志，和 <c>mem:</c> 行对齐便于逐拍对照。</summary>
    public static string ToLogLine(Map map, long gcHeapBytes, long privateCommitBytes)
    {
        const long Mb = 1024 * 1024;

        // GC 堆本身也是 MEM_PRIVATE，所以要减掉才是「原生私有」：堆、栈、解码面、运行时保留
        long nativePrivate = Math.Max(0, map.PrivateBytes - gcHeapBytes);

        return $"vq: MEM_PRIVATE 已提交 {map.PrivateBytes / Mb}MB"
            + $"（对照私有commit {privateCommitBytes / Mb}MB）"
            + $" · 映像 {map.ImageBytes / Mb}MB · 映射 {map.MappedBytes / Mb}MB（共享，不计入私有）"
            + $" · 可执行 {map.ExecutableBytes / Mb}MB · 私有大块(≥8MB) {map.LargePrivateBytes / Mb}MB/{map.LargeRegionCount} 块"
            + $" · 原生私有≈ {nativePrivate / Mb}MB（私有 − GC堆 {gcHeapBytes / Mb}MB）"
            + $" · 区域 {map.CommitRegions}/{map.RegionCount}";
    }
}
#endif
