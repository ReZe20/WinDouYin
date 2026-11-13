using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WinDouYin.Controls;

/// <summary>
/// 一枚清晰度标签：<paramref name="label"/> 是界面字面（"1080P"），<paramref name="isCurrent"/> 表示
/// 这一档是不是「当前正在播的那条流」。两枚 Visibility 供 DataTemplate 纯 x:Bind 切换样式，
/// 不用转换器——Uno 那一档的 x:Bind 转换器链不可靠。
/// </summary>
public sealed class VideoQualityTag(string key, string label, bool isCurrent)
{
    public string Key { get; } = key;

    public string Label { get; } = label;

    public bool IsCurrent { get; } = isCurrent;

    public Visibility ActiveVisibility => isCurrent ? Visibility.Visible : Visibility.Collapsed;

    public Visibility IdleVisibility => isCurrent ? Visibility.Collapsed : Visibility.Visible;
}

/// <summary>
/// 可选清晰度那一排标签（右侧「详情」页与右键菜单「视频信息」对话框共用）。
/// 只读、不取数、不导航：标签由 <see cref="VideoDetailPanel.QualityTagsOf"/> 摊好递进来。
/// </summary>
public sealed partial class QualityTagStrip : UserControl
{
    /// <summary>
    /// 挂在 XAML 的 x:Bind 上，**构造时只挂一次**，之后靠集合通知刷新。
    /// 与 VideoDetailPanel.Rows 同一条路：别在运行时把 IReadOnlyList/数组塞给
    /// ItemsControl.ItemsSource——CsWinRT 投影不了含普通 CLR 元素的 IReadOnlyList，
    /// 会抛 E_INVALIDARG（"Value does not fall within the expected range"）。
    /// </summary>
    public ObservableCollection<VideoQualityTag> Tags { get; } = [];

    public QualityTagStrip()
    {
        InitializeComponent();
    }

    /// <summary>整份换掉内容（不是换 ItemsSource 引用）；空表整条收掉，不摆一排空壳。</summary>
    public void SetTags(IReadOnlyList<VideoQualityTag> tags)
    {
        Tags.Clear();
        foreach (VideoQualityTag tag in tags)
        {
            Tags.Add(tag);
        }

        Visibility = Tags.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
