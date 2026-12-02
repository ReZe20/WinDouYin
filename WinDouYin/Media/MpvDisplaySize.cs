using System.Globalization;
using WinDouYin.Mpv;

namespace WinDouYin;

/// <summary>
/// 读 mpv 的 dwidth/dheight（应用 video-crop 后的显示尺寸）。
/// WinDouYin.Mpv 包暴露的是只读快照，dwidth/dheight 没进快照；播放链在 UI 线程按需读属性即可。
/// </summary>
internal static class MpvDisplaySize
{
    public static (int Width, int Height) Read(MpvClient? client, int fallbackWidth, int fallbackHeight)
    {
        if (client is null)
        {
            return (fallbackWidth, fallbackHeight);
        }

        try
        {
            int width = Parse(client.GetPropertyString("dwidth"), fallbackWidth);
            int height = Parse(client.GetPropertyString("dheight"), fallbackHeight);
            return (width, height);
        }
        catch
        {
            return (fallbackWidth, fallbackHeight);
        }
    }

    private static int Parse(string? text, int fallback) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value > 0
            ? value
            : fallback;
}
