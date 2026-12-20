using Microsoft.UI.Xaml;
using WinDouYin.ViewModels;

namespace WinDouYin;

/// <summary>
/// 设置二级页交出「这一条设置归哪个元素」的那道门：顶栏搜索框在设置页里只搜设置，
/// 命中后由 <see cref="Views.SettingsPage"/> 切到对应页签、按这张登记表的键来这一页找回那颗控件。
/// </summary>
public interface ISettingsLocateTarget
{
    /// <summary>按登记键取这一页上的那颗元素；这一页没有这个键就回 null。</summary>
    FrameworkElement? FindLocateTarget(string key);
}

/// <summary>一条能搜到的设置项：落在哪个二级页签、标题与描述读哪两条 resw、点它要找回哪个键。</summary>
public sealed record SettingsSearchEntry(string Key, int Tab, string TitleKey, string DescriptionKey, string TabKey);

/// <summary>
/// 顶栏搜索框在设置页里的那张登记表。
///
/// 表是手工登记的：加一条设置要在这一行登记，同时在对应的二级页给那颗控件挂 <c>x:Name</c>、
/// 在它的 <see cref="ISettingsLocateTarget.FindLocateTarget"/> 里认这个键——三处少一处，
/// 表现就是"搜得到但跳不过去"或"根本没进候选"。
/// 标题与描述不在这里抄一份文案，直接指设置页自己那两条 resw 键，改设置文案时不会两头对不上；
/// 展开卡子项按规范不显示 Description 的，描述指同组的 <c>*Search.Description</c> 检索说明。
/// 代码取带点的资源名要写成斜杠（MRT 口径，见 <see cref="Strings"/> 与 SettingsGeneralPage 里重置确认框那几行）。
/// </summary>
public static class SettingsSearchIndex
{
    public static readonly IReadOnlyList<SettingsSearchEntry> Entries =
    [
        new("startup-page", 0, "Settings_StartupPage/Header", "Settings_StartupPage/Description", "Settings_Program/Text"),
#if !HAS_UNO
        new("onboarding", 0, "Settings_Onboarding/Header", "Settings_Onboarding/Description", "Settings_Program/Text"),
#endif
        new("theme", 0, "Settings_Theme/Header", "Settings_Theme/Description", "Settings_Program/Text"),
        new("theme-accent", 0, "Settings_ThemeAccent/Header", "Settings_ThemeAccent/Description", "Settings_Program/Text"),
        new("tray-enabled", 0, "Settings_TrayEnabled/Header", "Settings_TrayEnabled/Description", "Settings_Program/Text"),
        new("message-notification", 0, "Settings_MessageNotification/Header", "Settings_MessageNotification/Description", "Settings_Program/Text"),
        new("auto-start", 0, "Settings_AutoStart/Header", "Settings_AutoStart/Description", "Settings_Program/Text"),
        new("close-action", 0, "Settings_CloseAction/Header", "Settings_CloseAction/Description", "Settings_Program/Text"),
        new("memory-tier", 0, "Settings_MemoryTier/Header", "Settings_MemoryTier/Description", "Settings_Program/Text"),
        new("standby-preload", 0, "Settings_StandbyPreload/Header", "Settings_StandbyPreload/Description", "Settings_Program/Text"),
        new("memory-readout", 0, "Settings_MemoryReadout/Header", "Settings_MemoryReadout/Description", "Settings_Program/Text"),
        new("page-transitions", 1, "Settings_PageTransitions/Header", "Settings_PageTransitions/Description", "Settings_Pages/Text"),
        new("page-cache", 1, "Settings_PageCache/Header", "Settings_PageCache/Description", "Settings_Pages/Text"),
        new("page-cache-size", 1, "Settings_PageCacheSize/Header", "Settings_PageCacheSize/Description", "Settings_Pages/Text"),
        new("page-prefetch", 1, "Settings_Prefetch/Text", "Settings_PrefetchDescription/Text", "Settings_Pages/Text"),
        new("profile-image-cache", 1, "Settings_ProfileImageCache/Header", "Settings_ProfileImageCache/Description", "Settings_Pages/Text"),
        new("profile-tab-prefetch", 1, "Settings_ProfileTabPrefetch/Header", "Settings_ProfileTabPrefetch/Description", "Settings_Pages/Text"),
        new("sound-master", 2, "Settings_Sound/Header", "Settings_Sound/Description", "Settings_Playback/Text"),
        new("sound-linked", 2, "Settings_SoundLinked/Header", "Settings_SoundLinked/Description", "Settings_Playback/Text"),
        new("sound-video", 2, "Settings_SoundVideo/Header", "Settings_SoundVideo/Description", "Settings_Playback/Text"),
        new("sound-live", 2, "Settings_SoundLive/Header", "Settings_SoundLive/Description", "Settings_Playback/Text"),
        new("sound-music", 2, "Settings_SoundMusic/Header", "Settings_SoundMusic/Description", "Settings_Playback/Text"),
        // 硬解这枚卡只挂一行生效提示，搜索候选也把它带上（见 ScopedSearchHit）
        new("stage-backdrop", 2, "Settings_StageBackdrop/Header", "Settings_StageBackdrop/Description", "Settings_Playback/Text"),
        new("playlist-edge-mode", 2, "Settings_PlaylistEdgeMode/Header", "Settings_PlaylistEdgeMode/Description", "Settings_Playback/Text"),
        new("default-quality", 2, "Settings_DefaultQuality/Header", "Settings_DefaultQuality/Description", "Settings_Playback/Text"),
#if !HAS_UNO
        new("high-performance-playback", 2, "Settings_HighPerformancePlayback/Header", "Settings_HighPerformancePlayback/Description", "Settings_Playback/Text"),
#endif
        new("hardware-decoding", 2, "Settings_HardwareDecoding/Header", "Settings_HardwareDecoding/Description", "Settings_Playback/Text"),
        new("decode-gpu", 2, "Settings_DecodeGpu/Header", "Settings_DecodeGpu/Description", "Settings_Playback/Text"),
        new("history-resume", 2, "Settings_HistoryResume/Header", "Settings_HistoryResume/Description", "Settings_Playback/Text"),
        new("auto-crop-blackbars", 2, "Settings_AutoCropBlackBars/Header", "Settings_AutoCropBlackBars/Description", "Settings_Playback/Text"),
        new("crop-engine", 2, "Settings_CropEngine/Header", "Settings_CropEngine/Description", "Settings_Playback/Text"),
        new("crop-gpu", 2, "Settings_CropGpu/Header", "Settings_CropGpu/Description", "Settings_Playback/Text"),
        new("clear-crop-cache", 2, "Settings_ClearCropCache/Header", "Settings_ClearCropCache/Description", "Settings_Playback/Text"),
#if !HAS_UNO
        new("video-super-resolution", 2, "Settings_VideoSuperResolution/Header", "Settings_VideoSuperResolution/Description", "Settings_Playback/Text"),
        new("video-super-resolution-scale", 2, "Settings_VideoSuperResolutionScale/Header", "Settings_VideoSuperResolutionScale/Description", "Settings_Playback/Text"),
#endif
        new("video-cache", 2, "Settings_VideoCache/Header", "Settings_VideoCache/Description", "Settings_Playback/Text"),
        // 消息四枚：发送键 / 自动已读 / 历史搜索条数 / 通知内容
        new("message-send-key", 3, "Settings_MessageSendKey/Header", "Settings_MessageSendKey/Description", "Settings_Messages/Text"),
        new("message-auto-read", 3, "Settings_MessageAutoMarkRead/Header", "Settings_MessageAutoMarkRead/Description", "Settings_Messages/Text"),
        new("message-history-limit", 3, "Settings_MessageHistoryLimit/Header", "Settings_MessageHistoryLimit/Description", "Settings_Messages/Text"),
        new("message-notification-preview", 3, "Settings_MessageNotificationPreview/Header", "Settings_MessageNotificationPreview/Description", "Settings_Messages/Text"),
        new("message-local-history", 3, "Settings_MessageLocalHistory/Header", "Settings_MessageLocalHistory/Description", "Settings_Messages/Text"),
        new("share-autosave-incoming", 3, "Settings_ShareAutoSaveIncoming/Header", "Settings_ShareAutoSaveIncomingSearch/Description", "Settings_Messages/Text"),
        new("share-autosave-outgoing", 3, "Settings_ShareAutoSaveOutgoing/Header", "Settings_ShareAutoSaveOutgoingSearch/Description", "Settings_Messages/Text"),
        new("share-autosave-quality", 3, "Settings_ShareAutoSaveQuality/Header", "Settings_ShareAutoSaveQualitySearch/Description", "Settings_Messages/Text"),
        new("share-autosave-folder", 3, "Settings_ShareAutoSaveFolder/Header", "Settings_ShareAutoSaveFolderSearch/Description", "Settings_Messages/Text"),
        new("message-cleanup", 3, "Settings_MessageCleanup/Header", "Settings_MessageCleanup/Description", "Settings_Messages/Text"),
        // 数据页两条：总览（总量与占磁盘）与分类占比，落点是各自那张卡
        new("data-usage", 4, "Settings_DataTotalLabel/Text", "Settings_DataNote/Text", "Settings_Data/Text"),
        new("data-breakdown", 4, "Settings_DataCategoriesHeader/Text", "Settings_DataCategoriesHint/Text", "Settings_Data/Text"),
        // 快捷键四组各占一条：搜索的落点是那一组的行容器，整组都在视野里
        new("shortcut-interaction", 5, "Settings_ShortcutInteractionGroup/Text", "Settings_ShortcutInteractionHint/Text", "Settings_Shortcuts/Text"),
        new("shortcut-function", 5, "Settings_ShortcutFunctionGroup/Text", "Settings_ShortcutFunctionHint/Text", "Settings_Shortcuts/Text"),
        new("shortcut-playback", 5, "Settings_ShortcutPlaybackGroup/Text", "Settings_ShortcutPlaybackHint/Text", "Settings_Shortcuts/Text"),
#if !HAS_UNO
        // 全局组只在 Windows 档摆（Skia 档没有系统热键），搜索项也只在那一档进表
        new("shortcut-global", 5, "Settings_ShortcutGlobalGroup/Text", "Settings_ShortcutGlobalHint/Text", "Settings_Shortcuts/Text"),
        new("shortcut-conflict-detection", 5, "Settings_HotkeyConflictDetection/Header", "Settings_HotkeyConflictDetection/Description", "Settings_Shortcuts/Text"),
#endif
        // 控制器三组各占一条：落点是那一组的行容器（Skia 档没有 XInput，整组不进表）
#if !HAS_UNO
        new("gamepad-navigate", 6, "Settings_GamepadNavigateGroup/Text", "Settings_GamepadNavigateHint/Text", "Settings_Gamepad/Text"),
        new("gamepad-interact", 6, "Settings_GamepadInteractGroup/Text", "Settings_GamepadInteractHint/Text", "Settings_Gamepad/Text"),
        new("gamepad-player", 6, "Settings_GamepadPlayerGroup/Text", "Settings_GamepadPlayerHint/Text", "Settings_Gamepad/Text"),
#endif
        new("mcp-enable", 7, "Settings_McpEnable/Header", "Settings_McpEnable/Description", "Settings_Mcp/Text"),
        new("mcp-access-config", 7, "Settings_McpAccessHeader/Text", "Settings_McpPerClientConfig/Text", "Settings_Mcp/Text"),
        new("mcp-access-list", 7, "Settings_McpAccessListHeader/Text", "Settings_McpAccessListDescription/Text", "Settings_Mcp/Text"),
        // 网络页索引 8、关于那四条 9（数据页 4 插进来后整体后移了一位）
        new("disable-ipv6", 8, "Settings_DisableIPv6/Header", "Settings_DisableIPv6/Description", "Settings_Network/Text"),
        new("proxy-enabled", 8, "Settings_ProxyEnabled/Header", "Settings_ProxyEnabled/Description", "Settings_Network/Text"),
        new("proxy-address", 8, "Settings_ProxyAddress/Header", "Settings_ProxyAddress/Description", "Settings_Network/Text"),
        new("proxy-scopes", 8, "Settings_ProxyScopes/Header", "Settings_ProxyScopes/Description", "Settings_Network/Text"),
        // 关于页那五块：不是设置项，但「版本」「日志」「数据目录」「致谢/开源组件」「贡献者」都是会被搜的词
        new("about-version", 9, "Settings_AboutApp/Text", "Settings_AboutVersionHint/Text", "Settings_About/Text"),
        new("about-environment", 9, "Settings_AboutEnvironment/Text", "Settings_AboutEnvironmentHint/Text", "Settings_About/Text"),
        new("about-data", 9, "Settings_AboutDataSection/Text", "Settings_AboutDataFolder/Header", "Settings_About/Text"),
        new("about-components", 9, "Settings_AboutCredits/Text", "Settings_AboutCreditsHint/Text", "Settings_About/Text"),
        new("about-contributors", 9, "Settings_AboutContributors/Text", "Settings_About/Text", "Settings_About/Text"),
    ];

    /// <summary>可搜条目的总数，给段标题那句「设置项（共 N 条）」用。</summary>
    public static int Count => Entries.Count;

    public static SettingsSearchEntry? Find(string key)
    {
        foreach (SettingsSearchEntry entry in Entries)
        {
            if (string.Equals(entry.Key, key, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>
    /// 按词筛一遍登记表：标题、描述、所属页签名任一命中就算命中（所以「播放」「缓存」都能领到那一条磁盘缓存）。
    /// 空词不过滤，整表端出来当空输入那一面的候选。
    /// </summary>
    public static List<ScopedSearchHit> Search(string query)
    {
        string word = (query ?? string.Empty).Trim();
        var hits = new List<ScopedSearchHit>();

        foreach (SettingsSearchEntry entry in Entries)
        {
            string title = Strings.Get(entry.TitleKey);
            string description = Strings.Get(entry.DescriptionKey);
            if (word.Length > 0
                && !title.Contains(word, StringComparison.OrdinalIgnoreCase)
                && !description.Contains(word, StringComparison.OrdinalIgnoreCase)
                && !Strings.Get(entry.TabKey).Contains(word, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            hits.Add(new ScopedSearchHit(title, description, entry.Key));
        }

        return hits;
    }
}
