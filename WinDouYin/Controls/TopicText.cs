using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace WinDouYin.Controls;

/// <summary>
/// 正文里的 #话题：从 <c>#</c> 起，到下一个 <c>#</c> 或空白为止算一段（光一个 <c>#</c> 不算话题，按正文排）。
/// 两个地方共用这一份：画面左下那块信息区（<see cref="VideoInfoControl"/>）与右侧面板「详情」页的标题
/// （<see cref="VideoDetailPanel"/>），口径与配色只在这里写一次。
/// <para>Win 档：话题做成 <see cref="Hyperlink"/>——前景就是系统给的主题强调色（悬停/按下各有一档变体、
/// 自带手形与焦点框），下划线不画（官方标题里的话题没有那道线，与评论区 @ 提及同一个口径）；
/// 点击把整段（连 #）交给调用方去搜。</para>
/// <para>Uno 档：富文本家族残缺，退化成同色（<c>AccentTextFillColorPrimaryBrush</c>）+ SemiBold 的纯文字，
/// 不可点——与 <see cref="EmojiText"/> 的 @提及 在那一档的处理一致。</para>
/// </summary>
internal static class TopicText
{
    /// <summary>话题的强调色：只在 Uno 档（退化成纯文字）用得上，Win 档由 <see cref="Hyperlink"/> 自己取。</summary>
    private static Brush? Accent =>
        Application.Current.Resources["AccentTextFillColorPrimaryBrush"] as Brush;

    /// <summary>这段字里有没有话题：详情页标题据此决定还让不让选中（见 VideoDetailPanel.SetContent）。</summary>
    public static bool HasTag(string text)
    {
        for (int i = text.IndexOf('#'); i >= 0; i = text.IndexOf('#', i + 1))
        {
            if (TagEnd(text, i) > i + 1)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 把整段正文铺进 <paramref name="block"/>：普通字走 <see cref="Run"/>，
    /// <paramref name="plain"/> 非空时给普通字上色（画面左下那块要纯白，主题面板留空走主题前景）；
    /// 话题走 <see cref="Tag"/>，点击回调把含 # 的整段递出去。
    /// </summary>
    public static void Fill(TextBlock block, string text, Brush? plain, Action<string>? onTopic)
    {
        block.Inlines.Clear();

        int at = 0;
        while (at < text.Length)
        {
            int hash = text.IndexOf('#', at);
            if (hash < 0)
            {
                AddPlain(block, text[at..], plain);
                return;
            }

            if (hash > at)
            {
                AddPlain(block, text[at..hash], plain);
            }

            int end = TagEnd(text, hash);

            // 光一个 "#"（后面就是空白或结尾）不算话题，按正文走
            string span = text[hash..end];
            if (end > hash + 1)
            {
                block.Inlines.Add(Tag(span, onTopic));
            }
            else
            {
                AddPlain(block, span, plain);
            }

            at = end;
        }
    }

    /// <summary>话题那一段的结束位（不含）：从 <paramref name="hash"/> 往后，遇到下一个 # 或空白就停。</summary>
    private static int TagEnd(string text, int hash)
    {
        int end = hash + 1;
        while (end < text.Length && text[end] != '#' && !char.IsWhiteSpace(text[end]))
        {
            end++;
        }

        return end;
    }

    private static void AddPlain(TextBlock block, string text, Brush? plain)
    {
        if (text.Length == 0)
        {
            return;
        }

        var run = new Run { Text = text };
        if (plain is not null)
        {
            run.Foreground = plain;
        }

        block.Inlines.Add(run);
    }

    private static Inline Tag(string text, Action<string>? onTopic)
    {
#if HAS_UNO
        _ = onTopic;
        return new Run
        {
            Text = text,
            Foreground = Accent,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        };
#else
        var link = new Hyperlink { UnderlineStyle = UnderlineStyle.None };
        link.Inlines.Add(new Run { Text = text, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        if (onTopic is not null)
        {
            link.Click += (_, _) => onTopic(text);
        }

        return link;
#endif
    }
}
