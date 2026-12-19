using System.IO;
using System.Windows;
using System.Windows.Controls;
using AgentGuard.Core;

namespace AgentGuard.App.Pages;

public sealed class SettingsPage : PageBase
{
    protected override void Build()
    {
        var settings = Rt.Settings;
        bool iso = Rt.Isolation.AppContainerAvailable;

        // ---- 隔离环境
        var enable = Ui.BtnAsync("启用 AppContainer 隔离", async () =>
        {
            if (!Dialogs.Confirm("启用 AppContainer 隔离",
                    "将调用 Windows 的 CreateAppContainerProfile，在当前用户下注册 Agent Guard 的容器配置文件，不需要管理员权限，可随时在此移除。\n\n" +
                    "启用后，受控任务的进程以独立的低权限容器身份运行：只能访问任务范围内已授予的目录，默认不能联网。Agent Guard 只会修改自己数据目录下测试工作区的访问权限。\n\n" +
                    "这不会影响你正在使用的 Codex、Claude Code 或其他任何程序。", "启用")) return;
            bool ok = await Task.Run(() => Rt.EnableIsolation());
            Shell.Toast(ok ? "AppContainer 隔离已启用，自检通过" : "启用失败：" + Rt.Isolation.Detail);
            Rebuild(); Shell.Window?.RefreshHeader();
        }, "BtnPrimary");
        var selfTest = Ui.BtnAsync("重新自检", async () =>
        {
            if (!Rt.Isolation.EnabledByUser) { Shell.Toast("隔离尚未启用。自检会注册容器配置文件，请先点“启用 AppContainer 隔离”。"); return; }
            bool ok = await Task.Run(() => Rt.Isolation.RunSelfTest());
            Rt.Audit.Append(new AuditEvent
            {
                Type = AuditTypes.ProtectionState, Result = ok ? "os-boundary-available" : "os-boundary-unavailable", Summary = "用户重新自检：" + Rt.Isolation.Detail,
                Enforcement = (ok ? EnforcementKind.OsBoundary : EnforcementKind.NotEnforced).ToString(),
            });
            Shell.Toast(ok ? "自检通过" : "自检失败：" + Rt.Isolation.Detail);
            Rebuild(); Shell.Window?.RefreshHeader();
        });
        var remove = Ui.Btn("移除隔离配置", () =>
        {
            if (!Dialogs.Confirm("移除隔离配置", "删除 Agent Guard 注册过的全部容器配置文件，并收回它在测试工作区上授予的访问项。之后受控进程不会再启动，直到重新启用。", "移除", danger: true)) return;
            int n = Rt.RemoveIsolation();
            Shell.Toast($"已移除 {n} 个容器配置文件");
            Rebuild(); Shell.Window?.RefreshHeader();
        }, "BtnDanger");
        var containers = Rt.Isolation.RegisteredProfiles.Order().ToList();
        Add(Ui.Card("隔离环境", Ui.Stack(
            Ui.Row(Ui.Chip(iso ? Loc.T("st.isolation.on") + " · " + Loc.T("enf.os") : Loc.T("st.isolation.off"), iso ? "TealBrush" : "AmberBrush", 13), Ui.Sub(Rt.Isolation.Detail)).M(0, 0, 0, 8),
            Ui.Text(iso
                ? "受控进程在 Windows AppContainer 内运行，另由 Job Object 限制进程数、内存、超时，并禁止读写剪贴板。"
                : "未启用时，编译、测试、脚本和通用命令都不会启动；Agent Guard 不会降级为“以你的身份无隔离运行”。"),
            Ui.Wrap(Rt.Isolation.EnabledByUser ? null : enable, selfTest, remove).M(0, 10, 0, 0),
            Ui.Sub($"已注册的容器配置文件（{containers.Count}）").M(0, 8, 0, 2),
            containers.Count == 0 ? Ui.Empty("无") : Ui.Text(string.Join("\n", containers), 12, mono: true),
            Ui.Sub("仍需管理员权限、因此本版本没有做的事：独立的低权限 Windows 用户、防火墙规则、系统服务。见 docs 里的后续计划。", 11.5).M(0, 8, 0, 0))));

        // ---- 常规
        var lang = Ui.Combo(Loc.Languages, l => l.Name, Loc.Languages.FirstOrDefault(l => l.Code == settings.Language), 160);
        var retention = Ui.Input(settings.AuditRetentionDays.ToString(), 120);
        var grant = Ui.Input(settings.DefaultGrantMinutes.ToString(), 120);
        var save = Ui.Btn("保存设置", () =>
        {
            if (!int.TryParse(retention.Text.Trim(), out int days) || days is < 1 or > 3650) { Shell.Toast("审计保留天数必须是 1–3650 的整数"); return; }
            if (!int.TryParse(grant.Text.Trim(), out int mins) || mins is < 1 or > 240) { Shell.Toast("默认授权有效时间必须是 1–240 分钟"); return; }
            string code = lang.Selected<(string Code, string Name)>().Code ?? "zh-CN";
            bool langChanged = code != settings.Language;
            Rt.UpdateSettings(Rt.Settings with { Language = code, AuditRetentionDays = days, DefaultGrantMinutes = mins });
            Shell.Toast(langChanged ? "设置已保存。界面语言在重新启动 Agent Guard 后生效。" : "设置已保存");
            Rebuild();
        }, "BtnPrimary");
        Add(Ui.Card("常规", Ui.Stack(
            Ui.Wrap(
                Ui.Field("界面语言（重启后生效）", lang),
                Ui.Field("审计日志保留天数", retention),
                Ui.Field("授权默认有效时间（分钟）", grant)),
            Ui.Sub("英语和日语目前覆盖导航、页面标题和状态词，其余内容仍显示中文。", 11.5).M(0, 0, 0, 8), save)));

        // ---- 配置备份
        var backups = ConfigBackup.List(Rt.Home);
        var pick = Ui.Combo(backups, b => Path.GetFileName(b), width: 260);
        var create = Ui.Btn("立即备份配置", () =>
        {
            string dir = ConfigBackup.Create(Rt.Home, Rt.Clock);
            Shell.Toast("已备份到 " + Redactor.RedactPath(dir));
            Rebuild();
        });
        var restore = Ui.Btn("从所选备份恢复", () =>
        {
            string? b = pick.Selected<string>();
            if (b == null) return;
            if (!Dialogs.Confirm("恢复配置", $"用备份 {Path.GetFileName(b)} 覆盖当前的自定义模板、自定义保护规则、工作区清单和设置。审计日志不受影响。", "恢复")) return;
            ConfigBackup.Restore(Rt.Home, b);
            bool ok = Rt.ReloadPolicy();
            Rt.Workspaces.Load();
            Shell.Toast(ok ? "配置已恢复并重新加载策略。部分设置在重启后生效。" : "配置已恢复，但策略加载失败：" + Rt.Profiles.Health.Error);
            Rebuild(); Shell.Window?.RefreshHeader();
        }, "BtnGhost");
        var reset = Ui.Btn("恢复默认设置", () =>
        {
            if (!Dialogs.Confirm("恢复默认设置", "删除全部自定义模板、自定义保护规则和设置，回到内置默认值。会先自动做一次配置备份。工作区和审计日志保留。\n\n隔离的启用状态也会回到“未启用”（已注册的容器配置文件不会被删除，需要的话请点“移除隔离配置”）。", "恢复默认", danger: true)) return;
            ConfigBackup.Create(Rt.Home, Rt.Clock);
            ConfigBackup.ResetToDefaults(Rt.Home);
            bool ok = Rt.ReloadPolicy();
            Shell.Toast(ok ? "已恢复默认设置并重新加载策略。重启 Agent Guard 后设置完全生效。" : "已恢复默认，但策略加载失败：" + Rt.Profiles.Health.Error);
            Rebuild(); Shell.Window?.RefreshHeader();
        }, "BtnDanger");
        Add(Ui.Card("配置备份与恢复", Ui.Stack(
            Ui.Text("只涉及 Agent Guard 自己数据目录里的自定义模板、自定义保护规则、工作区清单和设置。"),
            Ui.Wrap(create, backups.Count > 0 ? pick : null, backups.Count > 0 ? restore : null, reset).M(0, 10, 0, 0),
            backups.Count == 0 ? Ui.Empty("还没有配置备份。") : Ui.Sub($"共有 {backups.Count} 份备份。"))));

        // ---- 数据目录
        Add(Ui.Card("数据目录", Ui.Stack(
            Ui.Text(Rt.Home.Root, 12.5, mono: true),
            Ui.Sub("Agent Guard 的全部数据都在这个文件夹里（便携模式）。不使用注册表保存设置。删除整个程序文件夹即可卸载；如果启用过隔离，请先点“移除隔离配置”。").M(0, 4, 0, 8),
            Ui.Btn("打开数据目录", () => Shell.OpenFolder(Rt.Home.Root), "BtnGhost"))));

        // ---- 关于
        Add(Ui.Card("关于", Ui.Stack(
            Ui.Row(Ui.Text($"{ProductInfo.Name} {ProductInfo.Version}", 14, bold: true)),
            Ui.Sub("面向 AI 编程代理的本地安全保护与权限管理。").M(0, 2, 0, 10),
            Ui.Text("本软件不做的事：", bold: true),
            Bullet("不拦截、不观察、不修改外部运行的 Codex、Claude Code 或其他 AI 工具；不读取、不改写它们的配置和登录状态。"),
            Bullet("不读取真实的私钥、密码、令牌、Cookie、浏览器数据或私人对话；保护规则只保存路径和分类。"),
            Bullet("不捕获键盘、剪贴板或屏幕；不向其他进程注入代码；不安装驱动、系统服务或启动项；不请求管理员权限。"),
            Bullet("不连接任何真实生产环境；全部生产操作演示都作用于虚构的模拟服务。"),
            Bullet("不提供“安全评分”。保护范围以“安全总览”里的覆盖列表为准。"))));
    }

    private static UIElement Bullet(string s) => Ui.Text("· " + s, 12.8).M(0, 2, 0, 2);
}
