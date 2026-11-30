using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using WinDouYin.Contracts;
using WinDouYin.Controls;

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
    private readonly StagePlayer _player = new();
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
    private bool _busy;

    /// <summary>音量小窗的收条表：指针离开图标或小窗后 400ms 收起（滑过去不弹、走过去不闪）。</summary>
    private readonly DispatcherQueueTimer _volumeHoverTimer;

    /// <summary>点图标静音之前那一档音量：解静音时照它还回去。</summary>
    private int _volumeBeforeMute;

    /// <summary>清屏：只留画面（三块面全收），点画面任意处回来。</summary>
    private bool _cleared;

    /// <summary>点全屏之前窗口是不是已经在沉浸态：退出全屏时照原样还回去，别把人家开着的程序内全屏一并关了。</summary>
    private bool _immersiveBeforeFullscreen;

    private bool _isImmersive;
    private bool _isFullscreen;

    /// <summary>这次全屏是本页点进去的：离场时要负责把它退掉（否则窗口会留在满屏态）。</summary>
    private bool _fullscreenByMe;

    private ImageSource? _cover;
    private string _ownerName = string.Empty;
    private string _titleText = string.Empty;
    private ImageSource? _avatar;
    private string _viewerLine = string.Empty;
    private string _messageTitle = string.Empty;
    private string _messageDetail = string.Empty;
    private Visibility _chrome = Visibility.Collapsed;
    private Visibility _loading = Visibility.Collapsed;
    private bool _isLoading;
    private Visibility _message = Visibility.Collapsed;
    private bool _messageOpen;
    private InfoBarSeverity _messageSeverity = InfoBarSeverity.Informational;

    /// <summary>聊天栏最多留这么多行：一路直播挂几小时也不会把列表和布局撑爆。</summary>
    private const int ChatCap = 80;

    /// <summary>聊天轮询的令牌。离场/换房一律取消——别把一路长轮询留在后台偷跑。</summary>
    private CancellationTokenSource? _chatCts;

    private string _chatRoomId = string.Empty;
    private string _chatCursor = string.Empty;
    private string _chatExt = string.Empty;

    /// <summary>已经上过屏的消息 id（服务端在游标边界上会重复下发同一条）。</summary>
    private readonly HashSet<long> _chatSeen = [];

    /// <summary>_chatSeen 的先进先出队列，跟着列表一起淘汰，别让这枚集合无限长。</summary>
    private readonly Queue<long> _chatSeenOrder = [];

    /// <summary>是否跟着最新一条走：用户往上翻过就先不拽他，翻回底部再续上。</summary>
    private bool _chatFollow = true;

    /// <summary>指针停在聊天列表里：这段时间不自动跟到底（用户正在往回看）。</summary>
    private bool _chatHover;

    /// <summary>悬停卡片的开关表：停满 350ms 才弹，离开 260ms 才收（扫过去与来回移动都不闪）。</summary>
    private readonly DispatcherQueueTimer _cardOpenTimer;
    private readonly DispatcherQueueTimer _cardCloseTimer;

    private Flyout? _userCard;
    private FrameworkElement? _cardAnchor;
    private ViewModels.LiveChatRow? _cardRow;

    /// <summary>卡片这一发资料请求的取消源：收起/换人/离场都把它掐掉。</summary>
    private CancellationTokenSource _cardCts = new();

    /// <summary>卡片代数：收起时 +1，回来晚了的资料对不上号就不往卡上填。</summary>
    private int _cardVersion;

    /// <summary>聊天这一路只记一次错，恢复后重新允许记（别一秒一行刷日志）。</summary>
    private bool _chatWarned;

    /// <summary>这一场有没有聊天可拉（要数字房间号）。没有就整栏收起，连"展开"那颗也不留。</summary>
    private bool _chatAvailable;

    /// <summary>聊天栏现在是摊开的还是收起的（收起只是藏起来，轮询照旧跑，展开时不会漏一段）。</summary>
    private bool _chatOpen = true;

    /// <summary>发言写链还没接通的提示：真点过发送才亮一次。</summary>
    private bool _sendHintShown;
    private bool _sendHintOpen;

    /// <summary>累计点赞（取见过的最大 Total）：顶栏那枚心形数字。</summary>
    private int _likeTotal;

    private string _likeLine = string.Empty;
    private Visibility _likeVisibility = Visibility.Collapsed;

    /// <summary>当前清晰度的键（FULL_HD1/HD1/SD1/SD2）；空串表示这场没有清晰度表。</summary>
    private string _qualityKey = string.Empty;

    private string _currentQualityText = string.Empty;
    private Visibility _qualityVisibility = Visibility.Collapsed;

    /// <summary>上一档真正播开过的清晰度：切档失败（比如那档是 H.265 而系统没装 HEVC）时退回来。</summary>
    private string _lastGoodQualityKey = string.Empty;

    /// <summary>正在切档：失败那一拍才知道该不该退回上一档。</summary>
    private bool _qualitySwitching;

    public LiveRoomPage()
    {
        InitializeComponent();
        _ui = DispatcherQueue;

        // 指针停在列表上就钉住（不自动跟到底）。也走 handledEventsToo：行里那枚 Button 会自己处理
        // 指针事件做悬停效果，走普通 XAML 事件的话，指针一落到行上，列表这头就收不到了。
        ChatScroll.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler(OnChatPointerEntered), handledEventsToo: true);
        ChatScroll.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(OnChatPointerExited), handledEventsToo: true);

        // 播放核现在就建：MediaPlayerElement 不等任何初始化回调（与 MfStageControl 同法）。
        // mpv 是默认核；MF 只作 libmpv 起不来时的回退。
        Player.SetMediaPlayer(_player.Mf);
        _player.Mf.AutoPlay = true;
        _player.Mf.IsLoopingEnabled = false;
        _player.SetMode(!Settings.AppSettingsVM.UseHardwareDecoding);
        bool mpv = _player.Backend == PlaybackBackend.Mpv;
        _player.AttachAngleSink(mpv ? MpvAngleFrame : null);
        MpvAngleFrame.Visibility = mpv ? Visibility.Visible : Visibility.Collapsed;
        Player.Visibility = mpv ? Visibility.Collapsed : Visibility.Visible;

        // 音量跟全局设置同一枚数（与视频页共享）：进页面先把滑块摆到它那儿，
        // 之后滑块与播放器都由 AppSettings 那一发变更驱动，不各写一套。
        ApplyVolume();

        _volumeHoverTimer = _ui.CreateTimer();
        _volumeHoverTimer.Interval = TimeSpan.FromMilliseconds(400);
        _volumeHoverTimer.IsRepeating = false;
        _volumeHoverTimer.Tick += OnVolumeHoverTick;

        // 悬停用户卡片的两只表：停满才弹、离开才收
        _cardOpenTimer = _ui.CreateTimer();
        _cardOpenTimer.Interval = TimeSpan.FromMilliseconds(CardOpenDelayMs);
        _cardOpenTimer.IsRepeating = false;
        _cardOpenTimer.Tick += OnCardOpenTick;

        _cardCloseTimer = _ui.CreateTimer();
        _cardCloseTimer.Interval = TimeSpan.FromMilliseconds(CardCloseDelayMs);
        _cardCloseTimer.IsRepeating = false;
        _cardCloseTimer.Tick += OnCardCloseTick;

        Settings.AppSettingsVM.PropertyChanged += OnAppSettingsChanged;

        // 沉浸（窗口内全屏）是全程序共享的一位（Chrome）：从别的页面开着进来、或用户点外壳那颗关闭/Esc
        // 都要让这颗按钮跟着走，所以订阅它；真全屏的状态没有事件，读取时机见 SyncWindowState。
        _isImmersive = Chrome.Immersive;
        Chrome.ImmersiveChanged += OnImmersiveChanged;

        // MediaPlayer 的事件从媒体线程抛出，一律转回 UI 线程再碰 XAML
        _player.Opened += () => _ui.TryEnqueue(OnMediaOpened);
        _player.Failed += detail => _ui.TryEnqueue(() => OnMediaFailed(detail));
        _player.Ended += () => _ui.TryEnqueue(OnMediaEnded);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ViewModels.SettingsViewModel Settings { get; } = ((App)Application.Current).ViewModel;

    /// <summary>右侧聊天栏的行。页面不缓存，离场即丢，下一次进来重新铺。</summary>
    public ObservableCollection<ViewModels.LiveChatRow> Chat { get; } = [];

    /// <summary>聊天栏本体：这一场能拉聊天、没被收起、也没在清屏时才在。</summary>
    public Visibility ChatVisibility =>
        _chatAvailable && _chatOpen && !_cleared ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>收起之后右缘那颗"叫回来"的按钮：能拉聊天、但被收起了才在（清屏时一律让位）。</summary>
    public Visibility ChatExpandVisibility =>
        _chatAvailable && !_chatOpen && !_cleared ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 画面上的两块"面"（左上信息卡、底部控制条）：起播成功之后才有，清屏时一并收掉。
    /// 与 <see cref="ChromeVisibility"/> 分开：那枚说"这一场有没有界面"，这枚说"现在要不要给用户看"。
    /// </summary>
    public Visibility SurfaceVisibility =>
        _chrome == Visibility.Visible && !_cleared ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>清屏态：整层透明面接住一记点击，把界面叫回来。</summary>
    public Visibility ClearedVisibility => _cleared ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>发言写链未接通的那句提示（真点过发送才亮，一次一页）。</summary>
    public bool SendHintOpen
    {
        get => _sendHintOpen;
        private set => Set(ref _sendHintOpen, value);
    }

    public string SendHintText => Strings.Get("Live_SendPending");

    /// <summary>顶栏那枚累计点赞（"1.2万 赞"）；一条点赞播报都没见过时收起。</summary>
    public string LikeLine
    {
        get => _likeLine;
        private set => Set(ref _likeLine, value);
    }

    public Visibility LikeVisibility
    {
        get => _likeVisibility;
        private set => Set(ref _likeVisibility, value);
    }

    /// <summary>清晰度按钮脸上那一档（"高清"）。这场没有清晰度表时按钮整个收起。</summary>
    public string CurrentQualityText
    {
        get => _currentQualityText;
        private set => Set(ref _currentQualityText, value);
    }

    public Visibility QualityVisibility
    {
        get => _qualityVisibility;
        private set => Set(ref _qualityVisibility, value);
    }

    public string QualityTooltip => Strings.Get("Live_Quality");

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
        private set
        {
            if (Set(ref _chrome, value))
            {
                Raise(nameof(SurfaceVisibility));
            }
        }
    }

    /// <summary>起播空窗期那层转圈：整层显隐与环本身转不转分开（环停了也不该继续盖着画面）。</summary>
    public Visibility LoadingVisibility
    {
        get => _loading;
        private set => Set(ref _loading, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set => Set(ref _isLoading, value);
    }

    public Visibility MessageVisibility
    {
        get => _message;
        private set => Set(ref _message, value);
    }

    /// <summary>InfoBar 自己的开关（层的显隐由 <see cref="MessageVisibility"/> 管）。</summary>
    public bool MessageOpen
    {
        get => _messageOpen;
        private set => Set(ref _messageOpen, value);
    }

    /// <summary>下播是"说明"、看不了是"警告"——InfoBar 的两档语义。</summary>
    public InfoBarSeverity MessageSeverity
    {
        get => _messageSeverity;
        private set => Set(ref _messageSeverity, value);
    }

    /// <summary>
    /// 音量钮的提示：静音时说"取消静音"，有声时说"静音"（按一下在两者之间来回）。
    /// 图标本身由共享设置里的音量经 <c>VolumeGlyphConverter</c> 给，不在这儿算。
    /// </summary>
    public string VolumeTooltip => Strings.Get(Settings.AppSettingsVM.LiveFactor > 0 ? "Live_Mute" : "Live_Unmute");

    /// <summary>窗口内全屏（沉浸）现在是不是开着：那颗 ToggleButton 的勾由它表达。</summary>
    public bool IsImmersive
    {
        get => _isImmersive;
        private set
        {
            if (!Set(ref _isImmersive, value))
            {
                return;
            }

            Raise(nameof(ImmersiveTooltip));
            Raise(nameof(TopCardMargin));
            Raise(nameof(ChatCardMargin));
        }
    }

    public string ImmersiveTooltip => Strings.Get(_isImmersive ? "Live_ExitImmersive" : "Live_Immersive");

    /// <summary>
    /// 沉浸（窗口内全屏）与真全屏的差别之一：沉浸时顶栏只是收成 0 高，**窗口按钮还在最上面那一条上**
    /// （右上三颗系统钮 + 外壳左上那颗退出键，都是非客户区/浮层，内容让不开就点不动）。
    /// 所以沉浸态把两块卡片整体下移一条的高度；真全屏没有那三颗，恢复 12。
    /// </summary>
    private const double ImmersiveTopInset = 48;

    private double TopInset => _isImmersive && !_isFullscreen ? ImmersiveTopInset : 0;

    /// <summary>左上信息卡的边距：沉浸时让开窗口按钮那一条。</summary>
    public Thickness TopCardMargin => new(12, 12 + TopInset, 12, 12);

    /// <summary>聊天卡的边距（右 12、下 84 让出底部控制条）：顶距同样跟着沉浸走，
    /// 否则标题行那颗"收起"正落在窗口关闭钮底下。</summary>
    public Thickness ChatCardMargin => new(0, 12 + TopInset, 12, 84);

    /// <summary>全屏那颗换字形：满屏时是"退出全屏"那枚（与系统播放器同一对图标）。</summary>
    public string FullscreenGlyph => _isFullscreen ? "\uE73F" : "\uE740";

    public string FullscreenTooltip => Strings.Get(_isFullscreen ? "Live_ExitFullscreen" : "Live_Fullscreen");

    /// <summary>
    /// 台前那一间直播间（系统热键用）。直播走自己这枚 <see cref="MediaPlayer"/>，
    /// 不在 <see cref="VideoPage"/> 那套舞台账里，所以另记一份；离场就摘。
    /// </summary>
    public static LiveRoomPage? FrontLivePage =>
        _frontLive is { } weak && weak.TryGetTarget(out LiveRoomPage? page) && page.IsLoaded ? page : null;

    private static WeakReference<LiveRoomPage>? _frontLive;

    /// <summary>系统热键：播/停这一路直播流（与页面里那颗播放键同一条路）。</summary>
    public bool TogglePlayback()
    {
        if (_released || _player.Source is null)
        {
            return false;
        }

        if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
        {
            _player.Pause();
        }
        else
        {
            _player.Play();
        }

        return true;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _frontLive = new WeakReference<LiveRoomPage>(this);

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
        _lastGoodQualityKey = string.Empty;
        _qualitySwitching = false;
        _room = args.Room;
        _fallbackHls = args.Room.HlsUrl;
        ApplyRoom(args.Room);

        if (Player.MediaPlayer is null)
        {
            try
            {
                Player.SetMediaPlayer(_player.Mf);
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 直播播放器挂回失败 " + ex.GetType().Name + " · " + ex.Message);
            }
        }

        ShowLoading();
        int version = ++_version;
        _ = ConnectAsync(version);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        if (_frontLive is { } weak
            && weak.TryGetTarget(out LiveRoomPage? front)
            && ReferenceEquals(front, this))
        {
            _frontLive = null;
        }

        Release();
        base.OnNavigatedFrom(e);
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        // 窗口状态只能在有了 XamlRoot 之后读（构造函数里还没有内容岛）
        SyncWindowState();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {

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
            LiveRoomResult result = await Task.Run(() => Douyin.Feed.LiveRoomEnterAsync(initial.WebRid, CancellationToken.None));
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

            string url = PickQuality(room);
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

            string fallback = _room is { } room ? PickQuality(room) : _fallbackHls;
            if (fallback.Length > 0)
            {
                Play(fallback);
            }
            else
            {
                ShowMessage(ended: false, null);
            }
        }
    }

    private void Play(string url)
    {
        try
        {
            _playingUrl = url;
            bool mpv = _player.Backend == PlaybackBackend.Mpv;
            _player.AttachAngleSink(mpv ? MpvAngleFrame : null);
            MpvAngleFrame.Visibility = mpv ? Visibility.Visible : Visibility.Collapsed;
            Player.Visibility = mpv ? Visibility.Collapsed : Visibility.Visible;
            _player.Open(mpv ? null : MediaSource.CreateFromUri(new Uri(url)), url);
            _player.Play();
            MfLog.Write("app: 直播起播 " + url.Length + " 字符 · " + SafeHost(url));
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 直播起播失败 " + ex.GetType().Name + " · " + ex.Message);
            ShowMessage(ended: false, null);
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

        IsLoading = false;
        LoadingVisibility = Visibility.Collapsed;
        MessageVisibility = Visibility.Collapsed;
        MessageOpen = false;
        ChromeVisibility = Visibility.Visible;

        // 这一档真的播开了：记成"可回退的那一档"，切档失败的兜底有了落脚点
        _lastGoodQualityKey = _qualityKey;
        _qualitySwitching = false;
    }

    private void OnMediaFailed(string e)
    {
        if (_left)
        {
            return;
        }

        MfLog.Write("app: 直播播放失败 " + e + " · " + SafeHost(_playingUrl));

        // 刚切过档就失败：多半是这一档编不出来（H.265 没装 HEVC 扩展），退回上一档，别把页面撂在错误态
        if (_qualitySwitching
            && _lastGoodQualityKey.Length > 0
            && !string.Equals(_lastGoodQualityKey, _qualityKey, StringComparison.Ordinal)
            && _room?.Qualities is { Count: > 0 } qualities
            && qualities.FirstOrDefault(q => string.Equals(q.Key, _lastGoodQualityKey, StringComparison.Ordinal)) is { } previous
            && previous.Url.Length > 0)
        {
            _qualitySwitching = false;
            _qualityKey = previous.Key;
            CurrentQualityText = previous.Label;
            MfLog.Write("app: 直播清晰度退回 " + previous.Key);
            Play(previous.Url);
            return;
        }

        _qualitySwitching = false;

        // 进房换来的那一路失败时，给宫格那条地址一次机会（两条通常是同一个 CDN，但不保证）
        if (!_triedFallback && _fallbackHls.Length > 0
            && !string.Equals(_fallbackHls, _playingUrl, StringComparison.Ordinal))
        {
            _triedFallback = true;
            Play(_fallbackHls);
            return;
        }

        // 技术串只进日志：界面上给一句人话（与项目里其它失败态同一口径）
        ShowMessage(ended: false, null);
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

    private void ShowLoading()
    {
        SetCleared(false);   // 起播空窗期要看得到转圈与说明，清屏态在这里让位
        MessageVisibility = Visibility.Collapsed;
        MessageOpen = false;
        ChromeVisibility = Visibility.Collapsed;
        IsLoading = true;
        LoadingVisibility = Visibility.Visible;
    }

    private void ShowMessage(bool ended, string? detail)
    {
        SetCleared(false);   // 结束/看不了要摆出 InfoBar 与那颗重试，清屏态在这里让位
        IsLoading = false;
        LoadingVisibility = Visibility.Collapsed;
        ChromeVisibility = Visibility.Collapsed;
        MessageVisibility = Visibility.Visible;
        MessageOpen = true;
        MessageSeverity = ended ? InfoBarSeverity.Informational : InfoBarSeverity.Warning;

        // 收源即停聊天：一场结束/看不了之后没必要再轮下去
        StopChat();

        MessageTitle = Strings.Get(ended ? "Live_Ended" : "Live_Unavailable");
        MessageDetail = ended
            ? Strings.Get("Live_EndedDetail")
            : (string.IsNullOrWhiteSpace(detail) ? Strings.Get("Live_UnavailableDetail") : detail);

        _playingUrl = string.Empty;
        try
        {
            _player.Pause();
            _player.Close();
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
        EnsureChat(room);

        // 清晰度表优先来自 live_core_sdk_data.pull_data.stream_data（进房回包给）；没有就收起那颗按钮。
        // MF 回退档跳掉 HEVC 档，避免菜单里选了一个系统解不了的地址。
        QualityVisibility = room.Qualities is { Count: > 0 } qualities && qualities.Any(CanPlayQuality)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>
    /// 起播该用哪一路：有清晰度表就按服务端给的档位顺序取第一档可播的（默认原画），
    /// 重连时保留用户已经挑过的那一档；没有表才退回 <see cref="LiveRoom.HlsUrl"/>，
    /// 再没有才用宫格带进来的那条。选中的档记在 <see cref="_qualityKey"/>，菜单的圆点照它摆。
    /// </summary>
    private string PickQuality(LiveRoom room)
    {
        if (room.Qualities is { Count: > 0 } qualities)
        {
            LiveQuality? pick = qualities.FirstOrDefault(q =>
                    string.Equals(q.Key, _qualityKey, StringComparison.Ordinal) && CanPlayQuality(q))
                ?? qualities.FirstOrDefault(CanPlayQuality);
            if (pick is not null)
            {
                _qualityKey = pick.Key;
                CurrentQualityText = pick.Label;
                return pick.Url.Length > 0 ? pick.Url : room.HlsUrl;
            }

            // 全是 HEVC 而当前后端解不了：退回取数层挑的 H.264 兜底地址，别假装选中了某一档。
            _qualityKey = string.Empty;
            CurrentQualityText = string.Empty;
            return room.HlsUrl.Length > 0 ? room.HlsUrl : _fallbackHls;
        }

        _qualityKey = string.Empty;
        CurrentQualityText = string.Empty;
        return room.HlsUrl.Length > 0 ? room.HlsUrl : _fallbackHls;
    }

    /// <summary>当前播放核能不能解这一档：mpv 全收；MF 回退档只收 H.264 / 未知编码。</summary>
    private bool CanPlayQuality(LiveQuality quality)
    {
        if (_player.Backend == PlaybackBackend.Mpv)
        {
            return true;
        }

        string codec = quality.Codec;
        return codec.Length == 0
            || (!codec.Contains("265", StringComparison.OrdinalIgnoreCase)
                && !codec.Contains("hevc", StringComparison.OrdinalIgnoreCase)
                && !codec.Contains("bytevc1", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 清晰度菜单：每次展开现搭一份（XAML 里那颗 DropDownButton 的 Flyout），
    /// 选项就是这场回包里那几档（原画/蓝光/超清/高清/标清/流畅）；单选、圆点照当前档摆
    /// （RadioMenuFlyoutItem 的点从绑定驱动时不渲染，与视频页倍速菜单同一路的坑）。
    /// 选中就换源重播——直播没有进度可言，换源即换档。
    /// </summary>
    private void OnQualityFlyoutOpening(object? sender, object e)
    {
        if (sender is not MenuFlyout flyout || _room?.Qualities is not { Count: > 0 } qualities)
        {
            return;
        }

        flyout.Items.Clear();
        foreach (LiveQuality quality in qualities.Where(CanPlayQuality))
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = quality.Label,
                Tag = quality,
                GroupName = "LiveQuality",
                IsChecked = string.Equals(quality.Key, _qualityKey, StringComparison.Ordinal),
            };
            item.Click += OnQualityPicked;
            flyout.Items.Add(item);
        }
    }

    private void OnQualityPicked(object sender, RoutedEventArgs e)
    {
        if (_left || sender is not RadioMenuFlyoutItem { Tag: LiveQuality quality } || !CanPlayQuality(quality))
        {
            return;
        }

        if (string.Equals(quality.Key, _qualityKey, StringComparison.Ordinal) || quality.Url.Length == 0)
        {
            return;
        }

        _qualityKey = quality.Key;
        CurrentQualityText = quality.Label;
        _qualitySwitching = true;
        MfLog.Write("app: 直播切清晰度 " + quality.Key);
        Play(quality.Url);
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
                _player.Close();
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 直播重连收源失败 " + ex.GetType().Name + " · " + ex.Message);
            }

            ShowLoading();
            int version = ++_version;
            await ConnectAsync(version);
        }
        finally
        {
            _busy = false;
        }
    }

    // ── 右侧聊天栏 ────────────────────────────────────────────────
    // 走一条长轮询（webcast/im/fetch/，protobuf）：每一发把上一发的 cursor / internal_ext 原样带回，
    // 服务端只给"从那个游标到现在"的那一段。间隔用服务端建议值（实测 1000~2000ms）夹到 1.5~5 秒；
    // 出错按次数退让到 15 秒，同一段错误只记一行日志。离场、换房、断流都会取消这一路。
    // 人数播报（WebcastRoomStatsMessage）不进列表，直接拿去更新顶部那枚「x 人在看」。

    /// <summary>进房拿到数字房间号才开始拉；没有房间号（宫格那条地址）时整栏收起。</summary>
    private void EnsureChat(LiveRoom room)
    {
        if (room.RoomId.Length == 0)
        {
            SetChatAvailable(false);
            return;
        }

        if (string.Equals(_chatRoomId, room.RoomId, StringComparison.Ordinal))
        {
            return;
        }

        StartChat(room.RoomId);
    }

    private void StartChat(string roomId)
    {
        StopChat();

        _chatRoomId = roomId;
        _chatCursor = string.Empty;
        _chatExt = string.Empty;
        _chatWarned = false;
        _chatFollow = true;
        _likeTotal = 0;
        LikeLine = string.Empty;
        LikeVisibility = Visibility.Collapsed;
        HideUserCard();
        Chat.Clear();
        _chatSeen.Clear();
        _chatSeenOrder.Clear();
        SetChatAvailable(true);

        var cts = new CancellationTokenSource();
        _chatCts = cts;
        _ = ChatLoopAsync(cts.Token);
    }

    private void StopChat()
    {
        _chatRoomId = string.Empty;
        if (_chatCts is null)
        {
            return;
        }

        CancellationTokenSource cts = _chatCts;
        _chatCts = null;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已经取消过，无事
        }

        cts.Dispose();
    }

    private async Task ChatLoopAsync(CancellationToken ct)
    {
        int failures = 0;
        while (!ct.IsCancellationRequested && !_left)
        {
            string roomId = _chatRoomId;
            if (roomId.Length == 0)
            {
                return;
            }

            LiveChatFrame frame;
            try
            {
                frame = await Task.Run(() => Douyin.Feed.LiveChatAsync(roomId, _chatCursor, _chatExt, ct));
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                frame = new LiveChatFrame([], _chatCursor, _chatExt, 0, 0, string.Empty, ex.Message);
            }

            if (ct.IsCancellationRequested || _left)
            {
                return;
            }

            if (frame.Cursor.Length > 0)
            {
                _chatCursor = frame.Cursor;
            }

            if (frame.InternalExt.Length > 0)
            {
                _chatExt = frame.InternalExt;
            }

            if (frame.ViewerCount > 0)
            {
                ViewerLine = string.Format(Strings.Get("Live_ViewerCount"), CountText.FormatCn(frame.ViewerCount));
            }
            else if (frame.ViewerText.Length > 0)
            {
                ViewerLine = frame.ViewerText;
            }

            if (frame.Note.Length > 0)
            {
                failures++;
                if (!_chatWarned)
                {
                    _chatWarned = true;
                    MfLog.Write("app: 直播聊天断了一拍 · " + frame.Note);
                }
            }
            else
            {
                failures = 0;
                _chatWarned = false;
                AppendChat(frame.Items);
            }

            int wait = frame.FetchIntervalMs > 0
                ? Math.Clamp(frame.FetchIntervalMs, 1500, 5000)
                : 2000;
            if (failures > 0)
            {
                wait = Math.Min(15000, wait * failures);
            }

            try
            {
                await Task.Delay(wait, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>把这一发摊平过的条目接到列表尾巴上；id 去重、总数封顶，跟着最新一条滚到底。</summary>
    private void AppendChat(IReadOnlyList<LiveChatItem> items)
    {
        bool added = false;
        foreach (LiveChatItem item in items)
        {
            if (item.Kind == LiveChatKind.Stats)
            {
                continue;   // 人数已经拿去更新顶部，不再占一行
            }

            // 点赞播报顺带把累计数抬到顶栏那枚心上（取见过的最大值，服务端偶尔乱序）
            if (item.Kind == LiveChatKind.Like && item.Total > _likeTotal)
            {
                _likeTotal = item.Total;
                LikeLine = string.Format(Strings.Get("Live_Likes"), CountText.FormatCn(_likeTotal));
                LikeVisibility = Visibility.Visible;
            }

            if (item.MsgId != 0)
            {
                if (!_chatSeen.Add(item.MsgId))
                {
                    continue;
                }

                _chatSeenOrder.Enqueue(item.MsgId);
            }

            Chat.Add(new ViewModels.LiveChatRow(item));
            added = true;
        }

        if (!added)
        {
            return;
        }

        // 封顶：常态 80 行；指针停在列表里时放宽到 240——不然滚到上面看的时候，
        // 每到 80 就从顶上摘一行，看着像列表自己在往上爬。指针走开那一拍再收回来。
        int cap = _chatHover ? ChatCap * 3 : ChatCap;
        while (Chat.Count > cap)
        {
            Chat.RemoveAt(0);
        }

        while (_chatSeenOrder.Count > cap)
        {
            _chatSeen.Remove(_chatSeenOrder.Dequeue());
        }

        // 卡片开着的时候也不滚：那一行正被用户盯着，滚走了卡片就悬在空处
        if (_chatFollow && !_chatHover && _userCard is not { IsOpen: true })
        {
            _ui.TryEnqueue(ScrollChatToEnd);
        }
    }

    private void ScrollChatToEnd()
    {
        if (_left || !_chatFollow)
        {
            return;
        }

        ChatScroll.ChangeView(null, ChatScroll.ScrollableHeight, null, disableAnimation: true);
    }

    /// <summary>
    /// 用户往上翻过就别再拽他：只有停在底部（留 24px 容差）时才继续跟随。
    /// 自己那发 ChangeView 也会走到这里，落底后判据仍为真，跟随不会因此断掉。
    /// </summary>
    private void OnChatScrollViewChanged(object sender, ScrollViewerViewChangedEventArgs e) =>
        _chatFollow = ChatScroll.VerticalOffset + ChatScroll.ViewportHeight
            >= ChatScroll.ScrollableHeight - 24;

    // ── 聊天里的用户名：主题色、可点、悬停出用户卡片 ──────────────
    // 名字不写在正文那段文字里：每行 Loaded 时现建一枚 HyperlinkButton（系统样式，前景就是主题强调色），
    // 再用 EmojiText.Prefix 挂到行首当行内元素——正文从它右边接着排、照旧折行，但只有它能点。
    // 悬停：停满 _cardOpenDelay 才弹卡片（扫过去的鼠标不弹），移进卡片不关，离开两条都算数。

    private const int CardOpenDelayMs = 350;
    private const int CardCloseDelayMs = 260;

    private void OnChatRowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not RichTextBlock block
            || (block.Tag as ViewModels.LiveChatRow ?? block.DataContext as ViewModels.LiveChatRow) is not { } row
            || !row.CanOpenUser)
        {
            return;   // 公告、或缺 sec_uid 的行：只当普通文字
        }

        var name = new HyperlinkButton
        {
            Content = row.UserName,
            Tag = row,
            FontSize = block.FontSize,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        };
        AutomationProperties.SetName(name, row.OpenTip);

        name.Click += OnChatNameClick;
        name.PointerEntered += OnChatNamePointerEntered;
        name.PointerExited += OnChatNamePointerExited;

        Controls.EmojiText.SetPrefix(block, name);
    }

    private void OnChatNameClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ViewModels.LiveChatRow row })
        {
            HideUserCard();
            OpenUserProfile(row);
        }
    }

    /// <summary>
    /// 开主页。官方 user/profile/other 只认 sec_user_id，数字 uid 进不去——
    /// 直播页开在主 ContentFrame 上（见 LivePage.OnRoomOpenRequested），所以顶栏返回键认得这一跳。
    /// </summary>
    private void OpenUserProfile(ViewModels.LiveChatRow row)
    {
        if (_left || !row.CanOpenUser)
        {
            return;
        }

        if (Frame is null)
        {
            MfLog.Write("app: 直播聊天进主页失败 · 没有宿主 Frame");
            return;
        }

        MfLog.Write("app: 直播聊天进主页 · " + row.UserName + " · " + row.SecUid.Length + " 字符 sec_uid");
        UserProfilePage.Open(Frame, row.SecUid, row.UserName);
    }

    private void OnChatNamePointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor || anchor.Tag is not ViewModels.LiveChatRow row)
        {
            return;
        }

        _cardCloseTimer.Stop();

        if (ReferenceEquals(_cardAnchor, anchor) && _userCard is { IsOpen: true })
        {
            return;   // 卡片已经开在这一枚上（在名字与卡片之间来回）
        }

        _cardAnchor = anchor;
        _cardRow = row;
        _cardOpenTimer.Stop();
        _cardOpenTimer.Start();
    }

    private void OnChatNamePointerExited(object sender, PointerRoutedEventArgs e) => _cardCloseTimer.Start();

    /// <summary>
    /// 用户卡片：默认的 Flyout 就是一张卡片（圆角、主题底色、投影都由系统给），内容见 <see cref="Controls.UserHoverCard"/>。
    /// 一上来只有聊天报文里带得到的（头像、昵称）；抖音号 / IP 属地 / 认证 / 粉丝·获赞·作品 / 简介要读一发
    /// user/profile/other，读到再填——悬停是"看一眼"，不该为了它把整包资料读完还不给反馈，中间态是一枚小转圈。
    /// 用 Transient 不抢焦点（从悬停发起的浮层走默认那档会被焦点逻辑当场收掉，音量条那次踩过）。
    /// </summary>
    private void ShowUserCard()
    {
        if (_left || _cardAnchor is null || _cardRow is not { } row)
        {
            return;
        }

        // 换到别的名字上：上一发还在路上的资料作废（同一时间只留一发）
        _cardVersion++;
        _cardCts.Cancel();
        _cardCts = new CancellationTokenSource();

        var card = new Controls.UserHoverCard(row.UserName, row.AvatarUrl, row.OpenTip);
        card.PointerInside += inside =>
        {
            if (inside)
            {
                _cardCloseTimer.Stop();
            }
            else
            {
                _cardCloseTimer.Start();
            }
        };
        card.OpenProfileRequested += () =>
        {
            HideUserCard();
            OpenUserProfile(row);
        };

        _userCard ??= new Flyout { Placement = FlyoutPlacementMode.Top, ShowMode = FlyoutShowMode.Transient };

        // 已经开在别的名字上：先收再开，才会重新按新的锚点定位
        if (_userCard.IsOpen)
        {
            _userCard.Hide();
        }

        _userCard.Content = card.Root;
        _userCard.ShowAt(_cardAnchor);

        _ = LoadCardProfileAsync(card, row);
    }

    /// <summary>
    /// 卡片的资料面：命中缓存就立刻填（来回扫同一批人不会反复打接口）；没命中就一边转圈一边读一发。
    /// 卡片已经收了 / 换到别人了（<see cref="_cardVersion"/> 变了）/ 页面走了，回来的结果一律丢掉。
    /// </summary>
    private async Task LoadCardProfileAsync(Controls.UserHoverCard card, ViewModels.LiveChatRow row)
    {
        if (row.SecUid.Length == 0)
        {
            card.ShowUnavailable();
            return;
        }

        if (Controls.UserHoverCardCache.Get(row.SecUid) is { } cached)
        {
            card.ApplyProfile(cached);
            return;
        }

        card.ShowLoading();

        int version = _cardVersion;
        CancellationTokenSource cts = _cardCts;
        CancellationToken token = cts.Token;

        try
        {
            UserProfile profile = await Task.Run(
                () => Douyin.Feed.UserProfileOtherAsync(row.SecUid, token), token);

            Controls.UserHoverCardCache.Remember(row.SecUid, profile);

            if (version == _cardVersion && !_left)
            {
                card.ApplyProfile(profile);
            }
        }
        catch (OperationCanceledException)
        {
            // 卡片收了 / 换人了 / 离场了：正常路径，不必留痕
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 聊天卡片资料没读到 " + ex.GetType().Name + " · " + ex.Message);
            if (version == _cardVersion && !_left)
            {
                card.ShowUnavailable();
            }
        }
    }

    private void HideUserCard()
    {
        _cardOpenTimer.Stop();
        _cardCloseTimer.Stop();
        _cardRow = null;

        // 卡片一收，还在路上的资料请求与它的结果一起作废（换人、收起、离场都走这一条）
        _cardVersion++;
        _cardCts.Cancel();
        _cardCts = new CancellationTokenSource();

        if (_userCard is { IsOpen: true })
        {
            _userCard.Hide();
        }
    }

    // ── 指针停在列表上时"钉住" ────────────────────────────────────
    // 鼠标在聊天列表里＝用户正在往回看，这时候别继续把他拽到底；指针离开且他本来就在底部，再一口气追上。

    private void OnChatPointerEntered(object sender, PointerRoutedEventArgs e) => _chatHover = true;

    private void OnChatPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _chatHover = false;

        // 指针走开：把放宽期间攒下的行收回常态的 80（此刻若仍跟随，下面那一跳会直接落到底，收行看不见）
        while (Chat.Count > ChatCap)
        {
            Chat.RemoveAt(0);
        }

        while (_chatSeenOrder.Count > ChatCap)
        {
            _chatSeen.Remove(_chatSeenOrder.Dequeue());
        }

        if (_chatFollow && _userCard is not { IsOpen: true })
        {
            _ui.TryEnqueue(ScrollChatToEnd);
        }
    }

    // ── 聊天栏的收起 / 展开 ────────────────────────────────────────
    // 收起只是把这一栏藏起来：长轮询照跑、消息照进 Chat 集合，展开时立刻是满的（不会漏掉一段）。

    private void SetChatAvailable(bool available)
    {
        if (_chatAvailable == available)
        {
            return;
        }

        _chatAvailable = available;
        Raise(nameof(ChatVisibility));
        Raise(nameof(ChatExpandVisibility));
    }

    private void OnCollapseChatClick(object sender, RoutedEventArgs e) => SetChatOpen(false);

    private void OnExpandChatClick(object sender, RoutedEventArgs e) => SetChatOpen(true);

    private void SetChatOpen(bool open)
    {
        if (_chatOpen == open)
        {
            return;
        }

        _chatOpen = open;
        Raise(nameof(ChatVisibility));
        Raise(nameof(ChatExpandVisibility));

        if (!open)
        {
            return;
        }

        // 展开直接落到底：收起这段时间里最新那几条已经滚出去了
        _chatFollow = true;
        _ui.TryEnqueue(ScrollChatToEnd);
    }

    // ── 音量（悬停亮条） ──────────────────────────────────────────
    // 与视频页同一套：这一路自己的数存在 AppSettings.LiveVolume（0~100 整数），播放器吃 0~1 浮点；
    // 播放器真正出声还要再乘总闸门（总开关×总音量×直播副开关，见 AppSettingsViewModel.LiveOutFactor）。
    // 悬停展开必须用 Transient（默认那档会把焦点抓进浮出层，而这一发是从悬停发起的，当场就会被收掉）；
    // 收条交给 _volumeHoverTimer，指针在图标与小窗之间移动不闪。

    private void OnAppSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ViewModels.AppSettingsViewModel.LiveVolume)
            or nameof(ViewModels.AppSettingsViewModel.LiveSoundOn)
            or nameof(ViewModels.AppSettingsViewModel.SoundOn)
            or nameof(ViewModels.AppSettingsViewModel.MasterVolume))
        {
            ApplyVolume();
        }
    }

    /// <summary>把设置里的音量落到播放器与滑块上（滑块只在值真的不同才写，免得反冲设置）。
    /// 滑块表现的是直播这一路自己的音量；播放器真正吃的还要乘总闸门 LiveOutFactor。</summary>
    private void ApplyVolume()
    {
        int percent = Math.Clamp(Settings.AppSettingsVM.LiveVolume, 0, 100);
        _player.Volume = percent / 100.0 * Settings.AppSettingsVM.LiveOutFactor;

        if (VolumeSlider is not null && Math.Abs(VolumeSlider.Value - percent) > 0.5)
        {
            VolumeSlider.Value = percent;
        }

        Raise(nameof(VolumeTooltip));
    }

    /// <summary>
    /// 滑块变了：只在音量小窗开着时才当成"用户在动它"。
    /// 载入初值、布局期内部纠偏、Flyout 挂载拆卸都会动滑块的值，一律写会把设置冲掉（视频页 10-13 实测过）。
    /// </summary>
    private void OnVolumeSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!VolumeFlyout.IsOpen)
        {
            return;
        }

        CommitVolume((int)Math.Round(e.NewValue));
    }

    /// <summary>点图标＝在"静音 / 上一次的音量"之间来回；解静音时记住的那个数是 0 就给回 100。</summary>
    private void OnVolumeClick(object sender, RoutedEventArgs e)
    {
        int now = Math.Clamp(Settings.AppSettingsVM.LiveVolume, 0, 100);
        if (now > 0)
        {
            _volumeBeforeMute = now;
            CommitVolume(0);
            return;
        }

        CommitVolume(_volumeBeforeMute > 0 ? _volumeBeforeMute : 100);
    }

    /// <summary>音量只有一个源头：共享设置的 LiveVolume 那一枚。播放器与滑块都由它的变更那一发驱动（见 ApplyVolume）。</summary>
    private void CommitVolume(int percent) => Settings.AppSettingsVM.LiveVolume = Math.Clamp(percent, 0, 100);

    /// <summary>滚一格音量走多少（100 的整数档里取 5：二十格到底，滑起来不肉也不飘）。</summary>
    private const int VolumeWheelStep = 5;

    /// <summary>
    /// 滚轮调音量：停在图标上、或停在那条滑块小窗里都能滚（格数 = <see cref="VolumeWheelStep"/>，向上＝大声）。
    /// 挂在两处是因为小窗是独立的弹出树，事件不会冒到按钮上；`Handled` 置真，别让这只滚轮再滚到别处去。
    /// 0 档往上滚就是直接出声——这算静音后的"顺手还回来"，与点图标那颗的语义不冲突。
    /// </summary>
    private void OnVolumeWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_left)
        {
            return;
        }

        int delta = e.GetCurrentPoint(null).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        e.Handled = true;
        int step = delta > 0 ? VolumeWheelStep : -VolumeWheelStep;
        CommitVolume(Settings.AppSettingsVM.LiveVolume + step);
    }

    private void OnCardOpenTick(DispatcherQueueTimer sender, object args) => ShowUserCard();

    private void OnCardCloseTick(DispatcherQueueTimer sender, object args) => HideUserCard();

    /// <summary>悬停表到点：指针既不在图标上也不在小窗上，把条收起来。</summary>
    private void OnVolumeHoverTick(DispatcherQueueTimer sender, object args) => VolumeFlyout.Hide();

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

    // ── 全屏 / 窗口内全屏 / 清屏 ──────────────────────────────────
    // 与舞台那两颗同一套语义（状态位在 Chrome 里，窗口外壳负责收顶栏、藏侧边栏）：
    // · 窗口内全屏＝只把栏收掉，窗口本身不动；
    // · 全屏＝窗口满屏 + 收掉栏，退出时把沉浸还原成进来前的样子；
    // · 清屏＝只留画面（三块面全收），点画面任意处回来。

    private void OnImmersiveClick(object sender, RoutedEventArgs e) => Chrome.SetImmersive(!Chrome.Immersive);

    /// <summary>
    /// 全屏 = 窗口满屏 + 把侧边栏与顶栏一起收掉（复用沉浸那一套）。
    /// presenter 的存取在 <see cref="Chrome"/> 里——Esc 与左上角那颗关闭按钮是另一条出口，也走它。
    /// </summary>
    private void OnFullscreenClick(object sender, RoutedEventArgs e)
    {
        if (HostWindow() is not { } window)
        {
            return;
        }

        if (window.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            _fullscreenByMe = false;
            Chrome.LeaveFullscreen(window);
            Chrome.SetImmersive(_immersiveBeforeFullscreen);
            SyncWindowState();
            return;
        }

        _immersiveBeforeFullscreen = Chrome.Immersive;
        _fullscreenByMe = true;
        Chrome.EnterFullscreen(window);
        Chrome.SetImmersive(true);
        SyncWindowState();
    }

    /// <summary>沉浸态变了（可能是本页那颗按钮，也可能是外壳的关闭/Esc）：按钮的勾与提示对到真状态。</summary>
    private void OnImmersiveChanged(bool on)
    {
        IsImmersive = on;

        // 外壳那头在这个事件里还要退真全屏，等这一拍过去再读 presenter（别读到"还没退完"的中间态）
        _ui.TryEnqueue(SyncWindowState);
    }

    /// <summary>把窗口状态读回来落到界面上：全屏那颗的字形、沉浸那颗的勾。</summary>
    private void SyncWindowState()
    {
        if (_left)
        {
            return;
        }

        IsImmersive = Chrome.Immersive;

        if (HostWindow() is { } window)
        {
            SetFullscreen(window.Presenter.Kind == AppWindowPresenterKind.FullScreen);
        }
    }

    private void SetFullscreen(bool on)
    {
        if (_isFullscreen == on)
        {
            return;
        }

        _isFullscreen = on;
        Raise(nameof(FullscreenGlyph));
        Raise(nameof(FullscreenTooltip));

        // 真全屏没有那三颗窗口按钮：卡片的顶距跟着从"让一条"回到 12（或反之）
        Raise(nameof(TopCardMargin));
        Raise(nameof(ChatCardMargin));
    }

    /// <summary>
    /// 本页所在窗口的 AppWindow。**别用 WindowNative.GetWindowHandle(this)**：Page 不实现 IWindowNative，
    /// CsWinRT 建 CCW 时直接抛 InvalidCastException（舞台那两颗按钮踩过这一脚）。从内容岛要 id 才是正路。
    /// </summary>
    private AppWindow? HostWindow() =>
        XamlRoot is null ? null : AppWindow.GetFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId);

    private void OnClearScreenClick(object sender, RoutedEventArgs e) => SetCleared(true);

    /// <summary>清屏态下那层透明面被点了一下：界面回来（与抖音网页端同一手感，点哪儿都算）。</summary>
    private void OnClearedTapped(object sender, TappedRoutedEventArgs e) => SetCleared(false);

    private void SetCleared(bool cleared)
    {
        if (_cleared == cleared)
        {
            return;
        }

        _cleared = cleared;
        Raise(nameof(SurfaceVisibility));
        Raise(nameof(ClearedVisibility));
        Raise(nameof(ChatVisibility));
        Raise(nameof(ChatExpandVisibility));

        if (!cleared)
        {
            // 界面回来时聊天栏也回来：直接落到底，清屏这段时间最新那几条已经滚出去了
            _chatFollow = true;
            _ui.TryEnqueue(ScrollChatToEnd);
        }
    }

    // ── 输入区（与评论区那套同形） ────────────────────────────────
    // 目前只做到"能写、能插表情"：直播间发言的写接口（webcast/im/send 那一发）还没抓包取证，
    // 所以发送这一下如实给一句"还没接通"，既不假装发出去，也不动用户已经写好的正文。

    /// <summary>表情图在输入框里的边长（px）与抬升量：与评论/弹幕两个框同值。</summary>
    private const int EmojiSize = 18;
    private const int EmojiAscent = 14;

    /// <summary>表情标签字符的起点：插图之后紧跟一枚 1px 透明字符，取正文时靠它把码换回来。</summary>
    private const char EmojiTagBase = '\uE000';

    private void OnChatInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter)
        {
            return;
        }

        e.Handled = true;   // AcceptsReturn=False：这一下 Enter 本来就是"发送"
        TrySendChat();
    }

    private void OnChatSendClick(object sender, RoutedEventArgs e) => TrySendChat();

    private void OnChatEmojiPicked(object? sender, EmojiItem emoji) => _ = InsertChatEmojiAsync(emoji);

    /// <summary>贴纸：直播发言这一路还发不了图，按发送同一口径给提示——不静默吞掉用户的选择。</summary>
    private void OnChatStickerPicked(object? sender, ViewModels.StickerItem item) => ShowSendHint();

    private void TrySendChat()
    {
        string text = ChatComposerText().Trim();
        if (text.Length == 0)
        {
            return;
        }

        MfLog.Write("app: 直播间发言未接通（写接口待抓包）· " + text.Length + " 字");
        ShowSendHint();
        ChatInput.Focus(FocusState.Programmatic);
    }

    private void ShowSendHint()
    {
        if (_sendHintShown)
        {
            return;
        }

        _sendHintShown = true;
        SendHintOpen = true;
    }

    /// <summary>
    /// 往输入框里插一枚官方表情（真图片，不是码）：图用 RichEditBox 的 InsertImage 插到光标处，
    /// 紧跟一枚 1px 全透明的标签字符带走"这是第几个表情"。图得先转 PNG——抖音图床只给 webp，
    /// 而 InsertImage 只认 PNG/JPEG（见 <see cref="Controls.EmojiImage"/>）。
    /// </summary>
#if HAS_UNO
    /// <summary>
    /// Skia 档这条链走不通：<c>EmojiImage</c> 那一档不编（WIC 是抛桩），RichEditBox 又只有形状没有肉
    /// （<c>Document</c> 取值即抛）。所以这里**什么都不做**——不假装插上了，也不去碰 Document。
    /// </summary>
    private static Task InsertChatEmojiAsync(EmojiItem emoji) => Task.CompletedTask;
#else
    private async Task InsertChatEmojiAsync(EmojiItem emoji)
    {
        int index = Controls.EmojiCatalog.IndexOf(emoji);
        if (index < 0 || index > char.MaxValue - EmojiTagBase)
        {
            return;
        }

        byte[]? png = await Controls.EmojiImage.LoadPngAsync(emoji.ImageUrl);
        if (_left)
        {
            return;
        }

        if (png is null)
        {
            MfLog.Write("app: 直播表情取图失败 " + emoji.Code);
            return;
        }

        try
        {
            ITextSelection selection = ChatInput.Document.Selection;

            // 光标处原本的字号/颜色，插完标签要照原样还回去。
            // 不能拿"文档默认字符格式"当原本：RichEditBox 那份不跟着 XAML 的 FontSize 走（回 0），
            // 照它还回去＝后面打的字全塌成 1 个点高。
            float typingSize = selection.CharacterFormat.Size;
            var typingColor = selection.CharacterFormat.ForegroundColor;
            int caretBefore = selection.StartPosition;   // 图落在这一位，占一枚 U+FFFC
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(png.AsBuffer());
            stream.Seek(0);
            selection.InsertImage(EmojiSize, EmojiSize, EmojiAscent, VerticalCharacterAlignment.Baseline, emoji.Code, stream);

            // 实测 InsertImage 之后插入点留在图片**之前**：不先挪到图右边，标签会跑到图左边
            int imageEnd = caretBefore + 1;
            selection.SetRange(imageEnd, imageEnd);
            selection.SetText(TextSetOptions.None, ((char)(EmojiTagBase + index)).ToString());

            // SetText 之后直接上格式只改"待输入格式"，先把标签那一枚圈出来再上
            selection.SetRange(imageEnd, imageEnd + 1);
            selection.CharacterFormat.Size = 1;
            selection.CharacterFormat.ForegroundColor = Microsoft.UI.Colors.Transparent;
            selection.SetRange(imageEnd + 1, imageEnd + 1);   // 光标停在标签右边

            if (typingSize <= 0f)
            {
                typingSize = (float)ChatInput.FontSize * 72f / 96f;   // Size 的单位是点，XAML FontSize 是 px
            }

            if (typingColor.A == 0 && ChatInput.Foreground is SolidColorBrush brush)
            {
                // 空框里光标处读回来的前景是全透明（跟 Size 回 0 一族）
                typingColor = brush.Color;
            }

            selection.CharacterFormat.Size = typingSize;
            selection.CharacterFormat.ForegroundColor = typingColor;

            ChatInput.Focus(FocusState.Programmatic);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 直播插表情失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }
#endif

    /// <summary>取输入框正文：标签字符换回表情码，图片占位符与段落符丢掉（与评论/弹幕取文同一手）。</summary>
#if HAS_UNO
    // Skia 档 RichEditBox.Document 取值即抛（InsertChatEmojiAsync 那边的注释记过这条账），
    // 这里不再碰 Document：返回空串，TrySendChat 的空文检查自己把发送拦下——不假装能发，
    // 也不假装取到了正文。等这档把输入框换成 TextBox 替身（MessagesPanel 的 ChatInputBox 那一手）再接真链。
    private string ChatComposerText() => string.Empty;
#else
    private string ChatComposerText()
    {
        ChatInput.Document.GetText(TextGetOptions.None, out string raw);
        var text = new StringBuilder();
        foreach (char c in raw)
        {
            string code = Controls.EmojiCatalog.CodeAt(c - EmojiTagBase);
            if (code.Length > 0)
            {
                text.Append(code);
                continue;
            }

            if (c is '\r' or '\n' or '\uFFFC')
            {
                continue;   // 段落符 / 图片占位符：码由标签带上
            }

            text.Append(c);
        }

        return text.ToString();
    }
#endif

    /// <summary>
    /// 一次退格删掉一枚表情（弹幕框、评论框、这里三处共用这一手）：图（U+FFFC）与紧跟它右边那枚
    /// 1px 透明标签是两枚字符，控件自己只会先吃掉看不见的那枚——第一下画面一动不动，看着像没反应。
    /// 这里只把两枚一起圈进选区、不拦事件，删除交给控件（自己 SetText("") 盖不住对象字符）。
    /// </summary>
#if HAS_UNO
    // Skia 档 Document 取值即抛，"图＋标签"这一对在 Uno 档根本插不进去（InsertChatEmojiAsync
    // 是空实现），退格也就永远碰不上这对字符——整个钩子空转即可，普通退格交控件自己吃。
    private void OnChatInputPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
    }
#else
    private void OnChatInputPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Back)
        {
            return;
        }

        var selection = ChatInput.Document.Selection;
        int caret = selection.StartPosition;
        if (caret != selection.EndPosition || caret < 2)
        {
            return;   // 已经在选字／光标前凑不齐"图＋标签"这一对，别插手
        }

        var before = ChatInput.Document.GetRange(caret - 1, caret);
        before.GetText(TextGetOptions.None, out string head);
        if (Controls.EmojiCatalog.CodeAt(head.Length > 0 ? head[0] - EmojiTagBase : -1).Length == 0)
        {
            return;   // 左边不是表情标签：普通退格
        }

        selection.SetRange(caret - 2, caret);
    }
#endif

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
        StopChat();

        // 音量小窗与设置那条订阅跟着页面一起收：页面不缓存，留着就是一根漏管的引用
        _volumeHoverTimer.Stop();
        _volumeHoverTimer.Tick -= OnVolumeHoverTick;
        VolumeFlyout.Hide();
        Settings.AppSettingsVM.PropertyChanged -= OnAppSettingsChanged;

        // 悬停卡片也是页面自己的东西：计时器、浮层、头像那一发都要跟着走
        HideUserCard();
        _cardOpenTimer.Tick -= OnCardOpenTick;
        _cardCloseTimer.Tick -= OnCardCloseTick;
        _userCard = null;

        // 沉浸是全程序共享的一位，不退订页实例会被事件表留住；真全屏是本页点进去的就由本页退掉，
        // 并把沉浸还原成进来前的样子——否则退回直播宫格时窗口还满着屏、栏也还是收着的。
        Chrome.ImmersiveChanged -= OnImmersiveChanged;
        try
        {
            if (_fullscreenByMe && HostWindow() is { } window
                && window.Presenter.Kind == AppWindowPresenterKind.FullScreen)
            {
                _fullscreenByMe = false;
                Chrome.LeaveFullscreen(window);
                Chrome.SetImmersive(_immersiveBeforeFullscreen);
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 直播离场退全屏失败 " + ex.GetType().Name + " · " + ex.Message);
        }

        try
        {
            _player.Pause();
            _player.Close();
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
