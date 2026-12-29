using System.Text.Json.Nodes;

namespace LocalExile.Editor.Mcp;

public sealed record McpToolDefinition(
    string Name,
    string Description,
    bool ReadOnlyHint,
    bool DestructiveHint,
    JsonObject InputSchema);

public static class McpToolCatalog
{
    public static IReadOnlyList<McpToolDefinition> All { get; } =
    [
        Tool("workspace_list", "List files in the workspace overlay and optional stock Bundles2 archive.", true, false,
            Props(("prefix", "string", "Optional virtual path prefix filter."), ("extension", "string", "Optional file extension filter (e.g. .psg, .ot, .ui)."), ("limit", "integer", "Max entries to return (default 200)."), ("includeStock", "boolean", "Include stock archive entries (default true)."))),

        Tool("workspace_search", "Search workspace asset paths and optional file contents.", true, false,
            Props(("query", "string", "Case-insensitive search substring."), ("prefix", "string", "Optional virtual path prefix."), ("extension", "string", "Optional extension filter."), ("limit", "integer", "Max hits (default 100)."), ("searchContent", "boolean", "Search inside workspace text files (default false).")),
            "query"),

        Tool("asset_read", "Read an asset from workspace or stock archive with parsed structured view where supported.", true, false,
            Props(("path", "string", "Virtual asset path.")),
            "path"),

        Tool("asset_validate", "Validate an asset using its native PoE 3.29 codec and return structured diagnostics.", true, false,
            Props(("path", "string", "Virtual asset path.")),
            "path"),

        Tool("asset_diff", "Compute a structured diff between stock and workspace overlay, or against proposed text.", true, false,
            Props(("path", "string", "Virtual asset path."), ("proposedText", "string", "Optional proposed text to diff against current content.")),
            "path"),

        Tool("asset_patch", "Patch or write an asset atomically with codec validation, dry-run support, and undo recording.", false, false,
            Props(("path", "string", "Virtual asset path."), ("text", "string", "Full replacement text."), ("base64", "string", "Full replacement binary bytes (base64)."), ("find", "string", "Exact substring to replace."), ("replace", "string", "Replacement substring."), ("dryRun", "boolean", "Validate and preview diff without writing (default false).")),
            "path"),

        Tool("asset_undo", "Undo the most recent committed workspace transaction.", false, false,
            Props()),

        Tool("asset_redo", "Redo the most recently undone workspace transaction.", false, false,
            Props()),

        Tool("psg_inspect", "Inspect a binary v3 .psg passive/atlas skill graph (groups, nodes, edges, roots, diagnostics).", true, false,
            Props(("path", "string", "Virtual path to .psg file."), ("nodeId", "integer", "Optional node ID filter + adjacency lookup."), ("groupIndex", "integer", "Optional group index filter."), ("limit", "integer", "Max groups to return (default 100).")),
            "path"),

        Tool("psg_edit", "Edit a .psg passive/atlas graph (add_group, move_group, add_node, remove_node, connect, disconnect, add_root, remove_root) with PSG001-PSG007 validation and lossless save.", false, false,
            Props(("path", "string", "Virtual path to .psg file."), ("action", "string", "Edit action: add_group, move_group, add_node, remove_node, connect, disconnect, add_root, remove_root."), ("nodeId", "integer", "Node ID."), ("targetNodeId", "integer", "Target node ID for connect/disconnect."), ("groupIndex", "integer", "Zero-based group index."), ("x", "number", "Group X coordinate."), ("y", "number", "Group Y coordinate."), ("orbit", "integer", "Node orbit index."), ("orbitIndex", "integer", "Node position on orbit."), ("dryRun", "boolean", "Dry-run without writing.")),
            "path", "action"),

        Tool("obj_inspect", "Inspect a .ot/.ao/.aoc/.it object template and embedded GEAL AST, optionally resolving extends inheritance.", true, false,
            Props(("path", "string", "Virtual path to .ot/.ao/.aoc/.it file."), ("resolveInheritance", "boolean", "Resolve extends inheritance chain (default false).")),
            "path"),

        Tool("obj_edit", "Surgically edit a .ot/.ao/.aoc/.it object file (set_key, remove_key, set_script, add_section, add_extends, remove_extends) with GEAL validation and lossless UTF-16LE BOM+CRLF save.", false, false,
            Props(("path", "string", "Virtual path to object file."), ("action", "string", "Edit action: set_key, remove_key, set_script, add_section, add_extends, remove_extends."), ("section", "string", "Optional section name."), ("key", "string", "Key or script event name."), ("value", "string", "Value for set_key."), ("scriptSource", "string", "GEAL script body for set_script."), ("parentPath", "string", "Parent path for add_extends/remove_extends."), ("dryRun", "boolean", "Dry-run without writing.")),
            "path", "action"),

        Tool("ui_inspect", "Inspect a .ui layout AST and run UiLayoutCodec/UiLayoutLinter validation diagnostics.", true, false,
            Props(("path", "string", "Virtual path to .ui file.")),
            "path"),

        Tool("ui_edit", "Edit a .ui layout file (set_property, remove_property, add_control, remove_control, set_const) with validation and lossless UTF-16LE BOM+CRLF save.", false, false,
            Props(("path", "string", "Virtual path to .ui file."), ("action", "string", "Edit action: set_property, remove_property, add_control, remove_control, set_const."), ("controlId", "string", "Target control id."), ("controlType", "string", "Control type for add_control."), ("parentControlId", "string", "Optional parent control id for add_control."), ("key", "string", "Property name."), ("value", "string", "Property or const value."), ("constName", "string", "Constant name for set_const."), ("dryRun", "boolean", "Dry-run without writing.")),
            "path", "action"),

        Tool("terrain_inspect", "Inspect terrain/environment assets (.env, .dgr, .tgr, .arm, .tsi, .rs, .tgt, etc.) with codec diagnostics.", true, false,
            Props(("path", "string", "Virtual path to terrain/env asset.")),
            "path"),

        Tool("terrain_edit", "Edit terrain/environment assets (.env, .dgr/.tgr, .arm, .tsi, .rs/.tgt) with validation and lossless save.", false, false,
            Props(("path", "string", "Virtual path to terrain/env asset."), ("action", "string", "Format-specific action (e.g. set_json_path, move_node, set_node_tag, add_node, connect_nodes, set_cell, set_entry, append_line)."), ("key", "string", "Key name."), ("jsonPath", "string", "Dot path for .env."), ("value", null, "Any JSON value for .env (number, boolean, string, array, object, or null)."), ("stringValue", "string", "String value."), ("nodeIndex", "integer", "Node index for .dgr/.tgr."), ("targetNodeIndex", "integer", "Target node index for .dgr/.tgr."), ("x", "integer", "X coordinate."), ("y", "integer", "Y coordinate."), ("tag", "string", "Node tag."), ("row", "integer", "Grid row for .arm."), ("col", "integer", "Grid col for .arm."), ("cellKind", "string", "Cell kind (n/s/o/f) for .arm."), ("tagIndex", "integer", "Dictionary tag index for .arm fill cell."), ("lineIndex", "integer", "Line index for line terrain files."), ("dryRun", "boolean", "Dry-run without writing.")),
            "path", "action"),

        Tool("sqlite_schema", "Inspect read-only SQLite database schema (tables, columns, row counts).", true, false,
            Props(("path", "string", "Virtual path to SQLite database (e.g. world.db or client.db).")),
            "path"),

        Tool("sqlite_query", "Execute a read-only SELECT query against a workspace SQLite database.", true, false,
            Props(("path", "string", "Virtual path to SQLite database."), ("sql", "string", "Read-only SELECT/WITH/EXPLAIN SQL query."), ("limit", "integer", "Max rows to return (default 200).")),
            "path", "sql"),

        Tool("dat_inspect", "Inspect a .datc64/.datcl64 binary table using the embedded PoE 3.29 schema registry.", true, false,
            Props(("path", "string", "Virtual path to .datc64/.datcl64 file."), ("tableName", "string", "Optional table name override."), ("offset", "integer", "Row offset (default 0)."), ("limit", "integer", "Max rows to return (default 50)."), ("filter", "string", "Optional case-insensitive row filter substring.")),
            "path"),

        Tool("obj_resolve_inheritance", "Resolve the full extends inheritance chain for a .ot/.ao/.aoc/.it object template and return the merged effective document and diagnostics.", true, false,
            Props(("path", "string", "Virtual path to .ot/.ao/.aoc/.it file.")),
            "path"),

        Tool("geal_inspect", "Parse and inspect GEAL AST scripts from a .geal file, embedded scripts in .ot/.ao/.it, or raw scriptSource.", true, false,
            Props(("path", "string", "Optional virtual path to .geal or .ot/.ao/.it file."), ("scriptSource", "string", "Optional raw GEAL script body to inspect."))),

        Tool("geal_validate", "Validate GEAL script syntax and AST rules, returning canonical formatted source and diagnostics.", true, false,
            Props(("path", "string", "Optional virtual path to .geal or .ot/.ao/.it file."), ("scriptSource", "string", "Optional raw GEAL script body to validate."))),

        Tool("psg_validate", "Validate a binary v3 .psg passive/atlas skill graph including graph-edge integrity checks.", true, false,
            Props(("path", "string", "Virtual path to .psg file.")),
            "path"),

        Tool("psg_add_node", "Add a node to a .psg passive/atlas skill graph with duplicate-ID validation and lossless binary save (requires --allow-writes).", false, false,
            Props(("path", "string", "Virtual path to .psg file."), ("nodeId", "integer", "Unique node ID to add."), ("groupIndex", "integer", "Zero-based group index."), ("orbit", "integer", "Orbit index (default 0)."), ("orbitIndex", "integer", "Position on orbit (default 0)."), ("dryRun", "boolean", "Dry-run without writing.")),
            "path", "nodeId", "groupIndex"),

        Tool("psg_connect_nodes", "Connect two existing nodes in a .psg passive/atlas skill graph with edge integrity checks (requires --allow-writes).", false, false,
            Props(("path", "string", "Virtual path to .psg file."), ("fromNodeId", "integer", "Source node ID."), ("toNodeId", "integer", "Target node ID."), ("bidirectional", "boolean", "Add edge in both directions (default false)."), ("dryRun", "boolean", "Dry-run without writing.")),
            "path", "fromNodeId", "toNodeId"),

        Tool("mat_inspect", "Inspect a .mat material asset, extracting referenced .fxgraph shaders, .dds textures, and validation diagnostics.", true, false,
            Props(("path", "string", "Virtual path to .mat file.")),
            "path"),

        Tool("fxgraph_inspect", "Inspect and validate a .fxgraph shader graph (nodes, links, shader group, referenced materials/textures, diagnostics).", true, false,
            Props(("path", "string", "Virtual path to .fxgraph file.")),
            "path"),

        Tool("env_inspect", "Inspect a .env environment JSON asset with top-level keys and validation diagnostics.", true, false,
            Props(("path", "string", "Virtual path to .env file.")),
            "path"),

        Tool("env_patch", "Patch or remove a JSON path inside a .env environment asset with UTF-16LE BOM+CRLF validation and undo recording (requires --allow-writes).", false, false,
            Props(("path", "string", "Virtual path to .env file."), ("jsonPath", "string", "Dot-separated JSON path (e.g. fog.density)."), ("value", null, "Any JSON value to set (number, boolean, string, array, object, or null)."), ("stringValue", "string", "String value to set if value is omitted."), ("remove", "boolean", "Remove the key at jsonPath (default false)."), ("dryRun", "boolean", "Dry-run without writing.")),
            "path", "jsonPath"),

        Tool("workspace_diff", "Preview unified diff for staged or committed edits in the active workspace.", true, false,
            Props(("path", "string", "Optional virtual asset path filter."))),

        Tool("workspace_undo", "Undo the most recent committed workspace transaction (requires --allow-writes).", false, false,
            Props()),

        Tool("workspace_redo", "Redo the most recently undone workspace transaction (requires --allow-writes).", false, false,
            Props()),

        Tool("external_tools_status", "Report detected zero-GPL external CLI tools on PATH (blender, vgmstream-cli, ffmpeg, ffprobe) and supported asset workflows.", true, false,
            Props(("toolId", "string", "Optional tool ID filter (blender, vgmstream-cli, ffmpeg, ffprobe)."))),

        Tool("graph_inspect", "Inspect any supported graph asset (.psg, .dgr, .tgr, .fxgraph, .mat) as a unified node/edge/layout document.", true, false,
            Props(("path", "string", "Virtual path to graph asset (.psg, .dgr, .tgr, .fxgraph, .mat).")),
            "path"),

        Tool("graph_edit", "Edit a graph asset (.psg, .dgr, .tgr, .fxgraph, .mat) via unified actions (move_node, add_node, remove_node, connect_edge, disconnect_edge, set_node_property) with codec validation and undo recording (requires --allow-writes).", false, false,
            Props(("path", "string", "Virtual path to graph asset."), ("action", "string", "Action: move_node, add_node, remove_node, connect_edge, disconnect_edge, set_node_property."), ("nodeId", "string", "Source or target node ID."), ("targetNodeId", "string", "Destination node ID for connect_edge/disconnect_edge."), ("nodeType", "string", "Node type for .fxgraph add_node."), ("label", "string", "Optional node label/tag."), ("x", "number", "Node X coordinate."), ("y", "number", "Node Y coordinate."), ("propertyKey", "string", "Property key for set_node_property."), ("propertyValue", "string", "Property value for set_node_property."), ("groupIndex", "integer", "Optional .psg group index."), ("orbit", "integer", "Optional .psg orbit."), ("orbitIndex", "integer", "Optional .psg orbit index."), ("stage", "string", "Optional .fxgraph shader stage."), ("sourcePort", "string", "Optional .fxgraph source variable/port."), ("targetPort", "string", "Optional .fxgraph destination variable/port."), ("bidirectional", "boolean", "Bidirectional edge for .psg connect_edge."), ("dryRun", "boolean", "Dry-run without writing.")),
            "path", "action"),

        Tool("mat_edit", "Edit a .mat material JSON asset (set_property, remove_property, set_graph) with validation and lossless UTF-16LE BOM+CRLF save (requires --allow-writes).", false, false,
            Props(("path", "string", "Virtual path to .mat file."), ("action", "string", "Action: set_property, remove_property, set_graph."), ("jsonPath", "string", "Dot-separated JSON path for set_property/remove_property."), ("value", null, "Any JSON value to set."), ("stringValue", "string", "String value if value is omitted."), ("dryRun", "boolean", "Dry-run without writing.")),
            "path", "action"),

        Tool("sqlite_stage", "Validate and dry-run or apply safe SQL mutations against a workspace SQLite database (apply requires --allow-writes).", false, false,
            Props(("path", "string", "Virtual path to SQLite database."), ("sql", "string", "SQL statements validated against safety denylist."), ("dryRun", "boolean", "Execute against isolated temp copy and roll back (default true).")),
            "path", "sql"),

        Tool("workspace_status", "Return workspace transaction status including staged paths, undo/redo counts, write mode, and recent history.", true, false,
            Props()),

        Tool("workspace_stage", "Stage an in-memory text or binary edit in WorkspaceTransactionLog for unified diff review before commit (requires --allow-writes).", false, false,
            Props(("path", "string", "Virtual asset path."), ("text", "string", "Staged text content."), ("base64", "string", "Staged binary content (base64)."), ("description", "string", "Optional change description.")),
            "path"),

        Tool("workspace_commit", "Atomically commit all staged edits in WorkspaceTransactionLog as a single undoable transaction (requires --allow-writes).", false, false,
            Props(("description", "string", "Optional commit description."))),

        Tool("workspace_discard", "Discard all uncommitted staged edits in WorkspaceTransactionLog without touching disk (requires --allow-writes).", false, false,
            Props()),
    ];

    private static McpToolDefinition Tool(string name, string description, bool readOnly, bool destructive, JsonObject properties, params string[] required)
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

        return new McpToolDefinition(name, description, readOnly, destructive, schema);
    }

    private static JsonObject Props(params (string Name, string? Type, string Description)[] items)
    {
        var obj = new JsonObject();
        foreach ((string name, string? type, string desc) in items)
        {
            var prop = new JsonObject();
            if (!string.IsNullOrEmpty(type))
            {
                prop["type"] = type;
            }

            prop["description"] = desc;
            obj[name] = prop;
        }
        return obj;
    }
}
