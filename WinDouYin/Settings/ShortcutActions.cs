namespace WinDouYin;

/// <summary>
/// 快捷键表里的一条动作。<c>Tag</c> 落进 settings.json，<c>TitleKey</c> 指 resw，
/// <c>Glyph</c> 是设置卡那枚图标（一律取本仓底栏/左栏已经在用的字形，不另猜码位）。
/// 与 <see cref="PlaylistEdgeMode"/> / <see cref="AppTheme"/> 同一套写法。
/// </summary>
/// <param name="IsFixed">官网那枚 input 是不是 disabled：钉死的键只摆出来，不给改。</param>
/// <param name="IsGlobal">是不是系统级热键：收组合键、向系统注册，程序不在前台也生效。</param>
public sealed record ShortcutAction(string Tag, string TitleKey, string DefaultKey, string Glyph, bool IsFixed = false, bool IsGlobal = false);

/// <summary>一组动作：组名走 resw，Tag 供按名字取组，行序即屏上顺序。</summary>
public sealed record ShortcutGroup(string Tag, string TitleKey, IReadOnlyList<ShortcutAction> Actions);

/// <summary>组合键修饰键的当前状态（系统热键按全等匹配，多按/少按一枚都不算）。</summary>
[Flags]
public enum ShortcutModifiers
{
    None = 0,
    Control = 1,
    Alt = 2,
    Shift = 4,
    Windows = 8,
}

/// <summary>
/// 抖音网页版推荐页「更多 → 快捷键列表」那张表的照抄件（2026-11-07 从 DOM 取回，键位读的是每行
/// <c>input</c> 的 value，可改/钉死读的是 <c>disabled</c>）：前三组共 20 条，前 16 条官网可改键（单字符），
/// 后 4 条官网钉死。组序、行序、文案、默认键一律按官网原值，不自己发明。
/// <para>
/// 第四组「全局」是本仓自加的系统级热键（官网没有窗口层概念）：最小化/还原主窗口、播放/暂停、上一条、下一条，
/// 由主窗向系统注册，程序不在前台也生效。这一组收「Ctrl/Alt/Win + 键」的组合串，同样可改键。
/// </para>
/// <para>
/// 官网那四枚钉死的键在 DOM 里就是整串显示文本（<c>Shift +/Shift -</c>、<c>↑↓</c>、<c>← →</c>、<c>空格</c>），
/// 这里原样存成 <see cref="ShortcutAction.DefaultKey"/>，不做拆解。
/// </para>
/// </summary>
public static class ShortcutActions
{
    public const string GlobalGroupTag = "global";

    /// <summary>组序与行序照官网在前：互动类 8 条、功能类 1 条、播放类 11 条，最后是本仓自加的系统热键 4 条。</summary>
    public static readonly IReadOnlyList<ShortcutGroup> Groups =
    [
        new("interaction", "Settings_ShortcutInteractionGroup/Text",
        [
            new("like", "Settings_ShortcutLike/Text", "Z", "\uEB51"),
            new("collect", "Settings_ShortcutCollect/Text", "C", "\uE734"),
            new("follow", "Settings_ShortcutFollow/Text", "G", "\uE8FA"),
            new("author", "Settings_ShortcutAuthor/Text", "F", "\uE8D4"),
            new("comment", "Settings_ShortcutComment/Text", "X", "\uE8BD"),
            new("copy-share", "Settings_ShortcutCopyShare/Text", "V", "\uE8C8"),
            new("recommend-friend", "Settings_ShortcutRecommendFriend/Text", "P", "\uE72D"),
            new("not-interested", "Settings_ShortcutNotInterested/Text", "R", "\uE711"),
        ]),
        new("function", "Settings_ShortcutFunctionGroup/Text",
        [
            new("related", "Settings_ShortcutRelated/Text", "N", "\uE8FD"),
        ]),
        new("playback", "Settings_ShortcutPlaybackGroup/Text",
        [
            new("danmaku", "Settings_ShortcutDanmaku/Text", "B", "\uE8F2"),
            new("clear-screen", "Settings_ShortcutClearScreen/Text", "J", "\uE890"),
            new("auto-play", "Settings_ShortcutAutoPlay/Text", "K", "\uE76C"),
            new("page-fullscreen", "Settings_ShortcutPageFullscreen/Text", "Y", "\uEF20"),
            new("fullscreen", "Settings_ShortcutFullscreen/Text", "H", "\uE740"),
            new("watch-later", "Settings_ShortcutWatchLater/Text", "L", "\uF0B5"),
            new("mini-player", "Settings_ShortcutMiniPlayer/Text", "U", "\uE78B"),
            new("volume", "Settings_ShortcutVolume/Text", "Shift +/Shift -", "\uE767", IsFixed: true),
            new("page-switch", "Settings_ShortcutPageSwitch/Text", "↑↓", "\uE76B", IsFixed: true),
            new("seek", "Settings_ShortcutSeek/Text", "← →", "\uE768", IsFixed: true),
            new("pause", "Settings_ShortcutPause/Text", "空格", "\uE769", IsFixed: true),
        ]),
        // 系统级热键：默认组合取 Ctrl+Alt+字母 / PageUp、PageDown，避开浏览器、输入法和显卡驱动
        // 常占的 Ctrl+Alt+方向键。这几枚由主窗注册，程序不在前台也收得到。
        new(GlobalGroupTag, "Settings_ShortcutGlobalGroup/Text",
        [
            new("global-toggle-window", "Settings_ShortcutToggleWindow/Text", "Ctrl + Alt + W", "\uE944", IsGlobal: true),
            new("global-play-pause", "Settings_ShortcutGlobalPlayPause/Text", "Ctrl + Alt + P", "\uE769", IsGlobal: true),
            new("global-prev", "Settings_ShortcutGlobalPrev/Text", "Ctrl + Alt + PageUp", "\uE892", IsGlobal: true),
            new("global-next", "Settings_ShortcutGlobalNext/Text", "Ctrl + Alt + PageDown", "\uE893", IsGlobal: true),
        ]),
    ];

    public static IEnumerable<ShortcutAction> All => Groups.SelectMany(group => group.Actions);

    /// <summary>系统热键那 4 条（主窗注册、设置页单独一组）。</summary>
    public static IReadOnlyList<ShortcutAction> GlobalActions =>
        FindGroup(GlobalGroupTag)?.Actions ?? [];

    /// <summary>认不出来的 Tag（手改的 json、以后删掉的动作）回 null，由调用方收敛成默认键。</summary>
    public static ShortcutAction? Find(string? tag) =>
        All.FirstOrDefault(action => action.Tag == tag);

    public static ShortcutGroup? FindGroup(string? tag) =>
        Groups.FirstOrDefault(group => group.Tag == tag);

    /// <summary>
    /// 可改键那 16 条收什么值：官网那枚 input 是 <c>maxlength=1</c>，屏上显示成大写字母。
    /// 这里放宽到数字（同一个单字符口径），其余一律不收——方向键/空格那几枚官网本来就钉死。
    /// </summary>
    public static bool IsBindableKey(string? key) =>
        key is { Length: 1 } && (key[0] is >= 'A' and <= 'Z' or >= '0' and <= '9');

    /// <summary>按动作那一档收值：页面动作收单字符，系统热键收带命令修饰键的组合串。</summary>
    public static bool IsBindableKeyFor(ShortcutAction action, string? key) =>
        action.IsGlobal ? IsBindableCombo(key) : IsBindableKey(key);

    /// <summary>
    /// 系统热键的组合串：必须是本表写出来的那个规范形（<c>Ctrl + Alt + W</c>），
    /// 且至少带 Ctrl/Alt/Win 之一——不带修饰键的全局热键会把用户在任何程序里打的字抢走。
    /// </summary>
    public static bool IsBindableCombo(string? combo) =>
        TryParseCombo(combo, out ShortcutModifiers modifiers, out Windows.System.VirtualKey key)
        && KeyNameOf(key) is { } name
        && ComboNameOf(modifiers, name) == combo;

    /// <summary>
    /// Ctrl/Alt/Shift/Win 此刻各自按着没有。设置页捕获键、视频页路由字母键与主窗全局热键共用这一份，
    /// 判断"带不带命令修饰键"的口径不许分家。
    /// </summary>
    public static ShortcutModifiers ModifierState()
    {
        ShortcutModifiers state = ShortcutModifiers.None;

        if (IsDown(Windows.System.VirtualKey.Control))
        {
            state |= ShortcutModifiers.Control;
        }

        if (IsDown(Windows.System.VirtualKey.Menu))
        {
            state |= ShortcutModifiers.Alt;
        }

        if (IsDown(Windows.System.VirtualKey.Shift))
        {
            state |= ShortcutModifiers.Shift;
        }

        if (IsDown(Windows.System.VirtualKey.LeftWindows)
            || IsDown(Windows.System.VirtualKey.RightWindows))
        {
            state |= ShortcutModifiers.Windows;
        }

        return state;
    }

    /// <summary>
    /// Ctrl/Alt/Win 按着没有（Shift 不算：官网那几枚音量键本身就带 Shift）。
    /// 设置页捕获页面动作时拒收这类组合，视频页路由字母键时也整段放走
    /// ——不然 Ctrl+C 会被当成「收藏」、Ctrl+V 当成「复制分享口令」。
    /// </summary>
    public static bool HasCommandModifier() =>
        (ModifierState() & (ShortcutModifiers.Control | ShortcutModifiers.Alt | ShortcutModifiers.Windows)) != 0;

    private static bool IsDown(Windows.System.VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(key)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    /// <summary>
    /// <see cref="Windows.System.VirtualKey"/> → 屏上那枚键名。字母/数字段与 ASCII 同码
    /// （A–Z 是 65–90、0–9 是 48–57），照官网显示成大写；小键盘数字也归成同一个字符。
    /// 系统热键要用的逗号、方向键与 PageUp/PageDown 一并给出；其余（功能键、修饰键…）回 null。
    /// 设置页捕获、视频页路由与热键注册共用这一份，几处口径不许分家。
    /// </summary>
    public static string? KeyNameOf(Windows.System.VirtualKey key) => key switch
    {
        >= Windows.System.VirtualKey.A and <= Windows.System.VirtualKey.Z => ((char)key).ToString(),
        >= Windows.System.VirtualKey.Number0 and <= Windows.System.VirtualKey.Number9 => ((char)key).ToString(),
        >= Windows.System.VirtualKey.NumberPad0 and <= Windows.System.VirtualKey.NumberPad9 =>
            ((char)('0' + ((int)key - (int)Windows.System.VirtualKey.NumberPad0))).ToString(),
        Windows.System.VirtualKey.Left => "←",
        Windows.System.VirtualKey.Right => "→",
        Windows.System.VirtualKey.Up => "↑",
        Windows.System.VirtualKey.Down => "↓",
        Windows.System.VirtualKey.PageUp => "PageUp",
        Windows.System.VirtualKey.PageDown => "PageDown",
        Windows.System.VirtualKey.Space => "空格",
        // VK_OEM_COMMA：WinRT 的 VirtualKey 里没有名字，Ctrl+, 只能按码位认
        (Windows.System.VirtualKey)188 => ",",
        _ => null,
    };

    /// <summary>键名反查虚拟键（<see cref="KeyNameOf"/> 的逆）：注册热键时把组合串拆回 Win32 那一对。</summary>
    public static bool TryKeyOfName(string? name, out Windows.System.VirtualKey key)
    {
        switch (name)
        {
            case "←": key = Windows.System.VirtualKey.Left; return true;
            case "→": key = Windows.System.VirtualKey.Right; return true;
            case "↑": key = Windows.System.VirtualKey.Up; return true;
            case "↓": key = Windows.System.VirtualKey.Down; return true;
            case "PageUp": key = Windows.System.VirtualKey.PageUp; return true;
            case "PageDown": key = Windows.System.VirtualKey.PageDown; return true;
            case "空格": key = Windows.System.VirtualKey.Space; return true;
            case ",": key = (Windows.System.VirtualKey)188; return true;
            case { Length: 1 } single when single[0] is >= 'A' and <= 'Z' or >= '0' and <= '9':
                key = (Windows.System.VirtualKey)single[0];
                return true;
            default:
                key = Windows.System.VirtualKey.None;
                return false;
        }
    }

    /// <summary>修饰键状态 + 键名 → 屏上组合串（如 <c>Ctrl + 1</c>、<c>Alt + ←</c>），顺序固定 Ctrl/Alt/Shift/Win。</summary>
    public static string ComboNameOf(ShortcutModifiers modifiers, string keyName)
    {
        var parts = new List<string>(4);

        if ((modifiers & ShortcutModifiers.Control) != 0)
        {
            parts.Add("Ctrl");
        }

        if ((modifiers & ShortcutModifiers.Alt) != 0)
        {
            parts.Add("Alt");
        }

        if ((modifiers & ShortcutModifiers.Shift) != 0)
        {
            parts.Add("Shift");
        }

        if ((modifiers & ShortcutModifiers.Windows) != 0)
        {
            parts.Add("Win");
        }

        parts.Add(keyName);
        return string.Join(" + ", parts);
    }

    /// <summary>组合串 → 修饰键 + 虚拟键；至少要有一枚 Ctrl/Alt/Win，修饰键不许重复。</summary>
    public static bool TryParseCombo(
        string? combo,
        out ShortcutModifiers modifiers,
        out Windows.System.VirtualKey key)
    {
        modifiers = ShortcutModifiers.None;
        key = Windows.System.VirtualKey.None;

        if (string.IsNullOrWhiteSpace(combo))
        {
            return false;
        }

        string[] parts = combo.Split(" + ");
        if (parts.Length < 2 || !TryKeyOfName(parts[^1], out key))
        {
            return false;
        }

        for (int i = 0; i < parts.Length - 1; i++)
        {
            ShortcutModifiers bit = parts[i] switch
            {
                "Ctrl" => ShortcutModifiers.Control,
                "Alt" => ShortcutModifiers.Alt,
                "Shift" => ShortcutModifiers.Shift,
                "Win" => ShortcutModifiers.Windows,
                _ => ShortcutModifiers.None,
            };

            if (bit == ShortcutModifiers.None || (modifiers & bit) != 0)
            {
                return false;
            }

            modifiers |= bit;
        }

        return (modifiers & (ShortcutModifiers.Control | ShortcutModifiers.Alt | ShortcutModifiers.Windows)) != 0;
    }
}