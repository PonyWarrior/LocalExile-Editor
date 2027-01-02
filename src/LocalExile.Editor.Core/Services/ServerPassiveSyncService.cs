using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace LocalExile.Editor.Core.Services;

public sealed record ServerPassiveSyncResult(
    bool Attempted,
    bool Synced,
    int RowsUpdated,
    string Message);

public sealed record ServerPassiveGraphSyncResult(
    bool Attempted,
    bool Synced,
    string? GraphName,
    int NodesWritten,
    int GroupsWritten,
    string Message);

public sealed record ServerPassiveResetResult(
    bool Attempted,
    bool Restored,
    int RowsRestored,
    string Message);

/// <summary>
/// Synchronizes edited passive skill names and stat vectors from <c>PassiveSkills.datc64</c>
/// into a configured LocalExile server SQLite database (<c>client.db</c> / <c>game.db</c>)
/// <c>PassiveSkills</c> table so server-side passive stat calculation matches the client tooltip.
/// Snapshots each modified stock row once into <c>.le-editor-history/</c> so
/// <see cref="RestoreStockRows"/> reverts the server DB back to exact stock state on reset.
/// </summary>
public sealed class ServerPassiveSyncService
{
    public const string BackupFileName = "server-passive-stock-backups.json";
    private const int MaxStatSlots = DataTableService.MaxPassiveStatSlots;

    private static readonly JsonSerializerOptions BackupJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private sealed class BackupStore
    {
        public Dictionary<string, Dictionary<int, PassiveRowBackup>> Databases { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, HashSet<int>> InsertedRows { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Dictionary<string, GraphBackup>> Graphs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class GraphBackup
    {
        public string GraphName { get; set; } = string.Empty;
        public string? Source { get; set; }
        public string? Sha256 { get; set; }
        public string? RootsJson { get; set; }
        public string? OrbitsJson { get; set; }
        public List<GraphNodeBackup> Nodes { get; set; } = [];
        public List<GraphGroupBackup> Groups { get; set; } = [];
    }

    private sealed class GraphNodeBackup
    {
        public int Ord { get; set; }
        public int Id { get; set; }
        public string AdjacentJson { get; set; } = "[]";
    }

    private sealed class GraphGroupBackup
    {
        public int Ord { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public List<GraphGroupNodeBackup> Members { get; set; } = [];
    }

    private sealed class GraphGroupNodeBackup
    {
        public int Ord { get; set; }
        public int Id { get; set; }
        public int Orbit { get; set; }
        public int OrbitIndex { get; set; }
    }

    private sealed class PassiveRowBackup
    {
        public int RowIndex { get; set; }
        public int PassiveSkillGraphId { get; set; }
        public string? Name { get; set; }
        public string? Stats { get; set; }
        public int? Stat1Value { get; set; }
        public int? Stat2Value { get; set; }
        public int? Stat3Value { get; set; }
        public int? Stat4Value { get; set; }
        public int? Stat5Value { get; set; }
    }

    private readonly string _backupFilePath;
    private readonly object _gate = new();

    public string? ServerDbPath { get; }
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ServerDbPath);

    public ServerPassiveSyncService(string? serverDbPath, string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            throw new ArgumentException("Workspace root must not be empty.", nameof(workspaceRoot));
        }

        ServerDbPath = string.IsNullOrWhiteSpace(serverDbPath)
            ? null
            : Path.GetFullPath(serverDbPath.Trim());
        _backupFilePath = Path.Combine(workspaceRoot, EditorWorkspace.HistoryDirectoryName, BackupFileName);
    }

    public bool HasPassiveRowBackups
    {
        get
        {
            if (!IsConfigured || ServerDbPath is null)
            {
                return false;
            }

            lock (_gate)
            {
                BackupStore store = LoadBackupStoreLocked();
                bool hasModified = store.Databases.TryGetValue(ServerDbPath, out Dictionary<int, PassiveRowBackup>? rows)
                    && rows.Count > 0;
                bool hasInserted = store.InsertedRows.TryGetValue(ServerDbPath, out HashSet<int>? inserted)
                    && inserted.Count > 0;
                return hasModified || hasInserted;
            }
        }
    }

    public bool HasGraphBackups
    {
        get
        {
            if (!IsConfigured || ServerDbPath is null)
            {
                return false;
            }

            lock (_gate)
            {
                BackupStore store = LoadBackupStoreLocked();
                return store.Graphs.TryGetValue(ServerDbPath, out Dictionary<string, GraphBackup>? graphs)
                    && graphs.Count > 0;
            }
        }
    }

    public bool HasGraphBackup(string virtualPath)
    {
        if (!IsConfigured || ServerDbPath is null || string.IsNullOrWhiteSpace(virtualPath))
        {
            return false;
        }

        string? mapped = ResolveWellKnownGraphName(virtualPath);
        string normalizedPath = NormalizePsgPath(virtualPath);

        lock (_gate)
        {
            BackupStore store = LoadBackupStoreLocked();
            if (!store.Graphs.TryGetValue(ServerDbPath, out Dictionary<string, GraphBackup>? graphs) || graphs.Count == 0)
            {
                return false;
            }

            if (mapped is not null && graphs.ContainsKey(mapped))
            {
                return true;
            }

            return graphs.Values.Any(g => string.Equals(NormalizePsgPath(g.Source ?? string.Empty), normalizedPath, StringComparison.OrdinalIgnoreCase));
        }
    }

    public bool HasBackups => HasPassiveRowBackups || HasGraphBackups;

    /// <summary>
    /// Runs <c>PRAGMA quick_check;</c> on <paramref name="dbPath"/> to verify SQLite database integrity.
    /// </summary>
    public static bool QuickCheckDatabase(string dbPath, out string message)
    {
        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
        {
            message = $"SQLite database file not found at '{dbPath}'.";
            return false;
        }

        try
        {
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 5,
            };
            using var connection = new SqliteConnection(csb.ToString());
            connection.Open();
            return RunQuickCheck(connection, out message);
        }
        catch (Exception ex)
        {
            message = $"SQLite quick_check failed: {ex.Message}";
            return false;
        }
    }

    public bool CheckIntegrity(out string message)
    {
        if (!IsConfigured || ServerDbPath is null)
        {
            message = "Server DB is not configured.";
            return true;
        }

        return QuickCheckDatabase(ServerDbPath, out message);
    }

    private static bool RunQuickCheck(SqliteConnection connection, out string message)
    {
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA quick_check;";
        var issues = new List<string>();
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string val = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
            if (!string.Equals(val, "ok", StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(val);
            }
        }

        if (issues.Count > 0)
        {
            message = string.Join("; ", issues.Take(5));
            return false;
        }

        message = "ok";
        return true;
    }

    /// <summary>
    /// Snapshots original stock row(s) for <see cref="PassiveSkillEffectInfo.PassiveSkillGraphId"/> once
    /// and updates <c>PassiveSkills</c> (<c>Name</c>, <c>Stats</c>, <c>Stat1Value..Stat5Value</c>)
    /// inside an explicit <see cref="SqliteTransaction"/> with rollback on error and <c>PRAGMA quick_check</c>.
    /// </summary>
    public ServerPassiveSyncResult SyncPassiveSkillEffect(PassiveSkillEffectInfo effect, bool allowInsert = false)
    {
        ArgumentNullException.ThrowIfNull(effect);

        if (!IsConfigured || ServerDbPath is null)
        {
            return new ServerPassiveSyncResult(
                Attempted: false,
                Synced: false,
                RowsUpdated: 0,
                Message: "Server DB is not configured.");
        }

        if (!File.Exists(ServerDbPath))
        {
            return new ServerPassiveSyncResult(
                Attempted: true,
                Synced: false,
                RowsUpdated: 0,
                Message: $"Server DB file not found at '{ServerDbPath}'.");
        }

        lock (_gate)
        {
            try
            {
                using var connection = OpenConnection(ServerDbPath);
                if (!RunQuickCheck(connection, out string preCheckMsg))
                {
                    return new ServerPassiveSyncResult(
                        Attempted: true,
                        Synced: false,
                        RowsUpdated: 0,
                        Message: $"Server DB failed pre-write PRAGMA quick_check: {preCheckMsg}");
                }

                using SqliteTransaction tx = connection.BeginTransaction();

                try
                {
                    if (!TableExists(connection, tx, "PassiveSkills"))
                    {
                        tx.Rollback();
                        return new ServerPassiveSyncResult(
                            Attempted: true,
                            Synced: false,
                            RowsUpdated: 0,
                            Message: "Table 'PassiveSkills' does not exist in server DB.");
                    }

                    List<PassiveRowBackup> existingRows = ReadRowsByGraphId(connection, tx, (int)effect.PassiveSkillGraphId);
                    bool hasStatsTable = TableExists(connection, tx, "Stats");
                    var statIndices = new List<int>(Math.Min(effect.Stats.Count, MaxStatSlots));
                    var statValues = new int[MaxStatSlots];

                    for (int i = 0; i < effect.Stats.Count && i < MaxStatSlots; i++)
                    {
                        PassiveStatValue stat = effect.Stats[i];
                        int resolvedIndex = hasStatsTable
                            ? ResolveStatRowIndex(connection, tx, stat.StatId, stat.StatRowIndex)
                            : stat.StatRowIndex;
                        statIndices.Add(resolvedIndex);
                        statValues[i] = stat.Value;
                    }

                    string statsJson = JsonSerializer.Serialize(statIndices);

                    if (existingRows.Count == 0)
                    {
                        if (!allowInsert)
                        {
                            tx.Rollback();
                            return new ServerPassiveSyncResult(
                                Attempted: true,
                                Synced: false,
                                RowsUpdated: 0,
                                Message: $"No PassiveSkills row found in server DB for PassiveSkillGraphId {effect.PassiveSkillGraphId}.");
                        }

                        int insertedRowIndex = InsertClonedPassiveRow(connection, tx, effect, statsJson, statValues);
                        if (insertedRowIndex < 0)
                        {
                            tx.Rollback();
                            return new ServerPassiveSyncResult(
                                Attempted: true,
                                Synced: false,
                                RowsUpdated: 0,
                                Message: $"No PassiveSkills row found in server DB for PassiveSkillGraphId {effect.PassiveSkillGraphId} and no template row available to clone.");
                        }

                        tx.Commit();
                        RecordInsertedRowLocked(ServerDbPath, insertedRowIndex);
                        if (!RunQuickCheck(connection, out string postInsertMsg))
                        {
                            return new ServerPassiveSyncResult(
                                Attempted: true,
                                Synced: false,
                                RowsUpdated: 1,
                                Message: $"Server DB post-commit PRAGMA quick_check failed: {postInsertMsg}");
                        }

                        return new ServerPassiveSyncResult(
                            Attempted: true,
                            Synced: true,
                            RowsUpdated: 1,
                            Message: $"Inserted custom PassiveSkills row #{insertedRowIndex} in server DB (GraphId #{effect.PassiveSkillGraphId}).");
                    }

                    int updated;
                    using (SqliteCommand updateCmd = connection.CreateCommand())
                    {
                        updateCmd.Transaction = tx;
                        updateCmd.CommandText = """
                            UPDATE "PassiveSkills"
                            SET "Name" = $name,
                                "Stats" = $stats,
                                "Stat1Value" = $v1,
                                "Stat2Value" = $v2,
                                "Stat3Value" = $v3,
                                "Stat4Value" = $v4,
                                "Stat5Value" = $v5
                            WHERE "PassiveSkillGraphId" = $graphId;
                            """;
                        updateCmd.Parameters.AddWithValue("$name", effect.Name ?? string.Empty);
                        updateCmd.Parameters.AddWithValue("$stats", statsJson);
                        updateCmd.Parameters.AddWithValue("$v1", statValues[0]);
                        updateCmd.Parameters.AddWithValue("$v2", statValues[1]);
                        updateCmd.Parameters.AddWithValue("$v3", statValues[2]);
                        updateCmd.Parameters.AddWithValue("$v4", statValues[3]);
                        updateCmd.Parameters.AddWithValue("$v5", statValues[4]);
                        updateCmd.Parameters.AddWithValue("$graphId", (int)effect.PassiveSkillGraphId);
                        updated = updateCmd.ExecuteNonQuery();
                    }

                    SnapshotStockRowsOnceLocked(ServerDbPath, existingRows);
                    tx.Commit();

                    if (!RunQuickCheck(connection, out string postUpdateMsg))
                    {
                        return new ServerPassiveSyncResult(
                            Attempted: true,
                            Synced: false,
                            RowsUpdated: updated,
                            Message: $"Server DB post-commit PRAGMA quick_check failed: {postUpdateMsg}");
                    }

                    return new ServerPassiveSyncResult(
                        Attempted: true,
                        Synced: true,
                        RowsUpdated: updated,
                        Message: $"Synced {updated} PassiveSkills row(s) in server DB (GraphId #{effect.PassiveSkillGraphId}).");
                }
                catch
                {
                    try { tx.Rollback(); } catch { /* ignore rollback error */ }
                    throw;
                }
            }
            catch (Exception ex)
            {
                return new ServerPassiveSyncResult(
                    Attempted: true,
                    Synced: false,
                    RowsUpdated: 0,
                    Message: $"Server DB sync failed: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Synchronizes a saved <see cref="PassiveSkillGraphDocument"/> into the server SQLite database's
    /// <c>passive_graphs</c>, <c>passive_graph_nodes</c>, <c>passive_graph_groups</c>, and
    /// <c>passive_graph_group_nodes</c> tables inside a single transaction with stock backup and
    /// <c>PRAGMA quick_check</c>. Optionally ensures any newly added node IDs also exist in
    /// <c>PassiveSkills</c>.
    /// </summary>
    public ServerPassiveGraphSyncResult SyncGraphToServerDb(
        string virtualPath,
        PassiveSkillGraphDocument document,
        byte[]? rawPsgBytes = null,
        Func<uint, PassiveSkillEffectInfo?>? passiveLookup = null)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (!IsConfigured || ServerDbPath is null)
        {
            return new ServerPassiveGraphSyncResult(
                Attempted: false,
                Synced: false,
                GraphName: null,
                NodesWritten: 0,
                GroupsWritten: 0,
                Message: "Server DB is not configured.");
        }

        if (!File.Exists(ServerDbPath))
        {
            return new ServerPassiveGraphSyncResult(
                Attempted: true,
                Synced: false,
                GraphName: ResolveWellKnownGraphName(virtualPath),
                NodesWritten: 0,
                GroupsWritten: 0,
                Message: $"Server DB file not found at '{ServerDbPath}'.");
        }

        string normalizedPath = NormalizePsgPath(virtualPath);
        string? wellKnownName = ResolveWellKnownGraphName(normalizedPath);

        lock (_gate)
        {
            try
            {
                using var connection = OpenConnection(ServerDbPath);
                if (!RunQuickCheck(connection, out string preCheckMsg))
                {
                    return new ServerPassiveGraphSyncResult(
                        Attempted: true,
                        Synced: false,
                        GraphName: wellKnownName,
                        NodesWritten: 0,
                        GroupsWritten: 0,
                        Message: $"Server DB failed pre-write PRAGMA quick_check: {preCheckMsg}");
                }

                using SqliteTransaction tx = connection.BeginTransaction();
                try
                {
                    if (!TableExists(connection, tx, "passive_graphs")
                        || !TableExists(connection, tx, "passive_graph_nodes")
                        || !TableExists(connection, tx, "passive_graph_groups")
                        || !TableExists(connection, tx, "passive_graph_group_nodes"))
                    {
                        tx.Rollback();
                        return new ServerPassiveGraphSyncResult(
                            Attempted: false,
                            Synced: false,
                            GraphName: wellKnownName,
                            NodesWritten: 0,
                            GroupsWritten: 0,
                            Message: "Server DB does not contain passive_graphs tables.");
                    }

                    if (!TryFindTargetGraph(connection, tx, normalizedPath, wellKnownName, out GraphRowInfo target))
                    {
                        tx.Rollback();
                        return new ServerPassiveGraphSyncResult(
                            Attempted: false,
                            Synced: false,
                            GraphName: wellKnownName,
                            NodesWritten: 0,
                            GroupsWritten: 0,
                            Message: $"No matching passive_graphs entry in server DB for '{virtualPath}'.");
                    }

                    GraphBackup? stockSnapshot = null;
                    BackupStore store = LoadBackupStoreLocked();
                    bool alreadyBackedUp = store.Graphs.TryGetValue(ServerDbPath, out Dictionary<string, GraphBackup>? dbGraphs)
                        && dbGraphs.ContainsKey(target.GraphName);
                    if (!alreadyBackedUp)
                    {
                        stockSnapshot = ReadStockGraphBackup(connection, tx, target);
                    }

                    (List<GraphNodeBackup> newNodes, List<GraphGroupBackup> newGroups, HashSet<uint> allNodeIds) =
                        BuildGraphTableRows(document);

                    byte[] bytesForHash = rawPsgBytes is { Length: > 0 }
                        ? rawPsgBytes
                        : PassiveSkillGraphCodec.Instance.Write(document);
                    string sha256 = Convert.ToHexString(SHA256.HashData(bytesForHash));
                    string rootsJson = JsonSerializer.Serialize(document.Roots.Select(static r => (int)r));
                    string orbitsJson = JsonSerializer.Serialize(document.Orbits.Select(static o => (int)o));

                    ReplaceGraphInTransaction(
                        connection,
                        tx,
                        target.GraphIndex,
                        target.RowId,
                        sha256,
                        rootsJson,
                        orbitsJson,
                        newNodes,
                        newGroups);

                    var newlyInsertedPassiveRows = new List<int>();
                    if (passiveLookup is not null && allNodeIds.Count > 0 && TableExists(connection, tx, "PassiveSkills"))
                    {
                        HashSet<int> existingPassiveGraphIds = ReadAllPassiveSkillGraphIds(connection, tx);
                        bool hasStatsTable = TableExists(connection, tx, "Stats");
                        bool isAtlas = string.Equals(target.GraphName, "atlas", StringComparison.OrdinalIgnoreCase);

                        foreach (uint nodeId in allNodeIds.OrderBy(static id => id))
                        {
                            if (nodeId == 0 || nodeId > ushort.MaxValue || existingPassiveGraphIds.Contains((int)nodeId))
                            {
                                continue;
                            }

                            PassiveSkillEffectInfo? effect = passiveLookup(nodeId);
                            if (effect is null)
                            {
                                continue;
                            }

                            (string statsJson, int[] statValues) = BuildStatVector(connection, tx, hasStatsTable, effect);
                            int insertedRow = InsertClonedPassiveRow(connection, tx, effect, statsJson, statValues, isAtlas);
                            if (insertedRow >= 0)
                            {
                                existingPassiveGraphIds.Add((int)nodeId);
                                newlyInsertedPassiveRows.Add(insertedRow);
                            }
                        }
                    }

                    if (stockSnapshot is not null)
                    {
                        SnapshotStockGraphOnceLocked(ServerDbPath, stockSnapshot);
                    }

                    tx.Commit();

                    foreach (int insertedRow in newlyInsertedPassiveRows)
                    {
                        RecordInsertedRowLocked(ServerDbPath, insertedRow);
                    }

                    if (!RunQuickCheck(connection, out string postCheckMsg))
                    {
                        return new ServerPassiveGraphSyncResult(
                            Attempted: true,
                            Synced: false,
                            GraphName: target.GraphName,
                            NodesWritten: newNodes.Count,
                            GroupsWritten: newGroups.Count,
                            Message: $"Server DB post-commit PRAGMA quick_check failed: {postCheckMsg}");
                    }

                    return new ServerPassiveGraphSyncResult(
                        Attempted: true,
                        Synced: true,
                        GraphName: target.GraphName,
                        NodesWritten: newNodes.Count,
                        GroupsWritten: newGroups.Count,
                        Message: $"Synced passive graph '{target.GraphName}' ({newNodes.Count:N0} nodes, {newGroups.Count:N0} groups) to server client.db.");
                }
                catch
                {
                    try { tx.Rollback(); } catch { /* ignore rollback error */ }
                    throw;
                }
            }
            catch (Exception ex)
            {
                return new ServerPassiveGraphSyncResult(
                    Attempted: true,
                    Synced: false,
                    GraphName: wellKnownName,
                    NodesWritten: 0,
                    GroupsWritten: 0,
                    Message: $"Server DB graph sync failed: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Restores the backed-up stock graph tables for the `.psg` at <paramref name="virtualPath"/>.
    /// </summary>
    public ServerPassiveResetResult RestoreStockGraph(string virtualPath)
    {
        if (!IsConfigured || ServerDbPath is null)
        {
            return new ServerPassiveResetResult(
                Attempted: false,
                Restored: false,
                RowsRestored: 0,
                Message: "Server DB is not configured.");
        }

        string normalizedPath = NormalizePsgPath(virtualPath);
        string? wellKnownName = ResolveWellKnownGraphName(normalizedPath);

        lock (_gate)
        {
            BackupStore store = LoadBackupStoreLocked();
            if (!store.Graphs.TryGetValue(ServerDbPath, out Dictionary<string, GraphBackup>? dbGraphs) || dbGraphs.Count == 0)
            {
                return new ServerPassiveResetResult(
                    Attempted: true,
                    Restored: true,
                    RowsRestored: 0,
                    Message: "No modified server DB passive graphs to restore.");
            }

            string? targetKey = null;
            if (wellKnownName is not null && dbGraphs.ContainsKey(wellKnownName))
            {
                targetKey = wellKnownName;
            }
            else
            {
                foreach (KeyValuePair<string, GraphBackup> kv in dbGraphs)
                {
                    if (string.Equals(NormalizePsgPath(kv.Value.Source ?? string.Empty), normalizedPath, StringComparison.OrdinalIgnoreCase))
                    {
                        targetKey = kv.Key;
                        break;
                    }
                }
            }

            if (targetKey is null)
            {
                return new ServerPassiveResetResult(
                    Attempted: true,
                    Restored: true,
                    RowsRestored: 0,
                    Message: $"No backed-up server DB passive graph for '{virtualPath}'.");
            }

            return RestoreStockGraphsLocked(store, [targetKey]);
        }
    }

    /// <summary>
    /// Restores all backed-up stock passive graphs for the configured server DB.
    /// </summary>
    public ServerPassiveResetResult RestoreStockGraphs()
    {
        if (!IsConfigured || ServerDbPath is null)
        {
            return new ServerPassiveResetResult(
                Attempted: false,
                Restored: false,
                RowsRestored: 0,
                Message: "Server DB is not configured.");
        }

        lock (_gate)
        {
            BackupStore store = LoadBackupStoreLocked();
            if (!store.Graphs.TryGetValue(ServerDbPath, out Dictionary<string, GraphBackup>? dbGraphs) || dbGraphs.Count == 0)
            {
                return new ServerPassiveResetResult(
                    Attempted: true,
                    Restored: true,
                    RowsRestored: 0,
                    Message: "No modified server DB passive graphs to restore.");
            }

            return RestoreStockGraphsLocked(store, dbGraphs.Keys.ToList());
        }
    }

    private ServerPassiveResetResult RestoreStockGraphsLocked(BackupStore store, IReadOnlyList<string> graphNames)
    {
        if (ServerDbPath is null || !File.Exists(ServerDbPath))
        {
            return new ServerPassiveResetResult(
                Attempted: true,
                Restored: false,
                RowsRestored: 0,
                Message: $"Server DB file not found at '{ServerDbPath}'.");
        }

        if (!store.Graphs.TryGetValue(ServerDbPath, out Dictionary<string, GraphBackup>? dbGraphs) || dbGraphs.Count == 0)
        {
            return new ServerPassiveResetResult(
                Attempted: true,
                Restored: true,
                RowsRestored: 0,
                Message: "No modified server DB passive graphs to restore.");
        }

        try
        {
            using var connection = OpenConnection(ServerDbPath);
            if (!RunQuickCheck(connection, out string preCheckMsg))
            {
                return new ServerPassiveResetResult(
                    Attempted: true,
                    Restored: false,
                    RowsRestored: 0,
                    Message: $"Server DB failed pre-restore PRAGMA quick_check: {preCheckMsg}");
            }

            using SqliteTransaction tx = connection.BeginTransaction();
            try
            {
                if (!TableExists(connection, tx, "passive_graphs")
                    || !TableExists(connection, tx, "passive_graph_nodes")
                    || !TableExists(connection, tx, "passive_graph_groups")
                    || !TableExists(connection, tx, "passive_graph_group_nodes"))
                {
                    tx.Rollback();
                    return new ServerPassiveResetResult(
                        Attempted: true,
                        Restored: false,
                        RowsRestored: 0,
                        Message: "Server DB does not contain passive_graphs tables.");
                }

                int restoredGraphs = 0;
                int restoredRows = 0;
                foreach (string name in graphNames)
                {
                    if (!dbGraphs.TryGetValue(name, out GraphBackup? backup))
                    {
                        continue;
                    }

                    if (!TryFindTargetGraph(connection, tx, NormalizePsgPath(backup.Source ?? string.Empty), backup.GraphName, out GraphRowInfo target))
                    {
                        continue;
                    }

                    ReplaceGraphInTransaction(
                        connection,
                        tx,
                        target.GraphIndex,
                        target.RowId,
                        backup.Sha256 ?? string.Empty,
                        backup.RootsJson ?? "[]",
                        backup.OrbitsJson ?? "[]",
                        backup.Nodes,
                        backup.Groups);

                    restoredGraphs++;
                    restoredRows += backup.Nodes.Count;
                }

                tx.Commit();

                foreach (string name in graphNames)
                {
                    dbGraphs.Remove(name);
                }

                if (dbGraphs.Count == 0)
                {
                    store.Graphs.Remove(ServerDbPath);
                }

                SaveBackupStoreLocked(store);

                if (!RunQuickCheck(connection, out string postRestoreMsg))
                {
                    return new ServerPassiveResetResult(
                        Attempted: true,
                        Restored: false,
                        RowsRestored: restoredRows,
                        Message: $"Server DB post-restore PRAGMA quick_check failed: {postRestoreMsg}");
                }

                return new ServerPassiveResetResult(
                    Attempted: true,
                    Restored: true,
                    RowsRestored: restoredRows,
                    Message: $"Restored {restoredGraphs} stock passive graph(s) ({restoredRows:N0} nodes) in server client.db.");
            }
            catch
            {
                try { tx.Rollback(); } catch { /* ignore rollback error */ }
                throw;
            }
        }
        catch (Exception ex)
        {
            return new ServerPassiveResetResult(
                Attempted: true,
                Restored: false,
                RowsRestored: 0,
                Message: $"Server DB graph restore failed: {ex.Message}");
        }
    }

    public static string? ResolveWellKnownGraphName(string? virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            return null;
        }

        string norm = NormalizePsgPath(virtualPath);
        return norm switch
        {
            "metadata/passiveskillgraph.psg" => "normal",
            "metadata/atlasskillgraphs/atlasskillgraph.psg" => "atlas",
            "metadata/atlaspassiveskillgraph.psg" => "atlas",
            "metadata/atlasskillgraph.psg" => "atlas",
            "metadata/leagueskillgraphs/chayulatreepassiveskillgraph.psg" => "brequel",
            _ => null,
        };
    }

    private static string NormalizePsgPath(string virtualPath)
        => (virtualPath ?? string.Empty).Trim().Replace('\\', '/').TrimStart('/').ToLowerInvariant();

    private readonly record struct GraphRowInfo(int GraphIndex, int RowId, string GraphName, string? Source, string? Sha256, string? RootsJson, string? OrbitsJson);

    private static bool TryFindTargetGraph(
        SqliteConnection connection,
        SqliteTransaction tx,
        string normalizedPath,
        string? wellKnownName,
        out GraphRowInfo target)
    {
        var allGraphs = new List<GraphRowInfo>();
        using (SqliteCommand cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT "_row", "graph", "source", "sha256", "roots", "orbits"
                FROM "passive_graphs"
                ORDER BY "_row";
                """;
            using SqliteDataReader reader = cmd.ExecuteReader();
            int index = 0;
            while (reader.Read())
            {
                allGraphs.Add(new GraphRowInfo(
                    GraphIndex: index++,
                    RowId: reader.GetInt32(0),
                    GraphName: reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                    Source: reader.IsDBNull(2) ? null : reader.GetString(2),
                    Sha256: reader.IsDBNull(3) ? null : reader.GetString(3),
                    RootsJson: reader.IsDBNull(4) ? null : reader.GetString(4),
                    OrbitsJson: reader.IsDBNull(5) ? null : reader.GetString(5)));
            }
        }

        if (!string.IsNullOrEmpty(wellKnownName))
        {
            foreach (GraphRowInfo g in allGraphs)
            {
                if (string.Equals(g.GraphName, wellKnownName, StringComparison.OrdinalIgnoreCase))
                {
                    target = g;
                    return true;
                }
            }
        }

        if (!string.IsNullOrEmpty(normalizedPath))
        {
            foreach (GraphRowInfo g in allGraphs)
            {
                if (!string.IsNullOrWhiteSpace(g.Source)
                    && string.Equals(NormalizePsgPath(g.Source), normalizedPath, StringComparison.OrdinalIgnoreCase))
                {
                    target = g;
                    return true;
                }
            }
        }

        target = default;
        return false;
    }

    private static GraphBackup ReadStockGraphBackup(SqliteConnection connection, SqliteTransaction tx, GraphRowInfo target)
    {
        var nodes = new List<GraphNodeBackup>();
        using (SqliteCommand cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT "ord", "id", "adjacent"
                FROM "passive_graph_nodes"
                WHERE "graph" = $graph
                ORDER BY "_row";
                """;
            cmd.Parameters.AddWithValue("$graph", target.GraphIndex);
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
            {
                nodes.Add(new GraphNodeBackup
                {
                    Ord = r.GetInt32(0),
                    Id = r.GetInt32(1),
                    AdjacentJson = r.IsDBNull(2) ? "[]" : r.GetString(2),
                });
            }
        }

        // Read all groups in _row order to determine each group's exact 0-based ClientTable index.
        var groupIndexToBackup = new Dictionary<int, GraphGroupBackup>();
        var groups = new List<GraphGroupBackup>();
        using (SqliteCommand cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT "graph", "ord", "x", "y"
                FROM "passive_graph_groups"
                ORDER BY "_row";
                """;
            using SqliteDataReader r = cmd.ExecuteReader();
            int denseIdx = 0;
            while (r.Read())
            {
                int g = r.GetInt32(0);
                if (g == target.GraphIndex)
                {
                    var gb = new GraphGroupBackup
                    {
                        Ord = r.GetInt32(1),
                        X = r.GetDouble(2),
                        Y = r.GetDouble(3),
                    };
                    groups.Add(gb);
                    groupIndexToBackup[denseIdx] = gb;
                }

                denseIdx++;
            }
        }

        if (groupIndexToBackup.Count > 0)
        {
            using SqliteCommand cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT "grp", "ord", "id", "orbit", "orbitIndex"
                FROM "passive_graph_group_nodes"
                ORDER BY "_row";
                """;
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
            {
                int grp = r.GetInt32(0);
                if (groupIndexToBackup.TryGetValue(grp, out GraphGroupBackup? gb))
                {
                    gb.Members.Add(new GraphGroupNodeBackup
                    {
                        Ord = r.GetInt32(1),
                        Id = r.GetInt32(2),
                        Orbit = r.GetInt32(3),
                        OrbitIndex = r.GetInt32(4),
                    });
                }
            }
        }

        return new GraphBackup
        {
            GraphName = target.GraphName,
            Source = target.Source,
            Sha256 = target.Sha256,
            RootsJson = target.RootsJson,
            OrbitsJson = target.OrbitsJson,
            Nodes = nodes,
            Groups = groups,
        };
    }

    private static (List<GraphNodeBackup> Nodes, List<GraphGroupBackup> Groups, HashSet<uint> AllNodeIds) BuildGraphTableRows(
        PassiveSkillGraphDocument document)
    {
        var adj = new Dictionary<uint, SortedSet<uint>>();
        var groups = new List<GraphGroupBackup>(document.Groups.Count);

        for (int gIdx = 0; gIdx < document.Groups.Count; gIdx++)
        {
            PassiveSkillGraphGroup g = document.Groups[gIdx];
            var gb = new GraphGroupBackup
            {
                Ord = gIdx,
                X = g.X,
                Y = g.Y,
                Members = new List<GraphGroupNodeBackup>(g.Nodes.Count),
            };

            for (int nIdx = 0; nIdx < g.Nodes.Count; nIdx++)
            {
                PassiveSkillGraphNode n = g.Nodes[nIdx];
                if (!adj.ContainsKey(n.Id))
                {
                    adj[n.Id] = [];
                }

                gb.Members.Add(new GraphGroupNodeBackup
                {
                    Ord = nIdx,
                    Id = (int)n.Id,
                    Orbit = (int)n.Orbit,
                    OrbitIndex = (int)n.OrbitIndex,
                });
            }

            groups.Add(gb);
        }

        // Build symmetric undirected adjacency (matching LocalExile's extractor & PassiveGraphs.Links).
        foreach (PassiveSkillGraphGroup g in document.Groups)
        {
            foreach (PassiveSkillGraphNode n in g.Nodes)
            {
                foreach (uint target in n.Connections)
                {
                    if (target == n.Id || !adj.ContainsKey(target))
                    {
                        continue;
                    }

                    adj[n.Id].Add(target);
                    adj[target].Add(n.Id);
                }
            }
        }

        var nodes = new List<GraphNodeBackup>(adj.Count);
        int ord = 0;
        foreach (uint id in adj.Keys.OrderBy(static k => k))
        {
            string adjacentJson = JsonSerializer.Serialize(adj[id].Select(static x => (int)x));
            nodes.Add(new GraphNodeBackup
            {
                Ord = ord++,
                Id = (int)id,
                AdjacentJson = adjacentJson,
            });
        }

        return (nodes, groups, adj.Keys.ToHashSet());
    }

    private static void ReplaceGraphInTransaction(
        SqliteConnection connection,
        SqliteTransaction tx,
        int targetGraphIndex,
        int targetGraphRowId,
        string sha256,
        string rootsJson,
        string orbitsJson,
        List<GraphNodeBackup> newTargetNodes,
        List<GraphGroupBackup> newTargetGroups)
    {
        // Preserve all other graphs' nodes & groups with dense _row numbering so ClientTable's
        // 0-based group.Index == passive_graph_group_nodes.grp stays valid for every graph.
        var nodesByGraph = new SortedDictionary<int, List<GraphNodeBackup>>();
        using (SqliteCommand cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT "graph", "ord", "id", "adjacent"
                FROM "passive_graph_nodes"
                WHERE "graph" <> $target
                ORDER BY "_row";
                """;
            cmd.Parameters.AddWithValue("$target", targetGraphIndex);
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
            {
                int g = r.GetInt32(0);
                if (!nodesByGraph.TryGetValue(g, out List<GraphNodeBackup>? list))
                {
                    list = [];
                    nodesByGraph[g] = list;
                }

                list.Add(new GraphNodeBackup
                {
                    Ord = r.GetInt32(1),
                    Id = r.GetInt32(2),
                    AdjacentJson = r.IsDBNull(3) ? "[]" : r.GetString(3),
                });
            }
        }

        nodesByGraph[targetGraphIndex] = newTargetNodes;

        var groupsByGraph = new SortedDictionary<int, List<GraphGroupBackup>>();
        var oldGroupIdxToBackup = new Dictionary<int, GraphGroupBackup>();
        using (SqliteCommand cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT "graph", "ord", "x", "y"
                FROM "passive_graph_groups"
                ORDER BY "_row";
                """;
            using SqliteDataReader r = cmd.ExecuteReader();
            int oldDenseIdx = 0;
            while (r.Read())
            {
                int g = r.GetInt32(0);
                if (g != targetGraphIndex)
                {
                    if (!groupsByGraph.TryGetValue(g, out List<GraphGroupBackup>? list))
                    {
                        list = [];
                        groupsByGraph[g] = list;
                    }

                    var gb = new GraphGroupBackup
                    {
                        Ord = r.GetInt32(1),
                        X = r.GetDouble(2),
                        Y = r.GetDouble(3),
                    };
                    list.Add(gb);
                    oldGroupIdxToBackup[oldDenseIdx] = gb;
                }

                oldDenseIdx++;
            }
        }

        if (oldGroupIdxToBackup.Count > 0)
        {
            using SqliteCommand cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT "grp", "ord", "id", "orbit", "orbitIndex"
                FROM "passive_graph_group_nodes"
                ORDER BY "_row";
                """;
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
            {
                int oldGrp = r.GetInt32(0);
                if (oldGroupIdxToBackup.TryGetValue(oldGrp, out GraphGroupBackup? gb))
                {
                    gb.Members.Add(new GraphGroupNodeBackup
                    {
                        Ord = r.GetInt32(1),
                        Id = r.GetInt32(2),
                        Orbit = r.GetInt32(3),
                        OrbitIndex = r.GetInt32(4),
                    });
                }
            }
        }

        groupsByGraph[targetGraphIndex] = newTargetGroups;

        using (SqliteCommand del = connection.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = """
                DELETE FROM "passive_graph_nodes";
                DELETE FROM "passive_graph_group_nodes";
                DELETE FROM "passive_graph_groups";
                """;
            del.ExecuteNonQuery();
        }

        using (SqliteCommand insNode = connection.CreateCommand())
        {
            insNode.Transaction = tx;
            insNode.CommandText = """
                INSERT INTO "passive_graph_nodes" ("_row", "graph", "ord", "id", "adjacent")
                VALUES ($row, $graph, $ord, $id, $adjacent);
                """;
            SqliteParameter pRow = insNode.Parameters.Add("$row", SqliteType.Integer);
            SqliteParameter pGraph = insNode.Parameters.Add("$graph", SqliteType.Integer);
            SqliteParameter pOrd = insNode.Parameters.Add("$ord", SqliteType.Integer);
            SqliteParameter pId = insNode.Parameters.Add("$id", SqliteType.Integer);
            SqliteParameter pAdj = insNode.Parameters.Add("$adjacent", SqliteType.Text);

            int nodeRow = 0;
            foreach (KeyValuePair<int, List<GraphNodeBackup>> kv in nodesByGraph)
            {
                pGraph.Value = kv.Key;
                foreach (GraphNodeBackup n in kv.Value)
                {
                    pRow.Value = nodeRow++;
                    pOrd.Value = n.Ord;
                    pId.Value = n.Id;
                    pAdj.Value = n.AdjacentJson;
                    insNode.ExecuteNonQuery();
                }
            }
        }

        using (SqliteCommand insGroup = connection.CreateCommand())
        using (SqliteCommand insMember = connection.CreateCommand())
        {
            insGroup.Transaction = tx;
            insGroup.CommandText = """
                INSERT INTO "passive_graph_groups" ("_row", "graph", "ord", "x", "y")
                VALUES ($row, $graph, $ord, $x, $y);
                """;
            SqliteParameter pgRow = insGroup.Parameters.Add("$row", SqliteType.Integer);
            SqliteParameter pgGraph = insGroup.Parameters.Add("$graph", SqliteType.Integer);
            SqliteParameter pgOrd = insGroup.Parameters.Add("$ord", SqliteType.Integer);
            SqliteParameter pgX = insGroup.Parameters.Add("$x", SqliteType.Real);
            SqliteParameter pgY = insGroup.Parameters.Add("$y", SqliteType.Real);

            insMember.Transaction = tx;
            insMember.CommandText = """
                INSERT INTO "passive_graph_group_nodes" ("_row", "grp", "ord", "id", "orbit", "orbitIndex")
                VALUES ($row, $grp, $ord, $id, $orbit, $orbitIndex);
                """;
            SqliteParameter pmRow = insMember.Parameters.Add("$row", SqliteType.Integer);
            SqliteParameter pmGrp = insMember.Parameters.Add("$grp", SqliteType.Integer);
            SqliteParameter pmOrd = insMember.Parameters.Add("$ord", SqliteType.Integer);
            SqliteParameter pmId = insMember.Parameters.Add("$id", SqliteType.Integer);
            SqliteParameter pmOrbit = insMember.Parameters.Add("$orbit", SqliteType.Integer);
            SqliteParameter pmOrbitIdx = insMember.Parameters.Add("$orbitIndex", SqliteType.Integer);

            int groupRow = 0;
            int memberRow = 0;
            foreach (KeyValuePair<int, List<GraphGroupBackup>> kv in groupsByGraph)
            {
                pgGraph.Value = kv.Key;
                foreach (GraphGroupBackup g in kv.Value)
                {
                    int currentGroupRow = groupRow++;
                    pgRow.Value = currentGroupRow;
                    pgOrd.Value = g.Ord;
                    pgX.Value = g.X;
                    pgY.Value = g.Y;
                    insGroup.ExecuteNonQuery();

                    pmGrp.Value = currentGroupRow;
                    foreach (GraphGroupNodeBackup m in g.Members)
                    {
                        pmRow.Value = memberRow++;
                        pmOrd.Value = m.Ord;
                        pmId.Value = m.Id;
                        pmOrbit.Value = m.Orbit;
                        pmOrbitIdx.Value = m.OrbitIndex;
                        insMember.ExecuteNonQuery();
                    }
                }
            }
        }

        using (SqliteCommand updGraph = connection.CreateCommand())
        {
            updGraph.Transaction = tx;
            updGraph.CommandText = """
                UPDATE "passive_graphs"
                SET "sha256" = $sha256,
                    "roots" = $roots,
                    "orbits" = $orbits
                WHERE "_row" = $row;
                """;
            updGraph.Parameters.AddWithValue("$sha256", sha256);
            updGraph.Parameters.AddWithValue("$roots", rootsJson);
            updGraph.Parameters.AddWithValue("$orbits", orbitsJson);
            updGraph.Parameters.AddWithValue("$row", targetGraphRowId);
            updGraph.ExecuteNonQuery();
        }
    }

    private static HashSet<int> ReadAllPassiveSkillGraphIds(SqliteConnection connection, SqliteTransaction tx)
    {
        var ids = new HashSet<int>();
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT \"PassiveSkillGraphId\" FROM \"PassiveSkills\" WHERE \"PassiveSkillGraphId\" > 0;";
        using SqliteDataReader r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (!r.IsDBNull(0))
            {
                ids.Add(r.GetInt32(0));
            }
        }

        return ids;
    }

    private static (string StatsJson, int[] StatValues) BuildStatVector(
        SqliteConnection connection,
        SqliteTransaction tx,
        bool hasStatsTable,
        PassiveSkillEffectInfo effect)
    {
        var statIndices = new List<int>(Math.Min(effect.Stats.Count, MaxStatSlots));
        var statValues = new int[MaxStatSlots];
        for (int i = 0; i < effect.Stats.Count && i < MaxStatSlots; i++)
        {
            PassiveStatValue stat = effect.Stats[i];
            int resolvedIndex = hasStatsTable
                ? ResolveStatRowIndex(connection, tx, stat.StatId, stat.StatRowIndex)
                : stat.StatRowIndex;
            statIndices.Add(resolvedIndex);
            statValues[i] = stat.Value;
        }

        return (JsonSerializer.Serialize(statIndices), statValues);
    }

    private void SnapshotStockGraphOnceLocked(string dbPath, GraphBackup snapshot)
    {
        BackupStore store = LoadBackupStoreLocked();
        if (!store.Graphs.TryGetValue(dbPath, out Dictionary<string, GraphBackup>? dbGraphs))
        {
            dbGraphs = new Dictionary<string, GraphBackup>(StringComparer.OrdinalIgnoreCase);
            store.Graphs[dbPath] = dbGraphs;
        }

        if (dbGraphs.TryAdd(snapshot.GraphName, snapshot))
        {
            SaveBackupStoreLocked(store);
        }
    }

    /// <summary>
    /// Restores every backed-up stock <c>PassiveSkills</c> row for the configured server DB
    /// inside an explicit <see cref="SqliteTransaction"/> with rollback on error and clears restored backup entries.
    /// </summary>
    /// <summary>
    /// Removes a previously inserted passive skill row (tracked in <see cref="BackupStore.InsertedRows"/>)
    /// from the configured server SQLite DB by <paramref name="passiveSkillGraphId"/>. Used when undoing
    /// a sandbox recipe such as <c>create_custom_keystone</c> so undone node IDs do not linger in <c>client.db</c>.
    /// </summary>
    public ServerPassiveResetResult DeleteInsertedPassiveRowByGraphId(int passiveSkillGraphId)
    {
        if (!IsConfigured || ServerDbPath is null)
        {
            return new ServerPassiveResetResult(Attempted: false, Restored: false, RowsRestored: 0, Message: "Server DB is not configured.");
        }

        if (!File.Exists(ServerDbPath))
        {
            return new ServerPassiveResetResult(Attempted: false, Restored: false, RowsRestored: 0, Message: $"Server DB not found at '{ServerDbPath}'.");
        }

        lock (_gate)
        {
            BackupStore store = LoadBackupStoreLocked();
            try
            {
                var csb = new SqliteConnectionStringBuilder
                {
                    DataSource = ServerDbPath,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false,
                    DefaultTimeout = 5,
                };
                using var connection = new SqliteConnection(csb.ToString());
                connection.Open();

                int? rowIndex = null;
                using (SqliteCommand lookupCmd = connection.CreateCommand())
                {
                    lookupCmd.CommandText = "SELECT \"_row\" FROM \"PassiveSkills\" WHERE \"PassiveSkillGraphId\" = $gid LIMIT 1;";
                    lookupCmd.Parameters.AddWithValue("$gid", passiveSkillGraphId);
                    object? val = lookupCmd.ExecuteScalar();
                    if (val is not null && val != DBNull.Value)
                    {
                        rowIndex = Convert.ToInt32(val, CultureInfo.InvariantCulture);
                    }
                }

                if (!rowIndex.HasValue)
                {
                    return new ServerPassiveResetResult(Attempted: true, Restored: true, RowsRestored: 0, Message: $"No server DB row for PassiveSkillGraphId={passiveSkillGraphId}.");
                }

                if (!store.InsertedRows.TryGetValue(ServerDbPath, out HashSet<int>? insertedRows)
                    || !insertedRows.Contains(rowIndex.Value))
                {
                    return new ServerPassiveResetResult(
                        Attempted: true,
                        Restored: false,
                        RowsRestored: 0,
                        Message: $"Row {rowIndex.Value} (graph ID {passiveSkillGraphId}) is not tracked as an editor-inserted row; skipped delete.");
                }

                int deleted;
                using (SqliteCommand deleteCmd = connection.CreateCommand())
                {
                    deleteCmd.CommandText = "DELETE FROM \"PassiveSkills\" WHERE \"_row\" = $rowIndex AND \"PassiveSkillGraphId\" = $gid;";
                    deleteCmd.Parameters.AddWithValue("$rowIndex", rowIndex.Value);
                    deleteCmd.Parameters.AddWithValue("$gid", passiveSkillGraphId);
                    deleted = deleteCmd.ExecuteNonQuery();
                }

                insertedRows.Remove(rowIndex.Value);
                if (insertedRows.Count == 0)
                {
                    store.InsertedRows.Remove(ServerDbPath);
                }

                SaveBackupStoreLocked(store);
                return new ServerPassiveResetResult(
                    Attempted: true,
                    Restored: true,
                    RowsRestored: deleted,
                    Message: $"Removed undone inserted PassiveSkills row {rowIndex.Value} (graph ID {passiveSkillGraphId}) from server DB.");
            }
            catch (Exception ex)
            {
                return new ServerPassiveResetResult(
                    Attempted: true,
                    Restored: false,
                    RowsRestored: 0,
                    Message: $"Failed to remove inserted PassiveSkills row for graph ID {passiveSkillGraphId}: {ex.Message}");
            }
        }
    }

    public ServerPassiveResetResult RestoreStockRows()
    {
        if (!IsConfigured || ServerDbPath is null)
        {
            return new ServerPassiveResetResult(
                Attempted: false,
                Restored: false,
                RowsRestored: 0,
                Message: "Server DB is not configured.");
        }

        lock (_gate)
        {
            BackupStore store = LoadBackupStoreLocked();
            store.Databases.TryGetValue(ServerDbPath, out Dictionary<int, PassiveRowBackup>? backedUpRows);
            store.InsertedRows.TryGetValue(ServerDbPath, out HashSet<int>? insertedRows);
            if ((backedUpRows is null || backedUpRows.Count == 0) && (insertedRows is null || insertedRows.Count == 0))
            {
                return new ServerPassiveResetResult(
                    Attempted: true,
                    Restored: true,
                    RowsRestored: 0,
                    Message: "No modified server DB passive rows to restore.");
            }

            if (!File.Exists(ServerDbPath))
            {
                return new ServerPassiveResetResult(
                    Attempted: true,
                    Restored: false,
                    RowsRestored: 0,
                    Message: $"Server DB file not found at '{ServerDbPath}'.");
            }

            try
            {
                using var connection = OpenConnection(ServerDbPath);
                if (!RunQuickCheck(connection, out string preCheckMsg))
                {
                    return new ServerPassiveResetResult(
                        Attempted: true,
                        Restored: false,
                        RowsRestored: 0,
                        Message: $"Server DB failed pre-restore PRAGMA quick_check: {preCheckMsg}");
                }

                using SqliteTransaction tx = connection.BeginTransaction();

                try
                {
                    int restored = 0;
                    if (backedUpRows is not null)
                    {
                        foreach (PassiveRowBackup row in backedUpRows.Values.OrderBy(static r => r.RowIndex))
                        {
                            using SqliteCommand restoreCmd = connection.CreateCommand();
                            restoreCmd.Transaction = tx;
                            restoreCmd.CommandText = """
                                UPDATE "PassiveSkills"
                                SET "Name" = $name,
                                    "Stats" = $stats,
                                    "Stat1Value" = $v1,
                                    "Stat2Value" = $v2,
                                    "Stat3Value" = $v3,
                                    "Stat4Value" = $v4,
                                    "Stat5Value" = $v5
                                WHERE "_row" = $rowIndex;
                                """;
                            restoreCmd.Parameters.AddWithValue("$name", (object?)row.Name ?? DBNull.Value);
                            restoreCmd.Parameters.AddWithValue("$stats", (object?)row.Stats ?? DBNull.Value);
                            restoreCmd.Parameters.AddWithValue("$v1", (object?)row.Stat1Value ?? DBNull.Value);
                            restoreCmd.Parameters.AddWithValue("$v2", (object?)row.Stat2Value ?? DBNull.Value);
                            restoreCmd.Parameters.AddWithValue("$v3", (object?)row.Stat3Value ?? DBNull.Value);
                            restoreCmd.Parameters.AddWithValue("$v4", (object?)row.Stat4Value ?? DBNull.Value);
                            restoreCmd.Parameters.AddWithValue("$v5", (object?)row.Stat5Value ?? DBNull.Value);
                            restoreCmd.Parameters.AddWithValue("$rowIndex", row.RowIndex);
                            restored += restoreCmd.ExecuteNonQuery();
                        }
                    }

                    if (insertedRows is not null)
                    {
                        foreach (int insertedRow in insertedRows.OrderByDescending(static r => r))
                        {
                            using SqliteCommand deleteCmd = connection.CreateCommand();
                            deleteCmd.Transaction = tx;
                            deleteCmd.CommandText = "DELETE FROM \"PassiveSkills\" WHERE \"_row\" = $rowIndex;";
                            deleteCmd.Parameters.AddWithValue("$rowIndex", insertedRow);
                            restored += deleteCmd.ExecuteNonQuery();
                        }
                    }

                    tx.Commit();

                    store.Databases.Remove(ServerDbPath);
                    store.InsertedRows.Remove(ServerDbPath);
                    SaveBackupStoreLocked(store);

                    if (!RunQuickCheck(connection, out string postRestoreMsg))
                    {
                        return new ServerPassiveResetResult(
                            Attempted: true,
                            Restored: false,
                            RowsRestored: restored,
                            Message: $"Server DB post-restore PRAGMA quick_check failed: {postRestoreMsg}");
                    }

                    return new ServerPassiveResetResult(
                        Attempted: true,
                        Restored: true,
                        RowsRestored: restored,
                        Message: $"Restored {restored} stock PassiveSkills row(s) in server DB.");
                }
                catch
                {
                    try { tx.Rollback(); } catch { /* ignore rollback error */ }
                    throw;
                }
            }
            catch (Exception ex)
            {
                return new ServerPassiveResetResult(
                    Attempted: true,
                    Restored: false,
                    RowsRestored: 0,
                    Message: $"Server DB restore failed: {ex.Message}");
            }
        }
    }

    private static SqliteConnection OpenConnection(string dbPath)
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 5,
        };
        var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        return conn;
    }

    private static bool TableExists(SqliteConnection connection, SqliteTransaction tx, string tableName)
    {
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
        cmd.Parameters.AddWithValue("$name", tableName);
        return cmd.ExecuteScalar() is not null;
    }

    private static int ResolveStatRowIndex(SqliteConnection connection, SqliteTransaction tx, string statId, int fallbackRowIndex)
    {
        if (string.IsNullOrWhiteSpace(statId))
        {
            return fallbackRowIndex;
        }

        using (SqliteCommand exactCmd = connection.CreateCommand())
        {
            exactCmd.Transaction = tx;
            exactCmd.CommandText = "SELECT \"_row\" FROM \"Stats\" WHERE \"Id\" = $id LIMIT 1;";
            exactCmd.Parameters.AddWithValue("$id", statId.Trim());
            object? val = exactCmd.ExecuteScalar();
            if (val is not null and not DBNull)
            {
                return Convert.ToInt32(val, CultureInfo.InvariantCulture);
            }
        }

        using (SqliteCommand ciCmd = connection.CreateCommand())
        {
            ciCmd.Transaction = tx;
            ciCmd.CommandText = "SELECT \"_row\" FROM \"Stats\" WHERE \"Id\" = $id COLLATE NOCASE LIMIT 1;";
            ciCmd.Parameters.AddWithValue("$id", statId.Trim());
            object? val = ciCmd.ExecuteScalar();
            if (val is not null and not DBNull)
            {
                return Convert.ToInt32(val, CultureInfo.InvariantCulture);
            }
        }

        return fallbackRowIndex;
    }

    private static List<PassiveRowBackup> ReadRowsByGraphId(SqliteConnection connection, SqliteTransaction tx, int graphId)
    {
        var rows = new List<PassiveRowBackup>();
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT "_row", "PassiveSkillGraphId", "Name", "Stats",
                   "Stat1Value", "Stat2Value", "Stat3Value", "Stat4Value", "Stat5Value"
            FROM "PassiveSkills"
            WHERE "PassiveSkillGraphId" = $graphId
            ORDER BY "_row";
            """;
        cmd.Parameters.AddWithValue("$graphId", graphId);

        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new PassiveRowBackup
            {
                RowIndex = reader.GetInt32(0),
                PassiveSkillGraphId = reader.IsDBNull(1) ? graphId : reader.GetInt32(1),
                Name = reader.IsDBNull(2) ? null : reader.GetString(2),
                Stats = reader.IsDBNull(3) ? null : reader.GetString(3),
                Stat1Value = reader.IsDBNull(4) ? null : reader.GetInt32(4),
                Stat2Value = reader.IsDBNull(5) ? null : reader.GetInt32(5),
                Stat3Value = reader.IsDBNull(6) ? null : reader.GetInt32(6),
                Stat4Value = reader.IsDBNull(7) ? null : reader.GetInt32(7),
                Stat5Value = reader.IsDBNull(8) ? null : reader.GetInt32(8),
            });
        }

        return rows;
    }

    private static int InsertClonedPassiveRow(
        SqliteConnection connection,
        SqliteTransaction tx,
        PassiveSkillEffectInfo effect,
        string statsJson,
        int[] statValues,
        bool isAtlas = false)
    {
        var columns = new List<string>();
        using (SqliteCommand colCmd = connection.CreateCommand())
        {
            colCmd.Transaction = tx;
            colCmd.CommandText = "PRAGMA table_info(\"PassiveSkills\");";
            using SqliteDataReader reader = colCmd.ExecuteReader();
            while (reader.Read())
            {
                columns.Add(reader.GetString(1));
            }
        }

        if (columns.Count == 0)
        {
            return -1;
        }

        int templateRow = -1;
        using (SqliteCommand tmplCmd = connection.CreateCommand())
        {
            tmplCmd.Transaction = tx;
            tmplCmd.CommandText = "SELECT \"_row\" FROM \"PassiveSkills\" WHERE \"PassiveSkillGraphId\" > 0 ORDER BY \"_row\" LIMIT 1;";
            object? val = tmplCmd.ExecuteScalar();
            if (val is not null and not DBNull)
            {
                templateRow = Convert.ToInt32(val, CultureInfo.InvariantCulture);
            }
        }

        if (templateRow < 0)
        {
            return -1;
        }

        int nextRowIndex;
        using (SqliteCommand maxCmd = connection.CreateCommand())
        {
            maxCmd.Transaction = tx;
            maxCmd.CommandText = "SELECT COALESCE(MAX(\"_row\"), -1) + 1 FROM \"PassiveSkills\";";
            nextRowIndex = Convert.ToInt32(maxCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        bool isKeystone = string.Equals(effect.Role, "Keystone", StringComparison.OrdinalIgnoreCase);
        bool isNotable = string.Equals(effect.Role, "Notable", StringComparison.OrdinalIgnoreCase);
        bool isJewelSocket = string.Equals(effect.Role, "JewelSocket", StringComparison.OrdinalIgnoreCase);

        string effectiveId = !string.IsNullOrWhiteSpace(effect.Id)
            ? effect.Id
            : isAtlas
                ? $"atlas_custom_passive_{effect.PassiveSkillGraphId}"
                : $"custom_passive_{effect.PassiveSkillGraphId}";

        var colList = new List<string>(columns.Count);
        var selectList = new List<string>(columns.Count);
        foreach (string col in columns)
        {
            string quoted = $"\"{col.Replace("\"", "\"\"")}\"";
            colList.Add(quoted);
            selectList.Add(col switch
            {
                "_row" => "$newRow",
                "Id" => "$id",
                "PassiveSkillGraphId" => "$graphId",
                "Name" => "$name",
                "Stats" => "$stats",
                "Stat1Value" => "$v1",
                "Stat2Value" => "$v2",
                "Stat3Value" => "$v3",
                "Stat4Value" => "$v4",
                "Stat5Value" => "$v5",
                "IsKeystone" => isKeystone ? "1" : "0",
                "IsNotable" => isNotable ? "1" : "0",
                "IsJewelSocket" => isJewelSocket ? "1" : "0",
                "Characters" or "ReminderStrings" or "PassiveSkillBuffs" or "StatsHardmode" or "BuffsHardmode" => "'[]'",
                "AscendancyKey" or "DescendancyKey" or "MasteryGroup" or "AtlasGroup" or "AchievementItem"
                    or "GrantedEffectsPerLevel" or "GrantedEffectsPerLevelHardmode" or "BrequelSubTree" => "NULL",
                "IsJustIcon" or "IsAscendancyStartingNode" or "IsMultipleChoice" or "IsMultipleChoiceOption"
                    or "IsAnointmentOnly" or "__col26" or "IsExpansion" or "IsProxyPassive"
                    or "SkillPointsGranted" or "SkillPointsGrantedHardmode" or "HasHardmodeAlternate"
                    or "IsAtlasWormhole" or "IsBrequelStartingNode" or "IsBrequelWomb" => "0",
                _ => quoted,
            });
        }

        using SqliteCommand insertCmd = connection.CreateCommand();
        insertCmd.Transaction = tx;
        insertCmd.CommandText =
            $"INSERT INTO \"PassiveSkills\" ({string.Join(", ", colList)}) " +
            $"SELECT {string.Join(", ", selectList)} FROM \"PassiveSkills\" WHERE \"_row\" = $templateRow;";
        insertCmd.Parameters.AddWithValue("$newRow", nextRowIndex);
        insertCmd.Parameters.AddWithValue("$id", effectiveId);
        insertCmd.Parameters.AddWithValue("$graphId", (int)effect.PassiveSkillGraphId);
        insertCmd.Parameters.AddWithValue("$name", effect.Name ?? string.Empty);
        insertCmd.Parameters.AddWithValue("$stats", statsJson);
        insertCmd.Parameters.AddWithValue("$v1", statValues[0]);
        insertCmd.Parameters.AddWithValue("$v2", statValues[1]);
        insertCmd.Parameters.AddWithValue("$v3", statValues[2]);
        insertCmd.Parameters.AddWithValue("$v4", statValues[3]);
        insertCmd.Parameters.AddWithValue("$v5", statValues[4]);
        insertCmd.Parameters.AddWithValue("$templateRow", templateRow);
        insertCmd.ExecuteNonQuery();

        return nextRowIndex;
    }

    private void RecordInsertedRowLocked(string dbPath, int rowIndex)
    {
        BackupStore store = LoadBackupStoreLocked();
        if (!store.InsertedRows.TryGetValue(dbPath, out HashSet<int>? set))
        {
            set = new HashSet<int>();
            store.InsertedRows[dbPath] = set;
        }

        if (set.Add(rowIndex))
        {
            SaveBackupStoreLocked(store);
        }
    }

    private void SnapshotStockRowsOnceLocked(string dbPath, List<PassiveRowBackup> rows)
    {
        BackupStore store = LoadBackupStoreLocked();
        if (!store.Databases.TryGetValue(dbPath, out Dictionary<int, PassiveRowBackup>? dbBackups))
        {
            dbBackups = new Dictionary<int, PassiveRowBackup>();
            store.Databases[dbPath] = dbBackups;
        }

        bool changed = false;
        foreach (PassiveRowBackup row in rows)
        {
            if (dbBackups.TryAdd(row.RowIndex, row))
            {
                changed = true;
            }
        }

        if (changed)
        {
            SaveBackupStoreLocked(store);
        }
    }

    private BackupStore LoadBackupStoreLocked()
    {
        if (!File.Exists(_backupFilePath))
        {
            return new BackupStore();
        }

        try
        {
            string json = File.ReadAllText(_backupFilePath, Encoding.UTF8);
            BackupStore? parsed = JsonSerializer.Deserialize<BackupStore>(json, BackupJsonOptions);
            if (parsed is not null)
            {
                var normalized = new BackupStore();
                if (parsed.Databases is not null)
                {
                    foreach (KeyValuePair<string, Dictionary<int, PassiveRowBackup>> kv in parsed.Databases)
                    {
                        normalized.Databases[kv.Key] = kv.Value ?? new Dictionary<int, PassiveRowBackup>();
                    }
                }

                if (parsed.InsertedRows is not null)
                {
                    foreach (KeyValuePair<string, HashSet<int>> kv in parsed.InsertedRows)
                    {
                        normalized.InsertedRows[kv.Key] = kv.Value ?? new HashSet<int>();
                    }
                }

                if (parsed.Graphs is not null)
                {
                    foreach (KeyValuePair<string, Dictionary<string, GraphBackup>> kv in parsed.Graphs)
                    {
                        normalized.Graphs[kv.Key] = kv.Value is not null
                            ? new Dictionary<string, GraphBackup>(kv.Value, StringComparer.OrdinalIgnoreCase)
                            : new Dictionary<string, GraphBackup>(StringComparer.OrdinalIgnoreCase);
                    }
                }

                return normalized;
            }
        }
        catch (JsonException)
        {
            // Corrupted backup file; start clean rather than crashing.
        }

        return new BackupStore();
    }

    private void SaveBackupStoreLocked(BackupStore store)
    {
        string? dir = Path.GetDirectoryName(_backupFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(store, BackupJsonOptions);
        string tmpPath = $"{_backupFilePath}.tmp.{Guid.NewGuid():N}";
        try
        {
            EditorWorkspace.WriteAndFlushFile(tmpPath, payload);
            File.Move(tmpPath, _backupFilePath, overwrite: true);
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
