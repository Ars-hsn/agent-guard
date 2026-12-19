using System.Windows;
using System.Windows.Controls;
using AgentGuard.Core;

namespace AgentGuard.App.Pages;

public sealed class ActivitiesPage : PageBase
{
    private bool _built;
    private ComboBox _type = null!, _decision = null!;
    private TextBox _task = null!, _text = null!;
    private CheckBox _simOnly = null!;
    private DatePicker _from = null!, _to = null!;
    private readonly ContentControl _table = Slot(), _timeline = Slot(), _integrity = Slot();
    private TextBlock _count = null!;

    private static readonly (string Id, string Name)[] Types =
    [
        ("", "全部类型"), (AuditTypes.Decision, "策略决策（未执行）"), (AuditTypes.ToolExec, "工具执行"), (AuditTypes.TaskStart, "任务开始"), (AuditTypes.TaskEnd, "任务结束"),
        (AuditTypes.ApprovalRequested, "请求确认"), (AuditTypes.ApprovalDecided, "用户决定"), (AuditTypes.GrantRevoked, "授权失效"),
        (AuditTypes.PolicyChange, "策略变更"), (AuditTypes.PolicyError, "策略异常"), (AuditTypes.WorkspaceAdded, "新增工作区"),
        (AuditTypes.ProtectionState, "保护状态变化"), (AuditTypes.LabResult, "实验室结果"), (AuditTypes.SessionStart, "程序启动"), (AuditTypes.SessionEnd, "程序退出"),
        (AuditTypes.Retention, "保留周期清理"),
    ];

    public static string TypeName(string type) => Types.FirstOrDefault(t => t.Id == type).Name ?? type;

    public override void Show_()
    {
        if (!_built) { _built = true; BuildOnce(); }
        Query();
    }

    protected override void Build() { }

    private void BuildOnce()
    {
        _type = Ui.Combo(Types, t => t.Name, width: 170);
        _decision = Ui.Combo(new[] { "", "Allow", "Isolate", "Deny", "ReadOnly", "RequireApproval", "Expired", "Unsupported" }, d => d.Length == 0 ? "全部结果" : Shell.DecisionText(d), width: 120);
        _task = Ui.Input("", 170, "任务 ID（可只填一部分）");
        _text = Ui.Input("", 190, "在目标、理由、错误摘要里查找");
        _simOnly = Ui.Check("只看模拟环境");
        _from = new DatePicker { Width = 130, Margin = new Thickness(0, 0, 8, 6) };
        _to = new DatePicker { Width = 130, Margin = new Thickness(0, 0, 8, 6) };
        _count = Ui.Sub("");
        var query = Ui.Btn("筛选", Query, "BtnPrimary");
        var clear = Ui.Btn("清除条件", () =>
        {
            _type.SelectedIndex = 0; _decision.SelectedIndex = 0; _task.Text = ""; _text.Text = ""; _simOnly.IsChecked = false; _from.SelectedDate = null; _to.SelectedDate = null;
            Query();
        }, "BtnGhost");

        Add(Ui.Card("筛选", Ui.Stack(
            Ui.Wrap(Ui.Stack(Ui.Sub("类型"), _type), Ui.Stack(Ui.Sub("结果"), _decision), Ui.Stack(Ui.Sub("任务"), _task), Ui.Stack(Ui.Sub("文字"), _text),
                Ui.Stack(Ui.Sub("起始日期"), _from), Ui.Stack(Ui.Sub("结束日期"), _to)),
            Ui.Wrap(_simOnly, query, clear, _count)),
            "记录里没有提示词、命令输出、文件内容、环境变量、参数值和任何凭据；自由文本在写入前已脱敏。"));

        var tabs = new TabControl { Margin = new Thickness(0, 0, 0, 14) };
        tabs.Items.Add(new TabItem { Header = "记录列表", Content = new Border { Padding = new Thickness(0, 10, 0, 0), Child = _table } });
        tabs.Items.Add(new TabItem { Header = "按任务的时间线", Content = new Border { Padding = new Thickness(0, 10, 0, 0), Child = _timeline } });
        Add(tabs);

        var verify = Ui.Btn("校验日志完整性", () => { _integrity.Content = IntegrityView(Rt.Audit.Verify()); Shell.Toast("完整性校验完成"); }, "BtnPrimary");
        var retention = Ui.Btn($"应用保留周期（{Rt.Settings.AuditRetentionDays} 天）", () =>
        {
            int days = Rt.Settings.AuditRetentionDays;
            if (!Dialogs.Confirm("应用保留周期", $"删除 {days} 天以前的整天日志文件，并留下锚点记录，使完整性校验能把这段缺口解释为“按周期清理”。", "清理")) return;
            int n = Rt.Audit.ApplyRetention(days);
            Shell.Toast(n == 0 ? "没有超过保留周期的日志文件" : $"已清理 {n} 个日志文件");
            Query();
        }, "BtnGhost");
        Add(Ui.Card("日志完整性与保留周期", Ui.Stack(Ui.Wrap(verify, retention, Ui.Btn("打开日志文件夹", () => Shell.OpenFolder(Rt.Home.AuditDir), "BtnGhost")), _integrity)));
    }

    private void Query()
    {
        string type = _type.Selected<(string Id, string Name)>().Id ?? "";
        string decision = _decision.Selected<string>() ?? "";
        string task = _task.Text.Trim(), text = _text.Text.Trim();
        bool simOnly = _simOnly.IsChecked == true;
        DateTime? from = _from.SelectedDate?.Date, to = _to.SelectedDate?.Date.AddDays(1);

        var events = Rt.Audit.Query(e =>
            (type.Length == 0 || e.Type == type)
            && (decision.Length == 0 || e.Decision == decision)
            && (task.Length == 0 || (e.TaskId?.Contains(task, StringComparison.OrdinalIgnoreCase) ?? false) || (e.ParentTaskId?.Contains(task, StringComparison.OrdinalIgnoreCase) ?? false))
            && (!simOnly || e.Simulated)
            && (from == null || e.Time.ToLocalTime().DateTime >= from)
            && (to == null || e.Time.ToLocalTime().DateTime < to)
            && (text.Length == 0 || Contains(e.Summary, text) || Contains(e.Target, text) || Contains(e.ErrorSummary, text) || Contains(e.ToolId, text) || Contains(e.RuleId, text)), 2000);
        _count.Text = $"共 {events.Count} 条（最多显示最近 2000 条）";

        var rows = events.Reverse().Select(e => new
        {
            Seq = e.Seq.ToString(), Time = Shell.Local(e.Time), Type = TypeName(e.Type), Task = e.TaskId ?? "", Agent = e.AgentId ?? "", Project = e.Project ?? "",
            Profile = e.ProfileId ?? "", Tool = e.ToolId ?? "", Class = e.ResourceClass ?? "", Target = e.Target ?? "",
            Decision = e.Decision == null ? "" : Shell.DecisionText(e.Decision), DBrush = Shell.DecisionBrush(e.Decision), Rule = e.RuleId ?? "",
            Approval = e.Approval ?? "", Result = e.Result ?? "", Exit = e.ExitCode?.ToString() ?? "",
            Enf = e.Enforcement == null ? "" : Shell.EnforcementText(e.Enforcement), EBrush = Shell.EnforcementBrush(e.Enforcement),
            Sim = e.Simulated ? Loc.T("st.simulated") : "", SBrush = Ui.B("GreyBrush"), Summary = e.Summary ?? "", Error = e.ErrorSummary ?? "",
        }).ToList();
        _table.Content = rows.Count == 0 ? Ui.Empty("没有符合条件的记录。") : Ui.Table(rows, 560,
            new Col("序号", "Seq", 52), new Col("时间", "Time", 116), new Col("类型", "Type", 116), new Col("工具", "Tool", 120, Mono: true),
            new Col("结果", "Decision", 84, BrushPath: "DBrush"), new Col("规则", "Rule", 64, Mono: true), new Col("执行层", "Enf", 110, BrushPath: "EBrush"),
            new Col("", "Sim", 52, BrushPath: "SBrush"), new Col("摘要", "Summary", 300, Wrap: true), new Col("任务", "Task", 180, Mono: true),
            new Col("用户决定", "Approval", 100), new Col("执行结果", "Result", 100), new Col("退出码", "Exit", 56),
            new Col("资源类别", "Class", 120), new Col("目标", "Target", 200), new Col("错误摘要", "Error", 240, Wrap: true),
            new Col("代理", "Agent", 110), new Col("项目", "Project", 140), new Col("模板", "Profile", 120));

        _timeline.Content = TimelineView(events);
    }

    private static bool Contains(string? s, string text) => s != null && s.Contains(text, StringComparison.OrdinalIgnoreCase);

    private static UIElement TimelineView(IReadOnlyList<AuditEvent> events)
    {
        var groups = events.Where(e => e.TaskId != null).GroupBy(e => e.TaskId!).OrderByDescending(g => g.Max(e => e.Seq)).Take(25).ToList();
        if (groups.Count == 0) return Ui.Empty("筛选结果里没有与任务关联的记录。");
        var panel = new StackPanel();
        foreach (var g in groups)
        {
            var first = g.First();
            var end = g.LastOrDefault(e => e.Type == AuditTypes.TaskEnd);
            var body = new StackPanel();
            foreach (var e in g.OrderBy(e => e.Seq).TakeLast(60))
            {
                var line = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                var time = Ui.Text(Shell.LocalShort(e.Time), 12, "SubTextBrush", mono: true).W(70);
                time.VerticalAlignment = VerticalAlignment.Top;
                DockPanel.SetDock(time, Dock.Left);
                line.Children.Add(time);
                var chips = Ui.Row(Ui.Chip(TypeName(e.Type), "GreyBrush", 10.5),
                    e.Decision == null ? null : Ui.Chip(Shell.DecisionText(e.Decision), e.Decision switch { "Allow" or "Isolate" => "TealBrush", "Deny" => "RedBrush", "ReadOnly" => "BlueBrush", "Unsupported" => "GreyBrush", _ => "AmberBrush" }, 10.5),
                    e.ToolId == null ? null : Ui.Text(e.ToolId, 12, mono: true).M(0, 0, 8, 0));
                chips.VerticalAlignment = VerticalAlignment.Top;
                DockPanel.SetDock(chips, Dock.Left);
                line.Children.Add(chips);
                line.Children.Add(Ui.Text((e.Approval != null ? $"用户决定 {e.Approval}｜" : "") + (e.Summary ?? e.Result ?? ""), 12.5));
                body.Children.Add(line);
            }
            var card = Ui.Card($"{g.Key}", body,
                $"{first.AgentId}｜{first.Project}｜模板 {first.ProfileId}{(first.ParentTaskId != null ? $"｜父任务 {first.ParentTaskId}" : "")}｜{(end == null ? "未见结束记录" : "结束：" + end.Result)}｜{g.Count()} 条记录");
            card.Background = Ui.B("CardAltBrush");
            panel.Children.Add(card);
        }
        return new ScrollViewer { MaxHeight = 560, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = panel };
    }

    private static UIElement IntegrityView(AuditVerification v)
    {
        var p = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        p.Children.Add(v.Ok
            ? Ui.Banner($"哈希链校验通过，共 {v.Records} 条记录。", "sim")
            : Ui.Banner($"哈希链校验发现 {v.Issues.Count} 个问题（共 {v.Records} 条记录）。", "error"));
        foreach (var i in v.Issues) p.Children.Add(Ui.Text($"· [{i.Kind}] {i.Detail}", 12.5, "RedBrush").M(0, 1, 0, 1));
        if (v.ExplainedGaps.Count > 0)
        {
            p.Children.Add(Ui.Sub("可以解释的记录缺口").M(0, 8, 0, 2));
            foreach (var g in v.ExplainedGaps) p.Children.Add(Ui.Text("· " + g, 12.5).M(0, 1, 0, 1));
        }
        p.Children.Add(Ui.Sub("校验的范围与限制").M(0, 10, 0, 2));
        p.Children.Add(Ui.Text(v.Limitations, 12.5, "SubTextBrush"));
        return p;
    }
}
