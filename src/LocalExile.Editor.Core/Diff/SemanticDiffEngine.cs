using LocalExile.Editor.Core.Diagnostics;

namespace LocalExile.Editor.Core.Diff;

public static class SemanticDiffEngine
{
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
