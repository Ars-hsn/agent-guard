using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AgentGuard.Core;

namespace AgentGuard.Integrations;

/// <summary>一条保护规则在生成器里的各种写法。只做字符串处理，从不访问这些路径。</summary>
internal sealed record ResolvedResource(
    ProtectedResource Rule,
    string Expanded,
    string? HomeRelative,   // 相对用户目录的写法（正斜杠）；不在用户目录下时为 null
    string EnvTokenPath,    // 带环境变量占位符的 Windows 写法，例如 %USERPROFILE%\.ssh
    bool FileLike);

internal static class GenUtil
{
    public const string BasisDate = "2026-12-19";

    public static readonly JsonSerializerOptions JsonOut = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>用户目录（按保护规则目录自己的占位符解析结果，测试里可以是虚构目录）。</summary>
    public static string? HomeOf(ResourceCatalog resources) => resources.Expand("%USERPROFILE%");

    /// <summary>
    /// 把保护规则解析成生成器可用的形式。当前模板在允许名单里的规则、访问方式为“允许”的规则不生成限制。
    /// </summary>
    public static List<ResolvedResource> Resolve(ResourceCatalog resources, PermissionProfile profile, List<string> warnings)
    {
        string? home = HomeOf(resources);
        var list = new List<ResolvedResource>();
        foreach (var rule in resources.All)
        {
            if (rule.AccessMode == AccessMode.Allow) continue;
            if (rule.AllowedProfiles.Contains(profile.Id, StringComparer.OrdinalIgnoreCase))
            {
                warnings.Add($"保护规则“{rule.Name}”把模板“{profile.Name}”列入了允许名单，本建议没有为它生成限制。");
                continue;
            }
            string? expanded = resources.Expand(rule.PathPattern);
            if (expanded == null)
            {
                warnings.Add($"保护规则“{rule.Name}”的路径模式无法解析（占位符没有值或写法不受支持），本建议没有覆盖它。");
                continue;
            }
            string? rel = null;
            if (home != null && PathGuard.IsUnder(expanded, home) && expanded.Length > home.Length)
                rel = expanded[(home.Length + 1)..].Replace('\\', '/');
            string token = rule.PathPattern.Contains('%') ? rule.PathPattern.Replace('/', '\\').TrimEnd('\\')
                : rel != null ? "%USERPROFILE%\\" + rel.Replace('/', '\\')
                : expanded;
            string leaf = Path.GetFileName(expanded);
            bool fileLike = leaf.LastIndexOf('.') > 0; // auth.json、.credentials.json 是文件；.ssh、gcloud 当目录处理
            list.Add(new ResolvedResource(rule, expanded, rel, token, fileLike));
        }
        return list;
    }

    /// <summary>界面和说明文字里显示路径时，把用户目录前缀换成占位符，不写出用户名。</summary>
    public static string DisplayPath(string path, string? home)
    {
        string? n = PathGuard.Normalize(path);
        if (n != null && home != null && PathGuard.IsUnder(n, home))
            return n.Length == home.Length ? "%USERPROFILE%" : "%USERPROFILE%\\" + n[(home.Length + 1)..];
        return Redactor.RedactPath(path);
    }

    /// <summary>Claude Code 权限规则里的路径写法：用户目录下用 ~/，其余用 //盘符/…（POSIX 归一化后的绝对路径）。</summary>
    public static string ClaudePath(ResolvedResource r)
    {
        if (r.HomeRelative != null) return "~/" + r.HomeRelative;
        string p = r.Expanded.Replace('\\', '/');
        return "//" + char.ToLowerInvariant(p[0]) + p[2..];
    }

    /// <summary>Codex 权限配置里的路径键：用户目录下用 ~/，其余用原始绝对路径。</summary>
    public static string CodexPath(ResolvedResource r) => r.HomeRelative != null ? "~/" + r.HomeRelative : r.Expanded;

    public static string TomlKey(string s) => s.Contains('\\') || s.Contains('"') ? "'" + s + "'" : "\"" + s + "\"";

    public static string TomlString(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    public static string Sha256(string content) =>
        Convert.ToHexString(SHA256.HashData(new UTF8Encoding(false).GetBytes(content))).ToLowerInvariant();

    public static string HashHeader(string target, string extra = "") =>
        "# ============================================================\n" +
        "# Agent Guard 生成的配置建议 —— 仅供审阅，没有被自动应用\n" +
        $"# 依据：官方文档，读取日期 {BasisDate}\n" +
        $"# 如果你决定采用，它应放到：{target}\n" +
        "# Agent Guard 不会修改你正在使用的 Codex / Claude Code 配置。\n" +
        (extra.Length > 0 ? string.Join("", extra.Split('\n').Select(l => "# " + l + "\n")) : "") +
        "# ============================================================\n";

    /// <summary>JSON 不能带注释：说明写在同名的 .README.txt 里。</summary>
    public static GeneratedFile JsonNote(string jsonRelativePath, string target, string extra) => new(
        jsonRelativePath + ".README.txt",
        "Agent Guard 生成的配置建议 —— 仅供审阅，没有被自动应用\n" +
        $"对应文件：{Path.GetFileName(jsonRelativePath)}\n" +
        $"依据：官方文档，读取日期 {BasisDate}\n" +
        $"如果你决定采用，它应放到：{target}\n" +
        "Agent Guard 不会修改你正在使用的 Codex / Claude Code 配置。\n" +
        (extra.Length > 0 ? "\n" + extra + "\n" : ""),
        "说明（JSON 文件本身不能带注释）");

    /// <summary>对来自用户粘贴内容的片段做脱敏后再放进提示信息。</summary>
    public static string Safe(string? dynamicText, int max = 120) => Redactor.Redact(dynamicText, max) ?? "";

    public static string SafeFolderName(string product)
    {
        var sb = new StringBuilder();
        foreach (char c in product.ToLowerInvariant()) sb.Append(char.IsAsciiLetterOrDigit(c) ? c : '-');
        string s = sb.ToString().Trim('-');
        while (s.Contains("--")) s = s.Replace("--", "-");
        return s.Length == 0 ? "product" : s;
    }
}
