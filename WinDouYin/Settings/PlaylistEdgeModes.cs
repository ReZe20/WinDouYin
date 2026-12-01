namespace WinDouYin;

/// <summary>
/// 「右侧列表条」三档里的一项。<c>Tag</c> 落进 settings.json，<c>TitleKey</c> 指 resw；
/// 与 <see cref="AppTheme"/> / <see cref="StageBackdrop"/> 同一套写法。
/// </summary>
public sealed record PlaylistEdgeMode(string Tag, string TitleKey)
{
    /// <summary>界面显示名：每次取值都按当前显示语言从 resw 解析。</summary>
    public string DisplayName => Strings.Get(TitleKey);
}

/// <summary>
/// 播放页右侧那条 26 宽带显示什么的唯一事实源（用户 2026-11-06 点名要的三档）：
/// <list type="bullet">
/// <item><c>List</c>　视频列表：原来那列刻度条，一杠一条，可点杠跳转、悬停弹预览卡。</item>
/// <item><c>Buttons</c>　上下按钮：只留「上一条 / 下一条」两枚按钮，带仍占 26 宽。</item>
/// <item><c>Off</c>　关闭：Pane 一起收掉，Content 拿回整宽，画面铺满。</item>
/// </list>
/// 顺序即设置页下拉里的顺序。默认档是「视频列表」＝加这枚设置之前的样子。
/// </summary>
public static class PlaylistEdgeModes
{
    public const string ListTag = "List";
    public const string ButtonsTag = "Buttons";
    public const string OffTag = "Off";

    /// <summary>默认档：保持加这枚设置之前的形态。</summary>
    public const string DefaultTag = ListTag;

    /// <summary>「视频列表」档的带宽：18 宽刻度条 + 左右各 4（§51 的居中口径）。</summary>
    public const double ListWidth = 26;

    /// <summary>「上下按钮」档的带宽：26 见方的圆角按钮 + 左右各 5，比列表档宽 10。
    /// 正方形按钮塞进 26 那条带会顶到边，所以这一档单独给宽（用户 2026-11-06 点名「适当增加其宽度」）。</summary>
    public const double ButtonsWidth = 36;

    // 顺序即设置页下拉里的顺序
    public static readonly IReadOnlyList<PlaylistEdgeMode> Choices =
    [
        new(ListTag, "Settings_PlaylistEdgeModeList/Text"),
        new(ButtonsTag, "Settings_PlaylistEdgeModeButtons/Text"),
        new(OffTag, "Settings_PlaylistEdgeModeOff/Text"),
    ];

    /// <summary>认不出来的值（旧档、手改的 json）一律回默认档，别让它一路透到 SplitView 上。</summary>
    public static PlaylistEdgeMode Find(string? tag) =>
        Choices.FirstOrDefault(m => m.Tag == tag) ?? Choices[0];
}
