using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.Service;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 设置二级页：数据。统计本机数据目录的占用，并允许清理可重建的缓存；
/// 扫描本身只读文件大小（见 <see cref="AppDataUsage"/>），删除集中在 <see cref="AppDataCleanup"/>。
/// 页名与页签由 <see cref="SettingsPage"/> 外壳负责；页面实例由 Frame 按
/// <c>NavigationCacheMode="Required"</c> 缓存，切走再回来不重扫。
/// </summary>
public sealed partial class SettingsDataPage : Page, ISettingsLocateTarget
{
    public SettingsDataViewModel ViewModel { get; } = new();

    public SettingsDataPage()
    {
        InitializeComponent();
        DataContext = this;
    }

    /// <summary>首次进页扫一遍；页面实例被缓存后再 Loaded 不会重扫（<see cref="SettingsDataViewModel.ScanAsync"/> 自己记着）。</summary>
    private async void Page_Loaded(object sender, RoutedEventArgs e) => await ViewModel.ScanAsync();



    /// <summary>顶栏搜索框在设置页里命中这一页的条目时来这儿找回那颗控件（键见 <see cref="SettingsSearchIndex"/>）。</summary>
    FrameworkElement? ISettingsLocateTarget.FindLocateTarget(string key) => key switch
    {
        "data-usage" => DataTotalBlock,
        "data-breakdown" => DataCategoriesHeader,
        _ => null,
    };

    private async void OnRescanClick(object sender, RoutedEventArgs e) => await ViewModel.ScanAsync();

    /// <summary>行尾「清理」：先弹确认，再交给 AppDataCleanup 在后台删；清完 VM 会重新统计。</summary>
    private async void OnClearRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button
            || button.Tag is not AppDataKind kind
            || !AppDataCleanup.CanClear(kind)
            || ViewModel.IsScanning
            || XamlRoot is null)
        {
            return;
        }

        // DataTemplate 里不依赖 DataContext（ItemsRepeater 的模板上下文不一定把行对象挂上去），
        // 用 Tag 带枚举回来，再在 VM 的当前行集合里找同一类。
        DataUsageRow? row = null;
        foreach (DataUsageRow candidate in ViewModel.Categories)
        {
            if (candidate.Kind == kind)
            {
                row = candidate;
                break;
            }
        }

        if (row is null)
        {
            return;
        }

        long estimate = AppDataCleanup.EstimateClearable(row.Kind);
        string content = string.Format(
            CultureInfo.CurrentCulture,
            Strings.Get("Settings_DataClearConfirm"),
            row.Label,
            estimate > 0 ? SettingsDataViewModel.FormatSize(estimate) : row.SizeText);

        var dialog = new ContentDialog
        {
            Title = Strings.Get("Settings_DataClearTitle"),
            Content = content,
            PrimaryButtonText = Strings.Get("Settings_DataClearAction"),
            CloseButtonText = Strings.Get("Settings_DataClearCancel"),
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = App.GetPopupTheme(),
            XamlRoot = XamlRoot,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        button.IsEnabled = false;
        try
        {
            await ViewModel.ClearAsync(row);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    /// <summary>用系统的默认方式打开数据目录；Skia 档没有 shell 关联，走 xdg-open（与关于页那枚同一口径）。</summary>
    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        string target = AppDataUsage.Root;
        try
        {
            if (!Directory.Exists(target))
            {
                // 还没写过任何数据的机器：退到它的上一级，别按了没反应
                string? parent = Path.GetDirectoryName(target);
                if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                {
                    return;
                }

                target = parent;
            }

            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            }
            else
            {
                Process.Start(new ProcessStartInfo("xdg-open", "\"" + target + "\"") { UseShellExecute = false });
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("data: 打开数据目录失败 " + target + " " + ex.Message);
        }
    }
}
