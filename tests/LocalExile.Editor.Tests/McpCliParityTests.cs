using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.Cli;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using LocalExile.Editor.Mcp;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalExile.Editor.Tests;

/// <summary>
/// Comprehensive unit and integration tests for Workstream C:
/// full MCP parity (all 23 new tools + reloadImpact on mutations) and
/// full CLI parity (all 17 domain subcommands + standardized flags + deterministic exit codes).
/// </summary>
public sealed class McpCliParityTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _workspaceDir;
    private readonly string _cliDllPath;

    public McpCliParityTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "le-editor-ws-c-tests-" + Guid.NewGuid().ToString("N"));
        _workspaceDir = Path.Combine(_rootDir, "workspace");
        Directory.CreateDirectory(_workspaceDir);

        _cliDllPath = Path.Combine(AppContext.BaseDirectory, "le-editor.dll");
        Assert.True(File.Exists(_cliDllPath), $"Expected le-editor.dll at '{_cliDllPath}'.");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_rootDir))
        {
            try { Directory.Delete(_rootDir, recursive: true); } catch { /* ignore */ }
        }
    }

    // =========================================================================
    // 1. MCP Catalog, Schemas, and Read-Only Enforcement
    // =========================================================================

    [Fact]
    public void Mcp_All23NewTools_CatalogSchemasAndReadOnlyProtection()
    {
        string[] newTools =
        [
            "dat_edit_cell",
            "passive_skill_edit",
            "workspace_batch_edit",
            "workspace_snapshot_create",
            "workspace_snapshot_list",
            "workspace_snapshot_restore",
            "workspace_snapshot_delete",
            "workspace_reset_all",
            "workspace_changes_summary",
            "revisions_list",
            "revisions_restore",
            "asset_reset_to_stock",
            "mod_package",
            "dat_patch_export",
            "mod_conflicts",
            "asset_find_usages",
            "workspace_preflight",
            "server_passive_sync",
            "server_passive_restore",
            "workspace_reload_impact",
            "stat_descriptions_search",
            "stat_descriptions_format",
            "sandbox_recipe_run",
        ];

        Assert.Equal(64, McpToolCatalog.All.Count);
        foreach (string name in newTools)
        {
            Assert.True(McpToolCatalog.TryGet(name, out McpToolDefinition def), $"Missing MCP tool '{name}' in catalog.");
            Assert.False(string.IsNullOrWhiteSpace(def.Description));
            Assert.Equal("object", def.InputSchema["type"]?.GetValue<string>());
        }

        SeedRichWorkspace(_workspaceDir);
        using var roWs = new EditorWorkspace(_workspaceDir, allowWrites: false);
        using var roAssets = new AssetService(roWs);
        var roServer = new McpServer(roAssets);

        // tools/list returns all 64 tools
        JsonObject listResp = SendRpc(roServer, 1, "tools/list", new JsonObject());
        Assert.Equal(64, listResp["result"]!["tools"]!.AsArray().Count);

        // Mutating tools must reject in read-only mode with ERR_READ_ONLY_MODE
        (string Tool, JsonObject Args)[] mutatingCalls =
        [
            ("dat_edit_cell", new JsonObject { ["path"] = DataTableService.PassiveSkillsDatPath, ["rowIndex"] = 0, ["columnName"] = "Name", ["value"] = "Blocked" }),
            ("passive_skill_edit", new JsonObject { ["passiveSkillGraphId"] = 100, ["name"] = "Blocked", ["stats"] = new JsonArray { new JsonObject { ["statId"] = "base_maximum_life", ["value"] = 25 } } }),
            ("workspace_batch_edit", new JsonObject { ["edits"] = new JsonArray { new JsonObject { ["path"] = "monster.ot", ["find"] = "life = 100", ["replace"] = "life = 200" } } }),
            ("workspace_snapshot_create", new JsonObject { ["name"] = "snap1" }),
            ("workspace_snapshot_restore", new JsonObject { ["snapshotIdOrName"] = "snap1" }),
            ("workspace_snapshot_delete", new JsonObject { ["snapshotIdOrName"] = "snap1" }),
            ("workspace_reset_all", new JsonObject()),
            ("revisions_restore", new JsonObject { ["path"] = "monster.ot", ["revisionId"] = "rev1" }),
            ("asset_reset_to_stock", new JsonObject { ["path"] = "monster.ot" }),
            ("mod_package", new JsonObject { ["id"] = "test-mod", ["outputDirectory"] = Path.Combine(_rootDir, "out") }),
            ("workspace_preflight", new JsonObject { ["revertBroken"] = true }),
            ("server_passive_sync", new JsonObject { ["serverDbPath"] = Path.Combine(_rootDir, "client.db"), ["passiveSkillGraphId"] = 100 }),
            ("server_passive_restore", new JsonObject { ["serverDbPath"] = Path.Combine(_rootDir, "client.db") }),
            ("sandbox_recipe_run", new JsonObject { ["recipe"] = "swap_loading_screen" }),
        ];

        foreach ((string tool, JsonObject args) in mutatingCalls)
        {
            JsonObject res = CallToolRaw(roServer, tool, args, out bool isError);
            Assert.True(isError, $"Expected read-only rejection for '{tool}'.");
            Assert.Equal(EditorErrorCodes.ReadOnlyMode, res["errorCode"]?.GetValue<string>());
        }
    }

    // =========================================================================
    // 2. MCP dat_edit_cell, passive_skill_edit, and reloadImpact on mutations
    // =========================================================================

    [Fact]
    public void Mcp_DatEditCell_PassiveSkillEdit_AndReloadImpact()
    {
        SeedRichWorkspace(_workspaceDir);
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var server = new McpServer(assets);

        // dat_edit_cell dry-run
        JsonObject dryEdit = CallToolOk(server, "dat_edit_cell", new JsonObject
        {
            ["path"] = DataTableService.PassiveSkillsDatPath,
            ["rowIndex"] = 0,
            ["columnName"] = "Name",
            ["value"] = "Arcane Mastery",
            ["dryRun"] = true,
        });
        Assert.True(dryEdit["dryRun"]!.GetValue<bool>());
        Assert.Equal("Arcane Mastery", dryEdit["data"]!["afterValue"]!.GetValue<string>());
        Assert.True(dryEdit["reloadImpact"]!["requiresClientRestart"]!.GetValue<bool>());

        // dat_edit_cell apply
        JsonObject applyEdit = CallToolOk(server, "dat_edit_cell", new JsonObject
        {
            ["path"] = DataTableService.PassiveSkillsDatPath,
            ["rowIndex"] = 0,
            ["columnName"] = "Name",
            ["value"] = "Arcane Mastery",
        });
        Assert.False(applyEdit["dryRun"]!.GetValue<bool>());
        Assert.True(applyEdit["reloadImpact"]!["requiresClientRestart"]!.GetValue<bool>());
        Assert.Equal("Arcane Mastery", assets.Data.GetPassiveSkillEffect(100)!.Name);

        // passive_skill_edit apply
        JsonObject passiveEdit = CallToolOk(server, "passive_skill_edit", new JsonObject
        {
            ["passiveSkillGraphId"] = 100,
            ["name"] = "Hyper Arcane",
            ["stats"] = new JsonArray
            {
                new JsonObject { ["statId"] = "spell_damage_+%", ["value"] = 55 },
                new JsonObject { ["statId"] = "base_maximum_life", ["value"] = 30 },
            },
        });
        Assert.Equal("Hyper Arcane", passiveEdit["data"]!["name"]!.GetValue<string>());
        Assert.Equal(2, passiveEdit["data"]!["stats"]!.AsArray().Count);
        Assert.True(passiveEdit["reloadImpact"]!["requiresClientRestart"]!.GetValue<bool>());

        // Mutating hot-reloadable asset (.ot) reports hot-reloadable reloadImpact
        JsonObject otEdit = CallToolOk(server, "obj_edit", new JsonObject
        {
            ["path"] = "monster.ot",
            ["action"] = "set_key",
            ["section"] = "Base",
            ["key"] = "life",
            ["value"] = "333",
        });
        Assert.False(otEdit["reloadImpact"]!["requiresClientRestart"]!.GetValue<bool>());
        Assert.Equal(1, otEdit["reloadImpact"]!["hotReloadableCount"]!.GetValue<int>());
    }

    // =========================================================================
    // 3. MCP workspace_batch_edit (plan mode, rollback, atomic commit + undo)
    // =========================================================================

    [Fact]
    public void Mcp_WorkspaceBatchEdit_DryRunPlanAtomicCommitFailureRollbackAndUndo()
    {
        SeedRichWorkspace(_workspaceDir);
        byte[] origOt = File.ReadAllBytes(Path.Combine(_workspaceDir, "monster.ot"));
        byte[] origEnv = File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.env"));

        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var server = new McpServer(assets);

        JsonArray validEdits =
        [
            new JsonObject { ["path"] = "monster.ot", ["find"] = "life = 100", ["replace"] = "life = 500" },
            new JsonObject { ["path"] = "zone.env", ["text"] = "{\"fog\":{\"density\":0.42}}" },
        ];

        // 1. Dry-run plan mode: combined diff + reloadImpact, disk untouched
        JsonObject plan = CallToolOk(server, "workspace_batch_edit", new JsonObject
        {
            ["edits"] = validEdits.DeepClone(),
            ["description"] = "plan_test",
            ["dryRun"] = true,
        });
        Assert.True(plan["dryRun"]!.GetValue<bool>());
        Assert.Equal(2, plan["data"]!["fileCount"]!.GetValue<int>());
        Assert.NotNull(plan["diff"]);
        Assert.True(plan["diff"]!["changes"]!.AsArray().Count >= 2);
        Assert.Equal(2, plan["reloadImpact"]!["hotReloadableCount"]!.GetValue<int>());
        Assert.Equal(origOt, File.ReadAllBytes(Path.Combine(_workspaceDir, "monster.ot")));
        Assert.Equal(origEnv, File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.env")));

        // 2. Partial failure (second edit has invalid .ui rgba() syntax) -> zero files written!
        JsonObject failedBatch = CallToolRaw(server, "workspace_batch_edit", new JsonObject
        {
            ["edits"] = new JsonArray
            {
                new JsonObject { ["path"] = "monster.ot", ["find"] = "life = 100", ["replace"] = "life = 999" },
                new JsonObject { ["path"] = "hud.ui", ["text"] = "<LAYOUT>\nbegin Standard::Frame\n\tid = \"Bad\";\n\tbackground_colour = rgba(1,2,3,4);\nend\n" },
            },
        }, out bool failedIsErr);
        Assert.True(failedIsErr);
        Assert.Equal(EditorErrorCodes.ValidationFailed, failedBatch["errorCode"]?.GetValue<string>());
        Assert.Equal(origOt, File.ReadAllBytes(Path.Combine(_workspaceDir, "monster.ot")));

        // 3. Atomic commit of both valid files in a single transaction
        JsonObject committed = CallToolOk(server, "workspace_batch_edit", new JsonObject
        {
            ["edits"] = validEdits.DeepClone(),
            ["description"] = "atomic_pair",
            ["dryRun"] = false,
        });
        Assert.False(committed["dryRun"]!.GetValue<bool>());
        Assert.False(string.IsNullOrWhiteSpace(committed["transactionId"]?.GetValue<string>()));
        Assert.Equal(2, committed["mutated"]!.AsArray().Count);
        Assert.Contains("life = 500", AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(_workspaceDir, "monster.ot"))));
        Assert.Contains("0.42", AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.env"))));

        // 4. Single workspace_undo reverts BOTH files atomically!
        JsonObject undone = CallToolOk(server, "workspace_undo", new JsonObject());
        Assert.Equal(2, undone["data"]!["restoredPaths"]!.AsArray().Count);
        Assert.Equal(origOt, File.ReadAllBytes(Path.Combine(_workspaceDir, "monster.ot")));
        Assert.Equal(origEnv, File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.env")));

        // 5. Conflict when uncommitted staged edits exist
        CallToolOk(server, "workspace_stage", new JsonObject { ["path"] = "zone.env", ["text"] = "{\"fog\":{\"density\":0.9}}" });
        JsonObject conflict = CallToolRaw(server, "workspace_batch_edit", new JsonObject { ["edits"] = validEdits.DeepClone() }, out bool conflictErr);
        Assert.True(conflictErr);
        Assert.Equal(EditorErrorCodes.Conflict, conflict["errorCode"]?.GetValue<string>());
    }

    // =========================================================================
    // 4. MCP Snapshots, Changes Summary, Revisions, and Stock Reset
    // =========================================================================

    [Fact]
    public void Mcp_Snapshots_Revisions_AndResetToStock_FullLifecycle()
    {
        using var stock = CreateStockArchive();
        SeedRichWorkspace(_workspaceDir);

        using var ws = new EditorWorkspace(_workspaceDir, stock, allowWrites: true);
        using var assets = new AssetService(ws);
        var server = new McpServer(assets);

        // Edit monster.ot -> creates revision
        CallToolOk(server, "obj_edit", new JsonObject
        {
            ["path"] = "monster.ot",
            ["action"] = "set_key",
            ["section"] = "Base",
            ["key"] = "life",
            ["value"] = "444",
        });

        // Create snapshot
        JsonObject snap = CallToolOk(server, "workspace_snapshot_create", new JsonObject
        {
            ["name"] = "before-v2",
            ["description"] = "Checkpoint with life=444",
        });
        string snapId = snap["data"]!["id"]!.GetValue<string>();

        // List snapshots
        JsonObject snaps = CallToolOk(server, "workspace_snapshot_list", new JsonObject());
        Assert.Contains(snaps["data"]!.AsArray(), n => n!["id"]!.GetValue<string>() == snapId);

        // Changes summary
        JsonObject summary = CallToolOk(server, "workspace_changes_summary", new JsonObject());
        Assert.True(summary["data"]!["totalModifiedFiles"]!.GetValue<int>() >= 1);

        // Edit monster.ot again -> life=888
        CallToolOk(server, "obj_edit", new JsonObject
        {
            ["path"] = "monster.ot",
            ["action"] = "set_key",
            ["section"] = "Base",
            ["key"] = "life",
            ["value"] = "888",
        });

        // revisions_list & revisions_restore
        JsonObject revs = CallToolOk(server, "revisions_list", new JsonObject { ["path"] = "monster.ot" });
        JsonArray revArr = revs["data"]!.AsArray();
        Assert.True(revArr.Count >= 2);
        string oldestRevId = revArr[^1]!["id"]!.GetValue<string>();
        JsonObject restoredRev = CallToolOk(server, "revisions_restore", new JsonObject
        {
            ["path"] = "monster.ot",
            ["revisionId"] = oldestRevId,
        });
        Assert.Equal(oldestRevId, restoredRev["data"]!["restoredRevisionId"]!.GetValue<string>());

        // Restore snapshot back to life=444
        JsonObject snapRestore = CallToolOk(server, "workspace_snapshot_restore", new JsonObject
        {
            ["snapshotIdOrName"] = snapId,
        });
        Assert.Equal(snapId, snapRestore["data"]!["restoredSnapshotId"]!.GetValue<string>());
        Assert.Contains("life = 444", AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(_workspaceDir, "monster.ot"))));

        // Delete snapshot
        JsonObject snapDel = CallToolOk(server, "workspace_snapshot_delete", new JsonObject
        {
            ["snapshotIdOrName"] = snapId,
        });
        Assert.True(snapDel["data"]!["deleted"]!.GetValue<bool>());

        // asset_reset_to_stock
        JsonObject resetOne = CallToolOk(server, "asset_reset_to_stock", new JsonObject
        {
            ["path"] = "monster.ot",
        });
        Assert.True(resetOne["data"]!["resetPerformed"]!.GetValue<bool>());
        Assert.False(File.Exists(Path.Combine(_workspaceDir, "monster.ot")));

        // workspace_reset_all
        JsonObject resetAll = CallToolOk(server, "workspace_reset_all", new JsonObject());
        Assert.True(resetAll["data"]!["filesReset"]!.GetValue<int>() >= 1);
    }

    // =========================================================================
    // 5. MCP Mod Packager, Dat Patch Export, Conflicts, Usages, Preflight
    // =========================================================================

    [Fact]
    public void Mcp_ModPackager_DatPatchExport_ModConflicts_Usages_AndPreflight()
    {
        using var stock = CreateStockArchive();
        SeedRichWorkspace(_workspaceDir);

        using var ws = new EditorWorkspace(_workspaceDir, stock, allowWrites: true);
        using var assets = new AssetService(ws);
        var server = new McpServer(assets);

        // Mutate PassiveSkills.datc64 so dat_patch_export produces a real diff against stock
        CallToolOk(server, "dat_edit_cell", new JsonObject
        {
            ["path"] = DataTableService.PassiveSkillsDatPath,
            ["rowIndex"] = 0,
            ["columnName"] = "Name",
            ["value"] = "Modded Notable",
        });

        // dat_patch_export (single table)
        JsonObject singlePatch = CallToolOk(server, "dat_patch_export", new JsonObject
        {
            ["path"] = DataTableService.PassiveSkillsDatPath,
            ["modId"] = "ws-c-mod",
        });
        Assert.Equal(1, singlePatch["data"]!["modifiedRowCount"]!.GetValue<int>());
        Assert.Contains("Modded Notable", singlePatch["data"]!["json"]!.GetValue<string>());

        // dat_patch_export (all tables)
        JsonObject bundlePatch = CallToolOk(server, "dat_patch_export", new JsonObject { ["modId"] = "ws-c-mod" });
        Assert.True(bundlePatch["data"]!["tableCount"]!.GetValue<int>() >= 1);

        // mod_package (folder + zip)
        string outDir = Path.Combine(_rootDir, "mod-out");
        JsonObject pkg = CallToolOk(server, "mod_package", new JsonObject
        {
            ["id"] = "ws-c-mod",
            ["name"] = "WS-C Test Mod",
            ["outputDirectory"] = outDir,
            ["createZip"] = true,
        });
        Assert.True(File.Exists(pkg["data"]!["zipFilePath"]!.GetValue<string>()));

        // mod_conflicts against another mod folder with colliding monster.ot
        string otherMod = Path.Combine(_rootDir, "other-mod");
        Directory.CreateDirectory(otherMod);
        File.WriteAllBytes(Path.Combine(otherMod, "monster.ot"), AssetTextEncoding.EncodeUtf16LeCrlf("version 2\nBase\n{\n\tlife = 9999\n}\n", true));
        JsonObject conflicts = CallToolOk(server, "mod_conflicts", new JsonObject { ["otherModFolder"] = otherMod });
        Assert.True(conflicts["data"]!["conflictCount"]!.GetValue<int>() >= 1);

        // asset_find_usages
        JsonObject usages = CallToolOk(server, "asset_find_usages", new JsonObject
        {
            ["query"] = "spell_damage_+%",
            ["includeStock"] = true,
        });
        Assert.True(usages["data"]!["hits"]!.AsArray().Count >= 1);

        // workspace_preflight clean
        JsonObject preflightOk = CallToolOk(server, "workspace_preflight", new JsonObject());
        Assert.True(preflightOk["data"]!["ok"]!.GetValue<bool>());

        // Break hud.ui and verify workspace_preflight catches & reverts it
        File.WriteAllBytes(
            Path.Combine(_workspaceDir, "hud.ui"),
            AssetTextEncoding.EncodeUtf16LeCrlf("<LAYOUT>\nbegin Standard::Frame\n\tid = \"Bad\";\n\tbackground_colour = rgba(1,2,3,4);\nend\n", true));

        JsonObject preflightBroken = CallToolOk(server, "workspace_preflight", new JsonObject());
        Assert.False(preflightBroken["data"]!["ok"]!.GetValue<bool>());

        JsonObject preflightReverted = CallToolOk(server, "workspace_preflight", new JsonObject { ["revertBroken"] = true });
        Assert.Contains("hud.ui", preflightReverted["data"]!["revertedPaths"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.True(preflightReverted["data"]!["after"]!["ok"]!.GetValue<bool>());
    }

    // =========================================================================
    // 6. MCP server_passive_sync & server_passive_restore
    // =========================================================================

    [Fact]
    public void Mcp_ServerPassiveSync_AndRestore_WithRealSqliteDb()
    {
        SeedRichWorkspace(_workspaceDir);
        string dbPath = Path.Combine(_rootDir, "client.db");
        CreateTestServerDb(dbPath);

        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var server = new McpServer(assets);

        // Sync passive effect + graph
        JsonObject synced = CallToolOk(server, "server_passive_sync", new JsonObject
        {
            ["serverDbPath"] = dbPath,
            ["mode"] = "both",
            ["passiveSkillGraphId"] = 100,
            ["psgPath"] = "metadata/passiveskillgraph.psg",
        });
        Assert.True(synced["data"]!["passiveResult"]!["synced"]!.GetValue<bool>());
        Assert.True(synced["data"]!["graphResult"]!["synced"]!.GetValue<bool>());
        Assert.True(synced["reloadImpact"]!["requiresServerRestart"]!.GetValue<bool>());

        // Restore all
        JsonObject restored = CallToolOk(server, "server_passive_restore", new JsonObject
        {
            ["serverDbPath"] = dbPath,
            ["scope"] = "all",
        });
        Assert.True(restored["data"]!["rowsResult"]!["restored"]!.GetValue<bool>());
        Assert.True(restored["reloadImpact"]!["requiresServerRestart"]!.GetValue<bool>());
    }

    // =========================================================================
    // 7. MCP workspace_reload_impact, stat_descriptions_*, sandbox_recipe_run
    // =========================================================================

    [Fact]
    public void Mcp_ReloadImpact_StatDescriptions_AndSandboxRecipes()
    {
        SeedRichWorkspace(_workspaceDir);
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var server = new McpServer(assets);

        // workspace_reload_impact with explicit paths
        JsonObject impact = CallToolOk(server, "workspace_reload_impact", new JsonObject
        {
            ["paths"] = new JsonArray("monster.ot", "metadata/passiveskillgraph.psg", "data/client.db"),
        });
        Assert.Equal(1, impact["data"]!["summary"]!["hotReloadableCount"]!.GetValue<int>());
        Assert.Equal(1, impact["data"]!["summary"]!["clientRestartCount"]!.GetValue<int>());
        Assert.Equal(1, impact["data"]!["summary"]!["serverRestartCount"]!.GetValue<int>());

        // stat_descriptions_search
        JsonObject statSearch = CallToolOk(server, "stat_descriptions_search", new JsonObject
        {
            ["query"] = "spell",
            ["limit"] = 10,
        });
        Assert.Contains(statSearch["data"]!.AsArray(), n => n!["statId"]!.GetValue<string>() == "spell_damage_+%");

        // stat_descriptions_format (single + multi)
        JsonObject fmtSingle = CallToolOk(server, "stat_descriptions_format", new JsonObject
        {
            ["statId"] = "base_maximum_life",
            ["value"] = 50,
        });
        Assert.False(string.IsNullOrWhiteSpace(fmtSingle["data"]!["line"]!.GetValue<string>()));

        JsonObject fmtMulti = CallToolOk(server, "stat_descriptions_format", new JsonObject
        {
            ["stats"] = new JsonArray
            {
                new JsonObject { ["statId"] = "spell_damage_+%", ["value"] = 20 },
                new JsonObject { ["statId"] = "base_maximum_life", ["value"] = 40 },
            },
        });
        Assert.Equal(2, fmtMulti["data"]!["lines"]!.AsArray().Count);

        // sandbox_recipe_run: create_custom_keystone
        JsonObject keystone = CallToolOk(server, "sandbox_recipe_run", new JsonObject
        {
            ["recipe"] = "create_custom_keystone",
            ["name"] = "WS-C Keystone",
            ["statId"] = "base_maximum_life",
            ["statValue"] = 100,
        });
        Assert.True(keystone["data"]!["allocatedPassiveSkillGraphId"]!.GetValue<uint>() > 0);

        // sandbox_recipe_run: buff_passive_skill
        JsonObject buff = CallToolOk(server, "sandbox_recipe_run", new JsonObject
        {
            ["recipe"] = "buff_passive_skill",
            ["passiveSkillGraphId"] = 100,
            ["multiplier"] = 2.0,
        });
        Assert.True(buff["data"]!["ok"]!.GetValue<bool>());

        // sandbox_recipe_run: swap_loading_screen
        JsonObject screen = CallToolOk(server, "sandbox_recipe_run", new JsonObject
        {
            ["recipe"] = "swap_loading_screen",
            ["modName"] = "CustomScreen",
        });
        Assert.True(screen["data"]!["ok"]!.GetValue<bool>());
    }

    // =========================================================================
    // 8. CLI Domain Subcommands, Standardized Flags & Deterministic Exit Codes
    // =========================================================================

    [Fact]
    public async Task Cli_AllDomainSubcommands_FlagsAndDeterministicExitCodes()
    {
        SeedRichWorkspace(_workspaceDir);
        string dbPath = Path.Combine(_rootDir, "client.db");
        CreateTestServerDb(dbPath);
        string wsSqlite = Path.Combine(_workspaceDir, "world.db");
        File.Copy(dbPath, wsSqlite);

        // psg inspect & validate & edit
        CliRunResult psgInspect = await RunCliAsync($"psg inspect metadata/passiveskillgraph.psg --workspace \"{_workspaceDir}\" --json");
        Assert.Equal(CliExitCodes.Ok, psgInspect.ExitCode);
        Assert.True(ParseJson(psgInspect.Stdout)["data"]!["totalNodes"]!.GetValue<int>() >= 2);

        CliRunResult psgVal = await RunCliAsync($"psg validate metadata/passiveskillgraph.psg --workspace \"{_workspaceDir}\"");
        Assert.Equal(CliExitCodes.Ok, psgVal.ExitCode);

        CliRunResult psgEdit = await RunCliAsync($"psg edit metadata/passiveskillgraph.psg --action move_group --group-index 0 --x 150 --y -40 --workspace \"{_workspaceDir}\" --allow-writes --dry-run");
        Assert.Equal(CliExitCodes.Ok, psgEdit.ExitCode);
        Assert.True(ParseJson(psgEdit.Stdout)["dryRun"]!.GetValue<bool>());

        // dat inspect & edit
        CliRunResult datInspect = await RunCliAsync($"dat inspect {DataTableService.PassiveSkillsDatPath} --workspace \"{_workspaceDir}\" --limit 10");
        Assert.Equal(CliExitCodes.Ok, datInspect.ExitCode);
        Assert.Equal(2, ParseJson(datInspect.Stdout)["data"]!["rowCount"]!.GetValue<int>());

        CliRunResult datEdit = await RunCliAsync($"dat edit {DataTableService.PassiveSkillsDatPath} --row 0 --column Name --value \"CLI Edited\" --workspace \"{_workspaceDir}\" --allow-writes");
        Assert.Equal(CliExitCodes.Ok, datEdit.ExitCode);
        Assert.Equal("CLI Edited", ParseJson(datEdit.Stdout)["data"]!["afterValue"]!.GetValue<string>());

        // sqlite schema, query, unsafe sql exit code (CliExitCodes.SqlUnsafe = 7)
        CliRunResult sqlSchema = await RunCliAsync($"sqlite schema world.db --workspace \"{_workspaceDir}\"");
        Assert.Equal(CliExitCodes.Ok, sqlSchema.ExitCode);

        CliRunResult sqlQuery = await RunCliAsync($"sqlite query world.db --sql \"SELECT Id, Name FROM PassiveSkills\" --workspace \"{_workspaceDir}\"");
        Assert.Equal(CliExitCodes.Ok, sqlQuery.ExitCode);

        CliRunResult sqlUnsafe = await RunCliAsync($"sqlite stage world.db --sql \"DROP TABLE PassiveSkills;\" --workspace \"{_workspaceDir}\" --allow-writes");
        Assert.Equal(CliExitCodes.SqlUnsafe, sqlUnsafe.ExitCode);

        // obj inspect & edit
        CliRunResult objInspect = await RunCliAsync($"obj inspect monster.ot --workspace \"{_workspaceDir}\"");
        Assert.Equal(CliExitCodes.Ok, objInspect.ExitCode);

        CliRunResult objEdit = await RunCliAsync($"obj edit monster.ot --action set_key --section Base --key life --value 777 --workspace \"{_workspaceDir}\" --allow-writes");
        Assert.Equal(CliExitCodes.Ok, objEdit.ExitCode);

        // ui inspect & edit
        CliRunResult uiInspect = await RunCliAsync($"ui inspect hud.ui --workspace \"{_workspaceDir}\"");
        Assert.Equal(CliExitCodes.Ok, uiInspect.ExitCode);

        CliRunResult uiEdit = await RunCliAsync($"ui edit hud.ui --action set_property --control-id HudRoot --key width --value 320 --workspace \"{_workspaceDir}\" --allow-writes");
        Assert.Equal(CliExitCodes.Ok, uiEdit.ExitCode);

        // terrain inspect & edit
        CliRunResult terrainInspect = await RunCliAsync($"terrain inspect zone.env --workspace \"{_workspaceDir}\"");
        Assert.Equal(CliExitCodes.Ok, terrainInspect.ExitCode);

        // graph inspect
        CliRunResult graphInspect = await RunCliAsync($"graph inspect metadata/passiveskillgraph.psg --workspace \"{_workspaceDir}\"");
        Assert.Equal(CliExitCodes.Ok, graphInspect.ExitCode);

        // mat inspect & edit
        CliRunResult matInspect = await RunCliAsync($"mat inspect test.mat --workspace \"{_workspaceDir}\"");
        Assert.Equal(CliExitCodes.Ok, matInspect.ExitCode);

        CliRunResult matEdit = await RunCliAsync($"mat edit test.mat --action set_property --json-path version --value 3 --workspace \"{_workspaceDir}\" --allow-writes --dry-run");
        Assert.Equal(CliExitCodes.Ok, matEdit.ExitCode);

        // env inspect & patch
        CliRunResult envInspect = await RunCliAsync($"env inspect zone.env --workspace \"{_workspaceDir}\"");
        Assert.Equal(CliExitCodes.Ok, envInspect.ExitCode);

        CliRunResult envPatch = await RunCliAsync($"env patch zone.env --json-path fog.density --value 0.75 --workspace \"{_workspaceDir}\" --allow-writes");
        Assert.Equal(CliExitCodes.Ok, envPatch.ExitCode);

        // geal inspect & validate
        CliRunResult gealVal = await RunCliAsync($"geal validate --script \"set_life(100);\" --workspace \"{_workspaceDir}\"");
        Assert.Equal(CliExitCodes.Ok, gealVal.ExitCode);

        // preflight with --server-db
        CliRunResult preflight = await RunCliAsync($"preflight --workspace \"{_workspaceDir}\" --server-db \"{dbPath}\"");
        Assert.Equal(CliExitCodes.Ok, preflight.ExitCode);

        // snapshot create, list, changes, delete
        CliRunResult snapCreate = await RunCliAsync($"snapshot create cli-snap --workspace \"{_workspaceDir}\" --allow-writes");
        Assert.Equal(CliExitCodes.Ok, snapCreate.ExitCode);

        CliRunResult snapList = await RunCliAsync($"snapshot list --workspace \"{_workspaceDir}\"");
        Assert.Equal(CliExitCodes.Ok, snapList.ExitCode);

        CliRunResult snapChanges = await RunCliAsync($"snapshot changes --workspace \"{_workspaceDir}\"");
        Assert.Equal(CliExitCodes.Ok, snapChanges.ExitCode);

        CliRunResult snapDel = await RunCliAsync($"snapshot delete cli-snap --workspace \"{_workspaceDir}\" --allow-writes");
        Assert.Equal(CliExitCodes.Ok, snapDel.ExitCode);

        // mod package & conflicts (with CliExitCodes.Conflict = 9)
        string modOut = Path.Combine(_rootDir, "cli-mod-out");
        CliRunResult modPkg = await RunCliAsync($"mod package --id cli-mod --output \"{modOut}\" --workspace \"{_workspaceDir}\" --allow-writes");
        Assert.Equal(CliExitCodes.Ok, modPkg.ExitCode);

        string collidingMod = Path.Combine(_rootDir, "cli-other-mod");
        Directory.CreateDirectory(collidingMod);
        File.WriteAllBytes(Path.Combine(collidingMod, "monster.ot"), AssetTextEncoding.EncodeUtf16LeCrlf("version 2\nBase\n{\n\tlife = 1\n}\n", true));
        CliRunResult modConf = await RunCliAsync($"mod conflicts --other-mod \"{collidingMod}\" --workspace \"{_workspaceDir}\"");
        Assert.Equal(CliExitCodes.Conflict, modConf.ExitCode);

        // revisions list
        CliRunResult revList = await RunCliAsync($"revisions list monster.ot --workspace \"{_workspaceDir}\"");
        Assert.Equal(CliExitCodes.Ok, revList.ExitCode);
        Assert.True(ParseJson(revList.Stdout)["data"]!.AsArray().Count >= 1);

        // usages
        CliRunResult usages = await RunCliAsync($"usages spell_damage_+% --workspace \"{_workspaceDir}\"");
        Assert.Equal(CliExitCodes.Ok, usages.ExitCode);
        Assert.True(ParseJson(usages.Stdout)["data"]!["hits"]!.AsArray().Count >= 1);

        // server-sync sync & restore
        CliRunResult srvSync = await RunCliAsync($"server-sync sync --server-db \"{dbPath}\" --passive-id 100 --psg metadata/passiveskillgraph.psg --workspace \"{_workspaceDir}\" --allow-writes");
        Assert.Equal(CliExitCodes.Ok, srvSync.ExitCode);

        CliRunResult srvRestore = await RunCliAsync($"server-sync restore --server-db \"{dbPath}\" --scope all --workspace \"{_workspaceDir}\" --allow-writes");
        Assert.Equal(CliExitCodes.Ok, srvRestore.ExitCode);

        // live help dispatch
        CliRunResult liveHelp = await RunCliAsync("live --help");
        Assert.Equal(CliExitCodes.Ok, liveHelp.ExitCode);
        Assert.Contains("le-editor live mcp", liveHelp.Stderr);

        // --fail-on-warning triggers CliExitCodes.ValidationFailed (4) on warning diagnostics
        File.WriteAllBytes(
            Path.Combine(_workspaceDir, "warn.ui"),
            AssetTextEncoding.EncodeUtf16LeCrlf("<LAYOUT>\nbegin Standard::Frame\n\tid = \"WarnFrame\";\n\twidth = 100;\nend\n", true));
        CliRunResult datWarn = await RunCliAsync($"dat patch-export {DataTableService.PassiveSkillsDatPath} --workspace \"{_workspaceDir}\" --fail-on-warning");
        Assert.Equal(CliExitCodes.ValidationFailed, datWarn.ExitCode);
    }

    // =========================================================================
    // Helpers & Fixtures
    // =========================================================================

    private static JsonObject SendRpc(McpServer server, int id, string method, JsonObject @params)
    {
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = @params,
        };
        string? line = server.HandleLine(req.ToJsonString());
        Assert.NotNull(line);
        return JsonNode.Parse(line!)!.AsObject();
    }

    private static JsonObject CallToolRaw(McpServer server, string name, JsonObject args, out bool isError)
    {
        JsonObject rpc = SendRpc(server, 1, "tools/call", new JsonObject
        {
            ["name"] = name,
            ["arguments"] = args,
        });
        JsonObject result = rpc["result"]!.AsObject();
        isError = result["isError"]!.GetValue<bool>();
        string text = result["content"]![0]!["text"]!.GetValue<string>();
        return JsonNode.Parse(text)!.AsObject();
    }

    private static JsonObject CallToolOk(McpServer server, string name, JsonObject args)
    {
        JsonObject payload = CallToolRaw(server, name, args, out bool isError);
        Assert.False(isError, $"Tool '{name}' unexpectedly failed: {payload.ToJsonString()}");
        Assert.True(payload["ok"]!.GetValue<bool>(), $"Tool '{name}' returned ok=false: {payload.ToJsonString()}");
        return payload;
    }

    private sealed record CliRunResult(int ExitCode, string Stdout, string Stderr);

    private async Task<CliRunResult> RunCliAsync(string arguments)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{_cliDllPath}\" {arguments}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start le-editor CLI.");
        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return new CliRunResult(proc.ExitCode, await stdoutTask, await stderrTask);
    }

    private static JsonObject ParseJson(string stdout)
    {
        Assert.False(string.IsNullOrWhiteSpace(stdout), "Expected JSON output on stdout.");
        return JsonNode.Parse(stdout)!.AsObject();
    }

    private static void SeedRichWorkspace(string wsDir)
    {
        Directory.CreateDirectory(Path.Combine(wsDir, "data"));
        Directory.CreateDirectory(Path.Combine(wsDir, "metadata"));

        File.WriteAllBytes(Path.Combine(wsDir, "data", "stats.datc64"), BuildStatsDatBytes());
        File.WriteAllBytes(Path.Combine(wsDir, "data", "passiveskills.datc64"), BuildPassiveSkillsDatBytes());
        File.WriteAllBytes(Path.Combine(wsDir, "metadata", "passiveskillgraph.psg"), BuildPsgBytes([100u, 200u]));

        File.WriteAllBytes(
            Path.Combine(wsDir, "monster.ot"),
            AssetTextEncoding.EncodeUtf16LeCrlf("version 2\nBase\n{\n\tlife = 100\n}\n", includeBom: true));

        File.WriteAllBytes(
            Path.Combine(wsDir, "hud.ui"),
            AssetTextEncoding.EncodeUtf16LeCrlf("<LAYOUT>\nbegin Standard::Frame\n\tid = \"HudRoot\";\n\twidth = 200;\nend\n", includeBom: true));

        File.WriteAllBytes(
            Path.Combine(wsDir, "zone.env"),
            AssetTextEncoding.EncodeUtf16LeCrlf("{\"fog\":{\"density\":0.25}}", includeBom: true));

        File.WriteAllBytes(
            Path.Combine(wsDir, "test.mat"),
            AssetTextEncoding.EncodeUtf16LeCrlf("{\"version\":2,\"graphinstances\":[]}", includeBom: true));
    }

    private static InMemoryStockArchive CreateStockArchive() => new()
    {
        [DataTableService.StatsDatPath] = BuildStatsDatBytes(),
        [DataTableService.PassiveSkillsDatPath] = BuildPassiveSkillsDatBytes(),
        ["metadata/passiveskillgraph.psg"] = BuildPsgBytes([100u, 200u]),
        ["monster.ot"] = AssetTextEncoding.EncodeUtf16LeCrlf("version 2\nBase\n{\n\tlife = 100\n}\n", includeBom: true),
        ["hud.ui"] = AssetTextEncoding.EncodeUtf16LeCrlf("<LAYOUT>\nbegin Standard::Frame\n\tid = \"HudRoot\";\n\twidth = 200;\nend\n", includeBom: true),
        ["zone.env"] = AssetTextEncoding.EncodeUtf16LeCrlf("{\"fog\":{\"density\":0.25}}", includeBom: true),
        ["test.mat"] = AssetTextEncoding.EncodeUtf16LeCrlf("{\"version\":2,\"graphinstances\":[]}", includeBom: true),
    };

    private static byte[] BuildStatsDatBytes()
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["Stats"];
        Dat64ColumnSchema idCol = schema.Columns.Single(static c => c.Name == "Id");
        byte[] sentinel = [0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB];
        var emptyTable = new Dat64Table(0, schema.RowStride, [], sentinel, utf32Strings: false);
        var patcher = new Dat64TablePatcher(emptyTable);

        foreach (string statId in new[] { "spell_damage_+%", "base_maximum_mana", "base_maximum_life" })
        {
            byte[] row = patcher.CreateBlankRow(schema);
            patcher.SetStringFresh(row, idCol.Offset, statId);
            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] BuildPassiveSkillsDatBytes()
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["PassiveSkills"];
        Dat64ColumnSchema idCol = schema.Columns.Single(static c => c.Name == "Id");
        Dat64ColumnSchema nameCol = schema.Columns.Single(static c => c.Name == "Name");
        Dat64ColumnSchema gidCol = schema.Columns.Single(static c => c.Name == "PassiveSkillGraphId");
        Dat64ColumnSchema notableCol = schema.Columns.Single(static c => c.Name == "IsNotable");
        Dat64ColumnSchema statsCol = schema.Columns.Single(static c => c.Name == "Stats");
        Dat64ColumnSchema val1Col = schema.Columns.Single(static c => c.Name == "Stat1Value");
        Dat64ColumnSchema val2Col = schema.Columns.Single(static c => c.Name == "Stat2Value");

        byte[] sentinel = [0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB];
        var emptyTable = new Dat64Table(0, schema.RowStride, [], sentinel, utf32Strings: false);
        var patcher = new Dat64TablePatcher(emptyTable);

        byte[] r0 = patcher.CreateBlankRow(schema);
        patcher.SetStringFresh(r0, idCol.Offset, "spell_damage721");
        patcher.SetStringFresh(r0, nameCol.Offset, "Spell Damage and Mana");
        Dat64TablePatcher.WriteUInt16(r0, gidCol.Offset, 100);
        Dat64TablePatcher.WriteBool(r0, notableCol.Offset, true);
        patcher.SetForeignRowArray(r0, statsCol.Offset, [0UL, 1UL]);
        Dat64TablePatcher.WriteInt32(r0, val1Col.Offset, 16);
        Dat64TablePatcher.WriteInt32(r0, val2Col.Offset, 20);
        patcher.AppendRow(r0);

        byte[] r1 = patcher.CreateBlankRow(schema);
        patcher.SetStringFresh(r1, idCol.Offset, "life_small1");
        patcher.SetStringFresh(r1, nameCol.Offset, "Life");
        Dat64TablePatcher.WriteUInt16(r1, gidCol.Offset, 200);
        patcher.SetForeignRowArray(r1, statsCol.Offset, [2UL]);
        Dat64TablePatcher.WriteInt32(r1, val1Col.Offset, 12);
        patcher.AppendRow(r1);

        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] BuildPsgBytes(uint[] nodeIds)
    {
        var nodes = new List<PassiveSkillGraphNode>();
        for (int i = 0; i < nodeIds.Length; i++)
        {
            uint[] conns = i + 1 < nodeIds.Length ? [nodeIds[i + 1]] : [];
            nodes.Add(new PassiveSkillGraphNode(nodeIds[i], (uint)(i % 4), (uint)i, conns));
        }

        var doc = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 12, 12, 40],
            Roots: [],
            Groups: [new PassiveSkillGraphGroup(120f, -80f, 0u, 0u, 0, nodes)]);
        return PassiveSkillGraphCodec.Instance.Write(doc);
    }

    private static void CreateTestServerDb(string dbPath)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE Stats (
                _row INTEGER PRIMARY KEY,
                Id TEXT NOT NULL
            );
            CREATE TABLE PassiveSkills (
                _row INTEGER PRIMARY KEY,
                Id TEXT,
                Name TEXT,
                PassiveSkillGraphId INTEGER,
                Stats TEXT,
                Stat1Value INTEGER,
                Stat2Value INTEGER,
                Stat3Value INTEGER,
                Stat4Value INTEGER,
                Stat5Value INTEGER
            );
            CREATE TABLE "passive_graphs" (
                "_row" INTEGER PRIMARY KEY,
                "graph" TEXT,
                "source" TEXT,
                "sha256" TEXT,
                "roots" JSON,
                "orbits" JSON
            );
            CREATE TABLE "passive_graph_nodes" (
                "_row" INTEGER PRIMARY KEY,
                "graph" INTEGER,
                "ord" INTEGER,
                "id" INTEGER,
                "adjacent" JSON
            );
            CREATE TABLE "passive_graph_groups" (
                "_row" INTEGER PRIMARY KEY,
                "graph" INTEGER,
                "ord" INTEGER,
                "x" REAL,
                "y" REAL
            );
            CREATE TABLE "passive_graph_group_nodes" (
                "_row" INTEGER PRIMARY KEY,
                "grp" INTEGER,
                "ord" INTEGER,
                "id" INTEGER,
                "orbit" INTEGER,
                "orbitIndex" INTEGER
            );
            INSERT INTO Stats (_row, Id) VALUES (0, 'spell_damage_+%'), (1, 'base_maximum_mana'), (2, 'base_maximum_life');
            INSERT INTO PassiveSkills (_row, Id, Name, PassiveSkillGraphId, Stats, Stat1Value, Stat2Value, Stat3Value, Stat4Value, Stat5Value)
            VALUES (0, 'spell_damage721', 'Spell Damage and Mana', 100, '[0,1]', 16, 20, 0, 0, 0),
                   (1, 'life_small1', 'Life', 200, '[2]', 12, 0, 0, 0, 0);
            INSERT INTO "passive_graphs" VALUES (0, 'normal', 'metadata/passiveskillgraph.psg', 'STOCK_SHA', '[]', '[1,6,12,12,40]');
            INSERT INTO "passive_graph_nodes" VALUES (0, 0, 0, 100, '[200]'), (1, 0, 1, 200, '[100]');
            INSERT INTO "passive_graph_groups" VALUES (0, 0, 0, 120.0, -80.0);
            INSERT INTO "passive_graph_group_nodes" VALUES (0, 0, 0, 100, 0, 0), (1, 0, 1, 200, 1, 1);
            """;
        cmd.ExecuteNonQuery();
    }

    private sealed class InMemoryStockArchive : IGameArchiveReader
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);

        public byte[] this[string path]
        {
            set => _files[path.Replace('\\', '/')] = value;
        }

        public int FileCount => _files.Count;
        public bool FileExists(string virtualPath) => _files.ContainsKey(virtualPath.Replace('\\', '/'));

        public bool TryReadFile(string virtualPath, out byte[] data)
        {
            if (_files.TryGetValue(virtualPath.Replace('\\', '/'), out byte[]? found))
            {
                data = found.ToArray();
                return true;
            }

            data = [];
            return false;
        }

        public byte[] ReadFile(string virtualPath)
            => TryReadFile(virtualPath, out byte[] data) ? data : throw new FileNotFoundException(virtualPath);

        public IReadOnlyList<string> ListPaths(string? prefix = null)
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                return _files.Keys.ToList();
            }

            string norm = prefix.Replace('\\', '/').TrimStart('/');
            return _files.Keys.Where(k => k.StartsWith(norm, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        public void Dispose()
        {
        }
    }
}
