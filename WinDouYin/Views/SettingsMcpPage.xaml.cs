using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.ApplicationModel.DataTransfer;
using WinDouYin.Contracts;
using WinDouYin.Service;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 设置二级页：MCP。页名与页签由 <see cref="SettingsPage"/> 外壳负责；
/// 页面实例由 Frame 按 <c>NavigationCacheMode="Required"</c> 缓存。
/// </summary>
public sealed partial class SettingsMcpPage : Page
{
    public SettingsViewModel ViewModel { get; }

    /// <summary>接入记录行；每次进页面/点刷新从 mcp-access.json 重读。</summary>
    public ObservableCollection<McpAccessRow> AccessRows { get; } = [];

    public SettingsMcpPage()
    {
        // 与设置外壳共用 App 持有的那一份 ViewModel
        var app = Application.Current as App;
        ViewModel = app?.ViewModel ?? new SettingsViewModel(new ConfigService());
        InitializeComponent();
        DataContext = this;

        // 加号/切号/退出之后账号那一排会重铺（RefreshAccounts 走 Clear+Add），接入记录的账号菜单跟着重读一遍：
        // 从这页的菜单里点"添加账号"登进来的那个号，不用再去按刷新就该出现。
        ViewModel.LoginVM.Accounts.CollectionChanged += (_, _) => ReloadAccessRows();
    }

    /// <summary>每次进入页面都重读：离开设置页这段时间里可能又接进来别的 agent。</summary>
    private void SettingsMcpPage_Loaded(object sender, RoutedEventArgs e) => ReloadAccessRows();

    private void RefreshAccess_Click(object sender, RoutedEventArgs e) => ReloadAccessRows();

    /// <summary>能力那一格：进到这一行的三级页去勾（25 项能力），返回时本页 Loaded 会重读一遍盘上的值。</summary>
    private void OpenCapabilities_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: McpAccessRow row })
        {
            Frame?.Navigate(typeof(SettingsMcpAccessPage), row, new SlideNavigationTransitionInfo
            {
                Effect = SlideNavigationTransitionEffect.FromRight,
            });
        }
    }

    private void RemoveAccess_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key } && McpAccessStore.Remove(key))
        {
            ReloadAccessRows();
        }
    }

    /// <summary>账号菜单里点中一个号：写回这条接入记录，行上的名字与头像立刻换。</summary>
    private void PickAccount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: McpAccountOption option })
        {
            return;
        }

        if (McpAccessStore.SetAccount(option.Owner.Key, option.Uid))
        {
            option.Owner.SetPinned(option.Uid);
        }
    }

    /// <summary>"添加账号"喊主窗口开那张登录面板（与标题栏头像菜单同一扇门），登完这个号就出现在菜单里。</summary>
    private void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: McpAccessRow })
        {
            ViewModel.RequestAddAccount();
        }
    }

    private void ReloadAccessRows()
    {
        (IReadOnlyList<SavedAccountInfo> saved, string currentUid) = LoadAccounts();

        AccessRows.Clear();
        foreach (McpAccessEntry entry in McpAccessStore.Load().OrderByDescending(static e => e.LastSeenUnix))
        {
            McpAccessRow row = new(entry);
            AccessRows.Add(row);
            row.LoadAccounts(saved, currentUid);
        }

        bool empty = AccessRows.Count == 0;
        AccessEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        AccessHeader.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        AccessList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>本机登过的号 + 当前用的那个；取数层没挂上或没档时都给空，菜单里就只剩"添加账号"。</summary>
    private static (IReadOnlyList<SavedAccountInfo> Saved, string CurrentUid) LoadAccounts()
    {
        try
        {
            return Douyin.Attached
                ? (Douyin.Feed.RecentSavedAccounts(), Douyin.Feed.CurrentAccountUid)
                : ([], string.Empty);
        }
        catch
        {
            return ([], string.Empty);
        }
    }

    private async void CopyMcpConfig_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(ViewModel.AppSettingsVM.McpConfigJson);
            Clipboard.SetContent(package);
        }
        catch
        {
            // 剪贴板被别的进程占着时静默失败，不弹二次确认。
            return;
        }

        ViewModel.AppSettingsVM.McpCopied = true;
        await Task.Delay(1600);
        ViewModel.AppSettingsVM.McpCopied = false;
    }

    private void OpenMcpFolder_Click(object sender, RoutedEventArgs e)
    {
        string exePath = ViewModel.AppSettingsVM.McpExePath;
        if (OperatingSystem.IsWindows() && File.Exists(exePath))
        {
            Reveal("explorer.exe", $"/select,\"{exePath}\"");
            return;
        }

        string? folder = Path.GetDirectoryName(exePath);
        while (!string.IsNullOrEmpty(folder) && !Directory.Exists(folder))
        {
            folder = Path.GetDirectoryName(folder);
        }

        if (string.IsNullOrEmpty(folder))
        {
            return;
        }

        Reveal(OperatingSystem.IsWindows() ? "explorer.exe" : "xdg-open", $"\"{folder}\"");
    }

    private static void Reveal(string fileName, string arguments)
    {
        try
        {
            Process.Start(new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = OperatingSystem.IsWindows(),
            });
        }
        catch
        {
            // 打开文件管理器失败不打断设置页。
        }
    }
}
