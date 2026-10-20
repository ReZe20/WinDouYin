using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinDouYin.Native;

namespace WinDouYin.ViewModels;

/// <summary>关注/粉丝列表里的一行。头像直接 BitmapImage 取（图床不带任何头）。</summary>
public sealed class RelationUserRow
{
    public RelationUserRow(NativeUser user)
    {
        Uid = user.Uid;
        SecUid = user.SecUid;
        Nickname = user.Nickname.Length > 0 ? user.Nickname : "抖音用户";
        Signature = user.Signature;
        Handle = user.Handle.Length > 0 ? "抖音号：" + user.Handle : string.Empty;
        Stats = $"粉丝 {WinDouYin.CountText.Format(user.FollowerCount)} · 作品 {WinDouYin.CountText.Format(user.AwemeCount)}";
        Badge = user.FollowStatus == 3 ? "互关" : user.FollowStatus == 0 ? "未回关" : string.Empty;
        Avatar = user.Avatar.Length > 0 ? new BitmapImage(new Uri(user.Avatar)) : null;
        Initials = Nickname[..1];
    }

    public string Uid { get; }

    public string SecUid { get; }

    public string Nickname { get; }

    public string Signature { get; }

    public string Handle { get; }

    public string Stats { get; }

    public string Badge { get; }

    public string Initials { get; }

    public ImageSource? Avatar { get; }

    public Visibility SignatureVisibility => Signature.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility HandleVisibility => Handle.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility BadgeVisibility => Badge.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>用户作品列表里的一格：封面 + 文案 + 点赞数。</summary>
public sealed class RelationPostRow
{
    public RelationPostRow(NativeCard card)
    {
        Id = card.Id;
        Desc = card.Desc.Length > 0 ? card.Desc : "无标题";
        Stats = "赞 " + WinDouYin.CountText.Format(card.Digg);
        Cover = card.Cover.Length > 0 ? new BitmapImage(new Uri(card.Cover)) : null;
    }

    public string Id { get; }

    public string Desc { get; }

    public string Stats { get; }

    public ImageSource? Cover { get; }
}

/// <summary>
/// 「关注」页的数据：关注/粉丝两档各留一份缓存，续页用 max_time；
/// 选中某个用户后按 sec_uid 拉他的资料（就是行本身）与作品列表。
/// </summary>
public sealed partial class FollowingViewModel : INotifyPropertyChanged
{
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private readonly SemaphoreSlim _postLock = new(1, 1);
    private int _gen;
    private int _postGen;
    private bool _isFollowing = true;
    private bool _loadedFollowing;
    private bool _loadedFollowers;
    private string _loadedUid = string.Empty;
    private bool _isLoading;
    private bool _hasMore;
    private long _nextMaxTime;
    private int _total;
    private string _status = string.Empty;
    private RelationUserRow? _selectedUser;
    private string _postStatus = string.Empty;
    private bool _postHasMore;
    private long _postCursor;
    private bool _postLoading;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<RelationUserRow> Users { get; } = [];

    public ObservableCollection<RelationPostRow> Posts { get; } = [];

    public bool IsFollowing => _isFollowing;

    public bool IsLoading => _isLoading;

    public RelationUserRow? SelectedUser => _selectedUser;

    public string SelectedNickname => _selectedUser?.Nickname ?? string.Empty;

    public string SelectedInitials => _selectedUser?.Initials ?? string.Empty;

    public ImageSource? SelectedAvatar => _selectedUser?.Avatar;

    public string SelectedHandle => _selectedUser?.Handle ?? string.Empty;

    public string SelectedStats => _selectedUser?.Stats ?? string.Empty;

    public string SelectedSignature => _selectedUser?.Signature ?? string.Empty;

    public string SelectedBadge => _selectedUser?.Badge ?? string.Empty;

    public Visibility SelectedBadgeVisibility => _selectedUser?.BadgeVisibility ?? Visibility.Collapsed;

    public Visibility SelectedSignatureVisibility => _selectedUser?.SignatureVisibility ?? Visibility.Collapsed;

    public Visibility SelectedHandleVisibility => _selectedUser?.HandleVisibility ?? Visibility.Collapsed;

    public string Status => _status;

    public string PostStatus => _postStatus;

    public string TotalText => _total > 0 ? WinDouYin.CountText.Format(_total) + " 人" : string.Empty;

    public Visibility LoadingVisibility => _isLoading ? Visibility.Visible : Visibility.Collapsed;

    public Visibility LoadMoreVisibility => !_isLoading && _hasMore ? Visibility.Visible : Visibility.Collapsed;

    public Visibility StatusVisibility => _status.Length > 0 && !_isLoading ? Visibility.Visible : Visibility.Collapsed;

    public Visibility DetailVisibility => _selectedUser is null ? Visibility.Collapsed : Visibility.Visible;

    public Visibility DetailEmptyVisibility => _selectedUser is null ? Visibility.Visible : Visibility.Collapsed;

    public Visibility PostStatusVisibility => _postStatus.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility MorePostsVisibility => !_postLoading && _postHasMore ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>清掉右侧详情（换账号/重读名单时，上一位用户的作品不能留着）。</summary>
    private void ClearSelection()
    {
        _selectedUser = null;
        _postGen++;
        Posts.Clear();
        _postHasMore = false;
        _postCursor = 0;
        _postStatus = string.Empty;
        Notify(nameof(SelectedUser));
        NotifyDetailState();
    }

    /// <summary>切关注/粉丝。已读过的档直接吃缓存，<paramref name="force"/> 才重读。</summary>
    public async Task LoadAsync(bool following, bool force = false)
    {
        _isFollowing = following;
        Notify(nameof(IsFollowing));

        if (!FeedService.Feed.IsLoggedIn)
        {
            Users.Clear();
            _total = 0;
            _hasMore = false;
            _status = "登录后可以查看关注和粉丝";
            _loadedFollowing = false;
            _loadedFollowers = false;
            ClearSelection();
            NotifyState();
            return;
        }

        string uid = FeedService.Feed.MyUid;
        if (!force && _loadedUid == uid && (following ? _loadedFollowing : _loadedFollowers))
        {
            return;
        }

        await _loadLock.WaitAsync();
        try
        {
            int gen = ++_gen;
            _isLoading = true;
            _status = string.Empty;
            ClearSelection();
            NotifyState();

            NativeUserPage page = following
                ? await FeedService.Feed.FollowingAsync(0, 20, CancellationToken.None)
                : await FeedService.Feed.FollowersAsync(0, 20, CancellationToken.None);
            if (gen != _gen)
            {
                return;
            }

            Users.Clear();
            foreach (NativeUser user in page.Items)
            {
                Users.Add(new RelationUserRow(user));
            }

            _nextMaxTime = page.NextMaxTime;
            _hasMore = page.HasMore;
            _total = page.Total;
            _status = page.Items.Count == 0 ? "这里还没有人" : string.Empty;
            _loadedUid = uid;
            if (following)
            {
                _loadedFollowing = true;
            }
            else
            {
                _loadedFollowers = true;
            }

            Notify(nameof(TotalText));
            NotifyState();
        }
        catch (Exception ex)
        {
            _status = "读取失败：" + ex.Message;
            NotifyState();
        }
        finally
        {
            _isLoading = false;
            NotifyState();
            _loadLock.Release();
        }
    }

    public async Task LoadMoreAsync()
    {
        if (_isLoading || !_hasMore)
        {
            return;
        }

        await _loadLock.WaitAsync();
        try
        {
            int gen = _gen;
            _isLoading = true;
            NotifyState();

            NativeUserPage page = _isFollowing
                ? await FeedService.Feed.FollowingAsync(_nextMaxTime, 20, CancellationToken.None)
                : await FeedService.Feed.FollowersAsync(_nextMaxTime, 20, CancellationToken.None);
            if (gen != _gen)
            {
                return;
            }

            HashSet<string> seen = [.. Users.Select(static u => u.Uid)];
            foreach (NativeUser user in page.Items)
            {
                if (seen.Add(user.Uid))
                {
                    Users.Add(new RelationUserRow(user));
                }
            }

            _nextMaxTime = page.NextMaxTime;
            _hasMore = page.HasMore;
            _total = page.Total;
            Notify(nameof(TotalText));
            NotifyState();
        }
        catch (Exception ex)
        {
            _status = "读取失败：" + ex.Message;
            NotifyState();
        }
        finally
        {
            _isLoading = false;
            NotifyState();
            _loadLock.Release();
        }
    }

    /// <summary>选中一个用户：清掉上一位的作品，按 sec_uid 读第一页。</summary>
    public async Task SelectUserAsync(RelationUserRow user)
    {
        _selectedUser = user;
        _postGen++;
        Posts.Clear();
        _postHasMore = false;
        _postCursor = 0;
        _postStatus = "正在读取作品…";
        Notify(nameof(SelectedUser));
        NotifyDetailState();

        await LoadPostsAsync(user.SecUid, 0, _postGen);
    }

    public async Task LoadMorePostsAsync()
    {
        if (_selectedUser is null || _postLoading || !_postHasMore)
        {
            return;
        }

        await LoadPostsAsync(_selectedUser.SecUid, _postCursor, _postGen);
    }

    private async Task LoadPostsAsync(string secUid, long cursor, int gen)
    {
        await _postLock.WaitAsync();
        try
        {
            _postLoading = true;
            NotifyDetailState();

            NativeUserPostPage page = await FeedService.Feed.UserPostsAsync(secUid, cursor, 18, CancellationToken.None);
            if (gen != _postGen)
            {
                return;
            }

            if (cursor == 0)
            {
                Posts.Clear();
            }

            HashSet<string> seen = [.. Posts.Select(static p => p.Id)];
            foreach (NativeCard card in page.Items)
            {
                if (seen.Add(card.Id))
                {
                    Posts.Add(new RelationPostRow(card));
                }
            }

            _postCursor = page.MaxCursor;
            _postHasMore = page.HasMore;
            _postStatus = Posts.Count == 0 ? "还没有作品" : string.Empty;
        }
        catch (Exception ex)
        {
            if (gen == _postGen)
            {
                _postStatus = "作品读取失败：" + ex.Message;
            }
        }
        finally
        {
            _postLoading = false;
            if (gen == _postGen)
            {
                NotifyDetailState();
            }

            _postLock.Release();
        }
    }

    private void NotifyState()
    {
        Notify(nameof(IsLoading));
        Notify(nameof(Status));
        Notify(nameof(TotalText));
        Notify(nameof(LoadingVisibility));
        Notify(nameof(LoadMoreVisibility));
        Notify(nameof(StatusVisibility));
    }

    private void NotifyDetailState()
    {
        Notify(nameof(PostStatus));
        Notify(nameof(DetailVisibility));
        Notify(nameof(DetailEmptyVisibility));
        Notify(nameof(PostStatusVisibility));
        Notify(nameof(MorePostsVisibility));
        Notify(nameof(SelectedNickname));
        Notify(nameof(SelectedInitials));
        Notify(nameof(SelectedAvatar));
        Notify(nameof(SelectedHandle));
        Notify(nameof(SelectedStats));
        Notify(nameof(SelectedSignature));
        Notify(nameof(SelectedBadge));
        Notify(nameof(SelectedBadgeVisibility));
        Notify(nameof(SelectedSignatureVisibility));
        Notify(nameof(SelectedHandleVisibility));
    }

    private void Notify(params string[] names)
    {
        foreach (string name in names)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
