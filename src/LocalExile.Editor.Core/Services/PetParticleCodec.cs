using System.Globalization;
using System.Text;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Editor.Core.Diagnostics;

namespace LocalExile.Editor.Core.Services;

public sealed record PetProperty(string Key, string Value, int LineNumber, bool UsesEquals = false);

public sealed record PetSection(string Name, int StartLine, IReadOnlyList<PetProperty> Properties);

public sealed record PetDocument(
    string VirtualPath,
    int? Version,
    IReadOnlyList<PetProperty> RootProperties,
    IReadOnlyList<PetSection> Sections,
    int LineCount,
    IReadOnlyList<string>? RawLines = null);

public sealed record PetInspectResult(
    string VirtualPath,
    string Source,
    PetDocument Document,
    IReadOnlyList<EditorDiagnostic> Diagnostics);

/// <summary>
/// Codec and validator for Path of Exile <c>.pet</c> particle emitter text files.
/// Supports UTF-16LE / UTF-8 parsing, structured section/property extraction, formatting, and validation.
/// </summary>
public static class PetParticleCodec
{
    private static readonly HashSet<string> NumericPropertyKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "version", "rate", "lifetime", "min_lifetime", "max_lifetime", "size", "scale",
        "speed", "gravity", "max_particles", "emission_rate", "duration", "delay",
    };

    public static PetDocument Parse(ReadOnlySpan<byte> bytes, string virtualPath)
    {
        string text = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.DecodeForPath(bytes, virtualPath));
        return ParseText(text, virtualPath);
    }

    public static PetDocument ParseText(string text, string virtualPath)
    {
        string normalized = (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        string[] lines = normalized.Split('\n');

        int? version = null;
        var rootProps = new List<PetProperty>();
        var sections = new List<PetSection>();

        string? pendingSection = null;
        string? activeSection = null;
        int activeSectionLine = 0;
        List<PetProperty>? activeProps = null;
        int braceDepth = 0;

        for (int i = 0; i < lines.Length; i++)
        {
            int lineNum = i + 1;
            string line = StripLineComment(lines[i]).Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line == "{")
            {
                braceDepth++;
                if (braceDepth == 1)
                {
                    activeSection = pendingSection ?? $"Section_{sections.Count + 1}";
                    activeSectionLine = lineNum;
                    activeProps = [];
                    pendingSection = null;
                }

                continue;
            }

            if (line == "}")
            {
                if (braceDepth == 1 && activeSection is not null && activeProps is not null)
                {
                    sections.Add(new PetSection(activeSection, activeSectionLine, activeProps));
                    activeSection = null;
                    activeProps = null;
                }

                braceDepth = Math.Max(0, braceDepth - 1);
                continue;
            }

            if (line.EndsWith('{'))
            {
                string header = line[..^1].Trim();
                braceDepth++;
                if (braceDepth == 1)
                {
                    activeSection = string.IsNullOrWhiteSpace(header) ? $"Section_{sections.Count + 1}" : header;
                    activeSectionLine = lineNum;
                    activeProps = [];
                    pendingSection = null;
                }
                else if (header.Length > 0 && activeProps is not null)
                {
                    activeProps.Add(new PetProperty(header, string.Empty, lineNum));
                }

                continue;
            }

            if (braceDepth > 0 && activeProps is not null)
            {
                if (TryParseKeyValue(line, allowWhitespace: true, out string key, out string val, out bool usesEq))
                {
                    activeProps.Add(new PetProperty(key, val, lineNum, usesEq));
                }
                else
                {
                    // Preserve standalone directive / quoted asset path lines inside emitter blocks.
                    activeProps.Add(new PetProperty(line, string.Empty, lineNum));
                }

                continue;
            }

            if (TryParseKeyValue(line, allowWhitespace: false, out string rootKey, out string rootVal, out bool rootUsesEq))
            {
                if (rootKey.Equals("version", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(rootVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ver))
                {
                    version = ver;
                }

                rootProps.Add(new PetProperty(rootKey, rootVal, lineNum, rootUsesEq));
                pendingSection = null;
            }
            else if (int.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                // Root emitter count line (e.g. "2" before anonymous "{ ... }" blocks in PoE 3.29 .pet files).
                rootProps.Add(new PetProperty(line, string.Empty, lineNum));
                pendingSection = null;
            }
            else
            {
                pendingSection = line;
            }
        }

        if (activeSection is not null && activeProps is not null)
        {
            sections.Add(new PetSection(activeSection, activeSectionLine, activeProps));
        }

        return new PetDocument(virtualPath, version, rootProps, sections, lines.Length, lines);
    }

    public static string Format(PetDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc.RawLines is not null)
        {
            return string.Join('\n', doc.RawLines);
        }

        var sb = new StringBuilder();
        bool wroteVersion = false;
        foreach (PetProperty p in doc.RootProperties)
        {
            if (p.Key.Equals("version", StringComparison.OrdinalIgnoreCase))
            {
                wroteVersion = true;
            }

            AppendProperty(sb, p, indent: string.Empty);
        }

        if (!wroteVersion && doc.Version.HasValue)
        {
            sb.Insert(0, $"version {doc.Version.Value}\n");
        }

        foreach (PetSection sec in doc.Sections)
        {
            if (sb.Length > 0)
            {
                sb.AppendLine();
            }

            sb.AppendLine(sec.Name);
            sb.AppendLine("{");
            foreach (PetProperty p in sec.Properties)
            {
                AppendProperty(sb, p, indent: "    ");
            }

            sb.AppendLine("}");
        }

        return sb.ToString();
    }

    private static void AppendProperty(StringBuilder sb, PetProperty p, string indent)
    {
        sb.Append(indent).Append(p.Key);
        if (p.Value.Length > 0)
        {
            sb.Append(p.UsesEquals ? " = " : " ").Append(p.Value);
        }

        sb.AppendLine();
    }

    public static IReadOnlyList<EditorDiagnostic> Validate(ReadOnlySpan<byte> bytes, string virtualPath)
    {
        string text = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.DecodeForPath(bytes, virtualPath));
        return ValidateText(text, virtualPath);
    }

    public static IReadOnlyList<EditorDiagnostic> ValidateText(string text, string virtualPath)
    {
        var diags = new List<EditorDiagnostic>();
        string normalized = (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (string.IsNullOrWhiteSpace(normalized))
        {
            diags.Add(new EditorDiagnostic("PET001", "error", virtualPath, "root", ".pet particle file is empty."));
            return diags;
        }

        string[] lines = normalized.Split('\n');
        int braceDepth = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = StripLineComment(lines[i]);
            bool inQuotes = false;
            foreach (char c in line)
            {
                if (c == '"') inQuotes = !inQuotes;
                if (inQuotes) continue;
                if (c == '{') braceDepth++;
                else if (c == '}')
                {
                    braceDepth--;
                    if (braceDepth < 0)
                    {
                        diags.Add(new EditorDiagnostic("PET002", "error", virtualPath, $"line:{i + 1}", "Unmatched closing brace '}' in .pet file."));
                        braceDepth = 0;
                    }
                }
            }
        }

        if (braceDepth > 0)
        {
            diags.Add(new EditorDiagnostic("PET002", "error", virtualPath, "eof", $"Unclosed '{{' brace(s) ({braceDepth} remaining) in .pet file."));
        }

        PetDocument doc = ParseText(normalized, virtualPath);
        if (doc.RootProperties.Count == 0 && doc.Sections.Count == 0)
        {
            diags.Add(new EditorDiagnostic("PET003", "warning", virtualPath, "root", "No particle properties or sections parsed from .pet file."));
        }

        foreach (PetProperty prop in doc.RootProperties.Concat(doc.Sections.SelectMany(static s => s.Properties)))
        {
            if (prop.Value.Length > 0 && NumericPropertyKeys.Contains(prop.Key))
            {
                string firstToken = prop.Value.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
                if (!double.TryParse(firstToken, NumberStyles.Float, CultureInfo.InvariantCulture, out double num) || !double.IsFinite(num))
                {
                    diags.Add(new EditorDiagnostic("PET004", "error", virtualPath, $"line:{prop.LineNumber}", $"Property '{prop.Key}' expects a finite numeric value, got '{prop.Value}'."));
                }
            }
        }

        return diags;
    }

    private static bool TryParseKeyValue(string line, bool allowWhitespace, out string key, out string val, out bool usesEquals)
    {
        if (line.StartsWith('"'))
        {
            key = string.Empty;
            val = string.Empty;
            usesEquals = false;
            return false;
        }

        int eq = line.IndexOf('=');
        if (eq > 0)
        {
            string eqKey = line[..eq].Trim();
            if (eqKey.Length > 0 && eqKey.IndexOfAny([' ', '\t', '"']) < 0)
            {
                key = eqKey;
                val = line[(eq + 1)..].Trim();
                usesEquals = true;
                return true;
            }
        }

        int ws = line.IndexOfAny([' ', '\t']);

        if (ws > 0)
        {
            string head = line[..ws].Trim();
            string tail = line[(ws + 1)..].Trim();
            if (tail.Length > 0 && (allowWhitespace || head.Equals("version", StringComparison.OrdinalIgnoreCase)))
            {
                key = head;
                val = tail;
                usesEquals = false;
                return true;
            }
        }

        key = string.Empty;
        val = string.Empty;
        usesEquals = false;
        return false;
    }

    private static string StripLineComment(string line)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length - 1; i++)
        {
            if (line[i] == '"') inQuotes = !inQuotes;
            if (!inQuotes && line[i] == '/' && line[i + 1] == '/')
            {
                return line[..i];
            }
        }

        return line;
    }
}
