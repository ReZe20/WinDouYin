using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace WinDouYin.Controls;

/// <summary>
/// 播放列表刻度条：一杠 = 列表里的一条视频。形态照 AI 抖音主面板右侧那枚（Views\AiPage.xaml 里的 TurnRail），
/// 数值同源；区别是"亮哪一根"不必按滚动偏移反推——正在放第几条是宿主的账面事实。
/// 数据由宿主每次换条递一发（<see cref="SetPlaylist"/>），点一杠把绝对序号抛回去（<see cref="MarkClicked"/>）。
/// 一杠还顺带说一件事：<b>那一截的颜色是动作</b>——赞=红、藏=黄（既赞又藏走黄），没动作就中性白。
/// <b>悬停满时长弹的是卡，不是 tooltip</b>：卡的数据由宿主按序号现给，控件只抛 <see cref="HoverStarted"/>
/// 与那一格的竖向中心，卡本体与播放都在 <see cref="PlaylistGrowCard"/>（宿主摆在刻度条之后）。
/// <b>摆位归宿主，不放进 VideoPage</b>：两张视频页是轮流对滑的，杠挂在页面里就会跟着滑、还得两份各铺一遍。
/// 宿主把它摆在 <c>PlaylistSplit</c>（右侧 Inline Pane 的 SplitView）里，不参与滑页；
/// Pane 宽 26，Content（两张视频页）被真挤掉这一条，所以评论面板开合、控制条抬起都碰不到它，
/// 位置不需要跟着挪。这枚让位已不在 VideoPage 的 Margin 上，别再回那边找。
/// <b>杠由代码逐枚建，不走 ItemsControl</b>：那一套要等布局那一拍才生成容器，进场淡入没地方起动画；
/// 而换条时整列 Clear 重铺会把容器全拆掉，"加进来/退出去"根本演不出来。逐枚建之后每根的 Button 一直在手里，
/// 淡入淡出与亮档切换都能直接打；拆人得等淡出演完（先拆会把下面那截当场顶上去）。
/// </summary>
public sealed partial class PlaylistRail : UserControl
{
    /// <summary>杠与杠的间距上限（与 AI 那枚 <c>RailPitchIdeal</c> 同值）。够高就按这个走，矮了按满窗格数收窄。</summary>
    private const double PitchIdeal = 16;

    /// <summary>只画当下前后各这么多条。窗口外不画：推荐列表最长 240 条，全量画 pitch 会掉到 2.9px，
    /// 三像素高的杠会并成一条实心线，看着像坏了。</summary>
    private const int MarksAroundCurrent = 20;

    /// <summary>满窗那一格数：前后各 <see cref="MarksAroundCurrent"/> 条 + 正在放那一条 = 41。
    /// 间距与顶距都按这一枚算、不按进窗条数算——靠头靠尾时进窗的少，拿少的当尺子会把亮条挤离中心。</summary>
    private const int SlotCount = 2 * MarksAroundCurrent + 1;

    /// <summary>这一列在宿主页那枚 <c>PlaylistSplit</c>（右侧 Inline Pane）挤出的 26 宽带里水平居中：
    /// 列本身 18 宽，左右各留 (26 - 18) / 2 = 4。上一版只给右 8、左 0（贴住 Pane 左缘），
    /// 带上就明显偏左（用户："没有水平居中"）。居中由宿主页的 <c>HorizontalAlignment="Center"</c>
    /// 兜住，这里再补一对对称 margin，Pane 以后改宽也仍是居中。
    /// 带宽按档给：列表档 26（这一层才露出来）、上下按钮档 36（那一档这层已折起），
    /// 绑的是宿主页 <c>PlaylistSplit.OpenPaneLength</c> → VM 的 <c>PlaylistPaneLength</c>。
    /// 已不再是 VideoPage 里的 Margin。</summary>
    private const double SideInset = 4;

    /// <summary>整列挪位那一发的时长，与换台对滑同值（<c>ForYouPage.SwitchMilliseconds</c>）：
    /// 杠滑到位和画面滑到位落在同一拍上，看着是一件事。</summary>
    private const int SlideMilliseconds = 250;

    /// <summary>淡入淡出（进场、退场、离亮条远近、亮档切换）的时长：比位移短一档，
    /// 免得换条之后还拖一截淡变尾巴。</summary>
    private const int FadeMilliseconds = 200;

    /// <summary>离亮条这么几根以内一律全亮，再往外线性淡到最外那一档（<see cref="FadeFloor"/>）：
    /// 窗口边缘不硬切一刀。</summary>
    private const int FadeNear = 6;

    /// <summary>窗口最外那一档的透明度。</summary>
    private const double FadeFloor = 0.25;

    private readonly Dictionary<int, Bar> _bars = [];

    private int _count;
    private int _current = -1;
    private Func<int, string>? _label;
    private bool _chromeHidden;

    /// <summary>整列当下停在哪（<c>ListShift.Y</c> 的账面值）：动画每发的起点都从这儿取，不去读属性现值
    /// （动画跑着的时候读回来的是插值，下一发会从半路起）。各枚杠的账同理。</summary>
    private double _shiftY;

    /// <summary>量到过高度没有 + 上一发是在多高的窗口里算的：第一发与"窗口高度变了"那一拍一律直写不演
    /// （刚进场就从窗口顶滑到中间、拖窗口边缘时每发都追一段 250ms 永远差一截，都看着像坏了——
    /// 缩放的帧比这一列的动效重要，跟舞台那套同一取舍）。</summary>
    private bool _measured;
    private double _measuredHeight;

    /// <summary>宿主递过来的两笔"这一条做过什么"：赞没赞、藏没藏（都按绝对序号问）。
    /// 不给就不上动作档——分享上下文那种只带 id 的列表问得到会话账，照样给。</summary>
    private Func<int, bool>? _liked;
    private Func<int, bool>? _collected;
    private Func<int, bool>? _ad;

    /// <summary>按绝对序号问"悬停要弹的那张卡"：给不出（返回 null）就不弹。由 <see cref="SetPlaylist"/> 递进来。</summary>
    public Func<int, PlaylistCardInfo?>? CardOf { get; private set; }

    public PlaylistRail()
    {
        InitializeComponent();

        // 站进页面让出的那条带：左右对称各 4（18 列 + 4 + 4 = 26 带），上下不留白；
        // 宿主页另给 HorizontalAlignment=Center，整列与带共中心（信息区、交互列、控制条都在缩进后的舞台里）。
        Margin = new Thickness(SideInset, 0, SideInset, 0);

        // 高度变了间距就得重算（条数一定，可用高度越矮杠挤得越紧）
        SizeChanged += (_, _) => Rebuild();

        // 两发一次性表：悬停计时（浮起）与离场宽限（滑走后才收）
        DispatcherQueue queue = DispatcherQueue.GetForCurrentThread();
        _hover = queue.CreateTimer();
        _hover.IsRepeating = false;
        _hover.Tick += (_, _) => OnHoverTick();
        _grace = queue.CreateTimer();
        _grace.IsRepeating = false;
        _grace.Tick += (_, _) => OnGraceTick();
    }

    /// <summary>宿主那一层的 chrome 收没收（舞台的清屏那一档）。清屏之后画面外不该留任何程序的东西，
    /// 这一列跟着收——写在控件自己身上，让 <see cref="Visibility"/> 始终只有这一个人在改。
    /// 收起与放出都不演：清屏本身就是一刀切，多留 200ms 的淡出反而碍事。</summary>
    public bool ChromeHidden
    {
        get => _chromeHidden;
        set
        {
            if (_chromeHidden == value)
            {
                return;
            }

            _chromeHidden = value;
            Rebuild();
        }
    }

    /// <summary>点了一杠：参数是这一条在宿主列表里的绝对序号。</summary>
    public event EventHandler<int>? MarkClicked;

    /// <summary>
    /// 宿主递过来的账：这一组共 <paramref name="count"/> 条、当下在放第 <paramref name="current"/> 条（都 0 起），
    /// 外加三笔按绝对序号现问的状态——<paramref name="label"/> 给每根杠一个短名（只取进窗那几十根，不给就只报
    /// 「第 N 条」，不编名字）、<paramref name="liked"/> 与 <paramref name="collected"/> 决定那一根上不上动作档
    /// （赞=红、藏=黄，既赞又藏走黄）、<paramref name="card"/> 给悬停弹卡要的那张卡的数据（不给就不弹卡）。
    /// </summary>
    public void SetPlaylist(
        int count,
        int current,
        Func<int, string>? label = null,
        Func<int, bool>? liked = null,
        Func<int, bool>? collected = null,
        Func<int, PlaylistCardInfo?>? card = null,
        Func<int, bool>? ad = null)
    {
        _count = count;
        _current = current;
        _label = label;
        _liked = liked;
        _collected = collected;
        CardOf = card;
        _ad = ad;
        Rebuild();
    }

    /// <summary>一杠被点：序号在建那一枚时写进 Button 的 Tag，这里直接从 Tag 取，不进视觉树找父级。</summary>
    private void OnMarkClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int index })
        {
            MarkClicked?.Invoke(this, index);
        }
    }

    /// <summary>悬停满时长要弹卡：参数是那一杠的序号、卡片数据、以及那一格中心换算到页面坐标的 Y
    /// （弹卡控件铺满宿主那一层，按这个 Y 把自己摆到与那一杠齐平）。</summary>
    public event EventHandler<PlaylistHoverEventArgs>? HoverStarted;

    /// <summary>卡片该收了（滑走、换条、点杠、整条收起都走这一发）。</summary>
    public event EventHandler? HoverEnded;

    /// <summary>悬停计时：冷启动满 <see cref="FirstDelayMs"/> 毫秒浮起；已经浮着再滑到邻杠只等
    /// <see cref="SwitchDelayMs"/>——这对时长直接吃全站那枚基准（<see cref="HoverGrowKit"/>），不在这页重抄。</summary>
    private const int FirstDelayMs = HoverGrowKit.HoverDelayMilliseconds;
    private const int SwitchDelayMs = HoverGrowKit.HoverSwitchDelayMilliseconds;

    /// <summary>卡浮着之后，指针从杠上滑走先给这一档宽限：期间落进卡里就不收，否则收。</summary>
    private const int LeaveGraceMs = 250;

    private readonly DispatcherQueueTimer _hover;
    private readonly DispatcherQueueTimer _grace;
    private int _hovered = -1;
    private bool _cardOut;

    private void OnBarPointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is not Button { Tag: int index })
        {
            return;
        }

        _grace.Stop();
        if (index == _hovered)
        {
            return;
        }

        _hovered = index;
        _hover.Interval = TimeSpan.FromMilliseconds(_cardOut ? SwitchDelayMs : FirstDelayMs);
        _hover.Stop();
        _hover.Start();
    }

    private void OnBarPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _hover.Stop();
        if (!_cardOut)
        {
            _hovered = -1;
            return;
        }

        // 已经浮着的卡不立刻收：给一档宽限，够把手从杠挪到卡上
        _grace.Interval = TimeSpan.FromMilliseconds(LeaveGraceMs);
        _grace.Stop();
        _grace.Start();
    }

    private void OnHoverTick()
    {
        _hover.Stop();
        if (CardOf is null || !_bars.TryGetValue(_hovered, out Bar? bar) || bar is null)
        {
            return;
        }

        PlaylistCardInfo? info = CardOf(_hovered);
        if (info is null)
        {
            return;
        }

        // 那一格中心的页面坐标：弹卡那一层铺满宿主的 Host，所以直接吃这个 Y
        Windows.Foundation.Point center = bar.El.TransformToVisual(null).TransformPoint(
            new Windows.Foundation.Point(bar.El.ActualWidth / 2, bar.El.ActualHeight / 2));

        _cardOut = true;
        HoverStarted?.Invoke(this, new PlaylistHoverEventArgs(info, center.Y));
    }

    private void OnGraceTick()
    {
        _grace.Stop();
        CancelHover();
    }

    /// <summary>卡自己收到指针了：宽限作废，收与不收改由卡的 <see cref="HoldCard"/> 说。</summary>
    public void HoldCard() => _grace.Stop();

    /// <summary>把卡收掉（宿主在换条、滚轮、点杠、页面离场时都该递这一发）。</summary>
    public void CancelHover()
    {
        _hover.Stop();
        _grace.Stop();
        _hovered = -1;
        if (!_cardOut)
        {
            return;
        }

        _cardOut = false;
        HoverEnded?.Invoke(this, EventArgs.Empty);
    }

    private void Rebuild()
    {
        // 清屏、不足两条（一根杠没得跳）、索引还没落位：整条拆了收起。
        if (_chromeHidden || _count < 2 || _current < 0 || _current >= _count)
        {
            DropAll();
            Visibility = Visibility.Collapsed;
            return;
        }

        // 还没量到高度（第一次进这一页那一拍）不能跟着一起收：Collapsed 之后这枚控件不再有
        // SizeChanged，就没人再叫它重铺了。留着 Visible、这一拍先空着，量到那一拍重铺。
        Visibility = Visibility.Visible;

        if (ActualHeight <= 0)
        {
            DropAll();
            return;
        }

        bool snap = !_measured || Math.Abs(ActualHeight - _measuredHeight) > 0.5;
        _measured = true;
        _measuredHeight = ActualHeight;

        int from = Math.Max(0, _current - MarksAroundCurrent);
        int to = Math.Min(_count - 1, _current + MarksAroundCurrent);

        // 间距的尺子按满窗那一格数（前后各 MarksAroundCurrent + 亮的那根），不是按进窗条数：
        // 靠头靠尾时进窗的少，按少的那头算会把间距撑大、亮条就跑到偏上/偏下去。
        double pitch = Math.Min(PitchIdeal, ActualHeight / SlotCount);

        // 整列往下顶这么多：让亮条（在列里第 _current - from 格）的中心正好落在这一列的竖向中心。
        // 上限算得满：_current - from 最多 MarksAroundCurrent，pitch ≤ H / SlotCount
        // → 顶距 ≥ 0，底下也正好铺到 ≤ H，两头都不用夹。
        ShiftTo(ActualHeight / 2 - (_current - from + 0.5) * pitch, snap);

        for (int i = from; i <= to; i++)
        {
            Bar bar = Ensure(i, pitch);
            bar.El.Height = pitch;

            string name = _label?.Invoke(i) ?? string.Empty;
            string tip = name.Length > 0 ? $"第 {i + 1} 条 · {name}" : $"第 {i + 1} 条";

            // 只留无障碍名，不再挂 ToolTipService：悬停改成了弹卡（信息都摆在卡上，两样并着会打架）
            AutomationProperties.SetName(bar.El, tip);

            Paint(bar, i);
            FadeTo(bar, FadeAt(Math.Abs(i - _current)), snap);
            SetLit(bar, i == _current, snap);
        }

        // 出窗的那几枚：淡到 0，演完由回调拆（先拆会当场把下面那截顶上去）。
        // 同一发里它若已被上面那个循环换回窗口内，目标值早改回去了，回调就不拆。
        foreach (Bar bar in _bars.Values.ToArray())
        {
            if (bar.Index < from || bar.Index > to)
            {
                FadeTo(bar, 0, snap);
            }
        }
    }

    /// <summary>离亮条这么远该有多亮：0 根那档是 1，到 <see cref="FadeNear"/> 都还是 1，
    /// 再往外线性淡到最外那一档 <see cref="FadeFloor"/>。</summary>
    private static double FadeAt(int dist)
    {
        if (dist <= FadeNear)
        {
            return 1;
        }

        double t = (dist - FadeNear) / (double)(MarksAroundCurrent - FadeNear);
        return 1 - ((1 - FadeFloor) * Math.Min(1, t));
    }

    /// <summary>问宿主"这一条做过什么"，上那一根杠的动作档：广告=绿、赞=红、藏=黄（既赞又藏走黄），都没就只留底槽。</summary>
    private void Paint(Bar bar, int index) => bar.Glyph.SetTint(
        _liked?.Invoke(index) ?? false,
        _collected?.Invoke(index) ?? false,
        _ad?.Invoke(index) ?? false);

    /// <summary>取这一序号那枚杠；没有就现建一枚插进正确位置（按序号升序）。新建的透明度记 0，
    /// 所以下面那一发淡到该有那一档，就是"加进来"的动画。
    /// 本体那两截（常态灰 + 亮档强调色）在 <see cref="PlaylistMarkControl"/> 里用 XAML 摆——
    /// 代码建 Border 就得现取主题资源（<c>TryFindResource</c> 在 Uno 没有），ThemeResource 那层动态引用也就丢了。</summary>
    private Bar Ensure(int index, double pitch)
    {
        if (_bars.TryGetValue(index, out Bar? exist) && exist is not null)
        {
            return exist;
        }

        var glyph = new PlaylistMarkControl();
        var button = new Button
        {
            Style = (Style)Resources["RailMarkStyle"],
            Height = pitch,
            Tag = index,
            Opacity = 0,
            Content = glyph,
        };
        button.Click += OnMarkClick;

        // 悬停弹卡：命中的就是这枚 Button（样式给了 Transparent 背景，可命中）
        button.PointerEntered += OnBarPointerEntered;
        button.PointerExited += OnBarPointerExited;

        var created = new Bar(index, button, glyph);
        _bars[index] = created;
        Rail.Children.Insert(InsertPointFor(index), button);
        return created;
    }

    /// <summary>该插在哪：找第一枚序号比它大的（还留在列里的，包括正在淡出那几枚），插到它前面；没有就插末尾。</summary>
    private int InsertPointFor(int index)
    {
        foreach (UIElement child in Rail.Children)
        {
            if (child is Button { Tag: int other } && other > index)
            {
                return Rail.Children.IndexOf(child);
            }
        }

        return Rail.Children.Count;
    }

    /// <summary>整列挪到 <paramref name="y"/>（亮条居中的那个落点）：<paramref name="snap"/> 为真直写，否则演一发。
    /// 走 <c>RenderTransform</c> 不走 Margin——Margin 是布局属性，样条关键帧吃不下它（只剩
    /// <c>DoubleAnimation</c> + <c>EnableDependentAnimation</c> 那条路，曲线就得退回 EasingFunction），
    /// 而这一列的偏移纯粹是画面上挪，不该牵动布局。</summary>
    private void ShiftTo(double y, bool snap)
    {
        double from = _shiftY;
        _shiftY = y;
        ListShift.Y = y;   // 基准先写成终点：动画 Stop 撒手之后留下的就是它

        if (snap || Math.Abs(from - y) < 0.5)
        {
            return;   // 直写那一档，或压根没挪（同一条重复递账）
        }

        Slide(ListShift, "Y", from, y, SlideMilliseconds);
    }

    /// <summary>一枚杠淡到 <paramref name="target"/>（0 = 退场，演完拆）。起点从账上取，不读元素现值。</summary>
    private void FadeTo(Bar bar, double target, bool snap)
    {
        double from = bar.Fade;
        bar.Fade = target;
        bar.El.Opacity = target;

        if (snap || Math.Abs(from - target) < 0.02)
        {
            if (target <= 0.001)
            {
                TakeOut(bar);   // 直写那一档没有"演完"那一拍，当场拆
            }

            return;
        }

        Slide(bar.El, "Opacity", from, target, FadeMilliseconds, (_, _) =>
        {
            // 演完这一发时它可能已经被换条换回窗口内了：只拆仍然该走的那一枚
            if (bar.Fade <= 0.001)
            {
                TakeOut(bar);
            }
        });
    }

    /// <summary>亮档那一截：只淡它，不换 Visibility（Visibility 是二值的，插不了值、淡不动）。</summary>
    private void SetLit(Bar bar, bool on, bool snap)
    {
        if (bar.LitOn == on)
        {
            return;
        }

        double from = on ? 0 : 1;
        bar.LitOn = on;
        bar.Lit.Opacity = on ? 1 : 0;

        if (!snap)
        {
            Slide(bar.Lit, "Opacity", from, on ? 1 : 0, FadeMilliseconds);
        }
    }

    /// <summary>摘一枚：账和本体一起摘。摘之前认一下账——中途换条把它换出去又换回来时，
    /// 账上可能已经是另一枚同序号的，认错了会把活着的那枚摘掉。</summary>
    private void TakeOut(Bar bar)
    {
        if (_bars.TryGetValue(bar.Index, out Bar? still) && ReferenceEquals(still, bar))
        {
            _bars.Remove(bar.Index);
        }

        Rail.Children.Remove(bar.El);
    }

    /// <summary>整条收起：一拆到底，不演（清屏那一档要的是画面外立刻不留程序的东西）。悬停中的卡也一起收。</summary>
    private void DropAll()
    {
        CancelHover();
        _bars.Clear();
        Rail.Children.Clear();
    }

    /// <summary>
    /// 一发"点→点"样条动画，形状照 <c>ForYouPage.AddSlide</c> 那一双手：调用方先把基准写成终点，
    /// 这里只演 <paramref name="from"/>→<paramref name="to"/> 那一段，<c>FillBehavior.Stop</c> 一撒手
    /// 留下的就是那个基准。每发现造一支 <see cref="KeySpline"/>：同一枚喂两条关键帧，第二发当场抛
    /// 0x80070057（动画零件一次一用）。
    /// </summary>
    private static void Slide(DependencyObject target, string path, double from, double to, int ms, EventHandler<object>? ended = null)
    {
        var slide = new DoubleAnimationUsingKeyFrames
        {
            Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
            FillBehavior = FillBehavior.Stop,
        };
        slide.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
            Value = from,
        });
        slide.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)),
            Value = to,
            // 规范那支点→点曲线（0.55,0.55)(0,1)：与仓里其余"换一件事"的位移同一支
            KeySpline = new KeySpline { ControlPoint1 = new Point(0.55, 0.55), ControlPoint2 = new Point(0, 1) },
        });
        Storyboard.SetTarget(slide, target);
        Storyboard.SetTargetProperty(slide, path);

        var board = new Storyboard();
        board.Children.Add(slide);
        if (ended is not null)
        {
            board.Completed += ended;
        }

        board.Begin();
    }

    /// <summary>一根杠：命中的那枚 Button、本体那一截（<see cref="PlaylistMarkControl"/>：底槽 + 亮档 + 动作档），
    /// 外加两笔"当下该是多少"的账（<see cref="Fade"/> 与 <see cref="LitOn"/>）——动画起点都从账上取。</summary>
    private sealed class Bar
    {
        public Bar(int index, Button el, PlaylistMarkControl glyph)
        {
            Index = index;
            El = el;
            Glyph = glyph;
        }

        public int Index { get; }

        public Button El { get; }

        public PlaylistMarkControl Glyph { get; }

        /// <summary>亮档那一截（转手自本体）：宿主拿它的 Opacity 演"哪一根是正在放的"。</summary>
        public UIElement Lit => Glyph.LitLayer;

        /// <summary>整枚的透明度目标（0 = 正在退场，演完由回调拆）。新建时是 0，所以第一发淡上去就是进场动画。</summary>
        public double Fade { get; set; }

        /// <summary>亮档那一截开着没。</summary>
        public bool LitOn { get; set; }
    }
}

/// <summary>悬停弹卡要的那几张值：标题、作者、封面、播放地址、时长（毫秒，0 = 不摆时长角标）。
/// 由宿主按绝对序号现给。<c>PlayUrl</c> 空 → 卡照样弹，只是不播（缺项比假项好）。</summary>
public sealed record PlaylistCardInfo(string Title, string Author, string Cover, string PlayUrl, int DurationMs);

/// <summary>悬停满时长那一发的参数：卡片数据 + 那一格中心换算到页面坐标的 Y（弹卡按它摆高）。</summary>
public sealed class PlaylistHoverEventArgs : EventArgs
{
    public PlaylistHoverEventArgs(PlaylistCardInfo info, double centerY)
    {
        Info = info;
        CenterY = centerY;
    }

    public PlaylistCardInfo Info { get; }

    public double CenterY { get; }
}
