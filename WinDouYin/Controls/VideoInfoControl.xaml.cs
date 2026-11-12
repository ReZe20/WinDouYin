
using WinDouYin.Contracts;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI;

namespace WinDouYin.Controls;

/// <summary>
/// 信息区浮层（画面左下）：作者行 @昵称 · 相对时间，下面是描述，#话题在本地解析成黄字加粗。
/// 只吃展示数据：作者昵称、预格式化好的时间文本、描述原文。
/// </summary>
public sealed partial class VideoInfoControl : UserControl
{
    // 官方取样：正文纯白；时间与"·"约九成白（叠在模糊底上实测 241/255）；话题 (250,206,21)
    private static readonly SolidColorBrush NameBrush = new(Color.FromArgb(255, 255, 255, 255));
    private static readonly SolidColorBrush DimBrush = new(Color.FromArgb(230, 255, 255, 255));
    private static readonly SolidColorBrush TagBrush = new(Color.FromArgb(255, 250, 206, 21));

    // 行宽/字号跟 XAML 里的 MaxWidth=300、作者行两档字号保持一致，量宽用的探针也必须同字体
    private const double InfoMaxWidth = 300;
    private const double NameFontSize = 18;
    private const double TimeFontSize = 12;
    private const string Separator = "  ·  ";

    // “图文”胶囊：字号与 XAML 一致；宽度 = 左间距 8 + 左右内边距 12 + 左右边框 2
    private const double BadgeFontSize = 11;
    private const double BadgeChromeWidth = 22;
    private const string BadgeText = "图文";

    // 图文切换两颗 22px 按钮 + 2px 间距 + 6px 左距（见 XAML）
    private const double ImageNavWidth = 52;

    // 标题收起档：与 XAML 里的 MaxLines 同一个数（正文 14 / 行高 22.4）
    private const int DescCollapsedMaxLines = 3;

    // 标题展开档的限高：六行（正文行高 22.4 × 6）再加正文顶上那 4。再长就在这块里滚，不让信息区无限往上长
    private const double DescExpandedMaxHeight = 22.4 * 6 + 4;

    // 展开键 22 + 4 间隙：只在标题真被裁时才从行宽里让出来
    private const double DescKeyGutter = 26;

    // 标题与上面那行（朋友推荐/作者行）的间距，与 XAML 里的 Margin 顶边一致
    private const double DescTopMargin = 4;

    // 悬停背景板的淡变时长：规范那两条曲线的两档（进来"点到点"、退出"直接退出"）
    private const int BackdropInMilliseconds = 167;
    private const int BackdropOutMilliseconds = 250;

    private static readonly FontFamily YaHei = new("Microsoft YaHei");
    private static TextBlock? _probe;

    private bool _descExpanded;
    private bool _descOverflows;
    private bool _infoHovered;
    private string _descSeen = string.Empty;

    public static readonly DependencyProperty AuthorProperty = DependencyProperty.Register(
        nameof(Author),
        typeof(string),
        typeof(VideoInfoControl),
        new PropertyMetadata(string.Empty, OnDataChanged));

    public static readonly DependencyProperty TimeTextProperty = DependencyProperty.Register(
        nameof(TimeText),
        typeof(string),
        typeof(VideoInfoControl),
        new PropertyMetadata(string.Empty, OnDataChanged));

    public static readonly DependencyProperty DescProperty = DependencyProperty.Register(
        nameof(Desc),
        typeof(string),
        typeof(VideoInfoControl),
        new PropertyMetadata(string.Empty, OnDataChanged));

    public static readonly DependencyProperty FriendRecommenderProperty = DependencyProperty.Register(
        nameof(FriendRecommender),
        typeof(string),
        typeof(VideoInfoControl),
        new PropertyMetadata(string.Empty, OnDataChanged));

    public static readonly DependencyProperty IsImagePostProperty = DependencyProperty.Register(
        nameof(IsImagePost),
        typeof(bool),
        typeof(VideoInfoControl),
        new PropertyMetadata(false, OnDataChanged));

    public static readonly DependencyProperty ImageCountProperty = DependencyProperty.Register(
        nameof(ImageCount),
        typeof(int),
        typeof(VideoInfoControl),
        new PropertyMetadata(0, OnDataChanged));

    public static readonly DependencyProperty ImagePageProperty = DependencyProperty.Register(
        nameof(ImagePage),
        typeof(int),
        typeof(VideoInfoControl),
        new PropertyMetadata(0, OnDataChanged));

    /// <summary>合集入口卡的标题（合集名）：空串 = 这条不在合集里，整卡不摆。</summary>
    public static readonly DependencyProperty MixTitleProperty = DependencyProperty.Register(
        nameof(MixTitle),
        typeof(string),
        typeof(VideoInfoControl),
        new PropertyMetadata(string.Empty, OnDataChanged));

    /// <summary>合集入口卡的副行（「第 5 集 / 共 177 集」）：空串时那一行不占位。</summary>
    public static readonly DependencyProperty MixProgressProperty = DependencyProperty.Register(
        nameof(MixProgress),
        typeof(string),
        typeof(VideoInfoControl),
        new PropertyMetadata(string.Empty, OnDataChanged));

    public VideoInfoControl()
    {
        InitializeComponent();
        AuthorLine.Foreground = NameBrush;
        TimeLine.Foreground = DimBrush;
        FriendLine.Foreground = DimBrush;

        // 收着的时候才关心"裁没裁"：溢出与否决定那枚展开键露不露
        DescBlock.IsTextTrimmedChanged += OnDescTextTrimmedChanged;

        // 预载的舞台可能先设数据、后进树：进树那一拍再确认一次（事件在那条路上不一定翻值）
        Loaded += (_, _) => SyncDescTrim();
        ApplyDescMode();
    }

    /// <summary>作者昵称，不含 @。</summary>
    public string? Author
    {
        get => (string?)GetValue(AuthorProperty);
        set => SetValue(AuthorProperty, value);
    }

    /// <summary>相对时间文本（"刚刚"/"3天前"…），空串则不显示"· 时间"段。</summary>
    public string? TimeText
    {
        get => (string?)GetValue(TimeTextProperty);
        set => SetValue(TimeTextProperty, value);
    }

    /// <summary>描述原文，#话题在本地解析。</summary>
    public string? Desc
    {
        get => (string?)GetValue(DescProperty);
        set => SetValue(DescProperty, value);
    }

    /// <summary>朋友推荐人（名字已排好；空串则不显示这一行）。</summary>
    public string? FriendRecommender
    {
        get => (string?)GetValue(FriendRecommenderProperty);
        set => SetValue(FriendRecommenderProperty, value);
    }

    /// <summary>这条是图文/动图帖：作者名右侧显示“图文”胶囊。</summary>
    public bool IsImagePost
    {
        get => (bool)GetValue(IsImagePostProperty);
        set => SetValue(IsImagePostProperty, value);
    }

    /// <summary>本图文帖的图片数（多图才在胶囊右边露切换按钮）。</summary>
    public int ImageCount
    {
        get => (int)GetValue(ImageCountProperty);
        set => SetValue(ImageCountProperty, value);
    }

    /// <summary>当前第几张（0 基）。</summary>
    public int ImagePage
    {
        get => (int)GetValue(ImagePageProperty);
        set => SetValue(ImagePageProperty, value);
    }

    /// <summary>点了上一张/下一张：方向 -1 / +1，交给舞台翻页。</summary>
    public event EventHandler<int>? ImageStepRequested;

    /// <summary>合集入口卡的标题（合集名）；空串 = 这条不在合集里，整卡不摆。</summary>
    public string? MixTitle
    {
        get => (string?)GetValue(MixTitleProperty);
        set => SetValue(MixTitleProperty, value);
    }

    /// <summary>合集入口卡的副行（「第 5 集 / 共 177 集」）；空串时那一行不占位。</summary>
    public string? MixProgress
    {
        get => (string?)GetValue(MixProgressProperty);
        set => SetValue(MixProgressProperty, value);
    }

    /// <summary>点了合集那张卡：交给宿主开合集（控件自己不导航，与作者头像、音频块同一个口径）。</summary>
    public event EventHandler? MixOpenRequested;

    private void OnMixInvoked(object? sender, EventArgs e) => MixOpenRequested?.Invoke(this, EventArgs.Empty);

    private void OnImagePrevClick(object sender, RoutedEventArgs e) => ImageStepRequested?.Invoke(this, -1);

    private void OnImageNextClick(object sender, RoutedEventArgs e) => ImageStepRequested?.Invoke(this, 1);

    /// <summary>鼠标进到整块信息区（作者行 + 标题）：亮背景板。滑走淡回去。
    /// 只认"从外面进来"和"从这一块出去"这两拍，账上一次——指针在块内从作者行挪到标题、或挪到展开键上，
    /// 不该重演一遍。</summary>
    private void OnInfoPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_infoHovered)
        {
            return;
        }

        _infoHovered = true;
        FadeInfoBackdrop(entering: true);
    }

    private void OnInfoPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_infoHovered)
        {
            return;
        }

        _infoHovered = false;
        FadeInfoBackdrop(entering: false);
    }

    /// <summary>
    /// 背景板那一发的淡变：Visibility 是二值的插不了值，所以打 <c>Opacity</c>（板子常驻、只是透明与否），
    /// 曲线与时长吃全站同一双手（<see cref="HoverGrowKit.Timeline"/>：进来 167ms 的"点到点"、出去 250ms 的"直接退出"）。
    /// </summary>
    private void FadeInfoBackdrop(bool entering)
    {
        Timeline fade = HoverGrowKit.Timeline(
            entering ? 0 : 1,
            entering ? 1 : 0,
            entering ? BackdropInMilliseconds : BackdropOutMilliseconds,
            0,
            entering);

        Storyboard.SetTarget(fade, InfoBackdrop);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var board = new Storyboard();
        board.Children.Add(fade);
        board.Begin();
    }

    /// <summary>标题那枚展开/收起键：只在右下角换箭头与文案，文字本身原地长高/收回。</summary>
    private void OnDescExpandClick(object sender, RoutedEventArgs e)
    {
        _descExpanded = !_descExpanded;
        ApplyDescMode();
    }

    /// <summary>
    /// 收起态排版完才知道这条要不要省略号：真被裁了才露展开键。
    /// 展开态不裁（这个值会翻成 false），此时别拿它把收起键收掉。
    /// </summary>
    private void OnDescTextTrimmedChanged(TextBlock sender, IsTextTrimmedChangedEventArgs args)
    {
        if (_descExpanded)
        {
            return;
        }

        ApplyDescTrim(sender.IsTextTrimmed);
    }

    /// <summary>
    /// 收起态先按原行宽排一次：不裁就一行宽都不让（标题折行与没有这枚键时一模一样）；
    /// 真裁了才把右边 <see cref="DescKeyGutter"/> 让出来，省略号跟着挪到键的前面。
    /// 新标题/换台走这里；尺寸晚到的那一拍由 <see cref="OnDescTextTrimmedChanged"/> 补。
    /// </summary>
    private void SyncDescTrim()
    {
        if (_descExpanded)
        {
            return;
        }

        if (DescBlock.Margin.Right > 0)
        {
            DescBlock.Margin = new Thickness(0, DescTopMargin, 0, 0);
        }

        DescBlock.UpdateLayout();
        ApplyDescTrim(DescBlock.IsTextTrimmed);
    }

    private void ApplyDescTrim(bool trimmed)
    {
        if (trimmed && DescBlock.Margin.Right < DescKeyGutter)
        {
            DescBlock.Margin = new Thickness(0, DescTopMargin, DescKeyGutter, 0);
        }
        else if (!trimmed && DescBlock.Margin.Right > 0)
        {
            DescBlock.Margin = new Thickness(0, DescTopMargin, 0, 0);
        }

        _descOverflows = trimmed;
        DescExpandButton.Visibility = trimmed ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 标题两档：收起 = 三行 + 省略号 + 下箭头（只溢出才露键）；展开 = 不限行、但整块钉在
    /// <see cref="DescExpandedMaxHeight"/> 这一档（超了在那块里滚）+ 上箭头。
    /// 键摆在右下角：收起时正好接在省略号后面；展开时跟着信息区底边（这块本来就贴底往上长）。
    /// 滚动那层只在展开档打开：收起档没东西可滚，留着它会把滚轮（换台）吃掉。
    /// </summary>
    private void ApplyDescMode()
    {
        if (_descExpanded)
        {
            DescBlock.MaxLines = 0;
            DescBlock.TextTrimming = TextTrimming.None;
            DescScroller.MaxHeight = DescExpandedMaxHeight;
            DescScroller.VerticalScrollMode = ScrollMode.Auto;
            DescScroller.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            DescScroller.IsHitTestVisible = true;
            DescExpandGlyph.Glyph = "\uE70E";
            DescExpandButton.Visibility = Visibility.Visible;
        }
        else
        {
            DescBlock.MaxLines = DescCollapsedMaxLines;
            DescBlock.TextTrimming = TextTrimming.CharacterEllipsis;
            DescScroller.MaxHeight = double.PositiveInfinity;
            DescScroller.VerticalScrollMode = ScrollMode.Disabled;
            DescScroller.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            DescScroller.IsHitTestVisible = false;

            // 收起把读到的位置送回顶上：下次展开还是从头读，不接着上次滚到的地方
            DescScroller.ChangeView(null, 0, null, true);
            DescExpandGlyph.Glyph = "\uE70D";
            DescExpandButton.Visibility = _descOverflows ? Visibility.Visible : Visibility.Collapsed;
        }

        string label = Strings.Get(_descExpanded ? "VideoInfo_DescCollapse" : "VideoInfo_DescExpand");
        ToolTipService.SetToolTip(DescExpandButton, label);
        AutomationProperties.SetName(DescExpandButton, label);
    }

    private static void OnDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((VideoInfoControl)d).Refresh();

    private void Refresh()
    {
        string author = Author ?? string.Empty;
        string time = TimeText ?? string.Empty;

        bool multipleImages = IsImagePost && ImageCount > 1;
        ImagePostBadge.Visibility = IsImagePost ? Visibility.Visible : Visibility.Collapsed;
        ImageNav.Visibility = multipleImages ? Visibility.Visible : Visibility.Collapsed;
        ImagePrevButton.IsEnabled = multipleImages && ImagePage > 0;
        ImageNextButton.IsEnabled = multipleImages && ImagePage < ImageCount - 1;

        if (author.Length > 0)
        {
            // 先量出"· 时间"、"图文"胶囊和切换按钮要多宽，从 300 里扣掉后剩下的才是名字的地盘——
            // 放不下只截名字，右边几段永远完整（官方同名长时的行为）
            double tailWidth = time.Length > 0 ? MeasureWidth(Separator + time, TimeFontSize, semibold: false) : 0;
            if (IsImagePost)
            {
                tailWidth += BadgeChromeWidth + MeasureWidth(BadgeText, BadgeFontSize, semibold: false);
            }

            if (multipleImages)
            {
                tailWidth += ImageNavWidth;
            }

            AuthorLine.Text = FitName(author, tailWidth);
        }

        AuthorLine.Visibility = author.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        TimeLine.Text = time.Length > 0 ? Separator + time : string.Empty;
        TimeLine.Visibility = time.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        string friend = FriendRecommender ?? string.Empty;
        FriendLine.Text = friend.Length > 0 ? "朋友 " + friend + " 推荐" : string.Empty;
        FriendLine.Visibility = friend.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // 合集卡：这条不在合集里就整卡不摆（连按钮的悬停底都不留）
        MixEntry.Title = MixTitle ?? string.Empty;
        MixEntry.Progress = MixProgress ?? string.Empty;

        string desc = Desc ?? string.Empty;
        bool descChanged = !string.Equals(desc, _descSeen, StringComparison.Ordinal);

        // 换了一条视频（标题变了）就回到收起态：展开是这一条的阅读动作，不带给下一条
        if (descChanged)
        {
            _descSeen = desc;
            _descExpanded = false;
            _descOverflows = false;
            DescBlock.Margin = new Thickness(0, DescTopMargin, 0, 0);   // 行宽先还原，裁没裁等排完再判（SyncDescTrim）
            ApplyDescMode();
        }

        DescBlock.Inlines.Clear();
        if (desc.Length > 0)
        {
            AppendDesc(desc);
        }

        DescBlock.Visibility = desc.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (descChanged && desc.Length > 0)
        {
            SyncDescTrim();
        }
    }

    /// <summary>
    /// 名字（含前导 @）放得下就不动；放不下从尾部逐字缩，缩到"前缀…"+右侧整段一起 ≤ 300 为止。
    /// 名字栏没有尾部 trim 可用（TextTrimming 会把时间一起咬掉），所以宽度在代码里自己量、自己截。
    /// </summary>
    private static string FitName(string name, double tailWidth)
    {
        string full = "@" + name;
        double budget = InfoMaxWidth - tailWidth;
        if (MeasureWidth(full, NameFontSize, semibold: true) <= budget)
        {
            return full;
        }

        for (int take = name.Length - 1; take > 0; take--)
        {
            string candidate = "@" + name[..take] + "…";
            if (MeasureWidth(candidate, NameFontSize, semibold: true) <= budget)
            {
                return candidate;
            }
        }

        return "@…";
    }

    /// <summary>用离屏探针 TextBlock 量单行宽度，跟屏幕上的排版同一个文本栈，误差在 1px 内。</summary>
    private static double MeasureWidth(string text, double fontSize, bool semibold)
    {
        _probe ??= new TextBlock { FontFamily = YaHei };
        _probe.FontSize = fontSize;
        _probe.FontWeight = semibold ? FontWeights.SemiBold : FontWeights.Normal;
        _probe.Text = text;
        _probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return _probe.DesiredSize.Width;
    }

    /// <summary># 起到下一个 # 或空白为止算一个话题，行内跟正文一起折行。</summary>
    private void AppendDesc(string desc)
    {
        int at = 0;
        while (at < desc.Length)
        {
            int hash = desc.IndexOf('#', at);
            if (hash < 0)
            {
                AddRun(desc[at..], tag: false);
                return;
            }

            if (hash > at)
            {
                AddRun(desc[at..hash], tag: false);
            }

            int end = hash + 1;
            while (end < desc.Length && desc[end] != '#' && !char.IsWhiteSpace(desc[end]))
            {
                end++;
            }

            // 光一个 "#"（后面就是空白或结尾）不算话题，按正文走
            AddRun(desc[hash..end], tag: end > hash + 1);
            at = end;
        }
    }

    private void AddRun(string text, bool tag) =>
        DescBlock.Inlines.Add(new Run
        {
            Text = text,
            Foreground = tag ? TagBrush : NameBrush,
            FontWeight = tag ? FontWeights.SemiBold : FontWeights.Normal,
        });
}
