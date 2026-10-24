using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinDouYin.Contracts;

namespace WinDouYin.ViewModels;

/// <summary>
/// 音乐页的数据面：music/detail 一发拿标题/作者/封面/音频地址（2026-10-24 实测：
/// 这条端点在 a_bogus 之后要补 verifyFp/fp 再 webSign 才回 200，见 <see cref="WinDouYin.Native.NativeFeed.MusicDetailAsync"/>）。
/// 取失败只把原话放进状态栏，不弹窗。
/// </summary>
public sealed class MusicDetailViewModel : INotifyPropertyChanged
{
    private string _status = string.Empty;
    private MusicTrack _track = new(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, 0);

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>详情本体；Audio 为空 = 没取到，播放与复制都不该动手。</summary>
    public MusicTrack Track => _track;

    public bool HasAudio => _track.Audio.Length > 0;

    /// <summary>封面转成图像源；详情没回来前由页面先用入口块带来的那张垫着。</summary>
    public ImageSource? CoverImage => _track.Cover.Length > 0
        ? new BitmapImage(new Uri(_track.Cover))
        : null;

    public string TitleText => _track.Title.Length > 0 ? _track.Title : "未知音乐";

    public string AuthorText => _track.Author;

    public Visibility AuthorVisibility => _track.Author.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string StatusText => _status;

    /// <summary>入口块带来的封面先垫上（详情没回来前页面就有图）；详情一到就被覆盖。</summary>
    public void SetPreviewCover(string cover)
    {
        if (HasAudio || cover.Length == 0 || _track.Cover == cover)
        {
            return;
        }

        _track = _track with { Cover = cover };
        Raise(nameof(CoverImage));
    }

    /// <summary>取一发详情。已在放的歌不重复取（同 id 直接复用上次结果）。</summary>
    public async Task LoadAsync(string musicId)
    {
        if (musicId.Length == 0)
        {
            _status = "这条没带上音乐 id";
            Raise(nameof(StatusText));
            return;
        }

        if (_track.Id == musicId && HasAudio)
        {
            return;
        }

        _status = "载入中…";
        Raise(nameof(StatusText));

        string error = string.Empty;
        MusicTrack track;
        try
        {
            track = await Task.Run(() => Douyin.Feed.MusicDetailAsync(musicId, CancellationToken.None));
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 音乐详情失败 " + ex.Message);
            error = ex.Message;
            track = new MusicTrack(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, 0);
        }

        if (error.Length > 0)
        {
            _status = "音乐详情没读回来：" + error;
        }
        else if (track.Audio.Length == 0)
        {
            _status = "这条音乐没给音频地址";
        }
        else
        {
            _status = string.Empty;
            _track = track;
        }

        Raise(nameof(StatusText));
        Raise(nameof(Track));
        Raise(nameof(HasAudio));
        Raise(nameof(CoverImage));
        Raise(nameof(TitleText));
        Raise(nameof(AuthorText));
        Raise(nameof(AuthorVisibility));
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
