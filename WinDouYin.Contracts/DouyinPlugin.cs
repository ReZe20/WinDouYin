namespace WinDouYin.Contracts;

/// <summary>
/// 取数后端插件的契约版本。宿主和插件按它握手：宿主创建入口类型后先读
/// <see cref="IDouyinPlugin.Info"/> 的 <see cref="DouyinPluginInfo.ContractVersion"/>，
/// 对不上就拒载（回退空实现），不会把不兼容的插件硬挂到界面上。
///
/// 什么时候 +1：<see cref="IDouyinFeed"/> / <see cref="ISignIn"/> / <see cref="ICommentVerify"/>
/// 增删成员，或者契约里已有类型的字段/语义改了形状。只新增可选能力接口（比如
/// <see cref="IBootstrapJarSource"/>）不算破坏性变更，可以不涨。
/// </summary>
public static class DouyinPluginContract
{
    public const int Version = 1;
}

/// <summary>后端插件自述，写进日志/设置页用。</summary>
public sealed record DouyinPluginInfo(
    string Id,
    string Name,
    string Version,
    int ContractVersion,
    string? Author = null,
    string? Description = null);

/// <summary>
/// 取数后端插件的入口。插件程序集里有一个 public、无参可构造、实现本接口的类型
/// （名由插件目录里 <c>plugin.json</c> 的 <c>entryType</c> 指定），宿主创建它 → 校验
/// <see cref="DouyinPluginInfo.ContractVersion"/> → 调 <see cref="CreateFeed"/> 拿门面。
/// </summary>
public interface IDouyinPlugin
{
    DouyinPluginInfo Info { get; }

    IDouyinFeed CreateFeed();
}

/// <summary>
/// 可选能力：发一罐匿名引导 cookie（纯 HTTP 自举，不打开浏览器）。
/// 隐藏铸罐（WebView2）起不来时界面拿它兜底；不实现（比如空实现）就跳过兜底。
/// </summary>
public interface IBootstrapJarSource
{
    Task<IReadOnlyList<SessionCookie>> FetchAnonymousJarAsync(CancellationToken ct);
}

/// <summary>
/// 可选能力：插件被宿主热切换换下前的收尾（停私信推送长连接、收掉后台任务……）。
/// 宿主在换新门面之前 await 它（超时/异常都吞掉，不挡切换）；不实现则宿主自己调
/// <see cref="IDouyinFeed.StopImPush"/> 兜底。新增可选能力不算破坏性变更，不动
/// <see cref="DouyinPluginContract.Version"/>。
/// </summary>
public interface IBackendLifecycle
{
    Task ShutdownAsync();
}

/// <summary>
/// 可选能力：只读报出这份插件自己的数据目录里已经登过的账号摘要（简介/昵称/头像 URL/当前号）。
/// 向导「登录账号」页要给<b>非当前生效插件</b>也列出账号（切走以后仍能看见它登过谁）。
/// 宿主在独立可回收加载上下文里构造插件入口后直接调它：不 CreateFeed、不切当前生效插件、
/// 不改宿主数据根、不发网络请求；插件内部自己把 Core 数据根摆到 <paramref name="dataRoot"/> 再读档案。
/// 不实现就不列（只显示缓存头像/未登录），新增可选能力不动 <see cref="DouyinPluginContract.Version"/>。
/// </summary>
public interface IPluginAccountCatalog
{
    Task<IReadOnlyList<LoginAccountInfo>> ReadAccountsAsync(string dataRoot, CancellationToken ct = default);
}
