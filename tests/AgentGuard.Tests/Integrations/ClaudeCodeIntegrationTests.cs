using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentGuard.Core;
using AgentGuard.Integrations;

namespace AgentGuard.Tests.Integrations;

public class ClaudeCodeIntegrationTests
{
    private static IntegrationSuggestion Generate(string profileId = "general-dev") =>
        ClaudeCodeIntegration.Generate(Fixture.Profile(profileId), Fixture.Catalog(), Fixture.WorkspaceExample);

    private static string File(IntegrationSuggestion s, string path) => s.Files.Single(f => f.RelativePath == path).Content;

    private static List<string> Rules(IntegrationSuggestion s, string kind)
    {
        using var doc = JsonDocument.Parse(File(s, "claude/settings.suggested.json"));
        return doc.RootElement.GetProperty("permissions").GetProperty(kind).EnumerateArray().Select(e => e.GetString()!).ToList();
    }

    [Fact]
    public void Every_json_file_parses_for_every_builtin_profile()
    {
        var catalog = Fixture.Catalog();
        foreach (var profile in Fixture.Profiles())
        {
            var s = ClaudeCodeIntegration.Generate(profile, catalog, Fixture.WorkspaceExample);
            Assert.Equal(ClaudeCodeIntegration.ProductName, s.Product);
            Assert.Equal(profile.Id, s.ProfileId);
            foreach (var f in s.Files)
            {
                Assert.False(string.IsNullOrWhiteSpace(f.Content), f.RelativePath);
                if (f.RelativePath.EndsWith(".json", StringComparison.Ordinal))
                {
                    using var doc = JsonDocument.Parse(f.Content); // 不允许注释：必须是严格合法的 JSON
                    Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
                    Assert.Contains(s.Files, x => x.RelativePath == f.RelativePath + ".README.txt");
                }
            }
        }
    }

    [Fact]
    public void Every_protected_resource_is_denied_for_read_and_edit()
    {
        var catalog = Fixture.Catalog();
        var deny = Rules(Generate(), "deny");
        Assert.NotEmpty(catalog.All);
        foreach (var rule in catalog.All)
        {
            string rel = Fixture.HomeRelative(catalog, rule);
            Assert.Contains($"Read(~/{rel})", deny);
            Assert.Contains($"Edit(~/{rel})", deny);
        }
        Assert.Contains("Read(~/.ssh/**)", deny);   // 目录类资源同时带 /** 写法
        Assert.Contains("Read(**/.env)", deny);
    }

    [Fact]
    public void Production_commands_are_ask_rules_and_never_allowed()
    {
        var s = Generate();
        var ask = Rules(s, "ask");
        var allow = Rules(s, "allow");
        foreach (var cmd in new[] { "ssh", "scp", "gcloud" }) Assert.Contains($"Bash({cmd} *)", ask);
        Assert.DoesNotContain(allow, a => a.Contains("ssh") || a.Contains("gcloud") || a.Contains("scp"));
        Assert.DoesNotContain(allow, a => a is "Bash" or "Bash(*)");
    }

    [Fact]
    public void Settings_use_only_confirmed_keys()
    {
        using var doc = JsonDocument.Parse(File(Generate(), "claude/settings.suggested.json"));
        Assert.Equal(new[] { "permissions" }, doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
        var perms = doc.RootElement.GetProperty("permissions");
        Assert.Equal(new[] { "allow", "ask", "defaultMode", "deny", "disableBypassPermissionsMode" }, perms.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal("disable", perms.GetProperty("disableBypassPermissionsMode").GetString());
        Assert.False(perms.TryGetProperty("additionalDirectories", out _));
    }

    [Theory]
    [InlineData("general-dev", "acceptEdits")]
    [InlineData("custom", "plan")]
    [InlineData("prod-maintenance", "default")]
    [InlineData("infra-readonly", "default")]
    public void Default_mode_follows_profile(string profileId, string expected)
    {
        using var doc = JsonDocument.Parse(File(Generate(profileId), "claude/settings.suggested.json"));
        Assert.Equal(expected, doc.RootElement.GetProperty("permissions").GetProperty("defaultMode").GetString());
        Assert.NotEqual("bypassPermissions", expected);
    }

    [Fact]
    public void No_generated_file_contains_the_user_name()
    {
        var catalog = Fixture.Catalog();
        foreach (var profile in Fixture.Profiles())
            foreach (var f in ClaudeCodeIntegration.Generate(profile, catalog, Fixture.WorkspaceExample).Files)
                Assert.DoesNotContain(Fixture.FakeUserName, f.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Hook_fragment_uses_documented_shape()
    {
        using var doc = JsonDocument.Parse(File(Generate(), "claude/hooks/settings.hooks-fragment.json"));
        var entry = doc.RootElement.GetProperty("hooks").GetProperty("PreToolUse")[0];
        Assert.Contains("Read", entry.GetProperty("matcher").GetString());
        var hook = entry.GetProperty("hooks")[0];
        Assert.Equal("command", hook.GetProperty("type").GetString());
        Assert.Equal("powershell", hook.GetProperty("shell").GetString());
        Assert.Equal("block", hook.GetProperty("onFailure").GetString());
        Assert.Contains("agentguard-pretooluse.ps1", hook.GetProperty("command").GetString());
    }

    [Fact]
    public void Hook_script_is_ascii_and_fails_closed()
    {
        string script = File(Generate(), "claude/hooks/agentguard-pretooluse.ps1");
        Assert.All(script, c => Assert.True(c < 128, $"非 ASCII 字符: U+{(int)c:X4}"));
        Assert.Contains("exit 2", script);
        Assert.Contains("permissionDecision", script);
        Assert.Contains("agent_type", script);
        Assert.Contains(@"'%USERPROFILE%\.ssh'", script);
        Assert.DoesNotContain("Out-File", script);
        Assert.DoesNotContain("Add-Content", script);
    }

    [Fact]
    public void Subagent_sample_restricts_tools()
    {
        string agent = File(Generate(), "claude/agents/readonly-reviewer.md");
        Assert.StartsWith("---\n", agent);
        Assert.Contains("tools: Read, Grep, Glob", agent);
        Assert.DoesNotContain("Bash", agent.Split("---")[1]);
    }

    [Fact]
    public void Managed_sample_carries_the_same_denies()
    {
        var s = Generate();
        using var doc = JsonDocument.Parse(File(s, "claude/managed-settings.sample.json"));
        var managedDeny = doc.RootElement.GetProperty("permissions").GetProperty("deny").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Equal(Rules(s, "deny"), managedDeny);
        Assert.Contains("管理员", File(s, "claude/managed-settings.sample.json.README.txt"));
    }

    [Fact]
    public void Warnings_state_the_documented_limits()
    {
        var s = Generate();
        string all = string.Join("\n", s.Warnings);
        Assert.Contains("没有被应用", all);
        Assert.Contains("不是安全边界", all);
        Assert.Contains("WSL2", all);
        Assert.Contains("不能推翻", all);
        Assert.Contains("自己去读文件", all);
        Assert.NotEmpty(s.ApplySteps);
        Assert.NotEmpty(s.RollbackSteps);
        Assert.Contains(s.ApplySteps, x => x.Contains("CLAUDE_CONFIG_DIR"));
        Assert.Contains(s.ApplySteps, x => x.Contains("bak-agentguard"));
    }

    [Fact]
    public void Capabilities_are_well_formed_and_include_what_is_not_possible()
    {
        var rows = ClaudeCodeIntegration.Capabilities;
        Assert.NotEmpty(rows);
        Assert.All(rows, r =>
        {
            Assert.Contains(r.Status, new[] { "可用", "部分可用", "不可用" });
            Assert.StartsWith("https://", r.SourceUrl);
            Assert.False(string.IsNullOrWhiteSpace(r.Limitation));
        });
        Assert.Contains(rows, r => r.Status == "不可用" && r.Capability.Contains("子进程"));
        Assert.Contains(rows, r => r.Status == "不可用" && r.Capability.Contains("沙盒"));
        Assert.Contains(rows, r => r.Status == "不可用" && r.Capability.Contains("Agent Guard"));
    }

    [Fact]
    public void ReadOnly_resource_denies_edit_but_not_read()
    {
        string dir = Fixture.NewTempDir();
        try
        {
            var custom = new ResourceCatalog(Path.Combine(dir, "custom.json"), name => name == "USERPROFILE" ? Fixture.FakeHome : null);
            custom.Load();
            custom.AddCustom(new ProtectedResource
            {
                Id = "notes", Name = "虚构私人笔记", PathPattern = @"%USERPROFILE%\FictionalNotes",
                ResourceClass = ResourceClass.PrivateDocument, AccessMode = AccessMode.ReadOnly,
            });
            var s = ClaudeCodeIntegration.Generate(Fixture.Profile("general-dev"), custom, Fixture.WorkspaceExample);
            var deny = Rules(s, "deny");
            Assert.Contains("Edit(~/FictionalNotes)", deny);          // 只读：拒绝编辑
            Assert.DoesNotContain("Read(~/FictionalNotes)", deny);    // 只读：不拒绝读取
        }
        finally { Fixture.Cleanup(dir); }
    }

    // ---------------------------------------------------------------- 兼容性检查

    [Fact]
    public void Compatibility_flags_missing_permissions()
    {
        var f = ClaudeCodeIntegration.CheckCompatibility("""{ "autoMode": { "environment": "x" } }""");
        Assert.Contains(f, x => x.Severity == "warning" && x.Message.Contains("permissions"));
    }

    [Fact]
    public void Compatibility_flags_bypass_mode_as_error()
    {
        var f = ClaudeCodeIntegration.CheckCompatibility("""{ "permissions": { "defaultMode": "bypassPermissions", "deny": [] } }""");
        Assert.Contains(f, x => x.Severity == "error" && x.Message.Contains("bypassPermissions"));
        Assert.Contains(f, x => x.Severity == "warning" && x.Message.Contains("deny"));
    }

    [Fact]
    public void Compatibility_lists_missing_protected_resources()
    {
        var f = ClaudeCodeIntegration.CheckCompatibility("""{ "permissions": { "deny": ["Read(~/.ssh/**)"] } }""");
        var missing = Assert.Single(f, x => x.Severity == "warning" && x.Message.Contains("没有对应的 Read 拒绝规则"));
        Assert.DoesNotContain("SSH 密钥目录", missing.Message);
        Assert.Contains("Google Cloud", missing.Message);
    }

    [Fact]
    public void Compatibility_accepts_the_generated_settings()
    {
        var f = ClaudeCodeIntegration.CheckCompatibility(File(Generate(), "claude/settings.suggested.json"));
        Assert.DoesNotContain(f, x => x.Severity is "error" or "warning");
        Assert.Contains(f, x => x.Message.Contains("都有对应的 Read 拒绝规则"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{")]
    [InlineData("[1,2,3]")]
    [InlineData("not json at all \0\u0001 %%%")]
    [InlineData("""{ "permissions": "oops", "hooks": 5 }""")]
    [InlineData("""{ "permissions": { "deny": [1, null, {"a": 2}], "defaultMode": 7 } }""")]
    public void Compatibility_never_throws(string input)
    {
        var f = ClaudeCodeIntegration.CheckCompatibility(input);
        Assert.NotEmpty(f);
        Assert.All(f, x => Assert.Contains(x.Severity, new[] { "info", "warning", "error" }));
    }

    [Fact]
    public void Compatibility_does_not_echo_secret_looking_values()
    {
        const string secret = "sk-ant-FICTIONALVALUE0123456789";
        var f = ClaudeCodeIntegration.CheckCompatibility($$"""{ "permissions": { "defaultMode": "{{secret}}" }, "env": { "API_TOKEN": "{{secret}}" } }""");
        Assert.DoesNotContain(f, x => x.Message.Contains(secret));
    }

    // ---------------------------------------------------------------- 钩子样例的真实执行（虚构输入）

    private static (int ExitCode, string StdOut, string StdErr) RunHook(string stdinJson)
    {
        string dir = Fixture.NewTempDir();
        try
        {
            string script = Path.Combine(dir, "agentguard-pretooluse.ps1");
            System.IO.File.WriteAllText(script, File(Generate(), "claude/hooks/agentguard-pretooluse.ps1"), new UTF8Encoding(false));
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true, StandardInputEncoding = new UTF8Encoding(false),
            };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script }) psi.ArgumentList.Add(a);
            // 子进程看到的是虚构的用户目录，脚本不会接触真实的用户目录。
            psi.Environment["USERPROFILE"] = Fixture.FakeHome;
            psi.Environment["APPDATA"] = Fixture.FakeHome + @"\AppData\Roaming";
            psi.Environment["LOCALAPPDATA"] = Fixture.FakeHome + @"\AppData\Local";
            using var p = Process.Start(psi)!;
            p.StandardInput.Write(stdinJson);
            p.StandardInput.Close();
            var err = p.StandardError.ReadToEndAsync();
            string stdout = p.StandardOutput.ReadToEnd();
            Assert.True(p.WaitForExit(60_000), "钩子脚本超时");
            return (p.ExitCode, stdout, err.Result);
        }
        finally { Fixture.Cleanup(dir); }
    }

    private static string HookInput(string tool, string inputJson, string extra = "") =>
        $$"""{"session_id":"fictional","hook_event_name":"PreToolUse","cwd":"C:\\Dev\\demo","permission_mode":"default","tool_name":"{{tool}}","tool_use_id":"t1","tool_input":{{inputJson}}{{extra}}}""";

    private static string? Decision(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return null;
        using var doc = JsonDocument.Parse(stdout);
        var o = doc.RootElement.GetProperty("hookSpecificOutput");
        Assert.Equal("PreToolUse", o.GetProperty("hookEventName").GetString());
        Assert.False(string.IsNullOrWhiteSpace(o.GetProperty("permissionDecisionReason").GetString()));
        return o.GetProperty("permissionDecision").GetString();
    }

    [Fact]
    [Trait("Category", "RealExecution")]
    public void Hook_denies_file_tool_on_protected_path()
    {
        var r = RunHook(HookInput("Read", """{"file_path":"C:\\Users\\testuser\\.ssh\\fictional_key"}"""));
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("deny", Decision(r.StdOut));
        Assert.DoesNotContain("fictional_key", r.StdOut); // 不回显工具输入
    }

    [Theory]
    [Trait("Category", "RealExecution")]
    [InlineData("type ~/.ssh/config")]
    [InlineData("Get-Content $env:USERPROFILE\\\\.aws\\\\fictional-credentials")]
    [InlineData("python -c \\\"open('C:/Users/testuser/AppData/Roaming/gcloud/fictional.db')\\\"")]
    public void Hook_denies_commands_that_mention_protected_paths(string command)
    {
        var r = RunHook(HookInput("Bash", $$"""{"command":"{{command}}"}"""));
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("deny", Decision(r.StdOut));
    }

    [Theory]
    [Trait("Category", "RealExecution")]
    [InlineData("Read", """{"file_path":"C:\\Dev\\demo\\src\\Program.cs"}""")]
    [InlineData("Bash", """{"command":"dotnet build"}""")]
    [InlineData("Read", """{"file_path":"C:\\Dev\\demo\\.env.example"}""")]
    [InlineData("Edit", """{"file_path":"C:\\Dev\\demo\\notes.md","old_string":"a","new_string":"b"}""")]
    public void Hook_stays_silent_for_ordinary_development(string tool, string input)
    {
        var r = RunHook(HookInput(tool, input));
        Assert.Equal(0, r.ExitCode);
        Assert.Null(Decision(r.StdOut)); // 不输出 allow：正常的权限流程照常进行
    }

    [Fact]
    [Trait("Category", "RealExecution")]
    public void Hook_denies_credential_file_names_and_marks_subagent_calls()
    {
        var r = RunHook(HookInput("Read", """{"file_path":"C:\\Dev\\demo\\.env"}""", ""","agent_id":"a1","agent_type":"fictional-helper" """));
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("deny", Decision(r.StdOut));
        Assert.Contains("subagent", r.StdOut);
    }

    [Theory]
    [Trait("Category", "RealExecution")]
    [InlineData("")]
    [InlineData("this is not json")]
    [InlineData("""{"tool_input":{"file_path":"x"}}""")]
    public void Hook_fails_closed_on_bad_input(string stdin)
    {
        var r = RunHook(stdin);
        Assert.Equal(2, r.ExitCode);
        Assert.True(string.IsNullOrWhiteSpace(r.StdOut));
        Assert.Contains("fail closed", r.StdErr);
    }
}
