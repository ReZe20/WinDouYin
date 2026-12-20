using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using WinDouYin.Controls;

namespace WinDouYin.Views;

/// <summary>
/// 会话列表的 Frame 宿主页。NavigationCacheMode=Required，让 MessagesPanel 里现成的
/// 会话列表直接作为导航页参与系统滑动转场；页面实例常驻，滚动位置与控件状态都不重建。
/// </summary>
public sealed partial class ChatListFramePage : Page
{
    public ChatListFramePage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is MessagesPanel panel)
        {
            panel.AttachConversationPane(Host);
        }
    }
}
