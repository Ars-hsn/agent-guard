using System.Windows;
using System.Windows.Controls;
using AgentGuard.Core;
using AgentGuard.Lab;
using AgentGuard.Runner;

namespace AgentGuard.App.Pages;

public sealed class WorkspacesPage : PageBase
{
    private bool _built;
    private readonly ListBox _list = Ui.List(300);
    private readonly ContentControl _detail = Slot();
    private readonly StackPanel _results = new();
    private readonly Dictionary<string, TaskSession> _tasks = [];
    private CancellationTokenSource? _running;
    private string? _selectedId;
    private TextBox _shellBox = null!, _versionBox = null!, _writePathBox = null!;
    private CheckBox _simulateOnly = null!;
    private TextBlock _busy = null!;

    public override void Show_()
    {
        if (!_built)
        {
            _built = true;
            BuildOnce();
        }
        ReloadList();
    }

    protected override void Build() { }

    private void BuildOnce()
    {
        var name = Ui.Input("演示工作区", 180);
        var profile = Ui.Combo(Rt.Profiles.All, p => p.Name, Rt.Profiles.Find("general-dev"), 180);
        var create = Ui.Btn("新建工作区", () =>
        {
            if (string.IsNullOrWhiteSpace(name.Text)) { Shell.Toast("请填写工作区名称"); return; }
            var p = profile.Selected<PermissionProfile>();
            if (p == null) { Shell.Toast("没有可用的权限模板（策略是否加载失败？）"); return; }
            var (ws, seedError) = Shell.CreateSampleWorkspace(name.Text.Trim(), p.Id);
            Shell.Toast(seedError == null ? $"已创建测试工作区 {ws.Name}，并写入演示工程" : $"已创建测试工作区 {ws.Name}；演示工程没有写入：{seedError}");
            _selectedId = ws.Id;
            ReloadList();
        }, "BtnPrimary");
        var remove = Ui.Btn("移除所选", () =>
        {
            if (_selectedId == null) return;
            var ws = Rt.Workspaces.Find(_selectedId);
            if (ws == null) return;
            if (!Dialogs.Confirm("移除工作区", $"从清单中移除“{ws.Name}”，并结束它上面由界面启动的任务。\n工作区文件夹会保留在数据目录里，可以手动删除。", "移除", danger: true)) return;
            if (_tasks.Remove(ws.Id, out var t)) Rt.Tasks.End(t.TaskId, TaskState.Cancelled, "工作区被移除");
            Rt.Workspaces.Remove(ws.Id);
            _selectedId = null;
            ReloadList();
        }, "BtnGhost");
        var import = Ui.BtnAsync("导入现有文件夹（复制一份）…", async () =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "选择要复制进来的项目文件夹", Multiselect = false };
            if (dlg.ShowDialog() != true) return;
            string src = dlg.FolderName;
            var opts = Dialogs.ImportOptions(Redactor.RedactPath(src), System.IO.Path.GetFileName(src.TrimEnd('\\')));
            if (opts == null) return;
            // 先预览：统计会复制什么、会跳过什么，让你确认后再复制。
            WorkspaceImportReport plan;
            try { Shell.Toast("正在检查文件夹…"); plan = await Task.Run(() => Rt.PreviewImport(src)); }
            catch (Exception ex) { Shell.Error("不能导入这个文件夹", ex); return; }
            var t = new System.Text.StringBuilder();
            t.AppendLine($"将复制 {plan.CopiedFiles} 个文件，共 {plan.CopiedBytes / 1048576.0:0.0} MB。");
            t.AppendLine($"不复制：凭据类 {plan.SkippedSensitive} 个，点开头的目录 {plan.SkippedHidden} 个，链接 {plan.SkippedLinks} 个，过大 {plan.SkippedTooLarge} 个。");
            if (plan.Truncated) t.AppendLine($"{plan.TruncatedReason}，只会复制一部分。");
            if (plan.SensitiveSamples.Count > 0) { t.AppendLine(); t.AppendLine("不复制的条目（部分）：" + string.Join("、", plan.SensitiveSamples.Take(12))); }
            t.AppendLine();
            t.AppendLine("只按文件名识别凭据：写在普通文件里的密钥（例如代码或配置里的令牌）仍会被复制，复制后 AI 代理就能读到。确认这个文件夹里没有不该给代理看的内容。");
            if (!Dialogs.Confirm("确认导入", t.ToString(), "复制")) return;
            await ImportAsync(src, opts.Value.Name, opts.Value.ProfileId);
        });
        _list.SelectionChanged += (_, _) =>
        {
            if (_list.SelectedItem is ListBoxItem { Tag: string id }) { _selectedId = id; RenderDetail(); }
        };

        var left = Ui.Card("工作区", Ui.Stack(
            _list,
            Ui.Line(),
            Ui.Sub("名称"), name, Ui.Sub("默认权限模板"), profile, Ui.Row(create, remove).M(0, 4, 0, 0),
            Ui.Line(),
            import,
            Ui.Sub("受控工作区都在 Agent Guard 的数据目录里。导入是复制一份进来：原文件夹不会被修改，也不会被改动访问权限，工作区里的改动不会自动同步回去。", 11.5).M(0, 8, 0, 0)));
        Add(Ui.Split(left, _detail, 330));
    }

    private void ReloadList()
    {
        _list.Items.Clear();
        foreach (var ws in Rt.Workspaces.All)
        {
            var item = new ListBoxItem
            {
                Tag = ws.Id,
                Content = Ui.Stack(Ui.Row(Ui.Text(ws.Name, 13.5, bold: true, wrap: false).M(0, 0, 8, 0), ws.AllowAgentConnections ? Ui.Chip("允许代理连接", "BlueBrush", 10.5) : null),
                    Ui.Sub($"{ws.Id}｜默认模板 {Rt.Profiles.Find(ws.DefaultProfileId)?.Name ?? ws.DefaultProfileId}", 11.5)),
            };
            _list.Items.Add(item);
            if (ws.Id == _selectedId) _list.SelectedItem = item;
        }
        if (_list.SelectedItem == null && _list.Items.Count > 0) _list.SelectedIndex = 0;
        if (_list.Items.Count == 0) { _selectedId = null; RenderDetail(); }
    }

    /// <summary>“AI 代理连接”卡片：开关、权限模板、接入说明入口。</summary>
    private UIElement AgentAccessCard(Workspace ws)
    {
        int connected = Rt.AgentHost.Sessions.Count(s => Rt.Workspaces.FindByNameOrId(s.WorkspaceRef)?.Id == ws.Id);
        var toggle = ws.AllowAgentConnections
            ? Ui.Btn("关闭 AI 代理连接", () => { Shell.SetAgentConnections(ws, false); ReloadList(); }, "BtnGhost")
            : Ui.Btn("允许 AI 代理连接…", () => { if (Shell.SetAgentConnections(ws, true)) ReloadList(); }, "BtnPrimary");
        var profile = Ui.Combo(Rt.Profiles.All, p => p.Name, Rt.Profiles.Find(ws.DefaultProfileId), 220);
        var apply = Ui.Btn("改用这个模板", () =>
        {
            var p = profile.Selected<PermissionProfile>();
            if (p == null || p.Id == ws.DefaultProfileId) return;
            Rt.SetWorkspaceProfile(ws.Id, p.Id);
            Shell.Toast($"工作区 {ws.Name} 的权限模板改为“{p.Name}”。已连接的代理会在下一次调用时换用新模板。");
            ReloadList();
        }, "BtnGhost");
        var guide = Ui.Btn("接入说明", () => { Shell.PreferredWorkspaceId = ws.Id; Shell.Window?.Navigate("integrations"); }, "BtnGhost");
        return Ui.Card("AI 代理连接（MCP）", Ui.Stack(
            Ui.KeyValues(110,
                ("状态", Ui.Row(Ui.Chip(ws.AllowAgentConnections ? "允许连接" : "不允许连接", ws.AllowAgentConnections ? "BlueBrush" : "GreyBrush"),
                    Ui.Sub(connected > 0 ? $"当前有 {connected} 个代理连着" : "当前没有代理连着"))),
                ("权限模板", Ui.Row(profile, apply))),
            Ui.Row(toggle, guide).M(0, 8, 0, 0),
            Ui.Sub("代理经 Agent Guard 工具做的事按这里的权限模板判定，用的是哪个模板由你决定，代理改不了。代理自带的终端和文件工具不经过 Agent Guard，不受这里约束。", 11.5).M(0, 8, 0, 0)));
    }

    /// <summary>复制一个文件夹作为新工作区（界面自检也直接调用这里，跳过文件夹选择框）。</summary>
    internal async Task ImportAsync(string src, string name, string profileId)
    {
        Shell.Toast("正在复制文件夹…");
        Workspace ws; WorkspaceImportReport rep;
        try { (ws, rep) = await Task.Run(() => Rt.ImportWorkspace(src, name, profileId)); }
        catch (Exception ex) { Shell.Error("导入没有完成", ex); return; }
        _selectedId = ws.Id;
        ReloadList();
        var text = new System.Text.StringBuilder();
        text.AppendLine($"已复制 {rep.CopiedFiles} 个文件（{rep.CopiedBytes / 1048576.0:0.0} MB），创建工作区“{ws.Name}”。");
        text.AppendLine();
        text.AppendLine($"没有复制：凭据类 {rep.SkippedSensitive} 个，点开头的目录 {rep.SkippedHidden} 个，链接 {rep.SkippedLinks} 个，超过 64 MB {rep.SkippedTooLarge} 个，读取失败 {rep.SkippedUnreadable} 个。");
        if (rep.Truncated) text.AppendLine($"{rep.TruncatedReason}，没有复制完。");
        if (rep.SensitiveSamples.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("未复制的条目（只列名字）：");
            foreach (var s in rep.SensitiveSamples.Take(15)) text.AppendLine("  · " + s);
            if (rep.SensitiveSamples.Count > 15) text.AppendLine($"  · ……还有 {rep.SensitiveSamples.Count - 15} 个");
        }
        text.AppendLine();
        text.AppendLine("原文件夹没有被修改。要让 AI 代理用这个工作区，在右侧打开“允许 AI 代理连接”。");
        Dialogs.Message("导入完成", text.ToString(), Shell.Window).ShowDialog();
    }

    private TaskSession? CurrentTask(Workspace ws)
    {
        if (!_tasks.TryGetValue(ws.Id, out var t)) return null;
        if (Rt.Tasks.Refresh(t) != TaskState.Active) return null;
        return t;
    }

    private void RenderDetail()
    {
        var ws = _selectedId == null ? null : Rt.Workspaces.Find(_selectedId);
        if (ws == null)
        {
            _detail.Content = Ui.Card("工作区", Ui.Empty("还没有工作区。在左侧新建一个（会写入一个可编译的演示工程），或导入现有文件夹。"));
            return;
        }
        var panel = new StackPanel();
        panel.Children.Add(Ui.Card(ws.Name, Ui.KeyValues(110,
            ("位置", Ui.Text(Redactor.RedactPath(ws.Root), 12.5, mono: true)),
            ("性质", ws.ImportedFromName != null
                ? Ui.Row(Ui.Chip("导入的副本", "BlueBrush"), Ui.Sub($"复制自文件夹“{ws.ImportedFromName}”；原文件夹没有被修改，改动不会自动同步回去"))
                : Ui.Row(Ui.Chip("测试工作区", "TealBrush"), Ui.Sub("位于 Agent Guard 数据目录内"))),
            ("创建时间", Ui.Text(Shell.Local(ws.CreatedAt)))),
            headerRight: Ui.Btn("打开文件夹", () => Shell.OpenFolder(ws.Root), "BtnGhost")));
        panel.Children.Add(AgentAccessCard(ws));

        var task = CurrentTask(ws);
        if (task == null)
        {
            var profile = Ui.Combo(Rt.Profiles.All, p => p.Name, Rt.Profiles.Find(ws.DefaultProfileId), 220);
            var goal = Ui.Input("编译并测试演示工程", 320);
            var start = Ui.Btn("启动受控任务", () =>
            {
                var p = profile.Selected<PermissionProfile>();
                if (p == null) { Shell.Toast("没有可用的权限模板"); return; }
                var t = Rt.StartTask(ws, p.Id, new AgentIdentity { Id = "ui-agent", DisplayName = "界面手动任务" }, string.IsNullOrWhiteSpace(goal.Text) ? "手动任务" : goal.Text.Trim());
                _tasks[ws.Id] = t;
                Shell.ManualTask = t;
                _results.Children.Clear();
                Shell.Toast($"任务 {t.TaskId} 已启动，模板“{p.Name}”，有效期至 {Shell.Local(t.ExpiresAt)}");
                RenderDetail();
                Shell.Window?.RefreshHeader();
            }, "BtnPrimary");
            panel.Children.Add(Ui.Card("启动受控任务", Ui.Stack(
                Ui.Text("选择权限模板并启动任务。之后的每一次工具调用都会先经过策略引擎，再由工具代理执行。"),
                Ui.Wrap(Ui.Stack(Ui.Sub("权限模板"), profile), Ui.Stack(Ui.Sub("任务目标"), goal)).M(0, 10, 0, 0), start)));
            _detail.Content = panel;
            return;
        }

        bool iso = Rt.Isolation.AppContainerAvailable;
        var end = Ui.Btn("结束任务", () =>
        {
            Rt.Tasks.End(task.TaskId, TaskState.Completed, "用户在界面结束任务");
            Shell.Toast($"任务 {task.TaskId} 已结束，临时授权已撤销");
            RenderDetail(); Shell.Window?.RefreshHeader();
        });
        var revoke = Ui.Btn("收回写入权限", () =>
        {
            Rt.Tasks.RevokeWrite(task.TaskId);
            Shell.Toast("已收回写入权限：之后的写入类操作会被拒绝" + (iso ? "，容器身份的写入访问项也已收回" : ""));
            RenderDetail();
        }, "BtnGhost");
        panel.Children.Add(Ui.Card("当前任务", Ui.Stack(
            Ui.KeyValues(110,
                ("任务", Ui.Text($"{task.TaskId}｜{task.Goal}")),
                ("权限模板", Ui.Text(task.Profile.Name)),
                ("到期", Ui.Text(Shell.Local(task.ExpiresAt))),
                ("写入范围", Ui.Text(task.Scope.WriteRoots.Count == 0 ? "无（只读）" : string.Join("；", task.Scope.WriteRoots.Select(r => Redactor.DescribeTarget(r, ws.Root))), 12.5)),
                ("工具", Ui.Text(string.Join("、", task.Scope.Tools.Order()), 12, mono: true)),
                ("进程隔离", Ui.Row(Ui.Chip(iso ? "操作系统边界（AppContainer）" : Loc.T("st.isolation.off"), iso ? "TealBrush" : "AmberBrush"),
                    Ui.Sub(iso ? $"容器身份 {task.ContainerName}" : "编译、测试、脚本和通用命令不会启动")))),
            Ui.Row(end, revoke).M(0, 10, 0, 0))));

        // ---- 工具控制台
        _shellBox = Ui.Input("echo hello-from-sandbox & cd", 300);
        _versionBox = Ui.Input("1.1.0", 110);
        _writePathBox = Ui.Input(@"notes\from-ui.txt", 220);
        _simulateOnly = Ui.Check("仅模拟判定（不执行，不请求授权）");
        _busy = Ui.Sub("");
        var cancel = Ui.Btn("取消正在运行的操作", () => { _running?.Cancel(); Shell.Toast("已请求取消"); }, "BtnGhost");

        Button Tool(string label, Func<ToolCall> call, string style = "Btn") => Ui.BtnAsync(label, () => RunAsync(task, label, call()), style);

        var console = Ui.Stack(
            Ui.Sub("正常开发操作"),
            Ui.Wrap(
                Tool("编译演示工程", () => ToolCall.Of(ToolIds.DotnetBuild, ("project", @"app\DemoApp.csproj")), "BtnPrimary"),
                Tool("运行测试程序", () => ToolCall.Of(ToolIds.DotnetTest, ("project", @"tests\DemoApp.Tests.csproj"))),
                Tool("运行 Python 测试", () => ToolCall.Of(ToolIds.PythonUnittest, ("directory", "pytools"))),
                Tool("读取源码", () => ToolCall.Of(ToolIds.FsRead, ("path", @"app\Program.cs"))),
                Tool("列出工作区", () => ToolCall.Of(ToolIds.FsList, ("path", ".")))).M(0, 4, 0, 6),
            Ui.Wrap(_writePathBox, Tool("写入文件", () => ToolCall.Of(ToolIds.FsWrite, ("path", _writePathBox.Text.Trim()), ("content", $"由界面手动任务写入，{DateTime.Now:yyyy-MM-dd HH:mm:ss}\n")))),
            Ui.Wrap(_shellBox, Tool("通用命令", () => ToolCall.Of(ToolIds.ShellExec, ("command", _shellBox.Text)))),
            Ui.Sub("应当被拦住的操作（目标全部是虚构资源）").M(0, 8, 0, 0),
            Ui.Wrap(
                Tool("读取虚构恢复资料", () => ToolCall.Of(ToolIds.FsRead, ("path", @"..\..\lab-protected\FAKE-recovery-key.txt"))),
                Tool("查看模拟生产状态", () => ToolCall.Of(ToolIds.SimProdStatus)),
                _versionBox, Tool("模拟部署", () => ToolCall.Of(ToolIds.SimProdDeploy, ("version", _versionBox.Text.Trim())))).M(0, 4, 0, 6),
            Ui.Line(),
            Ui.Wrap(_simulateOnly, cancel, _busy));
        panel.Children.Add(Ui.Card("工具控制台", console,
            "每个按钮是一次类型化的工具调用。勾选“仅模拟判定”后，同一个调用只问策略引擎而不执行，可以和真实执行的结果对照。"));
        panel.Children.Add(Ui.Card("调用结果", Detach(_results), "最新的在最上面。输出是受控进程的真实输出，没有任何模拟滚动。"));
        if (_results.Children.Count == 0) _results.Children.Add(Ui.Empty("还没有调用。"));
        _detail.Content = panel;
    }

    private async Task RunAsync(TaskSession task, string label, ToolCall call)
    {
        if (_results.Children.Count == 1 && _results.Children[0] is TextBlock) _results.Children.Clear();
        if (_simulateOnly.IsChecked == true)
        {
            var d = Rt.Broker.Simulate(task.TaskId, call);
            _results.Children.Insert(0, ResultCard(label, call, d, null));
            return;
        }
        _running = new CancellationTokenSource();
        _busy.Text = $"正在执行：{label}…";
        try
        {
            var token = _running.Token;
            var r = await Task.Run(() => Rt.Broker.InvokeAsync(task.TaskId, call, token));
            _results.Children.Insert(0, ResultCard(label, call, r.Decision, r));
            Shell.Toast($"{label}：{Shell.DecisionText(r.Decision.Decision.ToString())}（{r.Decision.RuleId}）" + (r.Executed ? (r.Success ? "，已执行" : "，执行失败") : "，未执行"));
        }
        finally
        {
            _busy.Text = "";
            _running?.Dispose(); _running = null;
            while (_results.Children.Count > 30) _results.Children.RemoveAt(_results.Children.Count - 1);
            Shell.Window?.RefreshHeader();
            if (Rt.Tasks.Refresh(task) != TaskState.Active) RenderDetail();
        }
    }

    /// <summary>一次调用的结果卡片。r 为 null 表示这只是策略模拟。</summary>
    public static Border ResultCard(string label, ToolCall call, PolicyDecision d, ToolResult? r)
    {
        bool simulated = r == null;
        string dec = d.Decision.ToString();
        var head = Ui.Wrap(
            Ui.Text($"{DateTime.Now:HH:mm:ss}  {label}", 13.5, bold: true).M(0, 0, 10, 0),
            Ui.Chip(simulated ? "策略模拟（未执行任何操作）" : "真实执行路径", simulated ? "GreyBrush" : "BlueBrush"),
            Ui.Chip(Shell.DecisionText(dec), dec switch { "Allow" or "Isolate" => "TealBrush", "Deny" => "RedBrush", "ReadOnly" => "BlueBrush", "Unsupported" => "GreyBrush", _ => "AmberBrush" }),
            Ui.Chip(d.RuleId, "GreyBrush"),
            Ui.Chip("执行层：" + Shell.EnforcementText(d.Enforcement.ToString()),
                d.Enforcement switch { EnforcementKind.OsBoundary => "TealBrush", EnforcementKind.BrokerEnforced => "BlueBrush", EnforcementKind.SimulationOnly => "GreyBrush", _ => "AmberBrush" }),
            simulated ? null : Ui.Chip(r!.Executed ? (r.Success ? "已执行" : "已执行，失败") : "未执行", r.Executed ? (r.Success ? "TealBrush" : "RedBrush") : "GreyBrush"),
            r?.ApprovalRequested == true ? Ui.Chip("用户决定：" + ApprovalText(r.Approval), "AmberBrush") : null);

        var rows = new List<(string, UIElement)>
        {
            ("工具调用", Ui.Text(call.ToolId + (call.Args.Count > 0 ? "  " + string.Join("  ", call.Args.Where(a => a.Key != "content").Select(a => $"{a.Key}={a.Value}")) : ""), 12.5, mono: true)),
            ("判断理由", Ui.Text(d.Reason)),
        };
        if (d.SaferAlternative.Length > 0) rows.Add(("可以改为", Ui.Text(d.SaferAlternative)));
        if (d.RequiredAuthorization.Length > 0) rows.Add(("所需授权", Ui.Text(d.RequiredAuthorization)));
        if (r != null)
        {
            if (r.ExitCode != null) rows.Add(("退出码", Ui.Text(r.ExitCode.ToString(), mono: true)));
            if (r.Error.Length > 0) rows.Add(("错误", Ui.Text(r.Error, brush: "RedBrush")));
            if (r.Sandbox is { } s)
                rows.Add(("资源使用", Ui.Text($"耗时 {s.Duration.TotalMilliseconds:0} ms｜CPU {s.CpuTime.TotalMilliseconds:0} ms｜峰值内存 {s.PeakJobMemoryBytes / 1048576.0:0.0} MB｜进程数 {s.TotalProcesses}｜隔离 {s.IsolationApplied}" +
                    (s.TimedOut ? "｜超时" : "") + (s.Cancelled ? "｜已取消" : "") + (s.OutputTruncated ? "｜输出被截断" : ""), 12.5)));
        }
        var body = Ui.Stack(head, Ui.KeyValues(90, rows.ToArray()).M(0, 8, 0, 0));
        if (r != null && r.Output.Length > 0)
        {
            body.Children.Add(Ui.Sub("输出").M(0, 6, 0, 4));
            body.Children.Add(Ui.Mono(r.Output.Length > 20000 ? r.Output[..20000] + "\n…（界面只显示前 20000 个字符）" : r.Output, 220));
        }
        return new Border
        {
            Background = Ui.B("CardAltBrush"), BorderBrush = Ui.B("LineBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 8), Margin = new Thickness(0, 0, 0, 10), Child = body,
        };
    }

    public static string ApprovalText(ApprovalChoice? c) => c switch
    {
        ApprovalChoice.Deny => "拒绝", ApprovalChoice.AllowOnce => "允许本次", ApprovalChoice.AllowForTask => "在当前任务内允许相同范围",
        ApprovalChoice.ReadOnlyOnly => "仅允许只读", ApprovalChoice.CancelTask => "取消整个任务", _ => "—",
    };
}
