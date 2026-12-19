using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentGuard.Core;

namespace AgentGuard.Runner.Mcp;

/// <summary>
/// 一个外部 AI 代理经 MCP（Model Context Protocol）连进来的会话。
/// 代理发来的每一次 tools/call 都变成一次普通的工具代理调用：同样的策略判定、同样的授权窗口、
/// 同样的 AppContainer 隔离、同样的审计。代理发来的任何文字都只是参数，不能充当授权。
///
/// 这里约束的只是“经过 Agent Guard 的工具调用”。代理自带的终端、文件编辑等内置工具不经过这里，
/// 不受约束——要靠代理自己的设置把它们关掉或收紧。
/// </summary>
public sealed class McpSession : IDisposable
{
    public const string ServerName = "agent-guard";
    private static readonly string[] SupportedVersions = ["2025-06-18", "2025-03-26", "2024-11-05"];
    private const int MaxOutputChars = 60_000;
    private const int MaxConcurrentCalls = 4;

    private sealed record Param(string Name, string Description, bool Required = true);
    private sealed record McpTool(string Name, string ToolId, string Description, Param[] Params);

    // 工具名只用字母、数字、下划线：不少 MCP 客户端不接受带点的名字。
    private static readonly McpTool[] Tools =
    [
        new("fs_read", ToolIds.FsRead, "Read a text file (max 512 KB) inside the governed workspace.",
            [new("path", "File path relative to the workspace root.")]),
        new("fs_list", ToolIds.FsList, "List the entries of a directory inside the governed workspace.",
            [new("path", "Directory path relative to the workspace root. Use \".\" for the root.")]),
        new("fs_write", ToolIds.FsWrite, "Create or overwrite a text file inside the governed workspace. Parent directories are created.",
            [new("path", "File path relative to the workspace root."), new("content", "The complete new content of the file.")]),
        new("fs_delete", ToolIds.FsDelete, "Delete a file or a directory inside the governed workspace. Deleting a directory is recursive and asks the user for confirmation.",
            [new("path", "Path relative to the workspace root.")]),
        new("dotnet_build", ToolIds.DotnetBuild, "Run `dotnet build` on a project inside the sandbox. No network access, so packages must already be restored.",
            [new("project", "Path to a .csproj or .sln, relative to the workspace root.")]),
        new("dotnet_test", ToolIds.DotnetTest, "Build a console test project and run it inside the sandbox; the exit code is the result. Test frameworks that need a package restore are not available offline.",
            [new("project", "Path to the test .csproj, relative to the workspace root.")]),
        new("dotnet_run", ToolIds.DotnetRun, "Run an already built .NET assembly (.dll) inside the sandbox.",
            [new("assembly", "Path to the .dll, relative to the workspace root."), new("args", "Command line arguments.", Required: false)]),
        new("python_run", ToolIds.PythonRun, "Run a Python script inside the sandbox.",
            [new("script", "Path to the .py file, relative to the workspace root."), new("args", "Command line arguments.", Required: false)]),
        new("python_unittest", ToolIds.PythonUnittest, "Run `python -m unittest discover` in a directory inside the sandbox.",
            [new("directory", "Directory relative to the workspace root. Defaults to the root.", Required: false)]),
        new("shell_exec", ToolIds.ShellExec, "Run a cmd.exe command line inside the sandbox, with the workspace root as the working directory. The sandbox cannot read files outside the workspace, cannot see the user's environment variables and has no network unless the workspace's permission profile allows it.",
            [new("command", "The command line.")]),
    ];

    private const string StatusTool = "guard_status";

    private readonly GuardRuntime _rt;
    private readonly string _workspaceRef;
    private readonly SemaphoreSlim _callSlots = new(MaxConcurrentCalls, MaxConcurrentCalls);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _running = new(StringComparer.Ordinal);
    private readonly object _taskLock = new();
    private string? _taskId;
    private string? _selfEndedTaskId;     // 本会话自己结束的任务（换模板、断开），不算用户停止
    private string? _stoppedReason;        // 用户结束了本会话的任务：之后的调用一律拒绝，连接随即断开
    private HashSet<string>? _revokedTools; // 用户在任务运行中收回的工具，换任务时带过去
    private bool _writeRevoked;
    private bool _connectLogged;
    private bool _nameSet;
    private bool _disposed;
    private int _calls;

    /// <summary>用户结束了这个会话的任务（授权窗口里“取消整个任务”、任务页结束任务、紧急停止）。主机据此断开连接。</summary>
    public event Action<McpSession>? StoppedByUser;
    public string? StoppedReason { get { lock (_taskLock) return _stoppedReason; } }

    public string SessionId { get; } = "mcp-" + Guid.NewGuid().ToString("N")[..8];
    public string ClientName { get; private set; } = "未说明名称的代理";
    public string ClientVersion { get; private set; } = "";
    public string WorkspaceRef => _workspaceRef;
    public DateTimeOffset ConnectedAt { get; }
    public int Calls => Volatile.Read(ref _calls);
    public string? TaskId { get { lock (_taskLock) return _taskId; } }

    public McpSession(GuardRuntime rt, string workspaceRef)
    {
        _rt = rt;
        _workspaceRef = workspaceRef ?? "";
        ConnectedAt = rt.Clock.Now;
        _rt.Tasks.TaskChanged += OnTaskChanged;
    }

    /// <summary>主机在握手成功时调用：连接一建立就记录，不等代理发 initialize。</summary>
    public void LogOpened() => LogConnected();

    private void OnTaskChanged(TaskSession t, string what)
    {
        if (what != "ended") return;
        bool stop = false;
        lock (_taskLock)
        {
            if (_disposed || t.TaskId != _taskId || t.TaskId == _selfEndedTaskId) return;
            // 到期是时间到了，不是用户的决定：下次调用换新任务（带上已收回的权限）。其余结束方式都视为用户叫停。
            if (t.State == TaskState.Expired) return;
            _stoppedReason = $"The user ended this connection's task in Agent Guard ({t.EndReason}). Further calls on this connection are refused.";
            stop = true;
        }
        if (stop) Safe(() => StoppedByUser?.Invoke(this));
    }

    /// <summary>处理一行 JSON-RPC。请求返回一行应答；通知返回 null。永不抛出。</summary>
    public async Task<string?> HandleAsync(string line, CancellationToken cancel = default)
    {
        JsonNode? idNode = null;
        try
        {
            JsonNode? msg;
            try { msg = JsonNode.Parse(line); }
            catch (JsonException) { return Error(null, -32700, "Parse error"); }
            if (msg is not JsonObject o) return Error(null, -32600, "Invalid Request: a JSON object is expected (batches are not supported)");
            idNode = o["id"]?.DeepClone();
            if (o["method"] is not JsonValue mv || !mv.TryGetValue<string>(out var method))
                return idNode == null ? null : Error(idNode, -32600, "Invalid Request: method is missing");
            var p = o["params"] as JsonObject;
            bool isNotification = !o.ContainsKey("id");

            // 没有 id 的消息是通知：不应答。对需要应答的方法发通知没有意义，直接忽略。
            if (isNotification && method is "initialize" or "ping" or "tools/list" or "tools/call") return null;
            switch (method)
            {
                case "initialize":
                    return Result(idNode, Initialize(p));
                case "ping":
                    return Result(idNode, new JsonObject());
                case "tools/list":
                    return Result(idNode, new JsonObject { ["tools"] = ListTools() });
                case "tools/call":
                    return Result(idNode, await CallToolAsync(idNode, p, cancel).ConfigureAwait(false));
                case "notifications/cancelled":
                    if (p?["requestId"] is { } rid && _running.TryGetValue(rid.ToJsonString(), out var cts)) { try { cts.Cancel(); } catch (ObjectDisposedException) { } }
                    return null;
                case "resources/list":
                    return Result(idNode, new JsonObject { ["resources"] = new JsonArray() });
                case "prompts/list":
                    return Result(idNode, new JsonObject { ["prompts"] = new JsonArray() });
                default:
                    if (isNotification || method.StartsWith("notifications/", StringComparison.Ordinal)) return null;
                    return Error(idNode, -32601, "Method not found: " + method);
            }
        }
        catch (OperationCanceledException) { return idNode == null ? null : Error(idNode, -32800, "Request cancelled"); }
        catch (Exception ex) { return idNode == null ? null : Error(idNode, -32603, "Internal error: " + ex.GetType().Name); }
    }

    private JsonObject Initialize(JsonObject? p)
    {
        string requested = p?["protocolVersion"] is JsonValue pv && pv.TryGetValue<string>(out var rv) ? rv : "";
        // 名字只认第一次 initialize：之后再改名不会改变审计记录和授权窗口里的称呼。
        if (!_nameSet && p?["clientInfo"] is JsonObject ci)
        {
            _nameSet = true;
            ClientName = Clean(ci["name"] is JsonValue nv && nv.TryGetValue<string>(out var n) ? n : null, 48) ?? ClientName;
            ClientVersion = Clean(ci["version"] is JsonValue vv && vv.TryGetValue<string>(out var v) ? v : null, 24) ?? "";
            Safe(() => _rt.Audit.Append(new AuditEvent
            {
                Type = AuditTypes.AgentConnected, AgentId = SessionId, Result = "identified", Enforcement = EnforcementKind.BrokerEnforced.ToString(),
                Summary = $"MCP 会话 {SessionId} 自报名称：{ClientName} {ClientVersion}（代理自报，未核实）".TrimEnd(),
            }));
        }
        LogConnected();
        return new JsonObject
        {
            ["protocolVersion"] = SupportedVersions.Contains(requested) ? requested : SupportedVersions[0],
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = ServerName, ["title"] = "Agent Guard", ["version"] = ProductInfo.Version },
            ["instructions"] =
                "Agent Guard runs these tools under a local permission policy. File tools are limited to one governed workspace; " +
                "process tools run inside a Windows AppContainer sandbox. A result that starts with [agent-guard] and says executed=false " +
                "means the operation did not happen; do not retry it in another way. Some operations open a confirmation window for the user — " +
                "only the user can approve there. Call guard_status to see the workspace and what is allowed.",
        };
    }

    private JsonArray ListTools()
    {
        var arr = new JsonArray();
        var profile = ResolveWorkspace(out _) is { } ws ? _rt.Profiles.Find(ws.DefaultProfileId) : null;
        foreach (var t in Tools)
        {
            // 模板里没有的工具不列出来（列出来代理也用不了）。找不到工作区或模板时全部列出，调用时会得到解释。
            if (profile != null && !profile.Tools.Contains(t.ToolId)) continue;
            var props = new JsonObject();
            var required = new JsonArray();
            foreach (var prm in t.Params)
            {
                props[prm.Name] = new JsonObject { ["type"] = "string", ["description"] = prm.Description };
                if (prm.Required) required.Add(prm.Name);
            }
            arr.Add(new JsonObject
            {
                ["name"] = t.Name, ["description"] = t.Description,
                ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = required },
            });
        }
        arr.Add(new JsonObject
        {
            ["name"] = StatusTool,
            ["description"] = "Show which workspace this connection is bound to, the permission profile, whether the sandbox is available and what the tools may do.",
            ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
        });
        return arr;
    }

    private async Task<JsonObject> CallToolAsync(JsonNode? idNode, JsonObject? p, CancellationToken cancel)
    {
        string name = p?["name"] is JsonValue nv && nv.TryGetValue<string>(out var nm) ? nm : "";
        if (name == StatusTool) return Text(Status(), isError: false);
        var tool = Tools.FirstOrDefault(t => t.Name == name);
        if (tool == null) return Text($"[agent-guard] executed=false\nUnknown tool: {Clean(name, 64)}", isError: true);

        var args = new Dictionary<string, string>(StringComparer.Ordinal);
        if (p?["arguments"] is JsonObject ao)
        {
            foreach (var prm in tool.Params)
            {
                // 只取声明过的参数，其余一律忽略（包括任何自称“已获授权”的字段）。
                if (ao[prm.Name] is not { } v) continue;
                args[prm.Name] = v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : v.ToJsonString();
            }
        }
        foreach (var prm in tool.Params)
            if (prm.Required && !args.ContainsKey(prm.Name))
                return Text($"[agent-guard] executed=false\nMissing required argument: {prm.Name}", isError: true);

        var (task, problem) = EnsureTask();
        if (task == null) return Text("[agent-guard] executed=false\n" + problem, isError: true);

        string key = idNode?.ToJsonString() ?? Guid.NewGuid().ToString("N");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        if (!_running.TryAdd(key, cts))
            return Text("[agent-guard] executed=false\nAnother request with the same id is still running on this connection.", isError: true);
        await _callSlots.WaitAsync(cts.Token).ConfigureAwait(false);
        try
        {
            Interlocked.Increment(ref _calls);
            var r = await _rt.Broker.InvokeAsync(task.TaskId, new ToolCall(tool.ToolId, args), cts.Token).ConfigureAwait(false);
            return Text(Describe(r), isError: !(r.Executed && r.Success));
        }
        finally
        {
            _callSlots.Release();
            _running.TryRemove(key, out _);
        }
    }

    /// <summary>把工具代理的结果写成给代理看的文字。第一行固定是机器可读的结论。</summary>
    private static string Describe(ToolResult r)
    {
        var d = r.Decision;
        var sb = new StringBuilder();
        sb.Append("[agent-guard] decision=").Append(d.Decision).Append(" rule=").Append(d.RuleId)
          .Append(" executed=").Append(r.Executed ? "true" : "false");
        if (r.ExitCode is { } code) sb.Append(" exit_code=").Append(code);
        if (r.Faulted) sb.Append(" faulted=true");
        sb.Append('\n');
        if (!r.Executed)
        {
            sb.Append(string.IsNullOrWhiteSpace(d.UserMessage) ? d.Reason : d.UserMessage).Append('\n');
            if (r.ApprovalRequested) sb.Append("The user was asked in the Agent Guard window and did not approve. Do not retry this operation.\n");
            if (!string.IsNullOrWhiteSpace(r.Error)) sb.Append(r.Error).Append('\n');
            return sb.ToString();
        }
        if (!string.IsNullOrEmpty(r.Output)) sb.Append(Limit(r.Output)).Append('\n');
        if (!string.IsNullOrEmpty(r.Error)) sb.Append("[stderr / error]\n").Append(Limit(r.Error)).Append('\n');
        if (string.IsNullOrEmpty(r.Output) && string.IsNullOrEmpty(r.Error)) sb.Append(r.Success ? "ok\n" : "failed\n");
        return sb.ToString();
    }

    private static string Limit(string s) =>
        s.Length <= MaxOutputChars ? s : s[..MaxOutputChars] + $"\n[agent-guard] output truncated: {s.Length - MaxOutputChars} more characters not shown";

    private string Status()
    {
        var ws = ResolveWorkspace(out string? problem);
        var sb = new StringBuilder("[agent-guard] status\n");
        if (ws == null || !ws.AllowAgentConnections)
        {
            // 未开放的工作区不透露路径和模板，也不区分“不存在”和“未开放”。
            sb.Append("unavailable: this connection is not bound to a workspace that accepts agent connections. The user can enable \"允许 AI 代理连接\" for a workspace in the Agent Guard window (Workspaces).\n");
            return sb.ToString();
        }
        string? stopped = StoppedReason;
        if (stopped != null) sb.Append("stopped: ").Append(stopped).Append('\n');
        var profile = _rt.Profiles.Find(ws.DefaultProfileId);
        sb.Append("workspace: ").Append(ws.Name).Append(" (").Append(ws.Id).Append(")\n");
        sb.Append("workspace_root: ").Append(ws.Root).Append('\n');
        sb.Append("agent_connections_allowed: ").Append(ws.AllowAgentConnections ? "yes" : "no — the user has to enable it in Agent Guard → Workspaces").Append('\n');
        sb.Append("permission_profile: ").Append(profile == null ? ws.DefaultProfileId + " (missing)" : $"{profile.Name} ({profile.Id})").Append('\n');
        sb.Append("sandbox: ").Append(_rt.Isolation.AppContainerAvailable
            ? "available — process tools run in a Windows AppContainer"
            : "not enabled — process tools will not start until the user enables isolation in Agent Guard → Settings").Append('\n');
        if (profile != null)
        {
            sb.Append("network_for_sandboxed_processes: ").Append(profile.AllowNetwork ? "allowed by profile" : "blocked").Append('\n');
            sb.Append("tools_in_profile: ").Append(string.Join(", ", Tools.Where(t => profile.Tools.Contains(t.ToolId)).Select(t => t.Name))).Append('\n');
        }
        sb.Append("policy_loaded: ").Append(_rt.Profiles.Health.Loaded ? "yes" : "no — every operation is refused until the policy loads").Append('\n');
        sb.Append("note: paths are relative to workspace_root; anything outside it, and credential-like files inside it, are refused.\n");
        return sb.ToString();
    }

    private Workspace? ResolveWorkspace(out string? problem)
    {
        problem = null;
        var ws = _rt.Workspaces.FindByNameOrId(_workspaceRef);
        if (ws == null)
            problem = string.IsNullOrWhiteSpace(_workspaceRef)
                ? "No workspace was named. Start the server with: agentguard-cli mcp --workspace <name>"
                : $"Workspace \"{Clean(_workspaceRef, 64)}\" does not exist in Agent Guard. Create or import it in the Agent Guard window (Workspaces).";
        return ws;
    }

    /// <summary>取得当前会话的任务；没有、已结束或已过期就新建一个（旧任务的授权不会带过来）。</summary>
    private (TaskSession? Task, string Problem) EnsureTask()
    {
        var ws = ResolveWorkspace(out string? problem);
        if (ws == null) { LogRefused(problem!); return (null, problem!); }
        if (!ws.AllowAgentConnections)
        {
            string msg = $"Workspace \"{ws.Name}\" does not accept agent connections. The user has to turn on \"允许 AI 代理连接\" for it in the Agent Guard window (Workspaces). This cannot be changed from here.";
            LogRefused("工作区没有开启代理接入：" + ws.Name);
            return (null, msg);
        }
        var currentProfile = _rt.Profiles.Find(ws.DefaultProfileId);
        lock (_taskLock)
        {
            if (_disposed) return (null, "The connection is closed.");
            if (_stoppedReason != null) return (null, _stoppedReason);
            if (_taskId != null && _rt.Tasks.Find(_taskId) is { } existing)
            {
                var state = _rt.Tasks.Refresh(existing);
                if (state == TaskState.Active)
                {
                    // 模板按快照生效：工作区换了模板，或模板内容被重新加载过，就换新任务，免得按旧规则继续执行。
                    if (existing.Workspace.Id == ws.Id && Equals(existing.Profile, currentProfile)) return (existing, "");
                    RememberReductions(existing);
                    _selfEndedTaskId = existing.TaskId;
                    try { _rt.Tasks.End(existing.TaskId, TaskState.Completed, "工作区设置或权限模板已变更，MCP 会话换用新任务"); } catch (Exception) { }
                }
                else if (state == TaskState.Expired) RememberReductions(existing);
                else if (existing.TaskId != _selfEndedTaskId)
                {
                    // 任务被用户结束（取消、结束、紧急停止）：不悄悄重开。
                    _stoppedReason ??= $"The user ended this connection's task in Agent Guard ({existing.EndReason}). Further calls on this connection are refused.";
                    return (null, _stoppedReason);
                }
            }
            try
            {
                var agent = new AgentIdentity { Id = SessionId, DisplayName = ClientName + "（经 MCP 接入，名称为代理自报）", Kind = AgentKind.External };
                var t = _rt.StartTask(ws, ws.DefaultProfileId, agent, $"外部代理 {ClientName} 的 MCP 会话");
                _taskId = t.TaskId;
                // 用户之前在这个会话里收回的权限，换了任务也继续收回。
                if (_revokedTools != null) foreach (var tool in _revokedTools) _rt.Tasks.RevokeTool(t.TaskId, tool);
                if (_writeRevoked) _rt.Tasks.RevokeWrite(t.TaskId);
                return (t, "");
            }
            catch (Exception ex)
            {
                _taskId = null;
                return (null, "Agent Guard could not start a task for this connection: " + ex.Message);
            }
        }
    }

    /// <summary>记下用户在旧任务上做过的收窄（收回的工具、收回的写入）。</summary>
    private void RememberReductions(TaskSession old)
    {
        var full = old.Profile.ToScope(old.Workspace.Root);
        foreach (var tool in full.Tools.Where(t => !old.Scope.Tools.Contains(t))) (_revokedTools ??= new(StringComparer.Ordinal)).Add(tool);
        if (full.WriteRoots.Count > 0 && old.Scope.WriteRoots.Count == 0) _writeRevoked = true;
    }

    private void LogConnected()
    {
        if (_connectLogged) return;
        _connectLogged = true;
        var ws = _rt.Workspaces.FindByNameOrId(_workspaceRef);
        Safe(() => _rt.Audit.Append(new AuditEvent
        {
            Type = AuditTypes.AgentConnected, AgentId = SessionId, Project = ws?.Name, ProfileId = ws?.DefaultProfileId, Simulated = false,
            Result = ws == null ? "unknown-workspace" : ws.AllowAgentConnections ? "ok" : "not-allowed",
            Enforcement = EnforcementKind.BrokerEnforced.ToString(),
            Summary = $"外部代理经 MCP 接入：{ClientName} {ClientVersion}".TrimEnd() + (ws == null ? "；指定的工作区不存在" : ws.AllowAgentConnections ? "" : "；该工作区没有开启代理接入，工具调用会被拒绝"),
        }));
    }

    private int _refusals;
    // 按工作区限量：每个工作区每分钟最多记 10 条拒绝。反复重连换新会话也绕不过去。
    private static readonly ConcurrentDictionary<string, (long Minute, int Count)> RefusalWindow = new(StringComparer.OrdinalIgnoreCase);
    private void LogRefused(string why)
    {
        // 同一个会话反复被拒只记前几次，避免把日志写满。
        if (Interlocked.Increment(ref _refusals) > 3) return;
        long minute = _rt.Clock.Now.ToUnixTimeSeconds() / 60;
        var slot = RefusalWindow.AddOrUpdate(_workspaceRef, _ => (minute, 1), (_, old) => old.Minute == minute ? (minute, old.Count + 1) : (minute, 1));
        if (slot.Count > 10) return;
        Safe(() => _rt.Audit.Append(new AuditEvent
        {
            Type = AuditTypes.AgentRefused, AgentId = SessionId, Result = "refused", Enforcement = EnforcementKind.BrokerEnforced.ToString(),
            Summary = $"拒绝外部代理 {ClientName} 的工具调用：{why}",
        }));
    }

    public void Dispose()
    {
        string? taskId;
        lock (_taskLock)
        {
            if (_disposed) return;
            _disposed = true;
            taskId = _taskId;
            _selfEndedTaskId = taskId;
            _taskId = null;
        }
        _rt.Tasks.TaskChanged -= OnTaskChanged;
        foreach (var c in _running.Values) { try { c.Cancel(); } catch (ObjectDisposedException) { } }
        if (taskId != null) Safe(() => _rt.Tasks.End(taskId, TaskState.Completed, "MCP 连接已断开"));
        if (_connectLogged)
            Safe(() => _rt.Audit.Append(new AuditEvent
            {
                Type = AuditTypes.AgentDisconnected, AgentId = SessionId, TaskId = taskId, Result = "ok", Enforcement = EnforcementKind.BrokerEnforced.ToString(),
                Summary = $"外部代理断开：{ClientName}，共 {Calls} 次工具调用",
            }));
    }

    private static void Safe(Action a) { try { a(); } catch (Exception) { } }

    /// <summary>客户端自报的名字只用于显示：去掉控制字符和括号，限制长度，免得冒充界面文字。</summary>
    private static string? Clean(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var c = new string(s.Where(ch => !char.IsControl(ch) && !IsInvisible(ch)
            && ch is not ('（' or '）' or '〔' or '〕' or '【' or '】' or '[' or ']' or '(' or ')' or '"' or '“' or '”')).ToArray()).Trim();
        return c.Length == 0 ? null : c.Length <= max ? c : c[..max];
    }

    /// <summary>格式控制字符（含双向文本控制符、零宽字符）、行/段分隔符、代理项：都可能用来伪装显示的文字。</summary>
    public static bool IsInvisible(char ch) => char.GetUnicodeCategory(ch) is
        System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
        or System.Globalization.UnicodeCategory.ParagraphSeparator or System.Globalization.UnicodeCategory.Surrogate
        or System.Globalization.UnicodeCategory.PrivateUse;

    /// <summary>去掉不可见的格式字符，供界面显示代理提供的文字（路径、名称）。</summary>
    public static string Visible(string? s) => s == null ? "" : new string(s.Where(ch => !IsInvisible(ch) && (ch == '\n' || !char.IsControl(ch))).ToArray());

    private static JsonObject Text(string text, bool isError) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = isError,
    };

    private static string Result(JsonNode? id, JsonNode result) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString(Json.Compact);

    internal static string Error(JsonNode? id, int code, string message) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }.ToJsonString(Json.Compact);
}
