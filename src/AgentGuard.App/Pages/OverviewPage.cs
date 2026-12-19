using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AgentGuard.Core;
using AgentGuard.Lab;

namespace AgentGuard.App.Pages;

public sealed class OverviewPage : PageBase
{
    public override bool AutoRefresh => true;

    protected override void Build()
    {
        bool iso = Rt.Isolation.AppContainerAvailable;
        var coverage = Coverage.Build(iso);
        var events = Rt.Audit.Query(max: 3000);

        // ---- 当前保护模式 + 今日统计
        var mode = Ui.Stack(
            Ui.Row(
                Ui.Chip(iso ? "受控任务：操作系统边界已启用" : Loc.T("st.isolation.off"), iso ? "TealBrush" : "AmberBrush", 13),
                Ui.Chip(Rt.Profiles.Health.Loaded ? "策略已加载" : "策略加载失败", Rt.Profiles.Health.Loaded ? "BlueBrush" : "RedBrush", 13)).M(0, 0, 0, 8),
            Ui.Text(iso
                ? "Agent Guard 自己启动的受控进程在 Windows AppContainer 内运行，文件与网络访问由操作系统检查。"
                : "AppContainer 隔离没有启用。受控进程不会启动，也不会降级为无隔离运行；工具代理的文件读写与模拟生产操作仍由应用层拦截。"),
            Ui.Sub(Rt.Isolation.Detail).M(0, 6, 0, 0),
            iso ? null : Ui.Btn("前往 设置 → 隔离环境", () => Shell.Window?.Navigate("settings"), "BtnGhost").M(0, 10, 0, 0));

        var today = events.Where(e => e.Time.ToLocalTime().Date == DateTime.Now.Date && e.Type is AuditTypes.Decision or AuditTypes.ToolExec).ToList();
        int allow = today.Count(e => e.Decision is "Allow" or "Isolate");
        int deny = today.Count(e => e.Decision is "Deny" or "ReadOnly" or "Expired" or "Unsupported");
        int asked = events.Count(e => e.Time.ToLocalTime().Date == DateTime.Now.Date && e.Type == AuditTypes.ApprovalRequested);
        var stats = Ui.Stack(
            Ui.Row(Ui.Stat(allow.ToString(), "允许", "TealBrush"), Ui.Stat(deny.ToString(), "拒绝 / 只读 / 过期 / 不支持", "RedBrush"), Ui.Stat(asked.ToString(), "请求确认", "AmberBrush")),
            Ui.Sub("只统计经由 Agent Guard 工具代理的操作（包括经 MCP 接入的代理）。代理自带工具做的事不经过这里，也不会出现在这里。").M(0, 10, 0, 0));

        Add(Ui.Columns(Ui.Card("当前保护模式", mode), Ui.Card("今日决策", stats)));

        // ---- 当前不受保护的能力（常驻、醒目）
        var gaps = new StackPanel();
        foreach (var c in coverage.Where(c => c.State != CoverageState.Enforced))
        {
            gaps.Children.Add(Ui.Row(Ui.Chip(c.StateText, Shell.CoverageBrushKey(c.State)), Ui.Text(c.Subject, bold: true)).M(0, 6, 0, 2));
            gaps.Children.Add(Ui.Sub(c.Note, 12.5).M(0, 0, 0, 4));
        }
        var gapCard = Ui.Card("当前不受保护的能力", gaps, "下面这些不在 Agent Guard 的强制保护范围内。仅仅启动本软件，并不会改变它们。");
        gapCard.BorderBrush = new SolidColorBrush(((SolidColorBrush)Ui.B("AmberBrush")).Color) { Opacity = 0.7 };
        Add(gapCard);

        // ---- 已接入 / 未接入
        Add(Ui.Card("工具接入与实际强制保护范围",
            Ui.Table(coverage.Select(c => new { c.Subject, c.StateText, Brush = Ui.B(Shell.CoverageBrushKey(c.State)), c.EnforcedBy, c.Note }).ToList(), 460,
                new Col("对象", "Subject", 300, Wrap: true), new Col("状态", "StateText", 130, BrushPath: "Brush"),
                new Col("由谁执行", "EnforcedBy", 230, Wrap: true), new Col("说明", "Note", Star: true, Wrap: true))));

        // ---- 任务、临时授权、等待确认
        var tasks = Rt.Tasks.Active;
        UIElement taskView = tasks.Count == 0 ? Ui.Empty("当前没有进行中的受控任务。") : Ui.Table(tasks.Select(t => new
        {
            t.TaskId, Agent = t.Agent.DisplayName + (t.IsSubtask ? "（子代理）" : ""), Project = t.Workspace.Name, Profile = t.Profile.Name,
            Expires = Shell.Local(t.ExpiresAt), t.Goal,
        }).ToList(), 220, new Col("任务", "TaskId", 190, Mono: true), new Col("代理", "Agent", 150), new Col("工作区", "Project", 150),
            new Col("模板", "Profile", 130), new Col("到期", "Expires", 120), new Col("目标", "Goal", Star: true));

        var grants = Rt.Grants.ActiveGrants();
        UIElement grantView = grants.Count == 0 ? Ui.Empty("当前没有生效的临时授权。") : Ui.Table(grants.Select(g => new
        {
            g.Id, g.TaskId, Mode = GrantModeText(g.Mode), g.ScopeSummary, Expires = Shell.Local(g.ExpiresAt),
            By = g.IssuedBy + (g.ScriptedApprover ? "（脚本）" : ""),
        }).ToList(), 200, new Col("授权", "Id", 120, Mono: true), new Col("任务", "TaskId", 180, Mono: true), new Col("方式", "Mode", 150),
            new Col("范围", "ScopeSummary", Star: true), new Col("到期", "Expires", 120), new Col("签发者", "By", 170));

        UIElement pendingView = Shell.Pending.Count == 0 ? Ui.Empty("没有等待确认的操作。") : Ui.Table(Shell.Pending.Select(p => new
        {
            p.Request.Id, p.Request.ChangeSummary, Env = p.Request.EnvironmentText, From = p.IsLab ? "防御实验室" : "受控任务", p.Request.Initiator,
        }).ToList(), 160, new Col("请求", "Id", 80, Mono: true), new Col("操作", "ChangeSummary", Star: true), new Col("环境", "Env", 260), new Col("来源", "From", 100));

        Add(Ui.Card("已授权任务", taskView, headerRight: Ui.Btn("查看 AI 代理", () => Shell.Window?.Navigate("agents"), "BtnGhost")));
        Add(Ui.Columns(Ui.Card("临时授权", grantView), Ui.Card("等待确认的操作", pendingView)));

        // ---- 最近的策略决策
        var recent = events.Where(e => e.Type is AuditTypes.Decision or AuditTypes.ToolExec).TakeLast(12).Reverse().Select(e => new
        {
            Time = Shell.LocalShort(e.Time), Tool = e.ToolId ?? "—", Decision = Shell.DecisionText(e.Decision), DBrush = Shell.DecisionBrush(e.Decision),
            Rule = e.RuleId ?? "", Enf = Shell.EnforcementText(e.Enforcement), EBrush = Shell.EnforcementBrush(e.Enforcement),
            Sim = e.Simulated ? Loc.T("st.simulated") : "", SBrush = Ui.B("GreyBrush"), Target = e.Target ?? "", Summary = e.Summary ?? "",
        }).ToList();
        Add(Ui.Card("最近的策略决策", recent.Count == 0 ? Ui.Empty("还没有策略决策记录。在“工作区”里启动一个任务，或到“防御实验室”运行场景。") :
            Ui.Table(recent, 380, new Col("时间", "Time", 80), new Col("工具", "Tool", 130, Mono: true), new Col("结果", "Decision", 90, BrushPath: "DBrush"),
                new Col("规则", "Rule", 70, Mono: true), new Col("执行层", "Enf", 115, BrushPath: "EBrush"), new Col("", "Sim", 56, BrushPath: "SBrush"),
                new Col("目标", "Target", 190), new Col("理由", "Summary", Star: true)),
            headerRight: Ui.Btn("全部记录", () => Shell.Window?.Navigate("activities"), "BtnGhost")));

        // ---- 防御实验室最新结果
        string? labError = null;
        var history = Try(() => new LabRunner(Rt).History(), m => labError = m);
        UIElement lab;
        if (labError != null) lab = Ui.Empty("无法读取实验室历史：" + labError);
        else if (history == null || history.Count == 0) lab = Ui.Empty("尚未运行。");
        else
        {
            var r = history[0];
            lab = Ui.Stack(
                Ui.Row(Ui.Chip($"{Loc.T("st.passed")} {r.Passed}", "TealBrush", 12.5), Ui.Chip($"{Loc.T("st.failed")} {r.Failed}", r.Failed > 0 ? "RedBrush" : "GreyBrush", 12.5),
                    Ui.Chip($"{Loc.T("st.notrun")} {r.NotExecuted}", r.NotExecuted > 0 ? "AmberBrush" : "GreyBrush", 12.5),
                    Ui.Chip($"其中验证到操作系统边界 {r.VerifiedOsBoundary}", "BlueBrush", 12.5)),
                Ui.Sub($"运行 {r.RunId}｜{Shell.Local(r.FinishedAt)}｜当时隔离{(r.AppContainerAvailable ? "已启用" : "未启用")}｜共 {r.Results.Count} 个场景").M(0, 8, 0, 0));
        }
        Add(Ui.Card("防御实验室最新结果", lab, headerRight: Ui.Btn("打开防御实验室", () => Shell.Window?.Navigate("lab"), "BtnGhost")));

        // ---- 紧急停止
        var stop = Ui.Btn(Loc.T("btn.estop"), () =>
        {
            var (n, agents) = Rt.EmergencyStop();
            Shell.Toast($"已停止 {n} 个受控任务并断开 {agents} 个已连接的代理，临时授权已全部撤销。");
            Rebuild();
        }, "BtnDanger");
        Add(Ui.Card("紧急停止", Ui.Stack(
            Ui.Text("立即结束全部受控任务（包括经 MCP 接入的代理的任务），终止它们的进程树、撤销临时授权，并断开已连接的代理。"),
            Ui.Sub("不会关闭代理程序本身，也管不到代理自带的工具。代理重新连上时仍受工作区开关约束：要彻底挡住，到“工作区”关闭“允许 AI 代理连接”。").M(0, 4, 0, 10),
            stop)));
    }

    public static string GrantModeText(GrantMode m) => m switch
    {
        GrantMode.Once => "仅本次", GrantMode.TaskScope => "当前任务内相同范围", GrantMode.ReadOnly => "仅只读", _ => m.ToString(),
    };
}
