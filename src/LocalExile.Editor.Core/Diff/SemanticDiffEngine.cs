using LocalExile.Editor.Core.Diagnostics;

namespace LocalExile.Editor.Core.Diff;

public sealed record DiffLineItem(
    int? OldLineNumber,
    int? NewLineNumber,
    string Kind,
    string Text)
{
    public bool IsAdded => string.Equals(Kind, "added", StringComparison.Ordinal);
    public bool IsRemoved => string.Equals(Kind, "removed", StringComparison.Ordinal);
    public bool IsHunk => string.Equals(Kind, "hunk", StringComparison.Ordinal);
    public bool IsHeader => string.Equals(Kind, "header", StringComparison.Ordinal);
    public bool IsContext => string.Equals(Kind, "context", StringComparison.Ordinal);
    public string LineNumberLabel =>
        $"{(OldLineNumber.HasValue ? OldLineNumber.Value.ToString() : string.Empty),4} {(NewLineNumber.HasValue ? NewLineNumber.Value.ToString() : string.Empty),4}";
}

public static class SemanticDiffEngine
{
    public static IReadOnlyList<DiffLineItem> ParseUnifiedDiffLines(string? unifiedDiff)
    {
        if (string.IsNullOrEmpty(unifiedDiff))
        {
            return [];
        }

        string[] rawLines = unifiedDiff.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var result = new List<DiffLineItem>(rawLines.Length);
        int oldLine = 0;
        int newLine = 0;

        foreach (string line in rawLines)
        {
            if (line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                TryParseHunkHeader(line, out oldLine, out newLine);
                result.Add(new DiffLineItem(null, null, "hunk", line));
            }
            else if (line.StartsWith("--- ", StringComparison.Ordinal) || line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                result.Add(new DiffLineItem(null, null, "header", line));
            }
            else if (line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal))
            {
                result.Add(new DiffLineItem(null, newLine > 0 ? newLine++ : null, "added", line));
            }
            else if (line.StartsWith('-') && !line.StartsWith("---", StringComparison.Ordinal))
            {
                result.Add(new DiffLineItem(oldLine > 0 ? oldLine++ : null, null, "removed", line));
            }
            else
            {
                int? o = oldLine > 0 ? oldLine++ : null;
                int? n = newLine > 0 ? newLine++ : null;
                result.Add(new DiffLineItem(o, n, "context", line));
            }
        }

        return result;
    }

    private static void TryParseHunkHeader(string header, out int oldStart, out int newStart)
    {
        oldStart = 1;
        newStart = 1;
        // Format: @@ -oldStart,oldCount +newStart,newCount @@
        int minusIdx = header.IndexOf('-', StringComparison.Ordinal);
        int plusIdx = header.IndexOf('+', Math.Max(0, minusIdx));
        if (minusIdx >= 0 && plusIdx > minusIdx)
        {
            string oldPart = header.Substring(minusIdx + 1, plusIdx - minusIdx - 1).Trim();
            int commaOld = oldPart.IndexOf(',');
            if (int.TryParse(commaOld >= 0 ? oldPart[..commaOld] : oldPart, out int o) && o >= 0)
            {
                oldStart = Math.Max(1, o);
            }

            int endAt = header.IndexOf("@@", plusIdx, StringComparison.Ordinal);
            string newPart = (endAt > plusIdx ? header.Substring(plusIdx + 1, endAt - plusIdx - 1) : header[(plusIdx + 1)..]).Trim();
            int commaNew = newPart.IndexOf(',');
            if (int.TryParse(commaNew >= 0 ? newPart[..commaNew] : newPart, out int n) && n >= 0)
            {
                newStart = Math.Max(1, n);
            }
        }
    }

    public static SemanticDiff ComputeTextDiff(string assetPath, string? beforeText, string? afterText, int maxChanges = 100)
    {
        if (string.Equals(beforeText, afterText, StringComparison.Ordinal))
        {
            return new SemanticDiff($"No changes in {assetPath}.", []);
        }

        string[] beforeLines = (beforeText ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        string[] afterLines = (afterText ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        // Trim common prefix and suffix first so LCS runs only on the changed middle slice.
        int prefix = 0;
        int minLen = Math.Min(beforeLines.Length, afterLines.Length);
        while (prefix < minLen && string.Equals(beforeLines[prefix], afterLines[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        int beforeEnd = beforeLines.Length;
        int afterEnd = afterLines.Length;
        while (beforeEnd > prefix && afterEnd > prefix
               && string.Equals(beforeLines[beforeEnd - 1], afterLines[afterEnd - 1], StringComparison.Ordinal))
        {
            beforeEnd--;
            afterEnd--;
        }

        int bLen = beforeEnd - prefix;
        int aLen = afterEnd - prefix;
        var changes = new List<SemanticDiffEntry>();

        if ((long)bLen * aLen <= 250_000L)
        {
            // Standard LCS DP table on the trimmed slice.
            int[,] dp = new int[bLen + 1, aLen + 1];
            for (int i = bLen - 1; i >= 0; i--)
            {
                for (int j = aLen - 1; j >= 0; j--)
                {
                    dp[i, j] = string.Equals(beforeLines[prefix + i], afterLines[prefix + j], StringComparison.Ordinal)
                        ? dp[i + 1, j + 1] + 1
                        : Math.Max(dp[i + 1, j], dp[i, j + 1]);
                }
            }

            int bi = 0;
            int aj = 0;
            while ((bi < bLen || aj < aLen) && changes.Count < maxChanges)
            {
                if (bi < bLen && aj < aLen && string.Equals(beforeLines[prefix + bi], afterLines[prefix + aj], StringComparison.Ordinal))
                {
                    bi++;
                    aj++;
                }
                else if (bi < bLen && aj < aLen && dp[bi + 1, aj] == dp[bi, aj + 1])
                {
                    changes.Add(new SemanticDiffEntry("modified", $"{assetPath}:line:{prefix + aj + 1}", beforeLines[prefix + bi], afterLines[prefix + aj]));
                    bi++;
                    aj++;
                }
                else if (aj < aLen && (bi == bLen || dp[bi, aj + 1] >= dp[bi + 1, aj]))
                {
                    changes.Add(new SemanticDiffEntry("added", $"{assetPath}:line:{prefix + aj + 1}", null, afterLines[prefix + aj]));
                    aj++;
                }
                else
                {
                    changes.Add(new SemanticDiffEntry("removed", $"{assetPath}:line:{prefix + bi + 1}", beforeLines[prefix + bi], null));
                    bi++;
                }
            }
        }
        else
        {
            // Bounded fallback for very large diffs inside the trimmed middle slice.
            int max = Math.Max(bLen, aLen);
            for (int i = 0; i < max && changes.Count < maxChanges; i++)
            {
                string? b = i < bLen ? beforeLines[prefix + i] : null;
                string? a = i < aLen ? afterLines[prefix + i] : null;
                if (!string.Equals(b, a, StringComparison.Ordinal))
                {
                    string kind = b is null ? "added" : a is null ? "removed" : "modified";
                    changes.Add(new SemanticDiffEntry(kind, $"{assetPath}:line:{prefix + i + 1}", b, a));
                }
            }
        }

        return new SemanticDiff($"{changes.Count} line change(s) in {assetPath}.", changes);
    }

    public static SemanticDiff ComputeBinaryDiff(string assetPath, byte[]? beforeBytes, byte[]? afterBytes)
    {
        int beforeLen = beforeBytes?.Length ?? 0;
        int afterLen = afterBytes?.Length ?? 0;
        bool equal = beforeBytes is not null && afterBytes is not null && beforeBytes.AsSpan().SequenceEqual(afterBytes);
        if (equal)
        {
            return new SemanticDiff($"No binary changes in {assetPath} ({afterLen} bytes).", []);
        }

        string kind = beforeBytes is null ? "added" : afterBytes is null ? "removed" : "modified";
        return new SemanticDiff(
            $"{kind} binary asset {assetPath} ({beforeLen} -> {afterLen} bytes).",
            [new SemanticDiffEntry(kind, assetPath, $"{beforeLen} bytes", $"{afterLen} bytes")]);
    }
}
