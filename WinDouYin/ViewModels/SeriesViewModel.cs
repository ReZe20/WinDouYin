using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using WinDouYin.Contracts;

namespace WinDouYin.ViewModels;

/// <summary>
/// 短剧页的一枚分类。顶栏那 21 枚里没有独立的分类端点：<b>同一发 <c>series/card/feed</c> 换
/// <see cref="ContentType"/></b>（2026-10-26 逐枚点页签实录，表见 API-MAP 六节）；
/// 只有「热榜」是另一发 <c>series/hot/list</c>，所以它单独带 <see cref="IsHot"/>。
/// 「推荐」是不带 <c>content_type</c>，不是带 0。
/// </summary>
public sealed record SeriesCategory(string Tag, string Label, string ContentType, bool IsHot);

/// <summary>
/// 一张短剧卡。卡面摆海报 + 集数 + 播放数 + 剧名 + 作者/标签；
/// 悬停浮卡多摆的那几项（简介、收藏、进入提示）由 XAML 直接读同一批属性。
///
/// <see cref="Preview"/> 是**悬停才取**的：列表回包（<c>card/feed</c>）里只有 <c>aweme_id</c>，
/// 没有 video，所以预览地址得单条详情换一次（<c>multi/aweme/detail</c>）。取过就记在这行上，
/// 同一张卡再悬停不重发；取不到（下架/付费挡住）就把 <c>PreviewFailed</c> 钉上，也不再重试。
/// </summary>
public sealed partial class SeriesRow : INotifyPropertyChanged
{
    private string _preview = string.Empty;
    private bool _previewChecked;
    private bool _previewLoading;

    public SeriesRow(PlayletCard item, SeriesCategory category)
    {
        Item = item;
        Category = category;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public PlayletCard Item { get; }

    /// <summary>这张卡出自哪本账：壳页开剧集时要把提示写回**那一类**的状态行，不能只认「当前分类」。</summary>
    public SeriesCategory Category { get; }

    public string SeriesId => Item.SeriesId;

    public string AwemeId => Item.AwemeId;

    public string Name => Item.Name;

    public string Desc => Item.Desc;

    public string Cover => Item.Cover;

    public string Author => Item.Author;

    /// <summary>作者行：没有作者（热榜少数条目）就整行不摆，不留一个孤零零的 @。</summary>
    public string AuthorLine => Item.Author.Length > 0 ? "@" + Item.Author : string.Empty;

    public Visibility AuthorVisibility =>
        Item.Author.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>标签行：「爱情」这类分类名（实测每枚卡的 <c>series_content_types_new[0]</c> 就是所点分类那枚）。</summary>
    public string TagText => Item.TagText;

    public Visibility TagVisibility =>
        Item.TagText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>集数文案直接用服务端那枚「68集全」，不自拼「共 68 集」。</summary>
    public string EpisodeText => Item.StatusText;

    public Visibility EpisodeVisibility =>
        Item.StatusText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>播放数：官方卡面左上角那个数（实测口径就是 <c>stats.play_vv</c>，不是收藏）。</summary>
    public string PlayText => CountText.FormatCn(Item.PlayCount);

    public string CollectText => CountText.FormatCn(Item.CollectCount);

    public Visibility CollectVisibility => Item.CollectCount > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>付费剧标记：<c>is_charge_series=1</c>（实测热榜那些免费短剧是 0）。</summary>
    public Visibility ChargeVisibility => Item.IsCharge ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>整部剧的分享链（<c>share_info.share_url</c>，iesdouyin 的 playlet 页）。</summary>
    public string ShareUrl => Item.ShareUrl;

    public string Preview
    {
        get => _preview;
        private set
        {
            if (string.Equals(_preview, value, StringComparison.Ordinal))
            {
                return;
            }

            _preview = value;
            Raise();
            Raise(nameof(PreviewVisibility));
        }
    }

    /// <summary>浮层里有没有东西可播：没取到就让它停着，封面照旧（不摆一块黑）。</summary>
    public Visibility PreviewVisibility => _preview.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>取过（成功或失败）就不再发第二发。</summary>
    public bool PreviewChecked => _previewChecked;

    /// <summary>
    /// 取这一行的预览地址（首集）。只在指针已经落到卡上时才被调用，扫过去没停住的卡一分钱不花。
    /// 调用方不等它：浮层先按「只有封面」演起来，地址到了再换源。
    ///
    /// 两条路：推荐/分类那 20 枚页签的卡自带卡级 <c>aweme_id</c>（实测就是第一集），走单条详情；
    /// 「热榜」那发（<c>series/hot/list</c>）**没有卡级 id**，就按逐集链取一集（<c>count=1</c>）——
    /// 这一发顺带也把「点卡要开的到底是哪一集」认好了，两条路口径一致。
    /// </summary>
    public async Task EnsurePreviewAsync()
    {
        if (_previewChecked || _previewLoading)
        {
            return;
        }

        if (AwemeId.Length == 0 && SeriesId.Length == 0)
        {
            return;
        }

        _previewLoading = true;
        try
        {
            if (AwemeId.Length > 0)
            {
                VideoCard? card = await Task.Run(() => Douyin.Feed.VideoDetailAsync(AwemeId, CancellationToken.None));
                Preview = card is { Play.Length: > 0 } ? card.Play : string.Empty;
            }
            else
            {
                PlayletEpisodePage page = await Task.Run(() => Douyin.Feed.PlayletEpisodesAsync(
                    SeriesId, 0, 1, CancellationToken.None));
                Preview = page.Items.Count > 0 ? page.Items[0].Card.Play : string.Empty;
            }
        }
        catch
        {
            // 预览是锦上添花：取不到就只给封面，别把悬停链顶出一行红字。
        }
        finally
        {
            _previewLoading = false;
            _previewChecked = true;
        }
    }

    private void Raise([CallerMemberName] string name = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 一枚分类的一本账：行、翻页指针、状态文案与滚动位置。页面被重建不影响账面
/// （与直播页 <c>LiveSectionState</c> 同一口径）。
/// </summary>
public sealed partial class SeriesCategoryState : INotifyPropertyChanged
{
    private bool _busy;
    private bool _hasMore = true;
    private bool _loadedOnce;
    private bool _statusIsError;
    private long _nextOffset;
    private int _version;
    private string _statusText = string.Empty;

    public SeriesCategoryState(SeriesCategory category) => Category = category;

    public event PropertyChangedEventHandler? PropertyChanged;

    public SeriesCategory Category { get; }

    public ObservableCollection<SeriesRow> Rows { get; } = [];

    /// <summary>滚动位置由页面在离开时回写、回来时恢复（账在这里，不在页面里）。</summary>
    public double ScrollOffset { get; set; }

    public bool LoadedOnce
    {
        get => _loadedOnce;
        private set
        {
            if (_loadedOnce == value)
            {
                return;
            }

            _loadedOnce = value;
            Raise();
            Raise(nameof(SkeletonVisibility));
        }
    }

    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (_busy == value)
            {
                return;
            }

            _busy = value;
            Raise();
            Raise(nameof(SkeletonVisibility));
            Raise(nameof(MoreVisibility));
            Raise(nameof(BusyVisibility));
            Raise(nameof(RefreshEnabled));
        }
    }

    public bool HasMore
    {
        get => _hasMore;
        private set
        {
            if (_hasMore == value)
            {
                return;
            }

            _hasMore = value;
            Raise();
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (string.Equals(_statusText, value, StringComparison.Ordinal))
            {
                return;
            }

            _statusText = value;
            Raise();
            Raise(nameof(StatusVisibility));
        }
    }

    public Visibility StatusVisibility => _statusText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>骨架屏只在「第一页还没落地」那段空窗摆着——数据一到整层收掉。</summary>
    public Visibility SkeletonVisibility =>
        Rows.Count == 0 && IsBusy ? Visibility.Visible : Visibility.Collapsed;

    public Visibility BusyVisibility => IsBusy ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>底部那一行「继续加载中」：只在已经有内容、又正在取下一页时亮。</summary>
    public Visibility MoreVisibility =>
        IsBusy && Rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility RetryVisibility => _statusIsError && Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public bool RefreshEnabled => !IsBusy;

    /// <summary>
    /// 取一页。refresh=true 从第一页重来（旧内容先留着，等新页落地再换）；否则按上一页回包的
    /// <c>offset</c> 往后翻。并发一律丢掉——滚轮与预取都可能撞上来，同一分类同时打两发只会互相顶掉指针。
    /// </summary>
    public async Task LoadAsync(bool refresh)
    {
        if (IsBusy)
        {
            return;
        }

        refresh |= !LoadedOnce;
        IsBusy = true;
        int version = ++_version;
        long offset = refresh ? 0 : _nextOffset;

        if (Rows.Count == 0)
        {
            SetStatus(string.Empty, isError: false);
        }

        PlayletFeedPage page;
        try
        {
            // 与直播同一口径：取数与解码进池线程，下面写 Rows 那一段才回 UI 线程
            page = await Task.Run(() => Category.IsHot
                ? Douyin.Feed.PlayletHotAsync(CancellationToken.None)
                : Douyin.Feed.PlayletFeedAsync(Category.ContentType, offset, CancellationToken.None));
        }
        catch (Exception ex)
        {
            if (version != _version)
            {
                return;
            }

            MfLog.Write("app: 短剧取数失败 " + Category.Tag + " · " + ex.GetType().Name + " · " + ex.Message);
            SetStatus(Strings.Get(Rows.Count == 0 ? "Series_LoadFailed" : "Series_MoreFailed"), isError: true);
            return;
        }
        finally
        {
            if (version == _version)
            {
                IsBusy = false;
            }
        }

        if (version != _version)
        {
            return;   // 刷新/换号把这一代发作废了（代次守卫，与精选页同一口径）
        }

        HashSet<string> seen = refresh
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(Rows.Select(static row => row.SeriesId), StringComparer.Ordinal);

        var incoming = new List<SeriesRow>();
        foreach (PlayletCard card in page.Items)
        {
            if (card.SeriesId.Length == 0 || !seen.Add(card.SeriesId))
            {
                continue;
            }

            incoming.Add(new SeriesRow(card, Category));
        }

        if (refresh)
        {
            Rows.Clear();
        }

        foreach (SeriesRow row in incoming)
        {
            Rows.Add(row);
        }

        LoadedOnce = true;
        Raise(nameof(SkeletonVisibility));

        // 指针没往前走就是到头了（热榜那一发根本不给 offset，天然到此为止）
        long next = page.Offset;
        HasMore = page.HasMore && next > 0 && next != offset;
        if (HasMore)
        {
            _nextOffset = next;
        }

        if (Rows.Count == 0)
        {
            SetStatus(page.StatusCode != 0 && page.Note.Length > 0
                ? page.Note
                : Strings.Get("Series_Empty"), isError: false);
        }
        else if (incoming.Count == 0 && !HasMore)
        {
            SetStatus(Strings.Get("Series_EndOfList"), isError: false);
        }
        else
        {
            SetStatus(string.Empty, isError: false);
        }
    }

    public Task LoadMoreAsync() =>
        HasMore && !IsBusy && LoadedOnce ? LoadAsync(refresh: false) : Task.CompletedTask;

    /// <summary>预取：只有这一本账还没碰过、且此刻没在取，才发第一页。</summary>
    public Task PrefetchAsync() =>
        LoadedOnce || IsBusy ? Task.CompletedTask : LoadAsync(refresh: true);

    /// <summary>页面级的一句提示（开剧集时用这一行说「读取中 / 没打开」，不新摆控件）。</summary>
    public void Tip(string text) => SetStatus(text, isError: false);

    private void SetStatus(string text, bool isError)
    {
        _statusIsError = isError;
        StatusText = text;
        Raise(nameof(RetryVisibility));
    }

    private void Raise([CallerMemberName] string name = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 短剧页的壳账面：21 枚分类、当前分类、各分类的账，外加「正在开剧集」这一枚状态
/// （点卡要先换逐集列表，那半秒得让顶栏的环转起来）。
///
/// 命名口径记一句：取数层的类型叫 <c>Playlet*</c>（官方分享链就是 <c>/share/playlet/</c>），
/// 界面这一层叫 <c>Series*</c>（与接口路径 <c>series/*</c> 和左栏「短剧」对齐）。
/// <c>Contracts</c> 里先占了的 <c>SeriesCard</c> 是主页「短剧」页签那张卡，不是这里这张，别混。
///
/// 账不按账号分：这条链实测匿名也回数据（2026-10-26 内置浏览器没登录照样出卡），
/// 所以没有精选页那套 <c>ResetForAccount</c>——换号不该把已经翻到的海报清掉。
/// </summary>
public sealed partial class SeriesViewModel : INotifyPropertyChanged
{
    /// <summary>顶栏 21 枚（官方顺序）。「推荐」不带 content_type，「热榜」走 hot/list。</summary>
    public static readonly IReadOnlyList<SeriesCategory> CategoryTable =
    [
        new("recommend", "推荐", "", false),
        new("hot", "热榜", "", true),
        new("1", "榜单", "1", false),
        new("1940", "爱情", "1940", false),
        new("1957", "剧情", "1957", false),
        new("1944", "逆袭", "1944", false),
        new("2092", "反转", "2092", false),
        new("1941", "亲情", "1941", false),
        new("2091", "恩怨", "2091", false),
        new("1946", "玄幻", "1946", false),
        new("1945", "奇幻", "1945", false),
        new("1958", "古装", "1958", false),
        new("1950", "悬疑", "1950", false),
        new("1942", "友情", "1942", false),
        new("1956", "喜剧", "1956", false),
        new("2088", "犯罪", "2088", false),
        new("1951", "惊悚", "1951", false),
        new("1943", "青春", "1943", false),
        new("1947", "科幻", "1947", false),
        new("1948", "仙侠", "1948", false),
        new("1959", "其他", "1959", false),
    ];

    private readonly Dictionary<string, SeriesCategoryState> _states = new(StringComparer.Ordinal);

    /// <summary>各本账「最近再用」的顺序（队首最久没碰）：给 <see cref="TrimLedgers"/> 决定先挤掉谁。</summary>
    private readonly List<string> _ledgerOrder = [];

    private SeriesCategoryState _current;
    private bool _opening;
    private string _selectedTag = "recommend";

    private SeriesViewModel()
    {
        _current = StateOf(CategoryTable[0]);
        _current.PropertyChanged += OnCurrentPropertyChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>二级页点了某张卡：壳页负责在**主** Frame 上开视频页（开在子 Frame 里顶栏的返回键不亮）。</summary>
    public event EventHandler<SeriesRow>? OpenRequested;

    public void RequestOpen(SeriesRow row) => OpenRequested?.Invoke(this, row);

    public static SeriesViewModel Shared { get; } = new();

    public IReadOnlyList<SeriesCategory> Categories => CategoryTable;

    /// <summary>当前页那一本账；壳页的刷新钮与取数环都看它。</summary>
    public SeriesCategoryState Current => _current;

    public string SelectedTag
    {
        get => _selectedTag;
        set
        {
            if (string.Equals(_selectedTag, value, StringComparison.Ordinal))
            {
                return;
            }

            _selectedTag = value;
            Raise();
        }
    }

    /// <summary>正在换逐集列表（点了一张卡）。环转这一段时间，不额外摆进度条。</summary>
    public bool IsOpening
    {
        get => _opening;
        set
        {
            if (_opening == value)
            {
                return;
            }

            _opening = value;
            Raise();
            Raise(nameof(BusyVisibility));
            Raise(nameof(RefreshEnabled));
        }
    }

    public Visibility BusyVisibility =>
        _current.BusyVisibility == Visibility.Visible || IsOpening
            ? Visibility.Visible
            : Visibility.Collapsed;

    public bool RefreshEnabled => _current.RefreshEnabled && !IsOpening;

    public SeriesCategory Find(string tag) =>
        Categories.FirstOrDefault(c => string.Equals(c.Tag, tag, StringComparison.Ordinal)) ?? Categories[0];

    public SeriesCategoryState StateOf(SeriesCategory category)
    {
        if (!_states.TryGetValue(category.Tag, out SeriesCategoryState? state))
        {
            state = new SeriesCategoryState(category);
            _states[category.Tag] = state;
        }

        TouchLedger(category.Tag);
        TrimLedgers(state);
        return state;
    }

    /// <summary>刚用上手的这本挪到队尾：将来账本挤人，最后才轮到它。</summary>
    private void TouchLedger(string tag)
    {
        _ledgerOrder.Remove(tag);
        _ledgerOrder.Add(tag);
    }

    /// <summary>与精选同一条账本上限（设置页「页面」那枚开关与大小预设）：超了按<b>最久没再用</b>挤掉，
    /// 正看着的这一本和手上压着一发在飞的那本不动。</summary>
    private void TrimLedgers(SeriesCategoryState keep)
    {
        int limit = PageCachePolicy.MaxLedgers;
        foreach (string tag in _ledgerOrder.ToArray())
        {
            if (_states.Count <= limit)
            {
                return;
            }

            if (string.Equals(tag, keep.Category.Tag, StringComparison.Ordinal))
            {
                continue;
            }

            if (!_states.TryGetValue(tag, out SeriesCategoryState? old))
            {
                _ledgerOrder.Remove(tag);
                continue;
            }

            if (ReferenceEquals(old, _current) || old.IsBusy)
            {
                continue;
            }

            _states.Remove(tag);
            _ledgerOrder.Remove(tag);
        }
    }

    /// <summary>二级页进场时调用：把当前账换到它，并记住分类供下次进来落位。</summary>
    public void Select(SeriesCategory category)
    {
        SelectedTag = category.Tag;
        SeriesCategoryState next = StateOf(category);
        if (ReferenceEquals(next, _current))
        {
            return;
        }

        _current.PropertyChanged -= OnCurrentPropertyChanged;
        _current = next;
        _current.PropertyChanged += OnCurrentPropertyChanged;
        Raise(nameof(Current));
        Raise(nameof(BusyVisibility));
        Raise(nameof(RefreshEnabled));
    }

    private void OnCurrentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SeriesCategoryState.BusyVisibility) or nameof(SeriesCategoryState.RefreshEnabled))
        {
            Raise(nameof(BusyVisibility));
            Raise(nameof(RefreshEnabled));
        }
    }

    private void Raise([CallerMemberName] string name = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
