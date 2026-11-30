# TaskOrchestration v1 备份、恢复与故障诊断手册

本文档面向 T-034，涵盖一致性备份恢复演练、目标数据库迁移边界以及常见运维故障定位入口。

## 1. 一致性备份与恢复演练

TaskOrchestration 运行期由 `TaskOrchestration.Api` 以 WAL 模式持有 SQLite 数据库，并在本地目录保存附件、完整成果 ZIP 与活动工作区。**禁止在数据库运行期间仅复制 `db/task-orchestration.db` 主文件**（WAL 中尚未合并的提交会丢失且可能损坏文件指针）。

### 1.1 一致性在线备份

使用内置 `BackupService`（底层调用 SQLite Online Backup API `sqlite3_backup`）一次性快照数据库、附件、完整成果与未回收工作区，并生成 `backup-manifest.json` 校验清单：

```powershell
# 方式一：通过辅助脚本
.\scripts\backup.ps1 -OutputDir D:\backups\taskorch-20261130 -DataRoot data

# 方式二：直接调用 API CLI 模式
dotnet run --project src/TaskOrchestration.Api -- backup --source data --output D:\backups\taskorch-20261130
```

备份目录内容：
- `db/task-orchestration.db`（WAL 合并后的一份完整一致数据库快照 + SHA-256 校验）
- `attachments/`（任务上传附件原文件）
- `artifacts/`（ChangeSet ZIP、验证 JSON、交付 JSON 与解压清单）
- `workspaces/`（所有 `CleanupStatus != Cleaned` 的工作区目录，跳过 `owner.lock`）
- `backup-manifest.json`（项目/任务/运行/事件/成果/附件计数与校验哈希）

### 1.2 异机或独立目录恢复与核验

恢复命令会自动将数据库恢复到目标目录、重映射库中存储的附件/成果/工作区路径前缀，并执行 `PRAGMA integrity_check`、行数核对和全部成果/附件 SHA-256 逐文件校验：

```powershell
# 恢复到全新数据目录（默认禁止覆盖已存在库，需要覆盖可加 -Overwrite）
.\scripts\restore.ps1 -BackupDir D:\backups\taskorch-20261130 -TargetDataRoot D:\recovery\data

# 独立验证任意数据目录一致性
dotnet run --project src/TaskOrchestration.Api -- verify-data --data-root D:\recovery\data
```

### 1.3 无 Agent 恢复机浏览

将恢复后的数据目录挂给 `TaskOrchestration.Api` 启动后，即使目标环境未安装 Runner、Git、SVN 或外部 ACP Agent：
- 看板 P-01、详情 P-03 与成果页 P-04 仍可正常打开并浏览全部历史任务、时间线事件、运行记录、验证命令输出与文件 Diff；
- 所有已保存附件与 ChangeSet ZIP（`/api/artifacts/{id}/content`）均可正常下载；
- 系统配置运行页面 P-07 的“执行工具与环境核查”与 `GET /api/runtime/status` 会明确标记 Runner 离线及 Git/SVN/Agent CLI 不可用，避免误判可执行新任务。

---

## 2. 数据库迁移边界（SQLite v1 -> 其他关系数据库）

1. **当前范围**：首版仅维护 SQLite Provider 与 `src/TaskOrchestration.Infrastructure/Persistence/Migrations/Sqlite` 迁移集，不附带第二个未实测的数据库 Provider。
2. **迁移时机**：当并发 Runner 或写入锁争用（`SQLITE_BUSY`）持续超出单机阈值时再规划迁移。
3. **跨库迁移清单**：
   - 为目标 Provider（如 PostgreSQL / SQL Server）建立独立迁移程序集并核对 UTC 时间整型列、枚举字符串转换与 `Version` 并发令牌映射；
   - 在迁移窗口暂停 Runner 新工作领取（保留既有租约排干或进入可恢复停止）并做完整一致备份；
   - 保持 `Projects`、`Tasks`、`Runs`、`Events`（含 `EventId` 游标）、`WorkItems`、`Artifacts` 与 `Attachments` 的 UUID、版本与文件路径引用一致导出/导入；
   - 运行 `verify-data` 同级别校验并完成沙箱演练后再切换流量。

---

## 3. 常见故障定位入口

| 故障场景 | 现象与影响 | 定位与排查入口 |
| --- | --- | --- |
| **数据库迁移失败** | API 启动时 `DatabaseStore.InitializeAsync` 抛出异常并拒绝接流 | 确认 `Storage:Root` 目录读写权限与磁盘空间；检查 `db/task-orchestration.db` 是否被其他进程独占打开；对照 `Persistence/Migrations/Sqlite` 确认模型与现有库历史表 `__EFMigrationsHistory` |
| **磁盘空间不足** | 附件上传、成果 ZIP 写入、日志持久化或运行状态采样报错（容量返回 `未知`） | 检查 P-07 存储信息；检查是否存在长期未释放的失败工作区，调用 `POST /api/runtime/cleanup` 或在 P-07 点击“立即清理过期资源”；确认失败未保留工作区的阻断原因事件 `workspace.cleanup_skipped` |
| **Git / SVN CLI 缺失或版本异常** | 分支诊断报错 `agent_start_failed` / `repository_cli_missing`；P-07 工具诊断显示不可用 | 检查 `GET /api/runtime/status` 中 `tools` 列表；确认系统 `PATH` 中存在 `git`，以及 `Repositories:SvnExecutable`（或内置 `.tools/svn/bin/svn.exe`）路径可解析 |
| **Agent 无法启动或探测失败** | 探测或执行返回 `agent_start_failed` / `Executable ... was not found` | 查看 P-06 Agent 探测错误信息；注意 Windows 下 `.cmd`/`.bat` 脚本需通过 `node` + 入口 JS 文件或显式可执行程序配置（设计约束禁止隐式批处理）；检查 Runner 工作目录权限 |
| **API 重启或中断期间 Runner 停滞** | 运行中任务短暂失联后恢复或转为可恢复 `Interrupted` | 检查 API 启动日志与事件流 `runner.reconciled_running` / `runner.crashed_reconciled`；Runner 目录 `data/runner/manifests/` 与 `data/runner/spool/rejected/` 保留异常回执现场 |
