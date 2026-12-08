#if HAS_UNO
using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinDouYin.Mpv;

namespace WinDouYin.Controls;

/// <summary>
/// Uno/Skia 档的 mpv 出画口：把共享 StagePlayer/MpvStageBackend 接到
/// <see cref="MpvFrameHost"/> 的 SW render 上。Windows 档继续使用 ANGLE/D3D11
/// 零拷贝实现（#else 分支），两边公开面保持一致。
/// </summary>
public sealed partial class MpvAnglePresenter : Grid
{
    private IFrameHost? _host;
    private MpvFrameHost? _swHost;
    private MpvGlFrameHost? _glHost;

    /// <summary>Windows 档的 presenter GPU 裁剪；Uno/Skia 档不启用。</summary>
    public bool GpuCropEnabled { get; set; }

    /// <summary>Windows 档按 Uniform/UniformToFill 摆画幅；Skia 档当前固定 Uniform。</summary>
    public Stretch Stretch { get; set; } = Stretch.Uniform;

    public event Action<string>? Log;

    /// <summary>每个新帧渲染后由 MpvFrameHost 回抬；MpvStageBackend 用它记揭幕帧。</summary>
    public event Action? Rendered;

    public event Action<string>? Failed;

    /// <summary>原生播放核播到尾部时抬一次（连播推进用）。</summary>
    public event Action? NativeEnded;

    /// <summary>Windows 档 ANGLE render context 就绪事件；Uno 档 host 建好即就绪。</summary>
    public event Action? RenderContextReady;

    /// <summary>Uno 档的出画宿主建立即算就绪（同步创建，没有延迟的 GL context）。</summary>
    public bool IsRenderContextReady => _host is not null;

    /// <summary>当前出画口的物理像素尺寸；动态倍率只读这个值。</summary>
    internal uint RenderPixelWidth => (uint)Math.Max(0, ActualWidth);
    internal uint RenderPixelHeight => (uint)Math.Max(0, ActualHeight);

    /// <summary>出画宿主抓到一帧低分辨率探测图时抬一次；参数只用于算法，不碰 UI。</summary>
    public event Action<VideoProbeFrame>? ProbeFrameReady;

    internal int TraceSinkId => _host?.Id ?? 0;

    internal bool HasPresentedFrame => _swHost?.HasPresentedFrame == true || _glHost?.HasPresentedFrame == true;

    internal bool LastPresentFresh => _swHost?.LastPresentFresh == true || _glHost?.LastPresentFresh == true;

    internal void RequestRedraw()
    {
        _swHost?.RequestRedraw();
        _glHost?.RequestRedraw();
    }

    /// <summary>请求出一张 512 长边以内的小帧；Uno 当前接软件帧宿主。</summary>
    public bool RequestProbeFrame() => _swHost?.RequestProbeFrame() == true;

    /// <summary>MpvStageBackend 把已有会话交进来；会话所有权仍归 backend/槽位池。</summary>
    public void Attach(object client)
    {
        if (client is not MpvClient mpv)
        {
            return;
        }

        Detach();
        bool wantGl = string.Equals(Environment.GetEnvironmentVariable("WDY_MPV_GL"), "1",
            StringComparison.OrdinalIgnoreCase);
        IFrameHost host;
        if (wantGl && MpvGlFrameHost.TryCreate(mpv, ownsClient: false, out var glHost))
        {
            host = glHost!;
            _glHost = glHost;
            glHost!.Rendered += () => Rendered?.Invoke();
            glHost.Failed += why => Failed?.Invoke(why);
            MfLog.Write($"mpv-angle: sink 接上 GL 零拷贝宿主 #{host.Id}");
        }
        else
        {
            var sw = new MpvFrameHost(mpv, ownsClient: false);
            host = sw;
            _swHost = sw;
            sw.Rendered += () => Rendered?.Invoke();
            sw.ProbeFrameReady += frame => ProbeFrameReady?.Invoke(frame);
            sw.Failed += why => Failed?.Invoke(why);
            MfLog.Write($"mpv-angle: sink 接上 SW 宿主 #{host.Id}");
        }

        var element = (FrameworkElement)host;
        element.HorizontalAlignment = HorizontalAlignment.Stretch;
        element.VerticalAlignment = VerticalAlignment.Stretch;
        _host = host;
        Children.Add(element);
        RenderContextReady?.Invoke();
    }

    public void Detach()
    {
        if (_host is null)
        {
            return;
        }

        if (_host is FrameworkElement element)
        {
            Children.Remove(element);
        }

        (_host as IDisposable)?.Dispose();
        _host = null;
        _swHost = null;
        _glHost = null;
    }

    public void Clear() { }

    public void ApplySize() { }
}
#else

using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Collections.Concurrent;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using WinDouYin.Mpv;

namespace WinDouYin.Controls;

/// <summary>
/// mpv 零拷贝出画口：SwapChainPanel + ANGLE（EGL 的 D3D11 后端）+ libmpv GL render API。
///
/// 链路（全部在 GPU 内）：
///   1. 用 ANGLE 自己的 ID3D11Device 建一块 BGRA8 离屏纹理作为 mpv 的渲染目标；
///   2. eglCreateImageKHR(EGL_D3D11_TEXTURE_ANGLE) + glEGLImageTargetTexture2DOES 把它变成 GL 纹理，
///      挂到 FBO 上交给 mpv_render_context_render_opengl；
///   3. mpv 以 hwdec=d3d11va + gpu-hwdec-interop=d3d11-egl 出帧，直接画进那块 D3D11 纹理；
///   4. 一次 CopyResource（GPU blit）到交换链后缓冲，然后 Present。
///
/// 探针验证见 docs/mpv-migration/evidence/M3-win-x64-angle-texture-0.42.txt（gl 与 d3d11 双向非零）。
/// </summary>
public sealed partial class MpvAnglePresenter : Grid
{
    // ── EGL（ANGLE D3D11）─────────────────────────────────────────────────
    private const int EGL_PLATFORM_ANGLE_ANGLE = 0x3202;
    private const int EGL_PLATFORM_ANGLE_TYPE_ANGLE = 0x3203;
    private const int EGL_PLATFORM_ANGLE_TYPE_D3D11_ANGLE = 0x3208;
    private const int EGL_SURFACE_TYPE = 0x3033;
    private const int EGL_PBUFFER_BIT = 0x0001;
    private const int EGL_RENDERABLE_TYPE = 0x3040;
    private const int EGL_OPENGL_ES3_BIT = 0x0040;
    private const int EGL_CONTEXT_CLIENT_VERSION = 0x3098;
    private const int EGL_NONE = 0x3038;
    private const int EGL_WIDTH = 0x3057;
    private const int EGL_HEIGHT = 0x3056;
    private const int EGL_DEVICE_EXT = 0x322C;
    private const int EGL_D3D11_DEVICE_ANGLE = 0x33A1;
    private const int EGL_D3D11_TEXTURE_ANGLE = 0x3484;

    // ── GL ─────────────────────────────────────────────────────────────────
    private const uint GL_TEXTURE_2D = 0x0DE1;
    private const uint GL_FRAMEBUFFER = 0x8D40;
    private const uint GL_COLOR_ATTACHMENT0 = 0x8CE0;
    private const uint GL_FRAMEBUFFER_COMPLETE = 0x8CD5;
    private const uint GL_RGBA = 0x1908;
    private const uint GL_RGBA8 = 0x8058;
    private const uint GL_UNSIGNED_BYTE = 0x1401;

    [DllImport("libEGL.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr eglGetProcAddress([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("libEGL.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr eglGetPlatformDisplayEXT(uint platform, IntPtr nativeDisplay, int[]? attribs);

    [DllImport("libEGL.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int eglInitialize(IntPtr display, out int major, out int minor);

    [DllImport("libEGL.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int eglChooseConfig(IntPtr display, int[] attribs, IntPtr[] configs, int configSize, out int numConfig);

    [DllImport("libEGL.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr eglCreateContext(IntPtr display, IntPtr config, IntPtr shareContext, int[]? attribs);

    [DllImport("libEGL.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr eglCreatePbufferSurface(IntPtr display, IntPtr config, int[] attribs);

    [DllImport("libEGL.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int eglMakeCurrent(IntPtr display, IntPtr draw, IntPtr read, IntPtr context);

        [DllImport("libEGL.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr eglGetCurrentContext();

        [DllImport("libEGL.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int eglQueryDisplayAttribEXT(IntPtr display, int attrib, out IntPtr value);

    [DllImport("libEGL.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int eglQueryDeviceAttribEXT(IntPtr device, int attrib, out IntPtr value);

    [DllImport("libEGL.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr eglCreateImageKHR(IntPtr display, IntPtr context, uint target, IntPtr buffer, int[]? attribs);

    [DllImport("libEGL.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int eglDestroyImageKHR(IntPtr display, IntPtr image);

    [DllImport("libEGL.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int eglDestroyContext(IntPtr display, IntPtr context);

    [DllImport("libEGL.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int eglDestroySurface(IntPtr display, IntPtr surface);

    [DllImport("libEGL.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int eglTerminate(IntPtr display);

    [DllImport("libGLESv2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void glGenTextures(int n, [Out] uint[] textures);

    [DllImport("libGLESv2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void glBindTexture(uint target, uint texture);

    [DllImport("libGLESv2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void glGenFramebuffers(int n, [Out] uint[] framebuffers);

    [DllImport("libGLESv2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void glBindFramebuffer(uint target, uint framebuffer);

    [DllImport("libGLESv2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void glFramebufferTexture2D(uint target, uint attachment, uint textureTarget, uint texture, int level);

    [DllImport("libGLESv2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint glCheckFramebufferStatus(uint target);

    [DllImport("libGLESv2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void glDeleteTextures(int n, uint[] textures);

    [DllImport("libGLESv2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void glDeleteFramebuffers(int n, uint[] framebuffers);

    [DllImport("libGLESv2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void glTexImage2D(
        uint target, int level, int internalFormat, int width, int height, int border,
        uint format, uint type, IntPtr pixels);

    [DllImport("libGLESv2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void glFlush();

    [DllImport("libGLESv2.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void glReadPixels(
        int x, int y, int width, int height, uint format, uint type, IntPtr pixels);

    private delegate void EglImageTargetTextureDelegate(uint target, IntPtr image);

    private delegate IntPtr GetProcAddressDelegate(IntPtr ctx, IntPtr name);

    private static readonly GetProcAddressDelegate GetProcAddressFn =
        static (_, name) => eglGetProcAddress(Marshal.PtrToStringUTF8(name) ?? string.Empty);

    private static IntPtr _getProcAddrPtr = Marshal.GetFunctionPointerForDelegate(GetProcAddressFn);

    private static EglImageTargetTextureDelegate? _imageTargetTexture;

        /// <summary>
            /// 同一组平台参数拿到的是同一个 EGLDisplay；eglInitialize 不会累加引用。
            /// 两页舞台（以及槽位轮转时接过来的出画口）各有 GL 上下文，最后一个使用者离开才能终止 display。
            /// </summary>
            private static readonly object DisplayGate = new();
            private static IntPtr _sharedDisplay;
            private static int _displayUsers;

            private readonly SwapChainPanel _panel = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
    };

    private readonly DispatcherQueue? _ui;

    /// <summary>
    /// 所有出画口的 ANGLE display/D3D11 device/ImmediateContext 是共享的。
    /// 以前全在 UI 线程天然串行；现在各自一根渲染线程，必须用这把全局锁把
    /// RenderOpenGl / CopyResource / Clear / 交换链创建串起来，否则会并发踩同一个
    /// D3D11 immediate context。
    /// </summary>
    private static readonly object AngleRenderGate = new();

    private readonly AutoResetEvent _renderWake = new(false);
    private readonly ConcurrentQueue<Action> _renderCommands = new();
    private readonly object _sizeGate = new();
    private Thread? _renderThread;
    private volatile bool _renderThreadStop;
    private int _sizeCommandQueued;
    private SizeRequest? _pendingSize;

    private readonly record struct SizeRequest(uint Width, uint Height, float ScaleX, float ScaleY);

    private IntPtr _eglDisplay;
    private IntPtr _eglContext;
    private IntPtr _eglSurface;
    private IntPtr _eglImage;

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGISwapChain1? _swapChain;
    private ID3D11Texture2D? _offscreen;
    private GpuCropEngine? _gpuCrop;
    private bool _gpuCropEnabled;

    /// <summary>
    /// 实验开关：libmpv 直接渲染到 SwapChain 后缓冲，跳过每帧 CopyResource。
    /// 只在 WDY_MPV_DIRECT_SWAPCHAIN=1 且 GPU presenter 裁剪关闭时生效；
    /// 任何一步建不起来就永久回退 _offscreen 路径。
    /// </summary>
    private readonly bool _directSwapChainRequested =
        string.Equals(Environment.GetEnvironmentVariable("WDY_MPV_DIRECT_SWAPCHAIN"), "1", StringComparison.OrdinalIgnoreCase);
    private bool _directSwapChainActive;
    private bool _directSwapChainFallback;
    private ID3D11Texture2D? _directBackBuffer;
    private uint _fbo;
    private uint _glTexture;
    private uint _bufferWidth;
    private uint _bufferHeight;
    private uint _renderWidth;
    private uint _renderHeight;
    private float _bufferScaleX = 1f;
    private float _bufferScaleY = 1f;

    private MpvClient? _client;
    private MpvClient? _uiClient;
    private bool _renderClientCurrent;
    private MpvRenderContext? _render;
    private NativePlayerPresenter? _nativePresenter;
        private Vector2 _matrixScale;
        private bool _loopRunning;

        /// <summary>
        /// 候场页关掉出画循环（不再调用 mpv render）。
        /// 后台预载时它的 render 会等新文件首帧；现在渲染在专用线程上，卡也只卡渲染线程。
        /// 上台（Standby=false）再打开并补一次重画。
        /// </summary>
        private volatile bool _renderEnabled = true;
        private int _presentCount;
        private long _firstPresentTick;

        /// <summary>上一帧提交的时刻：用来量两次 Present 之间异常长的那一段。</summary>
        private long _lastPresentTick;
        private long _presentedGeneration;

        // ── 黑边探测：独立小 FBO，不碰主 _offscreen / 交换链 ──
        private readonly object _probeGate = new();
        private int _probeRequested;
        private int _probeWidth;
        private int _probeHeight;
        private uint _probeFbo;
        private uint _probeTexture;
        private int _probeTextureWidth;
        private int _probeTextureHeight;

        /// <summary>
        /// 换台/改尺寸会把渲染目标（或交换链）重建，旧内容一清就没了。此刻源可能还是**暂停**的，
        /// mpv 不会有 update，于是画面上只剩幕布，直到播放真正跑起来——用户看到的就是「切过去要等一秒」。
        /// 这一拍标记「欠一次重画」，由渲染循环在有源时补上。
        /// </summary>
        private volatile bool _redrawPending;

        private int _frameErrors;
        private string _hwdecLabel = "(none)";

    private int _sizeRetries;
    // 首屏 ApplySize 的 10 次 TryEnqueue 可能全跑在布局完成前；这时 SizeChanged 早已订阅过，
    // 不会再有第二发，渲染线程就永远停在 0 尺寸（有音频无画面）。用一个低频计时器兜底重量。
    private DispatcherQueueTimer? _sizeProbe;
    private int _fitVideoWidth;
    private int _fitVideoHeight;
    private string _appliedPan = "?";
    private volatile int _traceCore;
    internal int TraceSinkId { get; } = MpvSwitchTrace.NewId();

    /// <summary>
    /// 与 MediaPlayerElement 同义：Uniform（默认）=按比例缩到面板里、四周透出页面底；
    /// UniformToFill = 铺满并裁掉多出来的部分；Fill = 拉伸填满。
    /// 之前不缩，mpv 会把整块面板当画面、四周刷黑——就是"黑色背景板"。
    /// </summary>
    public static readonly DependencyProperty StretchProperty = DependencyProperty.Register(
        nameof(Stretch), typeof(Stretch), typeof(MpvAnglePresenter),
        new PropertyMetadata(Stretch.Uniform, (d, _) => ((MpvAnglePresenter)d).SyncFit()));

    public Stretch Stretch
    {
        get => (Stretch)GetValue(StretchProperty);
        set => SetValue(StretchProperty, value);
    }

    public event Action? Rendered;

        public event Action<string>? Failed;

        /// <summary>B2-Lite 最终 rect（源坐标）算出并应用后转发给宿主缓存。</summary>
        public event Action<NativePlayerPresenter.B2LiteContentRect>? B2LiteContentRectComputed;

        /// <summary>原生播放核播到尾部时抬一次（连播推进用）。</summary>
        public event Action? NativeEnded;

        /// <summary>渲染线程抓到一帧低分辨率探测图时抬一次；参数只用于算法，不碰 UI。</summary>
        public event Action<VideoProbeFrame>? ProbeFrameReady;

        /// <summary>
        /// 当前这一代装载的首帧是否已经落在这块画布上（曲目/出画口都可能换过）。
        /// `_uiClient.Generation` 在每次 Open 时递增，Present 成功后记下代次；两者一致才算数。
        /// </summary>
        internal bool HasPresentedFrame => _nativePresenter?.HasPresentedFrame == true
            || (Interlocked.Read(ref _presentedGeneration) != 0 && _uiClient?.Generation == Interlocked.Read(ref _presentedGeneration));

        /// <summary>刚提交的这一帧是不是原生播放器的新内容帧。</summary>
        private volatile bool _nativeLastPresent;

        /// <summary>
        /// 刚提交的这一帧是不是 mpv 的新内容帧（<c>render_context_update</c> 给了更新）。
        /// 重画保留帧、resize 补画、换出画口补画都是 false：揭幕判据不能用它们冒充“画面开始走了”。
        /// </summary>
        private volatile bool _lastPresentFresh;

        internal bool LastPresentFresh => _nativePresenter is not null ? _nativeLastPresent : _lastPresentFresh;

    /// <summary>可用区尺寸/评论面板变化后，让 presenter 按当前父尺寸重新摆一次（UI 线程）。</summary>
    internal void Reflow() => SyncFit();

    /// <summary>渲染目标被重建/换出画口后，欠一帧要补画（源可能停着，mpv 不会自己 update）。</summary>
    internal void RequestRedraw()
    {
        _redrawPending = true;
        _renderWake.Set();
    }

    /// <summary>主舞台打开 D3D11 presenter GPU 裁剪；预览卡不打开。</summary>
    public bool GpuCropEnabled
    {
        get => _gpuCropEnabled;
        set
        {
            if (_gpuCropEnabled == value)
            {
                return;
            }

            _gpuCropEnabled = value;
            if (!value)
            {
                _gpuCrop?.Dispose();
                _gpuCrop = null;
            }

            if (_directSwapChainRequested)
            {
                // 直画/离屏的目标类型不同：切换时必须让渲染线程重建渲染目标。
                Post(() =>
                {
                    lock (AngleRenderGate)
                    {
                        EnsureRenderTargetLocked(_renderWidth, _renderHeight);
                    }
                });
            }

            RequestRedraw();
        }
    }

    /// <summary>直画后缓冲模式是否正在生效（失败/GPU 裁剪时自动关闭）。</summary>
    private bool DirectSwapChain =>
        _directSwapChainRequested && !_gpuCropEnabled && !_directSwapChainFallback && _directSwapChainActive;

    /// <summary>
    /// 请求渲染线程从当前 mpv 帧再画一张小图并读回。尺寸按源画面比例计算，
    /// 长边不超过 1024；不额外开流、不影响主出画。1024 足够把竖屏视频的
    /// 上下黑边边界从 512 档的 2–3px 缩小到 1px 以内，代价只有首轮 6 帧。
    /// </summary>
    public bool RequestProbeFrame()
    {
        MpvClient? client = _uiClient;
        if (client is null)
        {
            return false;
        }

        MpvSnapshot snapshot = client.Snapshot;
        int sourceWidth = snapshot.VideoWidth;
        int sourceHeight = snapshot.VideoHeight;
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            return false;
        }

        double scale = Math.Min(1.0, 1024.0 / Math.Max(sourceWidth, sourceHeight));
        int width = Math.Max(16, (int)Math.Round(sourceWidth * scale));
        int height = Math.Max(16, (int)Math.Round(sourceHeight * scale));
        lock (_probeGate)
        {
            _probeWidth = width;
            _probeHeight = height;
        }

        Interlocked.Exchange(ref _probeRequested, 1);
        _redrawPending = true;
        _renderWake.Set();
        return true;
    }

    /// <summary>把一条命令排到渲染线程队尾；渲染线程会先清命令、再出画。</summary>
    private void Post(Action command)
    {
        _renderCommands.Enqueue(command);
        _renderWake.Set();
    }

    /// <summary>
    /// 尺寸命令只保留最新一条：窗口连续拖动时 UI 每帧都会 ApplySize，
    /// 若每条都排队，渲染线程永远在追旧尺寸。pending 覆盖 + 单次排队即可。
    /// </summary>
    private void PostSize(uint width, uint height, float scaleX, float scaleY)
    {
        lock (_sizeGate)
        {
            _pendingSize = new SizeRequest(width, height, scaleX, scaleY);
        }

        if (Interlocked.Exchange(ref _sizeCommandQueued, 1) == 0)
        {
            Post(() =>
            {
                Interlocked.Exchange(ref _sizeCommandQueued, 0);

                SizeRequest? request;
                lock (_sizeGate)
                {
                    request = _pendingSize;
                    _pendingSize = null;
                }

                if (request is { } r)
                {
                    SizeRender(r);
                }
            });
        }
    }

    /// <summary>候场页停出画：只停 CompositionTarget.Rendering 里的 render，不拆会话。</summary>
    internal bool RenderEnabled
    {
        get => _renderEnabled;
        set
        {
            if (_renderEnabled == value)
            {
                return;
            }

            _renderEnabled = value;
            // 停/开之间那段不是「出画卡顿」，别把候场时长记到上台后的第一帧上。
            _lastPresentTick = 0;
            if (value)
            {
                _redrawPending = true;
                _renderWake.Set();
            }
        }
    }

    public MpvAnglePresenter()
    {
        _ui = DispatcherQueue.GetForCurrentThread();
        Children.Add(_panel);
        SizeChanged += (_, e) =>
        {
            Log($"mpv-angle: SizeChanged {e.NewSize.Width:F0}x{e.NewSize.Height:F0}");
            ApplySize();
        };
        _panel.CompositionScaleChanged += (_, _) => ApplySize();
        SizeChanged += (_, _) => FitVideoBounds();
        Loaded += (_, _) =>
        {
            var parent = Parent as FrameworkElement;
            if (parent is not null)
            {
                parent.SizeChanged += OnHostSizeChanged;
            }
            Log($"mpv-angle: presenter Loaded · 自身 {ActualWidth:F0}x{ActualHeight:F0} · 父 {parent?.GetType().Name ?? "null"} {parent?.ActualWidth:F0}x{parent?.ActualHeight:F0}");
            InvalidateMeasure();
            if (_uiClient is { } client && !_renderClientCurrent)
            {
                // Unloaded 时渲染线程退出会拆掉整套 EGL/D3D；回到可视树要重建。
                // 先换会话再投尺寸：AttachRender 会清空 buffer，尺寸必须排在它后面。
                _renderClientCurrent = true;
                Post(() => AttachRender(client));
            }

            ApplySize();
            if (_uiClient is not null)
            {
                StartRenderLoop();
                Post(ReattachPanel);
            }
        };
        Unloaded += (_, _) =>
        {
            if (Parent is FrameworkElement parent)
            {
                parent.SizeChanged -= OnHostSizeChanged;
            }

            _renderClientCurrent = false;
            StopRenderLoop();
        };
        Log("mpv-angle: presenter 已创建");
    }

    // ── 日志 ─────────────────────────────────────────────────────────────
    private static void Log(string text) => MfLog.Write(text);

    // ── Attach / Detach ──────────────────────────────────────────────────

    /// <summary>接上一条 mpv 会话：命令发给渲染线程，EGL/D3D/交换链/render context 都在那边建。
    /// 元素还没有尺寸时先记下，等 ApplySize（Loaded/SizeChanged）再真正接。</summary>
    public bool Attach(MpvClient client)
    {
        _traceCore = MpvSwitchTrace.IdFor(client);
        using var measured = MpvSwitchTrace.Current?.Measure("angle.attach", TraceSinkId, _traceCore, client.Generation) ?? default;
        _uiClient = client;
        _renderClientCurrent = true;

        // 画幅/pan 属于 UI；渲染线程只负责出画资源。
        SyncFit();

        // 先换会话、再按当下尺寸建资源。槽位轮转里可能没有 Loaded/SizeChanged。
        Post(() => AttachRender(client));
        ApplySize();
        StartRenderLoop();
        return true;
    }

    /// <summary>
    /// P1 原生播放器出口：不经过 mpv/ANGLE，把 Rust 播放器创建的 composition
    /// swap chain 挂到本控件内部的 SwapChainPanel 上。
    /// </summary>
    public bool AttachNative()
    {
        DetachNative();
        MfLog.Write("native-angle: AttachNative");
        _panel.Visibility = Visibility.Collapsed;
        _nativePresenter = new NativePlayerPresenter();
                _nativePresenter.Rendered += () =>
                {
                    _nativeLastPresent = true;
                    SyncFit();
                    Rendered?.Invoke();
                };
                _nativePresenter.ContentRectChanged += SyncFit;
                _nativePresenter.B2LiteContentRectComputed +=
                    rect => B2LiteContentRectComputed?.Invoke(rect);
                _nativePresenter.FirstFrame += () =>
                {
                    _nativeLastPresent = true;
                    SyncFit();
                    RenderContextReady?.Invoke();
                };
        _nativePresenter.Failed += why => Failed?.Invoke(why);
        _nativePresenter.Ended += () => NativeEnded?.Invoke();
        Children.Add(_nativePresenter);
        RenderContextReady?.Invoke();
        return true;
    }

    public void DetachNative()
    {
        if (_nativePresenter is not null)
        {
            Children.Remove(_nativePresenter);
            _nativePresenter.Dispose();
            _nativePresenter = null;
        }
        _nativeLastPresent = false;
        _panel.Visibility = Visibility.Visible;
    }

    /// <summary>P1 原生播放器是否还在后台打开资源。</summary>
    public bool IsOpening => _nativePresenter?.IsOpening == true;

        /// <summary>Native open generation; stale Rendered events are ignored.</summary>
            public long OpenGeneration => _nativePresenter?.OpenGeneration ?? 0;

            /// <summary>P1 原生播放器快照。</summary>
            public bool NativeHasFrame => _nativePresenter?.HasFrame == true;

            public double NativePosition => _nativePresenter?.Position ?? 0.0;

            public double NativeDuration => _nativePresenter?.Duration ?? 0.0;

    public int NativeVideoWidth => _nativePresenter?.VideoWidth ?? 0;

    public int NativeVideoHeight => _nativePresenter?.VideoHeight ?? 0;

    /// <summary>原生播放器：打开本地文件（presenter 有尺寸后真正建管线）。</summary>
    public void OpenNative(string path, double startSeconds = 0.0, bool paused = false) =>
        _nativePresenter?.Open(path, startSeconds, paused);

    /// <summary>P3：预开下一条，上台时由 OpenNative 接管。</summary>
    public void PreloadNative(string path) => _nativePresenter?.Preload(path);

    public void NativePlay() => _nativePresenter?.Play();

    public void NativePause() => _nativePresenter?.Pause();

    public void NativeStop() => _nativePresenter?.Stop();

    public void NativeSeek(double seconds) => _nativePresenter?.Seek(seconds);

    public void NativeSetVolume(double volume) => _nativePresenter?.SetVolume(volume);

    public void NativeSetContentRect(uint x, uint y, uint width, uint height) =>
            _nativePresenter?.SetContentRect(x, y, width, height);

        public void NativeSetB2LiteActivity(uint sourceWidth, uint sourceHeight, float[] rowPct, float[] columnPct,
                byte[]? luma = null, uint lumaWidth = 0, uint lumaHeight = 0) =>
                _nativePresenter?.SetB2LiteActivity(sourceWidth, sourceHeight, rowPct, columnPct,
                    luma, lumaWidth, lumaHeight);

            public void NativeSetB2LiteCounts(uint sourceWidth, uint sourceHeight, ulong[] rowCounts,
                    ulong[] columnCounts, ulong frames, byte[]? luma, uint lumaWidth, uint lumaHeight,
                    byte[]? rowBright = null, byte[]? colBright = null) =>
                    _nativePresenter?.SetB2LiteCounts(sourceWidth, sourceHeight, rowCounts, columnCounts,
                        frames, luma, lumaWidth, lumaHeight, rowBright, colBright);

    public void Detach() => DetachCore(waitForRender: true);

    private void DetachCore(bool waitForRender)
    {
        DetachNative();
        using var measured = MpvSwitchTrace.Current?.Measure("angle.detach", TraceSinkId, _traceCore, _uiClient?.Generation ?? 0) ?? default;
        _uiClient = null;
        _renderClientCurrent = false;
        _traceCore = 0;

        // 会话层可能在 Detach 返回后立刻 Dispose MpvClient；必须等渲染线程真的拆完
        // render context 才能让它走，否则 mpv_render_context_free 会踩已释放的 client。
        // 不 Dispose：超时后渲染线程仍可能补一次 Set，Dispose 会把它变成 ObjectDisposedException。
        ManualResetEventSlim done = new(false);
        Post(() =>
        {
            try
            {
                DetachRender();
            }
            finally
            {
                done.Set();
            }
        });

        if (waitForRender && _loopRunning && _renderThread is { IsAlive: true })
        {
            if (!done.Wait(3000))
            {
                Log("mpv-angle: Detach 等渲染线程 3s 未完成（继续）");
            }
        }
    }

    /// <summary>把交换链后缓冲清成黑色并 Present 一次（在渲染线程上执行）。</summary>
    public void Clear()
    {
        _nativePresenter?.Clear();
        using var measured = MpvSwitchTrace.Current?.Measure("angle.clear", TraceSinkId, _traceCore, _uiClient?.Generation ?? 0) ?? default;
        Post(ClearRender);
    }

    private void AttachRender(MpvClient client)
    {
        lock (AngleRenderGate)
        {
            AttachRenderLocked(client);
        }
    }

    private void AttachRenderLocked(MpvClient client)
    {
        try
        {
            DetachRenderLocked();
            _client = client;
            EnsurePipelineLocked(_bufferWidth, _bufferHeight);
        }
        catch (Exception e)
        {
            string reason = "Attach 失败 " + e.GetType().Name + " · " + e.Message;
            Log("mpv-angle: " + reason);
            Failed?.Invoke(reason);
            DetachRenderLocked();
            _client = null;
        }
    }

    private void SizeRender(SizeRequest request)
    {
        lock (AngleRenderGate)
        {
            SizeRenderLocked(request);
        }
    }

    private void SizeRenderLocked(SizeRequest request)
    {
        bool changed = Math.Abs((int)request.Width - (int)_bufferWidth) > 4
            || Math.Abs((int)request.Height - (int)_bufferHeight) > 4;

        if (_client is null)
        {
            // 还没接会话：尺寸先记下，AttachRender 建链时要用。
            _bufferWidth = request.Width;
            _bufferHeight = request.Height;
            _bufferScaleX = request.ScaleX;
            _bufferScaleY = request.ScaleY;
        }
        else
        {
            // 关键：这里不能先把 _bufferWidth 写成新尺寸。
            // EnsureSwapChainLocked 靠"请求尺寸 vs _bufferWidth"判断是否 ResizeBuffers；
            // 先写就会命中"同尺寸"早退，交换链/FBO 留在旧尺寸，CopyResource 只拷左上角，
            // 视频看起来偏左、右边一大块黑（评论面板开合触发尺寸变化时最明显）。
            _bufferScaleX = request.ScaleX;
            _bufferScaleY = request.ScaleY;
            if (!changed && _swapChain is not null && _render is not null)
            {
                // 裁边检测的亚像素/1–2px 抖动不值得重建 EGLImage/GL FBO；
                // 4px 以内沿用上一张交换链，避免每轮检测都触发一次昂贵 resize。
                return;
            }
            EnsurePipelineLocked(request.Width, request.Height);
            ApplyCompositionMatrixLocked();
        }

        if (changed)
        {
            _redrawPending = true;
            Log($"mpv-angle: 渲染尺寸 {request.Width}x{request.Height}（scale {request.ScaleX:F3}/{request.ScaleY:F3}）");
        }
    }

    /// <summary>渲染线程上把 EGL/D3D/交换链/FBO/render context 这套按需补齐。</summary>
    private void EnsurePipelineLocked(uint width, uint height)
    {
        lock (AngleRenderGate)
        {
            EnsurePipelineCore(width, height);
        }
    }

    private void EnsurePipelineCore(uint width, uint height)
    {
        if (_client is null || width < 2 || height < 2)
        {
            return;
        }

        if (!EnsureEglLocked())
        {
            Log("mpv-angle: EGL 初始化失败");
            DetachRenderLocked();
            _client = null;
            return;
        }

        if (!EnsureSwapChainLocked(width, height))
        {
            Log("mpv-angle: 交换链建立失败");
            DetachRenderLocked();
            _client = null;
            return;
        }

        if (eglMakeCurrent(_eglDisplay, _eglSurface, _eglSurface, _eglContext) == 0)
        {
            Log("mpv-angle: 建 render context 前 eglMakeCurrent 失败");
            DetachRenderLocked();
            _client = null;
            return;
        }

        if (_render is null)
        {
            EnsureRenderContextLocked();
            _hwdecLabel = _client.GetPropertyString("hwdec-current") ?? "(none)";
            Log($"mpv-angle: 会话已接上 · hwdec={_hwdecLabel} · {width}x{height}");
        }

        _redrawPending = true;
    }

    private void ReattachPanel()
    {
        if (_swapChain is not null)
        {
            RequestAttachToPanel(_swapChain);
        }
    }

    private void ClearRender()
    {
        lock (AngleRenderGate)
        {
            ClearRenderLocked();
        }
    }

    private void ClearRenderLocked()
    {
        if (_swapChain is null || _context is null || _device is null)
        {
            return;
        }

        try
        {
            using ID3D11Texture2D backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
            using ID3D11RenderTargetView view = _device.CreateRenderTargetView(backBuffer);
            _context.ClearRenderTargetView(view, new Color4(0f, 0f, 0f, 1f));
            _swapChain.Present(1, PresentFlags.None);
        }
        catch (Exception e)
        {
            Log("mpv-angle: 清屏失败 " + e.GetType().Name + " · " + e.Message);
        }
    }

    private void DetachRender()
    {
        lock (AngleRenderGate)
        {
            DetachRenderLocked();
        }

        _client = null;
    }

    /// <summary>只在渲染线程上调用：拆 mpv render context、FBO、交换链、D3D/EGL。</summary>
    private void DetachRenderLocked()
    {
        if (_render is not null)
        {
            // 渲染上下文必须在自己创建时的 GL 上下文里销毁；此时 UI 线程最后画的很可能是别的出画口。
            try
            {
                eglMakeCurrent(_eglDisplay, _eglSurface, _eglSurface, _eglContext);
            }
            catch
            {
                // 上下文已经拆掉也没关系，下面照常释放。
            }

            try
            {
                _render.Dispose();
            }
            catch
            {
                // ignore
            }

            _render = null;
        }

        ReleaseRenderTargetLocked();
        _gpuCrop?.Dispose();
        _gpuCrop = null;
        _swapChain?.Dispose();
        _swapChain = null;

        // ImmediateContext 由 Vortice 的 device 包装器持有并释放，这里只清本地别名。
        _context = null;
        _device?.Dispose();
        _device = null;

        if (_eglDisplay != IntPtr.Zero)
        {
            if (_eglContext != IntPtr.Zero && eglGetCurrentContext() == _eglContext)
            {
                eglMakeCurrent(_eglDisplay, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            }

            if (_eglSurface != IntPtr.Zero)
            {
                eglDestroySurface(_eglDisplay, _eglSurface);
                _eglSurface = IntPtr.Zero;
            }

            if (_eglContext != IntPtr.Zero)
            {
                eglDestroyContext(_eglDisplay, _eglContext);
                _eglContext = IntPtr.Zero;
            }

            ReleaseDisplay();
            _eglDisplay = IntPtr.Zero;
        }

        // 不要清 _bufferWidth/_bufferHeight/_bufferScale：
        // 尺寸命令可能排在 Attach 前面（Loaded 先投尺寸，后台随后 Attach），
        // 这里清零会把刚量到的有效尺寸丢掉，结果新会话永远等不到第二次 SizeChanged。
        _matrixScale = default;
        _presentCount = 0;
        _firstPresentTick = 0;
        _lastPresentTick = 0;
        Interlocked.Exchange(ref _presentedGeneration, 0);
        _redrawPending = true;
    }

    // ── EGL / 设备 ───────────────────────────────────────────────────────

    /// <summary>同一个 EGLDisplay 由所有出画口共用，引用计数到零才 terminate。</summary>
    internal static IntPtr AcquireDisplay()
    {
        lock (DisplayGate)
        {
            if (_displayUsers == 0)
            {
                int[] platformAttribs =
                [
                    EGL_PLATFORM_ANGLE_TYPE_ANGLE, EGL_PLATFORM_ANGLE_TYPE_D3D11_ANGLE,
                    EGL_NONE,
                ];
                IntPtr display = eglGetPlatformDisplayEXT(EGL_PLATFORM_ANGLE_ANGLE, IntPtr.Zero, platformAttribs);
                if (display == IntPtr.Zero || eglInitialize(display, out _, out _) == 0)
                {
                    return IntPtr.Zero;
                }

                _sharedDisplay = display;
            }

            _displayUsers++;
            return _sharedDisplay;
        }
    }

    private static void ReleaseDisplay()
    {
        lock (DisplayGate)
        {
            if (_displayUsers <= 0)
            {
                return;
            }

            if (--_displayUsers == 0)
            {
                eglTerminate(_sharedDisplay);
                _sharedDisplay = IntPtr.Zero;
            }
        }
    }

    private bool EnsureEglLocked()
    {
        if (_eglDisplay != IntPtr.Zero && _context is not null)
        {
            return true;
        }

        try
        {
            _eglDisplay = AcquireDisplay();
            if (_eglDisplay == IntPtr.Zero)
            {
                Log("mpv-angle: ANGLE display 初始化失败");
                return false;
            }

            int[] configAttribs =
            [
                EGL_SURFACE_TYPE, EGL_PBUFFER_BIT,
                EGL_RENDERABLE_TYPE, EGL_OPENGL_ES3_BIT,
                0x3024, 8, 0x3023, 8, 0x3022, 8, 0x3021, 8, EGL_NONE,
            ];
            var configs = new IntPtr[1];
            if (eglChooseConfig(_eglDisplay, configAttribs, configs, 1, out int numConfig) == 0 || numConfig <= 0)
            {
                Log("mpv-angle: eglChooseConfig 失败");
                return false;
            }

            int[] ctxAttribs = [EGL_CONTEXT_CLIENT_VERSION, 3, EGL_NONE];
            _eglContext = eglCreateContext(_eglDisplay, configs[0], IntPtr.Zero, ctxAttribs);
            if (_eglContext == IntPtr.Zero)
            {
                Log("mpv-angle: eglCreateContext 失败");
                return false;
            }

            int[] surfaceAttribs = [EGL_WIDTH, 1, EGL_HEIGHT, 1, EGL_NONE];
            _eglSurface = eglCreatePbufferSurface(_eglDisplay, configs[0], surfaceAttribs);
            if (_eglSurface == IntPtr.Zero || eglMakeCurrent(_eglDisplay, _eglSurface, _eglSurface, _eglContext) == 0)
            {
                Log("mpv-angle: pbuffer/makeCurrent 失败");
                return false;
            }

            // ANGLE 自己的 ID3D11Device：eglCreateImageKHR 的纹理必须来自同一 device
            if (eglQueryDisplayAttribEXT(_eglDisplay, EGL_DEVICE_EXT, out IntPtr eglDevice) == 0 ||
                eglQueryDeviceAttribEXT(eglDevice, EGL_D3D11_DEVICE_ANGLE, out IntPtr d3dDevice) == 0 ||
                d3dDevice == IntPtr.Zero)
            {
                Log("mpv-angle: 取不到 ANGLE 的 D3D11 device");
                return false;
            }

            // eglQueryDeviceAttribEXT 返回 ANGLE 持有的借用指针；Vortice 的 raw-pointer 构造器
            // 不会 AddRef，却会在 Dispose 时 Release。先取得自己的 COM 引用，避免拆 EGL display 时
            // 把 ANGLE 仍在使用的 D3D11 device 引用一并释放。
            Marshal.AddRef(d3dDevice);
            _device = new ID3D11Device(d3dDevice);
            _context = _device.ImmediateContext;
            Log("mpv-angle: EGL/ANGLE 就绪（D3D11 后端）");
            return true;
        }
        catch (Exception e)
        {
            Log("mpv-angle: EGL 初始化抛了 " + e.GetType().Name + " · " + e.Message);
            return false;
        }
    }

    // ── 交换链 ───────────────────────────────────────────────────────────

    private static IDXGISwapChain1 CreateSwapChain(ID3D11Device device, uint width, uint height, bool shaderInput)
    {
        using IDXGIDevice dxgiDevice = device.QueryInterface<IDXGIDevice>();
        using IDXGIAdapter adapter = dxgiDevice.GetAdapter();
        using IDXGIFactory2 factory = adapter.GetParent<IDXGIFactory2>();

        var desc = new SwapChainDescription1
        {
            Width = width,
            Height = height,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            // 直画模式必须带 ShaderInput：ANGLE 的 EGL_ANGLE_image_d3d11_texture
            // 导入后要给纹理建 SRV；实测只给 RenderTargetOutput 时 FBO 报 0x8CD6。
            BufferUsage = shaderInput ? (Usage.RenderTargetOutput | Usage.ShaderInput) : Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = AlphaMode.Ignore,
            Flags = SwapChainFlags.None,
        };

        return factory.CreateSwapChainForComposition(device, desc);
    }

    private bool EnsureSwapChainLocked(uint width, uint height)
    {
        if (width < 2 || height < 2 || _device is null)
        {
            return false;
        }

        if (_swapChain is null)
        {
            using var measured = MpvSwitchTrace.Current?.Measure("angle.create", TraceSinkId, _traceCore,
                _client?.Generation ?? 0, $"width={width} height={height}") ?? default;
            bool wantDirect = _directSwapChainRequested && !_gpuCropEnabled && !_directSwapChainFallback;
            if (wantDirect)
            {
                try
                {
                    _swapChain = CreateSwapChain(_device, width, height, shaderInput: true);
                    Log("mpv-angle: 交换链按直画模式创建（BGRA8 · FlipSequential · RT|SRV）");
                }
                catch (Exception e)
                {
                    _directSwapChainFallback = true;
                    Log("mpv-angle: 直画交换链创建失败，回退 RT-only · " + e.GetType().Name + " · " + e.Message);
                }
            }

            _swapChain ??= CreateSwapChain(_device, width, height, shaderInput: false);
            _bufferWidth = width;
            _bufferHeight = height;
            (_renderWidth, _renderHeight) = ComputeRenderSize(width, height);
            RequestAttachToPanel(_swapChain);
            ApplyCompositionMatrixLocked();
            EnsureRenderTargetLocked(_renderWidth, _renderHeight);
            _redrawPending = true;   // 新链里什么都没有：有源就立刻补一帧
            return true;
        }

        if (width == _bufferWidth && height == _bufferHeight)
        {
            return true;
        }

        using var resize = MpvSwitchTrace.Current?.Measure("angle.resize", TraceSinkId, _traceCore,
            _client?.Generation ?? 0, $"width={width} height={height}") ?? default;
        ReleaseRenderTargetLocked();
        _context?.Flush();
        _swapChain.ResizeBuffers(2, width, height, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
        _bufferWidth = width;
        _bufferHeight = height;
        (_renderWidth, _renderHeight) = ComputeRenderSize(width, height);
        // ResizeBuffers 会让旧后缓冲失效，矩阵要按新链重设一次
        _matrixScale = default;
        ApplyCompositionMatrixLocked();
        EnsureRenderTargetLocked(_renderWidth, _renderHeight);
        _redrawPending = true;   // ResizeBuffers 之后旧内容没了，同上
        Log($"mpv-angle: 交换链改尺寸 {width}x{height}");
        return true;
    }

    /// <summary>
    /// 后台缓冲是按面板缩放分配成物理像素的，DXGI 会先把它当 DIP 交给 XAML 合成、再放大一次——
    /// 不做逆变换就从左上多放大一轮，右边和底边被裁掉（VLC4 那支同款修法）。
    /// </summary>
    private void ApplyCompositionMatrixLocked()
    {
        if (_swapChain is null)
        {
            return;
        }

        // 渲染线程不能读 SwapChainPanel/XamlRoot；缩放由 UI 的 ApplySize 随尺寸一起投递。
        float scaleX = _bufferScaleX;
        float scaleY = _bufferScaleY;
        if (!float.IsFinite(scaleX) || scaleX <= 0)
        {
            scaleX = 1f;
        }

        if (!float.IsFinite(scaleY) || scaleY <= 0)
        {
            scaleY = 1f;
        }

        Vector2 inverse = new(1f / scaleX, 1f / scaleY);
        if (_matrixScale == inverse)
        {
            return;
        }

        using IDXGISwapChain2 composition = _swapChain.QueryInterface<IDXGISwapChain2>();
        composition.MatrixTransform = Matrix3x2.CreateScale(inverse);
        _matrixScale = inverse;
        Log($"mpv-angle: DPI 合成 {scaleX:F3}/{scaleY:F3} · DXGI 矩阵 {inverse.X:F4}/{inverse.Y:F4}");
    }

    /// <summary>渲染线程把交换链交给 UI：ISwapChainPanelNative.SetSwapChain 只能在 UI 线程调。</summary>
    private void RequestAttachToPanel(IDXGISwapChain1 swapChain)
    {
        IntPtr pointer = swapChain.NativePointer;
        Marshal.AddRef(pointer);

        if (_ui is null)
        {
            Marshal.Release(pointer);
            return;
        }

        if (!_ui.TryEnqueue(() =>
            {
                try
                {
                    AttachToPanel(pointer);
                }
                finally
                {
                    Marshal.Release(pointer);
                }
            }))
        {
            Marshal.Release(pointer);
        }
    }

    private void AttachToPanel(IntPtr swapChain)
    {
        IntPtr panelUnknown = IntPtr.Zero;
        try
        {
            try
            {
                panelUnknown = WinRT.MarshalInspectable<object>.FromManaged(_panel);
            }
            catch
            {
                panelUnknown = Marshal.GetIUnknownForObject(_panel);
            }

            if (panelUnknown == IntPtr.Zero)
            {
                Log("mpv-angle: 拿不到 SwapChainPanel 的 IUnknown");
                return;
            }

            string[] guids = ["63AAD0B8-7C24-40FF-85A8-640D944CC325", "F92F19D2-3ADE-45A6-A20C-F6F1EA90554B"];
            foreach (string text in guids)
            {
                Guid iid = new(text);
                int hr = Marshal.QueryInterface(panelUnknown, in iid, out IntPtr native);
                if (hr < 0 || native == IntPtr.Zero)
                {
                    continue;
                }

                try
                {
                    IntPtr vtable = Marshal.ReadIntPtr(native);
                    IntPtr setSwapChain = Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size);
                    var fn = Marshal.GetDelegateForFunctionPointer<SetSwapChainFn>(setSwapChain);
                    int rc = fn(native, swapChain);
                    if (rc < 0)
                    {
                        Log($"mpv-angle: SetSwapChain 返回 0x{rc:X8}（{text[..8]}）");
                        continue;
                    }

                    Log($"mpv-angle: 交换链已挂上 SwapChainPanel（{text[..8]}）");
                    return;
                }
                finally
                {
                    Marshal.Release(native);
                }
            }

            Log("mpv-angle: ISwapChainPanelNative 查询失败");
        }
        catch (Exception e)
        {
            Log("mpv-angle: 挂交换链抛了 " + e.GetType().Name + " · " + e.Message);
        }
        finally
        {
            if (panelUnknown != IntPtr.Zero)
            {
                Marshal.Release(panelUnknown);
            }
        }
    }

    // ── 渲染目标：D3D11 纹理 → EGLImage → GL 纹理 → FBO ────────────────────

    private void EnsureRenderTargetLocked(uint width, uint height)
    {
        _redrawPending = true;
        if (width < 2 || height < 2)
        {
            return;
        }

        if (_device is null || _eglDisplay == IntPtr.Zero)
        {
            ReleaseRenderTargetLocked();
            return;
        }

        // 关键：UI 线程上有多枚 presenter，各自一套 EGL context。
        // 不先设成自己的，glGen/glBind 会落到别人（或没有）context 上，
        // mpv 随后往这个"看不见的 FBO"里画就报 INVALID_FRAMEBUFFER_OPERATION。
        if (eglMakeCurrent(_eglDisplay, _eglSurface, _eglSurface, _eglContext) == 0)
        {
            Log("mpv-angle: 建渲染目标前 makeCurrent 失败");
            return;
        }

        ReleaseRenderTargetLocked();

        if (_directSwapChainRequested && !_gpuCropEnabled && !_directSwapChainFallback && _swapChain is not null)
        {
            try
            {
                _directBackBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
                AttachRenderTargetTextureLocked(_directBackBuffer, width, height, "直画交换链后缓冲");
                _directSwapChainActive = true;
                Log($"mpv-angle: 直画后缓冲 {width}x{height} · 跳过 CopyResource");
                return;
            }
            catch (Exception e)
            {
                _directSwapChainActive = false;
                _directSwapChainFallback = true;
                Log("mpv-angle: 直画后缓冲不可用，回退离屏路径 · " + e.GetType().Name + " · " + e.Message);
                ReleaseRenderTargetLocked();
            }
        }

        var desc = new Texture2DDescription
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        };
        _offscreen = _device.CreateTexture2D(desc);
        _gpuCrop?.ResetSource();

        // 渲染目标换尺寸时保留 GpuCropEngine：它内部的统计资源不随画布尺寸变化，
        // 下一帧 EnsureSource 会按新源纹理重建 _sourceCopy；若这里重建 engine，
        // 会把已稳定的 crop 清零，形成「裁一下 → 画布变 → 又回全画幅」的循环。

        AttachRenderTargetTextureLocked(_offscreen, width, height, "离屏纹理");
    }

    /// <summary>把一张 D3D11 纹理经 EGLImage 挂成当前 GL 上下文的 FBO。</summary>
    private void AttachRenderTargetTextureLocked(ID3D11Texture2D texture, uint width, uint height, string what)
    {
        _eglImage = eglCreateImageKHR(_eglDisplay, IntPtr.Zero, EGL_D3D11_TEXTURE_ANGLE, texture.NativePointer, null);
        if (_eglImage == IntPtr.Zero)
        {
            throw new InvalidOperationException("eglCreateImageKHR(EGL_D3D11_TEXTURE_ANGLE) 返回空");
        }

        if (_imageTargetTexture is null)
        {
            IntPtr proc = eglGetProcAddress("glEGLImageTargetTexture2DOES");
            if (proc == IntPtr.Zero)
            {
                throw new InvalidOperationException("glEGLImageTargetTexture2DOES 不可用");
            }

            _imageTargetTexture = Marshal.GetDelegateForFunctionPointer<EglImageTargetTextureDelegate>(proc);
        }

        var textureNames = new uint[1];
        glGenTextures(1, textureNames);
        _glTexture = textureNames[0];
        glBindTexture(GL_TEXTURE_2D, _glTexture);
        _imageTargetTexture(GL_TEXTURE_2D, _eglImage);

        var fboNames = new uint[1];
        glGenFramebuffers(1, fboNames);
        _fbo = fboNames[0];
        glBindFramebuffer(GL_FRAMEBUFFER, _fbo);
        glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, _glTexture, 0);
        uint status = glCheckFramebufferStatus(GL_FRAMEBUFFER);
        if (status != GL_FRAMEBUFFER_COMPLETE)
        {
            throw new InvalidOperationException($"FBO 不完整 0x{status:X}");
        }

        Log($"mpv-angle: 渲染目标 {width}x{height}（{what} · D3D11←EGLImage←GL FBO）");
        // 渲染线程独占这套 GL 对象：context 保持 current，直到 DetachRenderLocked 才解绑。
    }

    private void ReleaseRenderTargetLocked()
    {
        // 删 GL 物前先解绑：ANGLE 对"删除仍绑定的对象"会留下粘连的 GL 错误，
        // 下一次 mpv 建纹理时就会以 INVALID_FRAMEBUFFER_OPERATION 冒出来。
        if (_eglDisplay != IntPtr.Zero && eglMakeCurrent(_eglDisplay, _eglSurface, _eglSurface, _eglContext) != 0)
        {
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            if (_fbo != 0)
            {
                glDeleteFramebuffers(1, [_fbo]);
            }

            glBindTexture(GL_TEXTURE_2D, 0);
            if (_glTexture != 0)
            {
                glDeleteTextures(1, [_glTexture]);
            }
        }

        if (_eglImage != IntPtr.Zero && _eglDisplay != IntPtr.Zero)
        {
            eglDestroyImageKHR(_eglDisplay, _eglImage);
            _eglImage = IntPtr.Zero;
        }

        _offscreen?.Dispose();
        _offscreen = null;
        _directBackBuffer?.Dispose();
        _directBackBuffer = null;
        _directSwapChainActive = false;
        _fbo = 0;
        _glTexture = 0;
        ReleaseProbeTargetLocked();
    }

    /// <summary>探针目标是纯 GL 纹理/FBO，只在渲染线程创建、读取和释放。</summary>
    private void EnsureProbeTargetLocked(int width, int height)
    {
        if (_probeFbo != 0 && _probeTexture != 0
            && _probeTextureWidth == width && _probeTextureHeight == height)
        {
            return;
        }

        ReleaseProbeTargetLocked();

        var textures = new uint[1];
        glGenTextures(1, textures);
        _probeTexture = textures[0];
        glBindTexture(GL_TEXTURE_2D, _probeTexture);
        glTexImage2D(GL_TEXTURE_2D, 0, (int)GL_RGBA8, width, height, 0,
            GL_RGBA, GL_UNSIGNED_BYTE, IntPtr.Zero);

        var framebuffers = new uint[1];
        glGenFramebuffers(1, framebuffers);
        _probeFbo = framebuffers[0];
        glBindFramebuffer(GL_FRAMEBUFFER, _probeFbo);
        glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, _probeTexture, 0);
        uint status = glCheckFramebufferStatus(GL_FRAMEBUFFER);
        if (status != GL_FRAMEBUFFER_COMPLETE)
        {
            throw new InvalidOperationException($"探针 FBO 不完整 0x{status:X}");
        }

        _probeTextureWidth = width;
        _probeTextureHeight = height;
        Log($"mpv-angle: 黑边探针目标 {width}x{height}");
    }

    private void ReleaseProbeTargetLocked()
    {
        if (_eglDisplay == IntPtr.Zero)
        {
            _probeFbo = 0;
            _probeTexture = 0;
            _probeTextureWidth = 0;
            _probeTextureHeight = 0;
            return;
        }

        glBindFramebuffer(GL_FRAMEBUFFER, 0);
        if (_probeFbo != 0)
        {
            glDeleteFramebuffers(1, [_probeFbo]);
            _probeFbo = 0;
        }

        glBindTexture(GL_TEXTURE_2D, 0);
        if (_probeTexture != 0)
        {
            glDeleteTextures(1, [_probeTexture]);
            _probeTexture = 0;
        }

        _probeTextureWidth = 0;
        _probeTextureHeight = 0;
    }

    /// <summary>在渲染线程上把当前帧重画到探针 FBO，读回 RGBA；GL 的原点在左下，翻成顶左。</summary>
    private void RenderProbeFrameLocked()
    {
        MpvRenderContext? render = _render;
        if (render is null)
        {
            return;
        }

        int width;
        int height;
        lock (_probeGate)
        {
            width = _probeWidth;
            height = _probeHeight;
        }

        if (width < 2 || height < 2)
        {
            return;
        }

        try
        {
            EnsureProbeTargetLocked(width, height);
            render.RenderOpenGl((int)_probeFbo, width, height, false);

            int stride = width * 4;
            IntPtr native = Marshal.AllocHGlobal(stride * height);
            try
            {
                glBindFramebuffer(GL_FRAMEBUFFER, _probeFbo);
                glReadPixels(0, 0, width, height, GL_RGBA, GL_UNSIGNED_BYTE, native);
                // GL 原点在左下，检测器按顶左扫描；直接在同一个数组里翻行，
                // 避免每张探针再多分配/复制一份整帧（1024 长边时约 4MB）。
                byte[] pixels = new byte[stride * height];
                Marshal.Copy(native, pixels, 0, pixels.Length);
                byte[] row = new byte[stride];
                for (int top = 0, bottom = height - 1; top < bottom; top++, bottom--)
                {
                    Buffer.BlockCopy(pixels, top * stride, row, 0, stride);
                    Buffer.BlockCopy(pixels, bottom * stride, pixels, top * stride, stride);
                    Buffer.BlockCopy(row, 0, pixels, bottom * stride, stride);
                }

                MpvSnapshot snapshot = _client?.Snapshot ?? MpvSnapshot.Empty;
                var frame = new VideoProbeFrame(
                    width, height, stride, pixels, VideoProbePixelFormat.Rgba,
                    snapshot.VideoWidth, snapshot.VideoHeight, snapshot.Generation);
                if (_ui is { } ui)
                {
                    ui.TryEnqueue(() => ProbeFrameReady?.Invoke(frame));
                }
                else
                {
                    ProbeFrameReady?.Invoke(frame);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(native);
                glBindFramebuffer(GL_FRAMEBUFFER, 0);
            }
        }
        catch (Exception ex)
        {
            Log("mpv-angle: 黑边探针失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    // ── mpv render context ───────────────────────────────────────────────

    /// <summary>gl render context 是否已建好。mpv 的 vo=libmpv 必须先有它才能打开文件，
    /// 否则 loadfile 会 fatal「No render context set」、该文件永远没画面（音频照走）。</summary>
    public bool IsRenderContextReady => _render is not null;

    /// <summary>render context 建好（渲染线程上触发）。MpvStageBackend 用它放行挂起的装载。</summary>
    public event Action? RenderContextReady;

    /// <summary>当前出画口的物理像素尺寸；动态倍率只读这个值。</summary>
    internal uint RenderPixelWidth => _renderWidth;
    internal uint RenderPixelHeight => _renderHeight;

    private void EnsureRenderContextLocked()
    {
        if (_render is not null || _client is null)
        {
            return;
        }

        _render = MpvRenderContext.CreateOpenGl(_client, _getProcAddrPtr, IntPtr.Zero);
        Log("mpv-angle: mpv GL render context 已建");
        RenderContextReady?.Invoke();
    }

    // ── 尺寸 / 渲染循环 ──────────────────────────────────────────────────

    public void ApplySize()
    {
        // 面板实际合成缩放优先（多显示器拖动时它会变），拿不到再退回窗口的 RasterizationScale。
        double fallback = XamlRoot?.RasterizationScale ?? 1.0;
        double scaleX = _panel.CompositionScaleX;
        double scaleY = _panel.CompositionScaleY;
        if (!double.IsFinite(scaleX) || scaleX <= 0)
        {
            scaleX = fallback;
        }

        if (!double.IsFinite(scaleY) || scaleY <= 0)
        {
            scaleY = fallback;
        }

        double w = ActualWidth * scaleX;
        double h = ActualHeight * scaleY;
        double scale = scaleX;
        if (w < 2 || h < 2)
        {
            // Loaded 早于布局完成：下一帧再量（最多十次，尺寸真为 0 时不死循环）
            if (_sizeRetries < 10)
            {
                _sizeRetries++;
                DispatcherQueue.TryEnqueue(ApplySize);
            }
            else
            {
                // 10 次都赶在布局完成前跑完了：SizeChanged 不会再主动来，起个低频计时器兜底。
                // 会话没接时不没必要空转——那种情况没有画面要说。
                if (_uiClient is not null)
                {
                    StartSizeProbe();
                }
            }

            // 只在第 1/10 次打日志：候选页每张卡各有一枚，未 Loaded 的会静默重试
            if (_sizeRetries is 1 or 10)
            {
                Log($"mpv-angle: ApplySize 尺寸不足 {ActualWidth:F0}x{ActualHeight:F0}（scale {scale:F2}）· 挂起={_uiClient is not null} · 重试 {_sizeRetries}");
            }

            return;
        }

        _sizeRetries = 0;
        StopSizeProbe();

        uint pw = (uint)Math.Round(w);
        uint ph = (uint)Math.Round(h);
        PostSize(pw, ph, (float)scaleX, (float)scaleY);
    }

    /// <summary>尺寸探针：布局晚于 Loaded 完成时兜底重量，拿到有效尺寸即在 ApplySize 里停掉。</summary>
    private void StartSizeProbe()
    {
        if (_ui is null || _sizeProbe is not null)
        {
            return;
        }

        var timer = _ui.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(300);
        timer.IsRepeating = true;
        timer.Tick += (_, _) =>
        {
            // 会话已摘走就别再量：没有画面要说。
            if (_uiClient is null)
            {
                StopSizeProbe();
                return;
            }

            ApplySize();
        };
        _sizeProbe = timer;
        timer.Start();
    }

    private void StopSizeProbe()
    {
        _sizeProbe?.Stop();
        _sizeProbe = null;
    }

    private void OnHostSizeChanged(object sender, SizeChangedEventArgs e) => SyncFit();

    /// <summary>
    /// GPU 裁剪时交换链画布是内容裁后的比例，但 mpv 仍要往一张完整源比例的
    /// 离屏纹理里出帧；否则完整竖屏源会被 Uniform 塞进 16:9 画布，先产生左右柱状黑边。
    /// </summary>
    private (uint Width, uint Height) ComputeRenderSize(uint displayWidth, uint displayHeight)
    {
        if (!_gpuCropEnabled)
        {
            return (displayWidth, displayHeight);
        }

        MpvSnapshot? snapshot = _uiClient?.Snapshot;
        int sourceWidth = snapshot?.VideoWidth ?? 0;
        int sourceHeight = snapshot?.VideoHeight ?? 0;
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            return (displayWidth, displayHeight);
        }

        double aspect = (double)sourceWidth / sourceHeight;
        uint renderHeight = (uint)Math.Max(2, Math.Round(displayWidth / aspect));
        return (Math.Max(2, displayWidth), renderHeight);
    }

    /// <summary>视频自然尺寸变了才重算（每帧读一次快照，代价可忽略）。</summary>
    private void SyncFitIfVideoChanged()
    {
        int rawWidth = _uiClient?.Snapshot.VideoWidth ?? 0;
        int rawHeight = _uiClient?.Snapshot.VideoHeight ?? 0;
        (int vw, int vh) = MpvDisplaySize.Read(_uiClient, rawWidth, rawHeight);

        // GPU presenter 裁剪没有写 mpv 的 video-crop，dwidth/dheight 仍是完整源尺寸；
        // 这里按 GPU 引擎给出的归一化四边把画布收到内容比例，避免把 16:9 内容
        // 拉进竖屏画布（用户会看到非等比例拉伸）。
        if (_gpuCropEnabled && _gpuCrop is { Enabled: true } gpuCrop && vw > 0 && vh > 0)
        {
            Vector4 crop = gpuCrop.Crop;
            int cropWidth = (int)Math.Round(vw * (1.0 - crop.X - crop.Z));
            int cropHeight = (int)Math.Round(vh * (1.0 - crop.Y - crop.W));
            if (cropWidth > 0 && cropHeight > 0
                && (cropWidth < vw * 0.999 || cropHeight < vh * 0.999))
            {
                vw = Math.Max(1, cropWidth);
                vh = Math.Max(1, cropHeight);
            }
        }

        if (Math.Abs(vw - _fitVideoWidth) <= 2 && Math.Abs(vh - _fitVideoHeight) <= 2)
        {
            return;
        }

        _fitVideoWidth = vw;
        _fitVideoHeight = vh;
        SyncFit();
    }

    /// <summary>
    /// 按 <see cref="Stretch"/> 摆这枚 presenter：
    /// Uniform —— 尺寸收到画面比例、居中，留出来那圈是透明的（透出舞台底）；
    /// UniformToFill / Fill —— 保持铺满，靠 mpv 的 panscan / keepaspect 处理内容。
    /// </summary>
    private void SyncFit()
        {
            FrameworkElement? parent = Parent as FrameworkElement;
            double hostW = parent?.ActualWidth ?? ActualWidth;
            double hostH = parent?.ActualHeight ?? ActualHeight;
            if (hostW < 2 || hostH < 2)
            {
                return;
            }

            int vw = _fitVideoWidth;
            int vh = _fitVideoHeight;
            if (_nativePresenter is { } native
                        && _nativePresenter.VideoWidth > 0
                        && _nativePresenter.VideoHeight > 0)
                    {
                        vw = _nativePresenter.VideoWidth;
                        vh = _nativePresenter.VideoHeight;
                        int cropWidth = _nativePresenter.ContentWidth;
                        int cropHeight = _nativePresenter.ContentHeight;
                        if (cropWidth > 0 && cropHeight > 0
                            && (cropWidth < vw || cropHeight < vh))
                        {
                            vw = cropWidth;
                            vh = cropHeight;
                        }
                    }
            Stretch mode = Stretch;

            if (vw <= 0 || vh <= 0 || mode is Stretch.UniformToFill or Stretch.Fill)
            {
                // 还没拿到画面尺寸：先铺满（与之前一致），装载后立刻收。
                if (_nativePresenter is { } nativeFull)
                {
                    ApplyNativeBox(nativeFull, double.NaN, double.NaN,
                        HorizontalAlignment.Stretch, VerticalAlignment.Stretch);
                }
                else
                {
                    ApplyBox(double.NaN, double.NaN,
                        HorizontalAlignment.Stretch, VerticalAlignment.Stretch);
                }
                ApplyPan(mode);
                return;
            }

            double scale = Math.Min(hostW / vw, hostH / vh);
            double w = Math.Max(2, Math.Round(vw * scale));
            double h = Math.Max(2, Math.Round(vh * scale));
            if (_nativePresenter is { } nativeFit)
            {
                // 原生出画口只缩自己，不缩 MpvAnglePresenter 这层外壳；否则
                // SizeChanged 会把父容器的可用尺寸反向传回来，画面会一轮轮变小。
                ApplyNativeBox(nativeFit, w, h,
                    HorizontalAlignment.Center, VerticalAlignment.Center);
            }
            else
            {
                ApplyBox(w, h, HorizontalAlignment.Center, VerticalAlignment.Center);
            }
            ApplyPan(Stretch.Uniform);
        }

        private static void ApplyNativeBox(
            FrameworkElement native,
            double width,
            double height,
            HorizontalAlignment horizontal,
            VerticalAlignment vertical)
        {
            static bool Near(double a, double b) =>
                double.IsNaN(a) && double.IsNaN(b) || Math.Abs(a - b) < 0.5;

            if (Near(native.Width, width) && Near(native.Height, height)
                && native.HorizontalAlignment == horizontal
                && native.VerticalAlignment == vertical)
            {
                return;
            }

            native.HorizontalAlignment = horizontal;
            native.VerticalAlignment = vertical;
            native.Width = width;
            native.Height = height;
            MfLog.Write($"native-presenter: 画幅 {(double.IsNaN(width) ? 0 : width):F0}x{(double.IsNaN(height) ? 0 : height):F0}");
        }

    private void FitVideoBounds()
    {
        // 自身尺寸变了（含外部代码改 Width/Height）：Uniform 档按父容器重新收一次，
        // Fill 档保持外部给的尺寸，不再回写，避免两边互相拉扯。
        if (Stretch == Stretch.Uniform)
        {
            SyncFit();
        }
    }

    private void ApplyBox(double width, double height, HorizontalAlignment horizontal, VerticalAlignment vertical)
    {
        static bool Near(double a, double b) =>
            double.IsNaN(a) && double.IsNaN(b) || Math.Abs(a - b) < 0.5;

        if (Near(Width, width) && Near(Height, height)
            && HorizontalAlignment == horizontal && VerticalAlignment == vertical)
        {
            return;
        }

        HorizontalAlignment = horizontal;
        VerticalAlignment = vertical;
        Width = width;
        Height = height;
        Log($"mpv-angle: 画幅 {width:F0}x{height:F0} · {horizontal}/{vertical} · 视频 {_fitVideoWidth}x{_fitVideoHeight} · 模式 {Stretch}");
    }

    private void ApplyPan(Stretch mode)
    {
        if (_uiClient is null)
        {
            return;
        }

        // UniformToFill：panscan=1 把画面放大到盖满、多出来的裁掉；Fill：keepaspect=no 直接拉伸。
        string pan = mode == Stretch.UniformToFill ? "1.0" : "0.0";
        if (_appliedPan == pan)
        {
            return;
        }

        _appliedPan = pan;
        _uiClient.SetPropertyString("panscan", pan);
        _uiClient.SetPropertyString("keepaspect", mode == Stretch.Fill ? "no" : "yes");
    }

    private void StartRenderLoop()
    {
        if (_loopRunning)
        {
            return;
        }

        _loopRunning = true;
        _renderThreadStop = false;
        _renderThread = new Thread(RenderLoop)
        {
            IsBackground = true,
            Name = "mpv-angle-render",
            Priority = ThreadPriority.AboveNormal,
        };
        _renderThread.Start();
        Log("mpv-angle: 渲染线程启动");
    }

    private void StopRenderLoop()
    {
        if (!_loopRunning)
        {
            return;
        }

        _loopRunning = false;
        _renderThreadStop = true;
        _renderWake.Set();
        StopSizeProbe();   // 渲染都停了，尺寸探针没必要再量

        Thread? thread = _renderThread;
        if (thread is not null && thread != Thread.CurrentThread)
        {
            // 线程退出时会自己拆 EGL/D3D；预载等首帧可能阻塞 1~2s，给足时间。
            if (!thread.Join(3000))
            {
                Log("mpv-angle: 渲染线程 3s 未退出（继续）");
            }
        }

        _renderThread = null;

        // 停掉后队列里的旧命令（尤其是上一会话的 Attach/Size）没有意义；
        // Loaded 会按 _uiClient 重新投 Attach + 尺寸。
        _renderCommands.Clear();
        Interlocked.Exchange(ref _sizeCommandQueued, 0);
        lock (_sizeGate)
        {
            _pendingSize = null;
        }

        Log("mpv-angle: 渲染线程停止");
    }

    /// <summary>
    /// 渲染线程主循环：先清命令（Attach/Size/Detach/Clear），再尝试出画。
    /// 这一线程独占 EGL context、D3D11 device、FBO 和交换链。
    /// </summary>
    private void RenderLoop()
    {
        while (!_renderThreadStop)
        {
            while (!_renderThreadStop && _renderCommands.TryDequeue(out Action? command))
            {
                try
                {
                    command();
                }
                catch (Exception e)
                {
                    Log("mpv-angle: 渲染命令异常 " + e.GetType().Name + " · " + e.Message);
                }
            }

            if (_renderThreadStop)
            {
                break;
            }

            try
            {
                RenderFrame();
            }
            catch (Exception e)
            {
                Log("mpv-angle: 渲染线程异常 " + e.GetType().Name + " · " + e.Message);
            }

            // 没有会话 / 候场时不要 60Hz 空转：命令、Attach、RenderEnabled=true 都会 Set 唤醒。
            int wait = _client is null || !_renderEnabled ? Timeout.Infinite : 16;
            _renderWake.WaitOne(wait);
        }

        // 线程退出前把 EGL/D3D/交换链都在本线程拆掉。
        try
        {
            DetachRender();
        }
        catch (Exception e)
        {
            Log("mpv-angle: 渲染线程拆台异常 " + e.GetType().Name + " · " + e.Message);
        }

        Log("mpv-angle: 渲染线程退出");
    }

    private void RenderFrame()
    {
        // 候场页的出画口也在各自线程上转：先看开关，别为一次 false 去抢全局 D3D 锁。
        if (!_renderEnabled)
        {
            return;
        }

        lock (AngleRenderGate)
        {
            RenderFrameLocked();
        }
    }

    private void RenderFrameLocked()
    {
        if (!_renderEnabled)
        {
            return;
        }

        var trace = MpvSwitchTrace.Current;
        long tickStart = trace is null ? 0 : Stopwatch.GetTimestamp();
        if (_render is null || _client is null || _swapChain is null ||
            (_offscreen is null && _directBackBuffer is null) ||
            _eglDisplay == IntPtr.Zero || _fbo == 0)
        {
            if (_client is not null)
            {
                trace?.Mark("angle.sink_not_ready", TraceSinkId, _traceCore, _client.Generation);
            }
            return;
        }

        try
        {
            long generation = _client.Generation;
            if (generation == 0)
            {
                return;
            }
            if (trace is not null)
            {
                trace.Record("angle.lock", tickStart, Stopwatch.GetTimestamp(), TraceSinkId, _traceCore, generation);
            }
            if (_client.Snapshot.IsPaused)
            {
                // 暂停时 mpv 不出新帧，两次 Present 之间可能隔几十秒；这不是“出画卡顿”。
                _lastPresentTick = 0;
            }
            bool updated;
            using (trace?.Measure("angle.update", TraceSinkId, _traceCore, generation) ?? default)
            {
                updated = (_render.Update() & 1) != 0;
            }
            bool first = Interlocked.Read(ref _presentedGeneration) != generation;
            bool redraw = _redrawPending;
            bool probe = Interlocked.Exchange(ref _probeRequested, 0) != 0;
            // 首帧必须先让 mpv 消费掉才会完成 restart；暂停的源可能没有第二次通知，
            // 所以确认新文件就绪后即使 update 为 0，也要把这帧重画一次再提交。
            bool ready = !first || _client.Snapshot.FileLoaded;
            if (!updated && !(first && ready) && !(redraw && ready))
            {
                if (probe)
                {
                    Interlocked.Exchange(ref _probeRequested, 1);
                }

                trace?.Mark("angle.no_frame", TraceSinkId, _traceCore, generation);
                return;
            }

            // 视频自然尺寸变化要摆 presenter 的 Width/Height —— 那是 UI 线程的活，
            // 不能在渲染线程里调 SyncFit；放到下面 Rendered 回 UI 的队列里做。
            using (trace?.Measure("angle.render", TraceSinkId, _traceCore, generation) ?? default)
            {
                _render.RenderOpenGl((int)_fbo, (int)_renderWidth, (int)_renderHeight, false);
            }
            if (_gpuCropEnabled && _gpuCrop is null && _device is not null && _context is not null)
            {
                _gpuCrop = new GpuCropEngine(_device, _context);
            }
            if (_gpuCropEnabled && _gpuCrop is { Enabled: true })
            {
                _gpuCrop.Update(_offscreen!, _renderWidth, _renderHeight);
            }
            if (!ready || generation != _client.Generation)
            {
                // 新文件还没 file-loaded（或这一拍里又换了源）：上面那一下只是在推进 restart，
                // 绝不能把这张（上一条的）画面记成当前代的帧。
                if (probe)
                {
                    Interlocked.Exchange(ref _probeRequested, 1);
                }

                trace?.Mark("angle.frame_withheld", TraceSinkId, _traceCore, generation);
                return;
            }

            if (probe)
            {
                RenderProbeFrameLocked();
            }

            if (!DirectSwapChain)
            {
                using (trace?.Measure("angle.copy", TraceSinkId, _traceCore, generation) ?? default)
                {
                    using ID3D11Texture2D backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
                    if (_gpuCropEnabled && _gpuCrop is { Enabled: true })
                    {
                        _gpuCrop.Draw(backBuffer, _bufferWidth, _bufferHeight);
                    }
                    else
                    {
                        _context!.CopyResource(backBuffer, _offscreen);
                    }
                }
            }
            else
            {
                // 直画后缓冲没有 CopyResource；glFlush 只提交 ANGLE 的 GL 命令，不等 GPU（不用 glFinish）。
                glFlush();
            }

            long presentStart = trace is null ? 0 : Stopwatch.GetTimestamp();
            // 不在 UI 线程上等 VSync：等一次 Present 就是一整帧，评论展开动画会被拖到 30fps。
            // sync=0 + DoNotWait：能提交就提交，提交不了就丢掉这一帧等 mpv 下一次新帧，
            // 不在下一拍重画重试（那会把 UI 线程连续占满，实测反而更慢）。
            var result = _swapChain.Present(0, PresentFlags.DoNotWait);
            if (trace is not null)
            {
                long submitted = Stopwatch.GetTimestamp();
                trace.Record("angle.present", presentStart, submitted, TraceSinkId, _traceCore, generation, $"hr=0x{result.Code:X8}");
                if (result.Code == 0)
                {
                    trace.Record("present.ok", submitted, submitted, TraceSinkId, _traceCore, generation,
                        FormattableString.Invariant($"updated={(updated ? 1 : 0)} pos={_client.Snapshot.PositionSeconds:F3}"));
                }
            }
            result.CheckError();
            if (result.Code != 0)
            {
                // DXGI_STATUS_WAS_STILL_DRAWING：这一帧没提交，等 mpv 下一次新帧再说。
                return;
            }


            Interlocked.Exchange(ref _presentedGeneration, generation);
            _redrawPending = false;   // 目标重建后欠的那一帧已经补上了
            _presentCount++;
            long nowTick = Environment.TickCount64;
            if (_presentCount == 1)
            {
                _firstPresentTick = nowTick;
            }

            _lastPresentFresh = updated;   // 揭幕判据只认这一种“新内容帧”

            // 正常 60Hz 是 16ms 一帧；超过 80ms 就是肉眼可见的一顿。
            // 记下来和 mf.log 里换台/预载的时间线对齐，不要拿猜测代替这一行。
            if (_lastPresentTick != 0 && nowTick - _lastPresentTick >= 80)
            {
                Log($"mpv-angle: 出画卡顿 {nowTick - _lastPresentTick}ms（第 {_presentCount} 帧 · 代次 {generation}）");
            }

            _lastPresentTick = nowTick;

            // 每一帧都通知：会话层靠它判断「新文件的帧已经上屏」。
            using (trace?.Measure("angle.callback", TraceSinkId, _traceCore, generation) ?? default)
            {
                // 事件回 UI：会话层的揭幕判据和字段都在 UI 线程上读写；
                // 视频尺寸变化后的 SyncFit 也在这里做（要读写 XAML 的 Width/Height）。
                if (_ui is { } ui)
                {
                    ui.TryEnqueue(() =>
                    {
                        if (_uiClient is not null)
                        {
                            SyncFitIfVideoChanged();
                        }

                        Rendered?.Invoke();
                    });
                }
                else
                {
                    Rendered?.Invoke();
                }
            }

            if (_presentCount == 1)
            {
                // Attach 时还没装载，hwdec-current 一定是 none；首帧后重读才是真的
                _hwdecLabel = _client?.GetPropertyString("hwdec-current") ?? "(none)";
                Log($"mpv-angle: 首帧已上屏 · hwdec={_hwdecLabel}");
            }
            else if (_presentCount == 120)
            {
                long elapsedMs = _firstPresentTick > 0 ? nowTick - _firstPresentTick : 0;
                string fps = elapsedMs > 0 ? $" · 首 {_presentCount} 帧 {elapsedMs}ms · {(_presentCount - 1) * 1000.0 / elapsedMs:F1}fps" : string.Empty;
                Log($"mpv-angle: 已 Present {_presentCount} 帧 · hwdec={_hwdecLabel}{fps}");
            }
        }
        catch (Exception ex)
        {
            // 绝不在这里停循环：一停就是"首帧冻住、进度条照走"。
            trace?.Mark("angle.error", TraceSinkId, _traceCore, _client?.Generation ?? 0, "type=" + ex.GetType().Name);
            // 连续失败只在头几次打日志，随后每 300 帧补一条，避免刷屏。
            if (_frameErrors++ < 3 || _frameErrors % 300 == 0)
            {
                Log("mpv-angle: 渲染帧异常 " + ex.GetType().Name + " · " + ex.Message);
            }

            try
            {
                eglMakeCurrent(_eglDisplay, _eglSurface, _eglSurface, _eglContext);
                if (_frameErrors == 3)
                {
                    // 三次都错：多半是渲染目标被别的 context 弄脏了，整套重建一次
                    EnsureRenderTargetLocked(_renderWidth, _renderHeight);
                }
            }
            catch
            {
                // ignore
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetSwapChainFn(IntPtr self, IntPtr swapChain);
}
#endif