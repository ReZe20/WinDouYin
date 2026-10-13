using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinDouYin.Controls;
using WinDouYin.Views;

namespace WinDouYin;

public sealed partial class MainWindow : Window
{
    /// <summary>标题栏区域重算的合拍器：拖拽缩放时每个 SizeChanged 都重算会带上一次 TransformToVisual（强制布局），
    /// 连续改动会把 resize 循环拖慢；等缩放停下来 120ms 再算一次就够——期间按钮短暂不可点无碍。</summary>
    private readonly DispatcherQueueTimer _titlebarSettle;

    // 缩放骤发取证：事件数 / 合成帧数 / 我们处理器自占耗时，爆完记一行到 startup.log
    private readonly DispatcherQueueTimer _resizeReport;
    private readonly Stopwatch _resizeClock = new();
    private int _resizeEvents;
    private int _resizeFrames;
    private long _resizeHandlerTicks;
    private bool _resizeFramesHooked;

    // 内容冻结框（见 UpdateNavFreeze）：拖拽期间导航内容钉在旧尺寸，只更新缩放变换
    private bool _navFrozen;
    private double _freezeW;
    private double _freezeH;

    // ── 诊断总闸：窗口尺寸变化路径上的"我们的代码"─────────────────────────
    // false = 拖拽/缩放窗口时，下列全部不跑：诊断量尺（帧计数/日志）、内容冻结框（UpdateNavFreeze）、
    // 舞台的缩放通知（NoteWindowResize）、标题栏续拍、登录面板随窗适配。
    // 只剩两件保命动作：标题栏命中区在拖拽停下算一次；视频元素把新尺寸应用一次。
    // 目的：回答"缩放卡顿到底是不是我们自己的代码造成的"——全关了还卡，就该去框架/机器侧找。
    internal static readonly bool ResizeWorkEnabled = false;

    public MainWindow()
    {
        InitializeComponent();
        App.Log("MW: XAML 已加载");
        AppWindow.Resize(new SizeInt32(1560, 980));

        var startup = AppPages.Find(((App)Application.Current).ViewModel.AppSettingsVM.StartupPage)
            ?? AppPages.StartupChoices[0];
        Nav.SelectedItem = FindNavItem(startup.Tag);
        ContentFrame.Navigate(startup.PageType);
        App.Log("MW: 起始站已导航 " + startup.PageType.Name);
        Nav.ItemInvoked += Nav_ItemInvoked;

        ExtendsContentIntoTitleBar = true;

        // 头像格要让位给系统那三颗按钮，RightInset 就是它们占掉的宽度。
        // 要在首帧布局之前定好，否则 Passthrough 量到的是挪位前的矩形。
        AccountBadgeHost.Margin = new Thickness(0, 0, AppWindow.TitleBar.RightInset + 12, 0);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;

        // 头像格点开的是账号菜单（AccountBadge 自己的 Flyout），菜单里"登录"那枚才喊到这里：开居中登录面板；
        // 登录成功后面板自己请我们收起
        AccountBadgeHost.LoginRequested += OnLoginRequested;
        LoginOverlayPanel.DismissRequested += CloseLoginDialog;
        RootLayout.SizeChanged += (_, _) =>
        {
            if (!ResizeWorkEnabled)
            {
                return; // 诊断实验：窗口尺寸变化时我们的代码一律不跑（见 ResizeWorkEnabled）
            }

            // 让舞台知道窗口在动：缩放期间不做工作集修剪（那是一次同步页表活）
            long t0 = Stopwatch.GetTimestamp();
            MfStageControl.NoteWindowResize();
            UpdateNavFreeze();
            if (_loginDialogOpen)
            {
                FitLoginOverlay();
            }

            _resizeHandlerTicks += Stopwatch.GetTimestamp() - t0;
            NoteResizeBurst();

            // 标题栏命中区续拍：纵向拖动时标题栏尺寸不变、AppTitleBar.SizeChanged 不来，得由这里续
            _titlebarSettle.Stop();
            _titlebarSettle.Start();
        };
        _titlebarSettle = DispatcherQueue.CreateTimer();
        _titlebarSettle.Interval = TimeSpan.FromMilliseconds(120);
        _titlebarSettle.IsRepeating = false;
        _titlebarSettle.Tick += (_, _) => SetRegionsForCustomTitleBar();

        // 缩放骤发的帧率取证（见 NoteResizeBurst）：手停下来 400ms 记一行
        _resizeReport = DispatcherQueue.CreateTimer();
        _resizeReport.Interval = TimeSpan.FromMilliseconds(400);
        _resizeReport.IsRepeating = false;
        _resizeReport.Tick += (_, _) => ReportResizeBurst();
        AppTitleBar.Loaded += (_, _) => SetRegionsForCustomTitleBar();
        AppTitleBar.SizeChanged += (_, _) =>
        {
            _titlebarSettle.Stop();
            _titlebarSettle.Start();
        };

        // 内置设置项不会被 MenuItemTemplate 套用，且自带 AnimatedIcon 会与竖排模板重复；换成竖排模板并清掉图标
        Nav.Loaded += (_, _) =>
        {
            if (Nav.SettingsItem is NavigationViewItem settingsItem)
            {
                settingsItem.Icon = null;
                settingsItem.ContentTemplate = (DataTemplate)Nav.Resources["SettingsItemTemplate"];
            }
        };
    }

    private object? FindNavItem(string tag)
    {
        foreach (var item in Nav.MenuItems.Concat(Nav.FooterMenuItems))
        {
            if (item is NavItem nav && nav.Tag == tag)
            {
                return item;
            }
        }
        return null;
    }

    private void Nav_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        var target = args.IsSettingsInvoked
            ? typeof(SettingsPage)
            : args.InvokedItem is NavItem item ? AppPages.Find(item.Tag)?.PageType : null;

        if (target is not null && ContentFrame.CurrentSourcePageType != target)
        {
            ContentFrame.Navigate(target);
        }
    }

    private bool _loginDialogOpen;

    private void OnLoginRequested() => _ = OpenLoginDialogAsync();

    /// <summary>
    /// 登录面板 = 默认样式的 ContentDialog。开门前只做两件事之外的两个小动作：
    /// ① 默认的 ContentDialogMaxWidth 是 548，会把面板憋小——按窗口预算放开（只动尺寸，观感保持系统默认）；
    /// ② 每次打开重挂一张码（LoginPanel.Restart，上一张多半已过期）。
    /// </summary>
    private async Task OpenLoginDialogAsync()
    {
        if (_loginDialogOpen)
        {
            return;
        }

        _loginDialogOpen = true;
        LoginDialog.Resources["ContentDialogMaxWidth"] = Math.Max(600, RootLayout.ActualWidth - 160);
        if (LoginDialog.XamlRoot is null)
        {
            LoginDialog.XamlRoot = RootLayout.XamlRoot;
        }

        FitLoginOverlay();
        LoginOverlayPanel.Restart();
        try
        {
            await LoginDialog.ShowAsync();
        }
        catch (Exception ex)
        {
            App.Log("登录面板没弹出来：" + ex.Message);
        }
        finally
        {
            // 面板收场统一走这儿：停轮询、放掉这一趟
            _loginDialogOpen = false;
            LoginOverlayPanel.Cancel();
        }
    }

    private void CloseLoginDialog()
    {
        if (_loginDialogOpen)
        {
            LoginDialog.Hide();
        }
    }

    /// <summary>登录卡片比例 726:483：按窗口留边给预算，小窗就再等比缩（FitTo 里封顶 1:1）。</summary>
    private void FitLoginOverlay()
    {
        LoginOverlayPanel.FitTo(
            Math.Max(360, RootLayout.ActualWidth - 240),
            Math.Max(260, RootLayout.ActualHeight - 200));
    }

    private void OnLoginEscInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_loginDialogOpen)
        {
            return;
        }

        args.Handled = true;
        CloseLoginDialog();
    }

    /// <summary>
    /// 缩放骤发的帧率取证：事件数、合成帧数（CompositionTarget.Rendering）、我们处理器自占耗时，
    /// 一并记到 startup.log。fps 低而自占可忽略 → 重的不是我们的代码，得从渲染/框架侧找。
    /// </summary>
    private void NoteResizeBurst()
    {
        _resizeEvents++;
        if (!_resizeFramesHooked)
        {
            _resizeFramesHooked = true;
            _resizeClock.Restart();
            CompositionTarget.Rendering += OnResizeFrame;
        }

        _resizeReport.Stop();
        _resizeReport.Start();
    }

    private void OnResizeFrame(object? sender, object e) => _resizeFrames++;

    private void ReportResizeBurst()
    {
        if (_resizeFramesHooked)
        {
            CompositionTarget.Rendering -= OnResizeFrame;
            _resizeFramesHooked = false;
        }

        double ms = _resizeClock.Elapsed.TotalMilliseconds;
        _resizeClock.Reset();
        double fps = ms > 1 ? _resizeFrames * 1000.0 / ms : 0;
        double selfMs = _resizeHandlerTicks * 1000.0 / Stopwatch.Frequency;
        string page = ContentFrame.CurrentSourcePageType?.Name ?? "?";
        App.Log($"缩放骤发：页面 {page} · 事件 {_resizeEvents} · 帧 {_resizeFrames} · 时长 {ms:F0}ms · fps {fps:F0} · 处理器自占 {selfMs:F1}ms");

        // 手停稳了（本计时器就是"安静 400ms"）：冻结框解冻，整棵树在最终尺寸上真落位
        UnfreezeNav();
        _resizeEvents = 0;
        _resizeFrames = 0;
        _resizeHandlerTicks = 0;
    }

    /// <summary>
    /// 拖拽缩放期间的内容冻结框：把导航内容钉在第一拍量到的尺寸上，之后只更新缩放变换——
    /// NavigationView 里的整棵树（两页乒乓、视频面、信息区、控制条）不再逐帧重排重渲。
    /// 观感就是浏览器式的：窗口先跟手，内容拉伸着等，手停 400ms 后真落位。
    /// </summary>
    private void UpdateNavFreeze()
    {
        double availW = Math.Max(1, RootLayout.ActualWidth);
        double availH = Math.Max(1, RootLayout.ActualHeight - AppTitleBar.ActualHeight);

        if (!_navFrozen)
        {
            double w = NavFreeze.ActualWidth;
            double h = NavFreeze.ActualHeight;
            if (w < 1 || h < 1)
            {
                return;
            }

            _navFrozen = true;
            _freezeW = w;
            _freezeH = h;
            NavFreeze.HorizontalAlignment = HorizontalAlignment.Left;
            NavFreeze.VerticalAlignment = VerticalAlignment.Top;
            NavFreeze.Width = w;
            NavFreeze.Height = h;
            NavFreeze.RenderTransform = new ScaleTransform();
        }

        if (NavFreeze.RenderTransform is ScaleTransform scale)
        {
            scale.ScaleX = availW / _freezeW;
            scale.ScaleY = availH / _freezeH;
        }
    }

    /// <summary>缩放骤发结束（或从未开始）：冻结框解冻，整棵树在最终尺寸上真落一次位。</summary>
    private void UnfreezeNav()
    {
        if (!_navFrozen)
        {
            return;
        }

        _navFrozen = false;
        NavFreeze.Width = double.NaN;
        NavFreeze.Height = double.NaN;
        NavFreeze.HorizontalAlignment = HorizontalAlignment.Stretch;
        NavFreeze.VerticalAlignment = VerticalAlignment.Stretch;
        NavFreeze.RenderTransform = null;
    }

    private void SetRegionsForCustomTitleBar()
    {
        double scale = AppTitleBar.XamlRoot.RasterizationScale;

        // 标题栏整条是非客户区（拖动区），凡是要点的控件都得逐个挖成 Passthrough，
        // 少挖一个就是"看得见但点不动"，按下变成拖窗口。
        InputNonClientPointerSource.GetForWindowId(AppWindow.Id).SetRegionRects(
            NonClientRegionKind.Passthrough,
            [RectOf(TitleBarSearchBox, scale), RectOf(AccountBadgeHost, scale)]);
    }

    private static RectInt32 RectOf(FrameworkElement element, double scale)
    {
        Windows.Foundation.Rect bounds = element.TransformToVisual(null).TransformBounds(
            new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));

        return new RectInt32(
            (int)Math.Round(bounds.X * scale),
            (int)Math.Round(bounds.Y * scale),
            (int)Math.Round(bounds.Width * scale),
            (int)Math.Round(bounds.Height * scale));
    }
}

public sealed class NavItem
{
    public string TextKey { get; set; } = "";
    public string Text => Strings.Get(TextKey);
    public string Glyph { get; set; } = "";
    public string Tag { get; set; } = "";
}
