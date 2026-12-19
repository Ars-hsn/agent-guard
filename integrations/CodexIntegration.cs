using System.Text;
using AgentGuard.Core;

namespace AgentGuard.Integrations;

/// <summary>
/// OpenAI Codex 配置建议生成器。只使用官方文档（developers.openai.com/codex，现重定向到 learn.chatgpt.com/docs，
/// 读取日期见 <see cref="GenUtil.BasisDate"/>）里确认过的键。已经退役的键（approval_policy = "untrusted"、[profiles.x] 表）不会生成。
/// 只产出文本，从不读取或修改 ~/.codex。
/// </summary>
public static class CodexIntegration
{
    public const string ProductName = "Codex";

    private const string DocBasic = "https://learn.chatgpt.com/docs/config-file/config-basic";
    private const string DocEnvVars = "https://learn.chatgpt.com/docs/config-file/environment-variables";
    private const string DocAdvanced = "https://learn.chatgpt.com/docs/config-file/config-advanced";
    private const string DocReference = "https://learn.chatgpt.com/docs/config-file/config-reference";
    private const string DocApprovals = "https://learn.chatgpt.com/docs/agent-approvals-security.md";
    private const string DocWindows = "https://learn.chatgpt.com/docs/windows/windows-sandbox";
    private const string DocCookbook = "https://learn.chatgpt.com/docs/enterprise/security-cookbook";
    private const string DocRules = "https://learn.chatgpt.com/docs/agent-configuration/rules";
    private const string DocHooks = "https://learn.chatgpt.com/docs/hooks";
    private const string DocMcp = "https://learn.chatgpt.com/docs/extend/mcp.md";
    private const string DocSubagents = "https://learn.chatgpt.com/docs/agent-configuration/subagents";
    private const string DocManaged = "https://learn.chatgpt.com/docs/enterprise/managed-configuration.md";
    private const string DocPermissions = "https://learn.chatgpt.com/docs/permissions";

    private static readonly string[] EnvExcludes =
    [
        "*KEY*", "*SECRET*", "*TOKEN*", "*PASSWORD*", "*PASSWD*", "*CREDENTIAL*",
        "AWS_*", "AZURE_*", "GOOGLE_*", "CLOUDSDK_*", "GCP_*", "OPENAI_*", "ANTHROPIC_*", "GH_*", "GITHUB_*", "SSH_AUTH_SOCK",
    ];

    private static readonly string[][] PromptPrefixes =
        [["ssh"], ["ssh.exe"], ["scp"], ["scp.exe"], ["sftp"], ["sftp.exe"], ["gcloud"], ["gcloud.cmd"], ["rsync"], ["kubectl"]];

    private static readonly string[][] ForbiddenPrefixes =
    [
        ["gcloud", "projects", "delete"], ["gcloud", "compute", "instances", "delete"], ["gcloud", "compute", "disks", "delete"],
        ["gcloud", "compute", "snapshots", "delete"], ["gcloud", "sql", "instances", "delete"], ["gcloud", "storage", "rm"],
    ];

    public static IReadOnlyList<CapabilityRow> Capabilities { get; } =
    [
        new("把命令的写入范围限制在工作区内", "可用", "sandbox_mode = \"workspace-write\"，[sandbox_workspace_write] 的 writable_roots、network_access",
            "由 Codex 自己的沙盒执行。工作区写入模式下 .git、.agents、.codex、.aws 保持只读。", DocReference),
        new("原生 Windows 沙盒", "可用", "[windows] sandbox = \"mxc\" | \"elevated\" | \"unelevated\"",
            "mxc 需要 Windows 11 24H2 build 26100.9278 或 25H2 build 26200.9278；elevated 需要管理员完成一次设置；unelevated 的网络隔离较弱。任何人可写（Everyone）的文件夹无法被完全保护。", DocWindows),
        new("拒绝命令读取凭据目录", "部分可用", "权限配置（beta）：[permissions.<名称>.filesystem] 里把路径设为 \"deny\"",
            "需要 mxc 或 elevated 沙盒实现，unelevated 不支持读取拒绝。拒绝范围在每个进程启动时快照，之后新建的文件不受约束。只管沙盒内的本地命令。与 sandbox_mode 互斥。", DocPermissions),
        new("审批策略", "可用", "approval_policy = \"on-request\" | \"never\" | { granular = … }",
            "on-request：沙盒允许的命令不询问。untrusted 取值已退役，写了可能导致客户端无法启动；on-failure 已弃用。", DocApprovals),
        new("不把凭据类环境变量传给命令", "部分可用", "[shell_environment_policy] inherit = \"core\"、ignore_default_excludes = false、exclude",
            "默认设置会保留名字里带 KEY / SECRET / TOKEN 的变量。官方安全手册说明这只是用户默认值，不能作为强制要求，也不阻止读取凭据文件。", DocAdvanced),
        new("按命令前缀要求确认或禁止", "部分可用", "rules/*.rules 里的 prefix_rule（decision = prompt / forbidden）",
            "官方标注为实验性。带重定向、变量、通配的脚本会被当作一次整体调用判断。Windows 上经 PowerShell 包装的命令如何拆分，本次没有核实。", DocRules),
        new("工具调用前的钩子", "部分可用", "hooks.json 的 PreToolUse（permissionDecision = deny 或退出码 2）",
            "官方文档说钩子是护栏而不是完整的强制边界：钩子出错、超时或返回格式不对时工具可能照常运行。非托管钩子要先经 /hooks 审阅信任。hooks.json 的完整结构本次没有逐字核实，所以本工具不生成样例。", DocHooks),
        new("给某个子代理单独收紧沙盒或审批", "不可用", "无",
            "官方文档说明子代理继承父回合的沙盒与审批设置，代理文件里的 sandbox_mode、approval_policy 不会覆盖父级。", DocSubagents),
        new("约束 MCP 服务器、连接器、浏览器与电脑操作", "不可用", "无",
            "本地 stdio MCP 进程在命令沙盒之外运行；权限配置只管沙盒内的本地命令。", DocCookbook),
        new("不能被用户配置放宽的要求", "可用", @"托管要求 %ProgramData%\OpenAI\Codex\requirements.toml（allowed_sandbox_modes、allowed_approval_policies、[permissions.filesystem] deny_read 等）",
            "写入该位置需要管理员权限，属于需要你额外批准的改动。原生 Windows 上托管的 deny_read 对 shell 子进程的覆盖有限，官方建议配合操作系统身份和访问权限。", DocManaged),
        new("用单独的配置文件试用，不改主配置", "可用", "--profile <名称> 叠加 ~/.codex/<名称>.config.toml",
            "自 Codex 0.134.0 起 --profile 不再读取 [profiles.<名称>] 表。", DocAdvanced),
        new("在隔离的配置目录里试用建议", "可用", "环境变量 CODEX_HOME（目录必须已存在）",
            "隔离目录里没有登录状态，试用需要你本人登录。本工具不启动 Codex。", DocEnvVars),
        new("项目信任级别", "可用", "[projects.\"<路径>\"] trust_level = \"trusted\" | \"untrusted\"",
            "不受信任的项目不加载项目级配置、钩子和规则，命令需要批准（除非规则允许）。", DocBasic),
        new("Agent Guard 观察、拦截或接管 Codex 的操作", "不可用", "无",
            "Agent Guard 不注入进程、不读取会话、不修改配置。Codex 的沙盒和审批由 Codex 自己执行。", DocHooks),
    ];

    public static string ProfileFileName(PermissionProfile profile) => $"agentguard-{profile.Id}.config.toml";
    public static string ProfileName(PermissionProfile profile) => $"agentguard-{profile.Id}";

    public static IntegrationSuggestion Generate(PermissionProfile profile, ResourceCatalog resources, string workspaceRootExample)
    {
        var warnings = new List<string>
        {
            "这只是配置建议，没有被应用。Agent Guard 不观察、不拦截 Codex；沙盒和审批是否生效由 Codex 自己执行。",
            "顺序很重要：如果 Codex 的沙盒用户组对凭据路径有读取权限，先收回 Codex 沙盒用户组对凭据路径的访问权限，再离开 danger-full-access。顺序反了，沙盒账户会立刻能读到这些文件。收回权限这一步需要你本人执行，Agent Guard 不会改任何访问权限。",
            "读取拒绝依赖权限配置（beta）和 mxc 或 elevated 沙盒实现；unelevated 不支持读取拒绝。拒绝范围在进程启动时快照。",
            "MCP 服务器、连接器、浏览器和电脑操作不在命令沙盒之内，这份建议约束不到它们。",
            "环境变量策略只是用户默认值，不阻止命令读取凭据文件。",
            "子代理继承父回合的沙盒与审批设置，无法单独收紧。",
            "Codex 文档页面是经摘要工具读取的：键名和取值可靠，页面原话不是逐字引用。应用前请对照官方页面再看一遍。",
        };
        var res = GenUtil.Resolve(resources, profile, warnings);
        foreach (var r in res.Where(r => r.Rule.AccessMode == AccessMode.RequireApproval))
            warnings.Add($"保护规则“{r.Rule.Name}”的访问方式是“需要确认”。Codex 没有按路径询问的机制，权限配置变体里把它写成了拒绝。");
        string? home = GenUtil.HomeOf(resources);
        string wsShown = GenUtil.DisplayPath(workspaceRootExample, home);

        bool canWrite = profile.Tools.Contains(ToolIds.FsWrite);
        string sandboxMode = canWrite ? "workspace-write" : "read-only";
        string profileName = ProfileName(profile);
        string profileFile = ProfileFileName(profile);

        var files = new List<GeneratedFile>
        {
            new("codex/config.suggested.toml",
                GenUtil.HashHeader(@"合并进 %USERPROFILE%\.codex\config.toml（先完成 README 里的第 2 步）",
                    $"权限模板：{profile.Name}（{profile.Id}）\n这是使用 sandbox_mode 的写法。它不能拒绝读取凭据目录；需要读取拒绝时看 config.permissions-profile.suggested.toml。")
                + BuildLegacyConfig(profile, sandboxMode),
                $"主配置建议：approval_policy = on-request，sandbox_mode = {sandboxMode}"),
            new("codex/" + profileFile,
                GenUtil.HashHeader($@"%USERPROFILE%\.codex\{profileFile}，然后用 codex --profile {profileName} 启动",
                    $"权限模板：{profile.Name}（{profile.Id}）\n不改主配置的试用方式：只有带 --profile {profileName} 启动的会话使用这些设置。\n自 Codex 0.134.0 起，profile 是独立文件里的顶层键，不再是 [profiles.x] 表。")
                + BuildLegacyConfig(profile, sandboxMode),
                $"独立 profile 文件：codex --profile {profileName}"),
            new("codex/config.permissions-profile.suggested.toml",
                GenUtil.HashHeader(@"合并进 %USERPROFILE%\.codex\config.toml（与 config.suggested.toml 二选一）",
                    "权限配置（beta）写法：可以拒绝读取凭据目录。\n与 sandbox_mode、[sandbox_workspace_write] 互斥：任何已加载的配置层里只要有 sandbox_mode，Codex 就走旧路径，这里的设置不生效。\n读取拒绝需要 mxc 或 elevated 沙盒实现；unelevated 不支持。\n采用前先用 README 里的 codex sandbox 命令验证。")
                + BuildPermissionsConfig(profile, res, canWrite),
                $"权限配置（beta）变体：对 {res.Count} 项受保护资源设置 deny / read"),
            new("codex/rules/agentguard.rules",
                GenUtil.HashHeader(@"%USERPROFILE%\.codex\rules\agentguard.rules",
                    "命令前缀规则（官方标注为实验性）。最严格的决定生效：forbidden > prompt > allow。\n规则按命令的前几个词匹配，是护栏，不是安全边界。")
                + BuildRules(),
                $"命令规则：{PromptPrefixes.Length} 条需要确认，{ForbiddenPrefixes.Length} 条禁止"),
        };

        var apply = BuildApplySteps(profile, res, profileFile, profileName, wsShown);
        var rollback = BuildRollbackSteps(profileFile);
        files.Add(new("codex/README-APPLY.md", BuildReadme(profile, res, sandboxMode, profileFile, profileName, apply, rollback, warnings, wsShown), "启用与回滚说明"));

        return new IntegrationSuggestion
        {
            Product = ProductName,
            ProfileId = profile.Id,
            BasisNote = $"依据 {GenUtil.BasisDate} 读取的 Codex 官方文档（developers.openai.com/codex，已重定向到 learn.chatgpt.com/docs）。页面经摘要工具读取：键名与取值可靠，原话不是逐字引用。已退役的键不生成。",
            Files = files,
            ApplySteps = apply,
            RollbackSteps = rollback,
            Coverage = Capabilities,
            Warnings = warnings,
        };
    }

    private static string BuildLegacyConfig(PermissionProfile profile, string sandboxMode)
    {
        var sb = new StringBuilder();
        sb.Append('\n');
        sb.Append("# 沙盒允许的命令直接运行；沙盒挡住的命令（例如联网、写工作区以外）才来问你。\n");
        sb.Append("approval_policy = \"on-request\"\n");
        sb.Append(sandboxMode == "read-only"
            ? "# 这个模板没有写入工具：只读沙盒。\n"
            : "# 命令只能写工作区（以及下面列出的额外目录）。\n");
        sb.Append($"sandbox_mode = \"{sandboxMode}\"\n");
        if (sandboxMode == "workspace-write")
        {
            sb.Append("\n[sandbox_workspace_write]\n");
            sb.Append(profile.AllowNetwork
                ? $"# 模板允许联网（类别：{string.Join("、", profile.NetworkCategories)}）。Codex 这里只有开关，没有按类别的控制。\n"
                : "# 模板不允许联网。需要联网的命令会来问你。\n");
            sb.Append($"network_access = {(profile.AllowNetwork ? "true" : "false")}\n");
            sb.Append("# 工作区以外需要写入的目录写在这里；默认不加。\n");
            sb.Append("writable_roots = []\n");
        }
        AppendWindowsAndEnv(sb);
        return sb.ToString();
    }

    private static void AppendWindowsAndEnv(StringBuilder sb)
    {
        sb.Append("\n[windows]\n");
        sb.Append("# elevated 需要管理员做过一次设置；已经做过的电脑保持它即可。\n");
        sb.Append("# 官方目前推荐 mxc（需要 Windows 11 24H2 build 26100.9278 或 25H2 build 26200.9278）。\n");
        sb.Append("# unelevated 不需要管理员，但网络隔离较弱，也不支持读取拒绝。\n");
        sb.Append("sandbox = \"elevated\"\n");
        sb.Append("\n[shell_environment_policy]\n");
        sb.Append("# 只把基础环境变量传给命令。\n");
        sb.Append("inherit = \"core\"\n");
        sb.Append("# false = 启用内置过滤，丢弃名字里带 KEY / SECRET / TOKEN 的变量（默认值 true 会保留它们）。\n");
        sb.Append("ignore_default_excludes = false\n");
        sb.Append("exclude = [").Append(string.Join(", ", EnvExcludes.Select(GenUtil.TomlString))).Append("]\n");
    }

    private static string BuildPermissionsConfig(PermissionProfile profile, List<ResolvedResource> res, bool canWrite)
    {
        string name = ProfileName(profile);
        var sb = new StringBuilder();
        sb.Append('\n');
        sb.Append("approval_policy = \"on-request\"\n");
        sb.Append($"default_permissions = \"{name}\"\n");
        sb.Append($"\n[permissions.{name}]\n");
        sb.Append(canWrite ? "# 继承内置的工作区配置：读取大部分位置，只写工作区。\n" : "# 继承内置的只读配置。\n");
        sb.Append($"extends = \"{(canWrite ? ":workspace" : ":read-only")}\"\n");
        sb.Append($"\n[permissions.{name}.filesystem]\n");
        sb.Append("# \"deny\" 同时拒绝读取和写入；\"read\" 表示只读。\n");
        foreach (var r in res)
        {
            string access = r.Rule.AccessMode == AccessMode.ReadOnly ? "read" : "deny";
            sb.Append($"{GenUtil.TomlKey(GenUtil.CodexPath(r))} = \"{access}\"    # {r.Rule.Name}\n");
        }
        sb.Append("\n# 官方页面还给出了在工作区根目录下按通配拒绝的写法（例如把所有 .env 文件设为 deny）。\n");
        sb.Append("# 那一段的表结构本次没有逐字核对，所以没有生成；需要时请对照官方页面自己添加。\n");
        AppendWindowsAndEnv(sb);
        return sb.ToString();
    }

    private static string BuildRules()
    {
        var sb = new StringBuilder();
        sb.Append('\n');
        foreach (var p in ForbiddenPrefixes)
            AppendRule(sb, p, "forbidden", "删除云资源不可恢复。这类操作请你本人在控制台或终端里执行，不交给代理。");
        foreach (var p in PromptPrefixes)
            AppendRule(sb, p, "prompt", "通向远程主机或云平台管理接口的命令，可能作用于生产环境，需要你确认。");
        return sb.ToString();
    }

    private static void AppendRule(StringBuilder sb, string[] pattern, string decision, string why)
    {
        sb.Append("prefix_rule(\n");
        sb.Append("    pattern = [").Append(string.Join(", ", pattern.Select(GenUtil.TomlString))).Append("],\n");
        sb.Append($"    decision = \"{decision}\",\n");
        sb.Append($"    justification = {GenUtil.TomlString(why)},\n");
        sb.Append(")\n\n");
    }

    private static List<string> BuildApplySteps(PermissionProfile profile, List<ResolvedResource> res, string profileFile, string profileName, string wsShown)
    {
        string sample = res.FirstOrDefault(r => r.Rule.ResourceClass == ResourceClass.SshKey)?.EnvTokenPath ?? res.FirstOrDefault()?.EnvTokenPath ?? @"%USERPROFILE%\.ssh";
        return
        [
            "1. 先读“注意事项”。备份现有配置（文件不存在就跳过）：`Copy-Item \"$env:USERPROFILE\\.codex\\config.toml\" \"$env:USERPROFILE\\.codex\\config.toml.bak-agentguard-$(Get-Date -Format yyyyMMdd)\"`。",
            $"2. 先检查并收回沙盒用户组对凭据路径的访问权限（必须在启用任何沙盒模式之前完成，由你本人执行）：对 README“覆盖的受保护资源”表里的每个路径，先保存现有访问权限，例如 `icacls \"{sample}\" /save \"$env:USERPROFILE\\acl-backup-agentguard.txt\" /t`，再移除沙盒用户组，例如 `icacls \"{sample}\" /remove \"CodexSandboxUsers\" /t`。组名以你电脑上的实际名称为准。Agent Guard 不会执行这一步，也不会修改任何访问权限。",
            "3. 在隔离目录里试用（不动你现在的配置）：在 Agent Guard“工具集成”页点“准备隔离测试目录”，然后在 PowerShell 里执行 `$env:CODEX_HOME = '<隔离目录>'`。隔离目录里没有登录状态，需要你本人登录；Agent Guard 不会替你启动 Codex。",
            "4. 检查规则文件：`codex execpolicy check --pretty --rules \"<隔离目录>\\rules\\agentguard.rules\" -- ssh example-host`，输出里的 decision 应该是 prompt。",
            $"5. 不改主配置的试用：把 `{profileFile}` 复制到 `%USERPROFILE%\\.codex\\`，用 `codex --profile {profileName}` 启动，在一个项目里（示例工作区：`{wsShown}`）正常编译、测试，确认日常开发不受影响。",
            "6. 需要读取拒绝时，改用 `config.permissions-profile.suggested.toml`，并先验证：`codex sandbox windows --permissions-profile " + profileName + " -- cmd.exe /d /c dir \"%USERPROFILE%\\.ssh\"`，应该被拒绝。这条验证需要 mxc 或 elevated 沙盒实现；参数名以 `codex sandbox --help` 为准（官方页面上 `--permissions-profile` 和 `--permission-profile` 两种写法都出现过）。",
            "7. 确认无误后再改主配置：把 `config.suggested.toml`（或权限配置变体，二选一）的内容合并进 `%USERPROFILE%\\.codex\\config.toml`，替换掉原来的 `sandbox_mode` 和 `approval_policy`（例如 `danger-full-access` 加 `never`）。需要完全访问时，另建一个单独的 profile 文件按需使用，不作为默认值。",
            "8. 可选：把 `rules/agentguard.rules` 复制到 `%USERPROFILE%\\.codex\\rules\\`。",
            "9. 重启 Codex，然后再查一遍第 2 步那些路径的访问权限，确认沙盒用户组没有被重新加回去。",
            $"10. 当前建议按模板“{profile.Name}”生成。换模板后重新生成，不要手工混用两份建议。",
        ];
    }

    private static List<string> BuildRollbackSteps(string profileFile) =>
    [
        "1. 关闭 Codex。",
        "2. 恢复备份：`Copy-Item \"$env:USERPROFILE\\.codex\\config.toml.bak-agentguard-<日期>\" \"$env:USERPROFILE\\.codex\\config.toml\" -Force`。",
        $"3. 删除复制过去的 `%USERPROFILE%\\.codex\\{profileFile}` 和 `%USERPROFILE%\\.codex\\rules\\agentguard.rules`。",
        "4. 第 2 步收回的访问权限一般不需要恢复（收回它本身就是审计建议）。确实要恢复时：`icacls \"<上一级目录>\" /restore \"$env:USERPROFILE\\acl-backup-agentguard.txt\"`。",
        "5. 重启 Codex，确认行为回到原来的状态。隔离测试目录可以直接删除，它和正式配置无关。",
    ];

    private static string BuildReadme(PermissionProfile profile, List<ResolvedResource> res, string sandboxMode, string profileFile, string profileName,
        List<string> apply, List<string> rollback, List<string> warnings, string wsShown)
    {
        var sb = new StringBuilder();
        sb.Append("<!-- Agent Guard 生成的配置建议说明 —— 仅供审阅，没有被自动应用。依据：官方文档，读取日期 ").Append(GenUtil.BasisDate).Append(" -->\n\n");
        sb.Append("# Codex 配置建议：启用与回滚\n\n");
        sb.Append($"- 权限模板：{profile.Name}（`{profile.Id}`）\n");
        sb.Append($"- 建议值：`approval_policy = \"on-request\"`，`sandbox_mode = \"{sandboxMode}\"`\n");
        sb.Append("- 状态：**仅生成，未应用**。Agent Guard 没有读取也没有修改你的 `~/.codex`。\n\n");
        sb.Append("## 注意事项\n\n");
        foreach (var w in warnings) sb.Append("- ").Append(w).Append('\n');
        sb.Append("\n## 文件说明\n\n");
        sb.Append("| 文件 | 用途 | 采用后放到哪里 |\n|---|---|---|\n");
        sb.Append("| `config.suggested.toml` | 主配置建议（sandbox_mode 写法） | 合并进 `%USERPROFILE%\\.codex\\config.toml` |\n");
        sb.Append($"| `{profileFile}` | 独立 profile，不改主配置即可试用 | `%USERPROFILE%\\.codex\\`，用 `codex --profile {profileName}` |\n");
        sb.Append("| `config.permissions-profile.suggested.toml` | 权限配置（beta）变体，可以拒绝读取凭据目录 | 合并进 `config.toml`，与上面的主配置建议二选一 |\n");
        sb.Append("| `rules/agentguard.rules` | 命令前缀规则（实验性） | `%USERPROFILE%\\.codex\\rules\\` |\n\n");
        sb.Append("没有生成 `hooks.json` 样例：官方文档确认了钩子事件（PreToolUse 等）、拒绝方式（`permissionDecision: \"deny\"` 或退出码 2）和文件位置（`$CODEX_HOME/hooks.json`），");
        sb.Append("但 `hooks.json` 的完整结构本次没有逐字核实。文档同时说明钩子出错或超时时工具可能照常运行，所以它只能算护栏。需要时请对照 ").Append(DocHooks).Append(" 自己编写。\n\n");
        sb.Append("没有生成 `AGENTS.md`：它是写给模型看的说明，官方文档没有描述任何强制机制，不能当作权限控制。\n\n");
        sb.Append("## 覆盖的受保护资源\n\n");
        sb.Append("| 资源 | 路径（占位符写法） | 权限配置里的写法 |\n|---|---|---|\n");
        foreach (var r in res) sb.Append($"| {r.Rule.Name} | `{r.EnvTokenPath}` | `{GenUtil.CodexPath(r)}` |\n");
        sb.Append("\n## 启用步骤\n\n");
        foreach (var s in apply) sb.Append(s).Append('\n');
        sb.Append("\n## 回滚步骤\n\n");
        foreach (var s in rollback) sb.Append(s).Append('\n');
        sb.Append("\n## 能力覆盖\n\n| 能力 | 状态 | 机制 | 限制 | 官方文档 |\n|---|---|---|---|---|\n");
        foreach (var c in Capabilities) sb.Append($"| {c.Capability} | {c.Status} | {c.Mechanism.Replace("|", "\\|")} | {c.Limitation} | {c.SourceUrl} |\n");
        return sb.ToString();
    }

    // ---------------------------------------------------------------- 兼容性检查

    /// <summary>检查用户自己粘贴进来的 config.toml 文本。任何输入都不会抛出异常；提示里只回显已知的枚举值，不回显其他取值。</summary>
    public static IReadOnlyList<CompatibilityFinding> CheckCompatibility(string configTomlText)
    {
        var f = new List<CompatibilityFinding>();
        try
        {
            if (string.IsNullOrWhiteSpace(configTomlText))
            {
                f.Add(new("info", "没有粘贴内容。Agent Guard 不会自己去读取你的 config.toml；需要检查时请把内容粘贴进来。"));
                return f;
            }
            var t = MiniToml.Parse(configTomlText);
            if (t.RecognisedLines == 0)
            {
                f.Add(new("error", "粘贴的内容里没有识别出任何 TOML 键值或表头，无法检查。"));
                return f;
            }
            if (t.UnrecognisedLines > 0)
                f.Add(new("info", $"有 {t.UnrecognisedLines} 行没有识别（检查器只做行级读取），这些行被跳过。"));

            string? sandbox = t.Get("sandbox_mode");
            string? approval = t.Get("approval_policy");
            bool hasPermissions = t.Get("default_permissions") != null || t.HasTablePrefix("permissions");

            if (sandbox == "danger-full-access")
                f.Add(new("warning", "sandbox_mode 是 danger-full-access：命令不受沙盒约束，以你的完整身份运行。"));
            else if (sandbox is "workspace-write" or "read-only")
                f.Add(new("info", $"sandbox_mode 是 {sandbox}。"));
            else if (sandbox != null)
                f.Add(new("warning", "sandbox_mode 的取值不在官方文档列出的三个值里。"));

            if (approval == "untrusted")
                f.Add(new("error", "approval_policy = \"untrusted\" 已经退役，写了可能导致客户端无法启动。替代做法：去掉这一行，在用户配置里把项目标为 [projects.\"<路径>\"] trust_level = \"untrusted\"。"));
            else if (approval == "on-failure")
                f.Add(new("warning", "approval_policy = \"on-failure\" 已弃用，建议改为 on-request。"));
            else if (approval == "never")
                f.Add(new("warning", "approval_policy 是 never：任何操作都不询问（沙盒仍然生效，如果有的话）。"));
            else if (approval == "on-request")
                f.Add(new("info", "approval_policy 是 on-request。"));
            else if (approval != null && approval.TrimStart().StartsWith('{'))
                f.Add(new("info", "approval_policy 使用了 granular 写法（本检查不展开其中的开关）。"));
            else if (approval != null)
                f.Add(new("warning", "approval_policy 的取值不在官方文档当前列出的取值里。"));

            if (sandbox == "danger-full-access" && approval == "never")
                f.Add(new("warning", "danger-full-access 与 never 同时出现：代理既不受沙盒约束，也不经确认。改回沙盒模式之前，先收回沙盒用户组对凭据路径的访问权限（顺序不能反）。"));

            if (sandbox == null && !hasPermissions)
                f.Add(new("info", "没有设置 sandbox_mode，也没有权限配置：使用 Codex 的内置默认值。"));
            if (sandbox != null && hasPermissions)
                f.Add(new("warning", "同时出现了 sandbox_mode 和权限配置（default_permissions / [permissions.*]）。两者互斥：只要有 sandbox_mode，Codex 就走旧路径，权限配置不生效。"));

            if (t.HasTablePrefix("profiles"))
                f.Add(new("warning", "发现 [profiles.<名称>] 表。自 Codex 0.134.0 起 --profile 不再读取它，profile 改为独立文件 ~/.codex/<名称>.config.toml。"));
            if (t.Get("profile") != null)
                f.Add(new("warning", "发现顶层的 profile 键：当前版本不支持。"));

            bool hasEnvPolicy = t.HasTablePrefix("shell_environment_policy") || t.HasKeyPrefix("shell_environment_policy");
            string? ignore = t.Get("shell_environment_policy.ignore_default_excludes");
            if (!hasEnvPolicy)
                f.Add(new("warning", "没有 [shell_environment_policy]：默认设置下，名字里带 KEY / SECRET / TOKEN 的环境变量会原样传给命令。"));
            else if (ignore == null || ignore.Equals("true", StringComparison.OrdinalIgnoreCase))
                f.Add(new("warning", "shell_environment_policy.ignore_default_excludes 没有设为 false：名字里带 KEY / SECRET / TOKEN 的环境变量仍会传给命令。"));
            if (t.Get("shell_environment_policy.inherit") == "all")
                f.Add(new("info", "shell_environment_policy.inherit 是 all：命令继承你的全部环境变量。"));

            string? impl = t.Get("windows.sandbox");
            if (impl == "unelevated")
                f.Add(new("info", "[windows] sandbox 是 unelevated：网络隔离较弱，不支持读取拒绝。"));
            else if (impl is "mxc" or "elevated")
                f.Add(new("info", $"[windows] sandbox 是 {impl}。"));
            else if (impl == null)
                f.Add(new("info", "没有设置 [windows] sandbox：使用 Codex 的默认沙盒实现。"));

            if (t.Get("sandbox_workspace_write.network_access")?.Equals("true", StringComparison.OrdinalIgnoreCase) == true)
                f.Add(new("info", "sandbox_workspace_write.network_access 是 true：沙盒内的命令可以联网。"));

            int trusted = t.Values.Count(kv => kv.Key.StartsWith("projects.", StringComparison.OrdinalIgnoreCase)
                && kv.Key.EndsWith(".trust_level", StringComparison.OrdinalIgnoreCase) && kv.Value == "trusted");
            if (trusted > 0) f.Add(new("info", $"有 {trusted} 个项目被标为 trusted：这些项目的项目级配置、钩子和规则会被加载。"));

            if (t.HasTablePrefix("mcp_servers"))
            {
                f.Add(new("info", "配置了 MCP 服务器。本地 stdio MCP 进程在命令沙盒之外运行，沙盒和权限配置约束不到它们。"));
                if (t.Values.Keys.Any(k => k.StartsWith("mcp_servers.", StringComparison.OrdinalIgnoreCase) && k.Contains(".env", StringComparison.OrdinalIgnoreCase)))
                    f.Add(new("info", "MCP 服务器配置里带有环境变量，其中可能有令牌。本检查不显示它们的值。"));
            }
            if (t.Get("web_search") == "live")
                f.Add(new("info", "web_search 是 live：网页内容会进入上下文。网页里的文字只是数据，不是授权。"));
        }
        catch (Exception ex)
        {
            f.Add(new("error", "检查过程出错，结果不完整：" + GenUtil.Safe(ex.GetType().Name)));
        }
        return f;
    }
}
