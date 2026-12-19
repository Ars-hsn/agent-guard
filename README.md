# Agent Guard

**Windows 本地的 AI 编程代理权限治理工具** · [English](README.en.md)

让 AI 代理经 Agent Guard 的工具长时间、自主地写代码、编译、测试，同时把凭据、生产权限和高影响操作留在一条由操作系统执行的边界后面。这条边界只管经 Agent Guard 工具发起的操作，代理自带的工具不在其内（见下文）。免安装，不需要管理员权限，不联网，全部数据留在本机。

可以接入支持 stdio MCP 的代理：**Google Antigravity、DeepSeek Harness、Claude Code、OpenAI Codex、OpenCode、Cline** 等（接入配置按官方文档生成，没有在这些产品上实际运行验证过）。

## 三步用起来

1. 到 [Releases](../../releases) 下载 `AgentGuard-<版本>-win-x64.zip`（当前是 `AgentGuard-0.2.0-win-x64.zip`），解压到任意文件夹，双击 `AgentGuard.exe`。
   这个包自带 .NET 运行时，Windows 10 / 11（64 位）上不用再装任何东西。
2. 首次启动的欢迎窗口里点“启用隔离并创建示例工作区”。然后在“工作区”页新建一个工作区，或用“导入现有文件夹”把你的项目**复制一份**进来，并打开这个工作区的“允许 AI 代理连接”。
3. 到“工具集成 → 接入 AI 代理（MCP）”，选你的代理，把生成的那段配置粘贴到代理的 MCP 设置里。

之后代理经 Agent Guard 做的每一件事都会：先过策略判定 → 需要时弹窗问你 → 文件操作限制在工作区内 → 命令在 Windows AppContainer 沙盒里运行（读不到工作区外的文件，看不到你的环境变量，默认不能联网）→ 记入本地审计日志。

## 先读这一段：它管得到什么，管不到什么

| | |
|---|---|
| **管得到** | 代理**经 Agent Guard 的工具**发起的操作：读写文件、编译、测试、运行脚本和命令。这部分由工具代理和操作系统沙盒强制执行。 |
| **管不到** | 代理**自带的**终端、文件编辑、浏览器、连接器。它们不经过 Agent Guard，照旧以你的身份运行。要让约束有意义，需要你在代理自己的设置里关掉或收紧它们；Agent Guard 只给出建议，不替你改。 |
| **管不到** | 没有接入的代理、电脑上的其他程序。Agent Guard 不是系统级监控：不注入进程，不装驱动或服务，不读别的程序的数据。 |
| **防不住** | 以你同一身份运行的程序（包括接入的代理用它自带的终端）去改 Agent Guard 自己的数据和日志、结束它，或者打开工作区的“允许 AI 代理连接”：命令行 `workspace allow-agents` 和直接改数据目录都能做到，这个开关挡不住同用户进程。 |

受控工作区是数据目录里的一份副本，不是你原来的项目文件夹：Agent Guard 不会改动你其他文件夹的访问权限，改动也不会自动同步回原处。导入时只按文件名跳过凭据类文件（`.env`、`*.pem`、`id_rsa` 等）、以“.”开头的目录（`.git`、`.ssh` 等）和链接；写在普通文件里的密钥会被复制，代理能读到，导入前先移走。完整的覆盖范围和已知盲区见 [PROTECTION_COVERAGE.md](PROTECTION_COVERAGE.md)。

## 功能

- **MCP 接入点。** 代理把 `agentguard-cli mcp` 当作一个本地 MCP 服务器启动；它只是转接，判定、授权窗口和沙盒都在桌面程序里。只用本机命名管道，只对当前 Windows 用户开放，不监听任何网络端口。
- **受控运行环境。** 编译、测试、脚本在 Windows AppContainer 和 Job Object 里运行，每个任务一个独立的容器身份。
- **策略引擎和工具代理。** 每次工具调用先判定：允许、拒绝、需要确认、只读、仅限隔离、已过期、不支持。每个结果都有规则编号、理由和判定轨迹。
- **授权中心。** 高影响操作在执行前向你确认；授权绑定到具体的操作范围，会过期，可撤销，随任务结束失效。代理发来的任何文字都不能充当授权。
- **九个权限模板**，可以复制后自定义；**16 条内置保护规则**（SSH 密钥、云凭据、浏览器数据、AI 工具登录状态等），可以添加自己的。
- **子代理治理。** 子任务的权限是父任务与申请范围的交集。
- **审计日志。** 只追加、带哈希链、脱敏；不记录命令文本、输出和文件内容。
- **防御实验室。** 18 个使用虚构资源的场景，逐项显示证据，并标明验证到的是操作系统边界、工具代理的真实执行，还是仅策略逻辑。
- **Codex / Claude Code 权限配置建议。** 依据官方文档生成可审阅的文件和隔离测试目录，不读取、不修改你正在用的配置。

## 命令行

```powershell
.\agentguard-cli.exe doctor                                   # 环境检查
.\agentguard-cli.exe workspace import --from D:\my-project    # 复制一个文件夹作为受控工作区
.\agentguard-cli.exe workspace allow-agents --workspace my-project
.\agentguard-cli.exe connect --workspace my-project --agent antigravity   # 打印接入配置
.\agentguard-cli.exe lab run --enable-isolation                # 运行 18 个防御场景
```

命令行没有授权窗口，需要确认的操作会被拒绝。命令行导入不先显示预览，直接复制。桌面程序运行时，`workspace import`、`allow-agents` 等修改工作区的命令会拒绝执行，请在桌面程序里操作。`mcp` 子命令是给代理启动的，需要桌面程序在运行（没开时会把它打开）。

## 从源码编译

需要 Windows 10 / 11 和 .NET 10 SDK。

```powershell
dotnet run --project src\AgentGuard.App      # 运行桌面程序
.\scripts\test.ps1                           # 自动化测试
.\scripts\package.ps1                        # 生成 releases\ 下的发布包
```

## 对系统的改动与恢复

留在系统里的只有两项，都在你启用隔离之后才发生：在当前用户下注册 AppContainer 容器配置文件；给 Agent Guard 自己数据目录里的文件夹添加容器身份的访问项。不写注册表设置，不装服务、驱动、启动项。另外，桌面程序运行期间有一个只对当前用户开放的本机命名管道，关闭程序即消失；导入会读取你选的文件夹，但不修改它。

恢复原状：把 `agent-guard` 从各代理的 MCP 配置里删掉；在“设置 → 隔离环境”点“移除隔离配置”（或运行 `agentguard-cli isolation remove --orphans`）；然后删除程序文件夹。详见 [SECURITY.md](SECURITY.md) 和 [USER_GUIDE_ZH.md](USER_GUIDE_ZH.md)。

## 目录

| 路径 | 内容 |
|---|---|
| `src/AgentGuard.App/` | WPF 桌面程序 |
| `src/AgentGuard.Cli/` | 命令行，含 MCP 转接程序 |
| `policy-engine/` | 策略引擎、权限模型、任务与授权、审计日志、导出 |
| `runner/` | AppContainer 启动器、隔离管理、工具代理、MCP 接入点、模拟生产服务 |
| `integrations/` | 各代理的接入配置生成器；Codex / Claude Code 权限建议生成器 |
| `security-lab/` | 18 个防御场景、效率基准、多代理演示 |
| `profiles/` | 内置权限模板与保护资源定义 |
| `examples/` | 演示工程、导出事件示例 |
| `tests/` | 自动化测试 |
| `scripts/` | 编译、测试、实验室、打包、清理脚本 |
| `docs/` | 接入说明、事件格式、后续计划、独立安全复核、实验室原始报告 |

## 文档

| 文档 | 内容 |
|---|---|
| [USER_GUIDE_ZH.md](USER_GUIDE_ZH.md) | 使用说明、接入步骤、恢复原状 |
| [docs/AGENT_CONNECT.md](docs/AGENT_CONNECT.md) | 把 Agent Guard 接入各种代理：做法、依据、没核实的地方 |
| [PROTECTION_COVERAGE.md](PROTECTION_COVERAGE.md) | 什么受保护、由谁执行、有哪些盲区 |
| [ARCHITECTURE.md](ARCHITECTURE.md) | 组件、调用路径、隔离机制 |
| [THREAT_MODEL.md](THREAT_MODEL.md) | 威胁与对策、不在防御范围内的情况 |
| [POLICY_REFERENCE.md](POLICY_REFERENCE.md) | 决策结果、规则表、授权范围、权限模板、工具 |
| [SECURITY.md](SECURITY.md) | 对系统的全部改动、各项保护的实际强度、数据与隐私、如何报告漏洞 |
| [CODEX_INTEGRATION.md](CODEX_INTEGRATION.md) / [CLAUDE_INTEGRATION.md](CLAUDE_INTEGRATION.md) | 这两个产品自带的权限机制、生成的建议文件、启用与回滚 |
| [TEST_REPORT.md](TEST_REPORT.md) | 实际执行的测试及结果，按证据类型分类 |
| [docs/SECURITY_REVIEW.md](docs/SECURITY_REVIEW.md) | 独立安全复核的发现与处理 |
| [docs/SENTINEL_EVENT_FORMAT.md](docs/SENTINEL_EVENT_FORMAT.md) | 脱敏事件导出格式（JSONL） |
| [docs/PRODUCTION_INTEGRATION_PLAN.md](docs/PRODUCTION_INTEGRATION_PLAN.md) | 后续计划 |
| [CONTRIBUTING.md](CONTRIBUTING.md) | 参与开发 |
| [CHANGELOG.md](CHANGELOG.md) | 版本记录 |

## 状态与许可

早期版本（0.2.0）。接入真实代理的配置是按 2026-12-20 读到的官方文档生成的，**没有在真实的 Antigravity、DeepSeek Harness、Claude Code、Codex、OpenCode、Cline 上运行验证**；每份接入说明里都列出了依据和没核实的地方。验证过的是：测试代码自己发的 MCP 消息经命名管道和转接程序端到端跑通，以及在桌面程序里经 `agentguard-cli mcp` 的管道实测了几种工具调用。欢迎反馈。

发现安全问题请不要开公开的 issue，在仓库 Security 页签里私下报告，见 [SECURITY.md](SECURITY.md)。

MIT 许可，见 [LICENSE](LICENSE)。
