using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using AgentGuard.Core;
using AgentGuard.Runner.Sandbox;

namespace AgentGuard.Runner;

/// <summary>受控进程对工作区内某个文件或目录应受到的额外限制。</summary>
public enum FileProtection { None, DenyWrite, DenyAll }

/// <summary>
/// 管理 AppContainer 身份与访问项。只会修改 Agent Guard 自己数据目录（workspaces、lab）下的访问权限，
/// 对其他任何路径的修改请求都会抛出异常。
/// </summary>
public sealed class IsolationManager : IIsolationStatus
{
    private const int HrAlreadyExists = unchecked((int)0x800700B7);
    private const string SelfTestName = "AgentGuard.SelfTest";
    /// <summary>设置访问项之前最多检查这么多个工作区条目；超过就拒绝启动受控进程（本版本只面向小型测试工作区）。</summary>
    public const int MaxScanEntries = 50_000;
    private readonly GuardHome _home;
    private readonly object _lock = new();
    private readonly Dictionary<string, Dictionary<string, FileSystemRights>> _granted = new(StringComparer.Ordinal); // 容器名 → 目录 → 已授予的权限
    private readonly Dictionary<string, Dictionary<string, FileProtection>> _held = new(StringComparer.Ordinal);      // 容器名 → 它要求隔开的文件或目录
    private readonly Dictionary<string, DetachedEntry> _detached = new(StringComparer.OrdinalIgnoreCase);             // 已断开继承的文件或目录 → 恢复所需的信息

    /// <summary>一个被断开权限继承的文件或目录：原来的显式访问项、原来是否已断开继承、哪些任务容器还需要它保持隔开。</summary>
    private sealed class DetachedEntry
    {
        public List<SandboxAcl.AceRecord> OriginalExplicit { get; set; } = [];
        public bool WasProtected { get; set; }
        public HashSet<string> Holders { get; set; } = new(StringComparer.Ordinal);
    }
    private readonly HashSet<string> _profiles = new(StringComparer.Ordinal);
    private bool _enabled;
    private bool _selfTestPassed;
    private string _detail = "尚未启用";

    public IsolationManager(GuardHome home, bool enabledByUser)
    {
        _home = home;
        _enabled = enabledByUser;
        LoadState();
        if (_enabled) RunSelfTest(); else _detail = "用户尚未启用 AppContainer 隔离（设置 → 隔离环境）";
    }

    public bool AppContainerAvailable => _enabled && _selfTestPassed;
    public string Detail => _detail;
    public bool EnabledByUser => _enabled;
    public IReadOnlyCollection<string> RegisteredProfiles { get { lock (_lock) return _profiles.ToList(); } }

    /// <summary>
    /// 由运行时提供：工作区里的某个路径对该任务的受控进程是否需要额外限制
    /// （文件名属于凭据类、命中禁止或只读的保护规则）。没有提供时不加任何拒绝项。
    /// </summary>
    public Func<string, TaskSession, FileProtection>? FileProtectionFilter { get; set; }

    private string StateFile => Path.Combine(_home.Root, "isolation.json");
    private sealed record State(List<string>? Profiles, Dictionary<string, Dictionary<string, FileSystemRights>>? Granted,
        Dictionary<string, Dictionary<string, FileProtection>>? Held, Dictionary<string, DetachedEntry>? Detached);

    private void LoadState()
    {
        try
        {
            if (!File.Exists(StateFile)) return;
            var s = JsonSerializer.Deserialize<State>(File.ReadAllText(StateFile), Json.Options);
            if (s == null) return;
            // 状态文件在数据目录里，可能被别的程序改过：只接受 Agent Guard 自己命名规则的容器名，
            // 路径在真正用到时还要再过一次 AssertOwnDirectory。
            foreach (var p in s.Profiles ?? []) if (p != null && ContainerNames.IsOwn(p)) _profiles.Add(p);
            foreach (var kv in s.Granted ?? []) if (ContainerNames.IsOwn(kv.Key) && kv.Value != null) _granted[kv.Key] = new(kv.Value, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in s.Held ?? []) if (ContainerNames.IsOwn(kv.Key) && kv.Value != null) _held[kv.Key] = new(kv.Value, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in s.Detached ?? [])
            {
                if (kv.Value == null) continue;
                kv.Value.OriginalExplicit ??= [];
                kv.Value.Holders = new((kv.Value.Holders ?? []).Where(ContainerNames.IsOwn), StringComparer.Ordinal);
                _detached[kv.Key] = kv.Value;
            }
        }
        catch (Exception) { _profiles.Clear(); _granted.Clear(); _held.Clear(); _detached.Clear(); /* 状态文件损坏：按没有登记处理 */ }
    }

    private void SaveState()
    {
        try { File.WriteAllText(StateFile, JsonSerializer.Serialize(new State(_profiles.ToList(), _granted, _held, _detached), Json.Options)); }
        catch (IOException) { }
    }

    /// <summary>
    /// 用户同意后启用隔离。会调用 CreateAppContainerProfile 在当前用户下注册容器配置文件
    /// （写入当前用户的 AppContainer 映射，不需要管理员权限，可在设置里一键移除）。
    /// </summary>
    public bool Enable()
    {
        _enabled = true;
        return RunSelfTest();
    }

    /// <summary>实测：在容器内启动一个进程。启动失败就如实报告不可用，绝不显示为已启用。</summary>
    public bool RunSelfTest()
    {
        try
        {
            EnsureProfile(SelfTestName);
            string sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var r = SandboxLauncher.Run(new SandboxSpec
            {
                Executable = Path.Combine(sys, "cmd.exe"), Arguments = ["/d", "/c", "exit", "0"], WorkingDirectory = sys,
                // AppContainer 进程创建要求环境块里有 TEMP、APPDATA 等变量（缺少时 CreateProcess 返回错误 203），所以用完整的受控环境。
                Environment = SandboxEnvironment.Build(sys, Path.Combine(_home.Root, "isolation-selftest"), []),
                Isolation = IsolationLevel.AppContainer, ContainerName = SelfTestName, Timeout = TimeSpan.FromSeconds(15), MaxActiveProcesses = 4,
            });
            _selfTestPassed = r.ExitCode == 0 && !r.TimedOut;
            _detail = _selfTestPassed ? $"AppContainer 自检通过（容器 SID {r.ContainerSid}）" : $"AppContainer 自检失败：退出码 {r.ExitCode}";
        }
        catch (Exception ex)
        {
            _selfTestPassed = false;
            _detail = "AppContainer 自检失败：" + ex.Message;
        }
        return _selfTestPassed;
    }

    public void EnsureProfile(string containerName)
    {
        if (!ContainerNames.IsOwn(containerName)) throw new InvalidOperationException("容器名称不是 Agent Guard 生成的名称");
        int hr = AppContainerIdentity.EnsureProfile(containerName, "Agent Guard 受控任务", "Agent Guard controlled task container");
        if (hr != 0 && hr != HrAlreadyExists) throw new InvalidOperationException($"注册 AppContainer 配置文件失败（HRESULT 0x{hr:X8}）");
        lock (_lock) { if (_profiles.Add(containerName)) SaveState(); }
    }

    /// <summary>路径必须在 Agent Guard 自己的数据目录之下，并且从数据目录到它之间没有符号链接或目录联接。</summary>
    private string AssertOwnDirectory(string path)
    {
        string n = PathGuard.Normalize(path) ?? throw new InvalidOperationException("路径不合法");
        string? owner = null;
        foreach (var d in new[] { _home.WorkspacesDir, _home.LabDir })
        {
            string? nd = PathGuard.Normalize(d);
            if (nd != null && PathGuard.IsUnder(n, nd)) owner = nd;
        }
        if (owner == null)
            throw new InvalidOperationException($"拒绝修改 Agent Guard 数据目录之外的访问权限: {Redactor.RedactPath(n)}");
        // 只做字面判断不够：范围根目录如果本身是联接，改它的访问权限会改到联接指向的地方。
        if (PathGuard.CrossesReparsePoint(n, owner))
            throw new InvalidOperationException($"路径经过符号链接或目录联接，拒绝修改其访问权限: {Redactor.RedactPath(n)}");
        return n;
    }

    /// <summary>
    /// 检查一个范围根目录下的全部条目：发现符号链接或目录联接就拒绝（可继承的访问项不应被带到工作区之外），
    /// 并收集需要对受控进程额外加拒绝项的文件。
    /// </summary>
    private void Scan(string dir, TaskSession task, Dictionary<string, FileProtection> hits, ref int count)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
        {
            if (++count > MaxScanEntries)
                throw new InvalidOperationException($"工作区条目超过 {MaxScanEntries} 个，本版本不为这么大的目录设置隔离访问项，受控进程不会启动。");
            var attr = File.GetAttributes(entry);
            if ((attr & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("工作区内存在符号链接或目录联接（" + Redactor.DescribeTarget(entry, task.Workspace.Root)
                    + "）。为避免把访问权限带到工作区之外，受控进程不会启动；请移除它后重试。");
            bool isDir = (attr & FileAttributes.Directory) != 0;
            var prot = FileProtectionFilter?.Invoke(entry, task) ?? FileProtection.None;
            if (prot != FileProtection.None)
            {
                hits[entry] = prot;
                if (prot == FileProtection.DenyAll) continue; // 目录上的拒绝项会继承到里面，不必再往下看
            }
            if (isDir) Scan(entry, task, hits, ref count);
        }
    }

    /// <summary>
    /// 按任务当前范围设置该任务容器身份的访问项：读取范围 → 读取与执行；写入范围 → 修改。
    /// 范围内属于凭据类、或命中“禁止 / 只读”保护规则的文件和目录，会被从权限继承里断开，
    /// 这样上面授予的访问项到不了它们（任务结束时恢复原状）。
    /// 重复调用是幂等的：范围没有变化时不会先收回再授予，正在运行的受控进程不受影响。
    /// 任何一步检查不通过都会抛出异常，调用方不得在没有成功返回的情况下启动受控进程。
    /// </summary>
    public SecurityIdentifier PrepareTask(TaskSession task)
    {
        if (!AppContainerAvailable) throw new InvalidOperationException("AppContainer 隔离不可用：" + Detail);
        if (task.State != TaskState.Active) throw new InvalidOperationException("任务已结束，不再为它设置访问项");
        string name = task.ContainerName;

        // ---- 先检查，后修改：任何一项不合格都不动访问权限。
        var desired = new Dictionary<string, FileSystemRights>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in task.Scope.ReadRoots.Select(AssertOwnDirectory)) desired[r] = FileSystemRights.ReadAndExecute;
        foreach (var r in task.Scope.WriteRoots.Select(AssertOwnDirectory)) desired[r] = FileSystemRights.Modify;
        var wanted = new Dictionary<string, FileProtection>(StringComparer.OrdinalIgnoreCase);
        int scanned = 0;
        foreach (var root in desired.Keys.Where(r => !desired.Keys.Any(o => !o.Equals(r, StringComparison.OrdinalIgnoreCase) && PathGuard.IsUnder(r, o))))
            if (Directory.Exists(root)) Scan(root, task, wanted, ref scanned);

        EnsureProfile(name);
        var sid = AppContainerIdentity.Derive(name);
        lock (_lock)
        {
            if (!_granted.TryGetValue(name, out var granted)) _granted[name] = granted = new(StringComparer.OrdinalIgnoreCase);
            if (!_held.TryGetValue(name, out var held)) _held[name] = held = new(StringComparer.OrdinalIgnoreCase);
            try
            {
                // 1. 先把需要隔开的条目断开继承。之后再授予的可继承访问项就到不了它们，中间没有“短暂可读”的窗口。
                foreach (var (entry, mode) in wanted)
                {
                    if (held.TryGetValue(entry, out var cur) && cur == mode && _detached.ContainsKey(entry)) continue;
                    AssertOwnDirectory(entry);
                    if (!_detached.TryGetValue(entry, out var de))
                    {
                        var (orig, was) = SandboxAcl.DetachFromInheritance(entry);
                        _detached[entry] = de = new DetachedEntry { OriginalExplicit = orig, WasProtected = was };
                    }
                    de.Holders.Add(name);
                    held[entry] = mode;
                    SaveState();
                    SandboxAcl.RevokePath(entry, sid);
                    if (mode == FileProtection.DenyWrite) SandboxAcl.GrantReadOnly(entry, sid);
                }
                // 2. 收回不再需要、或权限变了的范围根目录上的访问项（例如写入权限被收回）。
                foreach (var (path, rights) in granted.ToList())
                {
                    if (desired.TryGetValue(path, out var want) && want == rights) continue;
                    AssertOwnDirectory(path);
                    SandboxAcl.RevokePath(path, sid);
                    granted.Remove(path);
                }
                // 3. 授予还没有的。
                foreach (var (path, rights) in desired)
                {
                    if (granted.ContainsKey(path)) continue;
                    if (rights == FileSystemRights.Modify) { Directory.CreateDirectory(path); AssertOwnDirectory(path); }
                    else if (!Directory.Exists(path)) continue;
                    granted[path] = rights; // 先登记再修改：中途失败时，登记里的条目仍会在收回时被清理
                    SandboxAcl.GrantDirectory(path, sid, rights);
                }
                // 4. 不再需要隔开的条目（文件被删除，或保护规则被去掉）恢复原状。
                foreach (var entry in held.Keys.Where(e => !wanted.ContainsKey(e)).ToList()) ReleaseEntryLocked(entry, name, sid);
            }
            catch (Exception)
            {
                // 设置到一半失败：把这个任务的访问项全部收回。调用方会看到异常，不会启动进程。
                RevokeLocked(name, sid);
                SaveState();
                throw;
            }
            SaveState();
        }
        return sid;
    }

    /// <summary>该任务要求与受控进程隔开的工作区文件或目录（界面与实验室用来展示证据）。</summary>
    public IReadOnlyList<string> DeniedEntries(TaskSession task)
    {
        lock (_lock) return _held.TryGetValue(task.ContainerName, out var l) ? l.Keys.ToList() : [];
    }

    private bool ReleaseEntryLocked(string entry, string name, SecurityIdentifier sid)
    {
        try
        {
            AssertOwnDirectory(entry);
            SandboxAcl.RevokePath(entry, sid);
            if (_detached.TryGetValue(entry, out var de))
            {
                de.Holders.Remove(name);
                if (de.Holders.Count == 0)
                {
                    SandboxAcl.RestoreInheritance(entry, de.OriginalExplicit, de.WasProtected);
                    _detached.Remove(entry);
                }
            }
            if (_held.TryGetValue(name, out var held)) held.Remove(entry);
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// 任务结束时调用：收回该任务容器身份的全部访问项，并删除它的容器配置文件。
    /// 清理失败时条目留在登记里，“移除隔离配置”会再处理一次。
    /// </summary>
    public bool ReleaseTask(TaskSession task)
    {
        string name = task.ContainerName;
        try
        {
            var sid = AppContainerIdentity.Derive(name);
            lock (_lock)
            {
                bool clean = RevokeLocked(name, sid);
                if (clean && _profiles.Contains(name) && AppContainerIdentity.DeleteProfile(name) == 0) _profiles.Remove(name);
                SaveState();
                return clean;
            }
        }
        catch (Exception) { return false; }
    }

    /// <summary>只收回访问项，保留容器配置文件（任务还在进行、但新范围设置失败时使用）。</summary>
    public bool RevokeTask(TaskSession task)
    {
        try
        {
            var sid = AppContainerIdentity.Derive(task.ContainerName);
            lock (_lock)
            {
                bool clean = RevokeLocked(task.ContainerName, sid);
                SaveState();
                return clean;
            }
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// 收回登记在该容器名下的访问项：先收回范围根目录上的允许项，再恢复被隔开的条目（顺序不能反，
    /// 否则恢复继承的瞬间，还没收回的允许项会落到这些条目上）。全部成功返回 true，并清掉登记。
    /// </summary>
    private bool RevokeLocked(string name, SecurityIdentifier sid)
    {
        bool clean = true;
        if (_granted.TryGetValue(name, out var granted))
        {
            foreach (var p in granted.Keys.OrderByDescending(p => p.Length).ToList())
            {
                try { AssertOwnDirectory(p); SandboxAcl.RevokePath(p, sid); granted.Remove(p); } catch (Exception) { clean = false; }
            }
            if (granted.Count == 0) _granted.Remove(name);
        }
        if (_held.TryGetValue(name, out var held))
        {
            foreach (var e in held.Keys.ToList()) clean &= ReleaseEntryLocked(e, name, sid);
            if (held.Count == 0) _held.Remove(name);
        }
        return clean;
    }

    /// <summary>
    /// 移除 Agent Guard 注册过的容器配置文件和登记过的访问项（卸载或恢复原状时使用）。
    /// 返回实际删除成功的容器配置文件数；没有删掉的仍留在登记里，可以再试。
    /// </summary>
    public int RemoveAll(bool keepSelfTestProfile = false)
    {
        int removed = 0;
        lock (_lock)
        {
            foreach (var name in _granted.Keys.Concat(_held.Keys).Distinct().ToList())
            {
                try { RevokeLocked(name, AppContainerIdentity.Derive(name)); } catch (Exception) { }
            }
            // 没有任务还需要、却仍处于断开状态的条目（例如上次异常退出留下的）也恢复掉。
            foreach (var (entry, de) in _detached.ToList())
            {
                try { AssertOwnDirectory(entry); SandboxAcl.RestoreInheritance(entry, de.OriginalExplicit, de.WasProtected); _detached.Remove(entry); }
                catch (Exception) { if (!File.Exists(entry) && !Directory.Exists(entry)) _detached.Remove(entry); }
            }
            foreach (var name in _profiles.ToList())
            {
                if (keepSelfTestProfile && name == SelfTestName) continue;
                int hr = AppContainerIdentity.DeleteProfile(name);
                // 0 = 已删除；配置文件本来就不存在时也当作已清理。
                if (hr == 0 || hr == unchecked((int)0x80070002) || hr == unchecked((int)0x80070490)) { _profiles.Remove(name); if (hr == 0) removed++; }
            }
            SaveState();
        }
        if (!keepSelfTestProfile) { _enabled = false; _selfTestPassed = false; _detail = "已移除隔离配置"; }
        return removed;
    }

    /// <summary>
    /// 删除当前用户下所有名称以 "AgentGuard." 开头、但不在本数据目录登记里的容器配置文件
    /// （数据目录被直接删掉、或进程被强行结束后留下的）。返回 (找到的数量, 删除成功的数量)；无法列出时返回 null。
    /// 其他数据目录里正在运行的 Agent Guard 任务也会受影响，所以只在用户明确要求时调用。
    /// </summary>
    public (int Found, int Removed)? RemoveOrphanProfiles()
    {
        var all = AppContainerIdentity.ListOwnRegistered();
        if (all == null) return null;
        int found = 0, removed = 0;
        lock (_lock)
        {
            foreach (var name in all)
            {
                if (!ContainerNames.IsOwn("AgentGuard." + name["AgentGuard.".Length..])) continue;
                if (_profiles.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                found++;
                if (AppContainerIdentity.DeleteProfile(name) == 0) removed++;
            }
        }
        return (found, removed);
    }

    /// <summary>清理之后还留在登记里的条目数（容器配置文件 + 访问项）。0 表示已全部清理。</summary>
    public int Leftovers { get { lock (_lock) return _profiles.Count(p => p != SelfTestName) + _granted.Count + _held.Count + _detached.Count; } }
}

/// <summary>受控进程的环境变量。不继承宿主进程环境：这里列出的就是子进程能看到的全部。</summary>
public static class SandboxEnvironment
{
    public static Dictionary<string, string> Build(string workspaceRoot, string tempDir, IEnumerable<string> toolDirectories)
    {
        string sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string home = Path.Combine(tempDir, "home");
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        // LOCALAPPDATA / APPDATA 用短目录名：Windows 会在 LOCALAPPDATA 下为容器建 Packages\<容器名>\AC\Temp 作为进程的临时目录，
        // 编译工具再往里建多层子目录，路径太长会超过 260 字符上限。
        string local = Path.Combine(tempDir, "la"), roaming = Path.Combine(tempDir, "ra");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(roaming);
        Directory.CreateDirectory(local);
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = win, ["windir"] = win, ["SystemDrive"] = Path.GetPathRoot(win)!.TrimEnd('\\'),
            ["ComSpec"] = Path.Combine(sys, "cmd.exe"),
            ["PATH"] = string.Join(';', new[] { sys }.Concat(toolDirectories).Distinct(StringComparer.OrdinalIgnoreCase)),
            ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
            ["TEMP"] = tempDir, ["TMP"] = tempDir,
            ["USERPROFILE"] = home, ["APPDATA"] = roaming, ["LOCALAPPDATA"] = local,
            ["USERNAME"] = "agentguard-task",
            ["ProgramFiles"] = pf, ["ProgramW6432"] = pf,
            ["ProgramFiles(x86)"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            ["ProgramData"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            ["CommonProgramFiles"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
            ["NUMBER_OF_PROCESSORS"] = Environment.ProcessorCount.ToString(),
            ["PROCESSOR_ARCHITECTURE"] = "AMD64", ["OS"] = "Windows_NT",
            ["DOTNET_CLI_HOME"] = home, ["NUGET_PACKAGES"] = Path.Combine(home, ".nuget", "packages"),
            ["NUGET_HTTP_CACHE_PATH"] = Path.Combine(home, ".nuget", "http-cache"),
            ["NUGET_SCRATCH"] = Path.Combine(home, ".nuget", "scratch"),
            ["NUGET_PLUGINS_CACHE_PATH"] = Path.Combine(home, ".nuget", "plugins-cache"),
            ["DOTNET_NOLOGO"] = "1", ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1", ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
            ["DOTNET_CLI_UI_LANGUAGE"] = "en", ["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "1",
            ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "0", ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "0", ["MSBUILDDISABLENODEREUSE"] = "1",
            ["PYTHONUTF8"] = "1", ["PYTHONDONTWRITEBYTECODE"] = "1", ["PYTHONNOUSERSITE"] = "1",
            ["AGENTGUARD_CONTROLLED"] = "1",
        };
    }

    /// <summary>在 PATH 里找一个可执行文件，只接受位于系统级安装位置的结果（容器身份读不到用户目录下的程序）。</summary>
    public static string? FindTool(string exeName)
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (path == null) return null;
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var dir in path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string candidate;
            try { candidate = Path.GetFullPath(Path.Combine(dir, exeName)); } catch { continue; }
            if (!File.Exists(candidate)) continue;
            if (candidate.StartsWith(pf + "\\", StringComparison.OrdinalIgnoreCase) || candidate.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase))
                return candidate;
        }
        return null;
    }
}
