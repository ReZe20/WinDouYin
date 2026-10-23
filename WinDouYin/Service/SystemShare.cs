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
    public static void Show(IntPtr hwnd, string title, string link, string description)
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

    public static void Show(IntPtr hwnd, string title, string link, string description)
    {
        _title = title;
        _link = link;
        _description = description;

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
    }
#endif
}
