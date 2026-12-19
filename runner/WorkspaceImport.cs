using System.Runtime.InteropServices;
using AgentGuard.Core;
using Microsoft.Win32.SafeHandles;

namespace AgentGuard.Runner;

public sealed record WorkspaceImportReport
{
    public int CopiedFiles { get; init; }
    public long CopiedBytes { get; init; }
    public int SkippedSensitive { get; init; }
    public int SkippedHidden { get; init; }
    public int SkippedLinks { get; init; }
    public int SkippedTooLarge { get; init; }
    public int SkippedUnreadable { get; init; }
    public bool Truncated { get; init; }
    /// <summary>没有复制完的原因（Truncated 为 true 时才有）。</summary>
    public string? TruncatedReason { get; init; }
    /// <summary>被跳过的凭据类条目和隐藏目录的相对路径（最多 50 条，只有名字，没有内容）。</summary>
    public IReadOnlyList<string> SensitiveSamples { get; init; } = [];
    /// <summary>true 表示只是预览：统计了会复制什么，没有复制任何文件。</summary>
    public bool DryRun { get; init; }
}

/// <summary>
/// 把一个文件夹复制进受控工作区。只读源文件夹，不修改它，也不改它的访问权限。
/// 不复制的东西：
/// · 名字像凭据或被保护规则覆盖的文件和目录（连打开都不打开）；
/// · 以“.”开头的目录（.ssh、.aws、.kube、.git、.hg 等常放凭据或带令牌的远程地址），少数常见的项目配置目录除外；
/// · 符号链接、联接和硬链接（硬链接的另一头可能在项目外）；
/// · 单个超过 64 MB 的文件，总量超过 2 GB 之后的文件。
/// 只复制文件的默认数据流，不带备用数据流（ADS）。
/// 文件名识别挡不住名字普通的秘密（例如写在普通代码文件里的密钥）：导入前要看一眼清单。
/// </summary>
public static class WorkspaceImporter
{
    public const int MaxEntries = 40_000;
    public const long MaxFileBytes = 64L * 1024 * 1024;
    public const long MaxTotalBytes = 2L * 1024 * 1024 * 1024;
    private static readonly HashSet<string> AllowedDotDirs = new(StringComparer.OrdinalIgnoreCase)
        { ".github", ".gitlab", ".vscode", ".devcontainer", ".husky", ".circleci", ".idea" };

    // 只在导入时额外跳过的文件名（策略里的凭据识别规则之外）。
    private static readonly string[] ImportSecretNames = ["credentials", "_netrc", ".netrc", ".pgpass", ".htpasswd", "terraform.tfstate", "terraform.tfstate.backup", "secrets.json", "kubeconfig"];
    private static readonly string[] ImportSecretExtensions = [".tfvars", ".tfstate", ".ovpn", ".gpg", ".asc", ".sqlite-wal"];

    public static WorkspaceImportReport Plan(string sourceRoot, ResourceCatalog resources, CancellationToken cancel = default) =>
        Walk(sourceRoot, null, resources, cancel);

    public static WorkspaceImportReport Copy(string sourceRoot, string targetRoot, ResourceCatalog resources, CancellationToken cancel = default) =>
        Walk(sourceRoot, targetRoot, resources, cancel);

    private static WorkspaceImportReport Walk(string sourceRoot, string? targetRoot, ResourceCatalog resources, CancellationToken cancel)
    {
        bool dry = targetRoot == null;
        // 预览时按一个假想的工作区位置判断，规则与真正复制时一致。
        string target = targetRoot ?? Path.Combine(Path.GetTempPath(), "agentguard-import-preview");
        int copied = 0, sensitive = 0, hidden = 0, links = 0, tooLarge = 0, unreadable = 0, entries = 0;
        long bytes = 0;
        bool truncated = false;
        string? truncatedReason = null;
        var samples = new List<string>();
        var pending = new Stack<string>();
        pending.Push(sourceRoot);

        while (pending.Count > 0 && !truncated)
        {
            cancel.ThrowIfCancellationRequested();
            string dir = pending.Pop();
            IEnumerable<string> children;
            try { children = Directory.EnumerateFileSystemEntries(dir).ToList(); }
            catch (Exception) { unreadable++; continue; }

            foreach (var path in children)
            {
                if (++entries > MaxEntries) { truncated = true; truncatedReason = $"条目超过 {MaxEntries} 个"; break; }
                string rel = Path.GetRelativePath(sourceRoot, path);
                string name = Path.GetFileName(path);
                FileAttributes attr;
                try { attr = File.GetAttributes(path); }
                catch (Exception) { unreadable++; continue; }
                if ((attr & FileAttributes.ReparsePoint) != 0) { links++; continue; }
                bool isDir = (attr & FileAttributes.Directory) != 0;
                if (isDir && name.StartsWith('.') && !AllowedDotDirs.Contains(name))
                {
                    hidden++;
                    if (samples.Count < 50) samples.Add(rel + "\\");
                    continue;
                }

                // 按“它在工作区里会是什么”来分类：用目标位置的路径问保护规则和文件名判断。
                string dest = Path.Combine(target, rel);
                string? destNorm = PathGuard.Normalize(dest);
                string? srcNorm = PathGuard.Normalize(path);
                if (destNorm == null || srcNorm == null || !PathGuard.IsUnder(destNorm, target)) { unreadable++; continue; }
                if (IsSensitive(resources, srcNorm, sourceRoot) || IsSensitive(resources, destNorm, target) || (!isDir && LooksSecretForImport(name)))
                {
                    sensitive++;
                    if (samples.Count < 50) samples.Add(rel + (isDir ? "\\" : ""));
                    continue;
                }

                if (isDir) { pending.Push(path); continue; }
                try
                {
                    long length = new FileInfo(path).Length;
                    if (length > MaxFileBytes) { tooLarge++; continue; }
                    if (bytes + length > MaxTotalBytes) { truncated = true; truncatedReason = $"总量超过 {MaxTotalBytes / (1024 * 1024 * 1024)} GB"; break; }
                    if (dry) { copied++; bytes += length; continue; }
                    var outcome = CopyDefaultStream(path, dest);
                    if (outcome == CopyOutcome.Link) { links++; continue; }
                    copied++;
                    bytes += length;
                }
                catch (Exception) { unreadable++; }
            }
        }

        return new WorkspaceImportReport
        {
            CopiedFiles = copied, CopiedBytes = bytes, SkippedSensitive = sensitive, SkippedHidden = hidden, SkippedLinks = links, SkippedTooLarge = tooLarge,
            SkippedUnreadable = unreadable, Truncated = truncated, TruncatedReason = truncatedReason, SensitiveSamples = samples, DryRun = dry,
        };
    }

    private static bool LooksSecretForImport(string fileName)
    {
        string lower = fileName.ToLowerInvariant();
        if (ImportSecretNames.Contains(lower) || ImportSecretExtensions.Contains(Path.GetExtension(lower))) return true;
        if (lower.StartsWith("appsettings.") && lower.EndsWith(".json") && lower != "appsettings.json") return true;   // appsettings.Development.json 等常放连接串
        if (lower.Contains("serviceaccount") || lower.Contains("service-account") || lower.Contains("service_account")) return true;
        if (lower.StartsWith("wg") && lower.EndsWith(".conf")) return true;   // WireGuard 配置里有私钥
        return false;
    }

    private enum CopyOutcome { Copied, Link }

    /// <summary>
    /// 打开源文件后再检查：是重解析点或有多个硬链接就不复制（检查和打开之间被换成链接也挡得住）。
    /// 用流复制，只得到默认数据流；File.Copy 会把备用数据流一起复制。
    /// </summary>
    private static CopyOutcome CopyDefaultStream(string src, string dest)
    {
        using var input = new FileStream(src, new FileStreamOptions
        {
            Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read,
            Options = FileOptions.SequentialScan,
        });
        if (!GetFileInformationByHandle(input.SafeFileHandle, out var info)) throw new IOException("无法读取文件信息");
        if ((info.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0 || info.NumberOfLinks > 1) return CopyOutcome.Link;
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        using (var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            input.CopyTo(output);
        return CopyOutcome.Copied;
    }

    private static bool IsSensitive(ResourceCatalog resources, string normalizedPath, string root)
    {
        var c = resources.Classify(normalizedPath, root);
        return c.Sensitivity >= Sensitivity.Secret || c.Rule is { AccessMode: AccessMode.Deny };
    }

    /// <summary>太宽的源文件夹：盘符根、用户目录本身及其上级、Windows 和程序目录。导入它们会把大量私人文件复制进来。</summary>
    public static string? TooBroad(string normalizedSource)
    {
        string? Norm(Environment.SpecialFolder f) { try { return PathGuard.Normalize(Environment.GetFolderPath(f)); } catch { return null; } }
        if (Path.GetPathRoot(normalizedSource)?.TrimEnd('\\').Equals(normalizedSource.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) == true)
            return "不能导入整个磁盘。";
        string? profile = Norm(Environment.SpecialFolder.UserProfile);
        if (profile != null && (normalizedSource.Equals(profile, StringComparison.OrdinalIgnoreCase) || PathGuard.IsUnder(profile, normalizedSource)))
            return "不能导入用户目录本身或它的上级目录。请选具体的项目文件夹。";
        // 系统和程序目录：本身、上级、下级都不行。
        foreach (var f in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            string? d = Norm(f);
            if (d != null && (normalizedSource.Equals(d, StringComparison.OrdinalIgnoreCase) || PathGuard.IsUnder(normalizedSource, d) || PathGuard.IsUnder(d, normalizedSource)))
                return "不能导入系统目录或程序目录。";
        }
        // 应用数据目录：本身和上级不行（里面是各个程序的登录信息）；下面某个具体的项目文件夹可以。
        foreach (var f in new[] { Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.CommonApplicationData })
        {
            string? d = Norm(f);
            if (d != null && (normalizedSource.Equals(d, StringComparison.OrdinalIgnoreCase) || PathGuard.IsUnder(d, normalizedSource)))
                return "不能导入整个应用数据目录。";
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out ByHandleFileInformation info);
}
