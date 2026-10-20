using System.Linq;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using WinDouYin.Native;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 导航到用户主页带的两样：要打开谁的 <c>sec_uid</c>，以及来路给的昵称
/// （资料接口还没回来之前，头部靠它先占位；取到资料就以资料为准）。
/// </summary>
public sealed record UserProfileArgs(string SecUid, string Nickname = "");

/// <summary>
/// 用户主页（他人视角）：头部一份资料 + 「作品 / 推荐 / 喜欢」三档，作品下再分「作品 / 合集 / 短剧」。
/// 取数全部走纯 C# 那条通道（<see cref="UserProfileViewModel"/>），页面只管把账面交给系统控件画。
/// </summary>
public sealed partial class UserProfilePage : Page
{
    /// <summary>
    /// 宿主页面（推荐页 / 分享视频页 / 搜索页）用它导航到某个作者的主页：
    /// 入口散在三处，判据与失败日志就收在这一枚里，免得各处各写一遍。
    /// </summary>
    public static void Open(Frame frame, string secUid, string nickname = "")
    {
        if (secUid.Length == 0)
        {
            return;
        }

        if (!frame.Navigate(typeof(UserProfilePage), new UserProfileArgs(secUid, nickname)))
        {
            MfLog.Write("app: 用户主页导航失败 " + secUid);
        }
    }

    public UserProfileViewModel ViewModel { get; } = new();

    private string _secUid = string.Empty;
    private DispatcherQueueTimer? _tipTimer;
    private bool _openingMix;

    public UserProfilePage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        string secUid = e.Parameter switch
        {
            UserProfileArgs a => a.SecUid,
            string s => s,
            _ => string.Empty,
        };

        if (secUid.Length == 0 || string.Equals(secUid, _secUid, StringComparison.Ordinal))
        {
            return;   // 同一个人重复进来不重取（返回再进来也保住已经翻到的页）
        }

        _secUid = secUid;
        _ = ViewModel.LoadAsync(secUid);
    }

    /// <summary>滚到底（留 600px 提前量，照搜索页那档）就续当前这一页签的下一页。</summary>
    private void OnScrollChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        double room = PageScroll.ScrollableHeight - PageScroll.VerticalOffset - PageScroll.ViewportHeight;
        if (room < 600)
        {
            _ = ViewModel.LoadMoreAsync();
        }
    }

    private void OnTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        UserProfileTab tab = ReferenceEquals(sender.SelectedItem, LikesTabItem)
            ? UserProfileTab.Likes
            : ReferenceEquals(sender.SelectedItem, RecommendTabItem)
                ? UserProfileTab.Recommend
                : UserProfileTab.Works;
        _ = ViewModel.SelectTabAsync(tab);
    }

    private void OnSectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        UserProfileSection section = ReferenceEquals(sender.SelectedItem, SeriesSectionItem)
            ? UserProfileSection.Series
            : ReferenceEquals(sender.SelectedItem, MixSectionItem)
                ? UserProfileSection.Mix
                : UserProfileSection.Posts;
        _ = ViewModel.SelectSectionAsync(section);
    }

    /// <summary>点作品卡进视频页：上下文就用主页已经翻到的这批，滚轮能在里头前后切（照搜索页那条）。</summary>
    private void OnPostClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || id.Length == 0)
        {
            return;
        }

        UserProfilePostRow? row = ViewModel.Posts.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
        if (row is null)
        {
            return;
        }

        List<SharedVideoRef> context = ViewModel.Posts
            .Where(r => r.Id.Length > 0)
            .Select(r => new SharedVideoRef(r.Id, null))
            .ToList();

        if (!Frame.Navigate(typeof(SharedVideoPage), new SharedVideoArgs(VideoEntry.From(row.Card), null, context)))
        {
            MfLog.Write("app: 主页点开后导航失败 " + id);
        }
    }

    /// <summary>简介「更多 / 收起」：MaxLines 3 ↔ 不限（0）。</summary>
    private void OnSignatureToggle(object sender, RoutedEventArgs e) => ViewModel.ToggleSignature();

    /// <summary>自己的主页：关注数 → 关注列表。</summary>
    private void OnFollowingListClick(object sender, RoutedEventArgs e) =>
        Frame.Navigate(typeof(UserRelationPage), new UserRelationArgs(Followers: false));

    /// <summary>自己的主页：粉丝数 → 粉丝列表。</summary>
    private void OnFollowersListClick(object sender, RoutedEventArgs e) =>
        Frame.Navigate(typeof(UserRelationPage), new UserRelationArgs(Followers: true));

    /// <summary>
    /// 关注 / 取关：写链形状实测过（commit/follow/user · POST form type=1|0），
    /// 成功后账面会重取资料，以读回的 follow_status 为准（见 ViewModel）。
    /// </summary>
    private async void OnFollowClick(object sender, RoutedEventArgs e) => await ViewModel.ToggleFollowAsync();

    /// <summary>
    /// 分享主页：优先走 Windows 系统分享面板（<see cref="Service.SystemShare"/> 绑窗口句柄）；
    /// 拿不到窗口句柄就回退复制链接。链接是本页实测能直接开的
    /// <c>douyin.com/user/&lt;sec_uid&gt;</c>——视频那条 web_shorten 短链只对作品有效，不掺到这里。
    /// </summary>
    private void OnShareClick(object sender, RoutedEventArgs e)
    {
        string link = ViewModel.ShareUrl;
        if (link.Length == 0)
        {
            ShowTip("主页地址还没取到");
            return;
        }

        try
        {
            Microsoft.UI.Windowing.AppWindow window = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(
                XamlRoot.ContentIslandEnvironment.AppWindowId);
            IntPtr hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(window.Id);
            Service.SystemShare.Show(hwnd, ViewModel.Nickname + " 的抖音主页", link, "抖音用户主页");
            return;
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 系统分享主页失败，回退复制：" + ex.GetType().Name + " · " + ex.Message);
        }

        CopyText(link);
    }

    /// <summary>作品卡右键：复制长链（浏览器实测可直接开）。</summary>
    private void OnCopyVideoLink(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0)
        {
            CopyText("https://www.douyin.com/video/" + id);
        }
    }

    /// <summary>作品卡右键：交给系统浏览器打开。</summary>
    private async void OnOpenVideoInBrowser(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0)
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri("https://www.douyin.com/video/" + id));
        }
    }

    /// <summary>作品卡右键：复制作品 ID（调试/对账用）。</summary>
    private void OnCopyVideoId(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id } && id.Length > 0)
        {
            CopyText(id);
        }
    }

    private void CopyText(string text)
    {
        DataPackage pkg = new();
        pkg.SetText(text);
        Clipboard.SetContent(pkg);
        ShowTip("已复制：" + text);
    }

    /// <summary>
    /// 点合集卡：官方 /collection/{id}/1 实测就是 302 到 /video/{第一集 id}，所以这里先取逐集列表，
    /// 再把第一集交给标准视频页，上下文带本页集数——滚轮/连播能在合集里前后走。
    /// 短剧档的内容端点还没验，点了只给说明，不假装能开。
    /// </summary>
    private async void OnMixClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || id.Length == 0 || _openingMix)
        {
            return;
        }

        UserProfileMixRow? row = ViewModel.Mixes.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
        if (row is null)
        {
            return;
        }

        if (!row.IsMix)
        {
            ShowTip("短剧内容端点还没验，暂不能打开");
            return;
        }

        _openingMix = true;
        try
        {
            ShowTip("合集读取中…");
            NativeMixEpisodePage page = await Task.Run(() => FeedService.Feed.MixEpisodesAsync(id, 0, 20, CancellationToken.None));
            if (page.Items.Count == 0)
            {
                ShowTip("这个合集还没取到内容");
                return;
            }

            List<SharedVideoRef> context = page.Items
                .Where(static x => x.Card.Id.Length > 0)
                .Select(static x => new SharedVideoRef(x.Card.Id, null))
                .ToList();
            NativeMixEpisode first = page.Items[0];
            if (!Frame.Navigate(typeof(SharedVideoPage), new SharedVideoArgs(VideoEntry.From(first.Card), null, context)))
            {
                ShowTip("合集打开失败");
                MfLog.Write("app: 合集点开后导航失败 " + id);
            }
        }
        catch (Exception ex)
        {
            ShowTip("合集没打开：" + ex.Message);
            MfLog.Write("app: 合集打开失败 " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            _openingMix = false;
        }
    }

    private void OnBackClick(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack)
        {
            Frame.GoBack();
        }
    }

    /// <summary>页内轻提示：没有现成 Toast 帮手，就一枚自己收的文本（三秒后撤）。</summary>
    private void ShowTip(string text)
    {
        TipText.Text = text;
        TipText.Visibility = Visibility.Visible;
        _tipTimer ??= DispatcherQueue.GetForCurrentThread().CreateTimer();
        _tipTimer.Interval = TimeSpan.FromSeconds(3);   // DispatcherQueueTimer 默认不重复，没有 IsOneShot 这枚属性
        _tipTimer.Stop();
        _tipTimer.Tick -= OnTipExpired;
        _tipTimer.Tick += OnTipExpired;
        _tipTimer.Start();
    }

    private void OnTipExpired(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) =>
        TipText.Visibility = Visibility.Collapsed;
}
