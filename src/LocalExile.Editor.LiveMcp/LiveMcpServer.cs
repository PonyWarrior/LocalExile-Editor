using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;

namespace LocalExile.Editor.LiveMcp;

/// <summary>
/// Spec-compliant Live MCP Server over stdio JSON-RPC 2.0 (<c>initialize</c>, <c>ping</c>,
/// <c>tools/list</c>, <c>tools/call</c>, <c>resources/list</c>, <c>resources/read</c>) bridging
/// LECE <c>OverlayControlServer</c> and <c>GameServer.Gateway</c> <c>LiveEditorRpcServer</c>.
/// </summary>
public sealed partial class LiveMcpServer
{
    public const string ProtocolVersion = "2024-11-05";
    public const string ServerName = "le-live-mcp";
    public const string ServerVersion = "0.1.0";
    public const int MaxLineLengthChars = 16 * 1024 * 1024;

    [GeneratedRegex(@"^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidEntityIdRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidActionNameRegex();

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

    private readonly LiveBridgeClient _bridge;
    private readonly bool _allowWrites;

    public LiveMcpServer(LiveBridgeClient bridge, bool allowWrites = false)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _allowWrites = allowWrites;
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

            string? response = await HandleLineAsync(line, cancellationToken).ConfigureAwait(false);
            if (response is not null)
            {
                await output.WriteLineAsync(response.AsMemory(), cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<string?> HandleLineAsync(string jsonLine, CancellationToken ct = default)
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
                "tools/call" => await HandleToolsCallAsync(@params, ct).ConfigureAwait(false),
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
        foreach (LiveMcpToolDefinition tool in LiveMcpToolCatalog.All)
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

    private static JsonObject HandleResourcesList() => new()
    {
        ["resources"] = new JsonArray
        {
            new JsonObject
            {
                ["uri"] = "le://live/state",
                ["name"] = "Live Bridge Configuration",
                ["description"] = "Configured LECE client and GameServer.Gateway loopback endpoints and write mode.",
                ["mimeType"] = "application/json",
            },
        },
    };

    private JsonObject HandleResourcesRead(JsonObject? @params)
    {
        string uri = @params is not null ? RequireString(@params, "uri")
            : throw new EditorException(EditorErrorCodes.InvalidArgument, "Missing required 'uri'.");

        if (uri != "le://live/state")
        {
            throw new EditorException(EditorErrorCodes.NotFound, $"Unknown resource URI: '{uri}'.");
        }

        string text = JsonSerializer.Serialize(new
        {
            allowWrites = _allowWrites,
            clientUrl = _bridge.ClientEndpoint?.BaseUri.ToString(),
            clientHasToken = !string.IsNullOrEmpty(_bridge.ClientEndpoint?.BearerToken),
            serverUrl = _bridge.ServerEndpoint?.BaseUri.ToString(),
            serverHasToken = !string.IsNullOrEmpty(_bridge.ServerEndpoint?.BearerToken),
        }, JsonOptions);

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

    private async Task<JsonObject> HandleToolsCallAsync(JsonObject? @params, CancellationToken ct)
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
            object payload = await DispatchToolAsync(name, args, ct).ConfigureAwait(false);
            string json = JsonSerializer.Serialize(payload, JsonOptions);
            return BuildToolResult(json, isError: false);
        }
        catch (EditorException ex)
        {
            var err = AssetOperationResult<object>.Failure(ex.ErrorCode, ex.Message, ex.Diagnostics);
            return BuildToolResult(JsonSerializer.Serialize(err, JsonOptions), isError: true);
        }
        catch (Exception ex)
        {
            var err = AssetOperationResult<object>.Failure(EditorErrorCodes.InternalError, ex.Message);
            return BuildToolResult(JsonSerializer.Serialize(err, JsonOptions), isError: true);
        }
    }

    private async Task<object> DispatchToolAsync(string name, JsonObject args, CancellationToken ct)
    {
        return name switch
        {
            // --- Read-only tools ---
            "live_client_status" => await HandleClientStatusAsync(args, ct).ConfigureAwait(false),
            "live_client_shader_errors" => await HandleClientShaderErrorsAsync(args, ct).ConfigureAwait(false),
            "live_client_events_tail" => await HandleClientEventsTailAsync(args, ct).ConfigureAwait(false),
            "live_server_status" => AssetOperationResult<object>.Success(
                await _bridge.GetServerJsonAsync("/health", ct).ConfigureAwait(false) ?? new JsonObject()),
            "live_server_players" => await HandleServerPlayersAsync(ct).ConfigureAwait(false),
            "live_server_entities" => await HandleServerEntitiesAsync(args, ct).ConfigureAwait(false),
            "live_server_buffs" => await HandleServerEntitySliceAsync(args, "buffs", ct).ConfigureAwait(false),
            "live_server_stats" => await HandleServerEntitySliceAsync(args, "stats", ct).ConfigureAwait(false),
            "live_server_packets_tail" => await HandleServerPacketsTailAsync(args, ct).ConfigureAwait(false),
            "live_server_stage_sql_dryrun" => await HandleServerStageSqlAsync(args, dryRun: true, ct).ConfigureAwait(false),

            // --- LECE read/inspect tools ---
            "live_lece_state" => await HandleLeceGetAsync("/state", ct).ConfigureAwait(false),
            "live_lece_stats" => await HandleLeceGetAsync("/stats", ct).ConfigureAwait(false),
            "live_lece_entities" => await HandleLeceGetAsync("/entities", ct).ConfigureAwait(false),
            "live_lece_panels" => await HandleLeceGetAsync("/panels", ct).ConfigureAwait(false),
            "live_lece_tabs" => await HandleLeceGetAsync("/tabs", ct).ConfigureAwait(false),
            "live_lece_logs" => await HandleLeceLogsAsync(args, ct).ConfigureAwait(false),
            "live_lece_results" => await HandleLeceGetAsync("/results", ct).ConfigureAwait(false),
            "live_lece_packets" => await HandleLeceGetAsync("/packets", ct).ConfigureAwait(false),
            "live_lece_drift" => await HandleLeceGetAsync("/drift", ct).ConfigureAwait(false),
            "live_lece_screenshot" => await HandleLeceScreenshotAsync(args, ct).ConfigureAwait(false),
            "live_lece_wait" => await HandleLeceWaitAsync(args, ct).ConfigureAwait(false),

            // --- Mutating tools (require --allow-writes) ---
            "live_client_memory_file_put" => await HandleClientMemoryFilePutAsync(args, ct).ConfigureAwait(false),
            "live_client_memory_file_delete" => await HandleClientMemoryFileDeleteAsync(args, ct).ConfigureAwait(false),
            "live_client_hot_reload" => await HandleClientHotReloadAsync(args, ct).ConfigureAwait(false),
            "live_lece_cmd" => await HandleLeceCmdAsync(args, ct).ConfigureAwait(false),
            "live_lece_overlay" => await HandleLeceOverlayAsync(args, ct).ConfigureAwait(false),
            "live_lece_input" => await HandleLeceInputAsync(args, ct).ConfigureAwait(false),
            "live_lece_window" => await HandleLeceWindowAsync(args, ct).ConfigureAwait(false),
            "live_lece_action" => await HandleLeceActionAsync(args, ct).ConfigureAwait(false),
            "live_server_cmd" => await HandleServerCmdAsync(args, ct).ConfigureAwait(false),
            "live_server_stage_sql_apply" => await HandleServerStageSqlAsync(args, dryRun: false, ct).ConfigureAwait(false),
            "live_server_reload_world" => await HandleServerReloadAsync("live_server_reload_world", "/world/reload", ct).ConfigureAwait(false),
            "live_server_reload_mods" => await HandleServerReloadAsync("live_server_reload_mods", "/mods/reload", ct).ConfigureAwait(false),
            "live_server_reload_modules" => await HandleServerReloadAsync("live_server_reload_modules", "/modules/reload", ct).ConfigureAwait(false),

            _ => throw new EditorException(EditorErrorCodes.NotFound, $"Unknown live tool '{name}'."),
        };
    }

    private void EnsureWritesAllowed(string toolName)
    {
        if (!_allowWrites)
        {
            throw new EditorException(
                EditorErrorCodes.ReadOnlyMode,
                $"Tool '{toolName}' is disabled in read-only mode. Restart le-live-mcp with --allow-writes to enable live mutations.");
        }
    }

    private async Task<object> HandleClientStatusAsync(JsonObject args, CancellationToken ct)
    {
        bool includeState = GetBool(args, "includeState") ?? true;
        JsonNode? health = await _bridge.GetClientJsonAsync("/health", ct).ConfigureAwait(false);
        JsonNode? state = null;
        if (includeState)
        {
            try
            {
                state = await _bridge.GetClientJsonAsync("/state", ct).ConfigureAwait(false);
            }
            catch (EditorException ex) when (ex.ErrorCode == LiveErrorCodes.LiveRemoteError)
            {
                // Some lightweight/mock endpoints may only expose /health.
            }
        }

        return AssetOperationResult<object>.Success(new
        {
            health,
            state,
        });
    }

    private async Task<object> HandleClientShaderErrorsAsync(JsonObject args, CancellationToken ct)
    {
        long? after = GetLong(args, "after");
        int limit = GetInt(args, "limit") ?? 50;
        int timeoutMs = GetInt(args, "timeoutMs") ?? 400;

        string path = after.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"/events/stream?topics=shader&after={after.Value}")
            : "/events/stream?topics=shader";

        IReadOnlyList<SseFrame> frames = await _bridge.TailClientSseAsync(path, limit, timeoutMs, ct).ConfigureAwait(false);
        var errors = frames
            .Where(static f => string.Equals(f.EventType, "shader_error", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(f.EventType, "shader", StringComparison.OrdinalIgnoreCase))
            .Select(static f => new { id = f.Id, eventType = f.EventType, data = f.DataJson ?? JsonValue.Create(f.Data) })
            .ToList();

        return AssetOperationResult<object>.Success(new
        {
            count = errors.Count,
            shaderErrors = errors,
        });
    }

    private async Task<object> HandleClientEventsTailAsync(JsonObject args, CancellationToken ct)
    {
        string? topics = GetString(args, "topics");
        long? after = GetLong(args, "after");
        int limit = GetInt(args, "limit") ?? 50;
        int timeoutMs = GetInt(args, "timeoutMs") ?? 400;

        var qp = new List<string>();
        if (!string.IsNullOrWhiteSpace(topics))
        {
            qp.Add($"topics={Uri.EscapeDataString(topics)}");
        }

        if (after.HasValue)
        {
            qp.Add(string.Create(CultureInfo.InvariantCulture, $"after={after.Value}"));
        }

        string path = qp.Count > 0 ? "/events/stream?" + string.Join('&', qp) : "/events/stream";
        IReadOnlyList<SseFrame> frames = await _bridge.TailClientSseAsync(path, limit, timeoutMs, ct).ConfigureAwait(false);
        var events = frames
            .Select(static f => new { id = f.Id, eventType = f.EventType, data = f.DataJson ?? JsonValue.Create(f.Data) })
            .ToList();

        return AssetOperationResult<object>.Success(new
        {
            count = events.Count,
            events,
        });
    }

    private async Task<object> HandleServerPlayersAsync(CancellationToken ct)
    {
        JsonNode? areasResp = await _bridge.GetServerJsonAsync("/areas", ct).ConfigureAwait(false);
        var players = new List<object>();

        if (areasResp?["areas"] is JsonArray areasArr)
        {
            foreach (JsonNode? areaNode in areasArr)
            {
                string? worldAreaId = areaNode?["worldAreaId"]?.ToString();
                if (areaNode?["players"] is JsonArray pArr)
                {
                    foreach (JsonNode? p in pArr)
                    {
                        if (p is not null)
                        {
                            players.Add(new
                            {
                                id = p["id"],
                                name = p["name"]?.ToString(),
                                hp = p["hp"],
                                maxHp = p["maxHp"],
                                worldAreaId,
                            });
                        }
                    }
                }
            }
        }

        return AssetOperationResult<object>.Success(new
        {
            count = players.Count,
            players,
            areas = areasResp?["areas"],
        });
    }

    private async Task<object> HandleServerEntitiesAsync(JsonObject args, CancellationToken ct)
    {
        string path = AppendPlayerAreaQuery("/entities", args);
        JsonNode? resp = await _bridge.GetServerJsonAsync(path, ct).ConfigureAwait(false);
        return AssetOperationResult<object>.Success(resp ?? new JsonObject());
    }

    private async Task<object> HandleServerEntitySliceAsync(JsonObject args, string sliceField, CancellationToken ct)
    {
        string entityId = RequireString(args, "entityId").Trim();
        if (string.IsNullOrEmpty(entityId) || !ValidEntityIdRegex().IsMatch(entityId))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"Invalid entityId '{entityId}'.");
        }

        string path = AppendPlayerAreaQuery($"/entities/{Uri.EscapeDataString(entityId)}", args);
        JsonNode? detail = await _bridge.GetServerJsonAsync(path, ct).ConfigureAwait(false);

        return AssetOperationResult<object>.Success(new
        {
            entityId = detail?["id"] ?? JsonValue.Create(entityId),
            metadataPath = detail?["metadataPath"]?.ToString(),
            slice = sliceField,
            value = detail?[sliceField],
        });
    }

    private async Task<object> HandleServerPacketsTailAsync(JsonObject args, CancellationToken ct)
    {
        int limit = GetInt(args, "limit") ?? 20;
        int timeoutMs = GetInt(args, "timeoutMs") ?? 500;

        IReadOnlyList<SseFrame> frames = await _bridge.TailServerSseAsync("/packets/stream", limit, timeoutMs, ct).ConfigureAwait(false);
        var packets = frames
            .Select(static f => f.DataJson ?? JsonValue.Create(f.Data))
            .ToList();

        return AssetOperationResult<object>.Success(new
        {
            count = packets.Count,
            packets,
        });
    }

    private async Task<object> HandleServerStageSqlAsync(JsonObject args, bool dryRun, CancellationToken ct)
    {
        if (!dryRun)
        {
            EnsureWritesAllowed("live_server_stage_sql_apply");
        }

        string sql = RequireString(args, "sql");
        if (!DataTableService.IsSafeStageSql(sql))
        {
            throw new EditorException(
                EditorErrorCodes.SqlUnsafe,
                "SQL statement violates safety denylist (ATTACH/DETACH/VACUUM/PRAGMA/load_extension/DROP/transaction-control forbidden).");
        }

        bool reload = !dryRun && (GetBool(args, "reload") ?? true);

        var body = new JsonObject
        {
            ["sql"] = sql,
            ["dryRun"] = dryRun,
            ["reload"] = reload,
        };

        JsonNode? resp = await _bridge.PostServerJsonAsync("/world-db/stage-sql", body, ct).ConfigureAwait(false);
        return AssetOperationResult<object>.Success(resp ?? new JsonObject(), dryRun: dryRun);
    }

    private async Task<object> HandleClientMemoryFilePutAsync(JsonObject args, CancellationToken ct)
    {
        EnsureWritesAllowed("live_client_memory_file_put");
        string virtualPath = RequireString(args, "virtualPath");
        string? b64 = GetString(args, "contentBase64");
        string? text = GetString(args, "text");

        if (b64 is null)
        {
            if (text is null)
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, "Provide 'contentBase64' or 'text'.");
            }

            b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        }

        bool invalidate = GetBool(args, "invalidate") ?? true;
        var body = new JsonObject
        {
            ["virtualPath"] = virtualPath,
            ["contentBase64"] = b64,
            ["invalidate"] = invalidate,
            ["clear"] = false,
        };

        JsonNode? resp = await _bridge.PostClientJsonAsync("/overlay/memory-file", body, ct).ConfigureAwait(false);
        return AssetOperationResult<object>.Success(resp ?? new JsonObject(), mutated: [virtualPath]);
    }

    private async Task<object> HandleClientMemoryFileDeleteAsync(JsonObject args, CancellationToken ct)
    {
        EnsureWritesAllowed("live_client_memory_file_delete");
        string virtualPath = RequireString(args, "virtualPath");
        bool invalidate = GetBool(args, "invalidate") ?? true;
        string path = $"/overlay/memory-file?virtualPath={Uri.EscapeDataString(virtualPath)}&invalidate={(invalidate ? "true" : "false")}";

        JsonNode? resp = await _bridge.DeleteClientJsonAsync(path, null, ct).ConfigureAwait(false);
        return AssetOperationResult<object>.Success(resp ?? new JsonObject(), mutated: [virtualPath]);
    }

    private async Task<object> HandleClientHotReloadAsync(JsonObject args, CancellationToken ct)
    {
        EnsureWritesAllowed("live_client_hot_reload");
        string? scope = GetString(args, "scope");
        JsonArray? paths = null;
        if (args.TryGetPropertyValue("paths", out JsonNode? pathsNode) && pathsNode is not null)
        {
            if (pathsNode is not JsonArray pathsArr)
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'paths' must be an array of strings.");
            }

            foreach (JsonNode? item in pathsArr)
            {
                if (item is not JsonValue itemVal || !itemVal.TryGetValue(out string? _))
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'paths' must contain only strings.");
                }
            }

            paths = pathsArr;
        }

        var body = new JsonObject();
        if (!string.IsNullOrWhiteSpace(scope))
        {
            body["scope"] = scope;
        }
        else
        {
            body["scope"] = paths is { Count: > 0 } ? "paths" : "all";
        }

        if (paths is not null)
        {
            body["paths"] = paths.DeepClone();
        }

        JsonNode? resp = await _bridge.PostClientJsonAsync("/overlay/hot-reload", body, ct).ConfigureAwait(false);
        return AssetOperationResult<object>.Success(resp ?? new JsonObject());
    }

    private async Task<object> HandleServerCmdAsync(JsonObject args, CancellationToken ct)
    {
        EnsureWritesAllowed("live_server_cmd");
        string command = RequireString(args, "command");
        string? player = GetString(args, "player");

        var body = new JsonObject { ["command"] = command };
        if (!string.IsNullOrWhiteSpace(player))
        {
            body["player"] = player;
        }

        JsonNode? resp = await _bridge.PostServerJsonAsync("/cmd", body, ct).ConfigureAwait(false);
        return AssetOperationResult<object>.Success(resp ?? new JsonObject());
    }

    private async Task<object> HandleServerReloadAsync(string toolName, string endpoint, CancellationToken ct)
    {
        EnsureWritesAllowed(toolName);
        JsonNode? resp = await _bridge.PostServerJsonAsync(endpoint, new JsonObject(), ct).ConfigureAwait(false);
        return AssetOperationResult<object>.Success(resp ?? new JsonObject());
    }

    private async Task<object> HandleLeceGetAsync(string path, CancellationToken ct)
    {
        JsonNode? resp = await _bridge.GetClientJsonAsync(path, ct).ConfigureAwait(false);
        return AssetOperationResult<object>.Success(resp ?? new JsonObject());
    }

    private async Task<object> HandleLeceLogsAsync(JsonObject args, CancellationToken ct)
    {
        int? limit = GetInt(args, "limit");
        if (limit.HasValue && limit.Value <= 0)
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'limit' must be a positive integer.");
        }

        string path = limit.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"/logs?limit={limit.Value}")
            : "/logs";
        JsonNode? resp = await _bridge.GetClientJsonAsync(path, ct).ConfigureAwait(false);
        return AssetOperationResult<object>.Success(resp ?? new JsonObject());
    }

    private async Task<object> HandleLeceScreenshotAsync(JsonObject args, CancellationToken ct)
    {
        bool? includeOverlay = GetBool(args, "includeOverlay");
        int? timeoutMs = GetInt(args, "timeoutMs");
        string? path = GetString(args, "path");

        var body = new JsonObject();
        if (includeOverlay.HasValue)
        {
            body["includeOverlay"] = includeOverlay.Value;
        }

        if (timeoutMs.HasValue)
        {
            body["timeoutMs"] = timeoutMs.Value;
        }

        if (!string.IsNullOrWhiteSpace(path))
        {
            body["path"] = path;
        }

        JsonNode? resp = await _bridge.PostClientJsonAsync("/screenshot", body, ct).ConfigureAwait(false);
        return AssetOperationResult<object>.Success(resp ?? new JsonObject());
    }

    private async Task<object> HandleLeceWaitAsync(JsonObject args, CancellationToken ct)
    {
        string condition = RequireString(args, "condition").Trim();
        if (string.IsNullOrEmpty(condition))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'condition' must be non-empty.");
        }

        string? value = GetString(args, "value");
        int? timeoutMs = GetInt(args, "timeoutMs");

        var body = new JsonObject { ["condition"] = condition };
        if (!string.IsNullOrWhiteSpace(value))
        {
            body["value"] = value;
        }

        if (timeoutMs.HasValue)
        {
            body["timeoutMs"] = timeoutMs.Value;
        }

        JsonNode? resp = await _bridge.PostClientJsonAsync("/wait", body, ct).ConfigureAwait(false);
        return AssetOperationResult<object>.Success(resp ?? new JsonObject());
    }

    private async Task<object> HandleLeceCmdAsync(JsonObject args, CancellationToken ct)
    {
        EnsureWritesAllowed("live_lece_cmd");
        string command = RequireString(args, "command");
        if (string.IsNullOrWhiteSpace(command))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'command' must be non-empty.");
        }

        var body = new JsonObject { ["command"] = command };
        JsonNode? resp = await _bridge.PostClientJsonAsync("/cmd", body, ct).ConfigureAwait(false);
        return AssetOperationResult<object>.Success(resp ?? new JsonObject());
    }

    private async Task<object> HandleLeceOverlayAsync(JsonObject args, CancellationToken ct)
    {
        EnsureWritesAllowed("live_lece_overlay");
        bool? toggle = GetBool(args, "toggle");
        bool? visible = GetBool(args, "visible");
        double? scale = GetDouble(args, "scale");
        string? page = GetString(args, "page");

        var body = new JsonObject();
        if (toggle.HasValue)
        {
            body["toggle"] = toggle.Value;
        }

        if (visible.HasValue)
        {
            body["visible"] = visible.Value;
        }

        if (scale.HasValue)
        {
            if (!double.IsFinite(scale.Value))
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'scale' must be a finite number.");
            }

            body["scale"] = scale.Value;
        }

        if (!string.IsNullOrWhiteSpace(page))
        {
            body["page"] = page;
        }

        JsonNode? resp = await _bridge.PostClientJsonAsync("/overlay", body, ct).ConfigureAwait(false);
        return AssetOperationResult<object>.Success(resp ?? new JsonObject());
    }

    private async Task<object> HandleLeceInputAsync(JsonObject args, CancellationToken ct)
    {
        EnsureWritesAllowed("live_lece_input");
        string kind = RequireString(args, "kind").Trim();
        if (string.IsNullOrEmpty(kind))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'kind' must be non-empty.");
        }

        long? code = GetLong(args, "code");
        int? x = GetInt(args, "x");
        int? y = GetInt(args, "y");
        int? delta = GetInt(args, "delta");

        var body = new JsonObject { ["kind"] = kind };
        if (code.HasValue)
        {
            if (code.Value < 0 || code.Value > uint.MaxValue)
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'code' must be a non-negative 32-bit unsigned integer.");
            }

            body["code"] = (uint)code.Value;
        }

        if (x.HasValue)
        {
            body["x"] = x.Value;
        }

        if (y.HasValue)
        {
            body["y"] = y.Value;
        }

        if (delta.HasValue)
        {
            body["delta"] = delta.Value;
        }

        JsonNode? resp = await _bridge.PostClientJsonAsync("/input", body, ct).ConfigureAwait(false);
        return AssetOperationResult<object>.Success(resp ?? new JsonObject());
    }

    private async Task<object> HandleLeceWindowAsync(JsonObject args, CancellationToken ct)
    {
        EnsureWritesAllowed("live_lece_window");
        string mode = RequireString(args, "mode").Trim();
        if (string.IsNullOrEmpty(mode))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'mode' must be non-empty.");
        }

        int? width = GetInt(args, "width");
        int? height = GetInt(args, "height");

        var body = new JsonObject { ["mode"] = mode };
        if (width.HasValue)
        {
            body["width"] = width.Value;
        }

        if (height.HasValue)
        {
            body["height"] = height.Value;
        }

        JsonNode? resp = await _bridge.PostClientJsonAsync("/window", body, ct).ConfigureAwait(false);
        return AssetOperationResult<object>.Success(resp ?? new JsonObject());
    }

    private async Task<object> HandleLeceActionAsync(JsonObject args, CancellationToken ct)
    {
        EnsureWritesAllowed("live_lece_action");
        string name = RequireString(args, "name").Trim();
        if (string.IsNullOrEmpty(name) || !ValidActionNameRegex().IsMatch(name))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"Invalid LECE action name '{name}'.");
        }

        JsonObject body = new();
        if (args.TryGetPropertyValue("payload", out JsonNode? payloadNode) && payloadNode is not null)
        {
            if (payloadNode is not JsonObject payloadObj)
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, "Parameter 'payload' must be a JSON object.");
            }

            body = payloadObj.DeepClone().AsObject();
        }

        JsonNode? resp = await _bridge.PostClientJsonAsync($"/action/{Uri.EscapeDataString(name)}", body, ct).ConfigureAwait(false);
        return AssetOperationResult<object>.Success(resp ?? new JsonObject());
    }

    private static string AppendPlayerAreaQuery(string basePath, JsonObject args)
    {
        var qp = new List<string>();
        string? player = GetString(args, "player");
        string? area = GetString(args, "area");
        if (!string.IsNullOrWhiteSpace(player))
        {
            qp.Add($"player={Uri.EscapeDataString(player)}");
        }

        if (!string.IsNullOrWhiteSpace(area))
        {
            qp.Add($"area={Uri.EscapeDataString(area)}");
        }

        return qp.Count > 0 ? $"{basePath}?{string.Join('&', qp)}" : basePath;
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

    private static long? GetLong(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out JsonNode? n) || n is null)
        {
            return null;
        }

        if (n is JsonValue v && v.TryGetValue(out long val))
        {
            return val;
        }

        throw new EditorException(EditorErrorCodes.InvalidArgument, $"Parameter '{key}' must be an integer.");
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

    private sealed class JsonRpcMethodNotFoundException(string method) : Exception
    {
        public string Method { get; } = method;
    }
}
