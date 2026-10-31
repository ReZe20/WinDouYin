using Microsoft.UI.Xaml.Data;

namespace WinDouYin.Converters;

/// <summary>
/// 音量图标：静音一枚，有声按音量从小到大分小/中/大三枚。
/// VM 只吐"音量是多少"这一个数，具体用哪个图标是视图的事，中间就这一层（跟 BoolToVisibility 一个道理）。
/// </summary>
public sealed partial class VolumeGlyphConverter : IValueConverter
{
    /// <summary>静音字形（用户 2026-10-14 点名用这枚）。</summary>
    public const string MuteGlyph = "\uE74F";

    /// <summary>音量小 / 中 / 大（用户 2026-10-31 点名这三枚，按 1-33 / 34-66 / 67-100 分档）。</summary>
    public const string LowGlyph = "\uE993";
    public const string MediumGlyph = "\uE994";
    public const string HighGlyph = "\uE995";

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        int volume = System.Convert.ToInt32(value);
        return volume <= 0 ? MuteGlyph
            : volume <= 33 ? LowGlyph
            : volume <= 66 ? MediumGlyph
            : HighGlyph;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new System.NotSupportedException();
}
