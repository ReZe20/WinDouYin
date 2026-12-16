
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.Service;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 设置二级页：程序。页名与页签由 <see cref="SettingsPage"/> 外壳负责。
/// 页面实例由 Frame 按 <c>NavigationCacheMode="Required"</c> 缓存。
/// </summary>
public sealed partial class SettingsGeneralPage : Page, ISettingsLocateTarget
{
    /// <summary>读数刷新：2 秒一拍，只在页面可见时跑（Unloaded 停掉，别让缓存页在后台空转）。</summary>
    private readonly DispatcherTimer _readout = new() { Interval = TimeSpan.FromSeconds(2) };

    /// <summary>程序往调色板里摆当前颜色那一拍：ColorChanged 跟着抬，但那不算用户改色。</summary>
    private bool _syncingAccentPicker;

    public SettingsViewModel ViewModel { get; }

    /// <summary>顶栏搜索框在设置页里命中这一条时来这儿找回那颗控件（键见 <see cref="SettingsSearchIndex"/>）。</summary>
    FrameworkElement? ISettingsLocateTarget.FindLocateTarget(string key) => key switch
    {
        "startup-page" => StartupPageCard,
        "onboarding" => OnboardingCard,
        "theme" => ThemeHost,
        "theme-accent" => ThemeAccentCard,
        "tray-enabled" => TrayEnabledCard,
        "message-notification" => MessageNotificationCard,
        "auto-start" => ExpandTrayForLocation(AutoStartCard),
        "close-action" => ExpandTrayForLocation(CloseActionCard),
        "memory-tier" => MemoryTierCard,
        "standby-preload" => StandbyPreloadCard,
        _ => null,
    };

    /// <summary>搜索定位到托盘展开区里的项时先把父卡展开，否则滚过去只看到一张收着的卡。</summary>
    private FrameworkElement ExpandTrayForLocation(FrameworkElement target)
    {
        TrayEnabledCard.IsExpanded = true;
        return target;
    }

    public SettingsGeneralPage()
    {
        // 设置页从不自己 new ConfigService：状态归 App 持有的共享单例
        var app = Application.Current as App;
        ViewModel = app?.ViewModel ?? new SettingsViewModel(new ConfigService());
        InitializeComponent();
        DataContext = this;

#if HAS_UNO
        // Skia 档没有 Win32 通知区、HKCU Run 项与 Windows 通知中心：这几张卡按下也不会有反应，
        // 索性不摆（同快捷键页的口径）。主题色的资源覆盖同样只在 Windows 档成立，一并收起。
        OnboardingCard.Visibility = Visibility.Collapsed;
        TrayEnabledCard.Visibility = Visibility.Collapsed;
        MessageNotificationCard.Visibility = Visibility.Collapsed;
        NotificationGroupLabel.Visibility = Visibility.Collapsed;
        AutoStartCard.Visibility = Visibility.Collapsed;
        CloseActionCard.Visibility = Visibility.Collapsed;
        ThemeAccentCard.Visibility = Visibility.Collapsed;
#endif

        _readout.Tick += (_, _) => MemoryReadout.Text = MemoryHost.Summary();
        Loaded += (_, _) =>
        {
            MemoryReadout.Text = MemoryHost.Summary();
            _readout.Start();
        };
        Unloaded += (_, _) => _readout.Stop();
    }

    private void OnReleaseMemoryClick(object sender, RoutedEventArgs e)
    {
        ReleaseMemoryButton.IsEnabled = false;
        MemoryReadout.Text = MemoryHost.ReleaseNow();
        _ = RestoreReleaseButtonAsync();
    }

    private async void OnRunOnboardingClick(object sender, RoutedEventArgs e)
    {
        if (Application.Current is not App app)
        {
            return;
        }

        RunOnboardingButton.IsEnabled = false;
        try
        {
            await app.ShowOnboardingAsync();
        }
        catch (Exception ex)
        {
            App.Log("打开初始化向导失败：" + ex.Message);
        }
        finally
        {
            RunOnboardingButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 「自定义颜色」那颗按钮的调色板弹层是独立顶层，不跟主窗根元素的运行期主题翻：
    /// 开一次补一次 <c>RequestedTheme</c>（算法在 <see cref="App.ApplyFlyoutTheme"/>）。
    /// 弹层本身由 <c>Button.Flyout</c> 按下自动弹出，这里只管主题与把当前颜色摆进调色板。
    /// </summary>
    private void OnAccentPickerFlyoutOpened(object sender, object e)
    {
        App.ApplyFlyoutTheme(sender, e);

        // 弹层里的 ColorPicker 是懒创建的：不在 XAML 里绑 Color（首次打开时它自己的默认色
        // 会先顺着 TwoWay 写回 VM，把设置里那枚颜色打掉），打开这一拍从 VM 显式摆一次。
        _syncingAccentPicker = true;
        try
        {
            AccentColorPicker.Color = ViewModel.AppSettingsVM.AccentFollowSystem
                ? AppAccents.SystemAccentOrDefault()
                : ViewModel.AppSettingsVM.AccentColor;
        }
        finally
        {
            _syncingAccentPicker = false;
        }
    }

    /// <summary>调色板换色：写回 VM（装资源与防抖落盘都在那条链上）；程序摆值那一拍不算用户改色。</summary>
    private void OnAccentColorPickerChanged(ColorPicker sender, ColorChangedEventArgs args)
    {
        if (!_syncingAccentPicker)
        {
            ViewModel.AppSettingsVM.AccentColor = args.NewColor;
        }
    }

    /// <summary>释放是异步落地的（GC 与工作集修剪都在别的线程上），1.5 秒后再刷新一次读数并放开按钮。</summary>
    private async Task RestoreReleaseButtonAsync()
    {
        await Task.Delay(1500);
        ReleaseMemoryButton.IsEnabled = true;
        MemoryReadout.Text = MemoryHost.Summary();
    }
}
