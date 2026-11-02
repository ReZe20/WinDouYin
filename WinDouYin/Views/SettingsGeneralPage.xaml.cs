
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
    public SettingsViewModel ViewModel { get; }

    /// <summary>顶栏搜索框在设置页里命中这一条时来这儿找回那颗控件（键见 <see cref="SettingsSearchIndex"/>）。</summary>
    FrameworkElement? ISettingsLocateTarget.FindLocateTarget(string key) => key switch
    {
        "startup-page" => StartupPageCard,
        "theme" => ThemeCard,
        "reset" => ResetButton,
        _ => null,
    };

    public SettingsGeneralPage()
    {
        // 设置页从不自己 new ConfigService：状态归 App 持有的共享单例
        var app = Application.Current as App;
        ViewModel = app?.ViewModel ?? new SettingsViewModel(new ConfigService());
        InitializeComponent();
        DataContext = this;
    }

    private async void ResetSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            // 代码取带点资源名要把点换成斜杠（MRT 口径）；按字面传 "X.Y" 会抛。
            Title = Strings.Get("Settings_ResetConfirm/Title"),
            Content = Strings.Get("Settings_ResetConfirm/Content"),
            PrimaryButtonText = Strings.Get("Settings_ResetConfirm/PrimaryButtonText"),
            CloseButtonText = Strings.Get("Settings_ResetConfirm/CloseButtonText"),
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = App.GetPopupTheme(),
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await ViewModel.ResetAllSettingsAsync();
        }
    }
}
