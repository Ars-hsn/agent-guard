using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using AgentGuard.Core;
using AgentGuard.Integrations;
using AgentGuard.Runner;

namespace AgentGuard.App.Pages;

public sealed class IntegrationsPage : PageBase
{
    private bool _built;
    private TabControl _tabs = null!;
    private ConnectTab _connect = null!;

    public override void Show_()
    {
        if (!_built)
        {
            _built = true;
            Add(Ui.Banner("Agent Guard 不会读取或修改任何 AI 代理的配置文件。这里只生成供你粘贴或审阅的配置，是否应用由你决定。", "warn", large: true));
            _tabs = new TabControl();
            _connect = new ConnectTab();
            _tabs.Items.Add(new TabItem { Header = "接入 AI 代理（MCP）", Content = new Border { Padding = new Thickness(0, 12, 0, 0), Child = _connect.View } });
            _tabs.Items.Add(new TabItem { Header = "Codex 权限建议", Content = new Border { Padding = new Thickness(0, 12, 0, 0), Child = new ProductTab(true).View } });
            _tabs.Items.Add(new TabItem { Header = "Claude Code 权限建议", Content = new Border { Padding = new Thickness(0, 12, 0, 0), Child = new ProductTab(false).View } });
            Add(_tabs);
        }
        // 每次显示都刷新工作区列表；从工作区页点“接入说明”过来时切到 MCP 页签并选中那个工作区。
        string? preferred = Shell.PreferredWorkspaceId;
        Shell.PreferredWorkspaceId = null;
        if (preferred != null) _tabs.SelectedIndex = 0;
        _connect.Refresh(preferred);
    }

    /// <summary>“接入 AI 代理”页签：为选定的工作区和代理生成 MCP 配置片段。</summary>
    private sealed class ConnectTab
    {
        private readonly ContentControl _status = Slot(), _pickers = Slot(), _guide = Slot();
        private string? _workspaceId;
        private string _productId = "antigravity";
        public StackPanel View { get; } = new();

        public ConnectTab()
        {
            View.Children.Add(Ui.Banner(AgentConnect.Common + " 要让约束有意义，请在代理自己的设置里关掉或收紧它的内置工具。", "info"));
            View.Children.Add(_status);
            View.Children.Add(_pickers);
            View.Children.Add(_guide);
        }

        public void Refresh(string? preferredWorkspaceId)
        {
            var host = Rt.AgentHost;
            string cli = Path.Combine(AppContext.BaseDirectory, "agentguard-cli.exe");
            bool cliExists = File.Exists(cli);
            _status.Content = Ui.Card("接入点", Ui.Stack(
                Ui.Row(Ui.Chip(host.Running ? "正在运行" : "没有运行", host.Running ? "TealBrush" : "AmberBrush"), Ui.Sub(host.Detail)),
                Ui.Sub($"已连接的代理：{host.Sessions.Count} 个。只用本机命名管道，只对当前 Windows 用户开放，不监听任何网络端口。", 12).M(0, 6, 0, 0),
                cliExists ? null : Ui.Banner("这个文件夹里没有 agentguard-cli.exe（开发版的输出目录里通常没有）。下面配置里的路径是发布版中它应在的位置；请从发布版运行 Agent Guard，或把路径改成 agentguard-cli.exe 的实际位置。", "warn").M(0, 8, 0, 0)));

            var workspaces = Rt.Workspaces.All;
            if (workspaces.Count == 0)
            {
                _pickers.Content = Ui.Card("选择工作区", Ui.Stack(
                    Ui.Empty("还没有工作区。先到“工作区”页新建一个，或导入现有文件夹。"),
                    Ui.Btn("前往 工作区", () => Shell.Window?.Navigate("workspaces"), "BtnGhost")));
                _guide.Content = null;
                return;
            }
            if (preferredWorkspaceId != null) _workspaceId = preferredWorkspaceId;
            var ws = workspaces.FirstOrDefault(w => w.Id == _workspaceId) ?? workspaces[0];
            _workspaceId = ws.Id;

            var wsCombo = Ui.Combo(workspaces, w => w.Name + (w.AllowAgentConnections ? "" : "（不允许代理连接）"), ws, 280);
            var productCombo = Ui.Combo(AgentConnect.Products, p => p.Name, AgentConnect.Products.FirstOrDefault(p => p.Id == _productId), 240);
            wsCombo.SelectionChanged += (_, _) => { if (wsCombo.Selected<Workspace>() is { } w) { _workspaceId = w.Id; Refresh(null); } };
            productCombo.SelectionChanged += (_, _) => { var p = productCombo.Selected<(string Id, string Name)>(); if (p.Id != null) { _productId = p.Id; Refresh(null); } };
            _pickers.Content = Ui.Card("选择工作区和代理", Ui.Wrap(Ui.Field("工作区", wsCombo), Ui.Field("AI 代理", productCombo)));

            var guides = AgentConnect.Build(cli, Rt.Home.Root, ws.Id);
            var g = AgentConnect.Find(guides, _productId) ?? guides[0];
            _guide.Content = RenderGuide(ws, g);
        }

        private UIElement RenderGuide(Workspace ws, AgentConnectGuide g)
        {
            var p = new StackPanel();
            if (!ws.AllowAgentConnections)
                p.Children.Add(Ui.Banner($"工作区“{ws.Name}”还没有允许 AI 代理连接。配置粘贴进去后代理能连上，但每次工具调用都会被拒绝。",
                    "warn", Ui.Btn("允许 AI 代理连接…", () => { if (Shell.SetAgentConnections(ws, true)) Refresh(null); }, "BtnPrimary")));

            UIElement Copy(string text, string label) => Ui.Btn(label, () =>
            {
                try { Clipboard.SetText(text); Shell.Toast("已复制到剪贴板"); }
                catch (Exception ex) { Shell.Toast("复制失败：" + ex.Message); }
            }, "BtnGhost");

            var body = Ui.Stack(
                Ui.Row(Ui.Chip("仅生成配置", "AmberBrush"), Ui.Sub("Agent Guard 不会把它写进 " + g.Product + " 的配置文件，需要你自己粘贴。")).M(0, 0, 0, 8),
                Ui.KeyValues(110, ("配置位置", Ui.Text(g.ConfigLocation, 12.5)), ("格式", Ui.Text(g.Format.ToUpperInvariant(), 12.5, mono: true))),
                Ui.Mono(g.Snippet, 300).M(0, 8, 0, 6),
                Copy(g.Snippet, "复制配置"));
            if (g.AlternativeSnippet.Length > 0)
            {
                body.Children.Add(Ui.Sub(g.AlternativeLabel + "：").M(0, 12, 0, 4));
                body.Children.Add(Ui.Mono(g.AlternativeSnippet, 120));
                body.Children.Add(Copy(g.AlternativeSnippet, "复制命令"));
            }
            p.Children.Add(Ui.Card($"把 Agent Guard 接入 {g.Product}", body,
                headerRight: Ui.Btn("保存说明到本地", () =>
                {
                    string path = AgentConnect.Save(Rt.Home, g, ws.Name);
                    Shell.Toast("已保存到 " + Redactor.RedactPath(path));
                }, "BtnGhost")));

            p.Children.Add(Ui.Columns(
                Ui.Card("步骤", ProductTab.Numbered(g.Steps)),
                Ui.Card("收紧代理自带的工具（建议，不是强制）", Bullets(g.BuiltInToolAdvice))));
            p.Children.Add(Ui.Card("没有核实或需要注意的地方", Bullets(g.Caveats, "SubTextBrush")));
            var src = new StackPanel();
            foreach (var u in g.Sources)
            {
                var t = new TextBox { Text = u, IsReadOnly = true, BorderThickness = new Thickness(0), Background = System.Windows.Media.Brushes.Transparent, Foreground = Ui.B("SubTextBrush"), FontFamily = Ui.Font("MonoFont"), FontSize = 12 };
                src.Children.Add(t);
            }
            p.Children.Add(Ui.Card("依据（官方文档）", src, $"依据 {AgentConnect.BasisDate} 读到的文档生成，没有在真实的 {g.Product} 上运行验证过。"));
            return p;
        }

        private static StackPanel Bullets(IReadOnlyList<string> items, string brush = "TextBrush")
        {
            var p = new StackPanel();
            foreach (var i in items) p.Children.Add(Ui.Text("· " + i, 12.5, brush).M(0, 2, 0, 2));
            if (items.Count == 0) p.Children.Add(Ui.Empty("无。"));
            return p;
        }
    }

    protected override void Build() { }

    /// <summary>一个产品的建议页签。两个产品用同一套界面，只是调用的生成器不同。</summary>
    private sealed class ProductTab
    {
        private readonly bool _codex;
        private readonly string _product;
        private readonly ContentControl _result = Slot(), _versions = Slot(), _check = Slot(), _isolated = Slot();
        private IntegrationSuggestion? _suggestion;
        private GeneratedFile? _selectedFile;
        public StackPanel View { get; } = new();

        public ProductTab(bool codex)
        {
            _codex = codex;
            _product = codex ? CodexIntegration.ProductName : ClaudeCodeIntegration.ProductName;
            var profile = Ui.Combo(Rt.Profiles.All, p => p.Name, Rt.Profiles.Find("general-dev"), 240);
            var root = Ui.Input(@"C:\Projects\ExampleWorkspace", 320, "只用来填进生成的样例里，不会被访问");
            var generate = Ui.Btn("生成配置建议", () =>
            {
                var p = profile.Selected<PermissionProfile>();
                if (p == null) { Shell.Toast("没有可用的权限模板"); return; }
                try
                {
                    _suggestion = _codex ? CodexIntegration.Generate(p, Rt.Resources, root.Text.Trim()) : ClaudeCodeIntegration.Generate(p, Rt.Resources, root.Text.Trim());
                    _selectedFile = _suggestion.Files.FirstOrDefault();
                    _check.Content = null; _isolated.Content = null;
                    RenderResult();
                    Shell.Toast($"已为 {_product} 生成配置建议（模板“{p.Name}”）。尚未保存，也没有应用到任何地方。");
                }
                catch (NotImplementedException) { _result.Content = Ui.Banner($"{_product} 的配置建议生成器尚未实现（接口桩）。", "warn"); }
                catch (Exception ex) { Shell.LogError(ex); _result.Content = Ui.Banner("生成失败：" + ex.Message, "error"); }
            }, "BtnPrimary");

            View.Children.Add(Ui.Card($"{_product}：生成配置建议", Ui.Stack(
                Ui.Row(Ui.Chip("仅生成配置建议", "AmberBrush", 12.5), Ui.Chip("尚未接入", "GreyBrush", 12.5),
                    Ui.Sub($"生成的文件只写到 Agent Guard 自己的数据目录。这里没有任何按钮会写入 {(_codex ? @"~\.codex" : @"~\.claude")}。")).M(0, 0, 0, 10),
                Ui.Wrap(Ui.Stack(Ui.Sub("按哪个权限模板生成"), profile), Ui.Stack(Ui.Sub("示例工作区路径（只写进样例）"), root)),
                generate)));
            View.Children.Add(_result);
            View.Children.Add(Ui.Card("版本记录", _versions, "每次“保存建议到本地”都会留下一份带时间戳的副本，便于对照和恢复。"));
            View.Children.Add(Ui.Card($"{_product} 官方机制能做到什么", CapabilityView(Try(() => _codex ? CodexIntegration.Capabilities : ClaudeCodeIntegration.Capabilities) ?? []),
                "依据官方文档整理。标为“不可用”的能力，Agent Guard 不会假装能提供。"));
            RenderVersions();
        }

        private void RenderResult()
        {
            var s = _suggestion!;
            var panel = new StackPanel();

            var head = new StackPanel();
            head.Children.Add(Ui.KeyValues(110, ("依据", Ui.Text(s.BasisNote)), ("对应模板", Ui.Text(Rt.Profiles.Find(s.ProfileId)?.Name ?? s.ProfileId))));
            foreach (var w in s.Warnings) head.Children.Add(Ui.Banner(w, "warn"));
            var save = Ui.Btn("保存建议到本地", () =>
            {
                try
                {
                    string dir = SuggestionStore.Save(Rt.Home, s, Rt.Clock);
                    Rt.Audit.Append(new AuditEvent { Type = AuditTypes.PolicyChange, Result = "ok", ProfileId = s.ProfileId, Enforcement = EnforcementKind.ConfigSuggestion.ToString(), Summary = $"保存了 {_product} 的配置建议（仅本地文件，未应用）" });
                    Shell.Toast("已保存到 " + Redactor.RedactPath(dir));
                    RenderVersions();
                }
                catch (Exception ex) { Shell.Error("保存失败", ex); }
            }, "BtnPrimary");
            var prepare = Ui.Btn("准备隔离测试目录", () =>
            {
                try
                {
                    var plan = IsolatedConfigTest.Prepare(Rt.Home, s);
                    var cmds = Ui.Mono(string.Join("\n", plan.CommandLines), 200);
                    var copy = Ui.Btn("复制命令", () => { try { Clipboard.SetText(string.Join("\r\n", plan.CommandLines)); Shell.Toast("命令已复制到剪贴板"); } catch (Exception ex) { Shell.Toast("复制失败：" + ex.Message); } }, "BtnGhost");
                    var notes = new StackPanel();
                    foreach (var n in plan.Notes) notes.Children.Add(Ui.Text("· " + n, 12.5).M(0, 1, 0, 1));
                    _isolated.Content = Ui.Stack(Ui.Line(),
                        Ui.Text("隔离测试目录已准备好", 13.5, bold: true),
                        Ui.Sub("Agent Guard 只准备了文件，没有也不会运行下面的命令。它们会用到你自己的登录，需要由你本人在 PowerShell 里执行。").M(0, 2, 0, 6),
                        Ui.KeyValues(90, ("目录", Ui.Text(plan.Directory, 12.2, mono: true))),
                        Ui.Sub("命令（由你自己执行）").M(0, 6, 0, 4), cmds,
                        Ui.Row(copy, Ui.Btn("打开目录", () => Shell.OpenFolder(plan.Directory), "BtnGhost")),
                        Ui.Sub("说明").M(0, 4, 0, 2), notes);
                    Shell.Toast("隔离测试目录已准备：" + Redactor.RedactPath(plan.Directory));
                }
                catch (Exception ex) { Shell.LogError(ex); _isolated.Content = Ui.Banner("无法准备隔离测试目录：" + ex.Message, "error"); }
            });
            head.Children.Add(Ui.Wrap(save, prepare, Ui.Btn("打开建议文件夹", () => Shell.OpenFolder(Rt.Home.IntegrationsDir), "BtnGhost")).M(0, 6, 0, 0));
            head.Children.Add(Detach(_isolated));
            panel.Children.Add(Ui.Card("建议概要", head));

            // ---- 生成的文件
            var list = Ui.List(300);
            var viewer = Ui.Mono("", 420, 200);
            var purpose = Ui.Sub("");
            foreach (var f in s.Files)
            {
                var item = new ListBoxItem { Tag = f, Content = Ui.Stack(Ui.Text(f.RelativePath, 12.5, mono: true), Ui.Sub(f.Purpose, 11.5)) };
                list.Items.Add(item);
                if (ReferenceEquals(f, _selectedFile)) list.SelectedItem = item;
            }
            void ShowFile()
            {
                viewer.Text = _selectedFile?.Content ?? "";
                purpose.Text = _selectedFile == null ? "" : $"{_selectedFile.RelativePath}｜{_selectedFile.Purpose}";
            }
            list.SelectionChanged += (_, _) => { if (list.SelectedItem is ListBoxItem { Tag: GeneratedFile f }) { _selectedFile = f; ShowFile(); } };
            ShowFile();
            panel.Children.Add(Ui.Card("生成的文件", Ui.Split(list, Ui.Stack(purpose.M(0, 0, 0, 6), viewer), 330),
                "这些是独立的样例文件，供你审阅。它们还没有写入磁盘（点“保存建议到本地”才会写到数据目录）。"));

            // ---- 差异与兼容性
            var pasted = Ui.Input("", 600);
            pasted.AcceptsReturn = true; pasted.Height = 120; pasted.Width = double.NaN; pasted.HorizontalAlignment = HorizontalAlignment.Stretch;
            pasted.FontFamily = Ui.Font("MonoFont"); pasted.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; pasted.TextWrapping = TextWrapping.NoWrap;
            var diff = Ui.Btn("差异预览", () =>
            {
                if (_selectedFile == null) return;
                string? e = null;
                string? text = Try(() => TextDiff.Unified(pasted.Text, _selectedFile.Content, "当前", "建议"), m => e = m);
                _check.Content = text == null ? Ui.Banner("无法生成差异：" + e, "warn")
                    : Ui.Stack(Ui.Sub($"“当前”是你粘贴的内容，“建议”是左侧选中的 {_selectedFile.RelativePath}。只是预览，没有修改任何文件。").M(0, 6, 0, 4), Ui.Mono(text, 360));
            });
            var compat = Ui.Btn("兼容性检查", () =>
            {
                string? e = null;
                var findings = Try(() => _codex ? CodexIntegration.CheckCompatibility(pasted.Text) : ClaudeCodeIntegration.CheckCompatibility(pasted.Text), m => e = m);
                if (findings == null) { _check.Content = Ui.Banner("无法检查：" + e, "warn"); return; }
                var p = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
                if (findings.Count == 0) p.Children.Add(Ui.Empty("没有发现兼容性问题。"));
                foreach (var f in findings)
                    p.Children.Add(Ui.Row(Ui.Chip(f.Severity switch { "error" => "错误", "warning" => "注意", _ => "提示" }, f.Severity switch { "error" => "RedBrush", "warning" => "AmberBrush", _ => "BlueBrush" }),
                        Ui.Text(f.Message, 12.5)).M(0, 2, 0, 2));
                _check.Content = p;
            });
            panel.Children.Add(Ui.Card("当前配置（可选，自行粘贴）", Ui.Stack(
                Ui.Sub($"Agent Guard 不会自己去读你的 {(_codex ? "config.toml" : "settings.json")}。如果想看差异或做兼容性检查，把当前内容粘贴到下面；粘贴的内容只留在这个文本框里，不会保存。注意不要粘贴含有密钥的段落。").M(0, 0, 0, 6),
                pasted, Ui.Row(diff, compat).M(0, 6, 0, 0), Detach(_check))));

            // ---- 接入向导与恢复
            panel.Children.Add(Ui.Columns(
                Ui.Card("接入向导（由你自己执行）", Numbered(s.ApplySteps)),
                Ui.Card("恢复说明", Numbered(s.RollbackSteps))));
            panel.Children.Add(Ui.Card("这份建议的实际能力覆盖", CapabilityView(s.Coverage),
                "应用这份建议后，由 Codex / Claude Code 自己执行这些机制；Agent Guard 不参与执行，也无法替它们保证效果。"));
            _result.Content = panel;
        }

        private void RenderVersions()
        {
            string? err = null;
            var versions = Try(() => SuggestionStore.Versions(Rt.Home, _product), m => err = m);
            if (versions == null) { _versions.Content = Ui.Empty("无法读取版本记录：" + err); return; }
            if (versions.Count == 0) { _versions.Content = Ui.Empty("还没有保存过建议。"); return; }
            var p = new StackPanel();
            foreach (var v in versions.Take(12))
            {
                var open = Ui.Btn("打开", () => Shell.OpenFolder(v), "BtnGhost");
                open.Margin = new Thickness(10, 0, 0, 4);
                var row = new DockPanel();
                DockPanel.SetDock(open, Dock.Right);
                row.Children.Add(open);
                row.Children.Add(Ui.Text(Redactor.RedactPath(v), 12.2, mono: true));
                p.Children.Add(row);
            }
            _versions.Content = p;
        }

        public static StackPanel Numbered(IReadOnlyList<string> steps)
        {
            var p = new StackPanel();
            for (int i = 0; i < steps.Count; i++)
            {
                var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
                var n = Ui.Text($"{i + 1}.", 12.5, "TealBrush", bold: true).W(26);
                n.VerticalAlignment = VerticalAlignment.Top;
                DockPanel.SetDock(n, Dock.Left);
                row.Children.Add(n);
                var t = new TextBox
                {
                    Text = steps[i], IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0), Background = System.Windows.Media.Brushes.Transparent,
                    Foreground = Ui.B("TextBrush"), FontSize = 12.8, Padding = new Thickness(0), FontFamily = Ui.Font("UiFont"),
                };
                row.Children.Add(t);
                p.Children.Add(row);
            }
            if (steps.Count == 0) p.Children.Add(Ui.Empty("没有步骤。"));
            return p;
        }

        private static UIElement CapabilityView(IReadOnlyList<CapabilityRow> rows)
        {
            if (rows.Count == 0) return Ui.Empty("没有可显示的能力说明。");
            var g = new Grid();
            double[] widths = [230, 90, 1, 1, 150];
            for (int c = 0; c < widths.Length; c++)
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = widths[c] == 1 ? new GridLength(1, GridUnitType.Star) : new GridLength(widths[c]) });
            void Cell(UIElement e, int r, int c)
            {
                var b = new Border { Padding = new Thickness(8, 6, 8, 6), BorderBrush = Ui.B("LineBrush"), BorderThickness = new Thickness(0, 0, 0, 1), Child = e };
                Grid.SetRow(b, r); Grid.SetColumn(b, c); g.Children.Add(b);
            }
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            string[] headers = ["能力", "状态", "机制", "限制", "官方文档"];
            for (int c = 0; c < headers.Length; c++) Cell(Ui.Text(headers[c], 12, "SubTextBrush", bold: true), 0, c);
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Cell(Ui.Text(row.Capability, 12.5, bold: true), i + 1, 0);
                Cell(Ui.Chip(row.Status, row.Status switch { "可用" => "TealBrush", "部分可用" => "BlueBrush", _ => "AmberBrush" }), i + 1, 1);
                Cell(Ui.Text(row.Mechanism, 12.5), i + 1, 2);
                Cell(Ui.Text(row.Limitation, 12.5, "SubTextBrush"), i + 1, 3);
                UIElement link;
                if (Uri.TryCreate(row.SourceUrl, UriKind.Absolute, out var u) && u.Scheme is "https" or "http")
                {
                    var tb = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, FontFamily = Ui.Font("UiFont") };
                    var h = new Hyperlink(new Run(u.Host + "…")) { Foreground = Ui.B("BlueBrush"), ToolTip = row.SourceUrl };
                    string url = row.SourceUrl;
                    h.Click += (_, _) => Shell.OpenUrl(url);
                    tb.Inlines.Add(h);
                    link = tb;
                }
                else link = Ui.Sub(string.IsNullOrEmpty(row.SourceUrl) ? "—" : row.SourceUrl, 12);
                Cell(link, i + 1, 4);
            }
            return g;
        }
    }
}
