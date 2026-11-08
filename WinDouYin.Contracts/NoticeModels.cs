namespace WinDouYin.Contracts;

/// <summary>
/// 通知行里那个人（动作发起者；合并通知取第一位）。<see cref="FollowStatus"/> 是"我对他"的关注状态
/// （粉丝通知的「回关」按钮按它判），<see cref="FollowerStatus"/> 是"他对我"。
/// </summary>
public sealed record NoticeUser(
    string Uid, string SecUid, string Nickname, string AvatarUrl,
    int FollowStatus = 0, int FollowerStatus = 0);

/// <summary>
/// 一条互动通知。字段按官网 Cell 的取数口径来：<see cref="ActionText"/> 已含合并前缀
/// （「等12人赞了你的作品」），<see cref="ContentText"/> 只给评论/@ 的正文，<see cref="CoverUrl"/> 是行右侧
/// 那枚 48 见方的作品封面（粉丝/回关没有）。
/// <see cref="CommentId"/> 只有 @我的（type 45）给：回包 <c>schema_url</c> 里的 <c>cid</c>，
/// 也就是"在哪条评论里提到了我"，点通知时拿它把那条评论摆进评论区。
/// </summary>
public sealed record NoticeItem(
    string Nid,
    int Type,
    long CreateTimeSec,
    bool HasRead,
    NoticeUser User,
    string ActionText,
    string ContentText,
    string LabelText,
    string AwemeId,
    string CoverUrl,
    string CommentId = "");

/// <summary>通知列表一页。续页把 <see cref="NextMaxTime"/> 当下一发的 max_time。</summary>
public sealed record NoticePage(
    IReadOnlyList<NoticeItem> Items, long NextMaxTime, bool HasMore, int StatusCode, string Note);

/// <summary>一个互动分组（2=评论 3=赞 401=粉丝 601=@ 700=弹幕赞 924/960/961=聚合档）的未读数。</summary>
public sealed record NoticeGroupCount(int Group, int Count, int DotCount);

/// <summary>
/// 通知未读数。官网徽标只累加"分类"分组（2 评论 / 3 赞 / 401 粉丝 / 601 @ / 700 弹幕赞）；
/// 960/961 是聚合档（全部消息 / 全部含推荐），加了会把同一批消息算两遍。全零就是没未读。
/// </summary>
public sealed record NoticeUnread(IReadOnlyList<NoticeGroupCount> Groups, int StatusCode)
{
    private static readonly int[] CategoryGroups = [2, 3, 401, 601, 700];

    public int Total
    {
        get
        {
            int total = 0;
            foreach (NoticeGroupCount g in Groups)
            {
                if (Array.IndexOf(CategoryGroups, g.Group) >= 0)
                {
                    total += g.Count;
                }
            }

            return total;
        }
    }
}