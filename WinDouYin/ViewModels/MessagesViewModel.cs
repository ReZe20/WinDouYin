using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinDouYin.Controls;
using WinDouYin.Contracts;
using WinDouYin.Service;
using WinDouYin.Views;

namespace WinDouYin.ViewModels;

/// <summary>消息列表里的一行：头像 + 会话名 + 最后一条摘要 + 相对时间 +（有未读时）右上角那枚红点数字。</summary>
public sealed class MessageRow
{
    /// <summary>红点上的数字过百就写「99+」（官方那格也是这么截的）。</summary>
    private const int UnreadCap = 99;

    public MessageRow(ImConversation conversation)
    {
        Conversation = conversation;
        string title = conversation.Title.Length > 0 ? conversation.Title : "抖音用户";
        Title = title;
        Preview = conversation.Preview.Length > 0 ? conversation.Preview : "暂无消息";
        TimeText = conversation.LastTimeMs > 0
            ? RelativeTime.Format(conversation.LastTimeMs / 1000)
            : string.Empty;
        Avatar = ImageOf(conversation.AvatarUrl);
        Initials = title[..1];
        Unread = conversation.Unread;
        UnreadText = Unread > UnreadCap ? UnreadCap + "+" : Unread.ToString();
    }

    /// <summary>点进去聊天要用的原始会话（ticket、short id、对端资料都在里面）。</summary>
    public ImConversation Conversation { get; }

    public string Title { get; }

    public string Preview { get; }

    public string TimeText { get; }

    public string Initials { get; }

    public ImageSource? Avatar { get; }

    /// <summary>这个会话的真未读（badge − 已读掉的 badge，服务端那本账）。</summary>
    public int Unread { get; }

    public string UnreadText { get; }

    public Visibility UnreadVisibility => Unread > 0 ? Visibility.Visible : Visibility.Collapsed;

    internal static ImageSource? ImageOf(string url)
    {
        if (url.Length == 0)
        {
            return null;
        }

        // 群头像实测有 http:// 的图床地址，统一抬到 https，免得被图片管线拦
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + url[7..];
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
/// 聊天窗里的一条消息。正文 JSON 按消息类型拆成：文本（含 [码] → 表情图）、表情包、
/// 图片、分享卡片、系统提示；界面按可见性挑一种画。界面是「会话行」——没有彩色气泡，
/// 但文字与引用一起装进系统卡片框住；头像与名字只在一次连续发言的第一条出现，
/// 时间每条都出、统一一行放在消息下面；对方在左、自己在右，自己的名字用系统 Accent 标出。
/// </summary>
public sealed partial class ChatMessageRow : INotifyPropertyChanged
{
    /// <summary>只有"贴纸收藏"那一手的文案要活着（发完一发要重读服务端那份账本）；
    /// 这一行其余内容建出来就不变，所以别处不抬 PropertyChanged。</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private readonly bool _recallExpanded;
    private readonly string _recallOriginal;
    private readonly Func<string, string, ImSticker?>? _findSticker;

    /// <param name="showSenderName">这一条要不要出头像与名字：换人或隔了 5 分钟以上才出。</param>
    /// <param name="quoteSender">被引用那条的昵称兜底（f18 里 nickname 缺失时由调用方按 uid 认）。</param>
    /// <param name="sending">刚按下发送、回执还没到：时间那行让位给一枚小 ProgressRing。</param>
    /// <param name="recallExpanded">撤回提示被点开：正文位置换成原文。</param>
    /// <param name="recallOriginal">撤回提示能从本机缓存里找回的原文（拿不到就是空串）。</param>
    /// <param name="findSticker">按地址回认表情资源的口子（VM 给）：正文没带 <c>image_id</c> 的老消息靠它才认得出收藏要的那枚 id。</param>
    /// <param name="localPhoto">自己刚发出去那张图的本地解码结果：发送回执里不带可解码的地址，
    /// 先拿本地这份画，免得气泡显示成「[图片]」；下次读历史会被服务端的地址替掉。</param>
    public ChatMessageRow(
        ImMessage message, ImConversation conversation,
        ImContact? sender = null, bool showSenderName = true, string quoteSender = "", ImageSource? localPhoto = null,
        bool sending = false, bool recallExpanded = false, string recallOriginal = "",
        Func<string, string, ImSticker?>? findSticker = null)
    {
        _findSticker = findSticker;
        IsMine = message.IsMine;
        IsRecallNotice = message.MessageType == 40001 && message.RecallTargetServerId > 0;
        IsSystem = message.MessageType is 1 or 1001 || IsRecallNotice;
        IsGroup = conversation.Type == 2;
        _recallExpanded = recallExpanded;
        _recallOriginal = recallOriginal;
        ServerId = message.ServerId;
        SortUs = message.SortUs;
        ReferServerId = message.ReferServerId;
        ReferSortUs = message.ReferSortUs;

        long timeMs = TimeOf(message);
        SourceTimeMs = timeMs;
        SourceSenderUid = message.SenderUid;
        // 时间不再跟着发言头分组，每条消息下面都出一行（系统提示本来就没有时间）；
        // 还没拿到回执的那条先不出时间，位置留给"发送中"圈。
        TimeText = IsSystem ? string.Empty : FormatTime(timeMs);
        SendingVisibility = sending ? Visibility.Visible : Visibility.Collapsed;
        TimeVisibility = !sending && TimeText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // 1:1 里对方的名字取会话标题；自己的写「我」。群聊里拿不到成员资料时留空，
        // 发言头整行收起（头像仍是群头像/首字），不要编一个假名字。
        SenderName = IsMine
            ? "我"
            : IsGroup
                ? sender?.DisplayName ?? string.Empty
                : conversation.Title;
        bool header = !IsSystem && showSenderName;
        PeerHeaderVisibility = header && !IsMine ? Visibility.Visible : Visibility.Collapsed;
        MineHeaderVisibility = header && IsMine ? Visibility.Visible : Visibility.Collapsed;
        PeerAvatarVisibility = PeerHeaderVisibility;
        MineAvatarVisibility = MineHeaderVisibility;
        PeerNameVisibility = PeerHeaderVisibility == Visibility.Visible && SenderName.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        string incomingAvatar = IsGroup && sender is not null && sender.AvatarUrl.Length > 0
            ? sender.AvatarUrl
            : conversation.AvatarUrl;
        Avatar = IsMine
            ? MessageRow.ImageOf(Douyin.Feed.MyAvatarUrl)
            : MessageRow.ImageOf(incomingAvatar);
        string incomingName = IsGroup && sender is not null ? sender.DisplayName : conversation.Title;
        AvatarInitials = IsMine
            ? "我"
            : incomingName.Length > 0 ? incomingName[..1] : IsGroup ? "群" : "友";

        // 引用回复：优先用 f18 里的 nickname，拿不到才用调用方补的名字（我 / 1:1 会话标题 / 群成员）。
        string quoteName = message.ReferSenderName.Length > 0 ? message.ReferSenderName : quoteSender;
        QuoteText = message.ReferText.Length > 0
            ? quoteName.Length > 0 ? quoteName + "：" + message.ReferText : message.ReferText
            : string.Empty;
        QuoteVisibility = QuoteText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        Parse(message, localPhoto);
    }

    public bool IsMine { get; }

    public bool IsSystem { get; }

    /// <summary>撤回提示（type=40001 且带 target server id）：画成「名称 已撤销」的小字，点一下看原文。</summary>
    public bool IsRecallNotice { get; }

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
        Notify(nameof(ReadText));
        Notify(nameof(ReadAvatar0));
        Notify(nameof(ReadAvatar1));
        Notify(nameof(ReadAvatar2));
        Notify(nameof(ReadAvatar0Visibility));
        Notify(nameof(ReadAvatar1Visibility));
        Notify(nameof(ReadAvatar2Visibility));
    }

    public string SenderName { get; }

    /// <summary>发言头与头像按方向分两侧：对方在左、自己在右；连续同一人的后续消息两侧都收起。</summary>
    public Visibility PeerHeaderVisibility { get; }

    public Visibility MineHeaderVisibility { get; }

    public Visibility PeerAvatarVisibility { get; }

    public Visibility MineAvatarVisibility { get; }

    public Visibility PeerNameVisibility { get; }

    /// <summary>图片、贴纸、分享卡贴向自己那一侧。</summary>
    public HorizontalAlignment AttachmentAlign => IsMine ? HorizontalAlignment.Right : HorizontalAlignment.Left;

    /// <summary>正文卡片只在「有文字」或「有引用」时出框；图片/贴纸/分享卡本身已经是框，撤回提示是单独一颗按钮。</summary>
    public Visibility BodyCardVisibility =>
        TextVisibility == Visibility.Visible || QuoteVisibility == Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>引用回复块：没有 f18 或取不到摘要时收起。</summary>
    public Visibility QuoteVisibility { get; }

    /// <summary>「原发言者：摘要」；群聊里拿不到昵称时就只出摘要。</summary>
    public string QuoteText { get; }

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

    public Visibility TimeVisibility { get; }

    /// <summary>还在等发送回执：时间那行换成 ProgressRing。</summary>
    public Visibility SendingVisibility { get; }

    public ImageSource? Avatar { get; }

    public string AvatarInitials { get; }

    public string Text { get; private set; } = string.Empty;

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

    public ImageSource? PhotoImage { get; private set; }

    public Visibility PhotoVisibility { get; private set; } = Visibility.Collapsed;

    /// <summary>图片按原图比例预留的显示尺寸（已夹进 232×300 框）；NaN = 上游没给宽高。</summary>
    public double PhotoWidth { get; private set; } = double.NaN;

    public double PhotoHeight { get; private set; } = double.NaN;

    public string ShareTitle { get; private set; } = string.Empty;

    public string ShareSubtitle { get; private set; } = string.Empty;

    /// <summary>分享卡对应的视频 id（点开详情/评论用）；没有就空，卡片点了不动作。</summary>
    public string ShareVideoId { get; private set; } = string.Empty;

    public ImageSource? ShareCover { get; private set; }

    public Visibility ShareVisibility { get; private set; } = Visibility.Collapsed;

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

    public Visibility ReviewImageVisibility => ReviewImage is not null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>105 评论分享卡：评论原文与图址（传给 SharedVideoPage 把评论钉在视频上方）。</summary>
    public SharedReviewArgs? ReviewArgs { get; private set; }

    public Visibility ReviewVisibility => ReviewArgs is not null ? Visibility.Visible : Visibility.Collapsed;

    internal static long TimeOf(ImMessage message) =>
        message.TimeMs > 0 ? message.TimeMs : message.SortUs / 1000;

    private void Parse(ImMessage message, ImageSource? localPhoto)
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
                _ => Douyin.Feed.ImTypeLabel(message.MessageType),
            });
            return;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(message.Content);
            JsonElement root = doc.RootElement;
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
                    // 服务端历史里的图片带签名地址，能直接画；自己刚发出去那条回执里没有，退回本地那张。
                    PhotoImage = MessageRow.ImageOf(PhotoUrl(root)) ?? localPhoto;
                    if (PhotoImage is not null)
                    {
                        (double photoWidth, double photoHeight) = SizeIn(root, "resource_url");
                        (PhotoWidth, PhotoHeight) = MessageRow.Fit(photoWidth, photoHeight, 232, 300);
                        PhotoVisibility = Visibility.Visible;
                    }
                    else
                    {
                        ShowPlain("[图片]");
                    }
                    return;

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
                    ShareCover = MessageRow.ImageOf(UrlOf(root, "cover_url"));
                    ShareVideoId = ShareVideoIdOf(root);
                    break;

                case 105:
                    ShareTitle = Str(root, "aweme_title");
                    ShareSubtitle = "分享视频";
                    ShareCover = MessageRow.ImageOf(UrlOf(root, "cover_url"));
                    ShareVideoId = ShareVideoIdOf(root);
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
                        ShareCover = MessageRow.ImageOf(UrlOf(info, "cover_url"));
                        ShareVideoId = ShareVideoIdOf(info);
                    }

                    break;

                case 68:
                    // 图文分享卡：正文 images[].url_list[]
                    break;

                case 136:
                    // 合并转发（网页枚举叫 SHARE_MERGE）：正文是 list_content[]，拼成一行摘要；
                    // 展开成完整会话要另一条按 server id 取详情的链，没接。
                    ShowPlain(MergeText(root));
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

    /// <summary>合并转发：把 list_content 的前几条拼成一行（[聊天记录] 甲: … · 乙: …（共 N 条））。</summary>
    private static string MergeText(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("list_content", out JsonElement list)
            || list.ValueKind != JsonValueKind.Array
            || list.GetArrayLength() == 0)
        {
            return "[聊天记录]";
        }

        var lines = new List<string>();
        foreach (JsonElement item in list.EnumerateArray())
        {
            if (lines.Count >= 3)
            {
                break;
            }

            string text = Str(item, "text");
            if (text.Length == 0)
            {
                continue;
            }

            string nick = Str(item, "nick_name");
            lines.Add(nick.Length > 0 ? nick + ": " + text : text);
        }

        if (lines.Count == 0)
        {
            return "[聊天记录]";
        }

        int total = list.GetArrayLength();
        string head = "[聊天记录] " + string.Join(" · ", lines);
        return total > lines.Count ? head + $"（共 {total} 条）" : head;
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

    private static string PhotoUrl(JsonElement root)
    {
        if (!root.TryGetProperty("resource_url", out JsonElement resource) || resource.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        foreach (string list in new[] { "medium_url_list", "large_url_list", "origin_url_list" })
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

        return (NumberIn(root, "width"), NumberIn(root, "height"));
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
        ImageSource? commentImage = null;
        if (root.TryGetProperty("comment_url", out JsonElement urlEl) && urlEl.ValueKind == JsonValueKind.Object)
        {
            commentUrl = FirstInList(urlEl, "url_list");
            if (commentUrl.Length > 0)
            {
                commentImage = MessageRow.ImageOf(commentUrl);
            }
        }

        if (text.Length == 0 && commentImage is null)
        {
            return;
        }

        ReviewText = text;
        ReviewAuthor = Str(root, "comment_user_name");
        ReviewImage = commentImage;
        ReviewArgs = new SharedReviewArgs(ReviewText, ReviewAuthor, Str(root, "comment_id"), commentUrl);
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

    public StickerItem(ImSticker sticker, bool isFavorite)
    {
        Sticker = sticker;
        _isFavorite = isFavorite;
        Image = MessageRow.ImageOf(sticker.Url);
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

    public ImageSource? Image { get; }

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
/// 右上角账号菜单 →「消息」弹出的右侧面板。会话列表 + 点进去的聊天窗：
/// 历史消息走 imapi get_by_conversation（向上翻页），发送走 /v1/message/send；
/// 表情走官方 emoji/list，表情包走 im/resources/emoticon/trending + 最近/收藏/搜索。
/// </summary>
public sealed partial class MessagesViewModel : INotifyPropertyChanged
{
    private readonly List<ImMessage> _chatMessages = [];
    private readonly Dictionary<string, ImContact> _chatUsers = new(StringComparer.Ordinal);

    /// <summary>自己刚发出去的图片，本地解出来的那一份（按 server id 记）：回执不带可解码地址，重读历史后清掉。</summary>
    private readonly Dictionary<long, ImageSource> _localPhotos = new();

    private bool _isLoading;
    private string _status = string.Empty;

    private ImConversation? _chat;
    private bool _chatOpen;
    private bool _chatLoading;
    private bool _loadingOlder;
    private bool _sending;
    private string _chatStatus = string.Empty;
    private string _sendStatus = string.Empty;
    private long _olderCursor;
    private bool _hasMore;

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
    private readonly ObservableCollection<StickerItem> _stickerItems = [];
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

    public ObservableCollection<ChatMessageRow> ChatRows { get; } = [];

    /// <summary>表情包面板当前这一页的格子（最近/收藏/热门/搜索结果共用）。</summary>
    public ObservableCollection<StickerItem> StickerItems => _stickerItems;

    public string StickerStatus => _stickerStatus;

    public Visibility StickerStatusVisibility =>
        !_stickerLoading && _stickerStatus.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility StickerLoadingVisibility => _stickerLoading ? Visibility.Visible : Visibility.Collapsed;

    public Visibility StickerMoreVisibility =>
        _stickerPane == StickerSource.Search && _searchHasMore && !_stickerLoading ? Visibility.Visible : Visibility.Collapsed;

    public string Status => _status;

    // 居中的转圈只在"还没有东西可摆"时出现：拿"有一发在飞"当判据的话，会话列表早就铺好了，
    // 后台那一发（实测 0.8–4 秒）一在飞，圈就压在就绪的列表中间——现场行是 列表灯=True 列表数=44。
    public Visibility LoadingVisibility =>
        _isLoading && Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility StatusVisibility => !_isLoading && _status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ListVisibility => _chatOpen ? Visibility.Collapsed : Visibility.Visible;

    public Visibility ChatVisibility => _chatOpen ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ChatLoadingVisibility =>
        _chatLoading && ChatRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ChatStatusVisibility =>
        !_chatLoading && _chatStatus.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility OlderVisibility => _hasMore && !_chatLoading ? Visibility.Visible : Visibility.Collapsed;

    public string ChatTitle => _chat?.Title is { Length: > 0 } title ? title : "抖音用户";

    public string ChatInitials => ChatTitle[..1];

    public ImageSource? ChatAvatar => _chat is null ? null : MessageRow.ImageOf(_chat.AvatarUrl);

    public string ChatStatus => _chatStatus;

    public string SendStatus => _sendStatus;

    public Visibility SendStatusVisibility => _sendStatus.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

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
            IReadOnlyList<ImConversation> list =
                await Douyin.Feed.ImConversationsAsync(force: false, CancellationToken.None);
            if (WorkStale(gen, "会话列表", startedAt))
            {
                return;   // finally 照旧把灯关掉，重开时重新拉
            }

            Rows.Clear();
            foreach (ImConversation conversation in list)
            {
                Rows.Add(new MessageRow(conversation));
            }

            _status = Rows.Count == 0 ? "还没有消息" : string.Empty;
        }
        catch (Exception ex)
        {
            _status = "消息读取失败：" + ex.Message;
        }
        finally
        {
            _isLoading = false;
            NotifyState();
        }
    }

    /// <summary>点会话 → 进聊天窗，先拉最新一页（50 条）。</summary>
    public async Task OpenChatAsync(MessageRow row)
    {
        _chat = row.Conversation;
        _chatOpen = true;
        _chatLoading = true;
        _chatStatus = string.Empty;
        _sendStatus = string.Empty;
        _hasMore = false;
        _olderCursor = 0;
        _readReportUs = 0;
        _readReportAt = 0;   // 换会话/重置：第一报别被上一轮的节流压住
        _readUs = 0;
        _readAskAt = 0;      // 同上：新会话的第一问别压着
        _readAvatars = [];
        _readAccounts = [];
        _pendingMessage = null;
        _expandedRecalls.Clear();
        _chatMessages.Clear();
        _chatUsers.Clear();
        ChatRows.Clear();
        NotifyChatState();

        await LoadChatPageAsync(first: true);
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
        if (_chat is not { } chat)
        {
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
        long now = Environment.TickCount64;
        if (now - _readAskAt < PeerReadGapMs)
        {
            return;
        }

        _readAskAt = now;
        IReadOnlyList<ImReadIndex> items;
        try
        {
            items = await Douyin.Feed.ImReadIndicesAsync(chat, CancellationToken.None);
        }
        catch (Exception ex)
        {
            App.Log("MSG 已读位没读回来 · " + ex.Message);
            return;
        }

        if (_chat is null || _chat.Id != chat.Id)
        {
            return;   // 这一发在飞的时候换了会话：作废
        }

        long lastMineSort = LastMineSortUs();
        if (chat.Type == 1)
        {
            _readUs = items.FirstOrDefault(static i => i.Uid != Douyin.Feed.MyUid)?.ReadIndexUs ?? 0;
            ImageSource? avatar = MessageRow.ImageOf(chat.AvatarUrl);
            _readAvatars = [avatar];
            _readAccounts = [(avatar, chat.Title)];
        }
        else
        {
            List<ImReadIndex> readers = items
                .Where(i => i.Uid != Douyin.Feed.MyUid && lastMineSort > 0 && i.ReadIndexUs >= lastMineSort)
                .DistinctBy(static i => i.Uid)
                .ToList();
            _readUs = readers.Count > 0 ? readers.Min(static r => r.ReadIndexUs) : 0;
            (_readAvatars, _readAccounts) = await BuildReadStampAsync(chat, readers);
        }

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
        ImConversation chat, List<ImReadIndex> readers)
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
                    await Douyin.Feed.ImUsersAsync(missing, CancellationToken.None);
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

    /// <summary>就地换掉列表里那一行的会话（只把未读抹平，不重排——重排会把用户正看着的那格掀走）。</summary>
    private void ZeroRowUnread(string conversationId)
    {
        for (int i = 0; i < Rows.Count; i++)
        {
            if (string.Equals(Rows[i].Conversation.Id, conversationId, StringComparison.Ordinal) && Rows[i].Unread > 0)
            {
                Rows[i] = new MessageRow(Rows[i].Conversation with { Unread = 0 });
                return;
            }
        }
    }

    /// <summary>收起聊天窗回会话列表（数据留在 Rows，不重新拉）。</summary>
    public void CloseChat()
    {
        _chat = null;
        _chatOpen = false;
        _pendingMessage = null;
        _expandedRecalls.Clear();
        _chatMessages.Clear();
        _chatUsers.Clear();
        ChatRows.Clear();
        _sendStatus = string.Empty;
        NotifyChatState();
    }

    /// <summary>退出登录 / 面板重开：整块清掉，别把上一个号的消息留在内存里。</summary>
    public void Reset()
    {
        _chat = null;
        _chatOpen = false;
        _chatLoading = false;
        _loadingOlder = false;
        _sending = false;
        _chatStatus = string.Empty;
        _sendStatus = string.Empty;
        _hasMore = false;
        _olderCursor = 0;
        _readReportUs = 0;
        _readReportAt = 0;   // 换会话/重置：第一报别被上一轮的节流压住
        _readUs = 0;
        _readAskAt = 0;      // 同上：新会话的第一问别压着
        _readAvatars = [];
        _readAccounts = [];
        _pendingMessage = null;
        _expandedRecalls.Clear();
        _seenMessages.Clear();
        _seenOrder.Clear();
        _chatMessages.Clear();
        _chatUsers.Clear();
        ChatRows.Clear();
        Rows.Clear();
        _stickerItems.Clear();
        _stickerStatus = string.Empty;
        _stickerPane = StickerSource.Trending;
        _searchKeyword = string.Empty;
        _searchCursor = 0;
        _searchHasMore = false;
        _status = string.Empty;
        _isLoading = false;
        NotifyState();
        NotifyChatState();
        NotifyStickerState();
    }

    /// <summary>向上翻一页更早的消息（往 _chatMessages 头部并，重建时间分隔）。</summary>
    public async Task LoadOlderAsync()
    {
        if (_chat is null || _chatLoading || _loadingOlder || !_hasMore)
        {
            return;
        }

        _loadingOlder = true;
        NotifyChatState();
        try
        {
            ImMessagePage page = await Douyin.Feed.ImMessagesAsync(_chat, _olderCursor, CancellationToken.None);
            foreach (ImMessage message in page.Items)
            {
                Remember(message);
            }

            var known = _chatMessages.Select(KeyOf).ToHashSet(StringComparer.Ordinal);
            foreach (ImMessage message in page.Items)
            {
                if (known.Add(KeyOf(message)))
                {
                    _chatMessages.Add(message);
                }
            }

            _chatMessages.Sort(static (a, b) =>
            {
                long ta = ChatMessageRow.TimeOf(a);
                long tb = ChatMessageRow.TimeOf(b);
                int byTime = ta.CompareTo(tb);
                return byTime != 0 ? byTime : a.Seq.CompareTo(b.Seq);
            });

            Task usersTask = LoadChatUsersAsync(page.Items);
            _olderCursor = page.MinSortUs > 0 ? page.MinSortUs : _olderCursor;
            _hasMore = page.HasMore && page.Items.Count > 0;

            // 气泡里的 [码] 要在建行之前有表情表，否则首开会一直显示字面码。
            // 表是一次运行一份的缓存，取不到就照常出字（不阻塞聊天）；群成员资料与表情表并行取。
            try
            {
                await EnsureEmojisAsync();
            }
            catch
            {
            }

            await usersTask;
            RebuildChatRows();
            _chatStatus = _chatMessages.Count == 0 ? "还没有消息" : string.Empty;
        }
        catch (Exception ex)
        {
            _chatStatus = "更早的消息没读回来：" + ex.Message;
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
        if (_chat is null || _sending || text.Length == 0)
        {
            return false;
        }

        _sending = true;
        _sendStatus = string.Empty;
        string content = Douyin.Feed.ImTextContent(text);
        AppendPending(content, 7);
        NotifyChatState();
        try
        {
            (bool ok, long serverId, string note) =
                await Douyin.Feed.ImSendTextAsync(_chat, text, CancellationToken.None);
            if (!ok)
            {
                SetSendNote(note);
                DropPending();
                return false;
            }

            SettlePending(content, 7, serverId);
            TouchPreview(text);
            return true;
        }
        catch (Exception ex)
        {
            SetSendNote("发送失败：" + ex.Message);
            DropPending();
            return false;
        }
        finally
        {
            _sending = false;
            NotifyChatState();
        }
    }

    /// <summary>发一张表情包（网页版点一下直接发，message_type=5）。同样是先上屏、回执到了再落定。</summary>
    public async Task<bool> SendStickerAsync(ImSticker sticker)
    {
        if (_chat is null || _sending)
        {
            return false;
        }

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
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        try
        {
            (bool ok, long serverId, string note) =
                await Douyin.Feed.ImSendStickerAsync(_chat, sticker, CancellationToken.None);
            if (!ok)
            {
                SetSendNote(note);
                DropPending();
                return false;
            }

            SettlePending(content, 5, serverId);
            TouchPreview("[表情]");
            return true;
        }
        catch (Exception ex)
        {
            SetSendNote("表情发不出去：" + ex.Message);
            DropPending();
            return false;
        }
        finally
        {
            _sending = false;
            NotifyChatState();
        }
    }

    /// <summary>
    /// 发一张图片（本地字节先直传换资源号，再走同一条发送链）。
    /// 成功就把自己那条贴回聊天窗，输入侧的待发图由界面清。
    /// </summary>
    public async Task<bool> SendImageAsync(byte[] data, string fileName)
    {
        if (_chat is null || _sending || data.Length == 0)
        {
            return false;
        }

        _sending = true;
        _sendStatus = string.Empty;
        NotifyChatState();
        try
        {
            (bool ok, long serverId, string note, string content) =
                await Douyin.Feed.ImSendImageAsync(_chat, data, fileName, CancellationToken.None);
            if (!ok)
            {
                _sendStatus = note;
                return false;
            }

            AppendOwn(content, 27, serverId, await DecodeLocalPhotoAsync(data));
            TouchPreview("[图片]");
            return true;
        }
        catch (Exception ex)
        {
            _sendStatus = "图片发不出去：" + ex.Message;
            return false;
        }
        finally
        {
            _sending = false;
            NotifyChatState();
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
            IReadOnlyList<EmojiItem> list = await Douyin.Feed.EmojiListAsync(CancellationToken.None);
            EmojiCatalog.Set(list);
        }
        catch
        {
            // 对表失败：盘上那份照用，下次运行再对
        }
    }

    private static async Task<IReadOnlyList<EmojiItem>> LoadEmojisAsync()
    {
        IReadOnlyList<EmojiItem> list = await Douyin.Feed.EmojiListAsync(CancellationToken.None);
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
            _stickers = await (_stickerTask ??= Douyin.Feed.ImStickersAsync(force: false, CancellationToken.None));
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
            AddStickerCatalog(await Douyin.Feed.ImFavoriteStickersAsync(force: false, CancellationToken.None));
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
            e.Id, e.Name, e.Uri, [e.Url], e.Width, e.Height, e.Animated))];

    /// <summary>「按自己起的名字搜」那一叠：整本命名账本扫一遍，不赌那枚表情此刻有没有摆在某一格里。
    /// 账本记名字时把图址/尺寸一起带走了，所以搜出来直接就能画、能发。</summary>
    private static IReadOnlyList<ImSticker> LocalNamedStickers(string keyword) =>
        [.. ImStickerNameStore.Search(keyword).Select(e => new ImSticker(
            e.Id, e.Name, e.Uri, [e.Url], e.Width, e.Height, e.Animated))];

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
    private readonly Dictionary<string, ImSticker> _stickerByKey = new(StringComparer.Ordinal);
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
                e.Id, e.Name, e.Uri, [e.Url], e.Width, e.Height, e.Animated))]);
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
                    FillStickerItems(LocalRecentStickers(), allFavorite: false);
                    if (_stickerItems.Count == 0)
                    {
                        _stickerStatus = "还没有最近用过的表情包";
                    }

                    break;

                case StickerSource.Favorite:
                    IReadOnlyList<ImSticker> favorites =
                        await Douyin.Feed.ImFavoriteStickersAsync(force: false, CancellationToken.None);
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
                        _stickerStatus = "输入关键词，搜官方表情包或你自己起的名字";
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
            ImStickerPage page = await Douyin.Feed.ImSearchStickersAsync(
                _searchKeyword, _searchCursor, _chat?.Id ?? string.Empty, CancellationToken.None);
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

    /// <summary>右键菜单收藏/取消收藏；成功后就地翻文案，收藏 tab 里取消的当场移出。</summary>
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
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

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

        ImStickerPage page = await Douyin.Feed.ImSearchStickersAsync(
            _searchKeyword, 0, _chat?.Id ?? string.Empty, CancellationToken.None);
        if (seq != _searchSeq)
        {
            return;   // 已经又提交了一发，这一发过时
        }

        AppendStickerItems(page.Items, allFavorite: false);
        _searchCursor = page.NextCursor;
        _searchHasMore = page.HasMore;
        if (_stickerItems.Count == 0)
        {
            _stickerStatus = "没搜到「" + _searchKeyword + "」";
        }
    }

    private void FillStickerItems(IReadOnlyList<ImSticker> list, bool allFavorite)
    {
        _stickerItems.Clear();
        AppendStickerItems(list, allFavorite);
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

    private async Task LoadChatPageAsync(bool first)
    {
        if (_chat is null)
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
            ImMessagePage page = await Douyin.Feed.ImMessagesAsync(chat, before, CancellationToken.None);
            if (WorkStale(gen, first ? "聊天记录首屏" : "翻更早", startedAt))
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
                _chatMessages.AddRange(page.Items);
            }
            else
            {
                var known = _chatMessages.Select(KeyOf).ToHashSet(StringComparer.Ordinal);
                foreach (ImMessage message in page.Items)
                {
                    if (known.Add(KeyOf(message)))
                    {
                        _chatMessages.Add(message);
                    }
                }

                _chatMessages.Sort(static (a, b) => ChatMessageRow.TimeOf(a).CompareTo(ChatMessageRow.TimeOf(b)));
            }

            Task usersTask = LoadChatUsersAsync(page.Items);
            _olderCursor = page.MinSortUs > 0 ? page.MinSortUs : _olderCursor;
            _hasMore = page.HasMore && page.Items.Count > 0;

            // 气泡里的 [码] 要在建行之前有表情表，否则首开会一直显示字面码。
            // 表是一次运行一份的缓存，取不到就照常出字（不阻塞聊天）；群成员资料与表情表并行取。
            try
            {
                await EnsureEmojisAsync();
            }
            catch
            {
            }

            await usersTask;
            RebuildChatRows();
            _chatStatus = _chatMessages.Count == 0 ? "还没有消息，发一条打个招呼吧" : string.Empty;
            _ = MarkChatReadAsync();
        }
        catch (Exception ex)
        {
            _chatStatus = "聊天记录读取失败：" + ex.Message;
        }
        finally
        {
            _chatLoading = false;
            NotifyChatState();
        }
    }

    /// <summary>
    /// 面板开着时的聊天轮询（界面每 2.5 秒叫一次）：拉最新一页，把没见过的消息按 KeyOf 去重追加。
    /// 只往末尾加行、不整表重铺——用户可能正翻着历史，重建会把滚动位置和图片都重来一遍。
    /// 返回是否真有新消息，界面据此决定还要不要继续贴底。
    /// </summary>
    public async Task<bool> PollChatAsync()
    {
        if (_chat is null || _chatLoading || _loadingOlder || _sending || _pollingChat)
        {
            return false;
        }

        ImConversation chat = _chat;
        int gen = _paneGen;
        long startedAt = Environment.TickCount64;
        _pollingChat = true;
        try
        {
            // 游标取"现在 +10ms"（微秒）：拿到的就是最新一页，跟首次打开同一口径
            ImMessagePage page = await Douyin.Feed.ImMessagesAsync(
                chat, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000 + 10_000, CancellationToken.None);
            if (WorkStale(gen, "聊天轮询", startedAt))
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

            var known = _chatMessages.Select(KeyOf).ToHashSet(StringComparer.Ordinal);
            var added = new List<ImMessage>();
            foreach (ImMessage message in page.Items)
            {
                if (known.Add(KeyOf(message)))
                {
                    added.Add(message);
                }
            }

            if (added.Count == 0)
            {
                return false;
            }

            _chatMessages.AddRange(added);
            _ = MarkChatReadAsync();   // 开着聊天窗读到了新消息：顺手报已读（里面自带 3 秒节流）
            _chatMessages.Sort(static (a, b) =>
            {
                long ta = ChatMessageRow.TimeOf(a);
                long tb = ChatMessageRow.TimeOf(b);
                int byTime = ta.CompareTo(tb);
                return byTime != 0 ? byTime : a.Seq.CompareTo(b.Seq);
            });

            await LoadChatUsersAsync(page.Items);

            // 撤回：提示要上屏、原件要下屏，增量拼不出来，整表重铺一次
            if (added.Any(static m => m.Recalled || (m.MessageType == 40001 && m.RecallTargetServerId > 0)))
            {
                RebuildChatRows();
                return true;
            }

            int firstNew = _chatMessages.IndexOf(added[0]);
            if (firstNew < 0 || firstNew != _chatMessages.Count - added.Count)
            {
                // 顺序不是"整段接在末尾"（时钟偏差之类）：退回整表重建，别硬插
                RebuildChatRows();
                return true;
            }

            bool group = _chat.Type == 2;
            long previous = firstNew > 0 ? ChatMessageRow.TimeOf(_chatMessages[firstNew - 1]) : 0;
            string previousSender = firstNew > 0 ? _chatMessages[firstNew - 1].SenderUid : string.Empty;
            for (int i = firstNew; i < _chatMessages.Count; i++)
            {
                ImMessage message = _chatMessages[i];
                ChatRows.Add(CreateRow(message, group, previous, previousSender));
                previous = ChatMessageRow.TimeOf(message);
                previousSender = message.SenderUid;
            }

            // 空会话第一次来消息：把"还没有消息"那层空态收掉
            if (_chatStatus.Length > 0)
            {
                _chatStatus = string.Empty;
                NotifyChatState();
            }

            return true;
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
                await Douyin.Feed.ImConversationsAsync(force: true, CancellationToken.None);
            if (WorkStale(gen, "会话列表轮询", startedAt))
            {
                return;
            }

            if (SameConversations(list))
            {
                return;
            }

            Rows.Clear();
            foreach (ImConversation conversation in list)
            {
                Rows.Add(new MessageRow(conversation));
            }

            _status = Rows.Count == 0 ? "还没有消息" : string.Empty;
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

    /// <summary>开推送长连接（面板打开、已登录时叫一次）。连不上不影响列表/聊天。**UI 线程调用**。</summary>
    public async Task StartPushAsync()
    {
        if (!Douyin.Feed.IsLoggedIn)
        {
            return;
        }

        try
        {
            await Douyin.Feed.StartImPushAsync(CancellationToken.None);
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
    /// 推送来的一条新消息。**必须在 UI 线程上调**（面板那头用 DispatcherQueue 切回来）。
    /// 两条路：正开着的聊天窗往末尾补行；会话列表把摘要/时间改掉并提到最前。
    /// </summary>
    public void OnPushedMessage(ImMessage message)
    {
        Remember(message);
        UpdateRowFromPush(message);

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
                RebuildChatRows();   // 提示插进了中间、或原件那一格压根不在屏幕上：这一下得重铺
            }
            else
            {
                ChatRows.RemoveAt(original);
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
            RebuildChatRows();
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

            if (i == 0)
            {
                Rows[0] = new MessageRow(updated);
                return;
            }

            Rows.RemoveAt(i);
            Rows.Insert(0, new MessageRow(updated));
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
            RebuildChatRows();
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
                fresh.LastTimeMs != current.LastTimeMs || fresh.Unread != current.Unread)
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
        if (_chat is null || _chat.Type != 2)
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

        for (int i = 0; i < wanted.Count; i += 30)
        {
            var batch = wanted.Skip(i).Take(30).ToList();
            try
            {
                IReadOnlyDictionary<string, ImContact> map =
                    await Douyin.Feed.ImUsersAsync(batch, CancellationToken.None);
                foreach ((string sec, ImContact user) in map)
                {
                    _chatUsers[sec] = user;
                }
            }
            catch
            {
                // 拿不到名字就先用群头像/空名字，不挡消息
            }
        }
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
            if (!_hasMore || _chatLoading || _loadingOlder)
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

    private void RebuildChatRows()
    {
        ChatRows.Clear();
        if (_localPhotos.Count > 0)
        {
            // 换会话或重读历史之后，本地那一份就没用了：只还赖在列表里的那几条留着。
            HashSet<long> alive = _chatMessages.Select(static m => m.ServerId).ToHashSet();
            foreach (long stale in _localPhotos.Keys.Where(id => !alive.Contains(id)).ToList())
            {
                _localPhotos.Remove(stale);
            }
        }

        if (_chat is null)
        {
            return;
        }

        HashSet<long> recalled = RecalledServerIds();
        bool group = _chat.Type == 2;
        long previous = 0;
        string previousSender = string.Empty;
        foreach (ImMessage message in _chatMessages)
        {
            if (IsHiddenRow(message, recalled))
            {
                continue;
            }

            ChatRows.Add(CreateRow(message, group, previous, previousSender));
            previous = ChatMessageRow.TimeOf(message);
            previousSender = message.SenderUid;
        }

        ApplyPeerRead();   // 整表重铺会把「已读」章一起冲掉，按手上那个已读位补盖一次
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
        ApplyPeerRead();   // 新贴一条，「已读」章要跟着挪到最后一条自己发的上面
    }

    /// <summary>只重做第 at 格（占位换回执、撤回点开/收回）。续排照它上面那一格算，其余行一个都不碰。</summary>
    private void ReplaceChatRow(int at, ImMessage message)
    {
        bool group = _chat!.Type == 2;
        long previous = at > 0 ? ChatRows[at - 1].SourceTimeMs : 0;
        string previousSender = at > 0 ? ChatRows[at - 1].SourceSenderUid : string.Empty;
        ChatRows[at] = CreateRow(message, group, previous, previousSender);
        ApplyPeerRead();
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
        }
    }

    /// <summary>被撤回原件不再上屏：服务端标了 recalled 的，或撤回提示指名的那些 server id。</summary>
    private HashSet<long> RecalledServerIds()
    {
        var ids = new HashSet<long>();
        foreach (ImMessage message in _chatMessages)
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
    private ChatMessageRow CreateRow(ImMessage message, bool group, long previousTime, string previousSender)
    {
        ImConversation chat = _chat!;
        long time = ChatMessageRow.TimeOf(message);
        bool showTime = previousTime == 0 || time - previousTime >= 5 * 60 * 1000;
        ImContact? sender = null;
        if (group && !message.IsMine && message.SenderSecUid.Length > 0)
        {
            _chatUsers.TryGetValue(message.SenderSecUid, out sender);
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
                && _chatUsers.TryGetValue(message.ReferSenderSecUid, out ImContact? quoteUser))
            {
                quoteSender = quoteUser.DisplayName;
            }
        }

        return new ChatMessageRow(message, chat, sender, showSender, quoteSender,
            _localPhotos.TryGetValue(message.ServerId, out ImageSource? ownPhoto) ? ownPhoto : null,
            sending: ReferenceEquals(message, _pendingMessage),
            recallExpanded: _expandedRecalls.Contains(message.ServerId),
            recallOriginal: RecallOriginalOf(message),
            findSticker: FindStickerByAddress);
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
    private void AppendPending(string content, int messageType)
    {
        if (_chat is null)
        {
            return;
        }

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var pending = new ImMessage(
            _chat.Id, 0, messageType, messageType,
            Douyin.Feed.MyUid, Douyin.Feed.MySecUid, content,
            nowMs, nowMs * 1000, 0, string.Empty, true);
        _pendingMessage = pending;
        _chatMessages.Add(pending);
        AppendChatRow(pending);
    }

    /// <summary>回执到了：把占位那条换成带真 server id 的正式条目（推送已抢先上屏就不再补一条）。</summary>
    private void SettlePending(string content, int messageType, long serverId)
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

        AppendOwn(content, messageType, serverId);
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

    private void AppendOwn(string content, int messageType, long serverId, ImageSource? localPhoto = null)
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
        ImMessage settled = new ImMessage(
            _chat.Id, serverId, messageType, messageType,
            Douyin.Feed.MyUid, Douyin.Feed.MySecUid, content,
            nowMs, nowMs * 1000, 0, string.Empty, true);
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
            RebuildChatRows();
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
                Rows[i] = new MessageRow(updated);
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
        Notify(nameof(StatusVisibility));
        Notify(nameof(ListVisibility));
        Notify(nameof(ChatVisibility));
    }

    private void NotifyChatState()
    {
        Notify(nameof(ListVisibility));
        Notify(nameof(ChatVisibility));
        Notify(nameof(ChatLoadingVisibility));
        Notify(nameof(ChatStatusVisibility));
        Notify(nameof(OlderVisibility));
        Notify(nameof(ChatTitle));
        Notify(nameof(ChatInitials));
        Notify(nameof(ChatAvatar));
        Notify(nameof(ChatStatus));
        Notify(nameof(SendStatus));
        Notify(nameof(SendStatusVisibility));
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
