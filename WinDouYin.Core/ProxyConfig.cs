using System.Net;

namespace WinDouYin.Service;

/// <summary>
/// 网络代理的进程级配置中心。UI 在装载设置后调用 <see cref="Configure"/>，
/// 各网络出口在构造时按自己的范畴读 <see cref="For"/> / <see cref="Address"/>；
/// 改设置在本次运行内不重建连接，重启才生效（设置页已注明）。
///
/// 范畴是稳定字符串（不是按钮 Tag）：新增一类出口只需加一枚常量并把设置页的勾选项接上。
/// 图片/头像走系统 WinHTTP（BitmapImage），本类管不到，UI 上要明确说明。
/// </summary>
public static class ProxyConfig
{
    /// <summary>接口请求：信息流、搜索、评论、弹幕、点赞收藏、私信内容读写、登录接口。</summary>
    public const string ScopeApi = "api";

    /// <summary>视频与音频：CDN 分段取流、悬停预览、mpv 自身发出的 HTTP。</summary>
    public const string ScopeMedia = "media";

    /// <summary>私信实时推送：裸 TCP+TLS 那条长连接，代理要自己发 CONNECT。</summary>
    public const string ScopePush = "push";

    /// <summary>登录与验证页面：WebView2 / Chromium 那一套网络栈。</summary>
    public const string ScopeWeb = "web";

    public static readonly string[] AllScopes = [ScopeApi, ScopeMedia, ScopePush, ScopeWeb];

    private static bool _enabled;
    private static string _host = string.Empty;
    private static int _port;
    private static HashSet<string> _scopes = new(AllScopes, StringComparer.Ordinal);

    /// <summary>装载设置后调用一次。非法地址当作关闭——宁可不走代理，也别把请求发给一个拼不出来的端点。</summary>
    public static void Configure(bool enabled, string? host, int port, IEnumerable<string>? scopes)
    {
        Uri? parsed = null;
        string trimmed = host?.Trim() ?? string.Empty;
        if (enabled && trimmed.Length > 0 && port is > 0 and <= 65535)
        {
            try
            {
                parsed = new Uri($"http://{trimmed}:{port}");
            }
            catch (UriFormatException)
            {
                parsed = null;
            }
        }

        _enabled = parsed is not null;
        _host = parsed?.Host ?? string.Empty;
        _port = parsed?.Port ?? 0;
        _scopes = new HashSet<string>(scopes ?? AllScopes, StringComparer.Ordinal);
    }

    /// <summary>总开关和该范畴都勾上才走代理。</summary>
    public static bool IsEnabled(string scope) => _enabled && _scopes.Contains(scope);

    /// <summary>代理地址；关闭时为 null。http(s) 代理即可覆盖四种范畴的隧道需求。</summary>
    public static Uri? Address => _enabled ? new Uri($"http://{_host}:{_port}") : null;

    /// <summary>给 HttpClientHandler.Proxy 用；未启用返回 null（保持系统代理的原有行为）。</summary>
    public static IWebProxy? For(string scope)
    {
        Uri? address = Address;
        return address is null ? null : new System.Net.WebProxy(address);
    }

    /// <summary>
    /// 把 <c>--proxy-server=</c> 拼进已有的 Chromium 启动参数。只在内核创建那一刻读一次；
    /// 已有 <c>--proxy-server</c> 时不重复塞（探针窗那条就是自带参数的例外）。
    /// </summary>
    public static string WithBrowserProxy(string arguments, string scope)
    {
        if (!IsEnabled(scope))
        {
            return arguments;
        }

        if (arguments.Contains("--proxy-server=", StringComparison.Ordinal))
        {
            return arguments;
        }

        string flag = $"--proxy-server={Address}";
        return arguments.Length == 0 ? flag : arguments + " " + flag;
    }
}
