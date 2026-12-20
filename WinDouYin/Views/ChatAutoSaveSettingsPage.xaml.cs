using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 聊天头「更多」打开的页：消息免打扰、置顶聊天，以及「保存收到的分享 / 保存发出的分享」两枚按会话开关，
/// 与群聊信息页「会话设置」里的那几行同源；设置 → 消息页的聊天选择列表维护这两份清单，并统一维护画质与保存位置。
/// 与历史搜索页共用 MessagesPanel 的 RightSplit.Pane 那一扇 Frame，
/// NavigationCacheMode=Required（XAML 声明），切走切回不重建。
/// </summary>
public sealed partial class ChatAutoSaveSettingsPage : Page
{
    public ChatAutoSaveSettingsPage()
    {
        InitializeComponent();
    }

    public MessagesViewModel Messages => ((App)Application.Current).ViewModel.MessagesVM;

    /// <summary>返回键：动 ChatPane 与 Pane 开合的活抛回宿主，与历史搜索页同一约定。</summary>
    public event Action? CloseRequested;

    /// <summary>「分享自动保存设置」入口：由宿主转给主窗，切到 设置 → 消息 页并定位分享自动保存卡片。</summary>
    public event Action? SettingsRequested;

    private void OnBackClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void OnAutoSaveSettingsClick(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    private bool _settingUiSyncing;

    private async void OnChatMuteToggled(object sender, RoutedEventArgs e)
    {
        if (_settingUiSyncing || sender is not ToggleSwitch toggle
            || toggle.IsOn == Messages.ChatGroupMuted)
        {
            return;
        }

        _settingUiSyncing = true;
        try
        {
            await Messages.SetGroupMutedAsync(toggle.IsOn);
        }
        finally
        {
            _settingUiSyncing = false;
        }
    }

    private async void OnChatPinToggled(object sender, RoutedEventArgs e)
    {
        if (_settingUiSyncing || sender is not ToggleSwitch toggle
            || toggle.IsOn == Messages.ChatGroupPinned)
        {
            return;
        }

        _settingUiSyncing = true;
        try
        {
            await Messages.SetGroupPinnedAsync(toggle.IsOn);
        }
        finally
        {
            _settingUiSyncing = false;
        }
    }
}
