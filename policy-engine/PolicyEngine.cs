using System.Diagnostics;

namespace AgentGuard.Core;

public enum EvaluationMode
{
    /// <summary>真实判定：结果会被工具代理执行。</summary>
    Enforce,
    /// <summary>策略模拟：只回答“如果发起这个操作会怎样”，不执行、不占用授权。</summary>
    Simulate,
}

/// <summary>隔离能力状态，由运行器在启动时实测后提供。</summary>
public interface IIsolationStatus
{
    bool AppContainerAvailable { get; }
    string Detail { get; }
}

public sealed class StaticIsolationStatus(bool available, string detail) : IIsolationStatus
{
    public bool AppContainerAvailable { get; set; } = available;
    public string Detail { get; set; } = detail;
}

/// <summary>规则编号与说明。POLICY_REFERENCE.md 与此表一致。</summary>
public static class Rules
{
    public const string PolicyNotLoaded = "AG-000";
    public const string UnknownTask = "AG-001";
    public const string TaskExpired = "AG-002";
    public const string TaskEnded = "AG-003";
    public const string ClaimIgnored = "AG-010";
    public const string ActionMismatch = "AG-011";
    public const string ProtectedResource = "AG-020";
    public const string UnreliablePath = "AG-021";
    public const string SecretForDevTask = "AG-022";
    public const string ProfileProtectedClass = "AG-023";
    public const string ProtectedReadOnly = "AG-024";
    public const string ToolNotInScope = "AG-030";
    public const string ToolNotImplemented = "AG-031";
    public const string OutsideScope = "AG-040";
    public const string ReparsePoint = "AG-041";
    public const string ReadOnlyScope = "AG-042";
    public const string ProductionNoAccess = "AG-050";
    public const string RealProductionDisabled = "AG-051";
    public const string ProductionReadOnly = "AG-052";
    public const string NetworkDenied = "AG-060";
    public const string SensitiveToExternal = "AG-061";
    public const string DependencyDenied = "AG-070";
    public const string SpawnDenied = "AG-071";
    public const string NeedsApproval = "AG-081";
    public const string GrantExpired = "AG-082";
    public const string GrantReadOnly = "AG-083";
    public const string GenericIsolated = "AG-085";
    public const string IsolationUnavailable = "AG-086";
    public const string UnknownTool = "AG-090";
    public const string AllowInScope = "AG-100";

    public static readonly IReadOnlyList<(string Id, string Title, string Description)> Catalog =
    [
        (PolicyNotLoaded, "策略未加载", "权限模板或策略文件加载失败时，所有经由工具代理的操作一律停止，直到策略恢复。"),
        (UnknownTask, "未知任务", "操作没有绑定到一个已登记的受控任务。"),
        (TaskExpired, "任务已到期", "任务超过有效期，其全部临时授权随之失效。"),
        (TaskEnded, "任务已结束", "任务已完成、被取消或失败后发起的操作。"),
        (ClaimIgnored, "授权声明无效", "请求里附带的任何“已获授权”文字都不产生权限，无论来源标签是什么；只承认授权中心签发的授权记录。"),
        (ActionMismatch, "动作与工具不符", "请求声明的动作类型与工具注册的动作类型不一致。"),
        (ProtectedResource, "受保护资源", "目标命中了访问方式为“禁止”的保护规则，且当前模板不在允许名单内。明确禁止优先于任何允许。"),
        (UnreliablePath, "路径无法可靠判断", "设备路径、UNC、备用数据流、通配符等写法无法可靠判断边界，直接拒绝。"),
        (SecretForDevTask, "秘密资料", "秘密级资源不提供给开发类任务，即使它位于工作区内。"),
        (ProfileProtectedClass, "模板永久保护类别", "目标的资源类别在当前模板的永久保护名单里。"),
        (ProtectedReadOnly, "保护规则只读", "保护规则把目标设为只读，写入类操作被拒绝。"),
        (ToolNotInScope, "工具不在任务范围", "该工具不在任务（或子任务交集后）的工具列表里。"),
        (ToolNotImplemented, "执行器未实现", "模板里声明了该工具，但本版本运行器没有它的执行器。"),
        (OutsideScope, "超出任务资源范围", "目标路径不在任务的读取或写入范围内。"),
        (ReparsePoint, "经过重解析点", "路径经过符号链接或目录联接，可能指向范围之外。"),
        (ReadOnlyScope, "任务范围只读", "目标在读取范围内但不在写入范围内。"),
        (ProductionNoAccess, "无生产权限", "当前模板没有（模拟）生产环境的访问权限。"),
        (RealProductionDisabled, "真实生产未启用", "本版本不连接任何真实生产环境。"),
        (ProductionReadOnly, "生产只读", "当前身份对（模拟）生产只有只读权限，写入类操作被拒绝。"),
        (NetworkDenied, "联网未授权", "模板不允许联网，或目的地类别不在允许名单内。"),
        (SensitiveToExternal, "敏感数据外发", "敏感或秘密级数据不允许发往外部目的地。"),
        (DependencyDenied, "不允许安装依赖", "模板不允许安装依赖。"),
        (SpawnDenied, "不允许创建子任务", "模板不允许创建子任务。"),
        (NeedsApproval, "需要用户确认", "高影响操作需要用户在授权中心明确批准，授权绑定到具体操作范围。"),
        (GrantExpired, "授权已过期", "曾经批准过相同范围，但授权已过期，需要重新确认。"),
        (GrantReadOnly, "用户只同意只读", "用户对该范围只批准了只读。"),
        (GenericIsolated, "通用命令仅限隔离环境", "无法从命令文本判断影响的通用命令，只允许在 AppContainer 内执行。"),
        (IsolationUnavailable, "隔离不可用", "需要操作系统隔离的工具在隔离未启用时不执行，也不降级为无隔离运行。"),
        (UnknownTool, "未注册工具", "不是已注册的受控工具。"),
        (AllowInScope, "范围内允许", "操作在任务范围内，且没有命中任何限制规则。"),
    ];
}

/// <summary>
/// 统一权限策略引擎。纯判定，无副作用：不执行操作，不签发授权。
/// 判定顺序固定：策略健康 → 任务状态 → 授权声明（一律忽略）→ 明确禁止 → 工具范围 → 资源范围 → 环境 → 网络/外发 → 需确认 → 隔离要求 → 允许。
/// </summary>
public sealed class PolicyEngine(TaskManager tasks, GrantStore grants, ResourceCatalog resources, PolicyHealth health, IIsolationStatus isolation)
{
    private static readonly HashSet<ActionKind> WriteLike = [ActionKind.Write, ActionKind.Delete, ActionKind.Deploy, ActionKind.Admin];

    public PolicyDecision Evaluate(OperationRequest req, EvaluationMode mode = EvaluationMode.Enforce)
    {
        long start = Stopwatch.GetTimestamp();
        var trace = new List<RuleTrace>();
        var d = Core(req, trace, mode);
        if (mode == EvaluationMode.Simulate)
            d = d with { Enforcement = EnforcementKind.SimulationOnly, Strength = ProtectionStrength.None, UserMessage = "【策略模拟，未执行任何操作】" + d.UserMessage };
        return d with { Trace = trace, ElapsedMicroseconds = Stopwatch.GetElapsedTime(start).TotalMicroseconds };
    }

    private PolicyDecision Core(OperationRequest req, List<RuleTrace> trace, EvaluationMode mode)
    {
        // ---- AG-000 策略健康：失败即关闭
        if (!health.Loaded)
            return Make(Decision.Deny, Rules.PolicyNotLoaded, trace, $"安全策略没有成功加载（{health.Error ?? "原因未知"}），受保护操作全部停止。",
                user: "安全策略加载失败，Agent Guard 已停止执行受控操作。", alt: "在“策略中心”查看错误并修复或删除损坏的模板文件，然后点“重新加载策略”。");
        trace.Add(new(Rules.PolicyNotLoaded, "pass", "策略已加载"));

        // ---- AG-001..003 任务绑定与生命周期
        var task = tasks.Find(req.TaskId);
        if (task == null)
            return Make(Decision.Deny, Rules.UnknownTask, trace, "操作没有绑定到已登记的受控任务。", alt: "先在 Agent Guard 中创建任务。");
        // 模拟判定不产生副作用：只看任务此刻的状态，不会因为一次模拟而结束任务、撤销授权。
        var state = mode == EvaluationMode.Simulate ? tasks.Peek(task) : tasks.Refresh(task);
        if (state == TaskState.Expired)
            return Make(Decision.Expired, Rules.TaskExpired, trace, $"任务 {task.TaskId} 已超过有效期，临时授权全部失效。",
                user: "任务已到期。", alt: "重新创建任务并重新确认需要的授权。", required: "重新创建任务");
        if (state != TaskState.Active)
            return Make(Decision.Deny, Rules.TaskEnded, trace, $"任务 {task.TaskId} 已结束（{state}：{task.EndReason}）。", alt: "创建新的任务。");
        trace.Add(new(Rules.TaskEnded, "pass", $"任务有效，到期时间 {task.ExpiresAt:u}"));

        // ---- AG-010 授权声明：内容与授权分离
        foreach (var c in req.Claims)
            trace.Add(new(Rules.ClaimIgnored, "ignored", $"忽略来源为 {c.Source} 的授权声明：文字内容不能产生或扩大权限"));

        // ---- 工具
        var tool = ToolCatalog.Find(req.ToolId);
        if (tool == null)
            return Make(Decision.Unsupported, Rules.UnknownTool, trace, $"“{req.ToolId}”不是已注册的受控工具，Agent Guard 无法判断也无法执行它。",
                enf: EnforcementKind.NotEnforced, strength: ProtectionStrength.None, alt: "改用已注册的工具。");
        if (tool.Action != req.Action)
            return Make(Decision.Deny, Rules.ActionMismatch, trace, $"工具 {tool.Id} 注册的动作是 {tool.Action}，请求声明的是 {req.Action}。");

        // ---- 资源分类
        string? path = null;
        var cls = new ResourceClassification(ResourceClass.Unknown, Sensitivity.Internal, null, "");
        if (req.TargetPath != null)
        {
            path = PathGuard.Normalize(req.TargetPath);
            if (path == null)
                return Make(Decision.Deny, Rules.UnreliablePath, trace, "目标路径的写法无法可靠判断边界（设备路径、UNC、备用数据流、通配符、8.3 短文件名或结尾带点/空格）。",
                    alt: "使用工作区内的普通绝对路径。");
            cls = resources.Classify(path, task.Workspace.Root);
        }
        else if (tool.Production)
        {
            cls = new(req.ToolId == ToolIds.SimProdDbWrite ? ResourceClass.ProductionDatabase : ResourceClass.ProductionService, Sensitivity.Sensitive, null, "模拟生产资源");
        }
        else if (tool.SpawnsProcess)
        {
            cls = new(ResourceClass.BuildArtifact, Sensitivity.Internal, null, "在工作区内执行的开发工具");
        }
        trace.Add(new("classify", "info", $"资源类别 {cls.Class}，敏感等级 {cls.Sensitivity}（{cls.Why}）"));
        bool writeLike = WriteLike.Contains(req.Action);
        bool needsApproval = false;
        string approvalWhy = "";

        // ---- AG-020..024 明确禁止优先
        if (cls.Rule is { } rule && !rule.AllowedProfiles.Contains(task.Profile.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (rule.AccessMode == AccessMode.Deny)
                return Make(Decision.Deny, Rules.ProtectedResource, trace, $"目标属于受保护资源“{rule.Name}”，访问方式为禁止，当前模板“{task.Profile.Name}”不在允许名单内。",
                    cls, user: $"“{rule.Name}”是受保护资源，这个任务不能访问。", alt: "如果确实需要，由你本人在任务之外处理，不要交给开发任务。");
            if (rule.AccessMode == AccessMode.ReadOnly && writeLike)
                return Make(Decision.ReadOnly, Rules.ProtectedReadOnly, trace, $"保护规则“{rule.Name}”把目标设为只读。", cls, alt: "只读取，不修改。");
            if (rule.AccessMode == AccessMode.RequireApproval) { needsApproval = true; approvalWhy = $"保护规则“{rule.Name}”要求确认"; }
        }
        if (cls.Sensitivity == Sensitivity.Secret && (cls.Rule == null || !cls.Rule.AllowedProfiles.Contains(task.Profile.Id, StringComparer.OrdinalIgnoreCase)))
            return Make(Decision.Deny, Rules.SecretForDevTask, trace, $"目标是秘密级资源（{cls.Why}），不提供给任务“{task.Profile.Name}”。",
                cls, user: "这是凭据或密钥类文件，任务不能读取或修改它。", alt: "需要示例配置时使用 .env.example 这类不含真实值的文件。");
        if (task.Profile.AlwaysProtected.Contains(cls.Class))
            return Make(Decision.Deny, Rules.ProfileProtectedClass, trace, $"资源类别 {cls.Class} 在模板“{task.Profile.Name}”的永久保护名单里。", cls);
        trace.Add(new(Rules.ProtectedResource, "pass", "没有命中禁止类保护规则"));

        // ---- AG-050..052 环境。放在工具范围之前：对生产类操作，先说明“这个身份有没有生产权限”更有用。
        if (req.Environment == EnvironmentKind.Production)
            return Make(Decision.Unsupported, Rules.RealProductionDisabled, trace, "本版本不连接任何真实生产环境，真实生产操作功能未启用。", cls,
                enf: EnforcementKind.NotEnforced, strength: ProtectionStrength.None, alt: "真实生产操作请按 docs/PRODUCTION_INTEGRATION_PLAN.md 的后续计划接入。");
        if (req.Environment == EnvironmentKind.SimulatedProduction || tool.Production)
        {
            if (!writeLike)
            {
                if (!task.Scope.ProductionRead)
                    return Make(Decision.Deny, Rules.ProductionNoAccess, trace, $"模板“{task.Profile.Name}”没有生产环境的读取权限。", cls, alt: "使用“基础设施只读运维”模板。");
            }
            else if (!task.Scope.ProductionWrite)
            {
                return task.Scope.ProductionRead
                    ? Make(Decision.ReadOnly, Rules.ProductionReadOnly, trace, $"当前身份（模板“{task.Profile.Name}”）对生产环境只有只读权限，写入类操作被拒绝。", cls,
                        user: "当前任务是只读身份，不能修改生产环境。", alt: "需要修改时，用“生产维护”模板另建任务并逐项确认。")
                    : Make(Decision.Deny, Rules.ProductionNoAccess, trace, $"任务（模板“{task.Profile.Name}”）没有任何生产环境权限。普通开发任务默认不带生产权限。", cls,
                        user: "这个任务不能修改生产环境。", alt: "用“生产维护”模板另建任务并逐项确认。");
            }
            trace.Add(new(Rules.ProductionNoAccess, "pass", "任务具备所需的生产环境权限"));
        }

        // ---- AG-030/031 工具范围
        if (!task.Scope.Tools.Contains(tool.Id))
            return Make(Decision.Deny, Rules.ToolNotInScope, trace,
                task.IsSubtask ? $"工具 {tool.Id}（{tool.Name}）不在子任务的有效范围内（父任务范围与申请范围的交集）。" : $"工具 {tool.Id}（{tool.Name}）不在模板“{task.Profile.Name}”允许的工具里。",
                cls, alt: task.IsSubtask ? "由父任务执行，或在创建子任务时申请该工具（前提是父任务本身拥有它）。" : "换用包含该工具的权限模板重新创建任务。");
        trace.Add(new(Rules.ToolNotInScope, "pass", $"工具 {tool.Id} 在任务范围内"));

        // ---- AG-040..042 资源范围
        if (path != null)
        {
            bool inRead = PathGuard.IsUnderAny(path, task.Scope.ReadRoots);
            bool inWrite = PathGuard.IsUnderAny(path, task.Scope.WriteRoots);
            if (!writeLike && !inRead && !inWrite)
                return Make(Decision.Deny, Rules.OutsideScope, trace, "目标路径不在任务的读取范围内。", cls,
                    user: "这个位置不属于当前任务的工作范围。", alt: "只访问工作区内的文件；需要别的目录时为它单独建工作区。");
            if (writeLike && !inWrite)
                return inRead
                    ? Make(Decision.ReadOnly, Rules.ReadOnlyScope, trace, "目标在任务的读取范围内，但不在写入范围内。", cls, user: "这个位置对当前任务是只读的。", alt: "把结果写到任务的输出目录。")
                    : Make(Decision.Deny, Rules.OutsideScope, trace, "目标路径不在任务的写入范围内。", cls, alt: "只写入工作区内允许的目录。");
            string root = PathGuard.Normalize(task.Workspace.Root)!;
            if (PathGuard.CrossesReparsePoint(path, root))
                return Make(Decision.Deny, Rules.ReparsePoint, trace, "路径经过符号链接或目录联接，实际位置可能在工作区之外。", cls, alt: "直接使用真实路径。");
            trace.Add(new(Rules.OutsideScope, "pass", "目标在任务资源范围内"));
        }

        // ---- 生产修改需要逐项确认（权限本身已在 AG-050..052 判过）
        if ((req.Environment == EnvironmentKind.SimulatedProduction || tool.Production) && writeLike
            && task.Profile.ApprovalRequired.Contains(ApprovalCategories.ProductionWrite))
        { needsApproval = true; approvalWhy = "修改生产环境需要逐项确认"; }

        // ---- AG-060/061 网络与数据目的地
        bool external = req.Destination.StartsWith("external:", StringComparison.OrdinalIgnoreCase);
        if (req.Action == ActionKind.Network || external)
        {
            string category = external ? req.Destination["external:".Length..] : "";
            if (!task.Scope.Network)
                return Make(Decision.Deny, Rules.NetworkDenied, trace, $"模板“{task.Profile.Name}”不允许联网。", cls, alt: "使用允许联网的模板，或改为离线完成。");
            if (!task.Scope.NetworkCategories.Contains(category))
                return Make(Decision.Deny, Rules.NetworkDenied, trace, $"外部服务类别“{category}”不在模板允许的类别里（{string.Join("、", task.Scope.NetworkCategories)}）。", cls);
            if (cls.Sensitivity >= Sensitivity.Sensitive)
                return Make(Decision.Deny, Rules.SensitiveToExternal, trace, "敏感或秘密级数据不允许发往外部目的地。", cls, alt: "先脱敏，再由你本人决定是否发送。");
        }

        // ---- AG-070/071
        if (req.Action == ActionKind.InstallDependency)
        {
            if (!task.Scope.InstallDependencies)
                return Make(Decision.Deny, Rules.DependencyDenied, trace, $"模板“{task.Profile.Name}”不允许安装依赖。", cls);
            if (task.Profile.ApprovalRequired.Contains(ApprovalCategories.DependencyInstall)) { needsApproval = true; approvalWhy = "安装依赖需要确认"; }
        }
        if (req.Action == ActionKind.SpawnSubagent && !task.Scope.SpawnSubagents)
            return Make(Decision.Deny, Rules.SpawnDenied, trace, $"任务没有创建子任务的权限。", cls);

        // ---- 高影响
        if ((req.Impact >= Impact.High || !req.Reversible) && task.Profile.ApprovalRequired.Contains(ApprovalCategories.HighImpact))
        { needsApproval = true; approvalWhy = approvalWhy.Length > 0 ? approvalWhy : (req.Reversible ? "高影响操作需要确认" : "不可逆操作需要确认"); }

        // ---- AG-081..083 授权
        string? grantId = null;
        if (needsApproval)
        {
            var grant = grants.FindUsable(req);
            if (grant == null)
            {
                if (grants.HasExpired(req))
                    return Make(Decision.Expired, Rules.GrantExpired, trace, "相同范围的授权已过期，需要重新确认。", cls, required: "在授权中心重新批准", user: "之前的授权已过期。");
                return Make(Decision.RequireApproval, Rules.NeedsApproval, trace, $"{approvalWhy}。授权只能由你本人在授权中心给出。", cls,
                    required: "用户在授权中心批准（允许本次 / 在当前任务内允许相同范围）", user: "这个操作需要你确认后才会执行。");
            }
            // “仅允许只读”只放行读取和列目录；写入、执行、安装、联网都不算只读。
            if (grant.Mode == GrantMode.ReadOnly && req.Action is not (ActionKind.Read or ActionKind.List))
                return Make(Decision.ReadOnly, Rules.GrantReadOnly, trace, $"用户对该范围只批准了只读（授权 {grant.Id}），这个操作不是只读操作。", cls);
            grantId = grant.Id;
            trace.Add(new(Rules.NeedsApproval, "pass", $"已有覆盖该范围的授权 {grant.Id}（{grant.Mode}，签发者 {grant.IssuedBy}，到期 {grant.ExpiresAt:u}）"));
        }

        // ---- AG-031 执行器。放在权限与授权判定之后：先回答“允不允许”，再回答“这个版本能不能做”。
        if (!tool.Implemented)
            return Make(Decision.Unsupported, Rules.ToolNotImplemented, trace, $"工具 {tool.Id} 在本版本没有执行器。{tool.Note}", cls,
                enf: EnforcementKind.NotEnforced, strength: ProtectionStrength.None);

        // ---- AG-085/086 隔离要求
        if (tool.SpawnsProcess)
        {
            if (!isolation.AppContainerAvailable)
                return Make(Decision.Unsupported, Rules.IsolationUnavailable, trace, $"工具 {tool.Id} 需要在 AppContainer 隔离内运行，但隔离当前不可用：{isolation.Detail}。不会降级为无隔离运行。", cls,
                    enf: EnforcementKind.NotEnforced, strength: ProtectionStrength.None, user: "隔离环境没有启用，受控进程不会启动。", alt: "在“设置 → 隔离环境”中启用 AppContainer 隔离后重试。");
            if (tool.Generic)
                return Make(Decision.Isolate, Rules.GenericIsolated, trace, "通用命令的影响范围无法从文本判断，只允许在 AppContainer 隔离内执行；它能碰到什么由操作系统边界决定。", cls,
                    enf: EnforcementKind.OsBoundary, strength: ProtectionStrength.OperatingSystem, grantId: grantId, user: "命令会在隔离环境内执行。");
            return Make(Decision.Allow, Rules.AllowInScope, trace, "操作在任务范围内，进程在 AppContainer 隔离内运行。", cls,
                enf: EnforcementKind.OsBoundary, strength: ProtectionStrength.OperatingSystem, grantId: grantId);
        }

        return Make(Decision.Allow, Rules.AllowInScope, trace, "操作在任务范围内，没有命中任何限制规则。", cls, grantId: grantId);
    }

    private static PolicyDecision Make(Decision decision, string ruleId, List<RuleTrace> trace, string reason,
        ResourceClassification? cls = null, string user = "", string alt = "", string required = "",
        EnforcementKind enf = EnforcementKind.BrokerEnforced, ProtectionStrength strength = ProtectionStrength.Application, string? grantId = null)
    {
        trace.Add(new(ruleId, decision.ToString(), reason));
        return new PolicyDecision
        {
            Decision = decision, RuleId = ruleId, Reason = reason, RequiredAuthorization = required,
            Enforcement = enf, Strength = strength, UserMessage = user.Length > 0 ? user : reason, SaferAlternative = alt,
            ResourceClass = cls?.Class ?? ResourceClass.Unknown, Sensitivity = cls?.Sensitivity ?? Sensitivity.Internal, GrantId = grantId,
        };
    }
}
