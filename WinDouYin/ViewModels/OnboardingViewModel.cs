using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinDouYin.Contracts;
using WinDouYin.Controls;
using WinDouYin.Models;

namespace WinDouYin.ViewModels;

public enum OnboardingStep
{
    Backend,
    Login,
    Personalization,
    Playback,
    Privacy,
    Habits,
    Finish,
}

/// <summary>
/// 首次使用向导的视图模型。只投影/写入现有的 AppSettingsViewModel 和 LoginViewModel，
/// 不另建配置账本；向导自己的步骤与播放预设选择只在本次窗口生命周期内保留。
/// </summary>
public sealed class OnboardingViewModel : ObservableObject, IDisposable
{
    public const int TotalSteps = 7;

    private sealed record StepContent(
        string Eyebrow,
        string PageTitle,
        string PageSubtitle,
        string HeroTitle,
        string HeroBody,
        string HeroGlyph,
        string Chip1,
        string Chip2,
        string Chip3);

    private sealed record PlaybackPreset(string Tag, string Title, string Memory, bool Preload, string Quality, string SuperResolution);

    private static readonly PlaybackPreset[] PlaybackPresets =
    [
        new("saver", "节省资源", "low", false, "1080", VideoSuperResolutions.OffTag),
        new("balanced", "均衡", "balanced", true, "2160", VideoSuperResolutions.OffTag),
        new("quality", "画质优先", "high", true, "2160", VideoSuperResolutions.AutoTag),
    ];

    private readonly AppSettingsViewModel _settings;
    private readonly LoginViewModel _login;
    private readonly NavItem _accountPage;
    private readonly bool _backendOnly;
    private OnboardingStep _step = OnboardingStep.Backend;
    private bool _applyingPreset;
    private bool _disposed;
    private bool _backendBusy;
    private string? _backendError;
    private bool _loginRequested;
    private bool _loginBusy;
    private bool _suppressAvatarCache;
    private readonly Dictionary<string, ImageSource?> _avatarCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherQueue? _ui = DispatcherQueue.GetForCurrentThread();

    /// <summary>非当前生效插件的账号清单缓存（按插件 id；从各自 plugins-data 目录只读探回来）。</summary>
    private readonly Dictionary<string, IReadOnlyList<LoginAccountInfo>> _inactiveAccounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _inactiveAccountsStamp = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _inactiveAccountsProbing = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _inactiveAvatarUrl = new(StringComparer.OrdinalIgnoreCase);

    public OnboardingViewModel(SettingsViewModel owner, OnboardingStep startStep = OnboardingStep.Backend, bool backendOnly = false)
    {
        _backendOnly = backendOnly;
        _settings = owner.AppSettingsVM;
        _login = owner.LoginVM;
        StartupPages = [.. _settings.StartupPageOptions.Select(page => new NavItem { Tag = page.Tag, TextKey = page.TitleKey })];
        _accountPage = StartupPages.Single(page => page.Tag == "Account");
        _accountPage.Avatar = _login.Avatar;
        _settings.PropertyChanged += OnSettingsPropertyChanged;
        _login.PropertyChanged += OnLoginPropertyChanged;
        Douyin.FeedChanged += OnBackendFeedChanged;
        _step = backendOnly ? OnboardingStep.Backend : startStep;
        ReloadInstalledPlugins();
        RefreshLoginPlugins();
    }

    public event Action<OnboardingStep>? StepChanged;

    public AppSettingsViewModel Settings => _settings;

    public LoginViewModel Login => _login;

    public OnboardingStep Step => _step;

    public int StepNumber => (int)_step + 1;

    public int PageCount => TotalSteps;

    public int StepIndex => (int)_step;

    public string StepCounter => $"第 {StepNumber} 步，共 {TotalSteps} 步";

    public bool BackendOnly => _backendOnly;

    public bool IsBackend => _step == OnboardingStep.Backend;

    public bool IsPersonalization => _step == OnboardingStep.Personalization;

    public bool IsPlayback => _step == OnboardingStep.Playback;

    public bool IsPrivacy => _step == OnboardingStep.Privacy;

    public bool IsHabits => _step == OnboardingStep.Habits;

    public bool IsLogin => _step == OnboardingStep.Login;

    public bool IsFinish => _step == OnboardingStep.Finish;

    public Visibility BackendVisibility => ToVisibility(IsBackend);

    public bool BackendReady => DouyinBoot.Status is { FromPlugin: true };

    public bool IsBackendBusy => _backendBusy;

    public bool BackendInstallEnabled => !_backendBusy;

    /// <summary>已安装（扫描到）的内容插件列表：空实现时也能看到已装插件并一键启用。</summary>
    public ObservableCollection<BackendPluginChoice> InstalledBackendPlugins { get; } = [];

    public bool HasInstalledBackendPlugins => InstalledBackendPlugins.Count > 0;

    public Visibility BackendInstalledListVisibility => ToVisibility(HasInstalledBackendPlugins);

    /// <summary>没装任何插件时才显示「还没有安装内容插件」那张状态卡；已安装直接显示插件卡片列表。</summary>
    public Visibility BackendStatusCardVisibility => ToVisibility(!HasInstalledBackendPlugins);

    public bool BackendHasActivePlugin => BackendReady;

    public string BackendStatusTitle => _backendBusy
        ? "正在安装插件…"
        : BackendReady
            ? "内容插件已就绪"
            : HasInstalledBackendPlugins ? "内容插件已安装，当前用的是空实现" : "还没有安装内容插件";

    public string BackendStatusDetail
    {
        get
        {
            if (BackendReady && DouyinBoot.Status is { } st)
            {
                string ver = string.IsNullOrWhiteSpace(st.PluginVersion) ? "" : " v" + st.PluginVersion;
                string name = string.IsNullOrWhiteSpace(st.PluginName) ? st.PluginId : st.PluginName;
                return $"{name}{ver} 已加载，现在可以加载视频、账号和消息。";
            }

            if (HasInstalledBackendPlugins)
            {
                return "在下面列表里点「启用」就能切过去，不用重启；也可以再装一个插件包。";
            }

            return "选择或拖入内容插件（.zip、plugin.json 或插件文件夹），装好立即生效，不用重启。";
        }
    }

    public string BackendStatusGlyph => BackendReady ? "\uE73E" : "\uE7BA";

    public string BackendError => _backendError ?? "";

    public bool HasBackendError => !string.IsNullOrEmpty(_backendError);

    public Visibility BackendErrorVisibility => ToVisibility(HasBackendError);

    public Visibility HeroWelcomeIconVisibility => ToVisibility(IsBackend);

    public Visibility HeroContentVisibility => ToVisibility(!IsBackend);

    public Visibility HeroChipsVisibility => ToVisibility(!IsBackend);

    public Visibility PersonalizationVisibility => ToVisibility(IsPersonalization);

    public Visibility PlaybackVisibility => ToVisibility(IsPlayback);

    public Visibility PrivacyVisibility => ToVisibility(IsPrivacy);

    public Visibility HabitsVisibility => ToVisibility(IsHabits);

    public Visibility LoginVisibility => ToVisibility(IsLogin);

    public Visibility FinishVisibility => ToVisibility(IsFinish);

    public bool CanGoBack => !_backendOnly && _step != OnboardingStep.Backend;

    public Visibility BackButtonVisibility => ToVisibility(CanGoBack);

    public Visibility PipsVisibility => ToVisibility(!_backendOnly);

    public Visibility StepCounterVisibility => ToVisibility(!_backendOnly);

    /// <summary>「登录账号」页的插件列表（可拖动排序；不选中）。</summary>
    public ObservableCollection<LoginPluginItem> LoginPlugins { get; } = [];

    /// <summary>点了某枚插件的「添加账号」后，登录面板才出现。</summary>
    public bool LoginFlowActive => IsLogin && _loginRequested;

    public Visibility LoginFlowVisibility => ToVisibility(LoginFlowActive);

    public bool CanSkip => _step != OnboardingStep.Finish;

    public Visibility SkipVisibility => ToVisibility(CanSkip);

    public bool IsLastStep => _backendOnly ? _step == OnboardingStep.Backend : _step == OnboardingStep.Finish;

    public bool NextEnabled => !_backendOnly || BackendReady;

    public string NextLabel => _step switch
    {
        OnboardingStep.Backend => _backendOnly ? "进入应用" : "下一步",
        OnboardingStep.Login => "继续",
        OnboardingStep.Finish => "进入 WinDouYin",
        _ => "下一步",
    };

    public string SkipLabel => _step == OnboardingStep.Backend && !BackendReady ? "稍后再说" : "跳过设置";

    private StepContent Content => _step switch
    {
        OnboardingStep.Backend => new(
            "内容来源",
            "安装内容插件",
            "内容插件提供视频、账号和消息；装好后立即生效，也可以稍后再装。",
            "把喜欢的视频，\n留在桌面上。",
            "原生 Windows 体验、高清播放、多账号与低资源占用，一次设置即可开始。",
            "\uE768",
            "zip / 文件夹",
            "拖拽安装",
            "装好即生效"),
        OnboardingStep.Personalization => new(
            "个性化",
            "个性化你的应用",
            "选择界面明暗、启动页面和主题色。",
            "选一套顺眼的界面",
            "点选卡片预览界面，再为按钮和选中项挑一个喜欢的颜色。",
            "\uE790",
            "浅色 / 深色",
            "启动页",
            "主题色"),
        OnboardingStep.Playback => new(
            "播放体验",
            "选择播放体验",
            "先选一套预设，无需理解所有技术选项。",
            "兼顾画质和资源占用",
            "选择接近你使用习惯的方案，具体选项仍可在播放与缓存设置里继续微调。",
            "\uE950",
            "1080P / 2160P",
            "候场预加载",
            "视频超分"),
        OnboardingStep.Privacy => new(
            "本地数据",
            "隐私与本地存储",
            "控制应用在这台电脑上保存什么，以及通知显示到什么程度。",
            "你的内容，由你决定保存多少",
            "缓存与聊天记录只保存在这台电脑上；关闭开关只会停止写入，不会删除已经保存的文件。",
            "\uE72E",
            "视频磁盘缓存",
            "本地聊天记录",
            "通知内容预览"),
        OnboardingStep.Habits => new(
            "使用习惯",
            "设置使用习惯",
            "这些选项都会即时写入设置，之后可以在设置中修改。",
            "让应用更贴合你的日常",
            "自动连播、弹幕、托盘和开机行为都可以现在决定，也可以稍后调整。",
            "\uE713",
            "自动连播",
            "桌面托盘",
            "关闭窗口行为"),
        OnboardingStep.Login when IsLoggedIn => new(
            "当前账号",
            "你的账号",
            "确认账号后，点击「继续」查看设置摘要。",
            "带上你的关注和收藏",
            "在电脑上查看关注的作者、重温收藏的视频，也可以继续和朋友聊天。",
            "\uE77B",
            "关注动态",
            "我的收藏",
            "私信"),
        OnboardingStep.Login => new(
            "账号（可选）",
            "登录账号",
            "扫码登录，或点击「继续」以游客身份使用。",
            "登录后，解锁完整功能",
            "登录后可以使用关注、收藏、私信等功能。不登录也能直接浏览推荐内容。",
            "\uE77B",
            "关注与朋友",
            "收藏与私信",
            "可随时跳过"),
        OnboardingStep.Finish => new(
            "准备就绪",
            "设置完成",
            "确认下面的摘要，然后进入 WinDouYin。",
            "一切准备好了",
            "进入应用后，可以在「设置」中随时修改这些选项，或重新运行本向导。",
            "\uE73E",
            "确认设置",
            "可随时修改",
            "开始体验"),
        _ => throw new ArgumentOutOfRangeException(),
    };

    public string PageTitle => Content.PageTitle;

    public string PageSubtitle => Content.PageSubtitle;

    public string HeroEyebrow => Content.Eyebrow;

    public string HeroTitle => Content.HeroTitle;

    public string HeroBody => Content.HeroBody;

    public string HeroGlyph => Content.HeroGlyph;

    public string HeroChip1 => Content.Chip1;

    public string HeroChip2 => Content.Chip2;

    public string HeroChip3 => Content.Chip3;

    public ObservableCollection<NavItem> StartupPages { get; }

    public NavItem SelectedStartupPage
    {
        get => StartupPages.First(page => page.Tag == _settings.SelectedStartupPage.Tag);
        set
        {
            if (value is not null) _settings.StartupPage = value.Tag;
        }
    }

    public AppTheme SelectedTheme
    {
        get => AppThemes.Find(_settings.EffectiveTheme);
        set
        {
            if (value is null)
            {
                return;
            }

            if (_settings.IsCustomTheme)
            {
                _settings.SelectedAppDefaultTheme = value;
            }
            else
            {
                _settings.SelectedTheme = value;
            }
        }
    }

    public string ThemeSummary => $"{SelectedTheme.DisplayName} · 主题色{_settings.AccentDisplayName}";

    public string StartupSummary => _settings.SelectedStartupPage.DisplayName;

    private PlaybackPreset? ActivePlaybackPreset => PlaybackPresets.FirstOrDefault(preset =>
        preset.Memory == _settings.SelectedMemoryTier.Tag && preset.Preload == _settings.StandbyPreload &&
        preset.Quality == _settings.QualityKey && preset.SuperResolution == _settings.VideoSuperResolution);

    public bool IsPlaybackSaver => ActivePlaybackPreset?.Tag == "saver";

    public bool IsPlaybackBalanced => ActivePlaybackPreset?.Tag == "balanced";

    public bool IsPlaybackQuality => ActivePlaybackPreset?.Tag == "quality";

    public string SelectedPlaybackTitle => ActivePlaybackPreset?.Title ?? "自定义";

    public string PlaybackHint => ActivePlaybackPreset is null
        ? "当前使用自定义设置。直接点击「下一步」可保留现有设置，也可以选择下面的预设。"
        : "选择最接近你的使用方式，卡片下方列出了这套预设实际会写入的选项。";

    public string SaverFeatures => "1080P · 低内存档 · 关闭候场预加载 · 超分关闭 · 视频缓存开启";

    public string BalancedFeatures => "2160P · 均衡内存档 · 开启候场预加载 · 超分关闭 · 视频缓存开启";

    public string QualityFeatures => "2160P · 高内存档 · 开启候场预加载 · 自动超分 · 视频缓存开启";

    public string PlaybackSummary =>
        $"{SelectedPlaybackTitle} · {QualityTiers.LabelOf(_settings.QualityKey)} · {_settings.SelectedMemoryTier.DisplayName}";

    public string StorageSummary =>
        $"视频缓存{(_settings.VideoDiskCache ? "开启" : "关闭")} · "
        + $"聊天记录{(_settings.MessageLocalHistory ? "本地保存" : "不保存新记录")}";

    public string NotificationSummary => !_settings.MessageNotificationEnabled
        ? "桌面通知关闭"
        : _settings.MessageNotificationPreview ? "桌面通知开启 · 显示内容预览" : "桌面通知开启 · 隐藏内容预览";

    public string HabitsSummary =>
        $"自动连播{(_settings.AutoPlay ? "开" : "关")} · 弹幕{(_settings.DanmakuOn ? "开" : "关")} · "
        + $"{(_settings.TrayEnabled ? "托盘开，关闭时" + _settings.SelectedCloseAction.DisplayName : "托盘关，关闭即退出")} · "
        + $"自启{(_settings.AutoStartEnabled ? "开" : "关")}";

    public bool IsLoggedIn => _login.IsLoggedIn;

    public Visibility AccountVisibility => ToVisibility(IsLoggedIn);

    public Visibility SignInVisibility => ToVisibility(!IsLoggedIn);

    public string AccountName => string.IsNullOrWhiteSpace(_login.Nickname) ? "用户" : _login.Nickname;

    public string LoginSummary => IsLoggedIn ? AccountName : "游客模式（可稍后登录）";

    public void Advance()
    {
        if (_backendOnly || _step == OnboardingStep.Finish)
        {
            return;
        }

        SetStep((OnboardingStep)((int)_step + 1));
    }

    public void Back()
    {
        if (_backendOnly || _step == OnboardingStep.Backend)
        {
            return;
        }

        SetStep((OnboardingStep)((int)_step - 1));
    }

    /// <summary>安装取数后端插件（zip / 文件夹 / plugin.json）并热切换；失败把原因留在页面上。</summary>
    public async Task InstallBackendAsync(string sourcePath)
    {
        if (_backendBusy || string.IsNullOrWhiteSpace(sourcePath))
        {
            return;
        }

        _backendBusy = true;
        _backendError = null;
        RaiseBackendProperties();
        try
        {
            await DouyinBoot.InstallAndSwitchAsync(sourcePath);
        }
        catch (Exception ex)
        {
            _backendError = ex.Message;
            App.Log("向导：安装内容插件失败 · " + ex.Message);
        }
        finally
        {
            _backendBusy = false;
            ReloadInstalledPlugins();
            RaiseBackendProperties();
        }
    }

    /// <summary>删除一个已安装的内容插件（生效中的先切空实现）。</summary>
    public async Task UninstallBackendAsync(string pluginId)
    {
        if (_backendBusy || string.IsNullOrWhiteSpace(pluginId))
        {
            return;
        }

        _backendBusy = true;
        _backendError = null;
        RaiseBackendProperties();
        try
        {
            await DouyinBoot.UninstallPluginAsync(pluginId);
        }
        catch (Exception ex)
        {
            _backendError = ex.Message;
            App.Log("向导：删除内容插件失败 · " + ex.Message);
        }
        finally
        {
            _backendBusy = false;
            ReloadInstalledPlugins();
            RefreshLoginPlugins();
            RaiseBackendProperties();
        }
    }

    /// <summary>启用某个已安装的内容插件（空实现时从列表一键切过去）。</summary>
    public async Task ActivateBackendAsync(string pluginId)
    {
        if (_backendBusy || string.IsNullOrWhiteSpace(pluginId))
        {
            return;
        }

        _backendBusy = true;
        _backendError = null;
        RaiseBackendProperties();
        try
        {
            await DouyinBoot.SwitchBackendAsync(pluginId);
        }
        catch (Exception ex)
        {
            _backendError = ex.Message;
            App.Log("向导：启用内容插件失败 · " + ex.Message);
        }
        finally
        {
            _backendBusy = false;
            ReloadInstalledPlugins();
            RaiseBackendProperties();
        }
    }

    /// <summary>点击某枚插件的「添加账号」：必要时先切到该插件，再让登录面板出现。</summary>
    public async Task StartLoginAsync(LoginPluginItem item)
    {
        if (_loginBusy || item is null || string.IsNullOrWhiteSpace(item.Id))
        {
            return;
        }

        _loginBusy = true;
        try
        {
            string activeId = DouyinBoot.Status is { FromPlugin: true } st ? st.PluginId : "";
            if (!string.Equals(activeId, item.Id, StringComparison.OrdinalIgnoreCase))
            {
                // 切走前先把上一个插件的头像记到它自己名下，别让旧登录态串到新插件
                if (!string.IsNullOrEmpty(activeId) && _login.IsLoggedIn && _login.Avatar is not null)
                {
                    _avatarCache[activeId] = _login.Avatar;
                }

                _suppressAvatarCache = true;
                try
                {
                    await DouyinBoot.SwitchBackendAsync(item.Id);
                    await _login.RefreshLoginStateAsync();
                }
                finally
                {
                    _suppressAvatarCache = false;
                }
            }
            else
            {
                await _login.RefreshLoginStateAsync();
            }
            if (_login.IsLoggedIn)
            {
                RememberActiveAvatar();
            }

            _loginRequested = true;
            SetLoginExpanded(item.Id);
            OnPropertyChanged(nameof(LoginFlowActive));
            OnPropertyChanged(nameof(LoginFlowVisibility));
            RefreshLoginPlugins();
        }
        catch (Exception ex)
        {
            App.Log("向导：添加账号失败 · " + ex.Message);
        }
        finally
        {
            _loginBusy = false;
        }
    }

    /// <summary>退出某个插件的登录（向导登录列表头像上的删除按钮，二次确认后调用）。</summary>
    public async Task SignOutAsync(string pluginId)
    {
        if (_loginBusy || string.IsNullOrWhiteSpace(pluginId))
        {
            return;
        }

        _loginBusy = true;
        try
        {
            string activeId = DouyinBoot.Status is { FromPlugin: true } st ? st.PluginId : "";
            if (!string.Equals(activeId, pluginId, StringComparison.OrdinalIgnoreCase))
            {
                await DouyinBoot.SwitchBackendAsync(pluginId);
            }

            await _login.SignOutAsync();
            _avatarCache.Remove(pluginId);
            _inactiveAccounts.Remove(pluginId);
            _inactiveAccountsStamp.Remove(pluginId);
            _inactiveAvatarUrl.Remove(pluginId);
            _loginRequested = false;
            SetLoginExpanded(null);
            OnPropertyChanged(nameof(LoginFlowActive));
            OnPropertyChanged(nameof(LoginFlowVisibility));
            RefreshLoginPlugins();
        }
        catch (Exception ex)
        {
            App.Log("向导：退出登录失败 · " + ex.Message);
        }
        finally
        {
            _loginBusy = false;
        }
    }

    /// <summary>拖动顺序回写（登录页列表保持用户排的顺序）。</summary>
    public void SetLoginPluginOrder(IReadOnlyList<LoginPluginItem> ordered)
    {
        for (int target = 0; target < ordered.Count; target++)
        {
            int current = LoginPlugins.IndexOf(ordered[target]);
            if (current >= 0 && current != target)
            {
                LoginPlugins.Move(current, target);
            }
        }
    }

    private void SetLoginExpanded(string? pluginId)
    {
        foreach (LoginPluginItem item in LoginPlugins)
        {
            bool expanded = pluginId is not null
                && string.Equals(item.Id, pluginId, StringComparison.OrdinalIgnoreCase);
            item.IsLoginExpanded = expanded;
            if (!expanded)
            {
                item.LoginContent = null;
            }
        }
    }

    private void RememberActiveAvatar()
    {
        string activeId = DouyinBoot.Status is { FromPlugin: true } st ? st.PluginId : "";
        if (!string.IsNullOrEmpty(activeId) && _login.IsLoggedIn && _login.Avatar is not null)
        {
            _avatarCache[activeId] = _login.Avatar;
        }
    }

    private void RefreshLoginPlugins()
    {
        string activeId = DouyinBoot.Status is { FromPlugin: true } st ? st.PluginId : "";
        if (!string.IsNullOrEmpty(activeId) && !_suppressAvatarCache)
        {
            if (_login.IsLoggedIn)
            {
                RememberActiveAvatar();
            }
            else
            {
                _avatarCache.Remove(activeId);
            }
        }

        var scanned = BackendPluginChoice.BuildChoices().Where(c => !c.IsStub).ToList();
        for (int i = LoginPlugins.Count - 1; i >= 0; i--)
        {
            if (!scanned.Any(c => string.Equals(c.Id, LoginPlugins[i].Id, StringComparison.OrdinalIgnoreCase)))
            {
                LoginPlugins.RemoveAt(i);
            }
        }

        foreach (BackendPluginChoice choice in scanned)
        {
            LoginPluginItem? item = LoginPlugins.FirstOrDefault(x => string.Equals(x.Id, choice.Id, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                item = new LoginPluginItem { Id = choice.Id };
                LoginPlugins.Add(item);
            }

            item.Name = choice.Name;
            item.IconSource = choice.IconSource;
            item.HasIcon = choice.HasIcon;
            bool isActive = string.Equals(choice.Id, activeId, StringComparison.OrdinalIgnoreCase);
            item.IsActive = isActive;
            if (isActive)
            {
                _inactiveAccountsProbing.Remove(choice.Id);
                _inactiveAccountsStamp.Remove(choice.Id);
                _inactiveAvatarUrl.Remove(choice.Id);
                item.IsLoggedIn = _login.IsLoggedIn;
                item.Avatar = _avatarCache.TryGetValue(choice.Id, out ImageSource? avatar) ? avatar : null;
                item.Nickname = _login.Nickname.Length > 0
                    ? _login.Nickname
                    : _login.Accounts.FirstOrDefault(static a => a.IsCurrent)?.Nickname ?? string.Empty;
                item.Accounts.Clear();
                foreach (AccountRowViewModel row in _login.Accounts)
                {
                    item.Accounts.Add(row);
                }
            }
            else
            {
                // 非生效插件：从它自己的 plugin-data 目录只读探账号清单（独立上下文里问插件，不切当前插件、不联网）
                EnsureInactiveAccountsProbed(choice.Id);
                IReadOnlyList<LoginAccountInfo> accounts =
                    _inactiveAccounts.TryGetValue(choice.Id, out IReadOnlyList<LoginAccountInfo>? known)
                        ? known
                        : [];
                item.IsLoggedIn = accounts.Count > 0 || _avatarCache.ContainsKey(choice.Id);
                item.Avatar = _avatarCache.TryGetValue(choice.Id, out ImageSource? cachedAvatar) ? cachedAvatar : null;
                LoginAccountInfo? current = accounts.FirstOrDefault(static a => a.IsCurrent) ?? accounts.FirstOrDefault();
                item.Nickname = current?.DisplayName ?? string.Empty;
                item.Accounts.Clear();
                foreach (LoginAccountInfo account in accounts)
                {
                    var row = new AccountRowViewModel(account.Id, account.DisplayName, account.AvatarUrl, account.IsCurrent);
                    item.Accounts.Add(row);
                    LoadAccountRowAvatar(row);
                }

                if (current is not null && current.AvatarUrl.Length > 0)
                {
                    LoadInactivePluginAvatar(item, current.AvatarUrl, current.Id);
                }
            }

            item.NotifyAccountsChanged();
        }
    }

    private static string AccountsStampOf(string pluginId)
    {
        try
        {
            string path = Path.Combine(WinDouYin.PluginHost.PluginDataRoot(pluginId), "accounts.json");
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks.ToString() : "0";
        }
        catch
        {
            return "0";
        }
    }

    private void EnsureInactiveAccountsProbed(string pluginId)
    {
        if (_inactiveAccountsProbing.Contains(pluginId))
        {
            return;
        }

        string stamp = AccountsStampOf(pluginId);
        if (_inactiveAccountsStamp.TryGetValue(pluginId, out string? known) && known == stamp)
        {
            return;
        }

        _inactiveAccountsProbing.Add(pluginId);
        _ = ProbeInactiveAccountsAsync(pluginId, stamp);
    }

    private async Task ProbeInactiveAccountsAsync(string pluginId, string stamp)
    {
        IReadOnlyList<LoginAccountInfo> accounts;
        try
        {
            accounts = await WinDouYin.PluginHost.ProbePluginAccountsAsync(pluginId).ConfigureAwait(false);
        }
        catch
        {
            accounts = [];
        }

        void Apply()
        {
            _inactiveAccountsProbing.Remove(pluginId);
            if (_disposed)
            {
                return;
            }

            _inactiveAccounts[pluginId] = accounts;
            _inactiveAccountsStamp[pluginId] = stamp;
            RefreshLoginPlugins();
        }

        if (_ui is null || _ui.HasThreadAccess)
        {
            Apply();
        }
        else
        {
            _ui.TryEnqueue(Apply);
        }
    }

    private void LoadAccountRowAvatar(AccountRowViewModel row)
    {
        if (row.AvatarUrl.Length == 0)
        {
            return;
        }

        _ = LoadAccountRowAvatarAsync(row);
    }

    private async Task LoadAccountRowAvatarAsync(AccountRowViewModel row)
    {
        try
        {
            ImageSource? source = await BlurCover.LoadAvatarAsync(row.AvatarUrl, row.Uid).ConfigureAwait(false);
            if (source is null)
            {
                return;
            }

            void Apply()
            {
                if (row.Avatar is null)
                {
                    row.Avatar = source;
                }
            }

            if (_ui is null || _ui.HasThreadAccess)
            {
                Apply();
            }
            else
            {
                _ui.TryEnqueue(Apply);
            }
        }
        catch
        {
            // 头像取不到就画人形字形，不影响账号列表
        }
    }

    private void LoadInactivePluginAvatar(LoginPluginItem item, string avatarUrl, string uid)
    {
        if (_inactiveAvatarUrl.TryGetValue(item.Id, out string? loaded) && loaded == avatarUrl)
        {
            return;
        }

        _inactiveAvatarUrl[item.Id] = avatarUrl;
        _ = LoadInactivePluginAvatarAsync(item, avatarUrl, uid);
    }

    private async Task LoadInactivePluginAvatarAsync(LoginPluginItem item, string avatarUrl, string uid)
    {
        try
        {
            ImageSource? source = await BlurCover.LoadAvatarAsync(avatarUrl, uid).ConfigureAwait(false);
            if (source is null)
            {
                return;
            }

            void Apply()
            {
                if (_disposed || !LoginPlugins.Contains(item))
                {
                    return;
                }

                if (!_inactiveAvatarUrl.TryGetValue(item.Id, out string? now) || now != avatarUrl)
                {
                    return;
                }

                _avatarCache[item.Id] = source;
                item.Avatar = source;
            }

            if (_ui is null || _ui.HasThreadAccess)
            {
                Apply();
            }
            else
            {
                _ui.TryEnqueue(Apply);
            }
        }
        catch
        {
            // 同上
        }
    }

    private void ReloadInstalledPlugins()
    {
        InstalledBackendPlugins.Clear();
        foreach (BackendPluginChoice choice in BackendPluginChoice.BuildChoices())
        {
            if (!choice.IsStub)
            {
                InstalledBackendPlugins.Add(choice);
            }
        }

        OnPropertyChanged(nameof(HasInstalledBackendPlugins));
        OnPropertyChanged(nameof(BackendInstalledListVisibility));
        OnPropertyChanged(nameof(BackendStatusCardVisibility));
    }

    public void SelectPlaybackPreset(string? tag)
    {
        var preset = PlaybackPresets.FirstOrDefault(item => item.Tag == tag);
        if (_applyingPreset || preset is null)
        {
            return;
        }

        _applyingPreset = true;
        try
        {
            _settings.SelectedMemoryTier = MemoryTiers.Find(preset.Memory);
            _settings.StandbyPreload = preset.Preload;
            _settings.QualityKey = preset.Quality;
            _settings.VideoSuperResolution = preset.SuperResolution;
            _settings.VideoDiskCache = true;
        }
        finally
        {
            _applyingPreset = false;
        }

        RaisePlaybackProperties();
        RefreshSummary();
    }

    public void RefreshSummary()
    {
        if (_disposed)
        {
            return;
        }

        OnPropertyChanged(nameof(ThemeSummary));
        OnPropertyChanged(nameof(StartupSummary));
        OnPropertyChanged(nameof(PlaybackSummary));
        OnPropertyChanged(nameof(StorageSummary));
        OnPropertyChanged(nameof(NotificationSummary));
        OnPropertyChanged(nameof(HabitsSummary));
        OnPropertyChanged(nameof(LoginSummary));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _settings.PropertyChanged -= OnSettingsPropertyChanged;
        _login.PropertyChanged -= OnLoginPropertyChanged;
        Douyin.FeedChanged -= OnBackendFeedChanged;
    }

    private void OnBackendFeedChanged()
    {
        ReloadInstalledPlugins();
        RefreshLoginPlugins();
        RaiseBackendProperties();
        OnPropertyChanged(nameof(LoginFlowActive));
        OnPropertyChanged(nameof(LoginFlowVisibility));
    }

    private void RaiseBackendProperties()
    {
        OnPropertyChanged(nameof(BackendReady));
        OnPropertyChanged(nameof(BackendHasActivePlugin));
        OnPropertyChanged(nameof(IsBackendBusy));
        OnPropertyChanged(nameof(BackendInstallEnabled));
        OnPropertyChanged(nameof(BackendStatusTitle));
        OnPropertyChanged(nameof(BackendStatusDetail));
        OnPropertyChanged(nameof(BackendStatusGlyph));
        OnPropertyChanged(nameof(BackendError));
        OnPropertyChanged(nameof(HasBackendError));
        OnPropertyChanged(nameof(BackendErrorVisibility));
        OnPropertyChanged(nameof(NextEnabled));
        OnPropertyChanged(nameof(NextLabel));
        OnPropertyChanged(nameof(SkipLabel));
    }

    private void SetStep(OnboardingStep step)
    {
        if (_step == step)
        {
            return;
        }

        _step = step;
        if (step == OnboardingStep.Login)
        {
            _loginRequested = false;
            SetLoginExpanded(null);
            RefreshLoginPlugins();
        }

        RaiseStepProperties();
        if (step == OnboardingStep.Finish)
        {
            RefreshSummary();
        }

        StepChanged?.Invoke(step);
    }

    private void RaiseStepProperties()
    {
        OnPropertyChanged(nameof(Step));
        OnPropertyChanged(nameof(IsBackend));
        OnPropertyChanged(nameof(BackendVisibility));
        OnPropertyChanged(nameof(BackButtonVisibility));
        OnPropertyChanged(nameof(PipsVisibility));
        OnPropertyChanged(nameof(StepCounterVisibility));
        OnPropertyChanged(nameof(NextEnabled));
        OnPropertyChanged(nameof(LoginFlowActive));
        OnPropertyChanged(nameof(LoginFlowVisibility));
        OnPropertyChanged(nameof(StepNumber));
        OnPropertyChanged(nameof(StepCounter));
        OnPropertyChanged(nameof(StepIndex));
        OnPropertyChanged(nameof(IsPersonalization));
        OnPropertyChanged(nameof(IsPlayback));
        OnPropertyChanged(nameof(IsPrivacy));
        OnPropertyChanged(nameof(IsHabits));
        OnPropertyChanged(nameof(IsLogin));
        OnPropertyChanged(nameof(IsFinish));
        OnPropertyChanged(nameof(HeroWelcomeIconVisibility));
        OnPropertyChanged(nameof(HeroContentVisibility));
        OnPropertyChanged(nameof(HeroChipsVisibility));
        OnPropertyChanged(nameof(PersonalizationVisibility));
        OnPropertyChanged(nameof(PlaybackVisibility));
        OnPropertyChanged(nameof(PrivacyVisibility));
        OnPropertyChanged(nameof(HabitsVisibility));
        OnPropertyChanged(nameof(LoginVisibility));
        OnPropertyChanged(nameof(FinishVisibility));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanSkip));
        OnPropertyChanged(nameof(SkipVisibility));
        OnPropertyChanged(nameof(IsLastStep));
        OnPropertyChanged(nameof(NextLabel));
        RaisePageContentProperties();
    }

    private void RaisePageContentProperties()
    {
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(PageSubtitle));
        OnPropertyChanged(nameof(HeroEyebrow));
        OnPropertyChanged(nameof(HeroTitle));
        OnPropertyChanged(nameof(HeroBody));
        OnPropertyChanged(nameof(HeroGlyph));
        OnPropertyChanged(nameof(HeroChip1));
        OnPropertyChanged(nameof(HeroChip2));
        OnPropertyChanged(nameof(HeroChip3));
    }

    private void RaisePlaybackProperties()
    {
        OnPropertyChanged(nameof(IsPlaybackSaver));
        OnPropertyChanged(nameof(IsPlaybackBalanced));
        OnPropertyChanged(nameof(IsPlaybackQuality));
        OnPropertyChanged(nameof(SelectedPlaybackTitle));
        OnPropertyChanged(nameof(PlaybackHint));
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_applyingPreset) return;

        if (e.PropertyName is nameof(AppSettingsViewModel.Theme) or nameof(AppSettingsViewModel.AppDefaultTheme))
        {
            OnPropertyChanged(nameof(SelectedTheme));
        }
        else if (e.PropertyName == nameof(AppSettingsViewModel.SelectedStartupPage))
        {
            OnPropertyChanged(nameof(SelectedStartupPage));
        }
        else if (e.PropertyName is nameof(AppSettingsViewModel.SelectedMemoryTier) or nameof(AppSettingsViewModel.StandbyPreload)
            or nameof(AppSettingsViewModel.QualityKey) or nameof(AppSettingsViewModel.VideoSuperResolution))
        {
            RaisePlaybackProperties();
        }

        RefreshSummary();
    }

    private void OnLoginPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LoginViewModel.Avatar))
        {
            _accountPage.Avatar = _login.Avatar;
            if (_loginRequested)
            {
                _loginRequested = false;
                SetLoginExpanded(null);
                OnPropertyChanged(nameof(LoginFlowActive));
                OnPropertyChanged(nameof(LoginFlowVisibility));
                RefreshLoginPlugins();
            }
        }

        if (e.PropertyName == nameof(LoginViewModel.IsLoggedIn))
        {
            OnPropertyChanged(nameof(AccountVisibility));
            OnPropertyChanged(nameof(SignInVisibility));
            OnPropertyChanged(nameof(IsLoggedIn));
            if (_login.IsLoggedIn)
            {
                _loginRequested = false;
                RefreshLoginPlugins();
            }

            OnPropertyChanged(nameof(LoginFlowActive));
            OnPropertyChanged(nameof(LoginFlowVisibility));
            if (IsLogin)
            {
                RaisePageContentProperties();
            }
        }

        if (e.PropertyName is nameof(LoginViewModel.IsLoggedIn) or nameof(LoginViewModel.Nickname))
        {
            OnPropertyChanged(nameof(AccountName));
            OnPropertyChanged(nameof(LoginSummary));
        }
    }

    private static Visibility ToVisibility(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;
}
