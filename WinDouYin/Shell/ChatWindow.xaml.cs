using Microsoft.UI.Xaml;
using WinDouYin.Controls;
using WinDouYin.Service;
using WinDouYin.Views;
#if !HAS_UNO
using Microsoft.UI.Windowing;
using Windows.Graphics;
#endif

namespace WinDouYin;

/// <summary>
/// 聊天独立窗：与主窗同一个 exe、不同入口（--chat），独立进程、独立 UI 线程。
/// 整块复用主程序的 <see cref="MessagesPanel"/>（表情/引用/分享卡/撤回/已读/多选/群信息原样可用），
/// 以 IsDetached 切到两栏布局——会话列表常驻左、聊天页常驻右。关窗即退出本进程。
/// </summary>
internal sealed partial class ChatWindow : Window
{
    public ChatWindow()
    {
        InitializeComponent();

        // 整块复用主窗消息面板：铺满整宽（控件默认 380 是给主窗侧栏用的），切两栏，起长连接+装载。
        MessagesLayer.Width = double.NaN;
        MessagesLayer.IsDetached = true;
        _ = MessagesLayer.OpenAsync().ContinueWith(_ =>
        {
            // 两栏模式右侧要有内容：默认打开列表第一条（主窗是点一行才开，这里没有那一步）。
            MessagesLayer.DispatcherQueue.TryEnqueue(() =>
            {
                if (MessagesLayer.Messages.Rows.Count > 0)
                {
                    _ = MessagesLayer.OpenConversationAsync(MessagesLayer.Messages.Rows[0]);
                }
            });
        });

        Closed += (_, _) => Application.Current.Exit();

#if !HAS_UNO
        Title = "消息";
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        SetTitleBar(AppTitleBar);
        AppWindow.Resize(new SizeInt32(1180, 760));
        CenterOnPrimaryDisplay();
#endif
    }

    private void OnMessagesCloseRequested(object? sender, System.EventArgs e) => Close();

    /// <summary>分享卡：经导航信箱转给主程序，在它的 ContentFrame 里开视频页。</summary>
    private void OnShareOpenRequested(object? sender, ShareOpenEventArgs e) =>
        NavRelayService.RequestVideo(e.VideoId, e.ReviewArgs, e.Context, e.ConversationId);

    /// <summary>群成员主页：经导航信箱转给主程序，在它的 ContentFrame 里开用户页。</summary>
    private void OnGroupMemberOpenRequested(object? sender, MessagesPanel.GroupMemberOpenEventArgs e) =>
        NavRelayService.RequestUser(e.SecUid, e.Nickname);

    /// <summary>分享自动保存设置：经导航信箱请主程序切到 设置 → 消息 页并定位分享自动保存卡片。</summary>
    private void OnShareAutoSaveSettingsRequested(object? sender, System.EventArgs e) =>
        NavRelayService.RequestSettings();

    /// <summary>摆到主显示器工作区正中；拿不到显示区就交给系统默认位置。</summary>
    private void CenterOnPrimaryDisplay()
    {
        try
        {
            DisplayArea area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            RectInt32 work = area.WorkArea;
            AppWindow.Move(new PointInt32(
                work.X + (work.Width - AppWindow.Size.Width) / 2,
                work.Y + (work.Height - AppWindow.Size.Height) / 2));
        }
        catch
        {
            // 摆位失败不挡开窗
        }
    }
}
