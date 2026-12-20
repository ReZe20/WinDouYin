using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using WinDouYin.Controls;

namespace WinDouYin.Views;

/// <summary>
/// 聊天详情页的 Frame 宿主页。不缓存；每次进会话新建一页并承接当次 ChatDetailView，
/// 返回会话列表后随退出转场结束一起释放整棵聊天控件树。
/// </summary>
public sealed partial class ChatDetailFramePage : Page
{
    private MessagesPanel? _panel;
    private ChatDetailView? _view;

    public ChatDetailFramePage()
    {
        InitializeComponent();
        Unloaded += (_, _) =>
        {
            if (_view is { } view
                && ReferenceEquals(view.Parent, Host)
                && _panel is { } panel)
            {
                panel.OnChatDetailViewUnloaded(view);
            }
        };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is ChatDetailNavigationArgs args)
        {
            _panel = args.Panel;
            _view = args.View;
            args.Panel.AttachChatView(Host, args.View);
        }
    }
}
