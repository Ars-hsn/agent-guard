using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AgentGuard.App.Pages;
using AgentGuard.Core;

namespace AgentGuard.App;

public partial class MainWindow : DarkWindow
{
    private sealed record NavEntry(string Key, string Glyph, Func<PageBase> Factory);

    private readonly List<NavEntry> _entries =
    [
        new("overview", "\uEA18", () => new OverviewPage()),
        new("agents", "\uE99A", () => new AgentsPage()),
        new("workspaces", "\uE8B7", () => new WorkspacesPage()),
        new("profiles", "\uE8D7", () => new ProfilesPage()),
        new("policies", "\uE8FD", () => new PoliciesPage()),
        new("resources", "\uE72E", () => new ResourcesPage()),
        new("approvals", "\uE8FB", () => new ApprovalsPage()),
        new("activities", "\uE81C", () => new ActivitiesPage()),
        new("lab", "\uE9D9", () => new LabPage()),
        new("integrations", "\uE71B", () => new IntegrationsPage()),
        new("reports", "\uE9F9", () => new ReportsPage()),
        new("settings", "\uE713", () => new SettingsPage()),
    ];

    private readonly Dictionary<string, PageBase> _pages = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly string? _snapshotDir;
    private PageBase? _current;

    public MainWindow(string? startPage, string? snapshotDir)
    {
        InitializeComponent();
        _snapshotDir = snapshotDir;
        VersionText.Text = $"版本 {ProductInfo.Version}";
        foreach (var e in _entries)
        {
            var label = Ui.Stack(Ui.Text(Loc.T("nav." + e.Key), 13.5, wrap: false), Ui.Text(Loc.Caption("nav." + e.Key), 10.5, "FaintBrush", wrap: false));
            Nav.Items.Add(new ListBoxItem { Content = Ui.Row(Ui.Icon(e.Glyph, 16).W(26), label), Tag = e.Key });
        }
        Shell.Pending.CollectionChanged += (_, _) => Dispatcher.BeginInvoke(RefreshHeader);
        // 代理连上或断开：刷新顶部计数；正在看“AI 代理”页时一并刷新列表。事件来自后台线程。
        Shell.Rt.AgentHost.SessionsChanged += () => Dispatcher.BeginInvoke(() =>
        {
            RefreshHeader();
            if (_current is Pages.AgentsPage) _current.Show_();
        });
        _timer.Tick += (_, _) => { RefreshHeader(); if (_current is { AutoRefresh: true } && Shell.Pending.Count == 0) _current.OnTick(); };
        Loaded += async (_, _) =>
        {
            int index = Math.Max(0, _entries.FindIndex(e => MatchesPage(e.Key, startPage)));
            Nav.SelectedIndex = index;
            _timer.Start();
            if (Smoke.Active) await Smoke.RunAsync(this);
            else if (_snapshotDir != null) await SnapshotAllAsync();
            else if (!Shell.Rt.Settings.OnboardingDone) await Dispatcher.InvokeAsync(ShowWelcome, DispatcherPriority.ApplicationIdle);
        };
        Closed += (_, _) => _timer.Stop();
    }

    /// <summary>首次启动的欢迎窗口。无论选什么都只出现一次。</summary>
    private async void ShowWelcome()
    {
        bool setup = Dialogs.Welcome();
        Shell.Rt.UpdateSettings(Shell.Rt.Settings with { OnboardingDone = true });
        if (!setup) return;
        try
        {
            SetStatus("正在启用隔离…");
            bool ok = await Task.Run(() => Shell.Rt.EnableIsolation());
            var (ws, seedError) = Shell.CreateSampleWorkspace("示例工作区", "general-dev");
            Shell.Toast((ok ? "隔离已启用" : "隔离没有启用成功：" + Shell.Rt.Isolation.Detail) + $"；已创建 {ws.Name}" + (seedError == null ? "，并写入演示工程" : $"（演示工程没有写入：{seedError}）"));
            Navigate("workspaces");
        }
        catch (Exception ex) { Shell.Error("初始设置没有完成", ex); }
    }

    private static bool MatchesPage(string key, string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested)) return false;
        string r = requested.Trim().ToLowerInvariant().Replace(" ", "").Replace("-", "").Replace("_", "");
        return key == r || (key == "lab" && r is "securitylab" or "防御实验室")
            || Loc.T("nav." + key).Replace(" ", "").Equals(requested.Replace(" ", ""), StringComparison.OrdinalIgnoreCase);
    }

    private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedItem is ListBoxItem { Tag: string key }) Navigate(key);
    }

    public void Navigate(string key)
    {
        var entry = _entries.FirstOrDefault(x => x.Key == key);
        if (entry == null) return;
        int idx = _entries.IndexOf(entry);
        if (Nav.SelectedIndex != idx) { Nav.SelectedIndex = idx; return; }
        if (!_pages.TryGetValue(key, out var page))
        {
            try { page = entry.Factory(); }
            catch (Exception ex) { Shell.LogError(ex); page = new ErrorPage(ex); }
            _pages[key] = page;
        }
        _current = page;
        PageTitle.Text = Loc.T("nav." + key);
        PageCaption.Text = Loc.Caption("nav." + key);
        PageHost.Content = page;
        Scroller.ScrollToTop();
        page.Show_();
        RefreshHeader();
        // 页面切换：150 毫秒的淡入和轻微上移
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        PageHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
        PageShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
    }

    public void RefreshCurrent() { _current?.Show_(); RefreshHeader(); }

    // ---- 供界面自检（Smoke）使用
    internal PageBase? CurrentPage => _current;
    internal string Status => StatusText.Text;
    internal FrameworkElement RootElement => RootGrid;
    internal void ScrollTo(double fraction) { Scroller.UpdateLayout(); Scroller.ScrollToVerticalOffset(Scroller.ScrollableHeight * fraction); Scroller.UpdateLayout(); }

    public void SetStatus(string message)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetStatus(message)); return; }
        StatusText.Text = $"{DateTime.Now:HH:mm:ss}  {message}";
    }

    /// <summary>顶部常驻状态：隔离状态、等待确认数、策略加载失败横幅、“外部工具不受控”提示。</summary>
    public void RefreshHeader()
    {
        var rt = Shell.Rt;
        bool iso = rt.Isolation.AppContainerAvailable;
        int active = rt.Tasks.Active.Count;
        HeaderRight.Content = Ui.Row(
            Shell.Pending.Count > 0 ? Ui.Chip($"等待确认 {Shell.Pending.Count}", "AmberBrush", 12) : null,
            Ui.Chip($"受控任务 {active}", active > 0 ? "BlueBrush" : "GreyBrush", 12),
            rt.AgentHost.Sessions.Count > 0 ? Ui.Chip($"已连接代理 {rt.AgentHost.Sessions.Count}", "BlueBrush", 12).Tip("经 MCP 连到 Agent Guard 的外部 AI 代理。详见“AI 代理”页。") : null,
            Ui.Chip(iso ? Loc.T("st.isolation.on") + " · " + Loc.T("enf.os") : Loc.T("st.isolation.off"), iso ? "TealBrush" : "AmberBrush", 12).Tip(rt.Isolation.Detail));

        var banners = new StackPanel();
        if (!rt.Profiles.Health.Loaded)
        {
            var reload = Ui.Btn(Loc.T("btn.reload"), () =>
            {
                bool ok = rt.ReloadPolicy();
                Shell.Toast(ok ? "策略已重新加载" : "策略仍然加载失败：" + rt.Profiles.Health.Error);
                RefreshCurrent();
            }, "BtnDanger");
            reload.Margin = new Thickness(12, 0, 0, 0);
            banners.Children.Add(Ui.Banner($"{Loc.T("st.policy.failed")}。原因：{rt.Profiles.Health.Error}", "error", reload, large: true));
        }
        var ext = Ui.Row(Ui.Icon("\uE946", 13, "AmberBrush").M(0, 0, 8, 0), Ui.Text(Loc.T("st.external"), 12, "SubTextBrush"));
        banners.Children.Add(ext);
        HeaderBanners.Content = banners;

        NavFooter.Content = Ui.Stack(
            Ui.Sub("数据目录", 10.5),
            Ui.Text(Redactor.RedactPath(rt.Home.Root), 10.5, "FaintBrush").Tip(rt.Home.Root));
    }

    // ---- 自检用：把每个页面渲染成 PNG（--snapshot <目录>），便于在不操作桌面的情况下检查界面。
    private async Task SnapshotAllAsync()
    {
        try
        {
            Directory.CreateDirectory(_snapshotDir!);
            for (int i = 0; i < _entries.Count; i++)
            {
                Nav.SelectedIndex = i;
                await Task.Delay(650);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveSnapshot(Path.Combine(_snapshotDir!, $"{i + 1:D2}-{_entries[i].Key}.png"));
            }
        }
        catch (Exception ex) { Shell.LogError(ex); }
        Close();
    }

    private void SaveSnapshot(string file)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        int w = (int)Math.Ceiling(RootGrid.ActualWidth * dpi.DpiScaleX), h = (int)Math.Ceiling(RootGrid.ActualHeight * dpi.DpiScaleY);
        var bmp = new RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bmp.Render(RootGrid);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(file);
        enc.Save(fs);
    }
}
