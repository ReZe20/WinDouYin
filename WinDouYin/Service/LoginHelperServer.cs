#if !HAS_UNO
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;
using WinDouYin.Contracts;

namespace WinDouYin.Service;

/// <summary>
/// 无界面登录助手：主程序带 --login-helper 启动时只建一个移出屏幕的隐藏窗口，把现有
/// <see cref="MintJar"/>（隐藏 WebView2 铸罐/guard 证书头）通过本机 loopback 暴露给无 GUI 后端。
/// 不重写抖音签名，只是把 GUI 的平台能力借给后端进程。
/// </summary>
internal sealed class LoginHelperServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        IncludeFields = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _endpointPath;
    private readonly string _logPath;
    private readonly DispatcherQueue _queue;
    private readonly MintJar _mint;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    private Mutex? _mutex;
    private TcpListener? _listener;
    private string _token = "";

    /// <summary>多久没有任何请求就自己退出（无界面登录助手不该常驻）。</summary>
    private const int IdleTimeoutMs = 180_000;

    /// <summary>收到 <c>guard.release</c>（登录收尾关掉隐藏页）后多久退出——留一点余量给登录后可能紧跟的 guard.capture。</summary>
    private const int DrainAfterReleaseMs = 20_000;

    private long _lastActivityMs = Environment.TickCount64;
    private bool _releaseSeen;

    private LoginHelperServer(MintJar mint, DispatcherQueue queue)
    {
        _mint = mint;
        _queue = queue;
        string root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");
        Directory.CreateDirectory(root);
        _endpointPath = Path.Combine(root, "login-helper.json");
        _logPath = Path.Combine(root, "login-helper.log");
    }

    /// <summary>在 App --login-helper 分支里调用：建隐藏窗口 + MintJar + 本机服务。</summary>
    public static async Task RunAsync()
    {
        var window = new Window { Title = "WindowIn Login Helper" };
        var root = new Grid();
        var host = new Grid();
        root.Children.Add(host);
        window.Content = root;
        window.Activate();
        try
        {
            // 隐藏助手的窗口不进任务栏 / Alt+Tab / 窗口切换器（WebView2 要留着活页面，窗口不能 Hide）
            window.AppWindow.IsShownInSwitchers = false;
        }
        catch
        {
            // 旧系统不支持就算
        }

        try
        {
            window.AppWindow.MoveAndResize(new RectInt32(-32000, -32000, 320, 320));
        }
        catch
        {
            // 移出屏幕失败不挡铸罐
        }

        var mint = new MintJar(host);
        var server = new LoginHelperServer(mint, window.DispatcherQueue);
        if (!await server.StartAsync().ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await Task.Delay(Timeout.Infinite, server._cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }

        // 空闲退出：关掉隐藏窗口并结束消息循环，别把 --login-helper 进程留在后台
        await server.DisposeAsync().ConfigureAwait(false);
        try
        {
            window.Close();
        }
        catch
        {
            // 关窗失败就直接退
        }

        Microsoft.UI.Xaml.Application.Current?.Exit();
    }

    private async Task<bool> StartAsync()
    {
        _mutex = new Mutex(true, "Local\\WinDouYin.LoginHelper", out bool created);
        if (!created)
        {
            _mutex.Dispose();
            _mutex = null;
            return false;
        }

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _token = Guid.NewGuid().ToString("N");
        WriteEndpoint(port, _token);
        Log($"listening 127.0.0.1:{port}");
        Touch();
        _ = Task.Run(AcceptLoopAsync);
        _ = Task.Run(IdleWatchAsync);
        await Task.CompletedTask.ConfigureAwait(false);
        return true;
    }

    private void Touch() => Interlocked.Exchange(ref _lastActivityMs, Environment.TickCount64);

    /// <summary>
    /// 空闲退出看门狗：收到过 guard.release（登录收尾）后 DrainAfterReleaseMs 没有新请求就退；
    /// 否则 IdleTimeoutMs 没有请求就退。助手不是常驻服务，用完即走。
    /// </summary>
    private async Task IdleWatchAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            await Task.Delay(2000).ConfigureAwait(false);
            long idleMs = Environment.TickCount64 - Interlocked.Read(ref _lastActivityMs);
            bool due = (_releaseSeen && idleMs >= DrainAfterReleaseMs) || idleMs >= IdleTimeoutMs;
            if (!due)
            {
                continue;
            }

            Log((_releaseSeen ? "登录收尾后空闲 " : "空闲 ") + (idleMs / 1000) + "s，助手退出");
            try
            {
                await OnUiAsync(() => { _mint.Dispose(); return true; }).ConfigureAwait(false);
            }
            catch
            {
                // 关页失败不影响退出
            }

            _cts.Cancel();
            return;
        }
    }

    private async Task<object> ReleaseAndMarkAsync()
    {
        bool ok = await OnUiAsync(() => { _mint.ReleaseLoginPage(); return true; }).ConfigureAwait(false);
        _releaseSeen = true;
        Touch();
        return ok;
    }

    private async Task AcceptLoopAsync()
    {
        TcpListener listener = _listener!;
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log("accept: " + ex.Message);
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 64 * 1024, leaveOpen: true);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false), 64 * 1024, leaveOpen: true)
                {
                    NewLine = "\n",
                    AutoFlush = true,
                };

                string? auth = await reader.ReadLineAsync().ConfigureAwait(false);
                if (!string.Equals(auth, "auth " + _token, StringComparison.Ordinal))
                {
                    await writer.WriteLineAsync("denied").ConfigureAwait(false);
                    return;
                }

                await writer.WriteLineAsync("ok").ConfigureAwait(false);
                while (true)
                {
                    string? line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line is null)
                    {
                        return;
                    }

                    await _gate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        await writer.WriteLineAsync(await HandleRequestAsync(line).ConfigureAwait(false)).ConfigureAwait(false);
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
            }
            catch (Exception ex)
            {
                Log("client: " + ex.Message);
            }
        }
    }

    private async Task<string> HandleRequestAsync(string line)
    {
        int id = 0;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("id", out JsonElement idEl) && idEl.TryGetInt32(out int parsed))
            {
                id = parsed;
            }

            string op = root.TryGetProperty("op", out JsonElement opEl) ? opEl.GetString() ?? "" : "";
            Touch();
            object? result = op switch
            {
                "ping" => "pong",
                "setDataRoot" => SetDataRoot(root),
                "page.open" => await PageOpenAsync().ConfigureAwait(false),
                "page.close" => await PageCloseAsync().ConfigureAwait(false),
                "page.nav" => await PageNavigateAsync(root).ConfigureAwait(false),
                "page.script" => await PageScriptAsync(root).ConfigureAwait(false),
                "page.cookies" => await PageCookiesAsync(root).ConfigureAwait(false),
                "page.clear" => await PageClearCookiesAsync().ConfigureAwait(false),
                "page.request" => await PageWaitRequestAsync(root).ConfigureAwait(false),
                "guard.capture" => await GuardCaptureAsync(root).ConfigureAwait(false),
                "guard.issueCert" => await GuardIssueCertAsync(root).ConfigureAwait(false),
                "guard.accept" => await GuardAcceptAsync(root).ConfigureAwait(false),
                "guard.release" => await ReleaseAndMarkAsync().ConfigureAwait(false),
                "guard.reset" => await OnUiAsync(() => { _mint.ResetLoginGuard(); return true; }).ConfigureAwait(false),
                "guard.invalidate" => await OnUiAsync(() => { _mint.Invalidate(); return true; }).ConfigureAwait(false),
                "weblogin" => new WebLoginResult(false, "无界面登录助手暂不支持网页登录，请用扫码登录或打开桌面端", []),
                _ => throw new InvalidOperationException("未知的登录助手操作：" + op),
            };
            string json = JsonSerializer.Serialize(result, result?.GetType() ?? typeof(object), JsonOptions);
            return "{\"id\":" + id + ",\"ok\":true,\"result\":" + json + "}";
        }
        catch (Exception ex)
        {
            Log("request: " + ex.GetType().Name + ": " + ex.Message);
            return "{\"id\":" + id + ",\"ok\":false,\"error\":"
                + JsonSerializer.Serialize(ex.Message, JsonOptions) + "}";
        }
    }

    /// <summary>
    /// 把助手内取数层/guard 材料的数据根切到调用方插件的隔离目录（guard-materials.json 落在那里）。
    /// 两处都要切：助手自己那份 AppPaths（默认 ALC），以及插件 ALC 里那份 WinDouYin.Core 的 AppPaths
    /// ——插件的 GuardMaterials/TicketGuard 用的是插件 ALC 那份，不切还是写回根目录。
    /// </summary>
    private object SetDataRoot(JsonElement root)
    {
        string dir = root.TryGetProperty("dataRoot", out JsonElement d) ? d.GetString() ?? "" : "";
        if (dir.Length > 0)
        {
            AppPaths.SetDataRoot(dir);
            string pluginRoot = "";
            try
            {
                if (Douyin.Attached)
                {
                    System.Reflection.Assembly feedAssembly = Douyin.Feed.GetType().Assembly;
                    System.Runtime.Loader.AssemblyLoadContext? alc =
                        System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(feedAssembly);
                    if (alc is not null)
                    {
                        System.Reflection.Assembly core = alc.LoadFromAssemblyName(new System.Reflection.AssemblyName("WinDouYin.Core"));
                        System.Reflection.MethodInfo? setter = core.GetType("WinDouYin.AppPaths")?.GetMethod("SetDataRoot");
                        setter?.Invoke(null, [dir]);
                        pluginRoot = core.GetType("WinDouYin.AppPaths")?.GetProperty("DataRoot")?.GetValue(null) as string ?? "";
                    }
                }
            }
            catch (Exception ex)
            {
                Log("setDataRoot(plugin): " + ex.Message);
            }

            Log("dataRoot=" + dir + " pluginRoot=" + pluginRoot);
        }

        return new { ok = true, dataRoot = AppPaths.DataRoot };
    }

    private async Task<object> PageOpenAsync()
    {
        HiddenPageResult result = await OnUiAsync(() => _mint.OpenHiddenPageAsync(_cts.Token)).ConfigureAwait(false);
        return new { ok = result.Ok, note = result.Note };
    }

    private async Task<object> PageCloseAsync()
    {
        await OnUiAsync(() => _mint.CloseHiddenPageAsync()).ConfigureAwait(false);
        return new { ok = true };
    }

    private async Task<object> PageNavigateAsync(JsonElement root)
    {
        string url = root.TryGetProperty("url", out JsonElement u) ? u.GetString() ?? "" : "";
        await OnUiAsync(() => _mint.NavigateHiddenAsync(url, _cts.Token)).ConfigureAwait(false);
        return new { ok = true };
    }

    private async Task<object> PageScriptAsync(JsonElement root)
    {
        string script = root.TryGetProperty("script", out JsonElement s) ? s.GetString() ?? "" : "";
        string result = await OnUiAsync(() => _mint.ExecuteHiddenScriptAsync(script, _cts.Token)).ConfigureAwait(false);
        return new { result };
    }

    private async Task<object> PageCookiesAsync(JsonElement root)
    {
        IReadOnlyList<string> urls = root.TryGetProperty("urls", out JsonElement u)
            ? u.Deserialize<IReadOnlyList<string>>(JsonOptions) ?? []
            : [];
        IReadOnlyList<SessionCookie> cookies = await OnUiAsync(() => _mint.ReadHiddenCookiesAsync(urls, _cts.Token)).ConfigureAwait(false);
        return new { cookies };
    }

    private async Task<object> PageClearCookiesAsync()
    {
        await OnUiAsync(() => _mint.ClearHiddenCookiesAsync()).ConfigureAwait(false);
        return new { ok = true };
    }

    private async Task<object?> PageWaitRequestAsync(JsonElement root)
    {
        string contains = root.TryGetProperty("urlContains", out JsonElement a) ? a.GetString() ?? "" : "";
        string also = root.TryGetProperty("urlAlsoContains", out JsonElement b) ? b.GetString() ?? "" : "";
        int ms = root.TryGetProperty("timeoutMs", out JsonElement t) && t.TryGetInt32(out int v)
            ? Math.Clamp(v, 0, 120_000)
            : 0;
        HiddenBrowserRequest? request = await OnUiAsync(
            () => _mint.WaitForHiddenRequestAsync(contains, also, TimeSpan.FromMilliseconds(ms), _cts.Token)).ConfigureAwait(false);
        return new { request };
    }

    private async Task<object> GuardCaptureAsync(JsonElement root)
    {
        IReadOnlyList<SessionCookie> jar = root.TryGetProperty("jar", out JsonElement j)
            ? j.Deserialize<IReadOnlyList<SessionCookie>>(JsonOptions) ?? []
            : [];
        IReadOnlyList<SessionCookie> session = root.TryGetProperty("session", out JsonElement s)
            ? s.Deserialize<IReadOnlyList<SessionCookie>>(JsonOptions) ?? []
            : [];
        bool ok = await OnUiAsync(() => _mint.CaptureGuardAsync(jar, session, _cts.Token)).ConfigureAwait(false);
        return new { ok, captured = _mint.LoginGuardCaptured };
    }

    private async Task<object?> GuardIssueCertAsync(JsonElement root)
    {
        string path = root.TryGetProperty("path", out JsonElement p) ? p.GetString() ?? "" : "";
        PassportCertHeader? header = await OnUiAsync(() => _mint.IssueCertHeaderAsync(path, _cts.Token)).ConfigureAwait(false);
        return header;
    }

    private async Task<object> GuardAcceptAsync(JsonElement root)
    {
        PassportCertHeader used = root.TryGetProperty("used", out JsonElement u)
            ? u.Deserialize<PassportCertHeader>(JsonOptions) ?? new PassportCertHeader(new Dictionary<string, string>(), "", "")
            : new PassportCertHeader(new Dictionary<string, string>(), "", "");
        string raw = root.TryGetProperty("rawHeaders", out JsonElement r) ? r.GetString() ?? "" : "";
        bool ok = await OnUiAsync(() => _mint.AcceptGuardResponseAsync(used, raw, _cts.Token)).ConfigureAwait(false);
        return new { ok };
    }

    private Task<T> OnUiAsync<T>(Func<Task<T>> body)
    {
        if (_queue.HasThreadAccess)
        {
            return body();
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.TryEnqueue(async () =>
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
            tcs.TrySetException(new InvalidOperationException("登录助手 UI 队列不可用"));
        }

        return tcs.Task;
    }

    private Task<T> OnUiAsync<T>(Func<T> body) => OnUiAsync(() => Task.FromResult(body()));

    private void WriteEndpoint(int port, string token)
    {
        string temp = _endpointPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new { port, token }));
        File.Move(temp, _endpointPath, overwrite: true);
    }

    private void Log(string message)
    {
        try
        {
            File.AppendAllText(_logPath, $"{DateTime.Now:HH:mm:ss} {message}\n");
        }
        catch
        {
            // 忽略
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            _listener?.Stop();
        }
        catch
        {
            // 忽略
        }

        try
        {
            if (File.Exists(_endpointPath))
            {
                File.Delete(_endpointPath);
            }
        }
        catch
        {
            // 忽略
        }

        _mutex?.Dispose();
        _mutex = null;
        await Task.CompletedTask.ConfigureAwait(false);
    }
}
#endif
