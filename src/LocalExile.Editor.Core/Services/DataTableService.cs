using System.Text.RegularExpressions;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Transactions;
using Microsoft.Data.Sqlite;

namespace LocalExile.Editor.Core.Services;

public sealed record DatColumnInfo(string Name, string Type, bool IsArray, bool IsUnique, string? ReferenceTable);

public sealed record DatInspectResult(
    string VirtualPath,
    string Source,
    string TableName,
    bool SchemaMatched,
    int RowCount,
    int RowStride,
    int VariableSectionBytes,
    IReadOnlyList<DatColumnInfo> Columns,
    IReadOnlyList<Dictionary<string, object?>> Rows);

public sealed record SqliteColumnInfo(string Name, string Type, bool NotNull, bool PrimaryKey);

public sealed record SqliteTableInfo(string Name, long RowCount, IReadOnlyList<SqliteColumnInfo> Columns);

public sealed record SqliteSchemaResult(string VirtualPath, IReadOnlyList<SqliteTableInfo> Tables);

public sealed record SqliteQueryResult(
    string VirtualPath,
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<object?>> Rows,
    bool Truncated);

public sealed record SqliteStageResult(
    string VirtualPath,
    bool DryRun,
    int RowsAffected);

public sealed partial class DataTableService
{
    private readonly DocumentSession _session;

    [GeneratedRegex(@"\b(ATTACH|DETACH|VACUUM|PRAGMA|LOAD_EXTENSION)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DangerousSqlRegex();

    [GeneratedRegex(@"\bDROP\s+(TABLE|VIEW|INDEX|TRIGGER)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DropSqlRegex();

    [GeneratedRegex(@"\b(INSERT|UPDATE|DELETE|REPLACE|CREATE|ALTER|DROP|BEGIN|COMMIT|ROLLBACK|SAVEPOINT|RELEASE|REINDEX)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MutatingSqlRegex();

    public DataTableService(DocumentSession session) => _session = session;

    public DatInspectResult InspectDat(string virtualPath, string? tableName = null, int offset = 0, int limit = 50, string? filter = null)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        byte[] bytes = _session.Workspace.ReadBytes(canonical, out string source);
        bool isUtf32 = canonical.EndsWith(".datcl64", StringComparison.OrdinalIgnoreCase);
        Dat64Table table = Dat64Table.Parse(bytes, utf32Strings: isUtf32);

        string resolvedName = !string.IsNullOrWhiteSpace(tableName)
            ? tableName
            : Path.GetFileNameWithoutExtension(canonical);

        Dat64SchemaRegistry.LoadDefault329().Tables.TryGetValue(resolvedName, out Dat64TableSchema? schema);
        bool schemaMatched = schema is not null && (table.RowCount == 0 || schema.RowStride == table.RowStride);

        var columns = new List<DatColumnInfo>();
        var rows = new List<Dictionary<string, object?>>();
        int start = Math.Max(0, offset);
        int max = Math.Clamp(limit, 1, 500);

        if (schemaMatched && schema is not null)
        {
            foreach (Dat64ColumnSchema col in schema.Columns)
            {
                columns.Add(new DatColumnInfo(col.Name, col.Type.ToString(), col.IsArray, col.IsUnique, col.ReferenceTable));
            }

            for (int r = start; r < table.RowCount && rows.Count < max; r++)
            {
                var rowObj = new Dictionary<string, object?>(schema.Columns.Count + 1)
                {
                    ["__rowIndex"] = r,
                };

                bool matches = string.IsNullOrWhiteSpace(filter);
                foreach (Dat64ColumnSchema col in schema.Columns)
                {
                    object? val = ReadCellSafe(table, r, col);
                    rowObj[col.Name] = val;
                    if (!matches && val is not null && val.ToString()!.Contains(filter!, StringComparison.OrdinalIgnoreCase))
                    {
                        matches = true;
                    }
                }

                if (matches)
                {
                    rows.Add(rowObj);
                }
            }
        }
        else
        {
            for (int r = start; r < table.RowCount && rows.Count < max; r++)
            {
                ReadOnlySpan<byte> span = table.GetRowSpan(r);
                int previewLen = Math.Min(span.Length, 32);
                rows.Add(new Dictionary<string, object?>
                {
                    ["__rowIndex"] = r,
                    ["rawHex"] = Convert.ToHexString(span[..previewLen]),
                });
            }
        }

        return new DatInspectResult(
            canonical,
            source,
            resolvedName,
            schemaMatched,
            table.RowCount,
            table.RowStride,
            table.VariableSection.Length,
            columns,
            rows);
    }

    public SqliteSchemaResult GetSqliteSchema(string virtualPath)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        string fullPath = _session.Workspace.ResolveWorkspaceFullPath(canonical);
        if (!File.Exists(fullPath))
        {
            throw new EditorException(EditorErrorCodes.NotFound, $"SQLite database not found in workspace: '{canonical}'.");
        }

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadOnly,
        };

        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();

        var tableNames = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type IN ('table', 'view') AND name NOT LIKE 'sqlite_%' ORDER BY name;";
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                tableNames.Add(reader.GetString(0));
            }
        }

        var tables = new List<SqliteTableInfo>(tableNames.Count);
        foreach (string name in tableNames)
        {
            string quoted = $"\"{name.Replace("\"", "\"\"")}\"";
            var cols = new List<SqliteColumnInfo>();
            using (var colCmd = conn.CreateCommand())
            {
                colCmd.CommandText = $"PRAGMA table_info({quoted});";
                using SqliteDataReader reader = colCmd.ExecuteReader();
                while (reader.Read())
                {
                    cols.Add(new SqliteColumnInfo(
                        reader.GetString(1),
                        reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                        reader.GetInt32(3) != 0,
                        reader.GetInt32(5) != 0));
                }
            }

            long rowCount = 0;
            using (var cntCmd = conn.CreateCommand())
            {
                cntCmd.CommandText = $"SELECT COUNT(*) FROM {quoted};";
                object? scalar = cntCmd.ExecuteScalar();
                if (scalar is long l) rowCount = l;
            }

            tables.Add(new SqliteTableInfo(name, rowCount, cols));
        }

        return new SqliteSchemaResult(canonical, tables);
    }

    public SqliteQueryResult QuerySqlite(string virtualPath, string sql, int limit = 200)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "SQL query must not be empty.");
        }

        string stripped = StripSqlCommentsAndStrings(sql);
        if (DangerousSqlRegex().IsMatch(stripped) || MutatingSqlRegex().IsMatch(stripped))
        {
            throw new EditorException(
                EditorErrorCodes.SqlUnsafe,
                "Only read-only SELECT/WITH/EXPLAIN queries are allowed in sqlite_query.");
        }

        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        string fullPath = _session.Workspace.ResolveWorkspaceFullPath(canonical);
        if (!File.Exists(fullPath))
        {
            throw new EditorException(EditorErrorCodes.NotFound, $"SQLite database not found in workspace: '{canonical}'.");
        }

        int maxRows = Math.Clamp(limit, 1, 2000);
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadOnly,
        };

        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using SqliteDataReader reader = cmd.ExecuteReader();

        var columns = new List<string>(reader.FieldCount);
        for (int i = 0; i < reader.FieldCount; i++)
        {
            columns.Add(reader.GetName(i));
        }

        var rows = new List<IReadOnlyList<object?>>();
        bool truncated = false;
        while (reader.Read())
        {
            if (rows.Count >= maxRows)
            {
                truncated = true;
                break;
            }

            var row = new object?[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
            {
                object val = reader.GetValue(i);
                row[i] = val is DBNull ? null : val is byte[] blob ? Convert.ToBase64String(blob) : val;
            }

            rows.Add(row);
        }

        return new SqliteQueryResult(canonical, columns, rows, truncated);
    }

    public AssetOperationResult<SqliteStageResult> StageSqlite(string virtualPath, string sql, bool dryRun = true)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "SQL script must not be empty.");
        }

        string stripped = StripSqlCommentsAndStrings(sql);
        if (DangerousSqlRegex().IsMatch(stripped) || DropSqlRegex().IsMatch(stripped))
        {
            return AssetOperationResult<SqliteStageResult>.Failure(
                EditorErrorCodes.SqlUnsafe,
                "SQL statement violates safety denylist (ATTACH/DETACH/VACUUM/PRAGMA/load_extension/DROP forbidden).",
                dryRun: dryRun);
        }

        if (!dryRun)
        {
            _session.Workspace.EnsureWritesAllowed();
        }

        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        string fullPath = _session.Workspace.ResolveWorkspaceFullPath(canonical);
        if (!File.Exists(fullPath))
        {
            throw new EditorException(EditorErrorCodes.NotFound, $"SQLite database not found in workspace: '{canonical}'.");
        }

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWrite,
        };

        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        using SqliteTransaction tx = conn.BeginTransaction();
        int affected;
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            affected = cmd.ExecuteNonQuery();

            if (dryRun)
            {
                tx.Rollback();
            }
            else
            {
                tx.Commit();
            }
        }
        catch (SqliteException ex)
        {
            try { tx.Rollback(); } catch { /* ignore */ }
            return AssetOperationResult<SqliteStageResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"SQLite execution failed: {ex.Message}",
                [new EditorDiagnostic("SQL001", "error", canonical, "sql", ex.Message)],
                dryRun: dryRun);
        }

        return AssetOperationResult<SqliteStageResult>.Success(
            new SqliteStageResult(canonical, dryRun, affected),
            dryRun: dryRun,
            mutated: dryRun ? [] : [canonical]);
    }

    private static string StripSqlCommentsAndStrings(string sql)
    {
        // Remove single-quoted literals and -- / /* */ comments so keyword checks don't false-positive on data strings.
        string noStrings = Regex.Replace(sql, @"'(?:''|[^'])*'", "''");
        string noLineComments = Regex.Replace(noStrings, @"--[^\r\n]*", " ");
        return Regex.Replace(noLineComments, @"/\*[\s\S]*?\*/", " ");
    }

    private static object? ReadCellSafe(Dat64Table table, int row, Dat64ColumnSchema col)
    {
        try
        {
            if (col.IsArray || col.IsInterval)
            {
                return $"<{col.Type}[...]>";
            }

            return col.Type switch
            {
                Dat64ColumnType.Bool => table.ReadBool(row, col.Offset),
                Dat64ColumnType.I8 => table.ReadSByte(row, col.Offset),
                Dat64ColumnType.U8 => table.ReadByte(row, col.Offset),
                Dat64ColumnType.I16 => table.ReadInt16(row, col.Offset),
                Dat64ColumnType.U16 => table.ReadUInt16(row, col.Offset),
                Dat64ColumnType.I32 => table.ReadInt32(row, col.Offset),
                Dat64ColumnType.U32 => table.ReadUInt32(row, col.Offset),
                Dat64ColumnType.I64 => table.ReadInt64(row, col.Offset),
                Dat64ColumnType.U64 => table.ReadUInt64(row, col.Offset),
                Dat64ColumnType.F32 => table.ReadSingle(row, col.Offset),
                Dat64ColumnType.F64 => table.ReadDouble(row, col.Offset),
                Dat64ColumnType.String => table.ReadString(row, col.Offset),
                Dat64ColumnType.Row => table.ReadRow(row, col.Offset),
                Dat64ColumnType.ForeignRow => table.ReadForeignRow(row, col.Offset),
                Dat64ColumnType.EnumRow => table.ReadEnumRow(row, col.Offset),
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }
}
