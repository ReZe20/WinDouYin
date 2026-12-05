using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.ViewModels;
using WinRT.Interop;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace WinDouYin.Controls;

/// <summary>
/// 「下载视频」对话框：先挑画质、再挑保存位置，两样齐了「下载」才按得下去。
/// 界面状态全在 <see cref="VM"/> 上（x:Bind 出去），这里只做一件控件做不到的事——开系统选夹器。
///
/// 只在 Windows 档成立：选夹器要 <c>Microsoft.UI.Win32Interop</c> 把窗口句柄喂进去，
/// Skia 档没有对应实现（与视频页「保存视频」在那一档整条缺席是同一个原因，见 Uno 头工程的 _WinOnly）。
/// </summary>
public sealed partial class DownloadDialog : ContentDialog
{
    public DownloadDialog(DownloadDialogViewModel vm)
    {
        VM = vm;
        InitializeComponent();
    }

    /// <summary>这张对话框的全部界面状态；宿主拿到它读「选了哪一档、存到哪」。</summary>
    public DownloadDialogViewModel VM { get; }

    /// <summary>「浏览」：系统选夹器。挑完只写 VM，路径那一行自己会刷（x:Bind OneWay）。</summary>
    private async void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.VideosLibrary,
            };
            picker.FileTypeFilter.Add("*");

            // WinUI 3 桌面：不把窗口 hwnd 递给选择器，PickSingleFolderAsync 当场抛 COMException。
            IntPtr hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(
                XamlRoot.ContentIslandEnvironment.AppWindowId);
            InitializeWithWindow.Initialize(picker, hwnd);

            StorageFolder? folder = await picker.PickSingleFolderAsync();
            if (folder is not null)
            {
                VM.FolderPath = folder.Path;
            }
        }
        catch (Exception ex)
        {
            // 选夹器打不开不该让整张对话框崩掉：主按钮仍按不下去，用户可以重试或取消。
            App.Log("下载对话框选夹失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }
}
