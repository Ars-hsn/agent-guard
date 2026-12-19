using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using AgentGuard.Core;
using AgentGuard.Runner;

namespace AgentGuard.App;

/// <summary>界面层的共享状态：唯一的运行时、授权通道、等待确认的请求和当前手动任务。</summary>
public static class Shell
{
    public static GuardRuntime Rt = null!;
    public static MainWindow? Window;
    public static UiApprovalChannel Approvals = null!;
    public static string? ErrorLog;

    /// <summary>正在等待用户确认的授权请求（主运行时与实验室的都在这里）。</summary>
    public static ObservableCollection<PendingApproval> Pending { get; } = [];

    /// <summary>工作区页手动启动的任务，供策略模拟器等页面复用。</summary>
    public static TaskSession? ManualTask;

    /// <summary>从工作区页跳到“接入 AI 代理”时预先选中的工作区。</summary>
    public static string? PreferredWorkspaceId;

    /// <summary>
    /// 打开某个工作区的“允许 AI 代理连接”。这是用户的决定：先弹确认框，默认按钮是“取消”。
    /// 关闭不需要确认（只会收紧）。
    /// </summary>
    public static bool SetAgentConnections(Workspace ws, bool allow)
    {
        if (allow && !Dialogs.Confirm("允许 AI 代理连接这个工作区",
                $"打开后，配置了 Agent Guard 的 AI 代理可以在工作区“{ws.Name}”里，按它的权限模板“{Rt.Profiles.Find(ws.DefaultProfileId)?.Name ?? ws.DefaultProfileId}”读写文件、在沙盒里运行命令。\n\n" +
                "需要确认的操作仍会弹窗问你。代理自带的终端和文件工具不经过 Agent Guard，不受这个开关影响。\n\n随时可以在这里关闭；关闭时已连接的代理会被立即断开。",
                "允许连接"))
            return false;
        Rt.SetAgentConnections(ws.Id, allow);
        Toast(allow ? $"已允许 AI 代理连接工作区 {ws.Name}" : $"已关闭工作区 {ws.Name} 的 AI 代理连接，已连接的代理已断开");
        Window?.RefreshHeader();
        return true;
    }

    /// <summary>新建一个测试工作区并写入演示工程。返回工作区和写入演示工程时的错误（没有错误时为 null）。</summary>
    public static (Workspace Workspace, string? SeedError) CreateSampleWorkspace(string name, string profileId)
    {
        var ws = Rt.CreateWorkspace(name, profileId);
        try { AgentGuard.Lab.DemoProjects.Seed(ws.Root); return (ws, null); }
        catch (Exception ex) { LogError(ex); return (ws, ex.Message); }
    }

    private static readonly object LogLock = new();

    public static void LogError(Exception ex)
    {
        try
        {
            if (ErrorLog == null) return;
            lock (LogLock) File.AppendAllText(ErrorLog, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch { /* 写不了日志时不再抛出 */ }
    }

    public static void Toast(string message) => Window?.SetStatus(message);

    /// <summary>
    /// 授权请求的环境标记。只有 IsSimulation 为 true 才显示“模拟”；
    /// 本地工作区里的文件操作是真实修改，不能标成模拟；真实生产环境单独用红色。
    /// </summary>
    public static (string Text, string Brush, string Banner, string BannerKind) EnvTag(AgentGuard.Runner.ApprovalRequest r) =>
        r.IsSimulation ? (Loc.T("st.simulated"), "TealBrush", "模拟环境 — 不影响任何真实系统", "sim")
        : r.Operation.Environment == AgentGuard.Core.EnvironmentKind.Production ? (Loc.T("st.real"), "RedBrush", "真实操作 — 会作用于真实系统，请逐项核对", "error")
        : ("本地", "BlueBrush", "本地工作区操作 — 会真实修改工作区里的文件", "info");

    public static void Error(string title, Exception ex)
    {
        LogError(ex);
        string msg = ex is NotImplementedException ? "这项功能的后端尚未实现（接口桩）。" : ex.Message;
        Dialogs.Message(title, msg, Window).ShowDialog();
    }

    // ---- 文字与颜色映射：全应用统一，避免同一状态在不同页面说法不一致

    public static string DecisionText(string? d) => d switch
    {
        "Allow" => Loc.T("dec.allow"), "Deny" => Loc.T("dec.deny"), "RequireApproval" => Loc.T("dec.approval"),
        "ReadOnly" => Loc.T("dec.readonly"), "Isolate" => Loc.T("dec.isolate"), "Expired" => Loc.T("dec.expired"),
        "Unsupported" => Loc.T("dec.unsupported"), null or "" => "—", _ => d,
    };

    public static Brush DecisionBrush(string? d) => Ui.B(d switch
    {
        "Allow" or "Isolate" => "TealBrush", "Deny" => "RedBrush", "RequireApproval" or "Expired" => "AmberBrush",
        "ReadOnly" => "BlueBrush", _ => "GreyBrush",
    });

    public static string EnforcementText(string? e) => e switch
    {
        "OsBoundary" => Loc.T("enf.os"), "BrokerEnforced" => Loc.T("enf.broker"), "SimulationOnly" => Loc.T("enf.sim"),
        "ConfigSuggestion" => Loc.T("enf.config"), "NotEnforced" => Loc.T("enf.none"), null or "" => "—", _ => e,
    };

    public static Brush EnforcementBrush(string? e) => Ui.B(e switch
    {
        "OsBoundary" => "TealBrush", "BrokerEnforced" => "BlueBrush", "SimulationOnly" => "GreyBrush",
        "ConfigSuggestion" => "AmberBrush", "NotEnforced" => "AmberBrush", _ => "GreyBrush",
    });

    public static string CoverageBrushKey(CoverageState s) => s switch
    {
        CoverageState.Enforced => "TealBrush", CoverageState.PartiallyEnforced => "BlueBrush",
        CoverageState.SuggestionOnly or CoverageState.PendingUserEnable => "AmberBrush", _ => "GreyBrush",
    };

    public static string TaskStateText(TaskState s) => s switch
    {
        TaskState.Active => "进行中", TaskState.Completed => "已完成", TaskState.Cancelled => "已取消",
        TaskState.Expired => "已到期", TaskState.Failed => "失败", _ => s.ToString(),
    };

    public static string Local(DateTimeOffset t) => t.ToLocalTime().ToString("MM-dd HH:mm:ss");
    public static string LocalShort(DateTimeOffset t) => t.ToLocalTime().ToString("HH:mm:ss");

    public static void OpenFolder(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = false });
        }
        catch (Exception ex) { Error("无法打开文件夹", ex); }
    }

    public static void OpenUrl(string url)
    {
        // 只打开 http(s) 链接，交给系统默认浏览器。
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp)) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { Error("无法打开链接", ex); }
    }
}

public sealed record PendingApproval(ApprovalRequest Request, bool IsLab);
