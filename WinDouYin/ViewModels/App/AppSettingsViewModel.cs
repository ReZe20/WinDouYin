using CommunityToolkit.Mvvm.ComponentModel;
using WinDouYin.Models;

namespace WinDouYin.ViewModels;

/// <summary>程序级设置：启动页面。</summary>
public partial class AppSettingsViewModel : ObservableObject
{
    /// <summary>下拉数据源：AppPages 注册表是唯一事实源，显示名由 AppPage.DisplayName 走 resw。</summary>
    public IReadOnlyList<AppPage> StartupPageOptions { get; } = AppPages.StartupChoices;

    /// <summary>启动页面 Tag，取值见 <see cref="AppPages.StartupChoices"/>。</summary>
    [ObservableProperty]
    public partial string StartupPage { get; set; } = "Featured";

    /// <summary>播放音量（0~100）。播放组件按这个值同时设两个声道，换台才不会掉回 100%。</summary>
    [ObservableProperty]
    public partial int Volume { get; set; } = 100;

    public void LoadFrom(AppSettings settings)
    {
        StartupPage = string.IsNullOrEmpty(settings.StartupPage) ? "Featured" : settings.StartupPage;
        Volume = Math.Clamp(settings.Volume, 0, 100);
    }

    public void SaveTo(AppSettings settings)
    {
        settings.StartupPage = StartupPage;
        settings.Volume = Volume;
    }
}
