
using WinDouYin.Contracts;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace WinDouYin.Controls;

/// <summary>
/// 给 RichTextBlock 挂一段"含官方表情码"的正文：把 <c>[微笑]</c> 这类码换成表情表里的图，
/// 图按行内元素插进去，其余文字原样排；换行留成 LineBreak。
/// 用附加属性而不是子类：RichTextBlock 是 sealed，且模板里一句 attached 就够。
/// 表情表没覆盖的码原样显示（不吞字）。
/// </summary>
public static class EmojiText
{
    /// <summary>行内表情图的边长与文字一样大（DIP）。</summary>
    private const int EmojiInlineSize = 18;

    /// <summary>码最长能有多长（中括号里的字符数）；超了就不当表情，避免扫到普通长括号句。</summary>
    private const int MaxCodeLength = 20;

    /// <summary>还活着的正文块：表情表晚到时按各自挂着的原始文本重排一遍（弱引用，列表回收不拦）。</summary>
    private static readonly List<WeakReference<RichTextBlock>> Live = [];

    /// <summary>表情表装好后由 <see cref="EmojiCatalog.Set"/> 叫一声：把已经按字面量排过的正文全部重建。</summary>
    internal static void OnCatalogChanged()
    {
        for (int i = Live.Count - 1; i >= 0; i--)
        {
            if (!Live[i].TryGetTarget(out RichTextBlock? block))
            {
                Live.RemoveAt(i);
                continue;
            }

            Build(block, GetText(block));
        }
    }

    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(EmojiText), new PropertyMetadata(string.Empty, OnTextChanged));

    public static string GetText(DependencyObject obj) => (string)obj.GetValue(TextProperty);

    public static void SetText(DependencyObject obj, string value) => obj.SetValue(TextProperty, value);

    /// <summary>
    /// 行首挂一枚真实控件（直播聊天里的用户名按钮就挂这儿）。
    /// 它作为 <see cref="InlineUIContainer"/> 排在正文之前，正文照旧从它右边接着排、照旧自然折行——
    /// 这是"名字可点、但正文不吃缩进"的唯一走法（拆成两列的话，长消息每一折行都会被挤到名字右边）。
    /// 由代码建控件再灌进来（XAML 属性里写不出一个带绑定的控件实例）；换表情表重建时一并带走。
    /// </summary>
    public static readonly DependencyProperty PrefixProperty = DependencyProperty.RegisterAttached(
        "Prefix", typeof(UIElement), typeof(EmojiText), new PropertyMetadata(null, OnPrefixChanged));

    public static UIElement? GetPrefix(DependencyObject obj) => (UIElement?)obj.GetValue(PrefixProperty);

    public static void SetPrefix(DependencyObject obj, UIElement? value) => obj.SetValue(PrefixProperty, value);

    /// <summary>
    /// 每个正文块上一次挂行首控件的那只容器。重建时要先把它松开：
    /// 元素还挂在旧容器上时再塞进新容器会抛"已经是别的元素的子级"。
    /// 用弱键表，页面拆掉时不会把这些块留在表里。
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<RichTextBlock, InlineUIContainer> PrefixHosts = [];

    private static void OnPrefixChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is RichTextBlock block)
        {
            Build(block, GetText(block));
        }
    }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is RichTextBlock block)
        {
            Build(block, e.NewValue as string ?? string.Empty);
        }
    }

    private static void Build(RichTextBlock block, string text)
    {
        Track(block);
        block.Blocks.Clear();

        // 上一轮那只容器先松手（同一个控件实例要挪到新容器里，旧父级得先放掉）
        if (PrefixHosts.TryGetValue(block, out InlineUIContainer? stale))
        {
            PrefixHosts.Remove(block);
            stale.Child = null;
        }

        UIElement? prefix = GetPrefix(block);
        if (text.Length == 0 && prefix is null)
        {
            return;
        }

        var paragraph = new Paragraph();

        if (prefix is not null)
        {
            var host = new InlineUIContainer { Child = prefix };
            paragraph.Inlines.Add(host);
            PrefixHosts.Remove(block);
            PrefixHosts.Add(block, host);
        }

        var run = new StringBuilder();

        void Flush()
        {
            if (run.Length > 0)
            {
                paragraph.Inlines.Add(new Run { Text = run.ToString() });
                run.Clear();
            }
        }

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '[')
            {
                int close = text.IndexOf(']', i + 1);
                int length = close - i - 1;
                if (close > i + 1 && length <= MaxCodeLength)
                {
                    string code = text.Substring(i, close - i + 1);
                    if (EmojiCatalog.TryGetUrl(code, out string url))
                    {
                        Flush();
                        paragraph.Inlines.Add(EmojiInline(url, code));
                        i = close;
                        continue;
                    }
                }
            }

            if (c == '\n')
            {
                Flush();
                paragraph.Inlines.Add(new LineBreak());
                continue;
            }

            if (c == '\r')
            {
                continue;
            }

            run.Append(c);
        }

        Flush();
        if (paragraph.Inlines.Count > 0)
        {
            block.Blocks.Add(paragraph);
        }
    }

    private static void Track(RichTextBlock block)
    {
        for (int i = Live.Count - 1; i >= 0; i--)
        {
            if (!Live[i].TryGetTarget(out RichTextBlock? known))
            {
                Live.RemoveAt(i);
            }
            else if (ReferenceEquals(known, block))
            {
                return;
            }
        }

        Live.Add(new WeakReference<RichTextBlock>(block));
    }

    private static Inline EmojiInline(string url, string code)
    {
#if HAS_UNO
        // Uno 的 InlineUIContainer 是空壳：Child 写进去是空转、读出来当场抛（元数据实测）。
        // 缺项比假项好——这一档先把码原样排进正文，行内表情图留给后面用 Skia 直接画文本图的那一轮。
        _ = url;
        return new Run { Text = code };
#else
        var image = new Image
        {
            Width = EmojiInlineSize,
            Height = EmojiInlineSize,
            Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(url)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(image, code);
        return new InlineUIContainer { Child = image };
#endif
    }
}
