using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;

namespace WinDouYin;

/// <summary>
/// 开发用探针窗口：<c>WinDouYin.exe --webprobe</c> 只开它，不开主窗。
/// 一个**看得见、能点**的 WebView2，开在固定的 profile 上（<c>%LOCALAPPDATA%\WinDouYin\webprobe-profile</c>，
/// 登录态能留住、重启不丢），并且整个网络层挂着 CDP 抓包——
/// 凡是打在抖音上的请求与响应（**全套请求头、query、body、状态、响应头名、响应体**）都落进
/// <c>%LOCALAPPDATA%\WinDouYin\webprobe.log</c>。
///
/// 为什么要有它（2026-10-14）：发弹幕/点赞这些**写**接口在纯 C# 那条路上会回 200 空包（被服务端丢），
/// 而浏览器里同样的操作没事——要把"浏览器到底多带了什么"逐字看清，就得有个能真发、又能抓的地方。
/// 它顺带就是"写操作走 WebView2"那条备选路线的原型。
/// 日志里 **Cookie 与 Set-Cookie 的值一律不落**（只留名字），凭据不外流。
/// </summary>
internal sealed class WebProbeWindow : Window
{
    private const string StartUrl = "https://www.douyin.com/video/7684255763782520107";

    private static readonly string FolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    private static readonly string ProfileDir = Path.Combine(FolderPath, "webprobe-profile");
    private static readonly string LogPath = Path.Combine(FolderPath, "webprobe.log");
    private static readonly object Gate = new();

    /// <summary>
    /// <c>--webprobe-cookies=&lt;路径&gt;</c>：每次导航完成后把这个 profile 里 douyin 域的整罐 cookie
    /// 导成 jar（与 <c>session.cookies.json</c> 同形、PascalCase）——给命令行探针当"活会话"用，值不落日志。
    /// </summary>
    private static readonly string CookieOut = GetArg("--webprobe-cookies=");

    /// <summary>有哪些请求要"全过程"记（其余只记一行）。图文帖调查：aweme_images 的图也要在名单里。</summary>
    private static readonly string[] Watch =
    [
        "/danmaku/", "mssdk", "asgw", "report", "web_sign", "ticket", "passport", "collect", "commit", "dislike",
        "aweme/detail", "aweme_images", "image_post", "/share/video", "slidelist", "slide/v1",
    ];

    /// <summary>--webprobe-all：全量记录版——观察名单之外的请求也刻（举报/回复这种还没摸清名单的就这么逮）。</summary>
    private static readonly bool LogAll = Environment.GetCommandLineArgs().Contains("--webprobe-all", StringComparer.Ordinal);

    /// <summary>全量模式下这些静态资源不抓正文（没信息量，还撑爆日志）。</summary>
    private static readonly string[] AssetExt =
    [
        ".js", ".css", ".png", ".jpg", ".jpeg", ".webp", ".gif", ".svg", ".ico", ".woff", ".woff2", ".mp4", ".avif",
    ];

    private static string GetArg(string prefix)
    {
        foreach (string a in Environment.GetCommandLineArgs())
        {
            if (a.StartsWith(prefix, StringComparison.Ordinal))
            {
                return a[prefix.Length..];
            }
        }

        return string.Empty;
    }

    /// <summary>--webprobe-url=<url>：探针窗起手就导航到这条 URL（不填用默认的视频页）。</summary>
    private static readonly string StartUrlArg = GetArg("--webprobe-url=");

    private readonly WebView2 _view = new();
    private readonly TextBlock _status = new()
    {
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(10, 6, 10, 6),
        Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
    };

    /// <summary>requestId → url，loadingFinished 时拿它认领响应体。</summary>
    private readonly Dictionary<string, string> _pending = [];

    public WebProbeWindow()
    {
        Title = "WinDouYin 探针：在这个窗口里登录并发弹幕";

        var panel = new Grid { Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 18, 18, 20)) };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(_status, 0);
        Grid.SetRow(_view, 1);
        panel.Children.Add(_status);
        panel.Children.Add(_view);

        _status.Text = "起 WebView2…（这个窗口里的每一步请求都会被记进 webprobe.log）";
        Content = panel;
        AppWindow.Resize(new SizeInt32(1180, 860));

        _view.CoreWebView2Initialized += (_, _) => OnCoreReady();
        _ = InitAsync();
    }

    private async Task InitAsync()
    {
        try
        {
            // 固定 profile：登录态留住（别用默认的临时目录，重启就没了）
            var options = new CoreWebView2EnvironmentOptions
            {
                // 全量抓包（--webprobe-all）时要拿"举报那一发"这种还没进观察名单的请求，出事了能自己上手看
                AdditionalBrowserArguments = "--remote-debugging-port=9222",
            };
            CoreWebView2Environment env = await CoreWebView2Environment.CreateWithOptionsAsync(null, ProfileDir, options);
            await _view.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex)
        {
            Note("起不了内核：" + ex.Message);
        }
    }

    private void OnCoreReady()
    {
        CoreWebView2 core = _view.CoreWebView2;
        core.Settings.AreDevToolsEnabled = true;
        core.Settings.IsStatusBarEnabled = false;

        core.GetDevToolsProtocolEventReceiver("Network.requestWillBeSent").DevToolsProtocolEventReceived +=
            (_, e) => OnRequestSent(e.ParameterObjectAsJson);
        core.GetDevToolsProtocolEventReceiver("Network.responseReceived").DevToolsProtocolEventReceived +=
            (_, e) => OnResponse(e.ParameterObjectAsJson);
        core.GetDevToolsProtocolEventReceiver("Network.loadingFinished").DevToolsProtocolEventReceived +=
            (_, e) => OnLoadingFinished(e.ParameterObjectAsJson);
        _ = core.CallDevToolsProtocolMethodAsync("Network.enable", "{}");

        _view.Source = new Uri(StartUrlArg.Length > 0 ? StartUrlArg : StartUrl);
        if (CookieOut.Length > 0)
        {
            // 每次导航完等 3 秒再导（让 Set-Cookie 落地），覆盖式写：拿到的永远是最新那罐。
            _view.NavigationCompleted += async (_, _) =>
            {
                try
                {
                    await Task.Delay(3000);
                    await DumpCookiesAsync();
                }
                catch (Exception ex)
                {
                    Note("cookie 导出异常：" + ex.Message);
                }
            };
        }

        Note("抓包已挂（全量记录版）。用法：在页面里做你要的动作（评论/点赞/任何点按），完事聊天里说一声对账。日志：webprobe.log");
    }

    /// <summary>把 douyin 域的整罐 cookie 导成 jar（与 session.cookies.json 同形）。只落本地文件，值不进日志。</summary>
    private async Task DumpCookiesAsync()
    {
        IReadOnlyList<CoreWebView2Cookie> list = await _view.CoreWebView2.CookieManager.GetCookiesAsync("https://www.douyin.com");
        Native.CookieSeed[] seeds = list.Select(c => new Native.CookieSeed(
            c.Name,
            c.Value,
            c.Domain,
            c.Path.Length == 0 ? "/" : c.Path,
            c.Expires > 0 && c.Expires < 4_102_444_800 ? (long)c.Expires : 0)).ToArray();
        string text = JsonSerializer.Serialize(seeds, Service.SessionJsonContext.Default.CookieSeedArray);
        string? dir = Path.GetDirectoryName(CookieOut);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await File.WriteAllTextAsync(CookieOut, text);
        Note($"cookie 已导出（{seeds.Length} 枚）→ {CookieOut}");
    }

    private void OnRequestSent(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement p = doc.RootElement;
            if (!p.TryGetProperty("request", out JsonElement req))
            {
                return;
            }

            string url = req.TryGetProperty("url", out JsonElement u) ? u.GetString() ?? string.Empty : string.Empty;
            string method = req.TryGetProperty("method", out JsonElement m) ? m.GetString() ?? string.Empty : string.Empty;
            string id = p.TryGetProperty("requestId", out JsonElement r) ? r.GetString() ?? string.Empty : string.Empty;
            _pending[id] = url;

            bool watched = LogAll || Watch.Any(w => url.Contains(w, StringComparison.OrdinalIgnoreCase));
            if (!watched)
            {
                return;   // 没在观察名单里的只当作背景噪音
            }

            var sb = new StringBuilder();
            sb.Append("\n>>> ").Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append(' ').Append(method).Append(' ').Append(url);

            if (req.TryGetProperty("headers", out JsonElement hs) && hs.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty h in hs.EnumerateObject())
                {
                    // Cookie 绝不落值——只报它有几枚
                    if (h.Name.Equals("cookie", StringComparison.OrdinalIgnoreCase))
                    {
                        int n = (h.Value.GetString() ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries).Length;
                        sb.Append("\n    cookie: (").Append(n).Append(" 枚，值不落日志)");
                        continue;
                    }

                    sb.Append("\n    ").Append(h.Name).Append(": ").Append(h.Value.GetString());
                }
            }

            string? post = req.TryGetProperty("postData", out JsonElement pd) ? (pd.ValueKind == JsonValueKind.String ? pd.GetString() : pd.ToString()) : null;
            if (!string.IsNullOrEmpty(post))
            {
                // 分享卡/发送链要紧的字段（message_type、f9、ticket）在正文后半段，1200 会切断；
                // 但身份令牌是凭据，落盘前先打码。
                post = System.Text.RegularExpressions.Regex.Replace(post, "\"token\":\"[^\"]*\"", "\"token\":\"…\"");
                int limit = url.Contains("/v1/message/send", StringComparison.OrdinalIgnoreCase) ? 20000 : 1200;
                sb.Append("\n    body: ").Append(post.Length > limit ? post[..limit] + "…" : post);
            }

            Write(sb.ToString());
        }
        catch (Exception ex)
        {
            Write("!! requestWillBeSent 解析失败：" + ex.Message);
        }
    }

    private void OnResponse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement p = doc.RootElement;
            if (!p.TryGetProperty("response", out JsonElement resp))
            {
                return;
            }

            string url = resp.TryGetProperty("url", out JsonElement u) ? u.GetString() ?? string.Empty : string.Empty;
            if (!LogAll && !Watch.Any(w => url.Contains(w, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            int status = resp.TryGetProperty("status", out JsonElement s) && s.TryGetInt32(out int sv) ? sv : 0;
            var sb = new StringBuilder();
            sb.Append("\n<<< ").Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append(' ').Append(status).Append(' ').Append(url);
            if (resp.TryGetProperty("headers", out JsonElement hs) && hs.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty h in hs.EnumerateObject())
                {
                    if (h.Name.Equals("set-cookie", StringComparison.OrdinalIgnoreCase))
                    {
                        string raw = h.Value.GetString() ?? string.Empty;
                        int eq = raw.IndexOf('=');
                        sb.Append("\n    set-cookie: ").Append(eq > 0 ? raw[..eq].Trim() : raw.Trim());
                        continue;
                    }

                    if (h.Name.StartsWith("x-", StringComparison.OrdinalIgnoreCase) || h.Name is "content-type" or "content-length")
                    {
                        sb.Append("\n    ").Append(h.Name).Append(": ").Append(h.Value.GetString());
                    }
                }
            }

            Write(sb.ToString());
        }
        catch (Exception ex)
        {
            Write("!! responseReceived 解析失败：" + ex.Message);
        }
    }

    private async void OnLoadingFinished(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            string id = doc.RootElement.TryGetProperty("requestId", out JsonElement r) ? r.GetString() ?? string.Empty : string.Empty;
            if (id.Length == 0 || !_pending.TryGetValue(id, out string? url))
            {
                return;
            }

            _pending.Remove(id);
            if (!url.Contains("/danmaku/", StringComparison.OrdinalIgnoreCase)
                && !url.Contains("mssdk", StringComparison.OrdinalIgnoreCase)
                && !url.Contains("asgw", StringComparison.OrdinalIgnoreCase))
            {
                // 全量模式：接口应答（非静态资源）也要正文——举报那一发看的就是它的 status_code
                if (!LogAll || AssetExt.Any(e => url.Contains(e, StringComparison.OrdinalIgnoreCase)))
                {
                    return;
                }
            }

            string args = "{\"requestId\":" + JsonSerializer.Serialize(id) + "}";
            string body = await _view.CoreWebView2.CallDevToolsProtocolMethodAsync("Network.getResponseBody", args);
            Write("\n    resp-body: " + (body.Length > 1200 ? body[..1200] + "…" : body));
        }
        catch (Exception ex)
        {
            Write("!! getResponseBody 失败：" + ex.Message);
        }
    }

    private void Note(string text) => _status.Text = text;

    private static void Write(string text)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(FolderPath);
                File.AppendAllText(LogPath, text + "\n", Encoding.UTF8);
            }
        }
        catch (IOException)
        {
            // 日志写不进去不该把探针弄挂
        }
    }
}
