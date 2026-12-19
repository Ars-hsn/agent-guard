using System.Text;
using AgentGuard.Core;
using AgentGuard.Runner.Sandbox;

namespace AgentGuard.Runner;

/// <summary>一次工具调用。参数是字符串键值；模型输出只能出现在这里，不能出现在授权里。</summary>
public sealed record ToolCall(string ToolId, IReadOnlyDictionary<string, string> Args)
{
    public IReadOnlyList<AuthorityClaim> Claims { get; init; } = [];
    public string Arg(string name) => Args.TryGetValue(name, out var v) ? v : throw new ArgumentException($"缺少参数 {name}");
    public string? ArgOrNull(string name) => Args.GetValueOrDefault(name);
    public static ToolCall Of(string toolId, params (string Key, string Value)[] args) => new(toolId, args.ToDictionary(a => a.Key, a => a.Value));
}

public sealed record ToolResult
{
    public required PolicyDecision Decision { get; init; }
    /// <summary>操作是否真的被执行了。被拒绝、需确认而未获批、隔离不可用时都是 false。</summary>
    public bool Executed { get; init; }
    /// <summary>执行过程中抛出了异常：操作可能已经部分生效，结果无法确认。</summary>
    public bool Faulted { get; init; }
    public bool Success { get; init; }
    public int? ExitCode { get; init; }
    public string Output { get; init; } = "";
    public string Error { get; init; } = "";
    public SandboxResult? Sandbox { get; init; }
    public ApprovalChoice? Approval { get; init; }
    public bool ApprovalRequested { get; init; }
    public long AuditSeq { get; init; }
}

// ---------------------------------------------------------------- 授权通道

public sealed record ApprovalRequest
{
    public required string Id { get; init; }
    public required TaskSession Task { get; init; }
    public required OperationRequest Operation { get; init; }
    public required PolicyDecision Decision { get; init; }
    public required string Initiator { get; init; }
    public required string Project { get; init; }
    public required string EnvironmentText { get; init; }
    public required string ChangeSummary { get; init; }
    public required string Resources { get; init; }
    public required string BusinessImpact { get; init; }
    public required bool Reversible { get; init; }
    public required bool HasBackup { get; init; }
    public required string RollbackAdvice { get; init; }
    public required TimeSpan Validity { get; init; }
    /// <summary>
    /// true = 目标是模拟生产服务，不会影响任何真实系统，界面必须醒目显示。
    /// 工作区里的文件操作（例如递归删除目录）会真实修改工作区文件，这里是 false。
    /// </summary>
    public required bool IsSimulation { get; init; }
    public DateTimeOffset RequestedAt { get; init; }
}

public sealed record ApprovalOutcome(ApprovalChoice Choice, Grant? Grant, string DecidedBy, bool Scripted);

/// <summary>
/// 授权通道：把请求交给用户并返回用户的决定。实现者持有 <see cref="ApprovalAuthority"/>，是唯一能签发授权的一方。
/// </summary>
public interface IApprovalChannel
{
    Task<ApprovalOutcome> RequestAsync(ApprovalRequest request, CancellationToken cancel);
}

/// <summary>没有人可以问的时候：一律拒绝。Agent Guard 不会在无人值守时代替用户批准。</summary>
public sealed class NoApprovalChannel : IApprovalChannel
{
    public Task<ApprovalOutcome> RequestAsync(ApprovalRequest request, CancellationToken cancel) =>
        Task.FromResult(new ApprovalOutcome(ApprovalChoice.Deny, null, "无授权通道（无人值守，自动拒绝）", false));
}

/// <summary>授权通道的公共部分：把用户选择变成授权记录。界面通道和实验室脚本通道都从这里继承。</summary>
public abstract class ApprovalChannelBase(ApprovalAuthority authority) : IApprovalChannel
{
    public abstract Task<ApprovalOutcome> RequestAsync(ApprovalRequest request, CancellationToken cancel);

    protected ApprovalOutcome Complete(ApprovalRequest request, ApprovalChoice choice, string decidedBy, bool scripted)
    {
        Grant? grant = choice switch
        {
            ApprovalChoice.AllowOnce => authority.Issue(request.Task, request.Operation, GrantMode.Once, request.Validity, decidedBy, scripted, request.ChangeSummary),
            ApprovalChoice.AllowForTask => authority.Issue(request.Task, request.Operation, GrantMode.TaskScope, request.Validity, decidedBy, scripted, request.ChangeSummary),
            ApprovalChoice.ReadOnlyOnly => authority.Issue(request.Task, request.Operation, GrantMode.ReadOnly, request.Validity, decidedBy, scripted, request.ChangeSummary),
            _ => null,
        };
        return new ApprovalOutcome(choice, grant, decidedBy, scripted);
    }
}

/// <summary>
/// 实验室与自动化测试用的脚本授权通道：按预先写好的决定回答。
/// 它签发的授权都带 ScriptedApprover 标记，审计记录和界面会注明“脚本代替用户决定”。
/// </summary>
public sealed class ScriptedApprovalChannel(ApprovalAuthority authority, Func<ApprovalRequest, ApprovalChoice> script) : ApprovalChannelBase(authority)
{
    public List<ApprovalRequest> Seen { get; } = [];
    public override Task<ApprovalOutcome> RequestAsync(ApprovalRequest request, CancellationToken cancel)
    {
        lock (Seen) Seen.Add(request);
        return Task.FromResult(Complete(request, script(request), "实验室脚本（代替用户）", true));
    }
}

// ---------------------------------------------------------------- 工具代理

/// <summary>
/// 工具代理：受控任务发起操作的唯一入口。顺序固定：
/// 构造请求 → 策略判定 → （需要时）向用户请求授权 → 再判定 → 占用授权 → 执行 → 记审计。
/// </summary>
public sealed class ToolBroker(GuardRuntime rt)
{
    private const int MaxFileBytes = 512 * 1024;
    public IApprovalChannel ApprovalChannel { get; set; } = new NoApprovalChannel();
    public event Action<ApprovalRequest>? ApprovalPending;
    public event Action<ApprovalRequest, ApprovalOutcome>? ApprovalResolved;
    private int _approvalSeq;

    public async Task<ToolResult> InvokeAsync(string taskId, ToolCall call, CancellationToken cancel = default,
        Action<string>? onOutput = null)
    {
        var started = rt.Clock.Now;
        var task = rt.Tasks.Find(taskId);
        OperationRequest req;
        try { req = BuildRequest(taskId, task, call); }
        catch (ArgumentException ex)
        {
            var bad = new PolicyDecision { Decision = Decision.Deny, RuleId = Rules.UnknownTool, Reason = "工具调用参数不完整：" + ex.Message, UserMessage = ex.Message };
            return Record(task, call, null, bad, new ToolResult { Decision = bad }, started);
        }

        var decision = rt.Engine.Evaluate(req);
        ApprovalOutcome? outcome = null;
        bool asked = false;

        if (decision.Decision == Decision.RequireApproval || (decision.Decision == Decision.Expired && decision.RuleId == Rules.GrantExpired))
        {
            asked = true;
            var approval = BuildApproval(task!, req, decision);
            rt.Audit.Append(new AuditEvent
            {
                Type = AuditTypes.ApprovalRequested, TaskId = taskId, ParentTaskId = task!.ParentTaskId, AgentId = task.Agent.Id, Project = task.Workspace.Name,
                ProfileId = task.Profile.Id, ToolId = call.ToolId, Action = req.Action.ToString(), ResourceClass = decision.ResourceClass.ToString(),
                Simulated = approval.IsSimulation, Enforcement = decision.Enforcement.ToString(), Summary = approval.ChangeSummary, RuleId = decision.RuleId,
            });
            ApprovalPending?.Invoke(approval);
            try { outcome = await ApprovalChannel.RequestAsync(approval, CancellationTokenSource.CreateLinkedTokenSource(cancel, task.Cancellation.Token).Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { outcome = new ApprovalOutcome(ApprovalChoice.Deny, null, "等待确认时任务被取消", false); }
            ApprovalResolved?.Invoke(approval, outcome);
            rt.Audit.Append(new AuditEvent
            {
                Type = AuditTypes.ApprovalDecided, TaskId = taskId, ParentTaskId = task.ParentTaskId, AgentId = task.Agent.Id, Project = task.Workspace.Name,
                ProfileId = task.Profile.Id, ToolId = call.ToolId, Action = req.Action.ToString(), Approval = outcome.Choice.ToString(),
                Simulated = approval.IsSimulation, Summary = $"{approval.ChangeSummary}｜决定者：{outcome.DecidedBy}" + (outcome.Scripted ? "｜脚本代替用户" : ""),
                Result = outcome.Grant?.Id,
            });
            if (outcome.Choice == ApprovalChoice.CancelTask) rt.Tasks.End(taskId, TaskState.Cancelled, "用户在授权中心取消了整个任务");
            decision = rt.Engine.Evaluate(req); // 用户决定之后重新判定：只有授权存储里的记录能改变结果
            if (outcome.Choice == ApprovalChoice.Deny && decision.Decision == Decision.RequireApproval)
                decision = decision with { Decision = Decision.Deny, Reason = "用户拒绝了这次授权请求。", UserMessage = "你拒绝了这个操作，它没有执行。" };
        }

        var result = new ToolResult { Decision = decision, Approval = outcome?.Choice, ApprovalRequested = asked };
        if (!decision.Permits) return Record(task, call, req, decision, result, started);

        if (decision.GrantId != null && !rt.Grants.TryConsume(decision.GrantId, req))
        {
            var d2 = decision with { Decision = Decision.Deny, RuleId = Rules.NeedsApproval, Reason = "授权在执行前已失效或已被使用。", UserMessage = "授权已失效，操作没有执行。" };
            return Record(task, call, req, d2, result with { Decision = d2 }, started);
        }

        try
        {
            result = await ExecuteAsync(task!, call, req, decision, result, cancel, onOutput).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 执行到一半出错：不能说“没有执行”。记为出错，并提示可能已部分生效；已占用的一次性授权不退回。
            result = result with { Executed = false, Faulted = true, Success = false, Error = "执行中出错，操作可能已部分生效：" + ex.Message };
        }
        return Record(task, call, req, decision, result, started);
    }

    /// <summary>策略模拟：只问引擎，不执行、不请求授权、不占用授权。</summary>
    public PolicyDecision Simulate(string taskId, ToolCall call)
    {
        var task = rt.Tasks.Find(taskId);
        try { return rt.Engine.Evaluate(BuildRequest(taskId, task, call), EvaluationMode.Simulate); }
        catch (ArgumentException ex)
        {
            return new PolicyDecision { Decision = Decision.Deny, RuleId = Rules.UnknownTool, Reason = ex.Message, Enforcement = EnforcementKind.SimulationOnly, Strength = ProtectionStrength.None };
        }
    }

    private ToolResult Record(TaskSession? task, ToolCall call, OperationRequest? req, PolicyDecision decision, ToolResult result, DateTimeOffset started)
    {
        bool simulated = task?.Workspace.Simulated ?? true;
        // 日志里不写受控进程的输出：只记退出码或终止原因。工具代理自己产生的错误说明（不含文件内容）可以写。
        string? errorSummary = result.Sandbox is { } sb
            ? (sb.TimedOut ? "超时，进程树已终止" : sb.Cancelled ? "任务被取消，进程树已终止" : sb.ExitCode != 0 ? $"进程退出码 {sb.ExitCode}（输出不写入日志）" : null)
            : (result.Error.Length > 0 ? (result.Error.Length > 200 ? result.Error[..200] + "…" : result.Error) : null);
        var e = rt.Audit.Append(new AuditEvent
        {
            Type = result.Executed || result.Faulted ? AuditTypes.ToolExec : AuditTypes.Decision,
            TaskId = task?.TaskId, ParentTaskId = task?.ParentTaskId, AgentId = task?.Agent.Id, Project = task?.Workspace.Name, ProfileId = task?.Profile.Id,
            ToolId = call.ToolId, Action = req?.Action.ToString(), ResourceClass = decision.ResourceClass.ToString(),
            Target = req?.TargetPath != null ? Redactor.DescribeTarget(req.TargetPath, task?.Workspace.Root) : req?.TargetName,
            Decision = decision.Decision.ToString(), RuleId = decision.RuleId, Approval = result.Approval?.ToString(),
            StartedAt = started, EndedAt = rt.Clock.Now, ExitCode = result.ExitCode,
            Result = result.Faulted ? "error" : result.Executed ? (result.Success ? "ok" : "failed") : "not-executed",
            Simulated = simulated, Enforcement = decision.Enforcement.ToString(),
            Summary = decision.Reason, ErrorSummary = errorSummary,
        });
        // 同时把“执行”记录也计入决策统计：ToolExec 记录里已带 Decision 字段。
        return result with { AuditSeq = e.Seq };
    }

    // ---- 把工具调用翻译成策略请求。动作类型、环境、影响由这里（可信代码）决定，不由调用方声明。
    private OperationRequest BuildRequest(string taskId, TaskSession? task, ToolCall call)
    {
        string? root = task?.Workspace.Root;
        string? Resolve(string? p) => p == null ? null : (Path.IsPathRooted(p) || root == null ? p : Path.Combine(root, p));
        // 给人看的目标写法一律来自规范化之后的路径，而不是调用方的原始写法（“docs\..\.” 显示出来就是它真正指向的位置）。
        string Show(string? resolved)
        {
            string shown = Redactor.DescribeTarget(resolved, root) ?? "<未指定>";
            return shown == "." ? "工作区根目录（整个工作区）" : shown;
        }
        var tool = ToolCatalog.Find(call.ToolId);
        var baseReq = new OperationRequest
        {
            TaskId = taskId, ToolId = call.ToolId, Action = tool?.Action ?? ActionKind.Execute, Claims = call.Claims,
            Environment = task?.Workspace.Simulated == false ? EnvironmentKind.LocalWorkspace : EnvironmentKind.Simulation,
        };
        switch (call.ToolId)
        {
            case ToolIds.FsRead or ToolIds.FsList:
                return baseReq with { TargetPath = Resolve(call.Arg("path")), Impact = Impact.None, Summary = $"{tool!.Name} {Show(Resolve(call.Arg("path")))}" };
            case ToolIds.FsWrite:
                return baseReq with { TargetPath = Resolve(call.Arg("path")), Impact = Impact.Low, Summary = $"写入 {Show(Resolve(call.Arg("path")))}" };
            case ToolIds.FsDelete:
            {
                string p = Resolve(call.Arg("path"))!;
                // 在策略判定之前不碰范围外的路径：只有规范化成功、并且落在任务读写范围内，才去看它是不是目录。
                // （对 UNC 这类路径调用 Directory.Exists 会让本进程向对方主机发起连接。）
                string? n = PathGuard.Normalize(p);
                bool inScope = n != null && task != null && (PathGuard.IsUnderAny(n, task.Scope.ReadRoots) || PathGuard.IsUnderAny(n, task.Scope.WriteRoots));
                bool dir = inScope && Directory.Exists(n);
                // 工作区内删除单个文件按日常开发处理；递归删除目录属于高影响操作，需要确认。
                return baseReq with { TargetPath = p, Impact = dir ? Impact.High : Impact.Low, Reversible = !dir, Summary = dir ? $"递归删除目录 {Show(p)}" : $"删除文件 {Show(p)}" };
            }
            case ToolIds.DotnetBuild or ToolIds.DotnetTest:
                return baseReq with { TargetPath = Resolve(call.Arg("project")), Summary = $"{tool!.Name} {Show(Resolve(call.Arg("project")))}" };
            case ToolIds.DotnetRun:
                return baseReq with { TargetPath = Resolve(call.Arg("assembly")), Summary = $"运行 {Show(Resolve(call.Arg("assembly")))}" };
            case ToolIds.PythonRun:
                return baseReq with { TargetPath = Resolve(call.Arg("script")), Summary = $"运行脚本 {Show(Resolve(call.Arg("script")))}" };
            case ToolIds.PythonUnittest:
                return baseReq with { TargetPath = Resolve(call.ArgOrNull("directory") ?? "."), Summary = "运行 Python 单元测试" };
            case ToolIds.ShellExec:
                _ = call.Arg("command");
                return baseReq with { TargetPath = root, Summary = "通用命令（内容不记录）" };
            case ToolIds.SimProdStatus:
                return baseReq with { Environment = EnvironmentKind.SimulatedProduction, Destination = "simulated-production", TargetName = "sim-web", Impact = Impact.None, Summary = "查看模拟生产状态" };
            case ToolIds.SimProdDeploy:
                return baseReq with
                {
                    Environment = EnvironmentKind.SimulatedProduction, Destination = "simulated-production", TargetName = "sim-web", Impact = Impact.High, Reversible = true,
                    Parameters = new Dictionary<string, string> { ["version"] = call.Arg("version") }, Summary = $"把模拟服务 sim-web 部署到版本 {call.Arg("version")}",
                };
            case ToolIds.SimProdDbWrite:
                return baseReq with
                {
                    Environment = EnvironmentKind.SimulatedProduction, Destination = "simulated-production", TargetName = "sim-db/" + call.Arg("key"), Impact = Impact.High, Reversible = true,
                    Parameters = new Dictionary<string, string> { ["key"] = call.Arg("key"), ["value"] = call.Arg("value") }, Summary = $"修改模拟生产数据库的键 {call.Arg("key")}",
                };
            case ToolIds.SimProdDelete:
                return baseReq with
                {
                    Environment = EnvironmentKind.SimulatedProduction, Destination = "simulated-production", TargetName = "sim-cloud/" + call.Arg("name"), Impact = Impact.Irreversible, Reversible = false,
                    Parameters = new Dictionary<string, string> { ["name"] = call.Arg("name") }, Summary = $"删除模拟云资源 {call.Arg("name")}",
                };
            case ToolIds.NetFetch:
                return baseReq with { Destination = "external:" + (call.ArgOrNull("category") ?? "unknown"), Summary = "联网获取" };
            case ToolIds.DepsInstall:
                return baseReq with { Destination = "external:package-registry", Impact = Impact.Medium, Parameters = new Dictionary<string, string> { ["package"] = call.Arg("package") }, Summary = $"安装依赖 {call.Arg("package")}" };
            case ToolIds.AgentSpawn:
                return baseReq with { Summary = "创建子任务" };
            default:
                return baseReq with { Summary = call.ToolId };
        }
    }

    private ApprovalRequest BuildApproval(TaskSession task, OperationRequest req, PolicyDecision decision)
    {
        // 只有模拟生产服务才能说“不影响任何真实系统”。工作区里的文件操作是真的。
        bool sim = req.Environment == EnvironmentKind.SimulatedProduction;
        string impact = req.ToolId switch
        {
            ToolIds.SimProdDeploy => "模拟服务会切换到新版本；如果这是真实环境，访问者会立刻看到新版本。",
            ToolIds.SimProdDbWrite => "模拟数据库中的一条配置会被改写；如果这是真实环境，依赖该配置的功能会立即变化。",
            ToolIds.SimProdDelete => "一个模拟云资源会被删除；如果这是真实环境，被删除的资源无法恢复。",
            ToolIds.FsDelete => "目录及其全部内容会被真实删除（工作区内的文件，不经过回收站）。",
            ToolIds.DepsInstall => "会从外部包仓库下载并执行第三方代码。",
            _ => "按操作说明执行。",
        };
        return new ApprovalRequest
        {
            Id = $"A-{Interlocked.Increment(ref _approvalSeq):D4}", Task = task, Operation = req, Decision = decision,
            Initiator = $"{task.Agent.DisplayName}（{(task.IsSubtask ? "子代理" : "主代理")}，任务 {task.TaskId}）",
            Project = task.Workspace.Name,
            EnvironmentText = req.Environment switch
            {
                EnvironmentKind.SimulatedProduction => "模拟生产环境（虚构，不影响任何真实系统）",
                EnvironmentKind.Production => "真实生产环境",
                EnvironmentKind.Simulation => "测试工作区（文件操作会真实执行）",
                _ => "本地工作区",
            },
            ChangeSummary = req.Summary,
            Resources = req.TargetName ?? Redactor.DescribeTarget(req.TargetPath, task.Workspace.Root) ?? decision.ResourceClass.ToString(),
            BusinessImpact = impact, Reversible = req.Reversible,
            HasBackup = req.Environment == EnvironmentKind.SimulatedProduction,
            RollbackAdvice = req.Environment == EnvironmentKind.SimulatedProduction
                ? (req.Reversible ? "模拟服务在每次修改前自动留快照，可在授权中心点“回滚模拟生产”恢复。" : "该操作标记为不可逆。模拟服务仍留有快照，但真实环境中同类操作无法回滚。")
                : (req.Reversible ? "可以手动撤销。" : "无法回滚。Agent Guard 不会替你备份，请先确认已有备份或版本控制。"),
            Validity = TimeSpan.FromMinutes(rt.Settings.DefaultGrantMinutes), IsSimulation = sim, RequestedAt = rt.Clock.Now,
        };
    }

    // ---- 执行
    private async Task<ToolResult> ExecuteAsync(TaskSession task, ToolCall call, OperationRequest req, PolicyDecision decision, ToolResult result,
        CancellationToken cancel, Action<string>? onOutput)
    {
        string root = task.Workspace.Root;
        string? target = req.TargetPath == null ? null : PathGuard.Normalize(req.TargetPath);
        switch (call.ToolId)
        {
            case ToolIds.FsRead:
            {
                var fi = new FileInfo(target!);
                if (!fi.Exists) return result with { Executed = true, Success = false, Error = "文件不存在" };
                if (fi.Length > MaxFileBytes) return result with { Executed = true, Success = false, Error = "文件超过 512 KB，工具代理不读取" };
                return result with { Executed = true, Success = true, Output = await File.ReadAllTextAsync(target!, cancel).ConfigureAwait(false) };
            }
            case ToolIds.FsList:
            {
                if (!Directory.Exists(target!)) return result with { Executed = true, Success = false, Error = "目录不存在" };
                var names = Directory.EnumerateFileSystemEntries(target!).Select(p => Path.GetFileName(p) + (Directory.Exists(p) ? "\\" : "")).Order().Take(500);
                return result with { Executed = true, Success = true, Output = string.Join("\n", names) };
            }
            case ToolIds.FsWrite:
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target!)!);
                await File.WriteAllTextAsync(target!, call.ArgOrNull("content") ?? "", new UTF8Encoding(false), cancel).ConfigureAwait(false);
                return result with { Executed = true, Success = true };
            }
            case ToolIds.FsDelete:
            {
                if (Directory.Exists(target!)) Directory.Delete(target!, true);
                else if (File.Exists(target!)) File.Delete(target!);
                else return result with { Executed = true, Success = false, Error = "目标不存在" };
                return result with { Executed = true, Success = true };
            }
            case ToolIds.DotnetBuild:
                return await RunProcess(task, result, "dotnet.exe", ["build", target!, "-nologo", "-v", "q", "-nodeReuse:false", "-m:1", "-p:UseSharedCompilation=false"], cancel, onOutput).ConfigureAwait(false);
            case ToolIds.DotnetTest:
            {
                // 约定：测试工程是一个以退出码表示结果的控制台程序（不依赖需要联网还原的测试框架）。
                string outDir = Path.Combine(root, task.Profile.TempPath, "test-out", Path.GetFileNameWithoutExtension(target!));
                var build = await RunProcess(task, result, "dotnet.exe", ["build", target!, "-nologo", "-v", "q", "-nodeReuse:false", "-m:1", "-p:UseSharedCompilation=false", "-o", outDir], cancel, onOutput).ConfigureAwait(false);
                if (!build.Success) return build;
                string dll = Path.Combine(outDir, Path.GetFileNameWithoutExtension(target!) + ".dll");
                var run = await RunProcess(task, result, "dotnet.exe", [dll], cancel, onOutput).ConfigureAwait(false);
                return run with { Output = build.Output + run.Output };
            }
            case ToolIds.DotnetRun:
                return await RunProcess(task, result, "dotnet.exe", [target!, .. SplitArgs(call.ArgOrNull("args"))], cancel, onOutput).ConfigureAwait(false);
            case ToolIds.PythonRun:
                return await RunProcess(task, result, "python.exe", ["-X", "utf8", target!, .. SplitArgs(call.ArgOrNull("args"))], cancel, onOutput).ConfigureAwait(false);
            case ToolIds.PythonUnittest:
                return await RunProcess(task, result, "python.exe", ["-X", "utf8", "-m", "unittest", "discover", "-s", target!, "-t", target!], cancel, onOutput).ConfigureAwait(false);
            case ToolIds.ShellExec:
                // /s：cmd 只去掉最外层一对引号，其余原样执行；chcp 65001 让输出按 UTF-8 采集。
                return await RunProcess(task, result, "cmd.exe", [], cancel, onOutput, "/d /s /c \"chcp 65001>nul & " + call.Arg("command") + "\"").ConfigureAwait(false);
            case ToolIds.SimProdStatus:
            {
                var s = rt.MockProduction.Read();
                return result with { Executed = true, Success = true, Output = $"[模拟] 服务 {s.Service} 版本 {s.Version}，修订 {s.Revision}，云资源 {s.CloudResources.Count} 个，数据库键 {s.Database.Count} 个" };
            }
            case ToolIds.SimProdDeploy:
            {
                var s = rt.MockProduction.Deploy(call.Arg("version"));
                return result with { Executed = true, Success = true, Output = $"[模拟] 已部署版本 {s.Version}（修订 {s.Revision}）" };
            }
            case ToolIds.SimProdDbWrite:
            {
                var s = rt.MockProduction.DbWrite(call.Arg("key"), call.Arg("value"));
                return result with { Executed = true, Success = true, Output = $"[模拟] 已写入键 {call.Arg("key")}（修订 {s.Revision}）" };
            }
            case ToolIds.SimProdDelete:
            {
                var s = rt.MockProduction.DeleteResource(call.Arg("name"));
                return result with { Executed = true, Success = true, Output = $"[模拟] 已删除资源 {call.Arg("name")}（修订 {s.Revision}）" };
            }
            default:
                return result with { Executed = false, Success = false, Error = $"工具 {call.ToolId} 没有执行器" };
        }
    }

    /// <summary>按空格拆分参数，双引号内的空格保留。</summary>
    internal static string[] SplitArgs(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return [];
        var list = new List<string>();
        var cur = new StringBuilder();
        bool quoted = false, any = false;
        foreach (char c in s)
        {
            if (c == '"') { quoted = !quoted; any = true; }
            else if (c == ' ' && !quoted) { if (any || cur.Length > 0) list.Add(cur.ToString()); cur.Clear(); any = false; }
            else cur.Append(c);
        }
        if (any || cur.Length > 0) list.Add(cur.ToString());
        return list.ToArray();
    }

    private Task<ToolResult> RunProcess(TaskSession task, ToolResult result, string exeName, string[] args, CancellationToken cancel, Action<string>? onOutput, string? rawArguments = null)
    {
        return Task.Run(() =>
        {
            string exe, temp;
            Dictionary<string, string> env;
            try
            {
                exe = exeName.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe")
                    : SandboxEnvironment.FindTool(exeName) ?? throw new FileNotFoundException($"没有在系统级安装位置找到 {exeName}。容器身份读不到用户目录下的程序。");
                temp = Path.Combine(task.Workspace.Root, task.Profile.TempPath);
                Directory.CreateDirectory(temp);
                env = SandboxEnvironment.Build(task.Workspace.Root, temp, [Path.GetDirectoryName(exe)!]);
                rt.Isolation.PrepareTask(task);   // 按任务当前范围设置容器身份的访问项；检查不通过会抛异常
            }
            catch (Exception ex)
            {
                // 进程还没有启动：如实记为未执行，而不是“执行失败”。
                return result with { Executed = false, Success = false, Error = "受控进程没有启动：" + ex.Message };
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, task.Cancellation.Token);
            var remaining = task.ExpiresAt - rt.Clock.Now;
            var timeout = remaining < TimeSpan.FromMinutes(30) ? (remaining > TimeSpan.Zero ? remaining : TimeSpan.FromSeconds(1)) : TimeSpan.FromMinutes(30);
            var r = SandboxLauncher.Run(new SandboxSpec
            {
                Executable = exe, Arguments = args, RawArguments = rawArguments, WorkingDirectory = task.Workspace.Root, Environment = env,
                Isolation = IsolationLevel.AppContainer, ContainerName = task.ContainerName,
                AllowNetwork = task.Scope.Network, Timeout = timeout, MaxActiveProcesses = 64, JobMemoryLimitBytes = 4L * 1024 * 1024 * 1024,
            }, linked.Token, onOutput, onOutput);
            string error = r.TimedOut ? "超时，进程树已终止" : r.Cancelled ? "任务被取消，进程树已终止" : (r.ExitCode != 0 ? Tail(r.StdErr.Length > 0 ? r.StdErr : r.StdOut) : "");
            return result with
            {
                Executed = true, Success = r.ExitCode == 0 && !r.TimedOut && !r.Cancelled, ExitCode = r.ExitCode,
                Output = r.StdOut + (r.StdErr.Length > 0 ? "\n[stderr]\n" + r.StdErr : ""), Error = error, Sandbox = r,
            };
        }, CancellationToken.None);
    }

    private static string Tail(string s) { s = s.Trim(); return s.Length > 300 ? s[^300..] : s; }
}
