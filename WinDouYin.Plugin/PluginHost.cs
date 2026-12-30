using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.RegularExpressions;
using WinDouYin.Contracts;
using WinDouYin.Service;

namespace WinDouYin;

/// <summary>一次后端挂载的结果：从哪来吧、哪个插件、哪个目录、失败原因里挑最有用的一句。</summary>
public sealed record BackendPluginStatus(
    bool FromPlugin,
    string PluginId,
    string PluginName,
    string PluginVersion,
    string SourceDir,
    string Note);

/// <summary>扫描到的候选取数后端插件（给设置页列出来选）。</summary>
public sealed record BackendPluginCandidate(
    string Id,
    string Name,
    string Version,
    string Dir,
    string IconPath = "",
    string Description = "",
    string Author = "",
    string Kind = "",
    string SourceLabel = "",
    IReadOnlyList<string>? Capabilities = null)
{
    public string Label => Name;
}

/// <summary>
/// 取数后端插件宿主。发现顺序（同层按目录名排序，先命中先赢）：
///   1. 环境变量 <c>WINDOUYIN_PLUGIN_DIRS</c>（<c>;</c> 分隔的分发/测试目录），
///   2. <c>%LOCALAPPDATA%\WinDouYin\plugins</c>（用户安装的插件），
///   3. <c>&lt;程序目录&gt;\plugins</c>（随包自带的插件）。
///
/// 每个插件是一枚子目录，里面放 <c>plugin.json</c> + 入口程序集（以及其私有依赖）。
/// 宿主按 <c>plugin.json</c> 的 <c>assembly</c>/<c>entryType</c> 加载实现
/// <see cref="IDouyinPlugin"/> 的类型，校验 <see cref="DouyinPluginInfo.ContractVersion"/>
/// 后调 <see cref="IDouyinPlugin.CreateFeed"/>。任何一步失败都继续找下一个候选；全都没有就回退
/// <see cref="StubFeed"/>（由 <see cref="DouyinBoot"/> 负责）。
///
/// 运行期热切换（<see cref="SwitchBackendAsync"/>）：在上一枚门面停掉之后，用新的可卸载
/// <see cref="PluginLoadContext"/> 重新加载目标插件（同 id 会重读磁盘 dll = 热升级），换挂
/// <see cref="Douyin.Attach"/> 并抬 <see cref="Douyin.FeedChanged"/>；旧上下文随后 Unload。
/// </summary>
public static class PluginHost
{
    /// <summary>后端插件的 manifest.kind 取值（目前唯一认的一种插件）。</summary>
    public const string BackendKind = "douyin-backend";

    public const string ManifestFileName = "plugin.json";

    public const string EnvPluginDirs = "WINDOUYIN_PLUGIN_DIRS";

    /// <summary>空实现的伪插件 id（<see cref="SwitchBackendAsync"/> 传它切回 <see cref="StubFeed"/>）。</summary>
    public const string StubId = "stub";

    private static readonly Regex IdPattern = new(@"^[a-z0-9][a-z0-9._-]{1,63}$", RegexOptions.Compiled);

    private static readonly SemaphoreSlim SwitchGate = new(1, 1);

    private static BackendPluginStatus? _status;

    /// <summary>当前活跃插件用的可卸载加载上下文（空实现为 null）。</summary>
    private static PluginLoadContext? _activeContext;

    /// <summary>最近一次挂载/切换的结果（供日志/界面读）。</summary>
    public static BackendPluginStatus? Status => _status;

    private sealed record ScannedPlugin(PluginManifest Manifest, string Dir);

    /// <summary>
    /// 用户插件安装目录：<c>%LOCALAPPDATA%\WinDouYin\plugins</c>（向导/设置里安装插件就复制到这里）。
    /// 彻底改名 WindowIn 后这个路径改成 WindowIn（阶段 4）。
    /// </summary>
    public static string UserPluginRoot
    {
        get
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(local, "WinDouYin", "plugins");
        }
    }

    /// <summary>宿主数据根（%LOCALAPPDATA%\WinDouYin）；老单插件时代所有数据都住这儿。</summary>
    public static string LegacyDataRoot
    {
        get
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(local, "WinDouYin");
        }
    }

    /// <summary>
    /// 每个插件自己的隔离数据目录：<c>%LOCALAPPDATA%\WinDouYin\plugins-data\&lt;pluginId&gt;</c>。
    /// GUI 与无 GUI 后端共用同一份（同一插件的账号/会话/guard 材料只有一份）。
    /// </summary>
    public static string PluginDataRoot(string pluginId) =>
        Path.Combine(LegacyDataRoot, "plugins-data", pluginId);

    /// <summary>
    /// 按插件切隔离目录时，把老的单插件数据（白名单：会话罐/账号/签名材料/IM 库/使用账本）挪过去。
    /// 目标已有会话罐、且那份会话罐不比老根新（无 GUI 后端先落过档），就整份保留目标；
    /// 老根更新（GUI 一直写老根、后端写过旧档）则按老根整份覆盖，免得会话与 IM 库/钥匙分属两处对不上。
    /// </summary>
    public static void MigrateLegacyData(string legacyRoot, string targetRoot)
    {
        try
        {
            if (string.Equals(Path.GetFullPath(legacyRoot), Path.GetFullPath(targetRoot), StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string legacySession = Path.Combine(legacyRoot, "session.cookies.json");
            string targetSession = Path.Combine(targetRoot, "session.cookies.json");
            bool hasTargetSession = File.Exists(targetSession);
            if (hasTargetSession
                && (!File.Exists(legacySession)
                    || File.GetLastWriteTimeUtc(legacySession) <= File.GetLastWriteTimeUtc(targetSession)))
            {
                return;
            }

            Directory.CreateDirectory(targetRoot);
            foreach (string file in Directory.EnumerateFiles(legacyRoot))
            {
                string name = Path.GetFileName(file);
                bool wanted = name is "session.cookies.json" or "accounts.json" or "guard-materials.json"
                    or "ticket-guard.json" or "ticket-guard-server-cert.pem" or "abogus-profile.json"
                    or "im-db.key" or "anon.empty.json" or "emoji_catalog.tsv" or "mint-jar.json"
                    || name.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("im-", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("usage.", StringComparison.OrdinalIgnoreCase);
                if (!wanted)
                {
                    continue;
                }

                string dest = Path.Combine(targetRoot, name);
                if (hasTargetSession || !File.Exists(dest))
                {
                    File.Copy(file, dest, overwrite: true);
                }
            }
        }
        catch
        {
            // 迁移失败不挡加载（下次再迁）
        }
    }

    /// <summary>
    /// GUI 换插件/切数据根前清掉宿主与插件共用的 Core 静态库归属：先把旧根的账落盘、再清号，
    /// 免得切到新根后还带着旧根的账本/账号键。
    /// </summary>
    private static void ResetSharedStoresBeforeRootChange()
    {
        try
        {
            UsageStore.SetAccount("");
            ImConversationStore.SetAccount("");
            ImMessageStore.SetAccount("");
            ImRecallStore.SetAccount("");
            ImRecentStickerStore.SetAccount("");
            ImStickerNameStore.SetAccount("");
        }
        catch
        {
            // 静态库复位失败不挡插件加载
        }
    }

    /// <summary>插件扫描目录（顺序即优先级）。重复路径只留第一次出现的那条。</summary>
    /// <summary>
    /// 程序自带的 &lt;程序目录&gt;\plugins\* 是分发载体，启动时导入到用户插件目录（唯一安装位置）。
    /// 目标不存在、或源 plugin.json / dll 更新（按修改时间）时覆盖；导入失败不挡启动。
    /// </summary>
    public static IReadOnlyList<string> ImportBundledPlugins()
    {
        var imported = new List<string>();
        try
        {
            string bundledRoot = Path.Combine(AppContext.BaseDirectory, "plugins");
            if (!Directory.Exists(bundledRoot))
            {
                return imported;
            }

            string userRoot = UserPluginRoot;
            Directory.CreateDirectory(userRoot);
            foreach (string dir in Directory.GetDirectories(bundledRoot))
            {
                if (!TryReadManifest(dir, out PluginManifest? manifest, out _) || manifest is null)
                {
                    continue;
                }

                if (File.Exists(Path.Combine(userRoot, ".removed", manifest.Id)))
                {
                    continue;   // 用户删过这个随包自带插件，别再导回来
                }

                string target = Path.Combine(userRoot, manifest.Id);
                if (PathsEqual(dir, target) || !NeedsBundledImport(dir, target))
                {
                    continue;
                }

                try
                {
                    if (Directory.Exists(target))
                    {
                        Directory.Delete(target, recursive: true);
                    }

                    CopyDirectory(dir, target);
                    try
                    {
                        File.WriteAllText(Path.Combine(target, BundledMarker), "bundled");
                    }
                    catch
                    {
                        // 标记写不上不影响导入
                    }

                    imported.Add(manifest.Id);
                }
                catch
                {
                    // 单个插件导入失败不挡启动
                }
            }
        }
        catch
        {
            // 目录异常不挡启动
        }

        return imported;
    }

    private static bool NeedsBundledImport(string sourceDir, string targetDir)
    {
        if (!Directory.Exists(targetDir))
        {
            return true;
        }

        try
        {
            DateTime srcTime = File.GetLastWriteTimeUtc(Path.Combine(sourceDir, ManifestFileName));
            DateTime dstTime = File.Exists(Path.Combine(targetDir, ManifestFileName))
                ? File.GetLastWriteTimeUtc(Path.Combine(targetDir, ManifestFileName))
                : DateTime.MinValue;
            srcTime = MaxVersionFileTime(sourceDir, srcTime);
            dstTime = MaxVersionFileTime(targetDir, dstTime);
            return srcTime > dstTime;
        }
        catch
        {
            return false;
        }
    }

    private static DateTime MaxVersionFileTime(string dir, DateTime seed)
    {
        DateTime max = seed;
        foreach (string file in Directory.GetFiles(dir))
        {
            if (file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                DateTime t = File.GetLastWriteTimeUtc(file);
                if (t > max)
                {
                    max = t;
                }
            }
        }

        return max;
    }

    public static IReadOnlyList<string> SearchRoots()
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? p)
        {
            if (string.IsNullOrWhiteSpace(p))
            {
                return;
            }

            string full;
            try
            {
                full = Path.GetFullPath(p);
            }
            catch
            {
                return;
            }

            if (seen.Add(full))
            {
                roots.Add(full);
            }
        }

        var env = Environment.GetEnvironmentVariable(EnvPluginDirs);
        if (!string.IsNullOrWhiteSpace(env))
        {
            foreach (var part in env.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                Add(part);
            }
        }

        Add(UserPluginRoot);

        Add(Path.Combine(AppContext.BaseDirectory, "plugins"));
        return roots;
    }

    /// <summary>
    /// 列出扫到的合法候选取数后端插件（按扫描顺序；不加载程序集）。设置页/切换入口用；
    /// 空实现（<see cref="StubId"/>）不在列表里，调用方自己加。
    /// </summary>
    public static IReadOnlyList<BackendPluginCandidate> ListBackendPlugins()
    {
        var (plugins, _) = ScanPlugins();
        return plugins
            .Select(static p => new BackendPluginCandidate(
                p.Manifest.Id,
                string.IsNullOrWhiteSpace(p.Manifest.Name) ? p.Manifest.Id : p.Manifest.Name,
                p.Manifest.Version ?? "",
                p.Dir,
                ResolveIconPath(p),
                p.Manifest.Description ?? "",
                p.Manifest.Author ?? "",
                p.Manifest.Kind ?? "",
                SourceLabelOf(p.Dir),
                p.Manifest.Capabilities ?? []))
            .ToList();
    }

    /// <summary>
    /// 只读探一枚插件的账号摘要（向导里列「非当前生效插件」的账号清单用）。
    /// 在独立可回收加载上下文里加载该插件程序集（不共享 Core，不碰宿主数据根），只构造入口、读 Info 校验，
    /// 再调可选能力 <see cref="IPluginAccountCatalog"/>；不 CreateFeed、不切换当前插件、不联网。
    /// 插件没实现该能力 / 加载失败 / 目录不存在都回空表（向导仍可显示缓存头像/未登录）。
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "只在 JIT 构建里走到反射加载；Native AOT 下探不到账号就回空表")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "只在 JIT 构建里走到动态代码；Native AOT 下探不到账号就回空表")]
    public static async Task<IReadOnlyList<LoginAccountInfo>> ProbePluginAccountsAsync(
        string pluginId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return [];
        }

        try
        {
            var (plugins, _) = ScanPlugins();
            ScannedPlugin? hit = plugins.FirstOrDefault(
                p => string.Equals(p.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
            if (hit is null)
            {
                return [];
            }

            string dataRoot = PluginDataRoot(hit.Manifest.Id);
            if (!Directory.Exists(dataRoot))
            {
                return [];
            }

            string assemblyPath = Path.Combine(hit.Dir, hit.Manifest.Assembly);
            if (!File.Exists(assemblyPath))
            {
                return [];
            }

            var loadContext = new PluginLoadContext(hit.Dir, shareCore: false);
            try
            {
                Assembly assembly = loadContext.LoadFromAssemblyPath(assemblyPath);
                Type? entryType = assembly.GetType(hit.Manifest.EntryType, throwOnError: false);
                if (entryType is null
                    || !entryType.IsPublic
                    || entryType.IsAbstract
                    || !typeof(IDouyinPlugin).IsAssignableFrom(entryType))
                {
                    return [];
                }

                if (Activator.CreateInstance(entryType) is not IDouyinPlugin plugin)
                {
                    return [];
                }

                DouyinPluginInfo info = plugin.Info;
                if (info is null
                    || info.ContractVersion != DouyinPluginContract.Version
                    || !string.Equals(info.Id, hit.Manifest.Id, StringComparison.OrdinalIgnoreCase))
                {
                    return [];
                }

                if (plugin is not IPluginAccountCatalog catalog)
                {
                    return [];
                }

                IReadOnlyList<LoginAccountInfo> accounts =
                    await catalog.ReadAccountsAsync(dataRoot, ct).ConfigureAwait(false);
                return accounts ?? [];
            }
            finally
            {
                loadContext.Unload();
            }
        }
        catch
        {
            // 探不到就按「没账号」处理，不能把向导页带塌
            return [];
        }
    }

    /// <summary>
    /// 启动时的首次挂载：按扫描顺序找第一个能加载的后端插件。返回 null 时 <see cref="Status"/> 里写着
    /// 为什么（未找到/加载失败/AOT 不支持）；由 <see cref="DouyinBoot.Attach"/> 回退 <see cref="StubFeed"/>。
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "只在 JIT 构建里走到反射加载；Native AOT 下动态加载抛异常，由 TryLoadCandidate 兜成回退空实现")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "只在 JIT 构建里走到动态代码；Native AOT 下动态加载抛异常，由 TryLoadCandidate 兜成回退空实现")]
    public static IDouyinFeed? CreateBackendFeed()
    {
        // 不做 RuntimeFeature 预判：工程默认 PublishAot=true 会让**普通 Debug/F5 构建**的
        // runtimeconfig 里也写 IsDynamicCodeSupported=false（CoreCLR 仍是 JIT，但这两个特性开关
        // 都报 false），拿它当闸门会把调试构建一律误判成 Native AOT（2026-12-27 实测：Debug 档
        // 点顶栏一直回退空实现）。真 Native AOT 下由 TryLoadCandidate 的 catch 兜住（动态加载
        // 抛 PlatformNotSupportedException 之类），自然回退 StubFeed。
        return LoadFirstBackendFeed();
    }

    /// <summary>
    /// 运行期热切换：换成指定 id 的后端插件；<see cref="StubId"/>（或空串）切回 <see cref="StubFeed"/>。
    /// 传当前同一个 id 会重新从磁盘读插件并新建实例（插件 dll 更新后热重载）。
    /// 成功时：旧门面先收尾（<see cref="IBackendLifecycle.ShutdownAsync"/>，失败也兜底 StopImPush），
    /// 新门面挂到 <see cref="Douyin"/> 并抬 <see cref="Douyin.FeedChanged"/>，旧加载上下文 Unload。
    /// 失败抛 <see cref="InvalidOperationException"/>（带原因），当前门面保持不变。
    /// 不会自动还原会话：调用方（App）在 FeedChanged 里做 RestoreSessionAsync/登录态刷新。
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "只在 JIT 构建里走到反射加载；Native AOT 下动态加载抛异常，由 TryLoadCandidate 兜成失败说明")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "只在 JIT 构建里走到反射加载；Native AOT 下动态加载抛异常，由 TryLoadCandidate 兜成失败说明")]
    public static async Task<BackendPluginStatus> SwitchBackendAsync(string pluginId, CancellationToken ct = default)
    {
        await SwitchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var id = (pluginId ?? "").Trim();
            IDouyinFeed newFeed;
            PluginLoadContext? newContext = null;
            BackendPluginStatus newStatus;

            if (id.Length == 0 || string.Equals(id, StubId, StringComparison.OrdinalIgnoreCase))
            {
                newFeed = new StubFeed();
                newStatus = new BackendPluginStatus(false, "", "", "", "", "已切换到空实现（Stub）");
            }
            else
            {
                var (plugins, _) = ScanPlugins();
                ScannedPlugin? chosen = null;
                foreach (var p in plugins)
                {
                    if (string.Equals(p.Manifest.Id, id, StringComparison.OrdinalIgnoreCase))
                    {
                        chosen = p;
                        break;
                    }
                }

                if (chosen is null)
                {
                    var ids = string.Join("、", plugins.Select(static p => p.Manifest.Id));
                    throw new InvalidOperationException(
                        $"没有找到 id 为「{id}」的后端插件（已安装：{(ids.Length == 0 ? "无" : ids)}）");
                }

                if (!TryLoadCandidate(chosen.Dir, chosen.Manifest, out var feed, out var context, out var note) || feed is null)
                {
                    throw new InvalidOperationException($"加载后端插件「{id}」失败：{note}");
                }

                newFeed = feed;
                newContext = context;
                var label = string.IsNullOrWhiteSpace(chosen.Manifest.Name) ? chosen.Manifest.Id : chosen.Manifest.Name;
                var version = string.IsNullOrWhiteSpace(chosen.Manifest.Version) ? "?" : chosen.Manifest.Version;
                newStatus = new BackendPluginStatus(
                    true,
                    chosen.Manifest.Id,
                    label,
                    version,
                    chosen.Dir,
                    $"已切换到后端插件 {chosen.Manifest.Id}「{label}」v{version}（contract {DouyinPluginContract.Version}）");
            }

            // 旧门面收尾：先停长连接/后台任务，再换挂。旧实例/旧上下文的引用在本方法返回后自然释放。
            IDouyinFeed? oldFeed = Douyin.Attached ? Douyin.Feed : null;
            var oldContext = _activeContext;

            if (oldFeed is not null && !ReferenceEquals(oldFeed, newFeed))
            {
                if (oldFeed is IBackendLifecycle lifecycle)
                {
                    try
                    {
                        await ShutdownWithTimeoutAsync(lifecycle).ConfigureAwait(false);
                    }
                    catch
                    {
                        // 收尾失败不挡切换；下面再兜底 StopImPush。
                    }
                }

                try
                {
                    oldFeed.StopImPush();
                }
                catch
                {
                    // 同上
                }
            }

            _activeContext = newContext;
            _status = newStatus;
            BackendState.WriteActivePluginId(newStatus.FromPlugin ? newStatus.PluginId : "");
            Douyin.Attach(newFeed);   // 抬 FeedChanged（替换时）

            if (oldContext is not null && !ReferenceEquals(oldContext, newContext))
            {
                try
                {
                    oldContext.Unload();
                }
                catch
                {
                    // Unload 只是标记可卸载；失败留给 GC，不影响功能
                }
            }

            return newStatus;
        }
        finally
        {
            SwitchGate.Release();
        }
    }

    private static async Task ShutdownWithTimeoutAsync(IBackendLifecycle lifecycle)
    {
        Task shutdown = lifecycle.ShutdownAsync();
        if (Task.WhenAny(shutdown, Task.Delay(TimeSpan.FromSeconds(5))).Result == shutdown)
        {
            await shutdown.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 为无 GUI 后端的某个会话创建一份独立插件运行时（独立 ALC + 独立 Core 副本 + 独立数据目录）。
    /// 失败时回退 StubFeed，note 里带原因。
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "无 GUI 后端只在 JIT 构建里运行；Native AOT 下由 catch 兜住")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "无 GUI 后端只在 JIT 构建里运行；Native AOT 下由 catch 兜住")]
    public static PluginRuntime CreateRuntime(string? pluginId, string dataRoot, out string note)
    {
        note = "";
        var (plugins, scanNotes) = ScanPlugins();
        ScannedPlugin? chosen = null;
        if (!string.IsNullOrWhiteSpace(pluginId))
        {
            foreach (ScannedPlugin p in plugins)
            {
                if (string.Equals(p.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase))
                {
                    chosen = p;
                    break;
                }
            }
        }
        else if (plugins.Count > 0)
        {
            chosen = plugins[0];
        }

        if (chosen is null)
        {
            note = pluginId is null or ""
                ? "没有找到后端插件"
                : $"没有找到 id 为「{pluginId}」的后端插件";
            return new PluginRuntime(new StubFeed(), new BackendPluginStatus(false, "", "", "", "", note), "", null);
        }

        if (TryLoadRuntime(chosen.Dir, chosen.Manifest, dataRoot, out IDouyinFeed? feed, out PluginLoadContext? context, out string loadNote)
            && feed is not null)
        {
            string label = string.IsNullOrWhiteSpace(chosen.Manifest.Name) ? chosen.Manifest.Id : chosen.Manifest.Name;
            string version = string.IsNullOrWhiteSpace(chosen.Manifest.Version) ? "?" : chosen.Manifest.Version;
            var status = new BackendPluginStatus(
                true,
                chosen.Manifest.Id,
                label,
                version,
                chosen.Dir,
                $"已加载后端插件 {chosen.Manifest.Id}「{label}」v{version}（contract {DouyinPluginContract.Version}）");
            return new PluginRuntime(feed, status, chosen.Manifest.Id, context);
        }

        note = loadNote;
        return new PluginRuntime(new StubFeed(), new BackendPluginStatus(false, "", "", "", "", loadNote), "", null);
    }

    private static bool TryLoadRuntime(
        string dir, PluginManifest m, string dataRoot,
        out IDouyinFeed? feed, out PluginLoadContext? context, out string note)
    {
        feed = null;
        context = null;
        note = "";
        string root = Path.GetFullPath(dir);
        if (!root.EndsWith(Path.DirectorySeparatorChar))
        {
            root += Path.DirectorySeparatorChar;
        }

        string assemblyPath = Path.GetFullPath(Path.Combine(root, m.Assembly));
        if (!assemblyPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(assemblyPath))
        {
            note = "找不到插件程序集：" + m.Assembly;
            return false;
        }

        // 插件自己的 Core 副本必须跟着走，才能按插件隔离 AppPaths/静态库状态
        string coreInPlugin = Path.Combine(root, "WinDouYin.Core.dll");
        if (!File.Exists(coreInPlugin))
        {
            try
            {
                string hostCore = Path.Combine(AppContext.BaseDirectory, "WinDouYin.Core.dll");
                if (File.Exists(hostCore))
                {
                    File.Copy(hostCore, coreInPlugin, overwrite: true);
                }
            }
            catch
            {
                // 复制失败下面加载会报原因
            }
        }

        Assembly assembly;
        PluginLoadContext loadContext;
        try
        {
            loadContext = new PluginLoadContext(root, shareCore: false);
            assembly = loadContext.LoadFromAssemblyPath(assemblyPath);
            // 把该插件 ALC 里那份 Core 的数据根设成它的隔离目录（必须在 CreateInstance 之前）
            Assembly pluginCore = loadContext.LoadFromAssemblyName(new AssemblyName("WinDouYin.Core"));
            pluginCore.GetType("WinDouYin.AppPaths")?.GetMethod("SetDataRoot")?.Invoke(null, [dataRoot]);
        }
        catch (Exception ex)
        {
            note = $"加载程序集失败（{ex.GetType().Name}: {ex.Message}）";
            return false;
        }

        Type? entryType = assembly.GetType(m.EntryType, throwOnError: false);
        if (entryType is null || !typeof(IDouyinPlugin).IsAssignableFrom(entryType) || !entryType.IsPublic || entryType.IsAbstract)
        {
            note = "入口类型不存在或不是 public 的 IDouyinPlugin 实现：" + m.EntryType;
            return false;
        }

        IDouyinPlugin? plugin;
        try
        {
            plugin = Activator.CreateInstance(entryType) as IDouyinPlugin;
        }
        catch (Exception ex)
        {
            note = $"构造入口类型失败（{ex.GetType().Name}: {ex.Message}）";
            return false;
        }

        if (plugin is null)
        {
            note = "构造入口类型失败：" + m.EntryType;
            return false;
        }

        DouyinPluginInfo info = plugin.Info;
        if (info is null || info.ContractVersion != DouyinPluginContract.Version)
        {
            note = "契约版本不匹配";
            return false;
        }

        if (!string.Equals(info.Id, m.Id, StringComparison.OrdinalIgnoreCase))
        {
            note = "manifest id 与插件自述 id 不一致";
            return false;
        }

        try
        {
            feed = plugin.CreateFeed();
        }
        catch (Exception ex)
        {
            note = $"CreateFeed 失败（{ex.GetType().Name}: {ex.Message}）";
            return false;
        }

        if (feed is null)
        {
            note = "CreateFeed 返回 null";
            return false;
        }

        context = loadContext;
        return true;
    }

    [RequiresUnreferencedCode("插件按 manifest 里的类型名反射加载；仅 JIT 构建走到")]
    [RequiresDynamicCode("插件程序集运行期加载；仅 JIT 构建走到")]
    private static IDouyinFeed? LoadFirstBackendFeed()
    {
        var (plugins, scanNotes) = ScanPlugins();
        var notes = new List<string>(scanNotes);

        foreach (var p in plugins)
        {
            if (TryLoadCandidate(p.Dir, p.Manifest, out var feed, out var context, out var note) && feed is not null)
            {
                var label = string.IsNullOrWhiteSpace(p.Manifest.Name) ? p.Manifest.Id : p.Manifest.Name;
                var version = string.IsNullOrWhiteSpace(p.Manifest.Version) ? "?" : p.Manifest.Version;
                _activeContext = context;
                _status = new BackendPluginStatus(
                    true,
                    p.Manifest.Id,
                    label,
                    version,
                    p.Dir,
                    $"已加载后端插件 {p.Manifest.Id}「{label}」v{version}（contract {DouyinPluginContract.Version}）");
                return feed;
            }

            notes.Add($"{Path.GetFileName(p.Dir)}: {note}");
        }

        _activeContext = null;
        _status = new BackendPluginStatus(
            false, "", "", "", "",
            plugins.Count == 0 && notes.Count == 0
                ? "未找到取数后端插件：已回退空实现"
                : $"没有可用的取数后端插件：{string.Join("；", notes)}");
        return null;
    }

    /// <summary>按搜索顺序扫出合法候选；扫不动的目录/坏 manifest 记进 notes 返回。</summary>
    private static (List<ScannedPlugin> Plugins, List<string> Notes) ScanPlugins()
    {
        var plugins = new List<ScannedPlugin>();
        var notes = new List<string>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in SearchRoots())
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            string[] dirs;
            try
            {
                dirs = Directory.GetDirectories(root);
            }
            catch (Exception ex)
            {
                notes.Add($"{root}: 列目录失败（{ex.GetType().Name}: {ex.Message}）");
                continue;
            }

            Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
            foreach (var dir in dirs)
            {
                if (!File.Exists(Path.Combine(dir, ManifestFileName)))
                {
                    continue;
                }

                if (!TryReadManifest(dir, out PluginManifest? manifest, out string error) || manifest is null)
                {
                    notes.Add($"{Path.GetFileName(dir)}: {error}");
                    continue;
                }

                // 同一插件 id 只认搜索顺序里最靠前的那份（环境变量 > 用户插件目录 > 程序目录 plugins）
                if (!seenIds.Add(manifest.Id))
                {
                    continue;
                }

                plugins.Add(new ScannedPlugin(manifest, dir));
            }
        }

        return (plugins, notes);
    }

    /// <summary>读并校验目录里的 plugin.json（插件安装与扫描共用）：要求是取数后端插件且 manifest 合法。</summary>
    public static bool TryReadManifest(string dir, out PluginManifest? manifest, out string error)
    {
        manifest = null;
        error = "";
        string manifestPath = Path.Combine(dir, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            error = "目录里没有 plugin.json";
            return false;
        }

        try
        {
            using var stream = File.OpenRead(manifestPath);
            manifest = JsonSerializer.Deserialize(stream, PluginJsonContext.Default.PluginManifest);
        }
        catch (Exception ex)
        {
            error = $"plugin.json 解析失败（{ex.Message}）";
            return false;
        }

        if (manifest is null)
        {
            error = "plugin.json 是空的";
            return false;
        }

        if (!string.Equals(manifest.Kind, BackendKind, StringComparison.OrdinalIgnoreCase))
        {
            error = $"plugin.json 的 kind 不是 {BackendKind}：「{manifest.Kind}」";
            manifest = null;
            return false;
        }

        if (!TryValidateManifest(manifest, out string invalid))
        {
            error = invalid;
            manifest = null;
            return false;
        }

        return true;
    }

    /// <summary>
    /// 安装取数后端插件并热切换：sourcePath 可以是含 plugin.json 的文件夹、.zip 插件包
    /// （plugin.json 在根或一层子目录里）或 plugin.json 文件。校验通过后复制到
    /// <paramref name="installRoot"/>（默认 <see cref="UserPluginRoot"/>）/&lt;id&gt;/，再调
    /// <see cref="SwitchBackendAsync"/>。失败抛 <see cref="InvalidOperationException"/>（带人话原因）。
    /// </summary>
    public static async Task<BackendPluginStatus> InstallAndSwitchAsync(
        string sourcePath, string? installRoot = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new InvalidOperationException("没有选择插件文件或文件夹。");
        }

        string? tempDir = null;
        try
        {
            string dir;
            if (Directory.Exists(sourcePath))
            {
                dir = Path.GetFullPath(sourcePath);
            }
            else if (File.Exists(sourcePath))
            {
                string full = Path.GetFullPath(sourcePath);
                if (full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    tempDir = Path.Combine(Path.GetTempPath(), "WinDouYin-plugin-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(tempDir);
                    try
                    {
                        ZipFile.ExtractToDirectory(full, tempDir, overwriteFiles: true);
                    }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException("解压插件包失败：" + ex.Message);
                    }

                    dir = FindPluginDir(tempDir)
                        ?? throw new InvalidOperationException("zip 包里没找到 plugin.json（要放在压缩包根目录或一层子文件夹里）。");
                }
                else if (string.Equals(Path.GetFileName(full), ManifestFileName, StringComparison.OrdinalIgnoreCase))
                {
                    dir = Path.GetDirectoryName(full) ?? "";
                }
                else
                {
                    throw new InvalidOperationException("请选择插件文件夹、.zip 插件包或 plugin.json。");
                }
            }
            else
            {
                throw new InvalidOperationException("找不到插件文件或文件夹：" + sourcePath);
            }

            if (!TryReadManifest(dir, out PluginManifest? manifest, out string error) || manifest is null)
            {
                throw new InvalidOperationException("插件包无效：" + error);
            }

            string root = string.IsNullOrWhiteSpace(installRoot) ? UserPluginRoot : Path.GetFullPath(installRoot);
            string target = Path.Combine(root, manifest.Id);
            try
            {
                string tomb = Path.Combine(root, ".removed", manifest.Id);
                if (File.Exists(tomb))
                {
                    File.Delete(tomb);
                }
            }
            catch
            {
                // 清墓碑失败不影响安装
            }

            if (!PathsEqual(dir, target))
            {
                try
                {
                    if (Directory.Exists(target))
                    {
                        // 同 id 重装/升级：Windows 会锁住已加载的插件 dll，先切到空实现卸掉旧 ALC 并等 GC 放锁
                        if (Douyin.Attached
                            && Status is { FromPlugin: true } active
                            && string.Equals(active.PluginId, manifest.Id, StringComparison.OrdinalIgnoreCase))
                        {
                            await SwitchBackendAsync(StubId, ct).ConfigureAwait(false);
                            for (int i = 0; i < 3; i++)
                            {
                                GC.Collect();
                                GC.WaitForPendingFinalizers();
                            }
                        }

                        Directory.Delete(target, recursive: true);
                    }

                    CopyDirectory(dir, target);
                    try
                    {
                        string marker = Path.Combine(target, BundledMarker);
                        if (File.Exists(marker))
                        {
                            File.Delete(marker);
                        }
                    }
                    catch
                    {
                        // 清来源标记失败不影响安装
                    }
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("安装插件文件失败：" + ex.Message);
                }
            }

            return await SwitchBackendAsync(manifest.Id, ct).ConfigureAwait(false);
        }
        finally
        {
            if (tempDir is not null)
            {
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch
                {
                    // 临时目录清不掉不影响安装结果
                }
            }
        }
    }

    /// <summary>
    /// 删除插件：当前生效的先切空实现卸掉 ALC 并等 GC 放锁，再删用户插件目录里的副本；
    /// 程序目录 plugins 里同 id 的自带副本写 .removed 墓碑（下次启动不再导入）；
    /// 只存在于环境变量测试目录的插件不在这里删（报人话错误）。
    /// </summary>
    public static async Task UninstallPluginAsync(string pluginId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            throw new InvalidOperationException("没有指定要删除的插件。");
        }

        string id = pluginId.Trim();
        if (Status is { FromPlugin: true } active
            && string.Equals(active.PluginId, id, StringComparison.OrdinalIgnoreCase))
        {
            await SwitchBackendAsync(StubId, ct).ConfigureAwait(false);
            for (int i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }

        string userRoot = UserPluginRoot;
        string? userDir = null;
        bool removedAny = false;
        if (Directory.Exists(userRoot))
        {
            foreach (string dir in Directory.GetDirectories(userRoot))
            {
                if (TryReadManifest(dir, out PluginManifest? m, out _)
                    && m is not null
                    && string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    userDir = dir;
                    break;
                }
            }

            if (userDir is null)
            {
                string fallback = Path.Combine(userRoot, id);
                if (Directory.Exists(fallback))
                {
                    userDir = fallback;
                }
            }
        }

        if (userDir is not null)
        {
            try
            {
                Directory.Delete(userDir, recursive: true);
                removedAny = true;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("删除插件文件失败：" + ex.Message);
            }
        }

        bool hasBundled = false;
        try
        {
            string bundledRoot = Path.Combine(AppContext.BaseDirectory, "plugins");
            if (Directory.Exists(bundledRoot))
            {
                foreach (string dir in Directory.GetDirectories(bundledRoot))
                {
                    if (TryReadManifest(dir, out PluginManifest? m, out _)
                        && m is not null
                        && string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
                    {
                        hasBundled = true;
                        break;
                    }
                }
            }
        }
        catch
        {
            // 列出程序目录失败按没有自带副本处理
        }

        if (hasBundled)
        {
            string tomb = Path.Combine(userRoot, ".removed", id);
            Directory.CreateDirectory(Path.GetDirectoryName(tomb)!);
            File.WriteAllText(tomb, "removed");
            removedAny = true;
        }

        if (!removedAny)
        {
            throw new InvalidOperationException("这个插件不在用户插件目录（可能是环境变量测试目录），请直接删测试目录里的文件。");
        }
    }

    private const string BundledMarker = ".bundled";

    /// <summary>插件来源：随程序自带（程序目录 plugins 或导入时打过标记）/ 手动安装 / 测试目录。</summary>
    private static string SourceLabelOf(string dir)
    {
        try
        {
            string full = Path.GetFullPath(dir);
            string sep = Path.DirectorySeparatorChar.ToString();
            string userRoot = Path.GetFullPath(UserPluginRoot);
            if (full.StartsWith(userRoot.TrimEnd(Path.DirectorySeparatorChar) + sep, StringComparison.OrdinalIgnoreCase))
            {
                return File.Exists(Path.Combine(full, BundledMarker)) ? "随程序自带" : "手动安装";
            }

            string appRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "plugins"));
            if (full.StartsWith(appRoot.TrimEnd(Path.DirectorySeparatorChar) + sep, StringComparison.OrdinalIgnoreCase))
            {
                return "随程序自带";
            }
        }
        catch
        {
            // 路径异常按未知来源
        }

        return "测试目录";
    }

    /// <summary>解析清单里的可选图标（必须落在插件目录内）；没有/非法/不存在返回空串。</summary>
    private static string ResolveIconPath(ScannedPlugin plugin)
    {
        string? icon = plugin.Manifest.Icon;
        if (string.IsNullOrWhiteSpace(icon))
        {
            return "";
        }

        try
        {
            string rootFull = Path.GetFullPath(plugin.Dir);
            string candidate = Path.GetFullPath(Path.Combine(rootFull, icon));
            string prefix = rootFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && File.Exists(candidate))
            {
                return candidate;
            }
        }
        catch
        {
            // 路径非法按没有图标处理
        }

        return "";
    }

    private static string? FindPluginDir(string root)
    {
        if (File.Exists(Path.Combine(root, ManifestFileName)))
        {
            return root;
        }

        try
        {
            foreach (string sub in Directory.GetDirectories(root))
            {
                if (Path.GetFileName(sub).StartsWith("__", StringComparison.Ordinal))
                {
                    continue;   // __MACOSX 之类
                }

                if (File.Exists(Path.Combine(sub, ManifestFileName)))
                {
                    return sub;
                }
            }
        }
        catch
        {
            // 列目录失败按没找到处理
        }

        return null;
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(
            Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        }

        foreach (string sub in Directory.GetDirectories(source))
        {
            CopyDirectory(sub, Path.Combine(target, Path.GetFileName(sub)));
        }
    }

    private static bool TryValidateManifest(PluginManifest m, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(m.Id) || !IdPattern.IsMatch(m.Id))
        {
            error = $"id 非法（要小写字母/数字/._-，2~64 字符）：「{m.Id}」";
            return false;
        }

        if (string.IsNullOrWhiteSpace(m.EntryType))
        {
            error = "manifest 缺 entryType";
            return false;
        }

        if (string.IsNullOrWhiteSpace(m.Assembly))
        {
            error = "manifest 缺 assembly";
            return false;
        }

        if (m.Assembly.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || m.Assembly.Contains('/') || m.Assembly.Contains('\\')
            || m.Assembly == "." || m.Assembly == "..")
        {
            error = $"assembly 只能是插件目录里的文件名：「{m.Assembly}」";
            return false;
        }

        return true;
    }

    [RequiresUnreferencedCode("插件按 manifest 里的类型名反射加载；仅 JIT 构建走到")]
    [RequiresDynamicCode("插件程序集运行期加载；仅 JIT 构建走到")]
    private static bool TryLoadCandidate(
        string dir, PluginManifest m, out IDouyinFeed? feed, out PluginLoadContext? context, out string note)
    {
        feed = null;
        context = null;
        note = "";

        var root = Path.GetFullPath(dir);
        if (!root.EndsWith(Path.DirectorySeparatorChar))
        {
            root += Path.DirectorySeparatorChar;
        }

        var assemblyPath = Path.GetFullPath(Path.Combine(root, m.Assembly));
        if (!assemblyPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            note = $"assembly 越出插件目录：{m.Assembly}";
            return false;
        }

        if (!File.Exists(assemblyPath))
        {
            note = $"找不到 {m.Assembly}";
            return false;
        }

        Assembly assembly;
        PluginLoadContext loadContext;
        try
        {
            loadContext = new PluginLoadContext(root, shareCore: true);
            assembly = loadContext.LoadFromAssemblyPath(assemblyPath);
        }
        catch (Exception ex)
        {
            note = $"加载程序集失败（{ex.GetType().Name}: {ex.Message}）";
            return false;
        }

        Type? entryType;
        try
        {
            entryType = assembly.GetType(m.EntryType, throwOnError: false);
        }
        catch (Exception ex)
        {
            note = $"找入口类型 {m.EntryType} 失败（{ex.GetType().Name}: {ex.Message}）";
            return false;
        }

        if (entryType is null)
        {
            note = $"入口类型不存在：{m.EntryType}";
            return false;
        }

        if (!typeof(IDouyinPlugin).IsAssignableFrom(entryType) || !entryType.IsPublic || entryType.IsAbstract)
        {
            note = $"入口类型 {m.EntryType} 不是 public 可构造的 IDouyinPlugin 实现";
            return false;
        }

        // GUI 里插件与宿主共用一份 Core（默认上下文）：把这份 Core 的数据根切到该插件的隔离目录，
        // 跟无 GUI 后端/CLI 用同一份（首次切时按白名单迁老数据）。失败回滚，别把宿主根留在别处。
        string previousDataRoot = AppPaths.DataRoot;
        string dataRoot = PluginDataRoot(m.Id);
        bool movedRoot = !string.Equals(
            Path.GetFullPath(previousDataRoot), Path.GetFullPath(dataRoot), StringComparison.OrdinalIgnoreCase);
        if (movedRoot)
        {
            MigrateLegacyData(LegacyDataRoot, dataRoot);
            ResetSharedStoresBeforeRootChange();
            AppPaths.SetRoots(dataRoot, AppPaths.HostRoot);
        }

        void RollbackRoot()
        {
            if (movedRoot)
            {
                AppPaths.SetRoots(previousDataRoot, AppPaths.HostRoot);
            }
        }

        IDouyinPlugin? plugin;
        try
        {
            plugin = Activator.CreateInstance(entryType) as IDouyinPlugin;
        }
        catch (Exception ex)
        {
            RollbackRoot();
            note = $"构造入口类型失败（{ex.GetType().Name}: {ex.Message}）";
            return false;
        }

        if (plugin is null)
        {
            RollbackRoot();
            note = $"构造入口类型失败：{m.EntryType}";
            return false;
        }

        DouyinPluginInfo info;
        try
        {
            info = plugin.Info;
        }
        catch (Exception ex)
        {
            RollbackRoot();
            note = $"读插件 Info 失败（{ex.GetType().Name}: {ex.Message}）";
            return false;
        }

        if (info is null || info.ContractVersion != DouyinPluginContract.Version)
        {
            RollbackRoot();
            note = $"契约版本不匹配：插件 contract={info?.ContractVersion.ToString() ?? "null"}，宿主 contract={DouyinPluginContract.Version}";
            return false;
        }

        if (!string.Equals(info.Id, m.Id, StringComparison.OrdinalIgnoreCase))
        {
            RollbackRoot();
            note = $"manifest id「{m.Id}」与插件自述 id「{info.Id}」不一致";
            return false;
        }

        try
        {
            feed = plugin.CreateFeed();
        }
        catch (Exception ex)
        {
            RollbackRoot();
            note = $"CreateFeed 失败（{ex.GetType().Name}: {ex.Message}）";
            return false;
        }

        if (feed is null)
        {
            RollbackRoot();
            note = "CreateFeed 返回 null";
            return false;
        }

        context = loadContext;
        return true;
    }

    public sealed class PluginRuntime
    {
        private readonly PluginLoadContext? _context;

        internal PluginRuntime(IDouyinFeed feed, BackendPluginStatus status, string pluginId, PluginLoadContext? context)
        {
            Feed = feed;
            Status = status;
            PluginId = pluginId;
            _context = context;
        }

        public IDouyinFeed Feed { get; }

        public BackendPluginStatus Status { get; }

        public string PluginId { get; }

        public async Task ShutdownAsync()
        {
            try
            {
                if (Feed is IBackendLifecycle lifecycle)
                {
                    Task shutdown = lifecycle.ShutdownAsync();
                    if (Task.WhenAny(shutdown, Task.Delay(TimeSpan.FromSeconds(5))).Result == shutdown)
                    {
                        await shutdown.ConfigureAwait(false);
                    }
                }
            }
            catch
            {
                // 收尾失败不挡卸载
            }

            try
            {
                Feed.StopImPush();
            }
            catch
            {
                // 同上
            }

            try
            {
                _context?.Unload();
            }
            catch
            {
                // 忽略
            }
        }
    }

    /// <summary>
    /// 只加载插件的私有依赖；契约/插件宿主这两个程序集一律交给默认上下文解析，
    /// 这样插件里的 <c>IDouyinFeed</c> 与宿主看到的是同一个类型（类型身份不会分裂）。
    /// Core 分两种：GUI（shareCore=true）跟宿主共用默认上下文那一份——静态库（UsageStore/Im*Store）
    /// 只有一份、数据根由 TryLoadCandidate 一起切；无 GUI 后端（shareCore=false）各会话用自己
    /// 插件目录里的 Core 副本，才能各自 SetDataRoot 隔离。
    /// isCollectible=true：热切换换下后可以 Unload 掉旧插件。
    /// </summary>
    internal sealed class PluginLoadContext : AssemblyLoadContext
    {
        private static readonly HashSet<string> SharedAssemblies = new(StringComparer.OrdinalIgnoreCase)
        {
            "WinDouYin.Contracts",
            "WinDouYin.Plugin",
        };

        private readonly string _dir;
        private readonly bool _shareCore;

        public PluginLoadContext(string dir, bool shareCore)
            : base("WinDouYin.Plugin:" + Path.GetFileName(dir), isCollectible: true)
        {
            _dir = dir;
            _shareCore = shareCore;
        }

        [UnconditionalSuppressMessage("Trimming", "IL2026",
            Justification = "插件依赖按目录扫描加载；宿主整体只在 JIT 构建里走到这里")]
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var name = assemblyName.Name;
            if (string.IsNullOrEmpty(name) || SharedAssemblies.Contains(name))
            {
                return null; // 回落到默认上下文（宿主已加载的那份）
            }

            if (_shareCore && string.Equals(name, "WinDouYin.Core", StringComparison.OrdinalIgnoreCase))
            {
                return null; // GUI：宿主与插件共用默认上下文的 Core（静态库同源、数据根一起切）
            }

            var candidate = Path.Combine(_dir, name + ".dll");
            return File.Exists(candidate) ? LoadFromAssemblyPath(candidate) : null;
        }
    }
}
