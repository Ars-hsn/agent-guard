using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using AgentGuard.Core;

namespace AgentGuard.Runner.Mcp;

/// <summary>管道名称。每个数据目录一个，名称由数据目录路径推导，所以不同的数据目录互不相干。</summary>
public static class McpPipe
{
    public const string HelloPrefix = "agentguard-mcp/1";

    public static string NameFor(GuardHome home)
    {
        string root = (PathGuard.Normalize(home.Root) ?? home.Root).ToLowerInvariant();
        return "AgentGuard.mcp." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root)))[..16].ToLowerInvariant();
    }
}

/// <summary>
/// 桌面程序里的代理接入点：一个只对当前 Windows 用户开放的本机命名管道。
/// `agentguard-cli mcp` 是外部代理启动的那个小程序，它只负责把代理的标准输入输出转接到这里；
/// 策略、授权窗口、隔离和审计全部在桌面程序这一个进程里。用户结束代理的任务（授权窗口里取消整个任务、
/// 任务页结束任务、紧急停止）时，这条连接随之断开，不会悄悄换个新任务继续。
///
/// 不监听任何网络端口。管道不接受其他用户的连接。连进来的一方被当作不可信的代理：
/// 它只能发起工具调用，不能批准任何东西。
/// </summary>
public sealed class McpHost : IDisposable
{
    public const int MaxSessions = 8;
    /// <summary>一行消息的上限（字符）。fs_write 的内容在这一行里，所以不能太小。</summary>
    internal const int MaxLineChars = 2 * 1024 * 1024;
    /// <summary>每个会话同时在处理的消息数。满了就暂停读取，让代理那边的写入阻塞（背压），内存不会无限增长。</summary>
    internal const int MaxInFlightPerSession = 16;
    /// <summary>握手前（还没发自我介绍那一行）的连接数上限与超时，防止空连接占满管道实例。</summary>
    internal const int MaxPendingHandshakes = 8;
    internal static TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);
    /// <summary>写一条应答的超时：代理一直不读应答时断开它，而不是让应答在内存里越积越多。</summary>
    internal static TimeSpan WriteTimeout = TimeSpan.FromSeconds(30);
    private int _pendingHandshakes;

    private readonly GuardRuntime _rt;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<McpSession> _sessions = [];
    private readonly Dictionary<string, CancellationTokenSource> _connections = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private Mutex? _single;
    private bool _ownsSingle;
    private Task? _loop;

    public string PipeName { get; }
    public bool Running { get; private set; }
    /// <summary>没有运行时的原因（例如同一个数据目录已经有另一个 Agent Guard 进程在提供接入）。</summary>
    public string Detail { get; private set; } = "尚未启动";
    public event Action? SessionsChanged;

    public IReadOnlyList<McpSession> Sessions { get { lock (_lock) return _sessions.ToList(); } }

    public McpHost(GuardRuntime rt)
    {
        _rt = rt;
        PipeName = McpPipe.NameFor(rt.Home);
    }

    public bool Start()
    {
        if (Running) return true;
        try
        {
            // 同一个数据目录只允许一个进程提供接入，否则连接会被随机分到两个进程，各管各的任务。
            _single = new Mutex(false, @"Local\" + PipeName + ".host");
            try { _ownsSingle = _single.WaitOne(0); }
            catch (AbandonedMutexException) { _ownsSingle = true; }
            if (!_ownsSingle)
            {
                Detail = "同一个数据目录已经有另一个 Agent Guard 窗口在提供代理接入，本窗口不重复提供。";
                return false;
            }
            // 第一个实例要求“首个实例”：管道名已被别的进程（可能是冒充者）占用时，不启动，如实显示。
            NamedPipeServerStream first;
            try { first = CreateServer(firstInstance: true); }
            catch (UnauthorizedAccessException)
            {
                Detail = "代理接入点没有启动：同名管道已被另一个进程占用。请关闭其他 Agent Guard 窗口后重开；如果没有别的 Agent Guard 在运行，说明有其他程序占用了这个名字。";
                return false;
            }
            catch (IOException)
            {
                Detail = "代理接入点没有启动：同名管道已被另一个进程占用。请关闭其他 Agent Guard 窗口后重开；如果没有别的 Agent Guard 在运行，说明有其他程序占用了这个名字。";
                return false;
            }
            Running = true;
            Detail = "正在等待代理连接（本机命名管道，只对当前 Windows 用户开放）";
            _loop = Task.Run(() => AcceptLoop(first));
            return true;
        }
        catch (Exception ex)
        {
            Detail = "代理接入点没有启动：" + ex.Message;
            return false;
        }
    }

    private NamedPipeServerStream CreateServer(bool firstInstance = false) =>
        new(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | (firstInstance ? PipeOptions.FirstPipeInstance : PipeOptions.None));

    private async Task AcceptLoop(NamedPipeServerStream first)
    {
        NamedPipeServerStream? server = first;
        int failures = 0;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                server ??= CreateServer();
                await server.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                var connected = server;
                server = null;
                failures = 0;
                _ = Task.Run(() => Serve(connected));
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // 建不出新的管道实例（例如实例数被占满）时不退出，带退避地一直重试，并如实显示状态。
                try { server?.Dispose(); } catch (Exception) { }
                server = null;
                failures++;
                Detail = "代理接入点暂时无法接受新连接，正在重试：" + ex.Message;
                try { await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(30_000, 250 * (1 << Math.Min(failures, 7)))), _stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }
            if (failures == 0 && Detail.StartsWith("代理接入点暂时", StringComparison.Ordinal)) Detail = "正在等待代理连接（本机命名管道，只对当前 Windows 用户开放）";
        }
        try { server?.Dispose(); } catch (Exception) { }
        Running = false;
        Detail = "已停止";
    }

    private async Task Serve(NamedPipeServerStream pipe)
    {
        McpSession? session = null;
        using var conn = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        try
        {
            using var pipeOwner = pipe;
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 16 * 1024, leaveOpen: true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 16 * 1024, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            var writeLock = new SemaphoreSlim(1, 1);

            // 第一行是转接程序的自我介绍：只带一个工作区名称。用哪个权限模板由工作区自己的设置决定，连接方不能选。
            // 握手有超时，握手前的连接数有上限：不发自我介绍的空连接不能占住管道。
            string? hello;
            if (Interlocked.Increment(ref _pendingHandshakes) > MaxPendingHandshakes) { Interlocked.Decrement(ref _pendingHandshakes); return; }
            try
            {
                using var hs = CancellationTokenSource.CreateLinkedTokenSource(conn.Token);
                hs.CancelAfter(HandshakeTimeout);
                hello = await ReadLineAsync(reader, hs.Token, 1024).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            finally { Interlocked.Decrement(ref _pendingHandshakes); }
            if (hello == null || !hello.StartsWith(McpPipe.HelloPrefix + " ", StringComparison.Ordinal)) return;
            string workspaceRef = hello[(McpPipe.HelloPrefix.Length + 1)..].Trim();

            lock (_lock)
            {
                if (_sessions.Count >= MaxSessions)
                {
                    session = null;
                }
                else
                {
                    session = new McpSession(_rt, workspaceRef);
                    _sessions.Add(session);
                    _connections[session.SessionId] = conn;
                    // 用户结束了这个会话的任务：断开连接（代理那边看到连接中断），不再接受它的调用。
                    session.StoppedByUser += s => Disconnect(s.SessionId);
                }
            }
            if (session == null)
            {
                Safe(() => _rt.Audit.Append(new AuditEvent
                {
                    Type = AuditTypes.AgentRefused, Result = "refused", Enforcement = EnforcementKind.BrokerEnforced.ToString(),
                    Summary = $"拒绝一个 MCP 连接：已有 {MaxSessions} 个代理连着",
                }));
                await writer.WriteLineAsync(McpSession.Error(null, -32000, $"Agent Guard: too many agent connections (max {MaxSessions}).")).ConfigureAwait(false);
                return;
            }
            session.LogOpened();
            SessionsChanged?.Invoke();

            var inFlight = new SemaphoreSlim(MaxInFlightPerSession, MaxInFlightPerSession);
            while (!conn.IsCancellationRequested)
            {
                // 先占一个在途名额再读下一行：满了就不读，代理那边的写入会阻塞。
                await inFlight.WaitAsync(conn.Token).ConfigureAwait(false);
                string? line;
                try { line = await ReadLineAsync(reader, conn.Token).ConfigureAwait(false); }
                catch { inFlight.Release(); throw; }
                if (line == null) { inFlight.Release(); break; }
                if (line.Length == 0) { inFlight.Release(); continue; }
                var s = session;
                // 每条消息各自处理：等待用户确认的调用不会挡住后面的 ping 或取消通知。
                _ = Task.Run(async () =>
                {
                    try
                    {
                        string? reply = await s.HandleAsync(line, conn.Token).ConfigureAwait(false);
                        if (reply == null) return;
                        await writeLock.WaitAsync(conn.Token).ConfigureAwait(false);
                        try
                        {
                            using var wt = CancellationTokenSource.CreateLinkedTokenSource(conn.Token);
                            wt.CancelAfter(WriteTimeout);
                            await writer.WriteLineAsync(reply.AsMemory(), wt.Token).ConfigureAwait(false);
                        }
                        catch (Exception)
                        {
                            // 写不出去（代理不读或连接已断）：断开，不再积压。
                            try { conn.Cancel(); } catch (ObjectDisposedException) { }
                        }
                        finally { writeLock.Release(); }
                    }
                    catch (Exception) { }
                    finally { try { inFlight.Release(); } catch (ObjectDisposedException) { } }
                });
            }
        }
        catch (Exception) { }
        finally
        {
            if (session != null)
            {
                lock (_lock) { _sessions.Remove(session); _connections.Remove(session.SessionId); }
                session.Dispose();
                try { SessionsChanged?.Invoke(); } catch (Exception) { }
            }
        }
    }

    private static void Safe(Action a) { try { a(); } catch (Exception) { } }

    /// <summary>读一行；超过长度上限或连接结束返回 null。</summary>
    internal static async Task<string?> ReadLineAsync(TextReader reader, CancellationToken cancel, int maxChars = MaxLineChars)
    {
        var sb = new StringBuilder();
        var buf = new char[1];
        while (true)
        {
            int n = await reader.ReadAsync(buf.AsMemory(0, 1), cancel).ConfigureAwait(false);
            if (n == 0) return sb.Length == 0 ? null : sb.ToString();
            char c = buf[0];
            if (c == '\n') return sb.ToString();
            if (c == '\r') continue;
            if (sb.Length >= maxChars) return null;
            sb.Append(c);
        }
    }

    /// <summary>断开一个会话（界面上的“断开”按钮）。它的任务随之结束，授权随之撤销。</summary>
    public void Disconnect(string sessionId)
    {
        McpSession? s;
        CancellationTokenSource? conn;
        lock (_lock)
        {
            s = _sessions.FirstOrDefault(x => x.SessionId == sessionId);
            _connections.TryGetValue(sessionId, out conn);
        }
        s?.Dispose();
        // 取消这条连接的读取：管道随之关闭，转接程序那边会看到连接结束。
        try { conn?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        try { _stop.Cancel(); } catch (Exception) { }
        List<McpSession> all;
        lock (_lock) { all = _sessions.ToList(); _sessions.Clear(); }
        foreach (var s in all) { try { s.Dispose(); } catch (Exception) { } }
        try { _loop?.Wait(1000); } catch (Exception) { }
        if (_ownsSingle) { try { _single?.ReleaseMutex(); } catch (Exception) { } }
        _single?.Dispose();
        Running = false;
        Detail = "已停止";
    }
}
