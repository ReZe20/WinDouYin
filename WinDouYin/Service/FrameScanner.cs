#if HAS_UNO
namespace WinDouYin.Service;

/// <summary>
/// Uno 档没有 ANGLE/D3D11 出画口，这一档后台抓帧整体不编；
/// 同形状空壳让共享代码（推荐页）过类型检查，行为等价于「永远没有幕布帧」。
/// </summary>
public sealed class FrameScanner : IDisposable
{
    public event Action<CurtainFrame>? FrameReady { add { } remove { } }

    public bool TryTake(string itemId, out CurtainFrame? frame)
    {
        frame = null;
        return false;
    }

    public void Request(string itemId, string url, double startSeconds = 0) { }

    public void RequestFirst(string itemId, string url, double startSeconds = 0) { }

    public void RequestBatch(IReadOnlyList<(string ItemId, string Url, double StartSeconds)> items) { }

    public void Cancel() { }

    public void Dispose() { }
}
#else
using System;
using System.Diagnostics;
using System.Threading;
using Microsoft.UI.Dispatching;
using WinDouYin.Controls;
using WinDouYin.Mpv;

namespace WinDouYin.Service;

/// <summary>
/// 幕布帧扫描器：**一条**后台解码管线，串行地把「接下来要看的那几条」的第一帧抓成小位图。
///
/// 与「多开一页舞台」的区别在内存：一条完整管线（mpv 会话 + 交换链 + 解码面 + 缓存）约 60~90MB，
/// 而一帧 480 宽的位图只有 0.5MB。代价是串行——单条约 300~800ms，所以它只负责「提前一点点」，
/// 用户连滑时永远追不上，追不上就退化成黑幕，不能拿它当同步机制。
///
/// 优先级铁律：扫描器永远给前台让路。请求是可取消的（<see cref="Cancel"/> 一响，正在解的那条
/// 立刻 `stop`），并且同一时刻只有一条在飞——第二条管线已经在跟台上那条抢带宽了，再多就是灾难。
/// </summary>
public sealed class FrameScanner : IDisposable
{
    /// <summary>幕布帧宽。480 宽在视频区内看不出与全分辨率的差别，内存差一个数量级。</summary>
    private const int GrabWidth = 480;

    /// <summary>帧缓存条数：均衡档铺 4 张、宽松档 6 张，再留一点余量给往回滚。</summary>
    private const int MaxCached = 8;

    /// <summary>
    /// 单条预算。超过就当这条抓不到——用户已经在等下一格了，不能无限挂着。
    /// 实测 3s 会漏掉 moov 在尾部的长片（要两个来回才出首帧），4.5s 才稳定。
    /// </summary>
    private static readonly TimeSpan PerItemBudget = TimeSpan.FromMilliseconds(4500);

    /// <summary>第一条还要现建 mpv 会话与 EGL 上下文，给宽一点，否则冷启动必超时。</summary>
    private static readonly TimeSpan FirstItemBudget = TimeSpan.FromMilliseconds(6000);

    private readonly object _gate = new();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly Dictionary<string, CurtainFrame> _cache = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];

    private readonly Queue<ScanJob> _queue = new();
    private readonly HashSet<string> _queued = new(StringComparer.Ordinal);

    private long _generation;
    private Thread? _worker;

    /// <summary>
    /// 所有 EGL / D3D11 调用都必须在 UI 线程上做：ANGLE 的 display 与 device 是全进程共用的，
    /// 出画口就在 UI 线程上用它。后台线程一旦自己也 makeCurrent / 建上下文，
    /// 实测两处都会崩——先是 mpv render（TryDrawCore），后来连 UI 线程的 eglMakeCurrent 也 AV。
    /// 解码与等待留在后台线程，只有「碰 GL/D3D 的那几行」跳上来。
    /// </summary>
    private readonly DispatcherQueue _ui;
    private volatile bool _disposed;
    private bool _warmed;

    public FrameScanner(DispatcherQueue ui)
    {
        _ui = ui;
    }

    /// <summary>帧好了。**在工作线程上抛**，订阅方自己封送回 UI 线程。</summary>
    public event Action<CurtainFrame>? FrameReady;

    /// <summary>
    /// 把一段碰显卡的活儿搬到 UI 线程同步执行。后台线程等它做完再继续——
    /// 一次 hop 只有一次 makeCurrent + 一次 render，代价在毫秒级。
    /// </summary>
    private bool RunOnUi(Action work, TimeSpan timeout)
    {
        if (_ui.HasThreadAccess)
        {
            work();
            return true;
        }

        using var done = new ManualResetEventSlim(false);
        if (!_ui.TryEnqueue(() =>
            {
                try
                {
                    work();
                }
                catch (Exception e)
                {
                    MfLog.Write("幕布: UI 侧抓帧动作抛了 " + e.GetType().Name + " · " + e.Message);
                }
                finally
                {
                    done.Set();
                }
            }))
        {
            return false;
        }

        return done.Wait(timeout);
    }

    public bool TryTake(string itemId, out CurtainFrame? frame)
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(itemId, out frame))
            {
                _order.Remove(itemId);
                _order.Add(itemId);
                return true;
            }
        }

        frame = null;
        return false;
    }

    /// <summary>排到队尾（预扫用：先近后远）。命中缓存或已在队里就什么都不做。</summary>
    public void Request(string itemId, string url, double startSeconds = 0)
    {
        if (_disposed || itemId.Length == 0 || url.Length == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_cache.ContainsKey(itemId) || !_queued.Add(itemId))
            {
                return;
            }

            _queue.Enqueue(new ScanJob(itemId, url, startSeconds, _generation));
        }

        EnsureWorker();
        Wake();
    }

    /// <summary>插到队首：换台/拖拽预览要的那一条先抓，别排在预扫的四条后面。</summary>
    public void RequestFirst(string itemId, string url, double startSeconds = 0)
    {
        if (_disposed || itemId.Length == 0 || url.Length == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_cache.ContainsKey(itemId) || _queued.Contains(itemId))
            {
                return;
            }

            ScanJob[] rest = _queue.ToArray();
            _queue.Clear();
            _queued.Clear();
            _queue.Enqueue(new ScanJob(itemId, url, startSeconds, _generation));
            _queued.Add(itemId);
            foreach (ScanJob job in rest)
            {
                _queue.Enqueue(job);
                _queued.Add(job.ItemId);
            }
        }

        EnsureWorker();
        Wake();
    }

    /// <summary>
    /// 整批替换：预扫「往下 N 条」用。在飞那一条作废（代次 +1），队列按给的顺序重排——
    /// 用户已经滑到新位置，旧顺序里排在前面的是过期目标。
    /// </summary>
    public void RequestBatch(IReadOnlyList<(string ItemId, string Url, double StartSeconds)> items)
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            _queue.Clear();
            _queued.Clear();
            _generation++;
            foreach ((string id, string url, double start) in items)
            {
                if (id.Length == 0 || url.Length == 0 || _cache.ContainsKey(id) || !_queued.Add(id))
                {
                    continue;
                }

                _queue.Enqueue(new ScanJob(id, url, start, _generation));
            }
        }

        EnsureWorker();
        Wake();
    }

    /// <summary>清空队列并让在飞的那条作废（换台、离场、连滑时都该调）。</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            _queue.Clear();
            _queued.Clear();
            _generation++;
        }
    }

    private void Wake()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // 已经在有人在等了：它取走时会看到最新队列
        }
    }

    private void EnsureWorker()
    {
        if (_worker is not null)
        {
            return;
        }

        _worker = new Thread(Worker)
        {
            IsBackground = true,
            Name = "frame-scanner",
        };
        _worker.Start();
    }

    private void Worker()
    {
        MpvClient? client = null;
        MpvOffscreenGrabber? grabber = null;

        // 队列一空就把会话还回去：空闲时不值得为「也许下一批」占着一条 mpv 解码器
        // （实测那一条常驻 60~160MB，而四张帧位图加起来才 2MB）。下一批再建，代价约 0.2s。
        void ReleaseSession()
        {
            if (grabber is not null)
            {
                RunOnUi(grabber.Dispose, TimeSpan.FromSeconds(5));
                grabber = null;
            }

            client?.Dispose();
            client = null;
        }

        try
        {
            while (!_disposed)
            {
                _signal.Wait();
                if (_disposed)
                {
                    break;
                }

                while (!_disposed)
                {
                    ScanJob? job;
                    lock (_gate)
                    {
                        if (_queue.Count == 0)
                        {
                            break;
                        }

                        job = _queue.Dequeue();
                        _queued.Remove(job.ItemId);
                    }

                    if (job.Generation != Volatile.Read(ref _generation))
                    {
                        continue;   // 这一批已经作废
                    }

                    try
                    {
                        if (client is null)
                        {
                            long t0 = Environment.TickCount64;
                            client = CreateClient();
                            long cost = Environment.TickCount64 - t0;
                            if (cost >= 30)
                            {
                                MfLog.Write($"幕布: 扫描会话建 client 用了 {cost}ms");
                            }
                        }

                        grabber ??= new MpvOffscreenGrabber();
                        if (Scan(client, grabber, job, job.Generation) is { } frame)
                        {
                            Publish(frame);
                        }
                    }
                    catch (Exception e)
                    {
                        // 扫描纯属优化：它自己出任何岔子都不许影响播放，记一行就够。
                        MfLog.Write("幕布: 抓帧失败 " + e.GetType().Name + " · " + e.Message);
                    }
                }

                // 队列空了也**不拆会话**：重建 = 新 mpv core + 新 EGL 上下文，实测每次要
                // 150~200ms，正好卡在起播那一秒。空闲时它只是停着，解码面已经还回去了。
            }
        }
        finally
        {
            ReleaseSession();
        }
    }

    private CurtainFrame? Scan(MpvClient client, MpvOffscreenGrabber grabber, ScanJob job, long generation)
    {
        // 第一条要现建 mpv 会话与 EGL 上下文，预算给宽一点；之后每条都只等网络与解码。
        TimeSpan budget = _warmed ? PerItemBudget : FirstItemBudget;

        // 先把 render context 建好再装载：`vo=libmpv` 下没有它，第一次 loadfile 会直接失败
        // （实测：进程里第一条永远 Error，第二条才正常）。这一段碰 EGL，得在 UI 线程做。
        bool sessionOk = false;
        string sessionError = string.Empty;
        RunOnUi(() => sessionOk = grabber.EnsureSession(client, GrabWidth, 270, out sessionError), TimeSpan.FromSeconds(6));
        if (!sessionOk)
        {
            MfLog.Write("幕布: 抓帧会话没建起来 · " + sessionError);
            return null;
        }

        // 起播着开、抓完立刻 stop：暂停态下得靠 frame-step 逼出一帧，冷启动时那一发
        // 经常落在 restart 中间被吞掉（实测第一条必超时）。起播让帧自然来，判定更稳。
        client.Open(job.Url, job.StartSeconds);
        var clock = Stopwatch.StartNew();

        while (clock.Elapsed < budget)
        {
            if (_disposed || Volatile.Read(ref _generation) != generation)
            {
                client.Stop();
                return null;
            }

            // 画面尺寸要等解码器起来才有；FBO 按视频自身比例建，抓出来的位图才没有内建黑边
            // （有黑边的话，幕布再套一层 Uniform 就会变成「四周两圈黑」）。
            int vw = (int)client.Snapshot.VideoWidth;
            int vh = (int)client.Snapshot.VideoHeight;
            int height = vw > 0 && vh > 0
                ? Math.Clamp((int)Math.Round(GrabWidth * (double)vh / vw), 90, 960)
                : 270;

            bool prepared = false;
            bool drew = false;
            bool hadUpdate = false;
            string prepareError = string.Empty;

            // 建 FBO 与出画都在 UI 线程（ANGLE display 是出画口在用，跨线程会崩）
            RunOnUi(() =>
            {
                prepared = grabber.TryPrepare(GrabWidth, height, out prepareError) ||
                           grabber.IsPrepared(GrabWidth, height);
                if (prepared)
                {
                    drew = grabber.TryDraw(client, out hadUpdate);
                }
            }, TimeSpan.FromSeconds(3));

            if (!prepared)
            {
                MfLog.Write("幕布: 抓帧上下文没建起来 · " + prepareError);
                client.Stop();
                return null;
            }

            // 换源后 GL 那边可能还留着上一条的帧：先消费、不读回；只有「这次真的画了新帧」
            // 且「这一轮装载已经就绪」同时成立，才认为纹理里是当前文件的画面。
            if (drew && hadUpdate && MpvFrameGate.IsCurrentFileReady(client))
            {
                byte[]? pixels = null;
                RunOnUi(() => pixels = grabber.ReadBack(), TimeSpan.FromSeconds(3));
                if (pixels is not null && vw > 0 && vh > 0)
                {
                    _warmed = true;   // 冷启动只宽待一次；之后再失败就该按短预算收手
                    client.Stop();    // 抓到就放掉解码器，别让它在后台继续跑
                    return new CurtainFrame
                    {
                        ItemId = job.ItemId,
                        Url = job.Url,
                        Pixels = pixels,
                        GrabWidth = GrabWidth,
                        GrabHeight = height,
                        VideoWidth = vw,
                        VideoHeight = vh,
                        Position = TimeSpan.FromSeconds(job.StartSeconds),
                    };
                }
            }

            Thread.Sleep(5);
        }

        MfLog.Write($"幕布: 抓帧超时 {budget.TotalMilliseconds:F0}ms · {UrlStub(job.Url)}");
        client.Stop();
        return null;
    }

    private void Publish(CurtainFrame frame)
    {
        lock (_gate)
        {
            if (_cache.Count >= MaxCached && _order.Count > 0)
            {
                string oldest = _order[0];
                _order.RemoveAt(0);
                _cache.Remove(oldest);
            }

            _cache[frame.ItemId] = frame;
            _order.Remove(frame.ItemId);
            _order.Add(frame.ItemId);
        }

        // 缓存的字节数一起打出来：这一层是纯托管数组，压在进程私有字节里，得能一眼看到价钱
        int count;
        long bytes;
        lock (_gate)
        {
            count = _cache.Count;
            bytes = 0;
            foreach (CurtainFrame cached in _cache.Values)
            {
                bytes += cached.Pixels.Length;
            }
        }

        MfLog.Write($"幕布: 抓到首帧 · {frame.GrabWidth}x{frame.GrabHeight} ← {frame.VideoWidth}x{frame.VideoHeight} · 缓存 {count} 张 {(bytes / 1048576.0):F1}MB · {UrlStub(frame.Url)}");
        FrameReady?.Invoke(frame);
    }

    private static MpvClient CreateClient() => new(MpvOptions.Headless(audio: false, video: true)
        // **软解，而且必须软解**。2026-11-26 又试了一次硬解（d3d11va + d3d11-egl 互操作）：
        // 即使所有 GL/D3D 调用都已经回到 UI 线程，切一次台进程就原生崩掉（事件日志里连托管
        // 异常都没有）。两套 mpv 会话在同一张 ANGLE device 上同时走硬件互操作这条路走不通，
        // 所以扫描器只能软解；它的 CPU 影响靠「延后 2 秒 + 单线程 + 跳去块滤波」压。
        .Set("hwdec", "no")
        // 软解本来就是「让出 GPU」，但不能把前台那条的 CPU 也抢了：
        // 单线程 + 跳过去块滤波/快速解码，对一张 480 宽的缩略图看不出差别，
        // 对正在播放的那条却是「卡 150~200ms」与「不卡」的差别（实测出画卡顿行）。
        .Set("vd-lavc-threads", "1")
        .Set("vd-lavc-fast", "yes")
        .Set("vd-lavc-skiploopfilter", "all")
        .Set("demuxer-readahead-secs", "1")
        .Set("aid", "no")
        // 只要首帧：缓存压到最小，否则 6 条扫描就是 6 份 64MiB
        .Set("demuxer-max-bytes", "8MiB")
        .Set("demuxer-max-back-bytes", "2MiB")
        .Set("user-agent", MediaHttp.UserAgent)
        .Set("http-header-fields", $"Referer: {MediaHttp.Origin}"));

    private static string UrlStub(string url)
    {
        int cut = url.IndexOf('?', StringComparison.Ordinal);
        string bare = cut > 0 ? url[..cut] : url;
        if (bare.Length > 44)
        {
            bare = "…" + bare[(bare.Length - 44)..];
        }

        int id = url.IndexOf("video_id=", StringComparison.Ordinal);
        if (id < 0)
        {
            return bare;
        }

        int start = id + "video_id=".Length;
        int end = url.IndexOf('&', start);
        return bare + "?" + (end > start ? url[start..end] : url[start..]);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
        }

        // UI 线程上来 Dispose 时不能等：worker 可能正等着它跑一段 GL 动作（互相等死）。
        if (!_ui.HasThreadAccess && !(_worker?.Join(TimeSpan.FromSeconds(3)) ?? true))
        {
            MfLog.Write("幕布: 扫描线程 3 秒没退出（继续走后台，进程退出时回收）");
        }

        _signal.Dispose();
    }

    private sealed record ScanJob(string ItemId, string Url, double StartSeconds, long Generation);
}
#endif
