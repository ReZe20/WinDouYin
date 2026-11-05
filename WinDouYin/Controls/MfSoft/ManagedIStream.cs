using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace WinDouYin.Controls.MfSoft;

/// <summary>
/// 把任意托管 <see cref="Stream"/>（本仓是 <c>HttpRangeStream</c>）包成经典 COM IStream，
/// 交给 <c>MFCreateMFByteStreamOnStream</c> → <c>IMFByteStream</c> → Source Reader。
///
/// **为什么不用 CreateStreamOverRandomAccessStream**：它返回的 IStream 是 WinRT CCW，
/// 实测在 MTA 解码线程上调 IStream::Stat 就会让 CLR 崩（0x80131506 Internal CLR error）。
/// Source Reader 必然在自己的 MTA 线程上读流，那条路走不通。
/// 这里自己铺一张非托管 vtable，所有回调都是 [UnmanagedCallersOnly] 静态方法，
/// 不经过任何 RCW/CCW 编组，Native AOT 下也成立。
///
/// 只实现 MF 真正会调的几发：QueryInterface / AddRef / Release / Read / Seek / Stat；
/// 其余按 COM 契约返回 E_NOTIMPL 或 S_OK。流是只读，Write 直接拒绝。
///
/// 生命周期：Create 返回引用计数 1 的 IStream；调用方把它交给 MF 后应 Release 自己那份。
/// 计数归零时释放 GCHandle 与实例内存——也就是那时才松开对托管 Stream 的强引用。
/// </summary>
internal static unsafe class ManagedIStream
{
    // IStream : ISequentialStream : IUnknown —— 14 个槽位，顺序按 objidl.h
    private const int VTableSlots = 14;

    private const int SOk = 0;
    private const int ENoInterface = unchecked((int)0x80004002);
    private const int ENotImpl = unchecked((int)0x80004001);
    private const int EFail = unchecked((int)0x80004005);
    private const int StgEAccessDenied = unchecked((int)0x80030005);
    private const int StgEInvalidPointer = unchecked((int)0x80030009);
    private const int StgEInvalidFunction = unchecked((int)0x80030001);

    /// <summary>宿主注入的日志出口（App 里接 MfLog.Write）；探针不设也能编译运行。</summary>
    internal static Action<string>? Diagnostic;

    private static readonly Guid IidIUnknown = new("00000000-0000-0000-c000-000000000046");
    private static readonly Guid IidISequentialStream = new("0c733a30-2a1c-11ce-ade5-00aa0044773d");
    private static readonly Guid IidIStream = new("0000000c-0000-0000-c000-000000000046");

    [StructLayout(LayoutKind.Sequential)]
    private struct Instance
    {
        public nint VTable;
        public int RefCount;
        public nint Handle;   // GCHandle.ToIntPtr
    }

    private static readonly nint VTable = BuildVTable();

    private static nint BuildVTable()
    {
        nint* vt = (nint*)NativeMemory.AllocZeroed((nuint)(VTableSlots * sizeof(nint)));
        vt[0] = (nint)(delegate* unmanaged[Stdcall]<nint, Guid*, void**, int>)&QueryInterface;
        vt[1] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&AddRef;
        vt[2] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&Release;
        vt[3] = (nint)(delegate* unmanaged[Stdcall]<nint, byte*, uint, uint*, int>)&Read;
        vt[4] = (nint)(delegate* unmanaged[Stdcall]<nint, byte*, uint, uint*, int>)&Write;
        vt[5] = (nint)(delegate* unmanaged[Stdcall]<nint, long, uint, ulong*, int>)&Seek;
        vt[6] = (nint)(delegate* unmanaged[Stdcall]<nint, ulong, int>)&SetSize;
        vt[7] = (nint)(delegate* unmanaged[Stdcall]<nint, nint, ulong, ulong*, ulong*, int>)&CopyTo;
        vt[8] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, int>)&Commit;
        vt[9] = (nint)(delegate* unmanaged[Stdcall]<nint, int>)&Revert;
        vt[10] = (nint)(delegate* unmanaged[Stdcall]<nint, ulong, ulong, uint, int>)&LockRegion;
        vt[11] = (nint)(delegate* unmanaged[Stdcall]<nint, ulong, ulong, uint, int>)&UnlockRegion;
        vt[12] = (nint)(delegate* unmanaged[Stdcall]<nint, byte*, uint, int>)&Stat;
        vt[13] = (nint)(delegate* unmanaged[Stdcall]<nint, nint*, int>)&Clone;
        return (nint)vt;
    }

    /// <summary>包一枚托管流，返回引用计数 1 的 IStream*。</summary>
    public static nint Create(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanSeek)
        {
            throw new ArgumentException("IStream 需要可读且可寻址的流", nameof(stream));
        }

        Instance* p = (Instance*)NativeMemory.AllocZeroed((nuint)sizeof(Instance));
        p->VTable = VTable;
        p->RefCount = 1;
        p->Handle = GCHandle.ToIntPtr(GCHandle.Alloc(stream));
        return (nint)p;
    }

    private static Stream StreamOf(nint self) =>
        (Stream)GCHandle.FromIntPtr(((Instance*)self)->Handle).Target!;

    // ===== IUnknown =====

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int QueryInterface(nint self, Guid* riid, void** ppv)
    {
        if (ppv is null)
        {
            return StgEInvalidPointer;
        }

        *ppv = null;
        if (*riid != IidIUnknown && *riid != IidIStream && *riid != IidISequentialStream)
        {
            return ENoInterface;
        }

        *ppv = (void*)self;
        Interlocked.Increment(ref ((Instance*)self)->RefCount);   // 不能直调 AddRef：UnmanagedCallersOnly
        return SOk;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static uint AddRef(nint self) =>
        (uint)Interlocked.Increment(ref ((Instance*)self)->RefCount);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static uint Release(nint self)
    {
        Instance* p = (Instance*)self;
        int left = Interlocked.Decrement(ref p->RefCount);
        if (left == 0)
        {
            GCHandle.FromIntPtr(p->Handle).Free();
            NativeMemory.Free(p);
        }

        return (uint)Math.Max(left, 0);
    }

    // ===== ISequentialStream =====

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Read(nint self, byte* pv, uint cb, uint* pcbRead)
    {
        if (pcbRead is not null)
        {
            *pcbRead = 0;
        }

        if (pv is null)
        {
            return StgEInvalidPointer;
        }

        try
        {
            Stream stream = StreamOf(self);
            lock (stream)
            {
                // Stream.Read 只承诺「最多读 count 字节」，网络 Range 流经常一次只给一块。
                // COM IStream::Read 的契约是尽量读满 cb（只有 EOF 才允许短读），
                // MF 的 IMFByteStream 会把短读当成「数据不足」，mp4 索引直接解析失败
                // （实测 0xC00D36E5 MF_E_UNSUPPORTED_BYTESTREAM_TYPE）。所以这里必须循环拼满。
                var target = new Span<byte>(pv, checked((int)cb));
                int total = 0;
                while (total < target.Length)
                {
                    int read = stream.Read(target[total..]);
                    if (read <= 0)
                    {
                        break;   // EOF
                    }

                    total += read;
                }

                if (pcbRead is not null)
                {
                    *pcbRead = (uint)total;
                }
            }

            return SOk;
        }
        catch (Exception ex)
        {
            Diagnostic?.Invoke("mfsoft: IStream.Read 异常 " + ex.GetType().Name + " " + ex.Message);
            return EFail;
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Write(nint self, byte* pv, uint cb, uint* pcbWritten)
    {
        if (pcbWritten is not null)
        {
            *pcbWritten = 0;
        }

        return StgEAccessDenied;
    }

    // ===== IStream =====

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Seek(nint self, long dlibMove, uint dwOrigin, ulong* plibNewPosition)
    {
        try
        {
            Stream stream = StreamOf(self);
            lock (stream)
            {
                SeekOrigin origin = dwOrigin switch
                {
                    0 => SeekOrigin.Begin,    // STREAM_SEEK_SET
                    1 => SeekOrigin.Current,  // STREAM_SEEK_CUR
                    2 => SeekOrigin.End,      // STREAM_SEEK_END
                    _ => SeekOrigin.Begin,
                };
                long position = dwOrigin > 2
                    ? stream.Position
                    : stream.Seek(dlibMove, origin);
                if (plibNewPosition is not null)
                {
                    *plibNewPosition = (ulong)Math.Max(position, 0);
                }
            }

            return SOk;
        }
        catch (Exception ex)
        {
            Diagnostic?.Invoke("mfsoft: IStream.Seek 异常 " + ex.GetType().Name + " " + ex.Message);
            return EFail;
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int SetSize(nint self, ulong libNewSize) => StgEInvalidFunction;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int CopyTo(nint self, nint pstm, ulong cb, ulong* pcbRead, ulong* pcbWritten) => ENotImpl;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Commit(nint self, uint grfCommitFlags) => SOk;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Revert(nint self) => SOk;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int LockRegion(nint self, ulong libOffset, ulong cb, uint dwLockType) => ENotImpl;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int UnlockRegion(nint self, ulong libOffset, ulong cb, uint dwLockType) => ENotImpl;

    /// <summary>
    /// STATSTG（x64，共 80 字节）：pwcsName@0 / dwType@8 / cbSize@16 /
    /// mtime@24 / ctime@32 / atime@40 / grfMode@48 / grfLocksSupported@52 /
    /// clsid@56 / grfStateBits@72 / reserved@76。
    /// MF 靠 cbSize 判断流长度，不填就会当成 0 长度的流。
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Stat(nint self, byte* pstatstg, uint grfStatFlag)
    {
        if (pstatstg is null)
        {
            return StgEInvalidPointer;
        }

        for (int i = 0; i < 80; i++)
        {
            pstatstg[i] = 0;
        }

        try
        {
            *(uint*)(pstatstg + 8) = 2;   // STGTY_STREAM
            *(ulong*)(pstatstg + 16) = (ulong)Math.Max(StreamOf(self).Length, 0);
            *(uint*)(pstatstg + 48) = 0;  // STGM_READ
            return SOk;
        }
        catch (Exception ex)
        {
            Diagnostic?.Invoke("mfsoft: IStream.Stat 异常 " + ex.GetType().Name + " " + ex.Message);
            return EFail;
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Clone(nint self, nint* ppstm)
    {
        if (ppstm is not null)
        {
            *ppstm = 0;
        }

        return ENotImpl;
    }
}
