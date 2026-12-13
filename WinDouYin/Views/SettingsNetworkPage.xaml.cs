using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.Service;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 设置二级页：网络。页名与页签由 <see cref="SettingsPage"/> 外壳负责。
/// 页面实例由 Frame 按 <c>NavigationCacheMode="Required"</c> 缓存。
/// 这里只摆控件，代理的生效时机与范畴语义都在 <see cref="ProxyConfig"/> / VM 里。
/// </summary>
public sealed partial class SettingsNetworkPage : Page, ISettingsLocateTarget
{
    public SettingsViewModel ViewModel { get; }

    /// <summary>顶栏搜索命中这一条时来这儿找回那颗控件（键见 <see cref="SettingsSearchIndex"/>）。</summary>
    FrameworkElement? ISettingsLocateTarget.FindLocateTarget(string key) => key switch
    {
        "disable-ipv6" => DisableIPv6Card,
        "proxy-enabled" => ProxyEnabledCard,
        "proxy-address" => ProxyAddressCard,
        "proxy-scopes" => ProxyScopesCard,
        _ => null,
    };

    public SettingsNetworkPage()
    {
        // 设置页从不自己 new ConfigService：状态归 App 持有的共享单例
        var app = Application.Current as App;
        ViewModel = app?.ViewModel ?? new SettingsViewModel(new ConfigService());
        InitializeComponent();
        DataContext = this;
    }
}
