using System.Runtime.InteropServices;

namespace WinDouYin.Controls.MfSoft;

/// <summary>
/// 极简 PCM 音频输出：Source Reader 解出的 16-bit PCM 直接写 Win32 waveOut。
///
/// 为什么不用 SAR（Streaming Audio Renderer）：那要接 IMFMediaSink / IMFStreamSink /
/// IMFMediaEventGenerator / IMFPresentationClock 一整套 COM vtable，还要处理异步事件；
/// waveOut 只是几个 winmm.dll 导出函数，Native AOT 下更干净，而且 waveOutGetPosition
/// 返回「已播放字节数」，正好当呈现钟——视频按它走钟，A/V 同步不用另写对齐逻辑。
///
/// 线程模型：只有解码线程调 Write/Pause/Reset，UI 线程只调 Volume（数值写入是原子的），
/// 不做跨线程封送。缓冲区播放完成靠轮询 WHDR_DONE 回收，不用窗口消息或回调。
/// </summary>
internal sealed unsafe partial class WaveOutAudio : IDisposable
{
    private const uint WaveFormatPcm = 1;
    private const uint WaveMapper = 0xFFFFFFFF;
    private const uint TimeBytes = 4;         // TIME_BYTES
    private const uint WhdrDone = 0x00000001;
    private const int ChunkCount = 8;
    private static readonly uint HeaderSize = (uint)sizeof(WaveHdr);

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort Size;
    }

    // x64：lpData@0 / dwBufferLength@8 / dwBytesRecorded@12 / dwUser@16 /
    //      dwFlags@24 / dwLoops@28 / lpNext@32 / reserved@40（共 48 字节）
    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public nint Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public nint User;
        public uint Flags;
        public uint Loops;
        public nint Next;
        public nint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MmTime
    {
        public uint Type;
        public uint Value;
        public nint Reserved;
    }

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveOutOpen(out nint handle, uint device, ref WaveFormatEx format,
        nint callback, nint instance, uint flags);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveOutClose(nint handle);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveOutPrepareHeader(nint handle, nint header, uint size);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveOutUnprepareHeader(nint handle, nint header, uint size);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveOutWrite(nint handle, nint header, uint size);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveOutReset(nint handle);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveOutPause(nint handle);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveOutRestart(nint handle);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveOutGetPosition(nint handle, ref MmTime time, uint size);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveOutSetVolume(nint handle, uint volume);

    private sealed class Chunk
    {
        public nint Data;
        public nint Header;
        public uint Capacity;
        public bool InFlight;
    }

    private readonly Chunk[] _chunks = new Chunk[ChunkCount];
    private nint _handle;
    private uint _bytesPerSecond;
    private long _startBytes;
    private double _startMedia;
    private double _volume = 1.0;
    private bool _disposed;

    public bool IsOpen => _handle != 0;
    public long BytesWritten { get; private set; }
    public int DroppedSamples { get; private set; }

    /// <summary>按「已播放字节」换算的媒体时间，作为视频的呈现钟。</summary>
    public double MediaSeconds
    {
        get
        {
            if (_handle == 0)
            {
                return _startMedia;
            }

            var time = new MmTime { Type = TimeBytes };
            uint hr = waveOutGetPosition(_handle, ref time, (uint)sizeof(MmTime));
            if (hr != 0 || time.Type != TimeBytes || _bytesPerSecond == 0)
            {
                return _startMedia;
            }

            return _startMedia + (time.Value - _startBytes) / (double)_bytesPerSecond;
        }
    }

    public bool Open(uint channels, uint sampleRate, double startMediaSeconds)
    {
        channels = channels is 1 or 2 ? channels : 2;
        sampleRate = sampleRate is >= 8000 and <= 192000 ? sampleRate : 44100;
        uint block = channels * 2u;
        var format = new WaveFormatEx
        {
            FormatTag = (ushort)WaveFormatPcm,
            Channels = (ushort)channels,
            SamplesPerSec = sampleRate,
            AvgBytesPerSec = sampleRate * block,
            BlockAlign = (ushort)block,
            BitsPerSample = 16,
            Size = 0,
        };

        uint hr = waveOutOpen(out _handle, WaveMapper, ref format, 0, 0, 0);
        if (hr != 0 || _handle == 0)
        {
            MfLog.Write($"mfsoft: waveOutOpen 失败 0x{hr:X}（{channels}ch/{sampleRate}Hz）");
            _handle = 0;
            return false;
        }

        _bytesPerSecond = format.AvgBytesPerSec;
        _startMedia = startMediaSeconds;
        _startBytes = 0;
        uint capacity = Math.Max(_bytesPerSecond / 10, 4096);   // 每块约 100ms
        for (int i = 0; i < ChunkCount; i++)
        {
            nint data = (nint)NativeMemory.AllocZeroed(capacity);
            nint header = (nint)NativeMemory.AllocZeroed(HeaderSize);
            ((WaveHdr*)header)->Data = data;
            _chunks[i] = new Chunk { Data = data, Header = header, Capacity = capacity };
        }

        ApplyVolume();
        MfLog.Write($"mfsoft: 音频已开 {channels}ch/{sampleRate}Hz/16bit · 缓冲 {ChunkCount}×{capacity} 字节");
        return true;
    }

    public double Volume
    {
        set
        {
            _volume = Math.Clamp(value, 0, 1);
            ApplyVolume();
        }
    }

    private void ApplyVolume()
    {
        if (_handle == 0)
        {
            return;
        }

        uint level = (uint)(_volume * 0xFFFF);
        waveOutSetVolume(_handle, (level << 16) | level);
    }

    /// <summary>把一段 PCM 写进空闲缓冲。返回 false 表示缓冲全忙，调用方稍后重试。</summary>
    public bool Write(nint source, uint length)
    {
        if (_handle == 0 || source == 0 || length == 0)
        {
            return false;
        }

        Reclaim();
        Chunk? free = null;
        foreach (Chunk chunk in _chunks)
        {
            if (!chunk.InFlight)
            {
                free = chunk;
                break;
            }
        }

        if (free is null)
        {
            return false;
        }

        uint take = Math.Min(length, free.Capacity);
        new ReadOnlySpan<byte>((void*)source, (int)take)
            .CopyTo(new Span<byte>((void*)free.Data, (int)free.Capacity));

        WaveHdr* header = (WaveHdr*)free.Header;
        header->Data = free.Data;
        header->BufferLength = take;
        header->BytesRecorded = 0;
        header->User = 0;
        header->Flags = 0;
        header->Loops = 0;
        header->Next = 0;
        header->Reserved = 0;

        uint hr = waveOutPrepareHeader(_handle, free.Header, HeaderSize);
        if (hr != 0)
        {
            return false;
        }

        free.InFlight = true;
        hr = waveOutWrite(_handle, free.Header, HeaderSize);
        if (hr != 0)
        {
            waveOutUnprepareHeader(_handle, free.Header, HeaderSize);
            free.InFlight = false;
            return false;
        }

        BytesWritten += take;
        return true;
    }

    private void Reclaim()
    {
        foreach (Chunk chunk in _chunks)
        {
            if (!chunk.InFlight || (((WaveHdr*)chunk.Header)->Flags & WhdrDone) == 0)
            {
                continue;
            }

            waveOutUnprepareHeader(_handle, chunk.Header, HeaderSize);
            chunk.InFlight = false;
        }
    }

    public void Pause() => waveOutPause(_handle);

    public void Resume() => waveOutRestart(_handle);

    /// <summary>seek：丢掉所有在途音频，把呈现钟基准拨到新位置。</summary>
    public void Reset(double startMediaSeconds)
    {
        if (_handle == 0)
        {
            return;
        }

        waveOutReset(_handle);
        foreach (Chunk chunk in _chunks)
        {
            if (chunk.InFlight)
            {
                waveOutUnprepareHeader(_handle, chunk.Header, HeaderSize);
                chunk.InFlight = false;
            }
        }

        _startMedia = startMediaSeconds;
        var time = new MmTime { Type = TimeBytes };
        _startBytes = waveOutGetPosition(_handle, ref time, (uint)sizeof(MmTime)) == 0
            ? time.Value
            : 0;
    }

    /// <summary>收尾前把已在队列里的音频播完，最多等 <paramref name="milliseconds"/>。</summary>
    public void Drain(int milliseconds)
    {
        if (_handle == 0)
        {
            return;
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < milliseconds)
        {
            Reclaim();
            bool busy = false;
            foreach (Chunk chunk in _chunks)
            {
                busy |= chunk.InFlight;
            }

            if (!busy)
            {
                return;
            }

            Thread.Sleep(10);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_handle != 0)
        {
            waveOutReset(_handle);
            foreach (Chunk? chunk in _chunks)
            {
                if (chunk is null)
                {
                    continue;
                }

                if (chunk.InFlight)
                {
                    waveOutUnprepareHeader(_handle, chunk.Header, HeaderSize);
                    chunk.InFlight = false;
                }

                NativeMemory.Free((void*)chunk.Header);
                NativeMemory.Free((void*)chunk.Data);
            }

            waveOutClose(_handle);
            _handle = 0;
        }
    }
}
