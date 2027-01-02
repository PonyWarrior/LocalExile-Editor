using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using Avalonia;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.App.ViewModels;

public sealed record GraphPropertyItem(
    string Key,
    string Value,
    bool IsReadOnly = false,
    string? ReadOnlyHint = null,
    string? Tooltip = null,
    string? ShortDescription = null)
{
    public string? EffectiveTooltip => Tooltip ?? ReadOnlyHint;
    public bool HasShortDescription => !string.IsNullOrWhiteSpace(ShortDescription);
}

public sealed record ConnectedNodeItem(
    string NodeId,
    string Label,
    ICommand SelectCommand,
    ICommand DisconnectCommand)
{
    public string DisplayText => string.IsNullOrWhiteSpace(Label) || string.Equals(Label, NodeId, StringComparison.OrdinalIgnoreCase)
        ? $"#{NodeId}"
        : $"{Label} (#{NodeId})";
}

public sealed record QuickAddItem(
    string Title,
    string Subtitle,
    string? NodeType = null,
    string? Label = null,
    string? NodeId = null);

public sealed class PassiveStatEntryViewModel : ViewModelBase
{
    private string _valueText;
    private readonly Action? _onValueChanged;

    public PassiveStatEntryViewModel(
        string statId,
        string? statText,
        int statRowIndex,
        int value,
        Action<PassiveStatEntryViewModel> onRemove,
        Action? onValueChanged = null)
    {
        StatId = statId;
        StatText = statText;
        StatRowIndex = statRowIndex;
        _valueText = value.ToString(CultureInfo.InvariantCulture);
        _onValueChanged = onValueChanged;
        RemoveCommand = new RelayCommand(() => onRemove(this));
    }

    public string StatId { get; }
    public string? StatText { get; }
    public int StatRowIndex { get; }
    public ICommand RemoveCommand { get; }

    public string DisplayLabel => string.IsNullOrWhiteSpace(StatText)
        ? StatId
        : $"{StatId} — {StatText}";

    public string ValueText
    {
        get => _valueText;
        set
        {
            if (SetField(ref _valueText, value))
            {
                _onValueChanged?.Invoke();
            }
        }
    }
}

public sealed class GraphGroupViewModel : ViewModelBase
{
    private double _x;
    private double _y;

    public GraphGroupViewModel(GraphGroupDto dto)
    {
        GroupIndex = dto.GroupIndex;
        _x = dto.X;
        _y = dto.Y;
        BackgroundOverride = dto.BackgroundOverride;
        MaxOrbit = dto.MaxOrbit;
    }

    public int GroupIndex { get; }
    public uint BackgroundOverride { get; }
    public int MaxOrbit { get; }

    public double X
    {
        get => _x;
        set => SetField(ref _x, value);
    }

    public double Y
    {
        get => _y;
        set => SetField(ref _y, value);
    }
}

public sealed class GraphNodeViewModel : ViewModelBase
{
    private double _x;
    private double _y;
    private double _rawX;
    private double _rawY;
    private double _spatialRelaxOffsetX;
    private double _spatialRelaxOffsetY;
    private bool _hasRawCoords;
    private bool _isSelected;
    private bool _isSearchMatch;
    private string _label;

    public string Id { get; }
    public string Kind { get; }
    public string? IconPath { get; }
    public int GroupIndex { get; } = -1;
    public int Orbit { get; }
    public int OrbitIndex { get; }
    public uint GroupBackground { get; }
    public double GroupX { get; }
    public double GroupY { get; }
    public bool IsRoot { get; }
    public bool IsKeystone { get; }
    public bool IsNotable { get; }
    public bool IsJewelSocket { get; }
    public bool IsMastery { get; }
    public bool IsMultipleChoice { get; }
    public bool IsAscendancyStartingNode { get; }
    public bool IsAnointmentOnly { get; }
    public bool IsProxy { get; }
    public bool IsExpansion { get; }
    public string? AscendancyId { get; }
    public string? AscendancyBackground { get; }
    public bool IsAscendancy => IsAscendancyStartingNode || !string.IsNullOrWhiteSpace(AscendancyId);
    public string? MasteryInactiveIcon { get; }
    public string? MasteryActiveIcon { get; }
    public string? MasteryEffectImage { get; }
    public string? ClassStartKey { get; }
    public bool IsClassStart => !string.IsNullOrWhiteSpace(ClassStartKey);
    public ObservableCollection<GraphPropertyItem> Properties { get; } = [];

    public GraphNodeViewModel(GraphNodeDto dto, string format = "")
    {
        Id = dto.Id;
        _label = dto.Label;
        Kind = dto.Kind;
        _x = dto.X;
        _y = dto.Y;
        _rawX = dto.X;
        _rawY = dto.Y;
        foreach (KeyValuePair<string, string> kv in dto.Properties)
        {
            (bool isReadOnly, string? hint, string? tooltip, string? shortDesc) = GraphViewModel.GetPropertyInfo(format, kv.Key);
            Properties.Add(new GraphPropertyItem(kv.Key, kv.Value, isReadOnly, hint, tooltip, shortDesc));
        }

        if (dto.Properties.TryGetValue("iconPath", out string? iconPath) && !string.IsNullOrWhiteSpace(iconPath))
        {
            IconPath = iconPath;
        }

        if (dto.Properties.TryGetValue("groupIndex", out string? giText)
            && int.TryParse(giText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int gi))
        {
            GroupIndex = gi;
        }

        if (dto.Properties.TryGetValue("orbit", out string? orbText)
            && int.TryParse(orbText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int orb))
        {
            Orbit = orb;
        }

        if (dto.Properties.TryGetValue("orbitIndex", out string? orbIdxText)
            && int.TryParse(orbIdxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int orbIdx))
        {
            OrbitIndex = orbIdx;
        }

        if (dto.Properties.TryGetValue("groupBackground", out string? bgText)
            && uint.TryParse(bgText, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint bg))
        {
            GroupBackground = bg;
        }

        if (dto.Properties.TryGetValue("groupX", out string? gxText)
            && double.TryParse(gxText, NumberStyles.Float, CultureInfo.InvariantCulture, out double gx))
        {
            GroupX = gx;
        }

        if (dto.Properties.TryGetValue("groupY", out string? gyText)
            && double.TryParse(gyText, NumberStyles.Float, CultureInfo.InvariantCulture, out double gy))
        {
            GroupY = gy;
        }

        IsRoot = ParseBoolProp(dto.Properties, "isRoot") || string.Equals(Kind, "psg_root", StringComparison.OrdinalIgnoreCase);
        IsKeystone = ParseBoolProp(dto.Properties, "isKeystone") || string.Equals(Kind, "psg_keystone", StringComparison.OrdinalIgnoreCase);
        IsNotable = ParseBoolProp(dto.Properties, "isNotable") || string.Equals(Kind, "psg_notable", StringComparison.OrdinalIgnoreCase);
        IsJewelSocket = ParseBoolProp(dto.Properties, "isJewelSocket") || string.Equals(Kind, "psg_jewel", StringComparison.OrdinalIgnoreCase);
        IsMastery = ParseBoolProp(dto.Properties, "isMastery") || string.Equals(Kind, "psg_mastery", StringComparison.OrdinalIgnoreCase);
        IsMultipleChoice = ParseBoolProp(dto.Properties, "isMultipleChoice");
        IsAscendancyStartingNode = ParseBoolProp(dto.Properties, "isAscendancyStartingNode");
        IsAnointmentOnly = ParseBoolProp(dto.Properties, "isAnointmentOnly");
        IsProxy = ParseBoolProp(dto.Properties, "isProxy");
        IsExpansion = ParseBoolProp(dto.Properties, "isExpansion");
        AscendancyId = ParseOptionalProp(dto.Properties, "ascendancyId");
        AscendancyBackground = ParseOptionalProp(dto.Properties, "ascendancyBackground");
        MasteryInactiveIcon = ParseOptionalProp(dto.Properties, "masteryInactiveIcon");
        MasteryActiveIcon = ParseOptionalProp(dto.Properties, "masteryActiveIcon");
        MasteryEffectImage = ParseOptionalProp(dto.Properties, "masteryEffectImage");
        ClassStartKey = ParseOptionalProp(dto.Properties, "classStartKey");

        if (dto.Properties.TryGetValue("x", out string? rxText)
            && dto.Properties.TryGetValue("y", out string? ryText)
            && double.TryParse(rxText, NumberStyles.Float, CultureInfo.InvariantCulture, out double rx)
            && double.TryParse(ryText, NumberStyles.Float, CultureInfo.InvariantCulture, out double ry))
        {
            _rawX = rx;
            _rawY = ry;
            _hasRawCoords = true;
        }
    }

    private static bool ParseBoolProp(IReadOnlyDictionary<string, string> props, string key)
        => props.TryGetValue(key, out string? v) && string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);

    private static string? ParseOptionalProp(IReadOnlyDictionary<string, string> props, string key)
        => props.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    public string Label
    {
        get => _label;
        set => SetField(ref _label, value);
    }

    public double X
    {
        get => _x;
        set => SetField(ref _x, value);
    }

    public double Y
    {
        get => _y;
        set => SetField(ref _y, value);
    }

    public double RawX
    {
        get => _rawX;
        set => SetField(ref _rawX, value);
    }

    public double RawY
    {
        get => _rawY;
        set => SetField(ref _rawY, value);
    }

    public double SpatialRelaxOffsetX
    {
        get => _spatialRelaxOffsetX;
        set => _spatialRelaxOffsetX = value;
    }

    public double SpatialRelaxOffsetY
    {
        get => _spatialRelaxOffsetY;
        set => _spatialRelaxOffsetY = value;
    }

    public bool HasRawCoords => _hasRawCoords;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetField(ref _isSelected, value);
    }

    public bool IsSearchMatch
    {
        get => _isSearchMatch;
        set => SetField(ref _isSearchMatch, value);
    }
}

public sealed class GraphEdgeViewModel : ViewModelBase
{
    private double _startX;
    private double _startY;
    private double _endX;
    private double _endY;

    public string Id { get; }
    public string SourceId { get; }
    public string TargetId { get; }
    public string? Label { get; }

    public GraphEdgeViewModel(string id, string sourceId, string targetId, string? label, double startX, double startY, double endX, double endY)
    {
        Id = id;
        SourceId = sourceId;
        TargetId = targetId;
        Label = label;
        _startX = startX;
        _startY = startY;
        _endX = endX;
        _endY = endY;
    }

    public double StartX
    {
        get => _startX;
        set { if (SetField(ref _startX, value)) OnPropertyChanged(nameof(StartPoint)); }
    }

    public double StartY
    {
        get => _startY;
        set { if (SetField(ref _startY, value)) OnPropertyChanged(nameof(StartPoint)); }
    }

    public double EndX
    {
        get => _endX;
        set { if (SetField(ref _endX, value)) OnPropertyChanged(nameof(EndPoint)); }
    }

    public double EndY
    {
        get => _endY;
        set { if (SetField(ref _endY, value)) OnPropertyChanged(nameof(EndPoint)); }
    }

    public Point StartPoint => new(_startX, _startY);
    public Point EndPoint => new(_endX, _endY);
}

/// <summary>
/// Zero-dependency, headless-testable MVVM ViewModel for the interactive Canvas Graph Editor
/// supporting <c>.psg</c>, <c>.mat</c>, <c>.fxgraph</c>, <c>.dgr</c>, and <c>.tgr</c>.
/// All mutations go through <see cref="GraphService"/> (100% MCP parity).
/// </summary>
public sealed class GraphViewModel : ViewModelBase
{
    public const double MinZoom = 0.02;
    public const double MaxZoom = 8.0;

    public const double SpatialCardWidth = 164.0;
    public const double SpatialCardHeight = 56.0;
    public const double SpatialCardPadding = 16.0;

    private const double NodeWidth = 168.0;
    private const double NodeHeight = 56.0;
    private const double NodeCenterOffsetX = NodeWidth / 2.0;
    private const double NodeCenterOffsetY = NodeHeight / 2.0;
    private const double SpatialTargetWidth = 720.0;
    private const double SpatialTargetHeight = 520.0;
    private const double SpatialMaxDisplayScale = 240.0;
    private const double SpatialMinDisplayScale = 0.0001;
    private const int SpatialDeoverlapMaxIterations = 150;

    private static readonly IReadOnlySet<string> PsgOnlyExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".psg" };

    private static readonly IReadOnlySet<string> NonPsgGraphExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mat", ".fxgraph", ".dgr", ".tgr" };

    public event EventHandler? GraphLoaded;
    public event EventHandler? VisualChanged;

    private readonly IAssetService _assets;
    private readonly Action _onTransactionChanged;
    private readonly Action<GraphNodeViewModel>? _onJumpToPassiveSkills;
    private readonly Action<string>? _onFindUsages;
    private readonly Func<bool>? _isLiveMode;
    private readonly ServerPassiveSyncService? _serverPassiveSync;
    private readonly Func<bool>? _canRestartServer;
    private readonly RelayCommand _restoreRevisionCommand;
    private readonly RelayCommand _resetToDefaultCommand;
    private readonly RelayCommand _resetPassiveSkillsCommand;

    private WorkspaceFileEntry? _selectedGraphAsset;
    private bool _suppressSelectedAssetLoad;
    private RevisionEntry? _selectedRevision;
    private string _loadedFormat = string.Empty;
    private GraphNodeViewModel? _selectedNode;
    private PassiveSkillEffectInfo? _loadedPassiveEffect;
    private string _editablePassiveName = string.Empty;
    private string _passiveEffectIdCaption = string.Empty;
    private string _passiveEffectRole = string.Empty;
    private string _passiveEffectUnavailableReason = string.Empty;
    private string _passiveEffectStatusMessage = string.Empty;
    private string _statSearchQuery = string.Empty;
    private string _newStatIdInput = string.Empty;
    private string _newStatValueInput = string.Empty;
    private double _panX;
    private double _panY;
    private double _zoom = 1.0;
    private double _viewportWidth = 800.0;
    private double _viewportHeight = 640.0;
    private double _spatialOriginX;
    private double _spatialOriginY;
    private double _spatialDisplayScale = 1.0;

    private string _assetSearchQuery = string.Empty;
    private string _activeExtensionFilter = "All";
    private string _nodeSearchQuery = string.Empty;
    private string _lastNodeSearchQuery = string.Empty;
    private readonly List<GraphNodeViewModel> _searchMatches = [];
    private int _searchMatchIndex = -1;
    private string _searchStatusText = string.Empty;

    private string _newNodeIdInput = string.Empty;
    private bool _connectBidirectional = true;
    private string _fxStage = "pixel";
    private string _connectSourcePort = "value";
    private string _connectTargetPort = "input";
    private string _newNodeTypeInput = "ConstantFloat";
    private string _connectTargetNodeIdInput = string.Empty;
    private GraphPropertyItem? _selectedPropertyItem;
    private string _editPropertyKey = string.Empty;
    private string _editPropertyValue = string.Empty;
    private string _statusMessage = "Select a .psg, .mat, .fxgraph, .dgr, or .tgr asset.";
    private bool _isAssetListCollapsed;
    private bool _isInspectorCollapsed;
    private string _connectSearchQuery = string.Empty;
    private GraphNodeViewModel? _contextMenuTargetNode;
    private GraphEdgeViewModel? _contextMenuTargetEdge;
    private GraphEdgeViewModel? _selectedEdge;
    private double _contextMenuWorldX;
    private double _contextMenuWorldY;
    private readonly RelayCommand _addNodeAtContextCommand;
    private readonly RelayCommand _connectContextToSelectedCommand;
    private readonly RelayCommand _disconnectContextFromSelectedCommand;
    private readonly RelayCommand _disconnectContextEdgeCommand;
    private readonly RelayCommand _resetContextNodePositionCommand;
    private readonly RelayCommand _deleteContextNodeCommand;

    // ComfyUI-inspired Quick-Add, Mini-Map, and Multi-Select state
    private static readonly string[] CommonFxNodeTypes =
    [
        "ConstantFloat", "ConstantFloat2", "ConstantFloat3", "ConstantFloat4",
        "ConstantVector3", "Multiply", "Add", "Subtract", "Divide", "Lerp",
        "Clamp", "Saturate", "Pow", "Sin", "Cos", "Time", "SampleTexture",
        "Texture2D", "AlbedoColor", "NormalMap", "Fresnel", "UV",
    ];

    private bool _isQuickAddOpen;
    private string _quickAddQuery = string.Empty;
    private QuickAddItem? _selectedQuickAddItem;
    private double _quickAddAnchorX;
    private double _quickAddAnchorY;
    private double _quickAddWorldX;
    private double _quickAddWorldY;
    private bool _isMiniMapVisible = true;
    private bool _isInGamePreview;
    private string _previewClass = "Witch";

    public static IReadOnlyList<string> PreviewClassOptions { get; } =
    [
        "Witch",
        "Marauder",
        "Ranger",
        "Duelist",
        "Templar",
        "Shadow",
        "Scion",
        "None",
    ];
    private bool _showAlignmentGuides;
    private bool? _atlasPreviewModeOverride;
    private readonly HashSet<string> _selectedNodeIds = new(StringComparer.OrdinalIgnoreCase);
    private CopiedSubgraph? _copiedSubgraph;
    private int _pasteGeneration;

    private sealed record CopiedSubgraphNode(
        string LocalKey,
        string Label,
        double RelativeX,
        double RelativeY,
        string? NodeType,
        string? Stage);

    private sealed record CopiedSubgraphEdge(
        string SourceLocalKey,
        string TargetLocalKey,
        string? SourcePort,
        string? TargetPort,
        bool Bidirectional);

    private sealed record CopiedSubgraph(
        string Format,
        IReadOnlyList<CopiedSubgraphNode> Nodes,
        IReadOnlyList<CopiedSubgraphEdge> Edges,
        double OriginX,
        double OriginY);
    private bool _updatingMultiSelection;

    public GraphViewModel(
        IAssetService assets,
        Action onTransactionChanged,
        Action<GraphNodeViewModel>? onJumpToPassiveSkills = null,
        Func<Task>? onSaveAndHotReload = null,
        Func<bool>? isLiveMode = null,
        ServerPassiveSyncService? serverPassiveSync = null,
        ICommand? restartServerCommand = null,
        Func<bool>? canRestartServer = null,
        ICommand? undoCommand = null,
        ICommand? redoCommand = null,
        Action<string>? onFindUsages = null)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _onTransactionChanged = onTransactionChanged ?? throw new ArgumentNullException(nameof(onTransactionChanged));
        _onJumpToPassiveSkills = onJumpToPassiveSkills;
        _onFindUsages = onFindUsages;
        _isLiveMode = isLiveMode;
        _serverPassiveSync = serverPassiveSync;
        _canRestartServer = canRestartServer;
        RestartServerCommand = restartServerCommand ?? new RelayCommand(static () => { }, static () => false);
        UndoCommand = undoCommand ?? new RelayCommand(ExecuteLocalUndo, () => _assets.TransactionLog.CanUndo);
        RedoCommand = redoCommand ?? new RelayCommand(ExecuteLocalRedo, () => _assets.TransactionLog.CanRedo);

        PrimarySaveCommand = new AsyncRelayCommand(
            async () =>
            {
                if (IsLiveMode && onSaveAndHotReload is not null)
                {
                    await onSaveAndHotReload();
                }
                else
                {
                    SaveToWorkspace();
                }
            },
            onError: ex => StatusMessage = $"Save error: {ex.Message}");

        ToggleAssetListCommand = new RelayCommand(() => IsAssetListCollapsed = !IsAssetListCollapsed);
        ToggleInspectorCommand = new RelayCommand(() => IsInspectorCollapsed = !IsInspectorCollapsed);
        ToggleMiniMapCommand = new RelayCommand(() => IsMiniMapVisible = !IsMiniMapVisible);
        ToggleInGamePreviewCommand = new RelayCommand(() =>
        {
            if (IsPsgLoaded)
            {
                IsInGamePreview = !IsInGamePreview;
            }
        });
        ToggleAlignmentGuidesCommand = new RelayCommand(() => ShowAlignmentGuides = !ShowAlignmentGuides);
        ToggleAtlasPreviewModeCommand = new RelayCommand(() => SetAtlasPreviewMode(!IsAtlasPsg));
        FindPassiveUsagesCommand = new RelayCommand(() =>
        {
            string? query = !string.IsNullOrWhiteSpace(_loadedPassiveEffect?.Id)
                ? _loadedPassiveEffect.Id
                : SelectedNode?.Id;
            if (!string.IsNullOrWhiteSpace(query))
            {
                _onFindUsages?.Invoke(query);
            }
        });

        _addNodeAtContextCommand = new RelayCommand(
            () => AddNodeAt(_contextMenuWorldX, _contextMenuWorldY),
            () => CanAddNode);
        AddNodeAtContextCommand = _addNodeAtContextCommand;
        _connectContextToSelectedCommand = new RelayCommand(
            () =>
            {
                if (SelectedNode is not null && _contextMenuTargetNode is not null)
                {
                    ConnectNodes(SelectedNode.Id, _contextMenuTargetNode.Id);
                }
            },
            () => CanConnectContextToSelected);
        _disconnectContextFromSelectedCommand = new RelayCommand(
            () =>
            {
                if (SelectedNode is not null && _contextMenuTargetNode is not null)
                {
                    DisconnectNodes(SelectedNode.Id, _contextMenuTargetNode.Id);
                }
            },
            () => CanDisconnectContextFromSelected);
        _disconnectContextEdgeCommand = new RelayCommand(
            () =>
            {
                GraphEdgeViewModel? edge = _contextMenuTargetEdge ?? SelectedEdge;
                if (edge is not null)
                {
                    DisconnectNodes(edge.SourceId, edge.TargetId);
                }
            },
            () => CanDisconnectContextEdge);
        _resetContextNodePositionCommand = new RelayCommand(
            () =>
            {
                GraphNodeViewModel? target = _contextMenuTargetNode ?? SelectedNode;
                if (target is not null)
                {
                    ResetNodePosition(target);
                }
            },
            () => (_contextMenuTargetNode ?? SelectedNode) is not null);
        _deleteContextNodeCommand = new RelayCommand(
            () =>
            {
                GraphNodeViewModel? target = _contextMenuTargetNode ?? SelectedNode;
                if (target is not null)
                {
                    RemoveNodeById(target.Id);
                }
            },
            () => (_contextMenuTargetNode ?? SelectedNode) is not null);
        ConnectContextToSelectedCommand = _connectContextToSelectedCommand;
        DisconnectContextFromSelectedCommand = _disconnectContextFromSelectedCommand;
        DisconnectContextEdgeCommand = _disconnectContextEdgeCommand;
        ResetContextNodePositionCommand = _resetContextNodePositionCommand;
        DeleteContextNodeCommand = _deleteContextNodeCommand;

        _restoreRevisionCommand = new RelayCommand(RestoreSelectedRevision, () => CanRestoreRevision);
        _resetToDefaultCommand = new RelayCommand(ResetToDefault, () => CanResetToDefault);
        _resetPassiveSkillsCommand = new RelayCommand(ResetPassiveSkillsToDefault, () => CanResetPassiveSkillsToDefault);
        RestoreRevisionCommand = _restoreRevisionCommand;
        ResetToDefaultCommand = _resetToDefaultCommand;
        ResetPassiveSkillsToDefaultCommand = _resetPassiveSkillsCommand;
        AddPassiveStatCommand = new RelayCommand(AddPassiveStat);
        SavePassiveEffectCommand = new RelayCommand(SavePassiveEffect);

        RefreshAssetsCommand = new RelayCommand(RefreshGraphAssets);
        SelectExtensionFilterCommand = new RelayCommand(p =>
        {
            if (p is string ext && !string.IsNullOrWhiteSpace(ext))
            {
                ActiveExtensionFilter = ext;
            }
        });
        ZoomInCommand = new RelayCommand(() => ZoomAt(_viewportWidth / 2.0, _viewportHeight / 2.0, 1.25));
        ZoomOutCommand = new RelayCommand(() => ZoomAt(_viewportWidth / 2.0, _viewportHeight / 2.0, 1.0 / 1.25));
        ResetViewCommand = new RelayCommand(ResetView);
        SearchNodesCommand = new RelayCommand(() => SearchNodes());
        ValidateGraphCommand = new RelayCommand(ValidateCurrentGraph);
        SaveToWorkspaceCommand = new RelayCommand(SaveToWorkspace);
        JumpToPassiveSkillsCommand = new RelayCommand(JumpToPassiveSkills);
        AddNodeCommand = new RelayCommand(AddNode);
        AddGroupCommand = new RelayCommand(AddGroup, () => IsPsgLoaded);
        SyncServerPassiveNowCommand = new RelayCommand(SyncServerPassiveNow, () => IsPsgLoaded && IsServerDbSyncConfigured);
        ConnectSelectedNodeCommand = new RelayCommand(ConnectSelectedNode);
        ApplyNodePropertyCommand = new RelayCommand(ApplyNodeProperty);

        RefreshGraphAssets();
    }

    public ObservableCollection<WorkspaceFileEntry> GraphAssets { get; } = [];
    public ObservableCollection<GraphNodeViewModel> Nodes { get; } = [];
    public ObservableCollection<GraphEdgeViewModel> Edges { get; } = [];
    public ObservableCollection<GraphGroupViewModel> Groups { get; } = [];
    public IReadOnlyList<byte> PsgOrbits { get; private set; } = [];
    public ObservableCollection<EditorDiagnostic> Diagnostics { get; } = [];
    public ObservableCollection<string> AvailablePropertyKeys { get; } = [];
    public ObservableCollection<string> AvailablePropertyValues { get; } = [];
    public ObservableCollection<RevisionEntry> Revisions { get; } = [];
    public ObservableCollection<PassiveStatEntryViewModel> PassiveStatEntries { get; } = [];
    public ObservableCollection<string> FilteredStatIds { get; } = [];
    public ObservableCollection<StatSearchResult> FilteredStatSearchResults { get; } = [];
    public PoeTooltipViewModel PassiveTooltip { get; } = new();
    public ObservableCollection<ConnectedNodeItem> SelectedNodeConnections { get; } = [];
    public ObservableCollection<string> FilteredConnectTargets { get; } = [];
    public ObservableCollection<QuickAddItem> QuickAddItems { get; } = [];

    public IReadOnlySet<string> SelectedNodeIds => _selectedNodeIds;
    public int SelectedNodeCount => _selectedNodeIds.Count;

    public GraphEdgeViewModel? SelectedEdge
    {
        get => _selectedEdge;
        set
        {
            if (SetField(ref _selectedEdge, value))
            {
                NotifyContextMenuCommandsChanged();
                VisualChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public bool IsMiniMapVisible
    {
        get => _isMiniMapVisible;
        set
        {
            if (SetField(ref _isMiniMapVisible, value))
            {
                OnPropertyChanged(nameof(MiniMapToggleTooltip));
                VisualChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public string MiniMapToggleTooltip => IsMiniMapVisible ? "Hide mini-map (M)" : "Show mini-map (M)";

    public bool IsInGamePreview
    {
        get => _isInGamePreview;
        set
        {
            if (SetField(ref _isInGamePreview, value))
            {
                OnPropertyChanged(nameof(IsInGamePreviewActive));
                OnPropertyChanged(nameof(IsPassivePreviewClassVisible));
                OnPropertyChanged(nameof(InGamePreviewTooltip));
                VisualChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public bool IsInGamePreviewActive => IsPsgLoaded && IsInGamePreview;
    public bool IsPassivePreviewClassVisible => IsInGamePreviewActive && !IsAtlasPsg;

    public string PreviewClass
    {
        get => _previewClass;
        set
        {
            string normalized = string.IsNullOrWhiteSpace(value) ? "Witch" : value.Trim();
            if (SetField(ref _previewClass, normalized))
            {
                VisualChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public string InGamePreviewTooltip => IsInGamePreview
        ? "Switch back to Schematic view (P)"
        : "Switch to In-Game Preview with real PoE art (P)";

    public bool ShowAlignmentGuides
    {
        get => _showAlignmentGuides;
        set
        {
            if (SetField(ref _showAlignmentGuides, value))
            {
                OnPropertyChanged(nameof(AlignmentGuidesTooltip));
                VisualChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public string AlignmentGuidesTooltip => ShowAlignmentGuides
        ? "Hide orbit & group center alignment guides"
        : "Show orbit & group center alignment guides";

    public bool IsAtlasPsg => IsPsgLoaded
        && (_atlasPreviewModeOverride
            ?? (SelectedGraphAsset is not null
                && SelectedGraphAsset.VirtualPath.Contains("atlas", StringComparison.OrdinalIgnoreCase)));

    public string PreviewTreeModeLabel => IsAtlasPsg ? "Atlas" : "Passive";

    public void SetAtlasPreviewMode(bool? isAtlas)
    {
        if (_atlasPreviewModeOverride == isAtlas)
        {
            return;
        }

        _atlasPreviewModeOverride = isAtlas;
        OnPropertyChanged(nameof(IsAtlasPsg));
        OnPropertyChanged(nameof(PreviewTreeModeLabel));
        OnPropertyChanged(nameof(IsPassivePreviewClassVisible));
        VisualChanged?.Invoke(this, EventArgs.Empty);
    }

    public byte[]? TryReadAssetBytes(string virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            return null;
        }

        try
        {
            return _assets.Workspace.TryReadBytes(virtualPath, out byte[] bytes, out _) ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    public bool IsQuickAddOpen
    {
        get => _isQuickAddOpen;
        private set => SetField(ref _isQuickAddOpen, value);
    }

    public string QuickAddQuery
    {
        get => _quickAddQuery;
        set
        {
            if (SetField(ref _quickAddQuery, value))
            {
                RefreshQuickAddItems();
            }
        }
    }

    public QuickAddItem? SelectedQuickAddItem
    {
        get => _selectedQuickAddItem;
        set => SetField(ref _selectedQuickAddItem, value);
    }

    public double QuickAddAnchorX
    {
        get => _quickAddAnchorX;
        private set => SetField(ref _quickAddAnchorX, value);
    }

    public double QuickAddAnchorY
    {
        get => _quickAddAnchorY;
        private set => SetField(ref _quickAddAnchorY, value);
    }

    public string QuickAddPlaceholder => LoadedFormat.ToLowerInvariant() switch
    {
        "fxgraph" => "Search FX node type (Enter to add)…",
        "psg" => "Search passive skill or press Enter for new node…",
        "dgr" or "tgr" => "Room / tile tag (Enter to add)…",
        "mat" => "Texture (.dds) or FXGraph (.fxgraph) path (Enter to add)…",
        _ => "Quick add node…",
    };

    public bool IsLiveMode => _isLiveMode?.Invoke() ?? false;
    public string PrimarySaveLabel => IsLiveMode ? "Save & Hot Reload" : "Save";
    public string PassiveSyncStatusLabel => IsServerDbSyncConfigured ? "Synced with server DB" : "Client tooltip only";
    public bool HasSelectedNode => SelectedNode is not null;
    public bool HasNoSelectedNode => SelectedNode is null;
    public IReadOnlyList<GraphPropertyItem> SelectedNodeProperties =>
        SelectedNode is not null ? SelectedNode.Properties : Array.Empty<GraphPropertyItem>();
    public bool HasSelectedNodeConnections => SelectedNodeConnections.Count > 0;
    public bool HasNoSelectedNodeConnections => SelectedNodeConnections.Count == 0;
    public string ConnectionsSectionHeader => $"Connections ({SelectedNodeConnections.Count})";

    public bool IsAssetListCollapsed
    {
        get => _isAssetListCollapsed;
        set
        {
            if (SetField(ref _isAssetListCollapsed, value))
            {
                OnPropertyChanged(nameof(IsAssetListExpanded));
                OnPropertyChanged(nameof(AssetListToggleTooltip));
            }
        }
    }

    public bool IsAssetListExpanded => !IsAssetListCollapsed;
    public string AssetListToggleTooltip => IsAssetListCollapsed ? "Show graph list" : "Hide graph list";

    public bool IsInspectorCollapsed
    {
        get => _isInspectorCollapsed;
        set
        {
            if (SetField(ref _isInspectorCollapsed, value))
            {
                OnPropertyChanged(nameof(IsInspectorExpanded));
                OnPropertyChanged(nameof(InspectorToggleTooltip));
            }
        }
    }

    public bool IsInspectorExpanded => !IsInspectorCollapsed;
    public string InspectorToggleTooltip => IsInspectorCollapsed ? "Show node inspector" : "Hide node inspector";

    public string ConnectSearchQuery
    {
        get => _connectSearchQuery;
        set
        {
            if (SetField(ref _connectSearchQuery, value))
            {
                RefreshConnectTargetSuggestions();
            }
        }
    }

    public bool HasContextTargetNode => (_contextMenuTargetNode ?? SelectedNode) is not null;

    public bool CanDisconnectContextEdge => (_contextMenuTargetEdge ?? SelectedEdge) is not null;

    public string DisconnectContextEdgeHeader
    {
        get
        {
            GraphEdgeViewModel? edge = _contextMenuTargetEdge ?? SelectedEdge;
            return edge is not null
                ? $"Disconnect Edge ({edge.SourceId} → {edge.TargetId})"
                : "Disconnect Edge";
        }
    }

    public bool CanConnectContextToSelected =>
        SelectedNode is not null
        && _contextMenuTargetNode is not null
        && !string.Equals(SelectedNode.Id, _contextMenuTargetNode.Id, StringComparison.OrdinalIgnoreCase)
        && !AreNodesConnected(SelectedNode.Id, _contextMenuTargetNode.Id);

    public bool CanDisconnectContextFromSelected =>
        SelectedNode is not null
        && _contextMenuTargetNode is not null
        && !string.Equals(SelectedNode.Id, _contextMenuTargetNode.Id, StringComparison.OrdinalIgnoreCase)
        && AreNodesConnected(SelectedNode.Id, _contextMenuTargetNode.Id);

    public string ConnectContextMenuHeader => SelectedNode is not null && _contextMenuTargetNode is not null
        ? $"Connect to Selected (#{SelectedNode.Id})"
        : "Connect to Selected Node";

    public string DisconnectContextMenuHeader => SelectedNode is not null && _contextMenuTargetNode is not null
        ? $"Disconnect from Selected (#{SelectedNode.Id})"
        : "Disconnect from Selected";

    public void NotifyLiveModeChanged()
    {
        OnPropertyChanged(nameof(IsLiveMode));
        OnPropertyChanged(nameof(PrimarySaveLabel));
    }

    public bool HasRevisions => Revisions.Count > 0;
    public bool CanRestoreRevision => _assets.Workspace.AllowWrites && SelectedGraphAsset is not null && SelectedRevision is not null;
    public bool CanResetToDefault =>
        SelectedGraphAsset is not null
        && (_assets.Revisions.CanResetToStock(SelectedGraphAsset.VirtualPath)
            || (IsPsgLoaded
                && (CanResetPassiveSkillsToDefault
                    || (_serverPassiveSync is { IsConfigured: true } && _serverPassiveSync.HasGraphBackup(SelectedGraphAsset.VirtualPath)))));
    public bool CanResetPassiveSkillsToDefault =>
        _assets.Revisions.CanResetToStock(DataTableService.PassiveSkillsDatPath)
        || (_serverPassiveSync is { HasPassiveRowBackups: true });
    public bool CanRestartServer => _canRestartServer?.Invoke() ?? false;
    public bool IsServerDbSyncConfigured => _serverPassiveSync is { IsConfigured: true };

    public RevisionEntry? SelectedRevision
    {
        get => _selectedRevision;
        set
        {
            if (SetField(ref _selectedRevision, value))
            {
                OnPropertyChanged(nameof(CanRestoreRevision));
                _restoreRevisionCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasNoNodes => Nodes.Count == 0;
    public bool IsPsgLoaded => string.Equals(LoadedFormat, "psg", StringComparison.OrdinalIgnoreCase);
    public bool IsNonPsgLoaded => !IsPsgLoaded;
    public bool IsFxGraphLoaded => string.Equals(LoadedFormat, "fxgraph", StringComparison.OrdinalIgnoreCase);
    public bool IsMatLoaded => string.Equals(LoadedFormat, "mat", StringComparison.OrdinalIgnoreCase);
    public bool CanAddNode => SelectedGraphAsset is not null;
    public bool IsSpatialGraphLoaded => string.Equals(LoadedFormat, "dgr", StringComparison.OrdinalIgnoreCase)
        || string.Equals(LoadedFormat, "tgr", StringComparison.OrdinalIgnoreCase);
    public bool CanJumpToPassiveSkills => IsPsgLoaded && SelectedNode is not null;
    public bool ShowPassiveEffectSection => IsPsgLoaded && SelectedNode is not null;
    public bool HasPassiveEffect => IsPsgLoaded && _loadedPassiveEffect is not null;
    public bool ShowPassiveEffectUnavailable => IsPsgLoaded && SelectedNode is not null && _loadedPassiveEffect is null;
    public int MaxPassiveStatSlots => _loadedPassiveEffect?.MaxStatSlots ?? DataTableService.MaxPassiveStatSlots;
    public bool HasNoPassiveStats => PassiveStatEntries.Count == 0;
    public string PassiveStatSlotsCaption => $"Stats ({PassiveStatEntries.Count}/{MaxPassiveStatSlots})";
    public bool CanAddMorePassiveStats => HasPassiveEffect && PassiveStatEntries.Count < MaxPassiveStatSlots;
    public bool IsPassiveStatSlotsFull => HasPassiveEffect && PassiveStatEntries.Count >= MaxPassiveStatSlots;
    public bool HasPassiveEffectStatusMessage => !string.IsNullOrWhiteSpace(PassiveEffectStatusMessage);
    public double SpatialDisplayScale => _spatialDisplayScale;

    public string EditablePassiveName
    {
        get => _editablePassiveName;
        set
        {
            if (SetField(ref _editablePassiveName, value))
            {
                RefreshPassiveTooltip();
            }
        }
    }

    public string PassiveEffectIdCaption
    {
        get => _passiveEffectIdCaption;
        private set => SetField(ref _passiveEffectIdCaption, value);
    }

    public string PassiveEffectRole
    {
        get => _passiveEffectRole;
        private set => SetField(ref _passiveEffectRole, value);
    }

    public string PassiveEffectUnavailableReason
    {
        get => _passiveEffectUnavailableReason;
        private set => SetField(ref _passiveEffectUnavailableReason, value);
    }

    public string PassiveEffectStatusMessage
    {
        get => _passiveEffectStatusMessage;
        private set
        {
            if (SetField(ref _passiveEffectStatusMessage, value))
            {
                OnPropertyChanged(nameof(HasPassiveEffectStatusMessage));
            }
        }
    }

    public string StatSearchQuery
    {
        get => _statSearchQuery;
        set
        {
            if (SetField(ref _statSearchQuery, value))
            {
                RefreshFilteredStatIds();
            }
        }
    }

    public string NewStatIdInput
    {
        get => _newStatIdInput;
        set => SetField(ref _newStatIdInput, value);
    }

    public string NewStatValueInput
    {
        get => _newStatValueInput;
        set => SetField(ref _newStatValueInput, value);
    }

    public string GraphStatsText => string.IsNullOrEmpty(LoadedFormat)
        ? "No graph loaded"
        : $"{LoadedFormat.ToUpperInvariant()}  •  {Nodes.Count:N0} node(s), {Edges.Count:N0} edge(s)";

    public string AssetSearchQuery
    {
        get => _assetSearchQuery;
        set
        {
            if (SetField(ref _assetSearchQuery, value))
            {
                RefreshGraphAssets();
            }
        }
    }

    public string ActiveExtensionFilter
    {
        get => _activeExtensionFilter;
        set
        {
            string norm = string.IsNullOrWhiteSpace(value) ? "All" : value.Trim();
            if (SetField(ref _activeExtensionFilter, norm))
            {
                OnPropertyChanged(nameof(IsFilterAll));
                OnPropertyChanged(nameof(IsFilterPsg));
                OnPropertyChanged(nameof(IsFilterMat));
                OnPropertyChanged(nameof(IsFilterFxgraph));
                OnPropertyChanged(nameof(IsFilterDgr));
                OnPropertyChanged(nameof(IsFilterTgr));
                RefreshGraphAssets();
            }
        }
    }

    public bool IsFilterAll => string.Equals(ActiveExtensionFilter, "All", StringComparison.OrdinalIgnoreCase);
    public bool IsFilterPsg => string.Equals(ActiveExtensionFilter, ".psg", StringComparison.OrdinalIgnoreCase);
    public bool IsFilterMat => string.Equals(ActiveExtensionFilter, ".mat", StringComparison.OrdinalIgnoreCase);
    public bool IsFilterFxgraph => string.Equals(ActiveExtensionFilter, ".fxgraph", StringComparison.OrdinalIgnoreCase);
    public bool IsFilterDgr => string.Equals(ActiveExtensionFilter, ".dgr", StringComparison.OrdinalIgnoreCase);
    public bool IsFilterTgr => string.Equals(ActiveExtensionFilter, ".tgr", StringComparison.OrdinalIgnoreCase);

    public string NodeSearchQuery
    {
        get => _nodeSearchQuery;
        set => SetField(ref _nodeSearchQuery, value);
    }

    public string SearchStatusText
    {
        get => _searchStatusText;
        private set => SetField(ref _searchStatusText, value);
    }

    public WorkspaceFileEntry? SelectedGraphAsset
    {
        get => _selectedGraphAsset;
        set
        {
            if (SetField(ref _selectedGraphAsset, value) && !_suppressSelectedAssetLoad)
            {
                LoadSelectedGraph();
            }
        }
    }

    public string LoadedFormat
    {
        get => _loadedFormat;
        private set
        {
            if (SetField(ref _loadedFormat, value))
            {
                OnPropertyChanged(nameof(IsPsgLoaded));
                OnPropertyChanged(nameof(IsNonPsgLoaded));
                OnPropertyChanged(nameof(IsInGamePreviewActive));
                OnPropertyChanged(nameof(IsAtlasPsg));
                OnPropertyChanged(nameof(PreviewTreeModeLabel));
                OnPropertyChanged(nameof(IsPassivePreviewClassVisible));
                OnPropertyChanged(nameof(IsFxGraphLoaded));
                OnPropertyChanged(nameof(IsMatLoaded));
                OnPropertyChanged(nameof(CanAddNode));
                OnPropertyChanged(nameof(QuickAddPlaceholder));
                OnPropertyChanged(nameof(IsSpatialGraphLoaded));
                NotifyContextMenuCommandsChanged();
                OnPropertyChanged(nameof(CanJumpToPassiveSkills));
                OnPropertyChanged(nameof(ShowPassiveEffectSection));
                OnPropertyChanged(nameof(HasPassiveEffect));
                OnPropertyChanged(nameof(ShowPassiveEffectUnavailable));
                OnPropertyChanged(nameof(CanResetToDefault));
                _resetToDefaultCommand.RaiseCanExecuteChanged();
                RefreshAvailablePropertyKeys();
                RefreshAvailablePropertyValues();
            }
        }
    }

    public GraphNodeViewModel? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (ReferenceEquals(_selectedNode, value))
            {
                if (_selectedNode is not null && !_selectedNode.IsSelected)
                {
                    _selectedNode.IsSelected = true;
                    _selectedNodeIds.Add(_selectedNode.Id);
                    VisualChanged?.Invoke(this, EventArgs.Empty);
                }

                return;
            }

            if (!_updatingMultiSelection)
            {
                foreach (GraphNodeViewModel n in Nodes)
                {
                    if (n.IsSelected)
                    {
                        n.IsSelected = false;
                    }
                }

                _selectedNodeIds.Clear();
                if (value is not null)
                {
                    _selectedNodeIds.Add(value.Id);
                }
            }
            else if (_selectedNode is not null && !_selectedNodeIds.Contains(_selectedNode.Id))
            {
                _selectedNode.IsSelected = false;
            }

            if (SetField(ref _selectedNode, value))
            {
                if (_selectedNode is not null)
                {
                    _selectedEdge = null;
                    OnPropertyChanged(nameof(SelectedEdge));
                }

                _selectedPropertyItem = null;
                OnPropertyChanged(nameof(SelectedPropertyItem));
                RefreshAvailablePropertyKeys();

                if (_selectedNode is not null)
                {
                    _selectedNode.IsSelected = true;
                    GraphPropertyItem? firstEditable = _selectedNode.Properties.FirstOrDefault(
                        static p => !p.IsReadOnly && p.Key is "tag" or "stage" or "type" or "defaultGraphInstance" or "orbit" or "orbitIndex")
                        ?? _selectedNode.Properties.FirstOrDefault(static p => !p.IsReadOnly);
                    if (firstEditable is not null)
                    {
                        EditPropertyKey = firstEditable.Key;
                        EditPropertyValue = firstEditable.Value;
                    }
                    else if (AvailablePropertyKeys.Count > 0)
                    {
                        EditPropertyKey = AvailablePropertyKeys[0];
                        EditPropertyValue = string.Empty;
                    }
                    else
                    {
                        EditPropertyKey = string.Empty;
                        EditPropertyValue = string.Empty;
                    }
                }
                else
                {
                    EditPropertyKey = string.Empty;
                    EditPropertyValue = string.Empty;
                }

                LoadSelectedPassiveEffect();
                RefreshSelectedNodeConnections();
                OnPropertyChanged(nameof(SelectedNodeSummary));
                OnPropertyChanged(nameof(SelectedNodeCount));
                OnPropertyChanged(nameof(HasSelectedNode));
                OnPropertyChanged(nameof(HasNoSelectedNode));
                OnPropertyChanged(nameof(SelectedNodeProperties));
                OnPropertyChanged(nameof(CanJumpToPassiveSkills));
                OnPropertyChanged(nameof(ShowPassiveEffectSection));
                NotifyContextMenuCommandsChanged();
                VisualChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public void ClearSelection()
    {
        _selectedNodeIds.Clear();
        foreach (GraphNodeViewModel n in Nodes)
        {
            if (n.IsSelected)
            {
                n.IsSelected = false;
            }
        }

        SelectedEdge = null;
        SelectedNode = null;
        OnPropertyChanged(nameof(SelectedNodeCount));
    }

    public void SelectNodes(IEnumerable<string> nodeIds)
    {
        ArgumentNullException.ThrowIfNull(nodeIds);
        var nextSet = new HashSet<string>(nodeIds, StringComparer.OrdinalIgnoreCase);

        _updatingMultiSelection = true;
        try
        {
            _selectedNodeIds.Clear();
            GraphNodeViewModel? primary = null;
            for (int i = 0; i < Nodes.Count; i++)
            {
                GraphNodeViewModel n = Nodes[i];
                bool selected = nextSet.Contains(n.Id);
                n.IsSelected = selected;
                if (selected)
                {
                    _selectedNodeIds.Add(n.Id);
                    primary ??= n;
                }
            }

            if (SelectedNode is not null && _selectedNodeIds.Contains(SelectedNode.Id))
            {
                primary = SelectedNode;
            }

            SelectedNode = primary;
            OnPropertyChanged(nameof(SelectedNodeCount));
            VisualChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _updatingMultiSelection = false;
        }
    }

    public void ToggleNodeSelection(GraphNodeViewModel node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var nextSet = new HashSet<string>(_selectedNodeIds, StringComparer.OrdinalIgnoreCase);
        if (!nextSet.Add(node.Id))
        {
            nextSet.Remove(node.Id);
        }

        SelectNodes(nextSet);
    }

    public string SelectedNodeSummary => SelectedNode is null
        ? "No node selected"
        : IsSpatialGraphLoaded && SelectedNode.HasRawCoords
            ? $"{SelectedNode.Label} (#{SelectedNode.Id}, {SelectedNode.Kind.ToUpperInvariant()}) @ ({SelectedNode.RawX.ToString("0", CultureInfo.InvariantCulture)}, {SelectedNode.RawY.ToString("0", CultureInfo.InvariantCulture)})"
            : $"{SelectedNode.Label} (#{SelectedNode.Id}, {SelectedNode.Kind}) @ ({SelectedNode.X.ToString("0.#", CultureInfo.InvariantCulture)}, {SelectedNode.Y.ToString("0.#", CultureInfo.InvariantCulture)})";

    public double PanX
    {
        get => _panX;
        set
        {
            if (double.IsFinite(value))
            {
                SetField(ref _panX, value);
            }
        }
    }

    public double PanY
    {
        get => _panY;
        set
        {
            if (double.IsFinite(value))
            {
                SetField(ref _panY, value);
            }
        }
    }

    public double Zoom
    {
        get => _zoom;
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            double clamped = Math.Clamp(value, MinZoom, MaxZoom);
            if (SetField(ref _zoom, clamped))
            {
                OnPropertyChanged(nameof(ZoomPercentText));
            }
        }
    }

    public string ZoomPercentText => Zoom < 0.1
        ? $"{(Zoom * 100.0).ToString("0.#", CultureInfo.InvariantCulture)}%"
        : $"{Math.Round(Zoom * 100.0)}%";

    public string NewNodeIdInput { get => _newNodeIdInput; set => SetField(ref _newNodeIdInput, value); }
    public bool ConnectBidirectional { get => _connectBidirectional; set => SetField(ref _connectBidirectional, value); }
    public string FxStage { get => _fxStage; set => SetField(ref _fxStage, value); }
    public string ConnectSourcePort { get => _connectSourcePort; set => SetField(ref _connectSourcePort, value); }
    public string ConnectTargetPort { get => _connectTargetPort; set => SetField(ref _connectTargetPort, value); }
    private string ServerDbDisplayName => !string.IsNullOrWhiteSpace(_serverPassiveSync?.ServerDbPath)
        ? Path.GetFileName(_serverPassiveSync.ServerDbPath)
        : "client.db";
    public string NewNodeTypeInput { get => _newNodeTypeInput; set => SetField(ref _newNodeTypeInput, value); }
    public string ConnectTargetNodeIdInput { get => _connectTargetNodeIdInput; set => SetField(ref _connectTargetNodeIdInput, value); }

    public GraphPropertyItem? SelectedPropertyItem
    {
        get => _selectedPropertyItem;
        set
        {
            if (SetField(ref _selectedPropertyItem, value) && value is not null)
            {
                if (value.IsReadOnly)
                {
                    StatusMessage = value.ReadOnlyHint ?? $"'{value.Key}' is read-only.";
                }
                else
                {
                    EditPropertyKey = value.Key;
                    EditPropertyValue = value.Value;
                }
            }
        }
    }

    public string EditPropertyKey
    {
        get => _editPropertyKey;
        set
        {
            if (SetField(ref _editPropertyKey, value))
            {
                RefreshAvailablePropertyValues();
            }
        }
    }

    public string EditPropertyValue { get => _editPropertyValue; set => SetField(ref _editPropertyValue, value); }
    public string StatusMessage { get => _statusMessage; private set => SetField(ref _statusMessage, value); }

    public ICommand RefreshAssetsCommand { get; }
    public ICommand SelectExtensionFilterCommand { get; }
    public ICommand ZoomInCommand { get; }
    public ICommand ZoomOutCommand { get; }
    public ICommand ResetViewCommand { get; }
    public ICommand SearchNodesCommand { get; }
    public ICommand ValidateGraphCommand { get; }
    public ICommand SaveToWorkspaceCommand { get; }
    public ICommand PrimarySaveCommand { get; }
    public ICommand UndoCommand { get; }
    public ICommand RedoCommand { get; }
    public ICommand ToggleAssetListCommand { get; }
    public ICommand ToggleInspectorCommand { get; }
    public ICommand ToggleMiniMapCommand { get; }
    public ICommand ToggleInGamePreviewCommand { get; }
    public ICommand ToggleAlignmentGuidesCommand { get; }
    public ICommand ToggleAtlasPreviewModeCommand { get; }
    public ICommand FindPassiveUsagesCommand { get; }
    public ICommand AddNodeAtContextCommand { get; }
    public ICommand ConnectContextToSelectedCommand { get; }
    public ICommand DisconnectContextFromSelectedCommand { get; }
    public ICommand DisconnectContextEdgeCommand { get; }
    public ICommand ResetContextNodePositionCommand { get; }
    public ICommand DeleteContextNodeCommand { get; }
    public ICommand RestoreRevisionCommand { get; }
    public ICommand ResetToDefaultCommand { get; }
    public ICommand JumpToPassiveSkillsCommand { get; }
    public ICommand AddPassiveStatCommand { get; }
    public ICommand SavePassiveEffectCommand { get; }
    public ICommand ResetPassiveSkillsToDefaultCommand { get; }
    public ICommand RestartServerCommand { get; }
    public ICommand AddNodeCommand { get; }
    public ICommand AddGroupCommand { get; }
    public ICommand SyncServerPassiveNowCommand { get; }
    public ICommand ConnectSelectedNodeCommand { get; }
    public ICommand ApplyNodePropertyCommand { get; }

    private void ExecuteLocalUndo()
    {
        AssetOperationResult<UndoRedoResult> res = _assets.Undo();
        if (res.Ok && res.Data is not null)
        {
            ReloadCurrentGraphPreservingView();
            if (IsPsgLoaded && SelectedGraphAsset is not null)
            {
                TrySyncPsgToServerDb(SelectedGraphAsset.VirtualPath);
            }
            _onTransactionChanged();
            (UndoCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (RedoCommand as RelayCommand)?.RaiseCanExecuteChanged();
            StatusMessage = $"Undid {res.Data.TransactionId} ({res.Data.Description}).";
        }
        else
        {
            StatusMessage = $"Undo failed: {res.ErrorMessage}";
        }
    }

    private void ExecuteLocalRedo()
    {
        AssetOperationResult<UndoRedoResult> res = _assets.Redo();
        if (res.Ok && res.Data is not null)
        {
            ReloadCurrentGraphPreservingView();
            if (IsPsgLoaded && SelectedGraphAsset is not null)
            {
                TrySyncPsgToServerDb(SelectedGraphAsset.VirtualPath);
            }
            _onTransactionChanged();
            (UndoCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (RedoCommand as RelayCommand)?.RaiseCanExecuteChanged();
            StatusMessage = $"Redid {res.Data.TransactionId} ({res.Data.Description}).";
        }
        else
        {
            StatusMessage = $"Redo failed: {res.ErrorMessage}";
        }
    }

    public void UpdateViewportSize(double width, double height)
    {
        if (width > 32 && height > 32)
        {
            _viewportWidth = width;
            _viewportHeight = height;
        }
    }

    public void RefreshGraphAssets()
    {
        string? search = string.IsNullOrWhiteSpace(AssetSearchQuery) ? null : AssetSearchQuery.Trim();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<WorkspaceFileEntry>();

        if (IsFilterAll || IsFilterPsg)
        {
            // Always include ALL .psg files first so large art/**/*.mat / .fxgraph sets never truncate trees,
            // and pin the main Passive Tree and Atlas Passive Tree at the top ahead of alternate graphs.
            var psgEntries = new List<WorkspaceFileEntry>();
            foreach (WorkspaceFileEntry entry in _assets.Workspace.ListFilesByExtensions(PsgOnlyExtensions, limit: 5000, pathContains: search))
            {
                if (seen.Add(entry.VirtualPath))
                {
                    psgEntries.Add(entry);
                }
            }

            psgEntries.Sort(static (a, b) =>
            {
                int rankCmp = GetPsgPriorityRank(a.VirtualPath).CompareTo(GetPsgPriorityRank(b.VirtualPath));
                return rankCmp != 0
                    ? rankCmp
                    : string.Compare(a.VirtualPath, b.VirtualPath, StringComparison.OrdinalIgnoreCase);
            });

            entries.AddRange(psgEntries);
        }

        if (IsFilterAll)
        {
            foreach (WorkspaceFileEntry entry in _assets.Workspace.ListFilesByExtensions(NonPsgGraphExtensions, limit: int.MaxValue, pathContains: search))
            {
                if (seen.Add(entry.VirtualPath))
                {
                    entries.Add(entry);
                }
            }
        }
        else if (!IsFilterPsg)
        {
            var singleExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ActiveExtensionFilter };
            foreach (WorkspaceFileEntry entry in _assets.Workspace.ListFilesByExtensions(singleExt, limit: int.MaxValue, pathContains: search))
            {
                if (seen.Add(entry.VirtualPath))
                {
                    entries.Add(entry);
                }
            }
        }

        GraphAssets.Clear();
        foreach (WorkspaceFileEntry entry in entries)
        {
            GraphAssets.Add(entry);
        }

        if (GraphAssets.Count > 0)
        {
            WorkspaceFileEntry? keep = SelectedGraphAsset is null
                ? null
                : GraphAssets.FirstOrDefault(a => string.Equals(a.VirtualPath, SelectedGraphAsset.VirtualPath, StringComparison.OrdinalIgnoreCase));
            if (keep is null)
            {
                SelectedGraphAsset = GraphAssets[0];
            }
        }
        else
        {
            SelectedGraphAsset = null;
            StatusMessage = string.IsNullOrWhiteSpace(search)
                ? $"No graph assets matching '{ActiveExtensionFilter}' found in workspace or bundles."
                : $"No graph assets matching '{search}' ({ActiveExtensionFilter}).";
        }
    }

    private static int GetPsgPriorityRank(string virtualPath)
    {
        string norm = (virtualPath ?? string.Empty).Trim().Replace('\\', '/');
        if (string.Equals(norm, "metadata/passiveskillgraph.psg", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (string.Equals(norm, "metadata/atlasskillgraphs/atlasskillgraph.psg", StringComparison.OrdinalIgnoreCase)
            || string.Equals(norm, "metadata/atlasskillgraph.psg", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return 2;
    }

    public void OpenPassiveTreesDefault()
    {
        bool alreadyPsg = SelectedGraphAsset is not null
            && string.Equals(Path.GetExtension(SelectedGraphAsset.VirtualPath), ".psg", StringComparison.OrdinalIgnoreCase);

        ActiveExtensionFilter = ".psg";

        if (!alreadyPsg)
        {
            WorkspaceFileEntry? passiveTree = GraphAssets.FirstOrDefault(
                a => string.Equals(a.VirtualPath, "metadata/passiveskillgraph.psg", StringComparison.OrdinalIgnoreCase));
            if (passiveTree is not null)
            {
                SelectedGraphAsset = passiveTree;
            }
            else if (GraphAssets.Count > 0)
            {
                SelectedGraphAsset = GraphAssets[0];
            }
        }
    }

    public void LoadGraphByPath(string virtualPath)
    {
        string canonical = _assets.Workspace.NormalizeVirtualPath(virtualPath);
        WorkspaceFileEntry? match = GraphAssets.FirstOrDefault(
            e => string.Equals(e.VirtualPath, canonical, StringComparison.OrdinalIgnoreCase));
        WorkspaceFileEntry target = match ?? new WorkspaceFileEntry(
            canonical,
            _assets.Workspace.WorkspaceFileExists(canonical) ? "workspace" : "stock",
            -1,
            Path.GetExtension(canonical));
        bool sameValue = Equals(_selectedGraphAsset, target);
        SelectedGraphAsset = target;
        if (sameValue)
        {
            LoadSelectedGraph();
        }
    }

    public void ReloadCurrentGraphPreservingView(string? preferredSelectedNodeId = null)
    {
        if (SelectedGraphAsset is null)
        {
            return;
        }

        string? prevSelectedId = !string.IsNullOrEmpty(preferredSelectedNodeId)
            ? preferredSelectedNodeId
            : SelectedNode?.Id;
        try
        {
            if (IsPsgLoaded || string.Equals(Path.GetExtension(SelectedGraphAsset.VirtualPath), ".psg", StringComparison.OrdinalIgnoreCase))
            {
                _assets.Graph.InvalidatePassiveSkillMetadataCache();
            }

            GraphDocumentResult doc = _assets.Graph.Inspect(SelectedGraphAsset.VirtualPath);
            ApplyDocument(doc);
            if (!string.IsNullOrEmpty(prevSelectedId))
            {
                SelectNode(prevSelectedId);
            }

            RefreshRevisions();
            NotifyPassiveSkillsResetState();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to reload graph: {ex.Message}";
        }
    }

    public void LoadSelectedGraph()
    {
        Nodes.Clear();
        Edges.Clear();
        Groups.Clear();
        PsgOrbits = [];
        Diagnostics.Clear();
        _searchMatches.Clear();
        _searchMatchIndex = -1;
        _lastNodeSearchQuery = string.Empty;
        NodeSearchQuery = string.Empty;
        SearchStatusText = string.Empty;
        SelectedNode = null;
        SelectedEdge = null;
        _atlasPreviewModeOverride = null;
        CloseQuickAdd();
        LoadedFormat = string.Empty;

        if (SelectedGraphAsset is null)
        {
            RefreshRevisions();
            VisualChanged?.Invoke(this, EventArgs.Empty);
            StatusMessage = "Select a graph asset (.psg, .mat, .fxgraph, .dgr, .tgr).";
            return;
        }

        try
        {
            GraphDocumentResult doc = _assets.Graph.Inspect(SelectedGraphAsset.VirtualPath);
            ApplyDocument(doc);
            RefreshRevisions();
            GraphLoaded?.Invoke(this, EventArgs.Empty);
            StatusMessage = $"Loaded '{doc.VirtualPath}' ({doc.Format}): {doc.Nodes.Count:N0} node(s), {doc.Edges.Count:N0} edge(s).";
        }
        catch (Exception ex)
        {
            RefreshRevisions();
            OnPropertyChanged(nameof(HasNoNodes));
            OnPropertyChanged(nameof(GraphStatsText));
            VisualChanged?.Invoke(this, EventArgs.Empty);
            StatusMessage = $"Failed to load graph: {ex.Message}";
        }
    }

    public void PanBy(double dx, double dy)
    {
        if (!double.IsFinite(dx) || !double.IsFinite(dy))
        {
            return;
        }

        PanX += dx;
        PanY += dy;
    }

    public void PanToWorldPoint(double worldX, double worldY)
    {
        if (!double.IsFinite(worldX) || !double.IsFinite(worldY))
        {
            return;
        }

        PanX = Math.Round((_viewportWidth / 2.0) - (worldX * Zoom), 1);
        PanY = Math.Round((_viewportHeight / 2.0) - (worldY * Zoom), 1);
        VisualChanged?.Invoke(this, EventArgs.Empty);
    }

    public void FrameSelectionCurrentViewport(double padding = 64.0)
        => FrameSelection(_viewportWidth, _viewportHeight, padding);

    public void FrameSelection(double viewportWidth, double viewportHeight, double padding = 64.0)
    {
        UpdateViewportSize(viewportWidth, viewportHeight);
        if (Nodes.Count == 0 || viewportWidth <= 0 || viewportHeight <= 0)
        {
            ResetView();
            return;
        }

        List<GraphNodeViewModel> targets = Nodes.Where(static n => n.IsSelected).ToList();
        if (targets.Count == 0)
        {
            FitToView(viewportWidth, viewportHeight, padding);
            return;
        }

        if (targets.Count == 1)
        {
            double desiredZoom = IsPsgLoaded ? Math.Clamp(Math.Max(Zoom, 0.72), MinZoom, 1.25) : Math.Clamp(Math.Max(Zoom, 0.9), MinZoom, 1.4);
            CenterOnNode(targets[0], desiredZoom);
            return;
        }

        double minX;
        double minY;
        double maxX;
        double maxY;
        if (IsPsgLoaded)
        {
            const double nodePad = 64.0;
            minX = targets.Min(static n => n.X) - nodePad;
            minY = targets.Min(static n => n.Y) - nodePad;
            maxX = targets.Max(static n => n.X) + nodePad;
            maxY = targets.Max(static n => n.Y) + nodePad;
        }
        else if (IsSpatialGraphLoaded)
        {
            minX = targets.Min(static n => n.X);
            minY = targets.Min(static n => n.Y);
            maxX = targets.Max(static n => n.X + SpatialCardWidth);
            maxY = targets.Max(static n => n.Y + SpatialCardHeight);
        }
        else
        {
            minX = targets.Min(static n => n.X);
            minY = targets.Min(static n => n.Y);
            maxX = targets.Max(static n => n.X + NodeWidth);
            maxY = targets.Max(static n => n.Y + NodeHeight);
        }

        double contentW = Math.Max(120.0, maxX - minX);
        double contentH = Math.Max(120.0, maxY - minY);
        double availW = Math.Max(100.0, viewportWidth - (padding * 2.0));
        double availH = Math.Max(100.0, viewportHeight - (padding * 2.0));

        double fitZoom = Math.Clamp(Math.Min(availW / contentW, availH / contentH), MinZoom, 1.5);
        Zoom = Math.Round(fitZoom, 4);

        double scaledW = contentW * Zoom;
        double scaledH = contentH * Zoom;
        PanX = Math.Round(((viewportWidth - scaledW) / 2.0) - (minX * Zoom), 1);
        PanY = Math.Round(((viewportHeight - scaledH) / 2.0) - (minY * Zoom), 1);
        VisualChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ZoomAt(double viewportX, double viewportY, double factor)
    {
        if (!double.IsFinite(viewportX) || !double.IsFinite(viewportY) || !double.IsFinite(factor) || factor <= 0.0)
        {
            return;
        }

        double oldZoom = Zoom;
        double newZoom = Math.Clamp(oldZoom * factor, MinZoom, MaxZoom);
        if (Math.Abs(newZoom - oldZoom) < 1e-9)
        {
            return;
        }

        double worldX = (viewportX - PanX) / oldZoom;
        double worldY = (viewportY - PanY) / oldZoom;
        Zoom = newZoom;
        PanX = viewportX - (worldX * newZoom);
        PanY = viewportY - (worldY * newZoom);
    }

    public void ResetView()
    {
        PanX = 0;
        PanY = 0;
        Zoom = 1.0;
    }

    public void FitToCurrentViewport(double padding = 48.0)
        => FitToView(_viewportWidth, _viewportHeight, padding);

    public void FitToView(double viewportWidth, double viewportHeight, double padding = 48.0)
    {
        UpdateViewportSize(viewportWidth, viewportHeight);
        if (Nodes.Count == 0 || viewportWidth <= 0 || viewportHeight <= 0)
        {
            ResetView();
            return;
        }

        double minX;
        double minY;
        double maxX;
        double maxY;
        if (IsPsgLoaded)
        {
            const double nodePad = 64.0;
            minX = Nodes.Min(static n => n.X) - nodePad;
            minY = Nodes.Min(static n => n.Y) - nodePad;
            maxX = Nodes.Max(static n => n.X) + nodePad;
            maxY = Nodes.Max(static n => n.Y) + nodePad;
        }
        else if (IsSpatialGraphLoaded)
        {
            minX = Nodes.Min(static n => n.X);
            minY = Nodes.Min(static n => n.Y);
            maxX = Nodes.Max(static n => n.X + SpatialCardWidth);
            maxY = Nodes.Max(static n => n.Y + SpatialCardHeight);
        }
        else
        {
            minX = Nodes.Min(static n => n.X);
            minY = Nodes.Min(static n => n.Y);
            maxX = Nodes.Max(static n => n.X + NodeWidth);
            maxY = Nodes.Max(static n => n.Y + NodeHeight);
        }

        double contentW = Math.Max(120.0, maxX - minX);
        double contentH = Math.Max(120.0, maxY - minY);
        double availW = Math.Max(100.0, viewportWidth - (padding * 2.0));
        double availH = Math.Max(100.0, viewportHeight - (padding * 2.0));

        double fitZoom = Math.Clamp(Math.Min(availW / contentW, availH / contentH), MinZoom, 1.5);
        Zoom = Math.Round(fitZoom, 4);

        double scaledW = contentW * Zoom;
        double scaledH = contentH * Zoom;
        PanX = Math.Round(((viewportWidth - scaledW) / 2.0) - (minX * Zoom), 1);
        PanY = Math.Round(((viewportHeight - scaledH) / 2.0) - (minY * Zoom), 1);
    }

    public void CenterOnNode(GraphNodeViewModel node, double? targetZoom = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (targetZoom.HasValue)
        {
            Zoom = Math.Clamp(targetZoom.Value, MinZoom, MaxZoom);
        }

        double cx = IsPsgLoaded
            ? node.X
            : IsSpatialGraphLoaded
                ? node.X + (SpatialCardWidth / 2.0)
                : node.X + NodeCenterOffsetX;
        double cy = IsPsgLoaded
            ? node.Y
            : IsSpatialGraphLoaded
                ? node.Y + (SpatialCardHeight / 2.0)
                : node.Y + NodeCenterOffsetY;
        PanX = Math.Round((_viewportWidth / 2.0) - (cx * Zoom), 1);
        PanY = Math.Round((_viewportHeight / 2.0) - (cy * Zoom), 1);
        VisualChanged?.Invoke(this, EventArgs.Empty);
    }

    public GraphNodeViewModel? SearchNodes(string? query = null)
    {
        string q = (query ?? NodeSearchQuery ?? string.Empty).Trim();
        if (query is not null)
        {
            NodeSearchQuery = q;
        }

        if (string.IsNullOrEmpty(q))
        {
            ClearSearchHighlights();
            SearchStatusText = string.Empty;
            return null;
        }

        // If repeating the same query, cycle through existing matches.
        if (string.Equals(q, _lastNodeSearchQuery, StringComparison.OrdinalIgnoreCase) && _searchMatches.Count > 0)
        {
            _searchMatchIndex = (_searchMatchIndex + 1) % _searchMatches.Count;
            GraphNodeViewModel next = _searchMatches[_searchMatchIndex];
            SelectAndFocusSearchMatch(next);
            return next;
        }

        ClearSearchHighlights();
        _lastNodeSearchQuery = q;

        var scored = new List<(int Score, GraphNodeViewModel Node)>();
        foreach (GraphNodeViewModel node in Nodes)
        {
            int score = ScoreNodeMatch(node, q);
            if (score > 0)
            {
                node.IsSearchMatch = true;
                scored.Add((score, node));
            }
        }

        scored.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : string.Compare(a.Node.Id, b.Node.Id, StringComparison.OrdinalIgnoreCase);
        });

        foreach ((_, GraphNodeViewModel n) in scored)
        {
            _searchMatches.Add(n);
        }

        if (_searchMatches.Count == 0)
        {
            SearchStatusText = $"No match for '{q}'";
            StatusMessage = $"No node matched '{q}' in '{SelectedGraphAsset?.VirtualPath}'.";
            VisualChanged?.Invoke(this, EventArgs.Empty);
            return null;
        }

        _searchMatchIndex = 0;
        GraphNodeViewModel first = _searchMatches[0];
        SelectAndFocusSearchMatch(first);
        return first;
    }

    private void SelectAndFocusSearchMatch(GraphNodeViewModel match)
    {
        SelectedNode = match;
        double desiredZoom = IsPsgLoaded ? Math.Max(Zoom, 0.72) : Math.Max(Zoom, 0.9);
        CenterOnNode(match, desiredZoom);
        SearchStatusText = $"{_searchMatchIndex + 1}/{_searchMatches.Count}";
        StatusMessage = $"Found '{match.Label}' (#{match.Id}) — match {_searchMatchIndex + 1} of {_searchMatches.Count}.";
    }

    private void ClearSearchHighlights()
    {
        foreach (GraphNodeViewModel node in _searchMatches)
        {
            node.IsSearchMatch = false;
        }

        _searchMatches.Clear();
        _searchMatchIndex = -1;
        _lastNodeSearchQuery = string.Empty;
    }

    private static int ScoreNodeMatch(GraphNodeViewModel node, string query)
    {
        if (string.Equals(node.Id, query, StringComparison.OrdinalIgnoreCase))
        {
            return 100;
        }

        if (string.Equals(node.Label, query, StringComparison.OrdinalIgnoreCase))
        {
            return 90;
        }

        if (node.Label.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 75;
        }

        if (node.Label.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return 60;
        }

        if (node.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return 50;
        }

        foreach (GraphPropertyItem prop in node.Properties)
        {
            if (prop.Value.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return 30;
            }
        }

        return 0;
    }

    public void ValidateCurrentGraph()
    {
        if (SelectedGraphAsset is null)
        {
            StatusMessage = "Select a graph asset to validate.";
            return;
        }

        try
        {
            Diagnostics.Clear();
            string path = SelectedGraphAsset.VirtualPath;
            if (IsPsgLoaded)
            {
                PsgValidateResult res = _assets.Psg.Validate(path);
                foreach (EditorDiagnostic d in res.Diagnostics)
                {
                    Diagnostics.Add(d);
                }

                StatusMessage = res.Valid
                    ? $"VALID PSG '{path}': {res.GroupCount:N0} group(s), {res.NodeCount:N0} node(s), {res.EdgeCount:N0} edge(s), {res.RootCount} root(s), 0 error(s)."
                    : $"INVALID PSG '{path}': {res.Diagnostics.Count} diagnostic(s).";
            }
            else
            {
                AssetValidateResult res = _assets.ValidateAsset(path);
                foreach (EditorDiagnostic d in res.Diagnostics)
                {
                    Diagnostics.Add(d);
                }

                StatusMessage = res.Valid
                    ? $"VALID {res.Format.ToUpperInvariant()} '{path}': 0 error(s)."
                    : $"INVALID {res.Format.ToUpperInvariant()} '{path}': {res.Diagnostics.Count} diagnostic(s).";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Validation error: {ex.Message}";
        }
    }

    public void SaveToWorkspace()
    {
        if (SelectedGraphAsset is null)
        {
            StatusMessage = "Select a graph asset to save.";
            return;
        }

        if (!_assets.Workspace.AllowWrites)
        {
            StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to save to workspace.";
            return;
        }

        try
        {
            string path = SelectedGraphAsset.VirtualPath;
            if (IsPsgLoaded)
            {
                byte[] bytes = _assets.Workspace.ReadBytes(path, out _);
                PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(bytes, path);
                if (_assets.Workspace.WorkspaceFileExists(path))
                {
                    byte[] diskBytes = File.ReadAllBytes(_assets.Workspace.ResolveWorkspaceFullPath(path));
                    if (diskBytes.AsSpan().SequenceEqual(bytes))
                    {
                        ServerPassiveGraphSyncResult? existingSync = TrySyncPsgToServerDb(path, doc, bytes);
                        StatusMessage = existingSync switch
                        {
                            { Synced: true } =>
                                $"Saved (already up to date) & synced passive graph '{existingSync.GraphName}' ({existingSync.NodesWritten:N0} nodes) to server client.db — click Restart Server & Restart Client to test.",
                            { Attempted: true, Synced: false } =>
                                $"Saved (already up to date); server client.db graph sync failed: {existingSync.Message}",
                            _ =>
                                $"Saved (already up to date) — '{path}' has no file changes to commit.",
                        };
                        return;
                    }
                }

                AssetOperationResult<PsgInspectResult> res = _assets.Psg.Save(path, doc, "psg_save_workspace");
                if (res.Ok)
                {
                    UpdateSelectedAssetSource("workspace");
                    ServerPassiveGraphSyncResult? graphSync = TrySyncPsgToServerDb(path, doc, bytes);
                    RefreshRevisions();
                    NotifyPassiveSkillsResetState();
                    _onTransactionChanged();
                    StatusMessage = graphSync switch
                    {
                        { Synced: true } =>
                            $"Saved & synced passive graph '{graphSync.GraphName}' ({graphSync.NodesWritten:N0} nodes) to server client.db — click Restart Server & Restart Client to test.",
                        { Attempted: true, Synced: false } =>
                            $"Saved '{path}' to workspace ({res.TransactionId}), but server client.db graph sync failed: {graphSync.Message}",
                        _ =>
                            $"Saved '{path}' to workspace ({res.TransactionId}).",
                    };
                }
                else
                {
                    StatusMessage = $"Save failed: {res.ErrorMessage}";
                }
            }
            else
            {
                byte[] bytes = _assets.Workspace.ReadBytes(path, out _);
                if (_assets.Workspace.WorkspaceFileExists(path))
                {
                    byte[] diskBytes = File.ReadAllBytes(_assets.Workspace.ResolveWorkspaceFullPath(path));
                    if (diskBytes.AsSpan().SequenceEqual(bytes))
                    {
                        StatusMessage = $"Saved (already up to date) — '{path}' has no file changes to commit.";
                        return;
                    }
                }

                AssetOperationResult<AssetReadResult> res = _assets.PatchAsset(
                    path,
                    new AssetPatchRequest(Base64: Convert.ToBase64String(bytes)));
                if (res.Ok)
                {
                    UpdateSelectedAssetSource("workspace");
                    RefreshRevisions();
                    _onTransactionChanged();
                    StatusMessage = $"Saved '{path}' to workspace ({res.TransactionId}).";
                }
                else
                {
                    StatusMessage = $"Save failed: {res.ErrorMessage}";
                }
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Save error: {ex.Message}";
        }
    }

    public void RefreshRevisions()
    {
        Revisions.Clear();
        if (SelectedGraphAsset is not null)
        {
            try
            {
                foreach (RevisionEntry entry in _assets.Revisions.ListRevisions(SelectedGraphAsset.VirtualPath))
                {
                    Revisions.Add(entry);
                }
            }
            catch
            {
                // Ignore invalid/unreadable history paths during refresh.
            }
        }

        SelectedRevision = Revisions.Count > 0 ? Revisions[0] : null;
        OnPropertyChanged(nameof(HasRevisions));
        OnPropertyChanged(nameof(CanRestoreRevision));
        OnPropertyChanged(nameof(CanResetToDefault));
        _restoreRevisionCommand.RaiseCanExecuteChanged();
        _resetToDefaultCommand.RaiseCanExecuteChanged();
    }

    public void RestoreSelectedRevision()
    {
        if (SelectedGraphAsset is null || SelectedRevision is null)
        {
            StatusMessage = "Select a saved revision from History to restore.";
            return;
        }

        if (!_assets.Workspace.AllowWrites)
        {
            StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to restore revisions.";
            return;
        }

        string? previousNodeId = SelectedNode?.Id;
        try
        {
            string path = SelectedGraphAsset.VirtualPath;
            string targetId = SelectedRevision.Id;
            RestoreRevisionResult res = _assets.Revisions.RestoreRevision(path, targetId);
            UpdateSelectedAssetSource("workspace");
            ReloadCurrentGraphPreservingView(previousNodeId);
            ServerPassiveGraphSyncResult? graphSync = IsPsgLoaded ? TrySyncPsgToServerDb(path) : null;
            NotifyPassiveSkillsResetState();
            _onTransactionChanged();

            if (IsPsgLoaded)
            {
                bool live = _isLiveMode?.Invoke() ?? false;
                StatusMessage = graphSync is { Synced: true }
                    ? $"{res.Message} Synced passive graph '{graphSync.GraphName}' to server client.db — click Restart Server & Restart Client to apply."
                    : live
                        ? $"{res.Message} Live Mode: restart client to reload .psg in-game."
                        : $"{res.Message} Restart client if PoE is running to apply .psg changes.";
            }
            else
            {
                StatusMessage = res.Message;
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Restore revision error: {ex.Message}";
        }
    }

    public void ResetToDefault()
    {
        if (SelectedGraphAsset is null)
        {
            StatusMessage = "Select a graph asset to reset.";
            return;
        }

        if (!_assets.Workspace.AllowWrites)
        {
            StatusMessage = $"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to reset to stock default.";
            return;
        }

        string? previousNodeId = SelectedNode?.Id;
        try
        {
            string path = SelectedGraphAsset.VirtualPath;
            bool isPsg = IsPsgLoaded;

            ResetToStockResult res = _assets.Revisions.ResetToStockDefault(path);
            ResetToStockResult? passiveRes = null;
            ServerPassiveResetResult? serverReset = null;
            ServerPassiveResetResult? serverGraphReset = null;

            if (isPsg)
            {
                if (_assets.Revisions.CanResetToStock(DataTableService.PassiveSkillsDatPath))
                {
                    passiveRes = _assets.Revisions.ResetToStockDefault(DataTableService.PassiveSkillsDatPath);
                }

                if (_serverPassiveSync is { IsConfigured: true })
                {
                    if (_serverPassiveSync.HasGraphBackup(path))
                    {
                        serverGraphReset = _serverPassiveSync.RestoreStockGraph(path);
                    }

                    if (_serverPassiveSync.HasPassiveRowBackups)
                    {
                        serverReset = _serverPassiveSync.RestoreStockRows();
                    }
                }
            }

            bool psgReset = res.ResetPerformed;
            bool passiveReset = passiveRes is { ResetPerformed: true };
            bool serverRestored = serverReset is { Restored: true, RowsRestored: > 0 };
            bool serverGraphRestored = serverGraphReset is { Restored: true, RowsRestored: > 0 };

            if (!psgReset && !passiveReset && !serverRestored && !serverGraphRestored)
            {
                RefreshRevisions();
                NotifyPassiveSkillsResetState();
                StatusMessage = serverGraphReset is { Restored: false }
                    ? $"{res.Message} {serverGraphReset.Message}"
                    : serverReset is { Restored: false }
                        ? $"{res.Message} {serverReset.Message}"
                        : res.Message;
                return;
            }

            if (psgReset)
            {
                UpdateSelectedAssetSource("stock");
            }

            if (isPsg && (passiveReset || serverRestored || serverGraphRestored))
            {
                _assets.Graph.InvalidatePassiveSkillMetadataCache();
            }

            ReloadCurrentGraphPreservingView(previousNodeId);
            _onTransactionChanged();
            NotifyPassiveSkillsResetState();

            if (isPsg)
            {
                bool live = _isLiveMode?.Invoke() ?? false;
                var resetParts = new List<string>(4);
                if (psgReset)
                {
                    resetParts.Add($"'{path}'");
                }

                if (passiveReset)
                {
                    resetParts.Add("PassiveSkills.datc64");
                }

                if (serverGraphRestored && serverGraphReset is not null)
                {
                    resetParts.Add($"server {ServerDbDisplayName} graph ({serverGraphReset.RowsRestored:N0} nodes)");
                }

                if (serverRestored && serverReset is not null)
                {
                    resetParts.Add($"server {ServerDbDisplayName} ({serverReset.RowsRestored} row(s))");
                }

                string summary = psgReset && !passiveReset && !serverRestored && !serverGraphRestored
                    ? res.Message
                    : $"Reset {string.Join(" + ", resetParts)} to stock default.";

                string warning = serverGraphReset is { Restored: false }
                    ? $" Warning: {serverGraphReset.Message}"
                    : serverReset is { Restored: false }
                        ? $" Warning: {serverReset.Message}"
                        : string.Empty;
                string restartNote = (serverRestored || serverGraphRestored)
                    ? "Restart Server + Client to apply in-game."
                    : live
                        ? "Live Mode: restart client (click Restart Client) to reload stock assets in-game."
                        : "Restart client if PoE is running to reload stock assets.";

                string finalMessage = $"{summary}{warning} {restartNote}";
                if (passiveReset || serverRestored || serverGraphRestored)
                {
                    SetPassiveEffectStatus(finalMessage);
                }
                else
                {
                    StatusMessage = finalMessage;
                }
            }
            else
            {
                StatusMessage = res.Message;
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Reset to default error: {ex.Message}";
        }
    }

    private ServerPassiveGraphSyncResult? TrySyncPsgToServerDb(
        string virtualPath,
        PassiveSkillGraphDocument? parsedDoc = null,
        byte[]? rawBytes = null)
    {
        if (_serverPassiveSync is not { IsConfigured: true }
            || string.IsNullOrWhiteSpace(virtualPath)
            || !virtualPath.EndsWith(".psg", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            byte[] bytes = rawBytes ?? _assets.Workspace.ReadBytes(virtualPath, out _);
            PassiveSkillGraphDocument doc = parsedDoc ?? PassiveSkillGraphCodec.Instance.Parse(bytes, virtualPath);
            return _serverPassiveSync.SyncGraphToServerDb(
                virtualPath,
                doc,
                bytes,
                id => _assets.Data.GetPassiveSkillEffect(id));
        }
        catch (Exception ex)
        {
            return new ServerPassiveGraphSyncResult(
                Attempted: true,
                Synced: false,
                GraphName: ServerPassiveSyncService.ResolveWellKnownGraphName(virtualPath),
                NodesWritten: 0,
                GroupsWritten: 0,
                Message: ex.Message);
        }
    }

    private void UpdateSelectedAssetSource(string newSource)
    {
        if (SelectedGraphAsset is null || string.Equals(SelectedGraphAsset.Source, newSource, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        WorkspaceFileEntry updated = SelectedGraphAsset with { Source = newSource };
        int idx = GraphAssets.IndexOf(SelectedGraphAsset);
        _suppressSelectedAssetLoad = true;
        try
        {
            _selectedGraphAsset = updated;
            if (idx >= 0)
            {
                GraphAssets[idx] = updated;
            }

            _selectedGraphAsset = updated;
            OnPropertyChanged(nameof(SelectedGraphAsset));
        }
        finally
        {
            _suppressSelectedAssetLoad = false;
        }
    }

    public void JumpToPassiveSkills()
    {
        if (!CanJumpToPassiveSkills || SelectedNode is null)
        {
            StatusMessage = "Select a .psg node first to jump to PassiveSkills.datc64.";
            return;
        }

        if (_onJumpToPassiveSkills is not null)
        {
            _onJumpToPassiveSkills(SelectedNode);
        }
        else
        {
            StatusMessage = $"PassiveSkills.datc64 lookup requested for node #{SelectedNode.Id} ({SelectedNode.Label}).";
        }
    }

    public void AddPassiveStat()
    {
        if (!HasPassiveEffect || _loadedPassiveEffect is null)
        {
            SetPassiveEffectStatus("Select a .psg node backed by PassiveSkills.datc64 first.");
            return;
        }

        if (PassiveStatEntries.Count >= MaxPassiveStatSlots)
        {
            SetPassiveEffectStatus($"Maximum {MaxPassiveStatSlots} stats per passive skill reached. Remove a stat before adding another.");
            return;
        }

        string statId = (NewStatIdInput ?? string.Empty).Trim();
        if (statId.Length == 0)
        {
            SetPassiveEffectStatus("Select or type a Stat ID from Stats.datc64.");
            return;
        }

        StatCatalogEntry? statEntry = _assets.Data.FindStatById(statId);
        if (statEntry is null)
        {
            SetPassiveEffectStatus($"Unknown stat ID '{statId}' (not found in Stats.datc64).");
            return;
        }

        string rawValue = (NewStatValueInput ?? string.Empty).Trim();
        if (!int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
        {
            SetPassiveEffectStatus($"Invalid stat value '{NewStatValueInput}'. Enter a 32-bit integer ({int.MinValue}..{int.MaxValue}).");
            return;
        }

        PassiveStatEntries.Add(new PassiveStatEntryViewModel(
            statEntry.Id,
            statEntry.Text,
            statEntry.RowIndex,
            value,
            RemovePassiveStat,
            RefreshPassiveTooltip));

        NewStatIdInput = string.Empty;
        NewStatValueInput = string.Empty;
        NotifyPassiveStatListChanged();
        RefreshPassiveTooltip();
        SetPassiveEffectStatus($"Added '{statEntry.Id} = {value}' (click Save Effect to persist).");
    }

    public void RemovePassiveStat(PassiveStatEntryViewModel entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (PassiveStatEntries.Remove(entry))
        {
            NotifyPassiveStatListChanged();
            RefreshPassiveTooltip();
            SetPassiveEffectStatus($"Removed '{entry.StatId}' (click Save Effect to persist).");
        }
    }

    public void SavePassiveEffect()
    {
        if (!HasPassiveEffect || _loadedPassiveEffect is null || SelectedNode is null)
        {
            SetPassiveEffectStatus("Select a .psg node backed by PassiveSkills.datc64 first.");
            return;
        }

        if (!_assets.Workspace.AllowWrites)
        {
            SetPassiveEffectStatus($"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to edit PassiveSkills.datc64.");
            return;
        }

        string newName = EditablePassiveName ?? string.Empty;
        if (newName.Contains('\0'))
        {
            SetPassiveEffectStatus("Invalid passive name: NUL characters are not allowed.");
            return;
        }

        if (PassiveStatEntries.Count > MaxPassiveStatSlots)
        {
            SetPassiveEffectStatus($"Passive skills support at most {MaxPassiveStatSlots} stats.");
            return;
        }

        var statEdits = new List<PassiveStatEditItem>(PassiveStatEntries.Count);
        foreach (PassiveStatEntryViewModel entry in PassiveStatEntries)
        {
            string raw = (entry.ValueText ?? string.Empty).Trim();
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int val))
            {
                SetPassiveEffectStatus($"Invalid value '{entry.ValueText}' for stat '{entry.StatId}'. Enter a 32-bit integer ({int.MinValue}..{int.MaxValue}).");
                return;
            }

            statEdits.Add(new PassiveStatEditItem(entry.StatId, val));
        }

        try
        {
            AssetOperationResult<PassiveSkillEffectInfo> res = _assets.Data.UpdatePassiveSkillEffect(
                new PassiveSkillEffectUpdateRequest(_loadedPassiveEffect.PassiveSkillGraphId, newName, statEdits));

            if (!res.Ok || res.Data is null)
            {
                SetPassiveEffectStatus($"Save effect failed: {res.ErrorMessage}");
                return;
            }

            _assets.Graph.InvalidatePassiveSkillMetadataCache();
            ApplyLoadedPassiveEffect(res.Data);
            UpdateSelectedNodeLabelFromPassiveEffect(res.Data);
            NotifyPassiveSkillsResetState();
            _onTransactionChanged();
            VisualChanged?.Invoke(this, EventArgs.Empty);

            if (_serverPassiveSync is { IsConfigured: true })
            {
                ServerPassiveSyncResult syncRes = _serverPassiveSync.SyncPassiveSkillEffect(res.Data);
                NotifyPassiveSkillsResetState();
                if (syncRes.Synced)
                {
                    SetPassiveEffectStatus($"Saved PassiveSkills.datc64 + synced server {ServerDbDisplayName}. Restart Server + Client to apply in-game.");
                }
                else
                {
                    SetPassiveEffectStatus($"Saved PassiveSkills.datc64 ({res.TransactionId}), but server DB sync failed: {syncRes.Message}");
                }
            }
            else
            {
                SetPassiveEffectStatus("Saved PassiveSkills.datc64 (client tooltip only — launch with --server-db / -Live to sync server stats).");
            }
        }
        catch (Exception ex)
        {
            SetPassiveEffectStatus($"Save effect error: {ex.Message}");
        }
    }

    public void ResetPassiveSkillsToDefault()
    {
        if (!_assets.Workspace.AllowWrites)
        {
            SetPassiveEffectStatus($"Write blocked ({EditorErrorCodes.ReadOnlyMode}): launch with --allow-writes to reset PassiveSkills.datc64.");
            return;
        }

        string? previousNodeId = SelectedNode?.Id;
        try
        {
            ResetToStockResult res = _assets.Revisions.ResetToStockDefault(DataTableService.PassiveSkillsDatPath);
            ServerPassiveResetResult? serverReset = _serverPassiveSync is { IsConfigured: true }
                ? _serverPassiveSync.RestoreStockRows()
                : null;

            if (!res.ResetPerformed && (serverReset is null || !serverReset.Restored || serverReset.RowsRestored == 0))
            {
                NotifyPassiveSkillsResetState();
                SetPassiveEffectStatus(serverReset is { Restored: false }
                    ? $"{res.Message} {serverReset.Message}"
                    : res.Message);
                return;
            }

            _assets.Graph.InvalidatePassiveSkillMetadataCache();
            ReloadCurrentGraphPreservingView(previousNodeId);
            _onTransactionChanged();
            NotifyPassiveSkillsResetState();

            if (serverReset is { Attempted: true })
            {
                string serverNote = serverReset.Restored
                    ? serverReset.RowsRestored > 0
                        ? $"Restored {serverReset.RowsRestored} stock row(s) in server game.db. Restart Server + Client to apply in-game."
                        : "Server game.db already at stock. Restart Client to reload stock PassiveSkills.datc64."
                    : $"Warning: {serverReset.Message}";
                SetPassiveEffectStatus($"{res.Message} {serverNote}");
            }
            else
            {
                bool live = _isLiveMode?.Invoke() ?? false;
                string restartNote = live
                    ? "Live Mode: restart client (click Restart Client) to reload stock PassiveSkills.datc64 in-game."
                    : "Restart client if PoE is running to reload stock PassiveSkills.datc64.";
                SetPassiveEffectStatus($"{res.Message} {restartNote}");
            }
        }
        catch (Exception ex)
        {
            SetPassiveEffectStatus($"Reset PassiveSkills.datc64 error: {ex.Message}");
        }
    }

    private void LoadSelectedPassiveEffect()
    {
        _loadedPassiveEffect = null;
        PassiveStatEntries.Clear();
        EditablePassiveName = string.Empty;
        PassiveEffectIdCaption = string.Empty;
        PassiveEffectRole = string.Empty;
        PassiveEffectUnavailableReason = string.Empty;
        PassiveEffectStatusMessage = string.Empty;
        NewStatIdInput = string.Empty;
        NewStatValueInput = string.Empty;

        if (!IsPsgLoaded || SelectedNode is null)
        {
            PassiveTooltip.Clear();
            NotifyPassiveEffectStateChanged();
            return;
        }

        if (!uint.TryParse(SelectedNode.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint graphId))
        {
            PassiveEffectUnavailableReason = $"Node '{SelectedNode.Id}' does not have a numeric PassiveSkillGraphId.";
            PassiveTooltip.Clear();
            NotifyPassiveEffectStateChanged();
            return;
        }

        try
        {
            PassiveSkillEffectInfo? info = _assets.Data.GetPassiveSkillEffect(graphId);
            if (info is null)
            {
                PassiveEffectUnavailableReason = _assets.Workspace.TryReadBytes(DataTableService.PassiveSkillsDatPath, out _, out _)
                    ? $"No PassiveSkills.datc64 row matches PassiveSkillGraphId {graphId}."
                    : "PassiveSkills.datc64 not found in workspace or stock bundles.";
                PassiveTooltip.Clear();
                NotifyPassiveEffectStateChanged();
                return;
            }

            ApplyLoadedPassiveEffect(info);
            RefreshFilteredStatIds();
        }
        catch (Exception ex)
        {
            PassiveEffectUnavailableReason = $"Unable to load PassiveSkills.datc64 row: {ex.Message}";
            NotifyPassiveEffectStateChanged();
        }
    }

    private void ApplyLoadedPassiveEffect(PassiveSkillEffectInfo info)
    {
        _loadedPassiveEffect = info;
        EditablePassiveName = info.Name;
        PassiveEffectIdCaption = string.IsNullOrWhiteSpace(info.Id)
            ? $"GraphId #{info.PassiveSkillGraphId} · Row #{info.RowIndex}"
            : $"{info.Id} · Row #{info.RowIndex}";
        PassiveEffectRole = SelectedNode is not null && string.Equals(SelectedNode.Kind, "psg_root", StringComparison.OrdinalIgnoreCase)
            ? "Root"
            : info.Role;

        PassiveStatEntries.Clear();
        foreach (PassiveStatValue stat in info.Stats)
        {
            PassiveStatEntries.Add(new PassiveStatEntryViewModel(
                stat.StatId,
                stat.StatText,
                stat.StatRowIndex,
                stat.Value,
                RemovePassiveStat,
                RefreshPassiveTooltip));
        }

        NotifyPassiveEffectStateChanged();
        RefreshPassiveTooltip();
    }

    public void RefreshPassiveTooltip()
    {
        if (_loadedPassiveEffect is null)
        {
            PassiveTooltip.Clear();
            return;
        }

        var pairs = new List<(string StatId, int Value)>(PassiveStatEntries.Count);
        foreach (PassiveStatEntryViewModel entry in PassiveStatEntries)
        {
            int val = int.TryParse((entry.ValueText ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                ? parsed
                : 0;
            pairs.Add((entry.StatId, val));
        }

        IReadOnlyList<string> formatted = _assets.StatDescriptions.FormatStats(pairs);
        string role = string.IsNullOrWhiteSpace(PassiveEffectRole) ? _loadedPassiveEffect.Role : PassiveEffectRole;
        PassiveTooltip.Update(
            EditablePassiveName,
            $"{role} Passive",
            role,
            formatted,
            footerNote: PassiveEffectIdCaption);
    }

    private void UpdateSelectedNodeLabelFromPassiveEffect(PassiveSkillEffectInfo info)
    {
        if (SelectedNode is null)
        {
            return;
        }

        bool isRoot = string.Equals(SelectedNode.Kind, "psg_root", StringComparison.OrdinalIgnoreCase);
        SelectedNode.Label = !string.IsNullOrWhiteSpace(info.Name)
            ? info.Name
            : !string.IsNullOrWhiteSpace(info.Id)
                ? info.Id
                : (isRoot ? $"Root #{SelectedNode.Id}" : $"Node #{SelectedNode.Id}");

        int propIdx = -1;
        for (int i = 0; i < SelectedNode.Properties.Count; i++)
        {
            if (string.Equals(SelectedNode.Properties[i].Key, "passiveName", StringComparison.OrdinalIgnoreCase))
            {
                propIdx = i;
                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(info.Name))
        {
            (bool isReadOnly, string? hint, string? tooltip, string? shortDesc) = GetPropertyInfo("psg", "passiveName");
            var updatedProp = new GraphPropertyItem("passiveName", info.Name, isReadOnly, hint, tooltip, shortDesc);
            if (propIdx >= 0)
            {
                SelectedNode.Properties[propIdx] = updatedProp;
            }
            else
            {
                SelectedNode.Properties.Add(updatedProp);
            }
        }
        else if (propIdx >= 0)
        {
            SelectedNode.Properties.RemoveAt(propIdx);
        }

        OnPropertyChanged(nameof(SelectedNodeSummary));
    }

    private void RefreshFilteredStatIds()
    {
        FilteredStatIds.Clear();
        FilteredStatSearchResults.Clear();
        IReadOnlyList<StatCatalogEntry> catalog = _assets.Data.ListStatsCatalog();
        IReadOnlyList<StatSearchResult> matches = _assets.StatDescriptions.SearchStats(StatSearchQuery, catalog, limit: 100);
        foreach (StatSearchResult match in matches)
        {
            FilteredStatIds.Add(match.StatId);
            FilteredStatSearchResults.Add(match);
        }
    }

    private void SetPassiveEffectStatus(string message)
    {
        PassiveEffectStatusMessage = message;
        StatusMessage = message;
    }

    private void NotifyPassiveEffectStateChanged()
    {
        OnPropertyChanged(nameof(ShowPassiveEffectSection));
        OnPropertyChanged(nameof(HasPassiveEffect));
        OnPropertyChanged(nameof(ShowPassiveEffectUnavailable));
        OnPropertyChanged(nameof(MaxPassiveStatSlots));
        NotifyPassiveStatListChanged();
        NotifyPassiveSkillsResetState();
    }

    private void NotifyPassiveStatListChanged()
    {
        OnPropertyChanged(nameof(HasNoPassiveStats));
        OnPropertyChanged(nameof(PassiveStatSlotsCaption));
        OnPropertyChanged(nameof(CanAddMorePassiveStats));
        OnPropertyChanged(nameof(IsPassiveStatSlotsFull));
    }

    private void NotifyPassiveSkillsResetState()
    {
        OnPropertyChanged(nameof(CanResetPassiveSkillsToDefault));
        _resetPassiveSkillsCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanResetToDefault));
        _resetToDefaultCommand.RaiseCanExecuteChanged();
    }

    public bool SelectNode(string nodeId)
    {
        GraphNodeViewModel? found = Nodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.OrdinalIgnoreCase));
        SelectedNode = found;
        return found is not null;
    }

    public void DragNodeTo(GraphNodeViewModel node, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!double.IsFinite(x) || !double.IsFinite(y))
        {
            return;
        }

        double nextX = Math.Round(x, 2);
        double nextY = Math.Round(y, 2);
        double dx = nextX - node.X;
        double dy = nextY - node.Y;
        node.X = nextX;
        node.Y = nextY;
        if (IsPsgLoaded && node.GroupIndex >= 0 && node.GroupIndex < Groups.Count && (dx != 0.0 || dy != 0.0))
        {
            // Moving a .psg node moves its parent group in world space; keep group art & sibling nodes aligned live.
            GraphGroupViewModel group = Groups[node.GroupIndex];
            group.X = Math.Round(group.X + dx, 2);
            group.Y = Math.Round(group.Y + dy, 2);
            for (int i = 0; i < Nodes.Count; i++)
            {
                GraphNodeViewModel sibling = Nodes[i];
                if (!ReferenceEquals(sibling, node) && sibling.GroupIndex == node.GroupIndex)
                {
                    sibling.X = Math.Round(sibling.X + dx, 2);
                    sibling.Y = Math.Round(sibling.Y + dy, 2);
                    SyncEdgesForNode(sibling);
                }
            }
        }
        else if (IsSpatialGraphLoaded && _spatialDisplayScale > 0)
        {
            node.RawX = Math.Round(_spatialOriginX + ((node.X - node.SpatialRelaxOffsetX) / _spatialDisplayScale));
            node.RawY = Math.Round(_spatialOriginY + ((node.Y - node.SpatialRelaxOffsetY) / _spatialDisplayScale));
        }

        SyncEdgesForNode(node);
        if (ReferenceEquals(node, SelectedNode))
        {
            OnPropertyChanged(nameof(SelectedNodeSummary));
        }

        VisualChanged?.Invoke(this, EventArgs.Empty);
    }

    public void CommitNodeMove(GraphNodeViewModel node)
    {
        if (SelectedGraphAsset is null)
        {
            return;
        }

        string prevId = node.Id;
        double commitX = node.X;
        double commitY = node.Y;
        if (IsSpatialGraphLoaded && _spatialDisplayScale > 0)
        {
            double rawX = Math.Round(_spatialOriginX + ((node.X - node.SpatialRelaxOffsetX) / _spatialDisplayScale));
            double rawY = Math.Round(_spatialOriginY + ((node.Y - node.SpatialRelaxOffsetY) / _spatialDisplayScale));
            commitX = rawX;
            commitY = rawY;
        }

        try
        {
            AssetOperationResult<GraphDocumentResult> res = _assets.Graph.Edit(
                SelectedGraphAsset.VirtualPath,
                new GraphEditRequest("move_node", NodeId: node.Id, X: commitX, Y: commitY));

            if (res.Ok && res.Data is not null)
            {
                ApplyDocument(res.Data);
                SelectNode(prevId);
                UpdateSelectedAssetSource("workspace");
                if (IsPsgLoaded)
                {
                    TrySyncPsgToServerDb(SelectedGraphAsset.VirtualPath);
                }
                RefreshRevisions();
                _onTransactionChanged();
                StatusMessage = IsSpatialGraphLoaded && SelectedNode is { HasRawCoords: true }
                    ? $"Moved node '{prevId}' to ({SelectedNode.RawX:0}, {SelectedNode.RawY:0})."
                    : $"Moved node '{prevId}' to ({node.X:0.#}, {node.Y:0.#}).";
            }
            else
            {
                string err = $"Move node failed: {res.ErrorMessage}";
                LoadSelectedGraph();
                SelectNode(prevId);
                StatusMessage = err;
            }
        }
        catch (Exception ex)
        {
            string err = $"Move node error: {ex.Message}";
            LoadSelectedGraph();
            SelectNode(prevId);
            StatusMessage = err;
        }
    }

    internal void SetStatus(string message) => StatusMessage = message;

    public void AddNode()
    {
        if (SelectedGraphAsset is null)
        {
            StatusMessage = "Select a graph asset first.";
            return;
        }

        try
        {
            int targetGroupIndex = 0;
            if (IsPsgLoaded
                && SelectedNode is not null
                && TryGetNodeProperty(SelectedNode, "groupIndex", out string? grpStr)
                && int.TryParse(grpStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedGrp)
                && parsedGrp >= 0)
            {
                targetGroupIndex = parsedGrp;
            }

            var existingIds = new HashSet<string>(Nodes.Select(static n => n.Id), StringComparer.OrdinalIgnoreCase);
            string? requestedNodeId = string.IsNullOrWhiteSpace(NewNodeIdInput) ? null : NewNodeIdInput.Trim();

            AssetOperationResult<GraphDocumentResult> res = _assets.Graph.Edit(
                SelectedGraphAsset.VirtualPath,
                new GraphEditRequest(
                    "add_node",
                    NodeId: requestedNodeId,
                    NodeType: string.IsNullOrWhiteSpace(NewNodeTypeInput) ? "ConstantFloat" : NewNodeTypeInput.Trim(),
                    Label: string.IsNullOrWhiteSpace(NewNodeIdInput) ? "room" : NewNodeIdInput.Trim(),
                    X: IsSpatialGraphLoaded ? Nodes.Count % 4 : 140.0 * (Nodes.Count % 4),
                    Y: IsSpatialGraphLoaded ? Nodes.Count / 4 : 110.0 * (Nodes.Count / 4),
                    GroupIndex: targetGroupIndex));

            if (res.Ok && res.Data is not null)
            {
                ApplyDocument(res.Data);
                string? newNodeId = res.Data.Nodes.FirstOrDefault(n => !existingIds.Contains(n.Id))?.Id ?? requestedNodeId;
                if (!string.IsNullOrEmpty(newNodeId))
                {
                    SelectNode(newNodeId);
                }

                UpdateSelectedAssetSource("workspace");
                if (IsPsgLoaded)
                {
                    if (_serverPassiveSync is { IsConfigured: true }
                        && !string.IsNullOrEmpty(newNodeId)
                        && uint.TryParse(newNodeId, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint newGraphId))
                    {
                        PassiveSkillEffectInfo? newEffect = _assets.Data.GetPassiveSkillEffect(newGraphId);
                        if (newEffect is not null)
                        {
                            _serverPassiveSync.SyncPassiveSkillEffect(newEffect, allowInsert: true);
                        }
                    }

                    TrySyncPsgToServerDb(SelectedGraphAsset.VirtualPath);
                    NotifyPassiveSkillsResetState();
                }

                RefreshRevisions();
                _onTransactionChanged();
                VisualChanged?.Invoke(this, EventArgs.Empty);
                StatusMessage = !string.IsNullOrEmpty(newNodeId)
                    ? $"Added node '{newNodeId}' (group {targetGroupIndex}) to '{SelectedGraphAsset.VirtualPath}' ({Nodes.Count:N0} total)."
                    : $"Added node to '{SelectedGraphAsset.VirtualPath}' ({Nodes.Count:N0} total).";
            }
            else
            {
                StatusMessage = $"Add node failed: {res.ErrorMessage}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Add node error: {ex.Message}";
        }
    }

    private static bool TryGetNodeProperty(GraphNodeViewModel node, string key, out string? value)
    {
        foreach (GraphPropertyItem item in node.Properties)
        {
            if (string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = item.Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    public void AddGroup()
    {
        if (SelectedGraphAsset is null || !IsPsgLoaded)
        {
            StatusMessage = "Select a .psg passive or atlas tree first.";
            return;
        }

        try
        {
            float gx = 0f;
            float gy = 0f;
            if (SelectedNode is not null
                && TryGetNodeProperty(SelectedNode, "groupX", out string? sx)
                && TryGetNodeProperty(SelectedNode, "groupY", out string? sy)
                && float.TryParse(sx, NumberStyles.Float, CultureInfo.InvariantCulture, out float px)
                && float.TryParse(sy, NumberStyles.Float, CultureInfo.InvariantCulture, out float py))
            {
                gx = px + 240f;
                gy = py;
            }
            else if (Groups.Count > 0)
            {
                GraphGroupViewModel last = Groups[^1];
                gx = (float)(last.X + 240.0);
                gy = (float)last.Y;
            }

            int newIdx = Groups.Count;
            AssetOperationResult<PsgInspectResult> res = _assets.Psg.Edit(
                SelectedGraphAsset.VirtualPath,
                new PsgEditRequest("add_group", X: gx, Y: gy));

            if (res.Ok)
            {
                ReloadCurrentGraphPreservingView(SelectedNode?.Id);
                UpdateSelectedAssetSource("workspace");
                TrySyncPsgToServerDb(SelectedGraphAsset.VirtualPath);
                RefreshRevisions();
                _onTransactionChanged();
                VisualChanged?.Invoke(this, EventArgs.Empty);
                StatusMessage = $"Added group {newIdx} at ({gx:0.#}, {gy:0.#}) to '{SelectedGraphAsset.VirtualPath}' ({Groups.Count:N0} total).";
            }
            else
            {
                StatusMessage = $"Add group failed: {res.ErrorMessage}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Add group error: {ex.Message}";
        }
    }

    public void SyncServerPassiveNow()
    {
        if (SelectedGraphAsset is null || !IsPsgLoaded)
        {
            StatusMessage = "Select a .psg graph first.";
            return;
        }

        if (_serverPassiveSync is not { IsConfigured: true })
        {
            StatusMessage = "Server DB sync is not configured (launch with --server-db).";
            return;
        }

        try
        {
            var parts = new List<string>(2);
            if (_loadedPassiveEffect is not null)
            {
                ServerPassiveSyncResult passiveSync = _serverPassiveSync.SyncPassiveSkillEffect(_loadedPassiveEffect, allowInsert: true);
                parts.Add(passiveSync.Synced
                    ? $"passive #{_loadedPassiveEffect.PassiveSkillGraphId}"
                    : $"passive skipped ({passiveSync.Message})");
            }

            ServerPassiveGraphSyncResult? graphSync = TrySyncPsgToServerDb(SelectedGraphAsset.VirtualPath);
            if (graphSync is not null)
            {
                parts.Add(graphSync.Synced
                    ? $"graph ({graphSync.NodesWritten:N0} nodes)"
                    : $"graph skipped ({graphSync.Message})");
            }

            NotifyPassiveSkillsResetState();
            StatusMessage = parts.Count > 0
                ? $"Synced to {ServerDbDisplayName}: {string.Join(" + ", parts)}."
                : $"Nothing synced to {ServerDbDisplayName}.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Server sync error: {ex.Message}";
        }
    }

    public void RemoveSelectedNode()
    {
        if (SelectedGraphAsset is null || SelectedNode is null)
        {
            StatusMessage = "Select a node to remove.";
            return;
        }

        try
        {
            string id = SelectedNode.Id;
            AssetOperationResult<GraphDocumentResult> res = _assets.Graph.Edit(
                SelectedGraphAsset.VirtualPath,
                new GraphEditRequest("remove_node", NodeId: id));

            if (res.Ok && res.Data is not null)
            {
                ApplyDocument(res.Data);
                UpdateSelectedAssetSource("workspace");
                if (IsPsgLoaded)
                {
                    TrySyncPsgToServerDb(SelectedGraphAsset.VirtualPath);
                }
                RefreshRevisions();
                _onTransactionChanged();
                StatusMessage = $"Removed node '{id}'.";
            }
            else
            {
                StatusMessage = $"Remove node failed: {res.ErrorMessage}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Remove node error: {ex.Message}";
        }
    }

    public void ConnectSelectedNode()
    {
        if (SelectedGraphAsset is null || SelectedNode is null || string.IsNullOrWhiteSpace(ConnectTargetNodeIdInput))
        {
            StatusMessage = "Select a source node and pick a target node to connect.";
            return;
        }

        string dstId = ExtractNodeIdToken(ConnectTargetNodeIdInput);
        ConnectNodes(SelectedNode.Id, dstId);
    }

    public void DisconnectSelectedNode()
    {
        if (SelectedGraphAsset is null || SelectedNode is null || string.IsNullOrWhiteSpace(ConnectTargetNodeIdInput))
        {
            StatusMessage = "Select a source node and pick a target node to disconnect.";
            return;
        }

        string dstId = ExtractNodeIdToken(ConnectTargetNodeIdInput);
        DisconnectNodes(SelectedNode.Id, dstId);
    }

    public bool DeleteSelection()
    {
        if (SelectedEdge is not null)
        {
            GraphEdgeViewModel edge = SelectedEdge;
            SelectedEdge = null;
            DisconnectNodes(edge.SourceId, edge.TargetId);
            return true;
        }

        if (_selectedNodeIds.Count > 1 && SelectedGraphAsset is not null)
        {
            List<string> idsToDelete = _selectedNodeIds.ToList();
            try
            {
                AssetOperationResult<GraphDocumentResult> res = _assets.Graph.Edit(
                    SelectedGraphAsset.VirtualPath,
                    new GraphEditRequest("batch_delete_nodes", NodeIds: idsToDelete));

                if (res.Ok && res.Data is not null)
                {
                    ApplyDocument(res.Data);
                    ClearSelection();
                    UpdateSelectedAssetSource("workspace");
                    if (IsPsgLoaded)
                    {
                        TrySyncPsgToServerDb(SelectedGraphAsset.VirtualPath);
                    }
                    RefreshRevisions();
                    _onTransactionChanged();
                    StatusMessage = $"Removed {idsToDelete.Count} node(s).";
                    return true;
                }

                StatusMessage = $"Remove nodes failed: {res.ErrorMessage}";
                return false;
            }
            catch (Exception ex)
            {
                StatusMessage = $"Remove nodes error: {ex.Message}";
                return false;
            }
        }

        if (SelectedNode is not null)
        {
            RemoveSelectedNode();
            return true;
        }

        return false;
    }

    public bool HasCopiedSubgraph => _copiedSubgraph is not null && _copiedSubgraph.Nodes.Count > 0;

    public bool CopySelection()
    {
        if (SelectedGraphAsset is null)
        {
            return false;
        }

        List<GraphNodeViewModel> selectedNodes = Nodes
            .Where(n => _selectedNodeIds.Contains(n.Id))
            .ToList();
        if (selectedNodes.Count == 0 && SelectedNode is not null)
        {
            selectedNodes.Add(SelectedNode);
        }

        if (selectedNodes.Count == 0)
        {
            StatusMessage = "Select one or more nodes to copy.";
            return false;
        }

        double originX = selectedNodes.Average(static n => n.X);
        double originY = selectedNodes.Average(static n => n.Y);
        var idToKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var copiedNodes = new List<CopiedSubgraphNode>(selectedNodes.Count);

        for (int i = 0; i < selectedNodes.Count; i++)
        {
            GraphNodeViewModel n = selectedNodes[i];
            string localKey = $"n{i}";
            idToKey[n.Id] = localKey;
            string? nodeType = n.Properties.FirstOrDefault(static p => string.Equals(p.Key, "type", StringComparison.OrdinalIgnoreCase))?.Value;
            string? stage = n.Properties.FirstOrDefault(static p => string.Equals(p.Key, "stage", StringComparison.OrdinalIgnoreCase))?.Value;
            copiedNodes.Add(new CopiedSubgraphNode(
                localKey,
                n.Label,
                n.X - originX,
                n.Y - originY,
                string.IsNullOrWhiteSpace(nodeType) ? null : nodeType,
                string.IsNullOrWhiteSpace(stage) ? null : stage));
        }

        var copiedEdges = new List<CopiedSubgraphEdge>();
        var seenPairs = new HashSet<string>(StringComparer.Ordinal);
        foreach (GraphEdgeViewModel e in Edges)
        {
            if (idToKey.TryGetValue(e.SourceId, out string? srcKey)
                && idToKey.TryGetValue(e.TargetId, out string? dstKey)
                && !string.Equals(srcKey, dstKey, StringComparison.Ordinal))
            {
                string edgeSig = $"{srcKey}->{dstKey}";
                if (seenPairs.Add(edgeSig))
                {
                    copiedEdges.Add(new CopiedSubgraphEdge(srcKey, dstKey, SourcePort: null, TargetPort: null, Bidirectional: false));
                }
            }
        }

        _copiedSubgraph = new CopiedSubgraph(LoadedFormat, copiedNodes, copiedEdges, originX, originY);
        _pasteGeneration = 0;
        OnPropertyChanged(nameof(HasCopiedSubgraph));
        StatusMessage = $"Copied {copiedNodes.Count} node(s) and {copiedEdges.Count} internal edge(s).";
        return true;
    }

    public bool PasteSelection(double? targetCenterX = null, double? targetCenterY = null)
    {
        if (SelectedGraphAsset is null || _copiedSubgraph is null || _copiedSubgraph.Nodes.Count == 0)
        {
            return false;
        }

        if (!string.Equals(_copiedSubgraph.Format, LoadedFormat, StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage = $"Cannot paste '{_copiedSubgraph.Format}' nodes into '{LoadedFormat}' graph.";
            return false;
        }

        _pasteGeneration++;
        double centerX = targetCenterX ?? (_copiedSubgraph.OriginX + (120.0 * _pasteGeneration));
        double centerY = targetCenterY ?? (_copiedSubgraph.OriginY + (80.0 * _pasteGeneration));

        var subNodes = _copiedSubgraph.Nodes.Select(n => new GraphSubgraphNodeItem(
            n.LocalKey,
            NodeType: n.NodeType,
            Label: n.Label,
            X: Math.Round(centerX + n.RelativeX, 2),
            Y: Math.Round(centerY + n.RelativeY, 2),
            Stage: n.Stage)).ToList();

        var subEdges = _copiedSubgraph.Edges.Select(e => new GraphSubgraphEdgeItem(
            e.SourceLocalKey,
            e.TargetLocalKey,
            e.SourcePort,
            e.TargetPort,
            e.Bidirectional)).ToList();

        var beforeIds = new HashSet<string>(Nodes.Select(static n => n.Id), StringComparer.OrdinalIgnoreCase);

        try
        {
            AssetOperationResult<GraphDocumentResult> res = _assets.Graph.Edit(
                SelectedGraphAsset.VirtualPath,
                new GraphEditRequest("paste_subgraph", SubgraphNodes: subNodes, SubgraphEdges: subEdges));

            if (res.Ok && res.Data is not null)
            {
                ApplyDocument(res.Data);
                List<string> pastedIds = Nodes
                    .Where(n => !beforeIds.Contains(n.Id))
                    .Select(static n => n.Id)
                    .ToList();
                if (pastedIds.Count > 0)
                {
                    SelectNodes(pastedIds);
                }

                UpdateSelectedAssetSource("workspace");
                if (IsPsgLoaded)
                {
                    TrySyncPsgToServerDb(SelectedGraphAsset.VirtualPath);
                }
                RefreshRevisions();
                _onTransactionChanged();
                StatusMessage = $"Pasted {pastedIds.Count} node(s) ({subEdges.Count} edge(s)).";
                return true;
            }

            StatusMessage = $"Paste failed: {res.ErrorMessage}";
            return false;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Paste error: {ex.Message}";
            return false;
        }
    }

    public bool DuplicateSelection()
    {
        if (!CopySelection())
        {
            return false;
        }

        return PasteSelection();
    }

    public void PrepareContextMenu(GraphNodeViewModel? targetNode, double worldX, double worldY, GraphEdgeViewModel? targetEdge = null)
    {
        _contextMenuTargetNode = targetNode;
        _contextMenuTargetEdge = targetEdge;
        _contextMenuWorldX = worldX;
        _contextMenuWorldY = worldY;
        NotifyContextMenuCommandsChanged();
    }

    public void CommitNodesMove(IReadOnlyList<GraphNodeViewModel> movedNodes)
    {
        if (SelectedGraphAsset is null || movedNodes is null || movedNodes.Count == 0)
        {
            return;
        }

        if (movedNodes.Count == 1)
        {
            CommitNodeMove(movedNodes[0]);
            return;
        }

        var selectedSnapshot = movedNodes.Select(static n => n.Id).ToList();
        var batchMoves = new List<GraphNodeMoveItem>(movedNodes.Count);
        foreach (GraphNodeViewModel node in movedNodes)
        {
            double commitX = node.X;
            double commitY = node.Y;
            if (IsSpatialGraphLoaded && _spatialDisplayScale > 0)
            {
                double rawX = Math.Round(_spatialOriginX + ((node.X - node.SpatialRelaxOffsetX) / _spatialDisplayScale));
                double rawY = Math.Round(_spatialOriginY + ((node.Y - node.SpatialRelaxOffsetY) / _spatialDisplayScale));
                commitX = rawX;
                commitY = rawY;
            }

            batchMoves.Add(new GraphNodeMoveItem(node.Id, commitX, commitY));
        }

        try
        {
            AssetOperationResult<GraphDocumentResult> res = _assets.Graph.Edit(
                SelectedGraphAsset.VirtualPath,
                new GraphEditRequest("batch_move_nodes", NodeMoves: batchMoves));

            if (res.Ok && res.Data is not null)
            {
                ApplyDocument(res.Data);
                SelectNodes(selectedSnapshot);
                UpdateSelectedAssetSource("workspace");
                if (IsPsgLoaded)
                {
                    TrySyncPsgToServerDb(SelectedGraphAsset.VirtualPath);
                }
                RefreshRevisions();
                _onTransactionChanged();
                StatusMessage = $"Moved {batchMoves.Count} node(s).";
            }
            else
            {
                LoadSelectedGraph();
                SelectNodes(selectedSnapshot);
                StatusMessage = $"Move nodes failed: {res.ErrorMessage}";
            }
        }
        catch (Exception ex)
        {
            LoadSelectedGraph();
            SelectNodes(selectedSnapshot);
            StatusMessage = $"Move nodes error: {ex.Message}";
        }
    }

    public string? AddNodeAt(
        double worldX,
        double worldY,
        string? nodeTypeOverride = null,
        string? labelOverride = null,
        string? nodeIdOverride = null,
        string? stageOverride = null)
    {
        if (SelectedGraphAsset is null)
        {
            StatusMessage = "Select a graph asset first.";
            return null;
        }

        if (!double.IsFinite(worldX) || !double.IsFinite(worldY))
        {
            StatusMessage = "Invalid node coordinates.";
            return null;
        }

        double commitX = Math.Round(worldX, 1);
        double commitY = Math.Round(worldY, 1);
        if (IsSpatialGraphLoaded && _spatialDisplayScale > 0)
        {
            double rawX = Math.Round(_spatialOriginX + (worldX / _spatialDisplayScale));
            double rawY = Math.Round(_spatialOriginY + (worldY / _spatialDisplayScale));
            commitX = rawX;
            commitY = rawY;
        }

        string? effectiveNodeId = !string.IsNullOrWhiteSpace(nodeIdOverride)
            ? nodeIdOverride.Trim()
            : string.IsNullOrWhiteSpace(NewNodeIdInput) ? null : NewNodeIdInput.Trim();
        string effectiveNodeType = !string.IsNullOrWhiteSpace(nodeTypeOverride)
            ? nodeTypeOverride.Trim()
            : string.IsNullOrWhiteSpace(NewNodeTypeInput) ? "ConstantFloat" : NewNodeTypeInput.Trim();
        string effectiveLabel = !string.IsNullOrWhiteSpace(labelOverride)
            ? labelOverride.Trim()
            : string.IsNullOrWhiteSpace(NewNodeIdInput) ? "room" : NewNodeIdInput.Trim();

        string effectiveStage = !string.IsNullOrWhiteSpace(stageOverride)
            ? stageOverride.Trim()
            : string.IsNullOrWhiteSpace(FxStage) ? "pixel" : FxStage.Trim();

        var existingIds = new HashSet<string>(Nodes.Select(static n => n.Id), StringComparer.OrdinalIgnoreCase);

        try
        {
            AssetOperationResult<GraphDocumentResult> res = _assets.Graph.Edit(
                SelectedGraphAsset.VirtualPath,
                new GraphEditRequest(
                    "add_node",
                    NodeId: effectiveNodeId,
                    NodeType: effectiveNodeType,
                    Label: effectiveLabel,
                    X: commitX,
                    Y: commitY,
                    GroupIndex: null,
                    Stage: effectiveStage));

            if (res.Ok && res.Data is not null)
            {
                ApplyDocument(res.Data);
                string? newNodeId = res.Data.Nodes.FirstOrDefault(n => !existingIds.Contains(n.Id))?.Id ?? effectiveNodeId;
                if (!string.IsNullOrEmpty(newNodeId))
                {
                    SelectNode(newNodeId);
                    if (IsPsgLoaded)
                    {
                        if (_serverPassiveSync is { IsConfigured: true }
                            && uint.TryParse(newNodeId, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint newGraphId))
                        {
                            PassiveSkillEffectInfo? newEffect = _assets.Data.GetPassiveSkillEffect(newGraphId);
                            if (newEffect is not null)
                            {
                                _serverPassiveSync.SyncPassiveSkillEffect(newEffect, allowInsert: true);
                            }
                        }

                        TrySyncPsgToServerDb(SelectedGraphAsset.VirtualPath);
                        NotifyPassiveSkillsResetState();
                    }
                }

                UpdateSelectedAssetSource("workspace");
                RefreshRevisions();
                _onTransactionChanged();
                VisualChanged?.Invoke(this, EventArgs.Empty);
                (double savedX, double savedY) = SelectedNode is { HasRawCoords: true }
                    ? (SelectedNode.RawX, SelectedNode.RawY)
                    : (commitX, commitY);
                StatusMessage = string.IsNullOrEmpty(newNodeId)
                    ? $"Added node at ({savedX:0.#}, {savedY:0.#}) ({Nodes.Count:N0} total)."
                    : $"Added node '{newNodeId}' at ({savedX:0.#}, {savedY:0.#}) ({Nodes.Count:N0} total).";
                return newNodeId;
            }

            StatusMessage = $"Add node failed: {res.ErrorMessage}";
            return null;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Add node error: {ex.Message}";
            return null;
        }
    }

    public string? CreateAndConnectNodeAt(string sourceNodeId, double worldX, double worldY)
    {
        if (SelectedGraphAsset is null || string.IsNullOrWhiteSpace(sourceNodeId) || !CanAddNode)
        {
            return null;
        }

        string? newNodeId = AddNodeAt(worldX, worldY);
        if (string.IsNullOrEmpty(newNodeId))
        {
            return null;
        }

        ConnectNodes(sourceNodeId, newNodeId);
        SelectNode(newNodeId);
        StatusMessage = $"Created node '{newNodeId}' at ({worldX:0.#}, {worldY:0.#}) and connected '{sourceNodeId}' -> '{newNodeId}'.";
        return newNodeId;
    }

    public void OpenQuickAddAt(double screenX, double screenY, double worldX, double worldY)
    {
        if (!CanAddNode)
        {
            StatusMessage = SelectedGraphAsset is null
                ? "Select a graph asset first."
                : "Quick-add is not supported for .mat graphs.";
            return;
        }

        _quickAddWorldX = worldX;
        _quickAddWorldY = worldY;
        const double popupW = 280.0;
        const double popupH = 290.0;
        QuickAddAnchorX = Math.Clamp(screenX, 8.0, Math.Max(8.0, _viewportWidth - popupW - 8.0));
        QuickAddAnchorY = Math.Clamp(screenY, 8.0, Math.Max(8.0, _viewportHeight - popupH - 8.0));
        _quickAddQuery = string.Empty;
        OnPropertyChanged(nameof(QuickAddQuery));
        OnPropertyChanged(nameof(QuickAddPlaceholder));
        RefreshQuickAddItems();
        IsQuickAddOpen = true;
    }

    public void CloseQuickAdd()
    {
        IsQuickAddOpen = false;
    }

    public string? CommitQuickAdd(QuickAddItem? item = null)
    {
        QuickAddItem? chosen = item ?? SelectedQuickAddItem ?? QuickAddItems.FirstOrDefault();
        double wx = _quickAddWorldX;
        double wy = _quickAddWorldY;
        string rawQuery = (QuickAddQuery ?? string.Empty).Trim();
        CloseQuickAdd();

        if (chosen is null)
        {
            if (IsFxGraphLoaded && !string.IsNullOrEmpty(rawQuery))
            {
                return AddNodeAt(wx, wy, nodeTypeOverride: rawQuery);
            }

            if (IsSpatialGraphLoaded)
            {
                return AddNodeAt(wx, wy, labelOverride: string.IsNullOrEmpty(rawQuery) ? "room" : rawQuery);
            }

            return AddNodeAt(wx, wy);
        }

        return AddNodeAt(wx, wy, nodeTypeOverride: chosen.NodeType, labelOverride: chosen.Label, nodeIdOverride: chosen.NodeId);
    }

    public void RefreshQuickAddItems()
    {
        QuickAddItems.Clear();
        string q = (QuickAddQuery ?? string.Empty).Trim();

        if (IsFxGraphLoaded)
        {
            var typeSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (GraphNodeViewModel n in Nodes)
            {
                GraphPropertyItem? tProp = n.Properties.FirstOrDefault(static p => p.Key.Equals("type", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(tProp?.Value))
                {
                    typeSet.Add(tProp.Value.Trim());
                }
            }

            foreach (string builtin in FxGraphParser.BuiltInIntrinsicNodeTypes)
            {
                typeSet.Add(builtin);
            }

            foreach (string common in CommonFxNodeTypes)
            {
                typeSet.Add(common);
            }

            var filtered = typeSet
                .Where(t => q.Length == 0 || t.Contains(q, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(t => q.Length > 0 && t.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                .ThenBy(static t => t, StringComparer.OrdinalIgnoreCase)
                .Take(40)
                .ToList();

            foreach (string t in filtered)
            {
                QuickAddItems.Add(new QuickAddItem(t, "FX Graph Node", NodeType: t));
            }

            if (q.Length > 0 && !typeSet.Contains(q))
            {
                QuickAddItems.Add(new QuickAddItem($"Custom: {q}", "Create custom FX node type", NodeType: q));
            }
        }
        else if (IsPsgLoaded)
        {
            var existingUints = new HashSet<uint>();
            foreach (GraphNodeViewModel n in Nodes)
            {
                if (uint.TryParse(n.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint parsed))
                {
                    existingUints.Add(parsed);
                }
            }

            if (q.Length == 0)
            {
                QuickAddItems.Add(new QuickAddItem("New Passive Node", "Auto-assign next node ID at cursor"));
            }
            else if (uint.TryParse(q, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint typedId)
                && !existingUints.Contains(typedId))
            {
                QuickAddItems.Add(new QuickAddItem($"New Node #{typedId}", "Spawn passive node with this GraphId", NodeId: q));
            }

            IReadOnlyList<PassiveSkillQuickAddCandidate> candidates =
                _assets.Graph.SearchPassiveSkillCandidates(q, existingUints, limit: 25);
            foreach (PassiveSkillQuickAddCandidate c in candidates)
            {
                string title = !string.IsNullOrWhiteSpace(c.Name) ? c.Name : !string.IsNullOrWhiteSpace(c.Id) ? c.Id : $"Node #{c.GraphId}";
                QuickAddItems.Add(new QuickAddItem(
                    title,
                    $"{c.Role} · #{c.GraphId}",
                    NodeId: c.GraphId.ToString(CultureInfo.InvariantCulture)));
            }

            if (QuickAddItems.Count == 0)
            {
                QuickAddItems.Add(new QuickAddItem("New Passive Node", "Auto-assign next node ID at cursor"));
            }
        }
        else if (IsSpatialGraphLoaded)
        {
            string formatLabel = LoadedFormat.ToUpperInvariant();
            string defaultTag = string.IsNullOrEmpty(q) ? "room" : q;
            QuickAddItems.Add(new QuickAddItem(
                $"New {formatLabel}: {defaultTag}",
                "Place room/tile node at cursor",
                Label: defaultTag));

            var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (GraphNodeViewModel n in Nodes)
            {
                GraphPropertyItem? tagProp = n.Properties.FirstOrDefault(static p => p.Key.Equals("tag", StringComparison.OrdinalIgnoreCase));
                string tag = tagProp?.Value?.Trim() ?? string.Empty;
                if (tag.Length > 0 && !tag.Equals(defaultTag, StringComparison.OrdinalIgnoreCase))
                {
                    tags.Add(tag);
                }
            }

            foreach (string tag in tags
                .Where(t => q.Length == 0 || t.Contains(q, StringComparison.OrdinalIgnoreCase))
                .OrderBy(static t => t, StringComparer.OrdinalIgnoreCase)
                .Take(20))
            {
                QuickAddItems.Add(new QuickAddItem(tag, $"Existing {formatLabel} tag", Label: tag));
            }
        }

        SelectedQuickAddItem = QuickAddItems.Count > 0 ? QuickAddItems[0] : null;
    }

    public void ConnectNodes(
        string sourceNodeId,
        string targetNodeId,
        string? sourcePortOverride = null,
        string? targetPortOverride = null)
    {
        if (SelectedGraphAsset is null || string.IsNullOrWhiteSpace(sourceNodeId) || string.IsNullOrWhiteSpace(targetNodeId))
        {
            StatusMessage = "Select a source node and a target node to connect.";
            return;
        }

        try
        {
            string srcId = sourceNodeId.Trim();
            string dstId = targetNodeId.Trim();
            string srcPort = !string.IsNullOrWhiteSpace(sourcePortOverride)
                ? sourcePortOverride.Trim()
                : string.IsNullOrWhiteSpace(ConnectSourcePort) ? "value" : ConnectSourcePort.Trim();
            string dstPort = !string.IsNullOrWhiteSpace(targetPortOverride)
                ? targetPortOverride.Trim()
                : string.IsNullOrWhiteSpace(ConnectTargetPort) ? "input" : ConnectTargetPort.Trim();
            AssetOperationResult<GraphDocumentResult> res = _assets.Graph.Edit(
                SelectedGraphAsset.VirtualPath,
                new GraphEditRequest(
                    "connect_edge",
                    NodeId: srcId,
                    TargetNodeId: dstId,
                    SourcePort: srcPort,
                    TargetPort: dstPort,
                    Bidirectional: ConnectBidirectional));

            if (res.Ok && res.Data is not null)
            {
                ApplyDocument(res.Data);
                SelectNode(srcId);
                ConnectTargetNodeIdInput = string.Empty;
                UpdateSelectedAssetSource("workspace");
                if (IsPsgLoaded)
                {
                    TrySyncPsgToServerDb(SelectedGraphAsset.VirtualPath);
                }
                RefreshRevisions();
                _onTransactionChanged();
                StatusMessage = $"Connected '{srcId}' {(ConnectBidirectional ? "<->" : "->")} '{dstId}'.";
            }
            else
            {
                StatusMessage = $"Connect failed: {res.ErrorMessage}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Connect error: {ex.Message}";
        }
    }

    public void DisconnectNodes(string sourceNodeId, string targetNodeId)
    {
        if (SelectedGraphAsset is null || string.IsNullOrWhiteSpace(sourceNodeId) || string.IsNullOrWhiteSpace(targetNodeId))
        {
            StatusMessage = "Select a source node and a target node to disconnect.";
            return;
        }

        try
        {
            string srcId = sourceNodeId.Trim();
            string dstId = targetNodeId.Trim();
            AssetOperationResult<GraphDocumentResult> res = _assets.Graph.Edit(
                SelectedGraphAsset.VirtualPath,
                new GraphEditRequest("disconnect_edge", NodeId: srcId, TargetNodeId: dstId));

            if (res.Ok && res.Data is not null)
            {
                ApplyDocument(res.Data);
                SelectNode(srcId);
                UpdateSelectedAssetSource("workspace");
                if (IsPsgLoaded)
                {
                    TrySyncPsgToServerDb(SelectedGraphAsset.VirtualPath);
                }
                RefreshRevisions();
                _onTransactionChanged();
                StatusMessage = $"Disconnected '{srcId}' -x- '{dstId}'.";
            }
            else
            {
                StatusMessage = $"Disconnect failed: {res.ErrorMessage}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Disconnect error: {ex.Message}";
        }
    }

    public void RemoveNodeById(string nodeId)
    {
        if (SelectedGraphAsset is null || string.IsNullOrWhiteSpace(nodeId))
        {
            StatusMessage = "Select a node to remove.";
            return;
        }

        try
        {
            string id = nodeId.Trim();
            AssetOperationResult<GraphDocumentResult> res = _assets.Graph.Edit(
                SelectedGraphAsset.VirtualPath,
                new GraphEditRequest("remove_node", NodeId: id));

            if (res.Ok && res.Data is not null)
            {
                ApplyDocument(res.Data);
                UpdateSelectedAssetSource("workspace");
                if (IsPsgLoaded)
                {
                    TrySyncPsgToServerDb(SelectedGraphAsset.VirtualPath);
                }
                RefreshRevisions();
                _onTransactionChanged();
                StatusMessage = $"Removed node '{id}'.";
            }
            else
            {
                StatusMessage = $"Remove node failed: {res.ErrorMessage}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Remove node error: {ex.Message}";
        }
    }

    public void ResetNodePosition(GraphNodeViewModel node)
    {
        if (SelectedGraphAsset is null || node is null)
        {
            return;
        }

        string id = node.Id;
        double targetX = 0.0;
        double targetY = 0.0;
        try
        {
            AssetOperationResult<GraphDocumentResult> res = _assets.Graph.Edit(
                SelectedGraphAsset.VirtualPath,
                new GraphEditRequest("move_node", NodeId: id, X: targetX, Y: targetY));

            if (res.Ok && res.Data is not null)
            {
                ApplyDocument(res.Data);
                SelectNode(id);
                UpdateSelectedAssetSource("workspace");
                if (IsPsgLoaded)
                {
                    TrySyncPsgToServerDb(SelectedGraphAsset.VirtualPath);
                }
                RefreshRevisions();
                _onTransactionChanged();
                StatusMessage = $"Reset position of node '{id}'.";
            }
            else
            {
                StatusMessage = $"Reset position failed: {res.ErrorMessage}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Reset position error: {ex.Message}";
        }
    }

    private static string ExtractNodeIdToken(string input)
    {
        string trimmed = input.Trim();
        int sep = trimmed.IndexOf(" — ", StringComparison.Ordinal);
        return sep > 0 ? trimmed[..sep].Trim() : trimmed;
    }

    private bool AreNodesConnected(string aId, string bId)
    {
        for (int i = 0; i < Edges.Count; i++)
        {
            GraphEdgeViewModel e = Edges[i];
            if ((string.Equals(e.SourceId, aId, StringComparison.OrdinalIgnoreCase) && string.Equals(e.TargetId, bId, StringComparison.OrdinalIgnoreCase))
                || (string.Equals(e.SourceId, bId, StringComparison.OrdinalIgnoreCase) && string.Equals(e.TargetId, aId, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private void RefreshSelectedNodeConnections()
    {
        SelectedNodeConnections.Clear();
        if (SelectedNode is not null)
        {
            string selId = SelectedNode.Id;
            var neighborIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Edges.Count; i++)
            {
                GraphEdgeViewModel e = Edges[i];
                if (string.Equals(e.SourceId, selId, StringComparison.OrdinalIgnoreCase))
                {
                    neighborIds.Add(e.TargetId);
                }
                else if (string.Equals(e.TargetId, selId, StringComparison.OrdinalIgnoreCase))
                {
                    neighborIds.Add(e.SourceId);
                }
            }

            foreach (string nid in neighborIds.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase))
            {
                GraphNodeViewModel? neighbor = Nodes.FirstOrDefault(n => string.Equals(n.Id, nid, StringComparison.OrdinalIgnoreCase));
                string label = neighbor?.Label ?? nid;
                string capturedId = nid;
                SelectedNodeConnections.Add(new ConnectedNodeItem(
                    capturedId,
                    label,
                    SelectCommand: new RelayCommand(() =>
                    {
                        if (SelectNode(capturedId) && SelectedNode is not null)
                        {
                            CenterOnNode(SelectedNode);
                        }
                    }),
                    DisconnectCommand: new RelayCommand(() => DisconnectNodes(selId, capturedId))));
            }
        }

        OnPropertyChanged(nameof(HasSelectedNodeConnections));
        OnPropertyChanged(nameof(HasNoSelectedNodeConnections));
        OnPropertyChanged(nameof(ConnectionsSectionHeader));
        RefreshConnectTargetSuggestions();
    }

    private void RefreshConnectTargetSuggestions()
    {
        FilteredConnectTargets.Clear();
        if (SelectedNode is null)
        {
            return;
        }

        string selId = SelectedNode.Id;
        string q = (ConnectSearchQuery ?? string.Empty).Trim();
        int added = 0;
        for (int i = 0; i < Nodes.Count && added < 60; i++)
        {
            GraphNodeViewModel n = Nodes[i];
            if (string.Equals(n.Id, selId, StringComparison.OrdinalIgnoreCase) || AreNodesConnected(selId, n.Id))
            {
                continue;
            }

            if (q.Length > 0
                && !n.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !n.Label.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string display = string.IsNullOrWhiteSpace(n.Label) || string.Equals(n.Label, n.Id, StringComparison.OrdinalIgnoreCase)
                ? n.Id
                : $"{n.Id} — {n.Label}";
            FilteredConnectTargets.Add(display);
            added++;
        }
    }

    private void NotifyContextMenuCommandsChanged()
    {
        OnPropertyChanged(nameof(HasContextTargetNode));
        OnPropertyChanged(nameof(CanAddNode));
        OnPropertyChanged(nameof(CanConnectContextToSelected));
        OnPropertyChanged(nameof(CanDisconnectContextFromSelected));
        OnPropertyChanged(nameof(CanDisconnectContextEdge));
        OnPropertyChanged(nameof(ConnectContextMenuHeader));
        OnPropertyChanged(nameof(DisconnectContextMenuHeader));
        OnPropertyChanged(nameof(DisconnectContextEdgeHeader));
        _addNodeAtContextCommand.RaiseCanExecuteChanged();
        _connectContextToSelectedCommand.RaiseCanExecuteChanged();
        _disconnectContextFromSelectedCommand.RaiseCanExecuteChanged();
        _disconnectContextEdgeCommand.RaiseCanExecuteChanged();
        _resetContextNodePositionCommand.RaiseCanExecuteChanged();
        _deleteContextNodeCommand.RaiseCanExecuteChanged();
    }

    public void ApplyNodeProperty()
    {
        if (SelectedGraphAsset is null || SelectedNode is null || string.IsNullOrWhiteSpace(EditPropertyKey))
        {
            StatusMessage = "Select a node and enter property key/value.";
            return;
        }

        try
        {
            string id = SelectedNode.Id;
            string propKey = EditPropertyKey.Trim();
            string propValue = EditPropertyValue;

            (bool isReadOnly, string? readOnlyHint) = GetPropertyMetadata(LoadedFormat, propKey);
            if (isReadOnly)
            {
                StatusMessage = readOnlyHint ?? $"Property '{propKey}' is read-only.";
                return;
            }

            string targetSelectId = id;
            if (IsPsgLoaded && string.Equals(propKey, "nodeId", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(propValue))
            {
                targetSelectId = propValue.Trim();
            }
            else if (IsFxGraphLoaded && string.Equals(propKey, "type", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(propValue))
            {
                int colon = id.LastIndexOf(':');
                if (colon >= 0)
                {
                    targetSelectId = $"{propValue.Trim()}{id[colon..]}";
                }
            }

            AssetOperationResult<GraphDocumentResult> res = _assets.Graph.Edit(
                SelectedGraphAsset.VirtualPath,
                new GraphEditRequest(
                    "set_node_property",
                    NodeId: id,
                    PropertyKey: propKey,
                    PropertyValue: propValue));

            if (res.Ok && res.Data is not null)
            {
                ApplyDocument(res.Data);
                if (!SelectNode(targetSelectId))
                {
                    SelectNode(id);
                }

                EditPropertyKey = propKey;
                GraphPropertyItem? updatedProp = SelectedNode?.Properties.FirstOrDefault(
                    p => string.Equals(p.Key, propKey, StringComparison.OrdinalIgnoreCase));
                EditPropertyValue = updatedProp?.Value ?? propValue;

                UpdateSelectedAssetSource("workspace");
                if (IsPsgLoaded)
                {
                    TrySyncPsgToServerDb(SelectedGraphAsset.VirtualPath);
                }
                RefreshRevisions();
                _onTransactionChanged();
                (UndoCommand as RelayCommand)?.RaiseCanExecuteChanged();
                (RedoCommand as RelayCommand)?.RaiseCanExecuteChanged();
                StatusMessage = $"Updated '{propKey}' on node '{targetSelectId}'.";
            }
            else
            {
                StatusMessage = $"Update property failed: {res.ErrorMessage}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Update property error: {ex.Message}";
        }
    }

    public static (bool IsReadOnly, string? Hint) GetPropertyMetadata(string format, string key)
    {
        (bool isReadOnly, string? hint, _, _) = GetPropertyInfo(format, key);
        return (isReadOnly, hint);
    }

    public static (bool IsReadOnly, string? ReadOnlyHint, string? Tooltip, string? ShortDescription) GetPropertyInfo(string format, string key)
    {
        string fmt = (format ?? string.Empty).Trim().ToLowerInvariant();
        string k = (key ?? string.Empty).Trim();

        return fmt switch
        {
            "psg" when k.Equals("passiveName", StringComparison.OrdinalIgnoreCase)
                || k.Equals("passiveId", StringComparison.OrdinalIgnoreCase)
                || k.Equals("nodeRole", StringComparison.OrdinalIgnoreCase)
                || k.Equals("iconPath", StringComparison.OrdinalIgnoreCase)
                || k.Equals("groupBackground", StringComparison.OrdinalIgnoreCase)
                || k.Equals("isKeystone", StringComparison.OrdinalIgnoreCase)
                || k.Equals("isNotable", StringComparison.OrdinalIgnoreCase)
                || k.Equals("isJewelSocket", StringComparison.OrdinalIgnoreCase)
                || k.Equals("isMastery", StringComparison.OrdinalIgnoreCase)
                || k.Equals("isMultipleChoice", StringComparison.OrdinalIgnoreCase)
                || k.Equals("isAscendancyStartingNode", StringComparison.OrdinalIgnoreCase)
                => (true,
                    "Read-only metadata from PassiveSkills.datc64. Edit above in Passive Effect or click 'Open in PassiveSkills.datc64'.",
                    "Metadata resolved from PassiveSkills.datc64 — edit in the Passive Effect panel above.",
                    "PassiveSkills.datc64 metadata"),
            "psg" when k.Equals("orbit", StringComparison.OrdinalIgnoreCase)
                => (false, null, "orbit — Ring distance from group center (0 = center, 1..6 = concentric rings)", "Ring distance from group center"),
            "psg" when k.Equals("orbitIndex", StringComparison.OrdinalIgnoreCase)
                => (false, null, "orbitIndex — Slot around the ring (clockwise from north)", "Slot around the ring"),
            "psg" when k.Equals("groupX", StringComparison.OrdinalIgnoreCase)
                => (false, null, "groupX — Group center X coordinate in passive tree world space", "Group center X coordinate"),
            "psg" when k.Equals("groupY", StringComparison.OrdinalIgnoreCase)
                => (false, null, "groupY — Group center Y coordinate in passive tree world space", "Group center Y coordinate"),
            "psg" when k.Equals("groupIndex", StringComparison.OrdinalIgnoreCase)
                => (false, null, "groupIndex — 0-based PSG node group index containing this node", "PSG group index"),
            "psg" when k.Equals("isRoot", StringComparison.OrdinalIgnoreCase)
                => (false, null, "isRoot — Whether this node is a starting root node (true/false)", "Tree starting root flag"),
            "psg" when k.Equals("nodeId", StringComparison.OrdinalIgnoreCase)
                => (false, null, "nodeId — PSG node ID (matches PassiveSkills.PassiveSkillGraphId)", "PSG graph node ID"),
            "dgr" or "tgr" when k.Equals("nodeIndex", StringComparison.OrdinalIgnoreCase)
                || k.Equals("edgeCount", StringComparison.OrdinalIgnoreCase)
                => (true, "Read-only derived terrain graph property.", null, null),
            "fxgraph" when k.Equals("index", StringComparison.OrdinalIgnoreCase)
                || k.Equals("parameterCount", StringComparison.OrdinalIgnoreCase)
                => (true, "Read-only .fxgraph node metadata.", null, null),
            "mat" when k.Equals("isJson", StringComparison.OrdinalIgnoreCase)
                || k.Equals("keys", StringComparison.OrdinalIgnoreCase)
                || k.Equals("kind", StringComparison.OrdinalIgnoreCase)
                || k.Equals("path", StringComparison.OrdinalIgnoreCase)
                => (true, "Read-only material graph summary property.", null, null),
            _ => (false, null, null, null),
        };
    }

    private void RefreshAvailablePropertyKeys()
    {
        var keys = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddKey(string k)
        {
            if (!string.IsNullOrWhiteSpace(k) && seen.Add(k))
            {
                keys.Add(k);
            }
        }

        string fmt = (LoadedFormat ?? string.Empty).Trim().ToLowerInvariant();
        switch (fmt)
        {
            case "psg":
                AddKey("orbit");
                AddKey("orbitIndex");
                AddKey("groupX");
                AddKey("groupY");
                AddKey("groupIndex");
                AddKey("isRoot");
                AddKey("nodeId");
                break;

            case "dgr":
            case "tgr":
                AddKey("tag");
                AddKey("x");
                AddKey("y");
                break;

            case "fxgraph":
                AddKey("stage");
                AddKey("type");
                break;

            case "mat":
                AddKey("defaultGraphInstance");
                AddKey("version");
                AddKey("stage");
                AddKey("graph");
                AddKey("defaultgraphinstance.parent");
                break;
        }

        if (SelectedNode is not null)
        {
            foreach (GraphPropertyItem prop in SelectedNode.Properties)
            {
                if (!prop.IsReadOnly)
                {
                    AddKey(prop.Key);
                }
                else if (fmt == "mat" && string.Equals(prop.Key, "keys", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (string rawKey in prop.Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        string trimmed = rawKey.Trim();
                        if (!string.IsNullOrEmpty(trimmed)
                            && !trimmed.Equals("defaultgraphinstance", StringComparison.OrdinalIgnoreCase))
                        {
                            AddKey(trimmed);
                        }
                    }
                }
            }
        }

        AvailablePropertyKeys.Clear();
        foreach (string k in keys)
        {
            AvailablePropertyKeys.Add(k);
        }
    }

    private void RefreshAvailablePropertyValues()
    {
        AvailablePropertyValues.Clear();
        string fmt = (LoadedFormat ?? string.Empty).Trim().ToLowerInvariant();
        string key = (EditPropertyKey ?? string.Empty).Trim().ToLowerInvariant();

        IEnumerable<string> values = (fmt, key) switch
        {
            ("psg", "isroot") => ["true", "false"],
            ("psg", "orbit") => ["0", "1", "2", "3", "4", "5", "6"],
            ("psg", "orbitindex") => ["0", "1", "2", "3", "4", "5", "6", "7", "8", "9", "10", "11"],
            ("fxgraph", "stage") or ("mat", "stage") => ["pixel", "vertex", "geometry", "compute"],
            ("fxgraph", "type") => FxGraphParser.BuiltInIntrinsicNodeTypes.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase),
            ("mat", "version") => ["1", "2", "3", "4", "5", "6"],
            _ => [],
        };

        foreach (string v in values)
        {
            AvailablePropertyValues.Add(v);
        }
    }

    private void ApplyDocument(GraphDocumentResult doc)
    {
        SelectedNode = null;
        _contextMenuTargetNode = null;
        _contextMenuTargetEdge = null;
        SelectedEdge = null;
        LoadedFormat = doc.Format;
        Nodes.Clear();
        Edges.Clear();
        Groups.Clear();
        PsgOrbits = doc.Orbits ?? [];
        Diagnostics.Clear();

        if (doc.Groups is not null)
        {
            foreach (GraphGroupDto g in doc.Groups)
            {
                Groups.Add(new GraphGroupViewModel(g));
            }
        }

        OnPropertyChanged(nameof(IsAtlasPsg));
        OnPropertyChanged(nameof(IsPassivePreviewClassVisible));

        bool isPsg = string.Equals(doc.Format, "psg", StringComparison.OrdinalIgnoreCase);
        bool isSpatial = string.Equals(doc.Format, "dgr", StringComparison.OrdinalIgnoreCase)
            || string.Equals(doc.Format, "tgr", StringComparison.OrdinalIgnoreCase);

        double edgeOffsetX = isPsg ? 0.0 : isSpatial ? SpatialCardWidth / 2.0 : NodeCenterOffsetX;
        double edgeOffsetY = isPsg ? 0.0 : isSpatial ? SpatialCardHeight / 2.0 : NodeCenterOffsetY;

        var nodeMap = new Dictionary<string, GraphNodeViewModel>(doc.Nodes.Count, StringComparer.OrdinalIgnoreCase);
        foreach (GraphNodeDto n in doc.Nodes)
        {
            var vm = new GraphNodeViewModel(n, doc.Format);
            Nodes.Add(vm);
            nodeMap[n.Id] = vm;
        }

        if (isSpatial && Nodes.Count > 0)
        {
            ApplySpatialDisplayLayout();
        }
        else
        {
            _spatialOriginX = 0.0;
            _spatialOriginY = 0.0;
            _spatialDisplayScale = 1.0;
        }

        foreach (GraphEdgeDto e in doc.Edges)
        {
            if (nodeMap.TryGetValue(e.SourceId, out GraphNodeViewModel? src)
                && nodeMap.TryGetValue(e.TargetId, out GraphNodeViewModel? dst))
            {
                Edges.Add(new GraphEdgeViewModel(
                    e.Id,
                    e.SourceId,
                    e.TargetId,
                    e.Label,
                    src.X + edgeOffsetX,
                    src.Y + edgeOffsetY,
                    dst.X + edgeOffsetX,
                    dst.Y + edgeOffsetY));
            }
        }

        foreach (EditorDiagnostic d in doc.Diagnostics)
        {
            Diagnostics.Add(d);
        }

        OnPropertyChanged(nameof(HasNoNodes));
        OnPropertyChanged(nameof(GraphStatsText));
        VisualChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ApplySpatialDisplayLayout()
    {
        int count = Nodes.Count;
        double minX = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity;
        double maxY = double.NegativeInfinity;

        double[] rawXs = new double[count];
        double[] rawYs = new double[count];
        for (int i = 0; i < count; i++)
        {
            GraphNodeViewModel n = Nodes[i];
            double rx = n.HasRawCoords ? n.RawX : n.X;
            double ry = n.HasRawCoords ? n.RawY : n.Y;
            rawXs[i] = rx;
            rawYs[i] = ry;
            if (rx < minX) minX = rx;
            if (rx > maxX) maxX = rx;
            if (ry < minY) minY = ry;
            if (ry > maxY) maxY = ry;
        }

        double spanX = Math.Max(0.0, maxX - minX);
        double spanY = Math.Max(0.0, maxY - minY);

        // Scale target footprint gently with node count so dense .dgr/.tgr rooms breathe naturally.
        double densityBoost = count > 6 ? Math.Sqrt(count / 6.0) : 1.0;
        double targetW = SpatialTargetWidth * densityBoost;
        double targetH = SpatialTargetHeight * densityBoost;

        double scale;
        if (spanX < 1e-6 && spanY < 1e-6)
        {
            scale = SpatialMaxDisplayScale;
        }
        else
        {
            double sx = spanX >= 1e-6 ? targetW / spanX : SpatialMaxDisplayScale;
            double sy = spanY >= 1e-6 ? targetH / spanY : SpatialMaxDisplayScale;
            scale = Math.Clamp(Math.Min(sx, sy), SpatialMinDisplayScale, SpatialMaxDisplayScale);
        }

        _spatialOriginX = minX;
        _spatialOriginY = minY;
        _spatialDisplayScale = scale;

        double[] baseX = new double[count];
        double[] baseY = new double[count];
        double[] posX = new double[count];
        double[] posY = new double[count];
        for (int i = 0; i < count; i++)
        {
            baseX[i] = (rawXs[i] - minX) * scale;
            baseY[i] = (rawYs[i] - minY) * scale;
            posX[i] = baseX[i];
            posY[i] = baseY[i];
        }

        // Deterministic iterative AABB push-apart relaxation so rendered room cards never overlap
        // while keeping raw (RawX, RawY) intact and invertible via per-node SpatialRelaxOffset.
        double minDx = SpatialCardWidth + SpatialCardPadding;
        double minDy = SpatialCardHeight + SpatialCardPadding;

        for (int iter = 0; iter < SpatialDeoverlapMaxIterations; iter++)
        {
            bool anyOverlap = false;
            for (int i = 0; i < count; i++)
            {
                for (int j = i + 1; j < count; j++)
                {
                    double dx = posX[j] - posX[i];
                    double dy = posY[j] - posY[i];
                    double absDx = Math.Abs(dx);
                    double absDy = Math.Abs(dy);

                    if (absDx >= minDx || absDy >= minDy)
                    {
                        continue;
                    }

                    anyOverlap = true;

                    double overlapX = minDx - absDx;
                    double overlapY = minDy - absDy;

                    if (absDx < 1e-6 && absDy < 1e-6)
                    {
                        // Coincident raw coords: fan out deterministically along alternating axes.
                        if (((i + j) & 1) == 0)
                        {
                            double push = (minDx * 0.5) + 0.5;
                            posX[i] -= push;
                            posX[j] += push;
                        }
                        else
                        {
                            double push = (minDy * 0.5) + 0.5;
                            posY[i] -= push;
                            posY[j] += push;
                        }
                    }
                    else if ((overlapX / minDx) < (overlapY / minDy))
                    {
                        double sign = dx >= 0.0 ? 1.0 : -1.0;
                        double push = (overlapX * 0.5) + 0.5;
                        posX[i] -= sign * push;
                        posX[j] += sign * push;
                    }
                    else
                    {
                        double sign = dy >= 0.0 ? 1.0 : -1.0;
                        double push = (overlapY * 0.5) + 0.5;
                        posY[i] -= sign * push;
                        posY[j] += sign * push;
                    }
                }
            }

            if (!anyOverlap)
            {
                break;
            }
        }

        for (int i = 0; i < count; i++)
        {
            GraphNodeViewModel n = Nodes[i];
            double rx = Math.Round(posX[i], 2);
            double ry = Math.Round(posY[i], 2);
            n.X = rx;
            n.Y = ry;
            n.SpatialRelaxOffsetX = rx - baseX[i];
            n.SpatialRelaxOffsetY = ry - baseY[i];
        }
    }

    private void SyncEdgesForNode(GraphNodeViewModel node)
    {
        double cx = IsPsgLoaded
            ? node.X
            : IsSpatialGraphLoaded
                ? node.X + (SpatialCardWidth / 2.0)
                : node.X + NodeCenterOffsetX;
        double cy = IsPsgLoaded
            ? node.Y
            : IsSpatialGraphLoaded
                ? node.Y + (SpatialCardHeight / 2.0)
                : node.Y + NodeCenterOffsetY;
        foreach (GraphEdgeViewModel edge in Edges)
        {
            if (string.Equals(edge.SourceId, node.Id, StringComparison.OrdinalIgnoreCase))
            {
                edge.StartX = cx;
                edge.StartY = cy;
            }

            if (string.Equals(edge.TargetId, node.Id, StringComparison.OrdinalIgnoreCase))
            {
                edge.EndX = cx;
                edge.EndY = cy;
            }
        }
    }
}
