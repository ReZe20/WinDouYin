#if !HAS_UNO
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace WinDouYin.Controls.Vlc4;

/// <summary>
/// libVLC 4.0 的最小 P/Invoke 面。与 <c>tools/Vlc4Probe</c> 同一份口径，另补了播放控制与音频。
///
/// 不用 LibVLCSharp：它 3.10 只绑 3.x，<c>libvlc_video_set_output_callbacks</c> 在托管层压根没有。
/// 4.0 又把 <c>libvlc_time_t</c> 从毫秒改成微秒、<c>libvlc_media_player_event_attach</c> 整枚删掉
/// （事件改走 <c>libvlc_media_player_new</c> 的 cbs 结构），所以这个后端**不用事件**，
/// 状态/时间一律轮询，少一处 ABI 风险。
///
/// 结构体一律按 C 布局手写：C 的 <c>bool</c> 是 1 字节，C# 默认会 marshal 成 4 字节 BOOL。
/// </summary>
internal static class Vlc4Native
{
    internal const int EngineD3D11 = 3;          // libvlc_video_engine_t：disable0/opengl1/gles2 2/d3d11 3
    internal const int DxgiFormatBGRA8 = 87;     // DXGI_FORMAT_B8G8R8A8_UNORM

    /// <summary>libvlc_state_t：Nothing0/Opening1/Buffering2/Playing3/Paused4/Stopped5/Ended6/Error7</summary>
    internal const int StateEnded = 6;

    // ── 实例与播放器 ──────────────────────────────────────────────

    [DllImport("libvlc", EntryPoint = "libvlc_new", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr libvlc_new_raw(int argc, IntPtr argv);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void libvlc_release(IntPtr instance);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr libvlc_get_version();

    /// <summary>
    /// 4.0 起多了一对 <c>(cbs, cbs_opaque)</c>；不接管事件就传 NULL。
    /// 按 3.x 的单参数调会让 <c>cbs</c> 拿到栈上垃圾值，<c>assert(cbs->version &lt;= 0)</c> 直接崩。
    /// </summary>
    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr libvlc_media_player_new(IntPtr instance, IntPtr cbs, IntPtr cbsOpaque);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void libvlc_media_player_set_media(IntPtr mp, IntPtr media);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr libvlc_media_player_get_media(IntPtr mp);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int libvlc_media_player_play(IntPtr mp);

    /// <summary>4.0 没有 <c>libvlc_media_player_stop</c> 这枚导出了，只有异步版。</summary>
    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void libvlc_media_player_stop_async(IntPtr mp);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void libvlc_media_player_release(IntPtr mp);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int libvlc_media_player_get_state(IntPtr mp);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int libvlc_media_player_is_playing(IntPtr mp);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void libvlc_media_player_set_pause(IntPtr mp, int doPause);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern long libvlc_media_player_get_time(IntPtr mp);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void libvlc_media_player_set_time(IntPtr mp, long time);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern long libvlc_media_player_get_length(IntPtr mp);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern float libvlc_media_player_get_position(IntPtr mp);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void libvlc_media_player_set_position(IntPtr mp, float position);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int libvlc_media_player_set_rate(IntPtr mp, float rate);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern float libvlc_media_player_get_rate(IntPtr mp);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int libvlc_audio_set_volume(IntPtr mp, int volume);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int libvlc_audio_set_mute(IntPtr mp, int mute);

    /// <summary>
    /// 取当前视频的真实像素尺寸。3.x/4.0 都是 <c>(mp, num, unsigned* w, unsigned* h)</c>，
    /// 成功返回 0。舞台要拿它算画面比例，不能用我们上报的画布尺寸代替。
    /// </summary>
    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int libvlc_video_get_size(IntPtr mp, uint num, out uint width, out uint height);

    // ── 媒体 ────────────────────────────────────────────────────

    /// <summary>
    /// 4.0 的 <c>libvlc_media_new_location(const char *mrl)</c>：**不再要 instance**。
    /// 本地文件走 <see cref="libvlc_media_new_path"/>（同样只有一个参数）。
    /// </summary>
    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr libvlc_media_new_location(IntPtr mrlUtf8);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr libvlc_media_new_path(IntPtr pathUtf8);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void libvlc_media_add_option(IntPtr media, IntPtr optionUtf8);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void libvlc_media_release(IntPtr media);

    // ── 输出回调 ─────────────────────────────────────────────────

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int libvlc_video_set_output_callbacks(
        IntPtr mp, int engine,
        IntPtr setup, IntPtr cleanup, IntPtr window,
        IntPtr updateOutput, IntPtr swap, IntPtr makeCurrent,
        IntPtr getProcAddress, IntPtr metadata, IntPtr selectPlane,
        IntPtr opaque);

    /// <summary>window_cb 里 VLC 交给宿主的"报尺寸"入口；不上报它就不建 vout。</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void ResizeReportCb(IntPtr reportOpaque, uint width, uint height);

    // ── Win32 ───────────────────────────────────────────────────

    /// <summary>VLC 的解码/音频线程是它自己起的，可能落在没有 COM 单元的后台线程上。</summary>
    [DllImport("ole32.dll")]
    internal static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    /// <summary>VLC 要一枚 Windows Mutex 串行化共享 context 的访问。</summary>
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr CreateMutexW(IntPtr attrs, bool initialOwner, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool CloseHandle(IntPtr handle);

    // ── 回调签名（全部 cdecl，bool 一个字节）──────────────────────

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal delegate bool SetupCb(ref IntPtr opaque, in SetupDeviceCfg cfg, out SetupDeviceInfo info);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void CleanupCb(IntPtr opaque);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void WindowCb(
        IntPtr opaque, IntPtr reportResize, IntPtr reportMouseMove,
        IntPtr reportMousePress, IntPtr reportMouseRelease, IntPtr reportOpaque);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal delegate bool UpdateOutputCb(IntPtr opaque, in RenderCfg cfg, ref OutputCfg output);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void SwapCb(IntPtr opaque);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal delegate bool MakeCurrentCb(IntPtr opaque, [MarshalAs(UnmanagedType.U1)] bool enter);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr GetProcAddressCb(IntPtr opaque, [MarshalAs(UnmanagedType.LPStr)] string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void MetadataCb(IntPtr opaque, int type, IntPtr metadata);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal delegate bool SelectPlaneCb(IntPtr opaque, UIntPtr plane, IntPtr output);

    // ── 结构体 ──────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    internal struct SetupDeviceCfg
    {
        [MarshalAs(UnmanagedType.I1)] public bool HardwareDecoding;
    }

    /// <summary>union 里只用到 d3d11 那一支：{ device_context, context_mutex }。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct SetupDeviceInfo
    {
        public IntPtr DeviceContext;
        public IntPtr ContextMutex;
    }

    /// <summary>渲染需求（VLC → 应用）。bool 后自带 3 字节 padding。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct RenderCfg
    {
        public uint Width;
        public uint Height;
        public uint BitDepth;
        [MarshalAs(UnmanagedType.I1)] public bool FullRange;
        public int Colorspace;
        public int Primaries;
        public int Transfer;
        public IntPtr Device;
    }

    /// <summary>
    /// 输出格式（应用 → VLC）。首字段是 union（最大成员两个指针 = 16 字节），
    /// 按 4 字节 int 排会让后面整片错位。总 40 字节。
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    internal struct OutputCfg
    {
        [FieldOffset(0)] public int DxgiFormat;
        [FieldOffset(16)] [MarshalAs(UnmanagedType.I1)] public bool FullRange;
        [FieldOffset(20)] public int Colorspace;
        [FieldOffset(24)] public int Primaries;
        [FieldOffset(28)] public int Transfer;
        [FieldOffset(32)] public int Orientation;
    }

    // ── 运行时：定位并加载 libvlc.dll ────────────────────────────

    private static bool _loaded;
    private static string _root = string.Empty;

    /// <summary>VLC4 目录：<c>WDY_VLC4_DIR</c> 优先，否则从程序目录往上找 <c>third_party/vlc4/win-x64</c>。</summary>
    internal static string Root => _root;

    /// <summary>
    /// 加载 libvlc 并指定插件目录。必须在使用任何 libvlc_* 之前调一次。
    /// 用 <see cref="NativeLibrary.Load(string)"/> 按全路径加载，后续 DllImport("libvlc") 会命中同一模块。
    /// </summary>
    internal static bool EnsureLoaded(out string detail)
    {
        if (_loaded)
        {
            detail = _root;
            return true;
        }

        string? dir = Environment.GetEnvironmentVariable("WDY_VLC4_DIR");
        if (string.IsNullOrWhiteSpace(dir) || !File.Exists(Path.Combine(dir, "libvlc.dll")))
        {
            dir = Locate();
        }

        if (dir is null)
        {
            detail = "找不到 libvlc.dll（设 WDY_VLC4_DIR 指到 third_party/vlc4/win-x64）";
            return false;
        }

        try
        {
            // 插件目录要在 libvlc_new 之前就位，之后改没用
            Environment.SetEnvironmentVariable("VLC_PLUGIN_PATH", Path.Combine(dir, "plugins"));
            NativeLibrary.Load(Path.Combine(dir, "libvlc.dll"));
            _root = dir;
            _loaded = true;
            detail = dir + " · " + Marshal.PtrToStringAnsi(libvlc_get_version());
            return true;
        }
        catch (Exception e)
        {
            detail = "加载 libvlc 失败 " + e.GetType().Name + " · " + e.Message;
            return false;
        }
    }

    private static string? Locate()
    {
        DirectoryInfo? cur = new(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && cur is not null; i++)
        {
            string probe = Path.Combine(cur.FullName, "third_party", "vlc4", "win-x64");
            if (File.Exists(Path.Combine(probe, "libvlc.dll")))
            {
                return probe;
            }

            cur = cur.Parent;
        }

        return null;
    }

    /// <summary>把字符串钉成 UTF-8 原生缓冲（调用方负责 <see cref="Marshal.FreeHGlobal"/>）。</summary>
    internal static IntPtr Utf8(string text)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(text + "\0");
        IntPtr p = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, p, bytes.Length);
        return p;
    }
}
#endif
