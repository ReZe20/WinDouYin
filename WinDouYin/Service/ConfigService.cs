using System.Text.Json;
using System.Text.Json.Serialization;
using WinDouYin.Models;

namespace WinDouYin.Service;

/// <summary>设置读写的唯一入口。</summary>
public interface IConfigService
{
    Task<AppSettings> LoadAsync();
    Task<bool> SaveAsync(AppSettings settings);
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
    private bool _loadFailed;

    // Both switches must be applied before window creation and networking.
    public static (string? Theme, bool DisableIPv6) ReadStartupOptions()
    {
        try
        {
            if (!File.Exists(FilePath)) return (AppSettings.DefaultTheme, false);
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            JsonElement root = doc.RootElement;
            string? theme = root.TryGetProperty("Theme", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : AppSettings.DefaultTheme;
            if (theme == AppThemes.CustomTag && root.TryGetProperty("AppDefaultTheme", out var sub) &&
                sub.ValueKind == JsonValueKind.String)
                theme = sub.GetString();

            return (theme, root.TryGetProperty("DisableIPv6", out var ipv6) && ipv6.ValueKind == JsonValueKind.True);
        }
        catch
        {
            return (AppSettings.DefaultTheme, false);
        }
    }

    public Task<AppSettings> LoadAsync() => Task.Run(() =>
    {
        _loadFailed = false;
        try
        {
            using var stream = File.OpenRead(FilePath);
            var settings = JsonSerializer.Deserialize(stream, SettingsJsonContext.Default.AppSettings)
                ?? throw new JsonException();
            settings.OnboardingVersion ??= AppSettings.CurrentOnboardingVersion;
            return settings;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new AppSettings { OnboardingVersion = 0 };
        }
        catch (Exception error)
        {
            _loadFailed = true;
            App.Log("配置读取失败，本次运行保留原文件：" + error.GetType().Name);
            return new AppSettings { OnboardingVersion = AppSettings.CurrentOnboardingVersion };
        }
    });

    public Task<bool> SaveAsync(AppSettings settings) => Task.Run(() =>
    {
        if (_loadFailed) return false;

        string temporaryPath = Path.Combine(FolderPath, Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(FolderPath);
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, settings, SettingsJsonContext.Default.AppSettings);
            }
            File.Move(temporaryPath, FilePath, overwrite: true);
            return true;
        }
        catch (Exception error)
        {
            try { File.Delete(temporaryPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            App.Log("配置写入失败：" + error.GetType().Name);
            return false;
        }
    });
}

[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext
{
}
