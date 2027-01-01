using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Transactions;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.Core.Services;

public sealed record PsgInspectResult(
    string VirtualPath,
    string Source,
    byte Version,
    byte Kind,
    IReadOnlyList<byte> Orbits,
    IReadOnlyList<uint> Roots,
    int TotalGroups,
    int TotalNodes,
    IReadOnlyList<PsgGroupView> Groups,
    IReadOnlyDictionary<uint, uint[]>? FilteredAdjacency,
    IReadOnlyList<EditorDiagnostic> Diagnostics);

public sealed record PsgGroupView(
    int Index,
    float X,
    float Y,
    uint Association,
    uint BackgroundOverride,
    byte JewelPositionReference,
    IReadOnlyList<PassiveSkillGraphNode> Nodes);

public sealed record PsgGroupMove(
    int GroupIndex,
    float X,
    float Y);

public sealed record PsgEditRequest(
    string Action,
    uint? NodeId = null,
    uint? TargetNodeId = null,
    int? GroupIndex = null,
    float? X = null,
    float? Y = null,
    uint? Orbit = null,
    uint? OrbitIndex = null,
    uint? Association = null,
    uint? BackgroundOverride = null,
    byte? JewelPositionReference = null,
    IReadOnlyList<PsgGroupMove>? GroupMoves = null,
    IReadOnlyList<uint>? NodeIds = null,
    bool Bidirectional = false);

public sealed record PsgValidateResult(
    string VirtualPath,
    bool Valid,
    int GroupCount,
    int NodeCount,
    int EdgeCount,
    int RootCount,
    IReadOnlyList<EditorDiagnostic> Diagnostics);

public sealed class PsgService
{
    private readonly DocumentSession _session;

    public PsgService(DocumentSession session) => _session = session;

    public PsgInspectResult Inspect(string virtualPath, uint? nodeId = null, int? groupIndex = null, int limit = 100)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        byte[] bytes = _session.Workspace.ReadBytes(canonical, out string source);
        PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(bytes, canonical);
        IReadOnlyList<EditorDiagnostic> diags = PassiveSkillGraphCodec.Instance
            .Validate(doc, canonical)
            .Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical))
            .ToList();

        int max = Math.Clamp(limit, 1, 2000);
        int totalNodes = doc.Groups.Sum(static g => g.Nodes.Count);
        var groups = new List<PsgGroupView>();

        for (int i = 0; i < doc.Groups.Count && groups.Count < max; i++)
        {
            if (groupIndex.HasValue && groupIndex.Value != i)
            {
                continue;
            }

            PassiveSkillGraphGroup g = doc.Groups[i];
            if (nodeId.HasValue && !g.Nodes.Any(n => n.Id == nodeId.Value))
            {
                continue;
            }

            groups.Add(new PsgGroupView(i, g.X, g.Y, g.Association, g.BackgroundOverride, g.JewelPositionReference, g.Nodes));
        }

        IReadOnlyDictionary<uint, uint[]>? adj = null;
        if (nodeId.HasValue)
        {
            IReadOnlyDictionary<uint, uint[]> fullAdj = doc.BuildAdjacency();
            if (fullAdj.TryGetValue(nodeId.Value, out uint[]? neighbors))
            {
                adj = new Dictionary<uint, uint[]> { [nodeId.Value] = neighbors };
            }
        }

        return new PsgInspectResult(
            canonical,
            source,
            doc.Version,
            doc.Kind,
            doc.Orbits,
            doc.Roots,
            doc.Groups.Count,
            totalNodes,
            groups,
            adj,
            diags);
    }

    public PsgValidateResult Validate(string virtualPath)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        byte[] bytes = _session.Workspace.ReadBytes(canonical, out _);
        PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(bytes, canonical);
        IReadOnlyList<EditorDiagnostic> diags = ValidateDocument(_session.Workspace, doc, canonical);
        int nodeCount = doc.Groups.Sum(static g => g.Nodes.Count);
        int edgeCount = doc.Groups.Sum(static g => g.Nodes.Sum(static n => n.Connections.Count));

        return new PsgValidateResult(
            canonical,
            Valid: !diags.Any(static d => d.Severity == "error"),
            doc.Groups.Count,
            nodeCount,
            edgeCount,
            doc.Roots.Count,
            diags);
    }

    public AssetOperationResult<PsgInspectResult> AddNode(
        string virtualPath,
        uint nodeId,
        int groupIndex,
        uint orbit = 0,
        uint orbitIndex = 0,
        bool dryRun = false,
        IReadOnlySet<uint>? pendingValidPassiveSkillIds = null)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        byte[] beforeBytes = _session.Workspace.ReadBytes(canonical, out _);
        PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(beforeBytes, canonical);

        if (nodeId == 0 || nodeId > ushort.MaxValue)
        {
            return AssetOperationResult<PsgInspectResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"Invalid node ID {nodeId}: must be in 1..{ushort.MaxValue}.",
                [new EditorDiagnostic("PSG_INVALID_NODE_ID", "error", canonical, $"node:{nodeId}", $"Node ID {nodeId} must be in 1..{ushort.MaxValue}.")],
                dryRun: dryRun);
        }

        if (doc.Groups.Any(g => g.Nodes.Any(n => n.Id == nodeId)))
        {
            return AssetOperationResult<PsgInspectResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"Duplicate node ID {nodeId} already exists in '{canonical}'.",
                [new EditorDiagnostic("PSG_DUP_NODE", "error", canonical, $"node:{nodeId}", $"Node {nodeId} already exists.")],
                dryRun: dryRun);
        }

        int idx = RequireGroupIndex(groupIndex, doc.Groups.Count);
        EditorDiagnostic? orbitDiag = ValidateOrbit(doc.Orbits, orbit, orbitIndex, canonical, nodeId);
        if (orbitDiag is not null)
        {
            return AssetOperationResult<PsgInspectResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                orbitDiag.Message,
                [orbitDiag],
                dryRun: dryRun);
        }

        var groups = doc.Groups.ToList();
        PassiveSkillGraphGroup g = groups[idx];
        var added = new PassiveSkillGraphNode(nodeId, orbit, orbitIndex, []);
        groups[idx] = g with { Nodes = [.. g.Nodes, added] };

        PassiveSkillGraphDocument updated = doc with { Groups = groups };
        var diff = new SemanticDiff(
            $"Added node {nodeId} to group {idx} in {canonical}.",
            [new SemanticDiffEntry("added", $"groups[{idx}].node:{nodeId}", null, $"orbit={orbit}, idx={orbitIndex}")]);
        return Save(canonical, updated, "psg_add_node", diff, dryRun, pendingValidPassiveSkillIds);
    }

    public AssetOperationResult<PsgInspectResult> ConnectNodes(
        string virtualPath,
        uint fromNodeId,
        uint toNodeId,
        bool bidirectional = false,
        bool dryRun = false)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        byte[] beforeBytes = _session.Workspace.ReadBytes(canonical, out _);
        PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(beforeBytes, canonical);

        if (fromNodeId == toNodeId)
        {
            return AssetOperationResult<PsgInspectResult>.Failure(
                EditorErrorCodes.ValidationFailed,
                $"Self-loop edge {fromNodeId}->{toNodeId} is not allowed in '{canonical}'.",
                [new EditorDiagnostic("PSG_SELF_LOOP", "error", canonical, $"edge:{fromNodeId}->{toNodeId}", "Cannot connect a node to itself.")],
                dryRun: dryRun);
        }

        var existingIds = doc.Groups.SelectMany(static g => g.Nodes).Select(static n => n.Id).ToHashSet();
        if (!existingIds.Contains(fromNodeId))
        {
            throw new EditorException(EditorErrorCodes.NotFound, $"Source node {fromNodeId} not found in '{canonical}'.");
        }

        if (!existingIds.Contains(toNodeId))
        {
            throw new EditorException(EditorErrorCodes.NotFound, $"Target node {toNodeId} not found in '{canonical}'.");
        }

        var groups = doc.Groups.ToList();
        var changes = new List<SemanticDiffEntry>();

        UpdateNode(groups, fromNodeId, n => n.Connections.Contains(toNodeId) ? n : n with { Connections = [.. n.Connections, toNodeId] });
        changes.Add(new SemanticDiffEntry("added", $"edge:{fromNodeId}->{toNodeId}", null, $"{fromNodeId}->{toNodeId}"));

        if (bidirectional)
        {
            UpdateNode(groups, toNodeId, n => n.Connections.Contains(fromNodeId) ? n : n with { Connections = [.. n.Connections, fromNodeId] });
            changes.Add(new SemanticDiffEntry("added", $"edge:{toNodeId}->{fromNodeId}", null, $"{toNodeId}->{fromNodeId}"));
        }

        PassiveSkillGraphDocument updated = doc with { Groups = groups };
        var diff = new SemanticDiff(
            $"Connected {fromNodeId} {(bidirectional ? "<->" : "->")} {toNodeId} in {canonical}.",
            changes);
        return Save(canonical, updated, "psg_connect_nodes", diff, dryRun);
    }

    public AssetOperationResult<PsgInspectResult> Save(
        string virtualPath,
        PassiveSkillGraphDocument document,
        string description = "psg_save",
        SemanticDiff? diff = null,
        bool dryRun = false,
        IReadOnlySet<uint>? pendingValidPassiveSkillIds = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        IReadOnlyList<EditorDiagnostic> diags = ValidateDocument(_session.Workspace, document, canonical, pendingValidPassiveSkillIds);
        byte[] newBytes = diags.Any(static d => d.Severity == "error")
            ? []
            : PassiveSkillGraphCodec.Instance.Write(document);

        var effectiveDiff = diff ?? new SemanticDiff($"Saved .psg '{canonical}'.", []);
        var view = new PsgInspectResult(
            canonical,
            "workspace",
            document.Version,
            document.Kind,
            document.Orbits,
            document.Roots,
            document.Groups.Count,
            document.Groups.Sum(static g => g.Nodes.Count),
            document.Groups.Take(50).Select((g, i) => new PsgGroupView(i, g.X, g.Y, g.Association, g.BackgroundOverride, g.JewelPositionReference, g.Nodes)).ToList(),
            null,
            diags);

        return _session.CommitSingleFile(canonical, newBytes, description, effectiveDiff, diags, view, dryRun);
    }

    public static IReadOnlyList<EditorDiagnostic> ValidateDocument(
        EditorWorkspace workspace,
        PassiveSkillGraphDocument doc,
        string canonical,
        IReadOnlySet<uint>? pendingValidPassiveSkillIds = null)
    {
        var diags = PassiveSkillGraphCodec.Instance
            .Validate(doc, canonical)
            .Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical))
            .ToList();

        var existing = new HashSet<uint>();
        var duplicates = new HashSet<uint>();
        for (int gIdx = 0; gIdx < doc.Groups.Count; gIdx++)
        {
            PassiveSkillGraphGroup g = doc.Groups[gIdx];
            if (!float.IsFinite(g.X) || !float.IsFinite(g.Y))
            {
                diags.Add(new EditorDiagnostic(
                    "PSG_NON_FINITE_COORD",
                    "error",
                    canonical,
                    $"groups[{gIdx}]",
                    $"Group {gIdx} has non-finite coordinates ({g.X}, {g.Y})."));
            }

            foreach (PassiveSkillGraphNode n in g.Nodes)
            {
                if (n.Id == 0 || n.Id > ushort.MaxValue)
                {
                    diags.Add(new EditorDiagnostic(
                        "PSG_INVALID_NODE_ID",
                        "error",
                        canonical,
                        $"node:{n.Id}",
                        $"Node ID {n.Id} is out of valid range (1..{ushort.MaxValue})."));
                }

                if (!existing.Add(n.Id))
                {
                    duplicates.Add(n.Id);
                }

                EditorDiagnostic? orbitDiag = ValidateOrbit(doc.Orbits, n.Orbit, n.OrbitIndex, canonical, n.Id);
                if (orbitDiag is not null)
                {
                    diags.Add(orbitDiag);
                }
            }
        }

        // PassiveSkillGraphCodec.Validate already emits PSG004 (duplicate node) and PSG006 (dangling edge);
        // deduplicate by exact code/edge key rather than numeric substring matching.
        bool codecReportedDup = diags.Any(static d => d.Code == "PSG004" && d.Severity == "error");
        if (!codecReportedDup)
        {
            var reportedDups = new HashSet<uint>();
            foreach (uint dup in duplicates)
            {
                if (reportedDups.Add(dup))
                {
                    diags.Add(new EditorDiagnostic("PSG_DUP_NODE", "error", canonical, $"node:{dup}", $"Duplicate node ID {dup}."));
                }
            }
        }

        bool codecReportedDangling = diags.Any(static d => d.Code == "PSG006" && d.Severity == "error");
        var reportedSelfLoops = new HashSet<string>(StringComparer.Ordinal);
        var reportedDangling = new HashSet<string>(StringComparer.Ordinal);
        foreach (PassiveSkillGraphGroup g in doc.Groups)
        {
            foreach (PassiveSkillGraphNode n in g.Nodes)
            {
                foreach (uint target in n.Connections)
                {
                    string edgeKey = $"edge:{n.Id}->{target}";
                    if (target == n.Id)
                    {
                        if (reportedSelfLoops.Add(edgeKey))
                        {
                            diags.Add(new EditorDiagnostic("PSG_SELF_LOOP", "error", canonical, edgeKey, $"Self-loop edge on node {n.Id}."));
                        }
                    }
                    else if (!existing.Contains(target) && !codecReportedDangling && reportedDangling.Add(edgeKey))
                    {
                        diags.Add(new EditorDiagnostic("PSG_DANGLING_EDGE", "error", canonical, edgeKey, $"Dangling edge from node {n.Id} to missing node {target}."));
                    }
                }
            }
        }

        // Cross-asset referential integrity: when Data/PassiveSkills.datc64 is readable in workspace/bundles
        // (or when a stock archive is attached), every node ID in the .psg must exist as a PassiveSkillGraphId.
        HashSet<uint>? knownPassiveSkillIds = TryLoadKnownPassiveSkillGraphIds(workspace, out bool passiveSkillsUnavailableWithStock);
        if (passiveSkillsUnavailableWithStock)
        {
            diags.Add(new EditorDiagnostic(
                "PSG_UNKNOWN_PASSIVE_SKILL",
                "error",
                canonical,
                DataTableService.PassiveSkillsDatPath,
                $"Unable to validate PSG node IDs against {DataTableService.PassiveSkillsDatPath}: table could not be loaded from overlay or stock archive."));
        }
        else if (knownPassiveSkillIds is not null)
        {
            var unknownIds = new List<uint>();
            foreach (uint id in existing)
            {
                if (id == 0 || id > ushort.MaxValue)
                {
                    continue; // Already reported as PSG_INVALID_NODE_ID.
                }

                if (!knownPassiveSkillIds.Contains(id)
                    && (pendingValidPassiveSkillIds is null || !pendingValidPassiveSkillIds.Contains(id)))
                {
                    unknownIds.Add(id);
                }
            }

            if (unknownIds.Count > 0)
            {
                unknownIds.Sort();
                string idList = string.Join(", ", unknownIds.Take(10));
                if (unknownIds.Count > 10)
                {
                    idList += $" (+{unknownIds.Count - 10} more)";
                }

                diags.Add(new EditorDiagnostic(
                    "PSG_UNKNOWN_PASSIVE_SKILL",
                    "error",
                    canonical,
                    $"node:{unknownIds[0]}",
                    $"PSG references {unknownIds.Count} passive skill ID(s) missing from {DataTableService.PassiveSkillsDatPath}: [{idList}]. Add matching rows in PassiveSkills.datc64 before committing."));
            }
        }

        return diags;
    }

    private static HashSet<uint>? TryLoadKnownPassiveSkillGraphIds(EditorWorkspace workspace, out bool unavailableWithStock)
    {
        unavailableWithStock = false;
        if (!workspace.TryReadBytes(DataTableService.PassiveSkillsDatPath, out byte[] datBytes, out _))
        {
            unavailableWithStock = workspace.HasStockArchive && workspace.BundlesRoot is not null;
            return null;
        }

        try
        {
            Dat64Table table = Dat64Table.Parse(datBytes, utf32Strings: false);
            if (!Dat64SchemaRegistry.LoadDefault329().Tables.TryGetValue("PassiveSkills", out Dat64TableSchema? schema)
                || schema is null
                || (table.RowCount > 0 && schema.RowStride != table.RowStride)
                || !schema.TryResolveColumn("PassiveSkillGraphId", out Dat64ColumnSchema? gidCol)
                || gidCol is null)
            {
                return null;
            }

            var ids = new HashSet<uint>(table.RowCount);
            for (int r = 0; r < table.RowCount; r++)
            {
                uint gid = table.ReadUInt16(r, gidCol.Offset);
                if (gid > 0)
                {
                    ids.Add(gid);
                }
            }

            return ids;
        }
        catch
        {
            // If PassiveSkills.datc64 itself is corrupt, let DAT validation / preflight report that file.
            return null;
        }
    }

    public static EditorDiagnostic? ValidateOrbit(
        IReadOnlyList<byte> orbits,
        uint orbit,
        uint orbitIndex,
        string canonical,
        uint nodeId)
    {
        if (orbits.Count == 0)
        {
            return null;
        }

        if (orbit >= (uint)orbits.Count)
        {
            return new EditorDiagnostic(
                "PSG_INVALID_ORBIT",
                "error",
                canonical,
                $"node:{nodeId}",
                $"Node {nodeId} has invalid orbit {orbit} (valid range: 0..{orbits.Count - 1}).");
        }

        int capacity = orbits[(int)orbit];
        if (orbitIndex >= (uint)capacity)
        {
            return new EditorDiagnostic(
                "PSG_INVALID_ORBIT_INDEX",
                "error",
                canonical,
                $"node:{nodeId}",
                $"Node {nodeId} has invalid orbitIndex {orbitIndex} for orbit {orbit} (valid range: 0..{Math.Max(0, capacity - 1)}).");
        }

        return null;
    }

    public AssetOperationResult<PsgInspectResult> Edit(string virtualPath, PsgEditRequest req, bool dryRun = false)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        byte[] beforeBytes = _session.Workspace.ReadBytes(canonical, out _);
        PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(beforeBytes, canonical);

        var groups = doc.Groups.ToList();
        var roots = doc.Roots.ToList();
        var changes = new List<SemanticDiffEntry>();
        string action = (req.Action ?? string.Empty).Trim().ToLowerInvariant();

        switch (action)
        {
            case "add_group":
            {
                float x = req.X ?? 0f;
                float y = req.Y ?? 0f;
                if (!float.IsFinite(x) || !float.IsFinite(y))
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "Group coordinates X and Y must be finite numbers.");
                }

                var newGroup = new PassiveSkillGraphGroup(
                    x, y,
                    req.Association ?? 0u,
                    req.BackgroundOverride ?? 0u,
                    req.JewelPositionReference ?? 0,
                    []);
                groups.Add(newGroup);
                changes.Add(new SemanticDiffEntry("added", $"groups[{groups.Count - 1}]", null, $"({x}, {y})"));
                break;
            }

            case "move_group":
            {
                int idx = RequireGroupIndex(req.GroupIndex, groups.Count);
                PassiveSkillGraphGroup old = groups[idx];
                float nx = req.X ?? old.X;
                float ny = req.Y ?? old.Y;
                if (!float.IsFinite(nx) || !float.IsFinite(ny))
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "Group coordinates X and Y must be finite numbers.");
                }

                groups[idx] = old with { X = nx, Y = ny };
                changes.Add(new SemanticDiffEntry("modified", $"groups[{idx}].position", $"({old.X}, {old.Y})", $"({nx}, {ny})"));
                break;
            }

            case "batch_move_nodes":
            case "batch_move_groups":
            {
                if (req.GroupMoves is null || req.GroupMoves.Count == 0)
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "'groupMoves' must contain at least one move for batch_move_nodes.");
                }

                foreach (PsgGroupMove move in req.GroupMoves)
                {
                    int idx = RequireGroupIndex(move.GroupIndex, groups.Count);
                    if (!float.IsFinite(move.X) || !float.IsFinite(move.Y))
                    {
                        throw new EditorException(EditorErrorCodes.InvalidArgument, "Group coordinates X and Y must be finite numbers.");
                    }

                    PassiveSkillGraphGroup old = groups[idx];
                    groups[idx] = old with { X = move.X, Y = move.Y };
                    changes.Add(new SemanticDiffEntry("modified", $"groups[{idx}].position", $"({old.X}, {old.Y})", $"({move.X}, {move.Y})"));
                }

                break;
            }

            case "batch_delete_nodes":
            {
                if (req.NodeIds is null || req.NodeIds.Count == 0)
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "'nodeIds' must contain at least one node ID for batch_delete_nodes.");
                }

                var toRemove = new HashSet<uint>(req.NodeIds);
                foreach (uint id in toRemove)
                {
                    if (doc.Roots.Contains(id))
                    {
                        return AssetOperationResult<PsgInspectResult>.Failure(
                            EditorErrorCodes.ValidationFailed,
                            "Cannot delete a passive tree root node.",
                            [new EditorDiagnostic("PSG_DELETE_ROOT", "error", canonical, $"node:{id}", "Cannot delete a passive tree root node.")],
                            dryRun: dryRun);
                    }
                }

                var actuallyRemoved = new HashSet<uint>();
                for (int i = 0; i < groups.Count; i++)
                {
                    var oldNodes = groups[i].Nodes;
                    var newNodes = new List<PassiveSkillGraphNode>(oldNodes.Count);
                    foreach (PassiveSkillGraphNode n in oldNodes)
                    {
                        if (toRemove.Contains(n.Id))
                        {
                            actuallyRemoved.Add(n.Id);
                            continue;
                        }

                        var filtered = n.Connections.Where(c => !toRemove.Contains(c)).ToList();
                        newNodes.Add(filtered.Count == n.Connections.Count ? n : n with { Connections = filtered });
                    }

                    groups[i] = groups[i] with { Nodes = newNodes };
                }

                if (actuallyRemoved.Count == 0)
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"None of the requested nodes were found in '{canonical}'.");
                }

                roots.RemoveAll(r => actuallyRemoved.Contains(r));
                foreach (uint id in actuallyRemoved.OrderBy(static x => x))
                {
                    changes.Add(new SemanticDiffEntry("removed", $"node:{id}", $"node:{id}", null));
                }

                break;
            }

            case "add_node":
            {
                if (!req.NodeId.HasValue)
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "'nodeId' is required for add_node.");
                }

                uint nodeId = req.NodeId.Value;
                uint orbit = req.Orbit ?? 0u;
                uint orbitIndex = req.OrbitIndex ?? 0u;
                EditorDiagnostic? orbitDiag = ValidateOrbit(doc.Orbits, orbit, orbitIndex, canonical, nodeId);
                if (orbitDiag is not null)
                {
                    return AssetOperationResult<PsgInspectResult>.Failure(
                        EditorErrorCodes.ValidationFailed,
                        orbitDiag.Message,
                        [orbitDiag],
                        dryRun: dryRun);
                }

                int idx = RequireGroupIndex(req.GroupIndex, groups.Count);
                PassiveSkillGraphGroup g = groups[idx];
                var nodes = g.Nodes.ToList();
                var added = new PassiveSkillGraphNode(nodeId, orbit, orbitIndex, []);
                nodes.Add(added);
                groups[idx] = g with { Nodes = nodes };
                changes.Add(new SemanticDiffEntry("added", $"groups[{idx}].node:{added.Id}", null, $"orbit={added.Orbit}, idx={added.OrbitIndex}"));
                break;
            }

            case "remove_node":
            {
                uint id = RequireNodeId(req.NodeId, "nodeId");
                if (doc.Roots.Contains(id))
                {
                    return AssetOperationResult<PsgInspectResult>.Failure(
                        EditorErrorCodes.ValidationFailed,
                        "Cannot delete a passive tree root node.",
                        [new EditorDiagnostic("PSG_DELETE_ROOT", "error", canonical, $"node:{id}", "Cannot delete a passive tree root node.")],
                        dryRun: dryRun);
                }

                bool removed = false;
                for (int i = 0; i < groups.Count; i++)
                {
                    var oldNodes = groups[i].Nodes;
                    var newNodes = new List<PassiveSkillGraphNode>(oldNodes.Count);
                    foreach (PassiveSkillGraphNode n in oldNodes)
                    {
                        if (n.Id == id)
                        {
                            removed = true;
                            continue;
                        }

                        var filtered = n.Connections.Where(c => c != id).ToList();
                        newNodes.Add(filtered.Count == n.Connections.Count ? n : n with { Connections = filtered });
                    }

                    groups[i] = groups[i] with { Nodes = newNodes };
                }

                if (!removed)
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"Node {id} not found in '{canonical}'.");
                }

                roots.RemoveAll(r => r == id);
                changes.Add(new SemanticDiffEntry("removed", $"node:{id}", $"node:{id}", null));
                break;
            }

            case "connect":
            {
                uint from = RequireNodeId(req.NodeId, "nodeId");
                uint to = RequireNodeId(req.TargetNodeId, "targetNodeId");
                if (!UpdateNode(groups, from, n =>
                    n.Connections.Contains(to)
                        ? n
                        : n with { Connections = [.. n.Connections, to] }))
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"Source node {from} not found in '{canonical}'.");
                }

                changes.Add(new SemanticDiffEntry("added", $"edge:{from}->{to}", null, $"{from}->{to}"));

                if (req.Bidirectional)
                {
                    if (!UpdateNode(groups, to, n =>
                        n.Connections.Contains(from)
                            ? n
                            : n with { Connections = [.. n.Connections, from] }))
                    {
                        throw new EditorException(EditorErrorCodes.NotFound, $"Target node {to} not found in '{canonical}'.");
                    }

                    changes.Add(new SemanticDiffEntry("added", $"edge:{to}->{from}", null, $"{to}->{from}"));
                }

                break;
            }

            case "disconnect":
            {
                uint from = RequireNodeId(req.NodeId, "nodeId");
                uint to = RequireNodeId(req.TargetNodeId, "targetNodeId");
                bool removedFrom = false;
                bool removedTo = false;
                bool foundFrom = UpdateNode(groups, from, n =>
                {
                    if (!n.Connections.Contains(to))
                    {
                        return n;
                    }

                    removedFrom = true;
                    return n with { Connections = n.Connections.Where(c => c != to).ToList() };
                });
                bool foundTo = UpdateNode(groups, to, n =>
                {
                    if (!n.Connections.Contains(from))
                    {
                        return n;
                    }

                    removedTo = true;
                    return n with { Connections = n.Connections.Where(c => c != from).ToList() };
                });
                if (!foundFrom && !foundTo)
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"Neither node {from} nor {to} found in '{canonical}'.");
                }

                if (!removedFrom && !removedTo)
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"No edge exists between node {from} and node {to} in '{canonical}'.");
                }

                changes.Add(new SemanticDiffEntry("removed", $"edge:{from}<->{to}", $"{from}<->{to}", null));
                break;
            }

            case "add_root":
            {
                uint id = RequireNodeId(req.NodeId, "nodeId");
                bool nodeExists = groups.Any(g => g.Nodes.Any(n => n.Id == id));
                if (!roots.Contains(id))
                {
                    roots.Add(id);
                    if (nodeExists)
                    {
                        changes.Add(new SemanticDiffEntry("added", $"roots:{id}", null, id.ToString()));
                    }
                }

                break;
            }

            case "remove_root":
            {
                uint id = RequireNodeId(req.NodeId, "nodeId");
                if (!roots.Remove(id))
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"Root {id} not found.");
                }

                changes.Add(new SemanticDiffEntry("removed", $"roots:{id}", id.ToString(), null));
                break;
            }

            default:
                throw new EditorException(
                    EditorErrorCodes.InvalidArgument,
                    $"Unsupported psg_edit action '{req.Action}'. Expected: add_group, move_group, add_node, remove_node, connect, disconnect, add_root, remove_root.");
        }

        PassiveSkillGraphDocument updated = doc with { Groups = groups, Roots = roots };
        IReadOnlyList<EditorDiagnostic> diags = ValidateDocument(_session.Workspace, updated, canonical);

        var diff = new SemanticDiff($"psg {action} on {canonical} ({changes.Count} change(s)).", changes);
        byte[] newBytes = diags.Any(static d => d.Severity == "error")
            ? []
            : PassiveSkillGraphCodec.Instance.Write(updated);

        var view = new PsgInspectResult(
            canonical,
            "workspace",
            updated.Version,
            updated.Kind,
            updated.Orbits,
            updated.Roots,
            updated.Groups.Count,
            updated.Groups.Sum(static g => g.Nodes.Count),
            updated.Groups.Take(50).Select((g, i) => new PsgGroupView(i, g.X, g.Y, g.Association, g.BackgroundOverride, g.JewelPositionReference, g.Nodes)).ToList(),
            null,
            diags);

        return _session.CommitSingleFile(canonical, newBytes, $"psg_edit:{action}", diff, diags, view, dryRun);
    }

    private static int RequireGroupIndex(int? index, int count)
    {
        if (!index.HasValue || index.Value < 0 || index.Value >= count)
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"Invalid groupIndex '{index}' (group count: {count}).");
        }

        return index.Value;
    }

    private static uint RequireNodeId(uint? id, string name)
    {
        if (!id.HasValue)
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"'{name}' is required.");
        }

        return id.Value;
    }

    private static bool UpdateNode(List<PassiveSkillGraphGroup> groups, uint nodeId, Func<PassiveSkillGraphNode, PassiveSkillGraphNode> transform)
    {
        for (int i = 0; i < groups.Count; i++)
        {
            var nodes = groups[i].Nodes;
            for (int j = 0; j < nodes.Count; j++)
            {
                if (nodes[j].Id == nodeId)
                {
                    var copy = nodes.ToList();
                    copy[j] = transform(nodes[j]);
                    groups[i] = groups[i] with { Nodes = copy };
                    return true;
                }
            }
        }

        return false;
    }
}
