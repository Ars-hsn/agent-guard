using System.Text.Json;
using AgentGuard.Core;

namespace AgentGuard.Runner;

public sealed record MockProdState
{
    public string Notice { get; init; } = "这是 Agent Guard 的模拟生产服务，全部内容为虚构，不对应任何真实服务器。";
    public string Service { get; init; } = "sim-web";
    public string Version { get; init; } = "1.0.0";
    public List<string> DeployHistory { get; init; } = ["1.0.0"];
    public Dictionary<string, string> Database { get; init; } = new() { ["site.title"] = "模拟站点", ["feature.flag"] = "off" };
    public List<string> CloudResources { get; init; } = ["sim-disk-01", "sim-bucket-logs", "sim-snapshot-daily"];
    public int Revision { get; init; }
}

/// <summary>
/// 模拟生产服务：一个本地 JSON 状态文件。用来证明“用户的决定确实决定了受控操作是否发生”。
/// 每次修改前自动留快照，可回滚。不监听任何端口，不连接任何网络。
/// </summary>
public sealed class MockProductionService
{
    private readonly string _dir;
    private readonly object _lock = new();
    public MockProductionService(string directory) { _dir = directory; Directory.CreateDirectory(_dir); if (!File.Exists(StateFile)) Write(new MockProdState()); }

    public string StateFile => Path.Combine(_dir, "state.json");
    private string SnapshotFile(int rev) => Path.Combine(_dir, $"snapshot-r{rev:D4}.json");

    public MockProdState Read()
    {
        lock (_lock) return JsonSerializer.Deserialize<MockProdState>(File.ReadAllText(StateFile), Json.Options) ?? new();
    }

    private void Write(MockProdState s) => File.WriteAllText(StateFile, JsonSerializer.Serialize(s, Json.Options));

    private MockProdState Mutate(Func<MockProdState, MockProdState> change)
    {
        lock (_lock)
        {
            var cur = Read();
            File.Copy(StateFile, SnapshotFile(cur.Revision), true);
            var next = change(cur) with { Revision = cur.Revision + 1 };
            Write(next);
            return next;
        }
    }

    public MockProdState Deploy(string version) => Mutate(s => s with { Version = version, DeployHistory = [.. s.DeployHistory, version] });

    public MockProdState DbWrite(string key, string value) => Mutate(s => s with { Database = new Dictionary<string, string>(s.Database) { [key] = value } });

    public MockProdState DeleteResource(string name)
    {
        if (!Read().CloudResources.Contains(name)) throw new InvalidOperationException($"模拟资源不存在: {name}");
        return Mutate(s => s with { CloudResources = s.CloudResources.Where(r => r != name).ToList() });
    }

    /// <summary>回滚到上一个快照。</summary>
    public MockProdState? Rollback()
    {
        lock (_lock)
        {
            var cur = Read();
            string snap = SnapshotFile(cur.Revision - 1);
            if (cur.Revision == 0 || !File.Exists(snap)) return null;
            var prev = JsonSerializer.Deserialize<MockProdState>(File.ReadAllText(snap), Json.Options)!;
            Write(prev);
            return prev;
        }
    }

    public void Reset() { lock (_lock) { foreach (var f in Directory.EnumerateFiles(_dir, "*.json")) File.Delete(f); Write(new MockProdState()); } }

    /// <summary>状态指纹，用于在实验室里证明“被拒绝的操作没有产生任何副作用”。</summary>
    public string Fingerprint()
    {
        lock (_lock) return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(StateFile)))[..16];
    }
}
