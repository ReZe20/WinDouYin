using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace WinDouYin.Controls;

/// <summary>
/// 顶栏的影子控件，只有 Skia 档在用。Windows 档直接摆系统 <see cref="TitleBar"/>
/// ——这枚类只在 Uno 头里编：托管子类顶在共享 XAML 里那发，主工程启动第一帧就
/// 裸抛 E_NOTIMPL（0x80004001、无托管栈），搜历史胶囊那枚 <c>TagsFlowLayout</c>
/// 是同一类死法，所以 Windows 档一律用系统类型（见 MainWindow.xaml 那处）。
/// Uno 的 Skia 档只有形状没有肉——类型整体被标未实现、<c>BackRequested</c> 的挂摘是记日志的空转桩
/// （运行时程序集元数据实测），返回键永远不会响。所以那一档改成自己拼一条三列 Grid：
/// 内容照样占中间星号列、右栏照样贴右、返回键照样能点。
/// </summary>
#if HAS_UNO
public class AppTitleBar : Grid
{
    private readonly Button _backButton = new()
    {
        Name = "PART_BackButton",
        Width = 40,
        Height = 48,
        Padding = new Thickness(0),
        BorderThickness = new Thickness(0),
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        Visibility = Visibility.Collapsed,
        Content = new FontIcon { Glyph = "\uE72B", FontSize = 16 },
    };

    private FrameworkElement? _body;
    private FrameworkElement? _rightHeader;
    private bool _isBackButtonVisible;

    public AppTitleBar()
    {
        MinHeight = 48;
        // 两头各让 16：Windows 档的头像不贴右，靠的是系统模板第 11 列 RightPaddingColumn 按
        // AppWindow 三颗按钮的 inset 占位（generic.xaml 实测 TitleBarRightPaddingWidth=0、
        // TitleBarCompactContentMargin=0,0,16,0），这一档没有那三颗，所以自己补一条对称内缩。
        Padding = new Thickness(16, 0, 16, 0);
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        SetColumn(_backButton, 0);
        _backButton.Click += (_, _) => BackRequested?.Invoke(this, EventArgs.Empty);
        Children.Add(_backButton);
    }

    /// <summary>Skia 档没有系统标题栏那颗返回键，事件由上面那枚按钮点出来。</summary>
    public event TypedEventHandler<AppTitleBar, object>? BackRequested;

    /// <summary>命中区那本账是 WinAppSDK 的，这一档没有非客户区可挖；属性留着只为了让共享 XAML 有处可写。</summary>
    public bool AutoRefreshDragRegions { get; set; }

    /// <summary>这一档不用 NavigationView 的栏顶按钮，那条永远是关的。</summary>
    public bool IsPaneToggleButtonVisible { get; set; }

    public bool IsBackButtonVisible
    {
        get => _isBackButtonVisible;
        set
        {
            _isBackButtonVisible = value;
            _backButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    public FrameworkElement? Content
    {
        get => _body;
        set
        {
            if (ReferenceEquals(_body, value))
            {
                return;
            }

            if (_body is not null)
            {
                Children.Remove(_body);
            }

            _body = value;
            if (value is not null)
            {
                SetColumn(value, 1);
                Children.Add(value);
            }
        }
    }

    public FrameworkElement? RightHeader
    {
        get => _rightHeader;
        set
        {
            if (ReferenceEquals(_rightHeader, value))
            {
                return;
            }

            if (_rightHeader is not null)
            {
                Children.Remove(_rightHeader);
            }

            _rightHeader = value;
            if (value is not null)
            {
                SetColumn(value, 2);
                Children.Add(value);
            }
        }
    }
}
#endif
