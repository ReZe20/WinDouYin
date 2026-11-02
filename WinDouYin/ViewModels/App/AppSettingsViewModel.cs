
using WinDouYin.Contracts;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using WinDouYin.Models;
using WinDouYin.Service;

namespace WinDouYin.ViewModels;

/// <summary>程序级设置：启动页面。</summary>
public partial class AppSettingsViewModel : ObservableObject
{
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

    /// <summary>启动页面 Tag，取值见 <see cref="AppPages.StartupChoices"/>。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedStartupPage))]
    public partial string StartupPage { get; set; } = "Featured";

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

    /// <summary>应用主题：Default/Light/Dark，取值见 <see cref="AppThemes.Choices"/>。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedTheme))]
    public partial string Theme { get; set; } = "Default";

    /// <summary>下拉那格实际选中的主题对象：读按 <see cref="AppThemes.Find"/>，写回落成 <see cref="Theme"/>
    /// 那枚 Tag 字符串（落盘口径不变，也避开 ComboBox 的 SelectedValuePath 反射路径）。</summary>
    public AppTheme SelectedTheme
    {
        get => AppThemes.Find(Theme);
        set => Theme = value.Tag;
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

    /// <summary>播放音量（0~100）。播放组件按这个值同时设两个声道，换台才不会掉回 100%。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VolumeText))]
    public partial int Volume { get; set; } = 100;

    /// <summary>
    /// 音量条上那行百分比文字（"80%"）：由 Volume 派生，XAML 里 x:Bind 它。
    /// 显示值就该跟着数据走——不要在代码里 <c>VolumeText.Text = …</c> 去戳控件。
    /// </summary>
    public string VolumeText => Volume + "%";

    /// <summary>自动连播：改成这个值就自动落盘（SettingsViewModel 防抖 500ms），视频页的开关直接绑它。</summary>
    [ObservableProperty]
    public partial bool AutoPlay { get; set; }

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

    /// <summary>
    /// 清晰度档（空串=默认）：面板上那枚「清晰度」写它即防抖落盘，换台时新上场那页从这儿读。
    /// 存的是分辨率数字（"1080"/"720"…），这条视频没有那一档就自动降档（逻辑在舞台控件里）。
    /// </summary>
    [ObservableProperty]
    public partial string QualityKey { get; set; } = string.Empty;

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

    public void LoadFrom(AppSettings settings)
    {
        StartupPage = string.IsNullOrEmpty(settings.StartupPage) ? "Featured" : settings.StartupPage;
        Theme = AppThemes.Find(settings.Theme).Tag;
        PageTransitions = settings.PageTransitions;
        PageCache = settings.PageCache;
        SelectedPageCacheSize = PageCacheSizes.Find(settings.PageCacheSize);
        ApplyPrefetchKeys(settings.PrefetchPages);
        Volume = Math.Clamp(settings.Volume, 0, 100);
        AutoPlay = settings.AutoPlay;
        ImageAutoPlay = settings.ImageAutoPlay;
        ImageLoop = settings.ImageLoop;
        MiniWidth = Math.Clamp(settings.MiniWidth, 240, 3840);
        MiniHeight = Math.Clamp(settings.MiniHeight, 135, 2160);
        DanmakuOn = settings.DanmakuOn;
        DanmakuOpacity = Math.Clamp(settings.DanmakuOpacity, 0, 100);
        DanmakuRows = Math.Clamp(settings.DanmakuRows, 0, 2);
        DanmakuFont = Math.Clamp(settings.DanmakuFont, 0, 2);
        DanmakuSpeed = Math.Clamp(settings.DanmakuSpeed, 0, 2);
        VideoDiskCache = settings.VideoDiskCache;
        QualityKey = settings.QualityKey ?? string.Empty;
        CommentsPaneOpen = settings.CommentsPaneOpen;
        AiEnterSends = settings.AiEnterSends;
        AiPaneOpen = settings.AiPaneOpen;
        McpEnabled = settings.McpEnabled;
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

    public void SaveTo(AppSettings settings)
    {
        settings.StartupPage = StartupPage;
        settings.Theme = Theme;
        settings.PageTransitions = PageTransitions;
        settings.PageCache = PageCache;
        settings.PageCacheSize = SelectedPageCacheSize.Tag;
        settings.PrefetchPages = OrderedPrefetchKeys();
        settings.Volume = Volume;
        settings.AutoPlay = AutoPlay;
        settings.ImageAutoPlay = ImageAutoPlay;
        settings.ImageLoop = ImageLoop;
        settings.MiniWidth = MiniWidth;
        settings.MiniHeight = MiniHeight;
        settings.DanmakuOn = DanmakuOn;
        settings.DanmakuOpacity = DanmakuOpacity;
        settings.DanmakuRows = DanmakuRows;
        settings.DanmakuFont = DanmakuFont;
        settings.DanmakuSpeed = DanmakuSpeed;
        settings.VideoDiskCache = VideoDiskCache;
        settings.QualityKey = QualityKey;
        settings.CommentsPaneOpen = CommentsPaneOpen;
        settings.AiEnterSends = AiEnterSends;
        settings.AiPaneOpen = AiPaneOpen;
        settings.McpEnabled = McpEnabled;
        settings.PickerTab = PickerTab;
        settings.PickerHeight = PickerHeight;
        settings.CommentPickerTab = CommentPickerTab;
        settings.CommentPickerHeight = CommentPickerHeight;
    }
}
