# WinDouYin —— 主程序（WinUI 3 档）

Windows 桌面端界面与播放：`net10.0-windows10.0.19041.0`、Windows App SDK 2.5.1（WinUI 元数据 2.3.9）、未打包（`WindowsPackageType=None`）、Native AOT 发布。取数全部经 `Douyin.Feed`（Contracts 定位器 → WinDouYin.Douyin 门面），界面编译期碰不到报文类型。

**本目录的 App/、Shell/、Media/、Settings/、Common/、Diagnostics/、Views/、Controls/、ViewModels/、Models/、Service/、Converters/ 与顶层入口 .cs/.xaml 同时被 `WinDouYin.Uno` 头 glob 进去**（Linux/macOS 档），所以这里的代码是"共享代码"，平台差异走 `#if HAS_UNO` 或 Uno 头的 `Platform/` 替身，见 [WinDouYin.Uno/README.md](../WinDouYin.Uno/README.md)。

构建/发布的完整口径（AOT 档案、两道闸门、CLI 坑）在 [HANDOVER.md §2/§11](../HANDOVER.md)。日常：VS 打开根 `WinDouYin.slnx`，Debug|x64 F5；命令行必须带 `-p:Platform=x64`。**改过 XAML 一律 Rebuild**——增量 Build 会沿用旧 `.g.cs`，报的 CS1061/CS0103 指向生成文件里早已不存在的名字。

## 目录导航

| 位置 | 内容 |
| --- | --- |
| `App.xaml(.cs)` | 启动挂载（`DouyinBoot.Attach` + 会话还原）。**App.xaml 是两档共用的**，加资源只能用标准 XAML |
| `App/` | 应用装配：`AppAccent`/`AppAccentBrushes`（强调色与官方画刷键表）、`AppThemes`（主题三档唯一事实源）、`AppPages`（导航注册表 Tag→TitleKey→PageType）、`AppUserModel`、`BrowserEnvironment`、`Strings`（resw 访问器） |
| `Shell/` | 窗口外壳：`MainWindow`（自绘顶栏 + 72px 窄栏 `NavigationView` + `ContentFrame`；登录 ContentDialog、消息面板 SplitView 宿主）、`ChatWindow`、`MiniPlayerWindow`（渲染面铺黑是刻意的例外）、`Chrome`（沉浸状态位） |
| `Media/` | 播放装载与缓存：`HttpRangeStream` / `MediaSources`（Range 分段流 → `MediaSource.CreateFromStream(…, "video/mp4")`）、`MediaCache`/`ImageDiskCache`/`VideoDiskCache`、`SystemMediaSession`（SMTC）、`NetTrace`（取流现场账） |
| `Settings/` | 设置选项表（`CloseActions`/`GamepadActions`/`MemoryTiers`/`MessageOptions`/`PageCacheSizes`/`PlaylistEdgeModes`/`QualityFallbacks`/`QualityTiers`/`ShortcutActions`/`StageBackdrops`/`VideoSuperResolutions`）、`ProfilePrefetch` 运行期开关、`SettingsSearchIndex` 检索表、`McpAccess` 接入页行模型 |
| `Common/` | 通用格式化：`CountText`（万/亿计数）、`RelativeTime`（抖音式相对时间） |
| `Diagnostics/` | 开发探针：`WebProbeWindow`（CDP 抓包窗，不挂产品窗口） |
| `Views/` | 一站一页：ForYou/Featured(+Feed)/Following/Friends/Live(+Feed/Room)/Series(+Feed)/Search/MusicDetail/UserProfile/UserRelation/Ai(+TurnView)/SharedVideo/VideoPage/Help/Settings 一族 |
| `Controls/` | `MfStageControl`（播放舞台，按功能拆为 partial）、`StagePlayer`（播放门面）、`LoginPanel`/`LoginWebView`、`MessagesPanel`、悬停浮卡族（`HoverGrowKit`/`FeaturedPreviewControl`/`LivePreviewControl`/`PlaylistGrowCard`…）、`ChatInputBox`、表情族（`EmojiCatalog`/`EmojiImage`/`EmojiText`/`AnimatedSticker`） |
| `ViewModels/` | 每站一份账；`SettingsViewModel` 是 App 构造时创建的**共享单例**；`PagePrefetch` 预取；`ForYouViewModel`（含 `VideoItem`） |
| `Service/` | `ConfigService`（settings.json 唯一读写入口）、`AccountBadge` 配套、`Downloads`、`GlobalHotkeys`、`TrayIcon`（通知区图标）、`DesktopNotificationService`（Windows 通知中心 Toast）、`NotificationState`（通知用的无锁状态闸）、`StartupRegistration`（HKCU Run 项）、`SystemShare`、`SearchHistory`、MCP 接入账本（`McpAccessStore`/`McpAdminClient`）等 |
| `Models/` | `AppSettings`（POCO+Version）等 |
| `Converters/` | x:Bind 转换器，**类必须 `sealed partial`**（AOT 下 XAML 激活要用） |
| `Strings/zh-CN/Resources.resw` + `App/Strings.cs` | 全部文案资源键化；非打包按系统显示语言解析，`DefaultLanguage=zh-CN` 兜底 |
| `Bridge/` | 开发期抓包/签名探针桥（WebView2），**不挂在产品窗口上**；Uno 头已把它整片排除 |
| `Properties/PublishProfiles/` | 四个发布档案（见根 README）；`TrimmerRoots.xml` 只留了反射绑定的两个特例类型 |

## 新建文件放哪（目录结构要求）

- `App.xaml` / `App.xaml.cs` 永远留工程根：`WinDouYin.Uno.csproj` 的 `ApplicationDefinition` 硬编码指向它。
- 新增 `.cs/.xaml` 不得直接放 `WinDouYin/` 根目录；根目录只允许 `App.xaml(.cs)`、`WinDouYin.csproj`、`README.md`、`app.manifest`、`Package.appxmanifest`。
- 按职责归位：应用装配/主题/导航/字符串/浏览器环境 → `App/`；窗口 → `Shell/`；播放、缓存、SMTC、取流现场账 → `Media/`；设置选项表、设置检索、MCP 接入行模型 → `Settings/`；通用格式化 → `Common/`；开发探针 → `Diagnostics/`；页面、控件、VM、服务分别进已有的 `Views/`、`Controls/`、`ViewModels/`、`Service/`。
- 共享代码命名空间保持 `WinDouYin`（或已有子命名空间）；`x:Class`、`x:DataType="root:…"`、`xmlns:local="using:WinDouYin"` 都按命名空间匹配，不按文件夹匹配。
- 移动 `WinDouYin.Uno.csproj` 的 `_WinOnly` 条目（当前含 `Shell\MainWindow.xaml`、`Shell\ChatWindow.xaml(.cs)`、`Diagnostics\WebProbeWindow.cs`）必须同步改排除表，否则 Uno 档会重复编译同名类型。
- `WinDouYin.Contracts` / `WinDouYin.Core` / `WinDouYin.Douyin` 根目录文件不要随手搬：探针工程的 csproj 逐文件引用了它们，要搬先统一改引用并逐个构建。

完整的提交、发布与目录规则见 [docs/REPO-WORKFLOW.md](../docs/REPO-WORKFLOW.md)。

内存治理分两层：`WinDouYin.Core/Memory/` 是纯托管核心（见该工程 README），本目录的 `Service/MemoryHost.cs` 负责配预算、登记回收者、10 秒采样 `mem:` 日志、UI 迟到计时与 `ContentFrame.CacheSize`；`Settings/MemoryTiers.cs` 是设置页三档的唯一事实源；`Service/ProcessMemoryMap.cs` 是 Windows 档专用（`VirtualQueryEx`，`#if !HAS_UNO`）的地址空间分类诊断，每 60 秒写一行 `vq:`。`Controls/PostImageStore.cs` 管图文帖编码字节 LRU。`MediaCache`/`BlurCover`/`AnimatedSticker`/`EmojiImage`/`ImagePostDecoder`/`MfStageControl`/`MfSoftPlayback` 都向核心记账并注册可回收者；设置二级页「程序」有内存占用、候场预加载、当前内存三张卡。开关：`WDY_MEM_TIER`、`WDY_MEM_LOG`、`WDY_MEM_STANDBY`、`WDY_MEM_STAGE_EST`、`WDY_MEM_TRIM`、`WDY_MEM_VQ`、`WDY_MEM_DETACH`。完整口径见 [HANDOVER.md §71–§78](../HANDOVER.md)。

## 导航与页面骨架

- 左栏是商店式窄条（`OpenPaneLength=72` + 三枚主题资源负 margin 补偿，竖排 MenuItemTemplate；容器保持默认模板，自定义 item 模板会杀死 hover/选中视觉）。内置设置项不吃 MenuItemTemplate，在 `Nav.Loaded` 里单独换模板。
- 一级导航页统一 `NavigationCacheMode="Required"`（要保住播放与滚动位置）；三个重叶子页 `MusicDetailPage`/`SearchPage`/`SharedVideoPage` 是 `Enabled`，受 `ContentFrame.CacheSize` 约束（按内存档 0/2/4）；**`VideoPage` 不缓存**（页面就是视频的生命周期单位，切走不缓存）。新增页面照此声明。
- 换根页面要 `Frame.BackStack.Clear()`；返回键归顶栏 `TitleBar` 那颗（只跟 `ContentFrame.CanGoBack`）。**设置外壳里还有一枚嵌套 Frame `PageHost`**：三级设置页（如 MCP 接入详情）要页内自带返回键，顶栏那颗够不着它。
- 设置页骨架按 skill `winui3-settings-mvvm`：75px 标题行 + ScrollViewer（**禁设 HorizontalScrollBarVisibility**，XamlCompiler 会静默 exit 1）+ SettingsCard 卡片；改动即存，无保存按钮。

## 播放栈

- Windows x64 默认通过 `NativeStageBackend` 和 `NativePlayerPresenter` 使用 C++ 播放核。MF 调试回退使用 `WDY_PLAYBACK_BACKEND=mf`。`MfStageControl.xaml.cs` 保留主生命周期和页签逻辑，播放、预热、评论、回复、弹幕、表情、图文、进度、交互分别在同名前缀的 partial 文件。
- 视频磁盘缓存开关同时控制托管缓存和原生范围缓存。预取使用单通道，按上下文去重，换代会取消网络读取。评论首页按账号和视频标识隔离，磁盘有效期 15 分钟。
- 省内存、均衡、宽松三档的页面缓存上限为 0、1、3，单舞台评论上限为 1、3、6 套。原生播放进程压力预算独立计算。推荐流保留最近 400 条完整数据，旧条目按需解包清晰度和预览数据。
- **推荐/关注/朋友/分享 = 标准 `VideoPage` 双页乒乓**：场上一页在播、幕外一页 `Standby` 候场预载（原生轻量解码到首帧），换台是手写 TranslateTransform 对滑 250ms（平台 `SlideNavigationTransitionInfo` 没有 FromTop，所以不走 Frame 导航）。**新舞台页的宿主输入层必须整段复用 ForYouPage**（页面级滚轮攒满 120 delta 换一条 + `WheelRolled` 兜底 + 拖拽三件套），只复用 VideoPage 不够。
- MF 回退路径取流只认 `play_addr.url_list` 第三条；`MediaSource.CreateFromUri` 对抖音是死路（地址无扩展名、MF 嗅探必败），必须显式 `"video/mp4"`。整段下载（保存视频）反而可以不带 Range 直拉。
- **「原画」档**（`VideoQuality.OriginalKey`）：原始上传文件，取数层用 `video.play_addr.uri` 拼 `iesdouyin` 的 `play?ratio=default`，插在档位表最前；比转码档大 1.4×～49×。设置滑杆第 6 格 / 清晰度菜单第一行都能选，默认档仍是 2160P。原画失败只影响本条（记 `_originalBlockedFor`、Toast、回退最高数字档，不改盘上 `QualityKey`），且**不走**"Range 失败整段落地"那条回退（原片几 GB）。播原画时探 `Range 0-0` 总长，显示在按钮脸/详情页/下载对话框。Uno 档选档链仍是 TODO，原画在 Skia 档不生效。
- `MediaPlayerElement` 的源必须设**元素自己的 `Source`**（只设底层 player 的源会"悬停才出画"）；无源时收进 Collapsed（外部交换链内容可能画黑面）；letterbox 黑边是渲染面画的，要透出背景得把元素缩到画面真实尺寸。
- `MediaPlayer` 事件从**媒体线程**抛：回调里先取值再 `DispatcherQueue.TryEnqueue` 回 UI 写控件；换源先 `Source=null` 脱开再 Dispose 旧源；托管流过 WinRT 边界只许认输（返回 0 当 EOF）不许抛，否则变 0xC000027B 存根异常。
- 图文帖/实况图在舞台的图文层：翻图只认按钮/分段进度条/自动，滚轮只换台；实况播完即切、静态 3 秒。

## 登录与账号

`LoginPanel`（ContentDialog）默认演产品化登录：`MintJar` 用一块**隐藏的** WebView2 打开个人主页铸出匿名引导罐（ttwid/`__ac_signature`/UIFID…），协议层按 `tools/PassportProbe` 移植的 passport 链做纯 C# 出码/轮询/二次验证；会话落地后灌回原生罐。只有人机验证或协议失败时才出现「使用 WebView2 登录」，挂 `LoginWebView`（官方登录框，注入脚本裁出登录卡）兜底。硬规则：

- 铸罐 profile 专属（`mintjar-profile`），罐只用于登录握手：20 分钟内复用，失败/ec=7 重铸并清旧 cookie；**绝不能当长期凭据**。铸完立刻摘控件并 `WebView2.Close()`（峰值 ~800MB / 7 进程不常驻）。
- 兜底登录框 profile 必须专属（`webview2-login`），每次开框先整罐清（`DeleteAllCookies`，逐个 DeleteCookie 遇非法 cookie 会抛）——**profile 共用会静默把别人的号登进来**。
- 验证/短信这类二次页面别替它点（fallback 里 handoff 永久放手）；产品化链里人机验证不猜答案、不重复发短信，只转兜底。
- 多账号正档在 Douyin 侧 `AccountStore`（accounts.json）；标题栏右上角 `AccountBadge` + Flyout 分两页：主页只摆消息/通知/登录/退出，头部右上角那颗按钮翻到「选择账号」页（已保存账号点谁切谁，同一个滚动列表的最后一项是带 `E710` 加号图标的「添加账号」）。两页同住一枚 Flyout、用 `Visibility` 翻；「退出登录」不直接退，点它只弹绑在按钮自己的确认 Flyout，确认后才走 `SignOutAsync`。
- WinUI3 的 WebView2 不是 WPF 那份：没有 `CoreWebView2InitializationCompleted`，`EnsureCoreWebView2Async()` 给 `IAsyncAction`（要 `.AsTask()`），用户数据目录走 `WEBVIEW2_USER_DATA_FOLDER` 环境变量。

## 设置 MVVM 链

`Models/AppSettings.cs`（POCO+Version）→ `Service/ConfigService.cs`（唯一读写入口，`%LOCALAPPDATA%\WinDouYin\settings.json`）→ `ViewModels/SettingsViewModel.cs`（**App 构造时创建的共享单例**，子 VM 属性变化 500ms 防抖自动保存）→ `ViewModels/App/AppSettingsViewModel.cs`（LoadFrom/SaveTo）。页面从 `Application.Current as App` 取 ViewModel，**禁止自建 ConfigService**。预设在 `SettingsViewModel.Presets.cs`：默认/游戏内置档，改动自动派生自定义。

设置外壳的页签顺序＝`SettingsPage.Pages` 数组下标：程序 0 / 页面 1 / 播放与缓存 2 / 快捷键 3 / MCP 4 / **关于 5**。加页签要同时动四处：`SettingsPage.xaml` 的 `SelectorBarItem`、`Pages` 数组、resw 的 `Settings_XXX.Text`、（若要可搜）`SettingsSearchIndex.Entries` 里那个 Tab 号 + 该页 `FindLocateTarget` 的 case。

### 初始化向导（Windows）

- 首次启动时，`App` 在创建主窗前打开 `Shell/OnboardingWindow`。向导依次展示欢迎、个性化、播放体验、隐私与本地存储、使用习惯、可选登录和摘要。点击「开始设置」立即切页，返回欢迎页时重播图标入场动画。Uno 沿用原启动流程。
- `settings.json` 不存在时，`OnboardingVersion` 从 `0` 开始。完成或跳过并成功保存后记为 `1`。直接关闭会保存当前选项，下次启动再次显示向导。旧配置缺少此字段时视为已完成。读取失败时保留原文件，本次运行不自动打开向导或覆盖配置。
- 「设置 → 程序 → 初始化向导 → 重新运行」沿用主窗的设置与登录状态。主题、主题色和启动页会同步更新。选择播放预设会开启视频磁盘缓存，下一步可单独关闭。自定义播放配置保留原值，除非用户选择预设。

### 关于页（`Views/SettingsAboutPage`）

**单产品版式：顶部居中放大身份区 + 一叠 `SettingsCard`，不摆 `SettingsExpander`**（展开器是 WE Tool 双产品形态的骨架，这里没有第二个产品可折叠）。身份区＝96px 图标（用 `Square150x150Logo.scale-200.png`，源 300px；44 那张只有 88px，放大会虚）＋ `TitleTextBlockStyle` 程序名＋版本号；卡片内部排版照 WE Tool 的 `Views/Info.xaml`：链接芯片 `WrapPanel` + 分组小标题（`BodyStrongTextBlockStyle`）+ 致谢芯片 + 读数小卡。这类内容卡**不摆 HeaderIcon**（摆了会把整块内容往右挤），与参照一致。

**这一页不写设置，所以不取共享 ViewModel**——读数全部来自程序集与运行时，构造时算一次，且必须在 `InitializeComponent()` **之前**算完（x:Bind 在 Connect 那一拍取值）。

- **新增依赖**：`CommunityToolkit.WinUI.Controls.Primitives` 8.2.251219（`WrapPanel` 出自这枚，SettingsControls 里没有）。与 SettingsControls 同族同版本，`lib` 目标逐条相同（含 Uno 档用的 `net9.0`），两枚 csproj 都加了。
- `ExternalLinkButtonStyle` 照抄 WE Tool，但放在**本页 `Page.Resources`**（只这一页用，不动两档共用的 `App.xaml`）：悬停时文字淡到 0.3、`E8A7` 外链徽标淡入，无阴影无背景。与参照唯一差别是去掉了 `ContentPresenter.BackgroundTransition`——那套状态只改 Foreground、背景恒不变，过渡是空转，去掉无视觉差异，也免得在 Uno 档赌 `BrushTransition` 有没有实现。**开应用内对话框的两颗（许可协议 / 第三方声明）不套这个样式**，它们不是外链，不该浮 E8A7。
- 致谢是纯文字芯片（12 号；`x:Uid` 的 `.Content` 落在 `HyperlinkButton` 上），按档收起不适用那几枚。
- 版本号唯一事实源是 `WinDouYin.csproj` 的 `<Version>`，运行时经 `Assembly.GetName().Version` 读；**不读 `AssemblyInformationalVersionAttribute` 那类特性反射**（Native AOT 裁剪下不保证还在）。Uno 头对应 `ApplicationDisplayVersion`，升版本两处一起改。
- 运行环境六枚小卡（照 WE Tool 的翻译状态卡形：`CardBackgroundFillColorDefaultBrush` + `CardStrokeColorDefaultBrush` + `CornerRadius=4` + `Padding="12,4"`）：应用版本 / 运行时（`RuntimeInformation.FrameworkDescription`）/ 界面框架（`typeof(Page).Assembly` 的版本——Windows 档落在 Microsoft.WinUI、Skia 档落在 Uno.UI，同一行两档都对）/ 操作系统 / 进程架构 / 编译形态（`RuntimeFeature.IsDynamicCodeCompiled` 判 JIT 与 Native AOT）。「复制版本信息」把六行拼成贴进 Issue 的文本，行标题直接取页面上那几条 resw；剪贴板被占时抛异常就**不弹"已复制"**（同音乐页复制音频链接的口径）。
- 数据与诊断五行（`SubtitleTextBlockStyle` 分节 + 一行一卡）指向 `%LOCALAPPDATA%\WinDouYin` 下的目录、settings.json、startup.log、exception.log、mf.log；文件还没生成时「打开」退到所在目录（没崩过就没有 exception.log，按钮不能按了没反应）。Skia 档走 `xdg-open`。
- 致谢芯片按档收：Windows 档收 Uno Platform / WebKitGTK，Skia 档收 Windows App SDK / Vortice / WebView2（同「程序」页收托盘/自启那几张的口径）。外链走 `Launcher.LaunchUriAsync`，不用 `HyperlinkButton.NavigateUri`（与推荐页「在抖音中打开」同一条路，两档都编得过）。
- 贡献者区（照 WE Tool 的 `Views/Info.xaml`）：`Controls/ContributorCard.xaml`（头像 + 名字 + 徽章 + 主页）由 `ItemsControl` + `WrapPanel` 铺开，数据硬编码在 `ContributorsData.cs`（git 历史里核实的 ReZe20 / GeraltVitas / Gravity-Chen，头像走 `https://github.com/<名>.png`）。新增贡献者只改数据源；卡片底自绘 Border（本工程 App.xaml 无 `CardGridStyle`），外链走卡片自己的 Click + Launcher。
- 技术栈芯片（原「致谢」）：文案带版本号，取自 csproj 的 `PackageReference`（WASDK 2.5.1、Toolkit 8.2.251219、Mvvm 8.4.2、Vortice 3.8.2、WebView2 1.0.4258.31、SkiaSharp 4.151.1、QRCoder 1.6.0）；.NET 与 Uno 版本运行时取。libmpv 那枚已删——发布档 `TrimUnshippedPayload` 摘掉 libmpv-2.dll、代码走自研播放器，列着是假账；WebKitGTK 版本未锁定，写「见项目仓库」。芯片按档收起不适用项仍在 code-behind。
- 反馈区：「提交 Issue」裸链到仓库 Issues 页；致谢与贡献者之间单独一张 `IssueTemplateCard`（照 Arke 的反馈卡布局）：两个 CheckBox（隐藏个人信息 / 附带日志，默认都勾）+ 一块只读 `TextBox`（`HorizontalAlignment=Stretch`、160–320 高，Text 走 x:Bind OneWay，勾选变化时由属性 setter 重算 + `INotifyPropertyChanged` 通知刷新）+ 下方四个按钮（复制 / 保存到下载 / 打开日志目录 / 刷新）。模板含复现步骤/预期/实际/频率四个空栏 + 环境六行 + settings.json 里十枚排障键（只读）+ 三个日志各自末尾 20 行（exception/mf/startup；`Scrub` 把用户目录/账号/计算机名换成 `%USERPROFILE%`/`<user>`/`<pc>`，口径照 Arke 的 `arke_core::scrub`），勾选「隐藏个人信息」关掉就不脱敏、勾掉「附带日志」就不读日志。贴日志内容而不是路径——别人打不开你机器上的文件，路径只暴露用户名。不做 URL 预填。仓库侧模板在 `.public/.github/ISSUE_TEMPLATE/bug-report.md`，由 `split/Publish-Open.ps1` 放行到公开仓。
- 许可（Apache-2.0 全文）与第三方声明嵌在 resw 的 `Settings_AboutLicenseText` / `Settings_AboutThirdPartyText`，离线弹 `ContentDialog`（Consolas 12、可选中、`MaxHeight=400`，照 WE Tool 的 `ShowTextFileDialogAsync`）。**第三方声明的许可口径取自本机 NuGet 缓存里各包自己的 nuspec / LICENSE**，不凭记忆写：Toolkit 三枚、Vortice、SkiaSharp、QRCoder 是 MIT，FFmpeg 是 LGPL-2.1-or-later、ANGLE 是 BSD-3-Clause、Uno 是 Apache-2.0、WASDK 是 Microsoft 软件许可条款、WebView2 是 BSD 风格；LibVLC 两枚已随播放核退役删除，WebKitGTK 未取证只写"见项目仓库"。改依赖版本时这段要跟着改。
- 程序图标源稿是 `Assets/WinDouYin.svg`，Windows 可执行文件、窗口和安装程序共用 `Assets/WinDouYin.ico`。启动遮罩仍使用 `Controls/AnimatedAppIcon`。遮罩消失后，主窗口左上角的图标开始入场。标题栏、关于页和 Windows 初始化向导共用 `Controls/VectorAppIcon`，各自独立播放。点击关于页图标可先收笔再重画。Windows 关闭动画效果时直接显示完整图标。
- 矢量动画的原稿在 `tools/IconBake/stroke-relay.html`。修改原稿后，在仓库根目录运行 `node tools/IconBake/bake.mjs` 重新生成 `WinDouYin/Shell/Welcome.wdanim`。运行时用 SkiaSharp 绘制嵌入的路径、渐变和逐帧遮罩。
- 标题栏图标兼任 API 忙碌提示。`DouyinClient` 的请求持续 400 ms 以上才触发，图片、视频分片和 WebView 请求不计入。忙碌时每轮先收笔再重画，画完停留 250 ms。请求结束并空闲 250 ms 后停止续播，当前轮播完后保留完整图标。

- 应用内音符跟随所在窗口的 `ActualTheme`：浅色压低青色高光，深色提亮蓝色暗部。静态图和三张动画贴图在后台按同一规则调色，每个界面线程按主题缓存；切换只换贴图，不重播、不改变笔画和透明度。任务栏、托盘与安装包仍使用原色图标。

## 常驻托盘与开机自启（Windows 档）

`Service/TrayIcon.cs`、`Service/StartupRegistration.cs` 与 `Views/TrayMenuWindow.xaml(.cs)` 是 Win32-only：前两份 `#if HAS_UNO` 退成空桩，菜单窗由 Uno 工程 `_WinOnly` 整份排除；Uno 档「程序」设置页那三张卡也跟着收起（同系统热键那组）。

- **常驻托盘**（设置→程序，默认开）：`Shell_NotifyIconW` 在通知区挂图标，消息走主窗 HWND 的 `SetWindowSubclass`（与 `GlobalHotkeys` 各用各的 subclass id）。左键或菜单「显示主窗口」→ `AppWindow.Show()` + `Activate()`；菜单「退出」→ `MainWindow.RequestExit()` 放行一次真 `Close()`，让 `Closed` 里的会话落盘、小窗收尾照跑。图标直接用 `Assets/Square44x44Logo.scale-200.png` 经 GDI+ 转 HICON（不新增素材、不引新包），转不出来回落系统通用图标。
- **右键菜单是原生 `MenuFlyout`，不是自绘窗**（§84 更正，照 TranslucentTB `TrayFlyoutPage.xaml` 与微软 Menus 文档）：`Views/TrayMenuWindow.xaml` 里不画 `Border`、不设 `Background` / `CornerRadius` / `BorderBrush` / 阴影 / `SystemBackdrop`；菜单本体是 `Grid.ContextFlyout` 里一枚 `MenuFlyout ShouldConstrainToRootBounds="False"`，配 `MenuFlyoutItem`（图标走 `MenuFlyoutItem.Icon` 的裸 `FontIcon`）、`MenuFlyoutSeparator`。亚克力、`OverlayCornerRadius`、描边、悬停/按下底色、图标列、键盘导航与 light-dismiss 全由系统 `MenuFlyoutPresenter` 模板给。`ShouldConstrainToRootBounds` 自 WASDK 1.4 起可设 `false`（本工程 2.5.1），弹层因此能画在宿主窗之外。
- **那扇窗只是弹层的锚点**：主窗缩托盘是 `AppWindow.Hide()`，整棵 XAML 树不在屏上，Flyout 没处挂。宿主窗 1×1 透明、`WS_EX_TOOLWINDOW`、置顶、无边框无标题栏。摆位照 TranslucentTB：光标物理坐标夹进 `rcWork`（托盘图标在任务栏里，可能在工作区外），`SetWindowPos` 把宿主窗压到 1×1 挪过去，再 `ShowAt(Root, Position=(0,0), Placement=Bottom, ShowMode=Standard)`，由系统按工作区自己翻转。收起靠原生 `Closed` → `AppWindow.Hide()`；不自己接 Esc / 失焦。
- **宿主窗整进程只建一次，收起只 `Hide()` 永不 `Close()`**：`TrayMenuWindow._current` 单例复用，右键只更新光标坐标与两枚命令。原因是窗口销毁会走 `XamlIsland::Close → XamlDiagnostics::RemoveRootObjectFromLVT`，VS 注入的 XAML 诊断 tap（`Microsoft.VisualStudio.DesignTools.WinUITap.dll`）在这条路上读空指针（microsoft-ui-xaml#10587 / DevCom 11159068，F5 且开启 XAML 诊断时 0xC0000005）；每次右键 `new` + `Close` 必踩一发，去掉销毁这一拍就不再触发。弹层 Popup 由框架自己开关，项目里其它 `MenuFlyout` 也一直这么用。托盘消息在 subclass WndProc 里，`TrayIcon.ShowMenu` 只把光标坐标经 `DispatcherQueue.TryEnqueue` 排回 UI 队列，不在窗口过程里同步建 XAML 窗。
- **主窗关掉必须显式收事件循环，否则进程留空壳**（§85）：WinUI 3 桌面应用默认 `DispatcherShutdownMode=OnLastWindowClose`——该线程上**所有** XAML 窗口都关闭，事件循环才退出；而菜单宿主窗是「只 Hide 不 Close」的单例，「最后一扇窗」永远不出现，主窗消失后只会留下一个没有窗口、百来 MB 的空转进程（VS 调试也不结束）。`MainWindow.Closed` 收尾末尾的 `FinishProcessExit()` 先调 `TrayMenuWindow.PrepareForExit()`（收弹层、钉死 `_exiting`、只 Hide），再 `DispatcherQueue.EnqueueEventLoopExit()` 排队退出消息；拿不到队列、或 3 秒后仍未退则 `Application.Exit()` → `PostQuitMessage` 兜底。**全程不 `Close()` 菜单窗**，退出路径也绕开 `XamlIsland::Close`。「缩到托盘」只 Hide 主窗、不触发 `Closed`，不会误退。
- **运行期验证（2026-11-09，无调试器、纯窗口消息）**：`PostMessageW(hwnd, WM_APP+1, 0, WM_RBUTTONUP)` 复现右键后主窗关闭 → 进程 `exit code 0`，`startup.log` 依次出现 `MW: Closed 收尾开始` → `MW: 已排队退出事件循环`，**未出现**「退出兜底」，即 `EnqueueEventLoopExit()` 主路径生效；`CloseAction=Tray` 时 WM_CLOSE 只隐藏主窗、进程仍活、日志无 `Closed`，左键消息能把窗捞回；连发两次右键窗口数 7→7、弹层 HWND 不变，单例复用没崩。无人值守会话没有前台窗口，鼠标/键盘注入与屏幕抓图无效，故「真实点菜单项」和菜单外观仍需人工看一眼。
- **关窗三选与「记住此选项」**：`AppWindow.Closing` 里先 `args.Cancel = true` 再弹 `ContentDialog`（缩到托盘 / 退出程序 / 取消，多一枚 `CheckBox`）；托盘开关关掉、或已明确点过退出就照常关。`Cancel` 必须写在 `await` 之前——Closing 不给 deferral。勾了记住就把本次选择写进 `AppSettings.CloseAction`（`Ask`/`Tray`/`Exit`，见 `Settings/CloseActions.cs`），下次进这一拍直接照办：`Tray` 只 `Hide()`、`Exit` 直接放行这一次的 Close。**取消不算表态**；退出那一程要 `SettingsViewModel.FlushAsync()` 跳过 500ms 防抖立刻落盘，否则进程先结束、票没写成。设置→程序「关闭窗口时」下拉是唯一的回改入口（选「每次询问」把确认框请回来）。
- **开机自启**：`HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 的 `WinDouYin` 值带 `--tray`；由它拉起的一程在 `App.OnLaunched` 里 `HideToTray()`，手动启动不带参数照常开窗。这枚开关**以注册表为唯一事实源**（不进 `settings.json`、不进配置预设），写入后回读校验，失败回弹；托盘关掉时 `--tray` 被忽略。
- `AppSettings.TrayEnabled` / `CloseAction` 落在 settings.json，但 `SettingsViewModel.Presets.cs` 的 `KeepInterfaceState` 护着它们：切「默认 / 游戏」预设不会把本机行为拽回默认。自启仍只认注册表。

## 桌面消息通知（Windows 档）

`Service/DesktopNotificationService.cs` 整份 `#if !HAS_UNO`（Skia 档没有 Windows 通知中心），`Service/NotificationState.cs` 两档都编、只是一枚无锁状态闸。设置→程序「桌面消息通知」默认开，落在 `AppSettings.MessageNotificationEnabled`，由 `KeepInterfaceState` 护住，Uno 档把那张卡收起。

- **通道只认 WASDK `Microsoft.Windows.AppNotifications`**：本工程未打包、无包身份，旧 `Windows.UI.Notifications.ToastNotificationManager` 要手工 AUMID + 开始菜单快捷方式 + 自写 COM activator；`BadgeNotificationManager`(1.7+) 更明确要求包身份，未打包调用直接抛；WNS 云推送要 Azure/包身份；托盘气球不进通知中心。WASDK 2.5.1（Foundation 2.3.12）对未打包应用由 `Register()` **自动**注册隐式 AUMID 与 COM 服务器，`Package.appxmanifest` 一行不用改。管理员权限下 `Show()` 静默失败，注册失败也只写 `startup.log`、不带崩启动。
- **两条数据源**：① 全局订阅 `IDouyinFeed.ImMessagePushed`（与 `MessagesPanel.WirePush` 并存，事件多播，面板收起/窗口藏托盘也收得到），按门面实例对账重挂；② 60 秒比对 `NoticeUnread` 分组计数拿互动通知增量，首拍只记基线。**互动通知故意不拉 `NoticeList`**——取数层拉列表那一发会把服务端未读标成已读，用户还没看就被清账，所以只做「评论 +3、赞 +2」这类聚合文案。切号、开关关掉期间都把基线作废。
- **静默规则**：自己发的、开关关掉、窗口在前台且正开着那个会话时不弹；同一 `ServerId` 的重连补推只弹一次。同会话仍用固定 `Tag` 保持操作中心只留一枚，但 `Show` 之前先 `RemoveByTagAndGroupAsync` 撤旧（由 `ShowGate` 串行），否则旧 Toast 已收进操作中心时同 Tag 的 `Show` 只静默替换、不再弹窗，看着就是「这条消息没通知」。窗口激活/托盘显隐、聊天窗开合只往 `NotificationState` 写无锁字段，后台线程的服务读它，不跨线程问 Window/ViewModel。
- **Toast 内容**：会话昵称 + 摘要 + 本地缓存头像（`notify-avatars\`，http 图先落盘再 `SetAppLogoOverride`，2 秒超时失败就不带头像）+ 快速回复输入框 + 「标记已读」按钮 + `MuteAudio()`。桌面应用忽略 toast XML 里的 `activationType="background"`，通知体 / 回复 / 已读 / 打开互动面板四种点击全落在同一个 `NotificationInvoked`（后台线程抬）里，动窗口前自己切 `DispatcherQueue`。
- **点击激活按「不加单实例」那一档**：进程活着 → `RestoreFromTray()` + `MainWindow.OpenConversationByIdAsync(cid)`（先开消息面板，短时等会话行出现，再走 `MessagesPanel.OpenConversationAsync`）；**不能绕过面板直接调 `MessagesViewModel.OpenChatAsync`**，那只重灌 `ChatRows`，虚拟化列表重建后视口停在最顶上，`ScrollChatToEnd()` + `SnapChatToBottom()` 才是把最新一条按进视口的那一手；进程已退出时 Windows 会冷启动一个新 exe，参数仍由 `NotificationInvoked` 交付，主窗还没构造好就把 cid 存成待办，`App.OnLaunched` 末尾 `FlushPending()` 补一次。**故意不接 `AppInstance` 重定向**：加它要动启动链分叉与 §85 的退出链，收益只在「退出后还去点操作中心旧通知」这一窄场景。
- **退出与发布**：`MainWindow.Closed` 里 `Shutdown()` 只 `Unregister()` 释放 COM 服务器，不 `Close()` 任何窗口（§83 的 tap）。`WinDouYin.csproj` 的 `UnshippedComponentRegex` 已把 `PushNotificationsLongRunningTask.ProxyStub` 拿掉——自包含发布档里它是通知 COM 激活过路件，摘了会「调试能弹、发布版点通知没反应」；框架依赖档不带 WASDK 原生负载，本来不受影响。
- **富媒体（图片等）**：`ImPushProto.TryParse` 原先把「空正文」推送一律当会话事件丢掉，图片/视频这类只带类型不带正文的推送因此根本到不了订阅者。现在只丢 `0/7/77/1/1001` 这几类事件帧；`ImProto.PreviewOf` 空正文时按 `MessageType` 补 `[图片]/[视频]/[语音]`（0、事件与 5 万号段仍返回空），会话列表摘要与 Toast 都不再落成空白，通知服务另有 `ImTypeLabel` 兜底。每条私信在 `startup.log` 留一行 `桌面通知：私信推送 type=… 正文=…B 自己=… → 弹出/静默`，用来分辨「推送没到」与「到了没弹」。
- **图片消息在 Toast 里出图**（`SetHeroImage`，364×180 主图位，与左侧圆形头像的 `appLogoOverride` 位并存）：`Service/DesktopNotificationService.cs` 的 `ResolveChatPhotoAsync` 共 3 秒预算。**高清优先**：推送常为空正文，先按 `ServerId` 回读最新一页历史补正文（首页游标照 `LoadChatPageAsync` 传 `LastSortUs + 10ms` 或「现在」，传 0 翻不到最新页），再按 `large_url_list → medium_url_list → origin_url_list` 用同一把 `resource_url.skey` 走 `ImImageCache.ResolveAsync` 下载并解 AES-256-GCM。2026-11-09 拿真实报文实测四档：`large` 密文 21.8KB / 解出 **576×768 WebP**、`medium` 11.5KB / 320×427、`origin` 4.23MB / 4096×3072、正文 `inline_pic` 只有 160×213 —— 主图位 364×180，`large` 绰绰有余，不必下 4MB 原图。**别用 `inline_pic` 当首选**（放大 2 倍就糊，用户实测反馈过），只作高清全失败时的兜底。把 `.image` 模板换成 `.jpeg` 让图床转明文的路子实测**一律 403**（签名绑了模板），已删。结果都经 WIC（`GetPixelDataAsync` + `SetPixelData`，照 `MfStageControl.CommentReencodeJpegAsync` 口径）等比缩到 720px 内重编码成 JPEG 落 `notify-images\` —— Toast 只稳认 png/jpg/svg，且有体积/尺寸上限。91/92 闪照看完即焚不取图。`BuildChatToast` 拆成独立方法，`Show()` 因图失败时自动去掉主图重发一次。`startup.log` 会写明「高清图取自 large/medium/origin_url_list」「退回低清 inline_pic」或「图片未取到」。
- **验证边界**：主工程 + Uno 档 build 0 错误；**未跑 publish/AOT 冒烟、未开调试实例**，真机弹通知与点击链路需人工看一眼。

## 主题与背景（照 WE Tool 定的口径）

- 应用主题三档（跟随系统/浅/深）**两笔分开写**：`Application.RequestedTheme` 只能启动前写（App 构造里同步读盘钉应用级，运行期写抛 NotSupportedException）；运行期换肤写主窗 Content 根的 `FrameworkElement.RequestedTheme`。事实源 `App/AppThemes.cs`。
- 主窗 `DesktopAcrylicBackdrop` **只进 Windows 档**；根层 `Background="Transparent"` 语义写明透出 backdrop；视频渲染面单独铺黑是例外。
- **弹层不继承运行期主题**：Flyout/MenuFlyout 挂 `Opened` 补主题（涂 FlyoutPresenter 容器那层），ContentDialog 在 `ShowAsync()` 之前写 `RequestedTheme`（Uno 没有 Opening 事件，别挂）。
- 浮卡/评论/消息面板底色统一 `AcrylicInAppFillColorDefaultBrush`（官方浮层那支应用内亚克力）；**别再垫自造纯色**（PageBackdropBrush 已删）。舞台 Host 透明但**属性不能删**（无 Background 的 Grid 不可命中，滚轮/拖拽链当场断）。

## 本地化三族键名（混写必炸）

resw 里 `X.Text`/`X.Content` 是给 `x:Uid="X"` 用的（x:Uid 的属性段必须是目标类型真有的属性：Button→Content、TextBlock→Text）；代码 `Strings.Get` 取裸名键写 `X`，要取 x:Uid 那族的子项写 **`X/Text`（斜杠不是点）**——按字面传 `"X.Text"` 在 WinUI 档会抛（Uno 档反而命中，这是 WinUI-only 坑）。界面上露出裸 key = 键名写错，不是崩溃。

## 运行期数据目录

都在 `%LOCALAPPDATA%\WinDouYin\`：`settings.json`、`accounts.json`（多账号正档）、`session.cookies.json`（当前号镜像）、`guard-materials.json`、`exception.log`（XAML 未处理异常的栈，**排"打开某页就炸"先读它**，里面有生成绑定方法名能直接指到那枚绑定）、`startup.log`（里程碑+包时间戳，判跑的是不是新二进制）、`passport.log`/`webview.log`/`mf.log`、`usage.<账号键>.json`（见 Core）、`feed_seen.txt`、`im-images/`、`notify-avatars/`（通知头像缓存）等。

## 平台陷阱精选（完整叙事在 HANDOVER，这里给速查）

**查证纪律**：写 WinUI3 API 前先 grep 本地包——签名查 `%USERPROFILE%\.nuget\packages\microsoft.windowsappsdk.winui\<版本>\lib\net6.0-windows10.0.17763.0\Microsoft.WinUI.xml`（成员按声明类型找，基类属性不在子类名下；这份 XML 不是全集，TitleBar 就没有，存在性还要看 generic.xaml 与 dll）；系统量尺/模板真值查同包 `Microsoft.WinUI\Themes\generic.xaml`。别照 UWP/WPF 记忆写。**元数据自己也会写反**（UniformGridLayout 朝向那句），有分歧一次小样 F5 比任何读法便宜。

**编译与生成物**
- 一条 C# 错误会让 XamlCompiler 在**别的文件**甩 WMC0001/WMC9999 假错——先找 CS 错误，别动 XAML。`x:Bind` 里调静态方法会直接打死 XamlCompiler。
- 外部改 XAML 后增量 Build 沿用旧 `.g.cs`（Rebuild 解）；VS 开着的旧 XAML 缓冲会在构建时写回磁盘覆盖外部编辑（先让用户重载文件）。
- Window.xaml 里不能写带 Converter 的 x:Bind（Window 不是 FrameworkElement）——抽成 UserControl。
- `Page.Resources` 隐式字典写不了 ThemeDictionaries（WMC9997），放 App.xaml；跨文件 StaticResource 够不着别的控件自己的资源袋（Uno 闸门放行、Windows 运行时炸）。
- DataTemplate 内 TwoWay x:Bind 会把 record 的 init 属性收进 XamlTypeInfo 生成 setter → CS8852：下拉项类型写只读 sealed class。
- 事件 sender 能不能写具体类型看委托：老式 `SelectionChangedEventHandler` 必须 `object`；新控件 `TypedEventHandler<T>` 可以。`AddHandler` 不吃裸 lambda（CS8917），要显式 `new XxxEventHandler(...)`。

**绑定与集合**
- x:Bind 默认 OneTime：计算属性返回不同实例（按档换集合）必须 `Mode=OneWay`。
- XAML ItemsSource 喂 `ObservableCollection<T>` 最稳；`IReadOnlyList`/数组可能当场抛（两种文案：`not a supported vector` / `Value does not fall within the expected range.`），也可能晚到 UpdateLayout 才抛 InvalidCastException。
- 带路径的反射 `{Binding}` 在 AOT 下要 TrimmerRoots+[Bindable] 才通，否则静默空白+卡；新模板一律 `x:DataType`+x:Bind。
- 页面正文 x:Bind 恒按页面类解析，`x:DataType` 只对 DataTemplate 生效——行级子树搬进 DataTemplate + ContentPresenter（设 Content 不是 DataContext；模板内 x:Name 用 FindByName）。
- ItemsRepeater 取行：模板根 `Tag="{x:Bind}"`，别赌 DataContext、别记 ElementPrepared 表（换批会漏登记）。
- `ObservableCollection.Clear()` 发 Reset：虚拟化列表甩回第一行+全容器重建；交互路径只 Add/this[i]/RemoveAt。

**布局与命中**
- Grid 子元素 z-order 按文档序；透明热区要写在被保护元素**之前**。`Background=null` 的 Grid 不可命中；`PointerEntered/Exited` 是直接事件不冒泡——容器悬停要 `Background="Transparent"`。
- Button/Slider 的类处理器会吞 PointerPressed/Pointer*：实例挂点收不到，用 `AddHandler(..., handledEventsToo: true)`；多行框拦 Enter 只能 `PreviewKeyDown`。
- ScrollViewer 吃滚轮是类处理，子级 handled 拦不住、ScrollMode.Disabled 也不听鼠标——要拦就盖顶层透明输入层。`ScrollViewer.Content` 是被滚的本体不是视口，手算落点别叠 VerticalOffset；`Padding` 落成 ScrollContentPresenter 的 Margin。
- 浮层画在 ScrollViewer 之外：不受裁切、滚轮要自己转喂 ChangeView、每发 ViewChanged 按锚卡重摆；位置兜底别 clamp Canvas.Left/Top（推歪第一帧），改偏置 RenderTransformOrigin。
- ItemsRepeater 不是 Panel：Canvas.ZIndex 无效；就地缩放被视口裁——浮卡画在列表之后的 Canvas 层。Viewbox + ItemsRepeater 同树**必崩**（原生 AV），别再试。
- 列 `MinWidth` 恒占不随子元素 Collapsed 收（挪到子元素上）；固定行高要把子层 Margin 算进槽位；TextBlock 按 arrange 宽自剪，要溢出包定宽 Canvas；TextTrimming 要配 MaxLines=1 才不折行。
- UniformGridLayout 朝向照 StackLayout 读：Horizontal=一行放满、Vertical=一列放满，MaximumRowsOrColumns 管这条线（包内元数据那句是反的）。标签墙单行用 StackLayout，wrap 还会按可用尺寸再算一把。
- SelectorBar：不自动选中首项（显式 IsSelected，初始化补发 SelectionChanged 按同值早退）；程序摆位只写 SelectedItem（双源会打架）；事件当场读可能是旧值；不重排——窄窗包横向 ScrollViewer+滚动钮，判溢出把钮占宽加回。
- CollectionViewSource 分组在这版不渲染——平铺集合+DataTemplateSelector，组头只是一行数据。
- SplitView Overlay 档的 LightDismissLayer 无条件 Visible 吃输入——要"不遮视频"用 CompactInline；Inline 收起第一帧就把宽度整格还给内容（整树重排），收起只 Collapsed 不升 Unloaded（自播控件要自己停表）。

**动画**
- Visibility 二值不能插值（也没有 Hidden）：渐显打 Opacity；但对承载指针的元素设 Opacity=0 = 退出命中测试并当场补发 PointerExited。浮层父层别做淡入（透出邻卡），只淡子元素。
- 规范曲线用 `SplineDoubleKeyFrame.KeySpline`（Fluent 点到点 0.55,0.55,0,1；167/250/333ms）；Height/Width 布局属性吃不下样条，只能 DoubleAnimation+EnableDependentAnimation（漏开=静默不动）。
- 动画零件一次一用：同一 KeySpline 喂两条关键帧第二发抛 0x80070057；一个 Storyboard 两条动画打同一属性抛 0x800F1000。
- `Stop()` 撒手 HoldEnd 子元素闪回基准值：先读当前动画值→Stop→写回基准；换内容承载位要加同模板替身演旧内容退出，交接前先 Stop 替身上一发。
- 错拍别写 BeginTime（到点先跳首帧），做同值中间关键帧；循环动画挂属性通知要有"已在跑就别重起"守卫。
- GoToState 只吃 Control（没有 GoToElementState）：模板化行的状态组搬到 ListViewItem 容器；ContentPresenter 不是 Control。
- TransformGroup 里缩放在前平移在后才不被乘倍；`RenderTransform is ScaleTransform` 判断换组后静默变 false。

**控件细节**
- Slider：0-1 浮点范围卡端点（用 0-100 整数）；ValueChanged 在 InitializeComponent 期就触发（空守卫）；吸附写 `SnapsTo="Ticks"`（没有 IsSnapToTickEnabled）。
- Flyout：输入框配套弹层 `ShowMode="Transient"`（Standard 夺焦点）；内容宽预算 422（FlyoutPresenter MaxWidth 456−Padding 32−边框 2，超了冒横滚条）；没有 IsLightDismissEnabled；MenuFlyout 只有 Items 没有 ItemsSource（动态条目 Opening 里重装）；共享文件别挂 Opening（两档 sender 签名不同），预填值在 ShowAt 之前写。
- MediaPlayerElement 没有 Play()；RichEditBox 插表情要先存光标自己的字号/颜色再还回去（GetDefaultCharacterFormat 回 0 会让续打字塌成 1px；CharacterFormat.Size 单位是点，XAML FontSize 是 px）；ITextRange 取不回内联图字节（检测到图摘成外挂待发）。
- ContentDialog：同一 XamlRoot 上第二枚 ShowAsync 会排进看不见的队（登录面板挂着时别再弹确认框，做 Toast+按两下）；UserControl 里弹要显式 XamlRoot；FolderPicker/FilePicker 需要 InitializeWithWindow 绑 HWND。
- CheckBox.IsChecked=null 画半勾（动态行显式给 false）；TextBox 压高度先看样式 MinHeight=32；代码现建 TextBox 时 AcceptsReturn 要早于 Text 赋值。
- SettingsCard：卡片级 x:Uid 的 .Header 资源会覆盖显式 Header 子元素；ContentAlignment=Vertical 内容仍右对齐——整宽内容用自定义 Border 卡。WinUI3 没有 DataGrid：表格式列表 = ListView + Grid 行模板 + 手拼表头。
- **TeachingTip 没有 `Opened` 事件**（2026-11-13 编译期实测；WinUI 3 只给 ActionButtonClick / CloseButtonClick / Closed / Closing）。所以弹层主题那套"Opened 里补一次"对它不成立，改成在 `IsOpen = true` **之前**直接 `App.ApplyPopupTheme(tip)`。Flyout / MenuFlyout 才有 Opened，别把两者当同一条路。
- 圆头像：UIElement.Clip 只收 RectangleGeometry（无圆角）——用 Ellipse + ImageBrush。
- 系统 TitleBar：命中区账本要么全交它自管、要么全自己记，别混写；它自己给系统三颗按钮让位，别再补 RightInset margin。焦点元素被 Collapsed 后焦点按 tab 序递进（不是看起来最近的那枚），要垫一枚无害落点。

**崩溃取证**
- 0xC000027B = WinRT 存根异常，try/catch 拦不到：去事件日志（Application Error/WER）读 P7 内部异常码定方向；FirstChanceException 筛 ObjectDisposedException 能捞到 ObjectName。
- 裸 E_NOTIMPL/COMException 不进 exception.log；startup.log 里程碑+exe 时间戳判崩在哪一步、跑的是不是新二进制。
- 量 UI 线程被占多久用 10ms 心跳（最大空档=占用毫秒），分步计时用 Stopwatch（TickCount64 粒度太粗）；探针是临时脚手架，结案当场拆。

## 与 Uno 头共享的纪律

- 共享 XAML/代码里**不引 WinUI-only API**（ThemeShadow 那类）；判 Uno 有没有就 grep `Uno.UI.dll` 成员名（主题资源键 grep 无效）。富文本高亮走 `TextBlock.Inlines`（Uno 的 RichTextBlock 是空壳）。
- **托管影子类顶系统 XAML 类型在 Windows 档必炸**（Layout 解析期/Control 首帧/首用三发定案）：影子类整类 `#if HAS_UNO` 只给 Uno 编，共享 XAML 用系统类型。
- Uno 闸门（`dotnet build WinDouYin.Uno/...`）可当共享 C# 的编译校验，但有结构性盲区：`_WinOnly` 排除的文件一个字不编；`#if !HAS_UNO` 段只编反面；Uno 的 global using 比主工程多（缺 using 闸门放行、主工程炸）；x:Uid 属性段错/重复赋值属性（WMC0035）闸门放行主工程才拦。**闸门 0 错误不等于主工程编得过**，报验证结果时点名哪些文件不在闸门地盘。
- Uno 的 `RichEditBox` 不派生 TextBox；`UniformGrid` Uno 没有（用 Grid 星号列）；`FlyoutBase.ShowAt` 两档锚点类型不同（声明 FrameworkElement）。

## 协作口径（给接手的 agent）

- UI 排布由用户逐块口述，别自己照截图发挥；"对齐官方/参照实现" = 逐元素照抄取值，不是改良。没处理器的控件不摆（缺项比假项好）；写动作没活测过不进 UI。
- 上屏文案一律书面语；颜色/圆角/时长用系统 token 或官方表值，手写 Opacity 系数清零。
- 只改 .cs 说"F5 即可"，改了 .xaml/.resw 必须提醒 **Rebuild**。编译校验可做，启动/UI 验收归用户；别的会话在调试主程序时停主工程构建。
- 不要求不提交、不推送；发布走根 README 那两档档案。
