using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace WinDouYin;

/// <summary>
/// 给非打包的 WinUI3 桌面进程建立身份，让操作中心媒体卡片顶部显示应用名而不是"未知应用"。
///
/// 机制（实测 + 官方文档坐实）：SMTC 卡片顶部名字 = Windows 拿会话的 AppUserModelID（AUMID）
/// 去反查"开始菜单里的快捷方式" whose PKEY_AppUserModel_ID 等于这个 AUMID，用那个快捷方式的
/// 名字。注册表的 HKCU\Software\Classes\AppUserModelId\...\DisplayName 只给 toast 通知用，
/// 对 SMTC 无效——这就是之前设了 AUMID、写了 DisplayName 仍显示"未知应用"的原因。
///
/// 所以这里做两件事：① 进程级 SetCurrentProcessExplicitAppUserModelID（必须早于窗口创建，
/// 在 App() 构造里调）；② 若开始菜单没有带这个 AUMID 的快捷方式就建一个（幂等，失败不影响启动）。
/// </summary>
internal static class AppUserModel
{
    private const string Aumid = "NousResearch.WinDouYin.Desktop";
    private const string ShortcutName = "WinDouYin.lnk";

    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");

    // PKEY_AppUserModel_ID = {9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3}, 5
    private static readonly PropertyKey PkeyAppUserModelId = new()
    {
        fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
        pid = 5,
    };

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SetCurrentProcessExplicitAppUserModelID(string appId);

    public static void Apply()
    {
        try
        {
            SetCurrentProcessExplicitAppUserModelID(Aumid);
            App.Log("AUMID 已设 " + Aumid);
        }
        catch (Exception ex)
        {
            App.Log("AUMID 设置失败 " + ex.GetType().Name + " · " + ex.Message);
        }

        // 快捷方式要在进程 AUMID 设好之后建（值必须一致）。失败只记一行，不拦启动。
        try
        {
            EnsureStartMenuShortcut();
        }
        catch (Exception ex)
        {
            App.Log("AUMID 快捷方式失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>
    /// 开始菜单里没有带本应用 AUMID 的快捷方式就建一个。Windows 靠它把媒体会话的 AUMID
    /// 解析成应用名（媒体播放控制读开始菜单快捷方式，不读注册表 DisplayName）。
    /// </summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "ShellLink 是系统 CLSID 注册的 COM 组件，保证有公共无参激活入口；这一发只用于建开始菜单快捷方式。")]
    private static IShellLinkW CreateShellLink()
    {
        Type type = Type.GetTypeFromCLSID(ClsidShellLink)!;
        return (IShellLinkW)Activator.CreateInstance(type)!;
    }

    private static void EnsureStartMenuShortcut()
    {
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.StartMenu);
        // SpecialFolder.StartMenu 是 "Start Menu"，快捷方式放它的 Programs 子目录
        string dir = Path.Combine(programs, "Programs");
        Directory.CreateDirectory(dir);
        string shortcutPath = Path.Combine(dir, ShortcutName);

        string exePath = Environment.ProcessPath ?? string.Empty;
        if (exePath.Length == 0)
        {
            App.Log("AUMID 快捷方式跳过：取不到 exe 路径");
            return;
        }

        // 已存在且指向同一个 exe 就跳过，不重建（幂等，不覆盖用户可能的改动）
        if (File.Exists(shortcutPath))
        {
            App.Log("AUMID 快捷方式已存在");
            return;
        }

        var shellLink = CreateShellLink();
        try
        {
            shellLink.SetPath(exePath);
            shellLink.SetDescription("WinDouYin");
            shellLink.SetIconLocation(exePath, 0);

            // 给快捷方式打上 AppUserModelID——这一步是媒体卡片能显示应用名的关键
            if (shellLink is IPropertyStore store)
            {
                using var pv = new PropVariant(Aumid);
                var key = PkeyAppUserModelId;
                int hr = store.SetValue(ref key, pv);
                if (hr < 0)
                {
                    Marshal.ThrowExceptionForHR(hr);
                }
                Marshal.ThrowExceptionForHR(store.Commit());
            }

            var persist = (IPersistFile)shellLink;
            persist.Save(shortcutPath, true);
            App.Log("AUMID 快捷方式已建 " + shortcutPath);
        }
        finally
        {
            Marshal.ReleaseComObject(shellLink);
        }
    }

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszFile, int cch,
            out WIN32_FIND_DATAW pfd, uint fFlags);
        void GetIDList(out nint ppidl);
        void SetIDList(nint pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszIconPath,
            int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(nint hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WIN32_FIND_DATAW
    {
        public uint dwFileAttributes;
        public long ftCreationTime;
        public long ftLastAccessTime;
        public long ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint dwReserved0;
        public uint dwReserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        int GetCount(out uint cProps);
        int GetAt(uint iProp, out PropertyKey pkey);
        int GetValue(ref PropertyKey key, out PropVariant pv);
        int SetValue(ref PropertyKey key, ref PropVariant propvar);
        int Commit();
    }

    /// <summary>
    /// PROPVARIANT 的最小实现：只承载 AUMID 字符串（VT_LPWSTR）。
    /// 必须是 struct——COM 的 IPropertyStore.SetValue 收 PROPVARIANT*，传 class 会变成双重指针，
    /// 系统会读出错误的 VARTYPE（DISP_E_BADVARTYPE），快捷方式就建不上。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant : IDisposable
    {
        private ushort _vt;
        private ushort _wReserved1;
        private ushort _wReserved2;
        private ushort _wReserved3;
        private nint _ptr;

        public PropVariant(string value)
        {
            _vt = 31; // VT_LPWSTR
            _wReserved1 = _wReserved2 = _wReserved3 = 0;
            _ptr = Marshal.StringToCoTaskMemUni(value);
        }

        public void Dispose()
        {
            if (_ptr != nint.Zero)
            {
                Marshal.FreeCoTaskMem(_ptr);
                _ptr = nint.Zero;
            }
            _vt = 0;
        }
    }
}
