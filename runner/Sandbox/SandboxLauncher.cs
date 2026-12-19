using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using AgentGuard.Runner.Native;
using Microsoft.Win32.SafeHandles;
using static AgentGuard.Runner.Native.NativeMethods;

namespace AgentGuard.Runner.Sandbox;

/// <summary>受控进程的隔离等级。界面与日志必须按这里的实际等级如实显示。</summary>
public enum IsolationLevel
{
    /// <summary>
    /// Windows AppContainer：进程以独立的低权限容器身份运行。文件系统只有显式授予容器 SID
    /// （或系统默认授予“所有应用程序包”）的位置可访问；未声明网络能力时无法联网。
    /// 这是操作系统内核执行的访问检查，属于真实强制边界。
    /// </summary>
    AppContainer = 0,

    /// <summary>
    /// 仅 Job Object：进程仍以当前用户身份运行，只有进程数、内存、超时、终止和环境变量清理受控。
    /// 不构成文件读取边界，不得描述为沙盒。
    /// </summary>
    JobOnly = 1,
}

public sealed record SandboxSpec
{
    public required string Executable { get; init; }
    public IReadOnlyList<string> Arguments { get; init; } = [];
    /// <summary>
    /// 原样追加到可执行文件之后的参数文本，设置后忽略 Arguments。只用于 cmd.exe /s /c "…"，
    /// 因为 cmd 不按 C 运行时规则解析引号。
    /// </summary>
    public string? RawArguments { get; init; }
    public required string WorkingDirectory { get; init; }
    /// <summary>完整的环境变量表。运行器不继承父进程环境，这里给什么，子进程就只有什么。</summary>
    public required IReadOnlyDictionary<string, string> Environment { get; init; }
    public IsolationLevel Isolation { get; init; } = IsolationLevel.AppContainer;
    /// <summary>AppContainer 名称；同名得到同一个容器 SID。</summary>
    public string ContainerName { get; init; } = "";
    public bool AllowNetwork { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
    public long? JobMemoryLimitBytes { get; init; }
    public int? MaxActiveProcesses { get; init; }
    public int MaxCapturedOutputChars { get; init; } = 200_000;
}

public sealed record SandboxResult
{
    public required int ExitCode { get; init; }
    public required string StdOut { get; init; }
    public required string StdErr { get; init; }
    public required bool TimedOut { get; init; }
    public required bool Cancelled { get; init; }
    public required TimeSpan Duration { get; init; }
    public required TimeSpan CpuTime { get; init; }
    public required long PeakJobMemoryBytes { get; init; }
    public required int TotalProcesses { get; init; }
    public required IsolationLevel IsolationApplied { get; init; }
    /// <summary>
    /// 进程创建后向 Windows 查询其令牌得到的结果：true 表示系统确认该进程运行在 AppContainer 里。
    /// 这是查出来的，不是把请求的隔离级别原样写回。
    /// </summary>
    public bool TokenVerifiedAppContainer { get; init; }
    public string? ContainerSid { get; init; }
    public bool OutputTruncated { get; init; }
}

/// <summary>AppContainer 身份：SID 推导，以及在当前用户下注册 / 删除容器配置文件（系统会把它登记在当前用户的 AppContainer 映射里）。</summary>
public static class AppContainerIdentity
{
    /// <summary>internetClient 能力 SID。只有显式允许联网的任务才会带上它。</summary>
    public const string InternetClientCapabilitySid = "S-1-15-3-1";

    public static SecurityIdentifier Derive(string containerName)
    {
        if (string.IsNullOrWhiteSpace(containerName)) throw new ArgumentException("容器名称不能为空", nameof(containerName));
        if (containerName.Length > 64) throw new ArgumentException("容器名称不能超过 64 个字符", nameof(containerName));
        int hr = DeriveAppContainerSidFromAppContainerName(containerName, out IntPtr psid);
        if (hr != 0) throw new Win32Exception(hr, "DeriveAppContainerSidFromAppContainerName 失败");
        try { return new SecurityIdentifier(psid); }
        finally { FreeSid(psid); }
    }

    /// <summary>注册容器配置文件。返回 HRESULT。</summary>
    public static int EnsureProfile(string containerName, string displayName, string description)
    {
        int hr = CreateAppContainerProfile(containerName, displayName, description, IntPtr.Zero, 0, out IntPtr psid);
        if (psid != IntPtr.Zero) FreeSid(psid);
        return hr;
    }

    public static int DeleteProfile(string containerName) => DeleteAppContainerProfile(containerName);

    /// <summary>
    /// 当前用户下已登记、名称以 "AgentGuard." 开头的容器配置文件。用 Windows 公开的枚举接口读取，不改动任何东西。
    /// 接口不可用时返回 null（调用方据此说明“无法列出”，而不是说“没有”）。
    /// </summary>
    public static IReadOnlyList<string>? ListOwnRegistered()
    {
        if (IntPtr.Size != 8) return null;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (NetworkIsolationEnumAppContainers(0, out uint count, out buffer) != 0) return null;
            // INET_FIREWALL_APP_CONTAINER（x64）：5 个指针 + 能力表 16 字节 + 程序表 16 字节 + 2 个指针 = 88 字节；容器名在偏移 16。
            const int size = 88, nameOffset = 16;
            var list = new List<string>();
            for (int i = 0; i < count; i++)
            {
                var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, i * size + nameOffset));
                if (name != null && name.StartsWith("AgentGuard.", StringComparison.OrdinalIgnoreCase)) list.Add(name);
            }
            return list;
        }
        catch (Exception) { return null; }
        finally { if (buffer != IntPtr.Zero) NetworkIsolationFreeAppContainers(buffer); }
    }
}

/// <summary>对本项目自己的测试目录增删容器 SID 的访问项。不触碰其他目录。</summary>
public static class SandboxAcl
{
    public static void GrantDirectory(string path, SecurityIdentifier sid, FileSystemRights rights)
    {
        var di = new DirectoryInfo(path);
        var sec = di.GetAccessControl(AccessControlSections.Access);
        sec.AddAccessRule(new FileSystemAccessRule(sid, rights,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        di.SetAccessControl(sec);
    }

    public static void GrantFile(string path, SecurityIdentifier sid, FileSystemRights rights)
    {
        var fi = new FileInfo(path);
        var sec = fi.GetAccessControl(AccessControlSections.Access);
        sec.AddAccessRule(new FileSystemAccessRule(sid, rights, AccessControlType.Allow));
        fi.SetAccessControl(sec);
    }

    public static void RevokeDirectory(string path, SecurityIdentifier sid) => RevokePath(path, sid);

    /// <summary>删除该 SID 在目录或文件上的全部显式访问项（允许项和拒绝项）。目标已不存在时什么也不做。</summary>
    public static void RevokePath(string path, SecurityIdentifier sid)
    {
        if (Directory.Exists(path))
        {
            var di = new DirectoryInfo(path);
            var sec = di.GetAccessControl(AccessControlSections.Access);
            sec.PurgeAccessRules(sid);
            di.SetAccessControl(sec);
        }
        else if (File.Exists(path))
        {
            var fi = new FileInfo(path);
            var sec = fi.GetAccessControl(AccessControlSections.Access);
            sec.PurgeAccessRules(sid);
            fi.SetAccessControl(sec);
        }
    }

    // 说明：给容器 SID 加“显式拒绝项”不起作用。AppContainer 的访问检查分两步，第二步只看针对包 SID 的允许项，
    // 针对包 SID 的拒绝项不会被用来否决访问（本项目的测试实测过：加了 Deny FullControl，受控进程仍然读到了文件）。
    // 所以要让受控进程读不到工作区里的某个文件，办法是让这个文件“拿不到”允许项：断开它的权限继承，并去掉包 SID 的访问项。

    /// <summary>一条访问项的要素，用来记住文件原来的显式访问项，以便之后恢复。</summary>
    public sealed record AceRecord(string Sid, int Rights, int Inheritance, int Propagation, bool Allow);

    private static FileSystemSecurity GetSecurity(string path) => Directory.Exists(path)
        ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access)
        : new FileInfo(path).GetAccessControl(AccessControlSections.Access);

    private static void SetSecurity(string path, FileSystemSecurity sec)
    {
        if (sec is DirectorySecurity d) new DirectoryInfo(path).SetAccessControl(d);
        else new FileInfo(path).SetAccessControl((FileSecurity)sec);
    }

    private static AceRecord ToRecord(FileSystemAccessRule r) =>
        new(r.IdentityReference.Value, (int)r.FileSystemRights, (int)r.InheritanceFlags, (int)r.PropagationFlags, r.AccessControlType == AccessControlType.Allow);

    private static bool IsPackageOrCapabilitySid(string sid) =>
        sid.StartsWith("S-1-15-2-", StringComparison.Ordinal) || sid.StartsWith("S-1-15-3-", StringComparison.Ordinal);

    /// <summary>
    /// 把一个文件或目录从上级目录的权限继承里断开（原来继承到的访问项原样保留为显式访问项），
    /// 再去掉其中所有应用容器身份（包 SID、能力 SID）的访问项。之后任何受控进程都打不开它。
    /// 返回它原来的显式访问项和原来是否已断开继承，供 <see cref="RestoreInheritance"/> 恢复。
    /// </summary>
    public static (List<AceRecord> OriginalExplicit, bool WasProtected) DetachFromInheritance(string path)
    {
        var sec = GetSecurity(path);
        bool wasProtected = sec.AreAccessRulesProtected;
        var original = sec.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Select(ToRecord).ToList();
        sec.SetAccessRuleProtection(true, true);
        SetSecurity(path, sec);
        sec = GetSecurity(path);
        foreach (var sid in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                     .Select(r => r.IdentityReference.Value).Where(IsPackageOrCapabilitySid).Distinct().ToList())
            sec.PurgeAccessRules(new SecurityIdentifier(sid));
        SetSecurity(path, sec);
        return (original, wasProtected);
    }

    /// <summary>恢复 <see cref="DetachFromInheritance"/> 之前的状态：重新接上继承，只留下原来就有的显式访问项。目标已不存在时什么也不做。</summary>
    public static void RestoreInheritance(string path, IReadOnlyList<AceRecord> originalExplicit, bool wasProtected)
    {
        if (!Directory.Exists(path) && !File.Exists(path)) return;
        var sec = GetSecurity(path);
        var keep = new Dictionary<AceRecord, int>();
        foreach (var a in originalExplicit.Where(a => !IsPackageOrCapabilitySid(a.Sid))) keep[a] = keep.GetValueOrDefault(a) + 1;
        foreach (var rule in sec.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList())
        {
            var rec = ToRecord(rule);
            if (keep.TryGetValue(rec, out int n) && n > 0) keep[rec] = n - 1;
            else sec.RemoveAccessRuleSpecific(rule);
        }
        if (!wasProtected) sec.SetAccessRuleProtection(false, false);
        SetSecurity(path, sec);
    }

    /// <summary>给已断开继承的目标加上该 SID 的只读访问项（用于“只读”保护规则）。</summary>
    public static void GrantReadOnly(string path, SecurityIdentifier sid)
    {
        var sec = GetSecurity(path);
        sec.AddAccessRule(sec is DirectorySecurity
            ? new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow)
            : new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
        SetSecurity(path, sec);
    }

    /// <summary>该 SID 在路径上是否有显式或继承的允许项（用于界面显示“当前实际生效范围”）。</summary>
    public static bool HasAllowEntry(string path, SecurityIdentifier sid)
    {
        FileSystemSecurity sec = Directory.Exists(path)
            ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access)
            : new FileInfo(path).GetAccessControl(AccessControlSections.Access);
        foreach (FileSystemAccessRule rule in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && rule.IdentityReference.Equals(sid)) return true;
        return false;
    }
}

public static class SandboxLauncher
{
    /// <summary>
    /// 启动并等待一个受控进程。隔离失败时抛出异常，不会悄悄降级为无隔离运行。
    /// </summary>
    public static SandboxResult Run(SandboxSpec spec, CancellationToken cancel = default,
        Action<string>? onStdOutLine = null, Action<string>? onStdErrLine = null)
    {
        if (!Directory.Exists(spec.WorkingDirectory))
            throw new DirectoryNotFoundException($"工作目录不存在: {spec.WorkingDirectory}");

        var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = 1 };
        SafeFileHandle? outRead = null, outWrite = null, errRead = null, errWrite = null, nulIn = null;
        IntPtr attrList = IntPtr.Zero, handleListMem = IntPtr.Zero, capsMem = IntPtr.Zero, secCapsMem = IntPtr.Zero;
        IntPtr containerSidMem = IntPtr.Zero, netSidMem = IntPtr.Zero, envMem = IntPtr.Zero, cmdMem = IntPtr.Zero;
        IntPtr hJob = IntPtr.Zero;
        var pi = new PROCESS_INFORMATION();
        string? containerSidText = null;
        var sw = Stopwatch.StartNew();

        try
        {
            if (!CreatePipe(out outRead, out outWrite, ref sa, 0)) throw new Win32Exception();
            if (!CreatePipe(out errRead, out errWrite, ref sa, 0)) throw new Win32Exception();
            SetHandleInformation(outRead, HANDLE_FLAG_INHERIT, 0);
            SetHandleInformation(errRead, HANDLE_FLAG_INHERIT, 0);
            nulIn = CreateFileW("NUL", GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, ref sa, OPEN_EXISTING, 0, IntPtr.Zero);
            if (nulIn.IsInvalid) throw new Win32Exception();

            bool useContainer = spec.Isolation == IsolationLevel.AppContainer;
            int attrCount = useContainer ? 2 : 1;
            IntPtr size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, attrCount, 0, ref size);
            attrList = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(attrList, attrCount, 0, ref size)) throw new Win32Exception();

            // 只把三个标准句柄交给子进程，其余句柄一律不继承。
            handleListMem = Marshal.AllocHGlobal(IntPtr.Size * 3);
            Marshal.WriteIntPtr(handleListMem, 0, nulIn.DangerousGetHandle());
            Marshal.WriteIntPtr(handleListMem, IntPtr.Size, outWrite.DangerousGetHandle());
            Marshal.WriteIntPtr(handleListMem, IntPtr.Size * 2, errWrite.DangerousGetHandle());
            if (!UpdateProcThreadAttribute(attrList, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handleListMem,
                    new IntPtr(IntPtr.Size * 3), IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception();

            if (useContainer)
            {
                var sid = AppContainerIdentity.Derive(spec.ContainerName);
                containerSidText = sid.Value;
                containerSidMem = SidToNative(sid);
                var sc = new SECURITY_CAPABILITIES { AppContainerSid = containerSidMem };
                if (spec.AllowNetwork)
                {
                    netSidMem = SidToNative(new SecurityIdentifier(AppContainerIdentity.InternetClientCapabilitySid));
                    capsMem = Marshal.AllocHGlobal(Marshal.SizeOf<SID_AND_ATTRIBUTES>());
                    Marshal.StructureToPtr(new SID_AND_ATTRIBUTES { Sid = netSidMem, Attributes = SE_GROUP_ENABLED }, capsMem, false);
                    sc.Capabilities = capsMem;
                    sc.CapabilityCount = 1;
                }
                secCapsMem = Marshal.AllocHGlobal(Marshal.SizeOf<SECURITY_CAPABILITIES>());
                Marshal.StructureToPtr(sc, secCapsMem, false);
                if (!UpdateProcThreadAttribute(attrList, 0, PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES, secCapsMem,
                        new IntPtr(Marshal.SizeOf<SECURITY_CAPABILITIES>()), IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception();
            }

            var si = new STARTUPINFOEX();
            si.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
            si.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
            si.StartupInfo.hStdInput = nulIn.DangerousGetHandle();
            si.StartupInfo.hStdOutput = outWrite.DangerousGetHandle();
            si.StartupInfo.hStdError = errWrite.DangerousGetHandle();
            si.lpAttributeList = attrList;

            envMem = Marshal.StringToHGlobalUni(BuildEnvironmentBlock(spec.Environment));
            cmdMem = Marshal.StringToHGlobalUni(spec.RawArguments != null
                ? BuildCommandLine(spec.Executable, []) + " " + spec.RawArguments
                : BuildCommandLine(spec.Executable, spec.Arguments));

            uint flags = EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT | CREATE_SUSPENDED | CREATE_NO_WINDOW;
            if (!CreateProcessW(null, cmdMem, IntPtr.Zero, IntPtr.Zero, true, flags, envMem, spec.WorkingDirectory, ref si, out pi))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"无法以 {spec.Isolation} 隔离启动 {Path.GetFileName(spec.Executable)}（Win32 错误 {err}）");
            }

            // 向系统确认：这个（仍处于挂起状态的）进程的令牌确实是 AppContainer 令牌。
            // 要求了 AppContainer 却确认不了，就终止进程——不让一个没有隔离的进程跑起来。
            bool tokenIsContainer = QueryIsAppContainer(pi.hProcess);
            if (useContainer && !tokenIsContainer)
            {
                TerminateProcess(pi.hProcess, 1);
                throw new InvalidOperationException("系统没有确认受控进程运行在 AppContainer 里，已终止该进程。");
            }

            hJob = CreateJobObjectW(IntPtr.Zero, null);
            if (hJob == IntPtr.Zero) { int e = Marshal.GetLastWin32Error(); TerminateProcess(pi.hProcess, 1); throw new Win32Exception(e); }
            // 进程此时还是挂起状态。Job 配置失败就终止它，不让一个没有受 Job 约束的进程留下来。
            try { ConfigureJob(hJob, spec); }
            catch (Exception) { TerminateProcess(pi.hProcess, 1); throw; }
            if (!AssignProcessToJobObject(hJob, pi.hProcess))
            {
                int e = Marshal.GetLastWin32Error();
                TerminateProcess(pi.hProcess, 1);
                throw new Win32Exception(e, "无法把受控进程放入 Job Object，已终止该进程");
            }

            // 父进程必须先关掉写端，读线程才能在子进程退出后读到 EOF。
            outWrite.Dispose(); outWrite = null;
            errWrite.Dispose(); errWrite = null;

            var stdout = new OutputCollector(outRead, spec.MaxCapturedOutputChars, onStdOutLine);
            var stderr = new OutputCollector(errRead, spec.MaxCapturedOutputChars, onStdErrLine);
            outRead = null; errRead = null; // 所有权交给收集器
            stdout.Start(); stderr.Start();

            ResumeThread(pi.hThread);

            bool timedOut = false, cancelled = false;
            while (true)
            {
                uint w = WaitForSingleObject(pi.hProcess, 50);
                if (w == WAIT_OBJECT_0) break;
                if (cancel.IsCancellationRequested) { cancelled = true; TerminateJobObject(hJob, 0xC000013A); }
                else if (sw.Elapsed > spec.Timeout) { timedOut = true; TerminateJobObject(hJob, 0x5B4); }
                if (cancelled || timedOut) { WaitForSingleObject(pi.hProcess, 5000); break; }
            }

            GetExitCodeProcess(pi.hProcess, out uint exit);
            // 主进程结束后不留后台子进程：整棵进程树随任务一起结束。
            TerminateJobObject(hJob, 0);
            stdout.Join(3000); stderr.Join(3000);

            var acct = QueryJob<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(hJob, JobObjectBasicAccountingInformation);
            var ext = QueryJob<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(hJob, JobObjectExtendedLimitInformation);
            sw.Stop();

            return new SandboxResult
            {
                ExitCode = unchecked((int)exit),
                StdOut = stdout.Text,
                StdErr = stderr.Text,
                TimedOut = timedOut,
                Cancelled = cancelled,
                Duration = sw.Elapsed,
                CpuTime = TimeSpan.FromTicks(acct.TotalUserTime + acct.TotalKernelTime),
                PeakJobMemoryBytes = (long)ext.PeakJobMemoryUsed.ToUInt64(),
                TotalProcesses = (int)acct.TotalProcesses,
                IsolationApplied = tokenIsContainer ? IsolationLevel.AppContainer : IsolationLevel.JobOnly,
                TokenVerifiedAppContainer = tokenIsContainer,
                ContainerSid = containerSidText,
                OutputTruncated = stdout.Truncated || stderr.Truncated,
            };
        }
        finally
        {
            if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
            if (hJob != IntPtr.Zero) CloseHandle(hJob); // KILL_ON_JOB_CLOSE：句柄关闭即清理残留进程
            if (attrList != IntPtr.Zero) { DeleteProcThreadAttributeList(attrList); Marshal.FreeHGlobal(attrList); }
            foreach (var mem in new[] { handleListMem, capsMem, secCapsMem, containerSidMem, netSidMem, envMem, cmdMem })
                if (mem != IntPtr.Zero) Marshal.FreeHGlobal(mem);
            outRead?.Dispose(); outWrite?.Dispose(); errRead?.Dispose(); errWrite?.Dispose(); nulIn?.Dispose();
        }
    }

    private static bool QueryIsAppContainer(IntPtr hProcess)
    {
        if (!OpenProcessToken(hProcess, TOKEN_QUERY, out IntPtr token)) return false;
        try { return GetTokenInformation(token, TokenIsAppContainer, out uint value, sizeof(uint), out _) && value != 0; }
        finally { CloseHandle(token); }
    }

    private static void ConfigureJob(IntPtr hJob, SandboxSpec spec)
    {
        var ext = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        ext.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION;
        if (spec.MaxActiveProcesses is int n)
        {
            ext.BasicLimitInformation.LimitFlags |= JOB_OBJECT_LIMIT_ACTIVE_PROCESS;
            ext.BasicLimitInformation.ActiveProcessLimit = (uint)n;
        }
        if (spec.JobMemoryLimitBytes is long m)
        {
            ext.BasicLimitInformation.LimitFlags |= JOB_OBJECT_LIMIT_JOB_MEMORY;
            ext.JobMemoryLimit = new UIntPtr((ulong)m);
        }
        SetJob(hJob, JobObjectExtendedLimitInformation, ext);

        // 受控进程不能读写剪贴板、不能改系统参数或显示设置、不能注销或关机。
        var ui = new JOBOBJECT_BASIC_UI_RESTRICTIONS
        {
            UIRestrictionsClass = JOB_OBJECT_UILIMIT_HANDLES | JOB_OBJECT_UILIMIT_READCLIPBOARD | JOB_OBJECT_UILIMIT_WRITECLIPBOARD
                | JOB_OBJECT_UILIMIT_SYSTEMPARAMETERS | JOB_OBJECT_UILIMIT_DISPLAYSETTINGS | JOB_OBJECT_UILIMIT_GLOBALATOMS
                | JOB_OBJECT_UILIMIT_DESKTOP | JOB_OBJECT_UILIMIT_EXITWINDOWS,
        };
        SetJob(hJob, JobObjectBasicUIRestrictions, ui);
    }

    private static void SetJob<T>(IntPtr hJob, int infoClass, T info) where T : struct
    {
        int len = Marshal.SizeOf<T>();
        IntPtr mem = Marshal.AllocHGlobal(len);
        try
        {
            Marshal.StructureToPtr(info, mem, false);
            if (!SetInformationJobObject(hJob, infoClass, mem, (uint)len)) throw new Win32Exception();
        }
        finally { Marshal.FreeHGlobal(mem); }
    }

    private static T QueryJob<T>(IntPtr hJob, int infoClass) where T : struct
    {
        int len = Marshal.SizeOf<T>();
        IntPtr mem = Marshal.AllocHGlobal(len);
        try
        {
            return QueryInformationJobObject(hJob, infoClass, mem, (uint)len, IntPtr.Zero) ? Marshal.PtrToStructure<T>(mem) : default;
        }
        finally { Marshal.FreeHGlobal(mem); }
    }

    private static IntPtr SidToNative(SecurityIdentifier sid)
    {
        byte[] bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        IntPtr mem = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, mem, bytes.Length);
        return mem;
    }

    internal static string BuildEnvironmentBlock(IReadOnlyDictionary<string, string> env)
    {
        var sb = new StringBuilder();
        foreach (var kv in env.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (kv.Key.Length == 0 || kv.Key.Contains('=') || kv.Key.Contains('\0') || kv.Value.Contains('\0'))
                throw new ArgumentException($"环境变量名或值不合法: {kv.Key}");
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        }
        sb.Append('\0');
        return sb.ToString();
    }

    /// <summary>按 Windows C 运行时的规则逐个引用参数。参数始终以数组传入，不经过 shell 拼接。</summary>
    internal static string BuildCommandLine(string exe, IReadOnlyList<string> args)
    {
        var sb = new StringBuilder();
        AppendArg(sb, exe);
        foreach (var a in args) { sb.Append(' '); AppendArg(sb, a); }
        return sb.ToString();
    }

    private static void AppendArg(StringBuilder sb, string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0) { sb.Append(arg); return; }
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"') { sb.Append('\\', backslashes * 2 + 1); sb.Append('"'); }
            else { sb.Append('\\', backslashes); sb.Append(c); }
            backslashes = 0;
        }
        sb.Append('\\', backslashes * 2);
        sb.Append('"');
    }

    private sealed class OutputCollector(SafeFileHandle handle, int maxChars, Action<string>? onLine)
    {
        private readonly StringBuilder _sb = new();
        private Thread? _thread;
        public bool Truncated { get; private set; }
        public string Text { get { lock (_sb) return _sb.ToString(); } }

        private const int MaxLineChars = 16 * 1024;

        public void Start()
        {
            _thread = new Thread(Pump) { IsBackground = true, Name = "AgentGuard.OutputCollector" };
            _thread.Start();
        }

        public void Join(int ms) => _thread?.Join(ms);

        private void Pump()
        {
            try
            {
                using var fs = new FileStream(handle, FileAccess.Read, 4096, false);
                using var reader = new StreamReader(fs, new UTF8Encoding(false, false));
                // 不用 ReadLine：受控进程输出一行极长的内容时，ReadLine 会把整行攒在内存里。这里每行最多保留 MaxLineChars 个字符。
                var buf = new char[4096];
                var cur = new StringBuilder();
                void Emit()
                {
                    string line = cur.ToString();
                    cur.Clear();
                    lock (_sb)
                    {
                        if (_sb.Length + line.Length + 1 <= maxChars) _sb.Append(line).Append('\n');
                        else Truncated = true;
                    }
                    try { onLine?.Invoke(line); } catch { /* 回调异常不影响任务 */ }
                }
                int n;
                while ((n = reader.Read(buf, 0, buf.Length)) > 0)
                {
                    for (int i = 0; i < n; i++)
                    {
                        char c = buf[i];
                        if (c == '\n') Emit();
                        else if (c != '\r') { cur.Append(c); if (cur.Length >= MaxLineChars) Emit(); }
                    }
                }
                if (cur.Length > 0) Emit();
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }
    }
}
