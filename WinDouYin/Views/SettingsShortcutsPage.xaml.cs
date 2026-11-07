using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using WinDouYin.Service;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 设置二级页：快捷键。前三组照抄抖音网页版推荐页「更多 → 快捷键列表」，
/// 末尾一组是本程序的系统级热键（见 <see cref="ShortcutActions"/>）。
/// 页名与页签由 <see cref="SettingsPage"/> 外壳负责，页面实例由 Frame 按 <c>NavigationCacheMode="Required"</c> 缓存。
/// <para>
/// 改键是一条两拍的路：点一下键帽进捕获态，再按下的那枚字母/数字（系统热键是 Ctrl/Alt + 键的组合）
/// 就是新键；收不收由设置账判（撞键/被系统占用都退回并挂警告），落盘走外层那套 500ms 防抖。
/// </para>
/// </summary>
public sealed partial class SettingsShortcutsPage : Page, ISettingsLocateTarget
{
    private ShortcutBindingViewModel? _capturing;

    public SettingsViewModel ViewModel { get; }

    public SettingsShortcutsPage()
    {
        // 与设置外壳共用 App 持有的那一份 ViewModel
        var app = Application.Current as App;
        ViewModel = app?.ViewModel ?? new SettingsViewModel(new ConfigService());
        InitializeComponent();
        DataContext = this;

#if HAS_UNO
        // Skia 档没有系统级热键（Win32 RegisterHotKey），整组收起来比摆一排按不动的键诚实
        GlobalSection.Visibility = Visibility.Collapsed;
#endif

        // Preview 一路从根往焦点元素走，本页先拿到按键：捕获态下要抢在页面/系统之前把这枚键吃掉。
        AddHandler(PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown), true);

        // 点页上任何地方都退出捕获态（点键帽那一下在 Click 里重新进）：
        // 免得捕着捕着随手按一下就把键改了。
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);

        // 页面是 Frame 缓存的（Required）：离开就退掉捕获态，回来重新点
        Unloaded += (_, _) => CancelCapture();
    }

    /// <summary>顶栏搜索框在设置页里命中这一条时来这儿找回那颗控件（键见 <see cref="SettingsSearchIndex"/>）。</summary>
    FrameworkElement? ISettingsLocateTarget.FindLocateTarget(string key) => key switch
    {
        "shortcut-interaction" => InteractionRows,
        "shortcut-function" => FunctionRows,
        "shortcut-playback" => PlaybackRows,
        "shortcut-global" => GlobalRows,
        "shortcut-reset" => ResetButton,
        _ => null,
    };

    private void OnKeyCapClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ShortcutBindingViewModel row })
        {
            return;
        }

        CancelCapture();
        row.IsCapturing = true;
        _capturing = row;
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_capturing is not { } row)
        {
            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            CancelCapture();
            e.Handled = true;
            return;
        }

        // 系统热键那一档收组合键：Ctrl/Alt/Win 至少按着一枚，主键得是能命名的那几枚。
        // 只按了修饰键（名字为 null）不算，继续等主键。
        if (row.Definition.IsGlobal)
        {
            if (!ShortcutActions.HasCommandModifier()
                || ShortcutActions.KeyNameOf(e.Key) is not { } comboKey)
            {
                return;
            }

            e.Handled = true;
            _capturing = null;
            row.Capture(ShortcutActions.ComboNameOf(ShortcutActions.ModifierState(), comboKey));
            return;
        }

        // 页面动作只收单个字符（官网那枚 input 就是 maxlength=1）：带 Ctrl/Alt/Win 的组合原样放走
        if (ShortcutActions.HasCommandModifier())
        {
            return;
        }

        // KeyNameOf 现在也给方向键/空格/PageUp 这类名字（系统热键用），
        // 页面动作仍只收官网那种单字符——别让捕获态把空格键收成一条改键
        if (ShortcutActions.KeyNameOf(e.Key) is not { } key
            || !ShortcutActions.IsBindableKey(key))
        {
            return;
        }

        e.Handled = true;
        _capturing = null;
        row.Capture(key);
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e) => CancelCapture();

    private void CancelCapture()
    {
        if (_capturing is { } row)
        {
            row.IsCapturing = false;
            _capturing = null;
        }
    }

    private async void OnResetClick(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            // 代码取带点资源名要把点换成斜杠（MRT 口径）
            Title = Strings.Get("Settings_ShortcutResetConfirm/Title"),
            Content = Strings.Get("Settings_ShortcutResetConfirm/Content"),
            PrimaryButtonText = Strings.Get("Settings_ShortcutResetConfirm/PrimaryButtonText"),
            CloseButtonText = Strings.Get("Settings_ShortcutResetConfirm/CloseButtonText"),
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = App.GetPopupTheme(),
            XamlRoot = XamlRoot,
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            ViewModel.AppSettingsVM.ResetShortcutKeys();
        }
    }
}