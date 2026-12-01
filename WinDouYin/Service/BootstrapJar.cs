using WinDouYin.Contracts;

namespace WinDouYin.Service;

/// <summary>
/// 公开树专用空实现：私有仓的登录铸罐自举逻辑住在 WinDouYin.Douyin/Service，公开树不携带；
/// 这里保留同名公共面，让 MintJar 的公开构建能编译，运行时走空结果。
/// </summary>
public static class BootstrapJar
{
    public static Task<IReadOnlyList<SessionCookie>> FetchAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SessionCookie>>([]);
}
