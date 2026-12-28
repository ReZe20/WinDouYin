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
    bool CanCancel = false);

/// <summary>插件报给宿主的账号摘要（头像用本地文件路径或空）。</summary>
public sealed record LoginAccountInfo(
    string Id,
    string DisplayName,
    string? AvatarPath = null,
    bool IsCurrent = false);

/// <summary>
/// 可选能力：登录全流程归插件（协议、铸罐、状态机、会话与多账号存储）。
/// 宿主只做展示：渲染 <see cref="CurrentView"/> / <see cref="ViewChanged"/> 描述，
/// 把用户动作（刷新、选验证方式、提交验证码、走网页兜底、取消）回调回来。
/// 不实现本能力的插件退回宿主旧的登录面板（兼容期）。
/// </summary>
public interface ILoginFlow
{
    bool IsLoggedIn { get; }

    IReadOnlyList<LoginAccountInfo> Accounts { get; }

    LoginViewDescriptor CurrentView { get; }

    event Action<LoginViewDescriptor>? ViewChanged;

    Task StartAsync(CancellationToken ct = default);

    Task RefreshAsync(CancellationToken ct = default);

    Task SelectMethodAsync(string methodKey, CancellationToken ct = default);

    Task SubmitCodeAsync(string code, CancellationToken ct = default);

    Task UseWebFallbackAsync(CancellationToken ct = default);

    Task CancelAsync();

    Task<IReadOnlyList<LoginAccountInfo>> GetAccountsAsync(CancellationToken ct = default);

    Task RemoveAccountAsync(string accountId, CancellationToken ct = default);
}

/// <summary>宿主给插件登录流程提供的一罐铸罐结果（隐藏 WebView2 由宿主拥有，插件不引 WinUI）。</summary>
public sealed record MintJarResult(
    bool Ok,
    int Count,
    string Note,
    IReadOnlyList<SessionCookie> Cookies,
    PassportBrowserSample? Sample,
    IPassportGuardSource? GuardSource);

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

    /// <summary>让宿主弹出可见 WebView2 走官方网页登录，返回抓到的会话 cookie。</summary>
    Task<WebLoginResult> RunWebLoginAsync(string url, CancellationToken ct = default);
}

/// <summary>插件登录流程需要宿主注入平台服务时的可选接口（不实现则宿主无法提供铸罐/网页兜底）。</summary>
public interface ILoginFlowHostAware
{
    void AttachHost(ILoginHostServices services);
}
