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
            Props(("query", "string", "Search substring or regex pattern."), ("prefix", "string", "Optional virtual path prefix."), ("extension", "string", "Optional extension filter."), ("limit", "integer", "Max hits (default 100)."), ("searchContent", "boolean", "Search inside workspace text files (default false)."), ("useRegex", "boolean", "Interpret query as a .NET regex pattern (default false)."), ("caseSensitive", "boolean", "Match case when searching contents (default false)."), ("includeStock", "boolean", "Include stock bundle text files (default false).")),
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
            Props(("path", "string", "Virtual path to .ui file."), ("action", "string", "Edit action: set_property, remove_property, add_control, remove_control, set_const."), ("controlId", "string", "Target control id."), ("controlType", "string", "Control type for add_control."), ("parentControlId", "string", "Optional parent control id for add_control."), ("key", "string", "Property name."), ("value", "string", "Property or const value."), ("constName", "string", "Constant name for set_const."), ("force", "boolean", "Allow deleting a root control."), ("dryRun", "boolean", "Dry-run without writing.")),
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

        Tool("dat_edit_cell", "Validate and edit a single scalar cell in a .datc64/.datcl64 binary table with round-trip verification and undo recording (requires --allow-writes).", false, false,
            Props(("path", "string", "Virtual path to .datc64/.datcl64 file."), ("rowIndex", "integer", "Zero-based row index."), ("columnName", "string", "Target column name."), ("value", "string", "New cell value as string (null or empty where permitted)."), ("tableName", "string", "Optional table name override."), ("dryRun", "boolean", "Validate and preview diff without writing (default false).")),
            "path", "rowIndex", "columnName"),

        Tool("passive_skill_edit", "Edit a passive skill's name and up to 5 stat slots in Data/PassiveSkills.datc64 with round-trip verification and undo recording (requires --allow-writes).", false, false,
            new JsonObject
            {
                ["passiveSkillGraphId"] = Prop("integer", "PassiveSkillGraphId (1..65535) identifying the passive node."),
                ["name"] = Prop("string", "Display name for the passive skill."),
                ["stats"] = ArrayProp("List of stat entries ({ statId, value }) to assign to the passive skill.", new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = Props(("statId", "string", "Stat ID from Stats.datc64."), ("value", "integer", "Integer stat value.")),
                    ["required"] = new JsonArray("statId", "value"),
                }),
                ["dryRun"] = Prop("boolean", "Validate and preview diff without writing (default false)."),
            },
            "passiveSkillGraphId", "name", "stats"),

        Tool("workspace_batch_edit", "Atomically apply multiple file edits in a single undoable transaction, or preview combined semantic diff and reload impact in dryRun plan mode (requires --allow-writes when dryRun is false).", false, false,
            new JsonObject
            {
                ["edits"] = ArrayProp("Ordered list of file edits to validate and apply atomically.", new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = Props(
                        ("path", "string", "Virtual asset path."),
                        ("text", "string", "Full replacement text."),
                        ("base64", "string", "Full replacement binary bytes (base64)."),
                        ("find", "string", "Exact substring to replace in existing text."),
                        ("replace", "string", "Replacement substring.")),
                    ["required"] = new JsonArray("path"),
                }),
                ["description"] = Prop("string", "Optional transaction description."),
                ["dryRun"] = Prop("boolean", "Plan mode: validate all edits and return combined semantic diff + reloadImpact without writing (default false)."),
            },
            "edits"),

        Tool("workspace_snapshot_create", "Capture all current workspace override files into a named snapshot under .le-editor-snapshots/ (requires --allow-writes).", false, false,
            Props(("name", "string", "Snapshot name."), ("description", "string", "Optional snapshot description.")),
            "name"),

        Tool("workspace_snapshot_list", "List all saved workspace snapshots.", true, false,
            Props()),

        Tool("workspace_snapshot_restore", "Restore a saved workspace snapshot after taking an automatic safety snapshot of current overrides (requires --allow-writes).", false, true,
            Props(("snapshotIdOrName", "string", "Snapshot ID or name to restore.")),
            "snapshotIdOrName"),

        Tool("workspace_snapshot_delete", "Delete a saved workspace snapshot by ID or name (requires --allow-writes).", false, true,
            Props(("snapshotIdOrName", "string", "Snapshot ID or name to delete.")),
            "snapshotIdOrName"),

        Tool("workspace_reset_all", "Reset all workspace override files to stock defaults (with automatic safety backup snapshot and optional server DB restore; requires --allow-writes).", false, true,
            Props(("serverDbPath", "string", "Optional server SQLite DB path (client.db) to also restore stock passive rows/graphs."))),

        Tool("workspace_changes_summary", "Build a human-readable summary of all modified workspace files vs stock Bundles2 including reload impact.", true, false,
            Props()),

        Tool("revisions_list", "List persistent per-file revision history snapshots for a virtual asset path.", true, false,
            Props(("path", "string", "Virtual asset path.")),
            "path"),

        Tool("revisions_restore", "Restore a previous persistent revision of a virtual asset path (taking a pre-restore backup; requires --allow-writes).", false, false,
            Props(("path", "string", "Virtual asset path."), ("revisionId", "string", "Revision ID to restore.")),
            "path", "revisionId"),

        Tool("asset_reset_to_stock", "Reset a single workspace override back to its stock Bundles2 version (recording a backup revision; requires --allow-writes).", false, true,
            Props(("path", "string", "Virtual asset path."), ("allowDeleteWorkspaceOnly", "boolean", "Allow deleting a workspace-only file with no stock counterpart (default false).")),
            "path"),

        Tool("mod_package", "Run preflight validation and package workspace overrides into a LocalExile mod folder and optional .zip with mod.json and .datpatch.json (requires --allow-writes).", false, false,
            Props(
                ("id", "string", "Unique mod identifier."),
                ("outputDirectory", "string", "Target output directory path."),
                ("name", "string", "Optional display name (defaults to id)."),
                ("version", "string", "Optional semver version (default 1.0.0)."),
                ("author", "string", "Optional author name (default Modder)."),
                ("description", "string", "Optional mod description."),
                ("minClientVersion", "string", "Optional minimum client version (default 0.5.0)."),
                ("createZip", "boolean", "Also emit a distributable .zip archive (default false)."),
                ("convertDatToPatchJson", "boolean", "Convert modified .datc64 tables into minimal .datpatch.json patches (default true)."),
                ("serverDbPath", "string", "Optional server DB path to include in preflight validation.")),
            "id", "outputDirectory"),

        Tool("dat_patch_export", "Export minimal LECE .datpatch.json diff for one modified .datc64 table (when path is set) or all modified workspace tables.", true, false,
            Props(("path", "string", "Optional virtual path to a specific modified .datc64 table."), ("modId", "string", "Mod ID for the exported patch document (default workspace-mod)."))),

        Tool("mod_conflicts", "Analyze workspace overrides for conflicts against another mod folder and/or drift against stock Bundles2.", true, false,
            Props(("otherModFolder", "string", "Optional path to another mod folder to compare against."))),

        Tool("asset_find_usages", "Search cross-references for a stat ID, passive skill ID/graph ID, base item ID, or asset path across .datc64, .psg, and text assets.", true, false,
            Props(("query", "string", "Stat ID, passive ID, item ID, or asset path to search for."), ("includeStock", "boolean", "Also scan stock Bundles2 tables and assets (default true)."), ("maxResults", "integer", "Max usage hits to return (default 200).")),
            "query"),

        Tool("workspace_preflight", "Validate all workspace override files with their codecs, PSG<->PassiveSkills cross-checks, and optional server DB quick_check; optionally revert broken overrides.", true, false,
            Props(("serverDbPath", "string", "Optional server SQLite DB path to verify with PRAGMA quick_check."), ("revertBroken", "boolean", "Revert broken workspace overrides to stock (requires --allow-writes, default false)."))),

        Tool("server_passive_sync", "Synchronize edited passive skill effects and/or a .psg graph into a LocalExile server SQLite database (client.db) with automatic stock backup (requires --allow-writes).", false, false,
            Props(
                ("serverDbPath", "string", "Path to server SQLite database (client.db / game.db)."),
                ("mode", "string", "Sync mode: passive, graph, or both (auto-detected if omitted)."),
                ("passiveSkillGraphId", "integer", "PassiveSkillGraphId to sync from Data/PassiveSkills.datc64."),
                ("psgPath", "string", "Virtual path to .psg graph to sync (e.g. metadata/passiveskillgraph.psg)."),
                ("allowInsert", "boolean", "Allow inserting a new PassiveSkills row if missing in server DB (default false).")),
            "serverDbPath"),

        Tool("server_passive_restore", "Restore backed-up stock PassiveSkills rows and/or passive graphs in a server SQLite database (requires --allow-writes).", false, true,
            Props(
                ("serverDbPath", "string", "Path to server SQLite database (client.db / game.db)."),
                ("scope", "string", "Restore scope: all, rows, graphs, or graph (default all)."),
                ("psgPath", "string", "Virtual path to .psg graph when scope is 'graph'.")),
            "serverDbPath"),

        Tool("workspace_reload_impact", "Classify modified workspace files (or explicit paths) into Hot-Reloadable, Client Restart, or Server Restart impact.", true, false,
            new JsonObject
            {
                ["paths"] = ArrayProp("Optional list of virtual asset paths to classify. If omitted, classifies all current workspace override files.", new JsonObject { ["type"] = "string" }),
            }),

        Tool("stat_descriptions_search", "Search PoE stats by plain-English stat description text or internal Stats.Id.", true, false,
            Props(("query", "string", "Search query matching English stat descriptions or stat IDs."), ("limit", "integer", "Max results to return (default 50)."))),

        Tool("stat_descriptions_format", "Format one or more (statId, value) pairs into authentic PoE English tooltip lines.", true, false,
            new JsonObject
            {
                ["statId"] = Prop("string", "Single stat ID to format (used when 'stats' is omitted)."),
                ["value"] = Prop("integer", "Integer value for single statId (default 0)."),
                ["stats"] = ArrayProp("Optional array of { statId, value } pairs to format together (combines multi-stat descriptions).", new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = Props(("statId", "string", "Stat ID."), ("value", "integer", "Integer stat value.")),
                    ["required"] = new JsonArray("statId", "value"),
                }),
            }),

        Tool("sandbox_recipe_run", "Execute a validated starter modding recipe (create_custom_keystone, buff_passive_skill, swap_loading_screen; requires --allow-writes).", false, false,
            Props(
                ("recipe", "string", "Recipe ID: create_custom_keystone, buff_passive_skill, or swap_loading_screen."),
                ("name", "string", "Keystone name (create_custom_keystone)."),
                ("statId", "string", "Stat ID from Stats.datc64 (create_custom_keystone)."),
                ("statValue", "integer", "Stat value (create_custom_keystone)."),
                ("psgPath", "string", "Target .psg path (default metadata/passiveskillgraph.psg)."),
                ("groupX", "number", "Optional group X coordinate (create_custom_keystone)."),
                ("groupY", "number", "Optional group Y coordinate (create_custom_keystone)."),
                ("connectToNodeId", "integer", "Optional existing node ID to connect to (create_custom_keystone)."),
                ("passiveSkillGraphId", "integer", "Target PassiveSkillGraphId (buff_passive_skill)."),
                ("multiplier", "number", "Stat value multiplier (buff_passive_skill, default 1.0)."),
                ("flatBonus", "integer", "Flat bonus added to each stat (buff_passive_skill, default 0)."),
                ("extraStatId", "string", "Optional extra stat ID to append (buff_passive_skill)."),
                ("extraStatValue", "integer", "Value for extraStatId (buff_passive_skill, default 0)."),
                ("targetVirtualPath", "string", "Target DDS path (swap_loading_screen)."),
                ("imageBase64", "string", "Optional replacement image bytes in base64 (swap_loading_screen)."),
                ("modName", "string", "Optional mod name metadata (swap_loading_screen)."),
                ("notes", "string", "Optional notes metadata (swap_loading_screen)."),
                ("serverDbPath", "string", "Optional server DB path to sync passive/graph changes.")),
            "recipe"),
    ];

    private static readonly Lazy<Dictionary<string, McpToolDefinition>> ByName = new(
        () => All.ToDictionary(static t => t.Name, StringComparer.Ordinal));

    public static bool TryGet(string name, out McpToolDefinition definition)
        => ByName.Value.TryGetValue(name, out definition!);

    private static JsonObject Prop(string? type, string description)
    {
        var prop = new JsonObject();
        if (!string.IsNullOrEmpty(type))
        {
            prop["type"] = type;
        }

        prop["description"] = description;
        return prop;
    }

    private static JsonObject ArrayProp(string description, JsonObject itemSchema) => new()
    {
        ["type"] = "array",
        ["description"] = description,
        ["items"] = itemSchema,
    };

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
