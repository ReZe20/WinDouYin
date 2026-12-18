
using WinDouYin.Contracts;
using System.ComponentModel;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Core;

namespace WinDouYin.Controls;

/// <summary>
/// 精选卡的静音预览（大卡/小卡都在指针悬停时才播）。
///
/// 取数不绕过应用那条链：<see cref="HttpRangeStream"/> 自备 UA/Referer、先 <c>PrimeAsync</c> 对质 CDN，
/// 再 <see cref="MediaSource.CreateFromStream"/> 交给 MF——和舞台同一个口径。失败就安静停住（网格里不弹错）。
///
/// **播放核与舞台同一个门面**（<see cref="StagePlayer"/>）：设置里「是否用显卡硬解」对卡片预览同样有效。
/// mpv 档画面从 <c>StageFrame</c>（ANGLE 零拷贝）出；libmpv 起不来才回退 MediaPlayerElement。
/// 之前这里自己 new 一枚 MediaPlayer，与舞台不是同一条链（舞台那次提交里就记着这条"尚未接入"）。
///
/// 收尸必须延后：MF 还在读最后几块时 Dispose 会把 RO_E_CLOSED 裹成 0xC000027B（舞台那边踩过，
/// 见 MfStageControl 的注释）。这里同样"摘源 → 3 秒后线程池 Dispose"。mpv 档不吃 Range 流
/// （libmpv 自己走 http），那条路没有源物要收。
/// </summary>
public sealed partial class FeaturedPreviewControl : UserControl
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source),
        typeof(string),
        typeof(FeaturedPreviewControl),
        new PropertyMetadata(string.Empty, OnSourceChanged));

    /// <summary>
    /// 播放核门面：mpv 出画走 <c>StageFrame</c>，回退档转发 <see cref="StagePlayer.Mf"/>。
    /// 业务侧只读 <see cref="StagePlayer.PlaybackSession"/>。
    /// </summary>
    private readonly StagePlayer _player = new(createBackend: false);

    /// <summary>进度一拍的来源：门面没有 PositionChanged（两套后端的形状不一样），自己按 100ms 读。</summary>
    private readonly DispatcherQueueTimer _progress;

    private int _version;
    private bool _loaded;
    private bool _loading;
    private bool _modeHooked;
    private HttpRangeStream? _stream;
    private MediaSource? _media;

    /// <summary>这一发源是否已经出过帧/元数据（OnOpened 置真，Play/Stop 清零）：模糊铺底只在出帧后露。</summary>
    private bool _opened;

    /// <summary>上一拍量到的画面自然尺寸，比例没变就不重摆媒体元素。</summary>
    private uint _fitWidth;
    private uint _fitHeight;

    /// <summary>声音跟不跟视频播放页那路（AppSettingsViewModel.VideoFactor）；false = 一律静音。</summary>
    private bool _followVideoVolume;

    public FeaturedPreviewControl()
    {
        InitializeComponent();

        // 起播只由悬停那一发显式 Play；换源本身不许自己跑（大卡/小卡都取消自动播放）。
        _player.Mf.AutoPlay = false;

        // 静音/出声的口径由 ApplySound 一次写全：默认档（FollowVideoVolume 关）与改之前
        // 走 Volume=0：mpv 与 MF 都吃这一笔，静音口径一条到底。
        ApplySound();

        // 循环：MF 走 IsLoopingEnabled、mpv 走 loop-file（SetLoop 两套都写）
        _player.SetLoop(true);
        _player.Ended += OnEnded;

        Video.SetMediaPlayer(_player.Mf);

        // 首帧/元数据到位那一拍：这时才量得到画面比例，也才轮到模糊铺底露脸（见 OnOpened）
        _player.Opened += OnOpened;
        ApplyFit();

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
            _player.AttachAngleSink(null);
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

    private bool _fitToVideo;

    /// <summary>
    /// 画面是「铺满格子、超出裁掉」（默认，卡面预览那一档）还是「按原比例整幅露出来，空缺留给模糊铺底」。
    /// 精选浮层卡片要后者：小卡封面格是竖版，横屏视频按铺满摆会把两边裁掉。
    /// 关着时与改之前逐像素一致（UniformToFill + 铺满对齐）。
    /// Uno 档没有 <c>NaturalVideoWidth/NaturalVideoHeight</c>（Uno0001），这一档强制按铺满走
    /// （与播放页 <c>VideoStageControl.LayoutVideo</c> 同一处理）。
    /// </summary>
    public bool FitToVideo
    {
        get => _fitToVideo;
        set
        {
            if (_fitToVideo == value)
            {
                return;
            }

            _fitToVideo = value;
            ApplyFit();
            FitIfNeeded(force: true);
        }
    }

    private string _coverSource = string.Empty;
    private int _coverVersion;

    /// <summary>
    /// 模糊铺底的来源（封面地址）。只在 <see cref="FitToVideo"/> 档用得上：视频按原比例居中后，
    /// 两侧/上下的空缺由这张封面糊图填上（与播放页同一套 <see cref="BlurCover"/> 管线、同一份缓存）。
    /// 给空串即清掉。图到手也要等视频真出帧才露，浮层第一帧仍然是那张清晰封面。
    /// </summary>
    public string CoverSource
    {
        get => _coverSource;
        set
        {
            if (string.Equals(_coverSource, value, StringComparison.Ordinal))
            {
                return;
            }

            _coverSource = value;
            LoadCover(value);
        }
    }

    /// <summary>
    /// 声音口径：false（默认）一律静音——网格卡面与别的浮卡预览都吃这条，别让它们突然出声；
    /// true 跟视频播放页那一路走：生效音量 = 总闸 × 视频副开关 × 视频音量
    /// （<see cref="ViewModels.AppSettingsViewModel.VideoFactor"/>）。播放页的音量条/静音钮改的就是
    /// 同一枚 <c>VideoVolume</c>，两边天然同步，落盘也归它（外层 500ms 防抖）。
    /// VM 变化的热应用挂在 <see cref="OnSettingsChanged"/>（Loaded 后才挂，与硬解开关同一处）。
    /// </summary>
    public bool FollowVideoVolume
    {
        get => _followVideoVolume;
        set
        {
            if (_followVideoVolume == value)
            {
                return;
            }

            _followVideoVolume = value;
            ApplySound();
        }
    }

    /// <summary>把声音口径落实到播放核：跟视频路档还要过卡片自己的声音开关（VideoPreviewSoundOn，
    /// 独立持久化，不写 VideoVolume——播放页的音量档不被卡片牵动）；过不了闸或静音档一律写死静音。</summary>
    private void ApplySound()
    {
        WinDouYin.ViewModels.AppSettingsViewModel vm = AppSettings();
        if (_followVideoVolume && vm.VideoPreviewSoundOn)
        {
            if (_player.Native is null)
            {
                _player.Mf.IsMuted = false;
            }

            _player.Volume = vm.VideoFactor;
            return;
        }

        // mpv 档不要动 Mf.IsMuted：WinRT MediaPlayer 的静音会落到应用的音频会话组上，
        // 把前台舞台的 mpv 一起静音。只把这一枚 StagePlayer 的音量写 0 即可。
        if (_player.Native is null)
        {
            _player.Mf.IsMuted = true;
        }

        _player.Volume = 0;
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
        // 图文 / 文章是伪协议，不是可播地址：预览只出封面，绝不进播放器。
        // 放进去的话原生 open 拿到 imagepost://，FFmpeg 报 Protocol not found，
        // 随后就是那串 abort（0xc000027b / E_ABORT）。
        if (url.Length == 0
            || url.StartsWith(MfStageControl.ImageScheme, StringComparison.Ordinal)
            || url.StartsWith(MfStageControl.ArticleScheme, StringComparison.Ordinal))
        {
            control.Stop();
            return;
        }

        if (control._loaded)
        {
            control.Play(url);
        }
    }

    /// <summary>
    /// 预览会话按需建：控件在页面构造期就存在（推荐页两张浮卡各一枚），
    /// 没人悬停时不该先占一条 mpv 解码会话——那会直接顶破槽位池的容量口径。
    /// </summary>
    private void EnsureBackendForPlayback()
    {
        if (_player.Native is not null)
        {
            return;
        }

        if (!_player.EnsureBackend())
        {
            return;
        }

        ApplyDecodingMode(reloadCurrent: false);
    }

    private async void Play(string url)
    {
        int version = ++_version;
        _loading = true;
        EnsureBackendForPlayback();
        StopCurrent();

        // 换源这一拍：铺底先收（换卡/收缩演的是封面），画面比例重新量（下一条可能是另一个比例）
        _opened = false;
        Backdrop.Visibility = Visibility.Collapsed;
        _fitWidth = 0;
        _fitHeight = 0;
        FitContent();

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
            if (_player.Software)
            {
                // mpv 自己发 http（UA/Referer 已在实例选项里，见 MediaHttp），
                // 少一次 PrimeAsync 往返，悬停到出画更快。
                media = null;
            }
            else
            {
#if HAS_UNO
                // Skia 档没有 MediaSource.CreateFromStream（当场抛的桩）：悬停预览直接吃地址，mpv 自己走 http，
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

            // 源交给门面：mpv 只吃地址；MF 回退档落到 MediaPlayerElement 认的那枚 MediaPlayer,
            // 并把这条 Range 流一起带上。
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
        _opened = false;
        _fitWidth = 0;
        _fitHeight = 0;
        StopCurrent();

        // 收卡即退会话：预览卡不是槽位池的一部分，收起后还留着一条解码
        // 会让「进程内 mpv」永远比池内多两枚（推荐页两张浮卡各一枚）。
        _player.DetachNative(disposeOwned: true);
        SyncVideoVisibility();

        _progress.Stop();
        Backdrop.Visibility = Visibility.Collapsed;
        FitContent();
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
    /// 播完兜底：mpv 循环由 loop-file 管，一般走不到这里；MF 档靠 <c>Mf.IsLoopingEnabled</c>。
    /// 拆台/换源之后源已摘掉（<see cref="StagePlayer.Source"/> 为 null），迟到的 Ended 不会把刚停的流又叫起来。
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

    // ===== 画面比例与模糊铺底 =====

    /// <summary>
    /// 视频出帧（MF 的 MediaOpened / mpv 的 Opened）那一拍：这时量得到自然尺寸，
    /// 按原比例摆好媒体元素，并把模糊铺底露出来。出帧之前铺底收着，底下那张清晰封面照旧。
    /// </summary>
    private void OnOpened()
    {
        if (!_loaded)
        {
            return;
        }

        _opened = true;
        FitIfNeeded(force: true);

        if (Backdrop.Source is not null)
        {
            Backdrop.Visibility = Visibility.Visible;
        }
    }

    private void OnFrameSizeChanged(object sender, SizeChangedEventArgs e) => FitIfNeeded(force: true);

    /// <summary>
    /// 按当下量到的画面比例重摆媒体元素。比例没变就不重排（进度那一拍每 100ms 会来问一次）。
    /// 源已摘（换卡/拆台）时不读 PlaybackSession —— 它随旧条目一起走了，迟到读会抛 ObjectDisposedException
    /// （与播放页 LayoutVideo 的 SessionLive 同一条教训）。
    /// </summary>
    private void FitIfNeeded(bool force = false)
    {
        if (!_fitToVideo)
        {
            return;
        }

#if HAS_UNO
        // Uno 的 MediaPlaybackSession 没有 NaturalVideoWidth/NaturalVideoHeight（Uno0001），量不到比例；
        // ApplyFit 在这一档已把口径退回铺满，这里什么都不用做。
        _ = force;
#else
        if (_player.Source is null)
        {
            return;
        }

        uint width = _player.PlaybackSession.NaturalVideoWidth;
        uint height = _player.PlaybackSession.NaturalVideoHeight;
        if (!force && width == _fitWidth && height == _fitHeight)
        {
            return;
        }

        _fitWidth = width;
        _fitHeight = height;
        FitContent();
#endif
    }

    /// <summary>
    /// 把视频元素缩到画面在格子里 Uniform 适配的实际尺寸并居中，画面表面就只盖住画面本身，
    /// 四周让给 <c>Backdrop</c>。和播放页 LayoutVideo 同一笔账。
    /// 比例还不知道时不能居中（元素按内容量出来的尺寸会溢出格子），退回铺满那一档。
    /// </summary>
    private void FitContent()
    {
        if (!_fitToVideo)
        {
            return;
        }

        double availWidth = Frame.ActualWidth;
        double availHeight = Frame.ActualHeight;
        if (_fitWidth > 0 && _fitHeight > 0 && availWidth > 0 && availHeight > 0)
        {
            double scale = Math.Min(availWidth / _fitWidth, availHeight / _fitHeight);
            SetBoxes(measured: true, _fitWidth * scale, _fitHeight * scale);
            return;
        }

        SetBoxes(measured: false, double.NaN, double.NaN);
    }

    /// <summary>媒体元素那对尺寸与对齐：量到比例才居中定尺寸，量不到就撑满格子（不溢出）。</summary>
    private void SetBoxes(bool measured, double width, double height)
    {
        HorizontalAlignment horizontal = measured ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        VerticalAlignment vertical = measured ? VerticalAlignment.Center : VerticalAlignment.Stretch;

        Video.Width = width;
        Video.Height = height;
        Video.HorizontalAlignment = horizontal;
        Video.VerticalAlignment = vertical;

        StageFrame.Width = width;
        StageFrame.Height = height;
        StageFrame.HorizontalAlignment = horizontal;
        StageFrame.VerticalAlignment = vertical;
    }

    /// <summary>
    /// 两档的静态口径：Stretch 只由档位决定（铺满档 UniformToFill、按比例档 Uniform），
    /// 尺寸与对齐交给 <see cref="FitContent"/> 按「量没量到画面比例」摆。
    /// </summary>
    private void ApplyFit()
    {
        bool fit = _fitToVideo;
#if HAS_UNO
        fit = false;
#endif
        Stretch stretch = fit ? Stretch.Uniform : Stretch.UniformToFill;
        Video.Stretch = stretch;
        StageFrame.Stretch = stretch;   // 与 MediaPlayerElement 同义：UniformToFill 裁切铺满、Uniform 按比例收

        if (fit)
        {
            FitContent();
            return;
        }

        SetBoxes(measured: false, double.NaN, double.NaN);
    }

    /// <summary>
    /// 铺底图装载。BlurCover 内部有 LRU（与播放页共用同一条），命中时几乎同步回来。
    /// 版本号防换卡时旧图后到；拿到图也不急着露，等 <see cref="OnOpened"/>（视频真出帧）。
    /// </summary>
    private async void LoadCover(string url)
    {
        int version = ++_coverVersion;
        if (url.Length == 0)
        {
            Backdrop.Source = null;
            Backdrop.Visibility = Visibility.Collapsed;
            return;
        }

        ImageSource? image = null;
        try
        {
            image = await BlurCover.LoadAsync(url);
        }
        catch (Exception ex)
        {
            // 铺底拿不到不影响播放（BlurCover 自己多数时候已经吞了，Uno 档那条路可能抛 URL 非法）
            MfLog.Write("app: 精选预览铺底失败 " + ex.GetType().Name + " · " + ex.Message);
        }

        if (version != _coverVersion)
        {
            return;
        }

        Backdrop.Source = image;
        Backdrop.Visibility = _opened && image is not null ? Visibility.Visible : Visibility.Collapsed;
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
        else if (_followVideoVolume && e.PropertyName is nameof(ViewModels.AppSettingsViewModel.SoundOn)
            or nameof(ViewModels.AppSettingsViewModel.MasterVolume)
            or nameof(ViewModels.AppSettingsViewModel.VideoSoundOn)
            or nameof(ViewModels.AppSettingsViewModel.VideoVolume)
            or nameof(ViewModels.AppSettingsViewModel.VideoPreviewSoundOn))
        {
            // 播放页/设置页/卡片开关动了声音账（总闸三枚、视频音量或卡片预览开关）：补一发
            ApplySound();
        }
    }

    /// <summary>
    /// 解码模式落地：MF 档 → MediaPlayerElement 自己渲染（系统可以走 DXVA）；
    /// mpv 档 → ANGLE 出口出画，MF 那条源当场清掉（不清它还在后台硬解）。
    /// 换内核要重开当前地址：预览是静音循环、没有续播点，直接从头起一遍即可。
    /// </summary>
    private void ApplyDecodingMode(bool reloadCurrent)
    {
        bool software = !AppSettings().UseHardwareDecoding;
        bool changed = _player.Software != software;

        _player.SetMode(software);

        // 出画口按后端实际状态挂：mpv 走 ANGLE 零拷贝出口
        bool mpvAngle = _player.Software;
        _player.AttachAngleSink(mpvAngle ? StageFrame : null);

        SyncVideoVisibility();

        if (reloadCurrent && changed && Source is { Length: > 0 } && _loaded)
        {
            Play(Source);
        }
    }

    /// <summary>视频层只在 MF 硬解档露脸：软解档画面归帧出口，mpv 档画面归 ANGLE 出画口。</summary>
    private void SyncVideoVisibility()
    {
        bool mpvAngle = _player.Software;
        Video.Visibility = _player.Software || mpvAngle ? Visibility.Collapsed : Visibility.Visible;
        StageFrame.Visibility = mpvAngle ? Visibility.Visible : Visibility.Collapsed;
    }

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

        // 自然尺寸有时比 Opened 晚一拍才落地（软解档尤其），借这 100ms 的节拍补量
        FitIfNeeded();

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
