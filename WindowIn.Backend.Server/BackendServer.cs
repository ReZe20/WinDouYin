using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WindowIn.Contracts;

namespace WindowIn.Backend.Server;

/// <summary>
/// 后端路由器服务：按会话持有多个插件运行时，通过本机 loopback JSON-RPC 暴露程序接口。
/// 既能由无 GUI 的 WindowIn.Backend.exe 独立运行，也能内嵌在 GUI 进程里（GUI 注册 session=gui，
/// MCP 连同一个端点、按自己的 session 用另一个插件）。
/// </summary>
public sealed class BackendServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        IncludeFields = true,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly string BaseDataRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindowIn");

    private readonly string _endpointPath = Path.Combine(BaseDataRoot, "backend.json");
    private static readonly string LogPath = Path.Combine(BaseDataRoot, "backend.log");
    private readonly SemaphoreSlim _sessionsGate = new(1, 1);
    private readonly Dictionary<string, SessionRuntime> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _cts = new();
    private readonly LoginHelperClient _loginHelper = new();

    private Mutex? _mutex;
    private TcpListener? _listener;
    private string _token = "";

    public bool IsRunning => _listener is not null;

    private sealed class SessionRuntime
    {
        public required string Session { get; init; }

        public required string DataRoot { get; set; }

        public required IDouyinFeed Feed { get; set; }

        public required BackendPluginStatus Status { get; set; }

        public PluginHost.PluginRuntime? OwnedRuntime { get; set; }

        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    /// <summary>启动服务并写端点文件；已有后端在跑（互斥锁被占）返回 false。</summary>
    public async Task<bool> StartAsync()
    {
        _mutex = new Mutex(true, "Local\\WindowIn.Backend", out bool created);
        if (!created)
        {
            _mutex.Dispose();
            _mutex = null;
            return false;
        }

        Directory.CreateDirectory(BaseDataRoot);
        try
        {
            // 随程序自带的 plugins\ 先导入用户插件目录（与 GUI 启动同一口径），
            // 否则无 GUI 后端可能一直加载旧版插件（比如缺账号/登录新实现）。
            PluginHost.ImportBundledPlugins();
        }
        catch (Exception ex)
        {
            Log("default", "import bundled plugins failed: " + ex.Message);
        }

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _token = Guid.NewGuid().ToString("N");
        WriteEndpoint(port, _token);
        Log("default", $"listening 127.0.0.1:{port}");
        _ = Task.Run(AcceptLoopAsync);
        await Task.CompletedTask.ConfigureAwait(false);
        return true;
    }

    /// <summary>阻塞运行直到取消（无 GUI 后端 exe 用）。</summary>
    public async Task RunAsync()
    {
        if (!await StartAsync().ConfigureAwait(false))
        {
            Log("default", "already running; exit");
            return;
        }

        try
        {
            await Task.Delay(Timeout.Infinite, _cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }
    }

    /// <summary>把一个已经由宿主（GUI）持有的取数门面注册成会话；同一 session 重复注册会替换。</summary>
    public void RegisterSession(string session, IDouyinFeed feed, BackendPluginStatus status, string dataRoot)
    {
        _sessions[session] = new SessionRuntime
        {
            Session = session,
            Feed = feed,
            Status = status,
            DataRoot = dataRoot,
            OwnedRuntime = null,
        };
        Log(session, $"registered host session plugin={status.PluginId} data={dataRoot}");
    }

    private async Task AcceptLoopAsync()
    {
        TcpListener listener = _listener!;
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log("default", "accept: " + ex.Message);
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 64 * 1024, leaveOpen: true);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false), 64 * 1024, leaveOpen: true)
                {
                    NewLine = "\n",
                    AutoFlush = true,
                };

                string? auth = await reader.ReadLineAsync().ConfigureAwait(false);
                string[] parts = (auth ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || parts[0] != "auth"
                    || !string.Equals(parts[1], _token, StringComparison.Ordinal))
                {
                    await writer.WriteLineAsync("denied").ConfigureAwait(false);
                    return;
                }

                string session = parts.Length > 2 ? parts[2] : "default";
                string pluginId = parts.Length > 3 ? parts[3] : "";
                SessionRuntime? state = await GetOrCreateSessionAsync(session, pluginId).ConfigureAwait(false);
                if (state is null)
                {
                    await writer.WriteLineAsync("error").ConfigureAwait(false);
                    return;
                }

                await writer.WriteLineAsync("ok").ConfigureAwait(false);
                while (true)
                {
                    string? line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line is null)
                    {
                        return;
                    }

                    string response = await HandleRequestAsync(state, line).ConfigureAwait(false);
                    await writer.WriteLineAsync(response).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log("client", ex.Message);
            }
        }
    }

    private async Task<SessionRuntime?> GetOrCreateSessionAsync(string session, string pluginId)
    {
        await _sessionsGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_sessions.TryGetValue(session, out SessionRuntime? existing))
            {
                return existing;
            }

            string resolvedId = !string.IsNullOrWhiteSpace(pluginId)
                ? pluginId
                : (PluginHost.ListBackendPlugins().FirstOrDefault()?.Id ?? "");
            string dataRoot = !string.IsNullOrWhiteSpace(resolvedId)
                ? PluginHost.PluginDataRoot(resolvedId)
                : BaseDataRoot;
            if (!string.IsNullOrWhiteSpace(resolvedId))
            {
                PluginHost.MigrateLegacyData(BaseDataRoot, dataRoot);
            }

            PluginHost.PluginRuntime runtime = PluginHost.CreateRuntime(
                string.IsNullOrWhiteSpace(resolvedId) ? null : resolvedId, dataRoot, out string note);
            AttachLoginFlow(session, runtime.Feed, dataRoot);
            Log(session, $"plugin={resolvedId} data={dataRoot} load={(runtime.Status.FromPlugin ? runtime.Status.Note : note)}");
            try
            {
                await runtime.Feed.RestoreSessionAsync().ConfigureAwait(false);
                Log(session, $"session loggedIn={runtime.Feed.IsLoggedIn} uid={runtime.Feed.MyUid}");
            }
            catch (Exception ex)
            {
                Log(session, "restore: " + ex.Message);
            }

            var state = new SessionRuntime
            {
                Session = session,
                DataRoot = dataRoot,
                Feed = runtime.Feed,
                Status = runtime.Status,
                OwnedRuntime = runtime,
            };
            _sessions[session] = state;
            return state;
        }
        catch (Exception ex)
        {
            Log(session, "create session: " + ex);
            return null;
        }
        finally
        {
            _sessionsGate.Release();
        }
    }

    private async Task<string> HandleRequestAsync(SessionRuntime state, string line)
    {
        int id = 0;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("id", out JsonElement idEl) && idEl.TryGetInt32(out int parsed))
            {
                id = parsed;
            }

            string op = root.TryGetProperty("op", out JsonElement opEl) ? opEl.GetString() ?? "" : "";
            await state.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                IDouyinFeed feed = state.Feed;
                object? result = op switch
                {
                    "ping" => "pong",
                    "get" => GetProperty(feed, root),
                    "call" => await CallMethodAsync(feed, root).ConfigureAwait(false),
                    "state" => SnapshotState(feed),
                    "status" => SnapshotStatus(state.Status),
                    "switchPlugin" => await SwitchPluginAsync(state, root).ConfigureAwait(false),
                    "login" => await LoginOpAsync(state, root).ConfigureAwait(false),
                    _ => throw new InvalidOperationException("未知的后端接口操作：" + op),
                };
                string json = JsonSerializer.Serialize(result, result?.GetType() ?? typeof(object), JsonOptions);
                return "{\"id\":" + id + ",\"ok\":true,\"result\":" + json + "}";
            }
            finally
            {
                state.Gate.Release();
            }
        }
        catch (Exception ex)
        {
            Exception inner = ex is TargetInvocationException { InnerException: not null } tie ? tie.InnerException! : ex;
            Log(state.Session, $"request failed: {inner.GetType().Name}: {inner.Message}");
            return "{\"id\":" + id + ",\"ok\":false,\"error\":"
                + JsonSerializer.Serialize(inner.Message, JsonOptions) + "}";
        }
    }

    private static object? GetProperty(IDouyinFeed feed, JsonElement root)
    {
        string name = root.GetProperty("name").GetString() ?? "";
        PropertyInfo property = typeof(IDouyinFeed).GetProperty(name)
            ?? throw new InvalidOperationException("程序接口没有属性：" + name);
        return property.GetValue(feed);
    }

    private static async Task<object?> CallMethodAsync(IDouyinFeed feed, JsonElement root)
    {
        string name = root.GetProperty("method").GetString() ?? "";
        JsonElement args = root.TryGetProperty("args", out JsonElement argsEl) ? argsEl : default;
        List<JsonElement> argList = args.ValueKind == JsonValueKind.Array
            ? [.. args.EnumerateArray()]
            : [];

        foreach (MethodInfo method in typeof(IDouyinFeed).GetMethods())
        {
            if (!string.Equals(method.Name, name, StringComparison.Ordinal))
            {
                continue;
            }

            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length != argList.Count)
            {
                continue;
            }

            object?[] values = new object?[parameters.Length];
            bool matched = true;
            for (int i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].ParameterType == typeof(CancellationToken))
                {
                    values[i] = CancellationToken.None;
                    continue;
                }

                try
                {
                    values[i] = argList[i].ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                        ? null
                        : argList[i].Deserialize(parameters[i].ParameterType, JsonOptions);
                }
                catch
                {
                    matched = false;
                    break;
                }
            }

            if (!matched)
            {
                continue;
            }

            object? result = method.Invoke(feed, values);
            return await UnwrapAsyncResultAsync(result, method.ReturnType).ConfigureAwait(false);
        }

        throw new InvalidOperationException("程序接口没有匹配的方法：" + name);
    }

    private static async Task<object?> UnwrapAsyncResultAsync(object? result, Type returnType)
    {
        if (result is Task task)
        {
            await task.ConfigureAwait(false);
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                return returnType.GetProperty("Result")!.GetValue(task);
            }

            return null;
        }

        if (returnType.IsGenericType
            && returnType.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>))
        {
            Type elementType = returnType.GetGenericArguments()[0];
            MethodInfo drain = typeof(BackendServer)
                .GetMethod(nameof(DrainAsyncEnumerableAsync), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(elementType);
            return await ((Task<object?>)drain.Invoke(null, [result])!).ConfigureAwait(false);
        }

        return result;
    }

    private static async Task<object?> DrainAsyncEnumerableAsync<T>(IAsyncEnumerable<T> source)
    {
        var list = new List<T>();
        await foreach (T item in source.ConfigureAwait(false))
        {
            list.Add(item);
        }

        return list;
    }

    private void AttachLoginFlow(string session, IDouyinFeed feed, string dataRoot)
    {
        if (feed is not ILoginFlow flow)
        {
            return;
        }

        if (feed is ILoginFlowHostAware aware)
        {
            aware.AttachHost(new BackendLoginHostServices(_loginHelper, dataRoot));
        }

        flow.SessionReady += cookies =>
        {
            _ = AdoptLoginSessionAsync(session, feed, cookies);
        };
        flow.WebFallbackRequested += () =>
        {
            Log(session, "login: 插件请求网页登录兜底（无界面助手暂不支持）");
        };
    }

    private async Task AdoptLoginSessionAsync(string session, IDouyinFeed feed, IReadOnlyList<SessionCookie> cookies)
    {
        try
        {
            AccountResult result = await feed.AdoptSessionAsync(cookies).ConfigureAwait(false);
            await feed.PersistCurrentAccountAsync().ConfigureAwait(false);
            Log(session, $"login adopted kind={result.Kind} uid={feed.MyUid}");

            // 补写昵称/头像（与 GUI LoginViewModel.LoadSelfAsync 同口径），账号列表不再显示「未命名」
            try
            {
                OwnProfile profile = await feed.SignIn.ProfileAsync(CancellationToken.None).ConfigureAwait(false);
                if (profile.Nickname.Length == 0)
                {
                    profile = await feed.SignIn.SelfAsync(CancellationToken.None).ConfigureAwait(false);
                }

                if (profile.Nickname.Length > 0 || profile.AvatarUrl.Length > 0)
                {
                    await feed.UpdateCurrentProfileAsync(feed.MySecUid, profile.Nickname, profile.AvatarUrl).ConfigureAwait(false);
                    await feed.PersistCurrentAccountAsync().ConfigureAwait(false);
                    Log(session, $"login profile nickname={profile.Nickname} avatar={(profile.AvatarUrl.Length > 0 ? "有" : "无")}");
                }
            }
            catch (Exception ex)
            {
                Log(session, "login profile: " + ex.Message);
            }
        }
        catch (Exception ex)
        {
            Log(session, "login adopt: " + ex.Message);
        }
    }

    private static async Task<object?> LoginOpAsync(SessionRuntime state, JsonElement root)
    {
        if (state.Feed is not ILoginFlow flow)
        {
            throw new InvalidOperationException("当前插件没有提供登录能力（ILoginFlow）");
        }

        string action = root.TryGetProperty("action", out JsonElement a) ? a.GetString() ?? "" : "";
        string? Text(string name) => root.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

        switch (action)
        {
            case "view":
                return flow.CurrentView;
            case "start":
                await flow.StartAsync().ConfigureAwait(false);
                return flow.CurrentView;
            case "refresh":
                await flow.RefreshAsync().ConfigureAwait(false);
                return flow.CurrentView;
            case "selectMethod":
                await flow.SelectMethodAsync(Text("method") ?? "").ConfigureAwait(false);
                return flow.CurrentView;
            case "setCode":
                flow.SetCode(Text("code") ?? "");
                return flow.CurrentView;
            case "submitCode":
                await flow.SubmitCodeAsync(Text("code") ?? "").ConfigureAwait(false);
                return flow.CurrentView;
            case "resendCode":
                await flow.ResendCodeAsync().ConfigureAwait(false);
                return flow.CurrentView;
            case "confirmUpSms":
                await flow.ConfirmUpSmsAsync().ConfigureAwait(false);
                return flow.CurrentView;
            case "refreshFace":
                await flow.RefreshFaceAsync().ConfigureAwait(false);
                return flow.CurrentView;
            case "cancelFace":
                await flow.CancelFaceAsync().ConfigureAwait(false);
                return flow.CurrentView;
            case "cancelUpSms":
                await flow.CancelUpSmsAsync().ConfigureAwait(false);
                return flow.CurrentView;
            case "useWebFallback":
                await flow.UseWebFallbackAsync().ConfigureAwait(false);
                return flow.CurrentView;
            case "cancel":
                await flow.CancelAsync().ConfigureAwait(false);
                return flow.CurrentView;
            case "accounts":
                return await flow.GetAccountsAsync().ConfigureAwait(false);
            case "removeAccount":
                await flow.RemoveAccountAsync(Text("accountId") ?? "").ConfigureAwait(false);
                return flow.CurrentView;
            default:
                throw new InvalidOperationException("未知的登录操作：" + action);
        }
    }

    private static object SnapshotState(IDouyinFeed feed) => new
    {
        session = feed.Session,
        isLoggedIn = feed.IsLoggedIn,
        loginVerified = feed.LoginVerified,
        myUid = feed.MyUid,
        mySecUid = feed.MySecUid,
        myAvatarUrl = feed.MyAvatarUrl,
        myNickname = feed.MyNickname,
        currentAccountUid = feed.CurrentAccountUid,
        imPushConnected = feed.ImPushConnected,
    };

    private static object SnapshotStatus(BackendPluginStatus status) => new
    {
        fromPlugin = status.FromPlugin,
        pluginId = status.PluginId,
        pluginName = status.PluginName,
        pluginVersion = status.PluginVersion,
        note = status.Note,
    };

    private async Task<object?> SwitchPluginAsync(SessionRuntime state, JsonElement root)
    {
        string pluginId = root.TryGetProperty("pluginId", out JsonElement idEl) ? idEl.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            throw new InvalidOperationException("switchPlugin 需要插件 id");
        }

        if (state.OwnedRuntime is null)
        {
            throw new InvalidOperationException("宿主会话的插件由 GUI 管理，不能经后端切换");
        }

        string dataRoot = PluginHost.PluginDataRoot(pluginId);
        PluginHost.MigrateLegacyData(BaseDataRoot, dataRoot);
        PluginHost.PluginRuntime next = PluginHost.CreateRuntime(pluginId, dataRoot, out string note);
        if (!next.Status.FromPlugin)
        {
            throw new InvalidOperationException("切换插件失败：" + note);
        }

        state.DataRoot = dataRoot;
        AttachLoginFlow(state.Session, next.Feed, dataRoot);
        await next.Feed.RestoreSessionAsync().ConfigureAwait(false);
        PluginHost.PluginRuntime old = state.OwnedRuntime;
        state.Feed = next.Feed;
        state.Status = next.Status;
        state.OwnedRuntime = next;
        try
        {
            await old.ShutdownAsync().ConfigureAwait(false);
        }
        catch
        {
            // 旧运行时收尾失败不影响新运行时
        }

        Log(state.Session, $"switched plugin -> {pluginId} data={dataRoot}");
        return SnapshotStatus(next.Status);
    }

    private void WriteEndpoint(int port, string token)
    {
        Directory.CreateDirectory(BaseDataRoot);
        string temp = _endpointPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new { port, token }));
        File.Move(temp, _endpointPath, overwrite: true);
    }

    private static void Log(string session, string message)
    {
        try
        {
            Directory.CreateDirectory(BaseDataRoot);
            File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss} [{session}] {message}\n");
        }
        catch
        {
            // 忽略
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            _listener?.Stop();
        }
        catch
        {
            // 忽略
        }

        try
        {
            if (File.Exists(_endpointPath))
            {
                File.Delete(_endpointPath);
            }
        }
        catch
        {
            // 忽略
        }

        foreach (SessionRuntime runtime in _sessions.Values)
        {
            if (runtime.OwnedRuntime is not null)
            {
                await runtime.OwnedRuntime.ShutdownAsync().ConfigureAwait(false);
            }
        }

        _sessions.Clear();
        _mutex?.ReleaseMutex();
        _mutex?.Dispose();
        _mutex = null;
    }
}
