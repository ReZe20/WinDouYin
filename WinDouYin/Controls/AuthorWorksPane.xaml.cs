using System.Collections.ObjectModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinDouYin.Contracts;
using Windows.Foundation;

namespace WinDouYin.Controls;

/// <summary>
/// 视频页右缘那块「作者作品」：点右侧竖排的作者头像展开，列的是这个作者自己的作品。
///
/// 数据走取数层现成的 <c>aweme/post</c>（<see cref="IDouyinFeed.UserPostsAsync"/>，与他人主页「作品」页签同一发），
/// 一页 18 条、滚到底续页；作者头像旁那行「粉丝 / 获赞」与作品总数来自 <see cref="IDouyinFeed.UserProfileOtherAsync"/>，
/// 取不到就整行不显示——列表不靠它，别让资料那一发的失败把作品也带走。
///
/// 这一列只负责"列出来"与"点了哪儿"：点作品（<see cref="WorkSelected"/>）、点顶上那枚进二级页
/// （<see cref="ChannelRequested"/>）、回主页（<see cref="ProfileRequested"/>）、收起（<see cref="CloseRequested"/>）——
/// 宿主手里才有舞台与 Frame，这一枚不越权。
/// </summary>
public sealed partial class AuthorWorksPane : UserControl
{
    private const int PageSize = 18;

    /// <summary>离底还有这么远就开始续页（与评论面板一个手感：滚到底时下一页已经在路上）。</summary>
    private const double LoadMoreThreshold = 240;

    // ==== 头部折叠：与音乐页 MusicDetailPage.SyncHeaderWithScroll 同一套口径 ====
    // 按列表的纵向偏移逐像素插值，不走 Storyboard（跟着手指/滚轮逐格到位，动画只会慢半拍）。
    // 最大档取 XAML 那几枚初值（构造期读一次），最小档是下面这几枚。

    /// <summary>滚这么远头部折到底。</summary>
    private const double HeaderCollapseDistance = 180;

    /// <summary>折到底的头像边长：再小就认不出是个人了。</summary>
    private const double AvatarMin = 22;

    private const double NameMinFont = 12;
    private const double SectionMinFont = 12;

    /// <summary>粉丝/获赞那行从这个进度开始淡出，同时把行高收干净（只淡不收会留一条空档）。</summary>
    private const double StatsFadeFrom = 0.45;

    /// <summary>
    /// 「作者作品」+ 作品数 + 整幅按钮这块从哪个进度开始被压掉：之前只收留白，
    /// 之后高度与上下留白一起收到 0。压到底才换骨架（那时它们已经 0 高，不再引起布局跳变）。
    /// </summary>
    private const double BlockCollapseFrom = 0.35;

    private readonly double _avatarMax;
    private readonly double _avatarGapMax;
    private readonly double _nameMaxFont;
    private readonly double _sectionMaxFont;

    /// <summary>粉丝/获赞那一行的自然行高：第一次同步前就地取一发，取不到（还没排版）就先不动它。</summary>
    private double _statsHeight;

    /// <summary>小节标题行、整幅按钮的自然高度（压掉之前量一次，收缩时按它乘）。</summary>
    private double _sectionHeight;
    private double _channelHeight;

    /// <summary>折叠态那枚小按钮的自然宽：展开时这一列要收成 0，昵称才能一直排到右边的 ×。</summary>
    private double _compactWidth;

    /// <summary>栏头是不是已经折成一行（小节标题与整幅按钮收起，动作缩到头像右侧）。</summary>
    private bool _compact;

    // ==== 悬停预览：宿主页根层的栏外大卡 ====

    /// <summary>指针在一张小卡上停满这么久才弹预览（扫过去的一排不该每张都弹）。</summary>
    private const int GrowDelayMilliseconds = 500;

    /// <summary>已经浮着一张时滑到另一张小卡：只再等这么久就换内容、重新定位。</summary>
    private const int GrowSwitchDelayMilliseconds = 100;

    /// <summary>指针挪出锚卡/浮层后的宽限：要够鼠标从栏内跨过栏左边缘到浮层上，
    /// 所以比就地展开那档（160ms）宽一些。</summary>
    private const int GrowHideGraceMilliseconds = 280;

    /// <summary>栏外预览卡尺寸（与 AuthorWorkGrowCard.xaml 的 Width/Height 一对，定位按它算）。</summary>
    private const double PreviewWidth = 340;
    private const double PreviewHeight = 300;

    /// <summary>浮层右缘与栏左缘之间的缝。</summary>
    private const double PreviewGap = 12;

    /// <summary>离栏上下沿留白。</summary>
    private const double PreviewEdgeInset = 12;

    private readonly DispatcherQueueTimer _growTimer;
    private readonly DispatcherQueueTimer _growHideTimer;

    /// <summary>指针当下压着的那张小卡（还没到点）；到点就按它算浮层位置。</summary>
    private FrameworkElement? _hoverCard;
    private AuthorWorkRow? _hoverRow;

    /// <summary>浮卡上正摆着的那一条（点浮卡时按它抛 WorkSelected）。</summary>
    private AuthorWorkRow? _growRow;

    /// <summary>宿主页根层 Canvas 上那枚预览大卡。不放在本栏里：这栏被 SplitView.Pane 装着，
    /// 任何浮层都以栏为原点定位，往左摆不出去（Popup 的 HorizontalOffset 就是相对直接父容器）。</summary>
    private AuthorWorkGrowCard? _preview;

    /// <summary>宿主页把预览卡交进来：在这里挂指针 / 滚轮 / 点击事件，
    /// 本栏只管"什么时候弹、弹哪一条、什么时候收"。</summary>
    public AuthorWorkGrowCard? PreviewHost
    {
        get => _preview;
        set
        {
            if (_preview is { } old)
            {
                old.PointerEntered -= OnGrowPointerEntered;
                old.PointerMoved -= OnGrowPointerMoved;
                old.PointerExited -= OnGrowPointerExited;
                old.PointerWheelChanged -= OnGrowWheel;
                old.Selected -= OnGrowSelected;
            }

            _preview = value;

            if (_preview is { } card)
            {
                card.PointerEntered += OnGrowPointerEntered;
                card.PointerMoved += OnGrowPointerMoved;
                card.PointerExited += OnGrowPointerExited;
                card.PointerWheelChanged += OnGrowWheel;
                card.Selected += OnGrowSelected;
            }
        }
    }

    private bool IsPreviewOpen => _preview?.IsOpen == true;

    private bool IsPreviewSeeking => _preview?.IsSeeking == true;

    private readonly ObservableCollection<AuthorWorkRow> _rows = [];

    private string _secUid = string.Empty;
    private string _nickname = string.Empty;
    private string _playingId = string.Empty;
    private long _cursor;
    private bool _hasMore;
    private bool _loading;

    /// <summary>换作者就 +1：在途的那一发回来时对不上号就整发作废（列表不能串作者）。</summary>
    private int _gen;

    public AuthorWorksPane()
    {
        InitializeComponent();
        List.ItemsSource = _rows;

        // 折叠的"最大档"就地取 XAML 那几枚初值（要改数只改 XAML 一处，这里跟着走）
        _avatarMax = AuthorAvatar.Width;
        _avatarGapMax = AuthorButtonGrid.ColumnSpacing;
        _nameMaxFont = AuthorNameText.FontSize;
        _sectionMaxFont = SectionTitle.FontSize;

        // 折叠态那枚按钮的自然宽先量一次（展开时列宽按它乘 0）：这里只是 best effort，
        // 没量到（模板还没铺开）就在 Loaded 再补一次；不放在 Sync 里，免得在布局回调中重入 Measure。
        EnsureCompactWidth();

        // 续页挂在自己这枚 ScrollViewer 上（上一版挂的是 ListView 模板里那枚，
        // 得等模板应用才找得到，还要防着"开栏那一拍模板还没建"）。
        Scroll.ViewChanged += OnListScroll;

        // 这一栏是 Collapsed 起家的：第一次量到尺寸时补一发，把头部摆回最大档
        Loaded += (_, _) =>
        {
            EnsureCompactWidth();
            SyncHeaderWithScroll();

            // 头一次进树模板可能还没铺开、量不到自然宽：等这一帧排完再补一次
            if (_compactWidth <= 0)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    EnsureCompactWidth();
                    SyncHeaderWithScroll();
                });
            }
        };

        // 粉丝/获赞那行是资料回来之后才露面的：它一露面就量得到自然行高（折叠那段要用）
        AuthorStatsText.SizeChanged += (_, _) => SyncHeaderWithScroll();

        // 这两块收缩时行高会小于内容：不裁的话标题会溢到下一行去（看着像字压在按钮上）
        SectionRow.SizeChanged += (_, _) => ClipToBounds(SectionRow);
        ChannelButton.SizeChanged += (_, _) => ClipToBounds(ChannelButton);

        // 折叠态那枚按钮的宽度也跟进度收放（展开为 0）：裁到自身宽，收起过程中字不会漫出去
        CompactChannelButton.SizeChanged += (_, _) => ClipToBounds(CompactChannelButton);

        // 栏外预览：一只计时器等"停满半秒"，一只管"挪开后的宽限"。
        // 浮层挂在宿主页根层、不在本控件的可视化树中，所以指针还在不在卡上要靠
        // 预览卡自己的 PointerEntered/Exited 与这一栏的 PointerMoved/Exited 两边一起判。
        _growTimer = DispatcherQueue.CreateTimer();
        _growTimer.IsRepeating = false;
        _growTimer.Interval = TimeSpan.FromMilliseconds(GrowDelayMilliseconds);
        _growTimer.Tick += (_, _) => ShowGrowCard();

        _growHideTimer = DispatcherQueue.CreateTimer();
        _growHideTimer.IsRepeating = false;
        _growHideTimer.Interval = TimeSpan.FromMilliseconds(GrowHideGraceMilliseconds);
        _growHideTimer.Tick += (_, _) => HideGrowCard();

        AddHandler(PointerMovedEvent, new PointerEventHandler(OnPanePointerMoved), true);
        AddHandler(PointerExitedEvent, new PointerEventHandler(OnPanePointerExited), true);

        // 预览卡由宿主通过 PreviewHost 注入（事件在它的 setter 里挂）
        Unloaded += (_, _) => HideGrowCard();
    }

    /// <summary>点了一条作品：宿主拿它进「作者作品」二级页（从那一条起播）。</summary>
    public event EventHandler<VideoCard>? WorkSelected;

    /// <summary>点了顶上那枚「播放作者作品列表」：宿主 push 二级页（从正在放的那条起播）。</summary>
    public event EventHandler? ChannelRequested;

    /// <summary>点了作者那一行：宿主用它的 Frame 开主页。</summary>
    public event EventHandler? ProfileRequested;

    /// <summary>点了右上角那枚收起。</summary>
    public event EventHandler? CloseRequested;

    /// <summary>这一栏当下是谁的：宿主靠它判「再点一次头像是不是要收起来」、进二级页带哪个 author。</summary>
    public string SecUid => _secUid;

    public string Nickname => _nickname;

    public bool IsShowing(string secUid) =>
        _secUid.Length > 0 && string.Equals(_secUid, secUid, StringComparison.Ordinal);

    /// <summary>
    /// 换成这个作者并开始取第一页。同一作者重复调用是幂等的（只把「播放中」那一格对齐），
    /// 换人则整栏清空重来，在途的旧请求作废。
    /// </summary>
    public void Open(string secUid, string nickname, string avatar, string playingId)
    {
        if (IsShowing(secUid))
        {
            AuthorNameText.Text = nickname.Length > 0 ? nickname : AuthorNameText.Text;
            SetPlaying(playingId);
            return;
        }

        _gen++;
        _secUid = secUid;
        _nickname = nickname;
        _playingId = playingId;
        _cursor = 0;
        _hasMore = true;
        _loading = false;

        // 换人：浮着的那张是上一位作者的，当场收掉再清列表
        HideGrowCard();
        _rows.Clear();

        // 换人回到顶上：上一本账滚到哪儿不该跟着带到下一位作者
        Scroll.ChangeView(null, 0, null, disableAnimation: true);

        // 回到顶＝头部要弹回最大档。ChangeView 在"本来就在 0"时不发 ViewChanged，这里补一发
        DispatcherQueue.TryEnqueue(SyncHeaderWithScroll);

        AuthorNameText.Text = nickname.Length > 0 ? nickname : "作者";
        AuthorAvatar.ProfilePicture = Picture(avatar);
        AuthorStatsText.Visibility = Visibility.Collapsed;
        TotalText.Visibility = Visibility.Collapsed;
        ShowState("正在读作者作品…", busy: true);

        int gen = _gen;
        _ = LoadPageAsync(gen, reset: true);
        _ = LoadProfileAsync(gen);
    }

    /// <summary>收起：把账清干净，在途请求作废。控件本身由宿主藏起来。</summary>
    public void Close()
    {
        _gen++;
        _secUid = string.Empty;
        _nickname = string.Empty;
        _playingId = string.Empty;
        HideGrowCard();
        _rows.Clear();
        _loading = false;
        _hasMore = false;
        ShowState(null, busy: false);
    }

    /// <summary>舞台上换了条：把「播放中」那格挪过去（列表本身不动，滚到哪儿还是哪儿）。</summary>
    public void SetPlaying(string id)
    {
        _playingId = id;
        foreach (AuthorWorkRow row in _rows)
        {
            row.Playing = string.Equals(row.Id, id, StringComparison.Ordinal);

            // 预览大卡正好开着这一条：角标跟着改，别让它还指着上一条
            if (ReferenceEquals(row, _growRow))
            {
                _preview?.SetPlaying(row.Playing);
            }
        }
    }

    private async Task LoadPageAsync(int gen, bool reset)
    {
        if (_loading)
        {
            return;
        }

        _loading = true;

        try
        {
            long cursor = reset ? 0 : _cursor;
            UserPostPage page = await Task.Run(() => Douyin.Feed.UserPostsAsync(_secUid, cursor, PageSize, CancellationToken.None));
            if (gen != _gen)
            {
                return;
            }

            _cursor = page.MaxCursor;
            _hasMore = page.HasMore;

            int added = 0;
            foreach (VideoCard card in page.Items)
            {
                // 这一栏是"点一下就在舞台上放"的入口，没有直链的（图文帖）列进来只会点了没反应
                if (card.Id.Length == 0 || card.Play.Length == 0)
                {
                    continue;
                }

                if (Contains(card.Id))
                {
                    continue;
                }

                _rows.Add(new AuthorWorkRow(card) { Playing = string.Equals(card.Id, _playingId, StringComparison.Ordinal) });
                added++;
            }

            if (reset && added == 0)
            {
                ShowState(_hasMore ? "这个作者的作品还没读出来" : "这位作者还没有可播放的作品", busy: false);
            }
            else
            {
                ShowState(null, busy: false);
            }
        }
        catch (Exception ex)
        {
            if (gen != _gen)
            {
                return;
            }

            _hasMore = false;
            if (reset)
            {
                ShowState("作品没读回来：" + ex.Message, busy: false);
            }
            else
            {
                // 底边不再有一行提示（用户要求去掉）：续页失败就安静停在这一页，只落日志
                MfLog.Write("app: 作者作品续页失败 " + ex.GetType().Name + " · " + ex.Message);
            }
        }
        finally
        {
            if (gen == _gen)
            {
                _loading = false;
            }
        }
    }

    /// <summary>作者资料：只补昵称/头像/粉丝数/作品数那一行，失败静默（列表照常）。</summary>
    private async Task LoadProfileAsync(int gen)
    {
        try
        {
            UserProfile profile = await Task.Run(() => Douyin.Feed.UserProfileOtherAsync(_secUid, CancellationToken.None));
            if (gen != _gen)
            {
                return;
            }

            if (profile.Nickname.Length > 0)
            {
                _nickname = profile.Nickname;
                AuthorNameText.Text = profile.Nickname;
            }

            AuthorAvatar.ProfilePicture = Picture(profile.Avatar) ?? AuthorAvatar.ProfilePicture;

            AuthorStatsText.Text = "粉丝 " + CountText.FormatCn(profile.FollowerCount)
                + " · 获赞 " + CountText.FormatCn(profile.TotalFavorited);
            AuthorStatsText.Visibility = Visibility.Visible;

            // 资料是"回来得比列表晚"的那一发：补一次折叠同步，让它在当前滚动进度上出现/量到行高
            SyncHeaderWithScroll();

            if (profile.AwemeCount > 0)
            {
                TotalText.Text = profile.AwemeCount + " 个作品";
                TotalText.Visibility = Visibility.Visible;
            }
        }
        catch (Exception)
        {
            // 资料那一发在未登录/风控下常回 403：这一栏的主业是作品列表，不因为它整块变红
        }
    }

    private void OnListScroll(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        // 列表一动，浮卡就不锚在那张卡上了：当场收（不演淡出，演也追不上格子）
        HideGrowCard();

        // 头部折叠先算：它跟滚动位置走，与"要不要续页"是两回事
        SyncHeaderWithScroll();

        if (_loading || !_hasMore)
        {
            return;
        }

        // 列表没占满一屏时 ScrollableHeight 是 0：这时不续页，免得一开栏就把整本都拉下来
        if (Scroll.ScrollableHeight <= 0)
        {
            return;
        }

        if (Scroll.VerticalOffset >= Scroll.ScrollableHeight - LoadMoreThreshold)
        {
            _ = LoadPageAsync(_gen, reset: false);
        }
    }

    private void OnCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: AuthorWorkRow row })
        {
            HideGrowCard();
            WorkSelected?.Invoke(this, row.Card);
        }
    }

    // ===== 悬停预览：栏外 Popup 大卡 =====

    /// <summary>
    /// 指针上了某张小卡：记下它，再决定等多久才弹预览 —— 从没浮过要满 0.5 秒（扫过去的一排不该每张都弹）；
    /// 已经浮着一张时滑到另一张，只等 0.1 秒就换内容、重新定位。
    /// </summary>
    private void OnCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement card || card.Tag is not AuthorWorkRow row)
        {
            return;
        }

        // 指针回到卡上：把"离开浮层"的宽限计时撤掉
        _growHideTimer.Stop();

        if (IsPreviewOpen && ReferenceEquals(_growRow, row))
        {
            return;
        }

        bool wasGrown = IsPreviewOpen && !ReferenceEquals(_growRow, row);

        _hoverCard = card;
        _hoverRow = row;
        _growTimer.Stop();
        _growTimer.Interval = TimeSpan.FromMilliseconds(
            wasGrown ? GrowSwitchDelayMilliseconds : GrowDelayMilliseconds);
        _growTimer.Start();
    }

    /// <summary>指针离开小卡：还没到点就作废；已经浮着的预览只起宽限（指针多半正跨向浮层）。</summary>
    private void OnCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, _hoverCard))
        {
            return;
        }

        _hoverCard = null;
        _hoverRow = null;
        _growTimer.Stop();

        if (IsPreviewOpen && !IsPreviewSeeking)
        {
            StartGrowGrace();
        }
    }

    /// <summary>
    /// 到点：把 340×300 的预览大卡摆到**侧栏左边**（用户要的"在左侧"）。
    /// 卡挂在宿主页根层的 Canvas 上、排在最后，Z 序最高，既不会被右侧栏挡住也不遮列表；
    /// 代价是盖住视频画面右侧一块。
    /// 坐标口径：栏、锚卡、Canvas 同在页面根层，一律 TransformToVisual(layer) 换算到 Canvas 坐标系，
    /// 不再碰 Popup 那套"相对直接父容器"的偏移（实测会把卡推到栏内右侧被挡住）。
    /// </summary>
    private void ShowGrowCard()
    {
        if (_hoverCard is not { } card || _hoverRow is not { } row)
        {
            return;
        }

        if (IsPreviewOpen && ReferenceEquals(_growRow, row))
        {
            return;
        }

        // 宿主没注入浮层（比如别的页面复用了这一栏）就静默不弹
        if (_preview is not { } preview || preview.Parent is not Canvas layer)
        {
            return;
        }

        Rect pane = TransformToVisual(layer).TransformBounds(
            new Rect(0, 0, ActualWidth, ActualHeight));
        Rect anchor = card.TransformToVisual(layer).TransformBounds(
            new Rect(0, 0, card.ActualWidth, card.ActualHeight));

        double x = Math.Max(PreviewEdgeInset, pane.X - PreviewWidth - PreviewGap);
        double bottom = Math.Max(PreviewEdgeInset, layer.ActualHeight - PreviewHeight - PreviewEdgeInset);
        double y = Math.Clamp(
            anchor.Y + anchor.Height / 2 - PreviewHeight / 2, PreviewEdgeInset, bottom);

        Canvas.SetLeft(preview, x);
        Canvas.SetTop(preview, y);
        preview.Visibility = Visibility.Visible;

        _growRow = row;
        preview.Show(row);

        // _hoverCard 留着（指针还压在这张卡上，OnPanePointerMoved 要靠它续命）；
        // 只把已经到点的等待与宽限计时撤掉。
        _growTimer.Stop();
        _growHideTimer.Stop();
    }

    /// <summary>指针在整栏里走：浮层开着时，只要指针还压着某张小卡（或正在拖标尺）就续命，
    /// 否则起宽限 —— 浮层挂在宿主页根层，这一层的 PointerMoved 收不到它上面的移动。</summary>
    private void OnPanePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!IsPreviewOpen)
        {
            return;
        }

        if (_hoverCard is not null || IsPreviewSeeking)
        {
            _growHideTimer.Stop();
        }
        else
        {
            StartGrowGrace();
        }
    }

    /// <summary>指针出了整栏：多半正跨过栏左缘去浮层，只起宽限不立刻收（浮层的 PointerEntered
    /// 会把宽限撤掉）。正在拖进度标尺时先不收。</summary>
    private void OnPanePointerExited(object sender, PointerRoutedEventArgs e)
    {
        _hoverCard = null;
        _hoverRow = null;
        _growTimer.Stop();

        if (IsPreviewOpen && !IsPreviewSeeking)
        {
            StartGrowGrace();
        }
    }

    /// <summary>指针在浮层上：续命（两棵树的 Entered/Exited 先后顺序不可靠，Moved 再兜一发）。</summary>
    private void OnGrowPointerMoved(object sender, PointerRoutedEventArgs e) => _growHideTimer.Stop();

    /// <summary>指针进了浮层：续命。</summary>
    private void OnGrowPointerEntered(object sender, PointerRoutedEventArgs e) => _growHideTimer.Stop();

    /// <summary>指针离开浮层：起宽限（可能只是挪回锚卡，或去点别的卡）。</summary>
    private void OnGrowPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (IsPreviewOpen && !IsPreviewSeeking)
        {
            StartGrowGrace();
        }
    }

    private void StartGrowGrace()
    {
        if (!_growHideTimer.IsRunning)
        {
            _growHideTimer.Start();
        }
    }

    /// <summary>点了浮卡：与点小卡同一条路（宿主进作者作品列表页，从这一条起播）。</summary>
    private void OnGrowSelected(object? sender, EventArgs e)
    {
        AuthorWorkRow? row = _growRow;
        HideGrowCard();

        if (row is not null)
        {
            WorkSelected?.Invoke(this, row.Card);
        }
    }

    /// <summary>浮层上的滚轮：它不在列表的 ScrollViewer 里，滚轮冒不到列表，这里自己推一格并收掉预览。</summary>
    private void OnGrowWheel(object sender, PointerRoutedEventArgs e)
    {
        if (!IsPreviewOpen)
        {
            return;
        }

        int delta = e.GetCurrentPoint((FrameworkElement)sender).Properties.MouseWheelDelta;
        HideGrowCard();

        double target = Math.Clamp(Scroll.VerticalOffset - delta, 0, Math.Max(0, Scroll.ScrollableHeight));
        Scroll.ChangeView(null, target, null, disableAnimation: true);
        e.Handled = true;
    }

    /// <summary>收掉预览：摘视频源、清账、把浮层 Visibility 收回 Collapsed。
    /// 滚动/换作者/点卡/收栏/离场都走它。</summary>
    private void HideGrowCard()
    {
        _growTimer.Stop();
        _growHideTimer.Stop();
        _hoverCard = null;
        _hoverRow = null;
        _growRow = null;

        if (_preview is { } preview)
        {
            preview.HideNow();
            preview.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>顶那枚「播放作者作品列表」：宿主 push 二级页，视频列表换成这位作者的作品。</summary>
    private void OnChannelClick(object sender, RoutedEventArgs e) => ChannelRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// 头部按作品列表的纵向偏移逐像素折叠——与音乐页 <c>MusicDetailPage.SyncHeaderWithScroll</c> 同一套做法：
    /// 进度 t = 偏移 / <see cref="HeaderCollapseDistance"/>（夹 0..1），再用 smoothstep 压一道，
    /// 让起步与收尾都不是硬邦邦的匀速。
    ///
    /// 关键是**不换骨架**：小节标题、作品总数、整幅按钮这块不是到点"啪"一下收掉，而是从
    /// <see cref="BlockCollapseFrom"/> 起，高度与上下留白一起压到 0——视口跟着一分一分变高，
    /// 列表就不会在某一帧整块跳上去。压到底（高度已经是 0）才把它们 Collapsed，
    /// 同一时刻把头右侧那枚小按钮的透明度拉满；这两件事都不再引起布局变化。
    ///
    /// 不走 Storyboard：这一路要跟着手指/滚轮逐格到位，动画只会慢半拍；代价是每一发 ViewChanged
    /// 排一次小范围布局（动的就头部这几枚元素）。
    /// </summary>
    private void SyncHeaderWithScroll()
    {
        double t = Math.Clamp(Scroll.VerticalOffset / HeaderCollapseDistance, 0, 1);
        double e = t * t * (3 - 2 * t);

        double avatar = Lerp(_avatarMax, AvatarMin, e);
        AuthorAvatar.Width = avatar;
        AuthorAvatar.Height = avatar;
        AuthorButtonGrid.ColumnSpacing = Lerp(_avatarGapMax, 6, e);
        AuthorNameText.FontSize = Lerp(_nameMaxFont, NameMinFont, e);
        SectionTitle.FontSize = Lerp(_sectionMaxFont, SectionMinFont, e);

        // 自然行高要在动任何一笔之前取：Height 一改，量到的就是缩过之后的那一行了
        if (_statsHeight <= 0 && AuthorStatsText.ActualHeight > 0)
        {
            _statsHeight = AuthorStatsText.ActualHeight;
        }

        double fade = e <= StatsFadeFrom ? 0 : (e - StatsFadeFrom) / (1 - StatsFadeFrom);
        AuthorStatsText.Opacity = 1 - fade;
        if (_statsHeight > 0)
        {
            AuthorStatsText.Height = _statsHeight * (1 - fade);
        }

        // 动作块的自然高度：只在它还"原样"（Height 未定）时量得到，量一次就够
        if (_sectionHeight <= 0 && double.IsNaN(SectionRow.Height) && SectionRow.ActualHeight > 0)
        {
            _sectionHeight = SectionRow.ActualHeight;
        }

        if (_channelHeight <= 0 && double.IsNaN(ChannelButton.Height) && ChannelButton.ActualHeight > 0)
        {
            _channelHeight = ChannelButton.ActualHeight;
        }

        double block = e <= BlockCollapseFrom ? 0 : (e - BlockCollapseFrom) / (1 - BlockCollapseFrom);
        double keep = 1 - block;

        // keep 回到 1 时把 Height 还给 Auto：字号/缩放变了还能自己长回去
        SectionRow.Height = _sectionHeight > 0 && keep < 1 ? _sectionHeight * keep : double.NaN;
        ChannelButton.Height = _channelHeight > 0 && keep < 1 ? _channelHeight * keep : double.NaN;
        SectionRow.Opacity = keep;
        ChannelButton.Opacity = keep;

        // 留白跟着收：只缩字号不收间距，折到底还是一片空。
        // 折成一行之后底边自己留 6——那两行都没了，不留就跟作品墙贴在一起。
        AuthorHeader.Margin = new Thickness(8, Lerp(10, 4, e), 8, Lerp(0, 6, block));
        SectionRow.Margin = new Thickness(16, Lerp(14, 4, e) * keep, 16, Lerp(10, 4, e) * keep);
        ChannelButton.Margin = new Thickness(12, 0, 12, Lerp(10, 6, e) * keep);

        // 小按钮与整幅那枚交叉淡入淡出。宽度也跟 block 走：展开时这一列是 0，昵称能一直排到
        // 右边那枚 ×（2026-11-07 用户要求：作者标签别被它挤短）；折到底才回到自然宽。
        CompactChannelButton.Opacity = block;
        double compactPixels = _compactWidth * block;
        if (!NearlyEqual(CompactChannelButton.Width, compactPixels))
        {
            CompactChannelButton.Width = compactPixels;
        }

        bool compact = block >= 0.999;
        if (compact != _compact)
        {
            SetCompact(compact);
        }
    }

    /// <summary>
    /// 折到底那一档的骨架：小节标题（「作者作品」+ 作品数）与整幅按钮收起，
    /// 动作缩成头像右侧那枚小字按钮——栏头就剩一行，首屏高度全让给作品墙。
    /// 调用时那两块的高度已经压到 0，所以这里只改可见性与命中，不会再挪布局。
    /// 展开回来时原样还回去，两副骨架共用同一个 <see cref="ChannelRequested"/>。
    /// </summary>
    private void SetCompact(bool compact)
    {
        _compact = compact;
        SectionRow.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        ChannelButton.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;

        // 展开档里那枚宽度是 0、透明度也是 0：别让它进 Tab 序、也别接鼠标（点不着看不见的东西）
        CompactChannelButton.IsHitTestVisible = compact;
        CompactChannelButton.IsTabStop = compact;
    }

    /// <summary>
    /// 量一次折叠态那枚小按钮的自然宽：它的列宽要按折叠进度乘（展开 0、折到底满宽），
    /// 不能让它一直占着位置把昵称挤短（2026-11-07 用户要求）。
    /// 量之前先把 Width 还给 Auto——上一轮可能已经把它收到 0，不收回去量到的还是 0。
    /// 只在第一次成功量到之前做，之后就是一次加法。
    /// </summary>
    private void EnsureCompactWidth()
    {
        if (_compactWidth > 0)
        {
            return;
        }

        CompactChannelButton.Width = double.NaN;
        CompactChannelButton.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _compactWidth = CompactChannelButton.DesiredSize.Width;
    }

    /// <summary>两个宽度是不是已经一样（差半像素以内算一样，免得每滚一格都排一次版）。</summary>
    private static bool NearlyEqual(double a, double b) =>
        (double.IsNaN(a) && double.IsNaN(b)) || Math.Abs(a - b) < 0.5;

    /// <summary>把元素裁到自己的边界：收缩时行高小于内容，不裁就会溢到下一行去。</summary>
    private static void ClipToBounds(FrameworkElement element) =>
        element.Clip = new RectangleGeometry { Rect = new Rect(0, 0, element.ActualWidth, element.ActualHeight) };

    private static double Lerp(double from, double to, double progress) => from + (to - from) * progress;

    private void OnAuthorClick(object sender, RoutedEventArgs e) => ProfileRequested?.Invoke(this, EventArgs.Empty);

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    private void ShowState(string? text, bool busy)
    {
        bool show = text is not null;
        StatePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        StateText.Text = text ?? string.Empty;
        StateRing.IsActive = show && busy;
        StateRing.Visibility = show && busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool Contains(string id)
    {
        foreach (AuthorWorkRow row in _rows)
        {
            if (string.Equals(row.Id, id, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>头像地址转图：空串或坏地址都回 null（PersonPicture 会自己落到首字母）。</summary>
    private static ImageSource? Picture(string url)
    {
        if (url.Length == 0)
        {
            return null;
        }

        try
        {
            return new BitmapImage(new Uri(url)) { DecodePixelWidth = 96 };
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

}
