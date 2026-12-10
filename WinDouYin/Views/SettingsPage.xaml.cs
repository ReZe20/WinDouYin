
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using WinDouYin.Models;
using WinDouYin.Service;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 设置页外壳：页名 + 预设 + SelectorBar 选页 + 二级页宿主。
/// SelectorBarItem 只当表头（不挂内容），下方 Frame 按选中项打开对应的二级 Page；
/// 二级页带 <c>NavigationCacheMode="Required"</c>，Frame 会保留实例，切页签不重建控件与滚动位置。
/// 切换方向按索引决定：向后翻 FromRight、向前翻 FromLeft（与系统 SelectorBar 示例同口径）。
/// 右上角那枚预设见 <see cref="SettingsViewModel.Presets"/>：状态与持久化都在共享 VM 里，这里只搭菜单与命名框。
/// </summary>
public sealed partial class SettingsPage : Page
{
    private static readonly Type[] Pages =
    [
        typeof(SettingsGeneralPage),
        typeof(SettingsPagesPage),
        typeof(SettingsPlaybackPage),
        typeof(SettingsMessagesPage),
        typeof(SettingsDataPage),
        typeof(SettingsShortcutsPage),
        typeof(SettingsGamepadPage),
        typeof(SettingsMcpPage),
        typeof(SettingsNetworkPage),
        typeof(SettingsAboutPage),
    ];

    private bool _ready;
    private int _selectedIndex = -1;
    private bool _presetNameDialogBusy;
    private SettingsPreset? _presetNameExcept;

    public SettingsViewModel ViewModel { get; }

    public SettingsPage()
    {
        // 与各二级页同一条口径：设置页从不自己 new 一套账，取 App 持有的共享单例
        var app = Application.Current as App;
        ViewModel = app?.ViewModel ?? new SettingsViewModel(new ConfigService());

        InitializeComponent();
        ToolTipService.SetToolTip(PresetButton, Strings.Get("Settings_PresetToolTip"));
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

    // ==== 右上角「预设」====

    /// <summary>
    /// 预设菜单只负责选档：每次展开现搭一份，当前档带圆点。
    /// 内置的默认 / 游戏在前，自建配置在后，中间用一条分隔线隔开；没有自建配置时不画那条线。
    /// </summary>
    private void OnPresetMenuOpening(object? sender, object e)
    {
        if (sender is not MenuFlyout flyout)
        {
            return;
        }

        flyout.Items.Clear();

        bool separated = false;
        foreach (SettingsPreset preset in ViewModel.Presets)
        {
            if (!separated && !preset.IsBuiltIn)
            {
                flyout.Items.Add(new MenuFlyoutSeparator());
                separated = true;
            }

            var item = new RadioMenuFlyoutItem
            {
                Text = preset.DisplayName,
                Tag = preset.Id,
                GroupName = "SettingsPresets",
                IsChecked = string.Equals(preset.Id, ViewModel.ActivePresetId, StringComparison.Ordinal),
            };
            item.Click += OnPresetPicked;
            flyout.Items.Add(item);
        }
    }

    /// <summary>「…」那颗：只装当前自定义配置的重命名与删除；内置档下整颗按钮是灰的。</summary>
    private void OnPresetActionsOpening(object? sender, object e)
    {
        if (sender is not MenuFlyout flyout)
        {
            return;
        }

        flyout.Items.Clear();

        var rename = new MenuFlyoutItem
        {
            Text = Strings.Get("Settings_PresetRename"),
            Icon = new FontIcon { Glyph = "\uE70F" },
        };
        rename.Click += OnPresetRename;
        flyout.Items.Add(rename);

        var delete = new MenuFlyoutItem
        {
            Text = Strings.Get("Settings_PresetDelete"),
            Icon = new FontIcon { Glyph = "\uE74D" },
        };
        delete.Click += OnPresetDelete;
        flyout.Items.Add(delete);
    }

    private async void OnPresetPicked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioMenuFlyoutItem { Tag: string presetId })
        {
            await ViewModel.ApplyPresetAsync(presetId);
        }
    }

    private async void OnPresetAdd(object sender, RoutedEventArgs e)
    {
        string? name = await AskPresetNameAsync(
            Strings.Get("Settings_PresetAddTitle"),
            ViewModel.SuggestCustomPresetName(),
            null);

        if (name is not null)
        {
            await ViewModel.AddPresetAsync(name);
        }
    }

    private async void OnPresetRename(object sender, RoutedEventArgs e)
    {
        if (ViewModel.FindPreset(ViewModel.ActivePresetId) is not { IsBuiltIn: false } active)
        {
            return;
        }

        string? name = await AskPresetNameAsync(
            Strings.Get("Settings_PresetRenameTitle"),
            active.Name,
            active);

        if (name is not null)
        {
            await ViewModel.RenameActivePresetAsync(name);
        }
    }

    private async void OnPresetDelete(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.ActivePresetIsCustom)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            Title = Strings.Get("Settings_PresetDeleteTitle"),
            Content = Strings.Get("Settings_PresetDeleteContent"),
            PrimaryButtonText = Strings.Get("Settings_PresetDeleteAction"),
            CloseButtonText = Strings.Get("Settings_PresetCancel"),
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = App.GetPopupTheme(),
            XamlRoot = XamlRoot,
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await ViewModel.DeleteActivePresetAsync();
        }
    }

    /// <summary>新建与重命名共用一个命名框；返回 null＝取消。</summary>
    private async Task<string?> AskPresetNameAsync(string title, string initial, SettingsPreset? except)
    {
        if (_presetNameDialogBusy)
        {
            return null;
        }

        _presetNameDialogBusy = true;
        try
        {
            _presetNameExcept = except;
            PresetNameBox.Text = initial;
            PresetNameError.Visibility = Visibility.Collapsed;
            PresetNameDialog.Title = title;
            PresetNameDialog.XamlRoot = XamlRoot;
            // 对话框不跟主窗运行期主题翻：显示前刷一次（与设置页那几处同一口径）
            PresetNameDialog.RequestedTheme = App.GetPopupTheme();

            return await PresetNameDialog.ShowAsync() == ContentDialogResult.Primary
                ? PresetNameBox.Text.Trim()
                : null;
        }
        finally
        {
            _presetNameDialogBusy = false;
            _presetNameExcept = null;
        }
    }

    private void OnPresetNameDialogPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        string name = PresetNameBox.Text.Trim();
        if (name.Length == 0 || ViewModel.HasPresetName(name, _presetNameExcept))
        {
            args.Cancel = true;
            PresetNameError.Visibility = Visibility.Visible;
        }
    }

    private void OnPresetNameBoxChanged(object sender, TextChangedEventArgs e) =>
        PresetNameError.Visibility = Visibility.Collapsed;

    /// <summary>弹层挂在独立顶层、不跟着主窗根元素的运行期主题翻，开一次补一次（算法在 App.ApplyFlyoutTheme）。</summary>
    private void ThemeRefresh_Opened(object sender, object e) => App.ApplyFlyoutTheme(sender, e);
}
