using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.ComponentModel;
using WinDouYin.Contracts;
using WinDouYin.Service;
using WinDouYin.ViewModels;

namespace WinDouYin.Controls;

/// <summary>
/// 登录这一块的容器。默认演的是 XAML 登录（<see cref="PassportLoginViewModel"/>）：
/// 隐藏铸罐把匿名身份补齐，协议层用纯 C# 出码/轮询/过验证；原生界面下方常驻
/// 「使用 WebView2 登录」入口，随时可切官方登录框（<see cref="LoginWebView"/>），
/// ec=7 时也会自动切。
///
/// 这里只做四件事：把隐藏 WebView2 的宿主交给 MintJar、把状态话铺上屏、按需挂/停官方登录框、
/// 分得清"重新登录"和"再加一个号"。
/// </summary>
public sealed partial class LoginPanel : UserControl
{
    public SettingsViewModel ViewModel { get; } = ((App)Application.Current).ViewModel;

    /// <summary>面板上的产品化登录状态机（XAML 绑定源）。</summary>
    public PassportLoginViewModel Passport { get; } = new();

    private readonly MintJar _mintJar;
    private LoginWebView? _web;
    private double _fitW;
    private double _fitH;
    private bool _addingAccount;
    private bool _startOnLoaded;

    /// <summary>登录成功后请宿主收起面板（居中面板用；内嵌的"我的"站没人听就没人听）。</summary>
    public event Action? DismissRequested;

    public LoginPanel()
    {
        InitializeComponent();
        _mintJar = new MintJar(MintHost);
        Passport.Attach(_mintJar);
        Passport.SessionReady += OnPassportSessionReady;
        Passport.WebFallbackRequested += OnWebFallbackRequested;
        Passport.PropertyChanged += OnPassportPropertyChanged;
        Loaded += OnLoaded;
    }

    /// <summary>
    /// 登录面板的 Restart 早于 ContentDialog.ShowAsync；此时 WebView2 还没有 XamlRoot，
    /// 起内核会直接失败。把"第一趟"押到 Loaded 之后，后续开合时面板已在树上，立即开始。
    /// </summary>
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_startOnLoaded)
        {
            return;
        }

        _startOnLoaded = false;
        _ = Passport.StartAsync();
    }

    /// <summary>宿主给的尺寸预算：官方登录框按登录卡片比例（726:483）缩放适配。</summary>
    public void FitTo(double maxW, double maxH)
    {
        _fitW = maxW;
        _fitH = maxH;
        _web?.FitTo(maxW, maxH);
    }

    /// <summary>宿主开的是"添加账号"面板：已登录也必须挂一趟新登录，登回来的号加进档案而不是顶掉当前号。</summary>
    public void BeginAddAccount() => _addingAccount = true;

    public void EndAddAccount() => _addingAccount = false;

    /// <summary>
    /// 浮层每次打开都重新开始一趟：上一回那张码多半已经过期，留着只会让人扫一张死码。
    /// 铸罐是懒的——20 分钟内的罐直接复用，过期/失败才重铸（见 MintJar）。
    /// </summary>
    public void Restart()
    {
        // UI 验收专用：--login-mock-face / WINDOUYIN_LOGIN_MOCK=face 停在手机刷脸二维码页；
        // --login-mock-verify / WINDOUYIN_LOGIN_MOCK=verify 停在三种验证方式选择页，
        // --login-mock-upsms / WINDOUYIN_LOGIN_MOCK=upsms 停在上行短信说明页，
        // --login-mock-send / WINDOUYIN_LOGIN_MOCK=send 停在发码等待态，
        // --login-mock / WINDOUYIN_LOGIN_MOCK=1 直接演到短信码阶段；都不碰后端。
        if (PassportLoginViewModel.MockFaceRequested)
        {
            _startOnLoaded = false;
            _web?.Stop();
            _ = Passport.StartMockFaceAsync();
            return;
        }

        if (PassportLoginViewModel.MockVerifyRequested)
        {
            _startOnLoaded = false;
            _web?.Stop();
            _ = Passport.StartMockVerifyAsync();
            return;
        }

        if (PassportLoginViewModel.MockUpSmsRequested)
        {
            _startOnLoaded = false;
            _web?.Stop();
            _ = Passport.StartMockUpSmsAsync();
            return;
        }

        if (PassportLoginViewModel.MockSendRequested)
        {
            _startOnLoaded = false;
            _web?.Stop();
            _ = Passport.StartMockSendAsync();
            return;
        }

        if (PassportLoginViewModel.MockRequested)
        {
            _startOnLoaded = false;
            _web?.Stop();
            _ = Passport.StartMockAsync();
            return;
        }

        if (ViewModel.LoginVM.IsLoggedIn && !_addingAccount)
        {
            // 已登录且不是来加号的，就没登录什么事：停掉旧轮询与官方登录框，只留状态话和"退出登录"
            _startOnLoaded = false;
            _web?.Stop();
            Passport.ShowLoggedIn(ViewModel.LoginVM.StatusText.Length > 0 ? ViewModel.LoginVM.StatusText : "已登录");
            return;
        }

        // 上一趟可能停在兜底网页上；重开面板从 XAML 登录重新走
        _web?.Stop();

        // 这里只先把兜底宿主藏起来。WebView2 必须等 ContentDialog 完成 Show、控件真正进可视树后
        // 再懒创建；在 ShowAsync() 之前预热时没有 XamlRoot，EnsureCoreWebView2Async 会完成但
        // 不交回 CoreWebView2，而且这个控件之后也无法靠重试救回来。
        ShowWebFallbackHost(false);

        if (!IsLoaded)
        {
            // ContentDialog 还没 Show：WebView2 没有 XamlRoot，等 Loaded 再铸。
            _startOnLoaded = true;
            return;
        }

        _ = Passport.StartAsync();
    }

    public void Cancel()
    {
        _startOnLoaded = false;
        Passport.Cancel();
        _web?.Stop();
    }

    private LoginWebView CreateWeb()
    {
        var view = new LoginWebView();
        if (_fitW > 0 && _fitH > 0)
        {
            view.FitTo(_fitW, _fitH);
        }

        // 登录态不能被"面板又打开了"这件事重启掉（Loaded 会跟着面板开合反复响）；加号那一趟除外。
        view.ShouldAutoStart = () => _addingAccount || !ViewModel.LoginVM.IsLoggedIn;
        view.SessionLanded += OnSessionLanded;
        view.Failed += msg => Passport.SetExternalNote("登录框起不来：" + msg);
        view.StatusChanged += note => Passport.SetExternalNote(note switch
        {
            _ when note.StartsWith("isolated", StringComparison.Ordinal) => "已裁出登录框 " + note.Split(' ')[1],
            _ when note.StartsWith("verify", StringComparison.Ordinal) => "需要二次验证：请按抖音提示用手机完成（这一步它要再扫一次码）",
            _ when note.StartsWith("pass", StringComparison.Ordinal) => "交给抖音的验证流程了：按它的提示继续完成即可",
            _ when note.StartsWith("no-modal", StringComparison.Ordinal) => "页面里还没有登录框，正试着把它点开",
            _ when note.Contains("err:", StringComparison.Ordinal) => "裁剪脚本出错：" + note,
            _ => note,
        });
        WebHost.Children.Add(view);
        return view;
    }

    private void OnWebFallbackRequested()
    {
        ShowWebFallbackHost(true);
        WebLog.Write(
            $"网页登录请求 · panelLoaded={IsLoaded} · root={(XamlRoot is null ? "null" : "ok")}"
            + $" · block={WebFallbackBlock.ActualWidth:0}x{WebFallbackBlock.ActualHeight:0}");
        _web ??= CreateWeb();
        _web.Restart();
    }

    private void ShowWebFallbackHost(bool show)
    {
        WebFallbackBlock.Opacity = show ? 1 : 0;
        WebFallbackBlock.IsHitTestVisible = show;
        if (show)
        {
            WebFallbackBlock.UpdateLayout();
        }
    }

    private void ResetWeb()
    {
        _web?.Shutdown();
        WebHost.Children.Clear();
        _web = null;
        WebLog.Write("网页登录控件已丢弃，准备新建");
    }

    private async void OnReload(object sender, RoutedEventArgs e) => await Passport.ReloadAsync();

    /// <summary>验证方式两颗动作按钮：按下即选中并请求验证，不再让用户另点“发送验证码”。</summary>
    private async void OnSelectMethod0(object sender, RoutedEventArgs e) => await Passport.ChooseMethodAsync(0);

    private async void OnSelectMethod1(object sender, RoutedEventArgs e) => await Passport.ChooseMethodAsync(1);

    private async void OnSelectMethod2(object sender, RoutedEventArgs e) => await Passport.ChooseMethodAsync(2);

    private async void OnSubmitCode(object sender, RoutedEventArgs e) => await Passport.SubmitCodeAsync();

    private async void OnResendCode(object sender, RoutedEventArgs e) => await Passport.ResendAsync();

    private async void OnConfirmUpSms(object sender, RoutedEventArgs e) => await Passport.ConfirmUpSmsAsync();

    private void OnCancelUpSms(object sender, RoutedEventArgs e) => Passport.CancelUpSms();

    private async void OnRefreshFace(object sender, RoutedEventArgs e) => await Passport.RefreshFaceAsync();

    private void OnCancelFace(object sender, RoutedEventArgs e) => Passport.CancelFace();

    /// <summary>短信码阶段一出现就把焦点放到第一格，省一次鼠标点击。</summary>
    private void OnPassportPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PassportLoginViewModel.Status) && Passport.IsCode)
        {
            CodeInput.DispatcherQueue.TryEnqueue(() => CodeInput.FocusFirst());
        }
    }

    private void OnWebFallback(object sender, RoutedEventArgs e) => Passport.UseWebFallback();

    private void OnWebReload(object sender, RoutedEventArgs e)
    {
        ShowWebFallbackHost(true);
        ResetWeb();
        _web = CreateWeb();
        _web.Restart();
    }

    /// <summary>关闭登录面板（换号/退出登录在账号菜单里，不在这张登录卡上）。</summary>
    private void OnClose(object sender, RoutedEventArgs e) => DismissRequested?.Invoke();

    /// <summary>产品化登录拿到整罐会话：落档、铺状态、收起面板。</summary>
    private async void OnPassportSessionReady(IReadOnlyList<SessionCookie> seeds)
    {
        bool ok;
        try
        {
            ok = await ViewModel.LoginVM.AdoptSessionAsync(seeds);
        }
        catch (Exception ex)
        {
            Passport.ShowAdoptFailed("登录落地失败：" + ex.Message);
            return;
        }

        if (ok)
        {
            Passport.SetExternalNote(ViewModel.LoginVM.StatusText);
            DismissRequested?.Invoke();
            return;
        }

        // 协议层说会话过了身份查询，但落档这一拍没认出 uid（服务端慢半拍/档案写失败）；
        // 或者"添加账号"失败回滚到了原号。此时 IsLoggedIn 可能仍是 true，不能拿它当成功判据。
        Passport.ShowAdoptFailed(ViewModel.LoginVM.StatusText);
    }

    /// <summary>官方登录框摸到 sessionid 之后走同一条落档路。</summary>
    private async void OnSessionLanded(IReadOnlyList<SessionCookie> seeds)
    {
        bool ok;
        try
        {
            ok = await ViewModel.LoginVM.AdoptSessionAsync(seeds);
        }
        catch (Exception ex)
        {
            Passport.SetExternalNote("登录落地失败：" + ex.Message);
            return;
        }

        Passport.SetExternalNote(ViewModel.LoginVM.StatusText);
        if (ok)
        {
            DismissRequested?.Invoke();
        }
    }
}
