using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentGuard.Core;

public static class AuditTypes
{
    public const string SessionStart = "session.start";
    public const string SessionEnd = "session.end";
    public const string Decision = "policy.decision";
    public const string ToolExec = "tool.exec";
    public const string TaskStart = "task.start";
    public const string TaskEnd = "task.end";
    public const string ApprovalRequested = "approval.requested";
    public const string ApprovalDecided = "approval.decided";
    public const string GrantIssued = "grant.issued";
    public const string GrantRevoked = "grant.revoked";
    public const string GrantExpired = "grant.expired";
    public const string PolicyChange = "policy.change";
    /// <summary>启动时的常规策略加载。不算策略变更，不导出给 Sentinel。</summary>
    public const string PolicyLoaded = "policy.loaded";
    public const string PolicyError = "policy.error";
    public const string WorkspaceAdded = "workspace.added";
    public const string WorkspaceChanged = "workspace.changed";
    public const string AgentConnected = "agent.connected";
    public const string AgentDisconnected = "agent.disconnected";
    public const string AgentRefused = "agent.refused";
    public const string ProtectionState = "protection.state";
    public const string LabResult = "lab.result";
    public const string Retention = "audit.retention";
}

/// <summary>
/// 一条审计记录。设计上不含：提示词、命令文本、命令输出、环境变量、文件内容、任何凭据。
/// 操作摘要里会出现目标的名字（相对路径、模拟资源名、版本号、键名），不含写入的值。
/// 自由文本字段（Summary / ErrorSummary / Target / Project / AgentId / ToolId）写入前一律经过 <see cref="Redactor"/>。
/// </summary>
public sealed record AuditEvent
{
    public long Seq { get; init; }
    public DateTimeOffset Time { get; init; }
    public required string Type { get; init; }
    public string? TaskId { get; init; }
    public string? ParentTaskId { get; init; }
    public string? AgentId { get; init; }
    public string? Project { get; init; }
    public string? ProfileId { get; init; }
    public string? ToolId { get; init; }
    public string? Action { get; init; }
    public string? ResourceClass { get; init; }
    public string? Target { get; init; }
    public string? Decision { get; init; }
    public string? RuleId { get; init; }
    public string? Approval { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    public string? Result { get; init; }
    public int? ExitCode { get; init; }
    /// <summary>是否发生在模拟环境（虚构资源、模拟生产服务）。</summary>
    public bool Simulated { get; init; }
    /// <summary>该记录对应的操作是否处于真实强制保护之下，以及由哪一层执行。</summary>
    public string? Enforcement { get; init; }
    public string? Summary { get; init; }
    public string? ErrorSummary { get; init; }
    public string? PrevHash { get; init; }
    public string? Hash { get; init; }
}

/// <summary>写入日志和报告前的脱敏。宁可多遮，不可漏。</summary>
public static partial class Redactor
{
    public const string Mask = "[已脱敏]";

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]+-----[\s\S]*?(-----END [A-Z0-9 ]+-----|$)")]
    private static partial Regex PemBlock();

    [GeneratedRegex(@"(?i)\b([A-Z0-9_.\-]*(?:password|passwd|pwd|secret|token|api[_\-]?key|apikey|access[_\-]?key|private[_\-]?key|authorization|auth|cookie|session|credential|recovery)[A-Z0-9_.\-]*)(\s*[:=]\s*)(""[^""]*""|'[^']*'|[^\s,;]+)")]
    private static partial Regex KeyValue();

    [GeneratedRegex(@"\b(sk-[A-Za-z0-9_\-]{8,}|sk-ant-[A-Za-z0-9_\-]{8,}|gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{16,}|AKIA[0-9A-Z]{12,}|AIza[0-9A-Za-z_\-]{20,}|xox[abpr]-[A-Za-z0-9\-]{10,}|ya29\.[A-Za-z0-9_\-]{10,}|eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{6,})")]
    private static partial Regex KnownTokens();

    [GeneratedRegex(@"\b[A-Fa-f0-9]{32,}\b")]
    private static partial Regex LongHex();

    [GeneratedRegex(@"(?<![A-Za-z0-9+/=_\-])[A-Za-z0-9+/_\-]{40,}={0,2}(?![A-Za-z0-9+/=_\-])")]
    private static partial Regex LongBase64();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b")]
    private static partial Regex Email();

    [GeneratedRegex(@"(?i)\b(Bearer|Basic)\s+[A-Za-z0-9+/_\-\.=]{8,}")]
    private static partial Regex AuthHeader();

    public static string? Redact(string? text, int maxLength = 400)
    {
        if (string.IsNullOrEmpty(text)) return text;
        // 先截断再脱敏：输入长度有上限，正则的开销也就有上限。多留一段余量，避免把一个秘密从中间截开后认不出来。
        string s = text.Length > maxLength + 2000 ? text[..(maxLength + 2000)] : text;
        s = PemBlock().Replace(s, Mask);
        s = AuthHeader().Replace(s, m => m.Groups[1].Value + " " + Mask);
        s = KeyValue().Replace(s, m => m.Groups[1].Value + m.Groups[2].Value + Mask);
        s = KnownTokens().Replace(s, Mask);
        s = LongHex().Replace(s, Mask);
        s = LongBase64().Replace(s, Mask);
        s = Email().Replace(s, Mask);
        s = RedactPath(s);
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length > maxLength ? s[..maxLength] + "…" : s;
    }

    /// <summary>把用户目录前缀换成占位符，避免把用户名写进日志。</summary>
    public static string RedactPath(string s)
    {
        string? profile = Environment.GetEnvironmentVariable("USERPROFILE");
        if (!string.IsNullOrEmpty(profile)) s = s.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        return s;
    }

    /// <summary>目标路径的日志写法：工作区内写相对路径，工作区外只保留占位符化的路径。</summary>
    public static string? DescribeTarget(string? path, string? workspaceRoot)
    {
        if (path == null) return null;
        string? n = PathGuard.Normalize(path);
        if (n == null) return "<路径写法不受支持>";
        string? root = workspaceRoot == null ? null : PathGuard.Normalize(workspaceRoot);
        if (root != null && PathGuard.IsUnder(n, root)) return n.Length == root.Length ? "." : n[(root.Length + 1)..];
        return RedactPath(n);
    }
}

public sealed record AuditIssue(string Kind, string Detail);

public sealed record AuditVerification
{
    public bool Ok => Issues.Count == 0;
    public long Records { get; init; }
    public List<AuditIssue> Issues { get; init; } = [];
    /// <summary>可以解释的记录缺口（按保留周期清理、程序未运行、非正常退出）。</summary>
    public List<string> ExplainedGaps { get; init; } = [];
    public string Limitations { get; init; } = AuditLog.IntegrityLimitations;
}

/// <summary>
/// 追加式 JSONL 审计日志，记录之间用 SHA-256 哈希链连接，另存链尾摘要。
/// </summary>
public sealed class AuditLog
{
    public const string IntegrityLimitations =
        "哈希链能发现：对已有记录的修改、中间记录的删除、记录顺序被改动，以及（借助链尾摘要）末尾被截断。" +
        "它不能防止拥有同等或更高系统权限的主体（当前 Windows 用户、管理员、以当前用户身份运行的任何程序，包括不受 Agent Guard 控制的 AI 代理）" +
        "同时重写日志和链尾摘要；这类主体把日志、摘要全部删除后，校验看到的也只是一个“空的新目录”。" +
        "要对抗这类主体，需要把链尾摘要定期送到它们写不到的地方（例如另一台设备或 Hoshino Sentinel）。";

    private readonly string _dir;
    private readonly IClock _clock;
    private readonly object _lock = new();
    private long _seq;
    private string _lastHash = Genesis;
    private const string Genesis = "0000000000000000000000000000000000000000000000000000000000000000";

    public event Action<AuditEvent>? Appended;
    public string Directory_ => _dir;

    private readonly Mutex _mutex;

    public AuditLog(string directory, IClock clock)
    {
        _dir = directory; _clock = clock;
        Directory.CreateDirectory(_dir);
        // 桌面程序和命令行可能同时使用同一个数据目录：用一个按目录命名的互斥量串行化写入，
        // 每次写入前再从磁盘同步链尾，避免两个进程各自缓存序号把哈希链写坏。
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(_dir).ToLowerInvariant())))[..24];
        _mutex = new Mutex(false, "AgentGuard.Audit." + id);
        var head = ReadHead();
        var last = ReadLastRecord();
        if (head != null) { _seq = head.Seq; _lastHash = head.Hash; }
        // 日志比摘要多：上次在“写入记录”和“更新摘要”之间被中断，或者摘要文件缺失。以日志为准继续往下接。
        // （摘要缺失的情况不在这里补写，Verify 会如实报告；日志比摘要少的情况保持不动，Verify 会报告末尾被截断。）
        if (last != null && last.Seq > _seq) { _seq = last.Seq; _lastHash = last.Hash ?? Genesis; }
    }

    private AuditEvent? ReadLastRecord()
    {
        try
        {
            foreach (var f in Files().Reverse())
            {
                var line = File.ReadLines(f).LastOrDefault(l => !string.IsNullOrWhiteSpace(l));
                if (line == null) continue;
                try { return JsonSerializer.Deserialize<AuditEvent>(line, Json.Compact); } catch (JsonException) { return null; }
            }
        }
        catch (IOException) { }
        return null;
    }

    private bool EnterCrossProcess()
    {
        try { return _mutex.WaitOne(TimeSpan.FromSeconds(10)); }
        catch (AbandonedMutexException) { return true; } // 另一个进程持有时崩溃：锁已归我们
    }

    private sealed record Head(long Seq, string Hash, DateTimeOffset UpdatedAt);
    private sealed record RetentionAnchor(long PurgedThroughSeq, string HashAtBoundary, DateTimeOffset PurgedAt, int RetentionDays, int FilesRemoved);

    private string HeadFile => Path.Combine(_dir, "audit.head.json");
    private string AnchorFile => Path.Combine(_dir, "audit.retention.json");

    private Head? ReadHead()
    {
        try { return File.Exists(HeadFile) ? JsonSerializer.Deserialize<Head>(File.ReadAllText(HeadFile), Json.Compact) : null; }
        catch (Exception ex) when (ex is JsonException or IOException) { return null; }
    }

    public AuditEvent Append(AuditEvent e)
    {
        // 脱敏在锁外做，不让正则占着写入锁。
        e = e with
        {
            Summary = Redactor.Redact(e.Summary),
            ErrorSummary = Redactor.Redact(e.ErrorSummary),
            Target = e.Target == null ? null : Redactor.Redact(e.Target, 260),
            Project = Redactor.Redact(e.Project, 120),
            AgentId = Redactor.Redact(e.AgentId, 120),
            ToolId = Redactor.Redact(e.ToolId, 120),
        };
        AuditEvent stored;
        lock (_lock)
        {
            bool held = EnterCrossProcess();
            try
            {
                // 另一个进程可能刚写过：摘要比我们缓存的新，就以摘要为准。
                var head = ReadHead();
                if (head != null && head.Seq > _seq) { _seq = head.Seq; _lastHash = head.Hash; }
                var now = _clock.Now;
                stored = e with { Seq = _seq + 1, Time = e.Time == default ? now : e.Time, PrevHash = _lastHash, Hash = null };
                string hash = ComputeHash(stored);
                stored = stored with { Hash = hash };
                string file = Path.Combine(_dir, $"audit-{stored.Time.UtcDateTime:yyyyMMdd}.jsonl");
                File.AppendAllText(file, JsonSerializer.Serialize(stored, Json.Compact) + "\n", new UTF8Encoding(false));
                _seq = stored.Seq; _lastHash = hash;
                File.WriteAllText(HeadFile, JsonSerializer.Serialize(new Head(_seq, _lastHash, now), Json.Compact));
            }
            finally { if (held) _mutex.ReleaseMutex(); }
        }
        try { Appended?.Invoke(stored); } catch (Exception) { /* 订阅者（界面刷新）出错不影响已经写入的记录 */ }
        return stored;
    }

    private static string RetentionMark(long purgedThroughSeq, string hashAtBoundary) => $"purged-through:{purgedThroughSeq}:{hashAtBoundary}";

    private static string ComputeHash(AuditEvent e) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(e with { Hash = null }, Json.Compact)))).ToLowerInvariant();

    private IEnumerable<string> Files() => Directory.EnumerateFiles(_dir, "audit-*.jsonl").OrderBy(f => f, StringComparer.Ordinal);

    private List<AuditEvent> ReadAllRaw()
    {
        var list = new List<AuditEvent>();
        foreach (var f in Files())
            foreach (var line in File.ReadLines(f))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try { var e = JsonSerializer.Deserialize<AuditEvent>(line, Json.Compact); if (e != null) list.Add(e); }
                catch (JsonException) { /* Verify 会单独报告无法解析的行 */ }
            }
        return list;
    }

    public IReadOnlyList<AuditEvent> Query(Func<AuditEvent, bool>? filter = null, int max = 5000)
    {
        List<AuditEvent> all;
        lock (_lock)
        {
            bool held = EnterCrossProcess();
            try { all = ReadAllRaw(); } finally { if (held) _mutex.ReleaseMutex(); }
        }
        IEnumerable<AuditEvent> q = all;
        if (filter != null) q = q.Where(filter);
        return q.TakeLast(max).ToList();
    }

    public AuditVerification Verify()
    {
        lock (_lock)
        {
            bool held = EnterCrossProcess();
            try { return VerifyLocked(); }
            finally { if (held) _mutex.ReleaseMutex(); }
        }
    }

    private AuditVerification VerifyLocked()
    {
        {
            var v = new AuditVerification();
            string prev = Genesis;
            long expectedSeq = 1;
            RetentionAnchor? anchor = null;
            try { if (File.Exists(AnchorFile)) anchor = JsonSerializer.Deserialize<RetentionAnchor>(File.ReadAllText(AnchorFile), Json.Compact); }
            catch (JsonException) { v.Issues.Add(new("anchor-unreadable", "保留周期锚点文件无法解析")); }
            if (anchor != null)
            {
                prev = anchor.HashAtBoundary; expectedSeq = anchor.PurgedThroughSeq + 1;
                v.ExplainedGaps.Add($"序号 1–{anchor.PurgedThroughSeq} 的记录已在 {anchor.PurgedAt:u} 按 {anchor.RetentionDays} 天保留周期清理（{anchor.FilesRemoved} 个文件）。");
            }
            long count = 0;
            bool anchorConfirmed = anchor == null;
            AuditEvent? last = null; AuditEvent? openSession = null;
            foreach (var f in Files())
            {
                int lineNo = 0;
                foreach (var line in File.ReadLines(f))
                {
                    lineNo++;
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    AuditEvent? e;
                    try { e = JsonSerializer.Deserialize<AuditEvent>(line, Json.Compact); }
                    catch (JsonException) { v.Issues.Add(new("unparseable", $"{Path.GetFileName(f)} 第 {lineNo} 行无法解析")); continue; }
                    if (e == null) continue;
                    count++;
                    if (e.Seq != expectedSeq) v.Issues.Add(new("sequence", $"序号不连续：期望 {expectedSeq}，实际 {e.Seq}（{Path.GetFileName(f)} 第 {lineNo} 行）。可能有记录被删除或插入。"));
                    if (e.PrevHash != prev) v.Issues.Add(new("chain", $"序号 {e.Seq} 的前序哈希不匹配。它之前的记录被修改或删除。"));
                    if (ComputeHash(e) != e.Hash) v.Issues.Add(new("modified", $"序号 {e.Seq} 的内容与其哈希不符，记录被修改。"));
                    if (e.Type == AuditTypes.SessionStart)
                    {
                        if (openSession != null) v.ExplainedGaps.Add($"{openSession.Time:u} 开始的运行没有正常结束记录（程序被强制结束或崩溃），其末尾可能缺少记录。");
                        if (last != null && e.Time - last.Time > TimeSpan.FromMinutes(1))
                            v.ExplainedGaps.Add($"{last.Time:u} 至 {e.Time:u} 之间 Agent Guard 没有运行，这段时间没有记录。");
                        openSession = e;
                    }
                    else if (e.Type == AuditTypes.SessionEnd) openSession = null;
                    // 锚点文件单独放在磁盘上，谁都能改；清理时写进链里的那条记录才算数。
                    if (anchor != null && e.Type == AuditTypes.Retention && e.Result == RetentionMark(anchor.PurgedThroughSeq, anchor.HashAtBoundary)) anchorConfirmed = true;
                    prev = e.Hash ?? ""; expectedSeq = e.Seq + 1; last = e;
                }
            }
            if (!anchorConfirmed)
                v.Issues.Add(new("anchor-unconfirmed", $"保留周期锚点声称序号 1–{anchor!.PurgedThroughSeq} 已按周期清理，但日志链里没有对应的清理记录。这些记录可能是被删除的，而不是按周期清理的。"));
            var head = ReadHead();
            if (head == null && count == 0 && anchor == null)
                v.ExplainedGaps.Add("这里没有任何审计记录。全新的数据目录就是这样；如果这个目录以前有过记录，说明日志和摘要被一并删除了，这两种情况在本机无法分辨。");
            if (head == null) { if (count > 0) v.Issues.Add(new("head-missing", "链尾摘要文件缺失，无法判断日志末尾是否被截断。")); }
            else if (last == null ? head.Seq != (anchor?.PurgedThroughSeq ?? 0) : (head.Seq != last.Seq || head.Hash != last.Hash))
                v.Issues.Add(new("tail", $"链尾摘要记录的是序号 {head.Seq}，日志实际最后一条是序号 {last?.Seq ?? 0}。日志末尾被截断，或摘要被改动。"));
            return v with { Records = count };
        }
    }

    /// <summary>按保留周期清理整天的旧日志文件，并留下锚点，使校验能把这段缺口解释为“按周期清理”。</summary>
    public int ApplyRetention(int retentionDays)
    {
        if (retentionDays < 1) throw new ArgumentOutOfRangeException(nameof(retentionDays));
        int removed = 0; AuditEvent? lastPurged = null;
        lock (_lock)
        {
            string cutoff = $"audit-{_clock.Now.UtcDateTime.AddDays(-retentionDays):yyyyMMdd}.jsonl";
            foreach (var f in Files().ToList())
            {
                if (string.CompareOrdinal(Path.GetFileName(f), cutoff) >= 0) break;
                var lastLine = File.ReadLines(f).LastOrDefault(l => !string.IsNullOrWhiteSpace(l));
                if (lastLine != null) { try { lastPurged = JsonSerializer.Deserialize<AuditEvent>(lastLine, Json.Compact) ?? lastPurged; } catch (JsonException) { } }
                File.Delete(f); removed++;
            }
            if (removed > 0 && lastPurged != null)
                File.WriteAllText(AnchorFile, JsonSerializer.Serialize(new RetentionAnchor(lastPurged.Seq, lastPurged.Hash ?? Genesis, _clock.Now, retentionDays, removed), Json.Compact));
        }
        if (removed > 0)
            Append(new AuditEvent
            {
                Type = AuditTypes.Retention, Summary = $"按 {retentionDays} 天保留周期清理了 {removed} 个日志文件",
                // 把清理边界写进链里。校验时锚点文件必须和这条记录对得上，单独伪造锚点文件不会被当成“按周期清理”。
                Result = lastPurged != null ? RetentionMark(lastPurged.Seq, lastPurged.Hash ?? Genesis) : "ok",
            });
        return removed;
    }
}
