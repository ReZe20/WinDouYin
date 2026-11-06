using System.ComponentModel;
using Microsoft.UI.Xaml;
using WinDouYin.Contracts;

namespace WinDouYin.Controls;

/// <summary>
/// 「作者作品」右栏的一张卡。拿的是取数层原样的 <see cref="VideoCard"/>（点它要能直接换条，
/// 不能只剩一张封面），摊平出来的只有界面要用的几样：标题、封面、时长角标、置顶。
/// 「播放中」会随换条改，所以这一行要能通知——只此一处走 OneWay。
/// </summary>
public sealed partial class AuthorWorkRow(VideoCard card) : INotifyPropertyChanged
{
    private bool _playing;

    public VideoCard Card { get; } = card;

    public string Id => Card.Id;

    /// <summary>没标题的作品给一句占位，别留一行空白（图文帖的 desc 偶尔是空的）。</summary>
    public string Title => Card.Desc.Length > 0 ? Card.Desc : "（无标题）";

    public string Cover => Card.Cover;

    public string DurationText => Clock(Card.DurationMs);

    public Visibility DurationVisibility => Card.DurationMs > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility PinnedVisibility => Card.Pinned ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>正在放的那条，封面右上挂一枚「播放中」小标（整卡还有一圈强调色描边，见模板）。</summary>
    public Visibility PlayingVisibility => _playing ? Visibility.Visible : Visibility.Collapsed;

    public bool Playing
    {
        get => _playing;
        set
        {
            if (_playing == value)
            {
                return;
            }

            _playing = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PlayingVisibility)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>播放器那一套时长口径：不足一小时 m:ss，过了一小时 h:mm:ss。</summary>
    private static string Clock(int durationMs)
    {
        int total = Math.Max(0, durationMs) / 1000;
        int hours = total / 3600;
        int minutes = total % 3600 / 60;
        int seconds = total % 60;
        return hours > 0 ? $"{hours}:{minutes:00}:{seconds:00}" : $"{minutes}:{seconds:00}";
    }
}
