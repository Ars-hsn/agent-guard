# Claude Code 集成说明

本轮只生成可审阅的配置样例。Agent Guard 没有读取、也没有修改你正在使用的 `~/.claude`，没有启动 Claude Code，也不观察或拦截它的任何操作。规则是否生效，由 Claude Code 自己执行。

## 1. 依据

官方文档 `code.claude.com/docs`，读取日期 2026-12-19。下表每一项都来自对应页面；没能核实的内容在第 6 节单独列出，生成器不会输出它们。

| 主题 | 核实到的内容 | 页面 |
|---|---|---|
| 设置文件 | 用户级 `%USERPROFILE%\.claude\settings.json`，项目级 `.claude/settings.json`，本地 `.claude/settings.local.json`，托管 `C:\Program Files\ClaudeCode\managed-settings.json`。优先级从高到低：托管、命令行、本地、项目、用户。`permissions.allow` 这类列表键在多个文件之间合并 | https://code.claude.com/docs/en/settings.md |
| 隔离配置目录 | 环境变量 `CLAUDE_CONFIG_DIR` 改变配置目录，可在 shell、用户设置或托管设置里设置；在项目级和本地设置里无效 | https://code.claude.com/docs/en/env-vars.md |
| 权限规则 | `permissions.allow` / `ask` / `deny`、`defaultMode`、`disableBypassPermissionsMode`（取值 `"disable"`）。规则写法 `Tool(限定)`。判定顺序固定为 deny、ask、allow，先匹配到的生效 | https://code.claude.com/docs/en/permissions.md |
| 路径写法 | Read / Edit 规则用 gitignore 语法。`//路径` 是文件系统绝对路径，`~/路径` 相对用户目录，`**/名字` 匹配任意深度。Windows 路径先归一化为 POSIX 形式，`C:\Users\x` 写成 `//c/Users/x` | https://code.claude.com/docs/en/permissions.md |
| 权限模式 | `default`（别名 `manual`）、`acceptEdits`、`plan`、`auto`、`dontAsk`、`bypassPermissions`。`auto` 和 `bypassPermissions` 在项目级和本地设置里不生效 | https://code.claude.com/docs/en/permission-modes.md |
| 钩子 | `hooks.<事件>[]`，每项含 `matcher` 和 `hooks` 数组；命令钩子的 `type` 为 `command`，可选 `shell`（`bash` 或 `powershell`）、`timeout`、`onFailure`（`continue` 或 `block`）。PreToolUse 的输入有 `tool_name`、`tool_input`，子代理调用时带 `agent_id`、`agent_type`。退出码 2 是阻止；`hookSpecificOutput.permissionDecision` 取 `allow` / `deny` / `ask` | https://code.claude.com/docs/en/hooks.md |
| 沙盒 | 只支持 macOS、Linux、WSL2。文档写明 Windows 上要在 WSL2 里运行才能用 | https://code.claude.com/docs/en/sandboxing.md |
| 子代理 | `.claude/agents/*.md` 的前置信息支持 `tools`、`disallowedTools`、`permissionMode`。子代理继承父会话的权限规则 | https://code.claude.com/docs/en/sub-agents.md |
| 托管设置 | 托管设置优先级最高；`allowManagedPermissionRulesOnly` 让托管设置成为唯一的权限规则来源 | https://code.claude.com/docs/en/managed-settings.md |

## 2. 官方文档自己说明的限制

这些限制决定了这份建议能做到什么。

- **拒绝规则只管内置文件工具。** 文档说明 Read 拒绝规则不覆盖“自己打开文件的子进程，例如 Python 或 Node 脚本”。Claude Code 用 Bash 或 PowerShell 启动的命令去读 `~\.ssh`，拒绝规则拦不住。
- **Bash 规则不是安全边界。** 规则匹配的是 Claude 写出的命令文本。文档举的例子：拒绝 `curl` 的规则不匹配 `/usr/bin/curl`，也不匹配 `sh -c 'curl ...'`。
- **原生 Windows 没有操作系统沙盒。** 能补上前两条的官方机制只在 WSL2 下可用。
- **钩子返回 allow 不能推翻规则。** 文档说明无论钩子返回什么，deny 和 ask 规则都照常判定。
- **子代理继承父会话的规则。** 父会话处于 `bypassPermissions`、`acceptEdits` 或 `auto` 时，子代理自己的 `permissionMode` 被忽略。

结论：在原生 Windows 上，Claude Code 的官方机制能减少误读、误操作，不能构成对凭据文件的强制保护。deny 规则只是降低误读，真正的保证来自身份与访问权限的分离。

## 3. 生成的文件

在“工具集成”页选择权限模板后生成，保存在 `data\integrations\claude-code\<时间戳>\claude\`。每次生成都留一个新版本，旧版本不覆盖。

| 文件 | 内容 | 采用后放到哪里 |
|---|---|---|
| `settings.suggested.json` | `permissions`：对每条保护规则生成 `Read(...)`、`Edit(...)` 拒绝；对工作区内常见凭据文件名（`.env`、`*.pem`、`id_rsa` 等）生成拒绝；`Bash(ssh *)`、`Bash(scp *)`、`Bash(gcloud *)` 等生成询问；模板带有编译、测试工具时生成对应的允许；`defaultMode` 按模板选择；`disableBypassPermissionsMode` 设为 `disable` | 合并进 `%USERPROFILE%\.claude\settings.json`，或放到 `<项目>\.claude\settings.json` |
| `hooks/agentguard-pretooluse.ps1` | PreToolUse 钩子样例。工具输入里提到受保护路径时返回 `deny`；文件工具的目标是常见凭据文件名时返回 `deny`；其余情况不输出任何决定，正常权限流程照常进行。不写日志，不回显工具输入。自身出错时以退出码 2 结束（失败即关闭）。纯 ASCII | `%USERPROFILE%\.claude\hooks\` |
| `hooks/settings.hooks-fragment.json` | 把钩子接进 `settings.json` 的 `hooks` 节片段，`onFailure` 为 `block` | 合并进 `settings.json` |
| `agents/readonly-reviewer.md` | 只读子代理样例，`tools: Read, Grep, Glob` | `<项目>\.claude\agents\` 或 `%USERPROFILE%\.claude\agents\` |
| `managed-settings.sample.json` | 托管设置样例：同一组拒绝规则加 `disableBypassPermissionsMode`。可选，需要管理员权限 | `C:\Program Files\ClaudeCode\managed-settings.json` |
| `README-APPLY.md` | 本次生成的启用与回滚步骤、覆盖的资源清单 | 留在原处阅读 |
| `*.json.README.txt` | JSON 不能带注释，说明写在同名的文本文件里 | 留在原处阅读 |

规则里的路径一律用 `~/…` 写法，文件里不出现你的用户名。

`defaultMode` 的选择：

| 模板特征 | 取值 | 原因 |
|---|---|---|
| 没有写入工具（例如“自定义”起点） | `plan` | 只读 |
| 涉及生产的模板（只读运维、生产维护） | `default` | 每类操作第一次出现都询问 |
| 开发类模板 | `acceptEdits` | 文件编辑自动接受，命令按规则处理 |

你平时用 auto 模式的话，可以把 `defaultMode` 一行删掉再合并。

## 4. 启用步骤

以生成目录里的 `README-APPLY.md` 为准，它带有当次模板的具体内容。概要：

1. 在隔离目录里试用。“工具集成”页点“准备隔离测试目录”，得到 `data\integrations\isolated-test\claude-code\`，里面是按配置目录摆好的 `settings.json`、`settings.with-hook.json`、`hooks\`、`agents\`。在 PowerShell 里执行 `$env:CLAUDE_CONFIG_DIR = '<该目录>'` 后启动 `claude`。隔离目录里没有登录状态，需要你本人登录。
2. 备份：`Copy-Item "$env:USERPROFILE\.claude\settings.json" "$env:USERPROFILE\.claude\settings.json.bak-agentguard-$(Get-Date -Format yyyyMMdd)"`。
3. 把 `permissions` 的 deny、ask（以及你认可的 allow）合并进现有文件。是合并，不是覆盖，保留原有的其他键。
4. 钩子可选：复制脚本，合并片段，路径不同就改 `command`。
5. 重启 Claude Code，确认规则已加载，再试一次读取受保护路径。

这份建议覆盖的是“拒绝读取凭据位置”（`.ssh`、云平台凭据等保护规则里列出的路径）。另一件值得做的事——在自动模式的环境说明里写明哪些主机别名和实例属于生产——需要你自己写，原因见第 6 节。

## 5. 回滚

1. 关闭 Claude Code。
2. `Copy-Item "$env:USERPROFILE\.claude\settings.json.bak-agentguard-<日期>" "$env:USERPROFILE\.claude\settings.json" -Force`。原来没有这个文件的，删除新建的文件。
3. 删除复制过去的钩子脚本和子代理样例。
4. 放过托管设置的，用管理员身份删除 `C:\Program Files\ClaudeCode\managed-settings.json`。
5. 重启确认。隔离测试目录和 `data\integrations\` 下的版本目录可以直接删除，它们和正式配置无关。

## 6. 没有核实、因此没有生成的内容

| 内容 | 情况 |
|---|---|
| 自动模式的环境说明（`autoMode` 的键） | 文档读取时没有核实键名，不生成 |
| `permissions.blockReadsOutsideWorkingDirectories`、`blockWritesOutsideWorkingDirectories` | 文档列出了键名，取值类型没有核实，不生成 |
| `sandbox.filesystem.*`、`sandbox.network.*` | 原生 Windows 不适用，取值格式也没有核实，不生成 |
| `CLAUDE_CODE_SUBPROCESS_ENV_SCRUB=1` | 文档确认存在，Windows 上的表现和完整清单没有核实，只在能力表里提到 |
| PowerShell 工具的权限规则写法 | 没有核实，规则里只生成 `Bash(...)`；钩子的 `matcher` 里包含 `PowerShell` |
| `apiKeyHelper` | 细节没有核实，不涉及 |
| auto 模式下 ask 规则的具体表现 | 没有核实，请在隔离目录里试一次 |

## 7. 能力覆盖

| 能力 | 状态 | 机制 | 限制 |
|---|---|---|---|
| 按路径拒绝内置文件工具读取、编辑受保护资源 | 可用 | `permissions.deny` | 只约束内置文件工具 |
| 阻止命令启动的子进程自己读取受保护文件 | 不可用 | 无 | 官方文档说明的限制；原生 Windows 无沙盒 |
| 通向生产环境的命令先询问 | 部分可用 | `permissions.ask` | 匹配命令文本，不是安全边界 |
| 工具调用前的钩子拦截 | 部分可用 | `hooks.PreToolUse` | 护栏；样例做字符串匹配 |
| 钩子识别调用来自哪个子代理 | 可用 | `agent_id`、`agent_type` | 只是识别 |
| 给自定义子代理收窄工具 | 部分可用 | 前置信息 `tools` 等 | 继承父会话规则 |
| 操作系统级沙盒（原生 Windows） | 不可用 | 无 | 仅 macOS、Linux、WSL2 |
| 禁止进入 bypassPermissions 模式 | 可用 | `disableBypassPermissionsMode` | — |
| 不能被项目或用户设置覆盖的规则 | 可用 | 托管设置 | 需要管理员权限 |
| 清理传给子进程的凭据类环境变量 | 部分可用 | `CLAUDE_CODE_SUBPROCESS_ENV_SCRUB` | Windows 表现未核实，未写入建议 |
| 在隔离的配置目录里试用 | 可用 | `CLAUDE_CONFIG_DIR` | 需要你本人登录 |
| Agent Guard 观察、拦截或接管 Claude Code | 不可用 | 无 | 本软件不注入、不读取会话、不改配置 |

界面“工具集成”页显示的是同一张表（`ClaudeCodeIntegration.Capabilities`），带每一行的官方页面链接。

## 8. 兼容性检查

把你现有的 `settings.json` 内容粘贴到“工具集成”页，可以得到检查结果和与建议之间的差异预览。Agent Guard 不会自己去读这个文件。检查项：

- 不是合法 JSON（错误）
- 没有 `permissions` 节，或 `deny` 为空（警告）
- `defaultMode` 是 `bypassPermissions`（错误）
- `allow` 里有不带限定的 `Bash` 或 `PowerShell`（警告）
- 内置保护资源里有哪些没有对应的 `Read` 拒绝规则（警告，逐项列名）
- 没有针对 `ssh` 的询问或拒绝规则、没有 PreToolUse 钩子、没有禁用 bypass 模式（提示）

检查结果只回显已知的枚举值；其余取值先经脱敏，不会把粘贴内容里的令牌显示出来。

## 9. 测试情况

| 类别 | 内容 | 结果 |
|---|---|---|
| 生成器单元测试 | 每个内置模板生成的 JSON 都能解析；每条保护规则都有 Read、Edit 拒绝；只输出核实过的键；文件里不出现用户名 | 已执行，通过 |
| 兼容性检查测试 | 代表性输入、畸形输入、不回显秘密值 | 已执行，通过 |
| 钩子样例的真实执行 | 用 Windows PowerShell 实际运行生成的脚本，输入为虚构的钩子 JSON，用户目录为虚构路径：受保护路径被拒绝；普通开发调用不输出决定；畸形输入以退出码 2 结束 | 已执行，通过 |
| 隔离配置目录 | 目录结构与命令行生成正确 | 已执行，通过 |
| 在真实 Claude Code 里加载这些配置 | 需要你的登录状态 | **未执行（需要用户本人操作）** |

测试位于 `tests\AgentGuard.Tests\Integrations\`。

## 10. 这份建议能做什么、做不到什么

| 风险 | 这份建议能做什么 | 做不到什么 |
|---|---|---|
| 代理不经确认运行，同一身份握有生产通道 | 给内置工具加拒绝规则；`ssh`、`gcloud` 等命令先询问 | 不能阻止命令自己读私钥；生产身份的分离要在服务器和云平台一侧做 |
| 凭据文件的 Windows 访问权限过宽 | 无。那是访问权限问题 | 见 `CODEX_INTEGRATION.md` 第 4 节的顺序要求 |
| AI 账户是进入电脑的远程通道 | 无 | 远程控制、设备配对、两步验证在账户侧设置 |
