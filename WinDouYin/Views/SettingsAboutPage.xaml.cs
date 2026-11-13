using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace WinDouYin.Views;

/// <summary>
/// 设置二级页：关于。单产品应用，版式是"顶部居中放大身份区 + 一叠 SettingsCard"，不摆 SettingsExpander；
/// 卡片内部照 WE Tool 的 <c>Views/Info.xaml</c>：链接芯片 + 分组小标题 + 带图标的致谢芯片 + 读数小卡。
/// 页名与页签由 <see cref="SettingsPage"/> 外壳负责，页面实例由 Frame 按 <c>NavigationCacheMode="Required"</c> 缓存。
///
/// 这一页不写设置，所以不取共享的 <c>SettingsViewModel</c>：读数全部来自程序集与运行时，
/// 构造时算一次就够（版本号与架构在进程活着的时候不会变）。
/// 版本号的事实源是工程里的 <c>&lt;Version&gt;</c>，经程序集版本读出来——
/// 不走 <c>AssemblyInformationalVersionAttribute</c> 那类特性反射，Native AOT 裁剪下不保证还在。
/// </summary>
public sealed partial class SettingsAboutPage : Page, ISettingsLocateTarget
{
    /// <summary>本地数据目录；与 ConfigService / App 日志 / MfLog 落在同一处。</summary>
    private static readonly string DataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    /// <summary>展开器头部右侧那枚版本号（照 WE Tool 的 VersionText：只给 Major.Minor.Build）。</summary>
    public string VersionText { get; }

    public string AppVersionText { get; }
    public string RuntimeText { get; }
    public string FrameworkText { get; }
    public string OperatingSystemText { get; }
    public string ArchitectureText { get; }
    public string CompilationText { get; }

    public string DataFolderPath => DataFolder;
    public string SettingsFilePath => Path.Combine(DataFolder, "settings.json");
    public string StartupLogPath => Path.Combine(DataFolder, "startup.log");
    public string ExceptionLogPath => Path.Combine(DataFolder, "exception.log");
    public string PlaybackLogPath => Path.Combine(DataFolder, "mf.log");

    /// <summary>顶栏搜索框在设置页里命中这一条时来这儿找回那颗控件（键见 <see cref="SettingsSearchIndex"/>）。</summary>
    FrameworkElement? ISettingsLocateTarget.FindLocateTarget(string key) => key switch
    {
        "about-version" => HeroPanel,
        "about-environment" => EnvironmentCard,
        "about-data" => DataFolderCard,
        "about-components" => LinksCard,
        _ => null,
    };

    public SettingsAboutPage()
    {
        // 读数必须在 InitializeComponent 之前算完：x:Bind 在 Connect 那一拍取值，晚一步就绑到 null
        Version version = typeof(SettingsAboutPage).Assembly.GetName().Version ?? new Version(1, 0, 0);
        AppVersionText = version.ToString(3);
        VersionText = AppVersionText;
        RuntimeText = RuntimeInformation.FrameworkDescription;
        OperatingSystemText = RuntimeInformation.OSDescription;
        ArchitectureText = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        // AOT 镜像里动态代码编译被关掉，这一枚就是两档编译形态的现成判据
        CompilationText = RuntimeFeature.IsDynamicCodeCompiled ? "JIT" : "Native AOT";
#if HAS_UNO
        // Page 在 Skia 档落在 Uno.UI 程序集里，同一行取到的就是 Uno 自己的版本
        FrameworkText = "Uno Platform " + typeof(Page).Assembly.GetName().Version?.ToString(3);
#else
        FrameworkText = "Windows App SDK " + typeof(Page).Assembly.GetName().Version?.ToString(3);
#endif

        InitializeComponent();
        DataContext = this;

#if HAS_UNO
        // Skia 档没有 Windows App SDK / Vortice / WebView2 这三条依赖，致谢里摆出来是假账
        WindowsSdkLink.Visibility = Visibility.Collapsed;
        VorticeLink.Visibility = Visibility.Collapsed;
        WebViewLink.Visibility = Visibility.Collapsed;
#else
        UnoLink.Visibility = Visibility.Collapsed;
        WebKitLink.Visibility = Visibility.Collapsed;
#endif
    }

    /// <summary>
    /// 复制整段版本信息（反馈问题时贴进 Issue 用）。剪贴板被别的进程占着会抛：
    /// 那时候不弹"已复制"，与音乐页复制音频链接同一口径。
    /// </summary>
    private void OnCopyVersionClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(BuildDiagnosticText());
            Clipboard.SetContent(package);
        }
        catch (Exception ex)
        {
            MfLog.Write("about: 复制版本信息失败 " + ex.Message);
            return;
        }

        // 弹层不跟主窗根元素的运行期主题翻，开一次补一次。
        // TeachingTip **没有 Opened 事件**（WinUI 3 只有 ActionButtonClick / CloseButtonClick / Closed / Closing，
        // 2026-11-13 编译期实测），所以在 IsOpen 置真之前直接涂它自己。
        App.ApplyPopupTheme(CopyDoneTip);
        CopyDoneTip.IsOpen = true;
    }

    /// <summary>六行读数拼成一段纯文本；行标题直接取页面上那几条 resw，不另抄一份文案。</summary>
    private string BuildDiagnosticText() =>
        Strings.Get("Settings_AboutApp/Text") + " " + AppVersionText + "\n"
        + Strings.Get("Settings_AboutRuntime/Text") + "：" + RuntimeText + "\n"
        + Strings.Get("Settings_AboutFramework/Text") + "：" + FrameworkText + "\n"
        + Strings.Get("Settings_AboutOperatingSystem/Text") + "：" + OperatingSystemText + "\n"
        + Strings.Get("Settings_AboutArchitecture/Text") + "：" + ArchitectureText + "\n"
        + Strings.Get("Settings_AboutCompilation/Text") + "：" + CompilationText;

    /// <summary>路径行的「打开」：Tag 上挂着那一行的完整路径。</summary>
    private void OnOpenPathClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
        {
            Reveal(path);
        }
    }

    /// <summary>
    /// 文件还在就交给系统默认程序打开，不在就退到它所在的目录——
    /// 没崩过就没有 exception.log，那颗按钮不能按了没反应。
    /// Skia 档没有 shell 关联，走 xdg-open（同 MCP 页那枚 Reveal）。
    /// </summary>
    private static void Reveal(string path)
    {
        string target = path;
        if (!File.Exists(target) && !Directory.Exists(target))
        {
            string? folder = Path.GetDirectoryName(path);
            target = !string.IsNullOrEmpty(folder) && Directory.Exists(folder) ? folder : DataFolder;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            }
            else
            {
                Process.Start(new ProcessStartInfo("xdg-open", $"\"{target}\"") { UseShellExecute = false });
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("about: 打开路径失败 " + target + " " + ex.Message);
        }
    }

    /// <summary>外链交给默认浏览器；Tag 上挂着 URL（与推荐页「在抖音中打开」同一条路，两档都编得过）。</summary>
    private async void OnOpenLinkClick(object sender, RoutedEventArgs e)
    {
        if (sender is not HyperlinkButton { Tag: string url })
        {
            return;
        }

        try
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri(url));
        }
        catch (Exception ex)
        {
            MfLog.Write("about: 打开链接失败 " + url + " " + ex.Message);
        }
    }

    /// <summary>本程序许可（MIT）全文，离线可读：正文嵌在 resw 里，不赌仓库链接开不开得通。</summary>
    private async void OnShowLicenseClick(object sender, RoutedEventArgs e)
    {
        LicenseText.Text = Strings.Get("Settings_AboutLicenseText");
        await ShowTextDialogAsync(LicenseDialog);
    }

    /// <summary>第三方组件声明：组件名 + 许可 + 项目地址；许可口径取自各包自己的 nuspec / LICENSE，不凭记忆写。</summary>
    private async void OnShowThirdPartyClick(object sender, RoutedEventArgs e)
    {
        ThirdPartyText.Text = Strings.Get("Settings_AboutThirdPartyText");
        await ShowTextDialogAsync(ThirdPartyDialog);
    }

    /// <summary>对话框不跟主窗运行期主题翻：显示前刷一次（与设置外壳那几处同一口径）。</summary>
    private async Task ShowTextDialogAsync(ContentDialog dialog)
    {
        dialog.XamlRoot = XamlRoot;
        dialog.RequestedTheme = App.GetPopupTheme();
        await dialog.ShowAsync();
    }
}