#if HAS_UNO
using System;
using Microsoft.UI.Xaml.Controls;

namespace WinDouYin.Controls;

/// <summary>Uno 档没有 ANGLE/D3D11/交换链，这一档整体不编；同形状空壳让共享代码过类型检查。</summary>
public sealed partial class MpvAnglePresenter : Grid
{
    public event Action<string>? Log;
    internal int TraceSinkId => 0;

    public void Attach(object client) => _ = Log;

    public void Detach() { }

    public void Clear() { }

    public void ApplySize() { }
}
#else
using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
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

    private readonly object _gate = new();

    private IntPtr _eglDisplay;
    private IntPtr _eglContext;
    private IntPtr _eglSurface;
    private IntPtr _eglImage;

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGISwapChain1? _swapChain;
    private ID3D11Texture2D? _offscreen;
    private uint _fbo;
    private uint _glTexture;
    private uint _bufferWidth;
    private uint _bufferHeight;

    private MpvClient? _client;
    private MpvClient? _pendingClient;
    private MpvRenderContext? _render;
    private bool _attachedToPanel;
        private Vector2 _matrixScale;
        private bool _loopRunning;

        /// <summary>
        /// 候场页关掉出画循环（只订阅 CompositionTarget.Rendering、不调用 mpv render）。
        /// 后台预载时它的 render 会等新文件首帧，实测把整个 UI 线程卡住 1~2 秒；
        /// 前台那枚 Present 也跟着空档。上台（Standby=false）再打开并补一次重画。
        /// </summary>
        private bool _renderEnabled = true;
        private int _presentCount;

        /// <summary>上一帧提交的时刻：用来量两次 Present 之间异常长的那一段。</summary>
        private long _lastPresentTick;
        private long _presentedGeneration;

        /// <summary>
        /// 换台/改尺寸会把渲染目标（或交换链）重建，旧内容一清就没了。此刻源可能还是**暂停**的，
        /// mpv 不会有 update，于是画面上只剩幕布，直到播放真正跑起来——用户看到的就是「切过去要等一秒」。
        /// 这一拍标记「欠一次重画」，由渲染循环在有源时补上。
        /// </summary>
        private bool _redrawPending;

        private int _frameErrors;
        private string _hwdecLabel = "(none)";

    private int _sizeRetries;
    private int _fitVideoWidth;
    private int _fitVideoHeight;
    private string _appliedPan = "?";
    private int _traceCore;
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

        /// <summary>
        /// 当前这一代装载的首帧是否已经落在这块画布上（曲目/出画口都可能换过）。
        /// `_client.Generation` 在每次 Open 时递增，Present 成功后记下代次；两者一致才算数。
        /// </summary>
        internal bool HasPresentedFrame => _presentedGeneration != 0 && _client?.Generation == _presentedGeneration;

        /// <summary>
        /// 刚提交的这一帧是不是 mpv 的新内容帧（<c>render_context_update</c> 给了更新）。
        /// 重画保留帧、resize 补画、换出画口补画都是 false：揭幕判据不能用它们冒充“画面开始走了”。
        /// </summary>
        internal bool LastPresentFresh { get; private set; }

    /// <summary>渲染目标被重建/换出画口后，欠一帧要补画（源可能停着，mpv 不会自己 update）。</summary>
    internal void RequestRedraw() => _redrawPending = true;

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
            }
        }
    }

    public MpvAnglePresenter()
    {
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
            ApplySize();
            StartRenderLoop();
        };
        Unloaded += (_, _) =>
        {
            if (Parent is FrameworkElement parent)
            {
                parent.SizeChanged -= OnHostSizeChanged;
            }

            StopRenderLoop();
        };
        Log("mpv-angle: presenter 已创建");
    }

    // ── 日志 ─────────────────────────────────────────────────────────────
    private static void Log(string text) => MfLog.Write(text);

    // ── Attach / Detach ──────────────────────────────────────────────────

    /// <summary>接上一条 mpv 会话：建 EGL/ANGLE 设备/渲染目标/render context。
    /// 元素还没有尺寸时先记下，等 ApplySize（Loaded/SizeChanged）再真正接。</summary>
    public bool Attach(MpvClient client)
    {
        _traceCore = MpvSwitchTrace.IdFor(client);
        using var measured = MpvSwitchTrace.Current?.Measure("angle.attach", TraceSinkId, _traceCore, client.Generation) ?? default;
        _pendingClient = client;

        // 同一个出画口在槽位轮转里会被摘了再挂（Detach 把 buffer 尺寸清零了）。
        // 此时没有 Loaded/SizeChanged 可等，必须按当下元素尺寸现量一次，否则永远接不上。
        if (_bufferWidth < 2 || _bufferHeight < 2)
        {
            ApplySize();
        }

        return TryAttachNow();
    }

    private bool TryAttachNow()
    {
        lock (_gate)
        {
            MpvClient? client = _pendingClient;
            if (client is null)
            {
                return false;
            }

            if (ReferenceEquals(_client, client) && _render is not null)
            {
                return true;
            }

            uint width = _bufferWidth;
            uint height = _bufferHeight;
            if (width < 2 || height < 2)
            {
                // 尺寸还没到：等 ApplySize
                return false;
            }

            // 拆旧资源会清掉缓冲尺寸。新会话须用这一拍量到的尺寸，否则会一直等窗口再触发 SizeChanged。
            DetachLocked();
            _client = client;
            try
            {
                if (!EnsureEglLocked())
                {
                    DetachLocked();   // 别把已取得的 EGL display 引用漏在这一半
                    _client = null;
                    return false;
                }

                if (!EnsureSwapChainLocked(width, height))
                {
                    DetachLocked();
                    _client = null;
                    return false;
                }

                EnsureRenderContextLocked();
                _hwdecLabel = client.GetPropertyString("hwdec-current") ?? "(none)";
                Log($"mpv-angle: 会话已接上 · hwdec={_hwdecLabel}");
                SyncFit();
                StartRenderLoop();
                return true;
            }
            catch (Exception e)
            {
                Log("mpv-angle: Attach 失败 " + e.GetType().Name + " · " + e.Message);
                DetachLocked();
                _client = null;
                return false;
            }
        }
    }

    public void Detach()
    {
        using var measured = MpvSwitchTrace.Current?.Measure("angle.detach", TraceSinkId, _traceCore, _client?.Generation ?? 0) ?? default;
        lock (_gate)
        {
            DetachLocked();
            _client = null;
            _pendingClient = null;
            _traceCore = 0;
        }
    }

    /// <summary>
    /// 把交换链后缓冲清成黑色并 Present 一次。换条时在盖幕之后调用：
    /// 即使幕布因某种原因没盖住，屏幕上也是黑场，不会留着上一条的最后一帧。
    /// 只动交换链，不碰 mpv 会话；没有交换链时静默跳过。
    /// </summary>
    public void Clear()
    {
        using var measured = MpvSwitchTrace.Current?.Measure("angle.clear", TraceSinkId, _traceCore, _client?.Generation ?? 0) ?? default;
        lock (_gate)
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
    }

    private void DetachLocked()
    {
        StopRenderLoop();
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

        _attachedToPanel = false;
        _bufferWidth = 0;
        _bufferHeight = 0;
        _presentCount = 0;
        _lastPresentTick = 0;
        _presentedGeneration = 0;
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

    private static IDXGISwapChain1 CreateSwapChain(ID3D11Device device, uint width, uint height)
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
            BufferUsage = Usage.RenderTargetOutput,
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
            _swapChain = CreateSwapChain(_device, width, height);
            _bufferWidth = width;
            _bufferHeight = height;
            AttachToPanel();
            ApplyCompositionMatrixLocked();
            EnsureRenderTargetLocked(width, height);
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
        // ResizeBuffers 会让旧后缓冲失效，矩阵要按新链重设一次
        _matrixScale = default;
        ApplyCompositionMatrixLocked();
        EnsureRenderTargetLocked(width, height);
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

        float scaleX = _panel.CompositionScaleX;
        float scaleY = _panel.CompositionScaleY;
        float fallback = (float)(XamlRoot?.RasterizationScale ?? 1.0);
        if (!float.IsFinite(scaleX) || scaleX <= 0)
        {
            scaleX = fallback;
        }

        if (!float.IsFinite(scaleY) || scaleY <= 0)
        {
            scaleY = fallback;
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

    private void AttachToPanel()
    {
        if (_attachedToPanel || _swapChain is null)
        {
            return;
        }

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
                    int rc = fn(native, _swapChain.NativePointer);
                    if (rc < 0)
                    {
                        Log($"mpv-angle: SetSwapChain 返回 0x{rc:X8}（{text[..8]}）");
                        continue;
                    }

                    _attachedToPanel = true;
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

        _eglImage = eglCreateImageKHR(_eglDisplay, IntPtr.Zero, EGL_D3D11_TEXTURE_ANGLE, _offscreen.NativePointer, null);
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

        Log($"mpv-angle: 渲染目标 {width}x{height}（D3D11←EGLImage←GL FBO）");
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
        _fbo = 0;
        _glTexture = 0;
    }

    // ── mpv render context ───────────────────────────────────────────────

    private void EnsureRenderContextLocked()
    {
        if (_render is not null || _client is null)
        {
            return;
        }

        _render = MpvRenderContext.CreateOpenGl(_client, _getProcAddrPtr, IntPtr.Zero);
        Log("mpv-angle: mpv GL render context 已建");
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

            // 只在第 1/10 次打日志：候选页每张卡各有一枚，未 Loaded 的会静默重试
            if (_sizeRetries is 1 or 10)
            {
                Log($"mpv-angle: ApplySize 尺寸不足 {ActualWidth:F0}x{ActualHeight:F0}（scale {scale:F2}）· 挂起={_pendingClient is not null} · 重试 {_sizeRetries}");
            }

            return;
        }

        _sizeRetries = 0;

        uint pw = (uint)Math.Round(w);
        uint ph = (uint)Math.Round(h);
        lock (_gate)
        {
            if (_client is null || _render is null)
            {
                // 还没接会话：记住尺寸，Attach 时用
                _bufferWidth = pw;
                _bufferHeight = ph;
            }
            else
            {
                try
                {
                    if (EnsureSwapChainLocked(pw, ph))
                    {
                        eglMakeCurrent(_eglDisplay, _eglSurface, _eglSurface, _eglContext);
                    }
                }
                catch (Exception e)
                {
                    Log("mpv-angle: ApplySize 失败 " + e.GetType().Name + " · " + e.Message);
                }
            }
        }

        // 尺寸到位 + 有挂起的会话 → 真正接上
        TryAttachNow();
    }

    private void OnHostSizeChanged(object sender, SizeChangedEventArgs e) => SyncFit();

    /// <summary>视频自然尺寸变了才重算（每帧读一次快照，代价可忽略）。</summary>
    private void SyncFitIfVideoChanged()
    {
        int vw = _client?.Snapshot.VideoWidth ?? 0;
        int vh = _client?.Snapshot.VideoHeight ?? 0;
        if (vw == _fitVideoWidth && vh == _fitVideoHeight)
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
        Stretch mode = Stretch;

        if (vw <= 0 || vh <= 0)
        {
            // 还没拿到画面尺寸：先铺满（与之前一致），装载后立刻收
            ApplyBox(double.NaN, double.NaN, HorizontalAlignment.Stretch, VerticalAlignment.Stretch);
            ApplyPan(mode);
            return;
        }

        if (mode is Stretch.UniformToFill or Stretch.Fill)
        {
            ApplyBox(double.NaN, double.NaN, HorizontalAlignment.Stretch, VerticalAlignment.Stretch);
            ApplyPan(mode);
            return;
        }

        double scale = Math.Min(hostW / vw, hostH / vh);
        double w = Math.Max(2, Math.Round(vw * scale));
        double h = Math.Max(2, Math.Round(vh * scale));
        ApplyBox(w, h, HorizontalAlignment.Center, VerticalAlignment.Center);
        ApplyPan(Stretch.Uniform);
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
        if (_client is null)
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
        _client.SetPropertyString("panscan", pan);
        _client.SetPropertyString("keepaspect", mode == Stretch.Fill ? "no" : "yes");
    }

    private void StartRenderLoop()
    {
        if (_loopRunning)
        {
            return;
        }

        _loopRunning = true;
        CompositionTarget.Rendering += OnRendering;
        Log("mpv-angle: 渲染循环开始");
    }

    private void StopRenderLoop()
    {
        if (!_loopRunning)
        {
            return;
        }

        _loopRunning = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, object e)
    {
        if (!_renderEnabled)
        {
            return;
        }

        var trace = MpvSwitchTrace.Current;
        long tickStart = trace is null ? 0 : Stopwatch.GetTimestamp();
        lock (_gate)
        {
            if (_render is null || _client is null || _swapChain is null || _offscreen is null ||
                _eglDisplay == IntPtr.Zero || _fbo == 0)
            {
                if (_client is not null || _pendingClient is not null)
                {
                    trace?.Mark("angle.sink_not_ready", TraceSinkId, _traceCore, (_client ?? _pendingClient)?.Generation ?? 0);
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
                int current;
                using (trace?.Measure("angle.make_current", TraceSinkId, _traceCore, generation) ?? default)
                {
                    current = eglMakeCurrent(_eglDisplay, _eglSurface, _eglSurface, _eglContext);
                }
                if (current == 0)
                {
                    trace?.Mark("angle.make_current_failed", TraceSinkId, _traceCore, generation);
                    return;
                }

                bool updated;
                using (trace?.Measure("angle.update", TraceSinkId, _traceCore, generation) ?? default)
                {
                    updated = (_render.Update() & 1) != 0;
                }
                bool first = _presentedGeneration != generation;
                bool redraw = _redrawPending;
                // 首帧必须先让 mpv 消费掉才会完成 restart；暂停的源可能没有第二次通知，
                // 所以确认新文件就绪后即使 update 为 0，也要把这帧重画一次再提交。
                bool ready = !first || _client.Snapshot.FileLoaded;
                if (!updated && !(first && ready) && !(redraw && ready))
                {
                    trace?.Mark("angle.no_frame", TraceSinkId, _traceCore, generation);
                    return;
                }

                using (trace?.Measure("angle.fit", TraceSinkId, _traceCore, generation) ?? default)
                {
                    SyncFitIfVideoChanged();
                }
                using (trace?.Measure("angle.render", TraceSinkId, _traceCore, generation) ?? default)
                {
                    _render.RenderOpenGl((int)_fbo, (int)_bufferWidth, (int)_bufferHeight, false);
                }
                if (!ready || generation != _client.Generation)
                {
                    // 新文件还没 file-loaded（或这一拍里又换了源）：上面那一下只是在推进 restart，
                    // 绝不能把这张（上一条的）画面记成当前代的帧。
                    trace?.Mark("angle.frame_withheld", TraceSinkId, _traceCore, generation);
                    return;
                }

                using (trace?.Measure("angle.copy", TraceSinkId, _traceCore, generation) ?? default)
                {
                    using ID3D11Texture2D backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
                    _context!.CopyResource(backBuffer, _offscreen);
                }

                long presentStart = trace is null ? 0 : Stopwatch.GetTimestamp();
                var result = _swapChain.Present(1, PresentFlags.None);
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
                    return;   // DXGI 的非零状态码不意味着画面已经提交
                }

                _presentedGeneration = generation;
                _redrawPending = false;   // 目标重建后欠的那一帧已经补上了
                _presentCount++;
                LastPresentFresh = updated;   // 揭幕判据只认这一种“新内容帧”

                // 正常 60Hz 是 16ms 一帧；超过 80ms 就是肉眼可见的一顿。
                // 记下来和 mf.log 里换台/预载的时间线对齐，不要拿猜测代替这一行。
                long nowTick = Environment.TickCount64;
                if (_lastPresentTick != 0 && nowTick - _lastPresentTick >= 80)
                {
                    Log($"mpv-angle: 出画卡顿 {nowTick - _lastPresentTick}ms（第 {_presentCount} 帧 · 代次 {generation}）");
                }

                _lastPresentTick = nowTick;

                // 每一帧都通知：会话层靠它判断「新文件的帧已经上屏」。
                using (trace?.Measure("angle.callback", TraceSinkId, _traceCore, generation) ?? default)
                {
                    Rendered?.Invoke();
                }

                if (_presentCount == 1)
                {
                    // Attach 时还没装载，hwdec-current 一定是 none；首帧后重读才是真的
                    _hwdecLabel = _client?.GetPropertyString("hwdec-current") ?? "(none)";
                    Log($"mpv-angle: 首帧已上屏 · hwdec={_hwdecLabel}");
                }
                else if (_presentCount == 120)
                {
                    Log($"mpv-angle: 已 Present {_presentCount} 帧 · hwdec={_hwdecLabel}");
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
                        EnsureRenderTargetLocked(_bufferWidth, _bufferHeight);
                    }
                }
                catch
                {
                    // ignore
                }
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetSwapChainFn(IntPtr self, IntPtr swapChain);
}
#endif