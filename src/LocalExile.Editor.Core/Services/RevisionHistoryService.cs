using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.Core.Services;

public sealed record RevisionEntry(
    string Id,
    DateTimeOffset TimestampUtc,
    string Label,
    long ByteLength)
{
    public string DisplayText =>
        $"{TimestampUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {Label} · {FormatByteSize(ByteLength)}";

    public static string FormatByteSize(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024 * 1024)
        {
            return $"{(bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture)} KB";
        }

        return $"{(bytes / (1024.0 * 1024.0)).ToString("0.00", CultureInfo.InvariantCulture)} MB";
    }
}

public sealed record ResetToStockResult(
    string VirtualPath,
    bool ResetPerformed,
    bool HadWorkspaceOverride,
    bool StockExists,
    string? PreResetRevisionId,
    byte[]? StockBytes,
    string Message);

public sealed record RestoreRevisionResult(
    string VirtualPath,
    string RestoredRevisionId,
    string? PreRestoreRevisionId,
    byte[] RestoredBytes,
    string Message);

/// <summary>
/// Persistent, workspace-scoped revision history stored under
/// <c>&lt;workspace&gt;/.le-editor-history/&lt;sanitized-path-hash&gt;/</c>.
/// Keeps up to <see cref="MaxRevisionsPerPath"/> timestamped snapshots per virtual path
/// across Editor restarts and supports safe reset back to stock <c>Bundles2</c>.
/// </summary>
public sealed class RevisionHistoryService
{
    public const int DefaultMaxRevisionsPerPath = 50;

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private sealed class ManifestDocument
    {
        public string VirtualPath { get; set; } = string.Empty;
        public List<ManifestEntry> Revisions { get; set; } = [];
    }

    private sealed class ManifestEntry
    {
        public string Id { get; set; } = string.Empty;
        public DateTimeOffset TimestampUtc { get; set; }
        public string Label { get; set; } = string.Empty;
        public long ByteLength { get; set; }
        public string FileName { get; set; } = string.Empty;
    }

    private readonly EditorWorkspace _workspace;
    private readonly object _gate = new();

    public int MaxRevisionsPerPath { get; }
    public string HistoryRoot { get; }

    public RevisionHistoryService(EditorWorkspace workspace, int maxRevisionsPerPath = DefaultMaxRevisionsPerPath)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        MaxRevisionsPerPath = Math.Max(1, maxRevisionsPerPath);
        HistoryRoot = Path.Combine(_workspace.WorkspaceRoot, EditorWorkspace.HistoryDirectoryName);
    }

    public RevisionEntry RecordSnapshot(string virtualPath, ReadOnlySpan<byte> bytes, string label)
    {
        _workspace.EnsureWritesAllowed();
        string canonical = _workspace.NormalizeVirtualPath(virtualPath);
        if (bytes.Length > EditorWorkspace.MaxReadBytes)
        {
            throw new EditorException(
                EditorErrorCodes.InvalidArgument,
                $"Snapshot for '{canonical}' ({bytes.Length} bytes) exceeds maximum size of {EditorWorkspace.MaxReadBytes} bytes.");
        }

        string cleanLabel = string.IsNullOrWhiteSpace(label) ? "Snapshot" : label.Trim();
        byte[] payload = bytes.ToArray();

        lock (_gate)
        {
            string assetDir = GetAssetHistoryDirectory(canonical);
            Directory.CreateDirectory(assetDir);

            ManifestDocument manifest = LoadManifestLocked(assetDir, canonical);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            string id = AllocateUniqueRevisionId(now, manifest.Revisions, assetDir);
            string fileName = $"{id}.bin";
            string dataPath = Path.Combine(assetDir, fileName);

            WriteFileAtomic(dataPath, payload);

            manifest.VirtualPath = canonical;
            manifest.Revisions.Add(new ManifestEntry
            {
                Id = id,
                TimestampUtc = now,
                Label = cleanLabel,
                ByteLength = payload.LongLength,
                FileName = fileName,
            });

            var prunedFiles = new List<string>();
            while (manifest.Revisions.Count > MaxRevisionsPerPath)
            {
                ManifestEntry oldest = manifest.Revisions[0];
                manifest.Revisions.RemoveAt(0);
                if (!string.IsNullOrWhiteSpace(oldest.FileName))
                {
                    prunedFiles.Add(Path.Combine(assetDir, oldest.FileName));
                }
            }

            SaveManifestLocked(assetDir, manifest);

            foreach (string oldFile in prunedFiles)
            {
                TryDeleteFile(oldFile);
            }

            return new RevisionEntry(id, now, cleanLabel, payload.LongLength);
        }
    }

    public IReadOnlyList<RevisionEntry> ListRevisions(string virtualPath)
    {
        string canonical = _workspace.NormalizeVirtualPath(virtualPath);

        lock (_gate)
        {
            string assetDir = GetAssetHistoryDirectory(canonical);
            if (!Directory.Exists(assetDir))
            {
                return [];
            }

            ManifestDocument manifest = LoadManifestLocked(assetDir, canonical);
            var list = new List<RevisionEntry>(manifest.Revisions.Count);
            // Stored oldest -> newest in manifest; return newest first.
            for (int i = manifest.Revisions.Count - 1; i >= 0; i--)
            {
                ManifestEntry item = manifest.Revisions[i];
                if (string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.FileName))
                {
                    continue;
                }

                string dataPath = Path.Combine(assetDir, item.FileName);
                if (!File.Exists(dataPath))
                {
                    continue;
                }

                list.Add(new RevisionEntry(item.Id, item.TimestampUtc, item.Label, item.ByteLength));
            }

            return list;
        }
    }

    public byte[] ReadRevision(string virtualPath, string revisionId)
    {
        string canonical = _workspace.NormalizeVirtualPath(virtualPath);
        if (string.IsNullOrWhiteSpace(revisionId)
            || revisionId.Contains('/')
            || revisionId.Contains('\\')
            || revisionId.Contains("..", StringComparison.Ordinal)
            || revisionId.Any(char.IsControl))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"Invalid revision ID: '{revisionId}'.");
        }

        string trimmedId = revisionId.Trim();
        lock (_gate)
        {
            string assetDir = GetAssetHistoryDirectory(canonical);
            if (!Directory.Exists(assetDir))
            {
                throw new EditorException(EditorErrorCodes.NotFound, $"No revision history found for '{canonical}'.");
            }

            ManifestDocument manifest = LoadManifestLocked(assetDir, canonical);
            ManifestEntry? entry = manifest.Revisions.FirstOrDefault(
                e => string.Equals(e.Id, trimmedId, StringComparison.OrdinalIgnoreCase));
            if (entry is null || string.IsNullOrWhiteSpace(entry.FileName))
            {
                throw new EditorException(EditorErrorCodes.NotFound, $"Revision '{trimmedId}' not found for '{canonical}'.");
            }

            string dataPath = Path.Combine(assetDir, Path.GetFileName(entry.FileName));
            if (!File.Exists(dataPath))
            {
                throw new EditorException(EditorErrorCodes.NotFound, $"Revision payload missing for '{trimmedId}' ('{canonical}').");
            }

            return File.ReadAllBytes(dataPath);
        }
    }

    public bool CanResetToStock(string virtualPath)
    {
        if (!_workspace.AllowWrites || string.IsNullOrWhiteSpace(virtualPath))
        {
            return false;
        }

        try
        {
            string canonical = _workspace.NormalizeVirtualPath(virtualPath);
            return _workspace.WorkspaceFileExists(canonical) && _workspace.StockFileExists(canonical);
        }
        catch (EditorException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reverts <paramref name="virtualPath"/> back to its stock <c>Bundles2</c> version by recording
    /// a <c>"Before reset to stock"</c> snapshot and removing the workspace overlay file.
    /// Never deletes a workspace-only file without stock unless <paramref name="allowDeleteWorkspaceOnly"/> is true.
    /// </summary>
    public ResetToStockResult ResetToStockDefault(string virtualPath, bool allowDeleteWorkspaceOnly = false)
    {
        _workspace.EnsureWritesAllowed();
        string canonical = _workspace.NormalizeVirtualPath(virtualPath);
        bool hasStock = _workspace.TryReadStockBytes(canonical, out byte[] stockBytes);
        bool hasOverride = _workspace.WorkspaceFileExists(canonical);

        if (!hasStock && !allowDeleteWorkspaceOnly)
        {
            return new ResetToStockResult(
                canonical,
                ResetPerformed: false,
                HadWorkspaceOverride: hasOverride,
                StockExists: false,
                PreResetRevisionId: null,
                StockBytes: null,
                Message: $"Cannot reset '{canonical}' to stock default: no stock file exists in Bundles2 (workspace-only file).");
        }

        if (!hasOverride)
        {
            return new ResetToStockResult(
                canonical,
                ResetPerformed: false,
                HadWorkspaceOverride: false,
                StockExists: hasStock,
                PreResetRevisionId: null,
                StockBytes: hasStock ? stockBytes : null,
                Message: $"'{canonical}' is already at stock default (no workspace override).");
        }

        string fullPath = _workspace.ResolveWorkspaceFullPath(canonical);
        byte[] currentBytes = File.ReadAllBytes(fullPath);
        RevisionEntry backup = RecordSnapshot(canonical, currentBytes, "Before reset to stock");

        _workspace.DeleteAtomic(canonical);

        return new ResetToStockResult(
            canonical,
            ResetPerformed: true,
            HadWorkspaceOverride: true,
            StockExists: hasStock,
            PreResetRevisionId: backup.Id,
            StockBytes: hasStock ? stockBytes : null,
            Message: $"Reset '{canonical}' to stock default (saved backup '{backup.Id}' in History).");
    }

    /// <summary>
    /// Restores <paramref name="revisionId"/> into the workspace overlay, first recording
    /// a <c>"Before restore"</c> snapshot of the current workspace file (if any) so the restore itself is undoable.
    /// </summary>
    public RestoreRevisionResult RestoreRevision(string virtualPath, string revisionId)
    {
        _workspace.EnsureWritesAllowed();
        string canonical = _workspace.NormalizeVirtualPath(virtualPath);
        byte[] targetBytes = ReadRevision(canonical, revisionId);

        string? preRestoreId = null;
        if (_workspace.WorkspaceFileExists(canonical))
        {
            byte[] currentBytes = File.ReadAllBytes(_workspace.ResolveWorkspaceFullPath(canonical));
            RevisionEntry pre = RecordSnapshot(canonical, currentBytes, "Before restore");
            preRestoreId = pre.Id;
        }

        _workspace.WriteAtomic(canonical, targetBytes);

        return new RestoreRevisionResult(
            canonical,
            RestoredRevisionId: revisionId.Trim(),
            PreRestoreRevisionId: preRestoreId,
            RestoredBytes: targetBytes,
            Message: preRestoreId is not null
                ? $"Restored '{canonical}' to revision '{revisionId.Trim()}' (saved '{preRestoreId}' before restore)."
                : $"Restored '{canonical}' to revision '{revisionId.Trim()}'.");
    }

    internal void RecordAutomaticSave(string virtualPath, byte[]? beforeWorkspaceBytes, byte[] afterBytes, string? description)
    {
        if (!_workspace.AllowWrites)
        {
            return;
        }

        string canonical = _workspace.NormalizeVirtualPath(virtualPath);

        // If a workspace file existed before this save and differs from our latest recorded snapshot,
        // preserve it first as "Before save" so pre-existing/externally-edited workspace bytes are never lost.
        if (beforeWorkspaceBytes is not null
            && !beforeWorkspaceBytes.AsSpan().SequenceEqual(afterBytes)
            && !LatestRevisionMatchesBytes(canonical, beforeWorkspaceBytes))
        {
            RecordSnapshot(canonical, beforeWorkspaceBytes, "Before save");
        }

        string label = FormatSaveLabel(description);
        bool isExplicitSave = !string.IsNullOrWhiteSpace(description)
            && (description.Contains("save", StringComparison.OrdinalIgnoreCase)
                || description.Equals("asset_patch", StringComparison.OrdinalIgnoreCase));

        if (isExplicitSave || !LatestRevisionMatchesBytes(canonical, afterBytes))
        {
            RecordSnapshot(canonical, afterBytes, label);
        }
    }

    private bool LatestRevisionMatchesBytes(string canonical, ReadOnlySpan<byte> bytes)
    {
        lock (_gate)
        {
            string assetDir = GetAssetHistoryDirectory(canonical);
            if (!Directory.Exists(assetDir))
            {
                return false;
            }

            ManifestDocument manifest = LoadManifestLocked(assetDir, canonical);
            if (manifest.Revisions.Count == 0)
            {
                return false;
            }

            ManifestEntry latest = manifest.Revisions[^1];
            if (latest.ByteLength != bytes.Length || string.IsNullOrWhiteSpace(latest.FileName))
            {
                return false;
            }

            string dataPath = Path.Combine(assetDir, Path.GetFileName(latest.FileName));
            if (!File.Exists(dataPath))
            {
                return false;
            }

            byte[] latestBytes = File.ReadAllBytes(dataPath);
            return latestBytes.AsSpan().SequenceEqual(bytes);
        }
    }

    private static string FormatSaveLabel(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return "Saved";
        }

        string trimmed = description.Trim();
        if (trimmed.Equals("psg_save_workspace", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("psg_save", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("asset_patch", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("staged_edit", StringComparison.OrdinalIgnoreCase))
        {
            return "Saved";
        }

        return trimmed.Length > 48 ? trimmed[..48] : trimmed;
    }

    private string GetAssetHistoryDirectory(string canonicalVirtualPath)
    {
        string lower = canonicalVirtualPath.ToLowerInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(lower));
        string shortHash = Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();

        var sb = new StringBuilder(Math.Min(lower.Length, 64));
        foreach (char ch in lower)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_')
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('_');
            }

            if (sb.Length >= 64)
            {
                break;
            }
        }

        string prefix = sb.ToString().Trim('.', '_', ' ');
        if (string.IsNullOrEmpty(prefix))
        {
            prefix = "asset";
        }

        return Path.Combine(HistoryRoot, $"{prefix}-{shortHash}");
    }

    private static ManifestDocument LoadManifestLocked(string assetDir, string canonical)
    {
        string manifestPath = Path.Combine(assetDir, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            return new ManifestDocument { VirtualPath = canonical };
        }

        try
        {
            string json = File.ReadAllText(manifestPath, Encoding.UTF8);
            ManifestDocument? parsed = JsonSerializer.Deserialize<ManifestDocument>(json, ManifestJsonOptions);
            if (parsed is not null)
            {
                parsed.Revisions ??= [];
                if (string.IsNullOrWhiteSpace(parsed.VirtualPath))
                {
                    parsed.VirtualPath = canonical;
                }

                return parsed;
            }
        }
        catch (JsonException)
        {
            // Corrupted manifest; start fresh rather than crashing the editor.
        }

        return new ManifestDocument { VirtualPath = canonical };
    }

    private const int MaxPersistedTransactions = 200;
    private const string TransactionsFileName = "transactions.json";

    private sealed class PersistedTransactionEntry
    {
        public string Id { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public DateTimeOffset TimestampUtc { get; set; }
        public List<string> MutatedPaths { get; set; } = [];
        public string DiffSummary { get; set; } = string.Empty;
    }

    private sealed class PersistedTransactionLedger
    {
        public List<PersistedTransactionEntry> Entries { get; set; } = [];
    }

    public void RecordTransactionMetadata(Transactions.TransactionSummary summary)
    {
        ReplaceTransactionMetadata([], summary);
    }

    public void ReplaceTransactionMetadata(IReadOnlyCollection<string> removedIds, Transactions.TransactionSummary replacement)
    {
        ArgumentNullException.ThrowIfNull(removedIds);
        ArgumentNullException.ThrowIfNull(replacement);
        if (!_workspace.AllowWrites)
        {
            return;
        }

        lock (_gate)
        {
            Directory.CreateDirectory(HistoryRoot);
            string ledgerPath = Path.Combine(HistoryRoot, TransactionsFileName);
            PersistedTransactionLedger ledger = LoadTransactionLedgerLocked(ledgerPath);
            var idsToRemove = new HashSet<string>(removedIds, StringComparer.OrdinalIgnoreCase)
            {
                replacement.Id,
            };
            ledger.Entries.RemoveAll(e => idsToRemove.Contains(e.Id));
            ledger.Entries.Add(new PersistedTransactionEntry
            {
                Id = replacement.Id,
                Description = replacement.Description,
                TimestampUtc = replacement.TimestampUtc,
                MutatedPaths = replacement.MutatedPaths.ToList(),
                DiffSummary = replacement.DiffSummary,
            });

            while (ledger.Entries.Count > MaxPersistedTransactions)
            {
                ledger.Entries.RemoveAt(0);
            }

            byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(ledger, ManifestJsonOptions);
            WriteFileAtomic(ledgerPath, jsonBytes);
        }
    }

    public IReadOnlyList<Transactions.TransactionSummary> ListPersistedTransactions(int limit = MaxPersistedTransactions)
    {
        int max = Math.Clamp(limit, 1, MaxPersistedTransactions);
        lock (_gate)
        {
            string ledgerPath = Path.Combine(HistoryRoot, TransactionsFileName);
            if (!File.Exists(ledgerPath))
            {
                return [];
            }

            PersistedTransactionLedger ledger = LoadTransactionLedgerLocked(ledgerPath);
            var list = new List<Transactions.TransactionSummary>(Math.Min(max, ledger.Entries.Count));
            for (int i = ledger.Entries.Count - 1; i >= 0 && list.Count < max; i--)
            {
                PersistedTransactionEntry e = ledger.Entries[i];
                list.Add(new Transactions.TransactionSummary(
                    e.Id,
                    e.Description,
                    e.TimestampUtc,
                    e.MutatedPaths,
                    e.DiffSummary));
            }

            return list;
        }
    }

    private static PersistedTransactionLedger LoadTransactionLedgerLocked(string ledgerPath)
    {
        if (!File.Exists(ledgerPath))
        {
            return new PersistedTransactionLedger();
        }

        try
        {
            string raw = File.ReadAllText(ledgerPath, Encoding.UTF8);
            PersistedTransactionLedger? loaded = JsonSerializer.Deserialize<PersistedTransactionLedger>(raw, ManifestJsonOptions);
            if (loaded is not null)
            {
                loaded.Entries ??= [];
                return loaded;
            }
        }
        catch
        {
            // Corrupted ledger fallback
        }

        return new PersistedTransactionLedger();
    }

    private static void SaveManifestLocked(string assetDir, ManifestDocument manifest)
    {
        string manifestPath = Path.Combine(assetDir, "manifest.json");
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestJsonOptions);
        WriteFileAtomic(manifestPath, jsonBytes);
    }

    private static string AllocateUniqueRevisionId(DateTimeOffset utcNow, List<ManifestEntry> existing, string assetDir)
    {
        string baseId = utcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        if (!IdExists(baseId, existing, assetDir))
        {
            return baseId;
        }

        for (int suffix = 1; suffix <= 9999; suffix++)
        {
            string candidate = $"{baseId}-{suffix:D2}";
            if (!IdExists(candidate, existing, assetDir))
            {
                return candidate;
            }
        }

        return $"{baseId}-{Guid.NewGuid():N}";
    }

    private static bool IdExists(string id, List<ManifestEntry> existing, string assetDir)
    {
        if (existing.Any(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return File.Exists(Path.Combine(assetDir, $"{id}.bin"));
    }

    private static void WriteFileAtomic(string destinationPath, byte[] bytes)
    {
        string? dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tmpPath = $"{destinationPath}.tmp.{Guid.NewGuid():N}";
        try
        {
            EditorWorkspace.WriteAndFlushFile(tmpPath, bytes);
            File.Move(tmpPath, destinationPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(tmpPath);
        }
    }

    private static void TryDeleteFile(string path)
    {
        if (File.Exists(path))
        {
            try { File.Delete(path); } catch { /* best-effort cleanup */ }
        }
    }
}
