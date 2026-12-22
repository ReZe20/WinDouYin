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
    private int ImageCount() => _imageFrameCount;

    /// <summary>
    /// 解码宽度：按舞台实际宽度乘 DPI 缩放，夹在 320~1600 之间。
    /// 这一条决定了图片区的上限——1080 宽解到 800 宽，像素少四成，内存也少四成。
    /// </summary>
    private int ImageMaxWidth()
    {
        double width = ImageGallery.ActualWidth > 0 ? ImageGallery.ActualWidth : ActualWidth;
        double scale = XamlRoot?.RasterizationScale ?? 1.0;
        int pixels = (int)Math.Round(width * scale);
        return Math.Clamp(pixels > 0 ? pixels : 900, 320, ImagePostDecoder.MaxDecodeWidth);
    }

    /// <summary>把解码窗口外的帧全放掉（当前页 ±1 之外）。UI 线程调用。</summary>
    private void TrimImageWindow(int center)
    {
        for (int i = 0; i < _imageFrames.Length; i++)
        {
            if (Math.Abs(i - center) <= 1 || _imageFrames[i] is not { } stale)
            {
                continue;
            }

            _imageFrames[i] = null;
            stale.Release(closeSource: true);
        }
    }

    /// <summary>整帖丢弃：先把三处图源摘掉，再逐张还账（Close 有线程亲和，只能在这条线程上做）。</summary>
    private void ClearImageFrames()
    {
        ImageStill.Source = null;
        ImageIncoming.Source = null;
        LiveStill.Source = null;

        for (int i = 0; i < _imageFrames.Length; i++)
        {
            _imageFrames[i]?.Release(closeSource: true);
        }

        _imageFrames = [];
        _imageFrameCount = 0;
        _imageUrls = [];
    }

    /// <summary>一张图横向滑过多少毫秒（缓动与换台同一套 ease）。</summary>
    private const int ImageSlideMilliseconds = 260;

    /// <summary>进行中的翻页动画（持有 Storyboard，防止被 GC 收走后动画中途停住）。</summary>
    private Storyboard? _imageSlide;

    /// <summary>
    /// 翻页：新图从侧面滑进来、旧图滑出去，落定后把新图落到主图上。
    /// 图怎么缩放由 XAML 的 Stretch 负责，这里只搬内容。
    /// </summary>
    private void StartImageSlide(ImageSource next, int direction)
    {
        CancelImageSlide();

        ImageIncoming.Source = next;
        ImageIncoming.Visibility = Visibility.Visible;

        double offset = ImageGallery.ActualWidth;
        var outgoing = ImageStillTransform;
        var incoming = ImageIncomingTransform;

        // 与换台同一套：基准先改成终点，FillBehavior=Stop 停回基准正好停在终点，不会闪回
        outgoing.X = -direction * offset;
        incoming.X = 0;

        var board = new Storyboard();
        AddImageSlide(board, outgoing, 0, -direction * offset);
        AddImageSlide(board, incoming, direction * offset, 0);
        board.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_imageSlide, board))
            {
                return;
            }

            _imageSlide = null;
            ImageStill.Source = ImageIncoming.Source;
            ImageIncoming.Source = null;
            ImageIncoming.Visibility = Visibility.Collapsed;
            ImageStillTransform.X = 0;
            ImageIncomingTransform.X = 0;

            if (!_tornDown)
            {
                UpdateLiveVideo();   // 落页：装这一页的实况
            }
        };
        _imageSlide = board;
        board.Begin();
    }

    private static void AddImageSlide(Storyboard board, TranslateTransform transform, double from, double to)
    {
        var slide = new DoubleAnimationUsingKeyFrames
        {
            Duration = new Duration(TimeSpan.FromMilliseconds(ImageSlideMilliseconds)),
            FillBehavior = FillBehavior.Stop,
        };
        slide.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
            Value = from,
        });
        slide.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ImageSlideMilliseconds)),
            Value = to,
            KeySpline = new KeySpline { ControlPoint1 = new Point(0.25, 0.1), ControlPoint2 = new Point(0.25, 1) },
        });
        Storyboard.SetTarget(slide, transform);
        Storyboard.SetTargetProperty(slide, "X");
        board.Children.Add(slide);
    }

    /// <summary>停下翻页动画并把纸面落定：中途再翻、切视频、换帖都不能让半张图挂在屏幕上。</summary>
    private void CancelImageSlide()
    {
        if (_imageSlide is { } slide)
        {
            _imageSlide = null;
            slide.Stop();
        }

        ImageStillTransform.X = 0;
        ImageIncomingTransform.X = 0;
        if (ImageIncoming.Visibility == Visibility.Visible)
        {
            // 上一次切到一半：纸面落到已经滑进来的那张上，下一次从这里继续
            ImageStill.Source = ImageIncoming.Source;
            ImageIncoming.Source = null;
            ImageIncoming.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>翻页指示、作者行的切换按钮状态，以及底部按图文数分段的进度条。</summary>
    private void ApplyImagePager(int page, int count)
    {
        ImagePagerText.Text = count > 1 ? $"{page + 1} / {count}" : string.Empty;
        Info.ImageCount = count;
        Info.ImagePage = page;

        ProgressSlider.Visibility = Visibility.Collapsed;
        ImageProgressBar.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateImageProgress(count, page);
    }

    /// <summary>
    /// 底部图文进度：每张一段，当前段点亮主题强调色、其余压暗；段本身是点击热区，点哪段去第几张。
    /// 实况页的当前段不整段点亮，而是按片内进度从 0 长起（见 <see cref="RefreshLiveProgress"/>），
    /// 按住这段左右拖还能定位（见 <see cref="OnImageSegmentPointerPressed"/>）。
    /// </summary>
    private void UpdateImageProgress(int count, int page)
    {
        // 实况页的亮条由实拍播放驱动（见 RefreshLiveProgress）；静态页的"当前段"就是整段点亮
        double pageFill = LiveUrlOf(page).Length > 0 ? _liveFill : 1;

        if (count != _imageProgressCount)
        {
            _imageProgressCount = count;
            ImageProgressBar.ColumnDefinitions.Clear();
            ImageProgressBar.Children.Clear();
            for (int i = 0; i < count; i++)
            {
                ImageProgressBar.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(1, GridUnitType.Star),
                });

                // 热区占整格（24 高），看得见的那根 4 高的条缩在中间；
                // 亮的那截是它里面的子层，用 ScaleX 拉长（只重画不重排）
                var segment = new Border
                {
                    Background = TransparentBrush,
                    Tag = i,
                };
                ToolTipService.SetToolTip(segment, "第 " + (i + 1) + " 张");
                segment.Tapped += OnImageSegmentTapped;
                segment.PointerPressed += OnImageSegmentPointerPressed;
                segment.PointerMoved += OnImageSegmentPointerMoved;
                segment.PointerReleased += OnImageSegmentPointerReleased;
                segment.PointerCanceled += OnImageSegmentPointerReleased;
                segment.PointerCaptureLost += OnImageSegmentPointerCaptureLost;
                segment.Child = new Border
                {
                    Style = (Style)Resources["ImageProgressPillStyle"],
                    Child = new Border
                    {
                        Style = (Style)Resources["ImageProgressPillFillStyle"],
                        RenderTransformOrigin = new Point(0, 0.5),
                        RenderTransform = new ScaleTransform(),
                    },
                };
                Grid.SetColumn(segment, i);
                ImageProgressBar.Children.Add(segment);
            }
        }

        for (int i = 0; i < ImageProgressBar.Children.Count; i++)
        {
            if (ImageProgressBar.Children[i] is Border { Child: Border { Child: Border fill } }
                && fill.RenderTransform is ScaleTransform scale)
            {
                scale.ScaleX = i == page ? Math.Clamp(pageFill, 0, 1) : 0;
            }
        }
    }

    /// <summary>把当前页那截亮条按 _liveFill 重画（实况进度与拖拽都走它）。</summary>
    private void RefreshImageProgressFill()
    {
        if (_imagePage < 0 || _imagePage >= ImageProgressBar.Children.Count)
        {
            return;
        }

        if (ImageProgressBar.Children[_imagePage] is Border { Child: Border { Child: Border fill } }
            && fill.RenderTransform is ScaleTransform scale)
        {
            scale.ScaleX = Math.Clamp(_liveFill, 0, 1);
        }
    }

    /// <summary>实况片的片内进度：亮条 = 实拍播到哪。拖拽中不刷，免得跟手指抢位置。</summary>
    private void RefreshLiveProgress()
    {
        if (_tornDown || _liveSeeking || _liveCore is not { } player
            || LiveVideo.Visibility != Visibility.Visible)
        {
            return;
        }

        var session = player.PlaybackSession;
        double total = session.NaturalDuration.TotalSeconds;
        double seconds = session.Position.TotalSeconds;
        if (!(total > 0) || double.IsNaN(seconds))
        {
            return;
        }

        _liveFill = Math.Clamp(seconds / total, 0, 1);
        RefreshImageProgressFill();
    }

    /// <summary>
    /// 实况正在台上、且确实在放才谈得上拖进度：播完等翻页的那一秒（状态已不是 Playing）不接，
    /// 免得拖回去的实拍和"播完推进"那条链打架。
    /// </summary>
    private bool CanSeekLive() =>
        _liveCore is { } player
        && LiveVideo.Visibility == Visibility.Visible
        && player.PlaybackSession.NaturalDuration > TimeSpan.Zero
        && player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;

    /// <summary>
    /// 按住当前页那段：实况页才认——先把实拍暂停，再按手指位置跳（按下即跳，接着拖就是连续调整）。
    /// 别的段照旧只走 Tapped（点哪段去第几张）。
    /// </summary>
    private void OnImageSegmentPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Border { Tag: int index } segment || index != _imagePage || !CanSeekLive())
        {
            return;
        }

        var point = e.GetCurrentPoint(segment);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;   // 右键那条路留给上下文菜单，不拖进度
        }

        segment.CapturePointer(e.Pointer);
        _liveSeeking = true;
        try
        {
            _liveCore?.Pause();
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 实况拖拽暂停失败 " + ex.GetType().Name + " " + ex.Message);
        }

        SeekLiveTo(segment, point.Position.X);
        e.Handled = true;
    }

    private void OnImageSegmentPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_liveSeeking || sender is not Border { Tag: int index } segment || index != _imagePage)
        {
            return;
        }

        SeekLiveTo(segment, e.GetCurrentPoint(segment).Position.X);
        e.Handled = true;
    }

    private void OnImageSegmentPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_liveSeeking)
        {
            return;
        }

        EndLiveSeek();
        if (sender is UIElement element)
        {
            element.ReleasePointerCapture(e.Pointer);
        }

        e.Handled = true;
    }

    private void OnImageSegmentPointerCaptureLost(object sender, PointerRoutedEventArgs e) => EndLiveSeek();

    /// <summary>手指松了：接着放（按下去时它一定在放，见 <see cref="CanSeekLive"/>），进度表自己接回去。</summary>
    private void EndLiveSeek()
    {
        if (!_liveSeeking)
        {
            return;
        }

        _liveSeeking = false;
        if (_liveCore is not { } player)
        {
            return;
        }

        try
        {
            player.Play();
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 实况拖拽后续播失败 " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>手指横向位置 → 实拍时间（段宽即整段片长），顺手把亮条画到手指那儿。</summary>
    private void SeekLiveTo(FrameworkElement segment, double x)
    {
        if (_liveCore is not { } player || segment.ActualWidth <= 0)
        {
            return;
        }

        double total = player.PlaybackSession.NaturalDuration.TotalSeconds;
        if (!(total > 0))
        {
            return;
        }

        double fraction = Math.Clamp(x / segment.ActualWidth, 0, 1);
        try
        {
            player.PlaybackSession.Position = TimeSpan.FromSeconds(fraction * total);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 实况拖拽定位失败 " + ex.GetType().Name + " " + ex.Message);
        }

        _liveFill = fraction;
        RefreshImageProgressFill();
    }

    /// <summary>点分段进度条：翻到这一段对应的那张。</summary>
    private void OnImageSegmentTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is Border { Tag: int index })
        {
            GoToImage(index);
        }
    }

    /// <summary>图文模式收起播放/时间/整条进度与整组弹幕，换成按图分段的进度条。</summary>
    private void SetImageModeChrome(bool image)
    {
        ProgressSlider.Visibility = image ? Visibility.Collapsed : Visibility.Visible;
        PlayPauseButton.Visibility = image ? Visibility.Collapsed : Visibility.Visible;
        TimeLabel.Visibility = image ? Visibility.Collapsed : Visibility.Visible;

        // 主视频在图文里已经卸了源（见 Load），整块收起来：图文层现在是透明的，
        // 别让它那块没有画面的元素垫在底下（有没有底色不该靠猜）
        SyncVideoVisibility(image);

        // 图文帖没有弹幕：开关、输入框、表情、发送、设置（含弹幕列表）与右侧「清屏」整组收起
        Visibility danmaku = image ? Visibility.Collapsed : Visibility.Visible;
        DanmakuToggle.Visibility = danmaku;
        DanmakuInput.Visibility = danmaku;
        EmojiButton.Visibility = danmaku;
        DanmakuSendButton.Visibility = danmaku;
        DanmakuSettingsButton.Visibility = danmaku;
        ClearScreenGroup.Visibility = danmaku;

        // 图文帖专有那两枚：自动播放、循环播放（视频走「连播」与单条循环那套管）
        ImageAutoGroup.Visibility = image ? Visibility.Visible : Visibility.Collapsed;
        ImageLoopGroup.Visibility = image ? Visibility.Visible : Visibility.Collapsed;

        if (image)
        {
            // 别的页面可能改过这两枚（真值在共享设置里）：进图文这一拍重新对一次
            _imageAutoAdvance = AppSettings().ImageAutoPlay;
            _imageLoop = AppSettings().ImageLoop;
            SyncImagePlaybackToggles();
        }
        else
        {
            _imageDwell.Stop();
            StopImageMusic();   // 换了视频：图文帖那首 BGM 收掉，别跟着视频一起响
            ImageProgressBar.Visibility = Visibility.Collapsed;
            Info.ImageCount = 0;
            Info.ImagePage = 0;
        }

        UpdateBarOverflow();   // 两组的项数变了（图文多两枚、弹幕区整组收起）：重新算一遍放不放得下
    }

    /// <summary>
    /// 文章页的控件脸：先按图文那一档收（进度条/播放键/时间/弹幕整组），再把图文专有的
    /// 「自动播放/循环」与播放相关的那几枚（倍速/清晰度）一并收掉，信息区也让位给正文——
    /// 标题、作者、时间在阅读层里已经有了，再叠一层信息区就是同一段字压两遍。
    /// </summary>
    private void SetArticleModeChrome(bool article)
    {
        SetImageModeChrome(article);

        Visibility more = article ? Visibility.Collapsed : Visibility.Visible;
        // 图文那两枚（自动播放/循环）在文章页也收：文章不翻页，摆着只会让人以为能点什么。
        // 它们本来只在图文档可见，这里两档都收成 Collapsed 是安全的（视频档由 SetImageModeChrome(false) 收过一遍）。
        ImageAutoGroup.Visibility = Visibility.Collapsed;
        ImageLoopGroup.Visibility = Visibility.Collapsed;
        SpeedButton.Visibility = more;
        QualityButton.Visibility = more;

        _articleMode = article;
        Info.Visibility = article || _cleared ? Visibility.Collapsed : Visibility.Visible;
        UpdateBarOverflow();
    }

    /// <summary>把这一篇铺到阅读层。正文空着（列表流里没有 article_info）只显示标题与署名，不装成有正文。</summary>
    private void ShowArticle()
    {
        if (ArticleView is null)
        {
            return;
        }

        // 栏头三行分开给：来源单独一色（红字小标），时间走署名行。原来把两者拼成一句，
        // 阅读器就没法把"哪个是刊物、哪个是时间"分出来排。
        ArticleView.Render(
            Desc ?? string.Empty,
            Author ?? string.Empty,
            TimeText ?? string.Empty,
            Article ?? string.Empty);
        ArticleView.Visibility = Visibility.Visible;
        SetArticleModeChrome(true);

        // 长文自带的原声：阅读层上台这一拍才起（Music 常常先到，那时 _articleMode 还是 false 会被劝退）
        ApplyImageMusic();
    }

    /// <summary>收掉阅读层：交给下一条上台，顺便把正文里那些图从树上摘掉。</summary>
    private void HideArticle()
    {
        if (ArticleView is null || ArticleView.Visibility == Visibility.Collapsed)
        {
            return;
        }

        ArticleView.Visibility = Visibility.Collapsed;
        ArticleView.Clear();
    }

    /// <summary>底栏右侧那一组，按栏内顺序排；放不下时从尾巴开始收进「更多」。</summary>
    private FrameworkElement[] BarRightItems() =>
    [
        ImageLoopGroup, ImageAutoGroup, AutoPlayGroup, ClearScreenGroup,
        SpeedButton, QualityButton, WatchLaterButton, PipButton, VolumeButton, ImmersiveButton, FullscreenButton,
    ];

    /// <summary>弹幕输入区（输入框+表情+发送）当前是否收在弹层里。</summary>
    private bool _danmakuInputCollapsed;

    /// <summary>
    /// 弹幕输入区在"栏内 / 弹层里"两种形态间切换：搬的是控件本体——输入框、表情、发送
    /// 两种形态下都是同一组三枚（做第二套状态必不同步）。收进去后栏里只剩一枚铅笔按钮，
    /// 点开弹层接着敲；宽回来时按原顺序搬回弹幕开关之后。
    /// </summary>
    private void SetDanmakuInputCollapsed(bool collapsed)
    {
        if (_danmakuInputCollapsed == collapsed)
        {
            return;
        }
        _danmakuInputCollapsed = collapsed;

        if (collapsed)
        {
            BarLeft.Children.Remove(DanmakuInput);
            BarLeft.Children.Remove(EmojiButton);
            BarLeft.Children.Remove(DanmakuSendButton);
            DanmakuInputHost.Children.Add(DanmakuInput);
            DanmakuInputHost.Children.Add(EmojiButton);
            DanmakuInputHost.Children.Add(DanmakuSendButton);
        }
        else
        {
            if (DanmakuInputFlyout.IsOpen)
            {
                DanmakuInputFlyout.Hide();   // 输入框搬回栏里了，空弹层别留在屏上
            }
            DanmakuInputHost.Children.Remove(DanmakuInput);
            DanmakuInputHost.Children.Remove(EmojiButton);
            DanmakuInputHost.Children.Remove(DanmakuSendButton);
            int index = BarLeft.Children.IndexOf(DanmakuInputButton);
            BarLeft.Children.Insert(index, DanmakuInput);
            BarLeft.Children.Insert(index + 1, EmojiButton);
            BarLeft.Children.Insert(index + 2, DanmakuSendButton);
        }

        DanmakuInputButton.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 面板窄到第二行放不下时先收弹幕输入区（比右侧组提前一步）：输入框+表情+发送整行
    /// 收进铅笔按钮的弹层；还放不下才把右侧那组从右往左收进「更多」，栏里只留量得下的那几项。
    /// 量的是各项的自然宽度（无限宽量一次，在栏里或在弹层里都一样）；
    /// 收进去的是控件本体——搬进/搬出 MoreHost，开关、菜单、事件都还是原来那一枚，不做第二套。
    /// </summary>
    private void UpdateBarOverflow()
    {
        double avail = ControlPanel.ActualWidth - ControlPanel.Padding.Left - ControlPanel.Padding.Right;
        if (avail <= 0)
        {
            return;
        }

        // 「更多」按钮自己也要占一格：Collapsed 量出来是 0，量之前先露出来（同一拍里再收回去，不上屏）
        MoreButton.Visibility = Visibility.Visible;
        double more = NaturalWidth(MoreButton);

        FrameworkElement[] items = BarRightItems();

        // 量的是"在栏里"的样子：说明字先都收起来，收进「更多」的那几行最后再露出来。
        // 不收的话，收进去过的那几项会带着说明字的宽度参与比较，栏一宽回来也挤不回来。
        foreach (FrameworkElement item in items)
        {
            ShowOverflowCaption(item, false);
        }

        double sum = 0;
        foreach (FrameworkElement item in items)
        {
            sum += NaturalWidth(item);
        }

        // 弹幕输入区先收：整行（左组+右组自然宽）放不下就收，不等右侧组让位。
        // 输入区收着时左组量出来的是铅笔按钮那一档，要补回"输入框+表情+发送换按钮"的差才是展开态的宽度。
        bool danmakuActive = DanmakuToggle.Visibility == Visibility.Visible;
        bool collapseInput = false;
        if (danmakuActive)
        {
            DanmakuInputButton.Visibility = Visibility.Visible;
            double inputButton = NaturalWidth(DanmakuInputButton);
            DanmakuInputButton.Visibility = _danmakuInputCollapsed ? Visibility.Visible : Visibility.Collapsed;

            double cluster = NaturalWidth(DanmakuInput) + NaturalWidth(EmojiButton) + NaturalWidth(DanmakuSendButton);
            double leftInline = NaturalWidth(BarLeft) + 8 + (_danmakuInputCollapsed ? cluster - inputButton : 0);
            collapseInput = leftInline + sum > avail;
        }

        // 图文/文章档弹幕整组收起（danmakuActive=false）：输入区也搬回栏里跟着 Collapsed，铅笔按钮不露
        SetDanmakuInputCollapsed(collapseInput);
        double left = NaturalWidth(BarLeft) + 8;   // 8：左右两组之间至少留一口气，别贴在一起

        int keep = items.Length;
        while (keep > 0 && left + sum + (keep < items.Length ? more : 0) > avail)
        {
            keep--;
            sum -= NaturalWidth(items[keep]);
        }

        for (int i = 0; i < items.Length; i++)
        {
            FrameworkElement item = items[i];
            bool inBar = i < keep;
            bool currently = !MoreHost.Children.Contains(item);
            if (inBar == currently)
            {
                continue;
            }

            if (inBar)
            {
                MoreHost.Children.Remove(item);
                item.HorizontalAlignment = HorizontalAlignment.Stretch;
                BarRight.Children.Insert(BarRight.Children.IndexOf(MoreButton), item);
            }
            else
            {
                BarRight.Children.Remove(item);
                item.HorizontalAlignment = HorizontalAlignment.Left;   // 竖排里按各自宽度靠左站，别拉成整行
                MoreHost.Children.Add(item);
            }
        }

        // 收在「更多」里的那几行才露说明字（开关行本来就带字，这里对它们是空操作）
        foreach (FrameworkElement item in items)
        {
            ShowOverflowCaption(item, MoreHost.Children.Contains(item));
        }

        MoreButton.Visibility = keep < items.Length ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 「更多」那几行把说明字露出来：栏里那几个按钮只有图标或数值，收进去以后光看图标认不出是什么。
    /// 开关行本来就带字（循环/自动/连播/清屏），这里只管图标与数值那几枚。
    /// </summary>
    private void ShowOverflowCaption(FrameworkElement item, bool shown)
    {
        TextBlock? caption = item switch
        {
            _ when item == SpeedButton => SpeedCaption,
            _ when item == QualityButton => QualityCaption,
            _ when item == WatchLaterButton => WatchLaterCaption,
            _ when item == PipButton => PipCaption,
            _ when item == VolumeButton => VolumeCaption,
            _ when item == ImmersiveButton => ImmersiveCaption,
            _ when item == FullscreenButton => FullscreenCaption,
            _ => null,
        };

        if (caption is not null)
        {
            caption.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>
    /// 「更多」弹层跟底栏一起跟随应用主题：内容是从底栏搬进来的原控件（图标/文字都走 ThemeResource），
    /// 这里只把弹层容器刷成当前主题，整棵弹出的树就跟着翻档。早先强制深色是为配合恒深色底栏，
    /// 底栏既然跟随主题了，这里也走全站同一条 <see cref="App.ApplyFlyoutTheme"/> 口径。
    /// </summary>
    private void OnMoreFlyoutOpened(object sender, object e) => App.ApplyFlyoutTheme(sender, e);

    /// <summary>输入区弹层跟「更多」同一规矩：跟应用主题走；打开即聚焦输入框，点开就能接着敲。</summary>
    private void OnDanmakuInputFlyoutOpened(object sender, object e)
    {
        App.ApplyFlyoutTheme(sender, e);
        DanmakuInput.Focus(FocusState.Programmatic);
    }

    /// <summary>自然宽度：按无限宽量一次。缩着的项（图文那两枚在视频里）不占位，直接算 0。</summary>
    private static double NaturalWidth(FrameworkElement element)
    {
        if (element.Visibility == Visibility.Collapsed)
        {
            return 0;
        }

        element.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        return element.DesiredSize.Width;
    }

    private void NavigateImage(int direction) => GoToImage(_imagePage + direction);

    /// <summary>
    /// 翻到第 index 张：作者行的按钮、底部分段进度条、自动切换三处共用这一条。
    /// 越界夹回范围内，目标就是脚下这张就什么都不做。图怎么缩放由 XAML Stretch 负责。
    /// </summary>
    private void GoToImage(int index, bool animate = true)
    {
        if (ImageGallery.Visibility != Visibility.Visible)
        {
            return;
        }

        int count = ImageCount();
        if (count <= 0)
        {
            return;
        }

        int page = Math.Clamp(index, 0, count - 1);
        if (page == _imagePage)
        {
            return;
        }

        _handoffStalled = false;   // 手翻了一页：上一帖"等循环开关"那笔账不再作数

        int direction = page > _imagePage ? 1 : -1;

        // 上一张的实况先收掉；落定后再装新页的，滑动期间不让它盖在图上
        StopLiveVideo();
        _imagePage = page;
        _liveFill = LiveUrlOf(page).Length > 0 ? 0 : 1;   // 实况页从 0 起，静态页整段点亮
        ApplyImagePager(page, count);

        DecodedFrame? frame = _imageFrames[page];
        if (animate && frame is not null)
        {
            StartImageSlide(frame.Source, direction);
        }
        else
        {
            CancelImageSlide();
            ImageStill.Source = frame?.Source;
            UpdateLiveVideo();
        }

        if (frame is null)
        {
            // 这一页还没解：先把盘子摆好（页码/进度/实况都对了），解码回来再填图
            _ = FillImagePageAsync(page);
        }

        TrimImageWindow(page);   // 窗口只留当前 ±1，翻过去的当场还账
        ArmImageDwell();   // 静态三秒从切换这一拍起算；实况等播完
    }

    /// <summary>某一页没解出来时按需补解；回来时已经翻走或换帖就丢掉。</summary>
    private async Task FillImagePageAsync(int page)
    {
        int version = _imagePostVersion;
        DecodedFrame? frame = await EnsureImageAsync(page, version, ImageMaxWidth());
        if (frame is null || _tornDown || version != _imagePostVersion || page != _imagePage)
        {
            return;
        }

        if (ImageStill.Source is null)
        {
            ImageStill.Source = frame.Source;
            UpdateLiveVideo();
        }
    }

    /// <summary>预热一张（预取失败不影响播放）。</summary>
    private async Task PrefetchImageAsync(int page, int version, int maxWidth)
    {
        DecodedFrame? frame = await EnsureImageAsync(page, version, maxWidth);
        if (frame is null || _tornDown || version != _imagePostVersion)
        {
            return;
        }

        TrimImageWindow(_imagePage);
    }

    /// <summary>
    /// 取某一页的帧：窗口里有就直接用，没有就解一张（编码字节走 PostImageStore，重复翻页不重下）。
    /// 解码回来时若这一帖已经换掉/拆台，这张不进窗口、当场还账。
    /// </summary>
    private async Task<DecodedFrame?> EnsureImageAsync(int page, int version, int maxWidth)
    {
        if (page < 0 || page >= _imageFrameCount || page >= _imageUrls.Length)
        {
            return null;
        }

        if (_imageFrames[page] is { } cached)
        {
            return cached;
        }

        string url = _imageUrls[page];
        if (url.Length == 0)
        {
            return null;
        }

        long started = Environment.TickCount64;
        DecodedFrame? frame = await ImagePostDecoder.LoadAsync(url, maxWidth);
        long waited = Environment.TickCount64 - started;
        if (waited >= 100)
        {
            // 翻页等图的时间就是最直观的一笔"内存压力"：图在窗口里的话这一下是 0
            MemoryGovernor.NoteStall(MemoryStall.Image, (int)waited);
        }

        if (frame is null)
        {
            return null;
        }

        if (_tornDown || version != _imagePostVersion || page >= _imageFrames.Length)
        {
            frame.Release(closeSource: true);
            return null;
        }

        // 同一页可能被"补解"和"预热"同时叫到：谁先落地谁的为准，晚到的那张当场还账，
        // 否则账上会留下永远没人释放的一份（位图还活着，数字却对不上）
        if (_imageFrames[page] is { } raced)
        {
            frame.Release(closeSource: true);
            return raced;
        }

        _imageFrames[page] = frame;
        return frame;
    }

    /// <summary>
    /// 图文帖盖着整层，滚轮由 <see cref="GestureLayer"/> 截下转到这里（见 OnGestureWheel）：
    /// 图文页不认滚轮翻图，这一发当"换台"交回宿主。
    /// </summary>
    private void OnImageWheel(int delta) => WheelRolled?.Invoke(this, delta);

    /// <summary>图文帖源的 scheme 前缀（NativeFeed.ParseCards 编码，Load 解码）。</summary>
    internal const string ImageScheme = "imagepost://";

    /// <summary>当前页对应的实拍地址（无实况=空串）。翻页/离开图文时对它的播放负责。</summary>
    private string _liveUrl = string.Empty;

    /// <summary>实况的播放核（mpv 默认；StagePlayer 门面，事件随核订一次）。</summary>
    private StagePlayer? _liveCore;

    /// <summary>静态图盖住尾帧的那段渐显（翻页/离开要停掉，别让动画值粘到新一页上）。</summary>
    private Storyboard? _liveFade;

    /// <summary>实况图循环代次：翻页/离开时 +1，作废还在等的那一秒静态画面。</summary>
    private int _liveVersion;

    /// <summary>
    /// 图文帖代次：换条（视频或另一帖图文）就 +1。ShowImagePost 要解码再铺图，
    /// 解码回来时这一帖可能已经不在台上了——代次对不上就不许再动舞台。
    /// </summary>
    private int _imagePostVersion;

    /// <summary>当前图文页索引（翻页切实况视频用）。</summary>
    private int _imagePage;

    /// <summary>当前图文帖的图地址（编码字节在 PostImageStore 里按 LRU 留着，解码按页按需做）。</summary>
    private string[] _imageUrls = [];

    /// <summary>
    /// 已解码的帧：只有"窗口内"（当前页 ±1）才有值，其余是 null——这就是位图窗口。
    /// 一帖二十几张全解是 190MB 的尖峰，窗口化之后常驻只三张。
    /// </summary>
    private DecodedFrame?[] _imageFrames = [];

    /// <summary>这一帖有几张（与 <see cref="_imageFrames"/> 等长，独立记一份免得每次都查数组）。</summary>
    private int _imageFrameCount;

    /// <summary>分段进度条的热区底色：全透明但非 null——不铺黑底，命中测试照样落在它身上。</summary>
    private static readonly SolidColorBrush TransparentBrush = new(Microsoft.UI.Colors.Transparent);
    private int _imageProgressCount = -1;

    /// <summary>图文页里解出来的图与实拍一一对应（没有实拍的那格是空串）。</summary>
    private IReadOnlyList<string> _liveUrls = Array.Empty<string>();

    /// <summary>静态那张停多久自动往后切（用户点名：静态三秒、实况播完就切）。</summary>
    private const int ImageDwellMilliseconds = 3000;

    /// <summary>交回宿主后等多久算"没人接"（换条只需几百毫秒，留足一次详情请求的余量）。</summary>
    private const int HandoffGraceMilliseconds = 1200;

    /// <summary>图文自动切换的表：每落到一张静态图上起一发。</summary>
    private readonly DispatcherQueueTimer _imageDwell;

    /// <summary>交回宿主后的观察窗（见 <see cref="OnImageHandoffDue"/>）。</summary>
    private readonly DispatcherQueueTimer _imageHandoff;

    /// <summary>交回宿主那一刻的帖代次/页/实况地址：观察窗到点时对不上就是宿主换条了。</summary>
    private int _handoffVersion;
    private int _handoffPage;
    private string _handoffUrl = string.Empty;

    /// <summary>观察窗到点、宿主没接住、循环又关着：这一帖就停在尾帧，等用户开循环或换条。</summary>
    private bool _handoffStalled;

    /// <summary>实况片的片内进度表：播放时 100ms 一拍把亮条重画（见 RefreshLiveProgress）。</summary>
    private readonly DispatcherQueueTimer _liveProgress;

    /// <summary>当前图文页那截亮条的比例：实况页=片内进度（0..1），静态页恒为 1；拖拽时跟手指走。</summary>
    private double _liveFill = 1;

    /// <summary>正在拖实况进度（按下且还没松手）。</summary>
    private bool _liveSeeking;

    /// <summary>临时探针计数（实况每 2 秒记一行会话状态，查完删）。</summary>
    private int _liveProbeTicks;

    /// <summary>
    /// 图文层把滚轮截下来了（不截就成横向翻页）：换台这件事交回宿主，与页面自己那条滚轮路同一套节奏。
    /// 参数是滚轮增量。
    /// </summary>
    public event EventHandler<int>? WheelRolled;

    /// <summary>第 page 张带的实拍地址（没有实况=空串）。</summary>
    private string LiveUrlOf(int page) => page >= 0 && page < _liveUrls.Count ? _liveUrls[page] : string.Empty;

    /// <summary>图文自动切换能不能动：拆台、幕外候场、图列已收起的时候都不动。</summary>
    private bool CanAutoAdvance() =>
        !_tornDown && !_standby && ImageGallery is { Visibility: Visibility.Visible };

    /// <summary>
    /// 摆好这一张的自动切换：静态的停三秒（到点见 OnImageCycleDue），实况的交给 MediaEnded——
    /// 播完即推进，所以这里不起表（单张实况那样没什么可切的也照此，回零重播由 OnLiveEnded 收尾）。
    /// asStill：实拍没装载起来的那张当静态处理，别被上面那条"实况不起表"挡住。
    /// 「自动播放」关掉时一律不起表——图文停在当前这张，只认手动翻页。
    /// </summary>
    private void ArmImageDwell(bool asStill = false)
    {
        _imageDwell.Stop();
        if (!_imageAutoAdvance || !CanAutoAdvance() || WaitForSingleImageMusicEnd()
            || (!asStill && LiveUrlOf(_imagePage).Length > 0))
        {
            return;
        }

        _imageDwell.Start();
    }

    /// <summary>静态那张的三秒到点：往后推一拍。</summary>
    private void OnImageCycleDue()
    {
        _imageDwell.Stop();
        if (CanAutoAdvance())
        {
            AdvanceImageCycle();
        }
    }

    /// <summary>
    /// 图文自动推进一拍（静态到点、实况播完都走这里）：没到末张就翻过去；
    /// 末张按「连播 → 循环」的次序决定——连播开着就交回宿主换条（进下一条就不谈循环），
    /// 连播关着时循环开着绕回第一张、关着就停在末张。
    /// 返回 false = 还在原地（单张实况由调用方按循环开关决定回零重播还是停住）。
    /// </summary>
    private bool AdvanceImageCycle()
    {
        int count = ImageCount();

        // 临时探针（查"动图播完不推进"）：这一拍走了哪条支路
        MfLog.Write($"app: 图文推进 count={count} page={_imagePage} 连播={_autoPlay} 循环={_imageLoop}");

        if (count <= 1)
        {
            if (count == 1 && _autoPlay && _imageAutoAdvance)
            {
                if (WaitForSingleImageMusicEnd())
                {
                    _imageDwell.Stop();
                    MfLog.Write("app: 单图连播等待 BGM 曲终");
                    return false;
                }

                MfLog.Write("app: 图文推进 → 交回宿主换条（单张）");   // 临时探针
                RaiseImageCycleEnded();
                return true;
            }

            MfLog.Write("app: 图文推进 → 原地（单张/无图）");   // 临时探针
            return false;
        }

        int page = Math.Clamp(_imagePage, 0, count - 1);
        if (page < count - 1)
        {
            MfLog.Write("app: 图文推进 → 下一张");   // 临时探针
            GoToImage(page + 1);
            return true;
        }

        if (_autoPlay)
        {
            MfLog.Write("app: 图文推进 → 交回宿主换条（末张）");   // 临时探针
            RaiseImageCycleEnded();
            return true;
        }

        if (!_imageLoop)
        {
            MfLog.Write("app: 图文推进 → 停在末张");   // 临时探针
            return false;   // 循环关：停在末张
        }

        MfLog.Write("app: 图文推进 → 绕回第一张");   // 临时探针
        GoToImage(0, animate: false);
        return true;
    }

    /// <summary>
    /// 把这一帖交给宿主换条：先记下交出去的是哪一帖、哪一页、哪段实况，再抛 Ended。
    /// 宿主接住了（换了条）观察窗到点会发现对不上；没接住由 <see cref="OnImageHandoffDue"/> 收尾。
    /// </summary>
    private void RaiseImageCycleEnded()
    {
        // 交出去了：还在飞的那一发"播完结算"就此作废（开关恰好在那一秒里动过也不会再交第二遍）
        _liveVersion++;
        _handoffVersion = _imagePostVersion;
        _handoffPage = _imagePage;
        _handoffUrl = LiveUrlOf(_imagePage);
        _handoffStalled = false;
        _imageHandoff.Stop();
        _imageHandoff.Start();
        Ended?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 观察窗到点：还是原来这一帖这一页，说明宿主没有下一条可换（单条的分享页、列表见底、
    /// 详情没取到）。这时不再干等——「循环播放」开着就照它的意思自己续上，关着就停在尾帧。
    /// </summary>
    private void OnImageHandoffDue()
    {
        _imageHandoff.Stop();
        if (_tornDown || _standby || !_imageAutoAdvance
            || _imagePostVersion != _handoffVersion
            || _imagePage != _handoffPage
            || !string.Equals(LiveUrlOf(_imagePage), _handoffUrl, StringComparison.Ordinal))
        {
            return;
        }

        if (_imageLoop)
        {
            MfLog.Write("app: 交回宿主没人接 · 循环开着 → 自己续");   // 临时探针
            RestartImageCycle();
        }
        else
        {
            MfLog.Write("app: 交回宿主没人接 · 循环关着 → 停在尾帧");   // 临时探针
            _handoffStalled = true;   // 循环开着那一刻才续（见 OnImageLoopToggled）
        }
    }

    private void RestartEndedImageMusic()
    {
        if (!_imageBgmEnded || _imageBgmFailed || _bgm.Source is null)
        {
            return;
        }

        try
        {
            _imageBgmEnded = false;
            _imageBgmReady = true;
            AttachImageMusicEvents(++_imageBgmGeneration);
            RefreshImageMusicPlaybackPolicy(rearmStatic: false);
            _bgm.PlaybackSession.Position = TimeSpan.Zero;
            _bgm.Play();
            MfLog.Write("app: 宿主无下一条 · 循环重播单图 BGM");
        }
        catch (Exception ex)
        {
            _imageBgmReady = false;
            _imageBgmFailed = true;
            MfLog.Write("app: 单图 BGM 重播失败 " + ex.GetType().Name + " " + ex.Message);
            RefreshImageMusicPlaybackPolicy(rearmStatic: true);
        }
    }

    /// <summary>
    /// 这一帖从头再走一遍（循环用）：多张绕回第一张；单张只有实况能原地回零重播，
    /// 静态图没有"再来一遍"这回事，保持停在原处。
    /// </summary>
    private void RestartImageCycle()
    {
        // 循环关着就不续：这一帖的意思本来就是"停在末张"，宿主没下一条也一样
        if (!_imageLoop || !CanAutoAdvance())
        {
            return;
        }

        _handoffStalled = false;
        RestartEndedImageMusic();

        if (ImageCount() > 1)
        {
            GoToImage(0, animate: false);
            return;
        }

        ReplayLiveClip();
    }

    /// <summary>
    /// 这一页的实况已经播完收起来了（尾帧后的静态图停着）：三秒表没在跑、视频层已经收掉。
    /// 「循环播放」「自动播放」回头打开时按这个判断要不要当场重放（见两个 Toggled）。
    /// </summary>
    private bool LiveClipSettled() =>
        !_tornDown && !_standby && CanAutoAdvance()
        && _liveCore is not null && _liveUrl.Length > 0
        && LiveVideo.Visibility != Visibility.Visible
        && !_imageDwell.IsRunning;

    /// <summary>
    /// 单张实况原地回零再放一遍：先把盖在尾帧上的静态图收掉——它停在不透明那一档，
    /// 不收掉重播的画面全被它盖着，看着就是"卡住不动"。
    /// </summary>
    private void ReplayLiveClip()
    {
        if (_liveCore is null
            || !string.Equals(_liveUrl, LiveUrlOf(_imagePage), StringComparison.Ordinal)
            || _liveUrl.Length == 0)
        {
            return;
        }

        try
        {
            _liveVersion++;   // 还在飞的那一发"播完结算"就此作废，别让它把刚起来的重播再收掉
            // 先回零再露面，别让上一轮尾帧闪一下
            _liveCore.PlaybackSession.Position = TimeSpan.Zero;
            CancelLiveFade();   // 盖在尾帧上的静态图一并收掉（不透明那一档会挡住重播）
            LiveVideo.Visibility = Visibility.Visible;
            _liveFill = 0;
            RefreshImageProgressFill();
            _liveProgress.Start();
            _liveCore.Play();
            MfLog.Write("app: 实况到尾 → 回零重播");   // 临时探针
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 图文实况重播失败 " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>当前图文页第几张（翻页指示与切实况用）。</summary>
    private int CurrentImagePage => _imagePage;

    // ===== 图文帖 / 长文的 BGM =====
    // 抖音的图文帖是"图 + 一首 BGM"：画面本身没有声轨，出声全在 music.play_url 上
    // （feed 与 detail 两路都带，静态 CDN 地址、不用签名——NativeCheck --music-scan 实测）。
    // 长文同理：article_info 那篇没有声轨，但作品自带的 music 是一首完整的原声（实测 243 秒的 mp3），
    // 读文章时该有声音——2026-11-06 补。
    // 翻图不重头放：整帖一首歌，切到下一张接着放。

    /// <summary>Music 依赖属性到齐（或换了条作品）：图文/文章在台上就换歌，视频条目不碰。</summary>
    private static void OnMusicChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((MfStageControl)d).ApplyImageMusic();

    private bool WaitForSingleImageMusicEnd() =>
        ImagePostPlaybackPolicy.WaitForMusicEnd(
            _autoPlay,
            _imageAutoAdvance,
            ImageCount(),
            _bgmUrl.Length > 0 && !_imageBgmFailed && !_imageBgmEnded);

    private void RefreshImageMusicPlaybackPolicy(bool rearmStatic)
    {
        bool waitForMusic = WaitForSingleImageMusicEnd();
        _bgm.IsLoopingEnabled = !waitForMusic;
        if (waitForMusic)
        {
            if (_imagePlaybackTimersReady)
            {
                _imageDwell.Stop();
            }
        }
        else if (rearmStatic && _imagePlaybackTimersReady && _imageAutoAdvance
            && CanAutoAdvance() && CurrentImageFrame() is not null
            && LiveUrlOf(_imagePage).Length == 0)
        {
            ArmImageDwell(asStill: true);
        }
    }

    private void AttachImageMusicEvents(int generation)
    {
        DetachImageMusicEvents();

        _imageBgmOpenedHandler = (sender, _) =>
            _ui.TryEnqueue(() => OnImageBgmOpened(generation, sender));
        _imageBgmEndedHandler = (_, _) =>
            _ui.TryEnqueue(() => OnImageBgmEnded(generation));
        _imageBgmFailedHandler = (_, e) =>
        {
            string reason = e.Error + " · " + e.ErrorMessage;
            _ui.TryEnqueue(() => OnImageBgmFailed(generation, reason));
        };

        _bgm.MediaOpened += _imageBgmOpenedHandler;
        _bgm.MediaEnded += _imageBgmEndedHandler;
        _bgm.MediaFailed += _imageBgmFailedHandler;
    }

    private void DetachImageMusicEvents()
    {
        if (_imageBgmOpenedHandler is not null)
        {
            _bgm.MediaOpened -= _imageBgmOpenedHandler;
            _imageBgmOpenedHandler = null;
        }
        if (_imageBgmEndedHandler is not null)
        {
            _bgm.MediaEnded -= _imageBgmEndedHandler;
            _imageBgmEndedHandler = null;
        }
        if (_imageBgmFailedHandler is not null)
        {
            _bgm.MediaFailed -= _imageBgmFailedHandler;
            _imageBgmFailedHandler = null;
        }
    }

    private void OnImageBgmOpened(int generation, MediaPlayer sender)
    {
        if (generation != _imageBgmGeneration || sender.Source is null)
        {
            return;
        }

        _imageBgmReady = true;
        MfLog.Write($"app: 图文 BGM 开出来了 · 时长 {sender.PlaybackSession.NaturalDuration} · {sender.PlaybackSession.PlaybackState}");
        if (!_standby && sender.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
        {
            sender.Play();
        }
    }

    private void OnImageBgmEnded(int generation)
    {
        if (generation != _imageBgmGeneration || !_imageBgmReady || _imageBgmEnded
            || !WaitForSingleImageMusicEnd() || !CanAutoAdvance())
        {
            return;
        }

        _imageBgmEnded = true;
        _imageBgmReady = false;
        _imageDwell.Stop();
        MfLog.Write("app: 单图 BGM 播完，交回宿主连播");
        RaiseImageCycleEnded();
    }

    private void ResumeSingleImageAfterMusicUnavailable(bool wasWaitingForMusic)
    {
        if (!wasWaitingForMusic || !_imageAutoAdvance || !CanAutoAdvance())
        {
            return;
        }

        if (LiveClipSettled())
        {
            if (!AdvanceImageCycle() && _imageLoop)
            {
                RestartImageCycle();
            }
            return;
        }

        if (CurrentImageFrame() is not null)
        {
            ArmImageDwell(asStill: LiveVideo.Visibility != Visibility.Visible);
        }
    }

    private void OnImageBgmFailed(int generation, string reason)
    {
        if (generation != _imageBgmGeneration)
        {
            return;
        }

        bool wasWaitingForMusic = WaitForSingleImageMusicEnd();
        _imageBgmFailed = true;
        _imageBgmReady = false;
        MfLog.Write("app: 图文 BGM 播放失败 " + reason);
        RefreshImageMusicPlaybackPolicy(rearmStatic: false);
        ResumeSingleImageAfterMusicUnavailable(wasWaitingForMusic);
    }

    /// <summary>
    /// 把这条的 BGM 放起来。同一地址不重开（翻页/换帖都走这里）；不在图文/文章模式、没有地址、
    /// 或已拆台就收摊。候场那条只装不上声——上台那一拍由 <see cref="Standby"/> 接上。
    /// </summary>
    private void ApplyImageMusic()
    {
        string url = Music ?? string.Empty;

        // 文章页的 ImageGallery 是收着的（台上只有阅读层），所以"在不在台上"要连 _articleMode 一起看。
        bool onStage = ImageGallery.Visibility == Visibility.Visible || _articleMode;
        if (_tornDown || !onStage || url.Length == 0)
        {
            bool wasWaitingForMusic = url.Length == 0 && WaitForSingleImageMusicEnd();
            MfLog.Write($"app: 图文/文章 BGM 不适用 torn={_tornDown} vis={ImageGallery.Visibility} article={_articleMode} len={url.Length}");
            StopImageMusic();
            ResumeSingleImageAfterMusicUnavailable(wasWaitingForMusic);
            return;
        }

        if (string.Equals(url, _bgmUrl, StringComparison.Ordinal)
            && string.Equals(Source ?? string.Empty, _bgmOwnerSource, StringComparison.Ordinal)
            && _bgmOwnerImagePostVersion == _imagePostVersion
            && _bgm.Source is not null)
        {
            RefreshImageMusicPlaybackPolicy(rearmStatic: false);
            return;
        }

        int generation = ++_imageBgmGeneration;
        _imageBgmReady = false;
        _imageBgmFailed = false;
        _imageBgmEnded = false;
        _bgmUrl = url;
        _bgmOwnerSource = Source ?? string.Empty;
        _bgmOwnerImagePostVersion = _imagePostVersion;
        AttachImageMusicEvents(generation);
        RefreshImageMusicPlaybackPolicy(rearmStatic: false);
        try
        {
            _bgm.Source = Windows.Media.Core.MediaSource.CreateFromUri(new Uri(url));
            // 图文/文章没有视频流，音频那一行得读这条独立 BGM 的 mp3 帧头
            StartMediaProbe(url, video: false);
            // 与 ApplyVolume 同一口径：该路百分比 × 总闸（总开关×总音量×视频副开关），候场一律静音。
            // 候场这一拍不要写 Volume=0：MediaPlayer 的音量会落到应用的音频会话组上，
            // 把前台 mpv 一起压成 0（2026-11-25 实测 session volume=0.00、实际无声）。
            if (!_standby)
            {
                _bgm.Volume = Math.Clamp(Volume, 0, 100) / 100.0 * AppSettings().VideoOutFactor;
                _bgm.Play();
            }

            MfLog.Write($"app: 图文/文章 BGM 起播 vol={_bgm.Volume:F2} standby={_standby} · {UrlStub(url)}");
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 图文 BGM 装载失败 " + ex.GetType().Name + " " + ex.Message);
            _bgmUrl = string.Empty;
            _imageBgmFailed = true;
            _imageBgmReady = false;
            _imageBgmGeneration++;
            DetachImageMusicEvents();
            RefreshImageMusicPlaybackPolicy(rearmStatic: true);
        }
    }

    /// <summary>收掉 BGM（切到视频、拆台、或者这条本来就没有音乐）。</summary>
    private void StopImageMusic()
    {
        // 这首歌的探测连同结果一起作废：换到视频条由 MediaOpened 另起一发
        CancelMediaProbe();
        _imageBgmGeneration++;
        DetachImageMusicEvents();
        _imageBgmReady = false;
        _imageBgmFailed = false;
        _imageBgmEnded = false;
        _bgmOwnerSource = string.Empty;
        _bgmOwnerImagePostVersion = -1;
        _bgm.IsLoopingEnabled = true;

        if (_bgmUrl.Length == 0 && _bgm.Source is null)
        {
            return;
        }

        string old = _bgmUrl;
        _bgmUrl = string.Empty;
        try
        {
            MfLog.Write("app: 图文 BGM 收掉 · " + UrlStub(old));
            _bgm.Pause();
            _bgm.Source = null;
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 图文 BGM 停播失败 " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>图文帖：把解析出的图 URL 列表经 WIC 解码后铺到图文层（WebP 用 BitmapImage 常见空白）。
    /// URL 形如 img~live~mp4 的是实况图（live_photo_type=1），解码后把实拍叠上，播一遍停一秒静态图再循环。</summary>
    private async void ShowImagePost(string[] entries)
    {
        // async void 里逃出来的异常会直接打到调度器上（abort、无托管栈可看）。
        // 这里兜住并记账，先让问题可见，再决定怎么修。
        try
        {
            await ShowImagePostCore(entries);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 图文帖装载异常 " + ex.GetType().Name + " · " + ex.Message + " · h=0x" + ex.HResult.ToString("X8"));
        }
    }

    private async Task ShowImagePostCore(string[] entries)
    {
        if (entries.Length == 0 || entries[0].Length == 0)
        {
            OnError("图文帖没有可用的图片地址");
            return;
        }

        // 这一帖自己的代次：解码是异步的，回来时舞台可能已经换成别的条了（见 _imagePostVersion）。
        int version = ++_imagePostVersion;

        // 图 URL 与实拍 URL 分开收：~live~ 右边是实拍 mp4，左边是静态图
        string[] images = new string[entries.Length];
        var lives = new string[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            int at = entries[i].IndexOf("~live~", StringComparison.Ordinal);
            if (at >= 0)
            {
                images[i] = entries[i][..at];
                lives[i] = entries[i][(at + "~live~".Length)..];
            }
            else
            {
                images[i] = entries[i];
                lives[i] = string.Empty;
            }
        }

        _liveUrls = lives;
        _imagePage = 0;
        _liveUrl = lives[0];
        _liveFill = lives[0].Length > 0 ? 0 : 1;   // 新的一帖：实况页从 0 起，静态页整段点亮

        StageError.Visibility = Visibility.Collapsed;
        SetLoading(false);
        ImageGallery.Visibility = Visibility.Visible;
        SetImageModeChrome(true);
        ApplyImageMusic();   // 图文帖的声轨：这条作品带的 BGM（Music 还没到齐也没关系，DP 到了会再叫一次）

        // 换一条图文：先把上一条的图和翻页动画清掉（位图在这里当场还账），
        // 别让上一帖停在第三张的状态带过来。
        CancelImageSlide();
        ClearImageFrames();
        _imageUrls = images;
        _imageFrameCount = images.Length;
        RefreshImageMusicPlaybackPolicy(rearmStatic: false);
        _imageFrames = new DecodedFrame?[images.Length];
        ApplyImagePager(0, _imageFrameCount);
        UpdateLiveVideo();

        int maxWidth = ImageMaxWidth();
        MfLog.Write($"app: 图文帖 · {images.Length} 张 · 解码窗口 3 · 显示宽 {maxWidth}");

        // 只解当前这一张。整组一次解完是 1080×1920×4×23 ≈ 190MB 的尖峰，
        // 而现在常驻的是"编码字节 + 三张位图"。
        DecodedFrame? first = await EnsureImageAsync(0, version, maxWidth);
        if (_tornDown || version != _imagePostVersion)
        {
            // 解到一半换了条：这一帖的图不只不用铺，也不能把图文层重新露出来（那会把新视频盖住）
            MfLog.Write("app: 图文帖解码回来已过时，丢弃（" + entries.Length + " 张）");
            return;
        }

        if (first is null)
        {
            OnError("图文帖的图全部取不下来");
            return;
        }

        ImageStill.Source = first.Source;
        ApplyImagePager(0, _imageFrameCount);
        UpdateLiveVideo();
        ArmImageDwell();   // 第一张：静态三秒、实况等播完

        // 预热下一张：翻页那一刻就不必再等网络 + 解码（失败也不影响）
        _ = PrefetchImageAsync(1, version, maxWidth);
    }

    /// <summary>当前页带实拍就铺上去（播一遍 → 静态图停一秒 → 再循环）；没有就收掉。</summary>
    private void UpdateLiveVideo()
    {
        string url = _imagePage < _liveUrls.Count ? _liveUrls[_imagePage] : string.Empty;
        if (url.Length == 0)
        {
            StopLiveVideo();
            return;
        }

        _liveProgress.Start();

        // 临时探针（查"动图播完不推进"）
        MfLog.Write($"app: 实况装载判定 同址={string.Equals(url, _liveUrl, StringComparison.Ordinal)} 有源={_liveCore?.Source is not null} 有播放器={_liveCore is not null} ver={_liveVersion}");

        // 同一页已经装好就只确保露出来，别重复拉流（滑动落页时常见）
        if (string.Equals(url, _liveUrl, StringComparison.Ordinal)
            && _liveCore?.Source is not null)
        {
            LiveVideo.Visibility = Visibility.Visible;
            return;
        }

        CancelLiveFade();
        _liveVersion++;
        DetachLivePlayer();
        _liveUrl = url;
        LiveVideo.Visibility = Visibility.Visible;
        _handoffStalled = false;

        // 新的一页实况：亮条从 0 起，别把上一页的进度带过来
        _liveFill = 0;
        RefreshImageProgressFill();
        LayoutLiveVideo();   // 上一片的尺寸不作数：先退回铺满，等这一片开出来再收
        _ = LoadLiveAsync(url);
    }

    private async Task LoadLiveAsync(string url)
    {
        try
        {
            if (_tornDown || !string.Equals(_liveUrl, url, StringComparison.Ordinal))
            {
                return;
            }

            // 实况也走播放核门面：mpv 档从 LiveStageFrame 出画，MF 回退档才用元素自己那枚。
            StagePlayer core = EnsureLiveCore();
            bool mpv = core.Software;
            core.AttachAngleSink(mpv ? LiveStageFrame : null);
            core.Open(mpv ? null : Windows.Media.Core.MediaSource.CreateFromUri(new Uri(url)), url);
            core.Play();
        }
        catch (Exception ex)
        {
            // 实拍取失败：盖回静态图，别打断看图
            MfLog.Write("app: 图文实况装载失败 " + ex.GetType().Name + " " + ex.Message);
            _liveCore?.Close();
            LiveVideo.Visibility = Visibility.Collapsed;
            _liveProgress.Stop();
            _liveFill = 1;   // 这一段按静态算：当前段整段点亮
            RefreshImageProgressFill();

            // 这张就当静态的算（播完推进这条链断了，改由三秒表接上）。
            // 还在这一页才起表：已经翻走的话地址早就换/清了，别去动新那一页的计时。
            if (string.Equals(url, _liveUrl, StringComparison.Ordinal)
                && string.Equals(_liveUrl, LiveUrlOf(_imagePage), StringComparison.Ordinal))
            {
                ArmImageDwell(asStill: true);
            }
        }
    }

    /// <summary>实拍播到尾：尾帧保持不透明，静态图从上层渐显盖上去，停一秒，再往后切。</summary>
    private void OnLiveEnded()
    {
        // 版次在事件这一下就取走：排到 UI 线程之前要是已经翻页，这一发尾帧就作废。
        int version = _liveVersion;
        string url = _liveUrl;

        // 临时探针（查"动图播完不推进"）：这一发到底有没有来
        MfLog.Write($"app: 实况到尾 · {_liveCore?.PlaybackSession.PlaybackState} · {_liveCore?.PlaybackSession.Position.TotalSeconds:F2}s");

        DispatcherQueue.TryEnqueue(async () =>
        {
            bool Stale() => _tornDown || version != _liveVersion
                || !string.Equals(url, _liveUrl, StringComparison.Ordinal);

            if (Stale())
            {
                // 临时探针
                MfLog.Write($"app: 实况收尾作废(1) torn={_tornDown} ver={version}/{_liveVersion} url={string.Equals(url, _liveUrl, StringComparison.Ordinal)}");
                return;
            }

            // 尾帧不动，把同一页的静态图从上层渐显盖上去；盖满后再让静态图完整停一秒
            _liveFill = 1;   // 播到尾：亮条满格（最后一拍可能停在 99.x%）
            RefreshImageProgressFill();
            CancelLiveFade();
            if (CurrentImageFrame() is { } still)
            {
                LiveStill.Source = still;
                LiveStill.Opacity = 0;
                LiveStill.Visibility = Visibility.Visible;
                await FadeLiveStillInAsync();
                if (Stale())
                {
                    // 临时探针
                    MfLog.Write($"app: 实况收尾作废(2) torn={_tornDown} ver={version}/{_liveVersion} url={string.Equals(url, _liveUrl, StringComparison.Ordinal)}");
                    return;
                }
            }

            LiveVideo.Visibility = Visibility.Collapsed;
            await Task.Delay(1000);
            if (Stale())
            {
                // 临时探针
                MfLog.Write($"app: 实况收尾作废(3) torn={_tornDown} ver={version}/{_liveVersion} url={string.Equals(url, _liveUrl, StringComparison.Ordinal)}");
                return;
            }

            CancelLiveFade();

            // 临时探针：结算那一刻的四个开关与页位
            MfLog.Write($"app: 实况到尾结算 自动={_imageAutoAdvance} 循环={_imageLoop} 连播={_autoPlay} page={_imagePage} count={ImageCount()} standby={_standby} 图列={ImageGallery.Visibility}");

            // 「自动播放」关掉：不往下一张/下一条走。循环开着就只把这一张的实况重放一遍
            // （两个开关各管各的：一个管"往下走"，一个管"播完再来一遍"）
            if (!_imageAutoAdvance)
            {
                if (_imageLoop)
                {
                    ReplayLiveClip();
                }

                return;
            }

            if (WaitForSingleImageMusicEnd())
            {
                MfLog.Write("app: 单张实况结束，等待 BGM 曲终再交接");
                return;
            }

            // 图文自动切换：播完这一张（含上面那一秒静态图）就该往后推。
            // 推不动（就一张、末张且循环关、或者幕外候场那页）就看循环开关——
            // 循环关就停在末张，循环开着才回零再放一遍。
            if (CanAutoAdvance() && AdvanceImageCycle())
            {
                return;
            }

            if (!_imageLoop)
            {
                return;
            }

            ReplayLiveClip();
        });
    }

    /// <summary>
    /// 实拍开出来了：确认它真的在放。MediaPlayerElement 的 Source 是经元素转给内部播放器的，
    /// 设完源立刻 Play() 那一发偶尔会赶在源真正落地之前——结果停在第一帧不动。
    /// 这里在 MediaOpened 再兜一次；已经过了当前页/换了条的一律不管。
    /// </summary>
    private void OnLiveOpened() => _ui.TryEnqueue(() =>
    {
        if (_tornDown || _liveCore is not { } core
            || !string.Equals(_liveUrl, LiveUrlOf(_imagePage), StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            MfLog.Write($"app: 实况开出来了 · {core.PlaybackSession.PlaybackState} · 时长 {core.PlaybackSession.NaturalDuration.TotalSeconds:F2}s · 循环=false");   // 后半截是临时探针
            LayoutLiveVideo();   // 自然尺寸这一拍才有了：把元素缩到画面大小，画面外不再补黑
            if (core.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
            {
                LiveVideo.Visibility = Visibility.Visible;
                core.Play();
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 实况起播失败 " + ex.GetType().Name + " " + ex.Message);
        }
    });

    /// <summary>
    /// 实拍播不出来（媒体开出来才失败的：403、断流）：收掉覆盖层露出静态图，
    /// 这一张当静态的算——不然"播完推进"那条链断了，这张会一直卡着。
    /// </summary>
    private void OnLiveFailed(string detail) => _ui.TryEnqueue(() =>
    {
        if (_tornDown)
        {
            return;
        }

        MfLog.Write("app: 图文实况播放失败 " + detail);
        LiveVideo.Visibility = Visibility.Collapsed;
        _liveProgress.Stop();
        _liveFill = 1;   // 这一段按静态算：当前段整段点亮
        RefreshImageProgressFill();
        ArmImageDwell(asStill: true);
    });

    /// <summary>当前图文页已解码好的静态图（渐显用）；还没解好就没有介质，直接回落硬切。</summary>
    private ImageSource? CurrentImageFrame()
    {
        if (_imagePage < 0 || _imagePage >= _imageFrames.Length)
        {
            return null;
        }

        return _imageFrames[_imagePage]?.Source;
    }

    /// <summary>尾帧 → 静态图的过渡：尾帧不动，静态图从 0 渐显到 1 盖上去。</summary>
    private async Task FadeLiveStillInAsync()
    {
        try
        {
            var fade = new Storyboard();
            var anim = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(LiveFadeMilliseconds)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(anim, LiveStill);
            Storyboard.SetTargetProperty(anim, "Opacity");
            fade.Children.Add(anim);

            _liveFade = fade;
            fade.Begin();
        }
        catch (Exception ex)
        {
            // 动画起不来就直接盖满，别停在半透明
            MfLog.Write("app: 图文实况渐显失败 " + ex.GetType().Name + " " + ex.Message);
            _liveFade = null;
            LiveStill.Opacity = 1;
            return;
        }

        await Task.Delay(LiveFadeMilliseconds);
    }

    /// <summary>停掉渐显并收起介质层（下一轮从 0 重新盖）。</summary>
    private void CancelLiveFade()
    {
        if (_liveFade is { } fade)
        {
            _liveFade = null;
            fade.Stop();
        }

        LiveStill.Opacity = 0;
        LiveStill.Visibility = Visibility.Collapsed;
        LiveStill.Source = null;
    }

    /// <summary>把实况播放核停下来（事件订阅常驻，错位由版本号/地址作废）。</summary>
    private void DetachLivePlayer()
    {
        if (_liveCore is not { } core)
        {
            return;
        }

        try
        {
            core.Pause();
            core.Close();
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 图文实况停播失败 " + ex.GetType().Name + " " + ex.Message);
        }

        // 实况核是一条独立 mpv 会话：停完就还回去，别让它一直挂在页面里占解码资源。
        // 下一条实况再出现时 EnsureLiveCore 会按需重开。
        try
        {
            // MediaPlayerElement 上还挂着 core.Mf（EnsureLiveCore 里 SetMediaPlayer 挂的）。
            // 官方口径：SetMediaPlayer 挂上去的 MediaPlayer 由调用方负责关，但必须先
            // SetMediaPlayer(null) 从元素上摘下来；元素还拿着已 Dispose 的 MediaPlayer 时，
            // XAML 下一拍访问它就会抛 E_ABORT（0xC000027B 存根异常把进程带走）。
            try
            {
                LiveVideo.SetMediaPlayer(null!);
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 图文实况摘挂播放器失败 " + ex.GetType().Name + " " + ex.Message);
            }

            core.Dispose();
            _liveCore = null;
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 图文实况会话释放失败 " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>
    /// 实况播放核按需建一枚：mpv 是默认档，画面从 <c>LiveStageFrame</c> 出；
    /// MF 只作回退（元素自己的播放器）。
    /// </summary>
    private StagePlayer EnsureLiveCore()
    {
        if (_liveCore is { } existing)
        {
            return existing;
        }

        StagePlayer core = new(DispatcherQueue);
        LiveVideo.SetMediaPlayer(core.Mf);
        core.SetMode(!AppSettings().UseHardwareDecoding);
        core.SetLoop(false);
        core.Volume = 0;   // 实拍动态不出声，整帖只有上面那首 BGM
        core.Opened += OnLiveOpened;
        core.Ended += OnLiveEnded;
        core.Failed += OnLiveFailed;
        _liveCore = core;
        MfLog.Write("app: 实况播放核 → " + core.Backend);
        return core;
    }

    /// <summary>整块收起实况视频（回到图文帖静态图）。</summary>
    private void StopLiveVideo()
    {
        // 临时探针（查"动图播完不推进"）：谁在收实况
        if (_liveUrl.Length > 0)
        {
            MfLog.Write($"app: 收实况 · 在放={_liveCore?.PlaybackSession.PlaybackState}");
        }

        _liveProgress.Stop();
        _liveSeeking = false;   // 拖到一半翻页/拆台：手指那一路就此作废
        _liveVersion++;
        _liveUrl = string.Empty;
        CancelLiveFade();
        DetachLivePlayer();
        LiveVideo.Visibility = Visibility.Collapsed;
    }
}
