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

/// <summary>隐藏铸罐页抓到的一发网络请求：只带 URL、UA 与请求头（Cookie 头已剔除）；body/响应不落盘不写日志。</summary>
public sealed record HiddenBrowserRequest(
    string Url,
    string UserAgent,
    IReadOnlyDictionary<string, string> Headers);

/// <summary>开隐藏铸罐页的结果（起不来时 Note 带原因）。</summary>
public sealed record HiddenPageResult(bool Ok, string Note);

/// <summary>
/// 宿主平台服务：插件实现 <see cref="ILoginFlow"/> 时由宿主注入。
/// 只暴露平台原子能力（调度、隐藏/可见 WebView2 页的开关/导航/脚本/cookie/等请求/等待层文案），
/// 不含任何业务登录逻辑——铸罐与可见网页登录怎么编排、走哪页、注入什么脚本、什么算登录成功、
/// 登录证书头与 guard 采集全归插件。
/// </summary>
public interface ILoginHostServices
{
    /// <summary>把回调切到宿主 UI 线程（插件不直接引 DispatcherQueue）。</summary>
    void Post(Action action);

    /// <summary>
    /// 开一个隐藏铸罐页（已开着就沿用）。页留着给插件签发登录证书头/采 guard 材料用，直到
    /// <see cref="CloseHiddenPageAsync"/>；起不来时回 <see cref="HiddenPageResult.Ok"/> = false。
    /// </summary>
    Task<HiddenPageResult> OpenHiddenPageAsync(CancellationToken ct = default);

    /// <summary>关掉隐藏铸罐页（登录收尾/失败重铸时调用）。</summary>
    Task CloseHiddenPageAsync();

    /// <summary>让隐藏页导航到指定地址（不等加载完成，等什么由插件自己轮询）。</summary>
    Task NavigateHiddenAsync(string url, CancellationToken ct = default);

    /// <summary>在隐藏页里执行脚本，返回 WebView2 ExecuteScriptAsync 的原始 JSON 字符串。</summary>
    Task<string> ExecuteHiddenScriptAsync(string script, CancellationToken ct = default);

    /// <summary>读隐藏页里给定 URL 范围内的 cookie（按 name+domain+path 去重，后写的覆盖先写的）。</summary>
    Task<IReadOnlyList<SessionCookie>> ReadHiddenCookiesAsync(IReadOnlyList<string> urls, CancellationToken ct = default);

    /// <summary>清空隐藏页整罐 cookie。</summary>
    Task ClearHiddenCookiesAsync(CancellationToken ct = default);

    /// <summary>往隐藏页写 cookie（值按旧铸罐口径 URL 解码；单枚属性不合法跳过，不拦整趟）。</summary>
    Task AddHiddenCookiesAsync(IReadOnlyList<SessionCookie> cookies, CancellationToken ct = default);

    /// <summary>
    /// 等隐藏页发出的一发网络请求（URL 同时含 <paramref name="urlContains"/> 与 <paramref name="urlAlsoContains"/>，
    /// 后者留空=只按前者；已抓到的也算），<paramref name="timeout"/> 内没到返回 null。
    /// 只做字符串匹配与搬运，不做任何业务判断。
    /// </summary>
    Task<HiddenBrowserRequest?> WaitForHiddenRequestAsync(
        string urlContains, string urlAlsoContains, TimeSpan timeout, CancellationToken ct = default);

    /// <summary>
    /// 把可见 WebView2 登录框挂出来并确保内核就绪（每次调用重置等待层；不清 cookie、不导航——
    /// 那些是登录策略，由插件接着调下面的原子动作自己编排）。起不来时回 <see cref="HiddenPageResult.Ok"/> = false。
    /// </summary>
    Task<HiddenPageResult> ShowVisiblePageAsync(CancellationToken ct = default);

    /// <summary>收起可见登录框（停止它继续露在面板上；页面内核留待下次复用或由宿主回收）。</summary>
    Task CloseVisiblePageAsync();

    /// <summary>让可见页导航到指定地址（不等加载完成，等什么由插件自己轮询/执行脚本）。</summary>
    Task NavigateVisibleAsync(string url, CancellationToken ct = default);

    /// <summary>给可见页注册文档创建时注入的初始化脚本（同一内核重复注册同一段会被宿主去重）。</summary>
    Task AddVisibleInitScriptAsync(string script, CancellationToken ct = default);

    /// <summary>在可见页里执行脚本，返回 WebView2 ExecuteScriptAsync 的原始 JSON 字符串。</summary>
    Task<string> ExecuteVisibleScriptAsync(string script, CancellationToken ct = default);

    /// <summary>读可见页里给定 URL 范围内的 cookie。</summary>
    Task<IReadOnlyList<SessionCookie>> ReadVisibleCookiesAsync(string url, CancellationToken ct = default);

    /// <summary>清空可见页整罐 cookie（每次开登录框从匿名起步；失败不拦整趟）。</summary>
    Task ClearVisibleCookiesAsync(CancellationToken ct = default);

    /// <summary>设置可见页的等待层：<paramref name="hint"/> 非空时同时换文案；<paramref name="revealed"/> = true 掀起等待层露出页面。</summary>
    Task SetVisibleOverlayAsync(string hint, bool revealed, CancellationToken ct = default);
}

/// <summary>插件登录流程需要宿主注入平台服务时的可选接口（不实现则宿主无法提供铸罐/网页兜底）。</summary>
public interface ILoginFlowHostAware
{
    void AttachHost(ILoginHostServices services);
}
