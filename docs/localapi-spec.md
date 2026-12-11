# v2rayN 桌面版内嵌 Local API 与 CLI 控制端 · 接口规范 v1

> 本文档描述 v2rayN fork 的自定义扩展：桌面进程内嵌本机 API 服务（v2rayN.LocalApi）+
> 独立命令行控制端（v2rayn-cli），共享协议契约库（v2rayN.CliProtocol）。
> 上游（2dust/v2rayN）不包含这些项目；全部改动为新增项目 + 宿主两处少量接线。

## 0. 概述与架构

```
┌────────────────────────────────┐      loopback TCP      ┌──────────────────┐
│  v2rayN 桌面版（唯一实例）        │ <--------------------> │  v2rayn-cli      │
│  ├─ GUI（原有，行为不变）         │   自定义二进制帧协议      │  独立进程          │
│  ├─ v2rayN.LocalApi（新增，内嵌） │      仅 127.0.0.1       │  status / sub    │
│  │   ├─ TcpListener + token 鉴权 │                        │  node / route    │
│  │   ├─ R1–R3 → ServiceLib 直调  │                        │  sysproxy        │
│  │   └─ R4 → SysProxyChange 事件 │                        │                  │
│  └─ 生命周期随 GUI 启动/退出       │                        └──────────────────┘
└────────────────────────────────┘
```

设计原则：

1. **架构分离**：三个新项目（CliProtocol / LocalApi / cli）自成一体；对现有工程仅在
   宿主启动/退出挂载点各加少量接线，上游合并冲突面最小。
2. **状态一致**：API 与 GUI 共享同一进程内 `ConfigState` 单例，读写同一份内存配置；
   GUI 操作与 API 操作互相可见，刷新联动复用 GUI 既有事件通道。
3. **零新增 NuGet 依赖**：TcpListener / System.Text.Json / Base64Url 均为 BCL。
4. **基版本**：master（8.x，ServiceLib 架构），宿主 v2rayN.Windows (WPF) 与
   v2rayN.Desktop (Avalonia) 对称接线。

## 1. 协议层

- **传输**：`TcpListener` 仅绑定 `127.0.0.1`，端口由系统分配（随机空闲端口）。
- **帧格式**（双向相同）：`[4 字节小端长度][UTF-8 JSON 正文]`；正文上限 1MB。
- **连接模型**：一连接一请求一响应，服务端无连接状态，响应后关闭。
- **协议版本**：请求携带 `v`，不匹配返回 1002（版本门先于 token 校验为有意设计：未授权连接
  可探测版本号，但 loopback + 随机端口下无实际风险）。

请求：

```json
{ "v": 1, "token": "<base64url>", "cmd": "node.select", "params": { "target": "香港-02" } }
```

响应：

```json
{ "ok": true, "code": 0, "msg": "ok", "data": { } }
```

- `msg` 恒为英文 snake_case 机器键；本地化展示由 CLI 负责。
- `token` 服务端以常量时间比较（`CryptographicOperations.FixedTimeEquals`）校验，
  不匹配返回 1001 并断开。
- JSON 序列化统一 `PropertyNamingPolicy = SnakeCaseLower`、
  `PropertyNameCaseInsensitive = true`、`DefaultIgnoreCondition = WhenWritingNull`
  （契约库内置，两端共享）。

## 2. 发现机制

服务端启动时写 `guiConfigs/localapi.json`，退出时删除：

```json
{ "v": 1, "port": 52871, "token": "x9…", "pid": 12345, "started_utc": "2026-…" }
```

CLI 解析顺序：`--config <路径>` 显式指定（终端：缺失即判「GUI 未运行」）→ CLI exe 同目录
`guiConfigs/localapi.json` → 当前工作目录 `guiConfigs/localapi.json` →
`%LOCALAPPDATA%\v2rayN\guiConfigs\localapi.json`（第 4 候选，覆盖安装版 GUI 默认配置目录）。
读到文件后校验 `pid` 进程存活；文件缺失 / PID 已死 / 连接被拒 → 一律判「GUI 未运行」（CLI 退出码 3）。
发现失败时，CLI 在 stderr 列出搜索过的候选路径（`searched:`，不存在者标注 `(missing)`）与下一步操作提示
（`hints:`，如先启动宿主、`--wake`、`--config` 指向别处宿主）；退出码语义不变。
裁剪条件：显式 `--config` 时不输出 `searched:` 列表（仅给两条核对 hints）；已传 `--wake`/`--wake-daemon` 时
发现类 hints 整体省略（即将进入 wake 流程，避免自相矛盾）。

## 3. 命令集（9 个）

### 元命令

| cmd | params | data | 执行层 |
|---|---|---|---|
| `ping` | — | `{api_v, app_version, uptime_sec}` | 线程池 |
| `status` | — | 见下 | 线程池（只读） |

`status` data 示例：

```json
{
  "sys_proxy": "unchanged",
  "active_node": { "index_id": "…", "remarks": "香港-01", "subid": "…" },
  "active_routing": { "id": "…", "remarks": "绕过大陆" },
  "ports": { "socks": 10808 },
  "core": { "type": "Xray", "running": true }
}
```

### R1 订阅

| cmd | params | data | 执行层 |
|---|---|---|---|
| `sub.list` | — | `[{id, remarks, enabled, update_time}]` | 线程池（只读） |
| `sub.update` | `{sub_id?}` 缺省=全部启用订阅；`{use_proxy?}` | `{results: [{sub_id, remarks, ok, node_count, before_count, msg}]}` | **工作线程直调 + SubUpdateGate**（见 §5） |

`sub.update` 为长操作：响应在全部订阅更新完成后返回（数秒～尽力而为上限 120s（订阅回调粒度；下载阶段不可取消，依赖 HTTP 层自身超时））。
完成后经 UI 线程发布 `ProfilesViewModel.ReloadRequested` 联动 GUI 列表刷新。
**断开 ≠ 取消**：CLI 断开后服务端继续执行完毕，结果丢弃，GUI 刷新照常。
已知局限：results 行的 sub_id 由 remarks 匹配回填，两个订阅同名时计数可能串行（个人配置罕见，v2 计划改用更新时间对齐）。

### R2 节点

| cmd | params | data | 执行层 |
|---|---|---|---|
| `node.list` | `{sub_id?}`, `{filter?}` | `[{index_id, remarks, config_type, address, port, subid, sub_remarks, current}]` | 线程池（只读） |
| `node.select` | `{target}`（indexId 或 remarks） | `{index_id, remarks, changed}` | 工作线程 + 主 Gate；完成后 UI 线程发布 Reload + `RefreshServersBiz()` |

`target` 解析规则：indexId 精确 → remarks 精确（多条同名即 3002）→ remarks 唯一子串。
目标即当前节点 → `changed:false` 直接返回，**不触发内核重载**（有意优化，与托盘重复点击不同）。

### R3 路由

| cmd | params | data | 执行层 |
|---|---|---|---|
| `route.list` | — | `[{id, remarks, is_active, rule_num, enabled}]` | 线程池（只读） |
| `route.set` | `{target}` 同上解析规则 | `{id, remarks, changed}` | 工作线程 + 主 Gate；完成后 UI 线程 `RefreshRoutingsMenu()`（托盘勾选联动，其内部触发与 GUI 相同的重载链） |

### R4 系统代理

| cmd | params | data | 执行层 |
|---|---|---|---|
| `sysproxy.set` | `{type: "clear"|"auto"|"unchanged"|"pac"}` | `{type, changed}` | 发布 `AppEvents.SysProxyChangeRequested`（与托盘菜单同一事件、同一处理链）→ 轮询 VM 状态回显确认 |

字符串 ↔ 枚举映射：`clear → ForcedClear`、`auto → ForcedChange`、
`unchanged → Unchanged`、`pac → Pac`。
请求态与当前态相同 → `changed:false` 直接返回（与 GUI 早退语义一致）。
回显确认超时（默认 5s）→ 3004。

## 4. 错误码

| code | msg 键 | 语义 | CLI 退出码 |
|---|---|---|---|
| 0 | `ok` | 成功 | 0 |
| 1001 | `unauthorized` | token 不符 | 1 |
| 1002 | `version_unsupported` | 协议版本不匹配 | 1 |
| 1003 | `malformed_request` | JSON/帧/参数非法 | 2 |
| 1004 | `busy` | 主 Gate 排队超时（默认 15s） | 4 |
| 2001 | `gui_not_ready` | 配置未初始化 / 退出中 | 3 |
| 2002 | `update_in_progress` | 订阅更新已在进行中 | 1 |
| 3000 | `unknown_command` | 未知命令 | 2 |
| 3001 | `target_not_found` | 节点/路由/订阅不存在 | 5 |
| 3002 | `target_ambiguous` | remarks 多义 | 5 |
| 3003 | `sub_update_failed` | 订阅拉取失败（详情在 data.results 逐条） | 1 |
| 3004 | `sysproxy_apply_timeout` | 系统代理状态回显超时 | 1 |
| 5000 | `internal_error` | 服务端未预期异常 | 1 |

连接级失败（拒绝/复位/发现文件缺失/PID 死亡）不产生协议错误码，CLI 直接判
「GUI 未运行」（退出码 3）。

## 5. 执行模型与并发

**协议语义**：所有命令同步请求-响应。CLI 阻塞等待最终响应；服务端按内部时长分三档：

| 档位 | 命令 | 响应耗时 |
|---|---|---|
| 快 | `ping` / `status` / `*.list` | 毫秒级 |
| 短等 | `sysproxy.set` / `node.select` / `route.set` | <1s（状态确认后返回） |
| 长操作 | `sub.update` | 数秒～尽力而为上限 120s（订阅回调粒度，见 §3） |

**并发表**（任一命令执行期间，其他连接的读命令照常响应）：

| 类别 | 执行位置 | 串行化 | 超时 |
|---|---|---|---|
| 只读（ping/status/*.list） | 线程池 | 无（SQLite 异步 + ConfigState 内建锁） | 读帧 5s |
| 快写（node.select / route.set） | 线程池 + UI 线程刷新联动 | **主 Gate**（SemaphoreSlim 1,1，排队上限 15s） | 15s → 1004 |
| `sub.update` | 线程池直调 | **SubUpdateGate**（独立单槽，进行中再请求 → 立即 2002） | 尽力而为上限 120s（订阅回调粒度） |
| `sysproxy.set` | 事件通道（订阅方自带 ObserveOn UI 线程） | 不经 Gate | 回显确认 5s |

两把锁的理由：`sub.update` 若持主 Gate 120s 会饿死快写命令（比 GUI 更严格——GUI 里
订阅更新与切节点本就并发）；故拆分为互不相干的两把锁，`sub.update` 与 GUI 自动更新
定时器的并发行为与现状完全一致。

**UI 线程策略**：核心写操作（`SetDefaultServerIndex` / `SetDefaultRouting` /
`SubscriptionHandler.UpdateProcess`）为 UI 无关的 Handler 层调用（官方 WebAPI 在无 UI
进程内调用同一批 Handler，`TaskManager` 亦在定时器线程调用），在工作线程直调；
凡触碰 ViewModel Reactive 属性的刷新调用（`RefreshServersBiz` / `RefreshRoutingsMenu` /
事件 Publish）一律经宿主提供的 UI 线程投递委托（WPF Dispatcher / Avalonia Dispatcher）
+ `TaskCompletionSource` 回传，避免跨线程绑定异常。

## 6. R1–R4 → ServiceLib 映射（源码已核实）

| 需求 | 调用链 |
|---|---|
| R1 | `SubscriptionHandler(config, blProxy, progressCallback).UpdateProcess(subId)` → `ProfilesViewModel.ReloadRequested.Publish()`（经 UI 线程） |
| R2 | `ConfigTextHandler.SetDefaultServerIndex(indexId)`（0=成功）→ Reload + `StatusBarViewModel.Instance.RefreshServersBiz()` |
| R3 | `ConfigDbHandler.SetDefaultRouting(item)`（0=成功）→ UI 线程 `RefreshRoutingsMenu()`（内部 SelectedRouting 变更触发 GUI 原生链） |
| R4 | `AppEvents.SysProxyChangeRequested.Publish(type)` → `StatusBarViewModel.SetListenerType`（改配置 → `SysProxyHandler.UpdateSysProxy` → 托盘四布尔 → SaveConfig）→ 轮询 `Bl*` 布尔回显 |
| 查询 | `ConfigState` / `ConfigDbQuery.SubItems\|ProfileModels\|RoutingItems` / `AppManager.GetLocalPort` / `ConfigTextHandler.GetDefaultServer` |

GUI 未运行时 CLI 行为：连接失败 → 明确报错 + 退出码 3（见 §4）。
GUI 退出时在途请求：宿主 OnExit 先 `LocalApiHost.Stop()`（停 accept、删除发现文件），
随后进程退出，CLI 侧表现为连接关闭 → 判 GUI 未运行。

## 7. CLI 规格（v2rayn-cli）

```
v2rayn-cli ping
v2rayn-cli status
v2rayn-cli sub list
v2rayn-cli sub update [--id <subId>] [--proxy]
v2rayn-cli node list [--sub <subId>] [--filter <关键字>]
v2rayn-cli node select <indexId|remarks>
v2rayn-cli route list
v2rayn-cli route set <id|remarks>
v2rayn-cli sysproxy set clear|auto|unchanged|pac
通用选项：--json（原始响应 JSON）、--config <发现文件路径>、--timeout <秒>
退出码：0 成功 / 1 错误 / 2 用法错误 / 3 GUI 未运行 / 4 超时 / 5 目标不存在或多义
```

CLI 仅引用 v2rayN.CliProtocol（参数解析 + TcpClient + 输出格式化），
**不引用 ServiceLib**。人类可读输出 + `--json` 机器输出。

## 8. 宿主接线与侵入面（全部改动清单）

新增项目：

```
v2rayN/v2rayN.CliProtocol/    协议契约：信封、帧读写、错误码、命令名常量
v2rayN/v2rayN.LocalApi/       API 服务：TcpListener、鉴权、命令分发、Gate
v2rayN/v2rayn-cli/            控制台控制端
```

既有工程改动（全部追加式）：

1. `v2rayN.sln`：+3 个项目行
2. `v2rayN.Windows/v2rayN.Windows.csproj`：+1 个 ProjectReference
3. `v2rayN.Windows/App.xaml.cs`：OnStartup 尾部 +Start、OnExit 的进程强杀之前 +Stop、
   一个 UI 线程投递辅助（约 15 行）
4. `v2rayN.Desktop`：对称同样改动（Program.cs / App.axaml.cs）

## 9. 安全

- API 仅监听 loopback；每次启动生成 32 字节随机 token（Base64Url）。
- token 落盘 `guiConfigs/localapi.json`（用户目录继承 ACL，限当前用户读取），
  CLI 读取后随请求携带；服务端常量时间比较。
- 帧长度上限 1MB + 读帧 5s 超时，防恶意/泄漏连接。
- 本机同用户其他进程理论上可读取 token 文件（loopback TCP 不区分用户），
  单用户个人机场景可接受；如需 OS 级用户隔离，后续可平移 Named Pipe
  （协议层不变，仅传输流替换，预留项）。

## 10. v1 边界（明确不做）

节点增删改、配置编辑、TUN 控制、服务端事件推送、批量脚本原语、多语言消息下发、
远程访问/WebUI。协议 `v` 字段与表驱动分发已为 v2 扩展留位。
另：响应写出暂无超时（loopback + token 前置下风险可控），v2 与读超时对齐。

## 11. 构建与联调

```powershell
# 构建（用户目录 SDK 10.0.405；系统 SDK 10.0.100 有 WPF CS0012 已知 bug）
$env:DOTNET_MULTILEVEL_LOOKUP="0"
& "$env:USERPROFILE\.dotnet\dotnet.exe" build E:\repos\v2rayN\v2rayN\v2rayN.sln

# 联调：运行开发版 GUI（exe 目录自带独立 guiConfigs，不触碰 C:\bin\v2rayN 现役数据）
# GUI 启动后 guiConfigs/localapi.json 出现即可用 CLI 操作
```

开发版 GUI 的数据目录 = 其 exe 所在目录的 guiConfigs，与现役 6.55 安装（C:\bin\v2rayN）
天然隔离；正式替换现役安装前必须备份 guiConfigs（8.x 会升级 SQLite schema，
6.55 可能无法回读）。

## 12. CLI fork 能力扩展（v2 批次，见 cli-fork-spec.md）

v2 批次新增 7 个命令（probe.list / probe.add / probe.remove / probe.test /
auto.show / auto.set / auto.run）与错误码 2003 `auto_run_in_progress`，
围绕连通性探测与「订阅更新 → 自动切换可用节点」编排。
契约细节、fork 配置文件（guiConfigs/cliauto.json）、AutoRunGate 并发语义、
架构边界与迭代验收规则统一维护在 **docs/cli-fork-spec.md**，本文不再重复。
