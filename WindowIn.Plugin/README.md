# WindowIn.Plugin —— 取数后端插件宿主

把「跟抖音服务器对话的那一半」从主程序里拆出去的接缝。界面侧（`WindowIn` / `WindowIn.Uno` / `WindowIn.Mcp`）只引用本工程与 `WindowIn.Contracts`，不再引用 `WinDouYin.Douyin`；启动时 `DouyinBoot.Attach()` 找插件，找不到/加载失败/Native AOT 构建就挂 `StubFeed`（空实现）。

## 插件长什么样

一枚插件 = 一个目录，里面放 `plugin.json` + 入口程序集（以及它自己的私有依赖）：

```
plugins/
└─ WinDouYin.Douyin/                ← 目录名随意，id 以 plugin.json 为准
   ├─ plugin.json
   └─ WinDouYin.Douyin.dll          ← 入口程序集
```

`plugin.json`：

```json
{
  "id": "win.douyin.backend",
  "kind": "douyin-backend",
  "name": "WindowIn",
  "version": "1.0.0",
  "author": "ReZe20",
  "description": "提供视频、账号和消息服务。",
  "assembly": "WinDouYin.Douyin.dll",
  "entryType": "WinDouYin.DouyinBackendPlugin",
  "icon": "icon.png",
  "capabilities": ["login", "resources", "nav"]
}
```

- `id`：小写字母/数字/`._-`，2~64 字符；必须与插件 `Info.Id` 一致。
- `kind`：目前只认 `douyin-backend`。
- `assembly`：只能是插件目录里的文件名（不许带路径分隔符）。
- `entryType`：程序集里一个 `public`、可无参构造、实现 `WindowIn.Contracts.IDouyinPlugin` 的类型。

## 宿主怎么找、怎么校验

扫描顺序（先命中先赢，同层按目录名排序）：

1. 环境变量 `WINDOWIN_PLUGIN_DIRS`（兼容旧 `WINDOUYIN_PLUGIN_DIRS`）（`;` 分隔，开发/测试/分发用）；
2. `%LOCALAPPDATA%\WindowIn\plugins`（用户安装的插件）；
3. `<程序目录>\plugins`（随程序自带的插件；私有开发仓由 `DevPluginCopy.targets` 拷进来）。

每枚候选按下面顺序校验，任何一步失败只记一条原因并继续找下一个：

1. `plugin.json` 解析成功、`kind == douyin-backend`、字段合法；
2. 入口程序集在插件目录内存在；用独立 `AssemblyLoadContext` 加载（`WindowIn.Contracts` / `WindowIn.Core` / `WindowIn.Plugin` 回落到宿主默认上下文，保证 `IDouyinFeed` 类型身份一致）；
3. 找到 `entryType`、创建实例、实现 `IDouyinPlugin`；
4. 读 `Info.ContractVersion`，必须等于 `DouyinPluginContract.Version`；`Info.Id` 与 manifest 一致；
5. 调 `CreateFeed()` 拿到 `IDouyinFeed`，挂到 `Douyin.Attach(...)`。

结果在 `DouyinBoot.Status`（`BackendPluginStatus`）里；App 往 `startup.log`、MCP 往自己的日志各打一行 `取数后端：…`。

## 运行期热切换（不重启）

- 入口：`DouyinBoot.SwitchBackendAsync(pluginId, ct)`（`pluginId` 为插件 id；`DouyinBoot.StubId`＝切回 `StubFeed`）。界面两处：标题栏左上角（程序图标 + `BackendChip` 插件选择处：插件图标 + 插件名，空实现时是断开插头 +「空实现」；点开 Flyout 选插件或空实现；`MainWindow.SetRegionsForCustomTitleBar` 里记了 passthrough 命中区，Uno 档同步在 `Platform/MainWindow.xaml`）＋ 设置 → 关于 → 取数后端插件卡片（下拉 + 切换，也可用）。
- 传**当前同一个 id** 也会重新从磁盘读 `plugin.json` + dll、在新的可卸载 `AssemblyLoadContext` 里新建实例——插件 dll 更新后这就是热重载。
- 切换顺序：加载并校验新插件（失败抛 `InvalidOperationException`，当前门面不动）→ 旧门面收尾（`IBackendLifecycle.ShutdownAsync`，5s 超时；再兜底 `StopImPush`）→ `_status` 更新 → `Douyin.Attach(newFeed)`（替换时抬 `Douyin.FeedChanged`）→ 旧加载上下文 `Unload()`。
- 宿主接线：
  - `App.OnBackendFeedChanged`：重新 `RestoreSessionAsync()` + `LoginVM.RefreshLoginStateAsync()`（新门面还没灌会话）。
  - 常驻订阅方在 `Douyin.FeedChanged` 里按实例对账摘旧挂新：`MessagesPanel`（`ImMessagePushed`/`ImPushStateChanged`/`ImProfilesRefreshed`）、`DesktopNotificationService`（`WireFeed`）、`MfStageControl`（`CommentVerifyRequired`，仅 Loaded 期间）、`SettingsShareAutoSaveChatsPage`（页面打开期间）。
  - 其余调用点都是每次现读 `Douyin.Feed` 静态定位器，切换后自然打到新门面；页面缓存里的旧数据要等页面刷新/重进。
- 插件的加载上下文是 collectible（`isCollectible: true`）；旧实例引用清干净并 GC 后旧 ALC 可卸载。`WindowIn.Core`（含加密消息库）仍固定走宿主默认上下文，不随插件卸载。
- 约束：Native AOT 包下进程内动态加载不可用——启动加载失败自动回退 `StubFeed`，`SwitchBackendAsync` 抛 `InvalidOperationException`（带失败原因）。**不要**拿 `RuntimeFeature.IsDynamicCodeSupported`/`IsDynamicCodeCompiled` 预判：工程默认 `PublishAot=true` 会让普通 Debug/F5 构建的 runtimeconfig 也写 `IsDynamicCodeSupported=false`（CoreCLR 实际仍是 JIT），预判会把调试档一律误拦成空实现（2026-12-27 实测踩过）。`StubFeed` 没有生命周期要收尾。

## 契约版本

`WindowIn.Contracts/DouyinPlugin.cs` 的 `DouyinPluginContract.Version` 是宿主与插件的握手版本：

- **要 +1**：`IDouyinFeed` / `ISignIn` / `ICommentVerify` 增删成员，或契约里已有类型的字段/语义改形状；
- **不用 +1**：新增可选能力接口（比如 `IBootstrapJarSource`，插件不实现就少一条兜底路径）。

插件侧 `DouyinPluginInfo.Version` 是插件自己的版本（manifest 里也有一份，用于展示）。

## 可选能力

- `IBootstrapJarSource`（`FetchAnonymousJarAsync`）：纯 HTTP 自举匿名引导罐。隐藏铸罐（WebView2）起不来时，界面（`WindowIn/Service/MintJar.cs`）拿它兜底；空实现不提供就跳过兜底、直接回失败。
- `INavLayoutSource`（`GetNavLayout`）：插件声明左侧导航栏布局——条目只引用 Contracts 的 `StandardPage` 标准页面 id（Featured/ForYou/Ai/Following/Friends/Live/Series/Account/Settings），可调显隐/顺序/标题覆盖/图标覆盖；账号、设置宿主钉死可见。宿主在启动挂载与 `Douyin.FeedChanged`（热切换）时重建 `NavigationView`，当前页被隐藏则落到第一项可见页；不实现或返回空列表 = 宿主默认导航。页面 XAML/VM 仍归宿主，插件只引用页面 id。

## 设计决定（2026-12-26）

- **本地加密消息库归宿主**：`WindowIn.Core` 的 `ImMessageStore`/`ImConversationStore`/`ImRecallStore`/`ImImageCrypto`/`ImImageFileCrypto`/`ImDbSecurity`（SQLite3MC 整库加密 + DPAPI `im-db.key` + HKDF 按账号派生）是本地存储，不是取数协议。
  - 进程内插件：`PluginLoadContext` 把 `WindowIn.Core` 回落到默认上下文，插件与宿主共用同一份静态状态（连接池/主密钥/账号上下文）——**这条必须保持**，否则会分裂出两份 `ImDbSecurity`/`ImMessageStore`。
  - 未来 sidecar 化：DB 仍留宿主；插件只做网络与协议，取回/推送的消息经回调或 RPC 交给宿主落库（现在后端里的 `RecordPage`/`RecordMessages`/`SetAccount` 调用上移到宿主侧）。

## Native AOT 口径

`WindowIn` 默认 `PublishAot=true`。**Native AOT 没有 JIT/动态代码，进程内托管插件加载不了**：

- `PluginHost.CreateBackendFeed()` 先看 `RuntimeFeature.IsDynamicCodeSupported`；为 false（AOT）直接回退 `StubFeed` 并写明原因；
- 因此**插件只在 JIT 构建里工作**：Debug/F5、框架依赖发布（`-p:PublishAot=false`）或 Uno 头（JIT）。
- AOT 包若要真数据，需要另换进程外（sidecar + IPC）或原生桥（NativeAOT 库 + C ABI）——不在本剪裁里。

## 开发期拷贝（DevPluginCopy.targets）

私有开发仓里 `WinDouYin.Douyin` 工程在场时，`WindowIn` / `WindowIn.Uno` / `WindowIn.Mcp` 三个 csproj 都 `<Import Project="..\WindowIn.Plugin\DevPluginCopy.targets" />`：

- 以 `ReferenceOutputAssembly=false` 的 ProjectReference 让插件随构建编出来（宿主编译期不依赖插件程序集）；
- 构建后把 `WinDouYin.Douyin.dll` + `plugin.json` 拷到 `$(OutDir)plugins\WinDouYin.Douyin\`（Publish 同样）；
- 公开仓没有 `WinDouYin.Douyin` 目录，这一段自然不生效，程序落 `StubFeed`。

临时换插件/测试时可用环境变量覆盖搜索目录，例如：

```powershell
$env:WINDOUYIN_PLUGIN_DIRS = "C:\tmp\my-plugin"
```

## 相关文件

| 文件 | 职责 |
| --- | --- |
| `PluginManifest.cs` | `plugin.json` 模型 + 源生成 JSON 上下文 |
| `PluginHost.cs` | 搜索目录、manifest 校验、ALC 加载、契约版本握手、状态 |
| `DouyinBoot.cs` | 组合根 `Attach()`：插件优先，否则 `StubFeed` |
| `StubFeed.cs` | 空实现（`IDouyinFeed` 全部回空/回失败），无插件时的兜底 |
| `DevPluginCopy.targets` | 私有开发仓构建后把插件拷进输出目录 `plugins\` |

## 插件安装位置与测试方式

- **唯一安装位置**：`%LOCALAPPDATA%\WindowIn\plugins\<插件 id>\`。向导里选择 zip/文件夹、拖拽安装都复制到这里；「打开插件目录」固定打开这里。
- 程序目录 `<程序目录>\plugins` 只是分发载体：启动时自动导入/更新到用户插件目录（源 plugin.json / dll 比目标新才覆盖）。同一 id 出现多份时只认搜索顺序最靠前的一份（`WINDOWIN_PLUGIN_DIRS`（兼容旧 `WINDOUYIN_PLUGIN_DIRS`） > 用户插件目录 > 程序目录 plugins）。
- **测试插件**（三种）：
  1. 重启测：重新构建插件到 `<程序目录>\plugins`（或直接重编宿主），关掉宿主再启动，会自动导入覆盖用户目录副本；
  2. 不重启热更：把插件打成 zip 或选插件文件夹安装（同 id 会先切空实现卸掉旧 ALC 再覆盖用户目录），再点卡片启用；
  3. 隔离测（不写用户目录）：设环境变量 `WINDOUYIN_PLUGIN_DIRS=<插件构建输出目录>` 启动宿主，优先级最高；测完删掉环境变量恢复用户安装。

## 资源获取模式（IResourceService）

- 插件可选实现 `IResourceService`：`ModeFor(kind)` 返回 `HostDirect`（宿主直连，默认）或 `PluginControlled`（宿主把请求交给 `OpenAsync` 消费流）。
- 覆盖资源：`Image`（表情/贴图/作品图/封面）、`Sticker`（贴纸动图）、`Cover`、`PreviewSheet`（进度预览拼图）、`VideoStream`（Range 视频流）。
- 宿主在 `ResourceFetcher` 统一路由；插件返回 null/抛异常自动回退宿主直连。
- 当前 WindowIn 插件默认 `HostDirect`；设环境变量 `WINDOUYIN_RESOURCE_MODE=plugin` 可切到插件控制做测试。

## 插件仓 Release 约定

插件仓 `windouyin` 发版时，一枚 Release 同时带：

1. **未修改的官方 WindowIn 发行包**（安装器或免安装目录，与插件二进制版本对得上）；
2. 插件目录 `plugins\WinDouYin.Douyin\`（`plugin.json` + `WinDouYin.Douyin.dll` + 其私有依赖 `WindowIn.Core.dll` 等）；
3. 上游 `LICENSE`、`NOTICE`、`TRADEMARK.md` 原文；
4. Release 标题/正文写明对应的 WindowIn 版本号与官方来源。

再分发口径以根 `TRADEMARK.md` 为准：允许随插件分发未修改的官方发行包（含商用）；禁止单独售卖 WindowIn 程序本体；不得改主体冒名或暗示官方背书。
