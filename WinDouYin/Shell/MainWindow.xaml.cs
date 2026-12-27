using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.Graphics;
using Windows.Media.Playback;
using WinDouYin.Controls;
using WinDouYin.Contracts;
using WinDouYin.Service;
using WinDouYin.ViewModels;
using WinDouYin.Views;
// Windows.System 整包引进来会和 Microsoft.UI.Dispatching 的 DispatcherQueueTimer 撞名，只借这一个枚举
using VirtualKey = Windows.System.VirtualKey;

namespace WinDouYin;

public sealed partial class MainWindow : Window
{
    internal void ShowStartupAnimation()
    {
        var splash = new StartupSplash();
        TitleBarIcon.AutoPlay = false;
        splash.Unloaded += (_, _) =>
        {
            TitleBarIcon.AutoPlay = true;
            TitleBarIcon.Play();
        };
        Grid.SetRowSpan(splash, 2);
        RootLayout.Children.Add(splash);
    }

    /// <summary>标题栏区域重算的合拍器：拖拽缩放时每个 SizeChanged 都重算会带上一次 TransformToVisual（强制布局），
    /// 连续改动会把 resize 循环拖慢；等缩放停下来 120ms 再算一次就够——期间按钮短暂不可点无碍。</summary>
    private readonly DispatcherQueueTimer _titlebarSettle;

    /// <summary>接口忙碌提示的延迟启动器：短请求在 400ms 内结束就不亮图标，避免一闪一闪。</summary>
    private readonly DispatcherQueueTimer _networkBusyDelay;
    private readonly DispatcherQueueTimer _networkIdleDelay;
    private bool _networkBusy;

    // 缩放骤发取证：事件数 / 合成帧数 / 我们处理器自占耗时，爆完记一行到 startup.log
    private readonly DispatcherQueueTimer _resizeReport;
    private readonly Stopwatch _resizeClock = new();
    private int _resizeEvents;
    private int _resizeFrames;
    private long _resizeHandlerTicks;
    private bool _resizeFramesHooked;

    // 内容冻结框（见 UpdateNavFreeze）：拖拽期间导航内容钉在旧尺寸，只更新缩放变换
    private bool _navFrozen;
    private double _freezeW;
    private double _freezeH;

    // 独立聊天窗的跨进程导航信箱：它点分享卡/群成员时落一个文件，我们收到后跳到本窗 ContentFrame。
    private FileSystemWatcher? _navRelayWatcher;

    // 用户主页（Frame 按类型缓存，就这一份）：登录态一变，哪怕它不在前台也要记脏
    private UserProfilePage? _profilePage;

    // 页脚「账号」那一项：图标跟着登录账号的头像走（未登录时回落到字形）
    private NavItem? _accountNavItem;

    // 标准页面 NavItem 实例表（Tag → 原 XAML 里那枚 NavItem）：插件导航布局只重排/显隐/改标题图标这些实例，不新建。
    private Dictionary<string, NavItem>? _navItemByTag;

    // 空实现时用户点过「稍后再说」：本次运行不再自动弹安装插件页（切回插件后再切空实现会重新允许）
    private bool _backendWizardDismissed;

#if !HAS_UNO
    // 嵌入主窗的向导 / 插件安装页（盖在内容区）
    private OnboardingView? _onboardingView;

    public bool IsOnboardingOpen => _onboardingView is not null;

    public FrameworkElement? OnboardingRoot => _onboardingView;

    /// <summary>在主窗内容区打开嵌入向导（rerun=false 首次使用；backendOnly=true 只显示安装插件页）。</summary>
    public void ShowOnboarding(bool rerun, bool backendOnly = false)
    {
        if (_onboardingView is not null)
        {
            return;
        }

        var view = new OnboardingView(((App)Application.Current).ViewModel, rerun, backendOnly);
        _onboardingView = view;
        view.Finished += OnEmbeddedOnboardingFinished;
        OnboardingLayer.Children.Add(view);
        // 向导期间整条顶栏（插件选择/搜索/账号/窗口按钮）都藏掉，向导占满整窗；进程序后才露出来
        AppTitleBar.Visibility = Visibility.Collapsed;
        Grid.SetRowSpan(OnboardingLayer, 2);
        OnboardingLayer.Visibility = Visibility.Visible;
        App.Log(backendOnly ? "向导：嵌入安装插件页已打开" : "向导：嵌入向导已打开");
    }

    private void OnEmbeddedOnboardingFinished()
    {
        if (_onboardingView is { } view)
        {
            _onboardingView = null;
            view.Finished -= OnEmbeddedOnboardingFinished;
            OnboardingLayer.Children.Remove(view);
            OnboardingLayer.Visibility = Visibility.Collapsed;
            Grid.SetRowSpan(OnboardingLayer, 1);
            AppTitleBar.Visibility = Visibility.Visible;
            NudgeDragRegions();
        }

        bool stub = DouyinBoot.Status is not { FromPlugin: true };
        _backendWizardDismissed = stub;
        App.Log("向导：嵌入层已收起");
        ApplyBackendNavLayout(selectFallback: true);
    }
#endif

#if !HAS_UNO
    // 关窗这一拍的两枚闸门：_allowClose 是托盘菜单/确认框里明确点过「退出」才放行；
    // _closeDialogOpen 挡住连点 X 或 Alt+F4 时叠开第二张确认框（Closing 里只能 Cancel，不能排队）。
    private bool _allowClose;
    private bool _closeDialogOpen;

    // 退出兜底计时器的强引用：只挂在局部变量上，3 秒里可能被 GC 收掉，兜底就形同虚设
    private static DispatcherQueueTimer? _exitWatchdog;
#endif

    // ── 诊断总闸：窗口尺寸变化路径上的"我们的代码"─────────────────────────
    // false = 拖拽/缩放窗口时，下列全部不跑：诊断量尺（帧计数/日志）、内容冻结框（UpdateNavFreeze）、
    // 舞台的缩放通知（NoteWindowResize）、标题栏续拍、登录面板随窗适配。
    // 只剩两件保命动作：标题栏命中区在拖拽停下算一次；视频元素把新尺寸应用一次。
    // 目的：回答"缩放卡顿到底是不是我们自己的代码造成的"——全关了还卡，就该去框架/机器侧找。
    internal static readonly bool ResizeWorkEnabled = false;

    // 诊断裁剪链（顶栏档 + 本人页构建档）2026-10-21 结案后拆干净了：
    // 那发 0xC0000005 定死在"缩放宿主(Viewbox) + 第二台并排 ItemsRepeater"这棵树上，
    // 与顶栏自管命中区、与集合替换、与线程都无关（详见 HANDOVER 与仓库笔记第 50 条）。
    // 包时间戳这条留着——它挡的是"拿旧二进制下结论"那一类假证，成本一行。
    private static string PackageStamp()
    {
        try
        {
            return "包=" + System.IO.File.GetLastWriteTime(Environment.ProcessPath ?? "WinDouYin.exe").ToString("MM-dd HH:mm:ss");
        }
        catch (Exception)
        {
            return "包=?";
        }
    }

    public MainWindow()
    {
        InitializeComponent();
        App.Log("MW: XAML 已加载 · " + PackageStamp());

        // 应用级忙碌提示只挂在标题栏图标上：接口持续 400ms 以上才起播，页面里的 ProgressRing 各管各的。
        _networkBusyDelay = DispatcherQueue.CreateTimer();
        _networkBusyDelay.Interval = TimeSpan.FromMilliseconds(400);
        _networkBusyDelay.IsRepeating = false;
        _networkBusyDelay.Tick += OnNetworkBusyDelayTick;
        _networkIdleDelay = DispatcherQueue.CreateTimer();
        _networkIdleDelay.Interval = TimeSpan.FromMilliseconds(250);
        _networkIdleDelay.IsRepeating = false;
        _networkIdleDelay.Tick += OnNetworkIdleDelayTick;
        NetworkActivity.BusyChanged += OnNetworkActivityChanged;
        if (NetworkActivity.IsBusy)
        {
            OnNetworkActivityChanged(true);
        }

        // 页面池上限要在第一次导航之前设好：CacheSize 只对 Enabled 的详情页生效
        // （含关系列表），一级导航页（Required）不受它管，也不会因此丢播放/滚动位置。
        // 档位给上限、水位决定当下留几个，见 MemoryHost.DesiredPageCacheSize。
        MemoryHost.AttachFrame(ContentFrame);
#if HAS_UNO
        // 同一发调用，只是 Uno 的投影里 SizeInt32 没有那个两参数构造子（结构体在、字段可写，实测只能走对象初始化器）。
        // 尺寸值与 Windows 档一致，别在这儿发明第二套默认大小。
        AppWindow.Resize(new SizeInt32 { Width = 1560, Height = 980 });
#else
        AppWindow.Resize(new SizeInt32(1560, 980));
#endif

#if !HAS_UNO
        // 与 XAML 里原来那枚 ShouldConstrainToRootBounds="True" 逐字同值，只是换了个位置：
        // Uno 没实现 FlyoutBase.ShouldConstrainToRootBounds（Uno0001 打在生成的 InitializeComponent 上），
        // 而 XAML 不能条件编译，所以只有 Windows 侧设它，Linux 侧连调用都不出现。
        SuggestFlyout.ShouldConstrainToRootBounds = true;
        DownloadFlyout.ShouldConstrainToRootBounds = true;
#endif

        // 搜索历史胶囊的换行布局按档各给一枚（同上一条的理由：XAML 不能条件编译，而这枚布局要在
        // Windows 档用系统的、Uno 档用自算的）。数值与原来写在 XAML 里的逐字一致：
        // ItemsJustification=Start、ItemsStretch=None 本来就是文档默认值，这里不用写。
#if HAS_UNO
        HistoryList.Layout = new TagsFlowLayout();
#else
        HistoryList.Layout = new LinedFlowLayout { MinItemSpacing = 8, LineSpacing = 6 };
#endif

        // 先按取数后端插件（可选 INavLayoutSource）的标准页面布局重建导航栏，再决定起始站
        // （起始页被插件隐藏时落到第一项可见的顶部页）；热切换插件后也会再按新布局重建一次。
        ApplyBackendNavLayout(selectFallback: false);
        Douyin.FeedChanged -= OnBackendFeedChangedForNav;
        Douyin.FeedChanged += OnBackendFeedChangedForNav;

        // 页脚「账号」用登录账号的头像做图标；登录/退出时由 LoginVM 的属性通知带过来
        _accountNavItem = FindNavItem("Account") as NavItem;
        SyncAccountAvatar();

        ContentFrame.Navigated += (_, e) =>
        {
            // 本人主页的登录闸门要弹主窗口那张统一登录框：页面只管喊，宿主负责开
            if (e.Content is UserProfilePage page)
            {
                _profilePage = page;
                page.LoginRequested -= OnLoginRequested;
                page.LoginRequested += OnLoginRequested;
            }

            // AI 页空态里那枚「登录」同理：页面只喊，宿主开同一张面板
            if (e.Content is AiPage aiPage)
            {
                aiPage.LoginRequested -= OnLoginRequested;
                aiPage.LoginRequested += OnLoginRequested;
            }

            SyncTitleBarBack();
            // 换站就是换搜索口径：占位文案跟着改，开着的面板先收，别让上一站的候选挂在这一站上
            ApplySearchScope();
            CloseSuggestions();
        };

        // 起始站默认「推荐」：标签读不出来（空串/旧值/被裁剪）时也先落到推荐，
        // 真找不到才退回列表第一项——别让一个坏掉的 tag 把人送进精选。
        var startup = AppPages.Find(((App)Application.Current).ViewModel.AppSettingsVM.StartupPage)
            ?? AppPages.Find("ForYou")
            ?? AppPages.StartupChoices[0];
        bool stubBackend = DouyinBoot.Status is not { FromPlugin: true };
        bool navigated = false;
        if (FindNavItem(startup.Tag) is null)
        {
            // 启动页被插件导航布局隐藏了：落到重建后第一项可见的顶部页；
            // 空实现时顶部一项都没有，直接落「未安装插件」空态页（导航只剩设置）
            NavItem? firstVisible = Nav.MenuItems.OfType<NavItem>().FirstOrDefault(i => AppPages.Find(i.Tag) is not null);
            if (firstVisible is not null && AppPages.Find(firstVisible.Tag) is { } fallbackPage)
            {
                startup = fallbackPage;
            }
            else if (stubBackend)
            {
                Nav.SelectedItem = null;
                ContentFrame.Navigate(typeof(WinDouYin.Views.BackendMissingPage));
                ContentFrame.BackStack.Clear();
                SyncTitleBarBack();
                App.Log("MW: 起始站 → 未安装插件空态页");
                navigated = true;
            }
        }

        if (!navigated)
        {
            Nav.SelectedItem = FindNavItem(startup.Tag);
            NavigateTo(startup);
            App.Log("MW: 起始站已导航 " + startup.Tag);
        }

        Nav.ItemInvoked += Nav_ItemInvoked;

#if !HAS_UNO
        // 系统级热键：挂主窗 HWND 之后按当前设置注册一轮；页面里改键/恢复默认再整盘重注册
        GlobalHotkeys.Attach(this);
        GlobalHotkeys.Pressed += OnGlobalHotkeyPressed;

        // Xbox 手柄（XInput）：后台线程轮询，按键/摇杆翻成与键盘同一批动作名，
        // 由 OnGamepadAction 路由到与系统热键完全相同的入口。只在本窗前台时才读。
        GamepadInput.Attach(DispatcherQueue);
        GamepadInput.Pressed += OnGamepadAction;
        // 映射表照设置账建一份（设置页「控制器」改键后会经 GamepadButtons 变更再整盘换一次）
        GamepadInput.Apply(App.Settings.EffectiveGamepadBindings());
        GamepadInput.HapticsEnabled = App.Settings.GamepadRumble;
        App.Settings.PropertyChanged += OnShortcutKeysChanged;
        ApplyGlobalHotkeys(initial: true);

        // 操作中心媒体卡片的上一首/下一首：接到与系统热键同一条换条路（SkipGlobalVideo，
        // 带小窗守卫、只认台前视频页）。注册要早于第一次 SetActive 也好——Register 会补亮按钮。
        SystemMediaSession.RegisterSkipHandler(SkipGlobalVideo);

        // 启动那轮有注册失败的，等首屏落定后像微信那样提示一次，并给一个"去重设"入口
        RootLayout.Loaded += OnRootLayoutLoadedForHotkeyPrompt;

        // 托盘常驻：图标挂在 HWND 上，关窗拦一道三选确认。开关关掉时 SetEnabled(false) 只撤图标，
        // Closing 里读 App.Settings.TrayEnabled 自行放行，不需要在这儿解绑。
        TrayIcon.Attach(this);
        TrayIcon.ShowRequested += OnTrayShowRequested;
        TrayIcon.ExitRequested += OnTrayExitRequested;
        AppWindow.Closing += OnAppWindowClosing;
#endif

#if HAS_UNO
        // Skia 档不开这条：Uno 的 X11 后端会随扩展标题栏把 Motif 的 decorations 下成 0（本机实测
        // _MOTIF_WM_HINTS = 0x3,0x3e,0x0,0x0,0x0），而自绘顶栏那枚系统 TitleBar 控件在 Uno 是
        // Uno0001 空壳——系统边框和自绘顶栏两头同时没有，窗口就画不出标题栏、也没法拖动。
        // 代价：Linux 档顶栏仍是退桩（搜索框/账号格不显），等 AppTitleBar 的 Uno 影子件补上再合回来。
#else
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
#endif

        // 头像格点开的是账号菜单（AccountBadge 自己的 Flyout），菜单里"登录"那枚才喊到这里：开居中登录面板；
        // "添加账号"开同一张面板，但要它挂一张新码并保留当前号。登录成功后面板自己请我们收起
        AccountBadgeHost.LoginRequested += OnLoginRequested;
        AccountBadgeHost.AddAccountRequested += OnAddAccountRequested;
        AccountBadgeHost.MessagesRequested += OnMessagesRequested;
        // 头像菜单里的「通知」（私信下面那一项）：面板挂在账号格下面，行卡点进作品/主页，
        // 未登录时面板里的「立即登录」走与头像菜单同一扇门。
        AccountBadgeHost.NoticesRequested += OnNoticesRequested;
        MessagesLayer.ShareOpenRequested += OnShareOpenRequested;
        MessagesLayer.GroupMemberOpenRequested += OnGroupMemberOpenRequested;
        MessagesLayer.ShareAutoSaveSettingsRequested += OnShareAutoSaveSettingsRequested;
        ContentFrame.Navigated += OnContentFrameNavigatedForSettingsLocate;
        LoginOverlayPanel.DismissRequested += CloseLoginDialog;

        // 顶栏那颗下载格：谁发起一次下载就往 DownloadTracker 挂一行，这里只负责画它、决定图标露不露，
        // 以及把「取消」「收起已完成的」两颗按钮接回那一行。账本空了图标收掉，不占顶栏。
        DownloadList.ItemsSource = DownloadTracker.Jobs;
        DownloadTracker.Changed += OnDownloadsChanged;
        // 图标刚"拉出"那一拍排版还没落定，ApplyDownloadIcon 里那发 nudge 量到的还是 0×0（补不进账）；
        // 等它自己把尺寸报出来再补一发，才是"看得见也点得动"。
        DownloadTrayButton.SizeChanged += (_, _) => NudgeDragRegions();
        DownloadFlyout.Opened += (_, _) => _downloadFlyoutOpen = true;
        // 收表就算"看过了"：在开着的当口不撤按钮（一撤弹层就没了挂靠），关掉这一拍才记账重画。
        DownloadFlyout.Closed += (_, _) =>
        {
            _downloadFlyoutOpen = false;
            _downloadsSeen = true;
            ApplyDownloadIcon();
        };
        OnDownloadsChanged();
#if HAS_UNO
        // Uno 6.7.135 的 ContentDialog 没 ShowAsync 之前不会自己藏起来（本机实测：启动帧上登录卡片
        // 就是亮的，而 WinUI 3 同一份 XAML 是空的）。这里只给 Skia 档补这一刀，开合由下面
        // OpenLoginDialogAsync 的成对赋值管；WinUI 档这两个赋值都不执行，行为逐字不变。
        LoginDialog.Visibility = Visibility.Collapsed;
#endif

        // 顶部搜索框的分工：输词走 AutoSuggestBox 原生下拉，空输入走自绘的三段弹层（SuggestFlyout）。
        // 原生那面只管建议列表本身，焦点/回车/上下键都是它的，我们只喂 ItemsSource。
        TitleBarSearchBox.TextChanged += OnSearchTextChanged;
        TitleBarSearchBox.SuggestionChosen += OnSearchSuggestionChosen;
        TitleBarSearchBox.QuerySubmitted += OnSearchQuerySubmitted;
        TitleBarSearchBox.GotFocus += OnSearchBoxGotFocus;
        // 焦点的来路只有 GettingFocus 这一路报（GotFocus 的 args 不带来源），记一笔给下面开面板判意图用。
        // 委托形状两档不同，挂 lambda 省得对签名。
        TitleBarSearchBox.GettingFocus += (_, e) => _searchBoxByPointer = e.FocusState == FocusState.Pointer;
        TitleBarSearchBox.LostFocus += OnSearchBoxLostFocus;
        // 面板开着的时候窗口在动：框的宽一变就跟着重给一次，别让卡片和框错开一截
        TitleBarSearchBox.SizeChanged += (_, _) =>
        {
            if (_suggestionsShown)
            {
                SyncSuggestPanelWidth();
            }
        };
        TitleBarSearchBox.PreviewKeyDown += OnSearchBoxPreviewKeyDown;
        SuggestFlyout.Closed += (_, _) => ClearSuggestionRows();
        RootLayout.Loaded += (_, _) => _ = EnsureSuggestionDataAsync();
        // 占位文案的口径跟着页面走，这一句是搜索框唯一的文案来源（XAML 那枚 x:Uid 已经摘掉：
        // 带点的资源名在代码里取要写斜杠，不如一开始就由这一句按当下那一站给）
        ApplySearchScope();

        // 切页动画那一档的账：XAML 挂好的那套官方预设先收下来，开关改档时在这套与空集合之间来回换
        // （消费点只有这一处，12 个 Frame.Navigate 入口不用各写一句；页签内层 Frame 的转场不归这里管）
        _documentedTransitions = ContentFrame.ContentTransitions;
        App.Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppSettingsViewModel.PageTransitions))
            {
                ApplyPageTransitions();
            }
        };
        ApplyPageTransitions();

        // 预输入补全的合拍器：官方是每敲一下发一发，我们敲字停 220ms 才发（一发 20KB，且回包按字轮转）
        _sugDebounce = DispatcherQueue.CreateTimer();
        _sugDebounce.Interval = TimeSpan.FromMilliseconds(220);
        _sugDebounce.IsRepeating = false;
        _sugDebounce.Tick += OnSugDebounceTick;

        // 头像属性带着页脚「账号」那颗走；账号本体换了（加号/切号/退出）由下面的 AccountChanged 统一收场。
        ((App)Application.Current).ViewModel.LoginVM.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LoginViewModel.Avatar))
            {
                SyncAccountAvatar();
            }
        };

        // 多账号下只看 IsLoggedIn 不够：A 号切 B 号时它一直是 true，上一号的关注/朋友/精选列表却全失效了。
        ((App)Application.Current).ViewModel.LoginVM.AccountChanged += OnAccountContextChanged;

        // MCP 设置页账号菜单里那枚"添加账号"喊的是 VM（页面够不着窗口）：开的是同一张登录面板。
        ((App)Application.Current).ViewModel.AddAccountRequested += OnAddAccountRequested;
        RootLayout.SizeChanged += (_, _) =>
        {
            if (!ResizeWorkEnabled)
            {
                return; // 诊断实验：窗口尺寸变化时我们的代码一律不跑（见 ResizeWorkEnabled）
            }

            // 让舞台知道窗口在动：缩放期间不做工作集修剪（那是一次同步页表活）
            long t0 = Stopwatch.GetTimestamp();
            MfStageControl.NoteWindowResize();
            UpdateNavFreeze();
            if (_loginDialogOpen)
            {
                FitLoginOverlay();
            }

            _resizeHandlerTicks += Stopwatch.GetTimestamp() - t0;
            NoteResizeBurst();

            // 标题栏命中区续拍：纵向拖动时标题栏尺寸不变、AppTitleBar.SizeChanged 不来，得由这里续
            _titlebarSettle?.Stop();
            _titlebarSettle?.Start();
        };
        _titlebarSettle = DispatcherQueue.CreateTimer();
        _titlebarSettle.Interval = TimeSpan.FromMilliseconds(120);
        _titlebarSettle.IsRepeating = false;
        _titlebarSettle.Tick += (_, _) => NudgeDragRegions();

        // 缩放骤发的帧率取证（见 NoteResizeBurst）：手停下来 400ms 记一行
        _resizeReport = DispatcherQueue.CreateTimer();
        _resizeReport.Interval = TimeSpan.FromMilliseconds(400);
        _resizeReport.IsRepeating = false;
        _resizeReport.Tick += (_, _) => ReportResizeBurst();
        AppTitleBar.Loaded += (_, _) => NudgeDragRegions();
        AppTitleBar.SizeChanged += (_, _) =>
        {
            _titlebarSettle.Stop();
            _titlebarSettle.Start();
        };
        // 顶栏取数后端徽标：短字（插件/空实现）宽度会变，变了就补一拍命中区账。
        TitleBarBackendChip.SizeChanged += (_, _) => NudgeDragRegions();

        // 沉浸态跨控件共享：舞台那颗按钮翻状态，这里收顶栏、藏侧边栏、亮左上角关闭按钮
        Chrome.ImmersiveChanged += ApplyImmersive;

#if !HAS_UNO
        // 桌面通知的静默规则要认「窗口在不在前台」。Window.Activated 是 UI 线程抬的，
        // 这里只写一枚无锁字段，后台线程的推送服务读它即可，不去跨线程问 Window。
        // Skia 档既不发系统通知，Window 上也没有这枚事件，整段不编。
        Activated += (_, e) =>
            NotificationState.WindowActive = e.WindowActivationState != WindowActivationState.Deactivated;
#endif

        // 独立聊天窗点分享卡/群成员时跨进程送来的导航请求：监听并跳到本窗 ContentFrame。
        StartNavRelay();

        // 主窗口关掉时把小窗一起收掉：它挂着那条播放器，留着就成一个没有回处的窗口。
        // 当前号的会话与 guard 材料也在这儿落一次——切号过程中攒的新 cookie 不该只留在内存里。
        Closed += (_, _) =>
        {
            App.Log("MW: Closed 收尾开始");
            Douyin.FeedChanged -= OnBackendFeedChangedForNav;
            MemoryHost.Shutdown();
            NetworkActivity.BusyChanged -= OnNetworkActivityChanged;
            _networkBusyDelay.Stop();
            _networkIdleDelay.Stop();
            TitleBarIcon.SetBusy(false);
            ContentFrame.Navigated -= OnContentFrameNavigatedForSettingsLocate;
#if !HAS_UNO
            GlobalHotkeys.Pressed -= OnGlobalHotkeyPressed;
            GamepadInput.Pressed -= OnGamepadAction;
            GamepadInput.Detach();
            App.Settings.PropertyChanged -= OnShortcutKeysChanged;
            RootLayout.Loaded -= OnRootLayoutLoadedForHotkeyPrompt;
            GlobalHotkeys.Dispose();
            TrayIcon.Dispose();   // 通知区图标先于窗口消失，别留一枚点了没反应的死图标
            DesktopNotificationService.Shutdown();   // 释放 COM 服务器；不 Close 任何窗口，避开 XamlIsland::Close 的 tap
            NotificationState.WindowActive = false;
#endif
            VideoDiskCache.Flush();
            Douyin.Feed.PersistCurrentAccountNow();
            MiniPlayerWindow.Current?.CloseWithoutReturn();
#if !HAS_UNO
            FinishProcessExit();
#endif
        };
    }

    private void OnNetworkActivityChanged(bool _)
    {
        if (!DispatcherQueue.TryEnqueue(SyncNetworkBusy))
        {
            return;
        }
    }

    /// <summary>回到 UI 线程后再读一次总账，回调排队先后不会把已经结束的请求误判成还在忙。</summary>
    private void SyncNetworkBusy()
    {
        if (NetworkActivity.IsBusy)
        {
            _networkIdleDelay.Stop();
            if (!_networkBusy)
            {
                _networkBusy = true;
                _networkBusyDelay.Start();
            }

            return;
        }

        _networkBusyDelay.Stop();
        if (!_networkBusy)
        {
            return;
        }

        _networkIdleDelay.Stop();
        _networkIdleDelay.Start();
    }

    private void OnNetworkBusyDelayTick(object? sender, object e)
    {
        if (_networkBusy && NetworkActivity.IsBusy)
        {
            TitleBarIcon.SetBusy(true);
            return;
        }

        _networkBusy = false;
        TitleBarIcon.SetBusy(false);
    }

    private void OnNetworkIdleDelayTick(object? sender, object e)
    {
        if (NetworkActivity.IsBusy)
        {
            _networkIdleDelay.Stop();
            return;
        }

        _networkBusy = false;
        TitleBarIcon.SetBusy(false);
    }

    /// <summary>
    /// 监听独立聊天窗写来的导航请求文件。FileSystemWatcher 的回调在线程池上，
    /// 导航必须回 UI 线程；文件读后即删（Consume），连写两次也只导航一次。
    /// </summary>
    private void StartNavRelay()
    {
        try
        {
            string folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");
            Directory.CreateDirectory(folder);
            _navRelayWatcher = new FileSystemWatcher(folder, "nav-request.json")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
            };
            _navRelayWatcher.Created += OnNavRelayFile;
            _navRelayWatcher.Changed += OnNavRelayFile;
            _navRelayWatcher.Renamed += OnNavRelayFile;
            _navRelayWatcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            App.Log("导航信箱监听未起：" + ex.Message);
        }
    }

    private void OnNavRelayFile(object sender, FileSystemEventArgs e)
    {
        // 文件写入是 tmp→Move 的原子替换，Created/Renamed 都可能来；排到 UI 线程后统一 Consume。
        DispatcherQueue.TryEnqueue(() =>
        {
            NavRelayService.Request? req = NavRelayService.Consume();
            if (req is null) return;
            if (NavRelayService.IsVideo(req))
            {
                OnShareOpenRequested(null, new WinDouYin.Views.ShareOpenEventArgs(req.VideoId, req.ReviewArgs, req.Context, req.ConversationId));
            }
            else if (NavRelayService.IsSettings(req))
            {
                OnShareAutoSaveSettingsRequested(null, EventArgs.Empty);
            }
            else
            {
                UserProfilePage.Open(ContentFrame, req.SecUid, req.Nickname);
            }
        });
    }

    private object? FindNavItem(string tag)
    {
        foreach (var item in Nav.MenuItems.Concat(Nav.FooterMenuItems))
        {
            if (item is NavItem nav && nav.Tag == tag)
            {
                return item;
            }
        }
        return null;
    }

    /// <summary>宿主标准页面的默认顶部顺序（对应 <see cref="StandardPage"/>；与 AppPages 的 Tag 一致）。</summary>
    private static readonly StandardPage[] DefaultTopNav =
    [
        StandardPage.Featured,
        StandardPage.ForYou,
        StandardPage.Ai,
        StandardPage.Following,
        StandardPage.Friends,
        StandardPage.Live,
        StandardPage.Series,
    ];

    /// <summary>宿主标准页面的默认页脚顺序；账号/设置钉死可见，插件不能隐藏。</summary>
    private static readonly StandardPage[] DefaultFooterNav =
    [
        StandardPage.Account,
        StandardPage.Settings,
    ];

    /// <summary>热切换取数后端（<see cref="Douyin.FeedChanged"/>）后按新插件的导航布局重建导航栏；
    /// 切到空实现且用户没说过「稍后再说」时，自动打开嵌入安装插件页。</summary>
    private void OnBackendFeedChangedForNav()
    {
        bool stub = DouyinBoot.Status is not { FromPlugin: true };
        if (!stub)
        {
            _backendWizardDismissed = false;
        }

        ApplyBackendNavLayout(selectFallback: true);
#if !HAS_UNO
        if (stub && !_backendWizardDismissed && !IsOnboardingOpen)
        {
            ShowOnboarding(rerun: true, backendOnly: true);
        }
#endif
    }

    /// <summary>
    /// 按取数后端插件（可选 <see cref="INavLayoutSource"/>）声明的布局重建左侧导航栏：
    /// 只引用标准页面 id，能调显隐/顺序/标题/图标；账号/设置强制可见；没实现能力或返回空 = 默认布局。
    /// <paramref name="selectFallback"/> 为 false 时（启动期第一次调用）只重排不选页，起始站由后面那步决定；
    /// 为 true 时（热切换）保留当前选中页，当前页被隐藏了就落到第一项可见页。
    /// </summary>
    private void ApplyBackendNavLayout(bool selectFallback)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => ApplyBackendNavLayout(selectFallback));
            return;
        }

        _navItemByTag ??= Nav.MenuItems.Concat(Nav.FooterMenuItems)
            .OfType<NavItem>()
            .Where(n => !string.IsNullOrEmpty(n.Tag))
            .GroupBy(n => n.Tag)
            .ToDictionary(g => g.Key, g => g.First());

        var layout = new Dictionary<StandardPage, NavEntry>();
        if (Douyin.Attached && Douyin.Feed is INavLayoutSource source)
        {
            try
            {
                foreach (NavEntry entry in source.GetNavLayout())
                {
                    layout[entry.Page] = entry;   // 同一页多条以最后一条为准
                }
            }
            catch (Exception ex)
            {
                App.Log("导航：读插件导航布局失败，用默认布局 · " + ex.Message);
                layout.Clear();
            }
        }

        bool stub = DouyinBoot.Status is not { FromPlugin: true };
        string? currentTag = (Nav.SelectedItem as NavItem)?.Tag;
        // 空实现：顶部内容页全收，页脚只留设置（账号依赖取数/登录，一起收）
        List<NavItem> top = stub ? new List<NavItem>() : BuildNavItems(DefaultTopNav, layout, forceVisibleTags: null);
        List<NavItem> footer = stub
            ? BuildNavItems([StandardPage.Settings], layout, forceVisibleTags: ["Settings"])
            : BuildNavItems(DefaultFooterNav, layout, forceVisibleTags: ["Account", "Settings"]);

        Nav.MenuItems.Clear();
        foreach (NavItem item in top)
        {
            Nav.MenuItems.Add(item);
        }

        Nav.FooterMenuItems.Clear();
        foreach (NavItem item in footer)
        {
            Nav.FooterMenuItems.Add(item);
        }

        if (!selectFallback)
        {
            return;
        }

        NavItem? selected = currentTag is null ? null : FindNavItem(currentTag) as NavItem;
        if (selected is not null)
        {
            Nav.SelectedItem = selected;
            return;
        }

        if (stub)
        {
            // 空实现：落「未安装插件」空态页，导航只留设置
            Nav.SelectedItem = null;
            if (ContentFrame.CurrentSourcePageType != typeof(WinDouYin.Views.BackendMissingPage))
            {
                ContentFrame.Navigate(typeof(WinDouYin.Views.BackendMissingPage));
                ContentFrame.BackStack.Clear();
                SyncTitleBarBack();
            }

            return;
        }

        // 当前页被插件隐藏了：落到第一项可见的顶部页（顶部全没就退页脚）
        NavItem? fallback = top.Concat(footer).FirstOrDefault();
        if (fallback is not null)
        {
            SelectAndNavigateNavItem(fallback);
        }
    }

    /// <summary>按标准页面默认顺序 + 插件布局排出 NavItem 列表：过滤隐藏页、应用标题/图标覆盖、按 Order 排序。</summary>
    private List<NavItem> BuildNavItems(
        StandardPage[] defaults, Dictionary<StandardPage, NavEntry> layout, string[]? forceVisibleTags)
    {
        var ordered = new List<(NavItem Item, int Order, int DefaultIndex)>();
        for (int i = 0; i < defaults.Length; i++)
        {
            StandardPage page = defaults[i];
            string tag = page.ToString();
            if (_navItemByTag is null || !_navItemByTag.TryGetValue(tag, out NavItem? item))
            {
                continue;
            }

            layout.TryGetValue(page, out NavEntry? entry);
            bool forced = forceVisibleTags is not null && forceVisibleTags.Contains(tag);
            bool visible = forced || (entry?.Visible ?? true);
            if (!visible)
            {
                continue;
            }

            item.ApplyOverrides(
                string.IsNullOrWhiteSpace(entry?.TitleOverride) ? null : entry!.TitleOverride,
                string.IsNullOrWhiteSpace(entry?.IconGlyphOverride) ? null : entry!.IconGlyphOverride);
            ordered.Add((item, entry?.Order ?? i, i));
        }

        return ordered
            .OrderBy(static x => x.Order)
            .ThenBy(static x => x.DefaultIndex)
            .Select(static x => x.Item)
            .ToList();
    }

    /// <summary>选中并跳到某个导航项（设置页不在 AppPages 里，单独认）。</summary>
    private void SelectAndNavigateNavItem(NavItem item)
    {
        Nav.SelectedItem = item;
        if (item.Tag == "Settings")
        {
            if (ContentFrame.CurrentSourcePageType != typeof(SettingsPage))
            {
                ContentFrame.Navigate(typeof(SettingsPage));
            }
        }
        else if (AppPages.Find(item.Tag) is { } page)
        {
            NavigateTo(page);
        }
        else
        {
            return;
        }

        ContentFrame.BackStack.Clear();
        SyncTitleBarBack();
    }

    /// <summary>页脚「账号」的图标：登录账号的头像；没有头像（未登录/取图失败）就回落到人形字形。</summary>
    private void SyncAccountAvatar()
    {
        if (_accountNavItem is not null)
        {
            _accountNavItem.Avatar = ((App)Application.Current).ViewModel.LoginVM.Avatar;
        }
    }

    private void Nav_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is not NavItem item)
        {
            return;
        }

        // 「设置」是页脚自己摆的一枚，不进 AppPages（那张表只列"启动页面"下拉能选谁）
        if (item.Tag == "Settings")
        {
            if (ContentFrame.CurrentSourcePageType != typeof(SettingsPage))
            {
                ContentFrame.Navigate(typeof(SettingsPage));
            }
        }
        else if (AppPages.Find(item.Tag) is { } page)
        {
            NavigateTo(page);
        }
        else
        {
            return;
        }

        // 点左栏那几项是"换根页面"、不是"往里钻"：清掉回访栈，返回键才只在真有来路的地方出现
        ContentFrame.BackStack.Clear();
        SyncTitleBarBack();
    }

#if !HAS_UNO

    private IReadOnlyList<HotkeyFailure> _startupHotkeyFailures = [];
    private bool _hotkeyConflictPromptShown;

    /// <summary>手柄连拨进度的一段：累计拨了多少、朝向哪边、上次什么时候拨的（停手超时重开一段）。</summary>
    private const int SeekBurstResetMs = 600;
    private double _seekBurstSeconds;
    private int _seekBurstDirection;
    private long _seekBurstTick;

    private void OnShortcutKeysChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettingsViewModel.ShortcutKeys))
        {
            ApplyGlobalHotkeys();
            return;
        }

        // 占用检测开关当场生效：开→重新检测并挂行内警告，关→清掉警告（热键仍照常注册）
        if (e.PropertyName == nameof(AppSettingsViewModel.HotkeyConflictDetection))
        {
            ApplyGlobalHotkeys();
            return;
        }

        // 手柄改键账一变就整盘换表：改完当场生效，不用重启
        if (e.PropertyName == nameof(AppSettingsViewModel.GamepadButtons))
        {
            GamepadInput.Apply(App.Settings.EffectiveGamepadBindings());
            return;
        }

        // 震动开关同样当场生效
        if (e.PropertyName == nameof(AppSettingsViewModel.GamepadRumble))
        {
            GamepadInput.HapticsEnabled = App.Settings.GamepadRumble;
        }
    }

    /// <summary>把当前这 4 条组合整盘交给系统重注册；失败的类型/错误码挂回设置页那几行。</summary>
    private void ApplyGlobalHotkeys(bool initial = false)
    {
        // 注册照常做——关掉检测只是不提示，热键本身还得能用
        IReadOnlyList<HotkeyFailure> failures = GlobalHotkeys.Apply(App.Settings.EffectiveGlobalShortcuts());

        if (!App.Settings.HotkeyConflictDetection)
        {
            App.Settings.MarkGlobalHotkeyFailures([]);
            _startupHotkeyFailures = [];
            if (failures.Count > 0)
            {
                App.Log("MW: 已关闭占用检测，忽略 " + failures.Count + " 条注册失败");
            }
            return;
        }

        App.Settings.MarkGlobalHotkeyFailures(failures);

        if (initial)
        {
            _startupHotkeyFailures = failures;
        }

        if (failures.Count > 0)
        {
            App.Log("MW: 系统热键注册失败 " + string.Join(",", failures.Select(failure => failure.Tag)));
        }
    }

    /// <summary>
    /// 启动首屏落定后弹一次冲突提示（与微信「检测到你以下的快捷键被占用」同一形态）：
    /// 只提示启动那一轮的失败，之后用户在设置页改键时看行内红三角，不再反复弹。
    /// </summary>
    private void OnRootLayoutLoadedForHotkeyPrompt(object sender, RoutedEventArgs e)
    {
        RootLayout.Loaded -= OnRootLayoutLoadedForHotkeyPrompt;

        if (_hotkeyConflictPromptShown || _startupHotkeyFailures.Count == 0)
        {
            return;
        }

        _hotkeyConflictPromptShown = true;
        DispatcherQueue.TryEnqueue(() => _ = ShowHotkeyConflictDialogAsync());
    }

    private async Task ShowHotkeyConflictDialogAsync()
    {
        if (RootLayout.XamlRoot is not { } xamlRoot)
        {
            return;
        }

        var lines = new List<string>
        {
            Strings.Get("Settings_ShortcutConflictDialog/Content"),
            string.Empty,
        };

        foreach (HotkeyFailure failure in _startupHotkeyFailures)
        {
            ShortcutAction? action = ShortcutActions.Find(failure.Tag);
            lines.Add(string.Format(
                Strings.Get("Settings_ShortcutConflictDialog/Item_Format"),
                action is null ? failure.Tag : Strings.Get(action.TitleKey),
                failure.Combo));
        }

        // 「不再检测」勾上就把总闸关掉：热键照常注册，只是以后不再检测占用、不再弹这张框
        var noMoreDetect = new CheckBox
        {
            Content = Strings.Get("Settings_ShortcutConflictDialog/NoMoreDetect"),
            IsChecked = false,
            Margin = new Thickness(0, 14, 0, 0),
        };
        var content = new StackPanel();
        content.Children.Add(new TextBlock
        {
            Text = string.Join("\n", lines),
            TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(noMoreDetect);

        var dialog = new ContentDialog
        {
            Title = Strings.Get("Settings_ShortcutConflictDialog/Title"),
            Content = content,
            PrimaryButtonText = Strings.Get("Settings_ShortcutConflictDialog/PrimaryButtonText"),
            CloseButtonText = Strings.Get("Settings_ShortcutConflictDialog/CloseButtonText"),
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = App.GetPopupTheme(),
            XamlRoot = xamlRoot,
        };

        try
        {
            ContentDialogResult result = await dialog.ShowAsync();

            if (noMoreDetect.IsChecked == true)
            {
                App.Settings.HotkeyConflictDetection = false;
                App.Log("MW: 勾选「不再检测快捷键占用情况」");
            }

            if (result == ContentDialogResult.Primary)
            {
                OpenShortcutSettings();
            }
        }
        catch (Exception ex)
        {
            // 启动当口已经有别的 ContentDialog 开着时 ShowAsync 会抛；提示错过就错过，别拖累启动
            App.Log("MW: 热键冲突提示打不开：" + ex.Message);
        }
    }

    /// <summary>「去重设」：换到设置页并落到快捷键页签的「全局」组。</summary>
    private void OpenShortcutSettings() => OpenSettingsAt("shortcut-global");

    /// <summary>
    /// 系统热键按下：这几条只碰"窗口"与"当前播放位"，不经过焦点，也不管程序在不在前台。
    /// </summary>
    private void OnGlobalHotkeyPressed(string tag)
    {
        switch (tag)
        {
            case "global-toggle-window":
                ToggleMainWindow();
                break;

            case "global-play-pause":
                ToggleGlobalPlayback();
                break;

            case "global-prev":
                SkipGlobalVideo(-1);
                break;

            case "global-next":
                SkipGlobalVideo(1);
                break;
        }
    }

#if !HAS_UNO
    /// <summary>
    /// 关窗三选（托盘开着时）：先 Cancel 住系统关闭，再弹 ContentDialog 问
    /// 「缩到托盘 / 退出程序 / 取消」。托盘开关关掉、或托盘菜单已经明确点过退出（_allowClose）就照常关。
    /// <para>
    /// 「记住此选项」把选择落成 <c>AppSettings.CloseAction</c>：下次进这一拍直接照办——
    /// Tray 只 Hide、Exit 直接放行这一次的 Close，都不再弹框。想改回来去设置→程序「关闭窗口时」。
    /// Cancel 必须写在 await 之前——Closing 不给 deferral，异步问话这一会儿得让窗口自己先站住
    /// （官方窗口管理文档与 microsoft-ui-xaml#8459 里都是这个写法）。用户选「退出程序」后
    /// 由 RequestExit 再调一次 Close，那一拍 _allowClose 为真，直接放行。
    /// </para>
    /// </summary>
    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose || !App.Settings.TrayEnabled)
        {
            return;
        }

        // 调试器附加时不认「缩到托盘」：那一档只 Cancel + Hide，窗口一藏进程就留在后台，
        // 在 VS 里看起来就是「关不掉、F5 会话不结束、任务管理器还挂着一个百来 MB 的空壳」。
        // 调试场景本来也不需要托盘那点秒开，直接放行这次关闭，让 Closed 与 FinishProcessExit 照常走。
        if (Debugger.IsAttached)
        {
            App.Log("MW: 调试器附加 → 忽略关窗策略，直接退出");
            return;
        }

        // 记住过「退出程序」：不 Cancel，让这一拍系统关闭照常走完（Closed 里的清理照跑）
        string remembered = App.Settings.CloseAction;
        if (remembered == CloseActions.ExitTag)
        {
            return;
        }

        if (remembered == CloseActions.TrayTag)
        {
            args.Cancel = true;
            HideToTray();
            return;
        }

        args.Cancel = true;
        if (_closeDialogOpen)
        {
            return;
        }

        _closeDialogOpen = true;
        try
        {
            await ShowCloseChoiceAsync();
        }
        finally
        {
            _closeDialogOpen = false;
        }
    }

    private async Task ShowCloseChoiceAsync()
    {
        if (RootLayout.XamlRoot is not { } xamlRoot)
        {
            return;
        }

        // 「记住此选项」：勾了才把本次选择写进 CloseAction，取消不算表态。
        // 设置→程序那枚下拉是它的回改入口，不然勾过「退出程序」就再也见不到这张框了。
        var remember = new CheckBox
        {
            Content = Strings.Get("Tray_CloseDialog/Remember"),
            IsChecked = false,
            Margin = new Thickness(0, 14, 0, 0),
        };
        var content = new StackPanel();
        content.Children.Add(new TextBlock
        {
            Text = Strings.Get("Tray_CloseDialog/Content"),
            TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(remember);

        var dialog = new ContentDialog
        {
            Title = Strings.Get("Tray_CloseDialog/Title"),
            Content = content,
            PrimaryButtonText = Strings.Get("Tray_CloseDialog/PrimaryButtonText"),
            SecondaryButtonText = Strings.Get("Tray_CloseDialog/SecondaryButtonText"),
            CloseButtonText = Strings.Get("Tray_CloseDialog/CloseButtonText"),
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = App.GetPopupTheme(),
            XamlRoot = xamlRoot,
        };

        ContentDialogResult result;
        try
        {
            result = await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            // 已经有别的 ContentDialog 开着时 ShowAsync 会抛：这一拍把窗口留住，先让人处理那张
            App.Log("MW: 关窗确认打不开：" + ex.Message);
            return;
        }

        bool keep = remember.IsChecked == true;
        if (result == ContentDialogResult.Primary)
        {
            // 缩到托盘后进程还在，交给外层那套 500ms 防抖落盘即可
            if (keep)
            {
                App.Settings.CloseAction = CloseActions.TrayTag;
            }

            HideToTray();
        }
        else if (result == ContentDialogResult.Secondary)
        {
            if (keep)
            {
                App.Settings.CloseAction = CloseActions.ExitTag;
                // 进程马上就结束，等不到防抖：先把这一票写进 settings.json 再放行 Close
                await ((App)Application.Current).ViewModel.FlushAsync();
            }

            RequestExit();
        }
    }

    /// <summary>缩到托盘：窗口只是 Hide，HWND、播放管线、消息子类都还活着，托盘左键能捞回来。</summary>
    internal void HideToTray()
    {
        AppWindow.Hide();
        NotificationState.WindowActive = false;
    }

    /// <summary>托盘左键/菜单「显示主窗口」：先 Show，最小化那档再 Restore，最后 Activate。</summary>
    internal void RestoreFromTray()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }

        Activate();
        NotificationState.WindowActive = true;
    }

    /// <summary>托盘菜单「退出」与确认框「退出程序」共用的出口：放行一次真正的 Close，让 Closed 里的清理照跑。</summary>
    internal void RequestExit()
    {
        App.Log("MW: RequestExit → Close");
        _allowClose = true;
        Close();
    }

    /// <summary>
    /// 主窗关掉之后，<b>显式</b>把 XAML 事件循环收掉——否则进程会留下一个没有窗口的空壳。
    /// <para>
    /// WinUI 3 桌面应用默认 <c>DispatcherShutdownMode=OnLastWindowClose</c>：该线程上
    /// <b>所有</b> XAML 窗口都关闭，事件循环才退出（Windows App SDK 应用生命周期文档）。
    /// 而托盘菜单那扇 1×1 宿主窗为了躲 VS XAML 诊断 tap 的崩溃，是整进程单例、
    /// 只 <c>Hide()</c> 永不 <c>Close()</c>（见 §83），于是「最后一扇窗」永远不出现：
    /// 主窗消失了，XAML 根与消息循环还在空转，任务管理器里就是那枚百来 MB 的进程。
    /// </para>
    /// <para>
    /// 这里不 <c>Close()</c> 菜单窗，只排队 <c>EnqueueEventLoopExit()</c>：退出消息排在队尾，
    /// 让托盘菜单的 Closed / Dismiss 与上面那些落盘先跑完，同时绕开
    /// <c>XamlIsland::Close</c> 那条诊断 tap 的崩溃栈。拿不到队列、或 3 秒后仍未退出时
    /// 由 <c>Application.Exit()</c>（PostQuitMessage）兜底。「缩到托盘」只 Hide 主窗、
    /// 不触发 Closed，所以不会误退。
    /// </para>
    /// </summary>
    private static void FinishProcessExit()
    {
        TrayMenuWindow.PrepareForExit();

        DispatcherQueue? queue = DispatcherQueue.GetForCurrentThread();
        if (queue is null)
        {
            // 拿不到队列（理论上只在非 UI 线程发生）：Application.Exit 走 PostQuitMessage 兜底，
            // 同样不销毁任何窗口。
            Application.Current.Exit();
            App.Log("MW: 已调 Application.Exit 兜底");
            return;
        }

        queue.EnqueueEventLoopExit();
        App.Log("MW: 已排队退出事件循环");

        // 兜底：万一这枚队列消息没被当前事件循环吃到（SDK 实现差异），3 秒后走
        // Application.Exit → PostQuitMessage。事件循环若已正常退出，这枚一次性计时器
        // 根本等不到触发，进程早就结束了。
        try
        {
            DispatcherQueueTimer watchdog = queue.CreateTimer();
            _exitWatchdog = watchdog;
            watchdog.Interval = TimeSpan.FromSeconds(3);
            watchdog.Tick += (_, _) =>
            {
                watchdog.Stop();
                App.Log("MW: 退出兜底 → Application.Exit");
                Application.Current.Exit();
            };
            watchdog.Start();
        }
        catch (Exception ex)
        {
            App.Log("MW: 退出兜底计时器没挂上：" + ex.Message);
        }
    }

    private void OnTrayShowRequested() => RestoreFromTray();

    private void OnTrayExitRequested() => RequestExit();
#endif

    /// <summary>
    /// 最小化/还原主窗口。这里不收成 Hide：热键这一路只管最小化/还原，藏窗口另走托盘那扇门
    /// （HideToTray / RestoreFromTray）；最小化留在任务栏，手也能点回来。
    /// 热键按下的这一拍前台权限归本进程，所以 Activate 不会被前台锁挡掉。
    /// </summary>
    private void ToggleMainWindow()
    {
        if (!AppWindow.IsVisible
            || AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
        {
            AppWindow.Show();
            // 只把"最小化"捞回来：还原前若是最大化，Restore 会把窗口缩成普通大小
            if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            {
                presenter.Restore();
            }

            Activate();
            return;
        }

        // 全屏/沉浸那几档不是 OverlappedPresenter，热键这一下不动它
        if (AppWindow.Presenter is OverlappedPresenter overlapped)
        {
            overlapped.Minimize();
        }
    }

    /// <summary>
    /// 播放/暂停：小窗开着就先管小窗（声音在它那儿）；否则找主窗台前那一页（视频页或直播页）。
    /// 都没有播放位（比如停在精选列表上）就什么都不做，不装作按到了。
    /// </summary>
    private void ToggleGlobalPlayback()
    {
        if (MiniPlayerWindow.Current is { } mini)
        {
            if (mini.Player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
            {
                mini.Player.Pause();
            }
            else
            {
                mini.Player.Play();
            }

            return;
        }

        if (VideoPage.FrontPage is { } video)
        {
            video.TogglePlayback();
            return;
        }

        // 直播不走舞台那套播放器（自己一枚 MediaPlayer），台前没视频页时问它
        LiveRoomPage.FrontLivePage?.TogglePlayback();
    }

    /// <summary>
    /// 上一条/下一条：与方向键同一条宿主换台路。小窗占着播放器时不接——
    /// 那一台的换台会把小窗里正在放的源整条掐掉。
    /// </summary>
    private void SkipGlobalVideo(int direction)
    {
        if (MiniPlayerWindow.Current is not null)
        {
            return;
        }

        VideoPage.FrontPage?.RequestSwitch(direction);
    }

    /// <summary>
    /// Xbox 手柄动作：与键盘/系统热键走同一批入口——换条走 <see cref="SkipGlobalVideo"/>、
    /// 暂停走 <see cref="ToggleGlobalPlayback"/>，其余（音量、快进快退、点赞/收藏/评论/全屏/弹幕）
    /// 交给台前视频页的 <see cref="VideoPage.InvokeShortcut"/>。动作实现一处不写第二份。
    /// <para>
    /// 没有台前视频页时：暂停仍可落到小窗/直播（<see cref="ToggleGlobalPlayback"/> 自己认），
    /// 换条被 <see cref="SkipGlobalVideo"/> 的小窗守卫挡掉，其余动作自然什么都不做。
    /// </para>
    /// <para>
    /// <paramref name="strength"/> 是模拟量（0..1）：摇杆推出来的动作带推杆比例，
    /// 十字键/按键给 0。快进/快退拿它做"推多少拨多少"，按键绑定则退回固定档。
    /// </para>
    /// </summary>
    private void OnGamepadAction(string action, double strength)
    {
        // 手柄没有按键提示层可看：每发一行日志，插着手柄按两下就能判「读到没有、落到哪个动作」。
        // 摇杆推出来的那一发带上强度——快进/快退的速度就是按它算的，排查时一眼看得出推了多少。
        App.Log(strength > 0
            ? $"gamepad: 动作 {action}（摇杆强度 {strength:F2}）"
            : "gamepad: 动作 " + action);

        // 先给手感（震动），再做事：动作里有的要等网络，震动不该跟着慢半拍。
        // 快进/快退、以及"评论开着时的上下（那是滚评论）"是例外——它们的震动在 case 里给。
        bool scrollComments = action is "prev" or "next"
            && VideoPage.FrontPage is { IsCommentsPaneOpen: true };

        if (!scrollComments && action is not ("seek-fwd" or "seek-back"))
        {
            GamepadInput.PlayHaptic(action);
        }

        switch (action)
        {
            case "pause":
                ToggleGlobalPlayback();
                return;

            case "prev":
                if (VideoPage.FrontPage is { IsCommentsPaneOpen: true } commentsUp)
                {
                    ScrollComments(commentsUp, -1, strength);
                    return;
                }

                SkipGlobalVideo(-1);
                return;

            case "next":
                if (VideoPage.FrontPage is { IsCommentsPaneOpen: true } commentsDown)
                {
                    ScrollComments(commentsDown, +1, strength);
                    return;
                }

                SkipGlobalVideo(1);
                return;

            case "vol-up":
                VideoPage.FrontPage?.AdjustVolume(VideoPage.VolumeStep);
                return;

            case "vol-down":
                VideoPage.FrontPage?.AdjustVolume(-VideoPage.VolumeStep);
                return;

            case "seek-fwd":
                if (VideoPage.FrontPage is { } forward)
                {
                    // 往前进：右握把响，越拨越大；摇杆推多少拨多少（按键绑定走固定档）
                    GamepadInput.PlaySeekHaptic(+1);
                    SeekBurst(+1, forward, SeekStepOf(strength));
                }

                return;

            case "seek-back":
                if (VideoPage.FrontPage is { } backward)
                {
                    // 往回退：左握把响，越拨越大；同样按推杆比例给速度
                    GamepadInput.PlaySeekHaptic(-1);
                    SeekBurst(-1, backward, SeekStepOf(strength));
                }

                return;

            default:
                // like / collect / comment / fullscreen / danmaku …：一律按快捷键表的 Tag 走舞台入口
                VideoPage.FrontPage?.InvokeShortcut(action);
                return;
        }
    }

    /// <summary>
    /// 快进/快退这一次拨多少秒：**摇杆推出来的**按推杆比例线性给速度（推到底
    /// <see cref="VideoPage.SeekStickMaxSeconds"/> 秒，推一半就是一半，至少 1 秒）；
    /// **绑在按键/十字键上**的没有模拟量（强度 0），一律走固定档 <see cref="VideoPage.SeekStepSeconds"/> 秒。
    /// </summary>
    private static double SeekStepOf(double strength) =>
        strength > 0
            ? Math.Max(1, VideoPage.SeekStickMaxSeconds * strength)
            : VideoPage.SeekStepSeconds;

    /// <summary>
    /// 手柄拨进度：这一发按 <paramref name="step"/> 秒拨，并把同一段连续拨动里的**累计**报给提示——
    /// 用户该看到的是"这段一共快进/后退了多少秒"，不是每发那一步。
    /// 停手 <see cref="SeekBurstResetMs"/> 以上或换方向就重开一段。
    /// </summary>
    private void SeekBurst(int direction, VideoPage page, double step)
    {
        long now = Environment.TickCount64;
        if (direction != _seekBurstDirection || now - _seekBurstTick > SeekBurstResetMs)
        {
            _seekBurstSeconds = 0;
            _seekBurstDirection = direction;
        }

        _seekBurstTick = now;

        double moved = page.SeekBy(direction * step, quiet: true);
        if (moved == 0)
        {
            return;   // 顶到头/尾了：画面没动，提示也不该跟着加
        }

        _seekBurstSeconds += moved;
        page.ShowSeekToast(_seekBurstSeconds);
    }

    /// <summary>
    /// 评论面板开着时，上下改成滚评论（换条让位——那是最顺手的轴，评论一开就该读评论）。
    /// 摇杆推多少滚多少（推到底 <see cref="VideoPage.ScrollCommentsMaxStep"/> 像素/发），
    /// 绑在按键/十字键上按同一档固定步长；滚不动（到顶/到底）给一发"顶住"的震动。
    /// </summary>
    private void ScrollComments(VideoPage page, int direction, double strength)
    {
        double step = strength > 0
            ? Math.Max(VideoPage.ScrollCommentsMinStep, VideoPage.ScrollCommentsMaxStep * strength)
            : VideoPage.ScrollCommentsMaxStep;

        if (page.ScrollCommentsBy(direction * step))
        {
            GamepadInput.PlayScrollHaptic();
        }
        else
        {
            GamepadInput.PlayScrollEdgeHaptic();
        }
    }

#endif

    /// <summary>
    /// 顶栏那颗返回键（模板里的 <c>PART_BackButton</c>）要不要进场。<b>true = 照常按 <c>CanGoBack</c> 亮/藏</b>。
    /// 留这个开关只为取证：再遇到顶栏相关的原生崩溃，把它设 false 让那颗延迟零件永不进树，一眼分辨是不是它。
    /// 2026-10-21 那次 <c>0xC0000005</c> 就是用它排除过一轮（设 false 照崩 ⇒ 与返回键无关）。
    /// 开着它时命中区要替那颗键挖洞，见 <see cref="SetRegionsForCustomTitleBar"/>。
    /// </summary>
    internal static readonly bool TitleBarBackButtonEnabled = true;

    /// <summary>
    /// 返回键归标题栏那颗（NavigationView 栏顶那颗永久收着）：只在真有来路时出现，不常驻占位。
    /// 亮/藏之后请控件自己重算一次命中区——顶栏这本账归系统 TitleBar 控件，我们只在沉浸态才动手。
    /// </summary>
    private void SyncTitleBarBack()
    {
        if (TitleBarBackButtonEnabled)
        {
            // 焦点交接不在这儿做：返回键收起时焦点往哪儿落，由顶栏那一格程序名当落点垫接着
            // （MainWindow.xaml 里那枚透明按钮，模板顺序正好紧跟这颗键）。
            AppTitleBar.IsBackButtonVisible = ContentFrame.CanGoBack;
        }

        NudgeDragRegions();
    }

    /// <summary>两档的影子控件共用这一个处理器：sender 只能收 object——Windows 档那枚事件是 TypedEventHandler&lt;TitleBar, object&gt;，Skia 档是 TypedEventHandler&lt;AppTitleBar, object&gt;，写具体类型就只吃得下一边。</summary>
    private void OnTitleBarBackRequested(object sender, object args)
    {
        if (ContentFrame.CanGoBack)
        {
            ContentFrame.GoBack();
        }
    }

    /// <summary>按注册表导航：本人主页和他人主页共用一个 Page 类型，但参数不一样，不能只比对类型。</summary>
    private void NavigateTo(AppPage page)
    {
        if (page.SelfProfile)
        {
            if (ContentFrame.Content is UserProfilePage { IsSelfProfile: true })
            {
                return;   // 已经在本人主页上：再点一次不重载、不丢翻到的页
            }

            UserProfilePage.OpenSelf(ContentFrame);
            return;
        }

        if (ContentFrame.CurrentSourcePageType != page.PageType)
        {
            ContentFrame.Navigate(page.PageType);
        }
    }

    private bool _loginDialogOpen;

    private void OnLoginRequested() => _ = OpenLoginDialogAsync(addAccount: false);

    private void OnAddAccountRequested() => _ = OpenLoginDialogAsync(addAccount: true);

    /// <summary>
    /// 当前号换了：消息面板、账号相关页面都得跟着换，不能把上一个号的列表继续摆着。
    /// 前台页重建一次就够；不在前台的本人主页只记脏，等导航回来自动重载。
    /// </summary>
    private void OnAccountContextChanged()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(OnAccountContextChanged);
            return;
        }

        MessagesSplit.IsPaneOpen = false;
        MessagesLayer.Reset();
        // 换号/登录/退出：头像角标的消息数按新号重取一遍（未登录会自己跳过，清空那一路在 Reset 里）
        _ = MessagesLayer.PrepareBadgeAsync();
        _noticesFlyout?.Hide();

        // 池里的 Enabled 详情页（关系列表等）还挂着上一个号的名单，一律丢掉；
        // 压两秒后 MemoryHost 的后台同步会按新档位 + 水位重新把池撑起来。
        MemoryHost.InvalidatePageCache();

        // 换号/登录/退出都算：通知未读数按新号重取一遍（未登录会自己清空）。
        _ = ((App)Application.Current).ViewModel.NoticesVM.RefreshUnreadAsync();

        // 精选账本按号分：先作废旧内容，再在后台把「全部」第一页给新号取回来。
        // 页面在缓存里复用时不会因为这行重建，但账面已经清空，OnPageLoaded 会重新铺。
        string featuredUid = Douyin.Feed.MyUid.Length > 0 ? Douyin.Feed.MyUid : Douyin.Feed.CurrentAccountUid;
        FeaturedViewModel.Shared.ResetForAccount(featuredUid);

        // 换号之后重来一轮预读取：勾着哪几类由设置页「页面」那一档说了算，
        // 登录与不然各页自己判（精选要登录，直播/短剧匿名也回数据）。
        PagePrefetch.RunAfter(TimeSpan.FromSeconds(2));

        // 搜索历史也按号分本；标脏一次，下次聚焦搜索框重新读当前那本。
        _historyUid = null;

        if (_profilePage is not null)
        {
            _profilePage.MarkSelfProfileStale();
            if (ReferenceEquals(ContentFrame.Content, _profilePage) && _profilePage.IsSelfProfile)
            {
                _profilePage.ReloadSelfProfile();
                SyncAccountAvatar();
                return;
            }
        }

        switch (ContentFrame.Content)
        {
            case FeaturedPage featured:
                // 精选页有按分类的账本，直接把账清到新号并重铺，别赌缓存页重新 Loaded。
                featured.ReloadForAccountChange();
                break;
            case FollowingPage:
            case FriendsPage:
                ReNavigateCurrentPage();
                break;
        }

        SyncAccountAvatar();
    }

    /// <summary>搜索历史按账号分本：uid 没认出来就归到"匿名"那一本，别让 A 号的词跑到 B 号面板上。</summary>
    private static string CurrentSearchUid() =>
        Douyin.Feed.MyUid.Length > 0 ? Douyin.Feed.MyUid : Douyin.Feed.CurrentAccountUid;

    /// <summary>把当前这一站整页重建（账号切了，页面上的关注/朋友/精选列表都不再属于这个号）。</summary>
    private void ReNavigateCurrentPage()
    {
        Type? pageType = ContentFrame.CurrentSourcePageType;
        if (pageType is null)
        {
            return;
        }

        ContentFrame.BackStack.Clear();
        ContentFrame.Navigate(pageType);
        SyncTitleBarBack();
    }

    private void OnMessagesRequested()
    {
        MessagesSplit.IsPaneOpen = true;
        _ = MessagesLayer.OpenAsync();
    }

    /// <summary>系统通知被点：唤醒窗口后展开头像菜单里那面互动通知面板。</summary>
    public void ShowNotices() => OnNoticesRequested();

    /// <summary>
    /// 系统通知被点：按 conversationId 打开对应会话。
    /// 现有 <c>OpenChatAsync</c> 只吃 MessageRow，冷启动时会话列表可能还没拉回来，
    /// 所以先开面板（内部会 LoadAsync），再短时等那一行出现；够不着就只停在列表，不报错、不弹框。
    /// </summary>
    public async Task OpenConversationByIdAsync(string conversationId)
    {
        if (string.IsNullOrEmpty(conversationId) || !Douyin.Feed.IsLoggedIn)
        {
            return;
        }

        MessagesSplit.IsPaneOpen = true;
        await MessagesLayer.OpenAsync();

        for (int i = 0; i < 40; i++)
        {
            foreach (MessageRow row in MessagesLayer.Messages.Rows)
            {
                if (string.Equals(row.Conversation.Id, conversationId, StringComparison.Ordinal))
                {
                    // 走面板那条完整入口：它除了开聊天，还会把虚拟化列表按到最新一条。
                    // 直接调 VM.OpenChatAsync 会停在重建后的最顶上。
                    await MessagesLayer.OpenConversationAsync(row);
                    return;
                }
            }

            await Task.Delay(200);
        }
    }

    /// <summary>头像菜单「通知」打开的面板：与账号菜单同一处锚点，挂在账号格下面。</summary>
    private Flyout? _noticesFlyout;

    private NoticePanel? _noticePanel;

    /// <summary>
    /// 账号菜单刚 Hide 就开第二枚弹层，同一拍里前者收尾会被当成外部点击把新的关掉；
    /// 等这一轮消息泵走完（Low）再开。
    /// </summary>
    private void OnNoticesRequested() =>
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, ShowNoticesFlyout);

    private void ShowNoticesFlyout()
    {
        if (_noticesFlyout is null)
        {
            _noticePanel = new NoticePanel();
            _noticePanel.VideoRequested += OnNoticeVideoRequestedFromPanel;
            _noticePanel.UserRequested += OnNoticeUserRequestedFromPanel;
            _noticePanel.LoginRequested += OnNoticeLoginRequested;

            _noticesFlyout = new Flyout
            {
                Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
                Content = _noticePanel,
            };
#if !HAS_UNO
            // 与账号菜单/搜索建议同一口径：Uno 没实现这枚属性，只在 Windows 侧设。
            _noticesFlyout.ShouldConstrainToRootBounds = true;
#endif
            _noticesFlyout.Opened += OnNoticesFlyoutOpened;
            _noticesFlyout.Closed += (_, _) => NotificationState.NoticesVisible = false;
        }

        NotificationState.NoticesVisible = true;
        _noticesFlyout.ShowAt(AccountBadgeHost);
    }

    private void OnNoticesFlyoutOpened(object? sender, object e)
    {
        App.ApplyFlyoutTheme(sender!, e);
        _ = _noticePanel!.OpenAsync();
    }

    /// <summary>
    /// 通知行点进作品。@我的那一路把"在哪条评论里提到我"一起带上（type 45 的回包在 schema_url 里给了 cid）：
    /// 视频页会把那条按来源评论置顶到评论区，并强制展开评论面板；其余类型走普通视频入口。
    /// </summary>
    private void OnNoticeVideoRequestedFromPanel(NoticeRow row)
    {
        _noticesFlyout?.Hide();

        NoticeItem item = row.Source;
        SharedReviewArgs? review = item.Type == 45 && item.CommentId.Length > 0
            ? new SharedReviewArgs(item.ContentText, item.User.Nickname, item.CommentId, string.Empty, item.User.SecUid)
            : null;
        OnNoticeVideoRequested(item.AwemeId, review);
    }

    private void OnNoticeUserRequestedFromPanel(string secUid, string nickname)
    {
        _noticesFlyout?.Hide();
        OnNoticeUserRequested(secUid, nickname);
    }

    private void OnNoticeLoginRequested()
    {
        _noticesFlyout?.Hide();
        OnLoginRequested();
    }

    /// <summary>顶栏下载图标的一本状态账。
    /// 「有没有在下的」决定露，「下完那批看过没有」决定收——用户点开一次进度表（<see cref="_downloadsSeen"/>）
    /// 就把那一批完成当成看过了，图标收回；账上没行时本来就没什么可露。</summary>
    private bool _downloadsSeen = true;

    private bool _downloadsWasRunning;

    private bool _downloadFlyoutOpen;

    /// <summary>下载账本变了就重算：露不露图标、要不要那颗小点、「收起」按钮和空提示。
    /// 「收起」还在下的时候先藏掉，免得手一滑把正在下的那条从屏上摘了（摘了就只能等它自己落定）。</summary>
    private void OnDownloadsChanged()
    {
        bool running = DownloadTracker.HasRunning;

        // 最后一条正好在这一步落定：这一批"下完了"还没人看过，seen 归 false，图标得继续留着。
        if (_downloadsWasRunning && !running)
        {
            _downloadsSeen = false;
        }

        _downloadsWasRunning = running;
        if (DownloadTracker.Jobs.Count == 0)
        {
            _downloadsSeen = true;
        }

        DownloadClearButton.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        DownloadActiveDot.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        DownloadEmpty.Visibility = DownloadTracker.Jobs.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        ApplyDownloadIcon();
    }

    /// <summary>按 <see cref="_downloadsSeen"/> 那本账画图标：有行且（还在下 或 下完还没人看过）才露。
    /// 进度表开着的时候不动这一条——按钮一收，Flyout 就没了挂靠；收表那一拍再补画。</summary>
    private void ApplyDownloadIcon()
    {
        if (_downloadFlyoutOpen)
        {
            return;
        }

        bool show = DownloadTracker.Jobs.Count > 0 && (DownloadTracker.HasRunning || !_downloadsSeen);
        Visibility next = show ? Visibility.Visible : Visibility.Collapsed;
        if (DownloadTrayButton.Visibility == next)
        {
            return;
        }

        DownloadTrayButton.Visibility = next;

        // 顶栏命中区整本账归我们记，一颗钮一块矩形（见 SetRegionsForCustomTitleBar 那段）：
        // 刚露出来的这块还不在这次的账里，不补一笔就是"看得见点不动，按下变拖窗"。
        NudgeDragRegions();
    }

    private void OnDownloadClearClick(object sender, RoutedEventArgs e) => DownloadTracker.ClearFinished();

    /// <summary>那一行的「取消」：掐它自己的令牌。半截文件由下载链删（只删它刚创建的那一枚，
    /// 撞名的别人的文件一律不碰），所以这里不管磁盘上的事。</summary>
    private void OnDownloadCancelClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DownloadJob job })
        {
            job.Cancel();
        }
    }

    private void OnMessagesCloseClick(object? sender, EventArgs e) => CloseMessagesPane();

    /// <summary>收起消息面板。SplitView 收起只是把面板 Collapsed 掉（不升 Unloaded），
    /// 里面的轮询不会因此停，得我们自己叫停——不然面板关着还在吃 UI 线程。
    /// 唯独不在这里收私信长连接：10-27 档位链实测，收它那一发会让 UI 线程被占 235–453ms（卡顿就是它），
    /// 而且连接一断，那面 2.5 秒兜底表不再休眠、每拍真拉网络，反而更费。断连留给换号/退出与 Dispose。</summary>
    private void CloseMessagesPane()
    {
        if (!MessagesSplit.IsPaneOpen)
        {
            return;
        }

        MessagesSplit.IsPaneOpen = false;
        MessagesLayer.Suspend();
    }

    /// <summary>设置页还没加载出来时先记下落点键，导航落定后再消费（见 OnContentFrameNavigatedForSettingsLocate）。</summary>
    private string? _pendingSettingsLocateKey;

    /// <summary>聊天「更多」里的「分享自动保存设置」：收起消息面板，落到 设置 → 消息 页的分享自动保存卡片。</summary>
    private void OnShareAutoSaveSettingsRequested(object? sender, EventArgs e)
    {
        CloseMessagesPane();
        OpenSettingsAt("share-autosave-incoming");
    }

    /// <summary>换到设置页并把二级页翻到 <paramref name="locateKey"/> 登记的那一项，落到那一格并闪一下。</summary>
    private void OpenSettingsAt(string locateKey)
    {
        if (ContentFrame.Content is SettingsPage current)
        {
            ShowSettingsLocateWhenLoaded(current, locateKey);
            return;
        }

        _pendingSettingsLocateKey = locateKey;
        if (ContentFrame.CurrentSourcePageType != typeof(SettingsPage)
            && !ContentFrame.Navigate(typeof(SettingsPage)))
        {
            _pendingSettingsLocateKey = null;
            return;
        }

        Nav.SelectedItem = FindNavItem("Settings");
        ContentFrame.BackStack.Clear();
        SyncTitleBarBack();
    }

    private void OnContentFrameNavigatedForSettingsLocate(object sender, NavigationEventArgs e)
    {
        if (_pendingSettingsLocateKey is { } key && e.Content is SettingsPage settings)
        {
            _pendingSettingsLocateKey = null;
            ShowSettingsLocateWhenLoaded(settings, key);
        }
    }

    /// <summary>
    /// 设置页刚导航出来时 Tabs/PageHost 还没在 Loaded 里摆好：等它 Loaded 再切页签；
    /// 缓存页已经 Loaded 的直接下一拍切。落点圈交给既有那套补拍表，量不到也不会歪。
    /// </summary>
    private void ShowSettingsLocateWhenLoaded(SettingsPage settings, string locateKey)
    {
        void Locate()
        {
            FrameworkElement? target = settings.LocateSetting(locateKey);
            string label = SettingsSearchIndex.Find(locateKey) is { } entry
                ? Strings.Get(entry.TitleKey)
                : locateKey;
            FlashLocateTarget(target, label);
        }

        if (settings.IsLoaded)
        {
            DispatcherQueue.TryEnqueue(Locate);
            return;
        }

        void OnLoaded(object sender, RoutedEventArgs e)
        {
            settings.Loaded -= OnLoaded;
            DispatcherQueue.TryEnqueue(Locate);
        }

        settings.Loaded += OnLoaded;
    }


    private IReadOnlyList<HotWord> _hotSearches = [];
    private List<string> _guessWords = [];
    private List<string> _history = [];
    private string? _historyUid;

    // 预输入（search/sug）：敲字停一下才发；回包认序号——用户又敲了字的过期包一律丢；
    // 同一个前缀这一程缓存着，来回删字不再重发。
    private readonly DispatcherQueueTimer _sugDebounce;
    private string _sugPending = string.Empty;
    private int _sugSeq;
    private readonly Dictionary<string, List<string>> _sugCache = new(StringComparer.Ordinal);
    private bool _suggestionLoading;
    // AutoSuggestBox 自身不拿焦点（焦点在内层 TextBox 上），它的 FocusState 一直是 Unfocused；
    // 面板开合与焦点来路都只能靠下面这几个路由事件记账
    private bool _searchBoxFocused;
    // 这一发焦点是指针给的（用户真点了框），还是系统递过来的（见 OnSearchBoxGotFocus）
    private bool _searchBoxByPointer;
    // 弹层记账：Flyout 被系统光点掉（点外面）时不会通知我们，只能跟着它的 Closed 走
    private bool _suggestionsShown;
    // 面板要与搜索框同长：卡片外面还包着 presenter 自己那一圈——FlyoutContentPadding 左右各 16
    // 加 FlyoutBorderThemeThickness 各 1（2.3.9 generic.xaml 实测），所以内容宽 = 框宽 − 34，两缘才压得住。
    // 126 那一档兜两种落点：框被挤到自己那列的 MinWidth=160，以及框还没排版出来（ActualWidth=0）——
    // Width 给负数会抛。
    private const double SuggestPanelChromeWidth = 34;
    private const double SuggestPanelMinWidth = 126;

    // ── 搜索口径跟着页面走（2026-11-02 拍板）：设置页只搜设置项、用户主页只搜本页已加载的卡，
    //    其余页维持原来的抖音全局搜索。限定范围那两面不发网络请求、不写搜索历史、也不进搜索页。
    private enum SearchScope
    {
        Douyin,
        Settings,
        Profile,

        /// <summary>关注 / 粉丝名单：搜索框只筛这份名单，不发网络、也不进搜索页。</summary>
        Relation,
    }

    // 落点圈的账：那一格排版晚到（切页签有滑动转场、滚进视口之后才量得出），所以量得到才亮、亮了还跟着补拍
    private FrameworkElement? _locatingTarget;
    private string _locatingLabel = string.Empty;
    private DispatcherQueueTimer? _locateRepositionTimer;
    private Storyboard? _locateFlashStory;
    private bool _locateFlashStarted;
    private bool _locateScrollRequested;
    private int _locateTicks;

    /// <summary>补拍要看够多少拍：70ms × 32 ≈ 2.2 秒，正好盖住那一下闪的 1.98 秒。</summary>
    private const int LocateWatchTicks = 32;

    /// <summary>XAML 里给主 Frame 挂好的那套官方页转场，构造时收下来，「切页动画」关掉就换空集合顶掉它。</summary>
    private TransitionCollection? _documentedTransitions;

    /// <summary>
    /// 面板只认「指针落进输入框」这一下。焦点本身不等于想搜索：按下返回键时那颗键要出树（退回根页面
    /// <c>CanGoBack</c> 就假了），导航也会把正拿着焦点的那棵子树拆掉——这两种情况下 XAML 按 tab 序把焦点
    /// 递给下一枚可聚焦件，报上来的落点就是顶栏这枚搜索框，于是"按返回键 → 搜索面板自己弹开"。
    /// 键盘 Tab 进来也不开：一敲字原生的补全下拉照出，那是 AutoSuggestBox 自己的活，不靠这条。
    /// </summary>
    private void OnSearchBoxGotFocus(object sender, RoutedEventArgs e)
    {
        _searchBoxFocused = true;
        if (!_searchBoxByPointer)
        {
            return;
        }

        // 焦点刚落到内层 TextBox 时开列表不可靠，等这一拍聚焦流程走完再摆
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_searchBoxFocused)
            {
                _ = EnsureSuggestionDataAsync();
            }
        });
    }

    // 焦点离开输入框不主动收面板：点外面本来就由 Flyout 的光点 dismiss 负责（和原先自带下拉一个行为），
    // 而点建议行/换一换那一下焦点正是往弹层里走的，这时候收等于把这一击吞掉。
    private void OnSearchBoxLostFocus(object sender, RoutedEventArgs e) => _searchBoxFocused = false;

    /// <summary>
    /// 面板要用的两份远端数据（热搜榜、猜你想搜）各取一次、进程内缓存；搜索历史读盘。
    /// 哪一份取不到就少摆哪一栏，不拦着面板出现。
    /// </summary>
    private async Task EnsureSuggestionDataAsync()
    {
        // 限定范围那两面（设置 / 用户主页）不发这一发：热搜与猜你想搜是全局搜索的料，摆进设置页没意义
        if (CurrentSearchScope() != SearchScope.Douyin)
        {
            ShowSearchSuggestions(TitleBarSearchBox.Text);
            return;
        }

        string uid = CurrentSearchUid();
        if (_historyUid != uid || _history.Count == 0)
        {
            _historyUid = uid;
            _history = SearchHistory.Load(uid);
        }

        if ((_hotSearches.Count > 0 || _guessWords.Count > 0) || _suggestionLoading)
        {
            ShowSearchSuggestions(TitleBarSearchBox.Text);
            return;
        }

        _suggestionLoading = true;
        try
        {
            // 签名与几十 KB 报文解析都是同步活，扔线程池；两发互不相干，一起等
            Task<IReadOnlyList<HotWord>> hot = Task.Run(() => Douyin.Feed.HotSearchAsync(CancellationToken.None));
            Task<IReadOnlyList<string>> guess = Task.Run(() => Douyin.Feed.GuessWordsAsync(CancellationToken.None));
            await Task.WhenAll(hot, guess);
            // WhenAll 只把第一个异常抛上来，所以两份各按任务状态取，成功的那份不跟着丢
            _hotSearches = hot.IsCompletedSuccessfully ? hot.Result : [];
            _guessWords = guess.IsCompletedSuccessfully ? [.. guess.Result] : [];
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 搜索建议取不到 " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            _suggestionLoading = false;
        }

        ShowSearchSuggestions(TitleBarSearchBox.Text);
    }

    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            // 关注 / 粉丝名单：边输边筛这一页（本地过滤已加载的行），不出候选面板——
            // 这一站的范围就是这份名单本身，没有再往下选一层的东西
            if (CurrentSearchScope() == SearchScope.Relation && ContentFrame.Content is UserRelationPage relation)
            {
                relation.SetSearch(sender.Text);
            }

            ShowSearchSuggestions(sender.Text);
        }
    }

    /// <summary>原生下拉里选中一条（回车或点击都会走到这）：把词填回输入框。</summary>
    private void OnSearchSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is SearchSuggestion suggestion)
        {
            sender.Text = suggestion.Word;
        }
    }

    private void OnSearchQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        string keyword = (args.QueryText ?? string.Empty).Trim();
        if (keyword.Length == 0 && args.ChosenSuggestion is SearchSuggestion chosen)
        {
            keyword = chosen.Word.Trim();
        }

        if (keyword.Length == 0)
        {
            return;
        }

        sender.Text = keyword;
        CloseSuggestions();

        // 本人账号页：回车进搜索页（作品/喜欢/收藏/观看历史四档，结果集中显示），不再跳本页某一格、
        // 也不在那张卡上闪描边——要看的是"搜到了哪些"，不是"它在这一页的哪个位置"。
        SearchScope scope = CurrentSearchScope();
        if (scope == SearchScope.Profile && ContentFrame.Content is UserProfilePage { CanSearchHistory: true })
        {
            OpenSearch(keyword);
            return;
        }

        // 设置页与他人主页：回车＝走当下这个顺序的第一条命中，跳过去、不写搜索历史、也不进搜索页。
        // 他人主页没有"按作者搜关键词"的端点，放大到全站搜索反而违背范围。
        if (scope != SearchScope.Douyin)
        {
            List<ScopedSearchHit> hits = ScopedHits(scope, keyword);
            if (hits.Count > 0)
            {
                ApplyScopedHit(hits[0]);
            }

            return;
        }

        OpenSearch(keyword);
    }

    /// <summary>自绘弹层开着时 Esc 收它。上下键与回车一律不拦——输词那面是原生下拉，那是它的活。</summary>
    private void OnSearchBoxPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_suggestionsShown && e.Key == VirtualKey.Escape)
        {
            CloseSuggestions();
            e.Handled = true;
        }
    }

    /// <summary>面板里任何一行被点中或被回车选中：填进搜索框、收面板、进搜索页（历史在 OpenSearch 里记）。</summary>
    private void Choose(string word)
    {
        word = word.Trim();
        if (word.Length == 0)
        {
            return;
        }

        _searchBoxFocused = false;
        TitleBarSearchBox.Text = word;
        CloseSuggestions();
        OpenSearch(word);
    }

    /// <summary>
    /// 别处（视频页标题里的 #话题）点了要搜：与"点中一条建议"走同一条路——
    /// 词填进顶栏搜索框（搜完回头看得到搜的是什么，官方点话题也是这样），收面板、记历史、进搜索页。
    /// 归外壳管：只有它拿得住那枚框与那本历史账。
    /// </summary>
    internal void SearchFromShell(string keyword) => Choose(keyword);

    /// <summary>复合面板的一行（历史词 / 猜你想搜 / 热点词）：Tag 就是那颗词。</summary>
    private void OnSuggestRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string word })
        {
            Choose(word);
        }
    }

    /// <summary>段标题右侧那两颗：清空（本机历史）与换一换（重发猜你想搜那一发）。走完再重摆一次，面板不收。</summary>
    private async void OnSuggestHeaderClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string command })
        {
            return;
        }

        if (command == "clear")
        {
            string uid = CurrentSearchUid();
            SearchHistory.Clear(uid);
            _history = [];
            _historyUid = uid;
        }
        else if (command == "shuffle")
        {
            try
            {
                IReadOnlyList<string> fresh = await Task.Run(() => Douyin.Feed.GuessWordsAsync(CancellationToken.None));
                _guessWords = [.. fresh];
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 猜你想搜换一换失败 " + ex.GetType().Name + " · " + ex.Message);
            }
        }

        ShowSearchSuggestions(TitleBarSearchBox.Text);
    }

    /// <summary>两面一起收：自绘弹层 Hide，原生下拉关列表。</summary>
    private void CloseSuggestions()
    {
        TitleBarSearchBox.IsSuggestionListOpen = false;
        if (_suggestionsShown)
        {
            SuggestFlyout.Hide();
        }
    }

    /// <summary>弹层收起（含系统光点掉）后清场：三份行数据连同容器一并放掉，别挂在内存里。</summary>
    private void ClearSuggestionRows()
    {
        _suggestionsShown = false;
        Composite.Visibility = Visibility.Collapsed;
        ScopedPanel.Visibility = Visibility.Collapsed;
        HistoryList.ItemsSource = null;
        GuessList.ItemsSource = null;
        HotList.ItemsSource = null;
        ScopedList.ItemsSource = null;
    }

    /// <summary>
    /// 摆哪一面看有没有输词：空输入是三段复合面板（搜索历史 / 猜你想搜 / 抖音热点），一开输就换成
    /// <c>AutoSuggestBox</c> 原生下拉喂单列建议，最上面那条永远是"搜索这句话"。官方也是这个分工——
    /// 复合面板只在空输入时出现。输词这面的词由本地池先出、服务端 <c>search/sug</c> 补全晚到再换表。
    /// </summary>
    private void ShowSearchSuggestions(string text)
    {
        // 面板还开着就允许刷新：点「换一换」「清空」时焦点已经不在输入框上了
        if (!_searchBoxFocused && !_suggestionsShown)
        {
            return;
        }

        string query = (text ?? string.Empty).Trim();

        // 设置页与用户主页各自端自己那一本候选，抖音那两面无条件维持原样
        SearchScope scope = CurrentSearchScope();
        if (scope != SearchScope.Douyin)
        {
            ShowScopedSuggestions(scope, query);
            return;
        }

        if (query.Length == 0)
        {
            ShowCompositePanel();
            return;
        }

        // 本地池先出，保证敲下第一个字就有东西看；真正的补全在下面那一发
        List<SearchSuggestion> items = BuildSuggestions(query, null);

        // 输词这面整个交回 AutoSuggestBox 原生下拉：只喂数据、开列表，焦点/上下键/回车都是它自己的事
        if (_suggestionsShown)
        {
            SuggestFlyout.Hide();
        }

        TitleBarSearchBox.ItemsSource = items;
        TitleBarSearchBox.IsSuggestionListOpen = items.Count > 0;

        RequestSug(query);
    }

    /// <summary>
    /// 眼下这一站该搜什么：设置页搜设置项、用户主页搜本页已经加载的卡，其余站维持抖音全局搜索。
    /// 本人页与他人主页共用同一个页类型，判站只看类型就够；只有占位文案要分「我的」与「该用户」。
    /// </summary>
    private SearchScope CurrentSearchScope()
    {
        if (ContentFrame.CurrentSourcePageType == typeof(SettingsPage))
        {
            return SearchScope.Settings;
        }

        if (ContentFrame.Content is UserRelationPage)
        {
            return SearchScope.Relation;
        }

        return ContentFrame.Content is UserProfilePage ? SearchScope.Profile : SearchScope.Douyin;
    }

    /// <summary>
    /// 按「切页动画」那一档给主 Frame 换转场集合：开＝XAML 里挂好的那套官方预设，关＝空集合（换页直接落定）。
    /// 换的是集合本身，不是每次 Navigate 传的转场——所以页面那头那 12 处 <c>Frame.Navigate</c> 一个字都不用改。
    /// Uno 档的 XAML 没挂这套（官方预设在那一档是 Uno0001 未实现），取回来是空集合，换回去照样是空：开关在这一档没有对象可管。
    /// </summary>
    private void ApplyPageTransitions()
    {
        ContentFrame.ContentTransitions = App.Settings.PageTransitions
            ? _documentedTransitions ?? []
            : [];
    }

    /// <summary>占位文案跟着口径换（口径只在换站与构造时变，面板不跟着重摆——词没变，候选也没变）。</summary>
    private void ApplySearchScope()
    {
        TitleBarSearchBox.PlaceholderText = CurrentSearchScope() switch
        {
            SearchScope.Settings => Strings.Get("Search_ScopeSettings_Placeholder"),
            SearchScope.Profile when ContentFrame.Content is UserProfilePage { IsSelfProfile: true } =>
                Strings.Get("Search_ScopeSelf_Placeholder"),
            SearchScope.Profile => Strings.Get("Search_ScopeUser_Placeholder"),
            SearchScope.Relation => Strings.Get("Search_ScopeRelation_Placeholder"),
            _ => Strings.Get("Search_Default_Placeholder"),
        };

        // 关注/粉丝名单是「边输边筛」，所以进页那一刻要把框里已有的词先应用一次，
        // 否则会出现「框里有词、列表还是全量」的错位（其它 scope 都是回车才动作，没这个问题）
        if (ContentFrame.Content is UserRelationPage relation)
        {
            relation.SetSearch(TitleBarSearchBox.Text);
        }
    }

    /// <summary>
    /// 限定范围那一面的候选：设置页端 <see cref="SettingsSearchIndex"/> 那张登记表，
    /// 用户主页端本页已经加载进来的四本账（作品/合集短剧/收藏音乐/收藏夹）。
    /// </summary>
    private List<ScopedSearchHit> ScopedHits(SearchScope scope, string query) => scope switch
    {
        SearchScope.Settings => SettingsSearchIndex.Search(query),
        SearchScope.Profile when ContentFrame.Content is UserProfilePage page => ProfileScopedHits(page, query),
        _ => [],
    };

    /// <summary>
    /// 用户主页这一面：**本人账号页不再给本地候选**——那边回车直接进搜索页，作品/喜欢/收藏/观看历史
    /// 四档把命中集中摆出来（"跳过去闪一下描边"那一拍已取消）；他人主页没有可搜的服务端范围，
    /// 仍是"本页已加载内容的命中"，点一条跳一条。
    /// </summary>
    private List<ScopedSearchHit> ProfileScopedHits(UserProfilePage page, string query) =>
        page.CanSearchHistory ? [] : page.SearchLoaded(query);

    /// <summary>候选池的大小，给段标题那句「××（共 N 条）」——这一面的边界就该在用的那一下看得见。</summary>
    private int ScopedPoolSize(SearchScope scope) => scope switch
    {
        SearchScope.Settings => SettingsSearchIndex.Count,
        SearchScope.Profile when ContentFrame.Content is UserProfilePage page => page.LoadedCount,
        _ => 0,
    };

    /// <summary>
    /// 限定范围那一面的面板：空词在设置页端整张登记表（那就是全部设置项），在用户主页没得端（不开面板）；
    /// 一条都没命中就收，不摆「没有结果」的空壳。输词那面的原生下拉在这里一律断源，两层不叠着出。
    /// </summary>
    private void ShowScopedSuggestions(SearchScope scope, string query)
    {
        TitleBarSearchBox.ItemsSource = null;
        TitleBarSearchBox.IsSuggestionListOpen = false;

        List<ScopedSearchHit> hits = ScopedHits(scope, query);
        if (hits.Count == 0)
        {
            ScopedPanel.Visibility = Visibility.Collapsed;
            ScopedList.ItemsSource = null;
            CloseSuggestions();
            return;
        }

        // 两个限定范围的面都只端"本页已经加载的东西"，所以段标题就是那一池的条数
        //（本人账号页这一面不再垫额外一行，条数就是候选行的数目）。
        ScopedHeader.Text = string.Format(
            Strings.Get("Search_SectionCount_Format"),
            scope == SearchScope.Settings
                ? Strings.Get("Search_SectionSettings")
                : Strings.Get("Search_SectionLoaded"),
            ScopedPoolSize(scope));
        ScopedList.ItemsSource = hits;

        // 复合面板那三段是抖音全局搜索的料，这一面不留着它们的显隐账：整段收掉再开
        Composite.Visibility = Visibility.Collapsed;
        ScopedPanel.Visibility = Visibility.Visible;
        OpenPanel();
    }

    /// <summary>限定范围那一面的一行被点中：Tag 挂的就是整条命中（模板根的 DataContext 不可赌，第 62 条）。</summary>
    private void OnScopedRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScopedSearchHit hit })
        {
            CloseSuggestions();
            ApplyScopedHit(hit);
        }
    }

    /// <summary>点一条命中：设置页切页签找回那颗控件、用户主页滚到那一格，两头都在落点上闪一下强调色描边。</summary>
    private void ApplyScopedHit(ScopedSearchHit hit)
    {
        SearchScope scope = CurrentSearchScope();
        FrameworkElement? target = scope switch
        {
            SearchScope.Settings when ContentFrame.Content is SettingsPage settings && hit.Target is string key =>
                settings.LocateSetting(key),
            SearchScope.Profile when ContentFrame.Content is UserProfilePage page => page.LocateLoadedHit(hit.Target),
            _ => null,
        };

        if (target is null)
        {
            // 「面板里有这一条、点了没反应」与「登记表根本没认这个键」是两种病，先在日志里分开
            MfLog.Write("app: 搜索落点取不到 · " + scope + " · " + hit.Title);
        }

        FlashLocateTarget(target, hit.Title);
    }

    /// <summary>
    /// 在落点那一格外闪一下：圈按它当下的矩形摆好，再演 XAML 里那条 <c>LocateFlashStory</c>
    /// （淡入 180ms → 停 1.1s → 淡出 700ms，动画本体不在代码里）。
    /// 摆位与开演都交给一把 70ms 的补拍表：切页签有滑动转场、滚进视口之后那一格才排版，
    /// 当场量的矩形会落在半路上（第 98 条那条账），所以量得到才亮、量不到就一直跟着。
    /// </summary>
    private void FlashLocateTarget(FrameworkElement? target, string label)
    {
        if (target is null)
        {
            HideLocateRing();
            return;
        }

        _locatingTarget = target;
        _locatingLabel = label;
        _locateFlashStarted = false;
        _locateScrollRequested = false;
        _locateTicks = 0;

        if (_locateRepositionTimer is null)
        {
            DispatcherQueueTimer timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(70);
            timer.IsRepeating = true;
            timer.Tick += (_, _) => OnLocateTick(timer);
            _locateRepositionTimer = timer;
        }

        _locateRepositionTimer.Stop();
        _locateRepositionTimer.Start();
        OnLocateTick(_locateRepositionTimer);
    }

    /// <summary>
    /// 补拍的一拍：量得到就把圈摆好，第一拍顺带开演；到点（2.2 秒）收表，动画本身已经把圈淡回全透明。
    /// 中间某拍量不到（那一格被换批甩出可视树）不当失败——下一拍还可能又回来，一直量不到才在超时时记一笔。
    /// </summary>
    private void OnLocateTick(DispatcherQueueTimer timer)
    {
        _locateTicks++;

        if (_locatingTarget is null || _locateTicks >= LocateWatchTicks)
        {
            timer.Stop();
            if (!_locateFlashStarted)
            {
                // 跳是跳到了、圈一直没亮：那一格在这 2.2 秒里始终量不出矩形（多半是没进可视树）
                MfLog.Write("app: 落点圈量不到 · " + _locatingLabel);
            }

            // 这一笔账到此为止：别把某一格界面元素攥在手里带到下一次跳转之后
            _locatingTarget = null;
            return;
        }

        if (!PlaceLocateRing(_locatingTarget))
        {
            return;
        }

        // 设置页那几组落在滚动区里（快捷键的「全局」组在整页最底下），量得到不代表看得见：
        // 先请它滚进视口，这一拍别开演——等下一拍按滚完的位置把圈摆好再闪（已是可见时这发是空操作）
        if (!_locateScrollRequested)
        {
            _locateScrollRequested = true;
            _locatingTarget.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            return;
        }

        LocateRing.Visibility = Visibility.Visible;
        if (_locateFlashStarted)
        {
            return;
        }

        _locateFlashStory ??= (Storyboard)RootLayout.Resources["LocateFlashStory"];
        _locateFlashStory.Stop();
        _locateFlashStory.Begin();
        _locateFlashStarted = true;
    }

    /// <summary>把圈摆成那一格当下的矩形（外扩 2px，让那条 2px 描边套在卡外缘）；量不到回 false。</summary>
    private bool PlaceLocateRing(FrameworkElement target)
    {
        if (target.ActualWidth <= 0 || target.ActualHeight <= 0)
        {
            return false;
        }

        try
        {
            Windows.Foundation.Point origin = target.TransformToVisual(LocateLayer).TransformPoint(new Windows.Foundation.Point(0, 0));
            Canvas.SetLeft(LocateRing, origin.X - 2);
            Canvas.SetTop(LocateRing, origin.Y - 2);
            LocateRing.Width = target.ActualWidth + 4;
            LocateRing.Height = target.ActualHeight + 4;
            return true;
        }
        catch (Exception)
        {
            // 那一格已经不在树上（列表换批、二级页重建）：TransformToVisual 会裸抛，别把一次跳转演成崩溃
            return false;
        }
    }

    /// <summary>收圈并停掉补拍：切回不亮那一下不靠动画，代码直接停表、藏圈。</summary>
    private void HideLocateRing()
    {
        _locateRepositionTimer?.Stop();
        _locatingTarget = null;
        _locateFlashStory?.Stop();
        _locateFlashStarted = false;
        LocateRing.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 输词那一面的建议表：第一条永远是"搜索这句话"，其后先服务端补全、再本地（历史 → 热点 → 猜你想搜）。
    /// 跟当前输入同词的丢掉、重复词只留先到的那条；命中的正好在热榜上，就顺手带上名次与热度。
    /// </summary>
    private List<SearchSuggestion> BuildSuggestions(string query, IReadOnlyList<string>? sug)
    {
        var items = new List<SearchSuggestion> { SearchSuggestion.ForQuery(query) };

        void Add(string word)
        {
            if (items.Count >= 10 || word.Length == 0 || string.Equals(word, query, StringComparison.Ordinal))
            {
                return;
            }

            foreach (SearchSuggestion seen in items)
            {
                if (string.Equals(seen.Word, word, StringComparison.Ordinal))
                {
                    return;
                }
            }

            int hot = IndexOfHot(word);
            items.Add(hot >= 0
                ? SearchSuggestion.ForHot(word, hot + 1, _hotSearches[hot].HotValue)
                : SearchSuggestion.ForPlain(word));
        }

        if (sug != null)
        {
            foreach (string word in sug)
            {
                Add(word);
            }
        }

        foreach (string word in _history)
        {
            if (word.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                Add(word);
            }
        }

        foreach (HotWord hot in _hotSearches)
        {
            if (hot.Word.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                Add(hot.Word);
            }
        }

        foreach (string word in _guessWords)
        {
            if (word.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                Add(word);
            }
        }

        return items;
    }

    private int IndexOfHot(string word)
    {
        for (int i = 0; i < _hotSearches.Count; i++)
        {
            if (string.Equals(_hotSearches[i].Word, word, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>给这一发补全排期：命中缓存就地换表，否则重计时 220ms（连打只发最后一发）。</summary>
    private void RequestSug(string query)
    {
        if (_sugCache.TryGetValue(query, out List<string>? cached))
        {
            MergeSug(query, cached);
            return;
        }

        _sugPending = query;
        _sugSeq++;
        _sugDebounce.Stop();
        _sugDebounce.Start();
    }

    private async void OnSugDebounceTick(object? sender, object e)
    {
        _sugDebounce.Stop();
        string query = _sugPending;
        int seq = _sugSeq;
        try
        {
            IReadOnlyList<string> words = await Task.Run(() => Douyin.Feed.SugAsync(query, CancellationToken.None));
            var list = new List<string>(words);
            if (_sugCache.Count > 120)
            {
                _sugCache.Clear();
            }

            _sugCache[query] = list;
            MergeSug(query, list, seq);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 预输入补全失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>
    /// 补全回包换表。三道闸：序号过期（用户又敲了字）、词已经改了（删字/清空）、列表被 Esc 收掉——
    /// 任一条踩中就丢包，晚到的包不许把面板重新撑开。
    /// </summary>
    private void MergeSug(string query, IReadOnlyList<string> words, int seq = -1)
    {
        if (seq >= 0 && seq != _sugSeq)
        {
            return;
        }

        if (!TitleBarSearchBox.IsSuggestionListOpen
            || (TitleBarSearchBox.Text ?? string.Empty).Trim() != query)
        {
            return;
        }

        TitleBarSearchBox.ItemsSource = BuildSuggestions(query, words);
    }

    /// <summary>空输入那一面：三段各自按"有没有货"显隐，三段都空就干脆不开面板。</summary>
    private void ShowCompositePanel()
    {
        // 原生那面断源，免得两层建议叠着出
        TitleBarSearchBox.ItemsSource = null;
        TitleBarSearchBox.IsSuggestionListOpen = false;
        ScopedPanel.Visibility = Visibility.Collapsed;
        ScopedList.ItemsSource = null;

        // 历史整罐倒进去（本机存 20 条）：四行是可视档，剩下的由这一段自己滚，面板那层不再跟着长高
        var history = new List<SearchSuggestion>();
        foreach (string word in _history)
        {
            history.Add(SearchSuggestion.ForPlain(word));
        }

        // 猜你想搜两列铺开，摆四行（官方那一栏就是 8 条）
        var guess = new List<SearchGuessPair>();
        for (int i = 0; i < _guessWords.Count && guess.Count < 4; i += 2)
        {
            string right = i + 1 < _guessWords.Count ? _guessWords[i + 1] : string.Empty;
            guess.Add(new SearchGuessPair(_guessWords[i], right));
        }

        var hot = new List<SearchSuggestion>();
        for (int i = 0; i < _hotSearches.Count && i < 10; i++)
        {
            hot.Add(SearchSuggestion.ForHot(_hotSearches[i].Word, i + 1, _hotSearches[i].HotValue));
        }

        HistoryHeader.Visibility = history.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        GuessHeader.Visibility = guess.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HotHeader.Visibility = hot.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryList.ItemsSource = history;
        GuessList.ItemsSource = guess;
        HotList.ItemsSource = hot;

        Composite.Visibility = history.Count > 0 || guess.Count > 0 || hot.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        OpenPanel();
    }

    /// <summary>自绘弹层该不该在：三段复合面板与限定范围那一面都没内容才收，任一面有货就开。</summary>
    private void OpenPanel()
    {
        if (Composite.Visibility != Visibility.Visible && ScopedPanel.Visibility != Visibility.Visible)
        {
            CloseSuggestions();
            return;
        }

        // 宽度在 ShowAt 之前给：这一枚内容元素从初始化就在树里（上面那句读的就是它的 Visibility），
        // 先量好再开，第一帧就是终宽，不会看见面板先 422 再撑开。
        SyncSuggestPanelWidth();

        if (_suggestionsShown)
        {
            return;
        }

        _suggestionsShown = true;
        SuggestFlyout.ShowAt(TitleBarSearchBox);
    }

    /// <summary>把自绘面板的宽给成搜索框的宽（卡片两缘对齐框两缘）：开面板前给一次，框被拉宽/挤窄时再给一次。</summary>
    private void SyncSuggestPanelWidth()
    {
        double want = TitleBarSearchBox.ActualWidth - SuggestPanelChromeWidth;
#if HAS_UNO
        // Skia 档没松 presenter 那档 MaxWidth=456（那头的量尺本轮没量），顶破了就横着滚出一条滚动条——
        // 这笔账记在 Platform\MainWindow.xaml 的注释里。这一档收在原物理上限 422 以内，行为与改前一致。
        want = Math.Min(want, 422);
#endif
        SuggestRoot.Width = Math.Max(want, SuggestPanelMinWidth);
    }

    private void OpenSearch(string keyword)
    {
        // 记一笔本机搜索历史。官方按 uid 分本，这里也跟着切号；当前号还没认出来就进"匿名"那本。
        string uid = CurrentSearchUid();
        SearchHistory.Append(uid, keyword);
        _historyUid = uid;
        _history = SearchHistory.Load(uid);

        if (ContentFrame.CurrentSourcePageType == typeof(SearchPage) && ContentFrame.Content is SearchPage page)
        {
            page.Search(keyword);
            return;
        }

        // 顶部搜索框的范围跟着发起页走：本人账号页（且已登录）带作品/喜欢/收藏/观看历史四档，
        // 并把主页已经翻到过的三本账一起递过去（那三档是本地过滤，页面要的就是这几张卡）；
        // 别的页面是抖音全局的综合/视频/用户。
        ProfileSearchSnapshot? profile =
            ContentFrame.Content is UserProfilePage { CanSearchHistory: true } self ? self.SearchSnapshot() : null;
        if (!ContentFrame.Navigate(typeof(SearchPage), new SearchRequest(keyword, profile)))
        {
            MfLog.Write("app: 搜索页导航失败 " + keyword);
        }
    }

    /// <summary>聊天里点分享卡：取这条视频的详情，在主窗口 ContentFrame 中导航到 SharedVideoPage。</summary>
    private async void OnShareOpenRequested(object? sender, ShareOpenEventArgs e)
    {
        if (e.VideoId.Length == 0)
        {
            return;
        }

        try
        {
            // 消息正文自带的那份元数据：本地旧账缺封面/作者时兜底拼 VideoEntry。
            SharedVideoRef? clicked = e.Context?.FirstOrDefault(
                r => string.Equals(r.VideoId, e.VideoId, StringComparison.Ordinal));
            VideoEntry video = await ShareVideoResolver.ResolveAsync(
                e.ConversationId, e.VideoId,
                clicked?.Title ?? string.Empty,
                clicked?.Cover ?? string.Empty,
                clicked?.Author ?? string.Empty,
                CancellationToken.None);
            CloseMessagesPane();
            if (!ContentFrame.Navigate(
                    typeof(SharedVideoPage),
                    new SharedVideoArgs(video, e.ReviewArgs, e.Context)
                    {
                        ConversationId = e.ConversationId,

                        // 消息分享卡进门默认展开评论；用户手动关过一次后，这个默认会被记忆覆盖。
                        OpenComments = true,
                    }))
            {
                await ShowShareErrorAsync("主窗口没能导航到视频页");
            }
        }
        catch (Exception ex)
        {
            await ShowShareErrorAsync(ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>
    /// 通知行点进作品：与聊天分享卡同一条详情链，进 SharedVideoPage。
    /// <paramref name="review"/> 非空时（@我的）＝来源评论置顶 + 强制展开评论区；空＝普通入口，评论默认收起。
    /// </summary>
    private async void OnNoticeVideoRequested(string videoId, SharedReviewArgs? review = null)
    {
        if (videoId.Length == 0)
        {
            return;
        }

        try
        {
            (WinDouYin.Contracts.VideoCard? card, bool takenDown) = await Task.Run(() => Douyin.Feed.VideoDetailProbeAsync(videoId, CancellationToken.None));
            if (takenDown)
            {
                var args = new SharedVideoArgs(VideoEntry.TakenDown(videoId), review)
                {
                    RevealComments = review is not null,
                };
                if (!ContentFrame.Navigate(typeof(SharedVideoPage), args))
                {
                    await ShowShareErrorAsync("主窗口没能导航到视频页");
                }

                return;
            }

            if (card is null)
            {
                await ShowShareErrorAsync("详情接口没取到这条视频（id=" + videoId + ")");
                return;
            }

            var videoArgs = new SharedVideoArgs(VideoEntry.From(card), review)
            {
                RevealComments = review is not null,
            };
            if (!ContentFrame.Navigate(typeof(SharedVideoPage), videoArgs))
            {
                await ShowShareErrorAsync("主窗口没能导航到视频页");
            }
        }
        catch (Exception ex)
        {
            await ShowShareErrorAsync(ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>通知里点人：进他的主页（点到自己时 Open 会落回本人页）。</summary>
    private void OnNoticeUserRequested(string secUid, string nickname) =>
        UserProfilePage.Open(ContentFrame, secUid, nickname);

    /// <summary>群成员点进主页：只负责主内容导航，不在这里联动消息面板的开关。</summary>
    private void OnGroupMemberOpenRequested(object? sender, MessagesPanel.GroupMemberOpenEventArgs e) =>
        UserProfilePage.Open(ContentFrame, e.SecUid, e.Nickname);

    private async Task ShowShareErrorAsync(string message)
    {
        try
        {
            var dialog = new ContentDialog
            {
                Title = "打不开这条视频",
                Content = message,
                CloseButtonText = "知道了",
                XamlRoot = RootLayout.XamlRoot,
                RequestedTheme = App.GetPopupTheme(),
            };
            await dialog.ShowAsync();
        }
        catch
        {
            // 已经有别的 ContentDialog 开着时不抢
        }
    }

    /// <summary>
    /// 登录面板 = 默认样式的 ContentDialog。开门前只做两件事之外的三个小动作：
    /// ① 默认的 ContentDialogMaxWidth 是 548，会把面板憋小——按窗口预算放开（只动尺寸，观感保持系统默认）；
    /// ② 每次打开重挂一张码（LoginPanel.Restart，上一张多半已过期）；
    /// ③ "添加账号"先把当前号落档——登录框那一下会把它自己的 guard 材料顶成全局那份。
    /// </summary>
    private async Task OpenLoginDialogAsync(bool addAccount)
    {
        if (_loginDialogOpen)
        {
            return;
        }

        _loginDialogOpen = true;
        try
        {
            if (addAccount)
            {
                await ((App)Application.Current).ViewModel.LoginVM.PrepareAddAccountAsync();
            }
        }
        catch (Exception ex)
        {
            App.Log("添加账号前落档失败：" + ex.Message);
        }

        LoginDialog.Resources["ContentDialogMaxWidth"] = Math.Max(600, RootLayout.ActualWidth - 160);
        if (LoginDialog.XamlRoot is null)
        {
            LoginDialog.XamlRoot = RootLayout.XamlRoot;
        }

        FitLoginOverlay();
        if (addAccount)
        {
            LoginOverlayPanel.BeginAddAccount();
        }

        LoginOverlayPanel.Restart();
        try
        {
#if HAS_UNO
            LoginDialog.Visibility = Visibility.Visible;
#endif
            // 对话框挂在独立顶层、不跟主窗根元素的运行期主题翻：显示前刷一次（Uno 的 ContentDialog 没有
            // Opening 事件，XAML 那条路走不通，只能像参照实现那样在 ShowAsync 之前显式写）
            LoginDialog.RequestedTheme = App.GetPopupTheme();
            await LoginDialog.ShowAsync();
        }
        catch (Exception ex)
        {
            App.Log("登录面板没弹出来：" + ex.Message);
        }
        finally
        {
            // 面板收场统一走这儿：停轮询、放掉这一趟、退出添加模式
            _loginDialogOpen = false;
            LoginOverlayPanel.Cancel();
            LoginOverlayPanel.EndAddAccount();
#if HAS_UNO
            LoginDialog.Visibility = Visibility.Collapsed;
#endif
        }
    }

    private void CloseLoginDialog()
    {
        if (_loginDialogOpen)
        {
            LoginDialog.Hide();
        }
    }

    /// <summary>登录卡片比例 726:483：按窗口留边给预算，小窗就再等比缩（FitTo 里封顶 1:1）。</summary>
    private void FitLoginOverlay()
    {
        LoginOverlayPanel.FitTo(
            Math.Max(360, RootLayout.ActualWidth - 240),
            Math.Max(260, RootLayout.ActualHeight - 200));
    }

    private void OnLoginEscInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_loginDialogOpen)
        {
            return;
        }

        args.Handled = true;
        CloseLoginDialog();
    }

    /// <summary>弹层挂在独立顶层、不跟着主窗根元素的运行期主题翻，开一次补一次（算法在 App.ApplyFlyoutTheme）。</summary>
    private void ThemeRefresh_Opened(object sender, object e) => App.ApplyFlyoutTheme(sender, e);

    /// <summary>
    /// 缩放骤发的帧率取证：事件数、合成帧数（CompositionTarget.Rendering）、我们处理器自占耗时，
    /// 一并记到 startup.log。fps 低而自占可忽略 → 重的不是我们的代码，得从渲染/框架侧找。
    /// </summary>
    private void NoteResizeBurst()
    {
        _resizeEvents++;
        if (!_resizeFramesHooked)
        {
            _resizeFramesHooked = true;
            _resizeClock.Restart();
            CompositionTarget.Rendering += OnResizeFrame;
        }

        _resizeReport.Stop();
        _resizeReport.Start();
    }

    private void OnResizeFrame(object? sender, object e) => _resizeFrames++;

    private void ReportResizeBurst()
    {
        if (_resizeFramesHooked)
        {
            CompositionTarget.Rendering -= OnResizeFrame;
            _resizeFramesHooked = false;
        }

        double ms = _resizeClock.Elapsed.TotalMilliseconds;
        _resizeClock.Reset();
        double fps = ms > 1 ? _resizeFrames * 1000.0 / ms : 0;
        double selfMs = _resizeHandlerTicks * 1000.0 / Stopwatch.Frequency;
        string page = ContentFrame.CurrentSourcePageType?.Name ?? "?";
        App.Log($"缩放骤发：页面 {page} · 事件 {_resizeEvents} · 帧 {_resizeFrames} · 时长 {ms:F0}ms · fps {fps:F0} · 处理器自占 {selfMs:F1}ms");

        // 手停稳了（本计时器就是"安静 400ms"）：冻结框解冻，整棵树在最终尺寸上真落位
        UnfreezeNav();
        _resizeEvents = 0;
        _resizeFrames = 0;
        _resizeHandlerTicks = 0;
    }

    /// <summary>
    /// 拖拽缩放期间的内容冻结框：把导航内容钉在第一拍量到的尺寸上，之后只更新缩放变换——
    /// NavigationView 里的整棵树（两页乒乓、视频面、信息区、控制条）不再逐帧重排重渲。
    /// 观感就是浏览器式的：窗口先跟手，内容拉伸着等，手停 400ms 后真落位。
    /// </summary>
    private void UpdateNavFreeze()
    {
        double availW = Math.Max(1, RootLayout.ActualWidth);
        double availH = Math.Max(1, RootLayout.ActualHeight - AppTitleBar.ActualHeight);

        if (!_navFrozen)
        {
            double w = NavFreeze.ActualWidth;
            double h = NavFreeze.ActualHeight;
            if (w < 1 || h < 1)
            {
                return;
            }

            _navFrozen = true;
            _freezeW = w;
            _freezeH = h;
            NavFreeze.HorizontalAlignment = HorizontalAlignment.Left;
            NavFreeze.VerticalAlignment = VerticalAlignment.Top;
            NavFreeze.Width = w;
            NavFreeze.Height = h;
            NavFreeze.RenderTransform = new ScaleTransform();
        }

        if (NavFreeze.RenderTransform is ScaleTransform scale)
        {
            scale.ScaleX = availW / _freezeW;
            scale.ScaleY = availH / _freezeH;
        }
    }

    /// <summary>缩放骤发结束（或从未开始）：冻结框解冻，整棵树在最终尺寸上真落一次位。</summary>
    private void UnfreezeNav()
    {
        if (!_navFrozen)
        {
            return;
        }

        _navFrozen = false;
        NavFreeze.Width = double.NaN;
        NavFreeze.Height = double.NaN;
        NavFreeze.HorizontalAlignment = HorizontalAlignment.Stretch;
        NavFreeze.VerticalAlignment = VerticalAlignment.Stretch;
        NavFreeze.RenderTransform = null;
    }

    /// <summary>进出沉浸的时长：一眼看得出是"滑过去"，又不拖沓。</summary>
    private const double ImmersiveMilliseconds = 220;

    /// <summary>顶栏高度，与 XAML 里 AppTitleBar.Height 一致：折叠动画要从它算起。</summary>
    private const double TitleBarHeight = 48;

    /// <summary>侧边栏宽度，与 XAML 里 Nav.OpenPaneLength 一致。</summary>
    private const double PaneWidth = 72;

    /// <summary>
    /// 沉浸（程序内全屏）：顶栏收掉、侧边栏滑出屏，左上角亮一颗关闭按钮。两边都不硬切。
    /// 退沉浸时顺手把"真全屏"也退了：全屏是"窗口满屏 + 收栏"合起来才算视频全屏，
    /// 光把栏放回来、窗口还满着，看着就是没退出（Esc 与左上角关闭按钮都走这条）。
    /// </summary>
    private void ApplyImmersive(bool on)
    {
        if (on)
        {
            EnterImmersive();
        }
        else
        {
            Chrome.LeaveFullscreen(AppWindow);
            ExitImmersive();
        }
    }

    /// <summary>
    /// 进沉浸：顶栏高度 48→0（内容跟着长高）、侧边栏滑出屏外。
    /// 滑法是给 NavFreeze（内容那一层）加宽 72 再整体左移 72：门滑出屏、内容原地长大到满宽。
    /// 动画跑完才真 IsPaneVisible=false，所以收尾这一下不跳。
    /// </summary>
    private void EnterImmersive()
    {
        // 顶栏要收平（高 48→0），搜索建议先撤：留着就成了悬在片上的孤儿弹层
        CloseSuggestions();
        ImmersiveCloseButton.Visibility = Visibility.Visible;

        double width = NavFreeze.ActualWidth;
        bool slide = width > 1;
        if (slide)
        {
            NavFreeze.HorizontalAlignment = HorizontalAlignment.Left;
            NavFreeze.Width = width;
            NavFreeze.RenderTransform = new TranslateTransform();
        }

        var board = new Storyboard();
        AnimateDependent(board, AppTitleBar, "Height", TitleBarHeight, 0, ImmersiveMilliseconds);
        AnimateDependent(board, AppTitleBar, "Opacity", 1, 0, ImmersiveMilliseconds * 0.6);
        if (slide)
        {
            AnimateDependent(board, NavFreeze, "Width", width, width + PaneWidth, ImmersiveMilliseconds);
            AnimateDependent(board, (TranslateTransform)NavFreeze.RenderTransform, "X", 0, -PaneWidth, ImmersiveMilliseconds);
        }

        board.Completed += (_, _) =>
        {
            // 先 Stop 把动画时钟摘掉：HoldEnd 会一直压着 Height/Opacity，后面的显式赋值落不下去
            board.Stop();
            AppTitleBar.Visibility = Visibility.Collapsed;
            AppTitleBar.Opacity = 1;
            AppTitleBar.Height = TitleBarHeight;
            Nav.IsPaneVisible = false;
            ResetNavSlide();
            NudgeDragRegions();
        };
        board.Begin();
    }

    /// <summary>
    /// 退沉浸：同一条曲线倒着放。先把冻结框摆成"门在屏外"的样子（宽 +72、左移 72）再把门放回来——
    /// 门回来这一下不会让画面宽度变，然后才动画滑回原位。
    /// </summary>
    private void ExitImmersive()
    {
        ImmersiveCloseButton.Visibility = Visibility.Collapsed;

        AppTitleBar.Visibility = Visibility.Visible;
        AppTitleBar.Height = 0;
        AppTitleBar.Opacity = 0;

        double width = NavFreeze.ActualWidth;
        bool slide = width > 1;
        if (slide)
        {
            NavFreeze.HorizontalAlignment = HorizontalAlignment.Left;
            NavFreeze.Width = width + PaneWidth;
            NavFreeze.RenderTransform = new TranslateTransform { X = -PaneWidth };
            Nav.IsPaneVisible = true;
        }

        var board = new Storyboard();
        AnimateDependent(board, AppTitleBar, "Height", 0, TitleBarHeight, ImmersiveMilliseconds);
        AnimateDependent(board, AppTitleBar, "Opacity", 0, 1, ImmersiveMilliseconds * 0.6);
        if (slide)
        {
            AnimateDependent(board, NavFreeze, "Width", width + PaneWidth, width, ImmersiveMilliseconds);
            AnimateDependent(board, (TranslateTransform)NavFreeze.RenderTransform, "X", -PaneWidth, 0, ImmersiveMilliseconds);
        }

        board.Completed += (_, _) =>
        {
            board.Stop();
            AppTitleBar.Height = TitleBarHeight;
            AppTitleBar.Opacity = 1;
            ResetNavSlide();
            NudgeDragRegions();
        };
        board.Begin();
    }

    /// <summary>冻结框归位（与 UnfreezeNav 同一套）：宽高清空、变换摘掉，回到常规布局。</summary>
    private void ResetNavSlide()
    {
        NavFreeze.Width = double.NaN;
        NavFreeze.HorizontalAlignment = HorizontalAlignment.Stretch;
        NavFreeze.RenderTransform = null;
    }

    /// <summary>挂一段补间：Width/Height 这类布局属性必须开 EnableDependentAnimation，否则动画不动。</summary>
    private static void AnimateDependent(Storyboard board, DependencyObject target, string property, double from, double to, double milliseconds)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(milliseconds),
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        board.Children.Add(animation);
    }

    private void OnImmersiveCloseClick(object sender, RoutedEventArgs e) => Chrome.SetImmersive(false);

    /// <summary>沉浸态下 Esc 等同那颗关闭按钮；不在沉浸态就不管（加速器挂在这颗按钮上，收起时它也够不着）。</summary>
    private void OnImmersiveEscInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!Chrome.Immersive)
        {
            return;
        }

        args.Handled = true;
        Chrome.SetImmersive(false);
    }

    /// <summary>
    /// 顶栏命中区这本账**整个归我们记**：把顶栏上可点的那几块挖成 Passthrough，其余留给系统当拖动区。
    ///
    /// 为什么不交回系统 <c>TitleBar</c> 控件自管（XAML 里 <c>AutoRefreshDragRegions=False</c>）：
    /// 开着自管时它要在布局那一拍遍历自己那棵树去算矩形，而这条遍历在本工程这棵顶栏树上读空指针——
    /// <c>0xC0000005 读取位置 0x0</c>，栈顶与循环体整屏是同一组框架地址（<c>Microsoft.ui.xaml.dll</c> 偏移 …bbe614d 起）。
    /// 三轮 F5 排掉了"我们主动调 <c>RecomputeDragRegions()</c>"（删掉调用照崩）、
    /// 排掉了"调的时机"（延后一整拍 dispatcher 照崩，第八十六轮的时序假说作废）、
    /// 也排掉了模板里那颗延迟装载的 <c>PART_BackButton</c>（<see cref="TitleBarBackButtonEnabled"/> 设 false 让它永不进树，照崩）。
    /// 剩下能确定的是：**只要它去走那棵树就炸**，所以这条路整个不走。
    ///
    /// 代价：顶栏每加一个可点控件，下面就得补一块矩形——漏挖的表现是"看得见点不动，按下变拖窗"。
    /// 唯独顶栏那格程序名（一枚透明按钮，专职给焦点当落点垫）<b>不要</b>补：它不该接指针，留在这本账外头
    /// 才能继续当系统拖动区；挖了洞就等于把"按住标题拖窗口"这一手换掉了。
    ///
    /// 另记一笔已核过的账（头像让位）：控件模板第 11 列 RightPaddingColumn 运行时已按 AppWindow 的 inset
    /// 折算成 DIP 占好位，RightHeader 贴的那个"最右"本来就是按钮区左沿，所以 XAML 里那道 margin 一律不要。
    /// </summary>
    private void SetRegionsForCustomTitleBar()
    {
        // 构造期"起始站已导航"那一下也会走到这里，可那时窗口还没实化：XamlRoot 是 null、
        // RasterizationScale 也还是 0（实测直接 NullReferenceException）。等 AppTitleBar.Loaded
        // 与缩放合拍器再算就对了，这里整次跳过。
        double scale = RootLayout.XamlRoot?.RasterizationScale ?? 0;
        if (scale <= 0)
        {
            return;
        }

        var rects = new List<RectInt32>();
        if (AppTitleBar.Visibility == Visibility.Visible)
        {
            // 顶栏在场：中间那颗搜索框、右边那颗账号格要能点；返回键进场了也得挖（它在模板里，只能按名找）。
            // 下载格平时收着，AddPassthrough 量到 0×0 自己跳过；露出来那一拍由 SizeChanged 再补一发。
            AddPassthrough(rects, TitleBarSearchBox, scale);
            AddPassthrough(rects, DownloadTrayButton, scale);
            AddPassthrough(rects, AccountBadgeHost, scale);
            AddPassthrough(rects, TitleBarBackendChip, scale);
            if (AppTitleBar.IsBackButtonVisible)
            {
                AddPassthrough(rects, FindTemplatePart("PART_BackButton"), scale);
            }
        }
        else
        {
            // 沉浸态顶栏整个收掉了，只剩左上角那颗关闭按钮还悬在系统拖动区里。不挖就是"看得见点不动"。
            AddPassthrough(rects, ImmersiveCloseButton, scale);
        }

        InputNonClientPointerSource.GetForWindowId(AppWindow.Id).SetRegionRects(
            NonClientRegionKind.Passthrough, rects.ToArray());
    }

    /// <summary>量一块矩形记进账本；还没排版出来（没进树、宽或高为 0）的跳过——硬量会得一个 0x0 的洞。</summary>
    private static void AddPassthrough(List<RectInt32> rects, FrameworkElement? element, double scale)
    {
        if (element is { IsLoaded: true } el && el.ActualWidth > 0 && el.ActualHeight > 0)
        {
            rects.Add(RectOf(el, scale));
        }
    }

    /// <summary>
    /// 按名找顶栏模板里的零件。<c>PART_BackButton</c> 这类是 <c>x:DeferLoadStrategy="Lazy"</c> 的模板件，
    /// 外面没有可引用的字段，只能等它进树之后从视觉树里找；没进场就交 null（那时它本来也不该点）。
    /// </summary>
    private FrameworkElement? FindTemplatePart(string name) => FindDescendant(AppTitleBar, name);

    private static FrameworkElement? FindDescendant(DependencyObject root, string name)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement { Name: not null } fe && string.Equals(fe.Name, name, StringComparison.Ordinal))
            {
                return fe;
            }

            FrameworkElement? hit = FindDescendant(child, name);
            if (hit is not null)
            {
                return hit;
            }
        }

        return null;
    }

    /// <summary>这一发已经排下去了就别再排。</summary>
    private bool _dragRegionNudgePending;

    /// <summary>
    /// 过一拍 dispatcher 再记命中区的账，并且去重。
    /// 为什么要延后：沉浸态那一支要读 <c>XamlRoot.RasterizationScale</c> 与关闭按钮的
    /// <c>TransformToVisual</c>，这些在排版没落定时是 0/null（构造期实测直接 NullReferenceException）。
    /// **注意它不是拿来治崩溃的**：崩溃那条是 <c>RecomputeDragRegions()</c> 本身，
    /// 延后一整拍照崩，已经按"不再调用它"收（见 <see cref="SetRegionsForCustomTitleBar"/> 上方那段账）。
    /// </summary>
    private void NudgeDragRegions()
    {
        if (_dragRegionNudgePending)
        {
            return;
        }

        _dragRegionNudgePending = true;
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            _dragRegionNudgePending = false;
            SetRegionsForCustomTitleBar();
        }))
        {
            _dragRegionNudgePending = false;
        }
    }

    private static RectInt32 RectOf(FrameworkElement element, double scale)
    {
        Windows.Foundation.Rect bounds = element.TransformToVisual(null).TransformBounds(
            new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));

#if HAS_UNO
        // 同一表达式，Uno 的 RectInt32 只有对象初始化器那一档（实测：无四参数构造子）
        return new RectInt32
        {
            X = (int)Math.Round(bounds.X * scale),
            Y = (int)Math.Round(bounds.Y * scale),
            Width = (int)Math.Round(bounds.Width * scale),
            Height = (int)Math.Round(bounds.Height * scale),
        };
#else
        return new RectInt32(
            (int)Math.Round(bounds.X * scale),
            (int)Math.Round(bounds.Y * scale),
            (int)Math.Round(bounds.Width * scale),
            (int)Math.Round(bounds.Height * scale));
#endif
    }
}

public sealed partial class NavItem : INotifyPropertyChanged
{
    private ImageSource? _avatar;
    private string? _titleOverride;
    private string? _glyphOverride;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string TextKey { get; set; } = "";
    public string Text => _titleOverride ?? Strings.Get(TextKey);
    public string Glyph => _glyphOverride ?? (Tag == "Settings" ? "\uE713" : AppPages.Find(Tag)?.Glyph ?? string.Empty);
    public string Tag { get; set; } = "";

    /// <summary>插件导航布局对标准页的覆盖（标题/图标）：null 表示回落到默认；改完抬属性通知让模板刷新。</summary>
    public void ApplyOverrides(string? titleOverride, string? glyphOverride)
    {
        bool textChanged = _titleOverride != titleOverride;
        bool glyphChanged = _glyphOverride != glyphOverride;
        _titleOverride = titleOverride;
        _glyphOverride = glyphOverride;
        if (textChanged)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Text)));
        }

        if (glyphChanged)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Glyph)));
        }
    }

    /// <summary>有头像时模板换成圆头像（页脚「账号」），没有就继续画 <see cref="Glyph"/>。</summary>
    public ImageSource? Avatar
    {
        get => _avatar;
        set
        {
            if (ReferenceEquals(_avatar, value))
            {
                return;
            }

            _avatar = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Avatar)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AvatarVisibility)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(GlyphVisibility)));
        }
    }

    public Visibility AvatarVisibility => _avatar is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility GlyphVisibility => _avatar is null ? Visibility.Visible : Visibility.Collapsed;
}
