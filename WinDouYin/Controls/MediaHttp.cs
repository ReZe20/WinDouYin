namespace WinDouYin.Controls;

/// <summary>
/// 抖音 CDN 请求头口径。与 <c>WinDouYin.Douyin/Native/DouyinClient.cs</c> 的两枚常量逐字一致：
/// 那个类在另一个程序集里是 internal，取不到。抖音 CDN 裸 UA 一律 403，
/// 那边改了这里要跟着改，否则取数还通、播放会 403。
///
/// 原名 VlcRuntime（libVLC 实例的单例宿主）；VLC 清退后只剩这两枚常量，落在播放层共用的这里。
/// </summary>
internal static class MediaHttp
{
    internal const string Origin = "https://www.douyin.com/";
    internal const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/154.0.0.0 Safari/537.36 Edg/154.0.0.0";
}