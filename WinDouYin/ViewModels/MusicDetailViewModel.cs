using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinDouYin.Contracts;

namespace WinDouYin.ViewModels;

/// <summary>
/// 音乐页的数据面：music/detail 一发拿标题/作者/封面/音频地址（2026-10-24 实测：
/// 这条端点在 a_bogus 之后要补 verifyFp/fp 再 webSign 才回 200，见 <see cref="WinDouYin.Native.NativeFeed.MusicDetailAsync"/>）。
/// 下半屏的"这条音乐下的作品"走 music/aweme 分页（cursor 是条数偏移）。
/// 取失败只把原话放进状态栏，不弹窗。
/// </summary>
public sealed partial class MusicDetailViewModel : INotifyPropertyChanged
{
    private string _status = string.Empty;
    private MusicTrack _track = new(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, 0);
    private string _musicId = string.Empty;
    private string _previewAudio = string.Empty;
    private int _worksCursor;
    private bool _worksHasMore;
    private bool _worksLoading;
    private string _worksStatus = string.Empty;

    /// <summary>
    /// 旁路缓存刚把作品列表接回来：下一发 <see cref="LoadAsync"/> 只补详情，别清空这份列表。
    /// 用完即还原（见 <see cref="RestoreState"/>）。
    /// </summary>
    private bool _worksKept;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>详情本体；Audio 为空 = 没取到，播放与复制都不该动手。</summary>
    public MusicTrack Track => _track;

    /// <summary>这条音乐下的作品（按取到顺序追加，翻页不清空）。行 VM 只是把封面串转成 ImageSource。</summary>
    public ObservableCollection<MusicWorkRow> Works { get; } = [];

    public bool WorksHasMore => _worksHasMore;

    public Visibility WorksEmptyVisibility => Works.Count == 0 && !_worksLoading && _worksStatus.Length == 0
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility WorksStatusVisibility => _worksStatus.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string WorksStatusText => _worksStatus;

    public bool HasAudio => _track.Audio.Length > 0;

    /// <summary>封面转成图像源；详情没回来前由页面先用入口块带来的那张垫着。</summary>
    public ImageSource? CoverImage => _track.Cover.Length > 0
        ? new BitmapImage(new Uri(_track.Cover))
        : null;

    public string TitleText => _track.Title.Length > 0 ? _track.Title : "未知音乐";

    public string AuthorText => _track.Author;

    public Visibility AuthorVisibility => _track.Author.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string StatusText => _status;

    /// <summary>入口块带来的封面先垫上（详情没回来前页面就有图）；详情一到就被覆盖。</summary>
    public void SetPreviewCover(string cover)
    {
        if (HasAudio || cover.Length == 0 || _track.Cover == cover)
        {
            return;
        }

        _track = _track with { Cover = cover };
        Raise(nameof(CoverImage));
    }

    /// <summary>
    /// 入口块带来的音频直链（收藏 → 音乐的 <c>mc_list[]</c> 每枚自带 <c>play_url</c>）：
    /// <c>music/detail</c> 不给地址时就用它，进页即有声音；详情带了地址则以详情为准。
    /// </summary>
    public void SetPreviewAudio(string audio) => _previewAudio = audio ?? string.Empty;

    /// <summary>取一发详情。已在放的歌不重复取（同 id 直接复用上次结果）；换歌时作品列表整个重开。</summary>
    public async Task LoadAsync(string musicId)
    {
        if (musicId.Length == 0)
        {
            _status = "这条没带上音乐 id";
            Raise(nameof(StatusText));
            return;
        }

        bool isNew = _track.Id != musicId || !HasAudio;
        if (_track.Id == musicId && HasAudio)
        {
            return;
        }

        _musicId = musicId;
        if (isNew && !_worksKept)
        {
            Works.Clear();
            _worksCursor = 0;
            _worksHasMore = true;
            _worksStatus = string.Empty;
            Raise(nameof(WorksStatusText));
        }

        _worksKept = false;

        _status = "载入中…";
        Raise(nameof(StatusText));

        string error = string.Empty;
        MusicTrack track;
        try
        {
            track = await Task.Run(() => Douyin.Feed.MusicDetailAsync(musicId, CancellationToken.None));
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 音乐详情失败 " + ex.Message);
            error = ex.Message;
            track = new MusicTrack(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, 0);
        }

        if (error.Length > 0)
        {
            _status = "音乐详情没读回来：" + error;
        }
        else
        {
            if (track.Id.Length > 0)
            {
                // 没给音频也别把这一发带回来的曲名/作者/封面丢掉；「原声」常常不给 play_url，
                // 先退回入口带来的那条直链（收藏 → 音乐 mc_list[] 每枚自带 play_url）。
                _track = track.Audio.Length > 0 || _previewAudio.Length == 0
                    ? track
                    : track with { Audio = _previewAudio };
            }
            else if (_previewAudio.Length > 0 && !HasAudio)
            {
                // 回包只回壳：曲名/封面还是入口垫着的那几张，音频至少别让入口带来的那条白瞎
                _track = _track with { Audio = _previewAudio };
            }

            if (!HasAudio)
            {
                // 连入口直链也没有（从视频页转过来、或旧缓存里没存 Play）：往音乐作品列表捞一发，
                // 首条作品自带的 music.play_url 就是这支原声。只在真没地址时才多发这一次。
                string fallback = string.Empty;
                try
                {
                    fallback = await Task.Run(() => Douyin.Feed.MusicAudioFallbackAsync(musicId, CancellationToken.None));
                }
                catch (Exception ex)
                {
                    MfLog.Write("app: 音乐音频兜底失败 " + ex.Message);
                }

                if (fallback.Length > 0)
                {
                    _track = _track with { Audio = fallback };
                }
            }

            _status = HasAudio
                ? string.Empty
                : track.Id.Length == 0 ? "音乐详情没读回来" : "无法读取到对应音频";
        }

        Raise(nameof(StatusText));
        Raise(nameof(Track));
        Raise(nameof(HasAudio));
        Raise(nameof(CoverImage));
        Raise(nameof(TitleText));
        Raise(nameof(AuthorText));
        Raise(nameof(AuthorVisibility));
    }

    /// <summary>
    /// 拉一发"这条音乐下的作品"（music/aweme）。进页三波起步与滚动续拉都由页面调度（见 MusicDetailPage）；
    /// 本体只管"这一发"：重入挡掉、失败把原话放进状态栏。
    /// 注意：这条端点连我们自举的 ttwid 都会软拒（NativeFeed.MusicAwemesAsync 里摘），0B 时列表退化为空态。
    /// </summary>
    public async Task LoadWorksAsync()
    {
        if (_musicId.Length == 0 || _worksLoading || !_worksHasMore)
        {
            return;
        }

        _worksLoading = true;
        _worksStatus = string.Empty;
        Raise(nameof(WorksStatusText));

        string error = string.Empty;
        MusicAwemePage page;
        try
        {
            page = await Task.Run(() => Douyin.Feed.MusicAwemesAsync(_musicId, _worksCursor, CancellationToken.None));
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 音乐作品列表失败 " + ex.Message);
            error = ex.Message;
            page = new MusicAwemePage([], _worksCursor, false);
        }

        _worksLoading = false;
        if (error.Length > 0)
        {
            _worksStatus = "作品列表没读回来：" + error;
            _worksHasMore = false;
        }
        else if (page.Items.Count == 0)
        {
            _worksHasMore = false;
            _worksStatus = "作品列表没读回来";
        }
        else
        {
            foreach (VideoCard card in page.Items)
            {
                Works.Add(new MusicWorkRow(card));
            }

            _worksCursor = page.NextCursor;
            _worksHasMore = page.HasMore;
            _worksStatus = string.Empty;
        }

        Raise(nameof(WorksStatusText));
        Raise(nameof(WorksEmptyVisibility));
        Raise(nameof(WorksStatusVisibility));
    }

    /// <summary>
    /// 把这一趟收成快照（离场时交给 <see cref="Service.PageStateStore"/>）。列表没取过就不收——
    /// 空列表接回来毫无意义，还占一份预算。
    /// </summary>
    public MusicDetailState? ExportState() =>
        _musicId.Length == 0 || Works.Count == 0
            ? null
            : new MusicDetailState(_musicId, _track, _worksCursor, _worksHasMore, Works.Select(row => row.Card).ToArray());

    /// <summary>
    /// 接上旁路快照（页面实例被页面池淘汰之后回来）：作品列表与游标原样搬回，
    /// 曲目只接标题/作者/封面、**不接音频直链**（会过期），所以详情还会重取一发；
    /// <see cref="_worksKept"/> 让那一发只补详情、不清掉刚接回来的列表。
    /// </summary>
    public bool RestoreState(MusicDetailState state)
    {
        if (state.MusicId.Length == 0 || state.Cards.Count == 0)
        {
            return false;
        }

        _musicId = state.MusicId;
        _track = state.Track with { Audio = string.Empty };
        _worksCursor = state.Cursor;
        _worksHasMore = state.HasMore;
        _worksStatus = string.Empty;
        _worksKept = true;

        Works.Clear();
        foreach (VideoCard card in state.Cards)
        {
            Works.Add(new MusicWorkRow(card));
        }

        Raise(nameof(Track));
        Raise(nameof(HasAudio));
        Raise(nameof(CoverImage));
        Raise(nameof(TitleText));
        Raise(nameof(AuthorText));
        Raise(nameof(AuthorVisibility));
        Raise(nameof(WorksHasMore));
        Raise(nameof(WorksStatusText));
        Raise(nameof(WorksStatusVisibility));
        Raise(nameof(WorksEmptyVisibility));
        return true;
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 音乐页作品网格的一行：形状逐项对齐账号页作品卡（<see cref="UserProfilePostRow"/>）——
/// 封面按 480 宽解码、标题无字回退、图文帖标/时长徽章、底行点赞数。点卡要的原条目在 <see cref="Card"/>。
/// </summary>
public sealed class MusicWorkRow
{
    /// <summary>卡宽按 218 画，2 倍封顶解码，别把整张竖封面解进内存。</summary>
    private const int CoverDecodeWidth = 320;

    public MusicWorkRow(VideoCard card)
    {
        Card = card;
        Title = card.Desc.Length > 0 ? card.Desc : "无标题";
        LikeText = CountText.FormatCn(card.Digg);
        CommentText = CountText.FormatCn(card.Comment);
        CollectText = CountText.FormatCn(card.Collect);
        ShareText = CountText.FormatCn(card.Share);
        bool pic = string.Equals(card.Kind, "pic", StringComparison.Ordinal);
        ImageBadgeVisibility = pic ? Visibility.Visible : Visibility.Collapsed;
        Cover = card.Cover.Length > 0 ? Decode(card.Cover) : null;
        // 时长与发布时间同源（video.duration 毫秒）；图文帖这一项是 0，按 Kind 挡掉而不是按时长挡。
        DurationText = pic ? string.Empty : FormatDuration(card.DurationMs);
        DurationVisibility = DurationText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>点卡进视频页要的原条目。</summary>
    public VideoCard Card { get; }

    /// <summary>悬停浮层起播要的直链（图文帖是空串，控件自己停着）。</summary>
    public string Play => Card.Play;

    public string Title { get; }

    public string Author => Card.Author;

    /// <summary>作者头像串（与精选页 FeaturedRow.Avatar 同口径：裸串直接喂 ImageBrush.ImageSource）。</summary>
    public string Avatar => Card.Avatar;

    public string LikeText { get; }

    public string CommentText { get; }

    public string CollectText { get; }

    public string ShareText { get; }

    public Visibility ImageBadgeVisibility { get; }

    public ImageSource? Cover { get; }

    public string DurationText { get; }

    public Visibility DurationVisibility { get; }

    private static BitmapImage Decode(string url)
    {
        var bitmap = new BitmapImage { DecodePixelWidth = CoverDecodeWidth };
        bitmap.UriSource = new Uri(url);
        return bitmap;
    }

    /// <summary>毫秒 → m:ss（过一小时补到 h:mm:ss）；与账号页同一口径。</summary>
    private static string FormatDuration(int durationMs)
    {
        int seconds = (durationMs + 500) / 1000;
        return seconds <= 0
            ? string.Empty
            : seconds >= 3600
                ? $"{seconds / 3600:00}:{seconds % 3600 / 60:00}:{seconds % 60:00}"
                : $"{seconds / 60}:{seconds % 60:00}";
    }
}

/// <summary>
/// 音乐页的旁路快照（<see cref="Service.PageStateStore"/>）：页面实例被 Frame 的页面池淘汰后，
/// 回退回来先照这份把作品列表铺上，只补一发详情。**只收纯数据**（原始卡片 + 游标 + 曲目），
/// 行 VM 与 ImageSource 不进——那类对象只能在 UI 线程释放。
/// </summary>
public sealed record MusicDetailState(
    string MusicId, MusicTrack Track, int Cursor, bool HasMore, IReadOnlyList<VideoCard> Cards)
{
    /// <summary>粗估占用（只数字符串）：估的是上限用的那一档，宁多勿少。</summary>
    public long ApproxBytes
    {
        get
        {
            long bytes = 512 + (MusicId.Length + Track.Title.Length + Track.Author.Length + Track.Cover.Length) * 2L;
            foreach (VideoCard card in Cards)
            {
                bytes += 512
                    + (card.Id.Length + card.Kind.Length + card.Desc.Length + card.Author.Length
                        + card.Cover.Length + card.Play.Length + card.Stats.Length + card.SecUid.Length
                        + card.AuthorId.Length + card.Avatar.Length + card.Music.Length + card.MusicId.Length
                        + card.MusicCover.Length) * 2L;
            }

            return bytes;
        }
    }
}
