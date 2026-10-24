#if HAS_UNO
using System;
using System.Collections.Generic;
using Windows.Foundation;
using Microsoft.UI.Xaml.Controls;

namespace WinDouYin.Controls;

/// <summary>
/// 搜索历史胶囊那条换行布局的 Skia 档：Uno 的 LinedFlowLayout 只有形状——构造函数是记日志的空转桩，
/// 摆上去等于什么都不排（运行时程序集元数据实测），所以这一档自己算换行：一行放不下就另起一行。
/// 对齐与拉伸只有 Start/None 这一种行为，也就是 Windows 档那枚系统布局当初在 XAML 里写的取值。
/// Windows 档不用这个类，直接给系统 <see cref="LinedFlowLayout"/>（见 MainWindow 构造里那处分叉）。
/// </summary>
public class TagsFlowLayout : VirtualizingLayout
{
    /// <summary>横向最小间距，与 LinedFlowLayout 同名同义。</summary>
    private const double MinItemSpacing = 8;

    /// <summary>行距，同上。</summary>
    private const double LineSpacing = 6;

    private readonly List<Rect> _slots = new();

    protected override Size MeasureOverride(VirtualizingLayoutContext context, Size availableSize)
    {
        _slots.Clear();

        // 宽度量不到就按 0 处理：条目各占一行，让外层的滚动容器去给真实宽度。
        double width = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        double x = 0;
        double y = 0;
        double rowHeight = 0;

        for (int i = 0; i < context.ItemCount; i++)
        {
            UIElement element = context.GetOrCreateElementAt(i);
            element.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double itemWidth = element.DesiredSize.Width;
            double itemHeight = element.DesiredSize.Height;

            if (x > 0 && x + itemWidth > width)
            {
                x = 0;
                y += rowHeight + LineSpacing;
                rowHeight = 0;
            }

            _slots.Add(new Rect(x, y, itemWidth, itemHeight));
            x += itemWidth + MinItemSpacing;
            rowHeight = Math.Max(rowHeight, itemHeight);
        }

        return new Size(width, y + rowHeight);
    }

    protected override Size ArrangeOverride(VirtualizingLayoutContext context, Size finalSize)
    {
        for (int i = 0; i < _slots.Count && i < context.ItemCount; i++)
        {
            context.GetOrCreateElementAt(i).Arrange(_slots[i]);
        }

        return finalSize;
    }
}
#endif
