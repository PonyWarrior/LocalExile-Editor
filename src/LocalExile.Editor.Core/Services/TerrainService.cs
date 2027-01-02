using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Terrain;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Diff;
using LocalExile.Editor.Core.Transactions;

namespace LocalExile.Editor.Core.Services;

public sealed record TerrainGraphNodeView(
    int Index,
    int X,
    int Y,
    IReadOnlyList<int> EdgeTargets,
    string Tag);

public sealed record TerrainGraphHeaderView(
    string Key,
    IReadOnlyList<string> Values);

public sealed record TerrainGraphModelView(
    int? Version,
    IReadOnlyList<TerrainGraphHeaderView> Headers,
    int NodeCount,
    int EdgeCount,
    IReadOnlyList<TerrainGraphNodeView> Nodes,
    IReadOnlyList<string> Edges);

public sealed record TerrainInspectResult(
    string VirtualPath,
    string Source,
    string Format,
    object Model,
    IReadOnlyList<EditorDiagnostic> Diagnostics);

public sealed record TerrainNodeMove(
    int NodeIndex,
    int X,
    int Y);

public sealed record TerrainEditRequest(
    string Action,
    string? Key = null,
    string? JsonPath = null,
    JsonElement? Value = null,
    string? StringValue = null,
    int? NodeIndex = null,
    int? TargetNodeIndex = null,
    int? X = null,
    int? Y = null,
    string? Tag = null,
    int? Row = null,
    int? Col = null,
    string? CellKind = null,
    int? TagIndex = null,
    int? LineIndex = null,
    IReadOnlyList<TerrainNodeMove>? NodeMoves = null);

public sealed class TerrainService
{
    private readonly DocumentSession _session;

    public TerrainService(DocumentSession session) => _session = session;

    public static bool IsTerrainExtension(string ext)
        => ext.Equals(".env", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".dgr", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".tgr", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".arm", StringComparison.OrdinalIgnoreCase)
           || ext.Equals(".tsi", StringComparison.OrdinalIgnoreCase)
           || TerrainLineCodec.SupportedExtensions.Contains(ext);

    public TerrainInspectResult Inspect(string virtualPath)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        byte[] bytes = _session.Workspace.ReadBytes(canonical, out string source);
        string ext = Path.GetExtension(canonical).ToLowerInvariant();

        switch (ext)
        {
            case ".env":
            {
                EnvFileDocument doc = EnvFileCodec.Instance.Parse(bytes, canonical);
                var diags = EnvFileCodec.Instance.Validate(doc, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)).ToList();
                return new TerrainInspectResult(canonical, source, "env", doc.Root, diags);
            }

            case ".dgr":
            case ".tgr":
            {
                TerrainGraphDocument doc = TerrainGraphCodec.Instance.Parse(bytes, canonical);
                var diags = TerrainGraphCodec.Instance.Validate(doc, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)).ToList();
                return new TerrainInspectResult(canonical, source, ext.TrimStart('.'), BuildTerrainGraphModelView(doc), diags);
            }

            case ".arm":
            {
                RoomFileDocument doc = RoomFileCodec.Instance.Parse(bytes, canonical);
                var diags = RoomFileCodec.Instance.Validate(doc, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)).ToList();
                return new TerrainInspectResult(canonical, source, "arm", new
                {
                    doc.Version,
                    doc.ExpectedWidth,
                    doc.ExpectedHeight,
                    doc.Dictionary,
                    GridRowCount = doc.GridRows.Count,
                }, diags);
            }

            case ".tsi":
            {
                TsiFileDocument doc = TsiFileCodec.Instance.Parse(bytes, canonical);
                var diags = TsiFileCodec.Instance.Validate(doc, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)).ToList();
                return new TerrainInspectResult(canonical, source, "tsi", new
                {
                    doc.Version,
                    Entries = doc.Entries.Select(e => new { e.Key, Value = TerrainTextTokenizer.FormatLine(e.Values) }),
                }, diags);
            }

            default:
                if (!TerrainLineCodec.SupportedExtensions.Contains(ext))
                {
                    throw new EditorException(EditorErrorCodes.UnsupportedFormat, $"Unsupported terrain extension '{ext}' for '{canonical}'.");
                }
                else
                {
                    TerrainLineDocument doc = TerrainLineCodec.Instance.Parse(bytes, canonical);
                    var diags = TerrainLineCodec.Instance.Validate(doc, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)).ToList();
                    return new TerrainInspectResult(canonical, source, ext.TrimStart('.'), new
                    {
                        doc.Version,
                        LineCount = doc.Lines.Count,
                        Lines = doc.Lines.Select((l, i) => new { Index = i, Text = l.Comment ?? TerrainTextTokenizer.FormatLine(l.Tokens) }),
                    }, diags);
                }
        }
    }

    public AssetOperationResult<TerrainInspectResult> Edit(string virtualPath, TerrainEditRequest req, bool dryRun = false)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        byte[] beforeBytes = _session.Workspace.ReadBytes(canonical, out _);
        string ext = Path.GetExtension(canonical).ToLowerInvariant();
        string action = (req.Action ?? string.Empty).Trim().ToLowerInvariant();

        return ext switch
        {
            ".env" => EditEnv(canonical, beforeBytes, req, action, dryRun),
            ".dgr" or ".tgr" => EditGraph(canonical, ext, beforeBytes, req, action, dryRun),
            ".arm" => EditArm(canonical, beforeBytes, req, action, dryRun),
            ".tsi" => EditTsi(canonical, beforeBytes, req, action, dryRun),
            _ when TerrainLineCodec.SupportedExtensions.Contains(ext) => EditLineFile(canonical, ext, beforeBytes, req, action, dryRun),
            _ => throw new EditorException(EditorErrorCodes.UnsupportedFormat, $"Unsupported terrain extension '{ext}'."),
        };
    }

    private AssetOperationResult<TerrainInspectResult> EditEnv(string canonical, byte[] beforeBytes, TerrainEditRequest req, string action, bool dryRun)
    {
        EnvFileDocument doc = EnvFileCodec.Instance.Parse(beforeBytes, canonical);
        string beforeText = EnvFileCodec.Format(doc);
        string path = req.JsonPath ?? req.Key ?? throw new EditorException(EditorErrorCodes.InvalidArgument, "'jsonPath' or 'key' is required for .env edit.");
        string[] segments = path.Trim().TrimStart('$').TrimStart('.').Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "Empty JSON path.");
        }

        JsonObject cursor = doc.Root;
        for (int i = 0; i < segments.Length - 1; i++)
        {
            if (cursor[segments[i]] is not JsonObject next)
            {
                if (action is "remove_json_path" or "remove_key")
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"JSON path '{path}' not found.");
                }

                next = new JsonObject();
                cursor[segments[i]] = next;
            }

            cursor = next;
        }

        string leaf = segments[^1];
        switch (action)
        {
            case "set_json_path":
            case "set_key":
                cursor[leaf] = req.Value.HasValue
                    ? JsonNode.Parse(req.Value.Value.GetRawText())
                    : JsonValue.Create(req.StringValue);
                break;

            case "remove_json_path":
            case "remove_key":
                if (!cursor.Remove(leaf))
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"JSON key '{path}' not found.");
                }
                break;

            default:
                throw new EditorException(EditorErrorCodes.InvalidArgument, $"Unsupported .env action '{req.Action}'. Expected: set_json_path, remove_json_path.");
        }

        IReadOnlyList<EditorDiagnostic> diags = EnvFileCodec.Instance.Validate(doc, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)).ToList();
        string afterText = EnvFileCodec.Format(doc);
        SemanticDiff diff = SemanticDiffEngine.ComputeTextDiff(canonical, beforeText, afterText);
        byte[] newBytes = EnvFileCodec.Instance.Write(doc);
        return _session.CommitSingleFile(canonical, newBytes, $"terrain_edit:env:{action}", diff, diags, new TerrainInspectResult(canonical, "workspace", "env", doc.Root, diags), dryRun);
    }

    private AssetOperationResult<TerrainInspectResult> EditGraph(string canonical, string ext, byte[] beforeBytes, TerrainEditRequest req, string action, bool dryRun)
    {
        TerrainGraphDocument doc = TerrainGraphCodec.Instance.Parse(beforeBytes, canonical);
        string beforeText = TerrainGraphCodec.Format(doc);
        var headers = doc.Headers.ToList();
        var nodes = doc.Nodes.ToList();
        var edges = doc.Edges.ToList();

        switch (action)
        {
            case "move_node":
            {
                int idx = RequireIndex(req.NodeIndex, nodes.Count, "nodeIndex");
                TerrainGraphNode n = nodes[idx];
                nodes[idx] = n with { X = req.X ?? n.X, Y = req.Y ?? n.Y };
                break;
            }

            case "batch_move_nodes":
            {
                if (req.NodeMoves is null || req.NodeMoves.Count == 0)
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "'nodeMoves' must contain at least one move for batch_move_nodes.");
                }

                foreach (TerrainNodeMove move in req.NodeMoves)
                {
                    int idx = RequireIndex(move.NodeIndex, nodes.Count, "nodeIndex");
                    TerrainGraphNode n = nodes[idx];
                    nodes[idx] = n with { X = move.X, Y = move.Y };
                }

                break;
            }

            case "set_node_tag":
            {
                int idx = RequireIndex(req.NodeIndex, nodes.Count, "nodeIndex");
                string tag = req.Tag ?? req.StringValue ?? throw new EditorException(EditorErrorCodes.InvalidArgument, "'tag' is required.");
                nodes[idx] = nodes[idx] with { Tag = tag };
                break;
            }

            case "add_node":
            {
                string tag = req.Tag ?? req.StringValue ?? "room";
                nodes.Add(new TerrainGraphNode(req.X ?? 0, req.Y ?? 0, [], tag, []));
                SyncHeaderCount(headers, "Nodes", nodes.Count);
                break;
            }

            case "connect_nodes":
            {
                int a = RequireIndex(req.NodeIndex, nodes.Count, "nodeIndex");
                int b = RequireIndex(req.TargetNodeIndex, nodes.Count, "targetNodeIndex");
                int edgeIndex = FindEdgeIndex(edges, a, b);
                if (edgeIndex < 0)
                {
                    edges.Add(new TerrainGraphEdge([
                        new TerrainToken(a.ToString(CultureInfo.InvariantCulture), Quoted: false),
                        new TerrainToken(b.ToString(CultureInfo.InvariantCulture), Quoted: false),
                        new TerrainToken("0", Quoted: false),
                        new TerrainToken("0", Quoted: false),
                    ]));
                    edgeIndex = edges.Count - 1;
                    SyncHeaderCount(headers, "Edges", edges.Count);
                }

                if (!nodes[a].EdgeTargets.Contains(edgeIndex))
                {
                    nodes[a] = nodes[a] with { EdgeTargets = [.. nodes[a].EdgeTargets, edgeIndex] };
                }

                break;
            }

            case "disconnect_nodes":
            {
                int a = RequireIndex(req.NodeIndex, nodes.Count, "nodeIndex");
                int b = RequireIndex(req.TargetNodeIndex, nodes.Count, "targetNodeIndex");
                int removedIndex = FindEdgeIndex(edges, a, b);
                if (removedIndex < 0)
                {
                    removedIndex = FindEdgeIndex(edges, b, a);
                }

                if (removedIndex >= 0)
                {
                    edges.RemoveAt(removedIndex);
                    for (int i = 0; i < nodes.Count; i++)
                    {
                        var remapped = new List<int>(nodes[i].EdgeTargets.Count);
                        foreach (int edgeIdx in nodes[i].EdgeTargets)
                        {
                            if (edgeIdx == removedIndex)
                            {
                                continue;
                            }

                            remapped.Add(edgeIdx > removedIndex ? edgeIdx - 1 : edgeIdx);
                        }

                        nodes[i] = nodes[i] with { EdgeTargets = remapped };
                    }

                    SyncHeaderCount(headers, "Edges", edges.Count);
                }

                break;
            }

            default:
                throw new EditorException(EditorErrorCodes.InvalidArgument, $"Unsupported {ext} action '{req.Action}'. Expected: move_node, set_node_tag, add_node, connect_nodes, disconnect_nodes.");
        }

        TerrainGraphDocument updated = doc with { Headers = headers, Nodes = nodes, Edges = edges };
        IReadOnlyList<EditorDiagnostic> diags = TerrainGraphCodec.Instance.Validate(updated, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)).ToList();
        string afterText = TerrainGraphCodec.Format(updated);
        SemanticDiff diff = SemanticDiffEngine.ComputeTextDiff(canonical, beforeText, afterText);
        byte[] newBytes = TerrainGraphCodec.Instance.Write(updated);
        var view = new TerrainInspectResult(canonical, "workspace", ext.TrimStart('.'), BuildTerrainGraphModelView(updated), diags);
        return _session.CommitSingleFile(canonical, newBytes, $"terrain_edit:{ext}:{action}", diff, diags, view, dryRun);
    }

    private static TerrainGraphModelView BuildTerrainGraphModelView(TerrainGraphDocument doc) => new(
        doc.Version,
        doc.Headers.Select(static h => new TerrainGraphHeaderView(h.Key, h.Values.Select(static v => v.ToWireString()).ToList())).ToList(),
        doc.Nodes.Count,
        doc.Edges.Count,
        doc.Nodes.Select(static (n, i) => new TerrainGraphNodeView(i, n.X, n.Y, n.EdgeTargets, n.Tag)).ToList(),
        doc.Edges.Select(static e => TerrainTextTokenizer.FormatLine(e.Tokens)).ToList());

    private static int FindEdgeIndex(List<TerrainGraphEdge> edges, int sourceNode, int targetNode)
    {
        for (int i = 0; i < edges.Count; i++)
        {
            IReadOnlyList<TerrainToken> tokens = edges[i].Tokens;
            if (tokens.Count >= 2 && tokens[0].IsInt && tokens[1].IsInt
                && tokens[0].AsInt() == sourceNode && tokens[1].AsInt() == targetNode)
            {
                return i;
            }
        }

        return -1;
    }

    private AssetOperationResult<TerrainInspectResult> EditArm(string canonical, byte[] beforeBytes, TerrainEditRequest req, string action, bool dryRun)
    {
        RoomFileDocument doc = RoomFileCodec.Instance.Parse(beforeBytes, canonical);
        string beforeText = RoomFileCodec.Format(doc);
        var dict = doc.Dictionary.ToList();
        var rows = doc.GridRows.ToList();

        switch (action)
        {
            case "add_dictionary_entry":
            {
                string val = req.StringValue ?? throw new EditorException(EditorErrorCodes.InvalidArgument, "'stringValue' is required.");
                dict.Add(val);
                break;
            }

            case "set_cell":
            {
                int r = RequireIndex(req.Row, rows.Count, "row");
                var cells = rows[r].Cells.ToList();
                int c = RequireIndex(req.Col, cells.Count, "col");
                string kind = (req.CellKind ?? "n").Trim().ToLowerInvariant();
                cells[c] = kind switch
                {
                    "n" or "s" or "o" => new RoomSimpleSlotCell(kind),
                    "f" => new RoomFillSlotCell(req.TagIndex ?? 0),
                    _ => throw new EditorException(EditorErrorCodes.InvalidArgument, $"Unsupported cellKind '{kind}'. Expected: n, s, o, f."),
                };
                rows[r] = new RoomSlotRow(cells);
                break;
            }

            default:
                throw new EditorException(EditorErrorCodes.InvalidArgument, $"Unsupported .arm action '{req.Action}'. Expected: add_dictionary_entry, set_cell.");
        }

        RoomFileDocument updated = doc with { Dictionary = dict, GridRows = rows };
        IReadOnlyList<EditorDiagnostic> diags = RoomFileCodec.Instance.Validate(updated, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)).ToList();
        string afterText = RoomFileCodec.Format(updated);
        SemanticDiff diff = SemanticDiffEngine.ComputeTextDiff(canonical, beforeText, afterText);
        byte[] newBytes = RoomFileCodec.Instance.Write(updated);
        var view = new TerrainInspectResult(canonical, "workspace", "arm", new
        {
            updated.Version,
            updated.ExpectedWidth,
            updated.ExpectedHeight,
            updated.Dictionary,
            GridRowCount = updated.GridRows.Count,
        }, diags);
        return _session.CommitSingleFile(canonical, newBytes, $"terrain_edit:arm:{action}", diff, diags, view, dryRun);
    }

    private AssetOperationResult<TerrainInspectResult> EditTsi(string canonical, byte[] beforeBytes, TerrainEditRequest req, string action, bool dryRun)
    {
        TsiFileDocument doc = TsiFileCodec.Instance.Parse(beforeBytes, canonical);
        string beforeText = TsiFileCodec.Format(doc);
        var entries = doc.Entries.ToList();
        string key = req.Key ?? throw new EditorException(EditorErrorCodes.InvalidArgument, "'key' is required for .tsi edit.");

        switch (action)
        {
            case "set_entry":
            case "set_key":
            {
                string valStr = req.StringValue ?? throw new EditorException(EditorErrorCodes.InvalidArgument, "'stringValue' is required.");
                List<TerrainToken> tokens = TerrainTextTokenizer.TokenizeLine(valStr);
                int idx = entries.FindIndex(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
                var entry = new TsiEntry(key, tokens);
                if (idx >= 0) entries[idx] = entry;
                else entries.Add(entry);
                break;
            }

            case "remove_entry":
            case "remove_key":
                entries.RemoveAll(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
                break;

            default:
                throw new EditorException(EditorErrorCodes.InvalidArgument, $"Unsupported .tsi action '{req.Action}'. Expected: set_entry, remove_entry.");
        }

        TsiFileDocument updated = doc with { Entries = entries };
        IReadOnlyList<EditorDiagnostic> diags = TsiFileCodec.Instance.Validate(updated, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)).ToList();
        string afterText = TsiFileCodec.Format(updated);
        SemanticDiff diff = SemanticDiffEngine.ComputeTextDiff(canonical, beforeText, afterText);
        byte[] newBytes = TsiFileCodec.Instance.Write(updated);
        var view = new TerrainInspectResult(canonical, "workspace", "tsi", new
        {
            updated.Version,
            Entries = updated.Entries.Select(e => new { e.Key, Value = TerrainTextTokenizer.FormatLine(e.Values) }),
        }, diags);
        return _session.CommitSingleFile(canonical, newBytes, $"terrain_edit:tsi:{action}", diff, diags, view, dryRun);
    }

    private AssetOperationResult<TerrainInspectResult> EditLineFile(string canonical, string ext, byte[] beforeBytes, TerrainEditRequest req, string action, bool dryRun)
    {
        TerrainLineDocument doc = TerrainLineCodec.Instance.Parse(beforeBytes, canonical);
        string beforeText = TerrainLineCodec.Format(doc);
        var lines = doc.Lines.ToList();

        switch (action)
        {
            case "append_line":
            {
                string lineText = req.StringValue ?? throw new EditorException(EditorErrorCodes.InvalidArgument, "'stringValue' is required.");
                lines.Add(new TerrainLine(TerrainTextTokenizer.TokenizeLine(lineText)));
                break;
            }

            case "set_line":
            {
                int idx = RequireIndex(req.LineIndex, lines.Count, "lineIndex");
                string lineText = req.StringValue ?? throw new EditorException(EditorErrorCodes.InvalidArgument, "'stringValue' is required.");
                lines[idx] = new TerrainLine(TerrainTextTokenizer.TokenizeLine(lineText));
                break;
            }

            case "remove_line":
            {
                int idx = RequireIndex(req.LineIndex, lines.Count, "lineIndex");
                lines.RemoveAt(idx);
                break;
            }

            default:
                throw new EditorException(EditorErrorCodes.InvalidArgument, $"Unsupported {ext} action '{req.Action}'. Expected: append_line, set_line, remove_line.");
        }

        TerrainLineDocument updated = doc with { Lines = lines };
        IReadOnlyList<EditorDiagnostic> diags = TerrainLineCodec.Instance.Validate(updated, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)).ToList();
        string afterText = TerrainLineCodec.Format(updated);
        SemanticDiff diff = SemanticDiffEngine.ComputeTextDiff(canonical, beforeText, afterText);
        byte[] newBytes = TerrainLineCodec.Instance.Write(updated);
        var view = new TerrainInspectResult(canonical, "workspace", ext.TrimStart('.'), new
        {
            updated.Version,
            LineCount = updated.Lines.Count,
            Lines = updated.Lines.Select((l, i) => new { Index = i, Text = l.Comment ?? TerrainTextTokenizer.FormatLine(l.Tokens) }),
        }, diags);
        return _session.CommitSingleFile(canonical, newBytes, $"terrain_edit:{ext}:{action}", diff, diags, view, dryRun);
    }

    private static void SyncHeaderCount(List<TerrainGraphHeaderEntry> headers, string key, int count)
    {
        int idx = headers.FindIndex(h => string.Equals(h.Key, key, StringComparison.Ordinal));
        var entry = new TerrainGraphHeaderEntry(key, [new TerrainToken(count.ToString(), Quoted: false)]);
        if (idx >= 0) headers[idx] = entry;
        else headers.Add(entry);
    }

    private static int RequireIndex(int? index, int count, string name)
    {
        if (!index.HasValue || index.Value < 0 || index.Value >= count)
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"Invalid {name} '{index}' (count: {count}).");
        }

        return index.Value;
    }
}
