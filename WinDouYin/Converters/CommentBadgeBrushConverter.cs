using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace WinDouYin.Converters;

/// <summary>
/// 评论身份标识的配色：作者（label_type=1）走系统强调色，其余（作者赞过 type=20、互相关注 type=8）
/// 走次级文字色。都不写死色值，明暗主题与用户自选强调色自动跟随。
/// </summary>
public sealed partial class CommentBadgeBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        bool accent = value is int t && t == 1;
        string key = accent ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush";
        return Application.Current.Resources[key] as Brush
            ?? new SolidColorBrush(accent ? Microsoft.UI.Colors.CornflowerBlue : Microsoft.UI.Colors.Gray);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new System.NotSupportedException();
}
