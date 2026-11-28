using Microsoft.UI.Xaml.Data;

namespace WinDouYin.Converters;

/// <summary>bool 取反。直连/代理二选一里，"直连"那颗绑同一个布尔的反值。</summary>
public sealed partial class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is bool b ? !b : value;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        value is bool b ? !b : value;
}
