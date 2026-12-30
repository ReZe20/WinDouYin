using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Threading.Channels;
using WindowIn.Contracts;
using WindowIn.Service;
using WindowIn.ViewModels;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace WindowIn
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : Application
    {
        private Window? _window;
#if !HAS_UNO
#endif

        /// <summary>
        /// 当前 App 实例，托管侧自己留的一枚。
        /// <see cref="Application.Current"/> 在退出阶段会先变成 null；静态门面若还去问它，
        /// 关窗之后仍在跑的后台线（内存治理器定时器、IM 推送续体）就会撞 NRE，
        /// VS 挂调试器时表现为「每次关程序都弹一条 App.get_Settings 的 NullReferenceException」。
        /// 构造期记下来，之后不再依赖框架属性。
        /// </summary>
        private static App? _instance;
#if !HAS_UNO
        private WindowIn.Backend.Server.BackendServer? _backendServer;
#endif

        /// <summary>
        /// 当前那枚外壳窗口。Skia 档没有 Win32 句柄可问（<c>Win32Interop.GetWindowIdFromWindow</c> 当场抛），
        /// 全屏这路只能直接从外壳窗口要 <c>AppWindow</c>。
        /// </summary>
        public static Window? Shell => _instance?._window;

#if !HAS_UNO
        private static void SetWindowIcon(Window window)
        {
            try
            {
                window.AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "WindowIn.ico"));
            }
            catch (Exception ex)
            {
                Log("窗口图标加载失败：" + ex.Message);
            }
        }
#endif

        /// <summary>
        /// 共享设置账的静态入口（<see cref="ViewModel"/> 那条快捷路）：给没有 ViewModel 字段的调用点用，
        /// 与各页头自己取的那份是同一个实例——设置依旧只有一本账，这里不多存任何东西。
        /// 构造期就挂上；不走 <see cref="Application.Current"/>，原因见 <see cref="_instance"/>。
        /// </summary>
        public static AppSettingsViewModel Settings { get; private set; } = null!;

        private static readonly long StartupOrigin = Environment.TickCount64;
        private static int _firstVideoFrame;

        /// <summary>
        /// 运行期热切换取数后端（设置 → 关于 → 取数后端，或 <see cref="DouyinBoot.SwitchBackendAsync"/>）：
        /// 新门面还没灌会话，这里重新还原一次会话、刷新登录态；页面照旧只认 <c>Douyin.Feed</c>。
        /// </summary>
        private void OnBackendFeedChanged()
        {
#if !HAS_UNO
            try
            {
                if (_backendServer is { IsRunning: true } && DouyinBoot.Status is { } status)
                {
                    _backendServer.RegisterSession("gui", Douyin.Feed, status, DouyinBoot.ActiveDataRoot);
                }
            }
            catch
            {
                // 注册失败不挡热切换
            }
#endif

            Log("取数后端已切换：" + (DouyinBoot.Status?.Note ?? "（未知）"));
            _ = RebindBackendAfterSwitchAsync();
        }

        private async Task RebindBackendAfterSwitchAsync()
        {
            try
            {
                await Douyin.Feed.RestoreSessionAsync();
                await ViewModel.LoginVM.RefreshLoginStateAsync();
                if (ViewModel.LoginVM.IsLoggedIn)
                {
                    // 换门面后推送长连接也是新的：面板开着/未开着都补开一次（方法内部自重入）。
                    await ViewModel.MessagesVM.StartPushAsync();
                }

                Log($"热切换后会话已还原 · 已登录={ViewModel.LoginVM.IsLoggedIn}");
            }
            catch (Exception ex)
            {
                Log("热切换后还原会话失败：" + ex.GetType().Name + " · " + ex.Message);
            }
        }

        internal static void RecordFirstFrame()
        {
            if (Interlocked.Exchange(ref _firstVideoFrame, 1) == 0)
                Log($"startup: first video frame {Environment.TickCount64 - StartupOrigin}ms");
        }

        private static readonly string StartupLogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindowIn", "startup.log");

        /// <summary>
        /// 运行期日志不走 UI 线程：聊天跟底、历史填充每拍都会写一行，原来的同步
        /// <see cref="StreamWriter.AutoFlush"/> 等于把磁盘 I/O 塞进滚动帧里。
        /// 队列满了就丢最旧的一行，日志永远不能反过来阻塞界面。
        /// </summary>
        private static readonly Channel<string> LogQueue = Channel.CreateBounded<string>(
            new BoundedChannelOptions(4096)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
            });

        private static readonly Lazy<Task> LogPump = new(
            StartLogPump,
            LazyThreadSafetyMode.ExecutionAndPublication);

        /// <summary>启动取证：把每一步落到盘上，不带调试器也能看出停在哪儿。每次启动截断，不留历史。
        /// 这里只入队，真正的文件写入在 <see cref="LogPump"/> 那一条后台任务上。</summary>
        internal static void Log(string message)
        {
            try
            {
                _ = LogPump.Value;
                LogQueue.Writer.TryWrite(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + message);
            }
            catch
            {
                // 日志写不下去不算事
            }
        }

        private static Task StartLogPump() => Task.Run(RunLogPumpAsync);

        private static async Task RunLogPumpAsync()
        {
            StreamWriter? writer = null;
            try
            {
                writer = CreateWriter();
                await foreach (string line in LogQueue.Reader.ReadAllAsync())
                {
                    writer.WriteLine(line);
                }
            }
            catch
            {
                // 日志写不下去不算事
            }
            finally
            {
                writer?.Dispose();
            }
        }

        private static StreamWriter CreateWriter()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StartupLogPath)!);
            return new StreamWriter(StartupLogPath, append: false) { AutoFlush = true };
        }

        /// <summary>全应用共享的设置视图模型单例，页面一律从这里取，不得自建。</summary>
        public SettingsViewModel ViewModel { get; private set; } = null!;

        /// <summary>
        /// Initializes the singleton application object.  This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        public App()
        {
            // 数据目录改名迁移（旧 %LOCALAPPDATA%\WinDouYin → WindowIn）必须发生在任何设置/日志落盘之前：
            // 这里先碰一下 HostRoot，把整份老目录搬过来，后面每个硬编码路径才读得到旧数据。
            _ = AppPaths.HostRoot;
#if !HAS_UNO
            // 进程级 AUMID：窗口/媒体会话创建之前设，操作中心的媒体卡片才知道应用名
            AppUserModel.Apply();
#endif
            InitializeComponent();
#if HAS_UNO
            // Uno 7：CommunityToolkit 8.2 的 SettingsCard 默认样式依赖 Uno 6 的内部模板 API，
            // 先用应用级隐式样式顶掉（文件只在 Uno 工程里，WinUI 档不引用）。
            Resources.MergedDictionaries.Add(new Uno7SettingsFallback());
#endif
#if HAS_UNO
            // Linux 档的 Skia 默认是软件光栅（整窗合成落在 UI 线程，实测 1588x1046 下 30fps
            // 要烧掉约 0.65 核）。Uno 的 X11 后端带一条 GLX/EGL 的 OpenGL 路径，先按环境变量
            // 开关灰度：设 WDY_GL=1 才请求，建不起上下文时 Uno 自己回落软件光栅。
            // Uno 7 的 X11 渲染后端由 Program.Main 的 UseX11(builder) 按 WDY_GL 强制，
            // 这里只记一笔启动日志。
            if (Environment.GetEnvironmentVariable("WDY_GL") == "1")
            {
                Log("渲染后端：WDY_GL=1（UseX11 强制 EGL/GLES）");
            }
#endif
            var startup = ConfigService.ReadStartupOptions();
            ApplyStartupTheme(startup.Theme);
            ApplyStartupIPv6(startup.DisableIPv6);
            ViewModel = new SettingsViewModel(new ConfigService());
            Settings = ViewModel.AppSettingsVM;
            _instance = this;
            TrackDisposedThrows();
            UnhandledException += (_, e) => LogException("xaml-unhandled", e.Exception);
        }

        // ==== 主题（跟随系统 / 浅色 / 深色，取值见 AppThemes）====

        /// <summary>
        /// 把存档那一档钉到<b>应用级</b>：只在这一刻合法——窗口还没建，官方那条"运行期写会抛
        /// <c>NotSupportedException</c>"还没生效（Remarks 原文 "The theme can only be set when the app is started"）。
        /// 图的是第一帧与所有弹层的基线就是用户选的那一档，不闪一下系统配色。
        /// 「跟随系统」不写这枚属性，保持框架默认。
        /// </summary>
        private static void ApplyStartupTheme(string? theme)
        {
            if (AppThemes.ToApplicationTheme(theme) is { } appTheme)
            {
                Current.RequestedTheme = appTheme;
                Log("应用级主题(启动) " + appTheme);
            }
        }

        /// <summary>
        /// IPv6 开关要在第一条 .NET Socket 之前落下：AppContext 开关只在 Socket 静态构造时读一次，
        /// 晚于任何网络出口（代理配置、会话自举、推送）就作废，所以放在构造函数里、与启动主题同一时机。
        /// 关着时不碰开关，保留系统默认与用户可能设过的 DOTNET_SYSTEM_NET_DISABLEIPV6。
        /// </summary>
        private static void ApplyStartupIPv6(bool disableIPv6)
        {
            if (!disableIPv6)
            {
                return;
            }

            AppContext.SetSwitch("System.Net.DisableIPv6", true);
            Log("启动 IPv6：已关闭（只走 IPv4）");
        }

        /// <summary>按设置里的当前值给根元素刷一次（建窗与重置设置之后都走这里）。
        /// 认 EffectiveTheme：自定义档下真正生效的是展开区选的「应用默认主题」。</summary>
        public static void ApplyTheme() => ApplyRuntimeTheme(Settings.EffectiveTheme);

        /// <summary>
        /// 运行期换肤只认这一条路：<see cref="FrameworkElement.RequestedTheme"/> 写在主窗 Content 根上，
        /// 整棵可视树跟着翻。弹层不在这棵树里，得各自开的时候补一次（见 <see cref="ApplyFlyoutTheme"/>）。
        /// </summary>
        public static void ApplyRuntimeTheme(string tag)
        {
            if (Shell?.Content is FrameworkElement root)
            {
                ElementTheme theme = AppThemes.Resolve(tag);
                root.RequestedTheme = theme;
#if !HAS_UNO
                if (SecondaryOnboardingRoot is { } wizardRoot)
                {
                    wizardRoot.RequestedTheme = theme;
                }
#endif
                Log("主题已应用 " + tag);
            }
        }

#if !HAS_UNO
        internal static FrameworkElement? SecondaryOnboardingRoot =>
            Shell is MainWindow mainWindow ? mainWindow.OnboardingRoot : null;
#endif

        /// <summary>当下该给弹层哪一档：读主窗根元素那枚（用户可能刚在设置里换过，应用级只管启动那一刻）。</summary>
        public static ElementTheme GetPopupTheme() =>
            Shell?.Content is FrameworkElement root ? root.RequestedTheme : ElementTheme.Default;

        /// <summary>给弹层根显式刷一次；「跟随系统」时一个字都不写，保持系统配色。</summary>
        public static void ApplyPopupTheme(FrameworkElement popupRoot)
        {
            ElementTheme theme = GetPopupTheme();
            if (theme != ElementTheme.Default)
            {
                popupRoot.RequestedTheme = theme;
            }
        }

        /// <summary>
        /// Flyout / MenuFlyout 的 <c>Opened</c> 通用处理器（页面那头一行转发过来）。
        /// 涂的对象是<b>弹层容器</b>而不是内容元素：底色由容器出，只涂内容会露出"容器一个色、内容另一个色"；
        /// 所以要沿可视树往上找到 <see cref="FlyoutPresenter"/> 或 <see cref="MenuFlyoutPresenter"/> 为止，
        /// 真找不到才兜底涂传进来的那一层。
        /// </summary>
        public static void ApplyFlyoutTheme(object sender, object e)
        {
            FrameworkElement? start = sender switch
            {
                Flyout flyout => flyout.Content as FrameworkElement,
                MenuFlyout menu => menu.Items.OfType<FrameworkElement>().FirstOrDefault(),
                _ => null,
            };

            if (start is null)
            {
                return;
            }

            DependencyObject? current = start;
            for (int depth = 0; depth < 10 && current is not null; depth++)
            {
                if (current is FlyoutPresenter or MenuFlyoutPresenter)
                {
                    ApplyPopupTheme((FrameworkElement)current);
                    return;
                }

                current = VisualTreeHelper.GetParent(current);
            }

            ApplyPopupTheme(start);
        }

        private static readonly string ExceptionLogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindowIn", "exception.log");

        private static readonly object ExceptionGate = new();
        private static bool _exceptionLogStarted;
        private static int _exceptionLogCount;

        /// <summary>
        /// 崩溃取证：0xC000027B 是 WinRT 存根异常，XAML/AppDomain 的 Unhandled 都未必拦得到，
        /// 但被裹进去的托管异常（历史实测是 ObjectDisposedException）会先以 FirstChance 出现。
        /// 落盘而不是只写 Debug——没挂调试器时也能拿到最后一发异常的类型/消息/栈。
        /// </summary>
        private static void LogException(string source, Exception? ex)
        {
            if (ex is null)
            {
                return;
            }

            try
            {
                lock (ExceptionGate)
                {
                    if (!_exceptionLogStarted)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(ExceptionLogPath)!);
                        try
                        {
                            // 只保留最近一段：崩溃后重启不能把上一轮的现场冲掉
                            if (new FileInfo(ExceptionLogPath).Length > 2_000_000)
                            {
                                File.WriteAllText(ExceptionLogPath, string.Empty);
                            }
                        }
                        catch
                        {
                            // 读不到大小就照常追加
                        }

                        File.AppendAllText(ExceptionLogPath, $"===== {DateTime.Now:yyyy-MM-dd HH:mm:ss} =====\r\n");
                        _exceptionLogStarted = true;
                    }

                    if (_exceptionLogCount++ >= 200)
                    {
                        return;
                    }

                    File.AppendAllText(ExceptionLogPath, $"{DateTime.Now:HH:mm:ss.fff} [{source}] {ex}\r\n");
                }
            }
            catch
            {
                // 取证不能反过来把进程带走
            }
        }

        /// <summary>
        /// 崩溃取证钩子（拿掉之前先确认往回切不崩了）。
        /// 换台崩的退出码是 0xC000027B——WinRT 存根异常，由框架在别人的线程上生成，
        /// UnhandledException、try/catch、VS 的异常设置全都拦不到它，只能看到进程没了。
        /// 但它内部裹着的那个托管异常（本机 WER 签名实测 0x80000013 = ObjectDisposedException）
        /// 是先在托管侧抛出、再被裹进去的：FirstChanceException 正好处在"刚抛出、还没被裹"的那一刻，
        /// 于是能把类型名、ObjectName 和完整托管栈打出来，直接指认是谁被提前释放了。
        /// </summary>
        private static void TrackDisposedThrows()
        {
            AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
            {
                Exception ex = e.Exception;
                // 「不支持此接口 / 未实现」(E_NOINTERFACE / E_NOTIMPL) 在 WinUI 3 里多半是 XAML 框架
                // 对托管控件做 QI 失败；只放行这两个 HRESULT，其余 COM 异常太杂不放，免得刷屏。
                bool qiFailure = ex is System.Runtime.InteropServices.COMException com
                    && unchecked((uint)com.HResult) is 0x80004001 or 0x80004002;
                if (ex is ObjectDisposedException or NullReferenceException or InvalidOperationException
                    || qiFailure)
                {
                    System.Diagnostics.Debug.WriteLine("[" + ex.GetType().Name + "] " + ex);
                    LogException("first-chance", ex);
                }
            };

            AppDomain.CurrentDomain.UnhandledException +=
                (_, e) => LogException("appdomain-unhandled", e.ExceptionObject as Exception);
        }

        /// <summary>
        /// Invoked when the application is launched.
        /// </summary>
        /// <param name="args">Details about the launch request and process.</param>
        protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            Log("OnLaunched 进");

#if !HAS_UNO
            // --login-helper：无界面登录助手（隐藏窗口 + MintJar），给无 GUI 后端借铸罐/guard 能力
            if (Environment.GetCommandLineArgs().Contains("--login-helper", StringComparer.Ordinal))
            {
                Log("登录助手模式启动");
                // MintJar 的 guard 采集/证书头要调 Douyin.Feed 的守卫脚本与材料接口，
                // 助手进程也要挂上取数门面（只用到这些无网方法，不恢复会话也不碰播放）。
                try
                {
                    DouyinBoot.Attach();
                    Log("登录助手门面：" + (DouyinBoot.Status?.Note ?? "（未知）"));
                }
                catch (Exception ex)
                {
                    Log("登录助手挂门面失败：" + ex.Message);
                }

                await Service.LoginHelperServer.RunAsync();
                return;
            }
#endif

            // 铸罐 profile 的启动清扫：上一次会话铸过罐，这一次启动头一件事就把那份网页缓存删掉
            // （WebView2 还没建，不会被占）；程序在 20 分钟内被关掉也不漏删，下次启动补上。
            _ = Task.Run(Service.MintJar.SweepProfileOnStartup);

            // 其余落盘缓存的启动维护：预览雪碧图迁目录并按预算裁剪、评论/弹幕清过期文件。
            _ = Task.Run(Service.CacheMaintenance.RunOnStartup);
            try
            {
                // 先装载设置， MainWindow 要用它决定起始页面
                await ViewModel.InitializeAsync();
                Log($"设置已装载 · {Environment.TickCount64 - StartupOrigin}ms");

                // 代理要在任何网络出口首次使用前落下：DouyinBoot.Attach 会构造那条进程级会话。
                // 改设置不重建连接，本次运行内保持一致，重启才换。
                ViewModel.AppSettingsVM.ApplyProxy();

                // 组合根：取数后端插件宿主对外只有这一枚 DouyinBoot（见 WindowIn.Plugin/DouyinBoot.cs），
                // 挂上之后界面只认 Douyin.Feed，编译期碰不到任何实现类型。
                DouyinBoot.Attach();
                Log("取数后端：" + (DouyinBoot.Status?.Note ?? "（未知）"));
                // 运行期热切换取数后端：新门面挂上后在这里还原会话/刷新登录态（见 OnBackendFeedChanged）。
                Douyin.FeedChanged -= OnBackendFeedChanged;
                Douyin.FeedChanged += OnBackendFeedChanged;

#if !HAS_UNO
                // GUI 进程内嵌后端路由器：MCP 连同一个端点（session=mcp 用自己插件/数据目录），
                // GUI 自己仍直接用自己的门面（session=gui 注册进去，登录/WebView2/资源模式不受影响）。
                try
                {
                    _backendServer = new WindowIn.Backend.Server.BackendServer();
                    if (await _backendServer.StartAsync())
                    {
                        _backendServer.RegisterSession("gui", Douyin.Feed, DouyinBoot.Status!, DouyinBoot.ActiveDataRoot);
                        Log("内嵌后端路由器已启动（session=gui 共享给 MCP）");
                    }
                    else
                    {
                        Log("已有后端在运行，GUI 不内嵌路由器");
                    }
                }
                catch (Exception ex)
                {
                    Log("内嵌后端路由器启动失败：" + ex.Message);
                }
#endif

                // 会话要在第一次取数之前灌回罐子，否则首屏拿到的还是匿名那份
                await Douyin.Feed.RestoreSessionAsync();

                await ViewModel.LoginVM.RefreshLoginStateAsync();
                Log($"会话已还原 · {Environment.TickCount64 - StartupOrigin}ms · 已登录={ViewModel.LoginVM.IsLoggedIn}");

                // --webprobe：只开探针窗（看得见、能点、自带抓包），不建主窗。做写接口测绘用，见 WebProbeWindow。
                // --webprobe-all（全量记录）也算这个名字——它只加记录范围，别因为名字长了一截就落进主窗。
                string[] argv = Environment.GetCommandLineArgs();
                if (argv.Contains("--webprobe", StringComparer.Ordinal) || argv.Contains("--webprobe-all", StringComparer.Ordinal))
                {
                    _window = new WebProbeWindow();
                    _window.Activate();
                    Log("webprobe 窗口已开");
                    return;
                }

#if !HAS_UNO
                // --chat：聊天独立窗——会话列表右上角那颗按钮用同一 exe 带这枚参数 Process.Start
                // 出来的第二个进程：独立 UI 线程，只开 ChatWindow（里面就是 MessagesPanel），
                // 不建主窗、不注册桌面通知——免得两扇窗同一条消息各报一发。
                if (argv.Contains("--chat", StringComparer.Ordinal))
                {
                    // 独立窗两栏：窗口宽、聊天区也宽，把气泡上限放大让长文本能跨过中线。
                    // 必须在 new ChatWindow() 之前覆盖——MessagesPanel 的 Style 用 StaticResource 取，加载时定。
                    Current.Resources["ChatBubbleMaxWidth"] = 560.0;
                    Current.Resources["ChatQuoteMaxWidth"] = 520.0;
                    Current.Resources["ChatShareMaxWidth"] = 380.0;
                    _window = new ChatWindow();
                    SetWindowIcon(_window);
                    ApplyTheme();
                    _window.Activate();
                    Log("chat 独立窗已开（复用 MessagesPanel 两栏，气泡上限放宽）");
                    return;
                }
#endif

#if HAS_UNO
                // --playprobe=<url>：只开播放探针窗（见 WindowIn.Uno\Platform\PlayProbeWindow.cs）。
                // 公开仓里没有会话取不到 feed，Linux/macOS 的原生播放链没别的入口可验，这一支补上；
                // WinUI 档不编译它（那一档有真 feed，不需要探针）。
                string playUrl = PlayProbeWindow.UrlFromArgs(argv);
                if (playUrl.Length > 0)
                {
                    _window = new PlayProbeWindow(playUrl);
                    _window.Activate();
                    Log("playprobe 窗口已开");
                    return;
                }
#endif

#if !HAS_UNO
                // --local-crop-probe=<path>：静音独立窗，验收本地文件上的 native 出画裁剪。
                string? localProbe = argv
                    .FirstOrDefault(a => a.StartsWith("--local-crop-probe=", StringComparison.Ordinal));
                if (localProbe is not null)
                                {
                                    string path = localProbe["--local-crop-probe=".Length..];
                                    _window = new Diagnostics.LocalCropProbeWindow(path);
                                    _window.Activate();
                                    Log("local-crop-probe 窗口已开 · " + path);
                                    return;
                                }

#endif

                var mainWindow = new MainWindow();
                _window = mainWindow;
#if !HAS_UNO
                SetWindowIcon(_window);
                bool startInTray = !ViewModel.RequiresOnboarding
                    && argv.Contains(StartupRegistration.TrayArgument, StringComparer.Ordinal)
                    && ViewModel.AppSettingsVM.TrayEnabled;
                if (!startInTray && new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
#endif
                {
                    mainWindow.ShowStartupAnimation();
                }
                Log("MainWindow 已构造");

                // 内存治理器要赶在第一次装载播放源之前就位：预算与回收者都在这条线上，
                // 晚一步，前几拍的占用就没人记账（水位会偏低，等于一开始就没管理）
                MemoryHost.Start();
                Log("内存治理器已启动");

                _window.Activate();
                Log("Activate 已调");

#if !HAS_UNO
                // 首次使用向导 / 空实现安装插件页：都嵌在主窗内容区，不再开独立窗口
                if (ViewModel.RequiresOnboarding)
                {
                    mainWindow.ShowOnboarding(rerun: false);
                    Log("嵌入向导已打开（首次使用）");
                }
                else if (DouyinBoot.Status is not { FromPlugin: true })
                {
                    mainWindow.ShowOnboarding(rerun: true, backendOnly: true);
                    Log("嵌入安装插件页已打开（空实现）");
                }

                // 系统通知要在 UI 线程上注册（激活回调要借这条 DispatcherQueue 切回来），
                // 也得等主窗构造完，通知被点时才有窗口可唤醒。webprobe 那一支提前 return，不注册。
                DesktopNotificationService.Initialize();
                NotificationState.WindowActive = true;

                // 开机自启（Run 项带 --tray）拉起来的这一程：主窗不露脸，只留托盘图标。
                // 托盘开关关掉时忽略这个参数，免得开了自启却找不到窗口；手动启动不带参数，照常开窗。
                if (startInTray)
                {
                    mainWindow.HideToTray();
                    Log("自启：主窗已隐藏，托盘常驻");
                }
#endif

                // 建窗之后再给根元素刷一次（次序照 WE Tool）：应用级那一枚只管"第一帧与弹层的基线"，
                // 运行期真正让整棵树翻档靠的是根上的 RequestedTheme，两者都要有。
                ApplyTheme();

                // 标题区「跟随系统」要独立读 Windows 真实明暗（不受应用钉死的那档影响），
                // 变化走主窗 WM_SETTINGCHANGE；subclass 必须在窗口建好后挂。Uno 档这里是空实现。
                SystemThemeService.Attach(_window);
                SystemThemeService.Changed += () =>
                {
                    if (Settings.EffectiveTheme == "Default") ApplyTheme();
                };

                // 收藏夹在登录态就绪后立刻预取，悬停面板直接用缓存（读失败不影响首屏）
                if (ViewModel.LoginVM.IsLoggedIn)
                {
                    Douyin.Feed.PrefetchCollects();
                    Douyin.Feed.PrefetchMessages();
                }

                // 页面预读取：设置页「页面」那一档勾着哪几类，就在这后台一发一发补进各自的账本
                // （默认只有精选「全部」，正是这条链一直以来的行为）。第一页要三四秒、3MB 上下，
                // 还要排 900ms 的取数节拍：先让它在后台跑，用户点到时账面已经有内容。
                PagePrefetch.RunAfter(TimeSpan.FromSeconds(3));

                // 首帧到底画没画出来，只能事后问一句布局有没有发生
                if (_window.Content is Microsoft.UI.Xaml.FrameworkElement root)
                {
                    root.LayoutUpdated += (_, _) => LogOnce("首帧布局已更新");
                    root.Loaded += (_, _) => LogOnce("根元素 Loaded");
                }

#if !HAS_UNO
                // 冷启动时点击通知可能比建窗还早，会话 id 先存在服务里；主链走完再补一次定位
                DesktopNotificationService.FlushPending();
#endif
                Heartbeat();
            }
            catch (Exception ex)
            {
                Log("启动抛异常：" + ex);
            }
        }

        /// <summary>设置页「重新运行初始化向导」入口：不重置任何现有设置，嵌在主窗内容区里打开。</summary>
        public Task ShowOnboardingAsync()
        {
#if !HAS_UNO
            if (_window is MainWindow mainWindow)
            {
                mainWindow.ShowOnboarding(rerun: true);
            }
#endif
            return Task.CompletedTask;
        }

        /// <summary>空实现空态页的「安装插件…」入口：打开嵌入安装插件页（只显示插件页）。</summary>
        public static void ShowBackendInstall()
        {
#if !HAS_UNO
            if (((App)Application.Current)._window is MainWindow mainWindow)
            {
                mainWindow.ShowOnboarding(rerun: true, backendOnly: true);
            }
#endif
        }

        private static int _layoutLogged;

        /// <summary>
        /// 分家用的：心跳还在走 = UI 线程活着，那就是合成器没出帧；心跳停 = 卡在某个回调里。
        /// 这两条的查法完全不同，所以先把它们分开。
        /// </summary>
        private static void Heartbeat()
        {
            var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            if (queue is null)
            {
                Log("心跳：拿不到 DispatcherQueue");
                return;
            }

            int beat = 0;
            Microsoft.UI.Dispatching.DispatcherQueueTimer timer = queue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(1);
            timer.IsRepeating = true;
            timer.Tick += (_, _) =>
            {
                if (++beat <= 6)
                {
                    Log("心跳 " + beat);
                }
                else
                {
                    timer.Stop();
                }
            };
            timer.Start();
        }

        private static void LogOnce(string message)
        {
            if (Interlocked.Exchange(ref _layoutLogged, 1) == 0)
            {
                Log(message);
            }
        }
    }
}
