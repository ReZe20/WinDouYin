
using System.ComponentModel;
using System.IO;
using Microsoft.UI.Xaml;
using Windows.Storage.Pickers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using WinDouYin.Converters;
using WinDouYin.Controls;
using WinDouYin.Service;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 设置二级页：播放与缓存。页名与页签由 <see cref="SettingsPage"/> 外壳负责。
/// 页面实例由 Frame 按 <c>NavigationCacheMode="Required"</c> 缓存。
/// </summary>
public sealed partial class SettingsPlaybackPage : Page, ISettingsLocateTarget
{
    /// <summary>选格对表时的重入闸：批量摆 <c>IsChecked</c> 会把 <c>Checked</c> 抬起来。</summary>
    private bool _syncingBackdrop;

    public SettingsViewModel ViewModel { get; }

    /// <summary>
    /// 顶栏搜索框在设置页里命中这一条时来这儿找回那颗控件（键见 <see cref="SettingsSearchIndex"/>）。
    /// 音量设置收在一张 <see cref="SoundCard"/> 展开卡里：卡面上是主音量条，展开区第一张是
    /// 统一音量、后面三路各自的音量条；定位展开区里的项时先替用户展开，否则滚过去只看到一张收着的卡。
    /// 总闸与三路副开关只留在 VM 里（生效系数仍按它们算），界面不再摆开关。
    /// 背景板同理：卡面上就是当前档的预览与名字，选项在展开区，定位到它时不替用户展开——
    /// 卡面已经说清了"现在是哪一档"。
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
            case "stage-backdrop":
                return StageBackdropCard;
            case "high-performance-playback":
                return HighPerformancePlaybackCard;
            case "default-quality":
                return DefaultQualityCard;
            case "playlist-edge-mode":
                return PlaylistEdgeModeCard;
            case "history-resume":
                return HistoryResumeCard;

            case "hardware-decoding":
                return HardwareDecodingCard;
            case "decode-gpu":
                return DecodeGpuCard;
            case "video-super-resolution":
                VideoSuperResolutionCard.IsExpanded = true;
                return VideoSuperResolutionModeCard;
            case "video-super-resolution-scale":
                VideoSuperResolutionCard.IsExpanded = true;
                return VideoSuperResolutionScaleCard;
            case "auto-crop-blackbars":
                return AutoCropBlackBarsCard;
            case "crop-engine":
                AutoCropBlackBarsCard.IsExpanded = true;
                return CropEngineCard;
            case "crop-gpu":
                AutoCropBlackBarsCard.IsExpanded = true;
                return CropGpuCard;
            case "clear-crop-cache":
                return ClearCropCacheCard;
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

        // 画质滑杆的拇指气泡默认吐下标（0…4），换成档名（"1080P" / "2160P"）。
        // Slider.ThumbToolTipValueConverter 不是依赖属性、XAML 里设不了，只能在这一拍挂上
        // （与播放条那几枚滑杆同一做法，见 MfStageControl 的 SecondsToolTipConverter）。
        DefaultQualitySlider.ThumbToolTipValueConverter = new QualityTierToolTipConverter();

#if HAS_UNO
        // Uno 主舞台默认走 mpv SW 出帧，没有 gl_video 的 GL 着色器链；这一档不摆超分卡。
        HighPerformancePlaybackCard.Visibility = Visibility.Collapsed;
        VideoSuperResolutionCard.Visibility = Visibility.Collapsed;
#endif

        // 页面是 Frame 缓存的（Required）：订阅挂在 Loaded/Unloaded 上，离开就摘，回来再接
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ViewModel.AppSettingsVM.PropertyChanged += OnAppSettingsChanged;
        ViewModel.AppSettingsVM.VideoSuperResolutionIssueDetected += OnVideoSuperResolutionIssueDetected;
        ViewModel.AppSettingsVM.RefreshVideoSuperResolutionWarning();
        SyncBackdropTiles();
        SyncBackdropImageOptions();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.AppSettingsVM.PropertyChanged -= OnAppSettingsChanged;
        ViewModel.AppSettingsVM.VideoSuperResolutionIssueDetected -= OnVideoSuperResolutionIssueDetected;
    }

    /// <summary>选到驱动未开启/缺失的 NVIDIA 档时，用 TeachingTip 明确说明原因，而不是只靠图标 tooltip。</summary>
    private void OnVideoSuperResolutionIssueDetected()
    {
        string warning = ViewModel.AppSettingsVM.VideoSuperResolutionWarning;
        if (string.IsNullOrEmpty(warning))
        {
            return;
        }

        VideoSuperResolutionTeachingTip.Target = VideoSuperResolutionComboBox;
        VideoSuperResolutionTeachingTip.Subtitle = warning;
        VideoSuperResolutionTeachingTip.IsOpen = true;
    }

    /// <summary>别处改了这枚值（装载、切换预设、以后别处再添入口）就把单选摆回去；空名字是整盘刷新。</summary>
    private void OnAppSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        bool all = string.IsNullOrEmpty(e.PropertyName);
        if (all || e.PropertyName == nameof(AppSettingsViewModel.StageBackdrop))
        {
            SyncBackdropTiles();
        }

        if (all || e.PropertyName is nameof(AppSettingsViewModel.StageBackdrop)
            or nameof(AppSettingsViewModel.StageBackdropImage)
            or nameof(AppSettingsViewModel.StageBackdropImageMode))
        {
            SyncBackdropImageOptions();
        }
    }

    /// <summary>
    /// 「图片」那一档的上传入口。WinUI 3 桌面必须把本窗 hwnd 递给选择器，否则
    /// PickSingleFileAsync 直接抛 COMException（与 MessagesPanel 选图同一条）；Skia 档没有句柄可取，
    /// 那一段用 HAS_UNO 摘掉。只存绝对路径，不复制文件——用户挪走了就当作没选。
    /// </summary>
    private async void OnPickBackdropImage(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
#if !HAS_UNO
            WinRT.Interop.InitializeWithWindow.Initialize(picker,
                Microsoft.UI.Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId));
#endif
            foreach (string ext in new[] { ".jpg", ".jpeg", ".png", ".bmp", ".webp", ".gif" })
            {
                picker.FileTypeFilter.Add(ext);
            }

            Windows.Storage.StorageFile? file = await picker.PickSingleFileAsync();
            if (file is not null)
            {
                ViewModel.AppSettingsVM.StageBackdropImage = file.Path;
            }
        }
        catch (Exception ex)
        {
            // 选择器弹不出来别把设置页带崩；路径没变，界面仍是上一张图
            System.Diagnostics.Debug.WriteLine("选背景图失败：" + ex.Message);
        }
    }

    private void OnClearBackdropImage(object sender, RoutedEventArgs e) =>
        ViewModel.AppSettingsVM.StageBackdropImage = string.Empty;

    /// <summary>
    /// 清除视频裁剪缓存：删磁盘上的 <c>crop-cache.*</c> 并丢掉当前进程里按 URL
    /// 记下的自动裁剪结果。按钮做完短暂显示结果，避免连点；不影响视频下载缓存。
    /// </summary>
    private async void OnClearCropCacheClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
        {
            return;
        }

        object? original = button.Content;
        button.IsEnabled = false;
        int removed = CropCacheService.Clear();
        button.Content = removed > 0 ? $"已清除 {removed} 项" : "没有可清除的缓存";
        await Task.Delay(1500);
        button.Content = original;
        button.IsEnabled = true;
    }

    /// <summary>点四种填充方案里的某一格：写回 VM（预览与四个播放页都绑着同一枚 Tag）。</summary>
    private void OnBackdropFillChecked(object sender, RoutedEventArgs e)
    {
        if (_syncingBackdrop || sender is not RadioButton { Tag: string mode })
        {
            return;
        }

        ViewModel.AppSettingsVM.StageBackdropImageMode = mode;
    }

    /// <summary>
    /// 图片设置面板的可见性与对表：只有选中「图片」那一档才展开；上传好图之后才把四种填充方案亮出来
    /// （没图时四个预览都是空的，摆出来没意义）。填充单选走 BackdropFillGrid，与档位单选互不相干。
    /// </summary>
    private void SyncBackdropImageOptions()
    {
        var vm = ViewModel.AppSettingsVM;
        bool isImage = string.Equals(vm.StageBackdrop, StageBackdrops.ImageTag, StringComparison.Ordinal);
        bool hasImage = !string.IsNullOrWhiteSpace(vm.StageBackdropImage);

        BackdropImageOptions.Visibility = isImage ? Visibility.Visible : Visibility.Collapsed;
        BackdropImageHint.Visibility = hasImage ? Visibility.Collapsed : Visibility.Visible;
        BackdropFillChoices.Visibility = hasImage ? Visibility.Visible : Visibility.Collapsed;
        BackdropImagePlaceholder.Visibility = hasImage ? Visibility.Collapsed : Visibility.Visible;
        ClearBackdropImageButton.IsEnabled = hasImage;
        BackdropImageName.Text = hasImage ? Path.GetFileName(vm.StageBackdropImage) : string.Empty;

        _syncingBackdrop = true;
        foreach (UIElement child in BackdropFillGrid.Children)
        {
            if (child is RadioButton { Tag: string mode } radio)
            {
                radio.IsChecked = string.Equals(mode, vm.StageBackdropImageMode, StringComparison.Ordinal);
            }
        }

        _syncingBackdrop = false;
    }

    /// <summary>
    /// 「纯色」那一格：点一次（哪怕已经选中）就把调色板弹出来。颜色本身是 TwoWay 绑在
    /// <c>ColorPicker.Color</c> 上的，这里只管把 Flyout 放到格子上——RadioButton 没有自带的
    /// Flyout 属性（它继承 ButtonBase），所以走 <c>FlyoutBase.AttachedFlyout</c> 这条。
    /// </summary>
    private void OnCustomTileClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement tile)
        {
            FlyoutBase.ShowAttachedFlyout(tile);
        }
    }

    /// <summary>点了某一格：写回 VM（防抖落盘与四个播放页的 x:Bind 都在这条链上）。</summary>
    private void OnBackdropChecked(object sender, RoutedEventArgs e)
    {
        if (_syncingBackdrop || sender is not RadioButton { Tag: string tag })
        {
            return;
        }

        ViewModel.AppSettingsVM.StageBackdrop = tag;
    }

    /// <summary>
    /// 每一格第一次落到界面上时对一次表。展开卡收着时它里面的格子虽然已经建好，但 <c>Loaded</c>
    /// 要等真的进到可视树才抬起来——装载那一下页面还没展开，得靠这里把"当前档"补上。
    /// </summary>
    private void OnBackdropTileLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag } tile)
        {
            _syncingBackdrop = true;
            tile.IsChecked = string.Equals(tag, ViewModel.AppSettingsVM.StageBackdrop, StringComparison.Ordinal);
            _syncingBackdrop = false;
        }
    }

    /// <summary>
    /// 把 VM 里那枚 Tag 摆到对应那一格上；对不上的（脏值）一格都不选，等 VM 那头收敛。
    /// </summary>
    private void SyncBackdropTiles()
    {
        string tag = ViewModel.AppSettingsVM.StageBackdrop;

        _syncingBackdrop = true;
        foreach (UIElement child in BackdropGrid.Children)
        {
            if (child is RadioButton { Tag: string tileTag } tile)
            {
                tile.IsChecked = string.Equals(tileTag, tag, StringComparison.Ordinal);
            }
        }

        _syncingBackdrop = false;
    }
}
