using System.Text;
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

    [GeneratedRegex(@"\b(ATTACH|DETACH|VACUUM|PRAGMA|LOAD_EXTENSION|BEGIN|COMMIT|END|ROLLBACK|SAVEPOINT|RELEASE)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DangerousSqlRegex();

    [GeneratedRegex(@"\bDROP\s+(TABLE|VIEW|INDEX|TRIGGER)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DropSqlRegex();

    [GeneratedRegex(@"\b(INSERT|UPDATE|DELETE|REPLACE|CREATE|ALTER|DROP|BEGIN|COMMIT|END|ROLLBACK|SAVEPOINT|RELEASE|REINDEX)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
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

        ValidateSqliteSidecars(canonical);

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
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

        string stripped = StripSqlCommentsAndLiterals(sql);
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

        ValidateSqliteSidecars(canonical);

        int maxRows = Math.Clamp(limit, 1, 2000);
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        };

        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        using (var pragmaCmd = conn.CreateCommand())
        {
            pragmaCmd.CommandText = "PRAGMA query_only = ON;";
            pragmaCmd.ExecuteNonQuery();
        }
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

    public static bool IsSafeStageSql(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return false;
        }

        string stripped = StripSqlCommentsAndLiterals(sql);
        return !DangerousSqlRegex().IsMatch(stripped) && !DropSqlRegex().IsMatch(stripped);
    }

    public AssetOperationResult<SqliteStageResult> StageSqlite(string virtualPath, string sql, bool dryRun = true)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "SQL script must not be empty.");
        }

        if (!IsSafeStageSql(sql))
        {
            return AssetOperationResult<SqliteStageResult>.Failure(
                EditorErrorCodes.SqlUnsafe,
                "SQL statement violates safety denylist (ATTACH/DETACH/VACUUM/PRAGMA/load_extension/DROP/transaction-control forbidden).",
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

        ValidateSqliteSidecars(canonical);

        if (dryRun)
        {
            return ExecuteStageSqliteCore(canonical, fullPath, sql, dryRun: true);
        }

        _session.Transactions.MutationSemaphore.Wait();
        try
        {
            ValidateSqliteSidecars(canonical);
            return ExecuteStageSqliteCore(canonical, fullPath, sql, dryRun: false);
        }
        finally
        {
            _session.Transactions.MutationSemaphore.Release();
        }
    }

    private void ValidateSqliteSidecars(string canonical)
    {
        foreach (string sidecar in (ReadOnlySpan<string>)["-wal", "-shm", "-journal"])
        {
            _ = _session.Workspace.ResolveWorkspaceFullPath(canonical + sidecar);
        }
    }

    private AssetOperationResult<SqliteStageResult> ExecuteStageSqliteCore(string canonical, string fullPath, string sql, bool dryRun)
    {
        string? tempDir = null;
        string targetPath = fullPath;
        if (dryRun)
        {
            // Never open a workspace database ReadWrite for dry-run; run against an isolated temp copy.
            tempDir = Path.Combine(Path.GetTempPath(), $"le-sqlite-dryrun-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            targetPath = Path.Combine(tempDir, Path.GetFileName(fullPath));
            File.Copy(fullPath, targetPath, overwrite: true);
            foreach (string sidecar in (ReadOnlySpan<string>)["-wal", "-shm", "-journal"])
            {
                string srcSidecar = _session.Workspace.ResolveWorkspaceFullPath(canonical + sidecar);
                if (File.Exists(srcSidecar))
                {
                    File.Copy(srcSidecar, targetPath + sidecar, overwrite: true);
                }
            }
        }

        try
        {
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = targetPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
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
                try
                {
                    tx.Rollback();
                }
                catch (Exception rbEx)
                {
                    return AssetOperationResult<SqliteStageResult>.Failure(
                        EditorErrorCodes.ValidationFailed,
                        $"SQLite execution failed ({ex.Message}) and rollback failed ({rbEx.Message}).",
                        [new EditorDiagnostic("SQL001", "error", canonical, "sql", ex.Message)],
                        dryRun: dryRun);
                }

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
        finally
        {
            if (tempDir is not null && Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort cleanup */ }
            }
        }
    }

    /// <summary>
    /// Single-pass character-by-character SQLite lexer stripping comments (<c>--...</c>, <c>/*...*/</c>)
    /// and quoted literals/identifiers (<c>'...'</c>, <c>"..."</c>, <c>`...`</c>, <c>[...]</c>) so apostrophes
    /// inside comments or comment markers inside quotes never desynchronize keyword checks.
    /// </summary>
    public static string StripSqlCommentsAndLiterals(string sql)
    {
        var sb = new StringBuilder(sql.Length);
        int i = 0;
        int len = sql.Length;

        while (i < len)
        {
            char c = sql[i];

            // Line comment: -- ... \n
            if (c == '-' && i + 1 < len && sql[i + 1] == '-')
            {
                i += 2;
                while (i < len && sql[i] != '\n' && sql[i] != '\r')
                {
                    i++;
                }

                sb.Append(' ');
                continue;
            }

            // Block comment: /* ... */
            if (c == '/' && i + 1 < len && sql[i + 1] == '*')
            {
                i += 2;
                while (i < len)
                {
                    if (sql[i] == '*' && i + 1 < len && sql[i + 1] == '/')
                    {
                        i += 2;
                        break;
                    }

                    i++;
                }

                sb.Append(' ');
                continue;
            }

            // Quoted string or identifier: '...', "...", `...` (with doubled-quote escape)
            if (c is '\'' or '"' or '`')
            {
                char quote = c;
                i++;
                while (i < len)
                {
                    if (sql[i] == quote)
                    {
                        if (i + 1 < len && sql[i + 1] == quote)
                        {
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    i++;
                }

                sb.Append(' ');
                continue;
            }

            // Bracket-quoted identifier: [...]
            if (c == '[')
            {
                i++;
                while (i < len && sql[i] != ']')
                {
                    i++;
                }

                if (i < len)
                {
                    i++;
                }

                sb.Append(' ');
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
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
