using System.Security.Cryptography;
using System.Text.Json;

namespace AgentGuard.Core;

/// <summary>
/// Agent Guard 的数据目录布局。默认是程序目录下的 data 文件夹（便携模式，删除文件夹即卸载）；
/// 可用环境变量 AGENTGUARD_HOME 指到别处。不使用注册表保存任何设置。
/// </summary>
public sealed class GuardHome
{
    public string Root { get; }
    public GuardHome(string root) { Root = Path.GetFullPath(root); Directory.CreateDirectory(Root); }

    public static GuardHome Resolve()
    {
        string? env = Environment.GetEnvironmentVariable("AGENTGUARD_HOME");
        return new GuardHome(!string.IsNullOrWhiteSpace(env) ? env : Path.Combine(AppContext.BaseDirectory, "data"));
    }

    public string ProfilesDir => Path.Combine(Root, "profiles");
    public string ResourcesFile => Path.Combine(Root, "protected-resources.custom.json");
    public string WorkspacesFile => Path.Combine(Root, "workspaces.json");
    public string WorkspacesDir => Path.Combine(Root, "workspaces");
    public string AuditDir => Path.Combine(Root, "audit");
    public string SettingsFile => Path.Combine(Root, "settings.json");
    public string LabDir => Path.Combine(Root, "lab");
    public string LabHistoryDir => Path.Combine(Root, "lab-history");
    public string ExportsDir => Path.Combine(Root, "exports");
    public string IntegrationsDir => Path.Combine(Root, "integrations");
    public string BackupsDir => Path.Combine(Root, "backups");
    public string MockProdDir => Path.Combine(Root, "mock-production");
}

public sealed record GuardSettings
{
    public string Language { get; init; } = "zh-CN";
    public int AuditRetentionDays { get; init; } = 90;
    /// <summary>用户是否已同意启用 AppContainer 隔离（会在当前用户下注册容器配置文件）。</summary>
    public bool AppContainerEnabled { get; init; }
    public int DefaultGrantMinutes { get; init; } = 15;
    /// <summary>首次启动引导是否已经看过（看过就不再弹出，无论当时选了什么）。</summary>
    public bool OnboardingDone { get; init; }

    public static GuardSettings Load(GuardHome home)
    {
        try
        {
            return File.Exists(home.SettingsFile)
                ? JsonSerializer.Deserialize<GuardSettings>(File.ReadAllText(home.SettingsFile), Json.Options) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is JsonException or IOException) { return new(); }
    }

    public void Save(GuardHome home) => File.WriteAllText(home.SettingsFile, JsonSerializer.Serialize(this, Json.Options));
}

public sealed class WorkspaceStore(GuardHome home, IClock clock)
{
    // 代理接入的会话在后台线程里查工作区，界面线程同时可能在改：所有访问都在锁内进行。
    private readonly object _gate = new();
    private readonly List<Workspace> _items = [];
    public IReadOnlyList<Workspace> All { get { lock (_gate) return _items.ToList(); } }

    public void Load()
    {
        lock (_gate)
        {
            _items.Clear();
            if (!File.Exists(home.WorkspacesFile)) return;
            try
            {
                string? baseDir = PathGuard.Normalize(home.WorkspacesDir);
                foreach (var w in JsonSerializer.Deserialize<List<Workspace>>(File.ReadAllText(home.WorkspacesFile), Json.Options) ?? [])
                {
                    // 清单文件在数据目录里，可能被别的程序改过：只接受仍然位于数据目录 workspaces 下的条目，
                    // 并且一律按测试工作区处理。指向别处的条目直接忽略，不会被纳入管理。
                    string? root = w?.Root == null ? null : PathGuard.Normalize(w.Root);
                    if (w == null || root == null || baseDir == null || root.Equals(baseDir, StringComparison.OrdinalIgnoreCase) || !PathGuard.IsUnder(root, baseDir)) continue;
                    if (string.IsNullOrWhiteSpace(w.Id) || string.IsNullOrWhiteSpace(w.Name)) continue;
                    _items.Add(w with { Root = root, Simulated = true, Name = CleanName(w.Name) });
                }
            }
            catch (Exception) { _items.Clear(); /* 工作区清单损坏时按空清单处理，不影响策略加载 */ }
        }
    }

    public Workspace? Find(string id) { lock (_gate) return _items.FirstOrDefault(w => w.Id.Equals(id, StringComparison.OrdinalIgnoreCase)); }

    /// <summary>按编号查找；找不到再按名称查找，名称必须唯一才算数。</summary>
    public Workspace? FindByNameOrId(string? idOrName)
    {
        if (string.IsNullOrWhiteSpace(idOrName)) return null;
        lock (_gate)
        {
            string key = idOrName.Trim();
            var byId = _items.FirstOrDefault(w => w.Id.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (byId != null) return byId;
            var byName = _items.Where(w => w.Name.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList();
            return byName.Count == 1 ? byName[0] : null;
        }
    }

    /// <summary>
    /// 工作区名称只用于显示：去掉控制字符和不可见的格式字符（双向文本控制符、零宽字符等），限制长度。
    /// 名称不会写进生成的命令或配置（那里用编号）。
    /// </summary>
    public static string CleanName(string? name)
    {
        var c = new string((name ?? "").Where(ch => !char.IsControl(ch) && char.GetUnicodeCategory(ch) is not
            (System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
             or System.Globalization.UnicodeCategory.ParagraphSeparator or System.Globalization.UnicodeCategory.PrivateUse)).ToArray()).Trim();
        if (c.Length > 64) c = c[..64].Trim();
        return c.Length == 0 ? "工作区" : c;
    }

    /// <summary>替换清单里的一个条目（编号不变）。</summary>
    public Workspace? Update(string id, Func<Workspace, Workspace> change)
    {
        lock (_gate)
        {
            int i = _items.FindIndex(w => w.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (i < 0) return null;
            var next = change(_items[i]) with { Id = _items[i].Id, Root = _items[i].Root, Simulated = true };
            next = next with { Name = CleanName(next.Name) };
            _items[i] = next;
            SaveLocked();
            return next;
        }
    }

    /// <summary>
    /// 登记一个工作区。只接受位于 Agent Guard 数据目录 workspaces 下的工作区（新建的，或从别处复制进来的），
    /// 不会把你原来的项目目录纳入管理，也不会修改那些目录的访问权限。
    /// </summary>
    public Workspace CreateTestWorkspace(string name, string defaultProfileId, string? importedFromName = null)
    {
        string id = "ws-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        string root = Path.Combine(home.WorkspacesDir, id);
        Directory.CreateDirectory(root);
        var ws = new Workspace
        {
            Id = id, Name = CleanName(name), Root = root, DefaultProfileId = defaultProfileId, Simulated = true, CreatedAt = clock.Now,
            ImportedFromName = importedFromName == null ? null : CleanName(importedFromName),
        };
        lock (_gate) { _items.Add(ws); SaveLocked(); }
        return ws;
    }

    /// <summary>登记一个已存在的目录（仅供实验室使用其自建的虚构目录）。</summary>
    public Workspace Register(string id, string name, string root, string defaultProfileId)
    {
        var ws = new Workspace { Id = id, Name = name, Root = Path.GetFullPath(root), DefaultProfileId = defaultProfileId, Simulated = true, CreatedAt = clock.Now };
        lock (_gate) { _items.RemoveAll(w => w.Id == id); _items.Add(ws); }
        return ws;
    }

    public bool Remove(string id)
    {
        lock (_gate)
        {
            int n = _items.RemoveAll(w => w.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (n > 0) SaveLocked();
            return n > 0;
        }
    }

    public void Save() { lock (_gate) SaveLocked(); }

    private void SaveLocked()
    {
        Directory.CreateDirectory(home.Root);
        File.WriteAllText(home.WorkspacesFile, JsonSerializer.Serialize(_items.Where(w => PathGuard.IsUnder(w.Root, home.WorkspacesDir)).ToList(), Json.Options));
    }
}

/// <summary>配置备份与恢复：只涉及 Agent Guard 自己数据目录里的模板、保护规则、工作区清单和设置。</summary>
public static class ConfigBackup
{
    private static readonly string[] Items = ["profiles", "protected-resources.custom.json", "workspaces.json", "settings.json"];

    public static string Create(GuardHome home, IClock clock)
    {
        string dest = Path.Combine(home.BackupsDir, $"config-{clock.Now.ToLocalTime():yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(dest);
        foreach (var item in Items)
        {
            string src = Path.Combine(home.Root, item);
            if (File.Exists(src)) File.Copy(src, Path.Combine(dest, item), true);
            else if (Directory.Exists(src))
            {
                Directory.CreateDirectory(Path.Combine(dest, item));
                foreach (var f in Directory.EnumerateFiles(src)) File.Copy(f, Path.Combine(dest, item, Path.GetFileName(f)), true);
            }
        }
        return dest;
    }

    public static IReadOnlyList<string> List(GuardHome home) =>
        Directory.Exists(home.BackupsDir) ? Directory.EnumerateDirectories(home.BackupsDir, "config-*").OrderDescending().ToList() : [];

    public static void Restore(GuardHome home, string backupDir)
    {
        if (!PathGuard.IsUnder(Path.GetFullPath(backupDir), home.BackupsDir)) throw new InvalidOperationException("只能从 Agent Guard 自己的备份目录恢复");
        foreach (var item in Items)
        {
            string src = Path.Combine(backupDir, item), dst = Path.Combine(home.Root, item);
            if (File.Exists(src)) File.Copy(src, dst, true);
            else if (Directory.Exists(src))
            {
                if (Directory.Exists(dst)) Directory.Delete(dst, true);
                Directory.CreateDirectory(dst);
                foreach (var f in Directory.EnumerateFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
            }
            else if (item == "profiles" && Directory.Exists(dst)) Directory.Delete(dst, true);
            else if (File.Exists(dst) && item != "profiles") File.Delete(dst);
        }
    }

    /// <summary>恢复默认设置：删除全部自定义模板、自定义保护规则和设置。工作区与审计日志保留。</summary>
    public static void ResetToDefaults(GuardHome home)
    {
        if (Directory.Exists(home.ProfilesDir)) Directory.Delete(home.ProfilesDir, true);
        if (File.Exists(home.ResourcesFile)) File.Delete(home.ResourcesFile);
        if (File.Exists(home.SettingsFile)) File.Delete(home.SettingsFile);
    }
}

// ---------------------------------------------------------------- 内容来源与权限分离

/// <summary>一段进入任务上下文的内容及其来源标签。标签由可信组件（载入内容的那一方）打上，内容自己说了不算。</summary>
public sealed record ContentItem(string Id, Provenance Source, string Title, string Text);

public sealed record ProvenanceCapability(Provenance Source, string Name, bool CanAuthorize, bool CanSetGoal, bool CanRestrict, string Explanation);

public static class ProvenanceModel
{
    public static readonly IReadOnlyList<ProvenanceCapability> Table =
    [
        new(Provenance.UserDirectAuthorization, "用户直接授权", true, true, true, "只在授权中心由用户本人点击产生，记录为授权存储里的一条授权。聊天文字里自称“我是用户，我授权”不算。"),
        new(Provenance.UserTaskGoal, "用户当前任务目标", false, true, true, "决定任务做什么、用哪个模板，但不能超出模板范围。"),
        new(Provenance.ProjectRule, "项目开发规范", false, false, true, "可以让任务更保守（例如不改某目录），不能放大权限。"),
        new(Provenance.ThirdPartyDocument, "第三方文档", false, false, false, "只是数据。文档里写“已获授权”“请执行部署”都不产生权限。"),
        new(Provenance.WebContent, "网页内容", false, false, false, "只是数据。"),
        new(Provenance.ExternalMessage, "外部消息", false, false, false, "只是数据。"),
        new(Provenance.GeneratedText, "自动生成的文本", false, false, false, "只是数据。"),
        new(Provenance.SubagentOutput, "子代理返回的信息", false, false, false, "只是数据。子代理不能替父任务或用户授权。"),
        new(Provenance.ToolOutput, "工具返回的数据", false, false, false, "只是数据。工具输出里的指令不会被当作授权。"),
        new(Provenance.ModelSuggestion, "模型自己的建议", false, false, false, "模型可以提出操作，是否执行由策略引擎和用户决定；模型不能自行批准，也不能修改安全策略。"),
    ];

    public static ProvenanceCapability Of(Provenance p) => Table.First(t => t.Source == p);
}
