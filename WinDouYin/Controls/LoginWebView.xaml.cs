using System.IO;
using WinDouYin.Service;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using WinDouYin.Contracts;

namespace WinDouYin.Controls;

/// <summary>
/// 可见 WebView2 官方登录框的宿主壳（平台件）：只负责把 WebView2 建起来、摆进面板、按预算缩放、
/// 收拢等待层，以及给插件提供一圈原子动作（导航/初始化脚本/执行脚本/读写 cookie/等待层文案）。
/// 登录流程本身（走哪一页、注入哪些页面脚本、每拍裁什么、什么算登录成功、guard 材料何时采）
/// 全在插件的可见登录编排里（<c>DouyinLoginFlow.WebLogin.cs</c> + <c>DouyinWebScripts.cs</c>）。
/// </summary>
public sealed partial class LoginWebView : UserControl
{
    private static readonly TimeSpan InitTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan LoadWaitTimeout = TimeSpan.FromSeconds(8);

    private bool _telemetryWired;
    private CoreWebView2? _wiredCore;
    private string _navUri = string.Empty;
    private string _lastNote = string.Empty;
    private CoreWebView2? _core;
    private CoreWebView2Environment? _env;
    private CoreWebView2? _scriptsCore;
    private readonly HashSet<string> _initScripts = new(StringComparer.Ordinal);

    /// <summary>抖音登录卡片的自然尺寸（日志实测）；面板比例按它走，宿主 UI 布局用。</summary>
    private const double PanelWidth = 726;

    private const double PanelHeight = 483;

    public LoginWebView()
    {
        InitializeComponent();
        FitTo(PanelWidth, PanelHeight);
        Unloaded += (_, _) => Stop();
    }

    /// <summary>
    /// 按登录卡片比例（726:483）把舞台放进宿主编的预算里；封顶 1:1，别把卡片放大糊掉。
    /// 舞台与卡片同比例 → 页面里的裁剪脚本算出来的缩放是均匀的，卡片正好铺满，不再有"横卡塞竖盒"的大白边。
    /// </summary>
    public void FitTo(double maxW, double maxH)
    {
        double s = Math.Min(1.0, Math.Min(maxW / PanelWidth, maxH / PanelHeight));
        if (s < 0.4)
        {
            s = 0.4;
        }
        Stage.Width = Math.Round(PanelWidth * s);
        Stage.Height = Math.Round(PanelHeight * s);
    }

    /// <summary>每趟网页登录开始前的界面复位：等待层盖好、转圈亮起。</summary>
    public void ResetForRun()
    {
        Visibility = Visibility.Visible;
        Cover.Visibility = Visibility.Visible;
        Spin.IsActive = true;
        Hint.Text = "正在打开官方登录框";
        _lastNote = string.Empty;
    }

    /// <summary>插件取消/收起时调用：把等待层停住；真正的轮询循环归插件的 CancellationToken 管。</summary>
    public void Stop()
    {
        Spin.IsActive = false;
    }

    /// <summary>硬复位：丢掉这枚控件（内核下次用全新控件重建）。</summary>
    public void Shutdown()
    {
        Stop();
        _core = null;
        _env = null;
        _telemetryWired = false;
        _wiredCore = null;
        _scriptsCore = null;
        _initScripts.Clear();
        _lastNote = string.Empty;
        try
        {
            Web.Close();
        }
        catch
        {
            // 内核已经关掉就没事
        }
    }

    /// <summary>确保可见登录框内核就绪（不导航、不清 cookie、不注入脚本——那些是插件的登录策略）。</summary>
    public async Task<HiddenPageResult> EnsureStartedAsync(CancellationToken ct)
    {
        try
        {
            await WaitLoadedAsync(ct).ConfigureAwait(true);
            await WebView2Host.WaitUntilReadyAsync(this, TimeSpan.FromSeconds(5), WebLog.Write).ConfigureAwait(true);

            // 目录名必须专属于登录框：共用别的 profile 会把那边登着的号一起举回来（2026-10-12 撞过）。
            // 用户数据目录显式传给 CreateWithOptionsAsync：默认路在本机第 1 次就抛 0x8007007E、第 2/3 次只剩超时。
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin", "webview2-login");
            Directory.CreateDirectory(dir);

            CoreWebView2 core = await InitCoreAsync(dir).ConfigureAwait(true);
            if (!ReferenceEquals(_scriptsCore, core))
            {
                _scriptsCore = core;
                _initScripts.Clear();
            }

            _core = core;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsSwipeNavigationEnabled = false;
            WireTelemetry(core);
            return new HiddenPageResult(true, string.Empty);
        }
        catch (OperationCanceledException)
        {
            return new HiddenPageResult(false, "已取消");
        }
        catch (Exception ex)
        {
            Spin.IsActive = false;
            Hint.Text = "登录框起不来：" + ex.Message;
            WebLog.Write("起不来：" + ex);
            return new HiddenPageResult(false, OneLine(ex.Message));
        }
    }

    public async Task AddInitScriptAsync(string script, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CoreWebView2 core = CoreOrThrow();
        if (_initScripts.Add(script))
        {
            await core.AddScriptToExecuteOnDocumentCreatedAsync(script);
        }
    }

    public Task NavigateAsync(string url, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CoreOrThrow().Navigate(url);
        WebLog.Write("已导航 " + url);
        return Task.CompletedTask;
    }

    public async Task<string> ExecuteScriptAsync(string script, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CoreWebView2 core = CoreOrThrow();
        return await core.ExecuteScriptAsync(script);
    }

    public Task ClearCookiesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            CoreOrThrow().CookieManager.DeleteAllCookies();
            WebLog.Write("已清空登录框 profile 的 cookie");
        }
        catch (Exception ex)
        {
            // 清失败就继续走——最多显示上一回的登录态
            WebLog.Write("清 cookie 失败（继续）：" + ex.Message);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// sessionid 是 httpOnly，JS 读不到，但 CookieManager 能——这正是"只借它过一次验证"
    /// 之后唯一要拿的东西。域名/路径要一起带走，回填时才不会把会话还原成半个。
    /// </summary>
    public async Task<IReadOnlyList<SessionCookie>> ReadCookiesAsync(string url, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CoreWebView2 core = CoreOrThrow();
        IReadOnlyList<CoreWebView2Cookie> list = await core.CookieManager.GetCookiesAsync(url);
        var seeds = new List<SessionCookie>(list.Count);
        foreach (CoreWebView2Cookie c in list)
        {
            // Expires 是 double（JS 那套"距 1970 的秒数"），不是 DateTime；会话级的那枚给的是负数或 NaN。
            long exp = c.Expires > 0 && c.Expires < 4_102_444_800 ? (long)c.Expires : 0;
            seeds.Add(new SessionCookie(c.Name, c.Value, c.Domain, c.Path.Length == 0 ? "/" : c.Path, exp));
        }

        return seeds;
    }

    public void SetOverlay(string hint, bool revealed)
    {
        if (hint.Length > 0)
        {
            Hint.Text = hint;
        }

        Visibility = Visibility.Visible;
        Cover.Visibility = revealed ? Visibility.Collapsed : Visibility.Visible;
        Spin.IsActive = !revealed;
    }

    private CoreWebView2 CoreOrThrow() =>
        _core ?? Web.CoreWebView2 ?? throw new InvalidOperationException("登录框内核还没就绪");

    private async Task WaitLoadedAsync(CancellationToken ct)
    {
        if (IsLoaded)
        {
            return;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLoaded(object sender, RoutedEventArgs e)
        {
            Loaded -= OnLoaded;
            tcs.TrySetResult();
        }

        Loaded += OnLoaded;
        using CancellationTokenRegistration reg = ct.Register(() =>
        {
            Loaded -= OnLoaded;
            tcs.TrySetCanceled(ct);
        });
        Task done = await Task.WhenAny(tcs.Task, Task.Delay(LoadWaitTimeout, ct)).ConfigureAwait(true);
        if (done == tcs.Task)
        {
            await tcs.Task.ConfigureAwait(true);
            return;
        }

        Loaded -= OnLoaded;
        ct.ThrowIfCancellationRequested();
        throw new TimeoutException("登录框还没挂进界面");
    }

    /// <summary>
    /// 建内核。环境显式建（<paramref name="userDataFolder"/> 直接递进去，理由见 <see cref="EnsureStartedAsync"/>）。
    /// 两件事都在这儿兜：① 弹层里第一次初始化偶发 E_INVALIDARG（"参数错误。"，内核要在有真实尺寸的
    /// 视觉树里建），所以失败退一步重试；② 内核起不来时 EnsureCoreWebView2Async 是不完成、也不抛的，
    /// 没有超时面板上就只剩一个永远转的圈。它给的是 WinRT 的 IAsyncAction，不当 Task 用就当不出超时。
    /// 最后一次仍失败时把**第一次**的真实错一并带上——重试只会超时，光报"20 秒没起来"等于把根因藏了。
    /// </summary>
    private async Task<CoreWebView2> InitCoreAsync(string userDataFolder)
    {
        // 控件只认第一次交给它的那枚环境：Restart 再递一枚新的进去会直接 E_INVALIDARG
        // （"WebView2 was already initialized with a different CoreWebView2Environment…"，
        // 2026-10-28 实录），而内核明明活着。所以建好过就复用，不再 Ensure。
        if (Web.CoreWebView2 is { } ready)
        {
            WebLog.Write("内核已就绪（复用上一次建的那枚）");
            return ready;
        }

        Exception? firstError = null;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                var options = new CoreWebView2EnvironmentOptions
                {
                    AdditionalBrowserArguments = ProxyConfig.WithBrowserProxy(string.Empty, ProxyConfig.ScopeWeb),
                };
                CoreWebView2Environment env = _env ??= await CoreWebView2Environment.CreateWithOptionsAsync(
                    null, userDataFolder, options);
                CoreWebView2 core = await WebView2Host.EnsureCoreAsync(Web, env, InitTimeout, WebLog.Write);
                WebLog.Write($"内核就绪（第 {attempt} 次尝试）· 罐子 " + userDataFolder);
                return core;
            }
            catch (Exception ex)
            {
                firstError ??= ex;
                if (attempt >= 3)
                {
                    throw new InvalidOperationException(
                        "WebView2 内核起不来（第 1 次：" + OneLine(firstError.Message)
                        + "；第 " + attempt + " 次：" + OneLine(ex.Message) + "）", ex);
                }

                WebLog.Write($"内核第 {attempt} 次初始化失败：{ex.Message}");
                await Task.Delay(400);
            }
        }
    }

    /// <summary>WinRT 抛上来的消息常带一整段重复文本和换行，往提示条里塞之前压成一行。</summary>
    private static string OneLine(string text) =>
        text.Replace("\r", " ").Replace("\n", " ").Trim();

    /// <summary>
    /// 监听线：这个框里的每一步都在过风控，出了岔子要能从日志倒推"服务器说了什么"。
    /// 只挂一次（同一内核重复进 EnsureStarted 不重复订阅，否则会把日志打重影）。
    /// </summary>
    private void WireTelemetry(CoreWebView2 core)
    {
        if (_telemetryWired && ReferenceEquals(_wiredCore, core))
        {
            return;
        }

        _telemetryWired = true;
        _wiredCore = core;

        core.NavigationStarting += (_, e) =>
        {
            _navUri = e.Uri;
            WebLog.Write("导航开始 " + Shorten(e.Uri));
        };
        // 这版 WinRT 元数据的 NavigationCompleted 参数里没有 Uri（编译实测），用上一跳记下的
        core.NavigationCompleted += (_, e) => WebLog.Write(
            (e.IsSuccess ? "导航完成 " : "导航失败 " + e.WebErrorStatus + " ") + Shorten(_navUri));
        core.NewWindowRequested += (_, e) => WebLog.Write("请求开新窗 " + Shorten(e.Uri));
        core.ProcessFailed += (_, e) => WebLog.Write("内核异常 " + e.ProcessFailedKind);
    }

    private static string Shorten(string uri) => uri.Length > 96 ? uri[..96] : uri;
}

/// <summary>
/// 登录框自己的日志，落在 %LocalAppData%\WinDouYin\webview.log（每次进程第一行时截断）。
/// 裁剪这类事只在界面里说一句话，出了偏差要看的是"到底裁到了哪个元素、多大、缩放多少"，
/// 所以状态话也照抄一份到这儿。口径与其余日志一致：常驻 writer，别逐条开关文件。
/// </summary>
internal static class WebLog
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin", "webview.log");

    private static readonly object Gate = new();
    private static StreamWriter? _writer;

    public static void Write(string line)
    {
        try
        {
            lock (Gate)
            {
                if (_writer is null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    var stream = new FileStream(
                        FilePath,
                        FileMode.Append,
                        FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete);
                    _writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
                    _writer.WriteLine(
                        "=== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                        + " · pid=" + Environment.ProcessId + " ===");
                }

                _writer.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + line);
            }
        }
        catch
        {
            // 日志写不进去不能影响登录
        }
    }
}
