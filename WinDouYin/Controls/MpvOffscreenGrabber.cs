#if !HAS_UNO
using System;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using WinDouYin.Mpv;

namespace WinDouYin.Controls;

/// <summary>
/// 「离屏抓一帧」：自己的 EGL/ANGLE 上下文 + 一张小纹理 + staging 读回，不出到任何面板。
///
/// 为什么不用出画口那枚 <see cref="MpvAnglePresenter"/>：它要交换链、要挂 SwapChainPanel、
/// 要跟 XAML 合成器打交道；幕布只要一张静止位图，挂面板纯属多余，
/// 而且交换链只存在于有窗口的页面里，后台线程根本不能碰。
///
/// 调用约定：所有方法都必须在**创建它的那条线程**上调（render context 要求自己的
/// GL 上下文在该线程 current）。<see cref="Dispose"/> 也一样。
/// </summary>
internal sealed class MpvOffscreenGrabber : IDisposable
{
    // ── EGL ──────────────────────────────────────────────────────────────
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

    // ── GL ───────────────────────────────────────────────────────────────
    private const uint GL_TEXTURE_2D = 0x0DE1;
    private const uint GL_FRAMEBUFFER = 0x8D40;
    private const uint GL_COLOR_ATTACHMENT0 = 0x8CE0;
    private const uint GL_FRAMEBUFFER_COMPLETE = 0x8CD5;

    [DllImport("libEGL.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr eglGetProcAddress([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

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

    private IntPtr _display;
    private IntPtr _context;
    private IntPtr _surface;
    private IntPtr _image;

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context11;
    /// <summary>
    /// 按目标高度缓存的离屏目标。**不能每次都删了重建**：建一张 D3D11 纹理 + EGLImage + FBO
    /// 要在 UI 线程上花 150~200ms（实测「出画卡顿」就卡在这几下），而视频宽高比翻来覆去
    /// 就那么几种（16:9 / 9:16 / 4:3 / 1:1），按高度记住即可。
    /// </summary>
    private readonly Dictionary<int, (ID3D11Texture2D Target, IntPtr Image, uint Fbo, uint GlTexture)> _targets = new();

    private ID3D11Texture2D? _target;
    private uint _fbo;
    private uint _glTexture;
    private int _width;
    private int _height;

    private MpvRenderContext? _render;
    private MpvClient? _renderClient;

    /// <summary>创建 GL 上下文与设备。失败只回一句话，调用方记日志后放弃扫描（不能把播放带走）。</summary>
    public bool TryPrepare(int width, int height, out string error)
    {
        lock (MpvAnglePresenter.DeviceGate)
        {
            return TryPrepareCore(width, height, out error);
        }
    }

    private bool TryPrepareCore(int width, int height, out string error)
    {
        error = string.Empty;
        try
        {
            if (_display == IntPtr.Zero)
            {
                _display = MpvAnglePresenter.AcquireDisplay();
                if (_display == IntPtr.Zero)
                {
                    error = "EGL display 初始化失败";
                    return false;
                }

                int[] configAttribs =
                [
                    EGL_SURFACE_TYPE, EGL_PBUFFER_BIT,
                    EGL_RENDERABLE_TYPE, EGL_OPENGL_ES3_BIT,
                    0x3024, 8, 0x3023, 8, 0x3022, 8, 0x3021, 8, EGL_NONE,
                ];
                var configs = new IntPtr[1];
                if (eglChooseConfig(_display, configAttribs, configs, 1, out int numConfig) == 0 || numConfig <= 0)
                {
                    error = "eglChooseConfig 失败";
                    return false;
                }

                _context = eglCreateContext(_display, configs[0], IntPtr.Zero, [EGL_CONTEXT_CLIENT_VERSION, 3, EGL_NONE]);
                if (_context == IntPtr.Zero)
                {
                    error = "eglCreateContext 失败";
                    return false;
                }

                _surface = eglCreatePbufferSurface(_display, configs[0], [EGL_WIDTH, 1, EGL_HEIGHT, 1, EGL_NONE]);
                if (_surface == IntPtr.Zero || eglMakeCurrent(_display, _surface, _surface, _context) == 0)
                {
                    error = "抓帧上下文 makeCurrent 失败";
                    return false;
                }
            }

            if (_device is null)
            {
                if (eglQueryDisplayAttribEXT(_display, EGL_DEVICE_EXT, out IntPtr eglDevice) == 0 ||
                    eglQueryDeviceAttribEXT(eglDevice, EGL_D3D11_DEVICE_ANGLE, out IntPtr d3dDevice) == 0 ||
                    d3dDevice == IntPtr.Zero)
                {
                    error = "取不到 ANGLE 的 D3D11 device";
                    return false;
                }

                // 借用指针：Vortice 的裸指针构造不 AddRef，Dispose 时却会 Release。
                Marshal.AddRef(d3dDevice);
                _device = new ID3D11Device(d3dDevice);
                _context11 = _device.ImmediateContext;
            }

            if (_target is not null && _width == width && _height == height)
            {
                return true;
            }

            if (eglMakeCurrent(_display, _surface, _surface, _context) == 0)
            {
                error = "抓帧 makeCurrent 失败";
                return false;
            }

            if (_targets.TryGetValue(height, out var cached))
            {
                (_target, _image, _fbo, _glTexture, _width, _height) = (cached.Target, cached.Image, cached.Fbo, cached.GlTexture, width, height);
                return true;
            }

            {

                _target = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                    CPUAccessFlags = CpuAccessFlags.None,
                    MiscFlags = ResourceOptionFlags.None,
                });

                _image = eglCreateImageKHR(_display, IntPtr.Zero, EGL_D3D11_TEXTURE_ANGLE, _target.NativePointer, null);
                if (_image == IntPtr.Zero)
                {
                    error = "eglCreateImageKHR 返回空";
                    return false;
                }

                if (_imageTargetTexture is null)
                {
                    IntPtr proc = eglGetProcAddress("glEGLImageTargetTexture2DOES");
                    if (proc == IntPtr.Zero)
                    {
                        error = "glEGLImageTargetTexture2DOES 不可用";
                        return false;
                    }

                    _imageTargetTexture = Marshal.GetDelegateForFunctionPointer<EglImageTargetTextureDelegate>(proc);
                }

                uint[] tex = new uint[1];
                glGenTextures(1, tex);
                _glTexture = tex[0];
                glBindTexture(GL_TEXTURE_2D, _glTexture);
                _imageTargetTexture(GL_TEXTURE_2D, _image);

                uint[] fbo = new uint[1];
                glGenFramebuffers(1, fbo);
                _fbo = fbo[0];
                glBindFramebuffer(GL_FRAMEBUFFER, _fbo);
                glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, _glTexture, 0);
                uint status = glCheckFramebufferStatus(GL_FRAMEBUFFER);
                if (status != GL_FRAMEBUFFER_COMPLETE)
                {
                    error = $"抓帧 FBO 不完整 0x{status:X}";
                    return false;
                }

                _width = width;
                _height = height;
                _targets[height] = (_target, _image, _fbo, _glTexture);
            }

            return true;
        }
        catch (Exception e)
        {
            error = "抓帧初始化抛了 " + e.GetType().Name + " · " + e.Message;
            return false;
        }
    }

    /// <summary>
    /// 装载前先把 GL 上下文与 mpv render context 建起来。
    /// `vo=libmpv` 时没有 render context 的第一次 `loadfile` 会直接以错误结束
    /// （日志 `end-file reason=Error`，之后整条会话都不出帧）——所以必须先建、后开。
    /// </summary>
    public bool EnsureSession(MpvClient client, int width, int height, out string error)
    {
        // Monitor 可重入：外面这把闸只是把「建上下文 → 建 render context」这一段也护住
        lock (MpvAnglePresenter.DeviceGate)
        {
            return EnsureSessionCore(client, width, height, out error);
        }
    }

    private bool EnsureSessionCore(MpvClient client, int width, int height, out string error)
    {
        if (!TryPrepare(width, height, out error))
        {
            return false;
        }

        if (!MakeCurrent())
        {
            error = "抓帧上下文 makeCurrent 失败";
            return false;
        }

        try
        {
            EnsureRender(client);
            return true;
        }
        catch (Exception e)
        {
            error = "建 render context 失败 " + e.GetType().Name + " · " + e.Message;
            return false;
        }
    }

    /// <summary>这套尺寸的离屏目标已经在位（给调用方判断 TryPrepare 的失败要不要当真）。</summary>
    public bool IsPrepared(int width, int height) => _target is not null && _width == width && _height == height;

    /// <summary>
    /// 有新帧就画进离屏纹理。<paramref name="hadUpdate"/> 为 false 表示这次没有新帧可画，
    /// 调用方可以按需 <see cref="Redraw"/>（暂停的候选常常只送一帧，之后不再通知）。
    /// </summary>
    public bool TryDraw(MpvClient client, out bool hadUpdate)
    {
        lock (MpvAnglePresenter.DeviceGate)
        {
            return TryDrawCore(client, out hadUpdate);
        }
    }

    private bool TryDrawCore(MpvClient client, out bool hadUpdate)
    {
        hadUpdate = false;
        if (_target is null || _device is null || !MakeCurrent())
        {
            return false;
        }

        EnsureRender(client);
        hadUpdate = (_render!.Update() & 1) != 0;
        if (!hadUpdate)
        {
            return false;
        }

        _render.RenderOpenGl((int)_fbo, _width, _height, false);
        return true;
    }

    /// <summary>没有新帧也把渲染上下文里保留的那一帧重画一次（读回前用）。</summary>
    public void Redraw(MpvClient client)
    {
        if (_target is null || _device is null || !MakeCurrent())
        {
            return;
        }

        EnsureRender(client);
        _render!.RenderOpenGl((int)_fbo, _width, _height, false);
    }

    private bool MakeCurrent() => eglMakeCurrent(_display, _surface, _surface, _context) != 0;

    private void EnsureRender(MpvClient client)
    {
        if (_render is not null && ReferenceEquals(_renderClient, client))
        {
            return;
        }

        _render?.Dispose();
        _render = MpvRenderContext.CreateOpenGl(client, _getProcAddrPtr, IntPtr.Zero);
        _renderClient = client;
    }

    /// <summary>把离屏纹理拷到 staging 再读回 CPU。返回 BGRA、自上而下。</summary>
    public byte[]? ReadBack()
    {
        lock (MpvAnglePresenter.DeviceGate)
        {
            return ReadBackCore();
        }
    }

    private byte[]? ReadBackCore()
    {
        if (_target is null || _device is null || _context11 is null)
        {
            return null;
        }

        var desc = _target.Description;
        desc.BindFlags = BindFlags.None;
        desc.Usage = ResourceUsage.Staging;
        desc.CPUAccessFlags = CpuAccessFlags.Read;
        desc.MiscFlags = ResourceOptionFlags.None;

        using ID3D11Texture2D staging = _device.CreateTexture2D(desc);
        _context11.CopyResource(staging, _target);
        MappedSubresource map = _context11.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int row = _width * 4;
            int rowPitch = (int)map.RowPitch;   // Vortice 这边是 long，Marshal/IntPtr 要 int
            var pixels = new byte[row * _height];
            if (rowPitch == row)
            {
                Marshal.Copy(map.DataPointer, pixels, 0, pixels.Length);
            }
            else
            {
                for (int y = 0; y < _height; y++)
                {
                    Marshal.Copy(IntPtr.Add(map.DataPointer, y * rowPitch), pixels, y * row, row);
                }
            }

            return pixels;
        }
        finally
        {
            _context11.Unmap(staging, 0);
        }
    }

    /// <summary>只是「当前这张不指着了」——目标本身留在 <see cref="_targets"/> 里复用。</summary>
    private void ReleaseTarget()
    {
        _target = null;
        _image = IntPtr.Zero;
        _fbo = 0;
        _glTexture = 0;
        _width = 0;
        _height = 0;
    }

    public void Dispose()
    {
        lock (MpvAnglePresenter.DeviceGate)
        {
            DisposeCore();
        }
    }

    private void DisposeCore()
    {
        if (_render is not null)
        {
            // mpv_render_context_free 也必须在该 context current 的线程上。
            if (_display != IntPtr.Zero)
            {
                eglMakeCurrent(_display, _surface, _surface, _context);
            }

            _render.Dispose();
            _render = null;
            _renderClient = null;
        }

        // 缓存的每一张都要真删掉（ReleaseTarget 只解引用，删除集中在这里做）
        if (_targets.Count > 0 && _display != IntPtr.Zero && eglMakeCurrent(_display, _surface, _surface, _context) != 0)
        {
            foreach ((ID3D11Texture2D target, IntPtr image, uint fbo, uint glTexture) in _targets.Values)
            {
                glBindFramebuffer(GL_FRAMEBUFFER, 0);
                glDeleteFramebuffers(1, [fbo]);
                glBindTexture(GL_TEXTURE_2D, 0);
                glDeleteTextures(1, [glTexture]);
                if (image != IntPtr.Zero)
                {
                    eglDestroyImageKHR(_display, image);
                }

                target.Dispose();
            }
        }
        else
        {
            foreach ((ID3D11Texture2D target, IntPtr image, uint fbo, uint glTexture) in _targets.Values)
            {
                _ = fbo;
                _ = glTexture;
                if (image != IntPtr.Zero && _display != IntPtr.Zero)
                {
                    eglDestroyImageKHR(_display, image);
                }

                target.Dispose();
            }
        }

        _targets.Clear();
        ReleaseTarget();
        _context11 = null;
        _device?.Dispose();
        _device = null;

        if (_display != IntPtr.Zero)
        {
            if (_context != IntPtr.Zero && eglGetCurrentContext() == _context)
            {
                eglMakeCurrent(_display, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            }

            if (_surface != IntPtr.Zero)
            {
                eglDestroySurface(_display, _surface);
                _surface = IntPtr.Zero;
            }

            if (_context != IntPtr.Zero)
            {
                eglDestroyContext(_display, _context);
                _context = IntPtr.Zero;
            }

            MpvAnglePresenter.ReleaseDisplay();
            _display = IntPtr.Zero;
        }
    }
}
#endif
