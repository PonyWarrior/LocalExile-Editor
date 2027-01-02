using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Input;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using LocalExile.Client.AssetPipeline.Dds;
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
    AssetDocument,
    DataSqlite,
    GraphsLayouts,
    ObjectsGeal,
    ShaderEnv,
    ItemsUniques,
    ChangesSnapshots,
    SandboxRecipes,
    ModTools,
    UndoDiff,
    LiveConsole,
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

    private static readonly HashSet<string> SqliteExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".db", ".sqlite", ".sqlite3",
    };

    private readonly IAssetService _assets;
    private readonly bool _ownsAssetService;
    private readonly string? _serverDbPath;
    private readonly RelayCommand _resetActiveToDefaultCommand;
    private readonly RelayCommand _revertBrokenFilesCommand;
    private LiveMcpOptions _liveOptions;

    private WorkspaceTabItem? _activeTab;
    private EditorWorkspaceSection _activeSection = EditorWorkspaceSection.AssetsVfs;
    private string _searchQuery = string.Empty;
    private string _extensionFilter = string.Empty;
    private WorkspaceFileEntry? _selectedAsset;
    private string _assetPreviewText = "Select an asset from the VFS browser to preview its content and diagnostics.";
    private string _previewMetadataText = string.Empty;
    private Bitmap? _previewBitmap;
    private bool _isImagePreviewVisible;
    private bool _isTextPreviewVisible = true;
    private bool _isTextPreviewReadOnly = true;
    private bool _isDatPreviewVisible;
    private bool _canOpenInGraphEditor;
    private bool _canStageTextEdit;
    private string _validationSummary = string.Empty;

    private string _documentVirtualPath = string.Empty;
    private string _documentMetadataText = string.Empty;
    private string _documentValidationSummary = string.Empty;
    private string _documentText = string.Empty;
    private string _loadedDocumentText = string.Empty;
    private bool _isNavRailCollapsed;
    private Bitmap? _documentBitmap;
    private bool _isDocumentImageVisible;
    private bool _isDocumentTextVisible = true;
    private bool _isDocumentTextReadOnly = true;
    private bool _canStageDocumentTextEdit;
    private bool _canOpenDocumentInGraphEditor;
    private bool _showDocumentLineNumbers;
    private double _documentImageZoom = 1.0;
    private bool _isDocumentImageFit = true;
    private int _documentImagePixelWidth;
    private int _documentImagePixelHeight;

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
    private string _preflightBannerText = string.Empty;
    private readonly ServerPassiveSyncService? _serverPassiveSync;

    public event PropertyChangedEventHandler? PropertyChanged;

    public MainWindowViewModel(
        IAssetService assets,
        LiveMcpOptions? liveOptions = null,
        bool ownsAssetService = false,
        ClientRestartConfig? clientRestartConfig = null,
        IClientProcessRunner? clientProcessRunner = null,
        string? serverDbPath = null,
        ServerRestartConfig? serverRestartConfig = null,
        IServerRestartRunner? serverRestartRunner = null)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _ownsAssetService = ownsAssetService;
        _serverDbPath = string.IsNullOrWhiteSpace(serverDbPath) ? null : serverDbPath.Trim();
        _liveOptions = liveOptions ?? new LiveMcpOptions(SearchDirectory: assets.Workspace.WorkspaceRoot);

        LiveEndpointConfig? clientEp = SafeResolve(() => LiveEndpointDiscovery.ResolveClientEndpoint(_liveOptions));
        LiveEndpointConfig? serverEp = SafeResolve(() => LiveEndpointDiscovery.ResolveServerEndpoint(_liveOptions));
        _clientUrlText = clientEp?.BaseUri.ToString() ?? string.Empty;
        _serverUrlText = serverEp?.BaseUri.ToString() ?? string.Empty;

        LiveBridge = new LiveBridgeViewModel(
            _liveOptions,
            allowWrites: _assets.Workspace.AllowWrites,
            clientRestartConfig: clientRestartConfig,
            processRunner: clientProcessRunner,
            serverRestartConfig: serverRestartConfig,
            serverRestartRunner: serverRestartRunner);
        LiveBridge.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(LiveBridgeViewModel.StatusMessage)
                && (LiveBridge.IsRestartingClient || LiveBridge.IsRestartingServer))
            {
                StatusMessage = LiveBridge.StatusMessage;
            }
            else if (args.PropertyName is nameof(LiveBridgeViewModel.CanRestartServer)
                or nameof(LiveBridgeViewModel.IsRestartingServer))
            {
                OnPropertyChanged(nameof(CanRestartServer));
                if (RestartServerCommand is AsyncRelayCommand restartCmd)
                {
                    restartCmd.RaiseCanExecuteChanged();
                }
            }
            else if (args.PropertyName is nameof(LiveBridgeViewModel.IsConnected)
                or nameof(LiveBridgeViewModel.IsClientConnected)
                or nameof(LiveBridgeViewModel.IsServerConnected)
                or nameof(LiveBridgeViewModel.ClientStatus)
                or nameof(LiveBridgeViewModel.ServerStatus)
                or nameof(LiveBridgeViewModel.ClientUrlText)
                or nameof(LiveBridgeViewModel.ServerUrlText))
            {
                OnPropertyChanged(nameof(IsLiveConnected));
                OnPropertyChanged(nameof(IsLiveConfigured));
                OnPropertyChanged(nameof(LiveConnectionLabel));
                OnPropertyChanged(nameof(LiveConnectionTooltip));
                OnPropertyChanged(nameof(PrimarySaveLabel));
                GraphEditor?.NotifyLiveModeChanged();
            }
        };

        RestartServerCommand = new AsyncRelayCommand(
            async () =>
            {
                PreflightReport preflight = RunWorkspacePreflight();
                if (!preflight.Ok)
                {
                    StatusMessage = $"Server restart blocked by preflight: {PreflightBannerText}";
                    return;
                }

                await LiveBridge.RestartServerAsync();
                StatusMessage = LiveBridge.StatusMessage;
            },
            () => CanRestartServer,
            onError: ex => StatusMessage = $"Server restart error: {ex.Message}");

        ServerPassiveSyncService? serverPassiveSync = !string.IsNullOrWhiteSpace(serverDbPath)
            ? new ServerPassiveSyncService(serverDbPath, _assets.Workspace.WorkspaceRoot)
            : null;
        _serverPassiveSync = serverPassiveSync;

        UndoCommand = new RelayCommand(ExecuteUndo);
        RedoCommand = new RelayCommand(ExecuteRedo);

        DataTableEditor = new DataTableEditorViewModel(
            _assets,
            RefreshTransactionState,
            () => SaveAndHotReloadActiveViewAsync(),
            onFindUsages: OpenFindUsagesFromAnywhere);
        GraphEditor = new GraphViewModel(
            _assets,
            RefreshTransactionState,
            JumpToPassiveSkillsFromGraph,
            () => SaveAndHotReloadActiveViewAsync(),
            isLiveMode: () => LiveBridge.HasConfiguredEndpoints || LiveBridge.IsConnected,
            serverPassiveSync: serverPassiveSync,
            restartServerCommand: RestartServerCommand,
            canRestartServer: () => CanRestartServer,
            undoCommand: UndoCommand,
            redoCommand: RedoCommand,
            onFindUsages: OpenFindUsagesFromAnywhere);
        GraphEditor.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(GraphViewModel.ActiveExtensionFilter))
            {
                OnPropertyChanged(nameof(IsPassiveTreesNavSelected));
                OnPropertyChanged(nameof(IsInteractiveGraphNavSelected));
                OnPropertyChanged(nameof(ActiveSectionTitle));
            }
            else if (args.PropertyName is nameof(GraphViewModel.CanResetToDefault) or nameof(GraphViewModel.SelectedGraphAsset))
            {
                NotifyCanResetActiveChanged();
            }
        };
        StructuredInspector = new StructuredAssetInspectorViewModel(_assets, RefreshTransactionState, () => SaveAndHotReloadActiveViewAsync());
        StructuredInspector.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(StructuredAssetInspectorViewModel.SelectedAsset))
            {
                NotifyCanResetActiveChanged();
            }
        };

        ItemCardEditor = new ItemCardEditorViewModel(_assets, RefreshAfterM3WorkspaceMutation, serverPassiveSync);
        ChangesSummary = new ChangesSummaryViewModel(
            _assets,
            RefreshAfterM3WorkspaceMutation,
            OpenAssetFromPalette,
            serverPassiveSync,
            onExportDatPatch: ExportDatPatchFromChanges);
        ModPackager = new ModPackagerViewModel(
            _assets,
            NavigateToUsageHit,
            _serverDbPath);
        SandboxRecipes = new SandboxRecipesViewModel(
            _assets,
            RefreshAfterM3WorkspaceMutation,
            graphId =>
            {
                OpenPassiveTrees();
                GraphEditor.NodeSearchQuery = graphId.ToString();
                GraphEditor.SearchNodesCommand.Execute(null);
            },
            serverPassiveSync);
        LiveConsole = new LiveConsoleViewModel(
            new LiveBridgeConsoleAdapter(LiveBridge),
            RunWorkspacePreflight,
            () => _assets.Workspace.ListFiles(limit: 5000, includeStock: false)
                .Select(static f => f.VirtualPath)
                .ToList(),
            onOpenSqlStaging: () =>
            {
                ActiveSection = EditorWorkspaceSection.LiveInspector;
                LiveBridge.SelectedTabIndex = 3;
            });
        CommandPalette = new CommandPaletteViewModel(
            _assets,
            OpenAssetFromPalette,
            OpenPassiveFromPalette,
            OpenEntityInCardEditorFromPalette,
            OpenMonsterInDataTableFromPalette);
        RegisterCommandPaletteActions();

        OpenCommandPaletteCommand = new RelayCommand(() => CommandPalette.Open());
        OpenChangesSummaryCommand = new RelayCommand(() =>
        {
            ActiveSection = EditorWorkspaceSection.ChangesSnapshots;
            ChangesSummary.Refresh();
        });
        OpenSandboxRecipesCommand = new RelayCommand(() =>
        {
            ActiveSection = EditorWorkspaceSection.SandboxRecipes;
            SandboxRecipes.EnsureInitialized();
        });
        OpenItemCardEditorCommand = new RelayCommand(() =>
        {
            ActiveSection = EditorWorkspaceSection.ItemsUniques;
            ItemCardEditor.EnsureLoaded();
        });

        _resetActiveToDefaultCommand = new RelayCommand(ResetActiveToDefault, () => CanResetActiveToDefault);
        ResetActiveToDefaultCommand = _resetActiveToDefaultCommand;

        ValidateWorkspaceCommand = new RelayCommand(() => _ = RunWorkspacePreflight());
        _revertBrokenFilesCommand = new RelayCommand(RevertBrokenFiles, () => AllowWrites && HasPreflightErrors);
        RevertBrokenFilesCommand = _revertBrokenFilesCommand;

        OpenPassiveTreesCommand = new RelayCommand(OpenPassiveTrees);
        OpenSelectedInGraphEditorCommand = new RelayCommand(OpenSelectedInGraphEditor);
        OpenDocumentInGraphEditorCommand = new RelayCommand(OpenDocumentInGraphEditor);
        ToggleDocumentLineNumbersCommand = new RelayCommand(() => ShowDocumentLineNumbers = !ShowDocumentLineNumbers);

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
                SelectTab(tab);
            }
        });

        ValidateDocumentCommand = new RelayCommand(ValidateDocumentAsset);
        RevealDocumentInVfsCommand = new RelayCommand(RevealDocumentInVfs);
        StageDocumentEditCommand = new RelayCommand(StageDocumentEdit);
        DocumentZoomFitCommand = new RelayCommand(SetDocumentImageFit);
        DocumentZoomActualCommand = new RelayCommand(() => SetDocumentImageZoom(1.0));
        DocumentZoomInCommand = new RelayCommand(() => StepDocumentImageZoom(1.25));
        DocumentZoomOutCommand = new RelayCommand(() => StepDocumentImageZoom(0.8));

        RefreshAssetsCommand = new RelayCommand(RefreshAssets);
        ValidateSelectedAssetCommand = new RelayCommand(ValidateSelectedAsset);
        StageAssetEditCommand = new RelayCommand(StageSelectedAssetEdit);
        OpenSelectedInDataTablesCommand = new RelayCommand(OpenSelectedInDataTables);
        InspectSelectedShaderEnvCommand = new RelayCommand(InspectSelectedShaderEnv);
        PatchSelectedEnvCommand = new RelayCommand(PatchSelectedEnv);
        RefreshDiffCommand = new RelayCommand(RefreshTransactionState);
        CommitStagedCommand = new RelayCommand(ExecuteCommitStaged);
        SaveActiveViewCommand = new RelayCommand(SaveActiveView);
        _confirmSaveAndCloseTabCommand = new RelayCommand(ConfirmSaveAndCloseTab, () => HasPendingCloseTab);
        _confirmDiscardAndCloseTabCommand = new RelayCommand(ConfirmDiscardAndCloseTab, () => HasPendingCloseTab);
        _cancelCloseTabCommand = new RelayCommand(CancelCloseTab, () => HasPendingCloseTab);
        ConfirmSaveAndCloseTabCommand = _confirmSaveAndCloseTabCommand;
        ConfirmDiscardAndCloseTabCommand = _confirmDiscardAndCloseTabCommand;
        CancelCloseTabCommand = _cancelCloseTabCommand;
        CloseActiveTabCommand = new RelayCommand(() =>
        {
            if (ActiveTab is { CanClose: true } tab)
            {
                CloseTab(tab);
            }
        });
        ToggleNavRailCommand = new RelayCommand(() => IsNavRailCollapsed = !IsNavRailCollapsed);
        SaveAndHotReloadActiveViewCommand = new AsyncRelayCommand(() => SaveAndHotReloadActiveViewAsync(), onError: ex => StatusMessage = $"Save & Hot Reload error: {ex.Message}");
        PrimarySaveCommand = new AsyncRelayCommand(
            async () =>
            {
                if (LiveBridge.IsConnected || LiveBridge.HasConfiguredEndpoints)
                {
                    await SaveAndHotReloadActiveViewAsync();
                }
                else
                {
                    SaveActiveView();
                }
            },
            onError: ex => StatusMessage = $"Save error: {ex.Message}");
        RestartClientCommand = new AsyncRelayCommand(
            async () =>
            {
                PreflightReport preflight = RunWorkspacePreflight();
                if (!preflight.Ok)
                {
                    StatusMessage = $"Client restart blocked by preflight: {PreflightBannerText}";
                    return;
                }

                await LiveBridge.RestartClientAsync();
                StatusMessage = LiveBridge.StatusMessage;
            },
            () => CanRestartClient,
            onError: ex => StatusMessage = $"Client restart error: {ex.Message}");
        DiscardStagedCommand = new RelayCommand(ExecuteDiscardStaged);
        RefreshExternalToolsCommand = new RelayCommand(RefreshExternalTools);

        RefreshAssets();
        RefreshSqliteDatabases();
        RefreshGraphAssets();
        RefreshObjectAssets();
        RefreshShaderEnvAssets();
        RefreshTransactionState();
        RefreshExternalTools();

        var explorerTab = new WorkspaceTabItem("section:AssetsVfs", "Workspace Explorer", WorkspaceTabKind.AssetsVfs, canClose: false)
        {
            IsActive = true,
        };
        OpenTabs.Add(explorerTab);
        _activeTab = explorerTab;
    }

    public static MainWindowViewModel CreateDefault(
        string workspaceRoot,
        string? bundlesRoot = null,
        bool allowWrites = false,
        LiveMcpOptions? liveOptions = null,
        ClientRestartConfig? clientRestartConfig = null,
        IClientProcessRunner? clientProcessRunner = null,
        string? serverDbPath = null,
        ServerRestartConfig? serverRestartConfig = null,
        IServerRestartRunner? serverRestartRunner = null)
    {
        var workspace = new EditorWorkspace(workspaceRoot, bundlesRoot, allowWrites);
        var assets = new AssetService(workspace);
        LiveMcpOptions resolvedLive = liveOptions ?? new LiveMcpOptions(SearchDirectory: workspaceRoot, AllowWrites: allowWrites);
        return new MainWindowViewModel(
            assets,
            resolvedLive,
            ownsAssetService: true,
            clientRestartConfig: clientRestartConfig,
            clientProcessRunner: clientProcessRunner,
            serverDbPath: serverDbPath,
            serverRestartConfig: serverRestartConfig,
            serverRestartRunner: serverRestartRunner);
    }

    public string WorkspaceRoot => _assets.Workspace.WorkspaceRoot;
    public bool AllowWrites => _assets.Workspace.AllowWrites;
    public bool LiveAllowWrites => _liveOptions.AllowWrites;
    public int OfflineToolCount => McpToolCatalog.All.Count;
    public int LiveToolCount => LiveMcpToolCatalog.All.Count;

    public int UndoCount => _assets.TransactionLog.UndoCount;
    public int RedoCount => _assets.TransactionLog.RedoCount;
    public int StagedCount => _assets.TransactionLog.StagedCount;
    public bool HasStagedChanges => StagedCount > 0;
    public bool HasUndoOrRedo => UndoCount > 0 || RedoCount > 0;
    public bool CanUndo => UndoCount > 0;
    public bool CanRedo => RedoCount > 0;

    public bool IsNavRailCollapsed
    {
        get => _isNavRailCollapsed;
        set
        {
            if (SetField(ref _isNavRailCollapsed, value))
            {
                OnPropertyChanged(nameof(IsNavRailExpanded));
                OnPropertyChanged(nameof(NavRailToggleTooltip));
            }
        }
    }

    public bool IsNavRailExpanded => !IsNavRailCollapsed;
    public string NavRailToggleTooltip => IsNavRailCollapsed ? "Show workspace sidebar" : "Hide workspace sidebar";

    public bool IsLiveConnected => LiveBridge.IsConnected;
    public bool IsLiveConfigured => LiveBridge.HasConfiguredEndpoints;
    public string LiveConnectionLabel => LiveBridge.IsConnected
        ? "Live Connected"
        : LiveBridge.HasConfiguredEndpoints
            ? "Live Ready"
            : "Offline";
    public string LiveConnectionTooltip => $"LECE: {LiveBridge.ClientStatus}\nCore RPC: {LiveBridge.ServerStatus}";
    public string PrimarySaveLabel => LiveBridge.IsConnected || LiveBridge.HasConfiguredEndpoints ? "Save & Reload" : "Save";

    public DataTableEditorViewModel DataTableEditor { get; }
    public GraphViewModel GraphEditor { get; }
    public StructuredAssetInspectorViewModel StructuredInspector { get; }
    public LiveBridgeViewModel LiveBridge { get; }
    public bool CanRestartClient => LiveBridge.CanRestartClient;
    public ICommand RestartClientCommand { get; }
    public bool CanRestartServer => LiveBridge.CanRestartServer;
    public ICommand RestartServerCommand { get; }
    public bool CanResetActiveToDefault
    {
        get
        {
            if (ActiveSection == EditorWorkspaceSection.GraphsLayouts)
            {
                return GraphEditor.CanResetToDefault;
            }

            string? path = GetActiveResettableVirtualPath();
            return !string.IsNullOrWhiteSpace(path) && _assets.Revisions.CanResetToStock(path);
        }
    }

    public ICommand ResetActiveToDefaultCommand { get; }
    public ICommand ValidateWorkspaceCommand { get; }
    public ICommand RevertBrokenFilesCommand { get; }

    public ObservableCollection<PreflightIssue> PreflightIssues { get; } = [];
    public bool HasPreflightErrors => PreflightIssues.Any(static i => string.Equals(i.Severity, "error", StringComparison.OrdinalIgnoreCase));

    public string PreflightBannerText
    {
        get => _preflightBannerText;
        private set => SetField(ref _preflightBannerText, value);
    }

    public PreflightReport RunWorkspacePreflight()
    {
        PreflightReport report = _assets.Preflight.ValidateWorkspace(_serverDbPath);
        PreflightIssues.Clear();
        foreach (PreflightIssue issue in report.Issues)
        {
            PreflightIssues.Add(issue);
        }

        IReadOnlyList<PreflightIssue> errors = report.Errors;
        if (errors.Count > 0)
        {
            string brokenList = string.Join(", ", report.BrokenVirtualPaths.Take(3));
            if (report.BrokenVirtualPaths.Count > 3)
            {
                brokenList += $" (+{report.BrokenVirtualPaths.Count - 3} more)";
            }

            PreflightBannerText =
                $"Preflight failed ({errors.Count} error(s) in {brokenList}): {errors[0].Message}";
            StatusMessage = PreflightBannerText;
        }
        else
        {
            PreflightBannerText = string.Empty;
            StatusMessage = $"Preflight OK: {report.FilesScanned} workspace override(s) validated cleanly.";
        }

        OnPropertyChanged(nameof(HasPreflightErrors));
        _revertBrokenFilesCommand.RaiseCanExecuteChanged();
        return report;
    }

    public void RevertBrokenFiles()
    {
        if (!AllowWrites)
        {
            StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to revert broken files.";
            return;
        }

        IReadOnlyList<string> brokenPaths = PreflightIssues
            .Where(static i => string.Equals(i.Severity, "error", StringComparison.OrdinalIgnoreCase))
            .Select(static i => i.VirtualPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (brokenPaths.Count == 0)
        {
            StatusMessage = "No broken workspace overrides to revert.";
            return;
        }

        IReadOnlyList<string> reverted = _assets.Preflight.RevertBrokenOverrides(brokenPaths, _assets.Revisions);
        RefreshAssets();
        RefreshGraphAssets();
        RefreshTransactionState();
        PreflightReport after = RunWorkspacePreflight();
        StatusMessage = reverted.Count > 0
            ? $"Reverted {reverted.Count} broken file(s) ({string.Join(", ", reverted)}) with History snapshots. {(after.Ok ? "Workspace is now clean." : $"{after.Errors.Count} issue(s) remain.")}"
            : "No workspace override files could be reverted.";
    }

    public ObservableCollection<WorkspaceTabItem> OpenTabs { get; } = [];

    public WorkspaceTabItem? ActiveTab
    {
        get => _activeTab;
        set => SelectTab(value);
    }

    public void SelectTab(WorkspaceTabItem? tab)
    {
        bool changed = !ReferenceEquals(_activeTab, tab);
        _activeTab = tab;
        if (changed)
        {
            OnPropertyChanged(nameof(ActiveTab));
        }

        foreach (WorkspaceTabItem open in OpenTabs)
        {
            open.IsActive = ReferenceEquals(open, tab);
        }

        if (tab is not null)
        {
            ActivateTabContent(tab);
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
                OnPropertyChanged(nameof(IsAssetDocumentSelected));
                OnPropertyChanged(nameof(IsDataSqliteSelected));
                OnPropertyChanged(nameof(IsGraphsLayoutsSelected));
                OnPropertyChanged(nameof(IsPassiveTreesNavSelected));
                OnPropertyChanged(nameof(IsInteractiveGraphNavSelected));
                OnPropertyChanged(nameof(IsObjectsGealSelected));
                OnPropertyChanged(nameof(IsShaderEnvSelected));
                OnPropertyChanged(nameof(IsItemsUniquesSelected));
                OnPropertyChanged(nameof(IsChangesSnapshotsSelected));
                OnPropertyChanged(nameof(IsSandboxRecipesSelected));
                OnPropertyChanged(nameof(IsModToolsSelected));
                OnPropertyChanged(nameof(IsUndoDiffSelected));
                OnPropertyChanged(nameof(IsLiveConsoleSelected));
                OnPropertyChanged(nameof(IsLiveInspectorSelected));
                OnPropertyChanged(nameof(IsMcpStatusSelected));
                NotifyCanResetActiveChanged();

                if (value == EditorWorkspaceSection.ChangesSnapshots)
                {
                    ChangesSummary.Refresh();
                }
                else if (value == EditorWorkspaceSection.ItemsUniques)
                {
                    ItemCardEditor.EnsureLoaded();
                }
                else if (value == EditorWorkspaceSection.SandboxRecipes)
                {
                    SandboxRecipes.EnsureInitialized();
                }
                else if (value == EditorWorkspaceSection.LiveConsole)
                {
                    LiveConsole.RefreshReloadImpact();
                }
            }
        }
    }

    public string ActiveSectionTitle => ActiveSection switch
    {
        EditorWorkspaceSection.AssetsVfs => "Assets & VFS Browser",
        EditorWorkspaceSection.AssetDocument => string.IsNullOrWhiteSpace(DocumentVirtualPath)
            ? "Asset Document"
            : Path.GetFileName(DocumentVirtualPath),
        EditorWorkspaceSection.DataSqlite => "Data / SQLite Tables",
        EditorWorkspaceSection.GraphsLayouts => IsPassiveTreesNavSelected
            ? "Passive & Atlas Trees (.psg)"
            : "Interactive Graph Editor (.psg, .mat, .fxgraph, .dgr, .tgr)",
        EditorWorkspaceSection.ObjectsGeal => "Objects & GEAL (.ao, .ot, .it, .geal)",
        EditorWorkspaceSection.ShaderEnv => "Shaders, Materials & Env (.mat, .fxgraph, .env)",
        EditorWorkspaceSection.ItemsUniques => "Items, Uniques & Passives — Visual Card Editor",
        EditorWorkspaceSection.ChangesSnapshots => "What Changed? & Named Snapshots",
        EditorWorkspaceSection.SandboxRecipes => "One-Click Sandbox Recipes",
        EditorWorkspaceSection.ModTools => "Mod Tools — Packager, Conflicts & Find Usages",
        EditorWorkspaceSection.UndoDiff => "Undo / Redo & Unified Diff",
        EditorWorkspaceSection.LiveConsole => "Live Sandbox & Telemetry Console",
        EditorWorkspaceSection.LiveInspector => "Live Client / Server Inspector",
        EditorWorkspaceSection.McpStatus => "MCP Agent & External Tools Status",
        _ => "LocalExile Editor",
    };

    public bool IsAssetsVfsSelected => ActiveSection == EditorWorkspaceSection.AssetsVfs;
    public bool IsAssetDocumentSelected => ActiveSection == EditorWorkspaceSection.AssetDocument;
    public bool IsDataSqliteSelected => ActiveSection == EditorWorkspaceSection.DataSqlite;
    public bool IsGraphsLayoutsSelected => ActiveSection == EditorWorkspaceSection.GraphsLayouts;
    public bool IsPassiveTreesNavSelected => IsGraphsLayoutsSelected && GraphEditor.IsFilterPsg;
    public bool IsInteractiveGraphNavSelected => IsGraphsLayoutsSelected && !GraphEditor.IsFilterPsg;
    public bool IsObjectsGealSelected => ActiveSection == EditorWorkspaceSection.ObjectsGeal;
    public bool IsShaderEnvSelected => ActiveSection == EditorWorkspaceSection.ShaderEnv;
    public bool IsItemsUniquesSelected => ActiveSection == EditorWorkspaceSection.ItemsUniques;
    public bool IsChangesSnapshotsSelected => ActiveSection == EditorWorkspaceSection.ChangesSnapshots;
    public bool IsSandboxRecipesSelected => ActiveSection == EditorWorkspaceSection.SandboxRecipes;
    public bool IsModToolsSelected => ActiveSection == EditorWorkspaceSection.ModTools;
    public bool IsUndoDiffSelected => ActiveSection == EditorWorkspaceSection.UndoDiff;
    public bool IsLiveConsoleSelected => ActiveSection == EditorWorkspaceSection.LiveConsole;
    public bool IsLiveInspectorSelected => ActiveSection == EditorWorkspaceSection.LiveInspector;
    public bool IsMcpStatusSelected => ActiveSection == EditorWorkspaceSection.McpStatus;

    public ItemCardEditorViewModel ItemCardEditor { get; }
    public ChangesSummaryViewModel ChangesSummary { get; }
    public SandboxRecipesViewModel SandboxRecipes { get; }
    public ModPackagerViewModel ModPackager { get; }
    public LiveConsoleViewModel LiveConsole { get; }
    public CommandPaletteViewModel CommandPalette { get; }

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
                NotifyCanResetActiveChanged();
            }
        }
    }

    public string AssetPreviewText
    {
        get => _assetPreviewText;
        set => SetField(ref _assetPreviewText, value);
    }

    public string PreviewMetadataText
    {
        get => _previewMetadataText;
        private set => SetField(ref _previewMetadataText, value);
    }

    public Bitmap? PreviewBitmap
    {
        get => _previewBitmap;
        private set
        {
            if (!ReferenceEquals(_previewBitmap, value))
            {
                Bitmap? old = _previewBitmap;
                _previewBitmap = value;
                OnPropertyChanged();
                old?.Dispose();
            }
        }
    }

    public bool IsImagePreviewVisible
    {
        get => _isImagePreviewVisible;
        private set => SetField(ref _isImagePreviewVisible, value);
    }

    public bool IsTextPreviewVisible
    {
        get => _isTextPreviewVisible;
        private set => SetField(ref _isTextPreviewVisible, value);
    }

    public bool IsTextPreviewReadOnly
    {
        get => _isTextPreviewReadOnly;
        private set => SetField(ref _isTextPreviewReadOnly, value);
    }

    public bool IsDatPreviewVisible
    {
        get => _isDatPreviewVisible;
        private set => SetField(ref _isDatPreviewVisible, value);
    }

    public bool CanOpenInGraphEditor
    {
        get => _canOpenInGraphEditor;
        private set => SetField(ref _canOpenInGraphEditor, value);
    }

    public bool CanStageTextEdit
    {
        get => _canStageTextEdit;
        private set => SetField(ref _canStageTextEdit, value);
    }

    public string ValidationSummary
    {
        get => _validationSummary;
        private set => SetField(ref _validationSummary, value);
    }

    public string DocumentVirtualPath
    {
        get => _documentVirtualPath;
        private set
        {
            if (SetField(ref _documentVirtualPath, value))
            {
                OnPropertyChanged(nameof(ActiveSectionTitle));
                NotifyCanResetActiveChanged();
            }
        }
    }

    public string DocumentMetadataText
    {
        get => _documentMetadataText;
        private set => SetField(ref _documentMetadataText, value);
    }

    public string DocumentValidationSummary
    {
        get => _documentValidationSummary;
        private set => SetField(ref _documentValidationSummary, value);
    }

    public string DocumentText
    {
        get => _documentText;
        set
        {
            if (SetField(ref _documentText, value))
            {
                OnPropertyChanged(nameof(DocumentLineNumberedText));
                if (CanStageDocumentTextEdit && !string.IsNullOrWhiteSpace(DocumentVirtualPath))
                {
                    SyncOpenTabDirtyStates();
                }
            }
        }
    }

    public bool CanOpenDocumentInGraphEditor
    {
        get => _canOpenDocumentInGraphEditor;
        private set => SetField(ref _canOpenDocumentInGraphEditor, value);
    }

    public bool ShowDocumentLineNumbers
    {
        get => _showDocumentLineNumbers;
        set
        {
            if (SetField(ref _showDocumentLineNumbers, value))
            {
                OnPropertyChanged(nameof(ShowRawDocumentTextBox));
                OnPropertyChanged(nameof(ShowLineNumberedDocumentTextBox));
                OnPropertyChanged(nameof(DocumentLineNumberedText));
            }
        }
    }

    public bool ShowRawDocumentTextBox => IsDocumentTextVisible && !ShowDocumentLineNumbers;
    public bool ShowLineNumberedDocumentTextBox => IsDocumentTextVisible && ShowDocumentLineNumbers;
    public string DocumentLineNumberedText => AssetPreviewMetadataService.FormatWithLineNumbers(DocumentText);

    public Bitmap? DocumentBitmap
    {
        get => _documentBitmap;
        private set
        {
            if (!ReferenceEquals(_documentBitmap, value))
            {
                Bitmap? old = _documentBitmap;
                _documentBitmap = value;
                OnPropertyChanged();
                old?.Dispose();
            }
        }
    }

    public bool IsDocumentImageVisible
    {
        get => _isDocumentImageVisible;
        private set => SetField(ref _isDocumentImageVisible, value);
    }

    public bool IsDocumentTextVisible
    {
        get => _isDocumentTextVisible;
        private set
        {
            if (SetField(ref _isDocumentTextVisible, value))
            {
                OnPropertyChanged(nameof(ShowRawDocumentTextBox));
                OnPropertyChanged(nameof(ShowLineNumberedDocumentTextBox));
            }
        }
    }

    public bool IsDocumentTextReadOnly
    {
        get => _isDocumentTextReadOnly;
        private set => SetField(ref _isDocumentTextReadOnly, value);
    }

    public bool CanStageDocumentTextEdit
    {
        get => _canStageDocumentTextEdit;
        private set => SetField(ref _canStageDocumentTextEdit, value);
    }

    public double DocumentImageZoom
    {
        get => _documentImageZoom;
        private set
        {
            double clamped = Math.Clamp(value, 0.1, 8.0);
            if (SetField(ref _documentImageZoom, clamped))
            {
                OnPropertyChanged(nameof(DocumentImageZoomLabel));
                OnPropertyChanged(nameof(DocumentImageDisplayWidth));
                OnPropertyChanged(nameof(DocumentImageDisplayHeight));
            }
        }
    }

    public bool IsDocumentImageFit
    {
        get => _isDocumentImageFit;
        private set
        {
            if (SetField(ref _isDocumentImageFit, value))
            {
                OnPropertyChanged(nameof(IsDocumentImageZoomed));
                OnPropertyChanged(nameof(DocumentImageZoomLabel));
            }
        }
    }

    public bool IsDocumentImageZoomed => !IsDocumentImageFit;

    public string DocumentImageZoomLabel => IsDocumentImageFit
        ? "Fit"
        : $"{Math.Round(DocumentImageZoom * 100)}%";

    public double DocumentImageDisplayWidth => _documentImagePixelWidth > 0
        ? Math.Max(1.0, _documentImagePixelWidth * DocumentImageZoom)
        : double.NaN;

    public double DocumentImageDisplayHeight => _documentImagePixelHeight > 0
        ? Math.Max(1.0, _documentImagePixelHeight * DocumentImageZoom)
        : double.NaN;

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
                NotifyCanResetActiveChanged();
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
    public ICommand OpenPassiveTreesCommand { get; }
    public ICommand OpenSelectedInGraphEditorCommand { get; }
    public ICommand OpenDocumentInGraphEditorCommand { get; }
    public ICommand ToggleDocumentLineNumbersCommand { get; }
    public ICommand OpenAssetTabCommand { get; }
    public ICommand CloseTabCommand { get; }
    public ICommand SelectTabCommand { get; }
    public ICommand ValidateDocumentCommand { get; }
    public ICommand RevealDocumentInVfsCommand { get; }
    public ICommand StageDocumentEditCommand { get; }
    public ICommand DocumentZoomFitCommand { get; }
    public ICommand DocumentZoomActualCommand { get; }
    public ICommand DocumentZoomInCommand { get; }
    public ICommand DocumentZoomOutCommand { get; }
    public ICommand RefreshAssetsCommand { get; }
    public ICommand ValidateSelectedAssetCommand { get; }
    public ICommand StageAssetEditCommand { get; }
    public ICommand OpenSelectedInDataTablesCommand { get; }
    public ICommand InspectSelectedShaderEnvCommand { get; }
    public ICommand PatchSelectedEnvCommand { get; }
    public ICommand RefreshDiffCommand { get; }
    public ICommand UndoCommand { get; }
    public ICommand RedoCommand { get; }
    public ICommand CommitStagedCommand { get; }
    private readonly RelayCommand _confirmSaveAndCloseTabCommand;
    private readonly RelayCommand _confirmDiscardAndCloseTabCommand;
    private readonly RelayCommand _cancelCloseTabCommand;
    private WorkspaceTabItem? _pendingCloseTab;

    public WorkspaceTabItem? PendingCloseTab
    {
        get => _pendingCloseTab;
        private set
        {
            if (SetField(ref _pendingCloseTab, value))
            {
                OnPropertyChanged(nameof(HasPendingCloseTab));
                _confirmSaveAndCloseTabCommand.RaiseCanExecuteChanged();
                _confirmDiscardAndCloseTabCommand.RaiseCanExecuteChanged();
                _cancelCloseTabCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasPendingCloseTab => _pendingCloseTab is not null;
    public ICommand ConfirmSaveAndCloseTabCommand { get; }
    public ICommand ConfirmDiscardAndCloseTabCommand { get; }
    public ICommand CancelCloseTabCommand { get; }

    public ICommand SaveActiveViewCommand { get; }
    public ICommand PrimarySaveCommand { get; }
    public ICommand CloseActiveTabCommand { get; }
    public ICommand ToggleNavRailCommand { get; }
    public ICommand SaveAndHotReloadActiveViewCommand { get; }
    public ICommand DiscardStagedCommand { get; }
    public ICommand RefreshExternalToolsCommand { get; }
    public ICommand OpenCommandPaletteCommand { get; }
    public ICommand OpenChangesSummaryCommand { get; }
    public ICommand OpenSandboxRecipesCommand { get; }
    public ICommand OpenItemCardEditorCommand { get; }

    public WorkspaceTabItem OpenAssetTab(string virtualPath)
    {
        string canonical = _assets.Workspace.NormalizeVirtualPath(virtualPath);
        WorkspaceTabItem? existing = OpenTabs.FirstOrDefault(
            t => string.Equals(t.VirtualPath, canonical, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            SelectTab(existing);
            return existing;
        }

        string ext = Path.GetExtension(canonical).ToLowerInvariant();
        WorkspaceTabKind kind = ext switch
        {
            ".db" or ".sqlite" or ".sqlite3" or ".datc64" or ".datcl64" or ".dat64" or ".dat" => WorkspaceTabKind.DataTable,
            ".psg" or ".dgr" or ".tgr" or ".fxgraph" or ".mat" => WorkspaceTabKind.Graph,
            ".ui" or ".env" or ".ot" or ".otc" or ".ao" or ".aoc" or ".it" or ".itc" or ".geal" or ".ffx" => WorkspaceTabKind.StructuredInspector,
            _ => WorkspaceTabKind.AssetDocument,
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
        SelectTab(tab);
        StatusMessage = $"Opened tab '{tab.Title}' ({kind}).";
        return tab;
    }

    public void CloseTab(WorkspaceTabItem tab, bool force = false)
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

        SyncOpenTabDirtyStates();
        if (!force && tab.IsDirty)
        {
            PendingCloseTab = tab;
            StatusMessage = $"Unsaved changes in '{tab.Title}'. Save, discard, or cancel before closing.";
            return;
        }

        if (ReferenceEquals(PendingCloseTab, tab))
        {
            PendingCloseTab = null;
        }

        OpenTabs.RemoveAt(idx);
        if (ReferenceEquals(ActiveTab, tab))
        {
            SelectTab(OpenTabs.Count > 0 ? OpenTabs[Math.Max(0, idx - 1)] : null);
        }
    }

    public void ConfirmSaveAndCloseTab()
    {
        if (PendingCloseTab is not { } tab)
        {
            return;
        }

        if (!ReferenceEquals(ActiveTab, tab))
        {
            SelectTab(tab);
        }

        SaveActiveView();
        PendingCloseTab = null;
        CloseTab(tab, force: true);
    }

    public void ConfirmDiscardAndCloseTab()
    {
        if (PendingCloseTab is not { } tab)
        {
            return;
        }

        PendingCloseTab = null;
        CloseTab(tab, force: true);
    }

    public void CancelCloseTab()
    {
        if (PendingCloseTab is null)
        {
            return;
        }

        PendingCloseTab = null;
        StatusMessage = "Close tab cancelled.";
    }

    private void ActivateTabContent(WorkspaceTabItem tab)
    {
        switch (tab.Kind)
        {
            case WorkspaceTabKind.DataTable:
                ActiveSection = EditorWorkspaceSection.DataSqlite;
                if (!string.IsNullOrEmpty(tab.VirtualPath))
                {
                    string ext = Path.GetExtension(tab.VirtualPath).ToLowerInvariant();
                    if (ext is ".db" or ".sqlite" or ".sqlite3")
                    {
                        DataTableEditor.SelectedDatabase = tab.VirtualPath;
                    }
                    else
                    {
                        DataTableEditor.LoadDatTable(tab.VirtualPath);
                    }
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

            case WorkspaceTabKind.AssetDocument:
                ActiveSection = EditorWorkspaceSection.AssetDocument;
                if (!string.IsNullOrEmpty(tab.VirtualPath))
                {
                    LoadAssetDocument(tab.VirtualPath);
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

            case WorkspaceTabKind.ItemCardEditor:
                ActiveSection = EditorWorkspaceSection.ItemsUniques;
                break;

            case WorkspaceTabKind.ChangesSnapshots:
                ActiveSection = EditorWorkspaceSection.ChangesSnapshots;
                ChangesSummary.Refresh();
                break;

            case WorkspaceTabKind.SandboxRecipes:
                ActiveSection = EditorWorkspaceSection.SandboxRecipes;
                SandboxRecipes.EnsureInitialized();
                break;

            case WorkspaceTabKind.ModTools:
                ActiveSection = EditorWorkspaceSection.ModTools;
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
        foreach (WorkspaceFileEntry entry in _assets.Workspace.ListFilesByExtensions(SqliteExtensions, limit: 200, includeStock: false))
        {
            SqliteDatabases.Add(entry.VirtualPath);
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
        LiveConsole?.RefreshReloadImpact();
        OnPropertyChanged(nameof(StagedCount));
        OnPropertyChanged(nameof(HasStagedChanges));
        OnPropertyChanged(nameof(HasUndoOrRedo));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        SyncOpenTabDirtyStates();
        NotifyCanResetActiveChanged();
    }

    private void SyncOpenTabDirtyStates()
    {
        var stagedPaths = new HashSet<string>(_assets.TransactionLog.GetStagedPaths(), StringComparer.OrdinalIgnoreCase);
        bool activeDocDirty = CanStageDocumentTextEdit
            && !string.IsNullOrWhiteSpace(DocumentVirtualPath)
            && !string.Equals(_documentText, _loadedDocumentText, StringComparison.Ordinal);
        bool dataTableHasStagedSql = !string.IsNullOrWhiteSpace(DataTableEditor.StagedSqlText)
            && !string.IsNullOrWhiteSpace(DataTableEditor.SelectedDatabase);
        bool inspectorHasPendingEdit = StructuredInspector.SelectedAsset is not null
            && !string.IsNullOrWhiteSpace(StructuredInspector.EditKeyInput)
            && StructuredInspector.SelectedField is not null
            && !string.Equals(StructuredInspector.EditValueInput, StructuredInspector.SelectedField.Value, StringComparison.Ordinal);

        foreach (WorkspaceTabItem tab in OpenTabs)
        {
            bool hasPath = !string.IsNullOrWhiteSpace(tab.VirtualPath);
            bool isStaged = hasPath && stagedPaths.Contains(tab.VirtualPath!);
            bool isDocEdit = tab.Kind == WorkspaceTabKind.AssetDocument
                && activeDocDirty
                && hasPath
                && string.Equals(tab.VirtualPath, DocumentVirtualPath, StringComparison.OrdinalIgnoreCase);
            bool isDataEdit = tab.Kind == WorkspaceTabKind.DataTable
                && dataTableHasStagedSql
                && hasPath
                && string.Equals(tab.VirtualPath, DataTableEditor.SelectedDatabase, StringComparison.OrdinalIgnoreCase);
            bool isInspectorEdit = inspectorHasPendingEdit
                && hasPath
                && string.Equals(tab.VirtualPath, StructuredInspector.SelectedAsset!.VirtualPath, StringComparison.OrdinalIgnoreCase);
            bool isGraphEdit = tab.Kind == WorkspaceTabKind.Graph
                && hasPath
                && GraphEditor.SelectedGraphAsset is not null
                && string.Equals(tab.VirtualPath, GraphEditor.SelectedGraphAsset.VirtualPath, StringComparison.OrdinalIgnoreCase)
                && stagedPaths.Contains(GraphEditor.SelectedGraphAsset.VirtualPath);
            tab.IsDirty = isStaged || isDocEdit || isDataEdit || isInspectorEdit || isGraphEdit;
        }
    }

    private string? GetActiveResettableVirtualPath() => ActiveSection switch
    {
        EditorWorkspaceSection.GraphsLayouts => GraphEditor.SelectedGraphAsset?.VirtualPath,
        EditorWorkspaceSection.AssetDocument => string.IsNullOrWhiteSpace(DocumentVirtualPath) ? null : DocumentVirtualPath,
        EditorWorkspaceSection.AssetsVfs => SelectedAsset?.VirtualPath,
        EditorWorkspaceSection.ObjectsGeal => StructuredInspector.SelectedAsset?.VirtualPath,
        EditorWorkspaceSection.ShaderEnv => SelectedShaderEnvAsset?.VirtualPath,
        _ => null,
    };

    private void NotifyCanResetActiveChanged()
    {
        OnPropertyChanged(nameof(CanResetActiveToDefault));
        _resetActiveToDefaultCommand?.RaiseCanExecuteChanged();
    }

    public void ResetActiveToDefault()
    {
        if (ActiveSection == EditorWorkspaceSection.GraphsLayouts)
        {
            GraphEditor.ResetToDefault();
            StatusMessage = GraphEditor.StatusMessage;
            NotifyCanResetActiveChanged();
            return;
        }

        string? path = GetActiveResettableVirtualPath();
        if (string.IsNullOrWhiteSpace(path))
        {
            StatusMessage = "No active asset selected to reset to stock default.";
            return;
        }

        if (!AllowWrites)
        {
            StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to reset to stock default.";
            return;
        }

        try
        {
            ResetToStockResult res = _assets.Revisions.ResetToStockDefault(path);
            if (!res.ResetPerformed)
            {
                StatusMessage = res.Message;
                NotifyCanResetActiveChanged();
                return;
            }

            switch (ActiveSection)
            {
                case EditorWorkspaceSection.AssetDocument:
                    LoadAssetDocument(path);
                    break;

                case EditorWorkspaceSection.AssetsVfs:
                {
                    RefreshAssets();
                    WorkspaceFileEntry? match = AssetEntries.FirstOrDefault(
                        a => string.Equals(a.VirtualPath, path, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                    {
                        SelectedAsset = match;
                    }
                    else
                    {
                        LoadSelectedAssetPreview();
                    }
                    break;
                }

                case EditorWorkspaceSection.ObjectsGeal:
                    StructuredInspector.RefreshAssets();
                    StructuredInspector.LoadAssetByPath(path);
                    break;

                case EditorWorkspaceSection.ShaderEnv:
                    RefreshShaderEnvAssets();
                    WorkspaceFileEntry? envMatch = ShaderEnvAssets.FirstOrDefault(
                        a => string.Equals(a.VirtualPath, path, StringComparison.OrdinalIgnoreCase));
                    if (envMatch is not null)
                    {
                        SelectedShaderEnvAsset = envMatch;
                    }
                    else
                    {
                        InspectSelectedShaderEnv();
                    }
                    break;
            }

            RefreshTransactionState();
            bool isPsg = path.EndsWith(".psg", StringComparison.OrdinalIgnoreCase);
            StatusMessage = isPsg
                ? $"{res.Message} Restart client if PoE is running to reload stock .psg."
                : res.Message;
            NotifyCanResetActiveChanged();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Reset to default error: {ex.Message}";
        }
    }

    private bool _isBatchActive;
    private int _batchStartUndoCount;
    private string? _batchDescription;

    public bool IsBatchActive { get => _isBatchActive; private set => SetField(ref _isBatchActive, value); }
    public string? BatchDescription { get => _batchDescription; private set => SetField(ref _batchDescription, value); }

    /// <summary>Starts a GUI batch edit scope so subsequent file edits commit/undo as one atomic transaction.</summary>
    public void BeginBatch(string description = "Batch edit")
    {
        if (IsBatchActive)
        {
            return;
        }

        _batchStartUndoCount = _assets.Session.Transactions.UndoCount;
        BatchDescription = string.IsNullOrWhiteSpace(description) ? "Batch edit" : description.Trim();
        IsBatchActive = true;
        StatusMessage = $"Batch started: {BatchDescription}.";
    }

    /// <summary>Collapses all transactions recorded since <see cref="BeginBatch"/> into a single atomic undoable transaction.</summary>
    public TransactionRecord? CommitBatch(string? description = null)
    {
        if (!IsBatchActive)
        {
            return null;
        }

        string effectiveDesc = !string.IsNullOrWhiteSpace(description)
            ? description.Trim()
            : BatchDescription ?? "Batch edit";
        int startCount = _batchStartUndoCount;
        IsBatchActive = false;
        BatchDescription = null;

        int squashedCount = _assets.Session.Transactions.UndoCount - startCount;
        if (squashedCount <= 0)
        {
            RefreshTransactionState();
            StatusMessage = $"Batch '{effectiveDesc}' closed with no changes.";
            return null;
        }

        var diff = new SemanticDiff($"Batch '{effectiveDesc}' ({squashedCount} edit(s)).", []);
        TransactionRecord? atomic = _assets.Session.SquashSince(startCount, effectiveDesc, diff);
        RefreshTransactionState();
        StatusMessage = atomic is not null
            ? $"Committed batch '{effectiveDesc}' as {atomic.Id} ({atomic.Changes.Count} file(s))."
            : $"Committed batch '{effectiveDesc}'.";
        return atomic;
    }

    /// <summary>Rolls back all transactions recorded since <see cref="BeginBatch"/>.</summary>
    public void CancelBatch()
    {
        if (!IsBatchActive)
        {
            return;
        }

        int startCount = _batchStartUndoCount;
        string desc = BatchDescription ?? "Batch edit";
        IsBatchActive = false;
        BatchDescription = null;

        _assets.Session.Transactions.RollbackSince(_assets.Workspace, startCount);
        RefreshTransactionState();
        RefreshActiveViewAfterUndoRedo();
        StatusMessage = $"Rolled back batch '{desc}'.";
    }

    public void ExecuteUndo()
    {
        try
        {
            AssetOperationResult<UndoRedoResult> res = _assets.Undo();
            RefreshTransactionState();
            if (res.Ok && res.Data is not null)
            {
                ResyncServerDbAfterUndoRedo(res.Data, isUndo: true);
                RefreshActiveViewAfterUndoRedo();
                StatusMessage = $"Undid {res.Data.TransactionId} ({res.Data.Description}).";
                if (ActiveSection == EditorWorkspaceSection.GraphsLayouts || GraphEditor.SelectedGraphAsset is not null)
                {
                    GraphEditor.SetStatus(StatusMessage);
                }
            }
            else
            {
                StatusMessage = $"Undo failed: {res.ErrorMessage}";
            }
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
            if (res.Ok && res.Data is not null)
            {
                ResyncServerDbAfterUndoRedo(res.Data, isUndo: false);
                RefreshActiveViewAfterUndoRedo();
                StatusMessage = $"Redid {res.Data.TransactionId} ({res.Data.Description}).";
                if (ActiveSection == EditorWorkspaceSection.GraphsLayouts || GraphEditor.SelectedGraphAsset is not null)
                {
                    GraphEditor.SetStatus(StatusMessage);
                }
            }
            else
            {
                StatusMessage = $"Redo failed: {res.ErrorMessage}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Redo error: {ex.Message}";
        }
    }

    private void ResyncServerDbAfterUndoRedo(UndoRedoResult result, bool isUndo)
    {
        if (_serverPassiveSync is not { IsConfigured: true })
        {
            return;
        }

        const string recipePrefix = "recipe_custom_keystone:";
        if (result.Description.StartsWith(recipePrefix, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(result.Description[recipePrefix.Length..].Trim(), out int graphId)
            && graphId > 0)
        {
            _assets.Graph.InvalidatePassiveSkillMetadataCache();
            if (isUndo)
            {
                _serverPassiveSync.DeleteInsertedPassiveRowByGraphId(graphId);
            }
            else
            {
                PassiveSkillEffectInfo? info = _assets.Data.GetPassiveSkillEffect((uint)graphId);
                if (info is not null)
                {
                    _serverPassiveSync.SyncPassiveSkillEffect(info, allowInsert: true);
                }
            }
        }

        foreach (string path in result.RestoredPaths)
        {
            if (!path.EndsWith(".psg", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (_assets.Workspace.WorkspaceFileExists(path))
            {
                byte[] psgBytes = _assets.Workspace.ReadBytes(path, out _);
                var doc = LocalExile.Client.AssetPipeline.Graphs.PassiveSkillGraphCodec.Instance.Parse(psgBytes, path);
                _serverPassiveSync.SyncGraphToServerDb(path, doc, psgBytes, id => _assets.Data.GetPassiveSkillEffect(id));
            }
            else
            {
                _serverPassiveSync.RestoreStockGraph(path);
            }
        }
    }

    public void RefreshActiveViewAfterUndoRedo()
    {
        // Always reload any loaded graph or structured asset so undo/redo never leaves stale state
        // even when invoked while another section is active.
        if (GraphEditor.SelectedGraphAsset is not null)
        {
            GraphEditor.ReloadCurrentGraphPreservingView();
        }

        if (StructuredInspector.SelectedAsset is not null)
        {
            StructuredInspector.InspectSelected();
        }

        if (DataTableEditor.IsDatMode)
        {
            DataTableEditor.ReloadCurrentDatPage();
        }

        switch (ActiveSection)
        {
            case EditorWorkspaceSection.GraphsLayouts:
                break;

            case EditorWorkspaceSection.DataSqlite:
                if (!string.IsNullOrWhiteSpace(DataTableEditor.SelectedDatabase)
                    && !string.IsNullOrWhiteSpace(DataTableEditor.SqlQueryText))
                {
                    DataTableEditor.ExecuteSqlQuery();
                }
                else
                {
                    DataTableEditor.RefreshDatabases();
                }
                break;

            case EditorWorkspaceSection.AssetsVfs:
                LoadSelectedAssetPreview();
                break;

            case EditorWorkspaceSection.AssetDocument:
                if (!string.IsNullOrWhiteSpace(DocumentVirtualPath))
                {
                    LoadAssetDocument(DocumentVirtualPath);
                }
                break;

            case EditorWorkspaceSection.ObjectsGeal:
                break;

            case EditorWorkspaceSection.ShaderEnv:
                InspectSelectedShaderEnv();
                break;
        }
    }

    public void SaveActiveView()
    {
        switch (ActiveSection)
        {
            case EditorWorkspaceSection.ItemsUniques:
                ItemCardEditor.SaveSelectedEntity();
                StatusMessage = ItemCardEditor.StatusMessage;
                break;

            case EditorWorkspaceSection.GraphsLayouts:
                GraphEditor.SaveToWorkspace();
                StatusMessage = GraphEditor.StatusMessage;
                break;

            case EditorWorkspaceSection.AssetsVfs:
                if (CanStageTextEdit)
                {
                    StageSelectedAssetEdit();
                }
                else if (StagedCount > 0)
                {
                    ExecuteCommitStaged();
                }
                else
                {
                    StatusMessage = "Nothing to save in Workspace Explorer.";
                }
                break;

            case EditorWorkspaceSection.AssetDocument:
                if (CanStageDocumentTextEdit)
                {
                    StageDocumentEdit();
                }
                else if (StagedCount > 0)
                {
                    ExecuteCommitStaged();
                }
                else
                {
                    StatusMessage = "Nothing to save in Asset Document.";
                }
                break;

            case EditorWorkspaceSection.DataSqlite:
                if (!string.IsNullOrWhiteSpace(DataTableEditor.StagedSqlText))
                {
                    DataTableEditor.ExecuteStageSql(dryRun: false);
                    StatusMessage = DataTableEditor.StatusMessage;
                }
                else if (StagedCount > 0)
                {
                    ExecuteCommitStaged();
                }
                else
                {
                    StatusMessage = "No staged SQL to save in Data Tables.";
                }
                break;

            case EditorWorkspaceSection.ObjectsGeal:
                if (StagedCount > 0)
                {
                    ExecuteCommitStaged();
                }
                else if (!string.IsNullOrWhiteSpace(StructuredInspector.EditKeyInput))
                {
                    StructuredInspector.ApplyStructuredEdit();
                    StatusMessage = StructuredInspector.StatusMessage;
                }
                else
                {
                    StatusMessage = "No edits to save in Structured Asset Inspector.";
                }
                break;

            default:
                if (StagedCount > 0)
                {
                    ExecuteCommitStaged();
                }
                else
                {
                    StatusMessage = "No staged changes to save.";
                }
                break;
        }
    }

    public async Task SaveAndHotReloadActiveViewAsync(CancellationToken ct = default)
    {
        if (!_assets.Workspace.AllowWrites)
        {
            StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to save and hot-reload.";
            return;
        }

        // 1. Database / SQLite Tables path -> E-CORE-01 live SQL apply + world.db reload
        if (ActiveSection == EditorWorkspaceSection.DataSqlite)
        {
            string? dbPath = DataTableEditor.SelectedDatabase;
            string sql = DataTableEditor.StagedSqlText?.Trim() ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(dbPath) && !string.IsNullOrWhiteSpace(sql))
            {
                DataTableEditor.ExecuteStageSql(dryRun: false);
                if (DataTableEditor.StatusMessage.StartsWith("Stage SQL failed", StringComparison.OrdinalIgnoreCase)
                    || DataTableEditor.StatusMessage.StartsWith("SQL error", StringComparison.OrdinalIgnoreCase))
                {
                    StatusMessage = DataTableEditor.StatusMessage;
                    return;
                }

                HotReloadOutcome dbOutcome = await LiveBridge.ApplySqlAndHotReloadCoreAsync(dbPath, sql, ct).ConfigureAwait(false);
                StatusMessage = dbOutcome.Message;
                return;
            }

            if (StagedCount > 0)
            {
                ExecuteCommitStaged();
            }

            HotReloadOutcome reloadOutcome = await LiveBridge.TriggerCoreReloadAsync("/world/reload", "world.db", ct).ConfigureAwait(false);
            StatusMessage = reloadOutcome.Message;
            return;
        }

        // 2. Asset / Graph / Document / Structured / ShaderEnv path -> save to workspace/overlay + E-LECE-01 hot-reload
        var pathsToReload = new List<string>();
        void TrackPath(string? p)
        {
            if (string.IsNullOrWhiteSpace(p))
            {
                return;
            }

            string norm = p.Trim().Replace('\\', '/');
            if (!pathsToReload.Contains(norm, StringComparer.OrdinalIgnoreCase))
            {
                pathsToReload.Add(norm);
            }
        }

        switch (ActiveSection)
        {
            case EditorWorkspaceSection.GraphsLayouts:
                GraphEditor.SaveToWorkspace();
                if (GraphEditor.SelectedGraphAsset is not null)
                {
                    TrackPath(GraphEditor.SelectedGraphAsset.VirtualPath);
                }
                break;

            case EditorWorkspaceSection.AssetsVfs:
                if (CanStageTextEdit && SelectedAsset is not null)
                {
                    StageSelectedAssetEdit();
                    TrackPath(SelectedAsset.VirtualPath);
                }
                else if (SelectedAsset is not null && StagedCount == 0)
                {
                    TrackPath(SelectedAsset.VirtualPath);
                }
                break;

            case EditorWorkspaceSection.AssetDocument:
                if (CanStageDocumentTextEdit && !string.IsNullOrWhiteSpace(DocumentVirtualPath))
                {
                    StageDocumentEdit();
                    TrackPath(DocumentVirtualPath);
                }
                else if (!string.IsNullOrWhiteSpace(DocumentVirtualPath) && StagedCount == 0)
                {
                    TrackPath(DocumentVirtualPath);
                }
                break;

            case EditorWorkspaceSection.ObjectsGeal:
                if (!string.IsNullOrWhiteSpace(StructuredInspector.EditKeyInput))
                {
                    if (!StructuredInspector.TryApplyStructuredEdit())
                    {
                        StatusMessage = StructuredInspector.StatusMessage;
                        return;
                    }
                }

                if (StructuredInspector.SelectedAsset is not null)
                {
                    TrackPath(StructuredInspector.SelectedAsset.VirtualPath);
                }
                break;

            case EditorWorkspaceSection.ShaderEnv:
                if (!string.IsNullOrWhiteSpace(EnvPatchJsonPath) && SelectedShaderEnvAsset is not null)
                {
                    PatchSelectedEnv();
                }

                if (SelectedShaderEnvAsset is not null)
                {
                    TrackPath(SelectedShaderEnvAsset.VirtualPath);
                }
                break;
        }

        if (StagedCount > 0)
        {
            try
            {
                WorkspaceCommitResult commit = _assets.TransactionLog.CommitAll();
                RefreshTransactionState();
                foreach (string committedPath in commit.CommittedPaths)
                {
                    TrackPath(committedPath);
                }
            }
            catch (Exception ex)
            {
                StatusMessage = $"Commit error: {ex.Message}";
                return;
            }
        }

        if (pathsToReload.Count == 0)
        {
            StatusMessage = "Nothing selected or staged to save and hot-reload.";
            return;
        }

        int reloadedCount = 0;
        int caveatCount = 0;
        string lastMessage = string.Empty;

        foreach (string vp in pathsToReload)
        {
            if (!_assets.Workspace.TryReadBytes(vp, out byte[] bytes, out _))
            {
                lastMessage = $"Could not read '{vp}' from workspace for hot-reload.";
                continue;
            }

            HotReloadOutcome outcome = await LiveBridge.PushAndHotReloadAssetAsync(vp, bytes, ct).ConfigureAwait(false);
            lastMessage = outcome.Message;
            if (outcome.Ok)
            {
                reloadedCount++;
                if (outcome.RequiresRestartOrZoneReload)
                {
                    caveatCount++;
                }
            }
        }

        StatusMessage = pathsToReload.Count == 1
            ? lastMessage
            : reloadedCount == pathsToReload.Count
                ? caveatCount > 0
                    ? $"Saved & pushed {reloadedCount} file(s) to LECE ({caveatCount} require zone reload or client restart)."
                    : $"Saved & hot-reloaded {reloadedCount} file(s) live via LECE."
                : lastMessage;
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

    public void StageSelectedAssetEdit()
    {
        if (SelectedAsset is null)
        {
            StatusMessage = "No asset selected to stage.";
            return;
        }

        if (!AllowWrites)
        {
            StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to stage edits.";
            return;
        }

        if (!CanStageTextEdit)
        {
            StatusMessage = "Only text/structured files can be edited directly here.";
            return;
        }

        try
        {
            AssetOperationResult<AssetReadResult> res = _assets.PatchAsset(
                SelectedAsset.VirtualPath,
                new AssetPatchRequest(Text: AssetPreviewText));
            RefreshTransactionState();
            StatusMessage = res.Ok
                ? $"Saved/staged edit to '{SelectedAsset.VirtualPath}' ({res.TransactionId})."
                : $"Stage edit failed ({res.ErrorCode}): {res.ErrorMessage}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Stage edit error: {ex.Message}";
        }
    }

    public void OpenPassiveTrees()
    {
        ActiveSection = EditorWorkspaceSection.GraphsLayouts;
        GraphEditor.OpenPassiveTreesDefault();
        OnPropertyChanged(nameof(IsPassiveTreesNavSelected));
        OnPropertyChanged(nameof(IsInteractiveGraphNavSelected));
        OnPropertyChanged(nameof(ActiveSectionTitle));
        StatusMessage = $"Opened Passive & Atlas Trees ({GraphEditor.SelectedGraphAsset?.VirtualPath ?? "none"}).";
    }

    public void OpenSelectedInGraphEditor()
    {
        if (SelectedAsset is null || !GraphService.IsGraphExtension(SelectedAsset.Extension))
        {
            return;
        }

        string path = SelectedAsset.VirtualPath;
        ActiveSection = EditorWorkspaceSection.GraphsLayouts;
        if (string.Equals(SelectedAsset.Extension, ".psg", StringComparison.OrdinalIgnoreCase))
        {
            GraphEditor.ActiveExtensionFilter = ".psg";
        }
        else if (!GraphEditor.IsFilterAll && !string.Equals(GraphEditor.ActiveExtensionFilter, SelectedAsset.Extension, StringComparison.OrdinalIgnoreCase))
        {
            GraphEditor.ActiveExtensionFilter = "All";
        }

        GraphEditor.LoadGraphByPath(path);
        StatusMessage = $"Opened '{path}' in Interactive Graph Editor.";
    }

    public void OpenSelectedInDataTables()
    {
        if (SelectedAsset is null)
        {
            return;
        }

        ActiveSection = EditorWorkspaceSection.DataSqlite;
        string ext = Path.GetExtension(SelectedAsset.VirtualPath).ToLowerInvariant();
        if (ext is ".db" or ".sqlite" or ".sqlite3")
        {
            DataTableEditor.SelectedDatabase = SelectedAsset.VirtualPath;
            StatusMessage = $"Opened SQLite database '{SelectedAsset.VirtualPath}' in Data Tables.";
        }
        else if (ext is ".datc64" or ".datcl64" or ".dat64" or ".dat")
        {
            DataTableEditor.LoadDatTable(SelectedAsset.VirtualPath);
            StatusMessage = $"Opened DAT table '{SelectedAsset.VirtualPath}' in Data Tables.";
        }
        else
        {
            StatusMessage = $"Switched to Data Tables ('{SelectedAsset.VirtualPath}').";
        }
    }

    private void JumpToPassiveSkillsFromGraph(GraphNodeViewModel node)
    {
        ActiveSection = EditorWorkspaceSection.DataSqlite;
        DataTableEditor.LoadDatTable("data/passiveskills.datc64", filter: node.Id);
        if (DataTableEditor.FilteredRows.Count == 0 && !string.IsNullOrWhiteSpace(node.Label))
        {
            DataTableEditor.LoadDatTable("data/passiveskills.datc64", filter: node.Label);
        }

        StatusMessage = $"Jumped to PassiveSkills.datc64 for node #{node.Id} ({node.Label}).";
    }

    private void RefreshAfterM3WorkspaceMutation()
    {
        RefreshAssets();
        RefreshGraphAssets();
        RefreshTransactionState();
        LiveConsole.RefreshReloadImpact();
        CommandPalette.InvalidateIndex();
        if (ActiveSection == EditorWorkspaceSection.ChangesSnapshots)
        {
            ChangesSummary.Refresh();
        }
    }

    private void RegisterCommandPaletteActions()
    {
        CommandPalette.RegisterAction(
            "Validate Workspace",
            "Run preflight validation on all workspace overrides",
            () => _ = RunWorkspacePreflight(),
            keywords: "preflight check lint");
        CommandPalette.RegisterAction(
            "Create Snapshot",
            "Save a named snapshot of all current workspace overrides",
            () =>
            {
                ActiveSection = EditorWorkspaceSection.ChangesSnapshots;
                ChangesSummary.Refresh();
                StatusMessage = "Ready to create a named workspace snapshot.";
            },
            keywords: "backup checkpoint save state");
        CommandPalette.RegisterAction(
            "Open What Changed? & Snapshots",
            "Review plain-English diffs of modified files and manage snapshots",
            () =>
            {
                ActiveSection = EditorWorkspaceSection.ChangesSnapshots;
                ChangesSummary.Refresh();
            },
            keywords: "diff changes history revert");
        CommandPalette.RegisterAction(
            "Reset All to Stock",
            "Auto-snapshot current workspace and reset all overrides back to stock",
            () =>
            {
                ActiveSection = EditorWorkspaceSection.ChangesSnapshots;
                ChangesSummary.Refresh();
                ChangesSummary.RequestResetAllCommand.Execute(null);
            },
            keywords: "revert clear restore default");
        CommandPalette.RegisterAction(
            "Open Sandbox Recipes",
            "One-click templates: Create Custom Keystone, Buff a Passive, Swap Loading Screen",
            () =>
            {
                ActiveSection = EditorWorkspaceSection.SandboxRecipes;
                SandboxRecipes.EnsureInitialized();
            },
            keywords: "keystone buff passive loading screen template");
        CommandPalette.RegisterAction(
            "Scaffold New Asset / Mod",
            "Open Structured Asset Inspector to scaffold a new Unique, Base Item, Gem, Mod, Entity (.ot/.ao), or LECE mod",
            () =>
            {
                ActiveSection = EditorWorkspaceSection.ObjectsGeal;
                StatusMessage = "Ready to scaffold a new asset or mod overlay in Structured Inspector.";
            },
            keywords: "scaffold template new unique base item gem ot ao mod");
        CommandPalette.RegisterAction(
            "Open Items & Uniques Card Editor",
            "Visual card editor with Plain-English Stat Picker and Live PoE Tooltip Preview",
            () =>
            {
                ActiveSection = EditorWorkspaceSection.ItemsUniques;
                ItemCardEditor.EnsureLoaded();
            },
            keywords: "items uniques passives mods words tooltip");
        CommandPalette.RegisterAction(
            "Toggle In-Game Preview",
            "Switch Passive Tree Graph Editor between schematic and PoE In-Game Preview",
            () =>
            {
                OpenPassiveTrees();
                GraphEditor.ToggleInGamePreviewCommand.Execute(null);
            },
            keywords: "psg tree preview graph");
        CommandPalette.RegisterAction(
            "Restart Client",
            "Restart the isolated sandboxed PoE client and reconnect LECE",
            () =>
            {
                if (RestartClientCommand.CanExecute(null))
                {
                    RestartClientCommand.Execute(null);
                }
                else
                {
                    StatusMessage = "Client restart is not configured for this session.";
                }
            },
            keywords: "client poe launch reload");
        CommandPalette.RegisterAction(
            "Open Live Console",
            "Open the Live Sandbox & Telemetry Console (SSE log, GM commands, Apply & Test)",
            () =>
            {
                ActiveSection = EditorWorkspaceSection.LiveConsole;
                LiveConsole.RefreshReloadImpact();
            },
            keywords: "live console telemetry sandbox gm sse log");
        CommandPalette.RegisterAction(
            "Hot-Reload Overlays",
            "Trigger LECE overlay hot-reload and warn if .psg/.datc64/client.db require restart",
            () =>
            {
                ActiveSection = EditorWorkspaceSection.LiveConsole;
                LiveConsole.HotReloadOverlaysCommand.Execute(null);
            },
            keywords: "hot reload overlay lece refresh");
        CommandPalette.RegisterAction(
            "Apply & Test Changes",
            "Run workspace preflight, then hot-reload overlays or trigger required restart",
            () =>
            {
                ActiveSection = EditorWorkspaceSection.LiveConsole;
                LiveConsole.ApplyAndTestCommand.Execute(null);
            },
            keywords: "apply test preflight reload restart sandbox");
        CommandPalette.RegisterAction(
            "Reconnect Live Bridge",
            "Reconnect to LECE OverlayControlServer and GameServer.Gateway Core RPC",
            () =>
            {
                ActiveSection = EditorWorkspaceSection.LiveConsole;
                LiveConsole.ReconnectCommand.Execute(null);
            },
            keywords: "reconnect connect live bridge lece core rpc");
        CommandPalette.RegisterAction(
            "Restart Server",
            "Restart the isolated LocalExile Gateway server and wait for readiness",
            () =>
            {
                if (RestartServerCommand.CanExecute(null))
                {
                    RestartServerCommand.Execute(null);
                }
                else
                {
                    StatusMessage = "Server restart is not configured for this session.";
                }
            },
            keywords: "server gateway reload");
        CommandPalette.RegisterAction(
            "Export .datc64 Patch JSON",
            "Generate minimal LECE .datpatch.json from modified workspace .datc64 tables",
            () => ExportDatPatchFromChanges(null),
            keywords: "datc64 datpatch json export diff lece mod");
        CommandPalette.RegisterAction(
            "Open Mod Tools & Packager",
            "Package workspace into mod.json / .zip, check conflicts & drift, or find usages",
            () =>
            {
                ActiveSection = EditorWorkspaceSection.ModTools;
                ModPackager.ActiveSubTabIndex = 0;
            },
            keywords: "mod package zip mod.json publish export");
        CommandPalette.RegisterAction(
            "Find All Usages…",
            "Scan workspace and stock tables, PSG graphs, and text assets for references",
            () =>
            {
                ActiveSection = EditorWorkspaceSection.ModTools;
                ModPackager.ActiveSubTabIndex = 2;
            },
            keywords: "find usages references grep stat passive item");
        CommandPalette.RegisterAction(
            "Check Mod Conflicts & Stock Drift",
            "Compare workspace overrides against stock or another mod folder",
            () =>
            {
                ActiveSection = EditorWorkspaceSection.ModTools;
                ModPackager.ActiveSubTabIndex = 1;
                ModPackager.RunConflictCheck();
            },
            keywords: "conflict drift check compare mod overlap");
    }

    public void OpenFindUsagesFromAnywhere(string query)
    {
        ActiveSection = EditorWorkspaceSection.ModTools;
        ModPackager.OpenFindUsages(query);
        StatusMessage = $"Searching references for '{query}'…";
    }

    private void ExportDatPatchFromChanges(string? virtualPath)
    {
        ActiveSection = EditorWorkspaceSection.ModTools;
        ModPackager.ActiveSubTabIndex = 0;
        if (!string.IsNullOrWhiteSpace(virtualPath))
        {
            ModPackager.ExportSingleDatPatchJson(virtualPath);
        }
        else
        {
            ModPackager.ExportDatPatchJson();
        }

        StatusMessage = ModPackager.PackagerStatus;
    }

    public void NavigateToUsageHit(AssetUsageHit hit)
    {
        ArgumentNullException.ThrowIfNull(hit);
        switch (hit.NavigationKind)
        {
            case UsageNavigationKind.GraphNode:
            {
                string[] parts = hit.NavigationTarget.Split('|', 2);
                string psgPath = parts.Length > 0 && !string.IsNullOrWhiteSpace(parts[0]) ? parts[0] : hit.VirtualPath;
                string nodeId = parts.Length > 1 ? parts[1] : string.Empty;
                OpenPassiveTrees();
                GraphEditor.LoadGraphByPath(psgPath);
                if (!string.IsNullOrWhiteSpace(nodeId))
                {
                    GraphEditor.NodeSearchQuery = nodeId;
                    GraphEditor.SearchNodesCommand.Execute(null);
                }

                StatusMessage = $"Jumped to node #{nodeId} in '{psgPath}'.";
                break;
            }

            case UsageNavigationKind.DataTable:
                ActiveSection = EditorWorkspaceSection.DataSqlite;
                DataTableEditor.LoadDatTable(hit.VirtualPath, filter: hit.NavigationTarget);
                StatusMessage = $"Jumped to '{hit.Location}' in '{hit.VirtualPath}'.";
                break;

            default:
                OpenAssetTab(hit.VirtualPath);
                StatusMessage = $"Opened '{hit.VirtualPath}' ({hit.Location}).";
                break;
        }
    }

    public void OpenDocumentInGraphEditor()
    {
        if (string.IsNullOrWhiteSpace(DocumentVirtualPath) || !GraphService.IsGraphExtension(Path.GetExtension(DocumentVirtualPath)))
        {
            return;
        }

        ActiveSection = EditorWorkspaceSection.GraphsLayouts;
        GraphEditor.LoadGraphByPath(DocumentVirtualPath);
        StatusMessage = $"Opened '{DocumentVirtualPath}' in Graph Editor.";
    }

    private void OpenAssetFromPalette(string virtualPath)
    {
        OpenAssetTab(virtualPath);
        StatusMessage = $"Opened '{virtualPath}' from Command Palette.";
    }

    private void OpenPassiveFromPalette(uint graphId, string displayName)
    {
        ActiveSection = EditorWorkspaceSection.ItemsUniques;
        ItemCardEditor.FocusCategoryAndQuery("PassiveSkills", string.IsNullOrWhiteSpace(displayName) ? graphId.ToString() : displayName);
        StatusMessage = $"Opened Passive '{displayName}' (#{graphId}) in Visual Card Editor.";
    }

    private void OpenEntityInCardEditorFromPalette(string category, string query)
    {
        ActiveSection = EditorWorkspaceSection.ItemsUniques;
        ItemCardEditor.FocusCategoryAndQuery(category, query);
        StatusMessage = $"Opened '{query}' in {category} Card Editor.";
    }

    private void OpenMonsterInDataTableFromPalette(string tablePath, string filter)
    {
        ActiveSection = EditorWorkspaceSection.DataSqlite;
        DataTableEditor.LoadDatTable(tablePath, filter: filter);
        StatusMessage = $"Jumped to '{filter}' in {Path.GetFileName(tablePath)}.";
    }

    private static readonly HashSet<string> ImageDocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dds", ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif", ".ico", ".tga",
    };

    public void LoadAssetDocument(string virtualPath)
    {
        string canonical = _assets.Workspace.NormalizeVirtualPath(virtualPath);
        DocumentVirtualPath = canonical;
        DocumentValidationSummary = string.Empty;
        DocumentBitmap = null;
        _documentImagePixelWidth = 0;
        _documentImagePixelHeight = 0;
        IsDocumentImageFit = true;
        DocumentImageZoom = 1.0;
        IsDocumentImageVisible = false;
        IsDocumentTextVisible = true;
        IsDocumentTextReadOnly = true;
        CanStageDocumentTextEdit = false;
        CanOpenDocumentInGraphEditor = GraphService.IsGraphExtension(Path.GetExtension(canonical));
        DocumentMetadataText = string.Empty;

        try
        {
            AssetReadResult read = _assets.ReadAsset(canonical);
            string ext = Path.GetExtension(read.VirtualPath).ToLowerInvariant();

            if (ext is ".psg" or ".dgr" or ".tgr")
            {
                GraphAssetPreviewSummary? graphSummary = AssetPreviewMetadataService.TryBuildGraphPreviewSummary(_assets.Workspace, read.VirtualPath);
                if (graphSummary is not null)
                {
                    DocumentMetadataText = graphSummary.HeaderLine;
                    DocumentText = graphSummary.SummaryText;
                    ShowDocumentLineNumbers = false;
                    StatusMessage = $"Opened graph preview '{read.VirtualPath}' ({graphSummary.NodeCount} nodes, {graphSummary.EdgeCount} edges).";
                    return;
                }
            }

            if (ImageDocumentExtensions.Contains(ext) && !string.IsNullOrEmpty(read.Base64))
            {
                byte[] imgBytes = Convert.FromBase64String(read.Base64);
                bool decodedOk = TryDecodeImageAsset(
                    read.VirtualPath,
                    ext,
                    imgBytes,
                    read.Source,
                    out Bitmap? bitmap,
                    out int width,
                    out int height,
                    out string meta);
                DocumentMetadataText = meta;

                if (decodedOk && bitmap is not null)
                {
                    _documentImagePixelWidth = width;
                    _documentImagePixelHeight = height;
                    DocumentBitmap = bitmap;
                    OnPropertyChanged(nameof(DocumentImageDisplayWidth));
                    OnPropertyChanged(nameof(DocumentImageDisplayHeight));
                    IsDocumentImageVisible = true;
                    IsDocumentTextVisible = false;
                    StatusMessage = $"Opened image tab '{read.VirtualPath}' ({width}x{height}, {imgBytes.Length:N0} bytes).";
                    return;
                }

                DocumentText = $"{meta}\n\n{FormatHexDump(imgBytes, 1024)}";
                StatusMessage = $"Opened image metadata/hex for '{read.VirtualPath}' ({imgBytes.Length:N0} bytes).";
                return;
            }

            if (!read.IsBinary && read.Text is not null)
            {
                DocumentMetadataText = $"{read.VirtualPath}  •  {read.Format.ToUpperInvariant()}  •  {read.SizeBytes:N0} bytes  •  source={read.Source}" +
                                       (AllowWrites ? "  •  editable" : "  •  read-only");
                IsDocumentTextReadOnly = !AllowWrites;
                CanStageDocumentTextEdit = AllowWrites;
                _loadedDocumentText = read.Text;
                DocumentText = read.Text;
                SyncOpenTabDirtyStates();
            }
            else if (read.Parsed is not null)
            {
                DocumentMetadataText = $"Binary structured asset '{read.VirtualPath}' ({read.Format.ToUpperInvariant()}, {read.SizeBytes:N0} bytes, source={read.Source})";
                DocumentText = JsonSerializer.Serialize(read.Parsed, PrettyJson);
            }
            else if (!string.IsNullOrEmpty(read.Base64))
            {
                byte[] rawBytes = Convert.FromBase64String(read.Base64);
                string headerSummary = FormatBinaryMetadataSummary(read.VirtualPath, rawBytes);
                DocumentMetadataText = !string.IsNullOrEmpty(headerSummary)
                    ? $"{headerSummary}  •  {read.SizeBytes:N0} bytes  •  source={read.Source}"
                    : $"Binary asset '{read.VirtualPath}' ({read.Format.ToUpperInvariant()}, {read.SizeBytes:N0} bytes, source={read.Source})";
                var sb = new StringBuilder();
                sb.AppendLine($"Binary asset '{read.VirtualPath}' ({read.Format.ToUpperInvariant()}, {read.SizeBytes:N0} bytes, source={read.Source})");
                if (!string.IsNullOrEmpty(headerSummary))
                {
                    sb.AppendLine();
                    sb.AppendLine(headerSummary);
                }

                sb.AppendLine();
                sb.AppendLine("Hex / ASCII Dump (first 1024 bytes):");
                sb.Append(FormatHexDump(rawBytes, 1024));
                DocumentText = sb.ToString();
            }
            else
            {
                DocumentMetadataText = $"Binary asset '{read.VirtualPath}' ({read.Format.ToUpperInvariant()}, {read.SizeBytes:N0} bytes, source={read.Source})";
                DocumentText = DocumentMetadataText;
            }

            StatusMessage = $"Opened asset tab '{read.VirtualPath}' ({read.SizeBytes:N0} bytes).";
        }
        catch (Exception ex)
        {
            DocumentMetadataText = string.Empty;
            DocumentText = $"Failed to read '{canonical}': {ex.Message}";
            StatusMessage = DocumentText;
        }
    }

    public void ValidateDocumentAsset()
    {
        if (string.IsNullOrWhiteSpace(DocumentVirtualPath))
        {
            DocumentValidationSummary = "No asset document open.";
            return;
        }

        try
        {
            AssetValidateResult res = _assets.ValidateAsset(DocumentVirtualPath);
            DocumentValidationSummary = res.Valid
                ? $"VALID ({res.Format}) — 0 error(s), {res.Diagnostics.Count} diagnostic(s)."
                : $"INVALID ({res.Format}) — {res.Diagnostics.Count} diagnostic(s): {string.Join("; ", res.Diagnostics.Select(d => $"{d.Code}@{d.Location}: {d.Message}"))}";
            StatusMessage = DocumentValidationSummary;
        }
        catch (Exception ex)
        {
            DocumentValidationSummary = $"Validation error: {ex.Message}";
            StatusMessage = DocumentValidationSummary;
        }
    }

    public void StageDocumentEdit()
    {
        if (string.IsNullOrWhiteSpace(DocumentVirtualPath))
        {
            StatusMessage = "No asset document open to stage.";
            return;
        }

        if (!AllowWrites)
        {
            StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to stage edits.";
            return;
        }

        if (!CanStageDocumentTextEdit)
        {
            StatusMessage = "Only text/structured files can be edited directly here.";
            return;
        }

        try
        {
            AssetOperationResult<AssetReadResult> res = _assets.PatchAsset(
                DocumentVirtualPath,
                new AssetPatchRequest(Text: DocumentText));
            if (res.Ok)
            {
                _loadedDocumentText = DocumentText;
            }

            RefreshTransactionState();
            StatusMessage = res.Ok
                ? $"Saved/staged edit to '{DocumentVirtualPath}' ({res.TransactionId})."
                : $"Stage edit failed ({res.ErrorCode}): {res.ErrorMessage}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Stage edit error: {ex.Message}";
        }
    }

    public void RevealDocumentInVfs()
    {
        if (string.IsNullOrWhiteSpace(DocumentVirtualPath))
        {
            return;
        }

        string targetPath = DocumentVirtualPath;
        WorkspaceTabItem? explorerTab = OpenTabs.FirstOrDefault(
            t => string.Equals(t.Id, "section:AssetsVfs", StringComparison.Ordinal));
        if (explorerTab is not null)
        {
            SelectTab(explorerTab);
        }
        else
        {
            ActiveSection = EditorWorkspaceSection.AssetsVfs;
        }

        WorkspaceFileEntry? match = AssetEntries.FirstOrDefault(
            a => string.Equals(a.VirtualPath, targetPath, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            _extensionFilter = string.Empty;
            OnPropertyChanged(nameof(ExtensionFilter));
            _searchQuery = targetPath;
            OnPropertyChanged(nameof(SearchQuery));
            RefreshAssets();
            match = AssetEntries.FirstOrDefault(
                a => string.Equals(a.VirtualPath, targetPath, StringComparison.OrdinalIgnoreCase));
        }

        if (match is not null)
        {
            SelectedAsset = match;
            StatusMessage = $"Revealed '{targetPath}' in Workspace Explorer.";
        }
    }

    private void SetDocumentImageFit()
    {
        IsDocumentImageFit = true;
        DocumentImageZoom = 1.0;
    }

    private void SetDocumentImageZoom(double zoom)
    {
        IsDocumentImageFit = false;
        DocumentImageZoom = zoom;
    }

    private void StepDocumentImageZoom(double factor)
    {
        double baseZoom = IsDocumentImageFit ? 1.0 : DocumentImageZoom;
        IsDocumentImageFit = false;
        DocumentImageZoom = baseZoom * factor;
    }

    private void LoadSelectedAssetPreview()
    {
        ValidationSummary = string.Empty;
        PreviewBitmap = null;
        IsImagePreviewVisible = false;
        IsDatPreviewVisible = false;
        CanOpenInGraphEditor = SelectedAsset is not null && GraphService.IsGraphExtension(SelectedAsset.Extension);
        IsTextPreviewVisible = true;
        IsTextPreviewReadOnly = true;
        CanStageTextEdit = false;
        PreviewMetadataText = string.Empty;

        if (SelectedAsset is null)
        {
            AssetPreviewText = "Select an asset from the VFS browser to preview its content.";
            return;
        }

        try
        {
            AssetReadResult read = _assets.ReadAsset(SelectedAsset.VirtualPath);
            string ext = Path.GetExtension(read.VirtualPath).ToLowerInvariant();

            if (ImageDocumentExtensions.Contains(ext) && !string.IsNullOrEmpty(read.Base64))
            {
                byte[] imgBytes = Convert.FromBase64String(read.Base64);
                bool decodedOk = TryDecodeImageAsset(
                    read.VirtualPath,
                    ext,
                    imgBytes,
                    read.Source,
                    out Bitmap? bitmap,
                    out int width,
                    out int height,
                    out string meta);
                PreviewMetadataText = meta;

                if (decodedOk && bitmap is not null)
                {
                    PreviewBitmap = bitmap;
                    IsImagePreviewVisible = true;
                    IsTextPreviewVisible = false;
                    StatusMessage = $"Previewed image '{read.VirtualPath}' ({width}x{height}, {imgBytes.Length:N0} bytes).";
                    return;
                }

                AssetPreviewText = $"{meta}\n\n{FormatHexDump(imgBytes, 512)}";
                StatusMessage = $"Previewed image metadata/hex for '{read.VirtualPath}' ({imgBytes.Length:N0} bytes).";
                return;
            }

            if (ext is ".psg" or ".dgr" or ".tgr")
            {
                GraphAssetPreviewSummary? graphSummary = AssetPreviewMetadataService.TryBuildGraphPreviewSummary(_assets.Workspace, read.VirtualPath);
                if (graphSummary is not null)
                {
                    PreviewMetadataText = graphSummary.HeaderLine;
                    AssetPreviewText = graphSummary.SummaryText;
                    StatusMessage = $"Previewed graph '{read.VirtualPath}' ({graphSummary.NodeCount} nodes, {graphSummary.EdgeCount} edges).";
                    return;
                }
            }

            if (ext is ".datc64" or ".datcl64" or ".dat64" or ".dat")
            {
                IsDatPreviewVisible = true;
                if (read.Parsed is DatInspectResult dat)
                {
                    PreviewMetadataText = $"DAT Table  •  {dat.TableName}  •  {dat.RowCount:N0} rows  •  stride={dat.RowStride}B  •  {read.SizeBytes:N0} bytes  •  source={read.Source}";
                    AssetPreviewText = FormatDatPreviewSummary(dat, read.SizeBytes);
                }
                else
                {
                    byte[] datBytes = !string.IsNullOrEmpty(read.Base64) ? Convert.FromBase64String(read.Base64) : [];
                    PreviewMetadataText = $"DAT Table  •  {Path.GetFileNameWithoutExtension(read.VirtualPath)}  •  {read.SizeBytes:N0} bytes  •  source={read.Source}";
                    AssetPreviewText = FormatRawDatPreviewSummary(read.VirtualPath, datBytes, read.Source);
                }

                StatusMessage = $"Previewed DAT table '{read.VirtualPath}' ({read.SizeBytes:N0} bytes).";
                return;
            }

            if (ext is ".db" or ".sqlite" or ".sqlite3" && read.Parsed is not null)
            {
                IsDatPreviewVisible = true;
                PreviewMetadataText = $"Structured table '{read.VirtualPath}' ({read.Format.ToUpperInvariant()}, {read.SizeBytes:N0} bytes, source={read.Source})";
                AssetPreviewText = JsonSerializer.Serialize(read.Parsed, PrettyJson);
                StatusMessage = $"Previewed structured table '{read.VirtualPath}' ({read.SizeBytes:N0} bytes).";
                return;
            }

            if (!read.IsBinary && read.Text is not null)
            {
                PreviewMetadataText = $"{read.VirtualPath}  •  {read.Format.ToUpperInvariant()}  •  {read.SizeBytes:N0} bytes  •  source={read.Source}" +
                                      (AllowWrites ? "  •  editable" : "  •  read-only");
                IsTextPreviewReadOnly = !AllowWrites;
                CanStageTextEdit = AllowWrites;
                AssetPreviewText = read.Text;
            }
            else if (read.Parsed is not null)
            {
                PreviewMetadataText = $"Binary structured asset '{read.VirtualPath}' ({read.Format.ToUpperInvariant()}, {read.SizeBytes:N0} bytes, source={read.Source})";
                AssetPreviewText = JsonSerializer.Serialize(read.Parsed, PrettyJson);
            }
            else if (!string.IsNullOrEmpty(read.Base64))
            {
                byte[] rawBytes = Convert.FromBase64String(read.Base64);
                string headerSummary = FormatBinaryMetadataSummary(read.VirtualPath, rawBytes);
                PreviewMetadataText = !string.IsNullOrEmpty(headerSummary)
                    ? $"{headerSummary}  •  {read.SizeBytes:N0} bytes  •  source={read.Source}"
                    : $"Binary asset '{read.VirtualPath}' ({read.Format.ToUpperInvariant()}, {read.SizeBytes:N0} bytes, source={read.Source})";
                var sb = new StringBuilder();
                sb.AppendLine($"Binary asset '{read.VirtualPath}' ({read.Format.ToUpperInvariant()}, {read.SizeBytes:N0} bytes, source={read.Source})");
                if (!string.IsNullOrEmpty(headerSummary))
                {
                    sb.AppendLine();
                    sb.AppendLine(headerSummary);
                }

                sb.AppendLine();
                sb.AppendLine("Hex / ASCII Dump (first 512 bytes):");
                sb.Append(FormatHexDump(rawBytes, 512));
                AssetPreviewText = sb.ToString();
            }
            else
            {
                PreviewMetadataText = $"Binary asset '{read.VirtualPath}' ({read.Format.ToUpperInvariant()}, {read.SizeBytes:N0} bytes, source={read.Source})";
                AssetPreviewText = PreviewMetadataText;
            }

            StatusMessage = $"Previewed '{read.VirtualPath}' ({read.SizeBytes:N0} bytes).";
        }
        catch (Exception ex)
        {
            PreviewMetadataText = string.Empty;
            AssetPreviewText = $"Failed to read '{SelectedAsset.VirtualPath}': {ex.Message}";
            StatusMessage = AssetPreviewText;
        }
    }

    private static bool TryDecodeImageAsset(
        string virtualPath,
        string ext,
        byte[] imgBytes,
        string source,
        out Bitmap? bitmap,
        out int width,
        out int height,
        out string metadata)
    {
        bitmap = null;
        width = 0;
        height = 0;

        string fmtLabel = ext.TrimStart('.').ToUpperInvariant();
        if (ext == ".dds")
        {
            DdsHeaderInfo ddsInfo = AssetPreviewMetadataService.ParseDdsHeader(imgBytes);
            metadata = AssetPreviewMetadataService.FormatDdsSummary(ddsInfo, source);
        }
        else if (ext == ".png")
        {
            PngHeaderInfo pngInfo = AssetPreviewMetadataService.ParsePngHeader(imgBytes);
            metadata = AssetPreviewMetadataService.FormatPngSummary(pngInfo, source);
        }
        else
        {
            metadata = $"{fmtLabel} Image  •  {imgBytes.Length:N0} bytes  •  source={source}";
        }

        try
        {
            if (ext is ".dds" or ".tga")
            {
                if (PureImageCodec.TryDecode(imgBytes, ext, out RgbaImage? decoded) && decoded is not null)
                {
                    width = decoded.Width;
                    height = decoded.Height;
                    if (ext != ".dds")
                    {
                        metadata = $"{fmtLabel} Image  •  {width}×{height}  •  {imgBytes.Length:N0} bytes  •  source={source}";
                    }

                    bitmap = CreateAvaloniaBitmap(decoded);
                    return true;
                }

                return false;
            }

            // Standard raster formats (.png, .jpg, .jpeg, .bmp, .webp, .gif, .ico):
            // prefer Avalonia's native Bitmap decoder (Skia), with PureImageCodec fallback for PNG/BMP.
            try
            {
                using var ms = new MemoryStream(imgBytes, writable: false);
                var bmp = new Bitmap(ms);
                width = bmp.PixelSize.Width;
                height = bmp.PixelSize.Height;
                if (ext != ".png")
                {
                    metadata = $"{fmtLabel} Image  •  {width}×{height}  •  {imgBytes.Length:N0} bytes  •  source={source}";
                }
                bitmap = bmp;
                return true;
            }
            catch
            {
                if (PureImageCodec.TryDecode(imgBytes, ext, out RgbaImage? decoded) && decoded is not null)
                {
                    width = decoded.Width;
                    height = decoded.Height;
                    if (ext != ".png")
                    {
                        metadata = $"{fmtLabel} Image  •  {width}×{height}  •  {imgBytes.Length:N0} bytes  •  source={source}";
                    }
                    bitmap = CreateAvaloniaBitmap(decoded);
                    return true;
                }

                throw;
            }
        }
        catch (Exception decodeEx)
        {
            metadata += $"\nDecode warning: {decodeEx.Message}";
            return false;
        }
    }

    private static Bitmap CreateAvaloniaBitmap(RgbaImage image)
    {
        var pixelSize = new PixelSize(image.Width, image.Height);
        var wb = new WriteableBitmap(pixelSize, new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        using ILockedFramebuffer fb = wb.Lock();
        int rowBytes = image.Width * 4;
        for (int y = 0; y < image.Height; y++)
        {
            Marshal.Copy(image.Pixels, y * rowBytes, fb.Address + (y * fb.RowBytes), rowBytes);
        }

        return wb;
    }

    private static string FormatDatPreviewSummary(DatInspectResult dat, int sizeBytes)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"DAT Table Summary: {dat.TableName}");
        sb.AppendLine($"  Path:             {dat.VirtualPath}");
        sb.AppendLine($"  Source:           {dat.Source}");
        sb.AppendLine($"  File Size:        {sizeBytes:N0} bytes");
        sb.AppendLine($"  Rows:             {dat.RowCount:N0}");
        sb.AppendLine($"  Row Stride:       {dat.RowStride} bytes");
        sb.AppendLine($"  Variable Section: {dat.VariableSectionBytes:N0} bytes");
        sb.AppendLine($"  Schema Matched:   {(dat.SchemaMatched ? $"Yes ({dat.Columns.Count} columns)" : "No (raw rows)")}");
        if (dat.Columns.Count > 0)
        {
            string colSample = string.Join(", ", dat.Columns.Take(12).Select(static c => $"{c.Name}:{c.Type}"));
            if (dat.Columns.Count > 12)
            {
                colSample += $", ... (+{dat.Columns.Count - 12} more)";
            }

            sb.AppendLine($"  Columns:          {colSample}");
        }

        sb.AppendLine();
        sb.Append("Click 'Open In Tab' to inspect in Data / SQLite Tables.");
        return sb.ToString();
    }

    private static string FormatRawDatPreviewSummary(string virtualPath, ReadOnlySpan<byte> bytes, string source)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"DAT Table Summary: {Path.GetFileNameWithoutExtension(virtualPath)}");
        sb.AppendLine($"  Path:             {virtualPath}");
        sb.AppendLine($"  Source:           {source}");
        sb.AppendLine($"  File Size:        {bytes.Length:N0} bytes");
        if (bytes.Length >= 4)
        {
            uint rowCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes[..4]);
            sb.AppendLine($"  Rows:             {rowCount:N0}");
            int sepIdx = FindDatSeparator(bytes);
            if (sepIdx >= 4)
            {
                int fixedBytes = sepIdx - 4;
                int varBytes = Math.Max(0, bytes.Length - (sepIdx + 8));
                if (rowCount > 0 && fixedBytes % rowCount == 0)
                {
                    sb.AppendLine($"  Row Stride:       {fixedBytes / rowCount} bytes");
                }

                sb.AppendLine($"  Variable Section: {varBytes:N0} bytes");
            }
        }

        sb.AppendLine();
        sb.Append("Click 'Open In Tab' to inspect in Data / SQLite Tables.");
        return sb.ToString();
    }

    private static int FindDatSeparator(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> sep = [0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB];
        return bytes.Length >= 12 ? bytes[4..].IndexOf(sep) is int idx and >= 0 ? idx + 4 : -1 : -1;
    }

    private static string FormatBinaryMetadataSummary(string virtualPath, ReadOnlySpan<byte> bytes)
    {
        if (virtualPath.EndsWith(".dds.header", StringComparison.OrdinalIgnoreCase))
        {
            return FormatDdsHeaderFileSummary(bytes);
        }

        string ext = Path.GetExtension(virtualPath).ToLowerInvariant();
        return ext switch
        {
            ".ogg" => FormatOggHeaderSummary(bytes),
            ".wav" => FormatWavHeaderSummary(bytes),
            ".bank" => FormatFmodBankHeaderSummary(bytes),
            _ => string.Empty,
        };
    }

    private static string FormatDdsMetadata(string path, ReadOnlySpan<byte> bytes, string source)
    {
        if (bytes.Length < 128 || BinaryPrimitives.ReadUInt32LittleEndian(bytes[..4]) != 0x20534444u)
        {
            return $"DDS Texture: {path}  •  {bytes.Length:N0} bytes  •  source={source} (unrecognized header)";
        }

        uint height = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4));
        uint width = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(16, 4));
        uint mipCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(28, 4));
        uint fourCc = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(84, 4));
        string formatDesc;

        if (fourCc == 0x30315844u && bytes.Length >= 148)
        {
            uint dxgi = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(128, 4));
            formatDesc = $"DXGI {dxgi} ({DescribeDxgiFormat(dxgi)})";
        }
        else if (fourCc != 0)
        {
            string cc = Encoding.ASCII.GetString(bytes.Slice(84, 4));
            formatDesc = $"FourCC '{cc}'";
        }
        else
        {
            uint bitCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(88, 4));
            formatDesc = $"Uncompressed {bitCount}-bit";
        }

        return $"DDS Texture  •  {width}×{height}  •  {formatDesc}  •  Mips: {Math.Max(1u, mipCount)}  •  {bytes.Length:N0} bytes  •  source={source}";
    }

    private static string FormatDdsHeaderFileSummary(ReadOnlySpan<byte> bytes)
    {
        // Standard raw DDS / DX10 header starting with "DDS " magic
        if (bytes.Length >= 128 && BinaryPrimitives.ReadUInt32LittleEndian(bytes[..4]) == 0x20534444u)
        {
            uint height = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4));
            uint width = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(16, 4));
            uint mips = Math.Max(1u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(28, 4)));
            uint fourCc = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(84, 4));
            uint arraySize = 1u;
            string formatDesc;
            if (fourCc == 0x30315844u && bytes.Length >= 148)
            {
                uint dxgi = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(128, 4));
                arraySize = Math.Max(1u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(140, 4)));
                formatDesc = $"DXGI {dxgi} ({DescribeDxgiFormat(dxgi)})";
            }
            else if (fourCc != 0)
            {
                string cc = Encoding.ASCII.GetString(bytes.Slice(84, 4));
                formatDesc = $"FourCC '{cc}'";
            }
            else
            {
                uint bitCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(88, 4));
                formatDesc = $"Uncompressed {bitCount}-bit";
            }

            return $"DDS Header  •  {width}×{height}  •  {formatDesc}  •  Mips: {mips}  •  ArraySize: {arraySize}";
        }

        if (bytes.Length < 28)
        {
            return "PoE .dds.header (short header < 28 bytes)";
        }

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0, 4));
        uint poeWidth = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(4, 4));
        uint poeHeight = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8, 4));
        uint poeMips = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4));
        uint poeFormat = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(16, 4));
        uint embeddedLen = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(20, 4));
        uint fullLen = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(24, 4));
        string poeFormatDesc = DescribePoeHeaderFormat(poeFormat);

        string summary = $"PoE DDS Header (v{version})  •  {poeWidth}×{poeHeight}  •  {poeFormatDesc} (0x{poeFormat:X})  •  Mips: {poeMips}  •  ArraySize: 1  •  embeddedMipTail={embeddedLen:N0}B  •  fullDdsLen={fullLen:N0}B";

        // Decode embedded DDS mip-tail header if present at offset 28
        if (bytes.Length >= 28 + 128 && BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(28, 4)) == 0x20534444u)
        {
            ReadOnlySpan<byte> emb = bytes[28..];
            uint embH = BinaryPrimitives.ReadUInt32LittleEndian(emb.Slice(12, 4));
            uint embW = BinaryPrimitives.ReadUInt32LittleEndian(emb.Slice(16, 4));
            uint embMips = Math.Max(1u, BinaryPrimitives.ReadUInt32LittleEndian(emb.Slice(28, 4)));
            uint embFourCc = BinaryPrimitives.ReadUInt32LittleEndian(emb.Slice(84, 4));
            string embFmt = embFourCc == 0x30315844u && emb.Length >= 148
                ? $"DXGI {BinaryPrimitives.ReadUInt32LittleEndian(emb.Slice(128, 4))} ({DescribeDxgiFormat(BinaryPrimitives.ReadUInt32LittleEndian(emb.Slice(128, 4)))})"
                : embFourCc != 0
                    ? $"FourCC '{Encoding.ASCII.GetString(emb.Slice(84, 4))}'"
                    : $"Uncompressed {BinaryPrimitives.ReadUInt32LittleEndian(emb.Slice(88, 4))}-bit";
            summary += $"\nEmbedded DDS Mip Tail: {embW}×{embH}, Mips: {embMips}, {embFmt}";
        }

        return summary;
    }

    private static string DescribePoeHeaderFormat(uint poeFormat) => poeFormat switch
    {
        21 => "RGBA8 / DXGI 28 (R8G8B8A8_UNORM)",
        205 => "BC1 (DXT1) / DXGI 71 (BC1_UNORM)",
        207 => "BC3 (DXT5) / DXGI 77 (BC3_UNORM)",
        208 => "BC4 / DXGI 80 (BC4_UNORM)",
        210 => "BC5 / DXGI 83 (BC5_UNORM)",
        213 => "BC7 / DXGI 98 (BC7_UNORM)",
        _ => $"poeFormat={poeFormat}",
    };

    private static string FormatOggHeaderSummary(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 28 || !bytes[..4].SequenceEqual("OggS"u8))
        {
            return "OGG Audio (unrecognized container header)";
        }

        int segCount = bytes[26];
        int payloadOffset = 27 + segCount;
        if (bytes.Length < payloadOffset + 8)
        {
            return $"OGG Audio Container (v{bytes[4]}, {segCount} page segments)";
        }

        ReadOnlySpan<byte> payload = bytes[payloadOffset..];

        // Vorbis identification header: 0x01 "vorbis" (30 bytes)
        if (payload.Length >= 28 && payload[0] == 0x01 && payload.Slice(1, 6).SequenceEqual("vorbis"u8))
        {
            byte channels = payload[11];
            uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(12, 4));
            int bitrateNominal = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(20, 4));
            string bitratePart = bitrateNominal > 0 ? $"  •  {bitrateNominal / 1000} kbps" : string.Empty;
            return $"OGG Vorbis Audio  •  {channels} ch  •  {sampleRate:N0} Hz{bitratePart}";
        }

        // Opus identification header: "OpusHead" (19 bytes)
        if (payload.Length >= 19 && payload[..8].SequenceEqual("OpusHead"u8))
        {
            byte channels = payload[9];
            uint inputRate = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(12, 4));
            return $"OGG Opus Audio  •  {channels} ch  •  48,000 Hz (input {inputRate:N0} Hz)";
        }

        return $"OGG Audio Container (v{bytes[4]})";
    }

    private static string FormatWavHeaderSummary(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 44 || !bytes[..4].SequenceEqual("RIFF"u8) || !bytes.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            return "WAV Audio (unrecognized RIFF/WAVE header)";
        }

        ushort audioFormat = 0;
        ushort channels = 0;
        uint sampleRate = 0;
        uint byteRate = 0;
        ushort bitsPerSample = 0;
        uint dataSize = 0;
        bool hasFmt = false;

        int pos = 12;
        while (pos + 8 <= bytes.Length)
        {
            ReadOnlySpan<byte> chunkId = bytes.Slice(pos, 4);
            uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos + 4, 4));
            int dataStart = pos + 8;
            if (chunkId.SequenceEqual("fmt "u8) && dataStart + 16 <= bytes.Length)
            {
                audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(dataStart, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(dataStart + 2, 2));
                sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(dataStart + 4, 4));
                byteRate = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(dataStart + 8, 4));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(dataStart + 14, 2));
                hasFmt = true;
            }
            else if (chunkId.SequenceEqual("data"u8))
            {
                dataSize = chunkSize;
            }

            long nextPos = dataStart + (long)chunkSize + (chunkSize & 1u);
            if (nextPos <= pos || nextPos > bytes.Length)
            {
                break;
            }

            pos = (int)nextPos;
        }

        if (!hasFmt)
        {
            return "WAV Audio (missing fmt chunk)";
        }

        string codec = audioFormat switch
        {
            1 => "PCM",
            3 => "IEEE Float",
            _ => $"Format 0x{audioFormat:X}",
        };
        string durationPart = byteRate > 0 && dataSize > 0
            ? $"  •  {dataSize / (double)byteRate:0.00}s"
            : string.Empty;
        return $"WAV Audio ({codec})  •  {channels} ch  •  {sampleRate:N0} Hz  •  {bitsPerSample}-bit{durationPart}";
    }

    private static string FormatFmodBankHeaderSummary(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("FEV "u8))
        {
            uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(4, 4));
            return $"FMOD Studio Bank (RIFF/FEV)  •  declaredSize={riffSize + 8:N0} bytes";
        }

        if (bytes.Length >= 24 && bytes[..4].SequenceEqual("FSB5"u8))
        {
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(4, 4));
            uint numSamples = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8, 4));
            uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(20, 4));
            return $"FMOD Sound Bank (FSB5 v{version})  •  {numSamples:N0} sample(s)  •  audioData={dataSize:N0} bytes";
        }

        return "FMOD Audio Bank (.bank)";
    }

    private static string DescribeDxgiFormat(uint dxgi) => dxgi switch
    {
        28 => "R8G8B8A8_UNORM",
        29 => "R8G8B8A8_UNORM_SRGB",
        71 => "BC1_UNORM",
        72 => "BC1_UNORM_SRGB",
        74 => "BC2_UNORM",
        77 => "BC3_UNORM",
        78 => "BC3_UNORM_SRGB",
        80 => "BC4_UNORM",
        83 => "BC5_UNORM",
        87 => "B8G8R8A8_UNORM",
        98 => "BC7_UNORM",
        99 => "BC7_UNORM_SRGB",
        _ => "Unknown",
    };

    public static string FormatHexDump(ReadOnlySpan<byte> bytes, int maxBytes = 512)
    {
        int len = Math.Min(bytes.Length, maxBytes);
        var sb = new StringBuilder(len * 4);
        for (int offset = 0; offset < len; offset += 16)
        {
            sb.Append($"{offset:X8}  ");
            int lineLen = Math.Min(16, len - offset);
            for (int i = 0; i < 16; i++)
            {
                if (i == 8)
                {
                    sb.Append(' ');
                }

                if (i < lineLen)
                {
                    sb.Append($"{bytes[offset + i]:X2} ");
                }
                else
                {
                    sb.Append("   ");
                }
            }

            sb.Append(" |");
            for (int i = 0; i < lineLen; i++)
            {
                byte b = bytes[offset + i];
                sb.Append(b is >= 0x20 and <= 0x7E ? (char)b : '.');
            }

            sb.AppendLine("|");
        }

        if (bytes.Length > len)
        {
            sb.AppendLine($"... ({bytes.Length - len:N0} more bytes)");
        }

        return sb.ToString().TrimEnd();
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
        PreviewBitmap = null;
        DocumentBitmap = null;
        LiveConsole.Dispose();
        ModPackager.Dispose();
        LiveBridge.Dispose();
        if (_ownsAssetService)
        {
            _assets.Dispose();
        }
    }
}
