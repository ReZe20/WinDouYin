using Microsoft.UI.Xaml;

namespace WinDouYin;

/// <summary>「应用主题」下拉里的一项：<c>Tag</c> 是落进 settings.json 的值，<c>TitleKey</c> 指 resw。</summary>
public sealed record AppTheme(string Tag, string TitleKey)
{
    /// <summary>界面显示名：每次取值都按当前显示语言从 resw 解析，与 <see cref="AppPage.DisplayName"/> 同一口径。</summary>
    public string DisplayName => Strings.Get(TitleKey);
}

/// <summary>
/// 主题三档的唯一事实源（形态照 WE Tool：跟随系统 / 浅色 / 深色）。
/// 背景色一个都不自己调：这一枚只决定框架往哪一档翻，颜色全由系统 ThemeResource 出。
/// </summary>
public static class AppThemes
{
    // 顺序即设置页下拉里的顺序
    public static readonly IReadOnlyList<AppTheme> Choices =
    [
        new("Default", "Settings_ThemeFollowSystem"),
        new("Light", "Settings_ThemeLight"),
        new("Dark", "Settings_ThemeDark"),
        new("Custom", "Settings_ThemeCustom"),
    ];

    /// <summary>展开区「应用默认主题」那一项的候选：跟 Choices 同样的三档，但不含「自定义」
    /// （卡面已经是自定义了，子项里再列一遍没有意义）。</summary>
    public static readonly IReadOnlyList<AppTheme> AppDefaultChoices =
    [
        Choices[0], Choices[1], Choices[2],
    ];

    /// <summary>「自定义」档：骨架档位，展开区留待放配色项；在配色项接进来之前先按跟随系统处理。</summary>
    public const string CustomTag = "Custom";

    /// <summary>认不出来的值（旧档、手改的 json）一律回「跟随系统」。</summary>
    public static AppTheme Find(string? tag) =>
        Choices.FirstOrDefault(t => t.Tag == tag) ?? Choices[0];

    /// <summary>
    /// 元素级主题：运行期换肤只能改这一枚。官方写明 <c>Application.RequestedTheme</c> 只能在启动时设，
    /// 运行期写会抛 <c>NotSupportedException</c>，所以「立即生效」这条路只能走 <c>FrameworkElement.RequestedTheme</c>。
    /// </summary>
    public static ElementTheme ToElementTheme(string? tag) => tag switch
    {
        "Light" => ElementTheme.Light,
        "Dark" => ElementTheme.Dark,
        // 跟随系统与「自定义」（骨架档，配色项未接入前先按跟随系统）都回 Default
        _ => ElementTheme.Default,
    };

    public static ElementTheme Resolve(string tag) => tag == "Default"
        ? Service.SystemThemeService.Current ?? ElementTheme.Default
        : ToElementTheme(tag);

    /// <summary>应用级主题：「跟随系统」回 <see langword="null"/>＝不覆写。这一枚只在窗口建起来之前写一次。</summary>
    public static ApplicationTheme? ToApplicationTheme(string? tag) => tag switch
    {
        "Light" => ApplicationTheme.Light,
        "Dark" => ApplicationTheme.Dark,
        _ => null,
    };
}

/// <summary>视频播放页左下角标题区单独那一档主题：跟随系统 / 浅色 / 深色。
/// 用 <see cref="AppTheme"/> 同一个载体（Tag + 显示名走 resw），只是候选取这一组三枚。
/// 注意「跟随系统」这档落盘 Tag 仍是 FollowApp，但行为已改为读 Windows 系统真实明暗，
/// 不再取应用当前档——应用钉死深色而系统是浅色时，标题区照样浅色。</summary>
public static class VideoTitleThemes
{
    public const string FollowAppTag = "FollowApp";

    public static readonly IReadOnlyList<AppTheme> Choices =
    [
        new(FollowAppTag, "Settings_VideoTitleThemeFollowApp"),
        new("Light", "Settings_ThemeLight"),
        new("Dark", "Settings_ThemeDark"),
    ];

    public static AppTheme Find(string? tag) =>
        Choices.FirstOrDefault(t => t.Tag == tag) ?? Choices[0];

    /// <summary>
    /// 把这一档解析成实际 ElementTheme：跟随系统档取传进来的系统真实明暗（由 SystemThemeService 提供），
    /// 否则用自己的 Light/Dark。传进来的必须是明确的 Light/Dark，不能是 Default——
    /// Default 会继承父级的应用主题，达不到「独立于应用跟随系统」的效果。
    /// </summary>
    public static ElementTheme Resolve(string? tag, ElementTheme systemTheme) => tag switch
    {
        "Light" => ElementTheme.Light,
        "Dark" => ElementTheme.Dark,
        _ => systemTheme,
    };
}
