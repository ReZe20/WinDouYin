
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;

namespace WinDouYin.Views;

/// <summary>
/// 设置页外壳：页名 + Pivot 选页 + 二级页宿主。
/// PivotItem 只当表头（不挂内容），下方 Frame 按选中项打开对应的二级 Page；
/// 二级页带 <c>NavigationCacheMode="Required"</c>，Frame 会保留实例，切页签不重建控件与滚动位置。
/// </summary>
public sealed partial class SettingsPage : Page
{
    private static readonly Type[] Pages =
    [
        typeof(SettingsGeneralPage),
        typeof(SettingsPlaybackPage),
    ];

    private bool _ready;

    public SettingsPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Tabs.SelectedIndex < 0)
        {
            Tabs.SelectedIndex = 0;
        }

        // Pivot 初始化时也会报一次 SelectionChanged，那时二级页宿主还没准备好；
        // 以 Loaded 这一拍补上首屏。页面被 Frame 缓存后再次 Loaded 时不再重开。
        if (_ready)
        {
            return;
        }

        _ready = true;
        ShowPage(Tabs.SelectedIndex);
    }

    private void OnTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ready)
        {
            ShowPage(Tabs.SelectedIndex);
        }
    }

    /// <summary>
    /// 打开二级页。页签不是回退栈，导航完把 Frame 的 BackStack 清掉；
    /// Required 页仍留在 Frame 的页缓存里，来回切不会重建。
    /// </summary>
    private void ShowPage(int index)
    {
        if (index < 0 || index >= Pages.Length)
        {
            return;
        }

        Type pageType = Pages[index];
        if (PageHost.CurrentSourcePageType == pageType)
        {
            return;
        }

        PageHost.Navigate(pageType, null, new SuppressNavigationTransitionInfo());
        PageHost.BackStack.Clear();
    }
}
