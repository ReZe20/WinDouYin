using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using WinDouYin.Controls;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 对话里的一格。数据源是 <see cref="AiTurn"/>：正文按增量来、视频卡与追问整组换。
/// 界面这边只做三件事——把 markdown-lite 铺成 TextBlock（另见 AiTurnView.Markdown.cs）、
/// 把视频卡与追问按钮建出来、等第一段字时摆骨架屏。
///
/// 正文增量一批批到（实测 430 片 / 11 秒），逐片重排整段会抖：Answer 变只记脏，
/// 70ms 合一次再整体重铺；流一收尾就立刻补最后一铺，不把尾巴吞掉。
/// </summary>
public sealed partial class AiTurnView : UserControl
{
    private AiTurn? _turn;
    private LoginViewModel? _login;
    private DispatcherQueueTimer? _renderTimer;
    private Storyboard? _skeletonPulse;
    private bool _skeletonActive;
    private bool _renderDirty;
    private bool _loaded;

    /// <summary>这一格当下渲染用的那个词（每一铺现取，不缓存成 Text=，所以流式重铺也不会涂成旧词）。</summary>
    private string _markWord = string.Empty;

    /// <summary>这一格里要涂的第几处（-1=这一格没有该涂的）。序号按文档顺序数：问题 → 正文 → 视频卡标题。</summary>
    private int _markActive = -1;

    /// <summary>这一铺已经数到第几处。每铺一段字就往前推，页面要的那串"处"就是这么摊出来的。</summary>
    private int _markCursor;

    private int _questionMarkHits;
    private int _answerMarkHits;
    private int _videoMarkHits;

    /// <summary>这一格里该涂的那一处落在哪枚 TextBlock 上（-1 时为 null）。跳转要量的是它，
    /// 不是整格——命中在长回答的半腰里时，按整格跳人到了、字还在视口外。</summary>
    private FrameworkElement? _markHost;

    /// <summary>每张卡的标题在这一格里从第几处开始数。浮层是从卡面长出来的第二份标题，
    /// 不记这一笔就换不出"两边涂的是同一处"（浮层晚于这一铺才造，那时游标已经走过去了）。</summary>
    private readonly Dictionary<AiTurnVideo, int> _videoTitleStart = new();

    /// <summary>这一格渲染端真能涂的处数（数与涂同一口径，见 <see cref="HighlightText.Locate"/>）。</summary>
    public int MarkCount => _questionMarkHits + _answerMarkHits + _videoMarkHits;

    /// <summary>这一格装的那一问（页面按它找容器、滚过去；还没 attach 上是 null）。</summary>
    public AiTurn? Turn => _turn;

    /// <summary>这一格当下涂色的那一处所在的那枚 TextBlock（没涂是 null）。页面跳转量它，不量整格。</summary>
    public FrameworkElement? MarkHost => _markHost;

    public AiTurnView()
    {
        InitializeComponent();

        DispatcherQueue? queue = DispatcherQueue;
        if (queue is not null)
        {
            _renderTimer = queue.CreateTimer();
            _renderTimer.Interval = TimeSpan.FromMilliseconds(70);
            _renderTimer.IsRepeating = true;
            _renderTimer.Tick += OnRenderTick;
        }
    }

    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        ApplySelfIdentity();
        if (DataContext is AiTurn turn)
        {
            Attach(turn);
        }

        UpdateSkeleton();
    }

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        Detach();
        DetachLogin();
        StopSkeletonPulse();
        _renderTimer?.Stop();
    }

    /// <summary>
    /// 用户那一问的抬头：昵称与头像都取登录态那一份现成的（启动就预取过，切号会重发通知，这里跟着刷）。
    /// </summary>
    private void ApplySelfIdentity()
    {
        LoginViewModel login = ((App)Application.Current).ViewModel.LoginVM;
        if (!ReferenceEquals(_login, login))
        {
            DetachLogin();
            _login = login;
            login.PropertyChanged += OnLoginChanged;
        }

        PaintSelfIdentity(login);
    }

    private void DetachLogin()
    {
        if (_login is null)
        {
            return;
        }

        _login.PropertyChanged -= OnLoginChanged;
        _login = null;
    }

    private void OnLoginChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is LoginViewModel login &&
            e.PropertyName is nameof(LoginViewModel.Avatar) or nameof(LoginViewModel.Nickname))
        {
            PaintSelfIdentity(login);
        }
    }

    /// <summary>没登录上（头像没到、昵称也空）就把整行抬头收掉：缺项比摆一枚空圆板好。</summary>
    private void PaintSelfIdentity(LoginViewModel login)
    {
        QuestionName.Text = login.Nickname;
        QuestionAvatarFill.ImageSource = login.Avatar;
        QuestionHead.Visibility = login.Avatar is null && login.Nickname.Length == 0
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void Attach(AiTurn turn)
    {
        if (ReferenceEquals(_turn, turn))
        {
            return;
        }

        Detach();
        _turn = turn;

        // 那一问的字走涂色那一手（不是 Text=）：命中要落在词上，而且只落在"搜到的那一处"
        PaintQuestion();
        QuestionTime.Text = turn.TimeText;    // 时刻就是发出去那一拍，不会再改，摆一次够
        DeepThinkTag.Visibility = turn.DeepThinkVisibility;
        turn.PropertyChanged += OnTurnChanged;

        RenderAnswer();
        RenderVideos();
        RenderSuggestions();
        UpdateStatus();

        // 两拍进场放同一条 Storyboard：气泡先抬，AI 那一列压 200ms 再跟进来（错拍写在 XAML 的中间关键帧里）。
        // 标志是一次性的，历史重建（Restored 里落掉）与侧栏翻回来的旧会话（这一发已经演过）都不重演。
        if (turn.EnterPending)
        {
            turn.EnterPending = false;
            PlayEnter("TurnEnterBoard");
        }
    }

    /// <summary>
    /// 演一格子的进场：先撒手再重放。基准值就是 Y=0（动画落点也是 0），
    /// 所以 Stop 那一拍不会闪、演完停住不用收尾。
    /// </summary>
    private void PlayEnter(string boardName)
    {
        if (!_loaded || FindName(boardName) is not Storyboard board)
        {
            return;
        }

        board.Stop();
        board.Begin();
    }

    /// <summary>
    /// 按当下的词与"该涂第几处"重铺这一格（问题那一排、正文、视频卡标题一起），
    /// 返回这一格里真能涂的处数——页面要的就是这个数：整段对话的"第几处/共几处"是按每一格
    /// 渲染端实际认出来的命中摊平的，别处再数一遍迟早对不上。
    /// 三处各自接着上一处的游标走，所以任何一处单独被重铺（正文按 70ms 合批就是这一路）
    /// 序号都不会错位。
    /// </summary>
    public int RefreshMarks()
    {
        if (_turn is null)
        {
            return 0;
        }

        PaintQuestion();
        RenderAnswer();
        RenderVideos();
        return MarkCount;
    }

    /// <summary>每一铺现取当下的词与该涂的那一处：账在 ViewModel 上，谁重铺都是这一份。</summary>
    private void ReadMark()
    {
        if (_turn is not { } turn)
        {
            _markWord = string.Empty;
            _markActive = -1;
            return;
        }

        _markWord = turn.Owner.HighlightWord;
        _markActive = ReferenceEquals(turn.Owner.MarkTurn, turn) ? turn.Owner.MarkLocal : -1;
        if (_markActive < 0)
        {
            _markHost = null;   // 涂色挪去了别处（或词清了）：上一处落的那个块不能再当锚
        }
    }

    /// <summary>问题那一排在最前，序号从 0 起数——所以它的每一铺都先把游标摆正。</summary>
    private void PaintQuestion()
    {
        ReadMark();
        _markCursor = 0;
        _questionMarkHits = PaintMark(QuestionText, _turn?.Question ?? string.Empty);
    }

    /// <summary>把一段字接着当前游标涂：只涂第 <c>_markActive</c> 处，并把游标推过这段数出来的处数。</summary>
    private int PaintMark(TextBlock block, string text)
    {
        if (_markWord.Length == 0)
        {
            block.Inlines.Clear();
            if (text.Length > 0)
            {
                block.Inlines.Add(new Run { Text = text });
            }

            return 0;
        }

        int local = _markActive - _markCursor;
        int hits = HighlightText.PaintOne(block, text, _markWord, local);
        if (local >= 0 && local < hits)
        {
            _markHost = block;   // 该涂的那处就落在这枚块上：跳转量它，不量整格
        }

        _markCursor += hits;
        return hits;
    }

    private void Detach()
    {
        if (_turn is not null)
        {
            _turn.PropertyChanged -= OnTurnChanged;
            _turn = null;
        }

        _renderDirty = false;
        _renderTimer?.Stop();
    }

    private void OnTurnChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AiTurn.Answer):
            case nameof(AiTurn.HasAnswer):
                ScheduleRender();
                break;
            case nameof(AiTurn.Videos):
            case nameof(AiTurn.VideosVisibility):
                RenderVideos();
                break;
            case nameof(AiTurn.Suggestions):
            case nameof(AiTurn.SuggestionsVisibility):
                RenderSuggestions();
                break;
            case nameof(AiTurn.IsStreaming):
            case nameof(AiTurn.StatusText):
            case nameof(AiTurn.StatusVisibility):
            case nameof(AiTurn.StreamingVisibility):
                UpdateStatus();
                break;
        }
    }

    private void ScheduleRender()
    {
        _renderDirty = true;
        if (_renderTimer is null)
        {
            RenderAnswer();
            return;
        }

        if (!_renderTimer.IsRunning)
        {
            _renderTimer.Start();
        }
    }

    private void OnRenderTick(DispatcherQueueTimer sender, object args)
    {
        if (!_renderDirty)
        {
            sender.Stop();
            return;
        }

        _renderDirty = false;
        RenderAnswer();
        if (_turn?.IsStreaming != true && !_renderDirty)
        {
            sender.Stop();
        }
    }

    private void FlushRender()
    {
        if (!_renderDirty)
        {
            return;
        }

        _renderDirty = false;
        _renderTimer?.Stop();
        RenderAnswer();
    }

    private void RenderAnswer()
    {
        // 正文接在问题那一排后面数：流式自己重铺的那几十拍只走这一手，游标得从上一处（问题）的处数起
        ReadMark();
        _markCursor = _questionMarkHits;

        AnswerHost.Children.Clear();
        string text = _turn?.Answer ?? string.Empty;
        if (text.Length > 0)
        {
            RenderMarkdown(text);
        }

        _answerMarkHits = _markCursor - _questionMarkHits;
        UpdateSkeleton();
    }

    /// <summary>正在答且正文还没到 = 骨架；等第一段字落地就收，之后不再拿骨架盖正文。</summary>
    private void UpdateSkeleton()
    {
        bool show = _turn is not null && _turn.IsStreaming && !_turn.HasAnswer;
        SkeletonPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        if (show && _loaded)
        {
            if (!_skeletonActive)
            {
                _skeletonActive = true;
                BeginSkeletonPulse();
            }
        }
        else
        {
            StopSkeletonPulse();
        }
    }

    private void UpdateStatus()
    {
        if (_turn is null)
        {
            return;
        }

        StatusRow.Visibility = _turn.StatusVisibility;
        StatusText.Text = _turn.StatusText;
        RetryButton.Visibility = _turn.IsStreaming ? Visibility.Collapsed : Visibility.Visible;
        StreamingTag.Visibility = _turn.StreamingVisibility;
        StreamingRing.IsActive = _turn.IsStreaming;

        if (!_turn.IsStreaming)
        {
            FlushRender();
        }

        UpdateSkeleton();
    }

    private void RenderVideos()
    {
        // 卡标题接在正文后面数（顺序：问题 → 正文 → 卡）
        ReadMark();
        _markCursor = _questionMarkHits + _answerMarkHits;
        int before = _markCursor;
        _videoTitleStart.Clear();

        VideoItems.Children.Clear();
        if (_turn is null || _turn.Videos.Count == 0)
        {
            _videoMarkHits = 0;
            VideosSection.Visibility = Visibility.Collapsed;
            return;
        }

        foreach (AiTurnVideo video in _turn.Videos)
        {
            VideoItems.Children.Add(BuildVideoCard(video));
        }

        _videoMarkHits = _markCursor - before;
        VideosSection.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 一张视频卡：封面 184×104（圆角裁切）→ 两行标题 → 作者行（头像 16 + 昵称 + 点赞）。
    /// 图没取到前就是一个系统色的空封面；取到之后 <see cref="AiTurn"/> 会喊一次 Videos，整组重画。
    /// </summary>
    private Button BuildVideoCard(AiTurnVideo video)
    {
        var coverHost = new Border
        {
            // 名字是给浮层量格子用的：浮层第一帧要逐像素压在卡面上，封面多宽、标题占多高都得从这张卡现量
            Name = "AiCardCover",
            Height = 104,
            CornerRadius = new CornerRadius(8),
            Background = Res("ControlFillColorSecondaryBrush"),
        };

        if (video.Cover is not null)
        {
            coverHost.Child = new Image { Source = video.Cover, Stretch = Stretch.UniformToFill };
        }

        var title = new TextBlock
        {
            Name = "AiCardTitle",
            Style = (Style)Resources["AiVideoTitleStyle"],
            Margin = new Thickness(0, 8, 0, 0),
        };

        // 标题的字也走涂色那一手：命中常常就落在视频标题上。记下这一截从第几处起，
        // 浮层那一份标题才换得出"两边涂的是同一处"
        _videoTitleStart[video] = _markCursor;
        PaintMark(title, video.Title);

        var stack = new StackPanel { Width = 184 };
        stack.Children.Add(coverHost);
        stack.Children.Add(title);
        stack.Children.Add(BuildCardMeta(video));

        var card = new Button
        {
            Style = (Style)Resources["AiVideoCardStyle"],
            Content = stack,
        };
        AutomationProperties.SetName(card, video.Title);
        card.Click += (_, _) => _turn?.OpenVideo(video);

        // 悬停浮卡：浮层照这一枚卡的尺寸现造一份，连同卡本身交给页面去摆
        // （浮层要画在滚动视口之外才不被裁，只有页面那一层有这块地方）。
        // 离开/被取消都算一次撒手，收这一张还是换那一张由页面判。
        card.PointerEntered += (_, _) =>
        {
            if (_turn is { } turn)
            {
                turn.Owner.RequestVideoGrow(
                    card, video, BuildGrowSurface(video, card), turn.Videos.Select(static row => row.Card).ToList());
            }
        };
        card.PointerExited += (_, _) => _turn?.Owner.RequestVideoGrowCancel(card);
        card.PointerCanceled += (_, _) => _turn?.Owner.RequestVideoGrowCancel(card);
        return card;
    }

    private void RenderSuggestions()
    {
        SuggestionItems.Children.Clear();
        if (_turn is null || _turn.Suggestions.Count == 0)
        {
            SuggestionsSection.Visibility = Visibility.Collapsed;
            return;
        }

        foreach (string question in _turn.Suggestions)
        {
            var icon = new FontIcon
            {
                Glyph = "\uE721",
                FontSize = 12,
                Foreground = Res("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };

            var text = new TextBlock
            {
                Text = question,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(icon);
            row.Children.Add(text);

            var chip = new Button
            {
                Style = (Style)Resources["AiSuggestionStyle"],
                Content = row,
            };

            AutomationProperties.SetName(chip, question);
            string next = question;
            chip.Click += (_, _) => _turn?.Ask(next);
            SuggestionItems.Children.Add(chip);
        }

        SuggestionsSection.Visibility = Visibility.Visible;
    }

    private void OnRetryClick(object sender, RoutedEventArgs e) => _turn?.Retry();

    /// <summary>骨架屏呼吸：0.55 → 1，800ms，自动往返，无限循环（与精选页、直播宫格同一拍）。</summary>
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
            Storyboard.SetTarget(fade, SkeletonPanel);
            Storyboard.SetTargetProperty(fade, "Opacity");
            _skeletonPulse = new Storyboard();
            _skeletonPulse.Children.Add(fade);
        }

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
        SkeletonPanel.Opacity = 1;
    }

    private static Brush Res(string key) =>
        Application.Current.Resources[key] as Brush ?? new SolidColorBrush(Colors.Transparent);
}
