namespace WinDouYin.Service;

/// <summary>
/// 桌面通知的「本机状态闸」。
/// <para>
/// 私信推送与互动通知轮询都跑在后台线程，而「窗口是否在前台」「聊天窗开的是哪个会话」
/// 「设置开关开着没有」原本都是 UI 线程上的 Window / ViewModel 才知道的事。跨线程去问
/// 它们会踩 RPC_E_WRONG_THREAD，所以这里只留几枚普通字段：UI 侧在状态变化时写，
/// 通知服务在后台线程无锁读，两边不互相等。
/// </para>
/// <para>
/// 这一份两档都编（Uno 也会 glob 到），但不引用任何 WinUI 类型；真正发通知的
/// <c>DesktopNotificationService</c> 才是 Windows-only。
/// </para>
/// </summary>
internal static class NotificationState
{
    /// <summary>设置→程序「桌面消息通知」。默认开，由 AppSettingsViewModel 灌值与变更钩子更新。</summary>
    public static volatile bool Enabled = true;

    /// <summary>主窗口当前是不是激活且可见（缩到托盘 / 失焦都是 false）。</summary>
    public static volatile bool WindowActive;

    /// <summary>互动通知面板是不是正开着——正看着就不必再为它弹一条系统通知。</summary>
    public static volatile bool NoticesVisible;

    private static string? _openConversationId;

    /// <summary>聊天窗当前打开的会话 id；没开聊天窗时是 null。</summary>
    public static string? OpenConversationId
    {
        get => Volatile.Read(ref _openConversationId);
        set => Volatile.Write(ref _openConversationId, value);
    }
}
