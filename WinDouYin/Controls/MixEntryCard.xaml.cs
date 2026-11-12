using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace WinDouYin.Controls;

/// <summary>
/// 合集入口条（一条视频在某个合集里时摆在信息区最下面、标题之下的一行）：整条一枚原生
/// <see cref="Button"/>，材质/圆角/描边/文字色全部走系统资源（见 XAML 顶部注释），控件只负责两件事——
/// 把「合集名 · 第 N 集 / 共 M 集」排成一行、点一下把意图交给宿主。
/// <para>控件自己不导航（手里没有 Frame），只抛 <see cref="Invoked"/>；与作者头像、音频块同一个口径。
/// 合集 id 不在这里存：宿主收到这一发时手上就是那条视频，id 从条目上取。</para>
/// </summary>
public sealed partial class MixEntryCard : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title),
        typeof(string),
        typeof(MixEntryCard),
        new PropertyMetadata(string.Empty, OnDataChanged));

    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress),
        typeof(string),
        typeof(MixEntryCard),
        new PropertyMetadata(string.Empty, OnDataChanged));

    public MixEntryCard()
    {
        InitializeComponent();
        Refresh();
    }

    /// <summary>合集名；空串 = 这条不在合集里，整条不摆。</summary>
    public string? Title
    {
        get => (string?)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    /// <summary>进度文案（「第 5 集 / 共 177 集」），由条目那边排好；空串时这一段不占位。</summary>
    public string? Progress
    {
        get => (string?)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    /// <summary>点了这一条：交给宿主开合集。</summary>
    public event EventHandler? Invoked;

    private void OnCardClick(object sender, RoutedEventArgs e) => Invoked?.Invoke(this, EventArgs.Empty);

    private static void OnDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((MixEntryCard)d).Refresh();

    private void Refresh()
    {
        string title = Title ?? string.Empty;
        string progress = Progress ?? string.Empty;

        Card.Visibility = title.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        TitleText.Text = title;

        // 一行里的两段：名字在前、进度在后，中间那枚「·」只在两段都在时加（排版留在控件里，数据层只管文案）
        ProgressText.Text = progress.Length > 0 && title.Length > 0 ? "· " + progress : progress;
        ProgressText.Visibility = progress.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // 读屏时一条念完：整条是一枚按钮，名字要把两段都吃进去（只念标题会丢掉"第几集"）
        AutomationProperties.SetName(
            Card,
            progress.Length > 0 ? $"合集：{title}，{progress}" : $"合集：{title}");
    }
}
