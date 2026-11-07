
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
        typeof(SettingsPagesPage),
        typeof(SettingsPlaybackPage),
        typeof(SettingsShortcutsPage),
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

    /// <summary>
    /// 顶栏搜索框在设置页里命中一条设置项之后走这儿：把二级页宿主翻到登记表指的那一页，
    /// 再把那一页上那颗控件交出去（滚进视口与闪高亮由宿主窗口做）。找不到就回 null。
    /// </summary>
    internal FrameworkElement? LocateSetting(string key)
    {
        SettingsSearchEntry? entry = SettingsSearchIndex.Find(key);
        if (entry is null)
        {
            return null;
        }

        SelectTab(entry.Tab);
        return (PageHost.Content as ISettingsLocateTarget)?.FindLocateTarget(key);
    }

    /// <summary>
    /// 翻到第 <paramref name="index"/> 个二级页。页签选中项与 PageHost 两处都要对得上：
    /// 「接入记录」是从 MCP 那一页往里钻的（<c>SettingsMcpPage</c> 请的是 PageHost 这枚内层 Frame），
    /// 光改选中项不会把宿主从钻进去的那一页翻回来。
    /// </summary>
    private void SelectTab(int index)
    {
        if (index < 0 || index >= Tabs.Items.Count)
        {
            return;
        }

        if (Tabs.Items[index] is SelectorBarItem item && !ReferenceEquals(Tabs.SelectedItem, item))
        {
            // 选中项一改，OnTabSelectionChanged 会带着滑动转场把二级页打开
            Tabs.SelectedItem = item;
        }

        if (PageHost.CurrentSourcePageType != Pages[index])
        {
            ShowPage(index, animate: false);
        }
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
