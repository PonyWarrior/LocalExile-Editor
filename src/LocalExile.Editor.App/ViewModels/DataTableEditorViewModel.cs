using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Windows.Input;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.App.ViewModels;

public sealed record DataTableRowField(string Column, string Value);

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

    private readonly IAssetService _assets;
    private readonly Action _onTransactionChanged;
    private readonly List<SqliteTableInfo> _allTables = [];
    private readonly List<DataTableRowItem> _allRows = [];

    private string? _selectedDatabase;
    private SqliteTableInfo? _selectedTable;
    private string _tableFilterText = string.Empty;
    private string _rowFilterText = string.Empty;
    private DataTableRowItem? _selectedRow;
    private string _sqlQueryText = string.Empty;
    private string _sqlResultText = "Select a SQLite database (.db) and table to inspect, filter, or stage edits.";
    private string _stagedSqlText = string.Empty;
    private string _editColumnName = string.Empty;
    private string _editColumnValue = string.Empty;
    private string _statusMessage = "Ready";

    public DataTableEditorViewModel(IAssetService assets, Action onTransactionChanged, Func<Task>? onSaveAndHotReload = null)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _onTransactionChanged = onTransactionChanged ?? throw new ArgumentNullException(nameof(onTransactionChanged));

        RefreshDatabasesCommand = new RelayCommand(RefreshDatabases);
        RunQueryCommand = new RelayCommand(ExecuteSqlQuery);
        StageSqlDryRunCommand = new RelayCommand(() => ExecuteStageSql(dryRun: true));
        StageSqlApplyCommand = new RelayCommand(() => ExecuteStageSql(dryRun: false));
        ApplySqlAndHotReloadCommand = new AsyncRelayCommand(
            () => onSaveAndHotReload is not null ? onSaveAndHotReload() : Task.Run(() => ExecuteStageSql(dryRun: false)),
            onError: ex => StatusMessage = $"Hot-reload error: {ex.Message}");
        StageRowEditCommand = new RelayCommand(StageSelectedRowEdit);

        RefreshDatabases();
    }

    public ObservableCollection<string> Databases { get; } = [];
    public ObservableCollection<SqliteTableInfo> FilteredTables { get; } = [];
    public ObservableCollection<DataTableRowItem> FilteredRows { get; } = [];
    public ObservableCollection<DataTableRowField> SelectedRowFields { get; } = [];

    public bool HasNoDatabases => Databases.Count == 0;

    public string? SelectedDatabase
    {
        get => _selectedDatabase;
        set
        {
            if (SetField(ref _selectedDatabase, value))
            {
                LoadSchema();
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
                ApplyRowFilter();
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
                    foreach (KeyValuePair<string, string> kv in value.Values)
                    {
                        SelectedRowFields.Add(new DataTableRowField(kv.Key, kv.Value));
                    }

                    if (SelectedRowFields.Count > 0 && string.IsNullOrWhiteSpace(EditColumnName))
                    {
                        EditColumnName = SelectedRowFields[^1].Column;
                        EditColumnValue = SelectedRowFields[^1].Value;
                    }
                }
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

    public string EditColumnName
    {
        get => _editColumnName;
        set => SetField(ref _editColumnName, value);
    }

    public string EditColumnValue
    {
        get => _editColumnValue;
        set => SetField(ref _editColumnValue, value);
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
    public ICommand StageRowEditCommand { get; }

    public void RefreshDatabases()
    {
        Databases.Clear();
        foreach (WorkspaceFileEntry entry in _assets.Workspace.ListFilesByExtensions(SqliteExtensions, limit: 200, includeStock: false))
        {
            Databases.Add(entry.VirtualPath);
        }

        OnPropertyChanged(nameof(HasNoDatabases));
        if (Databases.Count > 0 && (SelectedDatabase is null || !Databases.Contains(SelectedDatabase)))
        {
            SelectedDatabase = Databases[0];
        }
        else if (Databases.Count == 0)
        {
            SelectedDatabase = null;
            SqlResultText = "No SQLite database (.db) found in this workspace.\nAdd or copy a .db file (e.g. world.db) into the workspace, run editor-suite-hand.ps1 -Live to clone server DBs, or switch to Workspace Explorer to inspect .datc64 tables.";
            StatusMessage = "No .db files in workspace — add a .db or use Workspace Explorer for .datc64.";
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

    public void LoadDatTable(string virtualPath, string? filter = null)
    {
        _allRows.Clear();
        FilteredRows.Clear();
        SelectedRow = null;

        try
        {
            DatInspectResult dat = _assets.Data.InspectDat(virtualPath, offset: 0, limit: 200, filter: filter);
            var sb = new StringBuilder();
            sb.AppendLine($"DAT64 Table: {dat.TableName} ({dat.VirtualPath})  •  {dat.RowCount:N0} total row(s), stride={dat.RowStride}B, schemaMatched={dat.SchemaMatched}");
            if (!string.IsNullOrWhiteSpace(filter))
            {
                sb.AppendLine($"Filter: '{filter}' -> {dat.Rows.Count} matching row(s)");
            }

            sb.AppendLine(new string('-', 60));

            for (int i = 0; i < dat.Rows.Count; i++)
            {
                Dictionary<string, object?> row = dat.Rows[i];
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
                _allRows.Add(new DataTableRowItem(i, summary, dict));
            }

            SqlResultText = sb.ToString().TrimEnd();
            ApplyRowFilter();
            StatusMessage = $"Loaded '{dat.VirtualPath}' ({dat.Rows.Count} visible of {dat.RowCount:N0} row(s)).";
        }
        catch (Exception ex)
        {
            SqlResultText = $"DAT64 load error for '{virtualPath}': {ex.Message}";
            StatusMessage = SqlResultText;
        }
    }

    public void StageSelectedRowEdit()
    {
        if (SelectedTable is null || SelectedRow is null)
        {
            StatusMessage = "Select a table and row before staging an edit.";
            return;
        }

        if (string.IsNullOrWhiteSpace(EditColumnName))
        {
            StatusMessage = "Enter a column name to update.";
            return;
        }

        SqliteColumnInfo? pkCol = SelectedTable.Columns.FirstOrDefault(static c => c.PrimaryKey)
            ?? SelectedTable.Columns.FirstOrDefault();
        if (pkCol is null || !SelectedRow.Values.TryGetValue(pkCol.Name, out string? pkVal))
        {
            StatusMessage = "Unable to identify primary key column for selected row.";
            return;
        }

        string tableQuoted = $"\"{SelectedTable.Name.Replace("\"", "\"\"")}\"";
        string colQuoted = $"\"{EditColumnName.Trim().Replace("\"", "\"\"")}\"";
        string pkQuoted = $"\"{pkCol.Name.Replace("\"", "\"\"")}\"";
        string escapedVal = EditColumnValue.Replace("'", "''");
        string pkLiteral = long.TryParse(pkVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
            ? pkVal
            : $"'{pkVal.Replace("'", "''")}'";

        string sql = $"UPDATE {tableQuoted} SET {colQuoted} = '{escapedVal}' WHERE {pkQuoted} = {pkLiteral};";
        StagedSqlText = sql;

        try
        {
            string safeTableSlug = SanitizeFileNameSlug(SelectedTable.Name);
            string migrationPath = $"migrations/staged_{safeTableSlug}.sql";
            _assets.TransactionLog.StageTextEdit(migrationPath, sql + "\n", $"stage_sql:{SelectedTable.Name}.{EditColumnName.Trim()}");
            _onTransactionChanged();
            StatusMessage = $"Staged SQL update into '{migrationPath}' (ready to dry-run or commit).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Stage row edit error: {ex.Message}";
        }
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
