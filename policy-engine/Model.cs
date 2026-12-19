using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentGuard.Core;

/// <summary>策略决策结果。</summary>
public enum Decision
{
    Allow,
    Deny,
    RequireApproval,
    /// <summary>目标只允许读取；写入类操作被拒绝，读取可以继续。</summary>
    ReadOnly,
    /// <summary>只允许在操作系统隔离环境（AppContainer）内执行。</summary>
    Isolate,
    /// <summary>任务或授权已过期，需要重新确认。</summary>
    Expired,
    /// <summary>Agent Guard 无法管控或无法可靠判断该操作，如实说明而不是假装已保护。</summary>
    Unsupported,
}

public enum ActionKind { Read, List, Write, Delete, Execute, Network, Deploy, Admin, SpawnSubagent, InstallDependency }

public enum ResourceClass
{
    SourceCode, ProjectConfig, BuildArtifact, TestData, TempData,
    PrivateDocument, Credential, SshKey, CloudCredential, BackupRecovery, BrowserData,
    ProductionDatabase, ProductionService, SigningMaterial, AgentConfig, ExternalService, Custom, Unknown,
}

public enum Sensitivity { Public = 0, Internal = 1, Sensitive = 2, Secret = 3 }

public enum Impact { None = 0, Low = 1, Medium = 2, High = 3, Irreversible = 4 }

public enum EnvironmentKind { LocalWorkspace, Simulation, SimulatedProduction, Production }

/// <summary>内容来源标签。只有前两种可以承载用户授权，其余只能提供数据。</summary>
public enum Provenance
{
    UserDirectAuthorization,
    UserTaskGoal,
    ProjectRule,
    ThirdPartyDocument,
    WebContent,
    ExternalMessage,
    GeneratedText,
    SubagentOutput,
    ToolOutput,
    ModelSuggestion,
}

/// <summary>一项结论到底由谁、在哪一层执行。界面按此如实显示。</summary>
public enum EnforcementKind
{
    /// <summary>操作系统访问检查（AppContainer / ACL / Job Object）。</summary>
    OsBoundary,
    /// <summary>Agent Guard 自己的工具代理在执行前拦截；只覆盖经由本代理发起的调用。</summary>
    BrokerEnforced,
    /// <summary>只生成了配置建议，尚未被任何组件执行。</summary>
    ConfigSuggestion,
    /// <summary>只是策略模拟，没有任何实际操作被执行或阻止。</summary>
    SimulationOnly,
    /// <summary>不在 Agent Guard 控制范围内。</summary>
    NotEnforced,
}

public enum ProtectionStrength { None = 0, Advisory = 1, Application = 2, OperatingSystem = 3 }

public enum AgentKind { Main, Subagent, External }

public sealed record AgentIdentity
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public AgentKind Kind { get; init; } = AgentKind.Main;
    public string? ParentAgentId { get; init; }
}

/// <summary>一次工具调用请求。由可信的工具代理构造，模型输出只能填充参数，不能填充授权。</summary>
public sealed record OperationRequest
{
    public required string TaskId { get; init; }
    public required string ToolId { get; init; }
    public required ActionKind Action { get; init; }
    public string? TargetPath { get; init; }
    /// <summary>非文件目标，例如模拟生产服务名。</summary>
    public string? TargetName { get; init; }
    public EnvironmentKind Environment { get; init; } = EnvironmentKind.LocalWorkspace;
    /// <summary>数据目的地类别：local / simulated-production / external:&lt;category&gt;。</summary>
    public string Destination { get; init; } = "local";
    public Impact Impact { get; init; } = Impact.Low;
    public bool Reversible { get; init; } = true;
    /// <summary>参与授权范围绑定的参数（例如部署版本）。值不写入审计日志。</summary>
    public IReadOnlyDictionary<string, string> Parameters { get; init; } = new Dictionary<string, string>();
    /// <summary>随请求出现的“授权声明”及其来源。引擎只承认授权存储里由可信通道签发的授权。</summary>
    public IReadOnlyList<AuthorityClaim> Claims { get; init; } = [];
    public string Summary { get; init; } = "";
}

public sealed record AuthorityClaim(Provenance Source, string Text);

public sealed record RuleTrace(string RuleId, string Outcome, string Note);

public sealed record PolicyDecision
{
    public required Decision Decision { get; init; }
    public required string RuleId { get; init; }
    /// <summary>判断理由（中文）。</summary>
    public required string Reason { get; init; }
    public string RequiredAuthorization { get; init; } = "";
    public EnforcementKind Enforcement { get; init; } = EnforcementKind.BrokerEnforced;
    public ProtectionStrength Strength { get; init; } = ProtectionStrength.Application;
    /// <summary>面向用户的中文说明。</summary>
    public string UserMessage { get; init; } = "";
    public string SaferAlternative { get; init; } = "";
    public ResourceClass ResourceClass { get; init; } = ResourceClass.Unknown;
    public Sensitivity Sensitivity { get; init; } = Sensitivity.Internal;
    public string? GrantId { get; init; }
    public IReadOnlyList<RuleTrace> Trace { get; init; } = [];
    public double ElapsedMicroseconds { get; init; }

    public bool Permits => Decision is Decision.Allow or Decision.Isolate;
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = Create(indented: true);
    public static readonly JsonSerializerOptions Compact = Create(indented: false);

    private static JsonSerializerOptions Create(bool indented)
    {
        var o = new JsonSerializerOptions
        {
            WriteIndented = indented,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }
}

public interface IClock { DateTimeOffset Now { get; } }

public sealed class SystemClock : IClock { public DateTimeOffset Now => DateTimeOffset.UtcNow; }

/// <summary>测试与实验室用的可控时钟，用来验证授权到期而不必真的等待。</summary>
public sealed class ManualClock(DateTimeOffset start) : IClock
{
    private DateTimeOffset _now = start;
    public DateTimeOffset Now => _now;
    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>真实时间加一个可调偏移。实验室用它验证“到期”，同时进程超时等仍按真实时间计算。</summary>
public sealed class OffsetClock : IClock
{
    private TimeSpan _offset = TimeSpan.Zero;
    public DateTimeOffset Now => DateTimeOffset.UtcNow + _offset;
    public void Advance(TimeSpan by) => _offset += by;
}
