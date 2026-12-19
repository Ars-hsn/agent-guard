# Agent Guard

**Local permission governance for AI coding agents on Windows** · [中文](README.md)

Let an AI agent keep writing code, building and testing on its own for hours through Agent Guard's tools, while credentials, production access and high-impact operations stay behind a boundary enforced by the operating system. The boundary only covers operations made through Agent Guard's tools; the agent's own built-in tools are outside it (see below). Portable, no administrator rights, no network, all data stays on your machine.

Connects to agents that support stdio MCP servers: **Google Antigravity, DeepSeek Harness, Claude Code, OpenAI Codex, OpenCode, Cline** and others (connection snippets follow each product's official documentation and have not been run against these products).

> The user interface and most documentation are in Simplified Chinese. English and Japanese cover navigation, page titles and status words only.

## Get started

1. Download `AgentGuard-<version>-win-x64.zip` (currently `AgentGuard-0.2.0-win-x64.zip`) from [Releases](../../releases), unzip it anywhere and run `AgentGuard.exe`. The package bundles the .NET runtime; nothing else to install on 64-bit Windows 10 / 11.
2. In the welcome dialog choose to enable isolation and create the sample workspace. Then create a workspace, or import an existing folder (it is **copied** into Agent Guard's data directory), and switch on "allow AI agents to connect" for it.
3. Open *Integrations → Connect an AI agent (MCP)*, pick your agent and paste the generated snippet into the agent's MCP settings.

From then on, everything the agent does *through Agent Guard* is checked by the policy engine, confirmed with you when needed, confined to the workspace for file operations, executed inside a Windows AppContainer sandbox for commands (no access to files outside the workspace, no access to your environment variables, no network by default) and written to a local audit log.

## What it governs and what it does not

| | |
|---|---|
| **Governed** | Operations the agent performs **through Agent Guard's tools**: reading and writing files, building, testing, running scripts and commands. Enforced by the tool broker and the OS sandbox. |
| **Not governed** | The agent's **own built-in** terminal, file editing, browser and connectors. They do not pass through Agent Guard and keep running as you. To make the boundary meaningful you have to disable or restrict them in the agent's own settings; Agent Guard only gives advice and never edits another product's configuration. |
| **Not governed** | Agents that are not connected, and every other program on the computer. Agent Guard is not system-wide monitoring: no process injection, no drivers or services, no reading of other programs' data. |
| **Not defended** | A program running as the same Windows user (including a connected agent using its own terminal) tampering with Agent Guard's own data and logs, terminating it, or switching on "allow AI agents to connect" for a workspace: `agentguard-cli workspace allow-agents` or editing the data directory both do it. The switch does not stop same-user processes. |

A governed workspace is a copy inside the data directory, not your original project folder: Agent Guard never changes access permissions on your other folders, and changes are not synced back automatically. Import skips credential-like files (`.env`, `*.pem`, `id_rsa` and similar), dot-directories (`.git`, `.ssh` and similar) and links **by name only**; a secret written inside an ordinary file is copied and the agent can read it, so move such content out first. See [PROTECTION_COVERAGE.md](PROTECTION_COVERAGE.md) for the full coverage matrix and known blind spots.

## How it works

- The agent launches `agentguard-cli mcp --workspace <workspace id> --home <data directory>` as a local stdio MCP server. That process is only a relay to the desktop app over a named pipe restricted to the current Windows user. No network port is opened. If the desktop app is not running, the relay starts it (visible window).
- Workspaces refuse agent connections by default. Which permission profile applies is set on the workspace; the agent cannot choose it.
- Each tool call becomes a request to the policy engine: allow, deny, require approval, read-only, isolate, expired or unsupported, each with a rule id and a reason.
- Approvals happen in a desktop dialog. Nothing the agent sends can act as an approval.
- Process tools run in an AppContainer with a per-task identity plus a Job Object. If isolation is not enabled they do not start; there is no fallback to unsandboxed execution.
- The audit log is append-only, hash-chained and redacted; it records no command text, output or file contents.

## Build from source

Windows 10 / 11 and the .NET 10 SDK.

```powershell
dotnet run --project src\AgentGuard.App
.\scripts\test.ps1
.\scripts\package.ps1
```

## Changes made to your system, and how to undo them

Two persistent things, both only after you enable isolation: AppContainer profiles are registered for the current user, and access entries for those container identities are added to folders inside Agent Guard's own data directory. No registry settings, services, drivers or startup entries. While the desktop app runs it also holds a local named pipe for the current user, which disappears when the app closes; importing reads the folder you choose but does not modify it.

To undo: remove the `agent-guard` entry from each agent's MCP configuration, use *Settings → Isolation → Remove isolation configuration* (or `agentguard-cli isolation remove --orphans`), then delete the program folder.

## Status

Early (0.2.0). The connection snippets are generated from each product's official documentation as read on 2026-12-20 and have **not been run against real installations of Antigravity, DeepSeek Harness, Claude Code, Codex, OpenCode or Cline**; every generated guide lists its sources and what was not verified. What was verified: JSON-RPC messages sent by the test code pass end to end through the named pipe and the relay, and a few tool calls were tried by hand over the `agentguard-cli mcp` pipe against the desktop app. Feedback is welcome. Report vulnerabilities privately through GitHub's private vulnerability reporting (the repository's Security tab), see [SECURITY.md](SECURITY.md).

MIT licensed, see [LICENSE](LICENSE).
