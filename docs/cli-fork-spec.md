# v2rayN CLI fork 建设规范

> 本文档是 CLI fork 分支的规范性文件：分支定位、设计原则、架构边界（据分支实态盘点）、
> CLI 能力契约、配置与并发规范、迭代流程与验收清单。后续所有迭代设计以本文为准。
> 协议基线（帧格式/鉴权/发现机制/既有 9 命令）以 localapi-spec.md 为准，本文不重复。

## 1. 分支定位

- 本 fork 围绕 **CLI 能力建设**：把 v2rayN 变成可脚本化、可定时驱动的代理控制面
  （连通性探测、自动更新订阅、自动切换可用节点）。
- v3 起补充 **无人值守 daemon**：系统重启后用户未登录的窗口期，由无头 daemon 接管
  同一份 guiConfigs 保障代理与 Local API 存活；用户登录后计划任务执行 handoff
  （daemon 干净退出 → 同份数据拉起 GUI），见 §11。
- GUI 交互保持上游原样；不为 fork 功能新增 GUI 界面（v2 再评估）。
- 上游可持续合并：主项目 diff 恒为零；fork 资产 = 自有项目 + 自有脚本文档 + 已登记宿主接线。
- fork 自带交付管线（`scripts/package-windows-portable.ps1`，产出含 `v2rayn-cli.exe`
  与 `v2rayN.Daemon.exe` 的便携 ZIP），属 fork 资产，随迭代同步维护。

## 2. 设计原则（硬规则，每次迭代评审逐条检查）

| # | 规则 |
|---|---|
| R1 | **主项目零侵入**：ServiceLib 及其余上游项目不新增、不修改任何代码。宿主（Windows/Desktop）仅保留 §3.2 已登记接线，冻结不扩大；sln 仅追加 fork 项目行 |
| R1.1 | **构建零侵入**：禁止修改上游项目内部（csproj 属性、编译开关、内置脚本）；fork 交付通过自有打包脚本（§3.1）发布宿主 + AmazTool + v2rayn-cli + v2rayN.Daemon |
| R2 | **只复用 public API**：ServiceLib 的 Handler / Manager / Service / Query 公开接口可直接调用；不得用反射或改可见性的方式触达 internal 能力 |
| R3 | **缺口下沉 fork 层**：主项目"差一点功能"时，在 v2rayN.LocalApi 内自实现（如任意 URL 探测、fork 配置存储），禁止顺手修改 ServiceLib |
| R4 | **复用优先，不平行实现**：延迟测试用 `SpeedtestService.RunLoop(Realping)`、节点切换用 `WriteHandlers.NodeSelectAsync`、订阅更新用 `SubUpdateAsync`、代理 HTTP 客户端用 `HttpClientHelper`；禁止重写同类逻辑 |
| R5 | **协议只增不改**：命令名、错误码、data 字段只追加；废弃字段标注不删除；协议 `v` 字段升级需 CLI 与服务端同步评审 |
| R6 | **fork 数据自持**：fork 新增配置一律落自有文件（`guiConfigs/cliauto.json`），不向 ServiceLib Config 模型加任何字段 |
| R7 | **spec 先行**：每个新能力必须先有本文 §4 契约段落与可测设计，再动手实现 |
| R8 | **边界以分支实态为准**：架构边界随分支实际内容维护（§3），新迭代引入 fork 资产或接线变化必须同步更新 §3 并过验收清单 |

### 2.1 能力取向

- **连通性优先于速度**：fork 在意的是"节点是否可达、延迟多少"，不使用带宽测速
  （`ESpeedActionType.Speedtest / Mixedtest / UdpTest` 不在 fork 使用范围内）。
- 延迟数据 100% 来自既有 Realping 索引管线（`SpeedtestService` → `ProfileExManager`），
  fork 不新增任何测速/测延迟实现；唯一新增的探测是 probe 目标 URL 连通性检测（需求本体）。

## 3. 架构边界（依据分支实态盘点，基点 commit 2d1283b6）

### 3.1 fork 自有资产（自由迭代区）

| 类别 | 内容 |
|---|---|
| 协议契约 | `v2rayN/v2rayN.CliProtocol/`（帧/信封/命令/错误码/模型/发现文件模型/宿主存活判定；v4 起 +PathEntry/+ScheduleSpec 纯函数） |
| API 服务 | `v2rayN/v2rayN.LocalApi/`（TcpListener/鉴权/分发/Gate/写命令/目标解析/daemon 停机处理） |
| CLI 控制端 | `v2rayN/v2rayn-cli/`（API 命令 + daemon enable/disable/status/handoff + --wake + path add/show + auto schedule，§4.5/§11） |
| 无人值守 daemon | `v2rayN/v2rayN.Daemon/`（无头宿主：引导/互斥/优雅停机/auto-run 自调，§11） |
| 测试 | `v2rayN/v2rayN.LocalApi.Tests/` |
| 文档 | `docs/localapi-spec.md`、`docs/cli-fork-spec.md` |
| 交付管线 | `scripts/package-windows-portable.ps1`（发布 WPF 宿主 + AmazTool + v2rayn-cli + v2rayN.Daemon 便携 ZIP） |
| 运行时数据 | `guiConfigs/localapi.json`（发现文件，生命周期随宿主 GUI/daemon）、`guiConfigs/cliauto.json`（probe/auto 配置）、`guiConfigs/daemon.lock`（daemon 引导独占锁，M4） |

### 3.2 已登记宿主接线（冻结清单，只维护不扩大）

来自 commit 2d1283b6，见 localapi-spec §8；上游合并时为已知冲突面：

| 文件 | 改动 |
|---|---|
| `v2rayN/v2rayN.sln` | +fork 项目行（v1 +3，v2 +1 测试项目，v3 +1 Daemon） |
| `v2rayN/v2rayN.Windows/v2rayN.Windows.csproj` | +1 ProjectReference（LocalApi） |
| `v2rayN/v2rayN.Windows/App.xaml.cs` | OnStartup 尾部 +Start / OnExit +Stop / `RunLocalApiOnUi` 投递辅助（约 29 行） |
| `v2rayN/v2rayN.Desktop/v2rayN.Desktop.csproj` | +1 ProjectReference（LocalApi） |
| `v2rayN/v2rayN.Desktop/App.axaml.cs` | 对称接线（约 39 行） |
| `.gitignore` | 末尾 `.v2rayn-windows-build/`、`dist/` 两行 |

v3 批次不触碰上述宿主接线；v2rayN.Daemon 是独立进程，不向 Windows/Desktop 注入任何代码。

### 3.3 主项目（恒零 diff 区）

ServiceLib、AmazTool 及其余全部上游项目：不改、不加、不删（R1）。
fork 所需的全部能力经由其 public API 复用（R2/R3/R4）。

### 3.4 本地构建产物（不入库）

`.v2rayn-windows-build/`（内核与 geo 缓存、便携暂存目录）、`dist/`（ZIP 产物）：
仅本地存在，登记进 `.gitignore`（§3.2），不纳入版本控制与架构边界。

### 3.5 项目依赖与职责

| 项目 | 职责 | 依赖白名单 |
|---|---|---|
| v2rayN.CliProtocol | 协议契约：命令/错误码/模型/帧读写/宿主存活纯判定 | 无（BCL only） |
| v2rayN.LocalApi | 服务端命令处理、流程编排、fork 配置存储、daemon 停机处理 | ServiceLib（仅 public）、CliProtocol |
| v2rayn-cli | 参数解析、人类可读输出、退出码、daemon 生命周期命令、本机编排命令（path/auto schedule） | CliProtocol（禁止引用 ServiceLib） |
| v2rayN.Daemon | 无头宿主：ServiceLib 引导、单实例互斥、优雅停机、auto-run 自调 | ServiceLib（仅 public）、LocalApi、CliProtocol |
| v2rayN.LocalApi.Tests | fork 单元测试 | LocalApi、CliProtocol |

**新能力落点决策**：
1. 可表达为离线纯函数（排序/过滤/解析/互斥判定）→ LocalApi 或 CliProtocol 静态类，必须单测
2. 需要进程内状态或 GUI 刷动 → LocalApi handler（经 Gate 串行化 + OnUiThreadAsync 刷新）
3. 仅解析/展示/系统编排（计划任务、进程启停）→ CLI 层或 Daemon 层

## 4. CLI 能力契约 v2（9 基础 + 7 新增 + 1 daemon = 17 命令）

### 4.1 命令总表

| cmd | params | data | 执行层 |
|---|---|---|---|
| probe.list | — | `{targets:[{id,remarks,url,timeout_ms,is_default}]}` | 线程池（只读 fork 配置） |
| probe.add | `{url, remarks?, timeout_ms?, set_default?}` | `{id, remarks, url, is_default}` | fork 配置写（进程内锁） |
| probe.remove | `{target}`（id/remarks，3001/3002 语义） | `{id, remarks, removed}` | fork 配置写 |
| probe.test | `{target_id?}` 或 `{url?}` | `{ok, url, delay_ms, http_status, checked_at, error?}` | 线程池，经当前代理 |
| auto.show | — | `{default_target_id, top_count, prefer_filters, update_sub_first, use_proxy_for_update}` | 线程池（只读） |
| auto.set | `{default_target_id?, top_count?, prefer_add?/prefer_remove?, update_sub_first?, use_proxy_for_update?}` | 同 auto.show | fork 配置写 |
| auto.run | `{sub_id?, target_id?, url?, top?, prefers?, update?, use_proxy?, dry_run?}` | 见 §4.3 | **AutoRunGate 单槽** |
| daemon.stop | — | `{accepted: bool}` | daemon 注册的 shutdown 回调；GUI 宿主未注册 → 失败码 5000 + msg `not_supported` |

`status` 的 data 自 v3 起追加 `host` 字段：`"gui" | "daemon"`（取值来自宿主注册的
环境标识 `LocalApiOptions.HostKind`，R5 只增不改）。

### 4.2 probe 语义

- **连通性判定**：请求经当前代理发出，收到 HTTP 响应且状态码 200–399 即判通；
  超时 / 连接失败 / 其他状态码判不通。目标 URL 建议用 generate_204 类轻量地址。
- `probe.test` 显式 `url` 优先于 `target_id`，再退默认目标；三者皆无 → 1003。
- 探测实现位于 LocalApi（复用 `HttpClientHelper.CreateProxySocketsHttpHandler` +
  Stopwatch 计时），不改 ServiceLib。

### 4.3 auto.run 编排（固定 5 步）

1. 可选订阅更新（复用 `SubUpdateAsync`；失败不中断，记录 `sub_update.ok=false` 继续——旧节点列表仍可测）
2. 当前节点 probe 终检 → 通则直接返回 `switched:false`（不折腾）
3. Realping 批量测延迟（复用 `SpeedtestService.RunLoop(Realping)`，临时核心，不影响当前连接）
4. Planner 选候选：排除 Custom/当前节点 → 延迟升序 → 偏好关键字（remarks 匹配 `prefer_filters`）加权置前 → 截 top N
5. 逐个 `NodeSelectAsync` + probe 续检 → 通过即停；全部失败切回原节点，`switched:false`

响应 data：`{ok, switched, sub_update, current_probe, realping:{tested,reachable}, candidates:[{index_id,remarks,delay_ms,prefer}...], verified?, from_node?}`
协议层恒 `ok:true`（流程完成）；业务结果看 `switched` / `current_probe.ok`。

### 4.4 退出码（CLI）

沿用 localapi-spec §4 映射，新增：

| code | msg | 语义 | CLI 退出码 |
|---|---|---|---|
| 2003 | `auto_run_in_progress` | auto.run 单槽占用中 | 4 |
| 5000 | `not_supported` | daemon.stop 打在 GUI 宿主上（未注册停机回调） | 1 |

业务语义：`probe.test` 不通 → 退出码 1；`auto.run` 成功切换或当前节点本来就通 → 0；全部候选终验失败 → 1；
`daemon.stop` 打在 GUI 宿主上 → 1（打在 daemon 上 → 0）。

CLI 对已知失败（宿主未运行、超时、已知业务错误码、本地命令失败等）在 stderr 追加两空格缩进的
`searched:` / `hints:` 行（英文，给出下一步操作，发现路径列表来自 `LocalApiDiscovery.GetCandidatePaths()`）；
退出码语义不变。

### 4.5 CLI 本地命令（不经 LocalApi，v4）

以下命令在 CLI 进程本地执行：不经过帧协议、不需要 GUI/daemon 运行、不进 ServiceLib
（daemon 系列另见 §11）。退出码：成功 0；usage 错误 2；注册/删除/查询失败 1。

| 命令 | 行为 | 硬性要求 |
|---|---|---|
| path add | 把 CLI 所在目录（`Environment.ProcessPath` 的目录）追加进用户级 PATH（HKCU\Environment\Path） | 幂等（大小写不敏感、尾斜杠归一后比较，已存在 → `path: already present` 退出 0）；**保持 REG_EXPAND_SZ**（读原始未展开值、以 ExpandString 写回，禁用 `Environment.SetEnvironmentVariable(…,User)`——降级 REG_SZ——与 `setx`——1024 截断）；写回后广播 `WM_SETTINGCHANGE`（user32 SendMessageTimeout P/Invoke），新开终端即生效；输出 `path: added <目录>` |
| path show | 逐条列出当前用户 PATH（原始未展开值）+ CLI 目录收录状态 | 只读，无副作用 |
| auto schedule enable `--interval <分钟>`（默认 30） | 注册计划任务 `v2rayN-AutoRun`，动作 `"<CLI exe>" auto run` | 间隔合法 5–1440，越界/非整数 → usage 退出 2；经 `powershell.exe -NoProfile` 调 Register-ScheduledTask（schtasks 表达不了重复间隔 + 错过补跑）：触发 `-Once -At (Get-Date) -RepetitionInterval <n>min -RepetitionDuration ([TimeSpan]::MaxValue)`；设置 `-StartWhenAvailable -AllowStartIfOnBatteries -MultipleInstances IgnoreNew -ExecutionTimeLimit 2h`；主体交互登录用户 `-LogonType Interactive`（auto run 依赖 Local API，未登录不跑，错过触发由 StartWhenAvailable 补跑）；已存在同名任务 → 先删后建（enable 即覆盖，输出说明）；路径与参数经单引号转义 + ArgumentList 防注入；输出 `schedule: enabled, every <n> min (task v2rayN-AutoRun)` |
| auto schedule disable | 删除 `v2rayN-AutoRun`（`Unregister-ScheduledTask -Confirm:$false`） | 不存在 → 打印未注册退出 0；**存在性以 Get-ScheduledTask 的返回判断，禁止解析本地化错误文本**（v3 审查 M3 教训） |
| auto schedule status | `v2rayN-AutoRun` 存在性 + 重复间隔 + 任务状态 | 本地查询；逐行可读输出 + `--json`（`{task, registered, state, interval_minutes, interval_raw, execute, arguments}`） |

纯逻辑放 `v2rayN.CliProtocol`（可单测、BCL only）：
`PathEntry`（PATH 条目拆分/归一化/包含判断/追加，%VAR% 原样保留）、
`ScheduleSpec`（任务名/动作参数常量、间隔校验边界、ISO-8601 间隔解析）。
Windows 副作用（注册表写入、WM_SETTINGCHANGE 广播、计划任务注册）只发生在 CLI 进程内，
不进入协议、不进入 ServiceLib（R1/R5 不受影响）。

## 5. fork 配置存储（guiConfigs/cliauto.json）

```json
{
  "targets": [ { "id": "…", "remarks": "默认探测", "url": "https://www.google.com/generate_204", "timeout_ms": 5000 } ],
  "default_target_id": "…",
  "auto_switch": { "top_count": 3, "prefer_filters": [], "update_sub_first": true, "use_proxy_for_update": false }
}
```

默认探测地址 v4 起 Google generate_204（`CliAutoConfigStore.DefaultProbeUrl`）。
加载时做定向迁移：仅当内置目标（`Remarks == 默认探测`）的 `Url` 精确等于旧默认值
`https://www.gstatic.com/generate_204` 时改写为新默认值；用户自建目标一律不动；迁移幂等。

## 5.1 配置模型（LocalApi 内自有模型，不进 ServiceLib）

```csharp
public sealed class CliAutoTarget   { string Id; string Remarks; string Url; int TimeoutMs = 5000; }
public sealed class CliAutoSwitch   { int TopCount = 3; List<string> PreferFilters; bool UpdateSubFirst = true; bool UseProxyForUpdate = false; }
public sealed class CliAutoConfig   { List<CliAutoTarget> Targets; string DefaultTargetId; CliAutoSwitch AutoSwitch; }
```

## 6. 并发规范（三把 Gate）

| Gate | 覆盖命令 | 语义 |
|---|---|---|
| MainGate | node.select / route.set（既有） | 快写串行，排队上限 → 1004 |
| SubUpdateGate | sub.update（既有） | 单槽，占用中 → 2002 |
| AutoRunGate（新增） | auto.run | 单槽，占用中 → 2003；auto.run 内部调用 sub.update / node.select 时按既有 Gate 语义获取 |

## 7. 测试规范

- `v2rayN.LocalApi.Tests`（TUnit，风格同 ServiceLib.Tests）：AutoSwitchPlanner 排序/偏好/过滤、
  probe/auto 参数反序列化、目标解析（3001/3002）、CliAutoConfigStore 读写（临时目录）、
  DaemonStopData/daemon.stop 信封反序列化、DaemonProbes 互斥与孤儿核心纯判定（v3）、
  PathEntry 归一化/包含判断与 ScheduleSpec 间隔校验/ISO 解析（v4）。
- 禁止依赖真实网络、真实订阅、GUI 进程、真实计划任务。

## 8. 迭代流程与验收清单

流程：盘点边界（§3 是否需要更新）→ 提案（改本文 §4 契约）→ CliProtocol → LocalApi handler + 单测 → CLI → spec 定稿。

每个迭代验收：

- [ ] `git diff --name-only <上游基点> -- v2rayN/ServiceLib v2rayN/AmazTool v2rayN/WebAPI v2rayN/v2rayN.Windows v2rayN/v2rayN.Desktop` 为空；宿主改动不超出 §3.2 冻结清单
- [ ] `dotnet build v2rayN.sln` 通过
- [ ] 新增单测通过
- [ ] 本文件 §3/§4 与分支实态一致（新 fork 资产、接线变化已登记）
- [ ] CLI `--json` 输出结构稳定（脚本兼容性）

## 9. 已知局限与 v2 方向

- `SpeedtestService` 为 fork 新实例，与 GUI 手动测速无互斥（极端情况两个临时核心并存）；不为此改 ServiceLib
- probe 目标仅 URL；TCP host:port 类型留 v2（模型已可扩展）
- 探测/切换历史不持久化（脚本可自行采集 `--json` 输出）
- GUI 设置页（探测目标、偏好、开关）留 v2
- 继承 localapi-spec 已知局限：sub.update results 行 sub_id 按 remarks 回填

## 10. 实施记录

- v2 批次（本文件配套实现）：CliProtocol +7 命令/+2003；LocalApi 新增 CliAutoConfigStore /
  ProbeHandlers / AutoSwitchHandlers（含 AutoSwitchPlanner）/ AutoRunGate；CLI +7 命令解析输出；
  新建 v2rayN.LocalApi.Tests；`.gitignore` 登记产物目录；本文件入库。
- v3 批次（§11 配套实现）：CliProtocol +`daemon.stop`/`DaemonStopData`/status.host/CliMsgs.NotSupported/
  DaemonProbes（纯判定）；LocalApi +LocalApiOptions.HostKind/ShutdownRequested、DaemonHandlers、
  Dispatcher +1 case；新建 v2rayN.Daemon（Program/DaemonRuntime/HeadlessWindowDialog）；
  CLI +daemon enable|disable|status|handoff、--wake/--wake-daemon/--wake-timeout、help/退出码表更新；
  测试 +DaemonProtocolTests；sln +Daemon；打包脚本 +Daemon publish/校验/README；本文件 §11/§12 入库。
- v3 修复循环 R1（三方审查 6 major + 2 minor）：F1 Config 改在 InitApp/InitComponents 成功后捕获；
  M1 taskkill/互斥/wake 前按进程名核对（`DaemonProbes.IsKnownHostProcess`，防 PID 复用）；
  M2 handoff GUI exe 校验前置；M3 disable 以 `/Query` 退出码判存在性；M4 `guiConfigs/daemon.lock`
  独占锁（TOCTOU 双重互斥）；M5 `auto prefer add|remove` 糖可达化并消除 CS0162；
  F2 localapi-spec §11/§12 顺序归位；CA1416×4 以 `OperatingSystem.IsWindows()` 守卫消除。
- v4 批次（§4.5 配套实现）：probe 默认目标迁移 Google generate_204（仅内置目标定向迁移，幂等，
  加载即落盘）；CLI +`path add`/`path show`（HKCU\Environment\Path，REG_EXPAND_SZ 保持 +
  WM_SETTINGCHANGE 广播）、+`auto schedule enable|disable|status`（计划任务 `v2rayN-AutoRun`，
  powershell Register-ScheduledTask，间隔 5–1440 默认 30）；CliProtocol +`PathEntry`/`ScheduleSpec`
  纯函数；测试 +PathEntryTests/+ScheduleSpecTests；help 更新；本文件 §3.1/§4.5/§5/§10 更新。
- v4 修复循环 R1（code-review 5 minor 全修）：A `ScheduleSpec` 秒累计器改 long + minutes 超 int
  上限提前拒绝（checked 构建下病态 ISO 串不再抛 OverflowException）；B `path add` 先校验 Path 值
  注册表类型，非 REG_SZ/REG_EXPAND_SZ 拒绝修改、绝不覆盖原值；C `path add/show` 与
  `auto schedule disable/status` 对多余位置参数报 usage 退出 2（与 enable 对齐）；D `status` 无
  重复间隔时打印 `interval: -` 不再输出空白列；E 补 3 个边界测试（空目录追加原样返回、超长数字段
  与两段大秒/分分量拒绝而不抛、`P1DT` 尾随 T 行为锁定）。

## 11. daemon 无人值守闭环（v3）

### 11.0 目标

系统重启后、用户登录前的窗口期里，GUI 无法自启；由无头 daemon（SYSTEM 计划任务拉起）
接管**同一份 guiConfigs**（便携布局：exe 基目录），维持代理核心与 Local API 存活，
`--auto-run` 保证登录前就完成一次自动切换。用户登录后，ONLOGON 计划任务执行
`v2rayn-cli daemon handoff`：daemon 干净退出 → 同份数据拉起 GUI。CLI 不做 Windows Service
（SCM 留 v2），不实现任何 GUI 逻辑（无窗口、无托盘）。

### 11.1 闭环条件 1–6

| # | 条件 | v3 落地 |
|---|---|---|
| 1 | 数据目录同一份 | 便携布局为基线（guiConfigs 在 exe 旁，SYSTEM 与用户会话同路径）；daemon 不设 `V2RAYN_LOCAL_APPLICATION_DATA_V2`，靠 exe 基目录天然共享。installed 布局（%LOCALAPPDATA%）SYSTEM 与用户路径不同，v1 不支持，`--data-dir` 仅实验性预览（设进程工作目录并告警） |
| 2 | handoff 幂等 | 三态（daemon 运行中 / 已崩溃 / 从未启动）全部成功退出 0：运行中 → daemon.stop（或 taskkill 兜底）后拉 GUI；崩溃/未启动 → 直接拉 GUI；host 是 GUI → 原样退出 0。GUI exe 存在性校验放在最前（M2）：缺失即报错退出 1，daemon 保持运行不动，不产生无宿主中间态 |
| 3 | stop 无响应回退 | `daemon.stop` 15s 超时或失败 → 先按进程名核对（`DaemonProbes.IsKnownHostProcess`，M1 防发现文件快照期间 PID 被复用误杀无关进程）→ 确为 v2rayN 宿主才 `taskkill /T /F /PID` → 固定 sleep 2s + 重试发现文件消失（最多 10s）→ 拉起 GUI。互斥/wake 轮询同样按进程名核对 |
| 4 | 孤儿核心清理 | daemon 启动互斥检查发现发现文件 PID 已死时，扫描核心进程名（xray/sing-box）；**仅当进程镜像路径位于宿主 `bin\` 目录内**才按名清理（`DaemonProbes.ShouldKillOrphanCore` 纯判定 + 单测），路径不可证的不杀 |
| 5 | 计划任务 | `schtasks` 显式构造：`v2rayN-Daemon-Boot` = `/RU SYSTEM /SC ONSTART /TR "<daemon exe>" --auto-run`；`v2rayN-Daemon-Handoff` = `/SC ONLOGON /RU <当前用户> /TR "<cli exe>" daemon handoff`（不落密码，交互登录触发）。enable 需管理员（WindowsPrincipal 检查）；disable 幂等（任务不存在不算失败） |
| 6 | ACL | 不特殊处理，列为联调验证项（SYSTEM 写 exe 目录 guiConfigs 的权限，随部署形态验证） |

### 11.2 组件设计

| 组件 | 内容 |
|---|---|
| v2rayN.CliProtocol | `CliCommands.DaemonStop`；`DaemonStopData {Accepted}`；`CliMsgs.NotSupported`；`DaemonProbes`（`LiveHostPresent` 互斥判定 / `ShouldKillOrphanCore` 孤儿核心判定，纯函数可单测） |
| v2rayN.LocalApi | `LocalApiOptions.HostKind`（status.host 回显）+ `ShutdownRequested`（null = GUI 宿主）；`DaemonHandlers.DaemonStopAsync`：回调 null → 5000 `not_supported`，否则 await 回调后 `Success({accepted:true})`；`CommandDispatcher` +1 case |
| v2rayN.Daemon | `Program`（参数/互斥/信号接线）、`DaemonRuntime`（引导链 + 幂等停机 + 孤儿清理 + auto-run 自调）、`DaemonLock`（M4：`guiConfigs/daemon.lock` 以 FileShare.None 独占，引导最前获取、停机最后删除；崩溃残留可被覆盖）、`HeadlessWindowDialog`（3 行适配器，不引用 WebAPI 命名空间） |
| v2rayn-cli | `daemon enable/disable/status/handoff`（本地命令，不走 API）；disable 以 `schtasks /Query` 退出码判存在性、不解析本地化文本（M3）；全局 `--wake` / `--wake-daemon` / `--wake-timeout`；help 与退出码表更新（daemon.stop 对 GUI → 1）；`auto prefer add\|remove <keyword>` 位置式糖在主 switch 可达（M5） |
| 计划任务 | 见 11.1 #5；boot 任务失败重启交给 `schtasks /F` 重建（v1 不做 RestartOnFailure 细化，任务名固定） |
| 打包脚本 | fork 脚本追加 v2rayN.Daemon publish + `v2rayN.Daemon.exe` 产物校验 + README daemon 用法行；不改上游任何打包脚本 |

### 11.3 关键行为定义（引导链与停机）

**daemon 引导链**（顺序固定；任一失败即退出，码 1）：

1. 参数：`--data-dir <目录>`（可选，实验性）/ `--auto-run` / `--help`
2. 引导最前以 `FileShare.None` 独占创建 `guiConfigs/daemon.lock`（内容=pid+时间戳；
   M4 TOCTOU 双重互斥；打开失败 → 打印退出码 3；停机序列最后删除；崩溃残留下次启动
   独占打开成功即覆盖）。随后单实例互斥：`LocalApiDiscovery.FindDiscoveryFile`
   （exe 同级 guiConfigs → cwd → %LOCALAPPDATA%）；发现文件存在且 PID 存活且进程名
   为已知 v2rayN 宿主（M1，防 PID 复用）→ 打印宿主信息（pid/端口/启动时间）退出（码 3）；
   PID 已死或名字不符 → 告警 + 孤儿核心清理（11.1 #4）后接管
3. `AppManager.Instance.InitApp()` 失败 → 退出（码 1）
4. `AppManager.Instance.WindowDialog = new HeadlessWindowDialog()`；`InitComponents()` 失败 → 退出
5. `ConfigDbHandler.InitBuiltinDNS()` / `InitBuiltinRouting()`
6. `ProfileExManager.Instance.Init()`；`CertPemManager.Instance.Init(Config)`
7. `CoreManager.Instance.Init(Config, OnCoreMessage)`
8. 核心启动：`ConfigTextHandler.GetDefaultServer()` → `CoreConfigContextBuilder.BuildAll` →
   `CoreManager.LoadCore(main, pre)`；失败 → 打日志**并继续**（API 仍可用，可远程排障）
9. `SysProxyHandler.UpdateSysProxy(Config, false)` 包 try-catch（无会话环境预期失败，
   日志级别 warning，不阻塞）
10. `TaskManager.Instance.RegUpdateTask(Config, OnTaskMessage)`（订阅定时更新照常）
11. `LocalApiHost.Start(new LocalApiOptions { HostKind = "daemon", ShutdownRequested = … })`；
    绑定失败 → 停机并退出（码 1）
12. `--auto-run`：后台 `Task.Delay(10s)` 后经本机帧协议自连 `127.0.0.1:<port>` 发 `auto.run`
    （token 取自发现文件）；失败只记日志
13. 信号生命周期：`Console.CancelKeyPress`（e.Cancel=true）+ `AppDomain.ProcessExit` →
    触发与 `daemon.stop` 相同的停机序列

**停机序列**（幂等 + `SemaphoreSlim` 加锁，信号重复触发只执行一次）：
`CoreManager.Instance.CoreStop()` → `ConfigTextHandler.SaveConfig()` →
`ProfileExManager.Instance.SaveTo()` → `LocalApiHost.Stop()` → `Environment.Exit(0)`。
ProcessExit 安全网只做清理，不二次 `Environment.Exit`。

**daemon.stop 响应顺序保证**：停机回调只发信号——`OnShutdownRequestedAsync` 立即返回，
由后台任务延迟 1.2s 再执行停机序列，确保响应帧先写回客户端、进程后退出。

**--wake 语义**（CLI 全局选项，发现失败时生效）：`--wake` = 启动 CLI 同目录 `v2rayN.exe`
并等就绪（发现文件出现 + TCP ping 成功，500ms 轮询，上限 60s，`--wake-timeout` 可调）；
`--wake-daemon` = 启动 `v2rayN.Daemon.exe`；无对应 exe → 报错退出码 3；互斥（同时给出 → usage）。

## 12. v3 验收清单

- [ ] `docs/cli-fork-spec.md` §1/§3/§4/§11/§12 与实现一致
- [ ] CliProtocol：`daemon.stop` 常量 + `DaemonStopData` + status.host（纯追加，R5）
- [ ] LocalApi：DaemonHandlers + Dispatcher case + `LocalApiOptions` 追加（既有行为不变）
- [ ] v2rayN.Daemon 项目：引导链完整、单实例互斥、优雅停机幂等（信号重复只执行一次）
- [ ] CLI：daemon enable/disable/status/handoff + `--wake`/`--wake-daemon` + help/退出码表
- [ ] 打包脚本含 Daemon publish + `v2rayN.Daemon.exe` 产物校验 + README 说明
- [ ] 构建 0 错误（新警告需说明理由）；测试全通过
- [ ] 边界 diff 为空：`git diff --name-only 2d1283b6 -- v2rayN/ServiceLib v2rayN/AmazTool v2rayN/WebAPI v2rayN/v2rayN.Windows v2rayN/v2rayN.Desktop`
- [ ] 闭环条件 1–6（§11.1）逐条可追溯到实现与文档
- [ ] 联调验证项（不入 CI）：闭环 6 ACL（SYSTEM 写 exe 目录 guiConfigs）、真实重启 handoff 全链路
