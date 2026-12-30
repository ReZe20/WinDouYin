using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using System.ComponentModel;
using Windows.Foundation;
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
/// 分得清"重新登录"和"再加一个号"；换阶段时再给面板做尺寸和进场的过渡动画。
/// </summary>
public sealed partial class LoginPanel : UserControl, IVisibleLoginHost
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

    // 换阶段时的尺寸动画：宽高从旧内容量到的值长到新内容的自然尺寸。
    private string _stageKey = string.Empty;
    private int _stageAnimGen;
    private bool _stageClipHooked;
    private RectangleGeometry? _stageClipGeometry;
    private double _stageTargetW;
    private double _stageTargetH;

    /// <summary>登录成功后请宿主收起面板（居中面板用；内嵌的"我的"站没人听就没人听）。</summary>
    public event Action? DismissRequested;

    public LoginPanel()
    {
        InitializeComponent();
        _mintJar = new MintJar(MintHost);
        Passport.Attach(_mintJar, this);
        Passport.SessionReady += OnPassportSessionReady;
        Passport.WebFallbackRequested += OnWebFallbackRequested;
        Passport.PropertyChanged += OnPassportPropertyChanged;
        Loaded += OnLoaded;
    }

    internal void UseInlineLayout()
    {
        PanelTitle.Visibility = Visibility.Collapsed;
        CloseButton.Visibility = Visibility.Collapsed;
        FooterActions.Orientation = Orientation.Horizontal;
        QrBlock.Width = QrBlock.Height = 224;
        WebFallbackButton.Content = Strings.Get("Onboarding_WebLogin");
    }

    /// <summary>
    /// 登录面板的 Restart 早于 ContentDialog.ShowAsync；此时 WebView2 还没有 XamlRoot，
    /// 起内核会直接失败。把"第一趟"押到 Loaded 之后，后续开合时面板已在树上，立即开始。
    /// </summary>
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 面板重新进树时让当前阶段也有一次进场机会（mock-verify 直接停在验证页时尤其需要）。
        _stageKey = string.Empty;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, AnimateStageIfNeeded);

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
    /// 铸罐是懒的——20 分钟内的罐直接复用，过期/失败才重铸（见插件 DouyinMint）。
    /// </summary>
    public void Restart()
    {
        // 同一时刻可能有多枚 LoginPanel（主窗浮层 / 向导内嵌）：谁被打开就把平台服务重新绑到它身上，
        // 这样插件的可见登录框与隐藏铸罐页都落在当前这块面板里。
        Passport.Attach(_mintJar, this);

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
        StopStageAnimation();
    }

    private LoginWebView CreateWeb()
    {
        var view = new LoginWebView();
        if (_fitW > 0 && _fitH > 0)
        {
            view.FitTo(_fitW, _fitH);
        }

#if HAS_UNO
        // Skia 档不走插件的可见页原语（那边没有 WebView2 内核），登录仍由本档 LoginWebView 的本机采集链自己跑
        view.ShouldAutoStart = () => _addingAccount || !ViewModel.LoginVM.IsLoggedIn;
#endif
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
#if HAS_UNO
        _web.Restart();
#endif
    }

    // ── IVisibleLoginHost：宿主只把可见 WebView2 的原子动作转给登录框壳；编排在插件 ──

    Task<HiddenPageResult> IVisibleLoginHost.ShowVisiblePageAsync(CancellationToken ct)
    {
        ShowWebFallbackHost(true);
        _web ??= CreateWeb();
        _web.ResetForRun();
        return _web.EnsureStartedAsync(ct);
    }

    Task IVisibleLoginHost.CloseVisiblePageAsync()
    {
        ShowWebFallbackHost(false);
        _web?.Stop();
        return Task.CompletedTask;
    }

    Task IVisibleLoginHost.NavigateVisibleAsync(string url, CancellationToken ct) =>
        _web is null ? Task.CompletedTask : _web.NavigateAsync(url, ct);

    Task IVisibleLoginHost.AddVisibleInitScriptAsync(string script, CancellationToken ct) =>
        _web is null ? Task.CompletedTask : _web.AddInitScriptAsync(script, ct);

    Task<string> IVisibleLoginHost.ExecuteVisibleScriptAsync(string script, CancellationToken ct) =>
        _web is null ? Task.FromResult("\"\"") : _web.ExecuteScriptAsync(script, ct);

    Task<IReadOnlyList<SessionCookie>> IVisibleLoginHost.ReadVisibleCookiesAsync(string url, CancellationToken ct) =>
        _web is null ? Task.FromResult<IReadOnlyList<SessionCookie>>([]) : _web.ReadCookiesAsync(url, ct);

    Task IVisibleLoginHost.ClearVisibleCookiesAsync(CancellationToken ct) =>
        _web is null ? Task.CompletedTask : _web.ClearCookiesAsync(ct);

    void IVisibleLoginHost.SetVisibleOverlay(string hint, bool revealed) => _web?.SetOverlay(hint, revealed);

    private void ShowWebFallbackHost(bool show)
    {
        WebFallbackBlock.Opacity = show ? 1 : 0;
        WebFallbackBlock.IsHitTestVisible = show;
        if (show)
        {
            WebFallbackBlock.UpdateLayout();
        }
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

    /// <summary>短信码阶段一出现就把焦点放到输入框，省一次鼠标点击。</summary>
    private void OnPassportPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PassportLoginViewModel.Status) && Passport.IsCode)
        {
            CodeInput.DispatcherQueue.TryEnqueue(() => CodeInput.Focus(FocusState.Programmatic));
        }

        // 可见 WebView2 兜底窗的开、关都跟插件状态走：插件置 IsWebFallback=false（重开原生流程/已登录）
        // 就把兜底窗收掉；要开则走 WebFallbackRequested 那一条。
        if (e.PropertyName == nameof(PassportLoginViewModel.IsWebFallback) && !Passport.IsWebFallback)
        {
            ShowWebFallbackHost(false);
            _web?.Stop();
        }

        AnimateStageIfNeeded();
    }

    /// <summary>
    /// 面板换阶段（二维码 / 验证方式 / 刷脸 / 上行短信 / 短信码 / 收尾 / 网页兜底）时：
    /// 先把旧尺寸按住，等一拍让新内容完成绑定和测量，再把宽高动画到新内容量到的自然尺寸。
    /// </summary>
    private void AnimateStageIfNeeded()
    {
        string key = CurrentStageKey();
        if (string.Equals(key, _stageKey, StringComparison.Ordinal))
        {
            return;
        }

        _stageKey = key;
        if (!IsLoaded)
        {
            return;
        }

        // 进入验证选择页时先把整块按到起点，等下面延迟的那一拍再开演；
        // 否则绑定先把新块画出来一帧，再被动画拽回去，会看到一下跳。
        VerifyBlockEnter.Stop();
        VerifyBlock.Opacity = 1;
        VerifyShift.Y = 0;
        if (key == "verify" && VerifyBlock.Visibility == Visibility.Visible)
        {
            VerifyBlock.Opacity = 0;
            VerifyShift.Y = 8;
        }

        int gen = ++_stageAnimGen;
        double fromW = StageHost.ActualWidth;
        double fromH = StageHost.ActualHeight;
        if (fromW < 1 || fromH < 1)
        {
            // 还没完成首布局：别把验证块按在 0 透明上，清回空键等下一拍再算。
            VerifyBlock.Opacity = 1;
            VerifyShift.Y = 0;
            _stageKey = string.Empty;
            return;
        }

        StageSizeGrow.Stop();
        StageHost.Width = fromW;
        StageHost.Height = fromH;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (gen != _stageAnimGen)
            {
                return;
            }

            if (key == "verify")
            {
                PlayVerifyEnter();
            }

            AnimateStageTo(fromW, fromH);
        });
    }

    private string CurrentStageKey()
    {
        if (Passport.IsWebFallback)
        {
            return "web";
        }

        if (Passport.IsFinalizing)
        {
            return "finalizing";
        }

        if (Passport.IsFace)
        {
            return "face";
        }

        if (Passport.IsUpSms)
        {
            return "up-sms";
        }

        if (Passport.IsCode)
        {
            return "code";
        }

        if (Passport.IsVerify)
        {
            return Passport.ShowVerifyChoices ? "verify" : "verify-busy";
        }

        return Passport.Status is PassportStatus.Working or PassportStatus.Waiting
            or PassportStatus.Scanned or PassportStatus.Expired
            ? "qr"
            : Passport.Status.ToString();
    }

    private void AnimateStageTo(double fromW, double fromH)
    {
        FrameworkElement active = Passport.IsWebFallback
            ? WebFallbackBlock
            : Passport.IsFinalizing
                ? FinalizingBlock
                : NativeBlock;

        if (active.Visibility != Visibility.Visible)
        {
            StageHost.Width = double.NaN;
            StageHost.Height = double.NaN;
            return;
        }

        double maxW = 600;
        double maxH = 900;
        if (XamlRoot is { } root && root.Size.Width > 200 && root.Size.Height > 200)
        {
            maxW = Math.Max(200, root.Size.Width - 160);
            maxH = Math.Max(200, root.Size.Height - 120);
        }

        // 新内容在不受旧尺寸约束的前提下量一次；量完把基值摆回旧尺寸，下一拍才开始长。
        active.Measure(new Size(maxW, maxH));
        Size target = active.DesiredSize;
        StageHost.Width = fromW;
        StageHost.Height = fromH;
        StageHost.UpdateLayout();

        if (target.Width < 1 || target.Height < 1)
        {
            StageHost.Width = double.NaN;
            StageHost.Height = double.NaN;
            return;
        }

        if (Math.Abs(target.Width - fromW) < 0.5 && Math.Abs(target.Height - fromH) < 0.5)
        {
            StageHost.Width = double.NaN;
            StageHost.Height = double.NaN;
            return;
        }

        _stageTargetW = target.Width;
        _stageTargetH = target.Height;

        var width = (DoubleAnimation)StageSizeGrow.Children[0];
        var height = (DoubleAnimation)StageSizeGrow.Children[1];
        width.From = fromW;
        width.To = target.Width;
        height.From = fromH;
        height.To = target.Height;

        StageSizeGrow.Stop();
        Storyboard.SetTarget(width, StageHost);
        Storyboard.SetTarget(height, StageHost);
        StageSizeGrow.Completed -= OnStageSizeCompleted;
        StageSizeGrow.Completed += OnStageSizeCompleted;
        BeginStageClip();
        StageSizeGrow.Begin();
    }

    private void PlayVerifyEnter()
    {
        if (VerifyBlock.Visibility != Visibility.Visible)
        {
            VerifyBlock.Opacity = 1;
            VerifyShift.Y = 0;
            return;
        }

        VerifyBlockEnter.Stop();
        VerifyBlock.Opacity = 1;
        VerifyShift.Y = 0;
        Storyboard.SetTarget(VerifyBlockEnter.Children[0], VerifyBlock);
        Storyboard.SetTarget(VerifyBlockEnter.Children[1], VerifyShift);
        VerifyBlockEnter.Begin();
    }

    private void OnStageSizeCompleted(object? sender, object e)
    {
        // 先把基值落到终点，再停表交回自动尺寸；直接 Stop 会先弹回旧基值，收尾那一帧会跳。
        StageHost.Width = _stageTargetW;
        StageHost.Height = _stageTargetH;
        StageSizeGrow.Stop();
        StageHost.Width = double.NaN;
        StageHost.Height = double.NaN;
        EndStageClip();
    }

    private void StopStageAnimation()
    {
        _stageAnimGen++;
        StageSizeGrow.Stop();
        VerifyBlockEnter.Stop();
        VerifyBlock.Opacity = 1;
        VerifyShift.Y = 0;
        StageHost.Width = double.NaN;
        StageHost.Height = double.NaN;
        EndStageClip();
    }

    /// <summary>收放这 220ms 里按帧把根格裁剪成当下尺寸，新内容不会先从旧尺寸里溢出来。</summary>
    private void BeginStageClip()
    {
        if (_stageClipHooked)
        {
            return;
        }

        _stageClipHooked = true;
        _stageClipGeometry = new RectangleGeometry();
        StageHost.Clip = _stageClipGeometry;
        CompositionTarget.Rendering += OnStageClipFrame;
    }

    private void OnStageClipFrame(object? sender, object e)
    {
        if (_stageClipGeometry is null)
        {
            return;
        }

        _stageClipGeometry.Rect = StageHost.ActualWidth > 0 && StageHost.ActualHeight > 0
            ? new Rect(0, 0, StageHost.ActualWidth, StageHost.ActualHeight)
            : new Rect(0, 0, 0, 0);
    }

    private void EndStageClip()
    {
        if (!_stageClipHooked)
        {
            return;
        }

        _stageClipHooked = false;
        CompositionTarget.Rendering -= OnStageClipFrame;
        StageHost.Clip = null;
        _stageClipGeometry = null;
    }

    private void OnWebFallback(object sender, RoutedEventArgs e) => Passport.UseWebFallback();

    private void OnWebReload(object sender, RoutedEventArgs e)
    {
        // 兜底窗的重开也交回插件决定：插件会重新置状态并抬 WebFallbackRequested，宿主只管照做。
        Passport.UseWebFallback();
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

}
