
using WinDouYin.Memory;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;

#if !HAS_UNO
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Storage.Streams;
#endif

namespace WinDouYin.Controls;

/// <summary>
/// 一张解好的图文图 + 它占的字节。**必须显式 Release**：位图是原生内存，GC 收不走它，
/// 账要是不还，治理器就会一直以为图片区还占着，水位永远偏高。
/// </summary>
internal sealed class DecodedFrame(ImageSource source, int bytes, int width, int height)
{
    private int _live = 1;

    public ImageSource Source { get; } = source;

    /// <summary>BGRA 像素占的字节数（宽 × 高 × 4）。Uno 档算不出来，记 0。</summary>
    public int Bytes { get; } = bytes;

    public int Width { get; } = width;

    public int Height { get; } = height;

    public DecodedFrame(ImageSource source) : this(source, 0, 0, 0)
    {
    }

    /// <summary>
    /// 放掉这一张。重复调用安全（第二次什么都不做）。
    /// <paramref name="closeSource"/> 只在 UI 线程上传 true——SoftwareBitmapSource 有线程亲和，
    /// 后台线程关它会抛 RPC_E_WRONG_THREAD；拿不准就只还账、让 GC 去收那个壳。
    /// </summary>
    public void Release(bool closeSource)
    {
        if (Interlocked.Exchange(ref _live, 0) == 0)
        {
            return;
        }

        if (Bytes > 0)
        {
            MemoryGovernor.Release(MemoryZone.Image, Bytes);
        }

#if !HAS_UNO
        // CsWinRT 把 WinRT 的 IClosable 投影成 IDisposable：SoftwareBitmapSource 走的就是这一条
        if (closeSource && Source is IDisposable disposable)
        {
            try
            {
                disposable.Dispose();
            }
            catch
            {
                /* 已经被别处关过：不用管 */
            }
        }
#endif
    }
}

/// <summary>
/// 图文帖解码：图多为 WebP（RIFF/WEBP），XAML 的 BitmapImage 对裸 WebP 加载不稳（常见空白），
/// 所以走系统 WIC（BitmapDecoder）解成 BGRA8 像素，经 SoftwareBitmapSource 交给 XAML。
/// WIC 的 WebP 解码来自可选组件；没装时会把图模板后缀换成 jpeg 让图床转码再解一次。
///
/// 与老版本的区别只有一条，但是这次内存改造的关键：**一次只解一张，而且按显示宽缩着解**。
/// 老版本把整组 20 多张按原始 1080×1920 解成 BGRA（每张 8MB），一帖就是 190MB 的尖峰。
/// </summary>
internal static class ImagePostDecoder
{
    /// <summary>解码宽度的兜底上限。舞台最宽也就一千出头（含 150% DPI），再大纯属浪费。</summary>
    public const int MaxDecodeWidth = 1600;

    /// <summary>
    /// 取一张图并解码。调用方在 UI 线程上调（SoftwareBitmapSource 要在 UI 线程建）。
    /// 失败返回 null——一张坏图不该拖住整帖。
    /// </summary>
    public static async Task<DecodedFrame?> LoadAsync(string url, int maxWidth)
    {
        if (url.Length == 0)
        {
            return null;
        }

#if HAS_UNO
        // Skia 档没有 WIC：BitmapDecoder 整族是当场抛的桩。Uno 自己的图片管线能吃 http 地址与 WebP，
        // 直接交给框架，解码与缓存都归它——代价是这一档不算图片账（也就没有窗口淘汰）。
        await Task.CompletedTask;
        return new DecodedFrame(new BitmapImage(new Uri(url)));
#else
        int width = Math.Clamp(maxWidth, 320, MaxDecodeWidth);

        byte[]? bytes = await PostImageStore.GetAsync(url);
        if (bytes is not null)
        {
            DecodedFrame? decoded = await TryDecodeAsync(bytes, width);
            if (decoded is not null)
            {
                return decoded;
            }
        }

        // WebP 解码支持是要另装的可选组件，没装时 WIC 会报 COMPONENTNOTFOUND：
        // 换 jpeg 后缀让图床转码再解一次（与 BlurCover 同一条退路）。
        int at = url.LastIndexOf("webp", StringComparison.Ordinal);
        if (at >= 0)
        {
            byte[]? jpeg = await PostImageStore.GetAsync(url[..at] + "jpeg" + url[(at + 4)..]);
            if (jpeg is not null)
            {
                return await TryDecodeAsync(jpeg, width);
            }
        }

        return null;
#endif
    }

#if !HAS_UNO
    private static async Task<DecodedFrame?> TryDecodeAsync(byte[] bytes, int maxWidth)
    {
        try
        {
            // 解码（含缩放）挪到线程池：整组图不再一次解，但单张 1080p 也要几十毫秒，
            // 在 UI 线程上做就是一次肉眼可见的顿。
            (SoftwareBitmap bitmap, int width, int height) = await Task.Run(() => DecodeBitmapAsync(bytes, maxWidth));

            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(bitmap);

            // SetBitmapAsync 之后绝不能 Dispose bitmap：SoftwareBitmapSource 是把这张位图当图源留着，
            // 读到已 Close 的位图会从 Microsoft.UI.Xaml.dll 里抛 RO_E_CLOSED。
            return new DecodedFrame(source, width * height * 4, width, height);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 图文图解码失败 " + ex.GetType().Name + " " + ex.Message);
            return null;
        }
    }

    private static async Task<(SoftwareBitmap Bitmap, int Width, int Height)> DecodeBitmapAsync(byte[] bytes, int maxWidth)
    {
        using var random = new InMemoryRandomAccessStream();
        await random.WriteAsync(bytes.AsBuffer());
        random.Seek(0);

        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(random);
        uint naturalWidth = decoder.PixelWidth;
        uint naturalHeight = decoder.PixelHeight;

        double scale = naturalWidth > (uint)maxWidth ? (double)maxWidth / naturalWidth : 1.0;
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)Math.Max(1, Math.Round(naturalWidth * scale)),
            ScaledHeight = (uint)Math.Max(1, Math.Round(naturalHeight * scale)),
            InterpolationMode = BitmapInterpolationMode.Linear,
        };

        // SoftwareBitmapSource 只收 BGRA8+Premultiplied，让 WIC 解码时直接出这个格式，省一次整图重画
        SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);

        return (bitmap, bitmap.PixelWidth, bitmap.PixelHeight);
    }
#endif
}
