#if HAS_UNO
using System;
using Microsoft.UI.Xaml.Controls;

namespace WinDouYin.Controls;

/// <summary>
/// Uno 档没有 D3D11/交换链，这一档整体不编；留一枚同形状的空壳，
/// 让共享的 StagePlayer 在两个 target 下都能过类型检查（Uno 用自己那份舞台替身）。
/// </summary>
public sealed class Vlc4Presenter : Grid
{
    public event Action<uint, uint>? SurfaceSizeChanged;

    public void EnsureDevice() => _ = SurfaceSizeChanged;

    public void ApplySize()
    {
    }

    public void Reset()
    {
    }
}
#else
using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace WinDouYin.Controls;

/// <summary>
/// VLC 4 的 GPU 出画口：SwapChainPanel + 自建 D3D11 设备与交换链。
///
/// 与 <see cref="VlcFramePresenter"/> 的区别只有一个字——**零拷贝**。那条是 VLC 解到系统内存、
/// 我们再灌进 WriteableBitmap（1080p 一帧 BGRA 8MB，每帧一次 CPU 拷贝）；这条是 VLC 直接往
/// 我们分配的 ID3D11RenderTargetView 里画，swap 时一次 GPU CopyResource 到后缓冲就上屏。
///
/// 表面全归我们：纹理按尺寸复用（同尺寸换一百条也只有一张），所以不存在 MF 那条路上
/// 「每换一条留一套输出面」的累积——那正是 §94/§95 量出来的 200MB。
///
/// 设备建在这里而不是 Vlc4Playback 里：VLC 的 setup 回调要的就是这枚设备的 immediate context，
/// 而交换链必须和 VLC 画的那张纹理同设备同适配器，放一起才不会出现「两张卡」。
/// </summary>
public sealed partial class Vlc4Presenter : Grid
{
    private readonly SwapChainPanel _panel = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
        IsHitTestVisible = false,
    };

    // D3D11 设备按进程共享：两枚常驻舞台各建一台，会白占一份驱动侧的上下文与堆分配。
    // VLC 的 setup 回调只要求「同设备同适配器」，交换链各自持有即可。
    private static readonly object DeviceGate = new();
    private static ID3D11Device? SharedDevice;
    private static ID3D11DeviceContext? SharedContext;

    private readonly object _gate = new();
    private IDXGISwapChain1? _swapChain;
    private uint _bufferWidth;
    private uint _bufferHeight;
    private uint _lastWidth;      // Reset 前记住尺寸：拆台期间控件折叠也能按原尺寸重建
    private uint _lastHeight;
    private bool _attachedToPanel;

    // ── 直画模式 ────────────────────────────────────────────────
    // VLC 直接往交换链后缓冲渲染：省掉一张中间纹理（1080p BGRA8 ≈8MB，按显示尺寸也有 2~3MB），
    // 也省掉每帧一次全屏 CopyResource。后缓冲归 DXGI 所有，D3D11 翻转模型下 GetBuffer(0)
    // 始终是同一个对象，所以按尺寸缓存一次即可，尺寸变了才重建。
    private static readonly bool DirectModeEnabled = !string.Equals(
        Environment.GetEnvironmentVariable("WDY_VLC4_DIRECT"), "0", StringComparison.Ordinal);

    private ID3D11Texture2D? _backBuffer;
    private ID3D11RenderTargetView? _backRtv;
    private int _presentCount;

    // 探针：无人值守时用它证明「后缓冲里真有画面、而且画面在换」——在第 30、150 帧
    // 各抽一小块拷到 STAGING 纹理读回来，报平均亮度与方差。两次差异够大就说明不是冻帧。
    // 0 表示关（WDY_VLC4_PROBE=1 打开）。
    private static readonly bool ProbeEnabled = Environment.GetEnvironmentVariable("WDY_VLC4_PROBE") == "1";
    private static readonly int[] ProbeFrames = [30, 150];
    private int _probeIndex;

    public Vlc4Presenter()
    {
        Children.Add(_panel);
        Visibility = Visibility.Collapsed;
        SizeChanged += (_, _) => ApplySize();
    }

    /// <summary>报给 VLC 的尺寸（像素）。VLC 只在 window_cb 里拿到这个入口，不上报它就不建 vout。</summary>
    public event Action<uint, uint>? SurfaceSizeChanged;

    public ID3D11DeviceContext? Context
    {
        get
        {
            EnsureDevice();
            return SharedContext;
        }
    }

    public bool Ready => SharedDevice is not null && _swapChain is not null;

    /// <summary>是否走「VLC 直画后缓冲」这条路（环境变量 WDY_VLC4_DIRECT=0 可退回拷贝模式做对照）。</summary>
    public static bool DirectMode => DirectModeEnabled;

    /// <summary>当前的像素口径尺寸；VLC 要按它建渲染目标。</summary>
    public (uint Width, uint Height) PixelSize
    {
        get
        {
            lock (_gate)
            {
                return (_bufferWidth, _bufferHeight);
            }
        }
    }

    /// <summary>
    /// 建（或复用）D3D11 设备。VLC 硬解要求 VideoSupport；画到 XAML 这条链要求 BgraSupport。
    /// </summary>
    public bool EnsureDevice()
    {
        lock (DeviceGate)
        {
            if (SharedDevice is not null)
            {
                return true;
            }

            try
            {
                SharedDevice = D3D11.D3D11CreateDevice(
                    DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                    FeatureLevel.Level_11_1,
                    FeatureLevel.Level_11_0);
                SharedContext = SharedDevice.ImmediateContext;

                using ID3D11Multithread mt = SharedDevice.QueryInterface<ID3D11Multithread>();
                mt.SetMultithreadProtected(true);
                MfLog.Write("vlc4: D3D11 设备已建（Bgra|Video）");
                return true;
            }
            catch (Exception e)
            {
                MfLog.Write("vlc4: 建 D3D11 设备失败 " + e.GetType().Name + " · " + e.Message);
                SharedDevice = null;
                return false;
            }
        }
    }

    /// <summary>
    /// 按元素当前尺寸重建交换链。尺寸没变就什么都不做——换台时元素尺寸不变，这里一次都不会跑。
    /// </summary>
    public void ApplySize()
    {
        double scale = XamlRoot?.RasterizationScale ?? 1.0;
        double w = ActualWidth * scale;
        double h = ActualHeight * scale;
        if (w < 2 || h < 2)
        {
            // 拆台期间控件可能被折叠（ActualWidth=0）：用 Reset 前记住的像素尺寸重建，
            // 别让 VLC 拿到 720x1280 的兜底，那会和交换链对不上、Present 一直丢帧。
            if (_lastWidth < 2 || _lastHeight < 2)
            {
                return;
            }

            w = _lastWidth;
            h = _lastHeight;
        }

        uint pw = (uint)Math.Round(w);
        uint ph = (uint)Math.Round(h);
        bool sizeChanged;

        lock (_gate)
        {
            if (!EnsureDeviceLocked())
            {
                return;
            }

            try
            {
                uint oldW = _bufferWidth;
                uint oldH = _bufferHeight;
                bool had = _swapChain is not null;
                if (!EnsureSwapChainLocked(pw, ph))
                {
                    return;
                }

                sizeChanged = !had || oldW != _bufferWidth || oldH != _bufferHeight;
            }
            catch (Exception e)
            {
                MfLog.Write("vlc4: 交换链出错 " + e.GetType().Name + " · " + e.Message);
                return;
            }
        }

        if (sizeChanged)
        {
            MfLog.Write($"vlc4: 交换链 {pw}x{ph}（缩放 {scale:F2}）");
            SurfaceSizeChanged?.Invoke(pw, ph);
        }
    }

    /// <summary>
    /// 持 _gate 时调：把交换链对到 (width, height)，必要时新建或 ResizeBuffers。
    /// 直画模式下必须先松掉后缓冲的 RTV 才有资格 Resize（DXGI 要求所有引用都还回去）。
    /// </summary>
    private bool EnsureSwapChainLocked(uint width, uint height)
    {
        if (width < 2 || height < 2)
        {
            return false;
        }

        if (_swapChain is null)
        {
            _swapChain = CreateSwapChain(width, height);
            _bufferWidth = width;
            _bufferHeight = height;
            AttachToPanel();
            return true;
        }

        if (width == _bufferWidth && height == _bufferHeight)
        {
            return true;
        }

        // ResizeBuffers 期间 VLC 的 swap 线程可能正好在 Present，全程持锁；后缓冲引用（我们这份、
        // 以及 RTV 里的那份）必须先还，否则 DXGI 直接 E_INVALIDARG。
        ReleaseBackBufferLocked();
        SharedContext!.Flush();
        _swapChain.ResizeBuffers(2, width, height, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
        _bufferWidth = width;
        _bufferHeight = height;
        MfLog.Write($"vlc4: 交换链改尺寸 {width}x{height}");
        return true;
    }

    /// <summary>
    /// 直画：把交换链后缓冲的 RTV 交给 VLC，让它往里画。返回 false 表示这条路走不了，
    /// 调用方应退回「自建纹理 + CopyResource」。
    /// </summary>
    public bool TryAcquireDirectTarget(uint width, uint height, out ID3D11RenderTargetView? rtv)
    {
        rtv = null;
        if (!DirectModeEnabled)
        {
            return false;
        }

        lock (_gate)
        {
            if (!EnsureDeviceLocked())
            {
                return false;
            }

            try
            {
                // 交换链只在 UI 线程建（ApplySize/Open 那条链）：这条回调跑在 VLC 的 vout 线程上，
                // 跨线程调 ISwapChainPanelNative::SetSwapChain 是碰 XAML 对象的公寓亲和性。
                // 没建好就退回拷贝模式，别在这里现场造一个。
                if (_swapChain is null)
                {
                    return false;
                }

                if (!EnsureSwapChainLocked(width, height))
                {
                    return false;
                }

                if (_backRtv is null)
                {
                    _backBuffer = _swapChain!.GetBuffer<ID3D11Texture2D>(0);
                    _backRtv = SharedDevice!.CreateRenderTargetView(_backBuffer);
                    MfLog.Write($"vlc4: 直画目标 = 交换链后缓冲 {width}x{height}");
                }

                rtv = _backRtv;
                return true;
            }
            catch (Exception e)
            {
                MfLog.Write("vlc4: 取后缓冲失败 " + e.GetType().Name + " · " + e.Message);
                ReleaseBackBufferLocked();
                return false;
            }
        }
    }

    /// <summary>直画模式下的一帧提交：VLC 已经画完后缓冲，这里只 Present。</summary>
    public void PresentDirect()
    {
        lock (_gate)
        {
            if (_swapChain is null)
            {
                return;
            }

            try
            {
                int n = ++_presentCount;
                ProbeTick(n);

                // 后缓冲还挂在 OM 上就 Present，D3D11 会退化成「拷贝式提交」而不是翻页。
                // VLC 每帧自己绑目标（select_plane → OM），所以这里解开是安全的。
                unsafe
                {
                    // NumViews=0 时这三枚就是「解绑」，ppRenderTargetViews 传 null 是 D3D11 允许的用法（签名标成非空，补 !）
                    SharedContext!.OMSetRenderTargets(0, null!, null!);
                }

                _swapChain.Present(1, PresentFlags.None);
            }
            catch (Exception e)
            {
                MfLog.Write("vlc4: PresentDirect 抛了 " + e.GetType().Name + " · " + e.Message);
            }
        }
    }

    /// <summary>按帧表抽帧：直画模式从后缓冲读，拷贝模式从刚画好的目标纹理读。</summary>
    private void ProbeTick(int frame, ID3D11Texture2D? copySource = null)
    {
        if (!ProbeEnabled || _probeIndex >= ProbeFrames.Length || frame != ProbeFrames[_probeIndex])
        {
            return;
        }

        _probeIndex++;
        if (copySource is not null)
        {
            ProbeTextureLocked(copySource, $"目标纹理(第{frame}帧)");
        }
        else
        {
            ProbeBackBufferLocked(frame);
        }
    }

    /// <summary>把后缓冲中心一块拷到 STAGING 读回来，报平均亮度/方差——无人值守时用它证明真有画面。</summary>
    private void ProbeBackBufferLocked(int frame)
    {
        if (_backBuffer is not null)
        {
            ProbeTextureLocked(_backBuffer, $"后缓冲(第{frame}帧)");
        }
    }

    private void ProbeTextureLocked(ID3D11Texture2D source, string tag)
    {
        try
        {
            if (SharedDevice is null)
            {
                return;
            }

            uint w = source.Description.Width;
            uint h = source.Description.Height;
            uint bw = Math.Min(160u, w);
            uint bh = Math.Min(160u, h);
            uint bx = (w - bw) / 2 / 4 * 4;
            uint by = (h - bh) / 2 / 4 * 4;

            using ID3D11Texture2D staging = SharedDevice.CreateTexture2D(new Texture2DDescription
            {
                Width = bw,
                Height = bh,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None,
            });

            SharedContext!.CopySubresourceRegion(staging, 0, 0, 0, 0, source, 0,
                new Box((int)bx, (int)by, 0, (int)(bx + bw), (int)(by + bh), 1));
            SharedContext.Flush();

            SharedContext.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out MappedSubresource map);
            try
            {
                double sum = 0;
                double sumSq = 0;
                int count = 0;
                for (uint y = 0; y < bh; y += 8)
                {
                    IntPtr row = map.DataPointer + (int)(y * (uint)map.RowPitch);
                    for (uint x = 0; x < bw; x += 8)
                    {
                        int b = Marshal.ReadByte(row, (int)(x * 4));
                        int g = Marshal.ReadByte(row, (int)(x * 4) + 1);
                        int r = Marshal.ReadByte(row, (int)(x * 4) + 2);
                        double lum = 0.114 * b + 0.587 * g + 0.299 * r;
                        sum += lum;
                        sumSq += lum * lum;
                        count++;
                    }
                }

                double mean = count > 0 ? sum / count : 0;
                double variance = count > 0 ? Math.Max(0, sumSq / count - mean * mean) : 0;
                MfLog.Write($"vlc4: {tag}探针 亮度 {mean:F1} · 方差 {variance:F0} · {bw}x{bh}@({bx},{by})");
            }
            finally
            {
                SharedContext.Unmap(staging, 0);
            }
        }
        catch (Exception e)
        {
            MfLog.Write("vlc4: 后缓冲探针失败 " + e.GetType().Name + " · " + e.Message);
        }
    }

    /// <summary>持 _gate 时调：还掉后缓冲与 RTV（ResizeBuffers 与拆台都要先走这一步）。</summary>
    private void ReleaseBackBufferLocked()
    {
        _backRtv?.Dispose();
        _backRtv = null;
        _backBuffer?.Dispose();
        _backBuffer = null;
    }

    /// <summary>把 VLC 画好的纹理搬到后缓冲并提交。由 swap 回调（VLC 的 vout 线程）调。</summary>
    public void Present(ID3D11Texture2D source)
    {
        lock (_gate)
        {
            if (_swapChain is null || SharedContext is null)
            {
                return;
            }

            try
            {
                using ID3D11Texture2D back = _swapChain.GetBuffer<ID3D11Texture2D>(0);
                if (back.Description.Width != source.Description.Width
                    || back.Description.Height != source.Description.Height)
                {
                    return;   // 尺寸刚变、VLC 还没按新尺寸重建纹理，这一帧丢掉
                }

                SharedContext.CopyResource(back, source);
                int n = ++_presentCount;
                ProbeTick(n, source);

                _swapChain.Present(1, PresentFlags.None);
            }
            catch (Exception e)
            {
                MfLog.Write("vlc4: Present 抛了 " + e.GetType().Name + " · " + e.Message);
            }
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _lastWidth = _bufferWidth;
            _lastHeight = _bufferHeight;
            ReleaseBackBufferLocked();
            try
            {
                _swapChain?.Dispose();
            }
            catch
            {
                // 设备已丢时 Dispose 会抛，收尸路径不关心
            }

            _swapChain = null;
            _bufferWidth = 0;
            _bufferHeight = 0;
            _attachedToPanel = false;
            _presentCount = 0;
        }
    }

    /// <summary>持 _gate 时调：设备自身的并发由静态 DeviceGate 管，这里只转发。</summary>
    private bool EnsureDeviceLocked() => EnsureDevice();

    private IDXGISwapChain1 CreateSwapChain(uint width, uint height)
    {
        using IDXGIDevice dxgiDevice = SharedDevice!.QueryInterface<IDXGIDevice>();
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

        return factory.CreateSwapChainForComposition(SharedDevice, desc);
    }

    /// <summary>
    /// 把交换链挂到 XAML 的 SwapChainPanel 上。WinUI 3 的 <c>ISwapChainPanelNative</c>
    /// 与 UWP 同名同 GUID，只是头文件换了；两枚 GUID 都试一遍，先成功的那枚记日志。
    /// </summary>
    private void AttachToPanel()
    {
        if (_attachedToPanel || _swapChain is null)
        {
            return;
        }

        IntPtr panelUnknown = IntPtr.Zero;
        try
        {
            // CsWinRT 的对象不是传统 RCW：优先用投影层的 MarshalInspectable 拿 IUnknown，
            // 老 API 那枚作为兜底（两者取到的是同一个指针，不必都成功）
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
                MfLog.Write("vlc4: 拿不到 SwapChainPanel 的 IUnknown");
                return;
            }

            // 63AAD0B8-… 是 UWP/WinUI3 的 ISwapChainPanelNative；F92F19D2-… 是更早的预览版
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
                    IntPtr setSwapChain = Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size);   // QI/AddRef/Release 之后
                    var fn = Marshal.GetDelegateForFunctionPointer<SetSwapChainFn>(setSwapChain);
                    int rc = fn(native, _swapChain.NativePointer);
                    if (rc < 0)
                    {
                        MfLog.Write($"vlc4: SetSwapChain 返回 0x{rc:X8}（{text[..8]}）");
                        continue;
                    }

                    _attachedToPanel = true;
                    MfLog.Write($"vlc4: 交换链已挂上 SwapChainPanel（{text[..8]}）");
                    return;
                }
                finally
                {
                    Marshal.Release(native);
                }
            }

            MfLog.Write("vlc4: ISwapChainPanelNative 查询失败，画面不会上屏");
        }
        catch (Exception e)
        {
            MfLog.Write("vlc4: 挂交换链抛了 " + e.GetType().Name + " · " + e.Message);
        }
        finally
        {
            if (panelUnknown != IntPtr.Zero)
            {
                Marshal.Release(panelUnknown);
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetSwapChainFn(IntPtr self, IntPtr swapChain);
}
#endif
