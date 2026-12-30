using Microsoft.UI.Xaml.Controls;

namespace WindowIn.Controls;

public sealed partial class StartupSplash : UserControl
{
    public StartupSplash()
    {
        InitializeComponent();
        Loaded += (_, _) => Dismiss.Begin();
        Dismiss.Completed += (_, _) =>
        {
            if (Parent is Panel host) host.Children.Remove(this);
        };
    }
}
