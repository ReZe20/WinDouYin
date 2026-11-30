#if HAS_UNO
using System;
using System.Runtime.InteropServices;

namespace WinDouYin.Controls;

/// <summary>
/// libmpv 在 Linux 上要求 LC_NUMERIC=C；.NET/WinUI 启动后会把进程 locale
/// 重置回系统值，所以在每次建 MpvClient 之前再压一次。只影响 numeric
/// 格式化，UI 的 CultureInfo 仍由 .NET 管理。
/// </summary>
internal static class MpvLocaleGuard
{
    public static void Ensure()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        Environment.SetEnvironmentVariable("LC_NUMERIC", "C");
        SetLocale(1 /* LC_NUMERIC */, "C");
        SetLocale(6 /* LC_ALL */, "C");
    }

    [DllImport("libc", EntryPoint = "setlocale")]
    private static extern IntPtr SetLocale(int category, string locale);
}
#endif
