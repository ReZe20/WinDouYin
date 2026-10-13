using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace WinDouYin.Converters;

/// <summary>x:Bind 不会自己把 bool 翻成 Visibility，而 VM 也不该直接吐 Visibility，所以中间就这一层。</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        value is Visibility.Visible;
}
