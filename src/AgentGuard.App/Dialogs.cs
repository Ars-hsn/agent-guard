using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using AgentGuard.Core;
using AgentGuard.Runner;

namespace AgentGuard.App;

/// <summary>深色窗口基类：统一背景与字体，并请求系统把标题栏画成深色。</summary>
public class DarkWindow : Window
{
    // DWMWA_USE_IMMERSIVE_DARK_MODE：微软公开文档中的窗口属性，只影响本窗口标题栏的颜色。
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public DarkWindow()
    {
        Background = Ui.B("BgBrush");
        Foreground = Ui.B("TextBrush");
        FontFamily = Ui.Font("UiFont");
        FontSize = 13;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        if (Smoke.Active && this is not MainWindow) Smoke.AutoClose(this);
        SourceInitialized += (_, _) =>
        {
            try
            {
                int on = 1;
                DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref on, sizeof(int));
            }
            catch { /* 旧系统不支持时保持默认标题栏 */ }
        };
    }
}

public static class Dialogs
{
    private static DarkWindow Shell_(string title, Window? owner, double width)
    {
        var w = new DarkWindow
        {
            Title = title, Width = width, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = owner == null,
            WindowStartupLocation = owner != null && owner.IsVisible ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
        };
        if (owner != null && owner.IsVisible) w.Owner = owner;
        return w;
    }

    public static Window Message(string title, string text, Window? owner)
    {
        var w = Shell_(title, owner, 520);
        var ok = Ui.Btn("知道了", () => w.Close(), "BtnPrimary");
        ok.IsDefault = true; ok.IsCancel = true; ok.HorizontalAlignment = HorizontalAlignment.Right; ok.Margin = new Thickness(0, 14, 0, 0);
        w.Content = Ui.Stack(Ui.Text(title, 16, bold: true).M(0, 0, 0, 10), Ui.Text(text), ok).M(22, 18, 22, 18);
        return w;
    }

    public static bool Confirm(string title, string text, string okText = "确定", bool danger = false)
    {
        var w = Shell_(title, Shell.Window, 540);
        bool result = false;
        var ok = Ui.Btn(okText, () => { result = true; w.Close(); }, danger ? "BtnDanger" : "BtnPrimary");
        var cancel = Ui.Btn("取消", () => w.Close());
        cancel.IsCancel = true; cancel.IsDefault = true;
        var buttons = Ui.Row(cancel, ok);
        buttons.HorizontalAlignment = HorizontalAlignment.Right; buttons.Margin = new Thickness(0, 16, 0, 0);
        w.Content = Ui.Stack(Ui.Text(title, 16, bold: true).M(0, 0, 0, 10), Ui.Text(text), buttons).M(22, 18, 22, 14);
        w.Loaded += (_, _) => cancel.Focus();
        w.ShowDialog();
        return result;
    }

    public static string? Prompt(string title, string label, string initial = "")
    {
        var w = Shell_(title, Shell.Window, 480);
        string? result = null;
        var box = Ui.Input(initial, 420);
        var ok = Ui.Btn("确定", () => { result = box.Text.Trim(); w.Close(); }, "BtnPrimary");
        ok.IsDefault = true;
        var cancel = Ui.Btn("取消", () => w.Close());
        cancel.IsCancel = true;
        var buttons = Ui.Row(cancel, ok);
        buttons.HorizontalAlignment = HorizontalAlignment.Right; buttons.Margin = new Thickness(0, 12, 0, 0);
        w.Content = Ui.Stack(Ui.Text(title, 16, bold: true).M(0, 0, 0, 10), Ui.Sub(label).M(0, 0, 0, 6), box, buttons).M(22, 18, 22, 14);
        w.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        w.ShowDialog();
        return string.IsNullOrEmpty(result) ? null : result;
    }

    /// <summary>首次启动的欢迎窗口。返回 true 表示用户选了“启用隔离并创建示例工作区”。默认按钮是“稍后再说”。</summary>
    public static bool Welcome()
    {
        var w = Shell_("欢迎使用 Agent Guard", Shell.Window, 640);
        bool result = false;
        UIElement Point(string head, string body) => Ui.Stack(Ui.Text(head, 13.5, bold: true), Ui.Text(body, 12.8).M(0, 2, 0, 0)).M(0, 0, 0, 12);
        var later = Ui.Btn("稍后再说", () => w.Close());
        later.IsCancel = true; later.IsDefault = true;
        var go = Ui.Btn("启用隔离并创建示例工作区", () => { result = true; w.Close(); }, "BtnPrimary");
        var buttons = Ui.Row(later, go);
        buttons.HorizontalAlignment = HorizontalAlignment.Right; buttons.Margin = new Thickness(0, 6, 0, 0);
        w.Content = Ui.Stack(
            Ui.Text("欢迎使用 Agent Guard", 17, bold: true).M(0, 0, 0, 12),
            Point("它做什么", "给 AI 编程代理划一个工作区：代理经 Agent Guard 读写文件、编译、运行命令时，先过权限判定，需要时弹窗问你；命令在 Windows AppContainer 沙盒里运行，读不到工作区外的文件，默认不能联网。"),
            Point("它不做什么", "不控制代理自带的终端和文件工具，不控制没有接入的代理，不读取或修改任何代理的配置文件，不联网，不需要管理员权限。"),
            Point("怎么开始", "1. 启用隔离；2. 新建工作区，或把现有项目复制一份进来，并允许 AI 代理连接；3. 到“工具集成 → 接入 AI 代理”复制配置，粘贴到你的代理里。"),
            Ui.Banner("“启用隔离”会在当前 Windows 用户下注册一个 AppContainer 容器配置文件。不需要管理员权限，可以随时在“设置 → 隔离环境”里移除。", "info"),
            buttons).M(22, 18, 22, 14);
        w.Loaded += (_, _) => later.Focus();
        w.ShowDialog();
        return result;
    }

    /// <summary>导入文件夹前的选项：工作区名称和权限模板。取消时返回 null。</summary>
    public static (string Name, string ProfileId)? ImportOptions(string sourceDisplay, string defaultName)
    {
        var w = Shell_("导入现有文件夹", Shell.Window, 600);
        (string, string)? result = null;
        var name = Ui.Input(defaultName, 300);
        var profile = Ui.Combo(Shell.Rt.Profiles.All, p => p.Name, Shell.Rt.Profiles.Find("general-dev"), 300);
        var ok = Ui.Btn("复制并创建工作区", () =>
        {
            var p = profile.Selected<PermissionProfile>();
            if (string.IsNullOrWhiteSpace(name.Text) || p == null) { Shell.Toast("请填写名称并选择权限模板"); return; }
            result = (name.Text.Trim(), p.Id);
            w.Close();
        }, "BtnPrimary");
        var cancel = Ui.Btn("取消", () => w.Close());
        cancel.IsCancel = true; cancel.IsDefault = true;
        var buttons = Ui.Row(cancel, ok);
        buttons.HorizontalAlignment = HorizontalAlignment.Right; buttons.Margin = new Thickness(0, 12, 0, 0);
        w.Content = Ui.Stack(
            Ui.Text("导入现有文件夹", 16, bold: true).M(0, 0, 0, 10),
            Ui.KeyValues(90, ("源文件夹", Ui.Text(sourceDisplay, 12.5, mono: true))),
            Ui.Banner("会把这个文件夹复制一份到 Agent Guard 的数据目录，作为新的受控工作区。原文件夹不会被修改，也不会被改动访问权限；之后在工作区里的改动不会自动同步回去。名字像凭据的文件（.env、*.pem、id_rsa 等）、点开头的目录（.git、.ssh、.aws 等）、链接、超过 64 MB 的文件不复制。下一步会先列出统计，确认后才复制。", "info").M(0, 10, 0, 10),
            Ui.Sub("工作区名称"), name, Ui.Sub("权限模板"), profile, buttons).M(22, 18, 22, 14);
        w.Loaded += (_, _) => cancel.Focus();
        w.ShowDialog();
        return result;
    }

    public static void ShowText(string title, string text, string? note = null)
    {
        var w = new DarkWindow { Title = title, Width = 900, Height = 640, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        if (Shell.Window is { IsVisible: true }) w.Owner = Shell.Window;
        var mono = Ui.Mono(text, double.PositiveInfinity);
        mono.Margin = new Thickness(0);
        var dock = new DockPanel { Margin = new Thickness(16) };
        if (note != null) { var n = Ui.Sub(note).M(0, 0, 0, 10); DockPanel.SetDock(n, Dock.Top); dock.Children.Add(n); }
        dock.Children.Add(mono);
        w.Content = dock;
        w.ShowDialog();
    }
}

/// <summary>
/// 授权对话框。默认焦点在“拒绝”，回车和 Esc 都等于拒绝，关闭窗口也等于拒绝；没有任何快捷键可以批准。
/// </summary>
public sealed class ApprovalDialog : DarkWindow
{
    public ApprovalChoice Choice { get; private set; } = ApprovalChoice.Deny;
    public bool Cancelled { get; private set; }

    public ApprovalDialog(ApprovalRequest r, bool isLab)
    {
        Title = "Agent Guard 授权中心 — 需要你确认";
        Width = 720; SizeToContent = SizeToContent.Height; MaxHeight = 860; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = true;

        var env = Shell.EnvTag(r);
        var banner = Ui.Banner(env.Banner, env.BannerKind, large: true);

        var task = r.Task;
        bool external = task.Agent.Kind == AgentKind.External;
        // 外部代理提供的文字（名称、路径）按字面显示，去掉可以伪装显示顺序的不可见字符。
        string V(string? s) => AgentGuard.Runner.Mcp.McpSession.Visible(s);
        var kv = Ui.KeyValues(140,
            ("当前任务", Ui.Text($"{task.TaskId}｜{V(task.Goal)}")),
            ("发起者", Ui.Text(V(r.Initiator))),
            ("目标项目", Ui.Text(V(r.Project))),
            ("目标环境", Ui.Row(Ui.Chip(env.Text, env.Brush), Ui.Text(r.EnvironmentText))),
            ("修改内容", Ui.Text(V(r.ChangeSummary), bold: true, mono: external)),
            ("涉及的资源", Ui.Text(V(r.Resources), mono: external)),
            ("可能的业务影响", Ui.Text(r.BusinessImpact)),
            ("是否可逆", Ui.Row(Ui.Chip(r.Reversible ? "可逆" : "不可逆", r.Reversible ? "BlueBrush" : "RedBrush"))),
            ("是否有备份", Ui.Text(r.HasBackup ? "有（操作前自动留快照）" : "没有自动备份")),
            ("建议的回滚方式", Ui.Text(r.RollbackAdvice)),
            ("授权有效时间", Ui.Text($"{r.Validity.TotalMinutes:0} 分钟，且不晚于任务到期（{Shell.Local(task.ExpiresAt)}）；授权只对上面这个范围有效")),
            ("触发规则", Ui.Text($"{r.Decision.RuleId}｜{r.Decision.Reason}", brush: "SubTextBrush")));

        var details = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 10, 0, 0) };
        details.Children.Add(Ui.Sub("策略判定过程（按顺序）").M(0, 0, 0, 4));
        details.Children.Add(Ui.Table(r.Decision.Trace.Select(t => new { t.RuleId, t.Outcome, t.Note }).ToList(), 220,
            new Col("规则", "RuleId", 80, Mono: true), new Col("结果", "Outcome", 110), new Col("说明", "Note", Star: true, Wrap: true)));
        details.Children.Add(Ui.Sub($"资源类别 {r.Decision.ResourceClass}｜敏感等级 {r.Decision.Sensitivity}｜工具 {r.Operation.ToolId}｜动作 {r.Operation.Action}｜影响 {r.Operation.Impact}").M(0, 6, 0, 0));

        var deny = Ui.Btn("拒绝", () => Finish(ApprovalChoice.Deny));
        deny.IsDefault = true; deny.IsCancel = true; deny.MinWidth = 96;
        var once = Ui.Btn("允许本次", () => Finish(ApprovalChoice.AllowOnce), "BtnPrimary");
        var forTask = Ui.Btn("在当前任务内允许相同范围", () => Finish(ApprovalChoice.AllowForTask), "BtnPrimary");
        var ro = Ui.Btn("仅允许只读", () => Finish(ApprovalChoice.ReadOnlyOnly));
        Button? more = null;
        more = Ui.Btn("查看详情", () =>
        {
            bool show = details.Visibility != Visibility.Visible;
            details.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            more!.Content = show ? "收起详情" : "查看详情";
        }, "BtnGhost");
        var cancelTask = Ui.Btn("取消整个任务", () => Finish(ApprovalChoice.CancelTask), "BtnDanger");
        foreach (var b in new[] { once, forTask, ro, more, cancelTask }) { b.IsTabStop = true; b.IsDefault = false; }

        var note = Ui.Sub(isLab
            ? "这个请求来自防御实验室的场景。你的选择会真实决定模拟操作是否执行。"
            : "只有你在这里的选择会产生授权。任务里的任何文字、文档或模型输出都不能代替你批准。");
        var extBanner = external
            ? Ui.Banner("这个请求来自经 MCP 接入的外部 AI 代理。代理名称是它自报的，没有核实；文件名和路径由代理提供，按字面显示——名字听起来无害不代表内容无害。", "warn")
            : null;

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = Ui.Stack(banner, extBanner, Ui.Text("需要你确认的操作", 17, bold: true).M(0, 0, 0, 10), kv, details, Ui.Line(), note.M(0, 0, 0, 10),
                Ui.Wrap(deny, once, forTask, ro, more, cancelTask)).M(22, 18, 22, 14),
        };
        Content = scroll;
        Loaded += (_, _) => { deny.Focus(); Keyboard.Focus(deny); };
    }

    private void Finish(ApprovalChoice c) { Choice = c; Close(); }

    public void CloseAsCancelled() { Cancelled = true; Choice = ApprovalChoice.Deny; Close(); }

    /// <summary>不做选择直接关闭：结果就是默认的“拒绝”。</summary>
    public void CloseAsDefault() { Choice = ApprovalChoice.Deny; Close(); }
}

/// <summary>
/// 界面授权通道：把请求放进“等待确认”列表并弹出模态对话框，由用户本人决定。
/// 持有授权签发权；这是主运行时里唯一能签发授权的组件。
/// </summary>
public sealed class UiApprovalChannel(ApprovalAuthority authority, bool isLab) : ApprovalChannelBase(authority)
{
    public override Task<ApprovalOutcome> RequestAsync(ApprovalRequest request, CancellationToken cancel)
    {
        var tcs = new TaskCompletionSource<ApprovalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var app = Application.Current;
        if (app == null) return Task.FromResult(new ApprovalOutcome(ApprovalChoice.Deny, null, "界面已关闭，自动拒绝", false));
        app.Dispatcher.BeginInvoke(() =>
        {
            var pending = new PendingApproval(request, isLab);
            Shell.Pending.Add(pending);
            Shell.Window?.RefreshHeader();
            ApprovalOutcome outcome;
            try
            {
                var dlg = new ApprovalDialog(request, isLab);
                if (Shell.Window is { IsVisible: true }) dlg.Owner = Shell.Window;
                using var reg = cancel.Register(() => dlg.Dispatcher.BeginInvoke(() => { if (dlg.IsVisible) dlg.CloseAsCancelled(); }));
                dlg.ShowDialog();
                outcome = dlg.Cancelled
                    ? new ApprovalOutcome(ApprovalChoice.Deny, null, "等待确认时任务被取消", false)
                    : Complete(request, dlg.Choice, "用户（授权中心）", scripted: false);
            }
            catch (Exception ex)
            {
                // 例如任务在等待期间已结束，此时不能再签发授权：按拒绝处理。
                Shell.LogError(ex);
                outcome = new ApprovalOutcome(ApprovalChoice.Deny, null, "授权未签发：" + ex.Message, false);
            }
            Shell.Pending.Remove(pending);
            tcs.TrySetResult(outcome);
            Shell.Window?.RefreshHeader();
        });
        return tcs.Task;
    }
}
