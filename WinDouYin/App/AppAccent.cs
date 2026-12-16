using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace WinDouYin;

/// <summary>
/// 主题色（强调色）的取值口径：落盘只存 <c>#AARRGGBB</c> 这串文本，认不出来就回「跟随系统」。
/// 调色板那一头给的是 <see cref="Color"/>，两头互转都在这儿，别在设置页里另开一份。
/// </summary>
public static class AppAccents
{
    /// <summary>「跟随系统」档的 Tag：不装覆盖，强调色仍由 Windows 出（用户自己的强调色）。</summary>
    public const string FollowSystemTag = "Default";

    /// <summary>自选档的起点色（Windows 蓝）：用户第一次拖调色板就停在这一格。</summary>
    public static Color DefaultColor => Color.FromArgb(0xFF, 0x00, 0x78, 0xD4);

    /// <summary><c>#AARRGGBB</c> / <c>#RRGGBB</c> → <see cref="Color"/>；「跟随系统」或脏值回 null。</summary>
    public static Color? Parse(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return null;
        }

        string text = hex.Trim();
        if (text.StartsWith('#'))
        {
            text = text[1..];
        }

        if (text.Length == 8
            && uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint argb))
        {
            return Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        }

        if (text.Length == 6
            && uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
        {
            return Color.FromArgb(0xFF, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        }

        return null;
    }

    /// <summary>写回 json 用；不透明度在上屏那一支里没意义，落盘恒补成 FF。</summary>
    public static string ToHex(Color color) => $"#FF{color.R:X2}{color.G:X2}{color.B:X2}";

    /// <summary>
    /// 现在系统真正在用的强调色（「跟随系统」档卡面那枚色块用）。
    /// 先问系统本身——自己的覆盖字典装着时资源树里读到的是自选色，不能拿它当系统色；
    /// 系统这枚读不到（Uno 档）再退到资源树，最后回默认蓝。
    /// </summary>
    public static Color SystemAccentOrDefault()
    {
#if !HAS_UNO
        try
        {
            var settings = new Windows.UI.ViewManagement.UISettings();
            return settings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent);
        }
        catch (Exception)
        {
            // 拿不到系统强调色：走下面的兜底
        }
#endif

        try
        {
            ResourceDictionary? resources = Application.Current?.Resources;
            if (resources is not null
                && resources.ContainsKey("SystemAccentColor")
                && resources["SystemAccentColor"] is Color accent)
            {
                return accent;
            }
        }
        catch (Exception)
        {
            // 资源树还没就绪：当没有这一枚，别让设置页在装载时炸掉
        }

        return DefaultColor;
    }
}

/// <summary>
/// 把自选强调色装进应用资源：
/// <c>generic.xaml</c> 里 <c>AccentFillColorDefaultBrush</c> 一族都是
/// <c>{ThemeResource SystemAccentColorLight2}</c> / <c>{ThemeResource SystemAccentColorDark1}</c> 算出来的，
/// 所以这里只覆盖 <c>SystemAccentColor</c> 与它的 Light1..3 / Dark1..3，再补几枚直接被模板引用的画刷键，
/// 深浅两档各给一份（与框架同一口径：深色档取亮一档、浅色档取暗一档）。
/// 框架自带的那几枚是 StaticResource 别名（AccentButtonBackground → AccentFillColorDefaultBrush），
/// 它们指向的画刷对象颜色本身是 ThemeResource，换色后会跟着走。
/// </summary>
public static class AppAccent
{
#if HAS_UNO
    /// <summary>Skia 档没有这套系统强调色资源，设置页那张卡在那一档也收起了：这里什么都不做。</summary>
    public static void Apply(string? tag)
    {
    }
#else
    /// <summary>拖动调色板时 <c>ColorChanged</c> 每一帧都抬，资源重装按这个间隔合并一次。</summary>
    private static readonly TimeSpan CoalesceDelay = TimeSpan.FromMilliseconds(120);

    private static ResourceDictionary? _override;
    private static string? _appliedTag;

    private static Microsoft.UI.Dispatching.DispatcherQueueTimer? _timer;
    private static string _pending = AppAccents.FollowSystemTag;

    /// <summary>
    /// 按 tag 应用强调色（<see cref="AppAccents.FollowSystemTag"/>＝撤掉覆盖）。
    /// 窗口还没建（启动装载那一拍）就直接落，第一帧就是用户选的色；
    /// 运行期走 120ms 合并，拖着调色板不会每帧重装一遍资源。
    /// </summary>
    public static void Apply(string? tag)
    {
        _pending = string.IsNullOrWhiteSpace(tag) ? AppAccents.FollowSystemTag : tag;

        if (ShellContent() is null)
        {
            Flush();
            return;
        }

        EnsureTimer();
        _timer?.Stop();
        _timer?.Start();
    }

    private static FrameworkElement? ShellContent() =>
        App.Shell?.Content as FrameworkElement;

    private static void EnsureTimer()
    {
        if (_timer is not null)
        {
            return;
        }

        Microsoft.UI.Dispatching.DispatcherQueue? queue = App.Shell?.DispatcherQueue;
        if (queue is null)
        {
            return;
        }

        _timer = queue.CreateTimer();
        _timer.Interval = CoalesceDelay;
        _timer.IsRepeating = false;
        _timer.Tick += (_, _) =>
        {
            _timer?.Stop();
            Flush();
        };
    }

    /// <summary>真正装/撤覆盖字典并让整棵树重认一次资源。</summary>
    private static void Flush()
    {
        Color? accent = AppAccents.Parse(_pending);

        // 同一档、且资源本来就是那一档（覆盖字典该在的还在、该撤的已撤）：不必再动一遍
        if (string.Equals(_appliedTag, _pending, StringComparison.Ordinal)
            && (accent is not null) == (_override is not null))
        {
            return;
        }

        if (Application.Current is not { } app)
        {
            return;
        }

        ResourceDictionary merged = app.Resources;

        if (_override is not null)
        {
            merged.MergedDictionaries.Remove(_override);
            _override = null;
        }

        if (accent is { } accentColor)
        {
            _override = Build(accentColor);
            merged.MergedDictionaries.Add(_override);
            App.Log($"主题色已应用 {AppAccents.ToHex(accentColor)}");
        }
        else if (_appliedTag is not null)
        {
            // 只在真撤过覆盖时记一行；启动那一拍（本来就跟随系统）不用刷存在感
            App.Log("主题色已恢复系统强调色");
        }

        _appliedTag = _pending;
        if (ShellContent() is { } root)
        {
            RefreshResources(root);
        }

        if (App.SecondaryOnboardingRoot is { } wizardRoot)
        {
            RefreshResources(wizardRoot);
        }
    }

    /// <summary>
    /// 已经落到界面上的 ThemeResource 不会因为字典内容换了就重认：把根元素的 RequestedTheme
    /// 拨到另一边再拨回来，逼框架按当前明暗重解析一遍（两次写在同一拍里，只会有一次重排）。
    /// </summary>
    private static void RefreshResources(FrameworkElement root)
    {
        ElementTheme theme = root.RequestedTheme;
        root.RequestedTheme = theme == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light;
        root.RequestedTheme = theme;
    }

    private static ResourceDictionary Build(Color accent)
    {
        var dictionary = new ResourceDictionary();
        dictionary.ThemeDictionaries["Default"] = BuildTheme(accent, dark: true);
        dictionary.ThemeDictionaries["Light"] = BuildTheme(accent, dark: false);
        return dictionary;
    }

    /// <summary>一档（深或浅）的整套强调色资源。</summary>
    private static ResourceDictionary BuildTheme(Color accent, bool dark)
    {
        Color light1 = Shift(accent, 0.10);
        Color light2 = Shift(accent, 0.20);
        Color light3 = Shift(accent, 0.30);
        Color dark1 = Shift(accent, -0.10);
        Color dark2 = Shift(accent, -0.20);
        Color dark3 = Shift(accent, -0.30);

        // 强调底色：与 generic.xaml 同一口径——深色档取亮一档（Light2）、浅色档取暗一档（Dark1）
        Color fill = dark ? light2 : dark1;
        Color onAccent = IsLight(fill) ? Colors.Black : Colors.White;

        var theme = new ResourceDictionary();

        // 系统的强调色与三对明暗变体：框架内部还有从这几枚算出来的东西，一并给上
        theme["SystemAccentColor"] = accent;
        theme["SystemAccentColorLight1"] = light1;
        theme["SystemAccentColorLight2"] = light2;
        theme["SystemAccentColorLight3"] = light3;
        theme["SystemAccentColorDark1"] = dark1;
        theme["SystemAccentColorDark2"] = dark2;
        theme["SystemAccentColorDark3"] = dark3;

        // 压在强调色上的文字：WinUI 3 里这几枚是按强调色明暗钉死的 StaticResource，
        // 自选色可能要黑字（黄/粉/亮蓝），所以按实际底色重算一份
        theme["TextOnAccentFillColorPrimary"] = onAccent;
        theme["TextOnAccentFillColorSelectedText"] = onAccent;
        theme["TextOnAccentFillColorSecondary"] = WithAlpha(onAccent, 0x80);
        theme["TextOnAccentFillColorDisabled"] = WithAlpha(onAccent, 0x5D);

        Brush(theme, "TextOnAccentFillColorPrimaryBrush", onAccent);
        Brush(theme, "TextOnAccentFillColorSelectedTextBrush", onAccent);
        Brush(theme, "TextOnAccentFillColorSecondaryBrush", WithAlpha(onAccent, 0x80));
        Brush(theme, "TextOnAccentFillColorDisabledBrush", WithAlpha(onAccent, 0x5D));
        Brush(theme, "ToggleButtonForegroundChecked", onAccent);
        Brush(theme, "ToggleButtonForegroundCheckedPointerOver", onAccent);
        Brush(theme, "ToggleButtonForegroundCheckedPressed", WithAlpha(onAccent, 0x80));

        // 其余全部按官方样式里那张表铺一遍：控件模板引用的既有 AccentFillColor*，
        // 也有 AccentButtonBackground / ToggleSwitchFillOn / SliderTrackValueFill 这类别名键
        foreach ((string key, string darkVariant, double darkOpacity, string lightVariant, double lightOpacity) in AppAccentBrushes.Table)
        {
            Color color = Variant(accent, light1, light2, light3, dark1, dark2, dark3, dark ? darkVariant : lightVariant);
            Brush(theme, key, color, dark ? darkOpacity : lightOpacity);
        }

        return theme;
    }

    private static Color Variant(
        Color accent,
        Color light1,
        Color light2,
        Color light3,
        Color dark1,
        Color dark2,
        Color dark3,
        string variant) => variant switch
        {
            "Light1" => light1,
            "Light2" => light2,
            "Light3" => light3,
            "Dark1" => dark1,
            "Dark2" => dark2,
            "Dark3" => dark3,
            _ => accent,
        };

    private static void Brush(ResourceDictionary theme, string key, Color color, double opacity = 1)
    {
        theme[key] = new SolidColorBrush(color) { Opacity = opacity };
    }

    /// <summary>RGB → HSL，明度上加/减一档，再换回 RGB（alpha 原样带过去）。</summary>
    private static Color Shift(Color color, double delta)
    {
        double r = color.R / 255.0;
        double g = color.G / 255.0;
        double b = color.B / 255.0;

        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double l = (max + min) / 2.0;
        double h = 0;
        double s = 0;

        if (max > min)
        {
            double d = max - min;
            s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);

            h = max == r
                ? (g - b) / d + (g < b ? 6 : 0)
                : max == g
                    ? (b - r) / d + 2
                    : (r - g) / d + 4;

            h /= 6.0;
        }

        l = Math.Clamp(l + delta, 0.0, 1.0);

        if (s <= 0)
        {
            byte gray = (byte)Math.Round(l * 255);
            return Color.FromArgb(color.A, gray, gray, gray);
        }

        double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        double p = 2 * l - q;

        return Color.FromArgb(
            color.A,
            Channel(p, q, h + 1.0 / 3.0),
            Channel(p, q, h),
            Channel(p, q, h - 1.0 / 3.0));
    }

    private static byte Channel(double p, double q, double t)
    {
        if (t < 0)
        {
            t += 1;
        }

        if (t > 1)
        {
            t -= 1;
        }

        double value = t < 1.0 / 6.0
            ? p + (q - p) * 6 * t
            : t < 1.0 / 2.0
                ? q
                : t < 2.0 / 3.0
                    ? p + (q - p) * (2.0 / 3.0 - t) * 6
                    : p;

        return (byte)Math.Round(Math.Clamp(value, 0.0, 1.0) * 255);
    }

    /// <summary>
    /// 够不够亮：按 WCAG 的相对亮度算（黑字/白字哪个对比度高就用哪个，分界在 0.179），
    /// 用户选了亮黄、亮粉这类强调色时压在它上面的字会自己翻成黑色。
    /// </summary>
    private static bool IsLight(Color color)
    {
        static double Linear(byte channel)
        {
            double v = channel / 255.0;
            return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        double luminance = 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        return luminance > 0.179;
    }

    private static Color WithAlpha(Color color, byte alpha) =>
        Color.FromArgb(alpha, color.R, color.G, color.B);
#endif
}
