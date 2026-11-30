# TaskOrchestration

团队共享的 **Agent 软件开发任务编排平台**。使用者在网页选择项目和分支、发布开发需求，平台通过 **ACP（Agent Client Protocol）** 驱动外部 Agent，在独立工作区中完成任务，并自动完成分配、执行、验证、成果收集与 Git / SVN 受控交付。

- 当前状态：**M0～M6 已全部完成**，可打包部署运行。
- 运行形态：API 与 Runner 双进程 + Vue 前端；SQLite 单库持久化；SignalR 实时同步。
- 设计边界：**不包含用户登录、成员体系、角色与权限控制**，面向可信团队内网部署；仅支持 Windows x64。

---

## 1. 核心功能

| 功能 | 说明 | 页面 |
| --- | --- | --- |
| 项目与仓库配置 | Git / SVN 双类型，仓库地址、默认分支、SVN 分支布局、初始化命令、验证命令、交付设置，带版本号乐观并发 | `/settings/projects` |
| Agent 配置 | Dispatcher（分配）/ Worker（执行）角色，启动命令、能力标签、并发上限、超时覆盖；实际连接探测由 Runner 执行 | `/settings/agents` |
| 运行设置 | 最大并发、分配保留槽位、重试次数、启动/运行/取消超时、工作区保留天数、自动清理开关 | `/settings/runtime` |
| 任务发布 | 项目 + 分支 + 标题 + 需求 + 验收条件 + 附件；校验分支缓存与项目版本，支持幂等重试 | `/tasks/new` |
| 自动编排 | 分配 Agent 选择执行 Agent → 独立工作区 → ACP 执行 → 验证（最多 2 次返工）→ 交付 | `/tasks` |
| 实时进度 | 事件先落库再经 SignalR 推送；断线重连凭 `EventId` 游标补取并去重 | `/tasks/:id` |
| 成果与验证 | 完整变更清单（新增/修改/删除/重命名/复制/二进制/SVN 属性）、只读文本 diff、验证命令与退出码证据 | `/tasks/:id/artifacts/:artifactId` |
| 受控交付 | Git 推送任务分支、SVN 提交；处理 non-fast-forward、out-of-date、冲突与“待核实”状态 | 成果页 |
| 恢复与保留 | 启动对账、租约续期、崩溃清单恢复、残留进程终止、工作区自动清理、SQLite 在线备份 | 自动 |

任务正文限制：标题 200 字、需求与验收条件各 10000 字、补充输入 10000 字、单个附件 20 MiB。

---

## 2. 整体架构

```text
Browser（Vue 3 SPA）
   │ REST + SignalR /hubs/tasks
   ▼
TaskOrchestration.Api ──EF Core──▶ SQLite（WAL）  data/db
   │  持久化工作队列（WorkItem：Dispatch/Execute/Validate/Deliver/QueryBranches/ProbeAgent）
   │  HTTP：claim / heartbeat / events / artifacts / workspaces / reconcile
   ▼
TaskOrchestration.Runner ──ACP（stdio JSON-RPC）──▶ 分配 Agent / 执行 Agent
   ├─ Git / SVN 适配器 ──▶ 任务工作区 data/runner/workspaces
   └─ 初始化 / 验证命令、成果收集 ──▶ 回传 API
```

| 进程 | 职责 | 关键约束 |
| --- | --- | --- |
| `TaskOrchestration.Api` | 配置、任务、状态机、持久化队列、事件推送、静态前端托管、在线备份 CLI | 唯一读写业务数据库的进程；启动时自动应用 EF Core 迁移 |
| `TaskOrchestration.Runner` | 领取工作、启动 ACP Agent、准备仓库与工作区、执行验证与交付、事件补传 | 不创建业务 DbContext，只通过 HTTP 与 API 交互 |
| `web` | 看板、发布、详情、成果、三类系统配置 | 生产构建后由 API 托管，单一访问地址 |

其他约束：

- API 与 Runner 必须指向**同一个本地 `data/` 目录**，且不能放在网络共享盘。
- 任务状态变化、对应事件和下一步 WorkItem 在**同一事务**中提交；队列领取使用条件更新 + `Version` 校验，不依赖进程内锁。
- 子进程通过 **Windows Job Object** 管理整棵进程树；进程退出需要核实，租约过期不代表进程已停止。
- 工作区按 `taskId/generation` 隔离，同一工作区同时只允许一个有效执行者。

---

## 3. 技术栈与已验证版本

| 依赖项 | 版本 / 要求 | 说明 |
| --- | --- | --- |
| 操作系统 | Windows x64 | 依赖 Windows Job Object 管理子进程树 |
| .NET 运行时 / SDK | .NET 10 运行时（构建需 .NET 10 / 11 SDK，实测 `11.0.100` 编译 `net10.0`） | `global.json` 允许滚动兼容更高 SDK |
| Node.js / npm | Node.js `22.12+`（实测 `v24.22.1`） | 仅前端构建及基于 Node 的 ACP Agent 需要 |
| Git CLI | Git for Windows（实测 `2.56.0.windows.2`） | 通过 `PATH` 或 `Repositories__GitExecutable` 配置 |
| SVN CLI | Subversion 1.15+（实测 `.tools/svn/bin/svn.exe` `1.15.0`） | 通过 `PATH` 或 `Repositories__SvnExecutable` 配置 |
| ACP Agent（可选外部） | `@agentclientprotocol/claude-agent-acp` `0.24.0` / Claude CLI `2.1.83` | 运行时可在 Agent 配置页动态增删与探测 |

| 层次 | 选型 |
| --- | --- |
| 后端 | C# / .NET 10，ASP.NET Core 10 Web API + .NET Worker Service |
| 数据访问 | EF Core 10 + `Microsoft.EntityFrameworkCore.Sqlite` 10.0.15 |
| 协议 | AgentClientProtocol 0.1.5 协议模型 + 平台自研 stdio 传输层（双向 JSON-RPC） |
| 实时通信 | ASP.NET Core SignalR（`/hubs/tasks`） |
| 仓库接入 | Git CLI、SVN CLI 双适配器 |
| 前端 | Vue 3.5 + TypeScript 5.9 + Vite 8 + Pinia + Vue Router + Element Plus |

---

## 4. 目录结构

```text
TaskOrchestration/
├─ TaskOrchestration.slnx
├─ Directory.Build.props            # net10.0 / nullable / 警告即错误 / 锁文件
├─ Directory.Packages.props         # 中央包版本管理
├─ global.json
├─ src/
│  ├─ TaskOrchestration.Core/               # 领域契约与抽象，零外部依赖
│  │  ├─ Abstractions/                      # IAgentClient / IProcessHost / IRepositoryAdapter
│  │  └─ Contracts/                         # 状态枚举、ApiRoutes、全部请求响应 DTO、限制常量
│  ├─ TaskOrchestration.Infrastructure/     # 外部适配实现
│  │  ├─ Persistence/                       # 实体、DbContext、EF 迁移、队列、任务/配置/成果/备份服务、编排策略、清理
│  │  ├─ Acp/                               # ACP 客户端、JSON-RPC 连接、工作区文件回调
│  │  ├─ Repositories/                      # Git / SVN 适配器与命令封装
│  │  ├─ Processes/                         # Windows 进程宿主、Job Object、输出截断
│  │  ├─ Workspaces/                        # 工作区管理器
│  │  └─ Artifacts/                         # 成果打包
│  ├─ TaskOrchestration.Api/                # Web 宿主
│  │  ├─ Endpoints/                         # 配置 / 任务 / 附件 / 成果 / Runner 端点
│  │  ├─ Hubs/                              # TaskHub + SignalR 事件通知器
│  │  ├─ BackgroundServices/                # QueueMaintenance：对账、清理、容量采样
│  │  └─ Program.cs                         # 启动装配、迁移、静态托管、backup CLI
│  └─ TaskOrchestration.Runner/             # 执行宿主（Worker）
│     ├─ RunnerService.cs                   # 主循环：领取 / 心跳 / 续租 / 补传 / 对账 / 恢复
│     ├─ *Handler.cs                        # Dispatch / Execute / Validate / Deliver / BranchQuery / ProbeAgent
│     ├─ AcpSessionPump.cs                  # ACP 会话流式事件泵
│     └─ ValidationRunner.cs                # 验证命令执行
├─ tools/TaskOrchestration.ContractGenerator/   # C# 契约 → TypeScript 类型生成与校验
├─ web/                                      # Vue 3 前端（views / components / api / composables / stores）
├─ scripts/                                  # dev / package / backup / restore（PowerShell）
├─ docs/                                     # 设计、任务、验收、ACP、诊断文档 + 7 张页面原型
└─ data/                                     # 运行期数据，首次运行自动创建（已 gitignore）
```

关键源码位置：

| 关注点 | 文件 |
| --- | --- |
| 任务/运行/工作项状态与看板映射、允许动作 | `src/TaskOrchestration.Core/Contracts/States.cs` |
| 全部 HTTP 路由常量 | `src/TaskOrchestration.Core/Contracts/ApiContracts.cs` |
| 编排状态转换与下一步工作生成 | `src/TaskOrchestration.Infrastructure/Persistence/WorkPlanning.cs` |
| 队列领取、心跳、续租、对账、任务号分配 | `src/TaskOrchestration.Infrastructure/Persistence/WorkQueue.cs` |
| 任务创建、输入、取消、重试、交付、继续修改 | `src/TaskOrchestration.Infrastructure/Persistence/TaskService.cs` |
| ACP 会话与事件泵 | `src/TaskOrchestration.Infrastructure/Acp/`、`src/TaskOrchestration.Runner/AcpSessionPump.cs` |
| 执行、验证、交付 Handler | `src/TaskOrchestration.Runner/ExecuteHandler.cs`、`ValidateHandler.cs`、`DeliverHandler.cs` |
| Runner 恢复与补传 | `src/TaskOrchestration.Runner/RunnerService.cs` |
| 工作区清理与备份 | `src/TaskOrchestration.Infrastructure/Persistence/WorkspaceCleanupService.cs`、`BackupService.cs` |

---

## 5. 任务状态与流转

```text
Submitted → Dispatching → Queued → Running → Verifying → Ready → Delivering → Completed
                                  ↘ WaitingInput ↗
任意推进阶段 → Failed / Cancelled
```

| 后端状态 | 含义 | 看板列 |
| --- | --- | --- |
| `Submitted` / `Dispatching` | 等待或正在由分配 Agent 选择执行者 | 待分配 |
| `Queued` | 已确定执行 Agent，等待执行容量 | 排队中 |
| `Running` / `Verifying` / `Delivering` | 准备工作区、开发、验证、交付 | 执行中 |
| `WaitingInput` | 等待澄清、资源或补充输入，`WaitingReason` 记录原因 | 等待输入 |
| `Ready` | 成果达到交付条件 | 待交付 |
| `Completed` | 达到交付要求 | 已完成 |
| `Failed` / `Cancelled` | 失败 / 已取消 | 列表视图 |

- `AllowedActions` 由业务状态决定：`Completed` 可“继续修改”；`Failed` / `Cancelled` 可补充输入或重试；`Ready` 可补充输入、取消、交付；其余可补充输入或取消。已请求取消或交付待核实时不开放其他变更操作。
- 任务号由事务内序列分配，格式 `T-{n}`。
- 补充输入分为 `Supplement` / `Answer` / `Rework` / `Continue`，投递状态为 `Pending` / `Sent` / `Acknowledged` / `Uncertain`。
- 交付状态为 `None` / `Pending` / `InProgress` / `Uncertain` / `Succeeded` / `Failed`；结果不明时保持待核实，不能直接重复提交。
- 运行（Run）状态：`Preparing` / `Running` / `Waiting` / `Finished` / `Failed` / `Interrupted` / `Cancelling` / `Cancelled`。

---

## 6. 开发模式运行

```powershell
# 1. 还原与编译
dotnet restore TaskOrchestration.slnx --locked-mode
dotnet build TaskOrchestration.slnx --no-restore
npm --prefix web ci

# 2. 分别打开三个终端运行（Ctrl+C 停止）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/dev.ps1 Api
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/dev.ps1 Runner
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/dev.ps1 Web
```

- 开发访问地址：`http://localhost:5173`（Vite 自动代理 `/api` 与 `/hubs` 到 `http://localhost:5080`，可在 `web/.env.local` 覆盖）。
- API 健康检查：`http://localhost:5080/api/health`。
- `scripts/dev.ps1` 会先切换到项目目录再启动，因此开发态数据目录为仓库根 `data/`（`Storage:Root = ../../data`）。
- 若已执行过前端构建，API 也会尝试托管 `web/dist`；否则前端由 Vite 提供。

---

## 7. API 与实时事件

接口按职责分组，完整路由常量见 `src/TaskOrchestration.Core/Contracts/ApiContracts.cs`，字段定义见 [通信契约说明](docs/contracts.md)。

| 分组 | 代表端点 | 说明 |
| --- | --- | --- |
| 健康 / 实时 | `GET /api/health`、`/hubs/tasks` | SignalR 分组：看板与单任务订阅 |
| 配置 | `GET/POST /api/projects`、`PUT /api/projects/{id}`、`GET/POST /api/agent-profiles`、`GET/PUT /api/settings/runtime`、`GET /api/runtime/status` | 保存携带 `ExpectedVersion`，冲突返回 409 |
| 诊断操作 | `POST /api/projects/{id}/branches/refresh`、`POST /api/agent-profiles/{id}/probe`、`GET /api/operations/{id}` | 由 Runner 异步执行，返回 `operationId` 轮询 |
| 任务 | `GET/POST /api/tasks`、`GET /api/tasks/board`、`GET /api/tasks/{id}`、`POST .../inputs`、`/cancel`、`/retry`、`/deliver`、`/continue` | 变更请求携带 `OperationId` 幂等标识 |
| 查询 | `GET .../events?after=`、`/runs`、`/artifacts`、`/changes`、`/validation`、`GET /api/artifacts/{id}/diff`、`GET /api/artifacts/{id}/content` | 事件按 `EventId` 游标增量获取 |
| Runner 内部 | `POST /api/runner/work/claim`、`/heartbeat`、`/events`、`/work/{id}/complete`、`/workspaces/*`、`/reconcile` | 仅 Runner 使用，带租约与执行代次校验 |

---

## 8. 生产构建、打包与部署

运行一键打包脚本（自动执行前端 `npm ci` + `npm run build`、Release 发布 API 与 Runner、将静态前端拷贝至 `api/wwwroot`，并生成生产配置与启动脚本）：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/package.ps1
```

默认输出结构（位于 `artifacts/publish/`，可通过 `-OutputDir <目标目录>` 调整）：

```text
publish/
├── api/
│   ├── TaskOrchestration.Api.exe
│   ├── appsettings.json
│   ├── appsettings.Production.json   # Urls=http://0.0.0.0:5080, Storage:Root="../data"
│   ├── start-api.ps1
│   └── wwwroot/                      # 已内置构建产物 index.html 及静态资源，API 直接托管
├── runner/
│   ├── TaskOrchestration.Runner.exe
│   ├── appsettings.json
│   ├── appsettings.Production.json   # ApiBaseUrl=http://127.0.0.1:5080, MaxLocalSlots=16, Storage:Root="../data"
│   └── start-runner.ps1
└── data/                             # 运行期首次自动创建 db/ attachments/ artifacts/ runner/
```

### 8.1 启动与停止

```powershell
# 终端 1：启动 API（同时托管 P-01~P-07 前端页面，支持任意深层路由直接刷新）
.\artifacts\publish\api\start-api.ps1

# 终端 2：启动 Runner（与 API 同机并共享 ../data，通过 HTTP 领取工作与上报成果）
.\artifacts\publish\runner\start-runner.ps1
```

- 停止方式：对 `start-api.ps1` / `start-runner.ps1` 发送 `Ctrl+C` 或优雅关闭进程信号。Runner 会在优雅退出前尝试结束活动 Agent 作业并刷新待回传 spool，API 下次启动自动完成数据库与活动清单对账。
- **配置覆盖**：生产部署建议通过环境变量覆盖：
  - `Storage__Root`：指定外部持久化数据盘目录（API 与 Runner 须指向同一个本地目录，禁止放入网络共享盘）。
  - `Urls`：API 监听地址（默认 `http://0.0.0.0:5080`）。
  - `Runner__ApiBaseUrl`：Runner 连接 API 地址（默认 `http://127.0.0.1:5080`）。
  - `Runner__MaxLocalSlots`：Runner 本地并发槽位上限（默认 16，允许 1～256）。
  - `Repositories__GitExecutable` / `Repositories__SvnExecutable`：Git/SVN 可执行文件绝对路径。

### 8.2 首次上线配置步骤

1. 启动 API 与 Runner，确认左下角显示 `Runner 在线`。
2. 打开 `http://<host>:5080/settings/agents`：新建 `Dispatcher`（分配 Agent）与 `Worker`（实施 Agent），建议将默认分配 Agent 指向启用的 Dispatcher，点击“测试连接”验证能力。
3. 打开 `/settings/projects`：新建 Git 或 SVN 项目，填入仓库地址、分支配置、初始化/验证命令（如不配置验证命令，后续交付前需强制人工勾选验收确认）及交付模式，点击“诊断分支”确认分支可正常列出。
4. 打开 `/settings/runtime`：按机器资源确认并发上限、保留天数（完成后默认 7 天、失败后默认 14 天）和自动清理开关，随后即可在 `/tasks/new` 发布任务。

---

## 9. 运行期行为与数据目录

### 9.1 启动与主循环

- **API**：命令行首参为 `backup` / `restore` / `verify-data` 时走 CLI 分支且不启动 Web；否则先应用 SQLite 迁移再开始接收请求。`QueueMaintenance` 后台服务每 5 秒做超时对账，每 60 秒执行工作区清理，每 30 秒采样存储容量。
- **Runner**：启动时先恢复本地清单，残留进程会被终止并确认退出；随后主循环每秒执行一次：补传 spool 事件与完成回执、按需与 API 对账、领取工作直至本地槽位占满。
- **心跳与租约**：默认心跳 5 秒、在线超时 20 秒、租约 60 秒；租约被拒、收到取消请求或租约过期都会取消本地执行。
- **API 不可达**：Runner 继续有界本地计算并持久化待回传事件，同时暂停交付类工作；断连超过租约时长后取消活动工作，恢复后去重补传。

### 9.2 数据目录

```text
data/
├── db/                  # API 持有的 SQLite 数据库（含 WAL / SHM）
├── attachments/         # 任务输入附件
├── artifacts/           # 已登记成果与验证输出
└── runner/
    ├── repositories/    # 可复用的仓库缓存
    ├── workspaces/      # 按 taskId/generation 组织
    ├── manifests/       # 本地活动运行清单（崩溃恢复依据）
    └── spool/           # 已持久化、等待 API 确认的事件与完成回执
```

数据库使用 WAL 模式，时间统一存 UTC，应用自行维护并发版本。Git/SVN 命令、模型调用与文件上传均在数据库事务之外执行。

---

## 10. 契约生成与验证

C# `src/TaskOrchestration.Core/Contracts` 为唯一契约来源，修改后需重新生成并校验 TypeScript 定义：

```powershell
dotnet run --project tools/TaskOrchestration.ContractGenerator -- web/src/api/contracts.generated.ts
dotnet run --project tools/TaskOrchestration.ContractGenerator -- --check web/src/api/contracts.generated.ts
```

也可在 `web/` 下使用 `npm run contracts` / `npm run contracts:check`。

---

## 11. 备份、恢复与升级

- **日常运行与升级**：停服前先做好备份，替换新版发布目录的 `api/` 与 `runner/` 可执行文件与 `wwwroot/`（保留 `data/` 目录不变），重新启动 API 时会自动应用新增 EF Core SQLite 迁移。
- **一致性在线备份与跨目录恢复**：见 [备份、恢复与诊断手册](docs/diagnostics-v1.md)（禁止在运行时单独复制 `.db` 主文件）：

```powershell
# 在线备份（SQLite Online Backup API + 附件 + 成果 + 保留工作区）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/backup.ps1 -OutputDir D:\backups\taskorch-snap -DataRoot data

# 恢复到新目录并全量 SHA-256 核验
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/restore.ps1 -BackupDir D:\backups\taskorch-snap -TargetDataRoot D:\recovery\data
```

底层等价命令为 `dotnet run --project src/TaskOrchestration.Api -- backup|restore|verify-data`。

---

## 12. 文档索引

- [设计基线](docs/design-v1.md)
- [实施任务与开发记录](docs/tasks.md)
- [首版验收报告](docs/acceptance-v1.md)
- [备份、恢复与诊断手册](docs/diagnostics-v1.md)
- [通信契约说明](docs/contracts.md)
- [ACP 接入与兼容性](docs/acp-integration.md)
- [M1 持久化与调度说明](docs/m1-foundation.md)
- [M2 双仓库、工作区与配置页面](docs/m2-repositories-and-settings.md)

---

## 13. 已知边界

- 无认证与权限：所有访问者共享可见、可操作，禁止直接暴露到公网。
- 单 API 实例、单 SQLite 数据库、单 Runner 为首版部署模型；暂不提供多机资源管理与任务依赖图。
- 仅适配 Windows x64 的进程树管理；其他操作系统需要补充进程宿主实现。
- Git / SVN / 外部 Agent 的凭据由执行环境自行配置，与平台用户体系无关。
- 测试与本地验证脚本按 `.gitignore` 保留在本地，不随仓库分发。
