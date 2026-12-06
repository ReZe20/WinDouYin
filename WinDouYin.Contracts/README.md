# WinDouYin.Contracts —— 开源契约层

裸 `net10.0`，界面与取数层之间唯一的编译期接缝。**按半开源架构，契约工程必须住公开仓、主仓反向消费**（反过来会成环）；报文 DTO 留闭源，这里只有开源视图类型。

| 文件 | 内容 |
| --- | --- |
| `Douyin.cs` | 定位器：`Douyin.Attach(...)` 启动挂一次，全工程只认 `Douyin.Feed`；没挂上直接抛，不静默给假数据。挂载动作本身在取数侧的 `DouyinBoot.Attach()`（Real 挂真门面、Stub 挂桩） |
| `IDouyinFeed.cs` | 取数门面接口（近百条成员）+ `ISignIn`（出码/轮询/身份五枚）。媒体请求头也收在这层：`ApplyMediaHeaders(HttpRequestMessage)`（UA/Referer/Cookie 归闭源填，取回后的解码留开源）；`UseSavedAccountAsync(uid)` 只灌本进程不写账号档 |
| `Models.cs` | 开源视图类型：`VideoCard`/`UserInfo`/`UserProfile`/`CollectFolder`/`PlayletCard`/`MusicCard`/`HotWord`… 全是 sealed record |
| `QualityModels.cs` | 清晰度档位：`VideoQuality(Key,Label,Url,BitRate,Width,Height)` + `VideoQualitySet`。`VideoQuality.OriginalKey = "original"` 是**原画**（原始上传文件）那一档的固定键——它不在 `bit_rate[]` 里，由取数层插在 `Items` 最前 |
| `CommentModels.cs` / `DanmakuModels.cs` / `AiModels.cs` / `LiveChatModels.cs` / `LiveQualityModels.cs` | 各站读侧的契约类型 |
| `McpCapabilities.cs` | MCP 的 25 枚功能能力：id 常量 + `Table`（**界面文案与拒绝话术的唯一出处**，Title/Description/Boundary/Section）。`IsWrite`/`In`/`DefaultCapabilities`/`Normalize`/`ToLegacy` 都在这一个类里。**改 id = 把盘上已有行清零** |
| `McpBoundaries.cs` | MCP 的 4 枚数据边界（local.read / local.write / cloud.read / cloud.write），`Table` 同职责当文案唯一出处 |

## 硬规矩

- **界面侧编译期碰不到任何 `Native*` 报文类型**——这是"公开仓没有闭源工程也能独立构建"的机器可验证断言：开源那半偷用闭源类型，Stub 档构建当场编不过。
- **契约加一条成员，`WinDouYin.Douyin/StubFeed.cs` 要同步加一条桩**（接口面多宽桩就多厚），否则公开仓构建断。
- 能力/边界的文案不要在 resw 或界面里抄第二份；MCP 设置页与工具拒绝话术读的都是这里的 `Table`。
- 集合类契约属性注意 XAML 消费侧：绑 ItemsSource 的集合在 VM 里灌成 `ObservableCollection<T>`（见主程序 README 陷阱精选）。