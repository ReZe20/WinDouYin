
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace WinDouYin.Controls;

/// <summary>
/// 卡底那一排计数（赞 / 评论 / 收藏 / 转发）的容器：**先压间距，再均分换行**，保证最后一枚不会被卡边裁掉。
///
/// 背景：这四枚原本是一个横向 <see cref="StackPanel"/> + <c>Spacing=16</c>。StackPanel 不换行、也不裁孩子，
/// 内容一超宽就顶到卡片外沿，被卡片那圈圆角裁掉——用户看到的就是"转发那个数只露半个"。
/// 竖向卡片（主页 218 宽、搜索 220 宽）尤其容易撞上：万档数字保留一位小数（「203.9万」），
/// 四枚连间距要 260 往上，218 的卡根本放不下。
///
/// 三步走的排版（三档全是实测宽，不猜）：
/// <list type="number">
/// <item>按 <see cref="Spacing"/> 排一行放得下 → 就一行，与改动前逐像素一致；</item>
/// <item>放不下就把档距收到 <see cref="MinimumSpacing"/> 再试一次——只差几像素时靠压缩解决，不动行数；</item>
/// <item>还放不下就换行：**从两行往上找第一个"每一行都放得下"的行数**，孩子按枚数均分
/// （4 枚 → 2+2，5 枚 → 2+2+1），不是"塞满一行再塞下一行"那种参差。</item>
/// </list>
///
/// 行高由内容决定，<see cref="RowSpacing"/> 只在换行时占位：计数行在浮卡里属于"卡面上没有的那一截"，
/// 外面那层盒子靠 <c>ActualHeight</c> 量完再撑开（GrowExtra），这里多高那边就跟着涨多高，
/// 页面侧的动画一行都不用改。宽度拿不到（0 或无穷）时按一行摆——收成 0 高的那一帧量出来的就是它，
/// 不会因为"宽 0 放不下"临时分成四行、把浮卡撑成一根长条。
///
/// <see cref="MaxRows"/>=1 是"永不折行"档（用户主页作品浮卡用）：四枚计数里有几枚是展开后才长出来的，
/// 一旦折行，最后一枚就落到点赞下面一行，看着像错排。这档先把档距压到 0，还放不下就按可用宽
/// 均分每枚、让 TextBlock 自己的 CharacterEllipsis 收尾——**宁可截尾也不另起一行**。
/// 其它页面不设这个属性，行为与原来逐像素一致。
/// </summary>
public sealed partial class WrapCountsPanel : Panel
{
    /// <summary>一行内两枚之间的档距（放得下就用它）。</summary>
    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing),
        typeof(double),
        typeof(WrapCountsPanel),
        new PropertyMetadata(16.0, OnMetricsChanged));

    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    /// <summary>压到不能再压时的档距：排不进一行就退到这档，只为少换一次行。</summary>
    public static readonly DependencyProperty MinimumSpacingProperty = DependencyProperty.Register(
        nameof(MinimumSpacing),
        typeof(double),
        typeof(WrapCountsPanel),
        new PropertyMetadata(8.0, OnMetricsChanged));

    public double MinimumSpacing
    {
        get => (double)GetValue(MinimumSpacingProperty);
        set => SetValue(MinimumSpacingProperty, value);
    }

    /// <summary>换行后两行之间的间距；排成一行时完全不占位。</summary>
    public static readonly DependencyProperty RowSpacingProperty = DependencyProperty.Register(
        nameof(RowSpacing),
        typeof(double),
        typeof(WrapCountsPanel),
        new PropertyMetadata(6.0, OnMetricsChanged));

    public double RowSpacing
    {
        get => (double)GetValue(RowSpacingProperty);
        set => SetValue(RowSpacingProperty, value);
    }

    /// <summary>最多允许几行：0 = 不限（默认，按原来的"压间距 → 均分换行"走）；1 = 永不折行。</summary>
    public static readonly DependencyProperty MaxRowsProperty = DependencyProperty.Register(
        nameof(MaxRows),
        typeof(int),
        typeof(WrapCountsPanel),
        new PropertyMetadata(0, OnMetricsChanged));

    public int MaxRows
    {
        get => (int)GetValue(MaxRowsProperty);
        set => SetValue(MaxRowsProperty, value);
    }

    /// <summary>排出来的每一行：从第几枚起、共几枚、多宽、多高。度量算一遍，排布照用，不再重算。</summary>
    private readonly List<Row> _rows = new();

    /// <summary>不折行档里按可用宽均分出来的每枚宽度；为空时排布照用孩子的 DesiredSize。</summary>
    private double[]? _forcedWidths;

    /// <summary>这一遍实际用上的档距（可能是 <see cref="Spacing"/>，也可能被压到 <see cref="MinimumSpacing"/>）。</summary>
    private double _lineSpacing = 16;

    private static void OnMetricsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((WrapCountsPanel)d).InvalidateMeasure();

    protected override Size MeasureOverride(Size availableSize)
    {
        _rows.Clear();

        int count = Children.Count;
        if (count == 0)
        {
            return new Size(0, 0);
        }

        // 宽拿不到就按"一行摆"处理：浮卡收起的那一帧（Height=0，宽可能还没落下来）量到的必须是
        // 最矮的那个答案，否则盒子先被撑高、再缩回去，浮起动一下就抖。
        double available = double.IsFinite(availableSize.Width) && availableSize.Width > 0
            ? availableSize.Width
            : double.PositiveInfinity;

        var widths = new double[count];
        var heights = new double[count];
        for (int i = 0; i < count; i++)
        {
            UIElement child = Children[i];

            // 不限宽地量：这几枚都是"图标 + 一个数"，本来就该按自身长短占位，
            // 给它一半宽度反而会让 TextBlock 提前截尾（那是另一种把数字弄丢的方式）。
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            widths[i] = child.DesiredSize.Width;
            heights[i] = child.DesiredSize.Height;
        }

        _lineSpacing = Spacing;
        int rows = 1;
        _forcedWidths = null;

        if (CountRowWidth(widths, count, _lineSpacing) > available)
        {
            _lineSpacing = Math.Min(MinimumSpacing, Spacing);

            if (CountRowWidth(widths, count, _lineSpacing) > available)
            {
                if (MaxRows == 1)
                {
                    // 永不折行：档距从这里一像素一像素往下让，找第一个塞得进一行的值——
                    // 宽卡上保住设定档距，只差几像素的窄卡也只让几像素，不会一步跳成"全贴在一起"。
                    // 让到 0 还放不下才按可用宽均分每枚、重新量一次让 TextBlock 的 CharacterEllipsis 收尾
                    // （限宽量过，Arrange 才按这个宽排）。
                    while (_lineSpacing > 0 && CountRowWidth(widths, count, _lineSpacing) > available)
                    {
                        _lineSpacing = Math.Max(0, _lineSpacing - 1);
                    }

                    if (double.IsFinite(available) && CountRowWidth(widths, count, _lineSpacing) > available)
                    {
                        _lineSpacing = 0;
                        double per = Math.Max(1, available / count);
                        _forcedWidths = new double[count];
                        for (int i = 0; i < count; i++)
                        {
                            Children[i].Measure(new Size(per, double.PositiveInfinity));
                            widths[i] = per;
                            heights[i] = Children[i].DesiredSize.Height;
                            _forcedWidths[i] = per;
                        }
                    }
                }
                else
                {
                    rows = 0;
                    for (int candidate = 2; candidate <= count; candidate++)
                    {
                        if (FitsEvenly(widths, candidate, _lineSpacing, available))
                        {
                            rows = candidate;
                            break;
                        }
                    }

                    // 一枚自己就比卡还宽（极窄卡 + 「9999.9万」）：换几行都放不下，那就一行一枚，
                    // 让外层照常裁——比在这里缩字号或截尾更诚实。
                    if (rows == 0)
                    {
                        rows = count;
                    }
                }
            }
        }

        BuildRows(widths, heights, rows, _lineSpacing);

        double height = 0;
        double widest = 0;
        for (int i = 0; i < _rows.Count; i++)
        {
            height += _rows[i].Height;
            widest = Math.Max(widest, _rows[i].Width);
        }

        if (_rows.Count > 1)
        {
            height += RowSpacing * (_rows.Count - 1);
        }

        return new Size(double.IsPositiveInfinity(available) ? widest : Math.Min(available, widest), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double y = 0;

        for (int r = 0; r < _rows.Count; r++)
        {
            Row row = _rows[r];
            double x = 0;

            for (int k = 0; k < row.Count; k++)
            {
                UIElement child = Children[row.Start + k];
                double height = child.DesiredSize.Height;
                double width = _forcedWidths is not null
                    ? _forcedWidths[row.Start + k]
                    : child.DesiredSize.Width;

                // 同一行里高矮不一（数字与图标基线差一两像素）时按行心对齐，不贴顶
                child.Arrange(new Rect(x, y + ((row.Height - height) / 2), width, height));
                x += width + _lineSpacing;
            }

            y += row.Height + RowSpacing;
        }

        return finalSize;
    }

    /// <summary>把这些孩子排成一行一共要多宽（含档距）。</summary>
    private static double CountRowWidth(double[] widths, int count, double spacing)
    {
        double total = 0;
        for (int i = 0; i < count; i++)
        {
            total += widths[i];
        }

        return total + (spacing * Math.Max(0, count - 1));
    }

    /// <summary>按 <paramref name="rows"/> 行均分时，是否每一行都塞得进 <paramref name="available"/>。</summary>
    private static bool FitsEvenly(double[] widths, int rows, double spacing, double available)
    {
        int count = widths.Length;
        int perRow = count / rows;
        int extra = count % rows;
        int index = 0;

        for (int r = 0; r < rows; r++)
        {
            int take = perRow + (r < extra ? 1 : 0);
            if (take == 0)
            {
                continue;
            }

            double width = 0;
            for (int k = 0; k < take; k++)
            {
                width += widths[index + k];
            }

            width += spacing * (take - 1);
            if (width > available)
            {
                return false;
            }

            index += take;
        }

        return true;
    }

    /// <summary>按行数均分，把每行的起止、宽高记进 <see cref="_rows"/>。</summary>
    private void BuildRows(double[] widths, double[] heights, int rows, double spacing)
    {
        _rows.Clear();

        int count = widths.Length;
        int perRow = count / rows;
        int extra = count % rows;
        int index = 0;

        for (int r = 0; r < rows; r++)
        {
            int take = perRow + (r < extra ? 1 : 0);
            if (take == 0)
            {
                continue;
            }

            double width = 0;
            double height = 0;
            for (int k = 0; k < take; k++)
            {
                width += widths[index + k];
                height = Math.Max(height, heights[index + k]);
            }

            _rows.Add(new Row(index, take, width + (spacing * (take - 1)), height));
            index += take;
        }
    }

    /// <summary>一行：<see cref="Start"/> 是第一枚在孩子里的下标，<see cref="Count"/> 是这一行几枚。</summary>
    private readonly struct Row
    {
        public Row(int start, int count, double width, double height)
        {
            Start = start;
            Count = count;
            Width = width;
            Height = height;
        }

        public int Start { get; }

        public int Count { get; }

        public double Width { get; }

        public double Height { get; }
    }
}
