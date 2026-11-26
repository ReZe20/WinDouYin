using WinDouYin.Mpv;

namespace WinDouYin.Controls;

/// <summary>
/// 「这一帧属于当前装载的文件吗」的唯一判据。
///
/// `loadfile replace` 会先换播放列表、再异步拆掉旧视频；旧源虽然已经不在列表里，
/// GL 那边仍可能重绘上一帧并 Present。三个条件一起才认：列表里那一条正在播
/// （不是 -1）、首次 playback-restart 已完成（`seeking=no`）、并且真的解出了视频帧
/// （纯音频文件不会有 `video-frame-info`）。
///
/// 出画口与后台扫描器共用同一套判据——两处各写一份，迟早会一边改了另一边没改，
/// 然后表现为「偶尔抓到上一条的画面」这种最难查的形态。
/// </summary>
internal static class MpvFrameGate
{
    internal static bool IsCurrentFileReady(MpvClient client)
    {
        string? playing = client.GetPropertyString("playlist-playing-pos");
        return playing is not (null or "-1")
            && playing == client.GetPropertyString("playlist-current-pos")
            && client.GetPropertyString("seeking") == "no"
            && client.GetPropertyString("video-frame-info/interlaced") is not null;
    }
}
