using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Input;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using LocalExile.Editor.LiveMcp;
using LocalExile.Editor.Mcp;

namespace LocalExile.Editor.App.ViewModels;

public enum EditorWorkspaceSection
{
    AssetsVfs,
    DataSqlite,
    GraphsLayouts,
    LiveInspector,
    McpStatus,
}

/// <summary>
/// Headless-verifiable shell ViewModel driving all 5 LocalExile Editor Suite workspaces
/// backed by <see cref="IAssetService"/> and <see cref="LiveBridgeClient"/>.
/// </summary>
public sealed class MainWindowViewModel : INotifyPropertyChanged, IDisposable
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private static readonly HashSet<string> GraphExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ui", ".dgr", ".tgr", ".psg",
    };

    private readonly IAssetService _assets;
    private readonly bool _ownsAssetService;
    private LiveMcpOptions _liveOptions;

    private EditorWorkspaceSection _activeSection = EditorWorkspaceSection.AssetsVfs;
    private string _searchQuery = string.Empty;
    private string _extensionFilter = string.Empty;
    private WorkspaceFileEntry? _selectedAsset;
    private string _assetPreviewText = "Select an asset from the VFS browser to preview its content and diagnostics.";
    private string _validationSummary = string.Empty;

    private string? _selectedSqliteDatabase;
    private SqliteTableInfo? _selectedSqliteTable;
    private string _sqlQueryText = string.Empty;
    private string _sqlQueryResultText = "Select a SQLite database (.db) and table to inspect or query.";

    private WorkspaceFileEntry? _selectedGraphAsset;
    private string _graphInspectionText = "Select a .ui, .dgr, .tgr, or .psg asset to inspect its graph/layout structure.";

    private string _clientUrlText = string.Empty;
    private string _serverUrlText = string.Empty;
    private string _clientConnectionStatus = "Not Checked";
    private string _serverConnectionStatus = "Not Checked";
    private string _liveStatusDetails = "Click Refresh Live Status to query LECE OverlayControlServer and GameServer.Gateway RPC.";
    private string _statusMessage = "Ready";

    public event PropertyChangedEventHandler? PropertyChanged;

    public MainWindowViewModel(
        IAssetService assets,
        LiveMcpOptions? liveOptions = null,
        bool ownsAssetService = false)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _ownsAssetService = ownsAssetService;
        _liveOptions = liveOptions ?? new LiveMcpOptions(SearchDirectory: assets.Workspace.WorkspaceRoot);

        LiveEndpointConfig? clientEp = SafeResolve(() => LiveEndpointDiscovery.ResolveClientEndpoint(_liveOptions));
        LiveEndpointConfig? serverEp = SafeResolve(() => LiveEndpointDiscovery.ResolveServerEndpoint(_liveOptions));
        _clientUrlText = clientEp?.BaseUri.ToString() ?? string.Empty;
        _serverUrlText = serverEp?.BaseUri.ToString() ?? string.Empty;

        SelectSectionCommand = new RelayCommand(p =>
        {
            if (p is EditorWorkspaceSection sec)
            {
                ActiveSection = sec;
            }
            else if (p is string s && Enum.TryParse(s, ignoreCase: true, out EditorWorkspaceSection parsed))
            {
                ActiveSection = parsed;
            }
        });

        RefreshAssetsCommand = new RelayCommand(RefreshAssets);
        ValidateSelectedAssetCommand = new RelayCommand(ValidateSelectedAsset);
        RunSqlQueryCommand = new RelayCommand(ExecuteSqlQuery);
        RefreshLiveStatusCommand = new AsyncRelayCommand(() => RefreshLiveStatusAsync());

        RefreshAssets();
        RefreshSqliteDatabases();
        RefreshGraphAssets();
    }

    public static MainWindowViewModel CreateDefault(string workspaceRoot, string? bundlesRoot = null, bool allowWrites = false)
    {
        var workspace = new EditorWorkspace(workspaceRoot, bundlesRoot, allowWrites);
        var assets = new AssetService(workspace);
        return new MainWindowViewModel(assets, new LiveMcpOptions(SearchDirectory: workspaceRoot), ownsAssetService: true);
    }

    public string WorkspaceRoot => _assets.Workspace.WorkspaceRoot;
    public bool AllowWrites => _assets.Workspace.AllowWrites;
    public bool LiveAllowWrites => _liveOptions.AllowWrites;
    public int OfflineToolCount => McpToolCatalog.All.Count;
    public int LiveToolCount => LiveMcpToolCatalog.All.Count;

    public string OfflineMcpCommand =>
        $"le-editor-mcp --workspace \"{WorkspaceRoot}\" {(AllowWrites ? "--allow-writes" : "--read-only")}";

    public string LiveMcpCommand
    {
        get
        {
            var sb = new StringBuilder("le-live-mcp");
            if (!string.IsNullOrWhiteSpace(ClientUrlText))
            {
                sb.Append($" --client-url \"{ClientUrlText.Trim()}\"");
            }

            if (!string.IsNullOrWhiteSpace(ServerUrlText))
            {
                sb.Append($" --server-url \"{ServerUrlText.Trim()}\"");
            }

            sb.Append(LiveAllowWrites ? " --allow-writes" : " --read-only");
            return sb.ToString();
        }
    }

    public EditorWorkspaceSection ActiveSection
    {
        get => _activeSection;
        set
        {
            if (SetField(ref _activeSection, value))
            {
                OnPropertyChanged(nameof(ActiveSectionTitle));
                OnPropertyChanged(nameof(IsAssetsVfsSelected));
                OnPropertyChanged(nameof(IsDataSqliteSelected));
                OnPropertyChanged(nameof(IsGraphsLayoutsSelected));
                OnPropertyChanged(nameof(IsLiveInspectorSelected));
                OnPropertyChanged(nameof(IsMcpStatusSelected));
            }
        }
    }

    public string ActiveSectionTitle => ActiveSection switch
    {
        EditorWorkspaceSection.AssetsVfs => "Assets & VFS Browser",
        EditorWorkspaceSection.DataSqlite => "Data / SQLite Tables",
        EditorWorkspaceSection.GraphsLayouts => "Graphs & Layouts (.ui, .dgr/.tgr, .psg)",
        EditorWorkspaceSection.LiveInspector => "Live Client / Server Inspector",
        EditorWorkspaceSection.McpStatus => "MCP Agent Status",
        _ => "LocalExile Editor",
    };

    public bool IsAssetsVfsSelected => ActiveSection == EditorWorkspaceSection.AssetsVfs;
    public bool IsDataSqliteSelected => ActiveSection == EditorWorkspaceSection.DataSqlite;
    public bool IsGraphsLayoutsSelected => ActiveSection == EditorWorkspaceSection.GraphsLayouts;
    public bool IsLiveInspectorSelected => ActiveSection == EditorWorkspaceSection.LiveInspector;
    public bool IsMcpStatusSelected => ActiveSection == EditorWorkspaceSection.McpStatus;

    public ObservableCollection<WorkspaceFileEntry> AssetEntries { get; } = [];
    public ObservableCollection<string> SqliteDatabases { get; } = [];
    public ObservableCollection<SqliteTableInfo> SqliteTables { get; } = [];
    public ObservableCollection<WorkspaceFileEntry> GraphAssets { get; } = [];

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetField(ref _searchQuery, value))
            {
                RefreshAssets();
            }
        }
    }

    public string ExtensionFilter
    {
        get => _extensionFilter;
        set
        {
            if (SetField(ref _extensionFilter, value))
            {
                RefreshAssets();
            }
        }
    }

    public WorkspaceFileEntry? SelectedAsset
    {
        get => _selectedAsset;
        set
        {
            if (SetField(ref _selectedAsset, value))
            {
                LoadSelectedAssetPreview();
            }
        }
    }

    public string AssetPreviewText
    {
        get => _assetPreviewText;
        private set => SetField(ref _assetPreviewText, value);
    }

    public string ValidationSummary
    {
        get => _validationSummary;
        private set => SetField(ref _validationSummary, value);
    }

    public string? SelectedSqliteDatabase
    {
        get => _selectedSqliteDatabase;
        set
        {
            if (SetField(ref _selectedSqliteDatabase, value))
            {
                LoadSelectedSqliteSchema();
            }
        }
    }

    public SqliteTableInfo? SelectedSqliteTable
    {
        get => _selectedSqliteTable;
        set
        {
            if (SetField(ref _selectedSqliteTable, value) && value is not null)
            {
                SqlQueryText = $"SELECT * FROM \"{value.Name.Replace("\"", "\"\"")}\" LIMIT 50;";
                ExecuteSqlQuery();
            }
        }
    }

    public string SqlQueryText
    {
        get => _sqlQueryText;
        set => SetField(ref _sqlQueryText, value);
    }

    public string SqlQueryResultText
    {
        get => _sqlQueryResultText;
        private set => SetField(ref _sqlQueryResultText, value);
    }

    public WorkspaceFileEntry? SelectedGraphAsset
    {
        get => _selectedGraphAsset;
        set
        {
            if (SetField(ref _selectedGraphAsset, value))
            {
                InspectSelectedGraph();
            }
        }
    }

    public string GraphInspectionText
    {
        get => _graphInspectionText;
        private set => SetField(ref _graphInspectionText, value);
    }

    public string ClientUrlText
    {
        get => _clientUrlText;
        set
        {
            if (SetField(ref _clientUrlText, value))
            {
                OnPropertyChanged(nameof(LiveMcpCommand));
            }
        }
    }

    public string ServerUrlText
    {
        get => _serverUrlText;
        set
        {
            if (SetField(ref _serverUrlText, value))
            {
                OnPropertyChanged(nameof(LiveMcpCommand));
            }
        }
    }

    public string ClientConnectionStatus
    {
        get => _clientConnectionStatus;
        private set => SetField(ref _clientConnectionStatus, value);
    }

    public string ServerConnectionStatus
    {
        get => _serverConnectionStatus;
        private set => SetField(ref _serverConnectionStatus, value);
    }

    public string LiveStatusDetails
    {
        get => _liveStatusDetails;
        private set => SetField(ref _liveStatusDetails, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    public ICommand SelectSectionCommand { get; }
    public ICommand RefreshAssetsCommand { get; }
    public ICommand ValidateSelectedAssetCommand { get; }
    public ICommand RunSqlQueryCommand { get; }
    public ICommand RefreshLiveStatusCommand { get; }

    public void RefreshAssets()
    {
        AssetEntries.Clear();
        string? ext = string.IsNullOrWhiteSpace(ExtensionFilter) ? null : ExtensionFilter.Trim();

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            IReadOnlyList<WorkspaceSearchHit> hits = _assets.Workspace.Search(
                SearchQuery.Trim(),
                extension: ext,
                limit: 300,
                searchContent: false);

            foreach (WorkspaceSearchHit hit in hits)
            {
                AssetEntries.Add(new WorkspaceFileEntry(hit.VirtualPath, hit.Source, -1, Path.GetExtension(hit.VirtualPath)));
            }
        }
        else
        {
            foreach (WorkspaceFileEntry entry in _assets.Workspace.ListFiles(extension: ext, limit: 300))
            {
                AssetEntries.Add(entry);
            }
        }

        StatusMessage = $"Loaded {AssetEntries.Count} asset(s).";
    }

    public void ValidateSelectedAsset()
    {
        if (SelectedAsset is null)
        {
            ValidationSummary = "No asset selected.";
            return;
        }

        try
        {
            AssetValidateResult res = _assets.ValidateAsset(SelectedAsset.VirtualPath);
            ValidationSummary = res.Valid
                ? $"VALID ({res.Format}) — 0 error(s), {res.Diagnostics.Count} diagnostic(s)."
                : $"INVALID ({res.Format}) — {res.Diagnostics.Count} diagnostic(s): {string.Join("; ", res.Diagnostics.Select(d => $"{d.Code}@{d.Location}: {d.Message}"))}";
            StatusMessage = ValidationSummary;
        }
        catch (Exception ex)
        {
            ValidationSummary = $"Validation error: {ex.Message}";
            StatusMessage = ValidationSummary;
        }
    }

    public void RefreshSqliteDatabases()
    {
        SqliteDatabases.Clear();
        foreach (WorkspaceFileEntry entry in _assets.Workspace.ListFiles(limit: 500, includeStock: false))
        {
            if (entry.Extension.Equals(".db", StringComparison.OrdinalIgnoreCase)
                || entry.Extension.Equals(".sqlite", StringComparison.OrdinalIgnoreCase)
                || entry.Extension.Equals(".sqlite3", StringComparison.OrdinalIgnoreCase))
            {
                SqliteDatabases.Add(entry.VirtualPath);
            }
        }

        if (SqliteDatabases.Count > 0 && SelectedSqliteDatabase is null)
        {
            SelectedSqliteDatabase = SqliteDatabases[0];
        }
    }

    public void LoadSelectedSqliteSchema()
    {
        SqliteTables.Clear();
        if (string.IsNullOrWhiteSpace(SelectedSqliteDatabase))
        {
            SqlQueryResultText = "No SQLite database selected.";
            return;
        }

        try
        {
            SqliteSchemaResult schema = _assets.Data.GetSqliteSchema(SelectedSqliteDatabase);
            foreach (SqliteTableInfo table in schema.Tables)
            {
                SqliteTables.Add(table);
            }

            SqlQueryResultText = $"Loaded {schema.Tables.Count} table(s) from '{SelectedSqliteDatabase}'.";
            if (SqliteTables.Count > 0)
            {
                SelectedSqliteTable = SqliteTables[0];
            }
        }
        catch (Exception ex)
        {
            SqlQueryResultText = $"Failed to load SQLite schema: {ex.Message}";
        }
    }

    public void ExecuteSqlQuery()
    {
        if (string.IsNullOrWhiteSpace(SelectedSqliteDatabase) || string.IsNullOrWhiteSpace(SqlQueryText))
        {
            return;
        }

        try
        {
            SqliteQueryResult res = _assets.Data.QuerySqlite(SelectedSqliteDatabase, SqlQueryText, limit: 100);
            var sb = new StringBuilder();
            sb.AppendLine(string.Join(" | ", res.Columns));
            sb.AppendLine(new string('-', Math.Max(12, res.Columns.Count * 14)));
            foreach (IReadOnlyList<object?> row in res.Rows)
            {
                sb.AppendLine(string.Join(" | ", row.Select(v => v?.ToString() ?? "NULL")));
            }

            if (res.Truncated)
            {
                sb.AppendLine("... (truncated)");
            }

            SqlQueryResultText = sb.ToString().TrimEnd();
            StatusMessage = $"Query returned {res.Rows.Count} row(s).";
        }
        catch (Exception ex)
        {
            SqlQueryResultText = $"Query error: {ex.Message}";
            StatusMessage = SqlQueryResultText;
        }
    }

    public void RefreshGraphAssets()
    {
        GraphAssets.Clear();
        foreach (WorkspaceFileEntry entry in _assets.Workspace.ListFiles(limit: 500))
        {
            if (GraphExtensions.Contains(entry.Extension))
            {
                GraphAssets.Add(entry);
            }
        }
    }

    public void InspectSelectedGraph()
    {
        if (SelectedGraphAsset is null)
        {
            GraphInspectionText = "Select a .ui, .dgr, .tgr, or .psg asset to inspect.";
            return;
        }

        try
        {
            string path = SelectedGraphAsset.VirtualPath;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            object inspected = ext switch
            {
                ".psg" => _assets.Psg.Inspect(path),
                ".ui" => _assets.Ui.Inspect(path),
                ".dgr" or ".tgr" => _assets.Terrain.Inspect(path),
                _ => _assets.ReadAsset(path),
            };
            GraphInspectionText = JsonSerializer.Serialize(inspected, PrettyJson);
            StatusMessage = $"Inspected '{path}'.";
        }
        catch (Exception ex)
        {
            GraphInspectionText = $"Inspection failed: {ex.Message}";
            StatusMessage = GraphInspectionText;
        }
    }

    public async Task RefreshLiveStatusAsync(CancellationToken ct = default)
    {
        var opts = _liveOptions with
        {
            ClientUrl = string.IsNullOrWhiteSpace(ClientUrlText) ? null : ClientUrlText.Trim(),
            ServerUrl = string.IsNullOrWhiteSpace(ServerUrlText) ? null : ServerUrlText.Trim(),
        };

        LiveEndpointConfig? clientEp;
        LiveEndpointConfig? serverEp;
        var sb = new StringBuilder();

        try
        {
            clientEp = LiveEndpointDiscovery.ResolveClientEndpoint(opts);
        }
        catch (EditorException ex)
        {
            clientEp = null;
            ClientConnectionStatus = $"Invalid URL ({ex.ErrorCode})";
            sb.AppendLine($"Client URL error: {ex.Message}");
        }

        try
        {
            serverEp = LiveEndpointDiscovery.ResolveServerEndpoint(opts);
        }
        catch (EditorException ex)
        {
            serverEp = null;
            ServerConnectionStatus = $"Invalid URL ({ex.ErrorCode})";
            sb.AppendLine($"Server URL error: {ex.Message}");
        }

        using var bridge = new LiveBridgeClient(clientEp, serverEp);

        if (clientEp is null)
        {
            if (!ClientConnectionStatus.StartsWith("Invalid", StringComparison.Ordinal))
            {
                ClientConnectionStatus = "Not Configured";
            }

            sb.AppendLine("LECE Client: not configured / no lece-ctl-*.token found.");
        }
        else
        {
            try
            {
                JsonNode? health = await bridge.GetClientJsonAsync("/health", ct).ConfigureAwait(false);
                ClientConnectionStatus = $"Connected ({clientEp.BaseUri.Authority})";
                sb.AppendLine($"LECE Client ({clientEp.BaseUri}):");
                sb.AppendLine(health?.ToJsonString(PrettyJson) ?? "{}");
            }
            catch (EditorException ex)
            {
                ClientConnectionStatus = $"Disconnected ({ex.ErrorCode})";
                sb.AppendLine($"LECE Client ({clientEp.BaseUri}): {ex.Message}");
            }
        }

        sb.AppendLine();

        if (serverEp is null)
        {
            if (!ServerConnectionStatus.StartsWith("Invalid", StringComparison.Ordinal))
            {
                ServerConnectionStatus = "Not Configured";
            }

            sb.AppendLine("Core Server: not configured / no .le-gateway-rpc-*.token found.");
        }
        else
        {
            try
            {
                JsonNode? health = await bridge.GetServerJsonAsync("/health", ct).ConfigureAwait(false);
                ServerConnectionStatus = $"Connected ({serverEp.BaseUri.Authority})";
                sb.AppendLine($"Core Server ({serverEp.BaseUri}):");
                sb.AppendLine(health?.ToJsonString(PrettyJson) ?? "{}");
            }
            catch (EditorException ex)
            {
                ServerConnectionStatus = $"Disconnected ({ex.ErrorCode})";
                sb.AppendLine($"Core Server ({serverEp.BaseUri}): {ex.Message}");
            }
        }

        LiveStatusDetails = sb.ToString().TrimEnd();
        StatusMessage = $"Live status refreshed — Client: {ClientConnectionStatus} | Server: {ServerConnectionStatus}";
    }

    private void LoadSelectedAssetPreview()
    {
        ValidationSummary = string.Empty;
        if (SelectedAsset is null)
        {
            AssetPreviewText = "Select an asset from the VFS browser to preview its content.";
            return;
        }

        try
        {
            AssetReadResult read = _assets.ReadAsset(SelectedAsset.VirtualPath);
            if (!read.IsBinary && read.Text is not null)
            {
                AssetPreviewText = read.Text;
            }
            else if (read.Parsed is not null)
            {
                AssetPreviewText = JsonSerializer.Serialize(read.Parsed, PrettyJson);
            }
            else
            {
                AssetPreviewText = $"Binary asset '{read.VirtualPath}' ({read.Format}, {read.SizeBytes} bytes, source={read.Source}).";
            }

            StatusMessage = $"Previewed '{read.VirtualPath}' ({read.SizeBytes} bytes).";
        }
        catch (Exception ex)
        {
            AssetPreviewText = $"Failed to read '{SelectedAsset.VirtualPath}': {ex.Message}";
            StatusMessage = AssetPreviewText;
        }
    }

    private static LiveEndpointConfig? SafeResolve(Func<LiveEndpointConfig?> resolver)
    {
        try
        {
            return resolver();
        }
        catch
        {
            return null;
        }
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public void Dispose()
    {
        if (_ownsAssetService)
        {
            _assets.Dispose();
        }
    }
}
