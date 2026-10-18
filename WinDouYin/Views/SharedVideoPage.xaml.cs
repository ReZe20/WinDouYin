using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using WinDouYin.Native;

namespace WinDouYin.Views;

/// <summary>分享卡点开后要喂给舞台的一条视频（详情接口解析出来的 NativeCard 摊平）。</summary>
public sealed record SharedVideo(
    string Id, string Source, string Cover, int Width, int Height, string Author, string Desc, string Avatar,
    int Digg, int Comment, int Collect, int Share, string TimeText, NativeQualities Qualities)
{
    /// <summary>导航参数还没下来时的占位，避免 x:Bind 先撞 null。</summary>
    public static SharedVideo Empty { get; } = new(
        string.Empty, string.Empty, string.Empty, 0, 0, string.Empty, string.Empty, string.Empty,
        0, 0, 0, 0, string.Empty, NativeQualities.Empty);

    public string DiggText => CountText.Format(Digg);

    public string CommentText => CountText.Format(Comment);

    public string CollectText => CountText.Format(Collect);

    public string ShareText => CountText.Format(Share);

    public static SharedVideo From(NativeCard card) => new(
        card.Id, card.Play, card.Cover, card.Width, card.Height, card.Author, card.Desc, card.Avatar,
        card.Digg, card.Comment, card.Collect, card.Share, RelativeTime.Format(card.CreateTime), card.Qualities);
}

public sealed record SharedReviewArgs(string Text, string Author, string CommentId, IReadOnlyList<ImageSource> Images, IReadOnlyList<ImageSource> Stickers)
{
    public bool HasAuthor => Author.Length > 0;
}

public sealed record SharedVideoArgs(SharedVideo Video, SharedReviewArgs? Review = null)
{
    public SharedVideoArgs() : this(SharedVideo.Empty)
    {
    }
}

/// <summary>面板向宿主请求打开分享卡时携带的数据。</summary>
public sealed record ShareOpenEventArgs(string VideoId, SharedReviewArgs? ReviewArgs = null);

/// <summary>
/// 聊天分享卡的视频详情页。舞台与主推荐页是同一个 <see cref="Controls.MfStageControl"/>，
/// 评论按钮、右排点赞/收藏/分享、清晰度菜单都照旧；本页只负责把详情数据接上。
/// 由主窗口 ContentFrame 导航进来（不再另开窗口），左上角返回走 Frame.GoBack。
/// </summary>
public sealed partial class SharedVideoPage : Page, INotifyPropertyChanged
{
    private SharedVideoArgs _args = new(SharedVideo.Empty);

    public SharedVideoPage()
    {
        InitializeComponent();
        Stage.Loaded += (_, _) => DispatcherQueue.TryEnqueue(TryOpenComments);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public SharedVideoArgs Args
    {
        get => _args;
        private set
        {
            _args = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Args)));
        }
    }

    public bool HasReview => Args.Review is not null
        && (Args.Review.Text.Length > 0 || Args.Review.Images.Count > 0 || Args.Review.Stickers.Count > 0);

    /// <summary>视频下架/不存在：Source 为空即判定，占位层盖住舞台。</summary>
    public bool IsTakenDown => string.IsNullOrEmpty(Args.Video.Source);

    public ViewModels.SettingsViewModel Settings { get; } = ((App)Microsoft.UI.Xaml.Application.Current).ViewModel;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not SharedVideoArgs args)
        {
            return;
        }

        Args = args;
        // 等 DPs 落下去再开评论，否则 MfStageControl 还拿着空 ItemId。
        DispatcherQueue.TryEnqueue(TryOpenComments);
    }

    private void TryOpenComments()
    {
        if (!string.IsNullOrEmpty(Stage.ItemId))
        {
            Stage.OpenCommentsPanelHighlight(Args.Review?.CommentId ?? string.Empty);
        }
    }

    private void OnBackClick(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack)
        {
            Frame.GoBack();
        }
        else
        {
            Frame.Navigate(typeof(ForYouPage));
        }
    }
}
