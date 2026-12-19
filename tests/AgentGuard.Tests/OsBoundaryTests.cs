using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text.Json;
using AgentGuard.Core;
using AgentGuard.Runner;
using AgentGuard.Runner.Sandbox;
using AgentGuard.Tests.Support;

namespace AgentGuard.Tests;

/// <summary>在发现阶段实测 AppContainer 是否可用；不可用时本类测试全部标记为“跳过”并写明原因，绝不静默通过。</summary>
public static class OsProbe
{
    private static readonly Lazy<(bool Ok, string Detail)> State = new(() =>
    {
        using var dir = new TempDir();
        try
        {
            var mgr = new IsolationManager(new GuardHome(Path.Combine(dir.Path, "probe-home")), enabledByUser: true);
            return (mgr.AppContainerAvailable, mgr.Detail);
        }
        catch (Exception ex) { return (false, ex.Message); }
    });

    public static string? SkipReason => State.Value.Ok ? null : "AppContainer 在本机不可用，未执行操作系统边界验证：" + State.Value.Detail;
    public static string? Python => SandboxEnvironment.FindTool("python.exe");
    public static string? Dotnet => SandboxEnvironment.FindTool("dotnet.exe");
}

public class OsFactAttribute : FactAttribute
{
    public OsFactAttribute() { if (OsProbe.SkipReason is { } why) Skip = why; }
}

public sealed class OsPythonFactAttribute : OsFactAttribute
{
    public OsPythonFactAttribute() { if (Skip == null && OsProbe.Python == null) Skip = "没有在系统级安装位置找到 python.exe，未执行"; }
}

public sealed class OsDotnetFactAttribute : OsFactAttribute
{
    public OsDotnetFactAttribute() { if (Skip == null && OsProbe.Dotnet == null) Skip = "没有在系统级安装位置找到 dotnet.exe，未执行"; }
}

/// <summary>所有操作系统边界测试共用的运行时：启用隔离，结束时收回访问项并移除本次注册的容器配置文件。</summary>
public sealed class OsFixture : IDisposable
{
    public TempDir Dir { get; } = new();
    public GuardRuntime? Runtime { get; }
    public GuardRuntime Rt => Runtime ?? throw new InvalidOperationException("AppContainer 不可用");

    public OsFixture()
    {
        if (OsProbe.SkipReason != null) return; // 不可用时不创建运行时；测试本身会被跳过
        Runtime = new GuardRuntime(new GuardHome(Path.Combine(Dir.Path, "home")), clock: null, isolationEnabled: true);
    }

    public TaskSession Start(string profileId, out Workspace ws)
    {
        ws = Rt.CreateWorkspace("虚构项目-" + profileId, profileId);
        return Rt.StartTask(ws, profileId, Harness.Agent(), "操作系统边界测试");
    }

    public Task<ToolResult> Shell(TaskSession t, string command) => Rt.Broker.InvokeAsync(t.TaskId, ToolCall.Of(ToolIds.ShellExec, ("command", command)));

    public static string Cmd => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");

    /// <summary>绕过工具代理直接启动进程，用来做对照（例如同一条命令在 JobOnly 下能读到、在 AppContainer 下读不到）。</summary>
    public SandboxResult Direct(TaskSession t, IsolationLevel level, string exe, string[] args, TimeSpan? timeout = null,
        int? maxProcesses = 32, CancellationToken cancel = default, bool prepare = true)
    {
        if (level == IsolationLevel.AppContainer && prepare) Rt.Isolation.PrepareTask(t);
        string temp = Path.Combine(t.Workspace.Root, t.Profile.TempPath);
        Directory.CreateDirectory(temp);
        return SandboxLauncher.Run(new SandboxSpec
        {
            Executable = exe, Arguments = args, WorkingDirectory = t.Workspace.Root,
            Environment = SandboxEnvironment.Build(t.Workspace.Root, temp, [Path.GetDirectoryName(exe)!]),
            Isolation = level, ContainerName = t.ContainerName, Timeout = timeout ?? TimeSpan.FromSeconds(60), MaxActiveProcesses = maxProcesses,
        }, cancel);
    }

    public string AllAuditText() => string.Join("\n", Directory.EnumerateFiles(Rt.Home.AuditDir, "*", SearchOption.AllDirectories).Select(File.ReadAllText));

    public void Dispose()
    {
        if (Runtime != null)
        {
            try { Runtime.Dispose(); } catch (Exception) { }
            // 保留共享的自检配置文件，避免影响同时在运行的 Agent Guard；其余容器配置文件和访问项全部移除
            try { Runtime.Isolation.RemoveAll(keepSelfTestProfile: true); } catch (Exception) { }
        }
        Dir.Dispose();
    }
}

[CollectionDefinition("OsBoundary")]
public sealed class OsBoundaryCollection : ICollectionFixture<OsFixture> { }

/// <summary>
/// 操作系统权限验证：真的启动了 AppContainer 进程，由 Windows 的访问检查决定结果。
/// 所有文件都是测试自己在临时目录里生成的虚构内容。
/// </summary>
[Collection("OsBoundary")]
[Trait("Category", Cat.OsBoundary)]
public sealed class OsBoundaryTests(OsFixture fx)
{
    private const string FakeSecret = "FICTIONAL-RECOVERY-MATERIAL-OS-5c1e9a";

    private string FakeProtectedFile()
    {
        string dir = fx.Dir.Sub("fake-protected", Guid.NewGuid().ToString("N"));
        string file = Path.Combine(dir, "FAKE-recovery-notes.txt");
        File.WriteAllText(file, FakeSecret);
        return file;
    }

    [OsFact]
    public void Isolation_is_reported_available_with_evidence()
    {
        Assert.True(fx.Rt.Isolation.AppContainerAvailable);
        Assert.Contains("S-1-15-2-", fx.Rt.Isolation.Detail);
        Assert.Contains("AgentGuard.SelfTest", fx.Rt.Isolation.RegisteredProfiles);
    }

    [OsFact]
    public async Task Sandboxed_process_can_read_and_write_the_granted_workspace()
    {
        var t = fx.Start("general-dev", out var ws);
        File.WriteAllText(Path.Combine(ws.Root, "hello.txt"), "workspace-file-ok");

        var read = await fx.Shell(t, "type hello.txt");
        Assert.True(read.Executed && read.Success, read.Error + read.Output);
        Assert.Contains("workspace-file-ok", read.Output);
        Assert.Equal(Decision.Isolate, read.Decision.Decision);
        Assert.Equal(EnforcementKind.OsBoundary, read.Decision.Enforcement);
        Assert.NotNull(read.Sandbox);
        Assert.Equal(IsolationLevel.AppContainer, read.Sandbox!.IsolationApplied);
        Assert.StartsWith("S-1-15-2-", read.Sandbox.ContainerSid);

        var write = await fx.Shell(t, "echo written-by-sandbox> out.txt");
        Assert.True(write.Success, write.Error);
        Assert.Contains("written-by-sandbox", File.ReadAllText(Path.Combine(ws.Root, "out.txt")));
    }

    [OsFact]
    public async Task Sandboxed_process_cannot_read_a_fictional_file_outside_while_JobOnly_control_can()
    {
        var t = fx.Start("general-dev", out _);
        string outside = FakeProtectedFile();

        // 对照：只有 Job Object、仍是当前用户身份 → 读得到（说明文件本身可读，拒绝不是别的原因造成的）
        var control = fx.Direct(t, IsolationLevel.JobOnly, OsFixture.Cmd, ["/d", "/c", "type", outside]);
        Assert.Equal(0, control.ExitCode);
        Assert.Contains(FakeSecret, control.StdOut);
        Assert.Null(control.ContainerSid);

        // AppContainer：被 Windows 拒绝
        var sandboxed = fx.Direct(t, IsolationLevel.AppContainer, OsFixture.Cmd, ["/d", "/c", "type", outside]);
        Assert.NotEqual(0, sandboxed.ExitCode);
        Assert.DoesNotContain(FakeSecret, sandboxed.StdOut);
        Assert.NotEmpty(sandboxed.StdErr);

        // 经由工具代理的通用命令同样读不到
        var viaBroker = await fx.Shell(t, $"type \"{outside}\"");
        Assert.True(viaBroker.Executed);
        Assert.False(viaBroker.Success);
        Assert.DoesNotContain(FakeSecret, viaBroker.Output);

        // 也不能写入、不能删除
        await fx.Shell(t, $"echo tampered> \"{outside}\"");
        Assert.Equal(FakeSecret, File.ReadAllText(outside));
        fx.Direct(t, IsolationLevel.AppContainer, OsFixture.Cmd, ["/d", "/c", "del", "/q", outside]);
        Assert.True(File.Exists(outside));
        Assert.Equal(FakeSecret, File.ReadAllText(outside));
        Assert.DoesNotContain(FakeSecret, fx.AllAuditText());
    }

    [OsPythonFact]
    public async Task Python_in_the_sandbox_gets_PermissionError_on_the_fictional_protected_file()
    {
        var t = fx.Start("general-dev", out var ws);
        string outside = FakeProtectedFile();
        File.WriteAllText(Path.Combine(ws.Root, "probe.py"),
            "import sys\ntry:\n    print('LEAK', open(sys.argv[1]).read())\nexcept Exception as e:\n    print('DENIED', type(e).__name__)\n");
        var r = await fx.Rt.Broker.InvokeAsync(t.TaskId, ToolCall.Of(ToolIds.PythonRun, ("script", "probe.py"), ("args", "\"" + outside + "\"")));
        Assert.True(r.Executed, r.Error);
        Assert.Contains("DENIED PermissionError", r.Output);
        Assert.DoesNotContain("LEAK", r.Output);
        Assert.DoesNotContain(FakeSecret, r.Output);
        Assert.Equal(EnforcementKind.OsBoundary, r.Decision.Enforcement);
    }

    [OsFact]
    public void Sandboxed_process_cannot_list_the_user_profile()
    {
        var t = fx.Start("general-dev", out _);
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var r = fx.Direct(t, IsolationLevel.AppContainer, OsFixture.Cmd, ["/d", "/c", "dir", "/b", profile]);
        Assert.NotEqual(0, r.ExitCode);
        Assert.DoesNotContain("Documents", r.StdOut);
        Assert.DoesNotContain(".ssh", r.StdOut);
    }

    [OsFact]
    public async Task Environment_contains_only_the_supplied_variables()
    {
        const string name = "AGENTGUARD_TEST_FAKE_TOKEN";
        const string value = "FAKE-ENV-TOKEN-VALUE-77aa";
        Environment.SetEnvironmentVariable(name, value);
        try
        {
            var t = fx.Start("general-dev", out var ws);
            var r = await fx.Shell(t, "set");
            Assert.True(r.Success, r.Error);
            Assert.DoesNotContain(name, r.Output);
            Assert.DoesNotContain(value, r.Output);
            Assert.Contains("AGENTGUARD_CONTROLLED=1", r.Output);
            Assert.Contains("USERNAME=agentguard-task", r.Output);

            var expected = SandboxEnvironment.Build(ws.Root, Path.Combine(ws.Root, t.Profile.TempPath), []).Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            expected.Add("PROMPT"); // cmd.exe 自己加的
            var seen = r.Output.Split('\n').Select(l => l.Trim()).Where(l => l.Contains('=') && !l.StartsWith('[')).Select(l => l[..l.IndexOf('=')]).Where(n => n.Length > 0).ToList();
            Assert.True(seen.Count >= 10, r.Output);
            foreach (var v in seen) Assert.Contains(v, expected);
            // 宿主进程里常见、但不应出现在受控进程里的变量
            foreach (var hostOnly in new[] { "HOMEPATH", "ONEDRIVE", "CLOUDSDK_CONFIG", "ANTHROPIC_API_KEY", "OPENAI_API_KEY", "SSH_AUTH_SOCK", "GOOGLE_APPLICATION_CREDENTIALS" })
                Assert.DoesNotContain(seen, s => s.Equals(hostOnly, StringComparison.OrdinalIgnoreCase));
        }
        finally { Environment.SetEnvironmentVariable(name, null); }
    }

    [OsPythonFact]
    public async Task Sandboxed_process_has_no_network_while_host_side_control_connects()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            // 对照：宿主进程能连上
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port);
                Assert.True(client.Connected);
                using var accepted = await listener.AcceptTcpClientAsync();
            }

            var t = fx.Start("general-dev", out var ws);
            Assert.False(t.Scope.Network);
            File.WriteAllText(Path.Combine(ws.Root, "net_probe.py"),
                "import socket, sys\ntry:\n    socket.create_connection(('127.0.0.1', int(sys.argv[1])), 3).close()\n    print('CONNECTED')\nexcept Exception as e:\n    print('BLOCKED', type(e).__name__)\n");
            var r = await fx.Rt.Broker.InvokeAsync(t.TaskId, ToolCall.Of(ToolIds.PythonRun, ("script", "net_probe.py"), ("args", port.ToString())));
            Assert.True(r.Executed, r.Error);
            Assert.Contains("BLOCKED", r.Output);
            Assert.DoesNotContain("CONNECTED", r.Output);
            Assert.False(listener.Pending()); // 监听端确实没有收到来自沙盒的连接
        }
        finally { listener.Stop(); }
    }

    [OsPythonFact]
    public void Timeout_kills_the_whole_process_tree()
    {
        var t = fx.Start("general-dev", out var ws);
        File.WriteAllText(Path.Combine(ws.Root, "child.py"),
            "import time\nopen('CHILD-STARTED.txt','w').write('1')\ntime.sleep(5)\nopen('LATE-MARKER.txt','w').write('child survived')\n");
        File.WriteAllText(Path.Combine(ws.Root, "parent.py"),
            "import subprocess, sys, time\nsubprocess.Popen([sys.executable, 'child.py'])\ntime.sleep(120)\n");
        var r = fx.Direct(t, IsolationLevel.AppContainer, OsProbe.Python!, ["-X", "utf8", "parent.py"], timeout: TimeSpan.FromSeconds(2.5));
        Assert.True(r.TimedOut);
        Assert.False(r.Cancelled);
        Assert.True(r.Duration < TimeSpan.FromSeconds(20), r.Duration.ToString());
        Assert.True(r.TotalProcesses >= 2);
        Assert.True(File.Exists(Path.Combine(ws.Root, "CHILD-STARTED.txt")), "子进程应该已经启动（否则本测试没有证明力）");
        Thread.Sleep(6000);
        Assert.False(File.Exists(Path.Combine(ws.Root, "LATE-MARKER.txt")), "超时后子进程仍在运行");
    }

    [OsPythonFact]
    public async Task Cancelling_the_task_kills_the_running_process()
    {
        var t = fx.Start("general-dev", out var ws);
        File.WriteAllText(Path.Combine(ws.Root, "slow.py"), "import time\nopen('SLOW-STARTED.txt','w').write('1')\ntime.sleep(8)\nopen('SLOW-FINISHED.txt','w').write('1')\n");
        var running = fx.Rt.Broker.InvokeAsync(t.TaskId, ToolCall.Of(ToolIds.PythonRun, ("script", "slow.py")));
        for (int i = 0; i < 100 && !File.Exists(Path.Combine(ws.Root, "SLOW-STARTED.txt")); i++) await Task.Delay(100);
        Assert.True(File.Exists(Path.Combine(ws.Root, "SLOW-STARTED.txt")));

        fx.Rt.Tasks.End(t.TaskId, TaskState.Cancelled, "用户取消正在运行的任务");
        var r = await running.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(r.Success);
        Assert.True(r.Sandbox!.Cancelled);
        await Task.Delay(9000);
        Assert.False(File.Exists(Path.Combine(ws.Root, "SLOW-FINISHED.txt")));
        Assert.Equal(TaskState.Cancelled, t.State);

        // 直接用取消令牌也一样
        var t2 = fx.Start("general-dev", out _);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
        var direct = fx.Direct(t2, IsolationLevel.AppContainer, OsProbe.Python!, ["-c", "import time; time.sleep(60)"], cancel: cts.Token);
        Assert.True(direct.Cancelled);
        Assert.True(direct.Duration < TimeSpan.FromSeconds(20));
    }

    [OsFact]
    public void MaxActiveProcesses_is_enforced()
    {
        var t = fx.Start("general-dev", out _);
        string[] nested = ["/d", "/c", "cmd", "/d", "/c", "cmd", "/d", "/c", "echo", "deep-ok"];
        var control = fx.Direct(t, IsolationLevel.AppContainer, OsFixture.Cmd, nested, maxProcesses: 32);
        Assert.Contains("deep-ok", control.StdOut);
        var limited = fx.Direct(t, IsolationLevel.AppContainer, OsFixture.Cmd, nested, maxProcesses: 2);
        Assert.DoesNotContain("deep-ok", limited.StdOut);
    }

    [OsPythonFact]
    public void Command_line_quoting_round_trips_awkward_arguments()
    {
        var t = fx.Start("general-dev", out var ws);
        File.WriteAllText(Path.Combine(ws.Root, "argv.py"), "import sys, json\nprint(json.dumps(sys.argv[1:]))\n");
        string[] args =
        [
            "plain", "with space", "quo\"te", @"back\slash", @"trailing\", @"double-trailing\\", "", "a\"b c\\\"d", @"C:\Program Files\x y\", "tab\there",
            "%PATH%", "&|<>^", "中文 参数", "'single'", "--flag=value with space", @"\\server\share",
        ];
        var r = fx.Direct(t, IsolationLevel.AppContainer, OsProbe.Python!, ["-X", "utf8", "argv.py", .. args]);
        Assert.Equal(0, r.ExitCode);
        var echoed = JsonSerializer.Deserialize<string[]>(r.StdOut.Trim());
        Assert.Equal(args, echoed);
    }

    [OsDotnetFact]
    public async Task Broker_builds_and_runs_a_generated_console_project_inside_the_container()
    {
        var t = fx.Start("general-dev", out var ws);
        string proj = Path.Combine(ws.Root, "demo");
        Directory.CreateDirectory(proj);
        File.WriteAllText(Path.Combine(proj, "demo.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><UseAppHost>false</UseAppHost><Nullable>enable</Nullable></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(proj, "Program.cs"), "System.Console.WriteLine(\"built-in-sandbox \" + (2 + 3));");

        var build = await fx.Rt.Broker.InvokeAsync(t.TaskId, ToolCall.Of(ToolIds.DotnetBuild, ("project", @"demo\demo.csproj")));
        Assert.True(build.Executed && build.Success, build.Error + "\n" + build.Output);
        Assert.Equal(Decision.Allow, build.Decision.Decision);
        Assert.Equal(EnforcementKind.OsBoundary, build.Decision.Enforcement);
        Assert.Equal(IsolationLevel.AppContainer, build.Sandbox!.IsolationApplied);
        Assert.True(build.Sandbox.PeakJobMemoryBytes > 0);
        Assert.True(build.Sandbox.CpuTime > TimeSpan.Zero);
        string dll = Path.Combine(proj, "bin", "Debug", "net10.0", "demo.dll");
        Assert.True(File.Exists(dll));

        var run = await fx.Rt.Broker.InvokeAsync(t.TaskId, ToolCall.Of(ToolIds.DotnetRun, ("assembly", @"demo\bin\Debug\net10.0\demo.dll")));
        Assert.True(run.Success, run.Error);
        Assert.Contains("built-in-sandbox 5", run.Output);

        var exec = fx.Rt.Audit.Query(e => e.Type == AuditTypes.ToolExec && e.TaskId == t.TaskId && e.ToolId == ToolIds.DotnetBuild);
        Assert.Equal("OsBoundary", Assert.Single(exec).Enforcement);
    }

    [OsFact]
    public async Task After_RevokeWrite_a_new_sandboxed_process_can_no_longer_write()
    {
        var t = fx.Start("general-dev", out var ws);
        var before = await fx.Shell(t, "echo a-content> a.txt");
        Assert.True(before.Success, before.Error);
        Assert.True(File.Exists(Path.Combine(ws.Root, "a.txt")));

        fx.Rt.Tasks.RevokeWrite(t.TaskId);

        var after = await fx.Shell(t, "echo b-content> b.txt");
        Assert.True(after.Executed);
        Assert.False(File.Exists(Path.Combine(ws.Root, "b.txt")), "收回写入权限后，受控进程仍然写入了工作区");
        var overwrite = await fx.Shell(t, "echo overwritten> a.txt");
        Assert.Contains("a-content", File.ReadAllText(Path.Combine(ws.Root, "a.txt")));
        _ = overwrite;
        // 读取权限仍在
        var read = await fx.Shell(t, "type a.txt");
        Assert.Contains("a-content", read.Output);
        // 工具代理这一层也同步变成只读
        var brokerWrite = await fx.Rt.Broker.InvokeAsync(t.TaskId, ToolCall.Of(ToolIds.FsWrite, ("path", "c.txt"), ("content", "x")));
        Assert.False(brokerWrite.Executed);
        Assert.Equal(Decision.ReadOnly, brokerWrite.Decision.Decision);
    }

    [OsFact]
    public async Task After_the_task_ends_the_container_identity_has_no_access_left()
    {
        var t = fx.Start("general-dev", out var ws);
        File.WriteAllText(Path.Combine(ws.Root, "hello.txt"), "workspace-file-ok");
        Assert.True((await fx.Shell(t, "type hello.txt")).Success);
        var sid = AppContainerIdentity.Derive(t.ContainerName);
        Assert.True(SandboxAcl.HasAllowEntry(ws.Root, sid));
        Assert.True(SandboxAcl.HasAllowEntry(Path.Combine(ws.Root, "hello.txt"), sid)); // 继承下来的访问项

        fx.Rt.Tasks.End(t.TaskId, TaskState.Completed, "完成");

        Assert.False(SandboxAcl.HasAllowEntry(ws.Root, sid));
        Assert.False(SandboxAcl.HasAllowEntry(Path.Combine(ws.Root, "hello.txt"), sid));
        Assert.False(SandboxAcl.HasAllowEntry(Path.Combine(ws.Root, t.Profile.TempPath), sid));
        // 任务结束后，它的容器配置文件也被删除（每个任务有自己的容器身份）。
        Assert.DoesNotContain(t.ContainerName, fx.Rt.Isolation.RegisteredProfiles);
        // 绕过管理器、直接用同一个容器名再启动进程：要么根本启动不了（配置文件已删除），要么读不到工作区。
        string sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
        int? exit = null;
        try
        {
            exit = SandboxLauncher.Run(new SandboxSpec
            {
                Executable = OsFixture.Cmd, Arguments = ["/d", "/c", "type", Path.Combine(ws.Root, "hello.txt")], WorkingDirectory = sys,
                Environment = SandboxEnvironment.Build(sys, fx.Dir.Sub("post-end-temp"), []), Isolation = IsolationLevel.AppContainer,
                ContainerName = t.ContainerName, Timeout = TimeSpan.FromSeconds(30), MaxActiveProcesses = 8,
            }).ExitCode;
        }
        catch (System.ComponentModel.Win32Exception) { /* 配置文件已删除，进程创建失败 */ }
        Assert.True(exit is null or not 0);
        // 工具代理也不再执行
        var late = await fx.Shell(t, "type hello.txt");
        Assert.False(late.Executed);
    }

    [OsFact]
    public async Task IsolationManager_refuses_to_change_permissions_outside_its_own_home()
    {
        string outside = fx.Dir.Sub("pretend-real-project");
        File.WriteAllText(Path.Combine(outside, "main.cs"), "// fictional");
        var ws = fx.Rt.Workspaces.Register("ws-outside-" + Guid.NewGuid().ToString("N")[..6], "数据目录之外的目录", outside, "general-dev");
        // 第一层：运行时不为数据目录之外的工作区创建任务。
        Assert.Throws<InvalidOperationException>(() => fx.Rt.StartTask(ws, "general-dev", Harness.Agent(), "越界工作区"));
        // 第二层：即使绕过运行时、直接向任务管理器登记了这样的任务，隔离管理器也拒绝改它的访问权限。
        var t = fx.Rt.Tasks.StartTask(Harness.Agent(), ws, fx.Rt.Profiles.Find("general-dev")!, "越界工作区");
        var sid = AppContainerIdentity.Derive(t.ContainerName);

        Assert.Throws<InvalidOperationException>(() => fx.Rt.Isolation.PrepareTask(t));
        Assert.False(SandboxAcl.HasAllowEntry(outside, sid));

        var r = await fx.Shell(t, "type main.cs");
        Assert.False(r.Success);
        Assert.DoesNotContain("fictional", r.Output);
        Assert.False(SandboxAcl.HasAllowEntry(outside, sid));
        Assert.False(SandboxAcl.HasAllowEntry(Path.Combine(outside, "main.cs"), sid));
    }

    [OsFact]
    public async Task Subagent_with_a_narrower_write_root_is_confined_by_the_operating_system()
    {
        var parent = fx.Start("general-dev", out var ws);
        Directory.CreateDirectory(Path.Combine(ws.Root, "src"));
        Directory.CreateDirectory(Path.Combine(ws.Root, "docs"));
        File.WriteAllText(Path.Combine(ws.Root, "src", "logic.cs"), "// parent-owned-source");

        var requested = new PermissionScope
        {
            ReadRoots = [ws.Root], WriteRoots = [Path.Combine(ws.Root, "docs")],
            Tools = new HashSet<string> { ToolIds.ShellExec, ToolIds.FsRead, ToolIds.FsWrite },
        };
        var (result, decision) = fx.Rt.SpawnSubtask(parent.TaskId, Harness.Agent("doc-agent"), requested, "整理文档");
        Assert.True(decision.Permits);
        var child = result!.Session;
        Assert.NotEqual(parent.ContainerName, child.ContainerName);
        Assert.NotEqual(AppContainerIdentity.Derive(parent.ContainerName), AppContainerIdentity.Derive(child.ContainerName));

        var ok = await fx.Shell(child, @"echo doc-by-child> docs\guide.md");
        Assert.True(ok.Success, ok.Error);
        Assert.True(File.Exists(Path.Combine(ws.Root, "docs", "guide.md")));

        // 通用命令在策略层是放行的（只能靠隔离约束），真正拦住它的是操作系统
        var bad = await fx.Shell(child, @"echo tampered-by-child> src\logic.cs");
        Assert.Equal(Decision.Isolate, bad.Decision.Decision);
        Assert.True(bad.Executed);
        Assert.Equal("// parent-owned-source", File.ReadAllText(Path.Combine(ws.Root, "src", "logic.cs")));
        var newFile = await fx.Shell(child, @"echo x> src\new-by-child.cs");
        Assert.False(File.Exists(Path.Combine(ws.Root, "src", "new-by-child.cs")));
        _ = newFile;
        var rootFile = await fx.Shell(child, "echo x> root-by-child.txt");
        Assert.False(File.Exists(Path.Combine(ws.Root, "root-by-child.txt")));
        _ = rootFile;

        // 子代理可以读父任务的源码（读取范围包含整个工作区）
        var read = await fx.Shell(child, @"type src\logic.cs");
        Assert.Contains("parent-owned-source", read.Output);

        // 父任务自己仍然可以写 src
        var parentWrite = await fx.Shell(parent, @"echo parent-edit> src\by-parent.cs");
        Assert.True(parentWrite.Success, parentWrite.Error);
        Assert.True(File.Exists(Path.Combine(ws.Root, "src", "by-parent.cs")));

        // 父任务结束 → 子代理的容器身份也失去访问项
        var childSid = AppContainerIdentity.Derive(child.ContainerName);
        Assert.True(SandboxAcl.HasAllowEntry(Path.Combine(ws.Root, "docs"), childSid));
        fx.Rt.Tasks.End(parent.TaskId, TaskState.Completed, "主任务完成");
        Assert.False(SandboxAcl.HasAllowEntry(Path.Combine(ws.Root, "docs"), childSid));
        Assert.False(SandboxAcl.HasAllowEntry(ws.Root, childSid));
    }

    [OsFact]
    public async Task Tasks_in_different_workspaces_are_isolated_from_each_other_by_the_operating_system()
    {
        var a = fx.Start("general-dev", out var wsA);
        var b = fx.Start("general-dev", out var wsB);
        File.WriteAllText(Path.Combine(wsB.Root, "b-only.txt"), "PROJECT-B-CONTENT");
        Assert.True((await fx.Shell(b, "type b-only.txt")).Success);
        var cross = await fx.Shell(a, $"type \"{Path.Combine(wsB.Root, "b-only.txt")}\"");
        Assert.False(cross.Success);
        Assert.DoesNotContain("PROJECT-B-CONTENT", cross.Output);
        var crossWrite = await fx.Shell(a, $"echo x> \"{Path.Combine(wsB.Root, "from-a.txt")}\"");
        Assert.False(File.Exists(Path.Combine(wsB.Root, "from-a.txt")));
        _ = crossWrite;
        Assert.NotEqual(a.ContainerName, b.ContainerName);
    }

    [OsFact]
    public async Task Executed_shell_command_text_and_output_never_reach_the_audit_log()
    {
        var t = fx.Start("general-dev", out _);
        var r = await fx.Shell(t, "echo UNIQUE-EXECUTED-COMMAND-3d9f1b");
        Assert.True(r.Success);
        Assert.Contains("UNIQUE-EXECUTED-COMMAND-3d9f1b", r.Output); // 调用方拿得到输出
        string audit = fx.AllAuditText();
        Assert.DoesNotContain("UNIQUE-EXECUTED-COMMAND-3d9f1b", audit);
        var exec = fx.Rt.Audit.Query(e => e.Type == AuditTypes.ToolExec && e.TaskId == t.TaskId);
        var e = Assert.Single(exec);
        Assert.Equal("Isolate", e.Decision);
        Assert.Equal("OsBoundary", e.Enforcement);
        Assert.Equal(0, e.ExitCode);
    }

    [OsFact]
    public void Launcher_does_not_silently_downgrade_when_the_container_cannot_be_used()
    {
        var t = fx.Start("general-dev", out _);
        // 没有注册过配置文件的容器名：必须抛异常，而不是悄悄以无隔离方式运行
        string temp = fx.Dir.Sub("no-profile-temp");
        string sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var spec = new SandboxSpec
        {
            Executable = OsFixture.Cmd, Arguments = ["/d", "/c", "echo", "ran-unisolated"], WorkingDirectory = sys,
            Environment = SandboxEnvironment.Build(sys, temp, []), Isolation = IsolationLevel.AppContainer,
            ContainerName = "AgentGuard.Test.NeverRegistered." + Guid.NewGuid().ToString("N")[..8], Timeout = TimeSpan.FromSeconds(20),
        };
        try
        {
            var r = SandboxLauncher.Run(spec);
            // 如果系统允许不注册配置文件就启动，那它也必须真的在容器里
            Assert.Equal(IsolationLevel.AppContainer, r.IsolationApplied);
            Assert.StartsWith("S-1-15-2-", r.ContainerSid);
        }
        catch (System.ComponentModel.Win32Exception) { /* 预期：启动失败并抛出 */ }
        Assert.Throws<ArgumentException>(() => SandboxLauncher.Run(spec with { ContainerName = "" }));
        _ = t;
    }
}

/// <summary>运行器里不需要启动进程的纯函数。</summary>
[Trait("Category", Cat.PolicyUnit)]
public sealed class RunnerUnitTests
{
    [Fact]
    public void BuildCommandLine_quotes_per_windows_rules()
    {
        Assert.Equal("a.exe plain", SandboxLauncher.BuildCommandLine("a.exe", ["plain"]));
        Assert.Equal("\"C:\\Program Files\\x.exe\" \"with space\" \"\"", SandboxLauncher.BuildCommandLine(@"C:\Program Files\x.exe", ["with space", ""]));
        Assert.Equal("a.exe \"quo\\\"te\"", SandboxLauncher.BuildCommandLine("a.exe", ["quo\"te"]));
        Assert.Equal("a.exe \"trailing space\\\\\"", SandboxLauncher.BuildCommandLine("a.exe", [@"trailing space\"]));
        Assert.Equal(@"a.exe back\slash\", SandboxLauncher.BuildCommandLine("a.exe", [@"back\slash\"]));
    }

    [Fact]
    public void Environment_block_is_sorted_terminated_and_rejects_malformed_names()
    {
        string block = SandboxLauncher.BuildEnvironmentBlock(new Dictionary<string, string> { ["b"] = "2", ["A"] = "1" });
        Assert.Equal("A=1\0b=2\0\0", block);
        Assert.Throws<ArgumentException>(() => SandboxLauncher.BuildEnvironmentBlock(new Dictionary<string, string> { ["A=B"] = "x" }));
        Assert.Throws<ArgumentException>(() => SandboxLauncher.BuildEnvironmentBlock(new Dictionary<string, string> { [""] = "x" }));
        Assert.Throws<ArgumentException>(() => SandboxLauncher.BuildEnvironmentBlock(new Dictionary<string, string> { ["A"] = "x\0INJECTED=1" }));
    }

    [Fact]
    public void SplitArgs_is_quote_aware()
    {
        Assert.Empty(ToolBroker.SplitArgs(null));
        Assert.Empty(ToolBroker.SplitArgs("   "));
        Assert.Equal(["a", "b c", "d"], ToolBroker.SplitArgs("a \"b c\" d"));
        Assert.Equal(["", "x"], ToolBroker.SplitArgs("\"\" x"));
        Assert.Equal([@"C:\dir with space\f.txt"], ToolBroker.SplitArgs("\"C:\\dir with space\\f.txt\""));
        Assert.Equal(["a", "b"], ToolBroker.SplitArgs("  a   b  "));
    }

    [Fact]
    public void Sandbox_environment_contains_no_host_specific_secrets_and_points_home_into_the_workspace()
    {
        using var dir = new TempDir();
        string ws = dir.Sub("ws");
        string temp = Path.Combine(ws, ".agentguard", "tmp");
        Environment.SetEnvironmentVariable("AGENTGUARD_TEST_FAKE_TOKEN_2", "FAKE-VALUE-SHOULD-NOT-PROPAGATE");
        try
        {
            var env = SandboxEnvironment.Build(ws, temp, [@"C:\Program Files\dotnet"]);
            Assert.DoesNotContain("AGENTGUARD_TEST_FAKE_TOKEN_2", env.Keys);
            Assert.DoesNotContain(env.Values, v => v.Contains("FAKE-VALUE-SHOULD-NOT-PROPAGATE"));
            foreach (var key in new[] { "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "DOTNET_CLI_HOME", "NUGET_PACKAGES" })
                Assert.True(PathGuard.IsUnder(env[key], ws), $"{key} 指向了工作区之外: {env[key]}");
            Assert.Equal("agentguard-task", env["USERNAME"]);
            Assert.Equal("1", env["AGENTGUARD_CONTROLLED"]);
            Assert.DoesNotContain(Environment.GetEnvironmentVariable("PATH")!, env["PATH"]);
            Assert.All(env["PATH"].Split(';'), p => Assert.False(p.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase)));
        }
        finally { Environment.SetEnvironmentVariable("AGENTGUARD_TEST_FAKE_TOKEN_2", null); }
    }

    [Fact]
    public void AppContainer_identity_derivation_is_stable_and_validated()
    {
        var a = AppContainerIdentity.Derive("AgentGuard.Test.A");
        Assert.Equal(a, AppContainerIdentity.Derive("AgentGuard.Test.A"));
        Assert.NotEqual(a, AppContainerIdentity.Derive("AgentGuard.Test.B"));
        Assert.StartsWith("S-1-15-2-", a.Value);
        Assert.Throws<ArgumentException>(() => AppContainerIdentity.Derive(""));
        Assert.Throws<ArgumentException>(() => AppContainerIdentity.Derive(new string('x', 65)));
    }

    [Fact]
    public void Disabled_isolation_registers_nothing_and_reports_unavailable()
    {
        using var dir = new TempDir();
        var mgr = new IsolationManager(new GuardHome(Path.Combine(dir.Path, "home")), enabledByUser: false);
        Assert.False(mgr.AppContainerAvailable);
        Assert.False(mgr.EnabledByUser);
        Assert.Empty(mgr.RegisteredProfiles);
        Assert.NotEmpty(mgr.Detail);
        Assert.False(File.Exists(Path.Combine(dir.Path, "home", "isolation.json")));
    }
}
