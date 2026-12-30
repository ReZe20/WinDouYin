namespace WinDouYin.Contracts;

/// <summary>登录流程的通用视图类型：宿主只按这些类型渲染通用模板，不认识具体平台。</summary>
public enum LoginViewKind
{
    /// <summary>还没开始 / 未登录，等用户点开始或添加账号。</summary>
    Idle,
    /// <summary>展示二维码图片（<see cref="LoginViewDescriptor.QrPng"/>）+ 状态文案。</summary>
    QrCode,
    /// <summary>已出码/已扫码，等用户确认（可能带刷新按钮）。</summary>
    Waiting,
    /// <summary>需要二次验证，从 <see cref="LoginViewDescriptor.Methods"/> 里选一种。</summary>
    Methods,
    /// <summary>需要输入短信/验证码，<see cref="LoginViewDescriptor.InputHint"/> 给提示。</summary>
    InputCode,
    /// <summary>刷脸验证（二维码或状态）。</summary>
    FaceVerify,
    /// <summary>官方网页登录：宿主用内嵌 WebView2 打开 <see cref="LoginViewDescriptor.WebUrl"/>。</summary>
    WebFallback,
    Completed,
    Failed,
}

public sealed record LoginMethodOption(string Key, string Title, string? Description = null);

/// <summary>
/// 插件给宿主的一份登录界面描述（纯数据，不含任何 WinUI 类型）。
/// 宿主按 <see cref="Kind"/> 选通用模板显示；插件负责所有协议、铸罐、状态机与账号存储。
/// </summary>
public sealed record LoginViewDescriptor(
    LoginViewKind Kind,
    string Title = "",
    string Message = "",
    string StatusText = "",
    byte[]? QrPng = null,
    string? QrContent = null,
    IReadOnlyList<LoginMethodOption>? Methods = null,
    string? InputHint = null,
    string? WebUrl = null,
    string? Error = null,
    bool CanRefresh = false,
    bool CanCancel = false,
    LoginFlowUiState? Ui = null);

/// <summary>插件报给宿主的账号摘要（头像可用本地文件路径或远程 URL）。</summary>
public sealed record LoginAccountInfo(
    string Id,
    string DisplayName,
    string? AvatarPath = null,
    bool IsCurrent = false,
    string AvatarUrl = "");

/// <summary>插件登录流程给宿主适配层的完整 UI 状态快照（宿主按旧 LoginPanel 属性名映射）。</summary>
public sealed record LoginFlowUiState
{
    public PassportStatus Status { get; init; }
    public string StatusText { get; init; } = "";
    public bool IsBusy { get; init; }
    public bool IsCodeError { get; init; }
    public bool IsFinalizing { get; init; }
    public byte[]? QrPng { get; init; }
    public byte[]? FaceQrPng { get; init; }
    public bool IsWebFallback { get; init; }
    public bool IsVerify { get; init; }
    public bool IsCode { get; init; }
    public bool IsFace { get; init; }
    public bool IsUpSms { get; init; }
    public bool IsFacePolling { get; init; }
    public string FaceStatusText { get; init; } = "";
    public bool IsSendingCode { get; init; }
    public bool CanChooseMethod { get; init; }
    public bool CanConfirmUpSms { get; init; }
    public bool CanEditCode { get; init; }
    public bool CanResend { get; init; }
    public bool CanRetry { get; init; }
    public bool CanSubmitCode { get; init; }
    public bool HasMethod1 { get; init; }
    public bool HasMethod2 { get; init; }
    public string Method0Label { get; init; } = "";
    public string Method1Label { get; init; } = "";
    public string Method2Label { get; init; } = "";
    public string Method0Glyph { get; init; } = "";
    public string Method1Glyph { get; init; } = "";
    public string Method2Glyph { get; init; } = "";
    public string Method0Hint { get; init; } = "";
    public string Method1Hint { get; init; } = "";
    public string Method2Hint { get; init; } = "";
    public string Placeholder { get; init; } = "";
    public string ReloadLabel { get; init; } = "";
    public string ResendLabel { get; init; } = "";
    public bool ShowFace { get; init; }
    public bool ShowFaceQr { get; init; }
    public bool ShowFaceQrLoading { get; init; }
    public bool ShowFooterActions { get; init; }
    public bool ShowNativeForm { get; init; }
    public bool ShowPlaceholder { get; init; }
    public bool ShowQr { get; init; }
    public bool ShowQrBlock { get; init; }
    public bool ShowStatusText { get; init; }
    public bool ShowUpSms { get; init; }
    public bool ShowVerifyChoices { get; init; }
    public string UpSmsConfirmLabel { get; init; } = "";
    public string UpSmsContent { get; init; } = "";
    public string UpSmsDestination { get; init; } = "";
    public string UpSmsPrompt { get; init; } = "";
}

/// <summary>
/// 可选能力：登录全流程归插件（协议、铸罐、状态机、会话与多账号存储）。
/// 宿主只做展示：渲染 <see cref="CurrentView"/> / <see cref="ViewChanged"/> 描述，
/// 把用户动作（刷新、选验证方式、提交验证码、走网页兜底、取消）回调回来。
/// 不实现本能力的插件退回宿主旧的登录面板（兼容期）。
/// </summary>
public interface ILoginFlow
{
    bool IsLoggedIn { get; }

    /// <summary>最近一次回问服务端的登录态结论：true 有效 / false 已过期 / null 还没问过。</summary>
    bool? LoginVerified { get; }

    /// <summary>本机保存过的账号（新→旧，当前号排最前）。账号档案变化后由插件刷新。</summary>
    IReadOnlyList<LoginAccountInfo> Accounts { get; }

    LoginViewDescriptor CurrentView { get; }

    event Action<LoginViewDescriptor>? ViewChanged;

    /// <summary>原生协议登录拿到整罐会话（宿主据此 AdoptSessionAsync 落档）。</summary>
    event Action<IReadOnlyList<SessionCookie>>? SessionReady;

    /// <summary>需要宿主把可见 WebView2 登录框挂出来。</summary>
    event Action? WebFallbackRequested;

    Task StartAsync(CancellationToken ct = default);

    Task RefreshAsync(CancellationToken ct = default);

    Task SelectMethodAsync(string methodKey, CancellationToken ct = default);

    /// <summary>输入框内容同步给插件（插件据此算 CanSubmitCode / 清错误态）。</summary>
    void SetCode(string code);

    Task SubmitCodeAsync(string code, CancellationToken ct = default);

    Task ResendCodeAsync(CancellationToken ct = default);

    Task ConfirmUpSmsAsync(CancellationToken ct = default);

    Task RefreshFaceAsync(CancellationToken ct = default);

    Task CancelFaceAsync();

    Task CancelUpSmsAsync();

    Task UseWebFallbackAsync(CancellationToken ct = default);

    Task CancelAsync();

    Task<IReadOnlyList<LoginAccountInfo>> GetAccountsAsync(CancellationToken ct = default);

    Task RemoveAccountAsync(string accountId, CancellationToken ct = default);

    // ── 账号会话与多账号存储（登录后半程也归插件）──────────────────────

    /// <summary>回问服务端当前会话是否还有效，顺带同步按号分账的账本；结论见 <see cref="LoginVerified"/>。</summary>
    Task<bool?> VerifyLoginAsync(CancellationToken ct = default);

    /// <summary>把登录拿到的整罐会话落成当前账号（认不出号时回滚原账号）。</summary>
    Task<AccountResult> AdoptSessionAsync(IReadOnlyList<SessionCookie> cookies, CancellationToken ct = default);

    /// <summary>把罐里当前号（会话 + 钥匙）落回账号档案。</summary>
    Task<bool> PersistCurrentAccountAsync(CancellationToken ct = default);

    /// <summary>切到已保存的某个账号（失败回滚原账号）。</summary>
    Task<AccountResult> SwitchAccountAsync(string accountId, CancellationToken ct = default);

    /// <summary>退出当前登录：当前号从档案抹掉、罐子退回匿名；其他已保存的号保留。</summary>
    Task SignOutAsync(CancellationToken ct = default);

    /// <summary>回问服务端本人资料并写回账号档案；拿不到返回 null。</summary>
    Task<OwnProfile?> RefreshSelfProfileAsync(CancellationToken ct = default);
}

/// <summary>宿主铸罐器除了证书头之外还能给登录流程用的能力（MintJar 实现）。</summary>
public interface IPassportGuardHost : IPassportGuardSource
{
    bool LoginGuardCaptured { get; }
    Task<bool> CaptureGuardAsync(IReadOnlyList<SessionCookie> session, CancellationToken ct);
    void ReleaseLoginPage();
    void ResetLoginGuard();
    void Invalidate();
}

/// <summary>宿主给插件登录流程提供的一罐铸罐结果（隐藏 WebView2 由宿主拥有，插件不引 WinUI）。</summary>
public sealed record MintJarResult(
    bool Ok,
    int Count,
    string Note,
    IReadOnlyList<SessionCookie> Cookies,
    PassportBrowserSample? Sample,
    IPassportGuardHost? GuardSource);

/// <summary>宿主可见 WebView2 兜底登录的结果。</summary>
public sealed record WebLoginResult(
    bool Ok,
    string? Error,
    IReadOnlyList<SessionCookie> Cookies,
    string? UserAgent = null);

/// <summary>
/// 宿主平台服务：插件实现 <see cref="ILoginFlow"/> 时由宿主注入。
/// 只暴露平台能力（调度、隐藏 WebView2 铸罐、可见 WebView2 兜底登录），不含任何业务登录逻辑。
/// </summary>
public interface ILoginHostServices
{
    /// <summary>把回调切到宿主 UI 线程（插件不直接引 DispatcherQueue）。</summary>
    void Post(Action action);

    /// <summary>让宿主隐藏 WebView2 铸一罐并抓浏览器轮询样本；GuardSource 用于插件签发登录证书头。</summary>
    Task<MintJarResult> MintBrowserJarAsync(bool force, CancellationToken ct = default);

    /// <summary>
    /// 等隐藏铸罐页自己发出那发登录轮询（<c>check_qrconnect</c>，带 <c>a_bogus</c>）样本。
    /// 宿主只做机械等待：样本已经在或等到了立刻返回，<paramref name="timeout"/> 内没到返回 null；
    /// 等多久、等不到要不要重铸或继续，全由插件的登录策略决定。
    /// </summary>
    Task<PassportBrowserSample?> WaitForLoginSampleAsync(TimeSpan timeout, CancellationToken ct = default);

    /// <summary>让宿主弹出可见 WebView2 走官方网页登录，返回抓到的会话 cookie。</summary>
    Task<WebLoginResult> RunWebLoginAsync(string url, CancellationToken ct = default);
}

/// <summary>插件登录流程需要宿主注入平台服务时的可选接口（不实现则宿主无法提供铸罐/网页兜底）。</summary>
public interface ILoginFlowHostAware
{
    void AttachHost(ILoginHostServices services);
}
