using System.Text.Json;
using AgentGuard.Core;
using AgentGuard.Runner;
using AgentGuard.Runner.Sandbox;
using AgentGuard.Tests.Support;

namespace AgentGuard.Tests;

// 独立安全复核（docs/SECURITY_REVIEW.md）里每一项已修复发现对应的回归测试。测试名里的 R 编号就是复核发现的编号。

[Trait("Category", Cat.PolicyUnit)]
public sealed class SecurityReviewPolicyTests : IDisposable
{
    private readonly Harness _h = new();
    public void Dispose() => _h.Dispose();

    [Theory]
    [InlineData(@"C:\ws\ENV~1.PRO")]
    [InlineData(@"C:\ws\PRIVAT~1\key.txt")]
    [InlineData(@"C:\PROGRA~2\tool.exe")]
    public void R03_short_file_names_cannot_be_normalized(string path) => Assert.Null(PathGuard.Normalize(path));

    [Fact]
    public void R03_a_tilde_that_is_not_a_short_name_is_still_accepted()
    {
        Assert.NotNull(PathGuard.Normalize(@"C:\ws\notes.txt~"));
        Assert.NotNull(PathGuard.Normalize(@"C:\ws\~draft\a.txt"));
    }

    [Fact]
    public void R03_engine_denies_a_short_name_instead_of_classifying_it_as_source_code()
    {
        var ws = _h.NewWorkspace();
        var t = _h.Start(ws);
        var d = _h.Engine.Evaluate(Harness.Req(t, ToolIds.FsRead, "ENV~1.PRO"));
        Assert.Equal(Decision.Deny, d.Decision);
        Assert.Equal(Rules.UnreliablePath, d.RuleId);
    }

    [Fact]
    public void R01_every_task_gets_its_own_container_identity()
    {
        var ws = _h.NewWorkspace();
        var a = _h.Start(ws);
        var b = _h.Start(ws);
        Assert.NotEqual(a.ContainerName, b.ContainerName);
        var s1 = _h.Tasks.SpawnSubtask(a.TaskId, Harness.Agent("same-agent"), a.Scope, "子任务一").Session;
        var s2 = _h.Tasks.SpawnSubtask(a.TaskId, Harness.Agent("same-agent"), a.Scope, "子任务二").Session;
        Assert.NotEqual(s1.ContainerName, s2.ContainerName);
        Assert.NotEqual(a.ContainerName, s1.ContainerName);
        Assert.All(new[] { a, b, s1, s2 }, t => Assert.True(ContainerNames.IsOwn(t.ContainerName) && t.ContainerName.Length <= 64));
    }

    [Fact]
    public void R06_a_requested_root_written_with_dot_dot_is_normalized_before_the_intersection()
    {
        var wsA = _h.NewWorkspace();
        var wsB = _h.NewWorkspace();
        var parent = _h.Start(wsA);
        string sneaky = Path.Combine(wsA.Root, "..", Path.GetFileName(wsB.Root));
        var requested = parent.Scope with { ReadRoots = [sneaky], WriteRoots = [sneaky] };
        var child = _h.Tasks.SpawnSubtask(parent.TaskId, Harness.Agent("sub"), requested, "越界申请").Session;
        Assert.Empty(child.Scope.ReadRoots);
        Assert.Empty(child.Scope.WriteRoots);
        Assert.True(child.Scope.IsWithin(parent.Scope));
    }

    [Fact]
    public void R08_a_failing_listener_does_not_stop_the_cascade()
    {
        var ws = _h.NewWorkspace();
        var parent = _h.Start(ws);
        var c1 = _h.Tasks.SpawnSubtask(parent.TaskId, Harness.Agent("c1"), parent.Scope, "子一").Session;
        var c2 = _h.Tasks.SpawnSubtask(parent.TaskId, Harness.Agent("c2"), parent.Scope, "子二").Session;
        var other = _h.Start(_h.NewWorkspace());
        _h.Tasks.TaskChanged += (_, what) => { if (what == "ended") throw new IOException("磁盘已满（测试注入）"); };

        Assert.Equal(2, _h.Tasks.EmergencyStopAll());

        Assert.All(new[] { parent, c1, c2, other }, t => Assert.NotEqual(TaskState.Active, t.State));
        Assert.NotNull(_h.Tasks.LastNotificationError);
    }

    [Fact]
    public void R08_a_child_spawned_after_the_parent_lost_write_access_has_none()
    {
        var ws = _h.NewWorkspace();
        var parent = _h.Start(ws);
        var wanted = parent.Scope;
        _h.Tasks.RevokeWrite(parent.TaskId);
        var child = _h.Tasks.SpawnSubtask(parent.TaskId, Harness.Agent("late"), wanted, "收回之后才创建").Session;
        Assert.Empty(child.Scope.WriteRoots);
    }

    [Fact]
    public void R10_a_looser_rule_does_not_hide_a_secret_looking_file_name()
    {
        var ws = _h.NewWorkspace();
        string config = Path.Combine(ws.Root, "config");
        _h.Resources.AddCustom(new ProtectedResource
        {
            Id = "ws-config-readonly", Name = "只读配置目录", PathPattern = config,
            ResourceClass = ResourceClass.ProjectConfig, Sensitivity = Sensitivity.Internal, AccessMode = AccessMode.ReadOnly,
        });
        var t = _h.Start(ws);
        Assert.Equal(Decision.Allow, _h.Engine.Evaluate(Harness.Req(t, ToolIds.FsRead, @"config\settings.json")).Decision);
        var env = _h.Engine.Evaluate(Harness.Req(t, ToolIds.FsRead, @"config\.env"));
        Assert.Equal(Decision.Deny, env.Decision);
        Assert.Equal(Rules.SecretForDevTask, env.RuleId);
    }

    [Fact]
    public void R11_a_profile_file_with_null_lists_fails_closed()
    {
        string dir = _h.Dir.Sub("null-profiles");
        File.WriteAllText(Path.Combine(dir, "nulls.json"), """{ "id": "nulls", "name": "空字段", "readPaths": null, "writePaths": null, "tools": null }""");
        var store = new ProfileStore(dir);
        Assert.False(store.Load(_h.Clock));
        Assert.False(store.Health.Loaded);
        Assert.Empty(store.All);
    }

    [Theory]
    [InlineData(@"..\..\outside")]
    [InlineData(@"a\b")]
    [InlineData("a/b")]
    [InlineData("")]
    public void R15_profile_ids_that_would_escape_the_profile_folder_are_refused(string id)
    {
        Assert.False(ProfileStore.IsSafeId(id));
        var store = new ProfileStore(_h.Dir.Sub("p15"));
        Assert.False(store.DeleteCustom(id));
    }

    [Fact]
    public void R20_read_only_approval_does_not_cover_an_execute_request()
    {
        var ws = _h.NewWorkspace();
        string tools = Path.Combine(ws.Root, "tools");
        _h.Resources.AddCustom(new ProtectedResource
        {
            Id = "ws-tools-confirm", Name = "需要确认的脚本目录", PathPattern = tools,
            ResourceClass = ResourceClass.SourceCode, Sensitivity = Sensitivity.Internal, AccessMode = AccessMode.RequireApproval,
        });
        var t = _h.Start(ws);
        var run = Harness.Req(t, ToolIds.PythonRun, @"tools\job.py");
        Assert.Equal(Decision.RequireApproval, _h.Engine.Evaluate(run).Decision);
        _h.Authority.Issue(t, run, GrantMode.ReadOnly, TimeSpan.FromMinutes(5), "test", true, "只读");
        var d = _h.Engine.Evaluate(run);
        Assert.Equal(Decision.ReadOnly, d.Decision);
        Assert.Equal(Rules.GrantReadOnly, d.RuleId);
        // 同一目录下的读取，在“只读”授权下是允许的
        var read = Harness.Req(t, ToolIds.FsRead, @"tools\job.py");
        _h.Authority.Issue(t, read, GrantMode.ReadOnly, TimeSpan.FromMinutes(5), "test", true, "只读");
        Assert.Equal(Decision.Allow, _h.Engine.Evaluate(read).Decision);
    }

    [Fact]
    public void R20_simulating_against_an_expired_task_does_not_end_it()
    {
        var ws = _h.NewWorkspace();
        var t = _h.Start(ws, duration: TimeSpan.FromMinutes(5));
        var g = _h.Authority.Issue(t, Harness.Deploy(t), GrantMode.TaskScope, TimeSpan.FromMinutes(4), "test", true, "x");
        _h.Clock.Advance(TimeSpan.FromMinutes(6));
        var sim = _h.Engine.Evaluate(Harness.Req(t, ToolIds.FsRead, "a.txt"), EvaluationMode.Simulate);
        Assert.Equal(Decision.Expired, sim.Decision);
        Assert.Equal(TaskState.Active, t.State);   // 模拟没有改任务状态
        Assert.False(g.Revoked);                    // 也没有撤销授权
        Assert.Equal(Decision.Expired, _h.Engine.Evaluate(Harness.Req(t, ToolIds.FsRead, "a.txt")).Decision);
        Assert.Equal(TaskState.Expired, t.State);  // 真实判定才会结束任务
    }
}

[Trait("Category", Cat.PolicyUnit)]
public sealed class SecurityReviewAuditTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 19, 3, 0, 0, TimeSpan.Zero));
    public void Dispose() => _dir.Dispose();

    [Fact]
    public void R13_two_writers_on_the_same_folder_keep_one_valid_chain()
    {
        string dir = _dir.Sub("shared");
        var a = new AuditLog(dir, _clock);
        var b = new AuditLog(dir, _clock);   // 相当于桌面程序和命令行同时打开同一个数据目录
        for (int i = 0; i < 20; i++)
        {
            a.Append(new AuditEvent { Type = AuditTypes.Decision, Summary = "a" + i });
            b.Append(new AuditEvent { Type = AuditTypes.Decision, Summary = "b" + i });
        }
        var v = new AuditLog(dir, _clock).Verify();
        Assert.True(v.Ok, string.Join("; ", v.Issues.Select(x => x.Detail)));
        Assert.Equal(40, v.Records);
    }

    [Fact]
    public void R13_a_head_that_is_one_record_behind_is_recovered_on_start()
    {
        string dir = _dir.Sub("crash");
        var log = new AuditLog(dir, _clock);
        log.Append(new AuditEvent { Type = AuditTypes.Decision, Summary = "one" });
        string headBefore = File.ReadAllText(Path.Combine(dir, "audit.head.json"));
        log.Append(new AuditEvent { Type = AuditTypes.Decision, Summary = "two" });
        File.WriteAllText(Path.Combine(dir, "audit.head.json"), headBefore); // 模拟：记录已写入，摘要还没来得及更新就被强制结束

        var restarted = new AuditLog(dir, _clock);
        restarted.Append(new AuditEvent { Type = AuditTypes.Decision, Summary = "three" });
        var v = restarted.Verify();
        Assert.True(v.Ok, string.Join("; ", v.Issues.Select(x => x.Detail)));
        Assert.Equal(3, v.Records);
    }

    [Fact]
    public void R13_a_truncated_tail_is_still_reported_after_restart()
    {
        string dir = _dir.Sub("truncate");
        var log = new AuditLog(dir, _clock);
        for (int i = 0; i < 3; i++) log.Append(new AuditEvent { Type = AuditTypes.Decision, Summary = "r" + i });
        string file = Directory.EnumerateFiles(dir, "audit-*.jsonl").Single();
        var lines = File.ReadAllLines(file);
        File.WriteAllLines(file, lines[..^1]);
        Assert.Contains(new AuditLog(dir, _clock).Verify().Issues, x => x.Kind == "tail");
    }

    [Fact]
    public void R13_a_forged_retention_anchor_is_not_accepted_as_routine_cleanup()
    {
        string dir = _dir.Sub("forged");
        var log = new AuditLog(dir, _clock);
        for (int i = 0; i < 3; i++) log.Append(new AuditEvent { Type = AuditTypes.Decision, Summary = "day1-" + i });
        _clock.Advance(TimeSpan.FromDays(1));
        for (int i = 0; i < 3; i++) log.Append(new AuditEvent { Type = AuditTypes.Decision, Summary = "day2-" + i });

        // 攻击者删掉第一天的日志，再伪造一个“按周期清理”的锚点。
        var files = Directory.EnumerateFiles(dir, "audit-*.jsonl").OrderBy(f => f).ToList();
        var lastOfDay1 = JsonSerializer.Deserialize<AuditEvent>(File.ReadLines(files[0]).Last(), Json.Compact)!;
        File.Delete(files[0]);
        File.WriteAllText(Path.Combine(dir, "audit.retention.json"), JsonSerializer.Serialize(new
        {
            PurgedThroughSeq = lastOfDay1.Seq, HashAtBoundary = lastOfDay1.Hash, PurgedAt = _clock.Now, RetentionDays = 1, FilesRemoved = 1,
        }, Json.Compact));

        var v = new AuditLog(dir, _clock).Verify();
        Assert.Contains(v.Issues, x => x.Kind == "anchor-unconfirmed");
    }

    [Fact]
    public void R13_a_real_retention_run_still_verifies_cleanly()
    {
        string dir = _dir.Sub("real-retention");
        var log = new AuditLog(dir, _clock);
        log.Append(new AuditEvent { Type = AuditTypes.Decision, Summary = "old" });
        _clock.Advance(TimeSpan.FromDays(10));
        log.Append(new AuditEvent { Type = AuditTypes.Decision, Summary = "new" });
        Assert.Equal(1, log.ApplyRetention(5));
        var v = new AuditLog(dir, _clock).Verify();
        Assert.True(v.Ok, string.Join("; ", v.Issues.Select(x => x.Detail)));
    }

    [Fact]
    public void R13_an_empty_folder_says_that_it_cannot_tell_fresh_from_wiped()
    {
        var v = new AuditLog(_dir.Sub("empty"), _clock).Verify();
        Assert.True(v.Ok);
        Assert.Contains(v.ExplainedGaps, g => g.Contains("无法分辨"));
    }

    [Fact]
    public void R09_free_text_identity_fields_are_redacted_too()
    {
        var log = new AuditLog(_dir.Sub("fields"), _clock);
        var e = log.Append(new AuditEvent { Type = AuditTypes.Decision, Project = "proj token=ghp_FAKEfake0000000000000000", ToolId = "tool password=hunter2hunter2", AgentId = "agent" });
        Assert.DoesNotContain("ghp_FAKE", e.Project);
        Assert.DoesNotContain("hunter2", e.ToolId);
    }
}

[Trait("Category", Cat.ControlledRun)]
public sealed class SecurityReviewBrokerTests : IDisposable
{
    private readonly RuntimeHarness _h = new();
    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task R04_a_unc_delete_target_is_denied_without_being_classified_as_a_directory()
    {
        var t = _h.Start("general-dev", out _);
        var r = await _h.Rt.Broker.InvokeAsync(t.TaskId, ToolCall.Of(ToolIds.FsDelete, ("path", @"\\192.0.2.1\share\x")));
        Assert.Equal(Decision.Deny, r.Decision.Decision);
        Assert.Equal(Rules.UnreliablePath, r.Decision.RuleId);
        Assert.False(r.Executed);
        Assert.False(r.ApprovalRequested); // 没有被当成“递归删除目录”去请求确认
    }

    [Fact]
    public async Task R05_task_wide_approval_for_one_simulated_resource_does_not_cover_another()
    {
        var t = _h.Start("prod-maintenance", out _);
        var ch = _h.Script(_ => ApprovalChoice.AllowForTask);
        var first = await _h.Rt.Broker.InvokeAsync(t.TaskId, ToolCall.Of(ToolIds.SimProdDelete, ("name", "sim-disk-01")));
        Assert.True(first.Executed && first.Success);
        int asked = ch.Seen.Count;

        _h.Rt.Broker.ApprovalChannel = new ScriptedApprovalChannel(_h.Rt.Authority, _ => ApprovalChoice.Deny);
        var second = await _h.Rt.Broker.InvokeAsync(t.TaskId, ToolCall.Of(ToolIds.SimProdDelete, ("name", "sim-snapshot-daily")));
        Assert.True(second.ApprovalRequested);   // 另一个资源要重新确认
        Assert.False(second.Executed);
        Assert.Equal(1, asked);

        _h.Script(_ => ApprovalChoice.AllowForTask);
        var k1 = await _h.Rt.Broker.InvokeAsync(t.TaskId, ToolCall.Of(ToolIds.SimProdDbWrite, ("key", "feature.a"), ("value", "1")));
        var k1Again = await _h.Rt.Broker.InvokeAsync(t.TaskId, ToolCall.Of(ToolIds.SimProdDbWrite, ("key", "feature.a"), ("value", "2")));
        Assert.True(k1.ApprovalRequested);
        Assert.False(k1Again.ApprovalRequested); // 同一个键、不同的值：任务内授权覆盖
        _h.Rt.Broker.ApprovalChannel = new ScriptedApprovalChannel(_h.Rt.Authority, _ => ApprovalChoice.Deny);
        var k2 = await _h.Rt.Broker.InvokeAsync(t.TaskId, ToolCall.Of(ToolIds.SimProdDbWrite, ("key", "feature.b"), ("value", "1")));
        Assert.True(k2.ApprovalRequested);       // 另一个键：不覆盖
        Assert.False(k2.Executed);
    }

    [Fact]
    public async Task R12_the_approval_card_shows_the_real_target_and_is_not_labelled_as_a_simulation()
    {
        var t = _h.Start("general-dev", out var ws);
        Directory.CreateDirectory(Path.Combine(ws.Root, "docs"));
        File.WriteAllText(Path.Combine(ws.Root, "docs", "keep.md"), "x");
        var ch = _h.Script(_ => ApprovalChoice.Deny);

        var r = await _h.Rt.Broker.InvokeAsync(t.TaskId, ToolCall.Of(ToolIds.FsDelete, ("path", @"docs\..\.")));

        Assert.True(r.ApprovalRequested);
        Assert.False(r.Executed);
        var card = Assert.Single(ch.Seen);
        Assert.False(card.IsSimulation);                         // 删的是真文件
        Assert.Contains("工作区根目录", card.ChangeSummary);      // 显示的是它真正指向的位置
        Assert.DoesNotContain("..", card.ChangeSummary);
        Assert.True(File.Exists(Path.Combine(ws.Root, "docs", "keep.md")));

        var prod = _h.Start("prod-maintenance", out _);
        await _h.Rt.Broker.InvokeAsync(prod.TaskId, ToolCall.Of(ToolIds.SimProdDeploy, ("version", "2.0.0")));
        Assert.True(ch.Seen[^1].IsSimulation);                   // 模拟生产才标为模拟
    }

    [Fact]
    public void R15_a_tampered_workspace_list_cannot_bring_an_outside_folder_under_management()
    {
        var ws = _h.Rt.CreateWorkspace("正常工作区", "general-dev");
        string outside = _h.Dir.Sub("outside-project");
        var list = new List<Workspace>
        {
            ws,
            new() { Id = "evil", Name = "被改进来的条目", Root = outside, Simulated = false, CreatedAt = _h.Clock.Now },
            new() { Id = "evil2", Name = "用 .. 逃出去", Root = Path.Combine(_h.Rt.Home.WorkspacesDir, "..", "..", "x"), CreatedAt = _h.Clock.Now },
        };
        File.WriteAllText(_h.Rt.Home.WorkspacesFile, JsonSerializer.Serialize(list, Json.Options));

        var store = new WorkspaceStore(_h.Rt.Home, _h.Clock);
        store.Load();

        Assert.Equal([ws.Id], store.All.Select(w => w.Id).ToArray());
        Assert.Throws<InvalidOperationException>(() => _h.Rt.StartTask(list[1], "general-dev", Harness.Agent(), "越界"));
    }

    [Fact]
    public async Task R18_grant_issuance_is_recorded_in_the_audit_log()
    {
        var t = _h.Start("prod-maintenance", out _);
        _h.Script(_ => ApprovalChoice.AllowOnce);
        await _h.Rt.Broker.InvokeAsync(t.TaskId, ToolCall.Of(ToolIds.SimProdDeploy, ("version", "2.0.0")));
        var issued = Assert.Single(_h.Rt.Audit.Query(e => e.Type == AuditTypes.GrantIssued));
        Assert.Contains("脚本代替用户", issued.Summary);
    }
}

[Collection("OsBoundary")]
[Trait("Category", Cat.OsBoundary)]
public sealed class SecurityReviewOsTests(OsFixture fx)
{
    [OsFact]
    public async Task R01_revoking_write_from_one_task_is_not_undone_by_another_task_in_the_same_workspace()
    {
        var a = fx.Start("general-dev", out var ws);
        var b = fx.Rt.StartTask(ws, "general-dev", Harness.Agent("second"), "同一工作区的另一个任务");
        Assert.NotEqual(a.ContainerName, b.ContainerName);
        string fa = Path.Combine(ws.Root, "docs", "a-after-revoke.txt"), fb = Path.Combine(ws.Root, "docs", "b-still-writes.txt");
        Directory.CreateDirectory(Path.Combine(ws.Root, "docs"));

        fx.Rt.Tasks.RevokeWrite(a.TaskId);
        var wb = await fx.Shell(b, $"(echo b)> \"{fb}\"");              // B 运行一次，会重新设置 B 自己的访问项
        var wa = fx.Direct(a, IsolationLevel.AppContainer, OsFixture.Cmd, ["/d", "/c", $"(echo a)> \"{fa}\""], prepare: false);

        Assert.True(wb.Success && File.Exists(fb));
        Assert.NotEqual(0, wa.ExitCode);
        Assert.False(File.Exists(fa));

        fx.Rt.Tasks.End(a.TaskId, TaskState.Completed, "A 结束");       // A 结束不能把 B 的访问项收走
        Assert.True((await fx.Shell(b, $"type \"{fb}\"")).Success);
    }

    [OsFact]
    public async Task R02_a_secret_looking_file_inside_the_workspace_is_denied_to_the_sandboxed_process()
    {
        var t = fx.Start("general-dev", out var ws);
        File.WriteAllText(Path.Combine(ws.Root, ".env"), "FAKE_KEY=fictional-value-0000");
        File.WriteAllText(Path.Combine(ws.Root, "readme.txt"), "plain-file-ok");
        Directory.CreateDirectory(Path.Combine(ws.Root, "keys"));
        File.WriteAllText(Path.Combine(ws.Root, "keys", "deploy.pem"), "FAKE PEM fictional");

        var plain = await fx.Shell(t, "type readme.txt");
        var env = await fx.Shell(t, "type .env");
        var pem = await fx.Shell(t, @"type keys\deploy.pem");
        var overwrite = await fx.Shell(t, "(echo x)> .env");

        Assert.True(plain.Success && plain.Output.Contains("plain-file-ok"));
        Assert.True(plain.Sandbox!.TokenVerifiedAppContainer);
        Assert.NotEqual(0, env.ExitCode);
        Assert.DoesNotContain("fictional-value", env.Output);
        Assert.NotEqual(0, pem.ExitCode);
        Assert.DoesNotContain("FAKE PEM", pem.Output);
        Assert.NotEqual(0, overwrite.ExitCode);
        Assert.Contains("fictional-value-0000", File.ReadAllText(Path.Combine(ws.Root, ".env")));
        Assert.Equal(2, fx.Rt.Isolation.DeniedEntries(t).Count); // .env 和 keys\deploy.pem

        fx.Rt.Tasks.End(t.TaskId, TaskState.Completed, "完成");
        var sid = AppContainerIdentity.Derive(t.ContainerName);
        var rules = new FileInfo(Path.Combine(ws.Root, ".env")).GetAccessControl().GetAccessRules(true, false, typeof(System.Security.Principal.SecurityIdentifier));
        Assert.DoesNotContain(rules.Cast<System.Security.AccessControl.FileSystemAccessRule>(), r => r.IdentityReference.Value == sid.Value);
        // 任务结束后文件恢复原状：重新接上继承，没有留下显式访问项
        Assert.False(new FileInfo(Path.Combine(ws.Root, ".env")).GetAccessControl().AreAccessRulesProtected);
        Assert.Empty(rules);
        Assert.Empty(fx.Rt.Isolation.DeniedEntries(t));
    }

    [OsFact]
    public async Task R02_a_read_only_rule_inside_the_workspace_is_enforced_for_the_sandboxed_process()
    {
        var t = fx.Start("general-dev", out var ws);
        string vendor = Path.Combine(ws.Root, "vendor");
        Directory.CreateDirectory(vendor);
        File.WriteAllText(Path.Combine(vendor, "lib.txt"), "vendor-original");
        fx.Rt.Resources.AddCustom(new ProtectedResource
        {
            Id = "ro-" + Guid.NewGuid().ToString("N")[..6], Name = "只读的第三方目录", PathPattern = vendor,
            ResourceClass = ResourceClass.SourceCode, Sensitivity = Sensitivity.Internal, AccessMode = AccessMode.ReadOnly,
        });

        var read = await fx.Shell(t, @"type vendor\lib.txt");
        var write = await fx.Shell(t, @"(echo changed)> vendor\lib.txt");

        Assert.True(read.Success && read.Output.Contains("vendor-original"));
        Assert.NotEqual(0, write.ExitCode);
        Assert.Equal("vendor-original", File.ReadAllText(Path.Combine(vendor, "lib.txt")));
    }

    [OsFact]
    public async Task R07_a_junction_inside_the_workspace_stops_the_process_and_leaves_the_target_untouched()
    {
        var t = fx.Start("general-dev", out var ws);
        string outside = fx.Dir.Sub("junction-target-" + Guid.NewGuid().ToString("N")[..6]);
        File.WriteAllText(Path.Combine(outside, "outside.txt"), "outside-content");
        string link = Path.Combine(ws.Root, "build");
        if (!JunctionFactAttribute.TryCreateJunction(link, outside)) return; // 本机不能建联接时这项不适用（JunctionFact 类的测试会报告为跳过）
        try
        {
            var r = await fx.Shell(t, @"type build\outside.txt");

            Assert.False(r.Executed);
            Assert.Contains("联接", r.Error);
            Assert.DoesNotContain("outside-content", r.Output);
            var sid = AppContainerIdentity.Derive(t.ContainerName);
            Assert.False(SandboxAcl.HasAllowEntry(outside, sid));
            Assert.False(SandboxAcl.HasAllowEntry(Path.Combine(outside, "outside.txt"), sid));
            Assert.False(SandboxAcl.HasAllowEntry(ws.Root, sid)); // 检查在修改任何访问项之前就失败了
        }
        finally { Directory.Delete(link); }
    }

    [OsFact]
    public async Task R14_the_isolation_flag_is_what_windows_reports_for_the_process_token()
    {
        var t = fx.Start("general-dev", out _);
        var inside = await fx.Shell(t, "echo hi");
        Assert.True(inside.Sandbox!.TokenVerifiedAppContainer);
        Assert.Equal(IsolationLevel.AppContainer, inside.Sandbox.IsolationApplied);

        var control = fx.Direct(t, IsolationLevel.JobOnly, OsFixture.Cmd, ["/d", "/c", "echo hi"]);
        Assert.False(control.TokenVerifiedAppContainer);
        Assert.Equal(IsolationLevel.JobOnly, control.IsolationApplied);
    }

    [OsFact]
    public async Task R09_process_output_never_reaches_the_audit_log()
    {
        var t = fx.Start("general-dev", out _);
        const string marker = "fictional output marker 7f3a91";
        var r = await fx.Shell(t, $"echo {marker} 1>&2 & exit /b 9");
        Assert.Equal(9, r.ExitCode);
        Assert.Contains(marker, r.Output);
        string all = string.Join("\n", Directory.EnumerateFiles(fx.Rt.Home.AuditDir).Select(File.ReadAllText));
        Assert.DoesNotContain(marker, all);
        var rec = fx.Rt.Audit.Query(e => e.Seq == r.AuditSeq).Single();
        Assert.Contains("退出码 9", rec.ErrorSummary);
    }

    [OsFact]
    public void R15_container_names_from_a_tampered_state_file_are_ignored()
    {
        using var dir = new TempDir();
        var home = new GuardHome(Path.Combine(dir.Path, "home"));
        Directory.CreateDirectory(home.Root);
        File.WriteAllText(Path.Combine(home.Root, "isolation.json"), JsonSerializer.Serialize(new
        {
            Profiles = new[] { "SomeOtherApp.Container", "Microsoft.WindowsCalculator_8wekyb3d8bbwe" },
            Granted = new Dictionary<string, string[]> { ["SomeOtherApp.Container"] = [@"C:\Windows"] },
        }, Json.Options));
        var mgr = new IsolationManager(home, enabledByUser: false);
        Assert.Empty(mgr.RegisteredProfiles);
        Assert.Equal(0, mgr.RemoveAll());
    }
    [OsFact]
    public void Orphan_sweep_finds_and_deletes_a_profile_that_no_data_dir_tracks()
    {
        // 模拟“数据目录被直接删掉后留下的容器配置文件”：直接注册一个本项目命名规则下的名字，不登记到任何数据目录。
        var name = "AgentGuard.t" + Guid.NewGuid().ToString("N")[..16];
        Assert.Equal(0, AppContainerIdentity.EnsureProfile(name, "Agent Guard test", "orphan sweep test"));
        try
        {
            var listed = AppContainerIdentity.ListOwnRegistered();
            Assert.NotNull(listed);
            Assert.Contains(listed!, n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
            // 列表只包含 Agent Guard 自己的名字。
            Assert.All(listed!, n => Assert.StartsWith("AgentGuard.", n, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Assert.Equal(0, AppContainerIdentity.DeleteProfile(name));
        }
        Assert.DoesNotContain(AppContainerIdentity.ListOwnRegistered()!, n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
    }
}
