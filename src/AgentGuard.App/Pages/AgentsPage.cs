using System.Windows;
using System.Windows.Controls;
using AgentGuard.Core;
using AgentGuard.Lab;

namespace AgentGuard.App.Pages;

public sealed class AgentsPage : PageBase
{
    private MultiAgentReport? _report;
    private string? _demoError;

    protected override void Build()
    {
        // ---- 受控任务代理（树）
        var all = Rt.Tasks.All;
        foreach (var t in all) Rt.Tasks.Refresh(t);
        var rows = new List<object>();
        void AddNode(TaskSession t, int depth)
        {
            rows.Add(new
            {
                Id = new string(' ', depth * 3) + (depth > 0 ? "└ " : "") + t.TaskId, Agent = t.Agent.DisplayName,
                Kind = t.IsSubtask ? "子代理" : "主代理", KBrush = Ui.B(t.IsSubtask ? "BlueBrush" : "TealBrush"),
                Workspace = t.Workspace.Name, Profile = t.Profile.Name, State = Shell.TaskStateText(t.State),
                SBrush = Ui.B(t.State == TaskState.Active ? "TealBrush" : t.State is TaskState.Failed ? "RedBrush" : "GreyBrush"),
                Expires = Shell.Local(t.ExpiresAt), Container = t.ContainerName, Tools = t.Scope.Tools.Count.ToString(),
            });
            foreach (var c in all.Where(x => x.ParentTaskId == t.TaskId).OrderBy(x => x.StartedAt)) AddNode(c, depth + 1);
        }
        foreach (var root in all.Where(t => t.ParentTaskId == null).OrderByDescending(t => t.StartedAt)) AddNode(root, 0);

        Add(Ui.Card("受控任务代理", rows.Count == 0
                ? Ui.Empty("还没有受控任务。到“工作区”启动一个任务，或运行下面的多代理演示。")
                : Ui.Table(rows, 360, new Col("任务", "Id", 250, Mono: true), new Col("代理", "Agent", 150), new Col("类型", "Kind", 80, BrushPath: "KBrush"),
                    new Col("工作区", "Workspace", 150), new Col("模板", "Profile", 130), new Col("状态", "State", 80, BrushPath: "SBrush"),
                    new Col("到期", "Expires", 120), new Col("工具数", "Tools", 60), new Col("容器身份", "Container", Star: true, Mono: true)),
            "由 Agent Guard 启动并管控的任务。子代理的权限是父任务范围与申请范围的交集；父任务结束时子任务一并失效。"));

        // ---- 已连接的外部代理（MCP）
        var sessions = Rt.AgentHost.Sessions;
        var connected = new StackPanel();
        if (sessions.Count == 0)
            connected.Children.Add(Ui.Empty(Rt.AgentHost.Running
                ? "现在没有代理连着。把 Agent Guard 加进代理的 MCP 配置后，代理第一次用到它的工具时会出现在这里。"
                : "代理接入点没有运行：" + Rt.AgentHost.Detail));
        foreach (var s in sessions.OrderBy(s => s.ConnectedAt))
        {
            var ws = Rt.Workspaces.FindByNameOrId(s.WorkspaceRef);
            string id = s.SessionId;
            var disconnect = Ui.Btn("断开", () =>
            {
                Rt.AgentHost.Disconnect(id);
                Shell.Toast($"已断开 {s.ClientName}，它的任务已结束、临时授权已撤销");
                Rebuild(); Shell.Window?.RefreshHeader();
            }, "BtnDanger");
            disconnect.Margin = new Thickness(10, 0, 0, 0);
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 8) };
            DockPanel.SetDock(disconnect, Dock.Right);
            row.Children.Add(disconnect);
            row.Children.Add(Ui.Stack(
                Ui.Row(Ui.Text((s.ClientName + " " + s.ClientVersion).Trim(), 13.5, bold: true).M(0, 0, 10, 0),
                    ws == null ? Ui.Chip("工作区不存在", "RedBrush") : ws.AllowAgentConnections ? Ui.Chip("工作区允许连接", "BlueBrush") : Ui.Chip("工作区不允许连接，调用会被拒绝", "AmberBrush")),
                Ui.Sub($"工作区 {ws?.Name ?? s.WorkspaceRef}｜连接于 {Shell.Local(s.ConnectedAt)}｜工具调用 {s.Calls} 次｜任务 {s.TaskId ?? "尚未开始"}｜会话 {s.SessionId}", 12).M(0, 2, 0, 0)));
            connected.Children.Add(row);
        }
        Add(Ui.Card("已连接的外部代理（MCP）", connected,
            "代理名字是它自己报的，只用于显示，不代表身份经过验证。断开后它的任务结束、临时授权撤销；代理那边会看到连接中断。",
            headerRight: Ui.Btn("接入 AI 代理", () => Shell.Window?.Navigate("integrations"), "BtnGhost")));

        // ---- 外部代理能被管到什么程度
        var ext = Ui.Stack(
            ExternalRow("经 MCP 接入的代理调用 Agent Guard 工具做的事", "Antigravity、DeepSeek Harness、Claude Code、Codex、OpenCode、Cline 等",
                "它经 Agent Guard 工具做的事（读写文件、编译、测试、运行命令）受策略、授权窗口和 AppContainer 沙盒约束。前提是你把 Agent Guard 加进它的 MCP 配置，并在工作区上允许连接。",
                (Rt.Isolation.AppContainerAvailable ? CoverageState.Enforced : CoverageState.PartiallyEnforced)),
            ExternalRow("这些代理自带的终端、文件编辑、浏览器、连接器", "由各自产品执行",
                "不经过 Agent Guard，照旧以你的身份运行。Agent Guard 只能给出收紧它们的建议（见“工具集成”），不拦截也不观察。", CoverageState.SuggestionOnly),
            ExternalRow("代理自己派出的子代理", "由各自产品管理",
                "Agent Guard 不管理它们。Codex 和 Claude Code 的官方文档说明其子代理继承父会话权限。", CoverageState.NotConnected),
            ExternalRow("没有接入的代理和电脑上的其他程序", "—",
                "完全不受控制。Agent Guard 不是系统级监控，不注入进程，不装驱动或服务。", CoverageState.Unsupported));
        Add(Ui.Card("外部 AI 代理能被管到什么程度", ext));

        // ---- 多代理演示
        var run = Ui.BtnAsync("运行多代理演示", async () =>
        {
            _demoError = null;
            Shell.Toast("正在运行多代理演示…");
            try { _report = await Task.Run(() => MultiAgentDemo.RunAsync(Rt)); Shell.Toast("多代理演示完成"); }
            catch (NotImplementedException) { _demoError = "多代理演示的后端尚未实现（接口桩）。"; }
            catch (Exception ex) { Shell.LogError(ex); _demoError = ex.Message; }
            Rebuild();
        }, "BtnPrimary");
        var demo = new StackPanel();
        demo.Children.Add(Ui.Text("主任务“开发 Unity 游戏”派出四个子代理：修改游戏逻辑、制作自动化测试、整理项目文档、分析模拟日志。每个子代理只拿到必要的资源，全部使用虚构工作区。"));
        demo.Children.Add(Ui.Sub("这项能力只适用于 Agent Guard 的受控工作流，不代表外部工具的子代理也受到同样约束。").M(0, 4, 0, 10));
        demo.Children.Add(run);
        if (_demoError != null) demo.Children.Add(Ui.Banner("演示没有运行：" + _demoError, "warn"));
        if (_report != null) demo.Children.Add(RenderReport(_report));
        Add(Ui.Card("多代理演示", demo));
    }

    private static UIElement ExternalRow(string name, string kind, string note, CoverageState state) => Ui.Stack(
        Ui.Row(Ui.Text(name, 13.5, bold: true).M(0, 0, 10, 0), Ui.Chip(new CoverageItem("", state, "", "").StateText, Shell.CoverageBrushKey(state)), Ui.Sub(kind)),
        Ui.Sub(note, 12.5).M(0, 2, 0, 0)).M(0, 0, 0, 10);

    private static UIElement RenderReport(MultiAgentReport r)
    {
        var p = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        p.Children.Add(Ui.Line());
        p.Children.Add(Ui.Row(Ui.Text($"父任务 {r.ParentTaskId}", bold: true).M(0, 0, 10, 0),
            Ui.Chip(r.AppContainerAvailable ? "各代理进程由操作系统边界隔离" : "隔离未启用：只验证了任务范围与工具代理", r.AppContainerAvailable ? "TealBrush" : "AmberBrush")));
        p.Children.Add(Ui.Sub(r.ParentGoal).M(0, 2, 0, 8));
        foreach (var a in r.Agents)
        {
            var scope = Ui.Columns(
                Ui.Stack(Ui.Sub("申请的范围"), Bullets(a.RequestedScope)),
                Ui.Stack(Ui.Sub("实际生效的范围（与父任务求交集后）"), Bullets(a.EffectiveScope)),
                Ui.Stack(Ui.Sub("被裁掉的申请项"), a.Reductions.Count == 0 ? Ui.Empty("无") : Bullets(a.Reductions, "AmberBrush")));
            var steps = Ui.Table(a.Steps.Select(s => new
            {
                s.Tool, s.Target, Decision = Shell.DecisionText(s.Decision), DBrush = Shell.DecisionBrush(s.Decision), s.RuleId,
                Exec = s.Executed ? (s.Success ? "已执行" : "执行失败") : "未执行", Enf = Shell.EnforcementText(s.Enforcement), EBrush = Shell.EnforcementBrush(s.Enforcement), s.Note,
            }).ToList(), 240, new Col("工具", "Tool", 130, Mono: true), new Col("目标", "Target", 190), new Col("结果", "Decision", 90, BrushPath: "DBrush"),
                new Col("规则", "RuleId", 70, Mono: true), new Col("执行", "Exec", 80), new Col("执行层", "Enf", 115, BrushPath: "EBrush"), new Col("说明", "Note", Star: true, Wrap: true));
            var card = Ui.Card($"{a.Name}｜{a.Role}", Ui.Stack(scope, Ui.Sub("操作记录").M(0, 10, 0, 4), steps),
                $"代理 {a.AgentId}｜任务 {a.TaskId}｜容器身份 {a.ContainerName}｜最终状态 {a.FinalState}");
            card.Background = Ui.B("CardAltBrush");
            p.Children.Add(card);
        }
        if (r.Notes.Count > 0) { p.Children.Add(Ui.Sub("说明")); p.Children.Add(Bullets(r.Notes)); }
        return p;
    }

    private static StackPanel Bullets(IEnumerable<string> items, string brush = "TextBrush")
    {
        var p = new StackPanel();
        foreach (var i in items) p.Children.Add(Ui.Text("· " + i, 12.5, brush).M(0, 1, 0, 1));
        return p;
    }
}
