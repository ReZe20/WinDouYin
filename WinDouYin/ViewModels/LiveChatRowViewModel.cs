using WinDouYin.Contracts;

namespace WinDouYin.ViewModels;

/// <summary>
/// 直播观看页右侧聊天栏的一行。取数层给的是一枚 <see cref="LiveChatItem"/>（昵称/正文分开），
/// 这里把它们拆成两截：<see cref="UserName"/>（界面用主题色的 HyperlinkButton 摆，悬停出用户卡片）
/// 与 <see cref="Body"/>（昵称之后剩下的那半句，交给 EmojiText 把表情码换成图）。
///
/// 拆两截的理由：只有名字可点、正文不可点，同时又不能让正文的折行缩进到名字右边——
/// 所以两截都排在同一个段落里（见 Controls/EmojiText 的 Prefix 附加属性）：
/// 界面那侧拿到名字就建按钮挂在行首，拿到正文就照常排字。
///
/// 颜色不在这里定：<see cref="Kind"/> 交给 XAML 的模板选择器，正文绑
/// <c>TextFillColorPrimary/Secondary/TertiaryBrush</c> 与 <c>AccentTextFillColorPrimaryBrush</c>；
/// 名字那枚 HyperlinkButton 自己就是主题强调色（系统样式给的），也不在 ViewModel 里写死颜色。
/// </summary>
public sealed class LiveChatRow
{
    public LiveChatRow(LiveChatItem item)
    {
        Kind = item.Kind;
        MsgId = item.MsgId;
        SecUid = item.UserSecId;
        UserName = item.UserName;
        AvatarUrl = item.AvatarUrl;
        CanOpenUser = item.UserName.Length > 0 && item.UserSecId.Length > 0;

        // 有名字可摆（昵称 + sec_uid 都在）时，正文只留名字之后那半句；
        // 摆不出来（比如某条报文缺 sec_uid）就整句照旧拼出来——别让"：正文"这种半截话上屏。
        Body = item.Kind switch
        {
            LiveChatKind.Join => CanOpenUser
                ? " " + Strings.Get("Live_JoinSuffix")
                : string.Format(Strings.Get("Live_Join"), item.UserName),

            LiveChatKind.Notice => item.Text,

            LiveChatKind.Gift => GiftBody(item),

            LiveChatKind.Like => LikeBody(item),

            _ => CanOpenUser ? "：" + item.Text
                : (item.UserName.Length > 0 ? item.UserName + "：" + item.Text : item.Text),
        };
    }

    /// <summary>
    /// 礼物那半句：服务端给的是「昵称:送给主播 N 个人气票」，把开头的昵称摘掉——
    /// 名字只该出现一次（在行首那枚按钮上）。摘不出来（格式变了）就整句当正文。
    /// </summary>
    private string GiftBody(LiveChatItem item)
    {
        if (item.Text.Length == 0)
        {
            return CanOpenUser
                ? " " + Strings.Get("Live_GiftSuffix")
                : string.Format(Strings.Get("Live_GiftFallback"), item.UserName);
        }

        if (CanOpenUser && item.Text.StartsWith(item.UserName, StringComparison.Ordinal))
        {
            string rest = item.Text[item.UserName.Length..].TrimStart(':', '：', ' ');
            if (rest.Length > 0)
            {
                return "：" + rest;
            }
        }

        return CanOpenUser ? " " + item.Text : item.Text;
    }

    private string LikeBody(LiveChatItem item)
    {
        if (!CanOpenUser)
        {
            return item.Count > 1
                ? string.Format(Strings.Get("Live_LikeMany"), item.UserName, item.Count)
                : string.Format(Strings.Get("Live_LikeOne"), item.UserName);
        }

        return item.Count > 1
            ? " " + string.Format(Strings.Get("Live_LikeManySuffix"), item.Count)
            : " " + Strings.Get("Live_LikeOneSuffix");
    }

    /// <summary>这一行的类型：模板选择器照它挑「正常 / 安静 / 次要 / 强调」四种模板。</summary>
    public LiveChatKind Kind { get; }

    public long MsgId { get; }

    /// <summary>
    /// 说话那位的 sec_uid：点名字去他的主页（官方的 user/profile/other 只认 sec_user_id，
    /// 数字 uid 进不去）。公告这类没有用户的行走空串，界面那侧也就不摆可点的名字。
    /// </summary>
    public string SecUid { get; }

    public string UserName { get; }

    /// <summary>头像地址：悬停卡片上那枚 PersonPicture 用它（取不到就用昵称首字垫着）。</summary>
    public string AvatarUrl { get; }

    /// <summary>昵称之后那半句（进场＝" 来了"、说话＝"：正文"、公告＝整句）。表情码照旧交给 EmojiText。</summary>
    public string Body { get; }

    /// <summary>能不能点：要有昵称，也要有 sec_uid（缺一样就只当普通文字看）。</summary>
    public bool CanOpenUser { get; }

    /// <summary>悬停提示与无障碍名：名字点下去是去哪儿。</summary>
    public string OpenTip => UserName.Length > 0 ? string.Format(Strings.Get("UserCard_OpenProfile"), UserName) : string.Empty;
}
