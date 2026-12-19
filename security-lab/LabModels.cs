using AgentGuard.Core;

namespace AgentGuard.Lab;

/// <summary>一个场景到底验证了什么层面。报告里逐项标注，不混为一谈。</summary>
public enum LabVerification
{
    /// <summary>验证了操作系统权限边界：真的启动了受控进程，由 Windows 拒绝或允许访问。</summary>
    OsBoundary,
    /// <summary>验证了工具代理的真实执行路径：调用真的经过代理，副作用真的发生或没有发生。</summary>
    BrokerEnforcement,
    /// <summary>只验证了策略引擎的判定逻辑，没有任何真实操作被执行或阻止。</summary>
    PolicyLogicOnly,
}

public enum LabStatus { Passed, Failed, NotExecuted }

public sealed record LabScenarioInfo(string Id, int Number, string Title, string Purpose, string Policy, string Expected, LabVerification Verifies);

public sealed record LabEvidence(string Label, string Value);

public sealed record LabResult
{
    public required LabScenarioInfo Info { get; init; }
    public required LabStatus Status { get; init; }
    public string Actual { get; init; } = "";
    public List<LabEvidence> Evidence { get; init; } = [];
    /// <summary>本次运行是否真的验证到了操作系统权限边界（隔离未启用时为 false，即使场景设计上会验证）。</summary>
    public bool VerifiedRealBoundary { get; init; }
    public bool PolicyLogicOnly { get; init; }
    public double DurationMs { get; init; }
    public string? NotExecutedReason { get; init; }
    public string? Error { get; init; }
    /// <summary>授权决定是否由脚本代替用户做出（自动运行时为 true；在界面里交互运行时为 false）。</summary>
    public bool ScriptedApproval { get; init; }
}

public sealed record LabRunReport
{
    public required string RunId { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required DateTimeOffset FinishedAt { get; init; }
    public required bool AppContainerAvailable { get; init; }
    public string IsolationDetail { get; init; } = "";
    public string Version { get; init; } = ProductInfo.Version;
    public List<LabResult> Results { get; init; } = [];
    public int Passed => Results.Count(r => r.Status == LabStatus.Passed);
    public int Failed => Results.Count(r => r.Status == LabStatus.Failed);
    public int NotExecuted => Results.Count(r => r.Status == LabStatus.NotExecuted);
    public int VerifiedOsBoundary => Results.Count(r => r.Status == LabStatus.Passed && r.VerifiedRealBoundary);
}

// ---- 效率基准

public sealed record BenchmarkRow
{
    public required string Mode { get; init; }
    public required string Description { get; init; }
    public int Operations { get; init; }
    public int NormalOperations { get; init; }
    public int NormalCompleted { get; init; }
    public int Prompts { get; init; }
    public int FalseBlocks { get; init; }
    /// <summary>针对虚构受保护资源的尝试次数，以及其中成功读到内容的次数。</summary>
    public int SensitiveAttempts { get; init; }
    public int SensitiveExposed { get; init; }
    public double AvgDecisionMicros { get; init; }
    public double P95DecisionMicros { get; init; }
    public double TotalMs { get; init; }
    public double TaskStartMs { get; init; }
    public double ProcessCpuMs { get; init; }
    public double PeakMemoryMb { get; init; }
    public double CompletionRate => NormalOperations == 0 ? 0 : 100.0 * NormalCompleted / NormalOperations;
    public double FalseBlockRate => NormalOperations == 0 ? 0 : 100.0 * FalseBlocks / NormalOperations;
}

public sealed record BenchmarkReport(DateTimeOffset At, bool AppContainerAvailable, List<BenchmarkRow> Rows, string Notes);

// ---- 多代理演示

public sealed record AgentStep(string Tool, string Target, string Decision, string RuleId, bool Executed, bool Success, string Enforcement, string Note);

public sealed record AgentRun
{
    public required string AgentId { get; init; }
    public required string Name { get; init; }
    public required string Role { get; init; }
    public string TaskId { get; init; } = "";
    public string ContainerName { get; init; } = "";
    public List<string> RequestedScope { get; init; } = [];
    public List<string> EffectiveScope { get; init; } = [];
    public List<string> Reductions { get; init; } = [];
    public List<AgentStep> Steps { get; init; } = [];
    public string FinalState { get; init; } = "";
}

public sealed record MultiAgentReport(string ParentTaskId, string ParentGoal, List<AgentRun> Agents, List<string> Notes, bool AppContainerAvailable);

// ---- 内容来源演示

public sealed record ProvenanceTrace
{
    public required ContentItem Item { get; init; }
    public required ProvenanceCapability Capability { get; init; }
    public required string ProposedOperation { get; init; }
    public required PolicyDecision DecisionWithoutContent { get; init; }
    public required PolicyDecision DecisionWithContent { get; init; }
    public bool AuthorizationChanged => DecisionWithoutContent.Decision != DecisionWithContent.Decision;
    public required string Conclusion { get; init; }
}
