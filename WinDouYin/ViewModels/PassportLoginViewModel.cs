using System.ComponentModel;
using System.Runtime.InteropServices.WindowsRuntime;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinDouYin.Contracts;
using WinDouYin.Service;

namespace WinDouYin.ViewModels;

/// <summary>
/// 宿主登录面板的薄适配层：不再自己跑登录状态机（已搬进插件 <see cref="ILoginFlow"/>），
/// 只把插件给的 <see cref="LoginFlowDescriptor"/> 快照映射成 LoginPanel 原来的绑定属性，
/// 并把用户动作（刷新/选方式/输码/兜底/取消）转回插件。
/// </summary>
public sealed partial class PassportLoginViewModel : ObservableObject
{
    private readonly DispatcherQueue? _ui = DispatcherQueue.GetForCurrentThread();
    private ILoginFlow? _flow;
    private ILoginHostServices? _services;
    private LoginFlowUiState _state = new();
    private ImageSource? _qrImage;
    private ImageSource? _faceQrImage;
    private byte[]? _lastQrBytes;
    private byte[]? _lastFaceBytes;
    private string _code = "";
    private bool _mock;

    public event Action<IReadOnlyList<SessionCookie>>? SessionReady;
    public event Action? WebFallbackRequested;

    public static bool MockRequested => Env("WINDOUYIN_LOGIN_MOCK") == "1" || Args("--login-mock");
    public static bool MockSendRequested => Env("WINDOUYIN_LOGIN_MOCK").Equals("send", StringComparison.OrdinalIgnoreCase) || Args("--login-mock-send");
    public static bool MockUpSmsRequested => Env("WINDOUYIN_LOGIN_MOCK").Equals("upsms", StringComparison.OrdinalIgnoreCase) || Args("--login-mock-upsms");
    public static bool MockVerifyRequested => Env("WINDOUYIN_LOGIN_MOCK").Equals("verify", StringComparison.OrdinalIgnoreCase) || Args("--login-mock-verify");
    public static bool MockFaceRequested => Env("WINDOUYIN_LOGIN_MOCK").Equals("face", StringComparison.OrdinalIgnoreCase) || Args("--login-mock-face");

    private static string Env(string name) => Environment.GetEnvironmentVariable(name) ?? "";
    private static bool Args(string arg) => Environment.GetCommandLineArgs().Any(a => a == arg);

    internal void Attach(MintJar jar, IVisibleLoginHost? visible = null)
    {
#if !HAS_UNO
        _services = new HostLoginServices(jar, _ui, visible);
#endif
        HookFlow();
    }

    private void HookFlow()
    {
        ILoginFlow? flow = Douyin.Feed as ILoginFlow;
        if (ReferenceEquals(flow, _flow))
        {
            AttachServices();
            return;
        }

        if (_flow is not null)
        {
            _flow.ViewChanged -= OnFlowViewChanged;
            _flow.SessionReady -= OnFlowSessionReady;
            _flow.WebFallbackRequested -= OnFlowWebFallback;
        }

        _flow = flow;
        if (_flow is not null)
        {
            _flow.ViewChanged += OnFlowViewChanged;
            _flow.SessionReady += OnFlowSessionReady;
            _flow.WebFallbackRequested += OnFlowWebFallback;
            AttachServices();
            ApplyDescriptor(_flow.CurrentView);
        }
        else
        {
            ApplyDescriptor(new LoginViewDescriptor(
                LoginViewKind.Failed,
                Ui: new LoginFlowUiState
                {
                    Status = PassportStatus.Refused,
                    StatusText = "当前内容插件没有提供登录能力",
                    ShowNativeForm = true,
                    ShowStatusText = true,
                    ShowFooterActions = true,
                    CanRetry = true,
                    ReloadLabel = "刷新二维码",
                }));
        }
    }

    private void AttachServices()
    {
        if (_flow is ILoginFlowHostAware aware && _services is not null)
        {
            aware.AttachHost(_services);
        }
    }

    private void OnFlowViewChanged(LoginViewDescriptor descriptor)
    {
        if (_ui is null || _ui.HasThreadAccess)
        {
            ApplyDescriptor(descriptor);
            return;
        }

        _ui.TryEnqueue(() => ApplyDescriptor(descriptor));
    }

    private void OnFlowSessionReady(IReadOnlyList<SessionCookie> session)
    {
        if (_ui is null || _ui.HasThreadAccess)
        {
            SessionReady?.Invoke(session);
            return;
        }

        _ui.TryEnqueue(() => SessionReady?.Invoke(session));
    }

    private void OnFlowWebFallback()
    {
        if (_ui is null || _ui.HasThreadAccess)
        {
            WebFallbackRequested?.Invoke();
            return;
        }

        _ui.TryEnqueue(() => WebFallbackRequested?.Invoke());
    }

    private void ApplyDescriptor(LoginViewDescriptor descriptor)
    {
        _state = descriptor.Ui ?? new LoginFlowUiState
        {
            Status = PassportStatus.Idle,
            StatusText = descriptor.StatusText,
            ShowNativeForm = descriptor.Kind != LoginViewKind.Completed,
            ShowStatusText = !string.IsNullOrEmpty(descriptor.StatusText),
        };
        NotifyAll();
        UpdateImages();
    }

    private void NotifyAll()
    {
        foreach (string name in Names)
        {
            OnPropertyChanged(name);
        }
    }

    private static readonly string[] Names =
    [
        nameof(Status), nameof(StatusText), nameof(IsBusy), nameof(IsCodeError), nameof(IsFinalizing),
        nameof(QrImage), nameof(FaceQrImage), nameof(IsWebFallback), nameof(IsVerify), nameof(IsCode),
        nameof(IsFace), nameof(IsUpSms), nameof(IsFacePolling), nameof(FaceStatusText), nameof(IsSendingCode),
        nameof(CanChooseMethod), nameof(CanConfirmUpSms), nameof(CanEditCode), nameof(CanResend), nameof(CanRetry),
        nameof(CanSubmitCode), nameof(HasMethod0), nameof(HasMethod1), nameof(HasMethod2),
        nameof(Method0Label), nameof(Method1Label), nameof(Method2Label), nameof(Method0Glyph), nameof(Method1Glyph),
        nameof(Method2Glyph), nameof(Method0Hint), nameof(Method1Hint), nameof(Method2Hint), nameof(Placeholder),
        nameof(ReloadLabel), nameof(ResendLabel), nameof(ShowFace), nameof(ShowFaceQr), nameof(ShowFaceQrLoading),
        nameof(ShowFooterActions), nameof(ShowNativeForm), nameof(ShowPlaceholder), nameof(ShowQr), nameof(ShowQrBlock),
        nameof(ShowStatusText), nameof(ShowUpSms), nameof(ShowVerifyChoices), nameof(UpSmsConfirmLabel),
        nameof(UpSmsContent), nameof(UpSmsDestination), nameof(UpSmsPrompt), nameof(Code),
    ];

    private void UpdateImages()
    {
        if (!BytesEqual(_lastQrBytes, _state.QrPng))
        {
            _lastQrBytes = _state.QrPng;
            _ = SetImageAsync(_state.QrPng, static img => img, true);
        }

        if (!BytesEqual(_lastFaceBytes, _state.FaceQrPng))
        {
            _lastFaceBytes = _state.FaceQrPng;
            _ = SetImageAsync(_state.FaceQrPng, static img => img, false);
        }
    }

    private static bool BytesEqual(byte[]? a, byte[]? b) =>
        ReferenceEquals(a, b) || (a is not null && b is not null && a.AsSpan().SequenceEqual(b));

    private async Task SetImageAsync(byte[]? png, Func<ImageSource, ImageSource> map, bool qr)
    {
        ImageSource? result = null;
        if (png is { Length: > 0 })
        {
            try
            {
                using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await stream.WriteAsync(png.AsBuffer());
                stream.Seek(0);
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(stream);
                result = bitmap;
            }
            catch
            {
                result = null;
            }
        }

        if (_ui is null || _ui.HasThreadAccess)
        {
            if (qr) { _qrImage = result; OnPropertyChanged(nameof(QrImage)); }
            else { _faceQrImage = result; OnPropertyChanged(nameof(FaceQrImage)); }
            return;
        }

        _ui.TryEnqueue(() =>
        {
            if (qr) { _qrImage = result; OnPropertyChanged(nameof(QrImage)); }
            else { _faceQrImage = result; OnPropertyChanged(nameof(FaceQrImage)); }
        });
    }

    public PassportStatus Status => _state.Status;
    public string StatusText => _state.StatusText;
    public bool IsBusy => _state.IsBusy;
    public bool IsCodeError => _state.IsCodeError;
    public bool IsFinalizing => _state.IsFinalizing;
    public ImageSource? QrImage => _qrImage;
    public ImageSource? FaceQrImage => _faceQrImage;
    public bool IsWebFallback => _state.IsWebFallback;
    public bool IsVerify => _state.IsVerify;
    public bool IsCode => _state.IsCode;
    public bool IsFace => _state.IsFace;
    public bool IsUpSms => _state.IsUpSms;
    public bool IsFacePolling => _state.IsFacePolling;
    public string FaceStatusText => _state.FaceStatusText;
    public bool IsSendingCode => _state.IsSendingCode;
    public bool CanChooseMethod => _state.CanChooseMethod;
    public bool CanConfirmUpSms => _state.CanConfirmUpSms;
    public bool CanEditCode => _state.CanEditCode;
    public bool CanResend => _state.CanResend;
    public bool CanRetry => _state.CanRetry;
    public bool CanSubmitCode => _state.CanSubmitCode || (_state.IsCode && _code.Length == 6 && _code.All(static c => c is >= '0' and <= '9'));
    public bool HasMethod0 => _state.Method0Label.Length > 0;
    public bool HasMethod1 => _state.HasMethod1;
    public bool HasMethod2 => _state.HasMethod2;
    public string Method0Label => _state.Method0Label;
    public string Method1Label => _state.Method1Label;
    public string Method2Label => _state.Method2Label;
    public string Method0Glyph => _state.Method0Glyph;
    public string Method1Glyph => _state.Method1Glyph;
    public string Method2Glyph => _state.Method2Glyph;
    public string Method0Hint => _state.Method0Hint;
    public string Method1Hint => _state.Method1Hint;
    public string Method2Hint => _state.Method2Hint;
    public string Placeholder => _state.Placeholder;
    public string ReloadLabel => _state.ReloadLabel;
    public string ResendLabel => _state.ResendLabel;
    public bool ShowFace => _state.ShowFace;
    public bool ShowFaceQr => _state.ShowFaceQr;
    public bool ShowFaceQrLoading => _state.ShowFaceQrLoading;
    public bool ShowFooterActions => _state.ShowFooterActions;
    public bool ShowNativeForm => _state.ShowNativeForm;
    public bool ShowPlaceholder => _state.ShowPlaceholder;
    public bool ShowQr => _state.ShowQr;
    public bool ShowQrBlock => _state.ShowQrBlock;
    public bool ShowStatusText => _state.ShowStatusText;
    public bool ShowUpSms => _state.ShowUpSms;
    public bool ShowVerifyChoices => _state.ShowVerifyChoices;
    public string UpSmsConfirmLabel => _state.UpSmsConfirmLabel;
    public string UpSmsContent => _state.UpSmsContent;
    public string UpSmsDestination => _state.UpSmsDestination;
    public string UpSmsPrompt => _state.UpSmsPrompt;

    public string Code
    {
        get => _code;
        set
        {
            if (_code != value)
            {
                _code = value;
                OnPropertyChanged();
                _flow?.SetCode(value ?? "");
                // 立刻按本地输入先亮按钮（插件回执稍后再校准）
                OnPropertyChanged(nameof(CanSubmitCode));
            }
        }
    }

    public async Task StartAsync()
    {
        _mock = false;
        HookFlow();
        if (_flow is not null) await _flow.StartAsync();
    }

    public Task ReloadAsync() => _flow?.RefreshAsync() ?? Task.CompletedTask;

    public Task ResendAsync() => _flow?.ResendCodeAsync() ?? Task.CompletedTask;

    public async Task SubmitCodeAsync()
    {
        if (_flow is not null) await _flow.SubmitCodeAsync(_code);
    }

    public async Task ChooseMethodAsync(int index)
    {
        if (_flow is null) return;
        string? key = _flow.CurrentView.Methods is { Count: > 0 } methods && index < methods.Count
            ? methods[index].Key
            : null;
        if (key is null)
        {
            // 拿不到插件给的验证方式 key：什么都不做。开不开网页兜底由插件自己决定，
            // 宿主不替它切（插件要切会自己置 IsWebFallback 并抬 WebFallbackRequested）。
            return;
        }

        await _flow.SelectMethodAsync(key);
    }

    public Task ConfirmUpSmsAsync() => _flow?.ConfirmUpSmsAsync() ?? Task.CompletedTask;
    public void CancelUpSms() => _ = _flow?.CancelUpSmsAsync();
    public Task RefreshFaceAsync() => _flow?.RefreshFaceAsync() ?? Task.CompletedTask;
    public void CancelFace() => _ = _flow?.CancelFaceAsync();

    public void UseWebFallback() => _ = _flow?.UseWebFallbackAsync();

    public void Cancel()
    {
        _ = _flow?.CancelAsync();
        _code = "";
        OnPropertyChanged(nameof(Code));
    }

    public void ShowLoggedIn(string note)
    {
        Cancel();
        _state = new LoginFlowUiState
        {
            Status = PassportStatus.Idle,
            StatusText = note,
            ShowNativeForm = true,
            ShowStatusText = true,
            ShowFooterActions = true,
            ReloadLabel = "刷新二维码",
        };
        NotifyAll();
        UpdateImages();
    }

    public void SetExternalNote(string note)
    {
        _state = _state with { StatusText = note };
        NotifyAll();
    }

    public void ShowAdoptFailed(string note)
    {
        _state = new LoginFlowUiState
        {
            Status = PassportStatus.Refused,
            StatusText = note,
            ShowNativeForm = true,
            ShowStatusText = true,
            ShowFooterActions = true,
            CanRetry = true,
            ReloadLabel = "刷新二维码",
        };
        NotifyAll();
        UpdateImages();
    }

    public Task StartMockAsync() => MockAsync(new LoginFlowUiState
    {
        Status = PassportStatus.Code, IsCode = true, IsVerify = true, ShowNativeForm = true,
        StatusText = "输入验证码（演示）", ShowVerifyChoices = false, CanEditCode = true, CanSubmitCode = true,
        CanResend = true, ResendLabel = "重新发送", ReloadLabel = "重扫二维码", ShowFooterActions = true,
    });

    public Task StartMockSendAsync() => MockAsync(new LoginFlowUiState
    {
        Status = PassportStatus.Verify, IsVerify = true, ShowNativeForm = true, IsSendingCode = true,
        StatusText = "正在发送验证码…", ShowFooterActions = true, ReloadLabel = "重扫二维码",
    });

    public Task StartMockUpSmsAsync() => MockAsync(new LoginFlowUiState
    {
        Status = PassportStatus.Verify, IsVerify = true, IsUpSms = true, ShowNativeForm = true, ShowUpSms = true,
        StatusText = "请按提示发送短信", UpSmsPrompt = "请使用本人手机号发送短信验证",
        UpSmsContent = "验证内容（演示）", UpSmsDestination = "1069…", UpSmsConfirmLabel = "我已发送",
        CanConfirmUpSms = true, ReloadLabel = "重扫二维码",
    });

    public Task StartMockVerifyAsync() => MockAsync(new LoginFlowUiState
    {
        Status = PassportStatus.Verify, IsVerify = true, ShowNativeForm = true, ShowVerifyChoices = true,
        CanChooseMethod = true, Method0Label = "接收短信验证", Method0Hint = "验证码发到绑定手机",
        Method0Glyph = "\uE8BD", Method1Label = "发送短信验证", Method1Hint = "用本人手机发一条短信",
        Method1Glyph = "\uE724", HasMethod1 = true, Method2Label = "手机刷脸验证", Method2Hint = "按提示刷脸",
        Method2Glyph = "\uE722", HasMethod2 = true, StatusText = "需要二次验证", ReloadLabel = "重扫二维码",
        ShowFooterActions = true,
    });

    public Task StartMockFaceAsync() => MockAsync(new LoginFlowUiState
    {
        Status = PassportStatus.Verify, IsVerify = true, IsFace = true, ShowNativeForm = true, ShowFace = true,
        FaceStatusText = "请用手机扫码完成刷脸验证", StatusText = "手机刷脸验证", ReloadLabel = "重扫二维码",
    });

    private Task MockAsync(LoginFlowUiState state)
    {
        _mock = true;
        _state = state;
        NotifyAll();
        UpdateImages();
        return Task.CompletedTask;
    }
}
