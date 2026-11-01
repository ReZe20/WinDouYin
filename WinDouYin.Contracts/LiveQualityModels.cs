namespace WinDouYin.Contracts;

/// <summary>
/// 直播间的一档清晰度：<see cref="Key"/> 是网页端 <c>stream_url.hls_pull_url_map</c> 的键
/// （<c>FULL_HD1 / HD1 / SD1 / SD2</c>），<see cref="Label"/> 是菜单上写的中文，
/// <see cref="Url"/> 是直接能喂播放器的 HLS。菜单按服务端给的顺序摆，默认档由 Room 那边标出来。
/// </summary>
public sealed record LiveQuality(string Key, string Label, string Url);
