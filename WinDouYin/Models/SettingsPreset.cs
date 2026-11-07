using System.Text.Json.Serialization;

namespace WinDouYin.Models;

/// <summary>
/// 一份设置配置（预设）。内置那两份（默认 / 游戏）的值由 <see cref="SettingsPresets"/> 现算，
/// <see cref="Settings"/> 为 null；用户自己的配置把当时的整套设置快照存在这里。
/// </summary>
public sealed class SettingsPreset
{
    /// <summary>稳定标识：内置固定 <c>default</c> / <c>game</c>，自定义是 <c>custom-</c> 加 GUID。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>自定义配置的名字（用户起的）；内置配置不存这份名字，显示时按 resw 现取。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>内置配置只读：改它只会派生出一份新的自定义配置，不会改动它自己。</summary>
    public bool IsBuiltIn { get; set; }

    /// <summary>自定义配置的设置快照；内置配置为 null。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AppSettings? Settings { get; set; }

    /// <summary>界面显示名：内置的跟着显示语言走，自定义的就是 <see cref="Name"/>。</summary>
    public string DisplayName => IsBuiltIn
        ? Strings.Get(Id == SettingsPresets.GameId ? "Settings_PresetGame" : "Settings_PresetDefault")
        : Name;
}

/// <summary>settings-presets.json 的根：当前选中哪一份 + 用户自建的那几份。</summary>
public sealed class SettingsPresetFile
{
    public string ActivePresetId { get; set; } = SettingsPresets.DefaultId;

    public List<SettingsPreset> Presets { get; set; } = [];
}

/// <summary>
/// 内置配置的唯一事实源。默认＝<see cref="AppSettings"/> 的出厂值；
/// 游戏＝把后台取数、缓存、自动播放与弹幕这些"一边打游戏一边挂着"的干扰项收掉，画面相关不动。
/// </summary>
public static class SettingsPresets
{
    public const string DefaultId = "default";
    public const string GameId = "game";

    public static SettingsPreset CreateDefaultPreset() =>
        new() { Id = DefaultId, IsBuiltIn = true };

    public static SettingsPreset CreateGamePreset() =>
        new() { Id = GameId, IsBuiltIn = true };

    public static AppSettings CreateDefaultSettings() => new();

    /// <summary>
    /// 游戏配置：少占资源、少打断。切页不播转场、分类账只留手上这一本、不预取、
    /// 不自动连播、图文不自动翻页、弹幕收起、不往盘上写视频分块。
    /// 主题、音量、清晰度、背景板这些"看的人自己的口味"不归它管。
    /// </summary>
    public static AppSettings CreateGameSettings() => new()
    {
        PageTransitions = false,
        PageCache = false,
        PrefetchPages = [],
        AutoPlay = false,
        ImageAutoPlay = false,
        DanmakuOn = false,
        VideoDiskCache = false,
    };

    /// <summary>内置配置对应的整套设置；认不出的 id 回 null（调用方据此拒绝切换）。</summary>
    public static AppSettings? CreateSettings(string id) => id switch
    {
        DefaultId => CreateDefaultSettings(),
        GameId => CreateGameSettings(),
        _ => null,
    };
}
