# WinDouYin.Contracts —— 开源契约层

裸 `net10.0`，界面与取数层之间唯一的编译期接缝。**按半开源架构，契约工程必须住公开仓、主仓反向消费**（反过来会成环）；报文 DTO 留闭源，这里只有开源视图类型。

| 文件 | 内容 |
| --- | --- |
| `Douyin.cs` | 定位器：`Douyin.Attach(...)` 启动挂一次，全工程只认 `Douyin.Feed`；没挂上直接抛，不静默给假数据。热切换（替换门面）时抬 `Douyin.FeedChanged`；挂载动作本身在插件宿主 `WinDouYin.Plugin` 的 `DouyinBoot.Attach()`（插件优先，否则空实现 `StubFeed`） |
| `DouyinPlugin.cs` | 插件契约：`DouyinPluginContract.Version`（宿主/插件握手版本）、`DouyinPluginInfo`、`IDouyinPlugin`（插件入口类型实现它）、可选能力 `IBootstrapJarSource`（纯 HTTP 自举匿名罐）、`IBackendLifecycle`（热切换换下前收尾：停推送长连接）。规则见 [WinDouYin.Plugin/README.md](../WinDouYin.Plugin/README.md) |
| `NavLayout.cs` | 标准页面与导航布局契约：`StandardPage`（宿主标准页面 id：Featured/ForYou/Ai/Following/Friends/Live/Series/Account/Settings，只增不改）、`NavEntry`（插件对某标准页的显隐/顺序/标题/图标覆盖）、可选能力 `INavLayoutSource`（插件声明导航布局；不实现或空列表=宿主默认；Account/Settings 宿主钉死可见）。页面实现（XAML/VM）仍归宿主，插件只引用 id |
| `LoginFlow.cs` | 登录流程契约：`LoginViewKind`/`LoginViewDescriptor`/`LoginMethodOption`/`LoginAccountInfo` + 可选能力 `ILoginFlow`（登录全流程归插件：协议/铸罐编排/状态机/会话落档、多账号存储与切号；宿主 `ILoginHostServices` 只给隐藏 WebView2 页原子动作与可见兜底窗，铸罐策略/合格判据/重试/缓存、登录证书头与 guard 采集全在插件；宿主只按描述符渲染通用面板并回调动作，账号菜单只读 `Accounts` 与动作回执）。纯数据不含 WinUI 类型 |
| `ResourceFetch.cs` | 资源获取模式契约：`ResourceKind`（Image/Sticker/Cover/PreviewSheet/VideoStream）、`ResourceFetchMode`（HostDirect 默认 / PluginControlled）、`ResourceRequest`/`ResourceResponse`、可选能力 `IResourceService`（插件按资源类型选择直连还是自己 OpenAsync 给流；失败/空回退直连） |
| `IDouyinFeed.cs` | 取数门面接口（近百条成员）+ `ISignIn`（出码/轮询/身份五枚）。媒体请求头也收在这层：`ApplyMediaHeaders(HttpRequestMessage)`（UA/Referer/Cookie 归取数后端填，取回后的解码留开源）；`UseSavedAccountAsync(uid)` 只灌本进程不写账号档 |
| `Models.cs` | 开源视图类型：`VideoCard`/`UserInfo`/`UserProfile`/`CollectFolder`/`PlayletCard`/`MusicCard`/`HotWord`… 全是 sealed record |
| `QualityModels.cs` | 清晰度档位：`VideoQuality(Key,Label,Url,BitRate,Width,Height)` + `VideoQualitySet`。`VideoQuality.OriginalKey = "original"` 是**原画**（原始上传文件）那一档的固定键——它不在 `bit_rate[]` 里，由取数层插在 `Items` 最前 |
| `CommentModels.cs` / `DanmakuModels.cs` / `AiModels.cs` / `LiveChatModels.cs` / `LiveQualityModels.cs` | 各站读侧的契约类型 |
| `McpCapabilities.cs` | MCP 的 25 枚功能能力：id 常量 + `Table`（**界面文案与拒绝话术的唯一出处**，Title/Description/Boundary/Section）。`IsWrite`/`In`/`DefaultCapabilities`/`Normalize`/`ToLegacy` 都在这一个类里。**改 id = 把盘上已有行清零** |
| `McpBoundaries.cs` | MCP 的 4 枚数据边界（local.read / local.write / cloud.read / cloud.write），`Table` 同职责当文案唯一出处 |

## 硬规矩

- **界面侧编译期碰不到任何 `Native*` 报文类型**——界面只引用 `Contracts` + `WinDouYin.Plugin`（插件宿主/空实现），取数后端在独立插件程序集里按 `plugin.json` 运行期加载。
- **契约加一条成员，`WinDouYin.Plugin/StubFeed.cs` 要同步加一条桩**（接口面多宽桩就多厚）；破坏性改动还要把 `DouyinPluginContract.Version` +1，否则旧插件会被硬挂上来。
- 能力/边界的文案不要在 resw 或界面里抄第二份；MCP 设置页与工具拒绝话术读的都是这里的 `Table`。
- 集合类契约属性注意 XAML 消费侧：绑 ItemsSource 的集合在 VM 里灌成 `ObservableCollection<T>`（见主程序 README 陷阱精选）。