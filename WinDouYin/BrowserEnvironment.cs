using WinDouYin.Service;

#if !HAS_UNO
using Microsoft.Web.WebView2.Core;
#endif

namespace WinDouYin;

/// <summary>
/// 内嵌浏览器的创建入口。Windows 档是 WebView2（Chromium）；Linux 档是 Uno 的 WebView2 投影
/// 落在 WebKitGTK 上（<c>Uno.WinUI.WebView.Skia.X11</c>），macOS 档 Uno 6.7 还没有对应的
/// WebView 实现包，登录走 <c>Platform\LoginWebView.Stage.cs</c> 里挑选的采集器，不依赖这里。
///
/// 这一枚文件在两个档里只剩一件共同职责：**把 profile 目录定下来**，因为登录态（会话 cookie）
/// 就存在这里面，路径变了就等于把已登录的号变回一张二维码。
/// </summary>
internal static class BrowserEnvironment
{
    // profile 目录的叶子名。与 Windows 档分开：内核不同、profile 结构不通用，
    // 混用会让两边都读到对方读不懂的东西（更要紧的是别让 Linux 档碰见 WebView2 那份罐子）。
#if HAS_UNO
    private const string ProfileLeaf = "WebView";
#else
    private const string ProfileLeaf = "WebView2";
#endif

    /// <summary>内核 profile 根目录；两个档都落在本机 %LocalAppData% 等价物下，不出这台机器。</summary>
    public static string UserDataFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinDouYin",
        ProfileLeaf);

#if !HAS_UNO
    // Chromium 启动参数只在创建环境的那一刻生效，之后没有任何 API 能改，所以全部集中在这里。
    private const string BrowserArguments =
        // 否则窗口一最小化或被遮挡，Chromium 就把页面判为不可见并降级渲染，音频随之中断。
        "--disable-features=CalculateNativeWinOcclusion " +
        "--disable-backgrounding-occluded-windows " +
        "--disable-renderer-backgrounding " +
        "--disable-background-timer-throttling " +
        // 视频信息流的滚动和合成对帧率敏感，走 GPU 光栅化并允许所有显卡硬件加速。
        "--enable-gpu-rasterization " +
        "--enable-zero-copy " +
        "--ignore-gpu-blocklist"
#if DEBUG
        // 验证期用 CDP 从外部驱动页面（滚动、翻页、读 DOM），Release 不带这个端口。
        + " --remote-debugging-port=9224"
#endif
        ;

    public static async Task<CoreWebView2Environment> CreateAsync()
    {
        Directory.CreateDirectory(UserDataFolder);

        var options = new CoreWebView2EnvironmentOptions
        {
            // 代理只在内核创建那一刻读；登录页范畴勾上才带 --proxy-server。
            AdditionalBrowserArguments = ProxyConfig.WithBrowserProxy(BrowserArguments, ProxyConfig.ScopeWeb),
        };
        return await CoreWebView2Environment.CreateWithOptionsAsync(null, UserDataFolder, options);
    }
#else
    /// <summary>
    /// Skia 档没有 <c>CoreWebView2Environment</c> 这一层：Uno 的 WebView2 由宿主自己起内核，
    /// 能控制的只有 profile 落点。这里保证目录存在，其余交给 <c>LoginWebView</c> 的采集器。
    /// </summary>
    public static Task PrepareAsync()
    {
        Directory.CreateDirectory(UserDataFolder);
        return Task.CompletedTask;
    }
#endif
}
