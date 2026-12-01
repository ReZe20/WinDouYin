using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinDouYin.Contracts;

namespace WinDouYin.ViewModels;

/// <summary>通知分类：与官网下拉六档同序，Group 就是接口的 notice_group。</summary>
public sealed record NoticeCategory(string Name, int Group);

/// <summary>
/// 通知面板里的一行。文案口径照 2026-11-08 官网面板实录：
/// 昵称 13/500、动作 13、正文 13、时间 12、角标 10；赞族合并写「等12人赞了你的作品」，
/// 推荐族带空格「等 5 人推荐了你的图文」（官网两种写法就不一致，照抄）。
/// </summary>
public sealed partial class NoticeRow : INotifyPropertyChanged
{
    private int _followStatus;

    public NoticeRow(NoticeItem source)
    {
        Source = source;
        Name = source.User.Nickname.Length > 0 ? source.User.Nickname : "抖音用户";
        Avatar = MessageRow.ImageOf(source.User.AvatarUrl);
        Action = source.ActionText;
        Content = source.ContentText;
        Label = source.LabelText;
        Cover = MessageRow.ImageOf(source.CoverUrl);
        TimeText = FormatTime(source.CreateTimeSec);
        _followStatus = source.User.FollowStatus;
    }

    public NoticeItem Source { get; }

    public string Name { get; }

    public ImageSource? Avatar { get; }

    public string Action { get; }

    public Visibility ActionVisibility => Action.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string Content { get; }

    public Visibility ContentVisibility => Content.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string Label { get; }

    public Visibility LabelVisibility => Label.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? Cover { get; }

    public Visibility CoverVisibility => Source.CoverUrl.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string TimeText { get; }

    /// <summary>赞族的头像角标（作品赞/评论赞共用一枚心）。</summary>
    public Visibility LikeBadgeVisibility => Source.Type == 41 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>粉丝通知的「回关」：我还没关注他时才摆按钮；已关注换一行字。</summary>
    public Visibility FollowButtonVisibility =>
        Source.Type == 33 && _followStatus == 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility FollowedTextVisibility =>
        Source.Type == 33 && _followStatus != 0 ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>回关成功：按钮换成「互相关注」。</summary>
    public void MarkFollowed()
    {
        _followStatus = 1;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FollowButtonVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FollowedTextVisibility)));
    }

    /// <summary>官网只给「11-03」这种月-日；当天的给时分，跨年补年份。</summary>
    private static string FormatTime(long unixSeconds)
    {
        if (unixSeconds <= 0)
        {
            return string.Empty;
        }

        DateTimeOffset local = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime();
        DateTimeOffset now = DateTimeOffset.Now;
        if (local.Date == now.Date)
        {
            return local.ToString("HH:mm");
        }

        return local.Year == now.Year ? local.ToString("MM-dd") : local.ToString("yyyy-MM-dd");
    }
}

/// <summary>
/// 通知面板的账。分页状态只有一本（切分类就重取），未读数单独一条给头像菜单上的
/// 「通知」角标用，面板没开也要能取。
/// 首开/切分类先铺三页（点开就有内容），之后由列表滚到近底自动续页——不再摆「加载更多」按钮。
/// </summary>
public sealed partial class NoticesViewModel : INotifyPropertyChanged
{
    private const int PageSize = 10;
    private const int InitialPages = 3;
    private const int UnreadCap = 99;

    private long _nextMaxTime;
    private bool _hasMore;
    private bool _loading;
    private bool _initialLoading;
    private string _note = string.Empty;
    private int _unreadTotal;
    private NoticeCategory _current = Categories[0];

    public NoticesViewModel()
    {
        Rows.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(EmptyVisibility));
            OnPropertyChanged(nameof(ListVisibility));
            OnPropertyChanged(nameof(EndVisibility));
        };
    }

    public static IReadOnlyList<NoticeCategory> Categories { get; } =
    [
        new("全部消息", 960),
        new("粉丝", 401),
        new("@我的", 601),
        new("评论", 2),
        new("赞", 3),
        new("推荐", 961),
    ];

    public ObservableCollection<NoticeRow> Rows { get; } = [];

    public bool IsLoggedIn => Douyin.Feed.IsLoggedIn;

    /// <summary>面板打开前的默认口径：官网标题是「互动消息」，下拉里选中的是「全部消息」。</summary>
    public NoticeCategory CurrentCategory => _current;

    public string Note => _note;

    public Visibility NoteVisibility => _note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility EmptyVisibility =>
        IsLoggedIn && !_loading && Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ListVisibility => Rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility LoginVisibility => IsLoggedIn ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>只有首开/切分类那三页的加载才转圈；滚到底续页是静默的。</summary>
    public Visibility LoadingVisibility => _initialLoading ? Visibility.Visible : Visibility.Collapsed;

    public bool IsLoading => _initialLoading;

    /// <summary>列表还能不能续（滚动续页要先问它，省得滚到底空转）。</summary>
    public bool HasMore => _hasMore;

    /// <summary>到底了：列表有内容且没有下一页，给一行「暂时没有更多了」。</summary>
    public Visibility EndVisibility =>
        IsLoggedIn && !_loading && Rows.Count > 0 && !_hasMore ? Visibility.Visible : Visibility.Collapsed;

    public int UnreadTotal
    {
        get => _unreadTotal;
        private set
        {
            if (_unreadTotal == value)
            {
                return;
            }

            _unreadTotal = value;
            OnPropertyChanged(nameof(UnreadTotal));
            OnPropertyChanged(nameof(UnreadText));
        }
    }

    public string UnreadText => _unreadTotal > UnreadCap ? UnreadCap + "+" : _unreadTotal.ToString();

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>未读数（头像菜单「通知」后的数字）。失败静默——菜单不该因为一次取数失败弹提示。</summary>
    public async Task RefreshUnreadAsync()
    {
        if (!IsLoggedIn)
        {
            UnreadTotal = 0;
            return;
        }

        // 已登录时不先清零：头像菜单开时这一发会重取，先清零会让「通知（N）」闪一下没数。
        try
        {
            NoticeUnread unread = await Task.Run(() => Douyin.Feed.NoticeUnreadAsync(CancellationToken.None));
            UnreadTotal = unread.Total;
        }
        catch (Exception ex)
        {
            _note = "未读数没取到：" + ex.Message;
            OnPropertyChanged(nameof(Note));
            OnPropertyChanged(nameof(NoteVisibility));
        }
    }

    /// <summary>打开某分类（面板打开/切分类都走这里）：先铺三页。</summary>
    public async Task ShowCategoryAsync(NoticeCategory category)
    {
        _current = category;
        await ReloadAsync();
    }

    /// <summary>重拉当前分类：首页 + 连铺两页（首开先逐渐加载三次）。</summary>
    public async Task ReloadAsync()
    {
        if (!IsLoggedIn)
        {
            Rows.Clear();
            _hasMore = false;
            RefreshStates();
            return;
        }

        _loading = true;
        _initialLoading = true;
        _note = string.Empty;
        RefreshStates();
        try
        {
            NoticePage page = await Task.Run(() => Douyin.Feed.NoticeListAsync(_current.Group, 0, PageSize, CancellationToken.None));
            Rows.Clear();
            Append(page.Items);
            Apply(page);
            UnreadTotal = 0;   // 这一发已标已读
            _ = RefreshUnreadAsync();

            for (int i = 1; i < InitialPages && _hasMore; i++)
            {
                NoticePage more = await Task.Run(() => Douyin.Feed.NoticeListAsync(_current.Group, _nextMaxTime, PageSize, CancellationToken.None));
                Append(more.Items);
                Apply(more);
            }
        }
        catch (Exception ex)
        {
            _note = ex.GetType().Name + " · " + ex.Message;
        }
        finally
        {
            _loading = false;
            _initialLoading = false;
            RefreshStates();
        }
    }

    /// <summary>滚到近底：把上一页回包的 max_time 当 max_time 再取一页（游标口径见取数层）。</summary>
    public async Task LoadMoreAsync()
    {
        if (_loading || !_hasMore || !IsLoggedIn)
        {
            return;
        }

        _loading = true;
        RefreshStates();
        try
        {
            NoticePage page = await Task.Run(() => Douyin.Feed.NoticeListAsync(_current.Group, _nextMaxTime, PageSize, CancellationToken.None));
            Append(page.Items);
            Apply(page);
        }
        catch (Exception ex)
        {
            _note = ex.GetType().Name + " · " + ex.Message;
        }
        finally
        {
            _loading = false;
            RefreshStates();
        }
    }

    private void Append(IReadOnlyList<NoticeItem> items)
    {
        foreach (NoticeItem item in items)
        {
            Rows.Add(new NoticeRow(item));
        }
    }

    private void Apply(NoticePage page)
    {
        _nextMaxTime = page.NextMaxTime;
        _hasMore = page.HasMore;
        if (page.Note.Length > 0)
        {
            _note = page.Note;
        }
    }

    private void RefreshStates()
    {
        OnPropertyChanged(nameof(LoadingVisibility));
        OnPropertyChanged(nameof(IsLoading));
        OnPropertyChanged(nameof(EmptyVisibility));
        OnPropertyChanged(nameof(LoginVisibility));
        OnPropertyChanged(nameof(ListVisibility));
        OnPropertyChanged(nameof(EndVisibility));
        OnPropertyChanged(nameof(HasMore));
        OnPropertyChanged(nameof(Note));
        OnPropertyChanged(nameof(NoteVisibility));
    }

    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}