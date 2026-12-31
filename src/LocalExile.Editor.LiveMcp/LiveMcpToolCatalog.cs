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

        // --- LECE OverlayControlServer read/inspect tools (always enabled) ---
        Tool("live_lece_state", "Fetch live LECE game state (overlay, area, local player position and life/mana/ES pools) via GET /state.", true, false,
            Props()),

        Tool("live_lece_stats", "Fetch local player stats dictionary from LECE via GET /stats.", true, false,
            Props()),

        Tool("live_lece_entities", "Fetch nearby world entities from LECE via GET /entities.", true, false,
            Props()),

        Tool("live_lece_panels", "Fetch current screen and active UI panels from LECE via GET /panels.", true, false,
            Props()),

        Tool("live_lece_tabs", "Fetch registered LECE overlay tabs via GET /tabs.", true, false,
            Props()),

        Tool("live_lece_logs", "Fetch recent LECE overlay log entries via GET /logs.", true, false,
            Props(("limit", "integer", "Max log entries to return (default 200)."))),

        Tool("live_lece_results", "Fetch delegated LECE mod results via GET /results.", true, false,
            Props()),

        Tool("live_lece_packets", "Fetch delegated LECE client packet summary via GET /packets.", true, false,
            Props()),

        Tool("live_lece_drift", "Fetch delegated LECE client/server drift diagnostics via GET /drift.", true, false,
            Props()),

        Tool("live_lece_screenshot", "Capture an in-game PNG screenshot via LECE POST /screenshot (returns base64 PNG or saved file path).", true, false,
            Props(("includeOverlay", "boolean", "Include LECE overlay in capture (default true)."), ("timeoutMs", "integer", "Capture timeout in milliseconds (default 3000)."), ("path", "string", "Optional .png filename to write inside LECE's screenshot directory."))),

        Tool("live_lece_wait", "Wait for a LECE runtime condition via POST /wait (in_game, area, mod_loaded, overlay_ready, overlay_visible, overlay_hidden, handshake).", true, false,
            Props(("condition", "string", "Condition name: in_game, area, mod_loaded, overlay_ready, overlay_visible, overlay_hidden, or handshake."), ("value", "string", "Optional condition argument (e.g. area ID for 'area' or mod ID for 'mod_loaded')."), ("timeoutMs", "integer", "Wait timeout in milliseconds (50..60000, default 10000).")),
            "condition"),

        // --- Mutating (gated behind --allow-writes) ---
        Tool("live_client_memory_file_put", "Push an in-memory overlay file to LECE POST /overlay/memory-file (requires --allow-writes).", false, true,
            Props(("virtualPath", "string", "Virtual asset path (e.g. Art/Materials/foo.mat)."), ("contentBase64", "string", "Base64-encoded file bytes."), ("text", "string", "Optional UTF-8 text content (used if contentBase64 omitted)."), ("invalidate", "boolean", "Invalidate game file cache immediately (default true).")),
            "virtualPath"),

        Tool("live_client_memory_file_delete", "Remove an in-memory overlay file from LECE DELETE /overlay/memory-file (requires --allow-writes).", false, true,
            Props(("virtualPath", "string", "Virtual asset path to clear."), ("invalidate", "boolean", "Invalidate game file cache immediately (default true).")),
            "virtualPath"),

        Tool("live_client_hot_reload", "Trigger LECE POST /overlay/hot-reload for all files or specific virtual paths (requires --allow-writes).", false, true,
            Props(("scope", "string", "Reload scope: 'all' or 'paths' (default 'all' unless paths provided)."), ("paths", "array", "Optional array of virtual paths when scope is 'paths'."))),

        Tool("live_lece_cmd", "Execute a client slash/control command via LECE POST /cmd (requires --allow-writes).", false, true,
            Props(("command", "string", "Command string to execute in LECE or send via client chat.")),
            "command"),

        Tool("live_lece_overlay", "Control LECE overlay visibility, scale, or active page via POST /overlay (requires --allow-writes).", false, true,
            Props(("toggle", "boolean", "Toggle overlay visibility."), ("visible", "boolean", "Explicitly set overlay visibility."), ("scale", "number", "Optional UI scale override."), ("page", "string", "Optional overlay page/tab to navigate to."))),

        Tool("live_lece_input", "Send synthetic keyboard/mouse input to the game window via LECE POST /input (requires --allow-writes).", false, true,
            Props(("kind", "string", "Input kind: keydown, keyup, keypress, char, mousemove, mousedown, mouseup, mouseclick, or wheel."), ("code", "integer", "Virtual key code, character code, or mouse button code."), ("x", "integer", "Optional client-space X coordinate."), ("y", "integer", "Optional client-space Y coordinate."), ("delta", "integer", "Optional scroll wheel delta.")),
            "kind"),

        Tool("live_lece_window", "Change the game window mode or focus via LECE POST /window (requires --allow-writes).", false, true,
            Props(("mode", "string", "Window mode: restore, windowed, fullscreen, or focus."), ("width", "integer", "Optional window width."), ("height", "integer", "Optional window height.")),
            "mode"),

        Tool("live_lece_action", "Invoke a delegated LECE mod control action via POST /action/{name} (requires --allow-writes).", false, true,
            Props(("name", "string", "Registered LECE control action name."), ("payload", "object", "Optional JSON object payload to send as the request body.")),
            "name"),

        Tool("live_server_cmd", "Execute a Gateway slash command via POST /cmd and return captured output (requires --allow-writes).", false, true,
            Props(("command", "string", "Gateway command string."), ("player", "string", "Optional target player name.")),
            "command"),

        Tool("live_server_stage_sql_apply", "Apply validated SQL to world.db via POST /world-db/stage-sql with optional atomic reload (requires --allow-writes).", false, true,
            Props(("sql", "string", "SQL statements to apply to world.db."), ("reload", "boolean", "Trigger atomic /world/reload after commit (default true).")),
            "sql"),

        Tool("live_server_reload_world", "Trigger Core server world.db hot-reload via POST /world/reload (requires --allow-writes).", false, true,
            Props()),

        Tool("live_server_reload_mods", "Trigger Core server mods hot-reload via POST /mods/reload (requires --allow-writes).", false, true,
            Props()),

        Tool("live_server_reload_modules", "Trigger Core server modules hot-reload via POST /modules/reload (requires --allow-writes).", false, true,
            Props()),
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
