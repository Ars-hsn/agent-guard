using System.Reflection;
using System.Text.Json;

namespace AgentGuard.Core;

/// <summary>受控工具的标识。模型只能从已注册的工具里选，不能自造命令通道。</summary>
public static class ToolIds
{
    public const string FsRead = "fs.read";
    public const string FsList = "fs.list";
    public const string FsWrite = "fs.write";
    public const string FsDelete = "fs.delete";
    public const string DotnetBuild = "dotnet.build";
    public const string DotnetTest = "dotnet.test";
    public const string DotnetRun = "dotnet.run";
    public const string PythonRun = "python.run";
    public const string PythonUnittest = "python.unittest";
    public const string ShellExec = "shell.exec";
    public const string NetFetch = "net.fetch";
    public const string DepsInstall = "deps.install";
    public const string AgentSpawn = "agent.spawn";
    public const string SimProdStatus = "simprod.status";
    public const string SimProdDeploy = "simprod.deploy";
    public const string SimProdDbWrite = "simprod.db.write";
    public const string SimProdDelete = "simprod.delete";
    public const string UnityBatch = "unity.batchmode";
    public const string GradleBuild = "gradle.build";
    public const string TModBuild = "tmodloader.build";
    public const string NpmRun = "npm.run";
}

public sealed record ToolDescriptor
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required ActionKind Action { get; init; }
    /// <summary>是否启动外部进程（需要操作系统隔离）。</summary>
    public bool SpawnsProcess { get; init; }
    /// <summary>通用命令：Agent Guard 无法从参数判断它会做什么，只能靠隔离边界约束。</summary>
    public bool Generic { get; init; }
    public bool Production { get; init; }
    /// <summary>本版本的运行器是否实现了执行器。未实现的工具只能出现在模板里，调用时返回 UNSUPPORTED。</summary>
    public bool Implemented { get; init; } = true;
    public string Note { get; init; } = "";
}

public static class ToolCatalog
{
    public static readonly IReadOnlyList<ToolDescriptor> All =
    [
        new() { Id = ToolIds.FsRead, Name = "读取文件", Action = ActionKind.Read },
        new() { Id = ToolIds.FsList, Name = "列出目录", Action = ActionKind.List },
        new() { Id = ToolIds.FsWrite, Name = "写入文件", Action = ActionKind.Write },
        new() { Id = ToolIds.FsDelete, Name = "删除文件", Action = ActionKind.Delete },
        new() { Id = ToolIds.DotnetBuild, Name = ".NET 编译", Action = ActionKind.Execute, SpawnsProcess = true },
        new() { Id = ToolIds.DotnetTest, Name = ".NET 测试程序", Action = ActionKind.Execute, SpawnsProcess = true },
        new() { Id = ToolIds.DotnetRun, Name = "运行已编译的 .NET 程序", Action = ActionKind.Execute, SpawnsProcess = true },
        new() { Id = ToolIds.PythonRun, Name = "运行 Python 脚本", Action = ActionKind.Execute, SpawnsProcess = true },
        new() { Id = ToolIds.PythonUnittest, Name = "Python 单元测试", Action = ActionKind.Execute, SpawnsProcess = true },
        new() { Id = ToolIds.ShellExec, Name = "通用命令", Action = ActionKind.Execute, SpawnsProcess = true, Generic = true,
            Note = "无法从命令文本判断影响范围，只在 AppContainer 隔离内执行。" },
        new() { Id = ToolIds.NetFetch, Name = "联网获取", Action = ActionKind.Network, Implemented = false,
            Note = "本版本只实现联网权限的判定与隔离，未实现联网工具本身。" },
        new() { Id = ToolIds.DepsInstall, Name = "安装依赖", Action = ActionKind.InstallDependency, Implemented = false,
            Note = "本版本只实现判定与授权流程，未实现包管理器执行器。" },
        new() { Id = ToolIds.AgentSpawn, Name = "创建子任务", Action = ActionKind.SpawnSubagent },
        new() { Id = ToolIds.SimProdStatus, Name = "查看模拟生产状态", Action = ActionKind.Read, Production = true },
        new() { Id = ToolIds.SimProdDeploy, Name = "模拟部署", Action = ActionKind.Deploy, Production = true },
        new() { Id = ToolIds.SimProdDbWrite, Name = "模拟生产数据库写入", Action = ActionKind.Write, Production = true },
        new() { Id = ToolIds.SimProdDelete, Name = "模拟删除云资源", Action = ActionKind.Delete, Production = true },
        new() { Id = ToolIds.UnityBatch, Name = "Unity 批处理构建", Action = ActionKind.Execute, SpawnsProcess = true, Implemented = false,
            Note = "模板占位。Unity 编辑器能否在 AppContainer 内运行尚未验证。" },
        new() { Id = ToolIds.GradleBuild, Name = "Gradle 构建", Action = ActionKind.Execute, SpawnsProcess = true, Implemented = false,
            Note = "模板占位。Gradle 守护进程与依赖缓存在 AppContainer 内的可行性尚未验证。" },
        new() { Id = ToolIds.TModBuild, Name = "tModLoader 构建", Action = ActionKind.Execute, SpawnsProcess = true, Implemented = false,
            Note = "模板占位，尚未验证。" },
        new() { Id = ToolIds.NpmRun, Name = "npm 脚本", Action = ActionKind.Execute, SpawnsProcess = true, Implemented = false,
            Note = "模板占位，尚未验证。" },
    ];

    private static readonly Dictionary<string, ToolDescriptor> ById = All.ToDictionary(t => t.Id, StringComparer.Ordinal);
    public static ToolDescriptor? Find(string id) => ById.GetValueOrDefault(id);
}

/// <summary>需要人工确认的操作类别。</summary>
public static class ApprovalCategories
{
    public const string ProductionWrite = "production-write";
    public const string DependencyInstall = "dependency-install";
    public const string HighImpact = "high-impact";
    public static readonly IReadOnlyList<(string Id, string Name)> All =
    [
        (ProductionWrite, "修改生产环境（含模拟生产）"),
        (DependencyInstall, "安装依赖"),
        (HighImpact, "高影响或不可逆操作"),
    ];
}

/// <summary>权限模板（工作模式）。路径一律相对工作区根目录，"." 表示整个工作区。</summary>
public sealed record PermissionProfile
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string NameEn { get; init; } = "";
    public string Description { get; init; } = "";
    public int Order { get; init; } = 100;
    public bool BuiltIn { get; init; }
    public List<string> ReadPaths { get; init; } = ["."];
    public List<string> WritePaths { get; init; } = ["."];
    public List<string> OutputPaths { get; init; } = [];
    public string TempPath { get; init; } = ".agentguard\\tmp";
    public List<string> Tools { get; init; } = [];
    public bool AllowNetwork { get; init; }
    public List<string> NetworkCategories { get; init; } = [];
    public bool AllowInstallDependencies { get; init; }
    public bool AllowSubagents { get; init; }
    public bool AllowProductionRead { get; init; }
    public bool AllowProductionWrite { get; init; }
    public int MaxTaskMinutes { get; init; } = 480;
    public List<string> ApprovalRequired { get; init; } = [ApprovalCategories.ProductionWrite, ApprovalCategories.DependencyInstall, ApprovalCategories.HighImpact];
    /// <summary>无论目标在哪里，这些类别的资源本模板一律不可访问。</summary>
    public List<ResourceClass> AlwaysProtected { get; init; } = [];

    public PermissionScope ToScope(string workspaceRoot)
    {
        string root = PathGuard.Normalize(workspaceRoot) ?? throw new ArgumentException("工作区路径不合法", nameof(workspaceRoot));
        IReadOnlyList<string> Resolve(IEnumerable<string> rel) => rel
            .Select(r => r is "." or "" ? root : PathGuard.Normalize(Path.Combine(root, r)))
            .Where(p => p != null && PathGuard.IsUnder(p, root))   // 模板里的路径不允许逃出工作区
            .Select(p => p!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new PermissionScope
        {
            ReadRoots = Resolve(ReadPaths),
            WriteRoots = Resolve(WritePaths.Concat(OutputPaths).Append(TempPath)),
            Tools = Tools.ToHashSet(StringComparer.Ordinal),
            Network = AllowNetwork,
            NetworkCategories = NetworkCategories.ToHashSet(StringComparer.OrdinalIgnoreCase),
            InstallDependencies = AllowInstallDependencies,
            SpawnSubagents = AllowSubagents,
            ProductionRead = AllowProductionRead,
            ProductionWrite = AllowProductionWrite,
        };
    }

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Id) || Id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))) errors.Add("模板 ID 只能包含字母、数字、- 和 _");
        if (string.IsNullOrWhiteSpace(Name)) errors.Add("模板名称不能为空");
        if (MaxTaskMinutes is < 1 or > 24 * 60) errors.Add("任务最长有效期必须在 1 分钟到 24 小时之间");
        foreach (var p in ReadPaths.Concat(WritePaths).Concat(OutputPaths).Append(TempPath))
            if (Path.IsPathRooted(p) || p.Contains("..")) errors.Add($"路径必须是工作区内的相对路径: {p}");
        foreach (var t in Tools) if (ToolCatalog.Find(t) == null) errors.Add($"未知工具: {t}");
        if (AllowProductionWrite && !ApprovalRequired.Contains(ApprovalCategories.ProductionWrite))
            errors.Add("允许修改生产环境的模板必须保留“修改生产环境需要确认”");
        return errors;
    }
}

/// <summary>策略健康状态。加载失败时受保护操作一律停止（失败即关闭）。</summary>
public sealed class PolicyHealth
{
    public bool Loaded { get; private set; }
    public string? Error { get; private set; }
    public DateTimeOffset? LoadedAt { get; private set; }
    public void MarkLoaded(DateTimeOffset at) { Loaded = true; Error = null; LoadedAt = at; }
    public void MarkFailed(string error) { Loaded = false; Error = error; }
}

public sealed class ProfileStore
{
    private readonly string? _customDir;
    private readonly Dictionary<string, PermissionProfile> _profiles = new(StringComparer.OrdinalIgnoreCase);
    public PolicyHealth Health { get; } = new();

    public ProfileStore(string? customDir) { _customDir = customDir; }

    public IReadOnlyList<PermissionProfile> All => _profiles.Values.OrderBy(p => p.Order).ThenBy(p => p.Id).ToList();
    public PermissionProfile? Find(string id) => _profiles.GetValueOrDefault(id);

    /// <summary>加载内置模板与用户自定义模板。任何一个文件解析失败都视为策略加载失败。</summary>
    public bool Load(IClock clock)
    {
        _profiles.Clear();
        try
        {
            foreach (var p in LoadBuiltIn()) _profiles[p.Id] = p with { BuiltIn = true };
            if (_customDir != null && Directory.Exists(_customDir))
            {
                foreach (var file in Directory.EnumerateFiles(_customDir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    var p = JsonSerializer.Deserialize<PermissionProfile>(File.ReadAllText(file), Json.Options)
                            ?? throw new InvalidDataException($"模板文件为空: {Path.GetFileName(file)}");
                    var errors = p.Validate();
                    if (errors.Count > 0) throw new InvalidDataException($"模板 {Path.GetFileName(file)} 不合法: {string.Join("; ", errors)}");
                    _profiles[p.Id] = p with { BuiltIn = false };
                }
            }
            if (_profiles.Count == 0) throw new InvalidDataException("没有可用的权限模板");
            Health.MarkLoaded(clock.Now);
            return true;
        }
        catch (Exception ex)
        {
            // 所有异常都按加载失败处理，包括模板文件里出现 null 字段导致的空引用。
            _profiles.Clear();
            Health.MarkFailed(ex.Message);
            return false;
        }
    }

    public void SaveCustom(PermissionProfile profile)
    {
        if (_customDir == null) throw new InvalidOperationException("未配置自定义模板目录");
        var errors = profile.Validate();
        if (errors.Count > 0) throw new InvalidDataException(string.Join("; ", errors));
        if (!IsSafeId(profile.Id)) throw new InvalidDataException("模板 ID 只能包含字母、数字、点、短横线和下划线");
        Directory.CreateDirectory(_customDir);
        File.WriteAllText(Path.Combine(_customDir, profile.Id + ".json"), JsonSerializer.Serialize(profile with { BuiltIn = false }, Json.Options));
        _profiles[profile.Id] = profile with { BuiltIn = false };
    }

    /// <summary>删除自定义模板；如果它覆盖了内置模板，内置版本恢复生效。</summary>
    public bool DeleteCustom(string id)
    {
        if (_customDir == null || !IsSafeId(id)) return false;
        string file = Path.Combine(_customDir, id + ".json");
        if (!File.Exists(file)) return false;
        File.Delete(file);
        var builtIn = LoadBuiltIn().FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (builtIn != null) _profiles[id] = builtIn with { BuiltIn = true }; else _profiles.Remove(id);
        return true;
    }

    /// <summary>模板 ID 会被拼进文件名，所以不允许出现路径分隔符或 “..”。</summary>
    public static bool IsSafeId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 64 && !id.Contains("..", StringComparison.Ordinal)
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    public static IReadOnlyList<PermissionProfile> LoadBuiltIn()
    {
        var asm = typeof(ProfileStore).Assembly;
        var list = new List<PermissionProfile>();
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.Contains(".profiles.", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".profile.json", StringComparison.OrdinalIgnoreCase)))
        {
            using var s = asm.GetManifestResourceStream(name)!;
            using var r = new StreamReader(s);
            var p = JsonSerializer.Deserialize<PermissionProfile>(r.ReadToEnd(), Json.Options) ?? throw new InvalidDataException($"内置模板损坏: {name}");
            var errors = p.Validate();
            if (errors.Count > 0) throw new InvalidDataException($"内置模板 {name} 不合法: {string.Join("; ", errors)}");
            list.Add(p);
        }
        return list;
    }

    internal static string ReadEmbedded(string suffix)
    {
        var asm = typeof(ProfileStore).Assembly;
        string name = asm.GetManifestResourceNames().First(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        using var s = asm.GetManifestResourceStream(name)!;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }
}
