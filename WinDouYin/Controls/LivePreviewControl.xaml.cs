using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.ComponentModel;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace WinDouYin.Controls;

/// <summary>
/// 直播卡悬停时的静音预览。源是宫格条目里那档 H.264 预览地址（热门流的主 HLS
/// 常是 H.265/bytevc1，系统没装 HEVC 解码时只有声音、视频面始终 0x0），直接用
/// <see cref="MediaSource.CreateFromUri"/> 交给 MF/libVLC —— 直播流没有总时长，
/// 与 <see cref="FeaturedPreviewControl"/> 那条"先 Range 预热再当 mp4 播"的路不是一回事。
///
/// 播放器用 MediaPlayerElement 自己那一个（与舞台实况视频同一条路，见 MfStageControl.UpdateLiveVideo）：
/// 设完 Source 再取 <see cref="MediaPlayerElement.MediaPlayer"/> 起播；那个元素还没给出播放器时
/// 不要自己 SetMediaPlayer 硬塞，等下一拍重试。首帧到之前只压透明度，不拿 Collapsed 把元素
/// 移出布局——视频面不进布局时可能一直不激活。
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

    private MediaPlayer? _player;
    private bool _loaded;
    private int _playerWait;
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
            if (_player is { } player)
            {
                ApplySound(player);
            }
        }
    }

    /// <summary>把声音口径落实到播放器：跟直播路档还要过卡片自己的声音开关（LivePreviewSoundOn，
    /// 独立持久化，不写 LiveVolume——直播间的音量档不被卡片牵动）；过不了闸或静音档一律写死静音。</summary>
    private void ApplySound(MediaPlayer player)
    {
        ViewModels.AppSettingsViewModel vm = ((App)Application.Current).ViewModel.AppSettingsVM;
        if (_followLiveVolume && vm.LivePreviewSoundOn)
        {
            player.IsMuted = false;
            player.Volume = vm.LiveFactor;
            return;
        }

        player.IsMuted = true;
        player.Volume = 0;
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
            if (_player is { } player)
            {
                ApplySound(player);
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

    private void Play(string url)
    {
        try
        {
            Video.Opacity = 0;
            Video.Source = MediaSource.CreateFromUri(new Uri(url));
            MfLog.Write($"app: 直播预览 Play · 元素 {Video.ActualWidth:F0}x{Video.ActualHeight:F0}"
                + $" · player={(Video.MediaPlayer is null ? "无" : "有")}"
                + $" · source={(Video.Source is null ? "无" : "有")}");

            if (Video.MediaPlayer is not { } player)
            {
                // 元素还没给出播放器：等它一拍再试（同舞台实况那条路的兜底），最多两次
                if (_playerWait++ < 2)
                {
                    MfLog.Write("app: 直播预览元素还没给出播放器，等一拍");
                    DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                    {
                        if (_loaded && Source is { Length: > 0 } current)
                        {
                            Play(current);
                        }
                    });
                }
                else
                {
                    MfLog.Write("app: 直播预览元素始终没给出播放器");
                }

                return;
            }

            _playerWait = 0;
            Attach(player);

            // 与舞台实况视频同口径：元素 XAML 已写 AutoPlay=True，这里不要再把它按回 false；
            // 只补不循环，声音按当前口径（默认静音，FollowLiveVolume 开时跟直播间那路），Play 照发
            //（源真正落地后自动起播那一拍不会等我们的手动调用）。
            player.IsLoopingEnabled = false;
            ApplySound(player);
            player.Play();
            MfLog.Write("app: 直播预览起播 " + url.Length + " 字符 · " + SafeHost(url));
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 直播预览起播抛了 " + ex.GetType().Name + " · " + ex.Message);
            Video.Opacity = 0;
        }
    }

    /// <summary>播放器是元素自己的；换源/重进时按对象认一次，事件只订一份。</summary>
    private void Attach(MediaPlayer player)
    {
        if (ReferenceEquals(_player, player))
        {
            return;
        }

        Detach();
        _player = player;
        player.MediaOpened += OnMediaOpened;
        player.MediaFailed += OnMediaFailed;
        player.PlaybackSession.PlaybackStateChanged += OnPlaybackStateChanged;
    }

    private void Detach()
    {
        if (_player is not { } player)
        {
            return;
        }

        player.MediaOpened -= OnMediaOpened;
        player.MediaFailed -= OnMediaFailed;
        player.PlaybackSession.PlaybackStateChanged -= OnPlaybackStateChanged;
        _player = null;
    }

    private void OnMediaOpened(MediaPlayer sender, object args) => DispatcherQueue.TryEnqueue(() =>
    {
        MediaPlaybackState state = sender.PlaybackSession.PlaybackState;
        MfLog.Write("app: 直播预览出画面 · " + state);

        // 只在真正 Playing 时才把视频层露出来：MediaOpened 时还常常是 Paused/Buffering，
        // 这一拍就露会先闪一块黑面。真播起来由 OnPlaybackStateChanged 拉透明度。
        if (state == MediaPlaybackState.Playing)
        {
            Video.Opacity = 1;
        }
        else
        {
            // 设完源立刻 Play 那一发偶尔赶在源真正落地之前，会停在第一帧（舞台那边同一条兜底）
            sender.Play();
            MfLog.Write("app: 直播预览开出来是 " + state + "，补一发 Play");
        }
    });

    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        Video.Opacity = 0;
        MfLog.Write("app: 直播预览失败 " + args.Error + " · " + args.ErrorMessage);
    });

    /// <summary>兜底：MediaOpened 与首帧不同步的来源，只要真进了 Playing 就把视频层露出来。</summary>
    private void OnPlaybackStateChanged(MediaPlaybackSession sender, object args)
    {
        MfLog.Write($"app: 直播预览状态 {sender.PlaybackState} · {sender.Position.TotalSeconds:F2}s");

        if (sender.PlaybackState == MediaPlaybackState.Playing)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (Video.Opacity < 1)
                {
                    Video.Opacity = 1;
                    MfLog.Write("app: 直播预览亮相 · " + sender.Position.TotalSeconds.ToString("F2") + "s");
                }
            });
        }
    }

    private void Stop()
    {
        bool hadSource = Video.Source is not null;
        Video.Opacity = 0;
        _playerWait = 0;
        try
        {
            _player?.Pause();
            Video.Source = null;
            if (hadSource)
            {
                MfLog.Write("app: 直播预览停源");
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 直播预览停源抛了 " + ex.GetType().Name + " · " + ex.Message);
        }

        Detach();
    }

    private static string SafeHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.Host : "?";
}
