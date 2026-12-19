using System.Text;

namespace AgentGuard.Integrations;

/// <summary>
/// 宽容的 TOML 行级读取器，只为兼容性检查服务：认表头、键值对、跨行数组和内联表，
/// 遇到看不懂的行就跳过，永不抛出异常。不是完整的 TOML 解析器。
/// </summary>
internal sealed class MiniToml
{
    /// <summary>扁平化的键：表名.键名（根表直接是键名）。值去掉了外层引号；数组和内联表保留原文。</summary>
    public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Tables { get; } = [];
    public int RecognisedLines { get; private set; }
    public int UnrecognisedLines { get; private set; }

    public string? Get(string path) => Values.GetValueOrDefault(path);
    public bool HasTablePrefix(string prefix) => Tables.Any(t => t.Equals(prefix, StringComparison.OrdinalIgnoreCase) || t.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase));
    public bool HasKeyPrefix(string prefix) => Values.Keys.Any(k => k.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase));

    public static MiniToml Parse(string? text)
    {
        var t = new MiniToml();
        if (string.IsNullOrEmpty(text)) return t;
        if (text.Length > 2_000_000) text = text[..2_000_000];
        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        string table = "";
        for (int i = 0; i < lines.Length; i++)
        {
            string line = StripComment(lines[i]).Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('['))
            {
                string name = line.TrimStart('[').TrimEnd(']').Trim();
                if (name.Length == 0 || !line.EndsWith(']')) { t.UnrecognisedLines++; continue; }
                table = UnquoteSegments(name);
                t.Tables.Add(table);
                t.RecognisedLines++;
                continue;
            }
            int eq = IndexOfUnquoted(line, '=');
            if (eq <= 0) { t.UnrecognisedLines++; continue; }
            string key = UnquoteSegments(line[..eq].Trim());
            string value = line[(eq + 1)..].Trim();
            if (key.Length == 0 || key.Any(c => char.IsControl(c))) { t.UnrecognisedLines++; continue; }
            // 跨行的数组、内联表、三引号字符串：把后续行并进来，直到括号配平（最多 200 行）。
            int guard = 0;
            while (!Balanced(value) && i + 1 < lines.Length && guard++ < 200)
                value += "\n" + StripComment(lines[++i]).Trim();
            t.Values[table.Length == 0 ? key : table + "." + key] = Unquote(value);
            t.RecognisedLines++;
        }
        return t;
    }

    private static string StripComment(string line)
    {
        char quote = '\0';
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quote != '\0')
            {
                if (c == '\\' && quote == '"') { i++; continue; }
                if (c == quote) quote = '\0';
            }
            else if (c is '"' or '\'') quote = c;
            else if (c == '#') return line[..i];
        }
        return line;
    }

    private static int IndexOfUnquoted(string s, char target)
    {
        char quote = '\0';
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (quote != '\0')
            {
                if (c == '\\' && quote == '"') { i++; continue; }
                if (c == quote) quote = '\0';
            }
            else if (c is '"' or '\'') quote = c;
            else if (c == target) return i;
        }
        return -1;
    }

    private static bool Balanced(string value)
    {
        if (value.StartsWith("\"\"\"") || value.StartsWith("'''"))
            return value.Length >= 6 && value.EndsWith(value[..3], StringComparison.Ordinal);
        int depth = 0; char quote = '\0';
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (quote != '\0')
            {
                if (c == '\\' && quote == '"') { i++; continue; }
                if (c == quote) quote = '\0';
            }
            else if (c is '"' or '\'') quote = c;
            else if (c is '[' or '{') depth++;
            else if (c is ']' or '}') depth--;
        }
        return depth <= 0;
    }

    private static string Unquote(string v)
    {
        v = v.Trim();
        if (v.Length >= 2 && ((v[0] == '"' && v[^1] == '"') || (v[0] == '\'' && v[^1] == '\'')) && !v.StartsWith("\"\"\"") && !v.StartsWith("'''"))
            return v[1..^1];
        return v;
    }

    /// <summary>去掉点分键名各段的引号：projects."C:\\x" → projects.C:\\x。</summary>
    private static string UnquoteSegments(string name)
    {
        var sb = new StringBuilder();
        char quote = '\0';
        foreach (char c in name)
        {
            if (quote != '\0') { if (c == quote) quote = '\0'; else sb.Append(c); }
            else if (c is '"' or '\'') quote = c;
            else if (!char.IsWhiteSpace(c)) sb.Append(c);
        }
        return sb.ToString();
    }
}
