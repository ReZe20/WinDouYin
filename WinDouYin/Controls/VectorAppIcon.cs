using System.Diagnostics;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkiaSharp;
using SkiaSharp.Views.Windows;
using Windows.UI.ViewManagement;

namespace WinDouYin.Controls;

public sealed partial class VectorAppIcon : UserControl
{
    private static readonly Task<Artwork> Asset = Task.Run(() => new Artwork());
    private const double BusyPauseSeconds = 0.25;
    private readonly SKXamlCanvas _surface = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
        IsHitTestVisible = false,
    };
    private readonly Stopwatch _clock = new();
    private Artwork? _art;
    private AnimationClip? _clip;
    private bool _busy;
    private int _index;

    internal bool AutoPlay { get; set; } = true;

    public VectorAppIcon()
    {
        IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Content = _surface;
        Loaded += async (_, _) =>
        {
            _art = await Asset;
            if (AutoPlay) Play();
        };
        Unloaded += (_, _) => Stop();
        ActualThemeChanged += (_, _) => _surface.Invalidate();
        _surface.PaintSurface += (_, args) =>
        {
            var canvas = args.Surface.Canvas;
            canvas.Clear();
            if (_art == null || _clip == null) return;
            canvas.Save();
            canvas.Scale(args.Info.Width / 256f, args.Info.Height / 256f);
            _art.Draw(canvas, _clip.Frames[_index], ActualTheme == ElementTheme.Dark);
            canvas.Restore();
        };
    }

    public void Play()
    {
        if (!IsLoaded || _art == null) return;
        Start(_art.Enter);
    }

    public void Replay()
    {
        if (IsLoaded && _art != null && _clip != null && !_clock.IsRunning)
            Start(_art.Exit);
    }

    public void SetBusy(bool busy)
    {
        if (_busy == busy) return;
        _busy = busy;
        if (busy) Replay();
    }

    private static bool AnimationsEnabled()
    {
#if HAS_UNO
        return true;
#else
        return new UISettings().AnimationsEnabled;
#endif
    }

    private void Start(AnimationClip clip)
    {
        CompositionTarget.Rendering -= Tick;
        if (!AnimationsEnabled())
        {
            _clip = _art!.Enter;
            _index = _clip.Frames.Length - 1;
            _surface.Invalidate();
            Stop();
            return;
        }
        _clip = clip;
        _index = 0;
        _clock.Restart();
        CompositionTarget.Rendering += Tick;
        _surface.Invalidate();
    }

    private void Tick(object? sender, object args)
    {
        var clip = _clip!;
        double elapsed = _clock.Elapsed.TotalSeconds;
        double progress = Math.Min(1, elapsed / clip.Duration);
        int index = (int)Math.Round(progress * (clip.Frames.Length - 1));
        if (index != _index)
        {
            _index = index;
            _surface.Invalidate();
        }
        if (progress < 1) return;
        if (clip == _art!.Exit) Start(_art.Enter);
        else if (_busy)
        {
            if (elapsed >= clip.Duration + BusyPauseSeconds) Start(_art.Exit);
        }
        else Stop();
    }

    private void Stop()
    {
        CompositionTarget.Rendering -= Tick;
        _clock.Stop();
    }

    private sealed record Frame(SKPath Arc, SKPath Hook, float Left);
    private sealed record AnimationClip(float Duration, Frame[] Frames);

    private sealed class Artwork
    {
        private readonly SKPath _stem, _flag, _disc;
        private readonly SKPaint _lightInk = new();
        private readonly SKPaint _darkInk = new();
        private readonly SKPaint[] _layers = new SKPaint[10];
        public readonly AnimationClip Enter, Exit;

        public Artwork()
        {
            using var reader = new BinaryReader(typeof(VectorAppIcon).Assembly.GetManifestResourceStream("Welcome.wdanim")!);
            float Number() => reader.ReadSingle();
            SKPoint Point() => new(Number(), Number());
            SKPath PathData() => SKPath.ParseSvgPathData(Encoding.UTF8.GetString(reader.ReadBytes((int)Number())));
            _stem = PathData();
            _flag = PathData();
            using var disc = new SKPathBuilder();
            disc.AddCircle(88, 172, 72);
            _disc = disc.Detach();
            using var tone = SKColorFilter.CreateColorMatrix(new float[]
            {
                .89f, 0,    0,   0, .11f,
                0,    .73f, 0,   0, .27f,
                0,    0,    .6f, 0, .4f,
                0,    0,    0,   1, 0,
            });
            _darkInk.ColorFilter = tone;
            using var pen = PathData();
            using var track = new SKPathMeasure(pen, false);
            using var brush = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 62,
                StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
            for (int layer = 0; layer < _layers.Length; layer++)
            {
                bool radial = Number() != 0;
                var start = Point();
                var end = radial ? new SKPoint(Number(), 0) : Point();
                var colors = new SKColor[(int)Number()];
                var stops = new float[colors.Length];
                for (int stop = 0; stop < colors.Length; stop++)
                {
                    stops[stop] = Number();
                    colors[stop] = new SKColor((uint)Number()).WithAlpha((byte)Math.Round(255 * Number()));
                }
                using var shader = radial
                    ? SKShader.CreateRadialGradient(start, end.X, colors, stops, SKShaderTileMode.Clamp)
                    : SKShader.CreateLinearGradient(start, end, colors, stops, SKShaderTileMode.Clamp);
                _layers[layer] = new SKPaint { Shader = shader, IsAntialias = true };
            }
            AnimationClip ReadClip()
            {
                float duration = Number();
                var frames = new Frame[(int)Number()];
                for (int index = 0; index < frames.Length; index++)
                {
                    var arc = PathData();
                    float offset = Number();
                    float start = Math.Max(0, -offset);
                    float end = Math.Min(track.Length, 200 - offset);
                    using var segment = start < end ? track.GetSegment(start, end, true) : null;
                    var hook = segment == null ? new SKPath() : brush.GetFillPath(segment);
                    frames[index] = new Frame(arc, hook, Number());
                }
                return new AnimationClip(duration, frames);
            }
            Enter = ReadClip();
            Exit = ReadClip();
        }

        public void Draw(SKCanvas canvas, Frame frame, bool dark)
        {
            canvas.SaveLayer(dark ? _darkInk : _lightInk);
            canvas.Save();
            canvas.ClipPath(frame.Arc, antialias: true);
            canvas.ClipPath(_disc, antialias: true);
            for (int layer = 0; layer < 3; layer++) canvas.DrawPaint(_layers[layer]);
            canvas.ClipPath(frame.Hook, antialias: true);
            Shadow(-2, 4, 5, 82);
            Shadow(-.6f, 1.6f, 1.4f, 56);
            canvas.Restore();
            var flagWindow = SKRect.Create(frame.Left, 12, 120, 56);
            if (flagWindow.IntersectsWith(_flag.Bounds))
            {
                canvas.Save();
                using var window = new SKRoundRect(flagWindow, 16);
                canvas.ClipRoundRect(window, antialias: true);
                for (int layer = 3; layer < 6; layer++) canvas.DrawPath(_flag, _layers[layer]);
                canvas.Restore();
            }
            canvas.ClipPath(frame.Hook, antialias: true);
            canvas.DrawPath(_stem, _layers[6]);
            canvas.DrawPath(_stem, _layers[7]);
            canvas.ClipPath(_disc, antialias: true);
            canvas.DrawPath(_stem, _layers[8]);
            canvas.DrawPath(_stem, _layers[9]);
            canvas.Restore();

            void Shadow(float dx, float dy, float sigma, byte alpha)
            {
                using var blur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, sigma);
                using var paint = new SKPaint { Color = new SKColor(14, 35, 129, alpha), MaskFilter = blur };
                canvas.Save();
                canvas.Translate(dx, dy);
                canvas.DrawPath(_stem, paint);
                canvas.Restore();
            }
        }
    }
}
