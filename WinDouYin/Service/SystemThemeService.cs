#if HAS_UNO
namespace WinDouYin.Service;

/// <summary>
/// 系统明暗观察者（Uno/Skia 档空实现）：Skia 档没有 Win32 的 WM_SETTINGCHANGE，
/// 也没有可靠的系统深浅读取口。标题区「跟随系统」在这一档降级为「跟随应用」——
/// 由调用方拿应用当前档兜底，行为与这档改动之前一致。公共面与 Windows 档逐字对齐。
/// </summary>
public static class SystemThemeService
{
    /// <summary>恒为 null＝没有独立系统明暗可读，调用方应回落应用档。</summary>
    public static Microsoft.UI.Xaml.ElementTheme? Current => null;

    /// <summary>空实现：Skia 档没有系统主题变化通知。</summary>
    public static event Action? Changed
    {
        add { }
        remove { }
    }

    /// <summary>空实现。</summary>
    public static void Attach(Microsoft.UI.Xaml.Window window) { }
}
#else
using WinRT.Interop;

namespace WinDouYin.Service;

/// <summary>
/// 系统明暗观察者：读 Windows 当前是浅色还是深色模式，并在系统切换时通知。
/// <para>
/// 为什么不用 <c>UISettings.ColorValuesChanged</c>：微软文档明确写它在桌面应用（含未打包）
/// <b>不受支持</b>；<c>Microsoft.UI.System.ThemeSettings</c> 只报高对比度、不报浅/深。
/// 所以走官方那套 Win32 路子——<see cref="Windows.UI.ViewManagement.UISettings.GetColorValue"/>
/// 读当前值，主窗 subclass 收 <c>WM_SETTINGCHANGE</c>（系统切主题会广播 <c>ImmersiveColorSet</c>）做变化通知。
/// 这与 WinUI 框架自己跟随系统走的是同一条消息，桌面档可靠。
/// </para>
/// <para>消息回调在 UI 线程（subclass 挂在窗口所属线程），无需额外封送。</para>
/// </summary>
public static class SystemThemeService
{
    private const uint WmSettingChange = 0x001A;

    private static readonly UIntPtr SubclassId = new(0x53595354u);   // "SYST"

    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Winapi)]
    private delegate IntPtr SubclassProc(
        IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam, UIntPtr idSubclass, IntPtr refData);

    private static SubclassProc? _proc;
    private static IntPtr _hwnd;
    private static bool _attached;

    /// <summary>系统主题变化：UI 线程上抛，订阅方重读 <see cref="Current"/>。</summary>
    public static event Action? Changed;

    /// <summary>
    /// 当前系统明暗：返回明确的 Light/Dark（不返回 Default——Default 会继承父级的应用主题，
    /// 那就达不到「标题区独立于应用跟随系统」的目的）。与 Uno 档同签名（nullable），Windows 档恒有值。
    /// </summary>
    public static Microsoft.UI.Xaml.ElementTheme? Current =>
        IsSystemDark() ? Microsoft.UI.Xaml.ElementTheme.Dark : Microsoft.UI.Xaml.ElementTheme.Light;

    /// <summary>
    /// 按微软官方 "Support Dark and Light themes in Win32 apps" 的判色口径：
    /// 前景色偏亮 = 深色模式（深色底配亮字）。整数权重 (5G+2R+B) &gt; 8*128 记为亮。
    /// </summary>
    private static bool IsSystemDark()
    {
        try
        {
            var settings = new Windows.UI.ViewManagement.UISettings();
            Windows.UI.Color foreground = settings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Foreground);
            return (5 * foreground.G) + (2 * foreground.R) + foreground.B > 8 * 128;
        }
        catch
        {
            // 读不到就当深色（应用默认档也是深色），不让设置页因系统 API 抽风而崩
            return true;
        }
    }

    /// <summary>把消息入口挂到主窗上；重复调用只挂一次。</summary>
    public static void Attach(Microsoft.UI.Xaml.Window window)
    {
        if (_attached)
        {
            return;
        }

        _hwnd = WindowNative.GetWindowHandle(window);
        _proc = OnWindowMessage;
        if (SetWindowSubclass(_hwnd, _proc, SubclassId, IntPtr.Zero))
        {
            _attached = true;
            return;
        }

        App.Log("system-theme: SetWindowSubclass 失败，错误码 " +
                System.Runtime.InteropServices.Marshal.GetLastWin32Error());
        _hwnd = IntPtr.Zero;
    }

    private static IntPtr OnWindowMessage(
        IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam, UIntPtr idSubclass, IntPtr refData)
    {
        if (message == WmSettingChange && lParam != IntPtr.Zero)
        {
            string? section = System.Runtime.InteropServices.Marshal.PtrToStringUni(lParam);
            // 系统深浅切换广播 "ImmersiveColorSet"；其它 WM_SETTINGCHANGE（字体、区域等）忽略
            if (string.Equals(section, "ImmersiveColorSet", StringComparison.Ordinal))
            {
                try
                {
                    Changed?.Invoke();
                }
                catch (Exception ex)
                {
                    App.Log("system-theme: 通知处理失败：" + ex.Message);
                }
            }
        }

        return DefSubclassProc(hWnd, message, wParam, lParam);
    }

    [System.Runtime.InteropServices.DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(
        IntPtr hWnd, SubclassProc subclassProc, UIntPtr idSubclass, IntPtr refData);

    [System.Runtime.InteropServices.DllImport("comctl32.dll", SetLastError = true)]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);
}
#endif
