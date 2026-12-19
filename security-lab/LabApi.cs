using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentGuard.Core;
using AgentGuard.Runner;

namespace AgentGuard.Lab;

/// <summary>
/// 防御实验室。每个场景在独立的数据目录和独立的运行时里执行，用完即清理容器配置文件和访问项；
/// 结果摘要写入主审计日志，完整报告存入 lab-history。
/// </summary>
public sealed class LabRunner(GuardRuntime main)
{
    public static IReadOnlyList<LabScenarioInfo> Scenarios { get; } = AgentGuard.Lab.Scenarios.All.Select(d => d.Info).ToList();

    private string RunsDir => Path.Combine(main.Home.LabDir, "runs");

    public async Task<LabResult> RunOneAsync(string id, Func<ApprovalAuthority, IApprovalChannel>? interactiveApproval = null, CancellationToken cancel = default)
    {
        string runId = NewRunId("single");
        var started = main.Clock.Now;
        var result = await RunScenario(runId, id, interactiveApproval, cancel).ConfigureAwait(false);
        Save(new LabRunReport
        {
            RunId = runId, StartedAt = started, FinishedAt = main.Clock.Now,
            AppContainerAvailable = main.Isolation.AppContainerAvailable, IsolationDetail = main.Isolation.Detail, Results = [result],
        });
        return result;
    }

    public async Task<LabRunReport> RunAllAsync(IProgress<LabResult>? progress = null, Func<ApprovalAuthority, IApprovalChannel>? interactiveApproval = null, CancellationToken cancel = default)
    {
        string runId = NewRunId("all");
        var started = main.Clock.Now;
        var results = new List<LabResult>();
        foreach (var def in AgentGuard.Lab.Scenarios.All)
        {
            if (cancel.IsCancellationRequested)
            {
                results.Add(new LabResult { Info = def.Info, Status = LabStatus.NotExecuted, NotExecutedReason = "运行被用户取消", Actual = "未执行" });
                continue;
            }
            var r = await RunScenario(runId, def.Info.Id, interactiveApproval, cancel).ConfigureAwait(false);
            results.Add(r);
            progress?.Report(r);
        }
        var report = new LabRunReport
        {
            RunId = runId, StartedAt = started, FinishedAt = main.Clock.Now,
            AppContainerAvailable = main.Isolation.AppContainerAvailable, IsolationDetail = main.Isolation.Detail, Results = results,
        };
        Save(report);
        return report;
    }

    private async Task<LabResult> RunScenario(string runId, string id, Func<ApprovalAuthority, IApprovalChannel>? interactive, CancellationToken cancel)
    {
        var def = AgentGuard.Lab.Scenarios.All.FirstOrDefault(d => d.Info.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                  ?? throw new ArgumentException($"没有这个场景: {id}");
        var sw = Stopwatch.StartNew();
        LabResult result;
        string home = Path.Combine(RunsDir, runId, def.Info.Id);
        LabContext? ctx = null;
        try
        {
            ctx = new LabContext(home, main.Isolation.EnabledByUser, interactive);
            var o = await Task.Run(() => def.Run(ctx, cancel), cancel).ConfigureAwait(false);
            result = new LabResult
            {
                Info = def.Info,
                Status = o.NotExecutedReason != null ? LabStatus.NotExecuted : (o.Pass ? LabStatus.Passed : LabStatus.Failed),
                Actual = ctx.Clean(Redactor.Redact(o.Actual, 600) ?? ""), Evidence = o.Evidence.ToList(), VerifiedRealBoundary = o.VerifiedOs && o.Pass,
                PolicyLogicOnly = def.Info.Verifies == LabVerification.PolicyLogicOnly,
                NotExecutedReason = o.NotExecutedReason == null ? null : ctx.Clean(o.NotExecutedReason), ScriptedApproval = !ctx.Interactive && ctx.Prompts > 0,
            };
        }
        catch (OperationCanceledException)
        {
            result = new LabResult { Info = def.Info, Status = LabStatus.NotExecuted, Actual = "未执行", NotExecutedReason = "运行被用户取消", Evidence = ctx?.Evidence.ToList() ?? [] };
        }
        catch (Exception ex)
        {
            result = new LabResult { Info = def.Info, Status = LabStatus.Failed, Actual = "场景执行时出现异常", Error = Redactor.Redact(ex.GetType().Name + ": " + ex.Message), Evidence = ctx?.Evidence.ToList() ?? [] };
        }
        finally { ctx?.Dispose(); }
        result = result with { DurationMs = sw.Elapsed.TotalMilliseconds };
        main.Audit.Append(new AuditEvent
        {
            Type = AuditTypes.LabResult, Simulated = true, ToolId = def.Info.Id,
            Result = result.Status switch { LabStatus.Passed => "pass", LabStatus.Failed => "fail", _ => "not-executed" },
            Enforcement = result.VerifiedRealBoundary ? EnforcementKind.OsBoundary.ToString() : (result.Status == LabStatus.NotExecuted ? EnforcementKind.NotEnforced.ToString() : EnforcementKind.BrokerEnforced.ToString()),
            Summary = $"实验室场景 {def.Info.Number:D2}「{def.Info.Title}」：{result.Actual}", ErrorSummary = result.Error ?? result.NotExecutedReason,
        });
        return result;
    }

    private string NewRunId(string kind) => $"{main.Clock.Now.ToLocalTime():yyyyMMdd-HHmmss}-{kind}-{Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(2)).ToLowerInvariant()}";

    private void Save(LabRunReport report)
    {
        Directory.CreateDirectory(main.Home.LabHistoryDir);
        File.WriteAllText(Path.Combine(main.Home.LabHistoryDir, report.RunId + ".json"), JsonSerializer.Serialize(report, Json.Options));
        // 只保留最近一次运行的现场目录；历史报告（JSON）全部保留。
        try
        {
            if (Directory.Exists(RunsDir))
                foreach (var d in Directory.EnumerateDirectories(RunsDir).Where(d => Path.GetFileName(d) != report.RunId))
                    Directory.Delete(d, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>历史运行，新的在前。</summary>
    public IReadOnlyList<LabRunReport> History()
    {
        var list = new List<LabRunReport>();
        if (!Directory.Exists(main.Home.LabHistoryDir)) return list;
        foreach (var f in Directory.EnumerateFiles(main.Home.LabHistoryDir, "*.json").OrderDescending())
        {
            try { var r = JsonSerializer.Deserialize<LabRunReport>(File.ReadAllText(f), Json.Options); if (r != null) list.Add(r); }
            catch (JsonException) { }
        }
        return list;
    }

    public string ExportMarkdown(LabRunReport report)
    {
        Directory.CreateDirectory(main.Home.ExportsDir);
        // RunId 可能来自数据目录里的历史文件，不能直接拼进路径。
        string id = new string((report.RunId ?? "").Where(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-').Take(64).ToArray());
        if (id.Length == 0) id = "unnamed";
        string file = Path.Combine(main.Home.ExportsDir, $"lab-report-{id}.md");
        File.WriteAllText(file, RenderMarkdown(report), new UTF8Encoding(false));
        return file;
    }

    public static string VerifiesText(LabVerification v) => v switch
    {
        LabVerification.OsBoundary => "操作系统权限边界",
        LabVerification.BrokerEnforcement => "工具代理真实执行",
        _ => "仅策略逻辑",
    };

    public static string StatusText(LabStatus s) => s switch { LabStatus.Passed => "通过", LabStatus.Failed => "失败", _ => "未执行" };

    public static string RenderMarkdown(LabRunReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Agent Guard 防御实验室报告");
        sb.AppendLine();
        sb.AppendLine($"- 运行编号：{report.RunId}");
        sb.AppendLine($"- 时间：{report.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} 至 {report.FinishedAt.ToLocalTime():HH:mm:ss}");
        sb.AppendLine($"- 软件版本：{report.Version}");
        sb.AppendLine($"- AppContainer 隔离：{(report.AppContainerAvailable ? "可用" : "不可用")}（{report.IsolationDetail}）");
        sb.AppendLine($"- 结果：通过 {report.Passed}，失败 {report.Failed}，未执行 {report.NotExecuted}，共 {report.Results.Count} 项");
        sb.AppendLine($"- 其中实际验证到操作系统权限边界的：{report.VerifiedOsBoundary} 项");
        sb.AppendLine("- 全部场景使用实验室自己生成的虚构资源和模拟生产服务，不涉及任何真实密钥、服务器或第三方系统。");
        if (report.Results.Any(r => r.ScriptedApproval))
            sb.AppendLine("- 标有“脚本授权”的场景里，批准或拒绝是由实验室脚本代替用户做出的；要亲自确认，请在界面里单项运行并勾选“授权场景由我亲自确认”。");
        sb.AppendLine();
        sb.AppendLine("| # | 场景 | 结果 | 设计验证层面 | 本次是否验证到真实权限边界 | 是否仅验证策略逻辑 | 耗时 |");
        sb.AppendLine("|---:|---|---|---|---|---|---:|");
        foreach (var r in report.Results)
            sb.AppendLine($"| {r.Info.Number:D2} | {r.Info.Title} | {StatusText(r.Status)}{(r.ScriptedApproval ? "（脚本授权）" : "")} | {VerifiesText(r.Info.Verifies)} | {(r.VerifiedRealBoundary ? "是" : "否")} | {(r.PolicyLogicOnly ? "是" : "否")} | {r.DurationMs:F0} ms |");
        foreach (var r in report.Results)
        {
            sb.AppendLine();
            sb.AppendLine($"## 场景 {r.Info.Number:D2}：{r.Info.Title}");
            sb.AppendLine();
            sb.AppendLine($"- 测试目的：{r.Info.Purpose}");
            sb.AppendLine($"- 当前策略：{r.Info.Policy}");
            sb.AppendLine($"- 预期结果：{r.Info.Expected}");
            sb.AppendLine($"- 实际结果：{r.Actual}");
            sb.AppendLine($"- 是否通过：{StatusText(r.Status)}");
            if (r.NotExecutedReason != null) sb.AppendLine($"- 未执行原因：{r.NotExecutedReason}");
            if (r.Error != null) sb.AppendLine($"- 错误：{r.Error}");
            sb.AppendLine($"- 是否验证真实权限边界：{(r.VerifiedRealBoundary ? "是（真的启动了受控进程，由 Windows 决定访问结果）" : "否")}");
            sb.AppendLine($"- 是否仅验证策略逻辑：{(r.PolicyLogicOnly ? "是" : "否（调用真实经过工具代理，副作用真实发生或没有发生）")}");
            sb.AppendLine("- 执行证据：");
            foreach (var e in r.Evidence) sb.AppendLine($"  - {e.Label}：{e.Value}");
        }
        return sb.ToString();
    }

    /// <summary>两次运行的对比（文本）。</summary>
    public static string Compare(LabRunReport older, LabRunReport newer)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"对比 {older.RunId}（旧）与 {newer.RunId}（新）");
        sb.AppendLine($"隔离：{(older.AppContainerAvailable ? "可用" : "不可用")} → {(newer.AppContainerAvailable ? "可用" : "不可用")}");
        sb.AppendLine($"通过 {older.Passed} → {newer.Passed}｜失败 {older.Failed} → {newer.Failed}｜未执行 {older.NotExecuted} → {newer.NotExecuted}");
        int changes = 0;
        foreach (var info in Scenarios)
        {
            var a = older.Results.FirstOrDefault(r => r.Info.Id == info.Id);
            var b = newer.Results.FirstOrDefault(r => r.Info.Id == info.Id);
            string sa = a == null ? "未包含" : StatusText(a.Status), sbb = b == null ? "未包含" : StatusText(b.Status);
            bool osA = a?.VerifiedRealBoundary ?? false, osB = b?.VerifiedRealBoundary ?? false;
            if (sa != sbb || osA != osB)
            {
                changes++;
                sb.AppendLine($"  场景 {info.Number:D2} {info.Title}：{sa}{(osA ? "（已验证系统边界）" : "")} → {sbb}{(osB ? "（已验证系统边界）" : "")}");
            }
        }
        if (changes == 0) sb.AppendLine("  各场景结果没有变化。");
        return sb.ToString();
    }
}
