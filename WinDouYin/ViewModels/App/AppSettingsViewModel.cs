
using WinDouYin.Contracts;
using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;
using CommunityToolkit.Mvvm.ComponentModel;
using WinDouYin.Models;
using WinDouYin.Service;
using WinDouYin.Controls;

namespace WinDouYin.ViewModels;

/// <summary>程序级设置：启动页面。</summary>
public partial class AppSettingsViewModel : ObservableObject
{
    /// <summary>
    /// 系统真实明暗（标题区「跟随系统」档用）。Windows 档来自 SystemThemeService；
    /// Uno 档那支 Current 恒 null，回落应用实际生效的那一档——与这档改动前的行为一致。
    /// </summary>
    private ElementTheme SystemTheme =>
        SystemThemeService.Current ?? AppThemes.ToElementTheme(EffectiveTheme);

    /// <summary>系统明暗一变，跟随档的标题区就要跟着翻：让绑定重读 ResolvedVideoTitleTheme。</summary>
    public AppSettingsViewModel()
    {
        SystemThemeService.Changed += () =>
        {
            OnPropertyChanged(nameof(ResolvedVideoTitleTheme));
            OnPropertyChanged(nameof(IsStageBackdropLight));   // 跟随系统档：系统翻明暗，背景板明暗也跟着翻
        };
    }

    /// <summary>
    /// 下拉数据源：<see cref="AppPages.StartupChoices"/> 仍是唯一事实源，这里只把它灌成
    /// <see cref="ObservableCollection{T}"/>——XAML 的 <c>ItemsSource</c> 过 WinRT 向量那道口只认这一种，
    /// 交 <c>IReadOnlyList</c>/数组会在 x:Bind 设源当场抛（点开设置就断在 <c>Debugger.Break()</c>、
    /// 报 "Value does not fall within the expected range."；exception.log 里 2026-10-19 20:16 那条
    /// <c>IItemsControlMethods.set_ItemsSource → SettingsPage_obj1_Bindings.Update_ViewModel_AppSettingsVM</c>
    /// 就是它，热力图那台 <c>ItemsRepeater</c> 是同一家族，见 <see cref="UsageHeatmapViewModel.Days"/>）。
    /// 候选项运行期不变，一次灌好即可。
    /// </summary>
    public ObservableCollection<AppPage> StartupPageOptions { get; } = [.. AppPages.StartupChoices];

    /// <summary>启动页面 Tag，取值见 <see cref="AppPages.StartupChoices"/>。默认进推荐流。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedStartupPage))]
    public partial string StartupPage { get; set; } = "ForYou";

    /// <summary>
    /// 下拉框那格实际选中的页面对象：读走 <see cref="AppPages.Find"/>，写回落到 <see cref="StartupPage"/>
    /// （落盘的仍是那个 Tag 字符串，口径没变）。AOT 收口时用它替掉 ComboBox 的
    /// DisplayMemberPath/SelectedValuePath 反射路径——那两条在裁剪后不保证还能解析。
    /// </summary>
    public AppPage SelectedStartupPage
    {
        get => AppPages.Find(StartupPage) ?? AppPages.StartupChoices[0];
        set => StartupPage = value.Tag;
    }

    /// <summary>
    /// 「应用主题」下拉数据源：同样是 <see cref="ObservableCollection{T}"/>（WinRT 向量那道口只认这一种，
    /// 理由与 <see cref="StartupPageOptions"/> 同一条）。候选项运行期不变，一次灌好。
    /// </summary>
    public ObservableCollection<AppTheme> ThemeOptions { get; } = [.. AppThemes.Choices];

    /// <summary>展开区「应用默认主题」下拉：跟随系统/浅色/深色，不含「自定义」（卡面已是自定义）。</summary>
    public ObservableCollection<AppTheme> AppDefaultThemeOptions { get; } = [.. AppThemes.AppDefaultChoices];

    /// <summary>
    /// 展开区「应用默认主题」下拉的选中项：绑自己的一份落盘值 <see cref="AppDefaultTheme"/>，
    /// 与卡面的 <see cref="Theme"/> 完全独立——子级选浅色/深色只换实际配色，
    /// 不会把卡面从「自定义」打回具体档、更不会把 Expander 收回去。
    /// </summary>
    public AppTheme SelectedAppDefaultTheme
    {
        get => AppThemes.Find(AppDefaultTheme);
        set
        {
            if (value is { } chosen)
            {
                AppDefaultTheme = chosen.Tag;
            }
        }
    }

    /// <summary>「自定义」档下真正生效的配色档（跟随系统/浅色/深色）；取值同 <see cref="AppThemes.AppDefaultChoices"/>。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedAppDefaultTheme))]
    [NotifyPropertyChangedFor(nameof(EffectiveTheme))]
    [NotifyPropertyChangedFor(nameof(IsStageBackdropLight))]
    public partial string AppDefaultTheme { get; set; } = "Default";

    /// <summary>
    /// 真正拿去换肤的那一档：非自定义档就是 <see cref="Theme"/> 本身；
    /// 自定义档则是展开区选的 <see cref="AppDefaultTheme"/>。换肤、落盘读盘、标题区解析都认这一枚。
    /// </summary>
    public string EffectiveTheme => Theme == AppThemes.CustomTag ? AppDefaultTheme : Theme;

    /// <summary>应用主题：Default/Light/Dark/Custom，取值见 <see cref="AppThemes.Choices"/>；初值跟模型默认档（深色）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedTheme))]
    [NotifyPropertyChangedFor(nameof(SelectedThemeExpander))]
    [NotifyPropertyChangedFor(nameof(EffectiveTheme))]
    [NotifyPropertyChangedFor(nameof(IsCustomTheme))]
    [NotifyPropertyChangedFor(nameof(ResolvedVideoTitleTheme))]
    [NotifyPropertyChangedFor(nameof(EffectiveStageBackdropTheme))]
    [NotifyPropertyChangedFor(nameof(IsStageBackdropLight))]
    public partial string Theme { get; set; } = AppSettings.DefaultTheme;

    /// <summary>主题档一改就落一行日志：出问题时能分清是「没写回」还是「写回又被打回」。</summary>
    partial void OnThemeChanged(string value)
    {
        App.Log("Theme 变更 → " + value);
        SyncCustomBackdropSheet();   // 父级切浅/深时，纯色背景板也得让位
    }

    /// <summary>
    /// 从具体档切到「自定义」时，让子级先继承切换前那一档：
    /// 否则整窗会先跳到系统配色，用户还得去展开区再选一次。
    /// 只在子级还是「跟随系统」（没被主动设过）时继承，别把用户上次在自定义里的选择冲掉。
    /// 在赋值前动手（Theme 还是旧值），两次通知算出来的 EffectiveTheme 是同一档，不会闪。
    /// </summary>
    partial void OnThemeChanging(string oldValue, string newValue)
    {
        if (newValue == AppThemes.CustomTag
            && oldValue is not (null or "") and not AppThemes.CustomTag
            && AppDefaultTheme == "Default")
        {
            AppDefaultTheme = oldValue;
        }
    }

    /// <summary>当前是不是「自定义」档：主题卡据此切换普通卡 / 可展开卡。</summary>
    public bool IsCustomTheme => Theme == AppThemes.CustomTag;

    /// <summary>视频播放页左下角标题区主题的三档候选：跟随应用 / 浅色 / 深色。</summary>
    public ObservableCollection<AppTheme> VideoTitleThemeOptions { get; } = [.. VideoTitleThemes.Choices];

    /// <summary>标题区主题：Dark/Light/FollowApp，取值见 <see cref="VideoTitleThemes.Choices"/>。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedVideoTitleTheme))]
    [NotifyPropertyChangedFor(nameof(ResolvedVideoTitleTheme))]
    public partial string VideoTitleTheme { get; set; } = VideoTitleThemes.FollowAppTag;

    /// <summary>标题区下拉那格实际选中的对象：落盘仍是 Tag 字符串。</summary>
    public AppTheme SelectedVideoTitleTheme
    {
        get => VideoTitleThemes.Find(VideoTitleTheme);
        set => VideoTitleTheme = value.Tag;
    }

    /// <summary>
    /// 标题区最终要用的元素级主题。**父级优先**（2026-11-19 用户拍板）：
    /// 父级「应用主题」不是「自定义」时，一律照父级——浅色/深色直接搬，跟随系统取系统真实明暗；
    /// 展开区那枚 <see cref="VideoTitleTheme"/> 只在父级选「自定义」时才轮得到它说话。
    /// MfStageControl 把这一枚喂给 VideoInfoControl.ForcedTheme。
    /// </summary>
    public ElementTheme ResolvedVideoTitleTheme =>
        Theme switch
        {
            AppThemes.CustomTag => VideoTitleThemes.Resolve(VideoTitleTheme, SystemTheme),
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => SystemTheme,   // 跟随系统：系统真实明暗（Uno 拿不到时回落应用当前档）
        };

    /// <summary>卡面下拉（普通卡）实际选中的主题对象：读按 <see cref="AppThemes.Find"/>，写回落成 <see cref="Theme"/>
    /// 那枚 Tag 字符串（落盘口径不变，也避开 ComboBox 的 SelectedValuePath 反射路径）。</summary>
    public AppTheme SelectedTheme
    {
        get => AppThemes.Find(Theme);
        set
        {
            if (value is { } chosen)
            {
                Theme = chosen.Tag;
            }
        }
    }

    /// <summary>
    /// 展开卡卡面下拉的选中项：和 <see cref="SelectedTheme"/> 是同一个 Theme 的镜像，故意分成两个属性。
    /// 两张卡各有一枚 ComboBox，若都 TwoWay 绑同一个属性，其中一枚随卡折叠时会对不上集合、
    /// 把 SelectedItem 清空再回写，把用户刚选的档打掉（之前选「自定义」展不开就是这么坏的）。
    /// 各绑各的，坏也只坏在自己那一支，且有 null 保护。
    /// </summary>
    public AppTheme? SelectedThemeExpander
    {
        get => AppThemes.Find(Theme);
        set
        {
            if (value is { } chosen)
            {
                Theme = chosen.Tag;
            }
        }
    }

    // ==== 主题色（强调色，设置页「程序」那一档）====

    /// <summary>
    /// 卡面那枚色块：跟随系统时显示系统真正在用的强调色，自选时显示调色板那枚。
    /// 直接改它的 <c>Color</c> 而不是每次换新对象，绑定那边不用跟着重认。
    /// </summary>
    private readonly SolidColorBrush _accentSwatch = new(AppAccents.DefaultColor);

    /// <summary>装载时把「一动颜色就离开跟随系统」那条联动压住（两枚是一起灌进去的）。</summary>
    private bool _loadingAccent;

    /// <summary>
    /// 主题色是否跟随系统：true（默认）＝用 Windows 强调色；false＝用 <see cref="AccentColor"/>。
    /// 亮/暗主题与它互不相干，四种组合都成立。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccentTag))]
    [NotifyPropertyChangedFor(nameof(AccentDisplayName))]
    public partial bool AccentFollowSystem { get; set; } = true;

    /// <summary>自选强调色：TwoWay 直连 <c>ColorPicker.Color</c>，落盘由 <see cref="SaveTo"/> 转成十六进制。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccentTag))]
    [NotifyPropertyChangedFor(nameof(AccentDisplayName))]
    public partial Color AccentColor { get; set; } = AppAccents.DefaultColor;

    /// <summary>真正拿去装资源的那一枚：跟随系统回 <see cref="AppAccents.FollowSystemTag"/>，否则是十六进制文本。</summary>
    public string AccentTag =>
        AccentFollowSystem ? AppAccents.FollowSystemTag : AppAccents.ToHex(AccentColor);

    /// <summary>卡面右侧的说明文字：跟随系统就写「跟随系统」，自选就亮色值。</summary>
    public string AccentDisplayName =>
        AccentFollowSystem ? Strings.Get("Settings_ThemeAccentFollow") : AppAccents.ToHex(AccentColor);

    /// <summary>卡面那枚色块（给 <c>Border.Background</c>）。</summary>
    public SolidColorBrush AccentPreviewBrush => _accentSwatch;

    partial void OnAccentColorChanged(Color value)
    {
        _accentSwatch.Color = value;

        // 用户一动调色板就离开「跟随系统」：否则拖了没反应（装资源的那枚 Tag 还是 Default）
        if (!_loadingAccent && AccentFollowSystem)
        {
            AccentFollowSystem = false;
        }
    }

    /// <summary>拨回「跟随系统」时色块要换成系统强调色（自选档则回调色板那枚）。</summary>
    partial void OnAccentFollowSystemChanged(bool value) =>
        _accentSwatch.Color = value ? AppAccents.SystemAccentOrDefault() : AccentColor;

    // ==== 托盘与开机自启（设置页「程序」那一档）====

    /// <summary>
    /// 常驻托盘：亮着时通知区挂图标、关主窗先弹三选确认；关掉撤图标、X 直接退出。
    /// 变更当场生效（<see cref="TrayIcon.SetEnabled"/>），落盘仍走外层那套 500ms 防抖。
    /// </summary>
    [ObservableProperty]
    public partial bool TrayEnabled { get; set; } = true;

    /// <summary>
    /// 桌面消息通知总闸：关掉之后私信与互动消息都不再往 Windows 通知中心弹。
    /// 通知服务跑在后台线程，读的是 <see cref="NotificationState"/> 里那枚无锁字段，
    /// 变更当场同步过去，不必等落盘。
    /// </summary>
    [ObservableProperty]
    public partial bool MessageNotificationEnabled { get; set; } = true;

    /// <summary>「关闭窗口时」下拉数据源：与 StartupPageOptions 同一口径（WinRT 向量只认 ObservableCollection）。</summary>
    public ObservableCollection<CloseActionOption> CloseActionOptions { get; } = [.. CloseActions.Choices];

    /// <summary>
    /// 点 X 时的默认动作（Ask / Tray / Exit，见 <see cref="CloseActions"/>）。关窗确认框勾了
    /// 「记住此选项」就写这一枚；下次 <c>AppWindow.Closing</c> 直接照办，不再弹框。
    /// 与 TrayEnabled 一样是本机行为，不进配置预设。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedCloseAction))]
    public partial string CloseAction { get; set; } = CloseActions.AskTag;

    /// <summary>下拉实际选中的那一行：读写都收在字符串 Tag 上，落盘不存对象。</summary>
    public CloseActionOption SelectedCloseAction
    {
        get => CloseActions.Find(CloseAction);
        set => CloseAction = value.Tag;
    }

    /// <summary>装载/回弹这两拍只灌值不写注册表，免得读个设置就把 Run 项动了。</summary>
    private bool _suppressAutoStartApply;

    /// <summary>
    /// 开机自启：<b>以注册表 Run 项为唯一事实源</b>，不进 settings.json、不进配置预设。
    /// 自启实例带 <c>--tray</c>，由 App.OnLaunched 决定那一程只留托盘。
    /// </summary>
    [ObservableProperty]
    public partial bool AutoStartEnabled { get; set; }

    partial void OnTrayEnabledChanged(bool value) => TrayIcon.SetEnabled(value);

    partial void OnMessageNotificationEnabledChanged(bool value) => NotificationState.Enabled = value;

    // ==== 消息（设置页「消息」那一档）====
    // 四枚都是本机行为，不进配置预设；改动当场生效，落盘仍走外层那套 500ms 防抖。

    /// <summary>发送键下拉数据源（<see cref="ObservableCollection{T}"/> 的理由同启动页面那条）。</summary>
    public ObservableCollection<MessageSendKeyOption> MessageSendKeyOptions { get; } = [.. MessageSendKeys.Choices];

    /// <summary>发送键 Tag，见 <see cref="MessageSendKeys"/>。默认 Enter（与加这枚设置之前一致）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedMessageSendKey))]
    public partial string MessageSendKey { get; set; } = WinDouYin.MessageSendKeys.EnterTag;

    /// <summary>下拉那格实际选中的对象；写回落成 Tag 字符串（AOT 下不走 SelectedValuePath 反射）。</summary>
    public MessageSendKeyOption SelectedMessageSendKey
    {
        get => WinDouYin.MessageSendKeys.Find(MessageSendKey);
        set => MessageSendKey = value.Tag;
    }

    /// <summary>
    /// 打开会话时替用户上报已读。关掉之后本地红点照抹，只是不把读指针推给服务端——
    /// 适合"点开看一眼、不想让对方看到已读"。手工点「标记已读」之类的入口仍会照常上报。
    /// </summary>
    [ObservableProperty]
    public partial bool MessageAutoMarkRead { get; set; } = true;

    /// <summary>会话内历史搜索条数下拉数据源。</summary>
    public ObservableCollection<MessageHistoryLimitOption> MessageHistoryLimitOptions { get; } = [.. MessageHistoryLimits.Choices];

    /// <summary>历史搜索条数 Tag，见 <see cref="MessageHistoryLimits"/>（50/100/200）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedMessageHistoryLimit))]
    public partial string MessageHistoryLimit { get; set; } = MessageHistoryLimits.NormalTag;

    /// <summary>下拉那格实际选中的对象。</summary>
    public MessageHistoryLimitOption SelectedMessageHistoryLimit
    {
        get => MessageHistoryLimits.Find(MessageHistoryLimit);
        set => MessageHistoryLimit = value.Tag;
    }

    /// <summary>系统通知里是否带消息内容（关掉只显示「新私信」，不露头像与图片）。</summary>
    [ObservableProperty]
    public partial bool MessageNotificationPreview { get; set; } = true;

    /// <summary>
    /// 本地保存聊天记录：关掉之后影子库不再写入新的消息（已存的不删，历史搜索只能搜到之前那一批）。
    /// 变更当场同步到 <see cref="ImMessageStore.StoreEnabled"/>——那一头是 Core 的静态闸，
    /// 每发写入都要读，不能等落盘。装载时也要显式对一次（值没变就不会抬变更钩子）。
    /// </summary>
    [ObservableProperty]
    public partial bool MessageLocalHistory { get; set; } = true;

    partial void OnMessageLocalHistoryChanged(bool value) => ImMessageStore.StoreEnabled = value;

    partial void OnAutoStartEnabledChanged(bool value)
    {
        if (_suppressAutoStartApply || StartupRegistration.SetEnabled(value))
        {
            return;
        }

        // 写 Run 项被拦（权限/策略/安全软件）：开关回弹到真实状态，别让界面撒谎
        App.Log("autostart: 设置未落地，开关回弹");
        _suppressAutoStartApply = true;
        AutoStartEnabled = !value;
        _suppressAutoStartApply = false;
    }

    // ==== 页面行为（设置页「页面」那一档）====

    /// <summary>切页动画：整窗主 Frame 那套官方页转场开不开。改它当场生效，消费方见 MainWindow.ApplyPageTransitions。</summary>
    [ObservableProperty]
    public partial bool PageTransitions { get; set; } = true;

    /// <summary>
    /// 页面缓存：精选/直播/短剧三页各自的分类账在切走之后留不留。关＝上限收到一本，
    /// 切走再回来重新取（精选那一发实测 3MB、三四秒，还要排 900ms 的取数节拍）。
    /// 消费方是 <see cref="PageCachePolicy.MaxLedgers"/>，三个 VM 在开新账那一刻按它挤掉最旧的几本。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPageCacheSizeEnabled))]
    public partial bool PageCache { get; set; } = true;

    /// <summary>缓存关掉时「大小」那一档不起作用，下拉跟着灰掉——XAML 里不写多值判断，绑这一枚计算属性。</summary>
    public bool IsPageCacheSizeEnabled => PageCache;

    /// <summary>「页面缓存大小」下拉数据源：灌成 <see cref="ObservableCollection{T}"/> 的理由与 <see cref="ThemeOptions"/> 同一条。</summary>
    public ObservableCollection<PageCacheSize> PageCacheSizeOptions { get; } = [.. PageCacheSizes.Choices];

    /// <summary>当前那一档（对象口径照 <see cref="SelectedTheme"/>：落盘的仍是 Tag 字符串）。</summary>
    [ObservableProperty]
    public partial PageCacheSize SelectedPageCacheSize { get; set; } = PageCacheSizes.Find("All");

    // ==== 内存（治理器档位 + 候场预载）====

    /// <summary>「内存占用」下拉数据源：省内存 / 均衡 / 宽松。</summary>
    public ObservableCollection<MemoryTier> MemoryTierOptions { get; } = [.. MemoryTiers.Choices];

    /// <summary>当前档位。改这一项会当场重配治理器（预算 + 页面池 CacheSize），下次启动也照它读。</summary>
    [ObservableProperty]
    public partial MemoryTier SelectedMemoryTier { get; set; } = MemoryTiers.Find("balanced");

    /// <summary>候场预加载：关掉就没有第二条解码管线，代价是换台多一次约 700ms 的装载。</summary>
    [ObservableProperty]
    public partial bool StandbyPreload { get; set; } = true;

    [ObservableProperty]
    public partial bool HighPerformancePlayback { get; set; }

#if !HAS_UNO
    partial void OnHighPerformancePlaybackChanged(bool value)
    {
        if (NativeStageBackend.Enabled)
            NativePlayerApi.wdy_player_set_high_performance(value ? 1 : 0);
    }
#endif

    partial void OnSelectedMemoryTierChanged(MemoryTier value) => MemoryHost.ApplyFromSettings();

    // ==== 页面预读取（一级页面 → 二级页的勾选树）====

    /// <summary>勾上的键集合就是事实源；勾选树上的叶子只是它的一副面孔，而那副面孔要等设置页真打开才搭起来。</summary>
    private readonly List<string> _prefetchKeys = ["Featured/all"];

    private bool _applyingPrefetchKeys;
    private PrefetchGroupViewModel? _featuredPrefetch;
    private PrefetchGroupViewModel? _livePrefetch;
    private PrefetchGroupViewModel? _seriesPrefetch;

    /// <summary>预取驱动（<see cref="PagePrefetch"/>）读这一串键；勾选树建没建都不影响它。</summary>
    public IReadOnlyList<string> PrefetchKeys => _prefetchKeys;

    /// <summary>精选那一组（17 类）。第一次被绑定问到才把叶子搭起来——搭叶子要解 resw，不能发生在主窗之前。</summary>
    public PrefetchGroupViewModel FeaturedPrefetch => _featuredPrefetch ??= BuildPrefetchGroup("Featured");

    /// <summary>直播那一组（9 类）。</summary>
    public PrefetchGroupViewModel LivePrefetch => _livePrefetch ??= BuildPrefetchGroup("Live");

    /// <summary>短剧那一组（21 类）。</summary>
    public PrefetchGroupViewModel SeriesPrefetch => _seriesPrefetch ??= BuildPrefetchGroup("Series");

    /// <summary>已选几项（"已选 12 项"）：叶子每动一次报一次，卡片下面那行小字绑它。</summary>
    public string PrefetchCountText =>
        string.Format(Strings.Get("Settings_PrefetchCount_Format"), _prefetchKeys.Count);

    private PrefetchGroupViewModel BuildPrefetchGroup(string pageTag)
    {
        var group = new PrefetchGroupViewModel(
            Strings.Get("Nav_" + pageTag),
            PagePrefetch.KeyOrder
                .Where(key => key.StartsWith(pageTag + "/", StringComparison.Ordinal))
                .Select(key => new PrefetchItemViewModel(key, PagePrefetch.LabelOf(key), OnPrefetchItemChecked)));

        ApplyGroup(group);
        return group;
    }

    private void OnPrefetchItemChecked(string key, bool checkedNow)
    {
        if (_applyingPrefetchKeys)
        {
            // 整盘回写（装载、重置、刚搭好那一下）：键集合本身就是事实源，别让叶子反过来改它
            return;
        }

        if (checkedNow)
        {
            if (!_prefetchKeys.Contains(key))
            {
                _prefetchKeys.Add(key);
            }
        }
        else
        {
            _prefetchKeys.Remove(key);
        }

        OnPropertyChanged(nameof(PrefetchKeys));
        OnPropertyChanged(nameof(PrefetchCountText));

        // 勾完就开始补，不用等下次启动；已经有一轮在跑就记成"跑完再补一轮"（见 PagePrefetch.RunAfter）
        PagePrefetch.RunAfter(TimeSpan.FromSeconds(1));
    }

    private void ApplyGroup(PrefetchGroupViewModel group)
    {
        _applyingPrefetchKeys = true;
        group.Apply(key => _prefetchKeys.Contains(key));
        _applyingPrefetchKeys = false;
    }

    /// <summary>从盘上认领键集合；已经搭出来的三组叶子跟着重刷一遍（没搭的下次搭时自然照着新键来）。</summary>
    private void ApplyPrefetchKeys(IEnumerable<string>? keys)
    {
        _prefetchKeys.Clear();
        foreach (string key in keys ?? [])
        {
            if (key.Length > 0 && !_prefetchKeys.Contains(key))
            {
                _prefetchKeys.Add(key);
            }
        }

        _applyingPrefetchKeys = true;
        _featuredPrefetch?.Apply(key => _prefetchKeys.Contains(key));
        _livePrefetch?.Apply(key => _prefetchKeys.Contains(key));
        _seriesPrefetch?.Apply(key => _prefetchKeys.Contains(key));
        _applyingPrefetchKeys = false;

        OnPropertyChanged(nameof(PrefetchKeys));
        OnPropertyChanged(nameof(PrefetchCountText));
    }

    /// <summary>落盘口径：照 <see cref="PagePrefetch.KeyOrder"/> 排一遍，settings.json 里才不会每存一次换个序。</summary>
    private List<string> OrderedPrefetchKeys()
    {
        List<string> ordered = [.. PagePrefetch.KeyOrder.Where(_prefetchKeys.Contains)];

        // 表里还没有的键（手改的 json、或者以后加了分类而盘上是旧值）留着，别悄悄丢掉
        ordered.AddRange(_prefetchKeys.Where(key => !PagePrefetch.KeyOrder.Contains(key)));
        return ordered;
    }

    // ── 统一音量（设置 → 播放与缓存）：总开关 / 总音量 / 视频、直播、音乐三路各自的开关与音量 ──
    // 生效口径：某一路真正出声 = 总开关 × 总音量 × 该路开关 × 该路音量，四枚连乘（0~1 系数）。
    // 各播放器页面上的音量条读写的是"该路音量"那一枚；总闸那三枚只在设置页出现。
    // 联动（VolumeLinked，默认开）：任意一处调音量三路一起跟——扇出集中在下面三枚变更钩子里做，
    // 页面的提交代码（写自己那路）一行不用改；关掉后各写各的，互不牵连。副开关不参与联动。

    /// <summary>声音总开关：关了之后所有出声的地方一律静音（播放与缓存页的总闸）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MasterFactor), nameof(VideoOutFactor), nameof(LiveOutFactor), nameof(MusicOutFactor),
        nameof(VideoOutOn), nameof(LiveOutOn), nameof(MusicOutOn), nameof(VideoFactor), nameof(LiveFactor), nameof(MusicFactor))]
    public partial bool SoundOn { get; set; } = true;

    /// <summary>总音量（0~100）：乘在各路音量前面的那一枚总旋钮。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MasterFactor), nameof(VideoOutFactor), nameof(LiveOutFactor), nameof(MusicOutFactor),
        nameof(VideoOutOn), nameof(LiveOutOn), nameof(MusicOutOn), nameof(VideoFactor), nameof(LiveFactor), nameof(MusicFactor))]
    public partial int MasterVolume { get; set; } = 100;

    /// <summary>视频副开关：只管视频与图文 BGM 那一路。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VideoOutFactor), nameof(VideoOutOn), nameof(VideoFactor))]
    public partial bool VideoSoundOn { get; set; } = true;

    /// <summary>
    /// 视频音量（0~100）。视频页与音量条读写的就是它（MfStageControl.Volume DP 双向绑这一枚），
    /// 总闸三枚另算——见 <see cref="VideoOutFactor"/>。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VideoFactor), nameof(VideoVolumeText))]
    public partial int VideoVolume { get; set; } = 100;

    /// <summary>直播副开关：只管直播观看页那一路。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveOutFactor), nameof(LiveOutOn), nameof(LiveFactor))]
    public partial bool LiveSoundOn { get; set; } = true;

    /// <summary>直播音量（0~100）。直播间那条音量条读写的就是它。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveFactor), nameof(LiveVolumeText))]
    public partial int LiveVolume { get; set; } = 100;

    /// <summary>音乐副开关：只管音乐页播放与收藏/主页音乐卡展开试听这一路。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MusicOutFactor), nameof(MusicOutOn), nameof(MusicFactor))]
    public partial bool MusicSoundOn { get; set; } = true;

    /// <summary>音乐音量（0~100）。音乐页与音乐卡上没有音量条，只在这枚卡上改。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MusicFactor))]
    public partial int MusicVolume { get; set; } = 100;

    /// <summary>
    /// 视频卡片悬停预览（精选页扩展卡片右下角那枚）的声音开关：只切预览出不出声，
    /// <b>不写</b> <see cref="VideoVolume"/>——播放页的音量条/静音钮不被它牵动。
    /// 预览出声时的音量大小仍跟视频那路（<see cref="VideoFactor"/>，播放页调音量卡片跟着变）。
    /// </summary>
    [ObservableProperty]
    public partial bool VideoPreviewSoundOn { get; set; }

    /// <summary>直播卡片悬停预览（直播页扩展卡片右下角那枚）的声音开关：只切预览出不出声，
    /// 不写 <see cref="LiveVolume"/>，直播间那边不被牵动。口径同上。</summary>
    [ObservableProperty]
    public partial bool LivePreviewSoundOn { get; set; }

    /// <summary>
    /// 统一音量：开着时任意一处调音量三路一起跟（扇出见 <see cref="FollowVolume"/>），
    /// 关掉后各路用各的。重新打开时不强并三路的现值——从下一次调整起恢复跟随，不覆写用户已调开的数。
    /// </summary>
    [ObservableProperty]
    public partial bool VolumeLinked { get; set; } = true;

    /// <summary>联动扇出的重入闸：LoadFrom 成批灌值与扇出写回另两路时抬起。</summary>
    private bool _suppressVolumeLink;

    partial void OnVideoVolumeChanged(int value) => FollowVolume(value, nameof(VideoVolume));

    partial void OnLiveVolumeChanged(int value) => FollowVolume(value, nameof(LiveVolume));

    partial void OnMusicVolumeChanged(int value) => FollowVolume(value, nameof(MusicVolume));

    /// <summary>统一音量开着：把这一发扇给另两路（写自己的那发被重入闸挡住不会递归）。
    /// 关掉则各写各的。这样页面的提交点、设置页滑块、静音图标、滚轮全链路自动跟随，不用各自改。</summary>
    private void FollowVolume(int value, string source)
    {
        if (_suppressVolumeLink || !VolumeLinked)
        {
            return;
        }

        _suppressVolumeLink = true;
        if (source != nameof(VideoVolume)) VideoVolume = value;
        if (source != nameof(LiveVolume)) LiveVolume = value;
        if (source != nameof(MusicVolume)) MusicVolume = value;
        _suppressVolumeLink = false;
    }

    /// <summary>总闸系数（0~1）：总开关 × 总音量。所有出声的路都乘在它后面。</summary>
    public double MasterFactor => SoundOn ? Math.Clamp(MasterVolume, 0, 100) / 100.0 : 0.0;

    /// <summary>视频那路的总闸门（0~1）：总闸 × 视频副开关，<b>不含</b>该路自己的音量滑块。</summary>
    public double VideoOutFactor => MasterFactor * (VideoSoundOn ? 1.0 : 0.0);

    /// <summary>直播那路的总闸门（0~1）：总闸 × 直播副开关，<b>不含</b>该路自己的音量滑块。</summary>
    public double LiveOutFactor => MasterFactor * (LiveSoundOn ? 1.0 : 0.0);

    /// <summary>音乐那路的总闸门（0~1）：总闸 × 音乐副开关，<b>不含</b>该路自己的音量。</summary>
    public double MusicOutFactor => MasterFactor * (MusicSoundOn ? 1.0 : 0.0);

    /// <summary>总闸之下视频那路还出不出声：设置页拿它决定视频滑块亮不亮。</summary>
    public bool VideoOutOn => VideoOutFactor > 0;

    /// <summary>总闸之下直播那路还出不出声。</summary>
    public bool LiveOutOn => LiveOutFactor > 0;

    /// <summary>总闸之下音乐那路还出不出声。</summary>
    public bool MusicOutOn => MusicOutFactor > 0;

    /// <summary>视频那路的生效音量系数（0~1）：总闸 × 副开关 × 该路音量。</summary>
    public double VideoFactor => VideoOutFactor * Math.Clamp(VideoVolume, 0, 100) / 100.0;

    /// <summary>直播那路的生效音量系数（0~1）：总闸 × 副开关 × 该路音量。</summary>
    public double LiveFactor => LiveOutFactor * Math.Clamp(LiveVolume, 0, 100) / 100.0;

    /// <summary>音乐那路的生效音量系数（0~1）：总闸 × 副开关 × 该路音量。音乐页与音乐卡直接把它灌给播放器（那边没有音量条）。</summary>
    public double MusicFactor => MusicOutFactor * Math.Clamp(MusicVolume, 0, 100) / 100.0;

    /// <summary>
    /// 视频音量条上那行百分比文字（"80%"）：由 VideoVolume 派生，XAML 里 x:Bind 它。
    /// 显示值就该跟着数据走——不要在代码里 <c>VolumeText.Text = …</c> 去戳控件。
    /// </summary>
    public string VideoVolumeText => VideoVolume + "%";

    /// <summary>直播音量条上那行百分比文字：由 LiveVolume 派生，口径同上。</summary>
    public string LiveVolumeText => LiveVolume + "%";

    /// <summary>自动连播：改成这个值就自动落盘（SettingsViewModel 防抖 500ms），视频页的开关直接绑它。</summary>
    [ObservableProperty]
    public partial bool AutoPlay { get; set; }

    /// <summary>从观看历史进入视频时跳到上次看到的位置（官方 play_progress）；关掉后一律从头播。</summary>
    [ObservableProperty]
    public partial bool HistoryResume { get; set; } = true;

    /// <summary>图文自动播放（图文帖的图自动往后切）：写它即防抖落盘，舞台那枚开关从这儿读。</summary>
    [ObservableProperty]
    public partial bool ImageAutoPlay { get; set; } = true;

    /// <summary>图文循环播放（末张放完回到第一张）：写它即防抖落盘。</summary>
    [ObservableProperty]
    public partial bool ImageLoop { get; set; } = true;

    /// <summary>小窗的客户区宽度（物理像素）；用户每拖一次小窗就更新，随设置落盘。</summary>
    [ObservableProperty]
    public partial int MiniWidth { get; set; } = 400;

    /// <summary>小窗的客户区高度（物理像素）。</summary>
    [ObservableProperty]
    public partial int MiniHeight { get; set; } = 225;

    /// <summary>
    /// 上次「保存视频」挑的目录（绝对路径）：下载对话框默认落在这里，省得每条都重新挑；
    /// 空串＝还没存过，对话框退回系统「视频」目录。本机行为，切预设时由 KeepInterfaceState 保留。
    /// </summary>
    [ObservableProperty]
    public partial string DownloadFolder { get; set; } = string.Empty;

    /// <summary>
    /// 开启「保存收到的分享」的聊天清单：聊天头「更多」里的开关和设置页的聊天选择页
    /// 共用这份清单，写它即防抖落盘。
    /// </summary>
    public ObservableCollection<ShareAutoSaveChat> ShareAutoSaveIncomingChats { get; } = [];

    /// <summary>开启「保存发出的分享」的聊天清单：口径同 <see cref="ShareAutoSaveIncomingChats"/>。</summary>
    public ObservableCollection<ShareAutoSaveChat> ShareAutoSaveOutgoingChats { get; } = [];

    public bool IsShareAutoSaveIncomingEnabled(string conversationId) =>
        ContainsShareAutoSaveChat(ShareAutoSaveIncomingChats, conversationId);

    public bool IsShareAutoSaveOutgoingEnabled(string conversationId) =>
        ContainsShareAutoSaveChat(ShareAutoSaveOutgoingChats, conversationId);

    public void SetShareAutoSaveIncoming(ImConversation chat, bool enabled) =>
        SetShareAutoSaveChat(
            ShareAutoSaveIncomingChats, nameof(ShareAutoSaveIncomingChats), chat.Id,
            ShareAutoSaveTitleOf(chat), chat.Type, enabled);

    public void SetShareAutoSaveOutgoing(ImConversation chat, bool enabled) =>
        SetShareAutoSaveChat(
            ShareAutoSaveOutgoingChats, nameof(ShareAutoSaveOutgoingChats), chat.Id,
            ShareAutoSaveTitleOf(chat), chat.Type, enabled);

    /// <summary>设置页聊天选择列表按快照增删清单项。</summary>
    public void SetShareAutoSaveIncoming(ShareAutoSaveChat chat, bool enabled) =>
        SetShareAutoSaveChat(
            ShareAutoSaveIncomingChats, nameof(ShareAutoSaveIncomingChats),
            chat.Id, chat.Title, chat.Type, enabled);

    public void SetShareAutoSaveOutgoing(ShareAutoSaveChat chat, bool enabled) =>
        SetShareAutoSaveChat(
            ShareAutoSaveOutgoingChats, nameof(ShareAutoSaveOutgoingChats),
            chat.Id, chat.Title, chat.Type, enabled);

    private static string ShareAutoSaveTitleOf(ImConversation chat) =>
        !string.IsNullOrWhiteSpace(chat.Title)
            ? chat.Title.Trim()
            : chat.Nickname?.Trim() ?? string.Empty;

    private static bool ContainsShareAutoSaveChat(
        ObservableCollection<ShareAutoSaveChat> chats, string conversationId)
    {
        if (conversationId.Length == 0)
        {
            return false;
        }

        foreach (ShareAutoSaveChat chat in chats)
        {
            if (string.Equals(chat.Id, conversationId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private void SetShareAutoSaveChat(
        ObservableCollection<ShareAutoSaveChat> chats, string propertyName,
        string conversationId, string title, int type, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            return;
        }

        int index = -1;
        for (int i = 0; i < chats.Count; i++)
        {
            if (string.Equals(chats[i].Id, conversationId, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }

        if (enabled)
        {
            title = title?.Trim() ?? string.Empty;
            if (index >= 0)
            {
                ShareAutoSaveChat existing = chats[index];
                if (existing.Type == type
                    && string.Equals(existing.Title, title, StringComparison.Ordinal))
                {
                    return;
                }

                chats[index] = new ShareAutoSaveChat { Id = conversationId, Title = title, Type = type };
            }
            else
            {
                chats.Add(new ShareAutoSaveChat { Id = conversationId, Title = title, Type = type });
            }
        }
        else if (index >= 0)
        {
            chats.RemoveAt(index);
        }
        else
        {
            return;
        }

        OnPropertyChanged(propertyName);
    }

    private static List<ShareAutoSaveChat> CloneShareAutoSaveChats(IEnumerable<ShareAutoSaveChat> source) =>
        [.. source.Select(static chat => new ShareAutoSaveChat
        {
            Id = chat.Id,
            Title = chat.Title,
            Type = chat.Type,
        })];

    /// <summary>分享自动保存画质下拉数据源。</summary>
    public ObservableCollection<ShareAutoSaveQualityOption> ShareAutoSaveQualityOptions { get; } = [.. ShareAutoSaveQualities.Choices];

    /// <summary>自动保存画质档键（见 <see cref="QualityTiers"/>），换档即时落盘。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedShareAutoSaveQuality))]
    public partial string ShareAutoSaveQuality { get; set; } = "540";

    /// <summary>画质下拉实际选中的对象。</summary>
    public ShareAutoSaveQualityOption SelectedShareAutoSaveQuality
    {
        get => ShareAutoSaveQualities.Find(ShareAutoSaveQuality);
        set => ShareAutoSaveQuality = value.Tag;
    }

    /// <summary>自动保存目录：空串＝程序数据目录下的「分享」子目录。</summary>
    [ObservableProperty]
    public partial string ShareAutoSaveFolder { get; set; } = string.Empty;

    private bool _suppressShareAutoSaveFolderTextChanged;

    /// <summary>保存位置输入框显示值：未自定义时直接展示当前实际生效的默认目录。</summary>
    public string ShareAutoSaveFolderText
    {
        get => ShareAutoSaveService.ResolveFolder(ShareAutoSaveFolder);
        set
        {
            string folder = value?.Trim() ?? string.Empty;
            if (string.Equals(ShareAutoSaveFolder, folder, StringComparison.Ordinal))
            {
                return;
            }

            _suppressShareAutoSaveFolderTextChanged = true;
            try
            {
                ShareAutoSaveFolder = folder;
            }
            finally
            {
                _suppressShareAutoSaveFolderTextChanged = false;
            }
        }
    }

    partial void OnShareAutoSaveFolderChanged(string value)
    {
        if (!_suppressShareAutoSaveFolderTextChanged)
        {
            OnPropertyChanged(nameof(ShareAutoSaveFolderText));
        }
    }

    /// <summary>弹幕开关（面板上那枚「弹」）：写它即防抖落盘，换台时新上场那页从这儿读。</summary>
    [ObservableProperty]
    public partial bool DanmakuOn { get; set; } = true;

    /// <summary>弹幕不透明度（百分比）。</summary>
    [ObservableProperty]
    public partial int DanmakuOpacity { get; set; } = 80;

    /// <summary>弹幕显示区域：0/1/2 → 单行/两行/三行。</summary>
    [ObservableProperty]
    public partial int DanmakuRows { get; set; } = 1;

    /// <summary>弹幕字体档：0/1/2 → 较小/适中/较大。</summary>
    [ObservableProperty]
    public partial int DanmakuFont { get; set; } = 1;

    /// <summary>弹幕速度档：0/1/2 → 较慢/适中/较快。</summary>
    [ObservableProperty]
    public partial int DanmakuSpeed { get; set; } = 1;

    /// <summary>视频磁盘缓存开关（默认开）：改动即生效并防抖落盘。</summary>
    [ObservableProperty]
    public partial bool VideoDiskCache { get; set; } = true;

    /// <summary>主页封面与头像的磁盘缓存（默认开）：改动即生效，不等防抖落盘。</summary>
    [ObservableProperty]
    public partial bool ProfileImageCache { get; set; } = true;

    /// <summary>主页内容预读取（默认开）：进主页顺手取回「喜欢」「收藏夹」第一页。</summary>
    [ObservableProperty]
    public partial bool ProfileTabPrefetch { get; set; } = true;

    /// <summary>播放页背景板：取值为 <see cref="StageBackdrops.Choices"/> 的 Tag，改它即防抖落盘。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedStageBackdrop))]
    [NotifyPropertyChangedFor(nameof(IsStageBackdropLight))]
    public partial string StageBackdrop { get; set; } = StageBackdrops.DefaultTag;

    /// <summary>
    /// 「纯色」那一档的颜色（默认黑，也就是原来那档"纯黑"）：调色板写它，预览与四个播放页跟着换，
    /// 落盘走同一条防抖。存 <see cref="Color"/> 是为了直接接 <c>ColorPicker.Color</c>，
    /// 进 json 时由 <see cref="ToHex"/> 转成 <c>#AARRGGBB</c>。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStageBackdropLight))]
    public partial Color StageBackdropColor { get; set; } = Colors.Black;

    /// <summary>自定义主题展开区「视频背景板主题」下拉的三档候选：跟随系统 / 浅色 / 深色，
    /// 与「应用默认主题」同一组（见 <see cref="AppThemes.AppDefaultChoices"/>），共用 ThemeItemTemplate。</summary>
    public ObservableCollection<AppTheme> StageBackdropThemeOptions { get; } = [.. AppThemes.AppDefaultChoices];

    /// <summary>
    /// 背景板这一层自己的主题档（Default/Light/Dark，取值同 <see cref="AppThemes.AppDefaultChoices"/>）。
    /// 只影响背景板的元素级主题，不动应用主题、更不换档位：浅色/深色档由
    /// <c>StageBackdropLayer</c> 设 <c>RequestedTheme</c>，让各档的官方 <c>ThemeResource</c> 画刷
    /// 按对应明暗解析——背景板始终只用官方预设，不掺纯色。「跟随窗口」那一档没有画刷可解析，
    /// 由 <c>StageBackdropLayer</c> 的兜底实底（同为官方实底画刷）顶上。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedStageBackdropTheme))]
    [NotifyPropertyChangedFor(nameof(EffectiveStageBackdropTheme))]
    [NotifyPropertyChangedFor(nameof(IsStageBackdropLight))]
    public partial string StageBackdropTheme { get; set; } = "Default";

    /// <summary>「视频背景板主题」下拉那格实际选中的项：落盘仍是 Tag 字符串。</summary>
    public AppTheme SelectedStageBackdropTheme
    {
        get => AppThemes.AppDefaultChoices.FirstOrDefault(t => t.Tag == StageBackdropTheme)
            ?? AppThemes.AppDefaultChoices[0];
        set => StageBackdropTheme = (value ?? AppThemes.AppDefaultChoices[0]).Tag;
    }

    /// <summary>
    /// 背景板这一层**实际生效**的主题档。**父级优先**（2026-11-19 用户拍板）：
    /// 父级「应用主题」不是「自定义」时一律照父级——浅色/深色直接搬，跟随系统回 <c>Default</c> 让控件继承；
    /// 只有父级选「自定义」时，展开区那枚 <see cref="StageBackdropTheme"/> 才生效。
    /// 四个播放页与设置页卡面的 <c>StageBackdropLayer.BackdropTheme</c> 都绑这一枚。
    /// </summary>
    public string EffectiveStageBackdropTheme => Theme switch
    {
        "Light" => "Light",
        "Dark" => "Dark",
        AppThemes.CustomTag => StageBackdropTheme,
        _ => "Default",
    };

    /// <summary>
    /// 背景板当前**实际**是不是浅色——弹幕要不要垫黑底就看它。
    /// 纯色档不解析主题，直接按它的颜色算明暗；其余档看 <see cref="EffectiveStageBackdropTheme"/>
    /// （父级优先），「跟随系统」再回落 <see cref="SystemTheme"/>。
    /// </summary>
    public bool IsStageBackdropLight =>
        StageBackdrop == StageBackdrops.CustomTag
            ? !IsDark(StageBackdropColor)
            : EffectiveStageBackdropTheme switch
            {
                "Light" => true,
                "Dark" => false,
                _ => SystemTheme == ElementTheme.Light,
            };

    /// <summary>颜色是否够深：取 sRGB 灰度（ITU-R BT.601）低于 128。</summary>
    private static bool IsDark(Color c) =>
        0.299 * c.R + 0.587 * c.G + 0.114 * c.B < 128;

    /// <summary>
    /// 纯色档让位：纯色档的颜色是钉死的（<see cref="StageBackdropColor"/>），压根不解析主题——
    /// 档位还停在纯色上时，主题选什么都是一片死色（2026-11-19 用户截图就是这个）。
    /// 用户明确要求背景板不许用纯色，所以实际生效主题是浅/深时直接换成官方实底档 <c>SolidBase</c>，
    /// 让官方 ThemeResource 画刷接管明暗。别的档（卡片/烟幕/图层/亚克力/图片）都保持原样。
    /// </summary>
    private void SyncCustomBackdropSheet()
    {
        if (EffectiveStageBackdropTheme is "Light" or "Dark"
            && StageBackdrop == StageBackdrops.CustomTag)
        {
            StageBackdrop = "SolidBase";
        }
    }

    partial void OnStageBackdropThemeChanged(string value) => SyncCustomBackdropSheet();

    /// <summary>「图片」那一档用的图片（绝对路径）；空串＝还没选过。</summary>
    [ObservableProperty]
    public partial string StageBackdropImage { get; set; } = string.Empty;

    /// <summary>
    /// 上面那张图解码后的画刷源，直接给 <c>StageBackdropLayer.BackdropImage</c>。
    /// 路径变化时重解一次；文件不在了就置空（那层透明，等于不铺底），不抛。
    /// </summary>
    [ObservableProperty]
    public partial ImageSource? StageBackdropImageSource { get; set; }

    /// <summary>「图片」那一档的填充方式（Tag 见 <see cref="StageBackdrops.ImageFills"/>）。</summary>
    [ObservableProperty]
    public partial string StageBackdropImageMode { get; set; } = "Uniform";

    /// <summary>路径变了就重解一次；解不出来（文件没了、不是图片）就当没有。</summary>
    partial void OnStageBackdropImageChanged(string value) =>
        StageBackdropImageSource = LoadBackdropImage(value);

    /// <summary>
    /// 下拉那格实际选中的档：读按 <see cref="StageBackdrops.Find"/>，写回落成 <see cref="StageBackdrop"/>
    /// 那枚 Tag（落盘口径不变，也避开 ComboBox 的 SelectedValuePath 反射路径），与 <see cref="SelectedTheme"/> 同形。
    /// </summary>
    public StageBackdrop SelectedStageBackdrop
    {
        get => StageBackdrops.Find(StageBackdrop);
        set => StageBackdrop = value.Tag;
    }

    // ==== 播放页右侧列表条（设置 → 播放与缓存）====

    /// <summary>下拉数据源：与 <see cref="StartupPageOptions"/> 同一口径（WinRT 向量那道口只认 ObservableCollection）。</summary>
    public ObservableCollection<PlaylistEdgeMode> PlaylistEdgeModeOptions { get; } = [.. PlaylistEdgeModes.Choices];

    /// <summary>
    /// 右侧那条 26 宽带显示什么（Tag 见 <see cref="PlaylistEdgeModes.Choices"/>）：改它即防抖落盘，
    /// 四个播放页的 SplitView 与两层内容都 x:Bind 到下面三枚派生量，当场生效。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedPlaylistEdgeMode),
        nameof(PlaylistPaneOpen), nameof(PlaylistPaneLength), nameof(PlaylistListVisibility),
        nameof(PlaylistStepsVisibility), nameof(PlaylistCardVisibility))]
    public partial string PlaylistEdgeMode { get; set; } = PlaylistEdgeModes.DefaultTag;

    /// <summary>下拉那格选中的档：读按 Find 收敛脏值，写回落到那枚 Tag 字符串。</summary>
    public PlaylistEdgeMode SelectedPlaylistEdgeMode
    {
        get => PlaylistEdgeModes.Find(PlaylistEdgeMode);
        set => PlaylistEdgeMode = value.Tag;
    }

    /// <summary>「关闭」档把 Pane 一起收掉，Content 拿回整宽；另外两档恒开。</summary>
    public bool PlaylistPaneOpen => PlaylistEdgeMode != PlaylistEdgeModes.OffTag;

    /// <summary>右侧 Pane 的宽度：列表 / 关闭档 26，上下按钮档 36（正方形圆角按钮要放得开）。
    /// 四个宿主页的 <c>OpenPaneLength</c> 都 x:Bind 到这一枚，换档当场改带子宽度。</summary>
    public double PlaylistPaneLength =>
        PlaylistEdgeMode == PlaylistEdgeModes.ButtonsTag
            ? PlaylistEdgeModes.ButtonsWidth
            : PlaylistEdgeModes.ListWidth;

    /// <summary>刻度条那一层：只在「视频列表」档露出来。</summary>
    public Visibility PlaylistListVisibility =>
        PlaylistEdgeMode == PlaylistEdgeModes.ListTag ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>上下按钮那一层：只在「上下按钮」档露出来（清屏时控件自己再收一次）。</summary>
    public Visibility PlaylistStepsVisibility =>
        PlaylistEdgeMode == PlaylistEdgeModes.ButtonsTag ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>悬停预览卡：只有刻度条会抛 HoverStarted，另外两档把整枚浮层折掉，
    /// 顺手也收掉可能还留在画面上的那一张（切档发生在设置页，页面不会自己收卡）。</summary>
    public Visibility PlaylistCardVisibility =>
        PlaylistEdgeMode == PlaylistEdgeModes.ListTag ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 清晰度档：面板上那枚「清晰度」写它即防抖落盘，换台时新上场那页从这儿读。
    /// 存的是档位键——分辨率数字（"2160"/"1440"/"1080"…，见 <see cref="QualityTiers"/>）；
    /// 这条视频没有那一档时按 <see cref="QualityFallback"/> 的方向挑最接近的一档（逻辑在舞台控件里）。
    /// 设置页那枚「默认播放画质」滑杆写的是同一格：下标与档位键的换算见 <see cref="QualityTiers"/>，
    /// 所以面板里换档、设置里拖滑杆都会回到这一枚上（也就会把对方那处界面一起带着走）。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DefaultQualityIndex), nameof(DefaultQualityLabel))]
    public partial string QualityKey { get; set; } = QualityTiers.DefaultKey;

    /// <summary>
    /// 「默认播放画质」滑杆停在第几档（0..4 = 540…2160）：读、写都落到
    /// <see cref="QualityKey"/>，这里只做下标换算，不另存一份值——设置页那枚滑杆与播放面板里那枚「清晰度」
    /// 是同一个设置的两个入口。滑杆的 Maximum 绑 <see cref="DefaultQualityMaxIndex"/>，档位表在 <see cref="QualityTiers"/>。
    /// </summary>
    public double DefaultQualityIndex
    {
        get => QualityTiers.IndexOf(QualityKey);
        set => QualityKey = QualityTiers.KeyAt(value);
    }

    /// <summary>滑杆上限：直接取档位表末位，别在 XAML 里再写一个数字。</summary>
    public double DefaultQualityMaxIndex => QualityTiers.MaxIndex;

    /// <summary>滑杆右侧那行字（"自动" / "1080P"），与 <see cref="QualityKey"/> 同一出处。</summary>
    public string DefaultQualityLabel => QualityTiers.LabelOf(QualityKey);

    /// <summary>下拉数据源：与 <see cref="PlaylistEdgeModeOptions"/> 同一口径（WinRT 向量那道口只认 ObservableCollection）。</summary>
    public ObservableCollection<QualityFallback> QualityFallbackOptions { get; } = [.. QualityFallbacks.Choices];

    /// <summary>
    /// 选中的画质这条视频没有时往哪边退（Tag 见 <see cref="QualityFallbacks.Choices"/>）：改它即防抖落盘；
    /// 舞台订阅设置变更，当场按新方向重挑当前这条流。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedQualityFallback))]
    public partial string QualityFallback { get; set; } = QualityFallbacks.DefaultTag;

    /// <summary>下拉那格选中的档：读按 Find 收敛脏值，写回落到那枚 Tag 字符串。</summary>
    public QualityFallback SelectedQualityFallback
    {
        get => QualityFallbacks.Find(QualityFallback);
        set => QualityFallback = value.Tag;
    }

    // ==== 解码显卡与硬解开关（设置 → 播放与缓存）====

    /// <summary>
    /// 解码使用的显卡：Auto（系统默认）或 DXGI 的 vendor:device。只影响自研
    /// native 播放核的 D3D11VA 解码/渲染；改它即防抖落盘，新打开的视频生效。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedDecodeGpu))]
    public partial string DecodeGpu { get; set; } = DecodeGpuChoices.AutoTag;

    public ObservableCollection<DecodeGpuChoice> DecodeGpuOptions { get; } =
        [.. DecodeGpuChoices.Choices];

    public DecodeGpuChoice SelectedDecodeGpu
    {
        get => DecodeGpuChoices.Find(DecodeGpu);
        set
        {
            if (value is { } choice)
            {
                DecodeGpu = choice.Tag;
            }
        }
    }

    partial void OnDecodeGpuChanged(string value)
    {
        DecodeGpuChoices.CurrentTag = value;
        DecodeGpuChoices.ApplyEnvironment(value);
    }

    /// <summary>
    /// 要不要用显卡硬解视频（默认开）：改它即防抖落盘，并触发舞台热切换解码内核
    /// （换后端 + 重新加载当前视频，位置与播/停都留着）。设置卡已写明这条提示。
    /// </summary>
    [ObservableProperty]
    public partial bool UseHardwareDecoding { get; set; } = true;

    /// <summary>自动去除视频内置黑边：改它即防抖落盘，舞台按新值开关探针。</summary>
    [ObservableProperty]
    public partial bool AutoCropBlackBars { get; set; } = true;

#if !HAS_UNO
    partial void OnAutoCropBlackBarsChanged(bool value)
    {
        // 池位/懒建会话可能在舞台还没接上时创建，先更新后端默认值。
        NativeStageBackend.AutoCropPreference = value;
    }
#endif

    /// <summary>
    /// 黑边裁剪方案：d3d11（跨厂商 D3D11 max）或 nvdec（NVIDIA B2）。只影响分析
    /// worker；两套缓存独立。改它下一条视频的裁剪分析生效。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedCropEngine))]
    public partial string CropEngine { get; set; } = CropEngineChoices.DefaultTag;

    public ObservableCollection<CropEngineChoice> CropEngineOptions { get; } =
        [.. CropEngineChoices.Choices];

    public CropEngineChoice SelectedCropEngine
    {
        get => CropEngineChoices.Find(CropEngine);
        set
        {
            if (value is { } choice)
            {
                CropEngine = choice.Tag;
            }
        }
    }

    partial void OnCropEngineChanged(string value) =>
        CropEngineChoices.CurrentTag = value;

    /// <summary>
    /// 黑边检测用的 GPU：Auto 或 DXGI <c>vendor:device</c>。只影响 D3D11 max worker
    /// 的计算适配器，不改变主播放解码/渲染 GPU；改它后下一条视频扫描生效。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedCropGpu))]
    public partial string CropGpu { get; set; } = CropGpuChoices.AutoTag;

    public ObservableCollection<CropGpuChoice> CropGpuOptions { get; } =
        [.. CropGpuChoices.Choices];

    public CropGpuChoice SelectedCropGpu
    {
        get => CropGpuChoices.Find(CropGpu);
        set
        {
            if (value is { } choice)
            {
                CropGpu = choice.Tag;
            }
        }
    }

    partial void OnCropGpuChanged(string value) =>
        CropGpuChoices.CurrentTag = value;

    /// <summary>
    /// 视频超分档：<c>Off</c> / <c>Auto</c> / <c>Shader</c> / <c>Anime4K-Efficiency</c> /
    /// <c>Anime4K-Quality</c> / <c>Nvidia</c> / <c>Intel</c>，取值见 <see cref="VideoSuperResolutions"/>。
    /// 改它即防抖落盘，并同步给主舞台的 mpv 会话；预览卡/直播不挂超分。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedVideoSuperResolution))]
    [NotifyPropertyChangedFor(nameof(VideoSuperResolutionWarning))]
    [NotifyPropertyChangedFor(nameof(VideoSuperResolutionWarningVisibility))]
    [NotifyPropertyChangedFor(nameof(VideoSuperResolutionStatus))]
    [NotifyPropertyChangedFor(nameof(VideoSuperResolutionStatusVisibility))]
    public partial string VideoSuperResolution { get; set; } = VideoSuperResolutions.DefaultTag;

    /// <summary>下拉数据源：没有 RTX 时不摆「NVIDIA RTX 超分」那一档。</summary>
    public ObservableCollection<VideoSuperResolutionMode> VideoSuperResolutionOptions { get; } =
        [.. VideoSuperResolutions.ChoicesForGpu()];

    /// <summary>选到驱动未开启/缺失等异常档时抬一次，页面用 TeachingTip 弹说明。</summary>
    public event Action? VideoSuperResolutionIssueDetected;

    /// <summary>下拉框选中项：读走 Find 收敛脏值，写回落到 Tag 字符串。</summary>
    public VideoSuperResolutionMode SelectedVideoSuperResolution
    {
        get => VideoSuperResolutions.Find(VideoSuperResolution);
        set
        {
            if (value is { } mode)
            {
                VideoSuperResolution = mode.Tag;
            }
        }
    }

    /// <summary>VSR 输出倍率：Auto 跟随窗口，1.5/2 固定。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedVideoSuperResolutionScale))]
    public partial string VideoSuperResolutionScale { get; set; } = VideoSuperResolutions.DefaultScaleTag;

    public ObservableCollection<VideoSuperResolutionScale> VideoSuperResolutionScaleOptions { get; } =
        [.. VideoSuperResolutions.ScaleChoices];

    public VideoSuperResolutionScale SelectedVideoSuperResolutionScale
    {
        get => VideoSuperResolutions.FindScale(VideoSuperResolutionScale);
        set
        {
            if (value is { } scale)
            {
                VideoSuperResolutionScale = scale.Tag;
            }
        }
    }

    /// <summary>
    /// 设置卡下方那行提示：选了 NVIDIA 档（或 RTX 上的自动档）但驱动里的
    /// 「RTX 视频增强 → 超分辨率」没开时，明确告诉用户会回退 FSR 1.0。
    /// 驱动开关是全局设置，程序无法替用户改；这里只负责检测与说明。
    /// </summary>
    public string VideoSuperResolutionWarning
    {
        get
        {
            string selected = VideoSuperResolutions.Normalize(VideoSuperResolution);
            bool mayUseNvidia = selected == VideoSuperResolutions.NvidiaTag
                || (selected == VideoSuperResolutions.AutoTag && VideoSuperResolutions.HasNvidiaRtx);
            if (!mayUseNvidia || !VideoSuperResolutions.HasNvidiaRtx)
            {
                return string.Empty;
            }

            if (!VideoSuperResolutions.TryGetNvidiaDriverSuperResolution(out int value))
            {
                return Strings.Get("Settings_VideoSuperResolutionDriverMissing");
            }

            return value == 0 ? Strings.Get("Settings_VideoSuperResolutionDriverOff") : string.Empty;
        }
    }

    public Visibility VideoSuperResolutionWarningVisibility =>
        string.IsNullOrEmpty(VideoSuperResolutionWarning) ? Visibility.Collapsed : Visibility.Visible;

    public string VideoSuperResolutionTeachingTitle => Strings.Get("Settings_VideoSuperResolutionTeachingTitle");

    /// <summary>已检测到 NVIDIA 驱动超分开启时的状态行（含驱动里的 1–4 质量档/自动）。</summary>
    public string VideoSuperResolutionStatus
    {
        get
        {
            string selected = VideoSuperResolutions.Normalize(VideoSuperResolution);
            bool mayUseNvidia = selected == VideoSuperResolutions.NvidiaTag
                || (selected == VideoSuperResolutions.AutoTag && VideoSuperResolutions.HasNvidiaRtx);
            if (!mayUseNvidia
                || !VideoSuperResolutions.HasNvidiaRtx
                || !VideoSuperResolutions.TryGetNvidiaDriverSuperResolution(out int value)
                || value == 0)
            {
                return string.Empty;
            }

            string level = value switch
            {
                5 => Strings.Get("Settings_VideoSuperResolutionDriverAuto"),
                >= 1 and <= 4 => string.Format(Strings.Get("Settings_VideoSuperResolutionDriverQuality"), value),
                _ => Strings.Get("Settings_VideoSuperResolutionDriverOn"),
            };
            return string.Format(Strings.Get("Settings_VideoSuperResolutionDriverStatus"), level);
        }
    }

    public Visibility VideoSuperResolutionStatusVisibility =>
        string.IsNullOrEmpty(VideoSuperResolutionStatus) ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>设置页每次进入时重新探测驱动开关（用户可能在 NVIDIA App 里刚改过）。</summary>
    public void RefreshVideoSuperResolutionWarning()
    {
        OnPropertyChanged(nameof(VideoSuperResolutionWarning));
        OnPropertyChanged(nameof(VideoSuperResolutionWarningVisibility));
        OnPropertyChanged(nameof(VideoSuperResolutionStatus));
        OnPropertyChanged(nameof(VideoSuperResolutionStatusVisibility));
    }

    /// <summary>
    /// 舞台后端构造时读的是 <see cref="VideoSuperResolutions.CurrentPlaybackTag"/>；
    /// 设置加载/改动在这里同步，别让「设置页显示 Auto、新起会话却还是 Off」。
    /// </summary>
    partial void OnVideoSuperResolutionChanged(string value)
    {
        VideoSuperResolutions.CurrentPlaybackTag = VideoSuperResolutions.Normalize(value);
        if (!string.IsNullOrEmpty(VideoSuperResolutionWarning))
        {
            VideoSuperResolutionIssueDetected?.Invoke();
        }
    }

    partial void OnVideoSuperResolutionScaleChanged(string value)
    {
        VideoSuperResolutions.CurrentScaleTag = VideoSuperResolutions.NormalizeScale(value);
    }

    /// <summary>
    /// 评论面板开合：null = 还没手动开/关过（按入口默认），true/false = 跨启动记住用户最后一次选择。
    /// 只有用户亲手点的那两下（评论按钮 / 面板 ×）会写它，宿主同步与进场默认都不写。
    /// </summary>
    [ObservableProperty]
    public partial bool? CommentsPaneOpen { get; set; }

    /// <summary>AI 输入框的回车语义：true = Enter 发送（Shift+Enter 换行），false = Enter 换行（Ctrl+Enter 发送）。</summary>
    [ObservableProperty]
    public partial bool AiEnterSends { get; set; }

    /// <summary>AI 抖音会话侧栏开不开：改成这个值就防抖落盘，只有那枚展开/收起钮会写它。</summary>
    [ObservableProperty]
    public partial bool AiPaneOpen { get; set; } = true;

    /// <summary>MCP 总开关：关掉后 AI 客户端拉起的 MCP 会直接退出；默认开。</summary>
    [ObservableProperty]
    public partial bool McpEnabled { get; set; } = true;

    /// <summary>MCP 无 GUI 后端会话使用的内容插件 id；空串=默认第一个可用插件。</summary>
    [ObservableProperty]
    public partial string McpPluginId { get; set; } = "";

    /// <summary>MCP 可执行文件的落点：本机发布位优先，开发期回落到仓库构建产物。</summary>
    public string McpExePath => McpLocator.ExePath;

    public bool McpExeFound => McpLocator.Found;

    public bool McpExeMissing => !McpExeFound;

    /// <summary>找不到可执行文件时把说明换成警告文案。</summary>
    public string McpAccessDescription => McpExeFound
        ? Strings.Get("Settings_McpAccessDescription")
        : Strings.Get("Settings_McpMissing");

    /// <summary>表情面板平铺后最后停在哪个页签：Emoji / Recent / Favorite / Trending / Search。
    /// 只有用户亲手点页签那一下才写（程序摆位不写，与评论面板开合同一条口径）。</summary>
    [ObservableProperty]
    public partial string PickerTab { get; set; } = "Emoji";

    /// <summary>表情弹层内容区高度，由拖顶部白条写；读回来时只挡脏值，可用空间那一道夹在面板那头。</summary>
    [ObservableProperty]
    public partial double PickerHeight { get; set; } = 300;

    /// <summary>评论区表情面板最后停在哪个页签：Emoji / Recent / Favorite / Trending / Search。各记各的，理由见模型那头。</summary>
    [ObservableProperty]
    public partial string CommentPickerTab { get; set; } = "Emoji";

    /// <summary>评论区表情面板内容区高度。</summary>
    [ObservableProperty]
    public partial double CommentPickerHeight { get; set; } = 300;

    // ==== 快捷键（设置 → 快捷键）====

    /// <summary>
    /// 改键账是事实源：只存与本表默认不同的那几条动作（动作 Tag → 新键）。
    /// 屏上那张表只是它的一副面孔——表还没搭出来时，装载/保存照样按这本账走。
    /// </summary>
    private readonly Dictionary<string, string> _shortcutKeys = [];
    private ObservableCollection<ShortcutBindingViewModel>? _shortcutInteraction;
    private ObservableCollection<ShortcutBindingViewModel>? _shortcutFunction;
    private ObservableCollection<ShortcutBindingViewModel>? _shortcutPlayback;
    private ObservableCollection<ShortcutBindingViewModel>? _shortcutGlobal;
    private readonly Dictionary<string, HotkeyFailure> _globalHotkeyFailures = [];
    private readonly Dictionary<string, string> _shortcutRepairNotes = [];

    /// <summary>改过的键（动作 Tag → 新键）。改回默认的那条会从账里摘掉，所以空账＝整张表照默认。</summary>
    public IReadOnlyDictionary<string, string> ShortcutKeys => _shortcutKeys;

    /// <summary>占用检测总闸：关掉后不检测、不弹冲突框、行内也不挂占用警告；热键照常注册。</summary>
    [ObservableProperty]
    public partial bool HotkeyConflictDetection { get; set; } = true;

    /// <summary>
    /// 互动类那 8 条。第一次被绑定问到才搭——搭行要解 resw，不能发生在主窗之前
    /// （与 <see cref="FeaturedPrefetch"/> 同一条懒搭口径）。
    /// </summary>
    public ObservableCollection<ShortcutBindingViewModel> ShortcutInteraction => _shortcutInteraction ??= BuildShortcutGroup("interaction");

    /// <summary>功能类那 1 条。</summary>
    public ObservableCollection<ShortcutBindingViewModel> ShortcutFunction => _shortcutFunction ??= BuildShortcutGroup("function");

    /// <summary>播放类那 11 条（后四枚官网钉死，只摆不给改）。</summary>
    public ObservableCollection<ShortcutBindingViewModel> ShortcutPlayback => _shortcutPlayback ??= BuildShortcutGroup("playback");

    /// <summary>系统热键那 4 条：程序不在前台也生效，键是带 Ctrl/Alt/Win 的组合。</summary>
    public ObservableCollection<ShortcutBindingViewModel> ShortcutGlobal =>
        _shortcutGlobal ??= BuildShortcutGroup(ShortcutActions.GlobalGroupTag);

    private ObservableCollection<ShortcutBindingViewModel> BuildShortcutGroup(string tag)
    {
        var rows = new ObservableCollection<ShortcutBindingViewModel>(
            (ShortcutActions.FindGroup(tag)?.Actions ?? []).Select(action => new ShortcutBindingViewModel(action, OnShortcutCaptured)));

        ApplyShortcutGroup(rows);
        return rows;
    }

    /// <summary>
    /// 页面捕获到一枚键：撞键就不收，把占着它的那条动作名挂到这一行上当警告；
    /// 收下就写账（改回默认值则摘账），再通知一声让外层那套 500ms 防抖落盘。
    /// </summary>
    private void OnShortcutCaptured(ShortcutBindingViewModel row, string key)
    {
        row.IsCapturing = false;

        // 占着这枚键的是谁，按「默认键 + 改键账」现算：不依赖另外两组有没有搭出来
        ShortcutAction? owner = ShortcutActions.All.FirstOrDefault(action =>
            !action.IsFixed
            && action.Tag != row.Definition.Tag
            && EffectiveShortcutKey(action) == key);

        ClearShortcutConflicts();

        if (owner is not null)
        {
            row.ConflictOwner = Strings.Get(owner.TitleKey);
            return;
        }

        // 系统热键还要问一声操作系统：别的程序已占着这枚组合就当场退回。
        // 与当前这把相同的不必问——那正是我们自己注册着的，问了只会得到"被占用"。
        if (row.Definition.IsGlobal
            && key != row.Key
            && !GlobalHotkeys.IsComboAvailable(key))
        {
            row.ConflictNote = string.Format(Strings.Get("Settings_ShortcutHotkeyTaken_Format"), key);
            return;
        }

        row.Key = key;
        _shortcutRepairNotes.Remove(row.Definition.Tag);
        row.ConflictNote = string.Empty;

        if (key == row.Definition.DefaultKey)
        {
            _shortcutKeys.Remove(row.Definition.Tag);
        }
        else
        {
            _shortcutKeys[row.Definition.Tag] = key;
        }

        OnPropertyChanged(nameof(ShortcutKeys));
    }

    /// <summary>
    /// 主窗注册系统热键时来取这一份：动作 Tag + 当前生效的组合串。
    /// 只认「账里有且合法」的值，别的都被 <see cref="EffectiveShortcutKey"/> 收敛回默认。
    /// </summary>
    public IReadOnlyList<(string Tag, string Combo)> EffectiveGlobalShortcuts() =>
        ShortcutActions.GlobalActions
            .Select(action => (action.Tag, EffectiveShortcutKey(action)))
            .ToList();

    /// <summary>
    /// 把系统注册失败的那几条挂到设置页的对应行上（红三角 + 原因），其余行清掉旧提示。
    /// 每次重注册之后由主窗来喊一声；注册成功就传空表，上一轮的失败提示随之消掉。
    /// </summary>
    public void MarkGlobalHotkeyFailures(IReadOnlyList<HotkeyFailure> failures)
    {
        _globalHotkeyFailures.Clear();
        foreach (HotkeyFailure failure in failures)
        {
            _globalHotkeyFailures[failure.Tag] = failure;
        }

        if (_shortcutGlobal is { } rows)
        {
            ApplyShortcutNotes(rows);
        }
    }

    /// <summary>一行的提示：系统注册失败优先，其次是"装载时查重被退回默认"。</summary>
    private string NoteFor(ShortcutAction action)
    {
        if (_globalHotkeyFailures.TryGetValue(action.Tag, out HotkeyFailure? failure))
        {
            return failure.Kind switch
            {
                HotkeyFailureKind.DuplicateInTable =>
                    string.Format(Strings.Get("Settings_ShortcutHotkeyDuplicate_Format"), failure.Combo),
                HotkeyFailureKind.AlreadyRegistered =>
                    string.Format(Strings.Get("Settings_ShortcutHotkeyTaken_Format"), failure.Combo),
                _ => string.Format(Strings.Get("Settings_ShortcutHotkeyRegisterFailed_Format"), failure.Combo, failure.ErrorCode),
            };
        }

        return _shortcutRepairNotes.TryGetValue(action.Tag, out string? owner)
            ? string.Format(Strings.Get("Settings_ShortcutDuplicateRepaired_Format"), owner)
            : string.Empty;
    }

    private void ApplyShortcutNotes(IEnumerable<ShortcutBindingViewModel> rows)
    {
        foreach (ShortcutBindingViewModel row in rows)
        {
            row.ConflictNote = NoteFor(row.Definition);
        }
    }

    /// <summary>整盘回写（装载、恢复默认）：不走捕获回调，免得把盘上的值又当成一次用户改动。</summary>
    private void ApplyShortcutGroup(ObservableCollection<ShortcutBindingViewModel>? rows)
    {
        if (rows is null)
        {
            return;
        }

        foreach (ShortcutBindingViewModel row in rows)
        {
            row.Apply(EffectiveShortcutKey(row.Definition));
        }

        ApplyShortcutNotes(rows);
    }

    // ==== 手柄映射（设置页「控制器」那一页 == <see cref="GamepadActions"/>）====

    /// <summary>手柄改键账：动作 Tag → <see cref="GamepadButton"/> 名，只存与默认表不同的那几条。</summary>
    private readonly Dictionary<string, string> _gamepadButtons = [];
    private ObservableCollection<GamepadBindingViewModel>? _gamepadNavigate;
    private ObservableCollection<GamepadBindingViewModel>? _gamepadInteract;
    private ObservableCollection<GamepadBindingViewModel>? _gamepadPlayer;

    /// <summary>改过的手柄键（动作 Tag → 柄键名）。改回默认的那条会从账里摘掉，空账＝照默认表。</summary>
    public IReadOnlyDictionary<string, string> GamepadButtons => _gamepadButtons;

    /// <summary>手柄震动反馈开关（关掉整段不碰马达）。</summary>
    [ObservableProperty]
    public partial bool GamepadRumble { get; set; } = true;


    /// <summary>翻条那 4 条（上一条/下一条/快退/快进）：第一次被绑定问到才搭，理由同快捷键那三组。</summary>
    public ObservableCollection<GamepadBindingViewModel> GamepadNavigate =>
        _gamepadNavigate ??= BuildGamepadGroup("navigate");

    /// <summary>互动那 4 条（播放暂停/赞/收藏/评论）。</summary>
    public ObservableCollection<GamepadBindingViewModel> GamepadInteract =>
        _gamepadInteract ??= BuildGamepadGroup("interact");

    /// <summary>播放那 4 条（音量 ±/全屏/弹幕）。</summary>
    public ObservableCollection<GamepadBindingViewModel> GamepadPlayer =>
        _gamepadPlayer ??= BuildGamepadGroup("player");

    private ObservableCollection<GamepadBindingViewModel> BuildGamepadGroup(string tag)
    {
        var rows = new ObservableCollection<GamepadBindingViewModel>(
            (GamepadActions.FindGroup(tag)?.Actions ?? []).Select(action => new GamepadBindingViewModel(action, OnGamepadCaptured)));

        ApplyGamepadGroup(rows);
        return rows;
    }

    /// <summary>
    /// 页面捕获到一枚柄键：撞键就不收，把占着它的那条动作名挂到这一行上当警告；
    /// 收下就写账（改回默认那一枚则摘账），再通知一声让外层那套 500ms 防抖落盘。
    /// </summary>
    private void OnGamepadCaptured(GamepadBindingViewModel row, GamepadButton button)
    {
        row.IsCapturing = false;

        // 占着这一枚的是谁，按「默认表 + 改键账」现算：不依赖另外两组有没有搭出来
        GamepadAction? owner = GamepadActions.All.FirstOrDefault(action =>
            action.Tag != row.Definition.Tag
            && EffectiveGamepadButton(action) == button);

        ClearGamepadConflicts();

        if (owner is not null)
        {
            row.ConflictOwner = Strings.Get(owner.TitleKey);
            return;
        }

        row.Button = button;
        row.ConflictOwner = string.Empty;

        if (button == row.Definition.DefaultButton)
        {
            _gamepadButtons.Remove(row.Definition.Tag);
        }
        else
        {
            _gamepadButtons[row.Definition.Tag] = button.ToString();
        }

        OnPropertyChanged(nameof(GamepadButtons));
    }

    /// <summary>
    /// 主窗建手柄映射表时来取这一份：动作 Tag + 当前生效的那一枚柄键。
    /// 只认「账里有且认得」的值，别的都被 <see cref="EffectiveGamepadButton"/> 收敛回默认。
    /// </summary>
    public IReadOnlyList<(string Tag, GamepadButton Button)> EffectiveGamepadBindings() =>
        GamepadActions.All
            .Select(action => (action.Tag, EffectiveGamepadButton(action)))
            .ToList();

    private GamepadButton EffectiveGamepadButton(GamepadAction action) =>
        _gamepadButtons.TryGetValue(action.Tag, out string? name)
        && GamepadActions.TryParse(name, out GamepadButton button)
            ? button
            : action.DefaultButton;

    /// <summary>整盘回写（装载、恢复默认）：不走捕获回调，免得把盘上的值又当成一次用户改动。</summary>
    private void ApplyGamepadGroup(ObservableCollection<GamepadBindingViewModel>? rows)
    {
        if (rows is null)
        {
            return;
        }

        foreach (GamepadBindingViewModel row in rows)
        {
            row.Apply(EffectiveGamepadButton(row.Definition));
        }
    }

    private void ClearGamepadConflicts()
    {
        foreach (ObservableCollection<GamepadBindingViewModel>? rows in
            new[] { _gamepadNavigate, _gamepadInteract, _gamepadPlayer })
        {
            if (rows is null)
            {
                continue;
            }

            foreach (GamepadBindingViewModel row in rows)
            {
                row.ConflictOwner = string.Empty;
            }
        }
    }

    /// <summary>从盘上认领手柄改键账：认不出的动作、认不出的柄键、等于默认的一律丢掉（回默认）。</summary>
    private void ApplyGamepadButtons(Dictionary<string, string>? buttons)
    {
        _gamepadButtons.Clear();

        if (buttons is not null)
        {
            foreach ((string tag, string name) in buttons)
            {
                if (GamepadActions.Find(tag) is { } action
                    && GamepadActions.TryParse(name, out GamepadButton button)
                    && button != action.DefaultButton)
                {
                    _gamepadButtons[tag] = name;
                }
            }
        }

        // 手改过的配置可能让两条动作落到同一枚柄键上：按表序把重复的那几条退回默认，
        // 否则映射表建出来只有前一条生效、后一条是哑的。
        RepairGamepadDuplicates();

        ApplyGamepadGroup(_gamepadNavigate);
        ApplyGamepadGroup(_gamepadInteract);
        ApplyGamepadGroup(_gamepadPlayer);

        OnPropertyChanged(nameof(GamepadButtons));
    }

    /// <summary>装载时查重：同一枚柄键被两条动作占着时，把这些"改键账"删掉让它们各回默认。</summary>
    private void RepairGamepadDuplicates()
    {
        for (int pass = 0; pass < 16; pass++)
        {
            var groups = new Dictionary<GamepadButton, List<GamepadAction>>();

            foreach (GamepadAction action in GamepadActions.All)
            {
                GamepadButton button = EffectiveGamepadButton(action);
                if (!groups.TryGetValue(button, out List<GamepadAction>? owners))
                {
                    owners = [];
                    groups[button] = owners;
                }

                owners.Add(action);
            }

            bool repaired = false;
            foreach (List<GamepadAction> owners in groups.Values)
            {
                if (owners.Count < 2)
                {
                    continue;
                }

                foreach (GamepadAction action in owners)
                {
                    repaired |= _gamepadButtons.Remove(action.Tag);
                }
            }

            if (!repaired)
            {
                break;
            }
        }
    }

    /// <summary>落盘口径：照表的行序排一遍，settings.json 里才不会每存一次换个序。</summary>
    private Dictionary<string, string> OrderedGamepadButtons()
    {
        var ordered = new Dictionary<string, string>();

        foreach (GamepadAction action in GamepadActions.All)
        {
            if (_gamepadButtons.TryGetValue(action.Tag, out string? name))
            {
                ordered[action.Tag] = name;
            }
        }

        return ordered;
    }

    /// <summary>一条动作当前生效的键：账里有可用的就用账里的，否则回默认。</summary>
    private string EffectiveShortcutKey(ShortcutAction action) =>
        _shortcutKeys.TryGetValue(action.Tag, out string? key) && ShortcutActions.IsBindableKeyFor(action, key)
            ? key
            : action.DefaultKey;

    /// <summary>
    /// 按屏上那枚键反查动作 Tag（改键账优先）：视频页拿到按键名之后用它找该跑哪条动作。
    /// 只认可改键——上下翻页/快进快退/音量/暂停那四枚是固定键，由页面自己认；
    /// 没有动作占着这枚键就回 null（调用方据此把键放走）。
    /// </summary>
    public string? ShortcutTagOf(string key)
    {
        foreach (ShortcutAction action in ShortcutActions.All)
        {
            if (!action.IsFixed
                && !action.IsGlobal
                && string.Equals(EffectiveShortcutKey(action), key, StringComparison.Ordinal))
            {
                return action.Tag;
            }
        }

        return null;
    }

    private void ClearShortcutConflicts()
    {
        // 只清"撞了表里另一条"的那类；系统占用/注册失败由 MarkGlobalHotkeyFailures
        // 按最近一轮注册结果统一刷，别在用户改别的键时把它抹掉
        foreach (ShortcutBindingViewModel row in BuiltShortcutRows())
        {
            row.ConflictOwner = string.Empty;
        }
    }

    private IEnumerable<ShortcutBindingViewModel> BuiltShortcutRows()
    {
        foreach (ObservableCollection<ShortcutBindingViewModel>? rows in
                 new[] { _shortcutInteraction, _shortcutFunction, _shortcutPlayback, _shortcutGlobal })
        {
            if (rows is null)
            {
                continue;
            }

            foreach (ShortcutBindingViewModel row in rows)
            {
                yield return row;
            }
        }
    }

    /// <summary>从盘上认领改键账：认不出的动作、钉死的那四枚、不合本档格式的键一律丢掉（回默认）。</summary>
    private void ApplyShortcutKeys(Dictionary<string, string>? keys)
    {
        _shortcutKeys.Clear();
        _globalHotkeyFailures.Clear();

        if (keys is not null)
        {
            foreach ((string tag, string key) in keys)
            {
                if (ShortcutActions.Find(tag) is { IsFixed: false } action
                    && ShortcutActions.IsBindableKeyFor(action, key)
                    && key != action.DefaultKey)
                {
                    _shortcutKeys[tag] = key;
                }
            }
        }

        // 手改过的配置可能让两条动作落到同一个键上：先按表序把重复项退回默认，
        // 再回写行/落盘——否则视频页反查永远只命中前一条，后一条是哑的。
        _shortcutRepairNotes.Clear();
        RepairShortcutDuplicates();

        ApplyShortcutGroup(_shortcutInteraction);
        ApplyShortcutGroup(_shortcutFunction);
        ApplyShortcutGroup(_shortcutPlayback);
        ApplyShortcutGroup(_shortcutGlobal);

        OnPropertyChanged(nameof(ShortcutKeys));
    }

    /// <summary>
    /// 装载时查重：同一枚键被两条可改动作占着时，把这一组里所有"改键账"都删掉，让它们各回默认；
    /// 默认表本身互不重复，所以一轮消不干净就再跑一轮（删改键可能又撞上另一条的改键）。
    /// 被退掉的那几行记一条提示，等对应的行搭出来时挂在红三角上。
    /// </summary>
    private void RepairShortcutDuplicates()
    {
        for (int pass = 0; pass < 16; pass++)
        {
            var groups = new Dictionary<string, List<ShortcutAction>>(StringComparer.Ordinal);

            foreach (ShortcutAction action in ShortcutActions.All)
            {
                if (action.IsFixed)
                {
                    continue;
                }

                string key = EffectiveShortcutKey(action);
                if (!groups.TryGetValue(key, out List<ShortcutAction>? owners))
                {
                    owners = [];
                    groups[key] = owners;
                }

                owners.Add(action);
            }

            bool repaired = false;
            foreach (List<ShortcutAction> owners in groups.Values)
            {
                if (owners.Count < 2)
                {
                    continue;
                }

                var changed = new List<ShortcutAction>();
                foreach (ShortcutAction action in owners)
                {
                    if (_shortcutKeys.Remove(action.Tag))
                    {
                        changed.Add(action);
                    }
                }

                // 两条都停在默认键上还撞（默认表不该出现这种情况）：没有改键可退，交给注册那头报重复
                if (changed.Count == 0)
                {
                    continue;
                }

                foreach (ShortcutAction action in changed)
                {
                    ShortcutAction other = owners.First(owner => owner.Tag != action.Tag);
                    _shortcutRepairNotes[action.Tag] = Strings.Get(other.TitleKey);
                    repaired = true;
                }
            }

            if (!repaired)
            {
                break;
            }
        }
    }

    /// <summary>落盘口径：照表的行序排一遍，settings.json 里才不会每存一次换个序。</summary>
    private Dictionary<string, string> OrderedShortcutKeys()
    {
        var ordered = new Dictionary<string, string>();

        foreach (ShortcutAction action in ShortcutActions.All)
        {
            if (_shortcutKeys.TryGetValue(action.Tag, out string? key))
            {
                ordered[action.Tag] = key;
            }
        }

        return ordered;
    }

    public void LoadFrom(AppSettings settings)
    {
        StartupPage = string.IsNullOrEmpty(settings.StartupPage) ? "ForYou" : settings.StartupPage;
        TrayEnabled = settings.TrayEnabled;
        MessageNotificationEnabled = settings.MessageNotificationEnabled;
        // 灌值时若与旧值相同，ObservableProperty 不会抬变更钩子，闸要显式对一次
        NotificationState.Enabled = settings.MessageNotificationEnabled;
        // 消息四枚：认不出来的 Tag（旧档、手改的 json）由 Find 收敛回默认档
        MessageSendKey = WinDouYin.MessageSendKeys.Find(settings.MessageSendKey).Tag;
        MessageHistoryLimit = MessageHistoryLimits.Find(settings.MessageHistoryLimit).Tag;
        MessageAutoMarkRead = settings.MessageAutoMarkRead;
        MessageNotificationPreview = settings.MessageNotificationPreview;
        MessageLocalHistory = settings.MessageLocalHistory;
        // 影子库那道闸同理：值没变不会抬变更钩子，装载这一拍显式对一次
        ImMessageStore.StoreEnabled = settings.MessageLocalHistory;
        // 认不出来的 Tag 收敛回「每次询问」，别让手改过的 json 把确认框永久关掉
        CloseAction = CloseActions.Find(settings.CloseAction).Tag;
        // 自启只认注册表：这一拍是读，不算用户表态，别顺手去写 Run 项
        _suppressAutoStartApply = true;
        AutoStartEnabled = StartupRegistration.IsEnabled();
        _suppressAutoStartApply = false;
        Theme = AppThemes.Find(settings.Theme).Tag;
        // 子级那份只认三档：盘上是 Custom 之类的脏值一律回「跟随系统」
        AppDefaultTheme = AppThemes.Find(settings.AppDefaultTheme).Tag == AppThemes.CustomTag
            ? "Default"
            : AppThemes.Find(settings.AppDefaultTheme).Tag;
        VideoTitleTheme = VideoTitleThemes.Find(settings.VideoTitleTheme).Tag;
        // 主题色两枚一起灌：先颜色后开关，装载期间压住「一动颜色就离开跟随系统」那条联动
        _loadingAccent = true;
        try
        {
            AccentColor = AppAccents.Parse(settings.ThemeAccentColor) ?? AppAccents.DefaultColor;
            AccentFollowSystem = settings.ThemeAccentFollowSystem;
        }
        finally
        {
            _loadingAccent = false;
        }

        _accentSwatch.Color = AccentFollowSystem ? AppAccents.SystemAccentOrDefault() : AccentColor;
        PageTransitions = settings.PageTransitions;
        PageCache = settings.PageCache;
        SelectedPageCacheSize = PageCacheSizes.Find(settings.PageCacheSize);
        SelectedMemoryTier = MemoryTiers.Find(settings.MemoryTier);
        StandbyPreload = settings.StandbyPreload;
        HighPerformancePlayback = settings.HighPerformancePlayback;
        ApplyPrefetchKeys(settings.PrefetchPages);
        // 统一音量的联动扇出在变更钩子里做；成批灌值时不扇（各读各的盘上值，谁也不顶谁），
        // VolumeLinked 放到最后赋——从下一发用户调整起才恢复跟随
        _suppressVolumeLink = true;
        // 界面已不摆总闸与三路副开关：四枚一律按开处理。老配置里若存过 false，
        // 系数会被压成 0、滑块也被 IsEnabled 灰掉，而界面再没有开关能打开——这里直接自愈。
        SoundOn = true;
        VideoSoundOn = true;
        LiveSoundOn = true;
        MusicSoundOn = true;
        MasterVolume = Math.Clamp(settings.MasterVolume, 0, 100);
        // 旧文件没有新键时按旧的那枚 Volume 迁移（视频直播原本共一枚，两路各领一份）
        VideoVolume = Math.Clamp(settings.VideoVolume ?? settings.Volume, 0, 100);
        LiveVolume = Math.Clamp(settings.LiveVolume ?? settings.Volume, 0, 100);
        MusicVolume = Math.Clamp(settings.MusicVolume, 0, 100);
        VideoPreviewSoundOn = settings.VideoPreviewSoundOn;
        LivePreviewSoundOn = settings.LivePreviewSoundOn;
        _suppressVolumeLink = false;
        VolumeLinked = settings.VolumeLinked;
        AutoPlay = settings.AutoPlay;
        HistoryResume = settings.HistoryResume;
        ImageAutoPlay = settings.ImageAutoPlay;
        ImageLoop = settings.ImageLoop;
        MiniWidth = Math.Clamp(settings.MiniWidth, 240, 3840);
        MiniHeight = Math.Clamp(settings.MiniHeight, 135, 2160);
        DownloadFolder = settings.DownloadFolder ?? string.Empty;
        ShareAutoSaveIncomingChats.Clear();
        foreach (ShareAutoSaveChat chat in settings.ShareAutoSaveIncomingChats ?? [])
        {
            if (chat is null || string.IsNullOrWhiteSpace(chat.Id)
                || ContainsShareAutoSaveChat(ShareAutoSaveIncomingChats, chat.Id))
            {
                continue;
            }

            ShareAutoSaveIncomingChats.Add(new ShareAutoSaveChat
            {
                Id = chat.Id,
                Title = chat.Title ?? string.Empty,
                Type = chat.Type,
            });
        }
        ShareAutoSaveOutgoingChats.Clear();
        foreach (ShareAutoSaveChat chat in settings.ShareAutoSaveOutgoingChats ?? [])
        {
            if (chat is null || string.IsNullOrWhiteSpace(chat.Id)
                || ContainsShareAutoSaveChat(ShareAutoSaveOutgoingChats, chat.Id))
            {
                continue;
            }

            ShareAutoSaveOutgoingChats.Add(new ShareAutoSaveChat
            {
                Id = chat.Id,
                Title = chat.Title ?? string.Empty,
                Type = chat.Type,
            });
        }
        OnPropertyChanged(nameof(ShareAutoSaveIncomingChats));
        OnPropertyChanged(nameof(ShareAutoSaveOutgoingChats));
        ShareAutoSaveQuality = QualityTiers.Normalize(settings.ShareAutoSaveQuality);
        ShareAutoSaveFolder = settings.ShareAutoSaveFolder ?? string.Empty;
        DanmakuOn = settings.DanmakuOn;
        DanmakuOpacity = Math.Clamp(settings.DanmakuOpacity, 0, 100);
        DanmakuRows = Math.Clamp(settings.DanmakuRows, 0, 2);
        DanmakuFont = Math.Clamp(settings.DanmakuFont, 0, 2);
        DanmakuSpeed = Math.Clamp(settings.DanmakuSpeed, 0, 2);
        VideoDiskCache = settings.VideoDiskCache;
        ProfileImageCache = settings.ProfileImageCache;
        ProfileTabPrefetch = settings.ProfileTabPrefetch;
        // 盘上认不出来的 Tag（手改的 json、以后删掉的档）在这儿就收敛成默认档，别让它一路透到控件里
        StageBackdrop = StageBackdrops.Find(settings.StageBackdrop).Tag;
        StageBackdropColor = ParseColor(settings.StageBackdropColor);
        StageBackdropImage = settings.StageBackdropImage ?? string.Empty;
        StageBackdropImageMode = StageBackdrops.FindFill(settings.StageBackdropImageMode).Tag;
        // 认不出来的档（手改的 json）回「跟随系统」，与标题区主题同一口径
        StageBackdropTheme = AppThemes.AppDefaultChoices.Any(t => t.Tag == settings.StageBackdropTheme)
            ? settings.StageBackdropTheme
            : "Default";
        PlaylistEdgeMode = PlaylistEdgeModes.Find(settings.PlaylistEdgeMode).Tag;
        QualityKey = QualityTiers.Normalize(settings.QualityKey);
        QualityFallback = QualityFallbacks.Find(settings.QualityFallback).Tag;
        DecodeGpu = DecodeGpuChoices.Normalize(settings.DecodeGpu);
        DecodeGpuChoices.CurrentTag = DecodeGpu;
        DecodeGpuChoices.ApplyEnvironment(DecodeGpu);
        UseHardwareDecoding = settings.UseHardwareDecoding;
        VideoSuperResolution = VideoSuperResolutions.Normalize(settings.VideoSuperResolution);
        VideoSuperResolutionScale = VideoSuperResolutions.NormalizeScale(settings.VideoSuperResolutionScale);
        AutoCropBlackBars = settings.AutoCropBlackBars;
                CropEngine = CropEngineChoices.Normalize(settings.CropEngine);
                CropEngineChoices.CurrentTag = CropEngine;
                CropGpu = CropGpuChoices.Normalize(settings.CropGpu);
                CropGpuChoices.CurrentTag = CropGpu;
        CommentsPaneOpen = settings.CommentsPaneOpen;
        AiEnterSends = settings.AiEnterSends;
        AiPaneOpen = settings.AiPaneOpen;
        McpEnabled = settings.McpEnabled;
        McpPluginId = settings.McpPluginId ?? "";
        ApplyShortcutKeys(settings.ShortcutKeys);
        ApplyGamepadButtons(settings.GamepadButtons);
        GamepadRumble = settings.GamepadRumble;
        HotkeyConflictDetection = settings.HotkeyConflictDetection;
        DisableIPv6 = settings.DisableIPv6;
        // 代理四枚：旧档缺 ProxyScopes 时按出厂三项走（登录验证页依旧不勾）
        ProxyEnabled = settings.ProxyEnabled;
        ProxyHost = settings.ProxyHost ?? string.Empty;
        ProxyPort = Math.Clamp(settings.ProxyPort, 0, 65535);
        IReadOnlyList<string> scopes = settings.ProxyScopes ??
            [ProxyConfig.ScopeApi, ProxyConfig.ScopeMedia, ProxyConfig.ScopePush];
        ProxyScopeApi = scopes.Contains(ProxyConfig.ScopeApi);
        ProxyScopeMedia = scopes.Contains(ProxyConfig.ScopeMedia);
        ProxyScopePush = scopes.Contains(ProxyConfig.ScopePush);
        ProxyScopeWeb = scopes.Contains(ProxyConfig.ScopeWeb);
        PickerTab = settings.FlatPickerTab();
        PickerHeight = double.IsFinite(settings.PickerHeight)
            ? Math.Clamp(settings.PickerHeight, AppSettings.PickerMinHeight, AppSettings.PickerMaxHeight)
            : 300;
        CommentPickerTab = settings.CommentPickerTab switch
        {
            "Recent" or "Favorite" or "Trending" or "Search" => settings.CommentPickerTab,
            _ => "Emoji",
        };
        CommentPickerHeight = double.IsFinite(settings.CommentPickerHeight)
            ? Math.Clamp(settings.CommentPickerHeight, AppSettings.PickerMinHeight, AppSettings.PickerMaxHeight)
            : 300;
    }

    /// <summary>禁用 IPv6：接口/媒体缓存/推送只走 IPv4。重启生效，见 App.ApplyStartupIPv6。</summary>
    [ObservableProperty]
    public partial bool DisableIPv6 { get; set; }

    // ── 网络代理 ────────────────────────────────────────────────────────────
    // 四个范畴各自一组「直连/走代理」RadioButton（x:Bind 一物映一物），落盘时收成 List<string>，
    // 这样以后新增一类出口不用改设置结构，只在 ProxyConfig 加常量 + 这里加一颗。

    /// <summary>代理总开关。改动需重启生效，界面上有固定说明。</summary>
    [ObservableProperty]
    public partial bool ProxyEnabled { get; set; }

    [ObservableProperty]
    public partial string ProxyHost { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int ProxyPort { get; set; }

    /// <summary>端口输入框用的字符串镜像：非法输入收敛成 0，别让 x:Bind 的 int 转换在 UI 线程抛。</summary>
    public string ProxyPortText
    {
        get => ProxyPort == 0 ? string.Empty : ProxyPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        set => ProxyPort = int.TryParse(value, out int parsed) ? Math.Clamp(parsed, 0, 65535) : 0;
    }

    partial void OnProxyPortChanged(int value) => OnPropertyChanged(nameof(ProxyPortText));

    [ObservableProperty]
    public partial bool ProxyScopeApi { get; set; } = true;

    [ObservableProperty]
    public partial bool ProxyScopeMedia { get; set; } = true;

    [ObservableProperty]
    public partial bool ProxyScopePush { get; set; } = true;

    /// <summary>登录验证页默认不勾：出口 IP 变化容易触发风控，由用户自己决定。</summary>
    [ObservableProperty]
    public partial bool ProxyScopeWeb { get; set; }

    /// <summary>把勾选的范畴收成落盘用的稳定 Tag 列表。</summary>
    public List<string> EnabledProxyScopes()
    {
        var scopes = new List<string>();
        if (ProxyScopeApi) scopes.Add(ProxyConfig.ScopeApi);
        if (ProxyScopeMedia) scopes.Add(ProxyConfig.ScopeMedia);
        if (ProxyScopePush) scopes.Add(ProxyConfig.ScopePush);
        if (ProxyScopeWeb) scopes.Add(ProxyConfig.ScopeWeb);
        return scopes;
    }

    /// <summary>启动时把设置灌给进程级代理中心；网络出口都在首次使用前读它。</summary>
    public void ApplyProxy() =>
        ProxyConfig.Configure(ProxyEnabled, ProxyHost, ProxyPort, EnabledProxyScopes());

    public void SaveTo(AppSettings settings)
    {
        settings.StartupPage = StartupPage;
        settings.TrayEnabled = TrayEnabled;
        settings.MessageNotificationEnabled = MessageNotificationEnabled;
        settings.MessageSendKey = MessageSendKey;
        settings.MessageHistoryLimit = MessageHistoryLimit;
        settings.MessageAutoMarkRead = MessageAutoMarkRead;
        settings.MessageNotificationPreview = MessageNotificationPreview;
        settings.MessageLocalHistory = MessageLocalHistory;
        settings.CloseAction = CloseAction;
        // AutoStartEnabled 不写：它的正档在注册表，见属性注释
        settings.Theme = Theme;
        settings.AppDefaultTheme = AppDefaultTheme;
        settings.VideoTitleTheme = VideoTitleTheme;
        settings.ThemeAccentFollowSystem = AccentFollowSystem;
        settings.ThemeAccentColor = AppAccents.ToHex(AccentColor);
        settings.PageTransitions = PageTransitions;
        settings.PageCache = PageCache;
        settings.PageCacheSize = SelectedPageCacheSize.Tag;
        settings.MemoryTier = SelectedMemoryTier.Tag;
        settings.StandbyPreload = StandbyPreload;
        settings.HighPerformancePlayback = HighPerformancePlayback;
        settings.PrefetchPages = OrderedPrefetchKeys();
        // 四枚闸在界面上已经没有开关，写回 true 让老配置自愈（见 LoadFrom 那段注释）
        settings.SoundOn = true;
        settings.VolumeLinked = VolumeLinked;
        settings.MasterVolume = MasterVolume;
        settings.VideoSoundOn = true;
        settings.VideoVolume = VideoVolume;
        settings.LiveSoundOn = true;
        settings.LiveVolume = LiveVolume;
        settings.MusicSoundOn = true;
        settings.MusicVolume = MusicVolume;
        settings.VideoPreviewSoundOn = VideoPreviewSoundOn;
        settings.LivePreviewSoundOn = LivePreviewSoundOn;
        settings.Volume = VideoVolume;   // 旧键镜像：视频那路同步回 Volume，旧版读它不脱节
        settings.AutoPlay = AutoPlay;
        settings.HistoryResume = HistoryResume;
        settings.ImageAutoPlay = ImageAutoPlay;
        settings.ImageLoop = ImageLoop;
        settings.MiniWidth = MiniWidth;
        settings.MiniHeight = MiniHeight;
        settings.DownloadFolder = DownloadFolder;
        settings.ShareAutoSaveIncomingChats = CloneShareAutoSaveChats(ShareAutoSaveIncomingChats);
        settings.ShareAutoSaveOutgoingChats = CloneShareAutoSaveChats(ShareAutoSaveOutgoingChats);
        settings.ShareAutoSaveQuality = QualityTiers.Normalize(ShareAutoSaveQuality);
        settings.ShareAutoSaveFolder = ShareAutoSaveFolder;
        settings.DanmakuOn = DanmakuOn;
        settings.DanmakuOpacity = DanmakuOpacity;
        settings.DanmakuRows = DanmakuRows;
        settings.DanmakuFont = DanmakuFont;
        settings.DanmakuSpeed = DanmakuSpeed;
        settings.VideoDiskCache = VideoDiskCache;
        settings.ProfileImageCache = ProfileImageCache;
        settings.ProfileTabPrefetch = ProfileTabPrefetch;
        settings.StageBackdrop = StageBackdrop;
        settings.StageBackdropColor = ToHex(StageBackdropColor);
        settings.StageBackdropImage = StageBackdropImage;
        settings.StageBackdropImageMode = StageBackdropImageMode;
        settings.StageBackdropTheme = StageBackdropTheme;
        settings.PlaylistEdgeMode = PlaylistEdgeMode;
        settings.QualityKey = QualityKey;
        settings.QualityFallback = QualityFallback;
        settings.DecodeGpu = DecodeGpuChoices.Normalize(DecodeGpu);
        settings.UseHardwareDecoding = UseHardwareDecoding;
        settings.VideoSuperResolution = VideoSuperResolution;
        settings.VideoSuperResolutionScale = VideoSuperResolutionScale;
        settings.AutoCropBlackBars = AutoCropBlackBars;
                settings.CropEngine = CropEngineChoices.Normalize(CropEngine);
                settings.CropGpu = CropGpuChoices.Normalize(CropGpu);
                settings.CommentsPaneOpen = CommentsPaneOpen;
        settings.AiEnterSends = AiEnterSends;
        settings.AiPaneOpen = AiPaneOpen;
        settings.McpEnabled = McpEnabled;
        settings.McpPluginId = McpPluginId ?? "";
        settings.ShortcutKeys = OrderedShortcutKeys();
        settings.GamepadButtons = OrderedGamepadButtons();
        settings.GamepadRumble = GamepadRumble;
        settings.HotkeyConflictDetection = HotkeyConflictDetection;
        settings.DisableIPv6 = DisableIPv6;
        settings.ProxyEnabled = ProxyEnabled;
        settings.ProxyHost = ProxyHost;
        settings.ProxyPort = ProxyPort;
        settings.ProxyScopes = EnabledProxyScopes();
        settings.PickerTab = PickerTab;
        settings.PickerHeight = PickerHeight;
        settings.CommentPickerTab = CommentPickerTab;
        settings.CommentPickerHeight = CommentPickerHeight;
    }

    /// <summary>
    /// <c>#AARRGGBB</c> / <c>#RRGGBB</c> → <see cref="Color"/>。认不出来的一律回黑：
    /// 盘上是手改的脏值时，宁可是纯黑也别给一块透明的底（那等于"跟随窗口"）。
    /// </summary>
    private static Color ParseColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return Colors.Black;
        }

        string text = hex.TrimStart('#');

        if (text.Length == 8
            && uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint argb))
        {
            return Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        }

        if (text.Length == 6
            && uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
        {
            return Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        }

        return Colors.Black;
    }

    /// <summary>写回 json 用；补零到两位，<c>Color</c> 自身没有可用的 ToString 口径。</summary>
    private static string ToHex(Color color) => $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";

    /// <summary>
    /// 绝对路径 → <see cref="BitmapImage"/>。用 <c>file:///</c> 拼而不是把路径直接丢给 Uri：
    /// <c>C:/x.png</c> 这种单字母前缀会被当成 scheme，跨平台档更容易踩。文件不在就返回 null。
    /// </summary>
    private static ImageSource? LoadBackdropImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            return new BitmapImage(new Uri("file:///" + path.Replace('\\', '/')));
        }
        catch (Exception)
        {
            // 坏路径、不支持的格式：当成没选图，别让设置页在装载时炸掉
            return null;
        }
    }
}
