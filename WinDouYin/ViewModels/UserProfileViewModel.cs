using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinDouYin.Native;

namespace WinDouYin.ViewModels;

/// <summary>
/// 主页一级页签，照官方那三枚：<c>作品 / 推荐 / 喜欢</c>。
/// 2026-10-20 内置浏览器实测：他人视角点「推荐」与「喜欢」官方**连请求都不发**，
/// 页面直接写「推荐内容不可见」「喜欢内容不可见 · 该用户已将喜欢设为私密」，
/// 判据在资料回包里（<c>profile_tab_info.profile_tab_list</c> 空、<c>show_favorite_list=false</c>）。
/// </summary>
public enum UserProfileTab
{
    Works,
    Recommend,
    Likes,
}

/// <summary>「作品」下的二级页签：<c>作品 / 合集 / 短剧</c>（后两枚按资料的 is_mix_user / is_series_user 决定摆不摆）。</summary>
public enum UserProfileSection
{
    Posts,
    Mix,
    Series,
}

/// <summary>
/// 主页作品卡的一行。规格取官方主页实测：封面 <c>3:4</c>（实录 311×413），
/// 卡上那个数是**点赞**不是播放（实测卡面「203.9万」对回包 <c>statistics.digg_count=2038849</c>），
/// 前三条带「置顶」（回包 <c>is_top=1</c>，已落成 <see cref="NativeCard.Pinned"/>）。
/// </summary>
public sealed class UserProfilePostRow
{
    /// <summary>卡宽按 240 画，2 倍封顶解码，别把整张竖封面解进内存。</summary>
    private const int CoverDecodeWidth = 480;

    public UserProfilePostRow(NativeCard card)
    {
        Card = card;
        Id = card.Id;
        Desc = card.Desc.Length > 0 ? card.Desc : "无标题";
        LikeText = CountText.FormatCn(card.Digg);
        PinnedVisibility = card.Pinned ? Visibility.Visible : Visibility.Collapsed;
        bool pic = string.Equals(card.Kind, "pic", StringComparison.Ordinal);
        ImageBadgeVisibility = pic ? Visibility.Visible : Visibility.Collapsed;
        Cover = card.Cover.Length > 0 ? Decode(card.Cover) : null;
    }

    /// <summary>点卡进视频页要的原条目。</summary>
    public NativeCard Card { get; }

    public string Id { get; }

    public string Desc { get; }

    public string LikeText { get; }

    public Visibility PinnedVisibility { get; }

    public Visibility ImageBadgeVisibility { get; }

    public ImageSource? Cover { get; }

    private static BitmapImage Decode(string url)
    {
        var bitmap = new BitmapImage { DecodePixelWidth = CoverDecodeWidth };
        bitmap.UriSource = new Uri(url);
        return bitmap;
    }
}

/// <summary>
/// 合集 / 短剧卡的一行：竖封面 + 名称 + 「更 N 集」+ 热度。
/// 字段口径见 <see cref="NativeMixItem"/>（实测 statis.updated_to_episode / play_vv）。
/// </summary>
public sealed class UserProfileMixRow
{
    private const int CoverDecodeWidth = 480;

    public UserProfileMixRow(NativeMixItem mix)
    {
        IsMix = true;
        Id = mix.Id;
        Name = mix.Name.Length > 0 ? mix.Name : "合集";
        Desc = mix.Desc;
        EpisodeText = mix.UpdatedToEpisode > 0 ? $"更{mix.UpdatedToEpisode}集" : string.Empty;
        HotText = CountText.FormatCn(mix.PlayCount);
        Cover = mix.Cover.Length > 0 ? Decode(mix.Cover) : null;
    }

    public UserProfileMixRow(NativeSeriesItem series)
    {
        Id = series.Id;
        Name = series.Name.Length > 0 ? series.Name : "短剧";
        Desc = series.Desc;
        EpisodeText = series.EpisodeCount > 0 ? $"共{series.EpisodeCount}集" : string.Empty;
        HotText = string.Empty;
        Cover = series.Cover.Length > 0 ? Decode(series.Cover) : null;
    }

    /// <summary>true=合集（内容端点已验，可点开）；false=短剧（内容端点未验，点了只给说明）。</summary>
    public bool IsMix { get; }

    public string Id { get; }

    public string Name { get; }

    public string Desc { get; }

    public string EpisodeText { get; }

    public Visibility EpisodeVisibility => EpisodeText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string HotText { get; }

    public Visibility HotVisibility => HotText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? Cover { get; }

    private static BitmapImage Decode(string url)
    {
        var bitmap = new BitmapImage { DecodePixelWidth = CoverDecodeWidth };
        bitmap.UriSource = new Uri(url);
        return bitmap;
    }
}

/// <summary>
/// 用户主页的数据面：一份资料 + 「作品」下的作品/合集/短剧三档 + 「喜欢」，各自分页。
/// 一级切页签换的是账面与取数目标，二级切档同理；「推荐」按官方口径只给不可见文案（实测它不发请求）。
/// 签名与解析都是同步 CPU 活，整发扔线程池，回 UI 才往 ObservableCollection 里加（照 SearchViewModel 那套）。
/// </summary>
public sealed partial class UserProfileViewModel : INotifyPropertyChanged
{
    /// <summary>官方页面实录 count=18（作品与合集都是 18）。</summary>
    private const int PageSize = 18;

    /// <summary>
    /// 每档最多留这么多行。虚拟化只省可视元素、不省行对象里的位图，滚几百条之后内存线性涨；
    /// 到顶就停止续页并在状态行说明——这是有意的上限，不是取不到。
    /// </summary>
    private const int MaxRows = 500;

    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private readonly FeedState _works = new();
    private readonly FeedState _likes = new();
    private readonly FeedState _mix = new();
    private readonly FeedState _series = new();
    private string _secUid = string.Empty;
    private NativeUserProfile? _profile;
    private UserProfileTab _tab = UserProfileTab.Works;
    private UserProfileSection _section = UserProfileSection.Posts;
    private IReadOnlyList<string> _months = [];
    private bool _loading;
    private string _status = string.Empty;
    private int _gen;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// 作品 / 喜欢 / 合集 / 短剧各一份账（集合 + 游标 + 去重 + 是否已取过第一页）。
    /// 切页签只换账面、不重取：已加载的档切回来直接还原，行对象与位图都复用。
    /// </summary>
    private sealed class FeedState
    {
        public HashSet<string> Ids { get; } = new(StringComparer.Ordinal);

        public ObservableCollection<UserProfilePostRow> Posts { get; } = [];

        public ObservableCollection<UserProfileMixRow> Mixes { get; } = [];

        public long Cursor { get; set; }

        public bool HasMore { get; set; } = true;

        public bool Loaded { get; set; }
    }

    private FeedState CurrentState => _tab switch
    {
        UserProfileTab.Likes => _likes,
        UserProfileTab.Works when _section == UserProfileSection.Series => _series,
        UserProfileTab.Works when _section == UserProfileSection.Mix => _mix,
        _ => _works,
    };

    /// <summary>当前档的作品列（作品与喜欢共用同一张卡模板）。</summary>
    public ObservableCollection<UserProfilePostRow> Posts => CurrentState.Posts;

    /// <summary>当前档的合集/短剧列。</summary>
    public ObservableCollection<UserProfileMixRow> Mixes => CurrentState.Mixes;

    public string SecUid => _secUid;

    /// <summary>「分享主页」用的地址：浏览器实测这条 URL 直接能开，短链那条只对作品有效。</summary>
    public string ShareUrl => _secUid.Length > 0 ? "https://www.douyin.com/user/" + _secUid : string.Empty;

    // ===== 头部：全部由资料派生，没取到之前是占位文案 + 藏起来 =====

    public string Nickname => _profile?.Nickname ?? "正在读取主页…";

    public string VerifyLabel => _profile?.VerifyLabel ?? string.Empty;

    public Visibility VerifyVisibility => _profile?.VerifyLabel.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string FollowCountText => CountText.FormatCn(_profile?.FollowingCount ?? 0);

    public string FollowerCountText => CountText.FormatCn(_profile?.FollowerCount ?? 0);

    public string FavoritedCountText => CountText.FormatCn(_profile?.TotalFavorited ?? 0);

    /// <summary>三数这一行取到资料才摆（没取到时不该出现一排 0）。</summary>
    public Visibility StatsVisibility => _profile is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// 自己的主页才把「关注 / 粉丝」做成入口：2026-10-20 实测**他人主页点那两个数不发请求、也没有弹层**，
    /// 所以他人页保持纯文本（照官方），自己的页给可点入口。
    /// </summary>
    public Visibility StatsEntryVisibility => IsSelf ? Visibility.Visible : Visibility.Collapsed;

    public Visibility StatsTextVisibility => IsSelf ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>「抖音号：superslow」——回包 <c>unique_id</c>，没有就退回 <c>short_id</c>，两个都空就整行不摆。</summary>
    public string HandleLine => _profile is null || _profile.Handle.Length == 0
        ? string.Empty
        : "抖音号：" + _profile.Handle;

    public Visibility HandleVisibility => HandleLine.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>回包 <c>ip_location</c> 实测**自带「IP属地：」前缀**，这里照抄，别再拼一遍。</summary>
    public string IpLine => _profile?.IpLocation ?? string.Empty;

    public Visibility IpVisibility => IpLine.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>「30岁 · 浙江·杭州」——年龄是 <c>user_age</c> 纯数字，「岁」和分隔点都是这儿补的。</summary>
    public string RegionLine
    {
        get
        {
            if (_profile is null)
            {
                return string.Empty;
            }

            string age = _profile.Age.Length > 0 ? _profile.Age + "岁" : string.Empty;
            string area = _profile.Area;
            return age.Length > 0 && area.Length > 0 ? age + " · " + area : age + area;
        }
    }

    public Visibility RegionVisibility => RegionLine.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string SignatureText => _profile?.Signature ?? string.Empty;

    public Visibility SignatureVisibility => SignatureText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    private bool _signatureExpanded;

    /// <summary>简介够长才给「更多」；官方折叠成 3 行，点开就不限行。</summary>
    public Visibility SignatureToggleVisibility => SignatureText.Length > 60 || _signatureExpanded
        ? Visibility.Visible
        : Visibility.Collapsed;

    public string SignatureToggleLabel => _signatureExpanded ? "收起" : "更多";

    /// <summary>头部简介的 <c>MaxLines</c>（0 = 不限，WinUI 的默认值就是它）。</summary>
    public int SignatureMaxLines => _signatureExpanded ? 0 : 3;

    public void ToggleSignature()
    {
        _signatureExpanded = !_signatureExpanded;
        Notify(nameof(SignatureToggleVisibility));
        Notify(nameof(SignatureToggleLabel));
        Notify(nameof(SignatureMaxLines));
    }

    public ImageSource? AvatarImage => _profile is null || _profile.Avatar.Length == 0
        ? null
        : Decode(_profile.Avatar, 224);

    public ImageSource? CoverImage => _profile is null || _profile.Cover.Length == 0
        ? null
        : Decode(_profile.Cover, 1280);

    public Visibility CoverVisibility => CoverImage is null ? Visibility.Collapsed : Visibility.Visible;

    public string Initials => Nickname.Length > 0 ? Nickname[..1] : "?";

    // ===== 关注（写链 2026-10-20 实测：POST commit/follow/user，form type=1|0&user_id=<数字 uid>）=====

    public bool IsFollowing => _profile is { FollowStatus: > 0 };

    /// <summary>
    /// 是不是自己的主页：是的话不摆关注按钮（关注自己必然失败）。
    /// 身份取自 <c>FeedService.Feed.MySecUid</c>——本次会话取过 self 资料才有值；没有就按他人主页处理。
    /// </summary>
    public bool IsSelf => _profile is not null
        && FeedService.Feed.MySecUid.Length > 0
        && string.Equals(_profile.SecUid, FeedService.Feed.MySecUid, StringComparison.Ordinal);

    /// <summary>未关注时的强调色按钮；资料没取到、是自己的主页、或已关注时收起来。</summary>
    public Visibility FollowButtonVisibility => _profile is null || IsSelf || IsFollowing
        ? Visibility.Collapsed
        : Visibility.Visible;

    /// <summary>已关注时的次要按钮（官方点它直接取关，没有二次确认）。自己的主页不摆。</summary>
    public Visibility FollowingButtonVisibility => !IsSelf && IsFollowing ? Visibility.Visible : Visibility.Collapsed;

    public bool FollowBusy { get; private set; }

    /// <summary>
    /// 关注 / 取关。回执绿只说明这一发被接受，账号上的真实状态**读回 follow_status 为准**
    /// （commit 族"滞后一拍"的既有结论），所以成功后重取一次资料再刷新按钮。
    /// </summary>
    public async Task ToggleFollowAsync()
    {
        if (FollowBusy || _profile is null || _profile.Uid.Length == 0)
        {
            return;
        }

        if (FeedService.Feed.LoginVerified != true)
        {
            _status = "先登录再关注";
            Notify(nameof(StatusText));
            return;
        }

        FollowBusy = true;
        bool follow = !IsFollowing;
        bool ok;
        string note;
        try
        {
            (ok, note) = await Task.Run(() => FeedService.Feed.FollowUserAsync(
                _profile.Uid, _secUid, follow, CancellationToken.None));
        }
        catch (Exception ex)
        {
            ok = false;
            note = "关注没发出去：" + ex.Message;
        }

        FollowBusy = false;
        if (!ok)
        {
            _status = note;
            Notify(nameof(StatusText));
            return;
        }

        await RefreshProfileAsync();
    }

    /// <summary>只重取资料并刷新头部账面（关注/取关后核对 follow_status 用，不碰作品列表）。</summary>
    private async Task RefreshProfileAsync()
    {
        try
        {
            _profile = await Task.Run(() => FeedService.Feed.UserProfileOtherAsync(_secUid, CancellationToken.None));
            _status = string.Empty;
        }
        catch (Exception ex)
        {
            _status = "资料刷新失败：" + ex.Message;
        }

        NotifyEverything();
    }

    // ===== 页签账面 =====

    public UserProfileTab Tab => _tab;

    public UserProfileSection Section => _section;

    public string WorksHeaderLabel => "作品";

    /// <summary>页签文字：官方是「作品 540」，计数取资料回包的 <c>aweme_count</c>。</summary>
    public string WorksHeaderLine => _profile is null ? "作品" : "作品 " + _profile.AwemeCount;

    /// <summary>资料说正在直播时，昵称后面挂一枚「直播中」（项目没有直播播放，所以只做标识不做跳转）。</summary>
    public Visibility IsLivingVisibility => _profile is { IsLiving: true } ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>页签上那颗计数（实测「作品 540」）。</summary>
    public string WorksCountText => _profile is null ? string.Empty : _profile.AwemeCount.ToString();

    public Visibility WorksCountVisibility => _profile is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// 二级「合集」照官方照摆，不看 is_mix_user：2026-10-20 拿到实测反例——@影视飓风 的
    /// is_series_user=false / series_count=0，官方「短剧」页签**照样摆着**，点进去只是空态
    /// 「暂无内容 · 该账号还未发布过短剧哦～」。既然短剧都照摆，合集没理由按开关藏。
    /// </summary>
    public Visibility MixSectionVisibility => Visibility.Visible;

    /// <summary>二级「短剧」：同上，照摆；有没有内容由空态文本说。</summary>
    public Visibility SeriesSectionVisibility => Visibility.Visible;

    public bool IsWorksTab => _tab == UserProfileTab.Works;

    public bool IsRecommendTab => _tab == UserProfileTab.Recommend;

    public bool IsLikesTab => _tab == UserProfileTab.Likes;

    public Visibility ListAreaVisibility => IsWorksTab || IsLikesTab ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>「推荐」档的文案照官方原句（实测他人主页就是这句，且不发请求）。</summary>
    public string RecommendNotice => "推荐内容不可见";

    public Visibility RecommendNoticeVisibility => IsRecommendTab ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>「喜欢」档：资料没公开就照官方给两句提示；公开了才去取（实测多半回 200·0B，那时就是真没喜欢）。</summary>
    public string LikesNotice => _profile?.ShowFavoriteList == true
        ? string.Empty
        : "喜欢内容不可见\n该用户已将喜欢设为私密";

    public Visibility LikesNoticeVisibility => IsLikesTab && _profile?.ShowFavoriteList != true
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility CardsVisibility => ShowsCards ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>当前档该不该摆卡列表（喜欢档在没公开时不摆，列表是空的）。</summary>
    private bool ShowsCards => (_tab == UserProfileTab.Works)
        || (_tab == UserProfileTab.Likes && _profile?.ShowFavoriteList == true);

    public Visibility PostsViewVisibility => _tab == UserProfileTab.Likes || _section == UserProfileSection.Posts
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility MixViewVisibility => IsWorksTab && _section != UserProfileSection.Posts
        ? Visibility.Visible
        : Visibility.Collapsed;

    public bool HasMore => NeedsFetch && CurrentState.HasMore;

    public bool IsLoading => _loading;

    public Visibility LoadingVisibility => _loading ? Visibility.Visible : Visibility.Collapsed;

    public string StatusText => _status;

    /// <summary>作品回包自带的月份表（<c>time_list</c>，实测 "2026·10" 这样）。主页「日期筛选」的数据源，动作还没接。</summary>
    public IReadOnlyList<string> Months => _months;

    /// <summary>进页面：先把资料取回来（头部与页签都等它），同发顺带取作品第一页。</summary>
    public Task LoadAsync(string secUid)
    {
        _secUid = secUid.Trim();
        _gen++;
        _profile = null;
        _tab = UserProfileTab.Works;
        _section = UserProfileSection.Posts;
        _months = [];
        foreach (FeedState state in new[] { _works, _likes, _mix, _series })
        {
            state.Ids.Clear();
            state.Posts.Clear();
            state.Mixes.Clear();
            state.Cursor = 0;
            state.HasMore = true;
            state.Loaded = false;
        }

        _status = string.Empty;
        NotifyEverything();
        return LoadProfileAsync(_gen);
    }

    /// <summary>换一级页签：推荐那档不取数（官方也不发请求）；作品与喜欢各自有账，切回已加载的档不重取。</summary>
    public Task SelectTabAsync(UserProfileTab tab)
    {
        if (tab == _tab)
        {
            return Task.CompletedTask;
        }

        _tab = tab;
        _gen++;
        _status = string.Empty;
        NotifyEverything();
        return NeedsFetch && !CurrentState.Loaded ? LoadNextPageAsync(_gen) : Task.CompletedTask;
    }

    /// <summary>换二级页签（作品 / 合集 / 短剧）：每档各有一份账，切回已加载的档不重取。</summary>
    public Task SelectSectionAsync(UserProfileSection section)
    {
        if (section == _section || _tab != UserProfileTab.Works)
        {
            return Task.CompletedTask;
        }

        _section = section;
        _gen++;
        _status = string.Empty;
        NotifyEverything();
        return !CurrentState.Loaded ? LoadNextPageAsync(_gen) : Task.CompletedTask;
    }

    /// <summary>滚到底续页：按当前档的游标往前。</summary>
    public Task LoadMoreAsync() => NeedsFetch && HasMore && !_loading ? LoadNextPageAsync(_gen) : Task.CompletedTask;

    /// <summary>当前档要不要真去取数（推荐档永远不取，喜欢档只在公开时取）。</summary>
    private bool NeedsFetch => _tab switch
    {
        UserProfileTab.Recommend => false,
        UserProfileTab.Likes => _profile?.ShowFavoriteList == true,
        _ => true,
    };

    private async Task LoadProfileAsync(int gen)
    {
        NativeUserProfile? profile = null;
        string error = string.Empty;
        try
        {
            profile = await Task.Run(() => FeedService.Feed.UserProfileOtherAsync(_secUid, CancellationToken.None));
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        if (gen != _gen)
        {
            return;
        }

        if (profile is not null && profile.SecUid.Length > 0 && !string.Equals(profile.SecUid, _secUid, StringComparison.Ordinal))
        {
            // 回包给的 sec_uid 与请求的不是同一个人（跳转/失效会话都可能出现）：认回包，免得头部与列表对不上
            _secUid = profile.SecUid;
        }

        _profile = profile;
        if (error.Length > 0)
        {
            _status = "主页资料没读回来：" + error;
        }

        NotifyEverything();
        await LoadNextPageAsync(gen);
    }

    private async Task LoadNextPageAsync(int gen)
    {
        await _loadLock.WaitAsync();
        try
        {
            if (gen != _gen || !NeedsFetch)
            {
                return;
            }

            _loading = true;
            Notify(nameof(IsLoading));
            Notify(nameof(LoadingVisibility));
            Notify(nameof(StatusText));

            FeedState state = CurrentState;
            bool mixMode = _tab == UserProfileTab.Works && _section != UserProfileSection.Posts;
            IReadOnlyList<NativeCard> cards = [];
            IReadOnlyList<NativeMixItem> mixes = [];
            IReadOnlyList<NativeSeriesItem> series = [];
            long nextCursor = 0;
            bool nextHasMore = false;
            IReadOnlyList<string> months = [];
            string error = string.Empty;
            try
            {
                if (mixMode)
                {
                    NativeUserMixPage page = await Task.Run(() => FeedService.Feed.UserMixPageAsync(
                        _section == UserProfileSection.Series ? "series" : "mix", _secUid, state.Cursor, PageSize, CancellationToken.None));
                    mixes = page.Mixes;
                    series = page.Series;
                    nextCursor = page.Cursor;
                    nextHasMore = page.HasMore;
                }
                else if (_tab == UserProfileTab.Likes)
                {
                    NativeUserPostPage page = await Task.Run(() => FeedService.Feed.UserFavoritesAsync(
                        _secUid, state.Cursor, PageSize, CancellationToken.None));
                    cards = page.Items;
                    nextCursor = page.MaxCursor;
                    nextHasMore = page.HasMore;
                }
                else
                {
                    NativeUserPostPage page = await Task.Run(() => FeedService.Feed.UserPostsAsync(
                        _secUid, state.Cursor, PageSize, CancellationToken.None));
                    cards = page.Items;
                    months = [.. page.Months ?? []];
                    nextCursor = page.MaxCursor;
                    nextHasMore = page.HasMore;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            if (gen != _gen)
            {
                return;   // 期间又切了页签/档：这一发作废（loading 由 finally 放掉）
            }

            if (error.Length > 0)
            {
                state.HasMore = false;
                _status = "内容没读回来：" + error;
                NotifyEverything();
                return;
            }

            if (mixMode)
            {
                foreach (NativeMixItem mix in mixes)
                {
                    if (state.Mixes.Count >= MaxRows)
                    {
                        break;
                    }

                    if (mix.Id.Length == 0 || !state.Ids.Add(mix.Id))
                    {
                        continue;
                    }

                    state.Mixes.Add(new UserProfileMixRow(mix));
                }

                foreach (NativeSeriesItem one in series)
                {
                    if (state.Mixes.Count >= MaxRows)
                    {
                        break;
                    }

                    if (one.Id.Length == 0 || !state.Ids.Add(one.Id))
                    {
                        continue;
                    }

                    state.Mixes.Add(new UserProfileMixRow(one));
                }

                state.Cursor = nextCursor;
                state.HasMore = nextHasMore && (mixes.Count > 0 || series.Count > 0) && state.Mixes.Count < MaxRows;
            }
            else
            {
                foreach (NativeCard card in cards)
                {
                    if (state.Posts.Count >= MaxRows)
                    {
                        break;
                    }

                    if (card.Id.Length == 0 || !state.Ids.Add(card.Id))
                    {
                        continue;
                    }

                    state.Posts.Add(new UserProfilePostRow(card));
                }

                state.Cursor = nextCursor;
                state.HasMore = nextHasMore && cards.Count > 0 && state.Posts.Count < MaxRows;
                if (months.Count > 0)
                {
                    _months = months;
                }
            }

            state.Loaded = true;
            bool capped = (mixMode ? state.Mixes.Count : state.Posts.Count) >= MaxRows;
            if (state.Posts.Count == 0 && state.Mixes.Count == 0 && NeedsFetch)
            {
                // 空态文案照官方原句（实测影视飓风的短剧页就是「暂无内容 / 该账号还未发布过短剧哦～」）
                _status = mixMode
                    ? _section == UserProfileSection.Series
                        ? "暂无内容\n该账号还未发布过短剧哦～"
                        : "暂无内容\n该账号还未发布过合集哦～"
                    : _tab == UserProfileTab.Likes
                        ? "没有公开的喜欢"
                        : "暂无内容\n该账号还未发布过作品哦～";
            }
            else
            {
                _status = capped ? "只显示最近 " + MaxRows + " 条（再多会一直往内存里堆）" : string.Empty;
            }

            NotifyEverything();
        }
        finally
        {
            // 发次作废（切了页签/档）时也要把 loading 放掉：否则旧请求一作废，
            // _loading 永远停在 true，新档的续页就再也发不出去。
            _loading = false;
            Notify(nameof(IsLoading));
            Notify(nameof(LoadingVisibility));
            _loadLock.Release();
        }
    }

    private static BitmapImage Decode(string url, int decodeWidth)
    {
        var bitmap = new BitmapImage { DecodePixelWidth = decodeWidth };
        bitmap.UriSource = new Uri(url);
        return bitmap;
    }

    /// <summary>主页的账面都从一份资料与几个游标派生，翻一处就整串通知——比一个个点名少漏。</summary>
    private void NotifyEverything()
    {
        foreach (string name in Names)
        {
            Notify(name);
        }
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>要通知的属性名一次算好，免得每回翻页都去反射一遍。</summary>
    private static readonly string[] Names =
    [
        nameof(Nickname), nameof(VerifyLabel), nameof(VerifyVisibility),
        nameof(FollowCountText), nameof(FollowerCountText), nameof(FavoritedCountText),
        nameof(StatsVisibility),
        nameof(StatsEntryVisibility), nameof(StatsTextVisibility),
        nameof(HandleLine), nameof(HandleVisibility), nameof(IpLine), nameof(IpVisibility),
        nameof(RegionLine), nameof(RegionVisibility), nameof(SignatureText), nameof(SignatureVisibility),
        nameof(SignatureToggleVisibility), nameof(SignatureToggleLabel), nameof(SignatureMaxLines),
        nameof(WorksHeaderLine), nameof(IsLivingVisibility),
        nameof(AvatarImage), nameof(CoverImage), nameof(CoverVisibility), nameof(Initials),
        nameof(IsFollowing), nameof(FollowButtonVisibility), nameof(FollowingButtonVisibility),
        nameof(Tab), nameof(Section), nameof(WorksCountText), nameof(WorksCountVisibility),
        nameof(MixSectionVisibility), nameof(SeriesSectionVisibility),
        nameof(IsWorksTab), nameof(IsRecommendTab), nameof(IsLikesTab),
        nameof(ListAreaVisibility), nameof(RecommendNotice), nameof(RecommendNoticeVisibility),
        nameof(LikesNotice), nameof(LikesNoticeVisibility),
        nameof(CardsVisibility), nameof(PostsViewVisibility), nameof(MixViewVisibility),
        nameof(Posts), nameof(Mixes),
        nameof(HasMore), nameof(IsLoading), nameof(LoadingVisibility), nameof(StatusText), nameof(Months),
    ];
}
