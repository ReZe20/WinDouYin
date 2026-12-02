#if HAS_UNO
using System;

namespace WinDouYin.Controls
{
    /// <summary>Uno/Linux 档没有 D3D11，presenter GPU 裁剪只保留空实现。</summary>
    internal sealed class GpuCropEngine : IDisposable
    {
        public GpuCropEngine(object device, object context) { }
        public bool Enabled => false;
        public void Update(object source, uint width, uint height) { }
        public void Draw(object backBuffer, uint width, uint height) { }
        public void ResetSource() { }
        public void Dispose() { }
    }
}
#else
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace WinDouYin.Controls;

/// <summary>
/// D3D11 GPU black-bar reducer for the ANGLE presenter. The video frame is
/// already in <c>_offscreen</c>; a compute shader reduces the full frame to a
/// 1x1 RGBA32F stats texel, and a small pixel shader applies the crop while
/// copying the frame to the swap-chain back buffer. No video pixels are read
/// back to CPU; only the 16-byte stats texel may be mapped when state changes.
/// </summary>
internal sealed class GpuCropEngine : IDisposable
{
    private const string StatsHlsl = """
        Texture2D<float4> Src : register(t0);
        RWTexture2D<float4> Stats : register(u0);
        [numthreads(1, 1, 1)]
        void CSMain(uint3 tid : SV_DispatchThreadID)
        {
            uint w = 0, h = 0;
            Src.GetDimensions(w, h);
            int top = 0, bottom = 0, left = 0, right = 0;
            for (uint y = 0; y < h; y++) {
                float v = 0.0;
                for (uint i = 0; i < 8; i++) {
                    uint x = (w * i) / 8;
                    float3 c = Src.Load(int3(x, y, 0)).bgr;
                    v += dot(c, float3(0.299, 0.587, 0.114));
                }
                if (v / 8.0 > 0.09) break;
                top++;
            }
            for (int y = int(h) - 1; y >= top; y--) {
                float v = 0.0;
                for (uint i = 0; i < 8; i++) {
                    uint x = (w * i) / 8;
                    float3 c = Src.Load(int3(x, uint(y), 0)).bgr;
                    v += dot(c, float3(0.299, 0.587, 0.114));
                }
                if (v / 8.0 > 0.09) break;
                bottom++;
            }
            for (uint x = 0; x < w; x++) {
                float3 c = Src.Load(int3(x, h / 2, 0)).bgr;
                if (dot(c, float3(0.299, 0.587, 0.114)) > 0.09) break;
                left++;
            }
            for (int x = int(w) - 1; x >= left; x--) {
                float3 c = Src.Load(int3(uint(x), h / 2, 0)).bgr;
                if (dot(c, float3(0.299, 0.587, 0.114)) > 0.09) break;
                right++;
            }
            Stats[uint2(0, 0)] = float4(float(left) / float(w), float(top) / float(h),
                                        float(right) / float(w), float(bottom) / float(h));
        }
        """;

    private const string VsHlsl = """
        struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
        VSOut VSMain(uint id : SV_VertexID)
        {
            VSOut o;
            float2 p = float2((id == 1) ? 3.0 : -1.0, (id == 2) ? 3.0 : -1.0);
            o.pos = float4(p, 0.0, 1.0);
            o.uv = p * float2(0.5, -0.5) + 0.5;
            return o;
        }
        """;

    private const string PsHlsl = """
        cbuffer CropCB : register(b0)
        {
            float4 Crop;
        }
        Texture2D<float4> Src : register(t0);
        SamplerState Samp : register(s0);
        float4 PSMain(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target
        {
            float2 lo = float2(Crop.x, Crop.y);
            float2 hi = float2(1.0 - Crop.z, 1.0 - Crop.w);
            return Src.Sample(Samp, lerp(lo, hi, uv));
        }
        """;

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private ID3D11ComputeShader? _statsShader;
    private ID3D11VertexShader? _vs;
    private ID3D11PixelShader? _ps;
    private ID3D11SamplerState? _sampler;
    private ID3D11Buffer? _cropBuffer;
    private IntPtr _lastBackBufferPtr;
    private ID3D11RenderTargetView? _backBufferRtv;
    private ID3D11Texture2D? _statsTex;
    private ID3D11UnorderedAccessView? _statsUav;
    private ID3D11ShaderResourceView? _statsSrv;
    private ID3D11Texture2D? _staging;
    private ID3D11Texture2D? _source;
    private ID3D11Texture2D? _sourceCopy;
    private ID3D11ShaderResourceView? _sourceSrv;
    private int _sourceWidth;
    private int _sourceHeight;
    private bool _failed;
    private int _samples;
    private Vector4 _candidate;
    private Vector4 _pendingCrop;
    private int _pendingCropCount;
    private Vector4 _crop = Vector4.Zero;
    private long _lastUpdateTick;

    public GpuCropEngine(ID3D11Device device, ID3D11DeviceContext context)
    {
        _device = device;
        _context = context;
        Enabled = Environment.GetEnvironmentVariable("WDY_GPU_PRESENTER_CROP") == "1";
        if (Enabled)
        {
            MfLog.Write("gpu-crop: D3D11 presenter 统计开启");
            TryInit();
        }
    }

    public bool Enabled { get; private set; }

    /// <summary>0,0,0,0 means full frame; normalized left/top/right/bottom otherwise.</summary>
    public Vector4 Crop => _crop;

    public void Update(ID3D11Texture2D source, uint width, uint height)
    {
        if (!Enabled || _failed || width == 0 || height == 0)
        {
            return;
        }

        long now = Environment.TickCount64;
        long intervalMs = _samples < 4 ? 100 : 1000;
        if (_samples > 0 && now - _lastUpdateTick < intervalMs)
        {
            return;
        }
        _lastUpdateTick = now;

        try
        {
            EnsureSource(source);
            _context.CopyResource(_sourceCopy, source);
            _context.CSSetShader(_statsShader);
            _context.CSSetShaderResources(0, 1, new[] { _sourceSrv! });
            _context.CSSetUnorderedAccessViews(0, 1, new[] { _statsUav! }, null!);
            _context.Dispatch(1, 1, 1);
            _context.CopyResource(_staging, _statsTex);
            MappedSubresource map = _context.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            float left, top, right, bottom;
            unsafe
            {
                float* p = (float*)map.DataPointer;
                left = p[0];
                top = p[1];
                right = p[2];
                bottom = p[3];
            }
            _context.Unmap(_staging, 0);
            if (!float.IsFinite(left) || !float.IsFinite(top) ||
                !float.IsFinite(right) || !float.IsFinite(bottom))
            {
                return;
            }

            var next = new Vector4(
                Math.Clamp(left, 0f, 1f),
                Math.Clamp(top, 0f, 1f),
                Math.Clamp(right, 0f, 1f),
                Math.Clamp(bottom, 0f, 1f));

            // 全黑/暗场保护：四边都接近满幅时不要裁成空画面。
            if (next.X + next.Y + next.Z + next.W > 0.9f)
            {
                next = Vector4.Zero;
            }

            // 只要检测出裁剪，内容比例就必须落在常见的 4:3/16:9/2.39 之一。
            // 这样能挡掉暗场、字幕条和画面边缘被误判成黑边的缩放/抖动，避免
            // 每次误检都触发交换链 resize（那才是低帧的主因）。
            if (next.X + next.Y + next.Z + next.W > 0.001f
                && _sourceWidth > 0 && _sourceHeight > 0)
            {
                double contentWidth = _sourceWidth * (1.0 - next.X - next.Z);
                double contentHeight = _sourceHeight * (1.0 - next.Y - next.W);
                if (contentWidth > 0 && contentHeight > 0)
                {
                    double aspect = contentWidth / contentHeight;
                    bool standard = Math.Abs(aspect - 4.0 / 3.0) < 0.03
                        || Math.Abs(aspect - 16.0 / 9.0) < 0.03
                        || Math.Abs(aspect - 2.39) < 0.03;
                    if (!standard)
                    {
                        next = Vector4.Zero;
                    }
                }
            }

            // Keep a short stable window; the GPU reduction is deterministic
            // enough for large bars, while this avoids flashing on a one-frame
            // dark transition.
            if (_samples < 4)
            {
                _candidate = next;
                _samples++;
                if (_samples >= 4)
                {
                    _crop = _candidate;
                    MfLog.Write($"gpu-crop: 首次 → {_crop.X:F3}/{_crop.Y:F3}/{_crop.Z:F3}/{_crop.W:F3}");
                }
                return;
            }

            if (Math.Abs(next.X - _crop.X) > 0.02f ||
                Math.Abs(next.Y - _crop.Y) > 0.02f ||
                Math.Abs(next.Z - _crop.Z) > 0.02f ||
                Math.Abs(next.W - _crop.W) > 0.02f)
            {
                if (_pendingCropCount == 0
                    || Math.Abs(next.X - _pendingCrop.X) > 0.02f
                    || Math.Abs(next.Y - _pendingCrop.Y) > 0.02f
                    || Math.Abs(next.Z - _pendingCrop.Z) > 0.02f
                    || Math.Abs(next.W - _pendingCrop.W) > 0.02f)
                {
                    _pendingCrop = next;
                    _pendingCropCount = 1;
                }
                else
                {
                    _pendingCropCount++;
                }

                // 连续两拍一致才改画布，避免内容边缘的 1% 抖动把画幅反复拉大拉小。
                if (_pendingCropCount >= 2)
                {
                    _crop = _pendingCrop;
                    _pendingCropCount = 0;
                    MfLog.Write($"gpu-crop: 更新 → {_crop.X:F3}/{_crop.Y:F3}/{_crop.Z:F3}/{_crop.W:F3}");
                }
            }
            else
            {
                _pendingCropCount = 0;
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            Enabled = false;
            MfLog.Write("gpu-crop: 更新失败 " + ex.ToString());
        }
    }

    public void Draw(ID3D11Texture2D backBuffer, uint width, uint height)
    {
        if (!Enabled || _sourceSrv is null || _statsSrv is null)
        {
            return;
        }
        IntPtr backBufferPtr = backBuffer.NativePointer;
        if (backBufferPtr != _lastBackBufferPtr || _backBufferRtv is null)
        {
            _backBufferRtv?.Dispose();
            _lastBackBufferPtr = backBufferPtr;
            _backBufferRtv = _device.CreateRenderTargetView(backBuffer);
        }
        _context.OMSetRenderTargets(_backBufferRtv);
        _context.RSSetViewport(0, 0, width, height);
        _context.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleList);
        _context.VSSetShader(_vs);
        _context.PSSetShader(_ps);
        MappedSubresource map = _context.Map(_cropBuffer!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        unsafe
        {
            *(Vector4*)map.DataPointer = _crop;
        }
        _context.Unmap(_cropBuffer!, 0);
        _context.PSSetConstantBuffers(0, 1, new[] { _cropBuffer! });
        _context.PSSetShaderResources(0, 1, new[] { _sourceSrv });
        _context.PSSetSamplers(0, 1, new[] { _sampler! });
        _context.Draw(3, 0);
    }

    /// <summary>渲染目标换了：丢掉旧源视图/副本，下一帧按新纹理重建；保留已稳定 crop。</summary>
    public void ResetSource()
    {
        _sourceSrv?.Dispose();
        _sourceSrv = null;
        _sourceCopy?.Dispose();
        _sourceCopy = null;
        _source = null;
    }

    private void EnsureSource(ID3D11Texture2D source)
    {
        Texture2DDescription desc = source.Description;
        _sourceWidth = (int)desc.Width;
        _sourceHeight = (int)desc.Height;
        var previous = _source;
        if (_sourceCopy is not null && _sourceSrv is not null && previous is not null
            && previous.Description.Width == desc.Width
            && previous.Description.Height == desc.Height
            && previous.Description.Format == desc.Format)
        {
            _source = source;
            return;
        }

        _sourceSrv?.Dispose();
        _sourceCopy?.Dispose();
        _source = source;
        var copyDesc = new Texture2DDescription
        {
            Width = desc.Width,
            Height = desc.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = desc.Format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
        };
        _sourceCopy = _device.CreateTexture2D(copyDesc);
        _sourceSrv = _device.CreateShaderResourceView(_sourceCopy);
        MfLog.Write($"gpu-crop: source copy {desc.Width}x{desc.Height} fmt={desc.Format}");
    }

    private void TryInit()
    {
        try
        {
            byte[] cs = Compile(StatsHlsl, "CSMain", "cs_5_0");
            byte[] vs = Compile(VsHlsl, "VSMain", "vs_5_0");
            byte[] ps = Compile(PsHlsl, "PSMain", "ps_5_0");
            unsafe
            {
                fixed (byte* p = cs)
                    _statsShader = _device.CreateComputeShader(p, (nuint)cs.Length, null);
                fixed (byte* p = vs)
                    _vs = _device.CreateVertexShader(p, (nuint)vs.Length, null);
                fixed (byte* p = ps)
                    _ps = _device.CreatePixelShader(p, (nuint)ps.Length, null);
            }

            _sampler = _device.CreateSamplerState(new SamplerDescription(
                Filter.MinMagMipLinear,
                TextureAddressMode.Clamp,
                TextureAddressMode.Clamp,
                TextureAddressMode.Clamp,
                0f,
                1,
                ComparisonFunction.Never,
                0f,
                float.MaxValue));

            _cropBuffer = _device.CreateBuffer(new BufferDescription(
                16, BindFlags.ConstantBuffer, ResourceUsage.Dynamic,
                CpuAccessFlags.Write, ResourceOptionFlags.None, 0));

            var statsDesc = new Texture2DDescription
            {
                Width = 1,
                Height = 1,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.R32G32B32A32_Float,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource | BindFlags.UnorderedAccess,
            };
            _statsTex = _device.CreateTexture2D(statsDesc);
            _statsUav = _device.CreateUnorderedAccessView(_statsTex);
            _statsSrv = _device.CreateShaderResourceView(_statsTex);

            var stagingDesc = new Texture2DDescription
            {
                Width = 1,
                Height = 1,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.R32G32B32A32_Float,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
            };
            _staging = _device.CreateTexture2D(stagingDesc);
        }
        catch (Exception ex)
        {
            _failed = true;
            Enabled = false;
            MfLog.Write("gpu-crop: 初始化失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private static byte[] Compile(string source, string entry, string target)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(source);
        GCHandle pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        IntPtr code = IntPtr.Zero;
        IntPtr errors = IntPtr.Zero;
        try
        {
            int hr = D3DCompile(pinned.AddrOfPinnedObject(), (UIntPtr)bytes.Length,
                null, IntPtr.Zero, IntPtr.Zero, entry, target, 0, 0, out code, out errors);
            if (hr < 0 || code == IntPtr.Zero)
            {
                throw new InvalidOperationException("D3DCompile failed 0x" + hr.ToString("X8"));
            }
            return ReadBlob(code);
        }
        finally
        {
            pinned.Free();
            if (errors != IntPtr.Zero) Marshal.Release(errors);
            if (code != IntPtr.Zero) Marshal.Release(code);
        }
    }

    private static byte[] ReadBlob(IntPtr blob)
    {
        IntPtr vtable = Marshal.ReadIntPtr(blob);
        var getPtr = Marshal.GetDelegateForFunctionPointer<GetBufferPointer>(
            Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size));
        var getSize = Marshal.GetDelegateForFunctionPointer<GetBufferSize>(
            Marshal.ReadIntPtr(vtable, 4 * IntPtr.Size));
        IntPtr ptr = getPtr(blob);
        int size = checked((int)getSize(blob));
        byte[] data = new byte[size];
        Marshal.Copy(ptr, data, 0, size);
        return data;
    }

    public void Dispose()
    {
        _statsSrv?.Dispose();
        _staging?.Dispose();
        _statsUav?.Dispose();
        _statsTex?.Dispose();
        _sourceSrv?.Dispose();
        _sourceCopy?.Dispose();
        _cropBuffer?.Dispose();
        _backBufferRtv?.Dispose();
        _sampler?.Dispose();
        _ps?.Dispose();
        _vs?.Dispose();
        _statsShader?.Dispose();
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr GetBufferPointer(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate UIntPtr GetBufferSize(IntPtr self);

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(
        IntPtr srcData,
        UIntPtr srcSize,
        string? sourceName,
        IntPtr defines,
        IntPtr include,
        string entryPoint,
        string target,
        uint flags1,
        uint flags2,
        out IntPtr code,
        out IntPtr errorMsgs);
}
#endif
