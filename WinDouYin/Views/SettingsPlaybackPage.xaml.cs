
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
    /// 音量设置收在一张 <see cref="SoundCard"/> 展开卡里：卡面上是主音量条，展开区第一张是
    /// 统一音量、后面三路各自的音量条；定位展开区里的项时先替用户展开，否则滚过去只看到一张收着的卡。
    /// 总闸与三路副开关只留在 VM 里（生效系数仍按它们算），界面不再摆开关。
    /// </summary>
    FrameworkElement? ISettingsLocateTarget.FindLocateTarget(string key)
    {
        switch (key)
        {
            case "sound-master":
                SoundCard.IsExpanded = false;
                return SoundCard;
            case "sound-linked":
                SoundCard.IsExpanded = true;
                return SoundLinkedCard;
            case "sound-video":
            case "sound-live":
            case "sound-music":
                SoundCard.IsExpanded = true;
                return SoundCard;
            case "hardware-decoding":
                return HardwareDecodingCard;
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
