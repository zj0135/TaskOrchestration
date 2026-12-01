# TaskOrchestration v1 首版验收报告 (`docs/acceptance-v1.md`)

日期：2026-11-30  
适用里程碑：M0～M6（T-001～T-038）

2026-12-01 补充：M3～M5 的后续审查发现并修复了 16 项缺陷，最新证据见 [专项修复与回归记录](fixes-m3-m5-2026-12-01.md)。下文保留历史验收记录；其中“61 项 xUnit + Playwright”不是本次重新执行的结果。

---

## 1. 已验证软件环境与基线版本

| 组件 | 实测版本 / 说明 |
| --- | --- |
| 操作系统 | Windows x64（Windows Job Object 进程树管理） |
| .NET SDK / 运行时 | .NET SDK `11.0.100`，目标框架 `net10.0`（ASP.NET Core 10） |
| 前端工具链 | Node.js `v24.22.1`、npm、Vue 3 + TypeScript (`vue-tsc`) + Vite 8.4.0 |
| SQLite / EF Core | SQLite WAL 模式，`Microsoft.EntityFrameworkCore.Sqlite 10.0.15`，3 个 Migrations |
| Git CLI | `git version 2.56.0.windows.2`（支持中文/UTF-8 路径、submodule、bare 推送与 rebase） |
| SVN CLI | Subversion `1.15.0`（`.tools/svn/bin/svn.exe` & `svnadmin.exe`，支持属性、复制与 externals） |
| 浏览器验收引擎 | Microsoft Edge（Playwright Core） |
| 外部 ACP 基线（M0/M1 真实联调） | `@agentclientprotocol/claude-agent-acp` `0.24.0`、Claude Agent SDK `0.2.83`（CLI `2.1.83`） |

---

## 2. 验证方法边界说明（确定性测试与真实外部 Agent 区分）

为保证端到端与故障注入验收可重复运行且不依赖外网/账户额度波动，自动化全流程与故障注入采用本地可重复基线（真实 SQLite + 真实 bare Git + 真实 `svnadmin` 仓库 + 确定性 ACP 测试夹具 `tests/fixtures/acp-orchestration.mjs`），与真实模型/外部 Claude ACP 联调明确区分：

1. **真实外部 ACP 联调（已验证基线，独立记录于 [acp-integration.md](acp-integration.md)）**：
   - 使用真实 `@agentclientprotocol/claude-agent-acp` 0.24.0 完成 `initialize`（协议 v1）、`session/new`、流式消息/工具事件、含中文和空格目录的真实文件读写、`session/cancel` 取消及作业退出核实（`ActiveProcesses = 0`）、新进程 `session/load` 重放标记（14 条重放）以及交接恢复后继续写入。
   - **未在本版宣布通用的范围**：`Image` / `embeddedContext` / MCP HTTP/SSE 尚未验证；其他厂商 Agent 工具未逐一实测即插即用；并发工作负载下的真实多模型长时间运行待业务项目上线后持续验证。
2. **可重复端到端与故障注入验收（M1～M6 xUnit 61 项 + Playwright E2E）**：
   - 使用真实 `TaskOrchestration.Api.exe` + `TaskOrchestration.Runner.exe` + `wwwroot` 静态 SPA 宿主（无 Vite 开发服务器）与本地真实 Git bare / `svnadmin` 仓库验证完整生命周期与边界状态。

---

## 3. 核心场景与故障注入验收汇总

| 编号 | 验收场景 | 验证途径与证据 | 结果 |
| --- | --- | --- | --- |
| 1 | Git & SVN 项目配置与真实分支列表 | `RepositoryTests` + P-05 浏览器保存与刷新分支（`main`、`trunk`） | 通过 |
| 2 | 双浏览器实时同步与任务发布 | `m3-browser.mjs`、`m6-acceptance.mjs`（Browser 2 无刷新实时收到 `M6 Git 发布宿主全流程验证任务` 及交付完成更新） | 通过 |
| 3 | 分配 Agent 选择、澄清与无效决策拦截 | `OrchestrationTests` + `DispatchHandler` 结构化 JSON 校验与纠正（上限 2 次） | 通过 |
| 4 | 独立工作区、Setup 隔离与并发容量限制 | `WorkQueueTests`、`PersistenceTests`、`RepositoryTests`（保留槽位计入总并发） | 通过 |
| 5 | 刷新重连、游标补取与浏览器离线保护 | `OrchestrationTests` 游标分页去重；网络中断提示保留表单与输入草稿 | 通过 |
| 6 | 补充要求、继续修改与旧成果版本失效 | `ArtifactAndDeliveryTests` + `m4-browser.mjs`（v1 成果提示失效并禁止交付） | 通过 |
| 7 | Git/SVN 完整变更、验证门禁、有限返工与仓库交付 | `ArtifactAndDeliveryTests` + `m4-browser.mjs` + `m6-acceptance.mjs`（bare remote 推送分支 + `svnadmin log` 提交修订号、未配置强确认、最多 2 次返工、`--force` 禁用、冲突保留、Uncertain 核实） | 通过 |
| 8 | API 重启对账、spool 去重、进程恢复与孤儿清理 | `RecoveryCleanupBackupTests` + `m5-browser.mjs`（API 重启后 Run 保持 2 个不重派、事件来源去重、假 PID 拒绝） | 通过 |
| 9 | 幂等发布、完成回执与交付请求去重 | `PersistenceTests` + `ArtifactAndDeliveryTests`（409 并发版本 conflict 保留草稿；同 key 不重复提交） | 通过 |
| 10 | 运行中停止进程树核实与取消后重试 | `ProcessTests` Job Object 终止（`ActiveProcesses = 0`）+ `m3-browser.mjs` | 通过 |
| 11 | P-01～P-07 全接入、边界状态与 1672/1440/1280 布局 | `m6-acceptance.mjs` 直接访问发布宿主 `http://127.0.0.1:5088`，7 页深层路由刷新、空态、409 冲突、切项目分支重置、草稿防覆盖及三档分辨率零横向溢出实测 | 通过 |
| 12 | 工作区自动清理安全边界、重启恢复与在线备份 | `RecoveryCleanupBackupTests` + `m5-browser.mjs`（保留失败脏工作区；SQLite Online Backup API 跨目录恢复与全量 SHA-256 校验；无 Runner/CLI 只读历史浏览） | 通过 |

---

## 4. 首版已知局限与上线前注意事项

1. **宿主操作系统**：首版进程树沙箱（`WindowsProcessHost`）基于 Windows Job Object，暂不支持 Linux/macOS 直接启动。
2. **认证与权限**：按首版产品边界，无登录、无多租户鉴权，默认部署在团队可信内网。
3. **验证环境工具**：执行项目需预先在本机或容器镜像中确保 `git`、`svn` 及对应 Agent 工具（如 `node` + `@agentclientprotocol/claude-agent-acp`）在 `PATH` 或显式配置路径中可达。
4. **数据库单实例写入**：SQLite WAL 模式支撑读写并行，但不支持多 API 实例横向写扩展或将 `.db` 放网络共享挂载盘。
