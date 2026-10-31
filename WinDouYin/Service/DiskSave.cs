using System.IO;
using System.Text;

namespace WinDouYin.Service;

/// <summary>
/// 把一条网络资源存进用户挑的文件夹：选夹 → 起名（撞名往后加序号，绝不覆盖别人的文件）→ 下载。
/// 下载走 <see cref="HttpRangeStream"/> 那一套 UA/Referer（抖音的图床与视频链都要），与视频页
/// 「保存视频」同族；那一手此刻仍自己走，等收口时并过来，这里先给会话行的「下载」用。
///
/// Uno 档没有 FolderPicker（那处 TODO 见 <c>WinDouYin.Uno\Platform\MfStageControl.xaml.cs</c>：
/// 视频页在 Skia 档就是因此砍掉「保存视频」的），所以整条路只在 Windows 档成立——
/// <see cref="Supported"/> 为假时菜单里干脆不摆这一枚，缺项比点了没反应的假项好。
/// </summary>
public static class DiskSave
{
#if !HAS_UNO
    /// <summary>这一档能不能"存到硬盘上的一个用户选定的目录"。</summary>
    public static bool Supported => true;
#else
    public static bool Supported => false;
#endif

    /// <summary>文件名：正文优先，没有就用兜底词；非法字符换下划线，长度夹到 60，尾巴挂上 id 防重名。</summary>
    public static string SafeBaseName(string title, string fallback, string tail)
    {
        string name = (title ?? string.Empty).Trim().ReplaceLineEndings(" ");
        if (name.Length == 0)
        {
            name = fallback;
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(invalid.Contains(c) ? '_' : c);
        }

        string clean = sb.ToString().Trim().TrimEnd('.');
        if (clean.Length == 0)
        {
            clean = fallback;
        }

        if (clean.Length > 60)
        {
            clean = clean[..60].TrimEnd();
        }

        return tail.Length > 0 ? clean + " - " + tail : clean;
    }

    /// <summary>目标路径：同名往后挂 (2)(3)…，最多试到 999；一个字节都不覆盖已有文件。</summary>
    public static string UniquePath(string folder, string baseName, string ext)
    {
        string path = Path.Combine(folder, baseName + ext);
        for (int i = 2; File.Exists(path) && i < 1000; i++)
        {
            path = Path.Combine(folder, baseName + " (" + i + ")" + ext);
        }

        return path;
    }

    /// <summary>按地址存一发：挑文件夹 → 起唯一名 → 下载。返回落盘全路径；用户取消挑夹返回 null。</summary>
#if !HAS_UNO
    public static async Task<string?> SaveFromUrlAsync(
        Microsoft.UI.Xaml.XamlRoot xamlRoot, string url, string title, string tail, string ext,
        bool fromPicturesLibrary, IProgress<DownloadTick>? progress, CancellationToken ct)
    {
        var picker = new Windows.Storage.Pickers.FolderPicker
        {
            SuggestedStartLocation = fromPicturesLibrary
                ? Windows.Storage.Pickers.PickerLocationId.PicturesLibrary
                : Windows.Storage.Pickers.PickerLocationId.VideosLibrary,
        };
        picker.FileTypeFilter.Add("*");

        // WinUI 3 桌面：不把窗口 hwnd 递给选择器，PickSingleFolderAsync 当场抛 COMException（与发图那枚同一条坑）。
        WinRT.Interop.InitializeWithWindow.Initialize(picker,
            Microsoft.UI.Win32Interop.GetWindowFromWindowId(xamlRoot.ContentIslandEnvironment.AppWindowId));

        Windows.Storage.StorageFolder? folder = await picker.PickSingleFolderAsync();
        if (folder is null)
        {
            return null;
        }

        string path = UniquePath(folder.Path, SafeBaseName(title, "抖音", tail), ext);
        await HttpRangeStream.DownloadToFileAsync(url, path, progress, ct);
        return path;
    }

    /// <summary>
    /// 从本地一份已经解开的文件搬一发到用户挑的文件夹。私信图片走这一发而不是
    /// <see cref="SaveFromUrlAsync"/>：那地址取回来是 AES-GCM 密文，流式存只会落一张打不开的"图"
    /// （见 <see cref="WinDouYin.Service.ImImageCrypto"/>）。
    /// </summary>
    public static async Task<string?> SaveFromLocalAsync(
        Microsoft.UI.Xaml.XamlRoot xamlRoot, string sourcePath, string title, string tail, string ext,
        bool fromPicturesLibrary)
    {
        var picker = new Windows.Storage.Pickers.FolderPicker
        {
            SuggestedStartLocation = fromPicturesLibrary
                ? Windows.Storage.Pickers.PickerLocationId.PicturesLibrary
                : Windows.Storage.Pickers.PickerLocationId.VideosLibrary,
        };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker,
            Microsoft.UI.Win32Interop.GetWindowFromWindowId(xamlRoot.ContentIslandEnvironment.AppWindowId));

        Windows.Storage.StorageFolder? folder = await picker.PickSingleFolderAsync();
        if (folder is null)
        {
            return null;
        }

        string path = UniquePath(folder.Path, SafeBaseName(title, "抖音", tail), ext);
        File.Copy(sourcePath, path, overwrite: false);
        return path;
    }
#else
    public static Task<string?> SaveFromUrlAsync(
        object xamlRoot, string url, string title, string tail, string ext,
        bool fromPicturesLibrary, IProgress<DownloadTick>? progress, CancellationToken ct) =>
        Task.FromResult<string?>(null);
#endif
}
