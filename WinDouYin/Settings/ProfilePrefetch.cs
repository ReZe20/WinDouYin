namespace WinDouYin;

/// <summary>
/// 主页预取的运行期开关：设置里「主页内容预读取」那枚，由 <c>SettingsViewModel</c> 在装载与改动时同步。
///
/// 与 <see cref="ImageDiskCache.Enabled"/> 分开两枚：一个是"图要不要落盘"，一个是"进页要不要多取两档"，
/// 用户可能只想关其中一件（图占盘、预取占流量与请求）。
/// </summary>
internal static class ProfilePrefetch
{
    /// <summary>默认开；关掉后进主页只取当前档，其余档切过去时才取。</summary>
    public static bool Enabled { get; set; } = true;
}
