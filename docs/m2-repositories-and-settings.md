# M2：双仓库与系统配置

对应 T-011～T-017。使用现有 .NET 11 SDK 编译 net10.0；API 负责 SQLite 配置与队列，Runner 执行 Git、SVN 与 ACP 命令。平台仍为团队共享，无账号、认证或角色权限。

## 仓库适配

`IRepositoryAdapter` 提供分支列表、不可变版本解析、检出、状态与依赖快照。`RepositoryCommand` 复用 Windows Job Object，参数按数组传入，不拼接 shell；有超时、取消、输出上限与进程树退出确认。每次子进程启动写入当前工作运行清单。

- Git 使用 `ls-remote --heads` 查询远端分支，固定 commit 后独立 clone，并创建 `task/{TaskId}/g{generation}` 分支。选择独立 clone 避免不同任务共享工作副本状态；不进行自动 push。递归准备 submodules，失败则初始化失败，成功记录实际路径、origin 和 commit。状态解析使用 NUL 分隔，保留中文、空格和重命名原路径。
- SVN 使用 XML 解析 `info/list/status`。项目地址作为相对路径基准，支持 trunk、branches 子目录与显式映射；分支 key 为仓库相对路径。先解析数字 revision，再用同一个 peg/operative revision 独立 checkout。目录和文件 externals 由 SVN 正常处理，失败不能忽略，记录检出后实际 URL/revision；未固定版本的 externals 记录本次实际版本，不宣称与主工作副本 revision 相同。
- 检出目标已存在时直接拒绝；错误保留具体 CLI 原因。没有预置认证交互，复用 Runner 主机已有 Git/SVN 凭据与工具配置，命令运行不进行交互式输入。

Runner 部署配置（环境变量或 appsettings）新增：

| 配置键 | 默认值 | 含义 |
| --- | --- | --- |
| `Repositories:GitExecutable` | `git` | Git 可执行文件或完整路径 |
| `Repositories:SvnExecutable` | `svn` | SVN 可执行文件或完整路径 |
| `Repositories:CommandTimeoutSeconds` | `300` | 单次仓库命令超时 |

本机 SVN 1.15.0 CLI 放在 Git 忽略的 `.tools/svn/bin` 中；它不是应用源码或随仓库分发的依赖。开发时在 Runner 终端设置：

```powershell
$env:Repositories__SvnExecutable = (Resolve-Path .tools/svn/bin/svn.exe).Path
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/dev.ps1 Runner
```

其他机器需安装自己的 CLI 或设置相应路径。下载来源为 [VisualSVN 独立命令行包](https://www.visualsvn.com/downloads/)，列于 [Apache Windows 二进制分发页面](https://subversion.apache.org/packages.html#windows)。

## 分支缓存与诊断

分支刷新仍使用 `POST /api/projects/{id}/branches/refresh`，绑定创建时已保存的项目版本。Runner 通过 QueryBranches 处理器执行，容量、租约和结果补传与 ACP 探测共用。`GET /api/projects/{id}/branches` 返回当前版本缓存与最近 operation。

`ProjectBranchCache` 增量迁移添加缓存字段。缓存更新不增加配置版本；项目任意配置保存立即清空缓存。旧项目版本的迟到结果可作为 operation 历史保留，但不能成为当前缓存。同版本的较早请求迟到也不能覆盖较新的成功结果。

新增 `GET /api/agent-profiles/{id}/probe-operation`，返回最近探测的配置版本与 operation，页面刷新仍能显示排队、运行、待核查或结束状态。最后探测结果与持续在线状态分开，旧请求迟到不能覆盖新请求结果。

## 工作区组件

`WorkspaceManager` 为 Runner 提供本地准备能力；`WorkspaceRegistry` 在 API 一侧持久化预留、归属、准备状态和事件。M3 执行处理器负责按租约将两者串起来，M2 没有开放发布或启动实施 Agent 的旁路接口。

```text
runner/workspaces/{taskId}/g{generation}/
  owner.lock              # 进程持有的独占文件锁
  workspace.json          # 任务、Run、配置版本、基准、状态、依赖
  code/                   # Git clone 或 SVN checkout；Agent 工作目录
  context/task.md         # 任务上下文
  context/snapshot.json   # 本次项目与仓库快照
  handoff/                # 后续恢复交接材料位置
  logs/setup-N.json       # 命令、实际输出、退出码、超时/取消和退出确认
```

顺序为：独占目录 → 固定基准检出 → 准备依赖 → 逐条 setup → 上下文快照 → Ready。setup 失败抛错并保留日志，不返回可启动实施 Agent 的 Ready 句柄。cwd 默认为 code，可配置其中的子目录。输出存在上限，日志中保留截断标志。

调用方必须持有 `WorkspaceHandle` 直到 Agent 及其子进程全部退出，再 `ReleaseAsync(true)`。单纯 Dispose 只释放操作系统锁，不清除持久化归属。崩溃留下的归属需要 M5 对账，不能凭文件锁已消失自动重用。

已释放且 Ready 的目录先读取实际 revision、状态与依赖，再交给新 Run；不会再次 checkout/reset 或执行 setup，保留未提交修改及 Git 本地提交。基准、项目版本或分支改变时应新建代次。失败或中断准备的目录保留并要求核查/新代次，不自动重跑可能有副作用的 setup。

## 配置界面

按提供的三张设置原型实现 AppShell、两个主导航、系统配置页签、左右列表编辑及运行状态卡片。路由支持刷新；未知路由有明确提示。

- 项目：搜索、新建、编辑、Git/SVN 字段切换、显式分支映射、默认分支、初始化与验证命令、项目说明、候选实施 Agent、交付配置。参数逐项编辑，空格与引号原样保存。仓库查询只操作已保存且无草稿修改的版本。
- Agent：角色、能力标签、程序/参数、指令、并发、启用状态、环境、会话选项与超时覆盖；默认分配 Agent 写入运行设置。探测显示实际能力、配置版本、时间、失败原因与过期提示。
- 运行设置：调度、执行时限、工作区保留；状态轮询不覆盖草稿，未知容量显示未知。清理开关与保留天数已持久化，清理执行仍由 M5 实现。

保存有版本检查和幂等 operation ID；相同保存请求网络失败后的重试沿用 ID。切换记录、离开页面和关闭浏览器有未保存提示。409 保留草稿并提供重新加载，迟到的跨项目/Agent 响应不能覆盖当前选择。

任务看板、发布、详情与成果的约定路由已存在，当前清楚提示功能尚未接入；任务流程属于 M3/M4，不展示虚构任务或成果。

## 验收记录

本地测试与报告按约定忽略，不提交 Git。M2 验证使用真实 Git bare 仓库、真实 svnadmin 仓库和真实 SQLite，没有以内存或模拟仓库替代。

- .NET solution 构建无警告；Vue 类型检查与生产构建通过；契约生成器与 Core 一致。
- 基础测试 41 项通过；收尾针对性测试 12 项通过（含 8 项仓库回归与 4 项新增用例）。覆盖工作区归属/状态事件、较早探测迟到、externals 丢失、实际 submodule 引用，以及远端更新后的 SVN 旧版本与嵌套依赖。
- Git 多分支、中文空格路径、固定 commit、独立目录和任务分支、修改隔离、丢失 submodule、拒绝覆盖现存目录。
- SVN 三种布局、固定 revision、两个独立工作副本、属性修改、目录和文件 externals 实际 revision、无效 external 导致失败。
- 两类仓库 setup 顺序、独占目录、保留修改、失败日志与重试保护；SQLite 配置版本不受缓存写入影响，过期缓存不能复活。
- Edge 真实 API/Runner/Vite：两个项目保存重载及分支查询、参数原样保存、双窗口 409 保留草稿、真实 Claude ACP 0.24.0 探测、错误程序失败、探测过期、默认分配器、运行设置持久化、轮询保留草稿、未知容量与路由。
- 1672、1440、1280 宽度检查及截图通过，无横向溢出，浏览器无未捕获错误。

实际项目的网络凭据、定制 Git hooks、SVN 布局及依赖仍需项目接入验证。自动执行、差异成果与交付、崩溃恢复和清理分别在 M3、M4、M5 实施。
