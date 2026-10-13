using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using WinDouYin.Views;

namespace WinDouYin;

public sealed partial class MainWindow : Window
{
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
            if (_loginDialogOpen)
            {
                FitLoginOverlay();
            }
        };
        AppTitleBar.Loaded += (_, _) => SetRegionsForCustomTitleBar();
        AppTitleBar.SizeChanged += (_, _) => SetRegionsForCustomTitleBar();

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
