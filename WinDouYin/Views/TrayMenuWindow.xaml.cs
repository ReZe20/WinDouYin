#if !HAS_UNO
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Foundation;
using WinRT.Interop;

namespace WinDouYin.Views;

/// <summary>
/// 托盘右键菜单的 <b>XAML 根</b>——菜单本体是 XAML 里那枚原生 <see cref="MenuFlyout"/>，
/// 不是这扇窗。亚克力、圆角、描边、悬停底色、分隔线、图标列、键盘导航、light-dismiss
/// 全由系统控件模板给（TranslucentTB 的 TrayFlyoutPage.xaml 也是这个做法）。
/// <para>
/// 为什么仍要另开一扇窗：常驻托盘时主窗是 <c>AppWindow.Hide()</c>，那棵 XAML 树不在屏上，
/// 弹层没处挂。这扇窗只是给 <c>FlyoutBase.ShowAt</c> 一个 <c>FrameworkElement</c> 锚点，
/// 尺寸 1×1、透明、<c>WS_EX_TOOLWINDOW</c> 不进任务栏；<c>ShouldConstrainToRootBounds=False</c>
/// （WASDK ≥ 1.4）让菜单能画在这枚小根之外。摆位照 TranslucentTB：先把宿主窗挪到光标，
/// 再 <c>ShowAt(Root, Position=(0,0))</c>，由系统自己按工作区翻转。
/// </para>
/// <para>
/// <b>为什么整进程只建一次、收起只 Hide 不 Close</b>：窗口销毁会走
/// <c>XamlIsland::Close → XamlDiagnostics::RemoveRootObjectFromLVT</c>，VS 注入的 XAML 诊断
/// tap（Microsoft.VisualStudio.DesignTools.WinUITap.dll）在这条路上读空指针
/// （microsoft-ui-xaml#10587 / DevCom 11159068，F5 且开着 XAML 诊断时必现 0xC0000005）。
/// 每次右键都 new + Close 等于每发都踩一次；复用单例后整个会话没有"销毁窗口"这一拍。
/// 弹层 Popup 由框架自己开关，应用里其它 MenuFlyout 也一直这么用，不走 XamlIsland::Close。
/// </para>
/// </summary>
public sealed partial class TrayMenuWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;     // 不进任务栏 / Alt+Tab
    private const uint MonitorDefaultToNearest = 2;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    /// <summary>建一次就留着：收起是 Hide，不再换引用、不再 Close。</summary>
    private static TrayMenuWindow? _current;

    private Action _onShow;
    private Action _onExit;
    private int _x;
    private int _y;
    private bool _visible;        // 宿主窗是否在屏上
    private bool _menuOpen;       // MenuFlyout 是否展开
    private bool _openRequested;  // 等 Root.Loaded 补开弹层
    private bool _reopen;         // 菜单开着又右键了一发：收完按新位置重开
    private bool _exiting;        // 主窗已关、事件循环正在收：别再 Show 回来

    private TrayMenuWindow(int x, int y, Action onShow, Action onExit)
    {
        InitializeComponent();
        _x = x;
        _y = y;
        _onShow = onShow;
        _onExit = onExit;

        ShowItem.Text = Strings.Get("Tray_ShowWindow");
        ExitItem.Text = Strings.Get("Tray_Exit");
        // 弹层主题跟这扇窗的根走（应用级那枚只在启动时定基线，运行期换肤靠根元素 + Opened 补刷）
        App.ApplyPopupTheme(Root);

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.SetBorderAndTitleBar(false, false);
        }

        IntPtr hwnd = WindowNative.GetWindowHandle(this);
        int exStyle = GetWindowLongW(hwnd, GwlExStyle);
        SetWindowLongW(hwnd, GwlExStyle, exStyle | WsExToolWindow);

        // 首轮 ShowAt 必须等 Root 进可视树；复用时它已 Loaded，Open() 里直接开。
        // 两条路都汇到 TryShowMenu，靠 _openRequested 保证只开一次。
        Root.Loaded += (_, _) => TryShowMenu();
    }

    /// <summary>弹层挂在独立顶层、不跟着主窗根元素的运行期主题翻，开一次补一次。</summary>
    private void ThemeRefresh_Opened(object sender, object e) => App.ApplyFlyoutTheme(sender, e);

    /// <summary>
    /// 托盘右键的入口：整进程只建一次窗；重复右键只是换个光标位置、换掉两枚命令再重新展开。
    /// </summary>
    public static void Show(int x, int y, Action onShow, Action onExit)
    {
        TrayMenuWindow menu = _current ??= new TrayMenuWindow(x, y, onShow, onExit);
        if (menu._exiting)
        {
            return;
        }

        menu._x = x;
        menu._y = y;
        menu._onShow = onShow;
        menu._onExit = onExit;
        menu.Open();
    }

    private void Open()
    {
        if (_exiting)
        {
            return;
        }

        if (_menuOpen)
        {
            // 不在 Closed 回调里重入 ShowAt：那一拍弹层还在收，等下一轮队列再展开。
            _reopen = true;
            TrayMenu.Hide();
            return;
        }

        _visible = true;
        _openRequested = true;

        AppWindow.Show();
        Place();
        Activate();
        TryShowMenu();
    }

    private void TryShowMenu()
    {
        if (_exiting || !_openRequested || _menuOpen || !Root.IsLoaded)
        {
            return;
        }

        _openRequested = false;
        _menuOpen = true;
        try
        {
            TrayMenu.ShowAt(Root, new FlyoutShowOptions
            {
                // Position 是相对锚点的 DIP；宿主窗已经挪到光标，(0,0) 就是光标那一拍。
                Position = new Point(0, 0),
                Placement = FlyoutPlacementMode.Bottom,
                // 原生右键菜单的口径（TranslucentTB 的 ShowAt 不带 options，即默认 Standard）：
                // 弹层拿到焦点，Esc / 方向键 / Enter 才由 MenuFlyout 自己接走。
                ShowMode = FlyoutShowMode.Standard,
            });
        }
        catch (Exception ex)
        {
            _menuOpen = false;
            App.Log("tray-menu: ShowAt 失败：" + ex.Message);
            Dismiss();
        }
    }

    /// <summary>
    /// 把宿主窗挪到光标（物理像素，与 GetCursorPos 同一坐标空间）并压成 1×1。
    /// 光标可能在任务栏里（托盘图标就在那儿），工作区之外弹层不好摆，所以先夹进工作区——
    /// 与 TranslucentTB 的 MoveHiddenWindow / ExtendIntoArea 同一口径。
    /// 用 SetWindowPos 而不是 AppWindow.ResizeClient：这里要的就是一个不被最小尺寸约束的锚点。
    /// </summary>
    private void Place()
    {
        WorkArea work = GetWorkArea(_x, _y);
        int left = Math.Max(work.Left, Math.Min(_x, work.Right - 1));
        int top = Math.Max(work.Top, Math.Min(_y, work.Bottom - 1));

        IntPtr hwnd = WindowNative.GetWindowHandle(this);
        if (!SetWindowPos(hwnd, IntPtr.Zero, left, top, 1, 1, SwpNoZOrder | SwpNoActivate))
        {
            App.Log("tray-menu: 摆位失败 " + Marshal.GetLastWin32Error());
        }
    }

    private void OnShowClick(object sender, RoutedEventArgs e) => _onShow();

    private void OnExitClick(object sender, RoutedEventArgs e) => _onExit();

    /// <summary>原生 MenuFlyout 点完/点别处会自己收并抛 Closed，这一拍才把宿主窗藏起来。</summary>
    private void OnMenuClosed(object? sender, object e)
    {
        _menuOpen = false;

        if (_reopen)
        {
            _reopen = false;
            Microsoft.UI.Dispatching.DispatcherQueue? queue =
                Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            if (queue is not null && queue.TryEnqueue(Open))
            {
                return;
            }
        }

        Dismiss();
    }

    /// <summary>收宿主窗：只 Hide，不 Close（原因见类注释）。重复调用无害。</summary>
    public void Dismiss()
    {
        if (!_visible)
        {
            return;
        }

        _visible = false;
        _openRequested = false;
        _reopen = false;

        try
        {
            AppWindow.Hide();
        }
        catch (Exception ex)
        {
            App.Log("tray-menu: 收窗失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 主窗真关掉那一拍收摊：清待重开标记、收弹层、藏宿主窗，并钉死 <c>_exiting</c>，
    /// 免得 MenuFlyout 的 Closed 或队列里没跑完的右键又把窗 Show 回来。
    /// <para>仍然不 Close（原因见类注释）——窗口的销毁交给进程结束时系统回收，
    /// 这样退出路径也不会走 <c>XamlIsland::Close</c> 那条 VS 诊断 tap 的崩溃栈。</para>
    /// </summary>
    public static void PrepareForExit()
    {
        if (_current is not { } menu)
        {
            return;
        }

        menu._exiting = true;
        menu._reopen = false;
        menu._openRequested = false;
        try
        {
            menu.TrayMenu.Hide();
        }
        catch (Exception ex)
        {
            App.Log("tray-menu: 退出收弹层失败：" + ex.Message);
        }

        menu.Dismiss();
    }

    private static WorkArea GetWorkArea(int x, int y)
    {
        var point = new NativePoint { X = x, Y = y };
        var info = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
        IntPtr monitor = MonitorFromPoint(point, MonitorDefaultToNearest);
        if (monitor != IntPtr.Zero && GetMonitorInfoW(monitor, ref info))
        {
            return new WorkArea(info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom);
        }

        // 拿不到监视器信息就退回主屏尺寸，少的只是任务栏那一条
        return new WorkArea(0, 0, GetSystemMetrics(0), GetSystemMetrics(1));
    }

    private readonly record struct WorkArea(int Left, int Top, int Right, int Bottom);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int cbSize;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern int SetWindowLongW(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetrics(int nIndex);
}
#endif
