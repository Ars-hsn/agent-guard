using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentGuard.Core;

/// <summary>
/// 面向 Hoshino Sentinel 的本地安全事件导出格式（版本化 JSONL）。
/// 只做本地文件导出，由用户主动导入；不开放网络接口，不共享任何凭据。规范见 docs/SENTINEL_EVENT_FORMAT.md。
/// </summary>
public sealed record SentinelEvent
{
    public string Schema { get; init; } = SentinelExporter.SchemaId;
    public required string EventId { get; init; }
    public required DateTimeOffset Time { get; init; }
    public SentinelSource Source { get; init; } = new();
    public required string Category { get; init; }
    public required string Severity { get; init; }
    public required string Summary { get; init; }
    public bool Simulated { get; init; }
    public string? Enforcement { get; init; }
    public SentinelSubject Subject { get; init; } = new();
    public Dictionary<string, string> Details { get; init; } = [];
    public SentinelIntegrity Integrity { get; init; } = new();
}

public sealed record SentinelSource { public string Product { get; init; } = "AgentGuard"; public string Version { get; init; } = ProductInfo.Version; }
public sealed record SentinelSubject { public string? TaskId { get; init; } public string? AgentId { get; init; } public string? Project { get; init; } public string? ProfileId { get; init; } }
public sealed record SentinelIntegrity { public long Seq { get; init; } public string? Hash { get; init; } }

public sealed record SentinelManifest
{
    public string Schema { get; init; } = SentinelExporter.SchemaId;
    public required string File { get; init; }
    public required int Count { get; init; }
    public required string Sha256 { get; init; }
    public required DateTimeOffset ExportedAt { get; init; }
    public string Note { get; init; } = "脱敏导出。不含提示词、命令输出、文件内容、环境变量或任何凭据。";
}

public static class ProductInfo
{
    public const string Version = "0.2.0";
    public const string Name = "Agent Guard";
}

public static class SentinelExporter
{
    public const string SchemaId = "hoshino.security.event/1.0";

    public static readonly IReadOnlyList<string> Categories =
    [
        "approval.decision", "policy.change", "workspace.added", "task.failed",
        "grant.expired", "rule.anomaly", "protection.state", "lab.result",
    ];

    /// <summary>把审计记录映射成 Sentinel 事件；不属于八类导出事件的记录返回 null。</summary>
    public static SentinelEvent? Map(AuditEvent e)
    {
        (string cat, string sev)? m = e.Type switch
        {
            AuditTypes.ApprovalDecided => ("approval.decision", e.Approval is "Deny" or "CancelTask" ? "low" : "medium"),
            AuditTypes.PolicyChange => ("policy.change", "medium"),
            AuditTypes.WorkspaceAdded => ("workspace.added", "info"),
            AuditTypes.TaskEnd when e.Result is "Failed" => ("task.failed", "low"),
            AuditTypes.GrantExpired => ("grant.expired", "info"),
            AuditTypes.Decision when e.Decision == "Expired" => ("grant.expired", "info"),
            AuditTypes.GrantRevoked => ("grant.expired", "info"),
            AuditTypes.PolicyError => ("rule.anomaly", "high"),
            AuditTypes.ProtectionState => ("protection.state", e.Result == "os-boundary-available" ? "info" : "medium"),
            AuditTypes.LabResult => ("lab.result", e.Result == "pass" ? "info" : "high"),
            _ => null,
        };
        if (m == null) return null;
        var details = new Dictionary<string, string>();
        void Add(string k, string? v) { if (!string.IsNullOrEmpty(v)) details[k] = v; }
        Add("toolId", e.ToolId); Add("action", e.Action); Add("resourceClass", e.ResourceClass); Add("decision", e.Decision);
        Add("ruleId", e.RuleId); Add("approval", e.Approval); Add("result", e.Result); Add("error", e.ErrorSummary);
        return new SentinelEvent
        {
            EventId = $"ag-{e.Seq:D8}-{(e.Hash ?? "")[..Math.Min(12, (e.Hash ?? "").Length)]}",
            Time = e.Time, Category = m.Value.cat, Severity = m.Value.sev,
            Summary = Redactor.Redact(e.Summary) ?? e.Type,
            Simulated = e.Simulated, Enforcement = e.Enforcement,
            Subject = new() { TaskId = e.TaskId, AgentId = e.AgentId, Project = e.Project, ProfileId = e.ProfileId },
            Details = details, Integrity = new() { Seq = e.Seq, Hash = e.Hash },
        };
    }

    public static SentinelManifest Export(IEnumerable<AuditEvent> events, string outputFile, IClock clock)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputFile))!);
        var sb = new StringBuilder();
        int n = 0;
        foreach (var e in events)
        {
            var s = Map(e);
            if (s == null) continue;
            sb.Append(JsonSerializer.Serialize(s, Json.Compact)).Append('\n');
            n++;
        }
        var bytes = new UTF8Encoding(false).GetBytes(sb.ToString());
        File.WriteAllBytes(outputFile, bytes);
        var manifest = new SentinelManifest
        {
            File = Path.GetFileName(outputFile), Count = n,
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), ExportedAt = clock.Now,
        };
        File.WriteAllText(outputFile + ".manifest.json", JsonSerializer.Serialize(manifest, Json.Options));
        return manifest;
    }

    /// <summary>兼容性检查：逐行校验一个导出文件是否符合 1.0 规范。返回问题列表，空表示通过。</summary>
    public static IReadOnlyList<string> Validate(string file)
    {
        var problems = new List<string>();
        int lineNo = 0;
        foreach (var line in File.ReadLines(file))
        {
            lineNo++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                foreach (var required in new[] { "schema", "eventId", "time", "source", "category", "severity", "summary", "simulated", "subject", "details", "integrity" })
                    if (!root.TryGetProperty(required, out _)) problems.Add($"第 {lineNo} 行缺少字段 {required}");
                if (root.TryGetProperty("schema", out var sc) && sc.GetString() != SchemaId) problems.Add($"第 {lineNo} 行 schema 不是 {SchemaId}");
                if (root.TryGetProperty("category", out var cat) && !Categories.Contains(cat.GetString())) problems.Add($"第 {lineNo} 行 category 未定义: {cat.GetString()}");
                if (root.TryGetProperty("severity", out var sev) && sev.GetString() is not ("info" or "low" or "medium" or "high")) problems.Add($"第 {lineNo} 行 severity 不合法");
            }
            catch (JsonException ex) { problems.Add($"第 {lineNo} 行不是合法 JSON: {ex.Message}"); }
        }
        return problems;
    }
}

/// <summary>脱敏审计报告（Markdown）。</summary>
public static class AuditReport
{
    public static string Build(IReadOnlyList<AuditEvent> events, AuditVerification verification, IReadOnlyList<CoverageItem> coverage, IClock clock)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Agent Guard 脱敏审计报告");
        sb.AppendLine();
        sb.AppendLine($"- 生成时间：{clock.Now.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"- 软件版本：{ProductInfo.Version}");
        if (events.Count > 0) sb.AppendLine($"- 记录范围：{events[0].Time.ToLocalTime():yyyy-MM-dd HH:mm} 至 {events[^1].Time.ToLocalTime():yyyy-MM-dd HH:mm}，共 {events.Count} 条");
        sb.AppendLine("- 本报告不含提示词、命令输出、文件内容、环境变量和任何凭据；自由文本已做脱敏。");
        sb.AppendLine();

        sb.AppendLine("## 保护范围（先读这一节）");
        sb.AppendLine();
        sb.AppendLine("| 对象 | 状态 | 由谁执行 | 说明 |");
        sb.AppendLine("|---|---|---|---|");
        foreach (var c in coverage) sb.AppendLine($"| {c.Subject} | {c.StateText} | {c.EnforcedBy} | {c.Note} |");
        sb.AppendLine();

        var decisions = events.Where(e => e.Type == AuditTypes.Decision).ToList();
        sb.AppendLine("## 策略决策");
        sb.AppendLine();
        sb.AppendLine("| 结果 | 次数 | 其中模拟环境 |");
        sb.AppendLine("|---|---:|---:|");
        foreach (var g in decisions.GroupBy(e => e.Decision ?? "?").OrderByDescending(g => g.Count()))
            sb.AppendLine($"| {g.Key} | {g.Count()} | {g.Count(e => e.Simulated)} |");
        sb.AppendLine();
        sb.AppendLine("| 规则 | 次数 |");
        sb.AppendLine("|---|---:|");
        foreach (var g in decisions.Where(e => e.Decision != "Allow").GroupBy(e => e.RuleId ?? "?").OrderByDescending(g => g.Count()))
            sb.AppendLine($"| {g.Key} | {g.Count()} |");
        sb.AppendLine();

        sb.AppendLine("## 用户授权");
        sb.AppendLine();
        var approvals = events.Where(e => e.Type == AuditTypes.ApprovalDecided).ToList();
        if (approvals.Count == 0) sb.AppendLine("本期间没有授权决定。");
        else
        {
            sb.AppendLine("| 时间 | 任务 | 操作 | 用户决定 | 模拟 |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (var a in approvals) sb.AppendLine($"| {a.Time.ToLocalTime():MM-dd HH:mm:ss} | {a.TaskId} | {a.ToolId} | {a.Approval} | {(a.Simulated ? "是" : "否")} |");
        }
        sb.AppendLine();

        sb.AppendLine("## 任务");
        sb.AppendLine();
        sb.AppendLine("| 任务 | 代理 | 项目 | 模板 | 结束状态 |");
        sb.AppendLine("|---|---|---|---|---|");
        var ends = events.Where(e => e.Type == AuditTypes.TaskEnd).ToDictionary(e => e.TaskId ?? "", e => e.Result ?? "", StringComparer.Ordinal);
        foreach (var t in events.Where(e => e.Type == AuditTypes.TaskStart))
            sb.AppendLine($"| {t.TaskId} | {t.AgentId} | {t.Project} | {t.ProfileId} | {(ends.TryGetValue(t.TaskId ?? "", out var r) ? r : "未结束")} |");
        sb.AppendLine();

        sb.AppendLine("## 日志完整性");
        sb.AppendLine();
        sb.AppendLine(verification.Ok ? $"哈希链校验通过，共 {verification.Records} 条记录。" : $"**哈希链校验发现 {verification.Issues.Count} 个问题：**");
        foreach (var i in verification.Issues) sb.AppendLine($"- [{i.Kind}] {i.Detail}");
        if (verification.ExplainedGaps.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("可解释的记录缺口：");
            foreach (var g in verification.ExplainedGaps) sb.AppendLine($"- {g}");
        }
        sb.AppendLine();
        sb.AppendLine("完整性校验的范围与限制：" + verification.Limitations);
        return sb.ToString();
    }
}

// ---------------------------------------------------------------- 保护覆盖

public enum CoverageState { Enforced, PartiallyEnforced, SuggestionOnly, PendingUserEnable, NotConnected, Unsupported }

/// <summary>一行保护覆盖说明。总览页、报告和 PROTECTION_COVERAGE.md 用同一份数据，避免说法不一致。</summary>
public sealed record CoverageItem(string Subject, CoverageState State, string EnforcedBy, string Note)
{
    public string StateText => State switch
    {
        CoverageState.Enforced => "已强制保护",
        CoverageState.PartiallyEnforced => "部分强制",
        CoverageState.SuggestionOnly => "仅生成配置建议",
        CoverageState.PendingUserEnable => "等待用户启用",
        CoverageState.NotConnected => "尚未接入",
        _ => "当前不支持",
    };
}

public static class Coverage
{
    public static IReadOnlyList<CoverageItem> Build(bool appContainerAvailable) =>
    [
        new("Agent Guard 受控任务启动的进程（编译、测试、脚本、通用命令）",
            appContainerAvailable ? CoverageState.Enforced : CoverageState.PendingUserEnable,
            appContainerAvailable ? "Windows AppContainer + Job Object" : "未启用",
            appContainerAvailable
                ? "进程以独立容器身份运行，只能访问任务范围内已授予的目录；默认不能联网；不继承你的环境变量。"
                : "AppContainer 隔离尚未启用。启用前受控进程不会启动，也不会降级为无隔离运行。"),
        new("Agent Guard 工具代理的文件读写与模拟生产操作", CoverageState.Enforced, "Agent Guard 工具代理（应用层）",
            "每次调用先过策略引擎，拒绝的调用不会执行。只覆盖经由本代理发起的调用。"),
        new("受控任务的子代理", appContainerAvailable ? CoverageState.Enforced : CoverageState.PartiallyEnforced, "任务管理器 + 每个子代理独立的容器身份",
            "子任务范围是父任务范围与申请范围的交集，父任务结束时一并失效。只适用于 Agent Guard 的受控工作流。"),
        new("经 MCP 接入的 AI 代理（Antigravity、DeepSeek Harness、Claude Code、Codex 等）调用 Agent Guard 工具做的事",
            appContainerAvailable ? CoverageState.Enforced : CoverageState.PartiallyEnforced,
            appContainerAvailable ? "Agent Guard 工具代理 + Windows AppContainer" : "Agent Guard 工具代理（进程类工具在启用隔离前不会启动）",
            "需要你把 Agent Guard 加进该代理的 MCP 配置，并在工作区上打开“允许 AI 代理连接”。只覆盖它经 Agent Guard 工具发起的操作。"),
        new("上述代理自带的终端、文件编辑等内置工具", CoverageState.SuggestionOnly, "无（由各产品自己的权限设置和沙盒执行）",
            "这些工具不经过 Agent Guard。Agent Guard 不拦截、不观察、不修改这些产品；能查到官方设置的，接入说明里给出收紧它们的建议，需要你自己应用。"),
        new("外部运行的 OpenAI Codex / Claude Code 的权限配置", CoverageState.SuggestionOnly, "无（规则由 Codex / Claude Code 自己执行）",
            "只生成可审阅的配置建议与隔离测试目录，不读取、不修改正在使用的配置。"),
        new("外部代理自己的子代理", CoverageState.NotConnected, "无", "由各自产品管理。Codex 和 Claude Code 的官方文档说明其子代理继承父会话权限，无法单独收紧沙盒。"),
        new("真实生产服务器、SSH、Google Cloud 管理身份", CoverageState.NotConnected, "无",
            "本版本不连接任何真实生产环境，也没有为云端管理身份建立隔离。见 docs/PRODUCTION_INTEGRATION_PLAN.md。"),
        new("本机上的真实凭据文件（SSH 私钥、gcloud、备份恢复私钥、浏览器数据）", CoverageState.PartiallyEnforced, "仅对 Agent Guard 受控任务：AppContainer 边界",
            "受控进程读不到这些位置。对你正常登录身份下运行的任何程序（包括外部 AI 代理）没有任何影响，它们仍然可以读取。"),
        new("电脑上的其他程序，以及没有接入 Agent Guard 的 AI 代理", CoverageState.Unsupported, "无", "Agent Guard 不是系统级监控，不注入进程，不安装驱动或服务。"),
    ];
}
