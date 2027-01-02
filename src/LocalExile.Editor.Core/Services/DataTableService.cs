using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Transactions;
using LocalExile.Editor.Core.Workspace;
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
    IReadOnlyList<Dictionary<string, object?>> Rows,
    int Offset = 0,
    int? NextOffset = null,
    bool HasMore = false,
    int MatchedCount = 0);

public sealed record DatCellEditResult(
    string VirtualPath,
    int RowIndex,
    string ColumnName,
    string ColumnType,
    string? BeforeValue,
    string? AfterValue);

public sealed record DatRowInsertResult(
    string VirtualPath,
    string TableName,
    int InsertedRowIndex,
    int NewRowCount,
    int? TemplateRowIndex);

public sealed record DatRowDeleteResult(
    string VirtualPath,
    string TableName,
    int DeletedRowIndex,
    int NewRowCount);

public sealed record DatArrayCellEditResult(
    string VirtualPath,
    int RowIndex,
    string ColumnName,
    string ElementType,
    IReadOnlyList<string> BeforeValues,
    IReadOnlyList<string> AfterValues);

public sealed record DatRowCellEdit(
    string ColumnName,
    string? RawValue = null,
    bool IsArray = false,
    IReadOnlyList<string>? ArrayValues = null);

public sealed record DatRowEditResult(
    string VirtualPath,
    int RowIndex,
    int CellsUpdated,
    IReadOnlyList<SemanticDiffEntry> Changes);

public sealed record ModStatSlotValue(
    int SlotIndex,
    string StatId,
    int StatRowIndex,
    int MinValue,
    int MaxValue,
    string? StatText = null);

public sealed record ModEffectInfo(
    int RowIndex,
    string Id,
    string Name,
    int? Level,
    IReadOnlyList<ModStatSlotValue> Stats,
    int MaxStatSlots);

public sealed record ModStatEditItem(
    string StatId,
    int MinValue,
    int MaxValue);

public sealed record ModEffectUpdateRequest(
    int RowIndex,
    string Name,
    int? Level,
    IReadOnlyList<ModStatEditItem> Stats);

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

public sealed record StatCatalogEntry(
    int RowIndex,
    string Id,
    string? Text = null);

public sealed record PassiveStatValue(
    string StatId,
    int StatRowIndex,
    int Value,
    string? StatText = null);

public sealed record PassiveSkillEffectInfo(
    int RowIndex,
    uint PassiveSkillGraphId,
    string Id,
    string Name,
    string Role,
    IReadOnlyList<PassiveStatValue> Stats,
    int MaxStatSlots);

public sealed record PassiveStatEditItem(
    string StatId,
    int Value);

public sealed record PassiveSkillEffectUpdateRequest(
    uint PassiveSkillGraphId,
    string Name,
    IReadOnlyList<PassiveStatEditItem> Stats);

public sealed partial class DataTableService
{
    public const string PassiveSkillsDatPath = "data/passiveskills.datc64";
    public const string ModsDatPath = "data/mods.datc64";
    public const string StatsDatPath = "data/stats.datc64";
    public const int MaxPassiveStatSlots = 5;
    public const int MaxModStatSlots = 6;

    private static readonly string[] PassiveStatValueColumnNames =
        ["Stat1Value", "Stat2Value", "Stat3Value", "Stat4Value", "Stat5Value"];

    private sealed record StatsCatalogCache(
        IReadOnlyList<StatCatalogEntry> AllEntries,
        IReadOnlyDictionary<int, StatCatalogEntry> ByRowIndex,
        IReadOnlyDictionary<string, StatCatalogEntry> ById);

    private readonly DocumentSession _session;
    private readonly object _statsCatalogLock = new();
    private StatsCatalogCache? _statsCatalogCache;

    /// <summary>Optional external directory (or single JSON file) overriding/extending the built-in 3.29 DAT64 schema registry.</summary>
    public string? DefaultSchemaDirectory { get; set; }

    [GeneratedRegex(@"\b(ATTACH|DETACH|VACUUM|PRAGMA|LOAD_EXTENSION|BEGIN|COMMIT|END|ROLLBACK|SAVEPOINT|RELEASE)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DangerousSqlRegex();

    [GeneratedRegex(@"\bDROP\s+(TABLE|VIEW|INDEX|TRIGGER)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DropSqlRegex();

    [GeneratedRegex(@"\b(INSERT|UPDATE|DELETE|REPLACE|CREATE|ALTER|DROP|BEGIN|COMMIT|END|ROLLBACK|SAVEPOINT|RELEASE|REINDEX)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MutatingSqlRegex();

    public DataTableService(DocumentSession session) => _session = session;

    public void InvalidateStatsCatalogCache()
    {
        lock (_statsCatalogLock)
        {
            _statsCatalogCache = null;
        }
    }

    public IReadOnlyList<StatCatalogEntry> ListStatsCatalog()
        => GetStatsCatalog().AllEntries;

    public StatCatalogEntry? FindStatById(string? statId)
    {
        if (string.IsNullOrWhiteSpace(statId))
        {
            return null;
        }

        return GetStatsCatalog().ById.TryGetValue(statId.Trim(), out StatCatalogEntry? entry)
            ? entry
            : null;
    }

    public IReadOnlyList<StatCatalogEntry> SearchStats(string? query, int limit = 100)
    {
        IReadOnlyList<StatCatalogEntry> all = GetStatsCatalog().AllEntries;
        int max = Math.Clamp(limit, 1, 500);
        string q = (query ?? string.Empty).Trim();
        if (q.Length == 0)
        {
            return all.Count <= max ? all : all.Take(max).ToList();
        }

        var exact = new List<StatCatalogEntry>();
        var prefix = new List<StatCatalogEntry>();
        var contains = new List<StatCatalogEntry>();

        for (int i = 0; i < all.Count; i++)
        {
            StatCatalogEntry entry = all[i];
            if (string.Equals(entry.Id, q, StringComparison.OrdinalIgnoreCase))
            {
                exact.Add(entry);
            }
            else if (entry.Id.StartsWith(q, StringComparison.OrdinalIgnoreCase))
            {
                prefix.Add(entry);
            }
            else if (entry.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(entry.Text) && entry.Text.Contains(q, StringComparison.OrdinalIgnoreCase)))
            {
                contains.Add(entry);
            }
        }

        var results = new List<StatCatalogEntry>(Math.Min(max, exact.Count + prefix.Count + contains.Count));
        foreach (StatCatalogEntry e in exact)
        {
            if (results.Count >= max) break;
            results.Add(e);
        }

        foreach (StatCatalogEntry e in prefix)
        {
            if (results.Count >= max) break;
            results.Add(e);
        }

        foreach (StatCatalogEntry e in contains)
        {
            if (results.Count >= max) break;
            results.Add(e);
        }

        return results;
    }

    public PassiveSkillEffectInfo? GetPassiveSkillEffect(uint passiveSkillGraphId)
    {
        if (passiveSkillGraphId == 0 || passiveSkillGraphId > ushort.MaxValue)
        {
            return null;
        }

        if (!_session.Workspace.TryReadBytes(PassiveSkillsDatPath, out byte[] bytes, out _))
        {
            return null;
        }

        Dat64Table table = Dat64Table.Parse(bytes, utf32Strings: false);
        if (!TryResolvePassiveSkillsLayout(table, out PassiveSkillsLayout? layout) || layout is null)
        {
            return null;
        }

        int rowIndex = FindPassiveSkillRow(table, layout.GraphIdCol, (ushort)passiveSkillGraphId);
        if (rowIndex < 0)
        {
            return null;
        }

        return ReadPassiveSkillEffectRow(table, layout, rowIndex, GetStatsCatalog());
    }

    public AssetOperationResult<PassiveSkillEffectInfo> UpdatePassiveSkillEffect(
        PassiveSkillEffectUpdateRequest request,
        bool dryRun = false)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.PassiveSkillGraphId == 0 || request.PassiveSkillGraphId > ushort.MaxValue)
        {
            return AssetOperationResult<PassiveSkillEffectInfo>.Failure(
                EditorErrorCodes.InvalidArgument,
                $"Invalid PassiveSkillGraphId '{request.PassiveSkillGraphId}'. Expected 1..{ushort.MaxValue}.",
                dryRun: dryRun);
        }

        if (request.Name is null || InputSanitizer.ContainsUnexpectedControlChars(request.Name))
        {
            return AssetOperationResult<PassiveSkillEffectInfo>.Failure(
                EditorErrorCodes.InvalidArgument,
                "Passive skill Name must not be null or contain NUL/control characters.",
                dryRun: dryRun);
        }

        if (request.Stats is null)
        {
            return AssetOperationResult<PassiveSkillEffectInfo>.Failure(
                EditorErrorCodes.InvalidArgument,
                "Passive skill Stats list must not be null.",
                dryRun: dryRun);
        }

        if (!_session.Workspace.TryReadBytes(PassiveSkillsDatPath, out byte[] bytes, out _))
        {
            return AssetOperationResult<PassiveSkillEffectInfo>.Failure(
                EditorErrorCodes.NotFound,
                $"'{PassiveSkillsDatPath}' was not found in workspace or stock bundles.",
                dryRun: dryRun);
        }

        Dat64Table table = Dat64Table.Parse(bytes, utf32Strings: false);
        if (!TryResolvePassiveSkillsLayout(table, out PassiveSkillsLayout? layout) || layout is null)
        {
            return AssetOperationResult<PassiveSkillEffectInfo>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"'{PassiveSkillsDatPath}' does not match the expected PassiveSkills 3.29 schema.",
                dryRun: dryRun);
        }

        int maxSlots = layout.StatValueCols.Count;
        if (request.Stats.Count > maxSlots)
        {
            return AssetOperationResult<PassiveSkillEffectInfo>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"Passive skills support at most {maxSlots} stats (got {request.Stats.Count}).",
                [new EditorDiagnostic("DAT_STAT_LIMIT", "error", PassiveSkillsDatPath, "Stats", $"At most {maxSlots} stats are supported.")],
                dryRun: dryRun);
        }

        int rowIndex = FindPassiveSkillRow(table, layout.GraphIdCol, (ushort)request.PassiveSkillGraphId);
        if (rowIndex < 0)
        {
            return AssetOperationResult<PassiveSkillEffectInfo>.Failure(
                EditorErrorCodes.NotFound,
                $"No PassiveSkills.datc64 row matches PassiveSkillGraphId {request.PassiveSkillGraphId}.",
                dryRun: dryRun);
        }

        StatsCatalogCache statsCatalog = GetStatsCatalog();
        if (statsCatalog.AllEntries.Count == 0 && request.Stats.Count > 0)
        {
            return AssetOperationResult<PassiveSkillEffectInfo>.Failure(
                EditorErrorCodes.NotFound,
                $"'{StatsDatPath}' was not found or could not be parsed; cannot resolve stat IDs.",
                dryRun: dryRun);
        }

        ulong[] statRowIndices = new ulong[request.Stats.Count];
        for (int i = 0; i < request.Stats.Count; i++)
        {
            PassiveStatEditItem item = request.Stats[i];
            string trimmedStatId = (item.StatId ?? string.Empty).Trim();
            if (trimmedStatId.Length == 0 || !statsCatalog.ById.TryGetValue(trimmedStatId, out StatCatalogEntry? statEntry))
            {
                return AssetOperationResult<PassiveSkillEffectInfo>.Failure(
                    EditorErrorCodes.ValidationFailed,
                    $"Unknown stat ID '{item.StatId}' (not found in Stats.datc64).",
                    [new EditorDiagnostic("DAT_UNKNOWN_STAT", "error", PassiveSkillsDatPath, $"Stats[{i}]", $"Unknown stat ID '{item.StatId}'.")],
                    dryRun: dryRun);
            }

            statRowIndices[i] = (ulong)statEntry.RowIndex;
        }

        PassiveSkillEffectInfo beforeInfo = ReadPassiveSkillEffectRow(table, layout, rowIndex, statsCatalog);

        var patcher = new Dat64TablePatcher(table);
        byte[] row = patcher.CloneRow(rowIndex);
        patcher.SetStringFresh(row, layout.NameCol.Offset, request.Name);
        patcher.SetForeignRowArray(row, layout.StatsCol.Offset, statRowIndices);
        for (int i = 0; i < layout.StatValueCols.Count; i++)
        {
            int val = i < request.Stats.Count ? request.Stats[i].Value : 0;
            Dat64TablePatcher.WriteInt32(row, layout.StatValueCols[i].Offset, val);
        }

        patcher.UpdateRow(rowIndex, row);
        Dat64Table verified = patcher.BuildAndVerify();
        Dat64TablePatcher.VerifyNoPointerArrayAliasing(
            layout.Schema,
            verified,
            table.RowCount,
            new HashSet<int> { rowIndex });

        byte[] newBytes = verified.Serialize();
        PassiveSkillEffectInfo afterInfo = ReadPassiveSkillEffectRow(verified, layout, rowIndex, statsCatalog);

        var diffEntries = new List<SemanticDiffEntry>();
        if (!string.Equals(beforeInfo.Name, afterInfo.Name, StringComparison.Ordinal))
        {
            diffEntries.Add(new SemanticDiffEntry("modified", $"row[{rowIndex}].Name", beforeInfo.Name, afterInfo.Name));
        }

        string beforeStatsText = FormatStatsForDiff(beforeInfo.Stats);
        string afterStatsText = FormatStatsForDiff(afterInfo.Stats);
        if (!string.Equals(beforeStatsText, afterStatsText, StringComparison.Ordinal))
        {
            diffEntries.Add(new SemanticDiffEntry("modified", $"row[{rowIndex}].Stats", beforeStatsText, afterStatsText));
        }

        string passiveLabel = !string.IsNullOrWhiteSpace(afterInfo.Id)
            ? afterInfo.Id
            : $"node:{request.PassiveSkillGraphId}";
        var diff = new SemanticDiff(
            $"Updated passive effect '{passiveLabel}' (row #{rowIndex}) in {PassiveSkillsDatPath}.",
            diffEntries);

        return _session.CommitSingleFile(
            PassiveSkillsDatPath,
            newBytes,
            $"passive_effect_edit:{passiveLabel}",
            diff,
            [],
            afterInfo,
            dryRun);
    }

    public ushort AllocateFreePassiveSkillGraphId(IReadOnlySet<uint>? excludeIds = null)
    {
        var used = new HashSet<uint>();
        uint maxUsed = 0;

        if (excludeIds is not null)
        {
            foreach (uint id in excludeIds)
            {
                if (id > 0 && id < ushort.MaxValue)
                {
                    used.Add(id);
                    if (id > maxUsed) maxUsed = id;
                }
            }
        }

        if (_session.Workspace.TryReadBytes(PassiveSkillsDatPath, out byte[] bytes, out _))
        {
            try
            {
                Dat64Table table = Dat64Table.Parse(bytes, utf32Strings: false);
                if (TryResolvePassiveSkillsLayout(table, out PassiveSkillsLayout? layout) && layout is not null)
                {
                    for (int r = 0; r < table.RowCount; r++)
                    {
                        ushort gid = table.ReadUInt16(r, layout.GraphIdCol.Offset);
                        if (gid > 0 && gid < ushort.MaxValue)
                        {
                            used.Add(gid);
                            if (gid > maxUsed) maxUsed = gid;
                        }
                    }
                }
            }
            catch
            {
                // Non-fatal: fall back to excludeIds only.
            }
        }

        if (maxUsed + 1u < ushort.MaxValue && !used.Contains(maxUsed + 1u))
        {
            return (ushort)(maxUsed + 1u);
        }

        for (uint candidate = 1; candidate < ushort.MaxValue; candidate++)
        {
            if (!used.Contains(candidate))
            {
                return (ushort)candidate;
            }
        }

        throw new EditorException(
            EditorErrorCodes.ValidationFailed,
            "No unused uint16 PassiveSkillGraphId values remain (1..65534 exhausted).");
    }

    public AssetOperationResult<PassiveSkillEffectInfo?> EnsurePassiveSkillRowExists(
        ushort passiveSkillGraphId,
        bool isAtlasSkill = false,
        string? customName = null,
        bool dryRun = false,
        bool isKeystone = false)
    {
        if (passiveSkillGraphId == 0 || passiveSkillGraphId == ushort.MaxValue)
        {
            return AssetOperationResult<PassiveSkillEffectInfo?>.Failure(
                EditorErrorCodes.InvalidArgument,
                $"Invalid PassiveSkillGraphId '{passiveSkillGraphId}'. Expected 1..{ushort.MaxValue - 1}.",
                dryRun: dryRun);
        }

        if (!_session.Workspace.TryReadBytes(PassiveSkillsDatPath, out byte[] bytes, out _))
        {
            return AssetOperationResult<PassiveSkillEffectInfo?>.Success(null, dryRun: dryRun);
        }

        Dat64Table table = Dat64Table.Parse(bytes, utf32Strings: false);
        if (!TryResolvePassiveSkillsLayout(table, out PassiveSkillsLayout? layout) || layout is null)
        {
            return AssetOperationResult<PassiveSkillEffectInfo?>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"'{PassiveSkillsDatPath}' does not match the expected PassiveSkills 3.29 schema.",
                dryRun: dryRun);
        }

        StatsCatalogCache statsCatalog = GetStatsCatalog();
        int existingRow = FindPassiveSkillRow(table, layout.GraphIdCol, passiveSkillGraphId);
        if (existingRow >= 0)
        {
            PassiveSkillEffectInfo existingInfo = ReadPassiveSkillEffectRow(table, layout, existingRow, statsCatalog);
            return AssetOperationResult<PassiveSkillEffectInfo?>.Success(existingInfo, dryRun: dryRun);
        }

        if (table.RowCount == 0)
        {
            return AssetOperationResult<PassiveSkillEffectInfo?>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"Cannot clone a template row from empty '{PassiveSkillsDatPath}'.",
                dryRun: dryRun);
        }

        layout.Schema.TryResolveColumn("IsAtlasSkill", out Dat64ColumnSchema? isAtlasCol);
        int templateIdx = SelectPassiveTemplateRow(table, layout, isAtlasCol, isAtlasSkill);

        string idPrefix = isAtlasSkill ? "atlas_custom_passive_" : "custom_passive_";
        string customId = $"{idPrefix}{passiveSkillGraphId}";
        if (layout.IdCol is not null)
        {
            var existingIdStrings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int r = 0; r < table.RowCount; r++)
            {
                string? s = table.ReadString(r, layout.IdCol.Offset);
                if (!string.IsNullOrEmpty(s))
                {
                    existingIdStrings.Add(s);
                }
            }

            int suffix = 2;
            while (existingIdStrings.Contains(customId))
            {
                customId = $"{idPrefix}{passiveSkillGraphId}_{suffix++}";
            }
        }

        string effectiveName = string.IsNullOrWhiteSpace(customName)
            ? $"Custom Node {passiveSkillGraphId}"
            : customName.Trim();

        var patcher = new Dat64TablePatcher(table);
        byte[] newRow = patcher.CloneRowDeep(templateIdx, layout.Schema);
        Dat64TablePatcher.WriteUInt16(newRow, layout.GraphIdCol.Offset, passiveSkillGraphId);
        if (layout.IdCol is not null)
        {
            patcher.SetStringFresh(newRow, layout.IdCol.Offset, customId);
        }

        patcher.SetStringFresh(newRow, layout.NameCol.Offset, effectiveName);
        patcher.SetForeignRowArray(newRow, layout.StatsCol.Offset, []);
        for (int i = 0; i < layout.StatValueCols.Count; i++)
        {
            Dat64TablePatcher.WriteInt32(newRow, layout.StatValueCols[i].Offset, 0);
        }

        if (layout.KeystoneCol is not null) Dat64TablePatcher.WriteBool(newRow, layout.KeystoneCol.Offset, isKeystone);
        if (layout.NotableCol is not null) Dat64TablePatcher.WriteBool(newRow, layout.NotableCol.Offset, false);
        if (layout.JewelCol is not null) Dat64TablePatcher.WriteBool(newRow, layout.JewelCol.Offset, false);
        if (layout.MasteryCol is not null) Dat64TablePatcher.WriteBool(newRow, layout.MasteryCol.Offset, false);
        if (isAtlasCol is not null) Dat64TablePatcher.WriteBool(newRow, isAtlasCol.Offset, isAtlasSkill);

        int newRowIndex = patcher.AppendRow(newRow);
        Dat64Table verified = patcher.BuildAndVerify();
        Dat64TablePatcher.VerifyNoPointerArrayAliasing(layout.Schema, verified, table.RowCount);

        byte[] newBytes = verified.Serialize();
        PassiveSkillEffectInfo afterInfo = ReadPassiveSkillEffectRow(verified, layout, newRowIndex, statsCatalog);

        var diff = new SemanticDiff(
            $"Appended custom passive row #{newRowIndex} ('{customId}', GraphId #{passiveSkillGraphId}) to {PassiveSkillsDatPath}.",
            [new SemanticDiffEntry("added", $"row[{newRowIndex}]", null, $"{customId} (GraphId={passiveSkillGraphId}, Name={effectiveName})")]);

        return _session.CommitSingleFile<PassiveSkillEffectInfo?>(
            PassiveSkillsDatPath,
            newBytes,
            $"passive_add_row:{customId}",
            diff,
            [],
            afterInfo,
            dryRun);
    }

    private static int SelectPassiveTemplateRow(
        Dat64Table table,
        PassiveSkillsLayout layout,
        Dat64ColumnSchema? isAtlasCol,
        bool wantAtlas)
    {
        int fallbackSmall = -1;
        for (int r = 0; r < table.RowCount; r++)
        {
            ushort gid = table.ReadUInt16(r, layout.GraphIdCol.Offset);
            if (gid == 0 || gid == ushort.MaxValue)
            {
                continue;
            }

            bool isSpecial = (layout.KeystoneCol is not null && table.ReadBool(r, layout.KeystoneCol.Offset))
                || (layout.NotableCol is not null && table.ReadBool(r, layout.NotableCol.Offset))
                || (layout.JewelCol is not null && table.ReadBool(r, layout.JewelCol.Offset))
                || (layout.MasteryCol is not null && table.ReadBool(r, layout.MasteryCol.Offset));
            if (isSpecial)
            {
                continue;
            }

            if (fallbackSmall < 0)
            {
                fallbackSmall = r;
            }

            if (isAtlasCol is null || table.ReadBool(r, isAtlasCol.Offset) == wantAtlas)
            {
                return r;
            }
        }

        return fallbackSmall >= 0 ? fallbackSmall : 0;
    }

    private sealed record PassiveSkillsLayout(
        Dat64TableSchema Schema,
        Dat64ColumnSchema GraphIdCol,
        Dat64ColumnSchema? IdCol,
        Dat64ColumnSchema NameCol,
        Dat64ColumnSchema StatsCol,
        IReadOnlyList<Dat64ColumnSchema> StatValueCols,
        Dat64ColumnSchema? KeystoneCol,
        Dat64ColumnSchema? NotableCol,
        Dat64ColumnSchema? JewelCol,
        Dat64ColumnSchema? MasteryCol);

    private static bool TryResolvePassiveSkillsLayout(Dat64Table table, out PassiveSkillsLayout? layout)
    {
        layout = null;
        if (!Dat64SchemaRegistry.LoadDefault329().Tables.TryGetValue("PassiveSkills", out Dat64TableSchema? schema)
            || schema is null
            || (table.RowCount > 0 && schema.RowStride != table.RowStride))
        {
            return false;
        }

        if (!schema.TryResolveColumn("PassiveSkillGraphId", out Dat64ColumnSchema? gidCol) || gidCol is null
            || !schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol) || nameCol is null
            || !schema.TryResolveColumn("Stats", out Dat64ColumnSchema? statsCol) || statsCol is null)
        {
            return false;
        }

        var statValCols = new List<Dat64ColumnSchema>(PassiveStatValueColumnNames.Length);
        foreach (string colName in PassiveStatValueColumnNames)
        {
            if (schema.TryResolveColumn(colName, out Dat64ColumnSchema? col) && col is not null)
            {
                statValCols.Add(col);
            }
        }

        if (statValCols.Count == 0)
        {
            return false;
        }

        schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol);
        schema.TryResolveColumn("IsKeystone", out Dat64ColumnSchema? keystoneCol);
        schema.TryResolveColumn("IsNotable", out Dat64ColumnSchema? notableCol);
        schema.TryResolveColumn("IsJewelSocket", out Dat64ColumnSchema? jewelCol);
        schema.TryResolveColumn("IsJustIcon", out Dat64ColumnSchema? masteryCol);

        layout = new PassiveSkillsLayout(
            schema, gidCol, idCol, nameCol, statsCol, statValCols, keystoneCol, notableCol, jewelCol, masteryCol);
        return true;
    }

    private static int FindPassiveSkillRow(Dat64Table table, Dat64ColumnSchema gidCol, ushort targetGraphId)
    {
        for (int r = 0; r < table.RowCount; r++)
        {
            if (table.ReadUInt16(r, gidCol.Offset) == targetGraphId)
            {
                return r;
            }
        }

        return -1;
    }

    private static PassiveSkillEffectInfo ReadPassiveSkillEffectRow(
        Dat64Table table,
        PassiveSkillsLayout layout,
        int rowIndex,
        StatsCatalogCache statsCatalog)
    {
        uint graphId = table.ReadUInt16(rowIndex, layout.GraphIdCol.Offset);
        string id = layout.IdCol is not null ? table.ReadString(rowIndex, layout.IdCol.Offset) ?? string.Empty : string.Empty;
        string name = table.ReadString(rowIndex, layout.NameCol.Offset) ?? string.Empty;

        string role = layout.KeystoneCol is not null && table.ReadBool(rowIndex, layout.KeystoneCol.Offset) ? "Keystone"
            : layout.NotableCol is not null && table.ReadBool(rowIndex, layout.NotableCol.Offset) ? "Notable"
            : layout.JewelCol is not null && table.ReadBool(rowIndex, layout.JewelCol.Offset) ? "JewelSocket"
            : layout.MasteryCol is not null && table.ReadBool(rowIndex, layout.MasteryCol.Offset) ? "Mastery"
            : "Small";

        ulong[] statRows = table.ReadForeignRowArray(rowIndex, layout.StatsCol.Offset);
        var stats = new List<PassiveStatValue>(statRows.Length);
        for (int i = 0; i < statRows.Length; i++)
        {
            int statRowIndex = statRows[i] <= int.MaxValue ? (int)statRows[i] : -1;
            int value = i < layout.StatValueCols.Count
                ? table.ReadInt32(rowIndex, layout.StatValueCols[i].Offset)
                : 0;

            if (statsCatalog.ByRowIndex.TryGetValue(statRowIndex, out StatCatalogEntry? entry))
            {
                stats.Add(new PassiveStatValue(entry.Id, entry.RowIndex, value, entry.Text));
            }
            else
            {
                stats.Add(new PassiveStatValue($"stat_#{statRowIndex}", statRowIndex, value, null));
            }
        }

        return new PassiveSkillEffectInfo(
            rowIndex,
            graphId,
            id,
            name,
            role,
            stats,
            layout.StatValueCols.Count);
    }

    private StatsCatalogCache GetStatsCatalog()
    {
        StatsCatalogCache? cached = _statsCatalogCache;
        if (cached is not null)
        {
            return cached;
        }

        lock (_statsCatalogLock)
        {
            if (_statsCatalogCache is not null)
            {
                return _statsCatalogCache;
            }

            _statsCatalogCache = LoadStatsCatalog();
            return _statsCatalogCache;
        }
    }

    private StatsCatalogCache LoadStatsCatalog()
    {
        var entries = new List<StatCatalogEntry>();
        var byRow = new Dictionary<int, StatCatalogEntry>();
        var byId = new Dictionary<string, StatCatalogEntry>(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (!_session.Workspace.TryReadBytes(StatsDatPath, out byte[] bytes, out _))
            {
                return new StatsCatalogCache(entries, byRow, byId);
            }

            Dat64Table table = Dat64Table.Parse(bytes, utf32Strings: false);
            if (!Dat64SchemaRegistry.LoadDefault329().Tables.TryGetValue("Stats", out Dat64TableSchema? schema)
                || schema is null
                || (table.RowCount > 0 && schema.RowStride != table.RowStride)
                || !schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol)
                || idCol is null)
            {
                return new StatsCatalogCache(entries, byRow, byId);
            }

            schema.TryResolveColumn("Text", out Dat64ColumnSchema? textCol);

            for (int r = 0; r < table.RowCount; r++)
            {
                string id = table.ReadString(r, idCol.Offset) ?? string.Empty;
                string? text = textCol is not null ? table.ReadString(r, textCol.Offset) : null;
                if (string.IsNullOrWhiteSpace(text))
                {
                    text = null;
                }

                var entry = new StatCatalogEntry(r, id, text);
                byRow[r] = entry;
                if (!string.IsNullOrWhiteSpace(id))
                {
                    entries.Add(entry);
                    byId.TryAdd(id, entry);
                }
            }
        }
        catch
        {
            // Non-fatal fallback: returns empty catalog if Stats.datc64 is unreadable.
        }

        return new StatsCatalogCache(entries, byRow, byId);
    }

    private static string FormatStatsForDiff(IReadOnlyList<PassiveStatValue> stats)
        => stats.Count == 0
            ? "(none)"
            : string.Join(", ", stats.Select(static s => $"{s.StatId}={s.Value}"));

    public Dat64SchemaRegistry ResolveSchemaRegistry(string? schemaDir = null)
    {
        string? effectiveDir = !string.IsNullOrWhiteSpace(schemaDir) ? schemaDir.Trim() : DefaultSchemaDirectory;
        Dat64SchemaRegistry baseRegistry = Dat64SchemaRegistry.LoadDefault329();
        if (string.IsNullOrWhiteSpace(effectiveDir))
        {
            return baseRegistry;
        }

        var combined = new Dictionary<string, Dat64TableSchema>(baseRegistry.Tables, StringComparer.OrdinalIgnoreCase);

        if (File.Exists(effectiveDir))
        {
            MergeSchemaFileInto(effectiveDir, combined);
            return new Dat64SchemaRegistry(combined);
        }

        if (Directory.Exists(effectiveDir))
        {
            foreach (string jsonFile in Directory.EnumerateFiles(effectiveDir, "*.json", SearchOption.TopDirectoryOnly)
                .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
            {
                MergeSchemaFileInto(jsonFile, combined);
            }

            return new Dat64SchemaRegistry(combined);
        }

        throw new EditorException(EditorErrorCodes.NotFound, $"External schema path not found: '{effectiveDir}'.");
    }

    private static void MergeSchemaFileInto(string jsonFile, Dictionary<string, Dat64TableSchema> combined)
    {
        string raw = File.ReadAllText(jsonFile);
        Dat64SchemaRegistry loaded;
        try
        {
            loaded = Dat64SchemaRegistry.LoadFromJson(raw);
        }
        catch
        {
            // Support single-table schema JSON objects by wrapping into { "tables": [ ... ] }.
            string trimmed = raw.Trim();
            if (trimmed.StartsWith('{') && !trimmed.Contains("\"tables\"", StringComparison.OrdinalIgnoreCase))
            {
                loaded = Dat64SchemaRegistry.LoadFromJson($"{{\"tables\":[{trimmed}]}}");
            }
            else
            {
                throw;
            }
        }

        foreach (KeyValuePair<string, Dat64TableSchema> kv in loaded.Tables)
        {
            combined[kv.Key] = kv.Value;
        }
    }

    public DatInspectResult InspectDat(
        string virtualPath,
        string? tableName = null,
        int offset = 0,
        int limit = 50,
        string? filter = null,
        string? filterColumn = null,
        IReadOnlyList<string>? columns = null,
        string? schemaDir = null)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        byte[] bytes = _session.Workspace.ReadBytes(canonical, out string source);
        bool isUtf32 = canonical.EndsWith(".datcl64", StringComparison.OrdinalIgnoreCase);
        Dat64Table table = Dat64Table.Parse(bytes, utf32Strings: isUtf32);

        string resolvedName = !string.IsNullOrWhiteSpace(tableName)
            ? tableName
            : Path.GetFileNameWithoutExtension(canonical);

        Dat64SchemaRegistry registry = ResolveSchemaRegistry(schemaDir);
        registry.Tables.TryGetValue(resolvedName, out Dat64TableSchema? schema);
        bool schemaMatched = schema is not null && (table.RowCount == 0 || schema.RowStride == table.RowStride);

        var columnInfos = new List<DatColumnInfo>();
        var rows = new List<Dictionary<string, object?>>();
        int start = Math.Max(0, offset);
        int max = Math.Clamp(limit, 1, 500);
        int? nextOffset = null;
        bool hasMore = false;
        int matchedCount = 0;

        if (schemaMatched && schema is not null)
        {
            HashSet<string>? projectedSet = columns is { Count: > 0 }
                ? new HashSet<string>(columns.Where(static c => !string.IsNullOrWhiteSpace(c)).Select(static c => c.Trim()), StringComparer.OrdinalIgnoreCase)
                : null;

            List<Dat64ColumnSchema> outputCols = projectedSet is null
                ? schema.Columns.ToList()
                : schema.Columns.Where(c => projectedSet.Contains(c.Name)).ToList();

            foreach (Dat64ColumnSchema col in outputCols)
            {
                columnInfos.Add(new DatColumnInfo(col.Name, col.Type.ToString(), col.IsArray, col.IsUnique, col.ReferenceTable));
            }

            // Support explicit filterColumn or inline "ColumnName=value" syntax when left-hand side matches a real column.
            Dat64ColumnSchema? effectiveFilterCol = null;
            string? effectiveFilterValue = string.IsNullOrWhiteSpace(filter) ? null : filter.Trim();
            if (!string.IsNullOrWhiteSpace(filterColumn))
            {
                if (!schema.TryResolveColumn(filterColumn.Trim(), out effectiveFilterCol) || effectiveFilterCol is null)
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"Filter column '{filterColumn}' not found in '{resolvedName}'.");
                }
            }
            else if (effectiveFilterValue is not null)
            {
                int eqIdx = effectiveFilterValue.IndexOf('=');
                if (eqIdx > 0)
                {
                    string lhs = effectiveFilterValue[..eqIdx].Trim();
                    string rhs = effectiveFilterValue[(eqIdx + 1)..].Trim();
                    if (schema.TryResolveColumn(lhs, out Dat64ColumnSchema? parsedCol) && parsedCol is not null)
                    {
                        effectiveFilterCol = parsedCol;
                        effectiveFilterValue = rhs;
                    }
                }
            }

            bool hasFilter = !string.IsNullOrEmpty(effectiveFilterValue);
            if (!hasFilter)
            {
                matchedCount = table.RowCount;
                int end = Math.Min(table.RowCount, start + max);
                for (int r = start; r < end; r++)
                {
                    var rowObj = new Dictionary<string, object?>(outputCols.Count + 1)
                    {
                        ["__rowIndex"] = r,
                    };
                    foreach (Dat64ColumnSchema col in outputCols)
                    {
                        rowObj[col.Name] = ReadCellSafe(table, r, col);
                    }

                    rows.Add(rowObj);
                }

                if (end < table.RowCount)
                {
                    hasMore = true;
                    nextOffset = end;
                }
            }
            else
            {
                for (int r = 0; r < table.RowCount; r++)
                {
                    bool matches = false;
                    if (effectiveFilterCol is not null)
                    {
                        object? val = ReadCellSafe(table, r, effectiveFilterCol);
                        if (val is not null && val.ToString()!.Contains(effectiveFilterValue!, StringComparison.OrdinalIgnoreCase))
                        {
                            matches = true;
                        }
                    }
                    else
                    {
                        foreach (Dat64ColumnSchema col in schema.Columns)
                        {
                            object? val = ReadCellSafe(table, r, col);
                            if (val is not null && val.ToString()!.Contains(effectiveFilterValue!, StringComparison.OrdinalIgnoreCase))
                            {
                                matches = true;
                                break;
                            }
                        }
                    }

                    if (!matches)
                    {
                        continue;
                    }

                    matchedCount++;
                    if (r < start)
                    {
                        continue;
                    }

                    if (rows.Count < max)
                    {
                        var rowObj = new Dictionary<string, object?>(outputCols.Count + 1)
                        {
                            ["__rowIndex"] = r,
                        };
                        foreach (Dat64ColumnSchema col in outputCols)
                        {
                            rowObj[col.Name] = ReadCellSafe(table, r, col);
                        }

                        rows.Add(rowObj);
                    }
                    else if (!hasMore)
                    {
                        hasMore = true;
                        nextOffset = r;
                    }
                }
            }
        }
        else
        {
            matchedCount = table.RowCount;
            int end = Math.Min(table.RowCount, start + max);
            for (int r = start; r < end; r++)
            {
                ReadOnlySpan<byte> span = table.GetRowSpan(r);
                int previewLen = Math.Min(span.Length, 32);
                rows.Add(new Dictionary<string, object?>
                {
                    ["__rowIndex"] = r,
                    ["rawHex"] = Convert.ToHexString(span[..previewLen]),
                });
            }

            if (end < table.RowCount)
            {
                hasMore = true;
                nextOffset = end;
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
            columnInfos,
            rows,
            Offset: start,
            NextOffset: nextOffset,
            HasMore: hasMore,
            MatchedCount: matchedCount);
    }

    /// <summary>
    /// Validates a single <c>.datc64</c> / <c>.datcl64</c> cell edit against the column's schema type,
    /// numeric bounds, finite-float constraint, boolean syntax, and optional foreign-key row bounds.
    /// </summary>
    public static bool TryValidateDatCellValue(
        Dat64ColumnSchema col,
        string? rawValue,
        int? targetTableRowCount,
        out object? parsedValue,
        out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(col);
        parsedValue = null;
        errorMessage = null;

        if (col.IsArray || col.IsInterval)
        {
            errorMessage = $"Column '{col.Name}' ({col.Type}[]) is an array/interval column and cannot be edited as a single scalar cell.";
            return false;
        }

        string trimmed = (rawValue ?? string.Empty).Trim();

        switch (col.Type)
        {
            case Dat64ColumnType.Bool:
            {
                if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) || trimmed == "1")
                {
                    parsedValue = true;
                    return true;
                }

                if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase) || trimmed == "0")
                {
                    parsedValue = false;
                    return true;
                }

                errorMessage = $"Invalid boolean value '{rawValue}' for column '{col.Name}'. Expected true, false, 1, or 0.";
                return false;
            }

            case Dat64ColumnType.I8:
            {
                if (!sbyte.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out sbyte v))
                {
                    errorMessage = $"Invalid sbyte (int8) value '{rawValue}' for column '{col.Name}'. Expected an integer in [{sbyte.MinValue}..{sbyte.MaxValue}].";
                    return false;
                }

                parsedValue = v;
                return true;
            }

            case Dat64ColumnType.U8:
            {
                if (!byte.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte v))
                {
                    errorMessage = $"Invalid byte (uint8) value '{rawValue}' for column '{col.Name}'. Expected an integer in [{byte.MinValue}..{byte.MaxValue}].";
                    return false;
                }

                parsedValue = v;
                return true;
            }

            case Dat64ColumnType.I16:
            {
                if (!short.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out short v))
                {
                    errorMessage = $"Invalid int16 value '{rawValue}' for column '{col.Name}'. Expected an integer in [{short.MinValue}..{short.MaxValue}].";
                    return false;
                }

                parsedValue = v;
                return true;
            }

            case Dat64ColumnType.U16:
            {
                if (!ushort.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort v))
                {
                    errorMessage = $"Invalid uint16 value '{rawValue}' for column '{col.Name}'. Expected an integer in [{ushort.MinValue}..{ushort.MaxValue}].";
                    return false;
                }

                parsedValue = v;
                return true;
            }

            case Dat64ColumnType.I32:
            {
                if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                {
                    errorMessage = $"Invalid int32 value '{rawValue}' for column '{col.Name}'. Expected an integer in [{int.MinValue}..{int.MaxValue}].";
                    return false;
                }

                parsedValue = v;
                return true;
            }

            case Dat64ColumnType.U32:
            {
                if (!uint.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint v))
                {
                    errorMessage = $"Invalid uint32 value '{rawValue}' for column '{col.Name}'. Expected an integer in [{uint.MinValue}..{uint.MaxValue}].";
                    return false;
                }

                parsedValue = v;
                return true;
            }

            case Dat64ColumnType.I64:
            {
                if (!long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v))
                {
                    errorMessage = $"Invalid int64 value '{rawValue}' for column '{col.Name}'. Expected an integer in [{long.MinValue}..{long.MaxValue}].";
                    return false;
                }

                parsedValue = v;
                return true;
            }

            case Dat64ColumnType.U64:
            {
                if (!ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong v))
                {
                    errorMessage = $"Invalid uint64 value '{rawValue}' for column '{col.Name}'. Expected an integer in [{ulong.MinValue}..{ulong.MaxValue}].";
                    return false;
                }

                parsedValue = v;
                return true;
            }

            case Dat64ColumnType.F32:
            {
                if (!float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) || !float.IsFinite(v))
                {
                    errorMessage = $"Invalid float32 value '{rawValue}' for column '{col.Name}'. Expected a finite number (NaN/Infinity is not allowed).";
                    return false;
                }

                parsedValue = v;
                return true;
            }

            case Dat64ColumnType.F64:
            {
                if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v))
                {
                    errorMessage = $"Invalid float64 value '{rawValue}' for column '{col.Name}'. Expected a finite number (NaN/Infinity is not allowed).";
                    return false;
                }

                parsedValue = v;
                return true;
            }

            case Dat64ColumnType.String:
            {
                string text = rawValue ?? string.Empty;
                if (InputSanitizer.ContainsUnexpectedControlChars(text))
                {
                    errorMessage = $"String value for column '{col.Name}' contains NUL or unexpected control characters.";
                    return false;
                }

                parsedValue = text;
                return true;
            }

            case Dat64ColumnType.Row:
            case Dat64ColumnType.ForeignRow:
            {
                if (trimmed.Length == 0
                    || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase)
                    || trimmed == "-1"
                    || trimmed == Dat64Table.NullForeignRow.ToString(CultureInfo.InvariantCulture))
                {
                    parsedValue = (ulong?)null;
                    return true;
                }

                if (!ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong rowIdx))
                {
                    errorMessage = $"Invalid foreign-key row index '{rawValue}' for column '{col.Name}'. Expected a non-negative integer or null/-1.";
                    return false;
                }

                if (targetTableRowCount.HasValue && rowIdx >= (ulong)targetTableRowCount.Value)
                {
                    errorMessage = $"Foreign-key row index {rowIdx} for column '{col.Name}' is out of bounds (target table '{col.ReferenceTable ?? "self"}' has {targetTableRowCount.Value} row(s)).";
                    return false;
                }

                parsedValue = (ulong?)rowIdx;
                return true;
            }

            case Dat64ColumnType.EnumRow:
            {
                if (trimmed.Length == 0
                    || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase)
                    || trimmed == "-1"
                    || trimmed == Dat64Table.NullEnumRow.ToString(CultureInfo.InvariantCulture))
                {
                    parsedValue = (uint?)null;
                    return true;
                }

                if (!uint.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint enumVal))
                {
                    errorMessage = $"Invalid enum row value '{rawValue}' for column '{col.Name}'. Expected a uint32 or null/-1.";
                    return false;
                }

                parsedValue = (uint?)enumVal;
                return true;
            }

            default:
                errorMessage = $"Unsupported column type '{col.Type}' for column '{col.Name}'.";
                return false;
        }
    }

    private static bool IsIdentityDatColumn(string tableName, Dat64TableSchema schema, Dat64ColumnSchema col)
    {
        if (col.Name.Equals("HASH32", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (col.IsUnique && col.Name.Equals("Id", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (tableName.Equals("Stats", StringComparison.OrdinalIgnoreCase)
            && col.Name.Equals("Id", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return schema.PrimaryIdColumn is not null
               && string.Equals(schema.PrimaryIdColumn.Name, col.Name, StringComparison.OrdinalIgnoreCase)
               && col.IsUnique;
    }

    private static bool TryValidateModsStatRange(
        Dat64Table table,
        int rowIndex,
        Dat64TableSchema schema,
        Dat64ColumnSchema col,
        object? parsedValue,
        out string? errorMessage)
    {
        errorMessage = null;
        if (parsedValue is null || !col.Name.StartsWith("Stat", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        bool isMin = col.Name.EndsWith("Min", StringComparison.OrdinalIgnoreCase);
        bool isMax = col.Name.EndsWith("Max", StringComparison.OrdinalIgnoreCase);
        if (!isMin && !isMax)
        {
            return true;
        }

        string digits = col.Name[4..^3];
        if (digits.Length == 0 || !digits.All(char.IsDigit))
        {
            return true;
        }

        string peerName = isMin ? $"Stat{digits}Max" : $"Stat{digits}Min";
        if (!schema.TryResolveColumn(peerName, out Dat64ColumnSchema? peerCol) || peerCol is null)
        {
            return true;
        }

        object? peerObj = ReadCellSafe(table, rowIndex, peerCol);
        if (peerObj is null)
        {
            return true;
        }

        int newVal;
        int peerVal;
        try
        {
            newVal = Convert.ToInt32(parsedValue, CultureInfo.InvariantCulture);
            peerVal = Convert.ToInt32(peerObj, CultureInfo.InvariantCulture);
        }
        catch
        {
            return true;
        }

        int minVal = isMin ? newVal : peerVal;
        int maxVal = isMax ? newVal : peerVal;
        if (minVal > maxVal)
        {
            errorMessage = $"Invalid Mods stat range on row {rowIndex}: Stat{digits}Min ({minVal}) must be <= Stat{digits}Max ({maxVal}).";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Strictly validates and edits a single scalar cell in a <c>.datc64</c> / <c>.datcl64</c> table,
    /// verifies round-trip integrity, and commits via <see cref="DocumentSession.CommitSingleFile{T}"/>.
    /// </summary>
    public AssetOperationResult<DatCellEditResult> EditDatCell(
        string virtualPath,
        int rowIndex,
        string columnName,
        string? rawValue,
        string? tableName = null,
        bool dryRun = false,
        string? schemaDir = null,
        bool force = false)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        if (string.IsNullOrWhiteSpace(columnName))
        {
            return AssetOperationResult<DatCellEditResult>.Failure(
                EditorErrorCodes.InvalidArgument,
                "Column name must not be empty.",
                dryRun: dryRun);
        }

        if (!_session.Workspace.TryReadBytes(canonical, out byte[] bytes, out _))
        {
            return AssetOperationResult<DatCellEditResult>.Failure(
                EditorErrorCodes.NotFound,
                $"DAT64 asset not found: '{canonical}'.",
                dryRun: dryRun);
        }

        bool isUtf32 = canonical.EndsWith(".datcl64", StringComparison.OrdinalIgnoreCase);
        Dat64Table table;
        try
        {
            table = Dat64Table.Parse(bytes, utf32Strings: isUtf32);
        }
        catch (Exception ex)
        {
            return AssetOperationResult<DatCellEditResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"Cannot parse '{canonical}': {ex.Message}",
                [new EditorDiagnostic("DAT_PARSE", "error", canonical, "root", ex.Message)],
                dryRun: dryRun);
        }

        if (rowIndex < 0 || rowIndex >= table.RowCount)
        {
            return AssetOperationResult<DatCellEditResult>.Failure(
                EditorErrorCodes.InvalidArgument,
                $"Row index {rowIndex} is out of bounds for '{canonical}' (RowCount={table.RowCount}).",
                dryRun: dryRun);
        }

        string resolvedName = !string.IsNullOrWhiteSpace(tableName)
            ? tableName.Trim()
            : Path.GetFileNameWithoutExtension(canonical);

        Dat64SchemaRegistry registry = ResolveSchemaRegistry(schemaDir);
        if (!registry.Tables.TryGetValue(resolvedName, out Dat64TableSchema? schema)
            || schema is null
            || (table.RowCount > 0 && schema.RowStride != table.RowStride))
        {
            return AssetOperationResult<DatCellEditResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"No matching schema found for '{canonical}' (table '{resolvedName}', stride={table.RowStride}).",
                dryRun: dryRun);
        }

        if (!schema.TryResolveColumn(columnName.Trim(), out Dat64ColumnSchema? col) || col is null)
        {
            return AssetOperationResult<DatCellEditResult>.Failure(
                EditorErrorCodes.NotFound,
                $"Column '{columnName}' not found in '{resolvedName}'.",
                dryRun: dryRun);
        }

        if (!force && IsIdentityDatColumn(resolvedName, schema, col))
        {
            string msg = $"Column '{resolvedName}.{col.Name}' is a primary-key/identity column. Pass --force to override.";
            return AssetOperationResult<DatCellEditResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                msg,
                [new EditorDiagnostic("DAT_IDENTITY_COLUMN", "error", canonical, $"row[{rowIndex}].{col.Name}", msg)],
                dryRun: dryRun);
        }

        int? targetTableRowCount = ResolveForeignTargetRowCount(canonical, table, col);
        if (!TryValidateDatCellValue(col, rawValue, targetTableRowCount, out object? parsedValue, out string? validationError))
        {
            return AssetOperationResult<DatCellEditResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                validationError ?? $"Invalid value '{rawValue}' for column '{col.Name}'.",
                [new EditorDiagnostic("DAT_CELL_TYPE", "error", canonical, $"row[{rowIndex}].{col.Name}", validationError ?? "Invalid cell value.")],
                dryRun: dryRun);
        }

        if (resolvedName.Equals("Mods", StringComparison.OrdinalIgnoreCase)
            && !TryValidateModsStatRange(table, rowIndex, schema, col, parsedValue, out string? rangeError))
        {
            return AssetOperationResult<DatCellEditResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                rangeError ?? $"Invalid stat range for '{col.Name}'.",
                [new EditorDiagnostic("DAT_STAT_RANGE", "error", canonical, $"row[{rowIndex}].{col.Name}", rangeError ?? "StatNMin must be <= StatNMax.")],
                dryRun: dryRun);
        }

        object? beforeObj = ReadCellSafe(table, rowIndex, col);
        string? beforeText = beforeObj is null ? null : Convert.ToString(beforeObj, CultureInfo.InvariantCulture);

        var patcher = new Dat64TablePatcher(table);
        byte[] row = patcher.CloneRow(rowIndex);

        switch (col.Type)
        {
            case Dat64ColumnType.Bool:
                Dat64TablePatcher.WriteBool(row, col.Offset, (bool)parsedValue!);
                break;
            case Dat64ColumnType.I8:
                Dat64TablePatcher.WriteSByte(row, col.Offset, (sbyte)parsedValue!);
                break;
            case Dat64ColumnType.U8:
                Dat64TablePatcher.WriteByte(row, col.Offset, (byte)parsedValue!);
                break;
            case Dat64ColumnType.I16:
                Dat64TablePatcher.WriteInt16(row, col.Offset, (short)parsedValue!);
                break;
            case Dat64ColumnType.U16:
                Dat64TablePatcher.WriteUInt16(row, col.Offset, (ushort)parsedValue!);
                break;
            case Dat64ColumnType.I32:
                Dat64TablePatcher.WriteInt32(row, col.Offset, (int)parsedValue!);
                break;
            case Dat64ColumnType.U32:
                Dat64TablePatcher.WriteUInt32(row, col.Offset, (uint)parsedValue!);
                break;
            case Dat64ColumnType.I64:
                Dat64TablePatcher.WriteInt64(row, col.Offset, (long)parsedValue!);
                break;
            case Dat64ColumnType.U64:
                Dat64TablePatcher.WriteUInt64(row, col.Offset, (ulong)parsedValue!);
                break;
            case Dat64ColumnType.F32:
                Dat64TablePatcher.WriteSingle(row, col.Offset, (float)parsedValue!);
                break;
            case Dat64ColumnType.F64:
                Dat64TablePatcher.WriteDouble(row, col.Offset, (double)parsedValue!);
                break;
            case Dat64ColumnType.String:
                patcher.SetStringFresh(row, col.Offset, (string)parsedValue!);
                break;
            case Dat64ColumnType.Row:
                Dat64TablePatcher.WriteRow(row, col.Offset, (ulong?)parsedValue);
                break;
            case Dat64ColumnType.ForeignRow:
                Dat64TablePatcher.WriteForeignRow(row, col.Offset, (ulong?)parsedValue);
                break;
            case Dat64ColumnType.EnumRow:
                Dat64TablePatcher.WriteEnumRow(row, col.Offset, (uint?)parsedValue);
                break;
        }

        patcher.UpdateRow(rowIndex, row);
        Dat64Table verified = patcher.BuildAndVerify();
        byte[] newBytes = verified.Serialize();

        object? afterObj = ReadCellSafe(verified, rowIndex, col);
        string? afterText = afterObj is null ? null : Convert.ToString(afterObj, CultureInfo.InvariantCulture);

        var diff = new SemanticDiff(
            $"Updated {resolvedName}[{rowIndex}].{col.Name} in {canonical}.",
            [new SemanticDiffEntry("modified", $"row[{rowIndex}].{col.Name}", beforeText, afterText)]);

        var result = new DatCellEditResult(
            canonical,
            rowIndex,
            col.Name,
            col.Type.ToString(),
            beforeText,
            afterText);

        return _session.CommitSingleFile(
            canonical,
            newBytes,
            $"dat_edit:{resolvedName}[{rowIndex}].{col.Name}",
            diff,
            [],
            result,
            dryRun);
    }

    /// <summary>
    /// Appends a new row to a <c>.datc64</c> / <c>.datcl64</c> table by either deep-cloning
    /// <paramref name="templateRowIndex"/> or creating a schema-blank row, then applying optional
    /// <paramref name="initialValues"/>, verifying round-trip integrity, and committing atomically.
    /// </summary>
    public AssetOperationResult<DatRowInsertResult> InsertDatRow(
        string virtualPath,
        int? templateRowIndex = null,
        IReadOnlyDictionary<string, string?>? initialValues = null,
        string? tableName = null,
        string? schemaDir = null,
        bool dryRun = false)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        if (!_session.Workspace.TryReadBytes(canonical, out byte[] bytes, out _))
        {
            return AssetOperationResult<DatRowInsertResult>.Failure(
                EditorErrorCodes.NotFound,
                $"DAT64 asset not found: '{canonical}'.",
                dryRun: dryRun);
        }

        bool isUtf32 = canonical.EndsWith(".datcl64", StringComparison.OrdinalIgnoreCase);
        Dat64Table table;
        try
        {
            table = Dat64Table.Parse(bytes, utf32Strings: isUtf32);
        }
        catch (Exception ex)
        {
            return AssetOperationResult<DatRowInsertResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"Cannot parse '{canonical}': {ex.Message}",
                [new EditorDiagnostic("DAT_PARSE", "error", canonical, "root", ex.Message)],
                dryRun: dryRun);
        }

        string resolvedName = !string.IsNullOrWhiteSpace(tableName)
            ? tableName.Trim()
            : Path.GetFileNameWithoutExtension(canonical);

        Dat64SchemaRegistry registry = ResolveSchemaRegistry(schemaDir);
        if (!registry.Tables.TryGetValue(resolvedName, out Dat64TableSchema? schema)
            || schema is null
            || (table.RowCount > 0 && schema.RowStride != table.RowStride))
        {
            return AssetOperationResult<DatRowInsertResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"No matching schema found for '{canonical}' (table '{resolvedName}', stride={table.RowStride}).",
                dryRun: dryRun);
        }

        if (templateRowIndex.HasValue && (templateRowIndex.Value < 0 || templateRowIndex.Value >= table.RowCount))
        {
            return AssetOperationResult<DatRowInsertResult>.Failure(
                EditorErrorCodes.InvalidArgument,
                $"Template row index {templateRowIndex.Value} is out of bounds for '{canonical}' (RowCount={table.RowCount}).",
                dryRun: dryRun);
        }

        Dat64Table baseTable = table.RowCount == 0 && table.RowStride == 0
            ? new Dat64Table(0, schema.RowStride, [], table.VariableSection.ToArray(), isUtf32)
            : table;

        var patcher = new Dat64TablePatcher(baseTable);
        byte[] newRow = templateRowIndex.HasValue
            ? patcher.CloneRowDeep(templateRowIndex.Value, schema)
            : patcher.CreateBlankRow(schema);

        if (initialValues is not null)
        {
            foreach (KeyValuePair<string, string?> kv in initialValues)
            {
                if (!schema.TryResolveColumn(kv.Key.Trim(), out Dat64ColumnSchema? col) || col is null)
                {
                    return AssetOperationResult<DatRowInsertResult>.Failure(
                        EditorErrorCodes.NotFound,
                        $"Column '{kv.Key}' not found in '{resolvedName}'.",
                        dryRun: dryRun);
                }

                int? targetCount = ResolveForeignTargetRowCount(canonical, baseTable, col);
                if (!TryValidateDatCellValue(col, kv.Value, targetCount, out object? parsed, out string? err))
                {
                    return AssetOperationResult<DatRowInsertResult>.Failure(
                        EditorErrorCodes.ValidationFailed,
                        err ?? $"Invalid value '{kv.Value}' for column '{col.Name}'.",
                        [new EditorDiagnostic("DAT_CELL_TYPE", "error", canonical, $"newRow.{col.Name}", err ?? "Invalid value.")],
                        dryRun: dryRun);
                }

                WriteScalarToRow(patcher, newRow, col, parsed);
            }
        }

        int insertedIndex = patcher.AppendRow(newRow);
        Dat64Table verified = patcher.BuildAndVerify();
        byte[] newBytes = verified.Serialize();

        var diff = new SemanticDiff(
            $"Inserted row #{insertedIndex} into {resolvedName} ({canonical}).",
            [new SemanticDiffEntry("added", $"row[{insertedIndex}]", null, templateRowIndex.HasValue ? $"cloned from row[{templateRowIndex.Value}]" : "blank default row")]);

        var result = new DatRowInsertResult(canonical, resolvedName, insertedIndex, verified.RowCount, templateRowIndex);
        return _session.CommitSingleFile(
            canonical,
            newBytes,
            $"dat_insert_row:{resolvedName}[{insertedIndex}]",
            diff,
            [],
            result,
            dryRun);
    }

    /// <summary>
    /// Removes a row at <paramref name="rowIndex"/> from a <c>.datc64</c> / <c>.datcl64</c> table,
    /// verifies round-trip integrity, and commits atomically.
    /// </summary>
    public AssetOperationResult<DatRowDeleteResult> DeleteDatRow(
        string virtualPath,
        int rowIndex,
        string? tableName = null,
        string? schemaDir = null,
        bool dryRun = false)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        if (!_session.Workspace.TryReadBytes(canonical, out byte[] bytes, out _))
        {
            return AssetOperationResult<DatRowDeleteResult>.Failure(
                EditorErrorCodes.NotFound,
                $"DAT64 asset not found: '{canonical}'.",
                dryRun: dryRun);
        }

        bool isUtf32 = canonical.EndsWith(".datcl64", StringComparison.OrdinalIgnoreCase);
        Dat64Table table;
        try
        {
            table = Dat64Table.Parse(bytes, utf32Strings: isUtf32);
        }
        catch (Exception ex)
        {
            return AssetOperationResult<DatRowDeleteResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"Cannot parse '{canonical}': {ex.Message}",
                [new EditorDiagnostic("DAT_PARSE", "error", canonical, "root", ex.Message)],
                dryRun: dryRun);
        }

        if (rowIndex < 0 || rowIndex >= table.RowCount)
        {
            return AssetOperationResult<DatRowDeleteResult>.Failure(
                EditorErrorCodes.InvalidArgument,
                $"Row index {rowIndex} is out of bounds for '{canonical}' (RowCount={table.RowCount}).",
                dryRun: dryRun);
        }

        string resolvedName = !string.IsNullOrWhiteSpace(tableName)
            ? tableName.Trim()
            : Path.GetFileNameWithoutExtension(canonical);

        // Validate schemaDir if caller explicitly passed one.
        if (!string.IsNullOrWhiteSpace(schemaDir))
        {
            _ = ResolveSchemaRegistry(schemaDir);
        }

        int newRowCount = table.RowCount - 1;
        int stride = table.RowStride;
        byte[] newFixed = new byte[newRowCount * stride];
        ReadOnlySpan<byte> oldFixed = table.FixedRows.Span;
        int beforeBytesCount = rowIndex * stride;
        if (beforeBytesCount > 0)
        {
            oldFixed[..beforeBytesCount].CopyTo(newFixed.AsSpan(0, beforeBytesCount));
        }

        int afterStart = (rowIndex + 1) * stride;
        int afterBytesCount = oldFixed.Length - afterStart;
        if (afterBytesCount > 0)
        {
            oldFixed.Slice(afterStart, afterBytesCount).CopyTo(newFixed.AsSpan(beforeBytesCount, afterBytesCount));
        }

        var rebuilt = new Dat64Table(newRowCount, newRowCount == 0 ? 0 : stride, newFixed, table.VariableSection.ToArray(), isUtf32);
        byte[] newBytes = rebuilt.Serialize();
        Dat64Table verified = Dat64Table.Parse(newBytes, utf32Strings: isUtf32);

        var diff = new SemanticDiff(
            $"Deleted row #{rowIndex} from {resolvedName} ({canonical}).",
            [new SemanticDiffEntry("removed", $"row[{rowIndex}]", $"row[{rowIndex}]", null)]);

        var result = new DatRowDeleteResult(canonical, resolvedName, rowIndex, verified.RowCount);
        return _session.CommitSingleFile(
            canonical,
            newBytes,
            $"dat_delete_row:{resolvedName}[{rowIndex}]",
            diff,
            [],
            result,
            dryRun);
    }

    /// <summary>
    /// Validates and replaces an array column cell (<c>bool[]</c>, integer/float arrays, <c>string[]</c>,
    /// <c>row[]</c>, <c>foreignrow[]</c>, <c>enumrow[]</c>) in a <c>.datc64</c> / <c>.datcl64</c> table.
    /// </summary>
    public AssetOperationResult<DatArrayCellEditResult> EditDatArrayCell(
        string virtualPath,
        int rowIndex,
        string columnName,
        IReadOnlyList<string> values,
        string? tableName = null,
        string? schemaDir = null,
        bool dryRun = false)
    {
        ArgumentNullException.ThrowIfNull(values);
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        if (string.IsNullOrWhiteSpace(columnName))
        {
            return AssetOperationResult<DatArrayCellEditResult>.Failure(
                EditorErrorCodes.InvalidArgument,
                "Column name must not be empty.",
                dryRun: dryRun);
        }

        if (!_session.Workspace.TryReadBytes(canonical, out byte[] bytes, out _))
        {
            return AssetOperationResult<DatArrayCellEditResult>.Failure(
                EditorErrorCodes.NotFound,
                $"DAT64 asset not found: '{canonical}'.",
                dryRun: dryRun);
        }

        bool isUtf32 = canonical.EndsWith(".datcl64", StringComparison.OrdinalIgnoreCase);
        Dat64Table table;
        try
        {
            table = Dat64Table.Parse(bytes, utf32Strings: isUtf32);
        }
        catch (Exception ex)
        {
            return AssetOperationResult<DatArrayCellEditResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"Cannot parse '{canonical}': {ex.Message}",
                [new EditorDiagnostic("DAT_PARSE", "error", canonical, "root", ex.Message)],
                dryRun: dryRun);
        }

        if (rowIndex < 0 || rowIndex >= table.RowCount)
        {
            return AssetOperationResult<DatArrayCellEditResult>.Failure(
                EditorErrorCodes.InvalidArgument,
                $"Row index {rowIndex} is out of bounds for '{canonical}' (RowCount={table.RowCount}).",
                dryRun: dryRun);
        }

        string resolvedName = !string.IsNullOrWhiteSpace(tableName)
            ? tableName.Trim()
            : Path.GetFileNameWithoutExtension(canonical);

        Dat64SchemaRegistry registry = ResolveSchemaRegistry(schemaDir);
        if (!registry.Tables.TryGetValue(resolvedName, out Dat64TableSchema? schema)
            || schema is null
            || (table.RowCount > 0 && schema.RowStride != table.RowStride))
        {
            return AssetOperationResult<DatArrayCellEditResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"No matching schema found for '{canonical}' (table '{resolvedName}', stride={table.RowStride}).",
                dryRun: dryRun);
        }

        if (!schema.TryResolveColumn(columnName.Trim(), out Dat64ColumnSchema? col) || col is null)
        {
            return AssetOperationResult<DatArrayCellEditResult>.Failure(
                EditorErrorCodes.NotFound,
                $"Column '{columnName}' not found in '{resolvedName}'.",
                dryRun: dryRun);
        }

        if (!col.IsArray || col.IsOpaqueArray || col.IsInterval)
        {
            return AssetOperationResult<DatArrayCellEditResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"Column '{col.Name}' ({col.Type}) is not a supported typed array column.",
                dryRun: dryRun);
        }

        var elementCol = col with { IsArray = false, IsInterval = false };
        int? targetTableRowCount = ResolveForeignTargetRowCount(canonical, table, elementCol);
        var parsedItems = new List<object?>(values.Count);

        for (int i = 0; i < values.Count; i++)
        {
            if (!TryValidateDatCellValue(elementCol, values[i], targetTableRowCount, out object? parsed, out string? err))
            {
                return AssetOperationResult<DatArrayCellEditResult>.Failure(
                    EditorErrorCodes.ValidationFailed,
                    $"Element [{i}] of '{col.Name}': {err}",
                    [new EditorDiagnostic("DAT_ARRAY_ELEMENT", "error", canonical, $"row[{rowIndex}].{col.Name}[{i}]", err ?? "Invalid array element.")],
                    dryRun: dryRun);
            }

            if (col.Type is Dat64ColumnType.Row or Dat64ColumnType.ForeignRow && parsed is null)
            {
                return AssetOperationResult<DatArrayCellEditResult>.Failure(
                    EditorErrorCodes.ValidationFailed,
                    $"Element [{i}] of '{col.Name}': null row reference is not allowed in row[]/foreignrow[] arrays.",
                    dryRun: dryRun);
            }

            if (col.Type == Dat64ColumnType.EnumRow && parsed is null)
            {
                return AssetOperationResult<DatArrayCellEditResult>.Failure(
                    EditorErrorCodes.ValidationFailed,
                    $"Element [{i}] of '{col.Name}': null enum value is not allowed in enumrow[] arrays.",
                    dryRun: dryRun);
            }

            parsedItems.Add(parsed);
        }

        var patcher = new Dat64TablePatcher(table);
        IReadOnlyList<string> beforeValues = ReadArrayAsStrings(patcher, rowIndex, col);
        byte[] row = patcher.CloneRow(rowIndex);

        switch (col.Type)
        {
            case Dat64ColumnType.Bool:
                patcher.SetBoolArray(row, col.Offset, parsedItems.Select(static x => (bool)x!).ToArray());
                break;
            case Dat64ColumnType.I8:
                patcher.SetSByteArray(row, col.Offset, parsedItems.Select(static x => (sbyte)x!).ToArray());
                break;
            case Dat64ColumnType.U8:
                patcher.SetByteArray(row, col.Offset, parsedItems.Select(static x => (byte)x!).ToArray());
                break;
            case Dat64ColumnType.I16:
                patcher.SetInt16Array(row, col.Offset, parsedItems.Select(static x => (short)x!).ToArray());
                break;
            case Dat64ColumnType.U16:
                patcher.SetUInt16Array(row, col.Offset, parsedItems.Select(static x => (ushort)x!).ToArray());
                break;
            case Dat64ColumnType.I32:
                patcher.SetInt32Array(row, col.Offset, parsedItems.Select(static x => (int)x!).ToArray());
                break;
            case Dat64ColumnType.U32:
                patcher.SetUInt32Array(row, col.Offset, parsedItems.Select(static x => (uint)x!).ToArray());
                break;
            case Dat64ColumnType.I64:
                patcher.SetInt64Array(row, col.Offset, parsedItems.Select(static x => (long)x!).ToArray());
                break;
            case Dat64ColumnType.U64:
                patcher.SetUInt64Array(row, col.Offset, parsedItems.Select(static x => (ulong)x!).ToArray());
                break;
            case Dat64ColumnType.F32:
                patcher.SetSingleArray(row, col.Offset, parsedItems.Select(static x => (float)x!).ToArray());
                break;
            case Dat64ColumnType.F64:
                patcher.SetDoubleArray(row, col.Offset, parsedItems.Select(static x => (double)x!).ToArray());
                break;
            case Dat64ColumnType.String:
                patcher.SetStringArray(row, col.Offset, parsedItems.Select(static x => (string)x!).ToList());
                break;
            case Dat64ColumnType.Row:
                patcher.SetRowArray(row, col.Offset, parsedItems.Select(static x => ((ulong?)x)!.Value).ToArray());
                break;
            case Dat64ColumnType.ForeignRow:
                patcher.SetForeignRowArray(row, col.Offset, parsedItems.Select(static x => ((ulong?)x)!.Value).ToArray());
                break;
            case Dat64ColumnType.EnumRow:
                patcher.SetEnumRowArray(row, col.Offset, parsedItems.Select(static x => ((uint?)x)!.Value).ToArray());
                break;
            default:
                return AssetOperationResult<DatArrayCellEditResult>.Failure(
                    EditorErrorCodes.ValidationFailed,
                    $"Unsupported array element type '{col.Type}' for column '{col.Name}'.",
                    dryRun: dryRun);
        }

        patcher.UpdateRow(rowIndex, row);
        Dat64Table verified = patcher.BuildAndVerify();
        byte[] newBytes = verified.Serialize();

        var verifyPatcher = new Dat64TablePatcher(verified);
        IReadOnlyList<string> afterValues = ReadArrayAsStrings(verifyPatcher, rowIndex, col);

        var diff = new SemanticDiff(
            $"Updated array {resolvedName}[{rowIndex}].{col.Name} in {canonical}.",
            [new SemanticDiffEntry("modified", $"row[{rowIndex}].{col.Name}", $"[{string.Join(", ", beforeValues)}]", $"[{string.Join(", ", afterValues)}]")]);

        var result = new DatArrayCellEditResult(
            canonical,
            rowIndex,
            col.Name,
            col.Type.ToString(),
            beforeValues,
            afterValues);

        return _session.CommitSingleFile(
            canonical,
            newBytes,
            $"dat_edit_array:{resolvedName}[{rowIndex}].{col.Name}",
            diff,
            [],
            result,
            dryRun);
    }

    /// <summary>
    /// Validates and applies multiple scalar/array cell edits to a single DAT64 row in memory,
    /// validates paired <c>StatNMin &lt;= StatNMax</c> constraints on the staged row, and commits
    /// the entire row update in a single <see cref="DocumentSession.CommitSingleFile{T}"/> transaction.
    /// </summary>
    public AssetOperationResult<DatRowEditResult> EditDatRow(
        string virtualPath,
        int rowIndex,
        IReadOnlyList<DatRowCellEdit> edits,
        string? tableName = null,
        bool dryRun = false,
        string? schemaDir = null,
        bool force = false)
    {
        ArgumentNullException.ThrowIfNull(edits);
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        if (edits.Count == 0)
        {
            return AssetOperationResult<DatRowEditResult>.Failure(
                EditorErrorCodes.InvalidArgument,
                "At least one cell edit is required.",
                dryRun: dryRun);
        }

        if (!_session.Workspace.TryReadBytes(canonical, out byte[] bytes, out _))
        {
            return AssetOperationResult<DatRowEditResult>.Failure(
                EditorErrorCodes.NotFound,
                $"DAT64 asset not found: '{canonical}'.",
                dryRun: dryRun);
        }

        bool isUtf32 = canonical.EndsWith(".datcl64", StringComparison.OrdinalIgnoreCase);
        Dat64Table table;
        try
        {
            table = Dat64Table.Parse(bytes, utf32Strings: isUtf32);
        }
        catch (Exception ex)
        {
            return AssetOperationResult<DatRowEditResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"Cannot parse '{canonical}': {ex.Message}",
                [new EditorDiagnostic("DAT_PARSE", "error", canonical, "root", ex.Message)],
                dryRun: dryRun);
        }

        if (rowIndex < 0 || rowIndex >= table.RowCount)
        {
            return AssetOperationResult<DatRowEditResult>.Failure(
                EditorErrorCodes.InvalidArgument,
                $"Row index {rowIndex} is out of bounds for '{canonical}' (RowCount={table.RowCount}).",
                dryRun: dryRun);
        }

        string resolvedName = !string.IsNullOrWhiteSpace(tableName)
            ? tableName.Trim()
            : Path.GetFileNameWithoutExtension(canonical);

        Dat64SchemaRegistry registry = ResolveSchemaRegistry(schemaDir);
        if (!registry.Tables.TryGetValue(resolvedName, out Dat64TableSchema? schema)
            || schema is null
            || (table.RowCount > 0 && schema.RowStride != table.RowStride))
        {
            return AssetOperationResult<DatRowEditResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"No matching schema found for '{canonical}' (table '{resolvedName}', stride={table.RowStride}).",
                dryRun: dryRun);
        }

        var patcher = new Dat64TablePatcher(table);
        byte[] row = patcher.CloneRow(rowIndex);
        var touchedStatCols = new List<Dat64ColumnSchema>();
        var pendingDiffs = new List<(Dat64ColumnSchema Col, bool IsArray, string? BeforeText)>(edits.Count);

        foreach (DatRowCellEdit edit in edits)
        {
            if (string.IsNullOrWhiteSpace(edit.ColumnName))
            {
                return AssetOperationResult<DatRowEditResult>.Failure(
                    EditorErrorCodes.InvalidArgument,
                    "Column name must not be empty.",
                    dryRun: dryRun);
            }

            if (!schema.TryResolveColumn(edit.ColumnName.Trim(), out Dat64ColumnSchema? col) || col is null)
            {
                return AssetOperationResult<DatRowEditResult>.Failure(
                    EditorErrorCodes.NotFound,
                    $"Column '{edit.ColumnName}' not found in '{resolvedName}'.",
                    dryRun: dryRun);
            }

            if (edit.IsArray || col.IsArray)
            {
                if (!col.IsArray || col.IsOpaqueArray || col.IsInterval)
                {
                    return AssetOperationResult<DatRowEditResult>.Failure(
                        EditorErrorCodes.ValidationFailed,
                        $"Column '{col.Name}' ({col.Type}) is not a supported typed array column.",
                        dryRun: dryRun);
                }

                IReadOnlyList<string> values = edit.ArrayValues ?? [];
                var elementCol = col with { IsArray = false, IsInterval = false };
                int? targetTableRowCount = ResolveForeignTargetRowCount(canonical, table, elementCol);
                var parsedItems = new List<object?>(values.Count);

                for (int i = 0; i < values.Count; i++)
                {
                    if (!TryValidateDatCellValue(elementCol, values[i], targetTableRowCount, out object? parsed, out string? err))
                    {
                        return AssetOperationResult<DatRowEditResult>.Failure(
                            EditorErrorCodes.ValidationFailed,
                            $"Element [{i}] of '{col.Name}': {err}",
                            [new EditorDiagnostic("DAT_ARRAY_ELEMENT", "error", canonical, $"row[{rowIndex}].{col.Name}[{i}]", err ?? "Invalid array element.")],
                            dryRun: dryRun);
                    }

                    if (col.Type is Dat64ColumnType.Row or Dat64ColumnType.ForeignRow && parsed is null)
                    {
                        return AssetOperationResult<DatRowEditResult>.Failure(
                            EditorErrorCodes.ValidationFailed,
                            $"Element [{i}] of '{col.Name}': null row reference is not allowed in row[]/foreignrow[] arrays.",
                            dryRun: dryRun);
                    }

                    if (col.Type == Dat64ColumnType.EnumRow && parsed is null)
                    {
                        return AssetOperationResult<DatRowEditResult>.Failure(
                            EditorErrorCodes.ValidationFailed,
                            $"Element [{i}] of '{col.Name}': null enum value is not allowed in enumrow[] arrays.",
                            dryRun: dryRun);
                    }

                    parsedItems.Add(parsed);
                }

                IReadOnlyList<string> beforeValues = ReadArrayAsStrings(patcher, rowIndex, col);
                WriteArrayCell(patcher, row, col, parsedItems);
                pendingDiffs.Add((col, true, $"[{string.Join(", ", beforeValues)}]"));
            }
            else
            {
                if (!force && IsIdentityDatColumn(resolvedName, schema, col))
                {
                    string msg = $"Column '{resolvedName}.{col.Name}' is a primary-key/identity column. Pass --force to override.";
                    return AssetOperationResult<DatRowEditResult>.Failure(
                        EditorErrorCodes.ValidationFailed,
                        msg,
                        [new EditorDiagnostic("DAT_IDENTITY_COLUMN", "error", canonical, $"row[{rowIndex}].{col.Name}", msg)],
                        dryRun: dryRun);
                }

                int? targetTableRowCount = ResolveForeignTargetRowCount(canonical, table, col);
                if (!TryValidateDatCellValue(col, edit.RawValue, targetTableRowCount, out object? parsedValue, out string? validationError))
                {
                    return AssetOperationResult<DatRowEditResult>.Failure(
                        EditorErrorCodes.ValidationFailed,
                        validationError ?? $"Invalid value '{edit.RawValue}' for column '{col.Name}'.",
                        [new EditorDiagnostic("DAT_CELL_TYPE", "error", canonical, $"row[{rowIndex}].{col.Name}", validationError ?? "Invalid cell value.")],
                        dryRun: dryRun);
                }

                object? beforeObj = ReadCellSafe(table, rowIndex, col);
                string? beforeText = beforeObj is null ? null : Convert.ToString(beforeObj, CultureInfo.InvariantCulture);
                WriteScalarCell(patcher, row, col, parsedValue);
                touchedStatCols.Add(col);
                pendingDiffs.Add((col, false, beforeText));
            }
        }

        patcher.UpdateRow(rowIndex, row);
        Dat64Table verified = patcher.BuildAndVerify();

        // Validate paired StatNMin <= StatNMax on the staged row after ALL edited cells are applied.
        if (resolvedName.Equals("Mods", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Dat64ColumnSchema col in touchedStatCols)
            {
                object? stagedVal = ReadCellSafe(verified, rowIndex, col);
                if (!TryValidateModsStatRange(verified, rowIndex, schema, col, stagedVal, out string? rangeError))
                {
                    return AssetOperationResult<DatRowEditResult>.Failure(
                        EditorErrorCodes.ValidationFailed,
                        rangeError ?? $"Invalid stat range for '{col.Name}'.",
                        [new EditorDiagnostic("DAT_STAT_RANGE", "error", canonical, $"row[{rowIndex}].{col.Name}", rangeError ?? "StatNMin must be <= StatNMax.")],
                        dryRun: dryRun);
                }
            }
        }

        byte[] newBytes = verified.Serialize();
        var verifyPatcher = new Dat64TablePatcher(verified);
        var diffEntries = new List<SemanticDiffEntry>(pendingDiffs.Count);
        foreach ((Dat64ColumnSchema col, bool isArray, string? beforeText) in pendingDiffs)
        {
            string? afterText = isArray
                ? $"[{string.Join(", ", ReadArrayAsStrings(verifyPatcher, rowIndex, col))}]"
                : ReadCellSafe(verified, rowIndex, col) is { } afterObj
                    ? Convert.ToString(afterObj, CultureInfo.InvariantCulture)
                    : null;
            diffEntries.Add(new SemanticDiffEntry("modified", $"row[{rowIndex}].{col.Name}", beforeText, afterText));
        }

        var diff = new SemanticDiff(
            $"Updated {diffEntries.Count} cell(s) in row #{rowIndex} of {canonical}.",
            diffEntries);

        var result = new DatRowEditResult(canonical, rowIndex, diffEntries.Count, diffEntries);
        return _session.CommitSingleFile(
            canonical,
            newBytes,
            $"dat_edit_row:{resolvedName}[{rowIndex}]",
            diff,
            [],
            result,
            dryRun);
    }

    private static void WriteScalarCell(Dat64TablePatcher patcher, byte[] row, Dat64ColumnSchema col, object? parsedValue)
    {
        switch (col.Type)
        {
            case Dat64ColumnType.Bool:
                Dat64TablePatcher.WriteBool(row, col.Offset, (bool)parsedValue!);
                break;
            case Dat64ColumnType.I8:
                Dat64TablePatcher.WriteSByte(row, col.Offset, (sbyte)parsedValue!);
                break;
            case Dat64ColumnType.U8:
                Dat64TablePatcher.WriteByte(row, col.Offset, (byte)parsedValue!);
                break;
            case Dat64ColumnType.I16:
                Dat64TablePatcher.WriteInt16(row, col.Offset, (short)parsedValue!);
                break;
            case Dat64ColumnType.U16:
                Dat64TablePatcher.WriteUInt16(row, col.Offset, (ushort)parsedValue!);
                break;
            case Dat64ColumnType.I32:
                Dat64TablePatcher.WriteInt32(row, col.Offset, (int)parsedValue!);
                break;
            case Dat64ColumnType.U32:
                Dat64TablePatcher.WriteUInt32(row, col.Offset, (uint)parsedValue!);
                break;
            case Dat64ColumnType.I64:
                Dat64TablePatcher.WriteInt64(row, col.Offset, (long)parsedValue!);
                break;
            case Dat64ColumnType.U64:
                Dat64TablePatcher.WriteUInt64(row, col.Offset, (ulong)parsedValue!);
                break;
            case Dat64ColumnType.F32:
                Dat64TablePatcher.WriteSingle(row, col.Offset, (float)parsedValue!);
                break;
            case Dat64ColumnType.F64:
                Dat64TablePatcher.WriteDouble(row, col.Offset, (double)parsedValue!);
                break;
            case Dat64ColumnType.String:
                patcher.SetStringFresh(row, col.Offset, (string)parsedValue!);
                break;
            case Dat64ColumnType.Row:
                Dat64TablePatcher.WriteRow(row, col.Offset, (ulong?)parsedValue);
                break;
            case Dat64ColumnType.ForeignRow:
                Dat64TablePatcher.WriteForeignRow(row, col.Offset, (ulong?)parsedValue);
                break;
            case Dat64ColumnType.EnumRow:
                Dat64TablePatcher.WriteEnumRow(row, col.Offset, (uint?)parsedValue);
                break;
        }
    }

    private static void WriteArrayCell(Dat64TablePatcher patcher, byte[] row, Dat64ColumnSchema col, List<object?> parsedItems)
    {
        switch (col.Type)
        {
            case Dat64ColumnType.Bool:
                patcher.SetBoolArray(row, col.Offset, parsedItems.Select(static x => (bool)x!).ToArray());
                break;
            case Dat64ColumnType.I8:
                patcher.SetSByteArray(row, col.Offset, parsedItems.Select(static x => (sbyte)x!).ToArray());
                break;
            case Dat64ColumnType.U8:
                patcher.SetByteArray(row, col.Offset, parsedItems.Select(static x => (byte)x!).ToArray());
                break;
            case Dat64ColumnType.I16:
                patcher.SetInt16Array(row, col.Offset, parsedItems.Select(static x => (short)x!).ToArray());
                break;
            case Dat64ColumnType.U16:
                patcher.SetUInt16Array(row, col.Offset, parsedItems.Select(static x => (ushort)x!).ToArray());
                break;
            case Dat64ColumnType.I32:
                patcher.SetInt32Array(row, col.Offset, parsedItems.Select(static x => (int)x!).ToArray());
                break;
            case Dat64ColumnType.U32:
                patcher.SetUInt32Array(row, col.Offset, parsedItems.Select(static x => (uint)x!).ToArray());
                break;
            case Dat64ColumnType.I64:
                patcher.SetInt64Array(row, col.Offset, parsedItems.Select(static x => (long)x!).ToArray());
                break;
            case Dat64ColumnType.U64:
                patcher.SetUInt64Array(row, col.Offset, parsedItems.Select(static x => (ulong)x!).ToArray());
                break;
            case Dat64ColumnType.F32:
                patcher.SetSingleArray(row, col.Offset, parsedItems.Select(static x => (float)x!).ToArray());
                break;
            case Dat64ColumnType.F64:
                patcher.SetDoubleArray(row, col.Offset, parsedItems.Select(static x => (double)x!).ToArray());
                break;
            case Dat64ColumnType.String:
                patcher.SetStringArray(row, col.Offset, parsedItems.Select(static x => (string)x!).ToList());
                break;
            case Dat64ColumnType.Row:
                patcher.SetRowArray(row, col.Offset, parsedItems.Select(static x => ((ulong?)x)!.Value).ToArray());
                break;
            case Dat64ColumnType.ForeignRow:
                patcher.SetForeignRowArray(row, col.Offset, parsedItems.Select(static x => ((ulong?)x)!.Value).ToArray());
                break;
            case Dat64ColumnType.EnumRow:
                patcher.SetEnumRowArray(row, col.Offset, parsedItems.Select(static x => ((uint?)x)!.Value).ToArray());
                break;
            default:
                throw new EditorException(
                    EditorErrorCodes.ValidationFailed,
                    $"Unsupported array element type '{col.Type}' for column '{col.Name}'.");
        }
    }

    public ModEffectInfo? GetModEffect(int rowIndex, string? schemaDir = null)
    {
        if (!_session.Workspace.TryReadBytes(ModsDatPath, out byte[] bytes, out _))
        {
            return null;
        }

        Dat64Table table = Dat64Table.Parse(bytes, utf32Strings: false);
        if (rowIndex < 0 || rowIndex >= table.RowCount)
        {
            return null;
        }

        if (!TryResolveModsLayout(table, ResolveSchemaRegistry(schemaDir), out ModsLayout? layout) || layout is null)
        {
            return null;
        }

        StatsCatalogCache catalog = GetStatsCatalog();
        string id = layout.IdCol is not null ? table.ReadString(rowIndex, layout.IdCol.Offset) ?? string.Empty : string.Empty;
        string name = layout.NameCol is not null ? table.ReadString(rowIndex, layout.NameCol.Offset) ?? string.Empty : string.Empty;
        int? level = layout.LevelCol is not null ? table.ReadInt32(rowIndex, layout.LevelCol.Offset) : null;

        var slots = new List<ModStatSlotValue>(layout.StatSlots.Count);
        for (int i = 0; i < layout.StatSlots.Count; i++)
        {
            ModSlotColumns slot = layout.StatSlots[i];
            ulong? fk = table.ReadForeignRow(rowIndex, slot.StatKeyCol.Offset);
            if (!fk.HasValue)
            {
                continue;
            }

            int statRow = (int)fk.Value;
            string statId = catalog.ByRowIndex.TryGetValue(statRow, out StatCatalogEntry? entry)
                ? entry.Id
                : $"Stats#{statRow}";
            int minVal = slot.MinCol is not null ? table.ReadInt32(rowIndex, slot.MinCol.Offset) : 0;
            int maxVal = slot.MaxCol is not null ? table.ReadInt32(rowIndex, slot.MaxCol.Offset) : minVal;
            slots.Add(new ModStatSlotValue(i + 1, statId, statRow, minVal, maxVal, entry?.Text));
        }

        return new ModEffectInfo(rowIndex, id, name, level, slots, layout.StatSlots.Count);
    }

    public AssetOperationResult<ModEffectInfo> UpdateModEffect(
        ModEffectUpdateRequest request,
        bool dryRun = false,
        string? schemaDir = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_session.Workspace.TryReadBytes(ModsDatPath, out byte[] bytes, out _))
        {
            return AssetOperationResult<ModEffectInfo>.Failure(
                EditorErrorCodes.NotFound,
                $"'{ModsDatPath}' not found in workspace or stock bundles.",
                dryRun: dryRun);
        }

        Dat64Table table = Dat64Table.Parse(bytes, utf32Strings: false);
        if (request.RowIndex < 0 || request.RowIndex >= table.RowCount)
        {
            return AssetOperationResult<ModEffectInfo>.Failure(
                EditorErrorCodes.InvalidArgument,
                $"Mod row index {request.RowIndex} out of bounds (RowCount={table.RowCount}).",
                dryRun: dryRun);
        }

        if (!TryResolveModsLayout(table, ResolveSchemaRegistry(schemaDir), out ModsLayout? layout) || layout is null)
        {
            return AssetOperationResult<ModEffectInfo>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"'{ModsDatPath}' does not match the Mods schema.",
                dryRun: dryRun);
        }

        if (request.Stats.Count > layout.StatSlots.Count)
        {
            return AssetOperationResult<ModEffectInfo>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"Too many mod stats ({request.Stats.Count}); maximum is {layout.StatSlots.Count}.",
                dryRun: dryRun);
        }

        StatsCatalogCache catalog = GetStatsCatalog();
        var resolvedStats = new List<(ulong StatRow, string StatId, int MinVal, int MaxVal)>(request.Stats.Count);
        foreach (ModStatEditItem item in request.Stats)
        {
            if (string.IsNullOrWhiteSpace(item.StatId))
            {
                continue;
            }

            if (!catalog.ById.TryGetValue(item.StatId.Trim(), out StatCatalogEntry? entry))
            {
                return AssetOperationResult<ModEffectInfo>.Failure(
                    EditorErrorCodes.NotFound,
                    $"Stat '{item.StatId}' not found in Stats.datc64.",
                    dryRun: dryRun);
            }

            resolvedStats.Add(((ulong)entry.RowIndex, entry.Id, item.MinValue, item.MaxValue));
        }

        var patcher = new Dat64TablePatcher(table);
        byte[] row = patcher.CloneRow(request.RowIndex);

        if (layout.NameCol is not null)
        {
            patcher.SetStringFresh(row, layout.NameCol.Offset, request.Name ?? string.Empty);
        }

        if (layout.LevelCol is not null && request.Level.HasValue)
        {
            Dat64TablePatcher.WriteInt32(row, layout.LevelCol.Offset, request.Level.Value);
        }

        for (int i = 0; i < layout.StatSlots.Count; i++)
        {
            ModSlotColumns slot = layout.StatSlots[i];
            if (i < resolvedStats.Count)
            {
                Dat64TablePatcher.WriteForeignRow(row, slot.StatKeyCol.Offset, resolvedStats[i].StatRow);
                if (slot.MinCol is not null) Dat64TablePatcher.WriteInt32(row, slot.MinCol.Offset, resolvedStats[i].MinVal);
                if (slot.MaxCol is not null) Dat64TablePatcher.WriteInt32(row, slot.MaxCol.Offset, resolvedStats[i].MaxVal);
            }
            else
            {
                Dat64TablePatcher.WriteForeignRow(row, slot.StatKeyCol.Offset, null);
                if (slot.MinCol is not null) Dat64TablePatcher.WriteInt32(row, slot.MinCol.Offset, 0);
                if (slot.MaxCol is not null) Dat64TablePatcher.WriteInt32(row, slot.MaxCol.Offset, 0);
            }
        }

        patcher.UpdateRow(request.RowIndex, row);
        Dat64Table verified = patcher.BuildAndVerify();
        byte[] newBytes = verified.Serialize();

        var afterSlots = resolvedStats.Select((s, idx) => new ModStatSlotValue(idx + 1, s.StatId, (int)s.StatRow, s.MinVal, s.MaxVal)).ToList();
        string id = layout.IdCol is not null ? verified.ReadString(request.RowIndex, layout.IdCol.Offset) ?? string.Empty : string.Empty;
        string name = layout.NameCol is not null ? verified.ReadString(request.RowIndex, layout.NameCol.Offset) ?? string.Empty : string.Empty;
        int? level = layout.LevelCol is not null ? verified.ReadInt32(request.RowIndex, layout.LevelCol.Offset) : null;
        var result = new ModEffectInfo(request.RowIndex, id, name, level, afterSlots, layout.StatSlots.Count);

        var diff = new SemanticDiff(
            $"Updated Mods[{request.RowIndex}] ('{name}') with {afterSlots.Count} stat slot(s).",
            [new SemanticDiffEntry("modified", $"Mods[{request.RowIndex}]", null, $"{name} ({afterSlots.Count} stats)")]);

        return _session.CommitSingleFile(
            ModsDatPath,
            newBytes,
            $"mod_edit:Mods[{request.RowIndex}]",
            diff,
            [],
            result,
            dryRun);
    }

    private sealed record ModSlotColumns(Dat64ColumnSchema StatKeyCol, Dat64ColumnSchema? MinCol, Dat64ColumnSchema? MaxCol);

    private sealed record ModsLayout(
        Dat64TableSchema Schema,
        Dat64ColumnSchema? IdCol,
        Dat64ColumnSchema? NameCol,
        Dat64ColumnSchema? LevelCol,
        IReadOnlyList<ModSlotColumns> StatSlots);

    private static bool TryResolveModsLayout(Dat64Table table, Dat64SchemaRegistry registry, out ModsLayout? layout)
    {
        layout = null;
        if (!registry.Tables.TryGetValue("Mods", out Dat64TableSchema? schema)
            || schema is null
            || (table.RowCount > 0 && schema.RowStride != table.RowStride))
        {
            return false;
        }

        schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol);
        schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol);
        schema.TryResolveColumn("Level", out Dat64ColumnSchema? levelCol);

        var slots = new List<ModSlotColumns>(MaxModStatSlots);
        for (int i = 1; i <= MaxModStatSlots; i++)
        {
            if (schema.TryResolveColumn($"StatsKey{i}", out Dat64ColumnSchema? keyCol) && keyCol is not null && !keyCol.IsArray)
            {
                schema.TryResolveColumn($"Stat{i}Min", out Dat64ColumnSchema? minCol);
                schema.TryResolveColumn($"Stat{i}Max", out Dat64ColumnSchema? maxCol);
                slots.Add(new ModSlotColumns(keyCol, minCol, maxCol));
            }
        }

        if (slots.Count == 0)
        {
            return false;
        }

        layout = new ModsLayout(schema, idCol, nameCol, levelCol, slots);
        return true;
    }

    private static void WriteScalarToRow(Dat64TablePatcher patcher, Span<byte> row, Dat64ColumnSchema col, object? parsedValue)
    {
        switch (col.Type)
        {
            case Dat64ColumnType.Bool: Dat64TablePatcher.WriteBool(row, col.Offset, (bool)parsedValue!); break;
            case Dat64ColumnType.I8: Dat64TablePatcher.WriteSByte(row, col.Offset, (sbyte)parsedValue!); break;
            case Dat64ColumnType.U8: Dat64TablePatcher.WriteByte(row, col.Offset, (byte)parsedValue!); break;
            case Dat64ColumnType.I16: Dat64TablePatcher.WriteInt16(row, col.Offset, (short)parsedValue!); break;
            case Dat64ColumnType.U16: Dat64TablePatcher.WriteUInt16(row, col.Offset, (ushort)parsedValue!); break;
            case Dat64ColumnType.I32: Dat64TablePatcher.WriteInt32(row, col.Offset, (int)parsedValue!); break;
            case Dat64ColumnType.U32: Dat64TablePatcher.WriteUInt32(row, col.Offset, (uint)parsedValue!); break;
            case Dat64ColumnType.I64: Dat64TablePatcher.WriteInt64(row, col.Offset, (long)parsedValue!); break;
            case Dat64ColumnType.U64: Dat64TablePatcher.WriteUInt64(row, col.Offset, (ulong)parsedValue!); break;
            case Dat64ColumnType.F32: Dat64TablePatcher.WriteSingle(row, col.Offset, (float)parsedValue!); break;
            case Dat64ColumnType.F64: Dat64TablePatcher.WriteDouble(row, col.Offset, (double)parsedValue!); break;
            case Dat64ColumnType.String: patcher.SetStringFresh(row, col.Offset, (string)parsedValue!); break;
            case Dat64ColumnType.Row: Dat64TablePatcher.WriteRow(row, col.Offset, (ulong?)parsedValue); break;
            case Dat64ColumnType.ForeignRow: Dat64TablePatcher.WriteForeignRow(row, col.Offset, (ulong?)parsedValue); break;
            case Dat64ColumnType.EnumRow: Dat64TablePatcher.WriteEnumRow(row, col.Offset, (uint?)parsedValue); break;
        }
    }

    private static IReadOnlyList<string> ReadArrayAsStrings(Dat64TablePatcher patcher, int rowIndex, Dat64ColumnSchema col)
    {
        return col.Type switch
        {
            Dat64ColumnType.Bool => patcher.ReadBoolArray(rowIndex, col.Offset).Select(static v => v.ToString(CultureInfo.InvariantCulture)).ToList(),
            Dat64ColumnType.I8 => patcher.ReadSByteArray(rowIndex, col.Offset).Select(static v => v.ToString(CultureInfo.InvariantCulture)).ToList(),
            Dat64ColumnType.U8 => patcher.ReadByteArray(rowIndex, col.Offset).Select(static v => v.ToString(CultureInfo.InvariantCulture)).ToList(),
            Dat64ColumnType.I16 => patcher.ReadInt16Array(rowIndex, col.Offset).Select(static v => v.ToString(CultureInfo.InvariantCulture)).ToList(),
            Dat64ColumnType.U16 => patcher.ReadUInt16Array(rowIndex, col.Offset).Select(static v => v.ToString(CultureInfo.InvariantCulture)).ToList(),
            Dat64ColumnType.I32 => patcher.ReadInt32Array(rowIndex, col.Offset).Select(static v => v.ToString(CultureInfo.InvariantCulture)).ToList(),
            Dat64ColumnType.U32 => patcher.ReadUInt32Array(rowIndex, col.Offset).Select(static v => v.ToString(CultureInfo.InvariantCulture)).ToList(),
            Dat64ColumnType.I64 => patcher.ReadInt64Array(rowIndex, col.Offset).Select(static v => v.ToString(CultureInfo.InvariantCulture)).ToList(),
            Dat64ColumnType.U64 => patcher.ReadUInt64Array(rowIndex, col.Offset).Select(static v => v.ToString(CultureInfo.InvariantCulture)).ToList(),
            Dat64ColumnType.F32 => patcher.ReadSingleArray(rowIndex, col.Offset).Select(static v => v.ToString(CultureInfo.InvariantCulture)).ToList(),
            Dat64ColumnType.F64 => patcher.ReadDoubleArray(rowIndex, col.Offset).Select(static v => v.ToString(CultureInfo.InvariantCulture)).ToList(),
            Dat64ColumnType.String => patcher.ReadStringArray(rowIndex, col.Offset).ToList(),
            Dat64ColumnType.Row => patcher.ReadRowArray(rowIndex, col.Offset).Select(static v => v.ToString(CultureInfo.InvariantCulture)).ToList(),
            Dat64ColumnType.ForeignRow => patcher.ReadForeignRowArray(rowIndex, col.Offset).Select(static v => v.ToString(CultureInfo.InvariantCulture)).ToList(),
            Dat64ColumnType.EnumRow => patcher.ReadEnumRowArray(rowIndex, col.Offset).Select(static v => v.ToString(CultureInfo.InvariantCulture)).ToList(),
            _ => [],
        };
    }

    private int? ResolveForeignTargetRowCount(string canonical, Dat64Table selfTable, Dat64ColumnSchema col)
    {
        if (col.Type == Dat64ColumnType.Row)
        {
            return selfTable.RowCount;
        }

        if (col.Type != Dat64ColumnType.ForeignRow || string.IsNullOrWhiteSpace(col.ReferenceTable))
        {
            return null;
        }

        string ext = Path.GetExtension(canonical);
        string dir = canonical.Contains('/') ? canonical[..canonical.LastIndexOf('/')] : "data";
        string candidatePath = $"{dir}/{col.ReferenceTable.ToLowerInvariant()}{ext}";

        if (!_session.Workspace.TryReadBytes(candidatePath, out byte[] refBytes, out _))
        {
            return null;
        }

        try
        {
            Dat64Table refTable = Dat64Table.Parse(refBytes, utf32Strings: ext.Equals(".datcl64", StringComparison.OrdinalIgnoreCase));
            return refTable.RowCount;
        }
        catch
        {
            return null;
        }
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
