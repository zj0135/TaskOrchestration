# TaskOrchestration 第一版设计文档

版本：0.5  
日期：2026-11-29  
状态：结合 7 张页面原型的首版开发基线；M0 工程/ACP、M1 持久化/调度与 M2 双仓库/配置页面已完成。  
实施任务：[tasks.md](tasks.md)

本次更新：保留原型、页面、状态与分步实施设计，补充 M0 接入基线和 M1 的 SQLite、配置 API、持久化队列及 Runner 实现。原型用于确定视觉与交互布局，图中的示例数据和生成错误不作为业务事实。说明见 [ACP 接入记录](acp-integration.md)、[M1 持久化与调度](m1-foundation.md) 和 [M2 双仓库与配置页面](m2-repositories-and-settings.md)。

## 1. 目标与范围

构建一个团队共享的 Agent 任务执行平台。使用者在网页中选择项目和分支、发布开发需求，平台通过分配 Agent 选择执行 Agent，在独立工作区推进任务，并提供进展、代码变更、验证结果和交付入口。

第一版聚焦软件开发任务，覆盖 Git 和 SVN 两种仓库，通过 ACP（Agent Client Protocol）接入已有 Agent 工具。

### 1.1 已确定的产品约束

| 项目 | 首版约定 |
| --- | --- |
| 使用方式 | 团队共享 Web 平台，支持多人同时访问和发布任务 |
| 登录与权限 | 不实现用户认证、成员体系、角色或权限控制 |
| 信息可见性 | 所有任务、看板、详情和系统配置共享可见、可操作 |
| 项目管理 | 系统配置中管理多个项目，首版一个项目对应一个仓库 |
| 发布任务 | 选择项目、选择对应分支、填写需求和验收条件 |
| 仓库类型 | 首版同时完整支持 Git 和 SVN |
| Agent 接入 | 通过 ACP 连接已有 Agent 工具 |
| 工作区 | 每个任务拥有独立工作区，同一工作区同时只有一个有效执行者 |
| 数据库 | 首版使用 SQLite；后续根据数据量、写入压力和部署需求迁移 |

发布者可填写展示名称作为任务备注，但该名称不是身份凭据，也不参与访问限制。仓库和外部 Agent 自身需要的凭据由执行环境配置，与平台用户登录无关。

### 1.2 核心功能

1. 配置项目、仓库、分支规则、环境准备命令和验证命令。
2. 配置分配 Agent 与执行 Agent，包括 ACP 启动方式和能力描述。
3. 发布任务，由分配 Agent 选择合适的执行 Agent。
4. 排队执行多个任务，分别准备 Git 或 SVN 工作区。
5. 展示执行进度、Agent 输出、工具活动和阻塞原因。
6. 支持补充要求、取消执行、失败重试和原任务继续修改。
7. 收集代码变更、运行验证、展示成果并交付到仓库。
8. 保存任务与运行记录，服务重启后可以恢复调度并核实执行状态。

首版以一个任务对应一个主要执行 Agent 为基础，支持多个独立任务并行。复杂任务依赖图、跨任务自动拆解协作、多租户、权限体系和多机资源管理作为后续扩展。已有 Agent 工具内部的子 Agent 能力由该工具管理。

## 2. 技术选型

| 层次 | 技术 | 说明 |
| --- | --- | --- |
| 后端语言与运行时 | C# / .NET 10 | 使用仍受支持的 10.x 补丁版本 |
| Web 服务 | ASP.NET Core 10 Web API | REST 接口、任务编排、配置管理 |
| 执行服务 | .NET Worker Service | 独立 Runner 进程，运行 ACP Agent 和仓库命令 |
| 数据访问 | EF Core 10 | 使用 Microsoft.EntityFrameworkCore.Sqlite Provider |
| 数据库 | SQLite | 单 API 实例、本机数据库文件、WAL 模式 |
| 后台处理 | BackgroundService + 数据库持久化工作队列 | 内存 Channel 仅辅助唤醒和缓冲 |
| 实时通信 | ASP.NET Core SignalR | 前端接收状态与执行事件 |
| Agent 协议 | ACP v1 基础能力 + 能力协商 | stdio 双向 JSON-RPC；可选能力按实际协商使用 |
| ACP SDK | AgentClientProtocol 0.1.5 协议模型 + 平台传输层 | 封装在 IAgentClient 后；M0 已验证 Claude ACP，详见第 15 节 |
| 仓库接入 | Git CLI、SVN CLI | 分别实现仓库适配器 |
| 前端 | Vue 3 + TypeScript + Vite | 使用 Composition API 和单文件组件 |
| 前端配套 | Vue Router、Pinia、Element Plus | 路由、界面状态、表单和表格 |
| 文件存储 | 本机持久化目录 | 附件、工作区、日志分片和交付物 |
| 验证工具 | .NET 测试框架、Vitest，必要的浏览器端到端测试 | 聚焦协议、状态转换、恢复和仓库操作 |

首版采用模块化后端，部署为 API 与 Runner 两个进程。前端构建后可由 API 托管，平台使用一个访问地址。M0 已验证 Windows x64 和 Claude ACP；使用现有 .NET 11 SDK 编译 net10.0，运行目标仍为 .NET 10。其他操作系统与项目开发环境在后续接入中验证。

## 3. 总体架构

```mermaid
flowchart TB
    WEB[Vue Web 界面] <-->|REST / SignalR| API[ASP.NET Core API]
    API --> CORE[任务编排核心]
    CORE <--> DB[(SQLite)]
    CORE --> QUEUE[持久化工作队列]
    RUNNER[.NET Worker Runner] <-->|领取工作 / 心跳 / 回传事件| API
    RUNNER <-->|ACP| ROUTER[分配 Agent]
    RUNNER <-->|ACP| WORKER[执行 Agent]
    RUNNER --> SCM[Git / SVN Adapter]
    SCM --> WORKSPACE[任务工作区]
    WORKER --> WORKSPACE
    RUNNER --> ARTIFACT[验证与成果收集]
    ARTIFACT --> API
```

### 3.1 API 与编排核心

- 管理项目、Agent 配置、任务及任务输入。
- 校验分配 Agent 输出，将有效方案转换为执行工作。
- 管理任务状态、持久化队列、执行归属、重试和交付记录。
- 提供任务快照、事件查询和实时通知。
- 统一访问 SQLite，并在同一事务中保存相关状态与待执行工作。

### 3.2 Runner

- 从 API 领取工作，定期上报心跳与执行状态。
- 启动分配 Agent 或执行 Agent，建立 ACP 会话。
- 准备仓库、执行初始化命令、管理任务工作目录。
- 收集输出、处理取消、回收子进程并保存本地运行清单。
- 执行验证、收集成果、完成指定的仓库交付操作。
- API 暂时不可用时，在本机持久化待回传事件；恢复后去重补传。

Runner 不直接访问业务数据库。首版只需一个 Runner，内部用并发槽位运行多个任务。Runner 标识用于定位执行实例，不是用户认证机制。

### 3.3 Agent 职责

| 角色 | 输入 | 输出 |
| --- | --- | --- |
| 分配 Agent | 需求、项目说明、候选 Agent 的能力描述 | 选择的 Agent、分配理由，或一个明确的澄清问题 |
| 执行 Agent | 需求版本、工作区、项目约定、验收条件及后续输入 | 代码修改、结构化报告、问题与验证线索 |

分配 Agent 判断适合由谁执行，调度器依据可用容量决定何时执行。任务状态由编排核心根据报告和实际证据更新。Agent 的一轮对话结束不直接等于任务完成。

## 4. 项目与 Agent 配置

### 4.1 项目配置

| 字段 | 含义 |
| --- | --- |
| Id / Name / Description | 项目标识、名称和说明 |
| RepositoryType | Git 或 Svn |
| RepositoryUrl | Git 远程仓库地址，或 SVN 项目根地址 |
| DefaultBranch | 默认 Git 分支，或默认 SVN 分支路径 |
| SvnBranchLayout | SVN 主干路径、分支目录或显式分支映射 |
| SetupCommands | 工作区初始化命令及超时 |
| ValidationCommands | 构建、测试、检查命令及超时 |
| Instructions | 技术栈、开发约定和交付要求 |
| CandidateAgentProfileIds | 本项目可供分配选择的 Agent 配置集合 |
| DeliverySettings | 目标分支或路径、交付模式及提交说明模板 |
| Version | 配置版本，运行时记录所用配置快照 |

命令配置显式记录可执行程序、参数数组和工作目录；需要 Shell 脚本时显式指定 Shell。后台数据库事务不包含命令执行或网络访问。

项目变更默认影响后续运行。已经启动的运行保留项目配置、Agent 配置和需求的版本快照，重试时明确记录使用的版本。

### 4.2 SVN 分支选择

SVN 的分支通常对应仓库目录，布局由项目约定，因此同时支持常见布局与显式映射。例如：

```json
{
  "name": "项目 B",
  "repositoryType": "Svn",
  "repositoryUrl": "https://svn.example.com/repos/project-b",
  "svnBranchLayout": {
    "trunkPath": "trunk",
    "branchesPath": "branches",
    "explicitBranches": [
      { "name": "特殊维护线", "path": "maintenance/stable" }
    ]
  },
  "defaultBranch": "trunk"
}
```

Git 分支列表来自远程分支查询；SVN 分支列表按配置的目录和映射生成。分支接口返回稳定标识、展示名称和仓库定位信息，不能只保存展示名称。

### 4.3 AgentProfile

| 字段 | 含义 |
| --- | --- |
| Id / Name / Role | 配置标识、名称、Dispatcher 或 Worker 角色 |
| Executable / Arguments | ACP Agent 的启动程序和参数 |
| Environment | 所需环境设置或执行环境中的配置引用 |
| CapabilityDescription | 擅长的技术栈、任务类型和使用条件 |
| Instructions | 角色指令、任务处理约定 |
| SessionOptions | 经 Agent 支持的模型、模式等会话选项 |
| MaxConcurrency | 此配置允许的并发运行数 |
| Timeouts | 可选的启动、取消、执行超时覆盖；未填写时继承运行设置 |
| Version / Enabled | 配置版本与是否参与新任务分配 |

业务能力描述由平台维护；协议能力来自 ACP 初始化结果。协议能力不能代表 Agent 是否擅长某种业务。会话选项必须检查实际支持情况，不能假定所有 Agent 有相同的模型选择接口。

Agent 配置页的能力标签由配置中的 `CapabilityTags` 保存，供展示与候选检索使用。测试连接记录 Agent 配置版本、执行节点、探测时间、成功或失败原因及协商能力；它反映最近一次探测结果，不表示 Agent 有一个永久在线连接。修改启动配置后，旧探测结果标记为过期。

系统记录一个 `DispatcherAgentProfileId`。创建首个启用的分配 Agent 时可自动设为默认；存在多个配置时，在 Agent 配置页选择默认分配 Agent 并显示“默认”标记。发布任务仍可成功入队，若没有有效默认分配 Agent，任务显示配置阻塞原因，配置完成后再调度，不能静默随机选择。

### 4.4 运行设置与运行状态

运行设置是有版本号的全局单例配置，由 API 持久化。首版使用下表作为可修改的初始建议值；原型中的运行数量、存储容量和时间均由实际状态替换。

| 字段 | 页面文案 | 初始建议值 | 校验与作用 |
| --- | --- | --- | --- |
| MaxConcurrentRuns | 最大并发运行数 | 4 | 正整数；约束活跃执行槽位总数 |
| DispatcherReservedSlots | 分配任务保留槽位 | 1 | 整数，`0 <= 值 < 总并发`；包含在总并发中，总并发为 1 时必须为 0 |
| TransientRetryLimit | 暂时性故障重试次数 | 3 | 非负整数；不包括首次尝试，仅针对可重试故障 |
| AgentStartupTimeoutSeconds | Agent 启动超时 | 60 秒 | 正整数；启动和 ACP 初始化阶段的时限 |
| RunTimeoutMinutes | 单次运行时限 | 60 分钟 | 正整数；累计本次运行的活跃处理时间，等待输入不计入，恢复不能清零 |
| CancellationGraceSeconds | 取消等待时间 | 30 秒 | 正整数；超过后进入进程终止与退出核实 |
| CompletedWorkspaceRetentionDays | 完成任务的工作区保留时间 | 7 天 | 正整数；从任务完成时间计算 |
| FailedWorkspaceRetentionDays | 失败任务的工作区保留时间 | 14 天 | 正整数；从最近失败时间计算，须已保存恢复材料 |
| AutoCleanupWorkspaces | 自动清理到期工作区 | 开启 | 只清理符合回收条件的工作区 |
| Version | 配置版本 | 递增 | 保存时检查预期版本，拒绝覆盖他人的未读修改 |

保存后的总并发和分配保留槽位影响后续领取；降低上限不会强行终止活动运行。时限和重试策略按每次新运行生成的有效配置快照生效；AgentProfile 的显式超时覆盖优先于全局默认。保留时间在下一次清理扫描使用。

分配运行可以使用任一空闲槽位，普通执行工作最多占用 `总并发 - 分配保留槽位` 个槽位；验证和交付命令也计入普通执行容量。连接探测等诊断操作同样受普通容量约束并展示排队状态。不存在可无限启动的后台工作旁路。

运行状态是只读查询：Runner 在线状态、最后心跳、活动工作数量、排队任务数量、当前任务链接、SQLite 大小、工作区和交付物占用、各存储路径及采样时间。数据库大小展示口径包含主文件、WAL 和 SHM；文件占用异步采样，未知值显示“未获取”，不能用 0 代替错误。

首版建议心跳间隔 5 秒、在线状态超时 20 秒、工作租约 60 秒，作为部署参数统一配置。显示离线不自动导致重派，执行归属核查遵循第 10 节。浏览器连接状态与 Runner 心跳状态分别表示，侧栏“执行服务”使用 Runner 状态。

## 5. 领域模型

首版把原始需求直接保存在任务中，不单独建立需求管理子系统。

| 对象 | 主要内容 |
| --- | --- |
| Project | 项目和仓库配置 |
| AgentProfile | 可选择的 Agent 配置 |
| RuntimeSettings | 全局调度、执行时限与工作区保留设置及版本 |
| TaskItem | 项目、分支、需求、验收条件、需求版本、业务状态 |
| TaskInput | 补充要求、澄清回答、返工意见及投递状态 |
| Run | 一次 Agent 执行尝试，区分分配与实施，记录会话和工作区 |
| WorkItem | 待执行的分配、实施、验证、交付、分支查询或连接探测操作 |
| Workspace | 所属任务、工作区代次、仓库引用、基准、占用运行和回收状态 |
| TaskEvent | 按序保存的状态、进展、工具活动和错误 |
| Artifact | 代码变更、报告、文件、验证证据与仓库交付结果 |
| Attachment | 发布前暂存或已绑定任务的输入文件，记录名称、位置、长度和校验值 |

关系约定：一个项目有多个任务，一个任务有多次运行；每个运行绑定明确的配置和需求版本。一次运行可以包含多个 ACP 对话轮次。

关键字段建议：

```text
TaskItem
  Id, DisplayNumber, ProjectId, Title, Description, AcceptanceCriteria
  SourceBranch, RequirementVersion, Status, WaitingReason
  SelectedAgentProfileId, CurrentRunId, Version
  CreatedAtUtc, UpdatedAtUtc

Run
  Id, TaskId, Role, Attempt, AgentProfileId, RunnerId
  SessionId, WorkspaceId, WorkspacePath, BaseRevision
  RequirementVersion, ConfigurationSnapshot
  Status, StartedAtUtc, FinishedAtUtc, LastHeartbeatAtUtc
  ActiveElapsedMilliseconds, LastAcknowledgedInputId, ErrorCode, ErrorMessage

WorkItem
  Id, TaskId, Kind, Generation, Status, AvailableAtUtc
  IdempotencyKey, LeaseOwner, LeaseToken, LeaseExpiresAtUtc
  RunId, Payload, Result, RetryCount, LastError, Version

TaskEvent
  EventId, TaskId, RunId, Type, Payload, CreatedAtUtc
  SourceEventId
```

业务标识由应用生成；`DisplayNumber` 是事务中分配并唯一索引的可读任务号，例如 T-1042，不能使用未加并发约束的 `MAX + 1`。事件使用数据库中的递增编号作为查询游标。`Version` 是应用维护的并发版本，更新时校验旧值。`BaseRevision` 使用字符串存储，具体语义由仓库类型决定。

分支查询和 Agent 探测同样在 Runner 上执行，并复用持久化工作分发；这些 WorkItem 的 TaskId 可以为空，直接关联对应配置和版本，结果不产生任务卡片。Runner 的最近心跳、能力和探测结果另作运行元数据保存，不建立多机资源管理子系统。

任务输入和仓库交付操作都需要稳定的幂等标识。外部操作的标识应绑定任务、成果版本和目标，重试时沿用，不能因为创建新 Run 就生成一次新的逻辑提交。

## 6. 任务流程与状态

### 6.1 正常流程

1. 用户选择项目和分支，提交需求、验收条件及附件。
2. API 在一个事务中创建任务、初始事件和待分配 WorkItem。
3. Runner 领取分配工作，通过 ACP 调用分配 Agent。
4. API 校验分配结果；信息不足则进入等待输入，否则创建实施工作。
5. Runner 领取实施工作，解析所选分支当前版本并保存 `BaseRevision`，准备工作区。
6. Runner 完成初始化，通过 ACP 建立会话并发送任务上下文。
7. 执行期间保存进展、工具活动和输入投递记录。
8. Agent 提交候选成果；Runner 收集变更并运行项目验证命令。
9. 不满足要求则在限定次数内返工；满足条件则进入待交付。
10. 按项目交付模式执行仓库交付，记录最终版本；达到交付要求后任务完成。

发布时选择分支，首次准备代码时确定具体起始版本。之后的恢复沿用已有工作区和基准；需要改用更新代码时，记录新基准及新的验证结果。

### 6.2 任务状态

| 状态 | 含义 |
| --- | --- |
| Submitted | 已接收，等待整理与分配 |
| Dispatching | 分配 Agent 正在处理 |
| Queued | 已确定执行 Agent，等待执行容量 |
| Running | 正在准备工作区或执行开发任务 |
| WaitingInput | 等待澄清、资源或其他明确输入，记录等待原因 |
| Verifying | 正在检查候选成果并执行验证 |
| Ready | 成果达到交付条件，可查看和交付 |
| Delivering | 正在写入仓库或生成约定交付物 |
| Completed | 达到任务约定的交付要求 |
| Failed | 当前推进失败，需要重试、修改配置或补充信息 |
| Cancelled | 已取消，执行工作已经停止或确认未启动 |

Run 单独记录 Preparing、Running、Waiting、Finished、Failed、Interrupted、Cancelling、Cancelled 等执行状态。用户发起取消后，先记录取消请求和 Cancelling 进度，确认进程停止后再把任务标记为 Cancelled。

补充要求通过 TaskInput 保存。会影响目标或验收条件的修改递增需求版本；旧成果可以保留，但不能直接满足新版本需求。已完成任务收到明确的继续修改操作时，保留历史交付并创建新的执行代次。

### 6.3 完成判定

完成判定至少关联：需求版本、具体代码或成果版本、修改清单、验证执行结果和交付结果。

ACP 的 `session/prompt` 返回仅表示本轮结束。缺少交付证据时，平台应继续收集信息、请求 Agent 补充报告，或记录未完成原因。验证循环和补充报告循环都有次数上限。

项目没有配置自动验证命令时，界面明确展示哪些条件尚未自动验证，并允许使用者确认成果。默认交付模式建议为手动触发，所有访问者均可操作；项目可以配置满足检查后自动交付。

## 7. ACP 接入设计

### 7.1 边界与接口

平台是 ACP Client，已有 Agent 工具是 ACP Agent。接入代码封装在 Infrastructure/Acp，通过 `IAgentClient` 向 Runner 暴露平台需要的功能。

```text
IAgentClient
  InitializeAsync
  CreateSessionAsync
  LoadSessionAsync       // 仅在协商能力允许时
  PromptAsync
  CancelAsync
  SessionEvents         // 流式消息、计划、工具活动等
  DisposeAsync
```

启动进程和回收进程由进程管理组件负责，与 ACP 消息编码解耦。首版以 ACP v1 stdio 为基础，协议协商结果记录在 Run 中。M0 锁定 AgentClientProtocol 0.1.5 的协议模型，并用平台传输层补齐取消、EOF 和反向回调处理，详见 [ACP 接入记录](acp-integration.md)。[ACP 官方概览](https://agentclientprotocol.com/protocol/v1/overview)、[社区 SDK 列表](https://agentclientprotocol.com/libraries/community)

### 7.2 连接生命周期

```text
启动进程
  → initialize / 能力协商
  → 完成 Agent 所需的预配置认证
  → session/new 或可支持的 session/load
  → session/prompt
  → 持续处理 session/update 与 Agent→Client 请求
  → 本轮结束，检查成果或等待下一轮输入
  → 结束会话并回收进程
```

Agent 所需的预配置认证是外部工具运行条件，不增加平台登录页面。无法启动的配置应给出明确的环境诊断。

stdio 使用 UTF-8、逐行 JSON-RPC 消息；stdout 只用于协议，stderr 单独作为运行日志。等待 prompt 返回时仍须持续读取消息并处理反向请求，避免相互等待。[ACP 传输规范](https://agentclientprotocol.com/protocol/v1/transports)

只声明已经实现的客户端能力，按协商结果处理文件、终端和工具确认等回调。工具确认行为采用运行配置约定，不引入平台用户权限系统。协议不自动提供操作系统隔离。

### 7.3 平台结构化约定

分配 Agent 的输出至少包含：`agentProfileId`、`reason`，或 `question`。平台校验结构、候选配置是否有效及项目是否适用；无效输出有限次纠正，失败后在看板显示原因。

执行 Agent 的成果报告至少包含：`outcome`、`summary`、`artifacts`、`validation`、`blockers`。首版可通过约定的任务报告文件或最终结构化输出交付，由 Runner 校验和转换。

上述结构属于平台与 Agent 的工作约定，不是 ACP 自带的任务分配或完成协议。报告中的测试通过结论需要对应实际命令、退出码和代码版本。

### 7.4 输入、取消和恢复

- 同一会话串行提交 prompt。普通补充信息先入队，在允许的下一轮投递；不假定所有 Agent 都支持执行中插入新 prompt。
- 紧急停止先发送 `session/cancel`，等待取消结果；超时后由 Runner 终止进程及关联子进程，并核实退出。
- 支持会话加载的 Agent 可尝试恢复；否则创建新会话，提供需求、工作区状态、上次成果和未完成事项。
- 更换 Agent 工具时使用平台交接材料，不能假定不同工具的会话格式互通。
- 加载会话产生的历史重放与实时输出分开处理，避免把历史报告再次当成新的完成或交付指令。
- 输入发生通信中断时记录投递不确定性，恢复前核查会话和工作区；不承诺跨故障的 prompt 恰好执行一次。

## 8. Git 与 SVN 工作区及交付

### 8.1 仓库适配接口

```text
IRepositoryAdapter
  ListBranchesAsync
  ResolveRevisionAsync
  PrepareWorkspaceAsync
  GetStatusAsync
  CollectChangesAsync
  PrepareDeliveryAsync
  DeliverAsync
  InspectDeliveryAsync
```

GitRepositoryAdapter 与 SvnRepositoryAdapter 各自实现仓库语义，公共接口传递带类型的仓库引用、版本和变更清单。不同系统的远程提交行为不强行映射为同一种本地 commit 操作。

| 能力 | Git | SVN |
| --- | --- | --- |
| 分支定位 | 远程分支引用 | 项目配置中的目录路径 |
| 起始版本 | commit ID | revision 与具体路径 |
| 独立工作区 | 独立 clone，或仓库缓存加独立 worktree | 独立 checkout 工作副本 |
| 中间成果 | 本地修改或本地提交 | 工作副本修改与平台保存的变更成果 |
| 默认交付目标建议 | 推送独立任务分支 | 提交用户选择的分支路径 |
| 交付结果 | 分支、commit ID，可选 PR 链接 | 提交 revision 和路径 |

Git worktree 适合共享对象存储并保留独立工作目录；SVN 通过指定路径和 revision 创建工作副本。[Git worktree](https://git-scm.com/docs/git-worktree)、[SVN checkout](https://svnbook.red-bean.com/en/1.8/svn.ref.svn.c.checkout.html)

### 8.2 工作区生命周期

一个任务的工作区由平台管理并借给当前 Run 使用。任务重试可以沿用已有工作区；全新重跑、执行节点更换或旧执行者状态不明时，使用新的工作区代次。

Git 任务从所选分支的确定提交创建独立任务分支，例如 `task/<task-id>`。SVN 任务从所选路径检出到独立目录，首版不要求为每个任务在远端创建分支。

初始化完成前不调用实施 Agent。初始化失败应保存命令、退出码和输出。验收期间保留工作区，回收由明确的保留策略或清理操作触发，不能删除仍被运行引用的目录。

### 8.3 变更收集

以任务基准版本为依据收集完整成果，不能仅依赖工作区是否 dirty：Git Agent 可能已经创建本地提交，仍须收集基准至当前提交的差异和未提交修改。

变更清单覆盖新增、修改、删除、重命名或复制、二进制文件以及 SVN 属性。文本 diff 用于展示，完整文件、属性和操作清单用于恢复与交付。SVN diff 可以显示工作副本和基准的差异，但不能把文本补丁当成全部交付数据。[SVN diff](https://svnbook.red-bean.com/en/1.8/svn.ref.svn.c.diff.html)

仓库使用 Git submodule 或 SVN externals 时，需要记录实际引用和版本。首次准备代码时识别这些依赖；未能解析或准备完成时明确报错，不能把不完整检出作为正常环境交给 Agent。

### 8.4 交付与冲突

交付由 Runner 的仓库适配器执行，任务 Agent 先产出候选成果。项目可配置自动交付，或由任意使用者在结果页面触发。

同一个仓库、同一个实际写入目标的交付在平台内串行化。Git 推送任务分支时记录目标引用；需要集成到共享分支时先处理新变更并重新验证。SVN 提交前更新目标工作副本、处理冲突、检查工作副本状态并重新验证。

平台外部开发者仍可能并发提交，适配器必须处理 non-fast-forward、out-of-date 和冲突。不能通过覆盖远端或忽略冲突来完成交付。

每次交付保存稳定操作标识、成果摘要、目标和返回版本。Git 可核对提交及远端引用；SVN 可在提交说明中带任务及操作标识，并结合路径、日志和变更内容核实。请求超时而结果不明时先查询，无法确认则保持交付待核实，不能直接重复提交。

### 8.5 工作区清理

自动清理仅覆盖已完成或已失败且超过保留时间的工作区。检查相关进程已退出、没有活动租约、没有未投递输入或待执行操作、没有交付待核实记录，并确认变更与必要恢复材料已进入成果存储后才能回收。

等待输入、待交付、验证中、交付中、取消尚未核实的工作区继续保留。失败任务尚未保存恢复材料时保留目录并显示清理未执行原因。清理采用先登记待回收、核查引用与进程、删除目录、登记结果的流程，服务重启后可继续核实。

数据库中的任务、事件和交付物不随工作区一起删除。已清理工作区的重试使用新代次，根据固定仓库版本及保存的变更恢复；恢复材料不充分时明确显示无法恢复的原因。已取消任务的自动保留策略留待后续确定，首版不自动清理这类工作区。

## 9. SQLite 持久化设计

### 9.1 访问方式

- 数据库位于 API 所在机器的本地持久化目录，例如 `data/db/task-orchestration.db`。
- 首版部署一个 API 实例，由 API 统一读写数据库；Runner 经 HTTP 接口访问业务状态。
- 使用 EF Core Migrations 管理结构，由 API 在开始接收任务前完成迁移。
- 启用 WAL；写事务保持简短，设置有限的锁等待及重试。WAL 支持读写并行，但仍只有一个同时写入者，数据库文件不放网络共享目录。[SQLite WAL](https://www.sqlite.org/wal.html)
- 每次业务操作使用独立 DbContext，不跨并行运行共享上下文。
- Git/SVN 命令、模型调用、文件上传均在数据库事务之外执行。

### 9.2 数据组织与索引

可查询业务字段使用普通列。Agent 配置快照和事件载荷可使用 JSON 文本；首版查询不依赖数据库专属 JSON 运算。

时间统一存 UTC，时长采用整数单位。应用自行维护并发版本，不依赖数据库自动生成的 rowversion。[EF Core SQLite 限制](https://learn.microsoft.com/en-us/ef/core/providers/sqlite/limitations)

建议的索引与约束：

| 对象 | 索引或唯一约束 |
| --- | --- |
| TaskItem | `(ProjectId, Status, CreatedAtUtc)` |
| WorkItem | `(Status, AvailableAtUtc)`、唯一 `IdempotencyKey` |
| Run | `(TaskId, StartedAtUtc)`，运行归属检查 |
| TaskEvent | `(TaskId, EventId)`，来源事件标识去重 |
| TaskInput | `(TaskId, CreatedAtUtc)`，客户端提交标识去重 |
| Artifact | `(TaskId, RunId)`，成果版本定位 |

高频 Agent 消息按短时间窗口或大小合并持久化，关键状态立即写入。大文件、完整构建输出和二进制成果放文件目录，数据库保存索引、摘要、长度及校验值。

### 9.3 持久化队列与事务

任务状态变化、对应事件和下一步 WorkItem 在同一事务提交。Runner 的领取接口通过条件更新检查待领取状态和 Version，依据影响行数判定领取成功，不能仅依靠进程内锁。

队列领取使用 SQLite 支持的事务与条件更新，具体实现位于持久化组件内。后续数据库 Provider 可以采用适合自己的领取方式，并保持相同的业务契约。

队列记录保存可执行时间、重试次数、租约和执行归属。内存队列丢失后，后台扫描仍能找回数据库中的待执行工作。

### 9.4 备份与后续迁移

数据库备份采用 SQLite 一致性备份方式，或停止写入、完成检查点并关闭连接后备份。备份和恢复应同时考虑附件、交付物及仍需保留的工作区，不能在数据库运行时仅复制主文件并假定完整。

后续迁移到其他关系数据库时：

1. 根据实际并发、写入等待和数据规模决定迁移时机。
2. 为目标 Provider 建立迁移和字段映射，验证关键查询、索引与队列领取行为。
3. 暂停领取新工作并完成或停止活动运行，停止业务写入，备份现有数据。
4. 导出并导入项目、任务、运行、事件与队列记录，保留标识、版本和文件引用。
5. 校验行数、关联、事件游标以及未完成工作的状态，进行恢复演练后切换。

EF Core 可以减少数据库依赖，但 Provider 更换仍需要迁移结构、数据和查询兼容性验证。未来增加 Provider 时维护对应迁移集，首版只实现 SQLite。[EF Core 多 Provider 迁移](https://learn.microsoft.com/en-us/ef/core/managing-schemas/migrations/providers)

## 10. 并发、故障与恢复

### 10.1 并发控制

并发限制包括 Runner 总槽位和各 AgentProfile 槽位。分配、开发、验证、交付及诊断工作按第 4.4 节计入资源使用，分配保留槽位包含在总并发中。

工作区写入权和执行租约绑定。等待用户输入时不继续占用活跃执行槽位；若 Agent 不支持空闲恢复，需要保存交接材料后回收进程。任何后台命令仍在工作时，应继续计入运行资源。

### 10.2 故障处理

| 故障 | 处理 |
| --- | --- |
| API 重启 | 从数据库恢复队列；与 Runner 对账活动运行，补传事件 |
| API 暂时不可达 | Runner 持久化输出，允许有界时间继续本地计算；暂停新的远端交付 |
| Runner 或 Agent 退出 | 记录 Interrupted；检查进程和工作区后恢复或新建运行 |
| Agent 启动失败 | 保存环境诊断，避免无上限重复启动 |
| 模型或网络暂时失败 | 有次数和退避限制的重试，核对是否已产生副作用 |
| 验证失败 | 保存证据，交回 Agent 有限次修复，耗尽后显示失败原因 |
| 交付结果不明 | 查询远端并核实，保持待核实状态 |
| 取消超时 | 终止并确认子进程退出；未确认前保留正在取消状态 |

### 10.3 租约失效与旧执行者

租约过期只说明执行归属需要核查，不能证明进程已经停止。平台必须拒绝旧 LeaseToken 对当前状态的更新，并在重用工作区前确认旧进程停止。

无法确认旧执行者时，将旧运行标记为待核查，新运行使用新工作区。数据库中的执行代次不能阻止旧进程写文件或访问远端，因此远端交付前还需重新检查执行归属并核实历史交付结果。

Runner 本地清单保存任务、运行、进程标识及启动时间、工作区和待回传事件，供进程重启后核查。采用所选操作系统的进程组或进程作业机制管理子进程；不能只通过 PID 判断进程身份。

## 11. API 与实时事件

接口路径为设计草案，具体 DTO 在实现时定义。

| 方法与路径 | 用途 |
| --- | --- |
| `GET /api/projects` | 查询项目 |
| `POST /api/projects` | 创建项目 |
| `PUT /api/projects/{id}` | 修改项目配置 |
| `GET /api/projects/{id}/branches` | 返回分支缓存、对应项目版本和更新时间 |
| `POST /api/projects/{id}/branches/refresh` | 创建 Runner 分支查询操作，返回 202 和 operationId |
| `GET /api/agent-profiles` | 查询 Agent 配置 |
| `POST /api/agent-profiles` | 创建 Agent 配置 |
| `PUT /api/agent-profiles/{id}` | 修改 Agent 配置 |
| `POST /api/agent-profiles/{id}/probe` | 在 Runner 探测已保存配置，返回 202 和 operationId |
| `GET /api/operations/{id}` | 查询分支刷新或 Agent 探测的进展与结果 |
| `GET /api/settings/runtime` | 获取运行设置和配置版本 |
| `PUT /api/settings/runtime` | 保存运行设置和默认分配 Agent 引用，检查预期版本 |
| `GET /api/runtime/status` | Runner 状态、容量、排队任务、存储占用与采样时间 |
| `POST /api/attachments` | 上传并暂存需求附件，返回 attachmentId |
| `GET /api/attachments/{id}/content` | 访问已登记附件内容 |
| `GET /api/tasks` | 分页、筛选任务 |
| `POST /api/tasks` | 发布任务，返回任务标识 |
| `GET /api/tasks/{id}` | 任务详情与当前状态 |
| `GET /api/tasks/board` | 按相同筛选返回各列计数、卡片和分列分页游标 |
| `POST /api/tasks/{id}/inputs` | 补充要求、回答问题或发起继续修改 |
| `POST /api/tasks/{id}/cancel` | 请求取消 |
| `POST /api/tasks/{id}/retry` | 发起新的运行尝试 |
| `POST /api/tasks/{id}/deliver` | 触发成果交付 |
| `GET /api/tasks/{id}/events?after={eventId}` | 按游标补取事件 |
| `GET /api/tasks/{id}/artifacts` | 查询成果与报告 |
| `GET /api/tasks/{id}/runs` | 查询运行历史、配置和需求版本、失败原因 |
| `GET /api/tasks/{id}/changes?artifactId={id}` | 查询指定成果版本的文件清单与统计 |
| `GET /api/tasks/{id}/validation?artifactId={id}` | 查询绑定成果版本的验证结果 |
| `GET /api/artifacts/{id}/diff?fileId={fileId}` | 获取受大小限制的文件差异，包含二进制或属性变化标记 |
| `GET /api/artifacts/{id}/content` | 下载完整报告或成果文件 |
| `POST /api/runner/work/claim` | Runner 领取工作 |
| `POST /api/runner/heartbeat` | 上报心跳与活动运行 |
| `POST /api/runner/events` | 批量回传执行事件 |
| `GET /api/runner/work/{id}/control` | 查询当前租约、取消请求及待投递输入 |
| `POST /api/runner/work/{id}/inputs/ack` | 回报输入投递进度，区分已交给会话和确认处理 |
| `POST /api/runner/artifacts` | 注册并上传完成的成果，服务端校验长度与摘要 |
| `POST /api/runner/work/{id}/complete` | 完成阶段工作并提交结果 |

创建、重试、继续修改和交付请求携带幂等标识。更新任务或配置时携带预期版本，发生并发修改时返回冲突及最新版本。

分支刷新及连接探测通过 Runner 执行，API 不为这些页面操作直接启动 CLI。项目切换后前端清空原分支，使用项目版本和请求标识丢弃迟到响应；分支未成功加载时不能提交旧项目的分支。Agent 探测针对已保存版本，存在未保存修改时先提示保存。

上传、文件差异和日志查询提供大小上限、分页或截断标记及完整下载入口。发布任务携带已上传的 attachmentIds，任务创建事务负责绑定；未绑定的暂存附件按保留期清理。

看板卡片和列表 DTO 至少包含：Id、DisplayNumber、Title、ProjectName、RepositoryType、SourceBranch、Status、DisplayStage、SelectedAgentName、LatestProgress、WaitingReason、UpdatedAtUtc、Version。任务详情额外返回 AllowedActions、CancelRequested、需求版本、成果版本、验证摘要和事件游标。AllowedActions 表示当前状态支持的业务操作，不表示用户权限。

交付和继续修改请求携带 TaskVersion、RequirementVersion 与 ArtifactId。提交前再次核对当前版本，避免用户浏览旧成果期间的新输入被忽略。Ready 的候选成果尚有未自动验证条件时，展示“待确认”，由用户明确确认后才能按项目要求交付。

SignalR 端点建议为 `/hubs/tasks`，按看板或任务分组订阅，仅作为推送分组。事件在持久化后推送，推送失败不影响已保存事实；客户端凭 EventId 补取遗漏并去重。

首次加载和重连时协调快照、订阅与事件游标，避免查询快照和建立订阅之间漏事件。Pinia 保存当前页面状态和事件游标，数据库是任务状态来源。[SignalR](https://learn.microsoft.com/en-us/aspnet/core/signalr/introduction?view=aspnetcore-10.0)

## 12. 前端页面

### 12.1 原型索引与实现依据

以下 7 张原型均位于本目录，作为前端布局和视觉基线。实现时保留其信息层级与布局，使用实际数据和本文定义的业务状态。

| 编号 | 页面与原型文件 | 前端路由 | 主要布局 |
| --- | --- | --- | --- |
| P-01 | [任务看板](任务看板.png) | `/tasks` | 搜索筛选工具栏、六列任务看板、列表切换 |
| P-02 | [发布任务](发布任务.png) | `/tasks/new` | 左侧表单、右侧项目摘要、底部操作栏 |
| P-03 | [任务详情](任务详情.png) | `/tasks/:id` | 标题状态、四个页签、进展时间线、右侧上下文 |
| P-04 | [任务成果页面](任务成果页面.png) | `/tasks/:id/artifacts/:artifactId` | 文件列表、代码差异、成果与验证信息三栏 |
| P-05 | [项目配置](系统配置.png) | `/settings/projects` | 左侧项目列表、右侧编辑面板 |
| P-06 | [Agent 配置](<Agent 配置.png>) | `/settings/agents` | 左侧 Agent 列表、右侧编辑和连接探测 |
| P-07 | [运行设置](运行设置.webp) | `/settings/runtime` | 左侧参数分组、右侧 Runner 状态和存储信息 |

根路由跳转到 `/tasks`，`/settings` 跳转到项目配置。详情页签使用 `?tab=progress|changes|validation|runs`，筛选和视图选择使用 URL 查询参数，刷新与分享链接后保留页面状态。未知路由和资源不存在有明确提示及返回入口。

### 12.2 共用布局与视觉

- 桌面优先，按原型约 1672×941 的视口检查整体比例；同时覆盖 1440 和 1280 宽度的可用性。
- 左侧固定导航约 220–240px，顶部产品名称，主入口仅“任务看板”和“系统配置”。底部展示 Runner 的在线、离线或未知状态。
- 内容区顶部标题或面包屑，下方正文间距约 16–24px。浅灰白底、白色卡片、蓝色主按钮、细边框、约 8px 圆角和轻微阴影。
- 正文字号以 14–16px 为主；标题有明确层级；分支、路径、代码和日志使用等宽字体。
- 状态同时用颜色与文字：执行蓝、等待琥珀、成功绿、失败红、排队灰。所有页面统一 StatusBadge、RepositoryBadge 和按钮语义。
- 在较窄视口保留侧栏折叠能力；表单和设置页双栏可上下堆叠，看板保持列最小宽度并横向滚动，代码区域自行滚动。
- 首版使用桌面可用性作为验收重点，不增加独立移动端设计。输入控件有标签、键盘焦点和校验提示。

### 12.3 任务看板 P-01

顶部是标题和“发布任务”，工具栏支持任务编号或标题搜索、项目、Git/SVN 类型、状态筛选，以及刷新和看板/列表切换。卡片点击进入任务详情，不通过拖拽直接改变业务状态。

六列只是后端状态的展示分组，不压缩或替代业务状态：

| 看板列 | 后端状态 | 卡片阶段提示 |
| --- | --- | --- |
| 待分配 | Submitted、Dispatching | 等待分配、正在分配，或缺少分配配置的原因 |
| 排队中 | Queued | 等待执行资源 |
| 执行中 | Running、Verifying、Delivering | 准备工作区、开发、验证、交付等实际阶段 |
| 等待输入 | WaitingInput | 一条明确问题或资源缺失说明 |
| 待交付 | Ready | 验证通过，或待确认的具体条件 |
| 已完成 | Completed | 实际交付结果与完成时间 |

失败和已取消默认在列表视图可查，顶部显示当前筛选下的异常数量入口。选择 Failed 或 Cancelled 状态时自动切换列表，不能因六列布局而隐藏失败任务。取消核实期间保留当前列并显示“正在取消”。

卡片展示任务号、标题、项目、仓库类型、分支、执行 Agent、最新有效进展和时间。未分配不显示虚构 Agent，阶段未知不展示虚构百分比。列表补充状态、更新时间和行操作。每列计数与卡片使用相同筛选条件；超出可见数量时按列加载，列表独立分页。

### 12.4 发布任务 P-02

主体约为 2:1 双栏。左侧依次为项目与分支、标题、需求、验收条件和附件；右侧实时展示项目名称、仓库类型、分支、项目说明和验证方式。底部提供取消、发布任务。

项目、分支、标题、需求和验收条件必填，附件可选。图中的“1000”字数限制仅为示例，实际上限由 API 契约统一定义并回显。提交成功进入任务详情，重复点击沿用同一请求幂等标识。取消或离开有未保存内容的表单时提示保存状态，提交失败保留已输入内容。

首次使用没有项目时，提供“去配置项目”；分支加载中、仓库访问失败、分支为空分别展示状态和重试入口。选择新项目时立即清空旧分支，不能提交未核实的旧值。发布页不增加手动指派 Agent。

### 12.5 任务详情 P-03

标题区显示任务号、标题、状态、项目、仓库类型与分支，按 AllowedActions 展示停止、重试、查看成果等操作。

正文约 7:3 双栏。左侧四个页签为执行进展、代码变更、验证结果、运行历史；右侧为需求与验收条件、执行信息和当前变更摘要。

- 执行进展使用按事件顺序组织的时间线，展示分配理由、工作区准备、Agent 用户可见消息、工具活动和验证结果。工具详情与长日志折叠，不默认展示内部推理内容。
- 补充要求输入框保留在主区域底部，显示发送中、已保存、等待投递等状态。普通输入在下一次可投递的轮次处理，不虚构实时插入能力。
- WaitingInput 在主区域顶部显示问题和回答入口；Failed 显示失败阶段、摘要、日志与重试；正在取消时禁用重复停止并持续展示进度。
- 运行历史展示每次尝试、使用的 Agent、需求版本、时间、失败原因和成果。查看旧运行时明确标识，不能把历史事件覆盖到当前运行。
- 代码变更页签复用成果文件列表，提供进入 P-04 的入口；验证结果页签展示命令、退出码、时长、关联版本和未执行原因。

需求列表中的勾选表示有证据支持的验收状态，不能把普通验收条目默认画成绿色通过。测试条目数无法可靠解析时仅展示实际命令和退出结果。

### 12.6 成果页面 P-04

顶部显示任务状态、项目和分支，以及“继续修改”和仓库对应的交付按钮：Git 为“推送任务分支”，SVN 为“提交到 SVN”。交付后显示真实 commit/revision；按钮文案与后台交付配置保持一致。

摘要条展示修改文件数、文本新增/删除行数和验证状态。主体三栏：左侧文件清单，中间只读代码差异，右侧完成说明、验证结果、交付信息。文本支持左右对比与统一差异切换；删除文件显示修改前，新增文件显示修改后。

二进制、SVN 属性和超过大小限制的文件展示类型、元数据和下载入口，不强行转换成文本。右侧交付信息区分来源分支、实际交付目标、基准版本、候选成果版本和提交状态；提交前不能展示尚不存在的 revision。

继续修改先保存新 TaskInput/需求版本，使旧验证结论失效；旧成果仍可查看但不能作为新需求的交付依据。交付中、结果待核实、冲突和失败均有明确状态与后续入口。

### 12.7 项目配置 P-05

设置页三个页签为项目配置、Agent 配置、运行设置。项目页采用近似等宽双栏：左侧搜索、新建项目和表格，右侧编辑面板。表格展示项目名、仓库类型、仓库地址和默认分支，选中行有背景强调。

编辑面板包含基本信息和 Git/SVN 类型选择；选择 SVN 时展示主干、分支目录、自定义映射。初始化命令、验证命令与项目说明在下方。项目候选 Agent、交付模式等不常用字段放入高级设置，仍可在首版配置。

仓库地址和默认分支在 Git/SVN 中都有意义，不能因原型的 SVN 分组而在 Git 模式下隐藏。命令编辑可以保持紧凑展示，但保存为明确的程序、参数数组、工作目录与超时。初始化和验证命令可为空，空验证必须展示“未配置”，不能视为通过。

### 12.8 Agent 配置 P-06

左侧搜索、新建和 Agent 表格，右侧编辑面板。表格展示名称、分配/执行角色、能力标签、并发、最近探测状态；默认分配 Agent 带标记。

表单包含名称、角色、启动程序、启动参数、能力描述、角色指令、最大并发；环境、会话选项和超时覆盖在高级设置。参数采用可明确还原为数组的编辑方式，避免按空格拆分导致路径或引号丢失。

“测试连接”在 Runner 上探测已保存配置，展示排队、探测中、成功、失败或过期状态，以及探测时间和真实协商能力。未测试时显示“未检测”，不使用原型中的默认绿色连接状态。探测结束释放进程与占用资源。

### 12.9 运行设置 P-07

左侧约 55% 为任务调度、执行时限、工作区保留三个表单卡片；右侧为执行服务状态和存储信息，保持原型的双栏层级。

字段、初始建议值和生效规则见第 4.4 节。右侧运行中的任务号可跳转详情，查看存储路径采用折叠展示，存储信息只读。底部提供“放弃修改”“保存设置”，只有发生编辑时显示未保存提示。

并发降低、未保存修改、版本冲突和保存失败要明确反馈。实际运行数量可以暂时高于刚降低的上限，显示真实数量并等待自然释放，不能把超出的运行从界面隐藏。容量和更新时间来自采样，轮询或事件刷新不覆盖用户正在编辑的表单。

### 12.10 原型修正与共用异常态

1. P-05 中 `svn checkout {branch} {path}` 是生成示例；检出由仓库适配器负责，项目初始化命令用于检出后的环境准备。`svn info` 只能检查仓库信息，不能代表业务验证通过。
2. P-01 中“产品经理”等人名/角色是示例文字，首版不建立人员分配体系；等待项展示实际待回答问题。
3. 图中示例编号、路径、计数、测试通过、连接正常和磁盘容量均使用实际数据。不同原型的同号示例任务无需被解释成同一条业务记录。
4. 图中不一致的字段星号、重复计数、颜色细微差异和无意义图标按本文统一；不把生成瑕疵照搬到产品。
5. 所有页面补充加载、空数据、服务不可达、局部错误和重试状态。用户草稿与远端运行状态分开管理，刷新运行信息不丢草稿。
6. 系统配置无权限门槛；保存成功、失败和版本冲突使用相同交互规范。所有操作入口调用真实接口，未接通功能不得伪装成功。

建议共用组件包括 AppShell、StatusBadge、RepositoryBadge、TaskCard、EventTimeline、ToolCallPanel、TaskInputComposer、ChangeFileList、ReadonlyDiffViewer、ValidationSummary、SettingsSplitPane、CommandEditor、UnsavedChangesBar。

## 13. 代码结构与部署

```text
TaskOrchestration/
├── src/
│   ├── TaskOrchestration.Api/
│   │   ├── Endpoints/
│   │   ├── Hubs/
│   │   └── BackgroundServices/
│   ├── TaskOrchestration.Core/
│   │   ├── Models/
│   │   ├── Services/
│   │   └── Abstractions/
│   ├── TaskOrchestration.Infrastructure/
│   │   ├── Persistence/
│   │   │   └── Migrations/Sqlite/
│   │   ├── Acp/
│   │   ├── Repositories/
│   │   ├── Processes/
│   │   └── Artifacts/
│   └── TaskOrchestration.Runner/
├── web/
├── tests/
└── docs/
```

Core 定义任务规则和抽象，不依赖 Web、SQLite 或 ACP SDK。Infrastructure 实现外部适配。API 与 Runner 是不同宿主，Runner 不创建业务 DbContext。

建议的数据目录：

```text
data/
├── db/                  # API 持有的 SQLite 数据库
├── attachments/         # 任务输入附件
├── artifacts/           # 已登记成果与验证输出
└── runner/
    ├── repositories/    # 可复用的仓库缓存
    ├── workspaces/      # 按任务和工作区代次组织
    ├── manifests/       # 本地活动运行清单
    └── spool/           # 已持久化、等待 API 确认的事件
```

文件写入先落到临时位置，完成后登记成果元数据。API 通过已登记的成果标识提供访问，不依赖浏览器理解 Runner 本地路径。

开发环境由 Vite 代理 `/api` 和 `/hubs` 至 ASP.NET Core。生产环境先构建前端，API 托管静态文件，并与 Runner 部署在同一机器。数据目录使用独立持久化位置。

Runner 所在环境安装 Git、SVN、外部 Agent 及项目需要的开发工具。启动命令、路径和 Shell 按操作系统配置，不在业务逻辑中写死 Windows 或 Linux 路径。

## 14. 实施顺序与验收

详细开发清单、依赖和验收条件见 [tasks.md](tasks.md)，以其中的复选框追踪实现进度。

| 阶段 | 交付内容 | 验收重点 |
| --- | --- | --- |
| M0. 工程与协议验证 | 工程骨架、API/Runner 契约、进程管理、真实 ACP 联调 | 能在确定目录执行、收事件、响应回调和取消 |
| M1. 持久化与调度底座 | SQLite 模型、配置、队列、心跳、版本与幂等 | 状态持久化，领取不重复，Runner 不访问数据库 |
| M2. 双仓库与配置界面 | Git/SVN 适配、项目/Agent/运行设置页面 | 分支真实可查，独立工作区、连接探测和参数保存可用 |
| M3. 发布与自动执行 | 附件、发布、分配、执行、SignalR、看板和详情 | 两个浏览器能发布并跟进真实任务，反馈可继续投递 |
| M4. 成果与交付 | 完整变更、验证、返工、双仓库交付及成果页 | 结果绑定版本，交付有证据，冲突有处理入口 |
| M5. 恢复与保留 | 重启对账、租约核查、清理、备份恢复 | 不丢已接收任务，旧运行不覆盖新状态，不丢待交付成果 |
| M6. 联调与发布准备 | 七页面视觉验收、双仓库端到端、部署说明 | 首版核心流程与故障场景均有验收记录 |

首版完整验收场景：

1. 配置一个 Git 项目、一个 SVN 项目，分别展示对应分支。
2. 两个浏览器访问同一看板，均可发布任务和查看全部进展。
3. 分配 Agent 从候选配置中选择执行 Agent，并记录结果。
4. 同一项目或不同项目的任务使用独立工作区，遵守并发配置。
5. 页面刷新或重连后能恢复状态和历史输出；普通浏览器断开不取消任务。
6. 用户补充要求后，Agent 能基于已有成果继续工作并重新验证。
7. Git 和 SVN 都能展示完整变更与验证报告，完成配置的仓库交付并记录版本。
8. API 重启后与 Runner 对账，避免重复启动已有运行；Runner 中断后保留可恢复材料。
9. 重复发送创建、事件回传和交付请求不产生重复的业务成果。
10. 取消后确认关联进程停止，再允许重试使用工作区。
11. P-01 至 P-07 均实现并接入实际 API；原型未展示的空态、失败和未保存修改可正确处理。
12. 运行设置修改后按约定影响后续工作，保留槽位不增加总并发，自动清理不删除仍需使用的工作区。

测试优先覆盖真实 SQLite 的队列竞争与事务、ACP 双向交互与取消、Git/SVN 本地测试仓库中的变更与交付，以及跨进程恢复。界面测试覆盖发布、查看进展、补充要求和交付这条核心流程。

## 15. 首次实现时需要验证的事项

- 已验证：Claude ACP 0.24.0 / Claude Agent SDK 0.2.83 / CLI 2.1.83，通过 v1 初始化、真实文件修改、取消、新进程会话加载及恢复后继续工作。
- 已验证：C# 协议模型 + 平台双向传输；未协商扩展保持关闭，不能把单一工具通过视为所有 Agent 即插即用。
- 已验证：Windows x64 Job Object 管理整棵进程树，启动前归入作业，结束时核实退出。其他系统需要对应适配器。
- 待验证：首批项目所需构建工具及运行环境，特别是 Windows 专用构建依赖。
- 现有 SVN 项目的实际分支布局、externals 使用情况和交付目标。
- 每个项目的验证命令、交付模式、运行时限和工作区保留策略。

这些事项通过项目配置和接入验证逐项落实，不改变首版无认证、SQLite、Git/SVN 双仓库以及 ACP 外部 Agent 的设计边界。

M0/M1 已实现工程、契约、进程与协议底座，以及 SQLite 配置、持久化队列、Runner 工作领取/心跳/补传和真实 Agent 探测。M2 已完成 Git/SVN 分支查询、固定版本独立检出、依赖版本记录、工作区与初始化组件，以及三类真实配置页面。工作区组件由 M3 执行生命周期接入。任务发布与执行、业务看板、交付和完整恢复仍按 [任务文档](tasks.md) 的 M3～M6 实施。

## 16. 设计参考

SuperAgent 原型提供了路由与执行分工、任务独立于会话、独立工作目录和持久化副作用队列等参考。本平台在此基础上加入可配置项目、Git/SVN 适配以及 ACP 执行层。原型与设计文章的未来设想不视为相同的已实现能力。

- [dsh-superagent-prototype 项目说明](https://github.com/deepseek-ai/dsh-superagent-prototype)
- [SuperAgent 领域模型](https://github.com/deepseek-ai/dsh-superagent-prototype/blob/main/docs/001-domain.md)
- [SuperAgent 执行机制](https://github.com/deepseek-ai/dsh-superagent-prototype/blob/main/docs/003-execution.md)
- [SuperAgent 架构](https://github.com/deepseek-ai/dsh-superagent-prototype/blob/main/docs/007-architecture.md)
- [ACP 会话管理](https://agentclientprotocol.com/protocol/v1/session-setup)
- [acp-csharp 社区 SDK](https://github.com/nuskey8/acp-csharp)
- [.NET 10 支持周期](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core)
- [.NET 后台服务](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/host/hosted-services?view=aspnetcore-10.0)
- [Vue 官方工具链](https://vuejs.org/guide/scaling-up/tooling.html)
- [Vite 文档](https://vite.dev/guide/)
- [SVN 分支机制](https://svnbook.red-bean.com/en/1.8/svn.branchmerge.using.html)
