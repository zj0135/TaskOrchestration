# TaskOrchestration

团队共享的软件开发任务编排平台（v1，M0～M6 已完成）。后端采用 .NET 10（`TaskOrchestration.Api` 与 `TaskOrchestration.Runner` 分进程运行，SQLite WAL 持久化，SignalR 实时事件同步），前端采用 Vue 3 + TypeScript + Vite，支持 Git / SVN 双仓库独立工作区、ACP 外部 Agent 协议编排、自动化验证与受控仓库交付。平台不包含用户登录或角色权限，面向团队可信环境部署。

---

## 1. 环境与已验证版本

| 依赖项 | 版本 / 要求 | 说明 |
| --- | --- | --- |
| 操作系统 | Windows x64 | 使用 Windows Job Object 管理子进程树；重启前可核实整棵作业退出 |
| .NET 运行时 / SDK | .NET 10 运行时（构建需 .NET 10 / 11 SDK，实测 `11.0.100` 编译 `net10.0`） | `global.json` 允许滚动兼容更高 SDK |
| Node.js / npm | Node.js `22.12+`（实测 `v24.22.1`） | 仅前端构建及基于 Node 的 ACP 工具需要；纯只读恢复浏览宿主无需 Node |
| Git CLI | Git for Windows（实测 `2.56.0.windows.2`） | 通过 `PATH` 或 `Repositories__GitExecutable` 配置 |
| SVN CLI | Subversion 1.15+（实测 `.tools/svn/bin/svn.exe` `1.15.0`） | 通过 `PATH` 或 `Repositories__SvnExecutable` 配置 |
| ACP Agent（可选外部） | `@agentclientprotocol/claude-agent-acp` `0.24.0` / Claude CLI `2.1.83` | 运行时可在系统配置 Agent 页动态增删与探测 |

---

## 2. 开发模式运行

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

---

## 3. 生产构建、打包与部署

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
│   ├── appsettings.Production.json   # Storage:Root = "../data"
│   ├── start-api.ps1
│   └── wwwroot/                      # 已内置构建产物 index.html 及静态资源，API 直接托管
├── runner/
│   ├── TaskOrchestration.Runner.exe
│   ├── appsettings.json
│   ├── appsettings.Production.json   # ApiBaseUrl + Storage:Root = "../data"
│   └── start-runner.ps1
└── data/                             # 运行期首次自动创建 db/ attachments/ artifacts/ workspaces/
```

### 3.1 启动与停止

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
  - `Repositories__GitExecutable` / `Repositories__SvnExecutable`：Git/SVN 可执行文件绝对路径。

### 3.2 首次上线配置步骤

1. 启动 API 与 Runner，确认左下角显示 `Runner 在线`。
2. 打开 `http://<host>:5080/settings/agents`：新建 `Dispatcher`（分配 Agent）与 `Worker`（实施 Agent），建议将默认分配 Agent 指向启用的 Dispatcher，点击“测试连接”验证能力。
3. 打开 `/settings/projects`：新建 Git 或 SVN 项目，填入仓库地址、分支配置、初始化/验证命令（如不配置验证命令，后续交付前需强制人工勾选验收确认）及交付模式，点击“诊断分支”确认分支可正常列出。
4. 打开 `/settings/runtime`：按机器资源确认并发上限、保留天数（完成后默认 7 天、失败后默认 14 天）和自动清理开关，随后即可在 `/tasks/new` 发布任务。

### 3.3 数据库迁移、在线备份与升级

- **日常运行与升级**：停服前先做好备份（见下文），替换新版发布目录的 `api/` 与 `runner/` 可执行文件与 `wwwroot/`（保留 `data/` 目录不变），重新启动 API 时会自动应用新增 EF Core SQLite 迁移。
- **一致性在线备份与跨目录恢复**：见 [备份、恢复与诊断手册](docs/diagnostics-v1.md)（禁止在运行时单独复制 `.db` 主文件）：

```powershell
# 在线备份（SQLite Online Backup API + 附件 + 成果 + 保留工作区）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/backup.ps1 -OutputDir D:\backups\taskorch-snap -DataRoot data

# 恢复到新目录并全量 SHA-256 核验
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/restore.ps1 -BackupDir D:\backups\taskorch-snap -TargetDataRoot D:\recovery\data
```

---

## 4. 契约生成与验证命令

- C# `src/TaskOrchestration.Core/Contracts` 为唯一契约来源，修改后需重新生成并校验 TypeScript 定义：

```powershell
dotnet run --project tools/TaskOrchestration.ContractGenerator -- web/src/api/contracts.generated.ts
dotnet run --project tools/TaskOrchestration.ContractGenerator -- --check web/src/api/contracts.generated.ts
```

---

## 5. 文档索引

- [设计基线](docs/design-v1.md)
- [实施任务与开发记录](docs/tasks.md)
- [首版验收报告](docs/acceptance-v1.md)
- [备份、恢复与诊断手册](docs/diagnostics-v1.md)
- [通信契约说明](docs/contracts.md)
- [ACP 接入与兼容性](docs/acp-integration.md)
- [M1 持久化与调度说明](docs/m1-foundation.md)
- [M2 双仓库、工作区与配置页面](docs/m2-repositories-and-settings.md)
