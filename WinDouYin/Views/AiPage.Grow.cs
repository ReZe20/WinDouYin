using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using WinDouYin.Contracts;
using WinDouYin.Controls;
using WinDouYin.ViewModels;
using Windows.Foundation;

namespace WinDouYin.Views;

/// <summary>
/// AI 抖音页的悬停浮卡。口径照精选页那一套，曲线与时长两边共用 <see cref="HoverGrowKit"/>：
/// 满 1 秒浮起、已经浮着一张时滑到邻卡只等 0.3 秒；展开/收起只走缩放 1.0↔1.16，原点钉在封面中心，
/// 卡面上没露全的那一截（整条标题）另撑高度；换卡时旧的那一枚交接给替身把收缩演完；
/// 浮层上滚滚轮转给对话并一滚就收；对话滚动时按锚卡当下的格子补位，不收在半空。
///
/// 浮卡本体由 <see cref="AiTurnView"/> 现造（样式与尺寸账住在那一格），这一层只管摆位、放动画、起播与收手。
/// 全页只有一枚播放器（<see cref="_growVideo"/>）：浮起时注进当次那棵树的占位，关闭/换卡收源；
/// 替身那一枚从不注入，收缩这一秒演的是封面。
/// </summary>
public sealed partial class AiPage
{
    private DispatcherQueueTimer? _growTimer;
    private FeaturedPreviewControl? _growVideo;
    private AiGrowArgs? _pendingGrow;
    private GrowParts? _growParts;
    private GrowParts? _ghostParts;
    private FrameworkElement? _hoverCard;
    private Storyboard? _growBoard;
    private Storyboard? _ghostBoard;
    private bool _growShowing;
    private bool _growClosing;
    private int _growVersion;
    private int _ghostVersion;

    /// <summary>
    /// 浮层挪进可见区时离四边留多少：**取 0 = 只在卡片真的被切掉时才动**（没被切的卡由
    /// <see cref="HoverGrowKit.BiasOrigin"/> 把放大那一圈收在页内，平移正好是 0）。想留白就改大这个数。
    /// </summary>
    private const double GrowEdgeInset = 0;

    /// <summary>浮层的参照边界 = 对话这一块内容区（浮层画在它之上、跟着它补位）。</summary>
    private Rect GrowPageBounds() => new(0, 0, ContentHost.ActualWidth, ContentHost.ActualHeight);

    /// <summary>挂上浮卡这条链：换页回来要重挂，所以先减再加（不然一次 Loaded 一份订阅）。</summary>
    private void HookGrow()
    {
        ViewModel.VideoGrowRequested -= OnVideoGrowRequested;
        ViewModel.VideoGrowCanceled -= OnVideoGrowCanceled;
        ViewModel.VideoGrowRequested += OnVideoGrowRequested;
        ViewModel.VideoGrowCanceled += OnVideoGrowCanceled;

        _growTimer ??= CreateGrowTimer();

        if (_growVideo is null)
        {
            // 不吃命中测试：滚轮转对话、移出收层、点卡进播放页这条链才不被它截断。
            // 控件自带的时间与白条也关掉——浮层封面的下角留给那条可拖的进度标尺。
            _growVideo = new FeaturedPreviewControl { IsHitTestVisible = false, ShowProgress = false };
        }

        _growVideo.ProgressChanged -= OnGrowVideoProgress;
        _growVideo.ProgressChanged += OnGrowVideoProgress;
    }

    private void UnhookGrow()
    {
        ViewModel.VideoGrowRequested -= OnVideoGrowRequested;
        ViewModel.VideoGrowCanceled -= OnVideoGrowCanceled;
        if (_growVideo is not null)
        {
            _growVideo.ProgressChanged -= OnGrowVideoProgress;
        }

        _growTimer?.Stop();
        _pendingGrow = null;
        _hoverCard = null;
        CutGrow();
    }

    private DispatcherQueueTimer CreateGrowTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.IsRepeating = false;
        timer.Tick += OnGrowTimerTick;
        return timer;
    }

    private void OnVideoGrowRequested(object? sender, AiGrowArgs args)
    {
        // 进来时是不是已经浮着一张（或正在收）—— 决定这次等 0.3 秒还是满 1 秒；同一张卡不算换卡
        FrameworkElement? lastAnchor = _growParts?.Anchor ?? _ghostParts?.Anchor;
        bool wasGrown = (_growShowing || _growClosing) && !ReferenceEquals(lastAnchor, args.Card);

        _hoverCard = args.Card;
        if (_growTimer is not { } timer)
        {
            return;
        }

        timer.Stop();
        timer.Interval = TimeSpan.FromMilliseconds(
            wasGrown ? HoverGrowKit.HoverSwitchDelayMilliseconds : HoverGrowKit.HoverDelayMilliseconds);
        _pendingGrow = args;
        timer.Start();
    }

    /// <summary>
    /// 卡面报"指针离开"只撤还没到点的等待，不收已经浮起来的那一枚：浮层一浮起就盖在卡面上，
    /// 指针随之从卡上退出，这一发是必然发生的——跟着收层就是"浮起→退出→再浮起"的死循环（实测会闪成一明一灭）。
    /// 真正收层的是浮层自己的 PointerExited（<see cref="WireParts"/>）。
    /// </summary>
    private void OnVideoGrowCanceled(object? sender, FrameworkElement card)
    {
        if (ReferenceEquals(_hoverCard, card))
        {
            _hoverCard = null;
        }

        if (_pendingGrow is not null && ReferenceEquals(_pendingGrow.Card, card))
        {
            _growTimer?.Stop();
            _pendingGrow = null;
        }
    }

    private void OnGrowTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (_pendingGrow is not { } pending || !ReferenceEquals(_hoverCard, pending.Card))
        {
            _pendingGrow = null;
            return;
        }

        _pendingGrow = null;
        ShowGrowCard(pending);
    }

    private void ShowGrowCard(AiGrowArgs args)
    {
        if (args.Card.ActualWidth <= 0 || args.Card.ActualHeight <= 0 || args.Surface is not Grid root)
        {
            return;
        }

        if (GrowParts.From(root) is not { } parts)
        {
            return;   // 模板没按名字摆件（改了造卡那一手就会走到这里），宁可不浮也别浮半张
        }

        parts.Anchor = args.Card;
        parts.Video = args.Video;
        parts.Siblings = args.Siblings;

        // 先收上一发的源：控件搬进新树会再走一次 Loaded，Loaded 那拍只要源还在就把旧视频重连一遍
        if (_growVideo is { } video)
        {
            video.Source = string.Empty;
        }

        if (_growParts is { } live)
        {
            if (ReferenceEquals(live.Anchor, args.Card))
            {
                // 同一张卡重浮：动画先撒手、这一枚先拆掉，否则量到的是上一发撑到一半的高度
                _growBoard?.Stop();
                _growBoard = null;
                RestoreAnchor(live);
                RemoveParts(live);
            }
            else
            {
                RetireIntoGhost();
            }

            _growParts = null;
        }

        GrowHost.Children.Add(root);
        GrowHost.Visibility = Visibility.Visible;
        root.Visibility = Visibility.Visible;
        parts.Scale.ScaleX = HoverGrowKit.CardRestScale;
        parts.Scale.ScaleY = HoverGrowKit.CardRestScale;

        // 两层底：浮起来那一眼就是悬停档（高亮满上、常态收起）。基准值先钉好再放动画，
        // HoldEnd 早晚要撒手，钉不对就会闪回上一发的落点。
        parts.RestFill.Opacity = 0;
        parts.HighlightFill.Opacity = 1;
        parts.SeekHost.Visibility = Visibility.Collapsed;
        parts.SeekBar.Value = 0;
        parts.VideoHost.Content = _growVideo;

        // 第一帧：标题收回卡面那一格的高度，盒子才正好等于卡面（不然一上来就比卡面高出那一截，看着是突变）
        parts.ClosedTitle = AnchorTitleHeight(args.Card) ?? parts.Title.ActualHeight;
        parts.Title.Height = parts.ClosedTitle;
        root.UpdateLayout();

        // 整条标题铺开要多高：按封面宽限住量一次，再钉回收起位等动画撑
        parts.Title.Height = double.NaN;
        parts.Title.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        parts.FullTitle = Math.Max(parts.ClosedTitle, parts.Title.DesiredSize.Height);
        parts.Title.Height = parts.FullTitle;
        root.UpdateLayout();   // 钉过展开高度再排一次：原点与偏移都按展开到位的尺寸算

        double width = root.ActualWidth;
        double height = root.ActualHeight;
        PlaceParts(parts);
        Rect slot = SlotOf(args.Card) ?? new Rect(0, 0, width, height);
        Point ideal = HoverGrowKit.CoverCenterOrigin(root, parts.Cover, height);
        root.RenderTransformOrigin = HoverGrowKit.BiasOrigin(
            ideal,
            slot,
            width,
            height,
            GrowPageBounds(),
            HoverGrowKit.CardScale);

        // 位置永远取格子（第一帧逐像素压在卡面上）；塞不下那一圈时不动位，改让原点偏到有空间的那侧
        Canvas.SetLeft(root, slot.X);
        Canvas.SetTop(root, slot.Y);

        // 原点是"少长一点"，挪不动已经露到可见区外的那一截：锚卡被列表某条边切掉时，
        // 这里记下"整张进可见区要挪多少"，由展开动画顺带把浮层挪进去（收起再挪回卡面）。第一帧仍是 0。
        parts.TargetShift = HoverGrowKit.SlideShift(
            slot, width, height, root.RenderTransformOrigin, GrowPageBounds(), HoverGrowKit.CardScale, GrowEdgeInset);
        parts.Shift.X = 0;
        parts.Shift.Y = 0;

        // 展开到位的高度量完了，把第一帧收回去，随后由 AnimateGrow 撑开
        parts.Title.Height = parts.ClosedTitle;

        WireParts(parts);
        _growParts = parts;
        _growShowing = true;
        _growClosing = false;
        GrowHost.IsHitTestVisible = true;
        AnimateGrow(parts);

        // 原本那一层收掉：浮卡压在它上面又比它大，两层一起画就是重影。
        // 只收 Opacity（仍吃指针），不收 Visibility —— 一退出命中测试，悬停链当场断，刚浮起来的卡会被顺路收掉。
        args.Card.Opacity = 0;

        _ = StartGrowPlaybackAsync(parts);
    }

    /// <summary>按锚卡当下的格子摆一枚浮层（与第一次摆放同一口径：左上角直接取格子）。</summary>
    private void PlaceParts(GrowParts parts)
    {
        if (SlotOf(parts.Anchor) is not { } slot)
        {
            return;
        }

        Canvas.SetLeft(parts.Root, slot.X);
        Canvas.SetTop(parts.Root, slot.Y);
    }

    /// <summary>锚卡在当前布局里的格子（换算到内容区坐标）。卡片已经离树（换号、清对话）就返回 null。</summary>
    private Rect? SlotOf(FrameworkElement? card)
    {
        if (card is null || card.ActualWidth <= 0 || VisualTreeHelper.GetParent(card) is null ||
            VisualTreeHelper.GetParent(GrowHost) is null)
        {
            return null;
        }

        try
        {
            return card.TransformToVisual(ContentHost)
                .TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));
        }
        catch (ArgumentException)
        {
            return null;   // 已经不在同一棵树上（转场中）
        }
    }

    private static double? AnchorTitleHeight(FrameworkElement card) =>
        HoverGrowKit.FindByName(card, "AiCardTitle")?.ActualHeight is > 0 and double h ? h : null;

    /// <summary>浮层的指针链：移出收层、点卡进播放页、滚轮转给对话（一滚就收）。</summary>
    private void WireParts(GrowParts parts)
    {
        Grid root = parts.Root;

        root.PointerExited += (_, _) =>
        {
            if (ReferenceEquals(_growParts, parts))
            {
                HideGrowCard();
            }
        };

        root.Tapped += (_, _) =>
        {
            if (!ReferenceEquals(_growParts, parts) || parts.Video is not { } video)
            {
                return;   // 已经交接给替身的那一枚不再接客
            }

            IReadOnlyList<AiVideoCard> siblings = parts.Siblings ?? new List<AiVideoCard>();
            HideGrowCard();
            _hoverCard = null;
            OnVideoOpenRequested(this, new AiVideoOpenArgs(video.Card, siblings));
        };

        root.PointerWheelChanged += (_, e) => HandOverWheel(parts, e);
        parts.SeekHost.PointerWheelChanged += (_, e) => HandOverWheel(parts, e);

        // 进度标尺只吃它那 14px：按下即定位、按住跟手，点它不冒到"进播放页"那一发
        parts.SeekHost.PointerPressed += (_, e) =>
        {
            parts.SeekHost.CapturePointer(e.Pointer);
            SeekGrowVideo(parts, e);
            e.Handled = true;
        };
        parts.SeekHost.PointerMoved += (_, e) =>
        {
            if (parts.SeekHost.PointerCaptures is { Count: > 0 })
            {
                SeekGrowVideo(parts, e);
                e.Handled = true;
            }
        };
        parts.SeekHost.PointerReleased += (_, e) =>
        {
            parts.SeekHost.ReleasePointerCapture(e.Pointer);
            HideSeekTip(parts);
            e.Handled = true;
        };
        parts.SeekHost.PointerCaptureLost += (_, _) => HideSeekTip(parts);
        parts.SeekHost.Tapped += (_, e) => e.Handled = true;
    }

    /// <summary>
    /// 浮层画在滚动面之外（GrowHost 是 ChatScroll 的兄弟），滚轮事件冒泡不到 ScrollViewer，
    /// 所以这一发手动转给对话。转完当场把浮层收掉：收缩照跑，而 GrowHost 一关命中测试，
    /// 下一发滚轮就落回底下的列表，走系统自己那套手感。
    /// </summary>
    private void HandOverWheel(GrowParts parts, PointerRoutedEventArgs e)
    {
        double delta = e.GetCurrentPoint(parts.Root).Properties.MouseWheelDelta *
            HoverGrowKit.WheelPixelsPerNotch / HoverGrowKit.WheelNotch;
        ChatScroll.ChangeView(null, Math.Max(0, ChatScroll.VerticalOffset - delta), null, disableAnimation: true);
        _growTimer?.Stop();
        _pendingGrow = null;
        _hoverCard = null;
        HideGrowCard();
        e.Handled = true;
    }

    private void SeekGrowVideo(GrowParts parts, PointerRoutedEventArgs e)
    {
        if (_growVideo is not { } video || parts.SeekHost.ActualWidth <= 0)
        {
            return;
        }

        double width = parts.SeekHost.ActualWidth;
        double x = Math.Clamp(e.GetCurrentPoint(parts.SeekHost).Position.X, 0, width);
        double ratio = x / width;
        video.Seek(ratio);
        parts.SeekBar.Value = ratio;
        UpdateSeekTip(parts, x, ratio, width);
    }

    /// <summary>拖动提示：这一格对应的时长；横向跟着指针，夹在标尺里别飘出去。量不到总长就不弹（免得报 0:00）。</summary>
    private void UpdateSeekTip(GrowParts parts, double x, double ratio, double width)
    {
        double total = _growVideo?.DurationSeconds ?? 0;
        if (!(total > 0))
        {
            return;
        }

        parts.SeekTipText.Text = SeekClock(total * ratio);
        parts.SeekTip.Visibility = Visibility.Visible;
        parts.SeekTip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double tipWidth = parts.SeekTip.DesiredSize.Width;
        if (parts.SeekTip.RenderTransform is TranslateTransform move)
        {
            move.X = Math.Clamp(x - tipWidth / 2, 0, Math.Max(0, width - tipWidth));
        }
    }

    private static void HideSeekTip(GrowParts parts)
    {
        parts.SeekTip.Visibility = Visibility.Collapsed;
    }

    /// <summary>拖动提示的时长口径：过 1 小时才带小时，其余 mm:ss。</summary>
    private static string SeekClock(double seconds)
    {
        int whole = (int)Math.Max(0, seconds);
        int hours = whole / 3600;
        int minutes = whole % 3600 / 60;
        int secs = whole % 60;
        return hours > 0 ? $"{hours}:{minutes:00}:{secs:00}" : $"{minutes:00}:{secs:00}";
    }

    /// <summary>浮层视频的播放进度：标尺跟着走。有进度说明真有画面，这一拍才把标尺露出来。</summary>
    private void OnGrowVideoProgress(object? sender, double ratio)
    {
        if (!_growShowing || _growClosing || _growParts is not { } parts)
        {
            return;
        }

        if (parts.SeekHost.Visibility != Visibility.Visible)
        {
            parts.SeekHost.Visibility = Visibility.Visible;
        }

        parts.SeekBar.Value = ratio;
    }

    /// <summary>
    /// 起播：AI 那条报文只给封面地址、不给播放直链，所以浮层要动就得现取一次详情
    /// （取回来按 id 记住，见 <see cref="AiViewModel.ResolvePlayAsync"/>）。地址比动画晚半拍是常态，
    /// 落源前先确认这一枚还浮着、且没被换成下一张；取不到就停在封面上，只是不动。
    /// </summary>
    private async Task StartGrowPlaybackAsync(GrowParts parts)
    {
        if (parts.Video is not { } video)
        {
            return;
        }

        string play = await ViewModel.ResolvePlayAsync(video.Card.AwemeId);
        if (play.Length == 0 || _growVideo is not { } control || !ReferenceEquals(_growParts, parts))
        {
            return;
        }

        control.Source = play;
    }

    /// <summary>
    /// 换卡时把当前这一枚原样交给替身去演收缩：缩放与标题撑开的高度都按当下的值接过去
    /// （读当下值必须在 Stop 之前 —— 一停手 HoldEnd 撒手，读到的就只是基准值）。
    /// 只留一枚替身：连换几张时，中间那发的收缩作废，由最新那发接管。
    /// </summary>
    private void RetireIntoGhost()
    {
        if (_growParts is not { } parts)
        {
            return;
        }

        double scaleNow = parts.Scale.ScaleX;
        double titleNow = parts.Title.Height;
        double restNow = parts.RestFill.Opacity;
        double highlightNow = parts.HighlightFill.Opacity;

        // 平移的当下值也必须在 Stop 之前读：一停手就撒回这一发动画起点的基准值，替身会跳一下
        double shiftNowX = parts.Shift.X;
        double shiftNowY = parts.Shift.Y;

        _growBoard?.Stop();
        _growBoard = null;

        if (_ghostParts is not null)
        {
            _ghostVersion++;
            _ghostBoard?.Stop();
            _ghostBoard = null;
            RemoveParts(_ghostParts);
        }

        // 播放器不留给替身：收缩这一秒演的是封面
        parts.VideoHost.Content = null;

        // 进度标尺与时长提示跟着收：收缩这一秒演的是封面，不该挂着一条停在半截的进度
        parts.SeekHost.Visibility = Visibility.Collapsed;
        HideSeekTip(parts);
        RestoreAnchor(parts);
        _ghostParts = parts;
        parts.StartScale = scaleNow;
        parts.StartTitle = titleNow;
        parts.StartRest = restNow;
        parts.StartHighlight = highlightNow;
        parts.StartShiftX = shiftNowX;
        parts.StartShiftY = shiftNowY;
        _growParts = null;
        _growShowing = false;
        GrowHost.IsHitTestVisible = false;
        CollapseParts(parts, ghost: true);
    }

    /// <summary>收起当前这一枚（不交接）：收缩那一秒它还在 GrowHost 里，只是不再吃指针。</summary>
    private void HideGrowCard()
    {
        if (_growParts is not { } parts)
        {
            return;
        }

        // 起点值必须在 Stop 之前一次读完：一停手 HoldEnd 撒手，读到的只是这一发动画起点的基准值
        //（缩放 1.0、标题收回位），收缩于是打成 1.0→1.0 —— 看着就是整张不往回收、愣一秒才消失。
        double scaleNow = parts.Scale.ScaleX;
        double titleNow = parts.Title.Height;
        double restNow = parts.RestFill.Opacity;
        double highlightNow = parts.HighlightFill.Opacity;
        double shiftNowX = parts.Shift.X;
        double shiftNowY = parts.Shift.Y;

        _growBoard?.Stop();
        _growBoard = null;
        parts.StartScale = scaleNow;
        parts.StartTitle = titleNow;
        parts.StartRest = restNow;
        parts.StartHighlight = highlightNow;
        parts.StartShiftX = shiftNowX;
        parts.StartShiftY = shiftNowY;
        parts.VideoHost.Content = null;
        parts.SeekHost.Visibility = Visibility.Collapsed;
        HideSeekTip(parts);
        RestoreAnchor(parts);
        _growShowing = false;
        _growClosing = true;
        GrowHost.IsHitTestVisible = false;
        CollapseParts(parts, ghost: false);
    }

    /// <summary>
    /// 展开：整层缩放 + 标题那一截撑到实测高（布局属性走 Dependent 那一支，样条关键帧吃不下布局属性）。
    /// 整层不参与透明度（浮层是实心卡片，淡入那一段会让底下的对话透上来），那一截也只长高度不淡入。
    /// </summary>
    private void AnimateGrow(GrowParts parts)
    {
        int version = ++_growVersion;
        var board = new Storyboard();

        parts.Scale.ScaleX = HoverGrowKit.CardRestScale;
        parts.Scale.ScaleY = HoverGrowKit.CardRestScale;

        foreach (string property in new[] { "ScaleX", "ScaleY" })
        {
            Timeline timeline = HoverGrowKit.Timeline(
                HoverGrowKit.CardRestScale, HoverGrowKit.CardScale, HoverGrowKit.GrowMilliseconds, 0, entering: true);
            Storyboard.SetTarget(timeline, parts.Scale);
            Storyboard.SetTargetProperty(timeline, property);
            board.Children.Add(timeline);
        }

        if (parts.FullTitle > parts.ClosedTitle)
        {
            Timeline open = HoverGrowKit.Dependent(
                parts.ClosedTitle, parts.FullTitle, HoverGrowKit.ExtraOpenMilliseconds, 0);
            Storyboard.SetTarget(open, parts.Title);
            Storyboard.SetTargetProperty(open, "Height");
            board.Children.Add(open);
        }

        // 锚卡被内容区某条边切掉时，边展开边把整张挪进可见区 —— 与缩放同一条曲线、同一个时长，
        // 第一帧仍是 0（贴着卡面）。变换属性是独立动画，不用 EnableDependentAnimation。
        foreach ((string axis, double from, double to) in
                 new[] { ("X", 0.0, parts.TargetShift.X), ("Y", 0.0, parts.TargetShift.Y) })
        {
            if (Math.Abs(to - from) <= 0.5)
            {
                continue;
            }

            Timeline slide = HoverGrowKit.Timeline(from, to, HoverGrowKit.GrowMilliseconds, 0, entering: true);
            Storyboard.SetTarget(slide, parts.Shift);
            Storyboard.SetTargetProperty(slide, axis);
            board.Children.Add(slide);
        }

        board.Completed += (_, _) =>
        {
            if (version != _growVersion || !ReferenceEquals(_growParts, parts))
            {
                return;
            }

            // 撑到位之后把高度钉成展开值（不还 Auto：短标题的 Auto 比卡面那一格小，一还盒子就往回缩）
            parts.Title.Height = parts.FullTitle;
            parts.RestFill.Opacity = 0;
            parts.HighlightFill.Opacity = 1;

            // 缩放基准值也钉到展开到位的那个数：动画值写在基准之上，现在写不动画面，但 HoldEnd 早晚要撒手，
            // 基准还停在 1.0 的话，任何一次 Stop（换卡、切页、滚动收手）都会让整张先跳回卡面大小。
            parts.Scale.ScaleX = HoverGrowKit.CardScale;
            parts.Scale.ScaleY = HoverGrowKit.CardScale;

            // 平移钉在展开到位的那一格：HoldEnd 撒手之后位置不变，收缩也从这里起算
            parts.Shift.X = parts.TargetShift.X;
            parts.Shift.Y = parts.TargetShift.Y;
        };

        _growBoard = board;
        board.Begin();
    }

    /// <summary>
    /// 收缩：整层缩回 1.0 与标题那一截落回卡面高度同时跑，高亮层淡出、常态层同时淡入
    /// —— 落地那一帧浮层就等于底下那张卡的常态，替身撤掉不会冒出色差。
    /// </summary>
    private void CollapseParts(GrowParts parts, bool ghost)
    {
        double fromScale = double.IsNaN(parts.StartScale) ? parts.Scale.ScaleX : parts.StartScale;
        double fromTitle = double.IsNaN(parts.StartTitle) ? parts.Title.Height : parts.StartTitle;
        double fromRest = parts.StartRest;
        double fromHighlight = parts.StartHighlight;
        double fromShiftX = double.IsNaN(parts.StartShiftX) ? parts.Shift.X : parts.StartShiftX;
        double fromShiftY = double.IsNaN(parts.StartShiftY) ? parts.Shift.Y : parts.StartShiftY;
        int version = ghost ? ++_ghostVersion : ++_growVersion;
        var board = new Storyboard();

        parts.Scale.ScaleX = fromScale;
        parts.Scale.ScaleY = fromScale;
        parts.Shift.X = fromShiftX;
        parts.Shift.Y = fromShiftY;

        foreach (string property in new[] { "ScaleX", "ScaleY" })
        {
            Timeline timeline = HoverGrowKit.Timeline(
                fromScale, HoverGrowKit.CardRestScale, HoverGrowKit.CollapseMilliseconds, 0, entering: false);
            Storyboard.SetTarget(timeline, parts.Scale);
            Storyboard.SetTargetProperty(timeline, property);
            board.Children.Add(timeline);
        }

        // 挪进来那一截跟着收缩一起回到卡面那一格（与缩放同一条曲线、同一个时长）
        foreach ((string axis, double from) in new[] { ("X", fromShiftX), ("Y", fromShiftY) })
        {
            if (Math.Abs(from) <= 0.5)
            {
                continue;
            }

            Timeline slide = HoverGrowKit.Timeline(
                from, 0, HoverGrowKit.CollapseMilliseconds, 0, entering: false);
            Storyboard.SetTarget(slide, parts.Shift);
            Storyboard.SetTargetProperty(slide, axis);
            board.Children.Add(slide);
        }

        if (!double.IsNaN(fromTitle) && fromTitle > parts.ClosedTitle)
        {
            Timeline close = HoverGrowKit.Dependent(
                fromTitle, parts.ClosedTitle, HoverGrowKit.ExtraOpenMilliseconds, 0);
            Storyboard.SetTarget(close, parts.Title);
            Storyboard.SetTargetProperty(close, "Height");
            board.Children.Add(close);
        }

        // 收回那一路的渐裁：与缩放同时长同曲线，落回卡面那一路把被列表切掉的那一截一并裁掉
        TranslateTransform? clip = ArmRetractClip(parts);
        if (clip is not null)
        {
            foreach ((string axis, double from) in new[] { ("X", clip.X), ("Y", clip.Y) })
            {
                if (Math.Abs(from) <= 0.5)
                {
                    continue;
                }

                Timeline cut = HoverGrowKit.Timeline(
                    from, 0, HoverGrowKit.CollapseMilliseconds, 0, entering: false);
                Storyboard.SetTarget(cut, clip);
                Storyboard.SetTargetProperty(cut, axis);
                board.Children.Add(cut);
            }
        }

        Timeline highlight = HoverGrowKit.Timeline(
            fromHighlight, 0, HoverGrowKit.CollapseMilliseconds, 0, entering: false);
        Storyboard.SetTarget(highlight, parts.HighlightFill);
        Storyboard.SetTargetProperty(highlight, "Opacity");
        board.Children.Add(highlight);

        Timeline rest = HoverGrowKit.Timeline(
            fromRest, 1, HoverGrowKit.CollapseMilliseconds, 0, entering: false);
        Storyboard.SetTarget(rest, parts.RestFill);
        Storyboard.SetTargetProperty(rest, "Opacity");
        board.Children.Add(rest);

        board.Completed += (_, _) =>
        {
            if (version != (ghost ? _ghostVersion : _growVersion))
            {
                return;   // 又换了一次卡：这一代的收尾不算，新的替身还在跑
            }

            if (ghost)
            {
                _ghostBoard = null;
                if (ReferenceEquals(_ghostParts, parts))
                {
                    _ghostParts = null;
                }
            }
            else
            {
                _growBoard = null;
                _growClosing = false;
            }

            RemoveParts(parts);
            CollapseHostWhenIdle();
        };

        if (ghost)
        {
            _ghostBoard = board;
        }
        else
        {
            _growBoard = board;
        }

        board.Begin();
    }

    /// <summary>把被浮卡压住的那枚卡面归位（浮层一撤，底下那张就得立刻回来，不然原地缺一格）。</summary>
    private static void RestoreAnchor(GrowParts parts)
    {
        if (parts.Anchor is { } card)
        {
            card.Opacity = 1;
        }
    }

    /// <summary>
    /// 给收回那一路装"渐裁"：浮层落回卡面时该被切掉的那一块装成 Clip（浮层本地坐标），返回要演回 0 的平移。
    /// 撤层那一帧浮层的可见区要与底下那张固态卡逐像素一致，否则被切掉的那一块会"少一下"。
    /// AI 这页的切来自两处：横向是那一排视频卡自己的横滚带、纵向是对话视口，所以视口取锚卡所有上层滚动器的交集。
    /// 展开那一路不装（浮层要能盖到列表之外）。
    /// </summary>
    private TranslateTransform? ArmRetractClip(GrowParts parts)
    {
        if (parts.Anchor is not { } card || card.ActualWidth <= 0 || card.ActualHeight <= 0 ||
            VisualTreeHelper.GetParent(parts.Root) is null)
        {
            parts.Root.Clip = null;
            return null;
        }

        Rect slot = new(Canvas.GetLeft(parts.Root), Canvas.GetTop(parts.Root), card.ActualWidth, card.ActualHeight);
        return HoverGrowKit.RetractClip(
            parts.Root, slot, HoverGrowKit.ListViewport(card, ContentHost), parts.Root.ActualWidth, parts.Root.ActualHeight);
    }

    private void RemoveParts(GrowParts parts)
    {
        if (ReferenceEquals(parts.VideoHost.Content, _growVideo))
        {
            parts.VideoHost.Content = null;
        }

        if (_growVideo is { } video && video.Source.Length > 0)
        {
            video.Source = string.Empty;
        }

        parts.Root.Visibility = Visibility.Collapsed;
        GrowHost.Children.Remove(parts.Root);
    }

    /// <summary>浮层与替身都收完了才关这一层：替身还在缩的时候先别把它切了。</summary>
    private void CollapseHostWhenIdle()
    {
        if (_growShowing || _growClosing || _ghostParts is not null)
        {
            return;
        }

        GrowHost.Visibility = Visibility.Collapsed;
        GrowHost.IsHitTestVisible = false;
    }

    /// <summary>不等收缩动画的硬切：换号、清对话、窗口改尺寸时屏上不许留旧那一发。</summary>
    private void CutGrow()
    {
        _growVersion++;
        _ghostVersion++;
        _growTimer?.Stop();
        _pendingGrow = null;
        _growBoard?.Stop();
        _growBoard = null;
        _ghostBoard?.Stop();
        _ghostBoard = null;

        if (_growParts is { } live)
        {
            RestoreAnchor(live);
            RemoveParts(live);
        }

        if (_ghostParts is { } ghost)
        {
            RemoveParts(ghost);
        }

        _growParts = null;
        _ghostParts = null;
        _growShowing = false;
        _growClosing = false;

        if (GrowHost is { } host)
        {
            host.Children.Clear();
            host.Visibility = Visibility.Collapsed;
            host.IsHitTestVisible = false;
        }
    }

    /// <summary>
    /// 对话滚动时给浮层与替身各补一次位，再把当前这一枚收掉：这两枚不在滚动面里，
    /// 列表一动框就停在旧坐标上，收缩会收成"飘在半空、落不回卡面"。
    /// </summary>
    private void FollowGrowOverlays()
    {
        if (_growParts is null && _ghostParts is null)
        {
            return;
        }

        if (_growParts is { } live)
        {
            PlaceParts(live);
        }

        if (_ghostParts is { } ghost)
        {
            PlaceParts(ghost);
        }

        if (_growParts is not null)
        {
            HideGrowCard();
        }
    }

    /// <summary>
    /// 一枚浮层要用到的件（按名字从浮卡那棵子树里取，名字是造卡那一手钉的）。
    /// 少任何一件都不浮 —— 浮半张比不浮更难看。
    /// </summary>
    private sealed class GrowParts
    {
        public required Grid Root { get; init; }
        public required ScaleTransform Scale { get; init; }

        /// <summary>整张浮层的平移（模板根 TransformGroup 的第二段）：锚卡被内容区某条边切掉时才非 0。</summary>
        public required TranslateTransform Shift { get; init; }
        public required FrameworkElement Cover { get; init; }
        public required TextBlock Title { get; init; }
        public required ContentPresenter VideoHost { get; init; }
        public required FrameworkElement RestFill { get; init; }
        public required FrameworkElement HighlightFill { get; init; }
        public required FrameworkElement SeekHost { get; init; }
        public required ProgressBar SeekBar { get; init; }
        public required FrameworkElement SeekTip { get; init; }
        public required TextBlock SeekTipText { get; init; }

        public FrameworkElement? Anchor { get; set; }
        public AiTurnVideo? Video { get; set; }
        public IReadOnlyList<AiVideoCard>? Siblings { get; set; }

        public double ClosedTitle { get; set; }
        public double FullTitle { get; set; }

        /// <summary>展开到位后整张要挪进可见区的量（第一帧是 0，卡片没被切到时也是 0）。</summary>
        public Point TargetShift { get; set; }

        /// <summary>交接/收起那几项的起点：读的是被停掉那一发的当下值（缩放的 NaN = 没读过，退回属性现值）。</summary>
        public double StartScale { get; set; } = double.NaN;
        public double StartTitle { get; set; } = double.NaN;
        public double StartRest { get; set; }
        public double StartHighlight { get; set; } = 1;

        /// <summary>收缩/交接那一拍的平移起点（NaN = 没读过，直接拿属性现值）。</summary>
        public double StartShiftX { get; set; } = double.NaN;
        public double StartShiftY { get; set; } = double.NaN;

        public static GrowParts? From(DependencyObject root)
        {
            if (root is not Grid grid ||
                HoverGrowKit.ScaleOf(grid) is not { } scale ||
                HoverGrowKit.ShiftOf(grid) is not { } shift ||
                HoverGrowKit.FindByName(grid, "GrowCover") is not { } cover ||
                HoverGrowKit.FindByName(grid, "GrowTitle") is not TextBlock title ||
                HoverGrowKit.FindByName(grid, "GrowVideoHost") is not ContentPresenter host ||
                HoverGrowKit.FindByName(grid, "GrowRestFill") is not { } rest ||
                HoverGrowKit.FindByName(grid, "GrowHighlight") is not { } highlight ||
                HoverGrowKit.FindByName(grid, "GrowSeekHost") is not { } seekHost ||
                HoverGrowKit.FindByName(seekHost, "GrowSeekBar") is not ProgressBar bar ||
                HoverGrowKit.FindByName(grid, "GrowSeekTip") is not { } seekTip ||
                HoverGrowKit.FindByName(seekTip, "GrowSeekTipText") is not TextBlock tipText)
            {
                return null;
            }

            return new GrowParts
            {
                Root = grid,
                Scale = scale,
                Shift = shift,
                Cover = cover,
                Title = title,
                VideoHost = host,
                RestFill = rest,
                HighlightFill = highlight,
                SeekHost = seekHost,
                SeekBar = bar,
                SeekTip = seekTip,
                SeekTipText = tipText,
            };
        }
    }
}
