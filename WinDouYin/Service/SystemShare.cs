#if !HAS_UNO
using Windows.ApplicationModel.DataTransfer;
#else
using System.Diagnostics;
using Windows.ApplicationModel.DataTransfer;
#endif

namespace WinDouYin.Service;

/// <summary>
/// 系统分享。Windows 走系统分享面板（桌面应用要用 DataTransferManagerInterop 绑窗口句柄）；
/// Linux/macOS 那一档由本文件下方的分支承担：把"标题 + 链接"放进剪贴板，再交给系统默认浏览器。
///
/// 两个档共用这一枚文件，WinUI 侧行为与改动前逐字一致（#else 里就是原来那段）。
/// </summary>
internal static class SystemShare
{
#if HAS_UNO
    /// <summary>
    /// Skia 档没有系统分享面板这个东西：<c>hwnd</c> 被忽略（调用方仍传，保持签名一致）。
    /// 做法是"复制到剪贴板 + 拉默认浏览器"，这是这两个平台上唯一不需要额外权限的原生动作，
    /// 也是这些平台上用户对「分享」的实际预期。
    /// </summary>
    /// <param name="hwnd">占位：Windows 的窗口句柄，本档不用。</param>
    /// <param name="title">分享文案第一行。</param>
    /// <param name="link">要打开/复制的链接。</param>
    /// <param name="description">摘要，本档只拼进剪贴板文本。</param>
    /// <param name="delivered">真被系统取走之后回调一次（本档＝剪贴板+浏览器都走完），成功才报。</param>
    public static void Show(IntPtr hwnd, string title, string link, string description, Action? delivered = null)
    {
        string text = title + "\n" + link;

        try
        {
            var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
            pkg.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
            Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
        }
        catch
        {
            // 剪贴板在 Wayland 上可能被合成器拒（没选 owner）——分享仍要继续走打开浏览器
        }

        OpenInBrowser(link);
        delivered?.Invoke();
    }

    /// <summary>xdg-open / open 都是"交给桌面环境的默认处理器"；失败只当没发生，不打扰用户。</summary>
    private static void OpenInBrowser(string link)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out Uri? uri) || !uri.Scheme.StartsWith("http", StringComparison.Ordinal))
        {
            return;
        }

        string fileName = OperatingSystem.IsMacOS() ? "open" : "xdg-open";
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                ArgumentList = { link },
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch
        {
            // 没装 xdg-utils 的极简环境里，剪贴板那一步已经完成了分享的实际用途
        }
    }
#else
    private static DataTransferManager? _manager;
    private static string _title = string.Empty;
    private static string _link = string.Empty;
    private static string _description = string.Empty;

    /// <summary>这次系统分享“真分享完成”时要回调的那一下（热力图记转发用）；取消/只复制链接都不报。</summary>
    private static Action? _delivered;

    public static void Show(IntPtr hwnd, string title, string link, string description, Action? delivered = null)
    {
        _title = title;
        _link = link;
        _description = description;
        _delivered = delivered;

        _manager = DataTransferManagerInterop.GetForWindow(hwnd);
        _manager.DataRequested -= OnDataRequested;
        _manager.DataRequested += OnDataRequested;
        DataTransferManagerInterop.ShowShareUIForWindow(hwnd);
    }

    private static void OnDataRequested(DataTransferManager sender, DataRequestedEventArgs args)
    {
        sender.DataRequested -= OnDataRequested;

        DataPackage data = args.Request.Data;
        data.Properties.Title = _title;
        data.Properties.Description = _description;
        data.SetText(_title + "\r\n" + _link);
        try
        {
            data.SetWebLink(new Uri(_link));
        }
        catch (UriFormatException)
        {
            // 链接格式不对时至少还有文本
        }

        // “分享完成”只能听 DataPackage 自己报：DataRequested 只是分享面板刚打开；
        // 取消根本不会来这一声，而“复制链接”两条都不报——正合本意（复制不算转发）。
        // 回调按“这一次”捕获，不留在静态里：连开两次分享也不会把前一次的完成算到后一次头上。
        Action? delivered = _delivered;
        _delivered = null;
        data.ShareCompleted += (_, _) => Deliver(delivered);
    }

    /// <summary>把“这一次真分享了”回调出去；回调出岔子不能影响分享本身。</summary>
    private static void Deliver(Action? delivered)
    {
        try
        {
            delivered?.Invoke();
        }
        catch
        {
            // 记账出岔子不能影响分享本身
        }
    }
#endif
}
