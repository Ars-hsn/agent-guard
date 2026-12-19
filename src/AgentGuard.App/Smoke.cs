using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AgentGuard.App;

/// <summary>
/// 界面冒烟自检（仅在命令行带 --smoke &lt;目录&gt; 时启用，建议配合 --home 指到临时目录）。
/// 它像用户一样依次“点击”各页面上的真实按钮，把每一步的结果和页面截图写到指定目录，然后退出。
/// 自检期间弹出的对话框会在约 0.7 秒后以默认结果关闭——授权对话框的默认结果是“拒绝”，
/// 所以这里没有、也不需要任何自动批准的代码路径。
/// </summary>
internal static class Smoke
{
    public static string? Dir;
    public static bool EnableIsolation;
    private static int _shot;

    public static bool Active => Dir != null;

    private static void Log(string line)
    {
        try { File.AppendAllText(Path.Combine(Dir!, "smoke.log"), $"[{DateTime.Now:HH:mm:ss}] {line}\n"); } catch { }
    }

    /// <summary>自检模式下，让非主窗口在显示后自动截图并以默认结果关闭。</summary>
    public static void AutoClose(Window w)
    {
        w.Loaded += async (_, _) =>
        {
            await Task.Delay(700);
            try { if (w.Content is FrameworkElement fe) Save(fe, $"dialog-{Safe(w.Title)}"); } catch (Exception ex) { Log("dialog snapshot failed: " + ex.Message); }
            Log($"dialog auto-closed with default result: {w.Title}");
            if (w is ApprovalDialog a) a.CloseAsDefault(); else w.Close();
        };
    }

    private static string Safe(string s) => new string(s.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    public static void Save(FrameworkElement element, string name)
    {
        if (element.ActualWidth < 1 || element.ActualHeight < 1) return;
        var dpi = VisualTreeHelper.GetDpi(element);
        // 元素带外边距时，渲染出来的内容会按外边距偏移：位图尺寸要把外边距算进去，否则右侧和底部被裁掉。
        double fullW = element.ActualWidth + element.Margin.Left + element.Margin.Right, fullH = element.ActualHeight + element.Margin.Top + element.Margin.Bottom;
        var bmp = new RenderTargetBitmap((int)Math.Ceiling(fullW * dpi.DpiScaleX), (int)Math.Ceiling(fullH * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        // 对话框内容本身没有背景，先垫一层窗口底色。
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
            dc.DrawRectangle(Ui.B("BgBrush"), null, new Rect(0, 0, fullW, fullH));
        bmp.Render(dv);
        bmp.Render(element);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(Path.Combine(Dir!, $"{++_shot:D2}-{name}.png"));
        enc.Save(fs);
    }

    private static IEnumerable<DependencyObject> Walk(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var d in Walk(child)) yield return d;
    }

    private static List<T> Find<T>(MainWindow w, Func<T, bool> match) where T : FrameworkElement =>
        w.CurrentPage == null ? [] : Walk(w.CurrentPage).OfType<T>().Where(e => e.IsVisible && match(e)).ToList();

    private static async Task Idle() => await Application.Current.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

    private static async Task Nav(MainWindow w, string key)
    {
        w.Navigate(key);
        await Task.Delay(350);
        await Idle();
        Log($"--- page {key}");
    }

    /// <summary>点击当前页面上文字为 text 的第 index 个可见按钮，并等它的处理完成（异步按钮在运行期间是禁用的）。</summary>
    private static async Task Click(MainWindow w, string text, int index = 0, int timeoutSeconds = 60)
    {
        var buttons = Find<Button>(w, b => b.Content as string == text);
        if (buttons.Count <= index) { Log($"MISSING button \"{text}\" (#{index})"); return; }
        var b = buttons[index];
        if (!b.IsEnabled) { Log($"DISABLED button \"{text}\""); return; }
        try
        {
            b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            var deadline = DateTime.Now.AddSeconds(timeoutSeconds);
            await Task.Delay(120);
            while (!b.IsEnabled && DateTime.Now < deadline) await Task.Delay(150);
            await Idle();
            Log($"{(b.IsEnabled ? "OK " : "TIMEOUT ")} \"{text}\"  -> {w.Status}");
        }
        catch (Exception ex) { Shell.LogError(ex); Log($"EXCEPTION \"{text}\": {ex.GetType().Name}: {ex.Message}"); }
    }

    private static string Trim(string? s) => s == null ? "(null)" : s.Length > 160 ? s[..160] + "…" : s;

    private static void Shot(MainWindow w, string name)
    {
        try { Save(w.RootElement, name); } catch (Exception ex) { Log("snapshot failed: " + ex.Message); }
    }

    private static async Task SelectTab(MainWindow w, int index)
    {
        var tab = Find<TabControl>(w, _ => true).FirstOrDefault();
        if (tab == null || tab.Items.Count <= index) { Log($"MISSING tab #{index}"); return; }
        tab.SelectedIndex = index;
        await Task.Delay(250); await Idle();
        Log($"OK  tab #{index}");
    }

    public static async Task RunAsync(MainWindow w)
    {
        Directory.CreateDirectory(Dir!);
        Log($"smoke start; isolation requested = {EnableIsolation}");
        try
        {
            if (EnableIsolation)
            {
                bool ok = await Task.Run(() => Shell.Rt.EnableIsolation());
                Log($"EnableIsolation -> {ok}: {Shell.Rt.Isolation.Detail}");
                w.RefreshHeader();
            }

            // 欢迎窗口：自检里以默认结果（稍后再说）自动关闭，并截图。
            Log("welcome dialog -> " + (Dialogs.Welcome() ? "setup (unexpected)" : "later (default)"));

            await Nav(w, "workspaces");
            await Click(w, "新建工作区");
            await Click(w, "启动受控任务");
            await Click(w, "读取源码");
            await Click(w, "写入文件");
            await Click(w, "读取虚构恢复资料");
            await Click(w, "编译演示工程", timeoutSeconds: 180);
            await Click(w, "运行测试程序", timeoutSeconds: 180);
            await Click(w, "运行 Python 测试", timeoutSeconds: 120);
            await Click(w, "通用命令", timeoutSeconds: 60);
            await Click(w, "模拟部署");
            foreach (var c in Find<CheckBox>(w, c => (c.Content as string ?? "").StartsWith("仅模拟判定"))) c.IsChecked = true;
            await Click(w, "编译演示工程");
            foreach (var c in Find<CheckBox>(w, c => (c.Content as string ?? "").StartsWith("仅模拟判定"))) c.IsChecked = false;
            Shot(w, "workspaces-after-calls");
            await Click(w, "收回写入权限");
            await Click(w, "写入文件");
            w.ScrollTo(0.55);
            await Idle();
            Shot(w, "workspaces-results");

            // ---- 导入文件夹：不弹文件夹选择框，直接对自检目录里的一个小文件夹调用同一段导入代码
            try
            {
                string src = Path.Combine(Dir!, "import-src");
                Directory.CreateDirectory(Path.Combine(src, "src"));
                File.WriteAllText(Path.Combine(src, "src", "main.py"), "print('smoke')\n");
                File.WriteAllText(Path.Combine(src, "README.md"), "# smoke import\n");
                File.WriteAllText(Path.Combine(src, ".env"), "FAKE_TOKEN=FICTIONAL-smoke-only\n");
                if (w.CurrentPage is Pages.WorkspacesPage wp) { await wp.ImportAsync(src, "自检导入的项目", "general-dev"); await Idle(); Log("OK  import folder"); }
                else Log("MISSING workspaces page for import");
                bool envCopied = Shell.Rt.Workspaces.All.Any(x => x.ImportedFromName == "import-src" && File.Exists(Path.Combine(x.Root, ".env")));
                Log(envCopied ? "FAIL import copied .env" : "OK  import skipped .env");
            }
            catch (Exception ex) { Shell.LogError(ex); Log("EXCEPTION import: " + ex.Message); }
            Shot(w, "workspaces-imported");
            // “允许 AI 代理连接”会弹确认框；自检里它以默认结果（取消）关闭，开关保持关闭。
            await Click(w, "允许 AI 代理连接…");
            Shot(w, "workspaces-agent-card");

            await Nav(w, "policies");
            await Click(w, "模拟判定");
            var prov = Find<ListBox>(w, _ => true).FirstOrDefault();
            if (prov is { Items.Count: > 2 }) { prov.SelectedIndex = 2; await Task.Delay(300); await Idle(); Log("OK  provenance item #2 selected"); }
            else Log("MISSING provenance list");
            Shot(w, "policies-simulated");
            w.ScrollTo(0.45); await Idle();
            Shot(w, "policies-provenance");

            await Nav(w, "agents");
            await Click(w, "运行多代理演示", timeoutSeconds: 240);
            w.ScrollTo(0.5); await Idle();
            Shot(w, "agents-demo");

            await Nav(w, "approvals");
            await Click(w, "发起一次模拟部署请求", timeoutSeconds: 60);
            Shot(w, "approvals-after-deny");

            await Nav(w, "lab");
            await Click(w, "运行单项", index: 0, timeoutSeconds: 120);
            await Click(w, "运行单项", index: 9, timeoutSeconds: 120);
            await Click(w, "运行单项", index: 3, timeoutSeconds: 120);
            Shot(w, "lab-single-runs");
            await SelectTab(w, 2);
            await Click(w, "运行效率基准", timeoutSeconds: 420);
            Shot(w, "lab-benchmark");
            await SelectTab(w, 1);
            Shot(w, "lab-history");

            await Nav(w, "integrations");
            await SelectTab(w, 0);
            {
                var combos = Find<ComboBox>(w, _ => true);
                var product = combos.Count >= 2 ? combos[1] : null;
                int n = product?.Items.Count ?? 0;
                for (int i = 0; i < n; i++)
                {
                    product = Find<ComboBox>(w, _ => true).ElementAtOrDefault(1);
                    if (product == null) { Log("MISSING product combo"); break; }
                    product.SelectedIndex = i;
                    await Task.Delay(250); await Idle();
                    var label = (product.SelectedItem as ComboBoxItem)?.Content as string ?? i.ToString();
                    bool hasSnippet = Find<TextBox>(w, t => t.IsReadOnly && t.Text.Contains("agent-guard")).Count > 0 || Find<TextBox>(w, t => t.IsReadOnly && t.Text.Contains("agentguard-cli")).Count > 0;
                    Log($"{(hasSnippet ? "OK " : "FAIL")} connect guide: {label}");
                    if (i is 0 or 1) Shot(w, "integrations-connect-" + i);
                }
                await Click(w, "保存说明到本地");
            }
            for (int tab = 1; tab < 3; tab++)
            {
                await SelectTab(w, tab);
                await Click(w, "生成配置建议");
                await Click(w, "保存建议到本地");
                await Click(w, "准备隔离测试目录");
                await Click(w, "差异预览");
                await Click(w, "兼容性检查");
                Shot(w, tab == 1 ? "integrations-codex" : "integrations-claude");
                w.ScrollTo(0.35); await Idle();
                Shot(w, tab == 1 ? "integrations-codex-files" : "integrations-claude-files");
                w.ScrollTo(0);
            }

            // ---- 一个真实连进来的代理会话：只在启动前已有工作区允许连接时进行（开关由命令行事先打开，自检不替用户打开）
            var allowed = Shell.Rt.Workspaces.All.FirstOrDefault(x => x.AllowAgentConnections);
            if (allowed == null) Log("SKIP mcp session: no workspace allows agent connections");
            else
            {
                try
                {
                    using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", Shell.Rt.AgentHost.PipeName, System.IO.Pipes.PipeDirection.InOut,
                        System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
                    await pipe.ConnectAsync(3000);
                    var enc = new System.Text.UTF8Encoding(false);
                    var pw = new StreamWriter(pipe, enc, 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" }; // 不 Dispose：断开后管道已关闭，Dispose 时的 Flush 会抛异常
                    using var pr = new StreamReader(pipe, enc, false, 4096, leaveOpen: true);
                    await pw.WriteLineAsync(Runner.Mcp.McpPipe.HelloPrefix + " " + allowed.Id);
                    await pw.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"smoke-agent\",\"version\":\"1.0\"}}}");
                    Log("mcp initialize -> " + Trim(await pr.ReadLineAsync()));
                    await pw.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"fs_list\",\"arguments\":{\"path\":\".\"}}}");
                    Log("mcp fs_list -> " + Trim(await pr.ReadLineAsync()));
                    await Nav(w, "agents");
                    Shot(w, "agents-connected");
                    await Nav(w, "overview");
                    Shot(w, "overview-with-agent");
                    await Nav(w, "agents");
                    await Click(w, "断开");
                    var read = pr.ReadLineAsync();
                    if (await Task.WhenAny(read, Task.Delay(5000)) != read) Log("FAIL pipe still open 5 s after disconnect");
                    else { string? after = await read; Log(after == null ? "OK  disconnect closed the pipe" : "FAIL unexpected message after disconnect: " + Trim(after)); }
                }
                catch (Exception ex) { Shell.LogError(ex); Log("EXCEPTION mcp session: " + ex.Message); }
            }

            await Nav(w, "reports");
            await Click(w, "生成脱敏审计报告");
            await Click(w, "导出 Sentinel 事件");
            Shot(w, "reports");

            await Nav(w, "activities");
            await Click(w, "筛选");
            await Click(w, "校验日志完整性");
            Shot(w, "activities-list");
            await SelectTab(w, 1);
            Shot(w, "activities-timeline");

            await Nav(w, "profiles");
            await Click(w, "复制为自定义");
            await Nav(w, "resources");
            await Click(w, "添加保护规则…");
            Shot(w, "resources");

            await Nav(w, "settings");
            await Click(w, "立即备份配置");
            Shot(w, "settings");

            await Nav(w, "overview");
            Shot(w, "overview-top");
            w.ScrollTo(0.6); await Idle();
            Shot(w, "overview-lower");
        }
        catch (Exception ex)
        {
            Shell.LogError(ex);
            Log("SMOKE ABORTED: " + ex);
        }
        finally
        {
            if (EnableIsolation)
            {
                // 收回本次自检在临时数据目录里授予的访问项和注册的任务容器；保留共用的自检容器配置。
                try { Shell.Rt.Tasks.EmergencyStopAll("界面自检结束"); int n = Shell.Rt.Isolation.RemoveAll(keepSelfTestProfile: true); Log($"isolation cleanup: removed {n} container profile(s)"); }
                catch (Exception ex) { Log("isolation cleanup failed: " + ex.Message); }
            }
            Log("smoke end");
            w.Close();
        }
    }
}
