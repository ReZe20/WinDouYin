using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using WinDouYin.Native;

namespace WinDouYin.ViewModels;

/// <summary>精选页一个分类（页面实例的 17 项，顺序照 2026-10-21 官方 DOM 的页签条）。</summary>
public sealed record FeaturedCategory(string Label, string Tag);

/// <summary>
/// 一张精选卡。底层是 feed 那条 <see cref="NativeCard"/>，这里只补"视图要的两副面孔"：
/// 大卡（标题/作者压在封面上）与小卡（信息在封面下）。同一份模板切换，避免两套封面重复下载。
/// </summary>
public sealed class FeaturedRow : INotifyPropertyChanged
{
    private bool _isHero;
    private bool _hovered;
    private bool _menuOpen;

    public FeaturedRow(NativeFeaturedItem item)
    {
        Item = item;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public NativeFeaturedItem Item { get; }

    public NativeCard Card => Item.Card;

    public string Id => Card.Id;

    public string Play => Card.Play;

    public string Cover => Card.Cover;

    public string Title => Card.Desc;

    public string LikeText => CountText.FormatCn(Card.Digg);

    public string AuthorLine => "@" + Card.Author + " · " + RelativeTime.Format(Card.CreateTime);

    public string DurationText => Clock(Card.DurationMs);

    public Visibility FollowVisibility => Item.Followed ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>首卡大卡态：由页面按内容宽切换（官方 ≥1536 视口才起）。</summary>
    public bool IsHero
    {
        get => _isHero;
        set
        {
            if (_isHero == value)
            {
                return;
            }

            _isHero = value;
            Raise(nameof(HeroVisibility));
            Raise(nameof(SmallVisibility));
            Raise(nameof(MoreVisibility));
        }
    }

    /// <summary>指针停在卡上：官方那枚 ⋮ 才浮出来。</summary>
    public bool Hovered
    {
        get => _hovered;
        set
        {
            if (_hovered == value)
            {
                return;
            }

            _hovered = value;
            Raise(nameof(MoreVisibility));
        }
    }

    /// <summary>⋮ 的菜单开着：这期间指针离开卡片也不能把按钮收掉（收掉锚点，菜单会跟着关）。</summary>
    public bool MenuOpen
    {
        get => _menuOpen;
        set
        {
            if (_menuOpen == value)
            {
                return;
            }

            _menuOpen = value;
            Raise(nameof(MoreVisibility));
        }
    }

    public Visibility HeroVisibility => IsHero ? Visibility.Visible : Visibility.Collapsed;

    public Visibility SmallVisibility => IsHero ? Visibility.Collapsed : Visibility.Visible;

    public Visibility MoreVisibility => (Hovered || MenuOpen) && !IsHero ? Visibility.Visible : Visibility.Collapsed;

    private void Raise([CallerMemberName] string name = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static string Clock(int milliseconds)
    {
        if (milliseconds <= 0)
        {
            return string.Empty;
        }

        int whole = milliseconds / 1000;
        int hours = whole / 3600;
        int minutes = whole % 3600 / 60;
        int seconds = whole % 60;
        return hours > 0
            ? $"{hours}:{minutes:00}:{seconds:00}"
            : $"{minutes:00}:{seconds:00}";
    }
}

/// <summary>
/// 精选页账面：分页取数（module/feed，一页 20）、分类切换、大卡态。
/// 不做缓存——每次进页/切分类都从 refresh_index=1 重取（官方也是这么做的）。
/// 上限 240 条：ItemsRepeater 这里不虚拟化（见 FeaturedGridLayout），再堆下去封面会占满内存。
/// </summary>
public sealed class FeaturedViewModel : INotifyPropertyChanged
{
    public const int PageSize = 20;
    public const int MaxItems = 240;

    /// <summary>17 枚页签的官方顺序与 tag_id（全部是空串，不是 0）。</summary>
    public static readonly IReadOnlyList<FeaturedCategory> CategoryTable =
    [
        new("全部", ""),
        new("公开课", "100000"),
        new("游戏", "300205"),
        new("二次元", "300206"),
        new("音乐", "300209"),
        new("影视", "300215"),
        new("美食", "300204"),
        new("知识", "300213"),
        new("小剧场", "300214"),
        new("生活vlog", "300216"),
        new("体育", "300207"),
        new("旅行", "300221"),
        new("亲子", "300217"),
        new("动物", "300220"),
        new("三农", "300219"),
        new("汽车", "300218"),
        new("美妆穿搭", "300222"),
    ];

    private readonly ObservableCollection<FeaturedRow> _items = [];
    private int _generation;
    private int _refreshIndex = 1;
    private bool _hasMore = true;
    private bool _loading;
    private bool _heroMode;
    private bool _busy;
    private string _statusText = string.Empty;
    private Visibility _statusVisibility = Visibility.Collapsed;
    private Visibility _busyVisibility = Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>一页铺进账面之后叫一声：页面借此把大卡播放器挂到新的首卡上。</summary>
    public event EventHandler? ItemsChanged;

    public ObservableCollection<FeaturedRow> Items => _items;

    public IReadOnlyList<FeaturedCategory> Categories => CategoryTable;

    public FeaturedCategory? Current { get; private set; }

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value, nameof(StatusText));
    }

    public Visibility StatusVisibility
    {
        get => _statusVisibility;
        private set => Set(ref _statusVisibility, value, nameof(StatusVisibility));
    }

    public Visibility BusyVisibility
    {
        get => _busyVisibility;
        private set => Set(ref _busyVisibility, value, nameof(BusyVisibility));
    }

    public bool HasHero => _heroMode && _items.Count > 0;

    /// <summary>页面按内容宽设定的模式（空账面时也要能读，用来避免重复设值）。</summary>
    public bool HeroMode => _heroMode;

    public bool CanLoadMore => _hasMore && !_busy && _items.Count < MaxItems;

    /// <summary>切分类：作废旧请求、清账面、从第一页重取。</summary>
    public async Task RefreshAsync(FeaturedCategory category)
    {
        _generation++;
        int generation = _generation;
        Current = category;
        _items.Clear();
        _refreshIndex = 1;
        _hasMore = true;
        _busy = true;
        BusyVisibility = Visibility.Visible;
        StatusVisibility = Visibility.Collapsed;
        ItemsChanged?.Invoke(this, EventArgs.Empty);

        await LoadAsync(generation, reset: true);
    }

    /// <summary>滚到底：取下一页。同一时间只放一发。</summary>
    public async Task LoadMoreAsync()
    {
        if (_busy || !_hasMore || _items.Count >= MaxItems)
        {
            return;
        }

        _busy = true;
        _refreshIndex++;
        BusyVisibility = Visibility.Visible;
        await LoadAsync(_generation, reset: false);
    }

    /// <summary>页面按内容宽调：宽了起大卡，窄了退回统一网格。</summary>
    public void SetHeroMode(bool hero)
    {
        if (_heroMode == hero)
        {
            return;
        }

        _heroMode = hero;
        ApplyHero();
    }

    private async Task LoadAsync(int generation, bool reset)
    {
        try
        {
            if (!FeedService.Feed.IsLoggedIn)
            {
                StatusText = "登录后才会出现精选内容";
                StatusVisibility = Visibility.Visible;
                return;
            }

            NativeFeaturedPage page = await FeedService.Feed.FeaturedFeedAsync(Current?.Tag ?? string.Empty, _refreshIndex);
            if (generation != _generation)
            {
                return;   // 已经切到别的分类
            }

            foreach (NativeFeaturedItem item in page.Items)
            {
                _items.Add(new FeaturedRow(item));
                if (_items.Count >= MaxItems)
                {
                    _hasMore = false;
                    break;
                }
            }

            _hasMore &= page.HasMore;
            ApplyHero();

            if (page.StatusCode != 0 || (!reset && page.Items.Count == 0))
            {
                StatusText = page.Note.Length > 0 ? page.Note : "精选没取到";
                StatusVisibility = Visibility.Visible;
            }
            else if (_items.Count == 0)
            {
                StatusText = page.Note.Length > 0 ? page.Note : "这一类暂时没有内容";
                StatusVisibility = Visibility.Visible;
            }
            else if (!_hasMore)
            {
                StatusText = _items.Count >= MaxItems ? "先看到这里（" + MaxItems + " 条）" : "没有更多了";
                StatusVisibility = Visibility.Visible;
            }
            else
            {
                StatusText = string.Empty;
                StatusVisibility = Visibility.Collapsed;
            }

            ItemsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
            // 切分类时正常作废
        }
        catch (Exception ex)
        {
            if (generation == _generation)
            {
                StatusText = "精选没取到：" + ex.Message;
                StatusVisibility = Visibility.Visible;
            }
        }
        finally
        {
            if (generation == _generation)
            {
                _busy = false;
                BusyVisibility = Visibility.Collapsed;
            }
        }
    }

    private void ApplyHero()
    {
        for (int i = 0; i < _items.Count; i++)
        {
            _items[i].IsHero = _heroMode && i == 0;
        }
    }

    private void Set<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
