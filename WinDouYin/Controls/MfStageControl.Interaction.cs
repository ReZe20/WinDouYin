using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using SkiaSharp.Views.Windows;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using WinDouYin.Memory;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinDouYin.Contracts;
using WinDouYin.Service;
using WinRT.Interop;

namespace WinDouYin.Controls;

public sealed partial class MfStageControl
{
    // ===== 视频画面右键菜单 =====
    /// <summary>图文帖没有视频文件，保存与重载置灰；其余操作照常。</summary>
    private void OnVideoContextMenuOpening(object? sender, object e)
    {
        if (_tornDown)
        {
            VideoContextMenu.Hide();
            return;
        }

        bool video = ImageGallery.Visibility != Visibility.Visible
            && _playing.Length > 0
            && !_playing.StartsWith(ImageScheme, StringComparison.Ordinal);
        CtxSaveVideo.IsEnabled = video;
        CtxReload.IsEnabled = video;
    }

    /// <summary>
    /// 视频信息：标题 / 分割线 + 两枚规格标签 / 作者 / ID / 画面 / 时长 / 清晰度 / 音频 / 发布时间 / 计数 / 链接，
    /// 主按钮复制链接、次按钮复制 ID。与右侧「详情」页共用 TopicText 与 PlaySpec，不另立口径。
    /// </summary>
    private async void OnContextVideoInfoClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown)
        {
            return;
        }

        bool image = ImageGallery.Visibility == Visibility.Visible;
        double total = _player.PlaybackSession.NaturalDuration.TotalSeconds;
        string quality = Quality.CurrentLabel;
        if (quality.Length == 0 || quality == "清晰度")
        {
            quality = "默认";
        }

        string id = ItemId ?? string.Empty;
        string title = OrDash(Desc);
        bool hasTitle = !string.IsNullOrWhiteSpace(Desc);

        // 标题里的 #话题：主题强调色、可点（点了去顶栏搜索），与画面左下 / 右侧「详情」页同一份解析。
        // 有话题就关掉选中——可选中那一档会把指针先交给选择器，链接点不动。
        InfoTitleText.IsTextSelectionEnabled = !TopicText.HasTag(title);
        TopicText.Fill(InfoTitleText, title, plain: null, onTopic: OnInfoTopicClick);

        // 标题下方那条 WinUI 分割线随标题在；两枚主题色实底标签只认「当前正在播的那条流」，
        // 分辨率与它对应的码率都齐才一起摆（认不出/图文帖/没给码率就整排不摆，不拿卡片声明值凑）。
        (string resolution, string bitRate) = VideoDetailPanel.PlaySpec(Qualities, _playing, Source);
        IReadOnlyList<VideoQualityTag> qualityTags = VideoDetailPanel.QualityTagsOf(Qualities, _playing, Source);
        // 原画没有码率：分辨率那枚单摆（「原始上传文件」），码率那枚收掉
        bool original = VideoDetailPanel.CurrentKey(Qualities, _playing, Source) == VideoQuality.OriginalKey;
        bool specs = resolution.Length > 0 && (bitRate.Length > 0 || original);
        InfoResolutionTagText.Text = specs ? resolution : string.Empty;
        InfoBitRateTagText.Text = specs ? bitRate : string.Empty;
        InfoResolutionTag.Visibility = specs ? Visibility.Visible : Visibility.Collapsed;
        InfoBitRateTag.Visibility = bitRate.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        InfoSpecTags.Visibility = specs ? Visibility.Visible : Visibility.Collapsed;
        InfoQualityTags.SetTags(qualityTags);
        InfoTitleDivider.Visibility = hasTitle ? Visibility.Visible : Visibility.Collapsed;
        InfoSpecBlock.Visibility = hasTitle || specs || qualityTags.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        InfoAuthorText.Text = OrDash(Author);
        InfoIdText.Text = OrDash(id);
        // 视频条的分辨率已经由上面那枚标签按「当前播放流」展示，这行只留给图文帖的图片张数
        InfoFrameText.Text = image ? "图文帖 · " + ImageCount() + " 张" : string.Empty;
        Visibility frameVisibility = image ? Visibility.Visible : Visibility.Collapsed;
        InfoFrameLabel.Visibility = frameVisibility;
        InfoFrameText.Visibility = frameVisibility;
        InfoDurationText.Text = image || total <= 0 ? "—" : FormatTime(total);
        // 有档位表就让上面那排标签说事（当前档主题色实底）；没有档位数据时留这行文字兜底
        InfoQualityText.Text = image ? "—" : quality;
        Visibility qualityRowVisibility = qualityTags.Count > 0
            ? Visibility.Collapsed
            : Visibility.Visible;
        InfoQualityLabel.Visibility = qualityRowVisibility;
        InfoQualityText.Visibility = qualityRowVisibility;
        // 视频压缩方式来自容器解析（mp4 视频轨）：解析中 label 常驻、内容区转圈；
        // 解析完成但认不出时保留 label，用「—」占位；图文/文章帖整行不摆。
        bool codecVideo = !image && _playing.Length > 0 && !IsArticleSource(_playing);
        InfoCodecText.Text = !codecVideo
            ? string.Empty
            : _videoCodecBusy
                ? string.Empty
                : _videoCodecInfo.Length > 0 ? _videoCodecInfo : "—";
        Visibility codecRowVisibility = codecVideo ? Visibility.Visible : Visibility.Collapsed;
        Visibility codecRingVisibility = codecVideo && _videoCodecBusy
            ? Visibility.Visible
            : Visibility.Collapsed;
        InfoCodecLabel.Visibility = codecRowVisibility;
        InfoCodecRing.IsActive = codecRingVisibility == Visibility.Visible;
        InfoCodecRing.Visibility = codecRingVisibility;
        InfoCodecText.Visibility = codecVideo && !_videoCodecBusy
            ? Visibility.Visible
            : Visibility.Collapsed;
        // 音频参数来自容器解析（mp4 音轨 / 图文 BGM 的 mp3 帧头），没解析出来整行不摆
        InfoAudioText.Text = _audioInfo;
        Visibility audioVisibility = string.IsNullOrWhiteSpace(_audioInfo)
            ? Visibility.Collapsed
            : Visibility.Visible;
        InfoAudioLabel.Visibility = audioVisibility;
        InfoAudioText.Visibility = audioVisibility;
        InfoTimeText.Text = OrDash(TimeText);
        InfoStatsText.Text = "赞 " + CountText.Format(DiggRaw)
            + " · 评 " + CountText.Format(CommentRaw)
            + " · 藏 " + CountText.Format(CollectRaw)
            + " · 转 " + CountText.Format(ShareRaw);
        InfoLinkText.Text = id.Length > 0 ? "https://www.douyin.com/video/" + id : "—";

        // 原画体积：只认「正在播的那条就是原画」且探测有结果；两枚一起收放，不留「—」占位
        string originalSize = IsPlayingOriginal() ? _originalSizeText : string.Empty;
        Visibility originalVisibility = originalSize.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        InfoOriginalSizeText.Text = originalSize;
        InfoOriginalSizeLabel.Visibility = originalVisibility;
        InfoOriginalSizeText.Visibility = originalVisibility;

        if (VideoInfoDialog.XamlRoot is null)
        {
            VideoInfoDialog.XamlRoot = XamlRoot;
        }

        try
        {
            // 对话框不跟主窗运行期主题翻：显示前刷一次（Uno 的 ContentDialog 没有 Opening 事件，两档统一走这条）
            VideoInfoDialog.RequestedTheme = App.GetPopupTheme();
            ContentDialogResult result = await VideoInfoDialog.ShowAsync();
            if (_tornDown)
            {
                return;
            }

            if (result == ContentDialogResult.Primary)
            {
                CopyShareLink();
            }
            else if (result == ContentDialogResult.Secondary)
            {
                CopyVideoId();
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 视频信息弹窗打不开 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>
    /// 信息对话框里点了 #话题：先把这张卡收掉（与作者名那条同一个口径，别盖在新页上面），
    /// 再走外壳那条搜索老路——词填进顶栏、收建议面板、记历史、进搜索页。
    /// </summary>
    private void OnInfoTopicClick(string topic)
    {
        try
        {
            VideoInfoDialog.Hide();   // WinUI 的 ContentDialog 没有 IsOpen，没开着时 Hide 也无害
        }
        catch (InvalidOperationException)
        {
        }

        (App.Shell as MainWindow)?.SearchFromShell(topic);
    }

    private static string OrDash(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "—" : value;

    private void OnContextOpenBrowserClick(object sender, RoutedEventArgs e)
    {
        if (!TryShareLink(out string link))
        {
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 打不开浏览器 " + ex.GetType().Name + " · " + ex.Message);
            Toast("打不开浏览器：" + ex.Message);
        }
    }

    /// <summary>
    /// 保存视频：先弹「下载视频」对话框挑清晰度与保存位置，再按选中的那条流整段拉下来。
    /// 下载走 HttpRangeStream 同一套 UA/Referer，Range 不吃时的远端地址也能整段拉；
    /// 进度与取消挂在顶栏那颗下载图标上（<see cref="DownloadTracker"/>），界面这边只报两句话。
    /// </summary>
    private async void OnContextSaveVideoClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown)
        {
            return;
        }

        string url = _playing;
        if (url.Length == 0 || url.StartsWith(ImageScheme, StringComparison.Ordinal))
        {
            Toast("这条没有可保存的视频文件");
            return;
        }

        try
        {
            // 档位表与保存位置都归对话框那边的 VM 管：界面只摆控件，值一律 x:Bind 到 VM。
            // 正在播的那条不在档位表里（缓存地址、默认流对不上）时，ForVideo 会补一档「当前播放」。
            ViewModels.DownloadDialogViewModel vm = ViewModels.DownloadDialogViewModel.ForVideo(
                Qualities, url, Source, DurationMs, Desc, Author, ItemId, AppSettings().DownloadFolder,
                IsOriginalUrl(url) ? _originalBytes : 0);
            if (vm.Options.Count == 0)
            {
                Toast("这条没有可保存的视频文件");
                return;
            }

            var dialog = new DownloadDialog(vm)
            {
                // UserControl 里弹对话框必须显式给 XamlRoot；主题在 ShowAsync 之前刷一次
                // （Uno 的 ContentDialog 没有 Opening 事件，两档统一走这条）。
                XamlRoot = XamlRoot,
                RequestedTheme = App.GetPopupTheme(),
            };

            ContentDialogResult result = await dialog.ShowAsync();
            if (_tornDown || result != ContentDialogResult.Primary || vm.Selected is not { } choice)
            {
                return;
            }

            // 用户挑过的目录记住，下一发默认还落这里；切预设不该把它拽回系统「视频」。
            AppSettings().DownloadFolder = vm.FolderPath;

            string path = DiskSave.UniquePath(vm.FolderPath, vm.BaseName, ".mp4");
            // 进度与取消都交给顶栏那颗下载图标（点开是进度表）：一条 35 分钟的视频能下几十兆，只靠 2.5 秒就收的 Toast
            // 既看不见走到哪，也没有一处能把它停下（上一版只能关程序）。
            DownloadJob job = DownloadTracker.Begin(Path.GetFileName(path));
            var progress = new Progress<WinDouYin.Service.DownloadTick>(job.Report);

            ToastBusy("正在保存视频");
            try
            {
                await HttpRangeStream.DownloadToFileAsync(choice.Url, path, progress, job.Token);
                job.Finish(path);
                if (!_tornDown)
                {
                    Toast("视频已保存：" + path);
                }
            }
            catch (Exception ex)
            {
                job.Fail(ex.Message);
                throw;
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 保存视频失败 " + ex.GetType().Name + " · " + ex.Message);
            if (!_tornDown)
            {
                Toast("保存失败：" + ex.Message);
            }
        }
    }

    private void CopyVideoId()
    {
        string id = ItemId ?? string.Empty;
        if (id.Length == 0)
        {
            Toast("这条还没拿到 id");
            return;
        }

        Windows.ApplicationModel.DataTransfer.DataPackage pkg = new();
        pkg.SetText(id);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
        Toast("视频 ID 已复制：" + id);
    }

    private void OnContextSystemShareClick(object sender, RoutedEventArgs e) => _ = OpenSystemShareAsync();

    /// <summary>重新装载当前地址：先记住位置与播/停状态，再让 Load 走一遍完整开流（缓存命中会很快）。</summary>
    private void OnContextReloadClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown)
        {
            return;
        }

        string url = _playing;
        if (url.Length == 0 || url.StartsWith(ImageScheme, StringComparison.Ordinal))
        {
            Toast("这条没有可重载的视频");
            return;
        }

        // 重载的进行中由舞台中央那枚 StageLoading 圈表示（Load() 会亮），这里不再弹一句话，
        // 免得画面上同时出现两枚转圈。
        ReloadCurrent();
    }

    /// <summary>记住位置与播/停状态后重开一遍当前地址（右键重载、硬解热切换都走它）。</summary>
    private void ReloadCurrent(double? positionOverride = null, double? totalOverride = null, bool? pausedOverride = null)
    {
        string url = _playing;
        var session = _player.PlaybackSession;
        double position = positionOverride ?? session.Position.TotalSeconds;
        double total = totalOverride ?? session.NaturalDuration.TotalSeconds;
        if (_ended || session.PlaybackState == MediaPlaybackState.None)
        {
            // 播完后 native 的 Position 是墙钟值，可能已经超过总时长；
            // 继续按它记续播会让重载/切档直接 seek 回末尾，又立刻 Ended。
            position = 0;
        }

        if (position > 0 && total > 0.5 && position < total - 0.5)
        {
            RememberProgress(url, position, total);
        }

        _pauseNextLoad = pausedOverride ?? (session.PlaybackState == MediaPlaybackState.Paused);
        _forceReloadNext = true;   // 重开就是重开：同 URL 暖槽复用不能把它吞掉
        _playing = string.Empty;
        Load(url);
    }

    private void OnContextCopyLinkClick(object sender, RoutedEventArgs e) => CopyShareLink();

    private void TogglePlayPause()
    {
        if (_tornDown || _player.Source is null)
        {
            return;
        }

        var session = _player.PlaybackSession;
        if (session.PlaybackState == MediaPlaybackState.Playing && !_ended)
        {
            // 用户主动暂停：趁位置还在，先把进度发出去。
            ReportPlayProgress(ItemId, force: true);
            _player.Pause();
        }
        else
        {
            // 用户点播放：这一发“保持暂停”的收尾账就此作废，别在 Playing 那一拍又按回去。
            _stayPaused = false;

            // 播完后的恢复入口：清闸、回零、重新起表。否则 _ended 会一直挡着
            // RefreshTransport，画面就算被 native presenter 重新渲染，进度条也不动。
            if (_ended || session.PlaybackState == MediaPlaybackState.None)
            {
                _ended = false;
                session.Position = TimeSpan.Zero;
                ResetEndedProgress();
                _transport.Start();
            }

            _player.Play();
        }

        UpdatePlayPauseGlyph();
    }

    private void UpdateTimeLabel()
    {
        if (_tornDown)
        {
            return;
        }

        double total = _player.PlaybackSession.NaturalDuration.TotalSeconds;
        double seconds = _player.PlaybackSession.Position.TotalSeconds;
        TimeLabel.Text = total > 0 ? FormatTime(seconds) + " / " + FormatTime(total) : FormatTime(seconds);
    }

    /// <summary>秒 → mm:ss，满一小时给 h:mm:ss。</summary>
    private static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0)
        {
            seconds = 0;
        }

        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1
            ? string.Format("{0:0}:{1:00}:{2:00}", (int)span.TotalHours, span.Minutes, span.Seconds)
            : string.Format("{0:00}:{1:00}", span.Minutes, span.Seconds);
    }

    /// <summary>
    /// 加载圈的唯一开关。只在状态跳变时记日志（同一个状态会被 250ms 那拍反复报到这儿）。
    /// <paramref name="from"/> 由编译器填调用方方法名：下一行日志就能看出是谁点的灯。
    /// </summary>
    private void SetLoading(bool on, [System.Runtime.CompilerServices.CallerMemberName] string from = "")
    {
        if (_loading == on)
        {
            // 重复收灯也得补一次揭幕请求：上一轮盖的幕可能正等着这一拍（连着换台时
            // 加载圈本来就是亮的，SetLoading(true) 会早退，但幕布是 Load 单独盖的）。
            if (!on)
            {
                RequestReveal();
            }

            return;
        }

        _loading = on;
        SyncCenterPlay();

        if (on)
        {
            _loadSinceMs = Environment.TickCount64;
            _loadTicks = 0;
            _loadLastPos = -1;
            _loadGaveUp = false;
            _loadWatch?.Start();
            StartLoadingRingDelay();
            MfLog.Write($"load: 亮 · {from} · {_player.Backend} · {_player.PlaybackSession.PlaybackState} · {NetTrace.Snapshot()}");
            return;
        }

        _loadWatch?.Stop();
        HideLoadingRing();

        // 这一轮已经开始走（或已判失败）：自救名额给回下一轮。
        // 名额只在"收灯"时发还——重开过一次仍旧卡住的那一轮，名额已经用掉，不会变成无限重开。
        _loadRetries = 0;

        long cost = Environment.TickCount64 - _loadSinceMs;
        if (cost >= 300)
        {
            MfLog.Write($"load: 收 · {from} · 亮了 {cost}ms · {NetTrace.Snapshot()}");
        }

        // 收灯＝首帧已就位（或出错/换图文）：不是当场揭幕，而是登记一次请求，
        // 由 UI 帧驱动的表等合成器把新帧提交上来再揭（见 RequestReveal）。
        RequestReveal();

        // mpv 幕布还盖着（等“真正开始走”）：看门狗继续跑，
        // 否则「首帧到了但缓存停摆」会变成一枚永远盖着的幕布（计划 §3.2 第 5 条）。
        if (WatchRevealPending)
        {
            _loadWatch?.Start();
        }
    }

    /// <summary>
    /// 亮圈前的静默期：短装载不闪圈。装载期间只起一次，重复的 SetLoading(true) 不把计时往后推。
    /// </summary>
    private void StartLoadingRingDelay()
    {
        if (_loadingRingShown || _tornDown)
        {
            return;
        }

        if (_loadingRingDelay is null)
        {
            _loadingRingDelay = _ui.CreateTimer();
            _loadingRingDelay.Interval = TimeSpan.FromMilliseconds(LoadingRingDelayMs);
            _loadingRingDelay.IsRepeating = false;
            _loadingRingDelay.Tick += (_, _) =>
            {
                _loadingRingDelay?.Stop();
                if (!_loading || _tornDown || _loadingRingShown)
                {
                    return;
                }

                _loadingRingShown = true;
                StageLoading.Visibility = Visibility.Visible;
                StageLoading.IsActive = true;
                MfLog.Write($"load: 圈亮 · 已等 {Environment.TickCount64 - _loadSinceMs}ms");
            };
        }

        if (!_loadingRingDelay.IsRunning)
        {
            _loadingRingDelay.Start();
        }
    }

    /// <summary>收灯立即生效：圈一旦看见过，收的时候不再等。</summary>
    private void HideLoadingRing()
    {
        _loadingRingDelay?.Stop();
        if (!_loadingRingShown)
        {
            return;
        }

        _loadingRingShown = false;
        StageLoading.IsActive = false;
        StageLoading.Visibility = Visibility.Collapsed;
    }

    /// <summary>装载封面：封面已挂上、且当前这条是可播视频时才用它挡黑幕。</summary>
    private bool _posterAllowed = true;

    private BitmapImage? _posterImage;

    /// <summary>上一次盖幕时铺的是封面还是黑幕，只用于日志去重。</summary>
    private bool _posterVeilShown;

    private bool _posterVeilKnown;

    /// <summary>幕布是否盖着。</summary>
    private bool _curtainOn;

    /// <summary>
    /// 本轮幕布对应的新源是否已经换到播放器上（LoadAsync 里 _player.Open 之后才置真）。
    /// 快速划时旧播放器会在新装载途中抛 Playing（日志 `状态 Playing · 0.8s · 装载中`），
    /// 被当成「新装载落地」收了灯——那时 MPE 还显示着上一条的冻结帧，揭开就闪一下旧画面。
    /// 源没落地前所有收灯都不算揭幕依据。
    /// </summary>
    private bool _curtainSourceReady;

    /// <summary>已收到收灯信号，等 UI 拍数攒够就揭。</summary>
    private bool _revealArmed;

    /// <summary>盖幕后经过的 UI 拍数（32ms 一拍）；台下页不计数。</summary>
    private int _revealTicks;

    /// <summary>收到收灯信号那一拍的拍数：从收灯起再等 4 拍，而不是从盖幕起算。</summary>
    private int _armedAtTick;

    /// <summary>盖幕时刻，只用于日志读数。</summary>
    private long _curtainSinceMs;

    /// <summary>本轮首帧落地时刻（native 的 OnMediaOpened / MF 的 MediaOpened），只给换台 trace 算首帧→揭幕。</summary>
    private long _firstFrameTickMs;

    private DispatcherQueueTimer? _revealTimer;

    /// <summary>收灯后再等 4 个 UI 拍（约 128ms）：Playing 到合成器提交首帧还差不止一拍。</summary>
    private const int RevealTicks = 4;

    /// <summary>约 3 秒：装载彻底没消息也不能让幕布永久盖着。</summary>
    private const int MaxCurtainTicks = 94;

    /// <summary>封面变化时刷新装载封面层（Bind 时封面可能晚于 Source 到达）。</summary>
    private static void OnCoverChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MfStageControl stage)
        {
            stage.SyncLoadingPoster();
        }
    }

    /// <summary>
    /// 把当前条目的封面挂到「装载封面」层。封面变化时先建好 BitmapImage（即使暂时藏着，
    /// 换台盖幕那一刻就已经在解码/命中缓存），是否真的显示由 <see cref="SyncCurtainVeil"/> 决定。
    /// </summary>
    private void SyncLoadingPoster()
    {
        if (LoadingPoster is null)
        {
            return;   // Cover 可能在 InitializeComponent 之前就被赋值
        }

        string cover = Cover ?? string.Empty;
        if (cover.Length == 0)
        {
            _posterImage = null;
            LoadingPoster.Source = null;
        }
        else if (!string.Equals(_posterImage?.UriSource?.OriginalString, cover, StringComparison.Ordinal))
        {
            _posterImage = new BitmapImage
            {
                DecodePixelWidth = 720,   // 只是过渡封面，不必按原图分辨率解
                UriSource = new Uri(cover),
            };
            LoadingPoster.Source = _posterImage;
        }

        SyncCurtainVeil();
    }

    /// <summary>
    /// 盖幕时二选一：有封面就显示封面（不透明底压住旧帧），没封面才退回黑幕。
    /// 封面按 UniformToFill 铺满视频区，避免四周漏出上一帧。
    /// </summary>
    private void SyncCurtainVeil()
    {
        bool poster = _curtainOn && _posterAllowed && !Service.MemoryHost.SinglePipeline
            && LoadingPoster.Source is not null;
        LoadingPosterHost.Visibility = poster ? Visibility.Visible : Visibility.Collapsed;
        VideoCurtain.Visibility = _curtainOn && !poster ? Visibility.Visible : Visibility.Collapsed;

        if (!_posterVeilKnown || poster != _posterVeilShown)
        {
            _posterVeilKnown = true;
            _posterVeilShown = poster;
            if (_curtainOn)
            {
                MfLog.Write(poster ? "幕布: 盖 · 封面" : "幕布: 盖 · 黑幕");
            }
        }
    }

    /// <summary>
    /// 换台期间把播放器画面整层藏掉。MediaPlayerElement 换源会冻结上一帧，
    /// 新源首帧提交前那一两帧就把上一条的画面串到新页上（2026-11-08 用户报的残影）。
    ///
    /// 盖幕时机是 <c>Load</c> 里「条目一变」那一拍，不是 LoadAsync——候场不预载、拖拽预览、
    /// 图文/文章、回退落地这些分支根本不进 LoadAsync，却正是台下页滑入视口的时刻。
    /// 除了不透明幕布，还会把 Video 的 Opacity 置 0 做双保险：不依赖 XAML 覆盖层
    /// 能否压住 DComp 呈现的视频表面；有封面时幕布位置改铺封面（见 SyncCurtainVeil）。
    ///
    /// 播放中途 Buffering 不走幕布（那时只有 SetLoading(true)，保留当前帧比黑屏好）。
    /// </summary>
    private void ShowCurtain(bool on)
    {
        if (!on)
        {
            RequestReveal();
            return;
        }

        if (_curtainOn)
        {
            // 新一轮换条：上一轮的「源就绪」与收灯信号一律作废。
            // 台下页连着被 Bind 多条时尤其要清——残留的 true 会让旧源的状态事件提前揭幕。
            _revealArmed = false;
            _curtainSourceReady = false;
            _firstFrameTickMs = 0;

            if (!_standby)
            {
                // 台下盖的幕当时没启表（防兜底在台下把幕揭开）。这一拍已经上台，
                // 补上表并重置拍数：装不出来还有超时兜底。
                _revealTicks = 0;
                _curtainSinceMs = Environment.TickCount64;
                StartRevealTimer();
            }

            SyncLoadingPoster();   // 连条时封面换成新的那条
            return;   // 已经盖着：别重铺画面，也别把 Opacity 再刷一遍
        }

        _curtainOn = true;
        _curtainSinceMs = Environment.TickCount64;
        _revealTicks = 0;
        _revealArmed = false;
        _curtainSourceReady = false;
        _firstFrameTickMs = 0;
        Video.Opacity = 0;
        SyncLoadingPoster();

        // 台下页不启表：它一直盖着正好，等上台那一拍 RequestReveal 再起。
        // 否则兜底会在台下等满 3 秒把幕布揭开，旧帧又露出来。
        if (!_standby)
        {
            StartRevealTimer();
        }

        MfLog.Write("幕布: 盖 · " + (_standby ? "台下" : "台上"));
    }

    /// <summary>
    /// 登记揭幕请求。候场页不揭（台下保持盖着），上台时 Standby setter 会再来一次。
    /// 真机日志里 Playing 紧跟 Opening 只差几十毫秒、位置还是 0.0s——当拍揭开必然露旧帧。
    ///
    /// mpv 走 <see cref="ExternalRevealReady"/> 的统一判据（计划 §3.2）：首帧落地、暖槽升台、
    /// Playing/Paused 状态事件都只算“候选”，谁都不能绕过它直接揭幕。
    /// </summary>
    private void RequestReveal()
    {
        if (!_curtainOn || _standby || !_curtainSourceReady)
        {
            return;
        }

        if (IsExternalVideoSource)
        {
            if (!ExternalRevealReady())
            {
                // 帧到了/状态变了都可能只是“还没开始走”：表继续走，条件一满足就揭。
                StartRevealTimer();
                return;
            }

            RevealNow("起播");
            return;
        }

        if (!_revealArmed)
        {
            _armedAtTick = _revealTicks;   // 从收灯这一拍重新数；重复收灯不把揭幕往后推
        }

        _revealArmed = true;
        StartRevealTimer();
    }

    /// <summary>
    /// 当前这一条是不是 mpv 直出的视频。图文/文章的画面由各自的层负责，
    /// 没有 mpv 帧可等：它们的揭幕必须继续走原来的收灯拍数，不能被 mpv 判据卡住。
    /// </summary>
    private bool IsExternalVideoSource =>
        _player.Software
        && _playing.Length > 0
        && !_playing.StartsWith(ImageScheme, StringComparison.Ordinal)
        && !IsArticleSource(_playing);

    /// <summary>
    /// mpv 的揭幕判据（后端统一判定）：当前代、当前画口有效帧、非 seek/缓冲，
    /// 自动起播还要求起播后确有新内容帧且位置真的前进。UI 不自己查原生属性。
    /// </summary>
    private bool ExternalRevealReady() =>
        _player.Software && _player.IsRevealReady;

    private void StartRevealTimer()
    {
        if (_revealTimer is null)
        {
            _revealTimer = _ui.CreateTimer();
            _revealTimer.Interval = TimeSpan.FromMilliseconds(32);
            _revealTimer.IsRepeating = true;
            _revealTimer.Tick += (_, _) => OnRevealTick();
        }

        if (!_revealTimer.IsRunning)
        {
            _revealTimer.Start();
        }
    }

    private void OnRevealTick()
    {
        if (!_curtainOn)
        {
            _revealTimer?.Stop();
            return;
        }

        if (_standby)
        {
            return;   // 台下不计数：上台后重新攒够拍数才揭
        }

        _revealTicks++;

        if (IsExternalVideoSource)
        {
            // 计划 §3.2：mpv 只认这一条判据，条件满足当拍就揭（不再固定等 4 拍）。
            // 超时兜底也不再放旧帧/冻结帧：失败由错误层与看门狗收场。
            if (_curtainSourceReady && ExternalRevealReady())
            {
                RevealNow("起播");
            }

            return;
        }

        if (_revealArmed && _revealTicks - _armedAtTick >= RevealTicks)
        {
            RevealNow("首帧");
            return;
        }

        // 兜底只管「收灯没来、加载圈也灭了」的状态不一致；正常装载中（_loading 为 true）
        // 哪怕慢过 3 秒也不该提前揭幕——那会正好把冻结的旧帧放出来。
        if (_revealTicks >= MaxCurtainTicks && !_loading && _curtainSourceReady)
        {
            RevealNow("超时兜底");
            return;
        }

        // 源一直没落地（装载作废、异常路径）：翻倍时间硬兜底，宁可露黑也不能永久盖着。
        if (_revealTicks >= MaxCurtainTicks * 2 && !_loading)
        {
            RevealNow("硬兜底");
        }
    }

    private void RevealNow(string why)
    {
        if (!_curtainOn)
        {
            return;
        }

        _curtainOn = false;
        _revealArmed = false;
        _revealTimer?.Stop();

        // 幕布收了，看门狗不再需要替“还没开始走”盯梢。
        if (!_loading)
        {
            _loadWatch?.Stop();
        }
        LoadingPosterHost.Visibility = Visibility.Collapsed;
        VideoCurtain.Visibility = Visibility.Collapsed;
        Video.Opacity = 1;

        long held = Environment.TickCount64 - _curtainSinceMs;
        if (!_standby && !_tornDown)
        {
            long firstToReveal = _firstFrameTickMs > 0 ? Environment.TickCount64 - _firstFrameTickMs : -1;
            StageSwitchTrace.Mark("stage.reveal", StageFrame.TraceSinkId,
                data: $"reason={why} held_ms={held} first_to_reveal_ms={firstToReveal}");
        }
        MfLog.Write($"幕布: 揭 · {why} · 盖了 {held}ms · {_revealTicks} 拍 · 源就绪 {(_curtainSourceReady ? "是" : "否")}"
            + (_player.CacheNote()));
        Revealed?.Invoke(why, held);
    }

    /// <summary>
    /// mpv 幕布还盖着、正等「真正开始走」：加载圈可以灭，看门狗不能停——
    /// 否则「首帧已提交但缓存停摆」会变成一枚永远盖着的幕布（计划 §3.2 第 5 条）。
    /// </summary>
    private bool WatchRevealPending =>
        _curtainOn && !_standby && !_tornDown && IsExternalVideoSource;

    /// <summary>
    /// 看门狗一拍：把"播放器状态 + 取流账 + 流位置"写进日志；彻底没动静就自动重开一次。
    ///
    /// 判据刻意用两条一起：位置不往前走，**并且**取流层这段时间既没在飞、也没完成过块。
    /// 只看位置的话，一条正在被下载的视频会被误判（首块就要等好几秒）；
    /// 只看网络的话，libVLC 那条链根本不走我们的取流层，永远"安静"。
    /// </summary>
    private void OnLoadWatchTick()
    {
        if (_tornDown || !IsLoaded || _standby || (!_loading && !WatchRevealPending))
        {
            _loadWatch?.Stop();
            return;
        }

        // 这是个诊断用的表：它自己出任何岔子都不许把播放页带走（定时器回调里的异常会直接掀掉调度队列）
        try
        {
            LoadWatchCore();
        }
        catch (Exception ex)
        {
            MfLog.Write("load: 看门狗自己抛了 " + ex.GetType().Name + " · " + ex.Message);
            _loadWatch?.Stop();
        }
    }

    private void LoadWatchCore()
    {
        _loadTicks++;
        long elapsed = Environment.TickCount64 - _loadSinceMs;
        MediaPlaybackState state = _player.PlaybackSession.PlaybackState;
        double pos = _player.PlaybackSession.Position.TotalSeconds;
        bool moved = _loadLastPos >= 0 && Math.Abs(pos - _loadLastPos) > 0.05;
        _loadLastPos = pos;

        // mpv 自己取流，NetTrace 永远“安静”；判活要看本代前向缓存是否还在长
        // （计划 §3.2：不用 MF 的网络计数充当 mpv 的证据）。
        double cache = _player.CacheSeconds;
        bool cacheGrowing = cache > _loadLastCache + 0.25;
        _loadLastCache = cache;
        bool fetchStalled = _player.Software
            ? !cacheGrowing
            : NetTrace.Quiet(NetQuietMs);

        // 前 40 秒每 5 秒一行，之后每 15 秒一行：够看清走势，又不至于把日志刷满
        int every = elapsed < 40_000 ? 5 : 15;
        if (_loadTicks % every == 0)
        {
            string stream = _stream is null ? "无分段流（后端自取）" : _stream.Describe();
            MfLog.Write($"load: 已 {elapsed / 1000}s · 状态 {state} · 位置 {pos:F1}s{(moved ? " 在走" : " 不动")} · {NetTrace.Snapshot()} · {stream}"
                + (_player.CacheNote()));
        }

        // 用户/舞台自己按了暂停：位置当然不动、网络也安静，但这不是“装载停摆”。
        // 以前看门狗会每 30s 把同一条视频自动重开一次，退到别的页面后仍在后台
        // 重开、重建 native 管线，内存一直不落（2026-12-19 实测日志）。
        if (state == MediaPlaybackState.Paused)
        {
            if (_loadTicks % 15 == 0)
            {
                MfLog.Write("load: 暂停中，跳过停摆判定");
            }
            return;
        }

        if (elapsed < LoadStallMs || moved || !fetchStalled)
        {
            return;
        }

        if (_loadRetries >= 1)
        {
            // 重开过一次还是这样：不再自作主张。把加载圈收掉、把话说明白——
            // 一枚永远转的圈是最糟的形态，它既不告诉用户出了什么事，也不给出路。
            if (!_loadGaveUp)
            {
                _loadGaveUp = true;
                MfLog.Write($"load: 放弃等待 · 卡住 {(elapsed / 1000)}s · 自动重开过一次仍未起来 · 状态 {state} · {NetTrace.Snapshot()}");
                _opening = false;
                SetLoading(false);
                StageError.Text = "这条视频一直没取到数据（连接停摆），右键「重新加载」可以再试一次";
                StageError.Visibility = Visibility.Visible;
            }

            return;
        }

        _loadRetries++;
        MfLog.Write($"load: 卡住 {(elapsed / 1000)}s 且取流已停摆 {NetQuietMs / 1000}s · 自动重开一次 · 状态 {state} · {NetTrace.Snapshot()}");
        _loadAutoRetry = true;
        try
        {
            ReloadCurrent();
        }
        finally
        {
            _loadAutoRetry = false;
        }
    }

    /// <summary>
    /// 看门狗的账跟着"这一发装载"重来。用户连着换台时加载圈一直亮着，
    /// 时钟要是接着上一发算，新视频还没到该等的时间就会被判成卡住。
    /// 自救名额只有用户发起的装载才补满——自动重开那一发要是也补满，就成了无限重开。
    /// </summary>
    private void RestartLoadWatch()
    {
        _loadSinceMs = Environment.TickCount64;
        _loadTicks = 0;
        _loadLastPos = -1;
        _loadLastCache = -1;
        _loadGaveUp = false;
        if (!_loadAutoRetry)
        {
            _loadRetries = 0;
        }

        _loadWatch?.Start();
    }

    /// <summary>
    /// 把弹幕 Canvas 裁到自身边界：弹幕从右边界外进场，未进场的那一截不该探进右侧透明 Pane。
    /// WinUI 3 的 <c>UIElement.Clip</c> 只认 <see cref="RectangleGeometry"/>；尺寸变了就地改同一枚，
    /// 不每帧新建（与 <see cref="UpdateVideoHostClip"/> 同一套写法）。
    /// </summary>
    private void UpdateDanmakuClip()
    {
        double w = DanmakuLayer.ActualWidth;
        double h = DanmakuLayer.ActualHeight;
        if (w <= 0 || h <= 0)
        {
            DanmakuLayer.Clip = null;
            return;
        }

        if (DanmakuLayer.Clip is RectangleGeometry clip)
        {
            clip.Rect = new Rect(0, 0, w, h);
        }
        else
        {
            DanmakuLayer.Clip = new RectangleGeometry { Rect = new Rect(0, 0, w, h) };
        }
    }

    /// <summary>把视频宿主裁到自身边界：拖拽期间视频元素冻结在旧尺寸，裁一刀防止它探进信息区。</summary>
    private void UpdateVideoHostClip()
    {
        double w = VideoHost.ActualWidth;
        double h = VideoHost.ActualHeight;
        if (w <= 0 || h <= 0)
        {
            VideoHost.Clip = null;
            return;
        }

        if (VideoHost.Clip is RectangleGeometry clip)
        {
            clip.Rect = new Rect(0, 0, w, h);
        }
        else
        {
            VideoHost.Clip = new RectangleGeometry { Rect = new Rect(0, 0, w, h) };
        }
    }

    /// <summary>
    /// 可用区尺寸变了：先裁 VideoHost 防溢，再决定视频元素动不动。
    /// ResizeWorkEnabled=false 是"缩放卡顿到底是不是我们自己的代码"那一轮留下的诊断档：整段只把新尺寸应用一次。
    /// </summary>
    private void OnHostResized()
    {
        if (!MainWindow.ResizeWorkEnabled)
        {
            LayoutVideo();
            return;
        }

        UpdateVideoHostClip();
        bool midBurst = Environment.TickCount64 - _lastHostResizeMs < 250;
        _lastHostResizeMs = Environment.TickCount64;
        if (!midBurst)
        {
            // 骤发的第一拍照常落位，免得单击式变化也要等合拍
            LayoutVideo();
        }

        _layoutSettle.Stop();
        _layoutSettle.Start();
    }

    /// <summary>
    /// 把视频元素缩到画面实际比例并居中，四周让给页面底（模糊封面铺底 2026-10-30 删除）。
    /// </summary>
    private void LayoutVideo()
    {
        LayoutLiveVideo();   // 实况元素同理：铺满整层时播放器自己补的黑边会把页面底盖掉

        // mpv 出画口有自己一套 SyncFit：评论面板开合/窗口拖宽后让它在合拍点按新宿主重摆一次。
        StageFrame.Reflow();

        double vw = VideoWidth;
        double vh = VideoHeight;
        double availW = VideoHost.ActualWidth;
        double availH = VideoHost.ActualHeight;

        if (vw > 0 && vh > 0 && availW > 0 && availH > 0)
        {
            double scale = Math.Min(availW / vw, availH / vh);
            double w = Math.Round(vw * scale);
            double h = Math.Round(vh * scale);
            if (Math.Abs(Video.Width - w) >= 0.5 || Math.Abs(Video.Height - h) >= 0.5)
            {
                Video.HorizontalAlignment = HorizontalAlignment.Center;
                Video.VerticalAlignment = VerticalAlignment.Center;
                Video.Width = w;
                Video.Height = h;
            }
        }
        else if (!double.IsNaN(Video.Width))
        {
            // 尺寸还不知道（或舞台还没布局）：先铺满，等数据/布局到了再收
            Video.HorizontalAlignment = HorizontalAlignment.Stretch;
            Video.VerticalAlignment = VerticalAlignment.Stretch;
            Video.Width = double.NaN;
            Video.Height = double.NaN;
        }
    }

    /// <summary>
    /// 把实况元素缩到片子的实际比例并居中（与主视频同一条规矩）：铺满整层的话，
    /// 画面之外那一圈是播放器自己补的死黑，会把透明的图文层整片盖掉。
    /// 自然尺寸要 MediaOpened 之后才有；没拿到之前先铺满，到了再收。
    /// </summary>
    private void LayoutLiveVideo()
    {
        double vw = _liveCore?.PlaybackSession.NaturalVideoWidth ?? 0;
        double vh = _liveCore?.PlaybackSession.NaturalVideoHeight ?? 0;
        double availW = ImageGallery.ActualWidth;
        double availH = ImageGallery.ActualHeight;

        if (vw > 0 && vh > 0 && availW > 0 && availH > 0)
        {
            double scale = Math.Min(availW / vw, availH / vh);
            double w = Math.Round(vw * scale);
            double h = Math.Round(vh * scale);
            if (Math.Abs(LiveVideo.Width - w) < 0.5 && Math.Abs(LiveVideo.Height - h) < 0.5)
            {
                return;
            }

            MirrorLiveBox(HorizontalAlignment.Center, VerticalAlignment.Center, w, h);
        }
        else if (!double.IsNaN(LiveVideo.Width))
        {
            // 换了片/自然尺寸还没出来：先退回铺满，等 OnLiveOpened 再收
            MirrorLiveBox(HorizontalAlignment.Stretch, VerticalAlignment.Stretch, double.NaN, double.NaN);
        }
    }

    /// <summary>实况两块出画层同尺寸同对齐：MediaPlayerElement 与 ANGLE 出口各一份。</summary>
    private void MirrorLiveBox(HorizontalAlignment horizontal, VerticalAlignment vertical, double width, double height)
    {
        LiveVideo.HorizontalAlignment = horizontal;
        LiveVideo.VerticalAlignment = vertical;
        LiveVideo.Width = width;
        LiveVideo.Height = height;
        LiveStageFrame.HorizontalAlignment = horizontal;
        LiveStageFrame.VerticalAlignment = vertical;
        LiveStageFrame.Width = width;
        LiveStageFrame.Height = height;
    }

    // ===== 底部面板显隐 =====

    private void OnGesturePressed(object sender, PointerRoutedEventArgs e)
    {
        // 位置必须取窗口坐标：GestureLayer 本身随视频页一起被拖动，
        // 相对它取点等于在移动坐标系里量位移，会和页面位移互相抵消（拖起来一顿一顿）。
        var point = e.GetCurrentPoint(null);
        if (!point.Properties.IsLeftButtonPressed || _gesturePressed)
        {
            return;
        }

        // 点在画面上＝把键盘收回这一页：从评论框里点回视频时焦点要跟着回来，
        // 不然后面敲的方向键还在输入框里当光标用（见 Views\VideoPage.xaml.cs 的 OnPreviewKeyDown）。
        Focus(FocusState.Pointer);

        // 正在等第二次点击时又按下了：这是双击序列，先掐掉单击计时
        if (_clickCount == 1)
        {
            _clickTimer.Stop();
        }

        _gestureOrigin = point.Position;
        _gesturePressed = true;
        _gestureDragging = false;
        _gestureMoved = false;
        _gestureOffset = 0;
        _gestureReported = 0;
        _gestureVelocity = 0;
        _gestureLastY = point.Position.Y;
        _gestureLastTimestamp = point.Timestamp;
        _gestureLastMoveMs = Environment.TickCount64;

        // 按住就抓指针：拖出视频区、拖到面板上甚至拖出窗口，Move/Release 都还回到这一层，
        // 画面不会在半路丢跟手（这是"拖动灵活"的前提，不能靠指针恰好停在视频上）。
        GestureLayer.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnGestureMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_gesturePressed)
        {
            return;
        }

        // 窗口坐标（同上：不能取随页面移动的 GestureLayer）
        var point = e.GetCurrentPoint(null);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        double dx = point.Position.X - _gestureOrigin.X;
        double dy = point.Position.Y - _gestureOrigin.Y;

        if (!_gestureDragging)
        {
            if (Math.Abs(dx) < DragThresholdPx && Math.Abs(dy) < DragThresholdPx)
            {
                return;
            }

            // 动过就不算单击了：横向划走后松手不能误触暂停
            _gestureMoved = true;

            // 竖向意图：横向分量更大时宁可什么都不做，也别把视频斜着拽出去
            if (Math.Abs(dy) < Math.Abs(dx) * DragHorizontalRatio)
            {
                return;
            }

            _gestureDragging = true;
            _gestureOffset = 0;
            _gestureReported = 0;
            _gestureVelocity = 0;

            // 速度从真正越过死区这一拍起算：按下后先停住再拖，不能被那段静止时间稀释
            _gestureLastY = point.Position.Y;
            _gestureLastTimestamp = point.Timestamp;
            _gestureLastMoveMs = Environment.TickCount64;
            DragStarted?.Invoke(this, EventArgs.Empty);
        }

        // 死区以内不动；越过死区后 1:1 跟手（先扣掉死区那几像素，起手不跳）
        _gestureOffset = dy - Math.Sign(dy) * DragThresholdPx;
        RecordGestureMove(point);
        DragDelta?.Invoke(this, new DragDeltaEventArgs(_gestureOffset, _gestureOffset - _gestureReported));
        _gestureReported = _gestureOffset;
        e.Handled = true;
    }

    private void OnGestureReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_gesturePressed)
        {
            return;
        }

        // 窗口坐标（同上）
        var point = e.GetCurrentPoint(null);
        double dy = point.Position.Y - _gestureOrigin.Y;
        double offset = _gestureDragging ? dy - Math.Sign(dy) * DragThresholdPx : 0;
        bool wasDragging = _gestureDragging;
        bool moved = _gestureMoved;
        double velocity = wasDragging ? CurrentGestureVelocity() : 0;

        // 先落状态再回调：宿主的吸附动画一开始，这一发旧手势就结束了
        _gesturePressed = false;
        _gestureDragging = false;
        _gestureMoved = false;
        _gestureOffset = 0;
        GestureLayer.ReleasePointerCapture(e.Pointer);
        e.Handled = true;

        if (wasDragging)
        {
            ResetClick();
            DragCompleted?.Invoke(this, new DragCompletedEventArgs(offset, velocity, false));
            return;
        }

        if (moved)
        {
            ResetClick();
            return;
        }

        _clickCount++;
        if (_clickCount == 1)
        {
            _clickTimer.Start();
        }
        else
        {
            _clickTimer.Stop();
            _clickCount = 0;
            OnDoubleClick();
        }
    }

    private void OnGestureCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_gesturePressed && !_gestureDragging)
        {
            return;
        }

        bool wasDragging = _gestureDragging;
        double offset = _gestureOffset;
        double velocity = wasDragging ? CurrentGestureVelocity() : 0;

        _gesturePressed = false;
        _gestureDragging = false;
        _gestureMoved = false;
        _gestureOffset = 0;
        ResetClick();

        if (wasDragging)
        {
            DragCompleted?.Invoke(this, new DragCompletedEventArgs(offset, velocity, true));
        }
    }

    private void OnGestureWheel(object sender, PointerRoutedEventArgs e)
    {
        // 图文帖被手势层盖住，滚轮在这里转交宿主当"换台"；普通视频不拦，继续冒泡给页面。
        if (ImageGallery.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            OnImageWheel(e.GetCurrentPoint(GestureLayer).Properties.MouseWheelDelta);
        }
    }

    /// <summary>速度用相邻两次 Move 的时间/位移估，再平滑一下；指针停住就不再算速度。</summary>
    private void RecordGestureMove(Microsoft.UI.Input.PointerPoint point)
    {
        long now = Environment.TickCount64;
        if (point.Timestamp > _gestureLastTimestamp)
        {
            double dt = (point.Timestamp - _gestureLastTimestamp) / 1_000_000.0;
            if (dt > 0)
            {
                double v = (point.Position.Y - _gestureLastY) / dt;
                _gestureVelocity = _gestureVelocity * 0.4 + v * 0.6;
            }
        }

        _gestureLastY = point.Position.Y;
        _gestureLastTimestamp = point.Timestamp;
        _gestureLastMoveMs = now;
    }

    private double CurrentGestureVelocity() =>
        Environment.TickCount64 - _gestureLastMoveMs <= FlickWindowMs ? _gestureVelocity : 0;

    private void ResetClick()
    {
        _clickCount = 0;
        _clickTimer.Stop();
    }

    private void FlushClick()
    {
        if (_clickCount == 1)
        {
            OnSingleClick();
        }

        _clickCount = 0;
    }

    private void OnSingleClick() => TogglePlayPause();

    private void OnDoubleClick() => _ = ToggleLikeAsync();

    private void OnRootPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        // Flyout 打开时不隐藏面板（鼠标可能移到 Flyout 上）
        if (VolumeFlyout.IsOpen || DanmakuSettingsFlyout.IsOpen)
        {
            return;
        }

        double y = e.GetCurrentPoint(Root).Position.Y;

        // 只认贴底那一条窄带：面板收起时它落在底距里，不会碰到上方的标题；
        // 面板上来后手往面板里挪，由下面那条"停在面板上"的判定接住。
        if (y >= Root.ActualHeight - PanelShowBand)
        {
            ShowPanel();
            return;
        }

        if (_panelVisible && IsPointerOverPanel(y))
        {
            return;
        }

        TryHidePanel();
    }

    /// <summary>指针是不是压在面板上（含一格余量）：面板底边距 InfoRestInset，顶缘还要加它自己实测的那截高。</summary>
    private bool IsPointerOverPanel(double y)
    {
        double h = ControlPanel.ActualHeight;
        return h > 0 && y >= Root.ActualHeight - InfoRestInset - h - PanelHoverSlack;
    }

    private void ShowPanel()
    {
        if (_panelVisible)
        {
            return;
        }

        double h = (ControlPanel.ActualHeight > 0 ? ControlPanel.ActualHeight : 60) + 16;
        var board = new Storyboard();

        var slide = new DoubleAnimation { From = h, To = 0, Duration = TimeSpan.FromMilliseconds(200) };
        Storyboard.SetTarget(slide, PanelTransform);
        Storyboard.SetTargetProperty(slide, "Y");
        board.Children.Add(slide);

        var fade = new DoubleAnimation { From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(200) };
        Storyboard.SetTarget(fade, ControlPanel);
        Storyboard.SetTargetProperty(fade, "Opacity");
        board.Children.Add(fade);

        // 标题区跟着面板一起上浮，否则两行描述正好被面板压住
        var lift = new DoubleAnimation { From = 0, To = -InfoLift(h), Duration = TimeSpan.FromMilliseconds(200) };
        Storyboard.SetTarget(lift, InfoTransform);
        Storyboard.SetTargetProperty(lift, "Y");
        board.Children.Add(lift);

        board.Completed += (_, _) =>
        {
            if (ReferenceEquals(_panelBoard, board))
            {
                _panelBoard = null;
            }
        };
        _panelBoard = board;
        board.Begin();
        _panelVisible = true;
        ShowMusicTile(show: false);   // 面板正好压住右下角那枚音频块
    }

    /// <summary>音频入口让位：底部控制面板上浮时它那一角被压住，淡出并停用；面板收起再淡回。</summary>
    private void ShowMusicTile(bool show)
    {
        MusicTileButton.IsEnabled = show;

        var fade = new DoubleAnimation
        {
            From = show ? 0 : 1,
            To = show ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(show ? 300 : 200),
        };
        Storyboard.SetTarget(fade, MusicTileHost);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var board = new Storyboard();
        board.Children.Add(fade);
        board.Begin();
    }

    private void TryHidePanel()
    {
        // 鼠标在面板内拖动进度条时不隐藏
        if (_scrubbing || !_panelVisible)
        {
            return;
        }

        // 弹幕输入框正在编辑时也不隐藏（2026-10-28 修"输入文字后输入框看不见"）：
        // 面板一淡出，那格输入框跟着没了，用户看到的是"我打的字凭空消失"。
        // 有焦点、或框里还有字，就把它留在屏上；发完弹幕（清空那格）下一轮指针移动自然收回。
        // 输入区收在弹层里时同理：弹层开着（哪怕还没敲字）面板不能先撤，锚点没了弹层就飘了。
        if (DanmakuInput.FocusState != FocusState.Unfocused || DanmakuText().Trim().Length > 0 || DanmakuInputFlyout.IsOpen)
        {
            return;
        }

        HideSeekPreview();
        double h = (ControlPanel.ActualHeight > 0 ? ControlPanel.ActualHeight : 60) + 16;
        var board = new Storyboard();

        var slide = new DoubleAnimation { From = 0, To = h, Duration = TimeSpan.FromMilliseconds(300) };
        Storyboard.SetTarget(slide, PanelTransform);
        Storyboard.SetTargetProperty(slide, "Y");
        board.Children.Add(slide);

        var fade = new DoubleAnimation { From = 1, To = 0, Duration = TimeSpan.FromMilliseconds(300) };
        Storyboard.SetTarget(fade, ControlPanel);
        Storyboard.SetTargetProperty(fade, "Opacity");
        board.Children.Add(fade);

        var lift = new DoubleAnimation { From = -InfoLift(h), To = 0, Duration = TimeSpan.FromMilliseconds(300) };
        Storyboard.SetTarget(lift, InfoTransform);
        Storyboard.SetTargetProperty(lift, "Y");
        board.Children.Add(lift);

        board.Completed += (_, _) =>
        {
            if (ReferenceEquals(_panelBoard, board))
            {
                _panelBoard = null;
            }
        };
        _panelBoard = board;
        board.Begin();
        _panelVisible = false;
        ShowMusicTile(show: true);
    }

    /// <summary>
    /// 标题区该抬多高：panelTop 是面板顶缘距舞台底的距离（16 底边距 + 面板实测高），
    /// 抬到它上面再留 12 间隙；信息区收起时本来就占着 InfoRestInset 那段底距，所以要扣掉。
    /// </summary>
    private static double InfoLift(double panelTop) => Math.Max(0, panelTop + 12 - InfoRestInset);

    // ===== 面板功能按钮 =====

    /// <summary>
    /// 弹幕开关：开=层亮着，来的字照飞；关=整层收掉并把在飞的一起清空
    /// （不清的话再开时那些字会从半路接着飞，看着像没关过）。
    /// 给一句话提示是因为层里可能暂时没字——开关有没有生效得让人看得见。
    /// 真人点的那一路顺手写进共享设置（跨启动记住），跟我们自己拨勾的那一路分开。
    /// </summary>
    private void OnDanmakuToggle(object sender, RoutedEventArgs e)
    {
        bool on = DanmakuToggle.IsChecked == true;
        ApplyDanmakuOn(on);

        if (_danmakuSyncing)
        {
            return;   // 是我们自己拨的勾（装载或另一页改的）：别写回设置、也别弹提示
        }

        AppSettings().DanmakuOn = on;
        Toast(on ? "弹幕已开" : "弹幕已关");
    }

    /// <summary>
    /// 收藏按钮的悬停面板：指针在按钮上停满 <see cref="CollectOpenDelayMs"/> 才开（滑过不弹）；
    /// 直接点按钮仍走默认收藏（面板里没提交的勾选在这条路上作废）。
    /// </summary>
    private void OnFavoritePointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _collectPointerInButton = true;
        _collectHoverTimer.Stop();
        if (!_collectFlyout.IsOpen)
        {
            _collectOpenTimer.Stop();
            _collectOpenTimer.Start();
        }
    }

    private void OnFavoritePointerExited(object sender, PointerRoutedEventArgs e)
    {
        _collectPointerInButton = false;
        _collectOpenTimer.Stop();
        if (_collectFlyout.IsOpen)
        {
            _collectHoverTimer.Start();
        }
    }

    private void OnCollectFlyoutPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _collectPointerInFlyout = true;
        _collectHoverTimer.Stop();
    }

    private void OnCollectFlyoutPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _collectPointerInFlyout = false;
        if (_collectFlyout.IsOpen)
        {
            _collectHoverTimer.Start();
        }
    }

    private void ShowCollectFlyout()
    {
        if (_tornDown || NoAccount)
        {
            return;
        }

        string id = ItemId ?? string.Empty;
        if (id.Length == 0)
        {
            return;
        }

        if (!_collectFlyout.IsOpen)
        {
            _collectClosingSnapshot = null;   // 上一回 Hide 没等到 Closed 就留下的陈快照，别带进这一轮
        }

        if (_collectFlyout.IsOpen)
        {
            if (string.Equals(_collectFlyoutVideoId, id, StringComparison.Ordinal))
            {
                return;
            }

            // 换了一条：先把上一轮面板收掉（Closed 里会把它的勾选安排写入）
            _collectClosingVideoId = _collectFlyoutVideoId;
            _collectClosingSnapshot = _collectContent.SelectedFolders;
            _collectFlyout.Hide();
        }

        // 350ms 防抖窗口里又回到这条：撤掉待写快照，勾选留着让用户接着改。
        // 别的视频的待写不动，它们自己的防抖照常走。
        int resumed = _collectWrites.FindIndex(w => string.Equals(w.VideoId, id, StringComparison.Ordinal));
        if (resumed >= 0)
        {
            _collectWrites.RemoveAt(resumed);
            if (_collectWrites.Count == 0)
            {
                _collectFlushTimer.Stop();
            }
        }
        else
        {
            _collectContent.ResetSelection();
            if (_collectFolderCache.Count > 0)
            {
                _collectContent.SetFolders(_collectFolderCache);
            }
            else
            {
                _collectContent.SetLoading();
            }
        }

        _collectFlyoutVideoId = id;
        _collectFlyout.ShowAt(FavoriteButton, new FlyoutShowOptions { ShowMode = FlyoutShowMode.Transient });
        _ = LoadCollectFoldersAsync(force: false);
    }

    /// <summary>面板关掉：把勾选快照排进待写队列，350ms 内没有再打开才真正写。</summary>
    private void OnCollectFlyoutClosed(object? sender, object e)
    {
        string closingId = _collectClosingVideoId;
        _collectClosingVideoId = string.Empty;
        _collectPointerInFlyout = false;
        _collectHoverTimer.Stop();
        if (_tornDown)
        {
            return;
        }

        // 程序化收起时用收面板那一刻的快照；用户自己关（悬停离开/点别处）时快照为空，读当前勾选
        IReadOnlyList<CollectFolder> selected = _collectClosingSnapshot ?? _collectContent.SelectedFolders;
        _collectClosingSnapshot = null;

        string vid = closingId.Length > 0 ? closingId : _collectFlyoutVideoId;
        if (vid.Length == 0)
        {
            return;
        }

        // 同一条重开又关：新的勾选覆盖旧的快照
        _collectWrites.RemoveAll(w => string.Equals(w.VideoId, vid, StringComparison.Ordinal));
        if (selected.Count > 0)
        {
            _collectWrites.Add(new CollectWrite(vid, selected.ToList()));
        }

        _collectFlushTimer.Stop();
        if (_collectWrites.Count > 0)
        {
            _collectFlushTimer.Start();
        }
    }

    /// <summary>面板里点"新建收藏夹"：写接口 + 强制刷新列表。写入串行归一，失败只在 Toast 说。</summary>
    private void OnCollectFolderCreateRequested(object? sender, (string Name, bool Secret) req)
    {
        if (NoAccount)
        {
            Toast("登录之后才能创建收藏夹");
            return;
        }

        if (!_tornDown)
        {
            _ = CreateCollectFolderAsync(req.Name, req.Secret);
        }
    }

    private async Task CreateCollectFolderAsync(string name, bool secret)
    {
        if (_tornDown)
        {
            return;
        }

        try
        {
            (bool ok, string note, string newId) =
                await Douyin.Feed.CollectsMaintainAsync(name, secret, CancellationToken.None);
            if (_tornDown)
            {
                return;
            }

            Toast(note);
            if (ok && newId.Length > 0)
            {
                // 本地插一行立刻上屏：不重开列表、不丢当前勾选、不另发全量 GET。
                var folder = new CollectFolder(newId, name, 0);
                if (!_collectFolderCache.Any(f => string.Equals(f.Id, newId, StringComparison.Ordinal)))
                {
                    var updated = new System.Collections.Generic.List<CollectFolder>(_collectFolderCache.Count + 1);
                    updated.Add(folder);
                    updated.AddRange(_collectFolderCache);
                    _collectFolderCache = updated;
                }

                _collectContent.AppendFolder(folder);
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 创建收藏夹抛了 " + ex.GetType().Name + " · " + ex.Message);
            if (!_tornDown)
            {
                Toast("创建收藏夹失败");
            }
        }
    }

    private async Task LoadCollectFoldersAsync(bool force)
    {
        string id = _collectFlyoutVideoId;
        int gen = ++_collectLoadGen;
        try
        {
            IReadOnlyList<CollectFolder> folders = await Task.Run(() => Douyin.Feed.CollectsFoldersAsync(force, CancellationToken.None));
            if (_tornDown || gen != _collectLoadGen
                || !string.Equals(id, _collectFlyoutVideoId, StringComparison.Ordinal))
            {
                return;
            }

            _collectFolderCache = folders;
            if (_collectFlyout.IsOpen && _collectContent.SelectedCount == 0)
            {
                _collectContent.SetFolders(folders);
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 收藏夹读取失败 " + ex);
            if (_tornDown || gen != _collectLoadGen || !_collectFlyout.IsOpen || _collectFolderCache.Count > 0)
            {
                return;
            }

            _collectContent.SetError("收藏夹没读回来：" + ex.Message);
        }
    }

    /// <summary>防抖到点：把队列里的待写逐条落下去（写入仍是串行的）。</summary>
    private async Task FlushPendingCollectWritesAsync()
    {
        if (_tornDown || _collectWrites.Count == 0)
        {
            return;
        }

        CollectWrite[] batch = _collectWrites.ToArray();
        _collectWrites.Clear();
        foreach (CollectWrite write in batch)
        {
            if (_tornDown)
            {
                return;
            }

            await FlushCollectWriteAsync(write.VideoId, write.Folders);
        }
    }

    /// <summary>一条待写落地：先确认视频被收藏（没收藏的先发 aweme/collect），再逐个夹发 move。</summary>
    private async Task FlushCollectWriteAsync(string id, IReadOnlyList<CollectFolder> folders)
    {
        if (_tornDown || id.Length == 0 || folders.Count == 0)
        {
            return;
        }

        if (NoAccount)
        {
            Toast("登录之后才能收藏");
            return;
        }

        await _collectWriteGate.WaitAsync();
        try
        {
            if (!_collectedVideos.Contains(id))
            {
                (bool ok, string note) = await Douyin.Feed.CollectAsync(id, true, CancellationToken.None);
                if (_tornDown)
                {
                    return;
                }

                if (!ok)
                {
                    Toast(note);
                    return;
                }

                _collectedVideos.Add(id);
                // 拖进收藏夹时那条视频如果还没收藏，上面这一发就是一次真收藏：同样记进热力图。
                UsageStore.AddCollect();
                if (string.Equals(ItemId ?? string.Empty, id, StringComparison.Ordinal))
                {
                    RefreshRail();
                }
            }

            (_, string moveNote) = await Douyin.Feed.CollectsMoveAsync(id, folders, CancellationToken.None);
            if (_tornDown)
            {
                return;
            }

            Toast(moveNote);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 加入收藏夹抛了 " + ex.GetType().Name + " · " + ex.Message);
            Toast("加入收藏失败");
        }
        finally
        {
            _collectWriteGate.Release();
        }
    }

    private void OnFavoriteClick(object sender, RoutedEventArgs e)
    {
        // 直接点星 = 默认收藏夹（和以前一样）。这条路上把当前视频还没落地的"加入收藏夹"撤掉，
        // 免得"点星取消收藏"和"写入收藏夹"两发相反动作交叉。
        _collectOpenTimer.Stop();   // 悬停计时还没到点就点了：别再补弹面板
        string current = ItemId ?? string.Empty;
        _collectWrites.RemoveAll(w => string.Equals(w.VideoId, current, StringComparison.Ordinal));
        if (_collectWrites.Count == 0)
        {
            _collectFlushTimer.Stop();
        }

        _collectClosingSnapshot = null;   // 这条路上勾选作废，Closed 不该再拿快照
        _collectContent.ResetSelection();
        if (_collectFlyout.IsOpen)
        {
            _collectFlyout.Hide();
        }

        _ = ToggleCollectAsync();
    }

    /// <summary>
    /// 收藏：走真接口（aweme/collect，形状照页面 JS）。判据只有 status_code——回执不带状态字段，
    /// 所以"收上了没有"以服务端的 status_code 为准，界面上的星星跟着本地那本账走。
    /// </summary>
    private async Task ToggleCollectAsync()
    {
        if (_tornDown)
        {
            return;
        }

        string id = ItemId ?? string.Empty;
        if (id.Length == 0)
        {
            Toast("这条还没拿到 id，收藏不了");
            return;
        }

        if (NoAccount)
        {
            Toast("登录之后才能收藏");
            return;
        }

        bool collect = !_collectedVideos.Contains(id);
        ToastBusy(collect ? "正在收藏" : "正在取消收藏");

        // 与"加入收藏夹"的写链串行：收藏这族有滞后一拍，交叉发会互相刷
        await _collectWriteGate.WaitAsync();
        try
        {
            // aweme_type 照页面 JS 的默认给普通视频（0）；卡片上是图文时服务端会自己挑毛病，
            // 到时候把类型从报文里带出来再传（见 VideoCard）
            (bool ok, _) = await Douyin.Feed.CollectAsync(id, collect, CancellationToken.None);
            if (_tornDown)
            {
                return;
            }

            if (ok)
            {
                if (collect)
                {
                    _collectedVideos.Add(id);
                    // 热力图的“收藏”那格：只认收进去这一下（取消收藏不扣）。
                    UsageStore.AddCollect();
                }
                else
                {
                    _collectedVideos.Remove(id);
                }
            }

            if (string.Equals(ItemId ?? string.Empty, id, StringComparison.Ordinal))
            {
                RefreshRail();
            }

            Toast(ok ? (collect ? "收藏成功" : "已取消收藏") : "收藏失败");
        }
        finally
        {
            _collectWriteGate.Release();
        }
    }

    /// <summary>
    /// 分享面板：应用内会话（发文本链）、复制链接、Windows 系统分享。
    /// 站点没有普通视频"取分享链接"的接口——网页端也是前端拼 <c>https://www.douyin.com/video/&lt;aweme_id&gt;</c>。
    /// </summary>
    private IReadOnlyList<ViewModels.ShareTargetRow> _shareTargets = Array.Empty<ViewModels.ShareTargetRow>();
    private Task<IReadOnlyList<ViewModels.ShareTargetRow>>? _shareTargetsLoading;
    private DateTimeOffset _shareTargetsAt;
    private string _shareTargetsError = string.Empty;

    /// <summary>分享列表一页多少行（划到底再续下一批，跟官网一样动态加载）。</summary>
    private const int SharePageSize = 15;

    /// <summary>面板当前挂出去的那批行；每次开面板先只摆一页，滚到底再追。</summary>
    private readonly ObservableCollection<ViewModels.ShareTargetRow> _shareTargetsView = [];

    /// <summary>当前筛选后的完整名单（搜索时是全量的子集），分页都从这份里取。</summary>
    private IReadOnlyList<ViewModels.ShareTargetRow> _shareTargetsActive =
        Array.Empty<ViewModels.ShareTargetRow>();

    private int _shareTargetsShown;
    private bool _shareMoreBusy;
    private bool _shareScrollWired;

    /// <summary>
    /// 非空 = 这次开分享面板是"分享这条评论"（只给会话列表，链接区照官方 hideShareContent 关掉）。
    /// 点会话发出评论卡（message_type=105），发完或面板关掉就清空。
    /// </summary>
    private CommentShare? _pendingCommentShare;

    /// <summary>分享浮层标题在视频模式下的那份默认字（第一次开面板时从 XAML 的 x:Uid 结果里取走存着）。</summary>
    private string _shareHeaderDefault = string.Empty;

    /// <summary>悬停就先把会话列表拉上（NativeFeed 里还有 2 分钟缓存），点开面板不再干等。</summary>
    private void OnRepostPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_tornDown || !Douyin.Feed.IsLoggedIn || _shareTargets.Count > 0)
        {
            return;
        }

        _ = LoadShareTargetsAsync();
    }

    private async void OnShareFlyoutOpening(object? sender, object e)
    {
        if (_tornDown)
        {
            return;
        }

        // 两种面板同一枚浮层：带评论 = 评论分享（照官方 hideShareContent 关链接区），否则 = 视频分享。
        // 标题的默认字取自 XAML 那份 x:Uid（不重查资源：那枚键在 PRI 里是 "…​.Text"，
        // 用裸键名查会抛 0x80073B17 找不到 NamedResource，整个 Opening 一炸，面板就是"点了没反应"）。
        bool commentMode = _pendingCommentShare is not null;
        if (_shareHeaderDefault.Length == 0)
        {
            _shareHeaderDefault = ShareFlyoutHeader.Text;
        }

        ShareFlyoutHeader.Text = commentMode ? "把这条评论发给好友" : _shareHeaderDefault;
        ShareCopyRow.Visibility = commentMode ? Visibility.Collapsed : Visibility.Visible;
        ShareMoreButton.Visibility = commentMode ? Visibility.Collapsed : Visibility.Visible;
        // 分享按钮常驻（评论/视频两种模式都要多选后点它才发），链接区才按模式收起。
        ShareActionBar.Visibility = Visibility.Visible;
        ShareActionDivider.Visibility = Visibility.Visible;
        ShareTargetList.SelectedItems.Clear();
        ShareSelectedButton.IsEnabled = false;
        _shareTargetsView.Clear();
        _shareTargetsShown = 0;
        _shareTargetsActive = Array.Empty<ViewModels.ShareTargetRow>();
        ShareMoreRow.Visibility = Visibility.Collapsed;
        ShareMoreRing.IsActive = false;
        ShareNoMoreRow.Visibility = Visibility.Collapsed;
        ShareSearchBox.Text = string.Empty;
        _shareMoreBusy = false;
        ShareTargetList.ItemsSource = null;
        ShareTargetList.Visibility = Visibility.Collapsed;
        ShareTargetStatus.Text = string.Empty;
        ShareTargetStatus.Visibility = Visibility.Collapsed;
        ShareTargetRing.IsActive = false;
        ShareLoadingRow.Visibility = Visibility.Collapsed;

        if (!Douyin.Feed.IsLoggedIn)
        {
            ShareTargetStatus.Text = commentMode ? "登录后可以把这条评论发给朋友" : "登录后可以把视频分享给朋友";
            ShareTargetStatus.Visibility = Visibility.Visible;
            return;
        }

        ShareLoadingRow.Visibility = Visibility.Visible;
        ShareTargetRing.IsActive = true;
        IReadOnlyList<ViewModels.ShareTargetRow> rows = await LoadShareTargetsAsync();
        if (_tornDown)
        {
            return;
        }

        ShareTargetRing.IsActive = false;
        ShareLoadingRow.Visibility = Visibility.Collapsed;
        _shareTargetsActive = rows;
        ShareTargetList.ItemsSource = _shareTargetsView;
                AppendShareTargetPage(rows);
                ShareTargetList.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                // Loaded 触发时列表还是 Collapsed，ListView 的模板/内部 ScrollViewer 还没实例化。
                // 填完首屏并可见后强制模板+布局落地，再挂一次监听；不等下一次打开。
                if (rows.Count > 0)
                {
                    ShareTargetList.ApplyTemplate();
                    ShareTargetList.UpdateLayout();
                    WireShareScroll();
                }
        if (rows.Count == 0)
        {
            ShareTargetStatus.Text = _shareTargetsError.Length > 0
                ? "朋友列表没读回来：" + _shareTargetsError
                : "还没有可以分享的会话";
            ShareTargetStatus.Visibility = Visibility.Visible;
        }
    }

    private Task<IReadOnlyList<ViewModels.ShareTargetRow>> LoadShareTargetsAsync()
    {
        if (_shareTargets.Count > 0 && DateTimeOffset.UtcNow - _shareTargetsAt < TimeSpan.FromMinutes(2))
        {
            return Task.FromResult(_shareTargets);
        }

        return _shareTargetsLoading ??= LoadShareTargetsCoreAsync();
    }

    private async Task<IReadOnlyList<ViewModels.ShareTargetRow>> LoadShareTargetsCoreAsync()
    {
        // 官方面板的数据只吃 spotlight/relation 这一发；IM 会话列表只用来补名字/头像/会话 ticket。
        ImSharePanel panel;
        try
        {
            panel = await Task.Run(() => Douyin.Feed.ImSharePanelAsync(CancellationToken.None));
        }
        catch (Exception ex)
        {
            _shareTargetsError = ex.GetType().Name + " · " + ex.Message;
            MfLog.Write("app: 分享面板数据读取失败 " + ex.GetType().Name + " · " + ex.Message);
            _shareTargetsLoading = null;
            return Array.Empty<ViewModels.ShareTargetRow>();
        }

        var conversations = new List<ImConversation>();
        try
        {
            conversations.AddRange(await Task.Run(() => Douyin.Feed.ImConversationsAsync(false, CancellationToken.None)));
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 分享面板补会话失败 " + ex.GetType().Name + " · " + ex.Message);
        }

        IReadOnlyList<string> wantSecs = ViewModels.SharePanelComposer.WantedSecUids(panel);
        IReadOnlyDictionary<string, ImContact> contacts;
        try
        {
            contacts = await Task.Run(() => Douyin.Feed.ImUsersAsync(wantSecs, CancellationToken.None));
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 分享面板补资料失败 " + ex.GetType().Name + " · " + ex.Message);
            contacts = Douyin.Feed.ImCachedUsers(wantSecs);
        }

        var rows = ViewModels.SharePanelComposer.Build(panel, conversations, contacts).ToList();
        _shareTargets = rows;
        _shareTargetsAt = DateTimeOffset.UtcNow;
        _shareTargetsError = string.Empty;
        _shareTargetsLoading = null;
        return rows;
    }

        /// <summary>先摆一页；滚到底再 <see cref="LoadMoreShareTargetsAsync"/> 追下一页。</summary>
    private void AppendShareTargetPage(IReadOnlyList<ViewModels.ShareTargetRow> all)
    {
        int next = Math.Min(_shareTargetsShown + SharePageSize, all.Count);
        for (; _shareTargetsShown < next; _shareTargetsShown++)
        {
            _shareTargetsView.Add(all[_shareTargetsShown]);
        }

        // 全部装完就露出“暂时没有更多了”（与官网一致）；还有下一页时先收着。
        ShareNoMoreRow.Visibility = all.Count > 0 && _shareTargetsShown >= all.Count
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>列表模板落地后挂 ScrollViewer 监听（模板没落地时直接跳过，由上面填完首屏后再挂）。</summary>
        private void OnShareTargetListLoaded(object sender, RoutedEventArgs e) => WireShareScroll();

        private void WireShareScroll()
        {
            if (_shareScrollWired || _tornDown)
            {
                return;
            }

            ScrollViewer? viewer = FindDescendant<ScrollViewer>(ShareTargetList);
            if (viewer is null)
            {
                return;
            }

            _shareScrollWired = true;
            viewer.ViewChanged += OnShareTargetListScrolled;
        }

    private async void OnShareTargetListScrolled(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (e.IsIntermediate || sender is not ScrollViewer viewer || _shareMoreBusy
            || _shareTargetsShown >= _shareTargetsActive.Count)
        {
            return;
        }

        // 离底还有 80px 就提前接下一批，滚到底时已经铺好（官网也是这个手感）。
        if (viewer.ScrollableHeight - (viewer.VerticalOffset + viewer.ViewportHeight) > 80)
        {
            return;
        }

        await LoadMoreShareTargetsAsync();
    }

    private async Task LoadMoreShareTargetsAsync()
    {
        if (_shareMoreBusy || _shareTargetsShown >= _shareTargetsActive.Count)
        {
            return;
        }

        _shareMoreBusy = true;
        ShareMoreRing.IsActive = true;
        ShareMoreRow.Visibility = Visibility.Visible;
        ShareNoMoreRow.Visibility = Visibility.Collapsed;
        try
        {
            // 给加载行一拍可见的时间；本机列表是内存里的，下一批几乎立刻到。
            await Task.Delay(160);
            if (!_tornDown)
            {
                AppendShareTargetPage(_shareTargetsActive);
            }
        }
        finally
        {
            ShareMoreRing.IsActive = false;
            ShareMoreRow.Visibility = Visibility.Collapsed;
            _shareMoreBusy = false;
        }
    }

    /// <summary>搜索框：按显示名过滤（备注名优先的那枚就是 <see cref="ViewModels.ShareTargetRow.Name"/>）。</summary>
    private void OnShareSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
        {
            return;
        }

        string query = sender.Text.Trim();
        IReadOnlyList<ViewModels.ShareTargetRow> source = query.Length == 0
            ? _shareTargets
            : _shareTargets
                .Where(r => r.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();
        _shareTargetsActive = source;
        _shareTargetsView.Clear();
        ShareTargetList.SelectedItems.Clear();
        ShareSelectedButton.IsEnabled = false;
        _shareTargetsShown = 0;
        ShareMoreRow.Visibility = Visibility.Collapsed;
        ShareMoreRing.IsActive = false;
        ShareNoMoreRow.Visibility = Visibility.Collapsed;
        AppendShareTargetPage(source);
        ShareTargetList.Visibility = source.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShareTargetStatus.Text = source.Count == 0 ? "没有找到相关好友" : string.Empty;
        ShareTargetStatus.Visibility = source.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            if (FindDescendant<T>(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    /// <summary>多选状态变化：没选人时分享按钮置灰，选了一个以上才接。</summary>
    private void OnShareTargetSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_tornDown)
        {
            return;
        }

        ShareSelectedButton.IsEnabled = ShareTargetList.SelectedItems.Count > 0;
    }

    /// <summary>
    /// 左下「分享」：把当前选中的好友一次发一张卡。带评论 = 评论卡（105），否则 = 视频卡（8）；
    /// 每个好友都先走 609 换/续会话 ticket，再走同一条 message/send。逐条发，失败只影响那一条。
    /// </summary>
    private async void OnShareSelectedClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown)
        {
            return;
        }

        List<ViewModels.ShareTargetRow> rows = ShareTargetList.SelectedItems
            .OfType<ViewModels.ShareTargetRow>()
            .ToList();
        if (rows.Count == 0)
        {
            Toast("先选择要分享的好友");
            return;
        }

        CommentShare? comment = _pendingCommentShare;
        _pendingCommentShare = null;
        if (!TryShareLink(out _) && comment is null)
        {
            return;
        }

        ShareFlyout.Hide();
        var card = new ShareCard(
            ItemId ?? string.Empty,
            ShareTitle(),
            Cover ?? string.Empty,
            VideoWidth,
            VideoHeight,
            AuthorId ?? string.Empty,
            Avatar ?? string.Empty,
            comment);
        ToastBusy(rows.Count == 1 ? "正在分享给 " + rows[0].Name + "…" : "正在分享给 " + rows.Count + " 位好友…");

        int okCount = 0;
        var failed = new List<string>();
        foreach (ViewModels.ShareTargetRow row in rows)
        {
            if (_tornDown)
            {
                return;
            }

            ImConversation? conversation = await OpenShareConversationAsync(row);
            if (conversation is null)
            {
                failed.Add(row.Name);
                continue;
            }

            try
            {
                var (ok, _, note) = await Douyin.Feed.ImSendShareAsync(
                    conversation, card, CancellationToken.None);
                if (_tornDown)
                {
                    return;
                }

                if (ok)
                {
                    okCount++;
                    UsageStore.AddShare();
                    ShareAutoSaveService.OnShared(conversation.Id, card.Id, card.Title, row.Name);   // 该会话开着「保存发出的分享」才存
                }
                else
                {
                    failed.Add(row.Name + ShareNoteTail(note));
                }
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 分享给 " + row.Name + " 失败 " + ex.GetType().Name + " · " + ex.Message);
                failed.Add(row.Name);
            }
        }

        ShareTargetList.SelectedItems.Clear();
        ShareSelectedButton.IsEnabled = false;
        if (failed.Count == 0)
        {
            Toast(rows.Count == 1 ? "已分享给 " + rows[0].Name : "已分享给 " + okCount + " 位好友");
        }
        else
        {
            Toast("分享完成：成功 " + okCount + " 位，失败 " + failed.Count + " 位（" + failed[0] + "）");
        }
    }

    /// <summary>分享前给这一行换/续会话 ticket：群走已有会话，单聊先走 609（已有也刷新）。</summary>
    private async Task<ImConversation?> OpenShareConversationAsync(ViewModels.ShareTargetRow row)
    {
        ImConversation? conversation = row.Conversation;
        if (conversation is not null && conversation.Type == 2)
        {
            return conversation;
        }

        try
        {
            ImConversation? opened = await Douyin.Feed.ImConversationWithUserAsync(
                row.Uid, row.SecUid, row.UserShortId, CancellationToken.None);
            if (opened is not null)
            {
                return opened;
            }
        }
        catch (TaskCanceledException)
        {
            MfLog.Write("app: 分享打开会话超时 " + row.Uid);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 分享打开会话失败 " + row.Uid + " · " + ex.GetType().Name + " · " + ex.Message);
        }

        return conversation;
    }

    /// <summary>面板关掉没发：评论模式退出，下次打开回到视频分享。</summary>
    private void OnShareFlyoutClosed(object? sender, object e) => _pendingCommentShare = null;

    /// <summary>
    /// 分享成功那声里要不要补一句形状上的交代：<see cref="Douyin.Feed"/> 正常发出去只回"发出去（id=…）"，
    /// 这句不必上屏；评论卡被平台拒、改发文本那一类才会带回人话，得让用户看见到底发出去的是个什么。
    /// </summary>
    private static string ShareNoteTail(string note) =>
        note.Length == 0 || note.StartsWith("发出去", StringComparison.Ordinal) ? string.Empty : " · " + note;

    /// <summary>
    /// 评论行/回复卡上的"分享"：照官方网页的门控——<c>status</c> 不在 {1, 5} 里就提示"此评论不支持分享"
    /// （官方 chunk 里的原判式是 <c>![5,1].includes(status)</c>）。
    /// 过了门控就切到评论模式开分享浮层，锚在点下去那枚按钮边上。
    /// </summary>
    private void OnCommentShareClick(object sender, RoutedEventArgs e)
    {
        if (_tornDown || (sender as FrameworkElement)?.DataContext is not ViewModels.CommentRowViewModel row)
        {
            return;
        }

        if (!CommentShareable(row.Status))
        {
            Toast("此评论不支持分享");
            return;
        }

        _pendingCommentShare = new CommentShare(
            row.Id, row.Text, row.Author, row.SingleImageUrl.Length > 0 ? row.SingleImageUrl : row.StickerUrl,
            row.AuthorSecUid);
        ShareFlyout.ShowAt((FrameworkElement)sender);
    }

    /// <summary>回复卡的"分享"（卡片把整张卡与锚点一起抛上来）：与一级评论同一套门控与面板。</summary>
    private void OnReplyShareTapped(object? sender, ViewModels.CommentReplyRowViewModel reply)
    {
        if (_tornDown || sender is not FrameworkElement anchor)
        {
            return;
        }

        if (!CommentShareable(reply.Status))
        {
            Toast("此评论不支持分享");
            return;
        }

        _pendingCommentShare = new CommentShare(
            reply.Id, reply.Text, reply.Author, reply.SingleImageUrl.Length > 0 ? reply.SingleImageUrl : reply.StickerUrl,
            reply.AuthorSecUid);
        ShareFlyout.ShowAt(anchor);
    }

    /// <summary>官方那道门：status ∈ {1, 5} 才能分享，其余一律"此评论不支持分享"。</summary>
    private static bool CommentShareable(int status) => status is 1 or 5;

    private void OnShareCopyClick(object sender, RoutedEventArgs e)
    {
        ShareFlyout.Hide();
        CopyShareLink();
    }

    /// <summary>「更多」菜单：复制视频源地址（走抖音官方 web_shorten 换短链，失败回退长链）。</summary>
    private void OnShareCopyVideoSourceClick(object sender, RoutedEventArgs e)
    {
        ShareFlyout.Hide();
        CopyShareLink();
    }

    /// <summary>「更多」菜单：复制这条作品的 BGM 直链（music.play_url）。</summary>
    private void OnShareCopyMusicUrlClick(object sender, RoutedEventArgs e)
    {
        ShareFlyout.Hide();
        string music = Music ?? string.Empty;
        if (music.Length == 0)
        {
            Toast("这条没有音乐地址");
            return;
        }

        CopyText(music);
        Toast("音乐地址已复制：" + music);
    }

    /// <summary>复制视频链接：先走官网 copy_link 同一条 web_shorten；失败才回退规范长链。</summary>
    private void CopyShareLink() => _ = CopyShareLinkAsync();

    private async Task CopyShareLinkAsync()
    {
        if (!TryShareLink(out string fallback))
        {
            return;
        }

        string id = ItemId ?? string.Empty;
        string link = fallback;
        if (id.Length > 0)
        {
            ToastBusy("正在生成分享链接");
            (string shortUrl, string note) = await Douyin.Feed.ShortLinkAsync(id, CancellationToken.None);
            if (_tornDown)
            {
                return;
            }

            if (shortUrl.Length > 0)
            {
                link = shortUrl;
            }
            else
            {
                MfLog.Write("app: 复制链接短链生成失败，回退长链 · " + note);
            }
        }

        CopyText(link);
        Toast("分享链接已复制：" + link);
    }

    private static void CopyText(string text)
    {
        Windows.ApplicationModel.DataTransfer.DataPackage pkg = new();
        pkg.SetText(text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
    }

    /// <summary>
    /// Windows 系统分享（分享面板与右键菜单共用）：先把视频 id 换成官网同款
    /// <c>v.douyin.com</c> 短链，失败才回退规范长链；复制链接走同一条 web_shorten。
    /// </summary>
    private async Task OpenSystemShareAsync()
    {
        if (!TryShareLink(out string link))
        {
            return;
        }

        // 标题/长链在等待短链之前就定格：请求途中换台也不能把旧链接配上新标题
        string title = ShareTitle();
        string id = ItemId ?? string.Empty;
        if (id.Length > 0)
        {
            ToastBusy("正在生成分享链接");
            (string shortUrl, string note) = await Douyin.Feed.ShortLinkAsync(id, CancellationToken.None);
            if (_tornDown)
            {
                return;
            }

            if (shortUrl.Length > 0)
            {
                link = shortUrl;
            }
            else
            {
                MfLog.Write("app: 短链生成失败，系统分享回退长链 · " + note);
            }
        }

        try
        {
            IntPtr hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(HostWindow().Id);
            // 只有系统报“分享完成”（DataPackage.ShareCompleted）才回调记账：
            // 打开面板、取消、只复制链接都不算转发。
            SystemShare.Show(hwnd, title, link, "抖音视频", UsageStore.AddShare);
            Toast("已打开系统分享");
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 系统分享打不开 " + ex.GetType().Name + " · " + ex.Message);
            Toast("系统分享打不开：" + ex.Message);
        }
    }

    private bool TryShareLink(out string link)
    {
        string id = ItemId ?? string.Empty;
        if (id.Length == 0)
        {
            link = string.Empty;
            Toast("这条还没拿到 id，分享不了");
            return false;
        }

        link = "https://www.douyin.com/video/" + id;
        return true;
    }

    /// <summary>分享文本的标题：优先后半段描述，没有就用作者，再兜底一句通用文案。</summary>
    private string ShareTitle()
    {
        string desc = (Desc ?? string.Empty).Trim().ReplaceLineEndings(" ");
        if (desc.Length > 0)
        {
            return desc.Length > 60 ? desc[..60] + "…" : desc;
        }

        string author = (Author ?? string.Empty).Trim();
        return author.Length > 0 ? "@" + author + " 的视频" : "分享一条视频";
    }

    /// <summary>
    /// 音量滑块变了：拖动途中就把值写进设置（MVVM），好让播放器实时跟着变。
    ///
    /// **判定"这是不是用户在动它"靠音量小窗开没开**：
    /// - 一律写不行——XAML 初值、布局期内部纠偏、Flyout 挂载拆卸都会动滑块的值，那些经双向绑定会把设置冲掉
    ///   （2026-10-13 实测：连续启动三次，Volume 被冲成 0、0、99）；
    /// - 只认松手事件也不行——要指望 Thumb 把已处理的指针事件放行，而且真松手那一刻的值还要再读一次。
    /// 滑块只在那个小窗里，所以"小窗开着"就是"用户在动它"的充分判据。
    /// </summary>
    private void OnVolumeSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        int percent = (int)Math.Round(e.NewValue);

        if (!VolumeFlyout.IsOpen)
        {
            return; // 小窗没开：这一发是载入/布局来的，不是用户
        }

        CommitVolume(percent);
    }

    /// <summary>
    /// 鼠标停在音量图标上就把滑块条亮出来（抖音网页端就是这个手感）。
    /// **必须用 <see cref="FlyoutShowMode.Transient"/>**：默认那档（Standard）会把焦点抓进浮出层，
    /// 而这一发是从悬停里发起的——按钮没被点过、没有焦点，那一套焦点/light-dismiss 逻辑会当场把条收掉
    /// （用户实测"一打开就关闭"）。Transient 不抢焦点，收条交给下面那只悬停表。
    /// </summary>
    private void OnVolumePointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _volumeHoverTimer.Stop();
        if (!VolumeFlyout.IsOpen)
        {
            VolumeFlyout.ShowAt(VolumeButton, new FlyoutShowOptions { ShowMode = FlyoutShowMode.Transient });
        }
    }

    private void OnVolumePointerExited(object sender, PointerRoutedEventArgs e) => _volumeHoverTimer.Start();

    private void OnVolumeFlyoutPointerEntered(object sender, PointerRoutedEventArgs e) => _volumeHoverTimer.Stop();

    private void OnVolumeFlyoutPointerExited(object sender, PointerRoutedEventArgs e) => _volumeHoverTimer.Start();

    /// <summary>
    /// 点音量图标 = 在"静音 / 上一次的音量"之间来回（用户 2026-10-14 点名的行为）。
    /// 记住的那个数只在控件里、只活这一次运行；解静音时它要是 0 就给回 100。
    /// </summary>
    private void OnVolumeClick(object sender, RoutedEventArgs e)
    {
        int now = Math.Clamp(Volume, 0, 100);
        if (now > 0)
        {
            _volumeBeforeMute = now;
            CommitVolume(0);
            return;
        }

        CommitVolume(_volumeBeforeMute > 0 ? _volumeBeforeMute : 100);
    }

    /// <summary>
    /// 滚轮调音量：鼠标停在音量图标上、或停在音量小窗里都能滚（向上＝大声，一格 <see cref="VolumeWheelStep"/>）。
    /// 小窗是独立的弹出树，事件不会冒到按钮上，所以两处各挂一条；滑块自己也挂——它若先把滚轮标成已处理，
    /// 上面那条就收不到了。**这一发必须 Handled 置真**：视频页这只滚轮是"换台"的
    /// （宿主 ForYouPage/FollowingPage 的 HandleWheel 收的就是未处理的滚轮），不拦住整页会跟着上下翻。
    /// </summary>
    private void OnVolumeWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(null).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        e.Handled = true;
        CommitVolume(Volume + (delta > 0 ? VolumeWheelStep : -VolumeWheelStep));
    }

    /// <summary>
    /// 把音量落实：依赖属性（播放器 + 页面那条绑定）与共享设置 VM（落盘）一起写。
    /// 滑块拖动、点图标静音/解静音都走这一条，别各自写一套。
    /// 落盘写的是视频那路自己的 <see cref="ViewModels.AppSettingsViewModel.VideoVolume"/>；
    /// 总闸（总开关/总音量/副开关）不归这条管，它们变了走 <see cref="OnSoundSettingsChanged"/>。
    /// </summary>
    private void CommitVolume(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        Volume = percent;
        AppSettings().VideoVolume = percent;
    }

    /// <summary>MF 的音量是 0~1 浮点：该路自己的百分比（0~100）乘上总闸门
    /// （总开关×总音量×视频副开关，见 AppSettingsViewModel.VideoOutFactor），候场那条一律静音。
    /// 页面上的滑块只表现“该路音量”那一枚，总闸不在这枚控件上出面。</summary>
    private void ApplyVolume()
    {
        int percent = Math.Clamp(Volume, 0, 100);
        double gate = AppSettings().VideoOutFactor;
        double applied = _standby ? 0 : percent / 100.0 * gate;
        _player.Volume = applied;
        // 候场页不要把 BGM 的 MediaPlayer 也写成 0：那枚控件和前台共用应用的音频会话组，
        // 写 0 会把整组静音（前台 mpv 的 WASAPI 会话显示 volume=0.00，实际没声）。
        if (!_standby)
        {
            _bgm.Volume = applied;
        }

        // 音量这条链横跨两套后端，且「候场那条一律 0」很容易把正在播的那条也压成 0。
        // 这行日志是排查「视频没声音」的第一现场：档位、总闸、候场三样一次看全。
        MfLog.Write($"app: 音量 → {applied:F2}（档 {percent} · 闸 {gate:F2} · 候场 {( _standby ? "是" : "否")}）");

        // 这条灌下去不会再被当成用户操作：ValueChanged 直接丢（见 OnVolumeSliderChanged），写设置走滑块或点图标
        if (VolumeSlider.Value != percent)
        {
            VolumeSlider.Value = percent;
        }
    }
}
