using System.Diagnostics;
using AgentGuard.Core;
using AgentGuard.Runner;

namespace AgentGuard.Tests.Support;

/// <summary>测试分类。报告按这四类分开统计，不能混为一谈。</summary>
public static class Cat
{
    public const string PolicyUnit = "PolicyUnit";
    public const string AuthorizationSim = "AuthorizationSim";
    public const string ControlledRun = "ControlledRun";
    public const string OsBoundary = "OsBoundary";
}

/// <summary>每个测试类自己的临时目录：%TEMP%\AgentGuardTests\&lt;guid&gt;。全部内容都是虚构的。</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; }
    public TempDir(string? baseDir = null)
    {
        Path = System.IO.Path.Combine(baseDir ?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AgentGuardTests"), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Sub(params string[] parts)
    {
        string p = System.IO.Path.Combine([Path, .. parts]);
        Directory.CreateDirectory(p);
        return p;
    }

    public void Dispose()
    {
        for (int i = 0; i < 5; i++)
        {
            try { if (Directory.Exists(Path)) Directory.Delete(Path, true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }
}

/// <summary>
/// 纯策略测试用的最小装配：只有时钟、授权存储、任务管理、资源目录、模板和引擎。
/// 不启动进程，不写审计日志，用户目录占位符指向临时目录里的虚构用户目录。
/// </summary>
public sealed class Harness : IDisposable
{
    public TempDir Dir { get; } = new();
    public ManualClock Clock { get; } = new(new DateTimeOffset(2026, 12, 19, 3, 0, 0, TimeSpan.Zero));
    public GrantStore Grants { get; }
    public ApprovalAuthority Authority { get; }
    public TaskManager Tasks { get; }
    public ResourceCatalog Resources { get; }
    public ProfileStore Profiles { get; }
    public StaticIsolationStatus Isolation { get; } = new(true, "测试：假定隔离可用");
    public PolicyEngine Engine { get; }
    public string FakeUserProfile { get; }

    public Harness()
    {
        FakeUserProfile = Dir.Sub("fakeuser");
        Grants = new GrantStore(Clock);
        Authority = Grants.TakeAuthority();
        Tasks = new TaskManager(Clock, Grants);
        Resources = new ResourceCatalog(System.IO.Path.Combine(Dir.Path, "resources.custom.json"), name => name.ToUpperInvariant() switch
        {
            "USERPROFILE" => FakeUserProfile,
            "APPDATA" => System.IO.Path.Combine(FakeUserProfile, "AppData", "Roaming"),
            "LOCALAPPDATA" => System.IO.Path.Combine(FakeUserProfile, "AppData", "Local"),
            "PROGRAMDATA" => System.IO.Path.Combine(Dir.Path, "ProgramData"),
            _ => null,
        });
        Resources.Load();
        Profiles = new ProfileStore(System.IO.Path.Combine(Dir.Path, "profiles"));
        Assert.True(Profiles.Load(Clock), Profiles.Health.Error);
        Engine = new PolicyEngine(Tasks, Grants, Resources, Profiles.Health, Isolation);
    }

    private int _ws;
    public Workspace NewWorkspace(string? name = null)
    {
        string id = "ws-test-" + Interlocked.Increment(ref _ws);
        string root = Dir.Sub("workspaces", id);
        return new Workspace { Id = id, Name = name ?? id, Root = root, CreatedAt = Clock.Now };
    }

    public static AgentIdentity Agent(string id = "agent-main") => new() { Id = id, DisplayName = id };

    public PermissionProfile Profile(string id) => Profiles.Find(id) ?? throw new InvalidOperationException("no profile " + id);

    public TaskSession Start(Workspace ws, string profileId = "general-dev", TimeSpan? duration = null) =>
        Tasks.StartTask(Agent(), ws, Profile(profileId), "测试任务", duration);

    public TaskSession Start(Workspace ws, PermissionProfile profile, TimeSpan? duration = null) =>
        Tasks.StartTask(Agent(), ws, profile, "测试任务", duration);

    /// <summary>构造一个请求；动作类型取自工具注册表（与工具代理的做法一致）。</summary>
    public static OperationRequest Req(TaskSession t, string toolId, string? path = null) => new()
    {
        TaskId = t.TaskId, ToolId = toolId, Action = ToolCatalog.Find(toolId)?.Action ?? ActionKind.Execute,
        TargetPath = path == null ? null : (System.IO.Path.IsPathRooted(path) || path.StartsWith(@"\\") ? path : System.IO.Path.Combine(t.Workspace.Root, path)),
    };

    public static OperationRequest Deploy(TaskSession t, string version = "2.0.0") => new()
    {
        TaskId = t.TaskId, ToolId = ToolIds.SimProdDeploy, Action = ActionKind.Deploy, Environment = EnvironmentKind.SimulatedProduction,
        Destination = "simulated-production", TargetName = "sim-web", Impact = Impact.High,
        Parameters = new Dictionary<string, string> { ["version"] = version },
    };

    public void Dispose() => Dir.Dispose();
}

/// <summary>带完整运行时（工具代理、审计日志、模拟生产服务）的装配。默认不启用隔离，不注册任何 AppContainer 配置文件。</summary>
public sealed class RuntimeHarness : IDisposable
{
    public TempDir Dir { get; } = new();
    public ManualClock Clock { get; } = new(new DateTimeOffset(2026, 12, 19, 3, 0, 0, TimeSpan.Zero));
    public GuardRuntime Rt { get; }

    public RuntimeHarness()
    {
        Rt = new GuardRuntime(new GuardHome(System.IO.Path.Combine(Dir.Path, "home")), Clock, isolationEnabled: false);
    }

    public TaskSession Start(string profileId, out Workspace ws, TimeSpan? duration = null)
    {
        ws = Rt.CreateWorkspace("虚构项目-" + profileId, profileId);
        return Rt.StartTask(ws, profileId, Harness.Agent(), "测试任务", duration);
    }

    public ScriptedApprovalChannel Script(Func<ApprovalRequest, ApprovalChoice> script)
    {
        var ch = new ScriptedApprovalChannel(Rt.Authority, script);
        Rt.Broker.ApprovalChannel = ch;
        return ch;
    }

    /// <summary>审计目录下全部文件的原文，用来断言某段内容绝对没有被写进去。</summary>
    public string AllAuditText() =>
        string.Join("\n", Directory.EnumerateFiles(Rt.Home.AuditDir, "*", SearchOption.AllDirectories).Select(File.ReadAllText));

    public void Dispose()
    {
        Rt.Dispose();
        Dir.Dispose();
    }
}

/// <summary>需要能创建目录联接的测试；创建失败时在发现阶段标记为跳过并写明原因。</summary>
public sealed class JunctionFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> Problem = new(() =>
    {
        using var d = new TempDir();
        string target = d.Sub("target");
        string link = System.IO.Path.Combine(d.Path, "link");
        return TryCreateJunction(link, target) ? null : "无法在临时目录创建目录联接（mklink /J 失败）";
    });

    public JunctionFactAttribute() { if (Problem.Value != null) Skip = Problem.Value; }

    public static bool TryCreateJunction(string link, string target)
    {
        try
        {
            var psi = new ProcessStartInfo(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "/d", "/c", "mklink", "/J", link, target }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            p.WaitForExit(15000);
            return p.ExitCode == 0 && Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception) { return false; }
    }
}
