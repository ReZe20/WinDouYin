using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace WinDouYin.Controls;

/// <summary>
/// 顶栏的影子控件。Windows 档就是系统 <see cref="TitleBar"/> 本身：命中区、拖拽区、模板里那颗 PART_BackButton 全归它。
/// Uno 的 Skia 档只有形状没有肉——类型整体被标未实现、<c>BackRequested</c> 的挂摘是记日志的空转桩（运行时程序集元数据实测），
/// 返回键永远不会响。所以那一档改成自己拼一条三列 Grid：内容照样占中间星号列、右栏照样贴右、返回键照样能点。
/// </summary>
#if HAS_UNO
public partial class AppTitleBar : Grid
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

    private UIElement? _body;
    private UIElement? _rightHeader;
    private bool _isBackButtonVisible;

    public AppTitleBar()
    {
        MinHeight = 48;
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

    public UIElement? Content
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

    public UIElement? RightHeader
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
#else
public partial class AppTitleBar : TitleBar
{
}
#endif
