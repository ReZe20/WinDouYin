using System.Diagnostics;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.Controls;
using WinDouYin.Memory;

namespace WinDouYin.Service;

/// <summary>
/// 把内存治理器接到应用上的一根线：配预算、登记可回收源、送真实占用、按需落一行账。
///
/// 为什么单独一层而不是让 <see cref="MemoryGovernor"/> 自己去找 UI：治理器住在 WinDouYin.Core，
/// Linux 档也吃，它不该知道 DispatcherQueue 是什么。这里补上那半边——
/// UI 亲和的回收者（页面池、位图）要怎么投递、严重档要清什么，由宿主说了算。
/// </summary>
internal static class MemoryHost
{
    private const long Mb = MemoryBudget.Mb;

    /// <summary>长时间没变化时的心跳间隔：只在真有变化或真有压力时才写日志，免得把 mf.log 淹了。</summary>
    private const int HeartbeatMs = 60_000;

    /// <summary>真实占用的采样间隔。2 秒够治理器跟上，又不至于让 <see cref="Process"/> 刷新太勤。</summary>
    private const int ProcessSampleMs = 2_000;

    private static volatile bool _shuttingDown;
    private static DispatcherQueue? _ui;
    private static DispatcherQueueTimer? _uiTimer;
    private static long _expectedUiMs;
    private static Timer? _logTimer;
    private static Timer? _processTimer;
    private static Frame? _frame;
    private static Process? _process;
    private static long _lastLoggedTotal = -1;
    private static long _lastLogMs;
    private static long _lastCriticalMs;

    /// <summary>
    /// 页面池压制期：Critical() 与换号时把池丢空，这一段时间里别让后台同步又把它抬回去。
    /// 缓解之后由 SampleProcess 每 2 秒的那一拍按档位 + 水位自然恢复。
    /// </summary>
    private static long _pagePoolSuppressedUntilMs;

    /// <summary>细账开关：<c>WDY_MEM_LOG=1</c> 时每拍都写，做对照时用。</summary>
    private static readonly bool Verbose =
        Environment.GetEnvironmentVariable("WDY_MEM_LOG") == "1";

    /// <summary>虚拟地址空间分类开关，默认开、60 秒一拍；<c>WDY_MEM_VQ=0</c> 关掉。</summary>
    private static readonly bool VqEnabled =
        Environment.GetEnvironmentVariable("WDY_MEM_VQ") != "0";

    /// <summary>
    /// 周期采样的间隔，默认 60 秒。<c>WDY_MEM_VQ_MS</c> 可调短——做换台对照实验时
    /// 60 秒才一拍根本对不上「每换一条涨多少」，要的是每条一拍。
    /// </summary>
    private static readonly int VqIntervalMs = ParseVqInterval();

    private static long _lastVqMs;

    /// <summary>
    /// 进程级慢变量（线程/句柄/GDI/USER）的采样间隔。<c>WDY_MEM_EXT=0</c> 关掉。
    /// 内存慢慢涨的时候，这几枚才是「按次数泄漏」的指纹——私有字节只告诉你涨了，不告诉你谁涨。
    /// </summary>
    private static readonly bool ExtEnabled =
        Environment.GetEnvironmentVariable("WDY_MEM_EXT") != "0";

    private const int ExtIntervalMs = 30_000;
    private static long _lastExtMs;

    /// <summary>组成探针的采样间隔（默认 30 秒，<c>WDY_MEM_PROBE_MS</c> 可调短）。</summary>
    private static readonly int ProbeIntervalMs = ParseProbeInterval();
    private static long _lastProbeMs;

    private static int ParseProbeInterval()
    {
        string? raw = Environment.GetEnvironmentVariable("WDY_MEM_PROBE_MS");
        return int.TryParse(raw, out int ms) && ms >= 2000 ? ms : 30_000;
    }

    private static int ParseVqInterval()
    {
        const int fallback = 60_000;
        string? raw = Environment.GetEnvironmentVariable("WDY_MEM_VQ_MS");
        return int.TryParse(raw, out int ms) && ms >= 500 ? ms : fallback;
    }

    public static bool Started => !_shuttingDown && _logTimer is not null;

    /// <summary>
    /// 候场预加载：用户在设置页关掉就一律不预载。治理器自己还会在压力下临时按"关"处理
    /// （见 <c>MfStageControl.PreloadAllowed</c>），那是两回事。
    /// </summary>
    public static bool StandbyPreload
    {
        get
        {
            // 对照实验用：WDY_STANDBY_PRELOAD=0|1 直接钉死，不看设置页。
            switch (Environment.GetEnvironmentVariable("WDY_STANDBY_PRELOAD")?.Trim().ToLowerInvariant())
            {
                case "0":
                case "false":
                    return false;
                case "1":
                case "true":
                    return true;
            }

            try
            {
                return !SinglePipeline && (App.Settings?.StandbyPreload ?? true);
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>启动（幂等）。必须在 UI 线程上调一次——投递口要从当前线程拿。</summary>
    public static void Start()
    {
        if (_shuttingDown || _logTimer is not null)
        {
            return;
        }

        _ui = DispatcherQueue.GetForCurrentThread();

        MemoryBudget budget = CurrentBudget();
        MemoryGovernor.Configure(budget, Post, Critical);
        MemoryGovernor.Register(MediaCache.Reclaimer);
        MemoryGovernor.Register(BlurCover.Reclaimer);
#if !HAS_UNO
        // 动图与表情这两套缓存的代码整段在 #if !HAS_UNO 里（Skia 档没有 WIC，走框架自己的图片管线）
        MemoryGovernor.Register(AnimatedSticker.Reclaimer);
        MemoryGovernor.Register(EmojiImage.Reclaimer);
#endif

        MfLog.Write($"mem: 治理器启动 · 总预算 {budget.TotalBytes / Mb}MB"
            + $"（缓存 {budget.CacheMinBytes / Mb}~{budget.CacheMaxBytes / Mb}MB · 预留 {budget.ReserveBytes / Mb}MB）");

        _lastLogMs = Environment.TickCount64;
        _logTimer = new Timer(_ => Tick(), null, 10_000, 10_000);
        _processTimer = new Timer(_ => SampleProcess(), null, 1_000, ProcessSampleMs);

        // UI 迟到就是 PSI 的第三个来源：定时器说好 250ms 一拍，实际晚到多久，就是界面被卡了多久
        if (_ui is not null)
        {
            _expectedUiMs = Environment.TickCount64 + 250;
            _uiTimer = _ui.CreateTimer();
            _uiTimer.Interval = TimeSpan.FromMilliseconds(250);
            _uiTimer.IsRepeating = true;
            _uiTimer.Tick += (_, _) => SampleUiLateness();
            _uiTimer.Start();
        }

        ApplyPageCacheSize();
    }

    /// <summary>主窗真正关闭时在 UI 线程调用。计时器停掉后，已排队的采样仍可能到达。</summary>
    public static void Shutdown()
    {
        _shuttingDown = true;
        _processTimer?.Dispose();
        _logTimer?.Dispose();
        _uiTimer?.Stop();
        _frame = null;
        _ui = null;
    }

    /// <summary>
    /// 设置页改了档位/预载之后重配一次。预算换掉是原子的，页面池上限跟着重算
    /// （档位决定上限，水位决定当下留几个，见 <see cref="DesiredPageCacheSize"/>）。
    /// 还没 Start（启动早期）时也安全：只写预算，不起线程。
    /// </summary>
    public static void ApplyFromSettings()
    {
        MemoryBudget budget = CurrentBudget();
        MemoryGovernor.Configure(budget, Post, Critical);
        ApplyPageCacheSize();
        CommentSnapshotCacheHub.TrimAll();   // 档位换了：评论快照立刻按新上限收
        PageStateStore.TrimAll();            // 页状态缓存同一口径：上限跟着档位走
        MfLog.Write($"mem: 档位 → 总预算 {budget.TotalBytes / Mb}MB · 缓存 {budget.CacheMinBytes / Mb}~{budget.CacheMaxBytes / Mb}MB"
            + $" · 候场预载 {(StandbyPreload ? "开" : "关")}");
    }

    /// <summary>设置页那枚"立即释放内存"按钮。</summary>
    public static string ReleaseNow()
    {
        long before = MemoryGovernor.ProcessBytes;
        Critical();

        // 只有用户主动点按钮才修剪工作集：它是纯显示层动作，不减 commit，
        // 放进自动周期只会造成「任务管理器数字掉到 20MB 又涨回来」的假象和软缺页抖动。
        TrimWorkingSet();

        string after = Summary();
        MfLog.Write($"mem: 手动释放 · 之前 {before / Mb}MB · 之后 {MemoryGovernor.ProcessBytes / Mb}MB");
        return after;
    }

    /// <summary>设置页上那行读数（随设置页的定时器刷新）：只报用户看得懂的三个数。
    /// GC 堆、PSI、水位是治理器的内部量，不进界面；需要它们时按日志口径读。</summary>
    public static string Summary()
    {
        MemorySnapshot snap = MemoryGovernor.Snapshot();
        long process = MemoryGovernor.ProcessBytes;
        string head = process > 0 ? $"占用 {process / Mb}MB" : $"已存 {snap.TotalBytes / Mb}MB";

        return $"{head} · 缓存 {snap.CacheBytes / Mb}MB · 可回收 {snap.ReclaimableBytes / Mb}MB";
    }

    /// <summary>
    /// 主 Frame 建好之后把页面池的上限接管过来。要早于任何一次导航——CacheSize 是"从此刻起"生效的，
    /// 晚设一步，之前导航过的页面就已经进了缓存。
    ///
    /// 说明：一级导航页钉的是 <c>NavigationCacheMode="Required"</c>，<b>CacheSize 对它们无效</b>；
    /// 这条只约束改成 Enabled 的详情页（关系列表 / 音乐详情 / 搜索 / 分享视频）。
    /// </summary>
    public static void AttachFrame(Frame frame)
    {
        _frame = frame;
        ApplyPageCacheSize();
    }

    /// <summary>
    /// 页面实例上限 = 档位给的「上限」，水位决定当下实际留几个（2026-11-11）：
    /// 省内存 0 / 均衡 1 / 宽松 3；水位 high 先让掉一半，severe 与压制期归 0。
    /// CacheSize 一减小，Frame 自己按 LRU 丢最久没访问的那一枚，不用另写一本账。
    ///
    /// 不做成硬性开关：预算那条 <c>clamp(Total − Reserve − anon, Min, Max)</c> 是动态的，
    /// 宽松档内存吃紧时也得退让，否则「给 4K 双管线留余量」反而会把页面实例钉死在内存里。
    /// 会话态（msToken / ttwid / uid）与连接池不归这里管——那不是可回收缓存，关掉纯亏。
    /// </summary>
    private static int DesiredPageCacheSize()
    {
        MemoryBudget budget = CurrentBudget();
        int cap = budget.PageLimit;

        if (cap == 0 || Environment.TickCount64 < _pagePoolSuppressedUntilMs)
        {
            return 0;
        }

        MemorySnapshot snap = MemoryGovernor.Snapshot();

        if (snap.Severe)
        {
            return 0;
        }

        // 有真实进程读数就看 HighBytes，没有才退回缓存口径（与 Watermark 同一判据）
        bool high = snap.ProcessBytes > 0
            ? snap.ProcessBytes > snap.HighBytes
            : snap.CacheBytes > snap.CacheHighBytes;
        return high ? Math.Max(0, cap - Math.Max(1, cap / 2)) : cap;
    }

    private static void ApplyPageCacheSize()
    {
        Frame? frame = _frame;
        if (frame is null)
        {
            return;
        }

        int size = DesiredPageCacheSize();
        if (frame.CacheSize != size)
        {
            frame.CacheSize = size;
            MfLog.Write($"mem: 页面池 CacheSize={size} · 水位 {MemoryGovernor.Snapshot().Watermark}"
                + "（只约束 Enabled 的详情页，一级页是 Required）");
        }
    }

    /// <summary>
    /// 换号 / 退出登录：池里那些 Enabled 详情页还挂着上一个号的名单，立刻丢空。
    /// 压两秒再让后台同步按新档位恢复，别同一拍又把旧页留住。
    /// </summary>
    public static void InvalidatePageCache()
    {
        CommentSnapshotCacheHub.BumpEpoch();   // 换号：评论快照里的赞态/删除钮属于上一个号，整代作废
        PageStateStore.BumpEpoch();            // 页状态缓存同样整代作废（列表与游标都属于上一个号）
        _pagePoolSuppressedUntilMs = Environment.TickCount64 + 2_000;
        Post(() =>
        {
            if (_frame is not null)
            {
                _frame.CacheSize = 0;
            }
        });
    }

    /// <summary>用户档位优先；<c>WDY_MEM_TIER</c> 是给对照实验留的覆盖口。</summary>
    private static MemoryBudget CurrentBudget()
    {
        MemoryBudget tier = SelectedBudget();
#if !HAS_UNO
        if (NativeStageBackend.Enabled) return tier.WithNativePressure();
#endif
        return tier;
    }

    private static MemoryBudget SelectedBudget()
    {
        string? overrideTier = Environment.GetEnvironmentVariable("WDY_MEM_TIER");
        if (!string.IsNullOrWhiteSpace(overrideTier))
        {
            return MemoryBudget.ForTier(overrideTier);
        }

        try
        {
            return App.Settings?.SelectedMemoryTier?.Budget ?? MemoryBudget.Balanced;
        }
        catch
        {
            return MemoryBudget.Balanced;
        }
    }

    /// <summary>
    /// 省内存档：只留<b>一条</b>播放管线。实测依据见 HANDOVER §90/§91——
    /// 一条视频约 6 个解码面（172MB），两条并排就是 12~19 个面（300MB+），
    /// 而 MF/DXGI 那批面**拆台也不还**，所以唯一的省法是「别开第二条」。
    ///
    /// 代价是换台不再秒切：幕外那页不再预装下一条，换过去时才装（靠幕布遮装载）。
    /// 只在最低档生效；档位在设置页一改，这个属性立刻跟着变。
    /// </summary>
    public static bool SinglePipeline
    {
        get
        {
            // 对照实验用：WDY_MEM_PIPELINE=single|dual 直接钉死，不看档位。
            // 存在的理由和 WDY_MEM_TIER 一样——量「一条管线 vs 两条」时不能让内容差异混进来。
            switch (Environment.GetEnvironmentVariable("WDY_MEM_PIPELINE")?.Trim().ToLowerInvariant())
            {
                case "single":
                    return true;
                case "dual":
                    return false;
            }

            try
            {
                return SelectedBudget().PageLimit == 0;
            }
            catch
            {
                return false;
            }
        }
    }


    /// <summary>每 2 秒把进程私有字节送进治理器：这是压力的唯一真实口径，见 MemoryGovernor.ReportProcess。</summary>
    private static void SampleProcess()
    {
        try
        {
            _process ??= Process.GetCurrentProcess();
            _process.Refresh();
            MemoryGovernor.ReportProcess(_process.PrivateMemorySize64);
        }
        catch
        {
            /* 读不到就维持上一次读数，治理器会退回记账口径 */
        }

        // 页面实例是最贵的那类缓存：每 2 秒按当下水位重算一次池上限，丢到 UI 线程落地。
        // severe 由 Critical 自己接管（它有 60 秒冷却与压制期），这里不去抢。
        Post(() => ApplyPageCacheSize());
    }

    private static void SampleUiLateness()
    {
        long now = Environment.TickCount64;
        long late = now - _expectedUiMs;
        _expectedUiMs = now + 250;

        // 超过 400ms 才算"卡了"：一次正常的布局/合成抖动不该记进压力账
        if (late > 400)
        {
            MemoryGovernor.NoteStall(MemoryStall.Ui, (int)Math.Min(late - 250, 5000));
        }
    }

    /// <summary>
    /// 严重档的最后手段（治理器每 60 秒最多叫一次；上一发无效会自动拉长到 10 分钟）：
    /// 页面池收到 0（放掉所有 Enabled 详情页）、强制一次全量 GC。
    ///
    /// **这里不做 EmptyWorkingSet**（2026-11-08 修）：它只把页挪到 standby，commit 一字节不降，
    /// 却会把任务管理器的「专用工作集」打到 20MB 再靠软缺页慢慢涨回 300MB——
    /// 用户看到的「到 500MB 就掉回 20MB」就是它，不是内存被回收了。§71 早就写过
    /// 「别把 EmptyWorkingSet 当解药」，§72 又把它塞进自动周期，是自相矛盾。
    /// 现在只在设置页「立即释放」按钮里手动做一次。
    /// </summary>
    private static void Critical()
    {
        long now = Environment.TickCount64;
        if (now - _lastCriticalMs < 1000)
        {
            return;   // 手动释放与治理器可能同一拍撞上，防一下重入
        }

        _lastCriticalMs = now;
        _pagePoolSuppressedUntilMs = now + 55_000;   // 比下面 60 秒的恢复定时器早一点，避免边界竞争
        MfLog.Write("mem: 严重档 · 清页面池 + 强制 GC · " + MemoryGovernor.Snapshot().ToLogLine());
        CommentSnapshotCacheHub.TrimAll();   // severe：评论快照一并清空（Trim 内按水位算到 cap=0）
        PageStateStore.TrimAll();            // severe：页状态缓存同样清空（cap=0）

        Post(() =>
        {
            if (_frame is not null && _frame.CacheSize != 0)
            {
                _frame.CacheSize = 0;
            }
        });

        try
        {
            // 大对象堆里全是我们自己的 1MB 块（块缓存、磁盘缓存待写队列、取流缓冲）：
            // 只做普通压缩的话，这些洞会一直留着；CompactOnce 让这一发 GC 顺手把它压实。
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: false, compacting: true);
        }
        catch
        {
            /* GC 失败不影响后面的页面池恢复 */
        }

        // 自动周期里不做工作集修剪：见本方法注释，那一刀只制造假象和软缺页。

        // 60 秒后把页面池恢复成档位值（这期间用户若改过档，ApplyFromSettings 会自己设一次）
        Post(() =>
        {
            DispatcherQueueTimer? timer = _ui?.CreateTimer();
            if (timer is null)
            {
                return;
            }

            timer.Interval = TimeSpan.FromSeconds(60);
            timer.IsRepeating = false;
            timer.Tick += (_, _) => ApplyPageCacheSize();
            timer.Start();
        });
    }

    private static long _lastSettleTrimMs;
    private static int _settleTrimInFlight;

    /// <summary>
    /// 空闲后让共享 D3D11 设备做一次 IDXGIDevice3::Trim（NVIDIA 驱动不会自动
    /// 把已释放的分配还给系统）。只在没有活播放器、私有仍 >320MB 且距上次 ≥20s
    /// 时后台做；native 里与 open/拆台用 lifecycle_mutex 串行，避免和新建
    /// renderer/decoder 撞驱动。不做 HeapCompact：实测会动到正在用的进程堆。
    /// </summary>
    private static void TrySettleTrim(MemorySnapshot snap)
    {
#if !HAS_UNO
        long now = Environment.TickCount64;
        if (snap.ProcessBytes < 320 * Mb)
        {
            return;
        }
        if (now - Interlocked.Read(ref _lastSettleTrimMs) < 20_000)
        {
            return;
        }
        if (Interlocked.Exchange(ref _settleTrimInFlight, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _lastSettleTrimMs, now);
        // 先把已经拆台、不在可视树上的舞台 presenter/交换链真正释放掉；
        // 这些页面可能还被 Frame 缓存，只靠 GC 收不掉它们的合成资源。
        Post(() => MfStageControl.ReleaseIdlePresenters());
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(150);
                using Process self = Process.GetCurrentProcess();
                long before = self.PrivateMemorySize64;
                // 大量 NativePlayerPresenter / SwapChainPanel / BitmapImage 包装是
                // 可达性为 0 的 WinRT RCW（gcroot 0 条根），但 GC 只看 40MB 托管堆、不看
                // 它们攥着的原生 XAML/合成内存，所以永远不会主动收；空闲时强制一轮
                // GC + 等终结器，再 Trim 共享设备。
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                NativePlayer.TrimSharedDevice();
                self.Refresh();
                long after = self.PrivateMemorySize64;
                MfLog.Write($"mem: 空闲收尾 {before / Mb}→{after / Mb}MB · gc+finalize+device-trim");
            }
            catch (Exception e)
            {
                MfLog.Write("mem: 共享设备 trim 失败 " + e.GetType().Name + " · " + e.Message);
            }
            finally
            {
                Volatile.Write(ref _settleTrimInFlight, 0);
            }
        });
#else
        _ = snap;
#endif
    }

    private static void TrimWorkingSet()
    {
#if !HAS_UNO
        try
        {
            EmptyWorkingSet(Process.GetCurrentProcess().Handle);
        }
        catch
        {
            /* 修剪失败不影响功能 */
        }
#endif
    }

#if !HAS_UNO
    [System.Runtime.InteropServices.DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);
#endif

    private static void Tick()
    {
        try
        {
            // 评论快照跟着档位/水位收：缓存挂在舞台上，Hub 只持弱引用（不把销毁的舞台钉住）。
            CommentSnapshotCacheHub.TrimAll();
            PageStateStore.TrimAll();
            MemoryGovernor.ReportManaged(GC.GetTotalMemory(forceFullCollection: false));

            // HeapSizeBytes 是 GC 已提交的堆（含空闲段与 LOH 洞），GetTotalMemory 只报活对象。
            // 两个一起送，日志才能把「私有 − 记账」的差值拆成 GC 侧和原生侧。
            GCMemoryInfo gcInfo = GC.GetGCMemoryInfo();
            MemoryGovernor.ReportGcHeap(gcInfo.HeapSizeBytes, gcInfo.FragmentedBytes);

            MemorySnapshot snap = MemoryGovernor.Snapshot();
            long now = Environment.TickCount64;

            TrySettleTrim(snap);

            // 60 秒一次把「非GC≈」按页类型拆开。放在 worthLogging 之前，
            // 免得心跳之外那些安静的拍把这一项一起跳过。
            if (VqEnabled && now - _lastVqMs >= VqIntervalMs)
            {
                _lastVqMs = now;
                SampleVq(snap.GcHeapBytes, snap.ProcessBytes);
            }

            // 30 秒一拍慢变量：长跑时看线程/句柄/GDI/USER 有没有跟着换台次数一起涨
            if (ExtEnabled && now - _lastExtMs >= ExtIntervalMs)
            {
                _lastExtMs = now;
                SampleExt(snap.ProcessBytes);
            }

            // 组成探针：托管/原生活对象/显存/喂给列表并排列出，长跑对斜率用
            if (now - _lastProbeMs >= ProbeIntervalMs)
            {
                _lastProbeMs = now;
                LogProbe(null);
            }

            bool worthLogging = Verbose
                || snap.Severe
                || snap.PressurePercent >= 5
                || _lastLoggedTotal < 0
                || Math.Abs(snap.ProcessBytes - _lastLoggedTotal) >= 8 * Mb
                || now - _lastLogMs >= HeartbeatMs;

            if (!worthLogging)
            {
                return;
            }

            _lastLoggedTotal = snap.ProcessBytes;
            _lastLogMs = now;
            MfLog.Write(snap.ToLogLine());
        }
        catch (Exception e)
        {
            MfLog.Write("mem: 采样失败 " + e.GetType().Name + " · " + e.Message);
        }
    }

    /// <summary>把「非GC≈」按页类型拆开落一行；Uno 档没有 kernel32 的 VirtualQueryEx，跳过。</summary>
    private static void SampleVq(long gcHeapBytes, long privateCommitBytes, string? tag = null)
    {
#if !HAS_UNO
        try
        {
            MfLog.Write(ProcessMemoryMap.ToLogLine(
                ProcessMemoryMap.Sample(), gcHeapBytes, privateCommitBytes, tag));
        }
        catch (Exception e)
        {
            MfLog.Write("vq: 采样失败 " + e.GetType().Name + " · " + e.Message);
        }
#else
        _ = gcHeapBytes;
        _ = privateCommitBytes;
        _ = tag;
#endif
    }

    /// <summary>
    /// 立刻采一拍 vq，不等 <see cref="VqIntervalMs"/>。<c>tag</c> 会写进行首（<c>vq[换台3]:</c>），
    /// 用来把「哪一次换台」和「那一刻的地址空间长什么样」钉在一起——周期性采样对不上换台的节拍。
    /// </summary>
    public static void SampleVqNow(string tag)
    {
        if (!VqEnabled)
        {
            return;
        }

        try
        {
            MemorySnapshot snap = MemoryGovernor.Snapshot();
            _lastVqMs = Environment.TickCount64;
            SampleVq(snap.GcHeapBytes, snap.ProcessBytes, tag);
            LogProbe(tag);
        }
        catch (Exception e)
        {
            MfLog.Write("vq: 即时采样失败 " + e.GetType().Name + " · " + e.Message);
        }
    }

    /// <summary>
    /// 组成探针：一行把「进程私有 / GC 堆 / 自记账缓存 / 显存 / 托管句柄 / 各层计数 / 原生活对象」摊开。
    /// <c>tag</c> 为空＝周期拍；换台时由 <see cref="SampleVqNow"/> 带 <c>换台N</c> 标签各拍一次。
    /// 长跑看斜率：哪一项与私有字节同斜率，泄漏就在哪一层（托管列表/包装句柄/原生播放核/显存）。
    /// </summary>
    private static void LogProbe(string? tag)
    {
        try
        {
            MemorySnapshot snap = MemoryGovernor.Snapshot();
            var sb = new StringBuilder(256);
            sb.Append(tag is null ? "probe:" : $"probe[{tag}]:");
            sb.Append(" 私有 ").Append(snap.ProcessBytes / Mb).Append("MB");
            sb.Append(" · GC堆 ").Append(snap.GcHeapBytes / Mb).Append("MB(活 ")
              .Append(snap.ManagedBytes / Mb).Append("MB)");
            sb.Append(" · 缓存 ").Append(snap.CacheBytes / Mb).Append("MB");
#if !HAS_UNO
            sb.Append(" · 显存 ");
            if (GpuMemory.UsageMb() is { } gpu)
            {
                sb.Append("专用").Append(gpu.DedicatedMb).Append("MB/共享").Append(gpu.SharedMb).Append("MB");
            }
            else
            {
                sb.Append("n/a");
            }
            sb.Append(" · 托管句柄 ").Append(NativePlayer.LiveHandles);
            sb.Append(" · img缓存 ").Append(ImageDiskCache.MemoryBytes / 1024).Append("KB");
#endif
            string managed = MemoryProbe.Snapshot();
            if (managed.Length != 0)
            {
                sb.Append(" · ").Append(managed);
            }
#if !HAS_UNO
            string native = NativePlayer.NativeStats();
            if (native.Length != 0)
            {
                sb.Append(" · native[").Append(native).Append(']');
            }
#endif
            MfLog.Write(sb.ToString());
        }
        catch (Exception e)
        {
            MfLog.Write("probe: 采样失败 " + e.GetType().Name + " · " + e.Message);
        }
    }

    /// <summary>
    /// 慢变量一行：线程 / 句柄 / GDI / USER / 工作集。长跑看斜率用——
    /// 「只增不减」才算泄漏，数量稳住说明那几样只是缓存。
    /// </summary>
    private static void SampleExt(long privateBytes)
    {
#if !HAS_UNO
        try
        {
            MfLog.Write(ProcessStat.ToLogLine(ProcessStat.Sample(), privateBytes));
        }
        catch (Exception e)
        {
            MfLog.Write("ext: 采样失败 " + e.GetType().Name + " · " + e.Message);
        }
#else
        _ = privateBytes;
#endif
    }

    /// <summary>
    /// 交给治理器的投递口：后台线程把 UI 亲和的回收动作丢过来，这里只排队不等结果。
    /// 队列关闭期间仍可能执行之前接收的回调，执行前再检查一次。
    /// </summary>
    private static void Post(Action action)
    {
        DispatcherQueue? ui = _ui;
        if (_shuttingDown) return;
        if (ui is null || ui.HasThreadAccess)
        {
            // 已经在 UI 线程上（例如设置页直接调 Charge）就不必绕一圈队列
            action();
            return;
        }

        ui.TryEnqueue(() =>
        {
            if (!_shuttingDown) action();
        });
    }
}
