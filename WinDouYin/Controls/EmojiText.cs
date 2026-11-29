
using WinDouYin.Contracts;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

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
        // 表换了宽度全变：弹幕量宽缓存整表作废（在飞的那几条由 SizeChanged→ResizeDanmaku 当场修正）。
        DanmakuText.InvalidateWidthCache();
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
        if (d is RichTextBlock block)
        {
            RefreshEmojiGeometry(block);
        }
    }

    /// <summary>
    /// 行内表情图相对基线往下挪多少 DIP。默认 0＝保持 WinUI 的原生排法（图底边压基线）。
    /// <para>
    /// WinUI 3 的 <see cref="InlineUIContainer"/> 没有 ascent / BaselineAlignment，子元素一律
    /// **底边对齐基线**：18 DIP 的图整个悬在基线上方，视觉中心比 14 号中文字高约 4 DIP，
    /// 混排时看着就是"表情与文字不在同一水平线上"。而输入框那侧
    /// <c>InsertImage(18, 18, 14, VerticalCharacterAlignment.Baseline, …)</c> 给了 14 的 ascent
    /// （4 DIP 沉到基线下），两边口径差的就是这一截。设 4 与输入框对齐。
    /// </para>
    /// 只挪渲染、不动排版：用 <see cref="TranslateTransform"/> 平移，InlineUIContainer 量到的
    /// 行内框仍是 size×size，折行与行高一枚像素都不变。
    /// </summary>
    public static readonly DependencyProperty BaselineOffsetProperty = DependencyProperty.RegisterAttached(
        "BaselineOffset", typeof(double), typeof(EmojiText), new PropertyMetadata(0d, OnBaselineOffsetChanged));

    public static double GetBaselineOffset(DependencyObject obj) => (double)obj.GetValue(BaselineOffsetProperty);

    public static void SetBaselineOffset(DependencyObject obj, double value) => obj.SetValue(BaselineOffsetProperty, value);

    private static void OnBaselineOffsetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is RichTextBlock block)
        {
            RefreshEmojiGeometry(block);
        }
    }

    /// <summary>
    /// 属性可能排在 EmojiText.Text 之后才被 XAML 赋值：这时图已经建好，逐枚补上尺寸/平移即可，
    /// 不必整段重建（重建会丢选区、也会让表情表晚到那一刻白排一次）。
    /// 行首那枚 Prefix 容器要跳过——它是直播聊天里的名字按钮，不是表情图。
    /// </summary>
    private static void RefreshEmojiGeometry(RichTextBlock block)
    {
#if !HAS_UNO
        double size = GetInlineSize(block);
        double offset = GetBaselineOffset(block);
        PrefixHosts.TryGetValue(block, out InlineUIContainer? prefixHost);
        foreach (Paragraph paragraph in block.Blocks.OfType<Paragraph>())
        {
            foreach (InlineUIContainer host in paragraph.Inlines.OfType<InlineUIContainer>())
            {
                if (ReferenceEquals(host, prefixHost) || host.Child is not Image image)
                {
                    continue;
                }

                ApplyEmojiGeometry(image, size, offset, !GetCopyAsCode(block));
            }
        }
#endif
    }

#if !HAS_UNO
    /// <summary>同一份尺寸 + 基线平移 + 命中开关，建图和改 InlineSize / BaselineOffset / CopyAsCode 时都走这里。</summary>
    private static void ApplyEmojiGeometry(Image image, double size, double offset, bool hitTestVisible)
    {
        image.Width = size;
        image.Height = size;
        image.RenderTransform = offset > 0 ? new TranslateTransform { Y = offset } : null;
        image.IsHitTestVisible = hitTestVisible;
    }
#endif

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
            if (c == '[' && TryEmojiAt(text, i, out int close, out string code, out string url))
            {
                Flush();
                paragraph.Inlines.Add(EmojiInline(url, code, GetInlineSize(block), GetBaselineOffset(block), GetCopyAsCode(block)));
                i = close;
                continue;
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

    /// <summary>
    /// 从 <paramref name="i"/> 起认一枚官方表情码。排版（<see cref="Build"/>）、
    /// 「选区文字还原成码」（<see cref="SelectionAsText"/>）、以及输入框粘贴换图
    /// （<c>MessagesPanel.PasteChatTextAsync</c>）必须走同一份判据，
    /// 否则画面上是图、复制/粘贴却按字面量算，两边会漂。
    /// </summary>
    internal static bool TryEmojiAt(string text, int i, out int close, out string code, out string url)
    {
        close = -1;
        code = string.Empty;
        url = string.Empty;
        if (i < 0 || i >= text.Length || text[i] != '[')
        {
            return false;
        }

        close = text.IndexOf(']', i + 1);
        int length = close - i - 1;
        if (close <= i + 1 || length > MaxCodeLength)
        {
            return false;
        }

        code = text.Substring(i, close - i + 1);
        return EmojiCatalog.TryGetUrl(code, out url);
    }

    /// <summary>
    /// 这个正文块允许「复制时把行内表情图还原成 <c>[码]</c>」。只给普通对话气泡开：
    /// 卡片里的文字不可选，评论区/弹幕/直播各有自己的复制口径；Uno 档本来就把码当文字排，不需要。
    /// </summary>
    public static readonly DependencyProperty CopyAsCodeProperty = DependencyProperty.RegisterAttached(
        "CopyAsCode", typeof(bool), typeof(EmojiText), new PropertyMetadata(false, OnCopyAsCodeChanged));

    public static bool GetCopyAsCode(DependencyObject obj) => (bool)obj.GetValue(CopyAsCodeProperty);

    public static void SetCopyAsCode(DependencyObject obj, bool value) => obj.SetValue(CopyAsCodeProperty, value);

    /// <summary>XAML 里这一格排在 EmojiText.Text 之后才赋值：图已经建好，逐枚补上命中开关即可。</summary>
    private static void OnCopyAsCodeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is RichTextBlock block)
        {
            RefreshEmojiGeometry(block);
        }
    }

#if !HAS_UNO
    /// <summary>
    /// 把选区文字还原成带 <c>[码]</c> 的原文。
    /// <para>官方文档（RichTextBlock / InlineUIContainer）只保证复制出纯文本，行内图没有文本表示：
    /// 行内元素里的文字不进父文本流，SelectedText 要么跳过它、要么落成一枚 U+FFFC 对象占位符。
    /// 「自建表情 → 应用自己的码」没有任何官方 API，只能由应用层按 source 重建。</para>
    /// 做法：给 source 建一份「选区文字空间」的镜像——每个表情码按系统是否给占位符占一位或零位，
    /// 其余字符原样，并记下镜像每一位在 source 的起止；在镜像里定位 SelectedText，
    /// 再切回 source 的对应区间，中间的 <c>[码]</c> 自然带回来。
    /// </summary>
    internal static string SelectionWithCodes(RichTextBlock block)
    {
        string selected = Normalize(block.SelectedText);
        return selected.Length > 0 ? SelectionAsText(block, selected) : string.Empty;
    }

    /// <summary>Ctrl+C 那一拍不知道是哪一块：扫活着的正文块，取第一个开着 CopyAsCode 且有选区的。</summary>
    internal static string? ActiveSelectionWithCodes()
    {
        foreach (WeakReference<RichTextBlock> weak in Live)
        {
            if (!weak.TryGetTarget(out RichTextBlock? block) || !GetCopyAsCode(block))
            {
                continue;
            }

            string text = SelectionWithCodes(block);
            if (text.Length > 0)
            {
                return text;
            }
        }

        return null;
    }

    private static string SelectionAsText(RichTextBlock block, string selected)
    {
        string source = GetText(block);
        bool withObjects = selected.IndexOf('\uFFFC') >= 0;

        var plain = new StringBuilder();
        var starts = new List<int>();   // 镜像第 k 位在 source 的起点
        var ends = new List<int>();     // 镜像第 k 位在 source 的终点（表情码整段算一位）
        for (int i = 0; i < source.Length;)
        {
            if (TryEmojiAt(source, i, out int close, out _, out _))
            {
                if (withObjects)
                {
                    starts.Add(i);
                    ends.Add(close + 1);
                    plain.Append('\uFFFC');
                }

                i = close + 1;
                continue;
            }

            char c = source[i];
            if (c == '\r')          // Build 里 \r 被跳过，镜像里也不能给它留位
            {
                i++;
                continue;
            }

            starts.Add(i);
            ends.Add(i + 1);
            plain.Append(c);
            i++;
        }

        int at = plain.ToString().IndexOf(selected, StringComparison.Ordinal);
        if (at < 0 || at + selected.Length > starts.Count)
        {
            // 定位不上（重复文本、跨段选区之类）：至少别把 U+FFFC 这种怪字符留在剪贴板里。
            return selected.Replace("\uFFFC", string.Empty);
        }

        int last = at + selected.Length - 1;
        // 系统跳过行内图时，末尾那枚表情在选区文字里没有痕迹：只有"选到整段末尾"才把它带上，
        // 否则会把光标停在表情左边时后面那枚没选的码也粘出去。
        int end = withObjects || at + selected.Length < plain.Length
            ? ends[last]
            : source.Length;
        return source[starts[at]..end];
    }

    private static string Normalize(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n');
#endif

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

    private static Inline EmojiInline(string url, string code, double size, double baselineOffset, bool copyAsCode)
    {
#if HAS_UNO
        // Uno 的 InlineUIContainer 是空壳：Child 写进去是空转、读出来当场抛（元数据实测）。
        // 缺项比假项好——这一档先把码原样排进正文，行内表情图留给后面用 Skia 直接画文本图的那一轮。
        _ = url;
        _ = size;
        _ = baselineOffset;
        _ = copyAsCode;
        return new Run { Text = code };
#else
        var image = new Image
        {
            Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(url)),
        };
        // VerticalAlignment 在这里是空转：InlineUIContainer 给的行内框与图一样大，没得对齐；
        // 要压到文字那一水平线上只能靠 BaselineOffset 的平移（见属性上的说明）。
        // 要能框选的气泡让图不吃命中，拖选从表情上起手才落得到 RichTextBlock；
        // 其它场合保留命中，hover 还能看到码提示。
        ApplyEmojiGeometry(image, size, baselineOffset, !copyAsCode);
        ToolTipService.SetToolTip(image, code);
        AutomationProperties.SetName(image, code);   // 不吃命中后 hover 提示进不来，码留给读屏
        return new InlineUIContainer { Child = image };
#endif
    }
}
