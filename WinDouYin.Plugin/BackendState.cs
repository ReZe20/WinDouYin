using System.Text.Json;

namespace WinDouYin;

/// <summary>
/// 程序级共享状态文件：GUI / 无 GUI 后端都通过它对齐「当前生效的插件 id」。
/// 放在 %LOCALAPPDATA%\WinDouYin\backend-state.json（改名 WindowIn 后随数据目录一起改）。
/// </summary>
public static class BackendState
{
    public static string StatePath
    {
        get
        {
            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");
            return Path.Combine(root, "backend-state.json");
        }
    }

    public static string? ReadActivePluginId()
    {
        try
        {
            if (!File.Exists(StatePath))
            {
                return null;
            }

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(StatePath));
            if (doc.RootElement.TryGetProperty("activePluginId", out JsonElement value)
                && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
        }
        catch
        {
            // 状态文件损坏按没有处理
        }

        return null;
    }

    public static void WriteActivePluginId(string? pluginId)
    {
        try
        {
            string dir = Path.GetDirectoryName(StatePath)!;
            Directory.CreateDirectory(dir);
            string temp = StatePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new { activePluginId = pluginId ?? "" }));
            File.Move(temp, StatePath, overwrite: true);
        }
        catch
        {
            // 写状态失败不影响切换本身
        }
    }
}
