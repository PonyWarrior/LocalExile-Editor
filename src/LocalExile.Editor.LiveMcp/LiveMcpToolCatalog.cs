using System.Text.Json.Nodes;

namespace LocalExile.Editor.LiveMcp;

public sealed record LiveMcpToolDefinition(
    string Name,
    string Description,
    bool ReadOnlyHint,
    bool DestructiveHint,
    JsonObject InputSchema);

public static class LiveMcpToolCatalog
{
    public static IReadOnlyList<LiveMcpToolDefinition> All { get; } =
    [
        // --- Read-only (always enabled) ---
        Tool("live_client_status", "Fetch LECE live client health and runtime state from OverlayControlServer.", true, false,
            Props(("includeState", "boolean", "Also query GET /state in addition to GET /health (default true)."))),

        Tool("live_client_shader_errors", "Tail shader/effect-graph error events from LECE GET /events/stream?topics=shader.", true, false,
            Props(("after", "integer", "Optional sequence number to replay shader errors after."), ("limit", "integer", "Max events to collect (default 50)."), ("timeoutMs", "integer", "Bounded tail window in milliseconds (default 400)."))),

        Tool("live_client_events_tail", "Tail Server-Sent Events from LECE GET /events/stream.", true, false,
            Props(("topics", "string", "Optional comma-separated topic filter (e.g. shader,reload,ui)."), ("after", "integer", "Optional sequence number to replay events after."), ("limit", "integer", "Max events to collect (default 50)."), ("timeoutMs", "integer", "Bounded tail window in milliseconds (default 400)."))),

        Tool("live_server_status", "Fetch GameServer.Gateway live editor RPC health and capabilities.", true, false,
            Props()),

        Tool("live_server_players", "List active online players across running instances via GET /areas.", true, false,
            Props()),

        Tool("live_server_entities", "List entities (players and monsters) in an active instance via GET /entities.", true, false,
            Props(("player", "string", "Optional character name filter."), ("area", "string", "Optional world area ID filter."))),

        Tool("live_server_buffs", "Inspect active buffs on a specific entity via GET /entities/{id}.", true, false,
            Props(("entityId", "string", "Entity ID (decimal or 0x hex)."), ("player", "string", "Optional character name context."), ("area", "string", "Optional world area ID context.")),
            "entityId"),

        Tool("live_server_stats", "Inspect active stats snapshot on a specific entity via GET /entities/{id}.", true, false,
            Props(("entityId", "string", "Entity ID (decimal or 0x hex)."), ("player", "string", "Optional character name context."), ("area", "string", "Optional world area ID context.")),
            "entityId"),

        Tool("live_server_packets_tail", "Tail live S2C/C2S packets from GameServer.Gateway GET /packets/stream SSE.", true, false,
            Props(("limit", "integer", "Max packet events to collect (default 20)."), ("timeoutMs", "integer", "Bounded tail window in milliseconds (default 500)."))),

        Tool("live_server_stage_sql_dryrun", "Validate and dry-run staged SQL against world.db inside a rolled-back transaction (read-only).", true, false,
            Props(("sql", "string", "SQL statements to validate and dry-run against world.db.")),
            "sql"),

        // --- Mutating (gated behind --allow-writes) ---
        Tool("live_client_memory_file_put", "Push an in-memory overlay file to LECE POST /overlay/memory-file (requires --allow-writes).", false, true,
            Props(("virtualPath", "string", "Virtual asset path (e.g. Art/Materials/foo.mat)."), ("contentBase64", "string", "Base64-encoded file bytes."), ("text", "string", "Optional UTF-8 text content (used if contentBase64 omitted)."), ("invalidate", "boolean", "Invalidate game file cache immediately (default true).")),
            "virtualPath"),

        Tool("live_client_memory_file_delete", "Remove an in-memory overlay file from LECE DELETE /overlay/memory-file (requires --allow-writes).", false, true,
            Props(("virtualPath", "string", "Virtual asset path to clear."), ("invalidate", "boolean", "Invalidate game file cache immediately (default true).")),
            "virtualPath"),

        Tool("live_client_hot_reload", "Trigger LECE POST /overlay/hot-reload for all files or specific virtual paths (requires --allow-writes).", false, true,
            Props(("scope", "string", "Reload scope: 'all' or 'paths' (default 'all' unless paths provided)."), ("paths", "array", "Optional array of virtual paths when scope is 'paths'."))),

        Tool("live_server_cmd", "Execute a Gateway slash command via POST /cmd and return captured output (requires --allow-writes).", false, true,
            Props(("command", "string", "Gateway command string."), ("player", "string", "Optional target player name.")),
            "command"),

        Tool("live_server_stage_sql_apply", "Apply validated SQL to world.db via POST /world-db/stage-sql with optional atomic reload (requires --allow-writes).", false, true,
            Props(("sql", "string", "SQL statements to apply to world.db."), ("reload", "boolean", "Trigger atomic /world/reload after commit (default true).")),
            "sql"),
    ];

    private static LiveMcpToolDefinition Tool(string name, string description, bool readOnly, bool destructive, JsonObject properties, params string[] required)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
        };

        if (required.Length > 0)
        {
            var reqArr = new JsonArray();
            foreach (string r in required)
            {
                reqArr.Add(r);
            }

            schema["required"] = reqArr;
        }

        return new LiveMcpToolDefinition(name, description, readOnly, destructive, schema);
    }

    private static JsonObject Props(params (string Name, string Type, string Description)[] items)
    {
        var obj = new JsonObject();
        foreach ((string name, string type, string desc) in items)
        {
            var prop = new JsonObject
            {
                ["type"] = type,
                ["description"] = desc,
            };
            if (type == "array")
            {
                prop["items"] = new JsonObject { ["type"] = "string" };
            }

            obj[name] = prop;
        }

        return obj;
    }
}
