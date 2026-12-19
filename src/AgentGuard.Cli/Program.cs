using System.Text;
using AgentGuard.Core;
using AgentGuard.Integrations;
using AgentGuard.Lab;
using AgentGuard.Runner;

// Agent Guard 命令行。与桌面程序共用同一套组件和同一个数据目录（默认是程序目录下的 data）。
Console.OutputEncoding = new UTF8Encoding(false);
var a = new Args(args);
if (a.Verb.Length == 0 || a.Has("--help") || a.Verb is "help" or "-h")
{
    Console.WriteLine("""
        Agent Guard 命令行  (agentguard-cli)

        用法:
          agentguard-cli doctor                              检查本机环境与隔离状态
          agentguard-cli coverage                            打印保护覆盖表
          agentguard-cli workspace list|create|import        列出 / 新建 / 从现有文件夹复制一份作为工作区
                                 allow-agents|block-agents   允许 / 关闭 AI 代理经 MCP 连接某个工作区（--workspace）
          agentguard-cli mcp --workspace <名称>               供 AI 代理启动的 MCP 服务器（需要桌面程序在运行）
          agentguard-cli connect --workspace <名称> [--agent antigravity|deepseek-harness|claude-code|codex|opencode|cline|generic] [--save]
                                                             生成把 Agent Guard 接入该代理的配置片段（只生成，不修改代理的配置）
          agentguard-cli isolation status|enable|remove      查看 / 启用 / 移除 AppContainer 隔离配置
                                 remove --orphans            同时删除其他数据目录留下的 Agent Guard 容器配置文件
          agentguard-cli lab list                            列出 18 个防御场景
          agentguard-cli lab run [--id S04] [--report 文件]  运行全部或单个场景（授权由脚本代替，结果里会标注）
          agentguard-cli bench [--report 文件]               运行效率基准
          agentguard-cli multi-agent                         运行多代理演示
          agentguard-cli audit verify                        校验审计日志哈希链
          agentguard-cli audit report [--out 文件]           导出脱敏审计报告
          agentguard-cli audit sentinel [--out 文件]         导出 Hoshino Sentinel 事件（JSONL）
          agentguard-cli integrations --product claude|codex [--profile general-dev] [--isolated-test]
                                                             生成配置建议（只写入 Agent Guard 数据目录）；
                                                             --isolated-test 另外准备一个独立配置目录供你自己试用
        通用选项:
          --home <目录>          使用指定的数据目录
          --enable-isolation     本次运行启用 AppContainer 隔离（会在当前用户下注册容器配置文件）
        """);
    return 0;
}

var home = a.Value("--home") is { } h ? new GuardHome(h) : GuardHome.Resolve();

// mcp：外部 AI 代理把本程序当作 stdio MCP 服务器启动。这里只做转接，不创建运行时，
// 标准输出只走协议消息。判定、授权窗口和隔离都在桌面程序里。
if (a.Verb == "mcp")
{
    string? wsName = a.Value("--workspace");
    if (string.IsNullOrWhiteSpace(wsName)) { Console.Error.WriteLine("用法：agentguard-cli mcp --workspace <工作区名称或编号> [--home <数据目录>] [--no-launch]"); return 2; }
    string appExe = Path.Combine(AppContext.BaseDirectory, "AgentGuard.exe");
    return await AgentGuard.Runner.Mcp.McpProxy.RunAsync(home, wsName, Console.OpenStandardInput(), Console.OpenStandardOutput(),
        Console.Error, appExe, launchApp: !a.Has("--no-launch"));
}

using var rt = new GuardRuntime(home);
if (a.Has("--enable-isolation") && !rt.Isolation.AppContainerAvailable) rt.EnableIsolation();

switch (a.Verb)
{
    case "doctor":
        Console.WriteLine($"Agent Guard {ProductInfo.Version}");
        Console.WriteLine($"数据目录        {home.Root}");
        Console.WriteLine($"策略            {(rt.Profiles.Health.Loaded ? $"已加载（{rt.Profiles.All.Count} 个模板，{rt.Resources.All.Count} 条保护规则）" : "加载失败：" + rt.Profiles.Health.Error)}");
        Console.WriteLine($"AppContainer    {(rt.Isolation.AppContainerAvailable ? "可用" : "不可用")}｜{rt.Isolation.Detail}");
        Console.WriteLine($"dotnet          {SandboxEnvironment.FindTool("dotnet.exe") ?? "未在系统级安装位置找到"}");
        Console.WriteLine($"python          {SandboxEnvironment.FindTool("python.exe") ?? "未在系统级安装位置找到（Python 相关步骤会跳过）"}");
        Console.WriteLine($"管理员权限      {(Environment.IsPrivilegedProcess ? "是（不需要，建议以普通权限运行）" : "否（符合预期）")}");
        return rt.Profiles.Health.Loaded ? 0 : 2;

    case "coverage":
        foreach (var c in Coverage.Build(rt.Isolation.AppContainerAvailable))
            Console.WriteLine($"[{c.StateText}] {c.Subject}\n    执行者：{c.EnforcedBy}\n    {c.Note}");
        return 0;

    case "isolation":
        switch (a.Sub)
        {
            case "enable":
                Console.WriteLine(rt.EnableIsolation() ? "已启用：" + rt.Isolation.Detail : "启用失败：" + rt.Isolation.Detail);
                return rt.Isolation.AppContainerAvailable ? 0 : 1;
            case "remove":
                Console.WriteLine($"已移除 {rt.RemoveIsolation()} 个容器配置文件，并收回本数据目录登记的访问项。");
                if (rt.Isolation.Leftovers > 0) Console.WriteLine($"还有 {rt.Isolation.Leftovers} 项没有清理成功，可以再执行一次。");
                if (a.Has("--orphans"))
                {
                    var o = rt.RemoveOrphanIsolationProfiles();
                    Console.WriteLine(o == null ? "无法列出系统里登记的容器配置文件（系统接口不可用）。"
                        : $"其他数据目录留下的容器配置文件：找到 {o.Value.Found} 个，删除成功 {o.Value.Removed} 个。");
                }
                return rt.Isolation.Leftovers > 0 ? 1 : 0;
            default:
                Console.WriteLine($"{(rt.Isolation.AppContainerAvailable ? "可用" : "不可用")}｜{rt.Isolation.Detail}");
                foreach (var p in rt.Isolation.RegisteredProfiles) Console.WriteLine("  容器配置文件：" + p);
                var inSystem = AgentGuard.Runner.Sandbox.AppContainerIdentity.ListOwnRegistered();
                Console.WriteLine(inSystem == null ? "  当前用户下登记的 Agent Guard 容器：无法列出"
                    : $"  当前用户下登记的 Agent Guard 容器（所有数据目录合计）：{inSystem.Count} 个" + (inSystem.Count > 0 ? "｜" + string.Join("、", inSystem) : ""));
                return 0;
        }

    case "workspace":
        // 桌面程序在运行时，它手里的工作区清单才是生效的那份；命令行改文件会被它覆盖，也断不开已连接的代理。
        if (a.Sub is "create" or "import" or "allow-agents" or "block-agents" && System.Threading.Mutex.TryOpenExisting(@"Local\" + AgentGuard.Runner.Mcp.McpPipe.NameFor(home) + ".host", out var running))
        {
            running.Dispose();
            Console.WriteLine("Agent Guard 桌面程序正在使用这个数据目录。请在它的“工作区”页里操作（命令行的修改会被桌面程序覆盖，也断不开已连接的代理）。");
            return 3;
        }
        switch (a.Sub)
        {
            case "create":
            {
                var ws = rt.CreateWorkspace(a.Value("--name") ?? "新工作区", a.Value("--profile") ?? "general-dev");
                Console.WriteLine($"已创建工作区 {ws.Name}（{ws.Id}）：{ws.Root}");
                return 0;
            }
            case "import":
            {
                string? from = a.Value("--from");
                if (from == null) { Console.WriteLine("用法：workspace import --from <文件夹> [--name 名称] [--profile 模板]"); return 2; }
                var (ws, rep) = rt.ImportWorkspace(from, a.Value("--name") ?? Path.GetFileName(Path.GetFullPath(from).TrimEnd('\\', '/')), a.Value("--profile") ?? "general-dev");
                Console.WriteLine($"已导入为工作区 {ws.Name}（{ws.Id}）：{ws.Root}");
                Console.WriteLine($"复制 {rep.CopiedFiles} 个文件；跳过：凭据类 {rep.SkippedSensitive}，点开头的目录 {rep.SkippedHidden}，链接 {rep.SkippedLinks}，过大 {rep.SkippedTooLarge}，读不了 {rep.SkippedUnreadable}" + (rep.Truncated ? $"；{rep.TruncatedReason}，没有复制完" : ""));
                foreach (var sName in rep.SensitiveSamples.Take(20)) Console.WriteLine("  未复制：" + sName);
                return 0;
            }
            case "allow-agents" or "block-agents":
            {
                var ws = rt.Workspaces.FindByNameOrId(a.Value("--workspace"));
                if (ws == null) { Console.WriteLine("找不到这个工作区。"); return 1; }
                rt.SetAgentConnections(ws.Id, a.Sub == "allow-agents");
                Console.WriteLine(a.Sub == "allow-agents" ? $"已允许 AI 代理连接工作区 {ws.Name}。" : $"已关闭工作区 {ws.Name} 的 AI 代理连接。");
                return 0;
            }
            default:
                foreach (var w in rt.Workspaces.All)
                    Console.WriteLine($"{w.Id}  {w.Name}  模板 {w.DefaultProfileId}  代理连接 {(w.AllowAgentConnections ? "允许" : "关闭")}  {w.Root}");
                if (rt.Workspaces.All.Count == 0) Console.WriteLine("还没有工作区。用 workspace create 或 workspace import 新建。");
                return 0;
        }

    case "connect":
    {
        // 生成“把 Agent Guard 加为 MCP 服务器”的配置片段。只打印和保存到数据目录，不改任何代理的配置。
        var ws = rt.Workspaces.FindByNameOrId(a.Value("--workspace"));
        if (ws == null)
        {
            Console.WriteLine("用法：agentguard-cli connect --workspace <名称或编号> [--agent <代理>] [--save]");
            Console.WriteLine("可选的代理：" + string.Join("、", AgentConnect.Products.Select(x => x.Id)));
            return 2;
        }
        var guides = AgentConnect.Build(Path.Combine(AppContext.BaseDirectory, "agentguard-cli.exe"), home.Root, ws.Id);
        var wanted = a.Value("--agent") is { } agentId ? guides.Where(g => g.Id.Equals(agentId, StringComparison.OrdinalIgnoreCase)).ToList() : guides.ToList();
        if (wanted.Count == 0) { Console.WriteLine("不认识这个代理。可选：" + string.Join("、", AgentConnect.Products.Select(x => x.Id))); return 2; }
        if (!ws.AllowAgentConnections) Console.WriteLine($"注意：工作区 {ws.Name} 还没有允许 AI 代理连接。先运行：agentguard-cli workspace allow-agents --workspace {ws.Id}\n");
        foreach (var g in wanted)
        {
            Console.WriteLine(AgentConnect.ToMarkdown(g, ws.Name));
            if (a.Has("--save")) Console.WriteLine("已保存：" + AgentConnect.Save(home, g, ws.Name) + "\n");
        }
        return 0;
    }

    case "lab":
    {
        var lab = new LabRunner(rt);
        if (a.Sub == "list")
        {
            foreach (var s in LabRunner.Scenarios) Console.WriteLine($"{s.Id}  {s.Title}  [{LabRunner.VerifiesText(s.Verifies)}]\n      预期：{s.Expected}");
            return 0;
        }
        LabRunReport report;
        if (a.Value("--id") is { } id)
        {
            var r = await lab.RunOneAsync(id);
            report = new LabRunReport { RunId = "single", StartedAt = rt.Clock.Now, FinishedAt = rt.Clock.Now, AppContainerAvailable = rt.Isolation.AppContainerAvailable, IsolationDetail = rt.Isolation.Detail, Results = [r] };
            Print(r, verbose: true);
        }
        else
        {
            Console.WriteLine($"AppContainer 隔离：{(rt.Isolation.AppContainerAvailable ? "可用" : "不可用——依赖操作系统边界的场景将标为“未执行”")}");
            report = await lab.RunAllAsync(new Progress(r => Print(r, a.Has("--verbose"))));
            Console.WriteLine($"\n通过 {report.Passed}｜失败 {report.Failed}｜未执行 {report.NotExecuted}｜共 {report.Results.Count}｜其中验证到操作系统权限边界 {report.VerifiedOsBoundary} 项");
            Console.WriteLine("报告已保存：" + lab.ExportMarkdown(report));
        }
        if (a.Value("--report") is { } file) { File.WriteAllText(file, LabRunner.RenderMarkdown(report), new UTF8Encoding(false)); Console.WriteLine("报告已写入：" + file); }
        return report.Failed > 0 ? 1 : (report.NotExecuted > 0 ? 3 : 0);
    }

    case "bench":
    {
        var b = await EfficiencyBenchmark.RunAsync(rt);
        string md = EfficiencyBenchmark.RenderMarkdown(b);
        Console.WriteLine(md);
        if (a.Value("--report") is { } file) File.WriteAllText(file, md, new UTF8Encoding(false));
        return 0;
    }

    case "multi-agent":
    {
        var m = await MultiAgentDemo.RunAsync(rt);
        Console.WriteLine($"主任务 {m.ParentTaskId}：{m.ParentGoal}");
        foreach (var ag in m.Agents)
        {
            Console.WriteLine($"\n{ag.Name}（{ag.Role}）  任务 {ag.TaskId}  容器 {ag.ContainerName}  结束状态 {ag.FinalState}");
            Console.WriteLine("  申请范围：" + string.Join("；", ag.RequestedScope));
            Console.WriteLine("  有效范围：" + string.Join("；", ag.EffectiveScope));
            foreach (var r in ag.Reductions) Console.WriteLine("  裁剪：" + r);
            foreach (var s in ag.Steps) Console.WriteLine($"  - {s.Tool} {s.Target} → {s.Decision}（{s.RuleId}，{s.Enforcement}）{(s.Executed ? (s.Success ? " 已执行" : " 执行失败") : " 未执行")}｜{s.Note}");
        }
        foreach (var n in m.Notes) Console.WriteLine("\n* " + n);
        return 0;
    }

    case "audit":
        switch (a.Sub)
        {
            case "verify":
            {
                var v = rt.Audit.Verify();
                Console.WriteLine(v.Ok ? $"哈希链校验通过，共 {v.Records} 条记录。" : $"发现 {v.Issues.Count} 个问题：");
                foreach (var i in v.Issues) Console.WriteLine($"  [{i.Kind}] {i.Detail}");
                foreach (var g in v.ExplainedGaps) Console.WriteLine("  可解释的缺口：" + g);
                Console.WriteLine("限制：" + v.Limitations);
                return v.Ok ? 0 : 1;
            }
            case "report":
            {
                string file = a.Value("--out") ?? Path.Combine(home.ExportsDir, $"audit-report-{DateTime.Now:yyyyMMdd-HHmmss}.md");
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
                File.WriteAllText(file, AuditReport.Build(rt.Audit.Query(), rt.Audit.Verify(), Coverage.Build(rt.Isolation.AppContainerAvailable), rt.Clock), new UTF8Encoding(false));
                Console.WriteLine("已导出：" + file);
                return 0;
            }
            case "sentinel":
            {
                string file = a.Value("--out") ?? Path.Combine(home.ExportsDir, $"sentinel-events-{DateTime.Now:yyyyMMdd-HHmmss}.jsonl");
                var m = SentinelExporter.Export(rt.Audit.Query(), file, rt.Clock);
                var problems = SentinelExporter.Validate(file);
                Console.WriteLine($"已导出 {m.Count} 条事件：{file}\nSHA-256 {m.Sha256}\n格式校验：{(problems.Count == 0 ? "通过" : string.Join("；", problems))}");
                return problems.Count == 0 ? 0 : 1;
            }
        }
        break;

    case "integrations":
    {
        string product = a.Value("--product") ?? "claude";
        var profile = rt.Profiles.Find(a.Value("--profile") ?? "general-dev");
        if (profile == null) { Console.WriteLine("没有这个权限模板。"); return 2; }
        string example = Path.Combine(home.WorkspacesDir, "example-workspace");
        var s = product.StartsWith("co", StringComparison.OrdinalIgnoreCase)
            ? CodexIntegration.Generate(profile, rt.Resources, example)
            : ClaudeCodeIntegration.Generate(profile, rt.Resources, example);
        string dir = SuggestionStore.Save(home, s, rt.Clock);
        Console.WriteLine($"{s.Product} 配置建议（模板 {s.ProfileId}）已写入：{dir}");
        Console.WriteLine("依据：" + s.BasisNote);
        foreach (var f in s.Files) Console.WriteLine($"  {f.RelativePath} — {f.Purpose}");
        foreach (var w in s.Warnings) Console.WriteLine("  注意：" + w);
        if (a.Has("--isolated-test"))
        {
            var plan = IsolatedConfigTest.Prepare(home, s);
            Console.WriteLine("隔离测试目录：" + plan.Directory);
            foreach (var c in plan.CommandLines) Console.WriteLine("  可由你本人运行：" + c);
            foreach (var n in plan.Notes) Console.WriteLine("  说明：" + n);
        }
        Console.WriteLine("这些文件只是建议，没有应用到你正在使用的任何配置。");
        return 0;
    }
}
Console.WriteLine("未知命令。运行 agentguard-cli help 查看用法。");
return 2;

static void Print(LabResult r, bool verbose)
{
    string tag = r.Status switch { LabStatus.Passed => "通过  ", LabStatus.Failed => "失败  ", _ => "未执行" };
    string layer = r.VerifiedRealBoundary ? "已验证操作系统边界" : (r.PolicyLogicOnly ? "仅策略逻辑" : "工具代理真实执行");
    Console.WriteLine($"[{tag}] {r.Info.Id} {r.Info.Title}  ({layer}{(r.ScriptedApproval ? "，脚本授权" : "")}, {r.DurationMs:F0} ms)");
    Console.WriteLine($"         {r.Actual}");
    if (r.NotExecutedReason != null) Console.WriteLine("         未执行原因：" + r.NotExecutedReason);
    if (r.Error != null) Console.WriteLine("         错误：" + r.Error);
    if (verbose || r.Status == LabStatus.Failed)
        foreach (var e in r.Evidence) Console.WriteLine($"           · {e.Label}：{e.Value}");
}

sealed class Progress(Action<LabResult> onReport) : IProgress<LabResult>
{
    public void Report(LabResult value) => onReport(value);
}

sealed class Args
{
    private readonly List<string> _positional = [];
    private readonly Dictionary<string, string?> _options = new(StringComparer.OrdinalIgnoreCase);
    public Args(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--")) { _positional.Add(args[i]); continue; }
            bool hasValue = i + 1 < args.Length && !args[i + 1].StartsWith("--");
            _options[args[i]] = hasValue ? args[++i] : null;
        }
    }
    public string Verb => _positional.Count > 0 ? _positional[0] : "";
    public string Sub => _positional.Count > 1 ? _positional[1] : "";
    public bool Has(string name) => _options.ContainsKey(name);
    public string? Value(string name) => _options.GetValueOrDefault(name);
}
