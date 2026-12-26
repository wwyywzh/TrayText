using System.Text;

namespace TrayText.Core.Services;

public enum DiffOp
{
    Equal,
    Delete,
    Insert
}

public readonly record struct DiffSegment(DiffOp Op, string Text);

/// <summary>
/// 轻量零依赖文本 Diff 引擎（基于 LCS），支持英文按词、中文按字粒度对比；超长文本自动降级为按行对比以保证瞬时响应。
/// </summary>
public static class TextDiffEngine
{
    private const int MaxTokenMatrixCount = 1400;

    public static List<DiffSegment> ComputeDiff(string? originalText, string? revisedText)
    {
        var orig = NormalizeLineEndings(originalText ?? string.Empty);
        var rev = NormalizeLineEndings(revisedText ?? string.Empty);

        if (orig.Length == 0 && rev.Length == 0)
        {
            return [];
        }

        if (orig == rev)
        {
            return [new DiffSegment(DiffOp.Equal, rev)];
        }

        if (orig.Length == 0)
        {
            return [new DiffSegment(DiffOp.Insert, rev)];
        }

        if (rev.Length == 0)
        {
            return [new DiffSegment(DiffOp.Delete, orig)];
        }

        var origTokens = Tokenize(orig);
        var revTokens = Tokenize(rev);

        // 防止超长文本导致 O(N*M) 内存膨胀，自动降级为按行对比
        if (origTokens.Count > MaxTokenMatrixCount || revTokens.Count > MaxTokenMatrixCount)
        {
            origTokens = SplitLinesKeepNewline(orig);
            revTokens = SplitLinesKeepNewline(rev);
        }

        if (origTokens.Count > MaxTokenMatrixCount || revTokens.Count > MaxTokenMatrixCount)
        {
            return
            [
                new DiffSegment(DiffOp.Delete, orig),
                new DiffSegment(DiffOp.Insert, rev)
            ];
        }

        return ComputeLcsDiff(origTokens, revTokens);
    }

    internal static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];

            if (c == '\n')
            {
                tokens.Add("\n");
                i++;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                var start = i;
                while (i < text.Length && text[i] != '\n' && char.IsWhiteSpace(text[i]))
                {
                    i++;
                }

                tokens.Add(text[start..i]);
                continue;
            }

            if (IsCjkChar(c))
            {
                tokens.Add(c.ToString());
                i++;
                continue;
            }

            if (char.IsLetterOrDigit(c) || c == '_' || c == '\'' || c == '-')
            {
                var start = i;
                while (i < text.Length &&
                       !IsCjkChar(text[i]) &&
                       (char.IsLetterOrDigit(text[i]) || text[i] == '_' || text[i] == '\'' || text[i] == '-'))
                {
                    i++;
                }

                tokens.Add(text[start..i]);
                continue;
            }

            tokens.Add(c.ToString());
            i++;
        }

        return tokens;
    }

    private static List<string> SplitLinesKeepNewline(string text)
    {
        var lines = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                lines.Add(text[start..(i + 1)]);
                start = i + 1;
            }
        }

        if (start < text.Length)
        {
            lines.Add(text[start..]);
        }

        return lines;
    }

    private static List<DiffSegment> ComputeLcsDiff(List<string> a, List<string> b)
    {
        var n = a.Count;
        var m = b.Count;

        // 裁剪公共前后缀以大幅缩小 DP 矩阵
        var prefix = 0;
        while (prefix < n && prefix < m && string.Equals(a[prefix], b[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < n - prefix &&
               suffix < m - prefix &&
               string.Equals(a[n - 1 - suffix], b[m - 1 - suffix], StringComparison.Ordinal))
        {
            suffix++;
        }

        var midA = n - prefix - suffix;
        var midB = m - prefix - suffix;

        var raw = new List<DiffSegment>();
        for (var i = 0; i < prefix; i++)
        {
            raw.Add(new DiffSegment(DiffOp.Equal, a[i]));
        }

        if (midA > 0 || midB > 0)
        {
            var dp = new int[midA + 1, midB + 1];
            for (var i = midA - 1; i >= 0; i--)
            {
                for (var j = midB - 1; j >= 0; j--)
                {
                    if (string.Equals(a[prefix + i], b[prefix + j], StringComparison.Ordinal))
                    {
                        dp[i, j] = dp[i + 1, j + 1] + 1;
                    }
                    else
                    {
                        dp[i, j] = dp[i + 1, j] >= dp[i, j + 1] ? dp[i + 1, j] : dp[i, j + 1];
                    }
                }
            }

            int x = 0, y = 0;
            while (x < midA && y < midB)
            {
                if (string.Equals(a[prefix + x], b[prefix + y], StringComparison.Ordinal))
                {
                    raw.Add(new DiffSegment(DiffOp.Equal, a[prefix + x]));
                    x++;
                    y++;
                }
                else if (dp[x + 1, y] >= dp[x, y + 1])
                {
                    raw.Add(new DiffSegment(DiffOp.Delete, a[prefix + x]));
                    x++;
                }
                else
                {
                    raw.Add(new DiffSegment(DiffOp.Insert, b[prefix + y]));
                    y++;
                }
            }

            while (x < midA)
            {
                raw.Add(new DiffSegment(DiffOp.Delete, a[prefix + x]));
                x++;
            }

            while (y < midB)
            {
                raw.Add(new DiffSegment(DiffOp.Insert, b[prefix + y]));
                y++;
            }
        }

        for (var i = 0; i < suffix; i++)
        {
            raw.Add(new DiffSegment(DiffOp.Equal, a[n - suffix + i]));
        }

        return MergeAdjacent(raw);
    }

    private static List<DiffSegment> MergeAdjacent(List<DiffSegment> raw)
    {
        if (raw.Count <= 1)
        {
            return raw;
        }

        var merged = new List<DiffSegment>(raw.Count);
        var currentOp = raw[0].Op;
        var sb = new StringBuilder(raw[0].Text);

        for (var i = 1; i < raw.Count; i++)
        {
            if (raw[i].Op == currentOp)
            {
                sb.Append(raw[i].Text);
            }
            else
            {
                merged.Add(new DiffSegment(currentOp, sb.ToString()));
                currentOp = raw[i].Op;
                sb.Clear();
                sb.Append(raw[i].Text);
            }
        }

        merged.Add(new DiffSegment(currentOp, sb.ToString()));
        return merged;
    }

    private static string NormalizeLineEndings(string s) => s.Replace("\r\n", "\n").Replace('\r', '\n');

    private static bool IsCjkChar(char c)
    {
        return (c >= '\u4E00' && c <= '\u9FFF') ||
               (c >= '\u3400' && c <= '\u4DBF') ||
               (c >= '\u3040' && c <= '\u30FF') ||
               (c >= '\uAC00' && c <= '\uD7AF');
    }
}
