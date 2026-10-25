using Microsoft.UI.Xaml.Controls;
#if HAS_UNO
using System;
using System.Collections.Generic;
using Windows.Foundation;
#endif

namespace WinDouYin.Controls;

/// <summary>
/// 搜索历史胶囊那条换行布局。Windows 档就是系统 <see cref="LinedFlowLayout"/>（按内容宽排、单颗封顶交给样式）；
/// Uno 的 Skia 档里这条布局只有形状——构造函数是记日志的空转桩，摆上去等于什么都不排（运行时程序集元数据实测），
/// 所以那一档换成自己算的换行：一行放不下就另起一行，横向间距取 MinItemSpacing、行距取 LineSpacing，
/// 对齐与拉伸只有 Start/None 这一种行为（共享 XAML 里写的也正是这一种）。
/// </summary>
#if HAS_UNO
public partial class TagsFlowLayout : VirtualizingLayout
{
    private readonly List<Rect> _slots = new();

    /// <summary>横向最小间距，与 LinedFlowLayout 同名同义。</summary>
    public double MinItemSpacing { get; set; }

    /// <summary>行距，与 LinedFlowLayout 同名同义。</summary>
    public double LineSpacing { get; set; }

    /// <summary>这一档只实现 Start 这一种排法；属性留着是为了让共享 XAML 有处可写。</summary>
    public LinedFlowLayoutItemsJustification ItemsJustification { get; set; }

    /// <summary>这一档不拉伸条目；同上。</summary>
    public LinedFlowLayoutItemsStretch ItemsStretch { get; set; }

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
#else
public partial class TagsFlowLayout : LinedFlowLayout
{
}
#endif
