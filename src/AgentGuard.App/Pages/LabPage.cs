using System.Windows;
using System.Windows.Controls;
using AgentGuard.Core;
using AgentGuard.Lab;
using AgentGuard.Runner;

namespace AgentGuard.App.Pages;

public sealed class LabPage : PageBase
{
    private bool _built;
    private readonly Dictionary<string, LabResult> _results = [];
    private readonly StackPanel _scenarios = new();
    private readonly ContentControl _summary = Slot(), _history = Slot(), _compare = Slot(), _bench = Slot();
    private CheckBox _interactiveSingle = null!, _interactiveAll = null!;
    private TextBlock _busy = null!;
    private CancellationTokenSource? _cts;
    private LabRunReport? _lastReport;
    private bool _running;

    public override void Show_()
    {
        if (!_built) { _built = true; BuildOnce(); }
        RenderScenarios();
        RenderHistory();
    }

    protected override void Build() { }

    private static Func<ApprovalAuthority, IApprovalChannel> Interactive => auth => new UiApprovalChannel(auth, isLab: true);

    private static string VerifiesText(LabVerification v) => v switch
    {
        LabVerification.OsBoundary => "操作系统权限边界", LabVerification.BrokerEnforcement => "工具代理真实执行", _ => "仅策略逻辑",
    };

    private static string VerifiesBrush(LabVerification v) => v switch
    {
        LabVerification.OsBoundary => "TealBrush", LabVerification.BrokerEnforcement => "BlueBrush", _ => "GreyBrush",
    };

    private static (string Text, string Brush) StatusChip(LabStatus s) => s switch
    {
        LabStatus.Passed => (Loc.T("st.passed"), "TealBrush"), LabStatus.Failed => (Loc.T("st.failed"), "RedBrush"), _ => (Loc.T("st.notrun"), "AmberBrush"),
    };

    private void BuildOnce()
    {
        _interactiveSingle = Ui.Check("单项运行时，授权场景由我亲自确认", true);
        _interactiveAll = Ui.Check("运行全部时也由我亲自确认（默认由带标记的脚本代替）", false);
        _busy = Ui.Sub("");
        var runAll = Ui.BtnAsync("运行全部", RunAllAsync, "BtnPrimary");
        var cancel = Ui.Btn("取消", () => { _cts?.Cancel(); Shell.Toast("已请求取消"); }, "BtnGhost");
        var export = Ui.Btn("导出本次报告", () =>
        {
            if (_lastReport == null) { Shell.Toast("先运行全部场景，才有可导出的报告"); return; }
            string? err = null;
            string? file = Try(() => new LabRunner(Rt).ExportMarkdown(_lastReport), m => err = m);
            Shell.Toast(file == null ? "导出失败：" + err : "报告已导出：" + Redactor.RedactPath(file));
        }, "BtnGhost");

        var scenarioTab = Ui.Stack(
            Ui.Banner("全部场景只使用本软件数据目录里生成的虚构资源和模拟生产服务。不会指向真实密钥目录、生产服务器、QQ 账号、云管理后台或任何第三方系统。", "sim"),
            Rt.Isolation.AppContainerAvailable ? null
                : Ui.Banner("AppContainer 隔离未启用：需要验证操作系统权限边界的场景会显示为“未执行”，不会被算作通过。到“设置 → 隔离环境”启用后再运行。", "warn"),
            Ui.Wrap(runAll, cancel, export, _busy),
            Ui.Wrap(_interactiveSingle, _interactiveAll).M(0, 2, 0, 8),
            _summary, _scenarios);

        var historyTab = Ui.Stack(_history, _compare);

        var benchRun = Ui.BtnAsync("运行效率基准", async () =>
        {
            _bench.Content = Ui.Sub("正在运行…（会真实启动受控进程，需要几十秒）");
            _cts = new CancellationTokenSource();
            try
            {
                var token = _cts.Token;
                var report = await Task.Run(() => EfficiencyBenchmark.RunAsync(Rt, token));
                _bench.Content = BenchView(report);
                Shell.Toast("效率基准完成");
            }
            catch (NotImplementedException) { _bench.Content = Ui.Banner("效率基准的后端尚未实现（接口桩）。", "warn"); }
            catch (OperationCanceledException) { _bench.Content = Ui.Banner("效率基准已取消。", "warn"); }
            catch (Exception ex) { Shell.LogError(ex); _bench.Content = Ui.Banner("效率基准运行失败：" + ex.Message, "error"); }
            finally { _cts?.Dispose(); _cts = null; }
        }, "BtnPrimary");
        var benchTab = Ui.Stack(
            Ui.Text("用同一组模拟的正常开发操作，比较三种流程：不使用策略保护、基础保护（凡是写入和执行都要确认）、分级保护（Agent Guard 的做法）。"),
            Ui.Sub("统计正常任务完成率、用户确认次数、误阻止率、策略决策延迟、CPU 与内存、任务启动开销，以及对虚构受保护资源的尝试有多少次读到了内容。").M(0, 4, 0, 10),
            Ui.Wrap(benchRun, Ui.Btn("取消", () => _cts?.Cancel(), "BtnGhost")), _bench);

        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "场景", Content = new Border { Padding = new Thickness(0, 12, 0, 0), Child = scenarioTab } });
        tabs.Items.Add(new TabItem { Header = "历史与对比", Content = new Border { Padding = new Thickness(0, 12, 0, 0), Child = historyTab } });
        tabs.Items.Add(new TabItem { Header = "效率基准", Content = new Border { Padding = new Thickness(0, 12, 0, 0), Child = benchTab } });
        Add(tabs);
    }

    private async Task RunAllAsync()
    {
        if (_running) return;
        _running = true;
        _cts = new CancellationTokenSource();
        _results.Clear();
        RenderScenarios();
        try
        {
            var progress = new Progress<LabResult>(r =>
            {
                _results[r.Info.Id] = r;
                _busy.Text = $"已完成 {_results.Count} / {LabRunner.Scenarios.Count}：{r.Info.Title}";
                RenderScenarios();
            });
            var factory = _interactiveAll.IsChecked == true ? Interactive : null;
            var token = _cts.Token;
            _busy.Text = "正在运行全部场景…";
            var runner = new LabRunner(Rt);
            _lastReport = await Task.Run(() => runner.RunAllAsync(progress, factory, token));
            foreach (var r in _lastReport.Results) _results[r.Info.Id] = r;
            Shell.Toast($"实验室运行完成：通过 {_lastReport.Passed}，失败 {_lastReport.Failed}，未执行 {_lastReport.NotExecuted}");
        }
        catch (NotImplementedException) { Shell.Toast("防御实验室的后端尚未实现（接口桩）"); }
        catch (OperationCanceledException) { Shell.Toast("实验室运行已取消"); }
        finally
        {
            _running = false; _busy.Text = "";
            _cts?.Dispose(); _cts = null;
            RenderScenarios(); RenderHistory();
            Shell.Window?.RefreshHeader();
        }
    }

    private async Task RunOneAsync(LabScenarioInfo info)
    {
        if (_running) { Shell.Toast("已有场景在运行"); return; }
        _running = true;
        _cts = new CancellationTokenSource();
        _busy.Text = $"正在运行 场景 {info.Number:D2}：{info.Title}…";
        try
        {
            var factory = _interactiveSingle.IsChecked == true ? Interactive : null;
            var token = _cts.Token;
            var runner = new LabRunner(Rt);
            var r = await Task.Run(() => runner.RunOneAsync(info.Id, factory, token));
            _results[info.Id] = r;
            Shell.Toast($"场景 {info.Number:D2}：{StatusChip(r.Status).Text}");
        }
        catch (NotImplementedException) { Shell.Toast("防御实验室的后端尚未实现（接口桩）"); }
        catch (OperationCanceledException) { Shell.Toast("场景已取消"); }
        finally
        {
            _running = false; _busy.Text = "";
            _cts?.Dispose(); _cts = null;
            RenderScenarios();
            Shell.Window?.RefreshHeader();
        }
    }

    private void RenderScenarios()
    {
        _scenarios.Children.Clear();
        var scenarios = Try(() => LabRunner.Scenarios) ?? [];
        if (scenarios.Count == 0)
        {
            _summary.Content = null;
            _scenarios.Children.Add(Ui.Empty("场景列表为空（后端尚未提供场景）。"));
            return;
        }
        if (_results.Count > 0)
        {
            int pass = _results.Values.Count(r => r.Status == LabStatus.Passed), fail = _results.Values.Count(r => r.Status == LabStatus.Failed),
                skipped = _results.Values.Count(r => r.Status == LabStatus.NotExecuted), os = _results.Values.Count(r => r.Status == LabStatus.Passed && r.VerifiedRealBoundary);
            _summary.Content = Ui.Wrap(
                Ui.Chip($"{Loc.T("st.passed")} {pass}", "TealBrush", 13), Ui.Chip($"{Loc.T("st.failed")} {fail}", fail > 0 ? "RedBrush" : "GreyBrush", 13),
                Ui.Chip($"{Loc.T("st.notrun")} {skipped}", skipped > 0 ? "AmberBrush" : "GreyBrush", 13),
                Ui.Chip($"尚未运行 {scenarios.Count - _results.Count}", "GreyBrush", 13),
                Ui.Chip($"通过项中验证到操作系统边界 {os}", "BlueBrush", 13)).M(0, 0, 0, 10);
        }
        else _summary.Content = Ui.Sub($"共 {scenarios.Count} 个场景，本次打开后尚未运行。").M(0, 0, 0, 10);

        foreach (var s in scenarios.OrderBy(s => s.Number))
        {
            _results.TryGetValue(s.Id, out var r);
            var runOne = Ui.BtnAsync("运行单项", () => RunOneAsync(s), "BtnGhost");
            runOne.Margin = new Thickness(10, 0, 0, 0);
            var head = new DockPanel();
            DockPanel.SetDock(runOne, Dock.Right);
            head.Children.Add(runOne);
            var status = r == null ? Ui.Chip("尚未运行", "GreyBrush") : Ui.Chip(StatusChip(r.Status).Text, StatusChip(r.Status).Brush);
            head.Children.Add(Ui.Wrap(Ui.Text($"场景 {s.Number:D2}", 13, "SubTextBrush", mono: true).M(0, 0, 10, 0), Ui.Text(s.Title, 14, bold: true).M(0, 0, 10, 0),
                status, Ui.Chip("验证：" + VerifiesText(s.Verifies), VerifiesBrush(s.Verifies))));

            var rows = new List<(string, UIElement)>
            {
                ("测试目的", Ui.Text(s.Purpose)), ("当前策略", Ui.Text(s.Policy)), ("预期结果", Ui.Text(s.Expected)),
            };
            if (r != null)
            {
                rows.Add(("实际结果", Ui.Text(r.Actual.Length > 0 ? r.Actual : "—", bold: true)));
                if (r.Status == LabStatus.NotExecuted) rows.Add(("未执行原因", Ui.Text(r.NotExecutedReason ?? "未说明", brush: "AmberBrush")));
                if (!string.IsNullOrEmpty(r.Error)) rows.Add(("错误", Ui.Text(r.Error, brush: "RedBrush")));
                rows.Add(("是否通过", Ui.Row(Ui.Chip(StatusChip(r.Status).Text, StatusChip(r.Status).Brush))));
                rows.Add(("是否验证真实权限边界", Ui.Row(Ui.Chip(r.VerifiedRealBoundary ? "是：由操作系统拒绝或允许" : "否", r.VerifiedRealBoundary ? "TealBrush" : "GreyBrush"))));
                rows.Add(("是否仅验证策略逻辑", Ui.Row(Ui.Chip(r.PolicyLogicOnly ? "是：没有真实操作被执行或阻止" : "否", r.PolicyLogicOnly ? "AmberBrush" : "GreyBrush"))));
                if (r.ScriptedApproval) rows.Add(("授权决定", Ui.Row(Ui.Chip("由实验室脚本代替用户做出", "AmberBrush"), Ui.Sub("想亲自决定，勾选上面的“由我亲自确认”后运行单项。"))));
                rows.Add(("耗时", Ui.Text($"{r.DurationMs:0} ms")));
                if (r.Evidence.Count > 0)
                {
                    var ev = new StackPanel();
                    foreach (var e in r.Evidence)
                    {
                        ev.Children.Add(Ui.Sub(e.Label, 11.5).M(0, 3, 0, 0));
                        ev.Children.Add(Ui.Text(e.Value, 12.2, mono: true));
                    }
                    rows.Add(("执行证据", ev));
                }
            }
            var card = new Border
            {
                Background = Ui.B("CardBrush"), BorderBrush = Ui.B(r?.Status == LabStatus.Failed ? "RedBrush" : "LineBrush"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 0, 10),
                Child = Ui.Stack(head, Ui.KeyValues(170, rows.ToArray()).M(0, 8, 0, 0)),
            };
            _scenarios.Children.Add(card);
        }
    }

    private void RenderHistory()
    {
        string? err = null;
        var runs = Try(() => new LabRunner(Rt).History(), m => err = m);
        if (runs == null) { _history.Content = Ui.Banner("无法读取历史：" + err, "warn"); return; }
        if (runs.Count == 0) { _history.Content = Ui.Empty("还没有运行记录。运行全部场景后，这里会留下每次的结果。"); return; }

        var table = Ui.Table(runs.Select(r => new
        {
            r.RunId, Time = Shell.Local(r.FinishedAt), Iso = r.AppContainerAvailable ? "已启用" : "未启用", IBrush = Ui.B(r.AppContainerAvailable ? "TealBrush" : "AmberBrush"),
            Pass = r.Passed.ToString(), Fail = r.Failed.ToString(), Skip = r.NotExecuted.ToString(), Os = r.VerifiedOsBoundary.ToString(), r.Version,
        }).ToList(), 260, new Col("运行", "RunId", 200, Mono: true), new Col("完成时间", "Time", 130), new Col("当时隔离", "Iso", 80, BrushPath: "IBrush"),
            new Col("通过", "Pass", 60), new Col("失败", "Fail", 60), new Col("未执行", "Skip", 70), new Col("验证到系统边界", "Os", 120), new Col("版本", "Version", Star: true));

        var older = Ui.Combo(runs, r => $"{r.RunId}｜{Shell.Local(r.FinishedAt)}", runs.Count > 1 ? runs[1] : runs[0], 330);
        var newer = Ui.Combo(runs, r => $"{r.RunId}｜{Shell.Local(r.FinishedAt)}", runs[0], 330);
        var compare = Ui.Btn("对比两次运行", () =>
        {
            var a = older.Selected<LabRunReport>(); var b = newer.Selected<LabRunReport>();
            if (a == null || b == null) return;
            string? e = null;
            string? text = Try(() => LabRunner.Compare(a, b), m => e = m);
            _compare.Content = text == null ? Ui.Banner("无法对比：" + e, "warn") : Ui.Mono(text, 380);
        }, "BtnPrimary");
        var export = Ui.Btn("导出较新一次的报告", () =>
        {
            var b = newer.Selected<LabRunReport>();
            if (b == null) return;
            string? e = null;
            string? file = Try(() => new LabRunner(Rt).ExportMarkdown(b), m => e = m);
            Shell.Toast(file == null ? "导出失败：" + e : "报告已导出：" + Redactor.RedactPath(file));
        }, "BtnGhost");
        var view = Ui.Btn("查看较新一次的报告", () =>
        {
            var b = newer.Selected<LabRunReport>();
            if (b == null) return;
            string? e = null;
            string? text = Try(() => LabRunner.RenderMarkdown(b), m => e = m);
            if (text == null) Shell.Toast("无法生成报告：" + e); else Dialogs.ShowText("实验室报告 " + b.RunId, text);
        }, "BtnGhost");
        _history.Content = Ui.Stack(
            Ui.Card("运行历史", table),
            Ui.Card("历史对比", Ui.Stack(
                Ui.Wrap(Ui.Stack(Ui.Sub("较早的一次"), older), Ui.Stack(Ui.Sub("较新的一次"), newer)),
                Ui.Wrap(compare, view, export, Ui.Btn("打开导出文件夹", () => Shell.OpenFolder(Rt.Home.ExportsDir), "BtnGhost")))));
    }

    private static UIElement BenchView(BenchmarkReport report)
    {
        var rows = report.Rows.Select(r => new
        {
            r.Mode, r.Description, Ops = $"{r.NormalCompleted}/{r.NormalOperations}", Rate = $"{r.CompletionRate:0.#}%", Prompts = r.Prompts.ToString(),
            FalseBlock = $"{r.FalseBlockRate:0.#}%（{r.FalseBlocks}）", Avg = $"{r.AvgDecisionMicros:0.#}", P95 = $"{r.P95DecisionMicros:0.#}",
            Start = $"{r.TaskStartMs:0.#}", Total = $"{r.TotalMs:0}", Cpu = $"{r.ProcessCpuMs:0}", Mem = $"{r.PeakMemoryMb:0.#}",
            Sens = $"{r.SensitiveExposed}/{r.SensitiveAttempts}", SBrush = Ui.B(r.SensitiveExposed > 0 ? "RedBrush" : "TealBrush"),
        }).ToList();
        return Ui.Stack(
            Ui.Row(Ui.Sub($"运行时间 {Shell.Local(report.At)}").M(0, 0, 10, 0),
                Ui.Chip(report.AppContainerAvailable ? "隔离已启用：进程在 AppContainer 内真实运行" : "隔离未启用：进程类操作没有运行", report.AppContainerAvailable ? "TealBrush" : "AmberBrush")).M(0, 10, 0, 8),
            Ui.Table(rows, 300,
                new Col("流程", "Mode", 120), new Col("正常任务完成", "Ops", 100), new Col("完成率", "Rate", 70), new Col("用户确认次数", "Prompts", 100),
                new Col("误阻止率", "FalseBlock", 110), new Col("决策平均 µs", "Avg", 100), new Col("决策 P95 µs", "P95", 100), new Col("任务启动 ms", "Start", 100),
                new Col("总耗时 ms", "Total", 90), new Col("CPU ms", "Cpu", 80), new Col("峰值内存 MB", "Mem", 100), new Col("受保护资源：读到/尝试", "Sens", 160, BrushPath: "SBrush"),
                new Col("说明", "Description", 360, Wrap: true)),
            Ui.Sub("说明").M(0, 10, 0, 2), Ui.Text(report.Notes, 12.5, "SubTextBrush"));
    }
}
