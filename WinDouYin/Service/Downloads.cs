using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace WinDouYin.Service;

/// <summary>
/// 一次下载的进度读数：<see cref="Done"/> 已落盘字节，<see cref="Total"/> 服务端给的总字节
/// （没给 Content-Length 时是 0，那时只能报绝对值，画成不确定进度条）。
/// </summary>
public readonly record struct DownloadTick(long Done, long Total);

/// <summary>这一格走到哪一步了。取消不当失败看——是用户自己要停的，得单独一句话。</summary>
public enum DownloadPhase
{
    Running,
    Saved,
    Failed,
    Cancelled,
}

/// <summary>
/// 顶栏下载进度表里的一行。字节数与状态都挂在这个对象上，界面按 <see cref="INotifyPropertyChanged"/>
/// 自己刷；<see cref="Token"/> 就是下载那条读流吃的取消令牌，「取消」按下去把它掐掉。
///
/// 为什么不沿用原来那行状态字：它一次只能存一句话，下一条提示（发送、撤回、收藏）会把
/// "正在保存… 84.7 MB" 冲掉，一条几十兆的视频下到一半就没人知道它还在不在下。
/// </summary>
public sealed partial class DownloadJob : INotifyPropertyChanged
{
    /// <summary>两次上报之间至少隔这么多毫秒：81920 字节的块在快网上每秒上百发，全刷界面白卡。</summary>
    private const long ReportIntervalMs = 300;

    private readonly CancellationTokenSource _cts = new();
    private long _done;
    private long _total;
    private long _markDone;
    private long _markAt = Environment.TickCount64;
    private long _lastReport = -ReportIntervalMs;
    private double _bytesPerSecond;
    private string _note = string.Empty;
    private DownloadPhase _phase = DownloadPhase.Running;

    internal DownloadJob(string name)
    {
        Name = name;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>文件名（不含目录），一行摆不下就由界面截断。</summary>
    public string Name { get; }

    /// <summary>下载那条读流吃的令牌；<see cref="Cancel"/> 按下去它就是从这里断的。</summary>
    public CancellationToken Token => _cts.Token;

    public DownloadPhase Phase => _phase;

    public bool Running => _phase == DownloadPhase.Running;

    /// <summary>进度条走不确定档的判据：还在下、且服务端没给总长。
    /// 收工的行（保存/失败/取消）不再要这一格——不然一条停掉的行还在原地打"忙碌"，看着像还在下。</summary>
    public bool Indeterminate => Running && _total <= 0;

    /// <summary>0~1；没有总长时给 0（配合 <see cref="Indeterminate"/> 用不确定条）。</summary>
    public double Percent => _total > 0 ? Math.Clamp((double)_done / _total, 0, 1) : 0;

    /// <summary>那一行的小标题：下载中 / 已保存 / 失败 / 已取消。</summary>
    public string PhaseText => _phase switch
    {
        DownloadPhase.Running => "正在保存",
        DownloadPhase.Saved => "已保存",
        DownloadPhase.Cancelled => "已取消",
        _ => "没存成",
    };

    /// <summary>
    /// 那一行的正文。跑着的时候报"已下 / 总量 · 速度"，收工后报一句人话（落盘全路径或失败原因），
    /// 所以取消与失败都不会只留一个数字给人猜。
    /// </summary>
    public string Detail
    {
        get
        {
            if (Running)
            {
                string moved = Mb(_done) + (_total > 0 ? " / " + Mb(_total) : string.Empty);
                // _bytesPerSecond 本身已是"字节/秒"（上面按 1000 换算过一次），这里不能再乘一遍——
                // 乘了会把 23.6 MB/s 报成 23612.2 MB/s（2026-10-31 真机实测到的）。
                return _bytesPerSecond > 0
                    ? moved + " · " + Mb((long)_bytesPerSecond) + "/s"
                    : moved;
            }

            return _note;
        }
    }

    /// <summary>下载链每次落盘后叫一发（内部按 300ms 节流，调用方不用自己数时间）。</summary>
    public void Report(DownloadTick tick)
    {
        long now = Environment.TickCount64;
        _done = tick.Done;
        _total = tick.Total;
        if (now - _lastReport < ReportIntervalMs)
        {
            return;
        }

        long span = now - _markAt;
        if (span > 0 && tick.Done > _markDone)
        {
            _bytesPerSecond = (tick.Done - _markDone) * 1000.0 / span;
            _markDone = tick.Done;
            _markAt = now;
        }

        _lastReport = now;
        Refresh();
    }

    /// <summary>落盘成功：<see cref="Detail"/> 换成完整路径，这一行留给用户自己收。</summary>
    public void Finish(string path)
    {
        _phase = DownloadPhase.Saved;
        _note = path;
        Refresh();
    }

    /// <summary>没存成（网络、风控、磁盘）：把那句原因原样留着，别只报一个"失败"。</summary>
    public void Fail(string message)
    {
        bool cancelled = _cts.IsCancellationRequested;
        _phase = cancelled ? DownloadPhase.Cancelled : DownloadPhase.Failed;
        _note = cancelled ? "已经停了，半截文件没留" : message;
        Refresh();
    }

    /// <summary>「取消」那一颗：掐令牌。下载链自己负责把刚创建的半截文件删掉。</summary>
    public void Cancel()
    {
        if (!Running)
        {
            return;
        }

        _cts.Cancel();
        _phase = DownloadPhase.Cancelled;
        _note = "已经停了，半截文件没留";
        Refresh();
    }

    private static string Mb(long bytes) => (bytes / 1048576.0).ToString("0.0") + " MB";

    private void Refresh()
    {
        Notify(nameof(Detail));
        Notify(nameof(Percent));
        Notify(nameof(Indeterminate));
        Notify(nameof(PhaseText));
        Notify(nameof(Running));
    }

    private void Notify([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 全工程共用的下载账本：谁发起一次下载就在这里挂一行，顶栏头像左边那颗图标
/// （<c>MainWindow.xaml</c> 的 <c>DownloadTrayButton</c>，点开是 <c>DownloadFlyout</c>）跟着它显示。
/// 视频页「保存视频」与会话行「下载」共用这一本，不再各写各的状态字。
///
/// 只在 UI 线程动这本账：<c>Progress&lt;T&gt;</c> 在 UI 线程构造就会把回调派回 UI 线程，
/// 两个发起点都按这个口径喂 <see cref="DownloadJob.Report"/>。
/// </summary>
public static class DownloadTracker
{
    public static ObservableCollection<DownloadJob> Jobs { get; } = [];

    /// <summary>行数或哪一行的状态变了（顶栏那颗图标靠它决定露不露、要不要收）。</summary>
    public static event Action? Changed;

    /// <summary>挂一行开跑。名字用最终要落盘的那个文件名，用户在下载页认的就是它。</summary>
    public static DownloadJob Begin(string name)
    {
        var job = new DownloadJob(name);
        // 每一行的状态变了也要喊一次 Changed：进度表里那颗「收起已完成的」与顶栏图标收不收，
        // 都是照"还有没有在下的"算的，而下完/取消都不新增也不删除行——不接这一句，它会一直停在收起状态。
        job.PropertyChanged += (_, _) => Changed?.Invoke();
        Jobs.Add(job);
        Changed?.Invoke();
        return job;
    }

    /// <summary>把这行从账上摘掉（进度表里那一行的 ×，或「收起已完成的」一次扫完收工的）。</summary>
    public static void Drop(DownloadJob job)
    {
        if (Jobs.Remove(job))
        {
            Changed?.Invoke();
        }
    }

    /// <summary>收掉所有已经跑完（保存/失败/取消）的行，正在下的留着。</summary>
    public static void ClearFinished()
    {
        for (int i = Jobs.Count - 1; i >= 0; i--)
        {
            if (!Jobs[i].Running)
            {
                Jobs.RemoveAt(i);
            }
        }

        Changed?.Invoke();
    }

    public static bool HasRunning
    {
        get
        {
            foreach (DownloadJob job in Jobs)
            {
                if (job.Running)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
