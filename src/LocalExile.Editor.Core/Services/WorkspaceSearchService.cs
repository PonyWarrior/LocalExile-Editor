using System.Text.RegularExpressions;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.Core.Services;

public sealed record WorkspaceTextSearchHit(
    string VirtualPath,
    string Source,
    int LineNumber,
    int Column,
    string LineText,
    string MatchText);

public sealed record WorkspaceSearchReport(
    string Query,
    bool UseRegex,
    bool CaseSensitive,
    int FilesScanned,
    bool Truncated,
    bool Cancelled,
    IReadOnlyList<WorkspaceTextSearchHit> Hits);

/// <summary>
/// Streaming UTF-8 / UTF-16LE full-text and regex search across workspace overrides
/// (and optionally stock bundle text assets), skipping binary formats safely.
/// </summary>
public sealed class WorkspaceSearchService
{
    public const int DefaultMaxHits = 500;
    public const int DefaultMaxFiles = 4000;
    private const int MaxFileSizeBytes = 8 * 1024 * 1024;

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".datc64", ".datcl64", ".dat64", ".psg", ".dds", ".png", ".jpg", ".jpeg", ".webp",
        ".db", ".sqlite", ".sqlite3", ".ogg", ".wav", ".mp3", ".flac", ".bank", ".bnk", ".wem",
        ".bk2", ".smd", ".sm", ".fmt", ".ast", ".glb", ".gltf", ".zip", ".7z", ".bin", ".exe", ".dll",
    };

    private readonly EditorWorkspace _workspace;

    public WorkspaceSearchService(EditorWorkspace workspace)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
    }

    public WorkspaceSearchReport Search(
        string query,
        bool useRegex = false,
        bool caseSensitive = false,
        bool includeStock = false,
        IReadOnlyCollection<string>? extensions = null,
        int limit = DefaultMaxHits,
        int maxFiles = DefaultMaxFiles,
        CancellationToken cancellationToken = default)
    {
        string normalizedQuery = query ?? string.Empty;
        if (string.IsNullOrEmpty(normalizedQuery))
        {
            return new WorkspaceSearchReport(string.Empty, useRegex, caseSensitive, 0, false, false, []);
        }

        Regex? regex = null;
        if (useRegex)
        {
            try
            {
                RegexOptions opts = RegexOptions.CultureInvariant | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
                regex = new Regex(normalizedQuery, opts, TimeSpan.FromSeconds(2));
            }
            catch (ArgumentException ex)
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, $"Invalid regex pattern: {ex.Message}");
            }
        }

        int maxHitCount = Math.Clamp(limit, 1, 5000);
        int maxFileCount = Math.Clamp(maxFiles, 1, 20000);
        StringComparison comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        HashSet<string>? extFilter = extensions is { Count: > 0 }
            ? new HashSet<string>(
                extensions.Where(static e => !string.IsNullOrWhiteSpace(e))
                    .Select(static e => e.StartsWith('.') ? e.Trim() : "." + e.Trim()),
                StringComparer.OrdinalIgnoreCase)
            : null;

        IReadOnlyList<WorkspaceFileEntry> files = _workspace.ListFiles(limit: maxFileCount, includeStock: includeStock);
        var hits = new List<WorkspaceTextSearchHit>();
        int scanned = 0;
        bool truncated = false;
        bool cancelled = false;

        foreach (WorkspaceFileEntry entry in files)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            if (hits.Count >= maxHitCount)
            {
                truncated = true;
                break;
            }

            string ext = Path.GetExtension(entry.VirtualPath);
            if (BinaryExtensions.Contains(ext))
            {
                continue;
            }

            if (extFilter is not null && !extFilter.Contains(ext))
            {
                continue;
            }

            if (!_workspace.TryReadBytes(entry.VirtualPath, out byte[] bytes, out string source))
            {
                continue;
            }

            if (bytes.Length == 0 || bytes.Length > MaxFileSizeBytes || IsLikelyBinaryPayload(bytes))
            {
                continue;
            }

            scanned++;
            string text;
            try
            {
                text = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.DecodeForPath(bytes, entry.VirtualPath));
            }
            catch
            {
                continue;
            }

            int lineNum = 0;
            using var reader = new StringReader(text);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                lineNum++;
                if (regex is not null)
                {
                    try
                    {
                        Match m = regex.Match(line);
                        if (m.Success)
                        {
                            hits.Add(new WorkspaceTextSearchHit(
                                entry.VirtualPath,
                                source,
                                lineNum,
                                m.Index + 1,
                                TruncateLine(line),
                                m.Value));
                            if (hits.Count >= maxHitCount)
                            {
                                truncated = true;
                                break;
                            }
                        }
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        // Skip pathological line without failing whole search.
                    }
                }
                else
                {
                    int idx = line.IndexOf(normalizedQuery, comparison);
                    if (idx >= 0)
                    {
                        hits.Add(new WorkspaceTextSearchHit(
                            entry.VirtualPath,
                            source,
                            lineNum,
                            idx + 1,
                            TruncateLine(line),
                            line.Substring(idx, normalizedQuery.Length)));
                        if (hits.Count >= maxHitCount)
                        {
                            truncated = true;
                            break;
                        }
                    }
                }
            }

            if (cancelled || truncated)
            {
                break;
            }
        }

        return new WorkspaceSearchReport(
            normalizedQuery,
            useRegex,
            caseSensitive,
            scanned,
            truncated,
            cancelled,
            hits);
    }

    private static bool IsLikelyBinaryPayload(byte[] bytes)
    {
        // UTF-16LE / UTF-16BE BOM is text, not binary.
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
        {
            return false;
        }

        // Heuristic: UTF-16LE without BOM has NULs strictly on odd bytes with ASCII on even bytes.
        int sampleLen = Math.Min(bytes.Length, 512);
        int oddNuls = 0;
        int evenNuls = 0;
        for (int i = 0; i < sampleLen; i++)
        {
            if (bytes[i] == 0)
            {
                if ((i & 1) == 1) oddNuls++;
                else evenNuls++;
            }
        }

        if (oddNuls > 0 && evenNuls == 0 && sampleLen >= 4)
        {
            return false;
        }

        return (oddNuls + evenNuls) > 0;
    }

    private static string TruncateLine(string line)
    {
        string trimmed = line.Trim();
        return trimmed.Length <= 240 ? trimmed : trimmed[..240] + "…";
    }
}
