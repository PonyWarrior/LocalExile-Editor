using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.Core.Services;

public sealed record StatSearchResult(
    int RowIndex,
    string StatId,
    string DescriptionPreview,
    string? StatText = null)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(DescriptionPreview)
        ? StatId
        : $"{DescriptionPreview}  [{StatId}]";
}

/// <summary>
/// Parses PoE <c>Metadata/StatDescriptions/stat_descriptions.txt</c> and
/// <c>Metadata/StatDescriptions/passive_skill_stat_descriptions.txt</c> from the workspace or stock bundles,
/// translates <c>(statId, value)</c> pairs into authentic English tooltip lines, and powers
/// plain-English stat search (matching both English descriptions and internal <c>Stats.Id</c>).
/// Falls back gracefully to smart humanized stat IDs when description files are absent.
/// </summary>
public sealed partial class StatDescriptionService
{
    public const string DefaultStatDescriptionsPath = "metadata/statdescriptions/stat_descriptions.txt";
    public const string PassiveSkillStatDescriptionsPath = "metadata/statdescriptions/passive_skill_stat_descriptions.txt";

    private sealed record StatRange(int? Min, int? Max)
    {
        public bool Matches(int value)
            => (!Min.HasValue || value >= Min.Value) && (!Max.HasValue || value <= Max.Value);
    }

    private sealed record StatVariant(
        IReadOnlyList<StatRange> Ranges,
        string Template,
        IReadOnlyList<(string Name, int ArgIndex)> Handlers);

    private sealed record StatDescriptionBlock(
        IReadOnlyList<string> StatIds,
        IReadOnlyList<StatVariant> Variants);

    [GeneratedRegex(@"\{(?<idx>\d+)(?::(?<fmt>[^}]+))?\}", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderRegex();

    [GeneratedRegex(@"""(?<text>(?:[^""\\]|\\.)*)""", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedTextRegex();

    private readonly EditorWorkspace _workspace;
    private readonly object _gate = new();
    private bool _loaded;
    private Dictionary<string, List<StatDescriptionBlock>> _blocksByStatId = new(StringComparer.OrdinalIgnoreCase);

    public StatDescriptionService(EditorWorkspace workspace)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
    }

    public int LoadedDescriptionCount
    {
        get
        {
            EnsureLoaded();
            lock (_gate)
            {
                return _blocksByStatId.Count;
            }
        }
    }

    public void InvalidateCache()
    {
        lock (_gate)
        {
            _loaded = false;
            _blocksByStatId.Clear();
        }
    }

    /// <summary>
    /// Formats a single <c>(statId, value)</c> pair into an authentic PoE English line.
    /// </summary>
    public string FormatStat(string statId, int value)
    {
        if (string.IsNullOrWhiteSpace(statId))
        {
            return string.Empty;
        }

        string trimmedId = statId.Trim();
        EnsureLoaded();

        StatDescriptionBlock? singleBlock = FindSingleStatBlock(trimmedId);
        if (singleBlock is not null)
        {
            string? rendered = TryRenderBlock(singleBlock, [value]);
            if (!string.IsNullOrWhiteSpace(rendered))
            {
                return rendered;
            }
        }

        return HumanizeStatFallback(trimmedId, value);
    }

    /// <summary>
    /// Formats a sequence of <c>(statId, value)</c> pairs, combining multi-stat descriptions
    /// (such as min/max added damage) where applicable and falling back cleanly for single stats.
    /// </summary>
    public IReadOnlyList<string> FormatStats(IEnumerable<(string StatId, int Value)> stats)
    {
        ArgumentNullException.ThrowIfNull(stats);
        List<(string StatId, int Value)> items = stats
            .Where(static s => !string.IsNullOrWhiteSpace(s.StatId))
            .Select(static s => (s.StatId.Trim(), s.Value))
            .ToList();

        if (items.Count == 0)
        {
            return [];
        }

        EnsureLoaded();
        var consumed = new bool[items.Count];
        var lines = new List<string>(items.Count);

        for (int i = 0; i < items.Count; i++)
        {
            if (consumed[i])
            {
                continue;
            }

            (string statId, int value) = items[i];
            if (TryMatchMultiStatBlock(items, i, consumed, out string? multiLine) && !string.IsNullOrWhiteSpace(multiLine))
            {
                lines.Add(multiLine);
                continue;
            }

            consumed[i] = true;
            lines.Add(FormatStat(statId, value));
        }

        return lines;
    }

    /// <summary>
    /// Returns a human-readable template preview for <paramref name="statId"/> (e.g. <c>"+# to maximum Life"</c>
    /// or <c>"#% increased Fire Damage"</c>) for display and plain-English search.
    /// </summary>
    public string GetTemplatePreview(string statId)
    {
        if (string.IsNullOrWhiteSpace(statId))
        {
            return string.Empty;
        }

        string trimmedId = statId.Trim();
        EnsureLoaded();

        StatDescriptionBlock? block = FindSingleStatBlock(trimmedId) ?? FindAnyStatBlock(trimmedId);
        if (block is not null && block.Variants.Count > 0)
        {
            StatVariant preferred = block.Variants.FirstOrDefault(v =>
                v.Ranges.Count > 0 && v.Ranges[0].Matches(10)) ?? block.Variants[0];
            return CleanTemplateForPreview(preferred.Template);
        }

        return HumanizeStatTemplatePreview(trimmedId);
    }

    /// <summary>
    /// Searches <paramref name="catalog"/> by both plain-English description text and internal <c>Stats.Id</c>.
    /// </summary>
    public IReadOnlyList<StatSearchResult> SearchStats(
        string? query,
        IReadOnlyList<StatCatalogEntry> catalog,
        int limit = 100)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        EnsureLoaded();

        int max = Math.Clamp(limit, 1, 500);
        string q = (query ?? string.Empty).Trim();
        if (q.Length == 0)
        {
            return catalog
                .Take(max)
                .Select(e => new StatSearchResult(e.RowIndex, e.Id, GetTemplatePreview(e.Id), e.Text))
                .ToList();
        }

        string[] tokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var scored = new List<(int Score, StatSearchResult Item)>();
        for (int i = 0; i < catalog.Count; i++)
        {
            StatCatalogEntry entry = catalog[i];
            string preview = GetTemplatePreview(entry.Id);
            string text = entry.Text ?? string.Empty;

            int score = ComputeMatchScore(entry.Id, preview, text, q, tokens);
            if (score > 0)
            {
                scored.Add((score, new StatSearchResult(entry.RowIndex, entry.Id, preview, entry.Text)));
            }
        }

        return scored
            .OrderByDescending(static x => x.Score)
            .ThenBy(static x => x.Item.StatId.Length)
            .ThenBy(static x => x.Item.StatId, StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .Select(static x => x.Item)
            .ToList();
    }

    /// <summary>
    /// Parses a PoE stat descriptions text payload directly (exposed for unit tests and custom overlays).
    /// </summary>
    public void LoadFromText(string text, bool overwriteExisting = true)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        lock (_gate)
        {
            _loaded = true;
            ParseTextIntoMap(text, _blocksByStatId, overwriteExisting);
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        lock (_gate)
        {
            if (_loaded)
            {
                return;
            }

            // Load base stat descriptions first, then passive-specific overrides.
            TryLoadFileIntoMap(DefaultStatDescriptionsPath, _blocksByStatId, overwriteExisting: true);
            TryLoadFileIntoMap(PassiveSkillStatDescriptionsPath, _blocksByStatId, overwriteExisting: true);
            _loaded = true;
        }
    }

    private void TryLoadFileIntoMap(
        string virtualPath,
        Dictionary<string, List<StatDescriptionBlock>> map,
        bool overwriteExisting)
    {
        try
        {
            if (!_workspace.TryReadBytes(virtualPath, out byte[] raw, out _))
            {
                return;
            }

            string text = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(raw));
            ParseTextIntoMap(text, map, overwriteExisting);
        }
        catch
        {
            // Non-fatal: fall back to humanized stat IDs if file is unreadable.
        }
    }

    private static void ParseTextIntoMap(
        string text,
        Dictionary<string, List<StatDescriptionBlock>> map,
        bool overwriteExisting)
    {
        string[] lines = text.Split('\n');
        int i = 0;

        while (i < lines.Length)
        {
            string line = lines[i].Trim();
            if (!line.StartsWith("description", StringComparison.OrdinalIgnoreCase)
                || (line.Length > 11 && !char.IsWhiteSpace(line[11])))
            {
                i++;
                continue;
            }

            i++;
            // Skip blank lines and comments
            while (i < lines.Length && IsSkippableLine(lines[i]))
            {
                i++;
            }

            if (i >= lines.Length)
            {
                break;
            }

            // Header line: <statCount> <statId1> [statId2 ...]
            string[] headerTokens = lines[i].Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            i++;
            if (headerTokens.Length < 2 || !int.TryParse(headerTokens[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int statCount) || statCount <= 0)
            {
                continue;
            }

            var statIds = new List<string>(statCount);
            for (int s = 1; s < headerTokens.Length && statIds.Count < statCount; s++)
            {
                statIds.Add(headerTokens[s]);
            }

            if (statIds.Count == 0)
            {
                continue;
            }

            while (i < lines.Length && IsSkippableLine(lines[i]))
            {
                i++;
            }

            if (i >= lines.Length)
            {
                break;
            }

            // Default English variant count line (e.g. "2" or "1")
            string countLine = lines[i].Trim();
            if (!int.TryParse(countLine, NumberStyles.Integer, CultureInfo.InvariantCulture, out int variantCount) || variantCount <= 0)
            {
                continue;
            }

            i++;
            var variants = new List<StatVariant>(variantCount);
            int parsedVariants = 0;
            while (i < lines.Length && parsedVariants < variantCount)
            {
                string rawVariant = lines[i].Trim();
                i++;
                if (string.IsNullOrEmpty(rawVariant))
                {
                    continue;
                }

                // Stop if we accidentally hit a language section or next description
                if (rawVariant.StartsWith("lang ", StringComparison.OrdinalIgnoreCase)
                    || rawVariant.Equals("description", StringComparison.OrdinalIgnoreCase))
                {
                    i--;
                    break;
                }

                if (TryParseVariantLine(rawVariant, statIds.Count, out StatVariant? variant) && variant is not null)
                {
                    variants.Add(variant);
                    parsedVariants++;
                }
            }

            if (variants.Count == 0)
            {
                continue;
            }

            var block = new StatDescriptionBlock(statIds, variants);
            foreach (string statId in statIds)
            {
                if (!map.TryGetValue(statId, out List<StatDescriptionBlock>? list))
                {
                    list = [];
                    map[statId] = list;
                }

                if (overwriteExisting && statIds.Count == 1)
                {
                    list.Insert(0, block);
                }
                else
                {
                    list.Add(block);
                }
            }
        }
    }

    private static bool IsSkippableLine(string line)
    {
        string trimmed = line.Trim();
        return trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('#');
    }

    private static bool TryParseVariantLine(string line, int statCount, out StatVariant? variant)
    {
        variant = null;
        Match quoteMatch = QuotedTextRegex().Match(line);
        if (!quoteMatch.Success)
        {
            return false;
        }

        string rangePart = line[..quoteMatch.Index].Trim();
        string template = quoteMatch.Groups["text"].Value
            .Replace("\\n", "\n", StringComparison.Ordinal)
            .Replace("\\\"", "\"", StringComparison.Ordinal);
        string trailingPart = line[(quoteMatch.Index + quoteMatch.Length)..].Trim();

        string[] rangeTokens = rangePart.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (rangeTokens.Length < statCount)
        {
            return false;
        }

        var ranges = new List<StatRange>(statCount);
        for (int r = 0; r < statCount; r++)
        {
            ranges.Add(ParseRangeToken(rangeTokens[r]));
        }

        var handlers = new List<(string Name, int ArgIndex)>();
        if (trailingPart.Length > 0)
        {
            string[] trailTokens = trailingPart.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            for (int t = 0; t < trailTokens.Length; t++)
            {
                string name = trailTokens[t];
                int argIndex = 0;
                if (t + 1 < trailTokens.Length
                    && int.TryParse(trailTokens[t + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int oneBased)
                    && oneBased >= 1)
                {
                    argIndex = oneBased - 1;
                    t++;
                }

                handlers.Add((name, argIndex));
            }
        }

        variant = new StatVariant(ranges, template, handlers);
        return true;
    }

    private static StatRange ParseRangeToken(string token)
    {
        if (token == "#")
        {
            return new StatRange(null, null);
        }

        int bar = token.IndexOf('|');
        if (bar < 0)
        {
            return int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int exact)
                ? new StatRange(exact, exact)
                : new StatRange(null, null);
        }

        string left = token[..bar];
        string right = token[(bar + 1)..];
        int? min = left == "#" ? null : int.TryParse(left, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lo) ? lo : null;
        int? max = right == "#" ? null : int.TryParse(right, NumberStyles.Integer, CultureInfo.InvariantCulture, out int hi) ? hi : null;
        return new StatRange(min, max);
    }

    private StatDescriptionBlock? FindSingleStatBlock(string statId)
    {
        lock (_gate)
        {
            if (!_blocksByStatId.TryGetValue(statId, out List<StatDescriptionBlock>? blocks))
            {
                return null;
            }

            return blocks.FirstOrDefault(static b => b.StatIds.Count == 1);
        }
    }

    private StatDescriptionBlock? FindAnyStatBlock(string statId)
    {
        lock (_gate)
        {
            if (!_blocksByStatId.TryGetValue(statId, out List<StatDescriptionBlock>? blocks) || blocks.Count == 0)
            {
                return null;
            }

            return blocks[0];
        }
    }

    private bool TryMatchMultiStatBlock(
        List<(string StatId, int Value)> items,
        int startIndex,
        bool[] consumed,
        out string? renderedLine)
    {
        renderedLine = null;
        string primaryStatId = items[startIndex].StatId;
        List<StatDescriptionBlock>? blocks;
        lock (_gate)
        {
            if (!_blocksByStatId.TryGetValue(primaryStatId, out List<StatDescriptionBlock>? found))
            {
                return false;
            }

            blocks = found.Where(static b => b.StatIds.Count > 1).ToList();
        }

        foreach (StatDescriptionBlock block in blocks)
        {
            var matchedIndices = new int[block.StatIds.Count];
            var values = new int[block.StatIds.Count];
            bool allFound = true;

            for (int k = 0; k < block.StatIds.Count; k++)
            {
                string needed = block.StatIds[k];
                int foundIdx = -1;
                for (int j = 0; j < items.Count; j++)
                {
                    if (!consumed[j] && string.Equals(items[j].StatId, needed, StringComparison.OrdinalIgnoreCase))
                    {
                        foundIdx = j;
                        break;
                    }
                }

                if (foundIdx < 0)
                {
                    allFound = false;
                    break;
                }

                matchedIndices[k] = foundIdx;
                values[k] = items[foundIdx].Value;
            }

            if (!allFound)
            {
                continue;
            }

            string? rendered = TryRenderBlock(block, values);
            if (!string.IsNullOrWhiteSpace(rendered))
            {
                foreach (int idx in matchedIndices)
                {
                    consumed[idx] = true;
                }

                renderedLine = rendered;
                return true;
            }
        }

        return false;
    }

    private static string? TryRenderBlock(StatDescriptionBlock block, int[] rawValues)
    {
        StatVariant? matched = null;
        foreach (StatVariant variant in block.Variants)
        {
            if (variant.Ranges.Count != rawValues.Length)
            {
                continue;
            }

            bool ok = true;
            for (int i = 0; i < rawValues.Length; i++)
            {
                if (!variant.Ranges[i].Matches(rawValues[i]))
                {
                    ok = false;
                    break;
                }
            }

            if (ok)
            {
                matched = variant;
                break;
            }
        }

        if (matched is null)
        {
            return null;
        }

        double[] values = rawValues.Select(static v => (double)v).ToArray();
        foreach ((string handlerName, int argIndex) in matched.Handlers)
        {
            if (argIndex < 0 || argIndex >= values.Length)
            {
                continue;
            }

            switch (handlerName.ToLowerInvariant())
            {
                case "negate":
                    values[argIndex] = -values[argIndex];
                    break;
                case "per_minute_to_per_second":
                case "per_minute_to_per_second_0dp":
                case "per_minute_to_per_second_1dp":
                case "per_minute_to_per_second_2dp":
                case "per_minute_to_per_second_2dp_if_required":
                    values[argIndex] /= 60.0;
                    break;
                case "divide_by_ten_0dp":
                case "divide_by_ten_1dp_if_required":
                case "divide_by_ten":
                    values[argIndex] /= 10.0;
                    break;
                case "divide_by_one_hundred":
                case "divide_by_one_hundred_0dp":
                case "divide_by_one_hundred_1dp":
                case "divide_by_one_hundred_2dp":
                case "divide_by_one_hundred_2dp_if_required":
                    values[argIndex] /= 100.0;
                    break;
                case "milliseconds_to_seconds":
                case "milliseconds_to_seconds_0dp":
                case "milliseconds_to_seconds_1dp":
                case "milliseconds_to_seconds_2dp":
                case "milliseconds_to_seconds_2dp_if_required":
                    values[argIndex] /= 1000.0;
                    break;
            }
        }

        string rendered = PlaceholderRegex().Replace(matched.Template, match =>
        {
            int idx = int.Parse(match.Groups["idx"].Value, CultureInfo.InvariantCulture);
            if (idx < 0 || idx >= values.Length)
            {
                return match.Value;
            }

            string fmt = match.Groups["fmt"].Value;
            double v = values[idx];
            bool forcePlus = fmt.Contains('+', StringComparison.Ordinal);
            bool isInteger = Math.Abs(v - Math.Round(v)) < 1e-6;
            string numText = isInteger
                ? ((long)Math.Round(v)).ToString(CultureInfo.InvariantCulture)
                : v.ToString("0.##", CultureInfo.InvariantCulture);

            if (forcePlus && v >= 0 && !numText.StartsWith('+'))
            {
                numText = "+" + numText;
            }

            return numText;
        });

        return rendered.Replace("%%", "%", StringComparison.Ordinal).Trim();
    }

    private static string CleanTemplateForPreview(string template)
    {
        string preview = PlaceholderRegex().Replace(template, match =>
        {
            string fmt = match.Groups["fmt"].Value;
            return fmt.Contains('+', StringComparison.Ordinal) ? "+#" : "#";
        });
        return preview.Replace("%%", "%", StringComparison.Ordinal).Replace('\n', ' ').Trim();
    }

    private static int ComputeMatchScore(
        string statId,
        string preview,
        string statText,
        string fullQuery,
        string[] tokens)
    {
        if (string.Equals(statId, fullQuery, StringComparison.OrdinalIgnoreCase))
        {
            return 1000;
        }

        if (statId.StartsWith(fullQuery, StringComparison.OrdinalIgnoreCase))
        {
            return 800;
        }

        if (preview.Contains(fullQuery, StringComparison.OrdinalIgnoreCase))
        {
            return 700;
        }

        if (statId.Contains(fullQuery, StringComparison.OrdinalIgnoreCase))
        {
            return 600;
        }

        if (statText.Length > 0 && statText.Contains(fullQuery, StringComparison.OrdinalIgnoreCase))
        {
            return 550;
        }

        if (tokens.Length > 1)
        {
            bool allInPreview = tokens.All(t => preview.Contains(t, StringComparison.OrdinalIgnoreCase));
            if (allInPreview)
            {
                return 500;
            }

            bool allInCombined = tokens.All(t =>
                statId.Contains(t, StringComparison.OrdinalIgnoreCase)
                || preview.Contains(t, StringComparison.OrdinalIgnoreCase)
                || statText.Contains(t, StringComparison.OrdinalIgnoreCase));
            if (allInCombined)
            {
                return 400;
            }
        }

        return 0;
    }

    private static string HumanizeStatFallback(string statId, int value)
    {
        if (statId.EndsWith("_+%_final", StringComparison.OrdinalIgnoreCase))
        {
            string core = HumanizeWords(statId[..^9]);
            return value >= 0
                ? $"{value}% more {core}"
                : $"{Math.Abs(value)}% less {core}";
        }

        if (statId.EndsWith("_+%", StringComparison.OrdinalIgnoreCase))
        {
            string core = HumanizeWords(statId[..^3]);
            return value >= 0
                ? $"{value}% increased {core}"
                : $"{Math.Abs(value)}% reduced {core}";
        }

        if (statId.EndsWith("_%", StringComparison.OrdinalIgnoreCase))
        {
            string core = HumanizeWords(statId[..^2]);
            string sign = value >= 0 ? "+" : string.Empty;
            return $"{sign}{value}% to {core}";
        }

        if (statId.StartsWith("base_", StringComparison.OrdinalIgnoreCase))
        {
            string core = HumanizeWords(statId[5..]);
            string sign = value >= 0 ? "+" : string.Empty;
            return $"{sign}{value} to {core}";
        }

        if (statId.StartsWith("additional_", StringComparison.OrdinalIgnoreCase))
        {
            string core = HumanizeWords(statId[11..]);
            string sign = value >= 0 ? "+" : string.Empty;
            return $"{sign}{value} to {core}";
        }

        string label = HumanizeWords(statId);
        return $"{label}: {value}";
    }

    private static string HumanizeStatTemplatePreview(string statId)
    {
        if (statId.EndsWith("_+%_final", StringComparison.OrdinalIgnoreCase))
        {
            return $"#% more {HumanizeWords(statId[..^9])}";
        }

        if (statId.EndsWith("_+%", StringComparison.OrdinalIgnoreCase))
        {
            return $"#% increased {HumanizeWords(statId[..^3])}";
        }

        if (statId.EndsWith("_%", StringComparison.OrdinalIgnoreCase))
        {
            return $"+#% to {HumanizeWords(statId[..^2])}";
        }

        if (statId.StartsWith("base_", StringComparison.OrdinalIgnoreCase))
        {
            return $"+# to {HumanizeWords(statId[5..])}";
        }

        if (statId.StartsWith("additional_", StringComparison.OrdinalIgnoreCase))
        {
            return $"+# to {HumanizeWords(statId[11..])}";
        }

        return HumanizeWords(statId);
    }

    private static string HumanizeWords(string raw)
    {
        string[] parts = raw.Split('_', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return raw;
        }

        var sb = new StringBuilder(raw.Length + 8);
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }

            string word = parts[i];
            if (word.Equals("maximum", StringComparison.OrdinalIgnoreCase)
                || word.Equals("minimum", StringComparison.OrdinalIgnoreCase)
                || word.Equals("to", StringComparison.OrdinalIgnoreCase)
                || word.Equals("with", StringComparison.OrdinalIgnoreCase)
                || word.Equals("and", StringComparison.OrdinalIgnoreCase)
                || word.Equals("of", StringComparison.OrdinalIgnoreCase)
                || word.Equals("per", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append(word.ToLowerInvariant());
            }
            else if (word.Length > 0)
            {
                sb.Append(char.ToUpperInvariant(word[0]));
                if (word.Length > 1)
                {
                    sb.Append(word[1..].ToLowerInvariant());
                }
            }
        }

        return sb.ToString();
    }
}
