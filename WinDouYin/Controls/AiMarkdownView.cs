using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace WinDouYin.Controls;

/// <summary>
/// AI 面板正文的轻量 markdown 渲染（右侧「AI 抖音」页那种 360 宽里用的）。
///
/// 与完整页那套 <c>AiTurnView.Markdown.cs</c> 是**两件东西，不要合并**：那一套长在 AiTurnView 里、
/// 吃它的 XAML 资源（AiBodyStyle / AiBulletStyle …），还要接流式增量与查找涂色；这一件只有
/// 「把一段已经成形的 markdown 摆成几块 TextBlock」一件事，出处在 AI 那一发的整段正文。
/// 认的记号与官方那条总结实际会用到的对齐：# 标题、整行 **粗体**（官方的小节头就长这样）、
/// 无序列表（- / * / •）、有序列表（1. 2.）、行内 **粗体** 与 `代码`；其余记号原样当正文。
/// 颜色不写死：标题吃 Primary，正文吃 Secondary，粗体只加字重——与详情页/评论同口径。
/// </summary>
public sealed partial class AiMarkdownView : StackPanel
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text),
        typeof(string),
        typeof(AiMarkdownView),
        new PropertyMetadata(string.Empty, OnTextChanged));

    private static readonly FontFamily CodeFont = new("Consolas");

    public AiMarkdownView()
    {
        Spacing = 0;
        Padding = new Thickness(0);
    }

    /// <summary>整段 markdown。流式期间由宿主节流着改，每改一次整块重摆（这段正文最多几千字，够用）。</summary>
    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((AiMarkdownView)d).Render((string?)e.NewValue ?? string.Empty);

    /// <summary>
    /// 正文里出现一枚 <c>&lt;timestamp-title timestamp="01:40" title="…"&gt;</c> 就摆成一枚可点的小卡
    /// （点一下把当前这条视频跳到那个位置）。宿主接这个事件去 seek；没接就只是一枚不动的标签。
    /// </summary>
    public event EventHandler<AiSeekRequestedEventArgs>? SeekRequested;

    private void Render(string markdown)
    {
        Children.Clear();
        if (markdown.Length == 0)
        {
            return;
        }

        // 有时间戳标签才走拆分这条路；没有就整段按 markdown 排，普通回答不多付一次正则
        if (!AiTimestamps.Contains(markdown))
        {
            RenderMarkdown(markdown);
            return;
        }

        foreach (object part in AiTimestamps.Split(markdown))
        {
            if (part is AiTimestampChip chip)
            {
                AddTimestamp(chip);
            }
            else
            {
                RenderMarkdown((string)part);
            }
        }
    }

    /// <summary>时间戳小卡：时间吃强调色、标题吃主色，整枚是按钮（悬停/按下跟其它按钮一致）。</summary>
    private void AddTimestamp(AiTimestampChip chip)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new TextBlock
        {
            Text = chip.TimeText,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = Res("AccentTextFillColorPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });

        if (chip.Title.Length > 0)
        {
            row.Children.Add(new TextBlock
            {
                Text = chip.Title,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Res("TextFillColorPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        var button = new Button
        {
            Content = row,
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(8, 3, 10, 3),
            Margin = new Thickness(0, 6, 0, 6),
            Background = Res("ControlFillColorSecondaryBrush"),
            BorderBrush = Res("ControlStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
        };
        button.Click += (_, _) => SeekRequested?.Invoke(this, new AiSeekRequestedEventArgs(chip.Seconds));
        Children.Add(button);
    }

    private void RenderMarkdown(string markdown)
    {

        string[] lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        List<string> paragraph = [];

        void Flush()
        {
            if (paragraph.Count == 0)
            {
                return;
            }

            TextBlock block = Body();
            block.Margin = new Thickness(0, 0, 0, 8);
            AddInlines(block, string.Join("\n", paragraph));
            Children.Add(block);
            paragraph.Clear();
        }

        foreach (string raw in lines)
        {
            string trimmed = raw.TrimStart();
            if (trimmed.Length == 0)
            {
                Flush();
                continue;
            }

            if (TryHeading(trimmed, out int level, out string heading))
            {
                Flush();
                TextBlock block = Body();
                block.FontSize = level <= 2 ? 15 : 14;
                block.FontWeight = FontWeights.SemiBold;
                block.Margin = Children.Count == 0 ? new Thickness(0, 0, 0, 6) : new Thickness(0, 14, 0, 6);
                AddInlines(block, heading);
                Children.Add(block);
                continue;
            }

            // 官方那套小节头是**整行粗体**（不是 #）：当标题排，否则它会和正文挤成一段
            if (trimmed.Length > 4 && trimmed.StartsWith("**", StringComparison.Ordinal)
                && trimmed.EndsWith("**", StringComparison.Ordinal)
                && trimmed.IndexOf("**", 2, StringComparison.Ordinal) == trimmed.Length - 2)
            {
                Flush();
                TextBlock block = Body();
                block.FontWeight = FontWeights.SemiBold;
                block.FontSize = 14;
                block.Margin = Children.Count == 0 ? new Thickness(0, 0, 0, 6) : new Thickness(0, 14, 0, 6);
                AddInlines(block, trimmed[2..^2]);
                Children.Add(block);
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal)
                || trimmed.StartsWith("• ", StringComparison.Ordinal))
            {
                Flush();
                AddBullet(trimmed[2..].Trim());
                continue;
            }

            paragraph.Add(raw.TrimEnd());
        }

        Flush();
    }

    private void AddBullet(string text)
    {
        var grid = new Grid { Margin = new Thickness(2, 0, 0, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var dot = new TextBlock
        {
            Text = "•",
            FontSize = 13,
            LineHeight = 20,
            Foreground = Res("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Top,
        };
        Grid.SetColumn(dot, 0);
        grid.Children.Add(dot);

        TextBlock body = Body();
        body.Margin = new Thickness(0);
        AddInlines(body, text);
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);

        Children.Add(grid);
    }

    private static TextBlock Body() => new()
    {
        FontSize = 13,
        LineHeight = 20,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true,
        Foreground = Res("TextFillColorSecondaryBrush"),
    };

    /// <summary>行内只认 **粗体** 与 `代码`；认不出闭合就原样吐（流式到一半的 ** 不该被吞掉）。</summary>
    private static void AddInlines(TextBlock block, string text)
    {
        int i = 0;
        while (i < text.Length)
        {
            int bold = text.IndexOf("**", i, StringComparison.Ordinal);
            int code = text.IndexOf('`', i);
            int next = Min(bold, code);
            if (next < 0)
            {
                block.Inlines.Add(new Run { Text = text[i..] });
                return;
            }

            if (next > i)
            {
                block.Inlines.Add(new Run { Text = text[i..next] });
            }

            if (next == bold)
            {
                int end = text.IndexOf("**", next + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    block.Inlines.Add(new Run { Text = text[next..] });
                    return;
                }

                block.Inlines.Add(new Run
                {
                    Text = text[(next + 2)..end],
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Res("TextFillColorPrimaryBrush"),
                });
                i = end + 2;
            }
            else
            {
                int end = text.IndexOf('`', next + 1);
                if (end < 0)
                {
                    block.Inlines.Add(new Run { Text = text[next..] });
                    return;
                }

                block.Inlines.Add(new Run { Text = text[(next + 1)..end], FontFamily = CodeFont });
                i = end + 1;
            }
        }
    }

    private static int Min(int a, int b) => a < 0 ? b : b < 0 ? a : Math.Min(a, b);

    private static bool TryHeading(string trimmed, out int level, out string text)
    {
        level = 0;
        text = string.Empty;
        while (level < trimmed.Length && trimmed[level] == '#')
        {
            level++;
        }

        if (level is 0 or > 4 || level >= trimmed.Length || trimmed[level] != ' ')
        {
            level = 0;
            return false;
        }

        text = trimmed[(level + 1)..].Trim();
        return text.Length > 0;
    }

    /// <summary>主题刷按 key 取；取不到就回 null（Foreground 留空＝继承，比涂成透明安全）。</summary>
    private static Brush? Res(string key) =>
        Application.Current.Resources.TryGetValue(key, out object? value) ? value as Brush : null;
}
