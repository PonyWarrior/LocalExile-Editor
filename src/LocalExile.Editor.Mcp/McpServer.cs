using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;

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

    public McpServer(IAssetService assets)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
    }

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

            string json = JsonSerializer.Serialize(payload, JsonOptions);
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

    private object DispatchTool(string name, JsonObject args)
    {
        return name switch
        {
            "workspace_list" => AssetOperationResult<object>.Success(_assets.Workspace.ListFiles(
                GetString(args, "prefix"),
                GetString(args, "extension"),
                GetInt(args, "limit") ?? 200,
                GetBool(args, "includeStock") ?? true)),

            "workspace_search" => AssetOperationResult<object>.Success(_assets.Workspace.Search(
                RequireString(args, "query"),
                GetString(args, "prefix"),
                GetString(args, "extension"),
                GetInt(args, "limit") ?? 100,
                GetBool(args, "searchContent") ?? false)),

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
                    ConstName: GetString(args, "constName")),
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
