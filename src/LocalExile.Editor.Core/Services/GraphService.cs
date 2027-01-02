using System.Globalization;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Client.AssetPipeline.Terrain;
using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Diff;
using LocalExile.Editor.Core.Transactions;

namespace LocalExile.Editor.Core.Services;

public sealed record GraphNodeDto(
    string Id,
    string Label,
    string Kind,
    double X,
    double Y,
    IReadOnlyDictionary<string, string> Properties);

public sealed record GraphEdgeDto(
    string Id,
    string SourceId,
    string TargetId,
    string? Label = null);

public sealed record GraphGroupDto(
    int GroupIndex,
    double X,
    double Y,
    uint BackgroundOverride,
    int MaxOrbit);

public sealed record GraphDocumentResult(
    string VirtualPath,
    string Source,
    string Format,
    IReadOnlyList<GraphNodeDto> Nodes,
    IReadOnlyList<GraphEdgeDto> Edges,
    IReadOnlyList<EditorDiagnostic> Diagnostics,
    IReadOnlyList<GraphGroupDto>? Groups = null,
    IReadOnlyList<byte>? Orbits = null);

public sealed record GraphNodeMoveItem(
    string NodeId,
    double X,
    double Y,
    int? GroupIndex = null);

public sealed record GraphSubgraphNodeItem(
    string LocalKey,
    string? NodeType = null,
    string? Label = null,
    double X = 0,
    double Y = 0,
    uint? Orbit = null,
    uint? OrbitIndex = null,
    string? Stage = null);

public sealed record GraphSubgraphEdgeItem(
    string SourceLocalKey,
    string TargetLocalKey,
    string? SourcePort = null,
    string? TargetPort = null,
    bool Bidirectional = false);

public sealed record GraphEditRequest(
    string Action,
    string? NodeId = null,
    string? TargetNodeId = null,
    string? NodeType = null,
    string? Label = null,
    double? X = null,
    double? Y = null,
    string? PropertyKey = null,
    string? PropertyValue = null,
    int? GroupIndex = null,
    uint? Orbit = null,
    uint? OrbitIndex = null,
    string? Stage = null,
    string? SourcePort = null,
    string? TargetPort = null,
    bool? Bidirectional = null,
    IReadOnlyList<GraphNodeMoveItem>? NodeMoves = null,
    IReadOnlyList<string>? NodeIds = null,
    IReadOnlyList<GraphSubgraphNodeItem>? SubgraphNodes = null,
    IReadOnlyList<GraphSubgraphEdgeItem>? SubgraphEdges = null);

public sealed record PassiveSkillQuickAddCandidate(
    uint GraphId,
    string Id,
    string Name,
    string Role);

/// <summary>
/// Unified headless graph inspection and mutation service covering <c>.psg</c>, <c>.dgr</c>,
/// <c>.tgr</c>, <c>.fxgraph</c>, and <c>.mat</c> assets. Shared identically by the Avalonia
/// Graph Editor and <c>le-editor-mcp</c>.
/// </summary>
public sealed class GraphService
{
    public static readonly IReadOnlySet<string> SupportedExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".psg", ".dgr", ".tgr", ".fxgraph", ".mat",
        };

    // Standard PoE 1 (3.x) passive tree orbit radii in world units.
    private static readonly double[] PsgOrbitRadii = [0, 82, 162, 335, 493, 662, 846, 1080];

    // Standard PoE non-uniform orbit angles (degrees clockwise from north) for 16-slot and 40-slot orbits.
    private static readonly double[] PsgOrbitAngles16Deg =
        [0, 30, 45, 60, 90, 120, 135, 150, 180, 210, 225, 240, 270, 300, 315, 330];

    private static readonly double[] PsgOrbitAngles40Deg =
    [
        0, 10, 20, 30, 40, 45, 50, 60, 70, 80,
        90, 100, 110, 120, 130, 135, 140, 150, 160, 170,
        180, 190, 200, 210, 220, 225, 230, 240, 250, 260,
        270, 280, 290, 300, 310, 315, 320, 330, 340, 350,
    ];

    private sealed record PassiveSkillMeta(
        string Id,
        string Name,
        string IconDdsFile,
        bool IsKeystone,
        bool IsNotable,
        bool IsJewelSocket,
        bool IsMastery,
        bool IsMultipleChoice,
        bool IsAscendancyStartingNode,
        bool IsAnointmentOnly = false,
        bool IsProxy = false,
        bool IsExpansion = false,
        string? AscendancyId = null,
        string? AscendancyBackground = null,
        string? MasteryInactiveIcon = null,
        string? MasteryActiveIcon = null,
        string? MasteryEffectImage = null);

    private readonly DocumentSession _session;
    private readonly PsgService _psg;
    private readonly TerrainService _terrain;
    private readonly ShaderEnvService _shaderEnv;
    private readonly DataTableService? _data;
    private readonly object _passiveMetaLock = new();
    private IReadOnlyDictionary<uint, PassiveSkillMeta>? _passiveMetaCache;

    public GraphService(
        DocumentSession session,
        PsgService psg,
        TerrainService terrain,
        ShaderEnvService shaderEnv,
        DataTableService? data = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _psg = psg ?? throw new ArgumentNullException(nameof(psg));
        _terrain = terrain ?? throw new ArgumentNullException(nameof(terrain));
        _shaderEnv = shaderEnv ?? throw new ArgumentNullException(nameof(shaderEnv));
        _data = data;
    }

    public static bool IsGraphExtension(string ext) => SupportedExtensions.Contains(ext);

    public void InvalidatePassiveSkillMetadataCache()
    {
        lock (_passiveMetaLock)
        {
            _passiveMetaCache = null;
        }
    }

    public IReadOnlyList<PassiveSkillQuickAddCandidate> SearchPassiveSkillCandidates(
        string? query,
        IReadOnlySet<uint>? excludeGraphIds = null,
        int limit = 25)
    {
        IReadOnlyDictionary<uint, PassiveSkillMeta> metaMap = GetPassiveSkillMetadata();
        if (metaMap.Count == 0 || limit <= 0)
        {
            return [];
        }

        string q = (query ?? string.Empty).Trim();
        var scored = new List<(int Score, PassiveSkillQuickAddCandidate Candidate)>();
        foreach (KeyValuePair<uint, PassiveSkillMeta> kv in metaMap)
        {
            if (excludeGraphIds is not null && excludeGraphIds.Contains(kv.Key))
            {
                continue;
            }

            PassiveSkillMeta m = kv.Value;
            string role = m.IsKeystone ? "Keystone"
                : m.IsNotable ? "Notable"
                : m.IsJewelSocket ? "JewelSocket"
                : m.IsMastery ? "Mastery"
                : "Small";

            int score;
            if (q.Length == 0)
            {
                score = m.IsKeystone ? 40 : m.IsNotable ? 30 : m.IsJewelSocket ? 20 : 10;
            }
            else if (kv.Key.ToString(CultureInfo.InvariantCulture).Equals(q, StringComparison.Ordinal))
            {
                score = 100;
            }
            else if (!string.IsNullOrEmpty(m.Name) && m.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
            {
                score = 90;
            }
            else if (!string.IsNullOrEmpty(m.Name) && m.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                score = 70;
            }
            else if (!string.IsNullOrEmpty(m.Id) && m.Id.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                score = 50;
            }
            else if (role.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                score = 35;
            }
            else
            {
                continue;
            }

            scored.Add((score, new PassiveSkillQuickAddCandidate(kv.Key, m.Id, m.Name, role)));
        }

        scored.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0)
            {
                return cmp;
            }

            int nameCmp = string.Compare(a.Candidate.Name, b.Candidate.Name, StringComparison.OrdinalIgnoreCase);
            return nameCmp != 0 ? nameCmp : a.Candidate.GraphId.CompareTo(b.Candidate.GraphId);
        });

        var result = new List<PassiveSkillQuickAddCandidate>(Math.Min(limit, scored.Count));
        for (int i = 0; i < scored.Count && result.Count < limit; i++)
        {
            result.Add(scored[i].Candidate);
        }

        return result;
    }

    public GraphDocumentResult Inspect(string virtualPath)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        string ext = Path.GetExtension(canonical).ToLowerInvariant();

        return ext switch
        {
            ".psg" => InspectPsg(canonical),
            ".dgr" or ".tgr" => InspectTerrainGraph(canonical, ext),
            ".fxgraph" => InspectFxGraph(canonical),
            ".mat" => InspectMaterialGraph(canonical),
            _ => throw new EditorException(
                EditorErrorCodes.UnsupportedFormat,
                $"Unsupported graph extension '{ext}'. Expected: .psg, .dgr, .tgr, .fxgraph, or .mat."),
        };
    }

    public AssetOperationResult<GraphDocumentResult> Edit(string virtualPath, GraphEditRequest req, bool dryRun = false)
    {
        ArgumentNullException.ThrowIfNull(req);
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        string ext = Path.GetExtension(canonical).ToLowerInvariant();
        string action = (req.Action ?? string.Empty).Trim().ToLowerInvariant();

        return ext switch
        {
            ".psg" => EditPsg(canonical, req, action, dryRun),
            ".dgr" or ".tgr" => EditTerrainGraph(canonical, req, action, dryRun),
            ".fxgraph" => EditFxGraph(canonical, req, action, dryRun),
            ".mat" => EditMaterialGraph(canonical, req, action, dryRun),
            _ => throw new EditorException(
                EditorErrorCodes.UnsupportedFormat,
                $"Unsupported graph extension '{ext}'. Expected: .psg, .dgr, .tgr, .fxgraph, or .mat."),
        };
    }

    private GraphDocumentResult InspectPsg(string canonical)
    {
        byte[] bytes = _session.Workspace.ReadBytes(canonical, out string source);
        PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(bytes, canonical);
        IReadOnlyList<EditorDiagnostic> diags = PassiveSkillGraphCodec.Instance
            .Validate(doc, canonical)
            .Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical))
            .ToList();

        IReadOnlyDictionary<uint, PassiveSkillMeta> passiveMeta = GetPassiveSkillMetadata();
        var nodes = new List<GraphNodeDto>();
        var edges = new List<GraphEdgeDto>();
        var groups = new List<GraphGroupDto>(doc.Groups.Count);
        var rootSet = doc.Roots.ToHashSet();

        for (int gIdx = 0; gIdx < doc.Groups.Count; gIdx++)
        {
            PassiveSkillGraphGroup g = doc.Groups[gIdx];
            int maxOrbit = 0;
            foreach (PassiveSkillGraphNode n in g.Nodes)
            {
                if ((int)n.Orbit > maxOrbit)
                {
                    maxOrbit = (int)n.Orbit;
                }

                nodes.Add(BuildPsgNodeDto(doc.Orbits, gIdx, g.X, g.Y, g.BackgroundOverride, n, rootSet.Contains(n.Id), passiveMeta));

                string id = n.Id.ToString(CultureInfo.InvariantCulture);
                foreach (uint target in n.Connections)
                {
                    string targetId = target.ToString(CultureInfo.InvariantCulture);
                    edges.Add(new GraphEdgeDto($"{id}->{targetId}", id, targetId));
                }
            }

            groups.Add(new GraphGroupDto(gIdx, g.X, g.Y, g.BackgroundOverride, maxOrbit));
        }

        return new GraphDocumentResult(canonical, source, "psg", nodes, edges, diags, groups, doc.Orbits);
    }

    private GraphDocumentResult InspectTerrainGraph(string canonical, string ext)
    {
        byte[] bytes = _session.Workspace.ReadBytes(canonical, out string source);
        TerrainGraphDocument doc = TerrainGraphCodec.Instance.Parse(bytes, canonical);
        IReadOnlyList<EditorDiagnostic> diags = TerrainGraphCodec.Instance
            .Validate(doc, canonical)
            .Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical))
            .ToList();

        var nodes = new List<GraphNodeDto>(doc.Nodes.Count);
        var edges = new List<GraphEdgeDto>(doc.Edges.Count);

        for (int i = 0; i < doc.Nodes.Count; i++)
        {
            TerrainGraphNode n = doc.Nodes[i];
            string id = i.ToString(CultureInfo.InvariantCulture);
            string tag = string.IsNullOrWhiteSpace(n.Tag) ? $"Room {i}" : n.Tag;
            var props = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["nodeIndex"] = id,
                ["tag"] = n.Tag ?? string.Empty,
                ["x"] = n.X.ToString(CultureInfo.InvariantCulture),
                ["y"] = n.Y.ToString(CultureInfo.InvariantCulture),
                ["edgeCount"] = n.EdgeTargets.Count.ToString(CultureInfo.InvariantCulture),
            };

            nodes.Add(new GraphNodeDto(id, tag, ext.TrimStart('.'), n.X * 140.0, n.Y * 110.0, props));
        }

        for (int eIdx = 0; eIdx < doc.Edges.Count; eIdx++)
        {
            TerrainGraphEdge edge = doc.Edges[eIdx];
            if (edge.Tokens.Count >= 2 && edge.Tokens[0].IsInt && edge.Tokens[1].IsInt)
            {
                string srcId = edge.Tokens[0].AsInt().ToString(CultureInfo.InvariantCulture);
                string dstId = edge.Tokens[1].AsInt().ToString(CultureInfo.InvariantCulture);
                edges.Add(new GraphEdgeDto($"{srcId}->{dstId}", srcId, dstId));
            }
        }

        return new GraphDocumentResult(canonical, source, ext.TrimStart('.'), nodes, edges, diags);
    }

    private GraphDocumentResult InspectFxGraph(string canonical)
    {
        byte[] bytes = _session.Workspace.ReadBytes(canonical, out string source);
        FxGraphDocument doc = FxGraphParser.Parse(bytes, requireStrictEncoding: false);
        FxGraphValidationResult val = FxGraphParser.ValidateDocument(doc, new FxGraphValidationOptions(RequireStrictEncoding: false));
        IReadOnlyList<EditorDiagnostic> diags = BuildFxGraphDiags(val, canonical);

        var nodes = new List<GraphNodeDto>(doc.Nodes.Count);
        for (int i = 0; i < doc.Nodes.Count; i++)
        {
            FxGraphNode n = doc.Nodes[i];
            string id = BuildFxNodeId(n);
            double x = n.UiPosition is { Count: >= 2 } ? n.UiPosition[0] : (i % 4) * 220.0 + 40.0;
            double y = n.UiPosition is { Count: >= 2 } ? n.UiPosition[1] : (i / 4) * 120.0 + 40.0;
            var props = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["type"] = n.Type,
                ["index"] = n.Index.ToString(CultureInfo.InvariantCulture),
                ["stage"] = n.Stage ?? string.Empty,
                ["parameterCount"] = (n.Parameters?.Count ?? 0).ToString(CultureInfo.InvariantCulture),
            };

            nodes.Add(new GraphNodeDto(id, $"{n.Type} [{n.Index}]", n.Stage ?? "fxnode", x, y, props));
        }

        var edges = new List<GraphEdgeDto>(doc.Links.Count);
        for (int i = 0; i < doc.Links.Count; i++)
        {
            FxGraphLink l = doc.Links[i];
            string srcId = $"{l.Src.Type}:{l.Src.Index}";
            string dstId = $"{l.Dst.Type}:{l.Dst.Index}";
            string? label = (l.Src.Variable, l.Dst.Variable) switch
            {
                (not null, not null) => $"{l.Src.Variable} -> {l.Dst.Variable}",
                (not null, null) => l.Src.Variable,
                (null, not null) => l.Dst.Variable,
                _ => null,
            };
            edges.Add(new GraphEdgeDto($"link_{i}", srcId, dstId, label));
        }

        return new GraphDocumentResult(canonical, source, "fxgraph", nodes, edges, diags);
    }

    private GraphDocumentResult InspectMaterialGraph(string canonical)
        => BuildMaterialGraphDocumentResult(canonical, _shaderEnv.InspectMaterial(canonical));

    private static GraphDocumentResult BuildMaterialGraphDocumentResult(string canonical, MaterialInspectResult mat)
    {
        var nodes = new List<GraphNodeDto>();
        var edges = new List<GraphEdgeDto>();

        var rootProps = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["isJson"] = mat.IsJson ? "true" : "false",
            ["version"] = mat.Version?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            ["defaultGraphInstance"] = mat.DefaultGraphInstance ?? string.Empty,
            ["keys"] = string.Join(", ", mat.TopLevelKeys),
        };
        nodes.Add(new GraphNodeDto("mat:root", Path.GetFileName(canonical), "material", 60, 120, rootProps));

        int row = 0;
        foreach (string fx in mat.ReferencedFxGraphs)
        {
            string id = $"fx:{row}";
            nodes.Add(new GraphNodeDto(id, Path.GetFileName(fx), "fxgraph_ref", 340, 40 + row * 95, new Dictionary<string, string>
            {
                ["path"] = fx,
                ["kind"] = "fxgraph",
            }));
            edges.Add(new GraphEdgeDto($"mat->fx:{row}", "mat:root", id, "graph"));
            row++;
        }

        int texRow = 0;
        foreach (string tex in mat.ReferencedTextures)
        {
            string id = $"tex:{texRow}";
            nodes.Add(new GraphNodeDto(id, Path.GetFileName(tex), "texture_ref", 340, 40 + (row + texRow) * 95, new Dictionary<string, string>
            {
                ["path"] = tex,
                ["kind"] = "texture",
            }));
            edges.Add(new GraphEdgeDto($"mat->tex:{texRow}", "mat:root", id, "texture"));
            texRow++;
        }

        return new GraphDocumentResult(canonical, mat.Source, "mat", nodes, edges, mat.Diagnostics);
    }

    private AssetOperationResult<GraphDocumentResult> EditPsg(string canonical, GraphEditRequest req, string action, bool dryRun)
    {
        AssetOperationResult<PsgInspectResult> op = action switch
        {
            "move_node" => MovePsgNode(canonical, req, dryRun),
            "batch_move_nodes" => BatchMovePsgNodes(canonical, req, dryRun),
            "add_node" => AddPsgNode(canonical, req, dryRun),
            "remove_node" => _psg.Edit(canonical, new PsgEditRequest("remove_node", NodeId: ParseUIntId(req.NodeId, "nodeId")), dryRun),
            "batch_delete_nodes" => BatchDeletePsgNodes(canonical, req, dryRun),
            "paste_subgraph" => PastePsgSubgraph(canonical, req, dryRun),
            "connect_edge" => _psg.ConnectNodes(
                canonical,
                ParseUIntId(req.NodeId, "nodeId"),
                ParseUIntId(req.TargetNodeId, "targetNodeId"),
                bidirectional: req.Bidirectional ?? false,
                dryRun: dryRun),
            "disconnect_edge" => _psg.Edit(
                canonical,
                new PsgEditRequest("disconnect", NodeId: ParseUIntId(req.NodeId, "nodeId"), TargetNodeId: ParseUIntId(req.TargetNodeId, "targetNodeId")),
                dryRun),
            "set_node_property" => SetPsgNodeProperty(canonical, req, dryRun),
            _ => throw new EditorException(
                EditorErrorCodes.InvalidArgument,
                $"Unsupported .psg graph action '{req.Action}'. Expected: move_node, batch_move_nodes, add_node, remove_node, batch_delete_nodes, paste_subgraph, connect_edge, disconnect_edge, set_node_property."),
        };

        return WrapGraphResult(canonical, op, dryRun, data => BuildPsgGraphDocumentResult(canonical, data));
    }

    private AssetOperationResult<PsgInspectResult> SetPsgNodeProperty(string canonical, GraphEditRequest req, bool dryRun)
    {
        uint nodeId = ParseUIntId(req.NodeId, "nodeId");
        string rawKey = (req.PropertyKey ?? string.Empty).Trim();
        string key = rawKey.ToLowerInvariant();
        if (string.IsNullOrEmpty(key))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "'propertyKey' is required.");
        }

        string rawValue = req.PropertyValue ?? throw new EditorException(EditorErrorCodes.InvalidArgument, "'propertyValue' is required.");
        string trimmedValue = rawValue.Trim();

        byte[] bytes = _session.Workspace.ReadBytes(canonical, out _);
        PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(bytes, canonical);

        int groupIdx = -1;
        int nodeIdx = -1;
        for (int g = 0; g < doc.Groups.Count; g++)
        {
            IReadOnlyList<PassiveSkillGraphNode> groupNodes = doc.Groups[g].Nodes;
            for (int n = 0; n < groupNodes.Count; n++)
            {
                if (groupNodes[n].Id == nodeId)
                {
                    groupIdx = g;
                    nodeIdx = n;
                    break;
                }
            }

            if (groupIdx >= 0)
            {
                break;
            }
        }

        if (groupIdx < 0)
        {
            throw new EditorException(EditorErrorCodes.NotFound, $"Node '{nodeId}' not found in '{canonical}'.");
        }

        var groups = doc.Groups.ToList();
        var roots = doc.Roots.ToList();
        PassiveSkillGraphGroup group = groups[groupIdx];
        PassiveSkillGraphNode node = group.Nodes[nodeIdx];
        var changes = new List<SemanticDiffEntry>();

        switch (key)
        {
            case "orbit":
            {
                uint orbit = ParseUIntId(trimmedValue, "orbit");
                var updatedNodes = group.Nodes.ToList();
                updatedNodes[nodeIdx] = node with { Orbit = orbit };
                groups[groupIdx] = group with { Nodes = updatedNodes };
                changes.Add(new SemanticDiffEntry("modified", $"node:{nodeId}.orbit", node.Orbit.ToString(CultureInfo.InvariantCulture), orbit.ToString(CultureInfo.InvariantCulture)));
                break;
            }

            case "orbitindex":
            {
                uint orbitIndex = ParseUIntId(trimmedValue, "orbitIndex");
                var updatedNodes = group.Nodes.ToList();
                updatedNodes[nodeIdx] = node with { OrbitIndex = orbitIndex };
                groups[groupIdx] = group with { Nodes = updatedNodes };
                changes.Add(new SemanticDiffEntry("modified", $"node:{nodeId}.orbitIndex", node.OrbitIndex.ToString(CultureInfo.InvariantCulture), orbitIndex.ToString(CultureInfo.InvariantCulture)));
                break;
            }

            case "groupx":
            {
                if (!float.TryParse(trimmedValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float gx) || !float.IsFinite(gx))
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'groupX' must be a finite number.");
                }

                groups[groupIdx] = group with { X = gx };
                changes.Add(new SemanticDiffEntry("modified", $"groups[{groupIdx}].x", group.X.ToString("0.##", CultureInfo.InvariantCulture), gx.ToString("0.##", CultureInfo.InvariantCulture)));
                break;
            }

            case "groupy":
            {
                if (!float.TryParse(trimmedValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float gy) || !float.IsFinite(gy))
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'groupY' must be a finite number.");
                }

                groups[groupIdx] = group with { Y = gy };
                changes.Add(new SemanticDiffEntry("modified", $"groups[{groupIdx}].y", group.Y.ToString("0.##", CultureInfo.InvariantCulture), gy.ToString("0.##", CultureInfo.InvariantCulture)));
                break;
            }

            case "groupindex":
            {
                int targetGroupIdx = ParseIntId(trimmedValue, "groupIndex");
                if (targetGroupIdx < 0 || targetGroupIdx >= groups.Count)
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, $"Invalid groupIndex '{targetGroupIdx}' (group count: {groups.Count}).");
                }

                if (targetGroupIdx != groupIdx)
                {
                    var oldNodes = group.Nodes.ToList();
                    oldNodes.RemoveAt(nodeIdx);
                    groups[groupIdx] = group with { Nodes = oldNodes };

                    PassiveSkillGraphGroup targetGroup = groups[targetGroupIdx];
                    groups[targetGroupIdx] = targetGroup with { Nodes = [.. targetGroup.Nodes, node] };
                }

                changes.Add(new SemanticDiffEntry("modified", $"node:{nodeId}.groupIndex", groupIdx.ToString(CultureInfo.InvariantCulture), targetGroupIdx.ToString(CultureInfo.InvariantCulture)));
                break;
            }

            case "isroot":
            {
                if (!bool.TryParse(trimmedValue, out bool isRoot))
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'isRoot' must be 'true' or 'false'.");
                }

                bool wasRoot = roots.Contains(nodeId);
                if (isRoot && !wasRoot)
                {
                    roots.Add(nodeId);
                }
                else if (!isRoot && wasRoot)
                {
                    roots.RemoveAll(r => r == nodeId);
                }

                changes.Add(new SemanticDiffEntry("modified", $"node:{nodeId}.isRoot", wasRoot ? "true" : "false", isRoot ? "true" : "false"));
                break;
            }

            case "nodeid":
            {
                uint newNodeId = ParseUIntId(trimmedValue, "nodeId");
                if (newNodeId != nodeId)
                {
                    if (groups.Any(g => g.Nodes.Any(n => n.Id == newNodeId)))
                    {
                        return AssetOperationResult<PsgInspectResult>.Failure(
                            EditorErrorCodes.ValidationFailed,
                            $"Duplicate node ID {newNodeId} already exists in '{canonical}'.",
                            [new EditorDiagnostic("PSG_DUP_NODE", "error", canonical, $"node:{newNodeId}", $"Node {newNodeId} already exists.")],
                            dryRun: dryRun);
                    }

                    for (int g = 0; g < groups.Count; g++)
                    {
                        bool groupModified = false;
                        var updatedNodes = groups[g].Nodes.ToList();
                        for (int n = 0; n < updatedNodes.Count; n++)
                        {
                            PassiveSkillGraphNode cur = updatedNodes[n];
                            uint nextId = cur.Id == nodeId ? newNodeId : cur.Id;
                            bool connModified = cur.Connections.Contains(nodeId);
                            IReadOnlyList<uint> nextConns = connModified
                                ? cur.Connections.Select(c => c == nodeId ? newNodeId : c).ToList()
                                : cur.Connections;
                            if (nextId != cur.Id || connModified)
                            {
                                updatedNodes[n] = cur with { Id = nextId, Connections = nextConns };
                                groupModified = true;
                            }
                        }

                        if (groupModified)
                        {
                            groups[g] = groups[g] with { Nodes = updatedNodes };
                        }
                    }

                    for (int r = 0; r < roots.Count; r++)
                    {
                        if (roots[r] == nodeId)
                        {
                            roots[r] = newNodeId;
                        }
                    }
                }

                changes.Add(new SemanticDiffEntry("modified", $"node:{nodeId}.nodeId", nodeId.ToString(CultureInfo.InvariantCulture), newNodeId.ToString(CultureInfo.InvariantCulture)));
                break;
            }

            default:
                throw new EditorException(
                    EditorErrorCodes.InvalidArgument,
                    $"Unsupported .psg node property '{req.PropertyKey}'. Expected: orbit, orbitIndex, groupX, groupY, groupIndex, isRoot, nodeId.");
        }

        PassiveSkillGraphDocument updated = doc with { Groups = groups, Roots = roots };
        var diff = new SemanticDiff($"Set .psg property '{rawKey}' on node {nodeId} in {canonical}.", changes);
        return _psg.Save(canonical, updated, $"psg_set_property:{key}", diff, dryRun);
    }

    private AssetOperationResult<PsgInspectResult> MovePsgNode(string canonical, GraphEditRequest req, bool dryRun)
    {
        if (!req.X.HasValue || !req.Y.HasValue || !double.IsFinite(req.X.Value) || !double.IsFinite(req.Y.Value))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "'x' and 'y' must be finite numbers for move_node.");
        }

        int groupIndex;
        double offsetX = 0.0;
        double offsetY = 0.0;
        if (req.GroupIndex.HasValue)
        {
            groupIndex = req.GroupIndex.Value;
        }
        else
        {
            uint nodeId = ParseUIntId(req.NodeId, "nodeId");
            byte[] bytes = _session.Workspace.ReadBytes(canonical, out _);
            PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(bytes, canonical);
            groupIndex = -1;
            for (int i = 0; i < doc.Groups.Count; i++)
            {
                PassiveSkillGraphNode? match = doc.Groups[i].Nodes.FirstOrDefault(n => n.Id == nodeId);
                if (match is not null)
                {
                    groupIndex = i;
                    (offsetX, offsetY) = ComputePsgOrbitOffset(doc.Orbits, match);
                    break;
                }
            }

            if (groupIndex < 0)
            {
                throw new EditorException(EditorErrorCodes.NotFound, $"Node '{nodeId}' not found in '{canonical}'.");
            }
        }

        float targetGroupX = (float)(req.X.Value - offsetX);
        float targetGroupY = (float)(req.Y.Value - offsetY);
        return _psg.Edit(canonical, new PsgEditRequest("move_group", GroupIndex: groupIndex, X: targetGroupX, Y: targetGroupY), dryRun);
    }

    private AssetOperationResult<PsgInspectResult> BatchMovePsgNodes(string canonical, GraphEditRequest req, bool dryRun)
    {
        if (req.NodeMoves is null || req.NodeMoves.Count == 0)
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "'nodeMoves' must contain at least one item for batch_move_nodes.");
        }

        byte[] bytes = _session.Workspace.ReadBytes(canonical, out _);
        PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(bytes, canonical);

        var nodeLookup = new Dictionary<uint, (int GroupIndex, double OffsetX, double OffsetY)>();
        for (int i = 0; i < doc.Groups.Count; i++)
        {
            foreach (PassiveSkillGraphNode n in doc.Groups[i].Nodes)
            {
                (double ox, double oy) = ComputePsgOrbitOffset(doc.Orbits, n);
                nodeLookup[n.Id] = (i, ox, oy);
            }
        }

        var movesByGroup = new Dictionary<int, PsgGroupMove>();
        foreach (GraphNodeMoveItem item in req.NodeMoves)
        {
            if (!double.IsFinite(item.X) || !double.IsFinite(item.Y))
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, "'x' and 'y' must be finite numbers for batch_move_nodes.");
            }

            int groupIndex;
            double offsetX = 0.0;
            double offsetY = 0.0;
            if (item.GroupIndex.HasValue)
            {
                groupIndex = item.GroupIndex.Value;
            }
            else
            {
                uint nodeId = ParseUIntId(item.NodeId, "nodeId");
                if (!nodeLookup.TryGetValue(nodeId, out var info))
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"Node '{nodeId}' not found in '{canonical}'.");
                }

                groupIndex = info.GroupIndex;
                offsetX = info.OffsetX;
                offsetY = info.OffsetY;
            }

            movesByGroup[groupIndex] = new PsgGroupMove(groupIndex, (float)(item.X - offsetX), (float)(item.Y - offsetY));
        }

        return _psg.Edit(
            canonical,
            new PsgEditRequest("batch_move_nodes", GroupMoves: movesByGroup.Values.ToList()),
            dryRun);
    }

    private AssetOperationResult<PsgInspectResult> BatchDeletePsgNodes(string canonical, GraphEditRequest req, bool dryRun)
    {
        if (req.NodeIds is null || req.NodeIds.Count == 0)
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "'nodeIds' must contain at least one node ID for batch_delete_nodes.");
        }

        var parsedIds = new List<uint>(req.NodeIds.Count);
        foreach (string rawId in req.NodeIds)
        {
            parsedIds.Add(ParseUIntId(rawId, "nodeId"));
        }

        return _psg.Edit(canonical, new PsgEditRequest("batch_delete_nodes", NodeIds: parsedIds), dryRun);
    }

    private AssetOperationResult<PsgInspectResult> PastePsgSubgraph(string canonical, GraphEditRequest req, bool dryRun)
    {
        if (req.SubgraphNodes is null || req.SubgraphNodes.Count == 0)
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "'subgraphNodes' must contain at least one node for paste_subgraph.");
        }

        byte[] bytes = _session.Workspace.ReadBytes(canonical, out _);
        PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(bytes, canonical);
        var existingPsgIds = doc.Groups.SelectMany(static g => g.Nodes).Select(static n => n.Id).ToHashSet();
        var groups = doc.Groups.ToList();
        var keyToNodeId = new Dictionary<string, uint>(StringComparer.Ordinal);
        var nodeIdToGroupIdx = new Dictionary<uint, int>();
        var pendingValidIds = new HashSet<uint>();
        var changes = new List<SemanticDiffEntry>();
        bool isAtlas = canonical.Contains("atlas", StringComparison.OrdinalIgnoreCase);
        bool metadataDirty = false;

        foreach (GraphSubgraphNodeItem item in req.SubgraphNodes)
        {
            if (!double.IsFinite(item.X) || !double.IsFinite(item.Y))
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, "Subgraph node coordinates must be finite numbers.");
            }

            uint nodeId;
            if (_data is not null)
            {
                nodeId = _data.AllocateFreePassiveSkillGraphId(existingPsgIds);
            }
            else
            {
                uint maxId = existingPsgIds.DefaultIfEmpty(0u).Max();
                if (maxId + 1u < ushort.MaxValue)
                {
                    nodeId = maxId + 1u;
                }
                else
                {
                    nodeId = 1u;
                    while (nodeId < ushort.MaxValue && existingPsgIds.Contains(nodeId))
                    {
                        nodeId++;
                    }
                }
            }

            existingPsgIds.Add(nodeId);
            pendingValidIds.Add(nodeId);

            if (_data is not null && nodeId is >= 1u and < ushort.MaxValue)
            {
                AssetOperationResult<PassiveSkillEffectInfo?> ensureRes =
                    _data.EnsurePassiveSkillRowExists((ushort)nodeId, isAtlasSkill: isAtlas, dryRun: dryRun);
                if (!ensureRes.Ok)
                {
                    return AssetOperationResult<PsgInspectResult>.Failure(
                        ensureRes.ErrorCode ?? EditorErrorCodes.ValidationFailed,
                        $"Failed to ensure matching PassiveSkills.datc64 row for node {nodeId}: {ensureRes.ErrorMessage}",
                        ensureRes.Diagnostics,
                        dryRun: dryRun);
                }

                if (ensureRes.Mutated is { Count: > 0 } && !dryRun)
                {
                    metadataDirty = true;
                }
            }

            float gx = (float)item.X;
            float gy = (float)item.Y;
            int newGroupIdx = groups.Count;
            var newNode = new PassiveSkillGraphNode(nodeId, 0u, 0u, []);
            groups.Add(new PassiveSkillGraphGroup(gx, gy, 0u, 0u, 0, [newNode]));
            keyToNodeId[item.LocalKey] = nodeId;
            nodeIdToGroupIdx[nodeId] = newGroupIdx;
            changes.Add(new SemanticDiffEntry("added", $"groups[{newGroupIdx}].node:{nodeId}", null, $"({gx:0.##}, {gy:0.##})"));
        }

        if (metadataDirty)
        {
            InvalidatePassiveSkillMetadataCache();
        }

        if (req.SubgraphEdges is { Count: > 0 })
        {
            foreach (GraphSubgraphEdgeItem edge in req.SubgraphEdges)
            {
                if (!keyToNodeId.TryGetValue(edge.SourceLocalKey, out uint srcId)
                    || !keyToNodeId.TryGetValue(edge.TargetLocalKey, out uint dstId)
                    || srcId == dstId)
                {
                    continue;
                }

                int srcGroupIdx = nodeIdToGroupIdx[srcId];
                PassiveSkillGraphNode srcNode = groups[srcGroupIdx].Nodes[0];
                if (!srcNode.Connections.Contains(dstId))
                {
                    groups[srcGroupIdx] = groups[srcGroupIdx] with
                    {
                        Nodes = [srcNode with { Connections = [.. srcNode.Connections, dstId] }],
                    };
                    changes.Add(new SemanticDiffEntry("added", $"edge:{srcId}->{dstId}", null, $"{srcId}->{dstId}"));
                }

                if (edge.Bidirectional)
                {
                    int dstGroupIdx = nodeIdToGroupIdx[dstId];
                    PassiveSkillGraphNode dstNode = groups[dstGroupIdx].Nodes[0];
                    if (!dstNode.Connections.Contains(srcId))
                    {
                        groups[dstGroupIdx] = groups[dstGroupIdx] with
                        {
                            Nodes = [dstNode with { Connections = [.. dstNode.Connections, srcId] }],
                        };
                    }
                }
            }
        }

        PassiveSkillGraphDocument updated = doc with { Groups = groups };
        var diff = new SemanticDiff(
            $"Pasted {req.SubgraphNodes.Count} node(s) in {canonical}.",
            changes);
        return _psg.Save(canonical, updated, "psg_paste_subgraph", diff, dryRun, dryRun && _data is not null ? pendingValidIds : null);
    }

    private AssetOperationResult<PsgInspectResult> AddPsgNode(string canonical, GraphEditRequest req, bool dryRun)
    {
        if (req.X.HasValue && !double.IsFinite(req.X.Value))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'x' must be a finite number.");
        }

        if (req.Y.HasValue && !double.IsFinite(req.Y.Value))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'y' must be a finite number.");
        }

        byte[] bytes = _session.Workspace.ReadBytes(canonical, out _);
        PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(bytes, canonical);
        var existingPsgIds = doc.Groups.SelectMany(static g => g.Nodes).Select(static n => n.Id).ToHashSet();

        uint nodeId;
        if (!string.IsNullOrWhiteSpace(req.NodeId))
        {
            nodeId = ParseUIntId(req.NodeId, "nodeId");
        }
        else if (_data is not null)
        {
            nodeId = _data.AllocateFreePassiveSkillGraphId(existingPsgIds);
        }
        else
        {
            uint maxId = existingPsgIds.DefaultIfEmpty(0u).Max();
            if (maxId + 1u < ushort.MaxValue)
            {
                nodeId = maxId + 1u;
            }
            else
            {
                nodeId = 1u;
                while (nodeId < ushort.MaxValue && existingPsgIds.Contains(nodeId))
                {
                    nodeId++;
                }
            }
        }

        if (existingPsgIds.Contains(nodeId))
        {
            return AssetOperationResult<PsgInspectResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"Duplicate node ID {nodeId} already exists in '{canonical}'.",
                [new EditorDiagnostic("PSG_DUP_NODE", "error", canonical, $"node:{nodeId}", $"Node {nodeId} already exists.")],
                dryRun: dryRun);
        }

        uint orbit = req.Orbit ?? 0u;
        uint orbitIndex = req.OrbitIndex ?? 0u;
        bool createNewGroup = !req.GroupIndex.HasValue
                              && req.X.HasValue && req.Y.HasValue
                              && double.IsFinite(req.X.Value) && double.IsFinite(req.Y.Value);

        // Validate groupIndex, orbit, and orbitIndex BEFORE creating any PassiveSkills.datc64 row
        // so failed validation never leaks orphan rows.
        if (!createNewGroup)
        {
            int targetGroupIdx = req.GroupIndex ?? 0;
            if (targetGroupIdx < 0 || targetGroupIdx >= doc.Groups.Count)
            {
                throw new EditorException(
                    EditorErrorCodes.InvalidArgument,
                    $"Group index {targetGroupIdx} is out of bounds (group count: {doc.Groups.Count}).");
            }
        }

        EditorDiagnostic? orbitDiag = PsgService.ValidateOrbit(doc.Orbits, orbit, orbitIndex, canonical, nodeId);
        if (orbitDiag is not null)
        {
            return AssetOperationResult<PsgInspectResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                orbitDiag.Message,
                [orbitDiag],
                dryRun: dryRun);
        }

        int undoWatermark = _session.Transactions.UndoCount;
        bool createdPassiveRow = false;
        if (_data is not null && nodeId is >= 1u and < ushort.MaxValue)
        {
            bool isAtlas = canonical.Contains("atlas", StringComparison.OrdinalIgnoreCase);
            AssetOperationResult<PassiveSkillEffectInfo?> ensureRes =
                _data.EnsurePassiveSkillRowExists((ushort)nodeId, isAtlasSkill: isAtlas, dryRun: dryRun);
            if (!ensureRes.Ok)
            {
                return AssetOperationResult<PsgInspectResult>.Failure(
                    ensureRes.ErrorCode ?? EditorErrorCodes.ValidationFailed,
                    $"Failed to ensure matching PassiveSkills.datc64 row for node {nodeId}: {ensureRes.ErrorMessage}",
                    ensureRes.Diagnostics,
                    dryRun: dryRun);
            }

            if (ensureRes.Mutated is { Count: > 0 } && !dryRun)
            {
                createdPassiveRow = true;
                InvalidatePassiveSkillMetadataCache();
            }
        }

        HashSet<uint>? pendingValidIds = dryRun && _data is not null ? [nodeId] : null;
        AssetOperationResult<PsgInspectResult> psgResult;

        if (createNewGroup)
        {
            float gx = (float)req.X!.Value;
            float gy = (float)req.Y!.Value;
            var groups = doc.Groups.ToList();
            int newGroupIdx = groups.Count;
            var newNode = new PassiveSkillGraphNode(nodeId, orbit, orbitIndex, []);
            var newGroup = new PassiveSkillGraphGroup(gx, gy, 0u, 0u, 0, [newNode]);
            groups.Add(newGroup);

            PassiveSkillGraphDocument updated = doc with { Groups = groups };
            var diff = new SemanticDiff(
                $"Added node {nodeId} in new group {newGroupIdx} at ({gx:0.##}, {gy:0.##}) in {canonical}.",
                [
                    new SemanticDiffEntry("added", $"groups[{newGroupIdx}]", null, $"({gx:0.##}, {gy:0.##})"),
                    new SemanticDiffEntry("added", $"groups[{newGroupIdx}].node:{nodeId}", null, $"orbit={orbit}, idx={orbitIndex}"),
                ]);
            psgResult = _psg.Save(canonical, updated, "psg_add_node_at_pos", diff, dryRun, pendingValidIds);
        }
        else
        {
            psgResult = _psg.AddNode(
                canonical,
                nodeId,
                groupIndex: req.GroupIndex ?? 0,
                orbit: orbit,
                orbitIndex: orbitIndex,
                dryRun: dryRun,
                pendingValidPassiveSkillIds: pendingValidIds);
        }

        if (!psgResult.Ok && createdPassiveRow && !dryRun)
        {
            _session.Transactions.RollbackSince(_session.Workspace, undoWatermark);
            InvalidatePassiveSkillMetadataCache();
        }

        return psgResult;
    }

    private AssetOperationResult<GraphDocumentResult> EditTerrainGraph(string canonical, GraphEditRequest req, string action, bool dryRun)
    {
        TerrainEditRequest terrainReq = action switch
        {
            "move_node" => new TerrainEditRequest(
                "move_node",
                NodeIndex: ParseIntId(req.NodeId, "nodeId"),
                X: ScaleCoordinateToInt(req.X, 140.0, "x", required: true),
                Y: ScaleCoordinateToInt(req.Y, 110.0, "y", required: true)),
            "batch_move_nodes" => new TerrainEditRequest(
                "batch_move_nodes",
                NodeMoves: (req.NodeMoves is { Count: > 0 }
                    ? req.NodeMoves.Select(m => new TerrainNodeMove(
                        ParseIntId(m.NodeId, "nodeId"),
                        ScaleCoordinateToInt(m.X, 140.0, "x", required: true),
                        ScaleCoordinateToInt(m.Y, 110.0, "y", required: true))).ToList()
                    : throw new EditorException(EditorErrorCodes.InvalidArgument, "'nodeMoves' must contain at least one item for batch_move_nodes."))),
            "add_node" => new TerrainEditRequest(
                "add_node",
                X: ScaleCoordinateToInt(req.X, 140.0, "x", required: false),
                Y: ScaleCoordinateToInt(req.Y, 110.0, "y", required: false),
                Tag: req.Label ?? req.PropertyValue ?? "room"),
            "connect_edge" => new TerrainEditRequest(
                "connect_nodes",
                NodeIndex: ParseIntId(req.NodeId, "nodeId"),
                TargetNodeIndex: ParseIntId(req.TargetNodeId, "targetNodeIndex")),
            "disconnect_edge" => new TerrainEditRequest(
                "disconnect_nodes",
                NodeIndex: ParseIntId(req.NodeId, "nodeId"),
                TargetNodeIndex: ParseIntId(req.TargetNodeId, "targetNodeIndex")),
            "set_node_property" => BuildTerrainPropertyEditRequest(req),
            _ => throw new EditorException(
                EditorErrorCodes.InvalidArgument,
                $"Unsupported terrain graph action '{req.Action}'. Expected: move_node, add_node, connect_edge, disconnect_edge, set_node_property."),
        };

        AssetOperationResult<TerrainInspectResult> op = _terrain.Edit(canonical, terrainReq, dryRun);
        return WrapGraphResult(canonical, op, dryRun, data => BuildTerrainGraphDocumentResult(canonical, data));
    }

    private static TerrainEditRequest BuildTerrainPropertyEditRequest(GraphEditRequest req)
    {
        int nodeIndex = ParseIntId(req.NodeId, "nodeId");
        string key = (req.PropertyKey ?? "tag").Trim().ToLowerInvariant();
        return key switch
        {
            "" or "tag" => new TerrainEditRequest(
                "set_node_tag",
                NodeIndex: nodeIndex,
                Tag: req.PropertyValue ?? req.Label ?? throw new EditorException(EditorErrorCodes.InvalidArgument, "'propertyValue' or 'label' is required.")),
            "x" => new TerrainEditRequest(
                "move_node",
                NodeIndex: nodeIndex,
                X: ParseIntId(req.PropertyValue, "x")),
            "y" => new TerrainEditRequest(
                "move_node",
                NodeIndex: nodeIndex,
                Y: ParseIntId(req.PropertyValue, "y")),
            _ => throw new EditorException(
                EditorErrorCodes.InvalidArgument,
                $"Unsupported terrain graph node property '{req.PropertyKey}'. Expected: tag, x, y."),
        };
    }

    private AssetOperationResult<GraphDocumentResult> EditFxGraph(string canonical, GraphEditRequest req, string action, bool dryRun)
    {
        byte[] beforeBytes = _session.Workspace.ReadBytes(canonical, out _);
        FxGraphDocument doc = FxGraphParser.Parse(beforeBytes, requireStrictEncoding: false);
        string beforeText = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(beforeBytes));

        var nodes = doc.Nodes.ToList();
        var links = doc.Links.ToList();

        switch (action)
        {
            case "move_node":
            {
                int idx = FindFxNodeIndex(nodes, req.NodeId);
                double x = RequireFinite(req.X, "x");
                double y = RequireFinite(req.Y, "y");
                nodes[idx] = nodes[idx] with { UiPosition = [Math.Round(x, 2), Math.Round(y, 2)] };
                break;
            }

            case "batch_move_nodes":
            {
                if (req.NodeMoves is null || req.NodeMoves.Count == 0)
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "'nodeMoves' must contain at least one item for batch_move_nodes.");
                }

                foreach (GraphNodeMoveItem move in req.NodeMoves)
                {
                    int idx = FindFxNodeIndex(nodes, move.NodeId);
                    double x = RequireFinite(move.X, "x");
                    double y = RequireFinite(move.Y, "y");
                    nodes[idx] = nodes[idx] with { UiPosition = [Math.Round(x, 2), Math.Round(y, 2)] };
                }

                break;
            }

            case "batch_delete_nodes":
            {
                if (req.NodeIds is null || req.NodeIds.Count == 0)
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "'nodeIds' must contain at least one node ID for batch_delete_nodes.");
                }

                var targets = new List<FxGraphNode>(req.NodeIds.Count);
                foreach (string rawId in req.NodeIds)
                {
                    int idx = FindFxNodeIndex(nodes, rawId);
                    if (!targets.Contains(nodes[idx]))
                    {
                        targets.Add(nodes[idx]);
                    }
                }

                foreach (FxGraphNode target in targets)
                {
                    nodes.Remove(target);
                    links.RemoveAll(l =>
                        (string.Equals(l.Src.Type, target.Type, StringComparison.OrdinalIgnoreCase) && l.Src.Index == target.Index)
                        || (string.Equals(l.Dst.Type, target.Type, StringComparison.OrdinalIgnoreCase) && l.Dst.Index == target.Index));
                }

                break;
            }

            case "paste_subgraph":
            {
                if (req.SubgraphNodes is null || req.SubgraphNodes.Count == 0)
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "'subgraphNodes' must contain at least one node for paste_subgraph.");
                }

                int nextIdx = nodes.Count == 0 ? 0 : nodes.Max(static n => n.Index) + 1;
                var keyToNode = new Dictionary<string, FxGraphNode>(StringComparer.Ordinal);
                foreach (GraphSubgraphNodeItem item in req.SubgraphNodes)
                {
                    double x = RequireFinite(item.X, "x");
                    double y = RequireFinite(item.Y, "y");
                    string type = string.IsNullOrWhiteSpace(item.NodeType) ? "ConstantFloat" : item.NodeType.Trim();
                    var created = new FxGraphNode(type, nextIdx++, item.Stage ?? "pixel", [Math.Round(x, 2), Math.Round(y, 2)]);
                    nodes.Add(created);
                    keyToNode[item.LocalKey] = created;
                }

                if (req.SubgraphEdges is { Count: > 0 })
                {
                    foreach (GraphSubgraphEdgeItem edge in req.SubgraphEdges)
                    {
                        if (!keyToNode.TryGetValue(edge.SourceLocalKey, out FxGraphNode? src)
                            || !keyToNode.TryGetValue(edge.TargetLocalKey, out FxGraphNode? dst)
                            || ReferenceEquals(src, dst))
                        {
                            continue;
                        }

                        links.Add(new FxGraphLink(
                            new FxGraphEndpoint(src.Type, src.Index, src.Stage, edge.SourcePort ?? "value"),
                            new FxGraphEndpoint(dst.Type, dst.Index, dst.Stage, edge.TargetPort ?? "input")));
                    }
                }

                break;
            }

            case "add_node":
            {
                if (req.X.HasValue && !double.IsFinite(req.X.Value))
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'x' must be a finite number.");
                }

                if (req.Y.HasValue && !double.IsFinite(req.Y.Value))
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'y' must be a finite number.");
                }

                string type = string.IsNullOrWhiteSpace(req.NodeType) ? "ConstantFloat" : req.NodeType.Trim();
                int nextIdx = nodes.Count == 0 ? 0 : nodes.Max(static n => n.Index) + 1;
                double x = req.X.HasValue ? Math.Round(req.X.Value, 2) : (nodes.Count % 4) * 220.0 + 40.0;
                double y = req.Y.HasValue ? Math.Round(req.Y.Value, 2) : (nodes.Count / 4) * 120.0 + 40.0;
                nodes.Add(new FxGraphNode(type, nextIdx, req.Stage ?? "pixel", [x, y]));
                break;
            }

            case "remove_node":
            {
                int idx = FindFxNodeIndex(nodes, req.NodeId);
                FxGraphNode target = nodes[idx];
                nodes.RemoveAt(idx);
                links.RemoveAll(l =>
                    (string.Equals(l.Src.Type, target.Type, StringComparison.OrdinalIgnoreCase) && l.Src.Index == target.Index)
                    || (string.Equals(l.Dst.Type, target.Type, StringComparison.OrdinalIgnoreCase) && l.Dst.Index == target.Index));
                break;
            }

            case "connect_edge":
            {
                int srcIdx = FindFxNodeIndex(nodes, req.NodeId);
                int dstIdx = FindFxNodeIndex(nodes, req.TargetNodeId);
                FxGraphNode src = nodes[srcIdx];
                FxGraphNode dst = nodes[dstIdx];
                if (srcIdx == dstIdx)
                {
                    return AssetOperationResult<GraphDocumentResult>.Failure(
                        EditorErrorCodes.ValidationFailed,
                        "Cannot connect an .fxgraph node to itself.",
                        [new EditorDiagnostic("FXG_SELF_LOOP", "error", canonical, BuildFxNodeId(src), "Self-loop links are not allowed.")],
                        dryRun: dryRun);
                }

                var link = new FxGraphLink(
                    new FxGraphEndpoint(src.Type, src.Index, src.Stage, req.SourcePort ?? "value"),
                    new FxGraphEndpoint(dst.Type, dst.Index, dst.Stage, req.TargetPort ?? "input"));
                links.Add(link);
                break;
            }

            case "disconnect_edge":
            {
                int srcIdx = FindFxNodeIndex(nodes, req.NodeId);
                int dstIdx = FindFxNodeIndex(nodes, req.TargetNodeId);
                FxGraphNode src = nodes[srcIdx];
                FxGraphNode dst = nodes[dstIdx];
                int removed = links.RemoveAll(l =>
                    string.Equals(l.Src.Type, src.Type, StringComparison.OrdinalIgnoreCase) && l.Src.Index == src.Index
                    && string.Equals(l.Dst.Type, dst.Type, StringComparison.OrdinalIgnoreCase) && l.Dst.Index == dst.Index);
                if (removed == 0)
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"No link found from '{BuildFxNodeId(src)}' to '{BuildFxNodeId(dst)}'.");
                }

                break;
            }

            case "set_node_property":
            {
                int idx = FindFxNodeIndex(nodes, req.NodeId);
                string key = (req.PropertyKey ?? string.Empty).Trim().ToLowerInvariant();
                string val = req.PropertyValue ?? throw new EditorException(EditorErrorCodes.InvalidArgument, "'propertyValue' is required.");
                if (string.IsNullOrWhiteSpace(val))
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "'propertyValue' must not be empty or whitespace.");
                }

                string trimmedVal = val.Trim();
                FxGraphNode oldNode = nodes[idx];
                switch (key)
                {
                    case "stage":
                        nodes[idx] = oldNode with { Stage = trimmedVal };
                        for (int li = 0; li < links.Count; li++)
                        {
                            FxGraphLink l = links[li];
                            FxGraphEndpoint src = l.Src;
                            FxGraphEndpoint dst = l.Dst;
                            bool changed = false;

                            if (string.Equals(src.Type, oldNode.Type, StringComparison.OrdinalIgnoreCase)
                                && src.Index == oldNode.Index
                                && src.Stage is not null)
                            {
                                src = src with { Stage = trimmedVal };
                                changed = true;
                            }

                            if (string.Equals(dst.Type, oldNode.Type, StringComparison.OrdinalIgnoreCase)
                                && dst.Index == oldNode.Index
                                && dst.Stage is not null)
                            {
                                dst = dst with { Stage = trimmedVal };
                                changed = true;
                            }

                            if (changed)
                            {
                                links[li] = l with { Src = src, Dst = dst };
                            }
                        }

                        break;

                    case "type":
                        nodes[idx] = oldNode with { Type = trimmedVal };
                        for (int li = 0; li < links.Count; li++)
                        {
                            FxGraphLink l = links[li];
                            FxGraphEndpoint src = l.Src;
                            FxGraphEndpoint dst = l.Dst;
                            bool changed = false;

                            if (string.Equals(src.Type, oldNode.Type, StringComparison.OrdinalIgnoreCase) && src.Index == oldNode.Index)
                            {
                                src = src with { Type = trimmedVal };
                                changed = true;
                            }

                            if (string.Equals(dst.Type, oldNode.Type, StringComparison.OrdinalIgnoreCase) && dst.Index == oldNode.Index)
                            {
                                dst = dst with { Type = trimmedVal };
                                changed = true;
                            }

                            if (changed)
                            {
                                links[li] = l with { Src = src, Dst = dst };
                            }
                        }

                        break;

                    default:
                        throw new EditorException(EditorErrorCodes.InvalidArgument, $"Unsupported .fxgraph node property '{req.PropertyKey}'. Expected: stage, type.");
                }

                break;
            }

            default:
                throw new EditorException(
                    EditorErrorCodes.InvalidArgument,
                    $"Unsupported .fxgraph action '{req.Action}'. Expected: move_node, add_node, remove_node, connect_edge, disconnect_edge, set_node_property.");
        }

        FxGraphDocument updated = doc with { Nodes = nodes, Links = links };
        FxGraphValidationResult valResult = FxGraphParser.ValidateDocument(updated, new FxGraphValidationOptions(RequireStrictEncoding: false));
        IReadOnlyList<EditorDiagnostic> diags = BuildFxGraphDiags(valResult, canonical);
        byte[] newBytes = FxGraphParser.Write(updated);
        string afterText = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(newBytes));
        SemanticDiff diff = SemanticDiffEngine.ComputeTextDiff(canonical, beforeText, afterText);

        GraphDocumentResult preview = BuildFxGraphDocumentResult(canonical, "workspace", updated, diags);
        return _session.CommitSingleFile(canonical, newBytes, $"graph_edit:fxgraph:{action}", diff, diags, preview, dryRun);
    }

    private AssetOperationResult<GraphDocumentResult> EditMaterialGraph(string canonical, GraphEditRequest req, string action, bool dryRun)
    {
        switch (action)
        {
            case "set_node_property":
            {
                string key = (req.PropertyKey ?? throw new EditorException(EditorErrorCodes.InvalidArgument, "'propertyKey' is required.")).Trim();
                JsonElement? parsed = TryParseJsonLiteral(req.PropertyValue);
                bool isDefaultGraph = string.Equals(key, "defaultGraphInstance", StringComparison.OrdinalIgnoreCase);
                AssetOperationResult<MaterialInspectResult> op = _shaderEnv.EditMaterial(
                    canonical,
                    action: isDefaultGraph ? "set_graph" : "set_property",
                    jsonPath: isDefaultGraph ? null : key,
                    value: isDefaultGraph ? null : parsed,
                    stringValue: req.PropertyValue,
                    dryRun: dryRun);

                return WrapGraphResult(canonical, op, dryRun, data => BuildMaterialGraphDocumentResult(canonical, data));
            }

            case "add_node":
            {
                MaterialInspectResult mat = _shaderEnv.InspectMaterial(canonical);
                string rawVal = (req.Label ?? req.PropertyValue ?? req.NodeId ?? string.Empty).Trim();
                bool isFx = string.Equals(req.NodeType, "fxgraph_ref", StringComparison.OrdinalIgnoreCase)
                    || rawVal.EndsWith(".fxgraph", StringComparison.OrdinalIgnoreCase);

                if (isFx)
                {
                    string fxPath = string.IsNullOrWhiteSpace(rawVal)
                        ? "Shaders/Default.fxgraph"
                        : rawVal.EndsWith(".fxgraph", StringComparison.OrdinalIgnoreCase) ? rawVal : $"{rawVal}.fxgraph";

                    bool setDefaultGraph = string.IsNullOrWhiteSpace(mat.DefaultGraphInstance);
                    string jsonPath = setDefaultGraph
                        ? "defaultgraphinstance.parent"
                        : $"graph_refs.graph_{mat.ReferencedFxGraphs.Count}";

                    AssetOperationResult<MaterialInspectResult> op = _shaderEnv.EditMaterial(
                        canonical,
                        action: setDefaultGraph ? "set_graph" : "set_property",
                        jsonPath: setDefaultGraph ? null : jsonPath,
                        stringValue: fxPath,
                        dryRun: dryRun);
                    return WrapGraphResult(canonical, op, dryRun, data => BuildMaterialGraphDocumentResult(canonical, data));
                }
                else
                {
                    string texPath = string.IsNullOrWhiteSpace(rawVal)
                        ? "Art/Textures/placeholder.dds"
                        : (rawVal.EndsWith(".dds", StringComparison.OrdinalIgnoreCase) || rawVal.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                            ? rawVal
                            : $"{rawVal}.dds";

                    string slotKey = !string.IsNullOrWhiteSpace(req.PropertyKey)
                        ? req.PropertyKey.Trim()
                        : $"textures.slot_{mat.ReferencedTextures.Count}";

                    AssetOperationResult<MaterialInspectResult> op = _shaderEnv.EditMaterial(
                        canonical,
                        action: "set_property",
                        jsonPath: slotKey,
                        stringValue: texPath,
                        dryRun: dryRun);
                    return WrapGraphResult(canonical, op, dryRun, data => BuildMaterialGraphDocumentResult(canonical, data));
                }
            }

            case "connect_edge":
            {
                string src = (req.NodeId ?? string.Empty).Trim();
                string dst = (req.TargetNodeId ?? string.Empty).Trim();
                string refNodeId = string.Equals(src, "mat:root", StringComparison.OrdinalIgnoreCase) ? dst : src;
                GraphDocumentResult current = InspectMaterialGraph(canonical);
                GraphNodeDto? refNode = current.Nodes.FirstOrDefault(n => string.Equals(n.Id, refNodeId, StringComparison.OrdinalIgnoreCase));
                if (refNode is null || !refNode.Properties.TryGetValue("path", out string? refPath) || string.IsNullOrWhiteSpace(refPath))
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"Material reference node '{refNodeId}' not found in '{canonical}'.");
                }

                bool isFx = string.Equals(refNode.Kind, "fxgraph_ref", StringComparison.OrdinalIgnoreCase);
                AssetOperationResult<MaterialInspectResult> op = isFx
                    ? _shaderEnv.EditMaterial(canonical, action: "set_graph", stringValue: refPath, dryRun: dryRun)
                    : _shaderEnv.EditMaterial(canonical, action: "set_property", jsonPath: $"defaultgraphinstance.textures.{refNodeId.Replace(':', '_')}", stringValue: refPath, dryRun: dryRun);
                return WrapGraphResult(canonical, op, dryRun, data => BuildMaterialGraphDocumentResult(canonical, data));
            }

            case "remove_node":
            case "disconnect_edge":
            {
                string targetId = action == "remove_node"
                    ? (req.NodeId ?? string.Empty).Trim()
                    : (string.Equals(req.NodeId?.Trim(), "mat:root", StringComparison.OrdinalIgnoreCase)
                        ? (req.TargetNodeId ?? string.Empty).Trim()
                        : (req.NodeId ?? string.Empty).Trim());

                if (string.Equals(targetId, "mat:root", StringComparison.OrdinalIgnoreCase))
                {
                    return AssetOperationResult<GraphDocumentResult>.Failure(
                        EditorErrorCodes.ValidationFailed,
                        "Cannot remove material root node 'mat:root'.",
                        [new EditorDiagnostic("MAT_DELETE_ROOT", "error", canonical, "mat:root", "Cannot remove material root node.")],
                        dryRun: dryRun);
                }

                MaterialInspectResult mat = _shaderEnv.InspectMaterial(canonical);
                GraphDocumentResult current = BuildMaterialGraphDocumentResult(canonical, mat);
                GraphNodeDto? refNode = current.Nodes.FirstOrDefault(n => string.Equals(n.Id, targetId, StringComparison.OrdinalIgnoreCase));
                if (refNode is null || !refNode.Properties.TryGetValue("path", out string? refPath) || mat.Root is null)
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"Material reference node '{targetId}' not found in '{canonical}'.");
                }

                string? foundJsonPath = FindJsonPathForStringValue(mat.Root, refPath);
                if (string.IsNullOrWhiteSpace(foundJsonPath))
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"Could not locate JSON property referencing '{refPath}' in '{canonical}'.");
                }

                AssetOperationResult<MaterialInspectResult> op = _shaderEnv.EditMaterial(
                    canonical,
                    action: "remove_property",
                    jsonPath: foundJsonPath,
                    dryRun: dryRun);
                return WrapGraphResult(canonical, op, dryRun, data => BuildMaterialGraphDocumentResult(canonical, data));
            }

            default:
                throw new EditorException(
                    EditorErrorCodes.InvalidArgument,
                    $"Unsupported .mat graph action '{req.Action}'. Expected: add_node, remove_node, connect_edge, disconnect_edge, set_node_property.");
        }
    }

    private static string? FindJsonPathForStringValue(System.Text.Json.Nodes.JsonObject obj, string targetValue, string prefix = "")
    {
        foreach (KeyValuePair<string, System.Text.Json.Nodes.JsonNode?> kv in obj)
        {
            string path = string.IsNullOrEmpty(prefix) ? kv.Key : $"{prefix}.{kv.Key}";
            if (kv.Value is System.Text.Json.Nodes.JsonValue val
                && val.TryGetValue(out string? str)
                && string.Equals(str, targetValue, StringComparison.OrdinalIgnoreCase))
            {
                return path;
            }

            if (kv.Value is System.Text.Json.Nodes.JsonObject childObj)
            {
                string? nested = FindJsonPathForStringValue(childObj, targetValue, path);
                if (nested is not null)
                {
                    return nested;
                }
            }
        }

        return null;
    }

    private AssetOperationResult<GraphDocumentResult> WrapGraphResult<T>(
        string canonical,
        AssetOperationResult<T> op,
        bool dryRun,
        Func<T, GraphDocumentResult> buildPreview)
    {
        if (!op.Ok)
        {
            return AssetOperationResult<GraphDocumentResult>.Failure(
                op.ErrorCode ?? EditorErrorCodes.ValidationFailed,
                op.ErrorMessage ?? "Graph edit failed.",
                op.Diagnostics,
                dryRun: dryRun,
                diff: op.Diff);
        }

        GraphDocumentResult graph = dryRun && op.Data is not null
            ? buildPreview(op.Data)
            : Inspect(canonical);
        return AssetOperationResult<GraphDocumentResult>.Success(
            graph,
            transactionId: op.TransactionId,
            dryRun: dryRun,
            mutated: op.Mutated,
            diff: op.Diff,
            diagnostics: op.Diagnostics);
    }

    private GraphDocumentResult BuildPsgGraphDocumentResult(string canonical, PsgInspectResult psg)
    {
        IReadOnlyDictionary<uint, PassiveSkillMeta> passiveMeta = GetPassiveSkillMetadata();
        var nodes = new List<GraphNodeDto>();
        var edges = new List<GraphEdgeDto>();
        var groups = new List<GraphGroupDto>(psg.Groups.Count);
        var rootSet = psg.Roots.ToHashSet();

        foreach (PsgGroupView g in psg.Groups)
        {
            int maxOrbit = 0;
            foreach (PassiveSkillGraphNode n in g.Nodes)
            {
                if ((int)n.Orbit > maxOrbit)
                {
                    maxOrbit = (int)n.Orbit;
                }

                nodes.Add(BuildPsgNodeDto(psg.Orbits, g.Index, g.X, g.Y, g.BackgroundOverride, n, rootSet.Contains(n.Id), passiveMeta));

                string id = n.Id.ToString(CultureInfo.InvariantCulture);
                foreach (uint target in n.Connections)
                {
                    string targetId = target.ToString(CultureInfo.InvariantCulture);
                    edges.Add(new GraphEdgeDto($"{id}->{targetId}", id, targetId));
                }
            }

            groups.Add(new GraphGroupDto(g.Index, g.X, g.Y, g.BackgroundOverride, maxOrbit));
        }

        return new GraphDocumentResult(canonical, psg.Source, "psg", nodes, edges, psg.Diagnostics, groups, psg.Orbits);
    }

    private static GraphNodeDto BuildPsgNodeDto(
        IReadOnlyList<byte> orbits,
        int groupIndex,
        float groupX,
        float groupY,
        uint groupBackground,
        PassiveSkillGraphNode n,
        bool isRoot,
        IReadOnlyDictionary<uint, PassiveSkillMeta> passiveMeta)
    {
        (double nx, double ny) = ComputePsgNodePosition(orbits, groupX, groupY, n);
        string id = n.Id.ToString(CultureInfo.InvariantCulture);
        passiveMeta.TryGetValue(n.Id, out PassiveSkillMeta? meta);

        string kind;
        string role;
        if (isRoot)
        {
            kind = "psg_root";
            role = "Root";
        }
        else if (meta?.IsKeystone == true)
        {
            kind = "psg_keystone";
            role = "Keystone";
        }
        else if (meta?.IsNotable == true)
        {
            kind = "psg_notable";
            role = "Notable";
        }
        else if (meta?.IsJewelSocket == true)
        {
            kind = "psg_jewel";
            role = "JewelSocket";
        }
        else if (meta?.IsMastery == true)
        {
            kind = "psg_mastery";
            role = "Mastery";
        }
        else
        {
            kind = "psg_node";
            role = "Small";
        }

        string label = !string.IsNullOrWhiteSpace(meta?.Name)
            ? meta.Name
            : !string.IsNullOrWhiteSpace(meta?.Id)
                ? meta.Id
                : (isRoot ? $"Root #{id}" : $"Node #{id}");

        var props = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["nodeId"] = id,
            ["nodeRole"] = role,
            ["groupIndex"] = groupIndex.ToString(CultureInfo.InvariantCulture),
            ["groupBackground"] = groupBackground.ToString(CultureInfo.InvariantCulture),
            ["orbit"] = n.Orbit.ToString(CultureInfo.InvariantCulture),
            ["orbitIndex"] = n.OrbitIndex.ToString(CultureInfo.InvariantCulture),
            ["groupX"] = groupX.ToString("0.##", CultureInfo.InvariantCulture),
            ["groupY"] = groupY.ToString("0.##", CultureInfo.InvariantCulture),
            ["isRoot"] = isRoot ? "true" : "false",
        };

        if (!string.IsNullOrWhiteSpace(meta?.Name))
        {
            props["passiveName"] = meta.Name;
        }

        if (!string.IsNullOrWhiteSpace(meta?.Id))
        {
            props["passiveId"] = meta.Id;
        }

        if (!string.IsNullOrWhiteSpace(meta?.IconDdsFile))
        {
            props["iconPath"] = meta.IconDdsFile;
        }

        if (meta is not null)
        {
            if (meta.IsKeystone) props["isKeystone"] = "true";
            if (meta.IsNotable) props["isNotable"] = "true";
            if (meta.IsJewelSocket) props["isJewelSocket"] = "true";
            if (meta.IsMastery) props["isMastery"] = "true";
            if (meta.IsMultipleChoice) props["isMultipleChoice"] = "true";
            if (meta.IsAscendancyStartingNode) props["isAscendancyStartingNode"] = "true";
            if (meta.IsAnointmentOnly) props["isAnointmentOnly"] = "true";
            if (meta.IsProxy) props["isProxy"] = "true";
            if (meta.IsExpansion) props["isExpansion"] = "true";
            if (!string.IsNullOrWhiteSpace(meta.AscendancyId)) props["ascendancyId"] = meta.AscendancyId;
            if (!string.IsNullOrWhiteSpace(meta.AscendancyBackground)) props["ascendancyBackground"] = meta.AscendancyBackground;
            if (!string.IsNullOrWhiteSpace(meta.MasteryInactiveIcon)) props["masteryInactiveIcon"] = meta.MasteryInactiveIcon;
            if (!string.IsNullOrWhiteSpace(meta.MasteryActiveIcon)) props["masteryActiveIcon"] = meta.MasteryActiveIcon;
            if (!string.IsNullOrWhiteSpace(meta.MasteryEffectImage)) props["masteryEffectImage"] = meta.MasteryEffectImage;
        }

        string? classStartKey = ResolveClassStartKey(isRoot, meta);
        if (!string.IsNullOrWhiteSpace(classStartKey))
        {
            props["classStartKey"] = classStartKey;
        }

        return new GraphNodeDto(id, label, kind, nx, ny, props);
    }

    private static string? ResolveClassStartKey(bool isRoot, PassiveSkillMeta? meta)
    {
        if (!isRoot || meta is null || meta.IsAscendancyStartingNode || !string.IsNullOrWhiteSpace(meta.AscendancyId))
        {
            return null;
        }

        string id = (meta.Id ?? string.Empty).Trim().ToLowerInvariant();
        string name = (meta.Name ?? string.Empty).Trim().ToLowerInvariant();
        if (id.StartsWith("witch", StringComparison.Ordinal) || name == "witch") return "Int";
        if (id.StartsWith("marauder", StringComparison.Ordinal) || name == "marauder") return "Str";
        if (id.StartsWith("ranger", StringComparison.Ordinal) || name == "ranger") return "Dex";
        if (id.StartsWith("duelist", StringComparison.Ordinal) || name == "duelist") return "StrDex";
        if (id.StartsWith("templar", StringComparison.Ordinal) || name == "templar") return "StrInt";
        if (id.StartsWith("six", StringComparison.Ordinal) || name is "six" or "shadow") return "DexInt";
        if (id.StartsWith("seven", StringComparison.Ordinal) || name is "seven" or "scion") return "StrDexInt";
        return null;
    }

    private IReadOnlyDictionary<uint, PassiveSkillMeta> GetPassiveSkillMetadata()
    {
        if (_passiveMetaCache is not null)
        {
            return _passiveMetaCache;
        }

        lock (_passiveMetaLock)
        {
            if (_passiveMetaCache is not null)
            {
                return _passiveMetaCache;
            }

            _passiveMetaCache = LoadPassiveSkillMetadata();
            return _passiveMetaCache;
        }
    }

    private IReadOnlyDictionary<uint, PassiveSkillMeta> LoadPassiveSkillMetadata()
    {
        var map = new Dictionary<uint, PassiveSkillMeta>();
        try
        {
            if (!_session.Workspace.TryReadBytes("data/passiveskills.datc64", out byte[] bytes, out _))
            {
                return map;
            }

            Dat64Table table = Dat64Table.Parse(bytes, utf32Strings: false);
            if (!Dat64SchemaRegistry.LoadDefault329().Tables.TryGetValue("PassiveSkills", out Dat64TableSchema? schema)
                || schema is null
                || (table.RowCount > 0 && schema.RowStride != table.RowStride))
            {
                return map;
            }

            if (!schema.TryResolveColumn("PassiveSkillGraphId", out Dat64ColumnSchema? gidCol) || gidCol is null)
            {
                return map;
            }

            schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol);
            schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol);
            schema.TryResolveColumn("Icon_DDSFile", out Dat64ColumnSchema? iconCol);
            schema.TryResolveColumn("IsKeystone", out Dat64ColumnSchema? keystoneCol);
            schema.TryResolveColumn("IsNotable", out Dat64ColumnSchema? notableCol);
            schema.TryResolveColumn("IsJewelSocket", out Dat64ColumnSchema? jewelCol);
            schema.TryResolveColumn("IsJustIcon", out Dat64ColumnSchema? masteryCol);
            schema.TryResolveColumn("MasteryGroup", out Dat64ColumnSchema? masteryGroupCol);
            schema.TryResolveColumn("IsMultipleChoice", out Dat64ColumnSchema? multiChoiceCol);
            schema.TryResolveColumn("IsAscendancyStartingNode", out Dat64ColumnSchema? ascStartCol);
            schema.TryResolveColumn("AscendancyKey", out Dat64ColumnSchema? ascKeyCol);
            schema.TryResolveColumn("IsAnointmentOnly", out Dat64ColumnSchema? anointCol);
            schema.TryResolveColumn("IsProxyPassive", out Dat64ColumnSchema? proxyCol);
            schema.TryResolveColumn("IsExpansion", out Dat64ColumnSchema? expansionCol);

            Dictionary<int, (string InactiveIcon, string ActiveIcon, string EffectImage)> masteryGroups = LoadMasteryGroupLookup();
            Dictionary<int, (string Id, string Background)> ascendancies = LoadAscendancyLookup();

            for (int r = 0; r < table.RowCount; r++)
            {
                uint gid = table.ReadUInt16(r, gidCol.Offset);
                if (gid == 0 || gid == ushort.MaxValue)
                {
                    continue;
                }

                string id = idCol is not null ? table.ReadString(r, idCol.Offset) ?? string.Empty : string.Empty;
                string name = nameCol is not null ? table.ReadString(r, nameCol.Offset) ?? string.Empty : string.Empty;
                string rawIcon = iconCol is not null ? table.ReadString(r, iconCol.Offset) ?? string.Empty : string.Empty;
                string iconPath = NormalizeVirtualArtPath(rawIcon);
                bool isKeystone = keystoneCol is not null && table.ReadBool(r, keystoneCol.Offset);
                bool isNotable = notableCol is not null && table.ReadBool(r, notableCol.Offset);
                bool isJewel = jewelCol is not null && table.ReadBool(r, jewelCol.Offset);
                long masteryGroupRow = masteryGroupCol is not null ? table.ReadInt64(r, masteryGroupCol.Offset) : -1;
                bool hasMasteryGroup = masteryGroupRow >= 0 && masteryGroupRow <= int.MaxValue;
                bool isMastery = (masteryCol is not null && table.ReadBool(r, masteryCol.Offset)) || hasMasteryGroup;
                bool isMultipleChoice = multiChoiceCol is not null && table.ReadBool(r, multiChoiceCol.Offset);
                bool isAscStart = ascStartCol is not null && table.ReadBool(r, ascStartCol.Offset);
                long ascRow = ascKeyCol is not null ? table.ReadInt64(r, ascKeyCol.Offset) : -1;
                bool isAnoint = anointCol is not null && table.ReadBool(r, anointCol.Offset);
                bool isProxy = proxyCol is not null && table.ReadBool(r, proxyCol.Offset);
                bool isExpansion = expansionCol is not null && table.ReadBool(r, expansionCol.Offset);

                string? ascId = null;
                string? ascBg = null;
                if (ascRow >= 0 && ascRow <= int.MaxValue && ascendancies.TryGetValue((int)ascRow, out var ascInfo))
                {
                    ascId = ascInfo.Id;
                    ascBg = ascInfo.Background;
                }

                string? masteryInactive = null;
                string? masteryActive = null;
                string? masteryEffect = null;
                if (hasMasteryGroup && masteryGroups.TryGetValue((int)masteryGroupRow, out var mgInfo))
                {
                    masteryInactive = mgInfo.InactiveIcon;
                    masteryActive = mgInfo.ActiveIcon;
                    masteryEffect = mgInfo.EffectImage;
                }

                map.TryAdd(gid, new PassiveSkillMeta(
                    id, name, iconPath, isKeystone, isNotable, isJewel, isMastery, isMultipleChoice, isAscStart,
                    isAnoint, isProxy, isExpansion, ascId, ascBg, masteryInactive, masteryActive, masteryEffect));
            }
        }
        catch
        {
            // Non-fatal fallback: PSG still renders with Node #{id} labels.
        }

        return map;
    }

    private Dictionary<int, (string InactiveIcon, string ActiveIcon, string EffectImage)> LoadMasteryGroupLookup()
    {
        var map = new Dictionary<int, (string, string, string)>();
        try
        {
            if (!_session.Workspace.TryReadBytes("data/passiveskillmasterygroups.datc64", out byte[] bytes, out _))
            {
                return map;
            }

            Dat64Table table = Dat64Table.Parse(bytes, utf32Strings: false);
            if (!Dat64SchemaRegistry.LoadDefault329().Tables.TryGetValue("PassiveSkillMasteryGroups", out Dat64TableSchema? schema)
                || schema is null
                || (table.RowCount > 0 && schema.RowStride != table.RowStride))
            {
                return map;
            }

            schema.TryResolveColumn("InactiveIcon", out Dat64ColumnSchema? inactiveCol);
            schema.TryResolveColumn("ActiveIcon", out Dat64ColumnSchema? activeCol);
            schema.TryResolveColumn("ActiveEffectImage", out Dat64ColumnSchema? effectCol);
            for (int r = 0; r < table.RowCount; r++)
            {
                string inactive = inactiveCol is not null ? NormalizeVirtualArtPath(table.ReadString(r, inactiveCol.Offset)) : string.Empty;
                string active = activeCol is not null ? NormalizeVirtualArtPath(table.ReadString(r, activeCol.Offset)) : string.Empty;
                string effect = effectCol is not null ? NormalizeVirtualArtPath(table.ReadString(r, effectCol.Offset)) : string.Empty;
                map[r] = (inactive, active, effect);
            }
        }
        catch
        {
            // Optional metadata.
        }

        return map;
    }

    private Dictionary<int, (string Id, string Background)> LoadAscendancyLookup()
    {
        var map = new Dictionary<int, (string, string)>();
        try
        {
            if (!_session.Workspace.TryReadBytes("data/ascendancy.datc64", out byte[] bytes, out _))
            {
                return map;
            }

            Dat64Table table = Dat64Table.Parse(bytes, utf32Strings: false);
            if (!Dat64SchemaRegistry.LoadDefault329().Tables.TryGetValue("Ascendancy", out Dat64TableSchema? schema)
                || schema is null
                || (table.RowCount > 0 && schema.RowStride != table.RowStride))
            {
                return map;
            }

            schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol);
            schema.TryResolveColumn("BackgroundImage", out Dat64ColumnSchema? bgCol);
            for (int r = 0; r < table.RowCount; r++)
            {
                string id = idCol is not null ? table.ReadString(r, idCol.Offset) ?? string.Empty : string.Empty;
                string bg = bgCol is not null ? NormalizeVirtualArtPath(table.ReadString(r, bgCol.Offset)) : string.Empty;
                map[r] = (id, bg);
            }
        }
        catch
        {
            // Optional metadata.
        }

        return map;
    }

    private static GraphDocumentResult BuildTerrainGraphDocumentResult(string canonical, TerrainInspectResult terrain)
    {
        if (terrain.Model is not TerrainGraphModelView model)
        {
            return new GraphDocumentResult(canonical, terrain.Source, terrain.Format, [], [], terrain.Diagnostics);
        }

        var nodes = new List<GraphNodeDto>(model.Nodes.Count);
        foreach (TerrainGraphNodeView n in model.Nodes)
        {
            string id = n.Index.ToString(CultureInfo.InvariantCulture);
            string tag = string.IsNullOrWhiteSpace(n.Tag) ? $"Room {n.Index}" : n.Tag;
            var props = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["nodeIndex"] = id,
                ["tag"] = n.Tag ?? string.Empty,
                ["x"] = n.X.ToString(CultureInfo.InvariantCulture),
                ["y"] = n.Y.ToString(CultureInfo.InvariantCulture),
                ["edgeCount"] = n.EdgeTargets.Count.ToString(CultureInfo.InvariantCulture),
            };

            nodes.Add(new GraphNodeDto(id, tag, terrain.Format, n.X * 140.0, n.Y * 110.0, props));
        }

        var edges = new List<GraphEdgeDto>(model.Edges.Count);
        foreach (string edgeLine in model.Edges)
        {
            List<TerrainToken> tokens = TerrainTextTokenizer.TokenizeLine(edgeLine);
            if (tokens.Count >= 2 && tokens[0].IsInt && tokens[1].IsInt)
            {
                string srcId = tokens[0].AsInt().ToString(CultureInfo.InvariantCulture);
                string dstId = tokens[1].AsInt().ToString(CultureInfo.InvariantCulture);
                edges.Add(new GraphEdgeDto($"{srcId}->{dstId}", srcId, dstId));
            }
        }

        return new GraphDocumentResult(canonical, terrain.Source, terrain.Format, nodes, edges, terrain.Diagnostics);
    }

    private static GraphDocumentResult BuildFxGraphDocumentResult(
        string canonical,
        string source,
        FxGraphDocument doc,
        IReadOnlyList<EditorDiagnostic> diags)
    {
        var nodes = new List<GraphNodeDto>(doc.Nodes.Count);
        for (int i = 0; i < doc.Nodes.Count; i++)
        {
            FxGraphNode n = doc.Nodes[i];
            string id = BuildFxNodeId(n);
            double x = n.UiPosition is { Count: >= 2 } ? n.UiPosition[0] : (i % 4) * 220.0 + 40.0;
            double y = n.UiPosition is { Count: >= 2 } ? n.UiPosition[1] : (i / 4) * 120.0 + 40.0;
            nodes.Add(new GraphNodeDto(id, $"{n.Type} [{n.Index}]", n.Stage ?? "fxnode", x, y, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["type"] = n.Type,
                ["index"] = n.Index.ToString(CultureInfo.InvariantCulture),
                ["stage"] = n.Stage ?? string.Empty,
                ["parameterCount"] = (n.Parameters?.Count ?? 0).ToString(CultureInfo.InvariantCulture),
            }));
        }

        var edges = new List<GraphEdgeDto>(doc.Links.Count);
        for (int i = 0; i < doc.Links.Count; i++)
        {
            FxGraphLink l = doc.Links[i];
            edges.Add(new GraphEdgeDto(
                $"link_{i}",
                $"{l.Src.Type}:{l.Src.Index}",
                $"{l.Dst.Type}:{l.Dst.Index}",
                l.Src.Variable is not null && l.Dst.Variable is not null ? $"{l.Src.Variable} -> {l.Dst.Variable}" : l.Src.Variable ?? l.Dst.Variable));
        }

        return new GraphDocumentResult(canonical, source, "fxgraph", nodes, edges, diags);
    }

    private static int FindFxNodeIndex(List<FxGraphNode> nodes, string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "'nodeId' is required.");
        }

        string trimmed = nodeId.Trim();
        for (int i = 0; i < nodes.Count; i++)
        {
            if (string.Equals(BuildFxNodeId(nodes[i]), trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int numericIdx))
        {
            int byNodeIndex = nodes.FindIndex(n => n.Index == numericIdx);
            if (byNodeIndex >= 0)
            {
                return byNodeIndex;
            }
        }

        throw new EditorException(EditorErrorCodes.NotFound, $"FxGraph node '{nodeId}' not found.");
    }

    private static string BuildFxNodeId(FxGraphNode node)
        => $"{node.Type}:{node.Index.ToString(CultureInfo.InvariantCulture)}";

    public static double GetPsgOrbitRadius(int orbit)
        => orbit >= 0 && orbit < PsgOrbitRadii.Length ? PsgOrbitRadii[orbit] : Math.Max(0, orbit) * 162.0;

    public static int GetPsgOrbitSlotCount(IReadOnlyList<byte>? orbits, int orbit)
        => orbits is not null && orbit >= 0 && orbit < orbits.Count && orbits[orbit] > 0 ? orbits[orbit] : 12;

    public static string NormalizeVirtualArtPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        return raw.Trim().Replace('\\', '/').TrimStart('/');
    }

    public static (double X, double Y) ComputePsgNodePosition(IReadOnlyList<byte> orbits, float groupX, float groupY, PassiveSkillGraphNode node)
    {
        (double dx, double dy) = ComputePsgOrbitOffset(orbits, node);
        return (Math.Round(groupX + dx, 2), Math.Round(groupY + dy, 2));
    }

    private static (double Dx, double Dy) ComputePsgOrbitOffset(IReadOnlyList<byte> orbits, PassiveSkillGraphNode node)
    {
        int orbit = (int)node.Orbit;
        double radius = GetPsgOrbitRadius(orbit);
        if (radius <= 0.01)
        {
            return (0.0, 0.0);
        }

        int slots = GetPsgOrbitSlotCount(orbits, orbit);
        int idx = (int)(node.OrbitIndex % (uint)slots);
        double angleRad;
        if (slots == 16)
        {
            angleRad = (PsgOrbitAngles16Deg[idx] * Math.PI / 180.0) - (Math.PI / 2.0);
        }
        else if (slots == 40)
        {
            angleRad = (PsgOrbitAngles40Deg[idx] * Math.PI / 180.0) - (Math.PI / 2.0);
        }
        else
        {
            angleRad = (2.0 * Math.PI * idx) / slots - (Math.PI / 2.0);
        }

        return (radius * Math.Cos(angleRad), radius * Math.Sin(angleRad));
    }

    private static IReadOnlyList<EditorDiagnostic> BuildFxGraphDiags(FxGraphValidationResult val, string canonical)
    {
        var diags = new List<EditorDiagnostic>(val.Errors.Count + val.Warnings.Count);
        foreach (string e in val.Errors)
        {
            diags.Add(new EditorDiagnostic("FXG001", "error", canonical, "fxgraph", e));
        }

        foreach (string w in val.Warnings)
        {
            diags.Add(new EditorDiagnostic("FXG002", "warning", canonical, "fxgraph", w));
        }

        return diags;
    }

    private static uint ParseUIntId(string? raw, string name)
    {
        if (string.IsNullOrWhiteSpace(raw) || !uint.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint val))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"Parameter '{name}' must be an unsigned integer.");
        }

        return val;
    }

    private static int ParseIntId(string? raw, string name)
    {
        if (string.IsNullOrWhiteSpace(raw) || !int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int val))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"Parameter '{name}' must be an integer.");
        }

        return val;
    }

    private static double RequireFinite(double? value, string name)
    {
        if (!value.HasValue || !double.IsFinite(value.Value))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"Parameter '{name}' must be a finite number.");
        }

        return value.Value;
    }

    private static int ScaleCoordinateToInt(double? value, double divisor, string name, bool required)
    {
        if (!value.HasValue)
        {
            if (required)
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, $"Parameter '{name}' must be a finite number.");
            }

            return 0;
        }

        if (!double.IsFinite(value.Value))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"Parameter '{name}' must be a finite number.");
        }

        double scaled = Math.Round(value.Value / divisor);
        if (!double.IsFinite(scaled) || scaled < int.MinValue || scaled > int.MaxValue)
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"Parameter '{name}' is out of 32-bit integer range.");
        }

        return (int)scaled;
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
}
