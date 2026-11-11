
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

/// <summary>
/// 导航参数：看关注还是粉丝。两个档位是同一套接口（<c>user/following/list</c> / <c>user/follower/list</c>）。
/// <paramref name="OwnerSecUid"/> 空＝自己的名单；非空＝他人主页那一份（服务端按 sec_uid 认人，
/// 2026-11-10 实测：接口认，但对方开了隐私会回 2096「列表不可见」）。
/// <paramref name="OwnerNickname"/> 只用于页头那句归属说明。
/// <paramref name="Probe"/> 是他人主页进来时已经跑起来的那份预取：能看就把第一页直接铺上，
/// 隐私不可见时主页根本不会导航到这里；传 null（自己的主页）则按老路现取。
/// </summary>
public sealed record UserRelationArgs(
    bool Followers, string OwnerNickname = "", string OwnerSecUid = "", RelationListProbe? Probe = null);

/// <summary>
/// 关注 / 粉丝列表页。从主页点头部那两个数进来，点卡片进对方主页，返回回主页。
/// 他人主页进页面时已把两份名单的第一页预取好（<see cref="RelationListProbe"/>），本页直接吃那一发。
/// 页面本身是 Enabled：留不留实例由内存档位的 Frame.CacheSize 上限与水位决定，GoBack 才复用。
/// 卡片底部那对按钮直接关注/取关（状态由行对象通知，写链见 <see cref="UserRelationViewModel.ToggleFollowAsync"/>）。
/// </summary>
public sealed partial class UserRelationPage : Page
{
    public UserRelationViewModel ViewModel { get; } = new();

    private bool _started;

    /// <summary>这个缓存实例眼下装的是哪份名单（归属 sec_uid + 档位）。GoBack 复用时要对得上。</summary>
    private string _listKey = string.Empty;

    /// <summary>看的是谁的名单（空＝自己的）。换档重拉时要原样带回去。</summary>
    private string _ownerSecUid = string.Empty;

    private string _ownerNickname = string.Empty;

    /// <summary>主页预取的那两页（换档时另一档也能直接用，不再发请求）。</summary>
    private RelationListProbe? _probe;

    /// <summary>
    /// 页头 SelectorBar 与导航参数同步完之前为 false：那一拍把选中项摆到参数那一档会触发去加载
    /// （SelectedItem 与 IsSelected 双向联动），不算用户切档，一律忽略。
    /// </summary>
    private bool _ready;

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _tipTimer;

    public UserRelationPage()
    {
        InitializeComponent();
        ViewModel.Tip += ShowTip;

        // 悬停延迟这一发是单次定时器（浮卡那节），只造一次
        _growTimer = DispatcherQueue.CreateTimer();
        _growTimer.IsRepeating = false;
        _growTimer.Tick += OnGrowTimerTick;
    }

    /// <summary>离开页面：浮卡与替身都是"这一页的瞬态"，直接切掉，别把旧账号的名字留在下一屏上。</summary>
    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        HideGrow();
        ResetGhost();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not UserRelationArgs args)
        {
            return;
        }

        string key = (args.OwnerSecUid ?? string.Empty) + "|" + (args.Followers ? "fans" : "follow");

        // 页面实例能从 Frame 池里回来的只有 GoBack：同一份名单就保住已翻到的页、搜索词与滚动位置，
        // 一次网络请求都不发（这正是「返回时不再清空重填」那一拍）。
        //
        // 反过来，从主页重新点入口是 NavigationMode.New，哪怕同一个人也算新的一趟：
        // 对方可能刚改过隐私 / 名单，而且主页那一趟的预取（Probe）是新的，正好用最新第一页重铺。
        // 换人、换档（key 不同）同理，一律重拉——缓存实例最容易出的错就是把上一个人的名单摆出来。
        if (_started && e.NavigationMode == NavigationMode.Back
            && string.Equals(key, _listKey, StringComparison.Ordinal))
        {
            return;
        }

        _started = true;
        _listKey = key;
        _ownerSecUid = args.OwnerSecUid ?? string.Empty;
        _ownerNickname = args.OwnerNickname ?? string.Empty;
        _probe = args.Probe;

        // 新的一趟回顶：缓存实例可能停在上一趟滚到一半的位置；浮卡/替身也再兜一次底
        ListScroll.ChangeView(null, 0, null);
        HideGrow();

        // 先把两档的选中态摆到参数那一档——这一拍的事件不算用户操作。
        // 缓存复用时 _ready 已经是 true，不临时收起来，SelectorBar 会替我们多发一次 LoadAsync。
        _ready = false;
        if (args.Followers)
        {
            FollowersModeItem.IsSelected = true;
        }
        else
        {
            FollowingModeItem.IsSelected = true;
        }

        _ready = true;
        _ = ViewModel.LoadAsync(args.Followers, _ownerSecUid, _ownerNickname, _probe);
    }

    /// <summary>
    /// 页头 SelectorBar：关注 / 粉丝 在同一页内直接换档（两档同构，看谁由 <see cref="_ownerSecUid"/> 定）。
    /// 换档就重拉第一页（<see cref="UserRelationViewModel.LoadAsync"/> 会清账、清游标、作废旧请求），
    /// 滚动位置跟着回顶。排列方式不在这条链上，切档后保持原样。
    /// </summary>
    private void OnRelationSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_ready || sender.SelectedItem is null)
        {
            return;
        }

        bool followers = ReferenceEquals(sender.SelectedItem, FollowersModeItem);
        if (followers == ViewModel.IsFollowers)
        {
            return;
        }

        ListScroll.ChangeView(null, 0, null);
        HideGrow();   // 换档等于换一批人，浮着的那张已经不对应任何行
        _ = ViewModel.LoadAsync(followers, _ownerSecUid, _ownerNickname, _probe);
    }

    /// <summary>滚到底续页（<c>max_time</c> 游标）；留 400px 提前量。</summary>
    private void OnScrollChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        // 浮卡按锚卡的当下格子补位：列表一动它跟着走，卡片整张滚出视口才收。
        // 上一版是"滚一下就收"，稍微动一下滚轮浮卡就没了 —— 精选页不是这么演的。
        RepositionGrowOverlays();

        double room = ListScroll.ScrollableHeight - ListScroll.VerticalOffset - ListScroll.ViewportHeight;
        if (room < 400)
        {
            _ = ViewModel.LoadMoreAsync();
        }
    }

    private void OnRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string secUid } && secUid.Length > 0)
        {
            UserProfilePage.Open(Frame, secUid);
        }
    }

    /// <summary>未关注 / 可回关那一枚：点下去就是关注。</summary>
    private async void OnFollowClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: UserRelationRow row })
        {
            await ViewModel.ToggleFollowAsync(row);
        }
    }

    /// <summary>已关注（含互关）那一枚：点下去是取关，与主页「已关注」同一口径（没有二次确认）。</summary>
    private async void OnUnfollowClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: UserRelationRow row })
        {
            await ViewModel.ToggleFollowAsync(row);
        }
    }

    // ── 悬停展开卡 ─────────────────────────────────────────────────────
    // 口径照精选页（Views/FeaturedFeedPage.xaml.cs 的 ShowGrowCard / AnimateGrowFloat /
    // RepositionGrowOverlays / RetireIntoGhost）。关系卡没有封面与视频，能展开的就是"卡面放不下、
    // 被截断的那几段"：
    //   ① 签名：卡面上 MaxLines=1，展开后放开限行、高度从一行撑到整段；
    //   ② 抖音号 / 关注数 / 作品数：卡面上没有，包在 GrowExtra 里，高度 0 → 实测值。
    // 两段都是布局属性补间（HoverGrowKit.Dependent），与整层缩放 1 → 1.16 同时跑：盒子涨到哪儿
    // 字就露到哪儿。上一版的病根是"一上来就把整张详情卡摆出来再放大"——第一帧比卡面高、比卡面宽，
    // 铺上去那一眼就是跳变，后面的放大只是把跳变放大。
    //
    // 另外三条也是从精选页搬来的，缺一条就露馅：
    // · 滚动不收起，按锚卡当下的格子补位（RepositionGrowOverlays）；卡片整张滚出视口才收。
    // · 浮层画在列表之外，滚轮冒泡不到 ScrollViewer，要手动转给列表。
    // · 换卡时旧的那张交接给 GrowGhost 把收缩演完，新的一张从卡面大小展开。
    //
    // 单列（整宽行）不做浮卡：那是列表行不是卡片，行本来就没有底色与描边，
    // "第一帧与卡面重合"这条在最基本的底色上就不成立；浮起一张有底色的卡反而像贴上去的。

    /// <summary>悬停停满这一拍才浮（扫过去的一排不该每张都弹）。</summary>
    private const int HoverGrowDelayMilliseconds = 500;

    /// <summary>已经浮着一张时滑到邻卡：再等 0.1 秒就换新的那张（与精选页同一个数）。</summary>
    private const int HoverGrowSwitchDelayMilliseconds = 100;

    /// <summary>展开与收起各自一拍（取精选页的实测值，别用 kit 里那一秒的整页档）。</summary>
    private const int GrowMilliseconds = 800;
    private const int CollapseMilliseconds = 1000;

    private const double GrowCardScale = HoverGrowKit.CardScale;
    private const double GrowCardRestScale = HoverGrowKit.CardRestScale;

    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _growTimer;

    /// <summary>指针此刻停在哪张卡上（延迟到点要复核，扫过去的一排不能在抬手后还弹出来）。</summary>
    private FrameworkElement? _hoverCard;

    private FrameworkElement? _growCard;
    private FrameworkElement? _growClosingCard;

    /// <summary>浮层现在是展开的（含展开动画期间）。收起动画期间为 false。</summary>
    private bool _growShowing;

    /// <summary>正在演收起（这段时间里再进卡只等 0.1 秒就换新的）。</summary>
    private bool _growClosing;

    private Storyboard? _growBoard;
    private int _growAnimVersion;

    /// <summary>展开到位后整张浮层要挪多少才进窗口（卡片被列表某条边切掉时用）。</summary>
    private Point _growShift;

    /// <summary>
    /// 上下展开的上移量 = 撑开总量的一半。内容撑开 Δ 时 Canvas.Top 不动、底边向下长 Δ；
    /// 整层同时上移 Δ/2，盒子中心就留在卡面中心 —— 顶边向上 Δ/2、底边向下 Δ/2。
    /// </summary>
    private double _growLift;

    /// <summary>比卡面多出来的那几段：元素、名字、收起时的高度、展开后的高度。</summary>
    private readonly List<(FrameworkElement Element, string Name, double Closed, double Full)> _growOpenParts = new();

    /// <summary>被浮层压住的那一层卡面（只收 CardFace，不收挂着指针事件的外壳）。</summary>
    private FrameworkElement? _growFace;

    private Storyboard? _ghostBoard;
    private FrameworkElement? _ghostCard;
    private int _ghostVersion;

    /// <summary>卡面指针进入：起延迟；已浮着一张时直接换新的那张。</summary>
    private void OnCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement card || card.Tag is not UserRelationRow)
        {
            return;
        }

        if (!ViewModel.IsGrid)
        {
            return;   // 单列不做浮卡（见本节开头最后一条）
        }

        if (_growShowing && ReferenceEquals(card, _growCard))
        {
            return;
        }

        _hoverCard = card;
        _growTimer.Stop();
        _growTimer.Interval = TimeSpan.FromMilliseconds(
            _growShowing || _growClosing ? HoverGrowSwitchDelayMilliseconds : HoverGrowDelayMilliseconds);
        _growTimer.Start();
    }

    /// <summary>
    /// 卡面指针离开只撤掉还没到点的等待，不收已经浮起来的那一枚：浮卡一浮起就盖在卡面上，
    /// 指针随之从卡上退出，这一发是必然发生的——跟着收就是"浮起→退出→再浮起"的死循环。
    /// 真正收卡的是浮卡自己的 <see cref="OnGrowPointerExited"/>。
    /// </summary>
    private void OnCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(sender, _hoverCard))
        {
            _hoverCard = null;
            _growTimer.Stop();
        }
    }

    private void OnGrowTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (_hoverCard is not { } card || card.Tag is not UserRelationRow row || !card.IsLoaded)
        {
            _hoverCard = null;
            return;
        }

        ShowGrow(card, row);
    }

    /// <summary>浮卡上的按钮：点完先收卡再发写链（状态由行对象通知回卡面）。</summary>
    private async void OnGrowFollowClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: UserRelationRow row })
        {
            HideGrow();
            await ViewModel.ToggleFollowAsync(row);
        }
    }

    private async void OnGrowUnfollowClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: UserRelationRow row })
        {
            HideGrow();
            await ViewModel.ToggleFollowAsync(row);
        }
    }

    private void OnGrowPointerExited(object sender, PointerRoutedEventArgs e) => HideGrow();

    /// <summary>整张浮卡也是"进对方主页"的命中区（与卡面同一个落点）。</summary>
    private void OnGrowTapped(object sender, TappedRoutedEventArgs e)
    {
        if (GrowFloat.Content is not UserRelationRow row)
        {
            return;
        }

        HideGrow();
        UserProfilePage.Open(Frame, row.SecUid);
    }

    /// <summary>
    /// 浮在卡上滚滚轮：浮层画在列表之外（GrowHost 是 ScrollViewer 的兄弟），滚轮事件冒泡不到
    /// ScrollViewer，所以这一发要手动转给列表 —— 一格推 <see cref="HoverGrowKit.WheelPixelsPerNotch"/> 像素。
    /// 转完当场把浮层收掉（一滚就收）：收缩动画照跑，而 GrowHost 一关命中测试，
    /// 下一发滚轮就落回底下的列表，走系统自己那套手感。
    /// </summary>
    private void OnGrowFloatWheel(object sender, PointerRoutedEventArgs e)
    {
        double delta = e.GetCurrentPoint(GrowFloat).Properties.MouseWheelDelta
            * HoverGrowKit.WheelPixelsPerNotch / HoverGrowKit.WheelNotch;
        double target = ListScroll.VerticalOffset - delta;

        ListScroll.ChangeView(null, Math.Max(0, target), null, true);
        HideGrow();
        e.Handled = true;
    }

    /// <summary>
    /// 浮展开卡：框就压在被悬停那枚卡的格子上（等大、同位，第一帧与固态卡重合），画在 GrowHost 这一层。
    /// 位置永远取格子；放大出去那一圈塞不进整页时，原点往有空间的那侧偏、整块再平移进窗口
    /// （HoverGrowKit.BiasOrigin / SlideShift）—— 位置一动不动，否则第一帧就对不上卡面。
    /// 展开是"上下各长一半"：内容撑开 Δ 的同时整层上移 Δ/2，缩放原点取卡心。
    /// </summary>
    private void ShowGrow(FrameworkElement card, UserRelationRow row)
    {
        if (card.ActualWidth <= 0 || card.ActualHeight <= 0 || VisualTreeHelper.GetParent(card) is null)
        {
            return;
        }

        // 上一张还浮着（或正在收）：先交给替身把收缩演完，这一枚才腾出来装新卡。
        // 交接必须在改 Content / 摆缩放之前 —— 它读的就是这一枚当下的值。
        if ((_growShowing || _growClosing) && !ReferenceEquals(_growCard, card))
        {
            RetireIntoGhost();
        }
        else
        {
            _growBoard?.Stop();
            _growBoard = null;
        }

        // 上一发撑开的高度先撒手，这一张的满高度才量得准
        foreach (var stale in _growOpenParts)
        {
            stale.Element.Height = double.NaN;
        }

        _growOpenParts.Clear();

        GrowFloat.Content = row;
        GrowFloat.Width = card.ActualWidth;
        GrowFloat.MinHeight = card.ActualHeight;

        // 第一帧：缩放摆回 1、平移归零（复用到一半的模板树可能停在上一发的终态）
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

        // 展开那一路不裁：浮层要能盖到列表之外。裁只在收回那一路装。
        GrowFloat.Clip = null;
        GrowHost.Visibility = Visibility.Visible;
        GrowFloat.UpdateLayout();

        // 两层底：打开那一眼 = 悬停高亮（与卡面被指到时同一支画刷）
        var (restFill, highlightFill) = GrowFills(GrowFloat);
        if (restFill is not null)
        {
            restFill.Opacity = 0;
        }

        if (highlightFill is not null)
        {
            highlightFill.Opacity = 1;
        }

        // 签名：卡面上被 MaxLines=1 截断。先放开量整段（Full），再收成一行量出（Closed）——
        // 展开时 Height 从 Closed 撑到 Full，字一行行露出来（TextBlock 自己会裁超出部分）。
        if (HoverGrowKit.FindByName(GrowFloat, "GrowSignature") is TextBlock signature
            && signature.Visibility == Visibility.Visible)
        {
            signature.MaxLines = 0;
            signature.Height = double.NaN;
            GrowFloat.UpdateLayout();
            double full = signature.ActualHeight;

            signature.MaxLines = 1;
            GrowFloat.UpdateLayout();
            double closed = signature.ActualHeight;

            signature.MaxLines = 0;   // 展开态不再截断
            signature.Height = closed;

            if (full > closed + 0.5)
            {
                _growOpenParts.Add((signature, "GrowSignature", closed, full));
            }
        }

        // Extra（抖音号、关注/作品数）：模板里 Height=0 收着，先放开量实测值再收回去
        if (HoverGrowKit.FindByName(GrowFloat, "GrowExtra") is { } extra)
        {
            extra.Height = double.NaN;
            GrowFloat.UpdateLayout();
            double full = extra.ActualHeight;
            extra.Height = 0;
            if (full > 0.5)
            {
                _growOpenParts.Add((extra, "GrowExtra", 0, full));
            }
        }

        // 第一帧：多出来的那几段全收回 Closed —— 盒子正好等于卡面
        foreach (var part in _growOpenParts)
        {
            part.Element.Height = part.Closed;
        }

        GrowFloat.UpdateLayout();

        Rect slot = card.TransformToVisual(GrowHost)
            .TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));

        // 展开到位的尺寸（含撑开段）：原点偏置与平移都按这一格算，不是按第一帧那一格
        double openDelta = _growOpenParts.Sum(part => part.Full - part.Closed);
        double fullHeight = GrowFloat.ActualHeight + openDelta;

        // 上下展开：内容撑开的 Δ 原本全加在底边（Canvas.Top 钉死在卡面格子上），看着就是"只往下长"。
        // 让整层同时上移 Δ/2，盒子中心留在卡面中心 —— 顶边向上 Δ/2、底边向下 Δ/2，与缩放同拍。
        // 缩放原点也回到卡片中心（原先取头像中心是为了让放大主要向下，现在要的正是上下对称）。
        _growLift = openDelta / 2;
        Rect liftSlot = new(slot.X, slot.Y - _growLift, slot.Width, slot.Height);

        Point origin = HoverGrowKit.BiasOrigin(
            new Point(0.5, 0.5), liftSlot, GrowFloat.ActualWidth, fullHeight, GrowPageBounds(), GrowCardScale);
        GrowFloat.RenderTransformOrigin = origin;
        Canvas.SetLeft(GrowFloat, slot.X);
        Canvas.SetTop(GrowFloat, slot.Y);

        // SlideShift 按"已经上移 _growLift"之后的框算还差多少才进窗口；
        // 展开动画里最终 shift.Y = _growShift.Y - _growLift，两笔合起来才是真正的落点。
        _growShift = HoverGrowKit.SlideShift(
            liftSlot, GrowFloat.ActualWidth, fullHeight, origin, GrowPageBounds(), GrowCardScale, 0);

        _growCard = card;
        _growShowing = true;
        _growClosing = false;
        _growClosingCard = null;
        GrowHost.IsHitTestVisible = true;

        // 原本那一层收掉：浮层压在它上面又比它大，两层一起画就是重影。
        // 只收 CardFace，外壳那枚透明 Grid 要留着——PointerEntered / PointerExited 挂在它身上，
        // 整枚收掉会当场补一发 PointerExited，悬停链被自己打断。
        _growFace = HoverGrowKit.FindByName(card, "CardFace");
        if (_growFace is not null)
        {
            _growFace.Opacity = 0;
        }

        App.Log($"[grow] show {row.Name} · 卡 {card.ActualWidth:0}×{card.ActualHeight:0}"
            + $" · 上下各 +{_growLift:0}px"
            + $" · 平移 {_growShift.X:0},{_growShift.Y:0}");

        AnimateGrow(show: true);
    }

    /// <summary>
    /// 换卡时把当前这一枚浮层原样交接给 <c>GrowGhost</c>，让旧的那张把收缩演完：
    /// 缩放、平移、撑开段的高度都在 Stop 之前读（一停手 HoldEnd 撒手，读到的就只是基准值）。
    /// 只留一枚替身：连换几张时，中间那发的收缩作废，由最新那发接管。
    /// </summary>
    private void RetireIntoGhost()
    {
        if (HoverGrowKit.ScaleOf(GrowFloat) is not { } live)
        {
            return;
        }

        double currentScale = live.ScaleX;
        Point currentShift = HoverGrowKit.ShiftOf(GrowFloat) is { } liveShift
            ? new Point(liveShift.X, liveShift.Y)
            : default;

        // 撑到一半的那几段：此刻是动画值，必须在 Stop 之前读完
        var handoff = _growOpenParts
            .Select(part => (part.Name, part.Closed, Height: part.Element.Height))
            .ToList();

        var (liveRest, liveHighlight) = GrowFills(GrowFloat);
        double restNow = liveRest?.Opacity ?? 1;
        double highlightNow = liveHighlight?.Opacity ?? 0;

        _growBoard?.Stop();
        _growBoard = null;

        // 上一发替身还缩着：先撒手 —— 它的 HoldEnd 会把下面写进去的基准值全压住
        _ghostBoard?.Stop();
        _ghostBoard = null;

        GrowGhost.Content = GrowFloat.Content;
        GrowGhost.Width = GrowFloat.Width;
        GrowGhost.MinHeight = GrowFloat.MinHeight;
        Canvas.SetLeft(GrowGhost, Canvas.GetLeft(GrowFloat));
        Canvas.SetTop(GrowGhost, Canvas.GetTop(GrowFloat));
        GrowGhost.RenderTransformOrigin = GrowFloat.RenderTransformOrigin;
        _ghostCard = _growCard ?? _growClosingCard;

        if (HoverGrowKit.ScaleOf(GrowGhost) is not { } ghost)
        {
            return;   // 模板根上带着缩放，走不到这条
        }

        ghost.ScaleX = currentScale;
        ghost.ScaleY = currentScale;

        TranslateTransform? ghostShift = HoverGrowKit.ShiftOf(GrowGhost);
        if (ghostShift is not null)
        {
            ghostShift.X = currentShift.X;
            ghostShift.Y = currentShift.Y;
        }

        GrowGhost.Visibility = Visibility.Visible;
        GrowGhost.UpdateLayout();

        // 模板是新生成的一棵：撑开段按名字接过来（接不上的从 Closed 起）
        foreach (var part in handoff)
        {
            if (HoverGrowKit.FindByName(GrowGhost, part.Name) is { } target)
            {
                target.Height = double.IsNaN(part.Height) ? part.Closed : part.Height;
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

        GrowGhost.UpdateLayout();

        int version = ++_ghostVersion;
        var board = new Storyboard();

        Timeline shrinkX = HoverGrowKit.Timeline(currentScale, GrowCardRestScale, CollapseMilliseconds, 0, false);
        Storyboard.SetTarget(shrinkX, ghost);
        Storyboard.SetTargetProperty(shrinkX, "ScaleX");
        board.Children.Add(shrinkX);

        Timeline shrinkY = HoverGrowKit.Timeline(currentScale, GrowCardRestScale, CollapseMilliseconds, 0, false);
        Storyboard.SetTarget(shrinkY, ghost);
        Storyboard.SetTargetProperty(shrinkY, "ScaleY");
        board.Children.Add(shrinkY);

        if (ghostShift is not null)
        {
            foreach ((string axis, double from) in new[] { ("X", currentShift.X), ("Y", currentShift.Y) })
            {
                if (Math.Abs(from) <= 0.5)
                {
                    continue;
                }

                Timeline slide = HoverGrowKit.Timeline(from, 0, CollapseMilliseconds, 0, false);
                Storyboard.SetTarget(slide, ghostShift);
                Storyboard.SetTargetProperty(slide, axis);
                board.Children.Add(slide);
            }
        }

        // 撑开段落回 Closed，与整层缩小同时跑
        foreach (var part in handoff)
        {
            if (part.Height <= part.Closed + 0.5
                || double.IsNaN(part.Height)
                || HoverGrowKit.FindByName(GrowGhost, part.Name) is not { } target)
            {
                continue;
            }

            Timeline close = HoverGrowKit.Dependent(part.Height, part.Closed, HoverGrowKit.ExtraOpenMilliseconds, 0);
            Storyboard.SetTarget(close, target);
            Storyboard.SetTargetProperty(close, "Height");
            board.Children.Add(close);
        }

        // 替身也跟着淡回常态底：收缩终点正好等于底下那张卡
        AddGrowFillFade(board, ghostRest, ghostHighlight, restNow, highlightNow);

        board.Completed += (_, _) =>
        {
            if (version != _ghostVersion)
            {
                return;
            }

            GrowGhost.Visibility = Visibility.Collapsed;
            _ghostCard = null;
            _ghostBoard = null;
            CollapseGrowHostWhenIdle();
        };

        _ghostBoard = board;
        board.Begin();
    }

    /// <summary>
    /// 收起：先把被压住的卡面还回来（浮层此刻还完整盖着它，这一拍看不出来），再让浮层缩回卡面大小。
    /// 不淡出——浮层全程实心，透明度一动就是半透明；缩到 1.0 时正好与卡面等大，此刻撤层看不出来。
    /// </summary>
    private void HideGrow()
    {
        FrameworkElement? source = _growCard;
        if (source is null && !_growShowing)
        {
            return;   // 没浮着、也没在收：什么都不用做
        }

        _growCard = null;
        _hoverCard = null;

        if (_growFace is not null)
        {
            _growFace.Opacity = 1;
            _growFace = null;
        }

        _growShowing = false;
        _growClosing = true;
        _growClosingCard = source;

        // 收缩这一秒里这一层还在，先关掉命中测试，别让它挡着指针进底下的卡
        GrowHost.IsHitTestVisible = false;
        AnimateGrow(show: false);
    }

    /// <summary>
    /// 浮层的展开/收缩：缩放 1 ↔ 1.16 + 撑开段的高度 Closed ↔ Full（布局属性只能走 Dependent 补间）
    /// + 整层上移 0 ↔ Δ/2（让撑开的那一截上下均分，不是只往下长）。
    /// 收缩要等 Completed 才把 GrowHost 收起来；代次兜住"动画没跑完又被叫去展开新卡"，
    /// 否则旧那发的收尾会把刚展开的新浮层收掉。
    /// </summary>
    private void AnimateGrow(bool show)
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
        TranslateTransform? shift = HoverGrowKit.ShiftOf(GrowFloat);
        double shiftNowX = shift?.X ?? 0;
        double shiftNowY = shift?.Y ?? 0;

        var currentOpen = _growOpenParts
            .Select(part => (part.Element, Height: part.Element.Height))
            .ToList();

        var (restFill, highlightFill) = GrowFills(GrowFloat);
        double restNow = restFill?.Opacity ?? 1;
        double highlightNow = highlightFill?.Opacity ?? 0;

        _growBoard?.Stop();
        _growBoard = null;

        // 上一发的 HoldEnd 一停就撒手，基准值先钉在当前，收缩时才不会整块闪回
        foreach (var part in currentOpen)
        {
            part.Element.Height = part.Height;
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
        int ms = show ? GrowMilliseconds : CollapseMilliseconds;
        double toShiftX = show ? _growShift.X : 0;
        // 展开落点 = 边缘补偿 - 半个展开量（上移那一半，盒子上下同时长）；收起回到 0 = 落回卡面格子
        double toShiftY = show ? _growShift.Y - _growLift : 0;

        scale.ScaleX = fromScale;
        scale.ScaleY = fromScale;

        if (shift is not null)
        {
            shift.X = shiftNowX;
            shift.Y = shiftNowY;
        }

        var board = new Storyboard();

        Timeline scaleX = HoverGrowKit.Timeline(fromScale, toScale, ms, 0, show);
        Storyboard.SetTarget(scaleX, scale);
        Storyboard.SetTargetProperty(scaleX, "ScaleX");
        board.Children.Add(scaleX);

        Timeline scaleY = HoverGrowKit.Timeline(fromScale, toScale, ms, 0, show);
        Storyboard.SetTarget(scaleY, scale);
        Storyboard.SetTargetProperty(scaleY, "ScaleY");
        board.Children.Add(scaleY);

        // 卡片被列表某条边切掉时，浮层边展开边挪进窗口；收起走反向，落回卡面那一格
        if (shift is not null)
        {
            foreach ((string axis, double from, double to) in
                     new[] { ("X", shiftNowX, toShiftX), ("Y", shiftNowY, toShiftY) })
            {
                if (Math.Abs(to - from) <= 0.5)
                {
                    continue;
                }

                Timeline parentSlide = HoverGrowKit.Timeline(from, to, ms, 0, show);
                Storyboard.SetTarget(parentSlide, shift);
                Storyboard.SetTargetProperty(parentSlide, axis);
                board.Children.Add(parentSlide);
            }
        }

        // 收回那一路把"渐裁"装上并演回 0：浮层落回卡面时，被列表切掉那一截也一路裁掉，
        // 到终点正好只剩固态卡本来露得出的那一块。
        TranslateTransform? clip = show ? null : ArmRetractClip(GrowFloat, _growClosingCard ?? _growCard);
        if (clip is not null)
        {
            foreach ((string axis, double from) in new[] { ("X", clip.X), ("Y", clip.Y) })
            {
                if (Math.Abs(from) <= 0.5)
                {
                    continue;
                }

                Timeline cut = HoverGrowKit.Timeline(from, 0, ms, 0, show);
                Storyboard.SetTarget(cut, clip);
                Storyboard.SetTargetProperty(cut, axis);
                board.Children.Add(cut);
            }
        }

        // 整层透明度一动不动：浮层是实心卡片，淡入那一段会让底下的邻卡透上来。
        if (show)
        {
            if (restFill is not null)
            {
                restFill.Opacity = 0;
            }

            if (highlightFill is not null)
            {
                highlightFill.Opacity = 1;
            }

            // 盒子从卡面大小撑到实测高度：涨多少露多少
            foreach (var part in _growOpenParts)
            {
                part.Element.Height = part.Closed;

                Timeline open = HoverGrowKit.Dependent(part.Closed, part.Full, HoverGrowKit.ExtraOpenMilliseconds, 0);
                Storyboard.SetTarget(open, part.Element);
                Storyboard.SetTargetProperty(open, "Height");
                board.Children.Add(open);
            }
        }
        else
        {
            foreach (var part in _growOpenParts)
            {
                double from = part.Element.Height;
                if (double.IsNaN(from) || from <= part.Closed)
                {
                    continue;   // 这一截压根没撑开过
                }

                Timeline close = HoverGrowKit.Dependent(from, part.Closed, HoverGrowKit.ExtraOpenMilliseconds, 0);
                Storyboard.SetTarget(close, part.Element);
                Storyboard.SetTargetProperty(close, "Height");
                board.Children.Add(close);
            }

            // 高亮淡出、常态淡入：落地点正好等于底下那张卡
            AddGrowFillFade(board, restFill, highlightFill, restNow, highlightNow);
        }

        board.Completed += (_, _) =>
        {
            if (show)
            {
                if (version != _growAnimVersion)
                {
                    return;
                }

                // 撑到位之后把高度钉成展开值（不还 Auto：短签名 Auto 比一行还小，一还盒子就往回收）
                foreach (var part in _growOpenParts)
                {
                    part.Element.Height = part.Full;
                }

                if (restFill is not null)
                {
                    restFill.Opacity = 0;
                }

                if (highlightFill is not null)
                {
                    highlightFill.Opacity = 1;
                }

                if (shift is not null)
                {
                    shift.X = toShiftX;
                    shift.Y = toShiftY;
                }

                return;
            }

            if (version != _growAnimVersion || _growShowing)
            {
                return;
            }

            scale.ScaleX = GrowCardRestScale;
            scale.ScaleY = GrowCardRestScale;

            foreach (var part in _growOpenParts)
            {
                part.Element.Height = part.Closed;
            }

            if (restFill is not null)
            {
                restFill.Opacity = 1;
            }

            if (highlightFill is not null)
            {
                highlightFill.Opacity = 0;
            }

            if (shift is not null)
            {
                shift.X = 0;
                shift.Y = 0;
            }

            // 裁框摘掉：这一枚 Presenter 会被下一张卡复用
            GrowFloat.Clip = null;

            _growBoard = null;
            _growClosing = false;
            _growClosingCard = null;
            CollapseGrowHostWhenIdle();
        };

        _growBoard = board;
        board.Begin();
    }

    private void CollapseGrowHostWhenIdle()
    {
        if (_growShowing || _growClosing || GrowGhost.Visibility == Visibility.Visible)
        {
            return;
        }

        GrowHost.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 浮层与正在收缩的替身各自按锚卡的当下格子重摆一次。这两枚画在列表之外、不参与滚动：
    /// 列表一动，框还停在旧坐标上，收起就收成"飘在半空、落不回卡面"。
    /// 所以每一发 ViewChanged 都补一次位 —— 收回去的那一秒里它跟着卡片一起走，终点还是那张卡的格子。
    /// </summary>
    private void RepositionGrowOverlays()
    {
        PlaceGrowOverlay(GrowFloat, _growCard ?? _growClosingCard, ghost: false);
        PlaceGrowOverlay(GrowGhost, _ghostCard, ghost: true);
    }

    private void PlaceGrowOverlay(ContentPresenter presenter, FrameworkElement? card, bool ghost)
    {
        // 卡片已经不在树上（换批、虚拟化回收）就别再量它：TransformToVisual 会抛
        if (card is null || card.ActualWidth <= 0 || VisualTreeHelper.GetParent(card) is null)
        {
            if (!ghost)
            {
                HideGrow();   // 锚卡被回收：浮层已经没有落点
            }

            return;
        }

        Rect slot = card.TransformToVisual(GrowHost)
            .TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));

        // 卡片整张滚出列表可视区就收；还压着半边时只补位，别在边缘一进一出地闪。
        // 判定要用滚动器那一格（HoverGrowKit.ListViewport），不能用整页：浮层画在列表之外，
        // 卡片滚到页头底下时它照样画得出来，盖着页头不放就是另一回事了。
        if (!ghost && HoverGrowKit.Intersect(slot, HoverGrowKit.ListViewport(card, GrowHost)).Width <= 0)
        {
            HideGrow();
            return;
        }

        Canvas.SetLeft(presenter, slot.X);
        Canvas.SetTop(presenter, slot.Y);

        // 浮层还停着（没有动画在跑）时，滚动会改变"要不要挪进窗口"，按新格子重算一次平移
        if (!ghost && _growBoard is null && presenter.ActualHeight > 0
            && HoverGrowKit.ShiftOf(presenter) is { } shift)
        {
            Rect liftSlot = new(slot.X, slot.Y - _growLift, slot.Width, slot.Height);
            _growShift = HoverGrowKit.SlideShift(
                liftSlot, presenter.ActualWidth, presenter.ActualHeight, presenter.RenderTransformOrigin,
                GrowPageBounds(), GrowCardScale, 0);
            shift.X = _growShift.X;
            shift.Y = _growShift.Y - _growLift;
        }
    }

    /// <summary>收回那一路的"渐裁"：落回卡面时该被列表切到的那一块，装成 Clip 演回 0。</summary>
    private TranslateTransform? ArmRetractClip(ContentPresenter presenter, FrameworkElement? card)
    {
        if (card is null || card.ActualWidth <= 0 || card.ActualHeight <= 0)
        {
            presenter.Clip = null;
            return null;
        }

        // 终点格子 = 卡面那一格（Canvas.Left/Top 全程不动，落回去就是它）
        Rect slot = new(Canvas.GetLeft(presenter), Canvas.GetTop(presenter), card.ActualWidth, card.ActualHeight);
        return HoverGrowKit.RetractClip(
            presenter, slot, HoverGrowKit.ListViewport(card, GrowHost),
            presenter.ActualWidth, presenter.ActualHeight);
    }

    /// <summary>换号/离开页面这种"整页瞬态作废"的场合：替身直接切掉，不等它演完收缩。</summary>
    private void ResetGhost()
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

    /// <summary>浮层/替身的两层底（模板里的 GrowRestFill / GrowHighlight）。</summary>
    private static (FrameworkElement? RestLayer, FrameworkElement? HighlightLayer) GrowFills(DependencyObject host) =>
        (HoverGrowKit.FindByName(host, "GrowRestFill"), HoverGrowKit.FindByName(host, "GrowHighlight"));

    /// <summary>高亮消失：高亮层淡出、常态层淡入，与整层缩小同一时长（落点等于底下那张卡）。</summary>
    private static void AddGrowFillFade(
        Storyboard board, FrameworkElement? rest, FrameworkElement? highlight, double restFrom, double highlightFrom)
    {
        if (highlight is not null)
        {
            Timeline fade = HoverGrowKit.Timeline(highlightFrom, 0, CollapseMilliseconds, 0, false);
            Storyboard.SetTarget(fade, highlight);
            Storyboard.SetTargetProperty(fade, "Opacity");
            board.Children.Add(fade);
        }

        if (rest is not null)
        {
            Timeline fade = HoverGrowKit.Timeline(restFrom, 1, CollapseMilliseconds, 0, false);
            Storyboard.SetTarget(fade, rest);
            Storyboard.SetTargetProperty(fade, "Opacity");
            board.Children.Add(fade);
        }
    }

    /// <summary>浮层可用的那一页：整枚 GrowHost（与精选页 GrowPageBounds 同一口径）。</summary>
    private Rect GrowPageBounds() => new(0, 0, GrowHost.ActualWidth, GrowHost.ActualHeight);


    /// <summary>
    /// 顶栏那颗搜索框在本页时把词交到这里（口径由 <see cref="MainWindow"/> 的 SearchScope.Relation 定）。
    /// 本地过滤已加载的行（昵称或抖音号），不发请求。
    /// </summary>
    internal void SetSearch(string query)
    {
        HideGrow();
        ViewModel.SetSearch(query);
    }

    /// <summary>排序菜单：「综合排序」→ 按档默认（关注 1 / 粉丝 4）。</summary>
    private async void OnSortCompositeClick(object sender, RoutedEventArgs e)
    {
        HideGrow();
        await ViewModel.SetSortAsync(false);
    }

    /// <summary>排序菜单：「最早关注」→ 两档都发 source_type=3。</summary>
    private async void OnSortEarliestClick(object sender, RoutedEventArgs e)
    {
        HideGrow();
        await ViewModel.SetSortAsync(true);
    }

    /// <summary>排列方式菜单：「多列」→ 等宽卡片墙。</summary>
    private void OnViewGridClick(object sender, RoutedEventArgs e)
    {
        HideGrow();   // 换布局后锚卡的格子就变了，浮卡的位置不再成立
        ViewModel.SetGrid(true);
    }

    /// <summary>排列方式菜单：「单列」→ 整宽行。</summary>
    private void OnViewListClick(object sender, RoutedEventArgs e)
    {
        HideGrow();
        ViewModel.SetGrid(false);
    }

    /// <summary>菜单自带一套独立主题，弹出前按当前主题刷一次（工程里所有 MenuFlyout 都挂这一发）。</summary>
    private void ThemeRefresh_Opened(object sender, object e) => App.ApplyFlyoutTheme(sender, e);

    /// <summary>写链失败的落地提示：页头下方一行，3 秒自己收（主页 <c>ShowTip</c> 同一套）。</summary>
    private void ShowTip(string text)
    {
        TipText.Text = text;
        TipText.Visibility = Visibility.Visible;
        _tipTimer ??= Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
        _tipTimer.Interval = TimeSpan.FromSeconds(3);   // DispatcherQueueTimer 默认不重复，没有 IsOneShot 这枚属性
        _tipTimer.Stop();
        _tipTimer.Tick -= OnTipExpired;
        _tipTimer.Tick += OnTipExpired;
        _tipTimer.Start();
    }

    private void OnTipExpired(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) =>
        TipText.Visibility = Visibility.Collapsed;
}
