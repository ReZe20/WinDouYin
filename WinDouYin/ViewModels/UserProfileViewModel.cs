using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinDouYin.Contracts;
using WinDouYin.Service;

namespace WinDouYin.ViewModels;

/// <summary>
/// 主页一级页签：官方他人视角是 <c>作品 / 推荐 / 喜欢</c>，本人「账号」页再多 <c>收藏</c>、<c>观看历史</c>
/// 与 <c>稍后再看</c>（官方顺序即此）。
/// 2026-10-20 内置浏览器实测：他人视角点「推荐」与「喜欢」官方**连请求都不发**，
/// 页面直接写「推荐内容不可见」「喜欢内容不可见 · 该用户已将喜欢设为私密」，
/// 判据在资料回包里（<c>profile_tab_info.profile_tab_list</c> 空、<c>show_favorite_list=false</c>）。
/// 2026-11-10 补测本人视角：「推荐」不是空的，点它发 <c>familiar/recommend/feed</c> 拿一屏视频，
/// 所以这一档只在**本人页**取数，他人页仍照官方给不可见文案。
/// 「稍后再看」同样只在本人页（<c>watchlater/list</c> 读的是本账号）。
/// </summary>
public enum UserProfileTab
{
    Works,
    Recommend,
    Likes,
    Favorite,
    History,

    /// <summary>稍后再看：官方页签在「观看历史」之后，只有本人视角有。</summary>
    WatchLater,
}

/// <summary>「作品」下的二级页签：<c>作品 / 合集 / 短剧</c>（后两枚按资料的 is_mix_user / is_series_user 决定摆不摆）。</summary>
public enum UserProfileSection
{
    Posts,
    Mix,
    Series,
}

/// <summary>
/// 「收藏」下的二级页签，官方实测就这五档（<c>semiTabfavorite_folder</c> / <c>semiTabvideo</c> /
/// <c>semiTabmusic</c> / <c>semiTabcompilation</c> / <c>semiTabplaylet</c>），端点逐条实测过：
/// 收藏夹 <c>collects/list</c> + <c>collects/video/list</c>、视频 <c>aweme/listcollection</c>、
/// 音乐 <c>music/listcollection</c>、合集 <c>mix/listcollection</c>、短剧 <c>series/collections</c>。
/// 合集与短剧的回包数组键与主页那两档同形，所以共用那张卡模板。
/// </summary>
public enum UserFavoriteSection
{
    Folders,
    Videos,

    /// <summary>音乐：卡是"原声"轨，与视频卡、合集卡都不同形，单独一份账。</summary>
    Music,

    /// <summary>合集：走 mix/listcollection，卡与主页「作品→合集」同形，复用同一张卡模板。</summary>
    Compilation,

    /// <summary>短剧：走 series/collections，同样复用合集卡模板。</summary>
    Playlet,
}

/// <summary>
/// 主页作品卡的一行。规格取官方主页实测：封面 <c>3:4</c>（实录 311×413），
/// 卡上那个数是**点赞**不是播放（实测卡面「203.9万」对回包 <c>statistics.digg_count=2038849</c>），
/// 前三条带「置顶」（回包 <c>is_top=1</c>，已落成 <see cref="VideoCard.Pinned"/>）。
/// </summary>
public sealed class UserProfilePostRow
{
    /// <summary>卡宽按 240 画，2 倍封顶解码，别把整张竖封面解进内存。</summary>
    private const int CoverDecodeWidth = 480;

    /// <summary>卡面作者头像画 20，2 倍多一点就够（40 封顶）。</summary>
    private const int AvatarDecodeWidth = 48;

    public UserProfilePostRow(VideoCard card, long watchedAtMs = 0, string note = "", bool showAuthor = false, long progressMs = 0)
    {
        Card = card;
        Id = card.Id;
        ProgressMs = progressMs;
        Desc = card.Desc.Length > 0 ? card.Desc : "无标题";
        // 四枚计数并排在浮卡统计行里，用紧凑中文档（万档收掉无信息的 .0），别让长数字把转发挤到第二行。
        LikeText = CountText.FormatCnCompact(card.Digg);
        PinnedVisibility = card.Pinned ? Visibility.Visible : Visibility.Collapsed;
        // 图文帖以 Play 的 imagepost:// 方案为准：取数层 Classify 产出的是中文 Kind，
        // 且图文帖会落进「视频」那一档，拿 Kind == "pic" 判会整批漏掉（连带把图文串喂给播放器）。
        IsImagePost = card.Play.StartsWith("imagepost://", StringComparison.Ordinal);
        ImageBadgeVisibility = IsImagePost ? Visibility.Visible : Visibility.Collapsed;
        Cover = card.Cover.Length > 0 ? Decode(card.Cover) : null;
        // 历史档把「已看xx%」和观看时间合成一枚角标：有进度写「已看50% · 今天 15:18」，
        // 读不到进度就写「看过 · 今天 15:18」；稍后再看档没有时间，仍单独摆「已看81%」。
        if (watchedAtMs > 0)
        {
            string watched = FormatWatchedAt(watchedAtMs);
            WatchedAtText = (note.Length > 0 ? note : "看过") + " · " + watched;
            WatchedAtMs = watchedAtMs;
            NoteText = string.Empty;
        }
        else
        {
            WatchedAtText = string.Empty;
            WatchedAtMs = 0;
            NoteText = note;
        }

        NoteVisibility = NoteText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // 作者行只给"混作者"的档（推荐 / 稍后再看 / 喜欢 / 观看历史）：作品档从头到尾都是主页本人，
        // 写出来是废话，还会白占一行高度。显隐按档给（同档每张卡一致），这样 UniformGridLayout 量出来的格高仍然齐。
        AuthorName = card.Author;
        AuthorAvatar = showAuthor && card.Avatar.Length > 0 ? DecodeAvatar(card.Avatar) : null;
        AuthorVisibility = showAuthor ? Visibility.Visible : Visibility.Collapsed;

        // 时长与发布时间都来自同一条 aweme：video.duration（毫秒）与 create_time（秒），
        // 2026-10-21 拿 aweme/post 的真实回包核过——21 条里 20 条时长 > 0、21 条都带 create_time。
        // 图文帖（aweme_type=68）video.duration 是 0，实况图也可能有值，所以按 IsImagePost 挡掉而不是按时长挡。
        DurationText = IsImagePost ? string.Empty : FormatDuration(card.DurationMs);
        DurationVisibility = DurationText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        PublishedText = FormatPublishedAt(card.CreateTime);
        PublishedVisibility = PublishedText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>点卡进视频页要的原条目。</summary>
    public VideoCard Card { get; }

    public string Id { get; }

    public string Desc { get; }

    public string LikeText { get; }

    public Visibility PinnedVisibility { get; }

    /// <summary>
    /// 图文帖（Play 是 <c>imagepost://url1|url2|…</c>）。角标、时长、浮卡注视频还是注图文预览
    /// 都看这一位；别再用 <c>Kind == "pic"</c>（取数层不产这个值）。
    /// </summary>
    public bool IsImagePost { get; }

    public Visibility ImageBadgeVisibility { get; }

    public ImageSource? Cover { get; }

    /// <summary>
    /// 封面角标的历史档文案：有进度时「已看50% · 今天 15:18」，读不到进度时「看过 · 今天 15:18」。
    /// 原来在卡底自占一行，会让历史档的卡比喜欢 / 稍后再看高一截；挪到封面右上角后
    /// 三档卡面结构完全一致（都是"封面角标 + 标题 + 作者 + 点赞"）。
    /// </summary>
    public string WatchedAtText { get; }

    /// <summary>观看时间原值：落盘缓存时要把它跟条目一起存回去（只有历史档有）。</summary>
    public long WatchedAtMs { get; }

    /// <summary>官方 history/read 的 play_progress 毫秒值（进页自动跳转用；0 = 没有进度）。</summary>
    public long ProgressMs { get; }

    public Visibility WatchedAtVisibility => WatchedAtText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 封面上那枚进度角标（稍后再看档是官方那行「已看81%」）。
    /// 放封面右上角而不是卡底点赞那一行：卡底只留点赞，浮卡展开时点赞原地不动，
    /// 评论/收藏/转发从它右边长出来，切换才不闪（用户点名）。角标也不占卡高。
    /// </summary>
    public string NoteText { get; }

    public Visibility NoteVisibility { get; }

    /// <summary>卡面作者行（推荐 / 稍后再看 / 喜欢 / 观看历史这类混作者的档才摆）；作品档从头到尾都是页主本人。</summary>
    public string AuthorName { get; }

    public ImageSource? AuthorAvatar { get; }

    public Visibility AuthorVisibility { get; }

    /// <summary>
    /// 浮卡（悬停展开卡）里那条作者行还要不要摆：卡面已经有的档（推荐/稍后再看/喜欢/观看历史）要收起，
    /// 否则同一个人在一张卡上出现两次；卡面没有的档（作品/收藏）仍由浮卡的 GrowExtra
    /// 在展开时补出来——这是它原本的用途。
    /// </summary>
    public Visibility AuthorExtraVisibility => AuthorVisibility == Visibility.Visible
        ? Visibility.Collapsed
        : Visibility.Visible;

    /// <summary>封面右下角的时长（原生 m:ss / h:mm:ss）；图文帖为空。</summary>
    public string DurationText { get; }

    public Visibility DurationVisibility { get; }

    /// <summary>作者行右侧的发布时间；当年只写「10月19日」，跨年补年份。</summary>
    public string PublishedText { get; }

    public Visibility PublishedVisibility { get; }

    // 一张卡上只写一次时间：一律摆在作者行右侧（卡面作者行 / 浮卡 GrowAuthorInline / 作品档展开后
    // 补出的 GrowAuthor，三者同用 PublishedText）。卡底那一行只给四枚计数，不再放日期——
    // 它原先占掉的那一列正是把「评论/收藏/转发」挤成 2+1 折行的原因。
    // 作品/收藏档卡面没有作者行，所以未展开时不显示时间（与官方主页作品卡一致：卡面只有标题与点赞），
    // 展开后由 GrowAuthor 把作者与日期一起补出来；混作者的档卡面上就有，第一帧照样逐像素重合。

    // ==== 浮起的详情卡才用得到的：卡面只摆点赞，展开才把作者与日期、评论/收藏/分享计数摊开（与 FeaturedRow 同形同名）====

    /// <summary>浮卡标题：与卡面同源（空描述已兜成「无标题」），限行那把尺子由页面按视口现算。</summary>
    public string Title => Desc;

    /// <summary>浮卡要注的预览源：图文帖这串是 <c>imagepost://</c> 方案（图片列表，不是空），页面那头按 <see cref="IsImagePost"/> 改注 GrowImagePreview 轮播，不喂播放器。</summary>
    public string Play => Card.Play;

    /// <summary>
    /// 作者行文本**只写昵称**：日期由同一行右侧的 PublishedText 给，不再在这儿拼 RelativeTime。
    /// 原先「@昵称 · 1天前」加统计行右侧的「11月10日」是同一个 create_time 写了两遍，
    /// 超过 30 天 RelativeTime 退化成日期后更是同一串字出现两次（用户点名）。
    /// </summary>
    public string AuthorLine => "@" + Card.Author;

    public string Avatar => Card.Avatar;

    public string CommentText => CountText.FormatCnCompact(Card.Comment);

    public string CollectText => CountText.FormatCnCompact(Card.Collect);

    public string ShareText => CountText.FormatCnCompact(Card.Share);

    /// <summary>毫秒 → m:ss（过一小时补到 h:mm:ss）。四舍五入到秒，38820ms 记作 0:39 而不是 0:38。</summary>
    private static string FormatDuration(int durationMs)
    {
        int seconds = (durationMs + 500) / 1000;
        return seconds <= 0
            ? string.Empty
            : seconds >= 3600
                ? $"{seconds / 3600:00}:{seconds % 3600 / 60:00}:{seconds % 60:00}"
                : $"{seconds / 60}:{seconds % 60:00}";
    }

    private static string FormatPublishedAt(long unixSeconds)
    {
        if (unixSeconds <= 0)
        {
            return string.Empty;
        }

        DateTime when = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).LocalDateTime;
        return when.Year == DateTime.Now.Year
            ? $"{when.Month}月{when.Day}日"
            : $"{when.Year}年{when.Month}月{when.Day}日";
    }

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

    private static BitmapImage? Decode(string url)
    {
        return ImageDiskCache.Decode(url, CoverDecodeWidth);
    }

    /// <summary>卡面作者头像：走同一份图片磁盘缓存，尺寸按 20 的 2 倍多一点解码。</summary>
    private static BitmapImage? DecodeAvatar(string url)
    {
        return ImageDiskCache.Decode(url, AvatarDecodeWidth);
    }
}

/// <summary>
/// 合集 / 短剧卡的一行：竖封面 + 名称 + 「更 N 集」+ 热度。
/// 字段口径见 <see cref="MixCard"/>（实测 statis.updated_to_episode / play_vv）。
/// </summary>
public sealed class UserProfileMixRow
{
    private const int CoverDecodeWidth = 480;

    public UserProfileMixRow(MixCard mix)
    {
        IsMix = true;
        MixSource = mix;
        Id = mix.Id;
        Name = mix.Name.Length > 0 ? mix.Name : "合集";
        Desc = mix.Desc;
        EpisodeText = mix.UpdatedToEpisode > 0 ? $"更{mix.UpdatedToEpisode}集" : string.Empty;
        HotText = CountText.FormatCn(mix.PlayCount);
        Cover = mix.Cover.Length > 0 ? Decode(mix.Cover) : null;
    }

    public UserProfileMixRow(SeriesCard series)
    {
        SeriesSource = series;
        Id = series.Id;
        Name = series.Name.Length > 0 ? series.Name : "短剧";
        Desc = series.Desc;
        EpisodeText = series.EpisodeCount > 0 ? $"共{series.EpisodeCount}集" : string.Empty;
        HotText = string.Empty;
        Cover = series.Cover.Length > 0 ? Decode(series.Cover) : null;
    }

    /// <summary>true=合集（内容端点已验，可点开）；false=短剧（内容端点未验，点了只给说明）。</summary>
    public bool IsMix { get; }

    /// <summary>角标按真实形态写：这两档共用一张卡，短剧不能挂着"合集"两个字。</summary>
    public string BadgeText => IsMix ? "合集" : "短剧";

    /// <summary>落盘缓存的原始条目（二选一）。</summary>
    public MixCard? MixSource { get; }

    public SeriesCard? SeriesSource { get; }

    public string Id { get; }

    public string Name { get; }

    public string Desc { get; }

    public string EpisodeText { get; }

    public Visibility EpisodeVisibility => EpisodeText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string HotText { get; }

    public Visibility HotVisibility => HotText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? Cover { get; }

    private static BitmapImage? Decode(string url)
    {
        return ImageDiskCache.Decode(url, CoverDecodeWidth);
    }
}

/// <summary>
/// 收藏音乐卡的一行：方封面 + 曲名 + 作者。回包 mc_list 只给这三样，但 <see cref="Id"/> 就是
/// music/detail 要的 music_id（实测回包 id_str 与它逐字同值），所以卡面可点、进音乐页。
/// </summary>
public sealed class UserProfileMusicRow
{
    private const int CoverDecodeWidth = 360;

    public UserProfileMusicRow(MusicCard music)
    {
        Music = music;
        Id = music.Id;
        Title = music.Title.Length > 0 ? music.Title : "未命名音乐";
        Author = music.Author;
        AuthorVisibility = music.Author.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Cover = music.Cover.Length > 0 ? Decode(music.Cover) : null;
    }

    public string Id { get; }

    /// <summary>落盘缓存用的原始条目。</summary>
    public MusicCard Music { get; private set; }

    /// <summary>
    /// 补上这条音乐的音频直链。缓存里的旧行、以及 <c>music/listcollection</c> 当时没给 play_url 的行，
    /// 都靠这一支事后补齐：条目是 record，换一份带 Play 的即可，其余字段原样。
    /// </summary>
    public void SetPlay(string play)
    {
        if (play.Length > 0 && !string.Equals(Music.Play, play, StringComparison.Ordinal))
        {
            Music = Music with { Play = play };
        }
    }

    public string Title { get; }

    public string Author { get; }

    public Visibility AuthorVisibility { get; }

    public ImageSource? Cover { get; }

    private static BitmapImage? Decode(string url)
    {
        return ImageDiskCache.Decode(url, CoverDecodeWidth);
    }
}

/// <summary>展卡 FlipView 的一格：一张作品封面 + 这条作品的标题。</summary>
public sealed partial class UserProfileFolderPreview : INotifyPropertyChanged
{
    private ImageSource? _cover;
    private string _coverUrl;

    public UserProfileFolderPreview(ImageSource? cover, string coverUrl, string title)
    {
        _cover = cover;
        _coverUrl = coverUrl;
        Title = title;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// 封面的原始网络地址：展卡/FlipView 里 <c>BlurFillImage</c> 的模糊铺底走 BlurCover，
    /// 它要的是能交给 HttpClient 的 URL；<see cref="Cover"/> 是 ImageDiskCache 解出来的本地位图，
    /// 拿那个地址去拉糊图是取不到的。第一格的封面会被夹内第一条作品纠正，所以要能发通知。
    /// </summary>
    public string CoverUrl
    {
        get => _coverUrl;
        set
        {
            if (string.Equals(_coverUrl, value, StringComparison.Ordinal))
            {
                return;
            }

            _coverUrl = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CoverUrl)));
        }
    }

    /// <summary>
    /// 必须能发通知：item 模板里的 <c>x:Bind Cover, Mode=OneWay</c> 靠它订阅。
    /// 源类不实现 INotifyPropertyChanged 时 OneWay 会退化成一次求值，
    /// FlipView 复用容器换 DataContext 后所有页就都停在第一次绑定的那张封面上。
    /// </summary>
    public ImageSource? Cover
    {
        get => _cover;
        set
        {
            if (ReferenceEquals(_cover, value))
            {
                return;
            }

            _cover = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Cover)));
        }
    }

    /// <summary>夹内第一条的标题要等那一发读完才知道，所以这一项允许回填。</summary>
    public string Title { get; set; }
}

/// <summary>
/// 收藏夹卡的一行：一张封面 + 夹名 + 「共 N 作品」。
/// 官方卡面是「夹名 + 一排 5 枚小封面」，但 <c>collects/list</c> 只给一枚 <c>collects_cover</c>
/// （<c>sicily_collects_cover_list</c> 实测为 null，5 枚是页面再按夹逐发 <c>collects/video/list</c> 拼的），
/// 所以格子仍是单封面卡，不为省一次请求去发 84 发；悬停先取一页，展卡浮起后才按这一把夹续拉到上限。
/// <para>
/// <see cref="Previews"/> 第一格就是夹内第一条作品；卡面封面也会按这一条纠正（collects_cover 常滞后、
/// 落盘快照更旧），所以展卡第一帧仍与卡面逐像素同图。其余各格按页增量补进来，一页一张作品封面 + 标题。
/// <see cref="CurrentPreviewTitle"/> 跟着 FlipView 的当前页走，展卡里"额外内容"那一截就绑它。
/// </para>
/// </summary>
public sealed partial class UserProfileCollectFolderRow : INotifyPropertyChanged
{
    private const int CoverDecodeWidth = 480;

    /// <summary>同一把夹的预取链串行：悬停拉第一页、展卡浮起后续拉，两发不许交叉写 Previews。</summary>
    private readonly SemaphoreSlim _previewGate = new(1, 1);

    private ImageSource? _cover;
    private string _coverUrl = string.Empty;

    private readonly ObservableCollection<UserProfileFolderPreview> _previews = [];

    /// <summary>
    /// 展卡读回来的原始卡片：点进夹内列表时直接拿它铺首屏，别把已经读过的 N 页重发一遍。
    /// 夹内列表要 id / 统计 / 播放地址，展卡那格只留了封面和标题，喂不了它。
    /// </summary>
    private readonly List<VideoCard> _previewCards = [];

    private int _selectedPreviewIndex;
    private bool _previewsLoaded;
    private bool _previewsFailed;
    private bool _previewSuspended;

    /// <summary>下一页要回传的游标（官方这条是已取条数 0/10/20…）。</summary>
    private long _previewCursor;
    private bool _previewHasMore = true;
    private int _previewPageCount;
    private int _previewItemCount;

    public UserProfileCollectFolderRow(CollectFolder folder)
    {
        Folder = folder;
        Id = folder.Id;
        Name = folder.Name.Length > 0 ? folder.Name : "未命名收藏夹";
        CountText = "共 " + folder.Count + " 作品";
        CoverUrl = folder.Cover;
        Cover = folder.Cover.Length > 0 ? Decode(folder.Cover) : null;
        _previews.Add(new UserProfileFolderPreview(Cover, CoverUrl, string.Empty));
        CurrentPreviewTitle = "正在读取作品…";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>点开夹内列表要用回包原对象（id + 名字 + 条数）。</summary>
    public CollectFolder Folder { get; }

    public string Id { get; }

    public string Name { get; }

    public string CountText { get; }

    /// <summary>
    /// 卡面封面。**可通知**：`collects/list` 的 `collects_cover` 常滞后于夹内顺序，
    /// 展卡预取读到夹内第一条作品后会把它纠正成那一条的封面（见 AppendPreviewPage）。
    /// </summary>
    public ImageSource? Cover
    {
        get => _cover;
        private set
        {
            if (ReferenceEquals(_cover, value))
            {
                return;
            }

            _cover = value;
            Notify(nameof(Cover));
        }
    }

    /// <summary>封面原始地址，与 <see cref="Cover"/> 同源（模糊铺底要 URL，见 BlurFillImage）。</summary>
    public string CoverUrl
    {
        get => _coverUrl;
        private set
        {
            if (string.Equals(_coverUrl, value, StringComparison.Ordinal))
            {
                return;
            }

            _coverUrl = value;
            Notify(nameof(CoverUrl));
        }
    }

    public ObservableCollection<UserProfileFolderPreview> Previews => _previews;

    /// <summary>预取链串行闸（VM 的续拉与首拉都先过它）。</summary>
    public SemaphoreSlim PreviewGate => _previewGate;

    public long PreviewCursor => _previewCursor;
    public bool PreviewHasMore => _previewHasMore;
    public int PreviewPageCount => _previewPageCount;
    public int PreviewItemCount => _previewItemCount;

    /// <summary>进夹后把展卡续拉链停掉：夹内列表接管游标，两路不该同时问同一批页。</summary>
    public bool PreviewSuspended => _previewSuspended;

    public void SuspendPreviews() => _previewSuspended = true;
    public void ResumePreviews() => _previewSuspended = false;

    /// <summary>同一拍取走已读到的原始卡片、断点游标与是否还有，供 OpenFolderAsync 铺首屏。</summary>
    public (VideoCard[] Cards, long Cursor, bool HasMore) TakePreviewSnapshot() =>
        (_previewCards.ToArray(), _previewCursor, _previewHasMore);

    /// <summary>展卡额外内容：FlipView 当前那一格的作品标题（没读到之前先给一句占位）。</summary>
    public string CurrentPreviewTitle { get; private set; }

    /// <summary>
    /// 把 <c>collects/video/list</c> 的一页增量铺进 FlipView。只能在 UI 线程调用（要建 BitmapImage）。
    /// 第一页回来时以第 0 条作品为准纠正卡面封面（collects_cover 常滞后），并让第一格就是这一条：
    /// 卡面、展卡第一帧、FlipView 第一格共用同一张，第一帧仍逐像素重合，也不会让同一条占掉两格。
    /// 后续页从 0 条起全加。返回「封面是否被纠正」，供 VM 决定要不要立刻重写落盘快照。
    /// 只往 ObservableCollection 里 Add、不重设 ItemsSource —— 重设会把 FlipView 的
    /// SelectedIndex 顶回 0，用户翻到第三张时标题会无故跳回首张。
    /// </summary>
    public bool AppendPreviewPage(CollectedPage page)
    {
        IReadOnlyList<VideoCard> videos = page.Items;
        bool first = _previewPageCount == 0;
        bool coverCorrected = false;

        if (first)
        {
            string firstTitle = videos.Count > 0 ? TitleOf(videos[0]) : string.Empty;

            // 关键：collects/list 的 collects_cover 常滞后（新作品加进夹后排到最前、封面还停在旧那张），
            // 落盘快照又把旧值原样存回来。以夹内第一条作品为准纠正封面：卡面、展卡第一帧、
            // FlipView 第一格共用这一张，才不会「标题是第一条、图却是第二条」。
            if (videos.Count > 0 && videos[0].Cover.Length > 0
                && !string.Equals(videos[0].Cover, CoverUrl, StringComparison.Ordinal))
            {
                CoverUrl = videos[0].Cover;
                Cover = Decode(videos[0].Cover);
                coverCorrected = true;
            }

            // 第一格就是夹内第一条：封面 + 标题都用它。以前这里固定摆 collects_cover、
            // 只回填标题，于是第一条作品的封面从来没进过 FlipView。
            if (_previews.Count == 0)
            {
                _previews.Add(new UserProfileFolderPreview(Cover, CoverUrl, firstTitle));
            }
            else
            {
                _previews[0].Cover = Cover;
                _previews[0].CoverUrl = CoverUrl;
                _previews[0].Title = firstTitle;
            }
        }

        for (int i = first ? 1 : 0; i < videos.Count; i++)
        {
            VideoCard card = videos[i];
            _previews.Add(new UserProfileFolderPreview(
                card.Cover.Length > 0 ? Decode(card.Cover) : null, card.Cover, TitleOf(card)));
        }

        // 原始卡片整页留下（含第一页第 0 条 —— 展卡里它只给第一格贡献了标题）：
        // 点进夹内列表时整批直接铺首屏，不必再从 cursor=0 把前几页重取一遍。
        _previewCards.AddRange(videos);

        _previewItemCount += videos.Count;
        _previewPageCount++;

        // 服务端偶尔给一个没前进的 cursor；宁可按已取条数自己走，也别拿旧游标反复问同一页。
        _previewCursor = page.Cursor > _previewCursor ? page.Cursor : _previewCursor + videos.Count;
        _previewHasMore = page.HasMore && videos.Count > 0;
        _previewsLoaded = true;
        _previewsFailed = false;

        RefreshPreviewTitle();
        return coverCorrected;
    }

    /// <summary>
    /// 这一发没读回来：只有一页都没铺过才把标题改成「无法读取作品」；续拉中途断了一页时
    /// 前面那些封面照常能翻。游标不回退、不把 HasMore 钉死，下次悬停/展开还能从断点接着拉。
    /// </summary>
    public void MarkPreviewPageFailed()
    {
        if (_previewPageCount == 0)
        {
            _previewsFailed = true;
        }

        RefreshPreviewTitle();
    }

    /// <summary>FlipView 换页：额外内容跟着换标题。</summary>
    public void SetPreviewIndex(int index)
    {
        _selectedPreviewIndex = Math.Max(0, index);
        RefreshPreviewTitle();
    }

    private void RefreshPreviewTitle()
    {
        string title;
        if (_previewsFailed)
        {
            title = "无法读取作品";
        }
        else if (_previews.Count == 0)
        {
            title = string.Empty;
        }
        else
        {
            int index = Math.Clamp(_selectedPreviewIndex, 0, _previews.Count - 1);
            title = _previews[index].Title;
            if (title.Length == 0)
            {
                title = _previewsLoaded ? "无标题" : "正在读取作品…";
            }
        }

        if (string.Equals(CurrentPreviewTitle, title, StringComparison.Ordinal))
        {
            return;
        }

        CurrentPreviewTitle = title;
        Notify(nameof(CurrentPreviewTitle));
    }

    private static string TitleOf(VideoCard card) => card.Desc.Length > 0 ? card.Desc : "无标题";

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static BitmapImage? Decode(string url)
    {
        return ImageDiskCache.Decode(url, CoverDecodeWidth);
    }
}

/// <summary>
/// 用户主页的数据面：一份资料 + 「作品」下的作品/合集/短剧三档 + 「喜欢」+ 本人页的「推荐」「收藏」「观看历史」，各自分页。
/// 一级切页签换的是账面与取数目标，二级切档同理；「推荐」只在本人页取（他人页照官方给不可见文案）。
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

    /// <summary>展卡 FlipView 尽力加载的封顶：按夹内条数定目标，条数与页数都兜住，别为 300 条的夹连发 30 页。</summary>
    private const int FolderPreviewMaxItems = 100;
    private const int FolderPreviewMaxPages = 10;

    /// <summary>全局出网闸：鼠标扫过一排夹会连着起好几条预取链，同时最多两夹在出网。</summary>
    private static readonly SemaphoreSlim FolderPreviewNetworkGate = new(2);

    /// <summary>收藏的合集/短剧两档官方页面实录 count=12（与主页那两档的 18 不同，端点也不是同一条）。</summary>
    private const int CollectionPageSize = 12;

    /// <summary>收藏音乐 <c>music/listcollection</c> 官方页面实录 count=20（实测回 8 条，账号本来就这么些）。</summary>
    private const int MusicPageSize = 20;

    private static readonly IReadOnlyDictionary<string, long> EmptyWatchedAt = new Dictionary<string, long>();

    /// <summary>「稍后再看」的观看进度文本（官方那行「已看81%」），没有就空表。</summary>
    private static readonly IReadOnlyDictionary<string, string> EmptyProgress = new Dictionary<string, string>();

    /// <summary>历史记录的已播毫秒（进页自动跳转），没有就空表。</summary>
    private static readonly IReadOnlyDictionary<string, long> EmptyPlayed = new Dictionary<string, long>();

    /// <summary>
    /// 每档最多留这么多行。虚拟化只省可视元素、不省行对象里的位图，滚几百条之后内存线性涨；
    /// 到顶就停止续页并在状态行说明——这是有意的上限，不是取不到。
    /// </summary>
    private const int MaxRows = 500;

    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private readonly FeedState _works = new("works");
    private readonly FeedState _likes = new("likes");

    /// <summary>本人主页「推荐」页签：2026-11-10 抓包确认走 familiar/recommend/feed，回包与作品档同形。</summary>
    private readonly FeedState _recommend = new("recommend");

    /// <summary>本人主页「稍后再看」：watchlater/list，游标是回包里的 offset（形如 1779639134848189）。</summary>
    private readonly FeedState _watchLater = new("watchLater");
    private readonly FeedState _history = new("history");
    private readonly FeedState _mix = new("mix");
    private readonly FeedState _series = new("series");

    /// <summary>「收藏 &gt; 视频」这一档的账（全账号收藏平铺，<c>aweme/listcollection</c>）。</summary>
    private readonly FeedState _favorite = new("favorite");

    /// <summary>「收藏 &gt; 收藏夹」格子的账：一发取全，Loaded 之后 HasMore 一直是 false（不参与续页）。</summary>
    private readonly FeedState _foldersState = new("folders");

    /// <summary>点开某个收藏夹后那一档的账（<c>collects/video/list</c>）。</summary>
    private readonly FeedState _folder = new("folder");

    /// <summary>「收藏 &gt; 音乐」（<c>music/listcollection</c>，回包 <c>mc_list</c>）。</summary>
    private readonly FeedState _favMusic = new("favMusic");

    /// <summary>「收藏 &gt; 合集」（<c>mix/listcollection</c>，回包 <c>mix_infos</c>，与主页合集同形）。</summary>
    private readonly FeedState _favMix = new("favMix");

    /// <summary>「收藏 &gt; 短剧」（<c>series/collections</c>，回包 <c>series_infos</c>）。</summary>
    private readonly FeedState _favSeries = new("favSeries");

    private readonly ObservableCollection<UserProfileCollectFolderRow> _folders = [];
    private UserFavoriteSection _favoriteSection = UserFavoriteSection.Folders;
    private CollectFolder? _openedFolder;
    private string _secUid = string.Empty;
    private UserProfile? _profile;

    /// <summary>这个人硬盘上那份快照（读完一直留在内存里：切页签时按档补铺，不必再读盘）。</summary>
    private ProfileSnapshot? _cache;

    // 头像/封面位图按 URL 缓存：这两个属性每轮 NotifyEverything 都被 x:Bind 重读一次
    // （CoverVisibility 原来还要再读一遍 CoverImage），而 getter 里每次都 new BitmapImage、
    // 封面按 1280 宽解码——进一次主页就是十来张封面的重复下载解码，卡顿主要出在这。
    // BitmapImage 有线程亲和，只能在 UI 线程建，所以这里只缓存、不往线程池挪。
    private BitmapImage? _avatarSource;
    private string _avatarSourceUrl = string.Empty;
    private BitmapImage? _coverSource;
    private string _coverSourceUrl = string.Empty;
    private UserProfileTab _tab = UserProfileTab.Works;
    private UserProfileSection _section = UserProfileSection.Posts;
    private IReadOnlyList<string> _months = [];
    private bool _loading;
    private bool _profileInFlight;
    private bool _selfMode;
    private bool _selfLoginRequired;
    private string _status = string.Empty;
    private int _gen;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// 作品 / 喜欢 / 观看历史 / 合集 / 短剧，再加收藏那一族（格子、夹内、视频、音乐、合集、短剧）——每档一份账
    /// （集合 + 游标 + 去重 + 是否已取过第一页）。
    /// 切页签只换账面、不重取：已加载的档切回来直接还原，行对象与位图都复用。
    /// </summary>
    private sealed class FeedState
    {
        public FeedState(string cacheKey) => CacheKey = cacheKey;

        /// <summary>硬盘缓存里的档名（works / likes / history / favorite / folders / folder:&lt;id&gt; / mix / series / favMusic / favMix / favSeries）。</summary>
        public string CacheKey { get; set; }

        public HashSet<string> Ids { get; } = new(StringComparer.Ordinal);

        public ObservableCollection<UserProfilePostRow> Posts { get; } = [];

        public ObservableCollection<UserProfileMixRow> Mixes { get; } = [];

        /// <summary>只有「收藏→音乐」那份额外用得到（音乐轨与视频卡/合集卡不同形）。</summary>
        public ObservableCollection<UserProfileMusicRow> Musics { get; } = [];

        public long Cursor { get; set; }

        public bool HasMore { get; set; } = true;

        public bool Loaded { get; set; }

        /// <summary>
        /// 这一档是"进页后台预取"填的，不是用户切过去时取的。切过去仍要拿服务端第一页校对一次
        /// （stale-while-revalidate）：预取只保证立刻有东西看，不保证那一刻之后一直新鲜。
        /// </summary>
        public bool Prefetched { get; set; }

        /// <summary>
        /// 这一档的第一屏是硬盘快照铺出来的占位。服务端第一页回来要整档重建，
        /// 不能沿用旧的行对象与游标；本次会话真取过的档（可能已翻到更深的页）则只补新条目。
        /// </summary>
        public bool FromCache { get; set; }

        /// <summary>换号/退出/重开主页时清回未加载态（集合清空、游标归零、去重表丢掉）。</summary>
        public void Reset()
        {
            Ids.Clear();
            Posts.Clear();
            Mixes.Clear();
            Musics.Clear();
            Cursor = 0;
            HasMore = true;
            Loaded = false;
            Prefetched = false;
            FromCache = false;
        }
    }

    private FeedState CurrentState => _tab switch
    {
        UserProfileTab.Recommend => _recommend,
        UserProfileTab.WatchLater => _watchLater,
        UserProfileTab.Likes => _likes,
        UserProfileTab.History => _history,
        UserProfileTab.Favorite when _favoriteSection == UserFavoriteSection.Videos => _favorite,
        UserProfileTab.Favorite when _favoriteSection == UserFavoriteSection.Music => _favMusic,
        UserProfileTab.Favorite when _favoriteSection == UserFavoriteSection.Compilation => _favMix,
        UserProfileTab.Favorite when _favoriteSection == UserFavoriteSection.Playlet => _favSeries,
        UserProfileTab.Favorite when _openedFolder is not null => _folder,
        UserProfileTab.Favorite => _foldersState,
        UserProfileTab.Works when _section == UserProfileSection.Series => _series,
        UserProfileTab.Works when _section == UserProfileSection.Mix => _mix,
        _ => _works,
    };

    /// <summary>当前档的作品列（作品、喜欢、历史、收藏的视频与夹内视频共用同一张卡模板）。</summary>
    public ObservableCollection<UserProfilePostRow> Posts => CurrentState.Posts;

    /// <summary>本地候选最多十二行：号上翻了几百条、又搜个「1」这种短词时，弹层不该长成一面墙。</summary>
    private const int ScopedHitCap = 12;

    /// <summary>
    /// 顶部搜索的本地命中（不联网）：把**所有已经加载过的账**翻一遍，不只当前页签那一本。
    ///
    /// 用户眼里的"主页内容"不分页签——站在「观看历史」档时也该搜得到「喜欢」里的东西；
    /// 早先只搜 <see cref="CurrentState"/>，于是切到历史档就变成"主页只能搜历史"。
    /// 没翻到过的页不在候选里，那是本地过滤的边界（不是漏搜）。
    ///
    /// 本人账号页现在不走这里了：那边回车进搜索页，作品/喜欢/收藏/观看历史四档把命中集中摆出来
    ///（本地那三档的料是 <see cref="SearchSnapshot"/>）。这里只剩他人主页在用。
    /// </summary>
    internal List<ScopedSearchHit> SearchLoaded(string query)
    {
        string word = (query ?? string.Empty).Trim();
        List<ScopedSearchHit> hits = [];
        if (word.Length == 0)
        {
            return hits;
        }

        HashSet<string> seen = new(StringComparer.Ordinal);
        void Add(string haystack, string title, string subtitle, object row, string id)
        {
            if (hits.Count >= ScopedHitCap)
            {
                return;
            }

            // 同一条视频可能同时出现在「作品」与「喜欢」两本账里，按 id 只留先到的那一份
            if (title.Length > 0 && (id.Length == 0 || seen.Add(id))
                && haystack.Contains(word, StringComparison.OrdinalIgnoreCase))
            {
                hits.Add(new ScopedSearchHit(title, subtitle, row));
            }
        }

        foreach (FeedState state in LoadedStates())
        {
            foreach (UserProfilePostRow row in state.Posts)
            {
                Add(row.Desc + " " + row.Card.Author, row.Desc,
                    JoinText(row.WatchedAtText, row.LikeText.Length > 0 ? row.LikeText + "赞" : string.Empty, row.PublishedText),
                    row, "p:" + row.Card.Id);
            }

            foreach (UserProfileMixRow row in state.Mixes)
            {
                Add(row.Name + " " + row.Desc, row.Name, JoinText(row.BadgeText, row.EpisodeText), row, "m:" + row.Id);
            }

            foreach (UserProfileMusicRow row in state.Musics)
            {
                Add(row.Title + " " + row.Author, row.Title, row.Author, row, "u:" + row.Id);
            }
        }

        foreach (UserProfileCollectFolderRow row in _folders)
        {
            Add(row.Name, row.Name, row.CountText, row, "f:" + row.Id);
        }

        return hits;
    }

    /// <summary>
    /// 带进搜索页的本地快照：只装**已经翻到过**的那三本视频账（作品 / 喜欢 / 收藏视频）。
    /// 搜索页的「作品」「喜欢」「收藏」三档就在这份快照里过滤——没有"按作者搜关键词"的端点，
    /// 边界就是这里的条数（没打开过的栏是空的，页面会把这句话写在头文案里）。
    /// </summary>
    internal ProfileSearchSnapshot SearchSnapshot() => new(
        [.. _works.Posts.Select(static r => r.Card)],
        [.. _likes.Posts.Select(static r => r.Card)],
        [.. _favorite.Posts.Select(static r => r.Card)]);

    /// <summary>面板那句「共 N 条」的 N：所有已加载账的行数合计（不是当前页签那一本）。</summary>
    internal int LoadedCount
    {
        get
        {
            int count = _folders.Count;
            foreach (FeedState state in LoadedStates())
            {
                count += state.Posts.Count + state.Mixes.Count + state.Musics.Count;
            }

            return count;
        }
    }

    private IEnumerable<FeedState> LoadedStates()
    {
        FeedState[] all =
        [
            _works, _likes, _history, _mix, _series, _favorite, _foldersState, _folder, _favMusic, _favMix, _favSeries,
        ];
        foreach (FeedState state in all)
        {
            if (state.Loaded)
            {
                yield return state;
            }
        }
    }

    private static string JoinText(params string[] parts) => string.Join(" · ", parts.Where(p => p.Length > 0));

    /// <summary>当前档的合集/短剧列。</summary>
    public ObservableCollection<UserProfileMixRow> Mixes => CurrentState.Mixes;

    /// <summary>「收藏 &gt; 音乐」那一档的卡列（音乐轨，别的档用不上，空表）。</summary>
    public ObservableCollection<UserProfileMusicRow> Musics => CurrentState.Musics;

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

    /// <summary>本人「账号」页不再摆页头主标题（左栏入口已经写着「账号」）；他人主页仍标「个人主页」。</summary>
    public Visibility PageTitleVisibility => _selfMode ? Visibility.Collapsed : Visibility.Visible;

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

    public ImageSource? AvatarImage => CachedImage(ref _avatarSource, ref _avatarSourceUrl, _profile?.Avatar, 224);

    public ImageSource? CoverImage => CachedImage(ref _coverSource, ref _coverSourceUrl, _profile?.Cover, 1280);

    /// <summary>判据看 URL 而不是判缓存：绑定的求值顺序不保证 CoverImage 先跑。</summary>
    public Visibility CoverVisibility => _profile is { Cover.Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;

    private static ImageSource? CachedImage(ref BitmapImage? cache, ref string cachedUrl, string? url, int decodeWidth)
    {
        if (string.IsNullOrEmpty(url))
        {
            cache = null;
            cachedUrl = string.Empty;
            return null;
        }

        if (!string.Equals(url, cachedUrl, StringComparison.Ordinal))
        {
            cachedUrl = url;
            cache = Decode(url, decodeWidth);
        }

        return cache;
    }

    public string Initials => Nickname.Length > 0 ? Nickname[..1] : "?";

    // ===== 关注（写链 2026-10-20 实测：POST commit/follow/user，form type=1|0&user_id=<数字 uid>）=====

    public bool IsFollowing => _profile is { FollowStatus: > 0 };

    /// <summary>
    /// 是不是自己的主页：是的话不摆关注按钮（关注自己必然失败）。
    /// 底部「账号」入口直接按本人模式加载（<see cref="_selfMode"/>）；从链接进来时按资料里的
    /// uid / sec_uid 与会话对一遍，任一命中都算本人。
    /// 2026-11-10 实测：会话罐里没有 sec_uid，<c>MySecUid</c> 恒为空串，所以补一条 uid 判据
    /// （<c>MyUid</c> 由 <c>RefreshLoginStateAsync</c> 正常填上）——否则从链接进自己的主页时，
    /// 「推荐 / 收藏 / 观看历史」会当成他人视角，连取数都不发。
    /// </summary>
    public bool IsSelf => _profile is not null
        && (_selfMode
            || (Douyin.Feed.MySecUid.Length > 0
                && string.Equals(_profile.SecUid, Douyin.Feed.MySecUid, StringComparison.Ordinal))
            || (Douyin.Feed.MyUid.Length > 0
                && string.Equals(_profile.Uid, Douyin.Feed.MyUid, StringComparison.Ordinal)));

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

        if (Douyin.Feed.LoginVerified != true)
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
            (ok, note) = await Task.Run(() => Douyin.Feed.FollowUserAsync(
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
            _profile = await Task.Run(() => Douyin.Feed.UserProfileOtherAsync(_secUid, CancellationToken.None));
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

    public bool IsWatchLaterTab => _tab == UserProfileTab.WatchLater;

    public bool IsFavoriteTab => _tab == UserProfileTab.Favorite;

    /// <summary>
    /// 「收藏」「观看历史」「稍后再看」都只在自己的页面上摆：读的是本账号的 <c>collects/*</c>、
    /// <c>history/read</c> 与 <c>watchlater/list</c>，官方他人主页也没有这三档。
    /// 本人模式（底部「账号」）先亮，按 uid/sec_uid 认出是自己后也亮。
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

    public Visibility ListAreaVisibility => IsWorksTab || IsRecommendTab || IsLikesTab || IsHistoryTab || IsWatchLaterTab || IsFavoriteTab
        ? Visibility.Visible
        : Visibility.Collapsed;

    /// <summary>「推荐」档的文案照官方原句：他人主页实测不发请求、直接给这一句；本人页则铺真实的视频列表。</summary>
    public string RecommendNotice => "推荐内容不可见";

    public Visibility RecommendNoticeVisibility =>
        IsRecommendTab && !(_selfMode || IsSelf) ? Visibility.Visible : Visibility.Collapsed;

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
        || _tab == UserProfileTab.Recommend
        || _tab == UserProfileTab.History
        || _tab == UserProfileTab.WatchLater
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
        : _tab == UserProfileTab.Recommend || _tab == UserProfileTab.Likes || _tab == UserProfileTab.History
          || _tab == UserProfileTab.WatchLater
          || _section == UserProfileSection.Posts
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>合集卡那张列表该不该摆：主页「作品→合集/短剧」，以及收藏→合集/短剧（回包同形，共用模板）。</summary>
    public Visibility MixViewVisibility => (IsWorksTab && _section != UserProfileSection.Posts)
        || (IsFavoriteTab && _favoriteSection is UserFavoriteSection.Compilation or UserFavoriteSection.Playlet)
        ? Visibility.Visible
        : Visibility.Collapsed;

    /// <summary>音乐卡那张列表只在「收藏 → 音乐」摆（别的档没这形）。</summary>
    public Visibility MusicViewVisibility => IsFavoriteTab && _favoriteSection == UserFavoriteSection.Music
        ? Visibility.Visible
        : Visibility.Collapsed;

    public bool HasMore => NeedsFetch && CurrentState.HasMore;

    public bool IsLoading => _loading;

    public Visibility LoadingVisibility => _loading ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 骨架屏的总闸：这一档本该摆卡、第一页却还没落地（资料先于卡在飞、或卡那发在路上），
    /// 列表区一片空白的那段用替身格子垫着。判据与 <see cref="EmptyHintText"/> 是一对——
    /// <c>state.Loaded</c> 一到就收（取回空档、出错都算"到过了"，剩下的话由那行空态接着说），
    /// 所以骨架屏只占"还没拿"那一段，不会把"没有"演成一直在等。
    /// </summary>
    private bool SkeletonPending => NeedsFetch && !_selfLoginRequired && ShowsCards && !CurrentState.Loaded && CurrentRowCount == 0;

    /// <summary>当下该摆的那张列表有几行：四种卡形各一本账，判空要按当下那张的账面来。</summary>
    private int CurrentRowCount => MusicViewVisibility == Visibility.Visible
        ? CurrentState.Musics.Count
        : MixViewVisibility == Visibility.Visible
            ? CurrentState.Mixes.Count
            : FolderGridVisibility == Visibility.Visible
                ? _folders.Count
                : CurrentState.Posts.Count;

    /// <summary>骨架层整体在不在（四种卡形共用一层，心跳因此只起停一次）。</summary>
    public Visibility SkeletonVisibility => SkeletonPending ? Visibility.Visible : Visibility.Collapsed;

    // 下面四档各对应列表里那一张真卡的形状，同一时刻只可能亮一档（判据直接抄真列表的互斥闸门）。
    public Visibility SkeletonPostVisibility =>
        SkeletonPending && PostsViewVisibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;

    public Visibility SkeletonMixVisibility =>
        SkeletonPending && MixViewVisibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;

    public Visibility SkeletonMusicVisibility =>
        SkeletonPending && MusicViewVisibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;

    public Visibility SkeletonFolderVisibility =>
        SkeletonPending && FolderGridVisibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 头部那一段空窗：资料那一发在飞、手上还什么都没有（本人页被登录闸挡着时不算在取）。
    /// 只看"在飞"不看"取到没取到"——出错时 <c>_profile</c> 仍是 null，但发已经落地，
    /// 替身当场收，剩下的由 <c>_status</c> 那行说，不会把"没读回来"演成一直在等。
    /// 缓存命中时 <c>_profile</c》已有值，替身来不及上屏（与列表骨架同一口径）。
    /// </summary>
    private bool ProfilePending => _profileInFlight && _profile is null && !_selfLoginRequired;

    /// <summary>头部的骨架屏替身层在不在。</summary>
    public Visibility ProfileHeaderSkeletonVisibility => ProfilePending ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>真资料卡与替身互斥：替身亮着时真卡收起，免得「正在读取主页…」那行与灰块同时出现。</summary>
    public Visibility ProfileCardVisibility => ProfilePending ? Visibility.Collapsed : Visibility.Visible;

    public string StatusText => _status;

    /// <summary>
    /// 当前档已经取回来、却一条都没有 → 列表区摆一行占位，把"为什么是空的"说清（文案照官方原句压成一行）。
    /// 做成派生属性而不是往 <c>_status</c> 里塞：切页签/换档时 _status 要在七八个地方归零，占位跟着账面走
    /// 才不会把上一档的空态说成这一档的。判据只看 <c>state.Loaded</c>（第一页真回来过）与 NeedsFetch
    /// （本来就不该取的档——他人视角的推荐、没公开的喜欢——不亮）：首帧在飞的时候 Loaded 还是 false，
    /// 所以那几种是"还没拿"，不是"没有"。
    /// </summary>
    public string EmptyHintText
    {
        get
        {
            FeedState state = CurrentState;
            if (!state.Loaded || !NeedsFetch)
            {
                return string.Empty;
            }

            bool folderGrid = _tab == UserProfileTab.Favorite
                && _favoriteSection == UserFavoriteSection.Folders
                && _openedFolder is null;
            int count = folderGrid
                ? _folders.Count
                : MusicViewVisibility == Visibility.Visible ? state.Musics.Count
                    : MixViewVisibility == Visibility.Visible ? state.Mixes.Count : state.Posts.Count;
            if (count > 0)
            {
                return string.Empty;
            }

            return _tab switch
            {
                UserProfileTab.Recommend => "暂无推荐内容",
                UserProfileTab.WatchLater => "还没有稍后再看 · 在视频右侧「稍后再看」里加进来",
                UserProfileTab.History => "暂无观看历史 · 看过的视频会按时间记在这里",
                UserProfileTab.Likes => _selfMode ? "喜欢列表暂时没有取到内容" : "没有公开的喜欢",
                UserProfileTab.Favorite => folderGrid
                    ? "还没有收藏夹 · 在视频页把它收进某个夹，这里就会出现"
                    : _openedFolder is not null
                        ? "这个收藏夹还没有取到作品"
                        : _favoriteSection switch
                        {
                            UserFavoriteSection.Music => "还没有收藏的音乐",
                            UserFavoriteSection.Compilation => "还没有收藏的合集",
                            UserFavoriteSection.Playlet => "还没有收藏的短剧",
                            _ => "还没有收藏的视频",
                        },
                _ => _section switch
                {
                    UserProfileSection.Series => "暂无内容 · 该账号还未发布过短剧哦～",
                    UserProfileSection.Mix => "暂无内容 · 该账号还未发布过合集哦～",
                    _ => "暂无内容 · 该账号还未发布过作品哦～",
                },
            };
        }
    }

    public Visibility EmptyHintVisibility => EmptyHintText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>作品回包自带的月份表（<c>time_list</c>，实测 "2026·10" 这样）。主页「日期筛选」的数据源，动作还没接。</summary>
    public IReadOnlyList<string> Months => _months;

    /// <summary>
    /// 进页面（他人视角）：先把硬盘上那份快照铺出来（资料 + 上次的作品）当占位，再向服务端校对
    /// ——资料整发重取，作品这一档以服务端第一页为准重建（旧行、旧游标都不留）。
    /// </summary>
    public async Task LoadAsync(string secUid)
    {
        _selfMode = false;
        Reset(secUid);
        int gen = _gen;

        string wanted = _secUid;
        ProfileSnapshot? cache = await Task.Run(() => Douyin.Feed.LoadProfileSnapshot(wanted));
        if (gen != _gen)
        {
            return;
        }

        if (cache is not null)
        {
            ApplyCache(cache);
            NotifyEverything();
        }

        await LoadProfileAsync(gen);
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
        _ = Heatmap.RefreshAsync();   // 读账本与建格子都在线程池，别卡住进页这一拍

        int gen = _gen;

        // 先用"这个 uid 上次本人是谁"把缓存铺出来，身份那一发在后台核对——不用等网络才见内容。
        // uid 还没认出来就不拿全局旧 self.json 赌：多账号下那很可能是上一个号的本人页。
        string knownUid = Douyin.Feed.MyUid;
        ProfileSnapshot? cache = await Task.Run(() => Douyin.Feed.LoadSelfSnapshot(knownUid));
        if (gen != _gen)
        {
            return;
        }

        if (cache is not null)
        {
            _secUid = cache.SecUid;
            ApplyCache(cache);
            NotifyEverything();
        }

        string secUid;
        try
        {
            secUid = await Task.Run(() => Douyin.Feed.EnsureMyIdentityAsync(CancellationToken.None));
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
        // 换号时这一步会把旧账落盘（逐条 AES-GCM 封装 + 写 JSON），所以扔线程池，别在 UI 线程上做。
        await Task.Run(Douyin.Feed.SyncUsageAccount);

        if (gen != _gen)
        {
            return;   // 身份还没回来又换页了，这一发作废
        }

        _ = Heatmap.RefreshAsync();   // 归属刚对齐：重算一次，别拿上一个号的热力图顶上

        if (secUid.Length == 0)
        {
            // 真登录过（服务端说过 true）却拿不到身份，多半是这一发没回来：别误报成"没登录"去弹登录框
            bool verified = Douyin.Feed.LoginVerified == true;
            _selfLoginRequired = !verified;
            _status = verified
                ? "自己的账号身份没取回来，稍后再试"
                : "还没有登录，登录后才能查看自己的主页";
            NotifyEverything();
            return;
        }

        if (!string.Equals(secUid, _secUid, StringComparison.Ordinal))
        {
            // 缓存铺的是上一个号（或压根没铺）：换成本号那本重来，别把别人的列表当自己的。
            _secUid = secUid;
            Reset(secUid);
            gen = _gen;
            ProfileSnapshot? own = await Task.Run(() => Douyin.Feed.LoadProfileSnapshot(secUid));
            if (gen != _gen)
            {
                return;
            }

            if (own is not null)
            {
                ApplyCache(own);
                NotifyEverything();
            }
        }
        else
        {
            _secUid = secUid;
        }

        string ownUid = Douyin.Feed.MyUid;
        if (ownUid.Length > 0 && cache?.SecUid != secUid)
        {
            _ = Task.Run(() => Douyin.Feed.SaveSelfSecUid(ownUid, secUid));
        }

        await LoadProfileAsync(gen);
    }

    /// <summary>回到已加载的主页：资料重取一发，当前档只补第一页里没见过的条目，已翻的页与游标不动
    /// （本次会话真取过的档不重建；进页时那种盘上占位才整档重建）。</summary>
    public Task RefreshAsync() => _secUid.Length == 0 ? Task.CompletedTask : LoadProfileAsync(_gen);

    /// <summary>回到本人主页/主题变化时只重算本机使用热力图，不碰已加载的主页数据。</summary>
    public void RefreshUsageHeatmap() => _ = Heatmap.RefreshAsync();

    /// <summary>
    /// 把硬盘快照铺到当前档：资料先顶上，当前档的行直接进场（封面走本地图缓存，文字与骨架立刻在）。
    /// 只铺"还没加载过"的档——已经翻了更深的页就别拿旧快照盖回去。
    /// 铺出来的这一屏标 <c>FromCache</c>，LoadProfileAsync 收尾会拿服务端第一页把它整档重建。
    /// </summary>
    private void ApplyCache(ProfileSnapshot cache)
    {
        _cache = cache;
        if (cache.Profile is not null)
        {
            _profile = cache.Profile;
        }

        HydrateFromCache(CurrentState);
    }

    /// <summary>
    /// 这一档的卡面要不要摆作者行：内容来自**不同作者**的档才摆——推荐 / 稍后再看 / 喜欢 /
    /// 观看历史 / 收藏的视频 / 某个收藏夹内的视频（后两者同一个模板，一并摆，
    /// 免得从「收藏」点进夹子那一屏又变回没有作者的样子）。作品档从头到尾都是页主本人，
    /// 写作者是废话还白占一行；同一档里要么全摆要么全不摆，这样 UniformGridLayout 量出来的格高才齐。
    /// </summary>
    private bool ShowsAuthorRow(FeedState state) =>
        ReferenceEquals(state, _recommend)
        || ReferenceEquals(state, _watchLater)
        || ReferenceEquals(state, _likes)
        || ReferenceEquals(state, _history)
        || ReferenceEquals(state, _favorite)
        || ReferenceEquals(state, _folder);

    private bool HydrateFromCache(FeedState state)
    {
        if (state.Loaded || state.CacheKey.Length == 0 || _cache is null
            || !_cache.States.TryGetValue(state.CacheKey, out FeedSnapshot? snap))
        {
            return false;
        }

        // 混作者的档（推荐 / 稍后再看 / 喜欢 / 观看历史）卡面要摆作者行（同一档每张卡都摆，格高才齐）
        bool showAuthor = ShowsAuthorRow(state);
        foreach (VideoCard card in snap.Cards)
        {
            if (card.Id.Length == 0 || !state.Ids.Add(card.Id))
            {
                continue;
            }

            state.Posts.Add(new UserProfilePostRow(card, snap.WatchedAt.GetValueOrDefault(card.Id), string.Empty, showAuthor));
        }

        foreach (MixCard mix in snap.Mixes)
        {
            if (mix.Id.Length == 0 || !state.Ids.Add(mix.Id))
            {
                continue;
            }

            state.Mixes.Add(new UserProfileMixRow(mix));
        }

        foreach (SeriesCard one in snap.Series)
        {
            if (one.Id.Length == 0 || !state.Ids.Add(one.Id))
            {
                continue;
            }

            state.Mixes.Add(new UserProfileMixRow(one));
        }

        foreach (MusicCard music in snap.Musics)
        {
            if (music.Id.Length == 0 || !state.Ids.Add(music.Id))
            {
                continue;
            }

            state.Musics.Add(new UserProfileMusicRow(music));
        }

        if (ReferenceEquals(state, _foldersState))
        {
            _folders.Clear();
            foreach (CollectFolder folder in snap.Folders)
            {
                if (folder.Id.Length == 0 || !state.Ids.Add(folder.Id))
                {
                    continue;
                }

                _folders.Add(new UserProfileCollectFolderRow(folder));
            }
        }

        if (ReferenceEquals(state, _works) && snap.Months.Count > 0)
        {
            _months = [.. snap.Months];
        }

        state.Cursor = snap.Cursor;
        state.HasMore = snap.HasMore;
        state.Loaded = true;
        state.FromCache = true;
        return true;
    }

    /// <summary>
    /// 把已加载的各档连同资料写成快照。超过上限的档不存（截断会跟游标对不上，留下看不到的空洞）。
    /// 组装必须在 UI 线程（要读绑定集合），序列化与写盘在线程池。
    /// </summary>
    private void SaveCache()
    {
        if (_secUid.Length == 0)
        {
            return;
        }

        ProfileSnapshot file = BuildCacheFile();
        _ = Task.Run(() => Douyin.Feed.SaveProfileSnapshot(file));
    }

    private ProfileSnapshot BuildCacheFile()
    {
        var file = new ProfileSnapshot { SecUid = _secUid, Profile = _profile };
        foreach (FeedState state in AllStates())
        {
            if (!state.Loaded || state.CacheKey.Length == 0)
            {
                continue;
            }

            int rows = state.Posts.Count + state.Mixes.Count + state.Musics.Count;
            if (ReferenceEquals(state, _foldersState))
            {
                rows = _folders.Count;
            }

            if (rows > Douyin.Feed.MaxProfileCacheRows)
            {
                continue;   // 超上限的档宁可下次重取（行数与游标配套，截断会留下看不见的空洞）
            }

            // 空档也要写一份：服务端刚确认过这一档是空的。不写的话 ProfileCache.Save 会把盘上
            // 那份旧账 merge 回来，下次进页又把已经删掉的观看历史/喜欢铺出来。

            var snap = new FeedSnapshot { Cursor = state.Cursor, HasMore = state.HasMore };
            snap.Cards.AddRange(state.Posts.Select(static r => r.Card));
            foreach (UserProfilePostRow row in state.Posts)
            {
                if (row.WatchedAtMs > 0)
                {
                    snap.WatchedAt[row.Id] = row.WatchedAtMs;
                }
            }

            snap.Mixes.AddRange(state.Mixes.Select(static r => r.MixSource).OfType<MixCard>());
            snap.Series.AddRange(state.Mixes.Select(static r => r.SeriesSource).OfType<SeriesCard>());
            snap.Musics.AddRange(state.Musics.Select(static r => r.Music));
            if (ReferenceEquals(state, _foldersState))
            {
                // 展卡预取会以「夹内第一条作品」纠正卡面封面（collects_cover 常滞后）。
                // 落盘时把这个纠正写回 CollectFolder.Cover：直接存 r.Folder 的话，下次启动
                // HydrateFromCache 又用旧封面建行，FlipView 第一格就会退回错的那张图。
                snap.Folders.AddRange(_folders.Select(static r =>
                    r.CoverUrl.Length > 0
                    && !string.Equals(r.Folder.Cover, r.CoverUrl, StringComparison.Ordinal)
                        ? r.Folder with { Cover = r.CoverUrl }
                        : r.Folder));
            }

            if (ReferenceEquals(state, _works))
            {
                snap.Months.AddRange(_months);
            }

            file.States[state.CacheKey] = snap;
        }

        return file;
    }

    private IEnumerable<FeedState> AllStates()
    {
        yield return _works;
        yield return _recommend;
        yield return _watchLater;
        yield return _likes;
        yield return _history;
        yield return _mix;
        yield return _series;
        yield return _favorite;
        yield return _foldersState;
        yield return _folder;
        yield return _favMusic;
        yield return _favMix;
        yield return _favSeries;
    }

    /// <summary>把各档账面与头部整体清回未加载态；他人/本人都从这里起步，免得两套重置逻辑漂移。</summary>
    private void Reset(string secUid)
    {
        _secUid = secUid.Trim();
        _gen++;
        _profile = null;
        _cache = null;
        _folder.CacheKey = "folder";
        _tab = UserProfileTab.Works;
        _section = UserProfileSection.Posts;
        _favoriteSection = UserFavoriteSection.Folders;
        _openedFolder = null;
        _months = [];
        _selfLoginRequired = false;
        foreach (FeedState state in new[]
        {
            _works, _recommend, _watchLater, _likes, _history, _favorite, _foldersState, _folder, _mix, _series,
            _favMusic, _favMix, _favSeries,
        })
        {
            state.Reset();
        }

        _folders.Clear();
        _status = string.Empty;
        NotifyEverything();
    }

    /// <summary>换一级页签：推荐档在他人视角只摆不可见文案（不取数），本人视角与其余档一样
    /// 先吃硬盘快照当占位，再取服务端第一页校对重建。</summary>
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
        return EnsureFeedAsync();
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
        return EnsureFeedAsync();
    }

    /// <summary>滚到底续页：按当前档的游标往前。</summary>
    public Task LoadMoreAsync() => NeedsFetch && HasMore && !_loading ? LoadNextPageAsync(_gen) : Task.CompletedTask;

    /// <summary>
    /// 「收藏」下的二级页签（五档各有一份账）：切回已加载的档不重取。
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
        return EnsureFeedAsync();
    }

    /// <summary>
    /// 点开一个收藏夹：优先复用展卡预取已经读回来的原始卡片 —— 首屏一帧就有内容，
    /// 游标直接落在预取断点上，前 N 页不必重发。这批是本次会话刚从服务端读的，
    /// 不像硬盘快照那样还要再拿第一页校对重建。
    /// </summary>
    public Task OpenFolderAsync(UserProfileCollectFolderRow row)
    {
        // 让展卡那条续拉链停手：接下来由夹内列表从同一断点继续往下翻，两路不许同时问同一批页。
        row.SuspendPreviews();
        string key = "folder:" + row.Folder.Id;

        // 本次会话已经把这个夹取过（可能还翻到更深页）：账面原样复用，一发都不用发。
        if (string.Equals(_folder.CacheKey, key, StringComparison.Ordinal)
            && _folder.Loaded && !_folder.FromCache)
        {
            _openedFolder = row.Folder;
            _favoriteSection = UserFavoriteSection.Folders;
            _gen++;
            _status = string.Empty;
            _loading = false;
            NotifyEverything();
            return Task.CompletedTask;
        }

        _openedFolder = row.Folder;
        _favoriteSection = UserFavoriteSection.Folders;
        _folder.CacheKey = key;
        _folder.Reset();
        _gen++;
        _status = string.Empty;
        _loading = false;

        (VideoCard[] cards, long cursor, bool hasMore) = row.TakePreviewSnapshot();
        bool seeded = cards.Length > 0 && SeedFolderFromPreviews(_folder, cards, cursor, hasMore);
        bool hydrated = !seeded && HydrateFromCache(_folder);
        NotifyEverything();

        if (seeded)
        {
            MfLog.Write("profile: 夹内列表复用展卡预取 " + cards.Length + " 条 · 断点 "
                + _folder.Cursor + " · 还有 " + _folder.HasMore);

            // 预取已经读到头：首屏就是全部，一发都不发，只把这份账面落盘。
            if (!_folder.HasMore)
            {
                SaveCache();
                return Task.CompletedTask;
            }

            // topRefresh=false → requestCursor 取 state.Cursor（预取断点），只补更深页。
            return LoadNextPageAsync(_gen, topRefresh: false, rebuild: false);
        }

        return LoadNextPageAsync(_gen, topRefresh: hydrated, rebuild: hydrated);
    }

    /// <summary>
    /// 把展卡预取读回来的原始 VideoCard 铺进夹内列表这一档。行构造与 HydrateFromCache 同一套
    /// （含作者行口径），但数据不是盘上的旧占位：标成 Loaded / 非 FromCache，游标用预取断点而不是 0。
    /// </summary>
    private bool SeedFolderFromPreviews(FeedState state, IReadOnlyList<VideoCard> cards, long cursor, bool hasMore)
    {
        bool showAuthor = ShowsAuthorRow(state);
        foreach (VideoCard card in cards)
        {
            if (state.Posts.Count >= MaxRows)
            {
                break;
            }

            if (card.Id.Length == 0 || !state.Ids.Add(card.Id))
            {
                continue;
            }

            state.Posts.Add(new UserProfilePostRow(card, 0, string.Empty, showAuthor));
        }

        // 服务端偶尔不给 cursor：按已铺条数兜住，免得下一发又从 0 问起。
        state.Cursor = cursor > 0 ? cursor : state.Posts.Count;
        state.HasMore = hasMore && state.Posts.Count > 0 && state.Posts.Count < MaxRows;
        state.Loaded = true;
        state.Prefetched = false;
        state.FromCache = false;
        return state.Posts.Count > 0;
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

    /// <summary>当前档要不要真去取数（推荐与历史、收藏都只读自己的；喜欢只在公开时取）。</summary>
    private bool NeedsFetch => _tab switch
    {
        UserProfileTab.Recommend => _selfMode || IsSelf,
        UserProfileTab.Likes => _profile?.ShowFavoriteList == true,
        UserProfileTab.History => _selfMode || IsSelf,
        UserProfileTab.WatchLater => _selfMode || IsSelf,
        UserProfileTab.Favorite => _selfMode || IsSelf,
        _ => true,
    };

    /// <summary>
    /// 切到某一档：没加载过就先吃硬盘快照；吃过快照的、或进页后台预取填过的，
    /// 都再向服务端取一次第一页来校对重建（见 <see cref="LoadNextPageAsync"/> 的 topRefresh）。
    /// 只有本次会话真校对过的档，切回来才直接还原。资料还没回来时先不动——LoadProfileAsync 收尾会按当前档取。
    /// </summary>
    private Task EnsureFeedAsync()
    {
        if (!NeedsFetch)
        {
            return Task.CompletedTask;
        }

        FeedState state = CurrentState;
        if (state.Loaded && !state.Prefetched)
        {
            return Task.CompletedTask;
        }

        bool hydrated = HydrateFromCache(state);
        if (hydrated)
        {
            NotifyEverything();
        }

        if (_profile is null)
        {
            return Task.CompletedTask;
        }

        // 盘上那份与预取那份都只是占位：服务端第一页回来要以它为准把这一档换掉。
        bool rebuild = hydrated || state.Prefetched;
        return LoadNextPageAsync(_gen, topRefresh: hydrated || state.Prefetched, rebuild: rebuild);
    }

    private async Task LoadProfileAsync(int gen)
    {
        UserProfile? profile = null;
        string error = string.Empty;
        // 头部骨架屏的"在飞"窗口只圈资料这一发：成败都收（见 ProfilePending），
        // 后面取列表那段归列表那层的骨架屏管，两层各说各的空窗。
        _profileInFlight = true;
        NotifyProfilePending();
        try
        {
            profile = await Task.Run(() => Douyin.Feed.UserProfileOtherAsync(_secUid, CancellationToken.None));
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            _profileInFlight = false;
            NotifyProfilePending();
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
        if (CurrentState.Loaded)
        {
            // 盘上快照铺出来的那一屏只是占位：服务端第一页回来整档重建（旧行、旧游标都不留）；
            // 本次会话真取过的档（RefreshAsync 回来、可能已翻到更深页）沿用原口径，只补新条目且不动游标。
            await LoadNextPageAsync(gen, topRefresh: true, rebuild: CurrentState.FromCache);
        }
        else if (NeedsFetch)
        {
            await LoadNextPageAsync(gen);
        }
        else
        {
            SaveCache();   // 这一档不取数（他人视角的推荐 / 未公开的喜欢）：至少把资料存下来
        }

        // 当前档落地之后再补另外两档：别跟首屏抢那把取数锁，也别在进页那一刻叠三发请求。
        _ = PrefetchOtherTabsAsync(gen);
    }

    /// <summary>
    /// 进页顺手把「喜欢」与「收藏夹」的第一页也取回来（作品那一档进页本来就取，不用补）。
    ///
    /// 只写各自的账、不动当前界面：用户还在作品档时不会触发任何通知；切过去先看到预取的内容，
    /// 同时 <see cref="EnsureFeedAsync"/> 还会再取一次第一页校对重建（档上挂 <c>Prefetched</c> 标记）。
    /// 取不到就算了——切过去时那一发本来就会重试，预取失败不该在状态栏留一行报错。
    /// </summary>
    private async Task PrefetchOtherTabsAsync(int gen)
    {
        if (!ProfilePrefetch.Enabled)
        {
            return;
        }

        // 让首屏那一帧先落定：骨架收灯、封面开始解，再排在后面发。
        await Task.Delay(600);
        if (gen != _gen)
        {
            return;
        }

        await PrefetchLikesAsync(gen);
        if (gen != _gen)
        {
            return;
        }

        await PrefetchFoldersAsync(gen);
    }

    /// <summary>「喜欢」第一页：只有公开时才取（与 <see cref="NeedsFetch"/> 同一判据）。</summary>
    private async Task PrefetchLikesAsync(int gen)
    {
        if (_likes.Loaded || _secUid.Length == 0 || _profile?.ShowFavoriteList != true)
        {
            return;
        }

        UserPostPage page;
        try
        {
            page = await Task.Run(() => Douyin.Feed.UserFavoritesAsync(
                _secUid, 0, PageSize, CancellationToken.None));
        }
        catch
        {
            return;
        }

        if (gen != _gen || _likes.Loaded)
        {
            return;   // 预取在飞时用户已经切过来自己取了一发：以那一发为准
        }

        FeedState state = _likes;
        int insertAt = 0;
        foreach (VideoCard card in page.Items)
        {
            if (state.Posts.Count >= MaxRows)
            {
                break;
            }

            if (card.Id.Length == 0 || !state.Ids.Add(card.Id))
            {
                continue;
            }

            state.Posts.Insert(insertAt++, new UserProfilePostRow(card));
        }

        state.Cursor = page.MaxCursor;
        state.HasMore = page.HasMore && page.Items.Count > 0 && state.Posts.Count < MaxRows;
        state.Loaded = true;
        state.Prefetched = true;
        SaveCache();
    }

    /// <summary>「收藏夹」格子：只有本人视角才有这一档（他人主页不显示）。</summary>
    private async Task PrefetchFoldersAsync(int gen)
    {
        if (_foldersState.Loaded || _secUid.Length == 0 || !(_selfMode || IsSelf))
        {
            return;
        }

        IReadOnlyList<CollectFolder> folders;
        try
        {
            folders = await Task.Run(() => Douyin.Feed.CollectsFoldersAsync(false, CancellationToken.None));
        }
        catch
        {
            return;
        }

        if (gen != _gen || _foldersState.Loaded)
        {
            return;
        }

        foreach (CollectFolder one in folders)
        {
            if (one.Id.Length == 0 || !_foldersState.Ids.Add(one.Id))
            {
                continue;
            }

            _folders.Add(new UserProfileCollectFolderRow(one));
        }

        // 这一族一发取全、不分页（与 LoadCollectFoldersAsync 同口径）。
        _foldersState.Loaded = true;
        _foldersState.Prefetched = true;
        _foldersState.HasMore = false;
        SaveCache();
    }

    /// <summary>
    /// 取一页。默认从这一档的游标往后接；<paramref name="topRefresh"/>＝取第一页（cursor 0）。
    /// <paramref name="rebuild"/>＝这一档的第一屏是缓存/预取的占位，服务端回包一到就整档重建
    /// （行、去重表、游标、HasMore 全按这一发重设）；false 时沿用"只补没见过的条目、不动游标与已翻的页"。
    /// </summary>
    private async Task LoadNextPageAsync(int gen, bool topRefresh = false, bool rebuild = false)
    {
        bool rebuildNow = rebuild && topRefresh;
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
            long requestCursor = topRefresh ? 0 : state.Cursor;

            // 收藏夹格子：collects/list 一发取全（NativeFeed 内部已把 5 页翻完并缓存），不参与续页
            if (_tab == UserProfileTab.Favorite && _favoriteSection == UserFavoriteSection.Folders && _openedFolder is null)
            {
                await LoadCollectFoldersAsync(state, gen, force: topRefresh);
                return;
            }

            bool favMixSection = IsFavoriteTab
                && _favoriteSection is UserFavoriteSection.Compilation or UserFavoriteSection.Playlet;
            bool musicMode = IsFavoriteTab && _favoriteSection == UserFavoriteSection.Music;
            bool mixMode = (_tab == UserProfileTab.Works && _section != UserProfileSection.Posts) || favMixSection;
            IReadOnlyList<VideoCard> cards = [];
            IReadOnlyDictionary<string, long> watchedAt = EmptyWatchedAt;
            IReadOnlyDictionary<string, string> progress = EmptyProgress;
            IReadOnlyDictionary<string, long> playedMs = EmptyPlayed;
            IReadOnlyList<MixCard> mixes = [];
            IReadOnlyList<SeriesCard> series = [];
            IReadOnlyList<MusicCard> musics = [];
            long nextCursor = 0;
            bool nextHasMore = false;
            IReadOnlyList<string> months = [];
            string error = string.Empty;
            try
            {
                if (musicMode)
                {
                    MusicPage page = await Task.Run(() => Douyin.Feed.FavoriteMusicsAsync(
                        requestCursor, MusicPageSize, CancellationToken.None));
                    musics = page.Items;
                    nextCursor = page.Cursor;
                    nextHasMore = page.HasMore;
                }
                else if (mixMode)
                {
                    // 主页那两档带 sec_user_id、走 mix/list 与 series/list；收藏那两档不带、走 mix/listcollection
                    // 与 series/collections。count 也不同（官方 12 对 18），回包数组键同形所以一份解析、一张卡模板。
                    MixListPage page = favMixSection
                        ? await Task.Run(() => Douyin.Feed.FavoriteMixPageAsync(
                            _favoriteSection == UserFavoriteSection.Playlet ? "series" : "mix",
                            requestCursor, CollectionPageSize, CancellationToken.None))
                        : await Task.Run(() => Douyin.Feed.UserMixPageAsync(
                            _section == UserProfileSection.Series ? "series" : "mix",
                            _secUid, requestCursor, PageSize, CancellationToken.None));
                    mixes = page.Mixes;
                    series = page.Series;
                    nextCursor = page.Cursor;
                    nextHasMore = page.HasMore;
                }
                else if (_tab == UserProfileTab.Recommend)
                {
                    // 本人主页「推荐」：familiar/recommend/feed，max_cursor 按条数累加（0→18→36），
                    // 回包与作品档同形，卡片直接进 state.Posts。
                    UserPostPage page = await Task.Run(() => Douyin.Feed.ProfileRecommendAsync(
                        _secUid, requestCursor, PageSize, CancellationToken.None));
                    cards = page.Items;
                    nextCursor = page.MaxCursor;
                    nextHasMore = page.HasMore;
                }
                else if (_tab == UserProfileTab.Likes)
                {
                    UserPostPage page = await Task.Run(() => Douyin.Feed.UserFavoritesAsync(
                        _secUid, requestCursor, PageSize, CancellationToken.None));
                    cards = page.Items;
                    nextCursor = page.MaxCursor;
                    nextHasMore = page.HasMore;
                }
                else if (_tab == UserProfileTab.WatchLater)
                {
                    // 官方这条没有 count，一页几条第几页由服务端定；游标是回包里的 offset
                    // （形如 1779639134848189，与条目 watch_later_info.add_timestamp 同量级）。
                    WatchLaterPage page = await Task.Run(() => Douyin.Feed.WatchLaterPageAsync(
                        requestCursor, CancellationToken.None));
                    cards = page.Items;
                    progress = page.Progress;
                    // 从这一页点开的视频，舞台按钮一上来就应该亮（跨舞台的会话账）。
                    Views.VideoPage.MarkWatchLaterInSession(cards.Select(static c => c.Id));
                    nextCursor = page.Cursor;
                    nextHasMore = page.HasMore;
                }
                else if (_tab == UserProfileTab.History)
                {
                    // 历史接口一页最多 20 条（count=50 回空页），别跟作品一样用 18。
                    // 关键词搜索不在这条链上：它走顶部搜索框的「观看历史」档（home/search/item）。
                    WatchHistoryPage page = await Task.Run(() => Douyin.Feed.HistoryPageAsync(
                        requestCursor, HistoryPageSize, CancellationToken.None));
                    cards = page.Items;
                    watchedAt = page.WatchedAt;
                    progress = page.Progress;
                    playedMs = page.PlayedMs;
                    nextCursor = page.MaxCursor;
                    nextHasMore = page.HasMore;
                }
                else if (_tab == UserProfileTab.Favorite)
                {
                    // 点开夹就走 collects/video/list（游标是已取条数 0/10/20…），
                    // 「视频」档走 aweme/listcollection（游标是时间戳形态），两档都原样回传上一页给的 cursor。
                    string folderId = _openedFolder?.Id ?? string.Empty;
                    CollectedPage page = await Task.Run(() => folderId.Length > 0
                        ? Douyin.Feed.CollectsVideosAsync(folderId, requestCursor, FavoritePageSize, CancellationToken.None)
                        : Douyin.Feed.CollectedVideosAsync(requestCursor, FavoritePageSize, CancellationToken.None));
                    cards = page.Items;
                    nextCursor = page.Cursor;
                    nextHasMore = page.HasMore;
                }
                else
                {
                    // 本人视角要走网页版「我」的那套页面参数（from_user_page=0），私密作品才会一起回来；
                    // 他人视角仍用 from_user_page=1，免得把"私密作品不可见"的边界混掉。
                    bool fromSelf = _selfMode || IsSelf;
                    UserPostPage page = await Task.Run(() => Douyin.Feed.UserPostsAsync(
                        _secUid, requestCursor, PageSize, CancellationToken.None, fromSelf));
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

            // 缓存/预取铺出来的那一屏只是占位：服务端第一页回来就以它为准**重建这一档**。
            // 早先只补"没见过的 id"，旧行于是攥着过期的点赞数、封面与「看过 · …」时间不走，
            // 服务端已经删掉的条目（取消喜欢、删观看历史）也不会消失——第一页等于白取。
            // 重建会丢掉已翻的更深页：进页/切档本就是回到第一页的语义，游标按这一发的回包重设。
            // 取数失败时不进这里（上面已经 return），旧内容继续摆在屏幕上，由状态栏说明原因。
            if (rebuildNow)
            {
                state.Reset();
                if (ReferenceEquals(state, _foldersState))
                {
                    _folders.Clear();
                }

                if (ReferenceEquals(state, _works))
                {
                    _months = [];
                }
            }

            if (musicMode)
            {
                int added = 0;
                int insertAt = 0;
                foreach (MusicCard one in musics)
                {
                    if (state.Musics.Count >= MaxRows)
                    {
                        break;
                    }

                    if (one.Id.Length == 0)
                    {
                        continue;
                    }

                    if (!state.Ids.Add(one.Id))
                    {
                        // 这一行已经在（多来自硬盘缓存）：行不重换，只把当时没取到的音频直链补上。
                        // 不补的话旧行会一直空着 Play，刷新多少次都还是「读不到音频」。
                        if (one.Play.Length > 0)
                        {
                            UserProfileMusicRow? dup = state.Musics.FirstOrDefault(
                                r => string.Equals(r.Id, one.Id, StringComparison.Ordinal));
                            dup?.SetPlay(one.Play);
                        }

                        continue;
                    }

                    var row = new UserProfileMusicRow(one);
                    if (topRefresh)
                    {
                        state.Musics.Insert(insertAt++, row);
                    }
                    else
                    {
                        state.Musics.Add(row);
                    }

                    added++;
                }

                // 重建/续页都按这一发的回包重设游标；只有"topRefresh 但不重建"才沿用旧游标
                // （那种情况下列表里还有已翻的更深页，游标得留着）。
                // 续页判据用「这一发真加进了行」而不是回包条数：这档的游标形态没像作品那样确认可推进，
                // 万一它每次都回同一批，去重后加不进新行就该就地收住，而不是让滚到底一直空转重发。
                if (rebuildNow || !topRefresh)
                {
                    state.Cursor = nextCursor;
                    state.HasMore = nextHasMore && added > 0 && state.Musics.Count < MaxRows;
                }
            }
            else if (mixMode)
            {
                int insertAt = 0;
                foreach (MixCard mix in mixes)
                {
                    if (state.Mixes.Count >= MaxRows)
                    {
                        break;
                    }

                    if (mix.Id.Length == 0 || !state.Ids.Add(mix.Id))
                    {
                        continue;
                    }

                    var row = new UserProfileMixRow(mix);
                    if (topRefresh)
                    {
                        state.Mixes.Insert(insertAt++, row);
                    }
                    else
                    {
                        state.Mixes.Add(row);
                    }
                }

                foreach (SeriesCard one in series)
                {
                    if (state.Mixes.Count >= MaxRows)
                    {
                        break;
                    }

                    if (one.Id.Length == 0 || !state.Ids.Add(one.Id))
                    {
                        continue;
                    }

                    var row = new UserProfileMixRow(one);
                    if (topRefresh)
                    {
                        state.Mixes.Insert(insertAt++, row);
                    }
                    else
                    {
                        state.Mixes.Add(row);
                    }
                }

                if (rebuildNow || !topRefresh)
                {
                    state.Cursor = nextCursor;
                    state.HasMore = nextHasMore && (mixes.Count > 0 || series.Count > 0) && state.Mixes.Count < MaxRows;
                }
            }
            else
            {
                int insertAt = 0;
                bool showAuthor = ShowsAuthorRow(state);
                foreach (VideoCard card in cards)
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
                    string note = progress.TryGetValue(card.Id, out string? rate) ? rate : string.Empty;
                    long played = playedMs.TryGetValue(card.Id, out long pm) ? pm : 0;
                    var row = new UserProfilePostRow(card, watched, note, showAuthor, played);
                    if (topRefresh)
                    {
                        state.Posts.Insert(insertAt++, row);
                    }
                    else
                    {
                        state.Posts.Add(row);
                    }
                }

                if (rebuildNow || !topRefresh)
                {
                    state.Cursor = nextCursor;
                    state.HasMore = nextHasMore && cards.Count > 0 && state.Posts.Count < MaxRows;
                }

                if (months.Count > 0)
                {
                    _months = months;
                }
            }

            state.Loaded = true;
            state.Prefetched = false;   // 校对过一次就是"真取过"，切回来不再重复出网
            // 这一发已经落地：盘上那份占位不再算数。留着 true 的话，下次 RefreshAsync 又会整档重建，
            // 把本次会话翻到的更深页（与滚动位置）白白丢掉。
            state.FromCache = false;
            bool capped = (musicMode ? state.Musics.Count : mixMode ? state.Mixes.Count : state.Posts.Count) >= MaxRows;
            // 空档不在这里说话：走 EmptyHintText 那行占位（跟着账面派生），这一行只报上限与错误。
            _status = capped ? "只显示最近 " + MaxRows + " 条（再多会一直往内存里堆）" : string.Empty;

            SaveCache();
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
    private async Task LoadCollectFoldersAsync(FeedState state, int gen, bool force)
    {
        IReadOnlyList<CollectFolder> folders = [];
        string error = string.Empty;
        try
        {
            folders = await Task.Run(() => Douyin.Feed.CollectsFoldersAsync(force, CancellationToken.None));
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
        state.Prefetched = false;   // 校对过（或第一次取过）这一档，切回来不再重复出网
        state.FromCache = false;    // 这一发已经是服务端的账，不再是盘上那份占位
        state.HasMore = false;
        if (error.Length > 0)
        {
            _status = "收藏夹没读回来：" + error;
            NotifyEverything();
            return;
        }

        // 服务端 collects_cover 常滞后于夹内顺序；落盘快照 / 本次会话里已经按「夹内第一条作品」
        // 纠正过的封面别被下面这一发重建冲掉。
        var knownCovers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (UserProfileCollectFolderRow old in _folders)
        {
            if (old.Id.Length > 0 && old.CoverUrl.Length > 0)
            {
                knownCovers[old.Id] = old.CoverUrl;
            }
        }

        if (force)
        {
            // 增量那一发要按服务端最新的夹列表整体换一遍（夹可能改名、增减）
            state.Ids.Clear();
            _folders.Clear();
        }

        if (_folders.Count == 0)
        {
            foreach (CollectFolder one in folders)
            {
                if (one.Id.Length == 0 || !state.Ids.Add(one.Id))
                {
                    continue;
                }

                CollectFolder folder = knownCovers.TryGetValue(one.Id, out string? known)
                    && known.Length > 0
                    && !string.Equals(one.Cover, known, StringComparison.Ordinal)
                        ? one with { Cover = known }
                        : one;

                _folders.Add(new UserProfileCollectFolderRow(folder));
            }
        }

        _status = string.Empty;
        SaveCache();
        NotifyEverything();
    }

    /// <summary>
    /// 收藏夹展卡的料，第一阶段：悬停只拉第一页（0.5 秒悬停窗口里就能铺好），结果挂在那一行上。
    /// 格子有 84 把夹，不随格子列表一起取；<see cref="ExpandFolderPreviewsAsync"/> 负责展卡真浮起后的续拉。
    /// 页面从 UI 线程调进来，await 回来仍在本线程（要建 BitmapImage）。
    /// </summary>
    public Task EnsureFolderPreviewsAsync(UserProfileCollectFolderRow row)
    {
        // 点进夹内列表时 SuspendPreviews 让展卡链停手；退回格子后第一次悬停就把它恢复（幂等）。
        row.ResumePreviews();
        return LoadFolderPreviewsAsync(row, deep: false);
    }

    /// <summary>
    /// 第二阶段：展卡已经浮起来，把这一把夹剩下的页续到「夹内条数 / 100 条 / 10 页」里最先到的那个上限。
    /// 每页回来都增量 Add 进 Previews，用户翻 FlipView 时能从后面看到封面陆续补进来，SelectedIndex 不跳。
    /// 只为真展开的夹深挖，扫过一排卡不会把 84 把夹全部拉满。
    /// </summary>
    public Task ExpandFolderPreviewsAsync(UserProfileCollectFolderRow row) =>
        LoadFolderPreviewsAsync(row, deep: true);

    private async Task LoadFolderPreviewsAsync(UserProfileCollectFolderRow row, bool deep)
    {
        // 同一把夹串行：悬停那一发还在飞时，展开触发的续拉排队等它落地，再从新游标继续，
        // 不会出现两发同时 Append 或拿旧 cursor 重复问同一页。
        await row.PreviewGate.WaitAsync();
        try
        {
            int target = Math.Clamp(row.Folder.Count, FavoritePageSize, FolderPreviewMaxItems);
            int pages = 0;

            while (row.PreviewHasMore
                   && !row.PreviewSuspended
                   && row.PreviewPageCount < FolderPreviewMaxPages
                   && row.PreviewItemCount < target)
            {
                CollectedPage? page = null;
                string error = string.Empty;
                long cursor = row.PreviewCursor;
                string id = row.Id;

                await FolderPreviewNetworkGate.WaitAsync();
                try
                {
                    page = await Task.Run(() => Douyin.Feed.CollectsVideosAsync(
                        id, cursor, FavoritePageSize, CancellationToken.None));
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
                finally
                {
                    FolderPreviewNetworkGate.Release();
                }

                if (page is null || error.Length > 0)
                {
                    MfLog.Write("profile: 收藏夹封面读取失败 " + row.Id + " · " + error);
                    row.MarkPreviewPageFailed();
                    break;
                }

                bool corrected = row.AppendPreviewPage(page);
                pages++;

                // 封面被夹内第一条作品纠正了：立刻写回落盘快照，否则下次启动
                // HydrateFromCache 又拿旧 collects_cover 建行，第一格又显示成第二条作品。
                if (corrected)
                {
                    SaveCache();
                }

                // 首拉只铺一页；深拉也别在空页 / 已到头时继续空转。
                if (!deep || !page.HasMore || page.Items.Count == 0)
                {
                    break;
                }
            }

            if (deep && pages > 0)
            {
                MfLog.Write("profile: 收藏夹 " + row.Id + " 展卡续拉 " + pages
                    + " 页 · 累计 " + row.PreviewItemCount + " 条 · 还有 " + row.PreviewHasMore);
            }
        }
        finally
        {
            row.PreviewGate.Release();
        }
    }

    private static BitmapImage? Decode(string url, int decodeWidth)
    {
        return ImageDiskCache.Decode(url, decodeWidth);
    }

    /// <summary>主页的账面都从一份资料与几个游标派生，翻一处就整串通知——比一个个点名少漏。</summary>
    private void NotifyEverything()
    {
        // 一轮通知是进页/切档的重活：超过一帧就落一笔，下次再听"卡"时有据可查。
        long start = Environment.TickCount64;
        foreach (string name in Names)
        {
            Notify(name);
        }

        long cost = Environment.TickCount64 - start;
        if (cost >= 16)
        {
            MfLog.Write("profile: 一轮属性通知 " + cost + "ms");
        }
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>头部替身与真卡是互斥的一对，在飞起停各发这两个通知就够，不用为它们起整轮通知。</summary>
    private void NotifyProfilePending()
    {
        Notify(nameof(ProfileHeaderSkeletonVisibility));
        Notify(nameof(ProfileCardVisibility));
    }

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
        nameof(IsWorksTab), nameof(IsRecommendTab), nameof(IsLikesTab), nameof(IsHistoryTab), nameof(IsWatchLaterTab), nameof(IsFavoriteTab),
        nameof(SelfOnlyTabVisibility), nameof(FavoriteSectionsVisibility), nameof(FolderGridVisibility),
        nameof(FolderHeaderVisibility), nameof(OpenedFolderName), nameof(OpenedFolderCountText),
        nameof(ListAreaVisibility), nameof(RecommendNotice), nameof(RecommendNoticeVisibility),
        nameof(LikesNotice), nameof(LikesNoticeVisibility),
        nameof(CardsVisibility), nameof(PostsViewVisibility), nameof(MixViewVisibility), nameof(MusicViewVisibility),
        nameof(Posts), nameof(Mixes), nameof(Musics), nameof(CollectFolders),
        nameof(HasMore), nameof(IsLoading), nameof(LoadingVisibility), nameof(StatusText), nameof(Months),
        nameof(EmptyHintText), nameof(EmptyHintVisibility),
        nameof(SkeletonVisibility), nameof(SkeletonPostVisibility), nameof(SkeletonMixVisibility),
        nameof(SkeletonMusicVisibility), nameof(SkeletonFolderVisibility),
        nameof(ProfileHeaderSkeletonVisibility), nameof(ProfileCardVisibility),
        nameof(IsSelfProfile), nameof(HeatmapVisibility), nameof(PageTitle), nameof(PageTitleVisibility),
        nameof(SelfLoginGateVisibility), nameof(SelfProfileBodyVisibility),
    ];
}
