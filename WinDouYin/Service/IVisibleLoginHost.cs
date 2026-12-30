using WinDouYin.Contracts;

namespace WinDouYin.Service;

/// <summary>
/// 宿主可提供的一份「可见 WebView2 登录框」平台能力：只做开/关、导航、执行脚本、读写 cookie、等待层这些原子动作，
/// 由登录面板（<c>LoginPanel</c> + <c>LoginWebView</c>）实现。网页登录怎么编排（注入什么脚本、轮询什么、何时算登录成功、
/// 材料何时采集）全在插件里。
/// </summary>
internal interface IVisibleLoginHost
{
    Task<HiddenPageResult> ShowVisiblePageAsync(CancellationToken ct);

    Task CloseVisiblePageAsync();

    Task NavigateVisibleAsync(string url, CancellationToken ct);

    Task AddVisibleInitScriptAsync(string script, CancellationToken ct);

    Task<string> ExecuteVisibleScriptAsync(string script, CancellationToken ct);

    Task<IReadOnlyList<SessionCookie>> ReadVisibleCookiesAsync(string url, CancellationToken ct);

    Task ClearVisibleCookiesAsync(CancellationToken ct);

    void SetVisibleOverlay(string hint, bool revealed);
}
