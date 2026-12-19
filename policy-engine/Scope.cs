namespace AgentGuard.Core;

/// <summary>路径规范化与边界判断。所有路径比较都基于规范化后的绝对路径，大小写不敏感。</summary>
public static class PathGuard
{
    /// <summary>
    /// 规范化为绝对路径。拒绝设备路径、UNC、备用数据流等无法可靠判断边界的写法，返回 null。
    /// </summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string p = path.Trim().Replace('/', '\\');
        if (p.StartsWith(@"\\", StringComparison.Ordinal)) return null;          // UNC、\\?\、\\.\
        if (p.Length < 3 || !char.IsAsciiLetter(p[0]) || p[1] != ':' || p[2] != '\\') return null; // 必须是 X:\ 形式
        if (p.IndexOf(':', 2) >= 0) return null;                                  // 备用数据流
        if (p.IndexOfAny(['*', '?', '"', '<', '>', '|', '\0']) >= 0) return null;
        // 末尾的点和空格会被 Win32 悄悄去掉（GetFullPath 也会去掉），所以要在规范化之前检查原始写法，
        // 避免“看起来不同、实际相同”的路径。"." 和 ".." 这两个导航段除外。
        foreach (var seg in p.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg is not ("." or "..") && (seg.EndsWith('.') || seg.EndsWith(' '))) return null;
            // 8.3 短文件名（如 ENV~1.PRO）指向的真实文件名在这里看不出来，分类规则会被绕过；一律拒绝含“~数字”的路径段。
            for (int i = seg.IndexOf('~'); i >= 0; i = seg.IndexOf('~', i + 1))
                if (i + 1 < seg.Length && char.IsAsciiDigit(seg[i + 1])) return null;
        }
        string full;
        try { full = Path.GetFullPath(p); } catch { return null; }
        return full.TrimEnd('\\');
    }

    public static bool IsUnder(string normalizedPath, string normalizedRoot)
    {
        if (normalizedPath.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase)) return true;
        return normalizedPath.StartsWith(normalizedRoot + "\\", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsUnderAny(string normalizedPath, IEnumerable<string> roots) => roots.Any(r => IsUnder(normalizedPath, r));

    /// <summary>
    /// 从 root 到 path 之间是否存在重解析点（符号链接、目录联接）。工具代理以当前用户权限做文件操作，
    /// 不能让工作区里的联接把它带到工作区之外。
    /// </summary>
    public static bool CrossesReparsePoint(string normalizedPath, string normalizedRoot)
    {
        if (!IsUnder(normalizedPath, normalizedRoot)) return false;
        string current = normalizedRoot;
        string rest = normalizedPath.Length > normalizedRoot.Length ? normalizedPath[(normalizedRoot.Length + 1)..] : "";
        foreach (var seg in rest.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            current = current + "\\" + seg;
            try
            {
                var attr = File.GetAttributes(current);
                if ((attr & FileAttributes.ReparsePoint) != 0) return true;
            }
            catch (FileNotFoundException) { break; }
            catch (DirectoryNotFoundException) { break; }
            catch { return true; } // 无法确认时按越界处理
        }
        return false;
    }
}

/// <summary>
/// 一个任务的有效权限范围。子任务范围 = 父任务范围 ∩ 子任务申请范围。
/// </summary>
public sealed record PermissionScope
{
    public IReadOnlyList<string> ReadRoots { get; init; } = [];
    public IReadOnlyList<string> WriteRoots { get; init; } = [];
    public IReadOnlySet<string> Tools { get; init; } = new HashSet<string>();
    public bool Network { get; init; }
    public IReadOnlySet<string> NetworkCategories { get; init; } = new HashSet<string>();
    public bool InstallDependencies { get; init; }
    public bool SpawnSubagents { get; init; }
    public bool ProductionRead { get; init; }
    public bool ProductionWrite { get; init; }

    public static PermissionScope Empty { get; } = new();

    /// <summary>把读写根目录规范化；写法无法可靠判断的根目录直接丢弃（只会让范围变小）。</summary>
    public PermissionScope Normalized() => this with
    {
        ReadRoots = ReadRoots.Select(PathGuard.Normalize).Where(r => r != null).Select(r => r!).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        WriteRoots = WriteRoots.Select(PathGuard.Normalize).Where(r => r != null).Select(r => r!).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
    };

    public PermissionScope Intersect(PermissionScope requested) => new()
    {
        ReadRoots = IntersectRoots(ReadRoots, requested.ReadRoots),
        WriteRoots = IntersectRoots(WriteRoots, requested.WriteRoots),
        Tools = Tools.Intersect(requested.Tools, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal),
        Network = Network && requested.Network,
        NetworkCategories = NetworkCategories.Intersect(requested.NetworkCategories, StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase),
        InstallDependencies = InstallDependencies && requested.InstallDependencies,
        SpawnSubagents = SpawnSubagents && requested.SpawnSubagents,
        ProductionRead = ProductionRead && requested.ProductionRead,
        ProductionWrite = ProductionWrite && requested.ProductionWrite,
    };

    /// <summary>本范围是否完全不超出 other。用于验证“子代理不超出父代理”。</summary>
    public bool IsWithin(PermissionScope other) =>
        ReadRoots.All(r => PathGuard.IsUnderAny(r, other.ReadRoots))
        && WriteRoots.All(r => PathGuard.IsUnderAny(r, other.WriteRoots))
        && Tools.All(other.Tools.Contains)
        && (!Network || other.Network)
        && NetworkCategories.All(c => other.NetworkCategories.Contains(c))
        && (!InstallDependencies || other.InstallDependencies)
        && (!SpawnSubagents || other.SpawnSubagents)
        && (!ProductionRead || other.ProductionRead)
        && (!ProductionWrite || other.ProductionWrite);

    /// <summary>申请范围里有哪些内容被交集裁掉了（用于向用户解释子代理被收窄了什么）。</summary>
    public IReadOnlyList<string> DescribeReductionFrom(PermissionScope requested)
    {
        var list = new List<string>();
        foreach (var r in requested.ReadRoots.Where(r => !PathGuard.IsUnderAny(r, ReadRoots))) list.Add($"读取范围被裁掉: {r}");
        foreach (var r in requested.WriteRoots.Where(r => !PathGuard.IsUnderAny(r, WriteRoots))) list.Add($"写入范围被裁掉: {r}");
        foreach (var t in requested.Tools.Where(t => !Tools.Contains(t))) list.Add($"工具被裁掉: {t}");
        if (requested.Network && !Network) list.Add("联网权限被裁掉");
        if (requested.InstallDependencies && !InstallDependencies) list.Add("安装依赖权限被裁掉");
        if (requested.SpawnSubagents && !SpawnSubagents) list.Add("创建子任务权限被裁掉");
        if (requested.ProductionRead && !ProductionRead) list.Add("生产只读权限被裁掉");
        if (requested.ProductionWrite && !ProductionWrite) list.Add("生产写入权限被裁掉");
        return list;
    }

    private static IReadOnlyList<string> IntersectRoots(IReadOnlyList<string> parent, IReadOnlyList<string> requested)
    {
        var result = new List<string>();
        foreach (var r in requested)
        {
            if (PathGuard.IsUnderAny(r, parent)) { result.Add(r); continue; }      // 申请的是父范围的子目录：保留申请值
            foreach (var p in parent) if (PathGuard.IsUnder(p, r)) result.Add(p);   // 申请的比父范围大：收窄到父范围
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
