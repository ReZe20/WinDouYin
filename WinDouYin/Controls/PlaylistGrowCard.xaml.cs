using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace WinDouYin.Controls;

/// <summary>
/// 刻度条的悬停弹卡：锚在悬停那一根杠的左边、往左弹（右边那条带是刻度条自己的）。
/// 卡面取值与结构逐元素照全站那套"扩展卡片"（310 宽、卡圆角 OverlayCornerRadius=8、内容层再让 1、
/// 封面镶在 ControlCornerRadius=4 的圆角块里、信息块 12,8,12,10、右下时长角标），播放与可拖的进度标尺
/// 也照它同一套：<see cref="FeaturedPreviewControl"/>（静音、循环，收卡即置空源）不吃指针，
/// 封面里唯一吃指针的是那 14px 的标尺。补间直接吃 <see cref="HoverGrowKit.Timeline"/> 那两条规范曲线。
/// 收与不放由宿主说：宿主把 <see cref="Landed"/>/<see cref="Left"/> 转给刻度条的
/// <see cref="PlaylistRail.HoldCard"/>/<see cref="PlaylistRail.CancelHover"/>。
/// </summary>
public sealed partial class PlaylistGrowCard : UserControl
{
    /// <summary>卡片右缘离窗口右缘的空档 = SplitView 右侧 Pane 那条带 26 + 10 的缝。
    /// 按「带左缘」定位，不按刻度条那一列定位：刻度条在带内水平居中后左右各 4，卡不跟着挪。
    /// 只有「视频列表」档（带 26）会弹卡；「上下按钮」档带 36，但那一档这枚卡已整枚折起，不受影响。
    /// 弹卡仍铺满宿主页整层（不在 SplitView.Content 里），所以 ActualWidth 是整页宽。</summary>
    private const double RightGap = 36;

    /// <summary>上下各留这么多：不贴窗口边。</summary>
    private const double EdgeInset = 8;

    /// <summary>进来从右边多走 12px、出去退回 12px（配合淡变，与浮卡同一手感）。</summary>
    private const double SlidePixels = 12;

    private const int InMilliseconds = 167;
    private const int OutMilliseconds = 150;

    /// <summary>卡还没量过高度时按这一档估：外层让 1 + 封面上空 4 + 封面 169 + 信息块 8/38/4/16/10 + 底边让 1。</summary>
    private const double EstimatedHeight = 251;

    /// <summary>手上这一张的账：标尺拖动提示在预览还没量到真实时长时，退回报文那份时长。</summary>
    private PlaylistCardInfo? _info;

    private bool _open;

    public PlaylistGrowCard()
    {
        InitializeComponent();

        // 落进卡里 / 从卡上离开都原样报给宿主：收与不收的账在刻度条那边（它才有"滑走宽限"那一档）
        Card.PointerEntered += (_, _) => Landed?.Invoke(this, EventArgs.Empty);
        Card.PointerExited += (_, _) => Left?.Invoke(this, EventArgs.Empty);

        // 预览报位置（已经在 UI 线程）：标尺跟着走，第一格进度同时把标尺露出来
        Preview.ProgressChanged += (_, ratio) => OnPreviewProgress(ratio);

        // 页面离场：源当场摘掉，别留一路解码在后台跑
        Unloaded += (_, _) => Stop();
    }

    /// <summary>指针落进卡里了。</summary>
    public event EventHandler? Landed;

    /// <summary>指针从卡上离开了。</summary>
    public event EventHandler? Left;

    /// <summary>弹出来，垂直方向与页面坐标 <paramref name="centerY"/> 那一格齐平，右边贴住刻度条那条带。</summary>
    public void Show(PlaylistCardInfo info, double centerY)
    {
        _info = info;
        Title.Text = info.Title;
        Author.Text = info.Author;
        Cover.Source = PictureOf(info.Cover);

        if (info.DurationMs > 0)
        {
            DurationText.Text = Clock(info.DurationMs / 1000.0);
            DurationBadge.Visibility = Visibility.Visible;
        }
        else
        {
            DurationBadge.Visibility = Visibility.Collapsed;
        }

        // 标尺先收起、归零：刚换源那一拍画面还没上来，带着上一条的进度露出来是假象
        ResetSeek();

        double height = Card.ActualHeight > 0 ? Card.ActualHeight : EstimatedHeight;
        double bottom = Math.Max(EdgeInset, ActualHeight - height - EdgeInset);
        Canvas.SetLeft(Card, Math.Max(EdgeInset, ActualWidth - RightGap - Card.Width));
        Canvas.SetTop(Card, Math.Clamp(centerY - height / 2, EdgeInset, bottom));

        bool wasOpen = _open;
        _open = true;
        Card.Visibility = Visibility.Visible;
        Preview.Source = info.PlayUrl;   // 空串 = 不播（那一档自己停），不拿假地址凑

        // 已经浮着再滑到邻杠：只挪位置、不重演一遍淡入（重演会让整张卡闪一下）
        if (wasOpen)
        {
            Card.Opacity = 1;
            CardShift.X = 0;
            return;
        }

        Animate(entering: true);
    }

    /// <summary>收回去：先摘源（解码不当场停就会与下一条撞车），再演淡出，演完才 Collapsed。</summary>
    public void Hide()
    {
        if (!_open)
        {
            return;
        }

        _open = false;
        Stop();
        ResetSeek();
        Animate(entering: false);
    }

    private void Stop() => Preview.Source = string.Empty;

    private void Animate(bool entering)
    {
        int ms = entering ? InMilliseconds : OutMilliseconds;
        var board = new Storyboard();

        Timeline fade = HoverGrowKit.Timeline(entering ? 0 : 1, entering ? 1 : 0, ms, 0, entering);
        Storyboard.SetTarget(fade, Card);
        Storyboard.SetTargetProperty(fade, "Opacity");
        board.Children.Add(fade);

        Timeline shift = HoverGrowKit.Timeline(entering ? SlidePixels : 0, entering ? 0 : SlidePixels, ms, 0, entering);
        Storyboard.SetTarget(shift, CardShift);
        Storyboard.SetTargetProperty(shift, "X");
        board.Children.Add(shift);

        if (!entering)
        {
            board.Completed += (_, _) => Card.Visibility = Visibility.Collapsed;
        }

        board.Begin();
    }

    /// <summary>预览报来的进度：有进度说明真有画面，这一拍才把标尺露出来（与扩展卡片同一口径）。</summary>
    private void OnPreviewProgress(double ratio)
    {
        if (!_open)
        {
            return;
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

    /// <summary>进度标尺：按下即定位，按住拖动持续跟手，拖动期间在标尺上方跟一枚时长提示。</summary>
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

    /// <summary>指针捕获被系统收走（切窗口/触控取消）：提示别挂在屏上。</summary>
    private void OnSeekCaptureLost(object sender, PointerRoutedEventArgs e) => HideTip();

    /// <summary>点标尺只定位，不冒到外面那一层去。</summary>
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

    /// <summary>拖动提示：这一格对应的时长；横向跟着指针，夹在封面里别飘出去。</summary>
    private void UpdateTip(double x, double ratio, double width)
    {
        // 总时长优先取预览真实量到的；还没量到就退回报文那份时长
        double total = Preview.DurationSeconds;
        if (!(total > 0) && _info is not null)
        {
            total = _info.DurationMs / 1000.0;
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

    /// <summary>时长的口径（角标与拖动提示共用，与扩展卡片同一条）：过 1 小时才带小时，其余 mm:ss。</summary>
    private static string Clock(double seconds)
    {
        int whole = (int)Math.Max(0, seconds);
        int hours = whole / 3600;
        int minutes = whole % 3600 / 60;
        int secs = whole % 60;
        return hours > 0 ? $"{hours}:{minutes:00}:{secs:00}" : $"{minutes:00}:{secs:00}";
    }

    /// <summary>封面地址解不动就什么都不摆（留封面块那枚占位底色），不为了"看着像有图"塞一张假的。</summary>
    private static BitmapImage? PictureOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? image) ? new BitmapImage(image) { DecodePixelWidth = 240 } : null;
}
