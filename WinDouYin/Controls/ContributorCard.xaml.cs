using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WinDouYin.Controls;

/// <summary>
/// 关于页贡献者卡片（照 WE Tool 的 ContributorCard）：头像 + 名字 + 徽章 + 主页。
/// 四个属性都是 DependencyProperty，供 DataTemplate 的 x:Bind 绑定走 OneWay。
/// </summary>
public sealed partial class ContributorCard : UserControl
{
    public static readonly DependencyProperty HeaderProperty =
        DependencyProperty.Register(nameof(Header), typeof(string), typeof(ContributorCard),
            new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty DescriptionProperty =
        DependencyProperty.Register(nameof(Description), typeof(string), typeof(ContributorCard),
            new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty AvatarSourceProperty =
        DependencyProperty.Register(nameof(AvatarSource), typeof(string), typeof(ContributorCard),
            new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty BadgesProperty =
        DependencyProperty.Register(nameof(Badges), typeof(string), typeof(ContributorCard),
            new PropertyMetadata(string.Empty));

    public ContributorCard()
    {
        InitializeComponent();
    }

    public string Header
    {
        get => (string)GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    public string Description
    {
        get => (string)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    public string AvatarSource
    {
        get => (string)GetValue(AvatarSourceProperty);
        set => SetValue(AvatarSourceProperty, value);
    }

    public string Badges
    {
        get => (string)GetValue(BadgesProperty);
        set => SetValue(BadgesProperty, value);
    }

    /// <summary>外链交给默认浏览器：Tag 挂着主页地址，与关于页其它链接同一条路。</summary>
    private async void OnLinkClick(object sender, RoutedEventArgs e)
    {
        if (sender is HyperlinkButton { Tag: string url } && !string.IsNullOrEmpty(url))
        {
            try
            {
                await Windows.System.Launcher.LaunchUriAsync(new Uri(url));
            }
            catch (Exception ex)
            {
                MfLog.Write("about: 打开贡献者主页失败 " + url + " " + ex.Message);
            }
        }
    }
}
