using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinDouYin.Controls;
using WinDouYin.Contracts;
using WinDouYin.Service;
using WinDouYin.Views;
using WinDouYin.ViewModels.Chat;

namespace WinDouYin.ViewModels;

/// <summary>
/// 会话内历史搜索的类型筛选（面板上那几枚分类按钮）。<see cref="All"/> 就是不限类型：
/// 一枚都不选＝只按关键词搜，选了某一枚＝关键词 + 该类型，没关键词时就是按类型翻历史。
/// </summary>
public enum MessageKindFilter
{
    All,
    Text,
    Sticker,
    Photo,
    Share,
    Merge,
}

/// <summary>
/// 本地消息库搜出来的一行。带上会话行，点一下就能开会话并滚到具体那条；
/// <c>Row</c> 为 null 表示这个会话已不在当前会话列表里（init 包只带回来有限个会话）。
/// </summary>
public sealed class MessageSearchHit(
    string conversationId, string title, string preview, string timeText,
    long serverId, long sortUs, MessageRow? row)
{
    public string ConversationId { get; } = conversationId;
    public string Title { get; } = title;
    public string Preview { get; } = preview;
    public string TimeText { get; } = timeText;
    public long ServerId { get; } = serverId;
    public long SortUs { get; } = sortUs;
    public MessageRow? Row { get; } = row;
}

/// <summary>
/// 一条富媒体消息的封面地址：表情读 <c>url</c>、图片读 <c>resource_url</c>（密文，带解密钥匙）、
/// 分享卡读 <c>cover_url</c>。表情与分享是公开图，直接交给图片管线；图片那一路要
/// <see cref="ImImageCache"/> 先下回来解 AES-GCM。
/// </summary>
public readonly record struct ImThumb(string Url, string Skey, bool Encrypted, string Md5 = "")
{
    public static readonly ImThumb Empty = new(string.Empty, string.Empty, false);
}

/// <summary>
/// 分类浏览里的一格缩略图（表情 / 图片 / 分享内容）。地址与钥匙在构造时就折好，真正解码要等
/// 这一格被虚拟化面板展开——<see cref="EnsureThumbnail"/> 幂等，滚出去再滚回来只补一次；
/// 解码宽度钉在 <see cref="DecodeWidth"/>，一百格也不过十来兆。
/// </summary>
public sealed partial class HistoryMediaItem : INotifyPropertyChanged
{
    /// <summary>缩略图解码宽度：格子约 114 宽，留一倍余量给高分屏。</summary>
    private const int DecodeWidth = 220;

    /// <summary>密文图那一发同时只放这么几张出去，免得一屏十几格一起解密把网络与磁盘打满。</summary>
    private static readonly SemaphoreSlim DecryptGate = new(4, 4);

    private readonly ImThumb _thumb;
    private readonly string _label;
    private bool _started;
    private ImageSource? _thumbnail;

    public HistoryMediaItem(
        string conversationId, long serverId, long sortUs,
        string caption, string timeText, string label, ImThumb thumb)
    {
        ConversationId = conversationId;
        ServerId = serverId;
        SortUs = sortUs;
        Caption = caption;
        TimeText = timeText;
        _label = label;
        _thumb = thumb;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string ConversationId { get; }

    public long ServerId { get; }

    public long SortUs { get; }

    /// <summary>格子底下那行小字：分享卡放标题，表情与图片放时间。</summary>
    public string Caption { get; }

    public string TimeText { get; }

    public ImageSource? Thumbnail => _thumbnail;

    public Visibility ThumbnailVisibility => _thumbnail is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>这一格到底有没有封面地址（诊断用：分辨"没地址"还是"没去取"）。</summary>
    public bool HasThumbUrl => _thumb.Url.Length > 0;

    /// <summary>还没图时格子正中那行字（"没取到封面"就靠它，比留一格空白强）。</summary>
    public string Label => _label;

    public Visibility LabelVisibility => _thumbnail is null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 面板把这一格真正展开时调（虚拟化回收后再次进来还会来一发）。只干一次活：
    /// 公开图当场解码，密文图先认本地缓存、没有就排队取一发。
    /// </summary>
    public void EnsureThumbnail()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        if (_thumb.Url.Length == 0)
        {
            return;
        }

        if (!_thumb.Encrypted)
        {
            SetThumbnail(Decode(_thumb.Url));
            return;
        }

        // 缓存里也是密文：命中与否都走异步读/解，别再同步从盘上读明文。
        // 没有钥匙（自己刚发出去那条、或老报文）：地址本来就是密文，画出来是一格空白，乖乖留占位。
        if (ImImageCrypto.HasKey(_thumb.Skey))
        {
            _ = ResolveEncryptedAsync();
        }
    }

    private async Task ResolveEncryptedAsync()
    {
        await DecryptGate.WaitAsync().ConfigureAwait(true);
        try
        {
            byte[]? plain = await ImImageCache.ResolveBytesAsync(
                _thumb.Url, _thumb.Skey, CancellationToken.None, _thumb.Md5);
            if (plain is { Length: > 0 })
            {
                SetThumbnail(ImageDiskCache.DecodeBytes(
                    plain, DecodeWidth, ImImageCache.CacheKeyOf(_thumb.Url, _thumb.Skey, _thumb.Md5)));
            }
        }
        finally
        {
            DecryptGate.Release();
        }
    }

    private void SetThumbnail(ImageSource? image)
    {
        if (image is null)
        {
            return;
        }

        _thumbnail = image;
        Notify(nameof(Thumbnail));
        Notify(nameof(ThumbnailVisibility));
        Notify(nameof(LabelVisibility));
    }

    /// <summary>公开图走主页那套密文缓存；命中就在后台解密再解码，未命中照原地址并补落一份。</summary>
    private static ImageSource? Decode(string url) => ImageDiskCache.Decode(url, DecodeWidth);

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>消息列表里的一行：头像 + 会话名 + 最后一条摘要 + 相对时间 +（有未读时）右上角那枚红点数字。</summary>
public sealed partial class MessageRow : INotifyPropertyChanged
{
    /// <summary>红点上的数字过百就写「99+」（官方那格也是这么截的）。</summary>
    private const int UnreadCap = 99;

    /// <summary>列表头像 40×40，按 48 解码：高分屏够用，又不会让几十行一起按原图尺寸解码。</summary>
    private const int AvatarDecodeWidth = 48;

    private StreakBadge? _streak;

    /// <summary>
    /// 上一次画头像用的缓存键（只认 URL 的 path，签名/expires 不进键）：
    /// 签名换了但图没换时不重建 BitmapImage，上千行时这一步不便宜。
    /// </summary>
    private string _avatarKey = string.Empty;

    /// <summary>头像地址与「读过没」分开记：位图等面板里的行真被绑定时（进视口）才建，见 <see cref="Avatar"/>。</summary>
    private string _avatarUrl = string.Empty;

    private bool _avatarStarted;

    public MessageRow(ImConversation conversation)
    {
        Conversation = conversation;
        _avatarKey = AvatarKeyOf(conversation.AvatarUrl);
        _avatarUrl = conversation.AvatarUrl;
        Title = Clean(conversation.Title, "抖音用户");
        Nickname = conversation.Nickname.ReplaceLineEndings(" ");
        Preview = Clean(conversation.Preview, "暂无消息");
        TimeText = FormatTime(conversation.LastTimeMs);
        Initials = Title[..1];
        Unread = conversation.Unread;
        UnreadText = FormatUnread(Unread);
        Streak = conversation.Streak is { } streak ? new StreakBadge(streak, conversation.Id) : null;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>点进去聊天要用的原始会话（ticket、short id、对端资料都在里面）。</summary>
    public ImConversation Conversation { get; private set; }

    /// <summary>昵称旁那枚火花（连续聊天天数）；没有当前档时为 null。</summary>
    public StreakBadge? Streak
    {
        get => _streak;
        private set
        {
            _streak = value;
            Notify(nameof(Streak));
            Notify(nameof(StreakVisibility));
        }
    }

    public Visibility StreakVisibility => Streak?.Visibility ?? Visibility.Collapsed;

    /// <summary>火花重认回来：只换徽记（行还在原处，列表不重铺）。</summary>
    internal void ApplyStreak(ImConversation fresh)
    {
        Conversation = fresh;
        ApplyStreakCore(fresh);
    }

    private void ApplyStreakCore(ImConversation fresh)
    {
        // 比的是徽记自己记着的那一档：调用方可能已经把 Conversation 换成新版了。
        if (Equals(fresh.Streak, _streak?.Source))
        {
            return;
        }

        Streak = fresh.Streak is { } streak ? new StreakBadge(streak, fresh.Id) : null;
    }

    private void Notify(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public string Title { get; private set; }

    /// <summary>
    /// 对方自己起的昵称（账号原名）。<see cref="Title"/> 走的是 DisplayName，
    /// 设过备注名之后原昵称就看不到了；这一格单独留着，让搜索能按原名命中。
    /// </summary>
    public string Nickname { get; private set; }

    /// <summary>只在标题是备注名（与原名不同）时给一句「原名：xxx」，让用户看得出为什么这条命中。</summary>
    public string NicknameHint =>
        Nickname.Length > 0 && !string.Equals(Nickname, Title, StringComparison.Ordinal)
            ? "原名：" + Nickname
            : string.Empty;

    public Visibility NicknameHintVisibility =>
        NicknameHint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string Preview { get; private set; }

    public string TimeText { get; private set; }

    public string Initials { get; private set; }

    public ImageSource? Avatar
    {
        get
        {
            // 懒解：模板（x:Bind OneWay）在行真正进视口时才读这一格，也只有这时才建位图。
            // 冷开面板时几十行一次性 new 出几十枚 BitmapImage、几十个后台解密任务，最后那几十发
            // SetSourceAsync 全续在 UI 线程上——那一下就是开面板的卡顿。读一次就记住，幂等。
            if (!_avatarStarted)
            {
                _avatarStarted = true;
                _avatar = ImageOf(_avatarUrl);
            }

            return _avatar;
        }
    }

    private ImageSource? _avatar;

    /// <summary>这个会话的真未读（badge − 已读掉的 badge，服务端那本账）。</summary>
    public int Unread { get; private set; }

    public string UnreadText { get; private set; }

    public Visibility UnreadVisibility => Unread > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 就地吸收新一版会话：行对象不换，只把**真变了**的那几格抬 PropertyChanged。
    /// 会话列表按上千条设计，整表 Clear + 重造是 O(n) 次 CollectionChanged，ListView 每收一次
    /// 都要重算面板、滚动还归零；这里稳态是一发通知都没有。
    /// 模板里对应的绑定必须是 <c>Mode=OneWay</c>（x:Bind 默认 OneTime，抬了也没人听）。
    /// </summary>
    internal void Apply(ImConversation fresh)
    {
        Conversation = fresh;
        ApplyStreakCore(fresh);

        string title = Clean(fresh.Title, "抖音用户");
        if (!string.Equals(title, Title, StringComparison.Ordinal))
        {
            Title = title;
            string initials = title[..1];
            if (!string.Equals(initials, Initials, StringComparison.Ordinal))
            {
                Initials = initials;
                Notify(nameof(Initials));
            }

            Notify(nameof(Title));
            Notify(nameof(NicknameHint));
            Notify(nameof(NicknameHintVisibility));
        }

        string nickname = fresh.Nickname.ReplaceLineEndings(" ");
        if (!string.Equals(nickname, Nickname, StringComparison.Ordinal))
        {
            Nickname = nickname;
            Notify(nameof(Nickname));
            Notify(nameof(NicknameHint));
            Notify(nameof(NicknameHintVisibility));
        }

        string preview = Clean(fresh.Preview, "暂无消息");
        if (!string.Equals(preview, Preview, StringComparison.Ordinal))
        {
            Preview = preview;
            Notify(nameof(Preview));
        }

        string time = FormatTime(fresh.LastTimeMs);
        if (!string.Equals(time, TimeText, StringComparison.Ordinal))
        {
            TimeText = time;
            Notify(nameof(TimeText));
        }

        // 头像 URL 带 x-expires / x-signature，签名换了但图没换是常事；
        // ImageDiskCache 按 AbsolutePath 分键，这里也必须比键而不是整条 URL。
        string avatarKey = AvatarKeyOf(fresh.AvatarUrl);
        if (!string.Equals(avatarKey, _avatarKey, StringComparison.Ordinal))
        {
            _avatarKey = avatarKey;
            _avatarUrl = fresh.AvatarUrl;
            // 这一行已经从视口里读过一次才跟着换；还没读过的留给 Avatar 的懒解。
            _avatar = _avatarStarted ? ImageOf(_avatarUrl) : null;
            Notify(nameof(Avatar));
        }

        if (fresh.Unread != Unread)
        {
            Unread = fresh.Unread;
            UnreadText = FormatUnread(Unread);
            Notify(nameof(Unread));
            Notify(nameof(UnreadText));
            Notify(nameof(UnreadVisibility));
        }
    }

    private static string Clean(string raw, string fallback) =>
        (raw.Length > 0 ? raw : fallback).ReplaceLineEndings(" ");

    private static string FormatTime(long lastTimeMs) =>
        lastTimeMs > 0 ? RelativeTime.Format(lastTimeMs / 1000) : string.Empty;

    private static string FormatUnread(int unread) =>
        unread > UnreadCap ? UnreadCap + "+" : unread.ToString();

    /// <summary>给 SameRows 用：只比缓存键，签名变化不算换头像。</summary>
    internal bool SameAvatarUrl(string url) =>
        string.Equals(AvatarKeyOf(url), _avatarKey, StringComparison.Ordinal);

    private static string AvatarKeyOf(string url) =>
        url.Length == 0 ? string.Empty : ImageDiskCache.KeyOf(url);

    internal static ImageSource? ImageOf(string url) => ImageOf(url, AvatarDecodeWidth);

    /// <summary>
    /// 按指定解码宽度取图；http 图床统一抬到 https（WebView/图片管线会拦明文）。
    /// 头像走默认 48；聊天气泡里的图片在进视口时用 300 解，别共用头像那档。
    /// </summary>
    internal static ImageSource? ImageOf(string url, int decodeWidth)
    {
        if (url.Length == 0)
        {
            return null;
        }

        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + url[7..];
        }

        return ImageDiskCache.Decode(url, decodeWidth);
    }

    /// <summary>
    /// 把原图尺寸按比例夹进框里（结果与 XAML 里 Stretch=Uniform + MaxWidth/MaxHeight 量出来的完全一致，
    /// 小图不放大），这样图片还没解码时行高就已经定了；没尺寸返回 NaN——绑到 Width/Height 上等于 Auto，
    /// 退回让控件自己量（老行为）。
    /// </summary>
    internal static (double Width, double Height) Fit(double width, double height, double maxWidth, double maxHeight)
    {
        if (width <= 0 || height <= 0)
        {
            return (double.NaN, double.NaN);
        }

        double scale = Math.Min(1, Math.Min(maxWidth / width, maxHeight / height));
        return (Math.Round(width * scale), Math.Round(height * scale));
    }
}

/// <summary>
/// 昵称旁那枚火花（连续聊天天数）。图标用 WinUI3 的 Segoe Fluent 字形 ECAD（火焰），
/// 填充色与字色同一张官方表：有品牌色的档填品牌色；灰、待重燃、可点亮退回系统三级色，
/// <c>text_styles=label</c> 的再套一层淡胶囊底（官方是右半边圆角的 17 高小块）。
/// state=3 里「重燃中」是例外：官网 im_streak_icon_config 给 recover_* 配的是恢复后那档的彩色图标
/// （to_recover 才是灰的），所以这一档连胶囊里的字一起按等级上色。
/// </summary>
public sealed class StreakBadge
{
    /// <summary>官方 im_streak_text_color_config 的默认表；gray / to_recover / guide 不在表里，退回三级色。</summary>
    private static readonly Dictionary<string, Windows.UI.Color> TextColors = new(StringComparer.Ordinal)
    {
        ["normal"] = Microsoft.UI.ColorHelper.FromArgb(0xFF, 0xFF, 0x4C, 0x13),
        ["green"] = Microsoft.UI.ColorHelper.FromArgb(0xFF, 0x4F, 0xD2, 0x2A),
        ["purple"] = Microsoft.UI.ColorHelper.FromArgb(0xFF, 0x96, 0x62, 0xFF),
        ["blue"] = Microsoft.UI.ColorHelper.FromArgb(0xFF, 0x2E, 0xBC, 0xC8),
        ["closeFriend"] = Microsoft.UI.ColorHelper.FromArgb(0xFF, 0x96, 0x62, 0xFF),
        ["new_friend"] = Microsoft.UI.ColorHelper.FromArgb(0xFF, 0x51, 0xB1, 0x54),
    };

    /// <summary>
    /// state=3 有两档：<c>to_recover</c> 是「待重燃」（还没动，官网灰图标），
    /// <c>recover_*</c> 是「重燃中 x/y」（官网 im_streak_icon_config 给的是彩色图标）。
    /// level 没写明时，文案里的「重燃中」也算一个凭据，免得这一档退回灰。
    /// </summary>
    private static bool IsRecovering(ImStreak streak) =>
        streak.Level.StartsWith("recover_", StringComparison.Ordinal)
        || streak.Text.Contains("重燃中", StringComparison.Ordinal);

    /// <summary>重燃中按它要恢复到的那一档取色（recover_normal → normal），认不出就退回 normal 的橙。</summary>
    private static Windows.UI.Color RecoverColor(ImStreak streak)
    {
        string level = streak.Level.StartsWith("recover_", StringComparison.Ordinal)
            ? streak.Level["recover_".Length..]
            : streak.Level;
        return TextColors.TryGetValue(level, out Windows.UI.Color color) ? color : TextColors["normal"];
    }

    public StreakBadge(ImStreak streak, string ownerId)
    {
        Source = streak;
        OwnerId = ownerId;
        bool recovering = IsRecovering(streak);
        // 灰档、guide「可点亮」、以及还没开始重燃的 to_recover 都没有品牌色；
        // 只有真正在「重燃中」的那一档按等级上色（图标与字一起）。
        bool gray = !recovering
            && (streak.State is 2 or 3 || string.Equals(streak.Level, "guide", StringComparison.Ordinal));
        Text = streak.Text;
        Visibility = Visibility.Visible;

        // 图标不跟字色的 label 档走：label 只说明字要小号，亮着的火花仍按等级填品牌色。
        Windows.UI.Color iconColor = recovering
            ? RecoverColor(streak)
            : TextColors.TryGetValue(streak.Level, out Windows.UI.Color levelColor)
                ? levelColor
                : TextColors["normal"];
        if (!gray)
        {
            IconBrush = new SolidColorBrush(iconColor);
        }

        if (recovering)
        {
            TextBrush = new SolidColorBrush(iconColor);
            // label 档还得留住胶囊底，所以走「彩色胶囊」那一格，不是普通彩色大字。
            if (streak.Label)
            {
                ColoredLabelVisibility = Visibility.Visible;
            }
            else
            {
                ColoredVisibility = Visibility.Visible;
            }
        }
        else if (!gray && !streak.Label && TextColors.TryGetValue(streak.Level, out Windows.UI.Color color))
        {
            TextBrush = new SolidColorBrush(color);
            ColoredVisibility = Visibility.Visible;
        }
        else if (streak.Label)
        {
            LabelVisibility = Visibility.Visible;
        }
        else
        {
            PlainVisibility = Visibility.Visible;
        }
    }

    /// <summary>这枚徽记属于哪条会话：列表容器回收换行时，界面据此只对同一条会话的火花做过渡。</summary>
    public string OwnerId { get; }

    /// <summary>原始档位数据：换徽记时用它判断火花是否真的变了。</summary>
    public ImStreak Source { get; }

    public string Text { get; }

    /// <summary>有品牌色的档（含重燃中）才给这枚刷子；灰/普通标签档留 null，XAML 用系统三级色画。</summary>
    public Brush? TextBrush { get; }

    /// <summary>字形填充色：灰/待重燃(to_recover)/可点亮留 null 走三级色，其余按等级品牌色（未知等级退回 normal）。</summary>
    public Brush? IconBrush { get; }

    public Visibility Visibility { get; }

    public Visibility ColoredVisibility { get; } = Visibility.Collapsed;

    public Visibility PlainVisibility { get; } = Visibility.Collapsed;

    public Visibility LabelVisibility { get; } = Visibility.Collapsed;

    /// <summary>「重燃中」+ label：只按等级给图标与字上色，不套胶囊底。</summary>
    public Visibility ColoredLabelVisibility { get; } = Visibility.Collapsed;

    /// <summary>胶囊底只给普通 label；重燃中的彩色 label 不画框。</summary>
    public Visibility CapsuleVisibility => LabelVisibility;

    public Visibility IconVisibility => IconBrush is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>没有品牌色的档（灰/待重燃/可点亮）：字形走系统三级色。</summary>
    public Visibility NeutralIconVisibility => IconBrush is null ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>会话行的种类：右键菜单按它摆项（照官网——文字有复制、分享卡有下载、贴纸有表情添加）。</summary>
public enum ChatKind
{
    /// <summary>纯文字（type 7/714）。</summary>
    Text,

    /// <summary>图片（type 27）。</summary>
    Photo,

    /// <summary>表情包贴纸（type 5）。</summary>
    Sticker,

    /// <summary>分享卡：视频 8/77、视频评论 105、作品 110、图文 68。</summary>
    Share,

    /// <summary>聊天记录卡（type 136，合并转发那张）：整张卡可点，点开走取数层那条分片链。</summary>
    Merge,

    /// <summary>没单独接渲染的类型（未知类型……）：只出那一行人话，动作按最小集摆。</summary>
    Plain,

    /// <summary>系统提示（type 1/1001）：没有任何一手菜单。</summary>
    System,

    /// <summary>撤回提示那行小字：本身不是可操作的消息，菜单不给；点它看原文那条链照旧。</summary>
    Recall,
}

/// <summary>
/// 聊天窗里的一条消息。正文 JSON 按消息类型拆成：文本（含 [码] → 表情图）、表情包、
/// 图片、分享卡片、系统提示；界面按可见性挑一种画。界面是「会话行」——没有彩色气泡，
/// 但文字与引用一起装进系统卡片框住；头像与名字只在一次连续发言的第一条出现，
/// 时间统一一行放在消息下面，但连续几条显示同一个时间（分钟粒度、不含秒）时只留最底下那条
/// （由 <c>MergeChatTimes</c> 在行集合变动后统一重算）；对方在左、自己在右，自己的名字用系统 Accent 标出。
/// </summary>
public sealed partial class ChatMessageRow : INotifyPropertyChanged
{
    /// <summary>聊天图最大显示 232×300，按 300 宽解码；和列表头像的 48 分开，别把图糊成头像。</summary>
    private const int PhotoDecodeWidth = 300;

    /// <summary>只有"贴纸收藏"那一手的文案要活着（发完一发要重读服务端那份账本）；
    /// 这一行其余内容建出来就不变，所以别处不抬 PropertyChanged。</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private readonly bool _recallExpanded;
    private readonly string _recallOriginal;
    private readonly Func<string, string, ImSticker?>? _findSticker;
    private ChatImageQueue _imageQueue;
    private string _avatarUrl = string.Empty;
    private bool _avatarStarted;
    private bool _headerInitialized;

    /// <param name="showSenderName">这一条要不要出头像与名字：换人或隔了 5 分钟以上才出。</param>
    /// <param name="quoteSender">被引用那条的昵称兜底（f18 里 nickname 缺失时由调用方按 uid 认）。</param>
    /// <param name="sending">刚按下发送、回执还没到：时间那行让位给一枚小 ProgressRing。</param>
    /// <param name="recallExpanded">撤回提示被点开：正文位置换成原文。</param>
    /// <param name="recallOriginal">撤回提示能从本机缓存里找回的原文（拿不到就是空串）。</param>
    /// <param name="findSticker">按地址回认表情资源的口子（VM 给）：正文没带 <c>image_id</c> 的老消息靠它才认得出收藏要的那枚 id。</param>
    /// <param name="localPhoto">自己刚发出去那张图的本地解码结果：发送回执里不带可解码的地址，
    /// 先拿本地这份画，免得气泡显示成「[图片]」；下次读历史会被服务端的地址替掉。</param>
    /// <param name="mergeNick">聊天记录卡里读出的那一条带的昵称（卡片作者写进 <c>list_content</c> 的那份）：
    /// 只在"这条记录不是当前会话的"时用它当名字，与官网把它当最后一级兜底同一取向；普通聊天行传空串。</param>
    /// <param name="mergeSummary">取数层判"这一条不画正文"时给的那句摘要（撤回、对我不可见、服务端标了降级）：
    /// 非空就把正文那一格换成它——与官网合并列表里那行 summary 同一处置。普通聊天行传空串。</param>
    internal ChatMessageRow(
        ImMessage message, ImConversation conversation,
        ImContact? sender = null, bool showSenderName = true, string quoteSender = "", ImageSource? localPhoto = null,
        bool sending = false, bool recallExpanded = false, string recallOriginal = "",
        Func<string, string, ImSticker?>? findSticker = null, string mergeNick = "", string mergeSummary = "",
        JsonElement? preParsedJson = null, ChatImageQueue? imageQueue = null)
    {
        _findSticker = findSticker;
        _imageQueue = imageQueue ?? ChatImageQueue.Shared;
        IsMine = message.IsMine;
        IsRecallNotice = message.MessageType == 40001 && message.RecallTargetServerId > 0;
        IsSystem = message.MessageType is 1 or 1001 || IsRecallNotice;
        IsGroup = conversation.Type == 2;
        Kind = IsRecallNotice
            ? ChatKind.Recall
            : IsSystem
                ? ChatKind.System
                : message.MessageType switch
                {
                    5 => ChatKind.Sticker,
                    27 => ChatKind.Photo,
                    7 or 714 => ChatKind.Text,
                    8 or 68 or 77 or 105 or 110 or 168 => ChatKind.Share,
                    136 => ChatKind.Merge,
                    _ => ChatKind.Plain,
                };
        MessageType = message.MessageType;
        RawContent = message.Content;
        Source = message;
        _recallExpanded = recallExpanded;
        _recallOriginal = recallOriginal;
        ServerId = message.ServerId;
        SortUs = message.SortUs;
        ReferServerId = message.ReferServerId;
        ReferSortUs = message.ReferSortUs;

        long timeMs = TimeOf(message);
        SourceTimeMs = timeMs;
        SourceSenderUid = message.SenderUid;
        // 时间不跟发言头分组：系统提示本来就没有时间，还没拿到回执的那条先让位给"发送中"圈。
        // 这里只定"能不能出时间"；连续几条撞上同一个显示时间要合并成一枚，由 VM 的
        // MergeChatTimes 在行集合变了之后统一收（那时才看得到后面的行）。
        TimeText = IsSystem ? string.Empty : FormatTime(timeMs);
        SendingVisibility = sending ? Visibility.Visible : Visibility.Collapsed;
        TimeVisibility = !sending && TimeText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // 1:1 里对方的名字取会话标题；自己的写「我」。群聊里拿不到成员资料时留空，
        // 头像也留空，不能拿群头像冒充某个发言者。
        string ownName = IsMine
            ? "我"
            : IsGroup
                ? sender?.DisplayName ?? string.Empty
                : conversation.Title;
        // 聊天记录卡里读出的那几条来自**别的**会话时，当前会话的标题与群成员表都对不上人，
        // 这一格就用卡片作者写下的那份昵称（官网同一取向：认不到 participant 才回 list_content）。
        bool foreignConv = conversation.Id.Length > 0
            && message.ConversationId.Length > 0
            && message.ConversationId != conversation.Id;
        SenderName = foreignConv && mergeNick.Length > 0 ? mergeNick : ownName;

        string incomingAvatar = IsGroup
            ? sender?.AvatarUrl ?? string.Empty
            : conversation.AvatarUrl;
        // 头像地址与“这一条是不是发言头”分开记：先是非发言头、后因补页变成发言头时，
        // 仍要有地址可加载。位图仍由 EnsureAvatarLoaded 在真正可见时再建。
        _avatarUrl = IsMine ? Douyin.Feed.MyAvatarUrl : incomingAvatar;
        Avatar = null;
        string incomingName = IsGroup && sender is not null ? sender.DisplayName : conversation.Title;
        AvatarInitials = IsMine
            ? "我"
            : incomingName.Length > 0 ? incomingName[..1] : IsGroup ? string.Empty : "友";
        bool header = !IsSystem && showSenderName;
        SetHeaderShown(header);
        _headerInitialized = true;

        // 引用回复：优先用 f18 里的 nickname，拿不到才用调用方补的名字（我 / 1:1 会话标题 / 群成员）。
        string quoteName = message.ReferSenderName.Length > 0 ? message.ReferSenderName : quoteSender;
        QuoteText = message.ReferText.Length > 0
            ? quoteName.Length > 0 ? quoteName + "：" + message.ReferText : message.ReferText
            : string.Empty;
        QuoteVisibility = QuoteText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        Parse(message, localPhoto, preParsedJson);

        // 取数层判"这一条不画正文"的那几条：正文那格整个换成它给的那句话，几种卡片一律收起。
        // 放在 Parse 之后而不是之前——这一格的取舍只看服务端给的事实，不靠正文猜。
        if (mergeSummary.Length > 0)
        {
            Kind = ChatKind.Plain;
            MergeVisibility = Visibility.Collapsed;
            ShareVisibility = Visibility.Collapsed;
            StickerVisibility = Visibility.Collapsed;
            PhotoVisibility = Visibility.Collapsed;
            ShowPlain(mergeSummary);
        }
    }

    public bool IsMine { get; }

    public bool IsSystem { get; }

    /// <summary>撤回提示（type=40001 且带 target server id）：画成「名称 已撤销」的小字，点一下看原文。</summary>
    public bool IsRecallNotice { get; }

    /// <summary>这一行的种类——右键菜单按它摆项（照官网：文字给复制、分享卡给下载、贴纸给表情添加）。</summary>
    public ChatKind Kind { get; private set; } = ChatKind.Plain;

    /// <summary>给行内正文 ContentControl 的绑定源：同一枚行对象交给正文模板选择器。</summary>
    public ChatMessageRow BindingSource => this;

    /// <summary>服务端那条消息类型的原值（转回去时要照它当 message_type，不靠 Kind 反推）。</summary>
    public int MessageType { get; }

    /// <summary>正文 JSON 原文：转发一条已有消息要照原样再发一遍，不重新拼形状。</summary>
    public string RawContent { get; private set; } = string.Empty;

    /// <summary>这一行背后那条消息的原样。回复要带它的正文与发送者三件套、合并转发要把整批
    /// 带回取数层——都从这里取，界面上不重拼形状。（构造器参数进不了字段初始化器，所以在构造器里赋。）</summary>
    internal ImMessage Source { get; }

    /// <summary>能进菜单的判据都收在这里：一条能不能来这一手，只看这一行本身的事实，
    /// 不在菜单那侧再补一遍条件——两边各判一次，迟早判出两个答案。</summary>
    /// <remarks>系统提示与撤回提示那行小字没有任何一手；撤回只给自己的消息（对方的撤不了）；
    /// 下载只给真拿得出视频 id 的分享卡和图片；复制只给真有字的文字行。</remarks>
    public bool CanReply => !IsSystem && !IsRecallNotice;

    public bool CanCopy => Kind == ChatKind.Text && Text.Length > 0;

    public bool CanShare => !IsSystem && !IsRecallNotice;

    public bool CanSelect => !IsSystem && !IsRecallNotice && ServerId > 0;

    public bool CanDownload => Kind == ChatKind.Photo
        ? PhotoSourceUrl.Length > 0
        : Kind == ChatKind.Share && ShareVideoId.Length > 0
            && !_shareBlocked && !(IsCommentShare && _shareVideoInvalid);

    public bool CanRecall => IsMine && ServerId > 0 && !IsSystem && !IsRecallNotice;

    public bool CanDelete => ServerId > 0 && !IsSystem && !IsRecallNotice;

    /// <summary>
    /// 这一行的行对象要不要重做。建行时固化的显示值 + 消息本体都一样 ⇒ 复用旧对象，
    /// 不给 ChatRows 发 Replace（虚拟化列表就不会拆容器重建，视口保持原样）。
    /// 已读章 / 时间合并由 FinishChatRows 在复用的行上重新盖章，故意不比。
    /// </summary>
    internal bool RenderEquals(ChatMessageRow other) =>
        ServerId == other.ServerId
        && Kind == other.Kind
        && Source == other.Source                       // record 值相等：正文、撤回态、引用、时间全在里面
        && SenderName == other.SenderName
        && _avatarUrl == other._avatarUrl
        && AvatarInitials == other.AvatarInitials
        && PeerHeaderVisibility == other.PeerHeaderVisibility
        && MineHeaderVisibility == other.MineHeaderVisibility
        && QuoteText == other.QuoteText
        && QuoteVisibility == other.QuoteVisibility
        && RecallHint == other.RecallHint
        && RecallOriginalText == other.RecallOriginalText
        && SendingVisibility == other.SendingVisibility
        && Text == other.Text
        && TextVisibility == other.TextVisibility
        && StickerUrl == other.StickerUrl
        && StickerVisibility == other.StickerVisibility
        && ShareVisibility == other.ShareVisibility
        && ShareTitle == other.ShareTitle
        && ShareCoverUrl == other.ShareCoverUrl
        && PhotoVisibility == other.PhotoVisibility
        && ReviewImageUrl == other.ReviewImageUrl
        && ReviewVisibility == other.ReviewVisibility
        && ReviewInvalidVisibility == other.ReviewInvalidVisibility
        && ReviewTextVisibility == other.ReviewTextVisibility
        && ShareSubtitle == other.ShareSubtitle
        && ShareBlockedVisibility == other.ShareBlockedVisibility
        && ShareBlockedTitle == other.ShareBlockedTitle
        && ShareBlockedReason == other.ShareBlockedReason
        && ShareBlockedReasonVisibility == other.ShareBlockedReasonVisibility
        && ShareTextVisibility == other.ShareTextVisibility
        && ShareCoverVisibility == other.ShareCoverVisibility
        && ShareVideoInvalidVisibility == other.ShareVideoInvalidVisibility
        && ShareClickable == other.ShareClickable
        && ShareRevealPending == other.ShareRevealPending
        && MergeVisibility == other.MergeVisibility;

    /// <summary>「名称 已撤销」那行小字的可见性；展开原文时收起。</summary>
    public Visibility RecallVisibility { get; private set; } = Visibility.Collapsed;

    /// <summary>小字下面那行 12px 提示：点击查看原文 / 原文已不可见。</summary>
    public string RecallHint { get; private set; } = string.Empty;

    public Visibility RecallHintVisibility { get; private set; } = Visibility.Collapsed;

    /// <summary>展开后原文卡里那段字（只有本机留档翻得到才非空）。</summary>
    public string RecallOriginalText { get; private set; } = string.Empty;

    /// <summary>展开后的原文卡 + 右侧关闭按钮的可见性。</summary>
    public Visibility RecallBubbleVisibility { get; private set; } = Visibility.Collapsed;

    public bool IsGroup { get; }

    /// <summary>
    /// 「已读」那行小字的可见性：只有我自己发出的**最后一条**消息才有资格显，且读到的人已越过它。
    /// 由 <see cref="SetRead"/> 事后盖章（建行的时候还不知道对方读到哪）。
    /// </summary>
    public Visibility ReadVisibility { get; private set; } = Visibility.Collapsed;

    public bool ShowRead => ReadVisibility == Visibility.Visible;

    /// <summary>「已读」前面那排小头像（单聊 1 枚=对方，群聊最多 3 枚=已读的成员）；槽位空着就不画。</summary>
    public ImageSource? ReadAvatar0 { get; private set; }

    public ImageSource? ReadAvatar1 { get; private set; }

    public ImageSource? ReadAvatar2 { get; private set; }

    public Visibility ReadAvatar0Visibility => ReadAvatar0 is null ? Visibility.Collapsed : Visibility.Visible;

    public Visibility ReadAvatar1Visibility => ReadAvatar1 is null ? Visibility.Collapsed : Visibility.Visible;

    public Visibility ReadAvatar2Visibility => ReadAvatar2 is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>头像旁边那两个字；群聊人多时由调用方决定要不要带数字。</summary>
    public string ReadText { get; private set; } = "已读";

    /// <summary>盖「已读」章：读位到了就把这行亮出来（顺手挂上读者的头像），没到就收起。</summary>
    public void SetRead(bool show, string text, IReadOnlyList<ImageSource?> avatars)
    {
        Visibility next = show ? Visibility.Visible : Visibility.Collapsed;
        ImageSource? a0 = avatars.Count > 0 ? avatars[0] : null;
        ImageSource? a1 = avatars.Count > 1 ? avatars[1] : null;
        ImageSource? a2 = avatars.Count > 2 ? avatars[2] : null;
        if (ReadVisibility == next && ReadText == text
            && ReadAvatar0 == a0 && ReadAvatar1 == a1 && ReadAvatar2 == a2)
        {
            return;
        }

        ReadVisibility = next;
        ReadText = text;
        ReadAvatar0 = a0;
        ReadAvatar1 = a1;
        ReadAvatar2 = a2;
        Notify(nameof(ReadVisibility));
        Notify(nameof(ShowRead));
        Notify(nameof(ReadText));
        Notify(nameof(ReadAvatar0));
        Notify(nameof(ReadAvatar1));
        Notify(nameof(ReadAvatar2));
        Notify(nameof(ReadAvatar0Visibility));
        Notify(nameof(ReadAvatar1Visibility));
        Notify(nameof(ReadAvatar2Visibility));
    }

    public string SenderName { get; private set; }

    /// <summary>发言头与头像按方向分两侧：对方在左、自己在右；连续同一人的后续消息两侧都收起。</summary>
    public Visibility PeerHeaderVisibility { get; private set; } = Visibility.Collapsed;

    public Visibility MineHeaderVisibility { get; private set; } = Visibility.Collapsed;

    private bool _peerHeader;
    private bool _mineHeader;

    /// <summary>
    /// 往头部补更早的消息以后，原来那一屏的第一条可能不再需要发言头（同一人、隔不到 5 分钟）。
    /// 只改这一行的可见性，不重建行对象——重建会把它已经解好的图片一起丢掉。
    /// </summary>
    internal void SetHeaderShown(bool show)
    {
        bool visible = show && !IsSystem;
        bool peer = visible && !IsMine;
        bool mine = visible && IsMine;
        if (_peerHeader == peer && _mineHeader == mine)
        {
            return;
        }

        _peerHeader = peer;
        _mineHeader = mine;
        PeerHeaderVisibility = peer ? Visibility.Visible : Visibility.Collapsed;
        MineHeaderVisibility = mine ? Visibility.Visible : Visibility.Collapsed;
        MineAvatarVisibility = MineHeaderVisibility;
        PeerNameVisibility = peer && SenderName.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Notify(nameof(PeerHeaderVisibility));
        Notify(nameof(MineHeaderVisibility));
        Notify(nameof(MineAvatarVisibility));
        Notify(nameof(ShowMineAvatar));
        Notify(nameof(PeerNameVisibility));
        Notify(nameof(PeerAvatarVisibility));
        Notify(nameof(ShowPeerAvatar));

        if (visible && _headerInitialized)
        {
            EnsureAvatarLoaded();
        }
    }

    /// <summary>
    /// 群昵称/头像到货后就地换这一行的身份显示，不换行对象、不拆列表容器。
    /// 只在 UI 线程调用；头像位图仍等这一格真正可见时再建。
    /// </summary>
    internal bool RefreshIdentity(ImConversation conversation, ImContact? sender, string quoteSender)
    {
        bool changed = false;
        string nextName = IsMine
            ? "我"
            : IsGroup
                ? sender?.DisplayName ?? string.Empty
                : conversation.Title;
        if (!string.Equals(SenderName, nextName, StringComparison.Ordinal))
        {
            SenderName = nextName;
            changed = true;
        }

        string nextAvatar = IsMine
            ? Douyin.Feed.MyAvatarUrl
            : IsGroup
                ? sender?.AvatarUrl ?? string.Empty
                : conversation.AvatarUrl;
        if (!string.Equals(_avatarUrl, nextAvatar, StringComparison.Ordinal))
        {
            _avatarUrl = nextAvatar;
            Avatar = null;
            _avatarStarted = false;
            changed = true;
        }

        string incomingName = IsGroup && sender is not null ? sender.DisplayName : conversation.Title;
        string nextInitials = IsMine
            ? "我"
            : incomingName.Length > 0 ? incomingName[..1] : IsGroup ? string.Empty : "友";
        if (!string.Equals(AvatarInitials, nextInitials, StringComparison.Ordinal))
        {
            AvatarInitials = nextInitials;
            changed = true;
        }

        string quoteName = Source.ReferSenderName.Length > 0 ? Source.ReferSenderName : quoteSender;
        string nextQuote = Source.ReferText.Length > 0
            ? quoteName.Length > 0 ? quoteName + "：" + Source.ReferText : Source.ReferText
            : string.Empty;
        if (!string.Equals(QuoteText, nextQuote, StringComparison.Ordinal))
        {
            QuoteText = nextQuote;
            QuoteVisibility = nextQuote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            changed = true;
        }

        if (changed)
        {
            PeerNameVisibility = PeerHeaderVisibility == Visibility.Visible && SenderName.Length > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            Notify(nameof(SenderName));
            Notify(nameof(Avatar));
            Notify(nameof(AvatarInitials));
            Notify(nameof(PeerNameVisibility));
            Notify(nameof(QuoteText));
            Notify(nameof(QuoteVisibility));
            if (PeerHeaderVisibility == Visibility.Visible || MineHeaderVisibility == Visibility.Visible)
            {
                EnsureAvatarLoaded();
            }
        }

        return changed;
    }

    /// <summary>对方头像那一格：多选进行中让位给行首的勾选框（自己的消息那一格本来就是空的，勾选框直接落在那里）。</summary>
    public Visibility PeerAvatarVisibility => _selectMode
        ? Visibility.Collapsed
        : _peerHeader ? Visibility.Visible : Visibility.Collapsed;

    public Visibility MineAvatarVisibility { get; private set; } = Visibility.Collapsed;

    public bool ShowPeerAvatar => PeerAvatarVisibility == Visibility.Visible;

    public bool ShowMineAvatar => MineAvatarVisibility == Visibility.Visible;

    // ── 多选进行中的这一行状态：模式由 ViewModel 整屏下发（换会话/重铺列表都要重贴），勾选按 server id 记账 ──
    private bool _selectMode;
    private bool _isSelected;

    /// <summary>这一行的勾选框露不露：只在多选模式里、且这一行真的可操作时。</summary>
    public Visibility SelectVisibility => _selectMode && CanSelect ? Visibility.Visible : Visibility.Collapsed;

    public bool ShowSelect => SelectVisibility == Visibility.Visible;

    /// <summary>勾上了没（勾选框的 IsChecked 走 OneWay 读它，改动由 <see cref="SetSelected"/> 抬 PropertyChanged）。</summary>
    public bool IsSelected => _isSelected;

    /// <summary>ViewModel 进/出多选模式时给每一行贴上的那一句：不存进构造参数，因为整表重建会造出新对象，
    /// 模式得在重建之后再落一次，否则翻一页更早的消息就把勾选状态洗掉了。</summary>
    public void SetSelectMode(bool on)
    {
        if (_selectMode == on)
        {
            return;
        }

        _selectMode = on;
        Notify(nameof(PeerAvatarVisibility));
        Notify(nameof(SelectVisibility));
        Notify(nameof(ShowPeerAvatar));
        Notify(nameof(ShowSelect));
    }

    public void SetSelected(bool on)
    {
        if (_isSelected == on)
        {
            return;
        }

        _isSelected = on;
        Notify(nameof(IsSelected));
        Notify(nameof(SelectVisibility));
    }

    public Visibility PeerNameVisibility { get; private set; } = Visibility.Collapsed;

    /// <summary>图片、贴纸、分享卡贴向自己那一侧。</summary>
    public HorizontalAlignment AttachmentAlign => IsMine ? HorizontalAlignment.Right : HorizontalAlignment.Left;

    /// <summary>正文卡片只在「有文字」或「有引用」时出框；图片/贴纸/分享卡本身已经是框，撤回提示是单独一颗按钮。</summary>
    public Visibility BodyCardVisibility =>
        TextVisibility == Visibility.Visible || QuoteVisibility == Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>引用回复块：没有 f18 或取不到摘要时收起。</summary>
    public Visibility QuoteVisibility { get; private set; }

    /// <summary>「原发言者：摘要」；群聊里拿不到昵称时就只出摘要。</summary>
    public string QuoteText { get; private set; }

    /// <summary>本条消息的 server id 与 sort：点引用时靠它们认人。</summary>
    public long ServerId { get; }

    public long SortUs { get; }

    /// <summary>这一行是哪条消息、它前面的可见那条是什么时间/什么人在说——增量改一行时要照它算续排。</summary>
    internal long SourceTimeMs { get; private set; }

    internal string SourceSenderUid { get; private set; } = string.Empty;

    /// <summary>被引用那条的 server id / sort（f18.f1、f18.f8）；两个都缺就没法跳。</summary>
    public long ReferServerId { get; }

    public long ReferSortUs { get; }

    public string TimeText { get; }

    /// <summary>时间那一行的可见性：行集合变动后由 VM 重算（合并重复时间），所以是一枚活属性。</summary>
    public Visibility TimeVisibility
    {
        get => _timeVisibility;
        private set
        {
            if (_timeVisibility == value)
            {
                return;
            }

            _timeVisibility = value;
            Notify(nameof(TimeVisibility));
        }
    }

    private Visibility _timeVisibility = Visibility.Collapsed;

    /// <summary>这行有没有资格出时间：系统提示没有时间文本，发送中的那行让位给 ProgressRing。</summary>
    internal bool TimeEligible => TimeText.Length > 0 && SendingVisibility != Visibility.Visible;

    internal void SetTimeVisible(bool visible) => TimeVisibility = visible ? Visibility.Visible : Visibility.Collapsed;

    private bool _shareAutoSaved;

    /// <summary>自动保存成功后在时间旁显示勾；仅分享行会被置真。</summary>
    public bool HasShareAutoSaveMark => _shareAutoSaved;

    public Visibility ShareAutoSaveVisibility =>
        _shareAutoSaved ? Visibility.Visible : Visibility.Collapsed;

    internal bool SetShareAutoSaved(bool saved)
    {
        if (_shareAutoSaved == saved)
        {
            return false;
        }

        _shareAutoSaved = saved;
        Notify(nameof(HasShareAutoSaveMark));
        Notify(nameof(ShareAutoSaveVisibility));
        return true;
    }

    /// <summary>还在等发送回执：时间那行换成 ProgressRing。</summary>
    public Visibility SendingVisibility { get; }

    public bool ShowSending => SendingVisibility == Visibility.Visible;

    public ImageSource? Avatar { get; private set; }

    public string AvatarInitials { get; private set; }

    /// <summary>行进入视觉树后再解头像；折叠头像、首屏外行不创建位图。</summary>
    public void EnsureAvatarLoaded()
    {
        if (_avatarStarted || _avatarUrl.Length == 0)
        {
            return;
        }

        _avatarStarted = true;
        Avatar = MessageRow.ImageOf(_avatarUrl);
        if (Avatar is not null)
        {
            Notify(nameof(Avatar));
        }
    }

    public void EnsureShareCoverLoaded()
    {
        if (_shareCoverStarted || ShareCoverUrl.Length == 0
            || (_shareVideoInvalid && !_shareRevealed) || (_shareBlocked && !_shareRevealed))
        {
            return;
        }

        _shareCoverStarted = true;
        ShareCover = MessageRow.ImageOf(ShareCoverUrl);
        if (ShareCover is not null)
        {
            Notify(nameof(ShareCover));
        }
    }

    public void EnsureReviewImageLoaded()
    {
        if (_reviewImageStarted || ReviewImageUrl.Length == 0 || (_reviewInvalid && !_shareRevealed))
        {
            return;
        }

        _reviewImageStarted = true;
        ReviewImage = MessageRow.ImageOf(ReviewImageUrl);
        if (ReviewImage is not null)
        {
            Notify(nameof(ReviewImage));
            Notify(nameof(ReviewImageVisibility));
        }
    }

    public string Text { get; private set; } = string.Empty;

    /// <summary>
    /// 没有 <c>[</c> 就不可能有官方表情码；这一行走轻量 TextBlock，不再建
    /// RichTextBlock/Paragraph/Run 那一套。带括号的文本仍走 EmojiText 保证表情可画。
    /// </summary>
    public bool UsesPlainTextBody => Kind == ChatKind.Text && Text.IndexOf('[') < 0;

    public Visibility TextVisibility { get; private set; } = Visibility.Collapsed;

    /// <summary>表情包的图址（动画 WebP 交给 AnimatedSticker 逐帧播）；空串=没有图。</summary>
    public string StickerUrl { get; private set; } = string.Empty;

    /// <summary>这条贴纸消息的表情包 id（正文里的 <c>image_id</c>）——<c>sticker/collect</c> 要的就是它。
    /// 官方发的那批是 19 位数字；<b>我们 App 早年发出去的那批正文里写的是 0</b>（发送体没把资源号填进去，
    /// 10-28 已修），那几行改由 <see cref="TryResolveStickerId"/> 拿地址回认。
    /// <see cref="StickerUri"/> 同理是 collect 的 sticker_uri。</summary>
    public string StickerId { get; private set; } = string.Empty;

    public string StickerUri { get; private set; } = string.Empty;

    /// <summary>这一枚能不能进收藏：手里得有真 id——正文带的，或按地址从本机清单里认出来的。</summary>
    public bool CanCollectSticker => StickerId.Length > 0 && StickerId != "0";

    /// <summary>没 id 就没这一手：菜单里那一枚直接不摆（缺项比假项好），空菜单由 ContextRequested 顶掉。</summary>
    public Visibility StickerCollectVisibility => CanCollectSticker ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>正文里 <c>image_id</c> 是 0 的那批（我们自己在发送体补真 id 之前发出去的），拿地址去 VM 那份
    /// 「本机见过的每一枚」里认一次。认出来就补上 id、这一手摆出来；认不出维持不摆——
    /// 收藏写链只认 <c>sticker_ids</c>，不拿猜的 id 去打。</summary>
    public bool TryResolveStickerId()
    {
        if (CanCollectSticker)
        {
            return true;
        }

        if (_findSticker?.Invoke(StickerUri, StickerUrl) is not { } hit)
        {
            return false;
        }

        StickerId = hit.Id;
        if (StickerUri.Length == 0)
        {
            StickerUri = hit.Uri;
        }

        Notify(nameof(StickerCollectVisibility));
        Notify(nameof(StickerFavoriteText));
        return true;
    }

    /// <summary>菜单文案现读服务端那份收藏账本（<c>_imFavoriteIds</c> 在收藏成功后当场就被补上，
    /// 所以发完刷一次就是对的）——不在行里再存一份"我收过没"，免得两边各说各话。</summary>
    public string StickerFavoriteText =>
        Douyin.Feed.IsImStickerFavorite(StickerId) ? "已收藏" : "收藏表情";

    /// <summary>发完那一发之后让菜单文案重读一次账本。</summary>
    public void RefreshStickerFavoriteText() => Notify(nameof(StickerFavoriteText));

    public Visibility StickerVisibility { get; private set; } = Visibility.Collapsed;

    /// <summary>
    /// 表情包按原图比例预留的显示尺寸（已夹进 140 框，与 Stretch=Uniform 量出来的完全一致）。
    /// 提前钉死行高，图片解码完不会再"事后长高"把列表顶得反复跳。NaN = 上游没给宽高，退回控件自己量。
    /// </summary>
    public double StickerWidth { get; private set; } = double.NaN;

    public double StickerHeight { get; private set; } = double.NaN;

    private bool _photoStarted;
    private bool _photoRetried;

    public ImageSource? PhotoImage { get; private set; }

    /// <summary>这条图片的服务端地址（历史里是带签名的原图链）：菜单里「下载」存的就是它；
    /// 自己刚发出去那条的回执里没有可解码地址，那一行这项是空串，下载项就不摆。</summary>
    public string PhotoSourceUrl { get; private set; } = string.Empty;

    /// <summary>
    /// 聊天窗口画图用的地址：优先 large（576×768 左右），没有再退 medium/origin。
    /// 显示框最大只有 232×300，拿 origin（几条真实样本是 4.6–5.1MB）来解 300px
    /// 会把磁盘、AES 解密和图片解码全压在一进会话那一拍；下载菜单仍走
    /// <see cref="PhotoSourceUrl"/> 的原图，两者不要合回去。
    /// </summary>
    public string PhotoDisplayUrl { get; private set; } = string.Empty;

    /// <summary>图片正文里那把解密密钥（<c>resource_url.skey</c>，64 位十六进制）。
    /// 私信图片地址取回来的是 AES-256-GCM 密文，没这把钥匙画不出、也存不成——
    /// 见 <see cref="ImImageCrypto"/> 那段实测。</summary>
    public string PhotoSkey { get; private set; } = string.Empty;

    /// <summary>正文里的内容 md5（<c>resource_url.md5</c>，缺了退顶层 <c>md5</c>）。
    /// 缓存拿它当去重身份：同一张图换了 skey/签名地址也只占一份密文。空串＝老报文，退回 path+skey。</summary>
    public string PhotoMd5 { get; private set; } = string.Empty;

    public Visibility PhotoVisibility { get; private set; } = Visibility.Collapsed;

    /// <summary>图片按原图比例预留的显示尺寸（已夹进 232×300 框）；NaN = 上游没给宽高。</summary>
    public double PhotoWidth { get; private set; } = double.NaN;

    public double PhotoHeight { get; private set; } = double.NaN;

    public string ShareTitle { get; private set; } = string.Empty;

    public string ShareSubtitle { get; private set; } = string.Empty;

    /// <summary>分享卡对应的视频 id（点开详情/评论用）；没有就空，卡片点了不动作。</summary>
    public string ShareVideoId { get; private set; } = string.Empty;

    /// <summary>105 评论分享卡里的评论 id（查评论是否还在用）；非评论卡为空。</summary>
    internal string ShareCommentId { get; private set; } = string.Empty;

    /// <summary>消息正文里的分享作者名（本地播放旧账缺元数据时兜底用）。</summary>
    public string ShareAuthorName => _shareAuthorName;

    internal bool IsCommentShare => MessageType == 105;

    public ImageSource? ShareCover { get; private set; }

    internal string ShareCoverUrl { get; private set; } = string.Empty;

    private bool _shareCoverStarted;

    public Visibility ShareVisibility { get; private set; } = Visibility.Collapsed;

    /// <summary>分享卡被下架/不可见时整卡换成两行提示（照官网 FilteredMessage：视频无法查看 + 原因）。</summary>
    public Visibility ShareBlockedVisibility { get; private set; } = Visibility.Collapsed;

    public string ShareBlockedTitle { get; private set; } = string.Empty;

    public string ShareBlockedReason { get; private set; } = string.Empty;

    public Visibility ShareBlockedReasonVisibility { get; private set; } = Visibility.Collapsed;

    /// <summary>105 评论分享卡：评论/视频某一侧不可见时换成官方那两句提示；点开后先放回消息里的元数据。</summary>
    public Visibility ReviewInvalidVisibility =>
        _reviewInvalid && !_shareRevealed ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ReviewTextVisibility =>
        (!_reviewInvalid || _shareRevealed) && ReviewText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ShareTextVisibility => !_shareVideoInvalid || _shareRevealed ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ShareCoverVisibility => !_shareVideoInvalid || _shareRevealed ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ShareVideoInvalidVisibility =>
        _shareVideoInvalid && !_shareRevealed ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>点过「不可用提示」但还没放回元数据：首次点击先恢复卡片元数据，再点才进详情。</summary>
    public bool ShareRevealPending => Kind == ChatKind.Share && !_shareRevealed
        && (_shareBlocked || (IsCommentShare && _shareVideoInvalid));

    /// <summary>分享卡能不能点开详情：失效卡点开过恢复元数据后照旧能进（进去照旧是下架占位页）。</summary>
    public bool ShareClickable => Kind == ChatKind.Share
        && ShareVideoId.Length > 0
        && (!_shareBlocked || _shareRevealed)
        && (!IsCommentShare || !_shareVideoInvalid || _shareRevealed);

    private bool _reviewInvalid;
    private bool _shareVideoInvalid;
    private bool _shareBlocked;
    private bool _shareRevealed;
    private ImShareCardState? _shareState;
    private bool? _shareCommentFound;
    private string _shareAuthorName = string.Empty;
    private bool _shareIsArticle;

    /// <summary>聊天记录卡（136）第一行：卡片标题，正文没带 <c>title</c> 时是「聊天记录」。</summary>
    public string MergeTitle { get; private set; } = "聊天记录";

    /// <summary>卡片上的预览行：官网取 <c>list_content</c> 前 3 条，每条一行「昵称: 正文」。
    /// 分成三格而不是一串：模板里那层 ItemsControl 的 ItemsSource 只吃 ObservableCollection，
    /// 而这三行本来就是定长三行（与 105 评论卡撤掉 ItemsControl 同一处置）。</summary>
    public string MergeLine1 { get; private set; } = string.Empty;

    public string MergeLine2 { get; private set; } = string.Empty;

    public string MergeLine3 { get; private set; } = string.Empty;

    public Visibility MergeLine2Visibility { get; private set; } = Visibility.Collapsed;

    public Visibility MergeLine3Visibility { get; private set; } = Visibility.Collapsed;

    /// <summary>「共 N 条消息」那一行；N 照官网取卡片索引 <c>msg_ids</c> 的长度（不是预览行数）。</summary>
    public string MergeCount { get; private set; } = string.Empty;

    public Visibility MergeVisibility { get; private set; } = Visibility.Collapsed;

    /// <summary>105 评论分享卡：评论正文（纯文本，不含图/表情占位）。</summary>
    public string ReviewText { get; private set; } = string.Empty;

    /// <summary>105 评论分享卡：评论者昵称。</summary>
    public string ReviewAuthor { get; private set; } = string.Empty;

    /// <summary>
    /// 105 评论分享卡：评论配图。真实报文里最多一张（`comment_url.url_list[0]`），
    /// 所以直接摆一枚 Image，不再走 ItemsControl——把数组/`IReadOnlyList` 交上去本来就会被
    /// 投影层拒掉（第 56 条那族：ItemsSource 只吃 ObservableCollection），模板里的反射
    /// `{Binding}` 在 Native AOT 下也是废的。
    /// </summary>
    public ImageSource? ReviewImage { get; private set; }

    internal string ReviewImageUrl { get; private set; } = string.Empty;

    private bool _reviewImageStarted;

    public Visibility ReviewImageVisibility =>
        (!_reviewInvalid || _shareRevealed) && (ReviewImage is not null || ReviewImageUrl.Length > 0)
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>105 评论分享卡：评论原文与图址（传给 SharedVideoPage 把评论钉在视频上方）。</summary>
    public SharedReviewArgs? ReviewArgs { get; private set; }

    public Visibility ReviewVisibility =>
        ReviewArgs is not null || _reviewInvalid ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 显示与分组只认 TimeMs（Unix 毫秒）。SortUs 是服务端以 2023-01-01 为原点的相对排序序号，
    /// **不是时间**；没有 create_time 时宁可不显示时间，也不能拿 SortUs/1000 凑一个 2023 年出来。
    /// </summary>
    internal static long TimeOf(ImMessage message) => message.TimeMs > 0 ? message.TimeMs : 0;

    private void Parse(ImMessage message, ImageSource? localPhoto, JsonElement? preParsedJson)
    {
        if (IsRecallNotice)
        {
            // 撤回提示：平时是一行可点的小字「名称 已撤销」；点开后原文按普通消息卡摆出来、
            // 右边跟一颗关闭按钮收回小字。原文只有本机留档翻得到时才展得开。
            bool hasOriginal = _recallOriginal.Length > 0;
            bool expanded = _recallExpanded && hasOriginal;
            ShowPlain(SenderName.Length > 0 ? SenderName + " 已撤销" : "对方 已撤销");
            TextVisibility = Visibility.Collapsed;   // 正文交给小字与原文卡画，这里不重复出字
            RecallVisibility = expanded ? Visibility.Collapsed : Visibility.Visible;
            RecallHint = hasOriginal ? "点击查看原文" : "原文已不可见";
            RecallHintVisibility = expanded || RecallHint.Length == 0
                ? Visibility.Collapsed
                : Visibility.Visible;
            RecallOriginalText = hasOriginal ? _recallOriginal : string.Empty;
            RecallBubbleVisibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        if (message.Content.Length == 0)
        {
            ShowPlain(message.MessageType switch
            {
                5 => "[表情]",
                8 or 77 => "[分享]",
                105 => "[视频]",
                27 => "[图片]",
                168 => "[分享]",
                _ => Douyin.Feed.ImTypeLabel(message.MessageType),
            });
            return;
        }

        try
        {
            using JsonDocument? doc = preParsedJson is null ? JsonDocument.Parse(message.Content) : null;
            JsonElement root = preParsedJson ?? doc!.RootElement;
            switch (message.MessageType)
            {
                case 5:
                    StickerUrl = UrlOf(root, "url");
                    StickerId = IdOf(root, "image_id");
                    StickerUri = StrIn(root, "url", "uri");
                    if (StickerUrl.Length > 0)
                    {
                        (double stickerWidth, double stickerHeight) = SizeIn(root, "url");
                        (StickerWidth, StickerHeight) = MessageRow.Fit(stickerWidth, stickerHeight, 140, 140);
                        if (double.IsNaN(StickerWidth))
                        {
                            // 上游没带宽高：先占一个方框，别等第一帧解出来才撑高行。
                            (StickerWidth, StickerHeight) = (120, 120);
                        }

                        StickerVisibility = Visibility.Visible;
                        TryResolveStickerId();
                        Notify(nameof(StickerCollectVisibility));
                        Notify(nameof(StickerFavoriteText));
                    }
                    else
                    {
                        ShowPlain("[表情]");
                    }
                    return;
                case 27:
                {
                    // 历史里那三组签名地址取回来的是**密文**（钥匙在 resource_url.skey），直接交给图片
                    // 管线只会画出一格空白（2026-10-30 实测：卡片在、图不出）。所以先认本地那份解好的，
                    // 没有就先用占位、后台取一发解开再换；自己刚发出去那条仍拿本地那张顶着。
                    PhotoSourceUrl = PhotoUrl(root);
                    PhotoDisplayUrl = PhotoDisplayUrlOf(root);
                    PhotoSkey = StrIn(root, "resource_url", "skey");
                    PhotoMd5 = Md5Of(root);
                    (double photoWidth, double photoHeight) = SizeIn(root, "resource_url");
                    (PhotoWidth, PhotoHeight) = MessageRow.Fit(photoWidth, photoHeight, 232, 300);
                    if (double.IsNaN(PhotoWidth))
                    {
                        // 连 cover 宽高都没有的极少数：按竖图先占位，解码完不再改变行高。
                        (PhotoWidth, PhotoHeight) = (180, 240);
                    }

                    // 无论是密文还是普通图，都只把图片位按报文宽高钉住，真正的下载/解密/解码
                    // 等这一格被列表 realize（Image.Loaded）再发——50 条历史里往往只有几条
                    // 在视口内，一进会话就把整页图片全解一遍是首帧卡顿的主因。
                    // localPhoto 先顶住自己刚发出去的那一格。
                    PhotoImage = localPhoto;
                    if (PhotoDisplayUrl.Length > 0 || PhotoImage is not null)
                    {
                        PhotoVisibility = Visibility.Visible;
                    }
                    else
                    {
                        ShowPlain("[图片]");
                    }

                    return;
                }

                case 7 or 714:
                    ShowPlain(Str(root, "text"));
                    return;

                case 8 or 77:
                    ShareTitle = Str(root, "content_title");
                    if (ShareTitle.Length == 0)
                    {
                        ShareTitle = Str(root, "content_name");
                    }

                    ShareSubtitle = "分享视频";
                    ShareCoverUrl = UrlOf(root, "cover_url");
                    ShareVideoId = ShareVideoIdOf(root);
                    _shareAuthorName = Str(root, "content_name");
                    _shareIsArticle = IsArticleShare(root);
                    break;

                case 105:
                    ShareTitle = Str(root, "aweme_title");
                    ShareSubtitle = "分享视频";
                    ShareCoverUrl = UrlOf(root, "cover_url");
                    ShareVideoId = ShareVideoIdOf(root);
                    ShareCommentId = Str(root, "comment_id");
                    if (ShareCommentId.Length == 0)
                    {
                        ShareCommentId = Str(root, "commentId");
                    }

                    _shareAuthorName = Str(root, "content_name");
                    _shareIsArticle = IsArticleShare(root);
                    TryParseReview(root);
                    break;

                case 110:
                    if (root.TryGetProperty("aweme_info", out JsonElement info) && info.ValueKind == JsonValueKind.Object)
                    {
                        ShareTitle = Str(info, "desc");
                        if (ShareTitle.Length == 0)
                        {
                            ShareTitle = Str(info, "aweme_title");
                        }

                        ShareSubtitle = "分享作品";
                        ShareCoverUrl = UrlOf(info, "cover_url");
                        ShareVideoId = ShareVideoIdOf(info);
                        _shareIsArticle = IsArticleShare(info) || IsArticleShare(root);
                        _shareAuthorName = Str(root, "content_name");
                        if (_shareAuthorName.Length == 0
                            && info.TryGetProperty("author", out JsonElement author)
                            && author.ValueKind == JsonValueKind.Object)
                        {
                            _shareAuthorName = Str(author, "nickname");
                        }
                    }

                    break;

                case 168:
                    // 文章（长文）分享卡：content_title 是标题、content_name 是来源（"新湖南"这种），
                    // 作品 id 落在 itemId 上（ShareVideoIdOf 已经覆盖）。字段与视频分享卡同源，只是没有播放源。
                    ShareTitle = Str(root, "content_title");
                    if (ShareTitle.Length == 0)
                    {
                        ShareTitle = Str(root, "content_name");
                    }

                    ShareSubtitle = "分享文章";
                    ShareCoverUrl = UrlOf(root, "cover_url");
                    ShareVideoId = ShareVideoIdOf(root);
                    _shareAuthorName = Str(root, "content_name");
                    _shareIsArticle = true;
                    break;

                case 68:
                    // 图文分享卡：正文 images[].url_list[]
                    break;

                case 136:
                    // 聊天记录卡（网页枚举叫 SHARE_MERGE）：照官网那面卡摆「标题 + 前 3 行预览 + 分割线 +
                    // 共 N 条消息」，整张卡是一颗按钮，点开走取数层那条 get_object_url 分片链。
                    string cardTitle = Str(root, "title");
                    MergeTitle = cardTitle.Length > 0 ? cardTitle : "聊天记录";
                    if (root.TryGetProperty("list_content", out JsonElement lines)
                        && lines.ValueKind == JsonValueKind.Array)
                    {
                        var previews = new List<string>();
                        foreach (JsonElement line in lines.EnumerateArray())
                        {
                            string text = Str(line, "text");
                            if (text.Length == 0)
                            {
                                continue;
                            }

                            string nick = Str(line, "nick_name");
                            previews.Add(nick.Length > 0 ? nick + ": " + text : text);
                            if (previews.Count >= 3)
                            {
                                break;
                            }
                        }

                        MergeLine1 = previews.Count > 0 ? previews[0] : string.Empty;
                        MergeLine2 = previews.Count > 1 ? previews[1] : string.Empty;
                        MergeLine3 = previews.Count > 2 ? previews[2] : string.Empty;
                        MergeLine2Visibility = MergeLine2.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                        MergeLine3Visibility = MergeLine3.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                    }

                    if (root.TryGetProperty("msg_ids", out JsonElement ids) && ids.ValueKind == JsonValueKind.Array)
                    {
                        MergeCount = "共 " + ids.GetArrayLength() + " 条消息";
                    }

                    MergeVisibility = Visibility.Visible;
                    return;

                case 1 or 1001:
                    ShowPlain(Regex.Replace(Str(root, "tips"), @"\{\{\d+\}\}", string.Empty).Trim());
                    return;

                default:
                    ShowPlain(FallbackText(root, message.MessageType));
                    return;
            }

            if (ShareTitle.Length == 0)
            {
                ShareTitle = "[分享]";
            }

            ShareVisibility = Visibility.Visible;
        }
        catch (JsonException)
        {
            ShowPlain(message.Content);
        }
    }

    /// <summary>后台只取密文并解密成字节；位图创建与属性通知回到行所属的 UI 队列。</summary>
    internal async Task<ChatPhotoBytes?> ResolvePhotoBytesAsync(CancellationToken ct)
    {
        long startedAt = Environment.TickCount64;
        byte[]? plain = await ImImageCache.ResolveBytesAsync(
            PhotoDisplayUrl, PhotoSkey, ct, PhotoMd5).ConfigureAwait(false);
        if (plain is null && PhotoDisplayUrl != PhotoSourceUrl && PhotoSourceUrl.Length > 0)
        {
            plain = await ImImageCache.ResolveBytesAsync(
                PhotoSourceUrl, PhotoSkey, ct, PhotoMd5, verifyContent: true).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        if (plain is null)
        {
            App.Log($"MSG 图片解码失败 · server={ServerId} · {Environment.TickCount64 - startedAt}ms");
            return null;
        }

        return new ChatPhotoBytes(plain, ImImageCache.CacheKeyOf(PhotoDisplayUrl, PhotoSkey, PhotoMd5));
    }

    internal void ApplyPhotoBytes(ChatPhotoBytes photo, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return;
        }

        ImageSource? decoded = ImageDiskCache.DecodeBytes(photo.Plain, PhotoDecodeWidth, photo.CacheKey);
        if (decoded is null)
        {
            return;
        }

        PhotoImage = decoded;
        ShowPlain(string.Empty);
        PhotoVisibility = Visibility.Visible;
        Notify(nameof(PhotoImage));
        Notify(nameof(PhotoVisibility));
        Notify(nameof(Text));
        Notify(nameof(TextVisibility));
        Notify(nameof(BodyCardVisibility));
    }

    /// <summary>
    /// 图片格真正进入视觉树时叫一次：只有这里才开下载/解密/解码。
    /// 虚拟化列表滚出再滚回来会重复 Loaded，所以用 <see cref="_photoStarted"/> 幂等。
    /// </summary>
    public void EnsurePhotoLoaded()
    {
        if (_photoStarted || PhotoDisplayUrl.Length == 0)
        {
            return;
        }

        if (!ImImageCrypto.HasKey(PhotoSkey))
        {
            // 普通图也等到这一格进视口再按显示尺寸解码；不能在 RebuildChatRowsAsync 里
            // 顺手拿头像那档 48px 去解，否则大图会糊成一片。
            _photoStarted = true;
            ImageSource? loaded = MessageRow.ImageOf(PhotoDisplayUrl, PhotoDecodeWidth);
            if (loaded is null && PhotoSourceUrl.Length > 0 && PhotoSourceUrl != PhotoDisplayUrl)
            {
                loaded = MessageRow.ImageOf(PhotoSourceUrl, PhotoDecodeWidth);
            }

            if (loaded is null)
            {
                if (PhotoImage is null)
                {
                    PhotoVisibility = Visibility.Collapsed;
                    ShowPlain("[图片]");
                    Notify(nameof(PhotoVisibility));
                    Notify(nameof(Text));
                    Notify(nameof(TextVisibility));
                }

                return;
            }

            PhotoImage = loaded;
            ShowPlain(string.Empty);
            PhotoVisibility = Visibility.Visible;
            Notify(nameof(PhotoImage));
            Notify(nameof(PhotoVisibility));
            Notify(nameof(Text));
            Notify(nameof(TextVisibility));
            return;
        }

        _photoStarted = true;
        _imageQueue.Enqueue(this);
    }

    /// <summary>
    /// 同一会话从列表返回再进入时，行对象继续复用，但图片泵属于新的会话代。
    /// 已解码的图原样留着；还没解出来的图片重新挂到新泵上，旧泵取消不会把这一格永久冻住。
    /// </summary>
    internal void RebindImageQueue(ChatImageQueue imageQueue)
    {
        _imageQueue = imageQueue;
        if (Kind == ChatKind.Photo && PhotoImage is null)
        {
            _photoStarted = false;
            _photoRetried = false;
        }
    }

    /// <summary>
    /// 显示地址解不开时退到原图链再试一次；只试一次，别让坏链在 ImageFailed 里打转。
    /// 密文图在会话图片泵里已经有一条同样的退路，这里主要补普通图。
    /// </summary>
    public void RetryPhotoFromSource()
    {
        if (_photoRetried)
        {
            ShowPhotoPlaceholder();
            return;
        }

        _photoRetried = true;
        if (PhotoSourceUrl.Length == 0 || PhotoSourceUrl == PhotoDisplayUrl)
        {
            ShowPhotoPlaceholder();
            return;
        }

        ImageSource? loaded = MessageRow.ImageOf(PhotoSourceUrl, PhotoDecodeWidth);
        if (loaded is null)
        {
            ShowPhotoPlaceholder();
            return;
        }

        PhotoImage = loaded;
        Notify(nameof(PhotoImage));
    }

    private void ShowPhotoPlaceholder()
    {
        PhotoImage = null;
        PhotoVisibility = Visibility.Collapsed;
        ShowPlain("[图片]");
        Notify(nameof(PhotoImage));
        Notify(nameof(PhotoVisibility));
        Notify(nameof(Text));
        Notify(nameof(TextVisibility));
    }

    private void ShowPlain(string text)
    {
        Text = text;
        TextVisibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 没单独接渲染的类型别写死"暂不支持"：正文里通常还有一句能看的话（text / tips / 标题…），
    /// 一句都没有才退回类型人话名。取数层那张表只给名字，不代表这里画得出内容。
    /// </summary>
    private string FallbackText(JsonElement root, int type)
    {
        foreach (string key in new[] { "text", "tips", "content_title", "aweme_title", "desc", "title", "content" })
        {
            string value = Str(root, key);
            if (value.Length > 0)
            {
                return value.Length > 300 ? value[..300] + "…" : value;
            }
        }

        return Douyin.Feed.ImTypeLabel(type);
    }

    private static string FormatTime(long ms)
    {
        if (ms <= 0)
        {
            return string.Empty;
        }

        DateTimeOffset time = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime();
        DateTimeOffset now = DateTimeOffset.Now;
        if (time.Date == now.Date)
        {
            return time.ToString("HH:mm");
        }

        if (time.Date == now.Date.AddDays(-1))
        {
            return "昨天 " + time.ToString("HH:mm");
        }

        return time.Year == now.Year
            ? time.ToString("M月d日 HH:mm")
            : time.ToString("yyyy年M月d日 HH:mm");
    }

    /// <summary>
    /// 从一条消息的正文里掏封面（历史搜索那面缩略图网格用）：表情读 <c>url</c>、图片读
    /// <c>resource_url</c> 连同解密的 <c>skey</c>、分享卡读 <c>cover_url</c>（作品卡 110 那一层在
    /// <c>aweme_info</c> 里，图文卡 68 取 <c>images[0]</c>）。形状与 <see cref="Parse"/> 同一口径，
    /// 拿不到就回 <see cref="ImThumb.Empty"/>，格子摆占位。
    /// </summary>
    internal static (ImThumb Thumb, string Title) ThumbOf(int messageType, string content)
    {
        if (content.Length == 0)
        {
            return (ImThumb.Empty, string.Empty);
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(content);
            JsonElement root = doc.RootElement;
            switch (messageType)
            {
                case 5:
                    return (new ImThumb(UrlOf(root, "url"), string.Empty, false), string.Empty);

                case 27:
                    // 分类网格只画 220px，取 large/medium 就够；origin 那几 MB 是给下载用的。
                    return (new ImThumb(
                        PhotoDisplayUrlOf(root), StrIn(root, "resource_url", "skey"), true, Md5Of(root)), string.Empty);

                case 8 or 77:
                    return (new ImThumb(UrlOf(root, "cover_url"), string.Empty, false),
                        TitleOf(root, "content_title", "content_name"));

                case 105:
                    return (new ImThumb(UrlOf(root, "cover_url"), string.Empty, false), Str(root, "aweme_title"));

                case 168:
                    return (new ImThumb(UrlOf(root, "cover_url"), string.Empty, false),
                        TitleOf(root, "content_title", "content_name"));

                case 110:
                {
                    if (!root.TryGetProperty("aweme_info", out JsonElement info) || info.ValueKind != JsonValueKind.Object)
                    {
                        return (ImThumb.Empty, string.Empty);
                    }

                    return (new ImThumb(UrlOf(info, "cover_url"), string.Empty, false),
                        TitleOf(info, "desc", "aweme_title"));
                }

                case 68:
                {
                    // 图文卡：正文 images[] 每项是一组 url_list，只取第一张当封面。
                    string url = root.TryGetProperty("images", out JsonElement images)
                        && images.ValueKind == JsonValueKind.Array
                        && images.GetArrayLength() > 0
                            ? FirstInList(images[0], "url_list")
                            : string.Empty;
                    return (new ImThumb(url, string.Empty, false), Str(root, "content_title"));
                }

                default:
                    return (ImThumb.Empty, string.Empty);
            }
        }
        catch (JsonException)
        {
            return (ImThumb.Empty, string.Empty);
        }
    }

    private static string TitleOf(JsonElement root, string first, string second) =>
        Str(root, first) is { Length: > 0 } text ? text : Str(root, second);

    private static string PhotoUrl(JsonElement root)
    {
        // 下载/保存要原图；显示另走 PhotoDisplayUrlOf，别把这两档又合成一条。
        return PhotoListUrl(root, "origin_url_list", "large_url_list", "medium_url_list");
    }

    private static string PhotoDisplayUrlOf(JsonElement root)
    {
        // 聊天框最大 232×300，large（约 576×768）已经够清楚；origin 有几条真实样本
        // 是 4.6–5.1MB，进一次会话全解一遍正是 Re 这类多图会话卡顿的来源。
        return PhotoListUrl(root, "large_url_list", "medium_url_list", "origin_url_list");
    }

    private static string PhotoListUrl(JsonElement root, params string[] lists)
    {
        if (!root.TryGetProperty("resource_url", out JsonElement resource) || resource.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        foreach (string list in lists)
        {
            string url = FirstInList(resource, list);
            if (url.Length > 0)
            {
                return url;
            }
        }

        return string.Empty;
    }

    private static string UrlOf(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement holder) || holder.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        string url = FirstInList(holder, "url_list");
        if (url.Length > 0)
        {
            return url;
        }

        return Str(holder, "uri");
    }

    private static string FirstInList(JsonElement holder, string name)
    {
        if (!holder.TryGetProperty(name, out JsonElement list) || list.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        foreach (JsonElement item in list.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } url)
            {
                return url;
            }
        }

        return string.Empty;
    }

    /// <summary>读子对象里的一个字符串字段（表情包要拿 <c>url.uri</c> 当 collect 的 sticker_uri）。</summary>
    private static string StrIn(JsonElement root, string holder, string name) =>
        root.TryGetProperty(holder, out JsonElement inner) && inner.ValueKind == JsonValueKind.Object
            ? Str(inner, name)
            : string.Empty;

    /// <summary>图片正文里的内容 md5（<c>resource_url.md5</c> 优先，缺了退顶层 <c>md5</c>）。</summary>
    private static string Md5Of(JsonElement root)
    {
        string md5 = StrIn(root, "resource_url", "md5");
        return md5.Length > 0 ? md5 : Str(root, "md5");
    }

    /// <summary>读一枚 id：官方那批是 19 位**字符串**，早年那批是**纯数字**，两种都得认。
    /// 数字走 <see cref="JsonElement.GetRawText"/> 而不是 GetInt64/GetDouble：这条链上见过 19 位数字，
    /// 绕一圈浮点就要掉精度（id 错一位＝收藏到别人的表情上）。</summary>
    private static string IdOf(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement e))
        {
            return string.Empty;
        }

        return e.ValueKind switch
        {
            JsonValueKind.String => e.GetString() ?? string.Empty,
            JsonValueKind.Number => e.GetRawText(),
            _ => string.Empty,
        };
    }

    /// <summary>
    /// 图片原始宽高：先读指定子对象（图片/表情包里真正承载 url 的那层），没有再退回根。
    /// 上游不保证带这组字段——没有就回 0，调用方按"交给控件自己量"处理。
    /// </summary>
    private static (double Width, double Height) SizeIn(JsonElement root, string holder)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty(holder, out JsonElement inner)
            && inner.ValueKind == JsonValueKind.Object)
        {
            double innerWidth = NumberIn(inner, "width");
            double innerHeight = NumberIn(inner, "height");
            if (innerWidth > 0 && innerHeight > 0)
            {
                return (innerWidth, innerHeight);
            }
        }

        double width = NumberIn(root, "width");
        double height = NumberIn(root, "height");
        if (width > 0 && height > 0)
        {
            return (width, height);
        }

        // 图片消息（type=27）的 resource_url 本身不带宽高，真实尺寸在正文根部的
        // cover_width / cover_height（Re 里实测是 3072×4096、1264×2780 这种）。
        // 不拿这两格兜底，PhotoWidth/Height 会一直是 NaN，图片懒加载后行高才长出来，
        // 虚拟化列表的 ScrollableHeight 跟着变，右侧滚动条就会从底部跳到中间抖。
        return (NumberIn(root, "cover_width"), NumberIn(root, "cover_height"));
    }

    private static double NumberIn(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out JsonElement v))
        {
            return 0;
        }

        if (v.ValueKind == JsonValueKind.Number)
        {
            return v.TryGetDouble(out double number) ? number : 0;
        }

        return v.ValueKind == JsonValueKind.String
            && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed)
                ? parsed
                : 0;
    }

    /// <summary>分享正文里视频 id 的字段名实测是 itemId（不是 aweme_id）；110 的嵌套作品用 aweme_info.aweme_id。</summary>
    private static string ShareVideoIdOf(JsonElement root)
    {
        foreach (string name in new[] { "itemId", "item_id", "aweme_id" })
        {
            string id = Str(root, name);
            if (id.Length > 0)
            {
                return id;
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// 105 评论分享卡：按 2026-10-18 实录的真实字段解析——
    /// comment=评论文字、comment_user_name=评论者、comment_url={url_list}=评论图/表情包、
    /// comment_content_type=2 表示 comment_url 是图/表情。没有 content_rich_text 这类字段。
    /// </summary>
    private void TryParseReview(JsonElement root)
    {
        string text = Str(root, "comment");
        string commentUrl = string.Empty;
        if (root.TryGetProperty("comment_url", out JsonElement urlEl) && urlEl.ValueKind == JsonValueKind.Object)
        {
            commentUrl = FirstInList(urlEl, "url_list");
        }

        if (text.Length == 0 && commentUrl.Length == 0)
        {
            return;
        }

        ReviewText = text;
        ReviewAuthor = Str(root, "comment_user_name");
        ReviewImageUrl = commentUrl;
        ReviewArgs = new SharedReviewArgs(
            ReviewText,
            ReviewAuthor,
            Str(root, "comment_id"),
            commentUrl,
            Str(root, "comment_secuid"));
    }

    /// <summary>就地放回元数据（UI 线程）：不替换行对象，直接抬 OneWay 绑定，点击立刻可见。</summary>
    internal void RevealShare()
    {
        if (!ShareRevealPending)
        {
            return;
        }

        ApplyShareAvailability(_shareState, _shareCommentFound, revealed: true, notify: false);
        if (IsCommentShare)
        {
            EnsureShareCoverLoaded();
            EnsureReviewImageLoaded();
        }
        else if (_shareBlocked)
        {
            EnsureShareCoverLoaded();
        }

        NotifyShareAvailability();
    }

    /// <summary>
    /// 应用取数层回来的分享卡可用性（官网 openIM 对同一批卡片的处理）：
    /// 8/77/110/168 被 filter_list 命中或 detail 判无效时整卡换成提示；
    /// 105 评论卡保留卡片外壳——评论侧与视频侧各自按条件换成「当前评论不可见」「当前视频不可见」。
    /// 建行时传 notify=false；取数回来在 UI 线程对已上屏的行调用时传 notify=true，就地刷新绑定。
    /// </summary>
    internal void ApplyShareAvailability(
        ImShareCardState? state, bool? commentFound, bool revealed, bool notify = false)
    {
        if (Kind != ChatKind.Share)
        {
            return;
        }

        bool changed = _shareState != state
            || _shareCommentFound != commentFound
            || _shareRevealed != revealed;
        _shareState = state;
        _shareCommentFound = commentFound;
        _shareRevealed = revealed;
        if (IsCommentShare)
        {
            bool videoValid = state is null || state.Valid;
            bool commentOk = commentFound != false;
            bool videoInvalid = !videoValid;
            bool reviewInvalid = !videoValid || !commentOk;
            changed |= _shareVideoInvalid != videoInvalid || _reviewInvalid != reviewInvalid;
            _shareVideoInvalid = videoInvalid;
            _reviewInvalid = reviewInvalid;
        }
        else
        {
            bool blocked = state is { Valid: false };
            changed |= _shareBlocked != blocked;
            _shareBlocked = blocked;
            string title = string.Empty;
            string reason = string.Empty;
            if (blocked)
            {
                _shareIsArticle |= state!.Article;
                string typeWord = _shareIsArticle ? "作品" : "视频";
                if (state.Filtered)
                {
                    title = typeWord + "无法查看";
                    reason = FilteredShareReason(typeWord, _shareAuthorName, state.FilterReason);
                }
                else
                {
                    title = typeWord + DetailShareTip(state.DetailCode);
                }
            }

            Visibility reasonVisibility =
                reason.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            Visibility blockedVisibility =
                blocked && !revealed ? Visibility.Visible : Visibility.Collapsed;
            Visibility normalVisibility =
                !blocked || revealed ? Visibility.Visible : Visibility.Collapsed;
            changed |= ShareBlockedTitle != title
                || ShareBlockedReason != reason
                || ShareBlockedReasonVisibility != reasonVisibility
                || ShareBlockedVisibility != blockedVisibility
                || ShareVisibility != normalVisibility;
            ShareBlockedTitle = title;
            ShareBlockedReason = reason;
            ShareBlockedReasonVisibility = reasonVisibility;
            ShareBlockedVisibility = blockedVisibility;
            ShareVisibility = normalVisibility;
        }

        if (notify && changed)
        {
            NotifyShareAvailability();
        }
    }

    private void NotifyShareAvailability()
    {
        Notify(nameof(ShareRevealPending));
        Notify(nameof(ShareClickable));
        Notify(nameof(CanDownload));
        Notify(nameof(ShareBlockedVisibility));
        Notify(nameof(ShareBlockedTitle));
        Notify(nameof(ShareBlockedReason));
        Notify(nameof(ShareBlockedReasonVisibility));
        Notify(nameof(ShareVisibility));
        Notify(nameof(ReviewVisibility));
        Notify(nameof(ReviewInvalidVisibility));
        Notify(nameof(ReviewTextVisibility));
        Notify(nameof(ReviewImageVisibility));
        Notify(nameof(ShareTextVisibility));
        Notify(nameof(ShareCoverVisibility));
        Notify(nameof(ShareVideoInvalidVisibility));
    }

    /// <summary>官网 aQ 的 filter_list 原因文案（作者名取自消息正文的 content_name）。</summary>
    private static string FilteredShareReason(string typeWord, string authorName, int reason)
    {
        string at = authorName.Length > 0 ? "@" + authorName : string.Empty;
        return reason switch
        {
            1 or 2 => $"{typeWord}无法查看，请浏览其他精彩内容吧",
            3 => $"{typeWord}暂时无法查看，请稍后重试",
            4 => $"{typeWord}仅支持作者{at}的互关朋友可见，你暂时无法查看",
            5 => $"作者{at}暂未公开{typeWord}，请浏览其他精彩{typeWord}吧",
            6 => $"{typeWord}仅支持作者{at}的粉丝可见，你可以关注对方以查看{typeWord}",
            7 => $"{typeWord}已被作者{at}删除，无法查看",
            9 => $"{at}的日常作品已过期，去浏览其他{typeWord}吧",
            10 => $"{typeWord}仅支持作者{at}指定的用户可见，你暂时无法查看",
            _ => string.Empty,
        };
    }

    /// <summary>官网 iT.M 对 detail.status 折算出的原因码对应的那半句提示。</summary>
    private static string DetailShareTip(int code) => code switch
    {
        80 => "已删除，无法查看",
        20 => "暂时无法查看，请稍后重试",
        70 => "仅粉丝可见，你可以关注对方以查看",
        50 => "仅互关朋友可见，你暂时无法查看",
        60 => "暂未公开",
        90 => "日常已过期",
        100 => "仅指定用户可见，你暂时无法查看",
        _ => "无法查看",
    };

    private static bool IsArticleShare(JsonElement root) =>
        IntOf(root, "awemeType") == 163 || IntOf(root, "aweme_type") == 163;

    private static int IntOf(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out JsonElement v))
        {
            return 0;
        }

        if (v.ValueKind == JsonValueKind.Number)
        {
            if (v.TryGetInt32(out int i))
            {
                return i;
            }

            return v.TryGetInt64(out long l) ? (int)Math.Clamp(l, int.MinValue, int.MaxValue) : 0;
        }

        return v.ValueKind == JsonValueKind.String
            && int.TryParse(v.GetString(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : 0;
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;
}

/// <summary>表情包面板的四个来源。</summary>
public enum StickerSource
{
    Recent,
    Favorite,
    Trending,
    Search,
}

/// <summary>表情包里的一格：图 + 名字 + 当前号有没有收藏（右键菜单文案跟着变）。
/// 名字先认本机覆写（右键「自定义名称」起的），没有才回落到服务端那份——596 枚收藏里 571 枚官方根本没给名字。</summary>
public sealed partial class StickerItem : INotifyPropertyChanged
{
    private bool _isFavorite;
    private ImageSource? _image;
    private bool _imageLoaded;

    public StickerItem(ImSticker sticker, bool isFavorite)
    {
        Sticker = sticker;
        _isFavorite = isFavorite;
        bool animated = sticker.Animated && sticker.AnimateUrl.Length > 0;
        AnimationUrl = animated ? sticker.AnimateUrl : string.Empty;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ImSticker Sticker { get; }

    public string Id => Sticker.Id;

    /// <summary>这枚表情被自己起过的名字（空＝没起过）。对话框预填这一枚，不是 <see cref="DisplayName"/>，
    /// 免得把官方原名存成一枚覆写、以后清不干净。</summary>
    public string CustomName => ImStickerNameStore.NameOf(Sticker.Id);

    public string DisplayName
    {
        get
        {
            string custom = CustomName;
            return custom.Length > 0
                ? custom
                : Sticker.DisplayName.Length > 0 ? Sticker.DisplayName : "表情包";
        }
    }

    /// <summary>覆写名变了之后叫一声：同一枚表情可以同时摆在收藏/热门/最近好几格，每一格都要重读。</summary>
    public void RefreshName() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));

    /// <summary>
    /// 静图等格子真正实例化时才取；构造整页数据只算 id/url，不会把十几枚图一起塞进解码队列。
    /// 动图恒为 null，由 AnimatedSticker 独占那条播放链。
    /// </summary>
    public ImageSource? Image
    {
        get
        {
            if (_imageLoaded)
            {
                return _image;
            }

            _imageLoaded = true;
            if (AnimationUrl.Length == 0)
            {
                _image = MessageRow.ImageOf(Sticker.Url);
            }

            return _image;
        }
    }

    /// <summary>动图那一档的直链；空串＝这格走静图。</summary>
    public string AnimationUrl { get; }

    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (_isFavorite == value)
            {
                return;
            }

            _isFavorite = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FavoriteText)));
        }
    }

    public string FavoriteText => _isFavorite ? "取消收藏" : "收藏表情";
}

/// <summary>
/// 群聊信息面板里的一格成员：头像、昵称与副标题。
/// 资料还没回来时昵称留「群成员」，头像走 PersonPicture 的首字兜底，不编假名字。
/// </summary>
public sealed class GroupMemberItem
{
    public GroupMemberItem(
        string uid, string secUid, string name, string subtitle, string avatarUrl, bool isMe, int role)
    {
        Uid = uid;
        SecUid = secUid;
        Role = role;
        bool known = name.Length > 0;
        Name = known ? name : "群成员";
        Subtitle = known ? subtitle : string.Empty;
        Avatar = MessageRow.ImageOf(avatarUrl, 64);
        Initials = isMe ? "我" : known ? Name[..1] : "友";
    }

    public string Uid { get; }

    /// <summary>用户主页只认 sec_uid；成员表给的映射，资料接口回来后再补齐。</summary>
    public string SecUid { get; }

    public string Name { get; }

    /// <summary>备注名/群昵称已经进了 <see cref="Name"/> 时，第二行只放另一个真实名字。</summary>
    public string Subtitle { get; }

    public Visibility SubtitleVisibility =>
        Subtitle.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? Avatar { get; }

    public string Initials { get; }

    public int Role { get; }
}

/// <summary>
/// 群成员二级页的官方「has-a-group」分组对象：Key 是组头文字，Items 是成员行。
/// CollectionViewSource 通过 ItemsPath 指向 Items。类型必须标记
/// [GeneratedBindableCustomProperty] 且声明为 partial，否则 WinUI 在 CsWinRT 下
/// 取 Items 时会抛 ICustomProperty NotSupportedException。
/// </summary>
[Microsoft.UI.Xaml.Data.Bindable]
#if !HAS_UNO
[WinRT.GeneratedBindableCustomProperty]
#endif
public sealed partial class GroupMemberGroup
{
    public GroupMemberGroup(string key, IEnumerable<GroupMemberItem> members)
    {
        Key = key;
        Items = [.. members];
    }

    public string Key { get; }

    public List<GroupMemberItem> Items { get; }
}

/// <summary>
/// 群信息页成员卡里的一格：真实成员与「邀请成员」共用同一套格子尺寸。
/// 邀请格没有成员资料，只画一枚 accent 圆形加号。
/// </summary>
public sealed class GroupMemberTile
{
    private GroupMemberTile(GroupMemberItem? member)
    {
        Member = member;
    }

    public static GroupMemberTile ForMember(GroupMemberItem member) => new(member);

    public static GroupMemberTile Invite { get; } = new(null);

    public GroupMemberItem? Member { get; }

    public bool IsInvite => Member is null;

    public string Uid => Member?.Uid ?? string.Empty;

    public string Name => IsInvite ? "邀请成员" : Member!.Name;

    public ImageSource? Avatar => Member?.Avatar;

    public string Initials => Member?.Initials ?? string.Empty;

    public Visibility MemberVisibility => IsInvite ? Visibility.Collapsed : Visibility.Visible;

    public Visibility InviteVisibility => IsInvite ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>「邀请成员」弹层里的一个候选联系人：来自本机已有的单聊会话，不额外猜人。</summary>
public sealed class GroupInviteCandidate
{
    public GroupInviteCandidate(string uid, string secUid, string name, string avatarUrl)
    {
        Uid = uid;
        SecUid = secUid;
        Name = name.Length > 0 ? name : "抖音用户";
        Avatar = MessageRow.ImageOf(avatarUrl, 40);
        Initials = Name[..1];
    }

    public string Uid { get; }

    public string SecUid { get; }

    public string Name { get; }

    public ImageSource? Avatar { get; }

    public string Initials { get; }
}

/// <summary>
/// 右上角账号菜单 →「消息」弹出的右侧面板。会话列表 + 点进去的聊天窗：
/// 历史消息走 imapi get_by_conversation（向上翻页），发送走 /v1/message/send；
/// 表情走官方 emoji/list，表情包走 im/resources/emoticon/trending + 最近/收藏/搜索。
/// </summary>
public sealed partial class MessagesViewModel : INotifyPropertyChanged
{
    private readonly AppSettingsViewModel _settings;
    private readonly DispatcherQueue? _uiQueue;
    private readonly ChatTimeline _chatTimeline = new();
    private List<ImMessage> _chatMessages => _chatTimeline.Items;
    private ChatSessionScope? _chatSession;
    private int _chatSessionSequence;
    private string _dormantChatId = string.Empty;
    private int _chatRowsVersion;
    private readonly SemaphoreSlim _chatRenderGate = new(1, 1);
    private ChatContactDirectory _chatContacts = new();
    private readonly Dictionary<string, ImContact> _chatUsers = new(StringComparer.Ordinal);

    /// <summary>
    /// 聊天分享卡可用性缓存（awemeId → 状态；60 秒内不重复查，与官网 openIM 的 60s 缓存同口径）。
    /// 评论分享卡（105）另按「awemeId|commentId」记评论在不在。缓存跨会话保留，只在本号退出/重开时清。
    /// </summary>
    private readonly Dictionary<string, ShareCardStateCache> _shareCardStateCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CommentAvailabilityCache> _shareCommentCache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _shareCardStateInFlight = new(StringComparer.Ordinal);
    private readonly HashSet<string> _shareCommentInFlight = new(StringComparer.Ordinal);
    private bool _shareCardLookupRunning;
    private bool _shareCardLookupDirty;
    private const long ShareCardCacheTtlMs = 60_000;

    /// <summary>点开过「不可用提示」、已放回消息元数据的分享卡（按消息 ServerId）。跨重铺/切会话保留，Reset 清空。</summary>
    private readonly HashSet<long> _revealedBlockedShares = new();

    private readonly record struct ShareCardStateCache(ImShareCardState? State, long AtMs);

    private readonly record struct CommentAvailabilityCache(bool? Found, long AtMs);

    /// <summary>
    /// 正文 JSON 的后台解析缓存（server id → 已 Clone 的根元素）。Clone 出来的 JsonElement
    /// 不依赖原 JsonDocument 的生命周期，可以跨线程 Read；换会话/关窗时整表丢掉。
    /// 键里同时记正文与类型，消息被撤回后正文一变就自然失效。
    /// </summary>
    private ConcurrentDictionary<long, ParsedChatJson> _chatJsonCache = new();

    private sealed record ParsedChatJson(string Content, int MessageType, JsonElement Root);

    /// <summary>自己刚发出去的图片，本地解出来的那一份（按 server id 记）：回执不带可解码地址，重读历史后清掉。</summary>
    private readonly Dictionary<long, ImageSource> _localPhotos = new();

    private bool _isLoading;
    /// <summary>用户手动刷新会话列表的那一发还在路上：按钮连点/重入时直接挡掉。</summary>
    private bool _refreshingConversations;
    /// <summary>本代面板是否已把盘上快照的身份字段并进来（角标预取会先把行铺好，不能只看 Rows.Count）。</summary>
    private bool _snapshotApplied;
    private string _status = string.Empty;

    /// <summary>
    /// 远端那一版会话列表还在路上（本地快照已经铺好了）。列表底部那枚小转圈看它，
    /// 中央那枚大转圈仍是「一行都没有」时才出（<see cref="LoadingVisibility"/>）。
    /// </summary>
    private bool _remoteLoading;

    private ImConversation? _chat;
    private StreakBadge? _chatStreak;

    private CancellationToken ChatToken => _chatSession?.Token ?? CancellationToken.None;

    private int ChatSessionVersion => _chatSession?.Version ?? 0;

    internal int CurrentChatSessionVersion => ChatSessionVersion;

    internal string CurrentChatConversationId => _chat?.Id ?? string.Empty;

    private ChatSessionScope BeginChatSession(ImConversation conversation)
    {
        EndChatSession();
        var session = new ChatSessionScope(conversation, ++_chatSessionSequence);
        _chatSession = session;
        return session;
    }

    private void EndChatSession()
    {
        ChatSessionScope? session = _chatSession;
        _chatSession = null;
        _chatRefreshGen++;
        _groupMembersGen++;
        if (session is not null)
        {
            // Cancel/Dispose 会在调用线程上同步跑完所有登记回调——里面可能有在飞 HTTP 请求的中止
            // （实测一次返回按下去卡 141ms 全记在 EndSession 这一段），整段挪线程池，UI 那拍不等它。
            _ = Task.Run(() =>
            {
                try
                {
                    session.Dispose();
                }
                catch
                {
                    // 收尾失败不影响界面：这一代已经作废，回来的东西一律被代数挡掉
                }
            });
        }
    }

    private bool ChatSessionCurrent(int version, string conversationId) =>
        _chatSession is { } session
        && session.Version == version
        && session.IsCurrent(conversationId);

    /// <summary>一次发送的归属：面板关闭或换会话会抬发送代，旧请求回来只作废、不落账。</summary>
    private bool SendSessionCurrent(int sendGeneration, int sessionVersion, string conversationId) =>
        sendGeneration == _sendGeneration && ChatSessionCurrent(sessionVersion, conversationId);

    private void CancelPendingSend()
    {
        _sendGeneration++;
        _sending = false;
    }

    /// <summary>当前群聊成员资料这一代；换会话/关面板就抬一代，在飞的那发回来不许动新会话的集合。</summary>
    private int _groupMembersGen;
    private Task? _groupMembersTask;
    private bool _groupMembersLoading;
    private bool _groupMembersLoaded;
    private string _groupMembersStatus = string.Empty;
    private bool _groupSettingsBusy;
    private string _groupSettingsStatus = string.Empty;

    /// <summary>会话列表这一版是什么日期从服务端拉回来的。火花按天算，跨过本地零点就得重问一发；
    /// 同一天里重新打开面板吃那两分钟缓存不算脏。</summary>
    private DateOnly _streakDate = DateOnly.MinValue;

    /// <summary>火花重认在飞（一次 ~1MB 的初次同步）：别让连拍叠成几发。</summary>
    private bool _refreshingStreaks;

    /// <summary>发/收消息触发的那一发火花重认：连拍合并成最后一条之后的一发。</summary>
    private int _streakRefreshVersion;

    private bool _streakRefreshQueued;

    /// <summary>上一发重认落地的时刻（TickCount64）：连拍时两发之间至少隔 <see cref="StreakRefreshMinGapMs"/>。</summary>
    private long _streakRefreshedAt;

    /// <summary>面板开着才值得为重认火花去拉那 1MB；收起后推送还会来，等重开那一拍再对齐。</summary>
    private bool _panelOpen;

    /// <summary>头像角标预取的代：只有换号/退出（<see cref="Reset"/>）才抬，面板收起不抬——
    /// 角标要数，不管面板开没开。</summary>
    private int _dataGen;

    private bool _chatOpen;
    private bool _groupPageOpen;
    private bool _chatLoading;
    private bool _loadingOlder;

    /// <summary>
    /// 本地影子库先显之后，后台那一发「首屏补洞」还在飞。它和 2.5 秒轮询、向上翻页都会改
    /// <c>_chatMessages</c>，用一个独立闸门挡开；不复用 <c>_chatLoading</c>——那枚会让
    /// <c>ChatStatusVisibility</c>/<c>CanLoadOlder</c> 误判成「还在等首屏」，而此刻气泡已经可见了。
    /// </summary>
    private bool _chatRefreshing;

    /// <summary>每开一次会话抬一代：快速连点时，上一会话那发后台补洞回来不许动新会话的集合或闸门。</summary>
    private int _chatRefreshGen;

    /// <summary>
    /// 首屏只铺最新这一小段，更早的本地行由界面按固定间隔分批放行（见 RevealOlderChatRowsAsync）。
    /// Re 那种 50 条里一半是图/动画表情，一次性 realize 50 个容器就是进会话卡顿的主因。
    /// 2026-11-29 真机：10 行首帧要 219ms、UI 停顿 281ms（逐行 prepared 78→125ms，measure/arrange 再吃掉余下），
    /// 而第 2 次进同一会话是 0ms——纯粹是首建成本；降到 6 行把它摊给 50ms 一拍的填充。
    /// </summary>
    private const int ChatInitialRowCount = 6;

    /// <summary>_chatMessages 里前多少条暂时不上屏（窗口左端）。0 = 全量显示。</summary>
    private int _chatRenderStart;

    /// <summary>
    /// 当前这段没上屏的窗口是不是顶部预取回来的更早页。
    /// 这种窗口只许在顶部往上翻时小批放行，不能因为用户滚回底部就在头部插行，
    /// 否则 ItemsRepeater 的内容高度和跟底滚动会互相追。
    /// </summary>
    private bool _chatRenderFromOlderPage;

    private bool _sending;
    private int _sendGeneration;
    private string _chatStatus = string.Empty;
    private string _sendStatus = string.Empty;
    private long _olderCursor;
    private bool _hasMore;

    /// <summary>
    /// 当前屏是"从搜索命中的那一屏"，它后面还有一大段更新的消息没加载（中间是断的）。
    /// 这种屏**不许**让轮询把"最新一页"接上来：长度上会凭空长出一截（视口跟着抖），
    /// 而且轮询顺带会按当前屏最大 sort 报已读——那是 10 月的位，等于把已读位往回推。
    /// 回到最新一页（<see cref="LoadChatPageAsync"/> / 换会话）时清掉。
    /// </summary>
    private bool _atHistoryAnchor;

    /// <summary>已读上报的节流账：上一报的排序位与那一拍的毫秒计数（换会话时清空）。
    /// 聊天窗开着时每来一条都要报一次，但连着来消息（群里尤其明显）不该一发一条打服务端。</summary>
    private long _readReportUs;
    private long _readReportAt;
    private const long ReadReportGapMs = 3000;

    /// <summary>已读门槛（µs，命令 2000 问回来的）：单聊=对方的读位，群聊=已读成员里最落后的那格；
    /// 自己最后一条不超过它才亮「已读」。旁边记上一问的毫秒计数——官方面板也是隔一会儿问一发，
    /// 咱们按 15 秒一问，刚打开那一问必发（<c>_readAskAt = 0</c>）。</summary>
    private long _readUs;
    private long _readAskAt;
    private const long PeerReadGapMs = 15_000;

    /// <summary>这枚章要挂的读者头像（单聊 1 枚=对方，群聊最多 3 枚=已读的成员）与那两个字。</summary>
    private List<ImageSource?> _readAvatars = [];
    private string _readText = "已读";

    /// <summary>点「已读」弹的账号表（头像+名字）：单聊 1 条=对方，群聊最多 20 条=读到的成员。</summary>
    private List<(ImageSource? Avatar, string Name)> _readAccounts = [];

    /// <summary>给面板 code-behind 摆 Flyout 用的账号表（见 <see cref="Controls.MessagesPanel.OnReadClick"/>）。</summary>
    public IReadOnlyList<(ImageSource? Avatar, string Name)> CurrentReadAccounts => _readAccounts;

    /// <summary>已经推进列表、还没拿到回执的那条（行上挂 ProgressRing）；回执到了换成正式条目或摘掉。</summary>
    private ImMessage? _pendingMessage;

    /// <summary>点开过原文的撤回提示（记提示自己的 server id）；换会话/重置清空。</summary>
    private readonly HashSet<long> _expandedRecalls = [];

    /// <summary>
    /// 本机见过的消息副本（按 server id 收，先到先得）。撤回要露原文，而服务端一撤就把正文换掉，
    /// 只有撤回前收到的副本还算数；push 对所有会话都推，所以聊天窗没开也记得住。只在换号/重置时清。
    /// </summary>
    private readonly Dictionary<long, ImMessage> _seenMessages = [];
    private readonly Queue<long> _seenOrder = [];
    private const int SeenMessageCap = 2000;

    /// <summary>轮询互斥：聊天页与列表页各一枚，避免上一发没回来又叠一发。</summary>
    private bool _pollingChat;
    private bool _pollingList;

    /// <summary>面板每收起一次抬一代。在飞的拉取回来一看代对不上就不碰集合——面板都关了，那一发没有读者，
    /// 去动集合等于白折腾一次布局。</summary>
    private int _paneGen;

    /// <summary>收起面板时叫：作废所有在飞的拉取。</summary>
    public void CancelPendingWork() => _paneGen++;

    /// <summary>在飞的那一发回来时面板已经收掉了：丢掉这一发的结果，别去动集合。</summary>
    private bool WorkStale(int gen, string what, long startedAt)
    {
        if (gen == _paneGen)
        {
            return false;
        }

        App.Log($"MSG {what} 回来时面板已收（代 {gen}→{_paneGen}）· 用了 {Environment.TickCount64 - startedAt}ms · 结果丢掉");
        return true;
    }

    private IReadOnlyList<ImSticker> _stickers = [];
    private readonly ObservableRangeCollection<StickerItem> _stickerItems = [];
    private IReadOnlyList<StickerItem> _recentStickerView = [];
    private long _recentStickerRevision = -1;
    private Task<IReadOnlyList<ImSticker>>? _stickerTask;
    private Task<IReadOnlyList<EmojiItem>>? _emojiTask;

    /// <summary>表情表的后台对表（一次运行一发；盘上那份先用）。</summary>
    private Task? _emojiRefresh;
    private StickerSource _stickerPane = StickerSource.Trending;
    private string _stickerStatus = string.Empty;
    private bool _stickerLoading;
    private string _searchKeyword = string.Empty;
    private long _searchCursor;
    private bool _searchHasMore;

    /// <summary>第几发搜索在飞。防抖之后连着停两次手就会叠两发：回来时序号对不上最新那一发的，不碰集合——
    /// 否则两页结果交织摆在一起，续页游标还会被旧那一发盖歪。</summary>
    private int _searchSeq;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<MessageRow> Rows { get; } = [];

    public ObservableRangeCollection<ChatMessageRow> ChatRows { get; } = [];

    public MessagesViewModel(AppSettingsViewModel settings)
    {
        _settings = settings;
        _uiQueue = DispatcherQueue.GetForCurrentThread();
        ShareAutoSaveService.SavedCompleted += OnShareAutoSaved;
        _ = ShareAutoSaveService.EnsureSavedIndexReadyAsync();
        ChatRows.CollectionChanged += (_, _) => _chatRowsVersion++;
        _settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AppSettingsViewModel.ShareAutoSaveIncomingChats)
                or nameof(AppSettingsViewModel.ShareAutoSaveOutgoingChats))
            {
                Notify(nameof(ChatShareAutoSaveIncoming));
                Notify(nameof(ChatShareAutoSaveOutgoing));
            }
        };
    }

    /// <summary>群聊信息面板第一层成员卡：所有成员与「邀请成员」同级，按服务端顺序排。</summary>
    public ObservableCollection<GroupMemberTile> GroupMemberTiles { get; } = [];

    /// <summary>邀请成员弹层的候选联系人（本机单聊会话，排除已在群里的 uid）。</summary>
    public ObservableCollection<GroupInviteCandidate> GroupInviteCandidates { get; } = [];

    /// <summary>所有会话未读之和（标题栏头像角标的消息数）。由行上的 Unread 现算，
    /// 只在会话行增删/替换后重算——不要挂 CollectionChanged 逐条算，整表刷新会闪一串中间值。</summary>
    public int TotalUnread => _totalUnread;

    private int _totalUnread;

    private void RefreshTotalUnread()
    {
        int total = 0;
        foreach (MessageRow row in Rows)
        {
            total += row.Unread;
        }

        if (total == _totalUnread)
        {
            return;
        }

        _totalUnread = total;
        Notify(nameof(TotalUnread));
    }

    /// <summary>表情包面板当前这一页的格子（最近/收藏/热门/搜索结果共用）。</summary>
    public ObservableRangeCollection<StickerItem> StickerItems => _stickerItems;

    public string StickerStatus => _stickerStatus;

    public Visibility StickerStatusVisibility =>
        !_stickerLoading && _stickerStatus.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility StickerLoadingVisibility => _stickerLoading ? Visibility.Visible : Visibility.Collapsed;

    public Visibility StickerMoreVisibility =>
        _stickerPane == StickerSource.Search && _searchHasMore && !_stickerLoading ? Visibility.Visible : Visibility.Collapsed;

    public string Status => _status;

    // 居中的转圈只在"还没有东西可摆"时出现：拿"有一发在飞"当判据的话，会话列表早就铺好了，
    // 后台那一发（实测 0.8–4 秒）一在飞，圈就压在就绪的列表中间——现场行是 列表灯=True 列表数=44。
    // ── 消息面板搜索（用户 / 聊天两栏）────────────────────────────────
    private bool _searchActive;
    private int _searchTab;
    private string _userSearchStatus = string.Empty;
    private string _chatSearchStatus = string.Empty;
    private string _messageSearchText = string.Empty;
    private int _searchGen;

    /// <summary>与 SelectorBar 两项的顺序一致：用户在前、聊天在后，默认停在用户。</summary>
    public const int TabUsers = 0;
    public const int TabChats = 1;

    /// <summary>搜索框双向绑定的那一格：换号/退出时由 <see cref="Reset"/> 清空，输入框跟着回到空。</summary>
    public string MessageSearchText
    {
        get => _messageSearchText;
        set
        {
            if (_messageSearchText != value)
            {
                _messageSearchText = value;
                Notify(nameof(MessageSearchText));
            }
        }
    }

    /// <summary>「用户」栏：复用会话列表里的行对象，点一下直接开对应会话。</summary>
    public ObservableCollection<MessageRow> UserSearchResults { get; } = [];

    /// <summary>「聊天」栏：跨会话消息命中。结果集合用 ObservableCollection + XAML x:Bind。</summary>
    public ObservableCollection<MessageSearchHit> SearchResults { get; } = [];

    /// <summary>SelectorBar 只在搜索激活时露出来。</summary>
    public Visibility SearchTabsVisibility => _searchActive ? Visibility.Visible : Visibility.Collapsed;

    public Visibility UserResultVisibility =>
        _searchActive && _searchTab == TabUsers ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ChatResultVisibility =>
        _searchActive && _searchTab == TabChats ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ConversationListVisibility => _searchActive ? Visibility.Collapsed : Visibility.Visible;

    public Visibility SearchStatusVisibility =>
        _searchActive && SearchStatus.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>两栏各记各的空态，切页签时状态文字跟着换。</summary>
    public string SearchStatus => _searchTab == TabUsers ? _userSearchStatus : _chatSearchStatus;

    /// <summary>SelectorBar 选中项变化时由面板调用；两栏结果早已算齐，这里只切可见性。</summary>
    public void SetSearchTab(int tab)
    {
        int next = tab == TabChats ? TabChats : TabUsers;
        if (_searchTab == next)
        {
            return;
        }

        _searchTab = next;
        NotifySearchState();
    }

    /// <summary>
    /// 一次输入把两栏结果都算齐：用户栏纯内存匹配会话列表（昵称 / 对端 uid），聊天栏读影子库
    ///（FTS5 trigram，少于 3 字由 Store 自动回退 LIKE）。切 SelectorBar 只切可见性，不再重查。
    /// 防抖放在这里而不是面板定时器：连打时靠 <c>_searchGen</c> 作废旧发，回车传
    /// <paramref name="immediate"/> 跳过等待。读库整段挪后台，搜再大的库也不压 UI 线程。
    /// </summary>
    public async Task SearchMessagesAsync(string keyword, bool immediate = false)
    {
        int gen = ++_searchGen;
        string kw = keyword.Trim();
        if (kw.Length == 0)
        {
            _searchActive = false;
            _userSearchStatus = string.Empty;
            _chatSearchStatus = string.Empty;
            UserSearchResults.Clear();
            SearchResults.Clear();
            NotifySearchState();
            return;
        }

        _searchActive = true;
        _userSearchStatus = "搜索中…";
        _chatSearchStatus = "搜索中…";
        NotifySearchState();

        // ① 用户栏：会话列表本来就在内存里，不用等读库，先摆出来。
        // 三路匹配：显示名（备注名优先）、账号原名（被备注名遮住的那个昵称）、对端 uid。
        UserSearchResults.Clear();
        foreach (MessageRow row in Rows)
        {
            bool hit = row.Title.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || row.Nickname.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || (row.Conversation.PeerUid is { Length: > 0 } uid
                    && uid.Contains(kw, StringComparison.Ordinal));
            if (hit)
            {
                UserSearchResults.Add(row);
            }
        }

        _userSearchStatus = UserSearchResults.Count == 0 ? "没有找到相关用户" : string.Empty;
        NotifySearchState();

        if (!immediate)
        {
            await Task.Delay(200);
            if (gen != _searchGen)
            {
                return;
            }
        }

        // ② 聊天栏：跨会话全文搜索，命中后带出真实时间并定位到那一条。
        IReadOnlyList<ImMessageStore.Hit> hits = await Task.Run(() => ImMessageStore.Search(kw, 50));
        if (gen != _searchGen)
        {
            return;
        }

        SearchResults.Clear();
        foreach (ImMessageStore.Hit hit in hits)
        {
            MessageRow? row = Rows.FirstOrDefault(r => r.Conversation.Id == hit.ConversationId);
            SearchResults.Add(new MessageSearchHit(
                hit.ConversationId,
                // 本地历史库里可能还留着「已不在当前 31 个会话里」的旧会话：标出来，
                // 点不动总比静默无反应好。完整的会话元数据要等历史记录那一步落库。
                row?.Title ?? "（会话已不在列表）",
                hit.Preview,
                // SortUs 是服务端以 2023-01-01 为原点的相对排序序号，不是 Unix 时间；
                // 拿它 /1e6 会把所有命中显示成 2023年1月1日。显示时间只认 time_ms。
                hit.TimeMs > 0 ? RelativeTime.Format(hit.TimeMs / 1000) : string.Empty,
                hit.ServerId,
                hit.SortUs,
                row));
        }

        _chatSearchStatus = SearchResults.Count == 0 ? "没有找到相关消息" : string.Empty;
        NotifySearchState();
    }

    private void NotifySearchState()
    {
        Notify(nameof(SearchTabsVisibility));
        Notify(nameof(UserResultVisibility));
        Notify(nameof(ChatResultVisibility));
        Notify(nameof(ConversationListVisibility));
        Notify(nameof(SearchStatusVisibility));
        Notify(nameof(SearchStatus));
        Notify(nameof(MessageSearchText));
        Notify(nameof(LoadingVisibility));
        Notify(nameof(StatusVisibility));
    }

    // ── 会话内历史搜索（聊天页顶部那颗按钮）─────────────────────────────
    // 和上面那套「列表页跨会话搜索」是两件事：这里只搜当前会话，整面盖住聊天区，
    // 点命中就重开这个会话并定位到那条（复用 OpenChatAsync 的锚点分支）。

    private bool _historySearchActive;
    private string _historySearchText = string.Empty;
    private string _historySearchStatus = string.Empty;
    private MessageKindFilter _historyFilter = MessageKindFilter.All;
    private int _historySearchGen;

    /// <summary>面板上五枚分类按钮的选中态：OneWay 喂 IsChecked，翻转一律走 <see cref="ToggleHistoryFilter"/>。</summary>
    public bool HistoryFilterText => _historyFilter == MessageKindFilter.Text;

    public bool HistoryFilterSticker => _historyFilter == MessageKindFilter.Sticker;

    public bool HistoryFilterPhoto => _historyFilter == MessageKindFilter.Photo;

    public bool HistoryFilterShare => _historyFilter == MessageKindFilter.Share;

    public bool HistoryFilterMerge => _historyFilter == MessageKindFilter.Merge;

    /// <summary>
    /// 一档分类的取数形状：报文里的 message_type 白名单、结果区铺缩略图还是文字列表、
    /// 没封面时格子正中那句占位。三样绑在一处——加一档只改这一张表，别再去四个 switch 里各改一遍。
    /// 类型白名单与 <c>ChatMessageRow.Kind</c> 同一口径：只收那份判定真画得出来的类型，
    /// 点进命中不会看到一条被画成「消息」的行。文字消息里的 [码] 表情仍算文字
    /// （服务端没给它单独类型），所以归不到「表情」这一档。
    /// </summary>
    private readonly record struct HistoryShape(int[] Types, bool Media, string Placeholder);

    private static HistoryShape ShapeOf(MessageKindFilter filter) => filter switch
    {
        MessageKindFilter.Text => new([7, 714], false, string.Empty),
        MessageKindFilter.Sticker => new([5], true, "[表情]"),
        MessageKindFilter.Photo => new([27], true, "[图片]"),
        MessageKindFilter.Share => new([8, 68, 77, 105, 110, 168], true, "[分享]"),
        MessageKindFilter.Merge => new([136], false, string.Empty),
        _ => new([], false, string.Empty),
    };

    /// <summary>点一枚分类按钮：同一枚再点一次就是取消，回「不限类型」。</summary>
    public void ToggleHistoryFilter(MessageKindFilter filter) =>
        ApplyHistoryFilter(_historyFilter == filter ? MessageKindFilter.All : filter);

    private void ApplyHistoryFilter(MessageKindFilter filter)
    {
        if (_historyFilter == filter)
        {
            return;
        }

        _historyFilter = filter;
        NotifyHistoryFilter();

        // 换类型就是换一份结果，立刻重查：有词走「词 + 类型」，没词就只按类型翻历史。
        _ = SearchHistoryAsync(_historySearchText, immediate: true);
    }

    /// <summary>搜索框双向绑定的那一格；收起面板时清空，输入框跟着回空。</summary>
    public string HistorySearchText
    {
        get => _historySearchText;
        set
        {
            if (_historySearchText != value)
            {
                _historySearchText = value;
                Notify(nameof(HistorySearchText));
            }
        }
    }

    /// <summary>当前会话里的命中，按真实时间倒序。行对象留 null：这里不需要会话名。</summary>
    public ObservableCollection<MessageSearchHit> HistoryResults { get; } = [];

    /// <summary>表情 / 图片 / 分享内容这三档的缩略图格，由虚拟化面板铺；其余档看不到它。</summary>
    public ObservableCollection<HistoryMediaItem> HistoryMedia { get; } = [];

    /// <summary>
    /// 这三类内容本身就是一张图，摆文字列表意义不大：改成缩略图网格（虚拟化面板只解看得见的那几格）。
    /// 文字与聊天记录仍是列表——那两样没有封面可铺。口径统一在 <see cref="ShapeOf"/> 那张表里。
    /// </summary>
    public bool HistoryMediaMode => ShapeOf(_historyFilter).Media;

    public Visibility HistoryMediaVisibility =>
        _historySearchActive && HistoryMediaMode ? Visibility.Visible : Visibility.Collapsed;

    public Visibility HistoryListVisibility =>
        _historySearchActive && !HistoryMediaMode ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>整面盖住聊天区（含输入栏），与合并转发查看器同一层级。</summary>
    public Visibility HistorySearchVisibility =>
        _historySearchActive ? Visibility.Visible : Visibility.Collapsed;

    public string HistorySearchStatus => _historySearchStatus;

    public Visibility HistorySearchStatusVisibility =>
        _historySearchActive && _historySearchStatus.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public void OpenHistorySearch()
    {
        if (_chat is null)
        {
            return;
        }

        // 每次打开都是干净的一面：上次残留的词、类型、结果一并清掉（面板可能会被 Suspend 收起，
        // 那条路不走 CloseHistorySearch）。
        ResetHistoryState();
        _historySearchActive = true;
        _historySearchStatus = "输入关键词，或点上面某一类消息";
        NotifyHistorySearch();
    }

    public void CloseHistorySearch()
    {
        if (!_historySearchActive && _historySearchText.Length == 0 && _historyFilter == MessageKindFilter.All
            && HistoryResults.Count == 0 && HistoryMedia.Count == 0)
        {
            return;
        }

        _historySearchActive = false;
        ResetHistoryState();
        NotifyHistorySearch();
    }

    /// <summary>把这一面搜出来的东西全清掉（含在飞那一发的作废号）；<c>_historySearchActive</c> 由调用方管。</summary>
    private void ResetHistoryState()
    {
        _historySearchText = string.Empty;
        _historySearchStatus = string.Empty;
        _historyFilter = MessageKindFilter.All;
        _historySearchGen++;   // 作废在飞的那一发，别把上一次/上一个会话的命中铺回来
        HistoryResults.Clear();
        HistoryMedia.Clear();
    }

    /// <summary>
    /// 只在当前会话里搜本地库。范围是本机已经缓存下来的消息——没缓存过的更早历史搜不到，
    /// 所以空态文案要把这句说明白，别让人以为搜的是服务端全量。
    /// 选了分类时：有关键词就「词 + 类型」一起卡，没关键词就只按类型翻（<see cref="ImMessageStore.Browse"/>）。
    /// 表情 / 图片 / 分享那三档填的是缩略图格，不填文字列表。
    /// </summary>
    public async Task SearchHistoryAsync(string keyword, bool immediate = false)
    {
        int gen = ++_historySearchGen;
        string kw = keyword.Trim();
        HistoryShape shape = ShapeOf(_historyFilter);
        int[] types = shape.Types;
        bool media = shape.Media;
        if (kw.Length == 0 && types.Length == 0)
        {
            HistoryResults.Clear();
            HistoryMedia.Clear();
            _historySearchStatus = "输入关键词，或点上面某一类消息";
            NotifyHistorySearch();
            return;
        }

        if (_chat is not { } chat)
        {
            return;
        }

        _historySearchStatus = "搜索中…";
        NotifyHistorySearch();

        if (!immediate)
        {
            await Task.Delay(200);
            if (gen != _historySearchGen)
            {
                return;
            }
        }

        string cid = chat.Id;
        // 一次取多少条由设置里的「历史搜索条数」定（默认 100，与加这枚设置之前一致）。
        int limit = App.Settings.SelectedMessageHistoryLimit.Count;
        IReadOnlyList<ImMessageStore.Hit> hits = await Task.Run(() => kw.Length == 0
            ? ImMessageStore.Browse(cid, types, limit)
            : ImMessageStore.Search(kw, limit, cid, types.Length > 0 ? types : null, withContent: media));
        if (gen != _historySearchGen)
        {
            return;
        }

        HistoryResults.Clear();
        HistoryMedia.Clear();

        if (media)
        {
            foreach (ImMessageStore.Hit hit in hits)
            {
                HistoryMedia.Add(BuildMediaRow(cid, hit, shape.Placeholder));
            }
        }
        else
        {
            foreach (ImMessageStore.Hit hit in hits)
            {
                HistoryResults.Add(BuildTextHit(cid, hit));
            }
        }

        int count = media ? HistoryMedia.Count : HistoryResults.Count;
        _historySearchStatus = count == 0
            ? kw.Length == 0 ? "本机缓存里没有这类消息（更早的历史还没下载）" : "本机缓存里没找到（更早的历史还没下载）"
            : string.Empty;
        NotifyHistorySearch();

        // 首屏那三行（9 格）直接取，不等 UI 那两条事件来回一趟；后面仍按需（虚拟化只解看得见的）。
        int warm = Math.Min(9, HistoryMedia.Count);
        for (int i = 0; i < warm; i++)
        {
            HistoryMedia[i].EnsureThumbnail();
        }

        if (media)
        {
            HistoryMediaItem? first = HistoryMedia.Count > 0 ? HistoryMedia[0] : null;
            App.Log($"MSG 历史缩略图 铺格 共={HistoryMedia.Count} 预取={warm} " +
                $"首址={(first is null ? "-" : first.HasThumbUrl ? "有" : "空")} 首图={(first?.Thumbnail is null ? "无" : "有")}");
        }
    }

    /// <summary>
    /// 一条命中 → 一格缩略图。取封面的形状与聊天里画卡片同一条路（<c>ChatMessageRow.ThumbOf</c>），
    /// 这里只补格子底下那行小字：分享卡放标题（没标题退回时间），表情与图片放时间。
    /// </summary>
    private static HistoryMediaItem BuildMediaRow(string conversationId, ImMessageStore.Hit hit, string placeholder)
    {
        (ImThumb thumb, string title) = ChatMessageRow.ThumbOf(hit.MessageType, hit.Content);
        string time = TimeTextOf(hit);
        bool titled = hit.MessageType != 5 && hit.MessageType != 27;
        return new HistoryMediaItem(
            conversationId, hit.ServerId, hit.SortUs,
            titled && title.Length > 0 ? title : time, time, placeholder, thumb);
    }

    /// <summary>
    /// 一条命中 → 一行文字结果。摘要被折成空时按类型补一枚标签（富媒体在 <c>PreviewOf</c> 里
    /// 本来就会折成 [图片]/[表情] 这类词），免得分类翻出来一行什么都没有。
    /// </summary>
    private static MessageSearchHit BuildTextHit(string conversationId, ImMessageStore.Hit hit) =>
        new(conversationId, string.Empty,
            hit.Preview.Length > 0 ? hit.Preview : Douyin.Feed.ImTypeLabel(hit.MessageType),
            TimeTextOf(hit), hit.ServerId, hit.SortUs, null);

    /// <summary>与列表页同口径：只认 time_ms，别拿 sort_us（那是 2023 起点的序号）。</summary>
    private static string TimeTextOf(ImMessageStore.Hit hit) =>
        hit.TimeMs > 0 ? RelativeTime.Format(hit.TimeMs / 1000) : string.Empty;

    /// <summary>点命中：收起面板，把这个会话重开到命中那条所在的一屏（定位与高亮由调用方接）。</summary>
    public Task OpenHistoryHitAsync(MessageSearchHit hit) =>
        ReopenChatAtAsync(hit.ConversationId, hit.ServerId, hit.SortUs);

    /// <summary>点一格缩略图：与点一条文字命中同一件事，只是入口不同。</summary>
    public Task OpenHistoryMediaHitAsync(HistoryMediaItem item) =>
        ReopenChatAtAsync(item.ConversationId, item.ServerId, item.SortUs);

    /// <summary>
    /// 会话内搜索的范围就是这个会话，所以重开只需要"哪一条"——会话行只为把标题与火花带进聊天页头，
    /// 列表里找不到（会话已被移出列表）就拿当前会话现造一个。
    /// </summary>
    private async Task ReopenChatAtAsync(string conversationId, long serverId, long sortUs)
    {
        if (_chat is not { } chat || !string.Equals(chat.Id, conversationId, StringComparison.Ordinal))
        {
            return;
        }

        MessageRow row = Rows.FirstOrDefault(r => r.Conversation.Id == chat.Id) ?? new MessageRow(chat);
        CloseHistorySearch();
        await OpenChatAsync(row, sortUs, serverId);
    }

    /// <summary>五枚分类按钮的选中态（OneWay 喂 IsChecked）。</summary>
    private static readonly string[] HistoryFilterProps =
    [
        nameof(HistoryFilterText), nameof(HistoryFilterSticker), nameof(HistoryFilterPhoto),
        nameof(HistoryFilterShare), nameof(HistoryFilterMerge),
    ];

    /// <summary>跟着分类走的那几格：网格/列表二选一与网格本身的可见性。</summary>
    private static readonly string[] HistoryLayoutProps =
    [
        nameof(HistoryMediaMode), nameof(HistoryMediaVisibility), nameof(HistoryListVisibility),
    ];

    private void NotifyHistoryFilter()
    {
        foreach (string name in HistoryFilterProps)
        {
            Notify(name);
        }

        foreach (string name in HistoryLayoutProps)
        {
            Notify(name);
        }
    }

    private void NotifyHistorySearch()
    {
        Notify(nameof(HistorySearchVisibility));
        Notify(nameof(ChatPageVisibility));   // 单列下历史页盖住聊天窗，聊天本体要让位
        Notify(nameof(HistorySearchStatus));
        Notify(nameof(HistorySearchStatusVisibility));
        Notify(nameof(HistorySearchText));
        NotifyHistoryFilter();
    }

    public Visibility LoadingVisibility =>
        _isLoading && Rows.Count == 0 && !_searchActive ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 列表底部那枚小转圈：本地快照已经上屏、远端这一版还在路上。
    /// 一行都没有时不出——那会儿中央大圈正转着，两个圈一起来很傻。
    /// </summary>
    public Visibility RemoteLoadingVisibility =>
        _remoteLoading && Rows.Count > 0 && !_searchActive ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>底部那枚圈的动画开关：收起时连动画一起停，别让一枚看不见的圈继续吃帧。</summary>
    public bool RemoteLoadingActive => _remoteLoading;

    public Visibility StatusVisibility =>
        !_isLoading && _status.Length > 0 && !_searchActive ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ListVisibility => _chatOpen ? Visibility.Collapsed : Visibility.Visible;

    public Visibility ChatVisibility => _chatOpen ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 聊天窗本体的可见性。群信息/群成员二级页、会话内历史搜索页打开时都先收起聊天窗，
    /// 让透明二级页只透出面板根部的亚克力底，而不是把下面的消息文字一起透上来。
    /// </summary>
    public Visibility ChatPageVisibility =>
        _chatOpen && !_groupPageOpen && !_historySearchActive ? Visibility.Visible : Visibility.Collapsed;

    public void SetGroupPageOpen(bool open)
    {
        if (_groupPageOpen == open)
        {
            return;
        }

        _groupPageOpen = open;
        Notify(nameof(ChatPageVisibility));
    }

    public Visibility ChatLoadingVisibility =>
        _chatLoading && ChatRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ChatStatusVisibility =>
        !_chatLoading && _chatStatus.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>界面滚到顶部时读这一格决定还要不要再补一段历史。</summary>
    internal bool CanLoadOlder =>
        (_hasMore || _chatRenderStart > 0)
        && !_chatLoading
        && !_chatRefreshing;

    /// <summary>服务端还有更早页，且本地窗口已经全部放完，可以在接近顶部时先预取。</summary>
    internal bool CanPrefetchOlder =>
        _hasMore
        && _chatRenderStart == 0
        && !_chatLoading
        && !_loadingOlder
        && !_chatRefreshing;

    /// <summary>还没上屏的更早行数（0 = 本地这一页已经全铺开）。</summary>
    internal int ChatRenderRemaining => _chatRenderStart;

    /// <summary>滚回底部时要不要继续放行首屏本地窗口（预取旧页不算）。</summary>
    internal bool CanRevealAtBottom => _chatRenderStart > 0 && !_chatRenderFromOlderPage;

    /// <summary>
    /// 分批放行更早的本地行：界面用一个短间隔定时器每次叫几条，避免 50 条一次性
    /// 涌进 ListView 造成一次长布局。返回是否还有没放完的行。
    /// </summary>
    internal async Task<bool> RevealOlderChatRowsAsync(int count)
    {
        if (_chat is not { } chat
            || _chatSession is not { } session
            || _chatLoading || count <= 0 || _chatRenderStart <= 0)
        {
            return false;
        }

        int before = _chatRenderStart;
        int from = Math.Max(0, before - count);
        ImMessage[] messages = _chatTimeline.Snapshot();
        int rowsVersion = _chatRowsVersion;
        ChatRowBuildContext context = SnapshotRowBuildContext(chat);
        long startedAt = Environment.TickCount64;
        bool gateHeld = false;
        try
        {
            List<ChatMessageRow> added = await Task.Run(
                () => BuildOlderChatRows(context, messages, from, before, RecalledServerIds(messages)),
                session.Token);

            await _chatRenderGate.WaitAsync(session.Token);
            gateHeld = true;
            if (!ChatSessionCurrent(session.Version, chat.Id) || _chatLoading || _chatRenderStart <= 0)
            {
                return false;
            }

            if (rowsVersion != _chatRowsVersion || before != _chatRenderStart)
            {
                return _chatRenderStart > 0;
            }

            _chatRenderStart = from;
            if (_chatRenderStart == 0)
            {
                _chatRenderFromOlderPage = false;
            }

            ChatRows.InsertRange(0, added);

            if (added.Count > 0 && ChatRows.Count > added.Count)
            {
                ChatMessageRow firstOld = ChatRows[added.Count];
                ChatMessageRow lastNew = added[^1];
                firstOld.SetHeaderShown(
                    firstOld.SourceTimeMs == 0
                    || firstOld.SourceTimeMs - lastNew.SourceTimeMs >= 5 * 60 * 1000
                    || firstOld.SourceSenderUid != lastNew.SourceSenderUid);
            }

            MergeChatTimes();
            KickShareCardLookups();
            // 这里不再抬 NotifyChatState：这一发只改了 _chatRenderStart，界面上没有一条绑定读它
            // （CanLoadOlder 只在代码里用）。整组 25 条 PropertyChanged 里有 ChatVisibility /
            // ChatPageVisibility 两条，MessagesPanel 收到会跑 ApplyDetachedMode 重摆一次
            // RightSplit 的 DisplayMode / OpenPaneLength——50ms 一拍的填充里就是白白的布局抖动。
            App.Log($"MSG 历史填充 · +{added.Count} 条 · 后台 {Environment.TickCount64 - startedAt}ms");
            return _chatRenderStart > 0;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            App.Log("MSG 历史填充后台构建失败 · " + ex.Message);
            return false;
        }
        finally
        {
            if (gateHeld)
            {
                _chatRenderGate.Release();
            }
        }
    }

    private List<ChatMessageRow> BuildOlderChatRows(
        ChatRowBuildContext context,
        IReadOnlyList<ImMessage> messages,
        int from,
        int to,
        HashSet<long> recalled)
    {
        long previous = 0;
        string previousSender = string.Empty;
        for (int i = from - 1; i >= 0; i--)
        {
            ImMessage candidate = messages[i];
            if (IsHiddenRow(candidate, recalled))
            {
                continue;
            }

            previous = ChatMessageRow.TimeOf(candidate);
            previousSender = candidate.SenderUid;
            break;
        }

        var added = new List<ChatMessageRow>(Math.Max(0, to - from));
        for (int i = from; i < to; i++)
        {
            ImMessage message = messages[i];
            if (IsHiddenRow(message, recalled))
            {
                continue;
            }

            added.Add(CreateRow(context, message, previous, previousSender));
            previous = ChatMessageRow.TimeOf(message);
            previousSender = message.SenderUid;
        }

        return added;
    }

    public string ChatTitle => _chat?.Title is { Length: > 0 } title ? title : "抖音用户";

    /// <summary>聊天页头里的火花：与列表行用的是同一份会话数据，换会话时换。</summary>
    public StreakBadge? ChatStreak => _chatStreak;

    public Visibility ChatStreakVisibility => _chatStreak?.Visibility ?? Visibility.Collapsed;

    /// <summary>页头标题的宽度上限：有火花时让出右侧那一格，免得长昵称把火花挤出按钮底下。</summary>
    public double ChatTitleMaxWidth =>
        _chatStreak is { Visibility: Visibility.Visible } ? 150 : double.PositiveInfinity;

    public string ChatInitials => ChatTitle[..1];

    public ImageSource? ChatAvatar => _chat is null ? null : MessageRow.ImageOf(_chat.AvatarUrl);

    /// <summary>当前会话是不是群聊：聊天头「更多」据此分流到群信息页或单聊的通用设置页。</summary>
    public bool ChatIsGroup => _chat?.Type == 2;

    public string ChatGroupMemberCountText
    {
        get
        {
            int count = GroupMemberTotal;
            int limit = _chat?.MemberLimit ?? 0;
            if (count > 0)
            {
                return limit > 0 ? $"{count}/{limit}" : $"{count} 人";
            }

            return limit > 0 ? $"—/{limit}" : "—";
        }
    }

    public int GroupMemberTotal =>
        GroupMemberTiles.Count(static tile => tile.Member is not null);

    public bool GroupAddMemberEnabled
    {
        get
        {
            int limit = _chat?.MemberLimit ?? 0;
            return limit <= 0 || GroupMemberTotal < limit;
        }
    }

    public bool ChatGroupMuted => _chat?.IsMuted ?? false;

    public bool ChatGroupPinned => _chat?.IsPinned ?? false;

    /// <summary>
    /// 当前聊天「更多」面板里的两枚分享自动保存开关：按会话记在设置的两份清单里，
    /// 设置 → 消息页只读展示这两份清单，不直接改开关。
    /// </summary>
    public bool ChatShareAutoSaveIncoming
    {
        get => _chat is { } chat && _settings.IsShareAutoSaveIncomingEnabled(chat.Id);
        set
        {
            if (_chat is { } chat)
            {
                _settings.SetShareAutoSaveIncoming(chat, value);
            }
        }
    }

    public bool ChatShareAutoSaveOutgoing
    {
        get => _chat is { } chat && _settings.IsShareAutoSaveOutgoingEnabled(chat.Id);
        set
        {
            if (_chat is { } chat)
            {
                _settings.SetShareAutoSaveOutgoing(chat, value);
            }
        }
    }

    public Visibility GroupMemberListEmptyVisibility =>
        _chat?.Type == 2 && _groupMembersLoaded && !_groupMembersLoading
            && GroupMemberTotal == 0
            && _groupMembersStatus.Length == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

    public bool GroupSettingsBusy => _groupSettingsBusy;

    public Visibility GroupSettingsBusyVisibility =>
        _groupSettingsBusy ? Visibility.Visible : Visibility.Collapsed;

    public string GroupSettingsStatus => _groupSettingsStatus;

    public Visibility GroupSettingsStatusVisibility =>
        !_groupSettingsBusy && _groupSettingsStatus.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string GroupMembersStatus => _groupMembersStatus;

    public Visibility GroupMembersStatusVisibility =>
        !_groupMembersLoading && _groupMembersStatus.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string ChatGroupIdText =>
        _chat is { Type: 2 } chat
            ? chat.ShortId > 0 ? chat.ShortId.ToString() : chat.Id
            : string.Empty;

    public Visibility ChatGroupIdVisibility =>
        _chat is { Type: 2 } && ChatGroupIdText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string ChatGroupRecentText =>
        _chat is { Type: 2, LastTimeMs: > 0 } chat ? RelativeTime.Format(chat.LastTimeMs / 1000) : string.Empty;

    public Visibility ChatGroupRecentVisibility =>
        ChatGroupRecentText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public bool GroupMembersLoadingActive => _groupMembersLoading;

    public Visibility GroupMembersLoadingVisibility =>
        _groupMembersLoading ? Visibility.Visible : Visibility.Collapsed;

    public Visibility GroupMembersEmptyVisibility =>
        _chat?.Type == 2 && !_groupMembersLoading && GroupMemberTotal == 0 && _groupMembersStatus.Length == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

    public string ChatStatus => _chatStatus;

    public string SendStatus => _sendStatus;

    public Visibility SendStatusVisibility => _sendStatus.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    // ── 多选模式 ────────────────────────────────────────────────────────────────
    /// <summary>勾上了哪几条（按 server id 记，不存行对象）：翻更早、推送来新条都会整表重建行，
    /// 存对象引用一重建就成一堆僵尸；id 是这条消息在这台机器上的唯一身份。</summary>
    private readonly HashSet<long> _selectedIds = [];
    private bool _selecting;

    public bool IsSelecting => _selecting;

    /// <summary>底部命令条：多选进行中顶掉输入框那一格。</summary>
    public Visibility SelectBarVisibility => _selecting ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ComposerVisibility => _selecting ? Visibility.Collapsed : Visibility.Visible;

    public string SelectedText => "已选 " + _selectedIds.Count + " 条";

    public bool HasSelection => _selectedIds.Count > 0;

    /// <summary>当前勾上的那些行（按聊天顺序）。列表里没在摆的行（翻走了）不算——勾选状态按 id 记，
    /// 但动作只能作用在已经读回来的这几条上，不拿 id 去猜一条屏幕上没有的消息。</summary>
    public IReadOnlyList<ChatMessageRow> SelectedRows =>
        ChatRows.Where(static r => r.IsSelected).ToList();

    /// <summary>进多选：从菜单里那枚「多选」进来，或点行首勾选框直接进（后者由 ToggleSelect 自己拉）。</summary>
    public void BeginSelect(ChatMessageRow? seed = null)
    {
        if (seed is not null && seed.CanSelect)
        {
            _selectedIds.Add(seed.ServerId);
        }

        if (_selecting)
        {
            NotifySelectState();
            return;
        }

        _selecting = true;
        ApplySelectStateToRows();
        NotifySelectState();
    }

    /// <summary>退多选：勾选账本清空（下一次进来从零开始，别留着上一屏的勾选）。</summary>
    public void ExitSelect()
    {
        if (!_selecting && _selectedIds.Count == 0)
        {
            return;
        }

        _selecting = false;
        _selectedIds.Clear();
        _selectedIds.TrimExcess();
        ApplySelectStateToRows();
        NotifySelectState();
    }

    /// <summary>点行首勾选框：换勾选状态。第一下就进多选模式，最后一勾掉下去就自动退出（不留一条空命令条）。</summary>
    public void ToggleSelect(ChatMessageRow row)
    {
        if (!row.CanSelect)
        {
            return;
        }

        if (!_selectedIds.Remove(row.ServerId))
        {
            _selectedIds.Add(row.ServerId);
        }

        if (!_selecting && _selectedIds.Count > 0)
        {
            _selecting = true;
        }

        if (_selectedIds.Count == 0)
        {
            ExitSelect();
            return;
        }

        ApplySelectStateToRows();
        NotifySelectState();
    }

    /// <summary>动作做完（转发/撤回/删除成功）之后收场：清勾选并退模式。</summary>
    public void FinishSelectAction(string note)
    {
        ExitSelect();
        SetSendNote(note);
    }

    /// <summary>把模式与勾选状态贴到每一行上——整表重建之后必须再叫一次，否则翻一页消息勾选框就没了。</summary>
    private void ApplySelectStateToRows()
    {
        foreach (ChatMessageRow row in ChatRows)
        {
            row.SetSelectMode(_selecting);
            row.SetSelected(_selecting && _selectedIds.Contains(row.ServerId));
        }
    }

    private void NotifySelectState()
    {
        Notify(nameof(IsSelecting));
        Notify(nameof(SelectBarVisibility));
        Notify(nameof(ComposerVisibility));
        Notify(nameof(SelectedText));
        Notify(nameof(HasSelection));
    }

    // ── 引用回复（官网菜单第一项「回复」）───────────────────────────────
    private ChatMessageRow? _replyTo;

    /// <summary>输入框上方那条引用条：只有点过某行的「回复」才出来。</summary>
    public Visibility ReplyBarVisibility => _replyTo is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>引用条上的字：「昵称：摘要」，摘要与会话列表同一口径（<c>ImPreview</c>），不另拼一份。</summary>
    public string ReplyQuoteText => _replyTo is null ? string.Empty : ReplyQuoteOf(_replyTo);

    /// <summary>点「回复」：把这一行挂到输入框上方，不立刻发（官网也是回到输入框接着打字）。</summary>
    public void BeginReply(ChatMessageRow row)
    {
        _replyTo = row;
        NotifyReplyState();
    }

    /// <summary>撤掉引用条：点 X、发成功、换会话都走这一手。</summary>
    public void CancelReply()
    {
        if (_replyTo is null)
        {
            return;
        }

        _replyTo = null;
        NotifyReplyState();
    }

    private void NotifyReplyState()
    {
        Notify(nameof(ReplyBarVisibility));
        Notify(nameof(ReplyQuoteText));
    }

    /// <summary>引用条与发出去那串 hint 共用的一句「昵称：摘要」。</summary>
    private string ReplyQuoteOf(ChatMessageRow row)
    {
        string name = SenderLabelOf(row);
        string summary = Douyin.Feed.ImPreview(row.Source).Trim();
        return name.Length > 0 && summary.Length > 0 ? name + "：" + summary : summary;
    }

    /// <summary>被引用那条的署名：自己的那条写**真昵称**（界面上那枚「我」是给自己看的，
    /// 发出去对方会看见一个「我」）；对方的那条沿用行上已经认出来的名字。
    /// 合并转发那张卡的预览行署名也是这个口径，所以不叫 Reply 专用。</summary>
    private string SenderLabelOf(ChatMessageRow row)
    {
        if (!row.IsMine)
        {
            return row.SenderName;
        }

        string mine = Douyin.Feed.MyNickname;
        return mine.Length > 0 ? mine : string.Empty;
    }

    /// <summary>发出去时要带给服务端的那几格（形状由取数层拼，这里只交回"是哪一条"）。</summary>
    private ImRefer ReferOf(ChatMessageRow row) => new(
        row.ServerId,
        row.MessageType,
        row.RawContent,
        Douyin.Feed.ImPreview(row.Source).Trim(),
        row.Source.SenderUid,
        row.Source.SenderSecUid,
        SenderLabelOf(row),
        row.IsMine,
        row.Source.Seq);

    public async Task LoadAsync()
    {
        if (_isLoading)
        {
            return;
        }

        if (!Douyin.Feed.IsLoggedIn)
        {
            Reset();
            _status = "登录后可以查看消息";
            NotifyState();
            return;
        }

        int gen = _paneGen;
        long startedAt = Environment.TickCount64;
        _isLoading = true;
        _status = string.Empty;
        NotifyState();
        try
        {
            // 第一帧先给本地快照：备注名 / 原名 / 头像 / 未读 / 火花都是上次落盘的，不等一发网络。
            // 远端那一版回来若跟它只差零个格子（SameRows），列表连重铺都不做，滚动位置不跳。
            // 注意角标预取（PrepareBadgeAsync）可能已经先用 init 版把 Rows 铺过了：那版私聊没有头像，
            // 只看 Rows.Count 会永远跳过快照，列表就一直停在首字母。所以这里两种情形都要补快照。
            if (!_snapshotApplied)
            {
                IReadOnlyList<ImConversation> cached = await Task.Run(ImConversationStore.Load);
                if (WorkStale(gen, "会话快照", startedAt))
                {
                    return;   // finally 照旧把灯关掉，重开时重新铺
                }

                if (cached.Count > 0)
                {
                    if (Rows.Count == 0)
                    {
                        ApplyConversations(cached);
                    }
                    else
                    {
                        // 行里已是较新的 init 版：只把快照已认出来的身份字段补回去，
                        // 未读 / 摘要 / 时间一律不碰，别把刚清掉的红点写回来。
                        var byId = new Dictionary<string, ImConversation>(cached.Count, StringComparer.Ordinal);
                        foreach (ImConversation c in cached)
                        {
                            byId[c.Id] = c;
                        }

                        foreach (MessageRow row in Rows)
                        {
                            if (!byId.TryGetValue(row.Conversation.Id, out ImConversation? snap))
                            {
                                continue;
                            }

                            ImConversation merged = PreserveKnownIdentity(snap, row.Conversation);
                            if (!ReferenceEquals(merged, row.Conversation))
                            {
                                row.Apply(merged);
                            }
                        }
                    }

                    _snapshotApplied = true;
                    App.Log($"MSG 会话快照上屏 · {Environment.TickCount64 - startedAt}ms · {cached.Count} 个");
                }
            }

            // 列表已经有内容了，剩下的只是等远端覆盖：底部一枚小圈，别把整块换成中央大圈。
            _remoteLoading = true;
            NotifyState();

            // 跨过零点就绕开那两分钟缓存：缓存里那版火花还是昨天的。
            // 首次装载（_streakDate 还没记过）不强制：启动那发预取已经刚拉过一版，别把 1MB 再来一遍。
            IReadOnlyList<ImConversation> list = await Task.Run(() => Douyin.Feed.ImConversationsAsync(
                force: _streakDate != DateOnly.MinValue && _streakDate != DateOnly.FromDateTime(DateTime.Now),
                CancellationToken.None));
            if (WorkStale(gen, "会话列表", startedAt))
            {
                return;   // finally 照旧把灯关掉，重开时重新拉
            }

            if (!SameRows(list))
            {
                ApplyConversations(list);
            }
            else
            {
                RefreshTotalUnread();
            }

            // 冷启动那一发要等 init（~1MB）；记一笔"点开 → 列表上屏"的账，慢的时候能直接看出卡在哪。
            App.Log($"MSG 会话列表就绪 · {Environment.TickCount64 - startedAt}ms · {Rows.Count} 个");
        }
        catch (Exception ex)
        {
            _status = "消息读取失败：" + ex.Message;
        }
        finally
        {
            _isLoading = false;
            _remoteLoading = false;
            NotifyState();
        }
    }

    /// <summary>
    /// 头像角标那一发预取：只认换号/退出抬的 <see cref="_dataGen"/>，面板收没收都接着落账。
    /// 不能借用 <see cref="LoadAsync"/>：那一路看 <see cref="_paneGen"/>，面板一收，回来的整版会话
    /// （未读在内）就被当"没有读者"丢掉——角标于是永远等不到启动那一版数。
    /// 取数与 LoadAsync 共用 Feed 那两分钟缓存；面板若在中途打开，让 LoadAsync 落账，这里不重复铺。
    /// </summary>
    public async Task PrefetchUnreadAsync()
    {
        if (!Douyin.Feed.IsLoggedIn || _isLoading)
        {
            return;
        }

        int gen = _dataGen;
        try
        {
            // 不做"在飞就跳过"：换号时上一发会被 _dataGen 作废，跳过反而让新号一直等不到数。
            // 连着的两发由 Feed 的 _imLock 串行、两分钟缓存去重，不会多发网络。
            IReadOnlyList<ImConversation> list = await Task.Run(() => Douyin.Feed.ImConversationsAsync(
                force: false, CancellationToken.None));
            if (gen != _dataGen || _panelOpen)
            {
                return;
            }

            ApplyConversations(list);
        }
        catch (Exception ex)
        {
            App.Log("MSG 角标预取失败 · " + ex.Message);
        }
    }

    /// <summary>
    /// 会话资料补齐后的**静默刷新**：init 那版先上屏，备注名/昵称/头像到货后走这一发换新。
    /// 命中的是同一份两分钟缓存，不会多发网络；只比界面上真显示的那几格，没变就一行不动
    /// （整表重铺会 Clear+Add，滚动位置也跟着归零）。
    /// </summary>
    /// <param name="force">
    /// true＝用户点了右上角刷新：绕开两分钟缓存重拉一版；false＝资料补齐后的静默换新，走缓存。
    /// </param>
    public async Task RefreshConversationsAsync(bool force = false)
    {
        if (!Douyin.Feed.IsLoggedIn || _isLoading)
        {
            return;
        }

        if (force)
        {
            if (_refreshingConversations)
            {
                return;   // 上一发还在路上，连点不重复拉
            }

            _refreshingConversations = true;
            _remoteLoading = true;
            NotifyState();
        }

        int gen = _paneGen;

        try
        {
            IReadOnlyList<ImConversation> list = await Task.Run(() => Douyin.Feed.ImConversationsAsync(
                force: force, CancellationToken.None));
            if (gen != _paneGen)
            {
                return;
            }

            // 面板收着也要让角标跟上（资料里带未读），但不铺列表。
            if (!_panelOpen)
            {
                RefreshTotalUnread();
                return;
            }

            if (!SameRows(list))
            {
                ApplyConversations(list);
                return;
            }

            RefreshTotalUnread();
        }
        catch (Exception ex)
        {
            App.Log("MSG 会话资料刷新失败 · " + ex.Message);
        }
        finally
        {
            if (force)
            {
                _refreshingConversations = false;
                _remoteLoading = false;
                NotifyState();
            }
        }
    }

    /// <summary>这一版与现有行是不是同一份——只比界面上真显示的那几格。</summary>
    private bool SameRows(IReadOnlyList<ImConversation> list)
    {
        if (list.Count != Rows.Count)
        {
            return false;
        }

        for (int i = 0; i < list.Count; i++)
        {
            ImConversation a = Rows[i].Conversation;
            ImConversation b = list[i];
            if (!string.Equals(a.Id, b.Id, StringComparison.Ordinal)
                || !string.Equals(a.Title, b.Title, StringComparison.Ordinal)
                || !string.Equals(a.Nickname, b.Nickname, StringComparison.Ordinal)
                || !Rows[i].SameAvatarUrl(b.AvatarUrl)
                || !string.Equals(a.Preview, b.Preview, StringComparison.Ordinal)
                || a.LastTimeMs != b.LastTimeMs
                || a.Unread != b.Unread
                || a.MemberLimit != b.MemberLimit)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>点会话 → 进聊天窗，先拉最新一页（50 条）。</summary>
    /// <param name="anchorSortUs">非 0 表示按历史搜索命中的排序序号读取周边窗口。</param>
    /// <param name="anchorServerId">非 0 时按服务端消息 ID 锁定命中行，并以该行的实际排序键拼窗口。</param>
    public async Task OpenChatAsync(MessageRow row, long anchorSortUs = 0, long anchorServerId = 0)
    {
        App.Log($"MSG 打开会话 · 锚点 {anchorSortUs} · 会话 " +
            row.Conversation.Id[..Math.Min(12, row.Conversation.Id.Length)] + "…");
        string conversationId = row.Conversation.Id;
        bool reuseDormant = anchorSortUs == 0
            && !_chatOpen
            && string.Equals(_dormantChatId, conversationId, StringComparison.Ordinal)
            && _chatMessages.Count > 0
            && ChatRows.Count > 0;
        _dormantChatId = string.Empty;
        CancelPendingSend();
        ChatSessionScope session = BeginChatSession(row.Conversation);
        int sessionVersion = session.Version;
        // 后台线程的桌面通知服务靠这枚字段判断「正看着这个会话就别弹」
        NotificationState.OpenConversationId = row.Conversation.Id;
        // 换会话前把两个"挂在输入框上的状态"收掉：多选命令条与引用条都是这一屏的事，
        // 留到下一个会话里就是拿着 A 会话的勾选去操作 B 会话。
        ExitSelect();
        CancelReply();
        ExitMerge();   // 聊天记录查看器同理：A 会话里点开的那几行不能留在 B 会话这面上
        CloseHistorySearch();   // 会话内搜索面板同理，且它盖住的那一面已经不是这个会话了
        _chat = row.Conversation;
        _chatStreak = row.Streak;
        _chatOpen = true;
        _chatLoading = true;
        _chatRefreshing = false;
        _chatStatus = string.Empty;
        _sendStatus = string.Empty;
        _hasMore = false;
        _olderCursor = 0;
        _atHistoryAnchor = anchorSortUs > 0;
        _readReportUs = 0;
        _readReportAt = 0;   // 换会话/重置：第一报别被上一轮的节流压住
        _readUs = 0;
        _readAskAt = 0;      // 同上：新会话的第一问别压着
        _readAvatars = [];
        _readAccounts = [];
        _pendingMessage = null;
        _expandedRecalls.Clear();
        if (reuseDormant)
        {
            foreach (ChatMessageRow cached in ChatRows)
            {
                cached.RebindImageQueue(session.Images);
            }

            ApplyChatMetadataInPlace();
        }
        else
        {
            ClearChatData();
        }

        ResetGroupMembers(row.Conversation);
        NotifyChatState();

        int refreshGen = _chatRefreshGen;
        int gen = _paneGen;
        long startedAt = Environment.TickCount64;

        if (reuseDormant)
        {
            _chatLoading = false;
            _chatStatus = _chatMessages.Count == 0 ? "还没有消息" : string.Empty;
            NotifyChatState();
            _ = RefreshChatFromNetworkAsync(row.Conversation, gen, refreshGen, session);
            if (row.Conversation.Type == 2)
            {
                _ = LoadChatUsersAsync(_chatMessages);
            }

            KickShareCardLookups();
            App.Log($"MSG 休眠会话复用 · {ChatRows.Count} 行 · 剩余 {_chatRenderStart}");
            return;
        }

        // ① 本地影子库先顶上：一次磁盘读 vs 一发网络 RTT + 联系人/表情表补齐。
        // 读盘挪后台，别把「打开会话」那一拍压在 SQLite 上；读不到就整条退回原网络路径。
        IReadOnlyList<ImMessage> local;
        ImMessageStore.Range? range;
        bool anchored = false;   // 本地真的落在命中那条上（而不是「附近还剩什么就先给什么」）
        bool liveOnly = false;
        if (anchorSortUs > 0)
        {
            // 搜索落点：以命中那条为中心前后各拼半屏，别拿最新 50 条把落点冲掉。
            local = await Task.Run(() => anchorServerId > 0
                ? ImMessageStore.AroundServerId(conversationId, anchorServerId, 25, 25)
                : ImMessageStore.Around(conversationId, anchorSortUs, 25, 25));
            anchored = anchorServerId > 0
                ? local.Any(m => m.ServerId == anchorServerId)
                : local.Any(m => m.SortUs == anchorSortUs);
            range = null;
        }
        else
        {
            IReadOnlyList<ImMessage> live = Douyin.Feed.ImCachedMessages(conversationId);
            IReadOnlyList<ImMessage> shadow;
            (shadow, range) = await Task.Run(() =>
                (ImMessageStore.Page(conversationId, 0, 50), ImMessageStore.GetRange(conversationId)),
                session.Token);
            (local, liveOnly) = ChatTimeline.MergeBootstrap(shadow, live, row.Conversation.LastSortUs);
        }
        if (WorkStale(gen, "本地聊天首屏", startedAt))
        {
            if (ChatSessionCurrent(sessionVersion, conversationId))
            {
                _chatLoading = false;
                NotifyChatState();
            }
            return;
        }

        if (_chat is null || !ChatSessionCurrent(sessionVersion, conversationId))
        {
            return;   // 读盘这一会儿用户又点了别的会话
        }

        if (local.Count == 0 || (anchorSortUs > 0 && !anchored))
        {
            // 命中那条落在从没下载过的历史里：用搜索结果排序序号向服务端定位一屏，
            // 并核对返回页确实包含同一条消息 ID。
            if (anchorSortUs > 0)
            {
                bool located = await LoadAnchorPageAsync(
                    conversationId, anchorSortUs, anchorServerId, gen, refreshGen);
                if (!located && ChatSessionCurrent(sessionVersion, conversationId))
                {
                    ReportChatNavigationFailure("无法定位到这条聊天记录，请稍后重试");
                }

                return;
            }

            App.Log("MSG 本地首屏未命中 · 走原网络路径");
            await LoadChatPageAsync(first: true);   // 没缓存：完全走原路径，行为逐字不变
            return;
        }

        App.Log(anchorSortUs > 0
            ? $"MSG 搜索落点命中 {local.Count} 条 · 读盘 {Environment.TickCount64 - startedAt}ms"
            : $"MSG 本地首屏命中 {local.Count} 条 · 读盘 {Environment.TickCount64 - startedAt}ms"
                + (liveOnly ? " · IM 快照（影子库无交集）" : " · 后台补洞"));

        foreach (ImMessage message in local)
        {
            Remember(message);
        }

        _chatMessages.AddRange(local);
        SeedChatContacts(local);
        _olderCursor = local.Min(static m => m.SortUs);
        _hasMore = range?.HasMore ?? true;   // 没记过区间就先放行「加载更早」，让后台那一发去校准
        // 先铺最新 10 条，剩下的 40 条由界面按 50ms 一拍、每拍 4 条慢慢放行；
        // 用户往上翻时暂停放行；ItemsRepeater 没有自动跟底，由界面在贴底时手动守住。
        _chatRenderStart = anchorSortUs > 0 ? 0 : Math.Max(0, local.Count - ChatInitialRowCount);
        _chatRenderFromOlderPage = false;
        await PrepareChatJsonAsync(local);
        if (WorkStale(gen, "本地聊天JSON预解析", startedAt)
            || _chat is null || !string.Equals(_chat.Id, conversationId, StringComparison.Ordinal))
        {
            _chatLoading = false;
            NotifyChatState();
            return;
        }

        await RebuildChatRowsAsync();
        _chatStatus = string.Empty;
        _chatLoading = false;
        NotifyChatState();
        if (row.Conversation.Type == 2)
        {
            _ = LoadChatUsersAsync(local);
        }

        if (anchorSortUs > 0)
        {
            // 锚点屏只读本地：后台那一发会换成最新一页，把刚滚到的落点冲掉。
            // 同时立一块牌子：这一屏后面还缺一大段，轮询/补洞都不许往上接最新页
            // （接了会凭空长出一截、视口跟着抖，还会拿这一屏的最大 sort 去报已读）。
            _atHistoryAnchor = true;
            return;
        }

        // ② 不等网络：调用方（MessagesPanel.OpenConversationAsync）一返回就 FollowChatBottom，
        // 首帧就是底部。补洞在后台跑，回来只按 server id 覆盖/追加，集合不发 Reset。
        _ = RefreshChatFromNetworkAsync(row.Conversation, gen, refreshGen, session);
    }

    /// <summary>群聊信息面板打开时重读一次标题、群号与最近消息（这些值可能在上次打开后变过）。</summary>
    public void RefreshGroupInfo()
    {
        NotifyGroupMemberState();
        Notify(nameof(ChatGroupIdText));
        Notify(nameof(ChatGroupIdVisibility));
        Notify(nameof(ChatGroupRecentText));
        Notify(nameof(ChatGroupRecentVisibility));
        Notify(nameof(ChatGroupMuted));
        Notify(nameof(ChatGroupPinned));
        Notify(nameof(ChatShareAutoSaveIncoming));
        Notify(nameof(ChatShareAutoSaveOutgoing));
    }

    /// <summary>
    /// 群聊信息面板打开时拉一次完整成员名单。init 包里的参与者只是最近活跃的几个人，
    /// 不能拿来当群成员总数；<c>participants_list</c> 回来后才把 <c>7/30</c> 这种账面摆对。
    /// </summary>
    public async Task EnsureGroupMembersAsync(bool force = false)
    {
        if (_chat is not { Type: 2 } chat)
        {
            return;
        }

        if (_groupMembersTask is { } running)
        {
            await running;
            if (!force)
            {
                return;
            }
        }

        if (!force && _groupMembersLoaded)
        {
            return;
        }

        int gen = _groupMembersGen;
        Task task = LoadGroupMembersCoreAsync(chat, gen);
        _groupMembersTask = task;
        try
        {
            await task;
        }
        finally
        {
            if (ReferenceEquals(_groupMembersTask, task))
            {
                _groupMembersTask = null;
            }
        }
    }

    private async Task LoadGroupMembersCoreAsync(ImConversation chat, int gen)
    {
        if (gen == _groupMembersGen)
        {
            _groupMembersLoading = true;
            _groupMembersStatus = string.Empty;
            NotifyGroupMemberState();
        }

        bool loaded = false;
        try
        {
            IReadOnlyList<ImMember> members =
                await Task.Run(() => Douyin.Feed.ImGroupMembersAsync(chat, ChatToken));
            if (gen != _groupMembersGen
                || _chat is null
                || !string.Equals(_chat.Id, chat.Id, StringComparison.Ordinal))
            {
                return;
            }

            if (members.Count > 0)
            {
                int myRole = members.FirstOrDefault(m => m.Uid == Douyin.Feed.MyUid)?.Role ?? chat.MyRole;
                ImConversation updated = chat with
                {
                    Members = members,
                    MemberCount = members.Count,
                    MyRole = myRole,
                };
                _chat = updated;
                UpdateConversationRow(updated);
                chat = updated;
                loaded = true;
            }
            else
            {
                _groupMembersStatus = "群成员加载失败，稍后重试";
                if (chat.MemberCount > 0 && chat.Members is { Count: > 0 })
                {
                    members = chat.Members;
                }
            }

            var missing = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (ImMember member in members)
            {
                if (member.Uid == Douyin.Feed.MyUid || member.SecUid.Length == 0
                    || !seen.Add(member.SecUid))
                {
                    continue;
                }

                missing.Add(member.SecUid);
            }

            if (missing.Count > 0)
            {
                IReadOnlyDictionary<string, ImContact> map =
                    await _chatContacts.EnsureAsync(missing, Douyin.Feed, ChatToken, refresh: true);
                if (gen != _groupMembersGen
                    || _chat is null
                    || !string.Equals(_chat.Id, chat.Id, StringComparison.Ordinal))
                {
                    return;
                }

                foreach ((string sec, ImContact user) in map)
                {
                    _chatUsers[sec] = user;
                }

                ApplyChatMetadataInPlace();
            }

            RebuildGroupMembers(_chat ?? chat);
        }
        catch (Exception ex)
        {
            App.Log("MSG 群成员资料没取回来 · " + ex.Message);
            loaded = false;
            if (gen == _groupMembersGen)
            {
                _groupMembersStatus = "群成员加载失败，稍后重试";
                if (chat.MemberCount > 0 && chat.Members is { Count: > 0 })
                {
                    try
                    {
                        RebuildGroupMembers(chat);
                    }
                    catch (Exception rebuildEx)
                    {
                        App.Log("MSG 群成员列表构建失败 · " + rebuildEx.Message);
                    }
                }
            }
        }
        finally
        {
            if (gen == _groupMembersGen)
            {
                _groupMembersLoading = false;
                _groupMembersLoaded = loaded;
                NotifyGroupMemberState();
            }
        }
    }

    private void ResetGroupMembers(ImConversation chat)
    {
        _groupMembersGen++;
        _groupMembersTask = null;
        _groupMembersLoading = false;
        _groupMembersLoaded = false;
        _groupMembersStatus = string.Empty;
        GroupMemberTiles.Clear();
        if (chat.Type == 2 && chat.MemberCount > 0 && chat.Members is { Count: > 0 })
        {
            RebuildGroupMembers(chat);
        }
        else
        {
            if (chat.Type == 2)
            {
                GroupMemberTiles.Add(GroupMemberTile.Invite);
            }

            NotifyGroupMemberState();
        }
    }

    private void ClearGroupMembers()
    {
        _groupMembersGen++;
        _groupMembersTask = null;
        _groupMembersLoading = false;
        _groupMembersLoaded = false;
        _groupMembersStatus = string.Empty;
        _groupSettingsStatus = string.Empty;
        _groupSettingsBusy = false;
        GroupMemberTiles.Clear();
        GroupInviteCandidates.Clear();
        NotifyGroupMemberState();
    }

    /// <summary>官网成员排序：群主 → 管理员 → 普通成员 → SYSTEM → VISITOR。</summary>
    private static int MemberRoleRank(int role) => role switch
    {
        1 => 0,
        2 => 1,
        0 => 2,
        4 => 3,
        3 => 4,
        _ => 5,
    };

    private void RebuildGroupMembers(ImConversation chat)
    {
        GroupMemberTiles.Clear();
        if (chat.Type != 2 || chat.Members is not { Count: > 0 } members)
        {
            GroupMemberTiles.Add(GroupMemberTile.Invite);
            NotifyGroupMemberState();
            return;
        }

        ImMember[] ordered = [.. members
            .OrderBy(static m => MemberRoleRank(m.Role))
            .ThenBy(static m => m.SortOrder)];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (ImMember member in ordered)
        {
            string key = member.Uid.Length > 0 ? member.Uid : member.SecUid;
            if (key.Length == 0 || !seen.Add(key))
            {
                continue;
            }

            bool isMe = member.Uid == Douyin.Feed.MyUid;
            string name;
            string subtitle = string.Empty;
            string avatar;
            if (isMe)
            {
                name = Douyin.Feed.MyNickname;
                avatar = Douyin.Feed.MyAvatarUrl;
            }
            else
            {
                _chatUsers.TryGetValue(member.SecUid, out ImContact? user);
                string remark = user?.RemarkName ?? string.Empty;
                string nickname = user?.Nickname ?? string.Empty;
                string alias = member.Alias.Trim();
                name = remark.Length > 0 ? remark : alias.Length > 0 ? alias : nickname;
                if (remark.Length > 0)
                {
                    if (alias.Length > 0 && !string.Equals(alias, remark, StringComparison.Ordinal))
                    {
                        subtitle = alias;
                    }
                    else if (!string.Equals(nickname, remark, StringComparison.Ordinal))
                    {
                        subtitle = nickname;
                    }
                }
                else if (alias.Length > 0 && !string.Equals(nickname, alias, StringComparison.Ordinal))
                {
                    subtitle = nickname;
                }

                avatar = user?.AvatarUrl ?? string.Empty;
            }

            var item = new GroupMemberItem(
                member.Uid, member.SecUid, name, subtitle, avatar, isMe, member.Role);
            GroupMemberTiles.Add(GroupMemberTile.ForMember(item));
        }

        GroupMemberTiles.Add(GroupMemberTile.Invite);
        NotifyGroupMemberState();
    }

    /// <summary>
    /// 点成员进主页要的 sec_uid：成员表自带就用，缺的先补一发资料映射再回。
    /// 资料认不出（注销/接口缺项）回空串，调用方落日志，不给假跳转。
    /// </summary>
    public async Task<string> EnsureGroupMemberSecUidAsync(string uid)
    {
        if (_chat is not { Type: 2 } chat
            || chat.Members?.FirstOrDefault(m => m.Uid == uid) is not { } member
            || member.SecUid.Length == 0)
        {
            return string.Empty;
        }

        string sec = member.SecUid;
        if (_chatUsers.ContainsKey(sec))
        {
            return sec;
        }

        int sessionVersion = ChatSessionVersion;
        string conversationId = chat.Id;
        try
        {
            IReadOnlyDictionary<string, ImContact> map =
                await _chatContacts.EnsureAsync([sec], Douyin.Feed, ChatToken);
            if (ChatSessionCurrent(sessionVersion, conversationId)
                && map.TryGetValue(sec, out ImContact? user))
            {
                _chatUsers[sec] = user;
            }
        }
        catch (OperationCanceledException)
        {
            return string.Empty;
        }
        catch
        {
            // 映射补不回来时成员表已经带了 sec_uid，主页照样能开，静默即可。
        }

        return sec;
    }

    /// <summary>
    /// 官网角色优先级排序，但群主、管理员、群成员拆成三个组头；
    /// 群主只是 ListView 里的普通组头，不是列表上方单独一张置顶卡。
    /// 每次返回一份已经填好成员的新列表，交给 CollectionViewSource.Source 一次性绑定。
    /// </summary>
    public IReadOnlyList<GroupMemberGroup> CreateGroupMemberGroups()
    {
        GroupMemberItem[] all = [.. GroupMemberTiles
            .Where(static tile => tile.Member is not null)
            .Select(static tile => tile.Member!)];
        var groups = new List<GroupMemberGroup>(3);

        GroupMemberItem[] owners = [.. all.Where(static m => m.Role == 1)];
        if (owners.Length > 0)
        {
            groups.Add(new GroupMemberGroup($"群主 ({owners.Length}人)", owners));
        }

        GroupMemberItem[] admins = [.. all.Where(static m => m.Role == 2)];
        if (admins.Length > 0)
        {
            groups.Add(new GroupMemberGroup($"管理员 ({admins.Length}人)", admins));
        }

        GroupMemberItem[] members = [.. all.Where(static m => m.Role is not (1 or 2))];
        if (members.Length > 0)
        {
            groups.Add(new GroupMemberGroup($"群成员 ({members.Length}人)", members));
        }

        return groups;
    }

    private void NotifyGroupMemberState()
    {
        Notify(nameof(ChatGroupMemberCountText));
        Notify(nameof(GroupMemberTotal));
        Notify(nameof(GroupMembersLoadingActive));
        Notify(nameof(GroupMembersLoadingVisibility));
        Notify(nameof(GroupMembersEmptyVisibility));
        Notify(nameof(GroupMembersStatus));
        Notify(nameof(GroupMembersStatusVisibility));
        Notify(nameof(GroupMemberListEmptyVisibility));
        Notify(nameof(GroupSettingsBusy));
        Notify(nameof(GroupSettingsBusyVisibility));
        Notify(nameof(GroupSettingsStatus));
        Notify(nameof(GroupSettingsStatusVisibility));
        Notify(nameof(ChatGroupMuted));
        Notify(nameof(ChatGroupPinned));
    }

    private void NotifyGroupSettingsState()
    {
        Notify(nameof(GroupSettingsBusy));
        Notify(nameof(GroupSettingsBusyVisibility));
        Notify(nameof(GroupSettingsStatus));
        Notify(nameof(GroupSettingsStatusVisibility));
    }

    private void UpdateConversationRow(ImConversation updated)
    {
        foreach (MessageRow row in Rows)
        {
            if (string.Equals(row.Conversation.Id, updated.Id, StringComparison.Ordinal))
            {
                row.Apply(updated);
                break;
            }
        }
    }

    /// <summary>把当前会话列表按「置顶优先、再按最后消息时间」重排；开关落账后调用。</summary>
    private void ReorderConversationRows()
    {
        ImConversation[] ordered = [.. Rows
            .Select(static row => row.Conversation)
            .OrderByDescending(static c => c.IsPinned)
            .ThenByDescending(static c => c.LastTimeMs)];
        if (ordered.Length > 0)
        {
            AlignRows(ordered);
        }
    }

    /// <summary>准备邀请成员弹层：只列本机已有单聊，排除已在群里的 uid，不凭空造联系人。</summary>
    public void PrepareGroupInviteCandidates()
    {
        GroupInviteCandidates.Clear();
        if (_chat is not { Type: 2 } chat)
        {
            return;
        }

        var memberUids = chat.Members is { Count: > 0 }
            ? chat.Members.Select(static m => m.Uid).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (MessageRow row in Rows)
        {
            ImConversation c = row.Conversation;
            if (c.Type != 1 || c.PeerUid.Length == 0
                || memberUids.Contains(c.PeerUid) || !seen.Add(c.PeerUid))
            {
                continue;
            }

            GroupInviteCandidates.Add(new GroupInviteCandidate(c.PeerUid, c.PeerSecUid, c.Title, c.AvatarUrl));
        }
    }

    public Task SetGroupMutedAsync(bool muted) => SetGroupSettingAsync(muted, null);

    public Task SetGroupPinnedAsync(bool pinned) => SetGroupSettingAsync(null, pinned);

    private async Task SetGroupSettingAsync(bool? mute, bool? pin)
    {
        if (_chat is not { } chat || _groupSettingsBusy)
        {
            return;
        }

        ImConversation previous = chat;
        // 先按用户刚拨到的位置落一版，避免 busy 通知把 ToggleSwitch 又推回旧值，
        // 触发第二轮 Toggled。服务端失败时在 catch 里整条回滚。
        _chat = chat with
        {
            IsMuted = mute ?? chat.IsMuted,
            IsPinned = pin ?? chat.IsPinned,
        };
        Notify(nameof(ChatGroupMuted));
        Notify(nameof(ChatGroupPinned));

        _groupSettingsBusy = true;
        _groupSettingsStatus = string.Empty;
        NotifyGroupSettingsState();
        try
        {
            (bool ok, string note, bool isMuted, bool isPinned) =
                await Douyin.Feed.ImSetConversationSettingsAsync(chat, mute, pin, CancellationToken.None);
            _groupSettingsStatus = note;
            if (ok)
            {
                ImConversation updated = chat with { IsMuted = isMuted, IsPinned = isPinned };
                _chat = updated;
                UpdateConversationRow(updated);
                ReorderConversationRows();
            }
            else
            {
                _chat = previous;
            }
        }
        catch (Exception ex)
        {
            _chat = previous;
            _groupSettingsStatus = "设置没保存：" + ex.Message;
            App.Log("MSG 会话设置失败 · " + ex.Message);
        }
        finally
        {
            _groupSettingsBusy = false;
            NotifyGroupSettingsState();
            NotifyGroupMemberState();
        }
    }

    public async Task<bool> AddGroupMembersAsync(IReadOnlyList<string> userIds)
    {
        if (_chat is not { Type: 2 } chat || userIds.Count == 0 || _groupSettingsBusy)
        {
            return false;
        }

        _groupSettingsBusy = true;
        _groupSettingsStatus = "正在添加…";
        NotifyGroupMemberState();
        try
        {
            (bool ok, string note) =
                await Douyin.Feed.ImAddGroupMembersAsync(chat, userIds, CancellationToken.None);
            _groupSettingsStatus = note;
            if (ok)
            {
                await EnsureGroupMembersAsync(force: true);
            }

            return ok;
        }
        catch (Exception ex)
        {
            _groupSettingsStatus = "添加失败：" + ex.Message;
            App.Log("MSG 添加群成员失败 · " + ex.Message);
            return false;
        }
        finally
        {
            _groupSettingsBusy = false;
            NotifyGroupMemberState();
        }
    }

    /// <summary>确认后退出群聊：服务端成功才从本地列表移除并关掉聊天窗。</summary>
    public async Task<bool> LeaveGroupAsync()
    {
        if (_chat is not { Type: 2 } chat || _groupSettingsBusy)
        {
            return false;
        }

        _groupSettingsBusy = true;
        _groupSettingsStatus = "正在退出…";
        NotifyGroupMemberState();
        try
        {
            (bool ok, string note) = await Douyin.Feed.ImLeaveGroupAsync(chat, CancellationToken.None);
            _groupSettingsStatus = note;
            if (!ok)
            {
                return false;
            }

            for (int i = Rows.Count - 1; i >= 0; i--)
            {
                if (string.Equals(Rows[i].Conversation.Id, chat.Id, StringComparison.Ordinal))
                {
                    Rows.RemoveAt(i);
                }
            }

            RefreshTotalUnread();
            CloseChat();
            _status = note;
            Notify(nameof(Status));
            return true;
        }
        catch (Exception ex)
        {
            _groupSettingsStatus = "退出失败：" + ex.Message;
            App.Log("MSG 退出群聊失败 · " + ex.Message);
            return false;
        }
        finally
        {
            _groupSettingsBusy = false;
            NotifyGroupMemberState();
        }
    }

    /// <summary>
    /// 按搜索命中的 sort 直接向服务端定位一屏。服务端 history 的 f5 是「取 sort 小于游标的
    /// count 条」（<c>RefreshChatFromNetworkAsync</c> 拿 <c>LastSortUs + 10000</c> 取最新一页就是这个语义），
    /// 所以传 <c>anchor + 10000</c>（一条消息的 sort 步长）就拿到「命中那条 + 它之后的 49 条」，
    /// 那条落在页首——再往前的历史由聊天列表的顶部自适应分页接着补。
    /// 一发定位，不用从最新一页一页往前翻（那要几十发，每发还过 900ms 取数闸）。
    /// <para>
    /// 铺完就停在这儿：**不启动后台补洞**，那一发拿的是最新一页，会把刚跳到的落点冲掉。
    /// 想看最新，返回列表再点一次会话即可（那条路走首屏 + 补洞）。
    /// 返回 false 表示定位页没有命中目标，调用方显示明确状态并保留当前落点。
    /// </para>
    /// </summary>
    private async Task<bool> LoadAnchorPageAsync(
        string conversationId, long anchorSortUs, long anchorServerId, int gen, int refreshGen)
    {
        if (_chat is not { } chat
            || _chatSession is not { } session
            || !session.IsCurrent(conversationId))
        {
            return false;
        }

        long startedAt = Environment.TickCount64;
        try
        {
            ImMessagePage page = await Task.Run(() => Douyin.Feed.ImMessagesAsync(
                chat, anchorSortUs + 10_000, session.Token));
            if (WorkStale(gen, "锚点定位", startedAt)
                || refreshGen != _chatRefreshGen
                || !ChatSessionCurrent(session.Version, conversationId))
            {
                return true;   // 换了会话/换了落点：这一发作废，但别再让调用方补一发最新页
            }

            if (_chat is null || !string.Equals(_chat.Id, conversationId, StringComparison.Ordinal))
            {
                return true;
            }

            if (page.Items.Count == 0)
            {
                return false;
            }

            if (anchorServerId > 0 && !page.Items.Any(message => message.ServerId == anchorServerId))
            {
                App.Log($"MSG 服务端定位页未包含命中 · server={anchorServerId} · sort={anchorSortUs}");
                return false;
            }

            SeedChatContacts(page.Items);
            Task usersTask = LoadChatUsersAsync(page.Items);
            try
            {
                await EnsureEmojisAsync();   // 盘上那份通常是现成的，不联网
            }
            catch
            {
            }

            await usersTask;
            if (WorkStale(gen, "锚点定位（资料）", startedAt)
                || refreshGen != _chatRefreshGen
                || !ChatSessionCurrent(session.Version, conversationId))
            {
                return true;
            }

            foreach (ImMessage message in page.Items)
            {
                Remember(message);
            }

            _chatMessages.Clear();
            _chatMessages.AddRange(page.Items);
            SeedChatContacts(page.Items);
            _olderCursor = page.MinSortUs > 0 ? page.MinSortUs : page.Items.Min(static m => m.SortUs);
            _hasMore = page.HasMore;
            _atHistoryAnchor = true;   // 后面还缺一大段：轮询/补洞不许把最新页接上来
            _chatRenderStart = 0;      // 锚点屏整页都要，不做"先最新再往前补"
            _chatRenderFromOlderPage = false;
            await PrepareChatJsonAsync(_chatMessages);
            if (WorkStale(gen, "锚点定位（JSON）", startedAt)
                || refreshGen != _chatRefreshGen
                || !ChatSessionCurrent(session.Version, conversationId))
            {
                return true;
            }

            await RebuildChatRowsAsync();
            _chatStatus = string.Empty;

            App.Log($"MSG 锚点定位到服务端 · {page.Items.Count} 条 · {Environment.TickCount64 - startedAt}ms"
                + $" · 更早有={page.HasMore}");
            return true;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
        catch (Exception ex)
        {
            App.Log("MSG 锚点定位失败 · " + ex.Message);
            return false;
        }
        finally
        {
            // 与 LoadChatPageAsync 同一收尾口径：不管走哪条返回，转圈都得停（含 WorkStale 那几条）。
            if (ChatSessionCurrent(session.Version, conversationId))
            {
                _chatLoading = false;
                NotifyChatState();
            }
        }
    }

    /// <summary>
    /// 上报已读已上线：形状是从官方面板那一发原文逐字节对出来的（命令 2002 / 业务体挂在 RequestBody 的
    /// 604 那格 / inbox_type 1），活测把自身会话的已读位从 v2=64 推到 67 并被会话列表读回（2026-10-31）。
    /// 之前那批 cmd 2105 的壳法全被服务端判 <c>…Body is nil</c>，别按那条路回退。
    /// </summary>
    private static readonly bool ReadReportLive = true;

    /// <summary>
    /// 把正开着的那个会话标成已读：行上的红点先抹掉；<see cref="ReadReportLive"/> 翻开后才把读指针
    /// 报给服务端（读指针取聊天窗里**最新一条消息的 sort**——列表那一格是缓存里的旧值，拿它报会把已读位回退）。
    /// 报失败只记一行日志并放开节流，让下一次轮询/推送再补一发。
    /// </summary>
    private async Task MarkChatReadAsync()
    {
        if (_chat is not { } chat || _atHistoryAnchor)
        {
            // 锚点屏只到历史某一段：这一屏的最大 sort 远早于真实已读位，
            // 拿它上报等于把服务端已读位往回推（红点过一会儿又全亮），索性不上报。
            return;
        }

        long newestUs = 0;
        foreach (ImMessage message in _chatMessages)
        {
            if (message.SortUs > newestUs)
            {
                newestUs = message.SortUs;
            }
        }

        if (newestUs <= 0)
        {
            newestUs = chat.LastSortUs;
        }

        ZeroRowUnread(chat.Id);
        _ = RefreshReadStateAsync(chat);   // 顺手问一发大家读到哪（自己带 15 秒节流，不会每拍都打）

        // 设置里关了「自动标记已读」：本机红点与该看到的「已读」章照常，只是读指针不推给服务端
        // （对方那边看不到已读）。手工入口仍走这一条，所以这道闸只拦"点开会话顺手报"这一路。
        if (!App.Settings.MessageAutoMarkRead)
        {
            return;
        }

        if (!ReadReportLive || newestUs <= 0)
        {
            return;
        }

        // 没往前走过就没必要再打服务端；顺带把"连着来消息"压成 3 秒一发
        long now = Environment.TickCount64;
        if (newestUs <= _readReportUs || now - _readReportAt < ReadReportGapMs)
        {
            return;
        }

        _readReportUs = newestUs;
        _readReportAt = now;
        try
        {
            (bool ok, string note) = await Douyin.Feed.ImMarkReadAsync(chat with { LastSortUs = newestUs }, CancellationToken.None);
            if (!ok)
            {
                _readReportUs = 0;   // 没报成：把这一拍的记账放开，下一发照常再报
                App.Log("MSG 标已读没报上去 · " + note);
            }
        }
        catch (Exception ex)
        {
            _readReportUs = 0;
            App.Log("MSG 标已读抛异常 · " + ex.Message);
        }
    }

    /// <summary>
    /// 问一发「大家读到哪」（命令 2000，只读）：单聊回自己+对方两条，群聊每成员一条（2026-10-31 对 322 群实测 6 人）。
    /// 门槛取法：单聊=对方的读位；群聊=已读到我最后一条的成员里最落后的那格（有人没读到就不算门槛，
    /// 但只要有人读到了就盖章，头像挂的就是读到的那些人）。官方面板也只在自己发的最后一条底下挂「已读」。
    /// </summary>
    private async Task RefreshReadStateAsync(ImConversation chat)
    {
        if (_chat is null
            || _chatSession is not { } session
            || !session.IsCurrent(chat.Id))
        {
            return;
        }

        int sessionVersion = session.Version;
        string conversationId = chat.Id;
        long now = Environment.TickCount64;
        if (now - _readAskAt < PeerReadGapMs)
        {
            return;
        }

        _readAskAt = now;
        IReadOnlyList<ImReadIndex> items;
        try
        {
            items = await Task.Run(() => Douyin.Feed.ImReadIndicesAsync(chat, session.Token));
        }
        catch (Exception ex)
        {
            App.Log("MSG 已读位没读回来 · " + ex.Message);
            return;
        }

        if (!ChatSessionCurrent(sessionVersion, conversationId))
        {
            return;   // 这一发在飞的时候换了会话：作废
        }

        long readUs;
        List<ImageSource?> readAvatars;
        List<(ImageSource? Avatar, string Name)> readAccounts;
        long lastMineSort = LastMineSortUs();
        if (chat.Type == 1)
        {
            readUs = items.FirstOrDefault(static i => i.Uid != Douyin.Feed.MyUid)?.ReadIndexUs ?? 0;
            ImageSource? avatar = MessageRow.ImageOf(chat.AvatarUrl);
            readAvatars = [avatar];
            readAccounts = [(avatar, chat.Title)];
        }
        else
        {
            List<ImReadIndex> readers = items
                .Where(i => i.Uid != Douyin.Feed.MyUid && lastMineSort > 0 && i.ReadIndexUs >= lastMineSort)
                .DistinctBy(static i => i.Uid)
                .ToList();
            readUs = readers.Count > 0 ? readers.Min(static r => r.ReadIndexUs) : 0;
            (readAvatars, readAccounts) = await BuildReadStampAsync(
                chat, readers, sessionVersion, conversationId);
        }

        if (!ChatSessionCurrent(sessionVersion, conversationId))
        {
            return;
        }

        _readUs = readUs;
        _readAvatars = readAvatars;
        _readAccounts = readAccounts;
        ApplyPeerRead();
    }

    /// <summary>把读位门槛盖章到自己发出的最后一条消息上（前面挂读者的头像）；其余行一律收起（重铺聊天窗后也要补盖一次）。</summary>
    private void ApplyPeerRead()
    {
        int lastMine = -1;
        for (int i = 0; i < ChatRows.Count; i++)
        {
            if (ChatRows[i].IsMine && !ChatRows[i].IsSystem)
            {
                lastMine = i;
            }
        }

        for (int i = 0; i < ChatRows.Count; i++)
        {
            ChatRows[i].SetRead(
                i == lastMine && _readUs > 0 && ChatRows[i].SortUs <= _readUs, _readText, _readAvatars);
        }
    }

    /// <summary>我发出的最后一条可见消息的排序位（已读门槛拿它当基准；没有就回 0）。</summary>
    private long LastMineSortUs()
    {
        long sort = 0;
        for (int i = ChatRows.Count - 1; i >= 0; i--)
        {
            if (ChatRows[i].IsMine && !ChatRows[i].IsSystem)
            {
                sort = ChatRows[i].SortUs;
                break;
            }
        }

        return sort;
    }

    /// <summary>
    /// 把群读者认成（头像，名字）：成员表给 uid→sec_uid，资料袋（<see cref="_chatUsers"/>）缺的补一发
    /// <c>im/user/info</c>。头像最多取 3 枚上章；账号最多收 20 个进 Flyout，资料认不出的跳过（缺项比假项好）。
    /// </summary>
    private async Task<(List<ImageSource?> Avatars, List<(ImageSource? Avatar, string Name)> Accounts)> BuildReadStampAsync(
        ImConversation chat,
        List<ImReadIndex> readers,
        int sessionVersion,
        string conversationId)
    {
        var accounts = new List<(ImageSource? Avatar, string Name)>();
        if (readers.Count == 0 || chat.Members is null)
        {
            return ([], accounts);
        }

        var secByUid = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (ImMember member in chat.Members)
        {
            secByUid[member.Uid] = member.SecUid;
        }

        var secs = new List<string>();
        var missing = new List<string>();
        foreach (ImReadIndex reader in readers)
        {
            if (secs.Count >= 20)
            {
                break;
            }

            string sec = secByUid.TryGetValue(reader.Uid, out string? value) ? value : string.Empty;
            if (sec.Length == 0)
            {
                continue;   // 成员表里没这人：认不出身份，跳过
            }

            secs.Add(sec);
            if (!_chatUsers.ContainsKey(sec) && !missing.Contains(sec))
            {
                missing.Add(sec);
            }
        }

        if (missing.Count > 0)
        {
            try
            {
                IReadOnlyDictionary<string, ImContact> map =
                    await _chatContacts.EnsureAsync(missing, Douyin.Feed, ChatToken);
                if (!ChatSessionCurrent(sessionVersion, conversationId))
                {
                    return ([], accounts);
                }

                foreach ((string sec, ImContact user) in map)
                {
                    _chatUsers[sec] = user;
                }
            }
            catch
            {
                // 拿不到资料就留空槽位，不挡已读章
            }
        }

        var avatars = new List<ImageSource?>();
        foreach (string sec in secs)
        {
            _chatUsers.TryGetValue(sec, out ImContact? user);
            ImageSource? avatar = user is null ? null : MessageRow.ImageOf(user.AvatarUrl);
            if (avatars.Count < 3)
            {
                avatars.Add(avatar);
            }

            if (accounts.Count < 20 && user is not null)
            {
                accounts.Add((avatar, user.DisplayName));
            }
        }

        return (avatars, accounts);
    }

    /// <summary>就地抹平列表里那一行的未读（不换行对象、不重排——重排会把用户正看着的那格掀走）。</summary>
    private void ZeroRowUnread(string conversationId)
    {
        for (int i = 0; i < Rows.Count; i++)
        {
            if (string.Equals(Rows[i].Conversation.Id, conversationId, StringComparison.Ordinal) && Rows[i].Unread > 0)
            {
                Rows[i].Apply(Rows[i].Conversation with { Unread = 0 });
                RefreshTotalUnread();
                return;
            }
        }
    }

    /// <summary>收起聊天窗回会话列表（数据留在 Rows，不重新拉）。</summary>
    /// <param name="allowDormant">
    /// 只有退出时视口确实在底部，才允许保留这一屏的 ChatRows 供重进复用。
    /// 在历史中间退出还复用旧集合，重进时 ItemsRepeater 会把旧 VerticalOffset
    /// 一起带回来，和“进会话贴底”互相抢，表现就是频闪。
    /// </param>
    public void CloseChat(bool allowDormant = false, bool deferDataRelease = false)
    {
        string closedChatId = _chat?.Id ?? string.Empty;
        bool keepDormant = allowDormant
            && closedChatId.Length > 0
            && !_sending
            && _pendingMessage is null
            && !_chatLoading
            && !_loadingOlder
            && !_atHistoryAnchor
            && _chatMessages.Count > 0
            && ChatRows.Count > 0;
        CancelPendingSend();
        EndChatSession();
        NotificationState.OpenConversationId = null;
        ExitSelect();
        CancelReply();
        ExitMerge();
        CloseHistorySearch();
        _chat = null;
        _chatStreak = null;
        _chatOpen = false;
        _pendingMessage = null;
        _expandedRecalls.Clear();
        _chatLoading = false;
        _loadingOlder = false;
        _chatRefreshing = false;
        _chatStatus = string.Empty;
        _dormantChatId = keepDormant ? closedChatId : string.Empty;
        if (!keepDormant && !deferDataRelease)
        {
            ClearChatData();
        }

        ClearGroupMembers();
        _sendStatus = string.Empty;
        NotifyChatState();
    }

    /// <summary>
    /// 返回列表的 Slide 转场结束后再由界面调用：聊天页已经拆掉，这里把当前会话留在
    /// ViewModel 里的消息、解析缓存、联系人、图片和行对象一并清掉，不再保留休眠会话。
    /// </summary>
    public void ReleaseChatData()
    {
        if (_chatOpen)
        {
            return;
        }

        ClearChatData();
    }

    private void ClearChatData()
    {
        _chatTimeline.Release();
        _chatJsonCache = new ConcurrentDictionary<long, ParsedChatJson>();
        _chatUsers.Clear();
        _chatUsers.TrimExcess();
        _chatContacts = new ChatContactDirectory();
        _localPhotos.Clear();
        _localPhotos.TrimExcess();
        _pendingMessage = null;
        _expandedRecalls.Clear();
        _expandedRecalls.TrimExcess();
        _readAvatars = [];
        _readAccounts = [];
        ChatRows.Clear();
        ChatRows.TrimExcess();
        _chatStateCache.Clear();
        _chatStateCache.TrimExcess();
        _chatRenderStart = 0;
        _chatRenderFromOlderPage = false;
    }

    /// <summary>退出登录 / 面板重开：整块清掉，别把上一个号的消息留在内存里。</summary>
    public void Reset()
    {
        EndChatSession();
        NotificationState.OpenConversationId = null;
        ExitSelect();
        CancelReply();
        ExitMerge();
        CloseHistorySearch();
        _chat = null;
        _chatStreak = null;
        _chatOpen = false;
        _dormantChatId = string.Empty;
        _shareCardStateCache.Clear();
        _shareCommentCache.Clear();
        _shareCardStateInFlight.Clear();
        _shareCommentInFlight.Clear();
        _revealedBlockedShares.Clear();
        _shareCardLookupRunning = false;
        _shareCardLookupDirty = false;
        _chatLoading = false;
        _loadingOlder = false;
        _chatRefreshing = false;
        _chatRefreshGen++;   // 作废在飞的后台补洞
        CancelPendingSend();
        _chatStatus = string.Empty;
        _sendStatus = string.Empty;
        _hasMore = false;
        _olderCursor = 0;
        _atHistoryAnchor = false;   // 换会话/退出：一律先按"最新一页"算
        _readReportUs = 0;
        _readReportAt = 0;   // 换会话/重置：第一报别被上一轮的节流压住
        _readUs = 0;
        _readAskAt = 0;      // 同上：新会话的第一问别压着
        _seenMessages.Clear();
        _seenOrder.Clear();
        ClearChatData();
        ClearGroupMembers();
        Rows.Clear();
        _snapshotApplied = false;
        _dataGen++;   // 在飞的角标预取作废
        RefreshTotalUnread();
        _stickerItems.Clear();
        _stickerStatus = string.Empty;
        _stickerPane = StickerSource.Trending;
        _searchKeyword = string.Empty;
        _searchCursor = 0;
        _searchHasMore = false;
        _status = string.Empty;
        _isLoading = false;
        _streakDate = DateOnly.MinValue;   // 换号/重开：下一版必须真拉，上一个号的日期不算数
        _searchActive = false;
        _userSearchStatus = string.Empty;
        _chatSearchStatus = string.Empty;
        MessageSearchText = string.Empty;
        _searchGen++;   // 作废在飞的那一发搜索，别把上一个号的结果铺回来
        SearchResults.Clear();
        UserSearchResults.Clear();
        // 故意不动 _searchTab：SelectorBar 的选中项在界面那一侧，换号后要保持一致。
        NotifyState();
        NotifyChatState();
        NotifyStickerState();
        NotifySearchState();
    }

    /// <summary>
    /// 补一段更早的消息（往 _chatMessages 头部并，重建时间分隔）。
    /// 界面滚到顶部附近时自动调用；搜索命中的引用跳转也会用它继续往前找。
    /// </summary>
    public async Task LoadOlderAsync()
    {
        await LoadOlderCoreAsync(deferVisible: false);
    }

    /// <summary>
    /// 顶部自适应分页的预取入口：只把更早一页并进时间线，先藏在当前窗口左侧
    /// （<see cref="_chatRenderStart"/>），不碰 <see cref="ChatRows"/>。界面随后按小批
    /// 调 <see cref="RevealOlderChatRowsAsync"/>，避免整页一次性铺进 ListView。
    /// 返回本次新增的消息条数。
    /// </summary>
    internal Task<int> LoadOlderPageAsync() => LoadOlderCoreAsync(deferVisible: true);

    private async Task<int> LoadOlderCoreAsync(bool deferVisible)
    {
        if (_chat is null
            || _chatSession is not { } session
            || _chatLoading || _loadingOlder || _chatRefreshing)
        {
            return 0;
        }

        // 兜底：若某个入口只铺了窗口（_chatRenderStart > 0），引用跳转需要一次展开；
        // 顶部自适应分页则应先让界面按小批放行完，再来取下一页。
        if (_chatRenderStart > 0)
        {
            if (deferVisible)
            {
                return 0;
            }

            _chatRenderStart = 0;
            _chatRenderFromOlderPage = false;
            await PrepareChatJsonAsync(_chatMessages);
            if (_chat is null)
            {
                return 0;
            }

            await RebuildChatRowsAsync();
            NotifyChatState();
            return 0;
        }

        if (!_hasMore)
        {
            return 0;
        }

        // 本地这一页已经整段铺开，才向服务端翻下一页。
        _chatRenderStart = 0;
        _chatRenderFromOlderPage = false;
        if (!deferVisible)
        {
            await PrepareChatJsonAsync(_chatMessages);
            await RebuildChatRowsAsync();   // 本地还没上屏的那段先露出来，网络那一发失败也不至于一直藏着
        }

        _loadingOlder = true;
        NotifyChatState();
        int added = 0;
        try
        {
            ImMessagePage page = await Task.Run(() => Douyin.Feed.ImMessagesAsync(_chat, _olderCursor, session.Token));
            if (!ChatSessionCurrent(session.Version, _chat.Id))
            {
                return 0;
            }

            foreach (ImMessage message in page.Items)
            {
                Remember(message);
            }

            (List<ImMessage> merged, int inserted) = ChatTimeline.MergeOlder(_chatMessages, page.Items);
            added = inserted;
            if (added > 0)
            {
                _chatMessages.Clear();
                _chatMessages.AddRange(merged);
            }

            SeedChatContacts(page.Items);
            Task usersTask = LoadChatUsersAsync(page.Items);
            Task<IReadOnlyList<EmojiItem>> emojiTask = EnsureEmojisAsync();
            _olderCursor = page.MinSortUs > 0 ? page.MinSortUs : _olderCursor;
            _hasMore = page.HasMore && page.Items.Count > 0;

            if (deferVisible)
            {
                // 新页先停在视口左边：ChatRows 仍是原来那些行，滚动位置不动。
                // 后续每次只 Reveal 几条，让 ItemsRepeater 的虚拟化布局有喘息。
                _chatRenderStart = Math.Clamp(added, 0, _chatMessages.Count);
                _chatRenderFromOlderPage = _chatRenderStart > 0;
                await PrepareChatJsonAsync(page.Items);
            }

            // 气泡里的 [码] 要在建行之前有表情表，否则首开会一直显示字面码。
            // 表是一次运行一份的缓存，取不到就照常出字（不阻塞聊天）；群成员资料与表情表并行取。
            try
            {
                await emojiTask;
            }
            catch
            {
            }

            await usersTask;

            if (deferVisible)
            {
                _chatStatus = _chatMessages.Count == 0 ? "还没有消息" : string.Empty;
                return added;
            }

            await PrepareChatJsonAsync(_chatMessages);
            await RebuildChatRowsAsync();
            _chatStatus = _chatMessages.Count == 0 ? "还没有消息" : string.Empty;
            return added;
        }
        catch (OperationCanceledException)
        {
            // 切会话/关聊天窗主动作废。
            return 0;
        }
        catch (Exception ex)
        {
            _chatStatus = "更早的消息没读回来：" + ex.Message;
            return 0;
        }
        finally
        {
            _loadingOlder = false;
            NotifyChatState();
        }
    }

    /// <summary>
    /// 发文本（含官方表情码）。按下就把这条"发送中"推到列表（行上挂 ProgressRing），
    /// 不等回执；回执到了换成正式条目，发不出去就摘掉并把原因写到 SendStatus。
    /// </summary>
    public async Task<bool> SendTextAsync(string text)
    {
        if (_chat is not { } chat || _chatSession is not { } session || _sending || text.Length == 0)
        {
            return false;
        }

        int sendGeneration = ++_sendGeneration;
        int sessionVersion = session.Version;
        _sending = true;
        _sendStatus = string.Empty;
        ChatMessageRow? replyTo = _replyTo;
        string content = Douyin.Feed.ImTextContent(text);
        AppendPending(content, 7, replyTo is null ? null : ReferOf(replyTo));
        NotifyChatState();
        try
        {
            (bool ok, long serverId, string note) = replyTo is null
                ? await Douyin.Feed.ImSendTextAsync(chat, text, CancellationToken.None)
                : await Douyin.Feed.ImReplyAsync(chat, text, ReferOf(replyTo), CancellationToken.None);
            if (!SendSessionCurrent(sendGeneration, sessionVersion, chat.Id))
            {
                return false;
            }

            if (!ok)
            {
                SetSendNote(note);
                DropPending();
                return false;
            }

            SettlePending(content, 7, serverId, replyTo is null ? null : ReferOf(replyTo));
            TouchPreview(text);
            ScheduleStreakRefresh();
            if (replyTo is not null)
            {
                // 引用条是一次性的：发出去这一发就算用掉了，下一句想再引用得重新点「回复」。
                CancelReply();
            }

            return true;
        }
        catch (Exception ex)
        {
            if (!SendSessionCurrent(sendGeneration, sessionVersion, chat.Id))
            {
                return false;
            }

            SetSendNote("发送失败：" + ex.Message);
            DropPending();
            return false;
        }
        finally
        {
            if (sendGeneration == _sendGeneration)
            {
                _sending = false;
                NotifyChatState();
            }
        }
    }

    /// <summary>发一张表情包（网页版点一下直接发，message_type=5）。同样是先上屏、回执到了再落定。</summary>
    public async Task<bool> SendStickerAsync(ImSticker sticker)
    {
        if (_chat is not { } chat || _chatSession is not { } session || _sending)
        {
            return false;
        }

        int sendGeneration = ++_sendGeneration;
        int sessionVersion = session.Version;
        _sending = true;
        _sendStatus = string.Empty;
        string content = Douyin.Feed.ImStickerContent(sticker);
        AppendPending(content, 5);
        NotifyChatState();

        // 「最近」这一格按点发送那一下就记，不等回执：服务端那对 record/fetch 实测写了读不回
        // （见 <see cref="ImRecentStickerStore"/> 头注），而这一格要的是"我刚才发过什么"，
        // 发送成没成都该留痕——回执失败那条虽然还回来了，但你确实挑过它。
        ImRecentStickerStore.Record(new ImRecentStickerStore.Entry(
            sticker.Id,
            sticker.DisplayName,
            sticker.Uri,
            sticker.Url,
            sticker.Width,
            sticker.Height,
            sticker.Animated,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            sticker.AnimateUrl));
        try
        {
            (bool ok, long serverId, string note) =
                await Douyin.Feed.ImSendStickerAsync(chat, sticker, CancellationToken.None);
            if (!SendSessionCurrent(sendGeneration, sessionVersion, chat.Id))
            {
                return false;
            }

            if (!ok)
            {
                SetSendNote(note);
                DropPending();
                return false;
            }

            SettlePending(content, 5, serverId);
            TouchPreview("[表情]");
            ScheduleStreakRefresh();
            return true;
        }
        catch (Exception ex)
        {
            if (!SendSessionCurrent(sendGeneration, sessionVersion, chat.Id))
            {
                return false;
            }

            SetSendNote("表情发不出去：" + ex.Message);
            DropPending();
            return false;
        }
        finally
        {
            if (sendGeneration == _sendGeneration)
            {
                _sending = false;
                NotifyChatState();
            }
        }
    }

    /// <summary>
    /// 发一张图片（本地字节先直传换资源号，再走同一条发送链）。
    /// 成功就把自己那条贴回聊天窗，输入侧的待发图由界面清。
    /// </summary>
    public async Task<bool> SendImageAsync(byte[] data, string fileName)
    {
        if (_chat is not { } chat || _chatSession is not { } session || _sending || data.Length == 0)
        {
            return false;
        }

        int sendGeneration = ++_sendGeneration;
        int sessionVersion = session.Version;
        _sending = true;
        _sendStatus = string.Empty;
        NotifyChatState();
        try
        {
            (bool ok, long serverId, string note, string content) =
                await Douyin.Feed.ImSendImageAsync(chat, data, fileName, CancellationToken.None);
            if (!SendSessionCurrent(sendGeneration, sessionVersion, chat.Id))
            {
                return false;
            }

            if (!ok)
            {
                _sendStatus = note;
                return false;
            }

            ImageSource? localPhoto = await DecodeLocalPhotoAsync(data);
            if (!SendSessionCurrent(sendGeneration, sessionVersion, chat.Id))
            {
                return false;
            }

            AppendOwn(content, 27, serverId, localPhoto);
            TouchPreview("[图片]");
            ScheduleStreakRefresh();
            return true;
        }
        catch (Exception ex)
        {
            if (!SendSessionCurrent(sendGeneration, sessionVersion, chat.Id))
            {
                return false;
            }

            _sendStatus = "图片发不出去：" + ex.Message;
            return false;
        }
        finally
        {
            if (sendGeneration == _sendGeneration)
            {
                _sending = false;
                NotifyChatState();
            }
        }
    }

    /// <summary>把刚发出去那张图的本地字节解成一张图：发送回执里没有可解码的地址，气泡先画这一份。</summary>
    private static async Task<ImageSource?> DecodeLocalPhotoAsync(byte[] data)
    {
        try
        {
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await stream.WriteAsync(data.AsBuffer());
            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
        catch (Exception)
        {
            return null;   // 解不动就退回「[图片]」那行字，不影响已经发出去的消息
        }
    }

    /// <summary>官方表情表：盘上那份先顶上（EmojiCatalog 静态构造时已读盘）；后台整表对一次，一次运行只发一发。</summary>
    internal async Task<IReadOnlyList<EmojiItem>> EnsureEmojisAsync()
    {
        if (EmojiCatalog.Count > 0)
        {
            _ = RefreshEmojisAsync();
            return EmojiCatalog.List;
        }

        try
        {
            return await (_emojiTask ??= LoadEmojisAsync());
        }
        catch
        {
            _emojiTask = null;
            throw;
        }
    }

    /// <summary>后台对表（一次运行一发）：与盘上那份不同就覆盖并让正文重排；失败就留盘上那份。</summary>
    private Task RefreshEmojisAsync() => _emojiRefresh ??= RefreshEmojisCoreAsync();

    private static async Task RefreshEmojisCoreAsync()
    {
        try
        {
            IReadOnlyList<EmojiItem> list = await Task.Run(() => Douyin.Feed.EmojiListAsync(CancellationToken.None));
            EmojiCatalog.Set(list);
        }
        catch
        {
            // 对表失败：盘上那份照用，下次运行再对
        }
    }

    private static async Task<IReadOnlyList<EmojiItem>> LoadEmojisAsync()
    {
        IReadOnlyList<EmojiItem> list = await Task.Run(() => Douyin.Feed.EmojiListAsync(CancellationToken.None));
        EmojiCatalog.Set(list);
        return EmojiCatalog.List;
    }

    /// <summary>表情包资源（热门那一组）：View 只取一次；失败放空、下次再试。</summary>
    public async Task<IReadOnlyList<ImSticker>> EnsureStickersAsync()
    {
        if (_stickers.Count > 0)
        {
            return _stickers;
        }

        try
        {
            // 与 EmojiList / 收藏同一条口径：取数层没有 ConfigureAwait(false)，直接 await 会让
            // 「签名 + 整页 JSON 解析」续在开面板那一拍的 UI 线程上（f7496ac 那轮漏掉了这一处：
            // 它写成 _stickerTask ??= 的嵌套形式，按 await Douyin.Feed 搜不到）。
            Task<IReadOnlyList<ImSticker>> task = _stickerTask ??=
                Task.Run(() => Douyin.Feed.ImStickersAsync(force: false, CancellationToken.None));
            _stickers = await task;
            AddStickerCatalog(_stickers);
            return _stickers;
        }
        catch
        {
            _stickerTask = null;
            throw;
        }
        finally
        {
            _stickerTask = null;
        }
    }

    /// <summary>面板预取/打开收藏 tab 前先把「我的收藏」取上：主要是为了让热门/搜索里的右键菜单认得出已收藏，
    /// 顺带把这一叠喂进地址反查表（老贴纸消息认 id 要用）。</summary>
    public async Task EnsureFavoritesAsync()
    {
        try
        {
            AddStickerCatalog(await Task.Run(() => Douyin.Feed.ImFavoriteStickersAsync(force: false, CancellationToken.None)));
        }
        catch
        {
            // 收藏列表取不到不影响热门/搜索/发送
        }
    }

    /// <summary>「最近」这一格吃本机账本，不吃 <c>recent/sticker/fetch</c>——那对端点实测写了读不回，
    /// 详见 <see cref="ImRecentStickerStore"/> 的头注。账本本就按新→旧存，直接摊平给界面。</summary>
    private static IReadOnlyList<ImSticker> LocalRecentStickers() =>
        [.. ImRecentStickerStore.Snapshot().Select(e => new ImSticker(
            e.Id, e.Name, e.Uri, [e.Url], e.Width, e.Height, e.Animated,
            AnimateUrlList: e.AnimateUrl.Length > 0 ? [e.AnimateUrl] : null))];

    /// <summary>「按自己起的名字搜」那一叠：整本命名账本扫一遍，不赌那枚表情此刻有没有摆在某一格里。
    /// 账本记名字时把图址/尺寸一起带走了，所以搜出来直接就能画、能发。</summary>
    private static IReadOnlyList<ImSticker> LocalNamedStickers(string keyword) =>
        [.. ImStickerNameStore.Search(keyword).Select(e => new ImSticker(
            e.Id, e.Name, e.Uri, [e.Url], e.Width, e.Height, e.Animated,
            AnimateUrlList: e.AnimateUrl.Length > 0 ? [e.AnimateUrl] : null))];

    /// <summary>削成一把能跨来源对表的钥匙：<c>tos-cn-o-0812/o0IABm…</c>（桶/名字）。
    /// 官方 uri 就是这一串，url_list 里那条只是多了协议、host、可选的 <c>obj/</c>、
    /// <c>~tplv-…webp</c> 尾巴和签名参数；两边都削到这一段才谈得上 Ordinal 相等。</summary>
    private static string StickerKeyOf(string urlOrUri)
    {
        string s = urlOrUri;
        int scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            int path = s.IndexOf('/', scheme + 3);
            if (path < 0)
            {
                return string.Empty;
            }

            s = s[(path + 1)..];
        }

        int cut = s.IndexOfAny(['?', '#', '~']);
        if (cut >= 0)
        {
            s = s[..cut];
        }

        if (s.StartsWith("obj/", StringComparison.Ordinal))
        {
            s = s[4..];
        }

        return s.Trim('/');
    }

    /// <summary>「地址 → 那一枚表情」的反查表：本机见过的每一枚都记一笔（面板摊过的、服务端热门与收藏、
    /// 两份本地台账）。只用来给正文没带 id 的老贴纸消息认回资源号，不参与取数。</summary>
    private readonly ConcurrentDictionary<string, ImSticker> _stickerByKey = new(StringComparer.Ordinal);
    private bool _localLedgerSeeded;

    private void AddStickerCatalog(IReadOnlyList<ImSticker> list)
    {
        foreach (ImSticker sticker in list)
        {
            if (sticker.Id.Length == 0 || sticker.Id == "0")
            {
                continue;
            }

            string key = StickerKeyOf(sticker.Uri.Length > 0 ? sticker.Uri : sticker.Url);
            if (key.Length > 0)
            {
                _stickerByKey.TryAdd(key, sticker);
            }
        }
    }

    /// <summary>按地址认回那一枚（认不出回 null，调用方就不摆收藏这一手）。</summary>
    private ImSticker? FindStickerByAddress(string uri, string url)
    {
        if (!_localLedgerSeeded)
        {
            _localLedgerSeeded = true;
            AddStickerCatalog(LocalRecentStickers());
            AddStickerCatalog([.. ImStickerNameStore.Snapshot().Select(e => new ImSticker(
                e.Id, e.Name, e.Uri, [e.Url], e.Width, e.Height, e.Animated,
                AnimateUrlList: e.AnimateUrl.Length > 0 ? [e.AnimateUrl] : null))]);
        }

        string key = StickerKeyOf(uri.Length > 0 ? uri : url);
        return key.Length > 0 && _stickerByKey.TryGetValue(key, out ImSticker? hit) ? hit : null;
    }

    /// <summary>切表情包来源：最近 / 收藏 / 热门 / 搜索。</summary>
    public async Task ShowStickerPaneAsync(StickerSource pane)
    {
        _stickerPane = pane;
        _stickerStatus = string.Empty;
        _stickerLoading = true;
        _searchHasMore = false;
        NotifyStickerState();
        try
        {
            switch (pane)
            {
                case StickerSource.Recent:
                    IReadOnlyList<StickerItem> recent = RecentStickerView();
                    if (!SameStickerView(_stickerItems, recent))
                    {
                        _stickerItems.ReplaceAll(recent);
                    }
                    else
                    {
                        RefreshStickerFavorites(recent);
                    }

                    if (_stickerItems.Count == 0)
                    {
                        _stickerStatus = "还没有最近用过的表情包";
                    }

                    break;

                case StickerSource.Favorite:
                    IReadOnlyList<ImSticker> favorites =
                        await Task.Run(() => Douyin.Feed.ImFavoriteStickersAsync(force: false, CancellationToken.None));
                    FillStickerItems(favorites, allFavorite: true);
                    if (_stickerItems.Count == 0)
                    {
                        _stickerStatus = "还没有收藏表情包。在热门或搜索结果上点右键可以收藏。";
                    }

                    break;

                case StickerSource.Trending:
                    FillStickerItems(await EnsureStickersAsync(), allFavorite: false);
                    if (_stickerItems.Count == 0)
                    {
                        _stickerStatus = "表情包是空的";
                    }

                    break;

                case StickerSource.Search:
                    if (_searchKeyword.Length == 0)
                    {
                        _stickerItems.Clear();
                        _stickerStatus = "请在输入框中进行搜索";
                    }
                    else
                    {
                        await SearchFirstPageAsync();
                    }

                    break;
            }
        }
        catch (Exception ex)
        {
            _stickerStatus = "表情包读取失败：" + ex.Message;
        }
        finally
        {
            _stickerLoading = false;
            NotifyStickerState();
        }
    }

    /// <summary>顶部那枚常驻搜索框把词交到这里：**只存词，不发请求**。发请求交给"切到搜索格"那一下
    /// （<see cref="ShowStickerPaneAsync"/> 的 Search 分支会去走第一页），这样一次回车只搜一遍——
    /// 否则页签抬起一次、这里再发一次，就是同一发搜索打两遍。</summary>
    public void SetSearchKeyword(string keyword) => _searchKeyword = keyword.Trim();

    /// <summary>搜索结果「看更多」：按 next_cursor 接一页。</summary>
    public async Task LoadMoreStickersAsync()
    {
        if (_stickerPane != StickerSource.Search || !_searchHasMore || _stickerLoading || _searchKeyword.Length == 0)
        {
            return;
        }

        _stickerLoading = true;
        NotifyStickerState();
        try
        {
            int seq = _searchSeq;   // 这一发续的是"当时那一页搜索"；中途又被提交了新词就该整页作废
            ImStickerPage page = await Task.Run(() => Douyin.Feed.ImSearchStickersAsync(
                _searchKeyword, _searchCursor, _chat?.Id ?? string.Empty, CancellationToken.None));
            if (seq != _searchSeq)
            {
                return;
            }

            AppendStickerItems(page.Items, allFavorite: false);
            _searchCursor = page.NextCursor;
            _searchHasMore = page.HasMore;
            if (page.Items.Count == 0)
            {
                _stickerStatus = "没有更多了";
            }
        }
        catch (Exception ex)
        {
            _stickerStatus = "接下一页失败：" + ex.Message;
        }
        finally
        {
            _stickerLoading = false;
            NotifyStickerState();
        }
    }

    /// <summary>聊天里对一枚贴纸右键「进收藏」：拿这一行从正文解出来的 id / uri / 图址，走面板那侧同一条
    /// <c>sticker/collect</c> 写链（不另开一条）。回执不新造界面——服务端那份收藏账本在成功当场就被补上，
    /// 所以只让那一枚菜单文案重读一次账本；服务端原话顺手落进状态行（面板开着时看得见）。</summary>
    public async Task CollectChatStickerAsync(ChatMessageRow row)
    {
        var sticker = new ImSticker(row.StickerId, string.Empty, row.StickerUri, [row.StickerUrl], 0, 0, false);
        try
        {
            (bool ok, string note) = await Douyin.Feed.ImStickerCollectAsync(sticker, true, CancellationToken.None);
            _stickerStatus = ok ? note : "没收藏上：" + note;
            NotifyStickerState();
        }
        catch (Exception ex)
        {
            _stickerStatus = "没收藏上：" + ex.Message;
            NotifyStickerState();
        }
        finally
        {
            row.RefreshStickerFavoriteText();
        }
    }

    /// <summary>会话行「分享」与多选转发的目标清单：照视频页分享面板同一份来源（会话列表里带 ticket 的
    /// 才发得出去），但直接取面板已经装载的那一份，不再另打一发 <c>ImConversationsAsync</c>。</summary>
    public IReadOnlyList<ShareTargetRow> ForwardTargets() => Rows
        .Where(static r => r.Conversation.Ticket.Length > 0)
        .Take(12)
        .Select(static r => new ShareTargetRow(r.Conversation))
        .ToList();

    /// <summary>把一条消息原样转发给某个会话（写）。转发落在**对方那个会话**里，当前会话不新增行，
    /// 所以这一手只写状态行、不动 ChatRows。失败时把服务端原话带回状态行，不自己编原因。</summary>
    public async Task<bool> ForwardRowAsync(ChatMessageRow row, ImConversation target, string targetName)
    {
        if (row.RawContent.Length == 0)
        {
            SetSendNote("这条消息没带正文，转不了");
            return false;
        }

        SetSendNote("正在转发给 " + targetName + "…");
        try
        {
            (bool ok, _, string note) = await Douyin.Feed.ImForwardAsync(
                target, row.RawContent, row.MessageType, CancellationToken.None);
            SetSendNote(ok ? "已转发给 " + targetName : "转发失败：" + note);
            return ok;
        }
        catch (Exception ex)
        {
            SetSendNote("转发失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 多选转发：勾上的每一条按原样发到目标会话，一条一发（官网的多选转发就是逐条重发；
    /// 打包成 136 那种「合并转发」是另一手，端点另说）。做完收掉多选模式，结果写状态行。
    /// 中途失败不停手：已经发出去的那几条收不回来，继续发完再如实报"几成几败"，
    /// 比一失败就撂下、让用户猜发到第几条好。
    /// </summary>
    public async Task ForwardSelectedAsync(ImConversation target, string targetName)
    {
        IReadOnlyList<ChatMessageRow> picked = SelectedRows;
        if (picked.Count == 0)
        {
            SetSendNote("没勾上任何一条");
            return;
        }

        if (target.Ticket.Length == 0)
        {
            SetSendNote("那个会话缺 ticket，发不出去");
            return;
        }

        int done = 0;
        string lastNote = string.Empty;
        foreach (ChatMessageRow row in picked)
        {
            if (row.RawContent.Length == 0)
            {
                lastNote = "有一条没带正文，跳过了";
                continue;
            }

            try
            {
                (bool ok, _, string note) = await Douyin.Feed.ImForwardAsync(
                    target, row.RawContent, row.MessageType, CancellationToken.None);
                if (ok)
                {
                    done++;
                }
                else
                {
                    lastNote = note;
                }
            }
            catch (Exception ex)
            {
                lastNote = ex.Message;
            }
        }

        FinishSelectAction(done > 0
            ? "已转发 " + done + "/" + picked.Count + " 条给 " + targetName
                + (lastNote.Length > 0 ? "（" + lastNote + "）" : string.Empty)
            : "转发失败：" + (lastNote.Length > 0 ? lastNote : "一条都没发出去"));
    }

    /// <summary>
    /// 合并转发（多选那一条命令）：把勾上的整批打包成一张 136「聊天记录」卡发给目标会话。
    /// 与逐条转发是两发不同的东西，所以两个按钮各走各的链，不拿一个凑数。
    /// </summary>
    public async Task MergeForwardSelectedAsync(ImConversation target, string targetName)
    {
        IReadOnlyList<ChatMessageRow> picked = SelectedRows;
        if (picked.Count == 0)
        {
            SetSendNote("没勾上任何一条");
            return;
        }

        if (target.Ticket.Length == 0)
        {
            SetSendNote("那个会话缺 ticket，发不出去");
            return;
        }

        SetSendNote("正在把 " + picked.Count + " 条合并转发给 " + targetName + "…");
        try
        {
            var items = new List<ImMergeItem>(picked.Count);
            foreach (ChatMessageRow row in picked)
            {
                items.Add(new ImMergeItem(row.Source, SenderLabelOf(row)));
            }

            (bool ok, _, string note) = await Douyin.Feed.ImMergeForwardAsync(
                target, items, CancellationToken.None);
            FinishSelectAction(ok
                ? "已把 " + picked.Count + " 条合并转发给 " + targetName
                : "合并转发失败：" + note);
        }
        catch (Exception ex)
        {
            FinishSelectAction("合并转发失败：" + ex.Message);
        }
    }

    #region 聊天记录卡（136）点开的那面

    /// <summary>点开栈：聊天记录里再套一张聊天记录卡时，「返回」退一层、「收起」整面关掉。
    /// 每层存着已经取回的那几行，退回去不重发那一串分片请求。</summary>
    private readonly List<(string Title, List<ChatMessageRow> Rows)> _mergeStack = [];

    private bool _mergeOpen;

    private bool _mergeLoading;

    /// <summary>现在这面读的是哪张卡：同一张卡重复点不重发那一串请求（分片地址一次一签，重发也是白跑）。</summary>
    private long _mergeCardId;

    /// <summary>这一面的代数：换会话/收起时 +1。手里那一发还没回来的点开看到代数变了就把结果丢掉——
    /// 不然它会把上一层已经清空的栈写出一个越界，或者把上一个会话的记录铺进这一面。</summary>
    private int _mergeGen;

    /// <summary>查看器里的那几行：与聊天窗同一具 <see cref="ChatMessageRow"/>，所以画法是同一套模板。</summary>
    public ObservableCollection<ChatMessageRow> MergeRows { get; } = [];

    public string MergeViewerTitle { get; private set; } = "聊天记录";

    /// <summary>底下那行人话：取数层的原话（哪一环没成、哪一片没取到），没有就收起。</summary>
    public string MergeNote { get; private set; } = string.Empty;

    public Visibility MergeNoteVisibility => MergeNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility MergeViewerVisibility => _mergeOpen ? Visibility.Visible : Visibility.Collapsed;

    public Visibility MergeBusyVisibility => _mergeLoading ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>一条记录都没有、也不在取的那几发中间时，列表那一格出一句话（加载…或打不开的原因）。</summary>
    public string MergeStatusText { get; private set; } = string.Empty;

    public Visibility MergeStatusVisibility => MergeRows.Count > 0 || MergeStatusText.Length == 0
        ? Visibility.Collapsed
        : Visibility.Visible;

    /// <summary>栈里还有上一层才给「返回」。</summary>
    public Visibility MergeBackVisibility => _mergeStack.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 点开一张 136 卡：把卡片本体交回取数层，由它换分片地址、解密、拼回这一批消息
    /// （见 <see cref="IDouyinFeed.ImMergeOpenAsync"/>）。顺序照服务端给的来，界面不自己排。
    /// </summary>
    public async Task OpenMergeAsync(ChatMessageRow card)
    {
        if (_chat is null || card.MessageType != 136 || _mergeLoading
            || (_mergeOpen && _mergeCardId == card.ServerId))
        {
            return;
        }

        ImConversation chat = _chat;
        int gen = ++_mergeGen;
        _mergeCardId = card.ServerId;
        _mergeOpen = true;
        _mergeLoading = true;
        MergeRows.Clear();
        MergeViewerTitle = card.MergeTitle;
        _mergeStack.Add((card.MergeTitle, []));
        SetMergeStatus("加载中…");
        SetMergeNote(string.Empty);
        NotifyMergeViewer();
        try
        {
            (bool ok, IReadOnlyList<ImMergeRecord> records, string note) =
                await Douyin.Feed.ImMergeOpenAsync(chat, card.Source, CancellationToken.None);
            if (gen != _mergeGen)
            {
                // 这一发还在路上的时候换过会话或收起过这一面：结果丢掉，别写进已经清空的栈。
                return;
            }

            var rows = new List<ChatMessageRow>(records.Count);
            foreach (ImMergeRecord record in records)
            {
                rows.Add(CreateMergeRow(record));
            }

            if (rows.Count == 0)
            {
                SetMergeStatus("打不开：" + (note.Length > 0 ? note : "这一张卡里没有可显示的记录"));
            }
            else
            {
                foreach (ChatMessageRow row in rows)
                {
                    MergeRows.Add(row);
                }

                _mergeStack[^1] = (card.MergeTitle, rows);
                if (note.Length > 0)
                {
                    SetMergeNote(note);
                }
            }
        }
        catch (Exception ex)
        {
            if (gen == _mergeGen)
            {
                SetMergeStatus("打不开：" + ex.Message);
            }
        }
        finally
        {
            if (gen == _mergeGen)
            {
                _mergeLoading = false;
                NotifyMergeViewer();
            }
        }
    }

    /// <summary>退回上一层（从一张卡里又点开一张时用）；已经在最外层就不动。</summary>
    public void MergeBack()
    {
        if (_mergeStack.Count < 2 || _mergeLoading)
        {
            return;
        }

        _mergeStack.RemoveAt(_mergeStack.Count - 1);
        (string title, List<ChatMessageRow> rows) = _mergeStack[^1];
        MergeRows.Clear();
        foreach (ChatMessageRow row in rows)
        {
            MergeRows.Add(row);
        }

        MergeViewerTitle = title;
        _mergeCardId = 0;
        SetMergeStatus(rows.Count == 0 ? "这一层没有记录" : string.Empty);
        SetMergeNote(string.Empty);
        NotifyMergeViewer();
    }

    /// <summary>整面收掉：栈清空，下一次点卡重新取（分片地址是一次一签，留着也没用）。</summary>
    public void ExitMerge()
    {
        _mergeGen++;   // 手里那一发如果还在路上，回来时看到代数变了就自己丢掉
        _mergeStack.Clear();
        _mergeStack.TrimExcess();
        _mergeOpen = false;
        _mergeLoading = false;
        _mergeCardId = 0;
        MergeRows.Clear();
        SetMergeStatus(string.Empty);
        SetMergeNote(string.Empty);
        NotifyMergeViewer();
    }

    private void NotifyMergeViewer()
    {
        Notify(nameof(MergeViewerVisibility));
        Notify(nameof(MergeBusyVisibility));
        Notify(nameof(MergeStatusText));
        Notify(nameof(MergeStatusVisibility));
        Notify(nameof(MergeNote));
        Notify(nameof(MergeNoteVisibility));
        Notify(nameof(MergeBackVisibility));
        Notify(nameof(MergeViewerTitle));
    }

    private void SetMergeStatus(string text)
    {
        MergeStatusText = text;
        Notify(nameof(MergeStatusText));
        Notify(nameof(MergeStatusVisibility));
    }

    private void SetMergeNote(string note)
    {
        MergeNote = note;
        Notify(nameof(MergeNote));
        Notify(nameof(MergeNoteVisibility));
    }

    /// <summary>一条合并记录折成一行：文字/图片/贴纸/分享卡与聊天窗共用同一套画法；
    /// 取数层判"这条不画正文"的那几条（撤回、对我不可见、服务端标了降级）只出它那一句摘要。</summary>
    private ChatMessageRow CreateMergeRow(ImMergeRecord record)
    {
        ImConversation chat = _chat!;
        ImContact? sender = null;
        if (chat.Type == 2 && !record.Message.IsMine && record.Message.SenderSecUid.Length > 0)
        {
            _chatUsers.TryGetValue(record.Message.SenderSecUid, out sender);
        }

        return new ChatMessageRow(
            record.Message, chat, sender,
            showSenderName: true,
            findSticker: FindStickerByAddress,
            mergeNick: record.NickName,
            mergeSummary: record.Summary);
    }

    #endregion 聊天记录卡（136）点开的那面

    /// <summary>
    /// 多选删除：勾上的每一条各发一发 701（服务端没有批量删单条的口，官网也是一条一发）。
    /// 中途失败不停手，与逐条转发同一处置：已经删掉的收不回来，报"几成几败"比撂下让用户猜好。
    /// </summary>
    public async Task DeleteSelectedAsync()
    {
        IReadOnlyList<ChatMessageRow> picked = SelectedRows;
        if (_chat is null || picked.Count == 0)
        {
            SetSendNote("没勾上任何一条");
            return;
        }

        int done = 0;
        string lastNote = string.Empty;
        var removed = new List<long>();
        foreach (ChatMessageRow row in picked)
        {
            DropChatRow(row.ServerId);   // 照单条那样当场摘掉：这几发一串起来等得没人受得住
        }

        foreach (ChatMessageRow row in picked)
        {
            try
            {
                (bool ok, string note) = await Douyin.Feed.ImDeleteAsync(_chat, row.ServerId, CancellationToken.None);
                if (ok)
                {
                    done++;
                    removed.Add(row.ServerId);
                }
                else
                {
                    lastNote = note;
                }
            }
            catch (Exception ex)
            {
                lastNote = ex.Message;
            }
        }

        if (removed.Count > 0)
        {
            _chatMessages.RemoveAll(m => removed.Contains(m.ServerId));
        }

        ExitSelect();
        if (done < picked.Count)
        {
            await RebuildChatRowsAsync();   // 有没落账的：整表重铺把它们放回原位
        }

        SetSendNote(done > 0
            ? "已删除 " + done + "/" + picked.Count + " 条"
                + (lastNote.Length > 0 ? "（" + lastNote + "）" : string.Empty)
            : "删除失败：" + (lastNote.Length > 0 ? lastNote : "一条都没删掉"));
    }

    /// <summary>
    /// 撤回自己发的那一条（写）。成功不自己动界面：服务端随后推一条 40001 提示，
    /// 原件由既有的撤回链路收起成「谁 撤回了一条消息」——那才是官网撤回之后长出来的样子。
    /// 时间窗由服务端判（超窗那句原话上屏），界面上不摆一个猜出来的秒数。
    /// </summary>
    public async Task RecallRowAsync(ChatMessageRow row)
    {
        if (_chat is null || row.ServerId <= 0)
        {
            return;
        }

        try
        {
            (bool ok, string note) = await Douyin.Feed.ImRecallAsync(_chat, row.ServerId, CancellationToken.None);
            SetSendNote(ok ? note : "撤回失败：" + note);
        }
        catch (Exception ex)
        {
            SetSendNote("撤回失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 只删自己这一侧的一条（写）。服务端不删消息本体，只给这一侧打上可见性名单，下次读史它照样在，
    /// 所以界面的判据只有一条：摘掉这一行，且重开会话它不再回来（取数层按 s:invisible 筛掉了）。
    /// 点了就当场摘——这一发的往返和读史一样慢，等回执会把"删掉了"这件已经确定的事拖到一两分钟。
    /// 来源表 <c>_chatMessages</c> 留到回执确认才动：服务端回绝时整表重铺能把那一行原样放回来。
    /// </summary>
    public async Task DeleteRowAsync(ChatMessageRow row)
    {
        if (_chat is null || row.ServerId <= 0)
        {
            return;
        }

        DropChatRow(row.ServerId);
        try
        {
            (bool ok, string note) = await Douyin.Feed.ImDeleteAsync(_chat, row.ServerId, CancellationToken.None);
            if (!ok)
            {
                await RebuildChatRowsAsync();   // 服务端没落账：那一行得放回原位，不能让它悄悄消失
                SetSendNote("删除失败：" + note);
                return;
            }

            _chatMessages.RemoveAll(m => m.ServerId == row.ServerId);
            DropChatRow(row.ServerId);   // 等回执这几拍里可能又铺回来一次，再扫一遍
            SetSendNote("已删除");
        }
        catch (Exception ex)
        {
            await RebuildChatRowsAsync();
            SetSendNote("删除失败：" + ex.Message);
        }
    }

    /// <summary>摘掉某一 server id 的所有格子（倒着扫，虚拟化列表只少容器，不动整表、不甩滚动条）。</summary>
    private void DropChatRow(long serverId)
    {
        for (int i = ChatRows.Count - 1; i >= 0; i--)
        {
            if (ChatRows[i].ServerId == serverId)
            {
                ChatRows.RemoveAt(i);
            }
        }

        MergeChatTimes();
    }

    /// <summary>
    /// 右键菜单收藏/取消收藏；成功后就地翻文案，收藏 tab 里取消的当场移出。
    /// </summary>
    public async Task ToggleStickerFavoriteAsync(string id)
    {
        StickerItem? item = _stickerItems.FirstOrDefault(s => s.Id == id);
        if (item is null)
        {
            return;
        }

        bool collect = !item.IsFavorite;
        _stickerStatus = string.Empty;
        NotifyStickerState();
        try
        {
            (bool ok, string note) =
                await Douyin.Feed.ImStickerCollectAsync(item.Sticker, collect, CancellationToken.None);
            _stickerStatus = note;
            if (!ok)
            {
                return;
            }

            item.IsFavorite = collect;
            if (_stickerPane == StickerSource.Favorite && !collect)
            {
                _stickerItems.Remove(item);
                if (_stickerItems.Count == 0)
                {
                    _stickerStatus = "还没有收藏表情包。在热门或搜索结果上点右键可以收藏。";
                }
            }

            _ = ClearStickerStatusAsync(note);
        }
        catch (Exception ex)
        {
            _stickerStatus = "收藏失败：" + ex.Message;
        }
        finally
        {
            NotifyStickerState();
        }
    }

    /// <summary>
    /// 右键「自定义名称」：只改本机面板里看到的叫法，落 <see cref="ImStickerNameStore"/>；
    /// 发出去的消息正文照旧带服务端原名，不会把你私下的命名发给对方。<paramref name="name"/> 空白＝撤掉覆写。
    /// 记账把图本体一起带上（不只是名字），这样「按自己起的名字搜」搜到就能直接画、直接发。
    /// </summary>
    public void SetStickerName(ImSticker sticker, string name)
    {
        ImStickerNameStore.SetName(new ImStickerNameStore.Entry(
            sticker.Id,
            name,
            sticker.Uri,
            sticker.Url,
            sticker.Width,
            sticker.Height,
            sticker.Animated,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            sticker.AnimateUrl));

        foreach (StickerItem item in _stickerItems)
        {
            if (string.Equals(item.Id, sticker.Id, StringComparison.Ordinal))
            {
                item.RefreshName();
            }
        }
    }

    private async Task SearchFirstPageAsync()
    {
        int seq = ++_searchSeq;

        // 自己起的名字服务端根本不知道，所以本机那一叠先摆上，再问官方、按 id 去重（同一枚不会摆两遍）
        FillStickerItems(LocalNamedStickers(_searchKeyword), allFavorite: false);

        ImStickerPage page = await Task.Run(() => Douyin.Feed.ImSearchStickersAsync(
            _searchKeyword, 0, _chat?.Id ?? string.Empty, CancellationToken.None));
        if (seq != _searchSeq)
        {
            return;   // 已经又提交了一发，这一发过时
        }

        AppendStickerItems(page.Items, allFavorite: false);
        _searchCursor = page.NextCursor;
        _searchHasMore = page.HasMore;
        if (_stickerItems.Count == 0)
        {
            _stickerStatus = "未搜索到相关内容";
        }
    }

    private void FillStickerItems(IReadOnlyList<ImSticker> list, bool allFavorite)
    {
        AddStickerCatalog(list);
        var known = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<StickerItem>(list.Count);
        foreach (ImSticker sticker in list)
        {
            if (sticker.Id.Length > 0 && !known.Add(sticker.Id))
            {
                continue;
            }

            items.Add(new StickerItem(
                sticker,
                allFavorite || Douyin.Feed.IsImStickerFavorite(sticker.Id)));
        }

        _stickerItems.ReplaceAll(items);
    }

    /// <summary>
    /// 「最近」整组格子的缓存。账本内容没变就复用原来的 <see cref="StickerItem"/>，
    /// 图片对象和已下载资源都跟着留下来；仅把收藏态按当前号重新对一遍。
    /// </summary>
    private IReadOnlyList<StickerItem> RecentStickerView()
    {
        long revision = ImRecentStickerStore.Revision;
        if (_recentStickerRevision == revision)
        {
            RefreshStickerFavorites(_recentStickerView);
            return _recentStickerView;
        }

        IReadOnlyList<ImSticker> stickers = LocalRecentStickers();
        AddStickerCatalog(stickers);
        var items = new StickerItem[stickers.Count];
        for (int i = 0; i < stickers.Count; i++)
        {
            ImSticker sticker = stickers[i];
            items[i] = new StickerItem(sticker, Douyin.Feed.IsImStickerFavorite(sticker.Id));
        }

        _recentStickerView = items;
        _recentStickerRevision = revision;
        return items;
    }

    private static bool SameStickerView(
        IReadOnlyList<StickerItem> current, IReadOnlyList<StickerItem> cached)
    {
        if (current.Count != cached.Count)
        {
            return false;
        }

        for (int i = 0; i < cached.Count; i++)
        {
            if (!ReferenceEquals(current[i], cached[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static void RefreshStickerFavorites(IReadOnlyList<StickerItem> items)
    {
        foreach (StickerItem item in items)
        {
            item.IsFavorite = Douyin.Feed.IsImStickerFavorite(item.Id);
        }
    }

    private void AppendStickerItems(IReadOnlyList<ImSticker> list, bool allFavorite)
    {
        AddStickerCatalog(list);
        var known = _stickerItems.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        foreach (ImSticker sticker in list)
        {
            if (sticker.Id.Length > 0 && !known.Add(sticker.Id))
            {
                continue;
            }

            bool favorite = allFavorite || Douyin.Feed.IsImStickerFavorite(sticker.Id);
            _stickerItems.Add(new StickerItem(sticker, favorite));
        }
    }

    /// <summary>成功提示只闪一下，不长期压在表情格子上。</summary>
    private async Task ClearStickerStatusAsync(string expected)
    {
        await Task.Delay(2000);
        if (_stickerStatus == expected)
        {
            _stickerStatus = string.Empty;
            NotifyStickerState();
        }
    }

    private void NotifyStickerState()
    {
        Notify(nameof(StickerStatus));
        Notify(nameof(StickerStatusVisibility));
        Notify(nameof(StickerLoadingVisibility));
        Notify(nameof(StickerMoreVisibility));
    }

    /// <summary>
    /// 本地先显之后的后台补洞：拉服务端最新一页，用它校准本地快照的「最新区间」。
    ///
    /// 覆盖口径：这一页带回来的最老 <c>sort_us</c> 往上一律以服务端为准（撤回、只删自己那侧的
    /// invisible、离线期间的新消息一次性对齐），更老的本地消息保留——用户可能刚翻过历史。
    /// 这和原先首屏「整表替换」的结果一致，不会比走网络慢的那条路更不准。
    ///
    /// 铺行尽量不重铺：稳态下前后逐条相等，集合一个通知都不发；只有确实换了内容、补了群昵称/
    /// 表情表、或出现撤回才替换那几格（RebuildChatRowsAsync 永不发 Reset，视口不会被归零）。
    /// 失败就留着本地快照，2.5 秒轮询继续补，不弹错误盖住已经可见的气泡。
    /// </summary>
    private async Task RefreshChatFromNetworkAsync(
        ImConversation chat, int gen, int refreshGen, ChatSessionScope session)
    {
        if (_atHistoryAnchor)
        {
            // 锚点屏后面还缺一大段：补"最新一页"会在末尾凭空长出一截、把刚滚到的落点冲掉。
            return;
        }

        long startedAt = Environment.TickCount64;
        _chatRefreshing = true;
        try
        {
            long before = chat.LastSortUs > 0
                ? chat.LastSortUs + 10_000
                : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000 + 10_000;
            ImMessagePage page = await Task.Run(() => Douyin.Feed.ImMessagesAsync(chat, before, session.Token));
            if (WorkStale(gen, "聊天首屏补洞", startedAt)
                || refreshGen != _chatRefreshGen
                || !ChatSessionCurrent(session.Version, chat.Id))
            {
                return;
            }

            if (_chat is null || _chat.Id != chat.Id || _sending || page.Items.Count == 0)
            {
                return;   // 换了会话/正在发/空页：本地快照原样留着
            }

            int usersBefore = _chatUsers.Count;
            int emojiBefore = EmojiCatalog.Count;
            SeedChatContacts(page.Items);
            Task usersTask = LoadChatUsersAsync(page.Items);
            try
            {
                await EnsureEmojisAsync();   // 盘上那份通常是现成的，不联网
            }
            catch
            {
            }

            await usersTask;
            if (WorkStale(gen, "聊天首屏补洞（资料）", startedAt)
                || refreshGen != _chatRefreshGen
                || !ChatSessionCurrent(session.Version, chat.Id))
            {
                return;   // 等联系人资料这一会儿用户又切了会话
            }

            foreach (ImMessage message in page.Items)
            {
                Remember(message);
            }

            // 服务端首页只用来「对齐状态 + 补新消息」，不把它带的更早历史插进当前列表。
            //
            // 为什么不能整页替换：本地先显那 20 条是服务端 50 条的**后缀**，按整页替换会让
            // ChatRows 从 20 行变 50 行 → RebuildChatRowsAsync 走 Clear → 虚拟化面板 VerticalOffset
            // 归 0 → 视口弹到最顶上。这正是「先在最下面、又弹到最上面」且**只有有本地缓存的
            // 会话才弹**的原因。更早那 30 条已由 ShadowRecordPage 写进影子库并记了覆盖区间，
            // 用户往上翻时再取，不会丢。
            //
            // ① 本地已有的按 server_id 换成服务端版本：撤回换正文、删除改可见性都靠这一步；
            // ② 服务端页里比本地最新还新的（离线期间漏掉的）追加到末尾；
            // ③ 其余更早的不进当前列表。行数因此稳定 → 重铺走逐格 Replace，视口一动不动。
            var freshById = new Dictionary<long, ImMessage>();
            foreach (ImMessage m in page.Items)
            {
                if (m.ServerId > 0)
                {
                    freshById[m.ServerId] = m;
                }
            }

            long localMaxSortUs = 0;
            foreach (ImMessage m in _chatMessages)
            {
                if (m.SortUs > localMaxSortUs)
                {
                    localMaxSortUs = m.SortUs;
                }
            }

            var merged = new List<ImMessage>(_chatMessages.Count + page.Items.Count);
            var knownServers = new HashSet<long>();
            foreach (ImMessage m in _chatMessages)
            {
                ImMessage kept = m.ServerId > 0 && freshById.TryGetValue(m.ServerId, out ImMessage? fresh)
                    ? fresh
                    : m;
                merged.Add(kept);
                if (kept.ServerId > 0)
                {
                    knownServers.Add(kept.ServerId);
                }
            }

            var added = new List<ImMessage>();
            foreach (ImMessage m in page.Items)
            {
                if (m.SortUs > localMaxSortUs && m.ServerId > 0 && knownServers.Add(m.ServerId))
                {
                    merged.Add(m);
                    added.Add(m);
                }
            }

            merged.Sort(static (a, b) =>
            {
                long ta = ChatMessageRow.TimeOf(a);
                long tb = ChatMessageRow.TimeOf(b);
                int byTime = ta.CompareTo(tb);
                return byTime != 0 ? byTime : a.Seq.CompareTo(b.Seq);
            });

            int common = 0;
            int max = Math.Min(_chatMessages.Count, merged.Count);
            while (common < max && _chatMessages[common] == merged[common])
            {
                common++;
            }

            bool unchanged = common == _chatMessages.Count && common == merged.Count;
            bool appendOnly = !unchanged && common == _chatMessages.Count;
            // 行里的发送者名字与表情图是建行时固化的：补到群昵称/表情表就得重铺，哪怕消息一条没变。
            bool metadataChanged = usersBefore != _chatUsers.Count || emojiBefore != EmojiCatalog.Count;
            bool recallInPage = page.Items.Any(
                static m => m.Recalled || (m.MessageType == 40001 && m.RecallTargetServerId > 0));

            if (!unchanged)
            {
                _chatMessages.Clear();
                _chatMessages.AddRange(merged);
            }

            // 当前列表最老的一条才是往上翻的游标：服务端页里更早那批没进列表，
            // 沿用 page.MinSortUs 会把中间那一段永久跳过。
            long oldestInList = 0;
            foreach (ImMessage m in merged)
            {
                if (m.SortUs > 0 && (oldestInList == 0 || m.SortUs < oldestInList))
                {
                    oldestInList = m.SortUs;
                }
            }

            _olderCursor = oldestInList > 0 ? oldestInList : _olderCursor;
            _hasMore = page.HasMore && page.Items.Count > 0;
            _chatStatus = _chatMessages.Count == 0 ? "还没有消息" : string.Empty;

            await PrepareChatJsonAsync(_chatMessages);
            if (WorkStale(gen, "聊天首屏补洞（JSON）", startedAt)
                || refreshGen != _chatRefreshGen
                || !ChatSessionCurrent(session.Version, chat.Id))
            {
                return;
            }

            foreach (ImMessage m in added)
            {
                ShareAutoSaveService.OnMessage(m);   // 断线补洞新增的那几条也别漏；去重账挡重复
            }

            string how;
            if (unchanged && !metadataChanged)
            {
                // 稳态：本地快照与服务端一致，一行都不碰，滚动位置原样保留
                how = "无变化";
            }
            else if (appendOnly && !metadataChanged && !recallInPage)
            {
                for (int i = common; i < merged.Count; i++)
                {
                    AppendChatRow(merged[i]);
                }

                how = $"增量追加 {merged.Count - common} 条";
            }
            else
            {
                await RebuildChatRowsAsync();   // 后台 Diff 只做最小增删改，永不发 Reset
                how = "行对象重做";
            }

            App.Log($"MSG 首屏补洞完成 · {Environment.TickCount64 - startedAt}ms · {how}");
            _ = MarkChatReadAsync();
        }
        catch (OperationCanceledException)
        {
            // 切会话/关聊天窗主动作废：不是失败。
        }
        catch (Exception ex)
        {
            App.Log("MSG 本地首屏补洞失败 · " + ex.Message);
        }
        finally
        {
            // 旧会话那发回来时别把新会话的闸门清掉，也别替新会话抬通知。
            if (refreshGen == _chatRefreshGen && ChatSessionCurrent(session.Version, chat.Id))
            {
                _chatRefreshing = false;
                NotifyChatState();
            }
        }
    }

    private async Task LoadChatPageAsync(bool first)
    {
        if (_chat is null || _chatSession is not { } session)
        {
            return;
        }

        ImConversation chat = _chat;
        int gen = _paneGen;
        long startedAt = Environment.TickCount64;
        _chatLoading = true;
        if (first)
        {
            _chatStatus = string.Empty;
        }

        NotifyChatState();
        try
        {
            long before = first
                ? chat.LastSortUs > 0
                    ? chat.LastSortUs + 10_000
                    : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000
                : _olderCursor;
            ImMessagePage page = await Task.Run(() => Douyin.Feed.ImMessagesAsync(chat, before, session.Token));
            if (WorkStale(gen, first ? "聊天记录首屏" : "翻更早", startedAt)
                || !ChatSessionCurrent(session.Version, chat.Id))
            {
                return;
            }

            foreach (ImMessage message in page.Items)
            {
                Remember(message);
            }

            if (first)
            {
                _chatMessages.Clear();
                _chatJsonCache.Clear();
                _chatMessages.AddRange(page.Items);
                _chatRenderStart = Math.Max(0, page.Items.Count - ChatInitialRowCount);
                _chatRenderFromOlderPage = false;
            }
            else
            {
                (List<ImMessage> merged, int added) = ChatTimeline.MergeOlder(_chatMessages, page.Items);
                if (added > 0)
                {
                    _chatMessages.Clear();
                    _chatMessages.AddRange(merged);
                }

                _chatRenderStart = 0;   // 翻更早：整段铺开
                _chatRenderFromOlderPage = false;
            }

            int usersBefore = _chatUsers.Count;
            int emojiBefore = EmojiCatalog.Count;
            SeedChatContacts(page.Items);
            Task usersTask = LoadChatUsersAsync(page.Items);
            Task<IReadOnlyList<EmojiItem>> emojiTask = EnsureEmojisAsync();
            _olderCursor = page.MinSortUs > 0 ? page.MinSortUs : _olderCursor;
            _hasMore = page.HasMore && page.Items.Count > 0;

            // 先用现有资料建行，气泡立刻上屏，不再把群昵称 / 表情表那两发网络 await 在首屏之前。
            // 资料本来就在手（盘上表情表、单聊不补人）时这一发就是最终版，与旧路径逐字等价；
            // 只有资料真要联网，才排一发后台补齐（回来逐格替换行对象，不整表 Clear、不弹顶）。
            // 表拿不到就照常显示字面码，与旧实现「catch 后照常出字」同一口径。
            _atHistoryAnchor = false;   // 这一屏接的是最新一页：轮询/补洞可以照常往上接
            await PrepareChatJsonAsync(_chatMessages);
            if (WorkStale(gen, "聊天JSON预解析", startedAt)
                || !ChatSessionCurrent(session.Version, chat.Id))
            {
                return;
            }

            await RebuildChatRowsAsync();
            _chatStatus = _chatMessages.Count == 0 ? "还没有消息，发一条打个招呼吧" : string.Empty;
            _ = MarkChatReadAsync();
            if (!usersTask.IsCompletedSuccessfully || !emojiTask.IsCompletedSuccessfully)
            {
                _ = CompleteChatMetadataAsync(gen, startedAt, usersTask, emojiTask, usersBefore, emojiBefore);
            }
        }
        catch (OperationCanceledException)
        {
            // 切会话/关聊天窗主动作废。
        }
        catch (Exception ex)
        {
            _chatStatus = "聊天记录读取失败：" + ex.Message;
        }
        finally
        {
            if (ChatSessionCurrent(session.Version, chat.Id))
            {
                _chatLoading = false;
                NotifyChatState();
            }
        }
    }

    /// <summary>
    /// 首屏资料（群昵称 / 表情表）在气泡上屏之后才补齐：回来只就地替换行对象，
    /// 不整表 Clear（见 <see cref="RebuildChatRowsAsync"/> 的同形逐格 Replace），视口不会归 0 弹到顶。
    /// </summary>
    private async Task CompleteChatMetadataAsync(
        int gen, long startedAt, Task usersTask, Task<IReadOnlyList<EmojiItem>> emojiTask,
        int usersBefore, int emojiBefore)
    {
        string chatId = _chat?.Id ?? string.Empty;
        int sessionVersion = ChatSessionVersion;
        try
        {
            await Task.WhenAll(usersTask, emojiTask);
        }
        catch
        {
            return;   // 资料没拿到：气泡照旧（表情显示字面码），下一轮补洞再补
        }

        if (WorkStale(gen, "聊天首屏补资料", startedAt)
            || !ChatSessionCurrent(sessionVersion, chatId))
        {
            return;
        }

        if (_chatUsers.Count == usersBefore && EmojiCatalog.Count == emojiBefore)
        {
            return;   // 资料没变：一行都不碰
        }

        if (EmojiCatalog.Count != emojiBefore)
        {
            await RebuildChatRowsAsync();
        }
        else
        {
            ApplyChatMetadataInPlace();
        }

        NotifyChatState();
    }

    /// <summary>
    /// 面板开着时的聊天轮询（界面每 2.5 秒叫一次）：拉最新一页，把没见过的消息按 KeyOf 去重追加。
    /// 只往末尾加行、不整表重铺——用户可能正翻着历史，重建会把滚动位置和图片都重来一遍。
    /// 返回是否真有新消息，界面据此决定还要不要继续贴底。
    /// </summary>
    public async Task<bool> PollChatAsync()
    {
        if (_chat is null
            || _chatSession is not { } session
            || _chatLoading || _loadingOlder || _chatRefreshing || _sending || _pollingChat
            || _atHistoryAnchor)
        {
            // 锚点屏（搜索命中那一屏）与最新之间缺一大段：这一发拉的是最新一页，
            // 接上来会让列表凭空长一截、视口跟着抖，还把落点冲掉——干脆不拉。
            return false;
        }

        ImConversation chat = _chat;
        int gen = _paneGen;
        long startedAt = Environment.TickCount64;
        _pollingChat = true;
        try
        {
            // 游标取"现在 +10ms"（微秒）：拿到的就是最新一页，跟首次打开同一口径
            ImMessagePage page = await Task.Run(() => Douyin.Feed.ImMessagesAsync(
                chat, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000 + 10_000, session.Token));
            if (WorkStale(gen, "聊天轮询", startedAt)
                || !ChatSessionCurrent(session.Version, chat.Id))
            {
                return false;
            }

            foreach (ImMessage message in page.Items)
            {
                Remember(message);
            }

            if (_chat is null || _chat.Id != chat.Id || _chatLoading || _sending)
            {
                return false;   // 这一发在飞的时候换了会话或在发消息：作废
            }

            ImMessage[] before = [.. _chatMessages];
            (List<ImMessage> merged, int addedCount, bool changed) = ChatTimeline.MergeLatest(before, page.Items);
            if (!changed || addedCount == 0)
            {
                return false;
            }

            ScheduleStreakRefresh();   // 长连接断着时新消息从这里进来：同样重认一次火花

            _chatMessages.Clear();
            _chatMessages.AddRange(merged);
            _ = MarkChatReadAsync();   // 开着聊天窗读到了新消息：顺手报已读（里面自带 3 秒节流）

            await PrepareChatJsonAsync(_chatMessages);
            if (!ChatSessionCurrent(session.Version, chat.Id))
            {
                return false;
            }

            await LoadChatUsersAsync(page.Items);

            // 撤回：提示要上屏、原件要下屏，增量拼不出来，整表重铺一次
            if (page.Items.Any(static m => m.Recalled || (m.MessageType == 40001 && m.RecallTargetServerId > 0)))
            {
                await RebuildChatRowsAsync();
                return true;
            }

            int common = 0;
            int max = Math.Min(before.Length, merged.Count);
            while (common < max && ReferenceEquals(before[common], merged[common]))
            {
                common++;
            }

            if (common != before.Length || merged.Count <= before.Length)
            {
                // 顺序不是"整段接在末尾"（时钟偏差之类）：退回整表重建，别硬插
                await RebuildChatRowsAsync();
                return true;
            }

            bool group = _chat.Type == 2;
            long previous = common > 0 ? ChatMessageRow.TimeOf(_chatMessages[common - 1]) : 0;
            string previousSender = common > 0 ? _chatMessages[common - 1].SenderUid : string.Empty;
            for (int i = common; i < _chatMessages.Count; i++)
            {
                ImMessage message = _chatMessages[i];
                ChatRows.Add(CreateRow(message, group, previous, previousSender));
                previous = ChatMessageRow.TimeOf(message);
                previousSender = message.SenderUid;
            }

            MergeChatTimes();   // 这一批新消息直接 Add，没走 AppendChatRow，自己补一次合并
            KickShareCardLookups();

            // 空会话第一次来消息：把"还没有消息"那层空态收掉
            if (_chatStatus.Length > 0)
            {
                _chatStatus = string.Empty;
                NotifyChatState();
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            return false;   // 轮询失败不打扰用户，下一拍再来
        }
        finally
        {
            _pollingChat = false;
        }
    }

    /// <summary>
    /// 会话列表轮询（只在列表页叫）：force 拉一版新的，和现在这版逐项比，真变了才重铺——
    /// 不点加载灯、不清空，避免列表每几秒闪一下。
    /// </summary>
    public async Task PollConversationsAsync()
    {
        if (_pollingList || _isLoading || !Douyin.Feed.IsLoggedIn)
        {
            return;
        }

        int gen = _paneGen;
        long startedAt = Environment.TickCount64;
        _pollingList = true;
        try
        {
            IReadOnlyList<ImConversation> list =
                await Task.Run(() => Douyin.Feed.ImConversationsAsync(force: true, CancellationToken.None));
            if (WorkStale(gen, "会话列表轮询", startedAt))
            {
                return;
            }

            if (SameConversations(list))
            {
                _streakDate = DateOnly.FromDateTime(DateTime.Now);   // 这一版是刚拉回来的，日期照记
                return;
            }

            if (OnlyStreaksChanged(list))
            {
                ApplyStreaks(list);   // 只差火花：就地换徽记，别重铺整张列表
                return;
            }

            ApplyConversations(list);
            NotifyState();
        }
        catch
        {
            // 轮询失败不打扰用户
        }
        finally
        {
            _pollingList = false;
        }
    }

    /// <summary>
    /// 把一版会话列表铺回列表页，顺手把正开着的聊天页头火花对齐这一版（按会话 id 找，
    /// 换过会话也不会把别人的火花挂上来）。只动火花那一格：正文先写在 <see cref="TouchPreview"/>，
    /// 别让服务端晚到的那一版把刚发出去的摘要倒回去。
    /// </summary>
    private void ApplyConversations(IReadOnlyList<ImConversation> list)
    {
        _streakDate = DateOnly.FromDateTime(DateTime.Now);

        // 冷启动先铺盘上快照，网络 init 紧随其后。init 对私聊只给 sec_uid，
        // 标题/头像还没补；直接整版覆盖会把快照里已经认出来的真名真图打回「抖」。
        // 先按现有行把这一版缺的身份字段补回去，再走原来的按 id 对齐。
        var cachedById = new Dictionary<string, ImConversation>(Rows.Count, StringComparer.Ordinal);
        foreach (MessageRow row in Rows)
        {
            cachedById[row.Conversation.Id] = row.Conversation;
        }

        ImConversation[] merged = new ImConversation[list.Count];
        for (int i = 0; i < list.Count; i++)
        {
            merged[i] = cachedById.TryGetValue(list[i].Id, out ImConversation? cached)
                ? PreserveKnownIdentity(cached, list[i])
                : list[i];
        }

        // 按 id 对齐，不整表重铺：会话可能上千条，Clear + 逐行 Add 是 O(n) 次 CollectionChanged，
        // 每收一次 ListView 都要重算面板、滚动位置还归零。这里只对「消失 / 新增 / 挪位」动手，
        // 留下的行交给 MessageRow.Apply 就地吸收（只抬真变了的那几格）——稳态一行通知都不发。
        var incoming = new Dictionary<string, ImConversation>(merged.Length, StringComparer.Ordinal);
        foreach (ImConversation conversation in merged)
        {
            incoming[conversation.Id] = conversation;
        }

        // 1) 消失的会话：从后往前走，免得每次删除都搬一遍后面的元素。
        for (int i = Rows.Count - 1; i >= 0; i--)
        {
            if (!incoming.ContainsKey(Rows[i].Conversation.Id))
            {
                Rows.RemoveAt(i);
            }
        }

        // 2) 留下的：就地吸收新版（id 一定在 incoming 里；这里不增删，可以安全 foreach）。
        foreach (MessageRow row in Rows)
        {
            row.Apply(incoming[row.Conversation.Id]);
        }

        // 3) 顺序对齐。乱到一定程度的（比如整版倒过来）逐个 Move 不划算，回退成整表重建。
        if (!AlignRows(merged))
        {
            Rows.Clear();
            foreach (ImConversation conversation in merged)
            {
                Rows.Add(new MessageRow(conversation));
            }
        }

        _status = Rows.Count == 0 ? "还没有消息" : string.Empty;
        RefreshTotalUnread();
        // 行数变了，底部那枚圈的出现条件（要求至少一行）也跟着变。
        Notify(nameof(RemoteLoadingVisibility));

        if (_chat is { } chat)
        {
            ImConversation? fresh = merged.FirstOrDefault(
                c => string.Equals(c.Id, chat.Id, StringComparison.Ordinal));
            if (fresh is not null)
            {
                bool groupLimitChanged = fresh.MemberLimit > 0 && fresh.MemberLimit != chat.MemberLimit;
                if (groupLimitChanged || !Equals(fresh.Streak, chat.Streak))
                {
                    _chat = chat with
                    {
                        MemberLimit = fresh.MemberLimit > 0 ? fresh.MemberLimit : chat.MemberLimit,
                        Streak = fresh.Streak,
                    };
                    _chatStreak = fresh.Streak is { } streak ? new StreakBadge(streak, chat.Id) : null;
                    Notify(nameof(ChatStreak));
                    Notify(nameof(ChatStreakVisibility));
                    Notify(nameof(ChatTitleMaxWidth));
                    if (groupLimitChanged)
                    {
                        NotifyGroupMemberState();
                    }
                }
            }
        }
    }

    /// <summary>
    /// 网络这一版还没带上私聊身份时，保留快照/界面里已经认出来的名字、原名与头像。
    /// 只在 type=1 且标题是占位时动手；群聊标题/头像本来就在 init 包里，不碰。
    /// 真资料到货后（标题不再是占位）这一层自动放行，差异照常更新。
    /// </summary>
    private static ImConversation PreserveKnownIdentity(ImConversation cached, ImConversation fresh)
    {
        if (fresh.Type == 2)
        {
            return fresh.MemberLimit == 0 && cached.MemberLimit > 0
                ? fresh with { MemberLimit = cached.MemberLimit }
                : fresh;
        }

        if (fresh.Type != 1)
        {
            return fresh;
        }

        bool fallbackTitle = fresh.Title.Length == 0 || fresh.Title == "抖音用户";
        bool cachedTitleUsable = cached.Title.Length > 0 && cached.Title != "抖音用户";
        string title = fallbackTitle && cachedTitleUsable ? cached.Title : fresh.Title;
        string nickname = fallbackTitle && cachedTitleUsable && fresh.Nickname.Length == 0
            ? cached.Nickname
            : fresh.Nickname;
        string avatar = fresh.AvatarUrl.Length == 0 && cached.AvatarUrl.Length > 0
            ? cached.AvatarUrl
            : fresh.AvatarUrl;

        return title == fresh.Title && nickname == fresh.Nickname && avatar == fresh.AvatarUrl
            ? fresh
            : fresh with { Title = title, Nickname = nickname, AvatarUrl = avatar };
    }

    /// <summary>
    /// 把 <see cref="Rows"/> 的顺序对齐到 <paramref name="list"/>：缺的插进来、位置不对的挪一下。
    /// 返回 false 表示这一版乱到不值得逐个挪，调用方回退成整表重建（这比挪几百次便宜）。
    /// 游标只往前推，所以"顺序基本没变"（最常见的情形：只有几条新消息把会话顶到前面）
    /// 就是 O(n) 次比较、几次 Move。
    /// </summary>
    private bool AlignRows(IReadOnlyList<ImConversation> list)
    {
        int budget = Math.Max(32, list.Count / 4);
        int moves = 0;
        for (int i = 0; i < list.Count; i++)
        {
            string id = list[i].Id;
            if (i < Rows.Count && string.Equals(Rows[i].Conversation.Id, id, StringComparison.Ordinal))
            {
                continue;
            }

            int at = -1;
            for (int j = i + 1; j < Rows.Count; j++)
            {
                if (string.Equals(Rows[j].Conversation.Id, id, StringComparison.Ordinal))
                {
                    at = j;
                    break;
                }
            }

            if (at < 0)
            {
                Rows.Insert(i, new MessageRow(list[i]));
                continue;
            }

            MoveRow(at, i);
            if (++moves > budget)
            {
                return false;
            }
        }

        // 上一步已经删过不在新版里的，这里只是兜底（长度对不上时别让尾部留残行）。
        while (Rows.Count > list.Count)
        {
            Rows.RemoveAt(Rows.Count - 1);
        }

        return true;
    }

    /// <summary>
    /// 程序化重排一行。ListView 的 ReorderThemeTransition 只认拖拽重排，集合 Move 在
    /// ItemsStackPanel 上不会出动画（探针实测）。用户正看着列表时改成「删了再插」，
    /// 让 XAML 里那套 AddDeleteThemeTransition 把其余行的让位/补位做成官方预设动画；
    /// 列表不可见（聊天窗里、搜索结果盖住列表、或面板收起）时仍走 Move，不白花两发集合通知。
    /// </summary>
    private void MoveRow(int from, int to)
    {
        if (_panelOpen && !_chatOpen && !_searchActive)
        {
            MessageRow row = Rows[from];
            Rows.RemoveAt(from);
            Rows.Insert(to, row);
            return;
        }

        Rows.Move(from, to);
    }

    /// <summary>
    /// 只把一版会话列表里的火花贴回现有行与页头：行容器的位置、滚动位置、正文都不动，
    /// 徽记换新后由控件自己做渐隐渐显。新冒出来的会话不在这里补，交给下一版整表刷新。
    /// </summary>
    private void ApplyStreaks(IReadOnlyList<ImConversation> list)
    {
        _streakDate = DateOnly.FromDateTime(DateTime.Now);
        var fresh = new Dictionary<string, ImConversation>(StringComparer.Ordinal);
        foreach (ImConversation conversation in list)
        {
            fresh[conversation.Id] = conversation;
        }

        foreach (MessageRow row in Rows)
        {
            if (fresh.TryGetValue(row.Conversation.Id, out ImConversation? updated))
            {
                row.ApplyStreak(updated);
            }
        }

        if (_chat is { } chat && fresh.TryGetValue(chat.Id, out ImConversation? freshChat)
            && !Equals(freshChat.Streak, chat.Streak))
        {
            _chat = chat with { Streak = freshChat.Streak };
            _chatStreak = freshChat.Streak is { } streak ? new StreakBadge(streak, chat.Id) : null;
            Notify(nameof(ChatStreak));
            Notify(nameof(ChatStreakVisibility));
            Notify(nameof(ChatTitleMaxWidth));
        }
    }

    /// <summary>
    /// 这一版和现有列表只差火花（顺序、摘要、时间、未读都没变）：交给 <see cref="ApplyStreaks"/> 就地换徽记，
    /// 不重铺整张列表。文字/未读有任何变化仍走整表刷新。
    /// </summary>
    private bool OnlyStreaksChanged(IReadOnlyList<ImConversation> list)
    {
        if (list.Count != Rows.Count)
        {
            return false;
        }

        bool any = false;
        for (int i = 0; i < list.Count; i++)
        {
            ImConversation fresh = list[i];
            ImConversation current = Rows[i].Conversation;
            if (fresh.Id != current.Id || fresh.Title != current.Title || fresh.Preview != current.Preview ||
                fresh.LastTimeMs != current.LastTimeMs || fresh.Unread != current.Unread)
            {
                return false;
            }

            if (!Equals(fresh.Streak, current.Streak))
            {
                any = true;
            }
        }

        return any;
    }

    /// <summary>
    /// 重认一遍火花（只换列表与页头那枚徽记，不碰聊天记录、不重铺列表）。两个入口：跨过本地零点由面板的
    /// live 表每拍问一次（同一天直接返回），以及发/收消息后由 <see cref="ScheduleStreakRefresh"/> 排的那一发。
    /// </summary>
    public async Task RefreshStreaksAsync(bool force)
    {
        if (!Douyin.Feed.IsLoggedIn || _refreshingStreaks)
        {
            return;
        }

        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        if (!force && today == _streakDate)
        {
            return;
        }

        int gen = _paneGen;
        long startedAt = Environment.TickCount64;
        _refreshingStreaks = true;
        try
        {
            IReadOnlyList<ImConversation> list =
                await Task.Run(() => Douyin.Feed.ImConversationsAsync(force: true, CancellationToken.None));
            if (WorkStale(gen, "火花刷新", startedAt))
            {
                return;
            }

            ApplyStreaks(list);
            _streakRefreshedAt = Environment.TickCount64;
        }
        catch (Exception ex)
        {
            App.Log("MSG 火花刷新失败 · " + ex.Message);
        }
        finally
        {
            _refreshingStreaks = false;
        }
    }

    /// <summary>
    /// 发出去或收到一条消息：排一发火花重认（点没点亮、天数、等级都可能变）。
    /// 连拍（自己发 + 推送回显 + 对方连着发）合并成"最后一条之后 1.2 秒"的一发；
    /// 两发之间至少隔 <see cref="StreakRefreshMinGapMs"/>——一次重认是整包 ~1MB 的会话同步，逐条问会打爆限速。
    /// </summary>
    private void ScheduleStreakRefresh()
    {
        if (!_panelOpen || !Douyin.Feed.IsLoggedIn)
        {
            return;
        }

        _streakRefreshVersion++;
        if (_streakRefreshQueued)
        {
            return;
        }

        _streakRefreshQueued = true;
        _ = RunStreakRefreshLoopAsync();
    }

    private async Task RunStreakRefreshLoopAsync()
    {
        try
        {
            while (true)
            {
                int seen = _streakRefreshVersion;
                await Task.Delay(StreakRefreshDelayMs);   // 给服务端一点把状态改过来的时间
                if (seen != _streakRefreshVersion)
                {
                    continue;   // 等的时候又来了消息：重新按最后一条计时
                }

                long sinceLast = Environment.TickCount64 - _streakRefreshedAt;
                if (sinceLast < StreakRefreshMinGapMs)
                {
                    await Task.Delay((int)(StreakRefreshMinGapMs - sinceLast));
                }

                if (seen != _streakRefreshVersion)
                {
                    continue;   // 冷却期间又来了消息：重新计时
                }

                while (_refreshingStreaks)
                {
                    await Task.Delay(200);   // 上一发还在飞：等它落地，别把这一发丢了
                }

                if (seen != _streakRefreshVersion)
                {
                    continue;
                }

                if (!_panelOpen)
                {
                    return;   // 等的时候面板收起了：火花没人看，重开那几拍会补
                }

                await RefreshStreaksAsync(force: true);
                if (seen == _streakRefreshVersion)
                {
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("MSG 火花刷新失败 · " + ex.Message);
        }
        finally
        {
            _streakRefreshQueued = false;
        }
    }

    private const int StreakRefreshDelayMs = 1200;

    /// <summary>连拍时两发重认的最小间隔（一次 ~1MB 的会话同步）。</summary>
    private const int StreakRefreshMinGapMs = 8000;

    /// <summary>面板开/收（见面板的 OpenAsync/Suspend）：收起后推送还会来，但火花没人看，不排重认。</summary>
    public void SetPanelOpen(bool open) => _panelOpen = open;

    /// <summary>开推送长连接（面板打开、已登录时叫一次）。连不上不影响列表/聊天。**UI 线程调用**。</summary>
    public async Task StartPushAsync()
    {
        if (!Douyin.Feed.IsLoggedIn)
        {
            return;
        }

        try
        {
            // StartImPushAsync 首发要 EnsureMyIdentityAsync（user/profile/self）并解回包；取数层
            // 没有 ConfigureAwait(false)，直接 await 会把这一发网络与解析续在 UI 线程上。推送
            // 本来就只是加速档，整段挪线程池对语义没有影响（事件回调本来就在后台线程抬）。
            await Task.Run(() => Douyin.Feed.StartImPushAsync(CancellationToken.None));
        }
        catch
        {
            // 推送只是加速档：连不上就让轮询继续兜底
        }
    }

    /// <summary>收推送长连接：只在换号/退出时叫（见面板的 Reset）。面板收起不叫——那一下的收尾会把
    /// UI 线程占住几百毫秒，而且连接一断，2.5 秒兜底表反而每拍真拉网络。顺手把本机账本还没落盘的写掉。</summary>
    public void StopPush()
    {
        Douyin.Feed.StopImPush();
        FlushLocalArchives();
    }

    /// <summary>本机账本落盘：撤回原文留档 + 表情「最近」+ 表情自定义名（后台线程上等那一趟写完，面板收起这一帧不等它）。</summary>
    public void FlushLocalArchives()
    {
        ImRecallStore.Flush();
        ImRecentStickerStore.Flush();
        ImStickerNameStore.Flush();
    }

    /// <summary>长连接在不在线（界面据此把轮询降速）。</summary>
    public bool PushConnected => Douyin.Feed.ImPushConnected;

    /// <summary>聊天窗现在开的是不是这个会话。</summary>
    public bool IsChatOpen(string conversationId) =>
        _chat is not null && string.Equals(_chat.Id, conversationId, StringComparison.Ordinal);

    /// <summary>
    /// 聊天窗此刻停在"搜索命中的历史那一屏"（与最新之间缺一段）。界面据此不自动贴底：
    /// 那一屏的落点是用户点出来的，不能被一条推送或一拍轮询拽回底部。
    /// </summary>
    public bool ChatAtHistoryAnchor => _chatOpen && _atHistoryAnchor;

    /// <summary>
    /// 推送来的一条新消息。**必须在 UI 线程上调**（面板那头用 DispatcherQueue 切回来）。
    /// 两条路：正开着的聊天窗往末尾补行；会话列表把摘要/时间改掉并提到最前。
    /// </summary>
    public void OnPushedMessage(ImMessage message)
    {
        ShareAutoSaveService.OnMessage(message);   // 新消息到达即考虑自动保存（开关/范围/类型在 service 里判）
        Remember(message);
        UpdateRowFromPush(message);
        ScheduleStreakRefresh();   // 收/发一条都可能让火花换档：统一排一发重认（连拍会合并）

        if (_chat is null || !string.Equals(_chat.Id, message.ConversationId, StringComparison.Ordinal))
        {
            return;
        }

        // 自己刚发的那条被回推：占位那一格先摘掉，正式的那条下面按推送补进末尾
        if (message.IsMine && _pendingMessage is not null)
        {
            _chatMessages.Remove(_pendingMessage);
            _pendingMessage = null;
            DropPendingChatRow();
        }

        string key = KeyOf(message);
        if (_chatMessages.Any(m => KeyOf(m) == key))
        {
            return;
        }

        // 正看着这条会话：来一条就是读到了，报已读（自带 3 秒节流，别一发一条打服务端）
        _ = MarkChatReadAsync();

        if (IsRecallNotice(message))
        {
            // 撤回提示：末尾补那一格，再把被撤回的原件那一格摘掉（整表 Clear 会把视口甩回顶部，同"发消息弹顶部"一个病根）
            bool noticeAppended = AppendPushedChatRow(message);
            int original = IndexOfRow(row => row.ServerId == message.RecallTargetServerId);
            if (!noticeAppended || original < 0)
            {
                QueueChatRowsRebuild();   // 提示插进了中间、或原件那一格压根不在屏幕上：后台重铺
            }
            else
            {
                ChatRows.RemoveAt(original);
                MergeChatTimes();
            }
            if (!message.IsMine && message.SenderSecUid.Length > 0
                && !_chatUsers.ContainsKey(message.SenderSecUid) && _chat.Type == 2)
            {
                // 群聊里撤回人还没资料：补一次，回来把「名称 已撤销」的名字填上
                _ = LoadPushedSenderAsync(_chat.Id);
            }

            return;
        }

        if (IsHiddenRow(message, RecalledServerIds()))
        {
            return;   // 被撤回原件的更新：本机留着撤回前的原文，别把它换成 "Recall Content Hided"
        }

        if (!AppendPushedChatRow(message))
        {
            QueueChatRowsRebuild();
        }

        if (_chatStatus.Length > 0)
        {
            _chatStatus = string.Empty;
            NotifyChatState();
        }

        bool needName = !message.IsMine && message.SenderSecUid.Length > 0
            && !_chatUsers.ContainsKey(message.SenderSecUid);
        if (needName && _chat.Type == 2)
        {
            _ = LoadPushedSenderAsync(_chat.Id);
        }
    }

    /// <summary>推送把会话列表那一行改掉：摘要、时间、未读，并按时间提到最前（迟到的旧消息只改不挪）。</summary>
    private void UpdateRowFromPush(ImMessage message)
    {
        if (message.Recalled && !IsRecallNotice(message))
        {
            return;   // 被撤回原件的内容已换成隐藏标记，别把它写进列表摘要
        }

        for (int i = 0; i < Rows.Count; i++)
        {
            ImConversation current = Rows[i].Conversation;
            if (!string.Equals(current.Id, message.ConversationId, StringComparison.Ordinal))
            {
                continue;
            }

            if (message.TimeMs > 0 && message.TimeMs < current.LastTimeMs)
            {
                return;   // 迟到的旧消息：别把列表翻上来
            }

            bool openHere = _chat is not null
                && string.Equals(_chat.Id, current.Id, StringComparison.Ordinal);
            ImConversation updated = current with
            {
                Preview = IsRecallNotice(message) ? "已撤销一条消息" : Douyin.Feed.ImPreview(message),
                LastTimeMs = message.TimeMs > 0 ? message.TimeMs : current.LastTimeMs,
                LastSortUs = message.SortUs > 0 ? message.SortUs : current.LastSortUs,
                Unread = message.IsMine || openHere ? 0 : current.Unread + 1,
            };
            if (openHere)
            {
                _chat = updated;
            }

            int target = 0;
            while (target < Rows.Count && Rows[target].Conversation.IsPinned && target != i)
            {
                target++;
            }

            if (i == target)
            {
                Rows[i].Apply(updated);
                RefreshTotalUnread();
                return;
            }

            // 先挪再就地吸收：Move 保留容器（行对象不换），比 Remove + Insert 少一次重建。
            MessageRow bumped = Rows[i];
            Rows.Move(i, target);
            bumped.Apply(updated);
            RefreshTotalUnread();
            return;
        }

        // 列表里还没有这个会话（新群/陌生消息）：拉一版新的会话列表
        _ = PollConversationsAsync();
    }

    /// <summary>把推送消息按时间插进 _chatMessages；只有插在末尾时才增量补一行，否则交给整表重建。</summary>
    private bool AppendPushedChatRow(ImMessage message)
    {
        if (_chat is null)
        {
            return true;
        }

        int index = _chatMessages.Count;
        while (index > 0 && CompareMessages(_chatMessages[index - 1], message) > 0)
        {
            index--;
        }

        _chatMessages.Insert(index, message);
        if (index != _chatMessages.Count - 1)
        {
            return false;
        }

        bool group = _chat.Type == 2;
        long previous = index > 0 ? ChatMessageRow.TimeOf(_chatMessages[index - 1]) : 0;
        string previousSender = index > 0 ? _chatMessages[index - 1].SenderUid : string.Empty;
        ChatRows.Add(CreateRow(message, group, previous, previousSender));
        MergeChatTimes();
        KickShareCardLookups();
        return true;
    }

    private static int CompareMessages(ImMessage a, ImMessage b)
    {
        int byTime = ChatMessageRow.TimeOf(a).CompareTo(ChatMessageRow.TimeOf(b));
        return byTime != 0 ? byTime : a.Seq.CompareTo(b.Seq);
    }

    /// <summary>推送里冒出没见过的群成员：补一次资料，回来把行上的名字填上。</summary>
    private async Task LoadPushedSenderAsync(string chatId)
    {
        try
        {
            await LoadChatUsersAsync(_chatMessages);
        }
        catch
        {
            return;
        }

        if (_chat is not null && string.Equals(_chat.Id, chatId, StringComparison.Ordinal))
        {
            ApplyChatMetadataInPlace();
        }
    }

    private bool SameConversations(IReadOnlyList<ImConversation> list)
    {
        if (list.Count != Rows.Count)
        {
            return false;
        }

        for (int i = 0; i < list.Count; i++)
        {
            ImConversation fresh = list[i];
            ImConversation current = Rows[i].Conversation;
            if (fresh.Id != current.Id || fresh.Title != current.Title || fresh.Preview != current.Preview ||
                fresh.LastTimeMs != current.LastTimeMs || fresh.Unread != current.Unread ||
                !Equals(fresh.Streak, current.Streak))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 群聊里每条消息只带发送者 uid/sec_uid，昵称和头像要另取。一页里出现的发送者去重后
    /// 走一次 im/user/info（30 个一批），失败就回落群头像，不阻塞消息上屏。
    /// </summary>
    private async Task LoadChatUsersAsync(IReadOnlyList<ImMessage> messages)
    {
        if (_chat is not { Type: 2 } chat || _chatSession is not { } session)
        {
            return;
        }

        var wanted = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (ImMessage message in messages)
        {
            if (message.IsMine || message.MessageType is 1 or 1001)
            {
                continue;
            }

            string sec = message.SenderSecUid;
            if (sec.Length == 0 || _chatUsers.ContainsKey(sec) || !seen.Add(sec))
            {
                continue;
            }

            wanted.Add(sec);
        }

        if (wanted.Count == 0)
        {
            return;
        }

        IReadOnlyDictionary<string, ImContact> map;
        try
        {
            map = await _chatContacts.EnsureAsync(wanted, Douyin.Feed, session.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            return;
        }

        if (!ChatSessionCurrent(session.Version, chat.Id))
        {
            return;
        }

        bool changed = false;
        foreach ((string sec, ImContact user) in map)
        {
            changed |= !_chatUsers.TryGetValue(sec, out ImContact? current) || current != user;
            _chatUsers[sec] = user;
        }

        if (changed)
        {
            ApplyChatMetadataInPlace();
        }
    }

    /// <summary>建首屏前只吃本进程/目录缓存，不联网；缺的联系人在上屏后补。</summary>
    private void SeedChatContacts(IReadOnlyList<ImMessage> messages)
    {
        if (_chat is not { Type: 2 })
        {
            return;
        }

        var wanted = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (ImMessage message in messages)
        {
            if (message.IsMine || message.MessageType is 1 or 1001)
            {
                continue;
            }

            string sec = message.SenderSecUid;
            if (sec.Length == 0 || _chatUsers.ContainsKey(sec) || !seen.Add(sec))
            {
                continue;
            }

            wanted.Add(sec);
        }

        if (wanted.Count == 0)
        {
            return;
        }

        IReadOnlyDictionary<string, ImContact> cached = _chatContacts.Snapshot(wanted);
        if (cached.Count < wanted.Count)
        {
            string[] missing = [.. wanted.Where(sec => !cached.ContainsKey(sec))];
            _chatContacts.RememberCached(Douyin.Feed.ImCachedUsers(missing));
            cached = _chatContacts.Snapshot(wanted);
        }

        foreach ((string sec, ImContact user) in cached)
        {
            _chatUsers[sec] = user;
        }
    }

    /// <summary>群昵称/头像到货后就地更新已绑定行，不替换 ChatRows，虚拟化容器和图片都保留。</summary>
    private void ApplyChatMetadataInPlace()
    {
        if (_chat is not { } chat)
        {
            return;
        }

        bool group = chat.Type == 2;
        foreach (ChatMessageRow row in ChatRows)
        {
            ImMessage message = row.Source;
            ImContact? sender = null;
            if (group && !message.IsMine && message.SenderSecUid.Length > 0)
            {
                _chatUsers.TryGetValue(message.SenderSecUid, out sender);
            }

            row.RefreshIdentity(chat, sender, QuoteSenderOf(chat, message));
        }
    }

    private string QuoteSenderOf(ImConversation chat, ImMessage message)
    {
        if (message.ReferType <= 0 || message.ReferSenderName.Length > 0)
        {
            return string.Empty;
        }

        if (message.ReferSenderUid == Douyin.Feed.MyUid)
        {
            return "我";
        }

        if (chat.Type != 2)
        {
            return chat.Title;
        }

        return message.ReferSenderSecUid.Length > 0
            && _chatUsers.TryGetValue(message.ReferSenderSecUid, out ImContact? quoteUser)
                ? quoteUser.DisplayName
                : string.Empty;
    }

    /// <summary>
    /// 点引用：先在已加载的行里认被回复那条（按 server id，缺 id 才按 sort）；
    /// 没命中就往上翻最多 6 页再认。翻完还没有就把话写在发送状态那一行，不另开提示位。
    /// </summary>
    public async Task<ChatMessageRow?> LocateQuotedRowAsync(ChatMessageRow source)
    {
        ChatMessageRow? hit = MatchQuote(source);
        for (int attempt = 0; hit is null && attempt < 6; attempt++)
        {
            if (!_hasMore || _chatLoading || _loadingOlder || _chatRefreshing)
            {
                break;
            }

            int before = ChatRows.Count;
            try
            {
                await LoadOlderAsync();
            }
            catch
            {
                break;
            }

            if (ChatRows.Count == before)
            {
                break;
            }

            hit = MatchQuote(source);
        }

        if (hit is null)
        {
            SetSendNote(source.ReferServerId == 0 && source.ReferSortUs == 0
                ? "这条回复没带原消息的编号，跳不过去"
                : "没找到被回复的那条消息（已翻到本地历史的最前面）");
        }

        return hit;
    }

    private ChatMessageRow? MatchQuote(ChatMessageRow source)
    {
        foreach (ChatMessageRow row in ChatRows)
        {
            if (source.ReferServerId > 0 && row.ServerId == source.ReferServerId)
            {
                return row;
            }

            if (source.ReferServerId == 0 && source.ReferSortUs > 0 && row.SortUs == source.ReferSortUs)
            {
                return row;
            }
        }

        return null;
    }

    private void SetSendNote(string note)
    {
        _sendStatus = note;
        Notify(nameof(SendStatus));
        Notify(nameof(SendStatusVisibility));
    }

    /// <summary>给发送行留一句话（选图/粘图这类界面侧失败也用同一处显示，不另起提示）。</summary>
    public void NoteSendStatus(string note) => SetSendNote(note);

    internal void ReportChatNavigationFailure(string note)
    {
        _chatStatus = note;
        _chatLoading = false;
        NotifyChatState();
    }

    /// <summary>
    /// 合并重复时间：连续几条显示的时间文本一样就只留一枚，放在这一组最底下那条下面。
    /// <para>判据用 <see cref="ChatMessageRow.TimeText"/> 而不是消息的毫秒时间戳——FormatTime 只到
    /// 分钟（HH:mm / 昨天 HH:mm / M月d日 HH:mm）、不含秒，所以同一分钟内相差几十秒的几条也算重复；
    /// 反过来跨天、跨月的同一钟点文本不同，不会被误合。</para>
    /// 从后往前走：后一条（有资格出时间的）与自己同文本就收起自己，不同就自己出；
    /// 系统提示与"发送中"占位不出时间，也不打断这一组。行集合任何一次增删改都要重跑一遍
    /// （撤回/删除摘掉组里第一条时，得把剩下那条的这一枚时间补回来）。
    /// </summary>
    private void MergeChatTimes()
    {
        ApplyShareAutoSavedMarks();
        string laterTime = string.Empty;
        for (int i = ChatRows.Count - 1; i >= 0; i--)
        {
            ChatMessageRow row = ChatRows[i];
            if (!row.TimeEligible)
            {
                continue;
            }

            row.SetTimeVisible(row.TimeText != laterTime || row.HasShareAutoSaveMark);
            laterTime = row.TimeText;
        }
    }

    /// <summary>把已确认落盘的分享标记补到当前聊天行；已保存行保留时间，以便时间旁能显示勾。</summary>
    private void ApplyShareAutoSavedMarks()
    {
        if (_chat is not { } chat)
        {
            return;
        }

        foreach (ChatMessageRow row in ChatRows)
        {
            if (row.Kind == ChatKind.Share
                && row.ShareVideoId.Length > 0
                && ShareAutoSaveService.IsVideoSaved(chat.Id, row.ShareVideoId))
            {
                row.SetShareAutoSaved(true);
            }
        }
    }

    private void OnShareAutoSaved(string conversationId, string videoId)
    {
        if (_uiQueue is { HasThreadAccess: false } queue)
        {
            queue.TryEnqueue(() => OnShareAutoSavedCore(conversationId, videoId));
            return;
        }

        OnShareAutoSavedCore(conversationId, videoId);
    }

    private void OnShareAutoSavedCore(string conversationId, string videoId)
    {
        if (_chat is null || !string.Equals(_chat.Id, conversationId, StringComparison.Ordinal))
        {
            return;
        }

        bool changed = false;
        foreach (ChatMessageRow row in ChatRows)
        {
            if (row.Kind == ChatKind.Share
                && string.Equals(row.ShareVideoId, videoId, StringComparison.Ordinal)
                && row.SetShareAutoSaved(true))
            {
                changed = true;
            }
        }

        if (changed)
        {
            MergeChatTimes();
        }
    }

    /// <summary>
    /// 在后台把这一批消息的正文 JSON 先解析成 detached JsonElement，UI 侧建行时只做
    /// 字符串/尺寸字段的读取和 XAML 图片源创建。解析失败不缓存，留给原 Parse 的 catch
    /// 分支按"正文原样显示"处理——行为与以前一致。
    /// </summary>
    private async Task PrepareChatJsonAsync(IReadOnlyList<ImMessage> messages)
    {
        if (_chat is not { } chat || _chatSession is not { } session)
        {
            return;
        }

        int sessionVersion = session.Version;
        string conversationId = chat.Id;
        List<ImMessage> pending = [];
        foreach (ImMessage message in messages)
        {
            if (message.ServerId <= 0 || message.Content.Length == 0 || message.MessageType == 40001)
            {
                continue;
            }

            if (_chatJsonCache.TryGetValue(message.ServerId, out ParsedChatJson? cached)
                && cached.Content == message.Content
                && cached.MessageType == message.MessageType)
            {
                continue;
            }

            pending.Add(message);
        }

        if (pending.Count == 0)
        {
            return;
        }

        ImMessage[] batch = [.. pending];
        long startedAt = Environment.TickCount64;
        var parsed = new List<(ImMessage Message, JsonElement Root)>(batch.Length);
        await Task.Run(() =>
        {
            foreach (ImMessage message in batch)
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(message.Content);
                    parsed.Add((message, doc.RootElement.Clone()));
                }
                catch (JsonException)
                {
                    // UI 侧的 Parse 还会再碰一次正文并走原 catch 分支；这里不缓存坏 JSON。
                }
            }
        });
        if (!ChatSessionCurrent(sessionVersion, conversationId))
        {
            return;
        }

        foreach ((ImMessage message, JsonElement root) in parsed)
        {
            _chatJsonCache[message.ServerId] = new ParsedChatJson(message.Content, message.MessageType, root);
        }

        long elapsed = Environment.TickCount64 - startedAt;
        if (batch.Length >= 10 || elapsed >= 20)
        {
            App.Log($"MSG 聊天JSON预解析 · {batch.Length} 条 · {elapsed}ms");
        }
    }

    /// <summary>取后台已经解析好的 JSON 根元素；没有/正文变了就回 null，让行侧同步补一发。</summary>
    private JsonElement? TryGetChatJson(ImMessage message)
    {
        if (message.ServerId <= 0 || message.Content.Length == 0 || message.MessageType == 40001)
        {
            return null;
        }

        return _chatJsonCache.TryGetValue(message.ServerId, out ParsedChatJson? cached)
            && cached.Content == message.Content
            && cached.MessageType == message.MessageType
                ? cached.Root
                : null;
    }

    private void QueueChatRowsRebuild() => _ = RebuildChatRowsAsync();

    /// <summary>批量建行与 Diff 在池线程完成，UI 只应用 Add/Remove/Replace。</summary>
    private async Task<bool> RebuildChatRowsAsync()
    {
        if (_chat is not { } chat || _chatSession is not { } session)
        {
            ChatRows.Clear();
            return true;
        }

        await ShareAutoSaveService.EnsureSavedIndexReadyAsync();
        if (!ChatSessionCurrent(session.Version, chat.Id))
        {
            return false;
        }

        bool gateHeld = false;
        try
        {
            TrimLocalPhotos();
            ImMessage[] messages = _chatTimeline.Snapshot();
            ChatMessageRow[] oldRows = [.. ChatRows];
            int renderStart = _chatRenderStart;
            int rowsVersion = _chatRowsVersion;
            ChatRowBuildContext context = SnapshotRowBuildContext(chat);
            long startedAt = Environment.TickCount64;

            (List<ChatMessageRow> next, ChatRowsApplyPlan plan) = await Task.Run(() =>
            {
                HashSet<long> recalled = RecalledServerIds(messages);
                List<ChatMessageRow> built = BuildChatRows(context, messages, renderStart, recalled);
                return (built, PlanChatRows(oldRows, built));
            }, session.Token);

            long builtAt = Environment.TickCount64;
            await _chatRenderGate.WaitAsync(session.Token);
            gateHeld = true;
            if (!ChatSessionCurrent(session.Version, chat.Id)
                || rowsVersion != _chatRowsVersion
                || renderStart != _chatRenderStart)
            {
                return false;
            }

            ApplyChatRowsPlan(plan);
            if (ChatRows.Count != next.Count)
            {
                App.Log($"MSG 聊天行计划失配 · 期望 {next.Count} · 实际 {ChatRows.Count}");
                ChatRows.Clear();
                foreach (ChatMessageRow row in next)
                {
                    ChatRows.Add(row);
                }
            }

            ApplyChatMetadataInPlace();
            FinishChatRows();

            long applyAt = Environment.TickCount64;
            App.Log($"MSG 聊天行后台构建 · {next.Count}/{messages.Length} 行 · "
                + $"build {builtAt - startedAt}ms · 排队 {applyAt - builtAt}ms"
                + $" · UI {Environment.TickCount64 - applyAt}ms"
                + $" · 头插 {plan.InsertStart.Length} 尾补 {plan.Append.Length}"
                + $" 替换 {plan.Replacements.Count}");
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            App.Log("MSG 聊天行后台构建失败 · " + ex.Message);
            return false;
        }
        finally
        {
            if (gateHeld)
            {
                _chatRenderGate.Release();
            }
        }
    }

    private List<ChatMessageRow> BuildChatRows(
        ChatRowBuildContext context,
        IReadOnlyList<ImMessage> messages,
        int renderStart,
        HashSet<long> recalled)
    {
        var next = new List<ChatMessageRow>(messages.Count);
        long previous = 0;
        string previousSender = string.Empty;
        int start = Math.Clamp(renderStart, 0, messages.Count);
        for (int index = 0; index < messages.Count; index++)
        {
            ImMessage message = messages[index];
            if (IsHiddenRow(message, recalled))
            {
                continue;
            }

            if (index < start)
            {
                previous = ChatMessageRow.TimeOf(message);
                previousSender = message.SenderUid;
                continue;
            }

            next.Add(CreateRow(context, message, previous, previousSender));
            previous = ChatMessageRow.TimeOf(message);
            previousSender = message.SenderUid;
        }

        return next;
    }

    private void ApplyChatRowsPlan(ChatRowsApplyPlan plan)
    {
        if (plan.ClearAll)
        {
            ChatRows.Clear();
            return;
        }

        for (int i = 0; i < plan.RemoveStart; i++)
        {
            ChatRows.RemoveAt(0);
        }

        for (int i = 0; i < plan.InsertStart.Length; i++)
        {
            ChatRows.Insert(i, plan.InsertStart[i]);
        }

        foreach (ChatMessageRow row in plan.Append)
        {
            ChatRows.Add(row);
        }

        for (int i = 0; i < plan.RemoveEnd; i++)
        {
            ChatRows.RemoveAt(ChatRows.Count - 1);
        }

        foreach (ChatRowReplacement replacement in plan.Replacements)
        {
            ChatRows[replacement.Index] = replacement.Row;
        }
    }

    private void TrimLocalPhotos()
    {
        if (_localPhotos.Count == 0)
        {
            return;
        }

        HashSet<long> alive = _chatMessages.Select(static m => m.ServerId).ToHashSet();
        foreach (long stale in _localPhotos.Keys.Where(id => !alive.Contains(id)).ToList())
        {
            _localPhotos.Remove(stale);
        }
    }

    private static ChatRowsApplyPlan PlanChatRows(
        IReadOnlyList<ChatMessageRow> oldRows,
        IReadOnlyList<ChatMessageRow> next)
    {
        int oldCount = oldRows.Count;
        int newCount = next.Count;
        if (newCount == 0)
        {
            return new(ClearAll: true, 0, [], [], 0, []);
        }

        if (oldCount == 0)
        {
            return new(ClearAll: false, 0, [], [.. next], 0, []);
        }

        int head = 0;
        while (head < oldCount && head < newCount
            && oldRows[head].ServerId == next[head].ServerId)
        {
            head++;
        }

        int removeStart = 0;
        int removeEnd = 0;
        ChatMessageRow[] insertStart = [];
        ChatMessageRow[] append = [];
        if (head == oldCount)
        {
            append = [.. next.Skip(oldCount)];
        }
        else
        {
            int tail = 0;
            while (tail < oldCount && tail < newCount
                && oldRows[oldCount - 1 - tail].ServerId == next[newCount - 1 - tail].ServerId)
            {
                tail++;
            }

            if (tail > 0 && tail * 2 >= Math.Min(oldCount, newCount))
            {
                int headOld = oldCount - tail;
                int headNew = newCount - tail;
                if (headNew > headOld)
                {
                    insertStart = [.. next.Take(headNew - headOld)];
                }
                else
                {
                    removeStart = headOld - headNew;
                }
            }
            else if (newCount > oldCount)
            {
                append = [.. next.Skip(oldCount)];
            }
            else
            {
                removeEnd = oldCount - newCount;
            }
        }

        var projected = new List<ChatMessageRow>(oldRows);
        if (removeStart > 0)
        {
            projected.RemoveRange(0, removeStart);
        }

        if (insertStart.Length > 0)
        {
            projected.InsertRange(0, insertStart);
        }

        if (append.Length > 0)
        {
            projected.AddRange(append);
        }

        if (removeEnd > 0)
        {
            projected.RemoveRange(projected.Count - removeEnd, removeEnd);
        }

        var replacements = new List<ChatRowReplacement>();
        if (projected.Count == newCount)
        {
            for (int i = 0; i < newCount; i++)
            {
                if (!projected[i].RenderEquals(next[i]))
                {
                    replacements.Add(new(i, next[i]));
                }
            }
        }

        return new(false, removeStart, insertStart, append, removeEnd, replacements);
    }

    private sealed record ChatRowsApplyPlan(
        bool ClearAll,
        int RemoveStart,
        ChatMessageRow[] InsertStart,
        ChatMessageRow[] Append,
        int RemoveEnd,
        IReadOnlyList<ChatRowReplacement> Replacements);

    private readonly record struct ChatRowReplacement(int Index, ChatMessageRow Row);

    private void FinishChatRows()
    {
        ApplyPeerRead();   // 整表重铺会把「已读」章一起冲掉，按手上那个已读位补盖一次
        MergeChatTimes();
        ApplyShareAvailabilityToRows();
        KickShareCardLookups();
    }

    /// <summary>
    /// 末尾补一行（新消息、刚按下发送的占位）。只发一次 Add：虚拟化列表只多一个容器。
    /// </summary>
    private void AppendChatRow(ImMessage message)
    {
        bool group = _chat!.Type == 2;
        long previous = ChatRows.Count > 0 ? ChatRows[^1].SourceTimeMs : 0;
        string previousSender = ChatRows.Count > 0 ? ChatRows[^1].SourceSenderUid : string.Empty;
        ChatRows.Add(CreateRow(message, group, previous, previousSender));
        MergeChatTimes();   // 新贴一条若与上一条同分钟，上一条那枚时间要让给这条
        ApplyPeerRead();   // 新贴一条，「已读」章要跟着挪到最后一条自己发的上面
        KickShareCardLookups();
    }

    /// <summary>只重做第 at 格（占位换回执、撤回点开/收回）。续排照它上面那一格算，其余行一个都不碰。</summary>
    private void ReplaceChatRow(int at, ImMessage message)
    {
        bool group = _chat!.Type == 2;
        long previous = at > 0 ? ChatRows[at - 1].SourceTimeMs : 0;
        string previousSender = at > 0 ? ChatRows[at - 1].SourceSenderUid : string.Empty;
        ChatRows[at] = CreateRow(message, group, previous, previousSender);
        MergeChatTimes();
        ApplyPeerRead();
        KickShareCardLookups();
    }

    /// <summary>
    /// 状态/评论查询回来后把结果就地刷到已经上屏的行（只抬 OneWay 绑定，不重建 ChatRows）。
    /// 首屏历史还在 50ms 分批放行时网络结果才回来——走重建会被版本/起点校验丢弃，
    /// 表现就是第一次进会话提示不出现、退出去重进才看到。
    /// </summary>
    private void ApplyShareAvailabilityToRows()
    {
        if (_chat is null)
        {
            return;
        }

        foreach (ChatMessageRow row in ChatRows)
        {
            if (row.Kind != ChatKind.Share || row.ShareVideoId.Length == 0)
            {
                continue;
            }

            bool hasInfo = false;
            ImShareCardState? state = null;
            if (_shareCardStateCache.TryGetValue(row.ShareVideoId, out ShareCardStateCache stateEntry))
            {
                state = stateEntry.State;
                hasInfo = true;
            }

            bool? commentFound = null;
            if (row.IsCommentShare && row.ShareCommentId.Length > 0)
            {
                string key = row.ShareVideoId + "|" + row.ShareCommentId;
                if (_shareCommentCache.TryGetValue(key, out CommentAvailabilityCache commentEntry))
                {
                    commentFound = commentEntry.Found;
                    hasInfo = true;
                }
            }

            if (!hasInfo)
            {
                continue;
            }

            row.ApplyShareAvailability(
                state, commentFound, _revealedBlockedShares.Contains(row.ServerId), notify: true);
        }
    }

    /// <summary>点一下失效分享卡的提示/卡片：先把正文自带的元数据放出来，再点一次才进详情（进去照旧）。</summary>
    public void RevealShareMetadata(ChatMessageRow row)
    {
        if (row.ServerId <= 0 || !row.ShareRevealPending)
        {
            return;
        }

        if (_revealedBlockedShares.Add(row.ServerId))
        {
            App.Log($"MSG 分享卡恢复元数据 · {row.ServerId}");
            row.RevealShare();   // 就地改行对象并抬 OneWay 绑定，不靠 ChatRows Replace 刷 UI
        }
    }

    private static bool ShareCacheFresh(long atMs) =>
        atMs > 0 && Environment.TickCount64 - atMs < ShareCardCacheTtlMs;

    /// <summary>
    /// 行集合变化后叫一声：扫一遍当前 ChatRows 里的分享卡，缺状态的丢给取数层批量查
    /// （官网 openIM 打开会话时也是按会话 short id 批量查 multi/aweme/detail + 逐条查评论）。
    /// 同一会话同一 id 在飞/60 秒内不重复发；状态回来会重建行对象（RenderEquals 只换变化的行）。
    /// </summary>
    private void KickShareCardLookups()
    {
        if (_chat is not { } chat || _chatSession is not { } session)
        {
            return;
        }

        if (_shareCardLookupRunning)
        {
            _shareCardLookupDirty = true;
            return;
        }

        var stateIds = new List<string>();
        var commentChecks = new List<(string AwemeId, string CommentId)>();
        var seenStates = new HashSet<string>(StringComparer.Ordinal);
        var seenComments = new HashSet<string>(StringComparer.Ordinal);
        foreach (ChatMessageRow row in ChatRows)
        {
            if (row.Kind != ChatKind.Share || row.ShareVideoId.Length == 0)
            {
                continue;
            }

            string awemeId = row.ShareVideoId;
            if (seenStates.Add(awemeId))
            {
                bool fresh = _shareCardStateCache.TryGetValue(awemeId, out ShareCardStateCache entry)
                    && ShareCacheFresh(entry.AtMs);
                if (!fresh && _shareCardStateInFlight.Add(chat.Id + "|" + awemeId))
                {
                    stateIds.Add(awemeId);
                }
            }

            if (row.IsCommentShare && row.ShareCommentId.Length > 0)
            {
                string commentKey = awemeId + "|" + row.ShareCommentId;
                if (seenComments.Add(commentKey))
                {
                    bool fresh = _shareCommentCache.TryGetValue(commentKey, out CommentAvailabilityCache entry)
                        && ShareCacheFresh(entry.AtMs);
                    if (!fresh && _shareCommentInFlight.Add(chat.Id + "|" + commentKey))
                    {
                        commentChecks.Add((awemeId, row.ShareCommentId));
                    }
                }
            }
        }

        if (stateIds.Count == 0 && commentChecks.Count == 0)
        {
            return;
        }

        _shareCardLookupRunning = true;
        _ = RunShareCardLookupsAsync(chat, session, stateIds, commentChecks);
    }

    private async Task RunShareCardLookupsAsync(
        ImConversation chat, ChatSessionScope session,
        List<string> stateIds, List<(string AwemeId, string CommentId)> commentChecks)
    {
        int version = session.Version;
        string shortId = chat.ShortId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            Task<IReadOnlyList<ImShareCardState>> statesTask = stateIds.Count > 0
                ? Task.Run(() => Douyin.Feed.ImShareCardStatesAsync(shortId, stateIds, session.Token), session.Token)
                : Task.FromResult<IReadOnlyList<ImShareCardState>>([]);

            // 先吃视频详情状态并立刻刷屏，不等评论核对——评论一发发排队很慢（尤其 105 多的会话），
            // 等它会把整批「视频无法查看」拖到几秒后甚至换会话后才出现。
            IReadOnlyList<ImShareCardState> states = await statesTask;
            if (!ChatSessionCurrent(version, chat.Id))
            {
                return;
            }

            long now = Environment.TickCount64;
            var byId = new Dictionary<string, ImShareCardState>(StringComparer.Ordinal);
            foreach (ImShareCardState state in states)
            {
                byId[state.AwemeId] = state;
            }

            bool changed = false;
            foreach (string id in stateIds)
            {
                if (!byId.TryGetValue(id, out ImShareCardState? state))
                {
                    // 这一条没回/这一批失败：保留旧状态，只刷新尝试时间，别把卡片打回原样
                    ImShareCardState? old = _shareCardStateCache.TryGetValue(id, out ShareCardStateCache prev) ? prev.State : null;
                    _shareCardStateCache[id] = new ShareCardStateCache(old, now);
                    continue;
                }

                if (!_shareCardStateCache.TryGetValue(id, out ShareCardStateCache oldEntry)
                    || !Equals(oldEntry.State, state))
                {
                    changed = true;
                }

                _shareCardStateCache[id] = new ShareCardStateCache(state, now);
            }

            if (stateIds.Count > 0)
            {
                App.Log($"MSG 分享卡状态到账 · {chat.Title} · {states.Count}/{stateIds.Count} 条"
                    + (changed ? " · 就地刷新" : string.Empty));
            }

            if (changed)
            {
                ApplyShareAvailabilityToRows();
            }

            if (commentChecks.Count == 0 || !ChatSessionCurrent(version, chat.Id))
            {
                return;
            }

            var commentTasks = new List<Task<(string AwemeId, string CommentId, bool? Found)>>(commentChecks.Count);
            foreach ((string awemeId, string commentId) in commentChecks)
            {
                string aweme = awemeId;
                string cid = commentId;
                commentTasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        bool? found = await Douyin.Feed.ImCommentShareAvailableAsync(aweme, cid, session.Token);
                        return (aweme, cid, found);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        return (aweme, cid, (bool?)null);
                    }
                }, session.Token));
            }

            // 评论核对谁先回来先刷谁，别让最慢的一条卡住整批。
            var pending = new List<Task<(string AwemeId, string CommentId, bool? Found)>>(commentTasks);
            while (pending.Count > 0)
            {
                Task<(string AwemeId, string CommentId, bool? Found)> done = await Task.WhenAny(pending);
                pending.Remove(done);
                (string awemeId, string commentId, bool? found) = await done;
                if (!ChatSessionCurrent(version, chat.Id))
                {
                    return;
                }

                long stamp = Environment.TickCount64;
                string key = awemeId + "|" + commentId;
                bool commentChanged = false;
                if (found is bool ok)
                {
                    if (!_shareCommentCache.TryGetValue(key, out CommentAvailabilityCache oldEntry)
                        || oldEntry.Found != ok)
                    {
                        commentChanged = true;
                    }

                    _shareCommentCache[key] = new CommentAvailabilityCache(ok, stamp);
                }
                else
                {
                    bool? keep = _shareCommentCache.TryGetValue(key, out CommentAvailabilityCache oldEntry)
                        ? oldEntry.Found
                        : null;
                    _shareCommentCache[key] = new CommentAvailabilityCache(keep, stamp);
                }

                if (commentChanged)
                {
                    ApplyShareAvailabilityToRows();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            App.Log("MSG 分享卡状态查询失败 · " + ex.Message);
            long now = Environment.TickCount64;
            foreach (string id in stateIds)
            {
                ImShareCardState? old = _shareCardStateCache.TryGetValue(id, out ShareCardStateCache prev) ? prev.State : null;
                _shareCardStateCache[id] = new ShareCardStateCache(old, now);
            }

            foreach ((string awemeId, string commentId) in commentChecks)
            {
                string key = awemeId + "|" + commentId;
                bool? keep = _shareCommentCache.TryGetValue(key, out CommentAvailabilityCache old) ? old.Found : null;
                _shareCommentCache[key] = new CommentAvailabilityCache(keep, now);
            }
        }
        finally
        {
            foreach (string id in stateIds)
            {
                _shareCardStateInFlight.Remove(chat.Id + "|" + id);
            }

            foreach ((string awemeId, string commentId) in commentChecks)
            {
                _shareCommentInFlight.Remove(chat.Id + "|" + awemeId + "|" + commentId);
            }

            _shareCardLookupRunning = false;
            if (_shareCardLookupDirty)
            {
                _shareCardLookupDirty = false;
                KickShareCardLookups();
            }
        }
    }

    /// <summary>按条件找第几格（ObservableCollection 没有 List.FindIndex，自己走一遍）。</summary>
    private int IndexOfRow(Func<ChatMessageRow, bool> match)
    {
        for (int i = 0; i < ChatRows.Count; i++)
        {
            if (match(ChatRows[i]))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>发送占位那一行的下标：占位没有 server id（记 0），全列表只有它。找不到回 -1。</summary>
    private int PendingRowIndex() => IndexOfRow(static row => row.ServerId == 0);

    private void DropPendingChatRow()
    {
        int at = PendingRowIndex();
        if (at >= 0)
        {
            ChatRows.RemoveAt(at);
            MergeChatTimes();
        }
    }

    /// <summary>被撤回原件不再上屏：服务端标了 recalled 的，或撤回提示指名的那些 server id。</summary>
    private HashSet<long> RecalledServerIds() => RecalledServerIds(_chatMessages);

    private static HashSet<long> RecalledServerIds(IReadOnlyList<ImMessage> messages)
    {
        var ids = new HashSet<long>();
        foreach (ImMessage message in messages)
        {
            if (message.RecallTargetServerId > 0)
            {
                ids.Add(message.RecallTargetServerId);
            }
        }

        return ids;
    }

    private static bool IsRecallNotice(ImMessage message) =>
        message.MessageType == 40001 && message.RecallTargetServerId > 0;

    private static bool IsHiddenRow(ImMessage message, HashSet<long> recalled) =>
        !IsRecallNotice(message) && (message.Recalled || recalled.Contains(message.ServerId));

    /// <summary>
    /// 按"上一条的时间和发送者"决定这一行出不出发言头与时间（换人或隔 5 分钟以上才出）。
    /// 轮询追加新消息时也走这里，保证新行与整表重建时长得一模一样。
    /// </summary>
    private ChatMessageRow CreateRow(
        ImMessage message, bool group, long previousTime, string previousSender, JsonElement? preParsedJson = null)
    {
        return CreateRow(SnapshotRowBuildContext(_chat!), message, previousTime, previousSender, preParsedJson);
    }

    private ChatRowBuildContext SnapshotRowBuildContext(ImConversation chat)
    {
        var recalls = new Dictionary<long, string>();
        foreach (ImMessage message in _chatMessages)
        {
            if (IsRecallNotice(message))
            {
                recalls[message.ServerId] = RecallOriginalOf(message);
            }
        }

        var shareStates = new Dictionary<string, ImShareCardState>(StringComparer.Ordinal);
        foreach ((string id, ShareCardStateCache entry) in _shareCardStateCache)
        {
            if (entry.State is { } state)
            {
                shareStates[id] = state;
            }
        }

        var shareComments = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach ((string key, CommentAvailabilityCache entry) in _shareCommentCache)
        {
            if (entry.Found is bool found)
            {
                shareComments[key] = found;
            }
        }

        return new ChatRowBuildContext(
            chat,
            new Dictionary<string, ImContact>(_chatUsers, StringComparer.Ordinal),
            recalls,
            new HashSet<long>(_expandedRecalls),
            _pendingMessage,
            _selecting,
            new HashSet<long>(_selectedIds),
            new Dictionary<long, ImageSource>(_localPhotos),
            FindStickerByAddress,
            _chatSession?.Images ?? ChatImageQueue.Shared,
            shareStates,
            shareComments,
            new HashSet<long>(_revealedBlockedShares));
    }

    private sealed record ChatRowBuildContext(
        ImConversation Chat,
        IReadOnlyDictionary<string, ImContact> Users,
        IReadOnlyDictionary<long, string> RecallOriginals,
        IReadOnlySet<long> ExpandedRecalls,
        ImMessage? PendingMessage,
        bool Selecting,
        IReadOnlySet<long> SelectedIds,
        IReadOnlyDictionary<long, ImageSource> LocalPhotos,
        Func<string, string, ImSticker?> FindSticker,
        ChatImageQueue ImageQueue,
        IReadOnlyDictionary<string, ImShareCardState> ShareStates,
        IReadOnlyDictionary<string, bool> ShareComments,
        IReadOnlySet<long> RevealedShares);

    private ChatMessageRow CreateRow(
        ChatRowBuildContext context,
        ImMessage message,
        long previousTime,
        string previousSender,
        JsonElement? preParsedJson = null)
    {
        ImConversation chat = context.Chat;
        bool group = chat.Type == 2;
        long time = ChatMessageRow.TimeOf(message);
        bool showTime = previousTime == 0 || time - previousTime >= 5 * 60 * 1000;
        ImContact? sender = null;
        if (group && !message.IsMine && message.SenderSecUid.Length > 0)
        {
            context.Users.TryGetValue(message.SenderSecUid, out sender);
        }

        bool showSender = showTime || message.SenderUid != previousSender;
        string quoteSender = string.Empty;
        if (message.ReferType > 0 && message.ReferSenderName.Length == 0)
        {
            if (message.ReferSenderUid == Douyin.Feed.MyUid)
            {
                quoteSender = "我";
            }
            else if (!group)
            {
                quoteSender = chat.Title;
            }
            else if (message.ReferSenderSecUid.Length > 0
                && context.Users.TryGetValue(message.ReferSenderSecUid, out ImContact? quoteUser))
            {
                quoteSender = quoteUser.DisplayName;
            }
        }

        preParsedJson ??= TryGetChatJson(message);
        ChatMessageRow created = new(message, chat, sender, showSender, quoteSender,
            context.LocalPhotos.TryGetValue(message.ServerId, out ImageSource? ownPhoto) ? ownPhoto : null,
            sending: ReferenceEquals(message, context.PendingMessage),
            recallExpanded: context.ExpandedRecalls.Contains(message.ServerId),
            recallOriginal: context.RecallOriginals.GetValueOrDefault(message.ServerId, string.Empty),
            findSticker: context.FindSticker,
            preParsedJson: preParsedJson,
            imageQueue: context.ImageQueue);

        // 每一行出厂都要贴一次多选状态：整表重建（翻更早、换会话、点开撤回原文）走这里，
        // 增量补一行（AppendChatRow / ReplaceChatRow）也走这里——只在重建末尾刷一遍会漏掉刚进来的那条。
        created.SetSelectMode(context.Selecting);
        created.SetSelected(context.Selecting && context.SelectedIds.Contains(created.ServerId));

        ImShareCardState? shareState = null;
        if (created.ShareVideoId.Length > 0)
        {
            context.ShareStates.TryGetValue(created.ShareVideoId, out shareState);
        }

        bool? commentFound = null;
        if (created.IsCommentShare && created.ShareVideoId.Length > 0 && created.ShareCommentId.Length > 0
            && context.ShareComments.TryGetValue(created.ShareVideoId + "|" + created.ShareCommentId, out bool cf))
        {
            commentFound = cf;
        }

        created.ApplyShareAvailability(shareState, commentFound, context.RevealedShares.Contains(created.ServerId));
        return created;
    }

    /// <summary>
    /// 见过就收一份（先到先得：第一次收到的才是原文，之后服务端换成 "Recall Content Hided" 的版本不顶掉它）。
    /// 撤回标记的消息与撤回提示本身不收；超出上限按最老的丢。
    /// </summary>
    private void Remember(ImMessage message)
    {
        if (message.ServerId <= 0 || message.Recalled || IsRecallNotice(message)
            || _seenMessages.ContainsKey(message.ServerId))
        {
            return;
        }

        _seenMessages[message.ServerId] = message;
        _seenOrder.Enqueue(message.ServerId);
        while (_seenOrder.Count > SeenMessageCap && _seenOrder.TryDequeue(out long oldest))
        {
            _seenMessages.Remove(oldest);
        }

        string preview = RevealTextOf(message);
        if (preview.Length > 0)
        {
            // 再落一份盘：重启/关掉面板之后点开撤回提示，原文还认得出来
            ImRecallStore.Remember(message.ServerId, preview);
        }
    }

    /// <summary>
    /// 撤回提示点开时要露的原文。服务端把被撤回那条的正文换成了 "Recall Content Hided"，
    /// 所以重新拉历史也拿不回来；只有本机在撤回前已经收到的副本（任何会话的推送都算）才展得开——
    /// 先翻这一程的内存缓存，没有再翻 <see cref="ImRecallStore"/> 的加密留档（重启也认）；
    /// 都没有就回空串（行上写"原文已不可见"）。
    /// </summary>
    private string RecallOriginalOf(ImMessage notice)
    {
        if (!IsRecallNotice(notice) || notice.RecallTargetServerId <= 0)
        {
            return string.Empty;
        }

        if (_seenMessages.TryGetValue(notice.RecallTargetServerId, out ImMessage? seen)
            && !seen.Content.Contains("Recall Content Hided", StringComparison.Ordinal))
        {
            return RevealTextOf(seen);
        }

        if (ImRecallStore.TryGet(notice.RecallTargetServerId, out string stored))
        {
            return stored;
        }

        foreach (ImMessage message in _chatMessages)
        {
            if (message.ServerId != notice.RecallTargetServerId)
            {
                continue;
            }

            if (message.Content.Contains("Recall Content Hided", StringComparison.Ordinal))
            {
                return string.Empty;
            }

            return RevealTextOf(message);
        }

        return string.Empty;
    }

    /// <summary>展开时露出来的那行字：文本类出原文，附件类给标签（表情/图片/分享）。</summary>
    private static string RevealTextOf(ImMessage message)
    {
        if (message.Content.Length == 0)
        {
            return string.Empty;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(message.Content);
            JsonElement root = doc.RootElement;
            switch (message.MessageType)
            {
                case 7 or 714:
                    return root.TryGetProperty("text", out JsonElement text) && text.ValueKind == JsonValueKind.String
                        ? text.GetString() ?? string.Empty
                        : string.Empty;
                case 5:
                    return "[表情]";
                case 27:
                    return "[图片]";
                case 8 or 77 or 105 or 110 or 168:
                    return "[分享]";
                case 21 or 22:
                    return "[直播/作品分享]";
                default:
                    return string.Empty;
            }
        }
        catch (JsonException)
        {
            return message.Content;
        }
    }

    /// <summary>
    /// 点撤回提示：本机翻得到原文就展开（原文卡 + 右侧关闭按钮），再点或点关闭收回小字。
    /// 翻不到就保持小字形态（点了不动作），别切到一个空壳。
    /// </summary>
    public void ToggleRecall(long noticeServerId)
    {
        if (_chatMessages.FirstOrDefault(m => m.ServerId == noticeServerId) is not { } notice)
        {
            return;
        }

        if (!_expandedRecalls.Remove(noticeServerId))
        {
            if (RecallOriginalOf(notice).Length == 0)
            {
                return;
            }

            _expandedRecalls.Add(noticeServerId);
        }

        // 只有提示那一格的内容换了：整表 Clear 会让虚拟化列表把视口甩回第一行（点开撤回"弹到顶部"就这么来的）
        int at = IndexOfRow(row => row.ServerId == noticeServerId);
        if (at >= 0)
        {
            ReplaceChatRow(at, notice);
        }
    }

    /// <summary>
    /// 按下发送就先推到列表的那条：还没有 server id（记 0）、时间取本地，行上挂一枚"发送中"圈。
    /// 回执回来由 <see cref="SettlePending"/> 换成正式条目，发不出去就 <see cref="DropPending"/> 摘掉。
    /// </summary>
    private void AppendPending(string content, int messageType, ImRefer? refer = null)
    {
        if (_chat is null)
        {
            return;
        }

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // 带引用的那一发：占位那条也先把引用条画出来（Refer* 那几格照 reply 的目标填），
        // 否则按下发送到回执落地这一瞬，界面上"引用"会凭空闪一下再回来。
        var pending = new ImMessage(
            _chat.Id, 0, messageType, messageType,
            Douyin.Feed.MyUid, Douyin.Feed.MySecUid, content,
            nowMs, nowMs * 1000, 0, string.Empty, true,
            refer?.MessageType ?? 0, refer?.Summary ?? string.Empty,
            refer?.SenderUid ?? string.Empty, refer?.SenderSecUid ?? string.Empty,
            refer?.SenderName ?? string.Empty, refer?.ServerId ?? 0, 0);
        _pendingMessage = pending;
        _chatMessages.Add(pending);
        AppendChatRow(pending);
    }

    /// <summary>回执到了：把占位那条换成带真 server id 的正式条目（推送已抢先上屏就不再补一条）。</summary>
    private void SettlePending(string content, int messageType, long serverId, ImRefer? refer = null)
    {
        if (_pendingMessage is not null)
        {
            _chatMessages.Remove(_pendingMessage);
            _pendingMessage = null;
        }

        if (serverId > 0 && _chatMessages.Any(m => m.ServerId == serverId))
        {
            // 推送已经抢先上屏：把占位那一格摘掉就行，正式的那条早在那儿了
            DropPendingChatRow();
            return;
        }

        AppendOwn(content, messageType, serverId, null, refer);
    }

    /// <summary>发不出去：把占位那条从列表摘掉（原因由调用方写进 SendStatus）。</summary>
    private void DropPending()
    {
        if (_pendingMessage is null)
        {
            return;
        }

        _chatMessages.Remove(_pendingMessage);
        _pendingMessage = null;
        DropPendingChatRow();
    }

    private void AppendOwn(string content, int messageType, long serverId, ImageSource? localPhoto = null, ImRefer? refer = null)
    {
        if (_chat is null)
        {
            return;
        }

        if (localPhoto is not null)
        {
            _localPhotos[serverId] = localPhoto;
        }

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // 带引用的那一发：落定那条也把 Refer* 一起写上，否则回执一到引用条会闪没，
        // 要等下次重开历史（服务端那份 f18）才又长回来。
        ImMessage settled = new ImMessage(
            _chat.Id, serverId, messageType, messageType,
            Douyin.Feed.MyUid, Douyin.Feed.MySecUid, content,
            nowMs, nowMs * 1000, 0, string.Empty, true,
            refer?.MessageType ?? 0, refer?.Summary ?? string.Empty,
            refer?.SenderUid ?? string.Empty, refer?.SenderSecUid ?? string.Empty,
            refer?.SenderName ?? string.Empty, refer?.ServerId ?? 0, 0);
        _chatMessages.Add(settled);

        // 占位在末尾就把那一格换成正式条目（位置不动、只重做一格的容器）；没有占位就往末尾追加
        int at = PendingRowIndex();
        if (at == ChatRows.Count - 1)
        {
            ReplaceChatRow(at, settled);
        }
        else if (at < 0)
        {
            AppendChatRow(settled);
        }
        else
        {
            // 占位后面还压着别人推来的消息：顺序得按时间重排，这一格不能就地换
            QueueChatRowsRebuild();
        }
    }

    private void TouchPreview(string preview)
    {
        if (_chat is null)
        {
            return;
        }

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        ImConversation updated = _chat with
        {
            Preview = preview,
            LastTimeMs = nowMs,
            LastSortUs = nowMs * 1000,
        };
        _chat = updated;

        for (int i = 0; i < Rows.Count; i++)
        {
            if (Rows[i].Conversation.Id == updated.Id)
            {
                Rows[i].Apply(updated);   // 只抬摘要与时间两格，头像/标题不动
                break;
            }
        }
    }

    private static string KeyOf(ImMessage message) =>
        message.ServerId > 0
            ? "s:" + message.ServerId
            : "c:" + message.SortUs + ":" + message.SenderUid + ":" + message.MessageType + ":" + message.Content;

    private void NotifyState()
    {
        Notify(nameof(Status));
        Notify(nameof(LoadingVisibility));
        Notify(nameof(RemoteLoadingVisibility));
        Notify(nameof(RemoteLoadingActive));
        Notify(nameof(StatusVisibility));
        Notify(nameof(ListVisibility));
        Notify(nameof(ChatVisibility));
        Notify(nameof(ChatPageVisibility));
    }

    private void NotifyChatState()
    {
        Notify(nameof(ListVisibility));
        Notify(nameof(ChatVisibility));
        Notify(nameof(ChatPageVisibility));
        Notify(nameof(ChatLoadingVisibility));
        Notify(nameof(ChatStatusVisibility));
        Notify(nameof(CanLoadOlder));

        // 页头 / 群资料页的绑定：一条通知就要 15~78ms（PersonPicture 与群页文本重排，2026-11-29 实测），
        // 而它们只在有会话时才看得见——关会话（_chat == null）这一整块直接不通知；
        // 就算有会话，也只在值真变了才发，省掉重复失效。
        if (_chat is not null)
        {
            NotifyIfChanged(nameof(ChatTitle), ChatTitle);
            NotifyIfChanged(nameof(ChatStreak), ChatStreak);
            NotifyIfChanged(nameof(ChatStreakVisibility), ChatStreakVisibility);
            NotifyIfChanged(nameof(ChatTitleMaxWidth), ChatTitleMaxWidth);
            NotifyIfChanged(nameof(ChatInitials), ChatInitials);
            NotifyIfChanged(nameof(ChatAvatar), ChatAvatar);
            NotifyIfChanged(nameof(ChatGroupMemberCountText), ChatGroupMemberCountText);
            NotifyIfChanged(nameof(ChatGroupIdText), ChatGroupIdText);
            NotifyIfChanged(nameof(ChatGroupIdVisibility), ChatGroupIdVisibility);
            NotifyIfChanged(nameof(ChatGroupRecentText), ChatGroupRecentText);
            NotifyIfChanged(nameof(ChatGroupRecentVisibility), ChatGroupRecentVisibility);
            Notify(nameof(ChatShareAutoSaveIncoming));
            Notify(nameof(ChatShareAutoSaveOutgoing));
            NotifyGroupMemberState();
        }

        Notify(nameof(ChatStatus));
        Notify(nameof(SendStatus));
        Notify(nameof(SendStatusVisibility));
    }

    /// <summary>页头那批属性的上一版值；值没变就不发通知（每条通知都要重新量页头，很贵）。</summary>
    private readonly Dictionary<string, object?> _chatStateCache = [];

    private void NotifyIfChanged(string name, object? value)
    {
        if (_chatStateCache.TryGetValue(name, out object? old)
            && Equals(old, value))
        {
            return;
        }

        _chatStateCache[name] = value;
        Notify(name);
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
