namespace WinDouYin;

/// <summary>
/// 取流的现场账：块数、字节数、在飞请求、最近一次完成距今多久。
///
/// 存在的理由是一条一直查不动的现场问题——「显示加载中，但任务管理器里看不到网络占用」。
/// 那句话本身没法证伪：加载圈由播放器状态驱动（Opening/Buffering），而"有没有在取数"
/// 只有取流层自己知道。两边一对不上，就是两种完全不同的病：
///   · 状态在 Opening/Buffering，而这里的"最近完成"已经十几秒没动、在飞也是 0
///     → 连接建起来却不再回字节（停摆），读线程被钉死，界面只能一直转；
///   · 状态在 Buffering，而这里一直在进字节
///     → 数据不缺，饿的是解码/呈现那条链，跟网络无关。
/// 所以这里只记账，不做决策：判据留给装载看门狗（MfStageControl.OnLoadWatchTick），
/// 它把这份账连同播放器状态一起写进 mf.log。
///
/// 计数器都是进程级：同一时刻只有一条流在播，跨流的累计值不影响"什么时候安静下来"这个判据。
/// </summary>
internal static class NetTrace
{
    private static long _bytes;
    private static long _blocks;
    private static long _failures;
    private static int _inflight;
    private static long _lastDoneMs = -1;
    private static long _lastCostMs;
    private static long _lastBytes;

    /// <summary>一次取数开始：在飞 +1。必须与 <see cref="Done"/> / <see cref="Fail"/> 配对。</summary>
    public static void Begin() => Interlocked.Increment(ref _inflight);

    public static void Done(int bytes, long costMs)
    {
        Interlocked.Increment(ref _blocks);
        Interlocked.Add(ref _bytes, bytes);
        Interlocked.Exchange(ref _lastCostMs, costMs);
        Interlocked.Exchange(ref _lastBytes, bytes);
        Interlocked.Exchange(ref _lastDoneMs, Environment.TickCount64);
        Interlocked.Decrement(ref _inflight);
    }

    public static void Fail(long costMs)
    {
        Interlocked.Increment(ref _failures);
        Interlocked.Exchange(ref _lastCostMs, costMs);
        Interlocked.Exchange(ref _lastDoneMs, Environment.TickCount64);
        Interlocked.Decrement(ref _inflight);
    }

    /// <summary>累计取到多少块（含预取）。真机上看"追不追得上播放"就靠这两个数。</summary>
    public static long Blocks => Interlocked.Read(ref _blocks);

    /// <summary>累计取到多少字节。</summary>
    public static long Bytes => Interlocked.Read(ref _bytes);

    /// <summary>最近 <paramref name="windowMs"/> 毫秒里既没有在飞的请求、也没有完成的块。</summary>
    public static bool Quiet(int windowMs)
    {
        if (Volatile.Read(ref _inflight) > 0)
        {
            return false;
        }

        long last = Interlocked.Read(ref _lastDoneMs);
        return last < 0 || Environment.TickCount64 - last >= windowMs;
    }

    /// <summary>一行人话，直接进日志。</summary>
    public static string Snapshot()
    {
        long blocks = Interlocked.Read(ref _blocks);
        long bytes = Interlocked.Read(ref _bytes);
        long last = Interlocked.Read(ref _lastDoneMs);
        string idle = last < 0
            ? "从未取数"
            : $"最近完成 {(Environment.TickCount64 - last) / 1000.0:F1}s 前";

        return $"网络 块 {blocks} · {bytes / 1048576.0:F1}MB · 失败 {Interlocked.Read(ref _failures)}"
            + $" · 在飞 {Volatile.Read(ref _inflight)} · {idle}"
            + $" · 末拍 {Interlocked.Read(ref _lastCostMs)}ms/{Interlocked.Read(ref _lastBytes) / 1024}KB";
    }
}
