using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace WinDouYin.Controls.MfSoft;

/// <summary>YUV 转换矩阵。MF 的 <c>MF_MT_YUV_MATRIX</c> 只认 601/709，其余落到 709。</summary>
internal enum YuvMatrix
{
    Bt601 = 2,   // MFVideoTransferMatrix_BT601
    Bt709 = 1,   // MFVideoTransferMatrix_BT709
}

/// <summary>
/// NV12 → BGRA 的定点转换（BT.601/709 × limited/full 四套系数）。
///
/// 为什么不直接让 XVP 出 RGB32：那条输出队列在 1080p 上要多吃 110MB 常驻
/// （探针实测 RGB32 291MB / NV12 180MB）。把 NV12 留在手里自己转，
/// 代价是每帧一次 SIMD 转换（Release 实测 1080p 约 1.7ms，占 33ms 帧预算 5%）。
///
/// 实现口径：**全程 16 位**，与 libyuv 同构，系数放大 64 倍（&lt;&lt;6）：
///   R = 74*(Y-16) + 102*(V-128)   … 等
/// 中间用 AddSaturate 饱和相加。饱和点 32767 远大于 255*64=16320，
/// 所以「该夹到 255 的值」在 16 位阶段已经饱和，最后 packuswb 再夹一次，结果正确。
/// 若用 int32 再窄化，就得处理 pack 的 lane 交错，代码更长还更容易错。
///
/// 无 SSSE3 时走标量，同一套系数。Release 与 Debug 差异极大（1.7ms vs 12.6ms），
/// 别用 Debug 的数字做性能判断。
/// </summary>
internal static unsafe class Nv12Converter
{
    private struct Coef
    {
        public int Cy, Crv, Cgu, Cgv, Cbu, BiasY;
        public Vector128<short> CyV, CrvV, CguV, CgvV, CbuV, BiasYV, BiasUvV;

        public static Coef Create(YuvMatrix matrix, bool fullRange)
        {
            // limited：Y 从 16 起、系数 1.164；full：Y 从 0 起、系数 1.0
            int cy, crv, cgu, cgv, cbu;
            if (matrix == YuvMatrix.Bt601)
            {
                (cy, crv, cgu, cgv, cbu) = fullRange
                    ? (64, 90, -22, -46, 113)
                    : (74, 102, -25, -52, 129);
            }
            else
            {
                (cy, crv, cgu, cgv, cbu) = fullRange
                    ? (64, 101, -12, -30, 119)
                    : (74, 115, -14, -34, 135);
            }

            int biasY = fullRange ? 0 : 16;
            return new Coef
            {
                Cy = cy, Crv = crv, Cgu = cgu, Cgv = cgv, Cbu = cbu, BiasY = biasY,
                CyV = Vector128.Create((short)cy),
                CrvV = Vector128.Create((short)crv),
                CguV = Vector128.Create((short)cgu),
                CgvV = Vector128.Create((short)cgv),
                CbuV = Vector128.Create((short)cbu),
                BiasYV = Vector128.Create((short)biasY),
                BiasUvV = Vector128.Create((short)128),
            };
        }
    }

    // 从 16 字节 UV 里挑出 U / V 并各复制一次（NV12 一个 UV 对覆盖 2×2 像素）
    private static readonly Vector128<byte> MaskU = Vector128.Create(
        (byte)0, 0, 2, 2, 4, 4, 6, 6, 8, 8, 10, 10, 12, 12, 14, 14);

    private static readonly Vector128<byte> MaskV = Vector128.Create(
        (byte)1, 1, 3, 3, 5, 5, 7, 7, 9, 9, 11, 11, 13, 13, 15, 15);

    private static readonly Vector128<byte> Opaque = Vector128.Create((byte)0xFF);

    /// <summary>
    /// UV 平面相对 buffer 起点的字节偏移。
    ///
    /// 坑：MF 的 NV12 缓冲**不是紧凑布局**。Y 平面按 16 行对齐，UV 从对齐后的那一行开始：
    /// 1080p 实测 Y 占 1088 行（1080–1087 是零填充）、整块缓冲 1632 行；
    /// 640x360 实测 Y 占 368 行、整块缓冲 552 行。两者都是「紧凑 1.5h 行 + 12 行」。
    /// 按「Y 后面紧跟 UV」去读，色度会读进 Y 的零填充区（U=V=0），画面顶部一条纯绿横条。
    ///
    /// 判定只看「对齐后的 Y 起点 + 紧凑 UV 行数」能否装进 buffer。
    /// 不能拿「UV 也按 16 行对齐」去算总行数：360p 的 UV 是 184 行（按 8 对齐）而非 192，
    /// 那样会把真实缓冲误判成紧凑布局、退回 height*stride，正好踩中上面那个坑。
    /// 真装不下（说明这个解码器给的是紧凑缓冲）才退回 height*stride。
    /// </summary>
    public static long UvOffset(int height, int stride, long bufferLength)
    {
        long aligned = (height + 15) & ~15;
        long uvRowsMin = (height + 1) / 2;
        long offset = aligned * stride;
        return offset + uvRowsMin * stride <= bufferLength ? offset : (long)height * stride;
    }

    /// <summary>整帧转换。<paramref name="bufferLength"/> 用来判定 UV 平面是否按 16 行对齐。</summary>
    public static void ToBgra(
        nint buffer, long bufferLength, int srcStride,
        int width, int height,
        nint dst, int dstStride,
        YuvMatrix matrix, bool fullRange)
    {
        // 防越界：NV12 的宽高必须是偶数，UV 行与 Y 行同宽。
        // 调用方（ConfigureNv12）已校验过，这里再挡一道：本函数直接写非托管指针，
        // 少了这道检查，非法尺寸会静默越界读写而不是报错。
        if (width <= 0 || height <= 0 || (width & 1) != 0 || (height & 1) != 0
            || srcStride < width || dstStride < width * 4)
        {
            throw new ArgumentOutOfRangeException(nameof(width),
                $"非法 NV12 尺寸 {width}x{height} srcStride={srcStride} dstStride={dstStride}");
        }

        long uvOffset = UvOffset(height, srcStride, bufferLength);
        long uvNeeded = uvOffset + (long)((height + 1) / 2) * srcStride;
        if (uvNeeded > bufferLength)
        {
            throw new ArgumentOutOfRangeException(nameof(bufferLength),
                $"NV12 缓冲不足：需要 {uvNeeded} 字节，实际 {bufferLength}");
        }

        Coef coef = Coef.Create(matrix, fullRange);
        nint yPlane = buffer;
        nint uvPlane = buffer + (nint)uvOffset;

        for (int row = 0; row < height; row++)
        {
            // UV 平面高度只有 Y 的一半，相邻两行共用同一行色度
            byte* y = (byte*)yPlane + (long)row * srcStride;
            byte* uv = (byte*)uvPlane + (long)(row >> 1) * srcStride;
            byte* d = (byte*)dst + (long)row * dstStride;
            ConvertRow(y, uv, d, width, ref coef);
        }
    }

    private static unsafe void ConvertRow(byte* y, byte* uv, byte* dst, int width, ref Coef coef)
    {
        int x = 0;

        if (Ssse3.IsSupported)
        {
            // 每轮 16 像素：16 个 Y + 8 个 UV 对（16 字节），UV shuffle 成像素粒度后分两批算。
            // x 是 16 的倍数时，UV 的字节偏移正好也是 x（每 2 像素 1 对 = 2 字节）。
            for (; x + 16 <= width; x += 16)
            {
                Vector128<byte> yb = Sse2.LoadVector128(y + x);
                Vector128<byte> uvb = Sse2.LoadVector128(uv + x);
                Vector128<byte> ub = Ssse3.Shuffle(uvb, MaskU).AsByte();
                Vector128<byte> vb = Ssse3.Shuffle(uvb, MaskV).AsByte();

                Store8(dst + (long)x * 4, yb, ub, vb, ref coef);
                Store8(dst + (long)x * 4 + 32,
                    Sse2.ShiftRightLogical128BitLane(yb, 8),
                    Sse2.ShiftRightLogical128BitLane(ub, 8),
                    Sse2.ShiftRightLogical128BitLane(vb, 8),
                    ref coef);
            }
        }

        // 尾巴（宽度不是 16 的倍数）与没有 SSSE3 的机器
        for (; x < width; x++)
        {
            int uvIndex = (x >> 1) * 2;   // UV 交错存放：偶数位 U、奇数位 V
            int yy = y[x] - coef.BiasY;
            int uu = uv[uvIndex] - 128;
            int vv = uv[uvIndex + 1] - 128;
            byte* d = dst + (long)x * 4;
            d[0] = Clamp((coef.Cbu * uu + coef.Cy * yy) >> 6);
            d[1] = Clamp((coef.Cgu * uu + coef.Cgv * vv + coef.Cy * yy) >> 6);
            d[2] = Clamp((coef.Crv * vv + coef.Cy * yy) >> 6);
            d[3] = 0xFF;
        }
    }

    /// <summary>算 8 个像素并写 32 字节 BGRA。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Store8(byte* dst, Vector128<byte> yb, Vector128<byte> ub, Vector128<byte> vb, ref Coef c)
    {
        // punpcklbw 把 8 个字节扩成 8 个 16 位
        Vector128<byte> zero = Vector128<byte>.Zero;
        Vector128<short> y = Sse2.UnpackLow(yb, zero).AsInt16() - c.BiasYV;
        Vector128<short> u = Sse2.UnpackLow(ub, zero).AsInt16() - c.BiasUvV;
        Vector128<short> v = Sse2.UnpackLow(vb, zero).AsInt16() - c.BiasUvV;

        Vector128<short> yc = Sse2.MultiplyLow(y, c.CyV);
        Vector128<short> r = Sse2.ShiftRightArithmetic(
            Sse2.AddSaturate(yc, Sse2.MultiplyLow(v, c.CrvV)), 6);
        Vector128<short> g = Sse2.ShiftRightArithmetic(
            Sse2.AddSaturate(Sse2.AddSaturate(yc, Sse2.MultiplyLow(u, c.CguV)), Sse2.MultiplyLow(v, c.CgvV)), 6);
        Vector128<short> b = Sse2.ShiftRightArithmetic(
            Sse2.AddSaturate(yc, Sse2.MultiplyLow(u, c.CbuV)), 6);

        // short → byte 无符号饱和（负值夹 0、超 255 夹 255），前 8 字节就是 8 个像素
        Vector128<byte> r8 = Sse2.PackUnsignedSaturate(r, r);
        Vector128<byte> g8 = Sse2.PackUnsignedSaturate(g, g);
        Vector128<byte> b8 = Sse2.PackUnsignedSaturate(b, b);

        // bg = B0 G0 B1 G1 …；ra = R0 A0 R1 A1 …；再按 16 位交错 → B0 G0 R0 A0 ×4
        Vector128<byte> bg = Sse2.UnpackLow(b8, g8);
        Vector128<byte> ra = Sse2.UnpackLow(r8, Opaque);
        Sse2.Store(dst, Sse2.UnpackLow(bg.AsUInt16(), ra.AsUInt16()).AsByte());
        Sse2.Store(dst + 16, Sse2.UnpackHigh(bg.AsUInt16(), ra.AsUInt16()).AsByte());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Clamp(int value) => (byte)(value < 0 ? 0 : value > 255 ? 255 : value);
}
