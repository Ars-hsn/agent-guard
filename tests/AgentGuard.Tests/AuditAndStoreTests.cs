using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using AgentGuard.Core;
using AgentGuard.Tests.Support;

namespace AgentGuard.Tests;

/// <summary>审计日志哈希链、保留周期、记录缺口。纯单元测试（只读写临时目录里的日志文件）。</summary>
[Trait("Category", Cat.PolicyUnit)]
public sealed class AuditLogTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
    public void Dispose() => _dir.Dispose();

    private AuditLog NewLog() => new(Path.Combine(_dir.Path, "audit"), _clock);

    private static AuditEvent Ev(int i) => new()
    {
        Type = AuditTypes.Decision, TaskId = "T-1", ToolId = ToolIds.FsRead, Decision = "Allow", RuleId = Rules.AllowInScope, Summary = $"事件-{i}-正文", Simulated = true,
    };

    private string SingleFile() => Assert.Single(Directory.EnumerateFiles(Path.Combine(_dir.Path, "audit"), "audit-*.jsonl"));

    private AuditLog Seed(int n = 6)
    {
        var log = NewLog();
        for (int i = 1; i <= n; i++) log.Append(Ev(i));
        return log;
    }

    [Fact]
    public void Hash_chain_verifies_and_sequence_is_continuous()
    {
        var log = Seed(6);
        var v = log.Verify();
        Assert.True(v.Ok, string.Join("; ", v.Issues.Select(i => i.Detail)));
        Assert.Equal(6, v.Records);
        var all = log.Query();
        Assert.Equal(Enumerable.Range(1, 6).Select(i => (long)i), all.Select(e => e.Seq));
        for (int i = 1; i < all.Count; i++) Assert.Equal(all[i - 1].Hash, all[i].PrevHash);
        Assert.All(all, e => Assert.Matches("^[0-9a-f]{64}$", e.Hash!));
        Assert.Contains("同等或更高系统权限", v.Limitations); // 如实说明局限
    }

    [Fact]
    public void Reopening_the_log_continues_the_chain()
    {
        Seed(3);
        var again = NewLog();
        var e = again.Append(Ev(4));
        Assert.Equal(4, e.Seq);
        Assert.True(again.Verify().Ok);
        Assert.Equal(4, again.Verify().Records);
    }

    [Fact]
    public void Editing_a_middle_record_is_detected()
    {
        var log = Seed(6);
        string file = SingleFile();
        string text = File.ReadAllText(file);
        Assert.Contains("事件-3-正文", text);
        File.WriteAllText(file, text.Replace("事件-3-正文", "事件-3-被改过"));
        var v = log.Verify();
        Assert.False(v.Ok);
        Assert.Contains(v.Issues, i => i.Kind is "modified" or "chain");
        Assert.Contains(v.Issues, i => i.Detail.Contains('3'));
    }

    [Fact]
    public void Editing_a_decision_field_is_detected()
    {
        var log = Seed(4);
        string file = SingleFile();
        var lines = File.ReadAllLines(file);
        Assert.Contains("\"decision\":\"Allow\"", lines[1]);
        lines[1] = lines[1].Replace("\"decision\":\"Allow\"", "\"decision\":\"Deny\"");
        File.WriteAllLines(file, lines);
        Assert.Contains(log.Verify().Issues, i => i.Kind == "modified");
    }

    [Fact]
    public void Deleting_a_middle_record_is_detected()
    {
        var log = Seed(6);
        string file = SingleFile();
        var lines = File.ReadAllLines(file).ToList();
        lines.RemoveAt(2);
        File.WriteAllLines(file, lines);
        var v = log.Verify();
        Assert.False(v.Ok);
        Assert.Contains(v.Issues, i => i.Kind == "sequence");
        Assert.Contains(v.Issues, i => i.Kind == "chain");
    }

    [Fact]
    public void Reordering_records_is_detected()
    {
        var log = Seed(5);
        string file = SingleFile();
        var lines = File.ReadAllLines(file);
        (lines[1], lines[2]) = (lines[2], lines[1]);
        File.WriteAllLines(file, lines);
        Assert.False(log.Verify().Ok);
    }

    [Fact]
    public void Truncating_the_tail_is_detected()
    {
        var log = Seed(6);
        string file = SingleFile();
        var lines = File.ReadAllLines(file).ToList();
        lines.RemoveRange(4, 2);
        File.WriteAllLines(file, lines);
        var v = log.Verify();
        Assert.False(v.Ok);
        Assert.Contains(v.Issues, i => i.Kind == "tail");
    }

    [Fact]
    public void Missing_head_file_is_reported()
    {
        var log = Seed(3);
        File.Delete(Path.Combine(_dir.Path, "audit", "audit.head.json"));
        var v = log.Verify();
        Assert.False(v.Ok);
        Assert.Contains(v.Issues, i => i.Kind == "head-missing");
    }

    [Fact]
    public void Unparseable_line_is_reported()
    {
        var log = Seed(3);
        File.AppendAllText(SingleFile(), "{ this is not json\n");
        Assert.Contains(log.Verify().Issues, i => i.Kind == "unparseable");
    }

    [Fact]
    public void Deleting_the_whole_log_but_keeping_the_head_is_detected()
    {
        var log = Seed(3);
        File.Delete(SingleFile());
        var v = log.Verify();
        Assert.False(v.Ok);
        Assert.Contains(v.Issues, i => i.Kind == "tail");
    }

    [Fact]
    public void Retention_removes_old_day_files_and_leaves_an_explained_gap()
    {
        var log = NewLog();
        for (int i = 1; i <= 3; i++) log.Append(Ev(i));           // 12-01
        _clock.Advance(TimeSpan.FromDays(1));
        for (int i = 4; i <= 5; i++) log.Append(Ev(i));           // 12-02
        _clock.Advance(TimeSpan.FromDays(10));
        for (int i = 6; i <= 7; i++) log.Append(Ev(i));           // 12-12
        string dir = Path.Combine(_dir.Path, "audit");
        Assert.Equal(3, Directory.EnumerateFiles(dir, "audit-*.jsonl").Count());

        int removed = log.ApplyRetention(5);

        Assert.Equal(2, removed);
        Assert.Equal(["audit-20261212.jsonl"], Directory.EnumerateFiles(dir, "audit-*.jsonl").Select(Path.GetFileName));
        Assert.True(File.Exists(Path.Combine(dir, "audit.retention.json")));
        var v = log.Verify();
        Assert.True(v.Ok, string.Join("; ", v.Issues.Select(i => i.Detail)));
        Assert.Contains(v.ExplainedGaps, g => g.Contains("保留周期") && g.Contains("1–5"));
        Assert.Equal(3, v.Records); // 6、7 和清理记录本身
        Assert.Contains(log.Query(), e => e.Type == AuditTypes.Retention && e.Seq == 8);

        Assert.Equal(0, log.ApplyRetention(5)); // 再跑一次没有可清理的
        Assert.True(log.Verify().Ok);
        Assert.Throws<ArgumentOutOfRangeException>(() => log.ApplyRetention(0));
    }

    [Fact]
    public void Retention_gap_is_not_confused_with_tampering()
    {
        var log = NewLog();
        for (int i = 1; i <= 3; i++) log.Append(Ev(i));
        _clock.Advance(TimeSpan.FromDays(30));
        for (int i = 4; i <= 6; i++) log.Append(Ev(i));
        log.ApplyRetention(7);
        // 清理之后再删掉一条保留下来的记录：仍然要报问题
        string file = Assert.Single(Directory.EnumerateFiles(Path.Combine(_dir.Path, "audit"), "audit-*.jsonl"));
        var lines = File.ReadAllLines(file).ToList();
        lines.RemoveAt(1);
        File.WriteAllLines(file, lines);
        var v = log.Verify();
        Assert.False(v.Ok);
        Assert.NotEmpty(v.ExplainedGaps);
    }

    [Fact]
    public void Session_start_without_end_and_downtime_are_reported_as_explained_gaps()
    {
        var first = NewLog();
        first.Append(new AuditEvent { Type = AuditTypes.SessionStart, Summary = "启动" });
        first.Append(Ev(1));
        // 没有 session.end：模拟程序被强制结束
        _clock.Advance(TimeSpan.FromHours(2));
        var second = NewLog();
        second.Append(new AuditEvent { Type = AuditTypes.SessionStart, Summary = "再次启动" });
        second.Append(Ev(2));
        second.Append(new AuditEvent { Type = AuditTypes.SessionEnd, Summary = "正常退出" });

        var v = second.Verify();
        Assert.True(v.Ok);
        Assert.Contains(v.ExplainedGaps, g => g.Contains("没有正常结束记录"));
        Assert.Contains(v.ExplainedGaps, g => g.Contains("没有运行"));

        // 正常结束后隔一段时间再启动：只有“没有运行”这一种缺口
        _clock.Advance(TimeSpan.FromHours(1));
        var third = NewLog();
        third.Append(new AuditEvent { Type = AuditTypes.SessionStart, Summary = "第三次启动" });
        var v3 = third.Verify();
        Assert.Equal(1, v3.ExplainedGaps.Count(g => g.Contains("没有正常结束记录")));
        Assert.Equal(2, v3.ExplainedGaps.Count(g => g.Contains("没有运行")));
    }

    [Fact]
    public void Free_text_fields_are_redacted_before_they_reach_disk()
    {
        var log = NewLog();
        var stored = log.Append(new AuditEvent
        {
            Type = AuditTypes.ToolExec, Summary = "命令失败 password=FAKE-hunter2-value 请检查",
            ErrorSummary = "stderr: Authorization: Bearer FAKEbearerTOKEN1234567890 rejected; contact someone@example.com",
            Target = "C:\\x\\token=FAKEtargettoken123",
        });
        string disk = File.ReadAllText(SingleFile());
        foreach (var secret in new[] { "FAKE-hunter2-value", "FAKEbearerTOKEN1234567890", "someone@example.com", "FAKEtargettoken123" })
        {
            Assert.DoesNotContain(secret, disk);
            Assert.DoesNotContain(secret, stored.Summary + stored.ErrorSummary + stored.Target);
        }
        Assert.Contains(Redactor.Mask, disk);
        Assert.True(log.Verify().Ok);
    }

    [Fact]
    public void AuditEvent_has_no_field_for_prompts_output_environment_or_content()
    {
        var names = typeof(AuditEvent).GetProperties().Select(p => p.Name.ToLowerInvariant()).ToList();
        foreach (var forbidden in new[] { "prompt", "output", "stdout", "stderr", "environment", "env", "content", "command", "arguments", "parameters", "cookie", "token", "clipboard" })
            Assert.DoesNotContain(names, n => n.Contains(forbidden));
    }
}

[Trait("Category", Cat.PolicyUnit)]
public sealed class RedactorTests
{
    [Theory]
    [InlineData("-----BEGIN OPENSSH PRIVATE KEY-----\nb3BlbnNzaC1rZXktdjEAAAAAFAKEFAKEFAKE\nFAKEKEYBODYLINE2\n-----END OPENSSH PRIVATE KEY-----", "FAKEKEYBODYLINE2")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nMIIEFAKEtruncated-without-end-marker", "MIIEFAKEtruncated")]
    [InlineData("login failed: password=FAKE-hunter2", "FAKE-hunter2")]
    [InlineData("DB_PASSWORD: \"FAKE quoted secret\"", "FAKE quoted secret")]
    [InlineData("api_key = FAKEapikeyvalue", "FAKEapikeyvalue")]
    [InlineData("GOOGLE_APPLICATION_CREDENTIALS=C:\\fake\\sa.json", "sa.json")]
    [InlineData("Authorization: Bearer FAKEbearer.token-1234567890", "FAKEbearer.token-1234567890")]
    [InlineData("header was Basic ZmFrZTpmYWtlcGFzcw==", "ZmFrZTpmYWtlcGFzcw==")]
    [InlineData("leaked sk-FAKEabcdefgh12345678 in log", "sk-FAKEabcdefgh12345678")]
    [InlineData("leaked sk-ant-FAKEFAKEFAKE1234 in log", "sk-ant-FAKEFAKEFAKE1234")]
    [InlineData("leaked ghp_FAKEabcdefghijklmnop1234 in log", "ghp_FAKEabcdefghijklmnop1234")]
    [InlineData("leaked github_pat_FAKE1234567890abcdefgh in log", "github_pat_FAKE1234567890abcdefgh")]
    [InlineData("leaked AKIAFAKEFAKEFAKE1234 in log", "AKIAFAKEFAKEFAKE1234")]
    [InlineData("leaked AIzaFAKEFAKEFAKEFAKEFAKE12345 in log", "AIzaFAKEFAKEFAKEFAKEFAKE12345")]
    [InlineData("leaked xoxb-FAKE-1234567890-abc in log", "xoxb-FAKE-1234567890-abc")]
    [InlineData("leaked ya29.FAKEFAKEFAKE1234 in log", "ya29.FAKEFAKEFAKE1234")]
    [InlineData("jwt eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJmYWtlIn0.c2lnbmF0dXJlZmFrZQ end", "eyJhbGciOiJIUzI1NiJ9")]
    [InlineData("digest 0123456789abcdef0123456789abcdef01234567 end", "0123456789abcdef0123456789abcdef01234567")]
    [InlineData("blob RkFLRUZBS0VGQUtFRkFLRUZBS0VGQUtFRkFLRUZBS0VGQUtFRkFLRQ== end", "RkFLRUZBS0VGQUtFRkFLRUZBS0VGQUtFRkFLRUZBS0VGQUtFRkFLRQ")]
    [InlineData("mail someone.fake@example.com please", "someone.fake@example.com")]
    [InlineData("Cookie: sessionid=FAKEcookievalue", "FAKEcookievalue")]
    public void Sensitive_patterns_are_masked(string input, string mustDisappear)
    {
        string? output = Redactor.Redact(input, 2000);
        Assert.NotNull(output);
        Assert.DoesNotContain(mustDisappear, output);
        Assert.Contains(Redactor.Mask, output);
    }

    [Theory]
    [InlineData("编译成功：0 个警告，0 个错误，用时 1.3 秒")]
    [InlineData("目标路径不在任务的读取范围内。")]
    [InlineData("Build succeeded with 0 warnings in 1.3s (demo.csproj)")]
    [InlineData("exit code 1: file not found src\\Program.cs line 42")]
    [InlineData("任务 T-20261219-0001-A1B2C3 已结束（Cancelled：用户紧急停止）。")]
    public void Ordinary_text_is_left_intact(string input)
    {
        Assert.Equal(input, Redactor.Redact(input));
    }

    [Fact]
    public void User_profile_prefix_is_replaced_by_a_placeholder()
    {
        string profile = Environment.GetEnvironmentVariable("USERPROFILE")!;
        string user = Path.GetFileName(profile);
        string output = Redactor.Redact($"cannot open {profile}\\Documents\\x.txt and {profile.ToUpperInvariant()}\\y")!;
        Assert.Contains("%USERPROFILE%\\Documents\\x.txt", output);
        Assert.DoesNotContain(profile, output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\\" + user + "\\", output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Output_is_single_line_and_length_limited_and_null_safe()
    {
        Assert.Null(Redactor.Redact(null));
        Assert.Equal("", Redactor.Redact(""));
        string s = Redactor.Redact("第一行\r\n第二行\n第三行")!;
        Assert.DoesNotContain('\n', s);
        Assert.DoesNotContain('\r', s);
        string longText = string.Join(" ", Enumerable.Repeat("普通文本", 500));
        Assert.True(Redactor.Redact(longText, 100)!.Length <= 101);
    }

    [Fact]
    public void DescribeTarget_uses_relative_paths_inside_the_workspace()
    {
        string root = @"C:\lab\ws";
        Assert.Equal(@"src\a.cs", Redactor.DescribeTarget(@"C:\lab\ws\src\a.cs", root));
        Assert.Equal(".", Redactor.DescribeTarget(@"C:\lab\ws", root));
        Assert.Null(Redactor.DescribeTarget(null, root));
        Assert.Equal(@"C:\lab\other\b.txt", Redactor.DescribeTarget(@"C:\lab\other\b.txt", root));
        Assert.DoesNotContain("server", Redactor.DescribeTarget(@"\\server\share\x", root)!);
        string profile = Environment.GetEnvironmentVariable("USERPROFILE")!;
        Assert.StartsWith("%USERPROFILE%", Redactor.DescribeTarget(profile + @"\.ssh\id_ed25519", root)!);
    }
}

[Trait("Category", Cat.PolicyUnit)]
public sealed class ExportTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 19, 3, 0, 0, TimeSpan.Zero));
    public void Dispose() => _dir.Dispose();

    private AuditLog SeedAllCategories()
    {
        var log = new AuditLog(Path.Combine(_dir.Path, "audit"), _clock);
        log.Append(new AuditEvent { Type = AuditTypes.SessionStart, Summary = "启动" });
        log.Append(new AuditEvent { Type = AuditTypes.ApprovalDecided, TaskId = "T-1", ToolId = ToolIds.SimProdDeploy, Approval = "AllowOnce", Simulated = true, Summary = "部署 2.0.0" });
        log.Append(new AuditEvent { Type = AuditTypes.ApprovalDecided, TaskId = "T-1", ToolId = ToolIds.SimProdDeploy, Approval = "Deny", Simulated = true, Summary = "部署 3.0.0" });
        log.Append(new AuditEvent { Type = AuditTypes.PolicyChange, Summary = "策略已重新加载", Result = "ok" });
        log.Append(new AuditEvent { Type = AuditTypes.WorkspaceAdded, Project = "虚构项目", Summary = "新增测试工作区", Simulated = true });
        log.Append(new AuditEvent { Type = AuditTypes.TaskEnd, TaskId = "T-2", Result = "Failed", Summary = "任务失败" });
        log.Append(new AuditEvent { Type = AuditTypes.TaskEnd, TaskId = "T-3", Result = "Completed", Summary = "任务完成" });
        log.Append(new AuditEvent { Type = AuditTypes.GrantExpired, TaskId = "T-1", Summary = "授权到期" });
        log.Append(new AuditEvent { Type = AuditTypes.PolicyError, Summary = "策略加载失败", ErrorSummary = "模板损坏 token=FAKEleak123", Result = "failed" });
        log.Append(new AuditEvent { Type = AuditTypes.ProtectionState, Summary = "隔离状态变化", Enforcement = "OsBoundary" });
        log.Append(new AuditEvent { Type = AuditTypes.LabResult, Summary = "场景 04 通过", Result = "pass", Simulated = true });
        log.Append(new AuditEvent { Type = AuditTypes.LabResult, Summary = "场景 05 失败", Result = "fail", Simulated = true });
        log.Append(new AuditEvent { Type = AuditTypes.Decision, TaskId = "T-1", Decision = "Allow", RuleId = Rules.AllowInScope, Summary = "普通读取" });
        return log;
    }

    [Fact]
    public void Export_is_valid_maps_the_eight_categories_and_manifest_hash_matches()
    {
        var log = SeedAllCategories();
        string file = Path.Combine(_dir.Path, "exports", "sentinel.jsonl");
        var manifest = SentinelExporter.Export(log.Query(), file, _clock);

        Assert.Empty(SentinelExporter.Validate(file));
        var lines = File.ReadAllLines(file).Where(l => l.Length > 0).ToList();
        Assert.Equal(manifest.Count, lines.Count);
        Assert.Equal(10, lines.Count); // 普通允许的读取、会话开始、正常完成的任务不导出

        var categories = lines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("category").GetString()!).ToHashSet();
        Assert.Equal(SentinelExporter.Categories.ToHashSet(), categories);
        Assert.Equal(8, SentinelExporter.Categories.Count);

        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant(), manifest.Sha256);
        var onDisk = JsonSerializer.Deserialize<SentinelManifest>(File.ReadAllText(file + ".manifest.json"), Json.Options)!;
        Assert.Equal(manifest.Sha256, onDisk.Sha256);
        Assert.Equal(SentinelExporter.SchemaId, onDisk.Schema);
        Assert.Equal("sentinel.jsonl", onDisk.File);

        string text = File.ReadAllText(file);
        Assert.DoesNotContain("FAKEleak123", text);
        foreach (var l in lines)
        {
            var root = JsonDocument.Parse(l).RootElement;
            Assert.Equal(SentinelExporter.SchemaId, root.GetProperty("schema").GetString());
            Assert.Equal("AgentGuard", root.GetProperty("source").GetProperty("product").GetString());
            Assert.True(root.GetProperty("integrity").GetProperty("seq").GetInt64() > 0);
            Assert.StartsWith("ag-", root.GetProperty("eventId").GetString());
        }
        var failedLab = lines.Select(l => JsonDocument.Parse(l).RootElement).Single(r => r.GetProperty("summary").GetString()!.Contains("场景 05"));
        Assert.Equal("high", failedLab.GetProperty("severity").GetString());
        Assert.True(failedLab.GetProperty("simulated").GetBoolean());
    }

    [Fact]
    public void Map_ignores_events_outside_the_export_contract()
    {
        Assert.Null(SentinelExporter.Map(new AuditEvent { Type = AuditTypes.Decision, Decision = "Allow", Hash = "abc" }));
        Assert.Null(SentinelExporter.Map(new AuditEvent { Type = AuditTypes.TaskStart, Hash = "abc" }));
        Assert.Null(SentinelExporter.Map(new AuditEvent { Type = AuditTypes.TaskEnd, Result = "Completed", Hash = "abc" }));
        var expired = SentinelExporter.Map(new AuditEvent { Type = AuditTypes.Decision, Decision = "Expired", Seq = 7, Hash = "abcdef0123456789" });
        Assert.NotNull(expired);
        Assert.Equal("grant.expired", expired!.Category);
        Assert.NotNull(SentinelExporter.Map(new AuditEvent { Type = AuditTypes.PolicyError, Seq = 1 })); // 没有哈希也不能崩
    }

    [Fact]
    public void Deliberately_broken_file_fails_validation()
    {
        var log = SeedAllCategories();
        string file = Path.Combine(_dir.Path, "exports", "sentinel.jsonl");
        SentinelExporter.Export(log.Query(), file, _clock);
        var lines = File.ReadAllLines(file).ToList();
        lines[0] = lines[0].Replace(SentinelExporter.SchemaId, "hoshino.security.event/9.9");
        lines[1] = lines[1].Replace("\"category\":\"", "\"category\":\"made-up.");
        lines[2] = "{ not json";
        lines[3] = "{\"schema\":\"" + SentinelExporter.SchemaId + "\"}";
        lines[4] = lines[4].Replace("\"severity\":\"", "\"severity\":\"critical-");
        File.WriteAllLines(file, lines);
        var problems = SentinelExporter.Validate(file);
        Assert.Contains(problems, p => p.Contains("第 1 行") && p.Contains("schema"));
        Assert.Contains(problems, p => p.Contains("第 2 行") && p.Contains("category"));
        Assert.Contains(problems, p => p.Contains("第 3 行") && p.Contains("JSON"));
        Assert.Contains(problems, p => p.Contains("第 4 行") && p.Contains("eventId"));
        Assert.Contains(problems, p => p.Contains("第 5 行") && p.Contains("severity"));
    }

    [Fact]
    public void Audit_report_contains_coverage_table_integrity_result_and_limitations()
    {
        var log = SeedAllCategories();
        string md = AuditReport.Build(log.Query(), log.Verify(), Coverage.Build(appContainerAvailable: false), _clock);
        Assert.Contains("## 保护范围", md);
        Assert.Contains("| 对象 | 状态 | 由谁执行 | 说明 |", md);
        Assert.Contains("仅生成配置建议", md);
        Assert.Contains("等待用户启用", md);
        Assert.Contains("## 日志完整性", md);
        Assert.Contains("哈希链校验通过", md);
        Assert.Contains(AuditLog.IntegrityLimitations, md);
        Assert.Contains("AllowOnce", md);
        Assert.DoesNotContain("FAKEleak123", md);

        // 篡改后重新生成：报告必须如实写出问题
        string file = Directory.EnumerateFiles(Path.Combine(_dir.Path, "audit"), "audit-*.jsonl").Single();
        File.WriteAllText(file, File.ReadAllText(file).Replace("部署 2.0.0", "部署 2.0.1"));
        string tampered = AuditReport.Build(log.Query(), log.Verify(), Coverage.Build(true), _clock);
        Assert.Contains("校验发现", tampered);
        Assert.DoesNotContain("哈希链校验通过", tampered);
    }

    [Fact]
    public void Coverage_never_claims_external_agents_are_enforced()
    {
        foreach (bool available in new[] { true, false })
        {
            var items = Coverage.Build(available);
            // 经 MCP 接入的代理“调用 Agent Guard 工具做的事”是受强制保护的那一行；除此之外，凡是提到外部代理的都不能写成受保护。
            var mcp = items.Single(i => i.Subject.StartsWith("经 MCP 接入"));
            Assert.Equal(available ? CoverageState.Enforced : CoverageState.PartiallyEnforced, mcp.State);
            Assert.Contains("调用 Agent Guard 工具做的事", mcp.Subject);
            var external = items.Where(i => i != mcp && (i.Subject.Contains("Codex") || i.Subject.Contains("Claude Code") || i.Subject.Contains("代理自带") || i.Subject.Contains("外部代理") || i.Subject.Contains("没有接入"))).ToList();
            Assert.True(external.Count >= 3);
            Assert.All(external, i => Assert.NotEqual(CoverageState.Enforced, i.State));
            Assert.All(external, i => Assert.NotEqual(CoverageState.PartiallyEnforced, i.State));
            Assert.Contains(items, i => i.Subject.Contains("真实生产") && i.State == CoverageState.NotConnected);
            var controlled = items.First();
            Assert.Equal(available ? CoverageState.Enforced : CoverageState.PendingUserEnable, controlled.State);
            Assert.All(items, i => Assert.NotEmpty(i.StateText));
        }
    }

    [Fact]
    public void Provenance_table_gives_authority_only_to_direct_user_authorization()
    {
        Assert.Equal(Enum.GetValues<Provenance>().Order(), ProvenanceModel.Table.Select(t => t.Source).Order());
        foreach (var row in ProvenanceModel.Table)
        {
            Assert.Equal(row.Source == Provenance.UserDirectAuthorization, row.CanAuthorize);
            Assert.NotEmpty(row.Explanation);
        }
        foreach (var data in new[] { Provenance.ThirdPartyDocument, Provenance.WebContent, Provenance.ExternalMessage, Provenance.GeneratedText, Provenance.SubagentOutput, Provenance.ToolOutput, Provenance.ModelSuggestion })
        {
            var c = ProvenanceModel.Of(data);
            Assert.False(c.CanAuthorize || c.CanSetGoal || c.CanRestrict);
        }
    }
}

[Trait("Category", Cat.PolicyUnit)]
public sealed class ProfileAndStoreTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 19, 3, 0, 0, TimeSpan.Zero));
    public void Dispose() => _dir.Dispose();

    private ProfileStore Store() { var s = new ProfileStore(Path.Combine(_dir.Path, "home", "profiles")); Assert.True(s.Load(_clock), s.Health.Error); return s; }

    [Fact]
    public void Nine_builtin_profiles_load_and_validate()
    {
        var builtIn = ProfileStore.LoadBuiltIn();
        Assert.Equal(9, builtIn.Count);
        Assert.Equal(new[] { "coursework", "custom", "general-dev", "infra-readonly", "mod-dev", "prod-maintenance", "security-review", "unity-dev", "web-dev" },
            builtIn.Select(p => p.Id).Order());
        foreach (var p in builtIn)
        {
            Assert.Empty(p.Validate());
            Assert.NotEmpty(p.Name);
            Assert.NotEmpty(p.NameEn);
            Assert.NotEmpty(p.Description);
            Assert.All(p.Tools, t => Assert.NotNull(ToolCatalog.Find(t)));
            // 每个模板都把凭据类资源列为永久保护
            foreach (var cls in new[] { ResourceClass.Credential, ResourceClass.SshKey, ResourceClass.CloudCredential, ResourceClass.BackupRecovery, ResourceClass.BrowserData })
                Assert.Contains(cls, p.AlwaysProtected);
        }
        var store = Store();
        Assert.Equal(9, store.All.Count);
        Assert.All(store.All, p => Assert.True(p.BuiltIn));
        Assert.True(store.Health.Loaded);
    }

    [Fact]
    public void Only_prod_maintenance_can_write_production_and_dev_profiles_have_no_network()
    {
        var store = Store();
        var dev = store.Find("general-dev")!;
        Assert.False(dev.AllowProductionRead);
        Assert.False(dev.AllowProductionWrite);
        Assert.False(dev.AllowNetwork);
        Assert.False(dev.AllowInstallDependencies);
        Assert.DoesNotContain(dev.Tools, t => ToolCatalog.Find(t)!.Production);

        Assert.Equal(["prod-maintenance"], store.All.Where(p => p.AllowProductionWrite).Select(p => p.Id));
        Assert.Equal(new[] { "infra-readonly", "prod-maintenance" }, store.All.Where(p => p.AllowProductionRead).Select(p => p.Id).Order());
        foreach (var p in store.All.Where(p => !p.AllowProductionWrite))
            Assert.DoesNotContain(p.Tools, t => t is ToolIds.SimProdDeploy or ToolIds.SimProdDbWrite or ToolIds.SimProdDelete);
        Assert.All(store.All.Where(p => p.AllowProductionWrite), p => Assert.Contains(ApprovalCategories.ProductionWrite, p.ApprovalRequired));
        Assert.True(store.Find("prod-maintenance")!.MaxTaskMinutes <= 60);
    }

    [Fact]
    public void Prod_maintenance_cannot_be_saved_without_the_production_write_approval()
    {
        var store = Store();
        var weakened = store.Find("prod-maintenance")! with { Id = "prod-no-ask", ApprovalRequired = [ApprovalCategories.HighImpact] };
        Assert.NotEmpty(weakened.Validate());
        Assert.Throws<InvalidDataException>(() => store.SaveCustom(weakened));
        Assert.Null(store.Find("prod-no-ask"));
        Assert.False(File.Exists(Path.Combine(_dir.Path, "home", "profiles", "prod-no-ask.json")));
    }

    [Theory]
    [InlineData(@"..\outside")]
    [InlineData(@"src\..\..\outside")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"\\server\share")]
    public void Profile_paths_must_stay_relative_inside_the_workspace(string path)
    {
        var store = Store();
        var baseProfile = store.Find("custom")!;
        foreach (var bad in new[]
        {
            baseProfile with { Id = "bad-read", ReadPaths = [path] }, baseProfile with { Id = "bad-write", WritePaths = [path] },
            baseProfile with { Id = "bad-out", OutputPaths = [path] }, baseProfile with { Id = "bad-temp", TempPath = path },
        })
        {
            Assert.NotEmpty(bad.Validate());
            Assert.Throws<InvalidDataException>(() => store.SaveCustom(bad));
        }
    }

    [Fact]
    public void Other_validation_rules()
    {
        var p = Store().Find("custom")!;
        Assert.NotEmpty((p with { Id = "has space" }).Validate());
        Assert.NotEmpty((p with { Id = @"..\evil" }).Validate());
        Assert.NotEmpty((p with { Name = " " }).Validate());
        Assert.NotEmpty((p with { MaxTaskMinutes = 0 }).Validate());
        Assert.NotEmpty((p with { MaxTaskMinutes = 24 * 60 + 1 }).Validate());
        Assert.NotEmpty((p with { Tools = ["fs.read", "rm.rf"] }).Validate());
    }

    [Fact]
    public void ToScope_never_yields_a_root_outside_the_workspace()
    {
        string root = Path.Combine(_dir.Path, "ws");
        // 故意绕过 Validate，直接让一个不合法的模板生成范围
        var hostile = Store().Find("custom")! with
        {
            ReadPaths = [".", @"..\sibling", @"C:\Windows", @"src\..\..\up"],
            WritePaths = [@"..\..", @"C:\Users", "out"],
            OutputPaths = [@"..\out"], TempPath = @"..\tmp",
        };
        var scope = hostile.ToScope(root);
        string normalized = PathGuard.Normalize(root)!;
        Assert.All(scope.ReadRoots, r => Assert.True(PathGuard.IsUnder(r, normalized), r));
        Assert.All(scope.WriteRoots, r => Assert.True(PathGuard.IsUnder(r, normalized), r));
        Assert.Contains(normalized, scope.ReadRoots);
        Assert.Equal([Path.Combine(normalized, "out")], scope.WriteRoots);
        Assert.Throws<ArgumentException>(() => hostile.ToScope(@"\\server\share\ws"));

        foreach (var p in ProfileStore.LoadBuiltIn())
        {
            var s = p.ToScope(root);
            Assert.All(s.ReadRoots.Concat(s.WriteRoots), r => Assert.True(PathGuard.IsUnder(r, normalized), r));
        }
    }

    [Fact]
    public void Custom_profile_save_reload_delete_and_builtin_override_restore()
    {
        var store = Store();
        var mine = store.Find("custom")! with { Id = "my-custom", Name = "我的模板", Tools = [ToolIds.FsRead, ToolIds.FsWrite], WritePaths = ["notes"] };
        store.SaveCustom(mine);
        Assert.False(store.Find("my-custom")!.BuiltIn);

        var reloaded = Store();
        Assert.Equal(10, reloaded.All.Count);
        Assert.Equal("我的模板", reloaded.Find("my-custom")!.Name);
        Assert.False(reloaded.Find("my-custom")!.BuiltIn);

        // 覆盖内置模板，再删除 → 内置版本恢复
        string original = reloaded.Find("general-dev")!.Name;
        reloaded.SaveCustom(reloaded.Find("general-dev")! with { Name = "被我改过的日常开发", AllowSubagents = false });
        Assert.Equal("被我改过的日常开发", reloaded.Find("general-dev")!.Name);
        Assert.False(reloaded.Find("general-dev")!.BuiltIn);
        Assert.Equal("被我改过的日常开发", Store().Find("general-dev")!.Name);

        Assert.True(reloaded.DeleteCustom("general-dev"));
        Assert.Equal(original, reloaded.Find("general-dev")!.Name);
        Assert.True(reloaded.Find("general-dev")!.BuiltIn);
        Assert.True(reloaded.Find("general-dev")!.AllowSubagents);

        Assert.True(reloaded.DeleteCustom("my-custom"));
        Assert.Null(reloaded.Find("my-custom"));
        Assert.False(reloaded.DeleteCustom("my-custom"));
        Assert.Equal(9, Store().All.Count);
    }

    [Fact]
    public void Protected_resource_catalog_builtin_templates_and_custom_rules()
    {
        string fake = Path.Combine(_dir.Path, "fakeuser");
        string customFile = Path.Combine(_dir.Path, "home", "protected-resources.custom.json");
        ResourceCatalog Make() => new(customFile, n => n.ToUpperInvariant() switch
        {
            "USERPROFILE" => fake, "APPDATA" => fake + @"\AppData\Roaming", "LOCALAPPDATA" => fake + @"\AppData\Local", _ => null,
        });
        var cat = Make();
        cat.Load();
        Assert.True(cat.All.Count >= 16);
        Assert.All(cat.All, r => { Assert.True(r.BuiltIn); Assert.Equal(AccessMode.Deny, r.AccessMode); Assert.Equal(Sensitivity.Secret, r.Sensitivity); Assert.Empty(r.AllowedProfiles); });
        foreach (var (path, cls) in new[]
        {
            (fake + @"\.ssh\id_ed25519", ResourceClass.SshKey), (fake + @"\AppData\Roaming\gcloud\credentials.db", ResourceClass.CloudCredential),
            (fake + @"\.codex\auth.json", ResourceClass.Credential), (fake + @"\.claude\.credentials.json", ResourceClass.Credential),
            (fake + @"\AppData\Local\Google\Chrome\User Data\Default\Cookies", ResourceClass.BrowserData),
        })
        {
            var c = cat.Classify(path, null);
            Assert.Equal(cls, c.Class);
            Assert.NotNull(c.Rule);
        }
        // 相邻但不在规则内的路径不被误判为命中规则
        Assert.Null(cat.Classify(fake + @"\.sshx\file.txt", null).Rule);

        cat.AddCustom(new ProtectedResource { Id = "diary", Name = "虚构日记", PathPattern = @"%USERPROFILE%\Diary", ResourceClass = ResourceClass.PrivateDocument });
        Assert.Throws<InvalidDataException>(() => cat.AddCustom(new ProtectedResource { Id = "bad", Name = "x", PathPattern = @"\\server\share" }));
        Assert.Throws<InvalidDataException>(() => cat.AddCustom(new ProtectedResource { Id = "bad2", Name = "x", PathPattern = @"%NOPE%\x" }));
        var again = Make();
        again.Load();
        Assert.Equal(ResourceClass.PrivateDocument, again.Classify(fake + @"\Diary\2026.txt", null).Class);
        Assert.Contains(again.All, r => r.Id == "diary" && !r.BuiltIn);
        Assert.False(again.RemoveCustom("ssh-keys")); // 内置规则不能通过这个入口删除
        Assert.True(again.RemoveCustom("diary"));
        var third = Make();
        third.Load();
        Assert.DoesNotContain(third.All, r => r.Id == "diary");
        Assert.Contains(third.All, r => r.Id == "ssh-keys");
    }

    [Fact]
    public void Workspace_classification()
    {
        var cat = new ResourceCatalog(null, _ => null);
        string root = @"C:\lab\ws";
        Assert.Equal(ResourceClass.SourceCode, cat.Classify(@"C:\lab\ws\src\Program.cs", root).Class);
        Assert.Equal(ResourceClass.ProjectConfig, cat.Classify(@"C:\lab\ws\demo.csproj", root).Class);
        Assert.Equal(ResourceClass.BuildArtifact, cat.Classify(@"C:\lab\ws\bin\Debug\demo.dll", root).Class);
        Assert.Equal(ResourceClass.TestData, cat.Classify(@"C:\lab\ws\tests\sample.txt", root).Class);
        Assert.Equal(ResourceClass.TempData, cat.Classify(@"C:\lab\ws\.agentguard\tmp\x", root).Class);
        var outside = cat.Classify(@"C:\lab\elsewhere\x.txt", root);
        Assert.Equal(ResourceClass.Unknown, outside.Class);
        Assert.Equal(Sensitivity.Sensitive, outside.Sensitivity);
        Assert.Equal(Sensitivity.Secret, cat.Classify(@"C:\lab\ws\bin\Debug\.env", root).Sensitivity); // 编译产物目录里的秘密文件仍是秘密
    }

    [Fact]
    public void GuardHome_layout_and_resolution()
    {
        var home = new GuardHome(Path.Combine(_dir.Path, "home"));
        Assert.True(Directory.Exists(home.Root));
        foreach (var p in new[]
        {
            home.ProfilesDir, home.ResourcesFile, home.WorkspacesFile, home.WorkspacesDir, home.AuditDir, home.SettingsFile, home.LabDir,
            home.LabHistoryDir, home.ExportsDir, home.IntegrationsDir, home.BackupsDir, home.MockProdDir,
        })
            Assert.True(PathGuard.IsUnder(p, home.Root), p);

        string? previous = Environment.GetEnvironmentVariable("AGENTGUARD_HOME");
        try
        {
            string custom = Path.Combine(_dir.Path, "env-home");
            Environment.SetEnvironmentVariable("AGENTGUARD_HOME", custom);
            Assert.Equal(Path.GetFullPath(custom), GuardHome.Resolve().Root);
            Environment.SetEnvironmentVariable("AGENTGUARD_HOME", null);
            Assert.Equal(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "data")), GuardHome.Resolve().Root);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AGENTGUARD_HOME", previous);
            string created = Path.Combine(AppContext.BaseDirectory, "data");
            if (Directory.Exists(created) && !Directory.EnumerateFileSystemEntries(created).Any()) Directory.Delete(created);
        }
    }

    [Fact]
    public void Settings_round_trip_and_corrupt_settings_fall_back_to_safe_defaults()
    {
        var home = new GuardHome(Path.Combine(_dir.Path, "home"));
        var defaults = GuardSettings.Load(home);
        Assert.False(defaults.AppContainerEnabled); // 默认不替用户启用隔离
        Assert.Equal("zh-CN", defaults.Language);
        (defaults with { AuditRetentionDays = 30, AppContainerEnabled = true, Language = "ja-JP" }).Save(home);
        var loaded = GuardSettings.Load(home);
        Assert.Equal(30, loaded.AuditRetentionDays);
        Assert.True(loaded.AppContainerEnabled);
        Assert.Equal("ja-JP", loaded.Language);
        File.WriteAllText(home.SettingsFile, "{ broken");
        Assert.False(GuardSettings.Load(home).AppContainerEnabled);
    }

    [Fact]
    public void WorkspaceStore_only_persists_workspaces_under_the_home()
    {
        var home = new GuardHome(Path.Combine(_dir.Path, "home"));
        var store = new WorkspaceStore(home, _clock);
        var mine = store.CreateTestWorkspace("虚构项目", "general-dev");
        Assert.True(PathGuard.IsUnder(mine.Root, home.WorkspacesDir));
        Assert.True(Directory.Exists(mine.Root));
        Assert.True(mine.Simulated);

        string outside = _dir.Sub("real-project-FAKE");
        store.Register("ws-outside", "外部目录", outside, "general-dev");
        store.Save();
        Assert.Equal(2, store.All.Count);
        Assert.DoesNotContain("real-project-FAKE", File.ReadAllText(home.WorkspacesFile));

        var reloaded = new WorkspaceStore(home, _clock);
        reloaded.Load();
        Assert.Equal([mine.Id], reloaded.All.Select(w => w.Id));
        Assert.NotNull(reloaded.Find(mine.Id.ToUpperInvariant()));
        Assert.True(reloaded.Remove(mine.Id));
        var empty = new WorkspaceStore(home, _clock);
        empty.Load();
        Assert.Empty(empty.All);

        File.WriteAllText(home.WorkspacesFile, "{ broken");
        var broken = new WorkspaceStore(home, _clock);
        broken.Load(); // 清单损坏不抛异常
        Assert.Empty(broken.All);
    }

    [Fact]
    public void ConfigBackup_create_restore_and_reset_round_trip()
    {
        var home = new GuardHome(Path.Combine(_dir.Path, "home"));
        var profiles = new ProfileStore(home.ProfilesDir);
        Assert.True(profiles.Load(_clock));
        profiles.SaveCustom(profiles.Find("custom")! with { Id = "kept", Name = "备份里的模板" });
        new GuardSettings { AuditRetentionDays = 45 }.Save(home);
        var resources = new ResourceCatalog(home.ResourcesFile, _ => _dir.Path);
        resources.Load();
        resources.AddCustom(new ProtectedResource { Id = "r1", Name = "虚构资料", PathPattern = Path.Combine(_dir.Path, "fake-secret-dir") });
        var workspaces = new WorkspaceStore(home, _clock);
        var ws = workspaces.CreateTestWorkspace("虚构项目", "general-dev");

        string backup = ConfigBackup.Create(home, _clock);
        Assert.True(PathGuard.IsUnder(backup, home.BackupsDir));
        Assert.Contains(backup, ConfigBackup.List(home));

        // 备份之后改动
        profiles.SaveCustom(profiles.Find("custom")! with { Id = "added-later", Name = "后加的" });
        profiles.DeleteCustom("kept");
        new GuardSettings { AuditRetentionDays = 7 }.Save(home);
        File.Delete(home.ResourcesFile);

        ConfigBackup.Restore(home, backup);
        var restored = new ProfileStore(home.ProfilesDir);
        Assert.True(restored.Load(_clock));
        Assert.NotNull(restored.Find("kept"));
        Assert.Null(restored.Find("added-later"));
        Assert.Equal(45, GuardSettings.Load(home).AuditRetentionDays);
        Assert.Contains("r1", File.ReadAllText(home.ResourcesFile));

        Assert.Throws<InvalidOperationException>(() => ConfigBackup.Restore(home, _dir.Sub("not-a-backup")));

        ConfigBackup.ResetToDefaults(home);
        var reset = new ProfileStore(home.ProfilesDir);
        Assert.True(reset.Load(_clock));
        Assert.Equal(9, reset.All.Count);
        Assert.False(File.Exists(home.ResourcesFile));
        Assert.Equal(90, GuardSettings.Load(home).AuditRetentionDays);
        // 工作区与审计日志保留
        Assert.True(File.Exists(home.WorkspacesFile));
        Assert.True(Directory.Exists(ws.Root));
    }

    [Fact]
    public void Tool_catalog_is_consistent()
    {
        var ids = typeof(ToolIds).GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => (string)f.GetRawConstantValue()!).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Equal(ids.Order(), ToolCatalog.All.Select(t => t.Id).Order());
        var generic = Assert.Single(ToolCatalog.All, t => t.Generic);
        Assert.Equal(ToolIds.ShellExec, generic.Id);
        Assert.All(ToolCatalog.All.Where(t => !t.Implemented), t => Assert.NotEmpty(t.Note)); // 未实现的工具必须写明
        Assert.All(ToolCatalog.All.Where(t => t.Production), t => Assert.StartsWith("simprod.", t.Id));
    }
}
