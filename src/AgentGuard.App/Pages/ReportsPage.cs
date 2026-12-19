using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using AgentGuard.Core;

namespace AgentGuard.App.Pages;

public sealed class ReportsPage : PageBase
{
    private UIElement? _last;

    protected override void Build()
    {
        var audit = Ui.Btn("生成脱敏审计报告", () =>
        {
            var events = Rt.Audit.Query(max: 20000);
            var verification = Rt.Audit.Verify();
            string text = AuditReport.Build(events, verification, Coverage.Build(Rt.Isolation.AppContainerAvailable), Rt.Clock);
            Directory.CreateDirectory(Rt.Home.ExportsDir);
            string file = Path.Combine(Rt.Home.ExportsDir, $"audit-report-{DateTime.Now:yyyyMMdd-HHmmss}.md");
            File.WriteAllText(file, text, new UTF8Encoding(false));
            _last = Ui.Stack(
                Ui.Banner($"已生成：{Redactor.RedactPath(file)}（{events.Count} 条记录，完整性校验{(verification.Ok ? "通过" : $"发现 {verification.Issues.Count} 个问题")}）", verification.Ok ? "sim" : "warn"),
                Ui.Mono(text, 420));
            Shell.Toast("脱敏审计报告已生成");
            Rebuild();
        }, "BtnPrimary");

        var sentinel = Ui.Btn("导出 Sentinel 事件", () =>
        {
            Directory.CreateDirectory(Rt.Home.ExportsDir);
            string file = Path.Combine(Rt.Home.ExportsDir, $"sentinel-events-{DateTime.Now:yyyyMMdd-HHmmss}.jsonl");
            var manifest = SentinelExporter.Export(Rt.Audit.Query(max: 20000), file, Rt.Clock);
            var problems = SentinelExporter.Validate(file);
            var p = new StackPanel();
            p.Children.Add(Ui.Banner($"已导出：{Redactor.RedactPath(file)}", "sim"));
            p.Children.Add(Ui.KeyValues(130,
                ("格式", Ui.Text(manifest.Schema, mono: true)),
                ("事件数", Ui.Text(manifest.Count.ToString())),
                ("SHA-256", Ui.Text(manifest.Sha256, 12, mono: true)),
                ("导出时间", Ui.Text(Shell.Local(manifest.ExportedAt))),
                ("说明", Ui.Text(manifest.Note)),
                ("格式校验", Ui.Row(Ui.Chip(problems.Count == 0 ? "符合 1.0 规范" : $"发现 {problems.Count} 个问题", problems.Count == 0 ? "TealBrush" : "RedBrush")))));
            foreach (var x in problems.Take(20)) p.Children.Add(Ui.Text("· " + x, 12.5, "RedBrush"));
            _last = p;
            Shell.Toast($"已导出 {manifest.Count} 个 Sentinel 事件");
            Rebuild();
        });

        Add(Ui.Card("生成与导出", Ui.Stack(
            Ui.Text("两种导出都只写到 Agent Guard 数据目录的 exports 文件夹，由你决定是否交给别的软件。不开放任何网络接口。"),
            Ui.Sub("导出内容不含提示词、命令输出、文件内容、环境变量和任何凭据。Sentinel 事件只包含八类：高影响操作的批准或拒绝、策略变更、新增工作区、受控任务失败、临时授权到期、防御规则异常、保护状态变化、安全测试结果。").M(0, 4, 0, 10),
            Ui.Wrap(audit, sentinel, Ui.Btn("打开导出文件夹", () => Shell.OpenFolder(Rt.Home.ExportsDir), "BtnGhost")))));

        if (_last != null) Add(Ui.Card("最近一次导出", Detach((FrameworkElement)_last)));

        // ---- 已导出的文件
        var files = Directory.Exists(Rt.Home.ExportsDir)
            ? new DirectoryInfo(Rt.Home.ExportsDir).EnumerateFiles().OrderByDescending(f => f.LastWriteTime).Take(60).ToList()
            : [];
        var list = new StackPanel();
        if (files.Count == 0) list.Children.Add(Ui.Empty("还没有导出过文件。"));
        foreach (var f in files)
        {
            string path = f.FullName;
            var view = Ui.Btn("查看", () =>
            {
                var info = new FileInfo(path);
                if (!info.Exists) { Shell.Toast("文件已不存在"); return; }
                if (info.Length > 2 * 1024 * 1024) { Shell.Toast("文件超过 2 MB，请在文件夹中打开"); return; }
                Dialogs.ShowText(info.Name, File.ReadAllText(path), "这是 Agent Guard 自己导出的脱敏文件。");
            }, "BtnGhost");
            var open = Ui.Btn("打开所在文件夹", () => Shell.OpenFolder(Rt.Home.ExportsDir), "BtnGhost");
            var buttons = Ui.Row(view, open);
            buttons.Margin = new Thickness(10, 0, 0, 0);
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };
            DockPanel.SetDock(buttons, Dock.Right);
            row.Children.Add(buttons);
            row.Children.Add(Ui.Row(
                Ui.Chip(Kind(f.Name), "GreyBrush"), Ui.Text(f.Name, 12.5, mono: true).M(0, 0, 12, 0),
                Ui.Sub($"{f.LastWriteTime:MM-dd HH:mm:ss}｜{f.Length / 1024.0:0.#} KB")));
            list.Children.Add(row);
        }
        Add(Ui.Card("已导出的文件", list));
    }

    private static string Kind(string name) =>
        name.StartsWith("audit-report") ? "审计报告" : name.EndsWith(".manifest.json") ? "Sentinel 清单" : name.StartsWith("sentinel-events") ? "Sentinel 事件"
        : name.StartsWith("lab") ? "实验室报告" : "其他";
}
