using Windows.Media.Core;
using Windows.Media.Playback;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>音乐页入口参数：music_id 必带；封面是入口块顺手垫的那张（详情没回来前先有图）。</summary>
public sealed record MusicDetailArgs(string MusicId, string Cover = "");

/// <summary>
/// 音乐页：封面/曲名/作者 + 播放（裸 MediaPlayer，音频没有画面可挂）+ 复制音频链接。
/// 数据走 <see cref="MusicDetailViewModel"/>（music/detail）；音频地址是静态 CDN，拿来即放。
/// </summary>
public sealed partial class MusicDetailPage : Page
{
    private readonly MediaPlayer _player = new();
    private readonly DispatcherQueueTimer _tick;
    private bool _timerWriting;
    private bool _seeking;
    private bool _starting;

    public MusicDetailViewModel ViewModel { get; } = new();

    public MusicDetailPage()
    {
        InitializeComponent();
        _player.MediaFailed += OnMediaFailed;
        _player.PlaybackSession.PlaybackStateChanged += OnPlaybackStateChanged;
        _tick = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _tick.Interval = TimeSpan.FromMilliseconds(500);
        _tick.Tick += OnTick;
    }

    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            StatusText.Text = "音频打不开：" + args.ErrorMessage;
            SetGlyph(playing: false);
        });
    }

    private void OnPlaybackStateChanged(MediaPlaybackSession session, object sender)
    {
        bool playing = session.PlaybackState == MediaPlaybackState.Playing;
        _ = DispatcherQueue.TryEnqueue(() => SetGlyph(playing));
    }

    /// <summary>宿主导航入口（与其他二级页同款静态 Open）。</summary>
    public static void Open(Frame frame, string musicId, string cover = "")
    {
        if (!frame.Navigate(typeof(MusicDetailPage), new MusicDetailArgs(musicId, cover)))
        {
            MfLog.Write("app: 音乐页导航失败 " + musicId);
        }
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not MusicDetailArgs args || args.MusicId.Length == 0)
        {
            StatusText.Text = "没有带上音乐 id，开不了";
            return;
        }

        ViewModel.SetPreviewCover(args.Cover);
        _ = StartAsync(args.MusicId);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _tick.Stop();
        _player.Pause();
    }

    /// <summary>详情就绪就把音频架上开播；二次进页（返回栈回来）详情已在，直接续播。</summary>
    private async Task StartAsync(string musicId)
    {
        if (_starting)
        {
            return;
        }

        _starting = true;
        try
        {
            await ViewModel.LoadAsync(musicId);
            if (!ViewModel.HasAudio)
            {
                return;
            }

            if (_player.Source is null)
            {
                string audio = ViewModel.Track.Audio;
                _player.Source = MediaSource.CreateFromUri(new Uri(audio));
                _player.Play();
                MfLog.Write("app: 音乐起播 " + (audio.Length > 90 ? audio[..90] + "…" : audio));
            }
            else
            {
                _player.Play();
            }

            _tick.Start();
        }
        finally
        {
            _starting = false;
        }
    }

    private void OnPlayClick(object sender, RoutedEventArgs e)
    {
        if (_player.Source is null)
        {
            return;
        }

        if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
        {
            _player.Pause();
        }
        else
        {
            _player.Play();
        }
    }

    private void SetGlyph(bool playing) => PlayGlyph.Glyph = playing ? "\uE769" : "\uE768";

    private void OnTick(DispatcherQueueTimer sender, object args)
    {
        var session = _player.PlaybackSession;
        double total = session.NaturalDuration.TotalSeconds;
        if (total > 0)
        {
            ProgressSlider.Maximum = total;
        }

        _timerWriting = true;
        ProgressSlider.Value = session.Position.TotalSeconds;
        _timerWriting = false;
        TimeText.Text = Format(session.Position) + " / " + Format(session.NaturalDuration);
    }

    private static string Format(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}" : $"{t.Minutes}:{t.Seconds:D2}";

    private void OnProgressPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) => _seeking = true;

    private void OnProgressPointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_seeking)
        {
            return;
        }

        _seeking = false;
        SeekHere();
    }

    /// <summary>没进拖拽态的 ValueChanged = 直接点在轨道上：也 seek。</summary>
    private void OnProgressValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_timerWriting && !_seeking)
        {
            SeekHere();
        }
    }

    private void SeekHere()
    {
        if (_player.Source is null)
        {
            return;
        }

        _player.Position = TimeSpan.FromSeconds(ProgressSlider.Value);
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        string audio = ViewModel.Track.Audio;
        if (audio.Length == 0)
        {
            StatusText.Text = "还没有音频地址可复制";
            return;
        }

        var package = new DataPackage();
        package.SetText(audio);
        Clipboard.SetContent(package);
        StatusText.Text = "音频链接已复制";
    }
}
