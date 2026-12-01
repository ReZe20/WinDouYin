namespace WinDouYin;

/// <summary>
/// 抖音式计数：不足一万照抄，一万以上收成 w（官方竖排就是带一位小数的 w），亿以上收成 亿。
/// </summary>
internal static class CountText
{
    public static string Format(int count)
    {
        if (count < 10_000)
        {
            return count.ToString();
        }

        return count < 100_000_000
            ? Trim(count / 10_000.0) + "w"
            : Trim(count / 100_000_000.0) + "亿";
    }

    /// <summary>
    /// 中文档（万/亿），官方口径的那一版。口径照 2026-10-20 官方主页实测：
    /// 万档**保留一位小数**（「1677.0万」），亿档才把 .0 收掉（「1.5亿」）。
    /// 与 <see cref="Format"/> 分开是有意的——搜索位官方用「万」但项目里那处仍是 w（第五十四轮记的未改项），
    /// 谁要切中文档改调用点就行，别把这枚方法改回 w。
    /// 窄卡并排四枚计数要省字宽时改用 <see cref="FormatCnCompact(int)"/>，别动这枚。
    /// </summary>
    public static string FormatCn(int count) => FormatCn((long)count);

    /// <summary>
    /// 紧凑中文档：给一张卡上并排的四枚计数用。与 <see cref="FormatCn(long)"/> 同单位、同样保留非零小数，
    /// 只把万档末尾不带信息的 ".0" 收掉（「1677.0万」→「1677万」，「1.2万」不动），
    /// 每项省两三个字宽。官方主页那种"万档恒留一位小数"的写法仍由 <see cref="FormatCn(long)"/> 供其它页面。
    /// </summary>
    public static string FormatCnCompact(int count) => FormatCnCompact((long)count);

    /// <summary>
    /// long 档：短剧的 <c>play_vv</c> 实测 2057492471（2026-10-26），再涨就过 int 上限，
    /// 用 int 收会把一枚计数顶成负数。万/亿口径与上面那枚完全一致。
    /// </summary>
    public static string FormatCn(long count)
    {
        if (count < 10_000)
        {
            return count.ToString();
        }

        return count < 100_000_000
            ? (count / 10_000.0).ToString("F1") + "万"
            : Trim(count / 100_000_000.0) + "亿";
    }

    /// <summary><see cref="FormatCnCompact(int)"/> 的 long 档，口径与上面对齐。</summary>
    public static string FormatCnCompact(long count)
    {
        if (count < 10_000)
        {
            return count.ToString();
        }

        return count < 100_000_000
            ? Trim(count / 10_000.0) + "万"
            : Trim(count / 100_000_000.0) + "亿";
    }

    private static string Trim(double value)
    {
        string text = value.ToString("F1");
        return text.EndsWith(".0", StringComparison.Ordinal) ? text[..^2] : text;
    }
}
