using System.Runtime.InteropServices;

namespace WinDouYin.Service;

/// <summary>
/// 常驻系统托盘：<c>Shell_NotifyIconW</c> 在通知区挂一枚图标，消息入口挂在主窗 HWND 的窗口子类上
/// （与 <see cref="GlobalHotkeys"/> 同一条路，各用各的 subclass id，互不干扰）。
/// 左键恢复主窗、右键弹 WinUI 3 菜单（显示主窗口 / 退出，见 <c>Views/TrayMenuWindow</c>）；
/// 窗口 <c>AppWindow.Hide()</c> 之后 HWND 仍在，消息照收。
/// <para>
/// 图标取应用目录里那张现成的 Assets PNG（GDI+ 把 PNG 直接转成 HICON），不新增素材、不引新包；
/// 转不出来才回落到系统通用图标。Skia/Uno 档没有 Win32 通知区，整段退成空桩，设置页那两张卡也跟着不显示。
/// </para>
/// </summary>
public static class TrayIcon
{
#if HAS_UNO

    public static event Action? ShowRequested
    {
        add { }
        remove { }
    }

    public static event Action? ExitRequested
    {
        add { }
        remove { }
    }

    public static void Attach(Microsoft.UI.Xaml.Window window)
    {
    }

    public static void SetEnabled(bool enabled)
    {
    }

    public static void Dispose()
    {
    }

#else

    private const int WmTrayIcon = 0x8000 + 1;      // WM_APP+1，避开框架自己用的号段
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;

    private const int NimAdd = 0;
    private const int NimDelete = 2;
    private const int NifMessage = 0x0002;
    private const int NifIcon = 0x0001;
    private const int NifTip = 0x0004;
    private const int IconId = 1;

    private const int IdiApplication = 32512;

    private static readonly UIntPtr SubclassId = new(0x57445452u);   // "WDTR"

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr SubclassProc(
        IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam, UIntPtr idSubclass, IntPtr refData);

    private static SubclassProc? _proc;
    private static IntPtr _hwnd;
    // 托盘消息是在主窗 HWND 的 subclass WndProc 里进来的；建/展 XAML 小窗要排回 UI 队列，
    // 不能在窗口过程里同步做（那一拍 WinUI 的窗口创建/激活链会重入）。
    private static Microsoft.UI.Dispatching.DispatcherQueue? _uiQueue;
    private static IntPtr _hIcon;
    private static bool _iconOwned;
    private static bool _attached;
    private static bool _iconShown;
    private static bool _enabled = true;

    /// <summary>点托盘图标要露脸（左键或菜单里那项）。UI 线程上抛。</summary>
    public static event Action? ShowRequested;

    /// <summary>托盘菜单里点「退出」：宿主自己走带清理的 Close，这里不碰窗口。</summary>
    public static event Action? ExitRequested;

    /// <summary>把消息入口挂到主窗上；重复调用只挂一次。挂完按当前开关决定要不要亮图标。</summary>
    public static void Attach(Microsoft.UI.Xaml.Window window)
    {
        if (_attached)
        {
            return;
        }

        IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        _proc = OnWindowMessage;
        if (!SetWindowSubclass(hwnd, _proc, SubclassId, IntPtr.Zero))
        {
            App.Log("tray: 窗口子类挂不上 " + Marshal.GetLastWin32Error());
            _proc = null;
            return;
        }

        _hwnd = hwnd;
        _uiQueue = window.DispatcherQueue;
        _attached = true;
        if (_enabled)
        {
            AddIcon();
        }
    }

    /// <summary>设置页那枚「常驻托盘」开关：关掉就撤图标，窗口照常能开关，只是退出不再被拦。</summary>
    public static void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        if (!_attached)
        {
            return;
        }

        if (enabled)
        {
            AddIcon();
        }
        else
        {
            RemoveIcon();
        }
    }

    /// <summary>窗口真关掉（或进程退出）时收尾：先撤图标再摘子类，别把回调留在半死的 HWND 上。</summary>
    public static void Dispose()
    {
        RemoveIcon();

        if (_attached && _proc is not null)
        {
            RemoveWindowSubclass(_hwnd, _proc, SubclassId);
        }

        _attached = false;
        _hwnd = IntPtr.Zero;
        _uiQueue = null;
        _proc = null;

        if (_iconOwned && _hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
        }

        _iconOwned = false;
        _hIcon = IntPtr.Zero;
    }

    private static void AddIcon()
    {
        if (_iconShown || _hwnd == IntPtr.Zero)
        {
            return;
        }

        if (_hIcon == IntPtr.Zero)
        {
            _hIcon = LoadAppIcon();
        }

        var data = new NotifyIconDataW
        {
            cbSize = Marshal.SizeOf<NotifyIconDataW>(),
            hWnd = _hwnd,
            uID = IconId,
            uFlags = NifIcon | NifMessage | NifTip,
            uCallbackMessage = WmTrayIcon,
            hIcon = _hIcon,
            szTip = Strings.Get("Tray_Tip"),
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };

        if (!Shell_NotifyIconW(NimAdd, ref data))
        {
            App.Log("tray: 图标挂不上 " + Marshal.GetLastWin32Error());
            return;
        }

        _iconShown = true;
    }

    private static void RemoveIcon()
    {
        if (!_iconShown)
        {
            return;
        }

        var data = new NotifyIconDataW
        {
            cbSize = Marshal.SizeOf<NotifyIconDataW>(),
            hWnd = _hwnd,
            uID = IconId,
            szTip = string.Empty,
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };
        Shell_NotifyIconW(NimDelete, ref data);
        _iconShown = false;
    }

    private static IntPtr OnWindowMessage(
        IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam, UIntPtr idSubclass, IntPtr refData)
    {
        if (message == WmTrayIcon)
        {
            int mouse = (int)(lParam.ToInt64() & 0xFFFF);
            try
            {
                if (mouse == WmLButtonUp)
                {
                    ShowRequested?.Invoke();
                }
                else if (mouse == WmRButtonUp || mouse == WmContextMenu)
                {
                    ShowMenu();
                }
            }
            catch (Exception ex)
            {
                // 托盘回调里出的事不该把窗口消息循环带走
                App.Log("tray: 消息处理失败：" + ex.Message);
            }
        }

        return DefSubclassProc(hWnd, message, wParam, lParam);
    }

    /// <summary>
    /// 右键菜单交给 <c>Views/TrayMenuWindow</c>：那是一枚独立的 WinUI 3 小窗，用系统控件与主题画刷
    /// 摆菜单，不再画 Win32 的系统菜单。这里只把光标位置递过去，两个命令仍走本类的两枚事件。
    /// <para>主窗藏在托盘时也弹得出来——那扇小窗有自己的 HWND 与 XAML 根，不依赖主窗是否在屏上。</para>
    /// <para>
    /// 这一拍还在 subclass WndProc 里，别同步 new XAML Window：排到 UI 队列下一轮，让托盘消息
    /// 先正常返给 <c>DefSubclassProc</c>。队列里出的异常要自己兜住，否则会绕过消息过程直接掀进程。
    /// </para>
    /// </summary>
    private static void ShowMenu()
    {
        GetCursorPos(out Point pt);
        int x = pt.X;
        int y = pt.Y;

        Microsoft.UI.Dispatching.DispatcherQueue? queue =
            _uiQueue ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        if (queue is null || !queue.TryEnqueue(() =>
            {
                try
                {
                    WinDouYin.Views.TrayMenuWindow.Show(
                        x,
                        y,
                        () => ShowRequested?.Invoke(),
                        () => ExitRequested?.Invoke());
                }
                catch (Exception ex)
                {
                    // 0xC0000005 这类原生崩溃抓不到，这里只兜住托管异常；正常路径不该进这儿
                    App.Log("tray: 菜单弹出失败：" + ex.Message);
                }
            }))
        {
            App.Log("tray: 菜单排不进 UI 队列");
        }
    }

    /// <summary>托盘图标：把现成那张 Assets PNG 交给 GDI+ 转 HICON；失败回落系统通用图标（不必销毁）。</summary>
    private static IntPtr LoadAppIcon()
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Assets", "Square44x44Logo.scale-200.png");
            if (File.Exists(path))
            {
                var input = new GdiplusStartupInput { GdiplusVersion = 1 };
                if (GdiplusStartup(out IntPtr token, ref input, IntPtr.Zero) == 0)
                {
                    try
                    {
                        if (GdipLoadImageFromFile(path, out IntPtr image) == 0)
                        {
                            try
                            {
                                if (GdipCreateHICONFromBitmap(image, out IntPtr icon) == 0 && icon != IntPtr.Zero)
                                {
                                    _iconOwned = true;
                                    return icon;
                                }
                            }
                            finally
                            {
                                GdipDisposeImage(image);
                            }
                        }
                    }
                    finally
                    {
                        GdiplusShutdown(token);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("tray: 应用图标转不出来：" + ex.Message);
        }

        return LoadIconW(IntPtr.Zero, (IntPtr)IdiApplication);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconDataW
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uTimeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiplusStartupInput
    {
        public uint GdiplusVersion;
        public IntPtr DebugEventCallback;
        [MarshalAs(UnmanagedType.Bool)] public bool SuppressBackgroundThread;
        [MarshalAs(UnmanagedType.Bool)] public bool SuppressExternalCodecs;
    }

    // 函数名已经写全（带 W 或不带后缀），一律 ExactSpelling=true：否则 CharSet.Unicode 会先去探
    // "Shell_NotifyIconWW" / "LoadIconWW" 这类根本不存在的入口，靠回落才碰对名字。
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool Shell_NotifyIconW(int dwMessage, ref NotifyIconDataW lpData);

    [DllImport("comctl32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetWindowSubclass(
        IntPtr hWnd, SubclassProc subclassProc, UIntPtr idSubclass, IntPtr refData);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern bool RemoveWindowSubclass(
        IntPtr hWnd, SubclassProc subclassProc, UIntPtr idSubclass);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetCursorPos(out Point lpPoint);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GdiplusStartup(out IntPtr token, ref GdiplusStartupInput input, IntPtr output);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    private static extern void GdiplusShutdown(IntPtr token);

    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GdipLoadImageFromFile(string filename, out IntPtr image);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    private static extern int GdipCreateHICONFromBitmap(IntPtr bitmap, out IntPtr hicon);

    [DllImport("gdiplus.dll", ExactSpelling = true)]
    private static extern int GdipDisposeImage(IntPtr image);

#endif
}
