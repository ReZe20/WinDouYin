# WinDouYin.Core —— 跨平台基础件

裸 `net10.0`、不沾 WinRT 的共享小件，Windows 主程序、Uno 头、闭源取数层、MCP 都引用它。按半开源的划法，这些是"不碰抖音服务器"的开源半：本地账本、日志、编解码辅助。

| 文件 | 职责 |
| --- | --- |
| `UsageStore.cs` | 本机使用账本（本人主页热力图的数据源），见下 |
| `ImRecallStore.cs` | 私信撤回原文的本机留档：服务端一撤回正文就换成 `Recall Content Hided`，推送/历史都拿不回原文，能展开看全靠这份先留的账。按账号键分本、每条 AES-256-GCM 封装（AAD 绑账号+server id）、只留最近 N 条 |
| `ImRecentStickerStore.cs` | 表情包「最近」格的本机账本：官方 `recent/sticker/record` 写进去却永远读不回（四轮实测定案），所以点发送那一下就本地记，不等服务端回执。明文（只有 id/名字/图址/时间，无身份材料） |
| `ImStickerNameStore.cs` | 收藏表情包的自定义名称（本机覆写）：服务端没有改名口、571/596 枚连 display_name 都是空。**只覆写显示，不动消息正文**——私下的命名不会随消息发给对方；记账带图址，按名字搜不依赖收藏缓存 |
| `ImImageCrypto.cs` | 私信图片解密：type=27 的图址取回的是 AES-256-GCM 密文（`nonce 12B ‖ 密文 ‖ tag 16B`），钥匙取正文 `resource_url.skey`（64 位 hex）。与官网 worker 逐字同口径，解出与原图逐字节一致。合并转发卡的分片密文也走这里 |
| `JsonText.cs` | `Quote(string)`：裸串安全拼进 JSON/JS 字面量，走 `JsonEncodedText` 无反射（替掉 AOT 下不可用的 `JsonSerializer.Serialize(string)`） |
| `MfLog.cs` | 运行期关键节点日志 → `%LOCALAPPDATA%\WinDouYin\mf.log`，每次运行从头覆盖。**要先 `Open()` 才有 writer**（`Write` 是 `_writer?.WriteLine`，没 Open 静默丢——Uno 替身曾因此整段日志失踪）。public 是刻意的：闭源那半也调它，两份副本会抢同一个文件 |
| `Memory/` | 进程内内存治理核心，纯托管、无 UI 依赖：`MemoryZone` 分区记账、`MemoryBudget` 三档预算、`IMemoryReclaimer`（+`DelegateReclaimer`）回收接口、`MemoryGovernor` 水位/后台回收/同步直收/PSI 滑窗、`MemorySnapshot.ToLogLine()`。回归见 `tools/MemGovernorCheck` |

## 内存治理的口径（动 `Memory/` 前必读）

- `Charge/Release` 走 `Interlocked`，**必须同步**；只有后台回收可异步，同步直收（direct reclaim）要有字节与时间上限。UI 亲和的回收者只投递、不等待，避免后台线程卡住 UI。
- 水位看**真实进程占用**：宿主每 2 秒 `ReportProcess(PrivateMemorySize64)`，没有读数（探针、启动头两秒）才退回分区账本。`cacheTarget = clamp(总预算 − 预留 − anon, 下限, 上限)`，anon 涨则缓存让位。
- 回收顺序按重建成本而非大小：解码位图 → 编码字节 → 表情/封面 → 块缓存（有地板）→ 页面实例 → 候场管线；每个回收者自带 `FloorBytes`。目标不可达时要退避认账，不能重试更狠。
- 完整实测与取舍见 [HANDOVER.md §71–§75](../HANDOVER.md)。

## 账号键与加密口径（三个账本共用）

- **账号键** = uid 的 SHA-256 前 16 位十六进制；文件名 `*.<账号键>.json` 不摊账号 ID，文件内 `account` 字段与文件名对不上就不认（防两个号对调）。换号/退出 `SetAccount` 切本子，旧本子先落盘。
- **使用账本**（`usage.<账号键>.json`）：日期键明文、**只有每天秒数是密文**。AES-256-GCM，钥匙 `HKDF-SHA256(IKM=应用胡椒, salt=账号键, info="day|yyyy-MM-dd")` 现推不落盘，AAD = `"v3|账号键|日期"`——换日期/换账号/翻一个 bit 全解不开。坏条目只丢那一条并置 `RecordRejected`，不整本重来。
- 防篡改强度是**挡随手改**：胡椒在程序里、算法公开，不接云盘、不做服务端、不跨机器。旧 v2 的 DPAPI `.dat` 没迁移没删，留在盘上不动。

## 使用账本的口径（改热力图前必读）

- 计的是**每日实际播放时长**（不是观看条数）：主播放器 Playing 或图文 BGM Playing 算在场；暂停/缓冲/幕外候场不计；倍速按实际耗时；小窗接管时由小窗记，避免两边重复。
- 未登录不记账；不做历史回填（服务端历史没有单条时长）。
- 界面形态（本人主页独立卡）：格子固定 16×16+4 间距不缩放、右端=今天且不画未来、列数由面板实测宽度给、整条带右对齐、年份行常亮。布局禁令：**Viewbox+ItemsRepeater 同树必崩**（别再试）、`UniformGridLayout` 朝向照 StackLayout 读（Vertical=一列放满，配列优先数据）——详见主程序 README 的陷阱精选。