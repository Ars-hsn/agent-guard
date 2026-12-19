using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentGuard.Core;

namespace AgentGuard.Integrations;

/// <summary>
/// 把建议保存为带版本的文件夹。只写 Agent Guard 自己数据目录下的 integrations 文件夹，
/// 任何会落到该目录之外的路径都会被拒绝。
/// </summary>
public static class SuggestionStore
{
    private sealed record ManifestFile(string Path, string Sha256, string Purpose);
    private sealed record Manifest(string Product, string ProfileId, string BasisNote, DateTimeOffset SavedAt, string AgentGuardVersion,
        string Status, List<ManifestFile> Files, List<string> ApplySteps, List<string> RollbackSteps, List<string> Warnings);

    /// <summary>把一份建议写入 &lt;home&gt;/integrations/&lt;product&gt;/&lt;时间戳&gt;/，返回目录。</summary>
    public static string Save(GuardHome home, IntegrationSuggestion suggestion, IClock clock)
    {
        string baseDir = Path.GetFullPath(home.IntegrationsDir);
        string productDir = Path.Combine(baseDir, GenUtil.SafeFolderName(suggestion.Product));
        string stamp = clock.Now.ToLocalTime().ToString("yyyyMMdd-HHmmss");
        string dir = Path.Combine(productDir, stamp);
        for (int n = 2; Directory.Exists(dir); n++) dir = Path.Combine(productDir, $"{stamp}-{n}");

        // 先把所有目标路径算出来并校验，全部合法才开始写，避免写到一半才发现越界。
        var targets = new List<(GeneratedFile File, string FullPath)>();
        foreach (var f in suggestion.Files)
            targets.Add((f, ResolveInside(dir, f.RelativePath)));
        EnsureInside(baseDir, dir);

        Directory.CreateDirectory(dir);
        var utf8 = new UTF8Encoding(false);
        var manifestFiles = new List<ManifestFile>();
        foreach (var (file, full) in targets)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, file.Content, utf8);
            manifestFiles.Add(new(file.RelativePath.Replace('\\', '/'), GenUtil.Sha256(file.Content), file.Purpose));
        }
        var manifest = new Manifest(suggestion.Product, suggestion.ProfileId, suggestion.BasisNote, clock.Now, ProductInfo.Version,
            "仅生成，未应用。Agent Guard 没有修改任何正在使用的 Codex / Claude Code 配置。",
            manifestFiles, suggestion.ApplySteps.ToList(), suggestion.RollbackSteps.ToList(), suggestion.Warnings.ToList());
        File.WriteAllText(Path.Combine(dir, "suggestion.json"), JsonSerializer.Serialize(manifest, Json.Options), utf8);
        return dir;
    }

    /// <summary>已保存的版本目录，新的在前。</summary>
    public static IReadOnlyList<string> Versions(GuardHome home, string product)
    {
        string productDir = Path.Combine(Path.GetFullPath(home.IntegrationsDir), GenUtil.SafeFolderName(product));
        if (!Directory.Exists(productDir)) return [];
        return Directory.EnumerateDirectories(productDir)
            .Where(d => File.Exists(Path.Combine(d, "suggestion.json")))
            .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>把相对路径解析到 root 之内；带盘符、以分隔符开头、含 .. 或冒号的写法一律拒绝。</summary>
    internal static string ResolveInside(string root, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) throw new InvalidDataException("生成文件的相对路径为空");
        string rel = relativePath.Replace('/', '\\');
        if (Path.IsPathRooted(rel) || rel.StartsWith('\\') || rel.Contains(':') || rel.Split('\\').Any(seg => seg is ".." or "." || seg.Length == 0)
            || rel.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            throw new InvalidDataException($"生成文件的路径不合法，已拒绝写入: {GenUtil.Safe(relativePath)}");
        string full = Path.GetFullPath(Path.Combine(root, rel));
        EnsureInside(root, full);
        return full;
    }

    internal static void EnsureInside(string root, string path)
    {
        string r = Path.GetFullPath(root).TrimEnd('\\');
        string p = Path.GetFullPath(path);
        if (!p.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("目标路径不在 Agent Guard 的 integrations 目录之内，已拒绝写入");
    }
}

/// <summary>隔离配置目录的准备结果。</summary>
/// <param name="Product">产品名。</param>
/// <param name="Directory">隔离配置目录（位于 Agent Guard 数据目录内）。</param>
/// <param name="CommandLines">用户可以自己在 PowerShell 里执行的命令。Agent Guard 不执行它们。</param>
/// <param name="Notes">说明。</param>
public sealed record IsolatedConfigPlan(string Product, string Directory, IReadOnlyList<string> CommandLines, IReadOnlyList<string> Notes);

/// <summary>
/// 把一份建议摆成对应产品期望的配置目录结构（CLAUDE_CONFIG_DIR / CODEX_HOME），供用户自己在隔离环境里试用。
/// 这里只准备文件。不启动 claude 或 codex：那会用到用户的真实登录，属于“需要用户本人操作”的测试。
/// </summary>
public static class IsolatedConfigTest
{
    public static IsolatedConfigPlan Prepare(GuardHome home, IntegrationSuggestion suggestion)
    {
        string baseDir = Path.GetFullPath(home.IntegrationsDir);
        string dir = Path.Combine(baseDir, "isolated-test", GenUtil.SafeFolderName(suggestion.Product));
        SuggestionStore.EnsureInside(baseDir, dir);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        var utf8 = new UTF8Encoding(false);

        void Put(string relative, string content)
        {
            string full = SuggestionStore.ResolveInside(dir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content, utf8);
        }
        string? Content(string relativePath) => suggestion.Files.FirstOrDefault(f => f.RelativePath.Equals(relativePath, StringComparison.OrdinalIgnoreCase))?.Content;

        const string unexecuted = "真实的第三方运行测试：未执行（需要用户本人操作）。Agent Guard 只准备了这个目录，没有启动任何外部程序。";
        if (suggestion.Product == ClaudeCodeIntegration.ProductName)
        {
            string settings = Content("claude/settings.suggested.json") ?? throw new InvalidDataException("建议里缺少 claude/settings.suggested.json");
            Put("settings.json", settings);
            if (Content("claude/hooks/agentguard-pretooluse.ps1") is { } hook)
            {
                Put(@"hooks\agentguard-pretooluse.ps1", hook);
                // 另给一份接好钩子的设置，脚本路径指向隔离目录里的副本。
                if (JsonNode.Parse(settings) is JsonObject merged)
                {
                    string scriptPath = Path.Combine(dir, "hooks", "agentguard-pretooluse.ps1");
                    merged["hooks"] = ClaudeCodeIntegration.BuildHooksFragment(scriptPath)["hooks"]!.DeepClone();
                    Put("settings.with-hook.json", merged.ToJsonString(GenUtil.JsonOut) + "\n");
                }
            }
            if (Content("claude/agents/readonly-reviewer.md") is { } agent) Put(@"agents\readonly-reviewer.md", agent);
            return new IsolatedConfigPlan(suggestion.Product, dir,
                [$"$env:CLAUDE_CONFIG_DIR = '{dir.Replace("'", "''")}'", "claude"],
                [
                    unexecuted,
                    "CLAUDE_CONFIG_DIR 是官方环境变量，会让 Claude Code 把设置、会话记录和插件都放在这个目录下；只对设置了它的那个 PowerShell 窗口有效。",
                    "隔离目录里没有登录状态，启动后需要你本人登录。",
                    "想连钩子一起试：把 settings.with-hook.json 改名为 settings.json（先把原来的 settings.json 挪开）。",
                    "试完直接删除这个目录即可，它和你的正式配置无关。",
                ]);
        }
        if (suggestion.Product == CodexIntegration.ProductName)
        {
            string config = Content("codex/config.suggested.toml") ?? throw new InvalidDataException("建议里缺少 codex/config.suggested.toml");
            Put("config.toml", config);
            string? profileName = null;
            foreach (var f in suggestion.Files.Where(f => f.RelativePath.StartsWith("codex/agentguard-", StringComparison.OrdinalIgnoreCase) && f.RelativePath.EndsWith(".config.toml", StringComparison.OrdinalIgnoreCase)))
            {
                string name = Path.GetFileName(f.RelativePath);
                Put(name, f.Content);
                profileName = name[..^".config.toml".Length];
            }
            if (Content("codex/config.permissions-profile.suggested.toml") is { } perms) Put(@"variants\config.permissions-profile.toml", perms);
            string rulesPath = Path.Combine(dir, "rules", "agentguard.rules");
            if (Content("codex/rules/agentguard.rules") is { } rules) Put(@"rules\agentguard.rules", rules);
            var commands = new List<string>
            {
                $"$env:CODEX_HOME = '{dir.Replace("'", "''")}'",
                $"codex execpolicy check --pretty --rules '{rulesPath.Replace("'", "''")}' -- ssh example-host",
                profileName != null ? $"codex --profile {profileName}" : "codex",
            };
            return new IsolatedConfigPlan(suggestion.Product, dir, commands,
                [
                    unexecuted,
                    "CODEX_HOME 是官方环境变量，决定配置、登录状态、日志和会话的根目录；目录必须已存在（这里已经建好）；只对设置了它的那个 PowerShell 窗口有效。",
                    "隔离目录里没有登录状态，启动 codex 需要你本人登录。execpolicy check 只检查规则文件，预期输出里的 decision 是 prompt。",
                    "注意顺序：在收回沙盒用户组对凭据路径的访问权限之前，不要用沙盒模式运行真实任务。",
                    "权限配置（beta）变体放在 variants 子目录里；要试它，用它替换 config.toml（两种写法互斥）。",
                    "试完直接删除这个目录即可，它和你的正式配置无关。",
                ]);
        }
        throw new ArgumentException($"不认识的产品: {GenUtil.Safe(suggestion.Product, 40)}");
    }
}
