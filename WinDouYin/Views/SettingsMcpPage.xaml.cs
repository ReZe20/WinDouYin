using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using WinDouYin.Contracts;
using WinDouYin.Service;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 设置二级页：MCP。页名与页签由 <see cref="SettingsPage"/> 外壳负责；
/// 页面实例由 Frame 按 <c>NavigationCacheMode="Required"</c> 缓存。
///
/// 策略（权限真值）在机器级目录，只有管理员能写；这里只读。
/// 批准 / 重新生成 / 撤销 / 移除都经 <see cref="McpAdminClient"/> 以 UAC 拉起管理员 CLI。
/// </summary>
public sealed partial class SettingsMcpPage : Page, ISettingsLocateTarget
{
    public SettingsViewModel ViewModel { get; }

    /// <summary>顶栏搜索框在设置页里命中这一条时来这儿找回那颗控件（键见 <see cref="SettingsSearchIndex"/>）。</summary>
    FrameworkElement? ISettingsLocateTarget.FindLocateTarget(string key) => key switch
    {
        "mcp-enable" => McpEnableCard,
        "mcp-access-config" => McpAccessConfigCard,
        "mcp-access-list" => AccessCard,
        _ => null,
    };

    /// <summary>接入记录行；进页面、点刷新、或盘上那两份文件变了之后重读。</summary>
    public ObservableCollection<McpAccessRow> AccessRows { get; } = [];

    private readonly DispatcherQueue _queue = DispatcherQueue.GetForCurrentThread();
    private DispatcherQueueTimer? _reloadTimer;
    private FileSystemWatcher? _usageWatcher;
    private FileSystemWatcher? _policyWatcher;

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

    /// <summary>每次进入页面都重读并挂上监视：离开设置页这段时间里可能又接进来别的 agent。</summary>
    private void SettingsMcpPage_Loaded(object sender, RoutedEventArgs e)
    {
        ReloadPluginChoices();
        ReloadAccessRows();
        WatchAccessFiles();
    }

    private bool _suppressPluginChoice;

    private sealed record McpPluginOption(string Id, string Name);

    private void ReloadPluginChoices()
    {
        var options = new List<McpPluginOption> { new("", "默认（第一个可用插件）") };
        foreach (Models.BackendPluginChoice choice in Models.BackendPluginChoice.BuildChoices())
        {
            if (!choice.IsStub)
            {
                options.Add(new McpPluginOption(choice.Id, choice.Name + "  v" + choice.Version));
            }
        }

        _suppressPluginChoice = true;
        try
        {
            McpPluginCombo.ItemsSource = options;
            McpPluginCombo.SelectedValue = ViewModel.AppSettingsVM.McpPluginId ?? "";
        }
        finally
        {
            _suppressPluginChoice = false;
        }
    }

    private void McpPluginCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPluginChoice)
        {
            return;
        }

        if (McpPluginCombo.SelectedValue is string id)
        {
            ViewModel.AppSettingsVM.McpPluginId = id;
        }
    }

    /// <summary>离开这一页（含进三级页）就把监视摘掉：不在眼前时不该为别人的调用反复重铺列表。</summary>
    private void SettingsMcpPage_Unloaded(object sender, RoutedEventArgs e) => UnwatchAccessFiles();

    private void RefreshAccess_Click(object sender, RoutedEventArgs e)
    {
        ReloadAccessRows();
        WatchAccessFiles();
    }

    /// <summary>分组那一格：进到这一行的三级页去批准接入、管理分组与权限（25 项）。</summary>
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

    private async void InitPolicy_Click(object sender, RoutedEventArgs e)
    {
        if (!McpAdminClient.Supported)
        {
            ShowAdmin(Strings.Get("Settings_McpAdminUnsupported"), error: true);
            return;
        }

        InitPolicyButton.IsEnabled = false;
        ShowAdmin(Strings.Get("Settings_McpAdminWorking"), error: false);
        McpAdminResult result = await McpAdminClient.InitAsync();
        InitPolicyButton.IsEnabled = true;

        ShowAdmin(
            Describe(result, "Settings_McpPolicyInitDone"),
            error: result.Outcome is not (McpAdminOutcome.Success or McpAdminOutcome.Canceled));
        ReloadAccessRows();
    }

    private async void RemoveAccess_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key } button)
        {
            return;
        }

        McpAccessRow? row = AccessRows.FirstOrDefault(r => string.Equals(r.Key, key, StringComparison.Ordinal));
        ContentDialog confirm = new()
        {
            Title = Strings.Get("Settings_McpRemoveTitle"),
            Content = string.Format(Strings.Get("Settings_McpRemoveBody"), row?.Title ?? key),
            PrimaryButtonText = Strings.Get("Settings_McpRemovePrimary"),
            CloseButtonText = Strings.Get("Settings_McpCancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };

        if (await confirm.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        button.IsEnabled = false;
        ShowAdmin(Strings.Get("Settings_McpAdminWorking"), error: false);
        McpAdminResult result = await McpAdminClient.RemoveAsync(key);
        button.IsEnabled = true;

        ShowAdmin(
            result.Ok ? Strings.Get("Settings_McpRemoveDone") : Describe(result, "Settings_McpRemoveDone"),
            error: result.Outcome is not (McpAdminOutcome.Success or McpAdminOutcome.Canceled));
        ReloadAccessRows();
    }

    private void ReloadAccessRows()
    {
        IReadOnlyList<SavedAccountInfo> saved = LoadAccounts();
        McpPolicySnapshot policy = McpAccessStore.LoadPolicy();
        IReadOnlyList<McpAccessEntry> entries = McpAccessStore.LoadRows(policy);

        AccessRows.Clear();
        foreach (McpAccessEntry entry in entries)
        {
            McpAccessRow row = new(entry);
            AccessRows.Add(row);
            row.RebuildAccounts(saved);
        }

        bool missing = !policy.Exists;
        bool broken = policy.Exists && policy.Error.Length > 0;

        PolicyBanner.Visibility = missing || broken ? Visibility.Visible : Visibility.Collapsed;
        PolicyTitle.Text = missing
            ? Strings.Get("Settings_McpPolicyMissingTitle")
            : Strings.Get("Settings_McpPolicyBrokenTitle");
        PolicyText.Text = missing
            ? Strings.Get("Settings_McpPolicyMissingText")
            : string.Format(Strings.Get("Settings_McpPolicyBrokenText"), policy.Error);
        InitPolicyButton.Visibility = missing && McpAdminClient.Supported
            ? Visibility.Visible
            : Visibility.Collapsed;

        bool showList = !missing && !broken;
        bool empty = AccessRows.Count == 0;
        AccessCard.Visibility = showList ? Visibility.Visible : Visibility.Collapsed;
        AccessHeader.Visibility = showList && !empty ? Visibility.Visible : Visibility.Collapsed;
        AccessList.Visibility = showList && !empty ? Visibility.Visible : Visibility.Collapsed;
        AccessEmpty.Visibility = showList && empty ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 盯住策略与用量两份文件：agent 第一次连进来时 MCP 只会往用量里记一行"待批准"，
    /// 这一行该自己冒出来，不该要人再去按刷新。两份都写的是"临时文件 + 原子替换"，
    /// 落地时看到的是 Created/Deleted/Renamed 而不止 Changed，所以四类事件一律收。
    /// </summary>
    private void WatchAccessFiles()
    {
        WatchFile(McpAccessPaths.UsageFile, ref _usageWatcher);
        WatchFile(McpAccessPaths.PolicyFile, ref _policyWatcher);
    }

    private void UnwatchAccessFiles()
    {
        _usageWatcher?.Dispose();
        _usageWatcher = null;
        _policyWatcher?.Dispose();
        _policyWatcher = null;
        _reloadTimer?.Stop();
    }

    private void WatchFile(string path, ref FileSystemWatcher? slot)
    {
        if (slot is not null)
        {
            return;
        }

        string? directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            // 目录还没建（策略尚未初始化）：这次挂不上，初始化后重进页面即可挂上。
            return;
        }

        try
        {
            FileSystemWatcher watcher = new(directory, Path.GetFileName(path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            watcher.Changed += OnAccessFileChanged;
            watcher.Created += OnAccessFileChanged;
            watcher.Deleted += OnAccessFileChanged;
            watcher.Renamed += OnAccessFileChanged;
            watcher.EnableRaisingEvents = true;
            slot = watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // 挂不上监视只是退回手动刷新，不该让设置页报错。
        }
    }

    private void OnAccessFileChanged(object sender, FileSystemEventArgs e) => ScheduleReload();

    /// <summary>事件来自监视线程；回 UI 线程用一枚一次性延时器，把替换文件引发的连发并成一次重读。</summary>
    private void ScheduleReload()
    {
        _ = _queue.TryEnqueue(() =>
        {
            _reloadTimer ??= CreateReloadTimer();
            _reloadTimer.Stop();
            _reloadTimer.Start();
        });
    }

    private DispatcherQueueTimer CreateReloadTimer()
    {
        DispatcherQueueTimer timer = _queue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(400);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => ReloadAccessRows();
        return timer;
    }

    private static string Describe(McpAdminResult result, string successKey)
    {
        string detail = Summarize(result.Message);
        return result.Outcome switch
        {
            McpAdminOutcome.Success => detail.Length > 0
                ? $"{Strings.Get(successKey)}\n{detail}"
                : Strings.Get(successKey),
            McpAdminOutcome.Canceled => Strings.Get("Settings_McpAdminCanceled"),
            McpAdminOutcome.Conflict => Strings.Get("Settings_McpSaveConflict"),
            McpAdminOutcome.ElevationRequired => Strings.Get("Settings_McpAdminDenied"),
            McpAdminOutcome.Unsupported => Strings.Get("Settings_McpAdminUnsupported"),
            _ => detail.Length > 0
                ? string.Format(Strings.Get("Settings_McpAdminFailed"), result.ExitCode, detail)
                : string.Format(Strings.Get("Settings_McpAdminFailedNoDetail"), result.ExitCode),
        };
    }

    /// <summary>管理命令的输出压成一句：换行改分号、最多 400 字。</summary>
    private static string Summarize(string message)
    {
        string flat = message.Trim().Replace("\r\n", "\n").Replace('\n', '；');
        return flat.Length <= 400 ? flat : flat[..400] + "…";
    }

    private void ShowAdmin(string text, bool error)
    {
        if (error)
        {
            ErrorLine.Text = text;
            ErrorLine.Visibility = Visibility.Visible;
            AdminLine.Visibility = Visibility.Collapsed;
            return;
        }

        AdminLine.Text = text;
        AdminLine.Visibility = Visibility.Visible;
        ErrorLine.Visibility = Visibility.Collapsed;
    }

    /// <summary>本机登过的号；取数层没挂上或没档时给空，账号格里就一个头像都没有。</summary>
    private static IReadOnlyList<SavedAccountInfo> LoadAccounts()
    {
        try
        {
            return Douyin.Attached ? Douyin.Feed.RecentSavedAccounts() : [];
        }
        catch
        {
            return [];
        }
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
