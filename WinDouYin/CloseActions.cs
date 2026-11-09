namespace WinDouYin;

/// <summary>「关闭窗口时」下拉的一行：Tag 落 settings.json，DisplayName 走 resw。</summary>
public sealed record CloseActionOption(string Tag, string TitleKey)
{
    public string DisplayName => Strings.Get(TitleKey);
}

/// <summary>
/// 点标题栏关闭按钮（或 Alt+F4）时的默认动作。三枚 Tag 是 <c>AppSettings.CloseAction</c> 的全部取值；
/// 关窗三选框里勾了「记住此选项」就写其中一枚（取消不算表态），设置页那枚下拉可以随时改回来。
/// </summary>
public static class CloseActions
{
    /// <summary>每次都弹「缩到托盘 / 退出程序 / 取消」三选。</summary>
    public const string AskTag = "Ask";

    /// <summary>不再问，直接 <c>AppWindow.Hide()</c> 缩到托盘。</summary>
    public const string TrayTag = "Tray";

    /// <summary>不再问，直接放行 Close 退出进程。</summary>
    public const string ExitTag = "Exit";

    // 顺序即设置页下拉里的顺序
    public static readonly IReadOnlyList<CloseActionOption> Choices =
    [
        new(AskTag, "Settings_CloseAction/Ask"),
        new(TrayTag, "Settings_CloseAction/Tray"),
        new(ExitTag, "Settings_CloseAction/Exit"),
    ];

    /// <summary>盘上的值认不出来（手改 json、以后删掉的档）一律收敛回「每次询问」。</summary>
    public static CloseActionOption Find(string? tag) =>
        Choices.FirstOrDefault(option => option.Tag == tag) ?? Choices[0];
}
