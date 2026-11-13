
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

    /// <summary>这个正文块的行内表情边长；弹幕跟着字号变，评论仍用默认的 18 DIP。</summary>
    public static readonly DependencyProperty InlineSizeProperty = DependencyProperty.RegisterAttached(
        "InlineSize", typeof(double), typeof(EmojiText), new PropertyMetadata((double)EmojiInlineSize, OnInlineSizeChanged));

    public static double GetInlineSize(DependencyObject obj) => (double)obj.GetValue(InlineSizeProperty);

    public static void SetInlineSize(DependencyObject obj, double value) => obj.SetValue(InlineSizeProperty, value);

    private static void OnInlineSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not RichTextBlock block)
        {
            return;
        }

#if !HAS_UNO
        double size = GetInlineSize(block);
        foreach (Paragraph paragraph in block.Blocks.OfType<Paragraph>())
        {
            foreach (InlineUIContainer host in paragraph.Inlines.OfType<InlineUIContainer>())
            {
                if (host.Child is Image image)
                {
                    image.Width = size;
                    image.Height = size;
                }
            }
        }
#endif
    }

    /// <summary>
    /// 正文里的 @提及段（服务端 <c>text_extra</c> type=0）。与 <see cref="TextProperty"/> 一起决定怎么排版：
    /// 落在这些区间里的字画成指向用户主页的链接，区间外的照旧逐字排。
    /// </summary>
    public static readonly DependencyProperty MentionsProperty = DependencyProperty.RegisterAttached(
        "Mentions", typeof(object), typeof(EmojiText), new PropertyMetadata(null, OnMentionsChanged));

    public static object? GetMentions(DependencyObject obj) => obj.GetValue(MentionsProperty);

    public static void SetMentions(DependencyObject obj, object? value) => obj.SetValue(MentionsProperty, value);

    /// <summary>
    /// 点 @提及要往哪儿报：<c>(sec_uid, 昵称)</c>。挂正文块的宿主在 Loaded 时塞进来；
    /// 用委托而不是路由事件，是因为 <see cref="Hyperlink"/> 不在可视树里、拿不到路由。
    /// </summary>
    public static readonly DependencyProperty MentionTappedProperty = DependencyProperty.RegisterAttached(
        "MentionTapped", typeof(object), typeof(EmojiText), new PropertyMetadata(null));

    public static Action<string, string>? GetMentionTapped(DependencyObject obj) =>
        obj.GetValue(MentionTappedProperty) as Action<string, string>;

    public static void SetMentionTapped(DependencyObject obj, Action<string, string>? value) =>
        obj.SetValue(MentionTappedProperty, value);

    private static void OnMentionsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is RichTextBlock block)
        {
            Build(block, GetText(block));
        }
    }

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

        IReadOnlyList<CommentMentionItem> mentions = GetMentions(block) as IReadOnlyList<CommentMentionItem> ?? [];
        int mentionAt = 0;

        for (int i = 0; i < text.Length; i++)
        {
            while (mentionAt < mentions.Count && mentions[mentionAt].End <= i)
            {
                mentionAt++;
            }

            if (mentionAt < mentions.Count && mentions[mentionAt].Start <= i)
            {
                CommentMentionItem mention = mentions[mentionAt];
                int end = Math.Min(mention.End, text.Length);
                if (end > i)
                {
                    Flush();
                    paragraph.Inlines.Add(MentionInline(block, text[i..end], mention.SecUid));
                    i = end - 1;
                }

                mentionAt++;
                continue;
            }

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
                        paragraph.Inlines.Add(EmojiInline(url, code, GetInlineSize(block)));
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

    /// <summary>
    /// 一段 @提及：Win 档用 <see cref="Hyperlink"/> 包住那段字（系统链接色、悬停手形），
    /// 点击时把被提及人的 sec_uid 交给宿主。Uno 档的 RichTextBlock 整族未实现，退化成普通文字。
    /// </summary>
    private static Inline MentionInline(RichTextBlock block, string text, string secUid)
    {
#if HAS_UNO
        _ = block;
        _ = secUid;
        return new Run { Text = text };
#else
        if (secUid.Length == 0)
        {
            return new Run { Text = text };
        }

        string nickname = text.StartsWith('@') ? text[1..] : text;
        var link = new Hyperlink
        {
            // 评论区的 @ 只要可点，不要下划线（悬停/常态都不画）
            UnderlineStyle = UnderlineStyle.None,
        };
        link.Inlines.Add(new Run { Text = text });
        link.Click += (_, _) => GetMentionTapped(block)?.Invoke(secUid, nickname);
        return link;
#endif
    }

    private static Inline EmojiInline(string url, string code, double size)
    {
#if HAS_UNO
        // Uno 的 InlineUIContainer 是空壳：Child 写进去是空转、读出来当场抛（元数据实测）。
        // 缺项比假项好——这一档先把码原样排进正文，行内表情图留给后面用 Skia 直接画文本图的那一轮。
        _ = url;
        return new Run { Text = code };
#else
        var image = new Image
        {
            Width = size,
            Height = size,
            Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(url)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(image, code);
        return new InlineUIContainer { Child = image };
#endif
    }
}
