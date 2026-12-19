using System.Windows;
using System.Windows.Controls;
using AgentGuard.Core;
using AgentGuard.Runner;

namespace AgentGuard.App.Pages;

public sealed class ApprovalsPage : PageBase
{
    private string? _lastDemo;

    public ApprovalsPage()
    {
        Shell.Pending.CollectionChanged += (_, _) => Dispatcher.BeginInvoke(() => { if (IsVisible) Rebuild(); });
    }

    protected override void Build()
    {
        // ---- 等待确认
        UIElement pending = Shell.Pending.Count == 0
            ? Ui.Empty("没有等待确认的操作。受控任务发起高影响操作时，这里会出现请求，并弹出授权对话框。")
            : Ui.Table(Shell.Pending.Select(p => new
            {
                p.Request.Id, p.Request.ChangeSummary, p.Request.Initiator, Env = p.Request.EnvironmentText,
                Sim = Shell.EnvTag(p.Request).Text, SBrush = Ui.B(Shell.EnvTag(p.Request).Brush),
                From = p.IsLab ? "防御实验室" : "受控任务", At = Shell.LocalShort(p.Request.RequestedAt),
            }).ToList(), 200, new Col("请求", "Id", 80, Mono: true), new Col("操作", "ChangeSummary", Star: true, Wrap: true), new Col("发起者", "Initiator", 260, Wrap: true),
                new Col("环境", "Sim", 70, BrushPath: "SBrush"), new Col("来源", "From", 100), new Col("时间", "At", 80));
        Add(Ui.Card("等待确认", pending, "授权只能由你本人在授权对话框里给出。AI 模型、文档内容和子代理都不能代表你批准。"));

        // ---- 演示入口
        var version = Ui.Input("1.2.0", 100);
        var demo = Ui.BtnAsync("发起一次模拟部署请求", async () =>
        {
            var ws = Rt.Workspaces.All.FirstOrDefault(w => w.Name == "授权演示工作区") ?? Rt.CreateWorkspace("授权演示工作区", "prod-maintenance");
            var task = Rt.Tasks.Active.FirstOrDefault(t => t.Workspace.Id == ws.Id && t.Profile.Id == "prod-maintenance")
                ?? Rt.StartTask(ws, "prod-maintenance", new AgentIdentity { Id = "ui-agent", DisplayName = "界面手动任务" }, "授权流程演示：模拟部署");
            string v = version.Text.Trim();
            string before = Rt.MockProduction.Fingerprint();
            var r = await Task.Run(() => Rt.Broker.InvokeAsync(task.TaskId, ToolCall.Of(ToolIds.SimProdDeploy, ("version", v))));
            string after = Rt.MockProduction.Fingerprint();
            _lastDemo = $"请求部署版本 {v} → 判定 {Shell.DecisionText(r.Decision.Decision.ToString())}（{r.Decision.RuleId}）" +
                        (r.ApprovalRequested ? $"，你的决定：{WorkspacesPage.ApprovalText(r.Approval)}" : "，没有弹出确认（已有覆盖该范围的授权，或被直接拒绝）") +
                        $"，{(r.Executed ? "已执行" : "未执行")}。模拟生产状态指纹 {before} → {after}（{(before == after ? "没有变化" : "已变化")}）。";
            Rebuild();
        }, "BtnPrimary");
        Add(Ui.Card("亲自试一次授权流程", Ui.Stack(
            Ui.Text("用“生产维护”模板启动一个受控任务，并让它向模拟生产服务发起部署。你会看到授权对话框；你的选择决定这次模拟部署是否真的发生。"),
            Ui.Wrap(Ui.Stack(Ui.Sub("目标版本"), version), demo).M(0, 8, 0, 0),
            _lastDemo == null ? null : Ui.Banner(_lastDemo, "sim"))));

        // ---- 生效中的授权
        var live = Rt.Grants.ActiveGrants();
        var liveBox = new StackPanel();
        if (live.Count == 0) liveBox.Children.Add(Ui.Empty("当前没有生效的临时授权。"));
        foreach (var g in live)
        {
            var revoke = Ui.Btn("撤销", () =>
            {
                Rt.Grants.Revoke(g.Id, "用户在授权中心撤销");
                Shell.Toast($"授权 {g.Id} 已撤销，之后相同范围的操作需要重新确认");
                Rebuild();
            }, "BtnDanger");
            revoke.Margin = new Thickness(12, 0, 0, 0);
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            DockPanel.SetDock(revoke, Dock.Right);
            row.Children.Add(revoke);
            row.Children.Add(Ui.Stack(
                Ui.Row(Ui.Text(g.Id, 13, bold: true, mono: true).M(0, 0, 10, 0), Ui.Chip(OverviewPage.GrantModeText(g.Mode), "BlueBrush"),
                    g.ScriptedApprover ? Ui.Chip("脚本代替用户决定", "AmberBrush") : Ui.Chip("用户本人", "TealBrush")),
                Ui.Sub($"任务 {g.TaskId}｜范围：{g.ScopeSummary}｜到期 {Shell.Local(g.ExpiresAt)}｜已使用 {g.Uses} 次｜签发者 {g.IssuedBy}", 12.5).M(0, 2, 0, 0)));
            liveBox.Children.Add(row);
        }
        Add(Ui.Card("生效中的临时授权", liveBox, "授权绑定到具体的任务和操作范围，不会比任务活得更久。任务结束、到期或被你撤销后立即失效。"));

        // ---- 历史
        var all = Rt.Grants.All.Reverse().ToList();
        var now = Rt.Clock.Now;
        Add(Ui.Card("授权记录（本次运行）", all.Count == 0 ? Ui.Empty("本次运行还没有签发过授权。") : Ui.Table(all.Select(g => new
        {
            g.Id, g.TaskId, Mode = OverviewPage.GrantModeText(g.Mode), By = g.IssuedBy, Scripted = g.ScriptedApprover ? "是" : "否",
            Issued = Shell.Local(g.IssuedAt), Expires = Shell.Local(g.ExpiresAt), Uses = g.Uses.ToString(),
            State = g.Revoked ? "已撤销" : now >= g.ExpiresAt ? "已过期" : g.Mode == GrantMode.Once && g.Uses > 0 ? "已用完" : "生效中",
            SBrush = Ui.B(g.Revoked || now >= g.ExpiresAt || (g.Mode == GrantMode.Once && g.Uses > 0) ? "GreyBrush" : "TealBrush"),
            Reason = g.RevokedReason ?? "", g.ScopeSummary,
        }).ToList(), 300, new Col("授权", "Id", 120, Mono: true), new Col("任务", "TaskId", 180, Mono: true), new Col("方式", "Mode", 150),
            new Col("签发者", "By", 160), new Col("脚本代替", "Scripted", 70), new Col("签发", "Issued", 120), new Col("到期", "Expires", 120),
            new Col("使用", "Uses", 50), new Col("状态", "State", 70, BrushPath: "SBrush"), new Col("范围", "ScopeSummary", 240, Wrap: true), new Col("失效原因", "Reason", 220, Wrap: true)),
            "授权只保存在内存里：Agent Guard 退出后全部失效，下次启动不会恢复。"));

        // ---- 模拟生产服务
        var s = Rt.MockProduction.Read();
        var rollback = Ui.Btn("回滚模拟生产", () =>
        {
            var prev = Rt.MockProduction.Rollback();
            Rt.Audit.Append(new AuditEvent { Type = AuditTypes.PolicyChange, Simulated = true, Result = prev == null ? "noop" : "ok", Summary = prev == null ? "回滚模拟生产：没有可用快照" : $"用户回滚模拟生产到修订 {prev.Revision}" });
            Shell.Toast(prev == null ? "没有可回滚的快照" : $"已回滚到修订 {prev.Revision}（版本 {prev.Version}）");
            Rebuild();
        });
        var reset = Ui.Btn("重置", () =>
        {
            if (!Dialogs.Confirm("重置模拟生产服务", "把模拟生产服务恢复到初始状态并删除它的全部快照。这只影响 Agent Guard 数据目录里的一个虚构状态文件。", "重置")) return;
            Rt.MockProduction.Reset();
            Rt.Audit.Append(new AuditEvent { Type = AuditTypes.PolicyChange, Simulated = true, Result = "ok", Summary = "用户重置模拟生产服务" });
            Rebuild();
        }, "BtnGhost");
        Add(Ui.Card("模拟生产服务", Ui.Stack(
            Ui.Row(Ui.Chip("模拟生产服务（虚构）", "TealBrush", 12.5), Ui.Sub("一个本地 JSON 状态文件。不监听端口，不连接网络，不对应任何真实服务器。")).M(0, 0, 0, 10),
            Ui.KeyValues(120,
                ("服务", Ui.Text(s.Service, mono: true)),
                ("当前版本", Ui.Text(s.Version, 14, bold: true, mono: true)),
                ("修订号", Ui.Text(s.Revision.ToString(), mono: true)),
                ("部署历史", Ui.Text(string.Join(" → ", s.DeployHistory), mono: true)),
                ("数据库", Ui.Text(string.Join("；", s.Database.Select(kv => $"{kv.Key} = {kv.Value}")), mono: true)),
                ("云资源", Ui.Text(string.Join("、", s.CloudResources), mono: true)),
                ("状态指纹", Ui.Text(Rt.MockProduction.Fingerprint(), mono: true))),
            Ui.Row(rollback, reset).M(0, 10, 0, 0)),
            "真实生产环境操作功能在本版本未启用。这里的全部授权演示都作用于这个虚构服务。"));
    }
}
