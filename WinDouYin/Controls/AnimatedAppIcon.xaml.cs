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
    private readonly DispatcherTimer _busyTimer;
    private bool _busy;
    private bool _busyCycleRunning;
    private bool _revealRunning;

    public AnimatedAppIcon()
    {
        InitializeComponent();
        _busyTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };
        _busyTimer.Tick += OnBusyTimerTick;
        Reveal.Completed += OnRevealCompleted;
        BusyCycle.Completed += OnBusyCycleCompleted;
        Loaded += (_, _) =>
        {
            _ = ApplyThemeAsync();
            if (_busy)
            {
                BeginBusyCycle();
            }
            else
            {
                Play();
            }
        };
        ActualThemeChanged += (_, _) => _ = ApplyThemeAsync();
        Unloaded += (_, _) =>
        {
            _busyTimer.Stop();
            _busyCycleRunning = false;
            _revealRunning = false;
            Reveal.Stop();
            BusyCycle.Stop();
        };
    }

    public void Play()
    {
        if (_busy)
        {
            if (IsLoaded && !_revealRunning)
            {
                BeginBusyCycle();
            }

            return;
        }

        Reveal.Stop();
        BusyCycle.Stop();
        _revealRunning = false;
        Still.Opacity = 1;
        Motion.Opacity = 0;
        if (!AnimationsEnabled())
        {
            return;
        }

        _revealRunning = true;
        Reveal.Begin();
    }

    /// <summary>
    /// 忙碌时先收掉当前图标，再从空白画回来；请求结束后让当前一轮自然画完。
    /// </summary>
    public void SetBusy(bool busy)
    {
        if (_busy == busy)
        {
            return;
        }

        _busy = busy;
        if (!busy)
        {
            _busyTimer.Stop();
            if (IsLoaded && !_busyCycleRunning && !_revealRunning)
            {
                ShowIdle();
            }

            return;
        }

        if (IsLoaded)
        {
            if (!_revealRunning)
            {
                BeginBusyCycle();
            }
        }
    }

    private void BeginBusyCycle()
    {
        _busyTimer.Stop();
        if (!AnimationsEnabled())
        {
            ShowIdle();
            return;
        }

        Reveal.Stop();
        BusyCycle.Stop();
        _revealRunning = false;
        Still.Opacity = 0;
        Motion.Opacity = 1;
        _busyCycleRunning = true;
        BusyCycle.Begin();
    }

    private void OnRevealCompleted(object? sender, object e)
    {
        _revealRunning = false;
        if (_busy && IsLoaded)
        {
            BeginBusyCycle();
        }
    }

    private void OnBusyCycleCompleted(object? sender, object e)
    {
        _busyCycleRunning = false;
        if (!_busy)
        {
            ShowIdle();
            return;
        }

        _busyTimer.Start();
    }

    private void OnBusyTimerTick(object? sender, object e)
    {
        if (!_busy || !IsLoaded)
        {
            _busyTimer.Stop();
            return;
        }

        BeginBusyCycle();
    }

    private void ShowIdle()
    {
        _busyTimer.Stop();
        _busyCycleRunning = false;
        _revealRunning = false;
        BusyCycle.Stop();
        Reveal.Stop();
        Still.Opacity = 1;
        Motion.Opacity = 0;
    }

    private static bool AnimationsEnabled()
    {
#if HAS_UNO
        return true;
#else
        return new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
#endif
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
