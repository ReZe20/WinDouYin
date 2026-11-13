namespace WinDouYin;

/// <summary>
/// 「选中的画质这条视频没有」时往哪边找的一项。<c>Tag</c> 落进 settings.json，<c>TitleKey</c> 指 resw；
/// 与 <see cref="PlaylistEdgeMode"/> 同一套写法。
/// </summary>
public sealed record QualityFallback(string Tag, string TitleKey)
{
    /// <summary>界面显示名：每次取值都按当前显示语言从 resw 解析。</summary>
    public string DisplayName => Strings.Get(TitleKey);
}

/// <summary>
/// 选中的档位在这条视频上不存在时的退让方向（设置 → 播放与缓存 → 默认播放画质 展开第二张卡）：
/// <list type="bullet">
/// <item><c>Lower</c>　优先更低：直接取这条视频**最低**那一档。</item>
/// <item><c>Higher</c>　优先更高：直接取这条视频**最高**那一档。</item>
/// </list>
/// 顺序即设置页下拉里的顺序。默认「优先更低」：省流量。
/// </summary>
public static class QualityFallbacks
{
    public const string LowerTag = "Lower";
    public const string HigherTag = "Higher";

    public const string DefaultTag = LowerTag;

    // 顺序即设置页下拉里的顺序
    public static readonly IReadOnlyList<QualityFallback> Choices =
    [
        new(LowerTag, "Settings_QualityFallbackLower/Text"),
        new(HigherTag, "Settings_QualityFallbackHigher/Text"),
    ];

    /// <summary>认不出来的值（旧档、手改的 json）一律回默认档。</summary>
    public static QualityFallback Find(string? tag) =>
        Choices.FirstOrDefault(c => c.Tag == tag) ?? Choices[0];
}
