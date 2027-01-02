using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Transactions;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.Mcp;

public sealed record McpServerOptions(
    string Workspace,
    string? Bundles = null,
    bool AllowWrites = false);

/// <summary>
/// Spec-compliant Offline MCP Server over stdio JSON-RPC 2.0 (<c>initialize</c>, <c>ping</c>,
/// <c>tools/list</c>, <c>tools/call</c>, <c>resources/list</c>, <c>resources/read</c>).
/// </summary>
public sealed class McpServer
{
    public const string ProtocolVersion = "2024-11-05";
    public const string ServerName = "le-editor-mcp";
    public const string ServerVersion = "0.1.0";
    public const int MaxLineLengthChars = 16 * 1024 * 1024;

    private static readonly JsonDocumentOptions StrictParseOptions = new()
    {
        AllowDuplicateProperties = false,
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private readonly IAssetService _assets;
    private readonly string? _defaultServerDbPath;

    public McpServer(IAssetService assets, string? defaultServerDbPath = null)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _defaultServerDbPath = string.IsNullOrWhiteSpace(defaultServerDbPath) ? null : defaultServerDbPath;
    }

    private string? ResolveServerDbPath(JsonObject args)
        => GetString(args, "serverDbPath") ?? _defaultServerDbPath;

    private string RequireServerDbPath(JsonObject args)
        => ResolveServerDbPath(args)
           ?? throw new EditorException(EditorErrorCodes.InvalidArgument, "Missing required argument 'serverDbPath' (or launch with --server-db).");

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            (string? line, bool tooLong) = await ReadBoundedLineAsync(input, MaxLineLengthChars, cancellationToken).ConfigureAwait(false);
            if (tooLong)
            {
                string err = BuildErrorResponse(null, -32600, $"Invalid Request: line exceeds maximum length of {MaxLineLengthChars} characters.");
                await output.WriteLineAsync(err.AsMemory(), cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            string? response = HandleLine(line);
            if (response is not null)
            {
                await output.WriteLineAsync(response.AsMemory(), cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public string? HandleLine(string jsonLine)
    {
        if (jsonLine.Length > MaxLineLengthChars)
        {
            return BuildErrorResponse(null, -32600, $"Invalid Request: line exceeds maximum length of {MaxLineLengthChars} characters.");
        }

        JsonNode? rootNode;
        try
        {
            rootNode = JsonNode.Parse(jsonLine, nodeOptions: null, documentOptions: StrictParseOptions);
        }
        catch (JsonException ex)
        {
            return BuildErrorResponse(null, -32700, $"Parse error: {ex.Message}");
        }
        catch (ArgumentException ex)
        {
            return BuildErrorResponse(null, -32600, $"Invalid Request: {ex.Message}");
        }

        if (rootNode is not JsonObject req)
        {
            return BuildErrorResponse(null, -32600, "Invalid Request: expected JSON object.");
        }

        JsonNode? id = null;
        try
        {
            if (req.TryGetPropertyValue("id", out JsonNode? idNode) && idNode is not null)
            {
                id = idNode.DeepClone();
            }

            if (!req.TryGetPropertyValue("method", out JsonNode? methodNode)
                || methodNode is not JsonValue methodVal
                || !methodVal.TryGetValue(out string? method)
                || string.IsNullOrWhiteSpace(method))
            {
                return BuildErrorResponse(id, -32600, "Invalid Request: 'method' must be a non-empty string.");
            }

            // JSON-RPC notifications (no id) require no response.
            if (id is null && method.StartsWith("notifications/", StringComparison.Ordinal))
            {
                return null;
            }

            JsonObject? @params = null;
            if (req.TryGetPropertyValue("params", out JsonNode? paramsNode) && paramsNode is not null)
            {
                if (paramsNode is not JsonObject paramsObj)
                {
                    return id is null ? null : BuildErrorResponse(id, -32602, "Invalid params: expected JSON object.");
                }

                @params = paramsObj;
            }

            JsonNode result = method switch
            {
                "initialize" => HandleInitialize(),
                "ping" => new JsonObject(),
                "tools/list" => HandleToolsList(),
                "tools/call" => HandleToolsCall(@params),
                "resources/list" => HandleResourcesList(),
                "resources/read" => HandleResourcesRead(@params),
                _ => throw new JsonRpcMethodNotFoundException(method),
            };

            if (id is null)
            {
                return null;
            }

            var response = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["result"] = result,
            };
            return response.ToJsonString(JsonOptions);
        }
        catch (JsonRpcMethodNotFoundException ex)
        {
            return id is null ? null : BuildErrorResponse(id, -32601, $"Method not found: '{ex.Method}'.");
        }
        catch (EditorException ex)
        {
            return id is null ? null : BuildErrorResponse(id, -32602, $"{ex.ErrorCode}: {ex.Message}");
        }
        catch (Exception ex)
        {
            return id is null ? null : BuildErrorResponse(id, -32603, $"Internal error: {ex.Message}");
        }
    }

    internal static async Task<(string? Line, bool TooLong)> ReadBoundedLineAsync(TextReader reader, int maxChars, CancellationToken ct)
    {
        var sb = new StringBuilder();
        char[] single = new char[1];
        bool sawAny = false;

        while (true)
        {
            int n = await reader.ReadAsync(single.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n == 0)
            {
                return sawAny ? (sb.ToString(), false) : (null, false);
            }

            sawAny = true;
            char ch = single[0];
            if (ch == '\n')
            {
                if (sb.Length > 0 && sb[^1] == '\r')
                {
                    sb.Length--;
                }

                return (sb.ToString(), false);
            }

            if (sb.Length < maxChars)
            {
                sb.Append(ch);
            }
            else
            {
                // Drain remaining characters until newline or EOF.
                while (true)
                {
                    int drain = await reader.ReadAsync(single.AsMemory(0, 1), ct).ConfigureAwait(false);
                    if (drain == 0 || single[0] == '\n')
                    {
                        break;
                    }
                }

                return (null, true);
            }
        }
    }

    private static JsonObject HandleInitialize() => new()
    {
        ["protocolVersion"] = ProtocolVersion,
        ["capabilities"] = new JsonObject
        {
            ["tools"] = new JsonObject { ["listChanged"] = false },
            ["resources"] = new JsonObject { ["subscribe"] = false, ["listChanged"] = false },
        },
        ["serverInfo"] = new JsonObject
        {
            ["name"] = ServerName,
            ["version"] = ServerVersion,
        },
    };

    private static JsonObject HandleToolsList()
    {
        var arr = new JsonArray();
        foreach (McpToolDefinition tool in McpToolCatalog.All)
        {
            arr.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["inputSchema"] = tool.InputSchema.DeepClone(),
                ["annotations"] = new JsonObject
                {
                    ["readOnlyHint"] = tool.ReadOnlyHint,
                    ["destructiveHint"] = tool.DestructiveHint,
                },
            });
        }

        return new JsonObject { ["tools"] = arr };
    }

    private JsonObject HandleResourcesList() => new()
    {
        ["resources"] = new JsonArray
        {
            new JsonObject
            {
                ["uri"] = "le://workspace/status",
                ["name"] = "Workspace Status",
                ["description"] = "Current workspace root, bundles archive status, write mode, and transaction counts.",
                ["mimeType"] = "application/json",
            },
            new JsonObject
            {
                ["uri"] = "le://transactions/history",
                ["name"] = "Transaction History",
                ["description"] = "Undo/redo transaction log for the active editor session.",
                ["mimeType"] = "application/json",
            },
        },
    };

    private JsonObject HandleResourcesRead(JsonObject? @params)
    {
        string uri = @params is not null ? RequireString(@params, "uri")
            : throw new EditorException(EditorErrorCodes.InvalidArgument, "Missing required 'uri'.");

        string text;
        if (uri == "le://workspace/status")
        {
            text = JsonSerializer.Serialize(new
            {
                workspaceRoot = _assets.Workspace.WorkspaceRoot,
                bundlesRoot = _assets.Workspace.BundlesRoot,
                hasStockArchive = _assets.Workspace.HasStockArchive,
                allowWrites = _assets.Workspace.AllowWrites,
                undoCount = _assets.Session.Transactions.UndoCount,
                redoCount = _assets.Session.Transactions.RedoCount,
            }, JsonOptions);
        }
        else if (uri == "le://transactions/history")
        {
            text = JsonSerializer.Serialize(new
            {
                undoCount = _assets.Session.Transactions.UndoCount,
                redoCount = _assets.Session.Transactions.RedoCount,
                history = _assets.Session.Transactions.GetHistory(),
            }, JsonOptions);
        }
        else if (uri.StartsWith("le://asset/", StringComparison.OrdinalIgnoreCase))
        {
            string virtualPath = uri["le://asset/".Length..];
            AssetReadResult read = _assets.ReadAsset(virtualPath);
            text = JsonSerializer.Serialize(read, JsonOptions);
        }
        else
        {
            throw new EditorException(EditorErrorCodes.NotFound, $"Unknown resource URI: '{uri}'.");
        }

        return new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["uri"] = uri,
                    ["mimeType"] = "application/json",
                    ["text"] = text,
                },
            },
        };
    }

    private JsonObject HandleToolsCall(JsonObject? @params)
    {
        string name = @params is not null ? RequireString(@params, "name")
            : throw new EditorException(EditorErrorCodes.InvalidArgument, "Missing tool 'name'.");
        JsonObject args = new();
        if (@params.TryGetPropertyValue("arguments", out JsonNode? argsNode) && argsNode is not null)
        {
            if (argsNode is not JsonObject argsObj)
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, "Tool 'arguments' must be a JSON object.");
            }

            args = argsObj;
        }

        try
        {
            object payload = DispatchTool(name, args);
            bool isError = payload is IAssetOperationResult op && !op.Ok;

            string json = SerializeToolPayload(name, args, payload, isError);
            return BuildToolResult(json, isError);
        }
        catch (EditorException ex)
        {
            var errPayload = AssetOperationResult<object>.Failure(ex.ErrorCode, ex.Message, ex.Diagnostics);
            return BuildToolResult(JsonSerializer.Serialize(errPayload, JsonOptions), isError: true);
        }
        catch (Exception ex)
        {
            var errPayload = AssetOperationResult<object>.Failure(EditorErrorCodes.InternalError, ex.Message);
            return BuildToolResult(JsonSerializer.Serialize(errPayload, JsonOptions), isError: true);
        }
    }

    private object DispatchWorkspaceSearch(JsonObject args)
    {
        string query = RequireString(args, "query");
        string? prefix = GetString(args, "prefix");
        string? extension = GetString(args, "extension");
        int limit = GetInt(args, "limit") ?? 100;
        bool searchContent = GetBool(args, "searchContent") ?? false;
        bool useRegex = GetBool(args, "useRegex") ?? false;
        bool caseSensitive = GetBool(args, "caseSensitive") ?? false;
        bool includeStock = GetBool(args, "includeStock") ?? false;

        if (!searchContent && !useRegex)
        {
            return AssetOperationResult<object>.Success(
                _assets.Workspace.Search(query, prefix, extension, limit, searchContent: false));
        }

        string[]? extensions = string.IsNullOrWhiteSpace(extension) ? null : [extension];
        WorkspaceSearchReport report = _assets.Search.Search(
            query,
            useRegex: useRegex,
            caseSensitive: caseSensitive,
            includeStock: includeStock,
            extensions: extensions,
            limit: limit);

        IEnumerable<WorkspaceTextSearchHit> filtered = report.Hits;
        if (!string.IsNullOrWhiteSpace(prefix))
        {
            string normalizedPrefix = prefix.Replace('\\', '/').TrimStart('/');
            filtered = filtered.Where(h => h.VirtualPath.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase));
        }

        var hits = filtered
            .Select(h => new WorkspaceSearchHit(h.VirtualPath, h.Source, "content", h.LineNumber, h.LineText))
            .ToList();
        return AssetOperationResult<object>.Success(hits);
    }

    private object DispatchTool(string name, JsonObject args)
    {
        return name switch
        {
            "workspace_list" => AssetOperationResult<object>.Success(_assets.Workspace.ListFiles(
                GetString(args, "prefix"),
                GetString(args, "extension"),
                GetInt(args, "limit") ?? 200,
                GetBool(args, "includeStock") ?? true)),

            "workspace_search" => DispatchWorkspaceSearch(args),

            "asset_read" => AssetOperationResult<AssetReadResult>.Success(_assets.ReadAsset(RequireString(args, "path"))),

            "asset_validate" => AssetOperationResult<AssetValidateResult>.Success(_assets.ValidateAsset(RequireString(args, "path"))),

            "asset_diff" => AssetOperationResult<SemanticDiff>.Success(_assets.DiffAsset(
                RequireString(args, "path"),
                GetString(args, "proposedText"))),

            "asset_patch" => _assets.PatchAsset(
                RequireString(args, "path"),
                new AssetPatchRequest(
                    Text: GetString(args, "text"),
                    Base64: GetString(args, "base64"),
                    Find: GetString(args, "find"),
                    Replace: GetString(args, "replace")),
                dryRun: GetBool(args, "dryRun") ?? false),

            "asset_undo" => _assets.Undo(),

            "asset_redo" => _assets.Redo(),

            "psg_inspect" => AssetOperationResult<PsgInspectResult>.Success(_assets.Psg.Inspect(
                RequireString(args, "path"),
                GetUInt(args, "nodeId"),
                GetInt(args, "groupIndex"),
                GetInt(args, "limit") ?? 100)),

            "psg_edit" => _assets.Psg.Edit(
                RequireString(args, "path"),
                new PsgEditRequest(
                    Action: RequireString(args, "action"),
                    NodeId: GetUInt(args, "nodeId"),
                    TargetNodeId: GetUInt(args, "targetNodeId"),
                    GroupIndex: GetInt(args, "groupIndex"),
                    X: GetFloat(args, "x"),
                    Y: GetFloat(args, "y"),
                    Orbit: GetUInt(args, "orbit"),
                    OrbitIndex: GetUInt(args, "orbitIndex")),
                dryRun: GetBool(args, "dryRun") ?? false),

            "obj_inspect" => AssetOperationResult<ObjInspectResult>.Success(_assets.Obj.Inspect(
                RequireString(args, "path"),
                GetBool(args, "resolveInheritance") ?? false)),

            "obj_edit" => _assets.Obj.Edit(
                RequireString(args, "path"),
                new ObjEditRequest(
                    Action: RequireString(args, "action"),
                    Section: GetString(args, "section"),
                    Key: GetString(args, "key"),
                    Value: GetString(args, "value"),
                    ScriptSource: GetString(args, "scriptSource"),
                    ParentPath: GetString(args, "parentPath")),
                dryRun: GetBool(args, "dryRun") ?? false),

            "ui_inspect" => AssetOperationResult<UiInspectResult>.Success(_assets.Ui.Inspect(RequireString(args, "path"))),

            "ui_edit" => _assets.Ui.Edit(
                RequireString(args, "path"),
                new UiEditRequest(
                    Action: RequireString(args, "action"),
                    ControlId: GetString(args, "controlId"),
                    ControlType: GetString(args, "controlType"),
                    ParentControlId: GetString(args, "parentControlId"),
                    Key: GetString(args, "key"),
                    Value: GetString(args, "value"),
                    ConstName: GetString(args, "constName"),
                    Force: GetBool(args, "force") ?? false),
                dryRun: GetBool(args, "dryRun") ?? false),

            "terrain_inspect" => AssetOperationResult<TerrainInspectResult>.Success(_assets.Terrain.Inspect(RequireString(args, "path"))),

            "terrain_edit" => _assets.Terrain.Edit(
                RequireString(args, "path"),
                new TerrainEditRequest(
                    Action: RequireString(args, "action"),
                    Key: GetString(args, "key"),
                    JsonPath: GetString(args, "jsonPath"),
                    Value: GetJsonElement(args, "value"),
                    StringValue: GetString(args, "stringValue"),
                    NodeIndex: GetInt(args, "nodeIndex"),
                    TargetNodeIndex: GetInt(args, "targetNodeIndex"),
                    X: GetInt(args, "x"),
                    Y: GetInt(args, "y"),
                    Tag: GetString(args, "tag"),
                    Row: GetInt(args, "row"),
                    Col: GetInt(args, "col"),
                    CellKind: GetString(args, "cellKind"),
                    TagIndex: GetInt(args, "tagIndex"),
                    LineIndex: GetInt(args, "lineIndex")),
                dryRun: GetBool(args, "dryRun") ?? false),

            "sqlite_schema" => AssetOperationResult<SqliteSchemaResult>.Success(_assets.Data.GetSqliteSchema(RequireString(args, "path"))),

            "sqlite_query" => AssetOperationResult<SqliteQueryResult>.Success(_assets.Data.QuerySqlite(
                RequireString(args, "path"),
                RequireString(args, "sql"),
                GetInt(args, "limit") ?? 200)),

            "dat_inspect" => AssetOperationResult<DatInspectResult>.Success(_assets.Data.InspectDat(
                RequireString(args, "path"),
                GetString(args, "tableName"),
                GetInt(args, "offset") ?? 0,
                GetInt(args, "limit") ?? 50,
                GetString(args, "filter"))),

            "obj_resolve_inheritance" => AssetOperationResult<ObjInheritanceChainResult>.Success(
                _assets.Obj.ResolveInheritanceChain(RequireString(args, "path"))),

            "geal_inspect" => AssetOperationResult<GealInspectResult>.Success(
                _assets.Obj.InspectGeal(GetString(args, "path"), GetString(args, "scriptSource"))),

            "geal_validate" => AssetOperationResult<GealValidateResult>.Success(
                _assets.Obj.ValidateGeal(GetString(args, "path"), GetString(args, "scriptSource"))),

            "psg_validate" => AssetOperationResult<PsgValidateResult>.Success(
                _assets.Psg.Validate(RequireString(args, "path"))),

            "psg_add_node" => _assets.Psg.AddNode(
                RequireString(args, "path"),
                RequireUInt(args, "nodeId"),
                RequireInt(args, "groupIndex"),
                GetUInt(args, "orbit") ?? 0u,
                GetUInt(args, "orbitIndex") ?? 0u,
                dryRun: GetBool(args, "dryRun") ?? false),

            "psg_connect_nodes" => _assets.Psg.ConnectNodes(
                RequireString(args, "path"),
                RequireUInt(args, "fromNodeId"),
                RequireUInt(args, "toNodeId"),
                bidirectional: GetBool(args, "bidirectional") ?? false,
                dryRun: GetBool(args, "dryRun") ?? false),

            "mat_inspect" => AssetOperationResult<MaterialInspectResult>.Success(
                _assets.ShaderEnv.InspectMaterial(RequireString(args, "path"))),

            "fxgraph_inspect" => AssetOperationResult<FxGraphInspectResult>.Success(
                _assets.ShaderEnv.InspectFxGraph(RequireString(args, "path"))),

            "env_inspect" => AssetOperationResult<EnvInspectResult>.Success(
                _assets.ShaderEnv.InspectEnv(RequireString(args, "path"))),

            "env_patch" => _assets.ShaderEnv.PatchEnv(
                RequireString(args, "path"),
                RequireString(args, "jsonPath"),
                value: GetJsonElement(args, "value"),
                stringValue: GetString(args, "stringValue"),
                remove: GetBool(args, "remove") ?? false,
                dryRun: GetBool(args, "dryRun") ?? false),

            "workspace_diff" => AssetOperationResult<LocalExile.Editor.Core.Transactions.WorkspaceDiffResult>.Success(
                _assets.TransactionLog.GetWorkspaceDiff(GetString(args, "path"))),

            "workspace_undo" => _assets.Undo(),

            "workspace_redo" => _assets.Redo(),

            "external_tools_status" => HandleExternalToolsStatus(args),

            "graph_inspect" => AssetOperationResult<GraphDocumentResult>.Success(
                _assets.Graph.Inspect(RequireString(args, "path"))),

            "graph_edit" => _assets.Graph.Edit(
                RequireString(args, "path"),
                new GraphEditRequest(
                    Action: RequireString(args, "action"),
                    NodeId: GetString(args, "nodeId"),
                    TargetNodeId: GetString(args, "targetNodeId"),
                    NodeType: GetString(args, "nodeType"),
                    Label: GetString(args, "label"),
                    X: GetDouble(args, "x"),
                    Y: GetDouble(args, "y"),
                    PropertyKey: GetString(args, "propertyKey"),
                    PropertyValue: GetString(args, "propertyValue"),
                    GroupIndex: GetInt(args, "groupIndex"),
                    Orbit: GetUInt(args, "orbit"),
                    OrbitIndex: GetUInt(args, "orbitIndex"),
                    Stage: GetString(args, "stage"),
                    SourcePort: GetString(args, "sourcePort"),
                    TargetPort: GetString(args, "targetPort"),
                    Bidirectional: GetBool(args, "bidirectional")),
                dryRun: GetBool(args, "dryRun") ?? false),

            "mat_edit" => _assets.ShaderEnv.EditMaterial(
                RequireString(args, "path"),
                RequireString(args, "action"),
                jsonPath: GetString(args, "jsonPath"),
                value: GetJsonElement(args, "value"),
                stringValue: GetString(args, "stringValue"),
                dryRun: GetBool(args, "dryRun") ?? false),

            "sqlite_stage" => _assets.Data.StageSqlite(
                RequireString(args, "path"),
                RequireString(args, "sql"),
                dryRun: GetBool(args, "dryRun") ?? true),

            "workspace_status" => AssetOperationResult<LocalExile.Editor.Core.Transactions.WorkspaceTransactionStatus>.Success(
                _assets.TransactionLog.GetStatus()),

            "workspace_stage" => HandleWorkspaceStage(args),

            "workspace_commit" => HandleWorkspaceCommit(args),

            "workspace_discard" => HandleWorkspaceDiscard(),

            "dat_edit_cell" => _assets.Data.EditDatCell(
                RequireString(args, "path"),
                RequireInt(args, "rowIndex"),
                RequireString(args, "columnName"),
                GetString(args, "value"),
                GetString(args, "tableName"),
                dryRun: GetBool(args, "dryRun") ?? false),

            "passive_skill_edit" => HandlePassiveSkillEdit(args),

            "workspace_batch_edit" => HandleWorkspaceBatchEdit(args),

            "workspace_snapshot_create" => AssetOperationResult<WorkspaceSnapshotInfo>.Success(
                _assets.Snapshots.CreateSnapshot(RequireString(args, "name"), GetString(args, "description"))),

            "workspace_snapshot_list" => AssetOperationResult<IReadOnlyList<WorkspaceSnapshotInfo>>.Success(
                _assets.Snapshots.ListSnapshots()),

            "workspace_snapshot_restore" => AssetOperationResult<SnapshotRestoreResult>.Success(
                _assets.Snapshots.RestoreSnapshot(RequireString(args, "snapshotIdOrName"))),

            "workspace_snapshot_delete" => HandleSnapshotDelete(args),

            "workspace_reset_all" => HandleWorkspaceResetAll(args),

            "workspace_changes_summary" => AssetOperationResult<WorkspaceChangesReport>.Success(
                _assets.Snapshots.BuildChangesSummary()),

            "revisions_list" => AssetOperationResult<IReadOnlyList<RevisionEntry>>.Success(
                _assets.Revisions.ListRevisions(RequireString(args, "path"))),

            "revisions_restore" => HandleRevisionsRestore(args),

            "asset_reset_to_stock" => HandleAssetResetToStock(args),

            "mod_package" => HandleModPackage(args),

            "dat_patch_export" => HandleDatPatchExport(args),

            "mod_conflicts" => AssetOperationResult<ModConflictReport>.Success(
                _assets.ModConflicts.Analyze(GetString(args, "otherModFolder"))),

            "asset_find_usages" => AssetOperationResult<AssetUsageReport>.Success(
                _assets.ReferenceIndex.FindUsages(
                    RequireString(args, "query"),
                    includeStock: GetBool(args, "includeStock") ?? true,
                    maxResults: GetInt(args, "maxResults") ?? 200)),

            "workspace_preflight" => HandleWorkspacePreflight(args),

            "server_passive_sync" => HandleServerPassiveSync(args),

            "server_passive_restore" => HandleServerPassiveRestore(args),

            "workspace_reload_impact" => HandleWorkspaceReloadImpact(args),

            "stat_descriptions_search" => AssetOperationResult<IReadOnlyList<StatSearchResult>>.Success(
                _assets.StatDescriptions.SearchStats(
                    GetString(args, "query"),
                    _assets.Data.ListStatsCatalog(),
                    GetInt(args, "limit") ?? 50)),

            "stat_descriptions_format" => HandleStatDescriptionsFormat(args),

            "sandbox_recipe_run" => HandleSandboxRecipeRun(args),

            _ => throw new EditorException(EditorErrorCodes.NotFound, $"Unknown tool '{name}'."),
        };
    }

    private object HandleExternalToolsStatus(JsonObject args)
    {
        string? toolId = GetString(args, "toolId");
        if (!string.IsNullOrWhiteSpace(toolId))
        {
            var single = _assets.ExternalTools.Detect(toolId)
                ?? throw new EditorException(EditorErrorCodes.NotFound, $"Unknown external tool '{toolId}'.");
            return AssetOperationResult<LocalExile.Editor.Core.Tools.ExternalToolStatus>.Success(single);
        }

        return AssetOperationResult<LocalExile.Editor.Core.Tools.ExternalToolsReport>.Success(
            _assets.ExternalTools.DetectAll());
    }

    private object HandleWorkspaceStage(JsonObject args)
    {
        _assets.Workspace.EnsureWritesAllowed();
        string path = RequireString(args, "path");
        string? text = GetString(args, "text");
        string? base64 = GetString(args, "base64");
        string desc = GetString(args, "description") ?? "staged_edit";

        if (base64 is not null && text is not null)
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "workspace_stage accepts either 'text' or 'base64', not both.");
        }

        if (base64 is not null)
        {
            byte[] raw;
            try
            {
                raw = base64.Length == 0 ? Array.Empty<byte>() : Convert.FromBase64String(base64);
            }
            catch (FormatException ex)
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, $"Invalid base64 payload: {ex.Message}", inner: ex);
            }

            _assets.TransactionLog.StageEdit(path, raw, desc);
        }
        else if (text is not null)
        {
            _assets.TransactionLog.StageTextEdit(path, text, desc);
        }
        else
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "workspace_stage requires 'text' or 'base64'.");
        }

        return AssetOperationResult<LocalExile.Editor.Core.Transactions.WorkspaceTransactionStatus>.Success(
            _assets.TransactionLog.GetStatus());
    }

    private object HandleWorkspaceCommit(JsonObject args)
    {
        LocalExile.Editor.Core.Transactions.WorkspaceCommitResult committed =
            _assets.TransactionLog.CommitAll(GetString(args, "description"));
        return AssetOperationResult<LocalExile.Editor.Core.Transactions.WorkspaceCommitResult>.Success(
            committed,
            transactionId: committed.TransactionId,
            mutated: committed.CommittedPaths);
    }

    private object HandleWorkspaceDiscard()
    {
        _assets.Workspace.EnsureWritesAllowed();
        IReadOnlyList<string> discarded = _assets.TransactionLog.DiscardAll();
        return AssetOperationResult<object>.Success(new
        {
            discardedCount = discarded.Count,
            discardedPaths = discarded,
            status = _assets.TransactionLog.GetStatus(),
        });
    }

    private object HandlePassiveSkillEdit(JsonObject args)
    {
        uint graphId = RequireUInt(args, "passiveSkillGraphId");
        string name = RequireString(args, "name");
        JsonArray statsArray = RequireArray(args, "stats");
        var stats = new List<PassiveStatEditItem>(statsArray.Count);
        foreach (JsonNode? item in statsArray)
        {
            if (item is not JsonObject obj)
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, "Each entry in 'stats' must be a JSON object with 'statId' and 'value'.");
            }

            stats.Add(new PassiveStatEditItem(
                RequireString(obj, "statId"),
                RequireInt(obj, "value")));
        }

        var req = new PassiveSkillEffectUpdateRequest(graphId, name, stats);
        return _assets.Data.UpdatePassiveSkillEffect(req, dryRun: GetBool(args, "dryRun") ?? false);
    }

    private object HandleWorkspaceBatchEdit(JsonObject args)
    {
        JsonArray editsArray = RequireArray(args, "edits");
        if (editsArray.Count == 0)
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "'edits' must contain at least one file edit.");
        }

        string description = GetString(args, "description") ?? $"workspace_batch_edit:{editsArray.Count}";
        bool dryRun = GetBool(args, "dryRun") ?? false;

        if (!dryRun)
        {
            _assets.Workspace.EnsureWritesAllowed();
            if (_assets.TransactionLog.HasStagedChanges)
            {
                throw new EditorException(
                    EditorErrorCodes.Conflict,
                    "Cannot run workspace_batch_edit while uncommitted staged edits exist. Commit or discard staged edits first.");
            }
        }

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prepared = new List<(string Path, byte[] NewBytes, SemanticDiff? Diff, IReadOnlyList<EditorDiagnostic> Diagnostics)>(editsArray.Count);
        var combinedChanges = new List<SemanticDiffEntry>();
        var allDiagnostics = new List<EditorDiagnostic>();

        for (int i = 0; i < editsArray.Count; i++)
        {
            if (editsArray[i] is not JsonObject editObj)
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, $"Edit at index {i} must be a JSON object.");
            }

            string rawPath = RequireString(editObj, "path");
            string canonical = _assets.Workspace.NormalizeVirtualPath(rawPath);
            if (!seenPaths.Add(canonical))
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, $"Duplicate path in batch: '{canonical}'.");
            }

            var patchReq = new AssetPatchRequest(
                Text: GetString(editObj, "text"),
                Base64: GetString(editObj, "base64"),
                Find: GetString(editObj, "find"),
                Replace: GetString(editObj, "replace"));

            AssetOperationResult<AssetReadResult> preview = _assets.PatchAsset(canonical, patchReq, dryRun: true);
            if (!preview.Ok)
            {
                return AssetOperationResult<object>.Failure(
                    preview.ErrorCode ?? EditorErrorCodes.ValidationFailed,
                    $"Batch edit failed for '{canonical}': {preview.ErrorMessage}",
                    preview.Diagnostics,
                    dryRun: dryRun,
                    diff: preview.Diff);
            }

            byte[] newBytes = ResolveBatchEditBytes(canonical, patchReq);
            prepared.Add((canonical, newBytes, preview.Diff, preview.Diagnostics ?? []));
            if (preview.Diff is not null)
            {
                combinedChanges.AddRange(preview.Diff.Changes);
            }

            if (preview.Diagnostics is not null)
            {
                allDiagnostics.AddRange(preview.Diagnostics);
            }
        }

        List<string> paths = prepared.Select(static p => p.Path).ToList();
        var combinedDiff = new SemanticDiff(
            $"Batch edit ({prepared.Count} file(s)): {string.Join(", ", paths)}",
            combinedChanges);
        WorkspaceReloadImpactSummary reloadImpact = ReloadImpactClassifier.Summarize(paths);

        var filePlans = prepared.Select(static p => new
        {
            path = p.Path,
            sizeBytes = p.NewBytes.Length,
            diff = p.Diff,
            reloadImpact = ReloadImpactClassifier.Classify(p.Path),
        }).ToList();

        if (dryRun)
        {
            return AssetOperationResult<object>.Success(
                new
                {
                    dryRun = true,
                    fileCount = prepared.Count,
                    files = filePlans,
                    reloadImpact,
                },
                dryRun: true,
                mutated: paths,
                diff: combinedDiff,
                diagnostics: allDiagnostics);
        }

        WorkspaceCommitResult committed;
        try
        {
            foreach ((string path, byte[] newBytes, _, _) in prepared)
            {
                _assets.TransactionLog.StageEdit(path, newBytes, description);
            }

            committed = _assets.TransactionLog.CommitAll(description);
        }
        catch
        {
            _assets.TransactionLog.DiscardAll();
            throw;
        }

        return AssetOperationResult<object>.Success(
            new
            {
                dryRun = false,
                fileCount = prepared.Count,
                committed,
                files = filePlans,
                reloadImpact,
            },
            transactionId: committed.TransactionId,
            dryRun: false,
            mutated: committed.CommittedPaths,
            diff: combinedDiff,
            diagnostics: allDiagnostics);
    }

    private byte[] ResolveBatchEditBytes(string canonical, AssetPatchRequest request)
    {
        if (request.Base64 is not null)
        {
            return request.Base64.Length == 0 ? Array.Empty<byte>() : Convert.FromBase64String(request.Base64);
        }

        string newText;
        if (request.Text is not null)
        {
            newText = request.Text;
        }
        else if (request.Find is not null)
        {
            byte[] existingBytes = _assets.Workspace.ReadBytes(canonical, out _);
            string current = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(existingBytes));
            newText = current.Replace(request.Find, request.Replace ?? string.Empty, StringComparison.Ordinal);
        }
        else
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"Edit for '{canonical}' requires 'text', 'base64', or 'find'+'replace'.");
        }

        string ext = Path.GetExtension(canonical).ToLowerInvariant();
        if (ext is ".json" or ".txt" or ".cs" or ".sql" or ".md")
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(AssetTextEncoding.NormalizeToLf(newText));
        }

        return AssetTextEncoding.EncodeForPath(canonical, newText);
    }

    private object HandleSnapshotDelete(JsonObject args)
    {
        string target = RequireString(args, "snapshotIdOrName");
        bool deleted = _assets.Snapshots.DeleteSnapshot(target);
        if (!deleted)
        {
            return AssetOperationResult<object>.Failure(
                EditorErrorCodes.NotFound,
                $"Snapshot '{target}' not found.");
        }

        return AssetOperationResult<object>.Success(new
        {
            deleted = true,
            snapshotIdOrName = target,
        });
    }

    private object HandleWorkspaceResetAll(JsonObject args)
    {
        string? serverDbPath = ResolveServerDbPath(args);
        ServerPassiveSyncService? sync = !string.IsNullOrWhiteSpace(serverDbPath)
            ? new ServerPassiveSyncService(serverDbPath, _assets.Workspace.WorkspaceRoot)
            : null;
        ResetAllToStockResult result = _assets.Snapshots.ResetAllToStock(sync);
        return AssetOperationResult<ResetAllToStockResult>.Success(result);
    }

    private object HandleRevisionsRestore(JsonObject args)
    {
        string path = RequireString(args, "path");
        string revisionId = RequireString(args, "revisionId");
        RestoreRevisionResult res = _assets.Revisions.RestoreRevision(path, revisionId);
        return AssetOperationResult<object>.Success(
            new
            {
                virtualPath = res.VirtualPath,
                restoredRevisionId = res.RestoredRevisionId,
                preRestoreRevisionId = res.PreRestoreRevisionId,
                byteLength = res.RestoredBytes.Length,
                message = res.Message,
            },
            mutated: [res.VirtualPath]);
    }

    private object HandleAssetResetToStock(JsonObject args)
    {
        string path = RequireString(args, "path");
        bool allowDeleteWorkspaceOnly = GetBool(args, "allowDeleteWorkspaceOnly") ?? false;
        ResetToStockResult res = _assets.Revisions.ResetToStockDefault(path, allowDeleteWorkspaceOnly);
        return AssetOperationResult<object>.Success(
            new
            {
                virtualPath = res.VirtualPath,
                resetPerformed = res.ResetPerformed,
                hadWorkspaceOverride = res.HadWorkspaceOverride,
                stockExists = res.StockExists,
                preResetRevisionId = res.PreResetRevisionId,
                stockByteLength = res.StockBytes?.Length,
                message = res.Message,
            },
            mutated: res.ResetPerformed ? [res.VirtualPath] : []);
    }

    private object HandleModPackage(JsonObject args)
    {
        _assets.Workspace.EnsureWritesAllowed();
        var req = new ModPackageRequest(
            Id: RequireString(args, "id"),
            Name: GetString(args, "name") ?? string.Empty,
            Version: GetString(args, "version") ?? "1.0.0",
            Author: GetString(args, "author") ?? "Modder",
            Description: GetString(args, "description") ?? string.Empty,
            MinClientVersion: GetString(args, "minClientVersion") ?? "0.5.0",
            OutputDirectory: RequireString(args, "outputDirectory"),
            CreateZip: GetBool(args, "createZip") ?? false,
            ConvertDatToPatchJson: GetBool(args, "convertDatToPatchJson") ?? true,
            ServerDbPath: ResolveServerDbPath(args));

        ModPackageResult res = _assets.ModPackager.PackageMod(req);
        if (!res.Ok)
        {
            string code = res.BlockedByPreflight ? EditorErrorCodes.ValidationFailed : EditorErrorCodes.InvalidArgument;
            return new AssetOperationResult<ModPackageResult>(
                Ok: false,
                Data: res,
                ErrorCode: code,
                ErrorMessage: res.Summary);
        }

        return AssetOperationResult<ModPackageResult>.Success(res);
    }

    private object HandleDatPatchExport(JsonObject args)
    {
        string? path = GetString(args, "path");
        string modId = GetString(args, "modId") ?? "workspace-mod";
        if (!string.IsNullOrWhiteSpace(path))
        {
            return AssetOperationResult<DatPatchTableExportResult>.Success(
                _assets.DatPatchExport.ExportTablePatch(path, modId));
        }

        return AssetOperationResult<DatPatchBundleExportResult>.Success(
            _assets.DatPatchExport.ExportAllModifiedTables(modId));
    }

    private object HandleWorkspacePreflight(JsonObject args)
    {
        string? serverDbPath = ResolveServerDbPath(args);
        bool revertBroken = GetBool(args, "revertBroken") ?? false;
        PreflightReport report = _assets.Preflight.ValidateWorkspace(serverDbPath);

        if (!revertBroken)
        {
            return AssetOperationResult<PreflightReport>.Success(report);
        }

        _assets.Workspace.EnsureWritesAllowed();
        IReadOnlyList<string> reverted = _assets.Preflight.RevertBrokenOverrides(report.BrokenVirtualPaths, _assets.Revisions);
        PreflightReport afterReport = _assets.Preflight.ValidateWorkspace(serverDbPath);
        return AssetOperationResult<object>.Success(
            new
            {
                before = report,
                revertedPaths = reverted,
                after = afterReport,
            },
            mutated: reverted);
    }

    private object HandleServerPassiveSync(JsonObject args)
    {
        _assets.Workspace.EnsureWritesAllowed();
        string serverDbPath = RequireServerDbPath(args);
        string? mode = GetString(args, "mode")?.Trim().ToLowerInvariant();
        uint? graphId = GetUInt(args, "passiveSkillGraphId");
        string? psgPath = GetString(args, "psgPath");
        bool allowInsert = GetBool(args, "allowInsert") ?? false;

        if (string.IsNullOrWhiteSpace(mode))
        {
            if (graphId.HasValue && !string.IsNullOrWhiteSpace(psgPath))
            {
                mode = "both";
            }
            else if (graphId.HasValue)
            {
                mode = "passive";
            }
            else if (!string.IsNullOrWhiteSpace(psgPath))
            {
                mode = "graph";
            }
            else
            {
                throw new EditorException(
                    EditorErrorCodes.InvalidArgument,
                    "server_passive_sync requires 'passiveSkillGraphId', 'psgPath', or explicit 'mode' (passive|graph|both).");
            }
        }

        var sync = new ServerPassiveSyncService(serverDbPath, _assets.Workspace.WorkspaceRoot);
        ServerPassiveSyncResult? passiveResult = null;
        ServerPassiveGraphSyncResult? graphResult = null;

        if (mode is "passive" or "both")
        {
            if (!graphId.HasValue)
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'passiveSkillGraphId' is required for mode 'passive'/'both'.");
            }

            PassiveSkillEffectInfo? effect = _assets.Data.GetPassiveSkillEffect(graphId.Value);
            if (effect is null)
            {
                return AssetOperationResult<object>.Failure(
                    EditorErrorCodes.NotFound,
                    $"PassiveSkillGraphId {graphId.Value} not found in Data/PassiveSkills.datc64.");
            }

            passiveResult = sync.SyncPassiveSkillEffect(effect, allowInsert);
        }

        if (mode is "graph" or "both")
        {
            if (string.IsNullOrWhiteSpace(psgPath))
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'psgPath' is required for mode 'graph'/'both'.");
            }

            string canonical = _assets.Workspace.NormalizeVirtualPath(psgPath);
            byte[] psgBytes = _assets.Workspace.ReadBytes(canonical, out _);
            PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(psgBytes, canonical);
            graphResult = sync.SyncGraphToServerDb(canonical, doc, psgBytes, id => _assets.Data.GetPassiveSkillEffect(id));
        }

        if (mode is not ("passive" or "graph" or "both"))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"Invalid server_passive_sync mode '{mode}'. Expected: passive, graph, or both.");
        }

        bool ok = (passiveResult is null || passiveResult.Synced) && (graphResult is null || graphResult.Synced);
        if (!ok)
        {
            string err = passiveResult is { Synced: false } ? passiveResult.Message
                : graphResult is { Synced: false } ? graphResult.Message
                : "Server passive sync failed.";
            return new AssetOperationResult<object>(
                Ok: false,
                Data: new { mode, serverDbPath, passiveResult, graphResult },
                ErrorCode: EditorErrorCodes.ValidationFailed,
                ErrorMessage: err);
        }

        return AssetOperationResult<object>.Success(
            new { mode, serverDbPath, passiveResult, graphResult },
            mutated: ["data/client.db"]);
    }

    private object HandleServerPassiveRestore(JsonObject args)
    {
        _assets.Workspace.EnsureWritesAllowed();
        string serverDbPath = RequireServerDbPath(args);
        string scope = (GetString(args, "scope") ?? "all").Trim().ToLowerInvariant();
        string? psgPath = GetString(args, "psgPath");

        var sync = new ServerPassiveSyncService(serverDbPath, _assets.Workspace.WorkspaceRoot);
        ServerPassiveResetResult? rowsResult = null;
        ServerPassiveResetResult? graphsResult = null;

        switch (scope)
        {
            case "rows":
                rowsResult = sync.RestoreStockRows();
                break;
            case "graphs":
                graphsResult = sync.RestoreStockGraphs();
                break;
            case "graph":
                if (string.IsNullOrWhiteSpace(psgPath))
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'psgPath' is required when scope is 'graph'.");
                }

                graphsResult = sync.RestoreStockGraph(psgPath);
                break;
            case "all":
                rowsResult = sync.RestoreStockRows();
                graphsResult = sync.RestoreStockGraphs();
                break;
            default:
                throw new EditorException(EditorErrorCodes.InvalidArgument, $"Invalid server_passive_restore scope '{scope}'. Expected: all, rows, graphs, or graph.");
        }

        return AssetOperationResult<object>.Success(
            new { scope, serverDbPath, rowsResult, graphsResult },
            mutated: ["data/client.db"]);
    }

    private object HandleWorkspaceReloadImpact(JsonObject args)
    {
        List<string> paths;
        if (args.TryGetPropertyValue("paths", out JsonNode? pathsNode) && pathsNode is not null)
        {
            if (pathsNode is not JsonArray arr)
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'paths' must be an array of strings.");
            }

            paths = new List<string>(arr.Count);
            foreach (JsonNode? n in arr)
            {
                if (n is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
                {
                    paths.Add(s);
                }
            }
        }
        else
        {
            paths = _assets.Workspace
                .ListFiles(limit: 5000, includeStock: false)
                .Select(static f => f.VirtualPath)
                .ToList();
        }

        WorkspaceReloadImpactSummary summary = ReloadImpactClassifier.Summarize(paths);
        var perFile = paths.Select(static p => new
        {
            path = p,
            impact = ReloadImpactClassifier.Classify(p),
        }).ToList();

        return AssetOperationResult<object>.Success(new
        {
            summary,
            files = perFile,
        });
    }

    private object HandleStatDescriptionsFormat(JsonObject args)
    {
        if (args.TryGetPropertyValue("stats", out JsonNode? statsNode) && statsNode is not null)
        {
            if (statsNode is not JsonArray arr)
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'stats' must be an array of { statId, value } objects.");
            }

            var pairs = new List<(string StatId, int Value)>(arr.Count);
            foreach (JsonNode? item in arr)
            {
                if (item is not JsonObject obj)
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "Each item in 'stats' must be an object with 'statId' and 'value'.");
                }

                pairs.Add((RequireString(obj, "statId"), RequireInt(obj, "value")));
            }

            IReadOnlyList<string> lines = _assets.StatDescriptions.FormatStats(pairs);
            return AssetOperationResult<object>.Success(new { lines });
        }

        string statId = RequireString(args, "statId");
        int value = GetInt(args, "value") ?? 0;
        string line = _assets.StatDescriptions.FormatStat(statId, value);
        return AssetOperationResult<object>.Success(new
        {
            statId,
            value,
            line,
            lines = new[] { line },
        });
    }

    private object HandleSandboxRecipeRun(JsonObject args)
    {
        _assets.Workspace.EnsureWritesAllowed();
        string recipe = RequireString(args, "recipe").Trim().ToLowerInvariant();
        string? serverDbPath = ResolveServerDbPath(args);
        ServerPassiveSyncService? sync = !string.IsNullOrWhiteSpace(serverDbPath)
            ? new ServerPassiveSyncService(serverDbPath, _assets.Workspace.WorkspaceRoot)
            : null;

        SandboxRecipeResult result = recipe switch
        {
            "create_custom_keystone" => _assets.Recipes.CreateCustomKeystone(
                new CustomKeystoneRequest(
                    Name: RequireString(args, "name"),
                    StatId: RequireString(args, "statId"),
                    StatValue: RequireInt(args, "statValue"),
                    PsgPath: GetString(args, "psgPath") ?? "metadata/passiveskillgraph.psg",
                    GroupX: GetFloat(args, "groupX"),
                    GroupY: GetFloat(args, "groupY"),
                    ConnectToNodeId: GetUInt(args, "connectToNodeId")),
                sync),

            "buff_passive_skill" => _assets.Recipes.BuffPassiveSkill(
                new BuffPassiveSkillRequest(
                    PassiveSkillGraphId: RequireUInt(args, "passiveSkillGraphId"),
                    Multiplier: GetDouble(args, "multiplier") ?? 1.0,
                    FlatBonus: GetInt(args, "flatBonus") ?? 0,
                    ExtraStatId: GetString(args, "extraStatId"),
                    ExtraStatValue: GetInt(args, "extraStatValue") ?? 0),
                sync),

            "swap_loading_screen" => _assets.Recipes.SwapLoadingScreen(
                new SwapLoadingScreenRequest(
                    TargetVirtualPath: GetString(args, "targetVirtualPath") ?? "art/textures/interface/loadingscreens/loadingscreen.dds",
                    ImageBytes: DecodeOptionalBase64(GetString(args, "imageBase64")),
                    ModName: GetString(args, "modName"),
                    Notes: GetString(args, "notes"))),

            _ => throw new EditorException(
                EditorErrorCodes.InvalidArgument,
                $"Unknown sandbox recipe '{recipe}'. Expected: create_custom_keystone, buff_passive_skill, or swap_loading_screen."),
        };

        if (!result.Ok)
        {
            return new AssetOperationResult<SandboxRecipeResult>(
                Ok: false,
                Data: result,
                ErrorCode: EditorErrorCodes.ValidationFailed,
                ErrorMessage: result.ErrorMessage ?? result.Summary,
                Mutated: result.MutatedPaths);
        }

        return AssetOperationResult<SandboxRecipeResult>.Success(
            result,
            mutated: result.MutatedPaths);
    }

    private static byte[]? DecodeOptionalBase64(string? base64)
    {
        if (base64 is null)
        {
            return null;
        }

        try
        {
            return base64.Length == 0 ? Array.Empty<byte>() : Convert.FromBase64String(base64);
        }
        catch (FormatException ex)
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"Invalid base64 payload: {ex.Message}", inner: ex);
        }
    }

    private static string SerializeToolPayload(string toolName, JsonObject args, object payload, bool isError)
    {
        if (isError || !McpToolCatalog.TryGet(toolName, out McpToolDefinition def) || def.ReadOnlyHint)
        {
            return JsonSerializer.Serialize(payload, JsonOptions);
        }

        JsonNode? node = JsonSerializer.SerializeToNode(payload, JsonOptions);
        if (node is not JsonObject obj)
        {
            return JsonSerializer.Serialize(payload, JsonOptions);
        }

        if (!obj.ContainsKey("reloadImpact"))
        {
            var affected = new List<string>();
            CollectPaths(obj, "mutated", affected);

            if (obj["data"] is JsonObject dataObj)
            {
                CollectPaths(dataObj, "restoredPaths", affected);
                CollectPaths(dataObj, "committedPaths", affected);
                CollectPaths(dataObj, "mutatedPaths", affected);
                if (dataObj["virtualPath"] is JsonValue vp && vp.TryGetValue(out string? vps) && !string.IsNullOrWhiteSpace(vps))
                {
                    affected.Add(vps);
                }
            }

            if (affected.Count == 0)
            {
                if (GetString(args, "path") is { Length: > 0 } argPath)
                {
                    affected.Add(argPath);
                }
                else if (GetString(args, "psgPath") is { Length: > 0 } argPsg)
                {
                    affected.Add(argPsg);
                }
            }

            WorkspaceReloadImpactSummary impact = ReloadImpactClassifier.Summarize(
                affected.Distinct(StringComparer.OrdinalIgnoreCase));
            obj["reloadImpact"] = JsonSerializer.SerializeToNode(impact, JsonOptions);
        }

        return obj.ToJsonString(JsonOptions);
    }

    private static void CollectPaths(JsonObject obj, string propertyName, List<string> target)
    {
        if (obj.TryGetPropertyValue(propertyName, out JsonNode? n) && n is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                if (item is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
                {
                    target.Add(s);
                }
            }
        }
    }

    private static JsonArray RequireArray(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out JsonNode? n) || n is not JsonArray arr)
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"Missing or invalid required array parameter '{key}'.");
        }

        return arr;
    }

    private static JsonObject BuildToolResult(string jsonText, bool isError) => new()
    {
        ["content"] = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = jsonText,
            },
        },
        ["isError"] = isError,
    };

    private static string BuildErrorResponse(JsonNode? id, int code, string message)
    {
        var obj = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        };
        return obj.ToJsonString(JsonOptions);
    }

    private static string RequireString(JsonObject args, string key)
        => GetString(args, key) ?? throw new EditorException(EditorErrorCodes.InvalidArgument, $"Missing required parameter '{key}'.");

    private static int RequireInt(JsonObject args, string key)
        => GetInt(args, key) ?? throw new EditorException(EditorErrorCodes.InvalidArgument, $"Missing required integer parameter '{key}'.");

    private static uint RequireUInt(JsonObject args, string key)
        => GetUInt(args, key) ?? throw new EditorException(EditorErrorCodes.InvalidArgument, $"Missing required unsigned integer parameter '{key}'.");

    private static string? GetString(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out JsonNode? n) || n is null)
        {
            return null;
        }

        if (n is JsonValue v && v.TryGetValue(out string? s))
        {
            return s;
        }

        throw new EditorException(EditorErrorCodes.InvalidArgument, $"Parameter '{key}' must be a string.");
    }

    private static int? GetInt(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out JsonNode? n) || n is null)
        {
            return null;
        }

        if (n is JsonValue v && v.TryGetValue(out int val))
        {
            return val;
        }

        throw new EditorException(EditorErrorCodes.InvalidArgument, $"Parameter '{key}' must be an integer.");
    }

    private static uint? GetUInt(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out JsonNode? n) || n is null)
        {
            return null;
        }

        if (n is JsonValue v && v.TryGetValue(out uint val))
        {
            return val;
        }

        throw new EditorException(EditorErrorCodes.InvalidArgument, $"Parameter '{key}' must be an unsigned integer.");
    }

    private static float? GetFloat(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out JsonNode? n) || n is null)
        {
            return null;
        }

        if (n is JsonValue v && v.TryGetValue(out float val))
        {
            return val;
        }

        throw new EditorException(EditorErrorCodes.InvalidArgument, $"Parameter '{key}' must be a number.");
    }

    private static double? GetDouble(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out JsonNode? n) || n is null)
        {
            return null;
        }

        if (n is JsonValue v && v.TryGetValue(out double val))
        {
            return val;
        }

        throw new EditorException(EditorErrorCodes.InvalidArgument, $"Parameter '{key}' must be a number.");
    }

    private static bool? GetBool(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out JsonNode? n) || n is null)
        {
            return null;
        }

        if (n is JsonValue v && v.TryGetValue(out bool val))
        {
            return val;
        }

        throw new EditorException(EditorErrorCodes.InvalidArgument, $"Parameter '{key}' must be a boolean.");
    }

    private static JsonElement? GetJsonElement(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out JsonNode? n) || n is null)
        {
            return null;
        }

        using JsonDocument doc = JsonDocument.Parse(n.ToJsonString());
        return doc.RootElement.Clone();
    }

    private sealed class JsonRpcMethodNotFoundException(string method) : Exception
    {
        public string Method { get; } = method;
    }
}
