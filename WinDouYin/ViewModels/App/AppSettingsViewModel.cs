
using WinDouYin.Contracts;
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

    /// <summary>播放页背景板：取值为 <see cref="StageBackdrops.Choices"/> 的 Tag，改它即防抖落盘。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedStageBackdrop))]
    public partial string StageBackdrop { get; set; } = StageBackdrops.DefaultTag;

    /// <summary>
    /// 「纯色」那一档的颜色（默认黑，也就是原来那档"纯黑"）：调色板写它，预览与四个播放页跟着换，
    /// 落盘走同一条防抖。存 <see cref="Color"/> 是为了直接接 <c>ColorPicker.Color</c>，
    /// 进 json 时由 <see cref="ToHex"/> 转成 <c>#AARRGGBB</c>。
    /// </summary>
    [ObservableProperty]
    public partial Color StageBackdropColor { get; set; } = Colors.Black;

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
    /// 清晰度档（空串=默认）：面板上那枚「清晰度」写它即防抖落盘，换台时新上场那页从这儿读。
    /// 存的是分辨率数字（"1080"/"720"…），这条视频没有那一档就自动降档（逻辑在舞台控件里）。
    /// </summary>
    [ObservableProperty]
    public partial string QualityKey { get; set; } = string.Empty;

    // ==== 硬解开关（设置 → 播放与缓存）====

    /// <summary>
    /// 要不要用显卡硬解视频（默认开）：改它即防抖落盘，并触发舞台热切换解码内核
    /// （换后端 + 重新加载当前视频，位置与播/停都留着）。设置卡已写明这条提示。
    /// </summary>
    [ObservableProperty]
    public partial bool UseHardwareDecoding { get; set; } = true;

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
        _suppressVolumeLink = false;
        VolumeLinked = settings.VolumeLinked;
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
        // 盘上认不出来的 Tag（手改的 json、以后删掉的档）在这儿就收敛成默认档，别让它一路透到控件里
        StageBackdrop = StageBackdrops.Find(settings.StageBackdrop).Tag;
        StageBackdropColor = ParseColor(settings.StageBackdropColor);
        StageBackdropImage = settings.StageBackdropImage ?? string.Empty;
        StageBackdropImageMode = StageBackdrops.FindFill(settings.StageBackdropImageMode).Tag;
        PlaylistEdgeMode = PlaylistEdgeModes.Find(settings.PlaylistEdgeMode).Tag;
        QualityKey = settings.QualityKey ?? string.Empty;
        UseHardwareDecoding = settings.UseHardwareDecoding;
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
        settings.Volume = VideoVolume;   // 旧键镜像：视频那路同步回 Volume，旧版读它不脱节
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
        settings.StageBackdrop = StageBackdrop;
        settings.StageBackdropColor = ToHex(StageBackdropColor);
        settings.StageBackdropImage = StageBackdropImage;
        settings.StageBackdropImageMode = StageBackdropImageMode;
        settings.PlaylistEdgeMode = PlaylistEdgeMode;
        settings.QualityKey = QualityKey;
        settings.UseHardwareDecoding = UseHardwareDecoding;
        settings.CommentsPaneOpen = CommentsPaneOpen;
        settings.AiEnterSends = AiEnterSends;
        settings.AiPaneOpen = AiPaneOpen;
        settings.McpEnabled = McpEnabled;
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
