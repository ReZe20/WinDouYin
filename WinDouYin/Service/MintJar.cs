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
/// 隐藏铸罐：用一块**看不见的** WebView2 打开抖音个人主页，等页面脚本把匿名身份 cookie
/// （ttwid / __ac_signature / UIFID_TEMP / web_sign_token …）种齐，再把整罐导出来当登录引导罐。
///
/// 为什么要有它（API-MAP「产品化方案」）：纯 HTTP 只拿得到 7 枚，剩下 20 多枚是脚本写的，
/// 没有同名 HTTP 接口；把网页真跑一遍是最便宜、最稳的补齐方式。罐子只用于登录握手，
/// **绝不能当长期凭据**：超过 20 分钟或登录回 ec=7 就重铸（<see cref="Invalidate"/>）。
///
/// 生命周期：首次登录时才建（<see cref="EnsureAsync"/>），铸完立刻关掉内核（峰值 ~800MB / 7 进程）；
/// profile 落在 <c>%LOCALAPPDATA%\WinDouYin\mintjar-profile</c>，与登录框、取数侧的 profile 分开。
///
/// SDK 线（JsSpike / VM 槽位对齐）仍在 tools/PassportProbe 里停着；那条线跑通后，
/// 这里就是第一个该删掉的东西——目标仍是"没有隐藏浏览器也能登录"。
/// </summary>
internal sealed partial class MintJar : IPassportGuardHost
{
#if HAS_UNO
    // Skia 档没有 WebView2（登录走 Platform\LoginWebView.Stage.cs 的采集器），铸罐这一档直接说不可用，
    // 上层据此转可见登录框。放在同一枚文件里，Uno 头不必再维护一份替身。
    public MintJar(Panel host)
    {
    }

    public Task<MintOutcome> EnsureAsync(bool force, CancellationToken ct) =>
        Task.FromResult(new MintOutcome(false, 0, "本平台没有内嵌浏览器，改用官方登录窗口", []));

    public Task<PassportBrowserSample?> WaitForLoginSampleAsync(TimeSpan timeout, CancellationToken ct = default) =>
        Task.FromResult<PassportBrowserSample?>(null);

    public Task<bool> CaptureGuardAsync(IReadOnlyList<SessionCookie> session, CancellationToken ct) =>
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
    private const string MintUrl = "https://www.douyin.com/user/self?from_tab_name=main&showTab=like";

    /// <summary>
    /// 先走一遍精选页：`web_sign_token` 是它那发文档响应种下来的（实测个人主页不一定给），
    /// 少了这枚，登录轮询很容易被回 ec=7「访问太频繁」。两页的 cookie 会累加。
    /// </summary>
    private const string JingxuanUrl = "https://www.douyin.com/jingxuan";

    /// <summary>引导罐至少要有这些，才值得拿去做登录握手；缺 __ac_signature 时 ttwid/check 都过不了。</summary>
    private static readonly string[] RequiredCookies = ["ttwid", "__ac_signature", "UIFID_TEMP", "web_sign_token"];

    /// <summary>登录会话 cookie：铸罐只该是匿名态，出现这些说明罐子被污染，直接拒绝/重铸。</summary>
    private static readonly string[] SessionCookies =
        ["sessionid", "sessionid_ss", "sid_tt", "sid_guard", "uid_tt", "passport_mfa_token"];

    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan MintTimeout = TimeSpan.FromSeconds(30);

    /// <summary>页面还没自己开登录框时，按文案点一下「登录」；只点最右、可见、无子元素的那枚。</summary>
    private const string LoginClickScript = """
        (function () {
          var all = document.querySelectorAll('div,span,button,a');
          var best = null, bx = -1;
          for (var i = 0; i < all.length; i++) {
            var e = all[i];
            if (e.childElementCount === 0 && (e.innerText || '').trim() === '登录') {
              var r = e.getBoundingClientRect();
              if (r.width >= 2 && r.height >= 2 && r.left > bx) { best = e; bx = r.left; }
            }
          }
          if (best) { best.click(); return 'clicked'; }
          return 'none';
        })()
        """;

    private static readonly string FolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    private static readonly string ProfileDir = Path.Combine(FolderPath, "mintjar-profile");
    private static readonly string JarPath = Path.Combine(FolderPath, "mint-jar.json");
    private static readonly string LogPath = Path.Combine(FolderPath, "mintjar.log");
    private static readonly object LogGate = new();

    private readonly Panel _host;
    private WebView2? _view;
    private CoreWebView2? _core;
    private CoreWebView2DevToolsProtocolEventReceiver? _requestReceiver;
    private volatile PassportBrowserSample? _sample;
    private IReadOnlyList<SessionCookie> _jar = [];
    private DateTimeOffset _mintedAt = DateTimeOffset.MinValue;
    private bool _disposed;

    public MintJar(Panel host) => _host = host;

    /// <summary>给插件登录流程用的铸罐入口：包成 Contracts 的 MintJarResult，并把本对象当 GuardSource 交出去。</summary>
    internal async Task<MintJarResult> EnsureForPluginAsync(bool force, CancellationToken ct)
    {
        MintOutcome outcome = await EnsureAsync(force, ct);
        return new MintJarResult(outcome.Ok, outcome.Count, outcome.Note, outcome.Cookies, outcome.Sample, this);
    }

    /// <summary>
    /// 懒铸：手里有 20 分钟内的罐就直接用；否则最多试两次（第一次失败多半是页面脚本还没跑完，
    /// 第二次换一次导航就能补齐）。<paramref name="force"/> 用于 ec=7/过期后重铸。
    /// </summary>
    public async Task<MintOutcome> EnsureAsync(bool force, CancellationToken ct)
    {
        if (_disposed)
        {
            return new MintOutcome(false, 0, "铸罐器已释放", []);
        }

        // 罐还没过期、调用方也没要求重铸就直接沿用。样本够不够、要不要重铸由插件的登录策略
        // 说了算（它拿 force 和 WaitForLoginSampleAsync 说话），铸罐这边不做判断。
        if (!force && _jar.Count > 0 && DateTimeOffset.UtcNow - _mintedAt < MaxAge)
        {
            return new MintOutcome(
                true,
                _jar.Count,
                $"沿用 {Math.Max(0, (int)(DateTimeOffset.UtcNow - _mintedAt).TotalMinutes)} 分钟前铸的罐",
                _jar,
                _sample);
        }

        // 先恢复浏览器铸罐：这里要的不只是 cookie，还要同一页面上真实
        // check_qrconnect 的 a_bogus 样本。纯 HTTP 自举拿不到 web_sign_token，也没有 UA/提示头一致
        // 的签名画像，扫码确认后很容易被服务端回 ec=7「访问太频繁」。
        MintOutcome last = new(false, 0, "铸罐没有开始", []);
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            last = await MintOnceAsync(attempt, force || attempt > 1, ct);
            if (last.Ok)
            {
                _jar = last.Cookies;
                _mintedAt = DateTimeOffset.UtcNow;
                SaveJar(JarPath, last.Cookies);
                Note($"浏览器铸罐成功 · {last.Count} 枚 · 样本 {(last.Sample is null ? "无" : "有")} · 已落 {JarPath}");
                return last;
            }

            Note($"浏览器铸罐第 {attempt} 次失败 · {last.Note}");
        }

        // 隐藏 WebView2 起不来时仍给扫码登录留一口气：这条兜底（纯 HTTP 自举匿名罐）由取数后端插件
        // 按可选能力 IBootstrapJarSource 提供；空实现/旧插件不提供就直接回失败。
        // 这条罐没有浏览器样本，日志明确标出来，界面上遇 ec=7 会直接切可见官方登录框。
        if (Douyin.Feed is IBootstrapJarSource bootstrapSource)
        {
            try
            {
                IReadOnlyList<SessionCookie> bootstrap = await bootstrapSource.FetchAnonymousJarAsync(ct);
                _jar = bootstrap;
                _mintedAt = DateTimeOffset.UtcNow;
                SaveJar(JarPath, bootstrap);
                Note($"浏览器铸罐不可用，退回 HTTP 自举 · {bootstrap.Count} 枚 · 无浏览器样本");
                return new MintOutcome(
                    true,
                    bootstrap.Count,
                    $"HTTP 自举（{bootstrap.Count} 枚，无浏览器样本）",
                    bootstrap,
                    null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Note("HTTP 兜底也失败 · " + ex.GetType().Name + ": " + ex.Message);
                return last;
            }
        }

        return last;
    }

    /// <summary>
    /// 等隐藏铸罐页自己发出那发带 <c>a_bogus</c> 的登录轮询样本（<c>check_qrconnect</c>）。
    /// 只做机械等待：样本已经在或等到了就返回，<paramref name="timeout"/> 内没等到返回 null。
    /// 等多久、等不到怎么办（重铸/继续/失败）是插件的登录策略，不在这儿判；
    /// 隐藏页已经关掉（不可能再有样本）时直接返回当前值，不白等。
    /// </summary>
    public async Task<PassportBrowserSample?> WaitForLoginSampleAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        if (_sample is not null || _view is null)
        {
            return _sample;
        }

        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100, ct).ConfigureAwait(false);
            if (_sample is not null || _view is null)
            {
                return _sample;
            }
        }

        return _sample;
    }

    /// <summary>
    /// 登录会话到手后，再借一次隐藏页把**写接口的 guard 材料**取回来。
    /// 产品化登录是纯 C# 出码/轮询，没有经过 WebView2 的“登录落地”那一刻；
    /// 缺了这一步，TicketGuard 会沿用上一个号/匿名会话的旧票和旧 msToken，私信发送就回 KICK。
    /// 只读 localStorage/IndexedDB 里的安全 SDK 材料，不碰会话本体。
    /// </summary>
    public async Task<bool> CaptureGuardAsync(IReadOnlyList<SessionCookie> session, CancellationToken ct)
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
            foreach (SessionCookie c in _jar.Concat(session))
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
                view.Source = new Uri(MintUrl);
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

            string serverData = session.Concat(_jar)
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

            view.Source = new Uri(MintUrl);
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

    /// <summary>下次 <see cref="EnsureAsync"/> 强制重铸（ec=7、二维码连续过期、服务端拒收时）。</summary>
    public void Invalidate()
    {
        _jar = [];
        _mintedAt = DateTimeOffset.MinValue;
        _sample = null;
        Note("引导罐作废，下次重铸");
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
            // 数不清进程就按"没有别的实例"办
        }

        if (!Directory.Exists(ProfileDir))
        {
            return;
        }

        long freed = ClearProfileCache(ProfileDir);
        Note($"启动清扫 · 已清理铸罐 profile 缓存 {freed / (1024 * 1024)}MB（保留登录材料）");
    }
    private async Task<MintOutcome> MintOnceAsync(int attempt, bool fresh, CancellationToken ct)
    {
        bool keepPage = false;
        WebView2 view = new();
        _view = view;
        _sample = null;
        _host.Children.Add(view);
        try
        {
            await WebView2Host.WaitUntilReadyAsync(view, TimeSpan.FromSeconds(5), Note, ct);
            Directory.CreateDirectory(ProfileDir);
            var options = new CoreWebView2EnvironmentOptions
            {
                // 页面被遮挡/最小化时 Chromium 会降级渲染，脚本计时也会被掐；铸罐要求它按前台跑完。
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
            // 抖音页面偶尔会 window.open（登录/下载）；铸罐只要 cookie，任何新窗口都掐掉，别弹到用户面前。
            core.NewWindowRequested += static (_, e) => e.Handled = true;

            // 抓一发浏览器自己的 check_qrconnect：登录专用 a_bogus 画像只能从真实轮询里还原。
            // 只读 URL 里的签名，不落 body/响应；值不写日志。
            _requestReceiver = core.GetDevToolsProtocolEventReceiver("Network.requestWillBeSent");
            _requestReceiver.DevToolsProtocolEventReceived +=
                (_, e) => OnRequest(e.ParameterObjectAsJson, core.Settings.UserAgent);
            try
            {
                await core.CallDevToolsProtocolMethodAsync("Network.enable", "{}");
            }
            catch (Exception ex)
            {
                Note("铸罐 · Network.enable 失败 " + ex.GetType().Name);
            }

            // 铸罐必须从匿名态起步：profile 是固定的，若上一次异常留下过登录会话就整罐清掉。
            // force（失败重铸）也整罐清：ec=7 可能正是旧 ttwid/__ac_signature 被拉黑，沿用旧罐等于白铸。
            // 清法用 DeleteAllCookies——逐枚 DeleteCookie 会被某些 cookie 属性判非法并同步抛
            // E_INVALIDARG（登录框那侧踩过）。
            IReadOnlyList<CoreWebView2Cookie> existing = await ReadCookiesAsync(core);
            bool dirty = existing.Any(c => SessionCookies.Contains(c.Name, StringComparer.OrdinalIgnoreCase) && c.Value.Length > 0);
            if (fresh || dirty)
            {
                core.CookieManager.DeleteAllCookies();
                Note($"第 {attempt} 次铸罐 · 整罐清空（{(fresh ? "失败重铸" : "发现旧登录会话")}）");
            }
            Note($"第 {attempt} 次铸罐 · 导航精选页（取 web_sign_token）");
            view.Source = new Uri(JingxuanUrl);
            IReadOnlyList<CoreWebView2Cookie> first = await WaitForAsync(
                core, static cs => cs.Any(static c => c.Name == "web_sign_token" && c.Value.Length > 0), TimeSpan.FromSeconds(12), ct);
            Note($"第 {attempt} 次铸罐 · 精选页 {(first.Any(static c => c.Name == "web_sign_token" && c.Value.Length > 0) ? "已种 web_sign_token" : "没等到 web_sign_token")}");

            // 精选页有登录入口，先在这里抓浏览器自己的轮询样本（个人主页不一定有入口）。
            if (_sample is null)
            {
                await TryCaptureSampleAsync(core, ct);
            }

            Note($"第 {attempt} 次铸罐 · 导航个人主页");
            view.Source = new Uri(MintUrl);
            IReadOnlyList<CoreWebView2Cookie> cookies = await WaitForAsync(core, LooksMinted, MintTimeout, ct);
            if (LooksMinted(cookies))
            {
                // 再等两拍收尾脚本（__ac_nonce / 其余 secsdk cookie 往往晚于导航完成）。
                await Task.Delay(2200, ct);
                cookies = await ReadCookiesAsync(core);
            }

            // 顺手让页面自己打开登录框，抓一发它签的 check_qrconnect；抓不到就退回默认画像。
            if (_sample is null)
            {
                await TryCaptureSampleAsync(core, ct);
                cookies = await ReadCookiesAsync(core);
            }

            // 浏览器自己那一发轮询（check_qrconnect 样本）可能比 cookie 晚几秒才来；铸罐这边
            // 不等它——样本到没到、等多久、等不到要不要重铸，都交给插件的登录策略
            // （它通过 WaitForLoginSampleAsync 自己等），这里只把当前抓到的样本随结果带出去。

            SessionCookie[] jar = Jar(cookies);
            string[] names = [.. jar.Select(static c => c.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
            Note($"第 {attempt} 次铸罐 · {jar.Length} 枚 · {string.Join(',', names.Take(40))}");
            if (_view != view)
            {
                return new MintOutcome(false, jar.Length, "铸罐器被释放", []);
            }

            if (!HasRequired(jar))
            {
                string missing = string.Join(',', RequiredCookies.Where(n => !jar.Any(c => c.Name == n)));
                return new MintOutcome(false, jar.Length, $"关键 cookie 没齐（缺 {missing}，共 {jar.Length} 枚）", jar);
            }

            if (jar.Any(c => SessionCookies.Contains(c.Name, StringComparer.OrdinalIgnoreCase) && c.Value.Length > 0))
            {
                return new MintOutcome(false, jar.Length, "铸出的罐里带了登录会话，已丢弃", []);
            }

            // 铸完不关页：产品化登录紧接着要在同一枚活页面的 securitySDK 里逐发生成
            // bd-ticket-guard 登录证书头（check_qrconnect 等 provider 路径）；登录收尾
            // 再由 ReleaseLoginPage 关掉。失败轮照旧立刻关，免得白占内核。
            keepPage = true;
            return new MintOutcome(true, jar.Length, "铸罐完成", jar, _sample);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Note($"第 {attempt} 次铸罐异常 · {ex.GetType().Name}: {ex.Message}");
            return new MintOutcome(false, 0, "铸罐起不了内核：" + ex.Message, []);
        }
        finally
        {
            if (_view == view && !keepPage)
            {
                CloseView();
            }
        }
    }

    private static async Task<IReadOnlyList<CoreWebView2Cookie>> ReadCookiesAsync(CoreWebView2 core)
    {
        List<CoreWebView2Cookie> all = [.. await core.CookieManager.GetCookiesAsync("https://www.douyin.com")];
        foreach (CoreWebView2Cookie cookie in await core.CookieManager.GetCookiesAsync("https://live.douyin.com"))
        {
            if (!all.Any(c => c.Name == cookie.Name && c.Domain == cookie.Domain && c.Path == cookie.Path))
            {
                all.Add(cookie);
            }
        }

        return all;
    }

    private static bool LooksMinted(IReadOnlyList<CoreWebView2Cookie> cookies)
    {
        if (cookies.Count < 20) return false;
        HashSet<string> names = [.. cookies.Select(static c => c.Name)];
        return RequiredCookies.All(names.Contains);
    }

    private static async Task<IReadOnlyList<CoreWebView2Cookie>> WaitForAsync(
        CoreWebView2 core, Func<IReadOnlyList<CoreWebView2Cookie>, bool> done, TimeSpan timeout, CancellationToken ct)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        IReadOnlyList<CoreWebView2Cookie> cookies = [];
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(500, ct);
            cookies = await ReadCookiesAsync(core);
            if (done(cookies))
            {
                return cookies;
            }
        }

        return cookies;
    }

    /// <summary>
    /// 让隐藏页自己开登录框，等它发 check_qrconnect。浏览器就在本机、UA/提示头/签名环境
    /// 与刚铸的罐同源，这枚样本比任何离线样本都更配登录请求。
    /// </summary>
    private async Task TryCaptureSampleAsync(CoreWebView2 core, CancellationToken ct)
    {
        try
        {
            // 有些页面加载完会自动弹登录框，先给它一秒半。
            for (int i = 0; i < 3 && _sample is null; i++)
            {
                await Task.Delay(500, ct);
            }

            if (_sample is null)
            {
                string clicked = await core.ExecuteScriptAsync(LoginClickScript);
                bool hasClick = clicked.Contains("clicked", StringComparison.OrdinalIgnoreCase);
                Note("铸罐 · 点登录 " + (clicked.Length > 40 ? clicked[..40] : clicked));
                if (!hasClick)
                {
                    // 没找到登录入口：可能弹窗已在开，再给两秒；否则别在这里耗。
                    for (int i = 0; i < 4 && _sample is null; i++)
                    {
                        await Task.Delay(500, ct);
                    }

                    Note("铸罐 · 浏览器登录签名样本 " + (_sample is null ? "没抓到（无登录入口）" : "已抓到"));
                    return;
                }
            }

            for (int i = 0; i < 12 && _sample is null; i++)
            {
                await Task.Delay(500, ct);
            }

            Note("铸罐 · 浏览器登录签名样本 " + (_sample is null ? "没抓到" : "已抓到"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Note("铸罐 · 抓签名样本失败 " + ex.GetType().Name);
        }
    }

    /// <summary>
    /// 只认 `/passport/web/check_qrconnect/` 且带 `a_bogus` 的那发：URL 与 UA/提示头足够重建画像。
    /// URL 可能含 msToken，因此这里只存内存、不写日志、不落盘。
    /// </summary>
    private void OnRequest(string json, string fallbackUserAgent)
    {
        if (_sample is not null)
        {
            return;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("request", out JsonElement request))
            {
                return;
            }

            string url = request.TryGetProperty("url", out JsonElement u) ? u.GetString() ?? "" : "";
            if (!url.Contains("/passport/web/check_qrconnect/", StringComparison.Ordinal)
                || !url.Contains("a_bogus=", StringComparison.Ordinal))
            {
                return;
            }

            string ua = "";
            var hints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (request.TryGetProperty("headers", out JsonElement headers) && headers.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty h in headers.EnumerateObject())
                {
                    string value = h.Value.ValueKind == JsonValueKind.String ? h.Value.GetString() ?? "" : "";
                    if (h.Name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                    {
                        ua = value;
                    }
                    else if (h.Name.Equals("sec-ch-ua", StringComparison.OrdinalIgnoreCase)
                        || h.Name.Equals("sec-ch-ua-mobile", StringComparison.OrdinalIgnoreCase)
                        || h.Name.Equals("sec-ch-ua-platform", StringComparison.OrdinalIgnoreCase))
                    {
                        hints[h.Name] = value;
                    }
                }
            }

            if (ua.Length == 0)
            {
                ua = fallbackUserAgent;
            }

            if (ua.Length == 0)
            {
                return;
            }

            _sample = new PassportBrowserSample(url, ua, hints);
            Note("铸罐 · 抓到浏览器轮询签名样本");
        }
        catch (JsonException)
        {
        }
        catch (Exception ex)
        {
            Note("铸罐 · 解析签名样本失败 " + ex.GetType().Name);
        }
    }

    private static bool HasRequired(IReadOnlyList<SessionCookie> jar) =>
        RequiredCookies.All(name => jar.Any(c => c.Name == name && c.Value.Length > 0));

    private static SessionCookie[] Jar(IReadOnlyList<CoreWebView2Cookie> cookies) =>
        [.. cookies
            .Where(static c => c.Name.Length > 0 && c.Value.Length > 0 && !string.IsNullOrEmpty(c.Domain) && c.Domain.Contains("douyin", StringComparison.OrdinalIgnoreCase))
            .GroupBy(static c => c.Name + "\n" + c.Domain + "\n" + c.Path, StringComparer.Ordinal)
            .Select(static g => g.Last())
            .Select(static c => new SessionCookie(
                c.Name,
                c.Value,
                c.Domain,
                c.Path.Length == 0 ? "/" : c.Path,
                c.Expires > 0 && c.Expires < 4_102_444_800 ? (long)c.Expires : 0))];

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

    /// <summary>
    /// 落一份诊断罐（PascalCase，与 session.cookies.json / 探针 --seed-jar 同形）。
    /// 值不写日志；文件在本机 %LOCALAPPDATA% 下，属于用户私有材料。
    /// </summary>
    private static void SaveJar(string path, IReadOnlyList<SessionCookie> jar)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using FileStream stream = File.Create(path);
            using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
            writer.WriteStartArray();
            foreach (SessionCookie c in jar)
            {
                writer.WriteStartObject();
                writer.WriteString("Name", c.Name);
                writer.WriteString("Value", c.Value);
                writer.WriteString("Domain", c.Domain);
                writer.WriteString("Path", c.Path);
                writer.WriteNumber("ExpiresUnix", c.ExpiresUnix);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }
        catch (Exception ex)
        {
            Note("jar 落盘失败 · " + ex.Message);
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

/// <summary>铸罐回执：失败也要带一句能上屏的原因和当时拿到了多少枚。</summary>
internal sealed record MintOutcome(
    bool Ok,
    int Count,
    string Note,
    IReadOnlyList<SessionCookie> Cookies,
    PassportBrowserSample? Sample = null);
