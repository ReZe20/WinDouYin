namespace WinDouYin.Contracts;

/// <summary>聊天消息唯一顺序：服务端 sort_us 为主，seq/server_id 只做稳定兜底。</summary>
public static class ImMessageOrder
{
    public static IComparer<ImMessage> Comparer { get; } = Comparer<ImMessage>.Create(Compare);

    public static int Compare(ImMessage a, ImMessage b)
    {
        int bySort = a.SortUs.CompareTo(b.SortUs);
        if (bySort != 0)
        {
            return bySort;
        }

        int bySeq = a.Seq.CompareTo(b.Seq);
        if (bySeq != 0)
        {
            return bySeq;
        }

        int byId = a.ServerId.CompareTo(b.ServerId);
        return byId != 0 ? byId : a.TimeMs.CompareTo(b.TimeMs);
    }
}
