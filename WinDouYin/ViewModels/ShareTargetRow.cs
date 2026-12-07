using Microsoft.UI.Xaml.Media;
using WinDouYin.Contracts;

namespace WinDouYin.ViewModels;

/// <summary>分享面板里的一个可发送会话（或官方名单里还没聊过天的互关好友）：头像/名字摊平好给 x:Bind 直接吃。</summary>
public sealed class ShareTargetRow
{
    public ShareTargetRow(ImConversation conversation)
    {
        Conversation = conversation;
        Uid = conversation.PeerUid;
        SecUid = conversation.PeerSecUid;
        UserShortId = 0;
        Name = conversation.Title.Length > 0 ? conversation.Title : "抖音用户";
        Initials = Name[..1];
        Avatar = MessageRow.ImageOf(conversation.AvatarUrl);
    }

    /// <summary>官方分享名单里的好友：还没有会话，点行时才换临时会话（get_info_list）。</summary>
    public ShareTargetRow(ImShareFriend friend)
    {
        Conversation = null;
        Uid = friend.Uid;
        SecUid = friend.SecUid;
        UserShortId = friend.UserShortId;
        Name = friend.DisplayName.Length > 0 ? friend.DisplayName : "抖音用户";
        Initials = Name[..1];
        Avatar = MessageRow.ImageOf(friend.AvatarUrl);
    }

    /// <summary>已有会话 + 官方名单好友：显示名用备注名，发送用现成 ticket。</summary>
    public ShareTargetRow(ImShareFriend friend, ImConversation conversation)
    {
        Conversation = conversation;
        Uid = friend.Uid.Length > 0 ? friend.Uid : conversation.PeerUid;
        SecUid = friend.SecUid.Length > 0 ? friend.SecUid : conversation.PeerSecUid;
        UserShortId = friend.UserShortId;
        Name = friend.DisplayName.Length > 0 ? friend.DisplayName : "抖音用户";
        Initials = Name[..1];
        Avatar = MessageRow.ImageOf(friend.AvatarUrl.Length > 0 ? friend.AvatarUrl : conversation.AvatarUrl);
    }

    /// <summary>已有会话那一档；还没聊过天的人这格为空。</summary>
    public ImConversation? Conversation { get; }

    public string Uid { get; }

    public string SecUid { get; }

    public long UserShortId { get; }

    public string Name { get; }

    public string Initials { get; }

    public ImageSource? Avatar { get; }
}

/// <summary>
/// 官方面板的数据拼法（2026-12-06 从现役前端 bundle 逐字对出）：
/// ① <c>shareConversationInfoList = mix_recent_share_users + sorted_info</c>，是“最近分享/最近聊过”的那一档；
/// ② <c>followList = followings</c> 按 <c>follow_status</c> 重排：2（互关）→1（我关注）→其余；
/// ③ 最终列表 = ① + ②，按 uid 去重（群用会话 id），并过滤 <c>remove_share_panel_info</c>。
/// 注意 sorted_info 的 <c>conv_type</c> 是 0/1（0=人、1=群），与 mix 的 1/2 相反——一律以“有没有 sec_uid”判人/群。
/// </summary>
public static class SharePanelComposer
{
    /// <summary>面板要补资料的 sec_uid（好友 + 最近分享里的人 + sorted_info 里的人）。</summary>
    public static IReadOnlyList<string> WantedSecUids(ImSharePanel panel)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (ImShareFriend friend in panel.Friends)
        {
            Add(friend.SecUid);
        }

        foreach (ImSharePanelTarget target in panel.Recent)
        {
            Add(target.SecUid);
        }

        foreach (ImSharePanelTarget target in panel.Sorted)
        {
            Add(target.SecUid);
        }

        return [.. set];

        void Add(string secUid)
        {
            if (secUid.Length > 0)
            {
                set.Add(secUid);
            }
        }
    }

    /// <summary>按官网口径把一发 spotlight/relation 拼成可发送行。</summary>
    public static IReadOnlyList<ShareTargetRow> Build(
        ImSharePanel panel,
        IReadOnlyList<ImConversation> conversations,
        IReadOnlyDictionary<string, ImContact> contacts)
    {
        var convById = new Dictionary<string, ImConversation>(StringComparer.Ordinal);
        var convByPeer = new Dictionary<string, ImConversation>(StringComparer.Ordinal);
        foreach (ImConversation conversation in conversations)
        {
            if (conversation.Id.Length > 0)
            {
                convById.TryAdd(conversation.Id, conversation);
            }

            if (conversation.ShortId != 0)
            {
                convById.TryAdd(conversation.ShortId.ToString(), conversation);
            }

            if (conversation.PeerSecUid.Length > 0)
            {
                convByPeer.TryAdd(conversation.PeerSecUid, conversation);
            }

            if (conversation.PeerUid.Length > 0)
            {
                convByPeer.TryAdd(conversation.PeerUid, conversation);
            }

            // init 包里 PeerUid/PeerSecUid 经常是空的，但 1:1 会话 id 本身就是 0:1:<我>:<对端>，
            // 从 id 补回对端 uid，别让已有会话被当成“没聊过天”。
            string[] parts = conversation.Id.Split(':');
            if (parts.Length == 4 && parts[0] == "0" && parts[1] == "1")
            {
                if (parts[2].Length > 0)
                {
                    convByPeer.TryAdd(parts[2], conversation);
                }

                if (parts[3].Length > 0)
                {
                    convByPeer.TryAdd(parts[3], conversation);
                }
            }
        }

        var friendBySec = new Dictionary<string, ImShareFriend>(StringComparer.Ordinal);
        foreach (ImShareFriend friend in panel.Friends)
        {
            if (friend.SecUid.Length > 0)
            {
                friendBySec[friend.SecUid] = friend;
            }
        }

        foreach ((string secUid, ImContact contact) in contacts)
        {
            if (secUid.Length == 0)
            {
                continue;
            }

            friendBySec.TryGetValue(secUid, out ImShareFriend? old);
            friendBySec[secUid] = new ImShareFriend(
                contact.Uid.Length > 0 ? contact.Uid : old?.Uid ?? string.Empty,
                secUid,
                old is { Nickname.Length: > 0 } ? old.Nickname : contact.Nickname,
                contact.RemarkName.Length > 0 ? contact.RemarkName : old?.RemarkName ?? string.Empty,
                contact.AvatarUrl.Length > 0 ? contact.AvatarUrl : old?.AvatarUrl ?? string.Empty,
                old?.UserShortId is > 0 ? old.UserShortId : contact.UserShortId,
                old?.FollowStatus is > 0 ? old.FollowStatus : contact.FollowStatus);
        }

        var removed = new HashSet<string>(StringComparer.Ordinal);
        foreach (ImSharePanelTarget target in panel.Removed)
        {
            if (target.ConvId.Length > 0)
            {
                removed.Add(target.ConvId);
            }

            if (target.SecUid.Length > 0)
            {
                removed.Add(target.SecUid);
            }

        }

        var rows = new List<ShareTargetRow>();
        var used = new HashSet<string>(StringComparer.Ordinal);

        void AddTarget(ImSharePanelTarget target)
        {
            string key = target.SecUid.Length > 0 ? target.SecUid : target.ConvId;
            if (key.Length == 0 || removed.Contains(key) || !used.Add((target.ConvType == 2 ? "g:" : "u:") + key))
            {
                return;
            }

            if (target.ConvType == 2)
            {
                if (convById.TryGetValue(target.ConvId, out ImConversation? group) && group.Type == 2)
                {
                    rows.Add(new ShareTargetRow(group));
                }

                return;
            }

            if (target.SecUid.Length == 0)
            {
                return;
            }

            if (friendBySec.TryGetValue(target.SecUid, out ImShareFriend? friend))
            {
                rows.Add(RowOf(friend));
            }
        }

        // ① 最近分享 + sorted_info：官网先铺这一档，顺序原样保留（服务端 mix 本身就是倒序，不要本地再排）。
        foreach (ImSharePanelTarget target in panel.Recent)
        {
            AddTarget(target);
        }

        foreach (ImSharePanelTarget target in panel.Sorted)
        {
            AddTarget(target);
        }

        // ② followings 按官网的 follow_status 档位重排：互关 → 我关注 → 其余。
        foreach (ImShareFriend friend in panel.Friends
            .OrderBy(static f => f.FollowStatus == 2 ? 0 : f.FollowStatus == 1 ? 1 : 2))
        {
            string key = friend.SecUid.Length > 0 ? friend.SecUid : friend.Uid;
            if (key.Length == 0
                || (friend.Uid != "0" && removed.Contains(key))
                || !used.Add("u:" + key))
            {
                continue;
            }

            rows.Add(RowOf(friend));
        }

        return rows;

        ShareTargetRow RowOf(ImShareFriend friend)
        {
            ImConversation? conversation = null;
            if (friend.SecUid.Length > 0)
            {
                convByPeer.TryGetValue(friend.SecUid, out conversation);
            }

            if (conversation is null && friend.Uid.Length > 0)
            {
                convByPeer.TryGetValue(friend.Uid, out conversation);
            }

            return conversation is not null
                ? new ShareTargetRow(friend, conversation)
                : new ShareTargetRow(friend);
        }
    }
}
