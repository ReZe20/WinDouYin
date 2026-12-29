using System.Collections.ObjectModel;
using System.Text.Json;
using WinDouYin.Models;
using WinDouYin.Service;

namespace WinDouYin.ViewModels;

/// <summary>
/// 设置配置（预设）。默认 / 游戏两份内置只读；在任一内置下改设置时自动落一份「自定义」
/// 把改动装进去，之后继续改就更新那一份。选哪份、自建哪几份落在 settings-presets.json，
/// 当前生效值仍以 settings.json 为准。
/// </summary>
public partial class SettingsViewModel
{
    /// <summary>
    /// 真正属于"设置"的属性：派生量（百分比文案、选中项对象、可见性…）不在这里；
    /// 界面顺手记的 UI 状态（小窗尺寸、表情页签、评论面板开合…）也不算配置——
    /// 否则拖一下小窗就会凭空派生一份自定义配置。
    /// </summary>
    private static readonly HashSet<string> PresetSettingProperties = new(StringComparer.Ordinal)
    {
        nameof(AppSettingsViewModel.StartupPage),
        nameof(AppSettingsViewModel.Theme),
        nameof(AppSettingsViewModel.AppDefaultTheme),
        nameof(AppSettingsViewModel.VideoTitleTheme),
        nameof(AppSettingsViewModel.AccentFollowSystem),
        nameof(AppSettingsViewModel.AccentColor),
        nameof(AppSettingsViewModel.PageTransitions),
        nameof(AppSettingsViewModel.PageCache),
        nameof(AppSettingsViewModel.SelectedPageCacheSize),
        nameof(AppSettingsViewModel.PrefetchKeys),
        nameof(AppSettingsViewModel.VolumeLinked),
        nameof(AppSettingsViewModel.MasterVolume),
        nameof(AppSettingsViewModel.VideoVolume),
        nameof(AppSettingsViewModel.LiveVolume),
        nameof(AppSettingsViewModel.MusicVolume),
        nameof(AppSettingsViewModel.AutoPlay),
        nameof(AppSettingsViewModel.ImageAutoPlay),
        nameof(AppSettingsViewModel.ImageLoop),
        nameof(AppSettingsViewModel.DanmakuOn),
        nameof(AppSettingsViewModel.DanmakuOpacity),
        nameof(AppSettingsViewModel.DanmakuRows),
        nameof(AppSettingsViewModel.DanmakuFont),
        nameof(AppSettingsViewModel.DanmakuSpeed),
        nameof(AppSettingsViewModel.VideoDiskCache),
        nameof(AppSettingsViewModel.StageBackdrop),
        nameof(AppSettingsViewModel.StageBackdropColor),
        nameof(AppSettingsViewModel.StageBackdropImage),
        nameof(AppSettingsViewModel.StageBackdropImageMode),
        nameof(AppSettingsViewModel.StageBackdropTheme),
        nameof(AppSettingsViewModel.PlaylistEdgeMode),
        nameof(AppSettingsViewModel.QualityKey),
        nameof(AppSettingsViewModel.QualityFallback),
        nameof(AppSettingsViewModel.DecodeGpu),
        nameof(AppSettingsViewModel.UseHardwareDecoding),
        nameof(AppSettingsViewModel.VideoSuperResolution),
        nameof(AppSettingsViewModel.VideoSuperResolutionScale),
        nameof(AppSettingsViewModel.AiEnterSends),
        nameof(AppSettingsViewModel.McpEnabled),
        nameof(AppSettingsViewModel.McpPluginId),
        nameof(AppSettingsViewModel.ShortcutKeys),
        nameof(AppSettingsViewModel.GamepadButtons),
        nameof(AppSettingsViewModel.GamepadRumble),
    };

    private readonly SettingsPresetStore _presetStore = new();
    private readonly SemaphoreSlim _presetSaveGate = new(1, 1);
    private string _activePresetId = SettingsPresets.DefaultId;
    private bool _activeCustomDirty;
    private bool _presetsLoaded;
    private int _presetSaveVersion;

    /// <summary>内置两份在前，自建的按创建顺序跟在后面。</summary>
    public ObservableCollection<SettingsPreset> Presets { get; } = [];

    public string ActivePresetId => _activePresetId;

    public string ActivePresetName => FindPreset(_activePresetId)?.DisplayName
        ?? Strings.Get("Settings_PresetDefault");

    public bool ActivePresetIsCustom => FindPreset(_activePresetId) is { IsBuiltIn: false };

    public SettingsPreset? FindPreset(string id) =>
        Presets.FirstOrDefault(preset => string.Equals(preset.Id, id, StringComparison.Ordinal));

    /// <summary>新建对话框的默认名：「自定义」，重了就「自定义 2」「自定义 3」…</summary>
    public string SuggestCustomPresetName() => NextCustomName();

    /// <summary>这个名字是否已经被别的配置占着（内置的按显示名算）。</summary>
    public bool HasPresetName(string? name, SettingsPreset? except = null)
    {
        string trimmed = (name ?? string.Empty).Trim();
        return trimmed.Length > 0 && Presets.Any(preset =>
            !ReferenceEquals(preset, except) &&
            string.Equals(preset.DisplayName, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>切换到某一档：按它的快照整盘回写；动手前先把当前自定义里还没落盘的改动收好。</summary>
    public async Task ApplyPresetAsync(string presetId)
    {
        SettingsPreset? preset = FindPreset(presetId);
        if (preset is null || string.Equals(presetId, _activePresetId, StringComparison.Ordinal))
        {
            return;
        }

        AppSettings? values = preset.IsBuiltIn ? SettingsPresets.CreateSettings(preset.Id) : preset.Settings;
        if (values is null)
        {
            return;
        }

        await PersistActiveCustomPresetAsync();
        await ApplySettingsSnapshotAsync(CloneSettings(values), preset.Id);
    }

    /// <summary>以当前这套设置为底新建一份自定义配置，并切过去。</summary>
    public async Task AddPresetAsync(string name)
    {
        await PersistActiveCustomPresetAsync();

        var custom = new SettingsPreset
        {
            Id = NewCustomId(),
            Name = EnsureUniqueName(name),
            Settings = CapturePresetSettings(),
        };

        Presets.Add(custom);
        _activeCustomDirty = false;
        SetActivePreset(custom.Id);
        await PersistPresetsAsync();
    }

    /// <summary>给当前这份自定义配置改名（内置的不给改）。</summary>
    public async Task RenameActivePresetAsync(string name)
    {
        if (FindPreset(_activePresetId) is not { IsBuiltIn: false } preset)
        {
            return;
        }

        await PersistActiveCustomPresetAsync();
        preset.Name = EnsureUniqueName(name, preset);
        OnPropertyChanged(nameof(ActivePresetName));
        await PersistPresetsAsync();
    }

    /// <summary>删掉当前这份自定义配置，并回到默认档（删完还停在旧值上会与选中项对不上）。</summary>
    public async Task DeleteActivePresetAsync()
    {
        if (FindPreset(_activePresetId) is not { IsBuiltIn: false } preset)
        {
            return;
        }

        Presets.Remove(preset);
        _activeCustomDirty = false;
        await ApplySettingsSnapshotAsync(SettingsPresets.CreateDefaultSettings(), SettingsPresets.DefaultId);
    }

    private async Task LoadPresetsAsync()
    {
        SettingsPresetFile file = await _presetStore.LoadAsync();

        Presets.Clear();
        Presets.Add(SettingsPresets.CreateDefaultPreset());
        Presets.Add(SettingsPresets.CreateGamePreset());

        foreach (SettingsPreset preset in file.Presets ?? [])
        {
            if (preset is null
                || preset.IsBuiltIn
                || preset.Settings is null
                || string.IsNullOrWhiteSpace(preset.Id)
                || FindPreset(preset.Id) is not null)
            {
                continue;
            }

            // 自定义配置的名字正常不会为空；手改坏了就给一个能上屏的兜底名
            preset.Name = string.IsNullOrWhiteSpace(preset.Name) ? "自定义" : preset.Name.Trim();
            Presets.Add(preset);
        }

        _activePresetId = FindPreset(file.ActivePresetId) is null
            ? SettingsPresets.DefaultId
            : file.ActivePresetId;
        _presetsLoaded = true;
        RaiseActivePresetChanged();
    }

    private static bool IsPresetSettingProperty(string? propertyName) =>
        propertyName is not null && PresetSettingProperties.Contains(propertyName);

    /// <summary>
    /// 用户动了一格设置：内置档位下立刻派生一份自定义，把改动装进去；
    /// 已经在自定义里就直接记脏，等 settings.json 那套 500ms 防抖一起落盘。
    /// </summary>
    private void OnPresetSettingChanged()
    {
        if (!_presetsLoaded)
        {
            return;
        }

        if (ActivePresetIsCustom)
        {
            _activeCustomDirty = true;
            return;
        }

        var custom = new SettingsPreset
        {
            Id = NewCustomId(),
            Name = NextCustomName(),
            Settings = CapturePresetSettings(),
        };

        Presets.Add(custom);
        SetActivePreset(custom.Id);
        _activeCustomDirty = true;
    }

    /// <summary>settings.json 落盘之后顺手把当前自定义的快照刷一遍（只有改动过才写盘）。</summary>
    private async Task PersistActiveCustomPresetAsync()
    {
        if (!_activeCustomDirty)
        {
            return;
        }

        _activeCustomDirty = false;
        if (FindPreset(_activePresetId) is { IsBuiltIn: false } preset)
        {
            preset.Settings = CapturePresetSettings();
        }

        await PersistPresetsAsync();
    }

    private async Task ApplySettingsSnapshotAsync(AppSettings snapshot, string activePresetId)
    {
        KeepInterfaceState(snapshot);

        _isBatchUpdating = true;
        try
        {
            _settings = snapshot;
            ApplySettingsToViewModels();
        }
        finally
        {
            _isBatchUpdating = false;
        }

        // 切到自定义档后补记一笔：LoadFrom 会把越界/认不出的值收敛（查重退默认、主题兜底…），
        // 让下一次防抖落盘顺手把收敛后的值回写进这份快照。内置档没有可回写的东西。
        _activeCustomDirty = FindPreset(activePresetId) is { IsBuiltIn: false };
        SetActivePreset(activePresetId);
        await PersistPresetsAsync();
        await SaveAsync();
        OnPropertyChanged(string.Empty);
    }

    /// <summary>快照只带"设置"这一面；小窗尺寸、表情页签这类界面记忆保持当前值，别被旧快照拽回去。</summary>
    private void KeepInterfaceState(AppSettings target)
    {
        target.Version = _settings.Version;
        // 托盘、桌面通知与自启是本机行为：开机自启本来只认注册表，托盘与「关闭窗口时」
        // 不该被「默认/游戏」预设拽回默认值（用户勾过「记住此选项」的那一票要留住）；
        // 系统通知更是系统级权限，不该由预设替用户打开或关掉。
        target.TrayEnabled = _settings.TrayEnabled;
        target.MessageNotificationEnabled = _settings.MessageNotificationEnabled;
        // 消息那四枚同样是本机行为（发送键、自动已读、搜索条数、通知内容）：切预设不该把它们拽回默认值
        target.MessageSendKey = _settings.MessageSendKey;
        target.MessageAutoMarkRead = _settings.MessageAutoMarkRead;
        target.MessageHistoryLimit = _settings.MessageHistoryLimit;
        target.MessageNotificationPreview = _settings.MessageNotificationPreview;
        target.MessageLocalHistory = _settings.MessageLocalHistory;
        target.CloseAction = _settings.CloseAction;
        // 启动弹窗那枚「不再检测」是本机的选择，切预设不该把占用提示重新打开
        target.HotkeyConflictDetection = _settings.HotkeyConflictDetection;
        // 解码显卡依赖本机显卡环境，切预设不该替用户改掉。
        target.DecodeGpu = _settings.DecodeGpu;
        target.MiniWidth = _settings.MiniWidth;
        target.MiniHeight = _settings.MiniHeight;
        target.DownloadFolder = _settings.DownloadFolder;
        // 分享自动保存整套都是聊天面板里选的本机行为：切预设不替用户改两份聊天清单/画质/目录
        target.ShareAutoSaveIncomingChats = [.. _settings.ShareAutoSaveIncomingChats.Select(static chat =>
            new ShareAutoSaveChat { Id = chat.Id, Title = chat.Title, Type = chat.Type })];
        target.ShareAutoSaveOutgoingChats = [.. _settings.ShareAutoSaveOutgoingChats.Select(static chat =>
            new ShareAutoSaveChat { Id = chat.Id, Title = chat.Title, Type = chat.Type })];
        target.ShareAutoSaveQuality = _settings.ShareAutoSaveQuality;
        target.ShareAutoSaveFolder = _settings.ShareAutoSaveFolder;
        target.CommentsPaneOpen = _settings.CommentsPaneOpen;
        target.AiPaneOpen = _settings.AiPaneOpen;
        target.PickerTab = _settings.PickerTab;
        target.PickerHeight = _settings.PickerHeight;
        target.CommentPickerTab = _settings.CommentPickerTab;
        target.CommentPickerHeight = _settings.CommentPickerHeight;
        target.StickerPane = _settings.StickerPane;
        // 代理与 IPv6 开关都是本机行为：切预设不该把用户配好的网络出口悄悄抹掉
        target.DisableIPv6 = _settings.DisableIPv6;
        target.ProxyEnabled = _settings.ProxyEnabled;
        target.ProxyHost = _settings.ProxyHost;
        target.ProxyPort = _settings.ProxyPort;
        target.ProxyScopes = [.. _settings.ProxyScopes];
    }

    private AppSettings CapturePresetSettings()
    {
        var snapshot = new AppSettings();
        AppSettingsVM.SaveTo(snapshot);
        return snapshot;
    }

    /// <summary>
    /// 快照改放进去之前先深拷一份：切换后的编辑都写在 <c>_settings</c> 上，
    /// 直接引用会让内存里的预设跟着未落盘的改动一起变。
    /// </summary>
    private static AppSettings CloneSettings(AppSettings source) =>
        JsonSerializer.Deserialize(
            JsonSerializer.Serialize(source, SettingsJsonContext.Default.AppSettings),
            SettingsJsonContext.Default.AppSettings) ?? new AppSettings();

    private async Task PersistPresetsAsync()
    {
        int version = ++_presetSaveVersion;
        var file = new SettingsPresetFile
        {
            ActivePresetId = _activePresetId,
            Presets = [.. Presets.Where(static preset => !preset.IsBuiltIn)],
        };

        await _presetSaveGate.WaitAsync();
        try
        {
            // 排队期间又有更新的写：让新那发落地，这一发直接作废（它读的是同一份活对象，不是旧副本）
            if (version != _presetSaveVersion)
            {
                return;
            }

            await _presetStore.SaveAsync(file);
        }
        finally
        {
            _presetSaveGate.Release();
        }
    }

    private void SetActivePreset(string id)
    {
        _activePresetId = id;
        RaiseActivePresetChanged();
    }

    private void RaiseActivePresetChanged()
    {
        OnPropertyChanged(nameof(ActivePresetId));
        OnPropertyChanged(nameof(ActivePresetName));
        OnPropertyChanged(nameof(ActivePresetIsCustom));
    }

    private string NextCustomName()
    {
        string plain = Strings.Get("Settings_PresetAutoName");
        if (plain.Length == 0 || plain == "Settings_PresetAutoName")
        {
            plain = "自定义";
        }

        if (!HasPresetName(plain))
        {
            return plain;
        }

        for (int index = 2; index < 10000; index++)
        {
            string candidate = string.Format(Strings.Get("Settings_PresetAutoNameFormat"), index);
            if (!HasPresetName(candidate))
            {
                return candidate;
            }
        }

        return plain + " " + Guid.NewGuid().ToString("N")[..4];
    }

    private string EnsureUniqueName(string? name, SettingsPreset? except = null)
    {
        string trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            trimmed = NextCustomName();
        }

        if (!HasPresetName(trimmed, except))
        {
            return trimmed;
        }

        for (int index = 2; index < 10000; index++)
        {
            string candidate = trimmed + " " + index;
            if (!HasPresetName(candidate, except))
            {
                return candidate;
            }
        }

        return trimmed + " " + Guid.NewGuid().ToString("N")[..4];
    }

    private static string NewCustomId() => "custom-" + Guid.NewGuid().ToString("N");
}
