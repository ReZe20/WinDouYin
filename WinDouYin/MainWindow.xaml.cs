using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;
using WinDouYin.Views;

namespace WinDouYin;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new SizeInt32(1560, 980));

        var startup = AppPages.Find(((App)Application.Current).ViewModel.AppSettingsVM.StartupPage)
            ?? AppPages.StartupChoices[0];
        Nav.SelectedItem = FindNavItem(startup.Tag);
        ContentFrame.Navigate(startup.PageType);
        Nav.ItemInvoked += Nav_ItemInvoked;

        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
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

    private void SetRegionsForCustomTitleBar()
    {
        double scale = AppTitleBar.XamlRoot.RasterizationScale;

        var bounds = TitleBarSearchBox.TransformToVisual(null).TransformBounds(
            new Windows.Foundation.Rect(0, 0, TitleBarSearchBox.ActualWidth, TitleBarSearchBox.ActualHeight));

        var rect = new RectInt32(
            (int)Math.Round(bounds.X * scale),
            (int)Math.Round(bounds.Y * scale),
            (int)Math.Round(bounds.Width * scale),
            (int)Math.Round(bounds.Height * scale));

        InputNonClientPointerSource.GetForWindowId(AppWindow.Id)
            .SetRegionRects(NonClientRegionKind.Passthrough, new[] { rect });
    }
}

public sealed class NavItem
{
    public string TextKey { get; set; } = "";
    public string Text => Strings.Get(TextKey);
    public string Glyph { get; set; } = "";
    public string Tag { get; set; } = "";
}
