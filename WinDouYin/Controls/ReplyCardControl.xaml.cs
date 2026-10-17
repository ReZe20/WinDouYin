using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.ViewModels;

namespace WinDouYin.Controls;

public sealed partial class ReplyCardControl : UserControl
{
    public ReplyCardControl()
    {
        InitializeComponent();
    }

    private void OnExpandClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CommentReplyRowViewModel reply)
        {
            reply.Toggle?.Invoke(reply);
        }
    }
}
