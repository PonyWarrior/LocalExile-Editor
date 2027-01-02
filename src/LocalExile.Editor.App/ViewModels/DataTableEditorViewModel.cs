using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Windows.Input;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.App.ViewModels;

public sealed class DataTableRowField : ViewModelBase
{
    private readonly Action? _onValueChanged;
    private string _value;

    public DataTableRowField(string column, string value, bool isReadOnly = false, Action? onValueChanged = null)
    {
        Column = column;
        OriginalValue = value;
        _value = value;
        IsReadOnly = isReadOnly;
        _onValueChanged = onValueChanged;
    }

    public string Column { get; }
    public string OriginalValue { get; }
    public bool IsReadOnly { get; }

    public string Value
    {
        get => _value;
        set
        {
            string normalized = value ?? string.Empty;
            if (IsReadOnly || !SetField(ref _value, normalized))
            {
                return;
            }

            OnPropertyChanged(nameof(IsModified));
            _onValueChanged?.Invoke();
        }
    }

    public bool IsModified => !string.Equals(_value, OriginalValue, StringComparison.Ordinal);

    public void Reset()
    {
        if (!SetField(ref _value, OriginalValue, nameof(Value)))
        {
            return;
        }

        OnPropertyChanged(nameof(IsModified));
        _onValueChanged?.Invoke();
    }
}

public sealed record DataTableRowItem(
    int RowIndex,
    string Summary,
    IReadOnlyDictionary<string, string> Values);

/// <summary>
/// Headless-testable ViewModel for the Data / SQLite Table Editor view.
/// Drives <see cref="DataTableService"/> and <see cref="WorkspaceTransactionLog"/> with 100% MCP parity.
/// </summary>
public sealed class DataTableEditorViewModel : ViewModelBase
{
    private static readonly HashSet<string> SqliteExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".db", ".sqlite", ".sqlite3",
    };

    private static readonly HashSet<string> DatExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".datc64", ".datcl64",
    };

    private readonly IAssetService _assets;
    private readonly Action _onTransactionChanged;
    private readonly Action<string>? _onFindUsages;
    private readonly List<SqliteTableInfo> _allTables = [];
    private readonly List<DataTableRowItem> _allRows = [];
    private readonly Stack<int> _datOffsetHistory = new();
    private readonly Dictionary<string, DatColumnInfo> _datColumnsByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly RelayCommand _applyRowChangesCommand;
    private readonly RelayCommand _dryRunDatRowChangesCommand;
    private readonly RelayCommand _stageRowEditCommand;
    private readonly RelayCommand _resetRowEditsCommand;
    private readonly RelayCommand _findRowUsagesCommand;
    private readonly RelayCommand _nextDatPageCommand;
    private readonly RelayCommand _previousDatPageCommand;
    private readonly RelayCommand _insertDatRowCommand;
    private readonly RelayCommand _deleteDatRowCommand;

    private string? _selectedDatabase;
    private SqliteTableInfo? _selectedTable;
    private string _tableFilterText = string.Empty;
    private string _rowFilterText = string.Empty;
    private DataTableRowItem? _selectedRow;
    private string _sqlQueryText = string.Empty;
    private string _sqlResultText = "Select a SQLite database (.db) or DAT64 table (.datc64/.datcl64) to inspect, filter, or edit.";
    private string _stagedSqlText = string.Empty;
    private string _statusMessage = "Ready";
    private string? _activeDatPath;
    private bool _datSchemaMatched;
    private int _datPageOffset;
    private int _datPageSize = 100;
    private int? _datNextOffset;
    private bool _datHasMore;
    private int _datMatchedCount;
    private int _datTotalRowCount;
    private string _datPageSummary = string.Empty;

    public DataTableEditorViewModel(IAssetService assets, Action onTransactionChanged, Func<Task>? onSaveAndHotReload = null, Action<string>? onFindUsages = null)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _onTransactionChanged = onTransactionChanged ?? throw new ArgumentNullException(nameof(onTransactionChanged));
        _onFindUsages = onFindUsages;

        RefreshDatabasesCommand = new RelayCommand(RefreshDatabases);
        RunQueryCommand = new RelayCommand(() =>
        {
            if (IsDatMode && !string.IsNullOrWhiteSpace(_activeDatPath))
            {
                LoadDatPage(_activeDatPath, offset: 0, filter: RowFilterText, resetHistory: true);
            }
            else
            {
                ExecuteSqlQuery();
            }
        });
        StageSqlDryRunCommand = new RelayCommand(() => ExecuteStageSql(dryRun: true));
        StageSqlApplyCommand = new RelayCommand(() => ExecuteStageSql(dryRun: false));
        ApplySqlAndHotReloadCommand = new AsyncRelayCommand(
            () => onSaveAndHotReload is not null ? onSaveAndHotReload() : Task.Run(() => ExecuteStageSql(dryRun: false)),
            onError: ex => StatusMessage = $"Hot-reload error: {ex.Message}");
        _applyRowChangesCommand = new RelayCommand(ApplyRowChanges, () => HasModifiedRowFields);
        _dryRunDatRowChangesCommand = new RelayCommand(() => ApplyDatRowChanges(dryRun: true), () => IsDatMode && HasModifiedRowFields);
        _stageRowEditCommand = new RelayCommand(StageSelectedRowEdit, () => HasModifiedRowFields && !IsDatMode);
        _resetRowEditsCommand = new RelayCommand(ResetRowEdits, () => HasModifiedRowFields);
        _findRowUsagesCommand = new RelayCommand(FindSelectedRowUsages, () => SelectedRow is not null);
        _nextDatPageCommand = new RelayCommand(NextDatPage, () => IsDatMode && DatHasMore && DatNextOffset.HasValue);
        _previousDatPageCommand = new RelayCommand(PreviousDatPage, () => IsDatMode && _datOffsetHistory.Count > 0);
        _insertDatRowCommand = new RelayCommand(InsertDatRowFromSelection, () => IsDatMode && _datSchemaMatched);
        _deleteDatRowCommand = new RelayCommand(DeleteSelectedDatRow, () => IsDatMode && SelectedRow is not null);

        ApplyRowChangesCommand = _applyRowChangesCommand;
        DryRunDatRowChangesCommand = _dryRunDatRowChangesCommand;
        StageRowEditCommand = _stageRowEditCommand;
        ResetRowEditsCommand = _resetRowEditsCommand;
        FindRowUsagesCommand = _findRowUsagesCommand;
        NextDatPageCommand = _nextDatPageCommand;
        PreviousDatPageCommand = _previousDatPageCommand;
        InsertDatRowCommand = _insertDatRowCommand;
        DeleteDatRowCommand = _deleteDatRowCommand;

        RefreshDatabases();
    }

    public ObservableCollection<string> Databases { get; } = [];
    public ObservableCollection<SqliteTableInfo> FilteredTables { get; } = [];
    public ObservableCollection<DataTableRowItem> FilteredRows { get; } = [];
    public ObservableCollection<DataTableRowField> SelectedRowFields { get; } = [];

    public bool HasNoDatabases => Databases.Count == 0;
    public bool HasModifiedRowFields => SelectedRowFields.Any(static f => f.IsModified);
    public bool IsDatMode => !string.IsNullOrWhiteSpace(_activeDatPath) || IsDatPath(_selectedDatabase);
    public bool IsSqliteMode => !IsDatMode;
    public int DatPageOffset { get => _datPageOffset; private set => SetField(ref _datPageOffset, value); }
    public IReadOnlyList<int> DatPageSizeOptions { get; } = [25, 50, 100, 200, 500];

    public int DatPageSize
    {
        get => _datPageSize;
        set
        {
            int clamped = Math.Clamp(value, 1, 500);
            if (SetField(ref _datPageSize, clamped) && IsDatMode && !string.IsNullOrWhiteSpace(_activeDatPath))
            {
                LoadDatPage(_activeDatPath, offset: 0, filter: RowFilterText, resetHistory: true);
            }
        }
    }

    public int? DatNextOffset { get => _datNextOffset; private set => SetField(ref _datNextOffset, value); }
    public bool DatHasMore { get => _datHasMore; private set => SetField(ref _datHasMore, value); }
    public int DatMatchedCount { get => _datMatchedCount; private set => SetField(ref _datMatchedCount, value); }
    public int DatTotalRowCount { get => _datTotalRowCount; private set => SetField(ref _datTotalRowCount, value); }
    public string DatPageSummary { get => _datPageSummary; private set => SetField(ref _datPageSummary, value); }

    public string? SelectedDatabase
    {
        get => _selectedDatabase;
        set
        {
            if (SetField(ref _selectedDatabase, value))
            {
                _rowFilterText = string.Empty;
                OnPropertyChanged(nameof(RowFilterText));
                if (IsDatPath(value))
                {
                    _activeDatPath = value;
                    NotifyModeChanged();
                    LoadDatPage(value!, offset: 0, filter: null, resetHistory: true);
                }
                else
                {
                    _activeDatPath = null;
                    _datColumnsByName.Clear();
                    _datOffsetHistory.Clear();
                    _datSchemaMatched = false;
                    DatPageSummary = string.Empty;
                    NotifyModeChanged();
                    LoadSchema();
                }
            }
        }
    }

    public SqliteTableInfo? SelectedTable
    {
        get => _selectedTable;
        set
        {
            if (SetField(ref _selectedTable, value) && value is not null)
            {
                SqlQueryText = $"SELECT * FROM \"{value.Name.Replace("\"", "\"\"")}\" LIMIT 100;";
                ExecuteSqlQuery();
            }
        }
    }

    public string TableFilterText
    {
        get => _tableFilterText;
        set
        {
            if (SetField(ref _tableFilterText, value))
            {
                ApplyTableFilter();
            }
        }
    }

    public string RowFilterText
    {
        get => _rowFilterText;
        set
        {
            if (SetField(ref _rowFilterText, value))
            {
                if (IsDatMode && !string.IsNullOrWhiteSpace(_activeDatPath))
                {
                    LoadDatPage(_activeDatPath, offset: 0, filter: value, resetHistory: true);
                }
                else
                {
                    ApplyRowFilter();
                }
            }
        }
    }

    public DataTableRowItem? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (SetField(ref _selectedRow, value))
            {
                SelectedRowFields.Clear();
                if (value is not null)
                {
                    SqliteColumnInfo? whereKeyCol = IsDatMode ? null : ResolveWhereKeyColumn();
                    foreach (KeyValuePair<string, string> kv in value.Values)
                    {
                        bool isReadOnly = IsDatMode
                            ? IsDatColumnReadOnly(kv.Key)
                            : IsReadOnlyColumn(kv.Key, whereKeyCol);
                        SelectedRowFields.Add(new DataTableRowField(kv.Key, kv.Value, isReadOnly, OnRowFieldChanged));
                    }
                }

                OnRowFieldChanged();
                _findRowUsagesCommand.RaiseCanExecuteChanged();
                _deleteDatRowCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string SqlQueryText
    {
        get => _sqlQueryText;
        set => SetField(ref _sqlQueryText, value);
    }

    public string SqlResultText
    {
        get => _sqlResultText;
        private set => SetField(ref _sqlResultText, value);
    }

    public string StagedSqlText
    {
        get => _stagedSqlText;
        set => SetField(ref _stagedSqlText, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    public ICommand RefreshDatabasesCommand { get; }
    public ICommand RunQueryCommand { get; }
    public ICommand StageSqlDryRunCommand { get; }
    public ICommand StageSqlApplyCommand { get; }
    public ICommand ApplySqlAndHotReloadCommand { get; }
    public ICommand ApplyRowChangesCommand { get; }
    public ICommand DryRunDatRowChangesCommand { get; }
    public ICommand StageRowEditCommand { get; }
    public ICommand ResetRowEditsCommand { get; }
    public ICommand FindRowUsagesCommand { get; }
    public ICommand NextDatPageCommand { get; }
    public ICommand PreviousDatPageCommand { get; }
    public ICommand InsertDatRowCommand { get; }
    public ICommand DeleteDatRowCommand { get; }

    public void FindSelectedRowUsages()
    {
        if (SelectedRow is null)
        {
            return;
        }

        string? query = null;
        if (SelectedRow.Values.TryGetValue("Id", out string? idVal) && !string.IsNullOrWhiteSpace(idVal))
        {
            query = idVal;
        }
        else if (SelectedRow.Values.TryGetValue("id", out string? lowerIdVal) && !string.IsNullOrWhiteSpace(lowerIdVal))
        {
            query = lowerIdVal;
        }
        else if (SelectedRow.Values.TryGetValue("Name", out string? nameVal) && !string.IsNullOrWhiteSpace(nameVal))
        {
            query = nameVal;
        }
        else
        {
            query = SelectedRow.Values.Values.FirstOrDefault(static v => !string.IsNullOrWhiteSpace(v));
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            _onFindUsages?.Invoke(query);
        }
    }

    public void RefreshDatabases()
    {
        Databases.Clear();
        foreach (WorkspaceFileEntry entry in _assets.Workspace.ListFilesByExtensions(SqliteExtensions, limit: 200, includeStock: false))
        {
            Databases.Add(entry.VirtualPath);
        }

        foreach (WorkspaceFileEntry entry in _assets.Workspace.ListFilesByExtensions(DatExtensions, limit: 50000, includeStock: true))
        {
            if (!Databases.Contains(entry.VirtualPath, StringComparer.OrdinalIgnoreCase))
            {
                Databases.Add(entry.VirtualPath);
            }
        }

        OnPropertyChanged(nameof(HasNoDatabases));
        if (Databases.Count > 0 && (SelectedDatabase is null || !Databases.Contains(SelectedDatabase)))
        {
            SelectedDatabase = Databases[0];
        }
        else if (Databases.Count == 0)
        {
            SelectedDatabase = null;
            SqlResultText = "No SQLite database (.db) or DAT64 table (.datc64/.datcl64) found in this workspace.\nAdd a .db/.datc64 file or configure a Bundles2 stock directory.";
            StatusMessage = "No .db or .datc64 files found in workspace.";
        }
    }

    public void LoadSchema()
    {
        _allTables.Clear();
        FilteredTables.Clear();
        _allRows.Clear();
        FilteredRows.Clear();
        SelectedRow = null;

        if (string.IsNullOrWhiteSpace(SelectedDatabase))
        {
            SqlResultText = "No SQLite database selected.";
            return;
        }

        try
        {
            SqliteSchemaResult schema = _assets.Data.GetSqliteSchema(SelectedDatabase);
            _allTables.AddRange(schema.Tables);
            ApplyTableFilter();
            SqlResultText = $"Loaded {schema.Tables.Count} table(s) from '{SelectedDatabase}'.";
            if (FilteredTables.Count > 0)
            {
                SelectedTable = FilteredTables[0];
            }
        }
        catch (Exception ex)
        {
            SqlResultText = $"Schema load error: {ex.Message}";
            StatusMessage = SqlResultText;
        }
    }

    public void ExecuteSqlQuery()
    {
        _allRows.Clear();
        FilteredRows.Clear();
        SelectedRow = null;

        if (string.IsNullOrWhiteSpace(SelectedDatabase) || string.IsNullOrWhiteSpace(SqlQueryText))
        {
            return;
        }

        try
        {
            SqliteQueryResult res = _assets.Data.QuerySqlite(SelectedDatabase, SqlQueryText, limit: 200);
            var sb = new StringBuilder();
            sb.AppendLine(string.Join(" | ", res.Columns));
            sb.AppendLine(new string('-', Math.Max(12, res.Columns.Count * 14)));

            for (int r = 0; r < res.Rows.Count; r++)
            {
                IReadOnlyList<object?> row = res.Rows[r];
                var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var parts = new List<string>(res.Columns.Count);
                for (int c = 0; c < res.Columns.Count; c++)
                {
                    string val = c < row.Count && row[c] is not null ? Convert.ToString(row[c], CultureInfo.InvariantCulture) ?? string.Empty : "NULL";
                    dict[res.Columns[c]] = val;
                    parts.Add(val);
                }

                string summary = string.Join(" | ", parts);
                sb.AppendLine(summary);
                _allRows.Add(new DataTableRowItem(r, summary, dict));
            }

            if (res.Truncated)
            {
                sb.AppendLine("... (truncated)");
            }

            SqlResultText = sb.ToString().TrimEnd();
            ApplyRowFilter();
            StatusMessage = $"Query returned {res.Rows.Count} row(s) ({FilteredRows.Count} visible).";
        }
        catch (Exception ex)
        {
            SqlResultText = $"Query error: {ex.Message}";
            StatusMessage = SqlResultText;
        }
    }

    public void LoadDatTable(string virtualPath, string? filter = null, int offset = 0)
    {
        string normalized = _assets.Workspace.NormalizeVirtualPath(virtualPath);
        if (!Databases.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            Databases.Add(normalized);
            OnPropertyChanged(nameof(HasNoDatabases));
        }

        _selectedDatabase = normalized;
        _activeDatPath = normalized;
        _rowFilterText = filter ?? string.Empty;
        OnPropertyChanged(nameof(SelectedDatabase));
        OnPropertyChanged(nameof(RowFilterText));
        NotifyModeChanged();

        LoadDatPage(normalized, offset: offset, filter: filter, resetHistory: offset == 0);
    }

    public void NextDatPage()
    {
        if (!IsDatMode || string.IsNullOrWhiteSpace(_activeDatPath) || !DatHasMore || !DatNextOffset.HasValue)
        {
            return;
        }

        _datOffsetHistory.Push(DatPageOffset);
        LoadDatPage(_activeDatPath, offset: DatNextOffset.Value, filter: RowFilterText, resetHistory: false);
    }

    public void PreviousDatPage()
    {
        if (!IsDatMode || string.IsNullOrWhiteSpace(_activeDatPath) || _datOffsetHistory.Count == 0)
        {
            return;
        }

        int prevOffset = _datOffsetHistory.Pop();
        LoadDatPage(_activeDatPath, offset: prevOffset, filter: RowFilterText, resetHistory: false);
    }

    public void InsertDatRowFromSelection()
    {
        if (!IsDatMode || string.IsNullOrWhiteSpace(_activeDatPath))
        {
            StatusMessage = "Open a .datc64/.datcl64 table first.";
            return;
        }

        int? templateRow = SelectedRow?.RowIndex;
        AssetOperationResult<DatRowInsertResult> res = _assets.Data.InsertDatRow(_activeDatPath, templateRowIndex: templateRow);
        if (!res.Ok || res.Data is null)
        {
            StatusMessage = $"Insert row failed ({res.ErrorCode}): {res.ErrorMessage}";
            return;
        }

        _onTransactionChanged();
        int insertedIndex = res.Data.InsertedRowIndex;
        LoadDatPage(_activeDatPath, offset: Math.Max(0, insertedIndex - (DatPageSize / 2)), filter: null, resetHistory: true);
        SelectedRow = FilteredRows.FirstOrDefault(r => r.RowIndex == insertedIndex) ?? FilteredRows.LastOrDefault();
        StatusMessage = $"Inserted row #{insertedIndex} into '{res.Data.TableName}' (total {res.Data.NewRowCount:N0} rows).";
    }

    public void DeleteSelectedDatRow()
    {
        if (!IsDatMode || string.IsNullOrWhiteSpace(_activeDatPath) || SelectedRow is null)
        {
            StatusMessage = "Select a DAT64 row to delete.";
            return;
        }

        int targetRow = SelectedRow.RowIndex;
        AssetOperationResult<DatRowDeleteResult> res = _assets.Data.DeleteDatRow(_activeDatPath, targetRow);
        if (!res.Ok || res.Data is null)
        {
            StatusMessage = $"Delete row failed ({res.ErrorCode}): {res.ErrorMessage}";
            return;
        }

        _onTransactionChanged();
        LoadDatPage(_activeDatPath, offset: Math.Min(DatPageOffset, Math.Max(0, res.Data.NewRowCount - 1)), filter: RowFilterText, resetHistory: false);
        StatusMessage = $"Deleted row #{targetRow} from '{res.Data.TableName}' (total {res.Data.NewRowCount:N0} rows).";
    }

    private void LoadDatPage(string virtualPath, int offset, string? filter, bool resetHistory)
    {
        if (resetHistory)
        {
            _datOffsetHistory.Clear();
        }

        SelectedTable = null;
        _allTables.Clear();
        FilteredTables.Clear();
        _allRows.Clear();
        FilteredRows.Clear();
        SelectedRow = null;
        _datColumnsByName.Clear();

        try
        {
            DatInspectResult dat = _assets.Data.InspectDat(
                virtualPath,
                offset: Math.Max(0, offset),
                limit: DatPageSize,
                filter: string.IsNullOrWhiteSpace(filter) ? null : filter);

            _datSchemaMatched = dat.SchemaMatched;
            DatPageOffset = dat.Offset;
            DatNextOffset = dat.NextOffset;
            DatHasMore = dat.HasMore;
            DatMatchedCount = dat.MatchedCount;
            DatTotalRowCount = dat.RowCount;

            foreach (DatColumnInfo col in dat.Columns)
            {
                _datColumnsByName[col.Name] = col;
            }

            var sb = new StringBuilder();
            sb.AppendLine($"DAT64 Table: {dat.TableName} ({dat.VirtualPath})  •  {dat.RowCount:N0} total row(s), stride={dat.RowStride}B, schemaMatched={dat.SchemaMatched}");
            if (!string.IsNullOrWhiteSpace(filter))
            {
                sb.AppendLine($"Filter: '{filter}' -> {dat.MatchedCount:N0} matching row(s) (showing {dat.Rows.Count} from offset {dat.Offset})");
            }

            sb.AppendLine(new string('-', 60));

            for (int i = 0; i < dat.Rows.Count; i++)
            {
                Dictionary<string, object?> row = dat.Rows[i];
                int actualRowIndex = row.TryGetValue("__rowIndex", out object? idxObj) && idxObj is int rIdx ? rIdx : i;
                var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var summaryParts = new List<string>();
                foreach (KeyValuePair<string, object?> kv in row)
                {
                    string val = kv.Value is null ? "NULL" : Convert.ToString(kv.Value, CultureInfo.InvariantCulture) ?? string.Empty;
                    dict[kv.Key] = val;
                    if (summaryParts.Count < 6 && !string.IsNullOrEmpty(val) && val != "NULL" && val != "False" && val != "0")
                    {
                        summaryParts.Add($"{kv.Key}={val}");
                    }
                }

                string summary = string.Join(" | ", summaryParts);
                sb.AppendLine(summary);
                var item = new DataTableRowItem(actualRowIndex, summary, dict);
                _allRows.Add(item);
                FilteredRows.Add(item);
            }

            SqlResultText = sb.ToString().TrimEnd();
            SelectedRow = FilteredRows.FirstOrDefault();
            DatPageSummary = $"Showing {dat.Rows.Count} (offset {dat.Offset}) · Matched {dat.MatchedCount:N0} / {dat.RowCount:N0}";
            StatusMessage = $"Loaded '{dat.VirtualPath}' ({dat.Rows.Count} visible of {dat.MatchedCount:N0} matched / {dat.RowCount:N0} total row(s)).";
            RaiseDatCommands();
        }
        catch (Exception ex)
        {
            SqlResultText = $"DAT64 load error for '{virtualPath}': {ex.Message}";
            StatusMessage = SqlResultText;
            RaiseDatCommands();
        }
    }

    public void StageSelectedRowEdit()
    {
        if (!TryBuildModifiedRowUpdateSql(out string sql, out List<DataTableRowField> modifiedFields, out _, out _, out string error))
        {
            StatusMessage = error;
            return;
        }

        StagedSqlText = sql;

        try
        {
            string safeTableSlug = SanitizeFileNameSlug(SelectedTable!.Name);
            string migrationPath = $"migrations/staged_{safeTableSlug}.sql";
            string colSummary = string.Join(",", modifiedFields.Select(static f => f.Column));
            _assets.TransactionLog.StageTextEdit(migrationPath, sql + "\n", $"stage_sql:{SelectedTable.Name}.{colSummary}");
            _onTransactionChanged();
            StatusMessage = $"Staged SQL update for {modifiedFields.Count} field(s) into '{migrationPath}' (ready to dry-run or apply).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Stage row edit error: {ex.Message}";
        }
    }

    public void ApplyRowChanges()
    {
        if (IsDatMode)
        {
            ApplyDatRowChanges();
            return;
        }

        if (string.IsNullOrWhiteSpace(SelectedDatabase))
        {
            StatusMessage = "Select a database before applying row changes.";
            return;
        }

        if (!TryBuildModifiedRowUpdateSql(out string sql, out List<DataTableRowField> modifiedFields, out string pkColumnName, out string pkValue, out string error))
        {
            StatusMessage = error;
            return;
        }

        StagedSqlText = sql;

        try
        {
            AssetOperationResult<SqliteStageResult> res = _assets.Data.StageSqlite(SelectedDatabase, sql, dryRun: false);
            if (!res.Ok)
            {
                StatusMessage = $"Apply row changes failed ({res.ErrorCode}): {res.ErrorMessage}";
                return;
            }

            ExecuteSqlQuery();
            DataTableRowItem? updatedRow = FilteredRows.FirstOrDefault(
                r => r.Values.TryGetValue(pkColumnName, out string? v) && string.Equals(v, pkValue, StringComparison.Ordinal));
            if (updatedRow is not null)
            {
                SelectedRow = updatedRow;
            }

            _onTransactionChanged();
            StatusMessage = $"Applied {modifiedFields.Count} field change(s): {res.Data?.RowsAffected ?? 0} row(s) affected.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Apply row changes error: {ex.Message}";
        }
    }

    public void ResetRowEdits()
    {
        bool anyReset = false;
        foreach (DataTableRowField field in SelectedRowFields)
        {
            if (field.IsModified)
            {
                field.Reset();
                anyReset = true;
            }
        }

        if (anyReset)
        {
            StatusMessage = "Reverted unsaved row edits.";
        }
    }

    private void ApplyDatRowChanges(bool dryRun = false)
    {
        if (string.IsNullOrWhiteSpace(_activeDatPath) || SelectedRow is null)
        {
            StatusMessage = "Select a DAT64 table and row before editing.";
            return;
        }

        List<DataTableRowField> modifiedFields = SelectedRowFields.Where(static f => f.IsModified).ToList();
        if (modifiedFields.Count == 0)
        {
            StatusMessage = "No modified fields in the selected row.";
            return;
        }

        // Order paired StatNMin/StatNMax edits so increasing (10..24)->(100..120) applies Max first
        // and decreasing (100..120)->(10..24) applies Min first, keeping every intermediate state valid.
        modifiedFields = OrderPairedStatRangeEdits(modifiedFields);

        int rowIndex = SelectedRow.RowIndex;
        int startUndoCount = _assets.Session.Transactions.UndoCount;
        var diffEntries = new List<SemanticDiffEntry>();
        int applied = 0;

        foreach (DataTableRowField field in modifiedFields)
        {
            bool isArray = _datColumnsByName.TryGetValue(field.Column, out DatColumnInfo? colInfo) && colInfo.IsArray;
            if (isArray)
            {
                string trimmed = (field.Value ?? string.Empty).Trim().Trim('[', ']');
                IReadOnlyList<string> elements = string.IsNullOrWhiteSpace(trimmed)
                    ? []
                    : trimmed.Split(',', StringSplitOptions.TrimEntries);

                AssetOperationResult<DatArrayCellEditResult> arrRes = _assets.Data.EditDatArrayCell(
                    _activeDatPath,
                    rowIndex,
                    field.Column,
                    elements,
                    dryRun: dryRun);

                if (!arrRes.Ok)
                {
                    if (!dryRun)
                    {
                        _assets.Session.Transactions.RollbackSince(_assets.Workspace, startUndoCount);
                    }
                    StatusMessage = $"DAT64 array {(dryRun ? "dry-run" : "edit")} failed on '{field.Column}' ({arrRes.ErrorCode}): {arrRes.ErrorMessage}";
                    return;
                }

                diffEntries.Add(new SemanticDiffEntry("modified", $"row[{rowIndex}].{field.Column}", field.OriginalValue, field.Value));
            }
            else
            {
                AssetOperationResult<DatCellEditResult> res = _assets.Data.EditDatCell(
                    _activeDatPath,
                    rowIndex,
                    field.Column,
                    field.Value,
                    dryRun: dryRun);

                if (!res.Ok)
                {
                    if (!dryRun)
                    {
                        _assets.Session.Transactions.RollbackSince(_assets.Workspace, startUndoCount);
                    }
                    StatusMessage = $"DAT64 {(dryRun ? "dry-run" : "edit")} failed on '{field.Column}' ({res.ErrorCode}): {res.ErrorMessage}";
                    return;
                }

                diffEntries.Add(new SemanticDiffEntry("modified", $"row[{rowIndex}].{field.Column}", res.Data?.BeforeValue ?? field.OriginalValue, res.Data?.AfterValue ?? field.Value));
            }

            applied++;
        }

        if (dryRun)
        {
            StatusMessage = $"Dry-run OK: {applied} DAT64 cell(s) in row #{rowIndex} of '{_activeDatPath}' validated.";
            return;
        }

        if (applied > 1)
        {
            _assets.Session.SquashSince(
                startUndoCount,
                $"dat_edit_row:{_activeDatPath}[{rowIndex}]",
                new SemanticDiff($"Updated {applied} cell(s) in row #{rowIndex} of {_activeDatPath}.", diffEntries));
        }

        LoadDatPage(_activeDatPath, offset: DatPageOffset, filter: RowFilterText, resetHistory: false);
        SelectedRow = FilteredRows.FirstOrDefault(r => r.RowIndex == rowIndex) ?? FilteredRows.FirstOrDefault();
        _onTransactionChanged();
        StatusMessage = $"Updated {applied} DAT64 cell(s) in row #{rowIndex} of '{_activeDatPath}'.";
    }

    public void ReloadCurrentDatPage()
    {
        if (!IsDatMode || string.IsNullOrWhiteSpace(_activeDatPath))
        {
            return;
        }

        int? selectedRowIndex = SelectedRow?.RowIndex;
        LoadDatPage(_activeDatPath, offset: DatPageOffset, filter: RowFilterText, resetHistory: false);
        if (selectedRowIndex.HasValue)
        {
            SelectedRow = FilteredRows.FirstOrDefault(r => r.RowIndex == selectedRowIndex.Value) ?? FilteredRows.FirstOrDefault();
        }
    }

    private static List<DataTableRowField> OrderPairedStatRangeEdits(List<DataTableRowField> fields)
    {
        if (fields.Count < 2)
        {
            return fields;
        }

        var ordered = new List<DataTableRowField>(fields);
        var minBefore = new List<DataTableRowField>();
        var maxBefore = new List<DataTableRowField>();
        var others = new List<DataTableRowField>();

        foreach (DataTableRowField f in ordered)
        {
            if (f.Column.EndsWith("Max", StringComparison.OrdinalIgnoreCase)
                && f.Column.StartsWith("Stat", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(f.OriginalValue, out long oldMax)
                && long.TryParse(f.Value, out long newMax)
                && newMax > oldMax)
            {
                maxBefore.Add(f);
            }
            else if (f.Column.EndsWith("Min", StringComparison.OrdinalIgnoreCase)
                     && f.Column.StartsWith("Stat", StringComparison.OrdinalIgnoreCase)
                     && long.TryParse(f.OriginalValue, out long oldMin)
                     && long.TryParse(f.Value, out long newMin)
                     && newMin < oldMin)
            {
                minBefore.Add(f);
            }
            else
            {
                others.Add(f);
            }
        }

        var result = new List<DataTableRowField>(ordered.Count);
        result.AddRange(maxBefore);
        result.AddRange(minBefore);
        result.AddRange(others);
        return result;
    }

    private static bool IsDatPath(string? path)
        => !string.IsNullOrWhiteSpace(path)
           && (path.EndsWith(".datc64", StringComparison.OrdinalIgnoreCase)
               || path.EndsWith(".datcl64", StringComparison.OrdinalIgnoreCase));

    private bool IsDatColumnReadOnly(string columnName)
    {
        if (string.Equals(columnName, "__rowIndex", StringComparison.OrdinalIgnoreCase)
            || string.Equals(columnName, "rawHex", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!_datSchemaMatched)
        {
            return true;
        }

        if (_datColumnsByName.TryGetValue(columnName, out DatColumnInfo? info)
            && (info.IsArray || string.Equals(info.Type, "Array", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private void NotifyModeChanged()
    {
        OnPropertyChanged(nameof(IsDatMode));
        OnPropertyChanged(nameof(IsSqliteMode));
        RaiseDatCommands();
        _dryRunDatRowChangesCommand.RaiseCanExecuteChanged();
        _stageRowEditCommand.RaiseCanExecuteChanged();
    }

    private void RaiseDatCommands()
    {
        _nextDatPageCommand.RaiseCanExecuteChanged();
        _previousDatPageCommand.RaiseCanExecuteChanged();
        _insertDatRowCommand.RaiseCanExecuteChanged();
        _deleteDatRowCommand.RaiseCanExecuteChanged();
    }

    private void OnRowFieldChanged()
    {
        OnPropertyChanged(nameof(HasModifiedRowFields));
        _applyRowChangesCommand.RaiseCanExecuteChanged();
        _dryRunDatRowChangesCommand.RaiseCanExecuteChanged();
        _stageRowEditCommand.RaiseCanExecuteChanged();
        _resetRowEditsCommand.RaiseCanExecuteChanged();
    }

    private SqliteColumnInfo? ResolveWhereKeyColumn()
        => SelectedTable?.Columns.FirstOrDefault(static c => c.PrimaryKey)
            ?? SelectedTable?.Columns.FirstOrDefault();

    private static bool IsReadOnlyColumn(string columnName, SqliteColumnInfo? whereKeyCol)
    {
        if (string.Equals(columnName, "_row", StringComparison.OrdinalIgnoreCase)
            || string.Equals(columnName, "rowid", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return whereKeyCol is not null && string.Equals(columnName, whereKeyCol.Name, StringComparison.OrdinalIgnoreCase);
    }

    private bool TryBuildModifiedRowUpdateSql(
        out string sql,
        out List<DataTableRowField> modifiedFields,
        out string pkColumnName,
        out string pkValue,
        out string error)
    {
        sql = string.Empty;
        modifiedFields = [];
        pkColumnName = string.Empty;
        pkValue = string.Empty;
        error = string.Empty;

        if (SelectedTable is null || SelectedRow is null)
        {
            error = "Select a table and row before editing.";
            return false;
        }

        modifiedFields = SelectedRowFields.Where(static f => f.IsModified).ToList();
        if (modifiedFields.Count == 0)
        {
            error = "No modified fields in the selected row.";
            return false;
        }

        SqliteColumnInfo? pkCol = ResolveWhereKeyColumn();
        if (pkCol is null || !SelectedRow.Values.TryGetValue(pkCol.Name, out string? pkVal))
        {
            error = "Unable to identify key column for selected row.";
            return false;
        }

        pkColumnName = pkCol.Name;
        pkValue = pkVal;

        string tableQuoted = QuoteIdentifier(SelectedTable.Name);
        var assignments = new List<string>(modifiedFields.Count);
        foreach (DataTableRowField field in modifiedFields)
        {
            SqliteColumnInfo? colInfo = SelectedTable.Columns.FirstOrDefault(
                c => string.Equals(c.Name, field.Column, StringComparison.OrdinalIgnoreCase));
            string literal = FormatSqlLiteral(field.Value, field.OriginalValue, colInfo);
            assignments.Add($"{QuoteIdentifier(field.Column)} = {literal}");
        }

        string pkQuoted = QuoteIdentifier(pkCol.Name);
        string whereClause = string.Equals(pkVal, "NULL", StringComparison.OrdinalIgnoreCase)
            ? $"{pkQuoted} IS NULL"
            : $"{pkQuoted} = {FormatWhereKeyLiteral(pkVal, pkCol)}";

        sql = $"UPDATE {tableQuoted} SET {string.Join(", ", assignments)} WHERE {whereClause};";
        return true;
    }

    private static string QuoteIdentifier(string identifier)
        => $"\"{identifier.Replace("\"", "\"\"")}\"";

    private static bool IsTextColumnType(string? columnType)
    {
        if (string.IsNullOrWhiteSpace(columnType))
        {
            return false;
        }

        return columnType.Contains("CHAR", StringComparison.OrdinalIgnoreCase)
            || columnType.Contains("TEXT", StringComparison.OrdinalIgnoreCase)
            || columnType.Contains("CLOB", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNumericColumnType(string? columnType)
    {
        if (string.IsNullOrWhiteSpace(columnType))
        {
            return false;
        }

        return columnType.Contains("INT", StringComparison.OrdinalIgnoreCase)
            || columnType.Contains("REAL", StringComparison.OrdinalIgnoreCase)
            || columnType.Contains("FLOA", StringComparison.OrdinalIgnoreCase)
            || columnType.Contains("DOUB", StringComparison.OrdinalIgnoreCase)
            || columnType.Contains("NUM", StringComparison.OrdinalIgnoreCase)
            || columnType.Contains("DEC", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatSqlLiteral(string value, string originalValue, SqliteColumnInfo? columnInfo)
    {
        if (string.Equals(value, "NULL", StringComparison.OrdinalIgnoreCase))
        {
            return "NULL";
        }

        if (value.Length == 0)
        {
            if (IsNumericColumnType(columnInfo?.Type)
                || string.Equals(originalValue, "NULL", StringComparison.OrdinalIgnoreCase))
            {
                return "NULL";
            }

            return "''";
        }

        if (!IsTextColumnType(columnInfo?.Type))
        {
            if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                return value;
            }

            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedDouble)
                && !double.IsNaN(parsedDouble)
                && !double.IsInfinity(parsedDouble))
            {
                return value;
            }
        }

        return $"'{value.Replace("'", "''")}'";
    }

    private static string FormatWhereKeyLiteral(string pkVal, SqliteColumnInfo pkCol)
    {
        if (!IsTextColumnType(pkCol.Type)
            && long.TryParse(pkVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return pkVal;
        }

        return $"'{pkVal.Replace("'", "''")}'";
    }

    private static string SanitizeFileNameSlug(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_');
        }

        string result = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(result) ? "table" : result;
    }

    public void ExecuteStageSql(bool dryRun)
    {
        if (string.IsNullOrWhiteSpace(SelectedDatabase) || string.IsNullOrWhiteSpace(StagedSqlText))
        {
            StatusMessage = "Select a database and enter SQL to stage.";
            return;
        }

        try
        {
            AssetOperationResult<SqliteStageResult> res = _assets.Data.StageSqlite(SelectedDatabase, StagedSqlText, dryRun);
            if (!res.Ok)
            {
                StatusMessage = $"Stage SQL failed ({res.ErrorCode}): {res.ErrorMessage}";
                return;
            }

            if (!dryRun)
            {
                ExecuteSqlQuery();
                _onTransactionChanged();
            }

            StatusMessage = dryRun
                ? $"Dry-run OK: {res.Data?.RowsAffected ?? 0} row(s) would be affected."
                : $"Applied SQL: {res.Data?.RowsAffected ?? 0} row(s) affected.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Stage SQL error: {ex.Message}";
        }
    }

    private void ApplyTableFilter()
    {
        FilteredTables.Clear();
        string q = TableFilterText.Trim();
        foreach (SqliteTableInfo t in _allTables)
        {
            if (string.IsNullOrEmpty(q) || t.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredTables.Add(t);
            }
        }
    }

    private void ApplyRowFilter()
    {
        FilteredRows.Clear();
        string q = RowFilterText.Trim();
        foreach (DataTableRowItem row in _allRows)
        {
            if (string.IsNullOrEmpty(q) || row.Summary.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredRows.Add(row);
            }
        }

        if (SelectedRow is null || !FilteredRows.Contains(SelectedRow))
        {
            SelectedRow = FilteredRows.FirstOrDefault();
        }
    }
}
