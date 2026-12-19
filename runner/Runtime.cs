using AgentGuard.Core;

namespace AgentGuard.Runner;

/// <summary>
/// 组合根：把策略引擎、任务管理、授权存储、审计日志、隔离管理和工具代理装到一起。
/// 桌面程序、命令行和实验室都通过它使用同一套组件，不存在“演示用的另一套逻辑”。
/// </summary>
public sealed class GuardRuntime : IDisposable
{
    public GuardHome Home { get; }
    public IClock Clock { get; }
    public GuardSettings Settings { get; private set; }
    public ProfileStore Profiles { get; }
    public ResourceCatalog Resources { get; }
    public GrantStore Grants { get; }
    /// <summary>授权签发权。只应交给授权通道（界面上的授权中心，或带标记的实验室脚本）。</summary>
    public ApprovalAuthority Authority { get; }
    public TaskManager Tasks { get; }
    public PolicyEngine Engine { get; }
    public AuditLog Audit { get; }
    public IsolationManager Isolation { get; }
    public ToolBroker Broker { get; }
    public MockProductionService MockProduction { get; }
    public WorkspaceStore Workspaces { get; }
    private bool _disposed;

    public GuardRuntime(GuardHome home, IClock? clock = null, bool? isolationEnabled = null)
    {
        Home = home;
        Clock = clock ?? new SystemClock();
        Settings = GuardSettings.Load(home);
        Audit = new AuditLog(home.AuditDir, Clock);
        Audit.Append(new AuditEvent { Type = AuditTypes.SessionStart, Summary = $"Agent Guard {ProductInfo.Version} 启动", Result = "ok" });

        Profiles = new ProfileStore(home.ProfilesDir);
        Resources = new ResourceCatalog(home.ResourcesFile);
        Grants = new GrantStore(Clock);
        Authority = Grants.TakeAuthority();
        Tasks = new TaskManager(Clock, Grants);
        Workspaces = new WorkspaceStore(home, Clock);
        Workspaces.Load();
        Isolation = new IsolationManager(home, isolationEnabled ?? Settings.AppContainerEnabled);
        MockProduction = new MockProductionService(home.MockProdDir);
        Engine = new PolicyEngine(Tasks, Grants, Resources, Profiles.Health, Isolation);
        Broker = new ToolBroker(this);
        ReloadPolicy(firstLoad: true);
        // 工作区里“代理层不让读”的文件，受控进程也不该读到：把同一套分类交给隔离管理器，由它加显式拒绝项。
        Isolation.FileProtectionFilter = ClassifyForContainer;

        Tasks.TaskChanged += OnTaskChanged;
        Grants.GrantChanged += OnGrantChanged;
        Audit.Append(new AuditEvent
        {
            Type = AuditTypes.ProtectionState, Result = Isolation.AppContainerAvailable ? "os-boundary-available" : "os-boundary-unavailable",
            Summary = "隔离状态：" + Isolation.Detail, Enforcement = (Isolation.AppContainerAvailable ? EnforcementKind.OsBoundary : EnforcementKind.NotEnforced).ToString(),
        });
    }

    public static GuardRuntime CreateDefault() => new(GuardHome.Resolve());

    private FileProtection ClassifyForContainer(string path, TaskSession task)
    {
        string? n = PathGuard.Normalize(path);
        if (n == null) return FileProtection.None; // 名字写法无法归类的文件：代理层会拒绝（AG-021），进程层不额外处理
        var cls = Resources.Classify(n, task.Workspace.Root);
        if (cls.Rule != null && cls.Rule.AllowedProfiles.Contains(task.Profile.Id, StringComparer.OrdinalIgnoreCase)) return FileProtection.None;
        if (cls.Sensitivity == Sensitivity.Secret || cls.Rule?.AccessMode == AccessMode.Deny || task.Profile.AlwaysProtected.Contains(cls.Class))
            return FileProtection.DenyAll;
        if (cls.Rule?.AccessMode == AccessMode.ReadOnly) return FileProtection.DenyWrite;
        return FileProtection.None;
    }

    /// <summary>重新加载权限模板与保护规则。失败时策略健康状态变为失败，受保护操作全部停止。</summary>
    public bool ReloadPolicy(bool firstLoad = false)
    {
        bool ok;
        try
        {
            ok = Profiles.Load(Clock);
            if (ok) Resources.Load();
        }
        catch (Exception ex)
        {
            // 任何异常都按加载失败处理（包括文件里出现 null 字段导致的空引用）：宁可全部停止，也不带着缺了一半的规则继续运行。
            Profiles.Health.MarkFailed("保护规则文件无法解析：" + ex.Message);
            ok = false;
        }
        Audit.Append(ok
            ? new AuditEvent { Type = firstLoad ? AuditTypes.PolicyLoaded : AuditTypes.PolicyChange, Result = "ok", Summary = firstLoad ? $"策略已加载：{Profiles.All.Count} 个模板，{Resources.All.Count} 条保护规则" : "策略已重新加载" }
            : new AuditEvent { Type = AuditTypes.PolicyError, Result = "failed", Summary = "策略加载失败，受保护操作已全部停止", ErrorSummary = Profiles.Health.Error });
        return ok;
    }

    public void UpdateSettings(GuardSettings settings)
    {
        Settings = settings;
        settings.Save(Home);
        Audit.Append(new AuditEvent { Type = AuditTypes.PolicyChange, Result = "ok", Summary = "设置已更新" });
    }

    /// <summary>用户明确同意后启用 AppContainer 隔离。</summary>
    public bool EnableIsolation()
    {
        bool ok = Isolation.Enable();
        UpdateSettings(Settings with { AppContainerEnabled = ok });
        Audit.Append(new AuditEvent
        {
            Type = AuditTypes.ProtectionState, Result = ok ? "os-boundary-available" : "os-boundary-unavailable",
            Summary = "用户启用隔离：" + Isolation.Detail, Enforcement = (ok ? EnforcementKind.OsBoundary : EnforcementKind.NotEnforced).ToString(),
        });
        return ok;
    }

    public int RemoveIsolation()
    {
        int n = Isolation.RemoveAll();
        UpdateSettings(Settings with { AppContainerEnabled = false });
        int left = Isolation.Leftovers;
        Audit.Append(new AuditEvent
        {
            Type = AuditTypes.ProtectionState, Result = "os-boundary-unavailable", Enforcement = EnforcementKind.NotEnforced.ToString(),
            Summary = $"已删除 {n} 个容器配置文件并收回登记的访问项" + (left > 0 ? $"；还有 {left} 项没有清理成功，可以再执行一次" : "；没有残留"),
        });
        return n;
    }

    /// <summary>删除当前用户下不属于本数据目录的 Agent Guard 容器配置文件（见 IsolationManager.RemoveOrphanProfiles）。</summary>
    public (int Found, int Removed)? RemoveOrphanIsolationProfiles()
    {
        var r = Isolation.RemoveOrphanProfiles();
        Audit.Append(new AuditEvent
        {
            Type = AuditTypes.ProtectionState, Result = "cleanup", Enforcement = EnforcementKind.NotEnforced.ToString(),
            Summary = r == null ? "清理残留的容器配置文件：系统接口不可用，无法列出"
                : $"清理残留的容器配置文件：找到 {r.Value.Found} 个，删除成功 {r.Value.Removed} 个",
        });
        return r;
    }

    /// <summary>代理接入点（MCP）。只有桌面程序会启动它；命令行和测试默认不启动。</summary>
    public Mcp.McpHost AgentHost => _agentHost ??= new Mcp.McpHost(this);
    private Mcp.McpHost? _agentHost;

    /// <summary>
    /// 紧急停止：先断开全部经 MCP 接入的代理（否则它们的下一次调用会开出新任务），再结束全部受控任务。
    /// 不会关闭代理程序本身；代理重新连上时仍受工作区开关约束，要彻底挡住请关闭工作区的“允许 AI 代理连接”。
    /// </summary>
    public (int Tasks, int Agents) EmergencyStop(string reason = "用户紧急停止")
    {
        int agents = 0;
        if (_agentHost != null)
            foreach (var s in _agentHost.Sessions) { _agentHost.Disconnect(s.SessionId); agents++; }
        int tasks = Tasks.EmergencyStopAll(reason);
        return (tasks, agents);
    }

    /// <summary>开关某个工作区的“允许 AI 代理连接”。这是用户的决定，由界面或命令行调用；MCP 连接方改不了它。</summary>
    public Workspace? SetAgentConnections(string workspaceId, bool allow)
    {
        var ws = Workspaces.Update(workspaceId, w => w with { AllowAgentConnections = allow });
        if (ws == null) return null;
        Audit.Append(new AuditEvent
        {
            Type = AuditTypes.WorkspaceChanged, Project = ws.Name, ProfileId = ws.DefaultProfileId, Simulated = false, Result = allow ? "agents-allowed" : "agents-blocked",
            Summary = allow ? $"用户允许 AI 代理经 MCP 连接工作区 {ws.Name}" : $"用户关闭了工作区 {ws.Name} 的 AI 代理连接",
        });
        if (!allow && _agentHost != null)
            foreach (var s in _agentHost.Sessions.Where(s => Workspaces.FindByNameOrId(s.WorkspaceRef)?.Id == ws.Id)) _agentHost.Disconnect(s.SessionId);
        return ws;
    }

    /// <summary>修改工作区默认使用的权限模板。已经连着的代理会在下一次调用时换用新模板的新任务。</summary>
    public Workspace? SetWorkspaceProfile(string workspaceId, string profileId)
    {
        if (Profiles.Find(profileId) == null) throw new ArgumentException($"权限模板不存在: {profileId}");
        var ws = Workspaces.Update(workspaceId, w => w with { DefaultProfileId = profileId });
        if (ws != null)
            Audit.Append(new AuditEvent { Type = AuditTypes.WorkspaceChanged, Project = ws.Name, ProfileId = profileId, Simulated = false, Result = "profile-changed", Summary = $"工作区 {ws.Name} 的权限模板改为 {profileId}" });
        return ws;
    }

    /// <summary>
    /// 把一个现有文件夹复制一份进来，作为新的受控工作区。原文件夹不会被修改，也不会被加任何访问项。
    /// 名字像凭据的文件、被保护规则覆盖的文件、符号链接和联接、.git 目录都不复制。
    /// </summary>
    public (Workspace Workspace, WorkspaceImportReport Report) ImportWorkspace(string sourceDir, string name, string profileId, CancellationToken cancel = default)
    {
        if (Profiles.Find(profileId) == null) throw new ArgumentException($"权限模板不存在: {profileId}");
        string src = PathGuard.Normalize(sourceDir) ?? throw new ArgumentException("源文件夹路径无法识别");
        if (!Directory.Exists(src)) throw new DirectoryNotFoundException("源文件夹不存在");
        string homeRoot = PathGuard.Normalize(Home.Root)!;
        if (WorkspaceImporter.TooBroad(src) is { } broad) throw new InvalidOperationException(broad);
        if (src.Equals(homeRoot, StringComparison.OrdinalIgnoreCase) || PathGuard.IsUnder(src, homeRoot) || PathGuard.IsUnder(homeRoot, src))
            throw new InvalidOperationException("不能导入 Agent Guard 自己的数据目录，或包含它的文件夹。");
        var ws = Workspaces.CreateTestWorkspace(name, profileId, importedFromName: Path.GetFileName(src.TrimEnd('\\')));
        WorkspaceImportReport report;
        try { report = WorkspaceImporter.Copy(src, ws.Root, Resources, cancel); }
        catch (Exception)
        {
            Workspaces.Remove(ws.Id);
            try { Directory.Delete(ws.Root, true); } catch (Exception) { }
            throw;
        }
        Audit.Append(new AuditEvent
        {
            Type = AuditTypes.WorkspaceAdded, Project = ws.Name, ProfileId = profileId, Simulated = false, Result = "imported",
            Summary = $"导入文件夹为工作区 {ws.Name}：复制 {report.CopiedFiles} 个文件；跳过凭据类 {report.SkippedSensitive} 个、隐藏目录 {report.SkippedHidden} 个、链接 {report.SkippedLinks} 个、过大 {report.SkippedTooLarge} 个" + (report.Truncated ? $"；{report.TruncatedReason}，没有复制完" : ""),
        });
        return (ws, report);
    }

    /// <summary>导入前的预览：统计会复制和会跳过什么，不复制任何文件。检查与真正导入时相同。</summary>
    public WorkspaceImportReport PreviewImport(string sourceDir, CancellationToken cancel = default)
    {
        string src = PathGuard.Normalize(sourceDir) ?? throw new ArgumentException("源文件夹路径无法识别");
        if (!Directory.Exists(src)) throw new DirectoryNotFoundException("源文件夹不存在");
        string homeRoot = PathGuard.Normalize(Home.Root)!;
        if (WorkspaceImporter.TooBroad(src) is { } broad) throw new InvalidOperationException(broad);
        if (src.Equals(homeRoot, StringComparison.OrdinalIgnoreCase) || PathGuard.IsUnder(src, homeRoot) || PathGuard.IsUnder(homeRoot, src))
            throw new InvalidOperationException("不能导入 Agent Guard 自己的数据目录，或包含它的文件夹。");
        return WorkspaceImporter.Plan(src, Resources, cancel);
    }

    public Workspace CreateWorkspace(string name, string profileId)
    {
        var ws = Workspaces.CreateTestWorkspace(name, profileId);
        Audit.Append(new AuditEvent { Type = AuditTypes.WorkspaceAdded, Project = ws.Name, ProfileId = profileId, Simulated = true, Result = "ok", Summary = $"新增测试工作区 {ws.Name}" });
        return ws;
    }

    public TaskSession StartTask(Workspace workspace, string profileId, AgentIdentity agent, string goal, TimeSpan? duration = null)
    {
        if (!Profiles.Health.Loaded) throw new InvalidOperationException("安全策略没有加载成功，不能创建任务：" + Profiles.Health.Error);
        var profile = Profiles.Find(profileId) ?? throw new ArgumentException($"权限模板不存在: {profileId}");
        // 本版本只管理 Agent Guard 数据目录里的测试工作区和实验室目录。清单文件被改成指向别处时，在这里拦住。
        string? root = PathGuard.Normalize(workspace.Root);
        if (root == null || !(PathGuard.IsUnder(root, PathGuard.Normalize(Home.WorkspacesDir)!) || PathGuard.IsUnder(root, PathGuard.Normalize(Home.LabDir)!)))
            throw new InvalidOperationException("工作区不在 Agent Guard 数据目录之内，本版本不为它创建任务。");
        return Tasks.StartTask(agent, workspace, profile, goal, duration);
    }

    /// <summary>经策略判定后创建子任务。返回子任务与被交集裁掉的申请项。</summary>
    public (SubtaskResult? Result, PolicyDecision Decision) SpawnSubtask(string parentTaskId, AgentIdentity agent, PermissionScope requested, string goal, TimeSpan? duration = null)
    {
        var parent = Tasks.Find(parentTaskId);
        var decision = Engine.Evaluate(new OperationRequest { TaskId = parentTaskId, ToolId = ToolIds.AgentSpawn, Action = ActionKind.SpawnSubagent, Summary = $"创建子任务：{goal}" });
        Audit.Append(new AuditEvent
        {
            Type = AuditTypes.Decision, TaskId = parentTaskId, AgentId = parent?.Agent.Id, Project = parent?.Workspace.Name, ProfileId = parent?.Profile.Id,
            ToolId = ToolIds.AgentSpawn, Action = ActionKind.SpawnSubagent.ToString(), Decision = decision.Decision.ToString(), RuleId = decision.RuleId,
            Simulated = parent?.Workspace.Simulated ?? true, Enforcement = decision.Enforcement.ToString(), Summary = decision.Reason, Result = decision.Permits ? "ok" : "not-executed",
        });
        if (!decision.Permits) return (null, decision);
        return (Tasks.SpawnSubtask(parentTaskId, agent, requested, goal, duration), decision);
    }

    private void OnTaskChanged(TaskSession t, string what)
    {
        switch (what)
        {
            case "started" or "spawned":
                Audit.Append(new AuditEvent
                {
                    Type = AuditTypes.TaskStart, TaskId = t.TaskId, ParentTaskId = t.ParentTaskId, AgentId = t.Agent.Id, Project = t.Workspace.Name, ProfileId = t.Profile.Id,
                    StartedAt = t.StartedAt, Simulated = t.Workspace.Simulated, Result = "ok",
                    Summary = (t.IsSubtask ? "子任务开始：" : "任务开始：") + t.Goal + $"｜有效期至 {t.ExpiresAt:u}｜工具 {t.Scope.Tools.Count} 个",
                });
                break;
            case "ended":
                bool released = Isolation.ReleaseTask(t);
                if (!released)
                    Audit.Append(new AuditEvent
                    {
                        Type = AuditTypes.ProtectionState, TaskId = t.TaskId, Project = t.Workspace.Name, Result = "cleanup-incomplete", Simulated = t.Workspace.Simulated,
                        Summary = "任务结束时容器访问项没有全部收回；该任务的进程已被终止，残留项可在“设置 → 隔离环境 → 移除隔离配置”里清理",
                    });
                Audit.Append(new AuditEvent
                {
                    Type = AuditTypes.TaskEnd, TaskId = t.TaskId, ParentTaskId = t.ParentTaskId, AgentId = t.Agent.Id, Project = t.Workspace.Name, ProfileId = t.Profile.Id,
                    StartedAt = t.StartedAt, EndedAt = t.EndedAt, Simulated = t.Workspace.Simulated, Result = t.State.ToString(), Summary = "任务结束：" + t.EndReason,
                });
                break;
            case "scope-reduced":
                string acl = "隔离未启用，没有需要同步的容器访问项";
                if (Isolation.AppContainerAvailable)
                {
                    try { Isolation.PrepareTask(t); acl = "容器访问项已按新范围重新设置"; }
                    catch (Exception ex)
                    {
                        // 按新范围设置失败：把这个任务的访问项全部收回。任务之后的受控进程读不到工作区，宁可不可用也不保留旧范围。
                        bool clean = Isolation.RevokeTask(t);
                        acl = (clean ? "按新范围设置访问项失败，已收回该任务的全部容器访问项" : "按新范围设置访问项失败，且旧访问项没有全部收回") + "（" + ex.Message + "）";
                    }
                }
                Audit.Append(new AuditEvent
                {
                    Type = AuditTypes.PolicyChange, TaskId = t.TaskId, AgentId = t.Agent.Id, Project = t.Workspace.Name, ProfileId = t.Profile.Id,
                    Simulated = t.Workspace.Simulated, Result = "ok", Summary = "任务范围被用户收窄；" + acl,
                });
                break;
        }
    }

    private void OnGrantChanged(Grant g, string what)
    {
        // 签发也留记录：谁、以什么方式批准了什么范围，都能在日志里查到（包括不经授权窗口直接签发的情况）。
        if (what == "issued")
            Audit.Append(new AuditEvent
            {
                Type = AuditTypes.GrantIssued, TaskId = g.TaskId, Result = g.Id,
                Summary = $"授权 {g.Id} 签发：{g.Mode}，签发者 {g.IssuedBy}" + (g.ScriptedApprover ? "（脚本代替用户）" : "") + $"，到期 {g.ExpiresAt:u}，范围：{g.ScopeSummary}",
            });
        if (what == "revoked")
            Audit.Append(new AuditEvent { Type = AuditTypes.GrantRevoked, TaskId = g.TaskId, Result = g.Id, Summary = $"授权 {g.Id} 失效：{g.RevokedReason}" });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _agentHost?.Dispose(); } catch (Exception) { }
        Tasks.EmergencyStopAll("Agent Guard 退出");
        Audit.Append(new AuditEvent { Type = AuditTypes.SessionEnd, Summary = "Agent Guard 正常退出", Result = "ok" });
    }
}
