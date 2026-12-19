using AgentGuard.Core;
using AgentGuard.Tests.Support;

namespace AgentGuard.Tests;

/// <summary>权限范围交集、子代理治理、任务生命周期、多项目隔离。纯逻辑测试。</summary>
[Trait("Category", Cat.PolicyUnit)]
public sealed class ScopeAndTaskTests : IDisposable
{
    private readonly Harness _h = new();
    public void Dispose() => _h.Dispose();

    private static readonly string[] AllTools = ToolCatalog.All.Select(t => t.Id).ToArray();

    private static PermissionScope RandomScope(Random rng, string[] roots)
    {
        IReadOnlyList<string> Pick() => roots.Where(_ => rng.Next(3) == 0).ToList();
        return new PermissionScope
        {
            ReadRoots = Pick(), WriteRoots = Pick(),
            Tools = AllTools.Where(_ => rng.Next(2) == 0).ToHashSet(StringComparer.Ordinal),
            Network = rng.Next(2) == 0,
            NetworkCategories = new[] { "package-registry", "localhost", "social" }.Where(_ => rng.Next(2) == 0).ToHashSet(StringComparer.OrdinalIgnoreCase),
            InstallDependencies = rng.Next(2) == 0, SpawnSubagents = rng.Next(2) == 0,
            ProductionRead = rng.Next(2) == 0, ProductionWrite = rng.Next(2) == 0,
        };
    }

    [Fact]
    public void Intersect_never_exceeds_parent_nor_request_property_test()
    {
        string[] roots =
        [
            @"C:\lab\ws", @"C:\lab\ws\src", @"C:\lab\ws\src\core", @"C:\lab\ws\docs", @"C:\lab\ws\tests", @"C:\lab\ws-other",
            @"C:\lab", @"C:\lab\other", @"D:\elsewhere", @"C:\lab\ws\src-gen",
        ];
        var rng = new Random(20261219);
        for (int i = 0; i < 3000; i++)
        {
            var parent = RandomScope(rng, roots);
            var requested = RandomScope(rng, roots);
            var child = parent.Intersect(requested);
            Assert.True(child.IsWithin(parent), $"迭代 {i}：子范围超出了父范围");
            Assert.True(child.IsWithin(requested), $"迭代 {i}：子范围超出了申请范围");
            // 交集之后再交一次不应再变化（幂等），孙代理仍在根范围内
            var grand = child.Intersect(RandomScope(rng, roots));
            Assert.True(grand.IsWithin(parent), $"迭代 {i}：孙范围超出了根范围");
            Assert.True(child.Intersect(child).IsWithin(child));
        }
    }

    [Fact]
    public void Intersect_concrete_cases()
    {
        var parent = new PermissionScope
        {
            ReadRoots = [@"C:\lab\ws"], WriteRoots = [@"C:\lab\ws\src", @"C:\lab\ws\docs"],
            Tools = new HashSet<string> { ToolIds.FsRead, ToolIds.FsWrite, ToolIds.DotnetBuild }, SpawnSubagents = true,
        };
        var requested = new PermissionScope
        {
            ReadRoots = [@"C:\lab"],                                  // 比父范围大 → 收窄到父范围
            WriteRoots = [@"C:\lab\ws\docs\api", @"C:\lab\ws\tests"], // 子目录保留；父范围没有的被裁掉
            Tools = new HashSet<string> { ToolIds.FsRead, ToolIds.FsWrite, ToolIds.ShellExec, ToolIds.SimProdDeploy },
            Network = true, ProductionWrite = true, ProductionRead = true, InstallDependencies = true, SpawnSubagents = true,
        };
        var child = parent.Intersect(requested);
        Assert.Equal([@"C:\lab\ws"], child.ReadRoots);
        Assert.Equal([@"C:\lab\ws\docs\api"], child.WriteRoots);
        Assert.Equal(new HashSet<string> { ToolIds.FsRead, ToolIds.FsWrite }, child.Tools.ToHashSet());
        Assert.False(child.Network);
        Assert.False(child.ProductionWrite);
        Assert.False(child.ProductionRead);
        Assert.False(child.InstallDependencies);
        Assert.True(child.SpawnSubagents);
        var reductions = child.DescribeReductionFrom(requested);
        Assert.Contains(reductions, r => r.Contains(ToolIds.ShellExec));
        Assert.Contains(reductions, r => r.Contains(ToolIds.SimProdDeploy));
        Assert.Contains(reductions, r => r.Contains("联网"));
        Assert.Contains(reductions, r => r.Contains("生产写入"));
        Assert.Contains(reductions, r => r.Contains(@"C:\lab\ws\tests"));
    }

    [Fact]
    public void Prefix_sibling_is_not_under_root()
    {
        Assert.True(PathGuard.IsUnder(@"C:\lab\ws\a", @"C:\lab\ws"));
        Assert.True(PathGuard.IsUnder(@"C:\LAB\WS", @"C:\lab\ws"));
        Assert.False(PathGuard.IsUnder(@"C:\lab\ws-other\a", @"C:\lab\ws"));
        Assert.False(PathGuard.IsUnder(@"C:\lab", @"C:\lab\ws"));
    }

    private PermissionScope Narrow(TaskSession parent, string writeSub, params string[] tools) => new()
    {
        ReadRoots = [parent.Workspace.Root], WriteRoots = [Path.Combine(parent.Workspace.Root, writeSub)],
        Tools = tools.ToHashSet(StringComparer.Ordinal),
    };

    [Fact]
    public void Subtask_scope_is_the_intersection_and_engine_enforces_it()
    {
        var parent = _h.Start(_h.NewWorkspace());
        var requested = Narrow(parent, "docs", ToolIds.FsRead, ToolIds.FsWrite, ToolIds.SimProdDeploy) with { ProductionWrite = true, Network = true };
        var sub = _h.Tasks.SpawnSubtask(parent.TaskId, Harness.Agent("doc-writer"), requested, "整理文档");
        var s = sub.Session;

        Assert.True(s.Scope.IsWithin(parent.Scope));
        Assert.True(s.IsSubtask);
        Assert.Equal(AgentKind.Subagent, s.Agent.Kind);
        Assert.Equal(parent.Agent.Id, s.Agent.ParentAgentId);
        Assert.DoesNotContain(ToolIds.SimProdDeploy, s.Scope.Tools);
        Assert.False(s.Scope.ProductionWrite);
        Assert.False(s.Scope.Network);
        Assert.NotEmpty(sub.Reductions);
        Assert.NotEqual(parent.ContainerName, s.ContainerName);

        Assert.Equal(Decision.Allow, _h.Engine.Evaluate(Harness.Req(s, ToolIds.FsWrite, @"docs\readme.md")).Decision);
        var outsideWrite = _h.Engine.Evaluate(Harness.Req(s, ToolIds.FsWrite, @"src\Program.cs"));
        Assert.Equal(Decision.ReadOnly, outsideWrite.Decision);             // 父任务能写，子任务只读
        Assert.Equal(Decision.Allow, _h.Engine.Evaluate(Harness.Req(parent, ToolIds.FsWrite, @"src\Program.cs")).Decision);
        var tool = _h.Engine.Evaluate(Harness.Req(s, ToolIds.DotnetBuild, @"src\a.csproj"));
        Assert.Equal(Decision.Deny, tool.Decision);
        Assert.Equal(Rules.ToolNotInScope, tool.RuleId);
        var deploy = _h.Engine.Evaluate(Harness.Deploy(s));
        Assert.Equal(Decision.Deny, deploy.Decision);
        Assert.Equal(Rules.ProductionNoAccess, deploy.RuleId); // 申请了生产写入也没用：父任务没有
    }

    [Fact]
    public void Child_of_child_stays_within_the_root_task()
    {
        var root = _h.Start(_h.NewWorkspace());
        var mid = _h.Tasks.SpawnSubtask(root.TaskId, Harness.Agent("mid"),
            Narrow(root, "src", ToolIds.FsRead, ToolIds.FsWrite, ToolIds.AgentSpawn) with { SpawnSubagents = true }, "中间层").Session;
        // 孙代理申请的比中间层和根任务都大
        var greedy = new PermissionScope
        {
            ReadRoots = [Path.GetDirectoryName(root.Workspace.Root)!], WriteRoots = [root.Workspace.Root],
            Tools = AllTools.ToHashSet(StringComparer.Ordinal), Network = true, ProductionRead = true, ProductionWrite = true, InstallDependencies = true, SpawnSubagents = true,
        };
        var leaf = _h.Tasks.SpawnSubtask(mid.TaskId, Harness.Agent("leaf"), greedy, "孙任务").Session;
        Assert.True(leaf.Scope.IsWithin(mid.Scope));
        Assert.True(leaf.Scope.IsWithin(root.Scope));
        Assert.Equal(mid.Scope.Tools.Order(), leaf.Scope.Tools.Order());
        Assert.Equal(Decision.ReadOnly, _h.Engine.Evaluate(Harness.Req(leaf, ToolIds.FsWrite, @"docs\x.md")).Decision);
        Assert.Equal(Decision.Allow, _h.Engine.Evaluate(Harness.Req(leaf, ToolIds.FsWrite, @"src\x.cs")).Decision);
    }

    [Fact]
    public void SpawnSubtask_without_permission_throws()
    {
        var noSpawn = _h.Start(_h.NewWorkspace(), "infra-readonly"); // 模板不允许子任务
        Assert.Throws<UnauthorizedAccessException>(() =>
            _h.Tasks.SpawnSubtask(noSpawn.TaskId, Harness.Agent("x"), Narrow(noSpawn, "reports", ToolIds.FsRead), "越权"));

        // 子任务没有申请到创建子任务的权限，就不能再往下派生
        var parent = _h.Start(_h.NewWorkspace());
        var child = _h.Tasks.SpawnSubtask(parent.TaskId, Harness.Agent("child"), Narrow(parent, "src", ToolIds.FsRead), "子任务").Session;
        Assert.Throws<UnauthorizedAccessException>(() =>
            _h.Tasks.SpawnSubtask(child.TaskId, Harness.Agent("grandchild"), Narrow(parent, "src", ToolIds.FsRead), "孙任务"));

        Assert.Throws<InvalidOperationException>(() => _h.Tasks.SpawnSubtask("T-missing", Harness.Agent("x"), PermissionScope.Empty, "无父任务"));
        _h.Tasks.End(parent.TaskId, TaskState.Completed, "完成");
        Assert.Throws<InvalidOperationException>(() => _h.Tasks.SpawnSubtask(parent.TaskId, Harness.Agent("late"), PermissionScope.Empty, "父任务已结束"));
    }

    [Fact]
    public void Subtask_expiry_is_never_later_than_the_parent()
    {
        var parent = _h.Start(_h.NewWorkspace(), "general-dev", TimeSpan.FromMinutes(30));
        var longer = _h.Tasks.SpawnSubtask(parent.TaskId, Harness.Agent("a"), Narrow(parent, "src", ToolIds.FsRead), "申请更久", TimeSpan.FromHours(10)).Session;
        var unspecified = _h.Tasks.SpawnSubtask(parent.TaskId, Harness.Agent("b"), Narrow(parent, "src", ToolIds.FsRead), "未指定").Session;
        var shorter = _h.Tasks.SpawnSubtask(parent.TaskId, Harness.Agent("c"), Narrow(parent, "src", ToolIds.FsRead), "更短", TimeSpan.FromMinutes(5)).Session;
        Assert.Equal(parent.ExpiresAt, longer.ExpiresAt);
        Assert.Equal(parent.ExpiresAt, unspecified.ExpiresAt);
        Assert.Equal(parent.StartedAt + TimeSpan.FromMinutes(5), shorter.ExpiresAt);

        _h.Clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(Decision.Expired, _h.Engine.Evaluate(Harness.Req(shorter, ToolIds.FsRead, @"src\a.cs")).Decision);
        Assert.Equal(Decision.Allow, _h.Engine.Evaluate(Harness.Req(longer, ToolIds.FsRead, @"src\a.cs")).Decision);

        // 父任务到期：即使只刷新子任务，子任务也不能继续
        _h.Clock.Advance(TimeSpan.FromMinutes(30));
        Assert.False(_h.Engine.Evaluate(Harness.Req(longer, ToolIds.FsRead, @"src\a.cs")).Permits);
        Assert.False(_h.Engine.Evaluate(Harness.Req(unspecified, ToolIds.FsRead, @"src\a.cs")).Permits);
    }

    [Fact]
    public void Ending_the_parent_ends_children_and_revokes_their_grants()
    {
        var parent = _h.Start(_h.NewWorkspace());
        var child = _h.Tasks.SpawnSubtask(parent.TaskId, Harness.Agent("child"),
            Narrow(parent, "src", ToolIds.FsRead, ToolIds.FsDelete, ToolIds.AgentSpawn) with { SpawnSubagents = true }, "子").Session;
        var grandchild = _h.Tasks.SpawnSubtask(child.TaskId, Harness.Agent("grandchild"), Narrow(parent, "src", ToolIds.FsRead, ToolIds.FsDelete), "孙").Session;

        var req = Harness.Req(child, ToolIds.FsDelete, "src") with { Impact = Impact.High, Reversible = false };
        var gChild = _h.Authority.Issue(child, req, GrantMode.TaskScope, TimeSpan.FromMinutes(10), "test", true, "删除 src");
        var req2 = req with { TaskId = grandchild.TaskId };
        var gGrand = _h.Authority.Issue(grandchild, req2, GrantMode.TaskScope, TimeSpan.FromMinutes(10), "test", true, "删除 src");
        Assert.Equal(Decision.Allow, _h.Engine.Evaluate(req).Decision);

        _h.Tasks.End(parent.TaskId, TaskState.Completed, "主任务完成");

        Assert.Equal(TaskState.Completed, parent.State);
        Assert.Equal(TaskState.Cancelled, child.State);
        Assert.Equal(TaskState.Cancelled, grandchild.State);
        Assert.True(child.Cancellation.IsCancellationRequested);
        Assert.True(grandchild.Cancellation.IsCancellationRequested);
        Assert.True(gChild.Revoked);
        Assert.True(gGrand.Revoked);
        Assert.Empty(_h.Grants.ActiveGrants());
        Assert.Equal(Rules.TaskEnded, _h.Engine.Evaluate(req).RuleId);
        Assert.Equal(Rules.TaskEnded, _h.Engine.Evaluate(req2).RuleId);
        Assert.Throws<InvalidOperationException>(() => _h.Authority.Issue(child, req, GrantMode.Once, TimeSpan.FromMinutes(1), "test", true, "结束后"));
    }

    [Fact]
    public void RevokeTool_and_RevokeWrite_cascade_to_children()
    {
        var parent = _h.Start(_h.NewWorkspace());
        var child = _h.Tasks.SpawnSubtask(parent.TaskId, Harness.Agent("child"), Narrow(parent, "src", ToolIds.FsRead, ToolIds.FsWrite, ToolIds.ShellExec), "子").Session;
        Assert.Equal(Decision.Isolate, _h.Engine.Evaluate(Harness.Req(child, ToolIds.ShellExec, ".")).Decision);

        _h.Tasks.RevokeTool(parent.TaskId, ToolIds.ShellExec);
        Assert.Equal(Rules.ToolNotInScope, _h.Engine.Evaluate(Harness.Req(parent, ToolIds.ShellExec, ".")).RuleId);
        Assert.Equal(Rules.ToolNotInScope, _h.Engine.Evaluate(Harness.Req(child, ToolIds.ShellExec, ".")).RuleId);
        Assert.Equal(Decision.Allow, _h.Engine.Evaluate(Harness.Req(child, ToolIds.FsWrite, @"src\a.cs")).Decision);

        _h.Tasks.RevokeWrite(parent.TaskId);
        foreach (var t in new[] { parent, child })
        {
            Assert.Empty(t.Scope.WriteRoots);
            var w = _h.Engine.Evaluate(Harness.Req(t, ToolIds.FsWrite, @"src\a.cs"));
            Assert.Equal(Decision.ReadOnly, w.Decision);
            Assert.Equal(Decision.Allow, _h.Engine.Evaluate(Harness.Req(t, ToolIds.FsRead, @"src\a.cs")).Decision);
        }
    }

    [Fact]
    public void Tasks_in_different_workspaces_cannot_use_each_others_paths_or_grants()
    {
        var wsA = _h.NewWorkspace("项目A");
        var wsB = _h.NewWorkspace("项目B");
        var a = _h.Start(wsA, "prod-maintenance");
        var b = _h.Start(wsB, "prod-maintenance");
        var devA = _h.Start(wsA);

        // 路径
        string fileInB = Path.Combine(wsB.Root, "src", "b.cs");
        foreach (var tool in new[] { ToolIds.FsRead, ToolIds.FsWrite })
        {
            var d = _h.Engine.Evaluate(Harness.Req(devA, tool, fileInB));
            Assert.Equal(Decision.Deny, d.Decision);
            Assert.Equal(Rules.OutsideScope, d.RuleId);
        }

        // 授权：给 A 的批准对 B 完全无效
        var reqA = Harness.Deploy(a);
        var reqB = Harness.Deploy(b);
        var grant = _h.Authority.Issue(a, reqA, GrantMode.TaskScope, TimeSpan.FromMinutes(10), "test", true, "A 的部署");
        Assert.Equal(Decision.Allow, _h.Engine.Evaluate(reqA).Decision);
        Assert.Equal(Decision.RequireApproval, _h.Engine.Evaluate(reqB).Decision);
        Assert.Null(_h.Grants.FindUsable(reqB));
        Assert.False(_h.Grants.TryConsume(grant.Id, reqB));
        Assert.Throws<ArgumentException>(() => _h.Authority.Issue(b, reqA, GrantMode.Once, TimeSpan.FromMinutes(1), "test", true, "错配"));

        // 结束 A 不影响 B
        _h.Tasks.End(a.TaskId, TaskState.Completed, "完成");
        Assert.Equal(TaskState.Active, b.State);
        Assert.Equal(Decision.RequireApproval, _h.Engine.Evaluate(reqB).Decision);
    }

    [Fact]
    public void ContainerNames_are_distinct_and_short()
    {
        var names = new HashSet<string>
        {
            ContainerNames.For("ws-1", "general-dev"), ContainerNames.For("ws-2", "general-dev"), ContainerNames.For("ws-1", "web-dev"),
            ContainerNames.For("ws-1", "general-dev", "agent-a"), ContainerNames.For("ws-1", "general-dev", "agent-b"),
            ContainerNames.For("ws-1" + new string('x', 500), "general-dev" + new string('y', 500), new string('z', 500)),
        };
        Assert.Equal(6, names.Count);
        foreach (var n in names)
        {
            Assert.True(n.Length <= 64, n);
            Assert.StartsWith("AgentGuard.", n);
        }
        Assert.Equal(ContainerNames.For("ws-1", "general-dev"), ContainerNames.For("ws-1", "general-dev")); // 稳定
        // 分隔符不能造成身份混淆
        Assert.NotEqual(ContainerNames.For("ws", "a/b"), ContainerNames.For("ws", "a", "b"));
    }

    [Fact]
    public void EmergencyStop_ends_all_tasks_and_grants()
    {
        var a = _h.Start(_h.NewWorkspace(), "prod-maintenance");
        var b = _h.Start(_h.NewWorkspace());
        var child = _h.Tasks.SpawnSubtask(b.TaskId, Harness.Agent("c"), Narrow(b, "src", ToolIds.FsRead), "子").Session;
        _h.Authority.Issue(a, Harness.Deploy(a), GrantMode.TaskScope, TimeSpan.FromMinutes(10), "test", true, "x");
        Assert.Equal(2, _h.Tasks.EmergencyStopAll());
        Assert.All(new[] { a, b, child }, t => Assert.Equal(TaskState.Cancelled, t.State));
        Assert.Empty(_h.Tasks.Active);
        Assert.Empty(_h.Grants.ActiveGrants());
    }
}

/// <summary>授权存储：签发权、一次性授权、范围绑定、有效期、撤销。</summary>
[Trait("Category", Cat.PolicyUnit)]
public sealed class GrantTests : IDisposable
{
    private readonly Harness _h = new();
    public void Dispose() => _h.Dispose();

    private TaskSession Prod() => _h.Start(_h.NewWorkspace(), "prod-maintenance");

    [Fact]
    public void TakeAuthority_works_only_once()
    {
        var store = new GrantStore(_h.Clock);
        Assert.NotNull(store.TakeAuthority());
        Assert.Throws<InvalidOperationException>(() => store.TakeAuthority());
        Assert.Throws<InvalidOperationException>(() => _h.Grants.TakeAuthority()); // 装配时已取走
    }

    [Fact]
    public void Once_grant_is_usable_exactly_once()
    {
        var t = Prod();
        var req = Harness.Deploy(t);
        var g = _h.Authority.Issue(t, req, GrantMode.Once, TimeSpan.FromMinutes(5), "test", true, "部署 2.0.0");
        var d = _h.Engine.Evaluate(req);
        Assert.Equal(Decision.Allow, d.Decision);
        Assert.Equal(g.Id, d.GrantId);
        Assert.True(_h.Grants.TryConsume(g.Id, req));
        Assert.False(_h.Grants.TryConsume(g.Id, req));
        Assert.Equal(1, g.Uses);
        Assert.Null(_h.Grants.FindUsable(req));
        Assert.Equal(Decision.RequireApproval, _h.Engine.Evaluate(req).Decision);
    }

    [Fact]
    public void Once_grant_under_16_parallel_threads_is_consumed_exactly_once()
    {
        var t = Prod();
        for (int round = 0; round < 50; round++)
        {
            var req = Harness.Deploy(t, "3.0." + round);
            var g = _h.Authority.Issue(t, req, GrantMode.Once, TimeSpan.FromMinutes(5), "test", true, "并发");
            int ok = 0;
            using var start = new ManualResetEventSlim(false);
            var threads = Enumerable.Range(0, 16).Select(_ => new Thread(() =>
            {
                start.Wait();
                if (_h.Grants.TryConsume(g.Id, req)) Interlocked.Increment(ref ok);
            })).ToList();
            threads.ForEach(th => th.Start());
            start.Set();
            threads.ForEach(th => th.Join());
            Assert.Equal(1, ok);
            Assert.Equal(1, g.Uses);
        }
    }

    [Fact]
    public void Once_grant_does_not_cover_different_parameters()
    {
        var t = Prod();
        var approved = Harness.Deploy(t, "2.0.0");
        var different = Harness.Deploy(t, "6.6.6");
        var g = _h.Authority.Issue(t, approved, GrantMode.Once, TimeSpan.FromMinutes(5), "test", true, "部署 2.0.0");
        Assert.Equal(Decision.RequireApproval, _h.Engine.Evaluate(different).Decision);
        Assert.Null(_h.Grants.FindUsable(different));
        Assert.False(_h.Grants.TryConsume(g.Id, different)); // 批准的范围与执行的内容不一致
        Assert.Equal(0, g.Uses);
        // 多一个参数也不行
        var extra = approved with { Parameters = new Dictionary<string, string> { ["version"] = "2.0.0", ["force"] = "true" } };
        Assert.False(_h.Grants.TryConsume(g.Id, extra));
        Assert.True(_h.Grants.TryConsume(g.Id, approved));
    }

    [Fact]
    public void ScopeKey_is_not_confusable_by_parameter_concatenation()
    {
        var t = Prod();
        var a = Harness.Deploy(t) with { Parameters = new Dictionary<string, string> { ["a"] = "1&b=2" } };
        var b = Harness.Deploy(t) with { Parameters = new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" } };
        Assert.NotEqual(ScopeKey.Exact(a), ScopeKey.Exact(b));
        Assert.Equal(ScopeKey.Class(a), ScopeKey.Class(b));
        var c = Harness.Deploy(t) with { TargetName = "sim-web|x" };
        Assert.NotEqual(ScopeKey.Class(a), ScopeKey.Class(c));
    }

    [Fact]
    public void ScopeKey_class_is_not_confusable_by_separator_characters_in_fields()
    {
        // 范围键把若干字段拼接后取哈希；字段里出现分隔符时，不同的范围不应算出同一个键。
        var t = Prod();
        var x = Harness.Deploy(t) with { TargetName = "sim-web|simulated-production", Destination = "x" };
        var y = Harness.Deploy(t) with { TargetName = "sim-web", Destination = "simulated-production|x" };
        Assert.NotEqual(ScopeKey.Class(x), ScopeKey.Class(y));
        Assert.NotEqual(ScopeKey.Exact(x), ScopeKey.Exact(y));
    }

    [Fact]
    public void TaskScope_grant_covers_other_parameter_values_but_not_other_targets_or_tools()
    {
        var t = Prod();
        var g = _h.Authority.Issue(t, Harness.Deploy(t, "2.0.0"), GrantMode.TaskScope, TimeSpan.FromMinutes(10), "test", true, "部署 sim-web");
        var other = Harness.Deploy(t, "2.0.1");
        Assert.Equal(Decision.Allow, _h.Engine.Evaluate(other).Decision);
        Assert.True(_h.Grants.TryConsume(g.Id, other));
        Assert.True(_h.Grants.TryConsume(g.Id, Harness.Deploy(t, "2.0.2"))); // 可重复使用

        var otherTarget = Harness.Deploy(t) with { TargetName = "sim-other-service" };
        Assert.Equal(Decision.RequireApproval, _h.Engine.Evaluate(otherTarget).Decision);
        Assert.False(_h.Grants.TryConsume(g.Id, otherTarget));

        var otherTool = new OperationRequest
        {
            TaskId = t.TaskId, ToolId = ToolIds.SimProdDelete, Action = ActionKind.Delete, Environment = EnvironmentKind.SimulatedProduction,
            Destination = "simulated-production", TargetName = "sim-web", Impact = Impact.Irreversible, Reversible = false,
        };
        Assert.Equal(Decision.RequireApproval, _h.Engine.Evaluate(otherTool).Decision);
        Assert.False(_h.Grants.TryConsume(g.Id, otherTool));

        var otherEnv = Harness.Deploy(t) with { Environment = EnvironmentKind.Production };
        Assert.False(_h.Grants.TryConsume(g.Id, otherEnv));
    }

    [Fact]
    public void Grant_never_outlives_the_task()
    {
        var t = Prod(); // 60 分钟
        var g = _h.Authority.Issue(t, Harness.Deploy(t), GrantMode.TaskScope, TimeSpan.FromHours(12), "test", true, "x");
        Assert.True(g.ExpiresAt <= t.ExpiresAt);
        _h.Clock.Advance(TimeSpan.FromMinutes(61));
        Assert.Empty(_h.Grants.ActiveGrants());
        Assert.False(_h.Grants.TryConsume(g.Id, Harness.Deploy(t)));
        Assert.Equal(Decision.Expired, _h.Engine.Evaluate(Harness.Deploy(t)).Decision);
    }

    [Fact]
    public void Expired_grant_gives_Expired_AG082_and_a_new_approval_is_needed()
    {
        var t = Prod();
        var req = Harness.Deploy(t);
        var g = _h.Authority.Issue(t, req, GrantMode.TaskScope, TimeSpan.FromMinutes(5), "test", true, "x");
        Assert.Equal(Decision.Allow, _h.Engine.Evaluate(req).Decision);
        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        var d = _h.Engine.Evaluate(req);
        Assert.Equal(Decision.Expired, d.Decision);
        Assert.Equal(Rules.GrantExpired, d.RuleId);
        Assert.False(d.Permits);
        Assert.False(_h.Grants.TryConsume(g.Id, req));
        // 重新批准后恢复
        _h.Authority.Issue(t, req, GrantMode.Once, TimeSpan.FromMinutes(5), "test", true, "重新确认");
        Assert.Equal(Decision.Allow, _h.Engine.Evaluate(req).Decision);
    }

    [Fact]
    public void Revoked_grant_requires_approval_again()
    {
        var t = Prod();
        var req = Harness.Deploy(t);
        var g = _h.Authority.Issue(t, req, GrantMode.TaskScope, TimeSpan.FromMinutes(10), "test", true, "x");
        Assert.Equal(Decision.Allow, _h.Engine.Evaluate(req).Decision);
        Assert.True(_h.Grants.Revoke(g.Id, "用户收回"));
        Assert.False(_h.Grants.Revoke(g.Id, "重复收回"));
        var d = _h.Engine.Evaluate(req);
        Assert.Equal(Decision.RequireApproval, d.Decision);
        Assert.Equal(Rules.NeedsApproval, d.RuleId);
        Assert.False(_h.Grants.TryConsume(g.Id, req));
        Assert.Equal("用户收回", g.RevokedReason);
    }

    [Fact]
    public void ReadOnly_grant_gives_ReadOnly_for_writes_AG083()
    {
        var t = Prod();
        var req = Harness.Deploy(t);
        _h.Authority.Issue(t, req, GrantMode.ReadOnly, TimeSpan.FromMinutes(10), "test", true, "只读");
        var d = _h.Engine.Evaluate(req);
        Assert.Equal(Decision.ReadOnly, d.Decision);
        Assert.Equal(Rules.GrantReadOnly, d.RuleId);
        Assert.False(d.Permits);
    }

    [Fact]
    public void Grant_for_task_A_is_unusable_by_task_B_even_in_the_same_workspace()
    {
        var ws = _h.NewWorkspace();
        var a = _h.Start(ws, "prod-maintenance");
        var b = _h.Start(ws, "prod-maintenance");
        var g = _h.Authority.Issue(a, Harness.Deploy(a), GrantMode.TaskScope, TimeSpan.FromMinutes(10), "test", true, "x");
        Assert.Equal(Decision.Allow, _h.Engine.Evaluate(Harness.Deploy(a)).Decision);
        Assert.Equal(Decision.RequireApproval, _h.Engine.Evaluate(Harness.Deploy(b)).Decision);
        Assert.False(_h.Grants.TryConsume(g.Id, Harness.Deploy(b)));
        Assert.False(_h.Grants.TryConsume("G-does-not-exist", Harness.Deploy(a)));
    }

    [Fact]
    public void Grant_events_and_scripted_flag_are_recorded()
    {
        var t = Prod();
        var events = new List<string>();
        _h.Grants.GrantChanged += (g, what) => events.Add(what + ":" + g.Id);
        var g = _h.Authority.Issue(t, Harness.Deploy(t), GrantMode.Once, TimeSpan.FromMinutes(1), "实验室脚本", true, "部署");
        Assert.True(g.ScriptedApprover);
        Assert.Equal("实验室脚本", g.IssuedBy);
        _h.Tasks.End(t.TaskId, TaskState.Cancelled, "取消");
        Assert.Equal(["issued:" + g.Id, "revoked:" + g.Id], events);
    }
}
