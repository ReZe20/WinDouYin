using WinDouYin.Memory;

namespace WinDouYin;

/// <summary>
/// 「内存占用」下拉里的一项：<c>Tag</c> 落进 settings.json，档位对应的预算是
/// <see cref="MemoryBudget"/> 那一套（治理器与页面池都按它走）。
/// 页面池这一半是「档位给上限、水位决定实际留几个」：省内存 0 / 均衡 1 / 宽松 3，
/// 见 <c>MemoryHost.DesiredPageCacheSize</c>。会话态与连接池不归它管。
/// </summary>
public sealed record MemoryTier(string Tag, string TitleKey)
{
    /// <summary>界面显示名：每次取值都按当前显示语言从 resw 解析，与 <see cref="AppTheme.DisplayName"/> 同一口径。</summary>
    public string DisplayName => Strings.Get(TitleKey);

    /// <summary>这一档的预算（总上限 / 缓存区间 / 预留）。</summary>
    public MemoryBudget Budget => MemoryBudget.ForTier(Tag);
}

/// <summary>
/// 「内存占用」三档的唯一事实源。
///
/// 绝对值照真机实测定（2026-11-08，1080p 双管线稳态约 750MB）：均衡档压在 800MB，
/// 越线才开始收缓存；省内存档 560MB，会立刻关掉候场预载并把缓存压到地板。
/// 定得比稳态低会变成每秒都在回收——那是抖动，不是省内存。
///
/// 2026-11-09（§90/§91）补一条：省内存档还**只留一条播放管线**（<see cref="Service.MemoryHost.SinglePipeline"/>），
/// 实测双管线 440MB / 单管线 360MB 上下——那批解码面拆台也不还，唯一的省法就是别开第二条。
/// </summary>
public static class MemoryTiers
{
    // 顺序即设置页下拉里的顺序；「均衡」放中间，是默认档
    public static readonly IReadOnlyList<MemoryTier> Choices =
    [
        new("low", "Settings_MemoryTierLow"),
        new("balanced", "Settings_MemoryTierBalanced"),
        new("high", "Settings_MemoryTierHigh"),
    ];

    /// <summary>盘上的值认不出来（旧档、手改的 json）一律回默认档。</summary>
    public static MemoryTier Find(string? tag) =>
        Choices.FirstOrDefault(t => string.Equals(t.Tag, tag, StringComparison.OrdinalIgnoreCase))
        ?? Choices[1];
}
