using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace WinDouYin.Controls;

/// <summary>
/// 舞台出画宿主（2026-12-09 由 MvpAnglePresenter 收敛而来）。
///
/// 只承载 native 自研播放核：<see cref="NativePlayerPresenter"/> 把 D3D11 纹理经
/// composition swap chain 直接上屏，宿主这层负责 <c>Stretch</c> 摆放、视频尺寸跟踪与
/// 首帧/失败/Ended 事件转发。libmpv 那条 ANGLE/EGL 出画路已随播放核一起清退。
/// </summary>
public sealed partial class StageFrameHost : Grid
{
    public StageFrameHost()
    {
        SizeChanged += (_, e) =>
        {
            Log($"stage-frame: SizeChanged {e.NewSize.Width:F0}x{e.NewSize.Height:F0}");
            SyncFit();
        };
        SizeChanged += (_, _) => FitVideoBounds();
        Loaded += (_, _) =>
        {
            var parent = Parent as FrameworkElement;
            if (parent is not null)
            {
                parent.SizeChanged += OnHostSizeChanged;
            }
            Log($"stage-frame: host Loaded · 自身 {ActualWidth:F0}x{ActualHeight:F0} · 父 {parent?.GetType().Name ?? "null"} {parent?.ActualWidth:F0}x{parent?.ActualHeight:F0}");
            InvalidateMeasure();
            FitVideoBounds();
        };
        Unloaded += (_, _) =>
        {
            if (Parent is FrameworkElement parent)
            {
                parent.SizeChanged -= OnHostSizeChanged;
            }
        };
    }

    private NativePlayerPresenter? _nativePresenter;
    private int _fitVideoWidth;
    private int _fitVideoHeight;

    /// <summary>每个新帧渲染后由 native presenter 回抬；宿主用它记揭幕帧并重算尺寸。</summary>
    public event Action? Rendered;

    /// <summary>render context 建好（首个 Attach 之后）；装载链用它放行挂起的装载。</summary>
    public event Action? RenderContextReady;

    public event Action? FirstFrame;

    public event Action<string>? Failed;

    public event Action? NativeEnded;

    public event Action<NativePlayerPresenter.B2LiteContentRect>? B2LiteContentRectComputed;

    public event Action? ContentRectChanged;

    /// <summary>诊断追踪的 sink id（切台压测用，恒定值即可）。</summary>
    internal int TraceSinkId { get; } = StageSwitchTrace.NewId();

    /// <summary>诊断追踪用的 presenter 实例 id。</summary>
    internal int NativeTraceId => _nativePresenter?.TraceId ?? 0;

    /// <summary>
    /// 画幅模式。Uniform —— 尺寸收到画面比例、居中，留出来那圈是透明的；
    /// UniformToFill / Fill —— 铺满（native 侧按内容矩形裁切）。
    /// </summary>
    public Stretch Stretch
    {
        get => (Stretch)GetValue(StretchProperty);
        set => SetValue(StretchProperty, value);
    }

    public static readonly DependencyProperty StretchProperty = DependencyProperty.Register(
        nameof(Stretch), typeof(Stretch), typeof(StageFrameHost),
        new PropertyMetadata(Stretch.Uniform, (d, _) => ((StageFrameHost)d).SyncFit()));

    /// <summary>native 播放核是否还在后台打开资源。</summary>
    public bool IsOpening => _nativePresenter?.IsOpening == true;

    /// <summary>native 播放核快照。</summary>
    public bool NativeHasFrame => _nativePresenter?.HasFrame == true;

    public long OpenGeneration => _nativePresenter?.OpenGeneration ?? 0;

    public double NativePosition => _nativePresenter?.Position ?? 0.0;

    public double NativeDuration => _nativePresenter?.Duration ?? 0.0;

    public int NativeVideoWidth => _nativePresenter?.VideoWidth ?? 0;

    public int NativeVideoHeight => _nativePresenter?.VideoHeight ?? 0;

    /// <summary>
    /// 候场/停放时停掉出画循环。native 核的渲染由它自己的 presenter 管，
    /// 这层只记一个开关；停不停由停源（Stop）决定。
    /// </summary>
    internal bool RenderEnabled { get; set; } = true;

    /// <summary>评论面板开合/窗口拖宽之后，按新宿主尺寸重摆一次。</summary>
    internal void Reflow() => SyncFit();

    public bool AttachNative()
    {
        // 同一个 StageFrameHost 反复换条/回场时复用同一个 presenter：以前每
        // Attach 都 new 一个 SwapChainPanel，压力循环里攒出上百个死面板，
        // 它们攥着的 XAML/合成内存 GC 看不见、收不掉（实测 147 个）。
        if (_nativePresenter is not null)
        {
            if (!ReferenceEquals(_nativePresenter.Parent, this))
            {
                if (_nativePresenter.Parent is Panel oldPanel)
                {
                    oldPanel.Children.Remove(_nativePresenter);
                }
                Children.Add(_nativePresenter);
            }
            RenderContextReady?.Invoke();
            SyncFit();
            return true;
        }

        DetachNative();
        Log("stage-frame: AttachNative");
        _nativePresenter = new NativePlayerPresenter();
        _nativePresenter.TraceSink = TraceSinkId;
        _nativePresenter.Rendered += () =>
        {
            SyncFit();
            Rendered?.Invoke();
        };
        _nativePresenter.ContentRectChanged += () =>
        {
            SyncFit();
            ContentRectChanged?.Invoke();
        };
        _nativePresenter.B2LiteContentRectComputed += rect => B2LiteContentRectComputed?.Invoke(rect);
        _nativePresenter.FirstFrame += () =>
        {
            SyncFit();
            FirstFrame?.Invoke();
            RenderContextReady?.Invoke();
        };
        _nativePresenter.Failed += why => Failed?.Invoke(why);
        _nativePresenter.Ended += () => NativeEnded?.Invoke();
        Children.Add(_nativePresenter);
        RenderContextReady?.Invoke();
        SyncFit();
        return true;
    }

    public void DetachNative()
    {
        if (_nativePresenter is not null)
        {
            Children.Remove(_nativePresenter);
            // 只停不 Dispose：同一个 StageFrameHost 回场/换条要复用它。
            // 真 Dispose 会在下一次 Attach 时再造一枚 SwapChainPanel，压力
            // 循环里就是上百个死面板占着合成内存（2026-12-19 实测）。
            _nativePresenter.Stop();
        }
        _fitVideoWidth = 0;
        _fitVideoHeight = 0;
    }

    /// <summary>空闲收尾用：真正释放 presenter/交换链；下一次 AttachNative 会重建。</summary>
    public void DisposeNative()
    {
        if (_nativePresenter is not null)
        {
            Children.Remove(_nativePresenter);
            _nativePresenter.Dispose();
            _nativePresenter = null;
        }
        _fitVideoWidth = 0;
        _fitVideoHeight = 0;
    }

    /// <summary>拆掉整个出画口（舞台拆台/换台用）。</summary>
    public void Detach()
    {
        DetachNative();
        if (_nativePresenter is null)
        {
            Log("stage-frame: Detach");
        }
    }

    /// <summary>原生播放器：打开本地文件（presenter 有尺寸后真正建管线）。</summary>
    public void OpenNative(string path, double startSeconds = 0.0, bool paused = false) =>
        _nativePresenter?.Open(path, startSeconds, paused);

    /// <summary>P3：预开下一条，上台时由 OpenNative 接管。</summary>
    public void PreloadNative(string path) => _nativePresenter?.Preload(path);

    internal void CancelPreload() => _nativePresenter?.CancelPreload();

    /// <summary>候场挂起：释放解码管线，只留 swapchain 末帧（幕外页）。</summary>
    public void NativeSetStandby(bool standby) => _nativePresenter?.SetStandby(standby);

    public void NativePlay() => _nativePresenter?.Play();

    public void NativePause() => _nativePresenter?.Pause();

    public void NativeStop() => _nativePresenter?.Stop();

    public void NativeSeek(double seconds) => _nativePresenter?.Seek(seconds);

    public void NativeSetVolume(double volume) => _nativePresenter?.SetVolume(volume);

    public void SetSuperResolution(int mode, float scale) =>
        _nativePresenter?.SetSuperResolution(mode, scale);

    public void NativeSetContentRect(uint x, uint y, uint width, uint height) =>
        _nativePresenter?.SetContentRect(x, y, width, height);

    public void NativeSetB2LiteActivity(uint sourceWidth, uint sourceHeight, float[] rowPct, float[] columnPct,
        byte[]? luma = null, uint lumaWidth = 0, uint lumaHeight = 0) =>
        _nativePresenter?.SetB2LiteActivity(sourceWidth, sourceHeight, rowPct, columnPct,
            luma, lumaWidth, lumaHeight);

    public void NativeSetB2LiteCounts(uint sourceWidth, uint sourceHeight, ulong[] rowCounts,
        ulong[] columnCounts, ulong frames, byte[]? luma, uint lumaWidth, uint lumaHeight,
        byte[]? rowBright = null, byte[]? colBright = null) =>
        _nativePresenter?.SetB2LiteCounts(sourceWidth, sourceHeight, rowCounts, columnCounts,
            frames, luma, lumaWidth, lumaHeight, rowBright, colBright);

    // ── 摆放 ─────────────────────────────────────────────────────────────

    private void FitVideoBounds()
    {
        if (Stretch == Stretch.Uniform)
        {
            SyncFit();
        }
    }


    /// <summary>
    /// 按 <see cref="Stretch"/> 摆 native 出画口：
    /// Uniform —— 尺寸收到画面比例、居中，留出来那圈是透明的；
    /// UniformToFill / Fill —— 铺满宿主，多出来的由内容矩形裁掉。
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

        if (_nativePresenter is not { } native)
        {
            return;
        }

        int vw = _fitVideoWidth;
        int vh = _fitVideoHeight;
        if (native.VideoWidth > 0 && native.VideoHeight > 0)
        {
            vw = native.VideoWidth;
            vh = native.VideoHeight;
            int cropWidth = native.ContentWidth;
            int cropHeight = native.ContentHeight;
            if (cropWidth > 0 && cropHeight > 0 && (cropWidth < vw || cropHeight < vh))
            {
                vw = cropWidth;
                vh = cropHeight;
            }
        }

        Stretch mode = Stretch;
        if (vw <= 0 || vh <= 0 || mode is Stretch.UniformToFill or Stretch.Fill)
        {
            // 还没拿到画面尺寸：先铺满，装载后立刻收。
            ApplyNativeBox(native, double.NaN, double.NaN,
                HorizontalAlignment.Stretch, VerticalAlignment.Stretch);
            return;
        }

        double scale = Math.Min(hostW / vw, hostH / vh);
        double w = Math.Max(2, Math.Round(vw * scale));
        double h = Math.Max(2, Math.Round(vh * scale));
        ApplyNativeBox(native, w, h, HorizontalAlignment.Center, VerticalAlignment.Center);
    }

    private static void ApplyNativeBox(
        FrameworkElement native,
        double width,
        double height,
        HorizontalAlignment horizontal,
        VerticalAlignment vertical)
    {
        static bool Near(double a, double b) =>
            double.IsNaN(a) && double.IsNaN(b) || Math.Abs(a - b) < 0.5;

        if (Near(native.Width, width) && Near(native.Height, height)
            && native.HorizontalAlignment == horizontal
            && native.VerticalAlignment == vertical)
        {
            return;
        }

        native.HorizontalAlignment = horizontal;
        native.VerticalAlignment = vertical;
        native.Width = width;
        native.Height = height;
    }

    private void OnHostSizeChanged(object sender, SizeChangedEventArgs e) => SyncFit();

    private static void Log(string text) => MfLog.Write(text);
}