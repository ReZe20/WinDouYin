using Microsoft.UI.Xaml.Data;

namespace WinDouYin.Converters;

/// <summary>
/// 评论/回复那颗「踩」：2026-11-14 按用户要求统一改成 U+EA92（Segoe Fluent Icons 的
/// HeartBroken，碎心），不再用倒拇指那对 U+E8E0 / U+F3C0。
/// 碎心没有配套的空心/实心码位，两态同形；踩没踩过由
/// <see cref="CommentLikeBrushConverter"/> 的颜色区分。
/// </summary>
public sealed partial class CommentDislikeGlyphConverter : IValueConverter
{
    /// <summary>碎心（U+EA92）。</summary>
    public const string BrokenHeartGlyph = "\uEA92";

    public object Convert(object value, Type targetType, object parameter, string language) =>
        BrokenHeartGlyph;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new System.NotSupportedException();
}
