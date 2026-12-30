#if !HAS_UNO
using Microsoft.UI.Dispatching;
using WinDouYin.Contracts;

namespace WinDouYin.Service;

/// <summary>
/// 宿主给插件登录流程提供的平台服务：只做 UI 线程调度、隐藏铸罐页的原子动作（开/关/导航/脚本/cookie/等请求）、
/// 隐藏页的登录证书头能力，以及可见 WebView2 兜底登录。铸罐怎么编排、什么算合格、要不要重铸全在插件里。
/// </summary>
internal sealed class HostLoginServices : ILoginHostServices
{
    private readonly MintJar? _jar;
    private readonly DispatcherQueue? _ui;
    private readonly IVisibleLoginHost? _visible;

    public HostLoginServices(
        MintJar? jar,
        DispatcherQueue? ui,
        IVisibleLoginHost? visible = null)
    {
        _jar = jar;
        _ui = ui;
        _visible = visible;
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

    public Task<HiddenPageResult> OpenHiddenPageAsync(CancellationToken ct = default) =>
        _jar is null
            ? Task.FromResult(new HiddenPageResult(false, "宿主没有铸罐器"))
            : OnUiAsync(() => _jar.OpenHiddenPageAsync(ct));

    public Task CloseHiddenPageAsync() =>
        _jar is null ? Task.CompletedTask : OnUiAsync(() => _jar.CloseHiddenPageAsync());

    public Task NavigateHiddenAsync(string url, CancellationToken ct = default) =>
        _jar is null ? Task.CompletedTask : OnUiAsync(() => _jar.NavigateHiddenAsync(url, ct));

    public Task<string> ExecuteHiddenScriptAsync(string script, CancellationToken ct = default) =>
        _jar is null ? Task.FromResult("\"\"") : OnUiAsync(() => _jar.ExecuteHiddenScriptAsync(script, ct));

    public Task<IReadOnlyList<SessionCookie>> ReadHiddenCookiesAsync(IReadOnlyList<string> urls, CancellationToken ct = default) =>
        _jar is null
            ? Task.FromResult<IReadOnlyList<SessionCookie>>([])
            : OnUiAsync(() => _jar.ReadHiddenCookiesAsync(urls, ct));

    public Task ClearHiddenCookiesAsync(CancellationToken ct = default) =>
        _jar is null ? Task.CompletedTask : OnUiAsync(() => _jar.ClearHiddenCookiesAsync());

    public Task AddHiddenCookiesAsync(IReadOnlyList<SessionCookie> cookies, CancellationToken ct = default) =>
        _jar is null ? Task.CompletedTask : OnUiAsync(() => _jar.AddHiddenCookiesAsync(cookies, ct));

    public Task<HiddenBrowserRequest?> WaitForHiddenRequestAsync(
        string urlContains, string urlAlsoContains, TimeSpan timeout, CancellationToken ct = default) =>
        _jar is null
            ? Task.FromResult<HiddenBrowserRequest?>(null)
            : _jar.WaitForHiddenRequestAsync(urlContains, urlAlsoContains, timeout, ct);

    public Task<HiddenPageResult> ShowVisiblePageAsync(CancellationToken ct = default) =>
        _visible is null
            ? Task.FromResult(new HiddenPageResult(false, "宿主没有提供可见登录框"))
            : OnUiAsync(() => _visible.ShowVisiblePageAsync(ct));

    public Task CloseVisiblePageAsync() =>
        _visible is null ? Task.CompletedTask : OnUiAsync(() => _visible.CloseVisiblePageAsync());

    public Task NavigateVisibleAsync(string url, CancellationToken ct = default) =>
        _visible is null ? Task.CompletedTask : OnUiAsync(() => _visible.NavigateVisibleAsync(url, ct));

    public Task AddVisibleInitScriptAsync(string script, CancellationToken ct = default) =>
        _visible is null ? Task.CompletedTask : OnUiAsync(() => _visible.AddVisibleInitScriptAsync(script, ct));

    public Task<string> ExecuteVisibleScriptAsync(string script, CancellationToken ct = default) =>
        _visible is null
            ? Task.FromResult("\"\"")
            : OnUiAsync(() => _visible.ExecuteVisibleScriptAsync(script, ct));

    public Task<IReadOnlyList<SessionCookie>> ReadVisibleCookiesAsync(string url, CancellationToken ct = default) =>
        _visible is null
            ? Task.FromResult<IReadOnlyList<SessionCookie>>([])
            : OnUiAsync(() => _visible.ReadVisibleCookiesAsync(url, ct));

    public Task ClearVisibleCookiesAsync(CancellationToken ct = default) =>
        _visible is null ? Task.CompletedTask : OnUiAsync(() => _visible.ClearVisibleCookiesAsync(ct));

    public Task SetVisibleOverlayAsync(string hint, bool revealed, CancellationToken ct = default)
    {
        if (_visible is not null)
        {
            Post(() => _visible.SetVisibleOverlay(hint, revealed));
        }

        return Task.CompletedTask;
    }

    /// <summary>隐藏页/内核必须在 UI 线程上碰；插件可能从后台线程调过来，这里统一切过去。</summary>
    private Task OnUiAsync(Func<Task> body)
    {
        if (_ui is null || _ui.HasThreadAccess)
        {
            return body();
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_ui.TryEnqueue(async () =>
        {
            try
            {
                await body();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }))
        {
            tcs.TrySetException(new InvalidOperationException("宿主 UI 队列不可用"));
        }

        return tcs.Task;
    }

    /// <summary>隐藏页/内核必须在 UI 线程上碰；插件可能从后台线程调过来，这里统一切过去。</summary>
    private Task<T> OnUiAsync<T>(Func<Task<T>> body)
    {
        if (_ui is null || _ui.HasThreadAccess)
        {
            return body();
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_ui.TryEnqueue(async () =>
        {
            try
            {
                tcs.TrySetResult(await body());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }))
        {
            tcs.TrySetException(new InvalidOperationException("宿主 UI 队列不可用"));
        }

        return tcs.Task;
    }
}
#endif
