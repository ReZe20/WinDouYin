using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace WinDouYin.Controls;

/// <summary>
/// 可展开/收起的内容宿主：按内容的真实高度做 Height 动画（展开揭幕、收起裁切）。
/// 给评论回复块这类没有现成 Expander / 变高动画的列表用。
///
/// 为什么不用 <c>ContentThemeTransition</c> / <c>EntranceThemeTransition</c>：它们只做淡入/位移，
/// 高度是瞬间到位，列表下面的内容不会跟着平滑让位。这里动画的是宿主自身 Height，
/// 内容按目标高度测量后从 0（或当前高度）长过去；收起时反向缩到 0 再 Collapsed。
/// Height 是布局属性，这里按帧手动推进（见 AnimateHeight），不再用依赖动画的 Storyboard 时钟。
///
/// 列表重建（回复树整棵重铺）时不希望每张卡都动：<see cref="IsExpanded"/> 在 Loaded 之前的变化
/// 只记账、不播动画；重建后的卡片由调用方显式 <see cref="SnapExpanded"/> / <see cref="Expand"/>。
/// </summary>
public sealed partial class ExpandCollapseHost : ContentControl
{
    // 时长跟高度走：短块 ~200ms，长块最多 ~460ms。固定 200ms 时 735px 的块
    // 和 113px 的块一样长，长块看起来像被"加速"了；这里按像素给时间，速度不失控。
    private const double ExpandMinMilliseconds = 200;
    private const double ExpandMaxMilliseconds = 460;
    private const double CollapseMinMilliseconds = 160;
    private const double CollapseMaxMilliseconds = 380;

    private static double ExpandDurationFor(double height) =>
        Math.Clamp(160 + (height * 0.28), ExpandMinMilliseconds, ExpandMaxMilliseconds);

    private static double CollapseDurationFor(double height) =>
        Math.Clamp(130 + (height * 0.22), CollapseMinMilliseconds, CollapseMaxMilliseconds);

    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(
        nameof(IsExpanded),
        typeof(bool),
        typeof(ExpandCollapseHost),
        new PropertyMetadata(false, OnIsExpandedChanged));

    /// <summary>内容是否展开：true/false 变化时自动播展开/收起动画（Loaded 之后才生效）。</summary>
    public bool IsExpanded
    {
        get => (bool)GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    /// <summary>
    /// 这台宿主是否由 IsExpanded 绑定驱动（顶层评论行走这条）；回复卡由代码显式调 Expand/Collapse。
    /// ItemsRepeater 回收复用时只有绑定驱动的这台需要防"换行时误播动画"。
    /// </summary>
    public bool UseIsExpanded { get; set; }

    private static readonly ConditionalWeakTable<object, ExpandCollapseHost> Hosts = new();

    private readonly RectangleGeometry _clip = new();
    private object? _registeredContext;
    private TaskCompletionSource<bool>? _collapseCompletion;
    private double _animFrom;
    private double _animTo;
    private double _animMilliseconds;
    private EasingMode _animEasing;
    private long _animStartedAt;
    private Action? _animCompleted;
    private bool _loaded;
    private bool _isExpandedDirty;
    private bool _explicitExpanded;
    private bool _suppressAnimation;

    public ExpandCollapseHost()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Top;
        Clip = _clip;
        Visibility = Visibility.Collapsed;
        SizeChanged += OnSizeChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += OnHostDataContextChanged;
    }

    private static void OnIsExpandedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var host = (ExpandCollapseHost)d;
        if (!host.UseIsExpanded)
        {
            return;   // 回复卡走显式 Expand/Collapse，不认这枚绑定
        }

        if (!host._loaded)
        {
            // 还没进树：只记下这次绑定值，Loaded 时按它摆位。这里不急着动 Visibility，
            // 回复卡那种「显式 Snap 之后再进树」的路径不能被默认值 false 覆盖。
            host._isExpandedDirty = true;
#if HAS_UNO
            // Skia 档：宿主初始是 Collapsed，Uno 对这种元素的 Loaded 可能迟迟不抬，
            // 只记 dirty 的话首次展开永远等不到 Loaded——表现就是标签变成"收起回复"、回复区却一直不出现。
            // 先把可见性摆出来让布局把它载入，Loaded 里再按 dirty 做 Snap（高度走自然排版）。
            if ((bool)e.NewValue)
            {
                host.Visibility = Visibility.Visible;
            }
#endif
            return;
        }

        if (host._suppressAnimation)
        {
            if ((bool)e.NewValue)
            {
                host.SnapExpanded();
            }
            else
            {
                host.SnapCollapsed();
            }

            return;
        }

        MfLog.Write($"app: 宿主 IsExpanded={e.NewValue} use={host.UseIsExpanded} loaded={host._loaded} suppress={host._suppressAnimation}");
        if ((bool)e.NewValue)
        {
            host.Expand();
        }
        else
        {
            host.Collapse();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        RegisterContext();
        if (UseIsExpanded && _isExpandedDirty)
        {
            _isExpandedDirty = false;
            if (IsExpanded)
            {
                SnapExpanded();   // 首个帧不做动画（列表重建不整屏一起动）
            }
            else
            {
                SnapCollapsed();
            }
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        UnregisterContext();
        StopAnimation();
        Height = double.NaN;
        Visibility = _explicitExpanded ? Visibility.Visible : Visibility.Collapsed;
        UpdateClip();
        CompleteCollapse();
    }

    private void OnHostDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (!UseIsExpanded || !_loaded)
        {
            return;
        }

        UnregisterContext();
        RegisterContext();

        // ItemsRepeater 把这一台回收去装另一行了：账面状态直接摆过去，不播过渡。
        _suppressAnimation = true;
        if (IsExpanded)
        {
            SnapExpanded();
        }
        else
        {
            SnapCollapsed();
        }

        DispatcherQueue.TryEnqueue(() => _suppressAnimation = false);
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateClip();

    private void RegisterContext()
    {
        if (!UseIsExpanded || DataContext is not { } context || ReferenceEquals(context, _registeredContext))
        {
            return;
        }

        UnregisterContext();
        Hosts.Remove(context);
        Hosts.Add(context, this);
        _registeredContext = context;
    }

    private void UnregisterContext()
    {
        if (_registeredContext is not { } context)
        {
            return;
        }

        if (Hosts.TryGetValue(context, out ExpandCollapseHost? host) && ReferenceEquals(host, this))
        {
            Hosts.Remove(context);
        }

        _registeredContext = null;
    }

    /// <summary>
    /// 展开态下往回复列表里追加内容（“加载更多回复”）时，把宿主高度从当前值动画到新的内容高度。
    /// 只靠 IsExpanded 绑定不会触发，因为 true→true 没有属性变化。
    /// </summary>
    internal static ExpandCollapseHost? FindFor(object? dataContext) =>
        dataContext is not null && Hosts.TryGetValue(dataContext, out ExpandCollapseHost? host) ? host : null;

    internal static void AnimateGrowthFor(object? dataContext)
    {
        if (dataContext is not null && Hosts.TryGetValue(dataContext, out ExpandCollapseHost? host))
        {
            host.AnimateContentGrowth();
        }
    }

    private void AnimateContentGrowth()
    {
        if (!_loaded || Visibility != Visibility.Visible || _animCompleted is not null)
        {
            return;
        }

        double from = ActualHeight;
#if HAS_UNO
        // 与 Expand 同一条原因：新追加的行这一拍还没 realize，直接量会量到旧高度。
        DispatcherQueue.TryEnqueue(() => AnimateContentGrowthMeasured(from));
#else
        AnimateContentGrowthMeasured(from);
#endif
    }

    private void AnimateContentGrowthMeasured(double from)
    {
        if (!_loaded || Visibility != Visibility.Visible || _animCompleted is not null)
        {
            return;
        }

        Height = double.NaN;
        UpdateLayout();
        double target = Content is FrameworkElement content ? content.ActualHeight : 0;
        if (target <= from + 0.5)
        {
            Height = double.NaN;
            UpdateClip();
            return;
        }

        MfLog.Write($"app: 宿主追长 from={from:F0} target={target:F0}");
        Height = from;
        AnimateHeight(from, target, ExpandDurationFor(target - from), EasingMode.EaseInOut, () =>
        {
            Height = double.NaN;
            UpdateClip();
        });
    }

    /// <summary>直接摆到展开态（首帧/列表重建用，不做动画）。</summary>
    public void SnapExpanded()
    {
        StopAnimation();
        _explicitExpanded = true;
        Visibility = Visibility.Visible;
        Height = double.NaN;
        UpdateClip();
    }

    /// <summary>直接摆回收起态（不做动画）。</summary>
    public void SnapCollapsed()
    {
        StopAnimation();
        _explicitExpanded = false;
        Height = double.NaN;
        Visibility = Visibility.Collapsed;
        CompleteCollapse();
    }

    /// <summary>展开；<paramref name="animate"/>=false 时直接摆位。</summary>
    public void Expand(bool animate = true)
    {
        CompleteCollapse();
        _explicitExpanded = true;
        if (!animate || !_loaded)
        {
            SnapExpanded();
            return;
        }

        double from = Visibility == Visibility.Visible ? ActualHeight : 0;

#if HAS_UNO
        // Uno 的 ItemsControl 在"绑上数据 → 进树"之间要多一拍：在绑定回调里直接 UpdateLayout，
        // 新加的行还没 realize，内容只量到静态那一行（评论实测 27px），下面的回复卡全被 Clip 掉。
        // 先把可见性摆上并钉在起点，下一拍（这一次布局跑完）再量自然高度开始揭幕。
        Height = from;
        Visibility = Visibility.Visible;
        DispatcherQueue.TryEnqueue(() => ExpandMeasured(from));
#else
        ExpandMeasured(from);
#endif
    }

    /// <summary>量一次内容的自然高度，从 <paramref name="from"/> 动画过去（Uno 档晚一拍调用）。</summary>
    private void ExpandMeasured(double from)
    {
        if (!_explicitExpanded || !_loaded)
        {
            return;
        }

        // 先按自然高度量一遍（量完立刻钉回起点，同一拍里不会见到中间帧），
        // 内容的 DesiredSize 依赖可用宽度，不能在收起态直接读。
        double target;
        try
        {
            Height = double.NaN;
            Visibility = Visibility.Visible;
            UpdateLayout();
            target = Content is FrameworkElement content ? content.ActualHeight : 0;
        }
        catch (Exception ex)
        {
            // Uno 在布局途中调 UpdateLayout 会抛（这一拍拿不到高度）：至少把内容摆出来，别把回复区留在 0 高。
            MfLog.Write("app: 宿主展开量高抛了 " + ex.GetType().Name + " · " + ex.Message);
            SnapExpanded();
            return;
        }

        MfLog.Write($"app: 宿主展开 use={UseIsExpanded} from={from:F0} target={target:F0} w={ActualWidth:F0} content={Content?.GetType().Name}");
        if (target <= 0.5)
        {
            // 量不到高度（内容还没排版、或真的为空）：至少把内容摆出来，别把整块留在 0 高
            MfLog.Write("app: 宿主展开量到 0 高，改直接摆位");
            SnapExpanded();
            return;
        }

        if (from >= target - 0.5)
        {
            SnapExpanded();
            return;
        }

        AnimateHeight(from, target, ExpandDurationFor(target), EasingMode.EaseInOut, () =>
        {
            Height = double.NaN;
            UpdateClip();
        });
    }

    /// <summary>收起；<paramref name="animate"/>=false 时直接摆位。</summary>
    public void Collapse(bool animate = true)
    {
        _explicitExpanded = false;
        if (Visibility == Visibility.Collapsed)
        {
            SnapCollapsed();
            return;
        }

        if (!animate || !_loaded)
        {
            SnapCollapsed();
            return;
        }

        double from = ActualHeight;
        if (from <= 0.5)
        {
            SnapCollapsed();
            return;
        }

        Height = from;
        AnimateHeight(from, 0, CollapseDurationFor(from), EasingMode.EaseIn, () =>
        {
            Height = double.NaN;
            Visibility = Visibility.Collapsed;
            CompleteCollapse();
        });
    }

    /// <summary>收起并等动画跑完（回复卡先收再重铺整棵树时用）。</summary>
    public Task CollapseAsync()
    {
        if (Visibility == Visibility.Collapsed)
        {
            return Task.CompletedTask;
        }

        var completion = new TaskCompletionSource<bool>();
        _collapseCompletion?.TrySetResult(true);   // 上一次没收完的调用先放行，别把它挂死
        _collapseCompletion = completion;
        Collapse();
        return completion.Task;
    }

    /// <summary>
    /// 手动按帧推进 Height：不再用 Storyboard 的时钟。Storyboard 在依赖动画上会出现
    /// “内容越高越早完成”（墙钟 140ms 就跑完标称 200ms），帧率统计因此虚高；
    /// 这里用 Stopwatch 按真实时间推进，任何高度都严格跑满 Duration。
    /// </summary>
    private void AnimateHeight(double from, double to, double milliseconds, EasingMode easing, Action onCompleted)
    {
        StopAnimation();

        _animFrom = from;
        _animTo = to;
        _animMilliseconds = Math.Max(1, milliseconds);
        _animEasing = easing;
        _animStartedAt = Stopwatch.GetTimestamp();
        _animCompleted = onCompleted;
        Height = from;

        CompositionTarget.Rendering += OnAnimationRendering;
        OnAnimationRendering(null, null!);   // 立刻摆第一帧，别等下一拍
    }

    private void OnAnimationRendering(object? sender, object e)
    {
        if (_animCompleted is null)
        {
            return;
        }

        double elapsed = Stopwatch.GetElapsedTime(_animStartedAt).TotalMilliseconds;
        double t = Math.Clamp(elapsed / _animMilliseconds, 0, 1);
        double eased = _animEasing switch
        {
            EasingMode.EaseIn => t * t * t,
            EasingMode.EaseInOut => t < 0.5
                ? 4 * t * t * t
                : 1 - (Math.Pow((-2 * t) + 2, 3) / 2),
            _ => 1 - Math.Pow(1 - t, 3),
        };
        double height = _animFrom + ((_animTo - _animFrom) * eased);
        Height = height;
        _clip.Rect = new Rect(0, 0, Math.Max(0, ActualWidth), Math.Max(0, height));

        if (t >= 1)
        {
            FinishAnimation();
        }
    }

    private void FinishAnimation()
    {
        if (_animCompleted is not { } done)
        {
            return;
        }

        _animCompleted = null;
        CompositionTarget.Rendering -= OnAnimationRendering;
        double elapsed = Stopwatch.GetElapsedTime(_animStartedAt).TotalMilliseconds;
        MfLog.Write($"anim: {_animFrom:F0}→{_animTo:F0} 标称 {_animMilliseconds:F0}ms · 实测 {elapsed:F0}ms");

        done();
    }

    private void StopAnimation()
    {
        _animCompleted = null;
        CompositionTarget.Rendering -= OnAnimationRendering;
    }

    private void UpdateClip() =>
        _clip.Rect = new Rect(0, 0, Math.Max(0, ActualWidth), Math.Max(0, ActualHeight));

    private void CompleteCollapse()
    {
        _collapseCompletion?.TrySetResult(true);
        _collapseCompletion = null;
    }
}