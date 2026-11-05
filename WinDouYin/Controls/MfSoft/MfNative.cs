using System.Runtime.InteropServices;

namespace WinDouYin.Controls.MfSoft;

/// <summary>
/// MF 软解后端用到的原生面。**只用 P/Invoke + vtable 直调**：不声明整份 COM 接口、
/// 不用 [ComImport]、不引 CsWin32，这套写法在 Native AOT 下原样可用
/// （[ComImport] 那条最省事的路官方明确不支持 AOT）。
///
/// 槽位逐个对过本机 Windows SDK 头文件（10.0.26100.0）：
///   IMFSourceReader（mfreadwrite.h）：3 GetStreamSelection / 4 SetStreamSelection /
///     5 GetNativeMediaType / 6 GetCurrentMediaType / 7 SetCurrentMediaType /
///     8 SetCurrentPosition / 9 ReadSample / 10 Flush / 12 GetPresentationAttribute
///   IMFAttributes（mfobjects.h，30 个方法）：7 GetUINT32 / 8 GetUINT64 /
///     10 GetGUID / 21 SetUINT32 / 24 SetGUID / 32 CopyAllItems
///   IMFSample : IMFAttributes（自有方法从 33 起）：41 ConvertToContiguousBuffer
///   IMFMediaBuffer：3 Lock / 4 Unlock
///
/// 别凭记忆改槽位。两个已经踩过的坑：
///   · SetCurrentMediaType 中间夹着一个 _Reserved_ DWORD*，必须传 NULL，少传一路 E_INVALIDARG；
///   · 半成品媒体类型（只给 major+subtype）会被拒，要 GetNativeMediaType + CopyAllItems 克隆后改 subtype。
/// </summary>
internal static unsafe class MfNative
{
    public const int MfVersion = 0x00020070;   // MF_SDK_VERSION(2)<<16 | MF_API_VERSION(0x70)
    public const uint MfStartupFull = 0;

    public const uint AllStreams = 0xFFFFFFFE;
    public const uint AnyStream = 0xFFFFFFFE;         // MF_SOURCE_READER_ANY_STREAM
    public const uint FirstAudioStream = 0xFFFFFFFD;  // MF_SOURCE_READER_FIRST_AUDIO_STREAM
    public const uint FirstVideoStream = 0xFFFFFFFC;
    public const uint MediaSource = 0xFFFFFFFF;   // MF_SOURCE_READER_MEDIASOURCE

    // mfreadwrite.h: ERROR=0x1, ENDOFSTREAM=0x2, NEWSTREAM=0x4, ...
    // 曾把 EOS 抄成 0x1（其实是 ERROR），结果真到末尾不触发 Ended、解码线程空转，
    // 真出错时反倒被当成"播完"静默吞掉。
    public const uint ReaderFlagError = 0x1;
    public const uint ReaderFlagEndOfStream = 0x2;
    public const uint ReaderFlagNewStream = 0x4;
    public const uint ReaderFlagNativeMediaTypeChanged = 0x10;
    public const uint ReaderFlagCurrentMediaTypeChanged = 0x20;
    public const uint ReaderFlagStreamTick = 0x100;

    // mfapi.h / mfidl.h / mfreadwrite.h 原文
    public static readonly Guid MajorTypeKey = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    public static readonly Guid SubTypeKey = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    public static readonly Guid FrameSizeKey = new("1652c33d-d6b2-4012-b834-72030849a37d");
    public static readonly Guid DefaultStrideKey = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    public static readonly Guid MediaTypeVideo = new("73646976-0000-0010-8000-00aa00389b71");
    public static readonly Guid VideoFormatNv12 = new("3231564e-0000-0010-8000-00aa00389b71");
    public static readonly Guid MediaTypeAudio = new("73647561-0000-0010-8000-00aa00389b71");
    public static readonly Guid AudioFormatPcm = new("00000001-0000-0010-8000-00aa00389b71");
    public static readonly Guid YuvMatrixKey = new("3e23d450-2c75-4d25-a00e-b91670d12327");
    public static readonly Guid AudioNumChannelsKey = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    public static readonly Guid AudioSamplesPerSecondKey = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    public static readonly Guid AudioBitsPerSampleKey = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    public static readonly Guid AudioBlockAlignmentKey = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    public static readonly Guid AudioAvgBytesPerSecondKey = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    public static readonly Guid NominalRangeKey = new("c21b8ee5-b956-4071-8daf-325edf5cab11");
    public static readonly Guid PdDurationKey = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");

    public const uint StgmRead = 0;
    public const uint StgmShareDenyWrite = 0x20;
    public const uint CoInitMultithreaded = 0;
    public const ushort VtI8 = 20;
    public const ushort VtUi8 = 21;   // MF_PD_DURATION 实测给的是 VT_UI8，别只认 VT_I8

    // ===== 进程级 MF 初始化 =====
    // MFStartup/MFShutdown 是引用计数，整个进程只要一次；多个舞台反复 Open 不能各起各的。

    private static readonly object StartupGate = new();
    private static bool _started;

    public static void EnsureStarted()
    {
        lock (StartupGate)
        {
            if (_started)
            {
                return;
            }

            int hr = MFStartup(MfVersion, MfStartupFull);
            if (hr < 0)
            {
                throw new InvalidOperationException("MFStartup 失败 " + HResult(hr));
            }

            _started = true;
        }
    }

    // ===== 入口 =====

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFStartup(int version, uint flags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateAttributes(out nint attributes, uint initialSize);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateMediaType(out nint mediaType);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateMFByteStreamOnStream(nint stream, out nint byteStream);

    [DllImport("mfreadwrite.dll", ExactSpelling = true)]
    public static extern int MFCreateSourceReaderFromByteStream(nint byteStream, nint attributes, out nint reader);

    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int MFCreateSourceReaderFromURL(string url, nint attributes, out nint reader);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int SHCreateStreamOnFileEx(
        string file, uint mode, uint attributes, bool create, nint template, out nint stream);

    [DllImport("ole32.dll", ExactSpelling = true)]
    public static extern int CoInitializeEx(nint reserved, uint coInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    public static extern void CoUninitialize();

    // ===== vtable =====

    public static void* Slot(nint instance, int index) => ((void**)*(void**)instance)[index];

    public static int Release(nint instance) =>
        instance == 0 ? 0 : (int)((delegate* unmanaged<nint, uint>)Slot(instance, 2))(instance);

    public static int SetUint32(nint attributes, ref Guid key, uint value)
    {
        fixed (Guid* pk = &key)
        {
            return ((delegate* unmanaged<nint, Guid*, uint, int>)Slot(attributes, 21))(attributes, pk, value);
        }
    }

    public static int GetUint32(nint attributes, ref Guid key, out uint value)
    {
        value = 0;
        fixed (Guid* pk = &key)
        fixed (uint* pv = &value)
        {
            return ((delegate* unmanaged<nint, Guid*, uint*, int>)Slot(attributes, 7))(attributes, pk, pv);
        }
    }

    public static int GetUint64(nint attributes, ref Guid key, out ulong value)
    {
        value = 0;
        fixed (Guid* pk = &key)
        fixed (ulong* pv = &value)
        {
            return ((delegate* unmanaged<nint, Guid*, ulong*, int>)Slot(attributes, 8))(attributes, pk, pv);
        }
    }

    public static int SetGuid(nint attributes, ref Guid key, ref Guid value)
    {
        fixed (Guid* pk = &key)
        fixed (Guid* pv = &value)
        {
            return ((delegate* unmanaged<nint, Guid*, Guid*, int>)Slot(attributes, 24))(attributes, pk, pv);
        }
    }

    public static int GetGuid(nint attributes, ref Guid key, out Guid value)
    {
        value = Guid.Empty;
        fixed (Guid* pk = &key)
        fixed (Guid* pv = &value)
        {
            return ((delegate* unmanaged<nint, Guid*, Guid*, int>)Slot(attributes, 10))(attributes, pk, pv);
        }
    }

    public static int SetStreamSelection(nint reader, uint stream, bool selected) =>
        ((delegate* unmanaged<nint, uint, int, int>)Slot(reader, 4))(reader, stream, selected ? 1 : 0);

    public static int SetCurrentMediaType(nint reader, uint stream, nint mediaType) =>
        ((delegate* unmanaged<nint, uint, uint*, nint, int>)Slot(reader, 7))(reader, stream, null, mediaType);

    public static int GetCurrentMediaType(nint reader, uint stream, out nint mediaType)
    {
        mediaType = 0;
        fixed (nint* p = &mediaType)
        {
            return ((delegate* unmanaged<nint, uint, nint*, int>)Slot(reader, 6))(reader, stream, p);
        }
    }

    public static int GetNativeMediaType(nint reader, uint stream, uint index, out nint mediaType)
    {
        mediaType = 0;
        fixed (nint* p = &mediaType)
        {
            return ((delegate* unmanaged<nint, uint, uint, nint*, int>)Slot(reader, 5))(reader, stream, index, p);
        }
    }

    public static int CopyAllItems(nint source, nint destination) =>
        ((delegate* unmanaged<nint, nint, int, int>)Slot(source, 32))(source, destination, 0);

    /// <summary>
    /// SetCurrentPosition(GUID_NULL, VT_I8 100ns)。PROPVARIANT 在 x64 下前 8 字节是
    /// vt + 3 个保留字，第 8 字节起放 LONGLONG；这里自己铺 32 字节免得引结构体。
    /// </summary>
    public static int SetCurrentPosition(nint reader, long ticks100Ns)
    {
        byte* variant = stackalloc byte[32];
        for (int i = 0; i < 32; i++)
        {
            variant[i] = 0;
        }

        *(ushort*)variant = VtI8;
        *(long*)(variant + 8) = ticks100Ns;
        Guid nullGuid = Guid.Empty;
        return ((delegate* unmanaged<nint, Guid*, byte*, int>)Slot(reader, 8))(reader, &nullGuid, variant);
    }

    public static int Flush(nint reader, uint stream) =>
        ((delegate* unmanaged<nint, uint, int>)Slot(reader, 10))(reader, stream);

    /// <summary>取 MF_PD_DURATION（100ns）。不是所有源都给，失败返回 0。</summary>
    public static long GetDuration(nint reader)
    {
        byte* variant = stackalloc byte[32];
        for (int i = 0; i < 32; i++)
        {
            variant[i] = 0;
        }

        Guid key = PdDurationKey;
        int hr = ((delegate* unmanaged<nint, uint, Guid*, byte*, int>)Slot(reader, 12))(
            reader, MediaSource, &key, variant);
        ushort vt = *(ushort*)variant;
        if (hr < 0 || (vt != VtI8 && vt != VtUi8))
        {
            return 0;
        }

        return *(long*)(variant + 8);
    }

    /// <summary>媒体类型变化时重新读一次尺寸：没变就继续画，变了宿主才需要重建位图。</summary>
    public static bool TryGetFrameSize(nint reader, out int width, out int height, out int stride)
    {
        width = height = stride = 0;
        if (GetCurrentMediaType(reader, FirstVideoStream, out nint type) < 0 || type == 0)
        {
            return false;
        }

        Guid sizeKey = FrameSizeKey;
        GetUint64(type, ref sizeKey, out ulong packed);
        width = (int)(packed >> 32);
        height = (int)(packed & 0xFFFFFFFF);

        Guid strideKey = DefaultStrideKey;
        if (GetUint32(type, ref strideKey, out uint raw) >= 0 && raw > 0)
        {
            stride = (int)raw;
        }

        if (stride <= 0)
        {
            stride = width;
        }

        Release(type);
        return width > 0 && height > 0;
    }

    public static int ReadSample(
        nint reader, uint stream, out uint actualStream, out uint flags, out long timestamp, out nint sample)
    {
        actualStream = 0;
        flags = 0;
        timestamp = 0;
        sample = 0;
        fixed (uint* pa = &actualStream)
        fixed (uint* pf = &flags)
        fixed (long* pt = &timestamp)
        fixed (nint* ps = &sample)
        {
            // 参数顺序：streamIndex / controlFlags / *actualStream / *flags / *timestamp / **sample
            return ((delegate* unmanaged<nint, uint, uint, uint*, uint*, long*, nint*, int>)Slot(reader, 9))(
                reader, stream, 0, pa, pf, pt, ps);
        }
    }

    public static int ConvertToContiguousBuffer(nint sample, out nint buffer)
    {
        buffer = 0;
        fixed (nint* p = &buffer)
        {
            return ((delegate* unmanaged<nint, nint*, int>)Slot(sample, 41))(sample, p);
        }
    }

    public static int Lock(nint buffer, out nint pointer, out uint maxLength, out uint currentLength)
    {
        pointer = 0;
        maxLength = 0;
        currentLength = 0;
        fixed (nint* pp = &pointer)
        fixed (uint* pm = &maxLength)
        fixed (uint* pc = &currentLength)
        {
            return ((delegate* unmanaged<nint, nint*, uint*, uint*, int>)Slot(buffer, 3))(buffer, pp, pm, pc);
        }
    }

    public static int Unlock(nint buffer) =>
        ((delegate* unmanaged<nint, int>)Slot(buffer, 4))(buffer);

    public static string HResult(int hr) => $"0x{(uint)hr:X8}";
}
