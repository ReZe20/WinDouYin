#if !HAS_UNO
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace WinDouYin.Controls;

/// <summary>
/// WinUI WebView2 的启动闸门。登录框和隐藏铸罐都必须先真正进可视树、拿到 XamlRoot 和有尺寸的
/// 布局，再建内核；否则 ContentDialog 里会出现“动作已完成，但控件没交出 CoreWebView2”，
/// 而且同一个控件后面怎么重试都救不回来。
/// </summary>
internal static class WebView2Host
{
    public static async Task WaitUntilReadyAsync(
        FrameworkElement host,
        TimeSpan timeout,
        Action<string>? log,
        CancellationToken ct = default)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (host.IsLoaded && host.XamlRoot is not null && host.ActualWidth > 0 && host.ActualHeight > 0)
            {
                log?.Invoke($"宿主已就绪 · {host.ActualWidth:0}x{host.ActualHeight:0}");
                return;
            }

            await Task.Delay(50, ct);
        }

        throw new TimeoutException(
            $"WebView2 宿主没准备好（loaded={host.IsLoaded}，"
            + $"root={(host.XamlRoot is null ? "null" : "ok")}，"
            + $"size={host.ActualWidth:0}x{host.ActualHeight:0}）");
    }

    /// <summary>
    /// 先挂 CoreWebView2Initialized 再 Ensure：WinUI 的 EnsureCoreWebView2Async 返回
    /// IAsyncAction，有些投影在动作完成时还没把 CoreWebView2 属性写回来；事件里能拿到同一枚内核，
    /// 也能把初始化异常原文带出来，而不是只报一个空属性。
    /// </summary>
    public static async Task<CoreWebView2> EnsureCoreAsync(
        WebView2 view,
        CoreWebView2Environment env,
        TimeSpan timeout,
        Action<string>? log,
        CancellationToken ct = default)
    {
        if (view.CoreWebView2 is { } ready)
        {
            log?.Invoke("内核已存在，直接复用");
            return ready;
        }

        var initialized = new TaskCompletionSource<CoreWebView2>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnInitialized(WebView2 sender, CoreWebView2InitializedEventArgs args)
        {
            if (args.Exception is { } ex)
            {
                log?.Invoke("CoreWebView2Initialized 异常：" + ex.GetType().Name + ": " + ex.Message);
                initialized.TrySetException(ex);
                return;
            }

            if (sender.CoreWebView2 is { } core)
            {
                log?.Invoke("CoreWebView2Initialized 已交回内核");
                initialized.TrySetResult(core);
                return;
            }

            log?.Invoke("CoreWebView2Initialized 已触发，但属性仍为 null");
        }

        view.CoreWebView2Initialized += OnInitialized;
        try
        {
            log?.Invoke("EnsureCoreWebView2Async 开始");
            Task init = view.EnsureCoreWebView2Async(env).AsTask();
            Task first = await Task.WhenAny(init, initialized.Task, Task.Delay(timeout, ct));
            if (first == initialized.Task)
            {
                return await initialized.Task;
            }

            if (first != init)
            {
                ct.ThrowIfCancellationRequested();
                throw new TimeoutException("WebView2 内核 " + (int)timeout.TotalSeconds + " 秒没起来");
            }

            await init;
            if (view.CoreWebView2 is { } core)
            {
                log?.Invoke("EnsureCoreWebView2Async 返回内核");
                return core;
            }

            log?.Invoke("Ensure 已返回但 CoreWebView2 仍为 null，等初始化事件");
            Task second = await Task.WhenAny(initialized.Task, Task.Delay(TimeSpan.FromSeconds(5), ct));
            if (second == initialized.Task)
            {
                return await initialized.Task;
            }

            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("内核动作已完成，但控件没交出 CoreWebView2");
        }
        finally
        {
            view.CoreWebView2Initialized -= OnInitialized;
        }
    }
}
#endif
