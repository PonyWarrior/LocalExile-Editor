using System.Text.Json;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Terrain;
using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Diff;
using LocalExile.Editor.Core.Transactions;

namespace LocalExile.Editor.Core.Services;

public sealed record MaterialInspectResult(
    string VirtualPath,
    string Source,
    bool IsJson,
    int? Version,
    string? DefaultGraphInstance,
    IReadOnlyList<string> ReferencedFxGraphs,
    IReadOnlyList<string> ReferencedTextures,
    IReadOnlyList<string> TopLevelKeys,
    JsonObject? Root,
    IReadOnlyList<EditorDiagnostic> Diagnostics);

public sealed record FxGraphNodeSummary(
    int Index,
    string Type,
    string? Stage,
    int ParameterCount);

public sealed record FxGraphLinkSummary(
    string SourceType,
    int SourceIndex,
    string? SourceVariable,
    string DestType,
    int DestIndex,
    string? DestVariable);

public sealed record FxGraphInspectResult(
    string VirtualPath,
    string Source,
    int Version,
    IReadOnlyList<string> ShaderGroup,
    int NodeCount,
    int LinkCount,
    IReadOnlyList<FxGraphNodeSummary> Nodes,
    IReadOnlyList<FxGraphLinkSummary> Links,
    IReadOnlyList<string> CustomParameterKeys,
    IReadOnlyList<string> ReferencedMaterials,
    IReadOnlyList<string> ReferencedTextures,
    IReadOnlyList<string> UsedNodeTypes,
    IReadOnlyList<EditorDiagnostic> Diagnostics);

public sealed record FxGraphValidateResult(
    string VirtualPath,
    bool Valid,
    IReadOnlyList<string> ReferencedMaterials,
    IReadOnlyList<string> ReferencedTextures,
    IReadOnlyList<string> UsedNodeTypes,
    IReadOnlyList<EditorDiagnostic> Diagnostics);

public sealed record EnvInspectResult(
    string VirtualPath,
    string Source,
    IReadOnlyList<string> TopLevelKeys,
    JsonObject Root,
    IReadOnlyList<EditorDiagnostic> Diagnostics);

/// <summary>
/// Material (<c>.mat</c>), shader graph (<c>.fxgraph</c>), and environment (<c>.env</c>)
/// inspection, validation, and patching service backed by LECE <c>AssetPipeline</c>.
/// </summary>
public sealed class ShaderEnvService
{
    private static readonly JsonDocumentOptions LenientJson = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private readonly DocumentSession _session;

    public ShaderEnvService(DocumentSession session) => _session = session;

    public MaterialInspectResult InspectMaterial(string virtualPath)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        byte[] bytes = _session.Workspace.ReadBytes(canonical, out string source);
        IReadOnlyList<EditorDiagnostic> diags = ShaderAndModValidator.ValidateMat(bytes, canonical, _session.Workspace.Exists);

        string text = AssetTextEncoding.Decode(bytes).Trim();
        JsonObject? root = null;
        bool isJson = false;
        int? version = null;
        string? defaultGraph = null;
        var fxGraphs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var textures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var topKeys = new List<string>();

        if (text.StartsWith('{'))
        {
            try
            {
                if (JsonNode.Parse(text, nodeOptions: null, LenientJson) is JsonObject obj)
                {
                    isJson = true;
                    root = obj;
                    foreach (KeyValuePair<string, JsonNode?> kv in obj)
                    {
                        topKeys.Add(kv.Key);
                    }

                    if (obj["version"] is JsonValue vVal && vVal.TryGetValue(out int ver))
                    {
                        version = ver;
                    }

                    if (obj["graphinstances"] is JsonArray giArr
                        && giArr.Count > 0
                        && giArr[0] is JsonObject firstGi
                        && firstGi["parent"] is JsonValue giParent
                        && giParent.TryGetValue(out string? giParentStr)
                        && !string.IsNullOrWhiteSpace(giParentStr))
                    {
                        defaultGraph = giParentStr;
                    }
                    else if (obj["defaultgraphinstance"] is JsonObject dgi && dgi["parent"] is JsonValue pVal && pVal.TryGetValue(out string? pStr))
                    {
                        defaultGraph = pStr;
                    }
                    else if (obj["graph"] is JsonValue gVal && gVal.TryGetValue(out string? gStr))
                    {
                        defaultGraph = gStr;
                    }

                    CollectAssetReferences(obj, fxGraphs, textures);
                }
            }
            catch (JsonException)
            {
                // Diagnostic already recorded by ShaderAndModValidator.ValidateMat.
            }
        }

        return new MaterialInspectResult(
            canonical,
            source,
            isJson,
            version,
            defaultGraph,
            fxGraphs.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase).ToList(),
            textures.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase).ToList(),
            topKeys,
            root,
            diags);
    }

    public FxGraphInspectResult InspectFxGraph(string virtualPath)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        byte[] bytes = _session.Workspace.ReadBytes(canonical, out string source);
        FxGraphDocument doc = FxGraphParser.Parse(bytes, requireStrictEncoding: false);
        FxGraphValidationResult val = FxGraphParser.Validate(bytes, new FxGraphValidationOptions(RequireStrictEncoding: false));
        IReadOnlyList<EditorDiagnostic> diags = ConvertFxGraphDiagnostics(val, canonical);

        var nodes = doc.Nodes
            .Select(static n => new FxGraphNodeSummary(n.Index, n.Type, n.Stage, n.Parameters?.Count ?? 0))
            .ToList();
        var links = doc.Links
            .Select(static l => new FxGraphLinkSummary(l.Src.Type, l.Src.Index, l.Src.Variable, l.Dst.Type, l.Dst.Index, l.Dst.Variable))
            .ToList();
        var customKeys = doc.CustomParameters is null
            ? Array.Empty<string>()
            : doc.CustomParameters.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase).ToArray();

        return new FxGraphInspectResult(
            canonical,
            source,
            doc.Version,
            doc.ShaderGroup,
            doc.Nodes.Count,
            doc.Links.Count,
            nodes,
            links,
            customKeys,
            val.ReferencedMaterials,
            val.ReferencedTextures,
            val.UsedNodeTypes,
            diags);
    }

    public FxGraphValidateResult ValidateFxGraph(string virtualPath, bool requireStrictEncoding = false)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        byte[] bytes = _session.Workspace.ReadBytes(canonical, out _);
        FxGraphValidationResult val = FxGraphParser.Validate(
            bytes,
            new FxGraphValidationOptions(RequireStrictEncoding: requireStrictEncoding));
        IReadOnlyList<EditorDiagnostic> diags = ConvertFxGraphDiagnostics(val, canonical);

        return new FxGraphValidateResult(
            canonical,
            val.IsValid,
            val.ReferencedMaterials,
            val.ReferencedTextures,
            val.UsedNodeTypes,
            diags);
    }

    public EnvInspectResult InspectEnv(string virtualPath)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        byte[] bytes = _session.Workspace.ReadBytes(canonical, out string source);
        EnvFileDocument doc = EnvFileCodec.Instance.Parse(bytes, canonical);
        IReadOnlyList<EditorDiagnostic> diags = EnvFileCodec.Instance
            .Validate(doc, canonical)
            .Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical))
            .ToList();

        var topKeys = doc.Root.Select(static kv => kv.Key).ToList();
        return new EnvInspectResult(canonical, source, topKeys, doc.Root, diags);
    }

    public AssetOperationResult<EnvInspectResult> PatchEnv(
        string virtualPath,
        string jsonPath,
        JsonElement? value = null,
        string? stringValue = null,
        bool remove = false,
        bool dryRun = false)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        if (string.IsNullOrWhiteSpace(jsonPath))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "'jsonPath' is required for env_patch.");
        }

        byte[] beforeBytes = _session.Workspace.ReadBytes(canonical, out _);
        EnvFileDocument doc = EnvFileCodec.Instance.Parse(beforeBytes, canonical);
        string beforeText = EnvFileCodec.Format(doc);

        string[] segments = jsonPath.Trim().TrimStart('$').TrimStart('.').Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "Empty JSON path.");
        }

        JsonObject cursor = doc.Root;
        for (int i = 0; i < segments.Length - 1; i++)
        {
            if (cursor[segments[i]] is not JsonObject next)
            {
                if (remove)
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"JSON path '{jsonPath}' not found in '{canonical}'.");
                }

                next = new JsonObject();
                cursor[segments[i]] = next;
            }

            cursor = next;
        }

        string leaf = segments[^1];
        if (remove)
        {
            if (!cursor.Remove(leaf))
            {
                throw new EditorException(EditorErrorCodes.NotFound, $"JSON key '{jsonPath}' not found in '{canonical}'.");
            }
        }
        else
        {
            cursor[leaf] = value.HasValue
                ? JsonNode.Parse(value.Value.GetRawText())
                : JsonValue.Create(stringValue);
        }

        IReadOnlyList<EditorDiagnostic> diags = EnvFileCodec.Instance
            .Validate(doc, canonical)
            .Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical))
            .ToList();

        string afterText = EnvFileCodec.Format(doc);
        SemanticDiff diff = SemanticDiffEngine.ComputeTextDiff(canonical, beforeText, afterText);
        byte[] newBytes = EnvFileCodec.Instance.Write(doc);

        var inspected = new EnvInspectResult(canonical, "workspace", doc.Root.Select(static kv => kv.Key).ToList(), doc.Root, diags);
        string actionName = remove ? "env_patch:remove" : "env_patch:set";
        return _session.CommitSingleFile(canonical, newBytes, actionName, diff, diags, inspected, dryRun);
    }

    public AssetOperationResult<MaterialInspectResult> EditMaterial(
        string virtualPath,
        string action,
        string? jsonPath = null,
        JsonElement? value = null,
        string? stringValue = null,
        bool dryRun = false)
    {
        string canonical = _session.Workspace.NormalizeVirtualPath(virtualPath);
        byte[] beforeBytes = _session.Workspace.ReadBytes(canonical, out _);
        string beforeText = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(beforeBytes));

        JsonObject root;
        try
        {
            if (JsonNode.Parse(beforeText.Trim(), nodeOptions: null, LenientJson) is not JsonObject parsedObj)
            {
                throw new EditorException(EditorErrorCodes.ValidationFailed, $"Material '{canonical}' root is not a JSON object.");
            }

            root = parsedObj;
        }
        catch (JsonException ex)
        {
            throw new EditorException(EditorErrorCodes.ValidationFailed, $"Material '{canonical}' is not valid JSON: {ex.Message}", inner: ex);
        }

        string normAction = (action ?? string.Empty).Trim().ToLowerInvariant();
        string effectivePath;
        JsonObject cursor;
        string leaf;
        if (normAction == "set_graph")
        {
            if (root["graphinstances"] is JsonArray giArr && giArr.Count > 0 && giArr[0] is JsonObject firstGi)
            {
                cursor = firstGi;
                leaf = "parent";
                effectivePath = "graphinstances[0].parent";
            }
            else
            {
                if (root["defaultgraphinstance"] is not JsonObject dgiObj)
                {
                    dgiObj = new JsonObject();
                    root["defaultgraphinstance"] = dgiObj;
                }

                cursor = dgiObj;
                leaf = "parent";
                effectivePath = "defaultgraphinstance.parent";
            }
        }
        else
        {
            effectivePath = jsonPath ?? throw new EditorException(EditorErrorCodes.InvalidArgument, "'jsonPath' is required for mat_edit.");
            string[] segments = effectivePath.Trim().TrimStart('$').TrimStart('.').Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, "Empty JSON path.");
            }

            cursor = root;
            for (int i = 0; i < segments.Length - 1; i++)
            {
                if (cursor[segments[i]] is not JsonObject next)
                {
                    if (normAction == "remove_property")
                    {
                        throw new EditorException(EditorErrorCodes.NotFound, $"JSON path '{effectivePath}' not found in '{canonical}'.");
                    }

                    next = new JsonObject();
                    cursor[segments[i]] = next;
                }

                cursor = next;
            }

            leaf = segments[^1];
        }
        switch (normAction)
        {
            case "set_property":
            case "set_graph":
                if (!value.HasValue && stringValue is null)
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, $"'value' or 'stringValue' is required for mat_edit '{normAction}'.");
                }

                if (normAction == "set_graph" && !value.HasValue && string.IsNullOrWhiteSpace(stringValue))
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "'value' or non-empty 'stringValue' is required for mat_edit 'set_graph'.");
                }

                if (normAction == "set_graph" && value.HasValue && (value.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.Value.GetString())))
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "'value' for mat_edit 'set_graph' must be a non-empty string.");
                }

                cursor[leaf] = value.HasValue
                    ? JsonNode.Parse(value.Value.GetRawText())
                    : JsonValue.Create(stringValue);
                break;

            case "remove_property":
                if (!cursor.Remove(leaf))
                {
                    throw new EditorException(EditorErrorCodes.NotFound, $"JSON key '{effectivePath}' not found in '{canonical}'.");
                }
                break;

            default:
                throw new EditorException(
                    EditorErrorCodes.InvalidArgument,
                    $"Unsupported mat_edit action '{action}'. Expected: set_property, remove_property, set_graph.");
        }

        string afterText = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        byte[] newBytes = AssetTextEncoding.EncodeForPath(canonical, afterText);
        IReadOnlyList<EditorDiagnostic> diags = ShaderAndModValidator.ValidateMat(newBytes, canonical, _session.Workspace.Exists);
        SemanticDiff diff = SemanticDiffEngine.ComputeTextDiff(canonical, beforeText, afterText);

        var fxGraphs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var textures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectAssetReferences(root, fxGraphs, textures);
        int? version = root["version"] is JsonValue vVal && vVal.TryGetValue(out int ver) ? ver : null;
        string? defaultGraph = root["graphinstances"] is JsonArray giOut
            && giOut.Count > 0
            && giOut[0] is JsonObject firstGiOut
            && firstGiOut["parent"] is JsonValue giPVal
            && giPVal.TryGetValue(out string? giPStr)
            && !string.IsNullOrWhiteSpace(giPStr)
            ? giPStr
            : root["defaultgraphinstance"] is JsonObject dgi && dgi["parent"] is JsonValue pVal && pVal.TryGetValue(out string? pStr)
                ? pStr
                : root["graph"] is JsonValue gVal && gVal.TryGetValue(out string? gStr)
                    ? gStr
                    : null;

        var inspected = new MaterialInspectResult(
            canonical,
            "workspace",
            IsJson: true,
            version,
            defaultGraph,
            fxGraphs.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase).ToList(),
            textures.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase).ToList(),
            root.Select(static kv => kv.Key).ToList(),
            root,
            diags);

        return _session.CommitSingleFile(canonical, newBytes, $"mat_edit:{normAction}", diff, diags, inspected, dryRun);
    }

    private static IReadOnlyList<EditorDiagnostic> ConvertFxGraphDiagnostics(FxGraphValidationResult val, string canonical)
    {
        var diags = new List<EditorDiagnostic>(val.Errors.Count + val.Warnings.Count);
        foreach (string err in val.Errors)
        {
            diags.Add(new EditorDiagnostic("FXG001", "error", canonical, "fxgraph", err));
        }

        foreach (string warn in val.Warnings)
        {
            diags.Add(new EditorDiagnostic("FXG002", "warning", canonical, "fxgraph", warn));
        }

        return diags;
    }

    private static void CollectAssetReferences(JsonNode? node, HashSet<string> fxGraphs, HashSet<string> textures)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (KeyValuePair<string, JsonNode?> kv in obj)
                {
                    CollectAssetReferences(kv.Value, fxGraphs, textures);
                }
                break;

            case JsonArray arr:
                foreach (JsonNode? item in arr)
                {
                    CollectAssetReferences(item, fxGraphs, textures);
                }
                break;

            case JsonValue val when val.TryGetValue(out string? str) && !string.IsNullOrWhiteSpace(str):
                if (str.EndsWith(".fxgraph", StringComparison.OrdinalIgnoreCase))
                {
                    fxGraphs.Add(str);
                }
                else if (str.EndsWith(".dds", StringComparison.OrdinalIgnoreCase)
                         || str.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    textures.Add(str);
                }
                break;
        }
    }
}
