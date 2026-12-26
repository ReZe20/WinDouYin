using System.Collections.ObjectModel;
using System.Runtime.InteropServices.WindowsRuntime;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using WinDouYin.Contracts;
using WinDouYin.Service;

namespace WinDouYin.ViewModels;

/// <summary>
/// 登录面板（XAML）的状态机：隐藏铸罐 → C# 出码/轮询 → 二次验证 → 会话落地。
/// 协议与闸门全在取数侧（<see cref="ISignIn"/> 的 Passport 那组方法）；这里只负责
/// "什么时候铸、什么时候轮、什么时候把按钮亮出来"。
///
/// 失败与人机验证都**不猜**：一律把 <see cref="ShowFallback"/> 打开，让人点
/// 「使用 WebView2 登录」走现有的官方登录框。
/// </summary>
public sealed partial class PassportLoginViewModel : ObservableObject
{
    private readonly DispatcherQueue? _ui = DispatcherQueue.GetForCurrentThread();

    private MintJar? _jar;
    private CancellationTokenSource? _cts;
    private long _generation;
    private int _faceEpoch;
    private bool _jarStale;
    private bool _completed;
    private bool _applying;
    private bool _acting;
    private bool _restartPending;
    private IReadOnlyList<SessionCookie>? _pendingSession;
    private CancellationTokenSource? _resendCts;
    private bool _mock;

    /// <summary>拿到整罐会话（已通过身份查询）。宿主据此 AdoptSessionAsync 落档。</summary>
    public event Action<IReadOnlyList<SessionCookie>>? SessionReady;

    /// <summary>本机处理不了：请宿主把现有的 LoginWebView 挂出来。</summary>
    public event Action? WebFallbackRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyPropertyChangedFor(nameof(IsWaiting))]
    [NotifyPropertyChangedFor(nameof(ShowQr))]
    [NotifyPropertyChangedFor(nameof(ShowQrBlock))]
    [NotifyPropertyChangedFor(nameof(ShowPlaceholder))]
    [NotifyPropertyChangedFor(nameof(Placeholder))]
    [NotifyPropertyChangedFor(nameof(IsVerify))]
    [NotifyPropertyChangedFor(nameof(IsCode))]
    [NotifyPropertyChangedFor(nameof(CanSend))]
    [NotifyPropertyChangedFor(nameof(CanChooseMethod))]
    [NotifyPropertyChangedFor(nameof(CanEditCode))]
    [NotifyPropertyChangedFor(nameof(CanResend))]
    [NotifyPropertyChangedFor(nameof(CanSubmitCode))]
    [NotifyPropertyChangedFor(nameof(ShowFallback))]
    [NotifyPropertyChangedFor(nameof(CanRetry))]
    [NotifyPropertyChangedFor(nameof(ShowStatusText))]
    [NotifyPropertyChangedFor(nameof(ShowVerifyChoices))]
    [NotifyPropertyChangedFor(nameof(IsSendingCode))]
    [NotifyPropertyChangedFor(nameof(ReloadLabel))]
    public partial PassportStatus Status { get; set; } = PassportStatus.Idle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowStatusText))]
    public partial string StatusText { get; set; } = string.Empty;

    /// <summary>验证码被服务端退回：保留六格内容并标红，允许在同一张码上重试。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowStatusText))]
    public partial bool IsCodeError { get; set; }

    /// <summary>验证码已通过，正在完成会话交割：整个登录面板只留加载指示。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNativeForm))]
    public partial bool IsFinalizing { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowQr))]
    [NotifyPropertyChangedFor(nameof(ShowPlaceholder))]
    public partial ImageSource? QrImage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSend))]
    [NotifyPropertyChangedFor(nameof(CanChooseMethod))]
    [NotifyPropertyChangedFor(nameof(SelectedMethod))]
    [NotifyPropertyChangedFor(nameof(UpSmsPhone))]
    [NotifyPropertyChangedFor(nameof(UpSmsPrompt))]
    [NotifyPropertyChangedFor(nameof(UpSmsContent))]
    [NotifyPropertyChangedFor(nameof(UpSmsDestination))]
    public partial int SelectedMethodIndex { get; set; } = -1;

    /// <summary>点了验证方式按钮、正在走选择+发码那一趟：按钮暂时锁住，避免连点。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChooseMethod))]
    [NotifyPropertyChangedFor(nameof(ShowVerifyChoices))]
    [NotifyPropertyChangedFor(nameof(IsSendingCode))]
    public partial bool IsChoosingMethod { get; set; }

    /// <summary>已选“发送短信验证”：界面换成上手发短信的说明页。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowVerifyChoices))]
    [NotifyPropertyChangedFor(nameof(ShowUpSms))]
    [NotifyPropertyChangedFor(nameof(ShowFooterActions))]
    [NotifyPropertyChangedFor(nameof(ShowStatusText))]
    [NotifyPropertyChangedFor(nameof(CanConfirmUpSms))]
    public partial bool IsUpSms { get; set; }

    /// <summary>已选“手机刷脸验证”：界面换成二维码和扫码说明。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowVerifyChoices))]
    [NotifyPropertyChangedFor(nameof(ShowFace))]
    [NotifyPropertyChangedFor(nameof(ShowFooterActions))]
    [NotifyPropertyChangedFor(nameof(ShowStatusText))]
    public partial bool IsFace { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFaceQr))]
    [NotifyPropertyChangedFor(nameof(ShowFaceQrLoading))]
    public partial ImageSource? FaceQrImage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFaceQrLoading))]
    public partial bool IsFacePolling { get; set; }

    [ObservableProperty]
    public partial string FaceStatusText { get; set; } = string.Empty;

    /// <summary>“我已发送”正在等服务端确认，按钮锁住。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirmUpSms))]
    [NotifyPropertyChangedFor(nameof(UpSmsConfirmLabel))]
    public partial bool IsConfirmingUpSms { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSubmitCode))]
    public partial string Code { get; set; } = string.Empty;

    /// <summary>验证码提交那一趟：按钮锁住，状态话在顶部滚动。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSubmitCode))]
    [NotifyPropertyChangedFor(nameof(CanEditCode))]
    [NotifyPropertyChangedFor(nameof(CanResend))]
    public partial bool IsSubmittingCode { get; set; }

    /// <summary>重发冷却：每次进入短信码阶段从 60 秒开始，归零后才允许再发。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanResend))]
    [NotifyPropertyChangedFor(nameof(ResendLabel))]
    public partial int ResendSeconds { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanResend))]
    public partial bool IsResendingCode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNativeVisible))]
    [NotifyPropertyChangedFor(nameof(ShowNativeForm))]
    public partial bool IsWebFallback { get; set; }

    /// <summary>服务端 ec=7（实测原文「访问太频繁」）正在退避：二维码保留，兜底链接亮出来。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFallback))]
    public partial bool IsThrottled { get; set; }

    /// <summary>服务端下发的验证方式。只有短信链有实录，别的选了会直接转兜底。</summary>
    public ObservableCollection<PassportMethod> Methods { get; } = [];

    /// <summary>验证方式改成三颗竖排按钮：这里只暴露文案与可见性，按钮本身在 XAML。</summary>
    public bool HasMethod0 => Methods.Count > 0;

    public bool HasMethod1 => Methods.Count > 1;

    public bool HasMethod2 => Methods.Count > 2;

    public string Method0Label => Methods.Count > 0 ? Methods[0].Label : "接收短信验证";

    public string Method1Label => Methods.Count > 1 ? Methods[1].Label : "其他验证方式";

    public string Method2Label => Methods.Count > 2 ? Methods[2].Label : "手机刷脸验证";

    /// <summary>验证方式按钮的行为图标：刷脸=相机、发送短信=发送、其余（接收/短信）=消息。</summary>
    public string Method0Glyph => MethodGlyph(0);

    public string Method1Glyph => MethodGlyph(1);

    public string Method2Glyph => MethodGlyph(2);

    /// <summary>验证方式按钮的第二行：一句话说明这一步要做什么。</summary>
    public string Method0Hint => MethodHint(0);

    public string Method1Hint => MethodHint(1);

    public string Method2Hint => MethodHint(2);

    public bool CanChooseMethod => IsVerify && !IsChoosingMethod;

    /// <summary>验证方式选择屏：发码请求期间让位给“正在发送”的等待态。</summary>
    public bool ShowVerifyChoices => IsVerify && HasMethod0 && !IsChoosingMethod && !IsUpSms && !IsFace;

    /// <summary>已按下验证方式、正在等服务端受理发码请求。</summary>
    public bool IsSendingCode => IsVerify && IsChoosingMethod;

    /// <summary>“发送短信验证”说明页。</summary>
    public bool ShowUpSms => IsVerify && IsUpSms;

    /// <summary>手机刷脸验证页。</summary>
    public bool ShowFace => IsVerify && IsFace;

    public bool ShowFaceQr => FaceQrImage is not null;

    public bool ShowFaceQrLoading => IsFacePolling && FaceQrImage is null;

    /// <summary>刷脸/上行短信页自己有取消和换方式入口，底部通用按钮不再重复。</summary>
    public bool ShowFooterActions => !IsFace && !IsUpSms;

    public PassportMethod? SelectedMethod =>
        SelectedMethodIndex >= 0 && SelectedMethodIndex < Methods.Count ? Methods[SelectedMethodIndex] : null;

    public string UpSmsPhone => SelectedMethod?.Mobile ?? string.Empty;

    public string UpSmsPrompt => UpSmsPhone.Length > 0
        ? $"请使用手机号 {UpSmsPhone} 发送短信验证"
        : "请使用本人手机号发送短信验证";

    public string UpSmsContent => SelectedMethod?.SmsContent is { Length: > 0 } content ? content : "—";

    public string UpSmsDestination => SelectedMethod?.ChannelMobile is { Length: > 0 } destination ? destination : "—";

    public string UpSmsConfirmLabel => IsConfirmingUpSms ? "正在确认…" : "我已发送";

    public bool CanConfirmUpSms => ShowUpSms && !IsConfirmingUpSms;

    public PassportLoginViewModel()
    {
        // Clear/Add 期间按钮文案和“第二颗是否要显示”跟着 Methods 走，不在 Apply 里手动挨个通知。
        Methods.CollectionChanged += (_, _) => NotifyMethodChoices();
    }

    private string MethodGlyph(int index)
    {
        if (index >= Methods.Count)
        {
            return "\uE8BD";
        }

        return Methods[index].Way switch
        {
            "face_verify" => "\uE722",             // 相机
            "mobile_up_sms_verify" => "\uE724",    // 发送
            _ => "\uE8BD",                         // 消息
        };
    }

    private string MethodHint(int index)
    {
        if (index >= Methods.Count)
        {
            return string.Empty;
        }

        return Methods[index].Way switch
        {
            "face_verify" => "用抖音 App 扫脸完成身份确认",
            "mobile_up_sms_verify" => "按页面提示用手机发送短信",
            "mobile_sms_verify" => "验证码将发送到绑定手机号",
            _ => "按提示完成验证",
        };
    }

    private void NotifyMethodChoices()
    {
        OnPropertyChanged(nameof(HasMethod0));
        OnPropertyChanged(nameof(HasMethod1));
        OnPropertyChanged(nameof(HasMethod2));
        OnPropertyChanged(nameof(Method0Label));
        OnPropertyChanged(nameof(Method1Label));
        OnPropertyChanged(nameof(Method2Label));
        OnPropertyChanged(nameof(Method0Glyph));
        OnPropertyChanged(nameof(Method1Glyph));
        OnPropertyChanged(nameof(Method2Glyph));
        OnPropertyChanged(nameof(Method0Hint));
        OnPropertyChanged(nameof(Method1Hint));
        OnPropertyChanged(nameof(Method2Hint));
        OnPropertyChanged(nameof(CanChooseMethod));
        OnPropertyChanged(nameof(ShowVerifyChoices));
        OnPropertyChanged(nameof(SelectedMethod));
        OnPropertyChanged(nameof(UpSmsPhone));
        OnPropertyChanged(nameof(UpSmsPrompt));
        OnPropertyChanged(nameof(UpSmsContent));
        OnPropertyChanged(nameof(UpSmsDestination));
        OnPropertyChanged(nameof(CanConfirmUpSms));
    }

    /// <summary>用户改动任意一格后撤掉红字和错误提示，恢复正常的码阶段状态话。</summary>
    partial void OnCodeChanged(string value)
    {
        if (!IsCodeError)
        {
            return;
        }

        IsCodeError = false;
        if (Status == PassportStatus.Code)
        {
            StatusText = "验证码已发送，请输入手机收到的 6 位数字";
        }
    }

    public bool IsBusy => Status == PassportStatus.Working;

    public bool IsWaiting => Status is PassportStatus.Waiting or PassportStatus.Scanned;

    /// <summary>登录已就绪/已登录时不必画那块 260 的码框；二次验证和短信码阶段直接收起。</summary>
    public bool ShowQrBlock => Status is PassportStatus.Working or PassportStatus.Waiting or PassportStatus.Scanned or PassportStatus.Expired;

    public bool ShowQr => QrImage is not null && IsWaiting;

    public bool ShowPlaceholder => ShowQrBlock && !ShowQr;

    public bool IsVerify => Status == PassportStatus.Verify;

    public bool IsCode => Status == PassportStatus.Code;

    public bool CanSend => Status == PassportStatus.Verify && SelectedMethodIndex >= 0;
    public bool CanSubmitCode => Status == PassportStatus.Code && !IsSubmittingCode
        && Code.Length == 6 && Code.All(static c => c is >= '0' and <= '9');

    public bool CanEditCode => IsCode && !IsSubmittingCode;

    public bool CanResend => Status == PassportStatus.Code && ResendSeconds <= 0 && !IsResendingCode && !IsSubmittingCode;

    public string ResendLabel => ResendSeconds > 0
        ? $"重新发送验证码（{ResendSeconds} 秒）"
        : "重新发送验证码";

    /// <summary>人机验证、协议失败、或验证材料不全都在这儿转浏览器——不猜、不硬撞。</summary>
    public bool ShowFallback => Status is PassportStatus.Challenge or PassportStatus.Refused
        || Status == PassportStatus.Verify && Methods.Count == 0
        || IsThrottled;

    public bool CanRetry => Status != PassportStatus.Confirmed && !IsBusy;

    public bool IsNativeVisible => !IsWebFallback;

    /// <summary>验证码通过、正在收尾时，整个表单让位给加载指示。</summary>
    public bool ShowNativeForm => IsNativeVisible && !IsFinalizing;

    /// <summary>错误提示已经占住顶部；二次验证由按钮上方的专用说明承担，不再叠一行状态话。</summary>
    public bool ShowStatusText => !IsCodeError
        && (Status != PassportStatus.Verify || IsUpSms)
        && StatusText.Length > 0;

    /// <summary>底部那颗刷新按钮的字面：扫描后进入二次验证时叫“重扫二维码”，其余时候是“刷新二维码”。</summary>
    public string ReloadLabel => IsVerify
        ? Strings.Get("LoginPanel_ReloadVerify/Content")
        : Strings.Get("LoginPanel_Reload/Content");

    /// <summary>二维码那格的占位话：转圈时也得让人知道在准备什么。</summary>
    public string Placeholder => Status switch
    {
        PassportStatus.Working => "正在加载登录二维码",
        PassportStatus.Idle => "准备登录…",
        PassportStatus.Waiting or PassportStatus.Scanned => "正在载入二维码…",
        PassportStatus.Expired => "二维码已过期，点“刷新二维码”",
        PassportStatus.Verify => "按提示完成验证",
        PassportStatus.Code => "在下面输入短信验证码",
        PassportStatus.Challenge => "需要安全验证",
        PassportStatus.Confirmed => "已登录",
        _ => "二维码不可用",
    };

    /// <summary>宿主持有的隐藏 WebView2 宿主面板（LoginPanel 的 MintHost）。</summary>
    internal void Attach(MintJar jar) => _jar = jar;

    /// <summary>
    /// 面板每次打开都从这一步开始：罐子 20 分钟内可复用，过期/失败会在这个调用里重铸。
    /// 取消上一次的轮询与协议状态，绝不把上一张死码接着演。
    /// </summary>
    public async Task StartAsync()
    {
        if (_acting)
        {
            // 上一趟还在收尾（多半是刚被 Cancel）：记一笔，等它 finally 里再接这一趟。
            _restartPending = true;
            return;
        }

        if (_jar is null)
        {
            Fail("登录内核还没准备好，改用浏览器登录");
            return;
        }

        _acting = true;
        try
        {
            await StartCoreAsync();
        }
        finally
        {
            ReleaseActing();
        }
    }

    /// <summary>
    /// 纯 UI 验收入口：命令行 <c>--login-mock</c> 或环境变量 <c>WINDOUYIN_LOGIN_MOCK=1</c>
    /// 直接停在短信码阶段，不铸罐、不出码、不发短信。只用于调界面，不会登录任何账号。
    /// </summary>
    public static bool MockRequested =>
        Environment.GetEnvironmentVariable("WINDOUYIN_LOGIN_MOCK") == "1"
        || Environment.GetCommandLineArgs().Any(static a => a == "--login-mock");

    /// <summary>UI 验收专用：直接停在“验证码正在发送”的二次验证等待态，不请求任何接口。</summary>
    public static bool MockSendRequested =>
        string.Equals(Environment.GetEnvironmentVariable("WINDOUYIN_LOGIN_MOCK"), "send", StringComparison.OrdinalIgnoreCase)
        || Environment.GetCommandLineArgs().Any(static a => a == "--login-mock-send");

    /// <summary>UI 验收专用：直接停在上行短信说明页，用服务端样本形状的伪数据演示。</summary>
    public static bool MockUpSmsRequested =>
        string.Equals(Environment.GetEnvironmentVariable("WINDOUYIN_LOGIN_MOCK"), "upsms", StringComparison.OrdinalIgnoreCase)
        || Environment.GetCommandLineArgs().Any(static a => a == "--login-mock-upsms");

    /// <summary>UI 验收专用：直接停在三种验证方式的竖排选择页。</summary>
    public static bool MockVerifyRequested =>
        string.Equals(Environment.GetEnvironmentVariable("WINDOUYIN_LOGIN_MOCK"), "verify", StringComparison.OrdinalIgnoreCase)
        || Environment.GetCommandLineArgs().Any(static a => a == "--login-mock-verify");

    /// <summary>UI 验收专用：直接停在手机刷脸二维码页，画一张可扫的样张。</summary>
    public static bool MockFaceRequested =>
        string.Equals(Environment.GetEnvironmentVariable("WINDOUYIN_LOGIN_MOCK"), "face", StringComparison.OrdinalIgnoreCase)
        || Environment.GetCommandLineArgs().Any(static a => a == "--login-mock-face");

    public Task StartMockAsync()
    {
        Cancel();
        _mock = true;
        IsWebFallback = false;
        IsCodeError = false;
        IsFinalizing = false;
        ResetFaceState();
        IsUpSms = false;
        IsConfirmingUpSms = false;
        QrImage = null;
        Code = string.Empty;
        Methods.Clear();
        SelectedMethodIndex = -1;
        Status = PassportStatus.Code;
        StatusText = "验证码已发送，请输入手机收到的 6 位数字";
        StartResendCooldown();
        return Task.CompletedTask;
    }

    /// <summary>发送验证码等待态的 UI 样张：方法按钮收起，只留转圈和一句书面提示。</summary>
    public Task StartMockSendAsync()
    {
        Cancel();
        _mock = true;
        IsWebFallback = false;
        IsCodeError = false;
        IsFinalizing = false;
        QrImage = null;
        Code = string.Empty;
        Methods.Clear();
        Methods.Add(new PassportMethod("mobile_sms_verify", "短信验证码"));
        Methods.Add(new PassportMethod("mobile_up_sms_verify", "发送短信验证"));
        SelectedMethodIndex = 0;
        ResetFaceState();
        Status = PassportStatus.Verify;
        StatusText = "正在发送验证码，请稍候。";
        IsChoosingMethod = true;
        return Task.CompletedTask;
    }

    /// <summary>发送短信验证说明页的样张：号码、短信正文与上行号码都按服务端下发字段展示。</summary>
    public Task StartMockUpSmsAsync()
    {
        Cancel();
        _mock = true;
        IsWebFallback = false;
        IsCodeError = false;
        IsFinalizing = false;
        QrImage = null;
        Code = string.Empty;
        Methods.Clear();
        Methods.Add(new PassportMethod("mobile_sms_verify", "短信验证码", "190******25"));
        Methods.Add(new PassportMethod("mobile_up_sms_verify", "发送短信验证", "190******25", "YZ", "10691859839103"));
        SelectedMethodIndex = 1;
        ResetFaceState();
        Status = PassportStatus.Verify;
        StatusText = string.Empty;
        IsUpSms = true;
        IsChoosingMethod = false;
        IsConfirmingUpSms = false;
        return Task.CompletedTask;
    }

    /// <summary>三种验证方式的竖排选择页样张；不连后端，只用于检查按钮层级。</summary>
    public Task StartMockVerifyAsync()
    {
        Cancel();
        _mock = true;
        IsWebFallback = false;
        IsCodeError = false;
        IsFinalizing = false;
        QrImage = null;
        Code = string.Empty;
        Methods.Clear();
        Methods.Add(new PassportMethod("mobile_sms_verify", "接收短信验证", "190******25"));
        Methods.Add(new PassportMethod("mobile_up_sms_verify", "发送短信验证", "190******25", "YZ", "10691859839103"));
        Methods.Add(new PassportMethod("face_verify", "手机刷脸验证"));
        SelectedMethodIndex = -1;
        ResetFaceState();
        Status = PassportStatus.Verify;
        StatusText = string.Empty;
        IsUpSms = false;
        IsChoosingMethod = false;
        IsConfirmingUpSms = false;
        return Task.CompletedTask;
    }

    /// <summary>手机刷脸二维码样张；只画本地 QR，不请求服务端。</summary>
    public async Task StartMockFaceAsync()
    {
        Cancel();
        _mock = true;
        IsWebFallback = false;
        IsCodeError = false;
        IsFinalizing = false;
        IsUpSms = false;
        IsConfirmingUpSms = false;
        QrImage = null;
        Code = string.Empty;
        Methods.Clear();
        Methods.Add(new PassportMethod("mobile_sms_verify", "接收短信验证", "190******25"));
        Methods.Add(new PassportMethod("mobile_up_sms_verify", "发送短信验证", "190******25", "YZ", "10691859839103"));
        Methods.Add(new PassportMethod("face_verify", "手机刷脸验证"));
        SelectedMethodIndex = 2;
        IsFace = true;
        IsFacePolling = false;
        FaceStatusText = "请使用抖音App扫描二维码完成刷脸验证。";
        Status = PassportStatus.Verify;
        StatusText = string.Empty;
        await SetFaceQrAsync("aweme://aweme/cert/verify?scene=account_login&cert_app_id=1&flow=face&ticket=mock-face&ignore_result=true");
    }

    /// <summary>
    /// 一趟异步动作收尾：放掉 _acting；如果期间有人按了"重新出码"，在这里接上。
    /// 不能只在 StartAsync 里接——短信/验证码那两趟也会被 Reload 撞上。
    /// </summary>
    private void ReleaseActing()
    {
        _acting = false;
        if (_restartPending)
        {
            _restartPending = false;
            _ = StartAsync();
        }
    }

    private async Task StartCoreAsync()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;
        long gen = ++_generation;
        _completed = false;
        _applying = false;
        _pendingSession = null;
        _mock = false;
        StopResendCooldown();
        IsResendingCode = false;
        IsSubmittingCode = false;
        IsWebFallback = false;
        IsCodeError = false;
        IsFinalizing = false;
        IsThrottled = false;
        IsChoosingMethod = false;
        IsUpSms = false;
        IsConfirmingUpSms = false;
        ResetFaceState();
        QrImage = null;
        Code = string.Empty;
        Methods.Clear();
        SelectedMethodIndex = -1;
        Status = PassportStatus.Working;
        StatusText = "正在准备浏览器登录环境…";

        try
        {
            MintJar jar = _jar!;
            if (_jarStale)
            {
                jar.Invalidate();
            }

            MintOutcome mint = await jar.EnsureAsync(_jarStale, ct);
            if (gen != _generation) return;
            if (!mint.Ok)
            {
                _jarStale = true;
                Fail(mint.Note);
                return;
            }

            _jarStale = false;
            _jar.ResetLoginGuard();
            Douyin.Feed.SignIn.SetPassportGuardSource(_jar);
            StatusText = "正在加载登录二维码…";
            PassportTicket ticket = await Douyin.Feed.SignIn.BeginPassportAsync(mint.Cookies, mint.Sample, ct);
            if (gen != _generation) return;
            Apply(ticket);
            if (ticket.ErrorCode == 7)
            {
                // 纯协议出码已经被风控判成 ec=7 时，继续在 XAML 面板里等只会反复撞限流。
                // 这条错误正是官方 WebView2 登录框能兜住的场景，直接切过去，别让用户再点一次。
                _jarStale = true;
                UseWebFallback();
                return;
            }

            if (ticket.Status == PassportStatus.Confirmed)
            {
                await CompleteAsync(ticket.Session, gen, ct);
            }
            else if (ticket.Status is PassportStatus.Waiting or PassportStatus.Scanned)
            {
                _ = PollLoopAsync(gen, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (gen == _generation) Fail("登录起不来：" + ex.Message);
        }
    }

    /// <summary>重新出码（过期/服务端换码/想换一张）。罐失效时会重铸。</summary>
    public Task ReloadAsync() => IsBusy ? Task.CompletedTask : StartAsync();

    /// <summary>点验证方式按钮：短信验证码走发码等待，发送短信验证走上行短信说明页。</summary>
    public async Task ChooseMethodAsync(int index)
    {
        if (!CanChooseMethod || index < 0 || index >= Methods.Count)
        {
            return;
        }

        if (Methods[index].Way == "mobile_up_sms_verify")
        {
            await BeginUpSmsAsync(index);
            return;
        }

        if (Methods[index].Way == "face_verify")
        {
            await BeginFaceAsync(index);
            return;
        }

        // 目前只有短信链有实录；别的验证方式按下就直达官方登录框，不再让用户多点一次兜底链接。
        if (Methods[index].Way != "mobile_sms_verify")
        {
            UseWebFallback();
            return;
        }

        SelectedMethodIndex = index;
        await SendCodeAsync();
    }

    /// <summary>切到“发送短信验证”说明页：先把协议侧的方式选中，界面只展示服务端下发的号码与短信正文。</summary>
    public async Task BeginUpSmsAsync(int index)
    {
        if (_acting || index < 0 || index >= Methods.Count)
        {
            return;
        }

        _acting = true;
        try
        {
            CancellationToken ct = _cts?.Token ?? CancellationToken.None;
            long gen = _generation;
            SelectedMethodIndex = index;
            IsUpSms = true;
            IsCodeError = false;
            StatusText = string.Empty;
            try
            {
                PassportTicket selected = await Douyin.Feed.SignIn.SelectPassportMethodAsync(Methods[index].Way, ct);
                if (gen != _generation) return;
                if (selected.Status != PassportStatus.Verify)
                {
                    IsUpSms = false;
                    Apply(selected);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                IsUpSms = false;
                if (gen == _generation) Fail("发送短信验证没准备好：" + ex.Message);
            }
        }
        finally
        {
            _acting = false;
            ReleaseActing();
        }
    }

    /// <summary>用户确认已按提示发出上行短信：服务端确认后继续登录交割。</summary>
    public async Task ConfirmUpSmsAsync()
    {
        if (_acting || !ShowUpSms || IsConfirmingUpSms)
        {
            return;
        }

        _acting = true;
        try
        {
            IsConfirmingUpSms = true;
            StatusText = "正在确认短信验证，请稍候。";
            if (_mock)
            {
                await Task.Delay(800);
                StatusText = "伪数据：已收到发送动作（不会真的验证）";
                return;
            }

            CancellationToken ct = _cts?.Token ?? CancellationToken.None;
            long gen = _generation;
            try
            {
                PassportTicket ticket = await Douyin.Feed.SignIn.ConfirmPassportUpSmsAsync(ct);
                if (gen != _generation) return;

                if (ticket.Status == PassportStatus.Verify)
                {
                    IsUpSms = true;
                    StatusText = ticket.Note;
                    return;
                }

                IsUpSms = false;
                if (ticket.Status is PassportStatus.Confirmed or PassportStatus.Waiting or PassportStatus.Scanned)
                {
                    IsFinalizing = true;
                }

                Apply(ticket);
                if (ticket.Status == PassportStatus.Confirmed)
                {
                    await CompleteAsync(ticket.Session, gen, ct);
                }
                else if (ticket.Status is PassportStatus.Waiting or PassportStatus.Scanned)
                {
                    _ = PollLoopAsync(gen, ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (gen == _generation) Fail("确认短信验证失败：" + ex.Message);
            }
        }
        finally
        {
            IsConfirmingUpSms = false;
            _acting = false;
            ReleaseActing();
        }
    }

    /// <summary>从上行短信说明页退回验证方式选择；不重新出码，也不发送任何请求。</summary>
    public void CancelUpSms()
    {
        if (!IsUpSms)
        {
            return;
        }

        IsUpSms = false;
        IsConfirmingUpSms = false;
        SelectedMethodIndex = -1;
        StatusText = string.Empty;
    }

    /// <summary>选中手机刷脸验证：先取 auth_ticket，再把 aweme:// 深链画成二维码。</summary>
    public async Task BeginFaceAsync(int index)
    {
        if (_acting || index < 0 || index >= Methods.Count)
        {
            return;
        }

        _acting = true;
        try
        {
            CancellationToken ct = _cts?.Token ?? CancellationToken.None;
            long gen = _generation;
            int epoch = ++_faceEpoch;
            SelectedMethodIndex = index;
            IsUpSms = false;
            IsFace = true;
            IsFacePolling = true;
            FaceQrImage = null;
            FaceStatusText = "正在获取刷脸二维码…";
            StatusText = string.Empty;
            try
            {
                PassportTicket selected = await Douyin.Feed.SignIn.SelectPassportMethodAsync(Methods[index].Way, ct);
                if (gen != _generation) return;
                if (selected.Status != PassportStatus.Verify)
                {
                    IsFace = false;
                    IsFacePolling = false;
                    Apply(selected);
                    return;
                }

                PassportTicket ticket = await Douyin.Feed.SignIn.BeginPassportFaceAsync(ct);
                if (gen != _generation) return;
                if (ticket.Status != PassportStatus.Verify || ticket.FacePayload.Length == 0)
                {
                    IsFace = false;
                    IsFacePolling = false;
                    Apply(ticket);
                    return;
                }

                FaceStatusText = "请使用抖音App扫描二维码完成刷脸验证。";
                await SetFaceQrAsync(ticket.FacePayload);
                _ = FacePollLoopAsync(gen, epoch, ct);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                IsFace = false;
                IsFacePolling = false;
                if (gen == _generation) Fail("刷脸验证没准备好：" + ex.Message);
            }
        }
        finally
        {
            _acting = false;
            ReleaseActing();
        }
    }

    /// <summary>刷脸二维码有效期内每 3 秒问一次结果；服务端给出 ticket 后接回登录交割。</summary>
    private async Task FacePollLoopAsync(long gen, int epoch, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && gen == _generation && epoch == _faceEpoch && IsFace)
            {
                await Task.Delay(3000, ct);
                if (ct.IsCancellationRequested || gen != _generation || epoch != _faceEpoch || !IsFace)
                {
                    break;
                }

                PassportTicket ticket = await Douyin.Feed.SignIn.PollPassportFaceAsync(ct);
                if (gen != _generation || epoch != _faceEpoch) return;

                if (ticket.Status == PassportStatus.Verify)
                {
                    FaceStatusText = ticket.Note.Length > 0 ? ticket.Note : "等待手机完成刷脸验证…";
                    continue;
                }

                if (ticket.Status == PassportStatus.Expired)
                {
                    FaceQrImage = null;
                    IsFacePolling = false;
                    FaceStatusText = ticket.Note.Length > 0 ? ticket.Note : "刷脸二维码已失效，请重新获取。";
                    return;
                }

                IsFace = false;
                IsFacePolling = false;
                if (ticket.Status == PassportStatus.Confirmed)
                {
                    IsFinalizing = true;
                    Apply(ticket);
                    await CompleteAsync(ticket.Session, gen, ct);
                    return;
                }

                Apply(ticket);
                if (ticket.Status is PassportStatus.Waiting or PassportStatus.Scanned)
                {
                    _ = PollLoopAsync(gen, ct);
                }

                return;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (gen == _generation)
            {
                IsFace = false;
                IsFacePolling = false;
                Fail("刷脸验证失败：" + ex.Message);
            }
        }
    }

    /// <summary>重新取一张刷脸二维码；真实链路重新走 auth_ticket，伪数据只重画同一张样张。</summary>
    public async Task RefreshFaceAsync()
    {
        if (!IsFace || _acting)
        {
            return;
        }

        if (_mock)
        {
            FaceStatusText = "请使用抖音App扫描二维码完成刷脸验证。";
            await SetFaceQrAsync("aweme://aweme/cert/verify?scene=account_login&cert_app_id=1&flow=face&ticket=mock-face&ignore_result=true");
            return;
        }

        await BeginFaceAsync(SelectedMethodIndex);
    }

    /// <summary>从刷脸页退回验证方式选择；轮询循环会在下一次循环发现 IsFace=false 后退出。</summary>
    public void CancelFace()
    {
        if (!IsFace)
        {
            return;
        }

        IsFace = false;
        IsFacePolling = false;
        FaceQrImage = null;
        FaceStatusText = string.Empty;
        SelectedMethodIndex = -1;
        StatusText = string.Empty;
        _faceEpoch++;
    }

    private void ResetFaceState()
    {
        _faceEpoch++;
        IsFace = false;
        IsFacePolling = false;
        FaceQrImage = null;
        FaceStatusText = string.Empty;
    }

    private async Task SetFaceQrAsync(string payload)
    {
        await RunOnUiAsync(async () =>
        {
            try
            {
                using var generator = new QRCodeGenerator();
                using QRCodeData data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.Q);
                byte[] png = new PngByteQRCode(data).GetGraphic(8);
                using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await stream.WriteAsync(png.AsBuffer());
                stream.Seek(0);
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(stream);
                FaceQrImage = bitmap;
            }
            catch
            {
                FaceStatusText = "二维码生成失败，请重新获取。";
            }
        });
    }

    /// <summary>选验证方式并请求短信。发送是用户显式动作，面板不会自动发。</summary>
    public async Task SendCodeAsync()
    {
        if (_acting || Status != PassportStatus.Verify || SelectedMethodIndex < 0 || SelectedMethodIndex >= Methods.Count)
        {
            return;
        }

        _acting = true;
        try
        {
            CancellationToken ct = _cts?.Token ?? CancellationToken.None;
            long gen = _generation;
            IsChoosingMethod = true;
            StatusText = "正在按所选方式请求验证…";
            try
            {
                PassportMethod method = Methods[SelectedMethodIndex];
                PassportTicket selected = await Douyin.Feed.SignIn.SelectPassportMethodAsync(method.Way, ct);
                if (gen != _generation) return;
                Apply(selected);
                if (selected.Status == PassportStatus.Confirmed)
                {
                    await CompleteAsync(selected.Session, gen, ct);
                    return;
                }

                if (selected.Status != PassportStatus.Verify || !selected.CanSend)
                {
                    return;
                }

                StatusText = "正在为本次扫码身份请求验证短信…";
                PassportTicket sent = await Douyin.Feed.SignIn.SendPassportCodeAsync(ct);
                if (gen != _generation) return;
                Apply(sent);
                if (sent.Status == PassportStatus.Confirmed)
                {
                    await CompleteAsync(sent.Session, gen, ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (gen == _generation) Fail("短信请求失败：" + ex.Message);
            }
        }
        finally
        {
            IsChoosingMethod = false;
            ReleaseActing();
        }
    }

    /// <summary>重发验证码：冷却归零后才可点；成功后重新从 60 秒开始冷却。</summary>
    public async Task ResendAsync()
    {
        if (_acting || !CanResend)
        {
            return;
        }

        _acting = true;
        try
        {
            IsResendingCode = true;
            IsCodeError = false;
            StatusText = "正在重新发送验证码…";
            try
            {
                if (_mock)
                {
                    await Task.Delay(500);
                    StartResendCooldown();
                    StatusText = "伪数据：验证码已重新发送";
                    return;
                }

                CancellationToken ct = _cts?.Token ?? CancellationToken.None;
                long gen = _generation;
                PassportTicket ticket = await Douyin.Feed.SignIn.ResendPassportCodeAsync(ct);
                if (gen != _generation) return;
                if (ticket.Status is PassportStatus.Code or PassportStatus.Challenge)
                {
                    Apply(ticket);
                }
                else
                {
                    // 重发失败不代表这张码废了：保留六格输入和已输入的码，只把服务端原话铺上去。
                    StatusText = "重新发送失败：" + ticket.Note;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Fail("重新发送验证码失败：" + ex.Message);
            }
        }
        finally
        {
            IsResendingCode = false;
            ReleaseActing();
        }
    }

    /// <summary>校验六位码；通过后接着轮询交割。</summary>
    public async Task SubmitCodeAsync()
    {
        if (_acting || !CanSubmitCode)
        {
            return;
        }

        _acting = true;
        try
        {
            if (_mock)
            {
                IsSubmittingCode = true;
                IsCodeError = false;
                await Task.Delay(600);

                // 伪数据只演“码通过 → 加载 → 回到可关闭的码页”；
                // 码错与否必须由真实 passport 回执决定，不再用 000000 之类的本地约定。
                IsFinalizing = true;
                await Task.Delay(1500);
                IsFinalizing = false;
                StatusText = "伪数据：验证码已通过（不会真的登录）";
                return;
            }

            CancellationToken ct = _cts?.Token ?? CancellationToken.None;
            long gen = _generation;
            IsSubmittingCode = true;
            IsCodeError = false;
            StatusText = "正在校验验证码…";
            try
            {
                PassportTicket ticket = await Douyin.Feed.SignIn.ValidatePassportCodeAsync(Code, ct);
                if (gen != _generation) return;

                if (ticket.CodeRejected)
                {
                    IsCodeError = true;
                    StatusText = "验证码不正确，请核对后重新输入。";
                    return;
                }

                // 码已通过：后续还要取写接口钥匙/等轮询交割，整张表单先让位给加载指示。
                if (ticket.Status is PassportStatus.Confirmed or PassportStatus.Waiting or PassportStatus.Scanned)
                {
                    IsFinalizing = true;
                }

                Apply(ticket);
                if (ticket.Status == PassportStatus.Confirmed)
                {
                    await CompleteAsync(ticket.Session, gen, ct);
                }
                else if (ticket.Status is PassportStatus.Waiting or PassportStatus.Scanned)
                {
                    _ = PollLoopAsync(gen, ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (gen == _generation) Fail("验证码校验失败：" + ex.Message);
            }
        }
        finally
        {
            IsSubmittingCode = false;
            ReleaseActing();
        }
    }

    /// <summary>转可见 WebView2：停掉本条轮询，宿主挂出官方登录框。</summary>
    public void UseWebFallback()
    {
        _cts?.Cancel();
        _generation++;
        _restartPending = false;
        Douyin.Feed.SignIn.ResetPassport();
        Douyin.Feed.SignIn.SetPassportGuardSource(null);
        _jar?.ReleaseLoginPage();
        IsWebFallback = true;
        IsFinalizing = false;
        IsCodeError = false;
        IsUpSms = false;
        IsConfirmingUpSms = false;
        ResetFaceState();
        StatusText = "已改用官方登录窗口";
        WebFallbackRequested?.Invoke();
    }

    /// <summary>面板关闭/换号：停轮询、放协议罐，不动已登录会话。</summary>
    public void Cancel()
    {
        _cts?.Cancel();
        _generation++;
        _restartPending = false;
        _completed = false;
        _pendingSession = null;
        _mock = false;
        StopResendCooldown();
        IsResendingCode = false;
        IsSubmittingCode = false;
        IsChoosingMethod = false;
        IsFinalizing = false;
        IsCodeError = false;
        IsUpSms = false;
        IsConfirmingUpSms = false;
        ResetFaceState();
        Douyin.Feed.SignIn.ResetPassport();
        Douyin.Feed.SignIn.SetPassportGuardSource(null);
        _jar?.ReleaseLoginPage();
    }

    /// <summary>已登录且不是来加号的：不用出码，只把面板上的状态话换成当前号。</summary>
    public void ShowLoggedIn(string note)
    {
        Cancel();
        IsWebFallback = false;
        IsFinalizing = false;
        IsCodeError = false;
        IsUpSms = false;
        IsConfirmingUpSms = false;
        ResetFaceState();
        QrImage = null;
        Code = string.Empty;
        Methods.Clear();
        SelectedMethodIndex = -1;
        Status = PassportStatus.Idle;
        StatusText = note;
    }

    /// <summary>可见登录框自己的状态话（隔离/验证/失败）也走这一格，别再戳 TextBlock。</summary>
    public void SetExternalNote(string note) => StatusText = note;

    /// <summary>
    /// 会话拿到了但落档失败（服务端慢半拍、认不出 uid、回滚）：不能让面板停在 Confirmed 上
    /// 既不能重试也不能兜底——退到 Refused，重试/浏览器两条路都重新亮出来。
    /// </summary>
    public void ShowAdoptFailed(string note)
    {
        IsFinalizing = false;
        IsCodeError = false;
        IsUpSms = false;
        IsConfirmingUpSms = false;
        ResetFaceState();
        Status = PassportStatus.Refused;
        StatusText = note;
    }

    private async Task PollLoopAsync(long gen, CancellationToken ct)
    {
        TimeSpan delay = TimeSpan.FromMilliseconds(7000);
        try
        {
            while (!ct.IsCancellationRequested && gen == _generation)
            {
                if (Status is not (PassportStatus.Waiting or PassportStatus.Scanned))
                {
                    break;
                }

                await Task.Delay(delay, ct);
                if (ct.IsCancellationRequested || gen != _generation)
                {
                    break;
                }

                PassportTicket ticket = await Douyin.Feed.SignIn.PollPassportAsync(ct);
                if (gen != _generation) return;
                Apply(ticket);
                if (ticket.ErrorCode == 7)
                {
                    // 出码/扫码任一阶段遇到 ec=7 都别再退避重试：浏览器登录是同一趟会话的兜底，
                    // 继续留在原生面板只会把二维码耗到过期。
                    _jarStale = true;
                    UseWebFallback();
                    return;
                }

                if (ticket.Status == PassportStatus.Confirmed)
                {
                    await CompleteAsync(ticket.Session, gen, ct);
                    return;
                }

                delay = TimeSpan.FromMilliseconds(7000);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (gen == _generation) Fail("轮询失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 会话已经确认：先用新会话借隐藏页把 guard 写钥匙取回来，再交给宿主落档。
    /// 这是产品化登录与官方登录框唯一的“登录落地”差异——少了它，写接口会带着旧票/旧 msToken 出门，
    /// 第一次私信发送就可能回 KICK，把刚登上的会话踢掉。
    /// </summary>
    private async Task CompleteAsync(IReadOnlyList<SessionCookie>? session, long gen, CancellationToken ct)
    {
        session ??= _pendingSession;
        _pendingSession = null;
        if (_completed || session is not { Count: > 0 })
        {
            return;
        }

        _completed = true;
        // 实验开关：WINDOUYIN_SKIP_ADOPT=1 时不跑「收养」（登录后开页采集 guard 材料），
        // 用来验证写接口是否真的不需要它（2026-11-17 铸罐已退场，这一格在盘）。
        bool skipAdopt = Environment.GetEnvironmentVariable("WINDOUYIN_SKIP_ADOPT") == "1";
        bool guardOk = _jar?.LoginGuardCaptured == true;
        _jar?.ReleaseLoginPage();
        Douyin.Feed.SignIn.SetPassportGuardSource(null);
        if (_jar is not null && !skipAdopt && !guardOk)
        {
            StatusText = "正在取回写接口用的浏览器钥匙…";
            guardOk = await _jar.CaptureGuardAsync(session, ct);
            if (gen != _generation) return;
        }

        if (_jar is not null && !skipAdopt && !guardOk)
        {
            StatusText = "登录成功；写接口钥匙没取到，聊天/弹幕可能被拒";
        }

        _cts?.Cancel();
        SessionReady?.Invoke(session);
    }

    /// <summary>
    /// 把回执铺到界面。注意：这里是**唯一**改 Status/Methods/QrImage 的地方，
    /// 派生可见性都靠 <see cref="Status"/> 的通知，不在代码里戳控件。
    /// </summary>
    private void Apply(PassportTicket ticket)
    {
        if (_applying) return;
        _applying = true;
        try
        {
            if (ticket.Status == PassportStatus.Code)
            {
                IsCodeError = false;
            }
            else if (ticket.Status != PassportStatus.Verify)
            {
                IsUpSms = false;
            }

            if (IsFinalizing && ticket.Status is not (PassportStatus.Confirmed or PassportStatus.Waiting or PassportStatus.Scanned))
            {
                // 码已通过但后续交割失败/改走挑战：把加载指示收回，让失败状态和兜底入口可见。
                IsFinalizing = false;
            }

            Status = ticket.Status;
            StatusText = ticket.Status == PassportStatus.Code
                ? "验证码已发送，请输入手机收到的 6 位数字"
                : ticket.Note;
            if (ticket.Status == PassportStatus.Code)
            {
                StartResendCooldown();
            }
            else
            {
                StopResendCooldown();
            }

            IsThrottled = ticket.ErrorCode == 7;

            if (ticket.Png is { Length: > 0 })
            {
                _ = SetQrAsync(ticket.Png);
            }

            if (ticket.Methods is { } methods)
            {
                Methods.Clear();
                foreach (PassportMethod method in methods)
                {
                    Methods.Add(method);
                }

                // 优先把有实录的短信方式选中；服务端若把别的排第一，别让用户一按就撞兜底。
                int preferred = -1;
                for (int i = 0; i < Methods.Count; i++)
                {
                    if (Methods[i].Way == "mobile_sms_verify")
                    {
                        preferred = i;
                        break;
                    }
                }

                SelectedMethodIndex = preferred >= 0 ? preferred : Methods.Count > 0 ? 0 : -1;
                OnPropertyChanged(nameof(ShowFallback));
            }

            if (ticket.Status == PassportStatus.Confirmed && ticket.Session is { Count: > 0 } session && !_completed)
            {
                // 真正的会话交割在 CompleteAsync：先用新会话借隐藏页把 guard 写钥匙取回来，
                // 再让宿主 AdoptSessionAsync 落档；否则会沿用上一个号的旧票/旧 msToken，私信发送回 KICK。
                _pendingSession = session;
            }
        }
        finally
        {
            _applying = false;
        }
    }

    private void Fail(string note)
    {
        IsFinalizing = false;
        IsCodeError = false;
        IsUpSms = false;
        IsConfirmingUpSms = false;
        Status = PassportStatus.Refused;
        StatusText = note;
    }

    /// <summary>进入短信码阶段就锁 60 秒，按钮文案由 ResendLabel 每秒刷新。</summary>
    private void StartResendCooldown()
    {
        _resendCts?.Cancel();
        _resendCts?.Dispose();
        _resendCts = new CancellationTokenSource();
        ResendSeconds = 60;
        _ = CountdownAsync(_resendCts.Token);
    }

    private async Task CountdownAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && ResendSeconds > 0)
            {
                await Task.Delay(1000, ct);
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                if (_ui is null || _ui.HasThreadAccess)
                {
                    ResendSeconds = Math.Max(0, ResendSeconds - 1);
                }
                else
                {
                    _ui.TryEnqueue(() => ResendSeconds = Math.Max(0, ResendSeconds - 1));
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void StopResendCooldown()
    {
        _resendCts?.Cancel();
        _resendCts?.Dispose();
        _resendCts = null;
        ResendSeconds = 0;
    }

    private async Task SetQrAsync(byte[] png)
    {
        await RunOnUiAsync(async () =>
        {
            try
            {
                using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await stream.WriteAsync(png.AsBuffer());
                stream.Seek(0);
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(stream);
                QrImage = bitmap;
            }
            catch
            {
                // 解不动就不画码；状态话会说明下一步
            }
        });
    }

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
}
