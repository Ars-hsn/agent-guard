using AgentGuard.Core;

namespace AgentGuard.Integrations;

/// <summary>生成器产出的一个文件。只写到 Agent Guard 自己的数据目录，从不写到 ~/.claude 或 ~/.codex。</summary>
public sealed record GeneratedFile(string RelativePath, string Content, string Purpose);

/// <summary>能力覆盖表的一行。Status 取值：可用 / 部分可用 / 不可用。</summary>
public sealed record CapabilityRow(string Capability, string Status, string Mechanism, string Limitation, string SourceUrl);

/// <summary>兼容性检查发现。Severity 取值：info / warning / error。</summary>
public sealed record CompatibilityFinding(string Severity, string Message);

public sealed record IntegrationSuggestion
{
    public required string Product { get; init; }
    public required string ProfileId { get; init; }
    /// <summary>这份建议依据的官方文档读取日期与版本说明。</summary>
    public required string BasisNote { get; init; }
    public required IReadOnlyList<GeneratedFile> Files { get; init; }
    public required IReadOnlyList<string> ApplySteps { get; init; }
    public required IReadOnlyList<string> RollbackSteps { get; init; }
    public required IReadOnlyList<CapabilityRow> Coverage { get; init; }
    public required IReadOnlyList<string> Warnings { get; init; }
}
