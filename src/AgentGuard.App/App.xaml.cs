using System.Windows;
using System.Windows.Threading;
using AgentGuard.Core;
using AgentGuard.Runner;

namespace AgentGuard.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        string? home = null, page = null, snapshot = null;
        for (int i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i] == "--home" && i + 1 < e.Args.Length) home = e.Args[++i];
            else if (e.Args[i] == "--page" && i + 1 < e.Args.Length) page = e.Args[++i];
            else if (e.Args[i] == "--snapshot" && i + 1 < e.Args.Length) snapshot = e.Args[++i];
            else if (e.Args[i] == "--smoke" && i + 1 < e.Args.Length) Smoke.Dir = e.Args[++i];
            else if (e.Args[i] == "--smoke-isolation") Smoke.EnableIsolation = true;
        }

        DispatcherUnhandledException += OnUnhandled;
        TaskScheduler.UnobservedTaskException += (_, a) => { Shell.LogError(a.Exception); a.SetObserved(); };

        try
        {
            var guardHome = home != null ? new GuardHome(home) : GuardHome.Resolve();
            Shell.ErrorLog = System.IO.Path.Combine(guardHome.Root, "ui-errors.log");
            Shell.Rt = new GuardRuntime(guardHome);
            Loc.Language = Shell.Rt.Settings.Language;
            Shell.Approvals = new UiApprovalChannel(Shell.Rt.Authority, isLab: false);
            Shell.Rt.Broker.ApprovalChannel = Shell.Approvals;
            // 代理接入点：本机命名管道，只对当前用户开放。没有任何工作区打开“允许 AI 代理连接”时，连进来的调用一律被拒绝。
            Shell.Rt.AgentHost.Start();
        }
        catch (Exception ex)
        {
            Shell.LogError(ex);
            var w = Dialogs.Message("Agent Guard 无法启动",
                "启动时发生错误，程序没有进入运行状态，任何保护功能都没有生效。\n\n" + ex.GetType().Name + ": " + ex.Message +
                "\n\n可以检查数据目录是否可写，或用 --home <目录> 指定另一个数据目录。", owner: null);
            w.ShowDialog();
            Shutdown(2);
            return;
        }

        var main = new MainWindow(page, snapshot);
        MainWindow = main;
        Shell.Window = main;
        main.Show();
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Shell.LogError(e.Exception);
        e.Handled = true;
        try { Shell.Toast("界面发生错误（已写入 ui-errors.log）：" + e.Exception.Message); } catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { Shell.Rt?.Dispose(); } catch (Exception ex) { Shell.LogError(ex); }
        base.OnExit(e);
    }
}
