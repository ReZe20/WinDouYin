using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Navigation;
using WinDouYin.Contracts;

namespace WinDouYin.ViewModels;

/// <summary>
/// 热门直播宫格里的一张卡。底层是取数层归一过的 <see cref="LiveRoom"/>，
/// 这里只补界面要的文本：人数走项目统一的中文计数档（万/亿），空标题不摆空格子。
/// </summary>
public sealed class LiveRoomRow
{
    public LiveRoomRow(LiveRoom room)
    {
        Room = room;
    }

    public LiveRoom Room { get; }

    public string WebRid => Room.WebRid;

    public string Title =>
        Room.Title.Length > 0 ? Room.Title : Strings.Get("Live_Untitled");

    public string OwnerName => Room.OwnerName;

    public string Cover => Room.Cover;

    public string Avatar => Room.OwnerAvatar;

    public string ViewerText => CountText.FormatCn(Room.UserCount);

    /// <summary>浮层信息行用的一整句「x 人在看」；0 人不摆这一行（与封面角标同一判据）。</summary>
    public string ViewerLine =>
        Room.UserCount > 0
            ? string.Format(Strings.Get("Live_ViewerCount"), ViewerText)
            : string.Empty;

    public Visibility ViewerVisibility =>
        Room.UserCount > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>浮层信息行里的房间号；没有 web_rid 就不摆这一行。</summary>
    public string RoomLine =>
        Room.WebRid.Length > 0
            ? string.Format(Strings.Get("Live_RoomId"), Room.WebRid)
            : string.Empty;

    public Visibility RoomLineVisibility =>
        Room.WebRid.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>
/// 直播首页的一个一级分类（官方 categorynew/4_xxx 那 9 枚）。
/// 「全部」走热门流 webcast/feed；其余走 partition/detail/room/v2，partition 是不带类型前缀的 id。
/// </summary>
public sealed record LiveSection(string Tag, string LabelKey, string Partition, int PartitionType, bool IsAll)
{
    public string DisplayName => Strings.Get(LabelKey);
}

/// <summary>
/// 一个分类页的账面：分页、空态/错误态、滚动位置。
/// 二级页可能被缓存复用，也可能每次重建；账放在这里，两种口径下的内容都不丢。
/// </summary>
public sealed partial class LiveSectionState : INotifyPropertyChanged
{
    private bool _busy;
    private bool _hasMore = true;
    private bool _loadedOnce;
    private bool _statusIsError;
    private long _nextOffset;
    private int _version;
    private string _statusText = string.Empty;

    public LiveSectionState(LiveSection section)
    {
        Section = section;

        // 行一变，骨架/翻页环/重试钮这几枚派生态一起重算
        Rows.CollectionChanged += (_, _) =>
        {
            Raise(nameof(SkeletonVisibility));
            Raise(nameof(BusyVisibility));
            Raise(nameof(MoreVisibility));
            Raise(nameof(RetryVisibility));
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public LiveSection Section { get; }

    public ObservableCollection<LiveRoomRow> Rows { get; } = [];

    /// <summary>离开二级页时由页面回写，切回来按它恢复滚动位置。</summary>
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
            Raise(nameof(LoadedOnce));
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
            Raise(nameof(IsBusy));
            Raise(nameof(BusyVisibility));
            Raise(nameof(MoreVisibility));
            Raise(nameof(RefreshEnabled));
            Raise(nameof(RetryVisibility));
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
            Raise(nameof(HasMore));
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
            Raise(nameof(StatusText));
            Raise(nameof(StatusVisibility));
            Raise(nameof(RetryVisibility));
        }
    }

    public Visibility StatusVisibility =>
        StatusText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>首屏空窗期摆骨架屏；有内容之后不再拿骨架盖住列表。</summary>
    public Visibility SkeletonVisibility =>
        IsBusy && Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>空手等第一页时转圈（页头那枚）；有内容时环形留给"加载更多"那一行。</summary>
    public Visibility BusyVisibility =>
        IsBusy && Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility MoreVisibility =>
        IsBusy && Rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility RetryVisibility =>
        _statusIsError && !IsBusy && Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public bool RefreshEnabled => !IsBusy;

    /// <summary>
    /// 取一页。refresh=true 从第一页重来（旧内容先留着，等新页落地再换）；
    /// 否则按上一页的 offset/maxtime 往后翻。并发一律丢掉，滚轮触发不会叠发。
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

        LiveFeedPage page;
        try
        {
            // 取数与解码整段发进池线程：Task.Run 里没有同步上下文，那条链每一段续体都留在池上跑；
            // 外层这个 await 在 UI 上下文挂起，所以下面写 Rows 那一段照旧回到 UI 线程。
            page = await Task.Run(() => Section.IsAll
                ? Douyin.Feed.LiveFeedAsync(offset, CancellationToken.None)
                : Douyin.Feed.LiveCategoryFeedAsync(
                    Section.Partition, Section.PartitionType, offset, 15, CancellationToken.None));
        }
        catch (Exception ex)
        {
            if (version != _version)
            {
                return;
            }

            MfLog.Write("app: 直播分类取数失败 " + Section.Tag + " · " + ex.GetType().Name + " · " + ex.Message);
            SetStatus(
                Strings.Get(Rows.Count == 0 ? "Live_LoadFailed" : "Live_MoreFailed"),
                isError: true);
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
            return;
        }

        List<LiveRoomRow> incoming = [];
        HashSet<string> seen = refresh
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(Rows.Select(static row => row.WebRid), StringComparer.Ordinal);

        foreach (LiveRoom room in page.Items)
        {
            if (room.WebRid.Length == 0 || !seen.Add(room.WebRid))
            {
                continue;
            }

            incoming.Add(new LiveRoomRow(room));
        }

        if (refresh)
        {
            Rows.Clear();
        }

        foreach (LiveRoomRow row in incoming)
        {
            Rows.Add(row);
        }

        LoadedOnce = true;

        // 服务端的下一发指针没往前走就到头了，别在同一个 offset/maxtime 上打转
        long next = page.NextMaxTime;
        HasMore = page.HasMore && next > 0 && next != offset;
        if (HasMore)
        {
            _nextOffset = next;
        }

        if (Rows.Count == 0)
        {
            string empty = page.StatusCode != 0 && page.Note.Length > 0
                ? page.Note
                : Strings.Get("Live_Empty");
            SetStatus(empty, isError: false);
        }
        else if (incoming.Count == 0 && !HasMore)
        {
            SetStatus(Strings.Get("Live_EndOfList"), isError: false);
        }
        else
        {
            SetStatus(string.Empty, isError: false);
        }
    }

    public Task LoadMoreAsync() =>
        HasMore && !IsBusy && LoadedOnce ? LoadAsync(refresh: false) : Task.CompletedTask;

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
/// 直播页的壳账面：9 个一级分类、当前选中的分类、各分类的二级账，以及两枚缓存开关。
///
/// 缓存开关是给 MVVM 用的接口（预留给设置项/诊断）：
/// · <see cref="CacheShellPage"/> 决定直播壳页本身是否进主 Frame 的页缓存（默认开）；
/// · <see cref="CacheSectionPages"/> 决定二级分类页是否进子 Frame 的页缓存（默认关）。
///   Frame 的页缓存按**页面类型**复用，9 个分类共用同一个 <c>LiveFeedPage</c> 类型：开着 Required
///   就等于所有分类共用同一枚页面实例，切分类只是原地换内容，没有两枚页面可演 SlideNavigationTransition
///   （与精选页 Disabled 的口径对不上）。关掉只重建 UI，行与滚动仍按分类记在下面这本账里。
/// 两者都映射成标准 <see cref="NavigationCacheMode"/>，页面构造时照抄；改开关时抛
/// <see cref="CachePolicyChanged"/>，壳据此重建/重挂子 Frame。
///
/// 二级账按分类缓存，和页面是否被缓存无关：页面被重建也直接用账上已取到的行，
/// 滚动位置由页面在离开时回写、回来时恢复。
/// </summary>
public sealed partial class LiveViewModel : INotifyPropertyChanged
{
    private readonly Dictionary<string, LiveSectionState> _states = new(StringComparer.Ordinal);

    /// <summary>各本账「最近再用」的顺序（队首最久没碰）：给 <see cref="TrimLedgers"/> 决定先挤掉谁。</summary>
    private readonly List<string> _ledgerOrder = [];

    private LiveSectionState _current;
    private bool _cacheShellPage = true;
    private bool _cacheSectionPages;
    private string _selectedTag = "all";

    private LiveViewModel()
    {
        Sections =
        [
            new("all", "Live_SectionAll", "", 0, IsAll: true),
            new("chat", "Live_SectionChat", "101", 4, IsAll: false),
            new("music", "Live_SectionMusic", "102", 4, IsAll: false),
            new("game", "Live_SectionGame", "103", 4, IsAll: false),
            new("anime", "Live_SectionAnime", "104", 4, IsAll: false),
            new("dance", "Live_SectionDance", "105", 4, IsAll: false),
            new("culture", "Live_SectionCulture", "106", 4, IsAll: false),
            new("life", "Live_SectionLife", "107", 4, IsAll: false),
            new("sports", "Live_SectionSports", "108", 4, IsAll: false),
        ];

        _current = StateOf(Sections[0]);
        _current.PropertyChanged += OnCurrentPropertyChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>缓存口径变了：壳页据此重设自己的 NavigationCacheMode，并重建子 Frame。</summary>
    public event EventHandler? CachePolicyChanged;

    /// <summary>二级页点了某张卡：壳页把观看页开到**主** ContentFrame 上，返回键才归顶栏。</summary>
    public event EventHandler<LiveRoom>? RoomOpenRequested;

    public static LiveViewModel Shared { get; } = new();

    public IReadOnlyList<LiveSection> Sections { get; }

    /// <summary>当前二级页对应的分类账；壳页的刷新按钮与取数环都看它。</summary>
    public LiveSectionState Current => _current;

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
            Raise(nameof(SelectedTag));
        }
    }

    public Visibility BusyVisibility => Current.BusyVisibility;

    public bool RefreshEnabled => Current.RefreshEnabled;

    public bool CacheShellPage
    {
        get => _cacheShellPage;
        set
        {
            if (_cacheShellPage == value)
            {
                return;
            }

            _cacheShellPage = value;
            Raise(nameof(CacheShellPage));
            Raise(nameof(ShellCacheMode));
            CachePolicyChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool CacheSectionPages
    {
        get => _cacheSectionPages;
        set
        {
            if (_cacheSectionPages == value)
            {
                return;
            }

            _cacheSectionPages = value;
            Raise(nameof(CacheSectionPages));
            Raise(nameof(SectionCacheMode));
            CachePolicyChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public NavigationCacheMode ShellCacheMode =>
        CacheShellPage ? NavigationCacheMode.Required : NavigationCacheMode.Disabled;

    public NavigationCacheMode SectionCacheMode =>
        CacheSectionPages ? NavigationCacheMode.Required : NavigationCacheMode.Disabled;

    public LiveSection Find(string tag) =>
        Sections.FirstOrDefault(s => string.Equals(s.Tag, tag, StringComparison.Ordinal)) ?? Sections[0];

    public LiveSectionState StateOf(LiveSection section)
    {
        if (!_states.TryGetValue(section.Tag, out LiveSectionState? state))
        {
            state = new LiveSectionState(section);
            _states[section.Tag] = state;
        }

        TouchLedger(section.Tag);
        TrimLedgers(state);
        return state;
    }

    /// <summary>刚用上手的这本挪到队尾：将来账本挤人，最后才轮到它。</summary>
    private void TouchLedger(string tag)
    {
        _ledgerOrder.Remove(tag);
        _ledgerOrder.Add(tag);
    }

    /// <summary>与精选/短剧同一条账本上限（设置页「页面」那枚开关与大小预设）：超了按<b>最久没再用</b>挤掉，
    /// 正看着的这一本和手上压着一发在飞的那本不动。</summary>
    private void TrimLedgers(LiveSectionState keep)
    {
        int limit = PageCachePolicy.MaxLedgers;
        foreach (string tag in _ledgerOrder.ToArray())
        {
            if (_states.Count <= limit)
            {
                return;
            }

            if (string.Equals(tag, keep.Section.Tag, StringComparison.Ordinal))
            {
                continue;
            }

            if (!_states.TryGetValue(tag, out LiveSectionState? old))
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

    /// <summary>二级页点卡时喊一声，壳页负责在主 Frame 上开观看页（子 Frame 里的返回键不归顶栏）。</summary>
    public void RequestOpenRoom(LiveRoom room) => RoomOpenRequested?.Invoke(this, room);

    /// <summary>二级页进场时调用：把当前账换到它，并记住分类供壳页下次启动落位。</summary>
    public void Select(LiveSection section)
    {
        SelectedTag = section.Tag;
        LiveSectionState next = StateOf(section);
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
        if (e.PropertyName is nameof(LiveSectionState.BusyVisibility) or nameof(LiveSectionState.RefreshEnabled))
        {
            Raise(nameof(BusyVisibility));
            Raise(nameof(RefreshEnabled));
        }
    }

    private void Raise([CallerMemberName] string name = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
