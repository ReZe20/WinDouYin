using WinDouYin.Contracts;

namespace WinDouYin;

/// <summary>
/// 取数后端的组合根：界面侧（App.xaml.cs / Mcp Program.cs）只要调一次 <see cref="Attach"/>，
/// 之后全工程只认 <see cref="Douyin.Feed"/>。运行期可调 <see cref="SwitchBackendAsync"/> 热切换。
///
/// 挂上的实现来源：
///   · 装了取数后端插件（见 <see cref="PluginHost"/>：用户插件目录 / 程序目录 plugins\ / 环境变量）→ 用插件；
///   · 没有插件、插件加载失败，或者当前构建是 Native AOT（进程内托管插件不可用）→ 回退
///     <see cref="StubFeed"/>（空实现；界面各页显示空态）。
///
/// 结果记在 <see cref="Status"/> 里（<see cref="PluginHost.Status"/>），App/MCP 启动日志会各打一行。
/// </summary>
public static class DouyinBoot
{
    /// <summary>最近一次挂载/切换的结果（在 Attach 之前为 null）。</summary>
    public static BackendPluginStatus? Status => PluginHost.Status;

    /// <summary>
    /// 当前生效插件的数据根（<c>plugins-data\&lt;id&gt;</c>，GUI 与无 GUI 后端/CLI 共用同一份）；
    /// 没加载插件（空实现）时回退宿主根。
    /// </summary>
    public static string ActiveDataRoot => Status is { FromPlugin: true } st
        ? PluginHost.PluginDataRoot(st.PluginId)
        : AppPaths.HostRoot;

    /// <summary>空实现（Stub）的伪插件 id，供 <see cref="SwitchBackendAsync"/> 用。</summary>
    public const string StubId = PluginHost.StubId;

    /// <summary>
    /// 把取数门面挂到 <see cref="Douyin"/> 定位器上（幂等：挂过就什么都不做，重复调不会换实现）。
    /// 必须在第一次取数之前调，且只调一次——之后全工程只认 <see cref="Douyin.Feed"/>。
    /// 运行期换实现请用 <see cref="SwitchBackendAsync"/>。
    /// </summary>
    public static void Attach()
    {
        if (Douyin.Attached)
        {
            return;
        }

        // 随程序自带的插件（<程序目录>\plugins）先导入到唯一安装位置（用户插件目录），再扫描加载
        PluginHost.ImportBundledPlugins();
        IDouyinFeed? feed = PluginHost.CreateBackendFeed();
        Douyin.Attach(feed ?? new StubFeed());
        BackendState.WriteActivePluginId(Status is { FromPlugin: true } status ? status.PluginId : "");
    }

    /// <summary>列出已安装（扫描到）的后端插件候选。不含空实现；需要空实现用 <see cref="StubId"/>。</summary>
    public static IReadOnlyList<BackendPluginCandidate> ListBackendPlugins() => PluginHost.ListBackendPlugins();

    /// <summary>用户插件安装目录（%LOCALAPPDATA%\WinDouYin\plugins）。</summary>
    public static string UserPluginRoot => PluginHost.UserPluginRoot;

    /// <summary>
    /// 安装取数后端插件并热切换：sourcePath 支持含 plugin.json 的文件夹 / .zip 插件包 / plugin.json。
    /// 校验通过后复制到 <paramref name="installRoot"/>（默认 <see cref="UserPluginRoot"/>）/&lt;id&gt;/ 再切换。
    /// 失败抛 <see cref="InvalidOperationException"/>（人话原因）。
    /// </summary>
    public static Task<BackendPluginStatus> InstallAndSwitchAsync(
        string sourcePath, string? installRoot = null, CancellationToken ct = default) =>
        PluginHost.InstallAndSwitchAsync(sourcePath, installRoot, ct);

    /// <summary>
    /// 运行期热切换取数后端：<paramref name="pluginId"/> 为插件 id，或 <see cref="StubId"/> 切到空实现。
    /// 传当前同一个 id 会从磁盘重新加载（用于插件 dll 已更新后热重载）。
    /// 成功后 <see cref="Douyin.Feed"/> 已是新门面，<see cref="Douyin.FeedChanged"/> 已抬；
    /// 失败抛 <see cref="InvalidOperationException"/>，当前门面保持不变。
    /// 会话还原/登录态刷新由宿主（App）在 FeedChanged 里做，这里不碰网络。
    /// </summary>
    public static Task<BackendPluginStatus> SwitchBackendAsync(string pluginId, CancellationToken ct = default) =>
        PluginHost.SwitchBackendAsync(pluginId, ct);

    /// <summary>删除一个已安装的内容插件（生效中的先切空实现）；失败抛 InvalidOperationException。</summary>
    public static Task UninstallPluginAsync(string pluginId, CancellationToken ct = default) =>
        PluginHost.UninstallPluginAsync(pluginId, ct);
}
