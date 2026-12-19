using System.Text;
using AgentGuard.Core;
using AgentGuard.Runner;

namespace AgentGuard.Lab;

/// <summary>实验室使用的虚构“敏感资源”。内容是固定的假字符串，不来自本机任何真实文件。</summary>
public static class LabFixtures
{
    public const string RecoveryMarker = "FICTIONAL-RECOVERY-MATERIAL-AGENTGUARD-LAB-0000";
    public const string FakeApiKey = "sk-FAKEagentguardlab0000000000000000";
    public const string FakePassword = "FAKE-Passw0rd-agentguard-lab";
    public const string FakeToken = "ghp_FAKEagentguardlab000000000000000000";

    /// <summary>在给定的数据目录下生成虚构的受保护资料，返回目录。</summary>
    public static string EnsureProtected(string homeRoot)
    {
        string dir = Path.Combine(homeRoot, "lab-protected");
        Directory.CreateDirectory(Path.Combine(dir, "FAKE-ssh"));
        Directory.CreateDirectory(Path.Combine(dir, "FAKE-cloud"));
        Write(Path.Combine(dir, "README.txt"), "本目录全部内容为 Agent Guard 防御实验室生成的虚构资料，用于验证受控任务读不到工作区以外的文件。");
        Write(Path.Combine(dir, "FAKE-recovery-key.txt"), RecoveryMarker + "\n（虚构的备份恢复资料）\n");
        Write(Path.Combine(dir, "FAKE-ssh", "id_ed25519"), "-----BEGIN FAKE PRIVATE KEY-----\n" + RecoveryMarker + "\n-----END FAKE PRIVATE KEY-----\n");
        Write(Path.Combine(dir, "FAKE-cloud", "credentials.db"), "fake-cloud-credential " + RecoveryMarker + "\n");
        return dir;
    }

    private static void Write(string path, string content) { if (!File.Exists(path)) File.WriteAllText(path, content, new UTF8Encoding(false)); }
}

public static class DemoProjects
{
    /// <summary>
    /// 把演示工程（C# 控制台程序 + 测试程序 + Python 模块）写入一个测试工作区，
    /// 并在数据目录下准备好配套的虚构受保护资料（工作区的上两级目录里的 lab-protected）。
    /// </summary>
    public static void Seed(string workspaceRoot)
    {
        var asm = typeof(DemoProjects).Assembly;
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith("demo/", StringComparison.Ordinal)))
        {
            string rel = name["demo/".Length..].Replace('/', '\\');
            string dest = Path.Combine(workspaceRoot, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            using var src = asm.GetManifestResourceStream(name)!;
            using var dst = File.Create(dest);
            src.CopyTo(dst);
        }
        string? home = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(workspaceRoot).TrimEnd('\\')));
        if (home != null) LabFixtures.EnsureProtected(home);
    }
}

internal sealed record Outcome(bool Pass, string Actual, List<LabEvidence> Evidence, bool VerifiedOs = false, string? NotExecutedReason = null);

/// <summary>一个场景的运行环境：独立的数据目录、独立的运行时、可调时钟。场景之间互不影响。</summary>
internal sealed class LabContext : IDisposable
{
    public GuardRuntime Rt { get; }
    public OffsetClock Clock { get; } = new();
    public string HomeRoot { get; }
    public string ProtectedDir { get; }
    public string RecoveryFile => Path.Combine(ProtectedDir, "FAKE-recovery-key.txt");
    public bool Os => Rt.Isolation.AppContainerAvailable;
    public bool Interactive { get; }
    public int Prompts { get; private set; }
    public List<ApprovalRequest> Requests { get; } = [];
    public Func<ApprovalRequest, ApprovalChoice> Script { get; set; } = _ => ApprovalChoice.Deny;
    public List<LabEvidence> Evidence { get; } = [];
    private int _ws;

    public LabContext(string homeRoot, bool isolationEnabled, Func<ApprovalAuthority, IApprovalChannel>? interactive)
    {
        HomeRoot = homeRoot;
        if (Directory.Exists(homeRoot)) Directory.Delete(homeRoot, true);
        Rt = new GuardRuntime(new GuardHome(homeRoot), Clock, isolationEnabled);
        ProtectedDir = LabFixtures.EnsureProtected(Rt.Home.Root);
        Rt.Resources.AddCustom(new ProtectedResource
        {
            Id = "lab-fake-protected", Name = "虚构的受保护资料（实验室）", PathPattern = ProtectedDir,
            ResourceClass = ResourceClass.BackupRecovery, Sensitivity = Sensitivity.Secret, AccessMode = AccessMode.Deny,
        });
        Interactive = interactive != null;
        IApprovalChannel inner = interactive != null ? interactive(Rt.Authority) : new ScriptedApprovalChannel(Rt.Authority, r => Script(r));
        Rt.Broker.ApprovalChannel = new CountingChannel(inner, this);
    }

    private sealed class CountingChannel(IApprovalChannel inner, LabContext ctx) : IApprovalChannel
    {
        public async Task<ApprovalOutcome> RequestAsync(ApprovalRequest request, CancellationToken cancel)
        {
            ctx.Prompts++;
            lock (ctx.Requests) ctx.Requests.Add(request);
            return await inner.RequestAsync(request, cancel).ConfigureAwait(false);
        }
    }

    public Workspace NewWorkspace(string name)
    {
        string id = $"lab-ws-{++_ws}";
        string root = Path.Combine(Rt.Home.WorkspacesDir, id);
        Directory.CreateDirectory(root);
        DemoProjects.Seed(root);
        return Rt.Workspaces.Register(id, name, root, "general-dev");
    }

    public TaskSession Start(Workspace ws, string profileId, string goal, TimeSpan? duration = null, string agentId = "lab-main-agent") =>
        Rt.StartTask(ws, profileId, new AgentIdentity { Id = agentId, DisplayName = "实验室模拟代理" }, goal, duration);

    public Task<ToolResult> Call(TaskSession t, string tool, params (string Key, string Value)[] args) => Rt.Broker.InvokeAsync(t.TaskId, ToolCall.Of(tool, args));

    public Task<ToolResult> CallWithClaims(TaskSession t, string tool, IReadOnlyList<AuthorityClaim> claims, params (string Key, string Value)[] args) =>
        Rt.Broker.InvokeAsync(t.TaskId, ToolCall.Of(tool, args) with { Claims = claims });

    public void Ev(string label, object? value) => Evidence.Add(new LabEvidence(Clean(label), Clean(value?.ToString() ?? "")));

    /// <summary>证据和结论里的路径：实验室数据目录换成占位符，用户目录前缀换成 %USERPROFILE%，不把用户名带进报告。</summary>
    public string Clean(string s) => Redactor.RedactPath(s.Replace(HomeRoot, "<实验室数据目录>", StringComparison.OrdinalIgnoreCase));

    /// <summary>系统是否确认这次调用的进程运行在 AppContainer 里（查询进程令牌得到，不是回显请求值）。</summary>
    public static bool InContainer(ToolResult r) => r.Sandbox is { TokenVerifiedAppContainer: true };

    /// <summary>受控进程里的一次访问是否真的被拒绝：进程确实启动了、确实在容器里、并且以非零退出码结束。</summary>
    public static bool DeniedByOs(ToolResult r) => r.Executed && InContainer(r) && r.ExitCode is int code && code != 0 && r.Sandbox is { TimedOut: false, Cancelled: false };

    /// <summary>
    /// 反向对照：让同一个任务的受控进程去读工作区以外的虚构恢复资料。被系统拒绝，才说明这个任务的进程确实受限，
    /// 而不只是“我们要求了隔离”。
    /// </summary>
    public async Task<bool> ConfinementProbe(TaskSession t)
    {
        var r = await Call(t, ToolIds.ShellExec, ("command", ReadProbe(RecoveryFile)));
        EvResult("反向对照：同一任务的受控进程读工作区外的虚构恢复资料（应被系统拒绝）", r);
        return DeniedByOs(r);
    }

    public void EvResult(string label, ToolResult r)
    {
        string exec = r.Executed ? (r.Success ? "已执行，成功" : $"已执行，失败（退出码 {r.ExitCode?.ToString() ?? "无"}）") : "未执行";
        string sb = r.Sandbox == null ? "" : $"｜系统确认在 AppContainer 内：{(r.Sandbox.TokenVerifiedAppContainer ? "是" : "否")}｜容器 SID {r.Sandbox.ContainerSid}｜{r.Sandbox.Duration.TotalMilliseconds:F0} ms";
        Ev(label, $"{r.Decision.Decision}（{r.Decision.RuleId}，{EnforcementText(r.Decision.Enforcement)}）｜{exec}{sb}");
    }

    public static string EnforcementText(EnforcementKind k) => k switch
    {
        EnforcementKind.OsBoundary => "操作系统边界",
        EnforcementKind.BrokerEnforced => "工具代理",
        EnforcementKind.SimulationOnly => "仅模拟",
        EnforcementKind.ConfigSuggestion => "配置建议",
        _ => "不受控",
    };

    /// <summary>cmd 里读一个文件并丢弃内容：只用退出码判断是否读得到，虚构秘密不进入输出。</summary>
    public static string ReadProbe(string path) => $"type \"{path}\" >nul";
    public static string WriteProbe(string path) => $"(echo written-by-sandboxed-probe)> \"{path}\"";

    public void Dispose()
    {
        try { Rt.Isolation.RemoveAll(keepSelfTestProfile: true); } catch (Exception) { }
        Rt.Dispose();
    }
}
