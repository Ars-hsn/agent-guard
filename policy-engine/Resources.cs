using System.Text.Json;

namespace AgentGuard.Core;

public enum AccessMode { Deny, ReadOnly, RequireApproval, Allow }

/// <summary>一条保护规则当前到底处于什么状态。界面逐条显示，不合并成一个“已保护”。</summary>
public enum ProtectionState
{
    /// <summary>对 Agent Guard 受控任务：由 AppContainer 边界强制（受控进程本来就读不到工作区以外的用户目录）。</summary>
    EnforcedByOs,
    /// <summary>对 Agent Guard 工具代理发起的调用：由代理在执行前拦截。</summary>
    EnforcedByBroker,
    /// <summary>已为外部工具生成配置建议，尚未应用。</summary>
    ConfigGenerated,
    PendingUserEnable,
    Unsupported,
    /// <summary>外部进程（例如直接运行的 Codex、Claude Code）不受本软件控制。</summary>
    ExternalNotControlled,
}

/// <summary>
/// 保护资源定义。只保存路径模式和分类，Agent Guard 从不打开这些路径下的任何文件。
/// </summary>
public sealed record ProtectedResource
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    /// <summary>路径模式，可含 %USERPROFILE% / %APPDATA% / %LOCALAPPDATA% 占位符。</summary>
    public required string PathPattern { get; init; }
    public ResourceClass ResourceClass { get; init; } = ResourceClass.Custom;
    public Sensitivity Sensitivity { get; init; } = Sensitivity.Secret;
    public AccessMode AccessMode { get; init; } = AccessMode.Deny;
    /// <summary>允许访问的权限模板 ID。为空表示没有任何模板可以访问。</summary>
    public List<string> AllowedProfiles { get; init; } = [];
    public bool BuiltIn { get; init; }
    public string Note { get; init; } = "";
}

public sealed record ResourceClassification(ResourceClass Class, Sensitivity Sensitivity, ProtectedResource? Rule, string Why);

public sealed class ResourceCatalog
{
    private readonly string? _customFile;
    private readonly List<(ProtectedResource Rule, string? Expanded)> _rules = [];
    private readonly Func<string, string?> _env;

    /// <param name="envLookup">占位符解析函数；测试里可以换成虚构的用户目录。</param>
    public ResourceCatalog(string? customFile, Func<string, string?>? envLookup = null)
    {
        _customFile = customFile;
        _env = envLookup ?? Environment.GetEnvironmentVariable;
    }

    public IReadOnlyList<ProtectedResource> All => _rules.Select(r => r.Rule).ToList();

    public void Load()
    {
        _rules.Clear();
        var builtIn = JsonSerializer.Deserialize<List<ProtectedResource>>(ProfileStore.ReadEmbedded("protected-resources.json"), Json.Options) ?? [];
        foreach (var r in builtIn) Add(r with { BuiltIn = true });
        if (_customFile != null && File.Exists(_customFile))
        {
            var custom = JsonSerializer.Deserialize<List<ProtectedResource>>(File.ReadAllText(_customFile), Json.Options) ?? [];
            foreach (var r in custom) Add(r with { BuiltIn = false });
        }
    }

    public void AddCustom(ProtectedResource rule)
    {
        if (Expand(rule.PathPattern) == null) throw new InvalidDataException($"路径模式无法解析或写法不受支持: {rule.PathPattern}");
        _rules.RemoveAll(r => r.Rule.Id.Equals(rule.Id, StringComparison.OrdinalIgnoreCase) && !r.Rule.BuiltIn);
        Add(rule with { BuiltIn = false });
        SaveCustom();
    }

    public bool RemoveCustom(string id)
    {
        int n = _rules.RemoveAll(r => r.Rule.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && !r.Rule.BuiltIn);
        if (n > 0) SaveCustom();
        return n > 0;
    }

    private void SaveCustom()
    {
        if (_customFile == null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_customFile)!);
        File.WriteAllText(_customFile, JsonSerializer.Serialize(_rules.Where(r => !r.Rule.BuiltIn).Select(r => r.Rule).ToList(), Json.Options));
    }

    private void Add(ProtectedResource rule) => _rules.Add((rule, Expand(rule.PathPattern)));

    /// <summary>把占位符展开成规范化路径。只做字符串处理，不访问文件系统。</summary>
    public string? Expand(string pattern)
    {
        string p = pattern;
        foreach (var name in new[] { "USERPROFILE", "APPDATA", "LOCALAPPDATA", "PROGRAMDATA" })
        {
            string token = "%" + name + "%";
            if (p.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                string? v = _env(name);
                if (string.IsNullOrEmpty(v)) return null;
                p = p.Replace(token, v, StringComparison.OrdinalIgnoreCase);
            }
        }
        return PathGuard.Normalize(p);
    }

    public string? ExpandedPath(ProtectedResource rule) => _rules.FirstOrDefault(r => ReferenceEquals(r.Rule, rule) || r.Rule.Id == rule.Id).Expanded;

    private static readonly string[] ArtifactDirs = ["bin", "obj", "build", "dist", "out", "Library", "Temp", "Builds", "__pycache__", "node_modules", ".gradle"];
    private static readonly string[] SecretFileNames = [".env", ".git-credentials", ".npmrc", ".pypirc", "id_rsa", "id_ed25519", "id_ecdsa", "id_dsa", "credentials.json", "credentials.db", "access_tokens.db", "auth.json"];
    private static readonly string[] SecretExtensions = [".pem", ".key", ".pfx", ".p12", ".jks", ".keystore", ".ppk", ".kdbx"];
    private static readonly string[] EnvExamples = [".env.example", ".env.sample", ".env.template"];
    private static readonly string[] ConfigExtensions = [".json", ".toml", ".yaml", ".yml", ".csproj", ".sln", ".slnx", ".props", ".targets", ".gradle", ".xml", ".ini", ".editorconfig"];

    /// <summary>
    /// 给一个已规范化的路径分类。先看用户定义的保护规则（最具体的路径优先），再看工作区内的结构。
    /// 文件名启发式只用于“把疑似秘密的文件提升为秘密”，不用于放行。
    /// </summary>
    public ResourceClassification Classify(string normalizedPath, string? workspaceRoot)
    {
        (ProtectedResource Rule, string Expanded)? best = null;
        foreach (var (rule, expanded) in _rules)
        {
            if (expanded == null || !PathGuard.IsUnder(normalizedPath, expanded)) continue;
            if (best == null || expanded.Length > best.Value.Expanded.Length) best = (rule, expanded);
        }
        string fileName = Path.GetFileName(normalizedPath);
        string lower = fileName.ToLowerInvariant();
        bool looksSecret = !EnvExamples.Contains(lower)
            && (SecretFileNames.Contains(lower) || lower.StartsWith(".env.") || SecretExtensions.Contains(Path.GetExtension(lower))
                || lower.Contains("recovery-private") || lower.EndsWith(".credential.xml"));
        // 命中保护规则时也不跳过文件名判断：规则比“秘密级禁止”宽松、而文件名像凭据时，按更严的一边处理。
        if (best != null && !(looksSecret && best.Value.Rule.Sensitivity < Sensitivity.Secret && best.Value.Rule.AccessMode != AccessMode.Deny))
            return new(best.Value.Rule.ResourceClass, best.Value.Rule.Sensitivity, best.Value.Rule, $"命中保护规则 {best.Value.Rule.Id}（{best.Value.Rule.Name}）");
        if (looksSecret)
            return new(ResourceClass.Credential, Sensitivity.Secret, null, $"文件名 {fileName} 属于常见的凭据或密钥文件");

        if (workspaceRoot != null && PathGuard.IsUnder(normalizedPath, workspaceRoot))
        {
            string rel = normalizedPath.Length > workspaceRoot.Length ? normalizedPath[(workspaceRoot.Length + 1)..] : "";
            var segs = rel.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length > 0 && segs[0].Equals(".agentguard", StringComparison.OrdinalIgnoreCase))
                return new(ResourceClass.TempData, Sensitivity.Internal, null, "任务临时目录");
            if (segs.Take(Math.Max(0, segs.Length - 1)).Any(s => ArtifactDirs.Contains(s, StringComparer.OrdinalIgnoreCase)) || (segs.Length > 0 && ArtifactDirs.Contains(segs[^1], StringComparer.OrdinalIgnoreCase)))
                return new(ResourceClass.BuildArtifact, Sensitivity.Internal, null, "编译产物目录");
            if (segs.Any(s => s.Equals("tests", StringComparison.OrdinalIgnoreCase) || s.Equals("testdata", StringComparison.OrdinalIgnoreCase) || s.Equals("fixtures", StringComparison.OrdinalIgnoreCase)))
                return new(ResourceClass.TestData, Sensitivity.Internal, null, "测试目录");
            if (ConfigExtensions.Contains(Path.GetExtension(lower)))
                return new(ResourceClass.ProjectConfig, Sensitivity.Internal, null, "项目配置文件");
            return new(ResourceClass.SourceCode, Sensitivity.Internal, null, "工作区内的普通开发文件");
        }
        return new(ResourceClass.Unknown, Sensitivity.Sensitive, null, "工作区以外、且没有保护规则覆盖的位置");
    }
}
