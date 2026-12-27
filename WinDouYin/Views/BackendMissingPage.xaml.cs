using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WinDouYin.Views;

/// <summary>空实现（没装取数后端插件）时的主内容空态：导航只剩设置，内容区给出安装入口。</summary>
public sealed partial class BackendMissingPage : Page
{
    public BackendMissingPage()
    {
        InitializeComponent();
    }

    private void OnInstallClick(object sender, RoutedEventArgs e)
    {
#if !HAS_UNO
        App.ShowBackendInstall();
#endif
    }
}
