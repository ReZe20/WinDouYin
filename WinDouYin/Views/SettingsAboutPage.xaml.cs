using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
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
public sealed partial class SettingsAboutPage : Page, ISettingsLocateTarget, INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private void NotifyPropertyChanged([CallerMemberName] string name = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>本地数据目录；与 ConfigService / App 日志 / MfLog 落在同一处。</summary>
    private static readonly string DataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    /// <summary>展开器头部右侧那枚版本号（照 WE Tool 的 VersionText：只给 Major.Minor.Build）。</summary>
    public string VersionText { get; }

    public string AppVersionText { get; }
    public string RuntimeText { get; }

    /// <summary>技术栈芯片上的 .NET 版本：与 RuntimeText 同源，运行时取，不写死。</summary>
    public string DotNetStackText { get; }
    public string FrameworkText { get; }
    public string OperatingSystemText { get; }
    public string ArchitectureText { get; }
    public string CompilationText { get; }

    /// <summary>贡献者卡片数据：硬编码在 ContributorsData，构造时取一次（照 WE Tool 的 Info 页）。</summary>
    public IReadOnlyList<Models.Contributor> Contributors { get; } = ContributorsData.Main;

    // ── 取数后端插件（运行期热切换，设置 → 关于）─────────────────────────

    /// <summary>下拉里的候选：扫到的后端插件 + 空实现（Stub）。</summary>
    public ObservableCollection<Models.BackendPluginChoice> BackendChoices { get; } = [];

    private Models.BackendPluginChoice? _selectedBackend;
    private bool _switchingBackend;
    private string _backendStatusText = "尚未挂载取数后端";

    public Models.BackendPluginChoice? SelectedBackend
    {
        get => _selectedBackend;
        set
        {
            if (ReferenceEquals(_selectedBackend, value))
            {
                return;
            }

            _selectedBackend = value;
            NotifyPropertyChanged();
            NotifyPropertyChanged(nameof(CanSwitchBackend));
        }
    }

    public bool IsSwitchingBackend => _switchingBackend;

    public bool CanSwitchBackend => !_switchingBackend && _selectedBackend is not null;

    public string BackendStatusText
    {
        get => _backendStatusText;
        private set
        {
            if (_backendStatusText == value)
            {
                return;
            }

            _backendStatusText = value;
            NotifyPropertyChanged();
        }
    }

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        ReloadBackendChoices();
        BackendStatusText = DescribeBackend(DouyinBoot.Status);
    }

    /// <summary>关于页那句状态：只写人看的（插件名+版本 / 空实现），不塞 id、contract、目录。</summary>
    private static string DescribeBackend(BackendPluginStatus? status)
    {
        if (status is not { FromPlugin: true })
        {
            return "当前：空实现（未安装后端插件）";
        }

        string name = string.IsNullOrWhiteSpace(status.PluginName) ? status.PluginId : status.PluginName;
        string version = string.IsNullOrWhiteSpace(status.PluginVersion) ? "" : " v" + status.PluginVersion;
        return $"当前：{name}{version}";
    }

    /// <summary>重扫已装插件重建下拉（保留当前选择；找不到就选回生效的那枚）。</summary>
    private void ReloadBackendChoices()
    {
        string activeId = DouyinBoot.Status is { FromPlugin: true } st ? st.PluginId : DouyinBoot.StubId;
        string wanted = _selectedBackend?.Id ?? activeId;
        BackendChoices.Clear();
        foreach (Models.BackendPluginChoice choice in Models.BackendPluginChoice.BuildChoices())
        {
            BackendChoices.Add(choice);
        }

        SelectedBackend = BackendChoices.FirstOrDefault(c => string.Equals(c.Id, wanted, StringComparison.OrdinalIgnoreCase))
            ?? BackendChoices.FirstOrDefault();
    }

    /// <summary>点「切换」：运行期热切换取数后端（选当前那枚＝重读 dll 热重载）；失败在 Description 里报原因。</summary>
    private async void OnSwitchBackendClick(object sender, RoutedEventArgs e)
    {
        Models.BackendPluginChoice? choice = _selectedBackend;
        if (choice is null || _switchingBackend)
        {
            return;
        }

        _switchingBackend = true;
        NotifyPropertyChanged(nameof(IsSwitchingBackend));
        NotifyPropertyChanged(nameof(CanSwitchBackend));
        try
        {
            BackendPluginStatus status = await DouyinBoot.SwitchBackendAsync(choice.Id);
            BackendStatusText = DescribeBackend(status);
            App.Log("设置：热切换取数后端 · " + status.Note);
            ReloadBackendChoices();
        }
        catch (Exception ex)
        {
            BackendStatusText = "切换失败：" + ex.Message;
            App.Log("设置：热切换取数后端失败 · " + ex.Message);
        }
        finally
        {
            _switchingBackend = false;
            NotifyPropertyChanged(nameof(IsSwitchingBackend));
            NotifyPropertyChanged(nameof(CanSwitchBackend));
        }
    }

    /// <summary>Issue 模板正文：由两个勾选框派生，勾选变化时重算并通知 TextBox 刷新。</summary>
    public string IssueTemplateText { get; private set; } = string.Empty;

    private bool _scrubNames = true;
    private bool _includeLog = true;

    /// <summary>是否把用户目录/账号/计算机名抹成占位符（照 Arke 的 mask_names）。</summary>
    public bool ScrubNames
    {
        get => _scrubNames;
        set
        {
            if (_scrubNames == value) return;
            _scrubNames = value;
            RecomputeIssueTemplate();
            NotifyPropertyChanged();
        }
    }

    /// <summary>是否附带最近日志行（照 Arke 的 include_log）。</summary>
    public bool IncludeLog
    {
        get => _includeLog;
        set
        {
            if (_includeLog == value) return;
            _includeLog = value;
            RecomputeIssueTemplate();
            NotifyPropertyChanged();
        }
    }

    private void RecomputeIssueTemplate()
    {
        IssueTemplateText = BuildIssueBody(ScrubNames, IncludeLog);
        NotifyPropertyChanged(nameof(IssueTemplateText));
    }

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
        "about-contributors" => ContributorsCard,
        _ => null,
    };

    private void OnReplayIconClick(object sender, RoutedEventArgs e) => AboutIcon.Replay();

    public SettingsAboutPage()
    {
        // 读数必须在 InitializeComponent 之前算完：x:Bind 在 Connect 那一拍取值，晚一步就绑到 null
        Version version = typeof(SettingsAboutPage).Assembly.GetName().Version ?? new Version(1, 0, 0);
        AppVersionText = version.ToString(3);
        VersionText = AppVersionText;
        RuntimeText = RuntimeInformation.FrameworkDescription;
        DotNetStackText = RuntimeText;
        OperatingSystemText = RuntimeInformation.OSDescription;
        ArchitectureText = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        // AOT 镜像里动态代码编译被关掉，这一枚就是两档编译形态的现成判据
        CompilationText = RuntimeFeature.IsDynamicCodeCompiled ? "JIT" : "Native AOT";
        // Issue 模板在 InitializeComponent 前算完（x:Bind 在 Connect 那一拍取值）
        IssueTemplateText = BuildIssueBody(ScrubNames, IncludeLog);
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

    /// <summary>
    /// 复制 Issue 模板到剪贴板，用户自己粘进 GitHub Issue。剪贴板被占时写日志、不弹回执，
    /// 与「复制版本信息」同一口径；模板本体在 IssueTemplateText，这里不再另拼一份。
    /// </summary>
    private void OnCopyIssueTemplateClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(IssueTemplateText);
            Clipboard.SetContent(package);
        }
        catch (Exception ex)
        {
            MfLog.Write("about: 复制 Issue 模板失败 " + ex.Message);
            return;
        }

        App.ApplyPopupTheme(CopyDoneTip);
        CopyDoneTip.IsOpen = true;
    }

    /// <summary>issue 正文：复现框架 + 环境 + 关键设置 + 日志路径，全部离线可读口径。</summary>
    private string BuildIssueBody(bool scrub, bool withLog)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("## 复现步骤");
        sb.AppendLine();
        sb.AppendLine("1.");
        sb.AppendLine("2.");
        sb.AppendLine("3.");
        sb.AppendLine();
        sb.AppendLine("## 预期行为");
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("## 实际行为");
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("## 复现频率");
        sb.AppendLine();
        sb.AppendLine("- 每次 / 偶尔 / 只出现一次（请保留适用项）");
        sb.AppendLine();
        sb.AppendLine("## 环境信息（请勿删除）");
        sb.AppendLine();
        sb.AppendLine("```");
        sb.AppendLine(scrub ? Scrub(BuildDiagnosticText()) : BuildDiagnosticText());
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("## 关键设置（请勿删除）");
        sb.AppendLine();
        sb.AppendLine("```");
        sb.AppendLine(ReadKeySettings());
        sb.AppendLine("```");
        sb.AppendLine();
        if (withLog)
        {
            sb.AppendLine("## 最近日志（" + (scrub ? "已脱敏" : "未脱敏") + "，请勿删除）");
            sb.AppendLine();
            sb.AppendLine("```text");
            sb.AppendLine(ReadRecentLogs(scrub));
            sb.AppendLine("```");
            sb.AppendLine();
        }
        sb.AppendLine();
        sb.AppendLine("## 补充");
        sb.AppendLine();
        sb.AppendLine("<!-- 截图、复现视频链接等。请勿粘贴 cookie / sessionid / guard 材料等账号凭据。 -->");
        return sb.ToString();
    }

    /// <summary>
    /// 最近日志行（每个文件取末尾若干行），照 Arke「Report a problem」的口径：
    /// 贴内容而不是路径——别人打不开你机器上的文件，路径只有暴露用户名的坏处。
    /// 先脱敏再展示：用户目录/账号/计算机名换成占位符（同 arke_core::scrub 的做法）。
    /// </summary>
    private string ReadRecentLogs(bool scrub)
    {
        (string Label, string Path)[] logs =
        [
            ("exception.log", ExceptionLogPath),
            ("mf.log", PlaybackLogPath),
            ("startup.log", StartupLogPath),
        ];

        var sb = new System.Text.StringBuilder();
        foreach (var (label, path) in logs)
        {
            sb.AppendLine("--- " + label + " ---");
            try
            {
                if (!File.Exists(path))
                {
                    sb.AppendLine("（未生成）");
                    continue;
                }

                // 只读末尾 20 行：异常堆栈常把编译机路径带进来，脱敏在下面统一做
                string[] lines = File.ReadAllLines(path);
                int start = Math.Max(0, lines.Length - 20);
                foreach (string line in lines.AsSpan(start).ToArray())
                {
                    sb.AppendLine(scrub ? Scrub(line) : line);
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("读取失败：" + ex.Message);
            }
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 脱敏（照 Arke scrub 的占位符口径）：用户目录 → %USERPROFILE%，
    /// 账号名 → &lt;user&gt;，计算机名 → &lt;pc&gt;。best-effort 文本替换，
    /// 用户能在复制前看到结果，确认没有别的敏感信息再发。
    /// </summary>
    private static string Scrub(string line)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            line = line.Replace(home, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
            // 日志里路径可能以转义形式出现（如 JSON 字符串中的 \\）
            line = line.Replace(home.Replace('\\', '/'), "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        }

        string user = Environment.UserName;
        if (user.Length >= 2)
        {
            line = ReplaceWord(line, user, "<user>");
        }

        string pc = Environment.MachineName;
        if (pc.Length >= 2)
        {
            line = ReplaceWord(line, pc, "<pc>");
        }
        return line;
    }

    /// <summary>整词替换（大小写不敏感），避免把用户名子串从别的词里切出来。</summary>
    private static string ReplaceWord(string text, string word, string token) =>
        System.Text.RegularExpressions.Regex.Replace(
            text, @"(?<![A-Za-z0-9_])" + System.Text.RegularExpressions.Regex.Escape(word) + @"(?![A-Za-z0-9_])",
            token, System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>从 settings.json 读几枚与排障最相关的键；按真实键名取，缺文件/解析失败写"未生成"。</summary>
    private static string ReadKeySettings()
    {
        string[] keys = ["QualityKey", "DecodeGpu", "UseHardwareDecoding", "CropEngine", "CropGpu",
                         "AutoCropBlackBars", "VideoDiskCache", "MemoryTier", "ProxyEnabled", "StartupPage"];
        try
        {
            if (!File.Exists(Path.Combine(DataFolder, "settings.json")))
            {
                return "settings.json 未生成";
            }

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(DataFolder, "settings.json")));
            var sb = new System.Text.StringBuilder();
            foreach (string key in keys)
            {
                string value = doc.RootElement.TryGetProperty(key, out JsonElement el)
                    ? el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : el.ToString()
                    : "（未设置）";
                sb.AppendLine(key + "：" + value);
            }
            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return "读取 settings.json 失败：" + ex.Message;
        }
    }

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

    /// <summary>
    /// 在 GitHub 提交：把当前 TextBox 里的模板作为 body 打开新 Issue 页（GitHub 官方 URL 参数）。
    /// 文本框保留，这颗按钮只是把已生成的模板送过去；长度按 Arke 的 7500 上限兜底，
    /// 超了就把日志段剪短，环境/设置/复现框架不动。
    /// </summary>
    private async void OnSubmitIssueClick(object sender, RoutedEventArgs e)
    {
        string body = IssueTemplateText;
        string MakeUrl(string text) => "https://github.com/ReZe20/WinDouYin/issues/new"
            + "?labels=bug"
            + "&title=" + Uri.EscapeDataString("[Bug] ")
            + "&body=" + Uri.EscapeDataString(text);

        const int MaxUrl = 7500;
        if (MakeUrl(body).Length > MaxUrl)
        {
            int marker = body.IndexOf("## 最近日志", StringComparison.Ordinal);
            if (marker >= 0)
            {
                string head = body[..marker];
                string[] logLines = body[marker..].Split('\n');
                while (logLines.Length > 1 && MakeUrl(head + string.Join('\n', logLines)).Length > MaxUrl)
                {
                    logLines = logLines[..^1];
                }
                body = head + string.Join('\n', logLines);
            }
        }

        try
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri(MakeUrl(body)));
        }
        catch (Exception ex)
        {
            MfLog.Write("about: 打开 GitHub Issue 失败 " + ex.Message);
        }
    }

    /// <summary>刷新：重新读日志与设置，重算模板（报告开着的时候日志可能已经滚过一大截）。</summary>
    private void OnRefreshIssueTemplateClick(object sender, RoutedEventArgs e)
    {
        RecomputeIssueTemplate();
        App.ApplyPopupTheme(CopyDoneTip);
        CopyDoneTip.IsOpen = true;
    }

    /// <summary>保存报告到 Downloads，时间戳文件名；不弹选择器（照 Arke 的直接落盘）。</summary>
    private void OnSaveIssueTemplateClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string downloads = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(downloads);
            string path = Path.Combine(downloads,
                "WinDouYin-issue-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
            File.WriteAllText(path, IssueTemplateText);
            Reveal(path);
        }
        catch (Exception ex)
        {
            MfLog.Write("about: 保存 Issue 模板失败 " + ex.Message);
        }
    }

    /// <summary>打开日志所在目录（不是贴路径给用户看，是让他能自己取完整日志）。</summary>
    private void OnOpenLogFolderClick(object sender, RoutedEventArgs e) => Reveal(DataFolder);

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
