namespace WinDouYin;

/// <summary>
/// 字节数的人话字面（原画体积、下载体积共用）：<c>"3.8 GB"</c> / <c>"812 MB"</c> / <c>"640 KB"</c>。
/// 一位小数、按 1024 进位；0 或负数给空串（调用方据此整行不摆）。
/// </summary>
internal static class ByteSize
{
    public static string Format(long bytes)
    {
        if (bytes <= 0)
        {
            return string.Empty;
        }

        const long Kb = 1024;
        const long Mb = Kb * 1024;
        const long Gb = Mb * 1024;

        return bytes >= Gb
            ? (bytes / (double)Gb).ToString("0.0") + " GB"
            : bytes >= Mb
                ? (bytes / (double)Mb).ToString("0.0") + " MB"
                : bytes >= Kb
                    ? (bytes / (double)Kb).ToString("0.0") + " KB"
                    : bytes + " B";
    }
}
