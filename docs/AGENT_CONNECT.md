# 把 Agent Guard 接入 AI 代理（MCP）

版本 0.2.0。依据 2026-12-20 读到的各产品官方文档。**下面的配置都没有在真实的产品上逐一运行验证过**；每一节都写了依据和没核实的地方。如果你验证过，欢迎反馈版本号和结果。

## 原理

```
AI 代理 ──stdio──► agentguard-cli.exe mcp ──命名管道（仅当前用户）──► Agent Guard 桌面程序
                     （只转接，不做判定）                              策略判定 → 授权窗口 → 工具代理 / AppContainer 沙盒 → 审计
```

- 代理把 `agentguard-cli.exe mcp --workspace <工作区> --home <数据目录>` 当作一个本地 stdio MCP 服务器启动。
- 这个小程序只负责转接。桌面程序没开时它会把桌面程序打开（窗口可见），因为需要你确认的操作只能在那个窗口里确认。
- 不监听任何网络端口；命名管道只对当前 Windows 用户开放。
- 用哪个权限模板由**工作区**决定，代理改不了。工作区默认**不允许**代理连接，要你在“工作区”页手动打开。

## 代理能用到的工具

| 工具 | 作用 | 由谁执行 |
|---|---|---|
| `fs_read` / `fs_list` | 读文件（512 KB 以内）、列目录 | 工具代理 |
| `fs_write` / `fs_delete` | 写文件、删除（删目录要你确认） | 工具代理 |
| `dotnet_build` / `dotnet_test` / `dotnet_run` | .NET 编译、测试、运行 | AppContainer 沙盒 |
| `python_run` / `python_unittest` | 运行 Python 脚本、单元测试 | AppContainer 沙盒 |
| `shell_exec` | 在沙盒里执行 cmd 命令行 | AppContainer 沙盒 |
| `guard_status` | 查看绑定的工作区、模板、沙盒状态 | — |

只列出工作区权限模板里有的工具。路径一律相对工作区根目录；工作区外的路径、工作区内名字像凭据的文件都会被拒绝。沙盒里的进程读不到工作区外的文件，看不到你的环境变量，默认不能联网。没有启用隔离时，进程类工具不运行，也不会降级为无沙盒运行。

每个结果的第一行是机器可读的结论，例如 `[agent-guard] decision=Allow rule=AG-100 executed=true exit_code=0`。`executed=false` 表示操作没有发生。

## 最重要的一条限制

**代理自带的工具不经过 Agent Guard。** Antigravity、Claude Code、Codex、DeepSeek Harness 都有自己的终端和文件编辑工具，接入 Agent Guard 不会让它们消失，也不会约束它们。要让这条边界有意义：

1. 在代理的设置里把自带的终端命令改成“每次询问”或直接关闭；
2. 在给代理的规则 / 指令里要求它使用 `agent-guard` 的工具；
3. 记住第 2 条只是提示，不是强制——模型可以不听。真正的强制只覆盖经 Agent Guard 发起的那部分。

## 三步接入

1. **工作区**：新建一个，或“导入现有文件夹”（复制一份进来）。在工作区详情里点“允许 AI 代理连接…”。
2. **工具集成 → 接入 AI 代理（MCP）**：选工作区和代理，复制配置。
3. 把配置粘贴到代理的 MCP 设置里，重启代理。在代理里调用一次 `guard_status` 确认连上了；Agent Guard 的“AI 代理”页会列出这次连接。

命令行也能生成同样的配置：

```powershell
.\agentguard-cli.exe connect --workspace <工作区> --agent antigravity
```

`--agent` 可选：`antigravity`、`deepseek-harness`、`claude-code`、`codex`、`opencode`、`cline`、`generic`。

## 各产品

下面的配置路径和键名来自官方文档；具体片段请以程序生成的为准（里面带着你电脑上的实际路径）。

### Google Antigravity

- 配置文件：`%USERPROFILE%\.gemini\config\mcp_config.json`（全局），或项目里的 `.agents\mcp_config.json`。
- 打开方式：代理侧栏“…” → MCP Servers → Manage MCP Servers → View raw config。
- 格式：`{"mcpServers": {"agent-guard": {"command": "...", "args": [...]}}}`。
- 收紧自带工具：权限预设用 Request Review，不用 Turbo；可以开 Strict mode；关闭“Agent non-workspace file access”；要强制拦截可以用它的 PreToolUse hooks（官方说明用户级和工作区级 hooks 出错时放行）。
- 没核实：文档页经摘要工具读取；App 的“+ Custom”只接受 https 地址，本地服务器要改文件；第三方文章里的旧路径 `.gemini\antigravity\mcp_config.json` 在当前官方文档里没有出现。
- 依据：antigravity.google/docs/mcp、/docs/permissions、/docs/sandbox、/docs/hooks。

### DeepSeek Harness

- DeepSeek 官方的开源代理（开发者预览版，官方说明配置格式可能有不兼容变化）。
- 配置文件：`%USERPROFILE%\.dsh\cordis.patch.yml`（所有 profile）或 `%USERPROFILE%\.dsh\profiles\<名称>\cordis.patch.yml`，YAML 格式，用 `@deepseek-ai/dsh-mcp-client` 插件，`transport: stdio`。官方要求合并，不要覆盖。
- 临时试用：`dsh web --patch <文件>`。
- 工具在它那边的名字是 `mcp__agent-guard__fs_read` 这种形式。
- 没核实：完整路径由官方的两句话拼出；桌面版用哪个 profile、改完是否必须重启，官方没写；自带工具的权限设置没有查到说明，所以不给建议配置。
- 依据：deepseek-harness.github.io/deepseek-harness/en/guide/mcp-memory。

### 用 DeepSeek 模型跑的其他代理

MCP 是在你本机的代理程序里连接的，和模型由谁提供无关。用 DeepSeek 模型跑 Claude Code（`ANTHROPIC_BASE_URL` 指向 DeepSeek 的兼容接口）、Codex、OpenCode、Cline 时，按下面对应产品的做法接入即可。

### Claude Code

- 项目根目录的 `.mcp.json`（`mcpServers` 格式），或 `claude mcp add --transport stdio agent-guard -- <命令> <参数>`。
- 收紧自带工具：见 [CLAUDE_INTEGRATION.md](../CLAUDE_INTEGRATION.md)，用 deny / ask 规则限制 Bash、Read、Edit。原生 Windows 上 Claude Code 没有操作系统沙盒。
- 依据：code.claude.com/docs/en/mcp。

### OpenAI Codex

- `%USERPROFILE%\.codex\config.toml` 里加 `[mcp_servers.agent-guard]`，或 `codex mcp add agent-guard -- <命令> <参数>`。
- 想先不动现有配置：把 `CODEX_HOME` 指到空目录试。
- 收紧自带工具：见 [CODEX_INTEGRATION.md](../CODEX_INTEGRATION.md)。
- 没核实：文档页经摘要工具读取。
- 依据：learn.chatgpt.com/docs/extend/mcp。

### OpenCode

- `opencode.json`（项目）或 `%USERPROFILE%\.config\opencode\opencode.json`，新版写在 `mcp.servers` 下，`type: local`，命令和参数是同一个数组；或 `opencode mcp add`。
- 没核实：旧版直接写在 `mcp` 下的格式是否仍有效。
- 依据：opencode.ai/docs/mcp-servers/。

### Cline

- 在 Cline 的 MCP Servers 面板点 Configure，打开 `cline_mcp_settings.json`，合并进 `mcpServers`。不要把 Agent Guard 的工具加进 `autoApprove`。
- 依据：docs.cline.bot/mcp/configuring-mcp-servers。

### 其他支持 MCP 的代理

大多数客户端都接受 `mcpServers` 写法；只让填“命令”和“参数”的，填 `agentguard-cli.exe` 的完整路径和 `mcp --workspace <工作区> --home <数据目录>`。只支持 stdio 方式，不提供 HTTP 地址。

## 撤销

- 把 `agent-guard` 一项从代理配置里删掉；
- 或在 Agent Guard 的“工作区”页关闭“允许 AI 代理连接”：已连接的代理会被立即断开，之后的调用都会被拒绝；
- “安全总览”的紧急停止会结束全部受控任务并断开所有代理。

## 常见问题

**代理说连不上。** Agent Guard 桌面程序要在运行（转接程序会尝试打开它）。配置里的路径必须是发布版里 `agentguard-cli.exe` 的完整路径，`--home` 要和桌面程序用的数据目录一致。

**每次调用都被拒绝，说工作区不接受连接。** 到“工作区”页打开“允许 AI 代理连接”。代理通过 MCP 改不了这个开关；但它是本机的一个设置，同一 Windows 用户下的任何程序（包括代理自带的终端）在桌面程序没开时都能用命令行打开它——这个开关挡不住同用户进程。

**编译、运行命令都说没启动。** 隔离没有启用。到“设置 → 隔离环境”启用。

**代理还是在用它自己的终端。** 见上面“最重要的一条限制”。
