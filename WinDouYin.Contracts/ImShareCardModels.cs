namespace WinDouYin.Contracts;

/// <summary>
/// 聊天里一张分享卡对应作品的可用性。官网 openIM 打开会话后按会话 short id 批量查
/// <c>multi/aweme/detail</c>（<c>origin_type=chat&amp;request_source=3</c>）：
/// <see cref="Filtered"/> = filter_list 命中的那一条（<see cref="FilterReason"/> 是 1..10 原值）；
/// 否则 <see cref="DetailCode"/> 是官网从 detail.status/author 折算出的同一套原因码
/// （20/30/40/50/60/70/80/90/100，0 = 有效）。<see cref="Valid"/>=false 时展示相应提示。
/// </summary>
public sealed record ImShareCardState(
    string AwemeId, bool Valid, bool Filtered, int FilterReason, int DetailCode, bool Article = false);
