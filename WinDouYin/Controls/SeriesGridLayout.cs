using WinDouYin.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace WinDouYin.Controls;

/// <summary>
/// 短剧网格：与 <see cref="FeaturedGridLayout"/> 同一套排法（自己排、不虚拟化、列距行距固定、
/// 卡高由列宽反推），区别只有两处：
/// <list type="bullet">
/// <item>画面是**竖版海报 2:3**（实测 <c>cover_url.url_list[0]</c> 取回来就是 640×960），不是精选那档 16:9；</item>
/// <item>没有大卡带：官方短剧页是一片等宽海报宫格，首屏不抬第一枚。</item>
/// </list>
/// 列数不写死档位，按「一枚最窄 200」均分（精选是 310，海报卡本来就窄）：
/// 150% DPI、窗口内容宽约 900 DIP 时是 4 列（格宽约 210、卡高约 397），
/// 两行装得下视口，悬停浮卡撑开那一截也不会顶到窗口下沿被裁。
/// 信息块仍用精选那档 <see cref="InfoHeight"/>＝82（上留白 8 + 标题两行 40 + 间距 4 + 副行 20 + 下留白 10），
/// 两页的卡面节奏因此是对齐的。封面内缩 4：卡外圆角 8、封面圆角 4，两圈同心。
/// </summary>
public sealed partial class SeriesGridLayout : NonVirtualizingLayout
{
    public const double MinItemWidth = 200;
    public const double ColumnGap = 16;
    public const double RowGap = 24;
    public const int MaxColumns = 6;

    /// <summary>封面距卡片外沿的内缩；外圆角 8 减它就是封面圆角 4。</summary>
    public const double MediaInset = 4;

    public const double InfoHeight = 82;

    /// <summary>海报的宽高比：实测回包封面 640×960。</summary>
    public const double PosterRatio = 960.0 / 640.0;

    public static int ColumnsFor(double width) =>
        Math.Clamp((int)Math.Floor((width + ColumnGap) / (MinItemWidth + ColumnGap)), 1, MaxColumns);

    protected override Size MeasureOverride(NonVirtualizingLayoutContext context, Size availableSize)
    {
        double width = double.IsFinite(availableSize.Width) && availableSize.Width > 0
            ? availableSize.Width
            : MinItemWidth;
        (int columns, double cellWidth, double cardHeight) = Metrics(width);

        IReadOnlyList<UIElement> children = context.Children;
        for (int i = 0; i < children.Count; i++)
        {
            children[i].Measure(new Size(cellWidth, cardHeight));
        }

        return new Size(width, HeightFor(children.Count, width));
    }

    protected override Size ArrangeOverride(NonVirtualizingLayoutContext context, Size finalSize)
    {
        double width = finalSize.Width;
        (int columns, double cellWidth, double cardHeight) = Metrics(width);
        IReadOnlyList<UIElement> children = context.Children;
        if (children.Count == 0)
        {
            return finalSize;
        }

        for (int i = 0; i < children.Count; i++)
        {
            int row = i / columns;
            int column = i % columns;
            children[i].Arrange(new Rect(
                column * (cellWidth + ColumnGap),
                row * (cardHeight + RowGap),
                cellWidth,
                cardHeight));
        }

        return finalSize;
    }

    private static (int Columns, double CellWidth, double CardHeight) Metrics(double width)
    {
        int columns = ColumnsFor(width);
        double cellWidth = Math.Max(1, (width - (columns - 1) * ColumnGap) / columns);
        double mediaWidth = Math.Max(1, cellWidth - 2 * MediaInset);
        double cardHeight = mediaWidth * PosterRatio + MediaInset + InfoHeight;
        return (columns, cellWidth, cardHeight);
    }

    /// <summary>给定格数与内容宽，这套布局要占多高。骨架屏按视口补格数时用它，免得整行加出一截滚动条。</summary>
    public static double HeightFor(int count, double width)
    {
        if (count <= 0)
        {
            return 0;
        }

        (int columns, _, double cardHeight) = Metrics(width);
        int rows = (count + columns - 1) / columns;
        return rows * cardHeight + (rows - 1) * RowGap;
    }
}
