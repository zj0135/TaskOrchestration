# ACP v1 接入与联调

日期：2026-11-29。M0 实现以 ACP v1 为协议基线。以下保留兼容性结论；测试和原始运行证据仅保留本地。

## 接入边界

`IAgentClient` 位于 Core，不依赖特定 SDK。Infrastructure 中 `AcpAgentClient` 使用 `AgentClientProtocol` 0.1.5 的协议类型，进程由 `WindowsProcessHost` 提供。

源码检查发现该版本 SDK 的 `ClientSideConnection` 使用同步逐行读取，默认传输在 EOF 时继续循环、待处理请求不随取消结束，反向回调串行阻塞读取。它还把终端输出响应类型声明为请求类型。这些行为不适合平台的故障与取消约定。因此本次保留 SDK 的协议模型，使用自有 `JsonRpcConnection` 负责传输，没有直接使用 SDK 的连接层。升级 SDK 时必须重新跑兼容性测试；该选择不影响 Core 接口。

连接层提供：UTF-8 换行 JSON-RPC、单独 stderr、串行写入、独立读取循环、并发响应反向请求、请求 ID 匹配、断开后失败所有待处理请求。无效帧立即使连接失败；每帧限制为 4 MiB 字符，stderr 保留最后 64 KiB 字符。会话事件缓冲 4096 项，消费者必须持续读取；超量明确失败，不静默丢弃。

## 客户端能力

| 项目 | 当前实现 |
| --- | --- |
| initialize | 只接受协商为 v1；保留双方能力快照和 Agent 名称/版本 |
| session/new | 使用现有绝对工作目录，MCP 列表为空 |
| session/prompt | 同一会话串行；原始流式更新转换为平台事件 |
| session/cancel | 等待当前 prompt 完成；超过宽限终止作业并核实退出 |
| session/load | 仅在 `loadSession=true` 时使用；加载期间事件标记 `IsReplay` |
| fs/read_text_file | 声明并实现；支持行号和行数限制 |
| fs/write_text_file | 声明并实现；UTF-8，限制单次写入大小 |
| session/request_permission | 基线回调；根据执行策略选择 allow_once/reject_once，取消期间返回 cancelled |
| terminal | 未声明，调用返回 method not found；Agent 可以使用自身内置终端 |
| 模型、模式、认证、其他扩展 | M0 不主动调用；由外部 Agent 预配置，不凭名称猜测能力 |

文件回调要求路径位于会话工作区，拒绝路径越界及符号链接/目录联接。该限制只约束 Client 回调，Agent 自身工具仍具有运行账户权限，Job Object 提供生命周期管理而不构成文件系统沙箱。

取消令牌取消的是平台等待与执行流程；它会先尝试协议取消，不能只取消等待后马上在同一会话开始下一个 prompt。设置/初始化超时可能已在远端发生操作，连接会被终止，后续恢复必须新建连接。

## Claude 接入

用户选择优先使用现有 Claude Code。适配器通过项目内 `tools/acp` 安装，锁定已通过真实联调的 `@agentclientprotocol/claude-agent-acp` 0.24.0、Claude Agent SDK 0.2.83（CLI 2.1.83），沿用运行账号已有 Claude 配置。该组合使用 Node.js CLI 入口，适合本机系统 Claude 原生入口无法启动的情况。M0 不复制用户凭据、不修改全局工具、不建立平台认证系统。这是已验证的 v1 兼容性基线，不宣称采用最新版本；升级需重跑完整联调。

| 真实 Claude 联调项 | 结果 |
| --- | --- |
| initialize / session/new | 通过，协商 v1 |
| 流式消息与工具事件 | 通过，收到消息、工具调用及更新 |
| 中文/空格目录中的文件修改 | 通过，校验实际文件与内容 |
| session/cancel | 通过，prompt 返回 cancelled |
| 整个作业退出 | 通过，确认 ActiveProcesses=0；后续进程巡检无残留 |
| 新进程 session/load | 通过，恢复事件中 14 条标为历史重放 |
| 恢复后继续读取与写入 | 通过，交接文件内容核验成功 |
| Image / embeddedContext / MCP HTTP/SSE | Agent 声明支持，本轮未验证，不作为平台已实现功能 |
| terminal 客户端回调 | 不声明；本轮真实测试取消的是流式回复，命令子进程回收由进程测试覆盖 |

```powershell
npm.cmd ci --prefix tools/acp
dotnet run --project tools/TaskOrchestration.AcpProbe
```

上述命令针对当前开发机保留的本地联调工具；它们按项目约定不提交版本库，不是新检出源码的构建前置条件。

实际启动形式为 `node <仓库>/tools/acp/node_modules/@agentclientprotocol/claude-agent-acp/dist/index.js`。路径由联调入口计算，不在源码中写死开发者机器路径。该适配器按 initialize 中请求的版本提供 ACP v1。

联调入口创建独立运行目录，验证以下事实：

1. 初始化、协商和新建会话成功。
2. 通过真实工具创建 `acp-proof.txt`，由平台检查实际位置、内容及 SHA-256。
3. 监听到新一轮流式回复后立即取消，记录 prompt 的取消结果；结束连接后核实整个进程作业已退出。命令子进程的超时/取消回收另由进程组件测试覆盖。
4. 启动新进程，支持则加载原会话，否则新建会话并传入交接材料；读取原文件并生成 `acp-handoff.txt` 验证恢复。

`--initialize-only`、`--session-only` 仅是诊断，结果标为 `diagnostic_only`，不能勾选 T-005。完整报告为 `data/probes/<本次运行>/report.json`，事件和 stderr 同目录。原始运行材料不进入版本控制；可分享的验证结论另写入文档。

## 恢复边界

历史事件仅供展示与上下文恢复，不能触发再次完成或交付。协议层不修改任务业务状态。未来 Runner 在 M3/M5 将需求版本、基准、工作区状态、上次报告与未处理输入组装为完整交接包；M0 联调入口覆盖最小文件交接路径。

`session/prompt` 返回 end_turn 只说明本轮结束。文件证据不符、路径错误、缺少验证或仓库交付结果时都不能标记任务完成。

## 来源

- [ACP v1 初始化](https://agentclientprotocol.com/protocol/v1/initialization)
- [ACP v1 对话与取消](https://agentclientprotocol.com/protocol/v1/prompt-turn)
- [ACP v1 会话设置](https://agentclientprotocol.com/protocol/v1/session-setup)
- [acp-csharp 源码](https://github.com/nuskey8/acp-csharp)
- [Claude ACP 适配器](https://github.com/agentclientprotocol/claude-agent-acp)
