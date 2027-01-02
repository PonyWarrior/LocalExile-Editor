using System.Globalization;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.Core.Services;

public enum UsageNavigationKind
{
    AssetDocument,
    DataTable,
    GraphNode,
    ItemCard,
}

public sealed record AssetUsageHit(
    string VirtualPath,
    string Source,
    string Location,
    string Snippet,
    UsageNavigationKind NavigationKind,
    string NavigationTarget);

public sealed record AssetUsageReport(
    string Query,
    int FilesScanned,
    bool Truncated,
    bool Cancelled,
    IReadOnlyList<AssetUsageHit> Hits);

/// <summary>
/// Bounded, cancellable cross-reference scanner that finds all usages of a stat ID,
/// passive skill ID/graph ID, base item ID, or asset path across workspace and stock
/// <c>.datc64</c> tables, <c>.psg</c> passive graphs, and text/JSON/metadata assets.
/// </summary>
public sealed class AssetReferenceIndexService
{
    private const int DefaultMaxResults = 200;
    private const int MaxFilesToScan = 1500;
    private const long MaxTextFileBytes = 2L * 1024 * 1024;
    private const int MaxDatRowsPerTable = 25000;

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".json", ".ot", ".otc", ".ao", ".aoc", ".act", ".it", ".itc",
        ".ui", ".env", ".mat", ".fxgraph", ".ffx", ".geal", ".dgr", ".tgr", ".hlsl", ".csd",
    };

    private static readonly string[] PriorityDatTables =
    [
        "data/passiveskills.datc64",
        "data/mods.datc64",
        "data/baseitemtypes.datc64",
        "data/stats.datc64",
        "data/currencyitems.datc64",
        "data/itemvisualidentity.datc64",
        "data/monstervarieties.datc64",
    ];

    private static readonly string[] PriorityTextDirectories =
    [
        "metadata/statdescriptions/",
        "metadata/passiveskills/",
        "metadata/items/",
    ];

    private readonly EditorWorkspace _workspace;
    private readonly Dat64SchemaRegistry _schemaRegistry;

    public AssetReferenceIndexService(EditorWorkspace workspace, Dat64SchemaRegistry? schemaRegistry = null)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _schemaRegistry = schemaRegistry ?? Dat64SchemaRegistry.LoadDefault329();
    }

    public AssetUsageReport FindUsages(
        string query,
        bool includeStock = true,
        int maxResults = DefaultMaxResults,
        CancellationToken cancellationToken = default)
    {
        string trimmed = (query ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return new AssetUsageReport(string.Empty, 0, Truncated: false, Cancelled: false, []);
        }

        int cap = Math.Clamp(maxResults, 1, 1000);
        var hits = new List<AssetUsageHit>();
        int filesScanned = 0;
        bool truncated = false;
        bool cancelled = false;

        try
        {
            // Resolve optional stat row index if query matches a Stat ID in Stats.datc64
            ulong? matchedStatRowIndex = TryResolveStatRowIndex(trimmed);
            // Resolve optional passive skill graph IDs if query is numeric or matches PassiveSkills.Id/Name
            HashSet<uint> matchedPassiveGraphIds = ResolvePassiveGraphIds(trimmed);

            // Reserve category budgets so common queries (e.g. "base_maximum_life") surface hits
            // across DAT tables, PSG graphs, and text assets instead of saturating on the first file.
            int datBudget = cap >= 3 ? Math.Max(1, cap / 2) : cap;
            int psgBudget = cap >= 3 ? Math.Max(1, cap / 4) : cap;
            int perDatFileCap = Math.Max(1, Math.Min(25, (datBudget + 3) / 4));
            int perPsgFileCap = Math.Max(1, Math.Min(25, (psgBudget + 1) / 2));

            // 1. Scan .datc64 tables (workspace overrides first, then priority stock tables)
            int datHitsStart = hits.Count;
            int datLimit = Math.Min(cap, datHitsStart + datBudget);
            var scannedDatPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IReadOnlyList<WorkspaceFileEntry> workspaceDats = _workspace.ListFilesByExtensions(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".datc64" },
                limit: 200,
                includeStock: false);

            foreach (WorkspaceFileEntry entry in workspaceDats)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (hits.Count >= datLimit) { truncated = true; break; }
                scannedDatPaths.Add(entry.VirtualPath);
                filesScanned++;
                int fileCap = Math.Min(datLimit, hits.Count + perDatFileCap);
                ScanDatTable(entry.VirtualPath, "workspace", trimmed, matchedStatRowIndex, hits, fileCap, cancellationToken);
                if (hits.Count >= fileCap) { truncated = true; }
            }

            if (includeStock && hits.Count < datLimit)
            {
                foreach (string datPath in PriorityDatTables)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (hits.Count >= datLimit) { truncated = true; break; }
                    if (!scannedDatPaths.Add(datPath))
                    {
                        continue;
                    }

                    if (!_workspace.StockFileExists(datPath))
                    {
                        continue;
                    }

                    filesScanned++;
                    int fileCap = Math.Min(datLimit, hits.Count + perDatFileCap);
                    ScanDatTable(datPath, "stock", trimmed, matchedStatRowIndex, hits, fileCap, cancellationToken);
                    if (hits.Count >= fileCap) { truncated = true; }
                }
            }

            // 2. Scan .psg passive skill graphs for matching passive graph IDs
            if (matchedPassiveGraphIds.Count > 0 && hits.Count < cap)
            {
                int psgLimit = Math.Min(cap, hits.Count + psgBudget);
                IReadOnlyList<WorkspaceFileEntry> psgFiles = _workspace.ListFilesByExtensions(
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".psg" },
                    limit: 50,
                    includeStock: includeStock);

                foreach (WorkspaceFileEntry psg in psgFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (hits.Count >= psgLimit) { truncated = true; break; }
                    filesScanned++;
                    int fileCap = Math.Min(psgLimit, hits.Count + perPsgFileCap);
                    ScanPsgFile(psg.VirtualPath, psg.Source, matchedPassiveGraphIds, hits, fileCap, cancellationToken);
                    if (hits.Count >= fileCap) { truncated = true; }
                }
            }

            // 3. Scan text/JSON/asset files (sibling/parent directories matching an asset path query first,
            //    then priority directories so large archives don't cut off matches at MaxFilesToScan).
            if (hits.Count < cap)
            {
                var seenTextPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var textFiles = new List<WorkspaceFileEntry>();

                var dirsToPrioritize = new List<string>();
                string normalizedQueryPath = trimmed.Replace('\\', '/');
                int lastSlash = normalizedQueryPath.LastIndexOf('/');
                if (lastSlash > 0)
                {
                    string siblingDir = normalizedQueryPath[..(lastSlash + 1)].ToLowerInvariant();
                    dirsToPrioritize.Add(siblingDir);

                    int parentSlash = normalizedQueryPath.LastIndexOf('/', lastSlash - 1);
                    if (parentSlash > 0)
                    {
                        string parentDir = normalizedQueryPath[..(parentSlash + 1)].ToLowerInvariant();
                        dirsToPrioritize.Add(parentDir);
                    }
                }

                dirsToPrioritize.AddRange(PriorityTextDirectories);

                foreach (string priorityDir in dirsToPrioritize)
                {
                    if (textFiles.Count >= MaxFilesToScan)
                    {
                        truncated = true;
                        break;
                    }

                    int remaining = MaxFilesToScan - textFiles.Count;
                    IReadOnlyList<WorkspaceFileEntry> dirMatches = _workspace.ListFilesByExtensions(
                        TextExtensions,
                        limit: remaining + 1,
                        includeStock: includeStock,
                        pathContains: priorityDir);

                    if (dirMatches.Count > remaining)
                    {
                        truncated = true;
                    }

                    foreach (WorkspaceFileEntry f in dirMatches)
                    {
                        if (seenTextPaths.Add(f.VirtualPath))
                        {
                            textFiles.Add(f);
                            if (textFiles.Count >= MaxFilesToScan)
                            {
                                break;
                            }
                        }
                    }
                }

                if (textFiles.Count < MaxFilesToScan)
                {
                    int remaining = MaxFilesToScan - textFiles.Count;
                    IReadOnlyList<WorkspaceFileEntry> generalMatches = _workspace.ListFilesByExtensions(
                        TextExtensions,
                        limit: MaxFilesToScan + 1,
                        includeStock: includeStock);

                    int added = 0;
                    foreach (WorkspaceFileEntry f in generalMatches)
                    {
                        if (seenTextPaths.Add(f.VirtualPath))
                        {
                            if (added >= remaining)
                            {
                                truncated = true;
                                break;
                            }

                            textFiles.Add(f);
                            added++;
                        }
                    }
                }

                foreach (WorkspaceFileEntry file in textFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (hits.Count >= cap) { truncated = true; break; }
                    if (file.SizeBytes > MaxTextFileBytes)
                    {
                        continue;
                    }

                    filesScanned++;
                    ScanTextFile(file.VirtualPath, file.Source, trimmed, hits, cap, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        if (hits.Count >= cap)
        {
            truncated = true;
        }

        return new AssetUsageReport(trimmed, filesScanned, truncated, cancelled, hits);
    }

    private ulong? TryResolveStatRowIndex(string query)
    {
        try
        {
            if (!_workspace.TryReadBytes(DataTableService.StatsDatPath, out byte[] bytes, out _))
            {
                return null;
            }

            Dat64Table table = Dat64Table.Parse(bytes, utf32Strings: false);
            if (!_schemaRegistry.Tables.TryGetValue("Stats", out Dat64TableSchema? schema)
                || schema is null
                || (table.RowCount > 0 && schema.RowStride != table.RowStride)
                || !schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol)
                || idCol is null)
            {
                return null;
            }

            int max = Math.Min(table.RowCount, MaxDatRowsPerTable);
            for (int r = 0; r < max; r++)
            {
                string? id = SafeReadString(table, r, idCol.Offset);
                if (string.Equals(id, query, StringComparison.OrdinalIgnoreCase))
                {
                    return (ulong)r;
                }
            }
        }
        catch
        {
            // Non-fatal
        }

        return null;
    }

    private HashSet<uint> ResolvePassiveGraphIds(string query)
    {
        var ids = new HashSet<uint>();
        if (uint.TryParse(query, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint directId) && directId > 0)
        {
            ids.Add(directId);
        }

        try
        {
            if (!_workspace.TryReadBytes(DataTableService.PassiveSkillsDatPath, out byte[] bytes, out _))
            {
                return ids;
            }

            Dat64Table table = Dat64Table.Parse(bytes, utf32Strings: false);
            if (!_schemaRegistry.Tables.TryGetValue("PassiveSkills", out Dat64TableSchema? schema)
                || schema is null
                || (table.RowCount > 0 && schema.RowStride != table.RowStride)
                || !schema.TryResolveColumn("PassiveSkillGraphId", out Dat64ColumnSchema? gidCol)
                || gidCol is null)
            {
                return ids;
            }

            schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol);
            schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol);

            int max = Math.Min(table.RowCount, MaxDatRowsPerTable);
            for (int r = 0; r < max; r++)
            {
                string id = idCol is not null ? SafeReadString(table, r, idCol.Offset) ?? string.Empty : string.Empty;
                string name = nameCol is not null ? SafeReadString(table, r, nameCol.Offset) ?? string.Empty : string.Empty;
                if (id.Equals(query, StringComparison.OrdinalIgnoreCase)
                    || name.Equals(query, StringComparison.OrdinalIgnoreCase))
                {
                    ushort gid = table.ReadUInt16(r, gidCol.Offset);
                    if (gid > 0)
                    {
                        ids.Add(gid);
                    }
                }
            }
        }
        catch
        {
            // Non-fatal
        }

        return ids;
    }

    private void ScanDatTable(
        string virtualPath,
        string source,
        string query,
        ulong? matchedStatRowIndex,
        List<AssetUsageHit> hits,
        int cap,
        CancellationToken ct)
    {
        try
        {
            if (!_workspace.TryReadBytes(virtualPath, out byte[] bytes, out _))
            {
                return;
            }

            Dat64Table table = Dat64Table.Parse(bytes, utf32Strings: false);
            string stem = Path.GetFileNameWithoutExtension(virtualPath);
            if (!_schemaRegistry.Tables.TryGetValue(stem, out Dat64TableSchema? schema)
                || schema is null
                || (table.RowCount > 0 && schema.RowStride != table.RowStride))
            {
                return;
            }

            List<Dat64ColumnSchema> stringCols = schema.Columns
                .Where(static c => !c.IsArray && c.Type == Dat64ColumnType.String)
                .ToList();

            List<Dat64ColumnSchema> statFkCols = matchedStatRowIndex.HasValue
                ? schema.Columns
                    .Where(static c =>
                        (c.Type == Dat64ColumnType.ForeignRow)
                        && (string.Equals(c.ReferenceTable, "Stats", StringComparison.OrdinalIgnoreCase)
                            || c.Name.Contains("Stat", StringComparison.OrdinalIgnoreCase)))
                    .ToList()
                : [];

            Dat64ColumnSchema? idCol = schema.PrimaryIdColumn;
            schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol);

            int maxRows = Math.Min(table.RowCount, MaxDatRowsPerTable);
            for (int r = 0; r < maxRows && hits.Count < cap; r++)
            {
                if ((r & 0xFF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                bool rowMatched = false;

                // String column matches
                foreach (Dat64ColumnSchema col in stringCols)
                {
                    string? val = SafeReadString(table, r, col.Offset);
                    if (string.IsNullOrEmpty(val) || !val.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string rowLabel = BuildRowLabel(table, r, idCol, nameCol, val);
                    hits.Add(new AssetUsageHit(
                        virtualPath,
                        source,
                        $"Row {r} ({col.Name})",
                        $"{schema.Name}[{r}].{col.Name} = \"{Truncate(val, 96)}\" ({rowLabel})",
                        UsageNavigationKind.DataTable,
                        val));
                    rowMatched = true;
                    break;
                }

                if (rowMatched || !matchedStatRowIndex.HasValue || statFkCols.Count == 0)
                {
                    continue;
                }

                // Foreign-key references to matched Stats row
                ulong targetStatRow = matchedStatRowIndex.Value;
                foreach (Dat64ColumnSchema fkCol in statFkCols)
                {
                    bool fkHit = false;
                    if (fkCol.IsForeignRowArray)
                    {
                        try
                        {
                            ulong[] refs = table.ReadForeignRowArray(r, fkCol.Offset);
                            fkHit = refs.Contains(targetStatRow);
                        }
                        catch
                        {
                            fkHit = false;
                        }
                    }
                    else if (!fkCol.IsArray)
                    {
                        try
                        {
                            fkHit = table.ReadForeignRow(r, fkCol.Offset) == targetStatRow;
                        }
                        catch
                        {
                            fkHit = false;
                        }
                    }

                    if (!fkHit)
                    {
                        continue;
                    }

                    string rowLabel = BuildRowLabel(table, r, idCol, nameCol, query);
                    hits.Add(new AssetUsageHit(
                        virtualPath,
                        source,
                        $"Row {r} ({fkCol.Name})",
                        $"{schema.Name}[{r}] ({rowLabel}) references Stat '{query}' via {fkCol.Name}",
                        UsageNavigationKind.DataTable,
                        rowLabel));
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Skip unreadable or non-standard .datc64 files
        }
    }

    private void ScanPsgFile(
        string virtualPath,
        string source,
        HashSet<uint> targetGraphIds,
        List<AssetUsageHit> hits,
        int cap,
        CancellationToken ct)
    {
        try
        {
            if (!_workspace.TryReadBytes(virtualPath, out byte[] bytes, out _))
            {
                return;
            }

            PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(bytes, virtualPath);
            for (int g = 0; g < doc.Groups.Count && hits.Count < cap; g++)
            {
                ct.ThrowIfCancellationRequested();
                PassiveSkillGraphGroup group = doc.Groups[g];
                foreach (PassiveSkillGraphNode node in group.Nodes)
                {
                    if (hits.Count >= cap)
                    {
                        break;
                    }

                    if (targetGraphIds.Contains(node.Id))
                    {
                        hits.Add(new AssetUsageHit(
                            virtualPath,
                            source,
                            $"Node #{node.Id} (Group {g}, Orbit {node.Orbit})",
                            $"Passive node #{node.Id} at group {g} ({group.X:F0}, {group.Y:F0}), {node.Connections.Count} connection(s)",
                            UsageNavigationKind.GraphNode,
                            $"{virtualPath}|{node.Id}"));
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Skip malformed .psg files
        }
    }

    private void ScanTextFile(
        string virtualPath,
        string source,
        string query,
        List<AssetUsageHit> hits,
        int cap,
        CancellationToken ct)
    {
        try
        {
            if (!_workspace.TryReadBytes(virtualPath, out byte[] bytes, out _))
            {
                return;
            }

            if (bytes.LongLength > MaxTextFileBytes)
            {
                return;
            }

            string text = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.DecodeForPath(bytes, virtualPath));
            if (!text.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string[] lines = text.Split('\n');
            int fileHits = 0;
            for (int i = 0; i < lines.Length && hits.Count < cap && fileHits < 8; i++)
            {
                if ((i & 0xFF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                if (lines[i].Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    hits.Add(new AssetUsageHit(
                        virtualPath,
                        source,
                        $"Line {i + 1}",
                        Truncate(lines[i].Trim(), 120),
                        UsageNavigationKind.AssetDocument,
                        virtualPath));
                    fileHits++;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Skip unreadable text files
        }
    }

    private static string BuildRowLabel(
        Dat64Table table,
        int row,
        Dat64ColumnSchema? idCol,
        Dat64ColumnSchema? nameCol,
        string fallback)
    {
        string? name = nameCol is not null ? SafeReadString(table, row, nameCol.Offset) : null;
        string? id = idCol is not null ? SafeReadString(table, row, idCol.Offset) : null;
        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(id) && !string.Equals(name, id, StringComparison.Ordinal))
        {
            return $"{name} [{id}]";
        }

        return !string.IsNullOrWhiteSpace(id) ? id : !string.IsNullOrWhiteSpace(name) ? name : fallback;
    }

    private static string? SafeReadString(Dat64Table table, int row, int offset)
    {
        try
        {
            return table.ReadString(row, offset);
        }
        catch
        {
            return null;
        }
    }

    private static string Truncate(string s, int maxLen)
        => s.Length <= maxLen ? s : s[..(maxLen - 1)] + "…";
}
