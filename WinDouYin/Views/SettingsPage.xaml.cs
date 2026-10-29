
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;

namespace WinDouYin.Views;

/// <summary>
/// 设置页外壳：页名 + SelectorBar 选页 + 二级页宿主。
/// SelectorBarItem 只当表头（不挂内容），下方 Frame 按选中项打开对应的二级 Page；
/// 二级页带 <c>NavigationCacheMode="Required"</c>，Frame 会保留实例，切页签不重建控件与滚动位置。
/// 切换方向按索引决定：向后翻 FromRight、向前翻 FromLeft（与系统 SelectorBar 示例同口径）。
/// </summary>
public sealed partial class SettingsPage : Page
{
    private static readonly Type[] Pages =
    [
        typeof(SettingsGeneralPage),
        typeof(SettingsPlaybackPage),
        typeof(SettingsMcpPage),
    ];

    private bool _ready;
    private int _selectedIndex = -1;

    public SettingsPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Tabs.SelectedItem is null)
        {
            SelectSilently(0);
        }

        // SelectorBar 初始化时也会报一次 SelectionChanged，那时二级页宿主还没准备好；
        // 以 Loaded 这一拍补上首屏。页面被 Frame 缓存后再次 Loaded 时不再重开。
        if (_ready)
        {
            return;
        }

        _ready = true;
        _selectedIndex = Tabs.Items.IndexOf(Tabs.SelectedItem);
        ShowPage(_selectedIndex, animate: false);
    }

    private void OnTabSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_ready)
        {
            return;
        }

        int index = sender.Items.IndexOf(sender.SelectedItem);
        if (index < 0 || index == _selectedIndex)
        {
            return;
        }

        ShowPage(index, animate: true);
    }

    /// <summary>程序化改选中项时吞掉 SelectionChanged（首屏与以后可能的重置走这里）。</summary>
    private void SelectSilently(int index)
    {
        if (index < 0 || index >= Tabs.Items.Count)
        {
            return;
        }

        bool ready = _ready;
        _ready = false;
        try
        {
            Tabs.SelectedItem = Tabs.Items[index];
        }
        finally
        {
            _ready = ready;
        }
    }

    /// <summary>
    /// 打开二级页。页签不是回退栈，导航完把 Frame 的 BackStack 清掉；
    /// Required 页仍留在 Frame 的页缓存里，来回切不会重建。
    /// </summary>
    private void ShowPage(int index, bool animate)
    {
        if (index < 0 || index >= Pages.Length)
        {
            return;
        }

        Type pageType = Pages[index];
        if (PageHost.CurrentSourcePageType == pageType)
        {
            _selectedIndex = index;
            return;
        }

        int previous = _selectedIndex;
        NavigationTransitionInfo transition = animate
            ? new SlideNavigationTransitionInfo
            {
                Effect = index > previous
                    ? SlideNavigationTransitionEffect.FromRight
                    : SlideNavigationTransitionEffect.FromLeft,
            }
            : new SuppressNavigationTransitionInfo();

        _selectedIndex = index;
        PageHost.Navigate(pageType, null, transition);
        PageHost.BackStack.Clear();
    }
}
