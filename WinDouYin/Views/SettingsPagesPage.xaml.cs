
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.Service;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 设置二级页：页面。六件事各一枚开关/一格下拉/一排勾选：
/// · 切页动画——写的是整窗主 Frame 那层转场，消费方见主窗的 <c>ApplyPageTransitions</c>（关＝把 XAML 挂好的那套官方预设换成空集合）；
/// · 页面缓存与它的大小——管的是精选/直播/短剧各自的分类账能留几本，消费方是 <c>PageCachePolicy.MaxLedgers</c>；
/// · 主页封面与头像——个人主页那屏图落不落盘，消费方是 <see cref="ImageDiskCache"/>；
/// · 主页内容预读取——进主页要不要顺手把喜欢/收藏第一页也取回来，消费方是 <see cref="ProfilePrefetch"/>；
/// · 页面预读取——勾出来的键由 <see cref="PagePrefetch"/> 串行补进各自那本账。
/// 页名与页签由 <see cref="SettingsPage"/> 外壳负责；页面实例由 Frame 按 <c>NavigationCacheMode="Required"</c> 缓存。
/// </summary>
public sealed partial class SettingsPagesPage : Page, ISettingsLocateTarget
{
    public SettingsViewModel ViewModel { get; }

    public SettingsPagesPage()
    {
        // 与设置外壳共用 App 持有的那一份 ViewModel
        var app = Application.Current as App;
        ViewModel = app?.ViewModel ?? new SettingsViewModel(new ConfigService());
        InitializeComponent();
        DataContext = this;
    }

    /// <summary>顶栏搜索框在设置页里命中这一条时来这儿找回那颗控件（键见 <see cref="SettingsSearchIndex"/>）。</summary>
    FrameworkElement? ISettingsLocateTarget.FindLocateTarget(string key) => key switch
    {
        "page-transitions" => PageTransitionsCard,
        "page-cache" => PageCacheCard,
        "page-cache-size" => PageCacheSizeCard,
        "profile-image-cache" => ProfileImageCacheCard,
        "profile-tab-prefetch" => ProfileTabPrefetchCard,

        // 预读取是三张卡（精选/直播/短剧），登记表只占一条：跳过去就落在头一张上，整组都在视野里
        "page-prefetch" => PrefetchFeaturedCard,
        _ => null,
    };
}
