#if !HAS_UNO
using Microsoft.UI.Dispatching;
using WinDouYin.Contracts;

namespace WinDouYin.Service;

/// <summary>
/// 宿主给插件登录流程提供的平台服务：只做 UI 线程调度、隐藏 WebView2 铸罐（MintJar）和
/// 可见 WebView2 兜底登录，不含任何业务登录逻辑。
/// </summary>
internal sealed class HostLoginServices : ILoginHostServices
{
    private readonly MintJar? _jar;
    private readonly DispatcherQueue? _ui;
    private readonly Func<string, CancellationToken, Task<WebLoginResult>>? _webLogin;

    public HostLoginServices(
        MintJar? jar,
        DispatcherQueue? ui,
        Func<string, CancellationToken, Task<WebLoginResult>>? webLogin = null)
    {
        _jar = jar;
        _ui = ui;
        _webLogin = webLogin;
    }

    public void Post(Action action)
    {
        if (_ui is null || _ui.HasThreadAccess)
        {
            action();
            return;
        }

        _ui.TryEnqueue(() => action());
    }

    public async Task<MintJarResult> MintBrowserJarAsync(bool force, CancellationToken ct = default)
    {
        if (_jar is null)
        {
            return new MintJarResult(false, 0, "宿主没有铸罐器", [], null, null);
        }

        return await _jar.EnsureForPluginAsync(force, ct).ConfigureAwait(false);
    }

    public Task<PassportBrowserSample?> WaitForLoginSampleAsync(TimeSpan timeout, CancellationToken ct = default) =>
        _jar is null ? Task.FromResult<PassportBrowserSample?>(null) : _jar.WaitForLoginSampleAsync(timeout, ct);

    public Task<WebLoginResult> RunWebLoginAsync(string url, CancellationToken ct = default)
    {
        if (_webLogin is null)
        {
            return Task.FromResult(new WebLoginResult(false, "宿主没有提供网页登录容器", []));
        }

        return _webLogin(url, ct);
    }
}
#endif
