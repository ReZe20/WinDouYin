using System.Diagnostics;

namespace WinDouYin.Memory;

/// <summary>
/// 进程内的内存治理器：**统一记账 + 三档水位 + 分级回收 + 压力信号**。
///
/// 为什么需要它：这个应用原来的内存管理是"每个缓存自己定一个上限，再加一个 350MB 的
/// 工作集修剪"。单看每一处都合理，合起来没人回答得了三个问题——现在谁占着、还能吐出多少、
/// 上一拍回收了什么。Linux 的答案是把三件事拆开做成基础设施：
/// <list type="bullet">
/// <item><c>meminfo</c> / <c>memory.stat</c>：统一记账（本类的 <see cref="Charge"/>/<see cref="Release"/>）；</item>
/// <item>watermark + kswapd：超了 high 起后台回收，降到 low 收手（<see cref="Loop"/>）；</item>
/// <item>PSI：不看绝对值，看"因为等内存损失了多少时间"（<see cref="NoteStall"/>）。</item>
/// </list>
///
/// 三条实现约束，照着做才有意义：
/// 1. **记账必须同步**。异步记账 = 水位永远滞后一拍，等于没有水位。
/// 2. **回收可以异步**，但 UI 亲和的回收者只投递、不等待（后台同步等 UI 就是死锁）。
/// 3. **分配路径上允许一次有界的同步回收**（<see cref="DirectReclaim"/>），
///    这是防抖动的最后一手；没有它，异步回收来不及的时候就会一路超到 OOM。
///
/// 这个类不碰任何 UI 类型（住在 WinDouYin.Core，Linux 档也吃），
/// 需要 UI 的地方由宿主通过 <see cref="Configure"/> 传一个投递委托进来。
/// </summary>
public static class MemoryGovernor
{
    private const int ZoneCount = 6;
    private const int PressureWindowSeconds = 10;
    private const int DirectBudgetMs = 8;
    private const int UiPostCooldownMs = 2000;

    /// <summary>严重档常规冷却。</summary>
    private const int CriticalCooldownMs = 60_000;

    /// <summary>
    /// 上一次严重档没能把进程读数压下来时，冷却拉到这么久。
    /// 低档真机（2026-11-08 12:33）稳态 856MB、Severe 线只有 700MB，于是 Severe 恒真，
    /// 每 60 秒白做一次全量 GC + 工作集修剪；而可回收量早已是 0，压不住的是刚性占用。
    /// </summary>
    private const int CriticalFruitlessCooldownMs = 600_000;

    /// <summary>同步直收一无所获后，这么久内不再重复撞墙（真机一次运行撞了 493 次）。</summary>
    private const int FruitlessDirectCooldownMs = 5_000;

    /// <summary>
    /// 进程压力驱动的例行回收间隔。真机低档：进程 631MB / 预算 560MB 恒压，
    /// 缓存 20MB / 高水位 64MB 从没越线，于是每拍都想收 127MB、实际只吐得出 2MB，
    /// 10 分钟空转 412 拍 441MB 累计流量，还把预取刚填进来的块反复清掉。
    /// 缓存自己越线时不冷却，保证图文档那种尖峰立刻响应。
    /// </summary>
    private const int ProcessPressureReclaimCooldownMs = 30_000;

    private static readonly object Gate = new();
    private static readonly object ReclaimGate = new();

    /// <summary>各分区当前字节数。全部走 Interlocked，读的时候允许短暂不一致（估算足够）。</summary>
    private static readonly long[] ZoneBytes = new long[ZoneCount];

    /// <summary>按 Order 升序排好的回收者。注册时整体换数组，回收路径无锁读。</summary>
    private static IMemoryReclaimer[] _reclaimers = [];

    /// <summary>UI 亲和回收者上一次投递的时间，避免每秒往 DispatcherQueue 里塞一发。</summary>
    private static readonly Dictionary<IMemoryReclaimer, long> LastPostMs = new();

    private static MemoryBudget _budget = MemoryBudget.Balanced;
    private static Action<Action>? _uiPost;
    private static Action? _critical;
    private static long _lastCriticalMs;

    /// <summary>上一次严重档执行时的进程读数，用来判断那一发到底有没有用。</summary>
    private static long _lastCriticalProcessBytes;

    /// <summary>上一次同步直收一无所获的时刻；0 表示最近一次是有效的。</summary>
    private static long _lastFruitlessDirectMs;

    /// <summary>上一次压力驱动回收的时刻，用于给不可达的目标设退避。</summary>
    private static long _lastReclaimPassMs;

    /// <summary>后台回收被退避跳过的拍数（诊断用：判断水位是不是一直压不回去）。</summary>
    private static long _reclaimSkips;

    /// <inheritdoc cref="_reclaimSkips"/>
    public static long ReclaimSkips => Interlocked.Read(ref _reclaimSkips);

    /// <summary>
    /// 进程真实占用（私有字节），由宿主每秒送一次。
    ///
    /// **为什么必须有这一项**：分区记账只覆盖我们自己的那几类对象（块缓存、位图、帧池…），
    /// 而真正的大头是记账之外的东西——XAML 视觉树、MF 解码面、合成器表面、运行时自身。
    /// 实机日志里记账总量约 200MB、进程私有却是 750MB。只按记账做水位，水位永远到不了顶，
    /// 回收也就永远不会发生（2026-11-08 真机：`回收 0 拍`，用户看到的就是"内存一直涨"）。
    /// 所以压力判定改成看真实占用，分区记账只负责回答"还能从哪儿吐出多少"。
    /// </summary>
    private static long _processBytes;

    /// <summary>
    /// GC 堆已提交字节（<c>GCMemoryInfo.HeapSizeBytes</c>）与其中碎片。
    ///
    /// **为什么单独记这一项**：<c>GC.GetTotalMemory(false)</c> 只报活对象，报不出 GC 攥着不还的段
    /// 和 LOH 的洞。真机上「私有 796MB / 托管活 146MB / 分区记账 220MB」三者对不上，差额要么在
    /// GC 堆的空闲段里，要么在原生分配（MF/DXGI/DComp）里——这两者的修法完全相反。
    /// 把 HeapSizeBytes 记进来，一行日志就能把「私有 − 记账」的差值拆成两半。
    /// </summary>
    private static long _gcHeapBytes;
    private static long _gcFragmentedBytes;

    /// <summary>GC 堆已提交字节；0 表示宿主还没送过（探针 / 启动早期）。</summary>
    public static long GcHeapBytes => Volatile.Read(ref _gcHeapBytes);

    /// <summary>GC 报出的碎片字节，只作参考（不同 GC 策略下口径不完全一致）。</summary>
    public static long GcFragmentedBytes => Volatile.Read(ref _gcFragmentedBytes);

    private static Thread? _loop;
    private static readonly AutoResetEvent Wake = new(false);
    private static volatile bool _running;

    /// <summary>
    /// 循环代次。Reset 之后旧线程可能还在 WaitOne 里睡着，光靠 <see cref="_running"/> 判断会让它
    /// 在新一轮（_running 又被置 true）里复活，于是同进程里跑出两个回收线程。
    /// 线程只认自己出生时那枚令牌，令牌一换就退场。
    /// </summary>
    private static object? _loopToken;

    private static long _reclaimedBytes;
    private static long _reclaimPasses;
    private static long _directReclaims;

    // PSI：10 个 1 秒桶，写的时候顺手把过期桶清掉
    private static readonly long[] StallMs = new long[PressureWindowSeconds];
    private static readonly long[] StallSecond = new long[PressureWindowSeconds];
    private static readonly long[] StallCount = new long[PressureWindowSeconds];

    /// <summary>同步回收期间又发生分配时不再嵌套回收——同一个线程递归进回收器最容易自己锁死自己。</summary>
    [ThreadStatic]
    private static bool _inReclaim;

    /// <summary>当前预算。宿主启动时按档位配一次；运行期改会立刻生效（下一次采样就按新水位走）。</summary>
    public static MemoryBudget Budget => Volatile.Read(ref _budget);

    /// <summary>可回收的四类之和（块 / 位图 / 编码字节 / 页面实例）。</summary>
    public static long CacheBytes =>
        Volatile.Read(ref ZoneBytes[(int)MemoryZone.Block])
        + Volatile.Read(ref ZoneBytes[(int)MemoryZone.Image])
        + Volatile.Read(ref ZoneBytes[(int)MemoryZone.Encoded])
        + Volatile.Read(ref ZoneBytes[(int)MemoryZone.Page]);

    /// <summary>不可回收的两类之和（播放管线 / 托管堆）。这部分收不动，只能靠少开管线。</summary>
    public static long AnonBytes =>
        Volatile.Read(ref ZoneBytes[(int)MemoryZone.Stage])
        + Volatile.Read(ref ZoneBytes[(int)MemoryZone.Managed]);

    /// <summary>
    /// 缓存当前允许用到的上限（＝高水位）。它随 anon 动：播放管线占得多了，缓存目标自己往下掉。
    /// 这就是 <c>clamp(Total − Reserve − anon, Min, Max)</c>，与 Linux 里 anon 挤 page cache 同一条规则。
    /// </summary>
    public static long CacheHighBytes
    {
        get
        {
            MemoryBudget b = Volatile.Read(ref _budget);
            long target = b.TotalBytes - b.ReserveBytes - AnonBytes;
            return Math.Clamp(target, b.CacheMinBytes, b.CacheMaxBytes);
        }
    }

    /// <summary>低水位：后台回收收到这里就停手，low 与 high 之间的差值就是留给异步回收的反应时间。</summary>
    public static long CacheLowBytes => CacheHighBytes * 3 / 4;

    /// <summary>当前是否已经越过高水位（＝正在压力中）。有真实读数就看进程，没有就退回记账。</summary>
    public static bool UnderPressure => ProcessAware ? UsedBytes > HighBytes : CacheBytes > CacheHighBytes;

    /// <summary>进程真实占用（私有字节）。为 0 表示宿主还没送读数。</summary>
    public static long ProcessBytes => Volatile.Read(ref _processBytes);

    /// <summary>宿主是否已经在送真实读入了。</summary>
    public static bool ProcessAware => ProcessBytes > 0;

    /// <summary>判断压力用的总量：有真实读数用真实读数，否则退回分区记账之和。</summary>
    public static long UsedBytes => ProcessAware ? ProcessBytes : CacheBytes + AnonBytes;

    /// <summary>预算上限（真实占用口径）。</summary>
    public static long HighBytes => Volatile.Read(ref _budget).TotalBytes;

    /// <summary>回收目标线：收到这里就停手，留 10% 余量给异步回收的反应时间。</summary>
    public static long LowBytes => HighBytes * 9 / 10;

    /// <summary>严重线：越过它才动用"最后手段"（强制 GC + 清空页面池 + 修剪工作集）。</summary>
    public static long SevereBytes => HighBytes * 5 / 4;

    /// <summary>是否已经到严重档。</summary>
    public static bool Severe => ProcessAware && UsedBytes > SevereBytes;

    /// <summary>
    /// 宿主每秒把进程私有字节送进来。这一项决定水位，比任何分区记账都重要——
    /// 少送一次，压力判定就退回记账、回收又停摆。
    /// </summary>
    public static void ReportProcess(long privateBytes)
    {
        Volatile.Write(ref _processBytes, Math.Max(0, privateBytes));

        if (UnderPressure)
        {
            WakeLoop();
        }
    }

    /// <summary>
    /// 配好预算与 UI 投递口。可以在任何时刻调用：
    /// 预算是记录类型，换掉是原子的，回收循环下一次采样就读到新值。
    /// </summary>
    public static void Configure(MemoryBudget budget, Action<Action>? uiPost = null, Action? critical = null)
    {
        ArgumentNullException.ThrowIfNull(budget);
        Volatile.Write(ref _budget, budget);
        if (uiPost is not null)
        {
            _uiPost = uiPost;
        }

        _critical = critical;

        if (UnderPressure)
        {
            WakeLoop();
        }
    }

    /// <summary>
    /// 记一笔分配。**必须同步调**——所有 <see cref="IMemoryReclaimer"/> 的可回收量都建立在这本账上，
    /// 少记一笔，水位就永远低估一次。
    /// </summary>
    public static void Charge(MemoryZone zone, long bytes)
    {
        if (bytes <= 0 || (uint)zone >= ZoneCount)
        {
            return;
        }

        Interlocked.Add(ref ZoneBytes[(int)zone], bytes);

        if (UnderPressure)
        {
            WakeLoop();

            // 到严重档就不再等后台了：当场收一小步，收不动也放行（记一次 Direct 压力）。
            // 有真实读数时看的是进程；没有读数（探针/启动早期）才退回缓存口径。
            bool severe = ProcessAware
                ? Severe
                : CacheBytes > CacheHighBytes + CacheHighBytes / 5;
            if (severe)
            {
                DirectReclaim();
            }
        }
    }

    /// <summary>记一笔释放。多退的部分夹到 0，不让账出现负数（负数会让水位永远偏高，比漏记更难查）。</summary>
    public static void Release(MemoryZone zone, long bytes)
    {
        if (bytes <= 0 || (uint)zone >= ZoneCount)
        {
            return;
        }

        ref long slot = ref ZoneBytes[(int)zone];
        while (true)
        {
            long now = Volatile.Read(ref slot);
            long next = Math.Max(0, now - bytes);
            if (Interlocked.CompareExchange(ref slot, next, now) == now)
            {
                return;
            }
        }
    }

    /// <summary>
    /// 托管堆只报不记：值来自 <see cref="GC.GetTotalMemory"/>，宿主每隔几秒送一次。
    /// 用"设"而不是"加"，因为 GC 的数字本身就是绝对值，累加会越走越离谱。
    /// </summary>
    public static void ReportManaged(long bytes)
    {
        Volatile.Write(ref ZoneBytes[(int)MemoryZone.Managed], Math.Max(0, bytes));
        if (UnderPressure)
        {
            WakeLoop();
        }
    }

    /// <summary>
    /// 宿主每隔几秒把 GC 堆口径送进来。只报不记，和 <see cref="ReportManaged"/> 一样用"设"不用"加"。
    /// 这两个数不参与水位判定，纯粹是诊断：让日志能回答「差值是 GC 攥着的还是原生分配的」。
    /// </summary>
    public static void ReportGcHeap(long heapBytes, long fragmentedBytes)
    {
        Volatile.Write(ref _gcHeapBytes, Math.Max(0, heapBytes));
        Volatile.Write(ref _gcFragmentedBytes, Math.Max(0, fragmentedBytes));
    }

    /// <summary>注册一个可回收源。同一个对象重复注册是幂等的。</summary>
    public static void Register(IMemoryReclaimer reclaimer)
    {
        ArgumentNullException.ThrowIfNull(reclaimer);

        lock (Gate)
        {
            if (Array.IndexOf(_reclaimers, reclaimer) >= 0)
            {
                return;
            }

            IMemoryReclaimer[] next = [.. _reclaimers, reclaimer];
            Array.Sort(next, static (a, b) => a.Order.CompareTo(b.Order));
            Volatile.Write(ref _reclaimers, next);
            LastPostMs.Remove(reclaimer);
        }

        if (UnderPressure)
        {
            WakeLoop();
        }
    }

    /// <summary>注销。注销后不再被调到；账仍由调用方自己 Release 干净。</summary>
    public static void Unregister(IMemoryReclaimer reclaimer)
    {
        lock (Gate)
        {
            int at = Array.IndexOf(_reclaimers, reclaimer);
            if (at < 0)
            {
                return;
            }

            IMemoryReclaimer[] next = new IMemoryReclaimer[_reclaimers.Length - 1];
            Array.Copy(_reclaimers, 0, next, 0, at);
            Array.Copy(_reclaimers, at + 1, next, at, _reclaimers.Length - at - 1);
            Volatile.Write(ref _reclaimers, next);
            LastPostMs.Remove(reclaimer);
        }
    }

    /// <summary>
    /// 记一次"因为等内存损失的时间"。这就是 PSI 的分子：
    /// 不看 RSS 多大，看这一秒有没有真的被内存挡住。
    /// </summary>
    public static void NoteStall(MemoryStall kind, int milliseconds)
    {
        if (milliseconds <= 0)
        {
            return;
        }

        long second = Environment.TickCount64 / 1000;
        int slot = (int)(second % PressureWindowSeconds);

        lock (Gate)
        {
            if (StallSecond[slot] != second)
            {
                // 这个桶是上一圈的，先清掉再记——不清的话十分钟前的旧账会一直算在窗口里
                StallSecond[slot] = second;
                StallMs[slot] = 0;
                StallCount[slot] = 0;
            }

            StallMs[slot] += milliseconds;
            StallCount[slot] += 1;
        }

        _ = kind;
    }

    /// <summary>
    /// 最近 10 秒里有百分之多少的时间在等内存。
    /// 10% 以上就算有压力：这时候才该动真格回收，而不是每秒无脑修剪工作集。
    /// </summary>
    public static double PressurePercent
    {
        get
        {
            long now = Environment.TickCount64 / 1000;
            long sum = 0;

            lock (Gate)
            {
                for (int i = 0; i < PressureWindowSeconds; i++)
                {
                    if (now - StallSecond[i] < PressureWindowSeconds)
                    {
                        sum += StallMs[i];
                    }
                }
            }

            return Math.Min(100.0, sum * 100.0 / (PressureWindowSeconds * 1000.0));
        }
    }

    /// <summary>拍一张当前快照，给日志与设置页用。无副作用。</summary>
    public static MemorySnapshot Snapshot()
    {
        long block = Volatile.Read(ref ZoneBytes[(int)MemoryZone.Block]);
        long image = Volatile.Read(ref ZoneBytes[(int)MemoryZone.Image]);
        long encoded = Volatile.Read(ref ZoneBytes[(int)MemoryZone.Encoded]);
        long page = Volatile.Read(ref ZoneBytes[(int)MemoryZone.Page]);
        long stage = Volatile.Read(ref ZoneBytes[(int)MemoryZone.Stage]);
        long managed = Volatile.Read(ref ZoneBytes[(int)MemoryZone.Managed]);

        long cache = block + image + encoded + page;
        long anon = stage + managed;
        long high = CacheHighBytes;

        long reclaimable = 0;
        IMemoryReclaimer[] list = Volatile.Read(ref _reclaimers);
        for (int i = 0; i < list.Length; i++)
        {
            reclaimable += list[i].ReclaimableBytes;
        }

        return new MemorySnapshot(
            TotalBytes: cache + anon,
            CacheBytes: cache,
            AnonBytes: anon,
            BlockBytes: block,
            ImageBytes: image,
            EncodedBytes: encoded,
            PageBytes: page,
            StageBytes: stage,
            ManagedBytes: managed,
            CacheHighBytes: high,
            CacheLowBytes: high * 3 / 4,
            ReclaimableBytes: reclaimable,
            PressurePercent: PressurePercent,
            ReclaimerCount: list.Length,
            ReclaimPasses: Interlocked.Read(ref _reclaimPasses),
            ReclaimedBytes: Interlocked.Read(ref _reclaimedBytes),
            DirectReclaims: Interlocked.Read(ref _directReclaims),
            ProcessBytes: ProcessBytes,
            GcHeapBytes: GcHeapBytes,
            GcFragmentedBytes: GcFragmentedBytes,
            Severe: Severe,
            HighBytes: HighBytes);
    }

    /// <summary>
    /// 停掉后台线程、清空所有登记。**只给探针与退出流程用**：正常运行时不要调，
    /// 清了回收者之后没有任何东西会再吐内存。
    /// </summary>
    public static void Reset()
    {
        _running = false;
        Wake.Set();

        // 先拿回收闸：旧的一拍可能正握着它在跑，等它收完再清账，
        // 否则旧回收者会把字节 Release 到下一轮测试的账上（探针里会直接表现为数字对不上）。
        lock (ReclaimGate)
        {
            lock (Gate)
            {
                _loopToken = null;
                _reclaimers = [];
                LastPostMs.Clear();
                Array.Clear(ZoneBytes);
                Array.Clear(StallMs);
                Array.Clear(StallSecond);
                Array.Clear(StallCount);
                _uiPost = null;
                _critical = null;
                _lastCriticalMs = 0;
                _lastCriticalProcessBytes = 0;
                _lastFruitlessDirectMs = 0;
                _lastReclaimPassMs = 0;
                Volatile.Write(ref _processBytes, 0);
                Volatile.Write(ref _gcHeapBytes, 0);
                Volatile.Write(ref _gcFragmentedBytes, 0);
                Volatile.Write(ref _budget, MemoryBudget.Balanced);
            }
        }

        Interlocked.Exchange(ref _reclaimedBytes, 0);
        Interlocked.Exchange(ref _reclaimPasses, 0);
        Interlocked.Exchange(ref _directReclaims, 0);
        Interlocked.Exchange(ref _reclaimSkips, 0);
        _loop = null;
    }

    /// <summary>
    /// 同步回收一小步：只在"越过 high 两成"时被分配路径叫到，最多花 <see cref="DirectBudgetMs"/> 毫秒。
    /// 只动不要求 UI 线程的回收者——分配线程可能正握着别人要的锁，同步等 UI 一定会死锁。
    /// </summary>
    private static void DirectReclaim()
    {
        if (_inReclaim)
        {
            return;
        }

        // 收不动就别每次分配都撞一遍：真机上低档稳态超预算、可回收量又是 0，
        // 结果 493 次同步直收全是空转，只贡献 CPU 和 PSI 噪声。
        if (Environment.TickCount64 - Volatile.Read(ref _lastFruitlessDirectMs) < FruitlessDirectCooldownMs)
        {
            return;
        }

        // 后台正在收就别叠：叠上去只会两边抢同一把锁，最后分配线程等得更久
        if (!Monitor.TryEnter(ReclaimGate))
        {
            return;
        }

        _inReclaim = true;
        try
        {
            // 有真实读数时按"进程超出目标线多少"收；没有就退回缓存口径（探针与早期启动走这条）
            long want = ProcessAware ? UsedBytes - LowBytes : CacheBytes - CacheLowBytes;
            if (want <= 0)
            {
                return;
            }

            long got = 0;
            long started = Environment.TickCount64;

            foreach (IMemoryReclaimer reclaimer in Volatile.Read(ref _reclaimers))
            {
                if (got >= want || Environment.TickCount64 - started >= DirectBudgetMs)
                {
                    break;
                }

                if (reclaimer.RequiresUiThread)
                {
                    continue;
                }

                long take = Math.Min(want - got, reclaimer.ReclaimableBytes);
                if (take <= 0)
                {
                    continue;
                }

                try
                {
                    got += reclaimer.Reclaim(take);
                }
                catch
                {
                    // 一个回收者出事只罚它自己：同一拍里别的区还要继续吐，否则一个坏实现会把整条链拖住
                }
            }

            if (got > 0)
            {
                Interlocked.Add(ref _reclaimedBytes, got);
                Volatile.Write(ref _lastFruitlessDirectMs, 0);
            }
            else
            {
                Volatile.Write(ref _lastFruitlessDirectMs, Environment.TickCount64);
            }

            Interlocked.Increment(ref _directReclaims);
            NoteStall(MemoryStall.Direct, (int)(Environment.TickCount64 - started));
        }
        catch
        {
            /* 回收失败不该把分配带崩；下一拍后台还会再来一次 */
        }
        finally
        {
            _inReclaim = false;
            Monitor.Exit(ReclaimGate);
        }
    }

    /// <summary>后台一拍：从 high 收到 low。收不动（全是地板或只剩 UI 亲和）就结束这一拍。</summary>
    private static void ReclaimPass()
    {
        bool real = ProcessAware;
        long high = real ? HighBytes : CacheHighBytes;
        long low = real ? LowBytes : CacheHighBytes * 3 / 4;
        long used = real ? UsedBytes : CacheBytes;
        if (used <= high)
        {
            return;
        }

        // 进程压力驱动、但缓存自己没越线时，30 秒只收一次。
        // 压不住的是刚性占用，每拍重收只是把地板以上的块缓存清了又填、填了又清。
        // 缓存真越线（图文尖峰等）则不受这条约束，立即响应。
        if (real && CacheBytes <= CacheHighBytes
            && Environment.TickCount64 - Volatile.Read(ref _lastReclaimPassMs) < ProcessPressureReclaimCooldownMs)
        {
            Interlocked.Increment(ref _reclaimSkips);
            return;
        }

        // 要吐出多少：真实口径按"进程超到目标线多少"，但不可能吐出比可回收量更多
        long want = used - low;

        if (!Monitor.TryEnter(ReclaimGate))
        {
            return;
        }

        Volatile.Write(ref _lastReclaimPassMs, Environment.TickCount64);

        try
        {
            long got = 0;

            foreach (IMemoryReclaimer reclaimer in Volatile.Read(ref _reclaimers))
            {
                if (got >= want)
                {
                    break;
                }

                if (reclaimer.RequiresUiThread)
                {
                    PostToUi(reclaimer, Math.Min(want - got, reclaimer.ReclaimableBytes));
                    continue;
                }

                long take = Math.Min(want - got, reclaimer.ReclaimableBytes);
                if (take <= 0)
                {
                    continue;
                }

                try
                {
                    got += reclaimer.Reclaim(take);
                }
                catch
                {
                    // 同上：单个回收者抛异常不该让这一拍照废
                }
            }

            if (got > 0)
            {
                Interlocked.Add(ref _reclaimedBytes, got);
                Interlocked.Increment(ref _reclaimPasses);
            }
        }
        catch
        {
            /* 一拍失败不影响下一拍 */
        }
        finally
        {
            Monitor.Exit(ReclaimGate);
        }
    }

    /// <summary>UI 亲和的回收者只投递。带 2 秒冷却，免得每秒往 UI 队列里塞一发。</summary>
    private static void PostToUi(IMemoryReclaimer reclaimer, long want)
    {
        Action<Action>? post = _uiPost;
        if (post is null || want <= 0)
        {
            return;
        }

        long now = Environment.TickCount64;
        lock (Gate)
        {
            if (LastPostMs.TryGetValue(reclaimer, out long last) && now - last < UiPostCooldownMs)
            {
                return;
            }

            LastPostMs[reclaimer] = now;
        }

        try
        {
            post(() =>
            {
                try
                {
                    reclaimer.Reclaim(want);
                }
                catch
                {
                    /* UI 侧回收同样不该把界面带崩 */
                }
            });
        }
        catch
        {
            /* 窗口正在关、DispatcherQueue 已经不收活了：丢掉这一发即可 */
        }
    }

    private static void WakeLoop()
    {
        EnsureLoop();
        Wake.Set();
    }

    private static void EnsureLoop()
    {
        if (_loop is not null)
        {
            return;
        }

        lock (Gate)
        {
            if (_loop is not null)
            {
                return;
            }

            _running = true;
            object token = new();
            _loopToken = token;
            _loop = new Thread(() => Loop(token))
            {
                IsBackground = true,
                Name = "mem-governor",
            };
            _loop.Start();
        }
    }

    /// <summary>
    /// 后台循环（kswapd 的那个位置）：1 秒一拍，没事时只是醒来看看水位。
    /// 用独立线程而不是线程池：它要长期活着，且回收里可能持锁，占用池线程不划算。
    /// </summary>
    private static void Loop(object token)
    {
        while (_running && ReferenceEquals(Volatile.Read(ref _loopToken), token))
        {
            Wake.WaitOne(1000);
            if (!_running || !ReferenceEquals(Volatile.Read(ref _loopToken), token))
            {
                return;
            }

            try
            {
                ReclaimPass();
                TryCritical();
            }
            catch
            {
                /* 一拍出事不能把线程带走 */
            }
        }
    }

    /// <summary>
    /// 严重档的最后手段：清页面池 + 强制 GC + 修剪工作集。
    /// 60 秒最多一次——这三样都贵（一次全量 GC 能带来几十毫秒的顿），没必要更频繁。
    /// 它救不回原生的解码面，只能把"GC 攥着不放的页"和"缓存页"还回去；
    /// 真正的大头（XAML/MF）靠的是少开一条候场管线，那是宿主在 critical 回调里一起做的。
    /// </summary>
    private static void TryCritical()
    {
        if (!Severe)
        {
            return;
        }

        long now = Environment.TickCount64;
        long before = ProcessBytes;

        // 上一发严重档之后进程读数没降下来（或只降了不到 32MB），说明压不住的是
        // 刚性占用而不是可回收对象。再每 60 秒重复一次全量 GC，只会换来周期性顿帧，
        // 还连带把工作集打到很低再软缺页涨回来——任务管理器上看着像"内存被回收了"。
        long cooldown = CriticalCooldownMs;
        if (_lastCriticalProcessBytes > 0 && before >= _lastCriticalProcessBytes - 32 * MemoryBudget.Mb)
        {
            cooldown = CriticalFruitlessCooldownMs;
        }

        if (now - _lastCriticalMs < cooldown)
        {
            return;
        }

        _lastCriticalMs = now;
        _lastCriticalProcessBytes = before;

        try
        {
            _critical?.Invoke();
        }
        catch
        {
            /* 最后手段失败也不该把循环带走 */
        }
    }
}

/// <summary>
/// 一次采样。字段全是"字节"或"百分比"，直接能拼日志。
/// </summary>
public readonly record struct MemorySnapshot(
    long TotalBytes,
    long CacheBytes,
    long AnonBytes,
    long BlockBytes,
    long ImageBytes,
    long EncodedBytes,
    long PageBytes,
    long StageBytes,
    long ManagedBytes,
    long CacheHighBytes,
    long CacheLowBytes,
    long ReclaimableBytes,
    double PressurePercent,
    int ReclaimerCount,
    long ReclaimPasses,
    long ReclaimedBytes,
    long DirectReclaims,
    long ProcessBytes,
    long GcHeapBytes,
    long GcFragmentedBytes,
    bool Severe,
    long HighBytes)
{
    private const long Mb = 1024 * 1024;

    /// <summary>水位名：优先看真实进程占用，没有真实读数才退回缓存口径。</summary>
    public string Watermark => ProcessBytes > 0
        ? (Severe ? "severe" : ProcessBytes > HighBytes ? "high" : "low")
        : (CacheBytes > CacheHighBytes ? "high" : CacheBytes > CacheLowBytes ? "mid" : "low");

    /// <summary>
    /// 一行日志。形态与现有的 <c>app: 换台后内存 私有 … · 工作集 … · 托管 …</c> 对齐，
    /// 但把它答不出的三件事补上：谁占着、还能吐多少、上一拍收了多少。
    /// 有真实读数时第一段是 <c>进程</c>（真正的压力口径），否则是 <c>总</c>（只是记账之和）。
    /// </summary>
    public string ToLogLine()
    {
        long anonMb = AnonBytes / Mb;
        long cacheMb = CacheBytes / Mb;

        string head = ProcessBytes > 0
            ? $"mem: 进程 {ProcessBytes / Mb}MB · 记账 {TotalBytes / Mb}MB"
            : $"mem: 总 {TotalBytes / Mb}MB";

        // GC 口径把「进程私有 − 分区记账」这个黑盒拆成两半：
        //   GC堆 空闲 = GC 攥着没还给 OS 的段/LOH 洞（靠 Conserve + compacting GC 能压）
        //   非GC     = 原生分配（MF 解码面 / DXGI / DComp / 运行时），压它只能靠少开管线
        // 两者修法相反，混在一起看就永远查不出「内存一直涨」是谁。
        string gc = string.Empty;
        if (GcHeapBytes > 0)
        {
            long free = Math.Max(0, GcHeapBytes - ManagedBytes);
            gc = $" · GC堆 {GcHeapBytes / Mb}MB(活 {ManagedBytes / Mb}MB 空闲 {free / Mb}MB 碎片 {GcFragmentedBytes / Mb}MB)";
            if (ProcessBytes > 0)
            {
                gc += $" · 非GC≈ {Math.Max(0, ProcessBytes - GcHeapBytes) / Mb}MB";
            }
        }

        return head
            + $" · anon {anonMb}MB · 缓存 {cacheMb}MB"
            + $"(块 {BlockBytes / Mb} 图 {ImageBytes / Mb} 编码 {EncodedBytes / Mb} 页 {PageBytes / Mb})"
            + $" · 目标 {CacheLowBytes / Mb}~{CacheHighBytes / Mb}MB · 可回收 {ReclaimableBytes / Mb}MB"
            + gc
            + $" · 水位 {Watermark} · PSI {PressurePercent:F0}%"
            + $" · 回收 {ReclaimPasses} 拍 {ReclaimedBytes / Mb}MB · 直收 {DirectReclaims} 次";
    }
}
