using WinDouYin.Contracts;
using WinDouYin.Memory;
using WinDouYin.Service;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace WinDouYin;

/// <summary>
/// 按 Range 分段取流的只读随机访问流：Media Foundation 要 seek，WinRT 自带的 HTTP 流在非打包桌面进程里用不了，
/// 所以自己拿 HttpClient 拼。带浏览器 UA/Referer；/play/ 那条地址会先 302 再出 206，交给 HttpClient 自动跟随。
/// 长度不单独探测（多一发请求），从首个分段响应的 Content-Range 里顺带拿。
/// 取数全程按 1MB 对齐块走，并经过 <see cref="MediaCache"/>：同一地址在本会话内重开（回看、切回）直接命中内存，不再碰网络。
///
/// 异步段一律 ConfigureAwait(false)：这条流的调用方可能是 UI 线程（装载），但网络续体绝不该弹回 UI——
/// 首块的 1MB 落在哪个线程上读，就是哪个线程在等磁盘/网络。
/// </summary>
internal sealed partial class HttpRangeStream : Stream
{
    // 媒体面单独一条客户端：代理按范畴挂，跟 API 那条互不牵连。
    // Lazy 保证读到的永远是 Configure 之后的配置（首次取流才实例化）。
    private static readonly Lazy<HttpClient> HttpLazy = new(static () =>
        new HttpClient(new HttpClientHandler
        {
            Proxy = ProxyConfig.For(ProxyConfig.ScopeMedia),
        }));

    private static HttpClient Http => HttpLazy.Value;

    private readonly string _url;

    // 跨进程认人用的键：整条地址每次播放都会换签名/节点，只有 /video/tos/… 对象后缀不变
    private readonly string _diskKey;
    private readonly Lock _gate = new();

    // Media Foundation 会从自己的线程上同时喂视频与音频解码器，读取与 seek 必须串行，
    // 否则偶发的"读数错位"会在播放中途表现为 DecodingError。
    // 工作缓冲整条流只租一根、Dispose 时归还：原来每次补取都 new 一根 1MB，一条视频就是几百次大对象分配
    private readonly byte[] _chunk = MediaCache.RentBuffer();
    private long _length = -1;
    private long _chunkStart = -1;
    private int _chunkLength;
    private long _position;

    // 出过一次事就彻底收手：解码器还在轮询读数，再抛第二次就是第二次存根异常
    private bool _dead;
    private string _deadReason = string.Empty;
    private bool _released;

    /// <summary>
    /// 一次取块的"没数据就放弃"时限：每读到一次字节就往后推，只罚真正停摆的连接。
    ///
    /// 没有这道线时，CDN 偶发某条连接建起来却不再回字节，这里的读就会一直挂着——
    /// 挂的是 Media Foundation 的读线程 / 软解的 Source Reader 线程，界面那枚加载圈于是永远转，
    /// 任务管理器里却看不到任何流量（正是"显示加载中但没有网络占用"）。10 秒对 1MB 的分段足够宽松，
    /// 真慢的链路会被正常续期，只有彻底没动静的才判死。
    /// </summary>
    private static readonly int IdleTimeoutMs = EnvMs("WDY_NET_IDLE_MS", 10_000);

    /// <summary>
    /// 等待取块的余量：异步那一发本身会在 <see cref="IdleTimeoutMs"/> 到期时抛出，
    /// 这里再给几秒收场时间。超过就说明连取消都没生效，只能放弃这一次等待（不能把线程也搭进去）。
    /// </summary>
    private const int AbortGraceMs = 3_000;

    /// <summary>首块的时限更紧：它挡在起播前面，慢到这一步不如早点回退整段落地。</summary>
    private static readonly int PrimeTimeoutMs = EnvMs("WDY_NET_PRIME_MS", 10_000);

    // 读前向同一时刻只允许一根链在跑：视频与音频两条读线程都在填块，不然会各发一份重复请求
    private int _warmBusy;

    /// <summary>
    /// 正在被某条连接取着的块。4K 单连接实测只给到 ~285KB/s，恰好等于播放码率——
    /// 这种时候"同一条块被两条连接各取一遍"不是浪费一点带宽，而是把本来就不够的带宽再对折。
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> _fetching = new();

    /// <summary>
    /// 读前向一次垫几块：6 块 ≈ 6 秒 4K 素材（1MB 一块按 285KB/s 要 3.5 秒才到手）。
    /// 真机上可以现场调：<c>WDY_WARM_DEPTH</c>。
    /// </summary>
    private static readonly int WarmDepth = EnvInt("WDY_WARM_DEPTH", 6, 1, 24);

    /// <summary>
    /// 读前向的并发连接数。抖音 CDN 对单条连接限速（4K 实测 1MB 要 3.5~3.8 秒 ≈ 285KB/s），
    /// 而 2160P 这条流本身就要 284KB/s —— 一条连接等于"刚好 1× 实时"，永远攒不下缓冲，
    /// 于是每隔十几秒就 Buffering 一次。并发三条把总带宽抬上去，缓冲才攒得住。
    /// </summary>
    private static readonly int WarmParallel = EnvInt("WDY_WARM_PARALLEL", 3, 1, 8);

    /// <summary>等别人（预取链）把这一块取回来最多等多久；等不到就自己另开一条，绝不把解码线程挂住。</summary>
    private const int WarmWaitMs = 1500;

    private static int EnvInt(string name, int fallback, int min, int max)
    {
        string? raw = Environment.GetEnvironmentVariable(name);
        return int.TryParse(raw, out int value) ? Math.Clamp(value, min, max) : fallback;
    }

    public HttpRangeStream(string url)
    {
        _url = url;
        _diskKey = VideoDiskCache.KeyOf(url);

        // 每开一条播放流就有一根 1MB 工作缓冲长期占着（到 Dispose 才还）。
        // 它属于块缓存区：预取那些临时租用不算账（进出都在同一段代码里，峰值由并发数封顶），
        // 但这条常驻的必须记——两条舞台各一条，4K 双管线时它就是 2MB。
        MemoryGovernor.Charge(MemoryZone.Block, _chunk.Length);
    }

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length
    {
        get
        {
            try
            {
                lock (_gate)
                {
                    return _dead ? SafeLength() : LengthCore();
                }
            }
            catch (Exception ex)
            {
                MarkDead(ex);
                return 0;
            }
        }
    }

    public override long Position
    {
        get
        {
            lock (_gate)
            {
                return _position;
            }
        }

        set
        {
            lock (_gate)
            {
                _position = value;
            }
        }
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        try
        {
            lock (_gate)
            {
                if (!_dead)
                {
                    _position = origin switch
                    {
                        SeekOrigin.Begin => offset,
                        SeekOrigin.Current => _position + offset,
                        SeekOrigin.End => LengthCore() + offset,
                        _ => _position,
                    };
                }

                return _position;
            }
        }
        catch (Exception ex)
        {
            MarkDead(ex);
            return _position;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        try
        {
            lock (_gate)
            {
                if (_dead || _position >= LengthCore())
                {
                    return 0;
                }

                long inChunk = _position - _chunkStart;
                if (_chunkStart < 0 || inChunk < 0 || inChunk >= _chunkLength)
                {
                    FillChunk(_position);
                    inChunk = _position - _chunkStart;
                }

                int taken = Math.Min(count, _chunkLength - (int)inChunk);
                Array.Copy(_chunk, inChunk, buffer, offset, taken);
                _position += taken;
                return taken;
            }
        }
        catch (Exception ex)
        {
            MarkDead(ex);
            return 0;
        }
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        // 流适配器回收我们时（换台收尾、GC 兜底），MF 那边很可能还有一读在路上：标记死透，之后一律按 EOF 回
        // 归还工作缓冲要在同一把锁里排队：判死之后没人再碰 _chunk，才敢把它交回池子。
        // 一根数组只能交回去一次——Close 和 Dispose 走的是同一条路，重复入池会让池子把同一根数组租给两家
        bool release;
        lock (_gate)
        {
            _dead = true;
            release = !_released;
            _released = true;
        }

        if (release)
        {
            MediaCache.ReturnBuffer(_chunk);
            MemoryGovernor.Release(MemoryZone.Block, _chunk.Length);
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// 这几处重写是 Media Foundation 在它自己的线程上、隔着 WinRT 边界调进来的，
    /// 异常抛出去就是一次 0xC000027B 存根异常，进程当场没——所以这条路上只许认输不许抛：
    /// 认一次失败，此后一律按 EOF 收，让解码器自己走 MediaFailed。
    /// </summary>
    private void MarkDead(Exception ex)
    {
        // 只在第一次判死时记一行：之后的每次读都会再进来，重复记只会把日志淹没
        bool first = !_dead;
        _dead = true;
        if (first)
        {
            _deadReason = ex.GetType().Name + " · " + ex.Message;
            MfLog.Write($"net: 流判死（此后按 EOF 收）{_deadReason} · 位置 {_position / 1048576.0:F1}MB · {UrlStub()}");
        }

        System.Diagnostics.Debug.WriteLine("[HttpRangeStream] 取数失败，按 EOF 收：" + ex.Message + " | " + _url);
    }

    /// <summary>
    /// 看门狗用：这一行同时回答"流死没死"和"读到哪儿了"。
    ///
    /// 刻意不取 <see cref="_gate"/>：这条是在 UI 线程的看门狗里调的，而取数线程很可能正持着那把锁
    /// 卡在一个停摆的连接上——为了打一行诊断把界面也一起锁住，正是要查的毛病本身。
    /// 这几个字段都是 64 位对齐读，最坏的结果是某次读数差一拍。
    /// </summary>
    internal string Describe()
    {
        string pos = (_position / 1048576.0).ToString("F1") + "MB";
        string len = _length < 0 ? "未知" : (_length / 1048576.0).ToString("F1") + "MB";
        string chunk = _chunkStart < 0 ? "无" : (_chunkStart / MediaCache.BlockSize).ToString() + " 块 " + _chunkLength + "B";
        return _dead
            ? $"流已判死（{_deadReason}）· 位置 {pos}"
            : $"流 位置 {pos} / 总长 {len} · 当前块 {chunk}";
    }

    /// <summary>去掉签名参数，日志里只留能认人的那截（整条签名地址既长又每次换）。</summary>
    private string UrlStub()
    {
        int cut = _url.IndexOf('?');
        return cut > 0 ? _url[..cut] : _url;
    }

    private static int EnvMs(string name, int fallback)
    {
        string? raw = Environment.GetEnvironmentVariable(name);
        return int.TryParse(raw, out int ms) && ms >= 1000 ? ms : fallback;
    }

    /// <summary>已经死了就没法再去探长度，能给多少报多少。</summary>
    private long SafeLength() => _length < 0 ? 0 : _length;

    /// <summary>
    /// 整段下载到指定文件（右键菜单「保存视频」用）：同一套 UA/Referer，但**不带 Range**，
    /// 让服务端直接给完整 200。失败或取消时删掉半截文件，别在用户选的文件夹里留个坏 mp4。
    /// </summary>
    public static async Task DownloadToFileAsync(
        string url, string path, IProgress<WinDouYin.Service.DownloadTick>? progress, CancellationToken ct)
    {
        bool created = false;
        try
        {
            using HttpResponseMessage response = await SendAsync(url, null, null, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            // 总长只有服务端肯给才有（Content-Length）；不给就报 0，界面那格退成不确定进度条。
            long total = response.Content.Headers.ContentLength ?? 0;
            await using Stream body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            created = true;
            byte[] buffer = new byte[81920];
            long total_got = 0;
            int got;
            while ((got = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, got), ct).ConfigureAwait(false);
                total_got += got;
                progress?.Report(new WinDouYin.Service.DownloadTick(total_got, total));
            }
        }
        catch
        {
            // 只删自己刚建出来的半截文件；CreateNew 撞上同名文件时绝不碰别人的
            if (created)
            {
                try
                {
                    File.Delete(path);
                }
                catch (IOException)
                {
                    // 删不掉也不该盖住真正的下载错误
                }
            }

            throw;
        }
    }

    /// <summary>
    /// 回退路径：有些 CDN 节点不吃 Range，那就整段落到临时文件再播本地 mp4。
    /// 这条路径实测能拿到 200，代价是要等整个文件下完。
    ///
    /// 整段下载本身可能要好几分钟（长视频），所以这里不设总额，只设"多久没收到字节就放弃"：
    /// 回退这条路挡在起播前面，它挂住同样是"一枚永远转的加载圈 + 零流量"。
    /// </summary>
    public static async Task<string> DownloadToTempFileAsync(string url)
    {
        string folder = Path.Combine(Path.GetTempPath(), "WinDouYin");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".mp4");

        using var idle = new CancellationTokenSource();
        idle.CancelAfter(IdleTimeoutMs);
        using HttpResponseMessage response = await SendAsync(url, null, null, idle.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using (Stream body = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false))
        await using (FileStream file = File.Create(path))
        {
            byte[] buffer = MediaCache.RentBuffer();
            try
            {
                int n;
                while (true)
                {
                    idle.CancelAfter(IdleTimeoutMs);   // 有字节就续期，只罚停摆
                    if ((n = await body.ReadAsync(buffer, idle.Token).ConfigureAwait(false)) <= 0)
                    {
                        break;
                    }

                    await file.WriteAsync(buffer.AsMemory(0, n), idle.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                MediaCache.ReturnBuffer(buffer);
            }
        }

        return path;
    }

    private long LengthCore()
    {
        if (_length < 0)
        {
            FillChunk(0);
        }

        return _length;
    }

    private void FillChunk(long from)
    {
        // 按 1MB 对齐块取：块号=起点/1MB。命中缓存直接把槽内容拷进本流的工作缓冲——回看/切回来的地址一个网络请求都不用发
        long blockStart = from / MediaCache.BlockSize * MediaCache.BlockSize;
        long block = blockStart / MediaCache.BlockSize;
        if (MediaCache.TryGet(_url, block, _chunk, out int length, out long totalLength))
        {
            _chunkStart = blockStart;
            _chunkLength = length;
            _length = totalLength;
            WarmAhead(blockStart, totalLength);
            return;
        }

        // 再退一步查磁盘：上一进程看过的视频（含重新打开后的推荐页）这里就能直接起播
        if (VideoDiskCache.TryRead(_diskKey, block, _chunk, out length, out totalLength))
        {
            _chunkStart = blockStart;
            _chunkLength = length;
            _length = totalLength;
            MediaCache.Put(_url, block, _chunk, length, totalLength);
            WarmAhead(blockStart, totalLength);
            return;
        }

        // 预取链正在取这一块：先等它。同一块只让一条连接跑——4K 时代单连接就那么点带宽，
        // 两条连接抢同一块等于把本来就"刚好 1× 实时"的速度对折。
        // 等不到就不等了：解码器这一读必须有人伺候，重复取一块也比把画面挂住强。
        if (WaitFetchedElsewhere(block, out int sharedLength, out long sharedTotal))
        {
            _chunkStart = blockStart;
            _chunkLength = sharedLength;
            _length = sharedTotal;
            WarmAhead(blockStart, sharedTotal);
            return;
        }

        // 停摆的连接换一条重来一次就够：第二次还不行就不是这条连接的事，交给调用方按 EOF 收。
        // 不重试的话，一次空转就会把整条流判死（解码器此后一直读到 EOF，看着像"播完了"）。
        Exception? failure = null;
        bool claimed = _fetching.TryAdd(block, 0);   // 占住这一块，预取链看见就不会重复取
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                long started = Environment.TickCount64;

                // 缓冲每发一份新的：等待超时后那一发可能还挂在 socket 上，
                // 它手里那根数组不能立刻还池子（还了就会被另一处租走、被这一发写脏）。
                // 停摆是罕见事件，漏一根 1MB 换"解码线程绝不跟着卡死"是划算的。
                byte[] buffer = MediaCache.RentBuffer();
                var budget = new CancellationTokenSource();
                budget.CancelAfter(IdleTimeoutMs);
                NetTrace.Begin();
                bool taskSettled = false;
                try
                {
                    // 知道总长就拆段并发（高分辨率单连接只有 1× 实时，整块等不起）；首块还不知道总长，走单条探长度
                    Task<BlockFetch> fetch = FetchBlockAsync(blockStart, buffer, budget, _length > 0 ? _length : 0);

                    // 关键：**不在这里等 socket**。异步那边本身可取消，这一句等只是兜底——
                    // 实测取消令牌并不能叫醒一个已经卡住的同步读，所以必须有这道"有期限的等"，
                    // 否则 Media Foundation 的读线程就是那条被钉死的线程。
                    // 用 WaitAny 而不是 Wait：任务自己抛错时 Wait 会包一层 AggregateException，
                    // 既看不出真正的原因，也会让 Retryable 认不出"这是次停摆"。
                    if (Task.WaitAny([fetch], IdleTimeoutMs + AbortGraceMs) != 0)
                    {
                        budget.Cancel();
                        throw new TimeoutException($"取块 {block} 在 {IdleTimeoutMs + AbortGraceMs}ms 内没有拿到完整数据");
                    }

                    taskSettled = true;
                    BlockFetch got = fetch.GetAwaiter().GetResult();   // 已完成的任务，取结果不阻塞
                    _length = got.Total;
                    _chunkStart = blockStart;
                    Array.Copy(buffer, 0, _chunk, 0, got.Got);
                    _chunkLength = got.Got;
                    NetTrace.Done(got.Got, Environment.TickCount64 - started);

                    // 只有拿满这一块才进缓存：短读的块留着会让后续读取吃到空洞
                    if (got.Got == Math.Min(MediaCache.BlockSize, got.Total - blockStart))
                    {
                        MediaCache.Put(_url, block, buffer, got.Got, got.Total);
                        VideoDiskCache.RequestWrite(_diskKey, block, buffer, got.Got, got.Total);
                    }

                    WarmAhead(blockStart, _length);
                    return;
                }
                catch (Exception ex)
                {
                    NetTrace.Fail(Environment.TickCount64 - started);
                    failure = ex;
                    if (attempt > 0 || !Retryable(ex))
                    {
                        break;
                    }

                    MfLog.Write($"net: 取块 {block} 失败，换连接重试（{ex.GetType().Name} · {Environment.TickCount64 - started}ms）· {UrlStub()}");
                }
                finally
                {
                    // 任务已经收场才敢还：超时那一发还在写这根数组
                    if (taskSettled)
                    {
                        MediaCache.ReturnBuffer(buffer);
                    }
                }
            }
        }
        finally
        {
            if (claimed)
            {
                _fetching.TryRemove(block, out _);
            }
        }

        throw failure!;
    }

    /// <summary>
    /// 这一块正被预取链取着：最多等 <see cref="WarmWaitMs"/>，等到就直接从缓存拿。
    /// 返回 true 表示拿到了（长度与总长也一起给出）。等不到返回 false，调用方自己开连接——绝不无限等。
    /// </summary>
    private bool WaitFetchedElsewhere(long block, out int length, out long total)
    {
        length = 0;
        total = 0;
        if (!_fetching.ContainsKey(block))
        {
            return false;
        }

        long started = Environment.TickCount64;
        long until = started + WarmWaitMs;
        while (Environment.TickCount64 < until)
        {
            if (MediaCache.TryGet(_url, block, _chunk, out length, out total))
            {
                NoteWait(started);
                return true;
            }

            if (!_fetching.ContainsKey(block))
            {
                break;   // 那条连接收场了：再查一眼缓存，没有就自己上
            }

            Thread.Sleep(20);
        }

        if (MediaCache.TryGet(_url, block, _chunk, out length, out total))
        {
            NoteWait(started);
            return true;
        }

        // 等到超时还没拿到：解码线程这一下是真被挡住了，按 PSI 记一笔（见 MemoryGovernor.NoteStall）
        MemoryGovernor.NoteStall(MemoryStall.Block, (int)(Environment.TickCount64 - started));
        return false;
    }

    /// <summary>等块超过 100ms 才算"被挡住"：20ms 的轮询抖动不该进压力账。</summary>
    private static void NoteWait(long startedMs)
    {
        long ms = Environment.TickCount64 - startedMs;
        if (ms >= 100)
        {
            MemoryGovernor.NoteStall(MemoryStall.Block, (int)ms);
        }
    }

    /// <summary>一次取块的结果：拿到多少字节、这条地址总长多少。</summary>
    private readonly record struct BlockFetch(int Got, long Total);

    /// <summary>
    /// 一块拆几条子区间并行取。这枚开关是给"高分辨率卡顿"留的：
    /// 抖音走的是 PCDN，视频分片放在一堆边缘设备上，每个节点上行就 2~3Mbps（实测一条连接 285KB/s
    /// ≈ 2.3Mbps，正好是家宽上行）。整块 1MB 从**一条**连接拿要 3.5 秒，而 2160P 正好 3.6 秒吃掉一块——
    /// 一点余量都没有。拆成三段各 0.33MB，最慢那段也只要 1.2 秒，解码线程等的时间才降到可接受。
    /// 真机可现场调：<c>WDY_SPLIT</c>（1 关闭拆分）。
    /// </summary>
    private static readonly int SplitPerBlock = EnvInt("WDY_SPLIT", 3, 1, 8);

    /// <summary>小尾巴不值得拆：末块常常只有几百 KB，拆了反而多三份请求头。</summary>
    private const int MinSplitBytes = 128 * 1024;

    /// <summary>
    /// 把一块取进 <paramref name="buffer"/>。全程异步 + 可取消：取消令牌到期时
    /// <c>ReadAsync</c> 会当场抛出（异步读认这个令牌，同步读不认——这正是这里不复用同步读的原因）。
    /// </summary>
    /// <param name="knownTotal">
    /// 已知总长时走拆段并发（0 表示还不知道，走单条整块——首块就是这种情况，要先从响应头里探长度）。
    /// </param>
    private Task<BlockFetch> FetchBlockAsync(long blockStart, byte[] buffer, CancellationTokenSource budget)
        => FetchBlockAsync(blockStart, buffer, budget, 0);

    private async Task<BlockFetch> FetchBlockAsync(long blockStart, byte[] buffer, CancellationTokenSource budget, long knownTotal)
    {
        if (knownTotal > 0 && SplitPerBlock > 1)
        {
            int want = (int)Math.Min(MediaCache.BlockSize, knownTotal - blockStart);
            int parts = Math.Clamp(want / MinSplitBytes, 1, SplitPerBlock);
            if (parts > 1)
            {
                return await FetchSplitAsync(blockStart, want, parts, buffer, budget, knownTotal).ConfigureAwait(false);
            }
        }

        using HttpResponseMessage response = await SendAsync(
            _url, blockStart, blockStart + MediaCache.BlockSize - 1, budget.Token).ConfigureAwait(false);

        response.EnsureSuccessStatusCode();

        // 不是 206 就说明服务端根本没理 Range，再按 from 记偏移会把后面的读取整体错位
        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            throw new InvalidOperationException("服务端未按 Range 返回，状态 " + (int)response.StatusCode);
        }

        long total = response.Content.Headers.ContentRange?.Length
            ?? response.Content.Headers.ContentLength
            ?? throw new InvalidOperationException("响应里没有视频长度");

        int got = 0;
        using Stream body = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
        while (got < MediaCache.BlockSize)
        {
            // 每读到一次字节就把期限往后推：罚的是停摆，不是慢
            budget.CancelAfter(IdleTimeoutMs);
            int n = await body.ReadAsync(buffer.AsMemory(got, MediaCache.BlockSize - got), budget.Token).ConfigureAwait(false);
            if (n <= 0)
            {
                break;
            }

            got += n;
        }

        return new BlockFetch(got, total);
    }

    /// <summary>
    /// 把一块拆成 <paramref name="parts"/> 段并行取，各段写进 buffer 的对应偏移。
    /// 少一段就等于块里有个洞——那比慢更糟，所以只要有一段没取满就整体判失败，交给重试。
    /// </summary>
    private async Task<BlockFetch> FetchSplitAsync(long blockStart, int want, int parts, byte[] buffer, CancellationTokenSource budget, long total)
    {
        int per = (want + parts - 1) / parts;
        Task<int>[] jobs = new Task<int>[parts];
        for (int i = 0; i < parts; i++)
        {
            int offset = i * per;
            int length = Math.Min(per, want - offset);
            if (length <= 0)
            {
                jobs[i] = Task.FromResult(0);
                continue;
            }

            long from = blockStart + offset;
            jobs[i] = FetchRangeAsync(from, from + length - 1, buffer, offset, length, budget.Token);
        }

        int[] got = await Task.WhenAll(jobs).ConfigureAwait(false);
        int sum = 0;
        foreach (int n in got)
        {
            sum += n;
        }

        if (sum != want)
        {
            throw new IOException($"取块 {blockStart / MediaCache.BlockSize} 拆 {parts} 段只拿到 {sum}/{want}B");
        }

        return new BlockFetch(sum, total);
    }

    /// <summary>取一段字节写进 <paramref name="buffer"/> 的 <paramref name="at"/> 处。</summary>
    private async Task<int> FetchRangeAsync(long from, long to, byte[] buffer, int at, int length, CancellationToken outer)
    {
        // 每段各带一份"无字节就放弃"的期限：共享一个的话，快的那段会替停摆的那段一直续命
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(outer);
        idle.CancelAfter(IdleTimeoutMs);

        using HttpResponseMessage response = await SendAsync(_url, from, to, idle.Token).ConfigureAwait(false);

        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            throw new InvalidOperationException("服务端未按 Range 返回，状态 " + (int)response.StatusCode);
        }

        int got = 0;
        using Stream body = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        while (got < length)
        {
            idle.CancelAfter(IdleTimeoutMs);
            int n = await body.ReadAsync(buffer.AsMemory(at + got, length - got), idle.Token).ConfigureAwait(false);
            if (n <= 0)
            {
                break;
            }

            got += n;
        }

        return got;
    }

    /// <summary>停摆/断连这类"换条连接可能就好"的失败；403/404 与格式问题不算。</summary>
    private static bool Retryable(Exception ex) => ex switch
    {
        // 超时必须算"可重试"：4K 真机上就出现过取块 13 秒没到手，一次就把整条流判死、
        // 画面直接停住（状态 None）。换条连接重来一次，多半就过去了。
        TimeoutException => true,
        OperationCanceledException or IOException or System.Net.Sockets.SocketException => true,
        HttpRequestException { StatusCode: null } => true,
        AggregateException { InnerException: { } inner } => Retryable(inner),
        _ => false,
    };

    /// <summary>
    /// 读前向：刚服务完一块，就顺手把后面三块用异步路径取进缓存（约 3MB，按常见码率够垫 10~30 秒）。
    /// 因为 FillChunk 是跑在 Media Foundation 自己的读线程上的同步取数——缓存一 miss 就是 100~300ms 断供，
    /// 解码器等不到字节就掉帧。回看要 seek 到中途，那一块多半早被回收（槽池只有 48 块，长视频一段就能占满），
    /// 所以症状偏偏是往回切才明显。命中缓存时这里也会被再排一次，于是读前向一路跟着播放点走。
    /// </summary>
    private void WarmAhead(long blockStart, long total)
    {
        long from = blockStart + MediaCache.BlockSize;
        if (total <= from || Interlocked.Exchange(ref _warmBusy, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await WarmRangeAsync(from, Math.Min(total, from + (long)WarmDepth * MediaCache.BlockSize), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 预取失败不算这条流的死：正常读取路径自己会再试一次，那里才有判据
                System.Diagnostics.Debug.WriteLine("[HttpRangeStream] 预取失败：" + ex.Message + " | " + _url);
            }
            finally
            {
                Interlocked.Exchange(ref _warmBusy, 0);
            }
        });
    }

    /// <summary>
    /// 装载阶段主动预热一段字节：调用方知道这条地址上次停在哪（秒），按比例换成字节偏移，
    /// 在把流交给 Media Foundation 之前先把落点那几块取进内存——否则 seek 落点的第一读就是同步 HTTP，那一下就是掉帧。
    /// 这里**不抛**：预热纯属优化，失败了就当没预热过，别让装载链把它当成取流失败去回退整段落地。
    /// </summary>
    public async Task WarmAsync(long fromByte, CancellationToken ct)
    {
        long total = Length;
        if (total <= fromByte)
        {
            return;
        }

        long start = fromByte / MediaCache.BlockSize * MediaCache.BlockSize;
        try
        {
            await WarmRangeAsync(start, Math.Min(total, start + (long)WarmDepth * MediaCache.BlockSize), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            MfLog.Write($"net: 续播预热没成（不影响起播）{ex.GetType().Name} · {ex.Message} · {UrlStub()}");
        }
    }

    /// <summary>
    /// 把一段块预取进缓存。**并发抓**：抖音 CDN 对单连接限速，4K 单连接实测 ≈ 1× 实时码率，
    /// 串行预取等于原地踏步（一块 3.5 秒，垫 3 块要 10 秒，而播放 10 秒正好吃掉 3 块——缓冲永远攒不起来）。
    /// 三条并行把总带宽抬上去，缓冲才追得过播放。失败只记一行，不影响播放本身。
    /// </summary>
    private async Task WarmRangeAsync(long from, long to, CancellationToken ct)
    {
        List<long> pending = [];
        for (long start = from; start < to; start += MediaCache.BlockSize)
        {
            if (!MediaCache.Has(_url, start / MediaCache.BlockSize))
            {
                pending.Add(start);
            }
        }

        if (pending.Count == 0)
        {
            return;
        }

        long began = Environment.TickCount64;
        int ok = 0;
        try
        {
            await Parallel.ForEachAsync(
                pending,
                new ParallelOptions { MaxDegreeOfParallelism = WarmParallel, CancellationToken = ct },
                async (start, token) =>
                {
                    if (await CacheBlockAsync(start, token).ConfigureAwait(false))
                    {
                        Interlocked.Increment(ref ok);
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("[HttpRangeStream] 预取失败：" + ex.Message + " | " + _url);
        }

        long cost = Environment.TickCount64 - began;

        // 每段预取记一行：真机上"缓冲追不追得上"就看这一行——6 块 3 秒 vs 6 块 21 秒，是两种命运
        MfLog.Write($"net: 预取 {pending.Count} 块 成功 {ok} 用时 {cost}ms（并发 {WarmParallel}）· {UrlStub()}");
    }

    /// <summary>预取一块。返回 true 表示这一块确实落进了缓存（磁盘命中也算）。</summary>
    private async Task<bool> CacheBlockAsync(long blockStart, CancellationToken ct)
    {
        long block = blockStart / MediaCache.BlockSize;

        // 解码线程正在取这一块（或已经在缓存里）：不重复开连接。4K 单连接的带宽就那么点，
        // 重复取一块等于把速度再对折一次——真机上"卡顿频繁"就是这个对折的结果。
        if (MediaCache.Has(_url, block) || !_fetching.TryAdd(block, 0))
        {
            return false;
        }

        byte[] buffer = MediaCache.RentBuffer();
        try
        {
            // 磁盘里已经有这一块就不必再走网络，直接回填内存
            if (VideoDiskCache.TryRead(_diskKey, block, buffer, out int diskLength, out long diskTotal))
            {
                MediaCache.Put(_url, block, buffer, diskLength, diskTotal);
                return true;
            }

            using HttpResponseMessage response = await SendAsync(
                _url, blockStart, blockStart + MediaCache.BlockSize - 1, ct).ConfigureAwait(false);

            if (response.StatusCode != HttpStatusCode.PartialContent)
            {
                return false;
            }

            int got = 0;
            long started = Environment.TickCount64;
            NetTrace.Begin();
            using CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                using Stream body = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                int n;
                while (got < MediaCache.BlockSize)
                {
                    // 预取是顺手活：一条不回字节的连接不该把预取链一直占着（_warmBusy 是单飞）
                    idle.CancelAfter(IdleTimeoutMs);
                    if ((n = await body.ReadAsync(buffer.AsMemory(got, MediaCache.BlockSize - got), idle.Token).ConfigureAwait(false)) <= 0)
                    {
                        break;
                    }

                    got += n;
                }
            }
            catch (Exception ex)
            {
                NetTrace.Fail(Environment.TickCount64 - started);
                System.Diagnostics.Debug.WriteLine($"[HttpRangeStream] 预取块 {block} 失败：{ex.GetType().Name} {ex.Message}");
                return false;
            }

            NetTrace.Done(got, Environment.TickCount64 - started);

            long total = response.Content.Headers.ContentRange?.Length ?? -1;

            // 和同步路径同一条规矩：只有拿满这一块才进缓存，短读的块留着会让后续读取吃到空洞
            if (total <= 0 || got != Math.Min((long)MediaCache.BlockSize, total - blockStart))
            {
                return false;
            }

            MediaCache.Put(_url, block, buffer, got, total);
            VideoDiskCache.RequestWrite(_diskKey, block, buffer, got, total);
            return true;
        }
        finally
        {
            _fetching.TryRemove(block, out _);
            MediaCache.ReturnBuffer(buffer);
        }
    }

    /// <summary>
    /// 先把首块拉下来。CreateFromStream 不会立即访问网络，403 要到 Media Foundation 在自己的线程上
    /// 读数据时才爆出来，那样就没法回退了，所以这里必须提前 await 一次。
    /// 缓存里已有首块（本会话取过同一地址）就等于验证过了，不再惊动网络。
    /// 这里同样 ConfigureAwait(false)：首块的落盘读法绝不该在 UI 线程上排队。
    /// </summary>
    public async Task PrimeAsync()
    {
        lock (_gate)
        {
            if (_length >= 0)
            {
                return;
            }

            if (MediaCache.TryGet(_url, 0, _chunk, out int length, out long totalLength))
            {
                _chunkStart = 0;
                _chunkLength = length;
                _length = totalLength;
                MfLog.Write($"cache: 首块内存命中 {length}B/{totalLength}B");
                return;
            }

            // 首块在磁盘里（上一进程播过）就不用发这一发请求，起播直接走本地
            if (VideoDiskCache.TryRead(_diskKey, 0, _chunk, out length, out totalLength))
            {
                _chunkStart = 0;
                _chunkLength = length;
                _length = totalLength;
                MediaCache.Put(_url, 0, _chunk, length, totalLength);
                MfLog.Write($"cache: 首块磁盘命中 {length}B/{totalLength}B · {_diskKey}");
                return;
            }
        }

        // 起播唯一一次"必须等完"的网络请求：这一发挂住，界面就是一枚永远转的加载圈。
        // 所以给它两条线——连头带体 10 秒的总额，之后按 IdleTimeoutMs 逐次续期；
        // 超时就换条连接重试一次，两次都不成才抛给装载链（那里会回退整段落地）。
        //
        // 这一发是 async 的，取消真能生效（实测同步读不认令牌）：装载链是 await 等它，
        // 到期就抛，不会像同步读那样把界面线程一直吊着。
        Exception? failure = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            long started = Environment.TickCount64;
            using var budget = new CancellationTokenSource(PrimeTimeoutMs);
            byte[] buffer = MediaCache.RentBuffer();
            NetTrace.Begin();
            try
            {
                BlockFetch got = await FetchBlockAsync(0, buffer, budget).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_length < 0)
                    {
                        _length = got.Total;
                        Array.Copy(buffer, 0, _chunk, 0, got.Got);
                        _chunkStart = 0;
                        _chunkLength = got.Got;

                        if (got.Got == Math.Min(MediaCache.BlockSize, got.Total))
                        {
                            MediaCache.Put(_url, 0, buffer, got.Got, got.Total);
                            VideoDiskCache.RequestWrite(_diskKey, 0, buffer, got.Got, got.Total);
                        }
                    }
                }

                NetTrace.Done(got.Got, Environment.TickCount64 - started);
                MfLog.Write($"net: 首块 {Environment.TickCount64 - started}ms · {got.Got}B / {got.Total}B · {UrlStub()}");
                return;
            }
            catch (Exception ex)
            {
                NetTrace.Fail(Environment.TickCount64 - started);
                failure = ex;
                if (attempt > 0 || !Retryable(ex))
                {
                    break;
                }

                MfLog.Write($"net: 首块失败，换连接重试（{ex.GetType().Name} · {Environment.TickCount64 - started}ms）· {UrlStub()}");
            }
            finally
            {
                MediaCache.ReturnBuffer(buffer);   // 这一发是 await 等的，抛了也代表它已经收场
            }
        }

        throw failure!;
    }

    /// <summary>资源获取按插件模式走时，用插件 OpenAsync 的流拼一个等价响应；否则宿主直连。</summary>
    private static async Task<HttpResponseMessage> SendAsync(string url, long? from, long? to, CancellationToken ct)
    {
        WinDouYin.Contracts.ResourceResponse? viaPlugin = await WinDouYin.Service.ResourceFetcher.TryOpenAsync(
            WinDouYin.Contracts.ResourceKind.VideoStream, url, from, to, ct).ConfigureAwait(false);
        if (viaPlugin?.Content is not null)
        {
            var content = new StreamContent(viaPlugin.Content);
            var response = new HttpResponseMessage(
                from.HasValue || to.HasValue ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = content,
            };
            if (viaPlugin.TotalLength is long total)
            {
                long start = from ?? 0;
                long end = Math.Min(to ?? (total - 1), total - 1);
                content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(start, end, total);
                content.Headers.ContentLength = Math.Max(0, end - start + 1);
            }
            else if (viaPlugin.ContentLength is long len)
            {
                content.Headers.ContentLength = len;
            }

            return response;
        }

        return await Http.SendAsync(NewRequest(url, from, to), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    private static HttpRequestMessage NewRequest(string url, long? from, long? to)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        Douyin.Feed.ApplyMediaHeaders(request);

        if (from is not null)
        {
            // to 留空即 bytes=from- ，让服务端自己给 Content-Range 的总长度
            request.Headers.Range = new RangeHeaderValue(from, to);
        }

        return request;
    }
}
