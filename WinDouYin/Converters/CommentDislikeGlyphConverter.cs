using Microsoft.UI.Xaml.Data;

namespace WinDouYin.Converters;

/// <summary>
/// 评论/回复那颗倒拇指：没踩过是空心（U+E8E0），踩过是实心（U+F3C0）。
/// 码位 2026-10-27 从本机 Segoe Fluent Icons 实渲染确认（EB55/EB56 是麦克风那对，别用）。
/// 颜色沿用 <see cref="CommentLikeBrushConverter"/>——两态同一套规则：选中=强调色，没选=三级文字色。
/// </summary>
public sealed partial class CommentDislikeGlyphConverter : IValueConverter
{
    /// <summary>空心倒拇指（没踩过）。</summary>
    public const string OutlineGlyph = "\uE8E0";

    /// <summary>实心倒拇指（踩过）。</summary>
    public const string SolidGlyph = "\uF3C0";

    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ? SolidGlyph : OutlineGlyph;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new System.NotSupportedException();
}
