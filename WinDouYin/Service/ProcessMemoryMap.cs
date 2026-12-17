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
    /// <summary>中块明细下限：1~8MB 桶里逐次 open 累积的那批块（探针要能看见它们的尺寸）。</summary>
    private const long MidRegionBytes = 1L * 1024 * 1024;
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
        int CommitRegions,
        IReadOnlyList<long> TopLargeBytes,
        IReadOnlyList<long> TopMidBytes,
        RegionBucket[] PrivateBuckets);

    /// <summary>
    /// 私有已提交区域按尺寸分桶。用途只有一个：判断「其余那几百 MB」到底是
    /// **很多小块**（托管/原生堆碎块、每次分配漏一点）还是**少数中块**（解码面、缓冲）。
    /// 这两者的查法完全不同——小块要用 UMDH 抓调用栈，中块看模块就够。
    /// </summary>
    public readonly record struct RegionBucket(string Label, long Bytes, int Count)
    {
        public long Mb => Bytes / (1024 * 1024);
    }

    /// <summary>明细里最多列几块：再多一行日志就不好读了。</summary>
    private const int TopLargeCount = 8;
    private const int TopMidCount = 12;

    // 分桶边界：小块看堆碎块，中块看缓冲/位图，大块已经是解码面那一档（另有明细）
    private static readonly (string Label, long Upper)[] BucketEdges =
    [
        ("<64K", 64L * 1024),
        ("64K~1M", 1024L * 1024),
        ("1~8M", LargeRegionBytes),
        (">=8M", long.MaxValue),
    ];

    public static Map Sample()
    {
        long priv = 0, image = 0, mapped = 0, executable = 0, large = 0;
        int largeCount = 0, regions = 0, committed = 0;
        List<long> largeSizes = new(64);
        List<long> midSizes = new(128);
        long[] bucketBytes = new long[BucketEdges.Length];
        int[] bucketCounts = new int[BucketEdges.Length];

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
                            Bucket(size, bucketBytes, bucketCounts);
                            if (size >= LargeRegionBytes)
                            {
                                large += size;
                                largeCount++;
                                largeSizes.Add(size);
                            }
                            else if (size >= MidRegionBytes)
                            {
                                midSizes.Add(size);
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

        return new Map(priv, image, mapped, executable, large, largeCount, regions, committed,
            TopLarge(largeSizes), TopMid(midSizes), BuildBuckets(bucketBytes, bucketCounts));
    }

    private static void Bucket(long size, long[] bytes, int[] counts)
    {
        for (int i = 0; i < BucketEdges.Length; i++)
        {
            if (size < BucketEdges[i].Upper)
            {
                bytes[i] += size;
                counts[i]++;
                return;
            }
        }
    }

    private static RegionBucket[] BuildBuckets(long[] bytes, int[] counts)
    {
        var buckets = new RegionBucket[BucketEdges.Length];
        for (int i = 0; i < BucketEdges.Length; i++)
        {
            buckets[i] = new RegionBucket(BucketEdges[i].Label, bytes[i], counts[i]);
        }

        return buckets;
    }

    /// <summary>最大的几块按降序取出来：看「块变多了」还是「块变大了」比只看总数有用得多。</summary>
    private static long[] TopLarge(List<long> sizes)
    {
        if (sizes.Count == 0)
        {
            return [];
        }

        sizes.Sort(static (a, b) => b.CompareTo(a));
        int take = Math.Min(TopLargeCount, sizes.Count);
        return sizes.GetRange(0, take).ToArray();
    }

    /// <summary>中块（1~8MB）里最大的几块，降序：看「每换台多出来的那块」到底多大。</summary>
    private static long[] TopMid(List<long> sizes)
    {
        if (sizes.Count == 0)
        {
            return [];
        }

        sizes.Sort(static (a, b) => b.CompareTo(a));
        int take = Math.Min(TopMidCount, sizes.Count);
        return sizes.GetRange(0, take).ToArray();
    }

    /// <summary>尺寸分布：`&lt;64K 45MB/2100 · 64K~1M 60MB/220 · 1~8M 30MB/12 · ≥8M 250MB/13`。</summary>
    private static string FormatBuckets(IReadOnlyList<RegionBucket> buckets)
    {
        if (buckets.Count == 0)
        {
            return "-";
        }

        var sb = new System.Text.StringBuilder(48);
        for (int i = 0; i < buckets.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(" · ");
            }

            sb.Append(buckets[i].Label).Append(' ').Append(buckets[i].Mb).Append("MB/").Append(buckets[i].Count);
        }

        return sb.ToString();
    }

    /// <summary>拼成一行日志，和 <c>mem:</c> 行对齐便于逐拍对照。</summary>
    public static string ToLogLine(Map map, long gcHeapBytes, long privateCommitBytes, string? tag = null)
    {
        const long Mb = 1024 * 1024;

        // GC 堆本身也是 MEM_PRIVATE，所以要减掉才是「原生私有」：堆、栈、解码面、运行时保留
        long nativePrivate = Math.Max(0, map.PrivateBytes - gcHeapBytes);

        string head = string.IsNullOrEmpty(tag) ? "vq:" : $"vq[{tag}]:";

        return $"{head} MEM_PRIVATE 已提交 {map.PrivateBytes / Mb}MB"
            + $"（对照私有commit {privateCommitBytes / Mb}MB）"
            + $" · 映像 {map.ImageBytes / Mb}MB · 映射 {map.MappedBytes / Mb}MB（共享，不计入私有）"
            + $" · 可执行 {map.ExecutableBytes / Mb}MB · 私有大块(≥8MB) {map.LargePrivateBytes / Mb}MB/{map.LargeRegionCount} 块"
            + $" · 大块明细 {FormatTop(map.TopLargeBytes)}"
            + $" · 中块明细(1~8M) {FormatTop(map.TopMidBytes)}"
            + $" · 分布 {FormatBuckets(map.PrivateBuckets)}"
            + $" · 原生私有≈ {nativePrivate / Mb}MB（私有 − GC堆 {gcHeapBytes / Mb}MB）"
            + $" · 区域 {map.CommitRegions}/{map.RegionCount}";
    }

    /// <summary>大块明细：`12.1/8.0/8.0…`（MB，一位小数，降序），空则写 `-`。</summary>
    private static string FormatTop(IReadOnlyList<long> sizes)    {
        if (sizes.Count == 0)
        {
            return "-";
        }

        var sb = new System.Text.StringBuilder(sizes.Count * 6);
        for (int i = 0; i < sizes.Count; i++)
        {
            if (i > 0)
            {
                sb.Append('/');
            }

            sb.Append((sizes[i] / (double)(1024 * 1024)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }
}
#endif
