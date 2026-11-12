using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WinDouYin.Controls;

/// <summary>详情页的一行：左边标签、右边值。值可选中复制。</summary>
public sealed class VideoDetailRow(string label, string value)
{
    public string Label { get; } = label;

    public string Value { get; } = value;
}

/// <summary>
/// 右侧面板「详情」页的视图：一行标题（简介）+ 若干「标签 / 值」。
/// <para>它不认识视频，也不发请求：行由 <see cref="MfStageControl"/> 那边摊好递进来
/// （舞台手里已经有作者、时间、四个计数、时长、分辨率、清晰度、音乐、合集与各种 id）。</para>
/// <para>值里空串的行不收——少一行比留一行「—」干净。</para>
/// </summary>
public sealed partial class VideoDetailPanel : UserControl
{
    public VideoDetailPanel()
    {
        InitializeComponent();
    }

    /// <summary>下面那几行（标签 / 值）。</summary>
    public ObservableCollection<VideoDetailRow> Rows { get; } = [];

    /// <summary>装一页：标题 + 行。值为空白的行整行不摆；一行都没有时露一句空态。</summary>
    public void SetContent(string title, IEnumerable<VideoDetailRow> rows)
    {
        title ??= string.Empty;
        TitleText.Text = title;
        TitleText.Visibility = title.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        TitleDivider.Visibility = title.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        Rows.Clear();
        int count = 0;
        foreach (VideoDetailRow row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.Value))
            {
                continue;
            }

            Rows.Add(row);
            count++;
        }

        EmptyText.Text = count == 0 ? "这条视频没有可显示的详情" : string.Empty;
        EmptyText.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
