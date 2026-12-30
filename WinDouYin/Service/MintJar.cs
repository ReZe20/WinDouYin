using Microsoft.UI.Xaml;
using WinDouYin.Service;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.Contracts;
using WinDouYin.Controls;
#if !HAS_UNO
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
#endif

namespace WinDouYin.Service;

/// <summary>
/// 隐藏铸罐页：一块**看不见的** WebView2，作为宿主平台能力给插件登录流程用。
/// 这里只做机械动作：开/关页、导航、执行脚本、读/清 cookie、把页面发出的网络请求交给调用方，
/// 以及登录证书头（securitySDK）的签发与 guard 材料采集。
/// **不含任何抖音业务知识**：铸罐走哪几页、清不清旧罐、点不点登录、哪些 cookie 算齐、
/// 重试几次、多久内的罐可沿用、浏览器起不来怎么兜底——全在插件（WinDouYin.Douyin）里。
/// </summary>
internal sealed partial class MintJar : IPassportGuardHost
{
#if HAS_UNO
    // Skia 档没有 WebView2（登录走 Platform\LoginWebView.Stage.cs 的采集器），这一档直接说不可用，
    // 上层据此转可见登录框。放在同一枚文件里，Uno 头不必再维护一份替身。
    public MintJar(Panel host)
    {
    }

    public Task<HiddenPageResult> OpenHiddenPageAsync(CancellationToken ct = default) =>
        Task.FromResult(new HiddenPageResult(false, "本平台没有内嵌浏览器，改用官方登录窗口"));

    public Task CloseHiddenPageAsync() => Task.CompletedTask;

    public Task NavigateHiddenAsync(string url, CancellationToken ct = default) => Task.CompletedTask;

    public Task<string> ExecuteHiddenScriptAsync(string script, CancellationToken ct = default) =>
        Task.FromResult("\"\"");

    public Task<IReadOnlyList<SessionCookie>> ReadHiddenCookiesAsync(IReadOnlyList<string> urls, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SessionCookie>>([]);

    public Task ClearHiddenCookiesAsync() => Task.CompletedTask;

    public Task<HiddenBrowserRequest?> WaitForHiddenRequestAsync(
        string urlContains, string urlAlsoContains, TimeSpan timeout, CancellationToken ct = default) =>
        Task.FromResult<HiddenBrowserRequest?>(null);

    public Task<bool> CaptureGuardAsync(IReadOnlyList<SessionCookie> jar, IReadOnlyList<SessionCookie> session, CancellationToken ct) =>
        Task.FromResult(false);

    public bool LoginGuardCaptured => false;

    public void ResetLoginGuard()
    {
    }

    public void ReleaseLoginPage()
    {
    }

    public Task<PassportCertHeader?> IssueCertHeaderAsync(string path, CancellationToken ct) =>
        Task.FromResult<PassportCertHeader?>(null);

    public Task<bool> AcceptGuardResponseAsync(PassportCertHeader used, string rawHeaders, CancellationToken ct) =>
        Task.FromResult(false);

    public void Invalidate()
    {
    }

    public void Dispose()
    {
    }

    /// <summary>Skia 档没有铸罐 profile，清扫是空操作。</summary>
    public static void SweepProfileOnStartup()
    {
    }

    /// <summary>Skia 档没有铸罐 profile，缓存统计/清理是空操作。</summary>
    public static long ProfileCacheSize(string profileDir) => 0;

    public static long ClearProfileCache(string profileDir) => 0;
#else
    /// <summary>
    /// 登录证书/guard 采集页：隐藏页的 securitySDK 需要一枚 douyin 页面才能就绪。
    /// （铸罐走哪几页是插件的策略，不在这里。）
    /// </summary>
    private const string GuardPageUrl = "https://www.douyin.com/user/self?from_tab_name=main&showTab=like";

    private static readonly string FolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    private static readonly string ProfileDir = Path.Combine(FolderPath, "mintjar-profile");
    private static readonly string LogPath = Path.Combine(FolderPath, "mintjar.log");
    private static readonly object LogGate = new();

    /// <summary>隐藏页最多留最近这么多发网络请求（只留 URL/UA/请求头，给插件按特征取用）。</summary>
    private const int MaxBufferedRequests = 128;

    private readonly Panel _host;
    private WebView2? _view;
    private CoreWebView2? _core;
    private CoreWebView2DevToolsProtocolEventReceiver? _requestReceiver;
    private readonly object _requestGate = new();
    private readonly List<HiddenBrowserRequest> _requests = [];
    private bool _disposed;

    public MintJar(Panel host) => _host = host;

    /// <summary>开一个隐藏铸罐页（已开着就沿用）。不导航、不清 cookie、不判成败——那些归插件。</summary>
    public async Task<HiddenPageResult> OpenHiddenPageAsync(CancellationToken ct = default)
    {
        if (_disposed)
        {
            return new HiddenPageResult(false, "铸罐器已释放");
        }

        if (_core is not null && _view is not null)
        {
            return new HiddenPageResult(true, "沿用已开的隐藏页");
        }

        if (_view is not null)
        {
            CloseView();
        }

        WebView2 view = new();
        _view = view;
        _host.Children.Add(view);
        try
        {
            await WebView2Host.WaitUntilReadyAsync(view, TimeSpan.FromSeconds(5), Note, ct);
            Directory.CreateDirectory(ProfileDir);
            var options = new CoreWebView2EnvironmentOptions
            {
                // 页面被遮挡/最小化时 Chromium 会降级渲染，脚本计时也会被掐；隐藏页要求它按前台跑完。
                AdditionalBrowserArguments =
                    "--mute-audio "
                    + "--autoplay-policy=user-gesture-required "
                    + "--disable-features=CalculateNativeWinOcclusion "
                    + "--disable-backgrounding-occluded-windows "
                    + "--disable-renderer-backgrounding "
                    + "--disable-background-timer-throttling",
            };
            // 登录/铸罐那一档勾上才把代理交给 Chromium；参数只在内核创建时读一次。
            options.AdditionalBrowserArguments = ProxyConfig.WithBrowserProxy(
                options.AdditionalBrowserArguments ?? string.Empty, ProxyConfig.ScopeWeb);
            CoreWebView2Environment env = await CoreWebView2Environment.CreateWithOptionsAsync(null, ProfileDir, options);
            CoreWebView2 core = await WebView2Host.EnsureCoreAsync(view, env, TimeSpan.FromSeconds(20), Note, ct);
            _core = core;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.IsMuted = true;
            // 抖音页面偶尔会 window.open（登录/下载）；隐藏页只要 cookie，任何新窗口都掐掉，别弹到用户面前。
            core.NewWindowRequested += static (_, e) => e.Handled = true;

            lock (_requestGate)
            {
                _requests.Clear();
            }

            // 把隐藏页发出的网络请求（只留 URL/UA/请求头）交给插件按特征取用（铸罐样本画像靠它）。
            _requestReceiver = core.GetDevToolsProtocolEventReceiver("Network.requestWillBeSent");
            _requestReceiver.DevToolsProtocolEventReceived +=
                (_, e) => OnHiddenRequest(e.ParameterObjectAsJson, core.Settings.UserAgent);
            try
            {
                await core.CallDevToolsProtocolMethodAsync("Network.enable", "{}");
            }
            catch (Exception ex)
            {
                Note("铸罐 · Network.enable 失败 " + ex.GetType().Name);
            }

            return new HiddenPageResult(true, string.Empty);
        }
        catch (OperationCanceledException)
        {
            if (_view == view)
            {
                CloseView();
            }

            throw;
        }
        catch (Exception ex)
        {
            Note("铸罐 · 隐藏页起不来 " + ex.GetType().Name + ": " + ex.Message);
            if (_view == view)
            {
                CloseView();
            }

            return new HiddenPageResult(false, ex.Message);
        }
    }

    public Task CloseHiddenPageAsync()
    {
        CloseView();
        lock (_requestGate)
        {
            _requests.Clear();
        }

        return Task.CompletedTask;
    }

    public Task NavigateHiddenAsync(string url, CancellationToken ct = default)
    {
        if (_view is { } view && Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            view.Source = uri;
        }

        return Task.CompletedTask;
    }

    public async Task<string> ExecuteHiddenScriptAsync(string script, CancellationToken ct = default) =>
        _core is { } core ? await core.ExecuteScriptAsync(script) : "\"\"";

    public async Task<IReadOnlyList<SessionCookie>> ReadHiddenCookiesAsync(IReadOnlyList<string> urls, CancellationToken ct = default)
    {
        if (_core is not { } core)
        {
            return [];
        }

        List<CoreWebView2Cookie> all = [];
        foreach (string url in urls)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            all.AddRange(await core.CookieManager.GetCookiesAsync(url));
        }

        return [.. all
            .GroupBy(static c => c.Name + "\n" + c.Domain + "\n" + c.Path, StringComparer.Ordinal)
            .Select(static g => g.Last())
            .Select(static c => new SessionCookie(
                c.Name,
                c.Value,
                c.Domain,
                c.Path.Length == 0 ? "/" : c.Path,
                c.Expires > 0 && c.Expires < 4_102_444_800 ? (long)c.Expires : 0))];
    }

    public Task ClearHiddenCookiesAsync()
    {
        _core?.CookieManager.DeleteAllCookies();
        return Task.CompletedTask;
    }

    public async Task<HiddenBrowserRequest?> WaitForHiddenRequestAsync(
        string urlContains, string urlAlsoContains, TimeSpan timeout, CancellationToken ct = default)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            if (_view is null)
            {
                return null;
            }

            lock (_requestGate)
            {
                foreach (HiddenBrowserRequest request in _requests)
                {
                    if (request.Url.Contains(urlContains, StringComparison.Ordinal)
                        && (urlAlsoContains.Length == 0 || request.Url.Contains(urlAlsoContains, StringComparison.Ordinal)))
                    {
                        return request;
                    }
                }
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return null;
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 登录会话到手后，再借一次隐藏页把**写接口的 guard 材料**取回来。
    /// 产品化登录是纯 C# 出码/轮询，没有经过 WebView2 的“登录落地”那一刻；
    /// 缺了这一步，TicketGuard 会沿用上一个号/匿名会话的旧票和旧 msToken，私信发送就回 KICK。
    /// 只读 localStorage/IndexedDB 里的安全 SDK 材料，不碰会话本体。
    /// </summary>
    public async Task<bool> CaptureGuardAsync(IReadOnlyList<SessionCookie> jar, IReadOnlyList<SessionCookie> session, CancellationToken ct)
    {
        if (_disposed || session.Count == 0 || _view is not null)
        {
            return false;
        }

        WebView2 view = new();
        _view = view;
        _host.Children.Add(view);
        try
        {
            await WebView2Host.WaitUntilReadyAsync(view, TimeSpan.FromSeconds(5), Note, ct);
            Directory.CreateDirectory(ProfileDir);
            var options = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments =
                    "--mute-audio "
                    + "--disable-features=CalculateNativeWinOcclusion "
                    + "--disable-backgrounding-occluded-windows "
                    + "--disable-renderer-backgrounding "
                    + "--disable-background-timer-throttling",
            };
            // 登录/铸罐那一档勾上才把代理交给 Chromium；参数只在内核创建时读一次。
            options.AdditionalBrowserArguments = ProxyConfig.WithBrowserProxy(
                options.AdditionalBrowserArguments ?? string.Empty, ProxyConfig.ScopeWeb);
            CoreWebView2Environment env = await CoreWebView2Environment.CreateWithOptionsAsync(null, ProfileDir, options);
            CoreWebView2 core = await WebView2Host.EnsureCoreAsync(view, env, TimeSpan.FromSeconds(20), Note, ct);
            _core = core;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.IsMuted = true;
            core.NewWindowRequested += static (_, e) => e.Handled = true;

            // 上一轮铸罐是匿名罐；这里先清 cookie，再把匿名罐 + 新会话一起灌回去。
            // guard 私钥在 localStorage，不随 cookie 清掉；票和 msToken 重新从页面取。
            core.CookieManager.DeleteAllCookies();
            foreach (SessionCookie c in jar.Concat(session))
            {
                try
                {
                    CoreWebView2Cookie cookie = core.CookieManager.CreateCookie(
                        c.Name, Uri.UnescapeDataString(c.Value), c.Domain, c.Path.Length == 0 ? "/" : c.Path);
                    if (c.ExpiresUnix > 0)
                    {
                        cookie.Expires = c.ExpiresUnix;
                    }

                    core.CookieManager.AddOrUpdateCookie(cookie);
                }
                catch
                {
                    // 单枚 cookie 属性不合法不拦整趟采集
                }
            }

            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnNav(object? sender, CoreWebView2NavigationCompletedEventArgs e)
            {
                if (e.IsSuccess)
                {
                    loaded.TrySetResult();
                }
                else
                {
                    loaded.TrySetException(new InvalidOperationException("导航失败 " + e.WebErrorStatus));
                }
            }

            core.NavigationCompleted += OnNav;
            try
            {
                view.Source = new Uri(GuardPageUrl);
                await Task.WhenAny(loaded.Task, Task.Delay(TimeSpan.FromSeconds(10), ct));
            }
            finally
            {
                core.NavigationCompleted -= OnNav;
            }

            await Task.Delay(1500, ct);
            string kick = Douyin.Feed.DecodeGuardScript(await core.ExecuteScriptAsync(Douyin.Feed.GuardExtractScript));
            Note("guard 采集 · 提取脚本 " + (kick.Length > 60 ? kick[..60] : kick));

            string json = string.Empty;
            for (int i = 0; i < 12 && json.Length == 0; i++)
            {
                await Task.Delay(700, ct);
                json = Douyin.Feed.DecodeGuardScript(await core.ExecuteScriptAsync(Douyin.Feed.GuardDrainScript));
            }

            if (json.Length == 0)
            {
                Note("guard 采集 · 页面存储里没取到材料");
                return false;
            }

            string serverData = session.Concat(jar)
                .Where(static c => c.Name == "bd_ticket_guard_server_data" && c.Value.Length > 0)
                .Select(static c => c.Value)
                .FirstOrDefault() ?? string.Empty;
            bool ok = Douyin.Feed.AdoptGuardMaterials(json, serverData);
            Note($"guard 采集 · {(ok ? "已采用" : "解析不到私钥")} · {Douyin.Feed.GuardSummary} · 指纹 {Douyin.Feed.GuardKeyFingerprint}");
            return ok;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Note("guard 采集失败 · " + ex.GetType().Name + ": " + ex.Message);
            return false;
        }
        finally
        {
            if (_view == view)
            {
                CloseView();
            }
        }
    }

    /// <summary>本次产品化登录是否已经从登录响应的 server-data 落成 guard 材料（收尾别再扫 localStorage）。</summary>
    public bool LoginGuardCaptured { get; private set; }

    public void ResetLoginGuard() => LoginGuardCaptured = false;

    /// <summary>登录收尾/取消/转官方登录框：关掉铸罐与证书页，释放那份隐藏内核。</summary>
    public void ReleaseLoginPage()
    {
        if (_view is not null)
        {
            CloseView();
        }
    }

    /// <summary>
    /// 产品化登录的 provider 路径请求前，向隐藏页的官方 securitySDK 要一枚“自动密钥”登录证书头：
    /// <c>generateCertHeaderWithAutoKey</c> 现场生成 P-256 密钥对并给出四枚 bd-ticket-guard-* 头，
    /// 服务端登录响应里的 <c>bd-ticket-guard-server-data</c> 会绑到这把公钥上。
    /// </summary>
    public async Task<PassportCertHeader?> IssueCertHeaderAsync(string path, CancellationToken ct)
    {
        if (_disposed)
        {
            return null;
        }

        CoreWebView2? core = await EnsureGuardPageCoreAsync(ct);
        if (core is null)
        {
            return null;
        }

        // ExecuteScriptAsync 不会等返回的 Promise：先把异步结果落到 window.__wyLoginCert，再轮询取回。
        string js = """
            (function () {
              window.__wyLoginCert = null;
              (async function () {
                try {
                  var sdk = window.securitySDK;
                  if (!sdk || typeof sdk.generateCertHeaderWithAutoKey !== 'function') {
                    window.__wyLoginCert = JSON.stringify({ error: 'no_security_sdk' });
                    return;
                  }
                  var h = await sdk.generateCertHeaderWithAutoKey({ path: PATH, method: 'POST' });
                  var hs = {};
                  if (h && h.certHeader) {
                    for (var k in h.certHeader) { hs[k] = String(h.certHeader[k]); }
                  }
                  window.__wyLoginCert = JSON.stringify({
                    headers: hs,
                    privateKey: (h && h.privateKey) || '',
                    publicKey: (h && h.publicKey) || ''
                  });
                } catch (e) {
                  window.__wyLoginCert = JSON.stringify({ error: String(e) });
                }
              })();
              return 'started';
            })()
            """.Replace("PATH", JsonSerializer.Serialize(path), StringComparison.Ordinal);
        await core.ExecuteScriptAsync(js);
        string text = string.Empty;
        for (int i = 0; i < 80; i++)
        {
            await Task.Delay(100, ct);
            string raw = await core.ExecuteScriptAsync("window.__wyLoginCert || ''");
            string value = Douyin.Feed.DecodeGuardScript(raw);
            if (value.Length > 0)
            {
                text = value;
                break;
            }
        }

        if (text.Length == 0)
        {
            Note("登录证书头 · 等待页面 SDK 超时");
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(text);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("error", out JsonElement err) && err.ValueKind == JsonValueKind.String)
            {
                Note("登录证书头 · 页面 SDK 返回错误 · " + err.GetString());
                return null;
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("headers", out JsonElement hs) && hs.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty hp in hs.EnumerateObject())
                {
                    if (hp.Value.ValueKind == JsonValueKind.String)
                    {
                        headers[hp.Name] = hp.Value.GetString() ?? string.Empty;
                    }
                    else if (hp.Value.ValueKind == JsonValueKind.Number)
                    {
                        headers[hp.Name] = hp.Value.GetRawText();
                    }
                }
            }

            string priv = root.TryGetProperty("privateKey", out JsonElement pv) && pv.ValueKind == JsonValueKind.String
                ? pv.GetString() ?? string.Empty
                : string.Empty;
            string pub = root.TryGetProperty("publicKey", out JsonElement pu) && pu.ValueKind == JsonValueKind.String
                ? pu.GetString() ?? string.Empty
                : string.Empty;
            if (headers.Count == 0 || priv.Length == 0 || pub.Length == 0)
            {
                Note($"登录证书头 · 空包 · 头 {headers.Count} 枚 · 私钥 {priv.Length}");
                return null;
            }

            Note($"登录证书头 · 已生成 · {path} · {headers.Count} 枚头 · 私钥 {priv.Length}");
            return new PassportCertHeader(headers, priv, pub);
        }
        catch (Exception ex)
        {
            Note("登录证书头 · 解析失败 · " + ex.GetType().Name + ": " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 登录成功响应带 <c>bd-ticket-guard-server-data</c>（base64 JSON：ticket/ts_sign/client_cert/
    /// log_id/create_time）时，把它和这次请求配对的证书私钥拼成 guard 材料落档。
    /// 不需要等页面 localStorage 自己写——那一拍只有页面 JS 拦截到响应才会发生，C# 发请求时由这里接。
    /// </summary>
    public async Task<bool> AcceptGuardResponseAsync(PassportCertHeader used, string rawHeaders, CancellationToken ct)
    {
        if (_disposed || used.PrivateKey.Length == 0)
        {
            return false;
        }

        string serverData = HeaderValue(rawHeaders, "bd-ticket-guard-server-data");
        if (serverData.Length == 0)
        {
            serverData = CookieValue(rawHeaders, "bd_ticket_guard_server_data");
        }

        if (serverData.Length == 0)
        {
            Note("guard 响应 · 没有 bd-ticket-guard-server-data");
            return false;
        }

        string msToken = string.Empty;
        string webId = string.Empty;
        string screen = string.Empty;
        if (_core is { } core)
        {
            try
            {
                await core.ExecuteScriptAsync(Douyin.Feed.GuardExtractScript);
                string exRaw = Douyin.Feed.DecodeGuardScript(
                    await core.ExecuteScriptAsync("JSON.stringify((window.__wyGuard && window.__wyGuard.extra) || null)"));
                using JsonDocument ex = JsonDocument.Parse(exRaw);
                if (ex.RootElement.ValueKind == JsonValueKind.Object)
                {
                    msToken = Str(ex.RootElement, "msToken");
                    webId = Str(ex.RootElement, "webid");
                    screen = Str(ex.RootElement, "screen");
                }
            }
            catch
            {
                // 页面 extras 取不到不影响钥匙/票据落档
            }
        }

        string inner = "{\"ec_privateKey\":" + JsonSerializer.Serialize(used.PrivateKey)
            + ",\"ec_publicKey\":" + JsonSerializer.Serialize(used.PublicKey) + "}";
        string wrapped = "{\"data\":" + JsonSerializer.Serialize(inner) + "}";
        string extra = "{\"msToken\":" + JsonSerializer.Serialize(msToken)
            + ",\"webid\":" + JsonSerializer.Serialize(webId)
            + ",\"screen\":" + JsonSerializer.Serialize(screen) + "}";
        string pageJson = "{\"items\":[{\"store\":\"page-cert\",\"key\":\"security-sdk/s_sdk_crypt_sdk\",\"value\":"
            + JsonSerializer.Serialize(wrapped) + "}],\"extra\":" + extra + "}";

        bool ok = Douyin.Feed.AdoptGuardMaterials(pageJson, serverData);
        LoginGuardCaptured = ok;
        Note($"guard 汇总响应 · {(ok ? "已采用" : "没采用")} · {Douyin.Feed.GuardSummary} · 指纹 {Douyin.Feed.GuardKeyFingerprint}");
        return ok;
    }

    private static string Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;

    private static string HeaderValue(string rawHeaders, string name)
    {
        foreach (string rawLine in rawHeaders.Split('\n'))
        {
            int colon = rawLine.IndexOf(':');
            if (colon > 0 && rawLine[..colon].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return rawLine[(colon + 1)..].Trim();
            }
        }

        return string.Empty;
    }

    private static string CookieValue(string rawHeaders, string name)
    {
        foreach (string rawLine in rawHeaders.Split('\n'))
        {
            int colon = rawLine.IndexOf(':');
            if (colon <= 0 || !rawLine[..colon].Trim().Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string body = rawLine[(colon + 1)..].Trim();
            int eq = body.IndexOf('=');
            if (eq <= 0 || !body[..eq].Trim().Equals(name, StringComparison.Ordinal))
            {
                continue;
            }

            string value = body[(eq + 1)..];
            int semi = value.IndexOf(';');
            if (semi >= 0)
            {
                value = value[..semi];
            }

            return value.Trim();
        }

        return string.Empty;
    }

    /// <summary>
    /// 保证手里有一枚带官方 securitySDK 的隐藏页：铸罐成功留下的那枚直接复用；
    /// 复用旧罐（profile 已有、页面没开）时按需开一次，等 window.securitySDK 就绪。
    /// </summary>
    private async Task<CoreWebView2?> EnsureGuardPageCoreAsync(CancellationToken ct)
    {
        if (_core is { } existing)
        {
            return existing;
        }

        if (_view is not null)
        {
            CloseView();
        }

        WebView2 view = new();
        _view = view;
        _host.Children.Add(view);
        try
        {
            await WebView2Host.WaitUntilReadyAsync(view, TimeSpan.FromSeconds(5), Note, ct);
            Directory.CreateDirectory(ProfileDir);
            var options = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments =
                    "--mute-audio "
                    + "--disable-features=CalculateNativeWinOcclusion "
                    + "--disable-backgrounding-occluded-windows "
                    + "--disable-renderer-backgrounding "
                    + "--disable-background-timer-throttling",
            };
            options.AdditionalBrowserArguments = ProxyConfig.WithBrowserProxy(
                options.AdditionalBrowserArguments ?? string.Empty, ProxyConfig.ScopeWeb);
            CoreWebView2Environment env = await CoreWebView2Environment.CreateWithOptionsAsync(null, ProfileDir, options);
            CoreWebView2 core = await WebView2Host.EnsureCoreAsync(view, env, TimeSpan.FromSeconds(20), Note, ct);
            _core = core;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.IsMuted = true;
            core.NewWindowRequested += static (_, e) => e.Handled = true;

            view.Source = new Uri(GuardPageUrl);
            for (int i = 0; i < 25; i++)
            {
                await Task.Delay(300, ct);
                if (i < 2)
                {
                    continue;
                }

                try
                {
                    string ok = await core.ExecuteScriptAsync(
                        "!!(window.securitySDK && window.securitySDK.generateCertHeaderWithAutoKey)");
                    if (ok.Contains("true", StringComparison.OrdinalIgnoreCase))
                    {
                        Note("登录证书页 · securitySDK 已就绪");
                        return core;
                    }
                }
                catch
                {
                    // 导航还没提交时脚本可能失败，继续等
                }
            }

            Note("登录证书页 · securitySDK 没等到");
            CloseView();
            return null;
        }
        catch (OperationCanceledException)
        {
            if (_view == view)
            {
                CloseView();
            }

            throw;
        }
        catch (Exception ex)
        {
            Note("登录证书页起不来 · " + ex.GetType().Name + ": " + ex.Message);
            if (_view == view)
            {
                CloseView();
            }

            return null;
        }
    }

    /// <summary>作废隐藏页：关掉当前页并清掉 guard 采用标记（引导罐缓存现在归插件管）。</summary>
    public void Invalidate()
    {
        ReleaseLoginPage();
        LoginGuardCaptured = false;
        Note("隐藏铸罐页作废，已关闭");
    }

    public void Dispose()
    {
        _disposed = true;
        CloseView();
    }

    /// <summary>
    /// 铸罐 profile 里可随时重建的缓存目录（相对 EBWebView）。
    /// **绝不能整目录删**：Local Storage / IndexedDB 里存着 security-sdk 的 guard 私钥
    /// （security-sdk/s_sdk_crypt_sdk 的 ec_privateKey），写接口的 bd-ticket-guard 签名要它；
    /// 整目录清扫把私钥删掉后，写请求只能退回自产钥匙，发私信会被服务端拒绝并把会话挤下线。
    /// </summary>
    private static readonly string[][] ProfileCacheDirs =
    [
        ["Default", "Cache"],
        ["Default", "Code Cache"],
        ["Default", "GPUCache"],
        ["Default", "DawnGraphiteCache"],
        ["Default", "DawnWebGPUCache"],
        ["Default", "Service Worker", "CacheStorage"],
        ["Default", "Service Worker", "ScriptCache"],
        ["ShaderCache"],
        ["GrShaderCache"],
        ["GPUPersistentCache"],
    ];

    private static IEnumerable<string> ProfileCachePaths(string profileDir)
    {
        foreach (string[] parts in ProfileCacheDirs)
        {
            string path = Path.Combine(profileDir, "EBWebView");
            foreach (string part in parts)
            {
                path = Path.Combine(path, part);
            }

            yield return path;
        }
    }

    /// <summary>铸罐 profile 里可重建缓存占的体积（不含 Local Storage / IndexedDB）。</summary>
    public static long ProfileCacheSize(string profileDir)
    {
        long total = 0;
        foreach (string path in ProfileCachePaths(profileDir))
        {
            total += DirectorySize(path);
        }

        return total;
    }

    /// <summary>
    /// 只清铸罐 profile 的可重建缓存，保留 Local Storage / IndexedDB 里的 guard 私钥等登录材料。
    /// 返回释放的字节数；被占用的文件跳过，下次启动再清。
    /// </summary>
    public static long ClearProfileCache(string profileDir)
    {
        long freed = 0;
        foreach (string path in ProfileCachePaths(profileDir))
        {
            freed += DeleteDirectoryTree(path);
        }

        return freed;
    }

    private static long DirectorySize(string path)
    {
        long total = 0;
        try
        {
            if (!Directory.Exists(path))
            {
                return 0;
            }

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                ReturnSpecialDirectories = false,
            };
            foreach (string file in Directory.EnumerateFiles(path, "*", options))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch
                {
                    // 单个文件读不到大小不影响其余
                }
            }
        }
        catch
        {
            // 目录不存在或不可访问：0
        }

        return total;
    }

    private static long DeleteDirectoryTree(string path)
    {
        long freed = 0;
        try
        {
            if (!Directory.Exists(path))
            {
                return 0;
            }

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                ReturnSpecialDirectories = false,
            };
            foreach (string file in Directory.EnumerateFiles(path, "*", options))
            {
                try
                {
                    long length = new FileInfo(file).Length;
                    File.Delete(file);
                    freed += length;
                }
                catch
                {
                    // 被占用/权限不足：跳过
                }
            }

            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch
            {
                // 还有删不掉的文件时保留空壳，下次再试
            }
        }
        catch
        {
            // 目录不存在或不可访问：0
        }

        return freed;
    }

    /// <summary>
    /// 启动清扫：清掉上一次铸罐留下的可重建网页缓存（Cache / Code Cache / GPU 缓存），
    /// 保留 Local Storage / IndexedDB —— 里面有 guard 私钥，整目录删会把写接口钥匙一起删掉。
    /// 放在启动时、任何 WebView2 创建之前；删不掉（另一实例在用 / 残留进程占着）就留着下次再清。
    /// </summary>
    public static void SweepProfileOnStartup()
    {
        // 另有实例在跑（含 --webprobe 子进程）就不动：那边可能正用着这份 profile，
        // 硬删会把它正在用的目录拆掉。留给下一次由它删。
        try
        {
            if (System.Diagnostics.Process.GetProcessesByName("WinDouYin").Length > 1)
            {
                Note("启动清扫 · 另有实例在跑，跳过");
                return;
            }
        }
        catch
        {
            // 数不清进程就按“没有别的实例”办
        }

        if (!Directory.Exists(ProfileDir))
        {
            return;
        }

        long freed = ClearProfileCache(ProfileDir);
        Note($"启动清扫 · 已清理铸罐 profile 缓存 {freed / (1024 * 1024)}MB（保留登录材料）");
    }

    /// <summary>
    /// 隐藏页每发网络请求只留 URL、UA 与请求头（Cookie 头剔掉）；body/响应不读不写。
    /// 插件按 URL 特征挑自己要的那发（铸罐样本画像靠它）。
    /// </summary>
    private void OnHiddenRequest(string json, string fallbackUserAgent)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("request", out JsonElement request))
            {
                return;
            }

            string url = request.TryGetProperty("url", out JsonElement u) ? u.GetString() ?? "" : "";
            if (url.Length == 0)
            {
                return;
            }

            string ua = "";
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (request.TryGetProperty("headers", out JsonElement hs) && hs.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty h in hs.EnumerateObject())
                {
                    if (h.Value.ValueKind != JsonValueKind.String || h.Name.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string value = h.Value.GetString() ?? "";
                    headers[h.Name] = value;
                    if (h.Name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                    {
                        ua = value;
                    }
                }
            }

            if (ua.Length == 0)
            {
                ua = fallbackUserAgent;
            }

            lock (_requestGate)
            {
                _requests.Add(new HiddenBrowserRequest(url, ua, headers));
                if (_requests.Count > MaxBufferedRequests)
                {
                    _requests.RemoveRange(0, _requests.Count - MaxBufferedRequests);
                }
            }
        }
        catch (JsonException)
        {
        }
        catch (Exception ex)
        {
            Note("铸罐 · 解析网络请求失败 " + ex.GetType().Name);
        }
    }

    private void CloseView()
    {
        WebView2? view = _view;
        _view = null;
        _core = null;
        if (view is null) return;
        try
        {
            _host.Children.Remove(view);
        }
        catch
        {
        }

        try
        {
            view.Close();
        }
        catch
        {
            // 内核已经没了就算了
        }
    }

    private static void Note(string line)
    {
        try
        {
            lock (LogGate)
            {
                Directory.CreateDirectory(FolderPath);
                using var stream = new FileStream(LogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(stream);
                writer.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line}");
            }
        }
        catch
        {
            // 日志写不进去不能影响登录
        }
    }
#endif
}
