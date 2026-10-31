using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using WinDouYin.Controls;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 悬停满 1 秒浮起来的那一枚详情卡（AI 抖音页）。形状照精选页那枚浮卡：
/// 浮层背景板 + 两层底（常态层 + 悬停高亮层）+ 封面格里注一台播放器 + 底下一条可拖的进度标尺。
///
/// 为什么在 AiTurnView 造而不在页面造：字号、行高、卡片样式那套账住在本控件的 Resources 里，页面拿不到；
/// 更关键的是浮层第一帧要逐像素压在卡面上——封面多宽、标题当下占多高，都得从被悬停那枚卡身上现量，
/// 让造卡面这只手顺手把浮层照同一份尺寸摆出来，比两边各抄一份数字可靠。
/// 摆位、动画、起播与收手都在页面那一层（见 AiPage.Grow.cs），那边按名字取这几件：
/// GrowCover / GrowTitle / GrowVideoHost / GrowRestFill / GrowHighlight / GrowSeekHost / GrowSeekBar。
/// </summary>
public sealed partial class AiTurnView
{
    /// <summary>浮卡外层圆角与描边环：与 <c>AiVideoCardStyle</c> 同一档（10 / 1px），第一帧才对得上。</summary>
    private const double GrowCornerRadius = 10;

    /// <summary>卡面那圈内缩（样式 Padding=8 + 描边 1）：浮层外层宽 = 封面宽 + 这一圈 × 2。</summary>
    private const double GrowChromeWidth = 18;

    /// <summary>封面格量不到尺寸时的兜底（与 <see cref="BuildVideoCard"/> 里那枚固定值同一档）。</summary>
    private const double FallbackCoverWidth = 184;

    /// <summary>浮卡标题最多摊到五行（2026-10-26 钉的数），再长就省略号收口。
    /// 页面上"整条标题铺开要多高"是现量这块的 DesiredSize，限行一钉，展开那截的高度、整张盒子与平移量跟着一起收。</summary>
    private const int GrowTitleMaxLines = 5;

    /// <summary>
    /// 造一枚浮卡，返回它的根。<paramref name="card"/> 是被悬停的那枚固态卡：浮层的宽度按它的封面现量，
    /// 标题那一截收多高、铺多开由页面按 <c>AiCardTitle</c> 与 <c>GrowTitle</c> 现量（见 AiPage.Grow.cs）。
    /// </summary>
    private Grid BuildGrowSurface(AiTurnVideo video, FrameworkElement card)
    {
        double coverWidth = HoverGrowKit.FindByName(card, "AiCardCover")?.ActualWidth is > 0 and double w
            ? w
            : FallbackCoverWidth;

        // 先缩放再平移（子项按顺序作用，原点对整组生效）：平移那一路只在"这张卡被内容区某条边切掉"时用，
        // 展开到位后整张浮层按 X/Y 挪进可见区，收起回 0（Canvas.Left/Top 永远等于卡面格子）。
        var root = new Grid
        {
            Width = coverWidth + GrowChromeWidth,
            RenderTransform = new TransformGroup
            {
                Children =
                {
                    new ScaleTransform { ScaleX = 1, ScaleY = 1 },
                    new TranslateTransform(),
                },
            },
            RenderTransformOrigin = new Point(0.5, 0.5),
            Visibility = Visibility.Collapsed,
        };

        // 浮层背景板：常态层与高亮层那两支画刷都带透明度，不垫一层就会透出底下的对话文字。
        // 取系统给浮层自己用的那支底（FlyoutPresenterBackground 就指向它），不自己调色。
        root.Children.Add(new Border
        {
            Background = Res("AcrylicInAppFillColorDefaultBrush"),
            CornerRadius = new CornerRadius(GrowCornerRadius),
        });

        root.Children.Add(new Border
        {
            Name = "GrowRestFill",
            Background = Res("CardBackgroundFillColorSecondaryBrush"),
            BorderBrush = Res("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(GrowCornerRadius),
            Opacity = 0,
            IsHitTestVisible = false,
        });

        root.Children.Add(new Border
        {
            Name = "GrowHighlight",
            Background = Res("ButtonBackgroundPointerOver"),
            BorderBrush = Res("ButtonBorderBrushPointerOver"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(GrowCornerRadius),
            IsHitTestVisible = false,
        });

        var body = new Border
        {
            Margin = new Thickness(1),
            Padding = new Thickness(8),
            CornerRadius = new CornerRadius(GrowCornerRadius),
        };
        root.Children.Add(body);

        var stack = new StackPanel { Width = coverWidth };
        body.Child = stack;

        var cover = new Border
        {
            Name = "GrowCover",
            Height = 104,
            CornerRadius = new CornerRadius(8),
            Background = Res("ControlFillColorSecondaryBrush"),
        };
        stack.Children.Add(cover);

        var coverGrid = new Grid();
        cover.Child = coverGrid;

        if (video.Cover is not null)
        {
            coverGrid.Children.Add(new Image { Source = video.Cover, Stretch = Stretch.UniformToFill });
        }

        // 播放器由页面注进来（全页只有一枚，浮起时搬进这一格，关闭/换卡收源）：
        // 不吃命中测试，滚轮转对话、移出收层、点卡进播放页这条链才不被它截断
        coverGrid.Children.Add(new ContentPresenter
        {
            Name = "GrowVideoHost",
            IsHitTestVisible = false,
        });

        var seekBar = new ProgressBar
        {
            Name = "GrowSeekBar",
            Height = 2,
            Minimum = 0,
            Maximum = 1,
            VerticalAlignment = VerticalAlignment.Bottom,

            // 与精选页同一档：底色是那条淡轨道，走过的一截用强调色。
            // 之前拿 ControlStrongFillColorDefault 当前景，压在下半截常是暗色的画面上基本看不见。
            Background = Res("ControlStrongStrokeColorDefaultBrush"),
            Foreground = Res("AccentFillColorDefaultBrush"),
            IsHitTestVisible = false,   // 指针归那 14px 的宿主管，条子本身不接客
        };
        var seekHost = new Grid
        {
            Name = "GrowSeekHost",
            Height = 14,
            VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = Visibility.Collapsed,

            // 这 14px 要吃指针（按下即定位、按住跟手），没色就命中不到
            Background = new SolidColorBrush(Colors.Transparent),
        };
        seekHost.Children.Add(seekBar);
        coverGrid.Children.Add(seekHost);

        // 拖动时跟着指针走的时长提示（点/拖才出现，松手即收）：系统 ToolTip 那套底色与描边
        var tipText = new TextBlock
        {
            Name = "GrowSeekTipText",
            Foreground = Res("TextFillColorPrimaryBrush"),
        };
        if (Application.Current.Resources.TryGetValue("CaptionTextBlockStyle", out object? caption) &&
            caption is Style captionStyle)
        {
            tipText.Style = captionStyle;
        }
        else
        {
            tipText.FontSize = 12;   // 应用字典里没这一档时的兜底，别拿默认 14 号字凑
        }

        var seekTip = new Border
        {
            Name = "GrowSeekTip",
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 20),
            Padding = new Thickness(6, 2, 6, 2),
            Background = Res("SolidBackgroundFillColorBaseBrush"),
            BorderBrush = Res("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = (Application.Current.Resources["ControlCornerRadius"] as CornerRadius?)
                ?? new CornerRadius(4),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            RenderTransform = new TranslateTransform(),
            Child = tipText,
        };
        coverGrid.Children.Add(seekTip);

        var title = new TextBlock
        {
            Name = "GrowTitle",
            FontSize = 13,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = GrowTitleMaxLines,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true,
            Foreground = Res("TextFillColorPrimaryBrush"),
            Margin = new Thickness(0, 8, 0, 0),
            Width = coverWidth,
            VerticalAlignment = VerticalAlignment.Top,
        };

        // 与卡面那一排涂的是同一处：浮层是从卡面长出来的，两边字色对不上会露馅。
        // 卡面造的时候记下了"这一截标题从第几处起数"，这里把当下的序号换算到这一截里
        ReadMark();
        int active = _videoTitleStart.TryGetValue(video, out int start) ? _markActive - start : -1;
        HighlightText.PaintOne(title, video.Title, _markWord, active);
        stack.Children.Add(title);
        stack.Children.Add(BuildCardMeta(video));

        return root;
    }

    /// <summary>作者行（头像 + 昵称 + 点赞）：卡面与浮层共用这一份构造，两处的字与距才不会走岔。</summary>
    private FrameworkElement BuildCardMeta(AiTurnVideo video)
    {
        var meta = new Grid { Margin = new Thickness(0, 6, 0, 0), ColumnSpacing = 6 };
        meta.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        meta.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        meta.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var avatarHost = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(8),
            Background = Res("ControlFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (video.Avatar is not null)
        {
            avatarHost.Child = new Image { Source = video.Avatar, Stretch = Stretch.UniformToFill };
        }

        Grid.SetColumn(avatarHost, 0);
        meta.Children.Add(avatarHost);

        var author = new TextBlock
        {
            Text = video.Author,
            Style = (Style)Resources["AiMetaStyle"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(author, 1);
        meta.Children.Add(author);

        var likes = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = video.DiggVisibility,
        };
        likes.Children.Add(new FontIcon
        {
            Glyph = "\uE8E1",
            FontSize = 10,
            Foreground = Res("TextFillColorSecondaryBrush"),
        });
        likes.Children.Add(new TextBlock { Text = video.DiggText, Style = (Style)Resources["AiMetaStyle"] });
        Grid.SetColumn(likes, 2);
        meta.Children.Add(likes);

        return meta;
    }
}
