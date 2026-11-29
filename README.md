# TaskOrchestration

团队共享的软件开发任务编排平台。后端面向 .NET 10，API 与 Runner 分进程运行；前端使用 Vue 3、TypeScript、Vite。SQLite、任务调度和 Git/SVN 工作区将在 M1/M2 接入。

目前实现 M0 工程与协议基础。前端启动页使用真实 API 健康检查，业务看板和任务发布按后续里程碑实现。平台不包含用户登录或角色权限。

## 环境

- Windows x64：首轮进程生命周期实现使用 Windows Job Object，启动子进程前先纳入作业，停止时核实整个作业退出。
- .NET 10 或更高稳定版 SDK，以及 .NET 10 / ASP.NET Core 10 运行时。支持使用现有 .NET 11 SDK 编译 `net10.0`；`global.json` 允许向更高 SDK 滚动。
- Node.js 22.12+（本机验证为 24.x）、npm。PowerShell 使用 `npm.cmd` 可避免 npm.ps1 执行策略问题。
- Git、SVN CLI 是 M2 所需环境，M0 基础检查不依赖 SVN。

## 安装与启动

在仓库根目录执行：

```powershell
dotnet restore TaskOrchestration.slnx --locked-mode
dotnet build TaskOrchestration.slnx --no-restore
npm.cmd ci --prefix web
```

分别打开三个终端运行（Ctrl+C 停止）：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/dev.ps1 Api
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/dev.ps1 Runner
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/dev.ps1 Web
```

浏览器访问 `http://localhost:5173`。API 健康检查位于 `http://localhost:5080/api/health`。Vite 将 `/api` 和 `/hubs` 转发给 API；代理地址可在 `web/.env.local` 中覆盖，示例见 `web/.env.example`。

Runner 当前只检查 API 连通性并报告状态变化，工作领取和心跳持久化在 M1 实现。API 不启动 Agent 或仓库命令。

两个后端宿主的 `Storage:Root` 默认相对于各自项目目录为 `../../data`，可以通过环境变量 `Storage__Root` 配置。运行产物、临时工作区和凭据不进入源文件；数据目录已经忽略。SQLite 数据库仅预留路径，M0 不创建业务数据库。

## 验证与契约

```powershell
dotnet build TaskOrchestration.slnx
npm.cmd run build --prefix web
```

测试源码、联调入口、验证脚本和运行证据按项目约定仅保留在本地，不提交 Git。solution 仅引用提交的应用项目和契约生成器，从仓库检出后可直接构建。

C# Core 中的公共契约是唯一字段来源。修改后重新生成 TypeScript，禁止手工编辑生成文件：

```powershell
dotnet run --project tools/TaskOrchestration.ContractGenerator -- web/src/api/contracts.generated.ts
```

## 真实 ACP 联调

使用现有 Claude 用户配置和账号，适配器仅安装在项目目录。联调只在 `data/probes` 中的独立工作区创建小文件，并取消一次正在生成的回复，会调用真实模型。

本机的 `tools/acp`、`tools/TaskOrchestration.AcpProbe` 是未提交的联调资产。已验证版本与能力见 [ACP 接入说明](docs/acp-integration.md)。

支持 `--initialize-only` 或 `--session-only` 进行有限诊断，二者均不视为完整联调通过。完整流程包括文件内容核验、取消、进程退出和新进程会话恢复。结果、事件与诊断保存在该次运行目录。

其他 Agent 可通过 `--config path/to/probe.local.json` 指定 `ProcessSpec`。配置使用 `executable`、`arguments` 数组、`workingDirectory` 和 `environment` 字段；联调工具将工作目录替换为临时目录。Windows 上 npm 工具优先使用 `node` 加脚本入口，不隐式调用 shell。不要把凭据写入可提交的配置文件。

## 文档

- [设计基线](docs/design-v1.md)
- [实施任务与完成记录](docs/tasks.md)
- [通信契约](docs/contracts.md)
- [ACP 接入与兼容性](docs/acp-integration.md)
