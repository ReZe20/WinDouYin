using Microsoft.UI.Xaml;

namespace WinDouYin;

/// <summary>
/// 「页面缓存大小」下拉里的一项：<c>Tag</c> 落进 settings.json，<c>LedgerLimit</c> 是这一档允许
/// 同时留着的分类账本本数（<see cref="int.MaxValue"/>＝不设上限，即改动之前一直以来的样子）。
/// </summary>
public sealed record PageCacheSize(string Tag, string TitleKey, int LedgerLimit)
{
    /// <summary>界面显示名：每次取值都按当前显示语言从 resw 解析，与 <see cref="AppTheme.DisplayName"/> 同一口径。</summary>
    public string DisplayName => Strings.Get(TitleKey);
}

/// <summary>
/// 「页面缓存大小」三档的唯一事实源。管的账本是精选/直播/短剧三页各自的**分类账**
/// （每一本记住那一类已经取到的行、下一页指针、有没有更多），不是主 Frame 的页面实例：
/// 那几枚一级页在 XAML 里钉的是 <c>NavigationCacheMode="Required"</c>，官方写明 Required 的实例
/// "reused for every visit regardless of the cache size for the frame"——<c>Frame.CacheSize</c> 对它没用，
/// 做成开关就成了摆设（所以这一档只动真有杠杆的那本账）。
///
/// 分工别混：主 Frame 里那些 <c>Enabled</c> 详情页（关系列表 / 音乐详情 / 搜索 / 分享视频）
/// 的**实例**由「内存占用」档位给上限、治理器水位决定实际留几个（<c>MemoryHost</c>）；
/// 这一档只管上述三页的**数据账本**。两处设置互不覆盖，改谁都不会动到另一半。
/// </summary>
public static class PageCacheSizes
{
    // 顺序即设置页下拉里的顺序；「全部」放最后，是默认档
    public static readonly IReadOnlyList<PageCacheSize> Choices =
    [
        new("Small", "Settings_PageCacheSizeSmall", 3),
        new("Medium", "Settings_PageCacheSizeMedium", 8),
        new("All", "Settings_PageCacheSizeAll", int.MaxValue),
    ];

    /// <summary>盘上的值认不出来（旧档、手改的 json）一律回默认档。</summary>
    public static PageCacheSize Find(string? tag) =>
        Choices.FirstOrDefault(s => s.Tag == tag) ?? Choices[2];
}

/// <summary>
/// 分类账上限的读法：三个 VM（精选/直播/短剧）在<b>开一本新账</b>那一刻问一次。
/// 「页面缓存」关掉就是 1（只留手上这本），开着按档位取 3 / 8 / 不限。
/// </summary>
public static class PageCachePolicy
{
    /// <summary>设置还没就绪（静态初始化抢在 App 之前）时按最宽的一档走＝维持加这枚开关之前的行为。</summary>
    public static int MaxLedgers => Application.Current is not App
        ? int.MaxValue
        : App.Settings.PageCache ? App.Settings.SelectedPageCacheSize.LedgerLimit : 1;
}
