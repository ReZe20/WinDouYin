namespace WinDouYin.Service;

/// <summary>系统热键注册失败的三类原因：表内重复、被别的程序占用、其它注册错误。</summary>
public enum HotkeyFailureKind
{
    DuplicateInTable,
    AlreadyRegistered,
    RegisterFailed,
}

/// <summary>一条注册失败的热键：Tag 对应快捷键表，Combo 是当时要注册的组合串，ErrorCode 是 Win32 错误码。</summary>
public sealed record HotkeyFailure(string Tag, string Combo, HotkeyFailureKind Kind, int ErrorCode = 0);

/// <summary>
/// 系统级热键：向 Windows 注册组合键，程序不在前台也收得到。
/// <para>
/// 挂在主窗 HWND 上：<c>RegisterHotKey</c> 认窗口不看焦点，窗口藏起来也照样收 <c>WM_HOTKEY</c>；
/// 消息入口走窗口子类（<c>SetWindowSubclass</c>），不碰 WinUI 自己的 WndProc。
/// 注册结果按条回给调用方——被别的程序占着的组合要能在设置页上显示出来。
/// </para>
/// <para>
/// Skia/Uno 档没有 Win32 热键这一套，整段退成空桩：设置页那一组也跟着不显示。
/// </para>
/// </summary>
public static class GlobalHotkeys
{
#if HAS_UNO

    /// <summary>某枚热键被按下（Skia 档恒不触发，仅为公共面与 Windows 档对齐）。</summary>
    public static event Action<string>? Pressed
    {
        add { }
        remove { }
    }

    public static bool IsComboAvailable(string combo) => false;

    public static void Attach(Microsoft.UI.Xaml.Window window)
    {
    }

    public static IReadOnlyList<HotkeyFailure> Apply(IReadOnlyList<(string Tag, string Combo)> bindings) => [];

    public static void Dispose()
    {
    }

#else

    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;
    private const uint WmHotkey = 0x0312;
    private const int ErrorHotkeyAlreadyRegistered = 1409;

    /// <summary>热键 id 的起点（WM_APP 一带，避开系统与框架自己用的号段）；探针用起点前一格。</summary>
    private const int BaseHotkeyId = 0x5744;
    private const int ProbeHotkeyId = BaseHotkeyId - 1;
    private static readonly UIntPtr SubclassId = new(0x57444B59u);   // "WDKY"

    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Winapi)]
    private delegate IntPtr SubclassProc(
        IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam, UIntPtr idSubclass, IntPtr refData);

    private static readonly Dictionary<int, string> Ids = [];
    private static readonly Dictionary<string, string> Registered = [];
    private static SubclassProc? _proc;
    private static IntPtr _hwnd;
    private static bool _attached;

    /// <summary>某枚热键被按下：Tag 就是快捷键表里那条动作的 Tag。UI 线程上抛。</summary>
    public static event Action<string>? Pressed;

    /// <summary>把消息入口挂到主窗上；重复调用只挂一次。</summary>
    public static void Attach(Microsoft.UI.Xaml.Window window)
    {
        if (_attached)
        {
            return;
        }

        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        _proc = OnWindowMessage;
        if (SetWindowSubclass(_hwnd, _proc, SubclassId, IntPtr.Zero))
        {
            _attached = true;
            return;
        }

        App.Log("hotkey: SetWindowSubclass 失败，错误码 " + System.Runtime.InteropServices.Marshal.GetLastWin32Error());
        _hwnd = IntPtr.Zero;
    }

    /// <summary>
    /// 整盘重注册：先退掉上一轮，再按传入的顺序逐条登记；回注册失败的 Tag（空表＝全成）。
    /// 组合串解析不了也算失败——盘上的脏值不该把一条正常的热键顶掉。
    /// </summary>
    public static IReadOnlyList<HotkeyFailure> Apply(IReadOnlyList<(string Tag, string Combo)> bindings)
    {
        UnregisterAll();

        var failures = new List<HotkeyFailure>();
        if (!_attached)
        {
            failures.AddRange(bindings.Select(binding =>
                new HotkeyFailure(binding.Tag, binding.Combo, HotkeyFailureKind.RegisterFailed)));
            return failures;
        }

        // 表里两条动作落到同一个组合：后一条不往系统注册，单独标成"表内重复"——
        // 否则它只会拿到 1409，被误报成"被别的程序占用"。
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < bindings.Count; i++)
        {
            (string tag, string combo) = bindings[i];
            if (!ShortcutActions.TryParseCombo(combo, out ShortcutModifiers modifiers, out Windows.System.VirtualKey key))
            {
                failures.Add(new HotkeyFailure(tag, combo, HotkeyFailureKind.RegisterFailed));
                continue;
            }

            if (!seen.Add(combo))
            {
                failures.Add(new HotkeyFailure(tag, combo, HotkeyFailureKind.DuplicateInTable));
                continue;
            }

            int id = BaseHotkeyId + i;
            if (!RegisterHotKey(_hwnd, id, ToWin32(modifiers), (uint)key))
            {
                int error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                App.Log("hotkey: 注册失败 " + combo + "（" + tag + "），错误码 " + error);
                failures.Add(new HotkeyFailure(
                    tag,
                    combo,
                    error == ErrorHotkeyAlreadyRegistered
                        ? HotkeyFailureKind.AlreadyRegistered
                        : HotkeyFailureKind.RegisterFailed,
                    error));
                continue;
            }

            Ids[id] = tag;
            Registered[tag] = combo;
        }

        return failures;
    }

    /// <summary>
    /// 这枚组合现在登记得上吗（设置页改键前先问一声）。临时用探针 id 试一次，成功就当场退掉。
    /// 已经是我们自己登记着的组合直接算可用——调用方那头会把"被别的动作占着"另判。
    /// </summary>
    public static bool IsComboAvailable(string combo)
    {
        if (!_attached)
        {
            return false;
        }

        foreach (string registered in Registered.Values)
        {
            if (string.Equals(registered, combo, StringComparison.Ordinal))
            {
                return true;
            }
        }

        if (!ShortcutActions.TryParseCombo(combo, out ShortcutModifiers modifiers, out Windows.System.VirtualKey key))
        {
            return false;
        }

        if (!RegisterHotKey(_hwnd, ProbeHotkeyId, ToWin32(modifiers), (uint)key))
        {
            return false;
        }

        UnregisterHotKey(_hwnd, ProbeHotkeyId);
        return true;
    }

    /// <summary>退掉全部热键并摘掉窗口子类（主窗关掉时用；不摘的话进程收尾时窗口类还攥着我们的函数指针）。</summary>
    public static void Dispose()
    {
        UnregisterAll();

        if (_attached && _proc is not null)
        {
            RemoveWindowSubclass(_hwnd, _proc, SubclassId);
        }

        _attached = false;
        _hwnd = IntPtr.Zero;
        _proc = null;
    }

    private static void UnregisterAll()
    {
        if (_attached)
        {
            foreach (int id in Ids.Keys)
            {
                UnregisterHotKey(_hwnd, id);
            }
        }

        Ids.Clear();
        Registered.Clear();
    }

    private static uint ToWin32(ShortcutModifiers modifiers)
    {
        uint value = ModNoRepeat;

        if ((modifiers & ShortcutModifiers.Control) != 0)
        {
            value |= ModControl;
        }

        if ((modifiers & ShortcutModifiers.Alt) != 0)
        {
            value |= ModAlt;
        }

        if ((modifiers & ShortcutModifiers.Shift) != 0)
        {
            value |= ModShift;
        }

        if ((modifiers & ShortcutModifiers.Windows) != 0)
        {
            value |= ModWin;
        }

        return value;
    }

    private static IntPtr OnWindowMessage(
        IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam, UIntPtr idSubclass, IntPtr refData)
    {
        if (message == WmHotkey && Ids.TryGetValue(wParam.ToInt32(), out string? tag))
        {
            try
            {
                Pressed?.Invoke(tag);
            }
            catch (Exception ex)
            {
                // 热键回调里出的事不该把窗口消息循环带走
                App.Log("hotkey: " + tag + " 处理失败：" + ex.Message);
            }
        }

        return DefSubclassProc(hWnd, message, wParam, lParam);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint virtualKey);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [System.Runtime.InteropServices.DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(
        IntPtr hWnd, SubclassProc subclassProc, UIntPtr idSubclass, IntPtr refData);

    [System.Runtime.InteropServices.DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(
        IntPtr hWnd, SubclassProc subclassProc, UIntPtr idSubclass);

    [System.Runtime.InteropServices.DllImport("comctl32.dll", SetLastError = true)]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);

#endif
}
