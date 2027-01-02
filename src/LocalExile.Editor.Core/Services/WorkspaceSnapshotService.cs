using System.Globalization;
using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.Core.Services;

public sealed record WorkspaceSnapshotInfo(
    string Id,
    string Name,
    DateTimeOffset CreatedUtc,
    int FileCount,
    long TotalBytes,
    string? Description = null)
{
    public string DisplayText =>
        $"{Name} · {FileCount} file(s) · {CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} ({RevisionEntry.FormatByteSize(TotalBytes)})";
}

public sealed record SnapshotRestoreResult(
    string RestoredSnapshotId,
    string RestoredSnapshotName,
    string? PreRestoreSnapshotId,
    int FilesRestored,
    int FilesRemoved,
    string Message);

public sealed record ResetAllToStockResult(
    int FilesReset,
    string? PreResetSnapshotId,
    int ServerRowsRestored,
    string Message);

public sealed record WorkspaceFileChangeSummary(
    string VirtualPath,
    string FileName,
    string ChangeKind,
    string SummaryLine,
    IReadOnlyList<string> Bullets,
    bool CanRevertToStock)
{
    public ReloadImpactClassification ReloadImpact => ReloadImpactClassifier.Classify(VirtualPath);
}

public sealed record WorkspaceChangesReport(
    int TotalModifiedFiles,
    IReadOnlyList<WorkspaceFileChangeSummary> Files);

/// <summary>
/// Manages named workspace snapshots under <c>&lt;workspace&gt;/.le-editor-snapshots/&lt;safe-name&gt;/</c>
/// (excluded from workspace VFS &amp; preflight), one-click Reset All to Stock with automatic safety backup,
/// and human-readable "What Changed?" workspace diffs against stock <c>Bundles2</c>.
/// </summary>
public sealed class WorkspaceSnapshotService
{
    private const int MaxDiffBulletsPerFile = 25;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private sealed class SnapshotManifest
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string? Description { get; set; }
        public DateTimeOffset CreatedUtc { get; set; }
        public int FileCount { get; set; }
        public long TotalBytes { get; set; }
        public List<string> Files { get; set; } = [];
    }

    private readonly EditorWorkspace _workspace;
    private readonly object _gate = new();

    public string SnapshotsRoot { get; }

    public WorkspaceSnapshotService(EditorWorkspace workspace)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        SnapshotsRoot = Path.Combine(_workspace.WorkspaceRoot, EditorWorkspace.SnapshotsDirectoryName);
    }

    /// <summary>
    /// Captures all current workspace override files into a named snapshot under <c>.le-editor-snapshots/</c>.
    /// </summary>
    public WorkspaceSnapshotInfo CreateSnapshot(string name, string? description = null)
    {
        _workspace.EnsureWritesAllowed();
        string cleanName = InputSanitizer.EnsureRequiredId(name, nameof(name));
        if (description is not null)
        {
            InputSanitizer.EnsureValidTextValue(description, nameof(description));
        }

        lock (_gate)
        {
            if (HasSnapshotNameLocked(cleanName))
            {
                throw new EditorException(
                    EditorErrorCodes.Conflict,
                    $"A workspace snapshot named '{cleanName}' already exists. Choose a unique name or delete the existing snapshot first.");
            }

            Directory.CreateDirectory(SnapshotsRoot);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            string id = AllocateSafeDirectoryId(cleanName, now);
            string snapDir = ResolveSnapshotDirLocked(id);
            string filesDir = Path.Combine(snapDir, "files");
            Directory.CreateDirectory(filesDir);

            IReadOnlyList<WorkspaceFileEntry> overrides = _workspace.ListFiles(limit: 5000, includeStock: false);
            var capturedPaths = new List<string>(overrides.Count);
            long totalBytes = 0;

            foreach (WorkspaceFileEntry entry in overrides)
            {
                string srcFull = _workspace.ResolveWorkspaceFullPath(entry.VirtualPath);
                if (!File.Exists(srcFull))
                {
                    continue;
                }

                byte[] bytes = File.ReadAllBytes(srcFull);
                string dstFull = Path.Combine(filesDir, entry.VirtualPath.Replace('/', Path.DirectorySeparatorChar));
                WriteFileAtomic(dstFull, bytes);
                capturedPaths.Add(entry.VirtualPath);
                totalBytes += bytes.LongLength;
            }

            var manifest = new SnapshotManifest
            {
                Id = id,
                Name = cleanName,
                Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
                CreatedUtc = now,
                FileCount = capturedPaths.Count,
                TotalBytes = totalBytes,
                Files = capturedPaths,
            };

            string manifestPath = Path.Combine(snapDir, "manifest.json");
            WriteFileAtomic(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions));

            return new WorkspaceSnapshotInfo(
                manifest.Id,
                manifest.Name,
                manifest.CreatedUtc,
                manifest.FileCount,
                manifest.TotalBytes,
                manifest.Description);
        }
    }

    public IReadOnlyList<WorkspaceSnapshotInfo> ListSnapshots()
    {
        lock (_gate)
        {
            if (!Directory.Exists(SnapshotsRoot))
            {
                return [];
            }

            var results = new List<WorkspaceSnapshotInfo>();
            foreach (string dir in Directory.EnumerateDirectories(SnapshotsRoot))
            {
                SnapshotManifest? manifest = TryLoadManifestLocked(dir);
                if (manifest is null || string.IsNullOrWhiteSpace(manifest.Id))
                {
                    continue;
                }

                results.Add(new WorkspaceSnapshotInfo(
                    manifest.Id,
                    manifest.Name,
                    manifest.CreatedUtc,
                    manifest.FileCount,
                    manifest.TotalBytes,
                    manifest.Description));
            }

            return results
                .OrderByDescending(static s => s.CreatedUtc)
                .ThenBy(static s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>
    /// Restores a named snapshot into the workspace, automatically snapshotting the current state first
    /// so no work is ever lost.
    /// </summary>
    public SnapshotRestoreResult RestoreSnapshot(string snapshotIdOrName)
    {
        _workspace.EnsureWritesAllowed();
        string key = InputSanitizer.EnsureRequiredId(snapshotIdOrName, nameof(snapshotIdOrName));

        lock (_gate)
        {
            (string snapDir, SnapshotManifest manifest) = FindSnapshotLocked(key);

            // Safety auto-snapshot of current workspace overrides before mutating anything.
            string? preRestoreId = null;
            IReadOnlyList<WorkspaceFileEntry> currentOverrides = _workspace.ListFiles(limit: 5000, includeStock: false);
            if (currentOverrides.Count > 0)
            {
                WorkspaceSnapshotInfo auto = CreateSnapshot(
                    $"Auto-backup before restore ({manifest.Name})",
                    "Automatic pre-restore safety snapshot");
                preRestoreId = auto.Id;
            }

            string filesDir = Path.Combine(snapDir, "files");
            var targetPaths = new HashSet<string>(manifest.Files, StringComparer.OrdinalIgnoreCase);

            // Remove current overrides not present in the snapshot.
            int removed = 0;
            foreach (WorkspaceFileEntry entry in currentOverrides)
            {
                if (!targetPaths.Contains(entry.VirtualPath))
                {
                    _workspace.DeleteAtomic(entry.VirtualPath);
                    removed++;
                }
            }

            // Restore every file captured in the snapshot via atomic workspace writes.
            int restored = 0;
            foreach (string relPath in manifest.Files)
            {
                string srcFull = Path.Combine(filesDir, relPath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(srcFull))
                {
                    continue;
                }

                byte[] payload = File.ReadAllBytes(srcFull);
                _workspace.WriteAtomic(relPath, payload);
                restored++;
            }

            string msg = preRestoreId is not null
                ? $"Restored snapshot '{manifest.Name}' ({restored} restored, {removed} removed; safety backup '{preRestoreId}' created)."
                : $"Restored snapshot '{manifest.Name}' ({restored} restored, {removed} removed).";

            return new SnapshotRestoreResult(
                manifest.Id,
                manifest.Name,
                preRestoreId,
                restored,
                removed,
                msg);
        }
    }

    public bool DeleteSnapshot(string snapshotIdOrName)
    {
        _workspace.EnsureWritesAllowed();
        string key = InputSanitizer.EnsureRequiredId(snapshotIdOrName, nameof(snapshotIdOrName));

        lock (_gate)
        {
            if (!TryFindSnapshotLocked(key, out string? snapDir, out _))
            {
                return false;
            }

            if (snapDir is not null && Directory.Exists(snapDir))
            {
                Directory.Delete(snapDir, recursive: true);
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Automatically snapshots all current workspace overrides, then deletes every workspace override file
    /// (and optionally restores server DB stock rows) to return the workspace to stock.
    /// </summary>
    public ResetAllToStockResult ResetAllToStock(ServerPassiveSyncService? serverPassiveSync = null)
    {
        _workspace.EnsureWritesAllowed();

        lock (_gate)
        {
            IReadOnlyList<WorkspaceFileEntry> overrides = _workspace.ListFiles(limit: 5000, includeStock: false);
            string? preResetId = null;

            if (overrides.Count > 0)
            {
                WorkspaceSnapshotInfo backup = CreateSnapshot(
                    "Auto-backup before Reset All to Stock",
                    "Automatic safety snapshot before full reset");
                preResetId = backup.Id;
            }

            int resetCount = 0;
            foreach (WorkspaceFileEntry entry in overrides)
            {
                _workspace.DeleteAtomic(entry.VirtualPath);
                resetCount++;
            }

            int serverRestored = 0;
            if (serverPassiveSync is { IsConfigured: true })
            {
                if (serverPassiveSync.HasPassiveRowBackups)
                {
                    ServerPassiveResetResult srv = serverPassiveSync.RestoreStockRows();
                    if (srv.Restored)
                    {
                        serverRestored += srv.RowsRestored;
                    }
                }

                if (serverPassiveSync.HasGraphBackups)
                {
                    ServerPassiveResetResult graphSrv = serverPassiveSync.RestoreStockGraphs();
                    if (graphSrv.Restored)
                    {
                        serverRestored += graphSrv.RowsRestored;
                    }
                }
            }

            string msg = resetCount == 0 && serverRestored == 0
                ? "Workspace is already at stock default (0 modified files)."
                : $"Reset {resetCount} workspace file(s) to stock" +
                  (serverRestored > 0 ? $" + restored {serverRestored} server DB row(s)" : string.Empty) +
                  (preResetId is not null ? $" (auto-backup '{preResetId}' saved)." : ".");

            return new ResetAllToStockResult(resetCount, preResetId, serverRestored, msg);
        }
    }

    /// <summary>
    /// Compares every modified workspace file against stock <c>Bundles2</c> and produces plain-English
    /// change summaries for <c>.datc64</c>, <c>.psg</c>, text, and binary files.
    /// </summary>
    public WorkspaceChangesReport BuildChangesSummary()
    {
        IReadOnlyList<WorkspaceFileEntry> overrides = _workspace.ListFiles(limit: 5000, includeStock: false);
        var summaries = new List<WorkspaceFileChangeSummary>(overrides.Count);

        foreach (WorkspaceFileEntry entry in overrides.OrderBy(static e => e.VirtualPath, StringComparer.OrdinalIgnoreCase))
        {
            summaries.Add(DescribeFileChange(entry));
        }

        return new WorkspaceChangesReport(summaries.Count, summaries);
    }

    private WorkspaceFileChangeSummary DescribeFileChange(WorkspaceFileEntry entry)
    {
        string path = entry.VirtualPath;
        string fileName = entry.DisplayFileName;
        bool hasStock = _workspace.TryReadStockBytes(path, out byte[] stockBytes);
        byte[] wsBytes = ReadFileBytesShared(_workspace.ResolveWorkspaceFullPath(path));

        if (!hasStock)
        {
            return new WorkspaceFileChangeSummary(
                path,
                fileName,
                ChangeKind: "Added",
                SummaryLine: $"New workspace file ({RevisionEntry.FormatByteSize(wsBytes.LongLength)})",
                Bullets: [$"Added '{path}' ({RevisionEntry.FormatByteSize(wsBytes.LongLength)})"],
                CanRevertToStock: false);
        }

        if (stockBytes.AsSpan().SequenceEqual(wsBytes))
        {
            return new WorkspaceFileChangeSummary(
                path,
                fileName,
                ChangeKind: "Unchanged",
                SummaryLine: "Identical to stock",
                Bullets: ["File contents match stock byte-for-byte."],
                CanRevertToStock: true);
        }

        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".datc64" or ".datcl64")
        {
            return DescribeDatChange(path, fileName, stockBytes, wsBytes, isUtf32: ext == ".datcl64");
        }

        if (ext == ".psg")
        {
            return DescribePsgChange(path, fileName, stockBytes, wsBytes);
        }

        if (ext is ".txt" or ".json" or ".ao" or ".aoc" or ".ot" or ".otc" or ".it" or ".itc"
            or ".ui" or ".env" or ".fxgraph" or ".ffx" or ".mat" or ".geal" or ".dgr" or ".tgr" or ".tsi" or ".arm")
        {
            return DescribeTextChange(path, fileName, stockBytes, wsBytes);
        }

        string binSummary = $"Binary modified ({RevisionEntry.FormatByteSize(stockBytes.LongLength)} -> {RevisionEntry.FormatByteSize(wsBytes.LongLength)})";
        return new WorkspaceFileChangeSummary(
            path,
            fileName,
            ChangeKind: "Modified",
            SummaryLine: binSummary,
            Bullets: [binSummary],
            CanRevertToStock: true);
    }

    private static WorkspaceFileChangeSummary DescribeDatChange(
        string path,
        string fileName,
        byte[] stockBytes,
        byte[] wsBytes,
        bool isUtf32)
    {
        try
        {
            Dat64Table stock = Dat64Table.Parse(stockBytes, utf32Strings: isUtf32);
            Dat64Table current = Dat64Table.Parse(wsBytes, utf32Strings: isUtf32);
            string tableName = Path.GetFileNameWithoutExtension(fileName);

            Dat64SchemaRegistry.LoadDefault329().Tables.TryGetValue(tableName, out Dat64TableSchema? schema);
            bool schemaOk = schema is not null
                && (stock.RowCount == 0 || schema.RowStride == stock.RowStride)
                && (current.RowCount == 0 || schema.RowStride == current.RowStride);

            var bullets = new List<string>();
            int totalChangeCount = 0;

            if (schemaOk && schema is not null)
            {
                schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol);
                schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol);

                int sharedRows = Math.Min(stock.RowCount, current.RowCount);
                for (int r = 0; r < sharedRows; r++)
                {
                    ReadOnlySpan<byte> sRow = stock.GetRowSpan(r);
                    ReadOnlySpan<byte> cRow = current.GetRowSpan(r);
                    if (sRow.SequenceEqual(cRow) && !RowHasVariableColumn(schema))
                    {
                        continue;
                    }

                    string rowLabel = ResolveDatRowLabel(current, r, nameCol, idCol);
                    foreach (Dat64ColumnSchema col in schema.Columns)
                    {
                        string beforeVal = ReadCellDisplay(stock, r, col);
                        string afterVal = ReadCellDisplay(current, r, col);
                        if (!string.Equals(beforeVal, afterVal, StringComparison.Ordinal))
                        {
                            totalChangeCount++;
                            if (bullets.Count < MaxDiffBulletsPerFile)
                            {
                                bullets.Add($"{tableName}: {rowLabel} — {col.Name}: {beforeVal} -> {afterVal}");
                            }
                        }
                    }
                }

                if (current.RowCount > stock.RowCount)
                {
                    for (int r = stock.RowCount; r < current.RowCount; r++)
                    {
                        totalChangeCount++;
                        if (bullets.Count < MaxDiffBulletsPerFile)
                        {
                            string rowLabel = ResolveDatRowLabel(current, r, nameCol, idCol);
                            bullets.Add($"{tableName}: +Added row #{r} ({rowLabel})");
                        }
                    }
                }
                else if (current.RowCount < stock.RowCount)
                {
                    int removed = stock.RowCount - current.RowCount;
                    totalChangeCount += removed;
                    if (bullets.Count < MaxDiffBulletsPerFile)
                    {
                        bullets.Add($"{tableName}: -{removed} row(s) removed");
                    }
                }
            }
            else
            {
                int rowDelta = current.RowCount - stock.RowCount;
                string deltaText = rowDelta == 0
                    ? $"{current.RowCount} rows (modified)"
                    : $"{stock.RowCount} -> {current.RowCount} rows ({(rowDelta > 0 ? "+" : "")}{rowDelta})";
                bullets.Add($"{tableName}: {deltaText}");
                totalChangeCount = 1;
            }

            if (totalChangeCount > bullets.Count)
            {
                bullets.Add($"… and {totalChangeCount - bullets.Count} more change(s).");
            }

            if (bullets.Count == 0)
            {
                bullets.Add($"{tableName}: binary layout updated ({RevisionEntry.FormatByteSize(wsBytes.LongLength)})");
            }

            string summaryLine = totalChangeCount > 0
                ? $"{totalChangeCount} change(s) in {tableName}"
                : $"{tableName} modified";

            return new WorkspaceFileChangeSummary(
                path,
                fileName,
                ChangeKind: "Modified",
                SummaryLine: summaryLine,
                Bullets: bullets,
                CanRevertToStock: true);
        }
        catch
        {
            string fallback = $"DAT modified ({RevisionEntry.FormatByteSize(stockBytes.LongLength)} -> {RevisionEntry.FormatByteSize(wsBytes.LongLength)})";
            return new WorkspaceFileChangeSummary(path, fileName, "Modified", fallback, [fallback], CanRevertToStock: true);
        }
    }

    private static WorkspaceFileChangeSummary DescribePsgChange(
        string path,
        string fileName,
        byte[] stockBytes,
        byte[] wsBytes)
    {
        try
        {
            PassiveSkillGraphDocument stock = PassiveSkillGraphCodec.Instance.Parse(stockBytes, path);
            PassiveSkillGraphDocument current = PassiveSkillGraphCodec.Instance.Parse(wsBytes, path);

            var stockNodes = stock.Groups.SelectMany(static g => g.Nodes).ToDictionary(static n => n.Id);
            var currentNodes = current.Groups.SelectMany(static g => g.Nodes).ToDictionary(static n => n.Id);

            int addedNodes = currentNodes.Keys.Count(id => !stockNodes.ContainsKey(id));
            int removedNodes = stockNodes.Keys.Count(id => !currentNodes.ContainsKey(id));

            var stockEdges = CollectUndirectedEdges(stock);
            var currentEdges = CollectUndirectedEdges(current);
            int addedEdges = currentEdges.Count(e => !stockEdges.Contains(e));
            int removedEdges = stockEdges.Count(e => !currentEdges.Contains(e));

            int groupDelta = current.Groups.Count - stock.Groups.Count;
            int movedGroups = 0;
            int sharedGroups = Math.Min(stock.Groups.Count, current.Groups.Count);
            for (int i = 0; i < sharedGroups; i++)
            {
                if (Math.Abs(stock.Groups[i].X - current.Groups[i].X) > 0.01f
                    || Math.Abs(stock.Groups[i].Y - current.Groups[i].Y) > 0.01f)
                {
                    movedGroups++;
                }
            }

            var parts = new List<string>();
            if (addedNodes > 0) parts.Add($"+{addedNodes} node{(addedNodes == 1 ? "" : "s")}");
            if (removedNodes > 0) parts.Add($"-{removedNodes} node{(removedNodes == 1 ? "" : "s")}");
            if (addedEdges > 0) parts.Add($"+{addedEdges} edge{(addedEdges == 1 ? "" : "s")}");
            if (removedEdges > 0) parts.Add($"-{removedEdges} edge{(removedEdges == 1 ? "" : "s")}");
            if (groupDelta > 0) parts.Add($"+{groupDelta} group{(groupDelta == 1 ? "" : "s")}");
            if (groupDelta < 0) parts.Add($"{groupDelta} group{(groupDelta == -1 ? "" : "s")}");
            if (movedGroups > 0) parts.Add($"{movedGroups} moved group{(movedGroups == 1 ? "" : "s")}");

            string summary = parts.Count > 0 ? string.Join(", ", parts) : "Passive graph metadata modified";
            var bullets = new List<string> { summary };

            foreach (uint newId in currentNodes.Keys.Where(id => !stockNodes.ContainsKey(id)).Take(10))
            {
                bullets.Add($"+Node #{newId}");
            }

            foreach (uint delId in stockNodes.Keys.Where(id => !currentNodes.ContainsKey(id)).Take(10))
            {
                bullets.Add($"-Node #{delId}");
            }

            return new WorkspaceFileChangeSummary(path, fileName, "Modified", summary, bullets, CanRevertToStock: true);
        }
        catch
        {
            string fallback = $"PSG modified ({RevisionEntry.FormatByteSize(stockBytes.LongLength)} -> {RevisionEntry.FormatByteSize(wsBytes.LongLength)})";
            return new WorkspaceFileChangeSummary(path, fileName, "Modified", fallback, [fallback], CanRevertToStock: true);
        }
    }

    private static WorkspaceFileChangeSummary DescribeTextChange(
        string path,
        string fileName,
        byte[] stockBytes,
        byte[] wsBytes)
    {
        string before = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(stockBytes));
        string after = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(wsBytes));
        string[] beforeLines = before.Split('\n');
        string[] afterLines = after.Split('\n');

        int shared = Math.Min(beforeLines.Length, afterLines.Length);
        int modifiedLines = 0;
        var bullets = new List<string>();
        for (int i = 0; i < shared; i++)
        {
            if (!string.Equals(beforeLines[i], afterLines[i], StringComparison.Ordinal))
            {
                modifiedLines++;
                if (bullets.Count < 10)
                {
                    bullets.Add($"Line {i + 1}: {Truncate(beforeLines[i].Trim(), 45)} -> {Truncate(afterLines[i].Trim(), 45)}");
                }
            }
        }

        int lineDelta = afterLines.Length - beforeLines.Length;
        if (lineDelta > 0)
        {
            bullets.Add($"+{lineDelta} line(s) added");
        }
        else if (lineDelta < 0)
        {
            bullets.Add($"{lineDelta} line(s) removed");
        }

        string summary = $"{modifiedLines} changed line(s), {(lineDelta >= 0 ? "+" : "")}{lineDelta} line delta";
        return new WorkspaceFileChangeSummary(path, fileName, "Modified", summary, bullets, CanRevertToStock: true);
    }

    private static HashSet<(uint A, uint B)> CollectUndirectedEdges(PassiveSkillGraphDocument doc)
    {
        var edges = new HashSet<(uint, uint)>();
        foreach (PassiveSkillGraphGroup g in doc.Groups)
        {
            foreach (PassiveSkillGraphNode n in g.Nodes)
            {
                foreach (uint target in n.Connections)
                {
                    uint a = Math.Min(n.Id, target);
                    uint b = Math.Max(n.Id, target);
                    edges.Add((a, b));
                }
            }
        }

        return edges;
    }

    private static bool RowHasVariableColumn(Dat64TableSchema schema)
        => schema.Columns.Any(static c => c.Type == Dat64ColumnType.String || c.IsArray);

    private static string ResolveDatRowLabel(
        Dat64Table table,
        int rowIndex,
        Dat64ColumnSchema? nameCol,
        Dat64ColumnSchema? idCol)
    {
        string? name = nameCol is not null ? table.ReadString(rowIndex, nameCol.Offset) : null;
        if (!string.IsNullOrWhiteSpace(name))
        {
            return $"'{name}'";
        }

        string? id = idCol is not null ? table.ReadString(rowIndex, idCol.Offset) : null;
        if (!string.IsNullOrWhiteSpace(id))
        {
            return $"'{id}'";
        }

        return $"row #{rowIndex}";
    }

    private static string ReadCellDisplay(Dat64Table table, int rowIndex, Dat64ColumnSchema col)
    {
        try
        {
            if (col.IsArray)
            {
                if (col.Type is Dat64ColumnType.Row or Dat64ColumnType.ForeignRow)
                {
                    ulong[] arr = table.ReadForeignRowArray(rowIndex, col.Offset);
                    return $"[{string.Join(",", arr)}]";
                }

                return $"[{col.Type}[]]";
            }

            return col.Type switch
            {
                Dat64ColumnType.Bool => table.ReadBool(rowIndex, col.Offset).ToString(),
                Dat64ColumnType.I8 => table.ReadSByte(rowIndex, col.Offset).ToString(CultureInfo.InvariantCulture),
                Dat64ColumnType.U8 => table.ReadByte(rowIndex, col.Offset).ToString(CultureInfo.InvariantCulture),
                Dat64ColumnType.I16 => table.ReadInt16(rowIndex, col.Offset).ToString(CultureInfo.InvariantCulture),
                Dat64ColumnType.U16 => table.ReadUInt16(rowIndex, col.Offset).ToString(CultureInfo.InvariantCulture),
                Dat64ColumnType.I32 => table.ReadInt32(rowIndex, col.Offset).ToString(CultureInfo.InvariantCulture),
                Dat64ColumnType.U32 => table.ReadUInt32(rowIndex, col.Offset).ToString(CultureInfo.InvariantCulture),
                Dat64ColumnType.I64 => table.ReadInt64(rowIndex, col.Offset).ToString(CultureInfo.InvariantCulture),
                Dat64ColumnType.U64 => table.ReadUInt64(rowIndex, col.Offset).ToString(CultureInfo.InvariantCulture),
                Dat64ColumnType.F32 => table.ReadSingle(rowIndex, col.Offset).ToString("G", CultureInfo.InvariantCulture),
                Dat64ColumnType.F64 => table.ReadDouble(rowIndex, col.Offset).ToString("G", CultureInfo.InvariantCulture),
                Dat64ColumnType.String => table.ReadString(rowIndex, col.Offset) ?? string.Empty,
                Dat64ColumnType.Row => table.ReadRow(rowIndex, col.Offset)?.ToString(CultureInfo.InvariantCulture) ?? "null",
                Dat64ColumnType.ForeignRow => table.ReadForeignRow(rowIndex, col.Offset)?.ToString(CultureInfo.InvariantCulture) ?? "null",
                Dat64ColumnType.EnumRow => table.ReadEnumRow(rowIndex, col.Offset)?.ToString(CultureInfo.InvariantCulture) ?? "null",
                _ => string.Empty,
            };
        }
        catch
        {
            return "?";
        }
    }

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";

    private string AllocateSafeDirectoryId(string name, DateTimeOffset utcNow)
    {
        var sb = new StringBuilder(Math.Min(name.Length, 40));
        foreach (char ch in name.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
            }
            else if (sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }

            if (sb.Length >= 40)
            {
                break;
            }
        }

        string slug = sb.ToString().Trim('-');
        if (string.IsNullOrEmpty(slug) || InputSanitizer.IsReservedWindowsDeviceName(slug))
        {
            slug = "snapshot";
        }

        string stamp = utcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        string candidate = $"{slug}-{stamp}";
        int suffix = 1;
        while (Directory.Exists(Path.Combine(SnapshotsRoot, candidate)))
        {
            candidate = $"{slug}-{stamp}-{suffix++:D2}";
        }

        return candidate;
    }

    private string ResolveSnapshotDirLocked(string safeId)
    {
        if (string.IsNullOrWhiteSpace(safeId)
            || safeId.Contains('/')
            || safeId.Contains('\\')
            || safeId.Contains("..", StringComparison.Ordinal)
            || InputSanitizer.IsReservedWindowsDeviceName(safeId))
        {
            throw new EditorException(EditorErrorCodes.PathOutsideWorkspace, $"Invalid snapshot directory ID '{safeId}'.");
        }

        string full = Path.GetFullPath(Path.Combine(SnapshotsRoot, safeId));
        string rootPrefix = SnapshotsRoot.EndsWith(Path.DirectorySeparatorChar)
            ? SnapshotsRoot
            : SnapshotsRoot + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootPrefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new EditorException(EditorErrorCodes.PathOutsideWorkspace, $"Snapshot path escapes snapshots directory: '{safeId}'.");
        }

        return full;
    }

    private bool HasSnapshotNameLocked(string name)
    {
        if (!Directory.Exists(SnapshotsRoot))
        {
            return false;
        }

        foreach (string candidateDir in Directory.EnumerateDirectories(SnapshotsRoot))
        {
            SnapshotManifest? m = TryLoadManifestLocked(candidateDir);
            if (m is not null && string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private (string Dir, SnapshotManifest Manifest) FindSnapshotLocked(string key)
    {
        if (TryFindSnapshotLocked(key, out string? dir, out SnapshotManifest? manifest) && dir is not null && manifest is not null)
        {
            return (dir, manifest);
        }

        throw new EditorException(EditorErrorCodes.NotFound, $"Workspace snapshot '{key}' not found.");
    }

    private bool TryFindSnapshotLocked(string key, out string? dir, out SnapshotManifest? manifest)
    {
        dir = null;
        manifest = null;

        if (!Directory.Exists(SnapshotsRoot))
        {
            return false;
        }

        foreach (string candidateDir in Directory.EnumerateDirectories(SnapshotsRoot))
        {
            SnapshotManifest? m = TryLoadManifestLocked(candidateDir);
            if (m is null)
            {
                continue;
            }

            if (string.Equals(m.Id, key, StringComparison.OrdinalIgnoreCase)
                || string.Equals(m.Name, key, StringComparison.OrdinalIgnoreCase))
            {
                dir = candidateDir;
                manifest = m;
                return true;
            }
        }

        return false;
    }

    private static SnapshotManifest? TryLoadManifestLocked(string snapDir)
    {
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        try
        {
            string json = File.ReadAllText(manifestPath, Encoding.UTF8);
            SnapshotManifest? parsed = JsonSerializer.Deserialize<SnapshotManifest>(json, JsonOptions);
            if (parsed is not null)
            {
                parsed.Files ??= [];
                return parsed;
            }
        }
        catch (JsonException)
        {
            // Ignore malformed manifest.
        }

        return null;
    }

    private static byte[] ReadFileBytesShared(string fullPath)
    {
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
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
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { /* best-effort cleanup */ }
            }
        }
    }
}
