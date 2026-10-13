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

    private static string Trim(double value)
    {
        string text = value.ToString("F1");
        return text.EndsWith(".0", StringComparison.Ordinal) ? text[..^2] : text;
    }
}
