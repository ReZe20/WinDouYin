#if !HAS_UNO
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace WinDouYin.Controls;

/// <summary>
/// P/Invoke wrapper around the C++ player's C ABI
/// (`windouyin_player.dll`). The DLL is built from the same player core as the
/// probes and only exposes composition-swap-chain playback.
/// </summary>
internal static class NativePlayerApi
{
    private const string Dll = "windouyin_player.dll";

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr wdy_player_create();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void wdy_player_destroy(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void wdy_device_trim();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_open(
        IntPtr handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        uint width,
        uint height,
        float scaleX,
        float scaleY);

    /// <summary>候场预载：小池解首帧并上屏，保留已打开的 demux + 包窗口；不建音频与解码线程。</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_open_preload(
        IntPtr handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        uint width,
        uint height,
        float scaleX,
        float scaleY);

    /// <summary>把预载票据升级成完整播放管线（沿用已打开的 demux + 包窗口，不重开网络）。</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_promote(IntPtr handle, double volume);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_can_promote(IntPtr handle);

    /// <summary>候场挂起：释放解码/解复用/音频，保留 swapchain 末帧。</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void wdy_player_suspend(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_resume(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_is_suspended(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_get_swap_chain(IntPtr handle, out IntPtr swapChain);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_render(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_resize(
        IntPtr handle,
        uint width,
        uint height,
        float scaleX,
        float scaleY);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void wdy_player_set_paused(IntPtr handle, int paused);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void wdy_player_cancel(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void wdy_player_toggle_pause(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_seek(IntPtr handle, double seconds);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_is_seeking(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void wdy_player_set_volume(IntPtr handle, double volume);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_set_super_resolution(IntPtr handle, int mode, float scale);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_get_content_rect(
        IntPtr handle,
        out uint x,
        out uint y,
        out uint width,
        out uint height);

    // Phase 3 上下文预取：把一块写进 native 的共享范围缓存（不是播放句柄，静态入口）。
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_cache_put(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string videoId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string qualityKey,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string objectId,
        ulong totalLen,
        ulong block,
        [In] byte[] data,
        nuint dataLen,
        byte priority,
        int pinned);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern ulong wdy_player_cache_used_bytes();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void wdy_player_set_high_performance(int enabled);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void wdy_player_cache_set_enabled(int enabled);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_cache_clear();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_cache_has(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string videoId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string qualityKey,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string objectId,
        ulong block);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_set_content_rect(
        IntPtr handle,
        uint x,
        uint y,
        uint width,
        uint height);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_set_b2lite_activity(
        IntPtr handle,
        uint sourceWidth,
        uint sourceHeight,
        [In] float[] rowPct,
        nuint rowLength,
        [In] float[] columnPct,
        nuint columnLength);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_set_b2lite_activity_with_luma(
        IntPtr handle,
        uint sourceWidth,
        uint sourceHeight,
        [In] float[] rowPct,
        nuint rowLength,
        [In] float[] columnPct,
        nuint columnLength,
        [In] byte[] luma,
        nuint lumaLength,
        uint lumaWidth,
        uint lumaHeight,
        nuint lumaStride);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_set_b2lite_counts_with_luma(
        IntPtr handle,
        uint sourceWidth,
        uint sourceHeight,
        [In] ulong[] rowCounts,
        nuint rowLength,
        [In] ulong[] columnCounts,
        nuint columnLength,
        ulong frames,
        [In] byte[]? luma,
        nuint lumaLength,
        uint lumaWidth,
        uint lumaHeight,
        nuint lumaStride);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern double wdy_player_position(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern double wdy_player_duration(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_video_width(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_video_height(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_is_paused(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_has_frame(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void wdy_player_stop(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_last_error(IntPtr handle, IntPtr buffer, UIntPtr length);

    /// <summary>原生侧全局活对象计数（一行文本）；只读诊断，任何线程可调。</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int wdy_player_stats(IntPtr buffer, int capacity);
}

public sealed partial class NativePlayer : IDisposable
{
    private IntPtr _handle;

    /// <summary>
    /// 句柄的生死门：<see cref="Cancel"/> 在 UI 线程调用、<see cref="Dispose"/> 在 presenter worker
    /// 线程调用，两者不互斥就是 use-after-free（Cancel 刚判完非空、Destroy 已经把对象放掉，
    /// 原生侧随后就 abort，表现为 0xc000027b / E_ABORT、无错误文本）。持锁做原生调用，
    /// Destroy 必须等这一发 Cancel 返回。
    /// </summary>
    private readonly object _handleGate = new();

    private static int _liveHandles;

    /// <summary>C# 侧还没 Dispose 的播放句柄数：与 native players 计数对上才说明包装层没漏释放。</summary>
    public static int LiveHandles => Volatile.Read(ref _liveHandles);

    /// <summary>让共享 D3D11 设备做一次 IDXGIDevice3::Trim（native 里与 open/拆台互斥）。</summary>
    public static void TrimSharedDevice()
    {
        try
        {
            NativePlayerApi.wdy_device_trim();
        }
        catch
        {
            /* 回收失败不影响功能 */
        }
    }

    /// <summary>读原生全局活对象计数（players/sources/decoders/devices/surf…）。</summary>
    internal static string NativeStats()
    {
        try
        {
            int needed = NativePlayerApi.wdy_player_stats(IntPtr.Zero, 0);
            if (needed <= 0)
            {
                return string.Empty;
            }

            IntPtr buffer = Marshal.AllocHGlobal(needed + 1);
            try
            {
                NativePlayerApi.wdy_player_stats(buffer, needed + 1);
                return Marshal.PtrToStringUTF8(buffer) ?? string.Empty;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return "unavailable";
        }
    }

    public NativePlayer()
    {
        _handle = NativePlayerApi.wdy_player_create();
        if (_handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("windouyin_player.dll: wdy_player_create 返回空");
        }

        Interlocked.Increment(ref _liveHandles);
    }

    public bool IsOpen => _handle != IntPtr.Zero && NativePlayerApi.wdy_player_has_frame(_handle) != 0;

    public bool IsSeeking => _handle != IntPtr.Zero && NativePlayerApi.wdy_player_is_seeking(_handle) != 0;

    public bool HasFrame => _handle != IntPtr.Zero && NativePlayerApi.wdy_player_has_frame(_handle) != 0;

    public bool IsPaused => _handle != IntPtr.Zero && NativePlayerApi.wdy_player_is_paused(_handle) != 0;

    public double Position => _handle == IntPtr.Zero ? 0 : NativePlayerApi.wdy_player_position(_handle);

    public double Duration => _handle == IntPtr.Zero ? 0 : NativePlayerApi.wdy_player_duration(_handle);

    public int VideoWidth => _handle == IntPtr.Zero ? 0 : NativePlayerApi.wdy_player_video_width(_handle);

    public int VideoHeight => _handle == IntPtr.Zero ? 0 : NativePlayerApi.wdy_player_video_height(_handle);

    public void Open(string path, uint width, uint height, float scaleX, float scaleY)
    {
        ThrowIfDisposed();
        int rc = NativePlayerApi.wdy_player_open(_handle, path, width, height, scaleX, scaleY);
        if (rc != 0)
        {
            throw new InvalidOperationException($"native-player open 失败 {rc}: {LastError()}");
        }
    }

    /// <summary>候场预载（迷你池 + 首帧上屏 + 保留 demux/包窗口）。</summary>
    public void OpenPreload(string path, uint width, uint height, float scaleX, float scaleY)
    {
        ThrowIfDisposed();
        int rc = NativePlayerApi.wdy_player_open_preload(_handle, path, width, height, scaleX, scaleY);
        if (rc != 0)
        {
            throw new InvalidOperationException($"native-player open_preload 失败 {rc}: {LastError()}");
        }
    }

    public bool CanPromote => _handle != IntPtr.Zero && NativePlayerApi.wdy_player_can_promote(_handle) != 0;

    /// <summary>预载票据升级为完整播放管线；失败时调用方应回退冷开。</summary>
    public bool Promote(double volume)
    {
        ThrowIfDisposed();
        return NativePlayerApi.wdy_player_promote(_handle, volume) == 0;
    }

    public void Suspend()
    {
        if (_handle != IntPtr.Zero)
        {
            NativePlayerApi.wdy_player_suspend(_handle);
        }
    }

    public bool Resume()
    {
        if (_handle == IntPtr.Zero)
        {
            return false;
        }
        return NativePlayerApi.wdy_player_resume(_handle) == 0;
    }

    public bool IsSuspended => _handle != IntPtr.Zero && NativePlayerApi.wdy_player_is_suspended(_handle) != 0;

    public IntPtr GetSwapChain()
    {
        ThrowIfDisposed();
        int rc = NativePlayerApi.wdy_player_get_swap_chain(_handle, out IntPtr swapChain);
        if (rc != 0 || swapChain == IntPtr.Zero)
        {
            throw new InvalidOperationException($"native-player get_swap_chain 失败 {rc}: {LastError()}");
        }
        return swapChain;
    }

    private string _lastRenderError = string.Empty;

    public bool Render()
    {
        if (_handle == IntPtr.Zero)
        {
            return false;
        }
        int rc = NativePlayerApi.wdy_player_render(_handle);
        if (rc == 0)
        {
            _lastRenderError = string.Empty;
            return true;
        }
        // 以前这里把失败直接吞掉：D3D11/解码错误只会让画面停在最后一帧，
        // 日志里什么也没有。把第一条错误抬到 mf.log，后续同类错误不刷屏。
        string error = LastError();
        if (!string.Equals(error, _lastRenderError, StringComparison.Ordinal))
        {
            _lastRenderError = error;
            MfLog.Write("native-player: render failed · " +
                (error.Length == 0 ? $"rc={rc}" : error));
        }
        return false;
    }

    public void Resize(uint width, uint height, float scaleX, float scaleY)
    {
        if (_handle != IntPtr.Zero)
        {
            int rc = NativePlayerApi.wdy_player_resize(_handle, width, height, scaleX, scaleY);
            if (rc != 0)
            {
                throw new InvalidOperationException($"native-player resize 失败 {rc}: {LastError()}");
            }
        }
    }

    public void SetPaused(bool paused)
    {
        if (_handle != IntPtr.Zero)
        {
            NativePlayerApi.wdy_player_set_paused(_handle, paused ? 1 : 0);
        }
    }

    public void Cancel()
    {
        lock (_handleGate)
        {
            if (_handle != IntPtr.Zero)
            {
                NativePlayerApi.wdy_player_cancel(_handle);
            }
        }
    }

    public void TogglePause()
    {
        if (_handle != IntPtr.Zero)
        {
            NativePlayerApi.wdy_player_toggle_pause(_handle);
        }
    }

    public bool Seek(double seconds)
    {
        if (_handle == IntPtr.Zero)
        {
            return false;
        }
        return NativePlayerApi.wdy_player_seek(_handle, seconds) == 0;
    }

    /// <summary>超分档：0=off，1=FSR 1.0，2=NVIDIA VSR，3=Intel VSR；scale &lt;= 0 为 Auto。</summary>
    public bool SetSuperResolution(int mode, float scale)
    {
        if (_handle == IntPtr.Zero)
        {
            return false;
        }

        int rc = NativePlayerApi.wdy_player_set_super_resolution(_handle, mode, scale);
        if (rc != 0)
        {
            MfLog.Write($"native-player: set super resolution 失败 rc={rc} · {LastError()}");
            return false;
        }
        return true;
    }

    public void SetVolume(double volume)
    {
        if (_handle != IntPtr.Zero)
        {
            NativePlayerApi.wdy_player_set_volume(_handle, volume);
        }
    }

    /// <summary>Sets a coded-source crop; zero dimensions restore full frame.</summary>
    public bool SetContentRect(uint x, uint y, uint width, uint height)
    {
        bool ok = _handle != IntPtr.Zero
            && NativePlayerApi.wdy_player_set_content_rect(_handle, x, y, width, height) == 0;
        MfLog.Write($"native-player: set content rect {width}x{height}+{x}+{y} · ok={ok} · handle=0x{_handle.ToInt64():X}");
        return ok;
    }

    /// <summary>Feeds B2-Lite row/column percentages; Rust computes and applies the crop.</summary>
    public bool SetB2LiteActivity(uint sourceWidth, uint sourceHeight, float[] rowPct, float[] columnPct)
    {
        return SetB2LiteActivity(sourceWidth, sourceHeight, rowPct, columnPct, null, 0, 0);
    }

    /// <summary>Feeds B2-Lite stats + optional decimated shadow luma; Rust applies the crop.</summary>
    public bool SetB2LiteActivity(
        uint sourceWidth,
        uint sourceHeight,
        float[] rowPct,
        float[] columnPct,
        byte[]? luma,
        uint lumaWidth,
        uint lumaHeight)
    {
        if (_handle == IntPtr.Zero)
        {
            return false;
        }
        if (luma is null || lumaWidth == 0 || lumaHeight == 0)
        {
            return NativePlayerApi.wdy_player_set_b2lite_activity(
                _handle, sourceWidth, sourceHeight,
                rowPct, (nuint)rowPct.Length,
                columnPct, (nuint)columnPct.Length) == 0;
        }
        return NativePlayerApi.wdy_player_set_b2lite_activity_with_luma(
            _handle, sourceWidth, sourceHeight,
            rowPct, (nuint)rowPct.Length,
            columnPct, (nuint)columnPct.Length,
            luma, (nuint)luma.Length, lumaWidth, lumaHeight, (nuint)lumaWidth) == 0;
    }

    public bool SetB2LiteCounts(
        uint sourceWidth,
        uint sourceHeight,
        ulong[] rowCounts,
        ulong[] columnCounts,
        ulong frames,
        byte[]? luma,
        uint lumaWidth,
        uint lumaHeight)
    {
        if (_handle == IntPtr.Zero || rowCounts.Length == 0 || columnCounts.Length == 0 || frames == 0)
        {
            return false;
        }
        bool ok = NativePlayerApi.wdy_player_set_b2lite_counts_with_luma(
            _handle, sourceWidth, sourceHeight,
            rowCounts, (nuint)rowCounts.Length,
            columnCounts, (nuint)columnCounts.Length,
            frames,
            luma, (nuint)(luma?.Length ?? 0),
            lumaWidth, lumaHeight, (nuint)lumaWidth) == 0;
        if (luma is not null)
        {
            if (ok && TryGetContentRect(out uint x, out uint y, out uint width, out uint height))
            {
                MfLog.Write($"b2-shadow: final rect {width}x{height}+{x}+{y}");
            }
            else
            {
                MfLog.Write($"b2-shadow: final rect 未应用 · ok={ok} · luma={luma.Length}");
            }
        }
        return ok;
    }

    public bool TryGetContentRect(out uint x, out uint y, out uint width, out uint height)
    {
        x = y = width = height = 0;
        return _handle != IntPtr.Zero
            && NativePlayerApi.wdy_player_get_content_rect(
                _handle, out x, out y, out width, out height) == 0;
    }

    public void Stop()
    {
        if (_handle != IntPtr.Zero)
        {
            NativePlayerApi.wdy_player_stop(_handle);
        }
    }

    public string LastError()
    {
        if (_handle == IntPtr.Zero)
        {
            return string.Empty;
        }
        int needed = NativePlayerApi.wdy_player_last_error(_handle, IntPtr.Zero, UIntPtr.Zero);
        if (needed <= 0)
        {
            return string.Empty;
        }
        IntPtr buffer = Marshal.AllocHGlobal(needed + 1);
        try
        {
            // last_error's `length` is the buffer capacity (including room for
            // the NUL). Pass needed+1, not needed, or the native side copies
            // only needed-1 bytes and drops the last character.
            NativePlayerApi.wdy_player_last_error(_handle, buffer, (UIntPtr)(uint)(needed + 1));
            return Marshal.PtrToStringUTF8(buffer) ?? string.Empty;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private void ThrowIfDisposed()
    {
        if (_handle == IntPtr.Zero)
        {
            throw new ObjectDisposedException(nameof(NativePlayer));
        }
    }

    public void Dispose()
    {
        // 持锁做 destroy：任何还在 gate 里的 Cancel/属性读取要么已经返回，要么等它做完；
        // 反过来 destroy 也不会在两枚原生调用中间把对象抽走。
        lock (_handleGate)
        {
            if (_handle == IntPtr.Zero)
            {
                return;
            }

            IntPtr handle = _handle;
            _handle = IntPtr.Zero;
            NativePlayerApi.wdy_player_destroy(handle);
            Interlocked.Decrement(ref _liveHandles);
        }
    }
}
#endif
