using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Input;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Tools;
using LocalExile.Editor.Core.Transactions;
using LocalExile.Editor.Core.Workspace;
using LocalExile.Editor.LiveMcp;
using LocalExile.Editor.Mcp;

namespace LocalExile.Editor.App.ViewModels;

public enum EditorWorkspaceSection
{
    AssetsVfs,
    DataSqlite,
    GraphsLayouts,
    ObjectsGeal,
    ShaderEnv,
    UndoDiff,
    LiveInspector,
    McpStatus,
}

/// <summary>
/// Headless-verifiable shell ViewModel driving all LocalExile Editor Suite workspaces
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

    private static readonly HashSet<string> ObjectExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ao", ".aoc", ".ot", ".otc", ".it", ".itc", ".geal",
    };

    private static readonly HashSet<string> ShaderEnvExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mat", ".fxgraph", ".ffx", ".env",
    };

    private readonly IAssetService _assets;
    private readonly bool _ownsAssetService;
    private LiveMcpOptions _liveOptions;

    private WorkspaceTabItem? _activeTab;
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
    private string _psgNodeIdInput = string.Empty;
    private string _psgTargetNodeIdInput = string.Empty;
    private string _psgGroupIndexInput = "0";

    private WorkspaceFileEntry? _selectedObjectAsset;
    private bool _resolveObjectInheritance = true;
    private string _objectInspectionText = "Select an .ao, .ot, .aoc, .it, or .geal asset to inspect inheritance and GEAL AST.";
    private string _gealValidationSummary = string.Empty;

    private WorkspaceFileEntry? _selectedShaderEnvAsset;
    private string _shaderEnvInspectionText = "Select a .mat, .fxgraph, .ffx, or .env asset to inspect or patch.";
    private string _envPatchJsonPath = string.Empty;
    private string _envPatchValue = string.Empty;

    private string _unifiedDiffText = "No pending or session diffs.";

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

        DataTableEditor = new DataTableEditorViewModel(_assets, RefreshTransactionState);
        GraphEditor = new GraphViewModel(_assets, RefreshTransactionState);
        StructuredInspector = new StructuredAssetInspectorViewModel(_assets, RefreshTransactionState);
        LiveBridge = new LiveBridgeViewModel(_liveOptions, allowWrites: _assets.Workspace.AllowWrites);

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

        OpenAssetTabCommand = new RelayCommand(p =>
        {
            if (p is WorkspaceFileEntry entry)
            {
                OpenAssetTab(entry.VirtualPath);
            }
            else if (p is string path && !string.IsNullOrWhiteSpace(path))
            {
                OpenAssetTab(path);
            }
            else if (SelectedAsset is not null)
            {
                OpenAssetTab(SelectedAsset.VirtualPath);
            }
        });

        CloseTabCommand = new RelayCommand(p =>
        {
            if (p is WorkspaceTabItem tab)
            {
                CloseTab(tab);
            }
        });

        SelectTabCommand = new RelayCommand(p =>
        {
            if (p is WorkspaceTabItem tab)
            {
                ActiveTab = tab;
            }
        });

        RefreshAssetsCommand = new RelayCommand(RefreshAssets);
        ValidateSelectedAssetCommand = new RelayCommand(ValidateSelectedAsset);
        RunSqlQueryCommand = new RelayCommand(ExecuteSqlQuery);
        ValidateSelectedGraphCommand = new RelayCommand(ValidateSelectedGraph);
        AddPsgNodeCommand = new RelayCommand(AddPsgNode);
        ConnectPsgNodesCommand = new RelayCommand(ConnectPsgNodes);
        InspectSelectedObjectCommand = new RelayCommand(InspectSelectedObject);
        ValidateSelectedGealCommand = new RelayCommand(ValidateSelectedGeal);
        InspectSelectedShaderEnvCommand = new RelayCommand(InspectSelectedShaderEnv);
        PatchSelectedEnvCommand = new RelayCommand(PatchSelectedEnv);
        RefreshDiffCommand = new RelayCommand(RefreshTransactionState);
        UndoCommand = new RelayCommand(ExecuteUndo);
        RedoCommand = new RelayCommand(ExecuteRedo);
        CommitStagedCommand = new RelayCommand(ExecuteCommitStaged);
        DiscardStagedCommand = new RelayCommand(ExecuteDiscardStaged);
        RefreshExternalToolsCommand = new RelayCommand(RefreshExternalTools);
        RefreshLiveStatusCommand = new AsyncRelayCommand(() => RefreshLiveStatusAsync());

        RefreshAssets();
        RefreshSqliteDatabases();
        RefreshGraphAssets();
        RefreshObjectAssets();
        RefreshShaderEnvAssets();
        RefreshTransactionState();
        RefreshExternalTools();

        var explorerTab = new WorkspaceTabItem("section:AssetsVfs", "Workspace Explorer", WorkspaceTabKind.AssetsVfs, canClose: false);
        OpenTabs.Add(explorerTab);
        _activeTab = explorerTab;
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

    public int UndoCount => _assets.TransactionLog.UndoCount;
    public int RedoCount => _assets.TransactionLog.RedoCount;
    public int StagedCount => _assets.TransactionLog.StagedCount;

    public DataTableEditorViewModel DataTableEditor { get; }
    public GraphViewModel GraphEditor { get; }
    public StructuredAssetInspectorViewModel StructuredInspector { get; }
    public LiveBridgeViewModel LiveBridge { get; }

    public ObservableCollection<WorkspaceTabItem> OpenTabs { get; } = [];

    public WorkspaceTabItem? ActiveTab
    {
        get => _activeTab;
        set
        {
            if (SetField(ref _activeTab, value) && value is not null)
            {
                ActivateTabContent(value);
            }
        }
    }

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
                OnPropertyChanged(nameof(IsObjectsGealSelected));
                OnPropertyChanged(nameof(IsShaderEnvSelected));
                OnPropertyChanged(nameof(IsUndoDiffSelected));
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
        EditorWorkspaceSection.ObjectsGeal => "Objects & GEAL (.ao, .ot, .it, .geal)",
        EditorWorkspaceSection.ShaderEnv => "Shaders, Materials & Env (.mat, .fxgraph, .env)",
        EditorWorkspaceSection.UndoDiff => "Undo / Redo & Unified Diff",
        EditorWorkspaceSection.LiveInspector => "Live Client / Server Inspector",
        EditorWorkspaceSection.McpStatus => "MCP Agent & External Tools Status",
        _ => "LocalExile Editor",
    };

    public bool IsAssetsVfsSelected => ActiveSection == EditorWorkspaceSection.AssetsVfs;
    public bool IsDataSqliteSelected => ActiveSection == EditorWorkspaceSection.DataSqlite;
    public bool IsGraphsLayoutsSelected => ActiveSection == EditorWorkspaceSection.GraphsLayouts;
    public bool IsObjectsGealSelected => ActiveSection == EditorWorkspaceSection.ObjectsGeal;
    public bool IsShaderEnvSelected => ActiveSection == EditorWorkspaceSection.ShaderEnv;
    public bool IsUndoDiffSelected => ActiveSection == EditorWorkspaceSection.UndoDiff;
    public bool IsLiveInspectorSelected => ActiveSection == EditorWorkspaceSection.LiveInspector;
    public bool IsMcpStatusSelected => ActiveSection == EditorWorkspaceSection.McpStatus;

    public ObservableCollection<WorkspaceFileEntry> AssetEntries { get; } = [];
    public ObservableCollection<string> SqliteDatabases { get; } = [];
    public ObservableCollection<SqliteTableInfo> SqliteTables { get; } = [];
    public ObservableCollection<WorkspaceFileEntry> GraphAssets { get; } = [];
    public ObservableCollection<WorkspaceFileEntry> ObjectAssets { get; } = [];
    public ObservableCollection<WorkspaceFileEntry> ShaderEnvAssets { get; } = [];
    public ObservableCollection<TransactionSummary> TransactionHistory { get; } = [];
    public ObservableCollection<ExternalToolStatus> ExternalTools { get; } = [];

    public bool HasNoTransactions => TransactionHistory.Count == 0;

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

    public string PsgNodeIdInput
    {
        get => _psgNodeIdInput;
        set => SetField(ref _psgNodeIdInput, value);
    }

    public string PsgTargetNodeIdInput
    {
        get => _psgTargetNodeIdInput;
        set => SetField(ref _psgTargetNodeIdInput, value);
    }

    public string PsgGroupIndexInput
    {
        get => _psgGroupIndexInput;
        set => SetField(ref _psgGroupIndexInput, value);
    }

    public WorkspaceFileEntry? SelectedObjectAsset
    {
        get => _selectedObjectAsset;
        set
        {
            if (SetField(ref _selectedObjectAsset, value))
            {
                InspectSelectedObject();
            }
        }
    }

    public bool ResolveObjectInheritance
    {
        get => _resolveObjectInheritance;
        set
        {
            if (SetField(ref _resolveObjectInheritance, value))
            {
                InspectSelectedObject();
            }
        }
    }

    public string ObjectInspectionText
    {
        get => _objectInspectionText;
        private set => SetField(ref _objectInspectionText, value);
    }

    public string GealValidationSummary
    {
        get => _gealValidationSummary;
        private set => SetField(ref _gealValidationSummary, value);
    }

    public WorkspaceFileEntry? SelectedShaderEnvAsset
    {
        get => _selectedShaderEnvAsset;
        set
        {
            if (SetField(ref _selectedShaderEnvAsset, value))
            {
                InspectSelectedShaderEnv();
            }
        }
    }

    public string ShaderEnvInspectionText
    {
        get => _shaderEnvInspectionText;
        private set => SetField(ref _shaderEnvInspectionText, value);
    }

    public string EnvPatchJsonPath
    {
        get => _envPatchJsonPath;
        set => SetField(ref _envPatchJsonPath, value);
    }

    public string EnvPatchValue
    {
        get => _envPatchValue;
        set => SetField(ref _envPatchValue, value);
    }

    public string UnifiedDiffText
    {
        get => _unifiedDiffText;
        private set => SetField(ref _unifiedDiffText, value);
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
    public ICommand OpenAssetTabCommand { get; }
    public ICommand CloseTabCommand { get; }
    public ICommand SelectTabCommand { get; }
    public ICommand RefreshAssetsCommand { get; }
    public ICommand ValidateSelectedAssetCommand { get; }
    public ICommand RunSqlQueryCommand { get; }
    public ICommand ValidateSelectedGraphCommand { get; }
    public ICommand AddPsgNodeCommand { get; }
    public ICommand ConnectPsgNodesCommand { get; }
    public ICommand InspectSelectedObjectCommand { get; }
    public ICommand ValidateSelectedGealCommand { get; }
    public ICommand InspectSelectedShaderEnvCommand { get; }
    public ICommand PatchSelectedEnvCommand { get; }
    public ICommand RefreshDiffCommand { get; }
    public ICommand UndoCommand { get; }
    public ICommand RedoCommand { get; }
    public ICommand CommitStagedCommand { get; }
    public ICommand DiscardStagedCommand { get; }
    public ICommand RefreshExternalToolsCommand { get; }
    public ICommand RefreshLiveStatusCommand { get; }

    public WorkspaceTabItem OpenAssetTab(string virtualPath)
    {
        string canonical = _assets.Workspace.NormalizeVirtualPath(virtualPath);
        WorkspaceTabItem? existing = OpenTabs.FirstOrDefault(
            t => string.Equals(t.VirtualPath, canonical, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            ActiveTab = existing;
            return existing;
        }

        string ext = Path.GetExtension(canonical).ToLowerInvariant();
        WorkspaceTabKind kind = ext switch
        {
            ".db" or ".sqlite" or ".sqlite3" => WorkspaceTabKind.DataTable,
            ".psg" or ".dgr" or ".tgr" or ".fxgraph" or ".mat" => WorkspaceTabKind.Graph,
            ".ui" or ".env" or ".ot" or ".otc" or ".ao" or ".aoc" or ".it" or ".itc" or ".geal" or ".ffx" => WorkspaceTabKind.StructuredInspector,
            _ => WorkspaceTabKind.AssetsVfs,
        };

        WorkspaceTabItem tab = null!;
        tab = new WorkspaceTabItem(
            id: $"asset:{canonical}",
            title: Path.GetFileName(canonical),
            kind: kind,
            virtualPath: canonical,
            canClose: true,
            closeCommand: new RelayCommand(() => CloseTab(tab)));

        OpenTabs.Add(tab);
        ActiveTab = tab;
        StatusMessage = $"Opened tab '{tab.Title}' ({kind}).";
        return tab;
    }

    public void CloseTab(WorkspaceTabItem tab)
    {
        if (!tab.CanClose)
        {
            return;
        }

        int idx = OpenTabs.IndexOf(tab);
        if (idx < 0)
        {
            return;
        }

        OpenTabs.RemoveAt(idx);
        if (ReferenceEquals(ActiveTab, tab))
        {
            ActiveTab = OpenTabs.Count > 0 ? OpenTabs[Math.Max(0, idx - 1)] : null;
        }
    }

    private void ActivateTabContent(WorkspaceTabItem tab)
    {
        switch (tab.Kind)
        {
            case WorkspaceTabKind.DataTable:
                ActiveSection = EditorWorkspaceSection.DataSqlite;
                if (!string.IsNullOrEmpty(tab.VirtualPath))
                {
                    DataTableEditor.SelectedDatabase = tab.VirtualPath;
                }
                break;

            case WorkspaceTabKind.Graph:
                ActiveSection = EditorWorkspaceSection.GraphsLayouts;
                if (!string.IsNullOrEmpty(tab.VirtualPath))
                {
                    GraphEditor.LoadGraphByPath(tab.VirtualPath);
                }
                break;

            case WorkspaceTabKind.StructuredInspector:
                ActiveSection = EditorWorkspaceSection.ObjectsGeal;
                if (!string.IsNullOrEmpty(tab.VirtualPath))
                {
                    StructuredInspector.LoadAssetByPath(tab.VirtualPath);
                }
                break;

            case WorkspaceTabKind.LiveBridge:
                ActiveSection = EditorWorkspaceSection.LiveInspector;
                break;

            case WorkspaceTabKind.UndoDiff:
                ActiveSection = EditorWorkspaceSection.UndoDiff;
                RefreshTransactionState();
                break;

            case WorkspaceTabKind.McpStatus:
                ActiveSection = EditorWorkspaceSection.McpStatus;
                break;

            default:
                ActiveSection = EditorWorkspaceSection.AssetsVfs;
                break;
        }
    }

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

        if (AssetEntries.Count > 0 && (SelectedAsset is null || !AssetEntries.Any(a => string.Equals(a.VirtualPath, SelectedAsset.VirtualPath, StringComparison.OrdinalIgnoreCase))))
        {
            SelectedAsset = AssetEntries[0];
        }
        else if (AssetEntries.Count == 0)
        {
            SelectedAsset = null;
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
        foreach (WorkspaceFileEntry entry in _assets.Workspace.ListFilesByExtensions(GraphExtensions, limit: 200))
        {
            GraphAssets.Add(entry);
        }

        if (GraphAssets.Count > 0 && SelectedGraphAsset is null)
        {
            SelectedGraphAsset = GraphAssets[0];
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

    public void ValidateSelectedGraph()
    {
        if (SelectedGraphAsset is null)
        {
            StatusMessage = "No graph asset selected.";
            return;
        }

        try
        {
            string path = SelectedGraphAsset.VirtualPath;
            object result = Path.GetExtension(path).Equals(".psg", StringComparison.OrdinalIgnoreCase)
                ? _assets.Psg.Validate(path)
                : _assets.ValidateAsset(path);
            GraphInspectionText = JsonSerializer.Serialize(result, PrettyJson);
            StatusMessage = $"Validated '{path}'.";
        }
        catch (Exception ex)
        {
            GraphInspectionText = $"Graph validation failed: {ex.Message}";
            StatusMessage = GraphInspectionText;
        }
    }

    public void AddPsgNode()
    {
        if (SelectedGraphAsset is null || !SelectedGraphAsset.Extension.Equals(".psg", StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage = "Select a .psg file to add a node.";
            return;
        }

        if (!uint.TryParse(PsgNodeIdInput, out uint nodeId) || !int.TryParse(PsgGroupIndexInput, out int groupIdx))
        {
            StatusMessage = "Enter numeric Node ID and Group Index.";
            return;
        }

        try
        {
            AssetOperationResult<PsgInspectResult> res = _assets.Psg.AddNode(SelectedGraphAsset.VirtualPath, nodeId, groupIdx);
            GraphInspectionText = JsonSerializer.Serialize(res, PrettyJson);
            RefreshTransactionState();
            StatusMessage = res.Ok
                ? $"Added node {nodeId} to '{SelectedGraphAsset.VirtualPath}'."
                : $"Add node failed: {res.ErrorMessage}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Add node error: {ex.Message}";
        }
    }

    public void ConnectPsgNodes()
    {
        if (SelectedGraphAsset is null || !SelectedGraphAsset.Extension.Equals(".psg", StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage = "Select a .psg file to connect nodes.";
            return;
        }

        if (!uint.TryParse(PsgNodeIdInput, out uint fromId) || !uint.TryParse(PsgTargetNodeIdInput, out uint toId))
        {
            StatusMessage = "Enter numeric From Node ID and Target Node ID.";
            return;
        }

        try
        {
            AssetOperationResult<PsgInspectResult> res = _assets.Psg.ConnectNodes(SelectedGraphAsset.VirtualPath, fromId, toId);
            GraphInspectionText = JsonSerializer.Serialize(res, PrettyJson);
            RefreshTransactionState();
            StatusMessage = res.Ok
                ? $"Connected {fromId} -> {toId} in '{SelectedGraphAsset.VirtualPath}'."
                : $"Connect nodes failed: {res.ErrorMessage}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Connect nodes error: {ex.Message}";
        }
    }

    public void RefreshObjectAssets()
    {
        ObjectAssets.Clear();
        foreach (WorkspaceFileEntry entry in _assets.Workspace.ListFilesByExtensions(ObjectExtensions, limit: 200))
        {
            ObjectAssets.Add(entry);
        }

        if (ObjectAssets.Count > 0 && SelectedObjectAsset is null)
        {
            SelectedObjectAsset = ObjectAssets[0];
        }
    }

    public void InspectSelectedObject()
    {
        GealValidationSummary = string.Empty;
        if (SelectedObjectAsset is null)
        {
            ObjectInspectionText = "Select an .ao, .ot, .aoc, .it, or .geal asset to inspect.";
            return;
        }

        try
        {
            string path = SelectedObjectAsset.VirtualPath;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            object inspected = ext == ".geal"
                ? _assets.Obj.InspectGeal(path)
                : ResolveObjectInheritance
                    ? _assets.Obj.ResolveInheritanceChain(path)
                    : _assets.Obj.Inspect(path, resolveInheritance: false);
            ObjectInspectionText = JsonSerializer.Serialize(inspected, PrettyJson);
            StatusMessage = $"Inspected object/GEAL '{path}'.";
        }
        catch (Exception ex)
        {
            ObjectInspectionText = $"Object/GEAL inspection failed: {ex.Message}";
            StatusMessage = ObjectInspectionText;
        }
    }

    public void ValidateSelectedGeal()
    {
        if (SelectedObjectAsset is null)
        {
            GealValidationSummary = "No object/GEAL asset selected.";
            return;
        }

        try
        {
            GealValidateResult res = _assets.Obj.ValidateGeal(SelectedObjectAsset.VirtualPath);
            GealValidationSummary = res.Valid
                ? $"GEAL VALID — {res.ScriptCount} script(s), 0 error(s)."
                : $"GEAL INVALID — {res.Diagnostics.Count} diagnostic(s).";
            ObjectInspectionText = JsonSerializer.Serialize(res, PrettyJson);
            StatusMessage = GealValidationSummary;
        }
        catch (Exception ex)
        {
            GealValidationSummary = $"GEAL validation error: {ex.Message}";
            StatusMessage = GealValidationSummary;
        }
    }

    public void RefreshShaderEnvAssets()
    {
        ShaderEnvAssets.Clear();
        foreach (WorkspaceFileEntry entry in _assets.Workspace.ListFilesByExtensions(ShaderEnvExtensions, limit: 200))
        {
            ShaderEnvAssets.Add(entry);
        }

        if (ShaderEnvAssets.Count > 0 && (SelectedShaderEnvAsset is null || !ShaderEnvAssets.Any(a => string.Equals(a.VirtualPath, SelectedShaderEnvAsset.VirtualPath, StringComparison.OrdinalIgnoreCase))))
        {
            SelectedShaderEnvAsset = ShaderEnvAssets[0];
        }
        else if (ShaderEnvAssets.Count == 0)
        {
            SelectedShaderEnvAsset = null;
            ShaderEnvInspectionText = "No .mat, .fxgraph, .ffx, or .env assets found in workspace or bundles.";
        }
    }

    public void InspectSelectedShaderEnv()
    {
        if (SelectedShaderEnvAsset is null)
        {
            ShaderEnvInspectionText = "Select a .mat, .fxgraph, .ffx, or .env asset to inspect.";
            return;
        }

        try
        {
            string path = SelectedShaderEnvAsset.VirtualPath;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            object inspected = ext switch
            {
                ".mat" => _assets.ShaderEnv.InspectMaterial(path),
                ".fxgraph" => _assets.ShaderEnv.InspectFxGraph(path),
                ".env" => _assets.ShaderEnv.InspectEnv(path),
                _ => _assets.ReadAsset(path),
            };
            ShaderEnvInspectionText = JsonSerializer.Serialize(inspected, PrettyJson);
            StatusMessage = $"Inspected '{path}'.";
        }
        catch (Exception ex)
        {
            ShaderEnvInspectionText = $"Inspection failed: {ex.Message}";
            StatusMessage = ShaderEnvInspectionText;
        }
    }

    public void PatchSelectedEnv()
    {
        if (SelectedShaderEnvAsset is null || !SelectedShaderEnvAsset.Extension.Equals(".env", StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage = "Select an .env asset to patch.";
            return;
        }

        if (string.IsNullOrWhiteSpace(EnvPatchJsonPath))
        {
            StatusMessage = "Enter a JSON path (e.g. fog.density) to patch.";
            return;
        }

        try
        {
            JsonElement? parsedValue = TryParseJsonLiteral(EnvPatchValue);
            AssetOperationResult<EnvInspectResult> res = parsedValue.HasValue
                ? _assets.ShaderEnv.PatchEnv(SelectedShaderEnvAsset.VirtualPath, EnvPatchJsonPath.Trim(), value: parsedValue.Value)
                : _assets.ShaderEnv.PatchEnv(SelectedShaderEnvAsset.VirtualPath, EnvPatchJsonPath.Trim(), stringValue: EnvPatchValue);
            ShaderEnvInspectionText = JsonSerializer.Serialize(res, PrettyJson);
            RefreshTransactionState();
            StatusMessage = res.Ok
                ? $"Patched '{EnvPatchJsonPath}' in '{SelectedShaderEnvAsset.VirtualPath}'."
                : $"Env patch failed: {res.ErrorMessage}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Env patch error: {ex.Message}";
        }
    }

    private static JsonElement? TryParseJsonLiteral(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw.Trim());
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void RefreshTransactionState()
    {
        TransactionHistory.Clear();
        foreach (TransactionSummary item in _assets.TransactionLog.GetHistory())
        {
            TransactionHistory.Add(item);
        }

        WorkspaceDiffResult diff = _assets.TransactionLog.GetWorkspaceDiff();
        UnifiedDiffText = string.IsNullOrWhiteSpace(diff.UnifiedDiff)
            ? $"Make an edit in any tab to see staged changes and diffs here.\n(Staged: {diff.StagedCount}, Undo: {diff.UndoCount}, Redo: {diff.RedoCount})"
            : diff.UnifiedDiff;

        OnPropertyChanged(nameof(HasNoTransactions));
        OnPropertyChanged(nameof(UndoCount));
        OnPropertyChanged(nameof(RedoCount));
        OnPropertyChanged(nameof(StagedCount));
    }

    public void ExecuteUndo()
    {
        try
        {
            AssetOperationResult<UndoRedoResult> res = _assets.Undo();
            RefreshTransactionState();
            StatusMessage = res.Ok && res.Data is not null
                ? $"Undid {res.Data.TransactionId} ({res.Data.Description})."
                : $"Undo failed: {res.ErrorMessage}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Undo error: {ex.Message}";
        }
    }

    public void ExecuteRedo()
    {
        try
        {
            AssetOperationResult<UndoRedoResult> res = _assets.Redo();
            RefreshTransactionState();
            StatusMessage = res.Ok && res.Data is not null
                ? $"Redid {res.Data.TransactionId} ({res.Data.Description})."
                : $"Redo failed: {res.ErrorMessage}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Redo error: {ex.Message}";
        }
    }

    public void ExecuteCommitStaged()
    {
        try
        {
            WorkspaceCommitResult res = _assets.TransactionLog.CommitAll();
            RefreshTransactionState();
            StatusMessage = res.CommittedPaths.Count > 0
                ? $"Committed {res.CommittedPaths.Count} staged file(s) ({res.TransactionId})."
                : "No staged files to commit.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Commit error: {ex.Message}";
        }
    }

    public void ExecuteDiscardStaged()
    {
        try
        {
            IReadOnlyList<string> discarded = _assets.TransactionLog.DiscardAll();
            RefreshTransactionState();
            StatusMessage = discarded.Count > 0
                ? $"Discarded {discarded.Count} staged edit(s)."
                : "No staged edits to discard.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Discard error: {ex.Message}";
        }
    }

    public void RefreshExternalTools()
    {
        ExternalTools.Clear();
        ExternalToolsReport report = _assets.ExternalTools.DetectAll();
        foreach (ExternalToolStatus tool in report.Tools)
        {
            ExternalTools.Add(tool);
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
                JsonNode? health = await bridge.GetClientJsonAsync("/health", ct);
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
                JsonNode? health = await bridge.GetServerJsonAsync("/health", ct);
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
        LiveBridge.Dispose();
        if (_ownsAssetService)
        {
            _assets.Dispose();
        }
    }
}
