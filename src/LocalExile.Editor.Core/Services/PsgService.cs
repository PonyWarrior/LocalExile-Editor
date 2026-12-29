using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Transactions;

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
    byte? JewelPositionReference = null);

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
                groups[idx] = old with { X = nx, Y = ny };
                changes.Add(new SemanticDiffEntry("modified", $"groups[{idx}].position", $"({old.X}, {old.Y})", $"({nx}, {ny})"));
                break;
            }

            case "add_node":
            {
                if (!req.NodeId.HasValue)
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "'nodeId' is required for add_node.");
                }

                int idx = RequireGroupIndex(req.GroupIndex, groups.Count);
                PassiveSkillGraphGroup g = groups[idx];
                var nodes = g.Nodes.ToList();
                var added = new PassiveSkillGraphNode(req.NodeId.Value, req.Orbit ?? 0u, req.OrbitIndex ?? 0u, []);
                nodes.Add(added);
                groups[idx] = g with { Nodes = nodes };
                changes.Add(new SemanticDiffEntry("added", $"groups[{idx}].node:{added.Id}", null, $"orbit={added.Orbit}, idx={added.OrbitIndex}"));
                break;
            }

            case "remove_node":
            {
                uint id = RequireNodeId(req.NodeId, "nodeId");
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
                break;
            }

            case "disconnect":
            {
                uint from = RequireNodeId(req.NodeId, "nodeId");
                uint to = RequireNodeId(req.TargetNodeId, "targetNodeId");
                bool foundFrom = UpdateNode(groups, from, n => n with { Connections = n.Connections.Where(c => c != to).ToList() });
                bool foundTo = UpdateNode(groups, to, n => n with { Connections = n.Connections.Where(c => c != from).ToList() });
                if (!foundFrom && !foundTo)
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"Neither node {from} nor {to} found in '{canonical}'.");
                }

                changes.Add(new SemanticDiffEntry("removed", $"edge:{from}<->{to}", $"{from}<->{to}", null));
                break;
            }

            case "add_root":
            {
                uint id = RequireNodeId(req.NodeId, "nodeId");
                if (!roots.Contains(id))
                {
                    roots.Add(id);
                }

                changes.Add(new SemanticDiffEntry("added", $"roots:{id}", null, id.ToString()));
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
        IReadOnlyList<EditorDiagnostic> diags = PassiveSkillGraphCodec.Instance
            .Validate(updated, canonical)
            .Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical))
            .ToList();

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
