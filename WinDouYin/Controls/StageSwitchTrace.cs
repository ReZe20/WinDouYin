using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace WinDouYin.Controls;

/// <summary>仅诊断档启用。用同一单调时钟关联切页、解码与出画；写盘不占用 UI 或 mpv 事件线程。</summary>
internal static class StageSwitchTrace
{
    internal static readonly bool Enabled =
#if HAS_UNO
        false;
#else
        Environment.GetEnvironmentVariable("WDY_STAGE_SWITCH_TRACE") == "1"
        || Environment.GetEnvironmentVariable("WDY_MPV_SWITCH_TRACE") == "1";   // 旧名兼容
#endif
    private static readonly long Origin = Stopwatch.GetTimestamp();
    private static readonly ConditionalWeakTable<object, CoreId> Ids = new();
    private static readonly Lazy<Sink> Output = new(() => new());
    private static Window? _current;
    private static int _nextId;
    private static int _nextSwitch;

    internal static Window? Current
    {
        get
        {
            if (!Enabled) return null;
            var window = Volatile.Read(ref _current);
            return window is not null && Stopwatch.GetTimestamp() < window.Deadline ? window : null;
        }
    }

    internal static int NewId() => Enabled ? Interlocked.Increment(ref _nextId) : 0;
    internal static int IdFor(object client) => Enabled ? Ids.GetValue(client, static _ => new(NewId())).Value : 0;
    internal static void Arm()
    {
        if (Enabled) _ = Output.Value;
    }

    internal static void Begin(int preloadDelayMs, string itemSuffix, string input, int direction)
    {
        if (!Enabled) return;
        long now = Stopwatch.GetTimestamp();
        // 12 秒：预载队列 + 首帧预热（上限 1.5s）+ 首帧后的 VSR/裁剪都还在同一次换台窗口里。
        // 窗口只影响记录，不改变任何播放行为。
        var window = new Window(Interlocked.Increment(ref _nextSwitch), now + 12 * Stopwatch.Frequency);
        Volatile.Write(ref _current, window);
        window.Record("switch.begin", now, now, data: $"delay_ms={preloadDelayMs} item={itemSuffix} input={input} direction={direction}");
    }

    internal static void End()
    {
        if (Enabled) Volatile.Write(ref _current, null);
    }

    /// <summary>事件记录的统一入口；未在换台窗口内（含诊断关闭）时为空操作。</summary>
    internal static void Mark(string name, int sink = 0, int core = 0, long gen = 0, string data = "") =>
        Current?.Mark(name, sink, core, gen, data);

    internal sealed class Window(int number, long deadline)
    {
        private int _frontSink;
        internal long Deadline => deadline;
        internal int FrontSink => Volatile.Read(ref _frontSink);

        internal void SetStageRole(int sink, bool standby)
        {
            if (standby) Interlocked.CompareExchange(ref _frontSink, 0, sink);
            else Volatile.Write(ref _frontSink, sink);
            Mark(standby ? "stage.standby" : "stage.front", sink);
        }

        internal void Mark(string name, int sink = 0, int core = 0, long gen = 0, string data = "")
        {
            long now = Stopwatch.GetTimestamp();
            Record(name, now, now, sink, core, gen, data);
        }

        internal Span Measure(string name, int sink = 0, int core = 0, long gen = 0, string data = "") =>
            new(this, name, Stopwatch.GetTimestamp(), sink, core, gen, data);

        internal void Record(string name, long start, long end, int sink = 0, int core = 0, long gen = 0, string data = "") =>
            Output.Value.Enqueue(new(number, Environment.CurrentManagedThreadId, name, start, end, sink, core, gen, data));
    }

    internal readonly struct Span(Window? window, string name, long start, int sink, int core, long gen, string data) : IDisposable
    {
        public void Dispose() => window?.Record(name, start, Stopwatch.GetTimestamp(), sink, core, gen, data);
    }

    private sealed record CoreId(int Value);
    private readonly record struct Entry(int Switch, int Thread, string Name, long Start, long End,
        int Sink, int Core, long Generation, string Data);

    private sealed class Sink
    {
        private readonly BlockingCollection<Entry> _queue = new(8192);
        private readonly Thread _writer;
        private int _dropped;
        private volatile bool _stopped;

        internal Sink()
        {
            _writer = new Thread(Write) { IsBackground = true, Name = "mpv-switch-trace" };
            _writer.Start();
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                _queue.CompleteAdding();
                _writer.Join(500);
            };
        }

        internal void Enqueue(Entry entry)
        {
            if (_stopped) return;
            try
            {
                if (!_queue.TryAdd(entry)) Interlocked.Increment(ref _dropped);
            }
            catch (InvalidOperationException) { /* 正在退出。 */ }
        }

        private void Write()
        {
            string path = "";
            try
            {
                string dir = Environment.GetEnvironmentVariable("WDY_STAGE_SWITCH_TRACE_DIR")
                    ?? Environment.GetEnvironmentVariable("WDY_MPV_SWITCH_TRACE_DIR")
                    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");
                Directory.CreateDirectory(dir);
                path = Path.Combine(dir, $"mpv-switch-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Environment.ProcessId}.tsv");
                using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), Encoding.UTF8);
                string assembly = Path.Combine(AppContext.BaseDirectory, typeof(StageSwitchTrace).Assembly.GetName().Name + ".dll");
                string build = File.GetLastWriteTimeUtc(File.Exists(assembly) ? assembly : Environment.ProcessPath ?? assembly).ToString("O");
                double anchor = Stopwatch.GetElapsedTime(Origin).TotalMilliseconds;
                writer.WriteLine(FormattableString.Invariant($"# mpv-switch-trace-v1\tpid={Environment.ProcessId}\texe={Environment.ProcessPath}\tbuild_utc={build}\twall={DateTimeOffset.Now:O}\tanchor_ms={anchor:F3}"));
                writer.WriteLine("t_ms\tswitch\ttid\tevent\tsink\tcore\tgen\tduration_ms\tdata");
                writer.Flush();
                MfLog.Write("mpv: 换台探针已启用 · " + path);
                long lastFlush = Environment.TickCount64;
                while (!_queue.IsCompleted)
                {
                    if (_queue.TryTake(out var e, 200))
                    {
                        double at = Stopwatch.GetElapsedTime(Origin, e.Start).TotalMilliseconds;
                        double duration = Stopwatch.GetElapsedTime(e.Start, e.End).TotalMilliseconds;
                        writer.WriteLine(FormattableString.Invariant($"{at:F3}\t{e.Switch}\t{e.Thread}\t{e.Name}\t{e.Sink}\t{e.Core}\t{e.Generation}\t{duration:F3}\t{e.Data}"));
                    }
                    long now = Environment.TickCount64;
                    if (now - lastFlush >= 200)
                    {
                        int dropped = Interlocked.Exchange(ref _dropped, 0);
                        if (dropped != 0) writer.WriteLine($"# dropped={dropped}");
                        writer.Flush();
                        lastFlush = now;
                    }
                }
                int remaining = Interlocked.Exchange(ref _dropped, 0);
                if (remaining != 0) writer.WriteLine($"# dropped={remaining}");
            }
            catch (Exception e)
            {
                MfLog.Write($"mpv: 换台探针写入失败 · {path} · {e.GetType().Name}: {e.Message}");
            }
            finally { _stopped = true; }
        }
    }
}
