using System.Text.Json.Serialization;

namespace WinDouYin.Models;

/// <summary>
/// 唯一持久化模型：属性名即 settings.json 的键，改名要配套迁移。
/// </summary>
public class AppSettings
{
    /// <summary>配置结构版本号，破坏性变更时递增并在迁移里补步骤。</summary>
    public int Version { get; set; } = 1;

    /// <summary>
    /// 首次使用向导已完成的版本；null 只表示旧版配置文件缺这一格，读取时按老用户迁移为当前版本。
    /// 向导完成或跳过后写入 <see cref="CurrentOnboardingVersion"/>；用户直接关闭向导窗口不写。
    /// </summary>
    public const int CurrentOnboardingVersion = 1;

    public int? OnboardingVersion { get; set; }

    /// <summary>启动页面 Tag，取值见 <see cref="AppPages.StartupChoices"/>。默认进推荐流。</summary>
    public string StartupPage { get; set; } = "ForYou";

    /// <summary>
    /// 常驻托盘：开着时通知区常挂一枚图标，关主窗先弹「缩到托盘 / 退出 / 取消」三选；
    /// 关掉后撤图标、X 恢复成直接退出。默认开。开机自启不在这儿记账（以注册表 Run 项为准）。
    /// 本机行为，不属于配置预设——切预设时由 <c>KeepInterfaceState</c> 保留当前值。
    /// </summary>
    public bool TrayEnabled { get; set; } = true;

    /// <summary>
    /// 桌面消息通知：私信与互动消息（赞/评论/粉丝/@）进来时往 Windows 通知中心弹一条 Toast。
    /// 只管「弹不弹」，不影响托盘图标、应用内红点与未读账。默认开。
    /// 未打包应用走 Windows App SDK 的 AppNotificationManager，消费方 <c>Service\DesktopNotificationService</c>；
    /// Uno/Skia 档没有系统通知，设置页那张卡会收起。
    /// 本机行为，不属于配置预设——切预设时由 <c>KeepInterfaceState</c> 保留当前值。
    /// </summary>
    public bool MessageNotificationEnabled { get; set; } = true;

    /// <summary>
    /// 聊天输入框的发送键，Tag 见 <see cref="MessageSendKeys"/>：<c>Enter</c>（默认，Shift+Enter 换行）
    /// 或 <c>CtrlEnter</c>（Enter 换行、Ctrl+Enter 发）。两档都把 Shift+Enter 留给换行。
    /// 本机行为，不属于配置预设。
    /// </summary>
    public string MessageSendKey { get; set; } = MessageSendKeys.EnterTag;

    /// <summary>
    /// 打开会话时替用户把这一屏标成已读（本地红点照抹）。关掉之后只抹本地红点、
    /// 不向服务端上报读指针——适合"点开看一眼但不想让对方看到已读"。
    /// 本机行为，不属于配置预设。
    /// </summary>
    public bool MessageAutoMarkRead { get; set; } = true;

    /// <summary>
    /// 会话内历史搜索一次最多取多少条，Tag 见 <see cref="MessageHistoryLimits"/>（50/100/200）。
    /// 条数越多翻得越全，代价是一次读盘与铺格的时间。本机行为，不属于配置预设。
    /// </summary>
    public string MessageHistoryLimit { get; set; } = MessageHistoryLimits.NormalTag;

    /// <summary>
    /// 系统通知里是否带上消息内容：开着是「会话名 + 一条摘要（图片还带缩略图）」，
    /// 关掉只显示「新私信」与「收到一条新消息」，不露头像、不取图片。默认开。
    /// 总闸仍是 <see cref="MessageNotificationEnabled"/>。本机行为，不属于配置预设。
    /// </summary>
    public bool MessageNotificationPreview { get; set; } = true;

    /// <summary>
    /// 是否把聊天记录存到本机（影子库 <c>im-msg.&lt;账号键&gt;.db</c> + 全文索引）。
    /// 关掉只是**不再写新的**：已存的内容不删，历史搜索仍能搜到关闭之前那一批；
    /// 会话列表的标题、最后一条摘要仍走 <see cref="ImConversationStore"/> 的快照（冷启动先铺列表要用），
    /// 那里面不带完整正文。默认开。本机行为，不属于配置预设。
    /// </summary>
    public bool MessageLocalHistory { get; set; } = true;

    /// <summary>
    /// 点关闭按钮时怎么办，Tag 见 <see cref="CloseActions"/>：<c>Ask</c>（默认，每次弹三选）/
    /// <c>Tray</c>（直接缩托盘）/ <c>Exit</c>（直接退出）。由关窗确认框里的「记住此选项」写入，
    /// 设置→程序「关闭窗口时」可随时改回来。<see cref="TrayEnabled"/> 关掉时这一枚不生效（X 照常直接退出）。
    /// 本机行为，切预设时由 <c>KeepInterfaceState</c> 保留当前值。
    /// </summary>
    public string CloseAction { get; set; } = CloseActions.AskTag;

    /// <summary>
    /// 默认主题档：首启（盘上还没有 settings.json）、旧档缺这一格、以及「默认」预设都落这一档。
    /// 取值必须是 <see cref="AppThemes.Choices"/> 里某一枚 Tag；启动前那一读（<c>ConfigService.ReadStartupTheme</c>）
    /// 也回这一枚，保证第一帧就是深色。
    /// </summary>
    public const string DefaultTheme = "Dark";

    /// <summary>
    /// 应用主题：Dark＝深色（默认），Default＝跟随系统，Light＝浅色。
    /// 取值就是 <see cref="AppThemes.Choices"/> 那几枚 Tag；背景色仍全走系统 ThemeResource，这里只决定翻哪一档。
    /// Custom 是「自定义」骨架档，配色项接进来之前按跟随系统显示。
    /// </summary>
    public string Theme { get; set; } = DefaultTheme;

    /// <summary>
    /// 「自定义」档下真正生效的配色：Default＝跟随系统，Light/Dark＝浅/深。
    /// 只在 <see cref="Theme"/> 为 Custom 时有意义（其余档直接按 Theme 走），
    /// 与 <see cref="Theme"/> 分开落盘是为了让展开区那一项改动不把卡面从「自定义」打回具体档。
    /// </summary>
    public string AppDefaultTheme { get; set; } = "Default";

    /// <summary>
    /// 视频播放页左下角标题区的主题：FollowApp＝跟随应用默认主题（默认），Light/Dark＝单独指定。
    /// 只在「应用主题＝自定义」档的展开区里可调；取值见 <see cref="VideoTitleThemes.Choices"/>。
    /// </summary>
    public string VideoTitleTheme { get; set; } = VideoTitleThemes.FollowAppTag;

    /// <summary>
    /// 主题色（强调色）是否跟随系统：true（默认）＝不装任何覆盖，按钮/开关/选中态仍用 Windows 强调色；
    /// false＝用 <see cref="ThemeAccentColor"/> 那一枚，覆盖 <c>AccentFillColor*</c> 一族资源。
    /// 与「应用主题」的明暗完全独立：浅色/深色档都可以用自选强调色。
    /// </summary>
    public bool ThemeAccentFollowSystem { get; set; } = true;

    /// <summary>
    /// 自选强调色，形如 <c>#AARRGGBB</c>（alpha 恒为 FF）。只在 <see cref="ThemeAccentFollowSystem"/> 关掉时生效；
    /// 默认是 Windows 蓝，第一次拖调色板就停在这一档。消费方 <c>AppAccent.Apply</c>。
    /// </summary>
    public string ThemeAccentColor { get; set; } = "#FF0078D4";

    /// <summary>
    /// 切页动画：开＝主 Frame 用官方那套页转场（ContentTransitions 里的 NavigationThemeTransition），
    /// 关＝整层转场撤下、换页直接落定。只管整窗这一层；页签内层那几个 Frame 自己的滑动转场不受它管。
    /// </summary>
    public bool PageTransitions { get; set; } = true;

    /// <summary>
    /// 页面缓存：各页的**分类账**（每一类已取到的行、下一页指针、有没有更多）在切走之后留不留。
    /// 开＝按 <see cref="PageCacheSize"/> 那一档留着，切回那一类直接铺；关＝只留正看着的这一本，
    /// 切走再回来重新取（精选那一发实测 3MB、三四秒，还要排 900ms 的取数节拍）。
    /// </summary>
    public bool PageCache { get; set; } = true;

    /// <summary>页面缓存大小：同时允许留几本的分类账，取值就是 <see cref="PageCacheSizes.Choices"/> 那三枚 Tag。
    /// <see cref="PageCache"/> 关掉时这一枚不起作用（那时上限固定是一页）。</summary>
    public string PageCacheSize { get; set; } = "All";

    /// <summary>
    /// 主页封面与头像的磁盘缓存：进过的个人主页那些图存到本机（上限 256MB、按最后使用时间挤最旧的），
    /// 下次再进同一个主页直接读本地，省掉一屏封面的网络往返。关掉后不再读写，已有文件留着不删。
    /// 消费方 <c>ImageDiskCache</c>。
    /// </summary>
    public bool ProfileImageCache { get; set; } = true;

    /// <summary>
    /// 主页内容预读取：进主页取完当前档之后，顺手把「喜欢」与「收藏夹」的第一页也取回来并落进
    /// 主页快照，切页签时不用再等网络。关掉后只在切过去时才取（作品那一档不受影响，它进页就取）。
    /// </summary>
    public bool ProfileTabPrefetch { get; set; } = true;

    /// <summary>
    /// 内存占用档位：<c>low</c> / <c>balanced</c>（默认）/ <c>high</c>，
    /// 取值来自 <see cref="MemoryTiers.Choices"/>，消费方是 <see cref="Memory.MemoryBudget.ForTier"/>。
    /// 它同时决定治理器的总预算、缓存上限与页面池的 <c>Frame.CacheSize</c>。
    /// </summary>
    public string MemoryTier { get; set; } = "balanced";

    /// <summary>
    /// 候场预加载：开着时幕外那一页会提前把下一条的播放管线架起来（换台不用等）；
    /// 关掉只留地址，上台时再装载——省一条解码管线（1080p 约 90MB，4K 约 200MB），
    /// 代价是多一次约 700ms 的装载。内存压力高时治理器会临时按"关"处理，不管这一枚怎么写。
    /// </summary>
    public bool StandbyPreload { get; set; } = true;

    public bool HighPerformancePlayback { get; set; }

    /// <summary>
    /// 页面预读取：启动、登录、切号之后，在后台把哪几类的第一页先取回来（消费方 <c>PagePrefetch</c>）。
    /// <see cref="StartupPage"/> 那一页整页跳过——它一进场自己就会取。存的是一串"页/分类"组合键
    /// （<c>Featured/all</c>、<c>Live/chat</c>、<c>Series/1957</c>…），一个都没勾就是空数组＝不预取。
    /// 默认只有精选「全部」，正是这条链一直以来的行为。
    /// </summary>
    public List<string> PrefetchPages { get; set; } = ["Featured/all"];

    /// <summary>
    /// <b>旧键，别再往它读业务。</b>统一音量改制之前，视频与直播共用这一枚音量（0~100）。
    /// 改制后拆成 <see cref="VideoVolume"/> 与 <see cref="LiveVolume"/> 两枚（读入时盘上还没有新键
    /// 就按这里的值迁移，见那两枚的注释）；保存时设置 VM 把视频那路的值镜像回这里，
    /// 旧版程序与外部工具读它不脱节。
    /// </summary>
    public int Volume { get; set; } = 100;

    /// <summary>声音总开关：关掉之后所有出声的地方（视频/图文 BGM/直播）一律静音。跨启动记住。</summary>
    public bool SoundOn { get; set; } = true;

    /// <summary>
    /// 统一音量：开着时在任意一处调音量（视频页/直播间的音量条、静音图标、滚轮、设置页的各路滑块），
    /// 三路音量一起跟（扇出在 <see cref="ViewModels.AppSettingsViewModel"/> 的变更钩子里做）；
    /// 关掉后各路用各的，互不牵连。默认开。副开关（视频/直播/音乐那三枚）不参与联动，各管各的。
    /// </summary>
    public bool VolumeLinked { get; set; } = true;

    /// <summary>总音量（0~100 的整数百分比）：乘在各路音量前面的那一枚总旋钮。</summary>
    public int MasterVolume { get; set; } = 100;

    /// <summary>视频副开关：只关视频与图文 BGM 那一路，直播不受它管。</summary>
    public bool VideoSoundOn { get; set; } = true;

    /// <summary>
    /// 视频音量（0~100）。null = 盘上还没有这一枚（旧结构的文件）：读入时按旧键
    /// <see cref="Volume"/> 迁移；第一次保存起就落成具体数——WhenWritingNull 只为迁移前
    /// 不往盘上写 null 键，见 <see cref="StickerPane"/> 同一口径。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? VideoVolume { get; set; }

    /// <summary>直播副开关：只关直播观看页那一路。</summary>
    public bool LiveSoundOn { get; set; } = true;

    /// <summary>直播音量（0~100）。迁移口径同 <see cref="VideoVolume"/>。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LiveVolume { get; set; }

    /// <summary>音乐副开关：只管音乐页播放与收藏/主页音乐卡展开试听这一路。</summary>
    public bool MusicSoundOn { get; set; } = true;

    /// <summary>音乐音量（0~100）。音乐路没有旧键可迁移（改制前音乐页恒满量），默认 100 起步。</summary>
    public int MusicVolume { get; set; } = 100;

    /// <summary>
    /// 视频卡片悬停预览（精选页扩展卡片右下角那枚）的声音开关：只切预览出不出声，
    /// <b>不写</b> <see cref="VideoVolume"/>——播放页的音量条/静音钮不被它牵动。
    /// 预览出声时的音量大小仍跟视频那路（播放页调音量，卡片跟着变）。跨启动记住。
    /// </summary>
    public bool VideoPreviewSoundOn { get; set; }

    /// <summary>
    /// 直播卡片悬停预览（直播页扩展卡片右下角那枚）的声音开关：只切预览出不出声，
    /// 不写 <see cref="LiveVolume"/>，直播间那边不被牵动。跨启动记住。
    /// </summary>
    public bool LivePreviewSoundOn { get; set; }

    /// <summary>自动连播：一条播完自动放列表里的下一条。跨启动记住（用户 2026-10-13 点名要持久化）。</summary>
    public bool AutoPlay { get; set; }

    /// <summary>从观看历史进入视频时跳到上次看到的位置（官方 play_progress）；关掉后一律从头播。</summary>
    public bool HistoryResume { get; set; } = true;

    /// <summary>图文自动播放：每张到点自动往后切（静态三秒、实况播完即切）。关掉就只认手动翻页。默认开。</summary>
    public bool ImageAutoPlay { get; set; } = true;

    /// <summary>图文循环播放：末张放完回到第一张。关掉就停在末张（连播开着时以连播为准）。默认开。</summary>
    public bool ImageLoop { get; set; } = true;

    /// <summary>小窗的客户区宽度（物理像素）：用户拖过就记住，下次开小窗照这个尺寸来。</summary>
    public int MiniWidth { get; set; } = 400;

    /// <summary>小窗的客户区高度（物理像素）。</summary>
    public int MiniHeight { get; set; } = 225;

    /// <summary>
    /// 上次「保存视频」挑的目录（绝对路径）：对话框默认落在这里，省得每条都重新挑；
    /// 目录被删/挪走时退回系统「视频」目录。空串＝还没存过。
    /// 本机行为，不属于配置预设——切预设时由 <c>KeepInterfaceState</c> 保留当前值。
    /// </summary>
    public string DownloadFolder { get; set; } = string.Empty;

    /// <summary>
    /// 开启「保存收到的分享」的聊天清单（按会话）。开关在各聊天的「更多」面板里，
    /// 设置页的聊天选择列表维护这份清单；默认空，即所有聊天都不保存。
    /// </summary>
    public List<ShareAutoSaveChat> ShareAutoSaveIncomingChats { get; set; } = [];

    /// <summary>开启「保存发出的分享」的聊天清单（按会话）。默认空。</summary>
    public List<ShareAutoSaveChat> ShareAutoSaveOutgoingChats { get; set; } = [];

    /// <summary>自动保存用的画质档键（取值见 QualityTiers，默认 540P，省空间）。</summary>
    public string ShareAutoSaveQuality { get; set; } = "540";

    /// <summary>
    /// 自动保存根目录（绝对路径）。空串＝使用程序数据目录下的「分享」目录；
    /// 实际文件再按聊天名称与保存日期分入子目录。
    /// </summary>
    public string ShareAutoSaveFolder { get; set; } = string.Empty;

    /// <summary>弹幕开关：关掉就整层收起并清空。跨启动记住（用户 2026-10-13 点名要持久化）。</summary>
    public bool DanmakuOn { get; set; } = true;

    /// <summary>弹幕不透明度（百分比 0~100，面板给的是滑块值）。</summary>
    public int DanmakuOpacity { get; set; } = 80;

    /// <summary>弹幕显示区域：0/1/2 → 单行/两行/三行。</summary>
    public int DanmakuRows { get; set; } = 1;

    /// <summary>弹幕字体档：0/1/2 → 较小/适中/较大。</summary>
    public int DanmakuFont { get; set; } = 1;

    /// <summary>弹幕速度档：0/1/2 → 较慢/适中/较快。</summary>
    public int DanmakuSpeed { get; set; } = 1;

    /// <summary>
    /// 播放页背景板：视频黑边那圈铺什么底，取值见 <see cref="StageBackdrops.Choices"/> 的 Tag。
    /// 默认 <c>Window</c>＝什么都不铺、透出主窗那层桌面亚克力，也就是加这枚设置之前的样子。
    /// 消费方是 <c>Controls/StageBackdropLayer</c>（推荐 / 关注 / 朋友 / 分享四个播放页各摆一份），改它当场生效。
    /// </summary>
    public string StageBackdrop { get; set; } = StageBackdrops.DefaultTag;

    /// <summary>
    /// 「纯色」那一档用的颜色，形如 <c>#AARRGGBB</c>。只有 <see cref="StageBackdrops.CustomTag"/>
    /// 被选中时才起作用；用户没动过调色板就是默认的黑（也就是老的"纯黑"那一档）。
    /// </summary>
    public string StageBackdropColor { get; set; } = "#FF000000";

    /// <summary>
    /// 「图片」那一档用的图片（绝对路径）。空串＝还没选过，那一档显示成一块底、等用户去挑图。
    /// 只存路径不复制文件：用户挪走/删掉就当作没有，播放页回落到不铺底。
    /// </summary>
    public string StageBackdropImage { get; set; } = string.Empty;

    /// <summary>「图片」那一档的填充方式，取值见 <see cref="StageBackdrops.ImageFills"/>。</summary>
    public string StageBackdropImageMode { get; set; } = "Uniform";

    /// <summary>
    /// 播放页背景板的主题档（只影响背景板这一层，不动应用主题）：取值见 <see cref="AppThemes.AppDefaultChoices"/>，
    /// 默认 <c>Default</c>＝跟随应用。浅色/深色档给 <c>StageBackdropLayer</c> 设元素级 <c>RequestedTheme</c>，
    /// 让各档的官方 <c>ThemeResource</c> 画刷按对应明暗解析——背景板仍只用官方预设，不掺纯色。
    /// 档位是「跟随窗口」时没有画刷可解析，那一档改由兜底实底（同样是官方实底画刷）顶上。
    /// </summary>
    public string StageBackdropTheme { get; set; } = "Default";

    /// <summary>
    /// 播放页右侧那条 26 宽的带显示什么，取值见 <see cref="PlaylistEdgeModes.Choices"/> 的 Tag：
    /// <c>List</c>＝视频列表刻度条（默认，加这枚设置之前的样子）、<c>Buttons</c>＝上下按钮、<c>Off</c>＝关闭。
    /// 消费方是四个播放页的 <c>PlaylistSplit</c>：Pane 开合与两层内容的可见性都按它 x:Bind，改完立刻生效。
    /// </summary>
    public string PlaylistEdgeMode { get; set; } = PlaylistEdgeModes.DefaultTag;

    /// <summary>
    /// 磁盘缓存总开关：① 看过的视频分块落到本机（原生 256 MiB，MF 512 MiB）；
    /// ② 取回但没看过的新视频与评论首页落盘，供冷启动垫底/秒开评论。
    /// 关掉后这两类都不再读写磁盘，已有缓存留着不删。
    /// </summary>
    public bool VideoDiskCache { get; set; } = true;

    /// <summary>
    /// 清晰度档：分辨率数字（"2160" / "1440" / "1080" / "720" / "540"，见 <see cref="QualityTiers"/>）。
    /// 跟着一条条视频沿用；这条视频没有该档时按 <see cref="QualityFallback"/> 的方向挑最接近的一档
    /// （见 MfStageControl.PickKey）。旧档里的空串 / "max" 读盘时并到默认档、 "min" 并到最低档。
    /// </summary>
    public string QualityKey { get; set; } = string.Empty;

    /// <summary>
    /// 选中的画质这条视频没有时往哪边退：<c>Lower</c> = 取这条视频最低的一档（默认），
    /// <c>Higher</c> = 取最高的一档。取值见 <see cref="QualityFallbacks"/>；选中的档存在时不生效。
    /// </summary>
    public string QualityFallback { get; set; } = QualityFallbacks.DefaultTag;

    /// <summary>
    /// 解码使用的显卡：<c>Auto</c>（系统默认）或 DXGI 的 <c>vendor:device</c>
    /// （如 <c>10de:28a0</c>）。只影响自研 native 播放核的 D3D11VA 解码/渲染；
    /// 取值见 <see cref="DecodeGpuChoices"/>。修改后新打开的视频生效。
    /// </summary>
    public string DecodeGpu { get; set; } = DecodeGpuChoices.AutoTag;

    /// <summary>
    /// 要不要用显卡硬解视频（默认开）。
    /// 2026-12-08 起默认播放核是自研 native：D3D11VA 解码 + 自定义交换链，这一格对它不生效；
    /// 它只决定 native 初始化失败时 MF 回退链的渲染方式（系统 DXVA / 软解）。
    /// 启动时按这枚值定一次，运行期改开关会重开当前视频（设置卡已写明）。
    /// 旧键 <c>VideoDecoder</c>（Auto / 显卡 LUID / Software）已废弃，老配置里残留的这一格会被忽略。
    /// </summary>
    public bool UseHardwareDecoding { get; set; } = true;

    /// <summary>
    /// 自动去除视频内置黑边（默认开）：检测编码在画面里的纯黑边并设置 mpv 的 video-crop，
    /// 只改变显示、不重新编码；样本不足或结果像误判时保守放弃。设置卡可关。
    /// </summary>
    public bool AutoCropBlackBars { get; set; } = true;

    /// <summary>
    /// 黑边裁剪方案：<c>d3d11</c>（跨厂商 D3D11 max）或 <c>nvdec</c>（NVIDIA B2）。
    /// 只决定分析 worker；两套缓存文件和版本各自独立。取值见 <see cref="CropEngineChoices"/>。
    /// </summary>
    public string CropEngine { get; set; } = CropEngineChoices.DefaultTag;

    /// <summary>
    /// 黑边检测用的 GPU：<c>Auto</c> 或 DXGI 的 <c>vendor:device</c>（如
    /// <c>10de:28a0</c>）。只影响 D3D11 max worker 的计算适配器，不改变主播放的
    /// 解码/渲染 GPU；取值见 <see cref="CropGpuChoices"/>。
    /// </summary>
    public string CropGpu { get; set; } = CropGpuChoices.AutoTag;

    /// <summary>
    /// 视频超分档：<c>Off</c>（默认）/ <c>Auto</c> / <c>Shader</c> / <c>Nvidia</c>，
    /// 取值见 <see cref="VideoSuperResolutions"/>。只作用于播放页主舞台的 mpv 会话，预览卡/直播不挂。
    /// </summary>
    public string VideoSuperResolution { get; set; } = VideoSuperResolutions.DefaultTag;

    /// <summary>
    /// VSR 缩放倍率：Auto 跟随窗口稳定后的画口，1.5/2 固定；只对 VSR 生效。
    /// </summary>
    public string VideoSuperResolutionScale { get; set; } = VideoSuperResolutions.DefaultScaleTag;

    /// <summary>
    /// 评论面板开合：null = 用户还没手动开/关过，按各入口的默认（消息分享卡展开、其余收起）；
    /// true/false = 用户最后一次手动开/关，跨启动记住并覆盖入口默认。
    /// </summary>
    public bool? CommentsPaneOpen { get; set; }

    /// <summary>
    /// 表情面板平铺后最后停在哪个页签（用户 2026-10-29 点名：一级/二级并成一行，二级页签不再存在）。
    /// 取值就是屏上那五枚的名字：<c>Emoji</c> / <c>Recent</c> / <c>Favorite</c> / <c>Trending</c> / <c>Search</c>；
    /// 默认 <c>Emoji</c>＝首次打开亮在表情那一格。只由用户亲手点页签那一下写。
    /// </summary>
    public string PickerTab { get; set; } = "Emoji";

    /// <summary><b>旧结构留下的迁移口，别再往它写业务。</b>平铺之前页签收在两枚键上
    /// （<see cref="PickerTab"/> 只有 <c>Emoji</c>/<c>Sticker</c> 两值，二级另存这一枚）。
    /// 读进来时若 <c>PickerTab=="Sticker"</c> 就把它折成平铺后的那一格并清空；清空后
    /// <c>WhenWritingNull</c> 让它不再落盘——旧文件读一次就自己升级完，不用版本分支。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StickerPane { get; set; }

    /// <summary>页签记忆读成平铺后的那一格（Emoji / Recent / Favorite / Trending / Search）。
    /// 遇到平铺之前的旧格式（<see cref="PickerTab"/> 只认 Emoji/Sticker ＋ 二级 <see cref="StickerPane"/>）
    /// 就把两枚折成一枚，并<b>顺手清掉旧键</b>——清掉之后它不再落盘，旧文件读一次就自己升级完。
    /// 盘上的值认不出时一律回表情格。</summary>
    public string FlatPickerTab()
    {
        string page = PickerTab == "Sticker" ? StickerPane ?? "Trending" : PickerTab;
        StickerPane = null;

        return page switch
        {
            "Recent" or "Favorite" or "Trending" or "Search" => page,
            _ => "Emoji",
        };
    }

    /// <summary>
    /// 表情弹层内容区的高度（拖顶部那条白条定的）。默认 300 就是它一直以来的样子；
    /// 上下限在面板那头还要再按"输入框上沿到窗口顶"的可用空间夹一次，这里只挡脏值。
    /// </summary>
    public double PickerHeight { get; set; } = 300;

    /// <summary>表情弹层能拖到的最矮：再矮，表情网格两行都放不下，白条会顶到页签。</summary>
    public const double PickerMinHeight = 200;

    /// <summary>表情弹层能拖到的最高。<b>就这一道固定上限</b>，不再和窗口可用高度取小
    /// （用户 2026-10-28 点名：最大高度改固定值、小一点；原来那两道夹子里的"实时可用空间"已去掉）。</summary>
    public const double PickerMaxHeight = 400;

    /// <summary>
    /// 视频评论区那枚表情面板最后停在哪个页签：Emoji / Recent / Favorite / Trending / Search。
    /// 与 <see cref="PickerTab"/> 同形同默认，但<b>各记各的</b>——两边共用一枚键会出现
    /// 「在视频页点了收藏、回私信开面板也跳到收藏」那种互相顶（用户 2026-10-29 点名同步形态时的边界）。
    /// </summary>
    public string CommentPickerTab { get; set; } = "Emoji";

    /// <summary>评论区表情面板内容区高度（拖顶部白条定的），上下限沿用 <see cref="PickerMinHeight"/>/<see cref="PickerMaxHeight"/>。</summary>
    public double CommentPickerHeight { get; set; } = 300;

    /// <summary>
    /// AI 抖音输入框里回车怎么用：true = Enter 发送、Shift+Enter 换行（默认，聊天软件那一套）；
    /// false = Enter 换行、Ctrl+Enter 发送（要写多行问题的人用）。界面上那枚下拉直接改它，跨启动记住。
    /// </summary>
    public bool AiEnterSends { get; set; } = true;

    /// <summary>
    /// AI 抖音那条会话侧栏开不开：true = 开（默认，历史列表一进来就在眼前），false = 收起，跨启动记住。
    /// 只有用户亲手点那枚展开/收起钮才写——进页时按存着的值摆位是读，不算表态。
    /// </summary>
    public bool AiPaneOpen { get; set; } = true;

    /// <summary>MCP 总开关：关掉后 AI 客户端拉起的 MCP 会直接退出；客户端里已有的配置不删。</summary>
    public bool McpEnabled { get; set; } = true;

    /// <summary>MCP 无 GUI 后端会话使用的内容插件 id；空串=默认第一个可用插件。</summary>
    public string McpPluginId { get; set; } = "";

    /// <summary>
    /// 快捷键改键账：动作 Tag（见 <see cref="ShortcutActions"/>）→ 新键，<b>只存与官网默认不同的那几条</b>。
    /// 空字典＝整张表照官网默认走，这样以后默认键调整了老配置不会被钉在旧值上。
    /// 官网钉死的那四枚（音量/上下翻页/快进快退/暂停）不进这本账。
    /// </summary>
    public Dictionary<string, string> ShortcutKeys { get; set; } = [];

    /// <summary>
    /// 是否检测系统级全局快捷键被别的程序占用：启动时注册失败就弹一次冲突提示，并把原因挂到设置页那几行。
    /// 关掉后不再检测占用情况（热键照常注册，只是不提示）；启动弹窗上的「不再检测」勾的就是这一枚。
    /// </summary>
    public bool HotkeyConflictDetection { get; set; } = true;

    /// <summary>
    /// 手柄改键账：动作 Tag（见 <see cref="GamepadActions"/>）→ <see cref="GamepadButton"/> 的名字
    /// （<c>"A"</c>、<c>"DPadUp"</c>…），<b>只存与默认表不同的那几条</b>。
    /// 空字典＝整张表照默认走，以后默认映射调整了老配置不会被钉在旧值上。
    /// </summary>
    public Dictionary<string, string> GamepadButtons { get; set; } = [];

    /// <summary>手柄震动反馈：开着时按下动作会给一发短震动（力度按动作分档）。</summary>
    public bool GamepadRumble { get; set; } = true;

    /// <summary>
    /// 网络代理总开关。只影响本程序，不改系统代理；改动需重启才生效（连接与浏览器内核在启动时建立）。
    /// 本机行为，不属于配置预设——切预设时由 KeepInterfaceState 保留当前值。
    /// </summary>
    public bool ProxyEnabled { get; set; }

    /// <summary>代理主机（不含 scheme 与端口）。空串＝没配。</summary>
    public string ProxyHost { get; set; } = string.Empty;

    /// <summary>代理端口。0＝没配。</summary>
    public int ProxyPort { get; set; }

    /// <summary>
    /// 走代理的范畴，取值见 <c>ProxyConfig</c> 的 Scope* 常量。
    /// 出厂勾接口/媒体/推送，不勾登录验证页（出口 IP 变动容易触发风控）。
    /// 本机行为，切预设时保留。
    /// </summary>
    public List<string> ProxyScopes { get; set; } = ["api", "media", "push"];

    /// <summary>
    /// 关闭本程序的 IPv6：.NET 侧的 socket 只解析/连接 IPv4 地址，避开 IPv6 不通时的长时间等待。
    /// 只作用于进程内的接口请求、媒体缓存与消息推送；登录验证页（WebView2）与播放器内核取流不受影响。
    /// 本机行为，切预设时保留；必须重启生效（Socket 在首次创建时只读一次这个开关）。
    /// </summary>
    public bool DisableIPv6 { get; set; }
}

/// <summary>
/// 分享自动保存清单里的一项：只记会话身份与显示名快照。显示时优先用当前会话列表里的
/// 名称与头像，取不到再退回这里的标题快照，离线或会话不在列表里也能认出是哪位聊天。
/// </summary>
public sealed class ShareAutoSaveChat
{
    public string Id { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    /// <summary>会话类型（1 单聊、2 群聊），与 <c>ImConversation.Type</c> 同口径。</summary>
    public int Type { get; set; }
}
