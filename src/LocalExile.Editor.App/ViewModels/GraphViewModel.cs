using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using Avalonia;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.App.ViewModels;

public sealed record GraphPropertyItem(string Key, string Value);

public sealed class GraphNodeViewModel : ViewModelBase
{
    private double _x;
    private double _y;
    private bool _isSelected;
    private string _label;

    public string Id { get; }
    public string Kind { get; }
    public ObservableCollection<GraphPropertyItem> Properties { get; } = [];

    public GraphNodeViewModel(GraphNodeDto dto)
    {
        Id = dto.Id;
        _label = dto.Label;
        Kind = dto.Kind;
        _x = dto.X;
        _y = dto.Y;
        foreach (KeyValuePair<string, string> kv in dto.Properties)
        {
            Properties.Add(new GraphPropertyItem(kv.Key, kv.Value));
        }
    }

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

    public bool IsSelected
    {
        get => _isSelected;
        set => SetField(ref _isSelected, value);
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
/// supporting <c>.mat</c>, <c>.fxgraph</c>, <c>.psg</c>, <c>.dgr</c>, and <c>.tgr</c>.
/// All mutations go through <see cref="GraphService"/> (100% MCP parity).
/// </summary>
public sealed class GraphViewModel : ViewModelBase
{
    private const double NodeWidth = 168.0;
    private const double NodeHeight = 56.0;
    private const double NodeCenterOffsetX = NodeWidth / 2.0;
    private const double NodeCenterOffsetY = NodeHeight / 2.0;

    public event EventHandler? GraphLoaded;

    private readonly IAssetService _assets;
    private readonly Action _onTransactionChanged;

    private WorkspaceFileEntry? _selectedGraphAsset;
    private string _loadedFormat = string.Empty;
    private GraphNodeViewModel? _selectedNode;
    private double _panX;
    private double _panY;
    private double _zoom = 1.0;

    private string _newNodeIdInput = string.Empty;
    private string _newNodeTypeInput = "ConstantFloat";
    private string _connectTargetNodeIdInput = string.Empty;
    private string _editPropertyKey = string.Empty;
    private string _editPropertyValue = string.Empty;
    private string _statusMessage = "Select a .mat, .fxgraph, .psg, .dgr, or .tgr asset.";

    public GraphViewModel(IAssetService assets, Action onTransactionChanged)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _onTransactionChanged = onTransactionChanged ?? throw new ArgumentNullException(nameof(onTransactionChanged));

        RefreshAssetsCommand = new RelayCommand(RefreshGraphAssets);
        ZoomInCommand = new RelayCommand(() => Zoom = Math.Clamp(Zoom * 1.2, 0.25, 4.0));
        ZoomOutCommand = new RelayCommand(() => Zoom = Math.Clamp(Zoom / 1.2, 0.25, 4.0));
        ResetViewCommand = new RelayCommand(ResetView);
        AddNodeCommand = new RelayCommand(AddNode);
        RemoveSelectedNodeCommand = new RelayCommand(RemoveSelectedNode);
        ConnectSelectedNodeCommand = new RelayCommand(ConnectSelectedNode);
        DisconnectSelectedNodeCommand = new RelayCommand(DisconnectSelectedNode);
        ApplyNodePropertyCommand = new RelayCommand(ApplyNodeProperty);

        RefreshGraphAssets();
    }

    public ObservableCollection<WorkspaceFileEntry> GraphAssets { get; } = [];
    public ObservableCollection<GraphNodeViewModel> Nodes { get; } = [];
    public ObservableCollection<GraphEdgeViewModel> Edges { get; } = [];
    public ObservableCollection<EditorDiagnostic> Diagnostics { get; } = [];

    public bool HasNoNodes => Nodes.Count == 0;
    public string GraphStatsText => string.IsNullOrEmpty(LoadedFormat)
        ? "No graph loaded"
        : $"{LoadedFormat.ToUpperInvariant()}  •  {Nodes.Count} node(s), {Edges.Count} edge(s)";

    public WorkspaceFileEntry? SelectedGraphAsset
    {
        get => _selectedGraphAsset;
        set
        {
            if (SetField(ref _selectedGraphAsset, value))
            {
                LoadSelectedGraph();
            }
        }
    }

    public string LoadedFormat
    {
        get => _loadedFormat;
        private set => SetField(ref _loadedFormat, value);
    }

    public GraphNodeViewModel? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (_selectedNode is not null)
            {
                _selectedNode.IsSelected = false;
            }

            if (SetField(ref _selectedNode, value))
            {
                if (_selectedNode is not null)
                {
                    _selectedNode.IsSelected = true;
                    GraphPropertyItem? firstEditable = _selectedNode.Properties.FirstOrDefault(
                        static p => p.Key is "tag" or "stage" or "type" or "defaultGraphInstance");
                    if (firstEditable is not null)
                    {
                        EditPropertyKey = firstEditable.Key;
                        EditPropertyValue = firstEditable.Value;
                    }
                }

                OnPropertyChanged(nameof(SelectedNodeSummary));
            }
        }
    }

    public string SelectedNodeSummary => SelectedNode is null
        ? "No node selected"
        : $"{SelectedNode.Id} ({SelectedNode.Kind}) @ ({SelectedNode.X.ToString("0.#", CultureInfo.InvariantCulture)}, {SelectedNode.Y.ToString("0.#", CultureInfo.InvariantCulture)})";

    public double PanX { get => _panX; set => SetField(ref _panX, value); }
    public double PanY { get => _panY; set => SetField(ref _panY, value); }

    public double Zoom
    {
        get => _zoom;
        set
        {
            double clamped = Math.Clamp(value, 0.25, 4.0);
            if (SetField(ref _zoom, clamped))
            {
                OnPropertyChanged(nameof(ZoomPercentText));
            }
        }
    }

    public string ZoomPercentText => $"{Math.Round(Zoom * 100)}%";

    public string NewNodeIdInput { get => _newNodeIdInput; set => SetField(ref _newNodeIdInput, value); }
    public string NewNodeTypeInput { get => _newNodeTypeInput; set => SetField(ref _newNodeTypeInput, value); }
    public string ConnectTargetNodeIdInput { get => _connectTargetNodeIdInput; set => SetField(ref _connectTargetNodeIdInput, value); }
    public string EditPropertyKey { get => _editPropertyKey; set => SetField(ref _editPropertyKey, value); }
    public string EditPropertyValue { get => _editPropertyValue; set => SetField(ref _editPropertyValue, value); }
    public string StatusMessage { get => _statusMessage; private set => SetField(ref _statusMessage, value); }

    public ICommand RefreshAssetsCommand { get; }
    public ICommand ZoomInCommand { get; }
    public ICommand ZoomOutCommand { get; }
    public ICommand ResetViewCommand { get; }
    public ICommand AddNodeCommand { get; }
    public ICommand RemoveSelectedNodeCommand { get; }
    public ICommand ConnectSelectedNodeCommand { get; }
    public ICommand DisconnectSelectedNodeCommand { get; }
    public ICommand ApplyNodePropertyCommand { get; }

    public void RefreshGraphAssets()
    {
        GraphAssets.Clear();
        foreach (WorkspaceFileEntry entry in _assets.Workspace.ListFilesByExtensions(GraphService.SupportedExtensions, limit: 200))
        {
            GraphAssets.Add(entry);
        }

        if (GraphAssets.Count > 0 && (SelectedGraphAsset is null || !GraphAssets.Any(a => string.Equals(a.VirtualPath, SelectedGraphAsset.VirtualPath, StringComparison.OrdinalIgnoreCase))))
        {
            SelectedGraphAsset = GraphAssets[0];
        }
        else if (GraphAssets.Count == 0)
        {
            SelectedGraphAsset = null;
            StatusMessage = "No graph assets (.psg, .mat, .fxgraph, .dgr, .tgr) found in workspace or bundles.";
        }
    }

    public void LoadGraphByPath(string virtualPath)
    {
        WorkspaceFileEntry? match = GraphAssets.FirstOrDefault(
            e => string.Equals(e.VirtualPath, virtualPath, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            SelectedGraphAsset = match;
        }
        else
        {
            SelectedGraphAsset = new WorkspaceFileEntry(virtualPath, "workspace", -1, Path.GetExtension(virtualPath));
        }
    }

    public void LoadSelectedGraph()
    {
        Nodes.Clear();
        Edges.Clear();
        Diagnostics.Clear();
        SelectedNode = null;
        LoadedFormat = string.Empty;

        if (SelectedGraphAsset is null)
        {
            StatusMessage = "Select a graph asset (.mat, .fxgraph, .psg, .dgr, .tgr).";
            return;
        }

        try
        {
            GraphDocumentResult doc = _assets.Graph.Inspect(SelectedGraphAsset.VirtualPath);
            ApplyDocument(doc);
            GraphLoaded?.Invoke(this, EventArgs.Empty);
            StatusMessage = $"Loaded '{doc.VirtualPath}' ({doc.Format}): {doc.Nodes.Count} node(s), {doc.Edges.Count} edge(s).";
        }
        catch (Exception ex)
        {
            OnPropertyChanged(nameof(HasNoNodes));
            OnPropertyChanged(nameof(GraphStatsText));
            StatusMessage = $"Failed to load graph: {ex.Message}";
        }
    }

    public void PanBy(double dx, double dy)
    {
        PanX += dx;
        PanY += dy;
    }

    public void ResetView()
    {
        PanX = 0;
        PanY = 0;
        Zoom = 1.0;
    }

    public void FitToView(double viewportWidth, double viewportHeight, double padding = 48.0)
    {
        if (Nodes.Count == 0 || viewportWidth <= 0 || viewportHeight <= 0)
        {
            ResetView();
            return;
        }

        double minX = Nodes.Min(static n => n.X);
        double minY = Nodes.Min(static n => n.Y);
        double maxX = Nodes.Max(static n => n.X + NodeWidth);
        double maxY = Nodes.Max(static n => n.Y + NodeHeight);

        double contentW = Math.Max(NodeWidth, maxX - minX);
        double contentH = Math.Max(NodeHeight, maxY - minY);
        double availW = Math.Max(100.0, viewportWidth - (padding * 2.0));
        double availH = Math.Max(100.0, viewportHeight - (padding * 2.0));

        double fitZoom = Math.Clamp(Math.Min(availW / contentW, availH / contentH), 0.25, 1.5);
        Zoom = Math.Round(fitZoom, 3);

        double scaledW = contentW * Zoom;
        double scaledH = contentH * Zoom;
        PanX = Math.Round(((viewportWidth - scaledW) / 2.0) - (minX * Zoom), 1);
        PanY = Math.Round(((viewportHeight - scaledH) / 2.0) - (minY * Zoom), 1);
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
        node.X = Math.Round(x, 2);
        node.Y = Math.Round(y, 2);
        SyncEdgesForNode(node);
        if (ReferenceEquals(node, SelectedNode))
        {
            OnPropertyChanged(nameof(SelectedNodeSummary));
        }
    }

    public void CommitNodeMove(GraphNodeViewModel node)
    {
        if (SelectedGraphAsset is null)
        {
            return;
        }

        string prevId = node.Id;
        try
        {
            AssetOperationResult<GraphDocumentResult> res = _assets.Graph.Edit(
                SelectedGraphAsset.VirtualPath,
                new GraphEditRequest("move_node", NodeId: node.Id, X: node.X, Y: node.Y));

            if (res.Ok && res.Data is not null)
            {
                ApplyDocument(res.Data);
                SelectNode(prevId);
                _onTransactionChanged();
                StatusMessage = $"Moved node '{prevId}' to ({node.X:0.#}, {node.Y:0.#}).";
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

    public void AddNode()
    {
        if (SelectedGraphAsset is null)
        {
            StatusMessage = "Select a graph asset first.";
            return;
        }

        try
        {
            AssetOperationResult<GraphDocumentResult> res = _assets.Graph.Edit(
                SelectedGraphAsset.VirtualPath,
                new GraphEditRequest(
                    "add_node",
                    NodeId: string.IsNullOrWhiteSpace(NewNodeIdInput) ? null : NewNodeIdInput.Trim(),
                    NodeType: string.IsNullOrWhiteSpace(NewNodeTypeInput) ? "ConstantFloat" : NewNodeTypeInput.Trim(),
                    Label: string.IsNullOrWhiteSpace(NewNodeIdInput) ? "room" : NewNodeIdInput.Trim(),
                    X: 140.0 * (Nodes.Count % 4),
                    Y: 110.0 * (Nodes.Count / 4),
                    GroupIndex: 0));

            if (res.Ok && res.Data is not null)
            {
                ApplyDocument(res.Data);
                _onTransactionChanged();
                StatusMessage = $"Added node to '{SelectedGraphAsset.VirtualPath}' ({Nodes.Count} total).";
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
            StatusMessage = "Select a source node and enter Target Node ID.";
            return;
        }

        try
        {
            string srcId = SelectedNode.Id;
            string dstId = ConnectTargetNodeIdInput.Trim();
            AssetOperationResult<GraphDocumentResult> res = _assets.Graph.Edit(
                SelectedGraphAsset.VirtualPath,
                new GraphEditRequest("connect_edge", NodeId: srcId, TargetNodeId: dstId));

            if (res.Ok && res.Data is not null)
            {
                ApplyDocument(res.Data);
                SelectNode(srcId);
                _onTransactionChanged();
                StatusMessage = $"Connected '{srcId}' -> '{dstId}'.";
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

    public void DisconnectSelectedNode()
    {
        if (SelectedGraphAsset is null || SelectedNode is null || string.IsNullOrWhiteSpace(ConnectTargetNodeIdInput))
        {
            StatusMessage = "Select a source node and enter Target Node ID to disconnect.";
            return;
        }

        try
        {
            string srcId = SelectedNode.Id;
            string dstId = ConnectTargetNodeIdInput.Trim();
            AssetOperationResult<GraphDocumentResult> res = _assets.Graph.Edit(
                SelectedGraphAsset.VirtualPath,
                new GraphEditRequest("disconnect_edge", NodeId: srcId, TargetNodeId: dstId));

            if (res.Ok && res.Data is not null)
            {
                ApplyDocument(res.Data);
                SelectNode(srcId);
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
            AssetOperationResult<GraphDocumentResult> res = _assets.Graph.Edit(
                SelectedGraphAsset.VirtualPath,
                new GraphEditRequest(
                    "set_node_property",
                    NodeId: id,
                    PropertyKey: EditPropertyKey.Trim(),
                    PropertyValue: EditPropertyValue));

            if (res.Ok && res.Data is not null)
            {
                ApplyDocument(res.Data);
                SelectNode(id);
                _onTransactionChanged();
                StatusMessage = $"Updated '{EditPropertyKey.Trim()}' on node '{id}'.";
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

    private void ApplyDocument(GraphDocumentResult doc)
    {
        LoadedFormat = doc.Format;
        Nodes.Clear();
        Edges.Clear();
        Diagnostics.Clear();

        var nodeMap = new Dictionary<string, GraphNodeViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (GraphNodeDto n in doc.Nodes)
        {
            var vm = new GraphNodeViewModel(n);
            Nodes.Add(vm);
            nodeMap[n.Id] = vm;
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
                    src.X + NodeCenterOffsetX,
                    src.Y + NodeCenterOffsetY,
                    dst.X + NodeCenterOffsetX,
                    dst.Y + NodeCenterOffsetY));
            }
        }

        foreach (EditorDiagnostic d in doc.Diagnostics)
        {
            Diagnostics.Add(d);
        }

        OnPropertyChanged(nameof(HasNoNodes));
        OnPropertyChanged(nameof(GraphStatsText));
    }

    private void SyncEdgesForNode(GraphNodeViewModel node)
    {
        double cx = node.X + NodeCenterOffsetX;
        double cy = node.Y + NodeCenterOffsetY;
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
