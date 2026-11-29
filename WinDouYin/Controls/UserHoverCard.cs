using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using WinDouYin.Contracts;

namespace WinDouYin.Controls;

/// <summary>
/// 悬停在一个人身上弹出的那张资料卡：直播聊天里悬停用户名、评论区里悬停头像或昵称，两处共用这一份。
/// 一上来只有手上现成的那点东西（头像、昵称），其余（抖音号 / IP 属地 / 认证 / 粉丝·获赞·作品 / 简介）
/// 由宿主（<see cref="Views.LiveRoomPage"/> / <see cref="MfStageControl"/>）去读 <c>user/profile/other</c>，
/// 读到再 <see cref="ApplyProfile"/> 填进来——悬停只是"看一眼"，不该为了它把整包资料全读一遍还不给反馈，
/// 所以中间态是一枚小转圈。资料缓存也归这条链（见 <see cref="UserHoverCardCache"/>）。
/// 版式照 WinUI 的口径：正文 14 / 辅助 12，间距 8·12，颜色全取主题语义笔刷，不写死。
/// </summary>
internal sealed class UserHoverCard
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

    public UserHoverCard(string userName, string avatarUrl, string openTip, bool followStageBackdrop = false)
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
            Content = Strings.Get("UserCard_OpenProfileHint"),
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

        // 卡面：评论面板那条链要跟播放页背景板同一档材质（见 BuildStageSurface）；
        // 直播聊天那张不传这一档，仍是系统浮层原本的样子。
        FrameworkElement surface = followStageBackdrop ? BuildStageSurface(root) : root;
        surface.PointerEntered += (_, _) => PointerInside?.Invoke(true);
        surface.PointerExited += (_, _) => PointerInside?.Invoke(false);

        Root = surface;

        if (avatarUrl.Length > 0)
        {
            _ = LoadAvatarAsync(avatarUrl);
        }
    }

    /// <summary>
    /// 卡面跟「播放页背景板」同一档（评论区那条链用；直播聊天那张不传这一档，仍是系统浮层原本的样子）。
    /// 底下那层磨砂由 FlyoutPresenter 自己出（<c>FlyoutPresenterBackground</c> 那支 AcrylicInApp，与全仓浮层同一支），
    /// 这里按顺序再叠：
    /// ① <see cref="StageBackdropLayer"/>——与播放页背景板是同一个控件、读同一份设置，
    ///    所以现在选的哪一档（磨砂薄纱 / 实底 / 纯色 / 图片）卡片上就是哪一档；
    /// ② 一圈 1px 卡片描边（<c>UserCardSurfaceStyle</c>，见 App.xaml）；
    /// ③ 内容区，内边距照搬系统浮层的 16,15,16,17——原来由 FlyoutPresenter 给，现在挪到这里，
    ///    卡片外廓与改之前一样大。
    /// 指针进出挂在整块卡面上（透明底也吃命中）：挪到卡片留白里不算离开。
    /// </summary>
    private static FrameworkElement BuildStageSurface(FrameworkElement content)
    {
        var material = new StageBackdropLayer
        {
            IsHitTestVisible = false,
            CornerRadius = Radius("OverlayCornerRadius", 8),
            Backdrop = App.Settings.StageBackdrop,
            BackdropColor = App.Settings.StageBackdropColor,
            BackdropImage = App.Settings.StageBackdropImageSource,
            BackdropImageMode = App.Settings.StageBackdropImageMode,
            BackdropTheme = App.Settings.EffectiveStageBackdropTheme,
        };

        var stroke = new Border
        {
            Style = Res("UserCardSurfaceStyle") as Style,
            IsHitTestVisible = false,
        };

        var host = new Border
        {
            Padding = new Thickness(16, 15, 16, 17),
            Child = content,
        };

        var surface = new Grid
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        };
        surface.Children.Add(material);
        surface.Children.Add(stroke);
        surface.Children.Add(host);
        return surface;
    }

    /// <summary>卡片本体：交给 Flyout 当内容。</summary>
    public FrameworkElement Root { get; }

    /// <summary>指针进出卡片：页面拿它掐/启关闭表（从名字移进卡片不算离开）。</summary>
    public event Action<bool>? PointerInside;

    /// <summary>点了名字或"查看主页"：页面负责收卡片 + 开主页。</summary>
    public event Action? OpenProfileRequested;

    /// <summary>
    /// 头像已经在上游解好了（评论区那枚 <see cref="PersonPicture"/> 用的就是它）：直接塞进来，
    /// 不再按 URL 重取一遍。直播聊天那条仍然走构造里的 URL（那边手里本来就只有地址）。
    /// </summary>
    public void SetAvatar(ImageSource? image)
    {
        if (image is not null)
        {
            _picture.ProfilePicture = image;
        }
    }

    /// <summary>资料正在路上：转圈 + 一句说明（几秒就回来的东西，不做骨架屏）。</summary>
    public void ShowLoading()
    {
        _ring.Visibility = Visibility.Visible;
        _ring.IsActive = true;
        _note.Text = Strings.Get("UserCard_Loading");
        _note.Visibility = Visibility.Visible;
    }

    /// <summary>资料没读出来：给一句人话，卡片本身仍可点进主页。原始异常由页面写日志。</summary>
    public void ShowUnavailable()
    {
        _ring.IsActive = false;
        _ring.Visibility = Visibility.Collapsed;
        _note.Text = Strings.Get("UserCard_Unavailable");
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
            Text = Strings.Get("UserCard_Living"),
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

        (StackPanel worksBlock, TextBlock works) = Stat(Strings.Get("UserCard_Works"));
        (StackPanel followersBlock, TextBlock followers) = Stat(Strings.Get("UserCard_Followers"));
        (StackPanel likesBlock, TextBlock likes) = Stat(Strings.Get("UserCard_Likes"));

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

/// <summary>
/// 资料卡那发 <c>user/profile/other</c> 的进程内缓存（sec_uid → 资料）：直播聊天与评论区共用一本账，
/// 来回扫同一批人不必反复打接口。只在 UI 线程读写（两条链的宿主都在 UI 线程上落地结果），所以不加锁；
/// 128 条封顶，超了就把最早进账的那条挤掉。
/// </summary>
internal static class UserHoverCardCache
{
    private const int Cap = 128;

    private static readonly Dictionary<string, UserProfile> Profiles = [];
    private static readonly Queue<string> Order = new();

    /// <summary>账上有就拿来直接用（返回 null 表示没读过）。</summary>
    public static UserProfile? Get(string secUid) =>
        Profiles.TryGetValue(secUid, out UserProfile? profile) ? profile : null;

    /// <summary>读回来的资料进账；已经在账上的只刷新内容、不动队序（免得它被反复挤到队尾）。</summary>
    public static void Remember(string secUid, UserProfile profile)
    {
        if (secUid.Length == 0)
        {
            return;
        }

        if (Profiles.ContainsKey(secUid))
        {
            Profiles[secUid] = profile;
            return;
        }

        while (Order.Count >= Cap && Order.TryDequeue(out string? oldest))
        {
            Profiles.Remove(oldest);
        }

        Profiles[secUid] = profile;
        Order.Enqueue(secUid);
    }
}
