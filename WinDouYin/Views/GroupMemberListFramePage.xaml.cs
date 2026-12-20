using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using WinDouYin.Controls;

namespace WinDouYin.Views;

/// <summary>
/// 群成员列表页的 Frame 宿主页。NavigationCacheMode=Required，直接承接 MessagesPanel
/// 里现成的成员列表 Grid；分组视图与滚动状态都不因进出转场而重建。
/// </summary>
public sealed partial class GroupMemberListFramePage : Page
{
    public GroupMemberListFramePage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is MessagesPanel panel)
        {
            panel.AttachGroupMemberListPane(Host);
        }
    }
}
