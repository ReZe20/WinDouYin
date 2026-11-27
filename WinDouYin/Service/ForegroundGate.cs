namespace WinDouYin.Service;

/// <summary>
/// 「程序现在是不是前台」的唯一判定：直接问系统**当前前台窗口属于哪个进程**，
/// 是本进程就算——主窗、小窗、聊天窗、我们自己的对话框都算同一个程序。
/// <para>
/// 为什么不用 <see cref="NotificationState.WindowActive"/>：那是事件驱动的一份副本
/// （主窗 Activated/Closed、托盘显隐各写一处），拿来做"手柄能不能读"的闸门会漏——
/// 比如小窗成了前台时主窗那份还是旧的，或者事件顺序不对时闸一直是关的。
/// 手柄这边要的是"此刻"的事实，所以每帧直接问系统。
/// </para>
/// <para>
/// Skia 档没有手柄这一套，恒 true（调用点只存在于 Windows 档）。
/// </para>
/// </summary>
internal static class ForegroundGate
{
#if HAS_UNO

    public static bool IsOwnProcessForeground() => true;

#else

    private static readonly uint OwnProcessId = (uint)Environment.ProcessId;

    /// <summary>当前前台窗口是不是本进程的（拿不到前台窗口＝不是）。</summary>
    public static bool IsOwnProcessForeground()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        GetWindowThreadProcessId(hwnd, out uint processId);
        return processId == OwnProcessId;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

#endif
}
