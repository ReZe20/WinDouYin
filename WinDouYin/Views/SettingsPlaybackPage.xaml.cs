
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.Service;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 设置二级页：播放与缓存。页名与页签由 <see cref="SettingsPage"/> 外壳负责。
/// 页面实例由 Frame 按 <c>NavigationCacheMode="Required"</c> 缓存。
/// </summary>
public sealed partial class SettingsPlaybackPage : Page, ISettingsLocateTarget
{
    public SettingsViewModel ViewModel { get; }

    /// <summary>
    /// 顶栏搜索框在设置页里命中这一条时来这儿找回那颗控件（键见 <see cref="SettingsSearchIndex"/>）。
    /// 音量四卡已收进一张 <see cref="SoundCard"/> 展开卡：总开关/总音量/统一音量在卡面上，
    /// 三路子项在展开区里——定位子项时顺手替用户展开，不然滚过去只看到一张收着的卡。
    /// </summary>
    FrameworkElement? ISettingsLocateTarget.FindLocateTarget(string key)
    {
        switch (key)
        {
            case "sound-master":
            case "sound-linked":
                SoundCard.IsExpanded = false;
                return SoundCard;
            case "sound-video":
            case "sound-live":
            case "sound-music":
                SoundCard.IsExpanded = true;
                return SoundCard;
            case "video-cache":
                return VideoCacheCard;
            default:
                return null;
        }
    }

    public SettingsPlaybackPage()
    {
        // 与设置外壳共用 App 持有的那一份 ViewModel
        var app = Application.Current as App;
        ViewModel = app?.ViewModel ?? new SettingsViewModel(new ConfigService());
        InitializeComponent();
        DataContext = this;
    }
}
