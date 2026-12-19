using AgentGuard.Core;

namespace AgentGuard.Tests.Integrations;

/// <summary>集成建议测试的公共夹具。全部使用虚构的用户目录，不读取真实环境。</summary>
internal static class Fixture
{
    public const string FakeHome = @"C:\Users\testuser";
    public const string FakeUserName = "testuser";
    public const string WorkspaceExample = @"C:\Users\testuser\Documents\demo-workspace";

    public static ResourceCatalog Catalog()
    {
        var c = new ResourceCatalog(null, name => name switch
        {
            "USERPROFILE" => FakeHome,
            "APPDATA" => FakeHome + @"\AppData\Roaming",
            "LOCALAPPDATA" => FakeHome + @"\AppData\Local",
            _ => null,
        });
        c.Load();
        return c;
    }

    public static IReadOnlyList<PermissionProfile> Profiles() => ProfileStore.LoadBuiltIn();

    public static PermissionProfile Profile(string id) => Profiles().First(p => p.Id == id);

    /// <summary>保护规则相对虚构用户目录的写法（正斜杠）。</summary>
    public static string HomeRelative(ResourceCatalog catalog, ProtectedResource rule)
    {
        string expanded = catalog.Expand(rule.PathPattern)!;
        Assert.StartsWith(FakeHome + "\\", expanded, StringComparison.OrdinalIgnoreCase);
        return expanded[(FakeHome.Length + 1)..].Replace('\\', '/');
    }

    public static string NewTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "agentguard-integration-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
