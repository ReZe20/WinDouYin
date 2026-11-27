using System.Diagnostics;
using WinDouYin.Mpv;

namespace WinDouYin.Controls;

/// <summary>低频、只读地取 libmpv 的时钟与输出统计；不要从 UI/渲染回调同步查属性。</summary>
internal sealed class MpvAvTrace
{
    private readonly MpvClient _client;
    private readonly int _core;
    private readonly Timer _timer;
    private readonly object _gate = new();
    private int _sink;
    private bool _reading;
    private bool _closed;
    private Action? _releaseAfterRead;

    internal MpvAvTrace(MpvClient client, int core)
    {
        _client = client;
        _core = core;
        _timer = new Timer(_ => Sample(), null, 0, 125);
    }

    internal void SetSink(int sink) => Volatile.Write(ref _sink, sink);

    private void Sample()
    {
        var window = MpvSwitchTrace.Current;
        int sink = Volatile.Read(ref _sink);
        if (window is null || sink == 0 || window.FrontSink != sink) return;
        lock (_gate)
        {
            if (_closed || _reading) return;
            _reading = true;
        }
        try
        {
            long gen = _client.Generation;
            var snapshot = _client.Snapshot;
            if (snapshot.Generation != gen || !snapshot.FileLoaded || snapshot.State != MpvPlaybackState.Playing) return;
            long start = Stopwatch.GetTimestamp();
            string audio = Read("audio-pts");
            string sync = Read("avsync");
            string drop = Read("frame-drop-count");
            string decoderDrop = Read("decoder-frame-drop-count");
            string delayed = Read("vo-delayed-frame-count");
            string cachePause = Read("paused-for-cache");
            string cache = Read("demuxer-cache-duration");
            string seek = Read("seeking");
            string ao = Read("current-ao");
            string syncMode = Read("video-sync");
            long end = Stopwatch.GetTimestamp();
            // 切文件、退到候场或已经进入下一轮：不把错代读数归给前台。
            if (gen != _client.Generation || _client.Snapshot.State != MpvPlaybackState.Playing
                || sink != Volatile.Read(ref _sink) || window.FrontSink != sink || window != MpvSwitchTrace.Current) return;
            window.Record("mpv.av", start, end, sink, _core, gen,
                FormattableString.Invariant($"pos={snapshot.PositionSeconds:F3} audio={audio} avsync={sync} drop={drop} decoder_drop={decoderDrop} vo_delay={delayed} cache_pause={cachePause} cache_s={cache} seeking={seek} ao={ao} sync_mode={syncMode}"));
        }
        catch (Exception e)
        {
            window.Mark("mpv.av.error", core: _core, data: "type=" + e.GetType().Name);
        }
        finally
        {
            Action? release;
            lock (_gate)
            {
                _reading = false;
                release = _releaseAfterRead;
                _releaseAfterRead = null;
            }
            release?.Invoke();
        }
    }

    private string Read(string name) => _client.GetPropertyString(name) ?? "na";

    /// <summary>先停止采样；有 native 读取在飞时交给它收尾，UI 不等同步属性查询。</summary>
    internal void Close(Action? release)
    {
        lock (_gate)
        {
            _closed = true;
            if (_reading)
            {
                _releaseAfterRead = release;
                release = null;
            }
        }
        _timer.Dispose();
        release?.Invoke();
    }
}
