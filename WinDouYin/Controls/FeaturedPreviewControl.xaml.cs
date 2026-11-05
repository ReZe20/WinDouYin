
using WinDouYin.Contracts;
using System.ComponentModel;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Media.Core;

namespace WinDouYin.Controls;

/// <summary>
/// 精选卡的静音预览（大卡/小卡都在指针悬停时才播）。
///
/// 取数不绕过应用那条链：<see cref="HttpRangeStream"/> 自备 UA/Referer、先 <c>PrimeAsync</c> 对质 CDN，
/// 再 <see cref="MediaSource.CreateFromStream"/> 交给 MF——和舞台同一个口径。失败就安静停住（网格里不弹错）。
///
/// **播放核与舞台同一个门面**（<see cref="StagePlayer"/>）：设置里「是否用显卡硬解」对卡片预览同样有效。
/// 开硬解走 MediaPlayerElement（系统可以 DXVA），关硬解换 libVLC 纯 CPU 软解、帧由 <c>SoftwareFrame</c> 接手；
/// 之前这里自己 new 一枚 MediaPlayer，关硬解时卡片照旧硬解（舞台那次提交里就记着这条"尚未接入"）。
///
/// 收尸必须延后：MF 还在读最后几块时 Dispose 会把 RO_E_CLOSED 裹成 0xC000027B（舞台那边踩过，
/// 见 MfStageControl 的注释）。这里同样"摘源 → 3 秒后线程池 Dispose"。软解档不吃 Range 流
/// （libVLC 自己走 http），那条路没有源物要收。
/// </summary>
public sealed partial class FeaturedPreviewControl : UserControl
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source),
        typeof(string),
        typeof(FeaturedPreviewControl),
        new PropertyMetadata(string.Empty, OnSourceChanged));

    /// <summary>
    /// 播放核门面：硬解转发 <see cref="StagePlayer.Mf"/>（挂在 MediaPlayerElement 上），
    /// 软解转发 libVLC 并把帧画到 <c>SoftwareFrame</c>。业务侧只读 <see cref="StagePlayer.PlaybackSession"/>。
    /// </summary>
    private readonly StagePlayer _player = new();

    /// <summary>进度一拍的来源：门面没有 PositionChanged（两套后端的形状不一样），自己按 100ms 读。</summary>
    private readonly DispatcherQueueTimer _progress;

    private int _version;
    private bool _loaded;
    private bool _loading;
    private bool _modeHooked;
    private HttpRangeStream? _stream;
    private MediaSource? _media;

    public FeaturedPreviewControl()
    {
        InitializeComponent();

        // 起播只由悬停那一发显式 Play；换源本身不许自己跑（大卡/小卡都取消自动播放）。
        _player.Mf.AutoPlay = false;

        // 静音：硬解那条改 IsMuted，软解那条只能靠 Volume=0（libVLC 的 Mute 在部分 aout 上不生效，
        // 见 VlcPlayback / HANDOVER §41）；门面的 Volume 两套后端一起转，0 就是两边都静音。
        _player.Mf.IsMuted = true;
        _player.Volume = 0;

        // 硬解档自己循环（MediaEnded 不抛）；软解档没有 loop 开关，靠 Ended 回零重起，见 OnEnded
        _player.Mf.IsLoopingEnabled = true;
        _player.Ended += OnEnded;

        Video.SetMediaPlayer(_player.Mf);

        _progress = DispatcherQueue.CreateTimer();
        _progress.Interval = TimeSpan.FromMilliseconds(100);
        _progress.Tick += (_, _) => ReportProgress();

        // Element 自己的 Loaded/首次拿到尺寸都可能晚于外层控件：源先落下、呈现器后到，
        // 悬停那一发就会停在首帧等下一次交互。这两条各补一拍。
        Video.Loaded += (_, _) => EnsurePlaying();
        Video.SizeChanged += (_, _) => EnsurePlaying();

        Loaded += (_, _) =>
        {
            _loaded = true;
            HookDecodingMode();
            EnsurePlaying();
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            UnhookDecodingMode();
            Stop();
        };
        Bar.Visibility = Visibility.Collapsed;
        TimeText.Visibility = Visibility.Collapsed;
    }

    public string Source
    {
        get => (string)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <summary>播放位置（0..1）变化，已在 UI 线程。浮层模板里那条可拖的进度标尺靠它走——
    /// 标尺不在本控件里（浮层要单独吃指针、别的不吃），所以只把数往外给。</summary>
    public event EventHandler<double>? ProgressChanged;

    /// <summary>按比例定位预览的播放位置（浮层拖进度标尺用）。时长还没量到就不动。</summary>
    public void Seek(double ratio)
    {
        double total = _player.PlaybackSession.NaturalDuration.TotalSeconds;
        if (!(total > 0))
        {
            return;
        }

        _player.PlaybackSession.Position = TimeSpan.FromSeconds(Math.Clamp(ratio, 0, 1) * total);
    }

    /// <summary>预览的自然时长（秒）；还没量到就是 0。浮层拖动提示按它把比例换算成时长。</summary>
    public double DurationSeconds => _player.PlaybackSession.NaturalDuration.TotalSeconds;

    public static readonly DependencyProperty ShowProgressProperty = DependencyProperty.Register(
        nameof(ShowProgress),
        typeof(bool),
        typeof(FeaturedPreviewControl),
        new PropertyMetadata(true));

    /// <summary>
    /// 播起来之后摆不摆底部的时间与 2px 进度条。大卡悬停预览要（官方悬停态有进度）；
    /// 精选浮层不用——它的封面下角被点赞/时长两枚角标占着，时间那行压上去就是两行字叠一张图。
    /// 浮层要的是可拖的进度（见页面模板 GrowSeekHost），不走这一支。
    /// </summary>
    public bool ShowProgress
    {
        get => (bool)GetValue(ShowProgressProperty);
        set => SetValue(ShowProgressProperty, value);
    }

    /// <summary>
    /// 确保当前源在播。源先到、Element 后挂上时用它补一拍；
    /// 已经出过画面就只是再喊一次 Play，不会重新装载。
    /// 源为空时什么都不做——大卡/小卡都不在没有悬停时自动起播。
    /// </summary>
    private void EnsurePlaying()
    {
        if (!_loaded || _loading || Source is not { Length: > 0 } source)
        {
            return;
        }

        if (_player.Source is null)
        {
            Play(source);
            return;
        }

        _player.Play();
    }

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FeaturedPreviewControl control)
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

    private async void Play(string url)
    {
        int version = ++_version;
        _loading = true;
        StopCurrent();
        if (ShowProgress)
        {
            TimeText.Visibility = Visibility.Visible;
            Bar.Visibility = Visibility.Visible;
            Bar.Value = 0;
            TimeText.Text = string.Empty;
        }

        HttpRangeStream? stream = null;
        MediaSource? media = null;
        try
        {
            if (_player.Software && _player.Backend != PlaybackBackend.MfSoftware)
            {
                // libVLC 自己发 http（UA/Referer 已在实例参数里，见 VlcRuntime），
                // 少一次 PrimeAsync 往返，悬停到出画更快。
                // **MF 软解实验档不在此列**：它不会自己取流，必须复用这条 Range 流桥成 IStream。
                media = null;
            }
            else
            {
#if HAS_UNO
                // Skia 档没有 MediaSource.CreateFromStream（当场抛的桩）：悬停预览直接吃地址，libVLC 自己走 http，
                // 这一档不做 Range 预热，也就没有"先取首块再交播放器"的那笔提前量。
                media = MediaSource.CreateFromUri(new Uri(url));
                if (version != _version)
                {
                    MediaSources.Release(media);
                    return;
                }
#else
                stream = new HttpRangeStream(url);
                await stream.PrimeAsync();
                if (version != _version)
                {
                    stream.Dispose();
                    return;
                }

                media = MediaSource.CreateFromStream(stream.AsRandomAccessStream(), "video/mp4");
                if (version != _version)
                {
                    MediaSources.Release(media);
                    stream.Dispose();
                    return;
                }
#endif
            }

            _stream = stream;
            _media = media;

            // 源交给门面：硬解落到 MediaPlayerElement 认的那枚 MediaPlayer；
            // libVLC 只吃地址；MF 软解实验档额外借用这条 Range 流（IStream 桥接）。
            _player.Open(media, url, stream);
            _player.Play();
            _progress.Start();
        }
        catch (Exception ex)
        {
            // 预览失败不打扰网格：把源撤了，封面继续显示
            MfLog.Write("app: 精选预览装载失败 " + ex.GetType().Name + " · " + ex.Message);
            try
            {
                MediaSources.Release(media);
                stream?.Dispose();
            }
            catch
            {
                // 忽略
            }

            if (version == _version)
            {
                Bar.Visibility = Visibility.Collapsed;
                TimeText.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            // 只有还是当前这一发才清装载标记；被换源/停源顶掉时新的一发已经接过去了
            if (version == _version)
            {
                _loading = false;
            }
        }
    }

    private void Stop()
    {
        _version++;
        _loading = false;
        StopCurrent();
        _progress.Stop();
        Bar.Visibility = Visibility.Collapsed;
        TimeText.Visibility = Visibility.Collapsed;
    }

    private void StopCurrent()
    {
        _progress.Stop();
        try
        {
            _player.Pause();
            _player.Source = null;   // 元素与底层 Player 保持同一份源
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 精选预览停源抛了 " + ex.GetType().Name + " · " + ex.Message);
        }

        MediaSource? media = _media;
        HttpRangeStream? stream = _stream;
        _media = null;
        _stream = null;
        if (media is null && stream is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(3000).ConfigureAwait(false);
            try
            {
                MediaSources.Release(media);
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 精选预览旧源释放抛了 " + ex.GetType().Name + " · " + ex.Message);
            }

            try
            {
                stream?.Dispose();
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 精选预览旧流释放抛了 " + ex.GetType().Name + " · " + ex.Message);
            }
        });
    }

    /// <summary>
    /// 软解档播完：libVLC 没有 loop 开关，回零再起。硬解档靠 <c>Mf.IsLoopingEnabled</c>，
    /// 那条路 MediaEnded 不抛，压根走不到这里。拆台/换源之后源已摘掉（<see cref="StagePlayer.Source"/>
    /// 为 null），迟到的 Ended 不会把刚停的流又叫起来。
    /// </summary>
    private void OnEnded()
    {
        if (!_player.Software || _player.Source is null)
        {
            return;
        }

        _player.PlaybackSession.Position = TimeSpan.Zero;
        _player.Play();
    }

    // ===== 解码模式 =====

    /// <summary>进树时对一次表，并盯住设置页那枚开关（运行期热切换与舞台同一套）。</summary>
    private void HookDecodingMode()
    {
        if (_modeHooked)
        {
            return;
        }

        _modeHooked = true;
        AppSettings().PropertyChanged += OnSettingsChanged;
        ApplyDecodingMode(reloadCurrent: false);
    }

    private void UnhookDecodingMode()
    {
        if (!_modeHooked)
        {
            return;
        }

        _modeHooked = false;
        AppSettings().PropertyChanged -= OnSettingsChanged;
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModels.AppSettingsViewModel.UseHardwareDecoding))
        {
            ApplyDecodingMode(reloadCurrent: true);
        }
    }

    /// <summary>
    /// 解码模式落地：开 → MediaPlayerElement 自己渲染（系统可以走 DXVA）；关 → libVLC --avcodec-hw=none，
    /// 画面由 <c>SoftwareFrame</c> 接手，MF 那条源当场清掉（不清它还在后台硬解）。
    /// 换内核要重开当前地址：预览是静音循环、没有续播点，直接从头起一遍即可。
    /// </summary>
    private void ApplyDecodingMode(bool reloadCurrent)
    {
        bool software = !AppSettings().UseHardwareDecoding;
        bool changed = _player.Software != software;

        _player.SetMode(software);
        _player.AttachSink(software ? SoftwareFrame : null);
        if (!software)
        {
            SoftwareFrame.Clear();
        }

        SyncVideoVisibility();

        if (reloadCurrent && changed && Source is { Length: > 0 } && _loaded)
        {
            Play(Source);
        }
    }

    /// <summary>视频层只在硬解档露脸：软解档的画面归帧出口，MediaPlayerElement 收起来免得压一块黑面。</summary>
    private void SyncVideoVisibility() =>
        Video.Visibility = _player.Software ? Visibility.Collapsed : Visibility.Visible;

    private static ViewModels.AppSettingsViewModel AppSettings() =>
        ((App)Application.Current).ViewModel.AppSettingsVM;

    // ===== 进度 =====

    private void ReportProgress()
    {
        if (!_loaded)
        {
            _progress.Stop();
            return;
        }

        double total = _player.PlaybackSession.NaturalDuration.TotalSeconds;
        if (!(total > 0))
        {
            return;
        }

        double position = _player.PlaybackSession.Position.TotalSeconds;
        double ratio = Math.Clamp(position / total, 0, 1);
        string text = Clock(position) + " / " + Clock(total);

        if (Bar.Visibility == Visibility.Visible)
        {
            Bar.Value = ratio;
            TimeText.Text = text;
        }

        // 浮层那条标尺也靠这一拍更新（它的 2px 条在页面模板里，不归本控件摆）
        ProgressChanged?.Invoke(this, ratio);
    }

    private static string Clock(double seconds)
    {
        int whole = (int)Math.Max(0, seconds);
        int hours = whole / 3600;
        int minutes = whole % 3600 / 60;
        int secs = whole % 60;
        return hours > 0
            ? $"{hours}:{minutes:00}:{secs:00}"
            : $"{minutes:00}:{secs:00}";
    }
}
