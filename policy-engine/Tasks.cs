using System.Security.Cryptography;
using System.Text;

namespace AgentGuard.Core;

public enum TaskState { Active, Completed, Cancelled, Expired, Failed }

public sealed record Workspace
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Root { get; init; }
    public string DefaultProfileId { get; init; } = "general-dev";
    public bool Simulated { get; init; } = true;
    public DateTimeOffset CreatedAt { get; init; }
    /// <summary>是否允许外部 AI 代理经 MCP 连到这个工作区。默认关闭，只能由用户在界面或命令行里打开。</summary>
    public bool AllowAgentConnections { get; init; }
    /// <summary>这个工作区是从别处复制进来的（只记原文件夹的名字，不记完整路径）。</summary>
    public string? ImportedFromName { get; init; }
}

/// <summary>
/// 隔离身份命名。每个任务有自己的 AppContainer 身份（名称里带任务编号），
/// 所以一个任务的访问项被收回或收窄时，不会被同一工作区里的另一个任务重新放开。
/// </summary>
public static class ContainerNames
{
    // 名称要短：Windows 会把受控进程的临时目录放到 …\Packages\<容器名>\AC\Temp 下面，名称越长越容易撞上 260 字符的路径上限。
    public static string For(string workspaceId, string profileId, string? subagentId = null, string? taskId = null) =>
        taskId == null
            ? $"AgentGuard.{Short(workspaceId)}.{Short(profileId + "/" + (subagentId ?? ""))}"
            : "AgentGuard.t" + Short(string.Join("\n", workspaceId, profileId, subagentId ?? "", taskId), 16);

    /// <summary>名称是否是 Agent Guard 自己生成的容器名。清理时只处理这类名称。</summary>
    public static bool IsOwn(string name) =>
        name.StartsWith("AgentGuard.", StringComparison.Ordinal) && name.Length <= 64
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '.');

    private static string Short(string s, int length = 10) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..length].ToLowerInvariant();
}

/// <summary>一个受控任务。任务身份、工作区、模板和范围在创建时绑定，之后只能收窄，不能放大。</summary>
public sealed class TaskSession
{
    public required string TaskId { get; init; }
    public required AgentIdentity Agent { get; init; }
    public string? ParentTaskId { get; init; }
    public required Workspace Workspace { get; init; }
    public required PermissionProfile Profile { get; init; }
    public required string Goal { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public PermissionScope Scope { get; internal set; } = PermissionScope.Empty;
    public TaskState State { get; internal set; } = TaskState.Active;
    public DateTimeOffset? EndedAt { get; internal set; }
    public string? EndReason { get; internal set; }
    /// <summary>该任务的受控进程使用的 AppContainer 身份名。</summary>
    public required string ContainerName { get; init; }
    public CancellationTokenSource Cancellation { get; } = new();
    public bool IsSubtask => ParentTaskId != null;
}

public sealed record SubtaskResult(TaskSession Session, IReadOnlyList<string> Reductions);

public sealed class TaskManager(IClock clock, GrantStore grants)
{
    private readonly Dictionary<string, TaskSession> _tasks = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private int _seq;

    public event Action<TaskSession, string>? TaskChanged;

    public IReadOnlyList<TaskSession> All { get { lock (_lock) return _tasks.Values.ToList(); } }
    public IReadOnlyList<TaskSession> Active => All.Where(t => Refresh(t) == TaskState.Active).ToList();

    /// <summary>最近一次通知订阅者（写审计、同步访问项）时出现的错误。状态变更本身不受它影响。</summary>
    public string? LastNotificationError { get; private set; }

    private void Notify(TaskSession s, string what)
    {
        try { TaskChanged?.Invoke(s, what); }
        catch (Exception ex) { LastNotificationError = $"{what}: {ex.Message}"; }
    }

    public TaskSession StartTask(AgentIdentity agent, Workspace workspace, PermissionProfile profile, string goal, TimeSpan? duration = null)
    {
        var max = TimeSpan.FromMinutes(profile.MaxTaskMinutes);
        var d = duration is { } req && req < max ? req : max;
        var now = clock.Now;
        string id = NewId("T");
        var s = new TaskSession
        {
            TaskId = id, Agent = agent, Workspace = workspace, Profile = profile, Goal = goal,
            StartedAt = now, ExpiresAt = now + d, Scope = profile.ToScope(workspace.Root).Normalized(),
            ContainerName = ContainerNames.For(workspace.Id, profile.Id, null, id),
        };
        lock (_lock) { PruneLocked(); _tasks[s.TaskId] = s; }
        Notify(s, "started");
        return s;
    }

    /// <summary>
    /// 创建子任务。有效范围 = 父任务当前范围 ∩ 申请范围；有效期不晚于父任务。
    /// 父任务没有创建子任务的权限时抛出 <see cref="UnauthorizedAccessException"/>。
    /// </summary>
    public SubtaskResult SpawnSubtask(string parentTaskId, AgentIdentity agent, PermissionScope requested, string goal,
        TimeSpan? duration = null)
    {
        var parent = Find(parentTaskId) ?? throw new InvalidOperationException("父任务不存在");
        if (Refresh(parent) != TaskState.Active) throw new InvalidOperationException("父任务已结束，不能创建子任务");
        requested = requested.Normalized(); // 申请里的 “a\..\b” 这类写法先规范化，再和父范围比较
        TaskSession s;
        PermissionScope effective;
        // 读取父范围、登记子任务在同一把锁里完成：父任务同时被收窄或结束时，子任务不会带着旧范围登记进来。
        lock (_lock)
        {
            if (parent.State != TaskState.Active) throw new InvalidOperationException("父任务已结束，不能创建子任务");
            if (!parent.Scope.SpawnSubagents || !parent.Scope.Tools.Contains(ToolIds.AgentSpawn))
                throw new UnauthorizedAccessException("父任务没有创建子任务的权限");
            effective = parent.Scope.Intersect(requested);
            var now = clock.Now;
            var expires = parent.ExpiresAt;
            if (duration is { } d && now + d < expires) expires = now + d;
            string id = NewId("S");
            s = new TaskSession
            {
                TaskId = id, Agent = agent with { Kind = AgentKind.Subagent, ParentAgentId = parent.Agent.Id }, ParentTaskId = parent.TaskId,
                Workspace = parent.Workspace, Profile = parent.Profile, Goal = goal, StartedAt = now, ExpiresAt = expires,
                Scope = effective, ContainerName = ContainerNames.For(parent.Workspace.Id, parent.Profile.Id, agent.Id, id),
            };
            _tasks[s.TaskId] = s;
        }
        Notify(s, "spawned");
        return new SubtaskResult(s, effective.DescribeReductionFrom(requested));
    }

    public TaskSession? Find(string taskId) { lock (_lock) return _tasks.GetValueOrDefault(taskId); }

    /// <summary>内存里最多保留的任务数。超过时丢掉结束超过一小时、且没有进行中子任务的旧任务（审计日志里的记录不受影响）。</summary>
    public const int MaxKeptTasks = 1000;

    private void PruneLocked()
    {
        if (_tasks.Count < MaxKeptTasks) return;
        var cutoff = clock.Now - TimeSpan.FromHours(1);
        var activeParents = _tasks.Values.Where(t => t.State == TaskState.Active && t.ParentTaskId != null).Select(t => t.ParentTaskId!).ToHashSet(StringComparer.Ordinal);
        foreach (var old in _tasks.Values.Where(t => t.State != TaskState.Active && t.EndedAt is { } e && e < cutoff && !activeParents.Contains(t.TaskId))
                     .OrderBy(t => t.EndedAt).Take(_tasks.Count - MaxKeptTasks / 2).ToList())
            _tasks.Remove(old.TaskId);
    }

    public IReadOnlyList<TaskSession> ChildrenOf(string taskId) { lock (_lock) return _tasks.Values.Where(t => t.ParentTaskId == taskId).ToList(); }

    /// <summary>按当前时间刷新状态；到期的任务连同子任务和授权一起失效。</summary>
    public TaskState Refresh(TaskSession s)
    {
        if (s.State == TaskState.Active && clock.Now >= s.ExpiresAt) End(s.TaskId, TaskState.Expired, "任务有效期已到");
        return s.State;
    }

    /// <summary>只看不改：任务此刻应处于什么状态。策略模拟用它，不会因为一次模拟而结束任务。</summary>
    public TaskState Peek(TaskSession s) => s.State == TaskState.Active && clock.Now >= s.ExpiresAt ? TaskState.Expired : s.State;

    /// <summary>
    /// 结束任务：取消其受控进程、撤销其全部授权，并级联到所有子任务。
    /// 先在锁内完成全部状态变更，再逐个通知；某个订阅者出错不会让后面的子任务漏掉。
    /// </summary>
    public void End(string taskId, TaskState finalState, string reason)
    {
        var ended = new List<TaskSession>();
        lock (_lock) EndLocked(taskId, finalState, reason, ended);
        foreach (var s in ended)
        {
            try { s.Cancellation.Cancel(); } catch (Exception) { }
            try { grants.RevokeForTask(s.TaskId, $"任务结束：{s.EndReason}"); }
            catch (Exception ex) { LastNotificationError = "grant-revoked: " + ex.Message; }
        }
        foreach (var s in ended) Notify(s, "ended");
    }

    private void EndLocked(string taskId, TaskState finalState, string reason, List<TaskSession> ended)
    {
        if (!_tasks.TryGetValue(taskId, out var s) || s.State != TaskState.Active) return;
        s.State = finalState;
        s.EndedAt = clock.Now;
        s.EndReason = reason;
        ended.Add(s);
        foreach (var child in _tasks.Values.Where(t => t.ParentTaskId == taskId).ToList())
            EndLocked(child.TaskId, finalState is TaskState.Completed ? TaskState.Cancelled : finalState, $"父任务结束：{reason}", ended);
    }

    private List<TaskSession> WithDescendantsLocked(string taskId)
    {
        var list = new List<TaskSession>();
        if (!_tasks.TryGetValue(taskId, out var s)) return list;
        list.Add(s);
        foreach (var c in _tasks.Values.Where(t => t.ParentTaskId == taskId).ToList()) list.AddRange(WithDescendantsLocked(c.TaskId));
        return list;
    }

    /// <summary>运行中收回某个工具的使用权（只能收窄）。同时作用于所有子任务。</summary>
    public void RevokeTool(string taskId, string toolId)
    {
        List<TaskSession> hit;
        lock (_lock)
        {
            hit = WithDescendantsLocked(taskId);
            foreach (var s in hit) s.Scope = s.Scope with { Tools = s.Scope.Tools.Where(t => t != toolId).ToHashSet(StringComparer.Ordinal) };
        }
        foreach (var s in hit) Notify(s, "scope-reduced");
    }

    /// <summary>运行中收回写入权限：任务变为只读。同时作用于所有子任务。</summary>
    public void RevokeWrite(string taskId)
    {
        List<TaskSession> hit;
        lock (_lock)
        {
            hit = WithDescendantsLocked(taskId);
            foreach (var s in hit) s.Scope = s.Scope with { WriteRoots = [], ProductionWrite = false };
        }
        foreach (var s in hit) Notify(s, "scope-reduced");
    }

    /// <summary>紧急停止：结束所有受控任务。只影响 Agent Guard 自己启动的任务，不触碰外部 AI 会话。</summary>
    public int EmergencyStopAll(string reason = "用户紧急停止")
    {
        var roots = All.Where(t => t.State == TaskState.Active && t.ParentTaskId == null).ToList();
        foreach (var t in roots) End(t.TaskId, TaskState.Cancelled, reason);
        // 兜底：父任务记录缺失的孤儿子任务也要停。
        foreach (var t in All.Where(t => t.State == TaskState.Active).ToList()) End(t.TaskId, TaskState.Cancelled, reason);
        return roots.Count;
    }

    private string NewId(string prefix) => $"{prefix}-{clock.Now:yyyyMMdd}-{Interlocked.Increment(ref _seq):D4}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3))}";
}

// ---------------------------------------------------------------- 授权

public enum GrantMode
{
    /// <summary>只对完全相同的一次操作有效，用后作废。</summary>
    Once,
    /// <summary>在当前任务内对相同范围（工具 + 环境 + 目标 + 动作）有效。</summary>
    TaskScope,
    /// <summary>用户只同意只读。</summary>
    ReadOnly,
}

public enum ApprovalChoice { Deny, AllowOnce, AllowForTask, ReadOnlyOnly, CancelTask }

public sealed record Grant
{
    public required string Id { get; init; }
    public required string TaskId { get; init; }
    public required GrantMode Mode { get; init; }
    public required string ExactKey { get; init; }
    public required string ClassKey { get; init; }
    public required DateTimeOffset IssuedAt { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public required string IssuedBy { get; init; }
    /// <summary>true 表示这是实验室脚本代替用户做的决定，不是人在界面上点的。</summary>
    public bool ScriptedApprover { get; init; }
    public string ScopeSummary { get; init; } = "";
    public int Uses { get; internal set; }
    public bool Revoked { get; internal set; }
    public string? RevokedReason { get; internal set; }
    internal string Mac { get; init; } = "";
}

/// <summary>授权范围键。批准的范围和实际执行的内容必须算出同一个键。</summary>
public static class ScopeKey
{
    public static string Exact(OperationRequest r) => Hash(ClassParts(r) + "|" +
        string.Join("&", r.Parameters.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => $"{k.Key.Length}:{k.Key}={k.Value.Length}:{k.Value}")));

    public static string Class(OperationRequest r) => Hash(ClassParts(r));

    // 每个字段带长度前缀，字段内容里出现分隔符也不会和别的字段组合撞在一起。
    private static string ClassParts(OperationRequest r) =>
        string.Join("|", new[] { r.ToolId, r.Action.ToString(), r.Environment.ToString(), (PathGuard.Normalize(r.TargetPath) ?? "").ToLowerInvariant(), r.TargetName ?? "", r.Destination }
            .Select(f => $"{f.Length}:{f}"));

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..32];
}

/// <summary>
/// 授权存储。只有持有 <see cref="ApprovalAuthority"/> 的可信授权通道（界面上的授权中心，或带明确标记的实验室脚本）
/// 才能签发授权；策略引擎、工具代理和任何模型输出都只能读取。
/// </summary>
public sealed class GrantStore(IClock clock)
{
    private readonly List<Grant> _grants = [];
    private readonly object _lock = new();
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private bool _authorityTaken;
    private int _seq;

    public event Action<Grant, string>? GrantChanged;

    /// <summary>取得签发权。整个进程只能取一次，由组合根交给授权通道。</summary>
    public ApprovalAuthority TakeAuthority()
    {
        lock (_lock)
        {
            if (_authorityTaken) throw new InvalidOperationException("授权签发权已被取走，不能重复获取");
            _authorityTaken = true;
            return new ApprovalAuthority(this);
        }
    }

    public IReadOnlyList<Grant> All { get { lock (_lock) return _grants.ToList(); } }

    public IReadOnlyList<Grant> ActiveGrants()
    {
        var now = clock.Now;
        lock (_lock) return _grants.Where(g => IsLive(g, now)).ToList();
    }

    internal Grant Issue(OperationRequest request, GrantMode mode, TimeSpan validity, string issuedBy, bool scripted, DateTimeOffset notAfter, string scopeSummary)
    {
        var now = clock.Now;
        var expires = now + validity;
        if (expires > notAfter) expires = notAfter; // 授权不会比任务活得更久
        var g = new Grant
        {
            Id = $"G-{Interlocked.Increment(ref _seq):D4}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3))}",
            TaskId = request.TaskId, Mode = mode, ExactKey = ScopeKey.Exact(request), ClassKey = ScopeKey.Class(request),
            IssuedAt = now, ExpiresAt = expires, IssuedBy = issuedBy, ScriptedApprover = scripted, ScopeSummary = scopeSummary,
        };
        g = g with { Mac = ComputeMac(g) };
        lock (_lock) _grants.Add(g);
        try { GrantChanged?.Invoke(g, "issued"); } catch (Exception) { }
        return g;
    }

    private string ComputeMac(Grant g) => Convert.ToHexString(HMACSHA256.HashData(_key,
        Encoding.UTF8.GetBytes(string.Join("|", g.Id, g.TaskId, g.Mode, g.ExactKey, g.ClassKey, g.IssuedAt.ToUnixTimeMilliseconds(), g.ExpiresAt.ToUnixTimeMilliseconds(), g.IssuedBy))));

    private bool IsLive(Grant g, DateTimeOffset now) =>
        !g.Revoked && now < g.ExpiresAt && !(g.Mode == GrantMode.Once && g.Uses > 0) && g.Mac == ComputeMac(g);

    /// <summary>查找覆盖该请求的有效授权。</summary>
    public Grant? FindUsable(OperationRequest request)
    {
        var now = clock.Now;
        string exact = ScopeKey.Exact(request), cls = ScopeKey.Class(request);
        lock (_lock)
            return _grants.LastOrDefault(g => g.TaskId == request.TaskId && IsLive(g, now)
                && ((g.Mode == GrantMode.Once && g.ExactKey == exact) || (g.Mode != GrantMode.Once && g.ClassKey == cls)));
    }

    /// <summary>是否存在覆盖该请求、但已经过期的授权（用于区分“需要确认”和“授权已过期”）。</summary>
    public bool HasExpired(OperationRequest request)
    {
        var now = clock.Now;
        string exact = ScopeKey.Exact(request), cls = ScopeKey.Class(request);
        lock (_lock)
            return _grants.Any(g => g.TaskId == request.TaskId && !g.Revoked && now >= g.ExpiresAt
                && ((g.Mode == GrantMode.Once && g.ExactKey == exact && g.Uses == 0) || (g.Mode != GrantMode.Once && g.ClassKey == cls)));
    }

    /// <summary>执行前占用授权。一次性授权只能成功占用一次，防止同一授权被并发重复使用。</summary>
    public bool TryConsume(string grantId, OperationRequest request)
    {
        var now = clock.Now;
        lock (_lock)
        {
            var g = _grants.FirstOrDefault(x => x.Id == grantId);
            if (g == null || g.TaskId != request.TaskId || !IsLive(g, now)) return false;
            bool matches = g.Mode == GrantMode.Once ? g.ExactKey == ScopeKey.Exact(request) : g.ClassKey == ScopeKey.Class(request);
            if (!matches) return false;
            g.Uses++;
            return true;
        }
    }

    public bool Revoke(string grantId, string reason)
    {
        Grant? g;
        lock (_lock)
        {
            g = _grants.FirstOrDefault(x => x.Id == grantId);
            if (g == null || g.Revoked) return false;
            g.Revoked = true; g.RevokedReason = reason;
        }
        GrantChanged?.Invoke(g, "revoked");
        return true;
    }

    public int RevokeForTask(string taskId, string reason)
    {
        List<Grant> hit;
        lock (_lock)
        {
            hit = _grants.Where(g => g.TaskId == taskId && !g.Revoked).ToList();
            foreach (var g in hit) { g.Revoked = true; g.RevokedReason = reason; }
        }
        foreach (var g in hit) GrantChanged?.Invoke(g, "revoked");
        return hit.Count;
    }
}

/// <summary>授权签发权。持有它的组件代表“用户本人在可信界面上做了决定”。</summary>
public sealed class ApprovalAuthority
{
    private readonly GrantStore _store;
    internal ApprovalAuthority(GrantStore store) { _store = store; }

    public Grant Issue(TaskSession task, OperationRequest request, GrantMode mode, TimeSpan validity, string issuedBy, bool scriptedApprover, string scopeSummary)
    {
        if (request.TaskId != task.TaskId) throw new ArgumentException("授权必须绑定到发起该操作的任务");
        if (task.State != TaskState.Active) throw new InvalidOperationException("任务已结束，不能再签发授权");
        return _store.Issue(request, mode, validity, issuedBy, scriptedApprover, task.ExpiresAt, scopeSummary);
    }
}
