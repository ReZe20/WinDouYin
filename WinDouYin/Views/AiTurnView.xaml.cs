using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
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
    private DispatcherQueueTimer? _renderTimer;
    private Storyboard? _skeletonPulse;
    private bool _skeletonActive;
    private bool _renderDirty;
    private bool _loaded;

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
        StopSkeletonPulse();
        _renderTimer?.Stop();
    }

    private void Attach(AiTurn turn)
    {
        if (ReferenceEquals(_turn, turn))
        {
            return;
        }

        Detach();
        _turn = turn;
        QuestionText.Text = turn.Question;
        DeepThinkTag.Visibility = turn.DeepThinkVisibility;
        turn.PropertyChanged += OnTurnChanged;

        RenderAnswer();
        RenderVideos();
        RenderSuggestions();
        UpdateStatus();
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
        AnswerHost.Children.Clear();
        string text = _turn?.Answer ?? string.Empty;
        if (text.Length > 0)
        {
            RenderMarkdown(text);
        }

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
        VideoItems.Children.Clear();
        if (_turn is null || _turn.Videos.Count == 0)
        {
            VideosSection.Visibility = Visibility.Collapsed;
            return;
        }

        foreach (AiTurnVideo video in _turn.Videos)
        {
            VideoItems.Children.Add(BuildVideoCard(video));
        }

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
            Text = video.Title,
            Style = (Style)Resources["AiVideoTitleStyle"],
            Margin = new Thickness(0, 8, 0, 0),
        };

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
