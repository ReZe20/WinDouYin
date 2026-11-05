using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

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

            // 走源生成（见文件末尾的 McpAdminJsonContext）：工程默认 PublishAot=true，
            // 反射式 JsonSerializer.Serialize 会报 IL2026/IL3050，AOT 包里有的是行为差异而不是编译错。
            // 落盘形状与改造前逐字一致：顶层数组、四个键 PascalCase、两空格缩进。
            McpAdminGroupDto[] payload =
            [
                .. groups.Select(static g => new McpAdminGroupDto(
                    g.Name,
                    [.. g.Accounts],
                    [.. g.Capabilities],
                    [.. g.Scopes])),
            ];
            string json = JsonSerializer.Serialize(payload, McpAdminJsonContext.Default.McpAdminGroupDtoArray);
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

/// <summary>
/// <c>--groups-file</c> 的落盘形状。刻意单独定义，不复用 <see cref="McpAccessGroup"/>：
/// 这份是**给别人读的线上契约**（WinDouYin.Mcp.exe 解析它），加字段时要显式想清楚，
/// 不能因为那个 record 多了一列就悄悄改掉了文件格式。
/// 键名与改造前的匿名对象逐字一致（PascalCase、四列、数组用 string[]）。
/// </summary>
internal sealed record McpAdminGroupDto(
    string Name,
    string[] Accounts,
    string[] Capabilities,
    string[] Scopes);

/// <summary>
/// 写 JSON 的源生成上下文。本工程默认 <c>PublishAot=true</c>，反射式
/// <c>JsonSerializer.Serialize(object, JsonSerializerOptions)</c> 在 AOT 下拿不到运行时元数据
/// （编译期就是 IL2026/IL3050 两条警告，真机上则是静默的空对象或直接异常）。
/// 全仓只有这一处写 JSON，收在这里一枚上下文里即可；读的那侧用的是 <see cref="JsonDocument"/>，本来就是安全的。
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(McpAdminGroupDto[]))]
internal sealed partial class McpAdminJsonContext : JsonSerializerContext
{
}
