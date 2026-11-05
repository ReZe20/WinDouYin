using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace WinDouYin.Controls;

/// <summary>
/// libVLC 软解帧的 XAML 出口。vmem 给的是 RV32（小端 BGRA）系统内存帧，
/// 直接灌进 <see cref="WriteableBitmap"/> 再 Invalidate 即可，不需要 Win2D 的
/// IDirect3DSurface 中转——那层是 §36 给 MediaPlayer frame server 准备的，换内核后用不上了。
///
/// 主舞台和小窗各挂一枚，但同一个 VlcPlayback 任一时刻只往一枚上画（换手只换 sink，不重开流）。
/// </summary>
/// <remarks>投影类派生控件必须 partial：CsWinRT 的裁剪/AOT 生成器要往里写接口实现（CsWinRT1028）。</remarks>
public sealed partial class VlcFramePresenter : Grid
{
    private readonly Image _image = new()
    {
        Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
        IsHitTestVisible = false,
    };

    private WriteableBitmap? _bitmap;
    private int _width;
    private int _height;

    public VlcFramePresenter()
    {
        Children.Add(_image);
        Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 帧的缩放口径：舞台整幅不裁（Uniform），卡片封面要铺满不露边（UniformToFill）。
    /// 位图本身按视频真实尺寸建，缩放交给 XAML。
    /// </summary>
    public Stretch Stretch
    {
        get => _image.Stretch;
        set => _image.Stretch = value;
    }

    /// <summary>vmem 报出视频尺寸时调（已在 UI 线程）。尺寸没变就不重建位图。</summary>
    public void SetFrameSize(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        if (_bitmap is not null && _width == width && _height == height)
        {
            // Close()/换手可能把它收起过；尺寸没变也要保证这层是可见的
            Visibility = Visibility.Visible;
            return;
        }

        _width = width;
        _height = height;
        _bitmap = new WriteableBitmap(width, height);
        _image.Source = _bitmap;
        Visibility = Visibility.Visible;
    }

    /// <summary>把一帧 BGRA 写进位图。pixels 是后端固定好的快照，调用期间不会被复用。</summary>
    public void DrawFrame(byte[] pixels, int width, int height)
    {
        WriteableBitmap? bitmap = _bitmap;
        if (bitmap is null || bitmap.PixelWidth != width || bitmap.PixelHeight != height)
        {
            return;
        }

        int length = width * height * 4;
        if (pixels.Length < length)
        {
            return;
        }

        try
        {
            using Stream stream = bitmap.PixelBuffer.AsStream();
            stream.Seek(0, SeekOrigin.Begin);
            stream.Write(pixels, 0, length);
            bitmap.Invalidate();
        }
        catch (Exception ex)
        {
            MfLog.Write("vlc: 帧上屏异常 " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>换手/拆台时收起来：旧位图别挂在 Image 上占显存。</summary>
    public void Clear()
    {
        _image.Source = null;
        _bitmap = null;
        _width = 0;
        _height = 0;
        Visibility = Visibility.Collapsed;
    }
}
