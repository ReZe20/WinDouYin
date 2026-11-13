using Microsoft.UI.Xaml.Data;

namespace WinDouYin.Converters;

/// <summary>
/// 「默认播放画质」那颗滑杆的拇指气泡：Slider 默认把原始 Value 摆进气泡（0 … 4 的下标），
/// 这里按 <see cref="QualityTiers"/> 翻成档名（"自动" / "1080P"）——与卡面那行字同一个出处。
/// <c>Slider.ThumbToolTipValueConverter</c> 不是依赖属性，XAML 里设不了，所以由页面后台挂上
/// （与播放条那几枚滑杆同一做法，见 <c>MfStageControl</c> 的 <c>SecondsToolTipConverter</c>）。
/// </summary>
public sealed partial class QualityTierToolTipConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        QualityTiers.LabelAt(System.Convert.ToDouble(value));

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}
