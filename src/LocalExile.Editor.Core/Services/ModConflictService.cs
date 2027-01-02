using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.Core.Services;

public static class ModConflictSeverity
{
    public const string Conflict = "Conflict";
    public const string Drift = "Drift";
    public const string Clean = "Clean";
}

public sealed record ModConflictItem(
    string VirtualPath,
    string Severity,
    string Category,
    string Detail,
    IReadOnlyList<string> ConflictingRows);

public sealed record ModConflictReport(
    string? ComparedModPath,
    int ConflictCount,
    int DriftCount,
    int CleanCount,
    string Summary,
    IReadOnlyList<ModConflictItem> Items);

/// <summary>
/// Compares current workspace overrides against another mod folder and/or stock bundle assets
/// to detect overlapping overlay paths, conflicting <c>.datc64</c> row edits, and stale/drifted overrides.
/// </summary>
public sealed class ModConflictService
{
    private readonly EditorWorkspace _workspace;
    private readonly DatPatchExportService _datPatchExport;
    private readonly Dat64SchemaRegistry _schemaRegistry;

    public ModConflictService(
        EditorWorkspace workspace,
        DatPatchExportService datPatchExport,
        Dat64SchemaRegistry? schemaRegistry = null)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _datPatchExport = datPatchExport ?? throw new ArgumentNullException(nameof(datPatchExport));
        _schemaRegistry = schemaRegistry ?? Dat64SchemaRegistry.LoadDefault329();
    }

    public ModConflictReport Analyze(string? otherModFolder = null)
    {
        IReadOnlyList<WorkspaceFileEntry> overrides = _workspace
            .ListFiles(limit: 5000, includeStock: false)
            .Where(static f => !ModPackagerService.IsExcludedFromPackage(f.VirtualPath))
            .ToList();

        var items = new List<ModConflictItem>();

        // Load other mod overlay map & .datpatch.json tables if provided.
        Dictionary<string, string> otherOverlayFiles = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, HashSet<string>> otherPatchModifiedTargets = new(StringComparer.OrdinalIgnoreCase);
        string? normalizedOtherRoot = null;

        if (!string.IsNullOrWhiteSpace(otherModFolder))
        {
            if (!Directory.Exists(otherModFolder))
            {
                throw new EditorException(
                    EditorErrorCodes.NotFound,
                    $"Compared mod folder does not exist: '{otherModFolder}'.");
            }

            normalizedOtherRoot = Path.GetFullPath(otherModFolder);
            IndexOtherModFolder(normalizedOtherRoot, otherOverlayFiles, otherPatchModifiedTargets);
        }

        foreach (WorkspaceFileEntry entry in overrides)
        {
            string wsFull = _workspace.ResolveWorkspaceFullPath(entry.VirtualPath);
            if (!File.Exists(wsFull))
            {
                continue;
            }

            byte[] wsBytes = File.ReadAllBytes(wsFull);
            string ext = Path.GetExtension(entry.VirtualPath).ToLowerInvariant();
            bool hasItem = false;

            // 1. Check against other mod folder (overlay path overlap + .datc64 row-level conflict)
            if (normalizedOtherRoot is not null)
            {
                if (otherOverlayFiles.TryGetValue(entry.VirtualPath, out string? otherFullPath))
                {
                    byte[] otherBytes = File.ReadAllBytes(otherFullPath);
                    if (ext == ".datc64")
                    {
                        items.Add(CompareDatFiles(entry.VirtualPath, wsBytes, otherBytes));
                    }
                    else if (wsBytes.AsSpan().SequenceEqual(otherBytes))
                    {
                        items.Add(new ModConflictItem(
                            entry.VirtualPath,
                            ModConflictSeverity.Clean,
                            "Identical Overlap",
                            "Both workspace and compared mod override this path with identical bytes.",
                            []));
                    }
                    else
                    {
                        items.Add(new ModConflictItem(
                            entry.VirtualPath,
                            ModConflictSeverity.Conflict,
                            "Overlay Collision",
                            "Both workspace and compared mod modify this overlay path with different content.",
                            []));
                    }

                    hasItem = true;
                }
                else if (ext == ".datc64")
                {
                    string tableName = Path.GetFileNameWithoutExtension(entry.VirtualPath);
                    if (otherPatchModifiedTargets.TryGetValue(tableName, out HashSet<string>? otherRows))
                    {
                        DatPatchTableExportResult wsPatch = _datPatchExport.ExportTablePatch(entry.VirtualPath);
                        HashSet<string> wsRows = ExtractModifiedRowKeys(wsPatch);
                        List<string> overlap = wsRows.Where(otherRows.Contains).OrderBy(static s => s, StringComparer.OrdinalIgnoreCase).ToList();
                        if (overlap.Count > 0)
                        {
                            items.Add(new ModConflictItem(
                                entry.VirtualPath,
                                ModConflictSeverity.Conflict,
                                "DAT Row Conflict",
                                $"Overlapping edits to {overlap.Count} row(s) in {tableName} vs compared mod .datpatch.json.",
                                overlap));
                            hasItem = true;
                        }
                    }
                }
            }

            // 2. Check stock drift (redundant/identical override, stride drift, or stale .datpatch.json target)
            ModConflictItem? driftItem = CheckStockDrift(entry.VirtualPath, wsBytes, ext);
            if (driftItem is not null)
            {
                items.Add(driftItem);
                hasItem = true;
            }

            if (!hasItem)
            {
                items.Add(new ModConflictItem(
                    entry.VirtualPath,
                    ModConflictSeverity.Clean,
                    "Clean Override",
                    "No conflicts or stock drift detected.",
                    []));
            }
        }

        int conflicts = items.Count(static i => i.Severity == ModConflictSeverity.Conflict);
        int drifts = items.Count(static i => i.Severity == ModConflictSeverity.Drift);
        int cleans = items.Count(static i => i.Severity == ModConflictSeverity.Clean);

        string summary = $"{conflicts} Conflict(s) · {drifts} Drift(s) · {cleans} Clean ({overrides.Count} override file(s) checked)";
        return new ModConflictReport(normalizedOtherRoot, conflicts, drifts, cleans, summary, items);
    }

    private ModConflictItem CompareDatFiles(string virtualPath, byte[] wsBytes, byte[] otherBytes)
    {
        if (wsBytes.AsSpan().SequenceEqual(otherBytes))
        {
            return new ModConflictItem(
                virtualPath,
                ModConflictSeverity.Clean,
                "Identical DAT",
                "Both workspace and compared mod contain identical .datc64 bytes.",
                []);
        }

        if (_workspace.TryReadStockBytes(virtualPath, out byte[] stockBytes))
        {
            string stem = Path.GetFileNameWithoutExtension(virtualPath);
            _schemaRegistry.Tables.TryGetValue(stem, out Dat64TableSchema? schema);

            DatPatchTableExportResult wsDiff = _datPatchExport.DiffTables(virtualPath, stem, schema, stockBytes, wsBytes, "workspace");
            DatPatchTableExportResult otherDiff = _datPatchExport.DiffTables(virtualPath, stem, schema, stockBytes, otherBytes, "other");

            if (wsDiff.Document is not null && otherDiff.Document is not null)
            {
                HashSet<string> wsKeys = ExtractModifiedRowKeys(wsDiff);
                HashSet<string> otherKeys = ExtractModifiedRowKeys(otherDiff);
                List<string> overlap = wsKeys.Where(otherKeys.Contains).OrderBy(static s => s, StringComparer.OrdinalIgnoreCase).ToList();

                if (overlap.Count > 0)
                {
                    return new ModConflictItem(
                        virtualPath,
                        ModConflictSeverity.Conflict,
                        "DAT Row Conflict",
                        $"Both mods edit {overlap.Count} shared row(s) in {wsDiff.TableName}: {string.Join(", ", overlap.Take(5))}.",
                        overlap);
                }

                return new ModConflictItem(
                    virtualPath,
                    ModConflictSeverity.Clean,
                    "Mergeable DAT",
                    $"Both mods touch {wsDiff.TableName}, but on disjoint rows ({wsKeys.Count} vs {otherKeys.Count}) — safe to merge via .datpatch.json.",
                    []);
            }
        }

        return new ModConflictItem(
            virtualPath,
            ModConflictSeverity.Conflict,
            "DAT Binary Collision",
            "Both workspace and compared mod replace this .datc64 binary (unable to verify disjoint rows).",
            []);
    }

    private ModConflictItem? CheckStockDrift(string virtualPath, byte[] wsBytes, string ext)
    {
        if (virtualPath.EndsWith(".datpatch.json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                string json = System.Text.Encoding.UTF8.GetString(wsBytes);
                DatPatchDocument doc = DatPatchDocument.Parse(json);
                var missingTargets = new List<string>();

                foreach (KeyValuePair<string, DatTablePatch> kv in doc.Tables)
                {
                    string datPath = $"data/{kv.Key.ToLowerInvariant()}.datc64";
                    if (!_workspace.TryReadStockBytes(datPath, out byte[] stockDatBytes))
                    {
                        continue;
                    }

                    Dat64Table stockTable = Dat64Table.Parse(stockDatBytes, utf32Strings: false);
                    foreach (DatModifyEntry mod in kv.Value.Modify)
                    {
                        if (mod.RowIndex.HasValue && (mod.RowIndex.Value < 0 || mod.RowIndex.Value >= stockTable.RowCount))
                        {
                            missingTargets.Add($"{kv.Key}[{mod.RowIndex.Value}]");
                        }
                    }
                }

                if (missingTargets.Count > 0)
                {
                    return new ModConflictItem(
                        virtualPath,
                        ModConflictSeverity.Drift,
                        "Stale Patch Target",
                        $"Patch targets {missingTargets.Count} row(s) missing from current stock bundle.",
                        missingTargets);
                }
            }
            catch
            {
                // Syntax errors are reported by preflight.
            }

            return null;
        }

        if (!_workspace.TryReadStockBytes(virtualPath, out byte[] stockBytes))
        {
            return null;
        }

        if (wsBytes.AsSpan().SequenceEqual(stockBytes))
        {
            return new ModConflictItem(
                virtualPath,
                ModConflictSeverity.Drift,
                "Redundant Override",
                "Workspace file is byte-identical to stock bundle (stale/unnecessary override).",
                []);
        }

        if (ext == ".datc64")
        {
            try
            {
                Dat64Table wsTable = Dat64Table.Parse(wsBytes, utf32Strings: false);
                Dat64Table stockTable = Dat64Table.Parse(stockBytes, utf32Strings: false);
                if (wsTable.RowCount > 0 && stockTable.RowCount > 0 && wsTable.RowStride != stockTable.RowStride)
                {
                    return new ModConflictItem(
                        virtualPath,
                        ModConflictSeverity.Drift,
                        "DAT Schema Drift",
                        $"Row stride drifted from stock (workspace={wsTable.RowStride}B vs stock={stockTable.RowStride}B).",
                        []);
                }
            }
            catch
            {
                // Parse errors handled by preflight.
            }
        }

        return null;
    }

    private static void IndexOtherModFolder(
        string otherRoot,
        Dictionary<string, string> overlayFiles,
        Dictionary<string, HashSet<string>> patchModifiedTargets)
    {
        string clientOverlayRoot = Path.Combine(otherRoot, "client", "overlay");
        string clientRoot = Path.Combine(otherRoot, "client");
        bool hasClientOverlay = Directory.Exists(clientOverlayRoot);
        bool hasClientRoot = !hasClientOverlay && Directory.Exists(clientRoot);
        string overlayBase = hasClientOverlay
            ? clientOverlayRoot
            : hasClientRoot
                ? clientRoot
                : otherRoot;

        foreach (string file in Directory.EnumerateFiles(overlayBase, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(overlayBase, file).Replace('\\', '/');
            if (ModPackagerService.IsExcludedFromPackage(rel)
                || rel.Equals("mod.json", StringComparison.OrdinalIgnoreCase)
                || rel.StartsWith("client/patches/", StringComparison.OrdinalIgnoreCase)
                || (hasClientRoot && rel.StartsWith("patches/", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            overlayFiles[rel] = file;
        }

        foreach (string patchFile in Directory.EnumerateFiles(otherRoot, "*.datpatch.json", SearchOption.AllDirectories))
        {
            try
            {
                DatPatchDocument doc = DatPatchDocument.LoadFromFile(patchFile);
                foreach (KeyValuePair<string, DatTablePatch> kv in doc.Tables)
                {
                    if (!patchModifiedTargets.TryGetValue(kv.Key, out HashSet<string>? set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        patchModifiedTargets[kv.Key] = set;
                    }

                    foreach (DatModifyEntry mod in kv.Value.Modify)
                    {
                        string key = !string.IsNullOrWhiteSpace(mod.Id)
                            ? $"id:{mod.Id}"
                            : $"row:{mod.RowIndex}";
                        set.Add(key);
                    }

                    foreach (DatAppendEntry app in kv.Value.Append)
                    {
                        set.Add($"append:{app.Key}");
                    }
                }
            }
            catch
            {
                // Ignore invalid patch files in external mod folder.
            }
        }
    }

    private static HashSet<string> ExtractModifiedRowKeys(DatPatchTableExportResult result)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (result.Document is null || !result.Document.Tables.TryGetValue(result.TableName, out DatTablePatch? patch))
        {
            return keys;
        }

        foreach (DatModifyEntry mod in patch.Modify)
        {
            keys.Add(!string.IsNullOrWhiteSpace(mod.Id) ? $"id:{mod.Id}" : $"row:{mod.RowIndex}");
        }

        foreach (DatAppendEntry app in patch.Append)
        {
            keys.Add($"append:{app.Key}");
        }

        return keys;
    }
}
