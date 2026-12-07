#if !HAS_UNO
using System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinDouYin.Controls;

namespace WinDouYin.Diagnostics;

/// <summary>
/// 本地文件裁剪验收窗：静音、独立窗口，只走 NativeStageBackend 的同一条
/// native 出画 + B2-Lite 全片统计链路，用来肉眼确认 final rect 是否真的落到画面。
/// </summary>
internal sealed class LocalCropProbeWindow : Window
{
    private readonly NativeStageBackend _backend;
    private readonly MpvAnglePresenter _presenter;

    public LocalCropProbeWindow(string path)
    {
        MfLog.Open();
        Title = "WinDouYin · 本地裁剪验收（静音）";
        _presenter = new MpvAnglePresenter
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        Content = new Grid
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Black),
            Children = { _presenter },
        };

        _backend = new NativeStageBackend();
        _backend.AttachAngleSink(_presenter);
        _backend.SetAudioEnabled(false);
        _backend.SetVolume(0.0);
        _backend.SetAutoCropEnabled(true);
        _backend.SetB2LiteShadowUrl(path);
        _backend.Open(path, 0.0, StagePlayIntent.Play, forceReload: false, cacheKey: null);

        AppWindow.ResizeClient(new SizeInt32(900, 520));
        Closed += (_, _) => _backend.Dispose();
    }
}
#endif