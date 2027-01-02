using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.Core.Services;

public sealed record DatPatchTableExportResult(
    string VirtualPath,
    string TableName,
    int ModifiedRowCount,
    int AppendedRowCount,
    int ChangedFieldCount,
    DatPatchDocument? Document,
    string? Json,
    string? Warning = null);

public sealed record DatPatchBundleExportResult(
    string ModId,
    int TableCount,
    int TotalModifiedRows,
    int TotalAppendedRows,
    int TotalChangedFields,
    DatPatchDocument Document,
    string Json,
    IReadOnlyList<DatPatchTableExportResult> Tables);

/// <summary>
/// Compares modified workspace <c>.datc64</c> tables against their stock counterparts and emits
/// minimal LECE-compatible <c>.datpatch.json</c> documents containing only changed/appended rows
/// and changed columns.
/// </summary>
public sealed class DatPatchExportService
{
    private readonly EditorWorkspace _workspace;
    private readonly Dat64SchemaRegistry _schemaRegistry;

    public DatPatchExportService(EditorWorkspace workspace, Dat64SchemaRegistry? schemaRegistry = null)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _schemaRegistry = schemaRegistry ?? Dat64SchemaRegistry.LoadDefault329();
    }

    /// <summary>
    /// Returns <c>false</c> for LECE offline-only content-registry tables (<c>NC028</c>),
    /// such as <c>PassiveSkills</c>, which Waypoint cannot install via <c>.datpatch.json</c>.
    /// </summary>
    public static bool IsWaypointDatPatchSupported(string tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return false;
        }

        return !Dat64SchemaRegistry.IsOfflineOnlyTable(tableName.Trim());
    }

    /// <summary>
    /// Exports a minimal LECE <c>.datpatch.json</c> diff for a single workspace <c>.datc64</c> file.
    /// </summary>
    public DatPatchTableExportResult ExportTablePatch(string virtualPath, string modId = "workspace-mod")
    {
        string canonical = _workspace.NormalizeVirtualPath(virtualPath);
        string safeModId = SanitizeModId(modId);
        string tableName = ResolveTableName(canonical, out Dat64TableSchema? schema);

        if (!_workspace.WorkspaceFileExists(canonical))
        {
            return new DatPatchTableExportResult(
                canonical, tableName, 0, 0, 0, null, null,
                $"Workspace override '{canonical}' does not exist.");
        }

        if (!_workspace.TryReadStockBytes(canonical, out byte[] stockBytes))
        {
            return new DatPatchTableExportResult(
                canonical, tableName, 0, 0, 0, null, null,
                $"Stock counterpart for '{canonical}' is not available; cannot diff.");
        }

        byte[] modBytes = File.ReadAllBytes(_workspace.ResolveWorkspaceFullPath(canonical));
        return DiffTables(canonical, tableName, schema, stockBytes, modBytes, safeModId);
    }

    /// <summary>
    /// Diffs two raw <c>.datc64</c> byte payloads (stock vs modified) and emits a minimal <see cref="DatPatchDocument"/>.
    /// </summary>
    public DatPatchTableExportResult DiffTables(
        string virtualPath,
        string tableName,
        Dat64TableSchema? schema,
        ReadOnlySpan<byte> stockBytes,
        ReadOnlySpan<byte> modifiedBytes,
        string modId = "workspace-mod")
    {
        string safeModId = SanitizeModId(modId);
        if (stockBytes.SequenceEqual(modifiedBytes))
        {
            return new DatPatchTableExportResult(virtualPath, tableName, 0, 0, 0, null, null, "No changes vs stock.");
        }

        Dat64Table stock = Dat64Table.Parse(stockBytes, utf32Strings: false);
        Dat64Table modified = Dat64Table.Parse(modifiedBytes, utf32Strings: false);

        if (stock.RowCount > 0 && modified.RowCount > 0 && stock.RowStride != modified.RowStride)
        {
            return new DatPatchTableExportResult(
                virtualPath, tableName, 0, 0, 0, null, null,
                $"Row stride mismatch (stock={stock.RowStride}B vs modified={modified.RowStride}B); cannot generate row patch.");
        }

        if (schema is null)
        {
            _schemaRegistry.Tables.TryGetValue(tableName, out schema);
        }

        bool schemaMatched = schema is not null
            && (modified.RowCount == 0 || schema.RowStride == modified.RowStride);

        if (!schemaMatched || schema is null)
        {
            return new DatPatchTableExportResult(
                virtualPath, tableName, 0, 0, 0, null, null,
                $"No matching 3.29 schema for '{tableName}' (stride={modified.RowStride}B).");
        }

        // Pre-scan primary IDs for uniqueness so we prefer stable Id references when unambiguous.
        Dat64ColumnSchema? idCol = schema.PrimaryIdColumn;
        Dictionary<string, int>? stockIdCounts = null;
        if (idCol is not null && !idCol.IsArray && idCol.Type == Dat64ColumnType.String)
        {
            stockIdCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int r = 0; r < stock.RowCount; r++)
            {
                string? idVal = SafeReadString(stock, r, idCol.Offset);
                if (!string.IsNullOrWhiteSpace(idVal))
                {
                    stockIdCounts[idVal] = stockIdCounts.GetValueOrDefault(idVal) + 1;
                }
            }
        }

        var modifyEntries = new List<DatModifyEntry>();
        var appendEntries = new List<DatAppendEntry>();
        int changedFieldsTotal = 0;

        int sharedRows = Math.Min(stock.RowCount, modified.RowCount);
        for (int r = 0; r < sharedRows; r++)
        {
            var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (Dat64ColumnSchema col in schema.Columns)
            {
                if (!TryReadColumnAsJson(stock, r, col, out JsonElement stockElem)
                    || !TryReadColumnAsJson(modified, r, col, out JsonElement modElem))
                {
                    continue;
                }

                if (!JsonElementsEqual(stockElem, modElem))
                {
                    fields[col.Name] = modElem;
                }
            }

            if (fields.Count == 0)
            {
                continue;
            }

            changedFieldsTotal += fields.Count;

            string? stableId = null;
            if (idCol is not null && stockIdCounts is not null)
            {
                string? candidate = SafeReadString(stock, r, idCol.Offset);
                if (!string.IsNullOrWhiteSpace(candidate)
                    && stockIdCounts.TryGetValue(candidate, out int count)
                    && count == 1)
                {
                    stableId = candidate;
                }
            }

            modifyEntries.Add(stableId is not null
                ? new DatModifyEntry { Id = stableId, Fields = fields }
                : new DatModifyEntry { RowIndex = r, Fields = fields });
        }

        // Appended rows beyond stock.RowCount
        int? cloneBaseRow = stock.RowCount > 0 ? 0 : null;
        var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int r = stock.RowCount; r < modified.RowCount; r++)
        {
            var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (Dat64ColumnSchema col in schema.Columns)
            {
                if (!TryReadColumnAsJson(modified, r, col, out JsonElement modElem))
                {
                    continue;
                }

                if (cloneBaseRow.HasValue
                    && TryReadColumnAsJson(stock, cloneBaseRow.Value, col, out JsonElement baseElem)
                    && JsonElementsEqual(baseElem, modElem))
                {
                    continue;
                }

                fields[col.Name] = modElem;
            }

            string rawKey = idCol is not null
                ? SafeReadString(modified, r, idCol.Offset) ?? string.Empty
                : string.Empty;
            string entryKey = BuildUniqueAppendKey(tableName, rawKey, r, usedKeys);
            changedFieldsTotal += fields.Count;

            appendEntries.Add(new DatAppendEntry
            {
                Key = entryKey,
                CloneFromRow = cloneBaseRow,
                Fields = fields,
            });
        }

        if (modifyEntries.Count == 0 && appendEntries.Count == 0)
        {
            return new DatPatchTableExportResult(virtualPath, tableName, 0, 0, 0, null, null, "No logical cell changes vs stock.");
        }

        var tablePatch = new DatTablePatch
        {
            Append = appendEntries,
            Modify = modifyEntries,
        };

        var doc = new DatPatchDocument
        {
            SchemaVersion = DatPatchDocument.CurrentSchemaVersion,
            ModId = safeModId,
            Tables = new Dictionary<string, DatTablePatch>(StringComparer.OrdinalIgnoreCase)
            {
                [schema.Name] = tablePatch,
            },
        };

        return new DatPatchTableExportResult(
            virtualPath,
            schema.Name,
            modifyEntries.Count,
            appendEntries.Count,
            changedFieldsTotal,
            doc,
            doc.ToJson());
    }

    /// <summary>
    /// Scans all modified workspace <c>.datc64</c> files and produces a combined LECE <c>.datpatch.json</c> document.
    /// </summary>
    public DatPatchBundleExportResult ExportAllModifiedTables(string modId = "workspace-mod")
    {
        string safeModId = SanitizeModId(modId);
        IReadOnlyList<WorkspaceFileEntry> datFiles = _workspace.ListFilesByExtensions(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".datc64" },
            limit: 500,
            includeStock: false);

        var tableResults = new List<DatPatchTableExportResult>();
        var mergedTables = new Dictionary<string, DatTablePatch>(StringComparer.OrdinalIgnoreCase);
        int totalModRows = 0;
        int totalAppRows = 0;
        int totalFields = 0;

        foreach (WorkspaceFileEntry entry in datFiles)
        {
            DatPatchTableExportResult res = ExportTablePatch(entry.VirtualPath, safeModId);
            tableResults.Add(res);

            if (res.Document is not null && res.Document.Tables.TryGetValue(res.TableName, out DatTablePatch? patch))
            {
                mergedTables[res.TableName] = patch;
                totalModRows += res.ModifiedRowCount;
                totalAppRows += res.AppendedRowCount;
                totalFields += res.ChangedFieldCount;
            }
        }

        var combined = new DatPatchDocument
        {
            SchemaVersion = DatPatchDocument.CurrentSchemaVersion,
            ModId = safeModId,
            Tables = mergedTables,
        };

        return new DatPatchBundleExportResult(
            safeModId,
            mergedTables.Count,
            totalModRows,
            totalAppRows,
            totalFields,
            combined,
            combined.ToJson(),
            tableResults);
    }

    private string ResolveTableName(string virtualPath, out Dat64TableSchema? schema)
    {
        string stem = Path.GetFileNameWithoutExtension(virtualPath);
        if (_schemaRegistry.Tables.TryGetValue(stem, out schema) && schema is not null)
        {
            return schema.Name;
        }

        schema = null;
        return stem;
    }

    private static string SanitizeModId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "workspace-mod";
        }

        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim())
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_' or '.')
            {
                sb.Append(char.ToLowerInvariant(c));
            }
            else if (char.IsWhiteSpace(c))
            {
                sb.Append('-');
            }
        }

        return sb.Length > 0 ? sb.ToString() : "workspace-mod";
    }

    private static string BuildUniqueAppendKey(string tableName, string rawId, int rowIndex, HashSet<string> usedKeys)
    {
        string baseKey;
        if (!string.IsNullOrWhiteSpace(rawId))
        {
            var sb = new StringBuilder(rawId.Length);
            foreach (char c in rawId.Trim())
            {
                if (char.IsLetterOrDigit(c) || c is '_' or '-')
                {
                    sb.Append(char.ToLowerInvariant(c));
                }
                else
                {
                    sb.Append('_');
                }
            }

            baseKey = sb.ToString().Trim('_');
            if (baseKey.Length == 0)
            {
                baseKey = $"{tableName.ToLowerInvariant()}_row_{rowIndex}";
            }
        }
        else
        {
            baseKey = $"{tableName.ToLowerInvariant()}_row_{rowIndex}";
        }

        string candidate = baseKey;
        int suffix = 2;
        while (!usedKeys.Add(candidate))
        {
            candidate = $"{baseKey}_{suffix++}";
        }

        return candidate;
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

    private static bool TryReadColumnAsJson(Dat64Table table, int row, Dat64ColumnSchema col, out JsonElement element)
    {
        element = default;
        try
        {
            if (col.IsArray)
            {
                return TryReadArrayColumnAsJson(table, row, col, out element);
            }

            if (col.IsInterval)
            {
                return false;
            }

            object? val = col.Type switch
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
                Dat64ColumnType.String => table.ReadString(row, col.Offset) ?? string.Empty,
                Dat64ColumnType.Row => table.ReadRow(row, col.Offset),
                Dat64ColumnType.ForeignRow => table.ReadForeignRow(row, col.Offset),
                Dat64ColumnType.EnumRow => table.ReadEnumRow(row, col.Offset),
                _ => null,
            };

            if (val is float f && !float.IsFinite(f))
            {
                return false;
            }

            if (val is double d && !double.IsFinite(d))
            {
                return false;
            }

            element = JsonSerializer.SerializeToElement(val);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadArrayColumnAsJson(Dat64Table table, int row, Dat64ColumnSchema col, out JsonElement element)
    {
        element = default;
        if (col.IsForeignRowArray)
        {
            ulong[] arr = table.ReadForeignRowArray(row, col.Offset);
            element = JsonSerializer.SerializeToElement(arr);
            return true;
        }

        if (col.IsRowArray)
        {
            ulong[] arr = table.ReadRowArray(row, col.Offset);
            element = JsonSerializer.SerializeToElement(arr);
            return true;
        }

        if (col.IsStringArray)
        {
            string[] arr = table.ReadStringArray(row, col.Offset);
            element = JsonSerializer.SerializeToElement(arr);
            return true;
        }

        if (col.Type == Dat64ColumnType.I32)
        {
            int[] arr = table.ReadInt32Array(row, col.Offset);
            element = JsonSerializer.SerializeToElement(arr);
            return true;
        }

        if (col.Type == Dat64ColumnType.U32)
        {
            uint[] arr = table.ReadUInt32Array(row, col.Offset);
            element = JsonSerializer.SerializeToElement(arr);
            return true;
        }

        return false;
    }

    private static bool JsonElementsEqual(JsonElement a, JsonElement b)
    {
        if (a.ValueKind != b.ValueKind)
        {
            return false;
        }

        switch (a.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
            case JsonValueKind.True:
            case JsonValueKind.False:
                return true;

            case JsonValueKind.String:
                return string.Equals(a.GetString(), b.GetString(), StringComparison.Ordinal);

            case JsonValueKind.Number:
                if (a.TryGetInt64(out long al) && b.TryGetInt64(out long bl))
                {
                    return al == bl;
                }

                if (a.TryGetUInt64(out ulong au) && b.TryGetUInt64(out ulong bu))
                {
                    return au == bu;
                }

                return a.GetDouble().Equals(b.GetDouble());

            case JsonValueKind.Array:
                if (a.GetArrayLength() != b.GetArrayLength())
                {
                    return false;
                }

                for (int i = 0; i < a.GetArrayLength(); i++)
                {
                    if (!JsonElementsEqual(a[i], b[i]))
                    {
                        return false;
                    }
                }

                return true;

            default:
                return string.Equals(a.GetRawText(), b.GetRawText(), StringComparison.Ordinal);
        }
    }
}
