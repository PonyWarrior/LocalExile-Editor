using System.Globalization;
using System.Text;
using System.Text.Json;
using LocalExile.Editor.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace LocalExile.Editor.Core.Services;

public sealed record ServerPassiveSyncResult(
    bool Attempted,
    bool Synced,
    int RowsUpdated,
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

    public bool HasBackups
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

    /// <summary>
    /// Snapshots original stock row(s) for <see cref="PassiveSkillEffectInfo.PassiveSkillGraphId"/> once
    /// and updates <c>PassiveSkills</c> (<c>Name</c>, <c>Stats</c>, <c>Stat1Value..Stat5Value</c>)
    /// inside an atomic <c>BEGIN IMMEDIATE ... COMMIT</c> transaction.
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
                using var beginCmd = connection.CreateCommand();
                beginCmd.CommandText = "BEGIN IMMEDIATE;";
                beginCmd.ExecuteNonQuery();

                try
                {
                    if (!TableExists(connection, "PassiveSkills"))
                    {
                        ExecuteSimple(connection, "ROLLBACK;");
                        return new ServerPassiveSyncResult(
                            Attempted: true,
                            Synced: false,
                            RowsUpdated: 0,
                            Message: "Table 'PassiveSkills' does not exist in server DB.");
                    }

                    List<PassiveRowBackup> existingRows = ReadRowsByGraphId(connection, (int)effect.PassiveSkillGraphId);
                    bool hasStatsTable = TableExists(connection, "Stats");
                    var statIndices = new List<int>(Math.Min(effect.Stats.Count, MaxStatSlots));
                    var statValues = new int[MaxStatSlots];

                    for (int i = 0; i < effect.Stats.Count && i < MaxStatSlots; i++)
                    {
                        PassiveStatValue stat = effect.Stats[i];
                        int resolvedIndex = hasStatsTable
                            ? ResolveStatRowIndex(connection, stat.StatId, stat.StatRowIndex)
                            : stat.StatRowIndex;
                        statIndices.Add(resolvedIndex);
                        statValues[i] = stat.Value;
                    }

                    string statsJson = JsonSerializer.Serialize(statIndices);

                    if (existingRows.Count == 0)
                    {
                        if (!allowInsert)
                        {
                            ExecuteSimple(connection, "ROLLBACK;");
                            return new ServerPassiveSyncResult(
                                Attempted: true,
                                Synced: false,
                                RowsUpdated: 0,
                                Message: $"No PassiveSkills row found in server DB for PassiveSkillGraphId {effect.PassiveSkillGraphId}.");
                        }

                        int insertedRowIndex = InsertClonedPassiveRow(connection, effect, statsJson, statValues);
                        if (insertedRowIndex < 0)
                        {
                            ExecuteSimple(connection, "ROLLBACK;");
                            return new ServerPassiveSyncResult(
                                Attempted: true,
                                Synced: false,
                                RowsUpdated: 0,
                                Message: $"No PassiveSkills row found in server DB for PassiveSkillGraphId {effect.PassiveSkillGraphId} and no template row available to clone.");
                        }

                        RecordInsertedRowLocked(ServerDbPath, insertedRowIndex);
                        ExecuteSimple(connection, "COMMIT;");
                        return new ServerPassiveSyncResult(
                            Attempted: true,
                            Synced: true,
                            RowsUpdated: 1,
                            Message: $"Inserted custom PassiveSkills row #{insertedRowIndex} in server DB (GraphId #{effect.PassiveSkillGraphId}).");
                    }

                    SnapshotStockRowsOnceLocked(ServerDbPath, existingRows);

                    int updated;
                    using (SqliteCommand updateCmd = connection.CreateCommand())
                    {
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

                    ExecuteSimple(connection, "COMMIT;");
                    return new ServerPassiveSyncResult(
                        Attempted: true,
                        Synced: true,
                        RowsUpdated: updated,
                        Message: $"Synced {updated} PassiveSkills row(s) in server DB (GraphId #{effect.PassiveSkillGraphId}).");
                }
                catch
                {
                    try { ExecuteSimple(connection, "ROLLBACK;"); } catch { /* ignore rollback error */ }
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
    /// Restores every backed-up stock <c>PassiveSkills</c> row for the configured server DB
    /// inside an atomic <c>BEGIN IMMEDIATE ... COMMIT</c> transaction and clears restored backup entries.
    /// </summary>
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
                using var beginCmd = connection.CreateCommand();
                beginCmd.CommandText = "BEGIN IMMEDIATE;";
                beginCmd.ExecuteNonQuery();

                try
                {
                    int restored = 0;
                    if (backedUpRows is not null)
                    {
                        foreach (PassiveRowBackup row in backedUpRows.Values.OrderBy(static r => r.RowIndex))
                        {
                            using SqliteCommand restoreCmd = connection.CreateCommand();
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
                            deleteCmd.CommandText = "DELETE FROM \"PassiveSkills\" WHERE \"_row\" = $rowIndex;";
                            deleteCmd.Parameters.AddWithValue("$rowIndex", insertedRow);
                            restored += deleteCmd.ExecuteNonQuery();
                        }
                    }

                    ExecuteSimple(connection, "COMMIT;");

                    store.Databases.Remove(ServerDbPath);
                    store.InsertedRows.Remove(ServerDbPath);
                    SaveBackupStoreLocked(store);

                    return new ServerPassiveResetResult(
                        Attempted: true,
                        Restored: true,
                        RowsRestored: restored,
                        Message: $"Restored {restored} stock PassiveSkills row(s) in server DB.");
                }
                catch
                {
                    try { ExecuteSimple(connection, "ROLLBACK;"); } catch { /* ignore rollback error */ }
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

    private static void ExecuteSimple(SqliteConnection connection, string sql)
    {
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static bool TableExists(SqliteConnection connection, string tableName)
    {
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
        cmd.Parameters.AddWithValue("$name", tableName);
        return cmd.ExecuteScalar() is not null;
    }

    private static int ResolveStatRowIndex(SqliteConnection connection, string statId, int fallbackRowIndex)
    {
        if (string.IsNullOrWhiteSpace(statId))
        {
            return fallbackRowIndex;
        }

        using (SqliteCommand exactCmd = connection.CreateCommand())
        {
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

    private static List<PassiveRowBackup> ReadRowsByGraphId(SqliteConnection connection, int graphId)
    {
        var rows = new List<PassiveRowBackup>();
        using SqliteCommand cmd = connection.CreateCommand();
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
        PassiveSkillEffectInfo effect,
        string statsJson,
        int[] statValues)
    {
        var columns = new List<string>();
        using (SqliteCommand colCmd = connection.CreateCommand())
        {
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
            maxCmd.CommandText = "SELECT COALESCE(MAX(\"_row\"), -1) + 1 FROM \"PassiveSkills\";";
            nextRowIndex = Convert.ToInt32(maxCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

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
                "IsKeystone" or "IsNotable" or "IsJewelSocket" or "IsJustIcon" => "0",
                _ => quoted,
            });
        }

        using SqliteCommand insertCmd = connection.CreateCommand();
        insertCmd.CommandText =
            $"INSERT INTO \"PassiveSkills\" ({string.Join(", ", colList)}) " +
            $"SELECT {string.Join(", ", selectList)} FROM \"PassiveSkills\" WHERE \"_row\" = $templateRow;";
        insertCmd.Parameters.AddWithValue("$newRow", nextRowIndex);
        insertCmd.Parameters.AddWithValue("$id", string.IsNullOrWhiteSpace(effect.Id) ? $"custom_passive_{effect.PassiveSkillGraphId}" : effect.Id);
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
        string tmpPath = $"{_backupFilePath}.le-tmp.{Guid.NewGuid():N}";
        try
        {
            File.WriteAllBytes(tmpPath, payload);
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
