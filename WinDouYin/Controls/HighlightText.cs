using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace WinDouYin.Controls;

/// <summary>
/// 侧栏搜索用的一小段账：原文与当下查询词。行本身只管把这两样交出去，
/// 切在哪、切几处由 <see cref="HighlightText"/> 算——这样 ViewModel 里不留一份和渲染重复的切分逻辑。
/// </summary>
public sealed record HighlightedText(string Text, string Query);

/// <summary>
/// 给 TextBlock 挂一段"查询词高亮"的正文：命中的那截加粗并上强调色，其余原样排。
/// 两条路共用这里的口径——侧栏那一路摆的是"这个会话里哪儿提到了这个词"，每一处都涂
/// （走附加属性 <c>Marked</c>）；对话区那一路要的是"搜到哪一处就涂哪一处"，
/// 由 <see cref="PaintOne"/> 按序号只涂第几处，计数与涂色同出一手。
/// 走附加属性而不是三枚并排的 TextBlock——历史标题开了 <c>Wrap + MaxLines + 省略号</c>，
/// 拆成三块就各自折行、省略号只裁最后那块；只有同一枚 TextBlock 的 Inlines 才是一条整行。
/// 用的是 <see cref="TextBlock.Inlines"/>（回答正文的 markdown 渲染同一套路），不是 RichTextBlock：
/// 后者在 Uno 那一档整片标着未实现，共享页面引它等于给 Linux/macOS 档把标题弄没。
/// 查询词为空（没在搜）就退化成一段纯文本，排起来跟原来一模一样。
/// </summary>
public static class HighlightText
{
    /// <summary>一行标题里最多切这么多处。一格标题可能上千字，一个字符的词能把整句切碎，
    /// 再多就并进最后那枚 Run——反正也早已在两行省略号之外了。</summary>
    private const int MaxHits = 24;

    public static readonly DependencyProperty MarkedProperty = DependencyProperty.RegisterAttached(
        "Marked", typeof(HighlightedText), typeof(HighlightText), new PropertyMetadata(null, OnMarkedChanged));

    public static HighlightedText? GetMarked(DependencyObject obj) =>
        (HighlightedText?)obj.GetValue(MarkedProperty);

    public static void SetMarked(DependencyObject obj, HighlightedText? value) =>
        obj.SetValue(MarkedProperty, value);

    /// <summary>
    /// 那段字里那个词一共出现几处、第 <paramref name="active"/> 处（0 起，负数=不涂）落在哪个下标。
    /// 一次扫完：经过那一处时把下标记下来，剩下的照样数完——页面上"第 3/12 处"那个分母和涂色
    /// 必须出自同一双手，一边另数一遍迟早会和屏幕上对不上（数到 12 处、涂出来只有 8 处）。
    /// </summary>
    public static (int Hits, int Position) Locate(string text, string word, int active)
    {
        if (word.Length == 0)
        {
            return (0, -1);
        }

        int hits = 0;
        int position = -1;
        int at = 0;
        while (true)
        {
            int hit = text.IndexOf(word, at, StringComparison.OrdinalIgnoreCase);
            if (hit < 0)
            {
                break;
            }

            if (hits == active)
            {
                position = hit;
            }

            hits++;
            at = hit + word.Length;
        }

        return (hits, position);
    }

    /// <summary>
    /// 只涂第 <paramref name="active"/> 处的那一枚 TextBlock（其余原样排），返回这段里一共几处。
    /// 查找条那一路要的就是这个：搜到哪一处，屏幕上就只有那一处上色。
    /// 命中的那一截仍是加粗 + 强调色文字刷，与侧栏那一路（每一处都涂）同一副样子。
    /// </summary>
    public static int PaintOne(TextBlock block, string text, string word, int active)
    {
        block.Inlines.Clear();
        if (text.Length == 0)
        {
            return 0;
        }

        (int hits, int position) = Locate(text, word, active);
        if (position < 0)
        {
            block.Inlines.Add(new Run { Text = text });
            return hits;
        }

        if (position > 0)
        {
            block.Inlines.Add(new Run { Text = text[..position] });
        }

        var hitRun = new Run
        {
            Text = text.Substring(position, word.Length),
            FontWeight = FontWeights.SemiBold,
        };

        if (Accent is { } accent)
        {
            hitRun.Foreground = accent;
        }

        block.Inlines.Add(hitRun);
        int after = position + word.Length;
        if (after < text.Length)
        {
            block.Inlines.Add(new Run { Text = text[after..] });
        }

        return hits;
    }

    private static void OnMarkedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextBlock block)
        {
            Build(block, e.NewValue as HighlightedText);
        }
    }

    private static void Build(TextBlock block, HighlightedText? marked)
    {
        block.Inlines.Clear();

        string text = marked?.Text ?? string.Empty;
        if (text.Length == 0)
        {
            return;
        }

        string query = marked?.Query ?? string.Empty;
        if (query.Length == 0)
        {
            block.Inlines.Add(new Run { Text = text });
            return;
        }

        Brush? accent = Accent;
        int at = 0;
        int hits = 0;
        while (hits < MaxHits)
        {
            int hit = text.IndexOf(query, at, StringComparison.OrdinalIgnoreCase);
            if (hit < 0)
            {
                break;
            }

            if (hit > at)
            {
                block.Inlines.Add(new Run { Text = text[at..hit] });
            }

            var hitRun = new Run
            {
                Text = text[hit..(hit + query.Length)],
                FontWeight = FontWeights.SemiBold,
            };

            if (accent is not null)
            {
                hitRun.Foreground = accent;
            }

            block.Inlines.Add(hitRun);
            at = hit + query.Length;
            hits++;
        }

        if (at < text.Length)
        {
            block.Inlines.Add(new Run { Text = text[at..] });
        }
    }

    /// <summary>强调色文字刷从系统主题字典里取（明暗与高对比跟着走，和回答正文里 <c>&lt;mark&gt;</c> 同一枚）。
    /// 取不到就只加粗，不钉死一个颜色。</summary>
    private static Brush? Accent =>
        Application.Current.Resources["AccentTextFillColorPrimaryBrush"] as Brush;
}
