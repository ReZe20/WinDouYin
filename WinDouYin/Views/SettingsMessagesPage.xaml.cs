using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.Service;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 设置二级页：消息。五件事都是"打开会话之后怎么用"，改完当场生效，落盘走外层防抖：
/// · 发送键——<c>MessagesPanel.OnChatInputKeyDown</c> 读它决定 Enter 是发还是换行；
/// · 自动标已读——<c>MessagesViewModel.MarkChatReadAsync</c> 读它决定推不推服务端读指针（本地红点照抹）；
/// · 历史搜索条数——<c>SearchHistoryAsync</c> 读它决定一次取多少条；
/// · 通知内容——<c>DesktopNotificationService</c> 读它决定摘要、头像、图片露不露；
/// · 本地保存——<c>ImMessageStore.StoreEnabled</c> 决定新消息写不写影子库；
///   最后一枚「清理」是动作而非开关，走 <see cref="ImDataCleanup"/>，带二次确认。
/// 页名与页签由 <see cref="SettingsPage"/> 外壳负责；页面实例由 Frame 按
/// <c>NavigationCacheMode="Required"</c> 缓存。
/// </summary>
public sealed partial class SettingsMessagesPage : Page, ISettingsLocateTarget
{
    public SettingsViewModel ViewModel { get; }

    public SettingsMessagesPage()
    {
        // 与设置外壳共用 App 持有的那一份 ViewModel
        var app = Application.Current as App;
        ViewModel = app?.ViewModel ?? new SettingsViewModel(new ConfigService());
        InitializeComponent();
        DataContext = this;
    }

    private bool _dbErrorShown;

    /// <summary>迁移失败只在首次进这页弹一次；本地库已停用，文件原样留着等下次启动重试。</summary>
    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        if (_dbErrorShown)
        {
            return;
        }

        string error = ImMessageStore.LocalDbError;
        if (error.Length == 0)
        {
            return;
        }

        _dbErrorShown = true;
        await ShowResult("本地聊天库加密不可用，已暂停本地保存。" + Environment.NewLine
            + error + Environment.NewLine + Environment.NewLine
            + "文件仍保留，下次启动会重试。");
    }

    /// <summary>顶栏搜索框在设置页里命中这一条时来这儿找回那颗控件（键见 <see cref="SettingsSearchIndex"/>）。</summary>
    FrameworkElement? ISettingsLocateTarget.FindLocateTarget(string key) => key switch
    {
        "message-send-key" => MessageSendKeyCard,
        "message-auto-read" => MessageAutoMarkReadCard,
        "message-history-limit" => MessageHistoryLimitCard,
        "message-notification-preview" => MessageNotificationPreviewCard,
        "message-local-history" => MessageLocalHistoryCard,
        "message-cleanup" => MessageCleanupCard,
        _ => null,
    };

    // ── 清理本地聊天数据 ──────────────────────────────────────────

    private async void OnClearDataClick(object sender, RoutedEventArgs e)
    {
        if (!ImDataCleanup.HasAccount)
        {
            await ShowResult("请先登录账号，再清理该账号的本地聊天数据。");
            return;
        }

        UpdateCleanupEstimate();
        if (XamlRoot is not null)
        {
            ClearDataDialog.XamlRoot = XamlRoot;
        }

        ContentDialogResult answer = await ClearDataDialog.ShowAsync();
        if (answer != ContentDialogResult.Primary)
        {
            return;
        }

        List<ImCleanupItem> items = CheckedItems();
        if (items.Count == 0)
        {
            return;   // 一个都没勾还点了清理：什么都不做，别白白抬事件
        }

        IReadOnlyList<ImCleanupResult> results = await Task.Run(() => ImDataCleanup.Clear(items));
        var lines = new List<string>(results.Count);
        foreach (ImCleanupResult r in results)
        {
            lines.Add(r.Label + "：" + (r.FreedBytes > 0 ? FormatSize(r.FreedBytes) : "无需清理"));
        }

        await ShowResult(string.Join(Environment.NewLine, lines));
    }

    private List<ImCleanupItem> CheckedItems()
    {
        var items = new List<ImCleanupItem>(4);
        if (CleanMessagesCheck.IsChecked == true) { items.Add(ImCleanupItem.Messages); }
        if (CleanConversationsCheck.IsChecked == true) { items.Add(ImCleanupItem.Conversations); }
        if (CleanRecallCheck.IsChecked == true) { items.Add(ImCleanupItem.Recall); }
        if (CleanImagesCheck.IsChecked == true) { items.Add(ImCleanupItem.Images); }
        return items;
    }

    private void OnCleanupOptionChanged(object sender, RoutedEventArgs e) => UpdateCleanupEstimate();

    /// <summary>按当前勾选算"预计可释放"——只 stat 几个文件，勾选变化即时跟上。</summary>
    private void UpdateCleanupEstimate()
    {
        // XAML 解析期 IsChecked="True" 就可能触发 Checked，那时下面那枚 TextBlock 还没建出来。
        if (CleanupSizeText is null)
        {
            return;
        }

        long bytes = 0;
        foreach (ImCleanupItem item in CheckedItems())
        {
            bytes += ImDataCleanup.Estimate(item);
        }

        CleanupSizeText.Text = bytes > 0
            ? "预计可释放 " + FormatSize(bytes) + "（实际结果以清理后为准）"
            : "当前没有可清理的本地数据。";
    }

    private async Task ShowResult(string text)
    {
        CleanupResultText.Text = text;
        if (XamlRoot is not null)
        {
            CleanupResultDialog.XamlRoot = XamlRoot;
        }

        await CleanupResultDialog.ShowAsync();
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => (bytes / (1024D * 1024 * 1024)).ToString("F1") + " GB",
        >= 1024L * 1024 => (bytes / (1024D * 1024)).ToString("F1") + " MB",
        >= 1024 => (bytes / 1024D).ToString("F1") + " KB",
        _ => bytes + " B",
    };
}
