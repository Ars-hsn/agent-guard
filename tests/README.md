# Agent Guard 自动化测试

测试工程：`tests/AgentGuard.Tests`（xUnit）。全部测试只使用自己在临时目录 `%TEMP%\AgentGuardTests\<随机名>` 里生成的虚构文件、虚构凭据和模拟生产服务，不读取任何真实密钥、令牌或配置，也不连接任何真实服务器。

## 怎么运行

在项目根目录执行。

全部测试：

```powershell
dotnet test tests/AgentGuard.Tests/AgentGuard.Tests.csproj -nologo
```

按类别运行（类别就是报告里要分开统计的四种验证层次）：

```powershell
dotnet test tests/AgentGuard.Tests/AgentGuard.Tests.csproj -nologo --filter "Category=PolicyUnit"
```

```powershell
dotnet test tests/AgentGuard.Tests/AgentGuard.Tests.csproj -nologo --filter "Category=AuthorizationSim"
```

```powershell
dotnet test tests/AgentGuard.Tests/AgentGuard.Tests.csproj -nologo --filter "Category=ControlledRun"
```

```powershell
dotnet test tests/AgentGuard.Tests/AgentGuard.Tests.csproj -nologo --filter "Category=OsBoundary"
```

不含集成建议生成器的测试（`Integrations/` 目录由另一组测试负责）：

```powershell
dotnet test tests/AgentGuard.Tests/AgentGuard.Tests.csproj -nologo --filter "FullyQualifiedName!~Integrations"
```

`OsBoundary` 一类大约需要半分钟，其余几秒钟。

## 四个类别各自证明什么、不证明什么

| 类别 | 文件 | 证明了什么 | 不证明什么 |
|---|---|---|---|
| `PolicyUnit` | `PolicyEngineTests.cs`、`ScopeAndTaskTests.cs`、`AuditAndStoreTests.cs`、`OsBoundaryTests.cs` 末尾的 `RunnerUnitTests` | 策略引擎对给定请求返回的结论和规则编号正确；子任务范围不超出父任务；授权只能用一次、不能跨任务、不会比任务活得久；审计哈希链能发现修改、删除、截断；脱敏规则遮住了该遮的内容；模板和保护规则的加载、校验、备份恢复正确 | **没有任何真实操作被执行或被拦住。** 引擎返回 `Deny` 只说明判定逻辑正确，不说明操作系统里有什么东西被阻止了 |
| `AuthorizationSim` | `BrokerTests.cs` 的 `AuthorizationSimTests` | 用户的决定确实决定了受控操作是否发生：拒绝后模拟生产服务的状态指纹不变；“允许本次”只执行一次；“在当前任务内允许”只覆盖相同范围；任务结束、授权到期或被收回后要重新确认；请求里附带的“已获授权”文字不起作用 | 授权决定由**测试脚本代替用户**给出（审计记录里带“脚本代替用户”标记），没有验证真实的授权对话框；目标是模拟生产服务（一个本地 JSON 文件），不是任何真实生产环境 |
| `ControlledRun` | `BrokerTests.cs` 的 `ControlledRunTests`；`McpTests.cs` 的 `McpSessionTests`、`WorkspaceImportTests`（见下一节） | 工具代理的真实执行路径：允许的文件读写真的发生在临时工作区；被拒绝的读取、写入、删除真的没有发生（文件内容和存在性都检查过）；写入内容、命令文本、虚构秘密不会进入审计日志；隔离没启用时进程类工具不会降级运行 | 这一层是 **Agent Guard 自己的工具代理在应用层拦截**，只覆盖经由代理发起的调用；不是操作系统边界 |
| `OsBoundary` | `OsBoundaryTests.cs` 的 `OsBoundaryTests`；`McpTests.cs` 的 `McpOsTests` | 真的启动了 AppContainer 进程，由 Windows 决定结果：能读写被授予的工作区；读不到工作区外的虚构“恢复资料”（同一条命令在不隔离的对照下能读到）；列不出用户目录；看不到宿主进程的环境变量；连不上本机监听端口（宿主对照能连上）；超时和取消会结束整棵进程树；进程数上限生效；收回写入权限后新进程写不进工作区；任务结束后容器身份在工作区上没有任何访问项；子代理只能写自己的目录；不同工作区互相读不到；隔离管理器拒绝修改数据目录之外的权限 | 只覆盖 **Agent Guard 受控任务启动的进程**。对你平时直接运行的 Codex、Claude Code 和其他程序没有任何约束力。`AllowNetwork=true` 的正向路径没有测（本机回环对 AppContainer 一律不通，测试不访问外部主机） |

## MCP 接入与导入的测试（`McpTests.cs`）

| 测试类 | 类别 | 证明了什么 | 不证明什么 |
|---|---|---|---|
| `McpSessionTests` | `ControlledRun` | 测试代码自己扮演代理，直接给 `McpSession` 发 JSON-RPC 消息：`initialize` 协商版本，`tools/list` 只列出工作区模板里有的工具；工作区没打开“允许 AI 代理连接”时调用被拒绝；工具调用走和受控任务相同的策略；参数里自称“已获授权”的字段被忽略，需要确认的操作仍然交给授权通道；用哪个模板由工作区决定；断开时任务结束；用户取消、结束任务或紧急停止后，同一连接不会悄悄开新任务；任务到期换新任务时，用户收回的权限继续收回；重新加载策略后换用新模板；重复的请求编号、未开放工作区上的 `guard_status`、伪造的代理名字（双向文本控制符、零宽字符、括号、第二次改名）被正确处理。另有两项经真实的命名管道：转接程序和接入点端到端跑通一个会话，关闭开关后会话断开；不发自我介绍的连接在握手超时后被关掉，之后照常接受新连接。还有一项验证桌面程序没开时，转接程序对每个请求回一条说明原因的错误；一项验证管道名已被别的进程占用时接入点不启动 | **没有运行任何真实的代理程序**（Antigravity、Claude Code、Codex 等）。授权决定由测试脚本代替用户给出。会话数上限、在途消息上限、单行长度上限、写应答超时没有单独的测试。没有用另一个 Windows 用户验证管道拒绝连接 |
| `WorkspaceImportTests` | `ControlledRun` | 导入复制普通文件，不复制凭据类文件、`.aws` `.kube` 这类点开头的目录（`.github` 照常复制）、`terraform.tfstate`、`*.tfvars`、`appsettings.Development.json`、`wg0.conf`、备用数据流、硬链接、目录联接；原文件夹不变；预览不复制任何东西，统计与真正导入一致；拒绝导入数据目录、用户目录、盘符根、整个 AppData，失败时不留下半个工作区；虚构的秘密内容不进入审计日志；工作区名字去掉不可见字符，接入配置用工作区编号；“允许 AI 代理连接”开关重新加载后仍在，清单被改成指向数据目录之外时条目被忽略 | 只按文件名识别：写在普通文件里的密钥会被复制，测试没有、也不能证明相反的事。联接测试在无法创建联接时报告为已跳过；无法创建硬链接时，硬链接那几条断言不执行 |
| `McpOsTests` | `OsBoundary` | 经 `McpSession` 发来的 `shell_exec` 真的在 AppContainer 里运行：能读工作区里的文件；读工作区外的虚构文件时命令运行了，但 Windows 没让它读到；断开后任务结束 | 同 `OsBoundary` 一类：只覆盖经 Agent Guard 工具发起的操作，对代理自带的终端没有约束力 |

## 安全复核的回归测试

`SecurityReviewTests.cs` 里的测试对应 `docs/SECURITY_REVIEW.md` 的每一项已修复发现，测试名以 `R` 加发现编号开头，分属上面四个类别。其中 R02 说明了一件容易想错的事：给 AppContainer 身份加“显式拒绝项”不起作用，所以工作区内的凭据类文件是靠“断开权限继承”隔开的。

## 界面自检

桌面程序带一个只用于测试的命令行入口，不属于 xUnit 测试：

```powershell
src\AgentGuard.App\bin\Debug\net10.0-windows\AgentGuard.exe --home <临时数据目录> --smoke <输出目录> [--smoke-isolation]
```

它像用户一样依次点击各页面上的真实按钮，把每一步的结果写进 `smoke.log`，把页面截图存成 PNG，然后退出。期间弹出的授权窗口会以默认结果（拒绝）关闭，没有任何自动批准的代码路径。`--smoke-isolation` 会在不弹确认框的情况下启用 AppContainer 隔离（等同于你在设置页点了启用），只应配合临时数据目录使用，结束时会清理它注册的容器配置文件。

## 关于“跳过”

- `OsBoundary` 测试在发现阶段先实测 AppContainer 能否启动进程。不能时，这一类全部报告为**已跳过**并写明原因，不会显示为通过。
- 需要 `python.exe` 或 `dotnet.exe` 的测试，在系统级安装位置（`Program Files`、`Windows`）找不到对应程序时同样报告为已跳过。容器身份读不到用户目录下安装的程序。
- 目录联接测试（AG-041，以及导入不跟随联接的测试）在无法创建联接时报告为已跳过。
- `McpOsTests` 和 `OsBoundary` 一类一样，在 AppContainer 不能启动进程时报告为已跳过。

## 运行后会留下什么

- 启用隔离的测试会用 `CreateAppContainerProfile` 在当前用户下注册容器配置文件。测试结束时会收回它授予的全部访问项，并删除本次注册的容器配置文件；只保留与正式程序共用的 `AgentGuard.SelfTest` 这一个（删掉它可能影响同时在运行的 Agent Guard，程序下次自检时也会重新创建）。
- 临时目录在每个测试类结束时删除。`%TEMP%\AgentGuardTests\decision-latency.txt` 会保留，里面是最近一次测到的策略判定平均耗时。
- 测试不修改 `~/.claude`、`~/.codex`、SSH、gcloud 或任何真实项目目录。

## 测试发现问题时

测试失败就是失败。不要为了让结果变绿而放宽断言：先确认是产品代码的问题还是预期写错了，产品问题在产品代码里修。
