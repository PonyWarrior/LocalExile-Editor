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
        var changes = new List<SemanticDiffEntry>();

        int max = Math.Max(beforeLines.Length, afterLines.Length);
        for (int i = 0; i < max && changes.Count < maxChanges; i++)
        {
            string? b = i < beforeLines.Length ? beforeLines[i] : null;
            string? a = i < afterLines.Length ? afterLines[i] : null;
            if (!string.Equals(b, a, StringComparison.Ordinal))
            {
                string kind = b is null ? "added" : a is null ? "removed" : "modified";
                changes.Add(new SemanticDiffEntry(kind, $"{assetPath}:line:{i + 1}", b, a));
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
