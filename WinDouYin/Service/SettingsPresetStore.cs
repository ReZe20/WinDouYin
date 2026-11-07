using System.Text.Json;
using System.Text.Json.Serialization;
using WinDouYin.Models;

namespace WinDouYin.Service;

/// <summary>
/// 配置预设的落盘口。与 settings.json 分开：那份存"现在生效的值"，这份只存
/// 用户自建的那几份快照与当前选中项；内置两份不落盘，值由 <see cref="SettingsPresets"/> 现算。
/// </summary>
public sealed class SettingsPresetStore
{
    private static readonly string FolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    private static readonly string FilePath = Path.Combine(FolderPath, "settings-presets.json");

    public async Task<SettingsPresetFile> LoadAsync()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                string text = await File.ReadAllTextAsync(FilePath);
                return JsonSerializer.Deserialize(text, PresetJsonContext.Default.SettingsPresetFile)
                    ?? new SettingsPresetFile();
            }
        }
        catch
        {
            // 读不出来就当还没建过自建配置，不阻断设置页
        }

        return new SettingsPresetFile();
    }

    public async Task SaveAsync(SettingsPresetFile file)
    {
        try
        {
            Directory.CreateDirectory(FolderPath);
            await File.WriteAllTextAsync(FilePath,
                JsonSerializer.Serialize(file, PresetJsonContext.Default.SettingsPresetFile));
        }
        catch
        {
            // 写盘失败不打断交互：配置在本次会话内照旧可用
        }
    }
}

[JsonSerializable(typeof(SettingsPresetFile))]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class PresetJsonContext : JsonSerializerContext
{
}
