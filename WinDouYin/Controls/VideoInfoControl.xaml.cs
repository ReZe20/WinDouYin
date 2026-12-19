
using WinDouYin.Contracts;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace WinDouYin.Controls;

/// <summary>
/// 信息区浮层（画面左下）：作者行 @昵称 · 相对时间，下面是描述，#话题在本地解析成主题强调色、可点（点了去搜）。
/// 只吃展示数据：作者昵称、预格式化好的时间文本、描述原文。
/// </summary>
public sealed partial class VideoInfoControl : UserControl
{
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
    private bool _descTrimQueued;
    private bool _infoHovered;
    private string _descSeen = string.Empty;

    /// <summary>
    /// 标题区单独的主题覆盖：Default＝继承所在舞台（跟随应用），Light/Dark＝只把这一块翻档。
    /// 由宿主舞台从设置里喂进来；根元素把 RequestedTheme 绑到它，整棵子树跟着翻。
    /// </summary>
    public static readonly DependencyProperty ForcedThemeProperty = DependencyProperty.Register(
        nameof(ForcedTheme),
        typeof(ElementTheme),
        typeof(VideoInfoControl),
        new PropertyMetadata(ElementTheme.Default));

    public ElementTheme ForcedTheme
    {
        get => (ElementTheme)GetValue(ForcedThemeProperty);
        set => SetValue(ForcedThemeProperty, value);
    }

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

    /// <summary>描述里的 @提及（服务端 text_extra 的 type=0 那族，形状见 <see cref="CommentMentionItem"/>）：
    /// 铺正文时把对应区间画成可点的主页链接；为空/没下标时照普通字排。</summary>
    public static readonly DependencyProperty DescMentionsProperty = DependencyProperty.Register(
        nameof(DescMentions),
        typeof(object),
        typeof(VideoInfoControl),
        new PropertyMetadata(null, OnDataChanged));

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

        // 收着的时候才关心"裁没裁"：溢出与否决定那枚展开键露不露
        DescBlock.IsTextTrimmedChanged += OnDescTextTrimmedChanged;

        // 正文为了让话题点得到而可命中（见 XAML 那层的说明）：滚轮进到这一层时兜一手——
        // 没展开就没东西可滚，把 handled 抹回去让事件继续往上冒泡，换台那一滚照旧。
        DescScroller.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnDescWheel), true);

        // 预载的舞台可能先设数据、后进树：进树那一拍再确认一次（事件在那条路上不一定翻值）
        Loaded += (_, _) => QueueDescTrim();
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

    /// <summary>描述里的 @提及（<see cref="CommentMentionItem"/> 表：start/end/sec_uid）；
    /// 与 <see cref="Desc"/> 的原始字符串同下标（UTF-16、含前导 @）。</summary>
    public IReadOnlyList<CommentMentionItem>? DescMentions
    {
        get => (IReadOnlyList<CommentMentionItem>?)GetValue(DescMentionsProperty);
        set => SetValue(DescMentionsProperty, value);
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

    /// <summary>
    /// 点了标题里的 #话题：参数是含 # 的那一段（如 <c>#美食</c>，与官方点话题时填进搜索框的字面一致）。
    /// 控件自己不导航——搜索框与搜索历史都在外壳手上，由舞台转给宿主/外壳去搜。
    /// </summary>
    public event EventHandler<string>? TopicSearchRequested;

    /// <summary>
    /// 点了描述里的 @提及：参数是被提及人的 sec_uid 与昵称（不含 @）。
    /// 控件自己不导航（手里没有 Frame），由舞台原样上抛给宿主开主页——与评论区点头像同一个出口。
    /// </summary>
    public event EventHandler<MentionOpenEventArgs>? MentionOpenRequested;

    /// <summary>@提及那一跳的形状：开谁的哪个主页。与舞台的 <c>AuthorOpenEventArgs</c> 同义。</summary>
    public sealed class MentionOpenEventArgs(string secUid, string nickname) : EventArgs
    {
        public string SecUid { get; } = secUid;

        public string Nickname { get; } = nickname;
    }

    /// <summary>
    /// 点了作者行那个 @昵称：与右侧头像同一个出口（舞台转成 AuthorOpenRequested），
    /// 开作品栏还是开主页由宿主按自己那条路决定。控件自己不导航（手里没有 Frame）。
    /// </summary>
    public event EventHandler? AuthorNameTapped;

    private void OnMixInvoked(object? sender, EventArgs e) => MixOpenRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// 正文这一层的滚轮兜底：收起档没有任何可滚的东西，但这一层为了话题可点必须能命中，
    /// 于是 ScrollViewer 有可能把滚轮标成已处理。这里（handledEventsToo）把它抹回去，
    /// 让事件继续往上冒泡给宿主换台——展开档不动，那一滚本来就该给它自己滚。
    /// </summary>
    private void OnDescWheel(object sender, PointerRoutedEventArgs e)
    {
        if (!_descExpanded)
        {
            e.Handled = false;
        }
    }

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
    /// 把「量一次裁没裁」推迟到当前绑定/属性回调之后。x:Bind 更新 Desc 时同步
    /// <see cref="SyncDescTrim"/> 会在回调里调 <c>UpdateLayout</c>，页面正在回退/卸载时
    /// XAML 会抛 E_BOUNDS / E_INVALIDARG 的存根异常（0xC000027B，2026-12-19 实测）。
    /// </summary>
    private void QueueDescTrim()
    {
        if (_descTrimQueued || !IsLoaded || XamlRoot is null)
        {
            return;
        }

        _descTrimQueued = true;
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                _descTrimQueued = false;
                if (IsLoaded && XamlRoot is not null)
                {
                    SyncDescTrim();
                }
            }))
        {
            _descTrimQueued = false;
        }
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

        // 页面已经离开可视树（回退/拆台）时别再驱一次布局：此时 UpdateLayout 正是
        // 0xC000027B（E_BOUNDS / E_INVALIDARG）的来源。
        if (!IsLoaded || XamlRoot is null)
        {
            return;
        }

        if (DescBlock.Margin.Right > 0)
        {
            DescBlock.Margin = new Thickness(0, DescTopMargin, 0, 0);
        }

        try
        {
            DescBlock.UpdateLayout();
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 标题裁剪量宽失败 " + ex.GetType().Name + " · " + ex.Message);
            return;
        }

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
    /// 滚动只在展开档打开：收起档没东西可滚。但那两层照样可命中（话题要点）；
    /// 收起档的滚轮由 <see cref="OnDescWheel"/> 抹掉 handled 之后继续冒泡给换台。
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

            // 作者名做成 Hyperlink：与正文里的话题/@同一套命中（TextBlock 自己挂 Tapped
            // 在可供性上不稳，Hyperlink 还自带手形光标）；前景沿用作者行那支主题刷子，
            // 所以看起来仍是白字，只是鼠标移上去变手、点下去走 AuthorNameTapped。
            var nameLink = new Hyperlink
            {
                UnderlineStyle = UnderlineStyle.None,
                Foreground = AuthorLine.Foreground,
            };
            nameLink.Inlines.Add(new Run { Text = FitName(author, tailWidth) });
            nameLink.Click += (_, _) => AuthorNameTapped?.Invoke(this, EventArgs.Empty);
            AuthorLine.Inlines.Clear();
            AuthorLine.Inlines.Add(nameLink);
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
            // #话题与 @提及都在本地解析成链接（话题去顶部搜索框搜、提及开那个人主页），
            // 解析规则与右侧详情页共用 TopicText 那一份；提及下标来自服务端 text_extra（见 DescMentions）。
            // 普通字不传画刷（null）：继承 DescBlock 在 XAML 里的主题前景，随应用主题翻档。
            TopicText.Fill(
                DescBlock,
                desc,
                plain: null,
                topic => TopicSearchRequested?.Invoke(this, topic),
                DescMentions,
                (secUid, nickname) => MentionOpenRequested?.Invoke(this, new MentionOpenEventArgs(secUid, nickname)));
        }

        DescBlock.Visibility = desc.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (descChanged && desc.Length > 0)
        {
            QueueDescTrim();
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
}
