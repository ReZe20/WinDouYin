using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.ComponentModel;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace WinDouYin.Controls;

/// <summary>
/// 直播卡悬停时的静音预览。源是宫格条目里那档 H.264 预览地址（热门流的主 HLS
/// 常是 H.265/bytevc1，系统没装 HEVC 解码时只有声音、视频面始终 0x0）。
///
/// 播放核走 <see cref="StagePlayer"/>（2026-11-25 起全应用视频面统一由 mpv 接管）：
/// mpv 档画面从 <c>MpvAngleFrame</c>（ANGLE 零拷贝）出，MF 回退档才用 MediaPlayerElement。
/// 播放器按需创建——占位卡不悬停就不建，避免宫格里每张卡各养一枚解码器。
/// 首帧到之前只压透明度，不拿 Collapsed 把元素移出布局——视频面不进布局时可能一直不激活。
///
/// 全页只留一枚（与精选页/hover 浮层同一口径）：模板里只摆占位，
/// 换卡时改 <see cref="Source"/>，收起时置空。
/// </summary>
public sealed partial class LivePreviewControl : UserControl
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source),
        typeof(string),
        typeof(LivePreviewControl),
        new PropertyMetadata(string.Empty, OnSourceChanged));

    private StagePlayer? _core;
    private bool _loaded;
    private bool _sizeLogged;

    /// <summary>声音跟不跟直播间那路（AppSettingsViewModel.LiveFactor）；false = 一律静音（默认口径）。</summary>
    private bool _followLiveVolume;

    /// <summary>VM 的声音账变化（总闸两枚/直播副开关/直播音量）热应用，挂解随 Loaded/Unloaded 成对。</summary>
    private bool _soundHooked;

    /// <summary>
    /// 声音口径：false（默认）一律静音——宫格悬停预览别突然出声；true 跟直播间观看页那一路走：
    /// 生效音量 = 总闸 × 直播副开关 × 直播音量（<see cref="ViewModels.AppSettingsViewModel.LiveFactor"/>），
    /// 直播间音量条改的就是同一枚 LiveVolume，两边天然同步，落盘也归它（外层 500ms 防抖）。
    /// </summary>
    public bool FollowLiveVolume
    {
        get => _followLiveVolume;
        set
        {
            if (_followLiveVolume == value)
            {
                return;
            }

            _followLiveVolume = value;
            if (_core is { } core)
            {
                ApplySound(core);
            }
        }
    }

    /// <summary>把声音口径落实到播放器：跟直播路档还要过卡片自己的声音开关（LivePreviewSoundOn，
    /// 独立持久化，不写 LiveVolume——直播间的音量档不被卡片牵动）；过不了闸或静音档一律写死静音。</summary>
    private void ApplySound(StagePlayer player)
    {
        ViewModels.AppSettingsViewModel vm = ((App)Application.Current).ViewModel.AppSettingsVM;
        player.Volume = _followLiveVolume && vm.LivePreviewSoundOn ? vm.LiveFactor : 0;
    }

    private void HookSoundSettings()
    {
        if (_soundHooked)
        {
            return;
        }

        _soundHooked = true;
        ((App)Application.Current).ViewModel.AppSettingsVM.PropertyChanged += OnSoundSettingChanged;
    }

    private void UnhookSoundSettings()
    {
        if (!_soundHooked)
        {
            return;
        }

        _soundHooked = false;
        ((App)Application.Current).ViewModel.AppSettingsVM.PropertyChanged -= OnSoundSettingChanged;
    }

    private void OnSoundSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_followLiveVolume && e.PropertyName is nameof(ViewModels.AppSettingsViewModel.SoundOn)
            or nameof(ViewModels.AppSettingsViewModel.MasterVolume)
            or nameof(ViewModels.AppSettingsViewModel.LiveSoundOn)
            or nameof(ViewModels.AppSettingsViewModel.LiveVolume)
            or nameof(ViewModels.AppSettingsViewModel.LivePreviewSoundOn))
        {
            // 直播间/设置页/卡片开关动了声音账：预览跟着补一发（还没起播就只是记下口径，Play 时再应用）
            if (_core is { } core)
            {
                ApplySound(core);
            }
        }
    }

    public LivePreviewControl()
    {
        InitializeComponent();

        // 直播页不一定进过视频页（那边才会 MfLog.Open）；预览自己开一次，
        // 这样只在直播页悬停也能把诊断写进 mf.log。
        MfLog.Open();

        Video.SizeChanged += (_, e) =>
        {
            if (!_sizeLogged && e.NewSize.Width > 0 && e.NewSize.Height > 0)
            {
                _sizeLogged = true;
                MfLog.Write($"app: 直播预览元素尺寸 {e.NewSize.Width:F0}x{e.NewSize.Height:F0}");
            }
        };

        Loaded += (_, _) =>
        {
            _loaded = true;
            HookSoundSettings();
            MfLog.Write($"app: 直播预览 Loaded · 元素 {Video.ActualWidth:F0}x{Video.ActualHeight:F0}");

            // 源可能在控件进树之前就下发了（ShowGrowCard 是同步连着做的）：
            // 这里按当前源重新装一次，确保元素初始化之后真的拿到这条地址。
            if (Source is { Length: > 0 } url)
            {
                Play(url);
            }
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            UnhookSoundSettings();
            Stop();
            _core?.AttachAngleSink(null);
        };
    }

    public string Source
    {
        get => (string)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not LivePreviewControl control)
        {
            return;
        }

        string url = e.NewValue as string ?? string.Empty;
        if (url.Length == 0)
        {
            control.Stop();
            return;
        }

        if (control._loaded)
        {
            control.Play(url);
        }
    }

    /// <summary>按需建播放核：占位卡不进树、不悬停就一枚都不建（宫格里几十张卡全是占位）。</summary>
    private StagePlayer EnsureCore()
    {
        if (_core is { } existing)
        {
            return existing;
        }

        StagePlayer core = new(DispatcherQueue);
        Video.SetMediaPlayer(core.Mf);
        core.SetMode(!((App)Application.Current).ViewModel.AppSettingsVM.UseHardwareDecoding);
        core.Opened += () => DispatcherQueue.TryEnqueue(OnOpened);
        core.Failed += detail => DispatcherQueue.TryEnqueue(() => OnFailed(detail));
        core.StateChanged += () => DispatcherQueue.TryEnqueue(OnStateChanged);
        _core = core;
        MfLog.Write("app: 直播预览播放核 → " + core.Backend);
        return core;
    }

    private void Play(string url)
    {
        try
        {
            StagePlayer core = EnsureCore();
            Fade(0);

            bool mpv = core.Backend == PlaybackBackend.Mpv;
            MpvAngleFrame.Visibility = mpv ? Visibility.Visible : Visibility.Collapsed;
            Video.Visibility = mpv ? Visibility.Collapsed : Visibility.Visible;
            core.AttachAngleSink(mpv ? MpvAngleFrame : null);

            // mpv 自己取流（地址直给）；MF 回退档才要 MediaSource。直播流没有总时长，与候选页那条
            // 「先 Range 预热再当 mp4 播」的路不是一回事。
            core.Open(mpv ? null : MediaSource.CreateFromUri(new Uri(url)), url);
            core.Play();
            ApplySound(core);
            MfLog.Write("app: 直播预览起播 " + url.Length + " 字符 · " + SafeHost(url) + " · " + core.Backend);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 直播预览起播抛了 " + ex.GetType().Name + " · " + ex.Message);
            Fade(0);
        }
    }

    private void OnOpened()
    {
        StagePlayer? core = _core;
        if (core is null)
        {
            return;
        }

        MediaPlaybackState state = core.PlaybackSession.PlaybackState;
        MfLog.Write("app: 直播预览出画面 · " + state);

        // 只在真正 Playing 时才把视频层露出来：MediaOpened 时还常常是 Paused/Buffering，
        // 这一拍就露会先闪一块黑面。真播起来由 OnStateChanged 拉透明度。
        if (state == MediaPlaybackState.Playing)
        {
            Fade(1);
        }
        else
        {
            // 设完源立刻 Play 那一发偶尔赶在源真正落地之前，会停在第一帧（舞台那边同一条兜底）
            core.Play();
            MfLog.Write("app: 直播预览开出来是 " + state + "，补一发 Play");
        }
    }

    private void OnFailed(string detail)
    {
        Fade(0);
        MfLog.Write("app: 直播预览失败 " + detail);
    }

    /// <summary>兜底：Opened 与首帧不同步的来源，只要真进了 Playing 就把视频层露出来。</summary>
    private void OnStateChanged()
    {
        StagePlayer? core = _core;
        if (core is null)
        {
            return;
        }

        MediaPlaybackState state = core.PlaybackSession.PlaybackState;
        MfLog.Write($"app: 直播预览状态 {state} · {core.PlaybackSession.Position.TotalSeconds:F2}s");

        if (state == MediaPlaybackState.Playing)
        {
            Fade(1);
        }
    }

    private void Fade(double opacity)
    {
        if (_core?.Backend == PlaybackBackend.Mpv)
        {
            MpvAngleFrame.Opacity = opacity;
        }
        else
        {
            Video.Opacity = opacity;
        }
    }

    private void Stop()
    {
        bool hadSource = _core?.Source is not null;
        Fade(0);
        try
        {
            if (_core is { } core)
            {
                core.Pause();
                core.Close();
            }

            if (hadSource)
            {
                MfLog.Write("app: 直播预览停源");
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 直播预览停源抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private static string SafeHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.Host : "?";
}