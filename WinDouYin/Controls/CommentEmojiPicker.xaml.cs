using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.System;
using WinDouYin.Contracts;
using WinDouYin.Service;
using WinDouYin.ViewModels;
using WinDouYin.ViewModels.Chat;

namespace WinDouYin.Controls;

/// <summary>
/// 视频评论区用的表情面板：形态与私信那枚逐项对齐（用户 2026-10-29 点名"除了发送这一块，其余先与聊天的表情面板同步"）。
/// 面板结构、页签、搜索、贴纸卡右键收藏/改名、可拖高度与记忆，全按私信那套的值抄。
/// <b>两处故意不同</b>：① 点贴纸只往外报"选了哪一枚"，<b>暂存与发送归宿主</b>（评论区一条评论＝文字＋一枚贴纸或一张图，
/// 点一下即发是私信那套语义，搬过来就把待发卡那套顶掉了）；② 不摆「看更多」——这一路只取首页、没有游标。
/// </summary>
public sealed partial class CommentEmojiPicker : UserControl
{
    /// <summary>搜索框停手多久算提交一次（与私信那枚同值）。</summary>
    private const int SearchDebounceMs = 150;

    private const double BarRow = 14;
    private const double SearchRow = 32;
    private const double RowGap = 4;

    /// <summary>面板实高比"内容高度"多出来的那截＝白条 + 搜索框 + 三道 RowSpacing。</summary>
    private const double Chrome = BarRow + SearchRow + RowGap * 3;

    private bool _emojiBuilt;
    private bool _loading;
    private IReadOnlyList<StickerItem> _recentView = [];
    private long _recentRevision = -1;
    private SelectorBarItem? _renderedTab;
    private bool _pickerSetting;
    private Storyboard? _tabMotion;
    private StickerSource _source = StickerSource.Trending;
    private string _keyword = string.Empty;

    /// <summary>写全限定：本文件 <c>using Windows.System</c> 与 <c>Microsoft.UI.Dispatching</c> 两头都有同名一枚。</summary>
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _debounce;
    private StickerItem? _renaming;
    private FrameworkElement? _renameAnchor;
    private bool _barDragging;
    private double _dragStartY;
    private double _dragStartHeight;

    public CommentEmojiPicker()
    {
        InitializeComponent();
        TabContentHost.SizeChanged += (_, _) => UpdateTabClip();
    }

    /// <summary>贴纸格的数据源（x:Bind 过去；整页替换时只发一条 Reset）。</summary>
    public ObservableRangeCollection<StickerItem> Items { get; } = [];

    /// <summary>表情被点了：宿主决定插哪儿（评论区＝插评论输入框光标处）。</summary>
    public event EventHandler<EmojiItem>? EmojiPicked;

    /// <summary>贴纸被选了：<b>这里不发</b>，宿主决定暂存还是发送。</summary>
    public event EventHandler<StickerItem>? StickerPicked;

    /// <summary>弹层锚点：宿主给输入框（与私信那枚同口径——以整条输入框为锚点、弹层水平居中，
    /// 按钮只负责开合）。不给就退回贴在按钮上。类型收成 <c>FrameworkElement</c>：
    /// <c>ShowAt</c> 在 WinUI 收 <c>UIElement</c>、在 Uno 收 <c>FrameworkElement</c>，写窄一边必倒。</summary>
    public FrameworkElement? Anchor { get; set; }

    private static ViewModels.AppSettingsViewModel Settings() =>
        ((App)Application.Current).ViewModel.AppSettingsVM;

    /// <summary>这边到底有没有账号：罐里没 sessionid，或真问过服务端说没登，两者都算没号。
    /// 光看 <c>IsLoggedIn</c> 不够——过期的那枚还躺在罐里，它照样是 true。</summary>
    private static bool NoAccount =>
        !Douyin.Feed.IsLoggedIn || Douyin.Feed.LoginVerified == false;

    // ── 开合与高度 ────────────────────────────────────────────────────────────────

    private void OnTriggerClick(object sender, RoutedEventArgs e)
    {
        if (PickerFlyout.IsOpen)
        {
            PickerFlyout.Hide();
            return;
        }

        ApplyHeight();

        // 弹层以整条输入框为锚点（水平居中），按钮只管开合——与私信那枚同一条口径。
        PickerFlyout.ShowAt(Anchor ?? Trigger);
    }

    /// <summary>开之前把记着的高度落上去。等 <c>Opened</c> 再设就看得见它跳一下。</summary>
    private void ApplyHeight() => SetContentHeight(Settings().CommentPickerHeight);

    private double ContentHeight() => Host.Height - Chrome;

    private void SetContentHeight(double want) => Host.Height = Clamped(want) + Chrome;

    private static double Clamped(double want) =>
        Math.Clamp(want, Models.AppSettings.PickerMinHeight, Models.AppSettings.PickerMaxHeight);

    private void OnBarPressed(object sender, PointerRoutedEventArgs e)
    {
        _dragStartY = e.GetCurrentPoint(null).Position.Y;
        _dragStartHeight = ContentHeight();
        _barDragging = ResizeBar.CapturePointer(e.Pointer);
    }

    private void OnBarMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_barDragging)
        {
            return;
        }

        // 面板挂在输入框上方，长高是往上顶：指针往上走（Y 变小）＝高度变大
        SetContentHeight(_dragStartHeight + (_dragStartY - e.GetCurrentPoint(null).Position.Y));
    }

    private void OnBarReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_barDragging)
        {
            return;
        }

        _barDragging = false;
        ResizeBar.ReleasePointerCapture(e.Pointer);
        Settings().CommentPickerHeight = ContentHeight();   // 只由真拖过这一下写
    }

    /// <summary>指针被别处抢走：只断手感，不改已落定的高度。这枚事件是老式 PointerEventHandler。</summary>
    private void OnBarCaptureLost(object sender, PointerRoutedEventArgs e) => _barDragging = false;

    // ── 页签：选中只认 SelectorBar.SelectedItem 这一面 ────────────────────────────

    private async void OnPickerFlyoutOpened(object? sender, object e)
    {
        // 这枚弹层的 Opened 已被本处理器占住，主题补色写在最前面
        App.ApplyFlyoutTheme(sender!, e);
        AnimatedSticker.SetHostSuspended("comments", false);
        await SelectTabAsync(TabFromSettings(Settings()), remember: false);
    }

    private void OnPickerFlyoutClosed(object? sender, object e)
    {
        AnimatedSticker.SetHostSuspended("comments", true);
        _debounce?.Stop();
        _renameAnchor = null;
    }

    /// <summary>弹层挂在独立顶层、不跟着主窗根元素的运行期主题翻，开一次补一次（算法在 App.ApplyFlyoutTheme）。</summary>
    private void ThemeRefresh_Opened(object sender, object e) => App.ApplyFlyoutTheme(sender, e);

    private SelectorBarItem TabFromSettings(ViewModels.AppSettingsViewModel s) => s.CommentPickerTab switch
    {
        "Recent" => RecentStickerTab,
        "Favorite" => FavoriteStickerTab,
        "Trending" => TrendingStickerTab,
        "Search" => SearchStickerTab,
        _ => EmojiTab,
    };

    /// <summary>只有用户亲手点页签这一下才写记忆（程序摆位不写，与私信那枚同口径）。</summary>
    private void RememberTab(SelectorBarItem item) =>
        Settings().CommentPickerTab = ReferenceEquals(item, EmojiTab) ? "Emoji" : SourceOf(item).ToString();

    private StickerSource SourceOf(SelectorBarItem item)
    {
        if (ReferenceEquals(item, RecentStickerTab))
        {
            return StickerSource.Recent;
        }

        if (ReferenceEquals(item, FavoriteStickerTab))
        {
            return StickerSource.Favorite;
        }

        return ReferenceEquals(item, SearchStickerTab) ? StickerSource.Search : StickerSource.Trending;
    }

    private void OnTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!PickerFlyout.IsOpen || _pickerSetting)
        {
            return;
        }

        SelectorBarItem? tab = sender.SelectedItem as SelectorBarItem;

        // 弹层首次显示时 SelectorBar 会补发一发 SelectionChanged，而且比 Flyout.Opened 还早，带的是 XAML
        // 钉死的那格＝表情。那一发不是用户点的：屏上本来就已经是表情，所以"没上过屏"要按表情当参照早退，
        // 否则它会冒充手点把记忆顶成 Emoji（私信那枚踩过的同一条，10-29 探针数字）。
        if (tab is null || ReferenceEquals(tab, _renderedTab ?? EmojiTab))
        {
            return;
        }

        _ = SelectTabAsync(tab, remember: true);
    }

    /// <summary>兜底：个别情况下第一次点击只落到焦点、没提交选择。这一发是用户真点的，照写记忆。</summary>
    private void OnTabItemTapped(object sender, TappedRoutedEventArgs e)
    {
        if (!PickerFlyout.IsOpen || _pickerSetting)
        {
            return;
        }

        if (sender is SelectorBarItem item && !ReferenceEquals(Tabs.SelectedItem, item))
        {
            _ = SelectTabAsync(item, remember: true);
        }
    }

    /// <summary>摆页签并按那一格取数。这一路自己抬起的那发 SelectionChanged 由 <see cref="_pickerSetting"/>
    /// 挡回去，同一拍只刷一遍；<see cref="_renderedTab"/> 是第二道夹，管事件晚一拍才抬的情况。</summary>
    private async Task SelectTabAsync(SelectorBarItem tab, bool remember)
    {
        SelectorBarItem? previous = _renderedTab;
        bool animate = previous is not null;
        bool forward = TabOrder(tab) >= TabOrder(previous ?? EmojiTab);

        _pickerSetting = true;
        try
        {
            Tabs.SelectedItem = tab;
        }
        finally
        {
            _pickerSetting = false;
        }

        _renderedTab = tab;
        if (remember)
        {
            RememberTab(tab);
        }

        await RenderTabAsync(tab, animate, forward);
    }

    private int TabOrder(SelectorBarItem tab)
    {
        if (ReferenceEquals(tab, EmojiTab))
        {
            return 0;
        }

        if (ReferenceEquals(tab, RecentStickerTab))
        {
            return 1;
        }

        if (ReferenceEquals(tab, FavoriteStickerTab))
        {
            return 2;
        }

        if (ReferenceEquals(tab, TrendingStickerTab))
        {
            return 3;
        }

        return ReferenceEquals(tab, SearchStickerTab) ? 4 : 0;
    }

    private void ResetTabMotion()
    {
        _tabMotion?.Stop();
        _tabMotion = null;
        EmojiPane.Opacity = 1;
        StickerPane.Opacity = 1;
        EmojiPaneShift.X = 0;
        StickerPaneShift.X = 0;
    }

    private void UpdateTabClip()
    {
        if (TabContentHost.ActualWidth <= 0 || TabContentHost.ActualHeight <= 0)
        {
            return;
        }

        TabContentHost.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, TabContentHost.ActualWidth, TabContentHost.ActualHeight),
        };
    }

    private async Task RenderTabAsync(SelectorBarItem tab, bool animate, bool forward)
    {
        bool emoji = ReferenceEquals(tab, EmojiTab);
        FrameworkElement incoming = emoji ? EmojiPane : StickerPane;
        FrameworkElement outgoing = emoji ? StickerPane : EmojiPane;
        bool crossFade = animate && outgoing.Visibility == Visibility.Visible;

        ResetTabMotion();
        incoming.Visibility = Visibility.Visible;
        if (crossFade)
        {
            UpdateTabClip();
            _tabMotion = TabPaneMotion.Slide(
                incoming,
                TabPaneMotion.ShiftOf(incoming),
                outgoing,
                TabPaneMotion.ShiftOf(outgoing),
                TabContentHost.ActualWidth,
                forward);
            _tabMotion.Begin();
        }
        else
        {
            outgoing.Visibility = Visibility.Collapsed;
            if (animate)
            {
                _tabMotion = TabPaneMotion.Refresh(
                    incoming,
                    TabPaneMotion.ShiftOf(incoming),
                    forward);
                _tabMotion.Begin();
            }
        }

        // 贴纸容器 Collapsed 不会触发 AnimatedSticker 的 Unloaded；
        // 切到表情页签时点名停表，切回来再恢复。
        AnimatedSticker.SetHostSuspended("comments", emoji);
        if (emoji)
        {
            await ShowEmojiAsync();
        }
        else
        {
            await LoadStickersAsync(SourceOf(tab));
        }
    }

    // ── 搜索：常驻框、防抖打在框上、按当下那一格分流 ───────────────────────────────

    private void OnSearchTextChanged(object sender, TextChangedEventArgs args)
    {
        if (_debounce is null)
        {
            _debounce = DispatcherQueue.CreateTimer();
            _debounce.Interval = TimeSpan.FromMilliseconds(SearchDebounceMs);
            _debounce.IsRepeating = false;
            _debounce.Tick += async (_, _) =>
            {
                _debounce!.Stop();
                await SubmitSearchAsync();
            };
        }

        _debounce.Stop();
        _debounce.Start();
    }

    private async void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        e.Handled = true;
        _debounce?.Stop();
        await SubmitSearchAsync();
    }

    /// <summary>「表情」那一格＝在已装好的官方表里本地滤（官方没有关键词端点，一次给全）；
    /// 贴纸那四格里有词＝跳到「搜索」那一格；空词不跳，免得把人从当下那一格甩走。</summary>
    private async Task SubmitSearchAsync()
    {
        string word = SearchBox.Text.Trim();

        if (ReferenceEquals(_renderedTab, EmojiTab))
        {
            await ShowEmojiAsync();
            return;
        }

        if (word.Length == 0)
        {
            return;
        }

        _keyword = word;
        await SelectTabAsync(SearchStickerTab, remember: false);
    }

    // ── 表情格 ───────────────────────────────────────────────────────────────────

    private async Task ShowEmojiAsync()
    {
        if (_emojiBuilt)
        {
            ApplyEmojiFilter();
            return;
        }

        SetPickerStatus("正在读取官方表情…");
        try
        {
            if (await EnsureEmojiAsync() is not { Count: > 0 })
            {
                SetPickerStatus("表情表是空的");
                return;
            }

            _emojiBuilt = true;
            ApplyEmojiFilter();
        }
        catch (Exception ex)
        {
            SetPickerStatus("表情读取失败：" + ex.Message);
        }
    }

    /// <summary>表放在 <see cref="EmojiCatalog"/> 里与正文/弹幕共用：别的实例已经取到就直接用，不再发第二发。</summary>
    private static Task<IReadOnlyList<EmojiItem>> EnsureEmojiAsync() =>
        EmojiCatalog.Count > 0 ? Task.FromResult(EmojiCatalog.List) : LoadEmojiAsync();

    private static async Task<IReadOnlyList<EmojiItem>> LoadEmojiAsync()
    {
        // 拉取放线程池，回到 UI 再装表（EmojiCatalog 只许 UI 线程写）
        IReadOnlyList<EmojiItem> list = await Task.Run(() => Douyin.Feed.EmojiListAsync(CancellationToken.None));
        EmojiCatalog.Set(list);
        return EmojiCatalog.List;
    }

    private void ApplyEmojiFilter()
    {
        string word = SearchBox.Text.Trim();
        IReadOnlyList<EmojiItem> hits = word.Length == 0
            ? EmojiCatalog.List
            : [.. EmojiCatalog.List.Where(e => e.Code.Contains(word, StringComparison.OrdinalIgnoreCase))];

        ShowEmojiTiles(hits);
        SetPickerStatus(word.Length > 0 && hits.Count == 0 ? $"没有名字里有「{word}」的表情" : string.Empty);
    }

    private void ShowEmojiTiles(IReadOnlyList<EmojiItem> list)
    {
        var tiles = new List<EmojiTile>(list.Count);
        foreach (EmojiItem emoji in list)
        {
            tiles.Add(new EmojiTile(emoji));
        }

        EmojiRepeater.ItemsSource = tiles;
    }

    private void OnEmojiTileClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: EmojiItem emoji })
        {
            EmojiPicked?.Invoke(this, emoji);
        }
    }

    private void SetPickerStatus(string text)
    {
        PickerStatus.Text = text;
        PickerStatus.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ── 贴纸格：最近吃本机账本，收藏/热门/搜索吃官方，与私信同一批资源链 ────────────

    private async Task LoadStickersAsync(StickerSource source)
    {
        if (_loading)
        {
            return;
        }

        // 这一道是评论区故意不同于私信那枚的地方（用户 10-29 点名要留）：贴纸四格全要号，
        // 没号当场说清楚，不如让对方去登录。判据与本仓别处同一式（FollowingPage/ForYouPage 都用这一句）：
        // 罐里有枚过期的 sessionid 时，光看 IsLoggedIn 会一直以为有账号。
        if (NoAccount)
        {
            SetStickerStatus("登录之后才能发表情包");
            return;
        }

        _source = source;
        _loading = true;
        StickerLoading.Visibility = Visibility.Visible;
        SetStickerStatus(string.Empty);
        try
        {
            IReadOnlyList<StickerItem> items;
            bool waitingForKeyword = source == StickerSource.Search && _keyword.Length == 0;
            if (waitingForKeyword)
            {
                items = [];
            }
            else if (source == StickerSource.Recent)
            {
                items = RecentView();
            }
            else
            {
                IReadOnlyList<ImSticker> got = source switch
                {
                    StickerSource.Favorite => await Task.Run(() => Douyin.Feed.ImFavoriteStickersAsync(false, CancellationToken.None)),
                    StickerSource.Search => await SearchAsync(),
                    _ => await Task.Run(() => Douyin.Feed.ImStickersAsync(false, CancellationToken.None)),
                };

                var built = new List<StickerItem>(got.Count);
                foreach (ImSticker sticker in got)
                {
                    built.Add(new StickerItem(sticker, Douyin.Feed.IsImStickerFavorite(sticker.Id)));
                }

                items = built;
            }

            if (!SameView(Items, items))
            {
                Items.ReplaceAll(items);
            }
            else if (source == StickerSource.Recent)
            {
                RefreshFavorites(items);
            }

            SetStickerStatus(source switch
            {
                StickerSource.Search when waitingForKeyword => "请在输入框中进行搜索",
                StickerSource.Search when items.Count == 0 => "未搜索到相关内容",
                StickerSource.Recent when items.Count == 0 => "还没有最近用过的表情包",
                StickerSource.Favorite when items.Count == 0 => "还没有收藏表情包。在热门或搜索结果上点右键可以收藏。",
                StickerSource.Trending when items.Count == 0 => "表情包是空的",
                _ => string.Empty,
            });
        }
        catch (Exception ex)
        {
            SetStickerStatus("表情包没加载出来：" + ex.GetType().Name);
        }
        finally
        {
            _loading = false;
            StickerLoading.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>「最近」这一格吃本机账本，不吃 <c>recent/sticker/fetch</c>——那对端点实测写了读不回；
    /// 私信那枚也吃这一本，所以两边看到的是同一叠。</summary>
    private static IReadOnlyList<ImSticker> LocalRecent() =>
        [.. ImRecentStickerStore.Snapshot().Select(e => new ImSticker(
            e.Id, e.Name, e.Uri, [e.Url], e.Width, e.Height, e.Animated,
            AnimateUrlList: e.AnimateUrl.Length > 0 ? [e.AnimateUrl] : null))];

    /// <summary>
    /// 账本没变就复用整组格子，避免每次开「最近」都把静图 BitmapImage 与动图控件重建一遍。
    /// 收藏态会随号变化，复用前单独对一遍。
    /// </summary>
    private IReadOnlyList<StickerItem> RecentView()
    {
        long revision = ImRecentStickerStore.Revision;
        if (_recentRevision == revision)
        {
            RefreshFavorites(_recentView);
            return _recentView;
        }

        IReadOnlyList<ImSticker> got = LocalRecent();
        var items = new StickerItem[got.Count];
        for (int i = 0; i < got.Count; i++)
        {
            ImSticker sticker = got[i];
            items[i] = new StickerItem(sticker, Douyin.Feed.IsImStickerFavorite(sticker.Id));
        }

        _recentView = items;
        _recentRevision = revision;
        return items;
    }

    private static bool SameView(
        IReadOnlyList<StickerItem> current, IReadOnlyList<StickerItem> cached)
    {
        if (current.Count != cached.Count)
        {
            return false;
        }

        for (int i = 0; i < cached.Count; i++)
        {
            if (!ReferenceEquals(current[i], cached[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static void RefreshFavorites(IReadOnlyList<StickerItem> items)
    {
        foreach (StickerItem item in items)
        {
            item.IsFavorite = Douyin.Feed.IsImStickerFavorite(item.Id);
        }
    }

    /// <summary>自己起的名字服务端根本不知道：本机那一叠先摆上，再问官方、按 id 去重。</summary>
    private async Task<IReadOnlyList<ImSticker>> SearchAsync()
    {
        if (_keyword.Length == 0)
        {
            return [];
        }

        var list = new List<ImSticker>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (ImSticker local in ImStickerNameStore.Search(_keyword)
                     .Select(e => new ImSticker(
                         e.Id, e.Name, e.Uri, [e.Url], e.Width, e.Height, e.Animated,
                         AnimateUrlList: e.AnimateUrl.Length > 0 ? [e.AnimateUrl] : null)))
        {
            if (seen.Add(local.Id))
            {
                list.Add(local);
            }
        }

        foreach (ImSticker s in (await Task.Run(() => Douyin.Feed.ImSearchStickersAsync(
                     _keyword, 0, string.Empty, CancellationToken.None))).Items)
        {
            if (seen.Add(s.Id))
            {
                list.Add(s);
            }
        }

        return list;
    }

    private void SetStickerStatus(string text)
    {
        StickerStatus.Text = text;
        StickerStatus.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>点贴纸＝交出去暂存（这里不发）。</summary>
    private void OnStickerClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id }
            && Items.FirstOrDefault(s => s.Id == id) is { } item)
        {
            StickerPicked?.Invoke(this, item);
            PickerFlyout.Hide();
        }
    }

    private async void OnFavoriteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: string id } || Items.FirstOrDefault(s => s.Id == id) is not { } item)
        {
            return;
        }

        bool collect = !item.IsFavorite;
        try
        {
            (bool ok, string note) = await Douyin.Feed.ImStickerCollectAsync(item.Sticker, collect, CancellationToken.None);
            SetStickerStatus(note);
            if (!ok)
            {
                return;
            }

            item.IsFavorite = collect;
            if (_source == StickerSource.Favorite && !collect)
            {
                Items.Remove(item);
                if (Items.Count == 0)
                {
                    SetStickerStatus("还没有收藏表情包。在热门或搜索结果上点右键可以收藏。");
                }
            }
        }
        catch (Exception ex)
        {
            SetStickerStatus("收藏失败：" + ex.Message);
        }
    }

    /// <summary>记下"这发菜单是从哪枚卡叫出来的"，改名弹层才贴得准。ContextRequested 在 ContextFlyout 抬起之前，
    /// 这里只登记、不置 Handled（菜单照旧要摆出来）。</summary>
    private void OnStickerContextRequested(UIElement sender, ContextRequestedEventArgs args) =>
        _renameAnchor = sender as FrameworkElement;

    private void OnRenameClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: string id } || Items.FirstOrDefault(s => s.Id == id) is not { } item)
        {
            return;
        }

        _renaming = item;
        RenamePreview.Source = item.Image;
        RenameBox.Text = item.CustomName;
        RenameBox.MaxLength = ImStickerNameStore.MaxNameLength;   // 上限只认账本那一枚常量，XAML 里不抄第二份

        // 填内容放在 ShowAt 之前、不挂 Opening：弹层里那几枚控件是面板加载时就建好的对象树。
        FlyoutBase.GetAttachedFlyout(Host)?.ShowAt(_renameAnchor ?? Host);

        // 刚 ShowAt 那一下焦点还进不去弹层里的框；挪下一拍，顺手全选。
        DispatcherQueue.TryEnqueue(() =>
        {
            RenameBox.Focus(FocusState.Programmatic);
            RenameBox.SelectAll();
        });
    }

    private void OnRenameBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            CommitRename();
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            RenameFlyout.Hide();
        }
    }

    private void OnRenameSaveClick(object sender, RoutedEventArgs e) => CommitRename();

    private void OnRenameCancelClick(object sender, RoutedEventArgs e) => RenameFlyout.Hide();

    /// <summary>落名。留空＝撤掉自定义、回到官方原名。名字只改本机面板里的叫法，发出去的正文照旧带服务端原名。</summary>
    private void CommitRename()
    {
        if (_renaming is not { } item)
        {
            return;
        }

        ImSticker sticker = item.Sticker;
        ImStickerNameStore.SetName(new ImStickerNameStore.Entry(
            sticker.Id,
            RenameBox.Text,
            sticker.Uri,
            sticker.Url,
            sticker.Width,
            sticker.Height,
            sticker.Animated,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            sticker.AnimateUrl));

        foreach (StickerItem row in Items)
        {
            if (string.Equals(row.Id, sticker.Id, StringComparison.Ordinal))
            {
                row.RefreshName();
            }
        }

        RenameFlyout.Hide();
    }
}
