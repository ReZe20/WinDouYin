namespace WinDouYin.Memory;

/// <summary>
/// 一个可回收对象源（相当于 Linux 里挂在 shrinker 上的那个子系统）。
///
/// 契约三条，违约会以"偶发掉帧 / 偶发死锁"的形式出现，很难查：
/// 1. <see cref="Reclaim"/> 必须**快**：它是同步调用，后台回收线程和分配线程都会走它。
///    单次控制在毫秒级，收不完就下次再收——不要在里面等网络、等锁、等 UI。
/// 2. <see cref="Reclaim"/> 必须**幂等且线程安全**：可能被后台线程和分配线程先后叫到，
///    也可能在第一次返回 0 之后又被叫一次。
/// 3. <see cref="ReclaimableBytes"/> 是估算值，只用于"先收哪一档"和日志，
///    不要为了算准它去遍历整张表。
///
/// 线程亲和：XAML 对象（页面实例、SoftwareBitmapSource）只能在 UI 线程放，
/// 这类回收者把 <see cref="RequiresUiThread"/> 置 true，治理器只投递不等待
/// （后台线程同步等 UI 是标准的死锁配方）。
/// </summary>
public interface IMemoryReclaimer
{
    /// <summary>日志里显示的名字，别带空格。</summary>
    string Name { get; }

    /// <summary>这个回收者吐出来的字节记在哪个区。</summary>
    MemoryZone Zone { get; }

    /// <summary>
    /// 回收顺序：小的先走。按"重建成本"排，不是按大小排——
    /// 解码位图（重解一次）比编码字节（重下一次）便宜，块缓存（重下且卡播放）最贵。
    /// </summary>
    int Order { get; }

    /// <summary>这个区自己保住的字节数（相当于 memcg 的 memory.low）。到地板就不再吐。</summary>
    long FloorBytes { get; }

    /// <summary>只能在 UI 线程执行回收动作。</summary>
    bool RequiresUiThread { get; }

    /// <summary>现在大概还能吐多少字节。到地板就返回 0。</summary>
    long ReclaimableBytes { get; }

    /// <summary>
    /// 尽量吐出 <paramref name="targetBytes"/>，返回实际吐出的字节数。
    /// 吐不动就返回 0，不要抛异常（抛了也会被吞，但日志里会多一行噪声）。
    /// </summary>
    long Reclaim(long targetBytes);
}

/// <summary>
/// 委托版回收者：给"只有一两个动作"的缓存用，省得为每处写一个类。
/// 探针里也用它造假回收者。
/// </summary>
public sealed class DelegateReclaimer(
    string name,
    MemoryZone zone,
    int order,
    long floorBytes,
    Func<long> reclaimable,
    Func<long, long> reclaim,
    bool requiresUiThread = false) : IMemoryReclaimer
{
    public string Name { get; } = name;

    public MemoryZone Zone { get; } = zone;

    public int Order { get; } = order;

    public long FloorBytes { get; } = floorBytes;

    public bool RequiresUiThread { get; } = requiresUiThread;

    public long ReclaimableBytes
    {
        get
        {
            try
            {
                return Math.Max(0, reclaimable());
            }
            catch
            {
                return 0;
            }
        }
    }

    public long Reclaim(long targetBytes)
    {
        try
        {
            return Math.Clamp(reclaim(targetBytes), 0, Math.Max(0, targetBytes));
        }
        catch
        {
            return 0;
        }
    }
}
