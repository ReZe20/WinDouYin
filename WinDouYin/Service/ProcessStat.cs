#if !HAS_UNO
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WinDouYin.Service;

/// <summary>
/// Windows 档专用：进程级「慢变量」的快照——线程数、句柄数、GDI/USER 对象数。
///
/// 为什么单独要这几个：内存慢慢涨的时候，私有字节只会告诉你「涨了」，不会告诉你「谁涨」。
/// 这几枚是**按次数**泄漏的典型载体：
///   · 每次换台漏一个 <c>Thread</c> → 每枚默认 1MB 栈，涨得又稳又慢，`vq:` 里看不出形状；
///   · 漏 <c>HANDLE</c>（事件/文件映射/MF 的 COM 对象包装）同理，句柄数会先到上限；
///   · 漏 GDI/USER 对象则是每建一个画刷/位图/窗口句柄留一笔，通常还带着一小块内核内存。
/// 三者都是「只增不减」才算泄漏，数量稳住就说明只是缓存。
///
/// 开销：<c>Process.Threads</c> 会枚举一次线程，几百微秒量级；30 秒一拍无所谓。
/// </summary>
internal static class ProcessStat
{
    private const int GrGdiObjects = 0;
    private const int GrUserObjects = 1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessHandleCount(IntPtr process, out uint handleCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetGuiResources(IntPtr process, int flags);

    public readonly record struct Snapshot(
        int Threads,
        uint Handles,
        uint Gdi,
        uint User,
        long WorkingSet,
        long PeakWorkingSet);

    public static Snapshot Sample()
    {
        int threads = 0;
        long workingSet = 0, peak = 0;

        try
        {
            using Process process = Process.GetCurrentProcess();
            threads = process.Threads.Count;
            workingSet = process.WorkingSet64;
            peak = process.PeakWorkingSet64;

            IntPtr handle = process.Handle;
            uint handles = GetProcessHandleCount(handle, out uint count) ? count : 0;
            uint gdi = GetGuiResources(handle, GrGdiObjects);
            uint user = GetGuiResources(handle, GrUserObjects);
            return new Snapshot(threads, handles, gdi, user, workingSet, peak);
        }
        catch
        {
            // 诊断失败不该影响播放：返回已经采到的部分
            return new Snapshot(threads, 0, 0, 0, workingSet, peak);
        }
    }

    public static string ToLogLine(Snapshot s, long privateBytes)
    {
        const long Mb = 1024 * 1024;
        return $"ext: 私有 {privateBytes / Mb}MB · 工作集 {s.WorkingSet / Mb}MB（峰 {s.PeakWorkingSet / Mb}MB）"
            + $" · 线程 {s.Threads} · 句柄 {s.Handles} · GDI {s.Gdi} · USER {s.User}";
    }
}
#endif
