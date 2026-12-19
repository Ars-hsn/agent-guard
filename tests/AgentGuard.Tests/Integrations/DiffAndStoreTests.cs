using System.Text.Json;
using AgentGuard.Core;
using AgentGuard.Integrations;

namespace AgentGuard.Tests.Integrations;

public class TextDiffTests
{
    private static List<string> Body(string diff) => diff.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(2).Where(l => !l.StartsWith("@@")).ToList();

    [Fact]
    public void Empty_before_shows_everything_as_added()
    {
        string diff = TextDiff.Unified("", "a\nb\nc\n", "当前配置", "建议配置");
        Assert.StartsWith("--- 当前配置\n+++ 建议配置\n", diff);
        Assert.Equal(new[] { "+a", "+b", "+c" }, Body(diff));
    }

    [Fact]
    public void Single_line_change_is_minus_then_plus_with_context()
    {
        string before = string.Join("\n", Enumerable.Range(1, 20).Select(i => "line" + i));
        string after = before.Replace("line10", "LINE-TEN");
        var body = Body(TextDiff.Unified(before, after, "a", "b"));
        Assert.Contains("-line10", body);
        Assert.Contains("+LINE-TEN", body);
        Assert.Single(body, l => l.StartsWith('-'));
        Assert.Single(body, l => l.StartsWith('+'));
        Assert.Contains(" line9", body);
        Assert.Contains(" line11", body);
        Assert.DoesNotContain(" line1", body);   // 远处的行不出现
        Assert.DoesNotContain(" line20", body);
        Assert.True(body.IndexOf("-line10") < body.IndexOf("+LINE-TEN"));
    }

    [Fact]
    public void Identical_texts_have_no_changes()
    {
        string diff = TextDiff.Unified("x\ny\n", "x\r\ny", "a", "b");
        Assert.DoesNotContain(Body(diff), l => l.StartsWith('+') || l.StartsWith('-'));
        Assert.Contains("没有差异", diff);
    }

    [Fact]
    public void Applying_the_diff_reproduces_the_after_text()
    {
        string before = "[a]\nx = 1\ny = 2\n\n[b]\nz = 3\nkeep = true\n";
        string after = "[a]\nx = 1\ny = 5\nnew = 1\n\n[c]\nkeep = true\ntail = 0\n";
        var body = Body(TextDiff.Unified(before, after, "a", "b"));
        // 两段文本都短于上下文窗口，所以差异覆盖全文：去掉删除行就是 after，去掉新增行就是 before。
        Assert.Equal(after.TrimEnd('\n').Split('\n'), body.Where(l => !l.StartsWith('-')).Select(l => l[1..]).ToArray());
        Assert.Equal(before.TrimEnd('\n').Split('\n'), body.Where(l => !l.StartsWith('+')).Select(l => l[1..]).ToArray());
    }

    [Fact]
    public void Distant_changes_become_separate_hunks()
    {
        string before = string.Join("\n", Enumerable.Range(1, 60).Select(i => "l" + i));
        string after = before.Replace("l5\n", "L5\n").Replace("l50\n", "L50\n");
        string diff = TextDiff.Unified(before, after, "a", "b");
        Assert.Equal(2, diff.Split('\n').Count(l => l.StartsWith("@@")));
    }

    [Fact]
    public void Null_inputs_do_not_throw()
    {
        string diff = TextDiff.Unified(null!, null!, "a", "b");
        Assert.Contains("没有差异", diff);
    }
}

public class SuggestionStoreTests : IDisposable
{
    private readonly string _root = Fixture.NewTempDir();
    private readonly GuardHome _home;
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero));

    public SuggestionStoreTests() { _home = new GuardHome(Path.Combine(_root, "home")); }
    public void Dispose() => Fixture.Cleanup(_root);

    private static IntegrationSuggestion Claude() => ClaudeCodeIntegration.Generate(Fixture.Profile("general-dev"), Fixture.Catalog(), Fixture.WorkspaceExample);
    private static IntegrationSuggestion Codex() => CodexIntegration.Generate(Fixture.Profile("general-dev"), Fixture.Catalog(), Fixture.WorkspaceExample);

    [Fact]
    public void Save_writes_files_and_manifest_under_integrations_dir()
    {
        var s = Claude();
        string dir = SuggestionStore.Save(_home, s, _clock);
        Assert.StartsWith(Path.GetFullPath(_home.IntegrationsDir) + "\\claude-code\\", dir, StringComparison.OrdinalIgnoreCase);
        foreach (var f in s.Files)
            Assert.Equal(f.Content, File.ReadAllText(Path.Combine(dir, f.RelativePath.Replace('/', '\\'))));

        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "suggestion.json")));
        Assert.Equal("Claude Code", doc.RootElement.GetProperty("product").GetString());
        Assert.Equal("general-dev", doc.RootElement.GetProperty("profileId").GetString());
        Assert.Contains("未应用", doc.RootElement.GetProperty("status").GetString());
        var files = doc.RootElement.GetProperty("files").EnumerateArray().ToList();
        Assert.Equal(s.Files.Count, files.Count);
        Assert.All(files, e => Assert.Equal(64, e.GetProperty("sha256").GetString()!.Length));
    }

    [Fact]
    public void Versions_lists_newest_first_and_keeps_products_apart()
    {
        string first = SuggestionStore.Save(_home, Claude(), _clock);
        string sameSecond = SuggestionStore.Save(_home, Claude(), _clock);   // 同一秒：不能覆盖上一版
        _clock.Advance(TimeSpan.FromMinutes(5));
        string later = SuggestionStore.Save(_home, Claude(), _clock);
        string codex = SuggestionStore.Save(_home, Codex(), _clock);

        Assert.NotEqual(first, sameSecond);
        var claudeVersions = SuggestionStore.Versions(_home, ClaudeCodeIntegration.ProductName);
        Assert.Equal(3, claudeVersions.Count);
        Assert.Equal(later, claudeVersions[0]);
        Assert.Equal(new[] { codex }, SuggestionStore.Versions(_home, CodexIntegration.ProductName));
        Assert.Empty(SuggestionStore.Versions(_home, "不存在的产品"));
    }

    [Theory]
    [InlineData(@"..\escape.txt")]
    [InlineData(@"claude\..\..\..\escape.txt")]
    [InlineData(@"C:\Windows\Temp\escape.txt")]
    [InlineData(@"\escape.txt")]
    [InlineData("/escape.txt")]
    [InlineData("claude/file.txt:stream")]
    [InlineData("")]
    public void Save_rejects_paths_that_leave_the_directory(string relativePath)
    {
        var s = Claude() with { Files = [new GeneratedFile("claude/ok.txt", "ok", "合法文件"), new GeneratedFile(relativePath, "escape", "越界文件")] };
        Assert.Throws<InvalidDataException>(() => SuggestionStore.Save(_home, s, _clock));
        Assert.False(File.Exists(Path.Combine(_root, "escape.txt")));
        // 校验在写入之前完成：合法的那个文件也不应该被写出来。
        Assert.False(Directory.Exists(_home.IntegrationsDir) && Directory.EnumerateFiles(_home.IntegrationsDir, "ok.txt", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public void Isolated_claude_dir_is_laid_out_as_a_config_dir()
    {
        var plan = IsolatedConfigTest.Prepare(_home, Claude());
        Assert.StartsWith(Path.GetFullPath(_home.IntegrationsDir) + "\\isolated-test\\", plan.Directory, StringComparison.OrdinalIgnoreCase);
        using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(plan.Directory, "settings.json"))))
            Assert.True(doc.RootElement.GetProperty("permissions").GetProperty("deny").GetArrayLength() > 0);
        using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(plan.Directory, "settings.with-hook.json"))))
        {
            string command = doc.RootElement.GetProperty("hooks").GetProperty("PreToolUse")[0].GetProperty("hooks")[0].GetProperty("command").GetString()!;
            Assert.Contains(Path.Combine(plan.Directory, "hooks", "agentguard-pretooluse.ps1"), command);
        }
        Assert.True(File.Exists(Path.Combine(plan.Directory, "hooks", "agentguard-pretooluse.ps1")));
        Assert.True(File.Exists(Path.Combine(plan.Directory, "agents", "readonly-reviewer.md")));
        Assert.Contains(plan.CommandLines, c => c.Contains("CLAUDE_CONFIG_DIR") && c.Contains(plan.Directory));
        Assert.Contains(plan.Notes, n => n.Contains("未执行（需要用户本人操作）"));
    }

    [Fact]
    public void Isolated_codex_dir_is_laid_out_as_codex_home()
    {
        var plan = IsolatedConfigTest.Prepare(_home, Codex());
        Assert.True(File.Exists(Path.Combine(plan.Directory, "config.toml")));
        Assert.True(File.Exists(Path.Combine(plan.Directory, "agentguard-general-dev.config.toml")));
        Assert.True(File.Exists(Path.Combine(plan.Directory, "rules", "agentguard.rules")));
        Assert.True(File.Exists(Path.Combine(plan.Directory, "variants", "config.permissions-profile.toml")));
        Assert.Contains(plan.CommandLines, c => c.Contains("CODEX_HOME") && c.Contains(plan.Directory));
        Assert.Contains(plan.CommandLines, c => c == "codex --profile agentguard-general-dev");
        Assert.Contains(plan.CommandLines, c => c.Contains("execpolicy check"));
        Assert.Contains(plan.Notes, n => n.Contains("未执行（需要用户本人操作）"));
    }

    [Fact]
    public void Isolated_prepare_replaces_previous_content_and_rejects_unknown_products()
    {
        var plan = IsolatedConfigTest.Prepare(_home, Claude());
        string stray = Path.Combine(plan.Directory, "stray.txt");
        File.WriteAllText(stray, "old");
        IsolatedConfigTest.Prepare(_home, Claude());
        Assert.False(File.Exists(stray));
        Assert.Throws<ArgumentException>(() => IsolatedConfigTest.Prepare(_home, Claude() with { Product = "别的产品" }));
    }
}
