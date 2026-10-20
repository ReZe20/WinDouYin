using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

using WinDouYin.Controls;
using WinDouYin.Native;

namespace WinDouYin.ViewModels;

/// <summary>
/// 登录这一趟的状态。出码、扫码、过验证全部交给 <see cref="LoginWebView"/>（真浏览器内核），
/// 这里只接它读回来的会话：灌进原生罐子、落盘、去问一次"我是谁"。
/// </summary>
public sealed partial class LoginViewModel : ObservableObject
{
    private readonly DispatcherQueue? _ui = DispatcherQueue.GetForCurrentThread();

    // AOT 收口：partial 属性替代字段式 [ObservableProperty]（MVVMTK0045），理由见 ForYouViewModel 同处注释。
    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsLoggedIn { get; set; }

    /// <summary>已登录且拿到了头像才换图，否则标题栏那格仍是 E710 圆框。</summary>
    [ObservableProperty]
    public partial ImageSource? Avatar { get; set; }

    /// <summary>登录上的那个账号叫什么。头像拿不到时，面板至少要说得出"登进来的是谁"。</summary>
    [ObservableProperty]
    public partial string Nickname { get; set; } = string.Empty;

    /// <summary>标题栏那格显示占位字形还是真头像。</summary>
    public bool IsGlyphVisible => Avatar is null;

    public bool IsAvatarVisible => Avatar is not null;

    /// <summary>
    /// 会话是从盘上灌回来的，所以启动流程要在还原之后回填一次登录态——这回是**真问服务端**的
    /// （罐里有 sessionid 不等于没过期，见 NativeFeed.LoginVerified）。
    /// </summary>
    public async Task RefreshLoginStateAsync()
    {
        await FeedService.Feed.RefreshLoginStateAsync();
        FeedService.SyncUsageAccount();   // 登录态这一问回来才拿到 uid：使用账本跟着换到/退出当前号

        // 真登录态为准；问不出来（null）才退回"罐里有没有 sessionid"
        IsLoggedIn = FeedService.Feed.LoginVerified ?? FeedService.Feed.IsLoggedIn;
        if (!IsLoggedIn && FeedService.Feed.IsLoggedIn)
        {
            StatusText = "登录已过期，重新登一次";
        }

        if (IsLoggedIn && Nickname.Length == 0)
        {
            _ = LoadSelfAsync();
        }
    }

    /// <summary>
    /// 登录框摸到 sessionid 之后的收尾：把官方罐子里那一整组 cookie 灌进我们自己的会话、落盘，
    /// 之后取数就完全是纯 C# 那条路了——WebView2 的活到这儿就结束了。
    /// **判"登上了没"以罐里那枚 sessionid 到没到为准**：刚登完这一发去问服务端，它偶尔还赶不上、
    /// 回一句"没登"——拿它当判据，登录面板就会赖着不关（2026-10-14 实测）。真登录态照旧在后台校正。
    /// </summary>
    public async Task AdoptSessionAsync(IReadOnlyList<CookieSeed> seeds)
    {
        FeedService.Feed.RestoreCookies(seeds);
        await FeedService.PersistSessionAsync();
        IsLoggedIn = FeedService.Feed.IsLoggedIn;
        StatusText = IsLoggedIn ? "登录成功" : "登录框里没有 sessionid，可能还卡在身份验证";
        if (IsLoggedIn)
        {
            // 换号后旧缓存要扔；新号的收藏夹趁用户还在看登录成功提示先取好
            FeedService.Feed.InvalidateCollects();
            FeedService.Feed.InvalidateIm();
            FeedService.PrefetchCollects();
            FeedService.PrefetchMessages();
            await LoadSelfAsync();
            _ = ReverifyLoginLaterAsync();
        }
    }

    /// <summary>刚登完服务端可能慢半拍：过两秒再问一次真登录态，问出来就记上（问不出来保持原样）。</summary>
    private async Task ReverifyLoginLaterAsync()
    {
        await Task.Delay(2000);
        await FeedService.Feed.RefreshLoginStateAsync();
        FeedService.SyncUsageAccount();
    }

    /// <summary>
    /// 退出登录。罐子、盘上那份一起清，头像昵称也退回占位状态。
    /// 登录框自己那个 profile 不在这里动——它每次开都是清的（见 LoginWebView），
    /// 不然"上一回登进来的号"会被它举着再送回来一次。
    /// </summary>
    public void SignOut()
    {
        FeedService.SignOut();
        IsLoggedIn = false;
        Nickname = string.Empty;
        Avatar = null;
        StatusText = "已退出登录";
    }

    /// <summary>
    /// 问一次"我是谁"：昵称直接上面板，头像走封面那套现成的取图+解码管线（BlurCover 自带缩解与缓存）。
    /// 这一发失败不该影响"已登录"这件事本身，所以只把状态话写清楚。
    /// </summary>
    private async Task LoadSelfAsync()
    {
        try
        {
            // 昵称/头像以用户资料接口为准（account/info/v2 的 name 是账号默认名，会跟主页显示不一致）；
            // 资料拿不到再退回 passport 的身份那条。
            NativeSelf self = await FeedService.Feed.Login.ProfileAsync(CancellationToken.None);
            if (self.Nickname.Length == 0)
            {
                self = await FeedService.Feed.Login.SelfAsync(CancellationToken.None);
            }

            if (self.Nickname.Length > 0)
            {
                Nickname = self.Nickname;
            }

            StatusText = Nickname.Length > 0 ? "已登录：" + Nickname : "已登录（账号信息没拿到）";

            if (self.AvatarUrl.Length == 0)
            {
                return;
            }

            string url = self.AvatarUrl;
            await RunOnUiAsync(async () =>
            {
                SoftwareBitmapSource? source = await BlurCover.LoadAvatarAsync(url);
                if (source is not null)
                {
                    Avatar = source;
                }
            });
        }
        catch
        {
            // 身份问不到就算了
        }
    }

    /// <summary>SoftwareBitmapSource 只能在 UI 线程构造，所以整段要挪过去等。</summary>
    private Task RunOnUiAsync(Func<Task> action)
    {
        if (_ui is null || _ui.HasThreadAccess)
        {
            return action();
        }

        var tcs = new TaskCompletionSource();
        _ui.TryEnqueue(async () =>
        {
            try
            {
                await action();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        return tcs.Task;
    }

    partial void OnAvatarChanged(ImageSource? value)
    {
        OnPropertyChanged(nameof(IsGlyphVisible));
        OnPropertyChanged(nameof(IsAvatarVisible));
    }
}
