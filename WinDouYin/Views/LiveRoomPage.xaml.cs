using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.Media.Core;
using Windows.Media.Playback;
using WinDouYin.Contracts;

namespace WinDouYin.Views;

/// <summary>从直播宫格进观看页时带的那一场。</summary>
public sealed record LiveRoomPageArgs(LiveRoom Room);

/// <summary>
/// 直播观看页：只做看的部分（见 XAML 顶部说明）。
/// 取流顺序：先用进房接口换一份最新的 HLS（顺带确认这一场还在播），失败/没流才回退到宫格那条里的地址。
/// 离场一律 Pause + Source=null，不把一路直播留在后台偷跑。
/// </summary>
public sealed partial class LiveRoomPage : Page, INotifyPropertyChanged
{
    private readonly MediaPlayer _player = new();
    private readonly DispatcherQueue _ui;

    private LiveRoom? _room;

    /// <summary>宫格带进来的 HLS：进房接口失败时用它兜底，也用来在首路播放失败后换一次源。</summary>
    private string _fallbackHls = string.Empty;

    private string _playingUrl = string.Empty;
    private bool _triedFallback;

    /// <summary>取流/重连的代次：离开或重试之后回来的旧回包一律丢掉。</summary>
    private int _version;

    /// <summary>封面/头像的代次：宫格那份与进房那份先后到，只认最后发起的那一发。</summary>
    private int _imageVersion;

    private bool _left;
    private bool _released;
    private bool _loaded;
    private bool _muted;
    private bool _busy;

    private ImageSource? _cover;
    private string _ownerName = string.Empty;
    private string _titleText = string.Empty;
    private ImageSource? _avatar;
    private string _viewerLine = string.Empty;
    private string _messageTitle = string.Empty;
    private string _messageDetail = string.Empty;
    private Visibility _chrome = Visibility.Collapsed;
    private Visibility _skeleton = Visibility.Collapsed;
    private Visibility _message = Visibility.Collapsed;

    private Storyboard? _skeletonPulse;
    private bool _skeletonActive;

    public LiveRoomPage()
    {
        InitializeComponent();
        _ui = DispatcherQueue;

        // 播放核现在就建：MediaPlayerElement 不等任何初始化回调（与 MfStageControl 同法）
        Player.SetMediaPlayer(_player);
        _player.AutoPlay = true;
        _player.IsLoopingEnabled = false;
        _player.Volume = Math.Clamp(Settings.AppSettingsVM.Volume, 0, 100) / 100.0;

        // MediaPlayer 的事件从媒体线程抛出，一律转回 UI 线程再碰 XAML
        _player.MediaOpened += (_, _) => _ui.TryEnqueue(OnMediaOpened);
        _player.MediaFailed += (_, e) => _ui.TryEnqueue(() => OnMediaFailed(e));
        _player.MediaEnded += (_, _) => _ui.TryEnqueue(OnMediaEnded);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ViewModels.SettingsViewModel Settings { get; } = ((App)Application.Current).ViewModel;

    /// <summary>封面/头像一律以 <see cref="ImageSource"/> 出场：这两处是增量绑定（OneWay），
    /// 拿字符串去喂 Image.Source / ImageBrush.ImageSource 会在更新那一下抛
    /// "The value cannot be converted to type ImageSource"，把整发进房结果连带吞掉。</summary>
    public ImageSource? Cover
    {
        get => _cover;
        private set => Set(ref _cover, value);
    }

    public string OwnerName
    {
        get => _ownerName;
        private set => Set(ref _ownerName, value);
    }

    public string TitleText
    {
        get => _titleText;
        private set => Set(ref _titleText, value);
    }

    public ImageSource? Avatar
    {
        get => _avatar;
        private set => Set(ref _avatar, value);
    }

    public string ViewerLine
    {
        get => _viewerLine;
        private set
        {
            if (!Set(ref _viewerLine, value))
            {
                return;
            }

            Raise(nameof(ViewerVisibility));
        }
    }

    public Visibility ViewerVisibility =>
        ViewerLine.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string MessageTitle
    {
        get => _messageTitle;
        private set => Set(ref _messageTitle, value);
    }

    public string MessageDetail
    {
        get => _messageDetail;
        private set => Set(ref _messageDetail, value);
    }

    public Visibility ChromeVisibility
    {
        get => _chrome;
        private set => Set(ref _chrome, value);
    }

    public Visibility SkeletonVisibility
    {
        get => _skeleton;
        private set => Set(ref _skeleton, value);
    }

    public Visibility MessageVisibility
    {
        get => _message;
        private set => Set(ref _message, value);
    }

    public string MuteGlyph => _muted ? "\uE74F" : "\uE767";

    public string MuteTooltip => Strings.Get(_muted ? "Live_Unmute" : "Live_Mute");

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        if (e.Parameter is not LiveRoomPageArgs args || args.Room.WebRid.Length == 0)
        {
            ShowMessage(ended: false, Strings.Get("Live_UnavailableDetail"));
            return;
        }

        _left = false;
        _released = false;
        _busy = false;
        _triedFallback = false;
        _playingUrl = string.Empty;
        _room = args.Room;
        _fallbackHls = args.Room.HlsUrl;
        ApplyRoom(args.Room);

        if (Player.MediaPlayer is null)
        {
            try
            {
                Player.SetMediaPlayer(_player);
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 直播播放器挂回失败 " + ex.GetType().Name + " · " + ex.Message);
            }
        }

        ShowSkeleton();
        int version = ++_version;
        _ = ConnectAsync(version);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        Release();
        base.OnNavigatedFrom(e);
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        if (SkeletonVisibility == Visibility.Visible)
        {
            BeginSkeletonPulse();
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        StopSkeletonPulse();

        // 窗口关闭等不走 OnNavigatedFrom 的场合也得把流放掉
        if (!_left)
        {
            Release();
        }
    }

    /// <summary>
    /// 进房接口取最新 HLS（web_rid 口径，别拿 room_id 当参数）。
    /// 直播已结束（status=4）直接摆结束态；接口失败就回退到宫格那条的地址，两条都没有才算看不了。
    /// </summary>
    private async Task ConnectAsync(int version)
    {
        LiveRoom initial = _room!;
        try
        {
            LiveRoomResult result = await Douyin.Feed.LiveRoomEnterAsync(initial.WebRid, CancellationToken.None);
            if (_left || version != _version)
            {
                return;
            }

            if (result.Room is { } entered)
            {
                _room = entered;
                ApplyRoom(entered);
            }

            LiveRoom room = _room!;
            if (room.Status == 4)
            {
                ShowMessage(ended: true, string.Empty);
                return;
            }

            string url = room.HlsUrl.Length > 0 ? room.HlsUrl : _fallbackHls;
            if (url.Length == 0)
            {
                ShowMessage(ended: false, result.Note);
                return;
            }

            Play(url);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 直播进房失败 " + ex.GetType().Name + " · " + ex.Message);
            if (_left || version != _version)
            {
                return;
            }

            if (_fallbackHls.Length > 0)
            {
                Play(_fallbackHls);
            }
            else
            {
                ShowMessage(ended: false, ex.Message);
            }
        }
    }

    private void Play(string url)
    {
        try
        {
            _playingUrl = url;
            _player.Source = MediaSource.CreateFromUri(new Uri(url));
            _player.Play();
            MfLog.Write("app: 直播起播 " + url.Length + " 字符 · " + SafeHost(url));
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 直播起播失败 " + ex.GetType().Name + " · " + ex.Message);
            ShowMessage(ended: false, ex.Message);
        }
    }

    private void OnMediaOpened()
    {
        if (_left)
        {
            return;
        }

        // 源落地之前下发的那发 Play 偶尔不算数：开出来还没在放就再点一次（与 MfStageControl 同一兜底）
        try
        {
            if (_player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
            {
                _player.Play();
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 直播补起播失败 " + ex.GetType().Name + " · " + ex.Message);
        }

        StopSkeletonPulse();
        SkeletonVisibility = Visibility.Collapsed;
        MessageVisibility = Visibility.Collapsed;
        ChromeVisibility = Visibility.Visible;
    }

    private void OnMediaFailed(MediaPlayerFailedEventArgs e)
    {
        if (_left)
        {
            return;
        }

        MfLog.Write("app: 直播播放失败 " + e.Error + " · " + e.ErrorMessage + " · " + SafeHost(_playingUrl));

        // 进房换来的那一路失败时，给宫格那条地址一次机会（两条通常是同一个 CDN，但不保证）
        if (!_triedFallback && _fallbackHls.Length > 0
            && !string.Equals(_fallbackHls, _playingUrl, StringComparison.Ordinal))
        {
            _triedFallback = true;
            Play(_fallbackHls);
            return;
        }

        ShowMessage(ended: false, e.ErrorMessage);
    }

    /// <summary>直播流结束（主播下播/CDN 断流）：摆结束态，重试会重新进房。</summary>
    private void OnMediaEnded()
    {
        if (_left)
        {
            return;
        }

        MfLog.Write("app: 直播流结束 · " + SafeHost(_playingUrl));
        ShowMessage(ended: true, string.Empty);
    }

    private void ShowSkeleton()
    {
        MessageVisibility = Visibility.Collapsed;
        ChromeVisibility = Visibility.Collapsed;
        SkeletonVisibility = Visibility.Visible;

        if (_loaded)
        {
            BeginSkeletonPulse();
        }
    }

    private void ShowMessage(bool ended, string? detail)
    {
        StopSkeletonPulse();
        SkeletonVisibility = Visibility.Collapsed;
        ChromeVisibility = Visibility.Collapsed;
        MessageVisibility = Visibility.Visible;

        MessageTitle = Strings.Get(ended ? "Live_Ended" : "Live_Unavailable");
        MessageDetail = ended
            ? Strings.Get("Live_EndedDetail")
            : (string.IsNullOrWhiteSpace(detail) ? Strings.Get("Live_UnavailableDetail") : detail);

        _playingUrl = string.Empty;
        try
        {
            _player.Pause();
            _player.Source = null;
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 直播收源失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private void ApplyRoom(LiveRoom room)
    {
        OwnerName = room.OwnerName;
        TitleText = room.Title.Length > 0 ? room.Title : room.OwnerName;
        ViewerLine = room.UserCount > 0
            ? string.Format(Strings.Get("Live_ViewerCount"), CountText.FormatCn(room.UserCount))
            : string.Empty;
        LoadRoomImages(room);
    }

    /// <summary>
    /// 封面与头像走项目那条取图管线（<see cref="Controls.BlurCover"/>：带媒体头、webp 解不开就换 jpeg、
    /// 结果进缓存），不拿裸 BitmapImage 去顶——直播图床的 webp 地址在这台机器上解不出来，
    /// 页面上就是一枚空心的头像圈。代次号挡住慢回来的旧图：宫格那份先到、进房那份后到，后到的算。
    /// </summary>
    private void LoadRoomImages(LiveRoom room)
    {
        _imageVersion++;
        _ = LoadOneImageAsync(_imageVersion, room);
    }

    private async Task LoadOneImageAsync(int version, LiveRoom room)
    {
        try
        {
            ImageSource? avatar = await Controls.BlurCover.LoadAvatarAsync(room.OwnerAvatar);
            if (version == _imageVersion && avatar is not null)
            {
                Avatar = avatar;
            }

            ImageSource? cover = await Controls.BlurCover.LoadAsync(room.Cover);
            if (version == _imageVersion && cover is not null)
            {
                Cover = cover;
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 直播封面/头像取不到 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private void OnMuteClick(object sender, RoutedEventArgs e)
    {
        _muted = !_muted;
        _player.IsMuted = _muted;
        Raise(nameof(MuteGlyph));
        Raise(nameof(MuteTooltip));
    }

    private async void OnReconnectClick(object sender, RoutedEventArgs e) => await ReconnectAsync();

    private async void OnRetryClick(object sender, RoutedEventArgs e) => await ReconnectAsync();

    private async Task ReconnectAsync()
    {
        if (_busy || _left || _room is null)
        {
            return;
        }

        _busy = true;
        _triedFallback = false;
        _playingUrl = string.Empty;
        try
        {
            try
            {
                _player.Pause();
                _player.Source = null;
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 直播重连收源失败 " + ex.GetType().Name + " · " + ex.Message);
            }

            ShowSkeleton();
            int version = ++_version;
            await ConnectAsync(version);
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>离场：停摆骨架、暂停并松掉播放源（页实例不再缓存，下一次进来重新建）。</summary>
    private void Release()
    {
        if (_released)
        {
            return;
        }

        _released = true;
        _left = true;
        _version++;
        StopSkeletonPulse();

        try
        {
            _player.Pause();
            _player.Source = null;
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 直播离场收源失败 " + ex.GetType().Name + " · " + ex.Message);
        }

        try
        {
            // MediaPlayer 的挂载在元素上是只读的，松手得走 SetMediaPlayer（与 MfStageControl 同一法）
            Player.SetMediaPlayer(null!);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 直播播放器摘挂失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>骨架屏呼吸：0.55 → 1，800ms，自动往返，无限循环（与精选页/直播宫格同一拍）。</summary>
    private void BeginSkeletonPulse()
    {
        if (_skeletonPulse is null)
        {
            var fade = new DoubleAnimation
            {
                From = 0.55,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(800),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
            };
            Storyboard.SetTarget(fade, SkeletonContent);
            Storyboard.SetTargetProperty(fade, "Opacity");
            _skeletonPulse = new Storyboard();
            _skeletonPulse.Children.Add(fade);
        }

        _skeletonActive = true;
        _skeletonPulse.Begin();
    }

    private void StopSkeletonPulse()
    {
        if (!_skeletonActive)
        {
            return;
        }

        _skeletonActive = false;
        _skeletonPulse?.Stop();
        SkeletonContent.Opacity = 1;
    }

    private static string SafeHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.Host : "(无地址)";

    private bool Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        Raise(name);
        return true;
    }

    private void Raise([CallerMemberName] string name = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
