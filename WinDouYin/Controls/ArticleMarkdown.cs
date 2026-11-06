
using System.Text;
using System.Text.RegularExpressions;

namespace WinDouYin.Controls;

/// <summary>
/// 长文 markdown 的切块规则（纯逻辑、不碰 UI，便于单独跑验证）。
/// 只认长文实际用到的那点语法：空行分段、<c>**粗体**</c>、<c>![说明](url width= height=)</c>、
/// 单独成段的 <c>**1**</c> 小节号，以及紧跟图片、整段被括号包住的图注。
/// 别拿它当通用 markdown 用。
/// </summary>
internal static class ArticleMarkdown
{
    internal enum BlockKind
    {
        Text,
        Section,
        Image,
        Caption,
    }

    /// <summary>行内片段：长文的强调只有粗体一档，所以每条 run 只带一个开关。</summary>
    internal readonly record struct Run(string Text, bool Bold);

    /// <summary>
    /// 一块正文。<see cref="Runs"/> 只对 Text/Caption 有意义；
    /// <see cref="Width"/>/<see cref="Height"/> 是图片的原始像素（作者写在 markdown 尾巴上），其它块为 0。
    /// </summary>
    internal sealed record Block(
        BlockKind Kind,
        string Text,
        IReadOnlyList<Run> Runs,
        string Url,
        int Width,
        int Height);

    /// <summary><c>![说明](url width=1080 height=607)</c>：地址里没有空格，宽高是可选的尾巴。</summary>
    private static readonly Regex ImagePattern = new(
        @"^!\[[^\]]*\]\((?<url>\S+?)(?:\s+width=(?<w>\d+))?(?:\s+height=(?<h>\d+))?\)\s*$",
        RegexOptions.Compiled);

    /// <summary>小节号：整段只有 <c>**1**</c> 这种写法，最多两位数。</summary>
    private static readonly Regex SectionPattern = new(
        @"^\*\*(?<n>\d{1,2})\*\*$",
        RegexOptions.Compiled);

    /// <summary>markdown → 块序列。空行分段；图独占一段；整段只有加粗数字的按小节号排。</summary>
    internal static List<Block> Parse(string markdown)
    {
        var blocks = new List<Block>();
        if (string.IsNullOrEmpty(markdown))
        {
            return blocks;
        }

        var paragraph = new StringBuilder();
        foreach (string rawLine in markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            string line = rawLine.Trim();

            if (line.Length == 0 || line is "<br/>" or "<br>" or "<br />")
            {
                Flush(paragraph, blocks);
                continue;
            }

            Match image = ImagePattern.Match(line);
            if (image.Success)
            {
                Flush(paragraph, blocks);
                blocks.Add(new Block(
                    BlockKind.Image,
                    string.Empty,
                    [],
                    image.Groups["url"].Value,
                    Number(image.Groups["w"]),
                    Number(image.Groups["h"])));
                continue;
            }

            Match section = SectionPattern.Match(line);
            if (section.Success)
            {
                Flush(paragraph, blocks);
                blocks.Add(new Block(BlockKind.Section, section.Groups["n"].Value, [], string.Empty, 0, 0));
                continue;
            }

            paragraph.Append(line);
        }

        Flush(paragraph, blocks);
        MarkCaptions(blocks);
        return blocks;
    }

    /// <summary>
    /// 紧跟在图片后面、整段被括号包住的那一段是图注（"（台籍战俘……图源：网络）"）。
    /// 判据收得很窄：必须挨着图、必须成对括号、不能太长，宁可漏判也不要错吃正文。
    /// </summary>
    private static void MarkCaptions(List<Block> blocks)
    {
        for (int i = 1; i < blocks.Count; i++)
        {
            Block current = blocks[i];
            if (current.Kind != BlockKind.Text || blocks[i - 1].Kind != BlockKind.Image)
            {
                continue;
            }

            string text = current.Text.Trim();
            if (text.Length is < 4 or > 220)
            {
                continue;
            }

            bool wrapped = (text[0] == '（' && text[^1] == '）') || (text[0] == '(' && text[^1] == ')');
            if (wrapped)
            {
                blocks[i] = current with { Kind = BlockKind.Caption };
            }
        }
    }

    private static void Flush(StringBuilder paragraph, List<Block> blocks)
    {
        if (paragraph.Length == 0)
        {
            return;
        }

        string text = paragraph.ToString();
        blocks.Add(new Block(BlockKind.Text, text, SplitRuns(text), string.Empty, 0, 0));
        paragraph.Clear();
    }

    /// <summary>按 <c>**</c> 成对切段，落单的星号原样留在文字里，不当成格式。</summary>
    private static List<Run> SplitRuns(string text)
    {
        var runs = new List<Run>();
        bool bold = false;
        int start = 0;

        for (int i = 0; i + 1 < text.Length; i++)
        {
            if (text[i] != '*' || text[i + 1] != '*')
            {
                continue;
            }

            if (i > start)
            {
                runs.Add(new Run(text[start..i], bold));
            }

            bold = !bold;
            i++;
            start = i + 1;
        }

        if (start < text.Length)
        {
            runs.Add(new Run(text[start..], bold));
        }

        return runs;
    }

    private static int Number(Group group) =>
        group.Success && int.TryParse(group.Value, out int value) ? value : 0;
}
