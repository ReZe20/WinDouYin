using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;

namespace WinDouYin.ViewModels;


/// <summary>
/// 控制器设置页上的一行＝一条手柄动作加它当前那一枚键。形状照 <see cref="ShortcutBindingViewModel"/>：
/// 叶子自己不改账，捕获到的那一枚柄键经回调交给 <see cref="AppSettingsViewModel"/> 判（撞键就退回），
/// 落盘与「恢复默认」都由那头统一做。
/// </summary>
public sealed partial class GamepadBindingViewModel : ObservableObject
{
    private readonly Action<GamepadBindingViewModel, GamepadButton> _onCaptured;

    public GamepadBindingViewModel(GamepadAction action, Action<GamepadBindingViewModel, GamepadButton> onCaptured)
    {
        Definition = action;
        _onCaptured = onCaptured;
        Button = action.DefaultButton;
    }

    public GamepadAction Definition { get; }

    /// <summary>行标题：每次取值都按当前显示语言从 resw 解析。</summary>
    public string Title => Strings.Get(Definition.TitleKey);

    public string Glyph => Definition.Glyph;

    /// <summary>当前那一枚柄键。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ButtonCaption), nameof(ButtonAccessibleName))]
    public partial GamepadButton Button { get; set; }

    /// <summary>捕获态：点一下键帽进这一档，帽上文案换成「按手柄键」，下一发柄键就是新键。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ButtonCaption), nameof(ButtonAccessibleName))]
    public partial bool IsCapturing { get; set; }

    public string ButtonCaption => IsCapturing
        ? Strings.Get("Settings_GamepadPressButton/Text")
        : GamepadActions.CaptionOf(Button);

    /// <summary>读屏念的名字：光一个「A，按钮」听不出它管哪条动作，把行标题一起带上。</summary>
    public string ButtonAccessibleName =>
        string.Format(Strings.Get("Settings_GamepadButtonName_Format"), Title, ButtonCaption);

    /// <summary>撞键时占着这一枚的那条动作名（空串＝没撞）。由设置账写，叶子自己不算。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConflictVisibility), nameof(ConflictToolTip))]
    public partial string ConflictOwner { get; set; } = string.Empty;

    public Visibility ConflictVisibility =>
        ConflictOwner.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string ConflictToolTip => ConflictOwner.Length > 0
        ? string.Format(Strings.Get("Settings_GamepadConflict_Format"), ConflictOwner)
        : string.Empty;

    /// <summary>页面把捕获到的柄键交进来：收不收由设置账判，叶子不自己落值。</summary>
    public void Capture(GamepadButton button) => _onCaptured(this, button);

    /// <summary>整盘回写（装载、恢复默认）：不走回调，免得把盘上的值又当成一次用户改动。</summary>
    public void Apply(GamepadButton button)
    {
        Button = button;
        IsCapturing = false;
        ConflictOwner = string.Empty;
    }
}
