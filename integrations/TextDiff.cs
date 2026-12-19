using System.Text;

namespace AgentGuard.Integrations;

/// <summary>行级统一差异，用于“修改前后差异预览”。</summary>
public static class TextDiff
{
    private const int Context = 3;
    private const long MaxCells = 4_000_000;

    /// <summary>行级统一差异。before 为空时全部显示为新增。</summary>
    public static string Unified(string before, string after, string beforeLabel, string afterLabel)
    {
        string[] a = SplitLines(before);
        string[] b = SplitLines(after);
        var sb = new StringBuilder();
        sb.Append("--- ").Append(beforeLabel).Append('\n');
        sb.Append("+++ ").Append(afterLabel).Append('\n');

        var ops = Diff(a, b);
        if (ops.All(o => o.Kind == ' '))
        {
            sb.Append("（没有差异）\n");
            return sb.ToString();
        }

        // 把操作序列切成带上下文的块。
        int i = 0;
        while (i < ops.Count)
        {
            if (ops[i].Kind == ' ') { i++; continue; }
            int start = Math.Max(0, i - Context);
            int end = i;
            int lastChange = i;
            while (end < ops.Count)
            {
                if (ops[end].Kind != ' ') lastChange = end;
                else if (end - lastChange > Context * 2) break;
                end++;
            }
            end = Math.Min(ops.Count, lastChange + Context + 1);

            int aStart = ops.Take(start).Count(o => o.Kind != '+') + 1;
            int bStart = ops.Take(start).Count(o => o.Kind != '-') + 1;
            int aCount = 0, bCount = 0;
            for (int k = start; k < end; k++) { if (ops[k].Kind != '+') aCount++; if (ops[k].Kind != '-') bCount++; }
            sb.Append($"@@ -{(aCount == 0 ? aStart - 1 : aStart)},{aCount} +{(bCount == 0 ? bStart - 1 : bStart)},{bCount} @@\n");
            for (int k = start; k < end; k++) sb.Append(ops[k].Kind).Append(ops[k].Text).Append('\n');
            i = end;
        }
        return sb.ToString();
    }

    private readonly record struct Op(char Kind, string Text);

    private static string[] SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines.ToArray();
    }

    private static List<Op> Diff(string[] a, string[] b)
    {
        var ops = new List<Op>(a.Length + b.Length);
        // 先去掉相同的头尾，缩小需要比较的范围。
        int head = 0;
        while (head < a.Length && head < b.Length && a[head] == b[head]) head++;
        int tail = 0;
        while (tail < a.Length - head && tail < b.Length - head && a[a.Length - 1 - tail] == b[b.Length - 1 - tail]) tail++;
        int n = a.Length - head - tail, m = b.Length - head - tail;

        for (int k = 0; k < head; k++) ops.Add(new(' ', a[k]));
        if ((long)n * m > MaxCells)
        {
            // 太大就不求最长公共子序列：整段删除再整段新增，结果仍然正确，只是不够精细。
            for (int k = 0; k < n; k++) ops.Add(new('-', a[head + k]));
            for (int k = 0; k < m; k++) ops.Add(new('+', b[head + k]));
        }
        else
        {
            var lcs = new int[n + 1, m + 1];
            for (int x = n - 1; x >= 0; x--)
                for (int y = m - 1; y >= 0; y--)
                    lcs[x, y] = a[head + x] == b[head + y] ? lcs[x + 1, y + 1] + 1 : Math.Max(lcs[x + 1, y], lcs[x, y + 1]);
            int i = 0, j = 0;
            while (i < n && j < m)
            {
                if (a[head + i] == b[head + j]) { ops.Add(new(' ', a[head + i])); i++; j++; }
                else if (lcs[i + 1, j] >= lcs[i, j + 1]) { ops.Add(new('-', a[head + i])); i++; }
                else { ops.Add(new('+', b[head + j])); j++; }
            }
            while (i < n) ops.Add(new('-', a[head + i++]));
            while (j < m) ops.Add(new('+', b[head + j++]));
        }
        for (int k = 0; k < tail; k++) ops.Add(new(' ', a[a.Length - tail + k]));
        return ops;
    }
}
