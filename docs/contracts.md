# M0 通信契约

版本：0.2，2026-11-29。实现来源为 `src/TaskOrchestration.Core/Contracts`。本节固定字段、状态和路由约定；M1 已开放配置、诊断操作、运行状态及 Runner 通信接口，列表见 [M1 说明](m1-foundation.md)。任务业务接口仍在对应阶段开放。

## 类型与字段

JSON 字段采用 camelCase，枚举使用与 C# 同名的字符串（例如 `WaitingInput`、`Svn`），禁止整数枚举。业务 ID 使用 UUID 字符串，任务 `id` 与面向人的 `displayNumber` 分开。日期使用带时区的 ISO 8601 UTC。

事件游标 `eventId`、文件字节数以十进制字符串传输，避免 JavaScript 大整数精度损失。分页使用 `page`、`pageSize`、`totalCount`；事件使用 `after` 游标、`nextCursor`、`hasMore`。看板按列携带游标，失败和取消在列表/筛选中保留。

| 类型 | 用途 |
| --- | --- |
| ProjectDto / BranchReference / SvnBranchLayout | 一个项目一个 Git 或 SVN 仓库；分支保留类型、稳定 key 和实际位置 |
| AgentProfileDto / AgentCapabilitySnapshot | 启动参数数组、环境、Agent 角色和业务描述；协商能力保留原始 JSON |
| RuntimeSettingsDto / RuntimeStatusDto | 可修改配置与只读实际状态分开；未知空间大小为 null |
| TaskDto / TaskCardDto / TaskDetailDto | 任务身份、需求、状态、候选成果、展示状态和当前允许操作 |
| TaskInputDto / RunDto | 输入投递状态、运行代次、有效配置快照与恢复所需信息 |
| TaskEventDto / ArtifactDto / FileChangeDto | 可去重事件、成果版本和变更条目；重放显式标记 |
| WorkItemDto / LeaseReference | 允许无 TaskId 的诊断工作；租约绑定 Runner、代次及令牌 |

前端类型由 `tools/TaskOrchestration.ContractGenerator` 从 C# 反射生成，文件为 `web/src/api/contracts.generated.ts`。`--check` 仅比较不写入，用于检查契约漂移。生成器不输出 HTTP 实现或业务规则，后续端点可以另外提供 OpenAPI。

## 状态与操作

| 看板列 | 任务状态 |
| --- | --- |
| Unassigned / 待分配 | Submitted、Dispatching |
| Queued / 排队中 | Queued |
| Running / 执行中 | Running、Verifying、Delivering |
| WaitingInput / 等待输入 | WaitingInput |
| Ready / 待交付 | Ready |
| Completed / 已完成 | Completed |

Failed、Cancelled 的列为空，不伪装成 Completed。取消请求与任务状态独立保存，运行进入 Cancelling；确认停止前不修改为 Cancelled。交付不确定使用 `DeliveryStatus.Uncertain`，保留 Delivering 并等待核查，不能直接重试提交。

`TaskPresentation` 根据业务状态、取消进度和交付状态给出 `AllowedActions`，没有用户权限判断。Ready 允许发起交付，但服务端仍须检查需求版本、成果版本和未验证条件确认；这些校验在 M4 接入。取消中和交付不确定期间不提供再次修改操作。

## 幂等、冲突与错误

创建、输入和操作请求携带 UUID `operationId`，重试同一逻辑操作必须沿用。修改携带 `expectedVersion`，服务端条件更新；旧版本返回 HTTP 409 和 `currentVersion`。交付、继续修改还携带 `requirementVersion` 与 `artifactId`。同一操作 ID 携带不同内容应返回冲突，不能覆盖已记录事实。

错误采用 RFC 9457 Problem Details 字段，加 `code`、`traceId`、可选 `currentVersion` 和字段校验 `errors`。例如 `version_conflict`、`lease_stale`、`agent_start_failed`、`acp_disconnected`。错误信息不应包含凭据或整份进程环境。

固定路由集中在 `ApiRoutes`，与设计第 11 节对应。未实现的路由返回 404。配置 POST/PUT 使用 `SaveConfigurationRequest<T>`，外层为 operationId、expectedVersion、value；探测与分支刷新使用 `StartOperationRequest`。M1 额外开放 GET `/api/agent-profiles/{id}/probe` 读取最近探测的版本与结果。

## Runner 通信

1. `POST /api/runner/work/claim` 携带 RunnerId、支持的工作类型及可用槽位，返回工作、配置快照和租约。
2. `POST /api/runner/heartbeat` 携带活动工作的租约、运行状态、PID 和进程启动时间；响应逐条确认租约续期。
3. `GET /api/runner/work/{id}/control` 使用 `runnerId`、`generation`、`leaseToken` 查询参数校验归属，返回取消请求和待投递输入。
4. `POST /api/runner/events` 每项有 `sourceEventId` 和租约；响应只确认已持久化/已存在的来源 ID。
5. `POST /api/runner/work/{id}/inputs/ack` 区分 Sent、Acknowledged、Uncertain，避免把发送成功当作已处理。
6. `POST /api/runner/work/{id}/complete` 校验租约、代次、幂等操作和进程退出证据，然后原子保存状态与下一工作。

租约是执行归属证据，不是用户认证。过期租约不能提交状态，过期也不能单独证明原进程退出。API 是唯一业务 SQLite 访问方。

SignalR `/hubs/tasks` 留待 M3；先持久化再推送，前端按事件游标补取与去重，不以连接通知作为唯一事实。

## M2 诊断与缓存补充

- `GET /api/projects/{id}/branches` 返回当前项目配置版本的真实缓存；保存项目即失效。`operationId` 指向同版本最近的刷新操作。查询结果由 Runner 回传，API 不启动 CLI。
- `GET /api/agent-profiles/{id}/probe-operation` 返回 `AgentProbeOperationDto` 或空值：`configurationVersion` 与 `operation`。刷新页面后仍可追踪已排队/运行的探测。
- `GET /api/agent-profiles/{id}/probe` 继续返回最后一次有效探测结果。界面比较 `configurationVersion` 与 Agent 当前 `version` 判断过期；较早操作迟到不覆盖较新的结果。
- 工作区准备、检查与归属当前为内部组件，M3 通过有效执行租约接入，不提供脱离工作队列的手工执行接口。