using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace WinDouYin.Converters;

/// <summary>
/// 评论点赞/点踩那几枚图标的颜色：没点过一律三级文字色。
/// 2026-11-14 按用户要求，点赞那颗心的实心填充改成红色（抖音红 #FE2C55，与弹幕列表那枚红心同色）；
/// 由 XAML 的 <c>ConverterParameter=Red</c> 指定。点踩那颗碎心不传参数，仍走系统强调色——
/// 共用一个转换器，别改一处把另一颗的颜色也带走。
/// </summary>
public sealed partial class CommentLikeBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush LikeRed = new(Color.FromArgb(0xFF, 0xFE, 0x2C, 0x55));

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        bool on = value is true;
        if (on && parameter is string mode && mode == "Red")
            return LikeRed;

        string key = on ? "AccentTextFillColorPrimaryBrush" : "TextFillColorTertiaryBrush";
        return Application.Current.Resources[key] as Brush
            ?? new SolidColorBrush(on ? Microsoft.UI.Colors.Red : Microsoft.UI.Colors.Gray);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new System.NotSupportedException();
}
