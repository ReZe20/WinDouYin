using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Media.Core;
using Windows.Media.Playback;
using WinDouYin.ViewModels;

namespace WinDouYin.Controls;

/// <summary>
/// 悬停展开卡里的图文预览：把 <c>imagepost://url1|url2|…</c> 里的图逐张轮播出来。
///
/// 为什么另起一枚控件而不塞舞台：MfStageControl 的图文层与 MF 播放器、手势层、幕布、实况视频
/// 强耦合，是整页舞台；浮卡只要「看得到图、看得到第几张」。图走项目现成的
/// <see cref="ImagePostDecoder"/>（WebP 由 WIC 解码、带抖音媒体头、按显示宽缩着解），
/// **一次只留一张解码帧**，换页就把上一张 <c>Release</c> 还掉，不让悬停一张卡压出几十 MB。
///
/// 不吃命中测试：浮卡那枚 Tapped（点卡进播放页）、滚轮、PointerExited 全归页面管，
/// 这层只管显示与自动轮播。换卡/收起必须调 <see cref="Clear"/> 停表还账。
/// </summary>
public sealed partial class GrowImagePreview : UserControl
{
    internal const string Scheme = "imagepost://";

    /// <summary>静态图停留时长，与播放页舞台的 ArmImageDwell 同一档。</summary>
    private static readonly TimeSpan Dwell = TimeSpan.FromSeconds(3);

    private readonly DispatcherQueueTimer _timer;
    private string[] _urls = [];
    private DecodedFrame? _frame;
    private int _index;

    /// <summary>换卡/收卡的版本号：旧那一发解码回来时图不挂、账当场还。</summary>
    private int _version;

    /// <summary>同一版内的请求序号：网络慢时只认最后发出的那一发，避免几张图同时抢着上屏。</summary>
    private int _seq;

    /// <summary>
    /// 图文帖的 BGM：图文帖自己没有音轨，预览要出声只能放 <c>music.play_url</c>
    /// （取数层已抽进 <c>VideoCard.Music</c>）。声音开关与视频预览同一套口径
    /// （卡片独立开关 VideoPreviewSoundOn + 视频那路的生效音量），只是播放核从 MF 播放器
    /// 换成了这枚纯音频的 MediaPlayer——它不需要进可视化树，也不占画面。
    /// </summary>
    private readonly MediaPlayer _audio = new();

    private string _music = string.Empty;

    /// <summary>设置监听是否已挂：离树就解，别让被缓存的页面在后台继续听设置变化。</summary>
    private bool _soundHooked;

    public GrowImagePreview()
    {
        InitializeComponent();
        _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _timer.Interval = Dwell;
        _timer.Tick += OnTick;

        // 图文帖的 BGM 通常比一轮轮播短，循环起来才是"预览在响"而不是"响一段就哑了"
        _audio.AutoPlay = false;
        _audio.IsLoopingEnabled = true;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>喂一条卡带的 Play 与 BGM；不是图文串就清空。控件是全页唯一一枚，换卡前先 Clear。</summary>
    public void SetSource(string play, string music)
    {
        _version++;
        _seq++;
        _timer.Stop();
        ClearFrameView();      // 先把图源摘下来，再 Dispose 旧帧，别让 XAML 拿着已关闭的 Source
        _urls = Parse(play);
        _index = 0;
        _music = music;

        if (_urls.Length == 0)
        {
            PagerBox.Visibility = Visibility.Collapsed;
            StopAudio();
            return;
        }

        PagerBox.Visibility = _urls.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        PagerText.Text = "1 / " + _urls.Length;
        StartAudio();
        _ = ShowAsync(0, _version);

        if (_urls.Length > 1)
        {
            _timer.Start();
        }
    }

    /// <summary>浮卡收起 / 换卡 / 页面切换：停表、清帧、把解码账还掉，BGM 一并停。</summary>
    public void Clear()
    {
        _version++;
        _seq++;
        _timer.Stop();
        ClearFrameView();
        _urls = [];
        _index = 0;
        _music = string.Empty;
        PagerBox.Visibility = Visibility.Collapsed;
        StopAudio();
    }

    private void OnTick(DispatcherQueueTimer sender, object args)
    {
        if (_urls.Length > 1)
        {
            _ = ShowAsync(_index + 1, _version);
        }
    }

    // ===== BGM：与视频预览同一套声音口径（卡片独立开关 + 视频那路生效音量） =====

    /// <summary>悬停展开才起播；BGM 为空（图文帖也可能没有声轨）就什么都不做。</summary>
    private void StartAudio()
    {
        if (_music.Length == 0)
        {
            StopAudio();
            return;
        }

        try
        {
            _audio.Source = MediaSource.CreateFromUri(new Uri(_music));
            ApplySound();
            if (!AppSettings().VideoPreviewSoundOn)
            {
                return;   // 卡片静音档：不 Play，也不把 MediaPlayer 写成 0/静音（会连累应用会话组）
            }

            _audio.Play();
        }
        catch (Exception ex)
        {
            // 与预览解码同一口径：一路音频起不来不该拖住整张卡
            MfLog.Write("app: 展卡图文 BGM 起播失败 " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>收起/换卡：停声并把源摘掉，别在看不见的地方接着响。</summary>
    private void StopAudio()
    {
        try
        {
            _audio.Pause();
            _audio.Source = null;
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 展卡图文 BGM 停止失败 " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>
    /// 与 <see cref="FeaturedPreviewControl.ApplySound"/> 同一口径：卡片自己的开关
    /// <c>VideoPreviewSoundOn</c> 过了闸才出声，音量取视频那路的生效系数（总闸 × 视频副开关 × 视频音量）；
    /// 不过闸一律写死静音。设置页/播放页/卡片开关任何一处改动都由 <see cref="OnSettingsChanged"/> 补一发。
    /// </summary>
    private void ApplySound()
    {
        AppSettingsViewModel vm = AppSettings();
        if (vm.VideoPreviewSoundOn)
        {
            _audio.IsMuted = false;
            _audio.Volume = Math.Clamp(vm.VideoFactor, 0.0, 1.0);
            return;
        }

        // 不写 IsMuted/Volume=0：MediaPlayer 的静音会落到应用音频会话组，连累前台舞台；
        // 静音档只需要让它停下来。
        _audio.Pause();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_soundHooked)
        {
            return;
        }

        _soundHooked = true;
        AppSettings().PropertyChanged += OnSettingsChanged;
        ApplySound();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_soundHooked)
        {
            _soundHooked = false;
            AppSettings().PropertyChanged -= OnSettingsChanged;
        }

        // 控件离树 = 浮卡收起或被换下：声音必须当场断，不能等下一发 Clear
        StopAudio();
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppSettingsViewModel.VideoPreviewSoundOn)
            or nameof(AppSettingsViewModel.SoundOn)
            or nameof(AppSettingsViewModel.MasterVolume)
            or nameof(AppSettingsViewModel.VideoSoundOn)
            or nameof(AppSettingsViewModel.VideoVolume))
        {
            ApplySound();
        }
    }

    private static AppSettingsViewModel AppSettings() =>
        ((App)Application.Current).ViewModel.AppSettingsVM;

    private async Task ShowAsync(int index, int version)
    {
        if (_urls.Length == 0)
        {
            return;
        }

        int at = ((index % _urls.Length) + _urls.Length) % _urls.Length;
        int seq = ++_seq;

        // 浮卡宽不过三百多 DIP，按 2 倍留余量缩着解；下限与上限都由解码器兜。
        int width = Math.Clamp((int)Math.Ceiling(ActualWidth * 2), 320, ImagePostDecoder.MaxDecodeWidth);

        DecodedFrame? frame = null;
        try
        {
            frame = await ImagePostDecoder.LoadAsync(_urls[at], width);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 展卡图文预览解码失败 " + ex.GetType().Name + " " + ex.Message);
        }

        if (version != _version || seq != _seq)
        {
            frame?.Release(closeSource: true);
            return;
        }

        // 先把新帧挂上再放旧帧：旧帧的图源被 XAML 用着的那一拍不能 Dispose。
        DecodedFrame? old = _frame;
        _frame = frame;
        Front.Source = frame?.Source;
        Backdrop.Visibility = frame is not null ? Visibility.Visible : Visibility.Collapsed;
        _index = at;
        PagerText.Text = (at + 1) + " / " + _urls.Length;
        old?.Release(closeSource: true);
    }

    /// <summary>把正片图源摘掉，再把解码帧还账；铺底一并收起，露出底下那张静态封面。</summary>
    private void ClearFrameView()
    {
        Front.Source = null;
        Backdrop.Visibility = Visibility.Collapsed;
        ReleaseFrame();
    }

    private void ReleaseFrame()
    {
        DecodedFrame? frame = _frame;
        _frame = null;
        frame?.Release(closeSource: true);
    }

    /// <summary>
    /// 拆 <c>imagepost://</c>：图片列表由取数层 ParseCards 抽好写进 Play，不用另发接口。
    /// 实况图那一项是「图~live~实拍mp4」，浮卡只做静态图预览，丢掉 mp4 段（与舞台 ShowImagePost 同口径）。
    /// </summary>
    internal static string[] Parse(string play)
    {
        if (!play.StartsWith(Scheme, StringComparison.Ordinal))
        {
            return [];
        }

        return play[Scheme.Length..]
            .Split('|', StringSplitOptions.RemoveEmptyEntries)
            .Select(StillOf)
            .Where(static url => url.Length > 0)
            .ToArray();
    }

    private static string StillOf(string entry)
    {
        int live = entry.IndexOf("~live~", StringComparison.Ordinal);
        return live > 0 ? entry[..live] : entry;
    }
}
