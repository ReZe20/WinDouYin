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
    ];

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
        _ => ElementTheme.Default,
    };

    /// <summary>应用级主题：「跟随系统」回 <see langword="null"/>＝不覆写。这一枚只在窗口建起来之前写一次。</summary>
    public static ApplicationTheme? ToApplicationTheme(string? tag) => tag switch
    {
        "Light" => ApplicationTheme.Light,
        "Dark" => ApplicationTheme.Dark,
        _ => null,
    };
}
