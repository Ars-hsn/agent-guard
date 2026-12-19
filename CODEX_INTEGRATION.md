# Codex 集成说明

本轮只生成可审阅的配置样例。Agent Guard 没有读取、也没有修改你正在使用的 `~/.codex`，没有启动 Codex，也不观察或拦截它的任何操作。沙盒和审批是否生效，由 Codex 自己执行。

## 1. 依据

官方文档 `developers.openai.com/codex`，读取日期 2026-12-19。这些页面现在都重定向到 `learn.chatgpt.com/docs`，下表给的是重定向后的地址。

**读取方式的限制：** 页面是经摘要工具读取的。键名和取值可靠，页面原话不是逐字引用。配置参考页太长，其中 `requirements.toml` 一节没有读到，相关键来自托管配置页和 Windows 页。应用前请对照官方页面再看一遍。

| 主题 | 核实到的内容 | 页面 |
|---|---|---|
| 配置文件 | 用户级 `~/.codex/config.toml`；项目级 `.codex/config.toml` 只对受信任的项目加载 | https://learn.chatgpt.com/docs/config-file/config-basic |
| 隔离配置目录 | `CODEX_HOME` 决定配置、登录状态、日志、会话的根目录，目录必须已存在 | https://learn.chatgpt.com/docs/config-file/environment-variables |
| Profile | `--profile 名称` 叠加 `~/.codex/名称.config.toml`（顶层键）。自 0.134.0 起不再读取 `[profiles.名称]` 表，顶层 `profile = "..."` 不受支持 | https://learn.chatgpt.com/docs/config-file/config-advanced |
| 审批策略 | `approval_policy` 取 `on-request`、`never` 或 `{ granular = … }`。`on-failure` 已弃用。`untrusted` 不再被接受，替代做法是在用户配置里把项目标为 `trust_level = "untrusted"` | https://learn.chatgpt.com/docs/agent-approvals-security.md |
| 沙盒模式 | `sandbox_mode` 取 `read-only`、`workspace-write`、`danger-full-access`。`[sandbox_workspace_write]` 有 `writable_roots`、`network_access` 等，网络默认关闭 | https://learn.chatgpt.com/docs/config-file/config-reference |
| Windows 沙盒 | `[windows] sandbox = "mxc" \| "elevated" \| "unelevated"`。mxc 需要 Windows 11 24H2 build 26100.9278 或 25H2 build 26200.9278；elevated 需要管理员完成一次设置；unelevated 网络隔离较弱，不支持读取拒绝 | https://learn.chatgpt.com/docs/windows/windows-sandbox |
| 环境变量策略 | `[shell_environment_policy]` 的 `inherit`（`all` / `core` / `none`）、`ignore_default_excludes`（默认 `true`，即保留名字带 KEY / SECRET / TOKEN 的变量）、`exclude`、`set` | https://learn.chatgpt.com/docs/config-file/config-advanced |
| 命令规则 | `rules/*.rules`，Starlark 写法 `prefix_rule(pattern, decision, justification)`，决定取 `allow` / `prompt` / `forbidden`，最严格的生效。官方标注为实验性。可用 `codex execpolicy check` 测试 | https://learn.chatgpt.com/docs/agent-configuration/rules |
| 钩子 | 默认开启；位置 `$CODEX_HOME/hooks.json` 等；PreToolUse 可用 `permissionDecision: "deny"` 或退出码 2 拒绝。文档说钩子是护栏，出错、超时或返回格式不对时工具可能照常运行 | https://learn.chatgpt.com/docs/hooks |
| 权限配置（beta） | `default_permissions` 选择配置；`[permissions.<名称>.filesystem]` 的条目取 `read` / `write` / `deny`，`deny` 同时拒绝读写；支持 `extends`。与 `sandbox_mode` 互斥。只管沙盒内的本地命令 | https://learn.chatgpt.com/docs/permissions |
| 子代理 | 继承父回合的沙盒与审批设置，代理文件里的同名键不覆盖父级 | https://learn.chatgpt.com/docs/agent-configuration/subagents |
| MCP | 本地 stdio MCP 进程在命令沙盒之外运行 | https://learn.chatgpt.com/docs/enterprise/security-cookbook |
| 托管要求 | Windows 上 `%ProgramData%\OpenAI\Codex\requirements.toml`，可限定允许的沙盒模式、审批策略、权限配置 | https://learn.chatgpt.com/docs/enterprise/managed-configuration.md |

## 2. 和 Claude Code 的关键差别

Codex 在原生 Windows 上有官方沙盒，这是 Claude Code 没有的。所以 Codex 这边的建议包含真正由操作系统机制执行的部分（工作区写入限制、读取拒绝），前提是沙盒模式被启用，并且沙盒账户本身读不到凭据文件。

第二个前提容易被忽略，见第 4 节。

## 3. 生成的文件

在“工具集成”页选择权限模板后生成，保存在 `data\integrations\codex\<时间戳>\codex\`。每次生成都留一个新版本。

| 文件 | 内容 | 采用后放到哪里 |
|---|---|---|
| `config.suggested.toml` | `approval_policy = "on-request"`；`sandbox_mode` 按模板取 `workspace-write` 或 `read-only`；`[sandbox_workspace_write]` 的 `network_access` 按模板是否允许联网；`[windows] sandbox`；`[shell_environment_policy]` 设 `inherit = "core"`、`ignore_default_excludes = false` 和一组 `exclude` | 合并进 `%USERPROFILE%\.codex\config.toml` |
| `agentguard-<模板>.config.toml` | 同样的设置，做成独立 profile 文件。不改主配置就能试用 | `%USERPROFILE%\.codex\`，用 `codex --profile agentguard-<模板>` 启动 |
| `config.permissions-profile.suggested.toml` | 权限配置（beta）写法：对每条保护规则设 `deny`（只读规则设 `read`），`extends` 内置的 `:workspace` 或 `:read-only`。与上面的主配置建议二选一 | 合并进 `config.toml` |
| `rules/agentguard.rules` | `ssh`、`scp`、`sftp`、`gcloud`、`rsync`、`kubectl` 为 `prompt`；`gcloud … delete` 一类删除云资源的前缀为 `forbidden` | `%USERPROFILE%\.codex\rules\` |
| `README-APPLY.md` | 本次生成的启用与回滚步骤、覆盖的资源清单 | 留在原处阅读 |

每个文件开头都有注释，说明它是建议、没有被应用、依据的文档日期、采用后的位置。路径一律用 `~/…` 写法，文件里不出现你的用户名。

没有生成的两样：

- **`hooks.json`。** 事件名、拒绝方式、文件位置都核实了，文件的完整结构没有逐字核实，所以不生成样例。
- **`AGENTS.md`。** 它是写给模型看的说明，文档没有描述任何强制机制，不能当作权限控制。

两种主配置写法怎么选：

| | `config.suggested.toml` | `config.permissions-profile.suggested.toml` |
|---|---|---|
| 机制成熟度 | 正式 | beta |
| 限制写入范围 | 能 | 能 |
| 拒绝读取凭据目录 | 不能 | 能，需要 mxc 或 elevated |
| 建议 | 先用这个 | 验证通过后再换 |

## 4. 启用步骤与顺序要求

以生成目录里的 `README-APPLY.md` 为准。**顺序不能反**，原因是：

- 如果 Codex 现在是 `danger-full-access` 加 `never`，它不经沙盒，以你的身份运行。
- Codex 的沙盒用户组可能对一些凭据路径有读取权限（云平台凭据、备份密钥目录、AI 工具的登录状态文件）。不经沙盒时，这些权限用不上。
- 两者是“同一时间只有一个生效”的关系。只把模式改回沙盒而不清权限，沙盒账户就立刻读得到这些文件。

所以步骤是：

1. 备份 `config.toml`。
2. **先收回沙盒用户组对凭据路径的访问权限**。先用 `icacls <路径> /save <备份文件> /t` 保存现状，再 `icacls <路径> /remove "<沙盒用户组>" /t`。这一步由你本人执行。Agent Guard 不修改任何访问权限，也不会代你执行。
3. 在隔离目录里试用。“工具集成”页点“准备隔离测试目录”，得到 `data\integrations\isolated-test\codex\`，按 `CODEX_HOME` 的结构摆好了 `config.toml`、profile 文件、`rules\`、`variants\`。执行 `$env:CODEX_HOME = '<该目录>'`。隔离目录里没有登录状态，需要你本人登录。
4. 检查规则：`codex execpolicy check --pretty --rules "<隔离目录>\rules\agentguard.rules" -- ssh example-host`，`decision` 应为 `prompt`。
5. 用 profile 文件试用几天：`codex --profile agentguard-<模板>`，确认日常编译、测试不受影响。
6. 需要读取拒绝时，换成权限配置变体，并先用 `codex sandbox windows` 验证。参数名以 `codex sandbox --help` 为准，官方页面上 `--permissions-profile` 和 `--permission-profile` 两种写法都出现过。
7. 确认后再改主配置。需要完全访问时另建一个单独的 profile 按需使用，不作为默认值。
8. 重启 Codex，再查一遍第 2 步那些路径的访问权限，确认沙盒用户组没有被加回去。

## 5. 回滚

1. 关闭 Codex。
2. `Copy-Item "$env:USERPROFILE\.codex\config.toml.bak-agentguard-<日期>" "$env:USERPROFILE\.codex\config.toml" -Force`。
3. 删除复制过去的 profile 文件和规则文件。
4. 第 2 步收回的访问权限一般不需要恢复，收回它本身就是审计建议。确实要恢复时用 `icacls <上一级目录> /restore <备份文件>`。
5. 重启确认。隔离测试目录和 `data\integrations\` 下的版本目录可以直接删除。

## 6. 当前版本做不到的事

| 事项 | 原因 |
|---|---|
| 在 unelevated 沙盒下拒绝读取 | 官方说明该实现不支持读取拒绝 |
| 拒绝进程启动之后才创建的文件 | 拒绝范围在每个进程启动时快照 |
| 完全保护任何人可写的文件夹 | 官方说明的限制 |
| 给某个子代理单独收紧沙盒或审批 | 子代理继承父回合的设置，只能减少能力，不能另设更严的沙盒 |
| 约束 MCP 服务器、连接器、浏览器与电脑操作 | 在命令沙盒和权限配置之外 |
| 把环境变量清理作为强制要求 | 官方安全手册说明它只是用户默认值 |
| 把钩子或前缀规则当作边界 | 官方说明是护栏 |
| Agent Guard 观察、拦截或接管 Codex | 本软件不注入、不读取会话、不改配置 |

Codex 的电脑操作白名单、各种连接器、远程控制都不在这份配置建议的作用范围内，需要在 Codex 应用和账户里设置。

没有采用的两条信息：研究时看到 openai/codex 问题跟踪里有两条未经证实的报告（elevated 沙盒下 `:root = "deny"` 仍允许外部读取；Windows 应用里父级拒绝挡住了被允许的子路径）。它们不是官方文档，生成器没有依据它们做任何调整，只在这里提一句：读取拒绝请务必按第 4 节第 6 步实测。

## 7. 没有核实、因此没有生成的内容

| 内容 | 情况 |
|---|---|
| `hooks.json` 的完整结构、Windows 上运行钩子的 shell | 没有核实，不生成 |
| 权限配置里按工作区根目录通配拒绝的表结构 | 没有逐字核对，文件里只留了说明 |
| `[shell_environment_policy.filters]` 新写法 | 核实到存在，生成器用的是仍然有效的 `exclude` 数组；两种写法不能在同一层混用 |
| `prefix_rule` 的 `match` / `not_match` 示例格式 | 没有核实，不生成（它们是可选项） |
| Windows 上经 PowerShell 包装的命令如何拆分后匹配规则 | 没有核实 |
| Windows 沙盒是否仍标为实验性、默认读取范围 | 没有核实 |
| 系统级 `config.toml` 的 Windows 路径 | 没有核实，不涉及 |

## 8. 能力覆盖

| 能力 | 状态 | 机制 |
|---|---|---|
| 把命令的写入范围限制在工作区内 | 可用 | `sandbox_mode = "workspace-write"` |
| 原生 Windows 沙盒 | 可用 | `[windows] sandbox` |
| 拒绝命令读取凭据目录 | 部分可用 | 权限配置（beta），需要 mxc 或 elevated |
| 审批策略 | 可用 | `approval_policy` |
| 不把凭据类环境变量传给命令 | 部分可用 | `[shell_environment_policy]` |
| 按命令前缀要求确认或禁止 | 部分可用 | `prefix_rule`，实验性 |
| 工具调用前的钩子 | 部分可用 | `hooks.json`，护栏 |
| 给某个子代理单独收紧沙盒或审批 | 不可用 | 无 |
| 约束 MCP 服务器、连接器、浏览器与电脑操作 | 不可用 | 无 |
| 不能被用户配置放宽的要求 | 可用 | `requirements.toml`，需要管理员权限 |
| 用单独的配置文件试用，不改主配置 | 可用 | `--profile` |
| 在隔离的配置目录里试用 | 可用 | `CODEX_HOME` |
| 项目信任级别 | 可用 | `[projects."<路径>"] trust_level` |
| Agent Guard 观察、拦截或接管 Codex | 不可用 | 无 |

界面“工具集成”页显示的是同一张表（`CodexIntegration.Capabilities`），带限制说明和官方页面链接。

## 9. 兼容性检查

把你现有的 `config.toml` 内容粘贴到“工具集成”页，可以得到检查结果和差异预览。Agent Guard 不会自己去读这个文件。检查器是行级读取，不是完整的 TOML 解析器，看不懂的行会跳过并报数量。检查项：

- `approval_policy = "untrusted"`（错误：已退役，可能导致客户端无法启动）
- `sandbox_mode = "danger-full-access"`（警告）；与 `approval_policy = "never"` 同时出现时再提示第 4 节的顺序要求
- `approval_policy = "on-failure"`（警告：已弃用）
- `[profiles.x]` 表、顶层 `profile` 键（警告：0.134.0 起不再读取）
- `sandbox_mode` 与权限配置同时出现（警告：互斥）
- 没有 `[shell_environment_policy]`，或 `ignore_default_excludes` 没有设为 `false`（警告）
- `[windows] sandbox` 的取值、联网开关、受信任项目的数量、是否配置了 MCP 服务器（提示）

检查结果只回显已知的枚举值，不回显路径和其他取值。MCP 配置里的环境变量只提示“存在”，不显示内容。

## 10. 测试情况

| 类别 | 内容 | 结果 |
|---|---|---|
| 生成器单元测试 | 使用当前文档的键；任何内置模板都不输出已退役的键；根键位于表头之前；每条保护规则在权限配置变体里都有 `deny`；启用步骤里收回访问权限排在启用沙盒之前；文件里不出现用户名 | 已执行，通过 |
| 兼容性检查测试 | 审计记录的配置组合、已退役的键、混用写法、畸形输入、不回显秘密值 | 已执行，通过 |
| 隔离配置目录 | 目录结构与命令行生成正确 | 已执行，通过 |
| 用 Codex 自己的解析器加载生成的 TOML | 需要运行 `codex` | **未执行（需要用户本人操作）** |
| `codex execpolicy check` 检查规则文件 | 需要运行 `codex` | **未执行（需要用户本人操作）** |
| `codex sandbox windows` 验证读取拒绝 | 需要运行 `codex`，并先完成第 4 节第 2 步 | **未执行（需要用户本人操作）** |

生成的 TOML 只经过本项目的行级读取器检查，没有经过完整的 TOML 解析器。测试位于 `tests\AgentGuard.Tests\Integrations\`。

## 11. 这份建议能做什么、做不到什么

| 风险 | 这份建议能做什么 | 做不到什么 |
|---|---|---|
| 代理不经确认、不经沙盒运行 | 把默认值改为工作区沙盒加 `on-request`；远程和云平台命令先确认；删除云资源的前缀禁止 | 不能约束 MCP、连接器、电脑操作；生产身份的分离要在服务器和云平台一侧做 |
| 沙盒账户读得到凭据文件 | 在启用步骤里把“先收回访问权限”排在最前，并在兼容性检查里提示 | 收回访问权限本身需要你执行，本软件不改任何访问权限 |
| AI 账户是进入电脑的远程通道 | 无 | 远程控制、设备配对、连接器在 Codex 应用和账户里设置 |
