
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;
using Windows.UI.Text;

namespace WinDouYin.Controls;

/// <summary>
/// 长文阅读器：把 <c>article_info.article_content.markdown</c> 排成"栏头 + 署名 + 正文流"。
///
/// 正文整篇只有一枚 <see cref="RichTextBlock"/>：
///   · 它是 WinUI 里唯一带"段落流"的只读控件——多段、段距、内联图（<see cref="InlineUIContainer"/>）、
///     跨段选中都是原生能力；换成"一段一个 TextBlock"就退化成只能逐段选中，段距也得自己拿 Margin 硬凑。
///   · 内联图按 markdown 尾巴上的 width/height 先算好显示尺寸，再交给容器；不靠 MaxHeight 裁，
///     竖图也不会被切成半截。
///   · 小节号、图注各走一套段落样式，和正文同一棵树，滚动/选中是一条连续的流。
///
/// 底色是实色：原来的半透明底会把舞台的模糊封面透上来，长文读到一半背景在动，观感很差。
/// </summary>
public sealed partial class ArticleReader : ContentControl
{
    /// <summary>正文栏宽：中文一行 38~42 字最舒服，720 对应 17px 字号约 42 字。</summary>
    private const double MaxColumnWidth = 720;

    /// <summary>窄窗时的左右留白；宽窗由 <see cref="MaxColumnWidth"/> 居中接管。</summary>
    private const double Gutter = 40;

    /// <summary>单张图的显示高度上限：竖屏长截图按这个收，免得一张图占满三屏。</summary>
    private const double MaxImageHeight = 640;

    /// <summary>
    /// 右侧竖排（头像/点赞/评论/收藏/转发）钉在舞台右缘 72 宽的位置上，阅读层是铺满整舞台的，
    /// 所以正文与滚动条都要从这一条里退出来：滚动条正好落在竖排左边，字也不钻到按钮底下。
    /// 72 与 MfStageControl.xaml 里 RightRail 那一列同口径。
    /// </summary>
    private const double RailInset = 72;

    /// <summary>
    /// 阅读层不铺底色：与视频页同一口径——让窗口那层 DesktopAcrylic 透上来，正文直接浮在页面上，
    /// 不再是一块压在底下的深色板。这一枚全透明画刷只用来吃命中（没背景的 Grid 收不到滚轮与拖动）。
    /// </summary>
    private static readonly SolidColorBrush TransparentBrush = new(Color.FromArgb(0x00, 0x00, 0x00, 0x00));

    private static readonly SolidColorBrush TitleBrush = new(Color.FromArgb(0xFF, 0xF2, 0xF2, 0xF4));
    private static readonly SolidColorBrush BodyBrush = new(Color.FromArgb(0xFF, 0xE4, 0xE4, 0xEA));
    private static readonly SolidColorBrush MetaBrush = new(Color.FromArgb(0xFF, 0xA2, 0xA2, 0xAA));
    private static readonly SolidColorBrush CaptionBrush = new(Color.FromArgb(0xFF, 0x9C, 0x9C, 0xA4));

    /// <summary>分隔线用半透明白：底下是亚克力（颜色随壁纸走），写死深灰会看不见。</summary>
    private static readonly SolidColorBrush RuleBrush = new(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush PlateBrush = new(Color.FromArgb(0xFF, 0x16, 0x16, 0x1B));
    /// <summary>抖音红：只给"来源"那一行小标用，正文不吃它。</summary>
    private static readonly SolidColorBrush BrandBrush = new(Color.FromArgb(0xFF, 0xFE, 0x2C, 0x55));

    private readonly ScrollViewer _scroll;
    private readonly StackPanel _column;
    private readonly TextBlock _source;
    private readonly TextBlock _title;
    private readonly TextBlock _meta;
    private readonly Border _rule;
    private readonly RichTextBlock _body;

    private string _titleText = string.Empty;
    private string _sourceText = string.Empty;
    private string _metaText = string.Empty;
    private string _markdown = string.Empty;
    private double _contentWidth;

    public ArticleReader()
    {
        _source = new TextBlock
        {
            FontSize = 12,
            CharacterSpacing = 120,
            Foreground = BrandBrush,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };

        _title = new TextBlock
        {
            FontSize = 30,
            FontWeight = FontWeights.SemiBold,
            LineHeight = 44,
            Foreground = TitleBrush,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Margin = new Thickness(0, 12, 0, 0),
        };

        _meta = new TextBlock
        {
            FontSize = 13,
            LineHeight = 20,
            Foreground = MetaBrush,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Margin = new Thickness(0, 14, 0, 0),
        };

        _rule = new Border
        {
            Height = 1,
            Background = RuleBrush,
            Margin = new Thickness(0, 26, 0, 30),
        };

        _body = new RichTextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Foreground = BodyBrush,
            SelectionHighlightColor = new SolidColorBrush(Color.FromArgb(0x66, 0xFE, 0x2C, 0x55)),
        };

        _column = new StackPanel
        {
            MaxWidth = MaxColumnWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 46, 0, 120),
        };
        _column.Children.Add(_source);
        _column.Children.Add(_title);
        _column.Children.Add(_meta);
        _column.Children.Add(_rule);
        _column.Children.Add(_body);

        _scroll = new ScrollViewer
        {
            Content = _column,
            // 底色也要给：阅读层不铺底之后，ScrollViewer 自己没背景就收不到滚轮
            // （模板根是 Background={TemplateBinding}，null 不参与命中）。
            Background = TransparentBrush,
            Padding = new Thickness(Gutter, 0, Gutter, 0),
            Margin = new Thickness(0, 0, RailInset, 0),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Auto,
        };

        var host = new Grid { Background = TransparentBrush };
        host.Children.Add(_scroll);

        Content = host;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;

        SizeChanged += OnSizeChanged;
    }

    /// <summary>换一篇：整块重建。标题/来源/署名在卡片上，正文在 markdown 里，两边分开传。</summary>
    public void Render(string title, string source, string meta, string markdown)
    {
        _titleText = title ?? string.Empty;
        _sourceText = source ?? string.Empty;
        _metaText = meta ?? string.Empty;
        _markdown = markdown ?? string.Empty;

        Build();
        _scroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    /// <summary>换回视频/图文：正文与图一起放掉，别挂在树上等 GC。</summary>
    public void Clear()
    {
        _titleText = _sourceText = _metaText = _markdown = string.Empty;
        _body.Blocks.Clear();
        _scroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void Build()
    {
        _contentWidth = MeasureContentWidth();

        _source.Text = _sourceText;
        _source.Visibility = _sourceText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        _title.Text = _titleText;
        _title.Visibility = _titleText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        _meta.Text = _metaText;
        _meta.Visibility = _metaText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        _rule.Visibility = _titleText.Length > 0 || _metaText.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        _body.Blocks.Clear();

        if (_markdown.Length == 0)
        {
            // 列表流里的卡只有标题（article_info 只在详情报文里），别装作有正文
            _body.Blocks.Add(new Paragraph
            {
                FontSize = 15,
                LineHeight = 26,
                Foreground = MetaBrush,
                Inlines =
                {
                    new Run { Text = "这条只带了标题，正文没有随报文返回。" },
                },
            });

            return;
        }

        foreach (ArticleMarkdown.Block block in ArticleMarkdown.Parse(_markdown))
        {
            Paragraph paragraph = block.Kind switch
            {
                ArticleMarkdown.BlockKind.Section => SectionRule(block.Text),
                ArticleMarkdown.BlockKind.Image when block.Url.Length > 0 => Figure(block),
                ArticleMarkdown.BlockKind.Caption => Caption(block.Runs),
                _ => TextParagraph(block.Runs),
            };

            _body.Blocks.Add(paragraph);
        }
    }

    private static Paragraph TextParagraph(IReadOnlyList<ArticleMarkdown.Run> runs)
    {
        var paragraph = new Paragraph
        {
            FontSize = 17,
            LineHeight = 34,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Margin = new Thickness(0, 0, 0, 22),
        };

        AddRuns(paragraph, runs, FontWeights.Normal);
        return paragraph;
    }

    private static Paragraph Caption(IReadOnlyList<ArticleMarkdown.Run> runs)
    {
        var paragraph = new Paragraph
        {
            FontSize = 13,
            LineHeight = 21,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Foreground = CaptionBrush,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 0, 0, 30),
        };

        AddRuns(paragraph, runs, FontWeights.Normal);
        return paragraph;
    }

    /// <summary>
    /// 小节号画成"横线 — 两位数 — 横线"：数字坐在两截线中间的缺口里，不垫底片。
    /// 原来数字底下压着一块与阅读区同色的方片来挡线，阅读层改成透出亚克力之后，那块方片会显形。
    /// </summary>
    private Paragraph SectionRule(string number)
    {
        var grid = new Grid
        {
            Width = _contentWidth,
            Height = 40,
            ColumnSpacing = 16,
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Border left = Line();
        Border right = Line();
        Grid.SetColumn(right, 2);
        grid.Children.Add(left);
        grid.Children.Add(right);

        var label = new TextBlock
        {
            Text = number.PadLeft(2, '0'),
            FontSize = 12,
            CharacterSpacing = 240,
            Foreground = MetaBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);

        var paragraph = new Paragraph { Margin = new Thickness(0, 20, 0, 22) };
        paragraph.Inlines.Add(new InlineUIContainer { Child = grid });
        return paragraph;

        static Border Line() => new()
        {
            Height = 1,
            Background = RuleBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private Paragraph Figure(ArticleMarkdown.Block block)
    {
        double width = _contentWidth;
        double height = double.NaN;

        if (block.Width > 0 && block.Height > 0)
        {
            // 只在"原图比栏宽"时缩放；小图保持原始大小，别把 448 宽的图拉成 720 糊一片。
            width = Math.Min(block.Width, _contentWidth);
            height = width * block.Height / block.Width;

            if (height > MaxImageHeight)
            {
                height = MaxImageHeight;
                width = height * block.Width / block.Height;
            }
        }

        var image = new Image
        {
            Width = width,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        if (!double.IsNaN(height))
        {
            image.Height = height;
        }

        try
        {
            image.Source = new BitmapImage(new Uri(block.Url));
        }
        catch (UriFormatException)
        {
            // 地址坏了就当这张图不存在，正文继续往下排（签名过期是常态，别把整篇卡在这儿）
        }

        var plate = new Border
        {
            Width = width,
            HorizontalAlignment = HorizontalAlignment.Center,
            CornerRadius = new CornerRadius(10),
            Background = PlateBrush,
            Child = image,
        };

        if (!double.IsNaN(height))
        {
            plate.Height = height;
        }

        // 图挂了就把整个占位收掉，别留一块空底板把版面顶出个洞
        image.ImageFailed += (_, _) => plate.Visibility = Visibility.Collapsed;

        var paragraph = new Paragraph
        {
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 8, 0, 10),
        };
        paragraph.Inlines.Add(new InlineUIContainer { Child = plate });
        return paragraph;
    }

    private static void AddRuns(Paragraph paragraph, IReadOnlyList<ArticleMarkdown.Run> runs, FontWeight normal)
    {
        foreach (ArticleMarkdown.Run item in runs)
        {
            var run = new Run { Text = item.Text, FontWeight = item.Bold ? FontWeights.SemiBold : normal };
            if (item.Bold)
            {
                run.Foreground = TitleBrush;
            }

            paragraph.Inlines.Add(run);
        }
    }

    /// <summary>正文实际可用宽度：舞台宽减掉右侧竖排那一条，再减左右留白，最后被栏宽上限压一道。</summary>
    private double MeasureContentWidth()
    {
        double available = ActualWidth - RailInset;
        if (available <= 0)
        {
            available = MaxColumnWidth + (Gutter * 2);
        }

        return Math.Min(MaxColumnWidth, Math.Max(240, available - (Gutter * 2)));
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_markdown.Length == 0 && _titleText.Length == 0)
        {
            return;
        }

        double width = Math.Min(MaxColumnWidth, Math.Max(240, e.NewSize.Width - RailInset - (Gutter * 2)));
        if (Math.Abs(width - _contentWidth) < 24)
        {
            return;
        }

        // 窗口拉宽/收窄后图的显示尺寸要重算；重建会丢掉滚动位置，先记下来再还回去
        double offset = _scroll.VerticalOffset;
        Build();
        _scroll.ChangeView(null, offset, null, disableAnimation: true);
    }
}
