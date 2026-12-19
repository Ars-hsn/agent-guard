using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentGuard.Core;

namespace AgentGuard.Integrations;

/// <summary>一种 AI 代理的接入说明：一段可以粘贴的配置，加上放在哪里、依据是什么、还有什么没核实。</summary>
public sealed record AgentConnectGuide
{
    public required string Id { get; init; }
    public required string Product { get; init; }
    /// <summary>配置片段的格式：json / toml / yaml / powershell。</summary>
    public required string Format { get; init; }
    /// <summary>配置文件的位置（带 %USERPROFILE% 占位符，不写出用户名）。命令行方式时为空。</summary>
    public string ConfigLocation { get; init; } = "";
    public required string Snippet { get; init; }
    /// <summary>另一种等价写法（例如一条命令），没有就为空。</summary>
    public string AlternativeSnippet { get; init; } = "";
    public string AlternativeLabel { get; init; } = "";
    public IReadOnlyList<string> Steps { get; init; } = [];
    /// <summary>怎样收紧这个代理自带的工具（Agent Guard 管不到的那部分）。只是建议。</summary>
    public IReadOnlyList<string> BuiltInToolAdvice { get; init; } = [];
    public IReadOnlyList<string> Caveats { get; init; } = [];
    public IReadOnlyList<string> Sources { get; init; } = [];
}

/// <summary>
/// 为各种支持 MCP 的 AI 代理生成“把 Agent Guard 加为 MCP 服务器”的配置片段。
/// 只生成文字，由用户自己粘贴到代理的配置里；这里不读取、不写入任何代理的配置文件。
/// 接入之后受 Agent Guard 约束的只是经它的工具发起的操作，代理自带的终端和文件工具不在其内。
/// </summary>
public static class AgentConnect
{
    public const string ServerName = "agent-guard";
    public const string BasisDate = "2026-12-20";

    public const string Common =
        "这段配置让代理多出一组由 Agent Guard 把关的工具（fs_read、fs_write、shell_exec 等）。" +
        "代理自带的终端、文件编辑不经过 Agent Guard，不受它约束。";

    public static readonly IReadOnlyList<(string Id, string Name)> Products =
    [
        ("antigravity", "Google Antigravity"),
        ("deepseek-harness", "DeepSeek Harness"),
        ("claude-code", "Claude Code"),
        ("codex", "OpenAI Codex"),
        ("opencode", "OpenCode"),
        ("cline", "Cline"),
        ("generic", "其他支持 MCP 的代理"),
    ];

    /// <param name="cliPath">agentguard-cli.exe 的完整路径。</param>
    /// <param name="homeRoot">Agent Guard 数据目录。写进参数里，保证代理启动的转接程序和桌面程序用的是同一个。</param>
    /// <param name="workspaceId">工作区编号。写编号而不是名称：名称可以重复、可以改，也可能含有特殊字符。</param>
    public static IReadOnlyList<AgentConnectGuide> Build(string cliPath, string homeRoot, string workspaceId)
    {
        string[] args = ["mcp", "--workspace", workspaceId, "--home", homeRoot];
        return
        [
            Antigravity(cliPath, args),
            DeepSeekHarness(cliPath, args),
            ClaudeCode(cliPath, args),
            Codex(cliPath, args),
            OpenCode(cliPath, args),
            Cline(cliPath, args),
            Generic(cliPath, args),
        ];
    }

    public static AgentConnectGuide? Find(IReadOnlyList<AgentConnectGuide> guides, string id) =>
        guides.FirstOrDefault(g => g.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------ 各产品

    private static AgentConnectGuide Antigravity(string cli, string[] args) => new()
    {
        Id = "antigravity", Product = "Google Antigravity", Format = "json",
        ConfigLocation = @"%USERPROFILE%\.gemini\config\mcp_config.json（全局）或 <项目>\.agents\mcp_config.json（只对该项目）",
        Snippet = McpServersJson(cli, args),
        Steps =
        [
            "在 Antigravity IDE 的代理侧栏点“…” → MCP Servers → Manage MCP Servers → View raw config，打开上面的文件。",
            "把片段里的 \"agent-guard\" 一项合并进 mcpServers（文件里已有别的服务器时不要覆盖）。",
            "保存后回到 MCP Servers 页面刷新，确认 agent-guard 出现并列出了工具。",
            "Antigravity 对没有配置过的 MCP 工具默认会先问你；这一层确认和 Agent Guard 自己的授权窗口是两回事。",
        ],
        BuiltInToolAdvice =
        [
            "权限预设用 Request Review（默认），不要用 Turbo。",
            "IDE 里可以开 Strict mode：强制逐项确认、忽略终端允许名单、启用沙盒且不联网。",
            "关闭“Agent non-workspace file access”，不让它读写工作区以外的文件。",
            "需要强制而不是提醒时，用它的 hooks（%USERPROFILE%\\.gemini\\config\\hooks.json 的 PreToolUse 可以返回 deny）。注意官方说明用户级和工作区级的 hooks 出错时是放行的。",
        ],
        Caveats =
        [
            "Antigravity 的文档页是经摘要工具读取的，键名请以官方原文为准。",
            "Antigravity App 的“+ Custom”对话框只接受 https 地址；本地 stdio 服务器要直接改配置文件。",
            "第三方文章里常见的旧路径 %USERPROFILE%\\.gemini\\antigravity\\mcp_config.json 在当前官方文档里没有出现。",
            "没有在真实的 Antigravity 上运行验证过。",
        ],
        Sources = ["https://antigravity.google/docs/mcp", "https://antigravity.google/docs/permissions", "https://antigravity.google/docs/sandbox", "https://antigravity.google/docs/hooks"],
    };

    private static AgentConnectGuide DeepSeekHarness(string cli, string[] args)
    {
        var sb = new StringBuilder();
        sb.Append("- insert:\n");
        sb.Append("    - id: mcp-agent-guard\n");
        sb.Append("      name: '@deepseek-ai/dsh-mcp-client'\n");
        sb.Append("      config:\n");
        sb.Append("        serverName: ").Append(ServerName).Append('\n');
        sb.Append("        transport: stdio\n");
        sb.Append("        command: ").Append(YamlString(cli)).Append('\n');
        sb.Append("        args:\n");
        foreach (var a in args) sb.Append("          - ").Append(YamlString(a)).Append('\n');
        sb.Append("        env: {}\n");
        return new AgentConnectGuide
        {
            Id = "deepseek-harness", Product = "DeepSeek Harness", Format = "yaml",
            ConfigLocation = @"%USERPROFILE%\.dsh\cordis.patch.yml（对所有 profile 生效）或 %USERPROFILE%\.dsh\profiles\<名称>\cordis.patch.yml",
            Snippet = sb.ToString(),
            AlternativeLabel = "只想临时试一次：把片段存成一个文件，然后",
            AlternativeSnippet = "dsh web --patch <刚才保存的文件>",
            Steps =
            [
                "把片段合并进上面的 cordis.patch.yml（官方要求合并，不要覆盖已有内容；文件不存在就新建）。",
                "重新启动 DeepSeek Harness。",
                "接入后工具在它那边的名字是 mcp__agent-guard__fs_read 这种形式。",
            ],
            BuiltInToolAdvice =
            [
                "DeepSeek Harness 自带的终端和文件工具不经过 Agent Guard。官方文档里没有查到与之对应的权限设置说明，这里不给出猜测的配置。",
            ],
            Caveats =
            [
                "DeepSeek Harness 目前是开发者预览版，官方说明配置格式可能有不兼容的变化。",
                "完整路径 %USERPROFILE%\\.dsh\\cordis.patch.yml 是由官方的两句话拼出来的（DSH_HOME 默认 ~/.dsh；Windows 数据目录是 %USERPROFILE%\\.dsh），不是官方原文里的一行。",
                "桌面版用的是哪个 profile、改完是否必须重启，官方文档没有写；第三方文章说放在 profiles\\web\\ 下并需要重启。",
                "没有在真实的 DeepSeek Harness 上运行验证过。",
            ],
            Sources = ["https://deepseek-harness.github.io/deepseek-harness/en/guide/mcp-memory", "https://github.com/deepseek-ai/deepseek-harness"],
        };
    }

    private static AgentConnectGuide ClaudeCode(string cli, string[] args) => new()
    {
        Id = "claude-code", Product = "Claude Code", Format = "json",
        ConfigLocation = @"<项目根目录>\.mcp.json",
        Snippet = McpServersJson(cli, args),
        AlternativeLabel = "或者用一条命令添加（写入你的 Claude Code 用户配置）",
        AlternativeSnippet = $"claude mcp add --transport stdio {ServerName} -- {string.Join(" ", new[] { cli }.Concat(args).Select(PsQuote))}",
        Steps =
        [
            "在你要用 Claude Code 打开的那个文件夹里新建 .mcp.json，内容就是上面的片段；或者运行下面那条命令。",
            "启动 Claude Code，用 /mcp 查看 agent-guard 是否已连接。",
            "用 DeepSeek 模型跑 Claude Code（把 ANTHROPIC_BASE_URL 指到 DeepSeek 的兼容接口）时做法完全一样：MCP 是在本机的 Claude Code 里连接的，与模型提供方无关。",
        ],
        BuiltInToolAdvice =
        [
            "到“工具集成 → Claude Code”生成权限建议：用 deny / ask 规则收紧它自带的 Bash、Read、Edit。",
            "官方说明 deny 规则只约束内置文件工具，它启动的子进程自己去读文件不受约束；原生 Windows 上没有操作系统沙盒。",
        ],
        Caveats = ["没有在真实的 Claude Code 上运行验证过。"],
        Sources = ["https://code.claude.com/docs/en/mcp", "https://api-docs.deepseek.com/quick_start/agent_integrations/claude_code/"],
    };

    private static AgentConnectGuide Codex(string cli, string[] args)
    {
        var sb = new StringBuilder();
        sb.Append("[mcp_servers.").Append(ServerName).Append("]\n");
        sb.Append("command = ").Append(GenUtil.TomlString(cli)).Append('\n');
        sb.Append("args = [").Append(string.Join(", ", args.Select(GenUtil.TomlString))).Append("]\n");
        return new AgentConnectGuide
        {
            Id = "codex", Product = "OpenAI Codex", Format = "toml",
            ConfigLocation = @"%USERPROFILE%\.codex\config.toml",
            Snippet = sb.ToString(),
            AlternativeLabel = "或者用一条命令添加",
            AlternativeSnippet = $"codex mcp add {ServerName} -- {string.Join(" ", new[] { cli }.Concat(args).Select(PsQuote))}",
            Steps =
            [
                "把片段追加到 config.toml 末尾（先备份原文件）；或者运行下面那条命令。",
                "重新启动 Codex。",
                "想先在不影响现有配置的情况下试：把 CODEX_HOME 指到一个空目录，在那里放一份只含这段内容的 config.toml。",
            ],
            BuiltInToolAdvice =
            [
                "到“工具集成 → OpenAI Codex”生成建议：approval_policy、sandbox_mode 和 .rules 文件用来收紧它自带的命令执行。",
            ],
            Caveats = ["Codex 的文档页是经摘要工具读取的，键名请以官方原文为准。", "没有在真实的 Codex 上运行验证过。"],
            Sources = ["https://learn.chatgpt.com/docs/extend/mcp"],
        };
    }

    private static AgentConnectGuide OpenCode(string cli, string[] args)
    {
        var cmd = new JsonArray { cli };
        foreach (var a in args) cmd.Add(a);
        var root = new JsonObject
        {
            ["mcp"] = new JsonObject
            {
                ["servers"] = new JsonObject
                {
                    [ServerName] = new JsonObject { ["type"] = "local", ["command"] = cmd },
                },
            },
        };
        return new AgentConnectGuide
        {
            Id = "opencode", Product = "OpenCode", Format = "json",
            ConfigLocation = @"<项目>\opencode.json，或全局的 %USERPROFILE%\.config\opencode\opencode.json",
            Snippet = root.ToJsonString(GenUtil.JsonOut) + "\n",
            AlternativeLabel = "或者用一条命令添加",
            AlternativeSnippet = $"opencode mcp add {ServerName} -- {string.Join(" ", new[] { cli }.Concat(args).Select(PsQuote))}",
            Steps = ["把片段合并进 opencode.json 的 mcp 一节，或运行下面那条命令。", "重新启动 OpenCode。"],
            BuiltInToolAdvice = ["OpenCode 自带的终端和文件工具不经过 Agent Guard；它自己的权限设置这里没有核实，不给出配置。"],
            Caveats =
            [
                "官方文档说新版把服务器放在 mcp.servers 下面；旧版把名字直接放在 mcp 下面的写法是否还有效没有查到。命令和参数是同一个数组，环境变量的键名是 environment。",
                "没有在真实的 OpenCode 上运行验证过。",
            ],
            Sources = ["https://opencode.ai/docs/mcp-servers/"],
        };
    }

    private static AgentConnectGuide Cline(string cli, string[] args) => new()
    {
        Id = "cline", Product = "Cline", Format = "json",
        ConfigLocation = "cline_mcp_settings.json（在 Cline 里点 MCP Servers → Configure 打开）",
        Snippet = McpServersJson(cli, args, extra: o => o["disabled"] = false),
        Steps = ["在 Cline 的 MCP Servers 面板点 Configure，把片段里的 \"agent-guard\" 一项合并进 mcpServers。", "不要把 Agent Guard 的工具加进 autoApprove，除非你确实希望 Cline 那一层不再询问。"],
        BuiltInToolAdvice = ["Cline 自带的终端和文件工具不经过 Agent Guard；保持它默认的逐项确认，不要打开自动批准。"],
        Caveats = ["官方文档没有写 Windows 上这个文件的完整路径，所以这里只给出从界面打开的办法。", "没有在真实的 Cline 上运行验证过。"],
        Sources = ["https://docs.cline.bot/mcp/configuring-mcp-servers"],
    };

    private static AgentConnectGuide Generic(string cli, string[] args) => new()
    {
        Id = "generic", Product = "其他支持 MCP 的代理", Format = "json",
        ConfigLocation = "各产品不同。大多数 MCP 客户端用的都是这种 mcpServers 写法。",
        Snippet = McpServersJson(cli, args),
        AlternativeLabel = "产品只让填“命令”和“参数”时",
        AlternativeSnippet = "命令：" + cli + "\n参数：" + string.Join(" ", args.Select(PsQuote)),
        Steps = ["在该产品的 MCP 设置里添加一个 stdio（本地命令）类型的服务器，命令和参数如上。路径必须是完整的绝对路径。"],
        BuiltInToolAdvice = ["任何代理自带的终端和文件工具都不经过 Agent Guard。要让约束有意义，请在该产品里关掉或收紧它们，让它尽量只用 agent-guard 的工具。"],
        Caveats = ["只支持 stdio 方式。Agent Guard 不提供 HTTP 地址，也不监听任何网络端口。"],
        Sources = ["https://modelcontextprotocol.io/docs/develop/connect-local-servers"],
    };

    // ------------------------------------------------------------------ 写法

    private static string McpServersJson(string cli, string[] args, Action<JsonObject>? extra = null)
    {
        var arr = new JsonArray();
        foreach (var a in args) arr.Add(a);
        var server = new JsonObject { ["command"] = cli, ["args"] = arr };
        extra?.Invoke(server);
        return new JsonObject { ["mcpServers"] = new JsonObject { [ServerName] = server } }.ToJsonString(GenUtil.JsonOut) + "\n";
    }

    /// <summary>YAML 单引号字符串：只需要把单引号写两遍，反斜杠不转义。</summary>
    private static string YamlString(string s) => "'" + s.Replace("'", "''") + "'";

    /// <summary>PowerShell 命令行里的参数：有空格或特殊字符时用单引号包起来。</summary>
    /// PowerShell 把 U+2018～U+201B 也当作单引号，所以这几个字符同样要写两遍，否则可以提前结束字符串。
    private static string PsQuote(string s)
    {
        if (s.Length > 0 && s.All(c => c < 128 && (char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '\\' or '/'))) return s;
        var sb = new StringBuilder("'");
        foreach (char c in s)
        {
            if (char.IsControl(c)) continue;
            sb.Append(c);
            if (c is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B') sb.Append(c);
        }
        return sb.Append('\'').ToString();
    }

    /// <summary>把一份说明写成可以保存的 Markdown。</summary>
    public static string ToMarkdown(AgentConnectGuide g, string workspaceName)
    {
        var sb = new StringBuilder();
        sb.Append("# 把 Agent Guard 接入 ").Append(g.Product).Append("\n\n");
        sb.Append("工作区：").Append(workspaceName).Append("。依据 ").Append(BasisDate).Append(" 读到的文档生成。\n\n");
        sb.Append(Common).Append("\n\n");
        sb.Append("**这只是一段供你粘贴的配置。Agent Guard 没有读取或修改 ").Append(g.Product).Append(" 的任何配置文件。**\n\n");
        if (g.ConfigLocation.Length > 0) sb.Append("配置位置：").Append(g.ConfigLocation).Append("\n\n");
        sb.Append("```").Append(g.Format).Append('\n').Append(g.Snippet).Append("```\n\n");
        if (g.AlternativeSnippet.Length > 0)
            sb.Append(g.AlternativeLabel).Append("：\n\n```powershell\n").Append(g.AlternativeSnippet).Append("\n```\n\n");
        Section(sb, "步骤", g.Steps, numbered: true);
        Section(sb, "收紧代理自带的工具（建议，不是强制）", g.BuiltInToolAdvice);
        Section(sb, "没有核实或需要注意的地方", g.Caveats);
        Section(sb, "依据", g.Sources);
        sb.Append("## 撤销\n\n把上面加进去的 `agent-guard` 一项从该产品的配置里删掉即可。也可以在 Agent Guard 的“工作区”页关闭这个工作区的“允许 AI 代理连接”，已连接的代理会被立即断开。\n");
        return sb.ToString();
    }

    private static void Section(StringBuilder sb, string title, IReadOnlyList<string> items, bool numbered = false)
    {
        if (items.Count == 0) return;
        sb.Append("## ").Append(title).Append("\n\n");
        for (int i = 0; i < items.Count; i++) sb.Append(numbered ? $"{i + 1}. " : "- ").Append(items[i]).Append('\n');
        sb.Append('\n');
    }

    /// <summary>保存到 Agent Guard 自己的数据目录（integrations\connect\），返回文件路径。</summary>
    public static string Save(GuardHome home, AgentConnectGuide g, string workspaceName)
    {
        string dir = Path.Combine(home.IntegrationsDir, "connect");
        Directory.CreateDirectory(dir);
        string safeWs = new string(workspaceName.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
        if (safeWs.Length > 40) safeWs = safeWs[..40];
        string path = Path.Combine(dir, $"{g.Id}-{safeWs}.md");
        File.WriteAllText(path, ToMarkdown(g, workspaceName), new UTF8Encoding(false));
        return path;
    }
}
