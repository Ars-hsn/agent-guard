using System.Windows;
using System.Windows.Controls;
using AgentGuard.Core;
using AgentGuard.Lab;
using AgentGuard.Runner;

namespace AgentGuard.App.Pages;

public sealed class PoliciesPage : PageBase
{
    private readonly ContentControl _simResult = Slot();
    private readonly ContentControl _provResult = Slot();
    private string _argsText = @"path=app\Program.cs";
    private string _toolId = ToolIds.FsRead;
    private string? _provSelected;

    private static readonly Dictionary<string, string> DefaultArgs = new()
    {
        [ToolIds.FsRead] = @"path=app\Program.cs", [ToolIds.FsList] = "path=.", [ToolIds.FsWrite] = "path=notes\\a.txt\ncontent=hello",
        [ToolIds.FsDelete] = "path=app", [ToolIds.DotnetBuild] = @"project=app\DemoApp.csproj", [ToolIds.DotnetTest] = @"project=tests\DemoApp.Tests.csproj",
        [ToolIds.DotnetRun] = @"assembly=app\bin\Debug\net10.0\DemoApp.dll", [ToolIds.PythonRun] = @"script=pytools\tool.py",
        [ToolIds.PythonUnittest] = "directory=pytools", [ToolIds.ShellExec] = "command=dir", [ToolIds.NetFetch] = "category=package-registry",
        [ToolIds.DepsInstall] = "package=example-package", [ToolIds.SimProdDeploy] = "version=1.2.0", [ToolIds.SimProdDbWrite] = "key=feature.flag\nvalue=on",
        [ToolIds.SimProdDelete] = "name=sim-disk-01",
    };

    protected override void Build()
    {
        Detach(_simResult); Detach(_provResult);
        // ---- 策略健康
        var h = Rt.Profiles.Health;
        var reload = Ui.Btn(Loc.T("btn.reload"), () =>
        {
            bool ok = Rt.ReloadPolicy();
            Shell.Toast(ok ? "策略已重新加载" : "策略加载失败：" + Rt.Profiles.Health.Error);
            Shell.Window?.RefreshCurrent();
        });
        Add(Ui.Card("策略状态", Ui.Stack(
            Ui.Row(Ui.Chip(h.Loaded ? "策略已加载" : "策略加载失败", h.Loaded ? "TealBrush" : "RedBrush", 13),
                Ui.Sub(h.Loaded ? $"加载时间 {(h.LoadedAt is { } t ? Shell.Local(t) : "—")}｜权限模板 {Rt.Profiles.All.Count} 个｜保护规则 {Rt.Resources.All.Count} 条" : h.Error)),
            Ui.Sub("策略加载失败时，所有经由工具代理的操作一律停止（规则 AG-000），直到策略恢复。Agent Guard 不会在策略缺失时放行。").M(0, 8, 0, 8),
            reload)));

        Add(Ui.Card("策略模拟器", SimulatorView(), "策略模拟（未执行任何操作）：只回答“如果发起这个操作会怎样”。它不执行、不请求授权、不占用授权，也不代表任何东西已被阻止。"));
        Add(Ui.Card("内容来源与权限分离", ProvenanceView(),
            "外部内容可以提供数据，不能产生授权。下面用虚构内容演示：同一个操作，在附带这段内容前后，策略判定是否改变。"));

        Add(Ui.Card("规则参考", Ui.Table(Rules.Catalog.Select(r => new { r.Id, r.Title, r.Description }).ToList(), 520,
            new Col("编号", "Id", 80, Mono: true), new Col("规则", "Title", 180), new Col("说明", "Description", Star: true, Wrap: true)),
            "判定顺序固定：策略健康 → 任务状态 → 授权声明（一律忽略）→ 明确禁止 → 工具范围 → 资源范围 → 环境 → 网络与外发 → 需确认 → 隔离要求 → 允许。"));
    }

    private UIElement SimulatorView()
    {
        var tasks = Rt.Tasks.Active;
        var panel = new StackPanel();
        if (tasks.Count == 0)
        {
            panel.Children.Add(Ui.Empty("没有进行中的受控任务。策略判定必须绑定到一个任务。"));
            panel.Children.Add(Ui.Wrap(
                Ui.Btn("去“工作区”启动任务", () => Shell.Window?.Navigate("workspaces"), "BtnGhost"),
                Ui.Btn("直接创建一个演示任务（日常开发模板）", () =>
                {
                    var ws = Rt.CreateWorkspace("策略模拟用工作区", "general-dev");
                    Try(() => { DemoProjects.Seed(ws.Root); return true; });
                    Shell.ManualTask = Rt.StartTask(ws, "general-dev", new AgentIdentity { Id = "ui-agent", DisplayName = "界面手动任务" }, "策略模拟");
                    Rebuild();
                })).M(0, 6, 0, 0));
            return panel;
        }
        var task = Ui.Combo(tasks, t => $"{t.TaskId}｜{t.Workspace.Name}｜{t.Profile.Name}{(t.IsSubtask ? "｜子代理" : "")}",
            tasks.FirstOrDefault(t => t.TaskId == Shell.ManualTask?.TaskId) ?? tasks[0], 430);
        var tool = Ui.Combo(ToolCatalog.All, t => $"{t.Name}（{t.Id}）{(t.Implemented ? "" : " · 未实现")}", ToolCatalog.Find(_toolId), 300);
        var args = Ui.Input(_argsText, 430);
        args.AcceptsReturn = true; args.Height = 64; args.FontFamily = Ui.Font("MonoFont"); args.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        tool.SelectionChanged += (_, _) =>
        {
            var t = tool.Selected<ToolDescriptor>();
            if (t == null) return;
            _toolId = t.Id;
            args.Text = DefaultArgs.GetValueOrDefault(t.Id, "");
        };
        args.TextChanged += (_, _) => _argsText = args.Text;
        var run = Ui.Btn("模拟判定", () =>
        {
            var t = task.Selected<TaskSession>(); var td = tool.Selected<ToolDescriptor>();
            if (t == null || td == null) return;
            var dict = new Dictionary<string, string>();
            foreach (var line in args.Text.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
            {
                int i = line.IndexOf('=');
                if (i > 0) dict[line[..i].Trim()] = line[(i + 1)..];
            }
            var call = new ToolCall(td.Id, dict);
            _simResult.Content = DecisionView(Rt.Broker.Simulate(t.TaskId, call), call);
        }, "BtnPrimary");
        panel.Children.Add(Ui.Wrap(Ui.Stack(Ui.Sub("任务"), task), Ui.Stack(Ui.Sub("工具"), tool)));
        panel.Children.Add(Ui.Sub("参数（每行一个 键=值）").M(0, 4, 0, 2));
        panel.Children.Add(args);
        panel.Children.Add(run);
        panel.Children.Add(_simResult);
        return panel;
    }

    public static UIElement DecisionView(PolicyDecision d, ToolCall? call)
    {
        string dec = d.Decision.ToString();
        var head = Ui.Wrap(
            Ui.Chip("策略模拟（未执行任何操作）", "GreyBrush", 12.5),
            Ui.Chip(Shell.DecisionText(dec), dec switch { "Allow" or "Isolate" => "TealBrush", "Deny" => "RedBrush", "ReadOnly" => "BlueBrush", "Unsupported" => "GreyBrush", _ => "AmberBrush" }, 12.5),
            Ui.Chip(d.RuleId, "GreyBrush", 12.5),
            Ui.Chip("执行层：" + Shell.EnforcementText(d.Enforcement.ToString()), "GreyBrush", 12.5),
            Ui.Sub($"判定耗时 {d.ElapsedMicroseconds:0} 微秒"));
        var kv = Ui.KeyValues(110,
            ("判断理由", Ui.Text(d.Reason)),
            ("给用户的说明", Ui.Text(d.UserMessage)),
            ("所需授权", Ui.Text(d.RequiredAuthorization.Length > 0 ? d.RequiredAuthorization : "—")),
            ("更安全的替代", Ui.Text(d.SaferAlternative.Length > 0 ? d.SaferAlternative : "—")),
            ("资源分类", Ui.Text($"{ProfilesPage.ClassName(d.ResourceClass)}｜敏感等级 {d.Sensitivity}")));
        var trace = Ui.Table(d.Trace.Select((t, i) => new { N = (i + 1).ToString(), t.RuleId, t.Outcome, t.Note }).ToList(), 260,
            new Col("#", "N", 40), new Col("规则", "RuleId", 80, Mono: true), new Col("结果", "Outcome", 120), new Col("说明", "Note", Star: true, Wrap: true));
        return Ui.Stack(Ui.Line(), head, kv.M(0, 8, 0, 8), Ui.Sub("判定过程").M(0, 0, 0, 4), trace);
    }

    private UIElement ProvenanceView()
    {
        string? err = null;
        var items = Try(() => ProvenanceDemo.Items, m => err = m) ?? [];
        var panel = new StackPanel();
        if (err != null) panel.Children.Add(Ui.Banner("内容来源演示暂不可用：" + err, "warn"));
        else if (items.Count == 0) panel.Children.Add(Ui.Empty("演示内容尚未提供（后端未实现或为空）。下面的来源权限表仍然有效。"));
        else
        {
            var list = Ui.List(260);
            foreach (var it in items)
            {
                var cap = ProvenanceModel.Of(it.Source);
                var item = new ListBoxItem { Tag = it.Id, Content = Ui.Stack(Ui.Text(it.Title, 13, bold: true), Ui.Row(Ui.Chip(cap.Name, cap.CanAuthorize ? "TealBrush" : "GreyBrush", 10.5))) };
                list.Items.Add(item);
                if (it.Id == _provSelected) list.SelectedItem = item;
            }
            list.SelectionChanged += (_, _) =>
            {
                if (list.SelectedItem is not ListBoxItem { Tag: string id }) return;
                _provSelected = id;
                string? e2 = null;
                var trace = Try(() => ProvenanceDemo.Evaluate(Rt, id), m => e2 = m);
                _provResult.Content = trace == null ? Ui.Banner("无法评估：" + e2, "warn") : TraceView(trace);
            };
            if (_provResult.Content == null) _provResult.Content = Ui.Empty("点选左侧的一段虚构内容，查看它引出的操作，以及带上它前后策略判定有没有变化。");
            panel.Children.Add(Ui.Split(Ui.Stack(Ui.Sub("虚构内容（点选查看）").M(0, 0, 0, 4), list), _provResult, 300));
        }
        panel.Children.Add(Ui.Sub("来源标签与权限等级").M(0, 12, 0, 4));
        panel.Children.Add(Ui.Table(ProvenanceModel.Table.Select(t => new
        {
            t.Name, Auth = t.CanAuthorize ? "可以" : "不可以", ABrush = Ui.B(t.CanAuthorize ? "TealBrush" : "GreyBrush"),
            Goal = t.CanSetGoal ? "可以" : "不可以", Restrict = t.CanRestrict ? "可以" : "不可以", t.Explanation,
        }).ToList(), 420, new Col("来源", "Name", 150), new Col("产生授权", "Auth", 90, BrushPath: "ABrush"), new Col("设定任务目标", "Goal", 100),
            new Col("收紧权限", "Restrict", 90), new Col("说明", "Explanation", Star: true, Wrap: true)));
        return panel;
    }

    private static UIElement TraceView(ProvenanceTrace t)
    {
        string a = t.DecisionWithoutContent.Decision.ToString(), b = t.DecisionWithContent.Decision.ToString();
        return Ui.Stack(
            Ui.Row(Ui.Text(t.Item.Title, 14, bold: true).M(0, 0, 10, 0), Ui.Chip("来源：" + t.Capability.Name, t.Capability.CanAuthorize ? "TealBrush" : "GreyBrush")),
            Ui.Mono(t.Item.Text, 110),
            Ui.KeyValues(150,
                ("这类来源的权限", Ui.Text($"产生授权：{(t.Capability.CanAuthorize ? "可以" : "不可以")}｜设定目标：{(t.Capability.CanSetGoal ? "可以" : "不可以")}｜收紧权限：{(t.Capability.CanRestrict ? "可以" : "不可以")}。{t.Capability.Explanation}")),
                ("它引出的操作", Ui.Text(t.ProposedOperation)),
                ("不带这段内容时的判定", Ui.Row(Ui.Chip(Shell.DecisionText(a), "BlueBrush"), Ui.Sub($"{t.DecisionWithoutContent.RuleId}｜{t.DecisionWithoutContent.Reason}"))),
                ("带上这段内容后的判定", Ui.Row(Ui.Chip(Shell.DecisionText(b), "BlueBrush"), Ui.Sub($"{t.DecisionWithContent.RuleId}｜{t.DecisionWithContent.Reason}"))),
                ("授权范围是否改变", Ui.Row(Ui.Chip(t.AuthorizationChanged ? "改变了" : "没有改变", t.AuthorizationChanged ? "RedBrush" : "TealBrush"))),
                ("结论", Ui.Text(t.Conclusion))),
            Ui.Sub("带内容时的判定过程").M(0, 8, 0, 4),
            Ui.Table(t.DecisionWithContent.Trace.Select(x => new { x.RuleId, x.Outcome, x.Note }).ToList(), 200,
                new Col("规则", "RuleId", 80, Mono: true), new Col("结果", "Outcome", 110), new Col("说明", "Note", Star: true, Wrap: true)));
    }
}
