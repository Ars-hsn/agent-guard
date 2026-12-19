using AgentGuard.Core;
using AgentGuard.Integrations;

namespace AgentGuard.Tests.Integrations;

public class CodexIntegrationTests
{
    private static IntegrationSuggestion Generate(string profileId = "general-dev") =>
        CodexIntegration.Generate(Fixture.Profile(profileId), Fixture.Catalog(), Fixture.WorkspaceExample);

    private static string Content(IntegrationSuggestion s, string path) => s.Files.Single(f => f.RelativePath == path).Content;

    /// <summary>去掉注释行，只看真正会被 Codex 读到的内容。</summary>
    private static List<string> ActiveLines(string toml) =>
        toml.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();

    [Fact]
    public void Generates_expected_files_with_review_header()
    {
        var s = Generate();
        Assert.Equal(CodexIntegration.ProductName, s.Product);
        var paths = s.Files.Select(f => f.RelativePath).ToList();
        Assert.Contains("codex/config.suggested.toml", paths);
        Assert.Contains("codex/agentguard-general-dev.config.toml", paths);
        Assert.Contains("codex/config.permissions-profile.suggested.toml", paths);
        Assert.Contains("codex/rules/agentguard.rules", paths);
        Assert.Contains("codex/README-APPLY.md", paths);
        Assert.DoesNotContain(paths, p => p.Contains("hooks")); // hooks.json 的结构没有核实，不生成
        foreach (var f in s.Files)
        {
            Assert.Contains("Agent Guard", f.Content);
            Assert.Contains("没有被自动应用", f.Content);
            Assert.Contains("2026-12-19", f.Content);
            if (f.RelativePath.EndsWith(".toml") || f.RelativePath.EndsWith(".rules"))
                Assert.StartsWith("#", f.Content);
        }
    }

    [Fact]
    public void Main_config_uses_current_keys()
    {
        var lines = ActiveLines(Content(Generate(), "codex/config.suggested.toml"));
        Assert.Contains("approval_policy = \"on-request\"", lines);
        Assert.Contains("sandbox_mode = \"workspace-write\"", lines);
        Assert.Contains("[sandbox_workspace_write]", lines);
        Assert.Contains("network_access = false", lines);
        Assert.Contains("[windows]", lines);
        Assert.Contains(lines, l => l.StartsWith("sandbox = \""));
        Assert.Contains("[shell_environment_policy]", lines);
        Assert.Contains("inherit = \"core\"", lines);
        Assert.Contains("ignore_default_excludes = false", lines);
        Assert.Contains(lines, l => l.StartsWith("exclude = [") && l.Contains("\"*TOKEN*\""));
        // 根键必须出现在第一个表头之前，否则会被当成表里的键。
        int firstTable = lines.FindIndex(l => l.StartsWith('['));
        Assert.True(lines.IndexOf("sandbox_mode = \"workspace-write\"") < firstTable);
        Assert.DoesNotContain(lines, l => l.StartsWith("default_permissions")); // 两种写法互斥
    }

    [Fact]
    public void Retired_keys_are_never_emitted()
    {
        var catalog = Fixture.Catalog();
        foreach (var profile in Fixture.Profiles())
        {
            foreach (var f in CodexIntegration.Generate(profile, catalog, Fixture.WorkspaceExample).Files.Where(f => f.RelativePath.EndsWith(".toml")))
            {
                var lines = ActiveLines(f.Content);
                Assert.DoesNotContain(lines, l => l.Contains("untrusted"));
                Assert.DoesNotContain(lines, l => l.Contains("on-failure"));
                Assert.DoesNotContain(lines, l => l.StartsWith("[profiles"));
                Assert.DoesNotContain(lines, l => l.StartsWith("profile ="));
                Assert.DoesNotContain(lines, l => l.Contains("danger-full-access"));
                Assert.DoesNotContain(lines, l => l.StartsWith("approval_policy") && l.Contains("never"));
            }
        }
    }

    [Fact]
    public void Permission_profile_variant_denies_every_protected_resource()
    {
        var catalog = Fixture.Catalog();
        string toml = Content(Generate(), "codex/config.permissions-profile.suggested.toml");
        var lines = ActiveLines(toml);
        Assert.Contains("default_permissions = \"agentguard-general-dev\"", lines);
        Assert.Contains("[permissions.agentguard-general-dev.filesystem]", lines);
        Assert.Contains("extends = \":workspace\"", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("sandbox_mode"));      // 互斥
        Assert.DoesNotContain(lines, l => l == "[sandbox_workspace_write]");
        foreach (var rule in catalog.All)
            Assert.Contains(lines, l => l.StartsWith($"\"~/{Fixture.HomeRelative(catalog, rule)}\" = \"deny\""));
        Assert.Contains("互斥", toml);
        Assert.Contains("mxc 或 elevated", toml);
    }

    [Fact]
    public void Every_protected_resource_also_appears_in_the_apply_readme()
    {
        var catalog = Fixture.Catalog();
        string readme = Content(Generate(), "codex/README-APPLY.md");
        foreach (var rule in catalog.All) Assert.Contains($"~/{Fixture.HomeRelative(catalog, rule)}", readme);
    }

    [Theory]
    [InlineData("custom", "read-only", ":read-only")]
    [InlineData("general-dev", "workspace-write", ":workspace")]
    public void Sandbox_mode_follows_profile(string profileId, string mode, string extends)
    {
        var s = Generate(profileId);
        Assert.Contains($"sandbox_mode = \"{mode}\"", ActiveLines(Content(s, "codex/config.suggested.toml")));
        Assert.Contains($"extends = \"{extends}\"", ActiveLines(Content(s, "codex/config.permissions-profile.suggested.toml")));
    }

    [Fact]
    public void Network_follows_profile()
    {
        Assert.Contains("network_access = true", ActiveLines(Content(Generate("web-dev"), "codex/config.suggested.toml")));
        Assert.Contains("network_access = false", ActiveLines(Content(Generate("coursework"), "codex/config.suggested.toml")));
    }

    [Fact]
    public void Rules_prompt_for_production_channels_and_forbid_cloud_deletes()
    {
        string rules = Content(Generate(), "codex/rules/agentguard.rules");
        Assert.Contains("pattern = [\"ssh\"]", rules);
        Assert.Contains("pattern = [\"gcloud\"]", rules);
        Assert.Contains("pattern = [\"gcloud\", \"compute\", \"instances\", \"delete\"]", rules);
        Assert.Contains("decision = \"prompt\"", rules);
        Assert.Contains("decision = \"forbidden\"", rules);
        Assert.DoesNotContain("decision = \"allow\"", rules);
        Assert.Equal(rules.Split("prefix_rule(").Length - 1, rules.Split("justification = ").Length - 1);
    }

    [Fact]
    public void Apply_steps_put_acl_cleanup_before_leaving_full_access()
    {
        var s = Generate();
        var steps = s.ApplySteps.ToList();
        int acl = steps.FindIndex(x => x.Contains("icacls") && x.Contains("收回沙盒用户组"));
        int trial = steps.FindIndex(x => x.Contains("--profile"));
        int main = steps.FindIndex(x => x.Contains("danger-full-access"));
        Assert.True(acl >= 0 && trial > acl && main > acl, "收回访问权限必须排在启用沙盒之前");
        Assert.Contains(steps, x => x.Contains("CODEX_HOME"));
        Assert.Contains(steps, x => x.Contains("bak-agentguard"));
        Assert.Contains(steps, x => x.Contains("Agent Guard 不会执行这一步"));
        Assert.Contains(s.Warnings, w => w.Contains("没有被应用"));
        Assert.Contains(s.Warnings, w => w.Contains("摘要工具"));
        Assert.NotEmpty(s.RollbackSteps);
    }

    [Fact]
    public void No_generated_file_contains_the_user_name()
    {
        var catalog = Fixture.Catalog();
        foreach (var profile in Fixture.Profiles())
        {
            var s = CodexIntegration.Generate(profile, catalog, Fixture.WorkspaceExample);
            foreach (var f in s.Files) Assert.DoesNotContain(Fixture.FakeUserName, f.Content, StringComparison.OrdinalIgnoreCase);
            foreach (var step in s.ApplySteps.Concat(s.RollbackSteps).Concat(s.Warnings)) Assert.DoesNotContain(Fixture.FakeUserName, step, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Capabilities_are_well_formed_and_include_what_is_not_possible()
    {
        var rows = CodexIntegration.Capabilities;
        Assert.NotEmpty(rows);
        Assert.All(rows, r =>
        {
            Assert.Contains(r.Status, new[] { "可用", "部分可用", "不可用" });
            Assert.StartsWith("https://", r.SourceUrl);
            Assert.False(string.IsNullOrWhiteSpace(r.Limitation));
        });
        Assert.Contains(rows, r => r.Status == "不可用" && r.Capability.Contains("子代理"));
        Assert.Contains(rows, r => r.Status == "不可用" && r.Capability.Contains("MCP"));
        Assert.Contains(rows, r => r.Status == "不可用" && r.Capability.Contains("Agent Guard"));
        Assert.Contains(rows, r => r.Status == "部分可用" && r.Capability.Contains("读取凭据目录"));
    }

    // ---------------------------------------------------------------- 兼容性检查

    [Fact]
    public void Compatibility_flags_the_audited_configuration()
    {
        const string toml = """
            sandbox_mode = "danger-full-access"
            approval_policy = "never"
            web_search = "live"

            [windows]
            sandbox = "elevated"

            [projects."C:\\Fictional\\Project"]
            trust_level = "trusted"
            """;
        var f = CodexIntegration.CheckCompatibility(toml);
        Assert.Contains(f, x => x.Severity == "warning" && x.Message.Contains("danger-full-access") && x.Message.Contains("完整身份"));
        Assert.Contains(f, x => x.Severity == "warning" && x.Message.Contains("never"));
        Assert.Contains(f, x => x.Severity == "warning" && x.Message.Contains("同时出现") && x.Message.Contains("顺序不能反"));
        Assert.Contains(f, x => x.Severity == "warning" && x.Message.Contains("shell_environment_policy"));
        Assert.Contains(f, x => x.Message.Contains("1 个项目被标为 trusted"));
        Assert.DoesNotContain(f, x => x.Message.Contains("Fictional")); // 不回显路径
        Assert.DoesNotContain(f, x => x.Severity == "error");
    }

    [Fact]
    public void Compatibility_flags_retired_untrusted_as_error()
    {
        var f = CodexIntegration.CheckCompatibility("approval_policy = \"untrusted\"\nsandbox_mode = \"read-only\"\n");
        Assert.Contains(f, x => x.Severity == "error" && x.Message.Contains("untrusted") && x.Message.Contains("无法启动"));
    }

    [Fact]
    public void Compatibility_flags_profiles_tables_and_mixed_modes()
    {
        const string toml = """
            profile = "old"
            sandbox_mode = "workspace-write"
            default_permissions = "x"
            approval_policy = "on-failure"

            [profiles.old]
            sandbox_mode = "read-only"

            [permissions.x.filesystem]
            "~/.ssh" = "deny"

            [shell_environment_policy]
            inherit = "all"
            """;
        var f = CodexIntegration.CheckCompatibility(toml);
        Assert.Contains(f, x => x.Severity == "warning" && x.Message.Contains("[profiles.") && x.Message.Contains("0.134.0"));
        Assert.Contains(f, x => x.Severity == "warning" && x.Message.Contains("顶层的 profile"));
        Assert.Contains(f, x => x.Severity == "warning" && x.Message.Contains("互斥"));
        Assert.Contains(f, x => x.Severity == "warning" && x.Message.Contains("on-failure"));
        Assert.Contains(f, x => x.Severity == "warning" && x.Message.Contains("ignore_default_excludes"));
        Assert.Contains(f, x => x.Message.Contains("inherit 是 all"));
    }

    [Fact]
    public void Compatibility_accepts_both_generated_variants()
    {
        var s = Generate();
        foreach (var path in new[] { "codex/config.suggested.toml", "codex/config.permissions-profile.suggested.toml", "codex/agentguard-general-dev.config.toml" })
        {
            var f = CodexIntegration.CheckCompatibility(Content(s, path));
            Assert.DoesNotContain(f, x => x.Severity is "error" or "warning");
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("\0\u0001\u0002 binary ]]]] [[[[ ==== \"\"\"")]
    [InlineData("just some prose without any toml")]
    [InlineData("[unterminated\nkey")]
    [InlineData("a = [1,\n2,\n")]
    [InlineData("= = =\n[]\n\"\" = \"\"")]
    public void Compatibility_never_throws(string input)
    {
        var f = CodexIntegration.CheckCompatibility(input);
        Assert.NotEmpty(f);
        Assert.All(f, x => Assert.Contains(x.Severity, new[] { "info", "warning", "error" }));
    }

    [Fact]
    public void Compatibility_reports_garbage_as_error()
    {
        var f = CodexIntegration.CheckCompatibility("just some prose without any toml");
        Assert.Contains(f, x => x.Severity == "error");
    }

    [Fact]
    public void Compatibility_does_not_echo_secret_looking_values()
    {
        const string secret = "sk-FICTIONALVALUE0123456789abcdef";
        string toml = $"""
            sandbox_mode = "{secret}"
            approval_policy = "{secret}"

            [windows]
            sandbox = "{secret}"

            [mcp_servers.fictional.env]
            API_TOKEN = "{secret}"
            """;
        var f = CodexIntegration.CheckCompatibility(toml);
        Assert.DoesNotContain(f, x => x.Message.Contains(secret));
        Assert.Contains(f, x => x.Message.Contains("MCP") && x.Message.Contains("不显示"));
    }
}
