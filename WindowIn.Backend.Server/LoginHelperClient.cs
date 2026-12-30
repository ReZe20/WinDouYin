using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WindowIn.Contracts;

namespace WindowIn.Backend.Server;

/// <summary>
/// 无界面登录助手客户端：后端要铸罐/guard 证书头/网页登录时，经本机 loopback 调
/// `WindowIn.exe --login-helper`（隐藏窗口 + MintJar）；没在跑就按需拉起它。
/// </summary>
internal sealed class LoginHelperClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        IncludeFields = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly string _endpointPath;
    private readonly string _logPath;

    public LoginHelperClient()
    {
        string root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindowIn");
        Directory.CreateDirectory(root);
        _endpointPath = Path.Combine(root, "login-helper.json");
        _logPath = Path.Combine(root, "login-helper.log");
    }

    public async Task<JsonElement?> CallAsync(
        string op, Dictionary<string, object?> fields, CancellationToken ct = default)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            HelperEndpoint? endpoint = HelperEndpoint.Read(_endpointPath);
            if (endpoint is not null)
            {
                JsonElement? result = await TryCallAsync(endpoint, op, fields, ct).ConfigureAwait(false);
                if (result is not null)
                {
                    return result;
                }
            }

            if (attempt == 0 && !await EnsureStartedAsync(ct).ConfigureAwait(false))
            {
                throw new InvalidOperationException("无界面登录助手不可用（找不到 WindowIn.exe 或启动失败）");
            }
        }

        throw new InvalidOperationException("无界面登录助手连接失败");
    }

    private static async Task<JsonElement?> TryCallAsync(
        HelperEndpoint endpoint, string op, Dictionary<string, object?> fields, CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            await client.ConnectAsync("127.0.0.1", endpoint.Port, timeout.Token).ConfigureAwait(false);
            NetworkStream stream = client.GetStream();
            using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 64 * 1024, leaveOpen: true);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), 64 * 1024, leaveOpen: true)
            {
                NewLine = "\n",
                AutoFlush = true,
            };

            await writer.WriteLineAsync("auth " + endpoint.Token).ConfigureAwait(false);
            string? authReply = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (!string.Equals(authReply, "ok", StringComparison.Ordinal))
            {
                return null;
            }

            var payload = new Dictionary<string, object?>(fields)
            {
                ["id"] = 1,
                ["op"] = op,
            };
            await writer.WriteLineAsync(JsonSerializer.Serialize(payload, JsonOptions)).ConfigureAwait(false);
            string? line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (line is null)
            {
                return null;
            }

            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("ok", out JsonElement ok) && ok.ValueKind == JsonValueKind.True)
            {
                return root.TryGetProperty("result", out JsonElement res) ? res.Clone() : null;
            }

            string error = root.TryGetProperty("error", out JsonElement err) && err.ValueKind == JsonValueKind.String
                ? err.GetString() ?? "登录助手调用失败"
                : "登录助手调用失败";
            throw new InvalidOperationException(error);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<bool> EnsureStartedAsync(CancellationToken ct)
    {
        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (HelperEndpoint.Read(_endpointPath) is { } existing
                && await TryCallAsync(existing, "ping", new Dictionary<string, object?>(), ct).ConfigureAwait(false) is not null)
            {
                return true;
            }

            string exe = ResolveGuiExe();
            if (!File.Exists(exe))
            {
                Log("找不到 WindowIn.exe：" + exe);
                return false;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("--login-helper");
            Process helper = Process.Start(startInfo)!;
            try
            {
                helper.StandardInput.Close();
                helper.BeginOutputReadLine();
                helper.BeginErrorReadLine();
            }
            catch
            {
                // 忽略
            }
            Log("started helper: " + exe);

            DateTime deadline = DateTime.UtcNow.AddSeconds(25);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(200, ct).ConfigureAwait(false);
                if (HelperEndpoint.Read(_endpointPath) is { } endpoint
                    && await TryCallAsync(endpoint, "ping", new Dictionary<string, object?>(), ct).ConfigureAwait(false) is not null)
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            Log("ensure helper failed: " + ex.Message);
            return false;
        }
        finally
        {
            _startGate.Release();
        }
    }

    private static string ResolveGuiExe()
    {
        string? env = Environment.GetEnvironmentVariable("WINDOWIN_GUI_EXE")
            ?? Environment.GetEnvironmentVariable("WINDOUYIN_GUI_EXE");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
        {
            return env;
        }

        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "WindowIn.exe"),
            Path.Combine(baseDir, "..", "WindowIn.exe"),
            Path.Combine(baseDir, "..", "..", "WindowIn.exe"),
            Path.Combine(baseDir, "..", "..", "..", "WindowIn.exe"),
        ];
        foreach (string candidate in candidates)
        {
            string full = Path.GetFullPath(candidate);
            if (File.Exists(full))
            {
                return full;
            }
        }

        return Path.GetFullPath(candidates[1]);
    }

    private void Log(string message)
    {
        try
        {
            File.AppendAllText(_logPath, $"{DateTime.Now:HH:mm:ss} [client] {message}\n");
        }
        catch
        {
            // 忽略
        }
    }

    private sealed record HelperEndpoint(int Port, string Token)
    {
        public static HelperEndpoint? Read(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return null;
                }

                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("port", out JsonElement port)
                    && port.TryGetInt32(out int p)
                    && doc.RootElement.TryGetProperty("token", out JsonElement token)
                    && token.ValueKind == JsonValueKind.String)
                {
                    return new HelperEndpoint(p, token.GetString() ?? "");
                }
            }
            catch
            {
                // 端点损坏忽略
            }

            return null;
        }
    }
}

/// <summary>后端给插件登录流程的 ILoginHostServices：隐藏铸罐页原子动作 / guard / 网页登录全转发给登录助手。</summary>
internal sealed class BackendLoginHostServices : ILoginHostServices
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        IncludeFields = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly LoginHelperClient _client;
    private readonly string _dataRoot;

    public BackendLoginHostServices(LoginHelperClient client, string dataRoot)
    {
        _client = client;
        _dataRoot = dataRoot;
    }

    private Task EnsureDataRootAsync(CancellationToken ct) =>
        string.IsNullOrWhiteSpace(_dataRoot)
            ? Task.CompletedTask
            : _client.CallAsync("setDataRoot", new Dictionary<string, object?> { ["dataRoot"] = _dataRoot }, ct);

    public void Post(Action action)
    {
        try
        {
            action();
        }
        catch
        {
            // 插件回调异常不炸后端
        }
    }

    public async Task<HiddenPageResult> OpenHiddenPageAsync(CancellationToken ct = default)
    {
        try
        {
            await EnsureDataRootAsync(ct).ConfigureAwait(false);
            JsonElement? result = await _client.CallAsync("page.open", new Dictionary<string, object?>(), ct).ConfigureAwait(false);
            if (result is { } el)
            {
                bool ok = el.TryGetProperty("ok", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.True;
                string note = el.TryGetProperty("note", out JsonElement noteEl) ? noteEl.GetString() ?? "" : "";
                return new HiddenPageResult(ok, note);
            }

            return new HiddenPageResult(false, "登录助手没有返回开页结果");
        }
        catch (Exception ex)
        {
            return new HiddenPageResult(false, "登录助手不可用：" + ex.Message);
        }
    }

    public async Task CloseHiddenPageAsync()
    {
        try
        {
            await _client.CallAsync("page.close", new Dictionary<string, object?>(), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // 关页失败不挡收尾
        }
    }

    public async Task NavigateHiddenAsync(string url, CancellationToken ct = default)
    {
        try
        {
            await _client.CallAsync("page.nav", new Dictionary<string, object?> { ["url"] = url }, ct).ConfigureAwait(false);
        }
        catch
        {
            // 导航失败由后面的等 cookie 超时体现
        }
    }

    public async Task<string> ExecuteHiddenScriptAsync(string script, CancellationToken ct = default)
    {
        try
        {
            JsonElement? result = await _client.CallAsync("page.script", new Dictionary<string, object?>
            {
                ["script"] = script,
            }, ct).ConfigureAwait(false);
            if (result is { } el && el.TryGetProperty("result", out JsonElement res) && res.ValueKind == JsonValueKind.String)
            {
                return res.GetString() ?? "\"\"";
            }
        }
        catch
        {
            // 脚本失败按空结果处理
        }

        return "\"\"";
    }

    public async Task<IReadOnlyList<SessionCookie>> ReadHiddenCookiesAsync(IReadOnlyList<string> urls, CancellationToken ct = default)
    {
        try
        {
            JsonElement? result = await _client.CallAsync("page.cookies", new Dictionary<string, object?>
            {
                ["urls"] = urls,
            }, ct).ConfigureAwait(false);
            if (result is { } el && el.TryGetProperty("cookies", out JsonElement cookiesEl))
            {
                return cookiesEl.Deserialize<IReadOnlyList<SessionCookie>>(JsonOptions) ?? [];
            }
        }
        catch
        {
            // 读不到 cookie 按空罐处理
        }

        return [];
    }

    public async Task ClearHiddenCookiesAsync(CancellationToken ct = default)
    {
        try
        {
            await _client.CallAsync("page.clear", new Dictionary<string, object?>(), ct).ConfigureAwait(false);
        }
        catch
        {
            // 清 cookie 失败由后面的合格判据兜底
        }
    }

    public async Task AddHiddenCookiesAsync(IReadOnlyList<SessionCookie> cookies, CancellationToken ct = default)
    {
        try
        {
            await _client.CallAsync("page.setCookies", new Dictionary<string, object?>
            {
                ["cookies"] = cookies,
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            // 写 cookie 失败由后面的采集步骤自己兜底
        }
    }

    public async Task<HiddenBrowserRequest?> WaitForHiddenRequestAsync(
        string urlContains, string urlAlsoContains, TimeSpan timeout, CancellationToken ct = default)
    {
        try
        {
            int ms = (int)Math.Clamp(timeout.TotalMilliseconds, 0, 120_000);
            JsonElement? result = await _client.CallAsync("page.request", new Dictionary<string, object?>
            {
                ["urlContains"] = urlContains,
                ["urlAlsoContains"] = urlAlsoContains,
                ["timeoutMs"] = ms,
            }, ct).ConfigureAwait(false);
            if (result is { } el
                && el.TryGetProperty("request", out JsonElement reqEl)
                && reqEl.ValueKind == JsonValueKind.Object)
            {
                return reqEl.Deserialize<HiddenBrowserRequest>(JsonOptions);
            }
        }
        catch
        {
            // 助手不可用/超时按"没等到请求"处理，由插件的登录策略决定下一步
        }

        return null;
    }

    public Task<HiddenPageResult> ShowVisiblePageAsync(CancellationToken ct = default) =>
        Task.FromResult(new HiddenPageResult(false, "无界面后端没有可见登录窗口"));

    public Task CloseVisiblePageAsync() => Task.CompletedTask;

    public Task NavigateVisibleAsync(string url, CancellationToken ct = default) => Task.CompletedTask;

    public Task AddVisibleInitScriptAsync(string script, CancellationToken ct = default) => Task.CompletedTask;

    public Task<string> ExecuteVisibleScriptAsync(string script, CancellationToken ct = default) =>
        Task.FromResult("\"\"");

    public Task<IReadOnlyList<SessionCookie>> ReadVisibleCookiesAsync(string url, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SessionCookie>>([]);

    public Task ClearVisibleCookiesAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task SetVisibleOverlayAsync(string hint, bool revealed, CancellationToken ct = default) =>
        Task.CompletedTask;
}
