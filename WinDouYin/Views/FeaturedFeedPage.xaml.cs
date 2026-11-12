
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using WinDouYin.Contracts;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using WinDouYin.Controls;
using WinDouYin.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace WinDouYin.Views;

/// <summary>
/// 精选外壳 → 分类内容页的参数：分类、账号代次（换号后在飞的旧页别把滚动写进新账）、
/// 进播放页的回调（本页在子 Frame 里，拿不到主窗口那枚 Frame）、滚动位置存取。
/// </summary>
public sealed record FeaturedFeedArgs(
    FeaturedCategory Category,
    int Epoch,
    Action<FeaturedRow, IReadOnlyList<FeaturedRow>> OpenVideo,
    Action<string, double> SaveScroll,
    double ScrollOffset,
    FrameworkElement Bounds);

/// <summary>
/// 精选分类内容页（一个分类一页，由外壳 <see cref="FeaturedPage"/> 的 SelectorBar 驱动 Frame 滑入滑出）。
/// 数据仍来自 <see cref="FeaturedViewModel"/> 的分类缓存；本页只持一份镜像 <see cref="Rows"/>，
/// 悬停浮层、大卡预览、滚动位置都归本页各自所有 —— 两页同时在转场里也互不抢数据。
/// </summary>
public sealed partial class FeaturedFeedPage : Page
{
    private readonly FeaturedPreviewControl _heroPreview = new()
    {
        IsHitTestVisible = false,

        // 大卡自己那一条可拖进度条在卡模板里（与浮层同款）；控件自带的白色细条/时间不再叠一份。
        ShowProgress = false,

        // 没有源时别把视频层露出来：MediaPlayerElement 的外部内容没有源也可能是一块黑面，
        // 会把封面盖掉。悬停时才 Visible + 给源。
        Visibility = Visibility.Collapsed,
    };

    /// <summary>
    /// 浮层里那一枚视频，全页面就这一份（与 <see cref="_heroPreview"/> 同一家）：浮起时注进当次模板树的
    /// GrowVideoHost 占位，关闭/换卡收源。不直接写进模板的原因见那边的注释——替身同一张模板，不能跟着各起一枚。
    /// 不吃命中测试：滚轮转列表、移出收层、点进播放页这些指针链不受它影响。
    /// 进度/时长那两行不摆：浮层封面的下角被点赞与时长角标占着（ShowProgress=false）。
    /// 画面按原比例整幅露出来、空缺交给封面糊图（FitToVideo + CoverSource）：
    /// 封面格是竖版，横屏视频按铺满摆会把两边裁掉；裁没了就看不出这条视频到底是什么构图。
    /// 声音跟视频播放页那一路走（FollowVideoVolume）：右下角那枚声音开关切的是卡片自己的
    /// 独立开关（VideoPreviewSoundOn，不写 VideoVolume），出声时音量大小仍按视频那路；
    /// 卡面/别的浮卡预览仍是一律静音（FollowVideoVolume 默认关）。
    /// </summary>
    private readonly FeaturedPreviewControl _growVideo = new()
    {
        IsHitTestVisible = false,
        ShowProgress = false,
        FitToVideo = true,
        FollowVideoVolume = true,
    };

    /// <summary>浮层声音开关对 VM 的监听已挂（Loaded 挂、Unloaded 解，不占常驻）。</summary>
    private bool _growSoundHooked;

    /// <summary>
    /// 悬停口径：满 <see cref="HoverGrowDelayMilliseconds"/> 浮详情卡（扫过去的一排不该每张都弹一张）；
    /// 已经浮着一张时滑到邻卡只等 <see cref="HoverGrowSwitchDelayMilliseconds"/> 就换新的那张，旧的那一枚连同它当下的缩放搬到 <c>GrowGhost</c> 上
    /// 继续收缩完 —— 浮卡只有 GrowFloat 一枚，被新卡占用就看不见"上一张收回去"这一动。
    /// 展开/收起只走缩放：起点 <see cref="GrowCardRestScale"/> 就是卡面本身的大小（第一帧必须与固态卡重合），
    /// 终点 <see cref="GrowCardScale"/>；缩放原点在封面中心，所以封面钉在原地、只有下面长出去。
    /// 展开到位比卡面多的那两截（标题超出卡面那 40 的部分、以及卡面上根本没有的那几枚计数）各自包在
    /// <c>GrowTitle</c> / <c>GrowExtra</c> 里，第一帧按 <see cref="GrowCardTitleHeight"/> 与 0 收着，
    /// 盒子才正好等于卡面；随后用 <see cref="GrowExtraOpenMilliseconds"/> 撑到实测高度。
    /// 这两块的透明度全程不动。收缩是这套的反向：那两截的高度落回 Closed 与整层缩小同时跑。
    /// 曲线照 Fluent motion 规范：展开用"现有元素点到点" cubic-bezier(0.55,0.55,0,1)，
    /// 收起用"直接退出" cubic-bezier(0,0,0,1)。整层不动透明度（实心卡片，淡入会让邻卡透上来）；
    /// 封面上那两枚角标（<c>GrowLikeBadge</c> / <c>GrowDurationBadge</c>）打开时淡出、收起时淡回——
    /// 淡出后视频起播，卡面是干净的。淡的时候浮层是实心的、又比卡面大，全程把固态卡整个盖住，
    /// 淡的这份不会挨着一份看得见的"真的那份"，不会有错位双份。
    /// </summary>
    private const double GrowCardScale = 1.16;
    private const double GrowCardRestScale = 1.0;
    private const int HoverGrowDelayMilliseconds = 500;

    /// <summary>已经浮着一张时滑到邻卡：再等这 0.1 秒就换新的那张（首次唤出仍是 <see cref="HoverGrowDelayMilliseconds"/>）。
    /// 要调"连滑换卡"的手感就改这个数。</summary>
    private const int HoverGrowSwitchDelayMilliseconds = 100;

    private const int HoverGrowMilliseconds = 800;
    private const int HoverCollapseMilliseconds = 1000;

    /// <summary>"更多信息"那一块把盒子撑开的时长（收缩时同档落回去）。撑开过程中里面的字被面板包着，
    /// 涨出来一行露出一行，不做淡入。</summary>
    private const int GrowExtraOpenMilliseconds = HoverGrowKit.ExtraOpenMilliseconds;

    /// <summary>封面两枚角标（点赞/时长）淡出与淡回的时长：与"更多信息"撑开同一拍。要改手感就改这个数。</summary>
    private const int GrowBadgeFadeMilliseconds = HoverGrowKit.BadgeFadeMilliseconds;

    /// <summary>展开态时长角标往左让出的距离 = 声音按钮 20 宽 + 4 间距；静态 0（与卡面贴边重合）。</summary>
    private const double GrowSoundSlot = 24.0;

    /// <summary>声音按钮滑出/滑入的位移：静态基准藏在右缘内这一截（不越出卡沿），展开滑到 0 贴边亮相。</summary>
    private const double GrowSoundSlideOut = 8.0;

    /// <summary>标准鼠标滚轮一格 = delta 120（与舞台页换台用的同一口径）。</summary>
    private const int WheelNotch = HoverGrowKit.WheelNotch;

    /// <summary>在浮层上滚一格推多少像素。这一发没法照抄列表自己的手感（ScrollViewer 那套按系统行高算，
    /// 不对外给），先按一格 120px 落；手感要调就改这个数。而且只有这一格走它 —— 收掉浮层之后
    /// GrowHost 关掉命中测试，后面的滚轮就落回列表自己了。</summary>
    private const double GrowWheelPixelsPerNotch = HoverGrowKit.WheelPixelsPerNotch;

    /// <summary>卡面标题那格固定 40 高（小卡信息区 82 = 8 + 40 + 4 + 20 + 10）。浮层第一帧要压在同一个数上，
    /// 展开时放开到整条标题的实际高度（整条都要露出来）——但上限是"视口能看到几行 × <see cref="GrowTitleLinesPerVisibleRow"/>"，
    /// 长标题不再把整张浮卡拉到窗口外面。</summary>
    private const double GrowCardTitleHeight = 40;

    /// <summary>卡面标题的两行，也是浮层标题的行数下限（少于这两行，第一帧就对不上卡面那 40）。</summary>
    private const int GrowCardTitleLines = 2;

    /// <summary>标题的行数上限 = 列表视口里能完整看到几行 × 这个倍数（他 2026-10-26 定的尺子；要收要放只改这个数）。</summary>
    private const int GrowTitleLinesPerVisibleRow = 2;

    /// <summary>标题一行的实测高，量一次记账（都同一枚 BodyTextBlockStyle，与卡宽无关）。0 = 还没量。</summary>
    private double _growTitleLine;

    /// <summary>
    /// 浮层挪进窗口时离窗口四边留多少：**取 0 = 只在卡片真的被切掉时才动**（没被切的卡由
    /// <see cref="BiasOrigin"/> 把放大那一圈收在页内，平移正好是 0）。想让它离边留一点白，把这个数改大就行。
    /// </summary>
    private const double GrowEdgeInset = 0;

    /// <summary>这一发展开到位后，浮层要沿 X/Y 各挪多少才整张进窗口（卡片被列表某条边切掉时非 0）。</summary>
    private Point _growShift;

    /// <summary>展开时被"撑开"的那两截的名字：交接给替身时要按名字把当下的高度搬过去。</summary>
    private static readonly string[] GrowOpenNames = { "GrowTitle", "GrowExtra" };

    /// <summary>浮层封面上的两枚角标：打开时淡出、收起时淡回，换卡时替身接着淡回。淡出后视频起播，卡面是干净的。</summary>
    private static readonly string[] GrowBadgeNames = { "GrowLikeBadge", "GrowDurationBadge" };

    private readonly DispatcherQueueTimer _hoverGrowTimer;
    private FrameworkElement? _hoveredCard;
    private FrameworkElement? _hoverGrowCard;
    private FrameworkElement? _growCard;

    /// <summary>这一发浮层动画（展开/收起共用，换卡时先停掉上一发）。</summary>
    private Storyboard? _growBoard;

    /// <summary>这一发里被"撑开"的那两截：标题（40 ↔ 整条标题的实测高）与"更多信息"那块（0 ↔ 实测高）。
    /// Closed 就是第一帧的高度，Full 是展开到位的高度，都是按当前这一行量出来的。</summary>
    private readonly List<(FrameworkElement Element, string Name, double Closed, double Full)> _growOpenParts = new();

    /// <summary>换卡时旧浮层的替身：GrowFloat 被新卡占用，收缩这一动改打在 GrowGhost 上。</summary>
    private Storyboard? _ghostBoard;

    private int _ghostVersion;

    /// <summary>替身身上那张卡（收缩期间跟着它走，列表滚动了才不会收在半空）。</summary>
    private FrameworkElement? _ghostCard;

    /// <summary>浮层现在是展开的（含弹出动画期间）。收起动画期间为 false，但 GrowHost 还亮着。</summary>
    private bool _growShowing;

    /// <summary>收起动画正在跑。指针在浮层刚离开时就滑到邻卡上，靠它把换卡等待缩短到
    /// <see cref="HoverGrowSwitchDelayMilliseconds"/>。</summary>
    private bool _growClosing;

    /// <summary>正在收起的那张卡（判"换卡"还是"同一张卡"用）。</summary>
    private FrameworkElement? _growClosingCard;

    /// <summary>动画代次：收起的 Completed 只认自己那一代，别把刚展开的新卡又收掉。</summary>
    private int _growAnimVersion;

    /// <summary>浮起时被收透明的那枚卡面（模板里的 CardFace）。收它、不收带指针处理的模板根：
    /// 根一收就退出命中测试，当场补一发 PointerExited，把刚浮起来的卡又顺路收掉。</summary>
    private UIElement? _growFace;

    /// <summary>本页的分页参数（分类、账号代次、回调、初始滚动位置）。</summary>
    private FeaturedFeedArgs? _args;

    private FeaturedCategory? _category;
    private bool _loaded;
    private bool _scrollRestored;
    private bool _rowsQueued;
    private bool _switching;
    private bool _restoringScroll;
    private bool _heroPlaying;
    private int _autoFill;
    private int _switchVersion;
    private int _scrollVersion;

    /// <summary>本页自己的镜像列表：Frame 里每页各一份，转场时新旧两页互不抢同一本账。</summary>
    public ObservableCollection<FeaturedRow> Rows { get; } = [];

    /// <summary>骨架屏的占位格子（模板不读内容，只用来撑出 8 个格子）；宽窄与大卡模式由布局自己算。</summary>
    public ObservableCollection<int> SkeletonSlots { get; } = [0, 1, 2, 3, 4, 5, 6, 7];

    private Storyboard? _skeletonPulse;
    private bool _skeletonActive;

    public FeaturedFeedPage()
    {
        InitializeComponent();

        // 悬停计时器：首次满 0.5 秒才放大，已经浮着一张时滑到邻卡只等 0.1 秒（进每张卡时重设，
        // 同一枚计时器服务整页：同时只可能有一张卡在等）
        _hoverGrowTimer = DispatcherQueue.CreateTimer();
        _hoverGrowTimer.Interval = TimeSpan.FromMilliseconds(HoverGrowDelayMilliseconds);
        _hoverGrowTimer.IsRepeating = false;
        _hoverGrowTimer.Tick += OnHoverGrowTimerTick;

        // 浮层底边那条进度标尺跟着预览走（标尺在模板里，数值由这一支送过去）
        _growVideo.ProgressChanged += OnGrowVideoProgressChanged;

        // 大卡那条同款标尺同理
        _heroPreview.ProgressChanged += OnHeroVideoProgressChanged;

        SizeChanged += OnPageSizeChanged;
    }

    public FeaturedViewModel ViewModel => FeaturedViewModel.Shared;

    /// <summary>
    /// 本页进场：接管参数、把镜像列表重新对到账上，再让 ViewModel 保证这一分类有数据。
    /// 分类缓存命中时 SelectAsync 同步铺完，本页第一帧就有卡片；没命中就空列表 + 忙碌圈等回包。
    /// </summary>
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not FeaturedFeedArgs args)
        {
            return;
        }

        _args = args;
        _category = args.Category;
        _scrollRestored = false;
        _switching = true;
        Rows.Clear();
        ViewModel.Items.CollectionChanged += OnSharedItemsChanged;

        // 第一页落地前先摆骨架屏（缓存命中时下面那发同步铺完，骨架来不及上屏）
        UpdateSkeleton();

        int version = ++_switchVersion;
        _ = LoadCategoryAsync(args.Category, version);
    }

    private async Task LoadCategoryAsync(FeaturedCategory category, int version)
    {
        try
        {
            await ViewModel.SelectAsync(category);
        }
        finally
        {
            if (version == _switchVersion)
            {
                _switching = false;
                UpdateSkeleton();
                if (_loaded)
                {
                    UpdateHeroMode();
                    AttachHeroPlayer();
                    TryRestoreScroll();
                    MaybeFillViewport();
                }
            }
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        SaveScrollNow();

        _switchVersion++;
        ViewModel.Items.CollectionChanged -= OnSharedItemsChanged;
        StopPageTransients();
    }

    /// <summary>
    /// 把这一分类当下的滚动位置回写给外壳。
    /// 两条路都会调：Frame 换页（本页离开）与外壳自己被主 Frame 卸下（子 Frame 不会触发 OnNavigatedFrom）。
    /// 账号已经换代就一个字都不写 —— 旧号那一页的偏移不许进新号的账。
    /// </summary>
    public void SaveScrollNow()
    {
        if (_args is { } args && args.Epoch == ViewModel.Epoch && Rows.Count > 0)
        {
            args.SaveScroll(args.Category.Tag, FeedScroll.VerticalOffset);
        }
    }

    /// <summary>外壳缓存回场时补一次滚动位置（窗口重排后 ScrollViewer 自己不一定还停在原处）。</summary>
    public void RestoreScrollFrom(double offset) => RestoreScroll(offset);

    /// <summary>壳页那颗刷新按钮：重取当前分类第一页（旧内容留到新页落地再换），落地后回到顶端。</summary>
    public async Task RefreshAsync()
    {
        if (_category is null)
        {
            return;
        }

        await ViewModel.RefreshAsync(_category);

        if (_args is { } args && args.Epoch == ViewModel.Epoch)
        {
            FeedScroll.ChangeView(null, 0, null, disableAnimation: true);
            args.SaveScroll(args.Category.Tag, 0);
        }
    }

    private void OnFeedLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        UpdateSkeleton();
        UpdateHeroMode();
        AttachHeroPlayer();
        TryRestoreScroll();
        MaybeFillViewport();
        HookGrowSoundSettings();
    }

    private void OnFeedUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;

        // 外壳被缓存后，本页还留在子 Frame 里（不会再走 OnNavigatedFrom）：
        // 预览/悬停/浮层这些会自己跑的东西必须在这里停干净。
        StopPageTransients();
        UnhookGrowSoundSettings();
    }

    // ===== 浮层声音开关（封面右下角那枚）=====

    private static ViewModels.AppSettingsViewModel GrowSoundVM() =>
        ((App)Application.Current).ViewModel.AppSettingsVM;

    /// <summary>VM 的声音账一变（本页按钮、播放页、设置页都可能改）就摆一次图标：图标只认卡片自己的开关。</summary>
    private void OnGrowSoundSettingChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModels.AppSettingsViewModel.VideoPreviewSoundOn))
        {
            SyncGrowSoundIcon();
        }
    }

    private void HookGrowSoundSettings()
    {
        if (_growSoundHooked)
        {
            return;
        }

        _growSoundHooked = true;
        GrowSoundVM().PropertyChanged += OnGrowSoundSettingChanged;
    }

    private void UnhookGrowSoundSettings()
    {
        if (!_growSoundHooked)
        {
            return;
        }

        _growSoundHooked = false;
        GrowSoundVM().PropertyChanged -= OnGrowSoundSettingChanged;
    }

    /// <summary>图标口径：开 E767（Volume）、静音 E74F（Mute）。有声无声明明是卡片自己的那枚开关。</summary>
    private void SyncGrowSoundIcon()
    {
        if (FindByName(GrowFloat, "GrowSoundIcon") is FontIcon icon)
        {
            icon.Glyph = GrowSoundVM().VideoPreviewSoundOn ? "\uE767" : "\uE74F";
        }
    }

    /// <summary>
    /// 点浮层右下角的声音开关：只切预览出不出声。写的是卡片自己的独立开关
    /// （VideoPreviewSoundOn，随 settings.json 跨启动记住），<b>不写</b> VideoVolume——
    /// 播放页的音量条/静音钮不被卡片牵动；预览出声时的音量大小仍跟视频那路
    /// （播放页调音量，卡片跟着变）。Tapped 在这里截住，不冒到浮层那枚"点卡进播放页"。
    /// </summary>
    private void OnGrowSoundTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;

        ViewModels.AppSettingsViewModel vm = GrowSoundVM();
        vm.VideoPreviewSoundOn = !vm.VideoPreviewSoundOn;
    }

    /// <summary>停掉会自己跑的那几样：悬停等待、浮层与替身、大卡预览、浮层视频源。</summary>
    private void StopPageTransients()
    {
        _hoverGrowTimer.Stop();
        _hoverGrowCard = null;
        _hoveredCard = null;
        CancelPendingGrow();
        HideGrowCard();
        ResetGrowGhost();
        DetachHeroPlayer();
        _heroPlaying = false;
        HideHeroSeek();
        StopSkeletonPulse();
    }

    /// <summary>骨架屏在等第一页的那段空窗期里摆着（Rows 一有内容就收）。</summary>
    private void UpdateSkeleton()
    {
        bool show = Rows.Count == 0 && _switching;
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

    /// <summary>
    /// 骨架屏铺满视口：列数与真网格同一套账（<see cref="FeaturedGridLayout.ColumnsFor"/>），
    /// 从 8 格起按 <see cref="FeaturedGridLayout.HeightFor"/> 一格一格加到够高 ——
    /// 不按整行加，免得骨架比视口多出一截、加载时先冒一条滚动条。窗口变化/骨架亮起时都重算。
    /// </summary>
    private void QueueSkeletonFit() =>
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, FitSkeletonSlots);

    private void FitSkeletonSlots()
    {
        if (!_loaded || SkeletonRepeater.Visibility != Visibility.Visible)
        {
            return;
        }

        double width = FeaturedRepeater.ActualWidth;
        if (width <= 0)
        {
            width = FeedScroll.ViewportWidth > 48 ? FeedScroll.ViewportWidth - 48 : FeedScroll.ActualWidth - 48;
        }

        double viewport = FeedScroll.ViewportHeight > 0 ? FeedScroll.ViewportHeight : FeedScroll.ActualHeight;
        if (width <= 0 || viewport <= 0)
        {
            return;
        }

        int columns = FeaturedGridLayout.ColumnsFor(width);
        int count = Math.Max(8, columns * 2);
        double bottomPadding = FeedScroll.Padding.Bottom;
        while (count < 60 && FeaturedGridLayout.HeightFor(count, width) + bottomPadding < viewport)
        {
            count++;
        }

        SetSkeletonSlotCount(count);
    }

    private void SetSkeletonSlotCount(int count)
    {
        count = Math.Max(1, count);
        while (SkeletonSlots.Count < count)
        {
            SkeletonSlots.Add(SkeletonSlots.Count);
        }

        while (SkeletonSlots.Count > count)
        {
            SkeletonSlots.RemoveAt(SkeletonSlots.Count - 1);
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

    /// <summary>镜像账本 Items → 本页 Rows：账本只可能在 UI 线程上被改（与原先直接绑定同口径）。</summary>
    private void OnSharedItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Reset:
                Rows.Clear();
                foreach (FeaturedRow row in ViewModel.Items)
                {
                    Rows.Add(row);
                }

                break;
            case NotifyCollectionChangedAction.Add when e.NewItems is not null:
                for (int i = 0; i < e.NewItems.Count; i++)
                {
                    if (e.NewItems[i] is FeaturedRow row)
                    {
                        Rows.Insert(Math.Min(e.NewStartingIndex < 0 ? Rows.Count : e.NewStartingIndex + i, Rows.Count), row);
                    }
                }

                break;
            case NotifyCollectionChangedAction.Remove when e.OldItems is not null:
                for (int i = 0; i < e.OldItems.Count; i++)
                {
                    if (e.OldStartingIndex >= 0 && e.OldStartingIndex < Rows.Count)
                    {
                        Rows.RemoveAt(e.OldStartingIndex);
                    }
                }

                break;
            default:
                Rows.Clear();
                foreach (FeaturedRow row in ViewModel.Items)
                {
                    Rows.Add(row);
                }

                break;
        }

        UpdateSkeleton();
        QueueRowsChanged();
    }

    private void QueueRowsChanged()
    {
        if (_rowsQueued)
        {
            return;
        }

        _rowsQueued = true;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _rowsQueued = false;
            if (!_loaded)
            {
                return;
            }

            UpdateHeroMode();
            AttachHeroPlayer();
            TryRestoreScroll();

            // MaybeFillViewport 读的是 ExtentHeight；不先量一遍，刚铺的 20 张卡会被当成"没铺满"，
            // 白花一次自动补页的机会
            FeedScroll.UpdateLayout();
            MaybeFillViewport();
        });
    }

    /// <summary>首次数据落地后把列表挪回这一分类上次的位置；只做一次，之后的滚动都是用户自己的。</summary>
    private void TryRestoreScroll()
    {
        if (_scrollRestored || !_loaded || _switching || _args is not { } args)
        {
            return;
        }

        _scrollRestored = true;
        RestoreScroll(args.ScrollOffset);
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 窗口一动，浮着的详情卡就找不到北了（它是按被悬停那张卡的格子摆的）
        HideGrowCard();
        UpdateHeroMode();
        QueueSkeletonFit();
    }

    /// <summary>按内容宽切大卡/统一网格。只在 Current 就是本页分类时改账 —— 转场里的旧页不许改新页的。</summary>
    private void UpdateHeroMode()
    {
        if (_category is null || ViewModel.Current is null
            || !string.Equals(ViewModel.Current.Tag, _category.Tag, StringComparison.Ordinal))
        {
            return;
        }

        double width = FeaturedRepeater.ActualWidth;
        if (width <= 0)
        {
            return;
        }

        bool hero = FeaturedGridLayout.HeroFor(width);
        if (hero == ViewModel.HeroMode)
        {
            return;
        }

        ViewModel.SetHeroMode(hero);
        FeaturedRepeater.InvalidateMeasure();
        DispatcherQueue.TryEnqueue(AttachHeroPlayer);
    }

    /// <summary>
    /// 把视图挪回该分类上次的位置。ItemsRepeater 不是虚拟化的，先 UpdateLayout 把新网格量出来，
    /// 再 ChangeView；ChangeView 自己会按 ExtentHeight 夹住超出范围的值。
    /// 位置当场落下去（不等下一拍），否则紧接着再点一枚页签时，存下来的还是上一页的偏移。
    /// </summary>
    private void RestoreScroll(double offset)
    {
        int version = ++_scrollVersion;
        _restoringScroll = true;
        FeedScroll.UpdateLayout();
        FeedScroll.ChangeView(null, Math.Max(0, offset), null, true);

        // 只把"恢复中"的标记留到下一拍，压住 ChangeView 自己引发的触底事件
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (version == _scrollVersion)
            {
                _restoringScroll = false;
            }
        });
    }

    private void OnElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Index == 0)
        {
            DispatcherQueue.TryEnqueue(AttachHeroPlayer);
        }
    }

    /// <summary>
    /// 大卡预览：把共享的预览控件塞进首卡的 HeroMediaHost（封面之上、文字之下），只此一枚。
    /// 这里不设源、不开播——大卡和小卡一样，指针悬停才播（见 <see cref="OnCardPointerEntered"/>）。
    /// </summary>
    private void AttachHeroPlayer()
    {
        if (!ViewModel.HeroMode || Rows.Count == 0)
        {
            DetachHeroPlayer();
            return;
        }

        if (FeaturedRepeater.TryGetElement(0) is not FrameworkElement container
            || FindByName(container, "HeroMediaHost") is not Grid host)
        {
            return;
        }

        if (!ReferenceEquals(_heroPreview.Parent, host))
        {
            if (_heroPreview.Parent is Panel old)
            {
                old.Children.Remove(_heroPreview);
            }

            host.Children.Add(_heroPreview);
        }

        // 换条/回场时只收掉上一次悬停留下的源，绝不在挂载时开播。
        // 悬停起播由 OnCardPointerEntered 给源，离开由 OnCardPointerExited 清源。
        string play = Rows[0].Play;
        if (_heroPreview.Source.Length > 0
            && !string.Equals(_heroPreview.Source, play, StringComparison.Ordinal))
        {
            _heroPreview.Source = string.Empty;
        }

        if (_heroPreview.Source.Length == 0)
        {
            _heroPreview.Visibility = Visibility.Collapsed;
        }
    }

    private void DetachHeroPlayer()
    {
        _heroPreview.Source = string.Empty;
        _heroPreview.Visibility = Visibility.Collapsed;
        if (_heroPreview.Parent is Panel parent)
        {
            parent.Children.Remove(_heroPreview);
        }
    }

    /// <summary>大卡预览收源：离开、滚动、换页都走这里；进度标尺与拖动气泡一起收。</summary>
    private void StopHeroPreview()
    {
        _heroPreview.Source = string.Empty;
        _heroPreview.Visibility = Visibility.Collapsed;
        _heroPlaying = false;
        HideHeroSeek();
    }

    private FrameworkElement? HeroElement() => FeaturedRepeater.TryGetElement(0) as FrameworkElement;

    private void HideHeroSeek()
    {
        if (HeroElement() is not { } hero)
        {
            return;
        }

        if (FindByName(hero, "HeroSeekHost") is { } host)
        {
            host.Visibility = Visibility.Collapsed;
        }

        HideHeroSeekTip(hero);
    }

    /// <summary>大卡进度条：与浮层同款（按下定位、拖动跟手、拖动期间有对应时长气泡）。</summary>
    private void OnHeroSeekPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement strip)
        {
            return;
        }

        strip.CapturePointer(e.Pointer);
        SeekHeroVideo(strip, e);
        e.Handled = true;
    }

    private void OnHeroSeekMoved(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement strip || strip.PointerCaptures is not { Count: > 0 })
        {
            return;
        }

        SeekHeroVideo(strip, e);
        e.Handled = true;
    }

    private void OnHeroSeekReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement strip)
        {
            strip.ReleasePointerCapture(e.Pointer);
            HideHeroSeekTip(strip);
        }

        e.Handled = true;
    }

    private void OnHeroSeekCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement strip)
        {
            HideHeroSeekTip(strip);
        }
    }

    /// <summary>点进度条只定位，不冒到卡片那枚"点开进播放页"。</summary>
    private void OnHeroSeekTapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;

    private void SeekHeroVideo(FrameworkElement strip, PointerRoutedEventArgs e)
    {
        double width = strip.ActualWidth;
        if (width <= 0)
        {
            return;
        }

        double x = Math.Clamp(e.GetCurrentPoint(strip).Position.X, 0, width);
        double ratio = x / width;
        _heroPreview.Seek(ratio);
        if (FindByName(strip, "HeroSeekBar") is ProgressBar bar)
        {
            bar.Value = ratio;
        }

        UpdateHeroSeekTip(strip, x, ratio, width);
    }

    /// <summary>大卡进度条跟出进度才露；收起时连气泡一起收。</summary>
    private void OnHeroVideoProgressChanged(object? sender, double ratio)
    {
        if (!_heroPlaying || HeroElement() is not { } hero
            || FindByName(hero, "HeroSeekHost") is not Grid host
            || FindByName(host, "HeroSeekBar") is not ProgressBar bar)
        {
            return;
        }

        if (host.Visibility != Visibility.Visible)
        {
            host.Visibility = Visibility.Visible;
        }

        bar.Value = ratio;
    }

    private void UpdateHeroSeekTip(FrameworkElement strip, double x, double ratio, double width)
    {
        // 提示与命中区是兄弟（14px 的命中区装不下这枚向上探出的气泡），从命中区的父级找
        if (VisualTreeHelper.GetParent(strip) is not DependencyObject parent
            || FindByName(parent, "HeroSeekTip") is not Border tip
            || FindByName(tip, "HeroSeekTipText") is not TextBlock text)
        {
            return;
        }

        // 总时长优先取预览真实量到的；还没量到就退回这一行的时长
        double total = _heroPreview.DurationSeconds;
        if (!(total > 0) && Rows.FirstOrDefault(r => r.IsHero) is { } heroRow)
        {
            total = heroRow.Card.DurationMs / 1000.0;
        }

        text.Text = SeekClock(total * ratio);
        tip.Visibility = Visibility.Visible;
        tip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double tipWidth = tip.DesiredSize.Width;
        if (tip.RenderTransform is TranslateTransform move)
        {
            move.X = Math.Clamp(x - tipWidth / 2, 0, Math.Max(0, width - tipWidth));
        }
    }

    private void HideHeroSeekTip(FrameworkElement strip)
    {
        if (VisualTreeHelper.GetParent(strip) is DependencyObject parent
            && FindByName(parent, "HeroSeekTip") is { } tip)
        {
            tip.Visibility = Visibility.Collapsed;
        }
    }

    private void OnFeedScrollChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        // 浮层与替身都不在滚动面里：列表一动就补一次位，收缩的那一秒才跟着卡片走，不会收在半空
        RepositionGrowOverlays();

        // 滚动后指针未必还压在大卡上；大卡那台播放器收掉，别让它在角落里自己放。
        StopHeroPreview();
        ClearHoveredCard();
        if (_switching || _restoringScroll || !_loaded || sender is not ScrollViewer viewer
            || _category is null || ViewModel.Current is null
            || !string.Equals(ViewModel.Current.Tag, _category.Tag, StringComparison.Ordinal))
        {
            return;
        }

        if (viewer.VerticalOffset + viewer.ViewportHeight >= viewer.ExtentHeight - 600)
        {
            _ = ViewModel.LoadMoreAsync();
        }
    }

    /// <summary>窗口太高、一页没填满时自动再要一页（最多 3 次，防止空转）。</summary>
    private void MaybeFillViewport()
    {
        if (!_loaded || _switching || _category is null || ViewModel.Current is null
            || !string.Equals(ViewModel.Current.Tag, _category.Tag, StringComparison.Ordinal)
            || _autoFill >= 3 || !ViewModel.CanLoadMore)
        {
            return;
        }

        if (FeedScroll.ExtentHeight > FeedScroll.ViewportHeight + 240)
        {
            return;
        }

        _autoFill++;
        _ = ViewModel.LoadMoreAsync();
    }

    private void OnCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement root)
        {
            return;
        }

        // 进来时浮层是不是已经展开着（或正在收起）—— 决定这次等待是 0.1 秒还是满 0.5 秒
        // （ClearHoveredCard 会把它收掉，所以先记下；同一张卡不算换卡，仍按这 0.5 秒来）
        FrameworkElement? lastGrowCard = _growCard ?? _growClosingCard;
        bool wasGrown = (_growShowing || _growClosing) && !ReferenceEquals(lastGrowCard, root);

        // 同时只留一张悬停卡；上一张的 PointerExited 万一没来，这里兜掉
        if (!ReferenceEquals(_hoveredCard, root))
        {
            ClearHoveredCard();
        }

        _hoveredCard = root;

        if (RowOf(root) is not { } row)
        {
            return;
        }

        // 大卡不浮起：它已经是整页最大的一张，浮起来只会把同排的小卡全盖掉。悬停时在卡内播。
        if (row.IsHero)
        {
            if (row.Play.Length == 0)
            {
                return;
            }

            _heroPreview.Visibility = Visibility.Visible;
            if (!string.Equals(_heroPreview.Source, row.Play, StringComparison.Ordinal))
            {
                _heroPreview.Source = row.Play;
            }

            // 进度标尺先收着，真出进度（PlaybackSession 报位置）再露 —— 与浮层同一口径
            _heroPlaying = true;
            HideHeroSeek();
            return;
        }

        // 已经浮着一张时滑到邻卡：不用再等满 0.5 秒（那是"从没浮过"的耐心），但也不当场弹 —— 等 0.1 秒。
        // 从没浮过就照旧满 0.5 秒才浮（扫过去的一排不该每张都弹）。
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

            if (RowOf(root) is { } row && row.IsHero)
            {
                StopHeroPreview();   // 大卡离开也停，回到封面
            }

            if (!current)
            {
                // 指针已经落到另一张卡上（exit 晚于 enter 的少见次序）：别把新卡的悬停态收掉
                return;
            }
        }
    }

    /// <summary>收掉当前悬停的卡：滚动、换分类、换页时 PointerExited 未必来；悬停态与浮卡一起归位。</summary>
    private void ClearHoveredCard()
    {
        CancelPendingGrow();
        HideGrowCard();

        _hoveredCard = null;
    }

    /// <summary>
    /// 元素 → 行。模板根把这一行的数据对象挂在 <c>Tag</c> 上（<c>Tag="{x:Bind}"</c>），
    /// 从任意后代往上找第一枚挂着的就行（悬停事件拿到的模板根就是它）。
    /// 不再靠 ElementPrepared 记账：那本账在列表换批之后会缺条目（元素复用/未登记），
    /// 而且 ItemsRepeater 模板根的 DataContext 本来就不是行对象，兜不了底。
    /// </summary>
    private static FeaturedRow? RowOf(FrameworkElement? element)
    {
        for (FrameworkElement? node = element; node is not null; node = VisualTreeHelper.GetParent(node) as FrameworkElement)
        {
            if (node.Tag is FeaturedRow row)
            {
                return row;
            }
        }

        return element?.DataContext as FeaturedRow;
    }

    /// <summary>撤掉还没到点的浮起等待：等待期内离开、滚动、换分类都走到这里。</summary>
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
    /// 浮详情卡：框就压在被悬停那枚卡的格子上（等大、同位，第一帧与固态卡重合），画在 GrowHost 这一层——
    /// 盖得住邻卡与页签条，也不会被 ScrollViewer 的视口切掉。缩放原点默认在封面中心，长出去的是下面与两侧。
    /// 位置永远就是那个格子（第一帧逐像素压在卡面上）；放大那一圈塞不进整页时不挪位，改成把原点偏到有空间
    /// 的那一侧（<see cref="BiasOrigin"/>）—— 以前是整块往里挪，第一行那几张就是这么被推下去的。
    /// 第一帧把展开到位比卡面多的那两截收回去（标题收成卡面那一格的 40、"更多信息"整块收成 0）——
    /// 不这么做，盒子一上来就比卡面高出那一截，空出来的位置是"摆在那儿等信息来填"的，看着就是突变。
    /// </summary>
    private void ShowGrowCard(FrameworkElement card, FeaturedRow row)
    {
        if (card.ActualWidth <= 0 || card.ActualHeight <= 0)
        {
            App.Log("[grow] show 早退：卡尺寸为 0");   // 临时取证
            return;
        }

        // 先收掉上一发的视频源：控件搬进新树时会再走一次 Loaded，Loaded 那拍只要源还在就会把
        // 旧视频重连一遍；这里先收空， Loaded 落空，新源在下面注入之后才给。
        _growVideo.Source = string.Empty;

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

        // 模板树会被复用：上一张量完之后标题被钉在它当时的高度上（短标题同样钉满 40，
        // 而它没进 _growOpenParts，上面那轮撒手撒不到它）。不先撒手，这一张量到的还是那 40 ——
        // 长标题就永远停在两行、末尾带省略号。"更多信息"同理（上一张收完停在 0 的话也量不回来）。
        // 标题的限行数一起撒回不限行（MaxLines=0 就是 Auto）：上一张被窗口挤掉的行数不能带到这一张上。
        if (FindByName(GrowFloat, "GrowTitle") is TextBlock reusedTitle)
        {
            reusedTitle.Height = double.NaN;
            reusedTitle.MaxLines = 0;
        }

        if (FindByName(GrowFloat, "GrowExtra") is { } reusedExtra)
        {
            reusedExtra.Height = double.NaN;
        }

        // 先把缩放摆回"还没弹出来"、平移归零（第一帧要在卡面那一格）再显示，免得露一帧上一发的终态。
        // 整层的透明度不参与动画（浮层必须是实心的），多出来那两截只长高度。
        if (HoverGrowKit.ScaleOf(GrowFloat) is { } rest)
        {
            rest.ScaleX = GrowCardRestScale;
            rest.ScaleY = GrowCardRestScale;
        }

        if (HoverGrowKit.ShiftOf(GrowFloat) is { } restShift)
        {
            restShift.X = 0;
            restShift.Y = 0;
        }

        // 展开那一路不裁：浮层要能盖到列表之外（这正是平移换来的能力）。裁只在收回那一路装上去。
        GrowFloat.Clip = null;

        GrowHost.Visibility = Visibility.Visible;
        GrowFloat.UpdateLayout();

        // 浮层打开的那一眼 = 悬停高亮：常态层收起、高亮层满上。复用到一半的模板树
        // （同一条重浮、收缩没演完又回来）基准值可能还停在上一发落点，这里先钉回去。
        var (restFill, highlightFill) = GrowFills(GrowFloat);
        if (restFill is not null)
        {
            restFill.Opacity = 0;
        }

        if (highlightFill is not null)
        {
            highlightFill.Opacity = 1;
        }

        // 浮层打开即起播：把那一枚视频注进这棵新树的占位，源落到这一行的直链
        // （HttpRangeStream 对质 CDN 那套照走）。没有视频的行（图文/直播卡）Play 是空串，控件自己停着。
        if (FindByName(GrowFloat, "GrowVideoHost") is ContentPresenter videoHost)
        {
            videoHost.Content = _growVideo;
        }

        // 进度标尺先收起、归零；真有进度（PlaybackSession 报位置）再露出来 ——
        // 第一帧与卡面重合的那一拍不带这条线；图文/直播这种没有源的，也就一直不出现。
        if (FindByName(GrowFloat, "GrowSeekHost") is { } seekHost)
        {
            seekHost.Visibility = Visibility.Collapsed;
            if (FindByName(seekHost, "GrowSeekBar") is ProgressBar seekBar)
            {
                seekBar.Value = 0;
            }
        }

        HideGrowSeekTip();

        // 声音开关的图标按当下那枚 VideoVolume 摆（模板树刚建好，XAML 里是写死的开态，
        // 播放页那边若是静音档，这里不补一拍图标就是错的）
        SyncGrowSoundIcon();

        // 模糊铺底跟着这一行走：视频按原比例居中后，四周那块空缺就是这张封面的糊图
        // （BlurCover，与播放页铺底共用一条 LRU）。先给图再给源，出帧那一拍就能直接露出来。
        _growVideo.CoverSource = row.Cover;
        _growVideo.Source = row.Play;

        // 展开到位比卡面多的那两截先量出来：标题超出卡面那 40 的部分（整条都要露出来）与"更多信息"整块。
        // 量完就把标题钉到 full —— 短标题也占满 40，第一帧才和卡面那 40 严丝合缝（顶对齐，字在上半）。
        // 整条标题超过"视口可见行数 × 2"时限行（实测见过 570 字 = 26 行、光标题区就 520px 那种），
        // 末尾由模板那句 CharacterEllipsis 收；下限是卡面那两行 —— 再挤也不动第一帧。
        if (FindByName(GrowFloat, "GrowTitle") is TextBlock title)
        {
            double titleNatural = title.ActualHeight;
            double line = GrowTitleLineHeight(title);
            int lines = GrowTitleLinesAllowed();
            if (lines > 0 && line > 0 && titleNatural > lines * line)
            {
                title.MaxLines = lines;
                GrowFloat.UpdateLayout();   // 限过行再排一次：下面钉的 Height 要的是限行后的实测高
                App.Log($"[grow] 标题限行 {row.Id} 整条={titleNatural:F0} 一行={line:F1} 上限={lines}行 → MaxLines={title.MaxLines}");
            }

            double titleFull = Math.Max(GrowCardTitleHeight, title.ActualHeight);
            title.Height = titleFull;
            if (titleFull > GrowCardTitleHeight)
            {
                _growOpenParts.Add((title, "GrowTitle", GrowCardTitleHeight, titleFull));
            }
        }

        if (FindByName(GrowFloat, "GrowExtra") is { } extraBlock && extraBlock.ActualHeight > 0)
        {
            _growOpenParts.Add((extraBlock, "GrowExtra", 0, extraBlock.ActualHeight));
        }

        GrowFloat.UpdateLayout();   // 钉过标题再排一次：下面的分账与缩放原点都按展开到位的尺寸算

        double width = GrowFloat.ActualWidth;
        double height = GrowFloat.ActualHeight;   // 撑到位（含整条标题与"更多信息"）之后的盒子高度

        // 缩放原点：理想值在封面中心（封面钉住、只有下面与两侧长出去）
        Point ideal = CoverCenterOrigin(height);
        Rect slot = card.TransformToVisual(PreviewHost)
            .TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));

        // 位置永远取格子 —— 第一帧要逐像素压在卡面上。放大出去的那一圈塞不进整页时，
        // 以前是整块往里挪，挪完第一帧就错了（他点名的"第一行第二个"就是这条：那一格的浮层最高，
        // 往上要长出去的那几十像素比格子离顶边的距离还大，整张被往下推）。现在改成把原点往有地方的
        // 那一侧偏，让长不出去的那个方向少长一点，位置一动不动。
        Point origin = BiasOrigin(ideal, slot, width, height);
        GrowFloat.RenderTransformOrigin = origin;
        Canvas.SetLeft(GrowFloat, slot.X);
        Canvas.SetTop(GrowFloat, slot.Y);

        // 第一帧仍压在卡面上；卡片被列表某条边切掉一截时，展开到位会有一截露到窗口外，
        // 这里把"要挪多少"记下来，由展开动画顺带把整张浮层挪进窗口（收起再挪回卡面）。
        _growShift = HoverGrowKit.SlideShift(slot, width, height, origin, GrowPageBounds(), GrowCardScale, GrowEdgeInset);

        // 第一帧：把多出来那两截收回去 —— 盒子正好等于卡面。那两行随后由 AnimateGrowFloat 压成透明，
        // 撑到位之前不会露在框外面。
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
        // 只收卡面 Button，不收带指针处理的模板根 —— 根一 Opacity=0 就退出命中测试，
        // 悬停链当场断，浮卡会被跟着来的那条路顺路收掉。WinUI 的 Visibility 也没有 Hidden，
        // 用 Collapsed 会连格子一起收、同排卡片挪位。
        _growFace = FindByName(card, "CardFace");
        if (_growFace is { } face)
        {
            face.Opacity = 0;
        }

        // 临时取证：撑开那两截各自从多少到多少、这一张的盒子满高比卡面高多少，一眼能核对第一帧对不对。
        App.Log($"[grow] show {row.Id} 卡面={(_growFace is null ? "没找到" : "已收")} 满高={height:F1} 卡高={card.ActualHeight:F1} 平移={_growShift.X:F0},{_growShift.Y:F0} "
            + $"撑开[{string.Join(" ", _growOpenParts.Select(part => $"{part.Name}:{part.Closed:F0}→{part.Full:F0}"))}]");
    }

    /// <summary>
    /// 换卡时把当前这一枚浮层原样交接给 <c>GrowGhost</c>，让旧的那张把收缩演完：缩放与向下撑开的那两截
    /// 都按当下的值接过去，走的还是"离手收缩"那一条（高度落回去，透明度一律不动）。
    /// 读当下值必须在停动画之前 —— 一停手 HoldEnd 撒手，读到的就只是基准值了。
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

        // 按名字交接：撑到一半的那两截，此刻的值是动画值，必须在 Stop 之前读完
        // —— 一停手 HoldEnd 撒手，读到的就只是基准值了。角标的透明度同理，替身接着淡回。
        var openHandoff = GrowOpenNames
            .Select(name => (Name: name, Element: FindByName(GrowFloat, name)))
            .Select(item => (item.Name, Height: item.Element?.Height ?? double.NaN))
            .ToList();

        var badgeHandoff = GrowBadgeNames
            .Select(name => (Name: name, Opacity: FindByName(GrowFloat, name)?.Opacity ?? 1.0))
            .ToList();

        // 右下角这一组（时长 + 声音）按当下交接：时长让到哪儿、声音亮到哪儿，替身接着演完
        var durationShiftLive = (FindByName(GrowFloat, "GrowDurationBadge") as FrameworkElement)?.RenderTransform as TranslateTransform;
        var soundBadgeLive = FindByName(GrowFloat, "GrowSoundBadge");
        var soundShiftLive = soundBadgeLive?.RenderTransform as TranslateTransform;
        double durationShiftNow = durationShiftLive?.X ?? 0;
        double soundOpacityNow = soundBadgeLive?.Opacity ?? 0;
        double soundShiftNow = soundShiftLive?.X ?? 0;

        // 两层底同理：高亮淡到哪儿，替身就从哪儿接着淡出（常态层走反方向）
        var (liveRest, liveHighlight) = GrowFills(GrowFloat);
        double restNow = liveRest?.Opacity ?? 1;
        double highlightNow = liveHighlight?.Opacity ?? 0;

        _growBoard?.Stop();
        _growBoard = null;

        // 上一发替身还缩着的话先撒手 —— 它的 HoldEnd 会把下面写进去的基准值全压住，看着就是"交接没生效"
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

        // 平移也照当下接过：浮层因为卡片被列表切掉而挪进窗口时，替身从同一个位置接着演，
        // 收缩结束要落回卡面那一格 —— 下面那一发动画把它拉回 0。
        TranslateTransform? ghostShift = HoverGrowKit.ShiftOf(GrowGhost);
        if (ghostShift is not null)
        {
            ghostShift.X = currentShift.X;
            ghostShift.Y = currentShift.Y;
        }
        GrowGhost.Visibility = Visibility.Visible;
        GrowGhost.UpdateLayout();

        // 替身的两层底接在浮层当下的透明度上：接着淡，不重新从 0/1 起跳
        var (ghostRest, ghostHighlight) = GrowFills(GrowGhost);
        if (ghostRest is not null)
        {
            ghostRest.Opacity = restNow;
        }

        if (ghostHighlight is not null)
        {
            ghostHighlight.Opacity = highlightNow;
        }

        // 撑到一半就换卡：那一半接着收，别一搬就整块撑满（NaN = 本来就没撑开过，交给自动）
        foreach (var part in openHandoff)
        {
            if (!double.IsNaN(part.Height) && FindByName(GrowGhost, part.Name) is { } openedTarget)
            {
                openedTarget.Height = part.Height;
            }
        }

        // 替身也要把向下撑开的那块收回去：哪些截要收、收到哪，照被交接那一发的账（元素换成替身这一枚的）
        var ghostOpenParts = new List<(FrameworkElement Element, double Closed)>();
        foreach (var part in _growOpenParts)
        {
            if (FindByName(GrowGhost, part.Name) is { } target)
            {
                ghostOpenParts.Add((target, part.Closed));
            }
        }

        // 角标先钉在被交接那一刻的透明度上，再从那里淡回 1：淡到一半换卡的，替身接着那半个透明度走
        var ghostBadges = new List<(FrameworkElement Element, double From)>();
        foreach (var badge in badgeHandoff)
        {
            if (FindByName(GrowGhost, badge.Name) is { } target)
            {
                target.Opacity = badge.Opacity;
                ghostBadges.Add((target, badge.Opacity));
            }
        }

        // 右下角这组钉在被交接那一刻的值上（Content 是同一棵树，元素就是原来那几枚，
        // 这里钉的是"Stop 撒手之后"的基准值），替身接着演：时长滑回贴边、声音被挤出去
        var ghostDurationShift = (FindByName(GrowGhost, "GrowDurationBadge") as FrameworkElement)?.RenderTransform as TranslateTransform;
        var ghostSoundBadge = FindByName(GrowGhost, "GrowSoundBadge");
        var ghostSoundShift = ghostSoundBadge?.RenderTransform as TranslateTransform;
        if (ghostDurationShift is not null)
        {
            ghostDurationShift.X = durationShiftNow;
        }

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

        AddGrowRetract(board, ghostOpenParts);

        // 高亮消失：与缩放同时跑，落地正好是底下那张卡的常态
        AddGrowFillFade(board, ghostRest, ghostHighlight, restNow, highlightNow);

        // 替身的角标淡回：与整层缩小同时跑
        foreach (var badge in ghostBadges)
        {
            Timeline fade = new DoubleAnimation
            {
                From = badge.From,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(GrowBadgeFadeMilliseconds),
            };
            Storyboard.SetTarget(fade, badge.Element);
            Storyboard.SetTargetProperty(fade, "Opacity");
            board.Children.Add(fade);
        }

        // 右下角这组：替身把"时长滑回贴边、声音被挤出去"演完（与角标淡回同一拍、同一条收缩曲线）
        if (ghostDurationShift is not null && Math.Abs(durationShiftNow) > 0.5)
        {
            Timeline move = GrowTimeline(durationShiftNow, 0, GrowBadgeFadeMilliseconds, 0, entering: false);
            Storyboard.SetTarget(move, ghostDurationShift);
            Storyboard.SetTargetProperty(move, "X");
            board.Children.Add(move);
        }

        if (ghostSoundBadge is not null)
        {
            Timeline appear = new DoubleAnimation
            {
                From = soundOpacityNow,
                To = 0.0,
                Duration = TimeSpan.FromMilliseconds(GrowBadgeFadeMilliseconds),
            };
            Storyboard.SetTarget(appear, ghostSoundBadge);
            Storyboard.SetTargetProperty(appear, "Opacity");
            board.Children.Add(appear);
        }

        if (ghostSoundShift is not null && Math.Abs(GrowSoundSlideOut - soundShiftNow) > 0.5)
        {
            Timeline slide = GrowTimeline(soundShiftNow, GrowSoundSlideOut, GrowBadgeFadeMilliseconds, 0, entering: false);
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

            // 角标钉回 1：这枚替身下次被交接重用时，基准值才是干净的
            foreach (var badge in ghostBadges)
            {
                badge.Element.Opacity = 1;
            }

            // 右下角这组钉回静态：时长贴边、声音收没了（下次交接重用时基准才干净）
            if (ghostDurationShift is not null)
            {
                ghostDurationShift.X = 0;
            }

            if (ghostSoundBadge is not null)
            {
                ghostSoundBadge.Opacity = 0;
            }

            if (ghostSoundShift is not null)
            {
                ghostSoundShift.X = GrowSoundSlideOut;
            }

            // 两层底钉在落点：下次交接若不重设，替身一露就是上一发的终态
            if (ghostRest is not null)
            {
                ghostRest.Opacity = 1;
            }

            if (ghostHighlight is not null)
            {
                ghostHighlight.Opacity = 0;
            }

            GrowGhost.Clip = null;   // 裁框摘掉：下一次交接重用时别把上一张的切口压在下一张上
            GrowGhost.Visibility = Visibility.Collapsed;   // Content 留着不清：这一枚已经看不见了，下次交接会被覆盖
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
    /// 所以每一发 ViewChanged 都补一次位 —— 收回去的那一秒里它跟着卡片一起走，终点还是那张卡的格子。
    /// </summary>
    private void RepositionGrowOverlays()
    {
        PlaceGrowOverlay(GrowFloat, _growCard ?? _growClosingCard);
        PlaceGrowOverlay(GrowGhost, _ghostCard);
    }

    /// <summary>
    /// 给收回那一路装"渐裁"：把浮层落回卡面时该被列表切到的那一块装成 Clip，返回要演回 0 的那枚平移。
    /// 目的只有一个 —— 撤层那一帧，浮层的可见区与底下那张固态卡逐像素一致，不再有"少一块"的切割感。
    /// 卡没被切、或同一根轴两头都被切（一枚刚性平移演不出两条边各自的量），就返回 null 退回不裁。
    /// </summary>
    private TranslateTransform? ArmRetractClip(ContentPresenter presenter, FrameworkElement? card)
    {
        if (card is null || card.ActualWidth <= 0 || card.ActualHeight <= 0)
        {
            presenter.Clip = null;
            return null;
        }

        // 终点格子 = 卡面那一格（Canvas.Left/Top 全程不动，落回去就是它）；宽取浮层当下、高取当下撑开的那一格
        Rect slot = new(Canvas.GetLeft(presenter), Canvas.GetTop(presenter), card.ActualWidth, card.ActualHeight);
        TranslateTransform? clip = HoverGrowKit.RetractClip(
            presenter, slot, HoverGrowKit.ListViewport(card, PreviewHost), presenter.ActualWidth, presenter.ActualHeight);
        if (clip is not null)
        {
            App.Log($"[grow] 渐裁 平移={clip.X:F0},{clip.Y:F0} 格子={slot.X:F0},{slot.Y:F0},{slot.Width:F0},{slot.Height:F0}");
        }

        return clip;
    }

    /// <summary>按卡片的当下格子摆一枚浮层（与 ShowGrowCard 第一次摆放同一口径：左上角直接取格子）。</summary>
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

    /// <summary>换号这种"整页瞬态作废"的场合：替身直接切掉，不等它演完收缩（屏上不许留旧账号那张卡）。</summary>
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

    /// <param name="caller">调用者方法名，只为那行取证日志；由编译器填，不走栈回溯。</param>
    private void HideGrowCard([System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        FrameworkElement? source = _growCard;
        if (source is null && !_growShowing)
        {
            return;   // 没浮着、也没在收：什么都不用做
        }

        _growCard = null;

        // 收缩一开始就把视频的源收掉：换卡交接那条路控件离树 Unloaded 也停在这一拍，两边同口径 ——
        // 收缩这一秒演的是封面。不停它，收完之后 Content 还留在树里，视频就在看不见的地方接着播。
        _growVideo.Source = string.Empty;

        // 进度标尺跟着收：收缩/换卡这一秒演的是封面，不该挂着一条停在半截的进度
        if (FindByName(GrowFloat, "GrowSeekHost") is { } seekHost)
        {
            seekHost.Visibility = Visibility.Collapsed;
        }

        HideGrowSeekTip();

        if (_growFace is { } face)
        {
            face.Opacity = 1;   // 被浮卡压住的那一层先归位，让下面的卡在收缩动画里就回来
        }

        _growFace = null;

        // 临时取证（浮层这一轮定位完就拆）：谁把浮卡收掉的，一眼看出是不是"刚浮起就被顺路收"。
        // 名字由 [CallerMemberName] 由编译器填 —— 原来那发 StackTrace().GetFrame(1).GetMethod()
        // 在 AOT 下是 IL2026（RequiresUnreferencedCode，裁剪掉元数据后拿不到方法名），换掉正好也省一次栈回溯。
        App.Log($"[grow] hide ← {caller}");

        _growShowing = false;
        _growClosing = true;
        _growClosingCard = source;

        // 收缩这一秒里这一层还在，先关掉命中测试，别让它挡着指针进底下的卡
        GrowHost.IsHitTestVisible = false;
        AnimateGrowFloat(show: false);
    }

    /// <summary>
    /// 指针离开浮卡。被压住的那一层是透明的、收不到自己的 PointerExited，
    /// 所以悬停态（大卡预览）得在这条路上一起收掉。
    /// 只在指针还没落到别的卡上时收 —— 换卡时新卡已经把自己登记进 _hoveredCard 了，别误伤。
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
        if (GrowFloat.Content is not FeaturedRow row)
        {
            return;
        }

        HideGrowCard();
        ClearHoveredCard();
        OpenRow(row);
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

    /// <summary>浮层视频的播放进度：标尺跟着走。有进度说明真有画面，这一拍才把标尺露出来。</summary>
    private void OnGrowVideoProgressChanged(object? sender, double ratio)
    {
        if (!_growShowing || _growClosing)
        {
            return;
        }

        if (FindByName(GrowFloat, "GrowSeekHost") is not { } host
            || FindByName(host, "GrowSeekBar") is not ProgressBar bar)
        {
            return;
        }

        if (host.Visibility != Visibility.Visible)
        {
            host.Visibility = Visibility.Visible;
        }

        bar.Value = ratio;
    }

    /// <summary>浮层进度条：按下即定位，按住拖动持续跟手，拖动期间在标尺上方跟一枚时长提示。
    /// 只吃标尺那 14px，视频面其余部分照旧交给浮层。</summary>
    private void OnGrowSeekPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement strip)
        {
            return;
        }

        strip.CapturePointer(e.Pointer);
        SeekGrowVideo(strip, e);
        e.Handled = true;
    }

    private void OnGrowSeekMoved(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement strip || strip.PointerCaptures is not { Count: > 0 })
        {
            return;
        }

        SeekGrowVideo(strip, e);
        e.Handled = true;
    }

    private void OnGrowSeekReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement strip)
        {
            strip.ReleasePointerCapture(e.Pointer);
        }

        HideGrowSeekTip();
        e.Handled = true;
    }

    /// <summary>指针捕获被系统收走（切窗口/触控取消）：提示别挂在屏上。</summary>
    private void OnGrowSeekCaptureLost(object sender, PointerRoutedEventArgs e) => HideGrowSeekTip();

    /// <summary>点进度条只定位，不冒到浮层那枚"点卡进播放页"。</summary>
    private void OnGrowSeekTapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;

    private void SeekGrowVideo(FrameworkElement strip, PointerRoutedEventArgs e)
    {
        double width = strip.ActualWidth;
        if (width <= 0)
        {
            return;
        }

        double x = Math.Clamp(e.GetCurrentPoint(strip).Position.X, 0, width);
        double ratio = x / width;
        _growVideo.Seek(ratio);
        if (FindByName(GrowFloat, "GrowSeekBar") is ProgressBar bar)
        {
            bar.Value = ratio;
        }

        UpdateGrowSeekTip(x, ratio, width);
    }

    /// <summary>拖动提示：这一格对应的时长；横向跟着指针，夹在封面里别飘出去。</summary>
    private void UpdateGrowSeekTip(double x, double ratio, double width)
    {
        if (FindByName(GrowFloat, "GrowSeekTip") is not { } tip
            || FindByName(tip, "GrowSeekTipText") is not TextBlock text)
        {
            return;
        }

        // 总时长优先取预览真实量到的；还没量到就退回卡面那枚时长角标的数
        double total = _growVideo.DurationSeconds;
        if (!(total > 0) && GrowFloat.Content is FeaturedRow row)
        {
            total = row.Card.DurationMs / 1000.0;
        }

        text.Text = SeekClock(total * ratio);
        tip.Visibility = Visibility.Visible;
        tip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double tipWidth = tip.DesiredSize.Width;
        if (tip.RenderTransform is TranslateTransform move)
        {
            move.X = Math.Clamp(x - tipWidth / 2, 0, Math.Max(0, width - tipWidth));
        }
    }

    private void HideGrowSeekTip()
    {
        if (FindByName(GrowFloat, "GrowSeekTip") is { } tip)
        {
            tip.Visibility = Visibility.Collapsed;
        }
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

    /// <summary>
    /// 浮层的展开/收缩动画：缩放 <see cref="GrowCardRestScale"/> ↔ <see cref="GrowCardScale"/>（曲线见
    /// <see cref="GrowTimeline"/>），展开时把多出来那两截的高度（标题 40 ↔ 整条标题的实测高、"更多信息"0 ↔ 实测）
    /// 撑到位（<see cref="DependentTimeline"/>，布局属性只能这么走）—— 盒子涨到哪儿字就露到哪儿，
    /// 这两块的透明度全程不动。整层也不参与透明度动画：浮层是实心卡片，淡入那一段会让底下邻卡透上来。
    /// 收缩走同一套的反向（<see cref="AddGrowRetract"/>）：那两截落回 Closed 与整层缩小同时跑 ——
    /// 只缩整层的话，向下展开的那块会一直撑在外面。
    /// 收缩要等 Completed 才把 GrowHost 收起来；代次兜住"动画没跑完又被叫去展开新卡"，
    /// 否则旧那发的收尾会把刚展开的新浮层收掉。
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

        // 两枚角标的透明度同理：淡到一半被打断的，接着那半个透明度走
        var currentBadges = GrowBadgeNames
            .Select(name => FindByName(GrowFloat, name))
            .Where(element => element is not null)
            .Select(element => (Element: element!, Opacity: element!.Opacity))
            .ToList();

        // 右下角这一组（时长 + 声音）的位移与显隐当下值也要在 Stop 之前读 —— 打断续接同一条口径
        var durationShift = (FindByName(GrowFloat, "GrowDurationBadge") as FrameworkElement)?.RenderTransform as TranslateTransform;
        var soundBadge = FindByName(GrowFloat, "GrowSoundBadge");
        var soundShift = soundBadge?.RenderTransform as TranslateTransform;
        double durationShiftNow = durationShift?.X ?? 0;
        double soundOpacityNow = soundBadge?.Opacity ?? 0;
        double soundShiftNow = soundShift?.X ?? 0;

        // 两层底的当前值：收缩到一半被打断时接着那一半走
        var (restFill, highlightFill) = GrowFills(GrowFloat);
        double restNow = restFill?.Opacity ?? 1;
        double highlightNow = highlightFill?.Opacity ?? 0;

        _growBoard?.Stop();
        _growBoard = null;

        // 上一发的 HoldEnd 一停就撒手，那两截的高度基准值先钉在当前，收缩时才不会整块闪回
        foreach (var part in currentOpen)
        {
            part.Element.Height = part.Height;
        }

        // 角标的基准值也钉回当下：否则一撒手就闪回上一发淡完的 0 或 1
        foreach (var badge in currentBadges)
        {
            badge.Element.Opacity = badge.Opacity;
        }

        // 右下角这组的基准值同样钉回当下，停掉上一发时不闪回
        if (durationShift is not null)
        {
            durationShift.X = durationShiftNow;
        }

        if (soundBadge is not null)
        {
            soundBadge.Opacity = soundOpacityNow;
        }

        if (soundShift is not null)
        {
            soundShift.X = soundShiftNow;
        }

        // 两层底的基准值一起钉住，停掉上一发时不闪回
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

        // 收回那一路把"渐裁"装上并演回 0（与缩放同时长同曲线）：浮层一路落回卡面，被列表切掉那一截也一路被裁掉，
        // 到终点正好只剩固态卡本来露得出的那一块。展开那一路不装（ShowGrowCard 把 Clip 摘了）。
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

        // 整层的透明度一动不动：浮层是实心卡片，淡入那一段会让底下的邻卡透上来。
        // 多出来的那两截（标题超出部分、计数那一行）也只长高度，不动透明度。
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

            // 盒子从卡面大小撑到实测高度：涨多少露多少，那两行不做淡入
            foreach (var part in _growOpenParts)
            {
                part.Element.Height = part.Closed;   // 第一帧：这块占 Closed，盒子正好等于卡面（ShowGrowCard 也这么摆）

                Timeline open = DependentTimeline(part.Closed, part.Full, GrowExtraOpenMilliseconds, 0);
                Storyboard.SetTarget(open, part.Element);
                Storyboard.SetTargetProperty(open, "Height");
                board.Children.Add(open);
            }
        }
        else
        {
            // 收缩要把向下撑开的那块一起收回去（高度落回 Closed，与整层缩小同时跑，透明度一律不动）
            AddGrowRetract(board, _growOpenParts.Select(part => (part.Element, part.Closed)).ToList());

            // 高亮消失也走动画：高亮层淡出、常态层同时淡入，落地正好是底下那张卡的常态
            AddGrowFillFade(board, restFill, highlightFill, restNow, highlightNow);
        }

        // 封面两枚角标：打开时淡出（视频起播后卡面干净）、收起时淡回。淡全程浮层是实心的、又比卡面大，
        // 固态卡被整个盖住，这份淡的角标旁边没有第二份看得见的同类。
        foreach (var badge in currentBadges)
        {
            Timeline fade = new DoubleAnimation
            {
                From = badge.Opacity,
                To = show ? 0.0 : 1.0,
                Duration = TimeSpan.FromMilliseconds(GrowBadgeFadeMilliseconds),
            };
            Storyboard.SetTarget(fade, badge.Element);
            Storyboard.SetTargetProperty(fade, "Opacity");
            board.Children.Add(fade);
        }

        // 右下角这一组（时长 + 声音）：展开时长往左挪给声音腾位置（随后照常淡出），声音从右缘滑进来；
        // 收缩时长滑回贴边、把声音挤出右缘（声音往右滑的同时隐掉）。位移与缩放同一曲线，显隐与角标同拍。
        if (durationShift is not null)
        {
            double toX = show ? -GrowSoundSlot : 0;
            if (Math.Abs(toX - durationShiftNow) > 0.5)
            {
                Timeline move = GrowTimeline(durationShiftNow, toX, GrowBadgeFadeMilliseconds, 0, show);
                Storyboard.SetTarget(move, durationShift);
                Storyboard.SetTargetProperty(move, "X");
                board.Children.Add(move);
            }
        }

        if (soundBadge is not null)
        {
            Timeline appear = new DoubleAnimation
            {
                From = soundOpacityNow,
                To = show ? 1.0 : 0.0,
                Duration = TimeSpan.FromMilliseconds(GrowBadgeFadeMilliseconds),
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
                Timeline slide = GrowTimeline(soundShiftNow, toX, GrowBadgeFadeMilliseconds, 0, show);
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
                    // 撑到位之后把高度钉成展开值（不还 Auto：短标题的 Auto 比 40 小，一还盒子就往回缩一格）
                    foreach (var part in _growOpenParts)
                    {
                        part.Element.Height = part.Full;
                    }

                    // 角标钉在淡完的 0：HoldEnd 早晚要撒手，基准值不钉好就会闪回 1
                    foreach (var badge in currentBadges)
                    {
                        badge.Element.Opacity = 0;
                    }

                    // 右下角这组钉在展开态：时长让完位、声音贴边满上
                    if (durationShift is not null)
                    {
                        durationShift.X = -GrowSoundSlot;
                    }

                    if (soundBadge is not null)
                    {
                        soundBadge.Opacity = 1;
                    }

                    if (soundShift is not null)
                    {
                        soundShift.X = 0;
                    }

                    // 两层底钉在"高亮满上"：下次收缩从这里起淡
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

            // 收回去的那两截钉在 Closed：HoldEnd 早晚要撒手，基准值不钉好就会闪回撑开的位置
            foreach (var part in _growOpenParts)
            {
                part.Element.Height = part.Closed;
            }

            // 角标钉回 1：下次展开第一帧要与卡面重合
            foreach (var badge in currentBadges)
            {
                badge.Element.Opacity = 1;
            }

            // 右下角这组钉回静态：时长贴边（与卡面重合）、声音收没了
            if (durationShift is not null)
            {
                durationShift.X = 0;
            }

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
    /// 收缩时的反向那一段：撑开的那两截高度落回 <c>Closed</c>（<paramref name="openParts"/>，标题 40 /
    /// "更多信息" 0），与整层缩小同时跑；透明度一律不动。
    /// 基准值在调用前已经钉成当前值，所以这里从"当前高度"起收，不是从 Full 起收 ——
    /// 撑到一半就被叫去收缩的，接着那一半收。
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
    /// 布局属性（Height 这一类）用的补间，以及 Fluent motion 那两条三次贝塞尔：
    /// 口径都在 <see cref="HoverGrowKit"/>，本页只留名字（AI 抖音页的浮卡走同一份，两页不许把曲线抄成两本账）。
    /// </summary>
    private static Timeline DependentTimeline(double from, double to, int milliseconds, int delayMilliseconds) =>
        HoverGrowKit.Dependent(from, to, milliseconds, delayMilliseconds);

    private static Timeline GrowTimeline(double from, double to, int milliseconds, int delayMilliseconds, bool entering) =>
        HoverGrowKit.Timeline(from, to, milliseconds, delayMilliseconds, entering);

    /// <summary>
    /// 把缩放原点按"整页塞不塞得下"偏一偏（算法在 <see cref="HoverGrowKit.BiasOrigin"/>）：
    /// 多出来那一圈往有空间的那侧长，位置一动不动。区间容得下理想值（封面中心）就一点都不偏 ——
    /// 绝大多数卡片走的是这一条，观感与原来一致。两头都不够（卡片本来就快占满一页）时保持理想值：
    /// 宁可被窗口切掉一点，也不动第一帧。
    /// </summary>
    private Point BiasOrigin(Point ideal, Rect slot, double width, double height) =>
        HoverGrowKit.BiasOrigin(ideal, slot, width, height, GrowPageBounds(), GrowCardScale);

    /// <summary>
    /// 浮层的参照边界 = 外壳那一整页（页头 + 页签条 + 列表）：浮层画在列表之外、不裁，
    /// 往上长时可以盖过页签条 —— 与拆页前拿整页 Root 量出来的区间一致。
    /// 拿不到外壳（参数没送来）就退回本页这块内容区。
    /// </summary>
    private Rect GrowPageBounds()
    {
        if (_args is { Bounds: { } bounds }
            && bounds.ActualWidth > 0 && bounds.ActualHeight > 0
            && VisualTreeHelper.GetParent(PreviewHost) is not null)
        {
            return bounds.TransformToVisual(PreviewHost)
                .TransformBounds(new Rect(0, 0, bounds.ActualWidth, bounds.ActualHeight));
        }

        return new Rect(0, 0, PreviewHost.ActualWidth, PreviewHost.ActualHeight);
    }

    /// <summary>
    /// 标题最多给几行：列表视口里能完整看到几行，就给它这么多行 × <see cref="GrowTitleLinesPerVisibleRow"/>，
    /// 下限是卡面那两行（第一帧要与卡面逐像素重合，再挤也不动它）。
    /// 量不到视口或行距（还没布局）就回 0 —— 这一发不限行，照旧整条露出。
    /// </summary>
    private int GrowTitleLinesAllowed()
    {
        double viewport = FeedScroll.ViewportHeight > 0 ? FeedScroll.ViewportHeight : FeedScroll.ActualHeight;
        double pitch = FeaturedGridLayout.RowPitch(GrowLayoutWidth());
        if (viewport <= 0 || pitch <= 0)
        {
            return 0;
        }

        return Math.Max(GrowCardTitleLines, (int)Math.Floor(viewport / pitch) * GrowTitleLinesPerVisibleRow);
    }

    /// <summary>网格的内容宽：与骨架屏补格数同一把尺子（先取 repeater 自己的宽，量不到再按视口扣掉那圈内缩）。</summary>
    private double GrowLayoutWidth()
    {
        double width = FeaturedRepeater.ActualWidth;
        if (width > 0)
        {
            return width;
        }

        return FeedScroll.ViewportWidth > 48 ? FeedScroll.ViewportWidth - 48 : FeedScroll.ActualWidth - 48;
    }

    /// <summary>
    /// 标题一行的实测高（BodyTextBlockStyle 的行高，与卡宽无关）：临时限成一行、排一次、读高度，
    /// 再撒回不限行补排一次。这几拍都在 <c>ShowGrowCard</c> 同一发里同步走完，不会露出中间帧；
    /// 量到一次就记进 <see cref="_growTitleLine"/>，之后每次悬停只是读个数。
    /// </summary>
    private double GrowTitleLineHeight(TextBlock title)
    {
        if (_growTitleLine > 0)
        {
            return _growTitleLine;
        }

        title.MaxLines = 1;
        GrowFloat.UpdateLayout();
        _growTitleLine = title.ActualHeight;
        title.MaxLines = 0;
        GrowFloat.UpdateLayout();
        return _growTitleLine;
    }

    /// <summary>缩放原点 = 封面那一格的中心（算法在 <see cref="HoverGrowKit.CoverCenterOrigin"/>）：
    /// 这样展开时封面钉在原地，只有下面与两侧长出去；拿不到封面（模板没实例化）就退回整张的中心。</summary>
    private Point CoverCenterOrigin(double floatHeight) =>
        HoverGrowKit.CoverCenterOrigin(GrowFloat, FindByName(GrowFloat, "GrowCover"), floatHeight);

    private void OnCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || id.Length == 0)
        {
            return;
        }

        FeaturedRow? row = Rows.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
        if (row is not null)
        {
            OpenRow(row);
        }
    }

    /// <summary>进播放页的导航在主窗口那枚 Frame 上，本页在子 Frame 里拿不到；由外壳传进来的回调代劳。
    /// 上下文用本页自己那本 Rows：转场里 ViewModel.Items 可能已经换成新分类的了。</summary>
    private void OpenRow(FeaturedRow row) => _args?.OpenVideo(row, Rows.ToList());

    private void OnCopyVideoLink(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0)
        {
            CopyText("https://www.douyin.com/video/" + id);
        }
    }

    /// <summary>弹层挂在独立顶层、不跟着主窗根元素的运行期主题翻，开一次补一次（算法在 App.ApplyFlyoutTheme）。</summary>
    private void ThemeRefresh_Opened(object sender, object e) => App.ApplyFlyoutTheme(sender, e);

    private async void OnOpenVideoInBrowser(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0)
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri("https://www.douyin.com/video/" + id));
        }
    }

    private void OnCopyVideoId(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0)
        {
            CopyText(id);
        }
    }

    private static void CopyText(string text)
    {
        DataPackage package = new();
        package.SetText(text);
        Clipboard.SetContent(package);
    }

    /// <summary>按 x:Name 在子树里找一件浮卡部件（两层底、撑开那几截、视频占位都靠名字拿）。
    /// 实现共用 <see cref="HoverGrowKit.FindByName"/>：AI 抖音页那枚浮卡走的是同一套找法。</summary>
    private static FrameworkElement? FindByName(DependencyObject root, string name) =>
        HoverGrowKit.FindByName(root, name);
}
