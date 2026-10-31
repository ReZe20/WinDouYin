using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace WinDouYin.Service;

/// <summary>管理员命令的结局：成功 / 用户取消 / 策略修订冲突 / 需要提权 / 其它失败 / 当前系统不支持。</summary>
internal enum McpAdminOutcome
{
    Success,
    Canceled,
    Conflict,
    ElevationRequired,
    Failed,
    Unsupported,
}

internal sealed record McpAdminResult(McpAdminOutcome Outcome, int ExitCode, string Message)
{
    public bool Ok => Outcome == McpAdminOutcome.Success;
}

/// <summary>
/// 设置页的提权客户端：把 <c>WinDouYin.Mcp.exe --admin …</c> 以 <c>runas</c> 拉起（UAC 一次），
/// 等它退出，再读它用 <c>--result</c> 落下的 JSON。令牌原文不经过这里——它只在发放文件里。
///
/// 策略的写权限只属于管理员；桌面端本身不提权，所以这里除了"拉起"与"读结果"什么都不做。
/// </summary>
internal static class McpAdminClient
{
    private const int ErrorCancelled = 1223;

    private static readonly string TempFolder = Path.Combine(Path.GetTempPath(), "WinDouYin.Mcp");

    /// <summary>目前只有 Windows 实现了 UI 侧的提权路径；其它平台请用管理员终端的 CLI。</summary>
    public static bool Supported => OperatingSystem.IsWindows();

    public static Task<McpAdminResult> InitAsync() =>
        RunAsync(["init", "--import-legacy", "--yes"], conflictIsCancel: false);

    public static Task<McpAdminResult> EnrollAsync(string key, bool rotate)
    {
        List<string> args = ["enroll", "--client", key, "--yes"];
        if (rotate)
        {
            args.Add("--rotate");
        }

        return RunAsync(args, conflictIsCancel: false);
    }

    public static Task<McpAdminResult> RevokeAsync(string key) =>
        RunAsync(["revoke", "--client", key, "--yes"], conflictIsCancel: false);

    public static Task<McpAdminResult> RemoveAsync(string key) =>
        RunAsync(["remove", "--client", key, "--yes"], conflictIsCancel: false);

    public static async Task<McpAdminResult> ApplyAsync(
        string key, int revision, IReadOnlyList<McpAccessGroup> groups)
    {
        if (!Supported)
        {
            return new McpAdminResult(McpAdminOutcome.Unsupported, -1, string.Empty);
        }

        string groupsFile = Path.Combine(TempFolder, "groups-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            Directory.CreateDirectory(TempFolder);
            string json = JsonSerializer.Serialize(
                groups.Select(static g => new
                {
                    g.Name,
                    Accounts = g.Accounts,
                    Capabilities = g.Capabilities,
                    Scopes = g.Scopes,
                }),
                new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(groupsFile, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new McpAdminResult(McpAdminOutcome.Failed, -1, ex.Message);
        }

        try
        {
            return await RunAsync(
                [
                    "apply",
                    "--client", key,
                    "--groups-file", groupsFile,
                    "--expect", revision.ToString(CultureInfo.InvariantCulture),
                    "--yes",
                ],
                conflictIsCancel: true);
        }
        finally
        {
            TryDelete(groupsFile);
        }
    }

    /// <summary>刚发放的客户端配置（含令牌原文）。文件不存在或读不出来回 null。</summary>
    public static string? ReadClientConfig(string key)
    {
        try
        {
            string path = McpAccessPaths.ConfigFile(key);
            return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool HasClientConfig(string key)
    {
        try
        {
            return File.Exists(McpAccessPaths.ConfigFile(key));
        }
        catch
        {
            return false;
        }
    }

    private static async Task<McpAdminResult> RunAsync(
        IReadOnlyList<string> commandArgs, bool conflictIsCancel)
    {
        if (!Supported)
        {
            return new McpAdminResult(McpAdminOutcome.Unsupported, -1, string.Empty);
        }

        if (!McpLocator.Found)
        {
            return new McpAdminResult(McpAdminOutcome.Failed, -1, Strings.Get("Settings_McpMissing"));
        }

        string resultPath = Path.Combine(TempFolder, "admin-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            Directory.CreateDirectory(TempFolder);

            List<string> all = ["--admin"];
            all.AddRange(commandArgs);
            all.Add("--result");
            all.Add(resultPath);

            ProcessStartInfo info = new()
            {
                FileName = McpLocator.ExePath,
                Arguments = string.Join(' ', all.Select(QuoteArgument)),
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            using Process? process = Process.Start(info);
            if (process is null)
            {
                return new McpAdminResult(McpAdminOutcome.Failed, -1, string.Empty);
            }

            await process.WaitForExitAsync();
            int exit = process.ExitCode;
            string output = ReadResult(resultPath);
            return Map(exit, output, conflictIsCancel);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return new McpAdminResult(McpAdminOutcome.Canceled, -1, string.Empty);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException
            or IOException or UnauthorizedAccessException)
        {
            return new McpAdminResult(McpAdminOutcome.Failed, -1, ex.Message);
        }
        finally
        {
            TryDelete(resultPath);
        }
    }

    private static McpAdminResult Map(int exit, string message, bool conflictIsCancel) => exit switch
    {
        0 => new McpAdminResult(McpAdminOutcome.Success, 0, message),
        2 => new McpAdminResult(
            conflictIsCancel ? McpAdminOutcome.Conflict : McpAdminOutcome.Canceled, 2, message),
        3 => new McpAdminResult(McpAdminOutcome.ElevationRequired, 3, message),
        _ => new McpAdminResult(McpAdminOutcome.Failed, exit, message),
    };

    /// <summary>提权进程落下的结果文件：只取 Output 一段（Exit 与进程退出码一致，不再重复读）。</summary>
    private static string ReadResult(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return string.Empty;
            }

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            return document.RootElement.TryGetProperty("Output", out JsonElement output)
                && output.ValueKind == JsonValueKind.String
                    ? (output.GetString() ?? string.Empty).Trim()
                    : string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return string.Empty;
        }
    }

    /// <summary>Windows 命令行引用：带空白或引号才加引号；反斜杠按其后是否跟引号加倍。</summary>
    private static string QuoteArgument(string value)
    {
        if (value.Length > 0 && value.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            return value;
        }

        StringBuilder builder = new("\"");
        int backslashes = 0;
        foreach (char ch in value)
        {
            if (ch == '\\')
            {
                backslashes++;
                continue;
            }

            if (ch == '"')
            {
                builder.Append('\\', backslashes * 2 + 1);
                builder.Append('"');
                backslashes = 0;
                continue;
            }

            builder.Append('\\', backslashes);
            backslashes = 0;
            builder.Append(ch);
        }

        builder.Append('\\', backslashes * 2);
        builder.Append('"');
        return builder.ToString();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 临时文件删不掉不影响结果；系统清理会收走。
        }
    }
}
