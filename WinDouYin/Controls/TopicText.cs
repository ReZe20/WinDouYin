using WinDouYin.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace WinDouYin.Controls;

/// <summary>
/// 正文里的行内链：<c>#话题</c> 与 <c>@提及</c> 一起铺，口径与配色只在这里写一次。
/// 三处共用这一份：画面左下那块信息区（<see cref="VideoInfoControl"/>）、
/// 右侧面板「详情」页的标题（<see cref="VideoDetailPanel"/>），以及视频信息弹窗的标题。
/// <para>话题：从 <c>#</c> 起，到下一个 <c>#</c> 或空白为止算一段（光一个 <c>#</c> 不算话题，按正文排）。</para>
/// <para>提及：服务端 <c>text_extra</c> 里 <c>type=0</c> 那族给的下标（UTF-16，含前导 @）——
/// 与评论区的 @ 同一条规则；没给下标就按普通字排，不自己猜。</para>
/// <para>Win 档：两样都做成 <see cref="Hyperlink"/>——前景取系统给的主题强调色/链接色
/// （悬停/按下各有一档变体、自带手形与焦点框），下划线不画（官方标题里的话题与提及都没有那道线）；
/// 点击把整段（连 # / 带 @）交给调用方去搜/开主页。</para>
/// <para>Uno 档：话题退化成同色（<c>AccentTextFillColorPrimaryBrush</c>）+ SemiBold 的纯文字，不可点
/// ——与 <see cref="EmojiText"/> 的 @提及 在那一档的处理一致；提及照走 <see cref="Hyperlink"/>
/// （Uno 7 已实现，与 EmojiText.MentionInline 同一套），调用方没接回调时就是纯文字。</para>
/// </summary>
internal static class TopicText
{
    /// <summary>话题的强调色：只在 Uno 档（退化成纯文字）用得上，Win 档由 <see cref="Hyperlink"/> 自己取。</summary>
    private static Brush? Accent =>
        Application.Current.Resources["AccentTextFillColorPrimaryBrush"] as Brush;

    /// <summary>
    /// 这段字里有没有可点的链接（话题或服务端给了下标的提及）：
    /// 视频信息弹窗/详情页标题据此决定还让不让选中——可选中那一档会先把指针交给选择器，链接点不动。
    /// </summary>
    public static bool HasTag(string text, IReadOnlyList<CommentMentionItem>? mentions = null)
    {
        if (mentions is { Count: > 0 })
        {
            return true;
        }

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
    /// 话题走 <see cref="Tag"/>，提及走 <see cref="Mention"/>。
    /// <paramref name="mentions"/> 是服务端 <c>text_extra</c> 的 <c>type=0</c> 那一族（可为空）；
    /// 提及段与话题段按正文顺序排，互相不重叠——落进提及里的 <c>#</c> 当提及的一部分，不再当话题。
    /// </summary>
    public static void Fill(
        TextBlock block,
        string text,
        Brush? plain,
        Action<string>? onTopic,
        IReadOnlyList<CommentMentionItem>? mentions = null,
        Action<string, string>? onMention = null)
    {
        block.Inlines.Clear();
        if (text.Length == 0)
        {
            return;
        }

        IReadOnlyList<CommentMentionItem> list = mentions ?? [];
        int mentionAt = 0;
        int at = 0;
        while (at < text.Length)
        {
            // 已经走到头/被上一段盖过去的提及不再参与
            while (mentionAt < list.Count && list[mentionAt].End <= at)
            {
                mentionAt++;
            }

            // 提及覆盖当前位（含正落在起点上的那种）：整段画成链接，下标按正文裁齐
            if (mentionAt < list.Count && list[mentionAt].Start <= at)
            {
                CommentMentionItem mention = list[mentionAt];
                int end = Math.Min(mention.End, text.Length);
                if (end > at)
                {
                    block.Inlines.Add(Mention(text[at..end], mention.SecUid, onMention));
                }

                at = end;
                mentionAt++;
                continue;
            }

            // 下一个真正的话题起点（光一个 "#" 跳过）
            int hash = -1;
            for (int i = text.IndexOf('#', at); i >= 0; i = text.IndexOf('#', i + 1))
            {
                if (TagEnd(text, i) > i + 1)
                {
                    hash = i;
                    break;
                }
            }

            // 先铺到「下一个提及起点 / 话题起点」之前
            int stop = text.Length;
            if (mentionAt < list.Count)
            {
                stop = Math.Min(stop, Math.Max(list[mentionAt].Start, at));
            }

            if (hash >= 0)
            {
                stop = Math.Min(stop, hash);
            }

            if (stop > at)
            {
                AddPlain(block, text[at..stop], plain);
                at = stop;
                continue;
            }

            if (hash == at)
            {
                int end = TagEnd(text, hash);
                block.Inlines.Add(Tag(text[hash..end], onTopic));
                at = end;
                continue;
            }

            // 认不出的起点（畸形下标等）：按一个字走，别让循环卡住
            AddPlain(block, text[at..(at + 1)], plain);
            at++;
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

    /// <summary>
    /// 一段 @提及：<see cref="Hyperlink"/> 包住正文里那截原字（含前导 @），不画下划线；
    /// 点击把被提及人的 sec_uid 与昵称（不含 @）交给调用方，与评论区 <see cref="EmojiText"/> 里那套提及链接同口径。
    /// 没有 sec_uid 或调用方没接回调时就是普通字——宁可留成文字，也别画一条点了打不开的链接。
    /// </summary>
    private static Inline Mention(string text, string secUid, Action<string, string>? onMention)
    {
        if (secUid.Length == 0 || onMention is null)
        {
            return new Run { Text = text };
        }

        string nickname = text.StartsWith('@') ? text[1..] : text;
        var link = new Hyperlink { UnderlineStyle = UnderlineStyle.None };
        link.Inlines.Add(new Run { Text = text });
        link.Click += (_, _) => onMention(secUid, nickname);
        return link;
    }
}
