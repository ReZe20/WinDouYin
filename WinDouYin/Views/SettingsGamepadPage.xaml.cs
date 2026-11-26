using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using WinDouYin.Service;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 设置二级页：控制器（Xbox 手柄）。表见 <see cref="GamepadActions"/>，三组 12 条。
/// 页名与页签由 <see cref="SettingsPage"/> 外壳负责，页面实例由 Frame 按 <c>NavigationCacheMode="Required"</c> 缓存。
/// <para>
/// 改键是一条两拍的路：点一下键帽进捕获态，再按下的那枚手柄键（A/B/十字/右摇杆…）就是新键；
/// 收不收由设置账判（撞键退回并挂警告），落盘走外层那套 500ms 防抖。
/// 捕获听的是 <see cref="GamepadInput.ButtonPressed"/>（只认按下那一帧），与动作映射无关——
/// 所以先把两条动作换成一枚新键、再挪另一条，中间不会互相顶掉。
/// </para>
/// </summary>
public sealed partial class SettingsGamepadPage : Page, ISettingsLocateTarget
{
    private GamepadBindingViewModel? _capturing;

    public SettingsViewModel ViewModel { get; }

    public SettingsGamepadPage()
    {
        // 与设置外壳共用 App 持有的那一份 ViewModel
        var app = Application.Current as App;
        ViewModel = app?.ViewModel ?? new SettingsViewModel(new ConfigService());
        InitializeComponent();
        DataContext = this;

        // 捕获靠手柄自己报「哪一枚被按下」；页面被 Frame 缓存，离开就退掉捕获态
        GamepadInput.ButtonPressed += OnGamepadButtonPressed;
        Unloaded += (_, _) => CancelCapture();

        // 点页上任何地方都退出捕获态（点键帽那一下在 Click 里重新进）
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
    }

    /// <summary>顶栏搜索框在设置页里命中这一条时来这儿找回那一组行（键见 <see cref="SettingsSearchIndex"/>）。</summary>
    FrameworkElement? ISettingsLocateTarget.FindLocateTarget(string key) => key switch
    {
        "gamepad-navigate" => NavigateRows,
        "gamepad-interact" => InteractRows,
        "gamepad-player" => PlayerRows,
        _ => null,
    };

    private void OnKeyCapClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: GamepadBindingViewModel row })
        {
            return;
        }

        CancelCapture();
        row.IsCapturing = true;
        _capturing = row;
    }

    /// <summary>
    /// 手柄上某一枚刚被按下：正处在捕获态就把它收进来，其余时候不管。
    /// 事件已经在 UI 线程上（<see cref="GamepadInput"/> 投递过），这里直接改行。
    /// </summary>
    private void OnGamepadButtonPressed(GamepadButton button)
    {
        if (_capturing is not { } row)
        {
            return;
        }

        _capturing = null;
        row.Capture(button);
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
}
