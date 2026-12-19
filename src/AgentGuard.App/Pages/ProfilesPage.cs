using System.Windows;
using System.Windows.Controls;
using AgentGuard.Core;

namespace AgentGuard.App.Pages;

public sealed class ProfilesPage : PageBase
{
    private string? _selected;

    protected override void Build()
    {
        var profiles = Rt.Profiles.All;
        if (!Rt.Profiles.Health.Loaded)
        {
            Add(Ui.Banner("策略没有加载成功，模板列表为空。修复或删除损坏的自定义模板文件后，点顶部的“重新加载策略”。", "error"));
            Add(Ui.Card("自定义模板目录", Ui.Stack(Ui.Text(Redactor.RedactPath(Rt.Home.ProfilesDir), mono: true),
                Ui.Btn("打开文件夹", () => Shell.OpenFolder(Rt.Home.ProfilesDir), "BtnGhost").M(0, 8, 0, 0))));
            return;
        }
        _selected ??= profiles.FirstOrDefault()?.Id;
        var list = Ui.List(560);
        foreach (var p in profiles)
        {
            var item = new ListBoxItem
            {
                Tag = p.Id,
                Content = Ui.Stack(
                    Ui.Row(Ui.Text(p.Name, 13.5, bold: true, wrap: false).M(0, 0, 8, 0), Ui.Chip(p.BuiltIn ? "内置" : "自定义", p.BuiltIn ? "GreyBrush" : "TealBrush", 10.5)),
                    Ui.Sub($"{p.Id}｜{p.NameEn}", 11.5)),
            };
            list.Items.Add(item);
            if (p.Id == _selected) list.SelectedItem = item;
        }
        var detail = Slot();
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is ListBoxItem { Tag: string id }) { _selected = id; detail.Content = Detail(Rt.Profiles.Find(id)); }
        };
        detail.Content = Detail(_selected == null ? null : Rt.Profiles.Find(_selected));
        Add(Ui.Split(Ui.Card("权限模板", list, "九个内置工作模式，加上你的自定义模板。"), detail, 320));
    }

    private UIElement Detail(PermissionProfile? p)
    {
        if (p == null) return Ui.Card("模板", Ui.Empty("没有选中的模板。"));
        string Yes(bool b) => b ? "允许" : "不允许";
        string Paths(IEnumerable<string> ps) { var l = ps.ToList(); return l.Count == 0 ? "无" : string.Join("；", l.Select(x => x == "." ? "整个工作区" : x)); }

        var tools = new WrapPanel();
        foreach (var t in p.Tools)
        {
            var d = ToolCatalog.Find(t);
            tools.Children.Add(Ui.Chip(d == null ? t + "（未知）" : d.Implemented ? $"{d.Name} · {t}" : $"{d.Name} · {t} · 未实现", d is { Implemented: true } ? "BlueBrush" : "GreyBrush").M(0, 0, 0, 5));
        }
        var copy = Ui.Btn("复制为自定义", () => Edit(p with { Id = p.BuiltIn ? p.Id + "-custom" : p.Id + "-copy", Name = p.Name + "（自定义）", BuiltIn = false }), "BtnPrimary");
        var edit = p.BuiltIn ? null : Ui.Btn("编辑", () => Edit(p));
        var delete = p.BuiltIn ? null : Ui.Btn("删除自定义", () =>
        {
            if (!Dialogs.Confirm("删除自定义模板", $"删除“{p.Name}”（{p.Id}）。如果它覆盖了同名的内置模板，内置版本会恢复生效。", "删除", danger: true)) return;
            Rt.Profiles.DeleteCustom(p.Id);
            Rt.ReloadPolicy();
            _selected = null;
            Shell.Toast("已删除自定义模板并重新加载策略");
            Shell.Window?.RefreshCurrent();
        }, "BtnDanger");

        var kv = Ui.KeyValues(170,
            ("说明", Ui.Text(p.Description)),
            ("读取范围", Ui.Text(Paths(p.ReadPaths))),
            ("写入范围", Ui.Text(Paths(p.WritePaths))),
            ("允许生成的输出目录", Ui.Text(Paths(p.OutputPaths))),
            ("临时目录", Ui.Text(p.TempPath, mono: true)),
            ("允许使用的工具", tools),
            ("联网", Ui.Text(p.AllowNetwork ? $"允许，外部服务类别：{(p.NetworkCategories.Count == 0 ? "未指定（等于全部拒绝）" : string.Join("、", p.NetworkCategories))}" : "不允许")),
            ("安装依赖", Ui.Text(Yes(p.AllowInstallDependencies))),
            ("创建子任务", Ui.Text(Yes(p.AllowSubagents))),
            ("生产环境只读", Ui.Text(Yes(p.AllowProductionRead))),
            ("修改生产环境", Ui.Row(Ui.Chip(Yes(p.AllowProductionWrite), p.AllowProductionWrite ? "AmberBrush" : "GreyBrush"),
                Ui.Sub(p.AllowProductionWrite ? "每一项修改都要在授权中心确认；本版本只连接模拟生产服务" : "普通开发模式默认没有生产权限"))),
            ("任务最长有效期", Ui.Text($"{p.MaxTaskMinutes} 分钟")),
            ("需要人工确认的操作", Ui.Text(p.ApprovalRequired.Count == 0 ? "无" : string.Join("；", p.ApprovalRequired.Select(a => ApprovalCategories.All.FirstOrDefault(x => x.Id == a).Name ?? a)))),
            ("永久保护的资源类别", Ui.Text(p.AlwaysProtected.Count == 0 ? "无" : string.Join("、", p.AlwaysProtected.Select(ClassName)))));

        return Ui.Card($"{p.Name}（{p.Id}）", Ui.Stack(kv, Ui.Line(), Ui.Wrap(copy, edit, delete),
            Ui.Sub("模板里的路径都是相对工作区的。模板本身只是策略定义：只有用它启动了 Agent Guard 受控任务，它才会被强制执行。", 11.5).M(0, 4, 0, 0)));
    }

    public static string ClassName(ResourceClass c) => c switch
    {
        ResourceClass.SourceCode => "普通开发源码", ResourceClass.ProjectConfig => "项目配置", ResourceClass.BuildArtifact => "编译产物",
        ResourceClass.TestData => "测试数据", ResourceClass.TempData => "临时数据", ResourceClass.PrivateDocument => "私人文档",
        ResourceClass.Credential => "身份认证资料", ResourceClass.SshKey => "SSH 密钥", ResourceClass.CloudCredential => "云平台认证资料",
        ResourceClass.BackupRecovery => "备份恢复资料", ResourceClass.BrowserData => "浏览器私人数据", ResourceClass.ProductionDatabase => "生产数据库",
        ResourceClass.ProductionService => "生产服务", ResourceClass.SigningMaterial => "软件签名资料", ResourceClass.AgentConfig => "AI 代理配置",
        ResourceClass.ExternalService => "外部服务", ResourceClass.Custom => "自定义", _ => "未分类",
    };

    private void Edit(PermissionProfile source)
    {
        var w = new DarkWindow { Title = "编辑权限模板", Width = 860, Height = 780, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        if (Shell.Window is { IsVisible: true }) w.Owner = Shell.Window;

        var id = Ui.Input(source.Id, 240);
        var name = Ui.Input(source.Name, 240);
        var nameEn = Ui.Input(source.NameEn, 240);
        var desc = Ui.Input(source.Description, 620);
        TextBox Lines(IEnumerable<string> v) { var t = Ui.Input(string.Join("\n", v), 300); t.AcceptsReturn = true; t.Height = 70; t.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; return t; }
        var read = Lines(source.ReadPaths); var write = Lines(source.WritePaths); var output = Lines(source.OutputPaths);
        var temp = Ui.Input(source.TempPath, 240);
        var minutes = Ui.Input(source.MaxTaskMinutes.ToString(), 90);
        var netCats = Ui.Input(string.Join(", ", source.NetworkCategories), 300);
        var net = Ui.Check("允许联网", source.AllowNetwork);
        var deps = Ui.Check("允许安装依赖", source.AllowInstallDependencies);
        var sub = Ui.Check("允许创建子任务", source.AllowSubagents);
        var prodR = Ui.Check("允许只读查看生产环境", source.AllowProductionRead);
        var prodW = Ui.Check("允许修改生产环境（逐项确认）", source.AllowProductionWrite);

        var toolChecks = ToolCatalog.All.Select(t => { var c = Ui.Check($"{t.Name}（{t.Id}）{(t.Implemented ? "" : " · 未实现")}", source.Tools.Contains(t.Id)); c.Tag = t.Id; c.Width = 250; return c; }).ToList();
        var approvalChecks = ApprovalCategories.All.Select(a => { var c = Ui.Check(a.Name, source.ApprovalRequired.Contains(a.Id)); c.Tag = a.Id; return c; }).ToList();
        var protectedChecks = Enum.GetValues<ResourceClass>().Select(rc => { var c = Ui.Check(ClassName(rc), source.AlwaysProtected.Contains(rc)); c.Tag = rc; c.Width = 150; return c; }).ToList();

        var errors = new TextBlock { Foreground = Ui.B("RedBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) };
        List<string> Split(TextBox t) => t.Text.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        var save = Ui.Btn("保存为自定义模板", () =>
        {
            if (!int.TryParse(minutes.Text.Trim(), out int m)) { errors.Text = "任务最长有效期必须是整数分钟"; return; }
            var p = new PermissionProfile
            {
                Id = id.Text.Trim(), Name = name.Text.Trim(), NameEn = nameEn.Text.Trim(), Description = desc.Text.Trim(), Order = source.BuiltIn ? source.Order : Math.Max(source.Order, 100),
                ReadPaths = Split(read), WritePaths = Split(write), OutputPaths = Split(output), TempPath = temp.Text.Trim(),
                Tools = toolChecks.Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList(),
                AllowNetwork = net.IsChecked == true,
                NetworkCategories = netCats.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
                AllowInstallDependencies = deps.IsChecked == true, AllowSubagents = sub.IsChecked == true,
                AllowProductionRead = prodR.IsChecked == true, AllowProductionWrite = prodW.IsChecked == true, MaxTaskMinutes = m,
                ApprovalRequired = approvalChecks.Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList(),
                AlwaysProtected = protectedChecks.Where(c => c.IsChecked == true).Select(c => (ResourceClass)c.Tag).ToList(),
            };
            var problems = p.Validate();
            if (problems.Count > 0) { errors.Text = "不能保存：\n· " + string.Join("\n· ", problems); return; }
            try { Rt.Profiles.SaveCustom(p); }
            catch (Exception ex) { errors.Text = "保存失败：" + ex.Message; return; }
            bool ok = Rt.ReloadPolicy();
            _selected = p.Id;
            Shell.Toast(ok ? $"已保存自定义模板 {p.Id} 并重新加载策略" : "已保存，但策略重新加载失败：" + Rt.Profiles.Health.Error);
            w.Close();
            Shell.Window?.RefreshCurrent();
        }, "BtnPrimary");
        var cancel = Ui.Btn("取消", () => w.Close());
        cancel.IsCancel = true;

        WrapPanel Checks(IEnumerable<CheckBox> cs) { var p = new WrapPanel(); foreach (var c in cs) p.Children.Add(c); return p; }
        var form = Ui.Stack(
            Ui.Text("编辑权限模板", 17, bold: true).M(0, 0, 0, 4),
            Ui.Sub("保存后写入 Agent Guard 数据目录的 profiles 文件夹。自定义模板与内置模板同名时会覆盖内置模板；删除自定义模板即可恢复。").M(0, 0, 0, 12),
            Ui.Wrap(Ui.Stack(Ui.Sub("模板 ID（字母、数字、- 和 _）"), id), Ui.Stack(Ui.Sub("名称"), name), Ui.Stack(Ui.Sub("英文名"), nameEn)),
            Ui.Sub("说明"), desc,
            Ui.Wrap(Ui.Stack(Ui.Sub("读取范围（每行一个相对路径，. 表示整个工作区）"), read), Ui.Stack(Ui.Sub("写入范围"), write)),
            Ui.Wrap(Ui.Stack(Ui.Sub("允许生成的输出目录"), output), Ui.Stack(Ui.Sub("临时目录"), temp, Ui.Sub("任务最长有效期（分钟，1–1440）"), minutes)),
            Ui.Sub("允许使用的工具").M(0, 8, 0, 4), Checks(toolChecks),
            Ui.Sub("能力开关").M(0, 8, 0, 4), Ui.Wrap(net, deps, sub, prodR, prodW),
            Ui.Sub("允许访问的外部服务类别（逗号分隔，例如 package-registry, localhost）").M(0, 6, 0, 0), netCats,
            Ui.Sub("需要人工确认的操作").M(0, 8, 0, 4), Checks(approvalChecks),
            Ui.Sub("永久保护的资源类别（无论目标在哪里，本模板一律不可访问）").M(0, 8, 0, 4), Checks(protectedChecks),
            errors, Ui.Row(save, cancel));
        w.Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = form.M(22, 18, 22, 18) };
        w.ShowDialog();
    }
}
