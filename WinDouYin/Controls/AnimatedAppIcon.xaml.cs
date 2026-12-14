using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;

namespace WinDouYin.Controls;

public sealed partial class AnimatedAppIcon : UserControl
{
    private sealed record Palette(WriteableBitmap Still, WriteableBitmap Head, WriteableBitmap Stem, WriteableBitmap Tail);

    [ThreadStatic] private static Task<Palette>? _light;
    [ThreadStatic] private static Task<Palette>? _dark;

    public AnimatedAppIcon()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _ = ApplyThemeAsync();
            Play();
        };
        ActualThemeChanged += (_, _) => _ = ApplyThemeAsync();
        Unloaded += (_, _) => Reveal.Stop();
    }

    public void Play()
    {
        Reveal.Stop();
#if !HAS_UNO
        if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            return;
        }
#endif
        Reveal.Begin();
    }

    private async Task ApplyThemeAsync()
    {
        if (!IsLoaded)
        {
            return;
        }

        ElementTheme theme = ActualTheme;
        try
        {
            Palette palette = await (theme == ElementTheme.Dark
                ? _dark ??= LoadPaletteAsync(true)
                : _light ??= LoadPaletteAsync(false));
            if (!IsLoaded || ActualTheme != theme)
            {
                return;
            }

            Still.Source = palette.Still;
            HeadBrush.ImageSource = palette.Head;
            StemBrush.ImageSource = palette.Stem;
            Tail.Source = palette.Tail;
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"[AnimatedAppIcon] {exception.Message}");
        }
    }

    private static async Task<Palette> LoadPaletteAsync(bool dark)
    {
        var layers = await Task.Run(() => (
            Still: Decode("Square150x150Logo.scale-200.png"), Head: Decode("NoteHead.png"),
            Stem: Decode("NoteStem.png"), Tail: Decode("NoteTail.png")));
        return new Palette(Bitmap(layers.Still), Bitmap(layers.Head), Bitmap(layers.Stem), Bitmap(layers.Tail));

        (SKImageInfo Info, byte[] Pixels) Decode(string file)
        {
            using var codec = SKCodec.Create(Path.Combine(AppContext.BaseDirectory, "Assets", file))
                ?? throw new InvalidDataException(file);
            var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            if (codec.GetPixels(info, out byte[] pixels) != SKCodecResult.Success)
            {
                throw new InvalidDataException(file);
            }

            AdjustInk(pixels, dark);
            return (info, pixels);
        }

        static WriteableBitmap Bitmap((SKImageInfo Info, byte[] Pixels) layer)
        {
            var bitmap = new WriteableBitmap(layer.Info.Width, layer.Info.Height);
            using var stream = bitmap.PixelBuffer.AsStream();
            stream.Write(layer.Pixels);
            return bitmap;
        }
    }

    private static void AdjustInk(Span<byte> bgra, bool dark)
    {
        for (int offset = 0; offset < bgra.Length; offset += 4)
        {
            int alpha = bgra[offset + 3];
            if (alpha == 0) continue;

            ref byte blue = ref bgra[offset];
            ref byte green = ref bgra[offset + 1];
            ref byte red = ref bgra[offset + 2];
            if (dark)
            {
                blue += (byte)((alpha - blue) * 0.40);
                green += (byte)((alpha - green) * 0.27);
                red += (byte)((alpha - red) * 0.11);
            }
            else
            {
                double highlight = (double)green / alpha;
                blue -= (byte)(blue * highlight * 0.07);
                green -= (byte)(green * highlight * 0.23);
                red -= (byte)(red * highlight * 0.30);
            }
        }
    }
}
