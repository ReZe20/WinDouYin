using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using WinDouYin.Controls;

namespace WinDouYin.Views;

/// <summary>
/// 群聊信息页的 Frame 宿主页。NavigationCacheMode=Required，直接承接 MessagesPanel
/// 里现成的群信息 Grid，让它作为群成员列表的返回页参与系统滑动转场。
/// </summary>
public sealed partial class GroupInfoFramePage : Page
{
    public GroupInfoFramePage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is MessagesPanel panel)
        {
            panel.AttachGroupInfoPane(Host);
        }
    }
}
