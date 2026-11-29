using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WinDouYin.Controls;

/// <summary>弹幕正文：用现成的官方表情解析器排文字与图片，整块仍随宿主的合成器动画移动。</summary>
public sealed partial class DanmakuText : UserControl
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(DanmakuText), new PropertyMetadata(string.Empty));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public DanmakuText()
    {
        InitializeComponent();
    }

    // 弹幕要先量宽再落道；x:Bind 默认等 Loading，提前更新才能量到真实文字与表情宽度。
    internal void PrepareForMeasure() => Bindings.Update();

    // ── 入场量宽缓存 ──
    // 每条弹幕入场都要 Measure(∞) 量一次自然宽（挑道与动画终点都要用）。同一句台词+同字号+同壳形量出来
    // 一模一样，热络时段一句"哈哈哈"一秒能来好几条——命中就免 Measure（同步排版是那一拍最贵的活）。
    // 失效网兜：表情表晚到/字号改动会让真实宽度变化，在飞的那条由 SizeChanged→ResizeDanmaku 当场修正；
    // 表情表落地（EmojiCatalog.Set → EmojiText.OnCatalogChanged）时整表作废。
    private const int WidthCacheCap = 512;

    private static readonly Dictionary<(string Text, double FontSize, int Kind), double> WidthCache = new();

    /// <summary>kind：0=裸字，1=浅色底垫板，2=自己的高亮框——壳的内衬（padding/描边）不同，宽不同。</summary>
    internal static bool TryCachedWidth(string text, double fontSize, int kind, out double width) =>
        WidthCache.TryGetValue((text, fontSize, kind), out width);

    internal static void CacheWidth(string text, double fontSize, int kind, double width)
    {
        if (width <= 0)
        {
            return;
        }

        // 台词重复率低，满了全清比重踢旧条省心；上限内也就几十 KB。
        if (WidthCache.Count >= WidthCacheCap)
        {
            WidthCache.Clear();
        }

        WidthCache[(text, fontSize, kind)] = width;
    }

    internal static void InvalidateWidthCache() => WidthCache.Clear();
}
