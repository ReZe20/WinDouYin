using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.ViewModels;

namespace WinDouYin.Controls;

/// <summary>
/// 标题栏右上角那一格账号头像。做成控件而不是写在 Window 里：
/// Window 内的 x:Bind 生成类要靠 FrameworkElement 找转换器，Window 不是 FrameworkElement。
/// 点它弹账号菜单（Flyout）："登录 / 重新打开登录框 / 退出登录"按登录态现算；登录面板归宿主开。
/// </summary>
public sealed partial class AccountBadge : UserControl
{
    public SettingsViewModel ViewModel { get; } = ((App)Application.Current).ViewModel;

    public string AccountTip => Strings.Get("TitleBar_Account");

    /// <summary>菜单里"登录 / 重新打开登录框"被按了就喊宿主把居中登录面板弹出来。</summary>
    public event Action? LoginRequested;

    /// <summary>菜单里"消息"被按了就喊宿主把右侧消息面板弹出来。</summary>
    public event Action? MessagesRequested;

    public AccountBadge()
    {
        InitializeComponent();

        // 菜单内容跟着登录态走：开的那一刻现算，省得为两种状态各养一套绑定
        AccountFlyout.Opening += (_, _) => SyncMenuState();
    }

    private void SyncMenuState()
    {
        bool on = ViewModel.LoginVM.IsLoggedIn;
        FlyoutHeader.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        FlyoutMessages.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        FlyoutLogin.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        FlyoutReopen.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        FlyoutSignOut.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnFlyoutMessages(object sender, RoutedEventArgs e)
    {
        AccountFlyout.Hide();
        MessagesRequested?.Invoke();
    }

    private void OnFlyoutLogin(object sender, RoutedEventArgs e)
    {
        AccountFlyout.Hide();
        LoginRequested?.Invoke();
    }

    /// <summary>退出登录。罐子/盘上那份都由 LoginVM 清，格子上那圈占位字形自己会回来。</summary>
    private void OnFlyoutSignOut(object sender, RoutedEventArgs e)
    {
        AccountFlyout.Hide();
        ViewModel.LoginVM.SignOut();
    }
}
