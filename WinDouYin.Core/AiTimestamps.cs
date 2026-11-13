using System.Text.RegularExpressions;

namespace WinDouYin;

/// <summary>
/// AI 正文里那枚「时间戳小卡」：<c>&lt;timestamp-title timestamp="01:40" title="打开发动机舱检查"&gt;&lt;/timestamp-title&gt;</c>。
/// 语义就是视频进度跳转——点一下把当前这条视频跳到 <see cref="Seconds"/>。
/// <see cref="TimeText"/> 原样保留服务端给的写法（"01:40"），显示不重新格式化。
/// </summary>
public sealed record AiTimestampChip(int Seconds, string TimeText, string Title);

/// <summary>点了一枚时间戳小卡：<see cref="Seconds"/> 是落点（秒）。</summary>
public sealed class AiSeekRequestedEventArgs(int seconds) : EventArgs
{
    public int Seconds { get; } = seconds;
}

/// <summary>
/// 时间戳标签的解析（纯逻辑、不碰 UI：两个档的渲染件都调它，探针也能单独跑）。
/// 认这几种写法：
/// <list type="bullet">
/// <item><c>&lt;timestamp-title timestamp="01:40" title="…"&gt;&lt;/timestamp-title&gt;</c>（官方实录的形状，属性顺序不固定）</item>
/// <item>自闭合：<c>&lt;timestamp-title timestamp="1:02:03" title="…" /&gt;</c></item>
/// <item>单引号属性、属性名大小写混写</item>
/// </list>
/// 标签以外的一律原样交回（含 markdown 记号），由渲染件按自己那套排。
/// 时间认 <c>mm:ss</c> / <c>h:mm:ss</c> / 纯秒数；解析不出秒数的标签**整枚丢弃**（宁可少一枚按钮，不摆一枚点了没反应的）。
/// </summary>
public static class AiTimestamps
{
    private const string TagName = "timestamp-title";

    // 开标签 + 可选闭合标签（注意 [^>]*? 不能吃掉 > ；inner 用 Singleline 兜住换行）
    private static readonly Regex Tag = new(
        $@"<{TagName}\b(?<attrs>[^>]*?)(?:/>|>(?<inner>.*?)</{TagName}\s*>)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex AttrPattern = new(
        @"(?<k>[A-Za-z_][\w-]*)\s*=\s*(?<q>""|')(?<v>.*?)\k<q>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>这段正文里有没有时间戳标签（有才走拆分那条路，普通回答不多付一次正则）。</summary>
    public static bool Contains(string? text) =>
        !string.IsNullOrEmpty(text) && text.Contains("<" + TagName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 把一段正文拆成 <see cref="string"/> 与 <see cref="AiTimestampChip"/> 交替的序列（顺序即原文顺序）。
    /// 文本段不 Trim 掉首尾空行之外的东西：markdown 的空行分段要留着。
    /// </summary>
    public static IReadOnlyList<object> Split(string? text)
    {
        List<object> parts = [];
        if (string.IsNullOrEmpty(text))
        {
            return parts;
        }

        int cursor = 0;
        foreach (Match match in Tag.Matches(text))
        {
            if (match.Index > cursor)
            {
                parts.Add(text[cursor..match.Index]);
            }

            string attrs = match.Groups["attrs"].Value;
            string stamp = Attr(attrs, "timestamp");
            string title = Attr(attrs, "title");
            if (TryParseSeconds(stamp, out int seconds))
            {
                parts.Add(new AiTimestampChip(seconds, stamp.Trim(), title.Trim()));
            }
            else
            {
                // 时间认不出来的标签：连着标题一起丢，别把原文标签露在正文里
                MfLog.Write("app: AI 正文里的 timestamp-title 认不出时间「" + stamp + "」，已丢弃");
            }

            cursor = match.Index + match.Length;
        }

        if (cursor < text.Length)
        {
            parts.Add(text[cursor..]);
        }

        return parts;
    }

    /// <summary><c>mm:ss</c> / <c>h:mm:ss</c> / 纯秒数 → 秒。空白与小数位都容忍；负数与空串不算。</summary>
    public static bool TryParseSeconds(string? raw, out int seconds)
    {
        seconds = 0;
        string text = (raw ?? string.Empty).Trim();
        if (text.Length == 0 || text.StartsWith('-'))
        {
            return false;
        }

        string[] parts = text.Split(':');
        if (parts.Length > 3)
        {
            return false;
        }

        int total = 0;
        foreach (string part in parts)
        {
            if (!int.TryParse(part.Trim(), out int value) || value < 0)
            {
                return false;
            }

            total = (total * 60) + value;
        }

        seconds = total;
        return true;
    }

    /// <summary>秒 → 「01:40」/「1:02:03」（重试提示、Toast 用；正文里仍显示服务端原串）。</summary>
    public static string Format(int seconds)
    {
        int safe = Math.Max(0, seconds);
        TimeSpan span = TimeSpan.FromSeconds(safe);
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes:00}:{span.Seconds:00}";
    }

    private static string Attr(string attrs, string name)
    {
        foreach (Match match in AttrPattern.Matches(attrs))
        {
            if (string.Equals(match.Groups["k"].Value, name, StringComparison.OrdinalIgnoreCase))
            {
                return match.Groups["v"].Value;
            }
        }

        return string.Empty;
    }
}
