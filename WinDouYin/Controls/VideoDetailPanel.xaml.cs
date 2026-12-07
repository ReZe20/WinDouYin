using System.Collections.ObjectModel;
using System.Globalization;
using WinDouYin.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WinDouYin.Controls;

/// <summary>详情页的一行：左边标签、右边值。值可选中复制。</summary>
public sealed class VideoDetailRow(string label, string value, bool busy = false)
{
    public string Label { get; } = label;

    public string Value { get; } = value;

    /// <summary>这一行正在取数：内容区摆 ProgressRing，值先不显示。</summary>
    public bool Busy { get; } = busy;

    public Visibility ValueVisibility => Busy ? Visibility.Collapsed : Visibility.Visible;

    public Visibility BusyVisibility => Busy ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>
/// 右侧面板「详情」页的视图：一行标题（简介）+ 两枚规格标签（分辨率 / 码率）+ 若干「标签 / 值」。
/// <para>它不认识视频，也不发请求：行与两枚标签的字面由 <see cref="MfStageControl"/> 那边摊好递进来
/// （舞台手里已经有作者、时间、四个计数、时长、分辨率、清晰度、音乐、合集与各种 id）。</para>
/// <para>标题里的 #话题与画面左下那块共用 <see cref="TopicText"/>：主题强调色；标题整段可选中复制，
/// 所以这一页的话题点不动（画面下那块仍可点）。</para>
/// <para>值里空串的行不收；但 <see cref="VideoDetailRow.Busy"/> 的行例外——它要让内容区转圈。</para>
/// </summary>
public sealed partial class VideoDetailPanel : UserControl
{
    public VideoDetailPanel()
    {
        InitializeComponent();
    }

    /// <summary>下面那几行（标签 / 值）。</summary>
    public ObservableCollection<VideoDetailRow> Rows { get; } = [];

    /// <summary>点了标题里的 #话题：参数是含 # 的那一段（如 <c>#美食</c>）。控件自己不导航，交给宿主/外壳去搜。</summary>
    public event EventHandler<string>? TopicSearchRequested;

    /// <summary>
    /// 装一页：标题 + 两枚规格标签 + 一排清晰度标签 + 行。值为空白的行整行不摆（忙态行例外，它要转圈）；
    /// 两枚规格标签**成对**——分辨率与它对应的码率都齐才一起显示并填主题色，少一项整排不摆。
    /// 一行都没有时露一句空态。
    /// <para>规格与清晰度标签都只认「当前正在播的那条流」：<paramref name="playingUrl"/> 是舞台手里
    /// 正在装载/播放的地址，档位表按地址认档，<paramref name="defaultUrl"/> 只作默认流兜底。</para>
    /// </summary>
    public void SetContent(string title, IEnumerable<VideoDetailRow> rows,
        VideoQualitySet? qualities, string playingUrl, string? defaultUrl)
    {
        title ??= string.Empty;
        playingUrl ??= string.Empty;

        // 标题一律可选中复制。代价：可选中那一档的指针会先交给选择器，标题里的 #话题
        // 在这一页点不动了——画面下那块标题（InfoTitleText）话题仍可点。
        TopicText.Fill(TitleText, title, plain: null, onTopic: topic => TopicSearchRequested?.Invoke(this, topic));
        TitleText.Visibility = title.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        TitleDivider.Visibility = title.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        (string resolution, string bitRate) = PlaySpec(qualities, playingUrl, defaultUrl);
        QualityTagsStrip.SetTags(QualityTagsOf(qualities, playingUrl, defaultUrl));

        // 两枚标签是「当前正在播的分辨率 + 它对应的码率」这一对：只有两项都认出来才一起摆、一起填主题色。
        // 少一项就整排不摆——宁可空着，也不拿 feed 卡片声明的分辨率或另一档的码率凑数。
        // 原画是唯一例外：它没有码率可言（PlaySpec 给「原始上传文件」+ 空码率），分辨率那枚单摆。
        bool original = string.Equals(
            CurrentKey(qualities, playingUrl, defaultUrl), VideoQuality.OriginalKey, StringComparison.Ordinal);
        bool fillSpecs = resolution.Length > 0 && (bitRate.Length > 0 || original);
        Visibility specVisibility = fillSpecs ? Visibility.Visible : Visibility.Collapsed;
        ResolutionTagText.Text = fillSpecs ? resolution : string.Empty;
        BitRateTagText.Text = fillSpecs ? bitRate : string.Empty;
        ResolutionTag.Visibility = specVisibility;
        BitRateTag.Visibility = bitRate.Length > 0 ? specVisibility : Visibility.Collapsed;
        SpecTags.Visibility = specVisibility;

        Rows.Clear();
        int count = 0;
        foreach (VideoDetailRow row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.Value) && !row.Busy)
            {
                continue;
            }

            Rows.Add(row);
            count++;
        }

        EmptyText.Text = count == 0 ? "这条视频没有可显示的详情" : string.Empty;
        EmptyText.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>真播放流一定是 http(s)；自定义 scheme（imagepost:// / article://）不算。</summary>
    private static bool IsVideoStream(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    /// <summary>
    /// 「现在放的是哪一档」：拿舞台那本账里的 <paramref name="playingUrl"/>（正在装载/播放的地址）
    /// 在档位表里按地址认；认不出但**正是 feed 下发的默认流**时按 <c>DefaultKey</c> 认
    /// ——与清晰度菜单那枚勾同一个口径（见 <see cref="MfStageControl"/> 的 <c>CurrentQualityKey</c>）。
    /// 图文/文章帖的自定义 scheme 不算视频流，认不出就给空串。
    /// </summary>
    public static string CurrentKey(VideoQualitySet? set, string playingUrl, string? defaultUrl)
    {
        if (set is null || set.Items.Count == 0 || playingUrl.Length == 0)
        {
            return string.Empty;
        }

        // imagepost:// / article:// 也满足下面那句 "playingUrl == defaultUrl"，不能让它认出一个视频档位
        if (!IsVideoStream(playingUrl))
        {
            return string.Empty;
        }

        VideoQuality? byUrl = set.Items.FirstOrDefault(
            q => string.Equals(q.Url, playingUrl, StringComparison.Ordinal));
        if (byUrl is not null)
        {
            return byUrl.Key;
        }

        return string.Equals(playingUrl, defaultUrl ?? string.Empty, StringComparison.Ordinal)
            ? set.DefaultKey
            : string.Empty;
    }

    /// <summary>
    /// 可选清晰度那一排：档位表从高到低，每档一枚标签；**当前正在播的那一档**标成主题色实底，
    /// 其余走系统中性样式。图文/文章帖、没档位数据的条返回空表（整排不摆）。
    /// <para>认档走 <see cref="CurrentKey"/>（按 <c>_playing</c> 认），不是设置里「记住的那一档」——
    /// 后者会被自动降档、也可能压根没选，拿它标「正在使用」会标错。</para>
    /// </summary>
    public static IReadOnlyList<VideoQualityTag> QualityTagsOf(
        VideoQualitySet? set, string playingUrl, string? defaultUrl)
    {
        if (set is null || set.Items.Count == 0 || !IsVideoStream(playingUrl ?? string.Empty))
        {
            return [];
        }

        string current = CurrentKey(set, playingUrl ?? string.Empty, defaultUrl);
        return [.. set.Items.Select(q => new VideoQualityTag(
            q.Key, q.Label, string.Equals(q.Key, current, StringComparison.Ordinal)))];
    }

    /// <summary>
    /// 「当前正在播的规格」：与 <see cref="CurrentKey"/> 同一条认档路，取认出的这一档自己的
    /// 画面像素与码率——同一条流、天然对应。
    /// <para>只有这一档**同时**带画面像素与码率，才返回两枚标签的字面；任一项缺
    /// （图文/文章帖、老报文、地址对不上、还没装载、码率没给）都返回两个空串，
    /// 详情页据此整排不摆。这样标签永远是「目前视频播放所使用的分辨率及其对应码率」。</para>
    /// </summary>
    public static (string Resolution, string BitRate) PlaySpec(
        VideoQualitySet? set, string playingUrl, string? defaultUrl)
    {
        string key = CurrentKey(set, playingUrl, defaultUrl);
        if (key.Length == 0 || set is null)
        {
            return (string.Empty, string.Empty);
        }

        // 原画那一档在报文里没有 width/height/bit_rate（它不是 bit_rate[] 里的条目）：
        // 播原画时这两枚标签按「原始上传文件」报，别让它们凭空消失。
        if (string.Equals(key, VideoQuality.OriginalKey, StringComparison.Ordinal))
        {
            return ("原始上传文件", string.Empty);
        }

        VideoQuality? tier = set.Items.FirstOrDefault(
            q => string.Equals(q.Key, key, StringComparison.Ordinal));
        if (tier is null || tier.BitRate <= 0 || tier.Width <= 0 || tier.Height <= 0)
        {
            return (string.Empty, string.Empty);
        }

        return ($"{tier.Width} × {tier.Height}", FormatBitRate(tier.BitRate));
    }

    /// <summary>码率字面：≥1 Mbps 报「4.6 Mbps」，不到报「812 Kbps」；0 给空串。</summary>
    private static string FormatBitRate(int bps) => bps <= 0
        ? string.Empty
        : bps >= 1_000_000
            ? (bps / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + " Mbps"
            : Math.Round(bps / 1000.0).ToString("0", CultureInfo.InvariantCulture) + " Kbps";
}
