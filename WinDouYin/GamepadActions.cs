namespace WinDouYin;

/// <summary>
/// 手柄上能被绑定的那一枚：按键、肩键、扳机、十字键、右摇杆方向。
/// <para>
/// 名字（<see cref="Enum.ToString"/>）就是落进 settings.json 的值，改名等于改存档格式——别动。
/// 左摇杆方向不在这张表里：它固定当十字键的等效方向用（推摇杆＝按十字），
/// 所以「上一条」绑到 <see cref="DPadUp"/> 时摇杆往上推同样生效，不必再占一行。
/// </para>
/// </summary>
public enum GamepadButton
{
    A,
    B,
    X,
    Y,
    LB,
    RB,
    LT,
    RT,
    View,
    Menu,
    DPadUp,
    DPadDown,
    DPadLeft,
    DPadRight,
    RSUp,
    RSDown,
    RSLeft,
    RSRight,
}

/// <summary>
/// 手柄表里的一条动作。<c>Tag</c> 与快捷键表同源（pause/like/collect/comment/fullscreen/danmaku…），
/// 另有本仓专用的 prev/next/seek-back/seek-fwd/vol-up/vol-down；<c>TitleKey</c> 指 resw，
/// <c>Glyph</c> 取本仓已经在用的字形。与 <see cref="ShortcutAction"/> 同一套写法。
/// </summary>
public sealed record GamepadAction(string Tag, string TitleKey, GamepadButton DefaultButton, string Glyph);

/// <summary>一组手柄动作：组名走 resw，Tag 供按名字取组，行序即屏上顺序。</summary>
public sealed record GamepadGroup(string Tag, string TitleKey, IReadOnlyList<GamepadAction> Actions);

/// <summary>
/// Xbox 手柄的默认映射表（设置页「控制器」那一页就是它的面孔）。
/// <para>
/// 与 <see cref="ShortcutActions"/> 分工相同：这张表只放定义与默认值，
/// 谁真的按下了哪一枚由 <see cref="Service.GamepadInput"/> 读，
/// 动作用什么实现由 <see cref="MainWindow"/> 路由到键盘那条老路。
/// </para>
/// </summary>
public static class GamepadActions
{
    /// <summary>组序与行序：翻条 4 条、互动 4 条、播放 4 条。</summary>
    public static readonly IReadOnlyList<GamepadGroup> Groups =
    [
        new("navigate", "Settings_GamepadNavigateGroup/Text",
        [
            new("prev", "Settings_GamepadPrev/Text", GamepadButton.DPadUp, "\uE74A"),
            new("next", "Settings_GamepadNext/Text", GamepadButton.DPadDown, "\uE74B"),
            new("seek-back", "Settings_GamepadSeekBack/Text", GamepadButton.DPadLeft, "\uE892"),
            new("seek-fwd", "Settings_GamepadSeekFwd/Text", GamepadButton.DPadRight, "\uE893"),
        ]),
        new("interact", "Settings_GamepadInteractGroup/Text",
        [
            new("pause", "Settings_GamepadPause/Text", GamepadButton.A, "\uE769"),
            new("like", "Settings_GamepadLike/Text", GamepadButton.X, "\uEB51"),
            new("collect", "Settings_GamepadCollect/Text", GamepadButton.Y, "\uE734"),
            new("comment", "Settings_GamepadComment/Text", GamepadButton.B, "\uE8BD"),
        ]),
        new("player", "Settings_GamepadPlayerGroup/Text",
        [
            new("vol-up", "Settings_GamepadVolumeUp/Text", GamepadButton.RSUp, "\uE767"),
            new("vol-down", "Settings_GamepadVolumeDown/Text", GamepadButton.RSDown, "\uE767"),
            new("fullscreen", "Settings_GamepadFullscreen/Text", GamepadButton.View, "\uE740"),
            new("danmaku", "Settings_GamepadDanmaku/Text", GamepadButton.Menu, "\uE8F2"),
        ]),
    ];

    public static IEnumerable<GamepadAction> All => Groups.SelectMany(group => group.Actions);

    /// <summary>整份默认映射：动作 Tag → 默认那一枚。没改过键的档照这一份跑。</summary>
    public static IReadOnlyList<(string Tag, GamepadButton Button)> Defaults =>
        All.Select(action => (action.Tag, action.DefaultButton)).ToList();

    /// <summary>认不出来的 Tag（手改的 json、以后删掉的动作）回 null，由调用方收敛成默认。</summary>
    public static GamepadAction? Find(string? tag) =>
        All.FirstOrDefault(action => action.Tag == tag);

    public static GamepadGroup? FindGroup(string? tag) =>
        Groups.FirstOrDefault(group => group.Tag == tag);

    /// <summary>屏上那枚键名：字母键就是字母，十字/摇杆方向给箭头，其余用中文。</summary>
    public static string CaptionOf(GamepadButton button) => button switch
    {
        GamepadButton.DPadUp => "十字 ↑",
        GamepadButton.DPadDown => "十字 ↓",
        GamepadButton.DPadLeft => "十字 ←",
        GamepadButton.DPadRight => "十字 →",
        GamepadButton.RSUp => "右摇杆 ↑",
        GamepadButton.RSDown => "右摇杆 ↓",
        GamepadButton.RSLeft => "右摇杆 ←",
        GamepadButton.RSRight => "右摇杆 →",
        GamepadButton.View => "视图键",
        GamepadButton.Menu => "菜单键",
        _ => button.ToString(),
    };

    /// <summary>存档里那一枚名字认不认得（手改的 json 不该把一行绑成哑键）。</summary>
    public static bool TryParse(string? name, out GamepadButton button)
    {
        button = default;

        return !string.IsNullOrWhiteSpace(name)
            && name[0] is >= 'A' and <= 'Z'
            && Enum.TryParse(name, ignoreCase: false, out button)
            && Enum.IsDefined(button);
    }
}
