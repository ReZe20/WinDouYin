using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using WinDouYin.Contracts;
using Windows.Foundation;

namespace WinDouYin.Controls;

/// <summary>
/// 「作者作品」栏的**栏外预览大卡**。挂在宿主页根层的 Canvas 上（由
/// <see cref="AuthorWorksPane"/> 通过 PreviewHost 拿到引用并定位到侧栏左侧），
/// 尺寸固定 340×300（宽扁，底部不再留一大截空白）：不受 440 栏宽限制，也不遮列表里任何一张小卡。
///
/// 它现在只是一张"内容卡"：填数据 → 0.96→1 微缩放入场 → 150ms 后接静音预览 → 真有进度才露视频层。
/// 就地展开那一套（第一帧与小卡重合 / 缩放原点偏移 / 渐裁 / 换卡替身）已经整组删掉 ——
/// 那些是"从卡面长出去"才需要的账，栏外浮层不锚在小卡上，用不上。
/// 位置、开合、指针宽限都由宿主那层 Canvas 管；点这张卡由宿主接（<see cref="Selected"/>）。
/// </summary>
public sealed partial class AuthorWorkGrowCard : UserControl
{
    /// <summary>弹出后隔这么久才接视频源：让封面先稳一帧，别让解码抢在淡入头里。</summary>
    private const int PreviewDelayMilliseconds = 150;

    /// <summary>淡入 + 0.96→1 微缩放。</summary>
    private const int FadeMilliseconds = 180;

    private readonly DispatcherQueueTimer _previewTimer;

    private Storyboard? _fadeIn;

    private AuthorWorkRow? _row;

    public AuthorWorkGrowCard()
    {
        InitializeComponent();

        Preview.ProgressChanged += (_, ratio) => OnPreviewProgress(ratio);

        _previewTimer = DispatcherQueue.CreateTimer();
        _previewTimer.IsRepeating = false;
        _previewTimer.Interval = TimeSpan.FromMilliseconds(PreviewDelayMilliseconds);
        _previewTimer.Tick += (_, _) => StartPreview();

        Unloaded += (_, _) => HideNow();
    }

    /// <summary>点了这张卡：宿主拿它进「作者作品」列表页（与点小卡同一发）。</summary>
    public event EventHandler? Selected;

    /// <summary>这张卡当下摆的是哪一条。</summary>
    public AuthorWorkRow? Row => _row;

    /// <summary>正在拖进度标尺：宿主这时别收卡（指针可能已经拖出卡沿）。</summary>
    public bool IsSeeking => SeekHost.PointerCaptures is { Count: > 0 };

    /// <summary>宿主判"浮层亮着没有"用。</summary>
    public bool IsOpen { get; private set; }

    /// <summary>摆内容、淡入、排预览。</summary>
    public void Show(AuthorWorkRow row)
    {
        _row = row;
        ApplyContent(row);
        IsOpen = true;

        // 视频层先收着：弹出那一眼是封面，等真有进度再换（见 OnPreviewProgress）
        _previewTimer.Stop();
        Preview.Source = string.Empty;
        Preview.Visibility = Visibility.Collapsed;
        ResetSeek();
        _previewTimer.Start();

        // 不做 Opacity 动画：浮层从 Collapsed 转 Visible 那一拍子树可能还没加载完，
        // Storyboard 若不跑就会把卡留在透明状态。卡始终可见，入场只演 0.96→1 的微缩放
        // （动画万一没跑也只是少了动效，不会整张看不见）。
        Opacity = 1;
        CardScale.ScaleX = 0.96;
        CardScale.ScaleY = 0.96;
        FadeIn();
    }

    /// <summary>当场收掉：摘源、停动画、归零。宿主关 Popup 前先走它。</summary>
    public void HideNow()
    {
        IsOpen = false;
        _row = null;
        _previewTimer.Stop();

        _fadeIn?.Stop();
        _fadeIn = null;

        Preview.Source = string.Empty;
        Preview.Visibility = Visibility.Collapsed;
        ResetSeek();

        Opacity = 1;
        CardScale.ScaleX = 1;
        CardScale.ScaleY = 1;
    }

    /// <summary>宿主那边换条了：卡片还开着时把「播放中」角标跟着改。</summary>
    public void SetPlaying(bool playing)
    {
        PlayingBadge.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
        PlayingRing.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
    }

    // ===== 内容 =====

    private void ApplyContent(AuthorWorkRow row)
    {
        VideoCard card = row.Card;

        InfoTitle.Text = row.Title;

        string author = card.Author.Length > 0 ? "@" + card.Author : string.Empty;
        string time = card.CreateTime > 0 ? RelativeTime.Format(card.CreateTime) : string.Empty;
        AuthorLine.Text = author.Length > 0 && time.Length > 0 ? author + " · " + time
            : author.Length > 0 ? author
            : time;

        LikeText.Text = CountText.FormatCn(card.Digg);
        CommentText.Text = CountText.FormatCn(card.Comment);
        CollectText.Text = CountText.FormatCn(card.Collect);
        ShareText.Text = CountText.FormatCn(card.Share);

        Cover.Source = PictureOf(row.Cover);
        DurationText.Text = row.DurationText;
        DurationBadge.Visibility = row.DurationVisibility;
        PinnedBadge.Visibility = row.PinnedVisibility;
        SetPlaying(row.Playing);
    }

    private void StartPreview()
    {
        if (!IsOpen || _row is null)
        {
            return;
        }

        if (!string.Equals(Preview.Source, _row.Card.Play, StringComparison.Ordinal))
        {
            Preview.Source = _row.Card.Play;
        }
    }

    private void FadeIn()
    {
        _fadeIn?.Stop();

        var board = new Storyboard();
        Add(board, CardScale, "ScaleX", 0.96, 1, FadeMilliseconds);
        Add(board, CardScale, "ScaleY", 0.96, 1, FadeMilliseconds);

        board.Completed += (_, _) =>
        {
            _fadeIn = null;
            Opacity = 1;
            CardScale.ScaleX = 1;
            CardScale.ScaleY = 1;
        };

        _fadeIn = board;
        board.Begin();
    }

    private static void Add(
        Storyboard board, DependencyObject target, string property, double from, double to, int milliseconds)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(milliseconds),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        board.Children.Add(animation);
    }

    // ===== 进度标尺（精选页 / 音乐页浮卡同一套） =====

    private void OnPreviewProgress(double ratio)
    {
        if (!IsOpen)
        {
            return;
        }

        if (Preview.Visibility != Visibility.Visible)
        {
            Preview.Visibility = Visibility.Visible;
        }

        if (SeekHost.Visibility != Visibility.Visible)
        {
            SeekHost.Visibility = Visibility.Visible;
        }

        SeekBar.Value = ratio;
    }

    private void ResetSeek()
    {
        SeekHost.Visibility = Visibility.Collapsed;
        SeekBar.Value = 0;
        HideTip();
    }

    private void OnSeekPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement strip)
        {
            return;
        }

        strip.CapturePointer(e.Pointer);
        SeekTo(strip, e);
        e.Handled = true;
    }

    private void OnSeekMoved(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement strip || strip.PointerCaptures is not { Count: > 0 })
        {
            return;
        }

        SeekTo(strip, e);
        e.Handled = true;
    }

    private void OnSeekReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement strip)
        {
            strip.ReleasePointerCapture(e.Pointer);
        }

        HideTip();
        e.Handled = true;
    }

    private void OnSeekCaptureLost(object sender, PointerRoutedEventArgs e) => HideTip();

    /// <summary>点标尺只定位，不冒到外面那层"点卡进二级页"。</summary>
    private void OnSeekTapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;

    private void SeekTo(FrameworkElement strip, PointerRoutedEventArgs e)
    {
        double width = strip.ActualWidth;
        if (width <= 0)
        {
            return;
        }

        double x = Math.Clamp(e.GetCurrentPoint(strip).Position.X, 0, width);
        double ratio = x / width;
        Preview.Seek(ratio);
        SeekBar.Value = ratio;
        UpdateTip(x, ratio, width);
    }

    private void UpdateTip(double x, double ratio, double width)
    {
        double total = Preview.DurationSeconds;
        if (!(total > 0) && _row is not null)
        {
            total = _row.Card.DurationMs / 1000.0;
        }

        SeekTipText.Text = Clock(total * ratio);
        SeekTip.Visibility = Visibility.Visible;
        SeekTip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double tipWidth = SeekTip.DesiredSize.Width;
        if (SeekTip.RenderTransform is TranslateTransform move)
        {
            move.X = Math.Clamp(x - tipWidth / 2, 0, Math.Max(0, width - tipWidth));
        }
    }

    private void HideTip() => SeekTip.Visibility = Visibility.Collapsed;

    private static string Clock(double seconds)
    {
        int whole = (int)Math.Max(0, seconds);
        int hours = whole / 3600;
        int minutes = whole % 3600 / 60;
        int secs = whole % 60;
        return hours > 0 ? $"{hours}:{minutes:00}:{secs:00}" : $"{minutes:00}:{secs:00}";
    }

    private void OnCardTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        Selected?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>封面地址解不动就什么都不摆（留封面块那枚占位底色）。</summary>
    private static BitmapImage? PictureOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? image) ? new BitmapImage(image) { DecodePixelWidth = 240 } : null;
}
