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

    /// <summary>
    /// 启动前那一读：只为把主题赶在窗口建起来之前定下来——应用级主题运行期写会抛
    /// （官方 Remarks 明写 "The theme can only be set when the app is started"）。
    /// 就取一个键，同步读 + <see cref="JsonDocument"/> 现查，不整套反序列化，也不在这儿建模型。
    /// 读不出来（首启、文件损坏、旧档缺这一格）回 <see cref="AppSettings.DefaultTheme"/>，
    /// 与设置模型自己的默认值同一口径，第一帧不会是别的档。
    /// </summary>
    public static string? ReadStartupTheme()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return AppSettings.DefaultTheme;
            }

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            string theme = doc.RootElement.TryGetProperty("Theme", out JsonElement themeElement) &&
                           themeElement.ValueKind == JsonValueKind.String
                ? themeElement.GetString() ?? AppSettings.DefaultTheme
                : AppSettings.DefaultTheme;

            // 「自定义」档第一帧该用展开区选的那一档，否则会先按系统闪一下、建窗后才翻回来
            if (theme == AppThemes.CustomTag &&
                doc.RootElement.TryGetProperty("AppDefaultTheme", out JsonElement sub) &&
                sub.ValueKind == JsonValueKind.String)
            {
                return sub.GetString();
            }

            return theme;
        }
        catch
        {
            // 读不到就按默认档起，绝不因为主题把启动带走
            return AppSettings.DefaultTheme;
        }
    }

    /// <summary>
    /// 启动前那一读：IPv6 开关必须在任何 .NET Socket 创建之前落下（Socket 静态构造只读一次）。
    /// 同步读单个键；读不出来/旧档缺这一格一律回 false（保持系统默认双栈）。
    /// </summary>
    public static bool ReadStartupDisableIPv6()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return false;
            }

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            return doc.RootElement.TryGetProperty("DisableIPv6", out JsonElement element)
                && element.ValueKind == JsonValueKind.True;
        }
        catch
        {
            // 读不到就按系统默认双栈起，绝不因为这一格把启动带走
            return false;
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
