using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.Foundation;
using WinDouYin.Controls;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>壳页给二级页的分类参数。</summary>
public sealed record LiveFeedArgs(LiveSection Section);

/// <summary>
/// 直播首页的二级内容页（一个分类一份账）。页面本身可能被缓存复用，也可能每次重建；
/// 行、分页指针、状态文案与滚动位置都在 <see cref="LiveSectionState"/> 上，换页不丢。
/// 悬停详情卡整套照精选页 <see cref="FeaturedFeedPage"/>：满 0.5 秒浮起、缩放 1.0↔1.16、
/// 原点在封面中心、位置永远取格子；换卡由替身演收缩，浮层上滚轮转给列表。
/// </summary>
public sealed partial class LiveFeedPage : Page, INotifyPropertyChanged
{
    private const double LoadMoreThreshold = 320;

    /// <summary>与 XAML 里两枚 UniformGridLayout 同值：骨架屏按视口算格数时照这份账。</summary>
    private const double CardMinWidth = 288;
    private const double CardMinHeight = 252;
    private const double CardColumnSpacing = 16;
    private const double CardRowSpacing = 16;

    // ===== 悬停详情卡（与精选页/音乐页同一套）=====
    // 满 0.5 秒浮详情卡；已经浮着一张时滑到邻卡只等 0.1 秒就换，旧的那一枚搬到 GrowGhost 上继续收缩。
    // 展开/收起只走缩放（原点在封面中心），位置永远取格子：第一帧必须与固态卡逐像素重合。
    // 卡面上没有的那块（标题/直播状态/在线人数/房间号/进入提示）包在 GrowExtra 里，第一帧收成 0 再撑到实测高度。
    private const double GrowCardScale = 1.16;
    private const double GrowCardRestScale = 1.0;
    private const int HoverGrowDelayMilliseconds = 500;
    private const int HoverGrowSwitchDelayMilliseconds = 100;
    private const int HoverGrowMilliseconds = 800;
    private const int HoverCollapseMilliseconds = 1000;

    /// <summary>GrowExtra 撑开/收回的时长：盒子涨到哪儿字就露到哪儿，不做淡入。</summary>
    private const int GrowExtraOpenMilliseconds = 420;

    /// <summary>封面上那几枚叠层（在线人数/底部渐隐/标题）打开时淡出的时长，与撑开同一档；
    /// 视频起播后封面保持干净，标题与人数都在下面的 GrowExtra 里有整份。</summary>
    private const int GrowCoverFadeMilliseconds = 420;

    /// <summary>打开时淡出的封面叠层。第一帧它们必须与固态卡上那几枚逐像素重合（悬停高亮/阴影都在这层之上）。</summary>
    private static readonly string[] GrowCoverOverlayNames = { "GrowViewerBadge", "GrowCoverFade", "GrowCoverTitle" };

    /// <summary>标准鼠标滚轮一格 = delta 120。</summary>
    private const int WheelNotch = 120;

    /// <summary>
    /// 浮层挪进窗口时离窗口四边留多少：**取 0 = 只在卡片真的被切掉时才动**（没被切的卡由
    /// <see cref="BiasOrigin"/> 把放大那一圈收在页内，平移正好是 0）。想让它离边留一点白，把这个数改大就行。
    /// </summary>
    private const double GrowEdgeInset = 0;

    /// <summary>这一发展开到位后，浮层要沿 X/Y 各挪多少才整张进窗口（卡片被列表某条边切掉时非 0）。</summary>
    private Point _growShift;

    /// <summary>在浮层上滚一格推多少像素。只有浮层亮着这一格走它 —— 收掉之后 GrowHost 关命中测试，
    /// 后面的滚轮就落回列表自己。</summary>
    private const double GrowWheelPixelsPerNotch = 120;

    /// <summary>展开时被"撑开"的那一截的名字：交接给替身时要按名字把当下的高度搬过去。</summary>
    private static readonly string[] GrowOpenNames = { "GrowExtra" };

    /// <summary>浮层封面上唯一那一枚直播预览：全页只此一份，模板里只摆 GrowVideoHost 占位。
    /// 替身用同一张模板，写进来就是换一次卡多起一枚播放器；关闭/换卡收源，替身那一秒演的是封面。
    /// 声音跟直播间那一路走（FollowLiveVolume）：右下角那枚声音开关切的是卡片自己的独立开关
    /// （LivePreviewSoundOn，不写 LiveVolume），出声时音量大小仍按直播那路；
    /// 宫格卡面/别的预览仍是一律静音（默认关）。</summary>
    private readonly LivePreviewControl _growVideo = new()
    {
        IsHitTestVisible = false,
        FollowLiveVolume = true,
    };

    /// <summary>浮层声音开关对 VM 的监听已挂（页面 Loaded 挂、Unloaded 解，不占常驻）。</summary>
    private bool _liveSoundHooked;

    /// <summary>声音按钮滑出/滑入的位移：静态基准藏在右缘内这一截（不越出卡沿），展开滑到 0 贴边亮相。</summary>
    private const double GrowSoundSlideOut = 8.0;

    private readonly DispatcherQueueTimer _hoverGrowTimer;
    private FrameworkElement? _hoveredCard;
    private FrameworkElement? _hoverGrowCard;
    private FrameworkElement? _growCard;

    /// <summary>这一发浮层动画（展开/收起共用，换卡时先停掉上一发）。</summary>
    private Storyboard? _growBoard;

    /// <summary>这一发里被撑开的那一截：Closed 是第一帧的高度，Full 是展开到位的高度。</summary>
    private readonly List<(FrameworkElement Element, string Name, double Closed, double Full)> _growOpenParts = new();

    /// <summary>换卡时旧浮层的替身：GrowFloat 被新卡占用，收缩这一动改打在 GrowGhost 上。</summary>
    private Storyboard? _ghostBoard;
    private int _ghostVersion;
    private FrameworkElement? _ghostCard;

    /// <summary>浮层现在是展开的（含弹出动画期间）。收起动画期间为 false，但 GrowHost 还亮着。</summary>
    private bool _growShowing;
    private bool _growClosing;
    private FrameworkElement? _growClosingCard;

    /// <summary>动画代次：收起的 Completed 只认自己那一代，别把刚展开的新卡又收掉。</summary>
    private int _growAnimVersion;

    /// <summary>被浮卡压住收透明的那枚卡面（收缩一开始先归位）。</summary>
    private UIElement? _growFace;

    private LiveSectionState _state = LiveViewModel.Shared.Current;
    private Storyboard? _skeletonPulse;
    private bool _skeletonActive;
    private bool _loaded;

    public LiveFeedPage()
    {
        InitializeComponent();

        // 开关在 MVVM 上：壳页改策略后重建子 Frame，新页面按新的 NavigationCacheMode 落地
        NavigationCacheMode = LiveViewModel.Shared.SectionCacheMode;
        _state.PropertyChanged += OnStateChanged;

        _hoverGrowTimer = DispatcherQueue.CreateTimer();
        _hoverGrowTimer.Interval = TimeSpan.FromMilliseconds(HoverGrowDelayMilliseconds);
        _hoverGrowTimer.IsRepeating = false;
        _hoverGrowTimer.Tick += OnHoverGrowTimerTick;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public LiveSectionState State
    {
        get => _state;
        private set
        {
            if (ReferenceEquals(_state, value))
            {
                return;
            }

            _state.PropertyChanged -= OnStateChanged;
            _state = value;
            _state.PropertyChanged += OnStateChanged;
            Raise();
            UpdateSkeleton();
        }
    }

    /// <summary>骨架屏的占位格子（模板不读内容，只用来撑出格子）；数量按视口现算。</summary>
    public ObservableCollection<int> SkeletonSlots { get; } = [0, 1, 2, 3, 4, 5, 6, 7];

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not LiveFeedArgs args)
        {
            return;
        }

        StopPageTransients();
        State = LiveViewModel.Shared.StateOf(args.Section);
        LiveViewModel.Shared.Select(args.Section);

        if (!State.LoadedOnce && !State.IsBusy)
        {
            _ = State.LoadAsync(refresh: true);
        }

        UpdateSkeleton();
        RestoreScrollSoon();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        SaveScroll();
        StopPageTransients();
        base.OnNavigatedFrom(e);
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        UpdateSkeleton();
        QueueSkeletonFit();
        RestoreScrollSoon();
        HookLiveSoundSettings();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        SaveScroll();
        StopPageTransients();
        UnhookLiveSoundSettings();
    }

    // ===== 浮层声音开关（封面右下角那枚）=====

    private static ViewModels.AppSettingsViewModel LiveSoundVM() =>
        ((App)Application.Current).ViewModel.AppSettingsVM;

    /// <summary>VM 的声音账一变（本页按钮、直播间、设置页都可能改）就摆一次图标：图标只认卡片自己的开关。</summary>
    private void OnLiveSoundSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModels.AppSettingsViewModel.LivePreviewSoundOn))
        {
            SyncLiveSoundIcon();
        }
    }

    private void HookLiveSoundSettings()
    {
        if (_liveSoundHooked)
        {
            return;
        }

        _liveSoundHooked = true;
        LiveSoundVM().PropertyChanged += OnLiveSoundSettingChanged;
    }

    private void UnhookLiveSoundSettings()
    {
        if (!_liveSoundHooked)
        {
            return;
        }

        _liveSoundHooked = false;
        LiveSoundVM().PropertyChanged -= OnLiveSoundSettingChanged;
    }

    /// <summary>图标口径：开 E767（Volume）、静音 E74F（Mute，与精选页浮层同一枚）。有声无声只认卡片自己的开关。</summary>
    private void SyncLiveSoundIcon()
    {
        if (FindByName(GrowFloat, "GrowSoundIcon") is FontIcon icon)
        {
            icon.Glyph = LiveSoundVM().LivePreviewSoundOn ? "\uE767" : "\uE74F";
        }
    }

    /// <summary>
    /// 点浮层右下角的声音开关：只切预览出不出声。写的是卡片自己的独立开关
    /// （LivePreviewSoundOn，随 settings.json 跨启动记住），<b>不写</b> LiveVolume——
    /// 直播间的音量条/静音钮不被卡片牵动；预览出声时的音量大小仍跟直播那路
    /// （直播间调音量，卡片跟着变）。Tapped 在这里截住，不冒到浮层那枚"点卡进观看页"。
    /// </summary>
    private void OnLiveSoundTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;

        ViewModels.AppSettingsViewModel vm = LiveSoundVM();
        vm.LivePreviewSoundOn = !vm.LivePreviewSoundOn;
    }

    /// <summary>壳页那颗刷新按钮：重取当前分类第一页并回到顶端。</summary>
    public async Task RefreshAsync()
    {
        await State.LoadAsync(refresh: true);
        FeedScroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void OnStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LiveSectionState.SkeletonVisibility))
        {
            UpdateSkeleton();
        }
    }

    /// <summary>
    /// 骨架屏的开合由代码摆（与精选页同一写法）：等第一页的那段空窗摆着，Rows 一到整层收掉。
    /// 心跳只在页面真挂上视觉树之后起——没挂上时 Begin 的 Storyboard 不会跑，白转一圈。
    /// </summary>
    private void UpdateSkeleton()
    {
        bool show = State.SkeletonVisibility == Visibility.Visible;
        SkeletonRepeater.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        if (show)
        {
            QueueSkeletonFit();
            if (_loaded && !_skeletonActive)
            {
                _skeletonActive = true;
                BeginSkeletonPulse();
            }
        }
        else
        {
            StopSkeletonPulse();
        }
    }

    private void BeginSkeletonPulse()
    {
        if (_skeletonPulse is null)
        {
            var fade = new DoubleAnimation
            {
                From = 0.55,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(800),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
            };
            Storyboard.SetTarget(fade, SkeletonRepeater);
            Storyboard.SetTargetProperty(fade, "Opacity");
            _skeletonPulse = new Storyboard();
            _skeletonPulse.Children.Add(fade);
        }

        _skeletonPulse.Begin();
    }

    private void StopSkeletonPulse()
    {
        if (!_skeletonActive)
        {
            return;
        }

        _skeletonActive = false;
        _skeletonPulse?.Stop();
        SkeletonRepeater.Opacity = 1;
    }

    /// <summary>
    /// 骨架屏铺满视口：列数与真宫格同一公式（宽 + 间距 ÷ 最小格宽 + 间距），
    /// 行数按视口高先估一遍，再真量一次 ExtentHeight 补到不再留白。
    /// 视口把 ScrollViewer 的内边距算在哪一侧不对外承诺，所以不靠猜——差多少补一行。
    /// </summary>
    private void QueueSkeletonFit() =>
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, FitSkeletonSlots);

    private void FitSkeletonSlots()
    {
        if (!_loaded || SkeletonRepeater.Visibility != Visibility.Visible)
        {
            return;
        }

        double width = LiveRepeater.ActualWidth;
        if (width <= 0)
        {
            width = FeedScroll.ViewportWidth > 48 ? FeedScroll.ViewportWidth - 48 : FeedScroll.ActualWidth - 48;
        }

        double viewport = FeedScroll.ViewportHeight > 0 ? FeedScroll.ViewportHeight : FeedScroll.ActualHeight;
        if (width <= 0 || viewport <= 0)
        {
            return;
        }

        int columns = Math.Max(1, (int)Math.Floor((width + CardColumnSpacing) / (CardMinWidth + CardColumnSpacing)));
        int rows = Math.Max(2, (int)Math.Ceiling(viewport / (CardMinHeight + CardRowSpacing)));
        SetSkeletonSlotCount(columns * rows);
        FeedScroll.UpdateLayout();

        for (int guard = 0; guard < 3 && FeedScroll.ExtentHeight + 1 < FeedScroll.ViewportHeight; guard++)
        {
            rows++;
            SetSkeletonSlotCount(columns * rows);
            FeedScroll.UpdateLayout();
        }
    }

    private void SetSkeletonSlotCount(int count)
    {
        count = Math.Max(1, count);
        while (SkeletonSlots.Count > count)
        {
            SkeletonSlots.RemoveAt(SkeletonSlots.Count - 1);
        }

        while (SkeletonSlots.Count < count)
        {
            SkeletonSlots.Add(SkeletonSlots.Count);
        }
    }

    private void OnFeedSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 窗口一动，浮着的详情卡就找不到北了（它是按被悬停那张卡的格子摆的）
        HideGrowCard();
        if (SkeletonRepeater.Visibility == Visibility.Visible)
        {
            QueueSkeletonFit();
        }
    }

    private void SaveScroll() => State.ScrollOffset = FeedScroll.VerticalOffset;

    private void RestoreScrollSoon()
    {
        double offset = State.ScrollOffset;
        if (offset <= 0)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() => FeedScroll.ChangeView(null, offset, null, disableAnimation: true));
    }

    private void OnFeedScrollChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        // 浮层与替身都不在滚动面里：列表一动就补一次位，收缩的那一秒才跟着卡片走，不会收在半空。
        RepositionGrowOverlays();
        ClearHoveredCard();

        if (State.Rows.Count == 0 || !State.HasMore || State.IsBusy)
        {
            return;
        }

        if (FeedScroll.VerticalOffset + FeedScroll.ViewportHeight < FeedScroll.ExtentHeight - LoadMoreThreshold)
        {
            return;
        }

        _ = State.LoadMoreAsync();
    }

    private async void OnRetryClick(object sender, RoutedEventArgs e)
    {
        await State.LoadAsync(refresh: true);
        FeedScroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void OnCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LiveRoomRow row })
        {
            return;
        }

        // 观看页归壳页开到主 ContentFrame 上：开在子 Frame 里的话顶栏的返回键不会亮
        LiveViewModel.Shared.RequestOpenRoom(row.Room);
    }

    // ===== 悬停详情卡（照精选页 FeaturedFeedPage 逐项移植）=====

    private void OnCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement root)
        {
            return;
        }

        // 进来时浮层是不是已经展开着（或正在收起）—— 决定这次等待是 0.1 秒还是满 0.5 秒
        FrameworkElement? lastGrowCard = _growCard ?? _growClosingCard;
        bool wasGrown = (_growShowing || _growClosing) && !ReferenceEquals(lastGrowCard, root);

        // 同时只留一张悬停卡；上一张的 PointerExited 万一没来，这里兜掉
        if (!ReferenceEquals(_hoveredCard, root))
        {
            ClearHoveredCard();
        }

        _hoveredCard = root;

        if (RowOf(root) is null)
        {
            return;
        }

        _hoverGrowCard = root;
        _hoverGrowTimer.Stop();
        _hoverGrowTimer.Interval = TimeSpan.FromMilliseconds(
            wasGrown ? HoverGrowSwitchDelayMilliseconds : HoverGrowDelayMilliseconds);
        _hoverGrowTimer.Start();
    }

    private void OnCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement root)
        {
            bool current = ReferenceEquals(_hoveredCard, root);
            if (current)
            {
                _hoveredCard = null;
            }

            CancelPendingGrow(root);
        }
    }

    /// <summary>收掉当前悬停的卡：滚动、导航时 PointerExited 未必来；悬停态与浮卡一起归位。</summary>
    private void ClearHoveredCard()
    {
        CancelPendingGrow();
        HideGrowCard();
        _hoveredCard = null;
    }

    /// <summary>
    /// 元素 → 行。模板根把这一行的数据对象挂在 <c>Tag</c> 上（<c>Tag="{x:Bind}"</c>），
    /// 从任意后代往上找第一枚挂着的就行。
    /// </summary>
    private static LiveRoomRow? RowOf(FrameworkElement? element)
    {
        for (FrameworkElement? node = element; node is not null; node = VisualTreeHelper.GetParent(node) as FrameworkElement)
        {
            if (node.Tag is LiveRoomRow row)
            {
                return row;
            }
        }

        return null;
    }

    /// <summary>撤掉还没到点的浮起等待：等待期内离开、滚动、导航都走到这里。</summary>
    private void CancelPendingGrow(FrameworkElement? card = null)
    {
        if (_hoverGrowCard is null || (card is not null && !ReferenceEquals(_hoverGrowCard, card)))
        {
            return;
        }

        _hoverGrowTimer.Stop();
        _hoverGrowCard = null;
    }

    /// <summary>悬停等待到点：把详情卡浮到列表之上。</summary>
    private void OnHoverGrowTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (_hoverGrowCard is not { } card || !ReferenceEquals(_hoveredCard, card))
        {
            _hoverGrowCard = null;
            return;
        }

        _hoverGrowCard = null;
        if (RowOf(card) is { } row)
        {
            ShowGrowCard(card, row);
        }
    }

    /// <summary>
    /// 浮详情卡：框就压在被悬停那枚卡的格子上（等大、同位，第一帧与固态卡逐像素重合），画在 GrowHost 这一层——
    /// 盖得住邻卡，也不会被 ScrollViewer 的视口切掉。缩放原点在封面中心，长出去的是下面与两侧；
    /// 整页塞不下时把原点偏到有空间的那一侧（<see cref="BiasOrigin"/>），位置一动不动。
    /// </summary>
    private void ShowGrowCard(FrameworkElement card, LiveRoomRow row)
    {
        if (card.ActualWidth <= 0 || card.ActualHeight <= 0)
        {
            MfLog.Write("app: 直播浮卡早退 · 卡尺寸为 0");
            return;
        }

        MfLog.Write($"app: 直播浮卡展示 {row.WebRid} · {card.ActualWidth:F0}x{card.ActualHeight:F0}");

        // 先收掉上一发的直播源：控件搬进新树时会再走一次 Loaded，Loaded 那拍只要源还在就会把
        // 旧流重连一遍；这里先收空，Loaded 落空，新源在下面注入之后才给。
        _growVideo.Source = string.Empty;

        // 同一张卡已经展开着（浮层本来就该是"封面叠层淡掉"的终态）；其余场合模板树可能是复用的，
        // 那几枚的基准值还停在上一发落点，不先归位，第一帧就与固态卡对不上。
        bool reopening = _growShowing && ReferenceEquals(_growCard, card);

        // 上一张还浮着（或正在缩）：先把它交接给替身去演收缩，这一枚才腾出来装新卡。
        // 交接必须在改 Content / 摆缩放之前 —— 它读的就是这一枚当下的值。
        FrameworkElement? liveCard = _growCard ?? _growClosingCard;
        if ((_growShowing || _growClosing) && liveCard is not null && !ReferenceEquals(liveCard, card))
        {
            RetireIntoGhost();
        }
        else
        {
            // 同一张卡重浮（或上一发已经收完）：动画先撒手，否则量到的是上一张撑到一半的高度
            _growBoard?.Stop();
            _growBoard = null;
        }

        // 上一张撑开的高度先撒手，这一张的满高度才量得准
        foreach (var stale in _growOpenParts)
        {
            stale.Element.Height = double.NaN;
        }

        _growOpenParts.Clear();

        // Content 一换，上一张的模板树被顶掉：控件不在树里了（Unloaded 收过一遍，源已空），再注进新树
        GrowFloat.Content = row;
        GrowFloat.Width = card.ActualWidth;

        if (!reopening)
        {
            ResetGrowCoverOverlays(GrowFloat);
        }

        // 模板树会被复用：上一张量完之后 GrowExtra 被钉在它当时的高度上。不先撒手，这一张量到的还是那个数。
        if (FindByName(GrowFloat, "GrowExtra") is { } reusedExtra)
        {
            reusedExtra.Height = double.NaN;
        }

        // 先把缩放摆回"还没弹出来"再显示，免得露一帧上一发的终态。
        // 整层的透明度不参与动画（浮层必须是实心的），多出来的那一截只长高度。
        if (HoverGrowKit.ScaleOf(GrowFloat) is { } rest)
        {
            rest.ScaleX = GrowCardRestScale;
            rest.ScaleY = GrowCardRestScale;
        }

        // 平移也归零：上一发被列表切掉才挪进窗口的，这一发的第一帧仍要贴在自己那张卡面上
        if (HoverGrowKit.ShiftOf(GrowFloat) is { } restShift)
        {
            restShift.X = 0;
            restShift.Y = 0;
        }

        // 展开那一路不裁：浮层要能盖到列表之外（这正是平移换来的能力）。裁只在收回那一路装上去。
        GrowFloat.Clip = null;

        GrowHost.Visibility = Visibility.Visible;
        GrowFloat.UpdateLayout();

        // 浮层打开的那一眼 = 悬停高亮：常态层收起、高亮层满上。复用到一半的模板树基准值可能还停在
        // 上一发落点，这里先钉回去。
        var (restFill, highlightFill) = GrowFills(GrowFloat);
        if (restFill is not null)
        {
            restFill.Opacity = 0;
        }

        if (highlightFill is not null)
        {
            highlightFill.Opacity = 1;
        }

        // 浮层封面与固态卡封面等高等宽：第一帧才逐像素重合（卡高 252 = 封面行 190 + 信息行 60 + 描边 2，
        // 封面 Border 自身高 186，上面的 4 是它的 Margin）。
        if (FindByName(GrowFloat, "GrowCover") is FrameworkElement growCover)
        {
            growCover.Height =
                FindByName(card, "CardCover") is FrameworkElement cardCover && cardCover.ActualHeight > 0
                    ? cardCover.ActualHeight
                    : Math.Max(80, card.ActualHeight - 66);
        }

        GrowFloat.UpdateLayout();

        // 浮层打开即起播：把那一枚直播预览注进这棵新树的占位，源落到这一行宫格条目里的
        // H.264 预览档（主 HLS 常是 H.265，没解码器时只有声音、视频面不出画）。
        // 没有可播地址的就让它停着，封面照旧。
        if (FindByName(GrowFloat, "GrowVideoHost") is ContentPresenter videoHost)
        {
            videoHost.Content = _growVideo;
        }
        else
        {
            MfLog.Write("app: 直播预览占位没找到");
        }

        // 主地址常是 H.265；预览取回包里那档 H.264 转码，没装 HEVC 解码也能出画面
        string previewUrl = row.Room.PreviewHlsUrl.Length > 0 ? row.Room.PreviewHlsUrl : row.Room.HlsUrl;
        bool playable = row.Room.IsPlayable && previewUrl.Length > 0;

        // 声音开关的图标按当下那枚 LiveVolume 摆（模板树刚建好，XAML 里是写死的开态，
        // 直播间那边若是静音档，这里不补一拍图标就是错的）
        SyncLiveSoundIcon();

        _growVideo.Source = playable ? previewUrl : string.Empty;
        MfLog.Write($"app: 直播预览源 · playable={playable} · h264={row.Room.PreviewHlsUrl.Length} · hls={row.Room.HlsUrl.Length}");

        // 展开到位比卡面多的那一截先量出来：在线人数/进入提示这一行（第一帧收成 0）。
        if (FindByName(GrowFloat, "GrowExtra") is { } extraBlock && extraBlock.ActualHeight > 0)
        {
            _growOpenParts.Add((extraBlock, "GrowExtra", 0, extraBlock.ActualHeight));
        }

        GrowFloat.UpdateLayout();   // 钉过封面高再排一次：下面的分账与缩放原点都按展开到位的尺寸算

        double width = GrowFloat.ActualWidth;
        double height = GrowFloat.ActualHeight;   // 撑到位之后的盒子高度

        // 缩放原点：理想值在封面中心（封面钉住、只有下面与两侧长出去）
        Point ideal = CoverCenterOrigin(height);
        Rect slot = card.TransformToVisual(PreviewHost)
            .TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));

        // 位置永远取格子；放大塞不进整页时把原点往有地方的那一侧偏，位置不动
        Point origin = BiasOrigin(ideal, slot, width, height);
        GrowFloat.RenderTransformOrigin = origin;
        Canvas.SetLeft(GrowFloat, slot.X);
        Canvas.SetTop(GrowFloat, slot.Y);

        // 第一帧仍压在卡面上；卡片被列表某条边切掉一截时，展开到位会有一截露到窗口外，
        // 这里把"要挪多少"记下来，由展开动画顺带把整张浮层挪进窗口（收起再挪回卡面）。
        _growShift = HoverGrowKit.SlideShift(slot, width, height, origin, GrowPageBounds(), GrowCardScale, GrowEdgeInset);
        if (Math.Abs(_growShift.X) > 0.5 || Math.Abs(_growShift.Y) > 0.5)
        {
            MfLog.Write($"app: 直播浮层被切补位 格子={slot.X:F0},{slot.Y:F0} 满高={height:F0} 平移={_growShift.X:F0},{_growShift.Y:F0}");
        }

        // 第一帧：把多出来那一截收回去 —— 盒子正好等于卡面。随后由 AnimateGrowFloat 撑到 Full。
        foreach (var part in _growOpenParts)
        {
            part.Element.Height = part.Closed;
        }

        _growCard = card;
        _growShowing = true;
        _growClosing = false;
        _growClosingCard = null;
        GrowHost.IsHitTestVisible = true;
        AnimateGrowFloat(show: true);

        // 原本那一层收掉：浮卡压在它上面又比它大，两层一起画就是重影。
        // 只收卡面 Button，不收带指针处理的模板根 —— 根一 Opacity=0 就退出命中测试，悬停链当场断。
        _growFace = FindByName(card, "CardFace");
        if (_growFace is { } face)
        {
            face.Opacity = 0;
        }
    }

    /// <summary>
    /// 换卡时把当前这一枚浮层原样交接给 <c>GrowGhost</c>，让旧的那张把收缩演完：缩放与撑开的那一截
    /// 都按当下的值接过去。读当下值必须在停动画之前 —— 一停手 HoldEnd 撒手，读到的就只是基准值了。
    /// 只留一枚替身：连换几张时，中间那发的收缩作废，由最新那发接管。
    /// </summary>
    private void RetireIntoGhost()
    {
        if (HoverGrowKit.ScaleOf(GrowFloat) is not { } live)
        {
            return;
        }

        double currentScale = live.ScaleX;

        // 平移的当下值同样要在 Stop 之前读 —— 一停手就撒回这一发动画起点的基准值，读到的是"开始挪在哪"，
        // 不是"挪到一半在哪"。
        Point currentShift = HoverGrowKit.ShiftOf(GrowFloat) is { } liveShift
            ? new Point(liveShift.X, liveShift.Y)
            : default;

        // 按名字交接：撑到一半的那一截与两层底，此刻的值都是动画值，必须在 Stop 之前读完
        var openHandoff = GrowOpenNames
            .Select(name => (Name: name, Element: FindByName(GrowFloat, name)))
            .Select(item => (item.Name, Height: item.Element?.Height ?? double.NaN))
            .ToList();

        var (liveRest, liveHighlight) = GrowFills(GrowFloat);
        double restNow = liveRest?.Opacity ?? 1;
        double highlightNow = liveHighlight?.Opacity ?? 0;

        // 封面叠层同理：淡到一半换卡的，替身接着那半个透明度淡回
        var overlayHandoff = GrowCoverOverlayNames
            .Select(name => (Name: name, Opacity: FindByName(GrowFloat, name)?.Opacity ?? 1.0))
            .ToList();

        // 右下角声音开关按当下交接：亮到哪儿、滑到哪儿，替身接着演完
        var soundBadgeLive = FindByName(GrowFloat, "GrowSoundBadge");
        var soundShiftLive = soundBadgeLive?.RenderTransform as TranslateTransform;
        double soundOpacityNow = soundBadgeLive?.Opacity ?? 0;
        double soundShiftNow = soundShiftLive?.X ?? 0;

        _growBoard?.Stop();
        _growBoard = null;

        // 上一发替身还缩着的话先撒手 —— 它的 HoldEnd 会把下面写进去的基准值全压住
        _ghostBoard?.Stop();
        _ghostBoard = null;

        GrowGhost.Content = GrowFloat.Content;
        GrowGhost.Width = GrowFloat.Width;
        Canvas.SetLeft(GrowGhost, Canvas.GetLeft(GrowFloat));
        Canvas.SetTop(GrowGhost, Canvas.GetTop(GrowFloat));
        GrowGhost.RenderTransformOrigin = GrowFloat.RenderTransformOrigin;
        _ghostCard = _growCard ?? _growClosingCard;   // 替身跟着这张卡走（滚动时补位置用）
        if (HoverGrowKit.ScaleOf(GrowGhost) is not { } ghost)
        {
            return;   // 模板根上带着缩放，走不到这条
        }

        ghost.ScaleX = currentScale;
        ghost.ScaleY = currentScale;

        // 平移也照当下接过：替身从同一个位置接着演，收缩结束落回卡面那一格
        TranslateTransform? ghostShift = HoverGrowKit.ShiftOf(GrowGhost);
        if (ghostShift is not null)
        {
            ghostShift.X = currentShift.X;
            ghostShift.Y = currentShift.Y;
        }
        GrowGhost.Visibility = Visibility.Visible;
        GrowGhost.UpdateLayout();

        // 替身的封面高按浮层当下那一份抄（模板默认 186 只对标准卡生效，这里以实物为准）
        if (FindByName(GrowGhost, "GrowCover") is FrameworkElement ghostCover
            && FindByName(GrowFloat, "GrowCover") is FrameworkElement liveCover)
        {
            ghostCover.Height = liveCover.Height;
            GrowGhost.UpdateLayout();
        }

        // 撑到一半就换卡：那一半接着收，别一搬就整块撑满（NaN = 本来就没撑开过，交给自动）
        foreach (var part in openHandoff)
        {
            if (!double.IsNaN(part.Height) && FindByName(GrowGhost, part.Name) is { } openedTarget)
            {
                openedTarget.Height = part.Height;
            }
        }

        // 替身也要把撑开的那块收回去：哪些截要收、收到哪，照被交接那一发的账（元素换成替身这一枚的）
        var ghostOpenParts = new List<(FrameworkElement Element, double Closed)>();
        foreach (var part in _growOpenParts)
        {
            if (FindByName(GrowGhost, part.Name) is { } target)
            {
                ghostOpenParts.Add((target, part.Closed));
            }
        }

        var (ghostRest, ghostHighlight) = GrowFills(GrowGhost);
        if (ghostRest is not null)
        {
            ghostRest.Opacity = restNow;
        }

        if (ghostHighlight is not null)
        {
            ghostHighlight.Opacity = highlightNow;
        }

        // 替身的封面叠层先钉在被交接那一刻的透明度上，再从那里淡回 1
        var ghostOverlays = new List<(FrameworkElement Element, double From)>();
        foreach (var overlay in overlayHandoff)
        {
            if (FindByName(GrowGhost, overlay.Name) is { } target)
            {
                target.Opacity = overlay.Opacity;
                ghostOverlays.Add((target, overlay.Opacity));
            }
        }

        // 右下角声音开关钉在被交接那一刻的值上（Content 是同一棵树，元素就是原来那枚，
        // 这里钉的是"Stop 撒手之后"的基准值），替身接着演：滑回右缘内、隐掉
        var ghostSoundBadge = FindByName(GrowGhost, "GrowSoundBadge");
        var ghostSoundShift = ghostSoundBadge?.RenderTransform as TranslateTransform;
        if (ghostSoundBadge is not null)
        {
            ghostSoundBadge.Opacity = soundOpacityNow;
        }

        if (ghostSoundShift is not null)
        {
            ghostSoundShift.X = soundShiftNow;
        }

        // 替身也要渐裁：交接的那些高度都钉完了，先排一次再量当下这一格（量早了会把起点算小，裁口一上来就露）
        GrowGhost.UpdateLayout();
        TranslateTransform? ghostClip = ArmRetractClip(GrowGhost, _ghostCard);

        int version = ++_ghostVersion;
        var board = new Storyboard();

        foreach (string property in new[] { "ScaleX", "ScaleY" })
        {
            Timeline timeline = GrowTimeline(
                currentScale, GrowCardRestScale, HoverCollapseMilliseconds, 0, entering: false);
            Storyboard.SetTarget(timeline, ghost);
            Storyboard.SetTargetProperty(timeline, property);
            board.Children.Add(timeline);
        }

        // 替身那一发也带渐裁：与浮层本体同一口径，收缩到位就只剩卡面露得出的那一块
        if (ghostClip is not null)
        {
            foreach ((string axis, double from) in new[] { ("X", ghostClip.X), ("Y", ghostClip.Y) })
            {
                if (Math.Abs(from) <= 0.5)
                {
                    continue;
                }

                Timeline cut = GrowTimeline(from, 0, HoverCollapseMilliseconds, 0, entering: false);
                Storyboard.SetTarget(cut, ghostClip);
                Storyboard.SetTargetProperty(cut, axis);
                board.Children.Add(cut);
            }
        }

        // 平移那一路跟着收缩一起落回 0（与缩放同一条曲线、同一个时长）：卡片是被切掉才挪进来的，
        // 收回去的终点还是它自己那一格
        if (ghostShift is not null)
        {
            foreach ((string axis, double from) in new[] { ("X", currentShift.X), ("Y", currentShift.Y) })
            {
                if (Math.Abs(from) <= 0.5)
                {
                    continue;
                }

                Timeline slide = GrowTimeline(from, 0, HoverCollapseMilliseconds, 0, entering: false);
                Storyboard.SetTarget(slide, ghostShift);
                Storyboard.SetTargetProperty(slide, axis);
                board.Children.Add(slide);
            }
        }

        AddGrowRetract(board, ghostOpenParts);
        AddGrowFillFade(board, ghostRest, ghostHighlight, restNow, highlightNow);

        // 替身的封面叠层淡回：与整层缩小同时跑
        foreach (var overlay in ghostOverlays)
        {
            Timeline fade = new DoubleAnimation
            {
                From = overlay.From,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(GrowCoverFadeMilliseconds),
            };
            Storyboard.SetTarget(fade, overlay.Element);
            Storyboard.SetTargetProperty(fade, "Opacity");
            board.Children.Add(fade);
        }

        // 右下角声音开关：替身把"被挤出右缘"演完（与叠层淡回同拍、同一条收缩曲线）
        if (ghostSoundBadge is not null)
        {
            Timeline appear = new DoubleAnimation
            {
                From = soundOpacityNow,
                To = 0.0,
                Duration = TimeSpan.FromMilliseconds(GrowCoverFadeMilliseconds),
            };
            Storyboard.SetTarget(appear, ghostSoundBadge);
            Storyboard.SetTargetProperty(appear, "Opacity");
            board.Children.Add(appear);
        }

        if (ghostSoundShift is not null && Math.Abs(GrowSoundSlideOut - soundShiftNow) > 0.5)
        {
            Timeline slide = GrowTimeline(soundShiftNow, GrowSoundSlideOut, GrowCoverFadeMilliseconds, 0, entering: false);
            Storyboard.SetTarget(slide, ghostSoundShift);
            Storyboard.SetTargetProperty(slide, "X");
            board.Children.Add(slide);
        }

        board.Completed += (_, _) =>
        {
            if (version != _ghostVersion)
            {
                return;   // 又换了一次卡：这一代的收尾不算，新的替身还在跑
            }

            _ghostBoard = null;
            _ghostCard = null;
            ghost.ScaleX = GrowCardRestScale;
            ghost.ScaleY = GrowCardRestScale;

            // 平移钉回 0：替身落在卡面那一格；下一发交接若不带平移，基准值也是干净的
            if (ghostShift is not null)
            {
                ghostShift.X = 0;
                ghostShift.Y = 0;
            }

            foreach (var part in ghostOpenParts)
            {
                part.Element.Height = part.Closed;   // 钉在收回后的位置，下次撒手不闪回
            }

            if (ghostRest is not null)
            {
                ghostRest.Opacity = 1;
            }

            if (ghostHighlight is not null)
            {
                ghostHighlight.Opacity = 0;
            }

            // 叠层钉回 1：这枚替身下次被交接重用时，基准值才是干净的
            foreach (var overlay in ghostOverlays)
            {
                overlay.Element.Opacity = 1;
            }

            // 声音开关钉回静态：收没了、藏回右缘内（下次交接重用时基准才干净）
            if (ghostSoundBadge is not null)
            {
                ghostSoundBadge.Opacity = 0;
            }

            if (ghostSoundShift is not null)
            {
                ghostSoundShift.X = GrowSoundSlideOut;
            }

            GrowGhost.Clip = null;   // 裁框摘掉：下一次交接重用时别把上一张的切口压在下一张上
            GrowGhost.Visibility = Visibility.Collapsed;
            CollapseGrowHostWhenIdle();
        };

        _ghostBoard = board;
        board.Begin();
    }

    /// <summary>浮层与替身都收完了才关这一层：替身还在缩的时候先别把它切了。</summary>
    private void CollapseGrowHostWhenIdle()
    {
        if (_growShowing || _growClosing || GrowGhost.Visibility == Visibility.Visible)
        {
            return;
        }

        GrowHost.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 把浮层与正在收缩的替身各自按那张卡的当下格子重摆一次。
    /// 这两枚画在列表之外、不参与滚动：列表一动，框还停在旧坐标上，收缩就收成了"飘在半空、落不回卡面"。
    /// </summary>
    private void RepositionGrowOverlays()
    {
        PlaceGrowOverlay(GrowFloat, _growCard ?? _growClosingCard);
        PlaceGrowOverlay(GrowGhost, _ghostCard);
    }

    /// <summary>
    /// 给收回那一路装"渐裁"：把浮层落回卡面时该被列表切到的那一块装成 Clip，返回要演回 0 的那枚平移。
    /// 撤层那一帧浮层的可见区要与底下那张固态卡逐像素一致，否则被切掉的那一块会"少一下"。
    /// 卡没被切、或同一根轴两头都被切（一枚刚性平移演不出两条边各自的量），就返回 null 退回不裁。
    /// </summary>
    private TranslateTransform? ArmRetractClip(ContentPresenter presenter, FrameworkElement? card)
    {
        if (card is null || card.ActualWidth <= 0 || card.ActualHeight <= 0)
        {
            presenter.Clip = null;
            return null;
        }

        Rect slot = new(Canvas.GetLeft(presenter), Canvas.GetTop(presenter), card.ActualWidth, card.ActualHeight);
        return HoverGrowKit.RetractClip(
            presenter, slot, HoverGrowKit.ListViewport(card, PreviewHost), presenter.ActualWidth, presenter.ActualHeight);
    }

    private void PlaceGrowOverlay(ContentPresenter presenter, FrameworkElement? card)
    {
        // 卡片已经不在树上（换批、换分类把元素收走了）就别再量它：TransformToVisual 会抛
        if (card is null || card.ActualWidth <= 0 || VisualTreeHelper.GetParent(card) is null)
        {
            return;
        }

        Rect slot = card.TransformToVisual(PreviewHost)
            .TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));
        Canvas.SetLeft(presenter, slot.X);
        Canvas.SetTop(presenter, slot.Y);

        // 浮层还停着（没有动画在跑）时，卡片滚进/滚出视口会改变"要不要挪"：
        // 按新格子重算一次平移，别让它停在上一发的偏置上。收缩/展开那一路交给动画，不去抢。
        if (ReferenceEquals(presenter, GrowFloat) && _growBoard is null &&
            GrowFloat.ActualHeight > 0 && HoverGrowKit.ShiftOf(GrowFloat) is { } shift)
        {
            _growShift = HoverGrowKit.SlideShift(
                slot, GrowFloat.ActualWidth, GrowFloat.ActualHeight, GrowFloat.RenderTransformOrigin,
                GrowPageBounds(), GrowCardScale, GrowEdgeInset);
            shift.X = _growShift.X;
            shift.Y = _growShift.Y;
        }
    }

    /// <summary>换号这种"整页瞬态作废"的场合：替身直接切掉，不等它演完收缩。</summary>
    private void ResetGrowGhost()
    {
        _ghostVersion++;
        _ghostBoard?.Stop();
        _ghostBoard = null;
        _ghostCard = null;
        GrowGhost.Clip = null;
        GrowGhost.Visibility = Visibility.Collapsed;
        if (HoverGrowKit.ScaleOf(GrowGhost) is { } scale)
        {
            scale.ScaleX = GrowCardRestScale;
            scale.ScaleY = GrowCardRestScale;
        }

        if (HoverGrowKit.ShiftOf(GrowGhost) is { } shift)
        {
            shift.X = 0;
            shift.Y = 0;
        }
    }

    private void HideGrowCard()
    {
        FrameworkElement? source = _growCard;
        if (source is null && !_growShowing)
        {
            return;   // 没浮着、也没在收：什么都不用做
        }

        _growCard = null;

        // 收缩一开始就把直播源收掉：换卡交接那条路控件离树 Unloaded 也停在这一拍，两边同口径 ——
        // 收缩这一秒演的是封面。不停它，收完之后 Content 还留在树里，直播就在看不见的地方接着跑。
        _growVideo.Source = string.Empty;

        if (_growFace is { } face)
        {
            face.Opacity = 1;   // 被浮卡压住的那一层先归位，让下面的卡在收缩动画里就回来
        }

        _growFace = null;
        _growShowing = false;
        _growClosing = true;
        _growClosingCard = source;

        // 收缩这一秒里这一层还在，先关掉命中测试，别让它挡着指针进底下的卡
        GrowHost.IsHitTestVisible = false;
        AnimateGrowFloat(show: false);
    }

    /// <summary>
    /// 指针离开浮卡。被压住的那一层是透明的、收不到自己的 PointerExited，
    /// 所以悬停态得在这条路上一起收掉。
    /// </summary>
    private void OnGrowCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        FrameworkElement? source = _growCard;
        HideGrowCard();
        if (source is not null && ReferenceEquals(_hoveredCard, source))
        {
            ClearHoveredCard();
        }
    }

    private void OnGrowCardTapped(object sender, TappedRoutedEventArgs e)
    {
        if (GrowFloat.Content is not LiveRoomRow row)
        {
            return;
        }

        HideGrowCard();
        ClearHoveredCard();
        LiveViewModel.Shared.RequestOpenRoom(row.Room);
    }

    /// <summary>
    /// 浮在卡上滚滚轮：浮层画在列表之外（GrowHost 是 ScrollViewer 的兄弟），滚轮事件冒泡不到 ScrollViewer，
    /// 所以这一发要手动转给列表 —— 一格（标准 delta 120）推 <see cref="GrowWheelPixelsPerNotch"/> 像素。
    /// 转完当场把浮层收掉（一滚就收）：收缩动画照跑，而 GrowHost 一关命中测试，
    /// 下一发滚轮就落回底下的列表，走系统自己那套手感。
    /// </summary>
    private void OnGrowFloatWheel(object sender, PointerRoutedEventArgs e)
    {
        double delta = e.GetCurrentPoint(GrowFloat).Properties.MouseWheelDelta * GrowWheelPixelsPerNotch / WheelNotch;
        double target = FeedScroll.VerticalOffset - delta;

        // ChangeView 自己会按 ExtentHeight 夹，这里只兜住负数（往上滚到头）
        FeedScroll.ChangeView(null, Math.Max(0, target), null, true);
        ClearHoveredCard();
        e.Handled = true;
    }

    /// <summary>
    /// 浮层的展开/收缩动画：缩放 <see cref="GrowCardRestScale"/> ↔ <see cref="GrowCardScale"/>（曲线见
    /// <see cref="GrowTimeline"/>），展开时把多出来那一截的高度（0 ↔ 实测）撑到位 ——
    /// 盒子涨到哪儿字就露到哪儿，透明度全程不动。整层也不参与透明度动画：浮层是实心卡片，
    /// 淡入那一段会让底下邻卡透上来。收缩走同一套的反向。
    /// </summary>
    private void AnimateGrowFloat(bool show)
    {
        if (HoverGrowKit.ScaleOf(GrowFloat) is not { } scale)
        {
            if (!show)
            {
                CollapseGrowHostWhenIdle();
            }

            return;
        }

        // 动画进行中读到的是动画当前值，正好当收缩的起点；读完再停上一发
        double currentScale = scale.ScaleX;

        // 平移那一路：展开时从卡面（0,0）挪到"整张进窗口"的位置，收起时挪回卡面
        TranslateTransform? shift = HoverGrowKit.ShiftOf(GrowFloat);
        double shiftNowX = shift?.X ?? 0;
        double shiftNowY = shift?.Y ?? 0;
        var currentOpen = _growOpenParts
            .Select(part => (part.Element, Height: part.Element.Height))
            .ToList();

        // 封面叠层（在线人数/渐隐/标题）的透明度同理：淡到一半被打断的，接着那半个透明度走
        var currentOverlays = GrowCoverOverlays(GrowFloat);

        // 右下角声音开关的显隐与位移当下值也要在 Stop 之前读 —— 打断续接同一条口径
        var soundBadge = FindByName(GrowFloat, "GrowSoundBadge");
        var soundShift = soundBadge?.RenderTransform as TranslateTransform;
        double soundOpacityNow = soundBadge?.Opacity ?? 0;
        double soundShiftNow = soundShift?.X ?? 0;

        // 两层底的当前值：收缩到一半被打断时接着那一半走
        var (restFill, highlightFill) = GrowFills(GrowFloat);
        double restNow = restFill?.Opacity ?? 1;
        double highlightNow = highlightFill?.Opacity ?? 0;

        _growBoard?.Stop();
        _growBoard = null;

        // 上一发的 HoldEnd 一停就撒手，那一截的高度基准值先钉在当前，收缩时才不会整块闪回
        foreach (var part in currentOpen)
        {
            part.Element.Height = part.Height;
        }

        // 叠层的基准值也钉回当下：否则一撒手就闪回上一发淡完的 0 或 1
        foreach (var overlay in currentOverlays)
        {
            overlay.Element.Opacity = overlay.Opacity;
        }

        // 声音开关的基准值同样钉回当下，停掉上一发时不闪回
        if (soundBadge is not null)
        {
            soundBadge.Opacity = soundOpacityNow;
        }

        if (soundShift is not null)
        {
            soundShift.X = soundShiftNow;
        }

        if (restFill is not null)
        {
            restFill.Opacity = restNow;
        }

        if (highlightFill is not null)
        {
            highlightFill.Opacity = highlightNow;
        }

        int version = ++_growAnimVersion;
        double fromScale = show ? GrowCardRestScale : currentScale;
        double toScale = show ? GrowCardScale : GrowCardRestScale;
        int ms = show ? HoverGrowMilliseconds : HoverCollapseMilliseconds;
        double toShiftX = show ? _growShift.X : 0;
        double toShiftY = show ? _growShift.Y : 0;

        // 动画把值写在属性之上，基准值先钉在起点，停掉动画时才不会闪回
        scale.ScaleX = fromScale;
        scale.ScaleY = fromScale;

        if (shift is not null)
        {
            shift.X = shiftNowX;
            shift.Y = shiftNowY;
        }

        var board = new Storyboard();

        Timeline scaleX = GrowTimeline(fromScale, toScale, ms, 0, show);
        Storyboard.SetTarget(scaleX, scale);
        Storyboard.SetTargetProperty(scaleX, "ScaleX");
        board.Children.Add(scaleX);

        Timeline scaleY = GrowTimeline(fromScale, toScale, ms, 0, show);
        Storyboard.SetTarget(scaleY, scale);
        Storyboard.SetTargetProperty(scaleY, "ScaleY");
        board.Children.Add(scaleY);

        // 卡片被列表某条边切掉时，浮层边展开边挪进窗口 —— 与缩放同一条曲线、同一个时长；
        // 收起走反向，落回卡面那一格。变换属性是独立动画，不走 EnableDependentAnimation。
        if (shift is not null)
        {
            foreach ((string axis, double from, double to) in
                     new[] { ("X", shiftNowX, toShiftX), ("Y", shiftNowY, toShiftY) })
            {
                if (Math.Abs(to - from) <= 0.5)
                {
                    continue;
                }

                Timeline slide = GrowTimeline(from, to, ms, 0, show);
                Storyboard.SetTarget(slide, shift);
                Storyboard.SetTargetProperty(slide, axis);
                board.Children.Add(slide);
            }
        }

        // 收回那一路把"渐裁"装上并演回 0（与缩放同时长同曲线）：浮层一路落回卡面，被列表切掉那一截也一路被裁掉
        TranslateTransform? clip = show ? null : ArmRetractClip(GrowFloat, _growClosingCard ?? _growCard);
        if (clip is not null)
        {
            foreach ((string axis, double from) in new[] { ("X", clip.X), ("Y", clip.Y) })
            {
                if (Math.Abs(from) <= 0.5)
                {
                    continue;
                }

                Timeline cut = GrowTimeline(from, 0, ms, 0, show);
                Storyboard.SetTarget(cut, clip);
                Storyboard.SetTargetProperty(cut, axis);
                board.Children.Add(cut);
            }
        }

        if (show)
        {
            // 展开：高亮满上（浮层打开的那一眼就是悬停档），两层都不做透明度动画
            if (restFill is not null)
            {
                restFill.Opacity = 0;
            }

            if (highlightFill is not null)
            {
                highlightFill.Opacity = 1;
            }

            // 盒子从卡面大小撑到实测高度：涨多少露多少，那一行不做淡入
            foreach (var part in _growOpenParts)
            {
                part.Element.Height = part.Closed;

                Timeline open = DependentTimeline(part.Closed, part.Full, GrowExtraOpenMilliseconds, 0);
                Storyboard.SetTarget(open, part.Element);
                Storyboard.SetTargetProperty(open, "Height");
                board.Children.Add(open);
            }
        }
        else
        {
            // 收缩要把撑开的那块一起收回去（高度落回 Closed，与整层缩小同时跑，透明度一律不动）
            AddGrowRetract(board, _growOpenParts.Select(part => (part.Element, part.Closed)).ToList());

            // 高亮消失也走动画：高亮层淡出、常态层同时淡入，落地正好是底下那张卡的常态
            AddGrowFillFade(board, restFill, highlightFill, restNow, highlightNow);
        }

        // 封面三枚叠层：打开时淡出（视频面保持干净，标题与人数由 GrowExtra 给）、收起时淡回。
        // 淡全程浮层是实心的、又比卡面大，固态卡被整个盖住，这份淡的叠层旁边没有第二份看得见的同类。
        foreach (var overlay in currentOverlays)
        {
            Timeline fade = new DoubleAnimation
            {
                From = overlay.Opacity,
                To = show ? 0.0 : 1.0,
                Duration = TimeSpan.FromMilliseconds(GrowCoverFadeMilliseconds),
            };
            Storyboard.SetTarget(fade, overlay.Element);
            Storyboard.SetTargetProperty(fade, "Opacity");
            board.Children.Add(fade);
        }

        // 右下角声音开关：展开时从右缘内滑到贴边满上（与缩放同一条曲线），收起时被挤出右缘、
        // 同时隐掉（与三枚叠层的淡回同拍）——静态卡面上它不出现，第一帧仍与固态卡逐像素重合。
        if (soundBadge is not null)
        {
            Timeline appear = new DoubleAnimation
            {
                From = soundOpacityNow,
                To = show ? 1.0 : 0.0,
                Duration = TimeSpan.FromMilliseconds(GrowCoverFadeMilliseconds),
            };
            Storyboard.SetTarget(appear, soundBadge);
            Storyboard.SetTargetProperty(appear, "Opacity");
            board.Children.Add(appear);
        }

        if (soundShift is not null)
        {
            double toX = show ? 0 : GrowSoundSlideOut;
            if (Math.Abs(toX - soundShiftNow) > 0.5)
            {
                Timeline slide = GrowTimeline(soundShiftNow, toX, GrowCoverFadeMilliseconds, 0, show);
                Storyboard.SetTarget(slide, soundShift);
                Storyboard.SetTargetProperty(slide, "X");
                board.Children.Add(slide);
            }
        }

        board.Completed += (_, _) =>
        {
            if (show)
            {
                if (version == _growAnimVersion)
                {
                    // 撑到位之后把高度钉成展开值（不还 Auto：短内容 Auto 比实测小，一还盒子就往回缩）
                    foreach (var part in _growOpenParts)
                    {
                        part.Element.Height = part.Full;
                    }

                    // 叠层钉在淡完的 0：HoldEnd 早晚要撒手，基准值不钉好就会闪回 1
                    foreach (var overlay in currentOverlays)
                    {
                        overlay.Element.Opacity = 0;
                    }

                    // 声音开关钉在展开态：贴边满上
                    if (soundBadge is not null)
                    {
                        soundBadge.Opacity = 1;
                    }

                    if (soundShift is not null)
                    {
                        soundShift.X = 0;
                    }

                    if (restFill is not null)
                    {
                        restFill.Opacity = 0;
                    }

                    if (highlightFill is not null)
                    {
                        highlightFill.Opacity = 1;
                    }

                    // 平移钉在展开到位的那一格：HoldEnd 撒手之后位置不变
                    if (shift is not null)
                    {
                        shift.X = toShiftX;
                        shift.Y = toShiftY;
                    }
                }

                return;
            }

            if (version != _growAnimVersion || _growShowing)
            {
                return;
            }

            scale.ScaleX = 1;
            scale.ScaleY = 1;

            // 收回去的那一截钉在 Closed：HoldEnd 早晚要撒手，基准值不钉好就会闪回撑开的位置
            foreach (var part in _growOpenParts)
            {
                part.Element.Height = part.Closed;
            }

            // 叠层钉回 1：下次展开第一帧要与卡面重合
            foreach (var overlay in currentOverlays)
            {
                overlay.Element.Opacity = 1;
            }

            // 声音开关钉回静态：收没了（X 回右缘内的藏身处，下次展开从那儿滑出来）
            if (soundBadge is not null)
            {
                soundBadge.Opacity = 0;
            }

            if (soundShift is not null)
            {
                soundShift.X = GrowSoundSlideOut;
            }

            // 两层底钉在常态：撤掉之后就是底下那张卡的样子
            if (restFill is not null)
            {
                restFill.Opacity = 1;
            }

            if (highlightFill is not null)
            {
                highlightFill.Opacity = 0;
            }

            // 平移钉回 0：收完之后浮层的基准位置就是卡面那一格
            if (shift is not null)
            {
                shift.X = 0;
                shift.Y = 0;
            }

            // 裁框摘掉：这一枚 ContentPresenter 会被下一张卡复用，留着就是把上一张的切口压在下一张上
            GrowFloat.Clip = null;

            _growBoard = null;
            _growClosing = false;
            _growClosingCard = null;
            CollapseGrowHostWhenIdle();
        };

        _growBoard = board;
        board.Begin();
    }

    /// <summary>
    /// 收缩时的反向那一段：撑开的那一截高度落回 <c>Closed</c>，与整层缩小同时跑；透明度一律不动。
    /// 基准值在调用前已经钉成当前值，所以这里从"当前高度"起收，不是从 Full 起收。
    /// </summary>
    private static void AddGrowRetract(
        Storyboard board,
        IReadOnlyList<(FrameworkElement Element, double Closed)> openParts)
    {
        foreach (var part in openParts)
        {
            double from = part.Element.Height;
            if (double.IsNaN(from) || from <= part.Closed)
            {
                continue;   // 这一截压根没撑开过（Auto 或已经占 Closed）
            }

            Timeline close = DependentTimeline(from, part.Closed, GrowExtraOpenMilliseconds, 0);
            Storyboard.SetTarget(close, part.Element);
            Storyboard.SetTargetProperty(close, "Height");
            board.Children.Add(close);
        }
    }

    /// <summary>浮层/替身的两层底：常态层与悬停高亮层（模板里的 GrowRestFill / GrowHighlight）。
    /// 元组元素名别叫 Rest —— 那是 Roslyn 保留名，任何位置都报 CS8126。</summary>
    private static (FrameworkElement? RestLayer, FrameworkElement? HighlightLayer) GrowFills(DependencyObject host) =>
        (FindByName(host, "GrowRestFill"), FindByName(host, "GrowHighlight"));

    /// <summary>浮层/替身封面上那几枚叠层（在线人数/底部渐隐/标题）与它们当下的透明度。</summary>
    private static List<(FrameworkElement Element, double Opacity)> GrowCoverOverlays(DependencyObject host) =>
        GrowCoverOverlayNames
            .Select(name => FindByName(host, name))
            .Where(element => element is not null)
            .Select(element => (Element: element!, Opacity: element!.Opacity))
            .ToList();

    /// <summary>把封面叠层归位到"与固态卡重合"的满透明度：复用的模板树在第一帧之前要先把上一发的终态擦掉。</summary>
    private static void ResetGrowCoverOverlays(DependencyObject host)
    {
        foreach (string name in GrowCoverOverlayNames)
        {
            if (FindByName(host, name) is { } element)
            {
                element.Opacity = 1;
            }
        }
    }

    /// <summary>
    /// 高亮消失：高亮层淡出、常态层淡入，与整层缩小同一时长、同一条"直接退出"曲线。
    /// 落点那一帧浮层就等于底下那张卡的常态（填充与描边都在各自层里），替身撤掉不会冒色差。
    /// </summary>
    private static void AddGrowFillFade(
        Storyboard board, FrameworkElement? rest, FrameworkElement? highlight, double restFrom, double highlightFrom)
    {
        if (highlight is not null)
        {
            Timeline fade = GrowTimeline(highlightFrom, 0, HoverCollapseMilliseconds, 0, entering: false);
            Storyboard.SetTarget(fade, highlight);
            Storyboard.SetTargetProperty(fade, "Opacity");
            board.Children.Add(fade);
        }

        if (rest is not null)
        {
            Timeline fade = GrowTimeline(restFrom, 1, HoverCollapseMilliseconds, 0, entering: false);
            Storyboard.SetTarget(fade, rest);
            Storyboard.SetTargetProperty(fade, "Opacity");
            board.Children.Add(fade);
        }
    }

    /// <summary>
    /// 布局属性（Height 这一类）用的补间：必须开 <see cref="DoubleAnimation.EnableDependentAnimation"/>，
    /// 否则这一发根本不动。样条关键帧吃不下布局属性，曲线只能在 EasingFunction 家族里挑，
    /// 取 CubicEase 的 EaseOut 近似规范那条"点到点"。
    /// </summary>
    private static Timeline DependentTimeline(double from, double to, int milliseconds, int delayMilliseconds)
        => new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(milliseconds),
            BeginTime = TimeSpan.FromMilliseconds(delayMilliseconds),
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

    /// <summary>
    /// Fluent motion 规范那两条三次贝塞尔，用 <see cref="SplineDoubleKeyFrame.KeySpline"/> 落进 Storyboard：
    /// 展开 = "现有元素点到点" cubic-bezier(0.55,0.55,0,1)，收起 = "直接退出" cubic-bezier(0,0,0,1)。
    /// 每条动画各造一份，关键帧对象不共享。
    /// </summary>
    private static Timeline GrowTimeline(double from, double to, int milliseconds, int delayMilliseconds, bool entering)
    {
        var board = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(milliseconds),
            BeginTime = TimeSpan.FromMilliseconds(delayMilliseconds),
        };

        board.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
            Value = from,
        });
        board.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(milliseconds)),
            Value = to,
            KeySpline = entering
                ? new KeySpline { ControlPoint1 = new Point(0.55, 0.55), ControlPoint2 = new Point(0, 1) }
                : new KeySpline { ControlPoint1 = new Point(0, 0), ControlPoint2 = new Point(0, 1) },
        });

        return board;
    }

    /// <summary>
    /// 把缩放原点按"整页塞不塞得下"偏一偏（算法在 <see cref="HoverGrowKit.BiasOrigin"/>）：
    /// 多出来那一圈往有空间的那侧长，位置一动不动。两头都不够时保持理想值，宁可被窗口切掉一点。
    /// </summary>
    private Point BiasOrigin(Point ideal, Rect slot, double width, double height) =>
        HoverGrowKit.BiasOrigin(ideal, slot, width, height, GrowPageBounds(), GrowCardScale);

    /// <summary>浮层的参照边界 = 本页这块内容区（宫格与浮层宿主同一坐标系，宫格之外没有第二层可盖）。</summary>
    private Rect GrowPageBounds() => new(0, 0, PreviewHost.ActualWidth, PreviewHost.ActualHeight);

    /// <summary>缩放原点 = 封面那一格的中心（横向居中、纵向取封面中心，算法在 <see cref="HoverGrowKit.CoverCenterOrigin"/>）。
    /// 拿不到封面（模板没实例化）就退回整张的中心。</summary>
    private Point CoverCenterOrigin(double floatHeight) =>
        HoverGrowKit.CoverCenterOrigin(GrowFloat, FindByName(GrowFloat, "GrowCover"), floatHeight);

    /// <summary>停掉会自己跑的那几样：悬停等待、浮层与替身、直播预览、骨架呼吸。</summary>
    private void StopPageTransients()
    {
        _hoverGrowTimer.Stop();
        _hoverGrowCard = null;
        _hoveredCard = null;

        _growAnimVersion++;
        _growBoard?.Stop();
        _growBoard = null;
        ResetGrowGhost();

        _growVideo.Source = string.Empty;
        if (_growFace is { } face)
        {
            face.Opacity = 1;
        }

        _growFace = null;
        _growCard = null;
        _growShowing = false;
        _growClosing = false;
        _growClosingCard = null;
        GrowHost.IsHitTestVisible = false;
        GrowHost.Visibility = Visibility.Collapsed;

        foreach (var part in _growOpenParts)
        {
            part.Element.Height = part.Closed;
        }

        _growOpenParts.Clear();
        ResetGrowCoverOverlays(GrowFloat);
        StopSkeletonPulse();
    }

    private static FrameworkElement? FindByName(DependencyObject root, string name)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement element && element.Name == name)
            {
                return element;
            }

            if (FindByName(child, name) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private void Raise([CallerMemberName] string name = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
