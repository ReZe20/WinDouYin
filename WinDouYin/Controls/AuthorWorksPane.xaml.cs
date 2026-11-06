using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinDouYin.Contracts;

namespace WinDouYin.Controls;

/// <summary>
/// 视频页右缘那块「作者作品」：点右侧竖排的作者头像展开，列的是这个作者自己的作品。
///
/// 数据走取数层现成的 <c>aweme/post</c>（<see cref="IDouyinFeed.UserPostsAsync"/>，与他人主页「作品」页签同一发），
/// 一页 18 条、滚到底续页；作者头像旁那行「粉丝 / 获赞」与作品总数来自 <see cref="IDouyinFeed.UserProfileOtherAsync"/>，
/// 取不到就整行不显示——列表不靠它，别让资料那一发的失败把作品也带走。
///
/// 这一列只负责"列出来"与"点了哪一条"：换条由宿主做（<see cref="WorkSelected"/>），
/// 回主页由宿主做（<see cref="ProfileRequested"/>），收起也是宿主收（<see cref="CloseRequested"/>）——
/// 宿主手里才有舞台与 Frame，这一枚不越权。
/// </summary>
public sealed partial class AuthorWorksPane : UserControl
{
    private const int PageSize = 18;

    /// <summary>离底还有这么远就开始续页（与评论面板一个手感：滚到底时下一页已经在路上）。</summary>
    private const double LoadMoreThreshold = 240;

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

        // 续页挂在自己这枚 ScrollViewer 上（上一版挂的是 ListView 模板里那枚，
        // 得等模板应用才找得到，还要防着"开栏那一拍模板还没建"）。
        Scroll.ViewChanged += OnListScroll;
    }

    /// <summary>点了一条作品：宿主拿它去舞台上换条。</summary>
    public event EventHandler<VideoCard>? WorkSelected;

    /// <summary>点了作者那一行：宿主用它的 Frame 开主页。</summary>
    public event EventHandler? ProfileRequested;

    /// <summary>点了右上角那枚收起。</summary>
    public event EventHandler? CloseRequested;

    /// <summary>这一栏当下是谁的：宿主靠它判「再点一次头像是不是要收起来」。</summary>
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
        _rows.Clear();

        // 换人回到顶上：上一本账滚到哪儿不该跟着带到下一位作者
        Scroll.ChangeView(null, 0, null, disableAnimation: true);

        AuthorNameText.Text = nickname.Length > 0 ? nickname : "作者";
        AuthorAvatar.ProfilePicture = Picture(avatar);
        AuthorStatsText.Visibility = Visibility.Collapsed;
        TotalText.Visibility = Visibility.Collapsed;
        ShowState("正在读作者作品…", busy: true);
        UpdateMoreRow();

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
        _rows.Clear();
        _loading = false;
        _hasMore = false;
        ShowState(null, busy: false);
        UpdateMoreRow();
    }

    /// <summary>舞台上换了条：把「播放中」那格挪过去（列表本身不动，滚到哪儿还是哪儿）。</summary>
    public void SetPlaying(string id)
    {
        _playingId = id;
        foreach (AuthorWorkRow row in _rows)
        {
            row.Playing = string.Equals(row.Id, id, StringComparison.Ordinal);
        }
    }

    private async Task LoadPageAsync(int gen, bool reset)
    {
        if (_loading)
        {
            return;
        }

        _loading = true;
        UpdateMoreRow();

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
                MoreText.Text = "续页没读回来：" + ex.Message;
            }
        }
        finally
        {
            if (gen == _gen)
            {
                _loading = false;
                UpdateMoreRow();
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
            WorkSelected?.Invoke(this, row.Card);
        }
    }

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

    /// <summary>底那一行：取着时是环 + 一句话，取完了是「没有更多了」，一页都没有时整行不露。</summary>
    private void UpdateMoreRow()
    {
        bool visible = _rows.Count > 0 && (_loading || !_hasMore);
        MoreRow.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
        {
            return;
        }

        MoreRing.IsActive = _loading;
        MoreRing.Visibility = _loading ? Visibility.Visible : Visibility.Collapsed;
        MoreText.Text = _loading ? "正在往下取…" : "没有更多了";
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
            return new BitmapImage(new Uri(url));
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

}
