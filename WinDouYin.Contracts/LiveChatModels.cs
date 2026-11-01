namespace WinDouYin.Contracts;

/// <summary>
/// 直播间聊天那一栏里的一行是什么。官方页面把聊天、进场提示、礼物播报、点赞混在同一列里，
/// 这里按形状分四类：正文说话、有人进场、礼物播报、点赞播报；另有两种不占列表的：
/// 在线人数播报（拿去更新顶栏）与公告。
/// </summary>
public enum LiveChatKind
{
    /// <summary>观众说的一句话，<see cref="LiveChatItem.Text"/> 是正文。</summary>
    Chat,

    /// <summary>有人进场（<c>WebcastMemberMessage</c>）：界面自己拼「xx 来了」，正文为空。</summary>
    Join,

    /// <summary>在线人数播报（<c>WebcastRoomStatsMessage</c>）：<see cref="LiveChatItem.Count"/> 是数字，
    /// <see cref="LiveChatItem.Text"/> 是服务端给的展示文案（"10万+在线观众"），两枚都留着由界面挑。</summary>
    Stats,

    /// <summary>直播间公告/开场提示（<c>WebcastRoomMessage</c>），正文在 <see cref="LiveChatItem.Text"/>。</summary>
    Notice,

    /// <summary>礼物播报（<c>WebcastGiftMessage</c>）：<see cref="LiveChatItem.Text"/> 是服务端给的那句
    /// 「昵称:送给主播 4个人气票」，<see cref="LiveChatItem.Count"/> 是这一手的数量。</summary>
    Gift,

    /// <summary>点赞播报（<c>WebcastLikeMessage</c>）：<see cref="LiveChatItem.Count"/> 是这一次点了几下，
    /// <see cref="LiveChatItem.Total"/> 是整场的累计值（官方右栏那枚心形数字）。</summary>
    Like,
}

/// <summary>
/// 一条直播聊天。字段是网页端 protobuf 里那几格直译过来的：
/// 用户（昵称/数字 uid/sec_uid/头像）与正文分开带着，界面要显示头像或跳主页都有得用。
/// <see cref="TimeSeconds"/> 是服务端给的消息时刻（秒），0 表示这条没带。
/// <see cref="Total"/> 只有点赞用得到（累计总数），其余是 0。
/// </summary>
public sealed record LiveChatItem(
    LiveChatKind Kind, long MsgId, long TimeSeconds,
    string UserId, string UserSecId, string UserName, string AvatarUrl,
    string Text, int Count, int Total = 0);

/// <summary>
/// 一次长轮询的回执。<see cref="Cursor"/> 与 <see cref="InternalExt"/> 必须原样回传给下一发——
/// 少了游标会重复下发，少了扩展串会断流。<see cref="FetchIntervalMs"/> 是服务端建议的间隔。
/// <see cref="ViewerCount"/>/<see cref="ViewerText"/> 是这一发里人数播报带回来的最新值（没有就是 0/空串）。
/// </summary>
public sealed record LiveChatFrame(
    IReadOnlyList<LiveChatItem> Items, string Cursor, string InternalExt,
    int FetchIntervalMs, int ViewerCount, string ViewerText, string Note);
