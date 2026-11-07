using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;

namespace WinDouYin.ViewModels;

/// <summary>
/// 快捷键表上的一行＝一条动作加它当前那枚键。形状照 <see cref="PrefetchItemViewModel"/>：
/// 叶子自己不改账，捕获到的键经回调交给 <see cref="AppSettingsViewModel"/> 判（撞键就退回），
/// 落盘与「恢复默认」都由那头统一做。
/// </summary>
public sealed partial class ShortcutBindingViewModel : ObservableObject
{
    private readonly Action<ShortcutBindingViewModel, string> _onCaptured;

    public ShortcutBindingViewModel(ShortcutAction action, Action<ShortcutBindingViewModel, string> onCaptured)
    {
        Definition = action;
        _onCaptured = onCaptured;
        Key = action.DefaultKey;
    }

    public ShortcutAction Definition { get; }

    /// <summary>行标题：每次取值都按当前显示语言从 resw 解析（与官网那行文案一字不差）。</summary>
    public string Title => Strings.Get(Definition.TitleKey);

    public string Glyph => Definition.Glyph;

    /// <summary>官网钉死的那四枚只摆出来不给改，键帽走系统禁用态（不手写透明度）。</summary>
    public bool IsEditable => !Definition.IsFixed;

    /// <summary>当前键。可改键是单个大写字母/数字，钉死键是官网那串显示文本。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeyCaption), nameof(KeyAccessibleName))]
    public partial string Key { get; set; }

    /// <summary>捕获态：点一下键帽进这一档，帽上文案换成「按下按键」，下一发按键就是新键。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeyCaption), nameof(KeyAccessibleName))]
    public partial bool IsCapturing { get; set; }

    public string KeyCaption => IsCapturing
        ? Strings.Get(Definition.IsGlobal ? "Settings_ShortcutPressCombo/Text" : "Settings_ShortcutPressKey/Text")
        : Key;

    /// <summary>
    /// 读屏念的名字：光一个「Z，按钮」听不出它管哪条动作，把行标题一起带上
    /// （捕获态跟着变成「赞/取消赞：按下按键」）。
    /// </summary>
    public string KeyAccessibleName =>
        string.Format(Strings.Get("Settings_ShortcutKeyName_Format"), Title, KeyCaption);

    /// <summary>撞键时占着这枚键的那条动作名（空串＝没撞）。由设置账写，叶子自己不算。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConflictVisibility), nameof(ConflictToolTip))]
    public partial string ConflictOwner { get; set; } = string.Empty;

    /// <summary>
    /// 系统热键注册失败的原因（空串＝没失败）。与 <see cref="ConflictOwner"/> 分开：
    /// 后者是"被表里的另一条动作占着"，这里是"被操作系统里的别的程序占着"。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConflictVisibility), nameof(ConflictToolTip))]
    public partial string ConflictNote { get; set; } = string.Empty;

    public Visibility ConflictVisibility =>
        ConflictOwner.Length > 0 || ConflictNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string ConflictToolTip => ConflictOwner.Length > 0
        ? string.Format(Strings.Get("Settings_ShortcutConflict_Format"), ConflictOwner)
        : ConflictNote;

    /// <summary>页面把捕获到的键交进来：收不收由设置账判，叶子不自己落值。</summary>
    public void Capture(string key) => _onCaptured(this, key);

    /// <summary>整盘回写（装载、恢复默认）：不走回调，免得把盘上的值又当成一次用户改动。</summary>
    public void Apply(string key)
    {
        Key = key;
        IsCapturing = false;
        ConflictOwner = string.Empty;
        ConflictNote = string.Empty;
    }
}