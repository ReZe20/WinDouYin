
using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.Contracts;
using WinDouYin.ViewModels;

namespace WinDouYin.Controls;

/// <summary>
/// 标题栏右上角那一格账号头像。做成控件而不是写在 Window 里：
/// Window 内的 x:Bind 生成类要靠 FrameworkElement 找转换器，Window 不是 FrameworkElement。
/// 点它弹账号菜单：未登录时主页直接铺已保存账号、末尾摆登录；登录后主页摆消息/通知/退出，
/// 头部右上角那颗按钮翻到"选择账号"页——
/// 已保存的账号在那页点谁切谁，列表最后一项"添加账号"喊宿主开登录框，
/// "退出登录"先弹绑在按钮自己的确认 Flyout，确认后才只清当前号，其他号留在档案里等下一次点回来。
/// </summary>
public sealed partial class AccountBadge : UserControl, INotifyPropertyChanged
{
    private const int NoticesPollSeconds = 60;

    private DispatcherQueueTimer? _noticesTimer;

    public SettingsViewModel ViewModel { get; } = ((App)Application.Current).ViewModel;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>头像右上角那枚角标：消息未读 + 通知未读。</summary>
    public int UnreadTotal => ViewModel.MessagesVM.TotalUnread + ViewModel.NoticesVM.UnreadTotal;

    /// <summary>角标字面：到 99 就停，三位数不能把胶囊越拉越长。</summary>
    public string UnreadText => Cap(UnreadTotal);

    public Visibility UnreadVisibility => UnreadTotal > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>账号菜单「消息」那一项的角标：只算会话未读，不含通知。</summary>
    public string MessagesUnreadText => Cap(ViewModel.MessagesVM.TotalUnread);

    public Visibility MessagesUnreadVisibility =>
        ViewModel.MessagesVM.TotalUnread > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>账号菜单「通知」那一项的角标：只算互动通知未读。</summary>
    public string NoticesUnreadText => Cap(ViewModel.NoticesVM.UnreadTotal);

    public Visibility NoticesUnreadVisibility =>
        ViewModel.NoticesVM.UnreadTotal > 0 ? Visibility.Visible : Visibility.Collapsed;

    private static string Cap(int value) => value > 99 ? "99+" : value.ToString();

    private void NotifyUnread()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UnreadTotal)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UnreadText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UnreadVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MessagesUnreadText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MessagesUnreadVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NoticesUnreadText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NoticesUnreadVisibility)));
    }

    public string AccountTip => Strings.Get("TitleBar_Account");

    /// <summary>主页右上角那颗按钮：翻到已记录账号那一页。</summary>
    public string SwitchAccountsTip => Strings.Get("AccountFlyout_SwitchAccounts");

    /// <summary>账号页左上角返回主页。</summary>
    public string BackTip => Strings.Get("AccountFlyout_Back");

    /// <summary>账号页标题。</summary>
    public string ChooseAccountTitle => Strings.Get("AccountFlyout_ChooseAccount");

    /// <summary>列表最后一项"添加账号"的字面：复用 resw 那枚 Button 文案键。</summary>
    public string AddAccountLabel => Strings.Get("AccountFlyout_Add/Content");

    /// <summary>菜单里"登录"被按了就喊宿主把居中登录面板弹出来。</summary>
    public event Action? LoginRequested;

    /// <summary>账号列表最后一项"添加账号"被按了就喊宿主以"加号"模式开登录面板。</summary>
    public event Action? AddAccountRequested;

    /// <summary>菜单里"消息"被按了就喊宿主把右侧消息面板弹出来。</summary>
    public event Action? MessagesRequested;

    /// <summary>菜单里"通知"被按了就喊宿主把通知面板弹出来（私信下面那一项）。</summary>
    public event Action? NoticesRequested;

    public AccountBadge()
    {
        InitializeComponent();

#if !HAS_UNO
        // 与原来 XAML 上那枚 ShouldConstrainToRootBounds="True" 同值，只是换了位置：Uno 没实现这枚属性
        // （Uno0001），而 XAML 不能条件编译，所以只有 Windows 侧设它。
        AccountFlyout.ShouldConstrainToRootBounds = true;
#endif

        // 菜单内容跟着登录态走：开的那一刻现算，省得为两种状态各养一套绑定
        AccountFlyout.Opening += (_, _) => SyncMenuState();

        // 头像与账号菜单里那两枚角标共用同一份未读账：消息/通知任何一路变了都重算。
        ViewModel.NoticesVM.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NoticesViewModel.UnreadTotal))
            {
                NotifyUnread();
            }
        };
        ViewModel.MessagesVM.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MessagesViewModel.TotalUnread))
            {
                NotifyUnread();
            }
        };

        // 通知没有推送长连接：登录态下每分钟取一次未读（与桌面通知服务同一节奏），首帧先取一次。
        Loaded += (_, _) =>
        {
            if (_noticesTimer is null)
            {
                _noticesTimer = DispatcherQueue.CreateTimer();
                _noticesTimer.Interval = TimeSpan.FromSeconds(NoticesPollSeconds);
                _noticesTimer.IsRepeating = true;
                _noticesTimer.Tick += async (_, _) => await RefreshNoticesAsync();
            }

            _noticesTimer.Start();
            _ = RefreshNoticesAsync();
        };
        Unloaded += (_, _) => _noticesTimer?.Stop();
    }

    private async Task RefreshNoticesAsync()
    {
        if (!ViewModel.LoginVM.IsLoggedIn)
        {
            return;
        }

        await ViewModel.NoticesVM.RefreshUnreadAsync();
        NotifyUnread();   // 数没变也重算一次：登录后第一次要把角标从"无"翻出来
    }

    private void SyncMenuState()
    {
        // 每次开菜单都回主页，免得上次停在账号页；两页只留一页可见
        ShowMainPanel();

        ViewModel.LoginVM.ClearAccountMessage();
        ViewModel.LoginVM.RefreshAccounts();

        bool on = ViewModel.LoginVM.IsLoggedIn;
        bool showSaved = !on && ViewModel.LoginVM.Accounts.Count > 0;
        FlyoutTopRow.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        FlyoutTopDivider.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        FlyoutSavedAccountsHost.Visibility = showSaved ? Visibility.Visible : Visibility.Collapsed;
        FlyoutSavedDivider.Visibility = showSaved ? Visibility.Visible : Visibility.Collapsed;
        FlyoutMessages.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        FlyoutNotices.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        FlyoutLogin.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        FlyoutSignOut.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

        // 开菜单顺手把通知未读取新：菜单里那枚角标等这一发回来再翻
        if (on)
        {
            _ = RefreshNoticesAsync();
        }
    }

    /// <summary>两页同住这一枚 Flyout，只留一页可见；账号列表不套子弹层，退出确认那枚是按钮自己挂的 Flyout。</summary>
    private void ShowMainPanel()
    {
        MainPanel.Visibility = Visibility.Visible;
        AccountsPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>头部右上角那颗按钮：翻到已记录账号那一页，顺手把档案刷新一次。</summary>
    private void OnSwitchAccountsClick(object sender, RoutedEventArgs e)
    {
        ViewModel.LoginVM.RefreshAccounts();
        MainPanel.Visibility = Visibility.Collapsed;
        AccountsPanel.Visibility = Visibility.Visible;
    }

    private void OnAccountsBackClick(object sender, RoutedEventArgs e) => ShowMainPanel();

    private void OnFlyoutMessages(object sender, RoutedEventArgs e)
    {
        AccountFlyout.Hide();
        MessagesRequested?.Invoke();
    }

    private void OnFlyoutNotices(object sender, RoutedEventArgs e)
    {
        AccountFlyout.Hide();
        NoticesRequested?.Invoke();
    }

    private void OnFlyoutLogin(object sender, RoutedEventArgs e)
    {
        AccountFlyout.Hide();
        LoginRequested?.Invoke();
    }

    private void OnFlyoutAddAccount(object sender, RoutedEventArgs e)
    {
        AccountFlyout.Hide();
        AddAccountRequested?.Invoke();
    }

    /// <summary>二次确认里点「取消」：只收确认框，主菜单留在原地。</summary>
    private void OnSignOutCancel(object sender, RoutedEventArgs e) => SignOutConfirmFlyout.Hide();

    /// <summary>
    /// 二次确认里点「退出登录」：先收确认框与主菜单，再真的退出——只清当前号，
    /// 其他号仍留在账号列表里，下一次点回来不必重扫。
    /// </summary>
    private void OnSignOutConfirmed(object sender, RoutedEventArgs e)
    {
        SignOutConfirmFlyout.Hide();
        AccountFlyout.Hide();
        _ = ViewModel.LoginVM.SignOutAsync();
    }

    /// <summary>弹层挂在独立顶层、不跟着主窗根元素的运行期主题翻，开一次补一次（算法在 App.ApplyFlyoutTheme）。</summary>
    private void ThemeRefresh_Opened(object sender, object e) => App.ApplyFlyoutTheme(sender, e);

    /// <summary>
    /// 点某个已保存账号就切过去。切失败时弹层留着，好让人看见那句"为什么没切开"；
    /// 切成功才收起——头像格自己会跟着 LoginVM.Avatar 换人。
    /// </summary>
    private async void OnAccountRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string uid } || uid.Length == 0)
        {
            return;
        }

        if (ViewModel.LoginVM.IsAccountBusy)
        {
            return;
        }

        bool isCurrent = string.Equals(Douyin.Feed.CurrentAccountUid, uid, StringComparison.Ordinal)
            && ViewModel.LoginVM.IsLoggedIn;
        if (isCurrent)
        {
            AccountFlyout.Hide();
            return;
        }

        if (await ViewModel.LoginVM.SwitchAccountAsync(uid))
        {
            AccountFlyout.Hide();
        }
    }
}
