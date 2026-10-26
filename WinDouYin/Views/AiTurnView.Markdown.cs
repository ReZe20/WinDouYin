using System.Text;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using WinDouYin.Controls;

namespace WinDouYin.Views;

/// <summary>
/// 回答正文的 markdown-lite 渲染。只认 AI 回答里真会出现的这几样：
/// 一句话结论（整行 {{…}}）、标题（#）、无序/有序列表、引用、分隔线、代码块，
/// 以及行内的 **粗体**、`代码`、[文字](链接)。
/// 不认识的记号原样留下——流式到一半的 ** 或 ` 就按普通字符显示，等闭合了下一铺再变样式。
/// 每块都是独立 TextBlock（可选中复制），不拼成一整段，标题/列表的间距才有地方下。
/// </summary>
public sealed partial class AiTurnView
{
    private static readonly FontFamily CodeFont = new("Consolas");

    private void RenderMarkdown(string markdown)
    {
        string text = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        string[] lines = text.Split('\n');
        List<string> paragraph = [];

        void FlushParagraph()
        {
            if (paragraph.Count == 0)
            {
                return;
            }

            TextBlock block = NewBodyBlock();
            AddInlines(block, string.Join("\n", paragraph));
            block.Margin = new Thickness(0, 0, 0, 8);
            AnswerHost.Children.Add(block);
            paragraph.Clear();
        }

        for (int i = 0; i < lines.Length; i++)
        {
            string raw = lines[i];
            string trimmed = raw.TrimStart();

            if (trimmed.Length == 0)
            {
                FlushParagraph();
                continue;
            }

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph();
                List<string> code = [];
                i++;
                while (i < lines.Length && !lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    code.Add(lines[i]);
                    i++;
                }

                AddCodeBlock(string.Join("\n", code));
                continue;
            }

            if (TryConclusion(trimmed, out string conclusion))
            {
                FlushParagraph();
                AddConclusion(conclusion);
                continue;
            }

            if (TryHeading(trimmed, out int level, out string heading))
            {
                FlushParagraph();
                AddHeading(heading, level);
                continue;
            }

            if (trimmed.StartsWith('>'))
            {
                FlushParagraph();
                AddQuote(trimmed.Length > 1 ? trimmed[1..].TrimStart() : string.Empty);
                continue;
            }

            if (TryBullet(raw, trimmed, out int indent, out string bullet))
            {
                FlushParagraph();
                AddListItem(bullet, indent, "•");
                continue;
            }

            if (TryOrdered(trimmed, out string marker, out string ordered))
            {
                FlushParagraph();
                AddListItem(ordered, 0, marker);
                continue;
            }

            if (IsRule(trimmed))
            {
                FlushParagraph();
                AddRule();
                continue;
            }

            paragraph.Add(raw.TrimEnd());
        }

        FlushParagraph();
    }

    private TextBlock NewBodyBlock() => new() { Style = (Style)Resources["AiBodyStyle"] };

    private void AddHeading(string text, int level)
    {
        TextBlock block = NewBodyBlock();
        block.FontSize = level <= 2 ? 18 : 15;
        block.LineHeight = level <= 2 ? 26 : 22;
        block.FontWeight = FontWeights.SemiBold;
        block.Margin = AnswerHost.Children.Count == 0
            ? new Thickness(0, 2, 0, 6)
            : new Thickness(0, 14, 0, 6);
        AddInlines(block, text);
        AnswerHost.Children.Add(block);
    }

    private void AddListItem(string text, int indent, string marker)
    {
        var grid = new Grid { Margin = new Thickness(4 + indent * 16, 2, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(marker == "•" ? 16 : 24) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var dot = new TextBlock
        {
            Text = marker,
            Style = (Style)Resources["AiBulletStyle"],
            VerticalAlignment = VerticalAlignment.Top,
            TextAlignment = marker == "•" ? TextAlignment.Left : TextAlignment.Right,
            Margin = new Thickness(0, 0, 4, 0),
        };
        Grid.SetColumn(dot, 0);
        grid.Children.Add(dot);

        TextBlock body = NewBodyBlock();
        body.Margin = new Thickness(0);
        AddInlines(body, text);
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);

        AnswerHost.Children.Add(grid);
    }

    private void AddQuote(string text)
    {
        TextBlock block = new() { Style = (Style)Resources["AiQuoteStyle"] };
        AddInlines(block, text);

        var border = new Border
        {
            BorderThickness = new Thickness(3, 0, 0, 0),
            BorderBrush = Res("AccentFillColorDefaultBrush"),
            Padding = new Thickness(10, 2, 0, 2),
            Margin = new Thickness(0, 4, 0, 8),
            Child = block,
        };
        AnswerHost.Children.Add(border);
    }

    private void AddCodeBlock(string code)
    {
        var block = new TextBlock
        {
            Style = (Style)Resources["AiCodeStyle"],
            Text = code.Length > 0 ? code : " ",
            TextWrapping = TextWrapping.NoWrap,
        };

        var scroller = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = block,
        };

        var border = new Border
        {
            Background = Res("ControlFillColorSecondaryBrush"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 6, 0, 8),
            Child = scroller,
        };
        AnswerHost.Children.Add(border);
    }

    private void AddRule()
    {
        AnswerHost.Children.Add(new Border
        {
            Height = 1,
            Background = Res("DividerStrokeColorDefaultBrush"),
            Margin = new Thickness(0, 10, 0, 10),
        });
    }

    /// <summary>
    /// 行内：**粗体**、`代码`、[文字](绝对链接)，以及回答里真会出现的 &lt;mark&gt; 高亮与 &lt;br&gt;。
    /// 其余 HTML 标签一律剥掉只留字（实测官方回答会夹 &lt;mark&gt;，原样显示会难看）；
    /// 找不到配对的记号就当普通字符继续攒，流式半截的正文因此不会整段消失。
    /// 攒出来的那一段纯文本里还要涂色：<b>只涂这一格里被搜到的那"一处"</b>——
    /// 命中序号按文档顺序在这一铺里一路数过去（<c>_markCursor</c>），数到第 <c>_markActive</c> 处才上色，
    /// 与问题那一排、视频卡标题共用同一份序号，页面才知道整段对话一共几处、当下第几处。
    /// 涂法与 &lt;mark&gt; 同一档：加粗 + 强调色文字刷。
    /// </summary>
    private void AddInlines(TextBlock block, string text)
    {
        int i = 0;
        bool marked = false;
        StringBuilder literal = new();
        Brush accent = Res("AccentTextFillColorPrimaryBrush");

        void Style(Run run)
        {
            if (marked)
            {
                run.FontWeight = FontWeights.SemiBold;
                run.Foreground = accent;
            }
        }

        // 纯文本那一截：先数一共几处、第几处的下标在哪，只有该涂那一处时才把它切成三枚 Run。
        // 没轮到这一截就整截一枚普通 Run（一个字符的词把千把字切成千枚 Run 那种事不会再发生）。
        void AddLiteral()
        {
            if (literal.Length == 0)
            {
                return;
            }

            string plain = literal.ToString();
            literal.Clear();

            (int hits, int position) = _markWord.Length == 0
                ? (0, -1)
                : HighlightText.Locate(plain, _markWord, _markActive - _markCursor);

            _markCursor += hits;
            if (position < 0)
            {
                var only = new Run { Text = plain };
                Style(only);
                block.Inlines.Add(only);
                return;
            }

            if (position > 0)
            {
                var before = new Run { Text = plain[..position] };
                Style(before);
                block.Inlines.Add(before);
            }

            block.Inlines.Add(new Run
            {
                Text = plain.Substring(position, _markWord.Length),
                FontWeight = FontWeights.SemiBold,
                Foreground = accent,
            });

            _markHost = block;   // 该涂的那处落在这枚块上：页面跳转量它，不量整格

            int after = position + _markWord.Length;
            if (after < plain.Length)
            {
                var rest = new Run { Text = plain[after..] };
                Style(rest);
                block.Inlines.Add(rest);
            }
        }

        void FlushLiteral() => AddLiteral();

        while (i < text.Length)
        {
            char current = text[i];

            if (current == '<')
            {
                int end = text.IndexOf('>', i + 1);
                if (end > i + 1 && end - i <= 24)
                {
                    string tag = text[(i + 1)..end].Trim().TrimEnd('/').ToLowerInvariant();
                    if (tag == "mark")
                    {
                        FlushLiteral();
                        marked = true;
                        i = end + 1;
                        continue;
                    }

                    if (tag == "/mark")
                    {
                        FlushLiteral();
                        marked = false;
                        i = end + 1;
                        continue;
                    }

                    if (tag == "br")
                    {
                        literal.Append('\n');
                        i = end + 1;
                        continue;
                    }

                    if (tag.Length > 0 && (char.IsLetter(tag[0]) || tag[0] == '/'))
                    {
                        i = end + 1;
                        continue;
                    }
                }
            }

            // 行内兜底：整行只有一枚 {{词}} 的那种由 TryConclusion 提成抬头块（见 AddConclusion），
            // 走到这里的是"词夹在句子里"的那一路——本仓没这条规则时它整串原样上屏，
            // 屏幕上那个 "{有}" 就是这么来的（原文是 {{有}}）。
            if (text.AsSpan(i).StartsWith("{{", StringComparison.Ordinal))
            {
                int end = text.IndexOf("}}", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    FlushLiteral();
                    var run = new Run
                    {
                        Text = text[(i + 2)..end],
                        FontWeight = FontWeights.SemiBold,
                    };
                    Style(run);
                    block.Inlines.Add(run);
                    i = end + 2;
                    continue;
                }
            }

            if (text.AsSpan(i).StartsWith("**", StringComparison.Ordinal))
            {
                int end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    FlushLiteral();
                    var run = new Run
                    {
                        Text = text[(i + 2)..end],
                        FontWeight = FontWeights.SemiBold,
                    };
                    Style(run);
                    block.Inlines.Add(run);
                    i = end + 2;
                    continue;
                }
            }

            if (current == '`')
            {
                int end = text.IndexOf('`', i + 1);
                if (end > i + 1)
                {
                    FlushLiteral();
                    var run = new Run
                    {
                        Text = text[(i + 1)..end],
                        FontFamily = CodeFont,
                    };
                    Style(run);
                    block.Inlines.Add(run);
                    i = end + 1;
                    continue;
                }
            }

            if (current == '[')
            {
                int close = text.IndexOf(']', i + 1);
                if (close > i + 1 && close + 1 < text.Length && text[close + 1] == '(')
                {
                    int paren = text.IndexOf(')', close + 2);
                    if (paren > close + 2 &&
                        Uri.TryCreate(text[(close + 2)..paren], UriKind.Absolute, out Uri? uri))
                    {
                        FlushLiteral();
                        var link = new Hyperlink { NavigateUri = uri };
                        if (marked)
                        {
                            link.FontWeight = FontWeights.SemiBold;
                            link.Foreground = accent;
                        }

                        link.Inlines.Add(new Run { Text = text[(i + 1)..close] });
                        block.Inlines.Add(link);
                        i = paren + 1;
                        continue;
                    }
                }
            }

            literal.Append(current);
            i++;
        }

        FlushLiteral();
    }

    /// <summary>整行只有 <c>{{…}}</c> 的那一行（一句话结论）。行尾带空格也算这一路，先裁掉再看。</summary>
    private static bool TryConclusion(string trimmed, out string text)
    {
        string line = trimmed.TrimEnd();
        text = line.StartsWith("{{", StringComparison.Ordinal) && line.EndsWith("}}", StringComparison.Ordinal) &&
            line.Length > 4 && line.IndexOf("{{", 2, StringComparison.Ordinal) < 0
                ? line[2..^2].Trim()
                : string.Empty;
        return text.Length > 0;
    }

    /// <summary>
    /// 一句话结论那一行。服务端记号是 <c>{{…}}</c>，实测三例（<c>{{有}}</c> / <c>{{会}}</c> /
    /// <c>{{尚未修复}}</c>）都在答案最前、独占一行，后面紧跟换行——它是"先给结论"那一枚抬头，
    /// 不是行内加粗。照官方那枚的档：比正文大一档、再粗一号，底下空一截再接正文。
    /// （量的口径：两张截图里各取"有"与正文首字的墨迹高，官方 21:19≈1.11，我们正文 14 → 16；
    /// 官方那行到正文首行的行距约是两个正文行距，落在这里就是 24 行高 + 12 下边距。）
    /// </summary>
    private void AddConclusion(string text)
    {
        TextBlock block = NewBodyBlock();
        block.FontSize = 16;
        block.LineHeight = 24;
        block.FontWeight = FontWeights.Bold;
        block.Margin = new Thickness(0, 0, 0, 12);
        AddInlines(block, text);
        AnswerHost.Children.Add(block);
    }

    private static bool TryHeading(string trimmed, out int level, out string text)
    {
        level = 0;
        while (level < trimmed.Length && trimmed[level] == '#')
        {
            level++;
        }

        if (level is > 0 and <= 6 && level < trimmed.Length && trimmed[level] == ' ')
        {
            text = trimmed[(level + 1)..].Trim().TrimEnd('#').Trim();
            return text.Length > 0;
        }

        text = string.Empty;
        return false;
    }

    private static bool TryBullet(string raw, string trimmed, out int indent, out string text)
    {
        if (trimmed.Length >= 2 &&
            (trimmed[0] == '-' || trimmed[0] == '*' || trimmed[0] == '+') &&
            trimmed[1] == ' ')
        {
            int spaces = raw.Length - trimmed.Length;
            indent = Math.Clamp(spaces / 2, 0, 3);
            text = trimmed[2..].Trim();
            return text.Length > 0;
        }

        indent = 0;
        text = string.Empty;
        return false;
    }

    private static bool TryOrdered(string trimmed, out string marker, out string text)
    {
        int at = trimmed.IndexOf(' ');
        if (at > 1 && at <= 4)
        {
            string head = trimmed[..at];
            char tail = head[^1];
            string digits = head[..^1];
            if ((tail == '.' || tail == ')') &&
                digits.Length > 0 &&
                digits.All(char.IsDigit))
            {
                marker = head;
                text = trimmed[(at + 1)..].Trim();
                return text.Length > 0;
            }
        }

        marker = string.Empty;
        text = string.Empty;
        return false;
    }

    private static bool IsRule(string trimmed) =>
        trimmed.Length >= 3 &&
        (trimmed.All(static c => c == '-') ||
         trimmed.All(static c => c == '*') ||
         trimmed.All(static c => c == '_'));
}
