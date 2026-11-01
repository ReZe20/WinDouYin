using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using WinDouYin.Contracts;

namespace WinDouYin.Controls;

/// <summary>
/// 直播聊天里悬停在用户名上弹出的那张卡。
/// 一上来只有聊天报文里带得到的（头像、昵称），其余（抖音号 / IP 属地 / 认证 / 粉丝·获赞·作品 / 简介）
/// 由 <see cref="Views.LiveRoomPage"/> 去读 <c>user/profile/other</c>，读到再 <see cref="ApplyProfile"/> 填进来——
/// 悬停只是"看一眼"，不该为了它把整包资料全读一遍而不给反馈，所以中间态是一枚小转圈。
/// 版式照 WinUI 的口径：正文 14 / 辅助 12，间距 8·12，颜色全取主题语义笔刷，不写死。
/// </summary>
internal sealed class LiveUserCard
{
    private const double CardWidth = 288;

    private readonly HyperlinkButton _name;
    private readonly PersonPicture _picture;
    private readonly FontIcon _verified;
    private readonly Border _living;
    private readonly TextBlock _meta;
    private readonly StackPanel _stats;
    private readonly TextBlock _works;
    private readonly TextBlock _followers;
    private readonly TextBlock _likes;
    private readonly TextBlock _signature;
    private readonly ProgressRing _ring;
    private readonly TextBlock _note;

    public LiveUserCard(string userName, string avatarUrl, string openTip)
    {
        _picture = new PersonPicture
        {
            Width = 48,
            Height = 48,
            VerticalAlignment = VerticalAlignment.Top,
            Initials = FirstText(userName),
        };

        _name = new HyperlinkButton
        {
            Content = userName,
            FontSize = 15,
            Padding = new Thickness(0),
            MinWidth = 0,
            MinHeight = 0,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(_name, openTip);
        _name.Click += (_, _) => OpenProfileRequested?.Invoke();

        // 认证标：与主页头部同一枚字形与同一档强调色，具体说什么（个人认证 / 机构认证）放在提示里。
        _verified = new FontIcon
        {
            Glyph = "\uE73E",
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        if (Res("AccentTextFillColorPrimaryBrush") is Brush accent)
        {
            _verified.Foreground = accent;
        }

        _living = BuildLivingBadge();

        var titleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        titleRow.Children.Add(_name);
        titleRow.Children.Add(_verified);
        titleRow.Children.Add(_living);

        _meta = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        ApplyTertiary(_meta);

        var texts = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(titleRow);
        texts.Children.Add(_meta);

        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_picture, 0);
        Grid.SetColumn(texts, 1);
        header.Children.Add(_picture);
        header.Children.Add(texts);

        (_stats, _works, _followers, _likes) = BuildStats();

        _signature = new TextBlock
        {
            FontSize = 12,
            LineHeight = 18,
            MaxLines = 3,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = Visibility.Collapsed,
        };
        if (Res("TextFillColorSecondaryBrush") is Brush secondary)
        {
            _signature.Foreground = secondary;
        }

        _ring = new ProgressRing
        {
            Width = 16,
            Height = 16,
            IsActive = false,
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _note = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        ApplyTertiary(_note);

        var status = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        status.Children.Add(_ring);
        status.Children.Add(_note);

        var open = new Button
        {
            Content = Strings.Get("Live_OpenProfileHint"),
            Padding = new Thickness(12, 4, 12, 6),
        };
        if (Res("AccentButtonStyle") is Style accentButton)
        {
            open.Style = accentButton;
        }

        AutomationProperties.SetName(open, openTip);
        open.Click += (_, _) => OpenProfileRequested?.Invoke();

        var footer = new Grid { ColumnSpacing = 12 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(open, 0);
        Grid.SetColumn(status, 1);
        footer.Children.Add(open);
        footer.Children.Add(status);

        var root = new StackPanel { Spacing = 12, Width = CardWidth };
        root.Children.Add(header);
        root.Children.Add(_stats);
        root.Children.Add(_signature);
        root.Children.Add(footer);
        root.PointerEntered += (_, _) => PointerInside?.Invoke(true);
        root.PointerExited += (_, _) => PointerInside?.Invoke(false);

        Root = root;

        if (avatarUrl.Length > 0)
        {
            _ = LoadAvatarAsync(avatarUrl);
        }
    }

    /// <summary>卡片本体：交给 Flyout 当内容。</summary>
    public FrameworkElement Root { get; }

    /// <summary>指针进出卡片：页面拿它掐/启关闭表（从名字移进卡片不算离开）。</summary>
    public event Action<bool>? PointerInside;

    /// <summary>点了名字或"查看主页"：页面负责收卡片 + 开主页。</summary>
    public event Action? OpenProfileRequested;

    /// <summary>资料正在路上：转圈 + 一句说明（几秒就回来的东西，不做骨架屏）。</summary>
    public void ShowLoading()
    {
        _ring.Visibility = Visibility.Visible;
        _ring.IsActive = true;
        _note.Text = Strings.Get("Live_CardLoading");
        _note.Visibility = Visibility.Visible;
    }

    /// <summary>资料没读出来：给一句人话，卡片本身仍可点进主页。原始异常由页面写日志。</summary>
    public void ShowUnavailable()
    {
        _ring.IsActive = false;
        _ring.Visibility = Visibility.Collapsed;
        _note.Text = Strings.Get("Live_CardUnavailable");
        _note.Visibility = Visibility.Visible;
    }

    /// <summary>资料到货：认证 / 直播中 / 抖音号·IP / 三数 / 简介一次填好，昵称换成回包里的（聊天里那份可能截断）。</summary>
    public void ApplyProfile(UserProfile profile)
    {
        _ring.IsActive = false;
        _ring.Visibility = Visibility.Collapsed;
        _note.Visibility = Visibility.Collapsed;

        if (profile.Nickname.Length > 0)
        {
            _name.Content = profile.Nickname;
            _picture.Initials = FirstText(profile.Nickname);
        }

        if (profile.VerifyLabel.Length > 0)
        {
            ToolTipService.SetToolTip(_verified, profile.VerifyLabel);
            AutomationProperties.SetName(_verified, profile.VerifyLabel);
            _verified.Visibility = Visibility.Visible;
        }

        _living.Visibility = profile.IsLiving ? Visibility.Visible : Visibility.Collapsed;

        // handle 是"抖音号"，ip_location 实测自带「IP属地：」前缀（与主页头部同一条口径）
        string meta = string.Join(" · ", new[] { profile.Handle.Length > 0 ? "抖音号：" + profile.Handle : string.Empty, profile.IpLocation }
            .Where(static part => part.Length > 0));
        _meta.Text = meta;
        _meta.Visibility = meta.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        _works.Text = CountText.FormatCn(profile.AwemeCount);
        _followers.Text = CountText.FormatCn(profile.FollowerCount);
        _likes.Text = CountText.FormatCn(profile.TotalFavorited);
        _stats.Visibility = Visibility.Visible;

        _signature.Text = profile.Signature;
        _signature.Visibility = profile.Signature.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static Border BuildLivingBadge()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var dot = new Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center };
        var text = new TextBlock
        {
            Text = Strings.Get("Live_CardLiving"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (Res("SystemFillColorCriticalBrush") is Brush critical)
        {
            dot.Fill = critical;
            text.Foreground = critical;
        }

        panel.Children.Add(dot);
        panel.Children.Add(text);

        var badge = new Border
        {
            CornerRadius = Radius("ControlCornerRadius", 4),
            Padding = new Thickness(6, 1, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = panel,
        };

        if (Res("SystemFillColorCriticalBackgroundBrush") is Brush background)
        {
            badge.Background = background;
        }

        return badge;
    }

    /// <summary>三数：数字在上、标签在下（与主页头部同形，只是紧凑版）。</summary>
    private static (StackPanel Row, TextBlock Works, TextBlock Followers, TextBlock Likes) BuildStats()
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 20,
            Visibility = Visibility.Collapsed,
        };

        (StackPanel worksBlock, TextBlock works) = Stat(Strings.Get("Live_CardWorks"));
        (StackPanel followersBlock, TextBlock followers) = Stat(Strings.Get("Live_CardFollowers"));
        (StackPanel likesBlock, TextBlock likes) = Stat(Strings.Get("Live_CardLikes"));

        row.Children.Add(worksBlock);
        row.Children.Add(followersBlock);
        row.Children.Add(likesBlock);
        return (row, works, followers, likes);
    }

    private static (StackPanel Block, TextBlock Number) Stat(string label)
    {
        var number = new TextBlock { Text = "0", FontSize = 14 };
        if (Res("BodyStrongTextBlockStyle") is Style strong)
        {
            number.Style = strong;
            number.FontSize = 14;
        }

        var caption = new TextBlock { Text = label, FontSize = 12 };
        ApplyTertiary(caption);

        var block = new StackPanel { Spacing = 2 };
        block.Children.Add(number);
        block.Children.Add(caption);
        return (block, number);
    }

    private async Task LoadAvatarAsync(string url)
    {
        try
        {
            ImageSource? image = await BlurCover.LoadAvatarAsync(url);
            if (image is not null)
            {
                _picture.ProfilePicture = image;
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 聊天卡片头像取不到 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>取第一个"字"：昵称里 emoji / 组合字符很常见，直接切一个 UTF-16 码元会留半个代理对。</summary>
    private static string FirstText(string text) =>
        text.Length == 0 ? string.Empty : StringInfo.GetNextTextElement(text);

    private static void ApplyTertiary(TextBlock block)
    {
        if (Res("TextFillColorTertiaryBrush") is Brush tertiary)
        {
            block.Foreground = tertiary;
        }
    }

    private static object? Res(string key) =>
        Application.Current.Resources.TryGetValue(key, out object? value) ? value : null;

    private static CornerRadius Radius(string key, double fallback) =>
        Res(key) is CornerRadius radius ? radius : new CornerRadius(fallback);
}
