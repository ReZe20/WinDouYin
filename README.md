# WindowIn

Windows 上的第三方抖音桌面客户端，WinUI 3 / Windows App SDK 写的原生界面：推荐、精选、关注、朋友、搜索、用户主页、合集与收藏、评论与弹幕、私信（含引用跳转）、图集与实况帖、迷你播放器，以及按账号分账的本地使用时长热力图。

## 免责声明

- 本项目**不是**抖音（Douyin）或字节跳动的产品，与它们没有任何关系；名称、图标仅作指代用途。
- 仓库内容用于**个人学习与技术研究**。不得用于批量抓取、自动化刷量、数据分析转售或任何商业分发；由此产生的账号封禁、数据丢失等后果由使用者自负。
- 仓库**不携带任何官方素材**：`WindowIn/Assets` 中的音符图标为本项目设计，头像、封面、表情、图片与视频全部在运行时按登录态从服务端取。
- 登录在应用内自己完成（扫码），本项目不收集、不上传任何凭据；会话与账号材料只落在你本机的 `%LocalAppData%\WindowIn`。

## 界面与取数的边界（插件化）

这个仓是**宿主**：界面、视图模型、本地磁盘缓存与账本、平台适配、契约，以及取数后端的**插件宿主**。
真正与抖音服务器对话的实现——报文解析与会话管理、多账号 cookie、`a_bogus` / `bd-ticket-guard` / `webSign` 三套签名——作为一枚独立插件（`kind: douyin-backend`）分发，不在本仓。

```
WindowIn.slnx
├─ WindowIn/              应用本体（Views / Controls / ViewModels / Converters / Service 里的本地存储）
├─ WindowIn.Contracts/    契约层：IDouyinFeed 门面 + 数据形状 + 插件契约（IDouyinPlugin / DouyinPluginContract）
├─ WindowIn.Core/         两边共用的工具面：日志、JSON 字面量转义、使用时长账本
└─ WindowIn.Plugin/       插件宿主：按 plugin.json 发现/加载后端插件，校验契约版本；没有就回退 StubFeed
```

插件是一枚目录，里面放 `plugin.json` + 入口程序集（实现 `IDouyinPlugin`，`CreateFeed()` 返回 `IDouyinFeed`）。宿主按 `WINDOWIN_PLUGIN_DIRS`（兼容旧 `WINDOUYIN_PLUGIN_DIRS`）→ `%LOCALAPPDATA%\WindowIn\plugins` → `<程序目录>\plugins` 的顺序扫描，同层按目录名排序，先命中先赢；找不到、加载失败或契约版本不匹配都回退 `StubFeed`（空实现：列表空、写操作回失败）。插件格式、字段与契约版本规则见 [WindowIn.Plugin/README.md](WindowIn.Plugin/README.md)。

所以本仓**不依赖任何闭源源码就能编译**（宿主只引用 Contracts / Core / Plugin），这也是这条边界唯一的机器验证：宿主但凡偷偷用了取数实现类型，这一发就编不过。没有装插件时应用起得来、页面全空态、写操作提示"没有加载到取数后端插件"。

接缝只有两行，两边都只认契约：

```csharp
DouyinBoot.Attach();                       // 找插件并挂到 Contracts 的 Douyin 定位器上（否则挂 StubFeed）
await Douyin.Feed.RestoreSessionAsync();   // 之后全工程只认 Douyin.Feed
```

`WindowIn.Contracts` 是本仓的权威定义：界面代码从头到尾只认这套开放类型，编译期碰不到任何报文形状。想自己接一个取数实现，实现 `IDouyinFeed` 并按 `plugin.json` 装成插件即可，界面一行不用改。

> 注意：进程内托管插件需要 JIT。`WindowIn` 默认 `PublishAot=true` 的 Native AOT 发布没有动态代码，无法加载托管插件，会直接回退 `StubFeed`；插件在 Debug/F5 与框架依赖构建（`-p:PublishAot=false`）里生效，Uno 头（JIT）同理。

## 构建与运行

环境：Windows 10 17763 及以上（界面按 WinUI 3 设计语言，建议 Win11），.NET 10 SDK，Visual Studio 2022/2026 的「Windows 应用程序开发」负载 + Windows App SDK 2.5.1 运行时。

```powershell
dotnet build WindowIn.slnx -p:Platform=x64
```

在 VS 里直接 F5 也可以。工程默认 `PublishAot=true`：发布产物是原生镜像，非打包应用（`WindowsPackageType=None`）。要出调试符号包用 `-p:AotSymbols=true`，要对照体积先关 AOT 用 `-p:PublishAot=false`。

> 改过 XAML 之后请 **Rebuild** 而不是增量 Build：`obj/` 里遗留的 `.g.cs` 会报出假的 CS1061。

## 已知限制

- 本仓 clone 下来没有取数后端插件：能编译、能启动，但所有列表是空的、写操作一律失败——取数实现是独立插件（见上）。
- 播放依赖 Media Foundation，走服务端返回的直链；某些清晰度档位需要登录后才给。
- 使用时长账本按账号分本、按天加密存放，**不跨机器同步、不回填历史**。
- 私信与写操作（点赞、收藏、关注）是逆向出来的非公开接口，随时可能失效或触发风控。
- Uno Platform 移植（Linux / macOS）在进行中：契约层与共享工具层已经刻意留在裸 `net10.0`，平台适配还没铺完。

## 许可

Apache-2.0，见 [LICENSE](LICENSE)；第三方组件声明见 [NOTICE](NOTICE)；名称与再分发口径见 [TRADEMARK.md](TRADEMARK.md)。
