namespace WinDouYin.Memory;

/// <summary>
/// 一档内存预算。三个数决定治理强度：
/// - <see cref="TotalBytes"/>：整进程的期望上限（含不可回收部分）；
/// - <see cref="CacheMinBytes"/> / <see cref="CacheMaxBytes"/>：可回收缓存允许待的范围；
/// - <see cref="ReserveBytes"/>：账本之外、我们量不到的那部分（.NET 运行时、XAML 合成器、
///   当前页的视觉树等）。没有它，预算会被当成"缓存能用到 Total"，一开机就超。
///
/// 缓存的动态目标不是 <see cref="CacheMaxBytes"/>，而是
/// <c>clamp(Total − Reserve − anon, Min, Max)</c>——anon（播放管线、托管堆）涨了，缓存就得让位。
/// 这就是 Linux 里 anon 挤 page cache 的那条规则；固定上限做不到这一点，
/// 所以现在 48MB 的块缓存和 4K 双管线会同时存在，加起来 744MB。
/// </summary>
public sealed record MemoryBudget(long TotalBytes, long CacheMinBytes, long CacheMaxBytes, long ReserveBytes)
{
    public const long Mb = 1024 * 1024;

    /// <summary>省内存优先。缓存压到 64MB 以内，页面池只留一页，候场不预载。</summary>
    public static readonly MemoryBudget Low = new(560 * Mb, 24 * Mb, 64 * Mb, 200 * Mb);

    /// <summary>
    /// 默认档。真机实测 1080p 双管线稳态约 750MB（2026-11-08 `mf.log`），所以线画在 800MB：
    /// 平时不动作，越过才开始收缓存；再涨到 1000MB 才动最后手段。
    /// </summary>
    public static readonly MemoryBudget Balanced = new(800 * Mb, 48 * Mb, 160 * Mb, 220 * Mb);

    /// <summary>宽松档：给 4K 双管线留余量，缓存不缩。</summary>
    public static readonly MemoryBudget High = new(1100 * Mb, 64 * Mb, 240 * Mb, 240 * Mb);

    /// <summary>
    /// 自研 native 播放核档：D3D11VA 解码面、VideoProcessor 与多档预载比 MF/mpv
    /// 多一块不可回收的显存/原生内存，不能拿 UI 的 800MB 档位去压它，否则
    /// 720P+ 播放会把治理器推到 severe，清页面池/强制 GC 反而造成掉帧。
    /// 这里给 native 单独一条更宽的预算；UI 缓存按用户选定的档位管理。
    /// </summary>
    public static readonly MemoryBudget Native = new(1600 * Mb, 48 * Mb, 160 * Mb, 300 * Mb);

    public MemoryBudget WithNativePressure() =>
        this with { TotalBytes = Native.TotalBytes, ReserveBytes = Native.ReserveBytes };

    public int PageLimit => CacheMaxBytes <= Low.CacheMaxBytes ? 0 :
        CacheMaxBytes >= High.CacheMaxBytes ? 3 : 1;

    public (long CapBytes, int MaxSets) CommentLimit => PageLimit switch
    {
        0 => (4 * Mb, 1),
        3 => (24 * Mb, 6),
        _ => (12 * Mb, 3),
    };

    /// <summary>盘上的档位名认不出来（旧配置、手改的 json）一律回默认档。</summary>
    public static MemoryBudget ForTier(string? tier) => tier?.Trim().ToLowerInvariant() switch
    {
        "low" or "省" => Low,
        "high" or "宽松" => High,
        _ => Balanced,
    };

    /// <summary>
    /// 现场调档：<c>WDY_MEM_TIER=low|balanced|high</c>。
    /// 与仓库里其它 WDY_* 开关同一口径——设置页还没有这一项时靠它做对照。
    /// </summary>
    public static MemoryBudget FromEnvironment() =>
        ForTier(Environment.GetEnvironmentVariable("WDY_MEM_TIER"));
}
