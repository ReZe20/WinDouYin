using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinDouYin.Native;

namespace WinDouYin.ViewModels;

/// <summary>
/// 主页一级页签：官方他人视角是 <c>作品 / 推荐 / 喜欢</c>，本人「账号」页再多 <c>收藏</c> 与 <c>观看历史</c>。
/// 2026-10-20 内置浏览器实测：他人视角点「推荐」与「喜欢」官方**连请求都不发**，
/// 页面直接写「推荐内容不可见」「喜欢内容不可见 · 该用户已将喜欢设为私密」，
/// 判据在资料回包里（<c>profile_tab_info.profile_tab_list</c> 空、<c>show_favorite_list=false</c>）。
/// </summary>
public enum UserProfileTab
{
    Works,
    Recommend,
    Likes,
    Favorite,
    History,
}

/// <summary>「作品」下的二级页签：<c>作品 / 合集 / 短剧</c>（后两枚按资料的 is_mix_user / is_series_user 决定摆不摆）。</summary>
public enum UserProfileSection
{
    Posts,
    Mix,
    Series,
}

/// <summary>
/// 「收藏」下的二级页签。官方实测有 <c>收藏夹 / 视频 / 音乐 / 合集 / 短剧</c> 五档
/// （<c>semiTabfavorite_folder</c> / <c>semiTabvideo</c> / <c>semiTabmusic</c> /
/// <c>semiTabcompilation</c> / <c>semiTabplaylet</c>），这里只摆**端点已实测**的两档：
/// 收藏夹走 <c>collects/list</c> + <c>collects/video/list</c>，视频走 <c>aweme/listcollection</c>。
/// </summary>
public enum UserFavoriteSection
{
    Folders,
    Videos,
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

    public UserProfilePostRow(NativeCard card, long watchedAtMs = 0)
    {
        Card = card;
        Id = card.Id;
        Desc = card.Desc.Length > 0 ? card.Desc : "无标题";
        LikeText = CountText.FormatCn(card.Digg);
        PinnedVisibility = card.Pinned ? Visibility.Visible : Visibility.Collapsed;
        bool pic = string.Equals(card.Kind, "pic", StringComparison.Ordinal);
        ImageBadgeVisibility = pic ? Visibility.Visible : Visibility.Collapsed;
        Cover = card.Cover.Length > 0 ? Decode(card.Cover) : null;
        WatchedAtText = watchedAtMs > 0 ? "看过 · " + FormatWatchedAt(watchedAtMs) : string.Empty;
    }

    /// <summary>点卡进视频页要的原条目。</summary>
    public NativeCard Card { get; }

    public string Id { get; }

    public string Desc { get; }

    public string LikeText { get; }

    public Visibility PinnedVisibility { get; }

    public Visibility ImageBadgeVisibility { get; }

    public ImageSource? Cover { get; }

    /// <summary>观看历史卡的"什么时候看过"；作品/喜欢两档没有这一项（空串 → 整行收起）。</summary>
    public string WatchedAtText { get; }

    public Visibility WatchedAtVisibility => WatchedAtText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>观看时间：今天/昨天只给时分，今年只给月日，跨年才带年份（账号历史回到很早也不至于太长）。</summary>
    private static string FormatWatchedAt(long unixMs)
    {
        DateTimeOffset at = DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime();
        DateTime today = DateTime.Today;
        string day = at.Date == today
            ? "今天"
            : at.Date == today.AddDays(-1)
                ? "昨天"
                : at.Year == today.Year
                    ? at.ToString("M月d日")
                    : at.ToString("yyyy年M月d日");
        return day + " " + at.ToString("HH:mm");
    }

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
/// 收藏夹卡的一行：一张封面 + 夹名 + 「共 N 作品」。
/// 官方卡面是「夹名 + 一排 5 枚小封面」，但 <c>collects/list</c> 只给一枚 <c>collects_cover</c>
/// （<c>sicily_collects_cover_list</c> 实测为 null，5 枚是页面再按夹逐发 <c>collects/video/list</c> 拼的），
/// 所以这里用单封面卡，不为省一次请求去发 84 发。
/// </summary>
public sealed class UserProfileCollectFolderRow
{
    private const int CoverDecodeWidth = 480;

    public UserProfileCollectFolderRow(NativeCollectFolder folder)
    {
        Folder = folder;
        Id = folder.Id;
        Name = folder.Name.Length > 0 ? folder.Name : "未命名收藏夹";
        CountText = "共 " + folder.Count + " 作品";
        Cover = folder.Cover.Length > 0 ? Decode(folder.Cover) : null;
    }

    /// <summary>点开夹内列表要用回包原对象（id + 名字 + 条数）。</summary>
    public NativeCollectFolder Folder { get; }

    public string Id { get; }

    public string Name { get; }

    public string CountText { get; }

    public ImageSource? Cover { get; }

    private static BitmapImage Decode(string url)
    {
        var bitmap = new BitmapImage { DecodePixelWidth = CoverDecodeWidth };
        bitmap.UriSource = new Uri(url);
        return bitmap;
    }
}

/// <summary>
/// 用户主页的数据面：一份资料 + 「作品」下的作品/合集/短剧三档 + 「喜欢」+ 本人页的「收藏」与「观看历史」，各自分页。
/// 一级切页签换的是账面与取数目标，二级切档同理；「推荐」按官方口径只给不可见文案（实测它不发请求）。
/// 签名与解析都是同步 CPU 活，整发扔线程池，回 UI 才往 ObservableCollection 里加（照 SearchViewModel 那套）。
/// </summary>
public sealed partial class UserProfileViewModel : INotifyPropertyChanged
{
    /// <summary>官方页面实录 count=18（作品与合集都是 18）。</summary>
    private const int PageSize = 18;

    /// <summary>history/read 实测一页最多 20 条（count=50 回 142B 空页），单独一档。</summary>
    private const int HistoryPageSize = 20;

    /// <summary>收藏两档（夹内 <c>collects/video/list</c> 与全量 <c>aweme/listcollection</c>）官方页面实录都是 count=10。</summary>
    private const int FavoritePageSize = 10;

    private static readonly IReadOnlyDictionary<string, long> EmptyWatchedAt = new Dictionary<string, long>();

    /// <summary>
    /// 每档最多留这么多行。虚拟化只省可视元素、不省行对象里的位图，滚几百条之后内存线性涨；
    /// 到顶就停止续页并在状态行说明——这是有意的上限，不是取不到。
    /// </summary>
    private const int MaxRows = 500;

    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private readonly FeedState _works = new();
    private readonly FeedState _likes = new();
    private readonly FeedState _history = new();
    private readonly FeedState _mix = new();
    private readonly FeedState _series = new();

    /// <summary>「收藏 &gt; 视频」这一档的账（全账号收藏平铺，<c>aweme/listcollection</c>）。</summary>
    private readonly FeedState _favorite = new();

    /// <summary>「收藏 &gt; 收藏夹」格子的账：一发取全，Loaded 之后 HasMore 一直是 false（不参与续页）。</summary>
    private readonly FeedState _foldersState = new();

    /// <summary>点开某个收藏夹后那一档的账（<c>collects/video/list</c>）。</summary>
    private readonly FeedState _folder = new();

    private readonly ObservableCollection<UserProfileCollectFolderRow> _folders = [];
    private UserFavoriteSection _favoriteSection = UserFavoriteSection.Folders;
    private NativeCollectFolder? _openedFolder;
    private string _secUid = string.Empty;
    private NativeUserProfile? _profile;
    private UserProfileTab _tab = UserProfileTab.Works;
    private UserProfileSection _section = UserProfileSection.Posts;
    private IReadOnlyList<string> _months = [];
    private bool _loading;
    private bool _selfMode;
    private bool _selfLoginRequired;
    private string _status = string.Empty;
    private int _gen;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// 作品 / 喜欢 / 观看历史 / 收藏（两档 + 格子）/ 合集 / 短剧各一份账
    /// （集合 + 游标 + 去重 + 是否已取过第一页）。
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

        /// <summary>换号/退出/重开主页时清回未加载态（集合清空、游标归零、去重表丢掉）。</summary>
        public void Reset()
        {
            Ids.Clear();
            Posts.Clear();
            Mixes.Clear();
            Cursor = 0;
            HasMore = true;
            Loaded = false;
        }
    }

    private FeedState CurrentState => _tab switch
    {
        UserProfileTab.Likes => _likes,
        UserProfileTab.History => _history,
        UserProfileTab.Favorite when _favoriteSection == UserFavoriteSection.Videos => _favorite,
        UserProfileTab.Favorite when _openedFolder is not null => _folder,
        UserProfileTab.Favorite => _foldersState,
        UserProfileTab.Works when _section == UserProfileSection.Series => _series,
        UserProfileTab.Works when _section == UserProfileSection.Mix => _mix,
        _ => _works,
    };

    /// <summary>当前档的作品列（作品、喜欢、历史、收藏的视频与夹内视频共用同一张卡模板）。</summary>
    public ObservableCollection<UserProfilePostRow> Posts => CurrentState.Posts;

    /// <summary>当前档的合集/短剧列。</summary>
    public ObservableCollection<UserProfileMixRow> Mixes => CurrentState.Mixes;

    /// <summary>「收藏 &gt; 收藏夹」的卡列表（一发取全，不续页）。</summary>
    public ObservableCollection<UserProfileCollectFolderRow> CollectFolders => _folders;

    public string SecUid => _secUid;

    /// <summary>「分享主页」用的地址：浏览器实测这条 URL 直接能开，短链那条只对作品有效。</summary>
    public string ShareUrl => _secUid.Length > 0 ? "https://www.douyin.com/user/" + _secUid : string.Empty;

    /// <summary>是不是从底部「账号」进来的本人主页（决定页名与未登录闸门）。</summary>
    public bool IsSelfProfile => _selfMode;

    /// <summary>本机使用热力图（只有本人「账号」页显示；别人的使用数据拿不到）。</summary>
    public UsageHeatmapViewModel Heatmap { get; } = new();

    public Visibility HeatmapVisibility => _selfMode ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>本人主页的页名：底部入口叫「账号」，就不在页头再写一遍「个人主页」。</summary>
    public string PageTitle => _selfMode ? "账号" : "个人主页";

    /// <summary>
    /// 本人主页但还没登录：资料取不回来，页面给一块居中的登录提示，别让头部停在「正在读取主页…」。
    /// 他人主页永远不亮这块。
    /// </summary>
    public Visibility SelfLoginGateVisibility => _selfLoginRequired ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>闸门亮着时把整块主页内容收起，别让空头部/空列表从后面露出来。</summary>
    public Visibility SelfProfileBodyVisibility => _selfLoginRequired ? Visibility.Collapsed : Visibility.Visible;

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
    /// 底部「账号」入口直接按本人模式加载（<see cref="_selfMode"/>）；从他人链接进来时仍按
    /// <c>profile.SecUid == MySecUid</c> 判断，二者任一成立都算本人。
    /// </summary>
    public bool IsSelf => _profile is not null
        && (_selfMode
            || (FeedService.Feed.MySecUid.Length > 0
                && string.Equals(_profile.SecUid, FeedService.Feed.MySecUid, StringComparison.Ordinal)));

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

    public bool IsHistoryTab => _tab == UserProfileTab.History;

    public bool IsFavoriteTab => _tab == UserProfileTab.Favorite;

    /// <summary>
    /// 「收藏」与「观看历史」都只在自己的页面上摆：读的是本账号的 <c>collects/*</c> 与 <c>history/read</c>，
    /// 官方他人主页也没有这两档。本人模式（底部「账号」）先亮，按 sec_uid 认出是自己后也亮。
    /// </summary>
    public Visibility SelfOnlyTabVisibility => _selfMode || IsSelf ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>「收藏」下的二级页签条：只在收藏档亮。</summary>
    public Visibility FavoriteSectionsVisibility => IsFavoriteTab ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>收藏夹格子（没点开夹时摆）。</summary>
    public Visibility FolderGridVisibility =>
        IsFavoriteTab && _favoriteSection == UserFavoriteSection.Folders && _openedFolder is null
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>点开夹后那一行的夹头（返回 + 夹名 + 条数）。</summary>
    public Visibility FolderHeaderVisibility =>
        IsFavoriteTab && _favoriteSection == UserFavoriteSection.Folders && _openedFolder is not null
            ? Visibility.Visible
            : Visibility.Collapsed;

    public string OpenedFolderName => _openedFolder?.Name ?? string.Empty;

    public string OpenedFolderCountText => _openedFolder is null ? string.Empty : "共 " + _openedFolder.Count + " 作品";

    public Visibility ListAreaVisibility => IsWorksTab || IsLikesTab || IsHistoryTab || IsFavoriteTab
        ? Visibility.Visible
        : Visibility.Collapsed;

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
        || _tab == UserProfileTab.History
        || IsFavoriteTab
        || (_tab == UserProfileTab.Likes && _profile?.ShowFavoriteList == true);

    /// <summary>
    /// 视频卡列表该不该摆。收藏档特殊：停在「收藏夹」格子时摆的是夹卡，视频列表要让位；
    /// 一旦点开某个夹（或切到「视频」），又回到这张共用的卡列表。
    /// </summary>
    public Visibility PostsViewVisibility => IsFavoriteTab
        ? _favoriteSection == UserFavoriteSection.Videos || _openedFolder is not null
            ? Visibility.Visible
            : Visibility.Collapsed
        : _tab == UserProfileTab.Likes || _tab == UserProfileTab.History || _section == UserProfileSection.Posts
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

    /// <summary>进页面（他人视角）：先把资料取回来（头部与页签都等它），同发顺带取作品第一页。</summary>
    public Task LoadAsync(string secUid)
    {
        _selfMode = false;
        Reset(secUid);
        return LoadProfileAsync(_gen);
    }

    /// <summary>
    /// 底部「账号」：本人主页。先问一句"我是谁"拿自己的 <c>sec_uid</c>（user/profile/self），
    /// 再照他人主页同一条 <c>profile/other</c> 取整包——2026-10-20 探针实测本人 sec_uid 也是 200 · 14KB，
    /// 认证/封面/喜欢公开等字段与解析器和他人主页完全同一套。
    /// 没登录就拿不到 sec_uid：这时不假装在取资料，页面给登录闸门。
    /// </summary>
    public async Task LoadSelfAsync()
    {
        _selfMode = true;
        Reset(string.Empty);
        Heatmap.Refresh();

        int gen = _gen;
        string secUid;
        try
        {
            secUid = await Task.Run(() => FeedService.Feed.EnsureMyIdentityAsync(CancellationToken.None));
        }
        catch (Exception ex)
        {
            if (gen == _gen)
            {
                _status = "读取自己的账号失败：" + ex.Message;
                NotifyEverything();
            }

            return;
        }

        // 身份这一发顺带把 uid 补回来（启动时那一问偶尔问不出）：使用账本跟到这个号上。
        // 放在 gen 判断之前——身份是全局的，页面换掉了账本归属也得对。
        FeedService.SyncUsageAccount();

        if (gen != _gen)
        {
            return;   // 身份还没回来又换页了，这一发作废
        }

        Heatmap.Refresh();   // 归属刚对齐：重算一次，别拿上一个号的热力图顶上

        if (secUid.Length == 0)
        {
            // 真登录过（服务端说过 true）却拿不到身份，多半是这一发没回来：别误报成"没登录"去弹登录框
            bool verified = FeedService.Feed.LoginVerified == true;
            _selfLoginRequired = !verified;
            _status = verified
                ? "自己的账号身份没取回来，稍后再试"
                : "还没有登录，登录后才能查看自己的主页";
            NotifyEverything();
            return;
        }

        _secUid = secUid;
        await LoadProfileAsync(gen);
    }

    /// <summary>回到本人主页/主题变化时只重算本机使用热力图，不碰已加载的主页数据。</summary>
    public void RefreshUsageHeatmap() => Heatmap.Refresh();

    /// <summary>把各档账面与头部整体清回未加载态；他人/本人都从这里起步，免得两套重置逻辑漂移。</summary>
    private void Reset(string secUid)
    {
        _secUid = secUid.Trim();
        _gen++;
        _profile = null;
        _tab = UserProfileTab.Works;
        _section = UserProfileSection.Posts;
        _favoriteSection = UserFavoriteSection.Folders;
        _openedFolder = null;
        _months = [];
        _selfLoginRequired = false;
        foreach (FeedState state in new[] { _works, _likes, _history, _favorite, _foldersState, _folder, _mix, _series })
        {
            state.Reset();
        }

        _folders.Clear();
        _status = string.Empty;
        NotifyEverything();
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

    /// <summary>
    /// 「收藏」下的二级页签（收藏夹 / 视频）：两档各有一份账，切回已加载的档不重取。
    /// 切档顺手把点开的收藏夹收回去——官方也是这个行为（换页签就回到夹列表）。
    /// </summary>
    public Task SelectFavoriteSectionAsync(UserFavoriteSection section)
    {
        if (section == _favoriteSection && _openedFolder is null)
        {
            return Task.CompletedTask;
        }

        _favoriteSection = section;
        _openedFolder = null;
        _gen++;
        _status = string.Empty;
        NotifyEverything();
        return !CurrentState.Loaded ? LoadNextPageAsync(_gen) : Task.CompletedTask;
    }

    /// <summary>点开一个收藏夹：换到那一档的账上从头取（夹内列表按 cursor 递增，实测 0/10/20…）。</summary>
    public Task OpenFolderAsync(UserProfileCollectFolderRow row)
    {
        _openedFolder = row.Folder;
        _favoriteSection = UserFavoriteSection.Folders;
        _folder.Reset();
        _gen++;
        _status = string.Empty;
        NotifyEverything();
        return LoadNextPageAsync(_gen);
    }

    /// <summary>从夹内列表退回收藏夹格子：账面还在，不重取。</summary>
    public void CloseFolder()
    {
        if (_openedFolder is null)
        {
            return;
        }

        _openedFolder = null;
        _gen++;
        _status = string.Empty;
        NotifyEverything();
    }

    /// <summary>当前档要不要真去取数（推荐档永远不取，喜欢档只在公开时取，历史与收藏只读自己的）。</summary>
    private bool NeedsFetch => _tab switch
    {
        UserProfileTab.Recommend => false,
        UserProfileTab.Likes => _profile?.ShowFavoriteList == true,
        UserProfileTab.History => _selfMode || IsSelf,
        UserProfileTab.Favorite => _selfMode || IsSelf,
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

            // 收藏夹格子：collects/list 一发取全（NativeFeed 内部已把 5 页翻完并缓存），不参与续页
            if (_tab == UserProfileTab.Favorite && _favoriteSection == UserFavoriteSection.Folders && _openedFolder is null)
            {
                await LoadCollectFoldersAsync(state, gen);
                return;
            }

            bool mixMode = _tab == UserProfileTab.Works && _section != UserProfileSection.Posts;
            IReadOnlyList<NativeCard> cards = [];
            IReadOnlyDictionary<string, long> watchedAt = EmptyWatchedAt;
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
                else if (_tab == UserProfileTab.History)
                {
                    // 历史接口一页最多 20 条（count=50 回空页），别跟作品一样用 18。
                    NativeHistoryPage page = await Task.Run(() => FeedService.Feed.HistoryPageAsync(
                        state.Cursor, HistoryPageSize, CancellationToken.None));
                    cards = page.Items;
                    watchedAt = page.WatchedAt;
                    nextCursor = page.MaxCursor;
                    nextHasMore = page.HasMore;
                }
                else if (_tab == UserProfileTab.Favorite)
                {
                    // 点开夹就走 collects/video/list（游标是已取条数 0/10/20…），
                    // 「视频」档走 aweme/listcollection（游标是时间戳形态），两档都原样回传上一页给的 cursor。
                    string folderId = _openedFolder?.Id ?? string.Empty;
                    NativeCollectedPage page = await Task.Run(() => folderId.Length > 0
                        ? FeedService.Feed.CollectsVideosAsync(folderId, state.Cursor, FavoritePageSize, CancellationToken.None)
                        : FeedService.Feed.CollectedVideosAsync(state.Cursor, FavoritePageSize, CancellationToken.None));
                    cards = page.Items;
                    nextCursor = page.Cursor;
                    nextHasMore = page.HasMore;
                }
                else
                {
                    // 本人视角要走网页版「我」的那套页面参数（from_user_page=0），私密作品才会一起回来；
                    // 他人视角仍用 from_user_page=1，免得把"私密作品不可见"的边界混掉。
                    bool fromSelf = _selfMode || IsSelf;
                    NativeUserPostPage page = await Task.Run(() => FeedService.Feed.UserPostsAsync(
                        _secUid, state.Cursor, PageSize, CancellationToken.None, fromSelf));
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

                    long watched = watchedAt.TryGetValue(card.Id, out long ms) ? ms : 0;
                    state.Posts.Add(new UserProfilePostRow(card, watched));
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
                    : _tab == UserProfileTab.Favorite
                        ? (_openedFolder is not null ? "这个收藏夹还没有取到作品" : "还没有收藏的视频")
                        : _tab == UserProfileTab.History
                        ? "暂无观看历史\n看过的视频会按时间记在这里"
                        : _tab == UserProfileTab.Likes
                            ? (_selfMode ? "喜欢列表暂时没有取到内容" : "没有公开的喜欢")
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

    /// <summary>
    /// 收藏夹格子：一发 <c>collects/list</c> 取全（这一族启动就预取过，正常是吃缓存）。
    /// 取完把 HasMore 钉成 false——格子不分页，滚到底也不该再发；84 个夹的卡都在内存里，
    /// 只有一张封面位图，不像视频卡那样按 500 行封顶。
    /// </summary>
    private async Task LoadCollectFoldersAsync(FeedState state, int gen)
    {
        IReadOnlyList<NativeCollectFolder> folders = [];
        string error = string.Empty;
        try
        {
            folders = await Task.Run(() => FeedService.Feed.CollectsFoldersAsync(force: false, CancellationToken.None));
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        if (gen != _gen)
        {
            return;
        }

        state.Loaded = true;
        state.HasMore = false;
        if (error.Length > 0)
        {
            _status = "收藏夹没读回来：" + error;
            NotifyEverything();
            return;
        }

        if (_folders.Count == 0)
        {
            foreach (NativeCollectFolder one in folders)
            {
                if (one.Id.Length == 0 || !state.Ids.Add(one.Id))
                {
                    continue;
                }

                _folders.Add(new UserProfileCollectFolderRow(one));
            }
        }

        _status = _folders.Count == 0 ? "还没有收藏夹\n在视频页把它收进某个夹，这里就会出现" : string.Empty;
        NotifyEverything();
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
        nameof(IsWorksTab), nameof(IsRecommendTab), nameof(IsLikesTab), nameof(IsHistoryTab), nameof(IsFavoriteTab),
        nameof(SelfOnlyTabVisibility), nameof(FavoriteSectionsVisibility), nameof(FolderGridVisibility),
        nameof(FolderHeaderVisibility), nameof(OpenedFolderName), nameof(OpenedFolderCountText),
        nameof(ListAreaVisibility), nameof(RecommendNotice), nameof(RecommendNoticeVisibility),
        nameof(LikesNotice), nameof(LikesNoticeVisibility),
        nameof(CardsVisibility), nameof(PostsViewVisibility), nameof(MixViewVisibility),
        nameof(Posts), nameof(Mixes), nameof(CollectFolders),
        nameof(HasMore), nameof(IsLoading), nameof(LoadingVisibility), nameof(StatusText), nameof(Months),
        nameof(IsSelfProfile), nameof(HeatmapVisibility), nameof(PageTitle),
        nameof(SelfLoginGateVisibility), nameof(SelfProfileBodyVisibility),
    ];
}
