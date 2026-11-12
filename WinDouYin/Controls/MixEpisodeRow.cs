using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinDouYin.Contracts;

namespace WinDouYin.Controls;

/// <summary>
/// 右侧「合集」页里的一行：封面缩略 + 集号 + 标题 + 时长 + 点赞数 + 这一集的卡片。
/// <para><see cref="Card"/> 留着是给"点哪一集"用的——宿主换条要的是整张卡片（推荐流要把它插进账上）。
/// 一个合集最多百来集，一行只多几百字节的字符串；清晰度表与播放地址本来就在卡片里，
/// 这一份是**必须**留的，不然点一下还得再打一发详情。</para>
/// <para>封面解码到 208 宽（显示 104，2 倍封顶）：卡片自带的是 720×720，逐行原图解码在百来集的列表里太肥。</para>
/// </summary>
public sealed class MixEpisodeRow : INotifyPropertyChanged
{
    /// <summary>封面显示宽 104，按 2 倍解码。</summary>
    private const int CoverDecodeWidth = 208;

    private bool _current;

    public MixEpisodeRow(int number, VideoCard card)
    {
        Number = number;
        NumberText = "第 " + number + " 集";
        Title = card.Desc.Length > 0 ? card.Desc : "第 " + number + " 集";
        DurationText = Format(card.DurationMs);
        DiggText = card.Digg > 0 ? CountText.FormatCnCompact(card.Digg) : string.Empty;
        DiggVisibility = card.Digg > 0 ? Visibility.Visible : Visibility.Collapsed;
        Cover = card.Cover.Length > 0 ? Decode(card.Cover) : null;
        Card = card;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>集号（服务端 item_id_to_episode 给的那个，1 基）。</summary>
    public int Number { get; }

    /// <summary>左列文案「第 N 集」。</summary>
    public string NumberText { get; }

    /// <summary>标题；空的时候退回「第 N 集」（列表里不留一行空白）。</summary>
    public string Title { get; }

    /// <summary>右列时长（mm:ss）；0 就不显示。</summary>
    public string DurationText { get; }

    /// <summary>点赞数（中文档「45.9万」）；0 就不摆那一行。</summary>
    public string DiggText { get; }

    public Visibility DiggVisibility { get; }

    /// <summary>封面缩略（104×58 显示，解码 208 宽）；卡片没封面时为 null，模板里露出占位块。</summary>
    public ImageSource? Cover { get; }

    /// <summary>点这一行要播的那条（宿主拿它换台）。</summary>
    public VideoCard Card { get; }

    /// <summary>XAML 里 <c>Tag</c> 绑它就等于绑整行（点击时从 Tag 取回 Card）。</summary>
    public MixEpisodeRow Self => this;

    /// <summary>这一集是不是正在放的那条（换条时由舞台重摆，见 MfStageControl.SyncMixCurrent）。</summary>
    public bool IsCurrent
    {
        get => _current;
        set
        {
            if (_current == value)
            {
                return;
            }

            _current = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCurrent)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentVisibility)));
        }
    }

    /// <summary>当前集那层"播放中"遮罩与行底色的显隐（与 <see cref="IsCurrent"/> 同一笔）。</summary>
    public Visibility CurrentVisibility => _current ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>时长：分:秒，超过一小时的按 h:mm:ss。</summary>
    private static string Format(int ms)
    {
        if (ms <= 0)
        {
            return string.Empty;
        }

        int total = ms / 1000;
        int h = total / 3600;
        int m = total % 3600 / 60;
        int s = total % 60;
        return h > 0 ? $"{h}:{m:D2}:{s:D2}" : $"{m:D2}:{s:D2}";
    }

    /// <summary>封面走与主页卡同一份磁盘缓存；解码宽度封在 208。</summary>
    private static BitmapImage Decode(string url)
    {
        var bitmap = new BitmapImage { DecodePixelWidth = CoverDecodeWidth };
        bitmap.UriSource = ImageDiskCache.Resolve(url);
        return bitmap;
    }
}
