using System.Text.Json;
using System.Text.Json.Serialization;
using WinDouYin.Models;

namespace WinDouYin.Service;

/// <summary>设置读写的唯一入口。</summary>
public interface IConfigService
{
    Task<AppSettings> LoadAsync();
    Task SaveAsync(AppSettings settings);
}

/// <summary>
/// 非打包应用没有系统管理的应用数据存储（官方指明用文件 I/O 代替），
/// 路径与 WebView2/bridge 的既有惯例保持一致。
/// </summary>
public sealed class ConfigService : IConfigService
{
    private static readonly string FolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");

    private static readonly string FilePath = Path.Combine(FolderPath, "settings.json");

    /// <summary>
    /// 启动前那一读：只为把主题赶在窗口建起来之前定下来——应用级主题运行期写会抛
    /// （官方 Remarks 明写 "The theme can only be set when the app is started"）。
    /// 就取一个键，同步读 + <see cref="JsonDocument"/> 现查，不整套反序列化，也不在这儿建模型。
    /// 读不出来（首启、文件损坏）回 null＝不覆写，跟随系统。
    /// </summary>
    public static string? ReadStartupTheme()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return null;
            }

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            return doc.RootElement.TryGetProperty("Theme", out JsonElement theme) &&
                   theme.ValueKind == JsonValueKind.String
                ? theme.GetString()
                : null;
        }
        catch
        {
            // 读不到就按跟随系统起，绝不因为主题把启动带走
            return null;
        }
    }

    public async Task<AppSettings> LoadAsync()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var text = await File.ReadAllTextAsync(FilePath);
                return JsonSerializer.Deserialize(text, SettingsJsonContext.Default.AppSettings) ?? new AppSettings();
            }
        }
        catch
        {
            // 读不出就用默认值，不阻断启动
        }
        return new AppSettings();
    }

    public async Task SaveAsync(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(FolderPath);
            await File.WriteAllTextAsync(FilePath,
                JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings));
        }
        catch
        {
            // 写盘失败不打断交互：改动在本次会话内照旧生效
        }
    }
}

[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext
{
}
