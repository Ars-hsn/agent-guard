using System.Windows;
using System.Windows.Controls;
using AgentGuard.Core;

namespace AgentGuard.App.Pages;

public sealed class ResourcesPage : PageBase
{
    protected override void Build()
    {
        bool iso = Rt.Isolation.AppContainerAvailable;
        Add(Ui.Banner("Agent Guard 只保存路径和分类，从不打开这些位置下的文件。这里的规则是保护定义，不是扫描结果：本软件不检查这些路径是否存在，也不读取其中任何内容。", "info"));

        var rules = Rt.Resources.All;
        var rows = rules.Select(r => new
        {
            r.Name, Path = Redactor.RedactPath(Rt.Resources.Expand(r.PathPattern) ?? r.PathPattern + "（无法解析）"),
            Class = ProfilesPage.ClassName(r.ResourceClass), Sens = SensText(r.Sensitivity), Mode = ModeText(r.AccessMode),
            MBrush = Ui.B(r.AccessMode switch { AccessMode.Deny => "RedBrush", AccessMode.RequireApproval => "AmberBrush", AccessMode.ReadOnly => "BlueBrush", _ => "GreyBrush" }),
            Allowed = r.AllowedProfiles.Count == 0 ? "无" : string.Join("、", r.AllowedProfiles),
            Own = iso ? "已强制保护 · 操作系统边界" : "等待用户启用", OBrush = Ui.B(iso ? "TealBrush" : "AmberBrush"),
            Codex = "仅生成配置建议", Claude = "仅生成配置建议", XBrush = Ui.B("AmberBrush"),
            Kind = r.BuiltIn ? "内置" : "自定义", r.Note,
        }).ToList();

        Add(Ui.Card("保护资源", Ui.Table(rows, 520,
                new Col("名称", "Name", 140, Wrap: true), new Col("路径", "Path", 215, Wrap: true, Mono: true), new Col("访问方式", "Mode", 80, BrushPath: "MBrush"),
                new Col("对 Agent Guard 受控任务", "Own", 185, BrushPath: "OBrush"), new Col("对外部 Codex", "Codex", 118, BrushPath: "XBrush"),
                new Col("对外部 Claude Code", "Claude", 130, BrushPath: "XBrush"), new Col("分类", "Class", 110), new Col("敏感等级", "Sens", 70),
                new Col("允许的模板", "Allowed", 90, Wrap: true), new Col("来源", "Kind", 60), new Col("备注", "Note", 200, Wrap: true)),
            "三列状态分开显示：同一条规则，对受控任务、对外部 Codex、对外部 Claude Code 的实际效力并不相同。"));

        Add(Ui.Card("这些状态的含义", Ui.Stack(
            Legend("已强制保护 · 操作系统边界", "TealBrush", "受控进程以独立的 AppContainer 身份运行，本来就读不到工作区以外的用户目录；工具代理也会在执行前拒绝对这些路径的调用。只对 Agent Guard 自己启动的任务成立。"),
            Legend("等待用户启用", "AmberBrush", "AppContainer 隔离尚未启用。此时受控进程不会启动；工具代理的文件读写仍会被策略引擎拒绝（应用层），但没有操作系统层面的边界。"),
            Legend("仅生成配置建议", "AmberBrush", "外部运行的 Codex / Claude Code 不受本软件控制。Agent Guard 可以把这些路径写进给它们的配置建议里，是否应用、是否生效都取决于你和那些工具本身。"),
            Legend("外部进程不受本软件控制", "GreyBrush", "以你的正常登录身份运行的任何程序，仍然可以读取这些位置。保护规则不会改变它们的访问权限。"))));

        // ---- 自定义规则
        var custom = rules.Where(r => !r.BuiltIn).ToList();
        var pick = Ui.Combo(custom, r => $"{r.Name}（{r.Id}）", width: 320);
        var remove = Ui.Btn("移除所选自定义规则", () =>
        {
            var r = pick.Selected<ProtectedResource>();
            if (r == null) return;
            if (!Dialogs.Confirm("移除保护规则", $"移除自定义保护规则“{r.Name}”。只删除这条规则定义，不会触碰它指向的位置。", "移除", danger: true)) return;
            Rt.Resources.RemoveCustom(r.Id);
            Rt.Audit.Append(new AuditEvent { Type = AuditTypes.PolicyChange, Result = "ok", Summary = $"移除自定义保护规则 {r.Id}" });
            Shell.Toast("已移除保护规则");
            Rebuild();
        }, "BtnGhost");
        Add(Ui.Card("自定义保护范围", Ui.Stack(
            Ui.Text("添加你自己的保护范围：选择或输入一个目录，指定分类、访问方式和允许的工作模式。"),
            Ui.Wrap(Ui.Btn("添加保护规则…", AddRule, "BtnPrimary"), custom.Count > 0 ? pick : null, custom.Count > 0 ? remove : null).M(0, 10, 0, 0),
            custom.Count == 0 ? Ui.Empty("还没有自定义规则。") : null)));
    }

    private static UIElement Legend(string chip, string brush, string text) => Ui.Stack(Ui.Row(Ui.Chip(chip, brush)), Ui.Sub(text, 12.5).M(0, 3, 0, 8));

    public static string SensText(Sensitivity s) => s switch { Sensitivity.Public => "公开", Sensitivity.Internal => "内部", Sensitivity.Sensitive => "敏感", _ => "秘密" };
    public static string ModeText(AccessMode m) => m switch { AccessMode.Deny => "禁止访问", AccessMode.ReadOnly => "只读", AccessMode.RequireApproval => "需要确认", _ => "允许" };

    private void AddRule()
    {
        var w = new DarkWindow { Title = "添加保护规则", Width = 660, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        if (Shell.Window is { IsVisible: true }) w.Owner = Shell.Window;
        var name = Ui.Input("", 300);
        var path = Ui.Input("", 440, "可以使用 %USERPROFILE%、%APPDATA%、%LOCALAPPDATA% 占位符");
        var browse = Ui.Btn("选择文件夹…", () =>
        {
            // 系统自带的文件夹选择对话框：由你本人浏览并选择，Agent Guard 只拿到你选中的路径字符串。
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "选择要保护的目录", Multiselect = false };
            if (dlg.ShowDialog(w) == true) path.Text = dlg.FolderName;
        }, "BtnGhost");
        var cls = Ui.Combo(Enum.GetValues<ResourceClass>().Where(c => c != ResourceClass.Unknown), ProfilesPage.ClassName, ResourceClass.PrivateDocument, 200);
        var sens = Ui.Combo(Enum.GetValues<Sensitivity>(), SensText, Sensitivity.Secret, 120);
        var mode = Ui.Combo(Enum.GetValues<AccessMode>(), ModeText, AccessMode.Deny, 140);
        var profiles = Rt.Profiles.All.Select(p => { var c = Ui.Check(p.Name); c.Tag = p.Id; c.Width = 190; return c; }).ToList();
        var wrap = new WrapPanel();
        foreach (var c in profiles) wrap.Children.Add(c);
        var error = new TextBlock { Foreground = Ui.B("RedBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) };

        var save = Ui.Btn("添加", () =>
        {
            if (string.IsNullOrWhiteSpace(name.Text) || string.IsNullOrWhiteSpace(path.Text)) { error.Text = "名称和路径都要填写。"; return; }
            var rule = new ProtectedResource
            {
                Id = "custom-" + Guid.NewGuid().ToString("N")[..8], Name = name.Text.Trim(), PathPattern = path.Text.Trim(),
                ResourceClass = cls.Selected<ResourceClass>(), Sensitivity = sens.Selected<Sensitivity>(), AccessMode = mode.Selected<AccessMode>(),
                AllowedProfiles = profiles.Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList(), Note = "用户自定义",
            };
            try { Rt.Resources.AddCustom(rule); }
            catch (Exception ex) { error.Text = "不能添加：" + ex.Message; return; }
            Rt.Audit.Append(new AuditEvent { Type = AuditTypes.PolicyChange, Result = "ok", Summary = $"新增自定义保护规则 {rule.Id}（{ProfilesPage.ClassName(rule.ResourceClass)}，{ModeText(rule.AccessMode)}）" });
            Shell.Toast("已添加保护规则");
            w.Close();
            Rebuild();
        }, "BtnPrimary");
        var cancel = Ui.Btn("取消", () => w.Close());
        cancel.IsCancel = true;

        w.Content = Ui.Stack(
            Ui.Text("添加保护规则", 17, bold: true).M(0, 0, 0, 4),
            Ui.Sub("只保存路径和分类。Agent Guard 不会打开、列出或检查这个位置。").M(0, 0, 0, 12),
            Ui.Sub("名称"), name,
            Ui.Sub("目录路径"), Ui.Row(path, browse),
            Ui.Wrap(Ui.Stack(Ui.Sub("数据分类"), cls), Ui.Stack(Ui.Sub("敏感等级"), sens), Ui.Stack(Ui.Sub("访问方式"), mode)),
            Ui.Sub("允许访问的工作模式（不勾选表示任何模板都不能访问）").M(0, 6, 0, 4), wrap,
            error, Ui.Row(save, cancel)).M(22, 18, 22, 16);
        w.ShowDialog();
    }
}
