# M1 持久化与调度底座

2026-11-29。实现 T-006～T-010，建立配置、持久化工作和执行服务的最小完整链路。M0 已提交为 `1acf88e`，本轮 M1 代码留在工作区。

## 存储与事务

使用 EF Core SQLite 10.0.15，首个 Migration 为 `InitialSqlite`。API 启动迁移、启用 WAL 并初始化运行设置与任务编号计数器。结构包含项目、Agent、运行设置、任务、输入、运行、工作项、工作区、事件、成果、附件、Runner、幂等回执与编号表。业务外键、任务展示号、工作幂等键和来源事件 ID 有数据库约束。

时间转换为 UTC ticks 整数，支持 SQLite 排序/比较；接口仍输出 ISO 8601。配置、状态等可查询字段使用列，嵌套配置、快照和事件使用 JSON。每次操作新建 DbContext，应用维护 Version 并将其作为并发令牌。

写操作使用短暂的 `BEGIN IMMEDIATE` 事务，数据库锁等待 5 秒，忙锁最多重试两次。领取时仍执行状态/版本条件更新，不依靠内存锁。事务不运行 Agent、仓库命令或文件扫描。完成策略在同一事务内保存任务状态、事件和下一工作，失败时整体回滚。

任务展示号使用数据库计数器；TaskId 仍为 UUID。API 是业务 SQLite 的唯一访问者，Runner 没有创建 DbContext 或打开业务数据库的代码。

## 当前接口

| 路由 | 行为 |
| --- | --- |
| GET/POST `/api/projects`、PUT `/api/projects/{id}` | 读取、创建和修改项目，支持 Git/SVN 配置 |
| GET/POST `/api/agent-profiles`、PUT `/api/agent-profiles/{id}` | 保存 Agent 启动程序、参数数组、环境、角色、能力标签及超时覆盖 |
| GET/PUT `/api/settings/runtime` | 运行设置与默认分配 Agent |
| POST `/api/agent-profiles/{id}/probe` | 创建基于已保存配置版本的探测操作，返回 202 与 operationId |
| GET `/api/agent-profiles/{id}/probe` | 最近探测结果，包含 configurationVersion 和采样时间；与当前版本不同即为过期 |
| GET `/api/operations/{id}` | 读取工作当前状态、结果和错误 |
| GET `/api/runtime/status` | Runner 在线状态、队列/活动数量、任务链接、存储用量和路径 |
| GET `/api/projects/{id}/branches` | M1 返回空缓存及最近刷新操作；真实分支缓存由 M2 建立 |
| POST `/api/projects/{id}/branches/refresh` | 持久化分支查询工作；M1 Runner 不宣称支持，保留 Pending 至 M2 |
| POST `/api/runner/work/claim` | 按支持的种类、总容量、保留槽位和 Agent 并发约束领取 |
| POST `/api/runner/heartbeat` | 记录心跳、活动工作并逐项续租 |
| GET `/api/runner/work/{id}/control` | 校验租约并查询取消请求和未投递输入 |
| POST `/api/runner/events` | 原子保存事件批次，按来源 ID 去重并返回确认 ID |
| POST `/api/runner/work/{id}/inputs/ack` | 保存输入已发送/已确认/不确定状态，输入创建在 M3 接入 |
| POST `/api/runner/work/{id}/complete` | 校验租约、执行代次与稳定操作标识，保存阶段结果 |

创建和修改配置都使用统一外层对象：

```json
{
  "operationId": "d46753a3-a532-46c8-b2d6-75e42cd05ad0",
  "expectedVersion": 0,
  "value": {
    "id": "00000000-0000-0000-0000-000000000000",
    "name": "开发 Agent",
    "role": "Worker",
    "executable": "node",
    "arguments": ["<已安装适配器的绝对脚本路径>"],
    "environment": {},
    "capabilityDescription": "软件开发",
    "capabilityTags": ["C#"],
    "instructions": "",
    "sessionOptions": null,
    "maxConcurrency": 2,
    "timeouts": { "startupSeconds": null, "runMinutes": null, "cancellationGraceSeconds": null },
    "permissionPolicy": "AllowOnce",
    "enabled": true,
    "version": 0
  }
}
```

新建时 expectedVersion=0，ID 由服务端生成；修改时 URL 与 value.id 一致，并带上已读取的版本。探测和分支刷新只需要 operationId 与 expectedVersion。同一逻辑请求重试沿用 operationId，改变请求内容应使用新 ID。旧版本或 ID 内容冲突返回 HTTP 409 和具体错误代码。

首个启用的 Dispatcher 自动设为默认；多个 Dispatcher 不随机选择。禁用或改角色时清除失效的默认引用。项目候选只能引用存在的 Worker；有项目引用的 Agent 不能直接改角色。

## Runner 与容量

`IWorkHandler` 按 WorkItemKind 分发，M1 只注册 AgentProbeHandler，仓库查询保留 IBranchQueryHandler 接口。探测在独立诊断目录启动 Agent、协商 ACP v1 并关闭进程，成功只表示协议连通，不能代表完成一次开发任务。

默认心跳 5 秒、在线阈值 20 秒、租约 60 秒，两宿主通过 RunnerTiming 配置；要求 `0 < 心跳 < 在线阈值 < 租约`。Runner 本地上限默认 16，平台总容量默认 4；实际并发还受 AgentProfile.MaxConcurrency 限制。诊断、开发、验证、交付都计普通容量，分配计总容量；配置降低容量不杀已有工作。

领取时固定运行设置快照，Agent 显式超时覆盖全局默认。探测载荷固定创建操作时的 Agent 配置，结果标明当时的配置版本。探测结果写入不会递增 Agent 配置版本。用户更新配置后旧探测保留，界面必须标为过期。

Runner 保存 `runner-id`、`manifests`、`spool/events` 与 `spool/completions`。写入采用临时文件、刷盘后重命名；API 确认后才移除。完成回传前再次确认事件已补传，避免先关闭租约而丢弃最后一条事件。API 已保存但响应丢失时，重复事件与结果可再次确认。

对于明确返回 `agent_transient` 的无仓库副作用探测失败，队列支持有限退避重试并建立关联的新工作；默认次数 3。一般 ACP/配置/启动错误不会被自动归类为可重试。开发和仓库交付的重试策略在对应阶段实现，不能凭异常统一重跑。

## 故障与实现边界

- API 短暂离线：Runner 保留事件与完成结果，恢复后补传；租约失效后停止活动工作。
- 租约过期：后台扫描标为 Reconciling，拒绝旧持有者的新状态更新；待核查工作继续占用容量，不能自动重新执行。
- 进程退出未确认：保存 Reconciling 与运行清单；相同完成请求可重复确认，不能误释放服务端容量。
- Runner 重启：沿用稳定标识并补传文件；旧活动清单保留，不假定旧进程已经退出。完整对账与恢复调度是 M5 的工作。
- 过期或冲突的本地回传文件移入 spool/rejected 供核查，不静默删除。
- 存储用量异步采样，SQLite 大小包含主文件、WAL、SHM，读取失败返回 null；界面不能将其显示为 0。

M1 阶段不开放任务发布/执行/交付业务端点。后续 M2 已补齐配置页面、两类仓库分支发现、检出与工作区组件，见 [M2 说明](m2-repositories-and-settings.md)。未实现的工作种类不会被 Runner 领取。

## 已执行的检查

真实 SQLite 检查覆盖迁移与 WAL、重开连接读取、版本冲突、事务回滚、并发领取唯一性、唯一展示号、事件/完成去重、超时快照、Agent 并发和分配保留容量。完成策略注入数据库约束错误后，任务状态、事件和下一工作全部回滚。

实际 API/Runner 已完成保存 Claude 配置、发起探测、ACP v1 协商与结果持久化，结束后进程、spool 和已确认运行清单清理正常。另已模拟 API 中断、离线结果写盘、API 重启后补传，以及 Runner 重启后的重复事件确认和稳定标识检查。测试源码、脚本和原始报告按用户要求保留本地且由 Git 忽略。

实现依据：[SQLite 事务](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/transactions)、[EF Core SQLite 限制](https://learn.microsoft.com/en-us/ef/core/providers/sqlite/limitations)。
