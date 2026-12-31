using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using LocalExile.Editor.LiveMcp;
using LocalExile.Editor.Mcp;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalExile.Editor.Tests;

/// <summary>
/// Real-World Autonomous Agent Simulation Test Suite covering every agent-facing surface in LocalExile.Editor:
/// Journey A1 (Offline MCP <c>le-editor-mcp</c>), Journey A2 (Live MCP <c>le-live-mcp</c>),
/// and Journey A3 (Headless CLI <c>le-editor</c>), all spawned as real OS subprocesses.
/// </summary>
public sealed class RealWorldAgentSimulationTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _workspaceDir;
    private readonly string _outputDir;
    private readonly string _mcpDllPath;
    private readonly string _liveMcpDllPath;
    private readonly string _cliDllPath;

    public RealWorldAgentSimulationTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "le-editor-agent-sim-" + Guid.NewGuid().ToString("N"));
        _workspaceDir = Path.Combine(_rootDir, "workspace");
        _outputDir = Path.Combine(_rootDir, "out");
        Directory.CreateDirectory(_workspaceDir);
        Directory.CreateDirectory(_outputDir);

        string baseDir = AppContext.BaseDirectory;
        _mcpDllPath = Path.Combine(baseDir, "le-editor-mcp.dll");
        _liveMcpDllPath = Path.Combine(baseDir, "le-live-mcp.dll");
        _cliDllPath = Path.Combine(baseDir, "le-editor.dll");

        Assert.True(File.Exists(_mcpDllPath), $"Expected le-editor-mcp.dll at '{_mcpDllPath}'.");
        Assert.True(File.Exists(_liveMcpDllPath), $"Expected le-live-mcp.dll at '{_liveMcpDllPath}'.");
        Assert.True(File.Exists(_cliDllPath), $"Expected le-editor.dll at '{_cliDllPath}'.");

        SeedRichModderWorkspace(_workspaceDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDir))
        {
            try { Directory.Delete(_rootDir, recursive: true); } catch { /* ignore */ }
        }
    }

    // =========================================================================
    // Journey A1 — Offline MCP Agent (le-editor-mcp real subprocess)
    // =========================================================================

    [Fact]
    public async Task JourneyA1_OfflineMcp_SchemaAuditAndEverySingleToolWorkflow()
    {
        byte[] originalEnvBytes = File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.env"));
        using var agent = JsonRpcStdioProcess.Start(_mcpDllPath, $"--workspace \"{_workspaceDir}\" --allow-writes");

        // 1. Handshake: initialize -> notifications/initialized -> ping
        JsonObject init = await agent.RequestAsync(1, "initialize", new JsonObject
        {
            ["protocolVersion"] = "2024-11-05",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "autonomous-modder-agent", ["version"] = "2.0" },
        });
        Assert.Equal("2024-11-05", init["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal("le-editor-mcp", init["result"]!["serverInfo"]!["name"]!.GetValue<string>());

        await agent.NotifyAsync("notifications/initialized", new JsonObject());

        JsonObject ping = await agent.RequestAsync(2, "ping", new JsonObject());
        Assert.NotNull(ping["result"]);

        // 2. Audit EVERY SINGLE tool in McpToolCatalog via tools/list
        JsonObject listResp = await agent.RequestAsync(3, "tools/list", new JsonObject());
        JsonArray listedTools = listResp["result"]!["tools"]!.AsArray();
        var catalogNames = McpToolCatalog.All.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(catalogNames.Count, listedTools.Count);

        var listedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonNode? node in listedTools)
        {
            JsonObject tool = Assert.IsType<JsonObject>(node);
            AssertValidMcpToolSchema(tool);
            Assert.True(listedNames.Add(tool["name"]!.GetValue<string>()), "Duplicate tool name in tools/list.");
        }
        Assert.True(listedNames.SetEquals(catalogNames), "tools/list must match McpToolCatalog.All exactly.");

        // 3. Audit resources/list and resources/read
        JsonObject resList = await agent.RequestAsync(4, "resources/list", new JsonObject());
        Assert.True(resList["result"]!["resources"]!.AsArray().Count >= 2);

        JsonObject resStatus = await agent.RequestAsync(5, "resources/read", new JsonObject { ["uri"] = "le://workspace/status" });
        Assert.Contains("\"allowWrites\":true", resStatus["result"]!["contents"]![0]!["text"]!.GetValue<string>());

        JsonObject resHistory = await agent.RequestAsync(6, "resources/read", new JsonObject { ["uri"] = "le://transactions/history" });
        Assert.Contains("\"undoCount\":0", resHistory["result"]!["contents"]![0]!["text"]!.GetValue<string>());

        JsonObject resAsset = await agent.RequestAsync(7, "resources/read", new JsonObject { ["uri"] = "le://asset/base.ot" });
        Assert.Contains("life = 100", resAsset["result"]!["contents"]![0]!["text"]!.GetValue<string>());

        // 4. Invoke EVERY SINGLE tool (all 41) in a realistic autonomous modder-agent workflow
        var exercised = new HashSet<string>(StringComparer.Ordinal);
        int reqId = 100;

        async Task<JsonObject> CallOk(string toolName, JsonObject args)
        {
            exercised.Add(toolName);
            JsonObject payload = await agent.CallToolAsync(reqId++, toolName, args, expectToolError: false);
            Assert.True(payload["ok"]!.GetValue<bool>(), $"Tool '{toolName}' failed: {payload.ToJsonString()}");
            return payload;
        }

        // Discovery & environment checks
        JsonObject wsList = await CallOk("workspace_list", new JsonObject { ["includeStock"] = false, ["limit"] = 100 });
        Assert.True(wsList["data"]!.AsArray().Count >= 9);

        JsonObject wsSearch = await CallOk("workspace_search", new JsonObject { ["query"] = "play_effect", ["searchContent"] = true });
        Assert.True(wsSearch["data"]!.AsArray().Count >= 1);

        JsonObject extTools = await CallOk("external_tools_status", new JsonObject());
        Assert.Equal(4, extTools["data"]!["totalCount"]!.GetValue<int>());

        // Generic asset read / validate / diff / patch / undo / redo
        JsonObject readOt = await CallOk("asset_read", new JsonObject { ["path"] = "base.ot" });
        Assert.Contains("life = 100", readOt["data"]!["text"]!.GetValue<string>());

        JsonObject valOt = await CallOk("asset_validate", new JsonObject { ["path"] = "base.ot" });
        Assert.True(valOt["data"]!["valid"]!.GetValue<bool>());

        JsonObject diffOt = await CallOk("asset_diff", new JsonObject
        {
            ["path"] = "base.ot",
            ["proposedText"] = "version 2\nBase\n{\n\tlife = 150\n\tarmor = 50\n}\n",
        });
        Assert.NotNull(diffOt["data"]);

        JsonObject patchOt = await CallOk("asset_patch", new JsonObject
        {
            ["path"] = "base.ot",
            ["find"] = "life = 100",
            ["replace"] = "life = 125",
            ["dryRun"] = false,
        });
        Assert.Contains("life = 125", patchOt["data"]!["text"]!.GetValue<string>());

        await CallOk("asset_undo", new JsonObject());
        JsonObject afterUndoRead = await CallOk("asset_read", new JsonObject { ["path"] = "base.ot" });
        Assert.Contains("life = 100", afterUndoRead["data"]!["text"]!.GetValue<string>());

        await CallOk("asset_redo", new JsonObject());
        JsonObject afterRedoRead = await CallOk("asset_read", new JsonObject { ["path"] = "base.ot" });
        Assert.Contains("life = 125", afterRedoRead["data"]!["text"]!.GetValue<string>());

        // Passive Skill Graph (.psg) tools
        JsonObject psgInsp = await CallOk("psg_inspect", new JsonObject { ["path"] = "tree.psg" });
        Assert.Equal(2, psgInsp["data"]!["totalNodes"]!.GetValue<int>());

        JsonObject psgVal = await CallOk("psg_validate", new JsonObject { ["path"] = "tree.psg" });
        Assert.True(psgVal["data"]!["valid"]!.GetValue<bool>());

        JsonObject psgAdd = await CallOk("psg_add_node", new JsonObject
        {
            ["path"] = "tree.psg",
            ["nodeId"] = 300,
            ["groupIndex"] = 0,
            ["orbit"] = 1,
            ["orbitIndex"] = 2,
        });
        Assert.Equal(3, psgAdd["data"]!["totalNodes"]!.GetValue<int>());

        await CallOk("psg_connect_nodes", new JsonObject
        {
            ["path"] = "tree.psg",
            ["fromNodeId"] = 100,
            ["toNodeId"] = 300,
            ["bidirectional"] = true,
        });

        JsonObject psgEdit = await CallOk("psg_edit", new JsonObject
        {
            ["path"] = "tree.psg",
            ["action"] = "add_group",
            ["x"] = 120.0,
            ["y"] = 240.0,
        });
        Assert.True(psgEdit["data"]!["totalGroups"]!.GetValue<int>() >= 2);

        // Object templates (.ot/.ao) & GEAL tools
        JsonObject objInsp = await CallOk("obj_inspect", new JsonObject { ["path"] = "derived.ao", ["resolveInheritance"] = true });
        Assert.True(objInsp["data"]!["inheritanceResolved"]!.GetValue<bool>());

        JsonObject objInh = await CallOk("obj_resolve_inheritance", new JsonObject { ["path"] = "derived.ao" });
        Assert.Equal(2, objInh["data"]!["chain"]!.AsArray().Count);

        await CallOk("obj_edit", new JsonObject
        {
            ["path"] = "derived.ao",
            ["action"] = "set_key",
            ["section"] = "Base",
            ["key"] = "life",
            ["value"] = "333",
        });

        JsonObject gealInsp = await CallOk("geal_inspect", new JsonObject { ["path"] = "derived.ao" });
        Assert.Equal(1, gealInsp["data"]!["scriptCount"]!.GetValue<int>());

        JsonObject gealVal = await CallOk("geal_validate", new JsonObject { ["path"] = "sample.geal" });
        Assert.True(gealVal["data"]!["valid"]!.GetValue<bool>());

        // UI layout (.ui) tools
        await CallOk("ui_inspect", new JsonObject { ["path"] = "hud.ui" });
        await CallOk("ui_edit", new JsonObject
        {
            ["path"] = "hud.ui",
            ["action"] = "set_property",
            ["controlId"] = "HudRoot",
            ["key"] = "width",
            ["value"] = "800",
        });

        // Terrain (.dgr/.env) tools
        await CallOk("terrain_inspect", new JsonObject { ["path"] = "zone.dgr" });
        await CallOk("terrain_edit", new JsonObject
        {
            ["path"] = "zone.dgr",
            ["action"] = "set_node_tag",
            ["nodeIndex"] = 0,
            ["tag"] = "agent_boss_room",
        });

        // SQLite & DAT64 tools
        JsonObject sqlSchema = await CallOk("sqlite_schema", new JsonObject { ["path"] = "world.db" });
        Assert.Equal("items", sqlSchema["data"]!["tables"]![0]!["name"]!.GetValue<string>());

        JsonObject sqlQuery = await CallOk("sqlite_query", new JsonObject
        {
            ["path"] = "world.db",
            ["sql"] = "SELECT name FROM items ORDER BY id",
        });
        Assert.Equal("Chaos Orb", sqlQuery["data"]!["rows"]![0]![0]!.GetValue<string>());

        await CallOk("sqlite_stage", new JsonObject
        {
            ["path"] = "world.db",
            ["sql"] = "INSERT INTO items VALUES (2, 'Divine Orb');",
            ["dryRun"] = true,
        });
        // Dry-run must not mutate world.db
        JsonObject sqlAfterDry = await CallOk("sqlite_query", new JsonObject
        {
            ["path"] = "world.db",
            ["sql"] = "SELECT COUNT(*) FROM items",
        });
        Assert.Equal(1, sqlAfterDry["data"]!["rows"]![0]![0]!.GetValue<int>());

        JsonObject datInsp = await CallOk("dat_inspect", new JsonObject { ["path"] = "data/BaseItemTypes.datc64", ["limit"] = 10 });
        Assert.Equal(2, datInsp["data"]!["rowCount"]!.GetValue<int>());

        // Material / FxGraph / Env / Unified Graph tools
        JsonObject matInsp = await CallOk("mat_inspect", new JsonObject { ["path"] = "sample.mat" });
        Assert.True(matInsp["data"]!["isJson"]!.GetValue<bool>());

        await CallOk("mat_edit", new JsonObject
        {
            ["path"] = "sample.mat",
            ["action"] = "set_property",
            ["jsonPath"] = "roughness",
            ["value"] = 0.35,
        });

        JsonObject fxgInsp = await CallOk("fxgraph_inspect", new JsonObject { ["path"] = "sample.fxgraph" });
        Assert.Equal(4, fxgInsp["data"]!["version"]!.GetValue<int>());

        JsonObject envInsp = await CallOk("env_inspect", new JsonObject { ["path"] = "zone.env" });
        Assert.Contains("fog", envInsp["data"]!["topLevelKeys"]!.AsArray().Select(n => n!.GetValue<string>()));

        await CallOk("env_patch", new JsonObject
        {
            ["path"] = "zone.env",
            ["jsonPath"] = "fog.density",
            ["value"] = 0.65,
        });

        JsonObject graphInsp = await CallOk("graph_inspect", new JsonObject { ["path"] = "zone.dgr" });
        Assert.True(graphInsp["data"]!["nodes"]!.AsArray().Count >= 2);

        await CallOk("graph_edit", new JsonObject
        {
            ["path"] = "zone.dgr",
            ["action"] = "move_node",
            ["nodeId"] = "1",
            ["x"] = 3.0,
            ["y"] = 2.0,
        });

        // Workspace transaction staging / diff / discard / commit / undo / redo
        await CallOk("workspace_stage", new JsonObject
        {
            ["path"] = "staged_discard.txt",
            ["text"] = "temporary draft\n",
            ["description"] = "draft_to_discard",
        });

        JsonObject wsStatusStaged = await CallOk("workspace_status", new JsonObject());
        Assert.Equal(1, wsStatusStaged["data"]!["stagedCount"]!.GetValue<int>());

        JsonObject wsDiff = await CallOk("workspace_diff", new JsonObject { ["path"] = "staged_discard.txt" });
        Assert.Contains("temporary draft", wsDiff["data"]!["unifiedDiff"]!.GetValue<string>());

        await CallOk("workspace_discard", new JsonObject());
        Assert.False(File.Exists(Path.Combine(_workspaceDir, "staged_discard.txt")));

        await CallOk("workspace_stage", new JsonObject
        {
            ["path"] = "zone.env",
            ["text"] = "{\n  \"fog\": {\n    \"density\": 0.99\n  }\n}\n",
            ["description"] = "commit_fog_99",
        });
        await CallOk("workspace_commit", new JsonObject { ["description"] = "agent_batch_commit" });
        string committedEnv = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.env"))));
        Assert.Contains("0.99", committedEnv);

        // Undo rolls back committed edit; redo re-applies idempotently
        await CallOk("workspace_undo", new JsonObject());
        string undoneEnv = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.env"))));
        Assert.DoesNotContain("0.99", undoneEnv);
        Assert.NotEqual(originalEnvBytes, File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.env"))); // still has 0.65 from earlier env_patch

        await CallOk("workspace_redo", new JsonObject());
        string redoneEnv = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.env"))));
        Assert.Contains("0.99", redoneEnv);

        // Prove full coverage of all 41 baseline tools in McpToolCatalog (new WS-C tools are tested in McpCliParityTests)
        Assert.Equal(McpToolCatalog.All.Count, catalogNames.Count);
        Assert.True(exercised.IsSubsetOf(catalogNames));
        Assert.True(exercised.Count >= 41);
    }

    [Fact]
    public async Task JourneyA1_OfflineMcp_AdversarialInputsAndLivenessRecovery()
    {
        using var agent = JsonRpcStdioProcess.Start(_mcpDllPath, $"--workspace \"{_workspaceDir}\" --allow-writes");
        _ = await agent.RequestAsync(1, "initialize", new JsonObject());

        // 1. Malformed JSON-RPC frame -> -32700 Parse error
        JsonObject malformed = await agent.SendRawLineAsync("{not valid json!!!");
        Assert.Equal(-32700, malformed["error"]!["code"]!.GetValue<int>());

        // 2. Non-object JSON frame -> -32600 Invalid Request
        JsonObject nonObj = await agent.SendRawLineAsync("[1, 2, 3]");
        Assert.Equal(-32600, nonObj["error"]!["code"]!.GetValue<int>());

        // 3. Missing 'method' -> -32600 Invalid Request
        JsonObject noMethod = await agent.SendRawLineAsync("""{"jsonrpc":"2.0","id":10}""");
        Assert.Equal(-32600, noMethod["error"]!["code"]!.GetValue<int>());

        // 4. Duplicate JSON keys -> -32700 Parse error (StrictParseOptions)
        JsonObject dupKeys = await agent.SendRawLineAsync("""{"jsonrpc":"2.0","id":11,"id":12,"method":"ping"}""");
        Assert.Equal(-32700, dupKeys["error"]!["code"]!.GetValue<int>());

        // 5. Unknown method -> -32601 Method not found
        JsonObject unknownMethod = await agent.RequestAsync(13, "does/not/exist", new JsonObject());
        Assert.Equal(-32601, unknownMethod["error"]!["code"]!.GetValue<int>());

        // 6. Non-object params -> -32602 Invalid params
        JsonObject badParams = await agent.SendRawLineAsync("""{"jsonrpc":"2.0","id":14,"method":"tools/call","params":"wrong"}""");
        Assert.Equal(-32602, badParams["error"]!["code"]!.GetValue<int>());

        // 7. Unknown tool name -> structured tool error ERR_NOT_FOUND
        JsonObject unknownTool = await agent.CallToolAsync(15, "nonexistent_tool", new JsonObject(), expectToolError: true);
        Assert.Equal(EditorErrorCodes.NotFound, unknownTool["errorCode"]!.GetValue<string>());

        // 8. Missing required parameter -> ERR_INVALID_ARGUMENT
        JsonObject missingParam = await agent.CallToolAsync(16, "asset_read", new JsonObject(), expectToolError: true);
        Assert.Equal(EditorErrorCodes.InvalidArgument, missingParam["errorCode"]!.GetValue<string>());

        // 9. Wrong parameter types -> ERR_INVALID_ARGUMENT
        JsonObject wrongInt = await agent.CallToolAsync(17, "workspace_list", new JsonObject { ["limit"] = "not-an-int" }, expectToolError: true);
        Assert.Equal(EditorErrorCodes.InvalidArgument, wrongInt["errorCode"]!.GetValue<string>());

        JsonObject wrongUint = await agent.CallToolAsync(18, "psg_add_node", new JsonObject { ["path"] = "tree.psg", ["nodeId"] = -5, ["groupIndex"] = 0 }, expectToolError: true);
        Assert.Equal(EditorErrorCodes.InvalidArgument, wrongUint["errorCode"]!.GetValue<string>());

        // 10. Path traversal & absolute outside-workspace paths -> ERR_PATH_OUTSIDE_WORKSPACE
        foreach (string evilPath in new[] { @"..\..\Windows\win.ini", "../../etc/passwd", @"C:\Windows\win.ini", "/etc/passwd" })
        {
            JsonObject trav = await agent.CallToolAsync(20, "asset_read", new JsonObject { ["path"] = evilPath }, expectToolError: true);
            Assert.Equal(EditorErrorCodes.PathOutsideWorkspace, trav["errorCode"]!.GetValue<string>());
        }

        // 11. Invalid base64 and conflicting text+base64 on workspace_stage
        JsonObject badB64 = await agent.CallToolAsync(25, "workspace_stage", new JsonObject
        {
            ["path"] = "bad.bin",
            ["base64"] = "!!!not-base64!!!",
        }, expectToolError: true);
        Assert.Equal(EditorErrorCodes.InvalidArgument, badB64["errorCode"]!.GetValue<string>());

        JsonObject bothPayloads = await agent.CallToolAsync(26, "workspace_stage", new JsonObject
        {
            ["path"] = "bad.bin",
            ["text"] = "hi",
            ["base64"] = "aGk=",
        }, expectToolError: true);
        Assert.Equal(EditorErrorCodes.InvalidArgument, bothPayloads["errorCode"]!.GetValue<string>());

        // 12. Empty payload & blank lines do not crash server
        await agent.WriteRawOnlyAsync("");
        await agent.WriteRawOnlyAsync("   ");

        // 13. Liveness recovery: server must still process valid requests cleanly!
        JsonObject ping = await agent.RequestAsync(99, "ping", new JsonObject());
        Assert.NotNull(ping["result"]);

        JsonObject validRead = await agent.CallToolAsync(100, "asset_read", new JsonObject { ["path"] = "base.ot" });
        Assert.True(validRead["ok"]!.GetValue<bool>());
        Assert.Contains("life = 100", validRead["data"]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void JourneyA1_AutonomousModderPipeline_PreflightUsagesSnapshotDatPatchAndModPackage()
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["BaseItemTypes"];
        byte[] stockDat = BuildBaseItemTypesDat(schema,
        [
            ("Metadata/Items/Weapons/Sword1", "Rusted Sword", 10),
            ("Metadata/Items/Weapons/Sword2", "Copper Sword", 20),
        ]);

        // Modify row 1 name for DatPatch export
        Dat64Table stockTable = Dat64Table.Parse(stockDat, utf32Strings: false);
        var patcher = new Dat64TablePatcher(stockTable);
        Assert.True(schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol));
        byte[] modRow1 = patcher.CloneRow(1);
        patcher.SetStringFresh(modRow1, nameCol!.Offset, "Agent Forged Sword");
        patcher.UpdateRow(1, modRow1);
        byte[] modDat = patcher.BuildAndVerify().Serialize();

        using var archive = new InMemoryTestArchive
        {
            ["data/baseitemtypes.datc64"] = stockDat,
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        ws.WriteAtomic("data/baseitemtypes.datc64", modDat);

        // 1. Preflight check
        var preflight = new WorkspacePreflightService(ws);
        PreflightReport report = preflight.ValidateWorkspace();
        Assert.True(report.Ok, $"Expected preflight pass, got errors: {string.Join("; ", report.Issues.Select(i => i.Message))}");

        // 2. Find All Usages (derived.ao extends base.ot, sample.mat references sample.fxgraph)
        var refIndex = new AssetReferenceIndexService(ws);
        AssetUsageReport usages = refIndex.FindUsages("base.ot");
        Assert.Contains(usages.Hits, h => h.VirtualPath.Equals("derived.ao", StringComparison.OrdinalIgnoreCase));

        // 3. Snapshot create -> mutate -> list -> restore -> verify disk state
        var snapshots = new WorkspaceSnapshotService(ws);
        WorkspaceSnapshotInfo snap = snapshots.CreateSnapshot("pre-export", "Before modder mutation");
        Assert.Contains(snapshots.ListSnapshots(), s => s.Id == snap.Id);

        byte[] beforeMutation = File.ReadAllBytes(Path.Combine(_workspaceDir, "base.ot"));
        ws.WriteAtomic("base.ot", AssetTextEncoding.EncodeUtf16LeCrlf("version 2\nBase\n{\n\tlife = 9999\n}\n", includeBom: true));
        Assert.NotEqual(beforeMutation, File.ReadAllBytes(Path.Combine(_workspaceDir, "base.ot")));

        SnapshotRestoreResult restored = snapshots.RestoreSnapshot(snap.Id);
        Assert.True(restored.FilesRestored >= 1);
        Assert.Equal(beforeMutation, File.ReadAllBytes(Path.Combine(_workspaceDir, "base.ot")));

        // 4. Export DatPatch JSON
        var datExporter = new DatPatchExportService(ws);
        DatPatchTableExportResult datExport = datExporter.ExportTablePatch("data/baseitemtypes.datc64", "agent-sim-mod");
        Assert.Null(datExport.Warning);
        Assert.Equal(1, datExport.ModifiedRowCount);
        Assert.Contains("Agent Forged Sword", datExport.Json);

        // 5. Package mod.json + zip
        var packager = new ModPackagerService(ws, preflight, datExporter);
        ModPackageResult pkg = packager.PackageMod(new ModPackageRequest(
            Id: "agent-sim-mod",
            Name: "Agent Sim Mod",
            Version: "1.0.0",
            Author: "AutonomousAgent",
            Description: "Packaged by Journey A1 simulation",
            MinClientVersion: "3.29.0",
            OutputDirectory: _outputDir,
            CreateZip: true,
            ConvertDatToPatchJson: true));

        Assert.True(pkg.Ok, pkg.Summary);
        Assert.False(pkg.BlockedByPreflight);
        Assert.NotNull(pkg.OutputFolderPath);
        Assert.True(File.Exists(Path.Combine(pkg.OutputFolderPath!, "mod.json")));
        Assert.NotNull(pkg.ZipFilePath);
        Assert.True(File.Exists(pkg.ZipFilePath!));
        Assert.Equal(1, pkg.DatPatchTableCount);
    }

    // =========================================================================
    // Journey A2 — Live MCP Agent (le-live-mcp real subprocess + mock HTTP/SSE)
    // =========================================================================

    [Fact]
    public async Task JourneyA2_LiveMcp_SchemaAuditAndEverySingleToolWorkflow()
    {
        using var clientMock = new ConfigurableMockLiveServer("agent-client-token-123456");
        using var gatewayMock = new ConfigurableMockLiveServer("agent-gateway-token-654321");

        // Write auto-discovery token files into a search dir to exercise LiveEndpointDiscovery end-to-end
        string discoveryDir = Path.Combine(_rootDir, "live-discovery");
        string gatewayDataDir = Path.Combine(discoveryDir, "data");
        Directory.CreateDirectory(gatewayDataDir);
        File.WriteAllText(Path.Combine(discoveryDir, $"lece-ctl-{clientMock.Port}.token"), clientMock.BearerToken);
        File.WriteAllText(Path.Combine(gatewayDataDir, $".le-gateway-rpc-{gatewayMock.Port}.token"), gatewayMock.BearerToken);

        using var agent = JsonRpcStdioProcess.Start(
            _liveMcpDllPath,
            $"--search-dir \"{discoveryDir}\" --allow-writes");

        // 1. Handshake & resources
        JsonObject init = await agent.RequestAsync(1, "initialize", new JsonObject
        {
            ["protocolVersion"] = "2024-11-05",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "live-debugger-agent", ["version"] = "1.0" },
        });
        Assert.Equal("le-live-mcp", init["result"]!["serverInfo"]!["name"]!.GetValue<string>());
        await agent.NotifyAsync("notifications/initialized", new JsonObject());

        JsonObject ping = await agent.RequestAsync(2, "ping", new JsonObject());
        Assert.NotNull(ping["result"]);

        JsonObject resList = await agent.RequestAsync(3, "resources/list", new JsonObject());
        Assert.Single(resList["result"]!["resources"]!.AsArray());
        JsonObject resState = await agent.RequestAsync(4, "resources/read", new JsonObject { ["uri"] = "le://live/state" });
        string stateText = resState["result"]!["contents"]![0]!["text"]!.GetValue<string>();
        Assert.Contains($"127.0.0.1:{clientMock.Port}", stateText);
        Assert.Contains($"127.0.0.1:{gatewayMock.Port}", stateText);
        Assert.Contains("\"allowWrites\":true", stateText);

        // 2. Audit EVERY SINGLE tool in LiveMcpToolCatalog via tools/list
        JsonObject listResp = await agent.RequestAsync(5, "tools/list", new JsonObject());
        JsonArray listedTools = listResp["result"]!["tools"]!.AsArray();
        var catalogNames = LiveMcpToolCatalog.All.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(catalogNames.Count, listedTools.Count);

        var listedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonNode? node in listedTools)
        {
            JsonObject tool = Assert.IsType<JsonObject>(node);
            AssertValidMcpToolSchema(tool);
            Assert.True(listedNames.Add(tool["name"]!.GetValue<string>()));
        }
        Assert.True(listedNames.SetEquals(catalogNames));

        // 3. Invoke EVERY SINGLE ONE of the 15 live tools in a live-debugging agent loop
        var exercised = new HashSet<string>(StringComparer.Ordinal);
        int reqId = 100;

        async Task<JsonObject> CallOk(string toolName, JsonObject args)
        {
            exercised.Add(toolName);
            JsonObject payload = await agent.CallToolAsync(reqId++, toolName, args, expectToolError: false);
            Assert.True(payload["ok"]!.GetValue<bool>(), $"Live tool '{toolName}' failed: {payload.ToJsonString()}");
            return payload;
        }

        // Read-only telemetry & inspection
        JsonObject cStatus = await CallOk("live_client_status", new JsonObject { ["includeState"] = true });
        Assert.Equal("0.12.0", cStatus["data"]!["health"]!["sdkVersion"]!.GetValue<string>());

        JsonObject cShaders = await CallOk("live_client_shader_errors", new JsonObject { ["limit"] = 10, ["timeoutMs"] = 500 });
        Assert.Equal(1, cShaders["data"]!["count"]!.GetValue<int>());

        JsonObject cEvents = await CallOk("live_client_events_tail", new JsonObject { ["topics"] = "shader,reload", ["limit"] = 10, ["timeoutMs"] = 500 });
        Assert.Equal(2, cEvents["data"]!["count"]!.GetValue<int>());

        JsonObject sStatus = await CallOk("live_server_status", new JsonObject());
        Assert.Equal(4242, sStatus["data"]!["pid"]!.GetValue<int>());

        JsonObject sPlayers = await CallOk("live_server_players", new JsonObject());
        Assert.Equal("ExileHero", sPlayers["data"]!["players"]![0]!["name"]!.GetValue<string>());

        JsonObject sEntities = await CallOk("live_server_entities", new JsonObject { ["player"] = "ExileHero" });
        Assert.Equal(2, sEntities["data"]!["entities"]!.AsArray().Count);

        JsonObject sBuffs = await CallOk("live_server_buffs", new JsonObject { ["entityId"] = "1" });
        Assert.Equal("flask_effect_life", sBuffs["data"]!["value"]![0]!["row"]!.GetValue<string>());

        JsonObject sStats = await CallOk("live_server_stats", new JsonObject { ["entityId"] = "1" });
        Assert.Equal(100, sStats["data"]!["value"]!["areaWritten"]!["maximum_life"]!.GetValue<int>());

        JsonObject sPackets = await CallOk("live_server_packets_tail", new JsonObject { ["limit"] = 5, ["timeoutMs"] = 500 });
        Assert.Equal("0x001a", sPackets["data"]!["packets"]![0]!["opcode"]!.GetValue<string>());

        JsonObject sqlDry = await CallOk("live_server_stage_sql_dryrun", new JsonObject { ["sql"] = "UPDATE items SET name='Test' WHERE id=1;" });
        Assert.True(sqlDry["dryRun"]!.GetValue<bool>());

        // Mutating live hot-reload & command execution loop
        JsonObject putMem = await CallOk("live_client_memory_file_put", new JsonObject
        {
            ["virtualPath"] = "Art/Materials/agent.mat",
            ["text"] = "{\"roughness\":0.2}",
            ["invalidate"] = true,
        });
        Assert.Equal("Art/Materials/agent.mat", putMem["data"]!["virtualPath"]!.GetValue<string>());
        Assert.True(clientMock.MemoryFiles.ContainsKey("Art/Materials/agent.mat"));

        JsonObject hotReload = await CallOk("live_client_hot_reload", new JsonObject
        {
            ["scope"] = "paths",
            ["paths"] = new JsonArray("Art/Materials/agent.mat"),
        });
        Assert.Equal("paths", hotReload["data"]!["scope"]!.GetValue<string>());

        JsonObject delMem = await CallOk("live_client_memory_file_delete", new JsonObject
        {
            ["virtualPath"] = "Art/Materials/agent.mat",
            ["invalidate"] = true,
        });
        Assert.True(delMem["data"]!["cleared"]!.GetValue<bool>());
        Assert.False(clientMock.MemoryFiles.ContainsKey("Art/Materials/agent.mat"));

        JsonObject cmdRes = await CallOk("live_server_cmd", new JsonObject
        {
            ["command"] = "/give chaos_orb 5",
            ["player"] = "ExileHero",
        });
        Assert.Contains("Executed: /give chaos_orb 5", cmdRes["data"]!["lines"]![0]!.GetValue<string>());

        JsonObject sqlApply = await CallOk("live_server_stage_sql_apply", new JsonObject
        {
            ["sql"] = "UPDATE items SET name='Mirror' WHERE id=1;",
            ["reload"] = true,
        });
        Assert.True(sqlApply["data"]!["reloaded"]!.GetValue<bool>());

        // LECE read/inspect routes
        _ = await CallOk("live_lece_state", new JsonObject());
        _ = await CallOk("live_lece_stats", new JsonObject());
        _ = await CallOk("live_lece_entities", new JsonObject());
        _ = await CallOk("live_lece_panels", new JsonObject());
        _ = await CallOk("live_lece_tabs", new JsonObject());
        _ = await CallOk("live_lece_logs", new JsonObject { ["limit"] = 10 });
        _ = await CallOk("live_lece_results", new JsonObject());
        _ = await CallOk("live_lece_packets", new JsonObject());
        _ = await CallOk("live_lece_drift", new JsonObject());
        _ = await CallOk("live_lece_screenshot", new JsonObject { ["includeOverlay"] = true });
        _ = await CallOk("live_lece_wait", new JsonObject { ["condition"] = "in_game", ["timeoutMs"] = 200 });

        // LECE write-gated control routes
        _ = await CallOk("live_lece_cmd", new JsonObject { ["command"] = "/oos" });
        _ = await CallOk("live_lece_overlay", new JsonObject { ["visible"] = true });
        _ = await CallOk("live_lece_input", new JsonObject { ["kind"] = "keypress", ["code"] = 65 });
        _ = await CallOk("live_lece_window", new JsonObject { ["mode"] = "focus" });
        _ = await CallOk("live_lece_action", new JsonObject { ["name"] = "probe" });

        // Core server hot-reload routes
        _ = await CallOk("live_server_reload_world", new JsonObject());
        _ = await CallOk("live_server_reload_mods", new JsonObject());
        _ = await CallOk("live_server_reload_modules", new JsonObject());

        // Prove 100% coverage of all 34 tools in LiveMcpToolCatalog
        Assert.Equal(34, catalogNames.Count);
        Assert.True(exercised.SetEquals(catalogNames),
            $"Missing exercised LiveMCP tools: {string.Join(", ", catalogNames.Except(exercised))}");
    }

    [Fact]
    public async Task JourneyA2_LiveMcp_FaultsAdversarialInputsAndLivenessRecovery()
    {
        using var clientMock = new ConfigurableMockLiveServer("fault-client-token");
        using var gatewayMock = new ConfigurableMockLiveServer("fault-gateway-token");

        using (var agent = JsonRpcStdioProcess.Start(
            _liveMcpDllPath,
            $"--client-url \"{clientMock.BaseUrl}\" --client-token \"{clientMock.BearerToken}\" " +
            $"--server-url \"{gatewayMock.BaseUrl}\" --server-token \"{gatewayMock.BearerToken}\" --allow-writes"))
        {
            _ = await agent.RequestAsync(1, "initialize", new JsonObject());

            // 1. 404 Not Found from remote Gateway
            JsonObject notFound = await agent.CallToolAsync(2, "live_server_buffs", new JsonObject { ["entityId"] = "999999" }, expectToolError: true);
            Assert.Equal(LiveErrorCodes.LiveRemoteError, notFound["errorCode"]!.GetValue<string>());
            Assert.Contains("404", notFound["errorMessage"]!.GetValue<string>());

            // 2. 500 Internal Server Error via fault injection
            gatewayMock.ForceStatusCode = 500;
            JsonObject server500 = await agent.CallToolAsync(3, "live_server_status", new JsonObject(), expectToolError: true);
            Assert.Equal(LiveErrorCodes.LiveRemoteError, server500["errorCode"]!.GetValue<string>());
            Assert.Contains("500", server500["errorMessage"]!.GetValue<string>());
            gatewayMock.ForceStatusCode = 0;

            // 3. Invalid arguments & type checks (including hot-reload 'paths' regression test)
            JsonObject badEntity = await agent.CallToolAsync(4, "live_server_stats", new JsonObject { ["entityId"] = "../evil" }, expectToolError: true);
            Assert.Equal(EditorErrorCodes.InvalidArgument, badEntity["errorCode"]!.GetValue<string>());

            JsonObject badPathsType = await agent.CallToolAsync(5, "live_client_hot_reload", new JsonObject { ["paths"] = "not-an-array" }, expectToolError: true);
            Assert.Equal(EditorErrorCodes.InvalidArgument, badPathsType["errorCode"]!.GetValue<string>());

            JsonObject badPathsElem = await agent.CallToolAsync(6, "live_client_hot_reload", new JsonObject { ["paths"] = new JsonArray(123) }, expectToolError: true);
            Assert.Equal(EditorErrorCodes.InvalidArgument, badPathsElem["errorCode"]!.GetValue<string>());

            JsonObject unsafeSql = await agent.CallToolAsync(7, "live_server_stage_sql_dryrun", new JsonObject { ["sql"] = "DROP TABLE items;" }, expectToolError: true);
            Assert.Equal(EditorErrorCodes.SqlUnsafe, unsafeSql["errorCode"]!.GetValue<string>());

            JsonObject missingCmd = await agent.CallToolAsync(8, "live_server_cmd", new JsonObject(), expectToolError: true);
            Assert.Equal(EditorErrorCodes.InvalidArgument, missingCmd["errorCode"]!.GetValue<string>());

            // 4. Malformed JSON-RPC frame & unknown method
            JsonObject badJson = await agent.SendRawLineAsync("{broken");
            Assert.Equal(-32700, badJson["error"]!["code"]!.GetValue<int>());

            JsonObject badMethod = await agent.RequestAsync(9, "no/such/method", new JsonObject());
            Assert.Equal(-32601, badMethod["error"]!["code"]!.GetValue<int>());

            // 5. Server stays alive and healthy after all errors
            JsonObject alive = await agent.CallToolAsync(10, "live_server_status", new JsonObject());
            Assert.True(alive["ok"]!.GetValue<bool>());
            Assert.Equal(4242, alive["data"]!["pid"]!.GetValue<int>());
        }

        // 6. Unreachable loopback endpoint -> ERR_LIVE_DISCONNECTED
        int unusedPort = GetUnusedLoopbackPort();
        using (var unreachableAgent = JsonRpcStdioProcess.Start(
            _liveMcpDllPath,
            $"--server-url \"http://127.0.0.1:{unusedPort}\" --server-token \"tok\" --read-only"))
        {
            _ = await unreachableAgent.RequestAsync(1, "initialize", new JsonObject());
            JsonObject disc = await unreachableAgent.CallToolAsync(2, "live_server_status", new JsonObject(), expectToolError: true);
            Assert.Equal(LiveErrorCodes.LiveDisconnected, disc["errorCode"]!.GetValue<string>());
        }

        // 7. Non-loopback URL rejected at startup with exit code 2
        CliRunResult nonLoopback = await RunCliAsync(_liveMcpDllPath, "--client-url http://example.com:5000");
        Assert.Equal(2, nonLoopback.ExitCode);
        Assert.Contains(LiveErrorCodes.NonLoopbackUrl, nonLoopback.Stderr);
    }

    // =========================================================================
    // Journey A3 — CLI Agent / Scripting Pipeline (le-editor real subprocess)
    // =========================================================================

    [Fact]
    public async Task JourneyA3_Cli_AllSubcommandsFlagsExitCodesAndCleanJson()
    {
        // 1. Help & zero-arg usage -> exit 0, empty stdout, usage on stderr
        foreach (string helpArgs in new[] { "", "--help", "-h" })
        {
            CliRunResult help = await RunCliAsync(_cliDllPath, helpArgs);
            Assert.Equal(0, help.ExitCode);
            Assert.True(string.IsNullOrWhiteSpace(help.Stdout), $"Expected clean stdout for '{helpArgs}', got: {help.Stdout}");
            Assert.Contains("Usage: le-editor", help.Stderr);
        }

        // 2. inspect -> exit 0, clean JSON stdout
        CliRunResult inspect = await RunCliAsync(_cliDllPath, $"inspect base.ot --workspace \"{_workspaceDir}\"");
        Assert.Equal(0, inspect.ExitCode);
        JsonObject inspectJson = ParseStrictJsonObject(inspect.Stdout);
        Assert.True(inspectJson["ok"]!.GetValue<bool>());
        Assert.Contains("life = 100", inspectJson["data"]!["text"]!.GetValue<string>());

        // 3. validate (valid asset -> exit 0; invalid .ui with rgba() -> exit 1)
        CliRunResult valOk = await RunCliAsync(_cliDllPath, $"validate hud.ui --workspace \"{_workspaceDir}\"");
        Assert.Equal(0, valOk.ExitCode);
        Assert.True(ParseStrictJsonObject(valOk.Stdout)["data"]!["valid"]!.GetValue<bool>());

        File.WriteAllBytes(
            Path.Combine(_workspaceDir, "broken.ui"),
            AssetTextEncoding.EncodeUtf16LeCrlf("<LAYOUT>\nbegin Standard::Frame\n\tid = \"Bad\";\n\tbackground_colour = rgba(1,2,3,4);\nend\n", includeBom: true));
        CliRunResult valFail = await RunCliAsync(_cliDllPath, $"validate broken.ui --workspace \"{_workspaceDir}\"");
        Assert.Equal(LocalExile.Editor.Cli.CliExitCodes.ValidationFailed, valFail.ExitCode);
        Assert.False(ParseStrictJsonObject(valFail.Stdout)["data"]!["valid"]!.GetValue<bool>());

        // 4. diff -> exit 0, clean JSON semantic diff
        CliRunResult diff = await RunCliAsync(_cliDllPath, $"diff zone.env --workspace \"{_workspaceDir}\" --text \"{{\\\"fog\\\":{{\\\"density\\\":0.5}}}}\"");
        Assert.Equal(0, diff.ExitCode);
        Assert.True(ParseStrictJsonObject(diff.Stdout)["ok"]!.GetValue<bool>());

        // 5. patch in --read-only mode -> ERR_READ_ONLY_MODE exit code, disk untouched
        byte[] beforeReadOnly = File.ReadAllBytes(Path.Combine(_workspaceDir, "base.ot"));
        CliRunResult roPatch = await RunCliAsync(_cliDllPath, $"patch base.ot --workspace \"{_workspaceDir}\" --read-only --find \"life = 100\" --replace \"life = 999\"");
        Assert.Equal(LocalExile.Editor.Cli.CliExitCodes.ReadOnlyMode, roPatch.ExitCode);
        JsonObject roPatchJson = ParseStrictJsonObject(roPatch.Stdout);
        Assert.False(roPatchJson["ok"]!.GetValue<bool>());
        Assert.Equal(EditorErrorCodes.ReadOnlyMode, roPatchJson["errorCode"]!.GetValue<string>());
        Assert.Equal(beforeReadOnly, File.ReadAllBytes(Path.Combine(_workspaceDir, "base.ot")));

        // 6. mcp subcommand delegates cleanly to stdio JSON-RPC server
        using (var cliMcp = JsonRpcStdioProcess.Start(_cliDllPath, $"mcp --workspace \"{_workspaceDir}\" --read-only"))
        {
            JsonObject init = await cliMcp.RequestAsync(1, "initialize", new JsonObject());
            Assert.Equal("le-editor-mcp", init["result"]!["serverInfo"]!["name"]!.GetValue<string>());
            JsonObject list = await cliMcp.RequestAsync(2, "tools/list", new JsonObject());
            Assert.Equal(McpToolCatalog.All.Count, list["result"]!["tools"]!.AsArray().Count);
        }

        // 7. Error exit codes & clean error handling
        CliRunResult unknownCmd = await RunCliAsync(_cliDllPath, "boguscmd");
        Assert.Equal(2, unknownCmd.ExitCode);
        Assert.Contains("Unknown command", unknownCmd.Stderr);

        CliRunResult unknownFlag = await RunCliAsync(_cliDllPath, $"inspect base.ot --workspace \"{_workspaceDir}\" --bogus-flag");
        Assert.Equal(2, unknownFlag.ExitCode);

        CliRunResult missingAssetArg = await RunCliAsync(_cliDllPath, $"inspect --workspace \"{_workspaceDir}\"");
        Assert.Equal(2, missingAssetArg.ExitCode);

        CliRunResult missingFile = await RunCliAsync(_cliDllPath, $"inspect does_not_exist.ot --workspace \"{_workspaceDir}\"");
        Assert.Equal(LocalExile.Editor.Cli.CliExitCodes.NotFound, missingFile.ExitCode);
        Assert.Equal(EditorErrorCodes.NotFound, ParseStrictJsonObject(missingFile.Stdout)["errorCode"]!.GetValue<string>());

        CliRunResult traversal = await RunCliAsync(_cliDllPath, $"inspect ..\\..\\Windows\\win.ini --workspace \"{_workspaceDir}\"");
        Assert.Equal(LocalExile.Editor.Cli.CliExitCodes.PathOutsideWorkspace, traversal.ExitCode);
        Assert.Equal(EditorErrorCodes.PathOutsideWorkspace, ParseStrictJsonObject(traversal.Stdout)["errorCode"]!.GetValue<string>());

        string badBundlesDir = Path.Combine(_rootDir, "nonexistent-bundles");
        CliRunResult badBundles = await RunCliAsync(_cliDllPath, $"inspect base.ot --workspace \"{_workspaceDir}\" --bundles \"{badBundlesDir}\"");
        Assert.Equal(LocalExile.Editor.Cli.CliExitCodes.NotFound, badBundles.ExitCode);
        JsonObject badBundlesJson = ParseStrictJsonObject(badBundles.Stdout);
        Assert.False(badBundlesJson["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task JourneyA3_Cli_MultiCommandScriptingPipelineRoundTrip()
    {
        byte[] original = File.ReadAllBytes(Path.Combine(_workspaceDir, "base.ot"));

        // Step 1: inspect baseline
        CliRunResult s1 = await RunCliAsync(_cliDllPath, $"inspect base.ot --workspace \"{_workspaceDir}\"");
        Assert.Equal(0, s1.ExitCode);
        Assert.Contains("life = 100", ParseStrictJsonObject(s1.Stdout)["data"]!["text"]!.GetValue<string>());

        // Step 2: dry-run patch previews without touching disk
        CliRunResult s2 = await RunCliAsync(_cliDllPath, $"patch base.ot --workspace \"{_workspaceDir}\" --allow-writes --dry-run --find \"life = 100\" --replace \"life = 777\"");
        Assert.Equal(0, s2.ExitCode);
        Assert.True(ParseStrictJsonObject(s2.Stdout)["ok"]!.GetValue<bool>());
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(_workspaceDir, "base.ot")));

        // Step 3: apply patch
        CliRunResult s3 = await RunCliAsync(_cliDllPath, $"patch base.ot --workspace \"{_workspaceDir}\" --allow-writes --find \"life = 100\" --replace \"life = 777\"");
        Assert.Equal(0, s3.ExitCode);
        Assert.True(ParseStrictJsonObject(s3.Stdout)["ok"]!.GetValue<bool>());

        // Step 4: validate patched file & verify strict UTF-16LE BOM+CRLF
        CliRunResult s4 = await RunCliAsync(_cliDllPath, $"validate base.ot --workspace \"{_workspaceDir}\"");
        Assert.Equal(0, s4.ExitCode);
        Assert.True(ParseStrictJsonObject(s4.Stdout)["data"]!["valid"]!.GetValue<bool>());
        Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(File.ReadAllBytes(Path.Combine(_workspaceDir, "base.ot")), expectBom: true));

        // Step 5: re-inspect confirms persisted value
        CliRunResult s5 = await RunCliAsync(_cliDllPath, $"inspect base.ot --workspace \"{_workspaceDir}\"");
        Assert.Equal(0, s5.ExitCode);
        Assert.Contains("life = 777", ParseStrictJsonObject(s5.Stdout)["data"]!["text"]!.GetValue<string>());
    }

    // =========================================================================
    // Helpers & Fixtures
    // =========================================================================

    private static void AssertValidMcpToolSchema(JsonObject tool)
    {
        string name = tool["name"]!.GetValue<string>();
        string desc = tool["description"]!.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(name));
        Assert.False(string.IsNullOrWhiteSpace(desc));

        JsonObject schema = Assert.IsType<JsonObject>(tool["inputSchema"]);
        Assert.Equal("object", schema["type"]!.GetValue<string>());
        JsonObject props = Assert.IsType<JsonObject>(schema["properties"]);

        if (schema.TryGetPropertyValue("required", out JsonNode? reqNode) && reqNode is JsonArray reqArr)
        {
            foreach (JsonNode? r in reqArr)
            {
                string reqKey = r!.GetValue<string>();
                Assert.True(props.ContainsKey(reqKey), $"Tool '{name}' marks '{reqKey}' required but omits it from properties.");
            }
        }

        JsonObject annotations = Assert.IsType<JsonObject>(tool["annotations"]);
        Assert.NotNull(annotations["readOnlyHint"]);
        Assert.NotNull(annotations["destructiveHint"]);
    }

    private static JsonObject ParseStrictJsonObject(string stdout)
    {
        Assert.False(string.IsNullOrWhiteSpace(stdout), "Expected JSON on stdout, got empty output.");
        JsonNode? parsed = JsonNode.Parse(stdout);
        return Assert.IsType<JsonObject>(parsed);
    }

    private static int GetUnusedLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<CliRunResult> RunCliAsync(string dllPath, string arguments)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{dllPath}\" {arguments}".Trim())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{dllPath}'.");
        try
        {
            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            return new CliRunResult(proc.ExitCode, stdout, stderr);
        }
        finally
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch { /* ignore */ }
        }
    }

    private static void SeedRichModderWorkspace(string dir)
    {
        File.WriteAllBytes(Path.Combine(dir, "tree.psg"), EditorCoreTests.BuildSamplePsg());

        File.WriteAllBytes(
            Path.Combine(dir, "base.ot"),
            AssetTextEncoding.EncodeUtf16LeCrlf("version 2\nBase\n{\n\tlife = 100\n\tarmor = 50\n}\n", includeBom: true));

        File.WriteAllBytes(
            Path.Combine(dir, "derived.ao"),
            AssetTextEncoding.EncodeUtf16LeCrlf(
                "version 2\nextends \"base.ot\"\nBase\n{\n\tlife = 250\n}\nGEAL\n{\n\ton_hit = {\n\t\tplay_effect(\"spark\");\n\t}\n}\n",
                includeBom: true));

        File.WriteAllBytes(
            Path.Combine(dir, "sample.geal"),
            AssetTextEncoding.EncodeUtf16LeCrlf("local x = 1;\nplay_effect(\"fire\", x);\n", includeBom: true));

        File.WriteAllBytes(
            Path.Combine(dir, "hud.ui"),
            AssetTextEncoding.EncodeUtf16LeCrlf("<LAYOUT>\nbegin Standard::Frame\n\tid = \"HudRoot\";\n\twidth = 320;\nend\n", includeBom: true));

        File.WriteAllBytes(
            Path.Combine(dir, "zone.env"),
            AssetTextEncoding.EncodeUtf16LeCrlf("{\n  \"fog\": {\n    \"density\": 0.1\n  }\n}\n", includeBom: true));

        File.WriteAllBytes(
            Path.Combine(dir, "zone.dgr"),
            AssetTextEncoding.EncodeUtf16LeCrlf("version 19\nSize: 4 4\nNodes: 2\nEdges: 1\n0 0 1 0 \"start\"\n1 1 0 \"end\"\n0 1 0 0\n", includeBom: true));

        File.WriteAllBytes(
            Path.Combine(dir, "sample.mat"),
            AssetTextEncoding.EncodeUtf16LeCrlf(
                "{\n  \"version\": 1,\n  \"defaultgraphinstance\": { \"parent\": \"Art/Shaders/sample.fxgraph\" },\n  \"textures\": [\"Art/Textures/albedo.dds\"]\n}\n",
                includeBom: true));

        const string fxGraphJson = """
            {
              "version": 4,
              "shader_group": ["Default"],
              "nodes": [
                { "type": "ConstantFloat4", "index": 0, "stage": "pixel" },
                { "type": "AlbedoColor", "index": 1, "stage": "pixel" }
              ],
              "links": [
                {
                  "src": { "type": "ConstantFloat4", "index": 0, "stage": "pixel", "variable": "value" },
                  "dst": { "type": "AlbedoColor", "index": 1, "stage": "pixel", "variable": "color" }
                }
              ]
            }
            """;
        File.WriteAllBytes(
            Path.Combine(dir, "sample.fxgraph"),
            AssetTextEncoding.EncodeUtf16LeCrlf(fxGraphJson + "\n", includeBom: true));

        // SQLite world.db (Pooling=False ensures handle is released immediately on Windows)
        string dbPath = Path.Combine(dir, "world.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT); INSERT INTO items VALUES (1, 'Chaos Orb');";
            cmd.ExecuteNonQuery();
        }

        // Valid binary .datc64 table
        Directory.CreateDirectory(Path.Combine(dir, "data"));
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["BaseItemTypes"];
        byte[] datBytes = BuildBaseItemTypesDat(schema,
        [
            ("Metadata/Items/Weapons/Sword1", "Rusted Sword", 10),
            ("Metadata/Items/Weapons/Sword2", "Copper Sword", 20),
        ]);
        File.WriteAllBytes(Path.Combine(dir, "data", "BaseItemTypes.datc64"), datBytes);
    }

    private static byte[] BuildBaseItemTypesDat(Dat64TableSchema schema, IReadOnlyList<(string Id, string Name, int DropLevel)> rows)
    {
        Assert.True(schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol));
        Assert.True(schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol));
        Assert.True(schema.TryResolveColumn("DropLevel", out Dat64ColumnSchema? dropCol));

        byte[] emptyVar = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(emptyVar, Dat64Table.Sentinel);
        var emptyTable = new Dat64Table(0, schema.RowStride, [], emptyVar);
        var patcher = new Dat64TablePatcher(emptyTable);

        foreach ((string id, string name, int dropLevel) in rows)
        {
            byte[] row = new byte[schema.RowStride];
            patcher.SetStringFresh(row, idCol!.Offset, id);
            patcher.SetStringFresh(row, nameCol!.Offset, name);
            Dat64TablePatcher.WriteInt32(row, dropCol!.Offset, dropLevel);
            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    private sealed record CliRunResult(int ExitCode, string Stdout, string Stderr);

    private sealed class JsonRpcStdioProcess : IDisposable
    {
        private readonly Process _process;

        private JsonRpcStdioProcess(Process process) => _process = process;

        public static JsonRpcStdioProcess Start(string dllPath, string arguments)
        {
            var psi = new ProcessStartInfo("dotnet", $"\"{dllPath}\" {arguments}".Trim())
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
            };
            Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to spawn '{dllPath}'.");
            return new JsonRpcStdioProcess(proc);
        }

        public async Task NotifyAsync(string method, JsonObject @params)
        {
            var req = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = method,
                ["params"] = @params,
            };
            await _process.StandardInput.WriteLineAsync(req.ToJsonString());
            await _process.StandardInput.FlushAsync();
        }

        public async Task WriteRawOnlyAsync(string rawLine)
        {
            await _process.StandardInput.WriteLineAsync(rawLine);
            await _process.StandardInput.FlushAsync();
        }

        public async Task<JsonObject> SendRawLineAsync(string rawLine)
        {
            await _process.StandardInput.WriteLineAsync(rawLine);
            await _process.StandardInput.FlushAsync();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            string? line = await _process.StandardOutput.ReadLineAsync(cts.Token);
            Assert.False(string.IsNullOrWhiteSpace(line), $"No stdout response for raw line '{rawLine}'.");
            return JsonNode.Parse(line!)!.AsObject();
        }

        public Task<JsonObject> RequestAsync(int id, string method, JsonObject @params)
        {
            var req = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = @params,
            };
            return SendRawLineAsync(req.ToJsonString());
        }

        public async Task<JsonObject> CallToolAsync(int id, string name, JsonObject arguments, bool expectToolError = false)
        {
            JsonObject resp = await RequestAsync(id, "tools/call", new JsonObject
            {
                ["name"] = name,
                ["arguments"] = arguments,
            });
            JsonObject result = resp["result"]!.AsObject();
            bool isError = result["isError"]?.GetValue<bool>() ?? false;
            string payloadText = result["content"]![0]!["text"]!.GetValue<string>();
            Assert.True(expectToolError == isError, $"Tool '{name}' expected isError={expectToolError}, got {isError}. Payload: {payloadText}");
            return JsonNode.Parse(payloadText)!.AsObject();
        }

        public void Dispose()
        {
            try
            {
                _process.StandardInput.Close();
                if (!_process.WaitForExit(3000))
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch { /* ignore */ }
            _process.Dispose();
        }
    }

    private sealed class InMemoryTestArchive : Dictionary<string, byte[]>, IGameArchiveReader
    {
        public InMemoryTestArchive() : base(StringComparer.OrdinalIgnoreCase) { }

        public int FileCount => Count;

        public bool FileExists(string virtualPath) => ContainsKey(Normalize(virtualPath));

        public bool TryReadFile(string virtualPath, out byte[] data)
        {
            if (TryGetValue(Normalize(virtualPath), out byte[]? found))
            {
                data = (byte[])found.Clone();
                return true;
            }

            data = [];
            return false;
        }

        public byte[] ReadFile(string virtualPath)
            => TryReadFile(virtualPath, out byte[] data) ? data : throw new FileNotFoundException(virtualPath);

        public IReadOnlyList<string> ListPaths(string? prefix = null)
        {
            if (string.IsNullOrEmpty(prefix))
            {
                return Keys.ToList();
            }

            string norm = Normalize(prefix);
            return Keys.Where(k => k.StartsWith(norm, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        public void Dispose() { }

        private static string Normalize(string p) => p.Replace('\\', '/').TrimStart('/');
    }

    private sealed class ConfigurableMockLiveServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public int Port { get; }
        public string BaseUrl => $"http://127.0.0.1:{Port}";
        public string BearerToken { get; }
        public volatile int ForceStatusCode;
        public ConcurrentDictionary<string, byte[]> MemoryFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

        public ConfigurableMockLiveServer(string bearerToken)
        {
            BearerToken = bearerToken;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                    _ = Task.Run(() => HandleClientAsync(client));
                }
                catch
                {
                    break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            await using (NetworkStream stream = client.GetStream())
            {
                try
                {
                    byte[] buf = new byte[64 * 1024];
                    int total = 0;
                    int headerEnd = -1;
                    while (total < buf.Length)
                    {
                        int n = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), _cts.Token).ConfigureAwait(false);
                        if (n <= 0) return;
                        total += n;
                        headerEnd = FindHeaderEnd(buf.AsSpan(0, total));
                        if (headerEnd >= 0) break;
                    }

                    if (headerEnd < 0) return;

                    string headText = Encoding.ASCII.GetString(buf, 0, headerEnd);
                    string[] lines = headText.Split("\r\n");
                    string[] reqParts = lines[0].Split(' ');
                    string method = reqParts[0];
                    string rawPath = reqParts[1];

                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int colon = lines[i].IndexOf(':');
                        if (colon > 0)
                        {
                            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                        }
                    }

                    int contentLen = headers.TryGetValue("content-length", out string? cl)
                        && int.TryParse(cl, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCl)
                        ? parsedCl
                        : 0;

                    byte[] bodyBuf = new byte[contentLen];
                    int bodyStart = headerEnd + 4;
                    int copied = Math.Min(total - bodyStart, contentLen);
                    if (copied > 0) Buffer.BlockCopy(buf, bodyStart, bodyBuf, 0, copied);
                    while (copied < contentLen)
                    {
                        int n = await stream.ReadAsync(bodyBuf.AsMemory(copied, contentLen - copied), _cts.Token).ConfigureAwait(false);
                        if (n <= 0) break;
                        copied += n;
                    }

                    string body = Encoding.UTF8.GetString(bodyBuf, 0, copied);

                    if (!headers.TryGetValue("authorization", out string? auth) ||
                        !string.Equals(auth, $"Bearer {BearerToken}", StringComparison.Ordinal))
                    {
                        await WriteJsonAsync(stream, 401, "Unauthorized", """{"error":"unauthorized"}""").ConfigureAwait(false);
                        return;
                    }

                    int forced = ForceStatusCode;
                    if (forced > 0)
                    {
                        await WriteJsonAsync(stream, forced, "Injected Fault", """{"error":"injected_fault"}""").ConfigureAwait(false);
                        return;
                    }

                    int qIdx = rawPath.IndexOf('?');
                    string path = qIdx >= 0 ? rawPath[..qIdx] : rawPath;
                    string query = qIdx >= 0 ? rawPath[(qIdx + 1)..] : string.Empty;

                    if (method == "GET" && path == "/events/stream")
                    {
                        bool shaderOnly = query.Contains("topics=shader", StringComparison.OrdinalIgnoreCase) && !query.Contains("reload", StringComparison.OrdinalIgnoreCase);
                        var sb = new StringBuilder();
                        sb.Append(": connected\n\n");
                        sb.Append("id: 1\nevent: shader_error\ndata: {\"severity\":\"error\",\"message\":\"HLSL error\",\"frame\":120}\n\n");
                        if (!shaderOnly)
                        {
                            sb.Append("id: 2\nevent: reload_done\ndata: {\"ok\":true,\"scope\":\"all\",\"reloadedCount\":1}\n\n");
                        }

                        await WriteSseAsync(stream, sb.ToString()).ConfigureAwait(false);
                        return;
                    }

                    if (method == "GET" && path == "/packets/stream")
                    {
                        const string sse = ": connected\n\nevent: packet\ndata: {\"dir\":\"S2C\",\"opcode\":\"0x001a\",\"len\":12,\"tsMs\":1000,\"hex\":\"AABB\"}\n\n";
                        await WriteSseAsync(stream, sse).ConfigureAwait(false);
                        return;
                    }

                    (int status, string reason, string json) = DispatchJson(method, path, query, body);
                    await WriteJsonAsync(stream, status, reason, json).ConfigureAwait(false);
                }
                catch { /* ignore disconnect */ }
            }
        }

        private (int Status, string Reason, string Json) DispatchJson(string method, string path, string query, string body)
        {
            if (method == "GET")
            {
                return path switch
                {
                    "/health" => (200, "OK", """{"ok":true,"pid":4242,"sdkVersion":"0.12.0","version":"1.0.0","mutationsEnabled":true}"""),
                    "/state" => (200, "OK", """{"buildVersion":"3.29.3d","frameCount":120}"""),
                    "/stats" => (200, "OK", """{"count":1,"stats":[{"id":1,"value":100}]}"""),
                    "/panels" => (200, "OK", """{"screen":"InGame","inGame":true,"activePanels":"None","overlayVisible":true}"""),
                    "/tabs" => (200, "OK", """{"count":1,"tabs":[{"id":"console","label":"Console","group":"Core","order":0,"ownerModId":""}]}"""),
                    "/logs" => (200, "OK", """{"count":1,"logs":[{"seq":1,"source":"ctl","level":"INFO","message":"ok"}]}"""),
                    "/results" => (200, "OK", """{"available":true,"results":[]}"""),
                    "/packets" => (200, "OK", """{"available":true,"count":0,"packets":[]}"""),
                    "/drift" => (200, "OK", """{"available":true,"driftCount":0}"""),
                    "/areas" => (200, "OK", """{"areas":[{"worldAreaId":"1_1_town","seed":123,"players":[{"id":1,"name":"ExileHero","hp":100,"maxHp":100}]}]}"""),
                    "/entities" => (200, "OK", """{"area":"1_1_town","seed":123,"entities":[{"id":1,"metadataPath":"Player/ExileHero","isPlayer":true},{"id":99,"metadataPath":"Metadata/Monsters/Zombie","isMonster":true}]}"""),
                    "/entities/1" => (200, "OK", """{"id":1,"metadataPath":"Player/ExileHero","stats":{"areaWritten":{"maximum_life":100}},"buffs":[{"instance":1,"row":"flask_effect_life","stacks":1}]}"""),
                    _ => (404, "Not Found", """{"error":"not_found"}"""),
                };
            }

            if (method is "POST" or "PUT")
            {
                JsonObject doc = string.IsNullOrWhiteSpace(body) ? new JsonObject() : JsonNode.Parse(body)!.AsObject();
                if (path.StartsWith("/action/", StringComparison.Ordinal) && path.Length > 8)
                {
                    return (200, "OK", JsonSerializer.Serialize(new { ok = true, action = path[8..] }));
                }

                switch (path)
                {
                    case "/overlay/memory-file":
                    {
                        string vp = doc["virtualPath"]!.GetValue<string>();
                        byte[] bytes = Convert.FromBase64String(doc["contentBase64"]!.GetValue<string>());
                        MemoryFiles[vp] = bytes;
                        return (200, "OK", JsonSerializer.Serialize(new { ok = true, virtualPath = vp, bytes = bytes.Length, invalidated = true }));
                    }
                    case "/overlay/hot-reload":
                    {
                        string scope = doc["scope"]?.GetValue<string>() ?? "all";
                        int count = doc["paths"] is JsonArray arr ? arr.Count : 1;
                        return (200, "OK", JsonSerializer.Serialize(new { ok = true, scope, reloadedCount = count, shaderErrors = Array.Empty<object>() }));
                    }
                    case "/world-db/stage-sql":
                    {
                        string sql = doc["sql"]!.GetValue<string>();
                        bool dryRun = doc["dryRun"]?.GetValue<bool>() ?? true;
                        bool reload = doc["reload"]?.GetValue<bool>() ?? false;
                        return (200, "OK", JsonSerializer.Serialize(new { ok = true, dryRun, reloaded = !dryRun && reload, sqlLength = sql.Length }));
                    }
                    case "/cmd":
                    {
                        string command = doc["command"]!.GetValue<string>();
                        return (200, "OK", JsonSerializer.Serialize(new { ok = true, handled = true, lines = new[] { $"Executed: {command}" } }));
                    }
                    case "/screenshot":
                        return (200, "OK", """{"ok":true,"bytes":4,"pngBase64":"iVBORw=="}""");
                    case "/wait":
                        return (200, "OK", """{"ok":true,"matched":true}""");
                    case "/overlay":
                        return (200, "OK", """{"ok":true,"visible":true}""");
                    case "/input":
                        return (200, "OK", """{"ok":true}""");
                    case "/window":
                        return (200, "OK", """{"ok":true}""");
                    case "/world/reload":
                        return (200, "OK", """{"ok":true,"reloaded":"world"}""");
                    case "/mods/reload":
                        return (200, "OK", """{"ok":true,"reloaded":"mods"}""");
                    case "/modules/reload":
                        return (200, "OK", """{"ok":true,"reloaded":"modules"}""");
                }
            }

            if (method == "DELETE" && path == "/overlay/memory-file")
            {
                string vp = GetQueryParam(query, "virtualPath") ?? string.Empty;
                bool existed = MemoryFiles.TryRemove(vp, out _);
                return (200, "OK", JsonSerializer.Serialize(new { ok = true, virtualPath = vp, cleared = true, existed, invalidated = true }));
            }

            return (404, "Not Found", """{"error":"not_found"}""");
        }

        private static string? GetQueryParam(string query, string key)
        {
            foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq > 0 && string.Equals(part[..eq], key, StringComparison.OrdinalIgnoreCase))
                {
                    return Uri.UnescapeDataString(part[(eq + 1)..]);
                }
            }
            return null;
        }

        private static async Task WriteJsonAsync(NetworkStream stream, int status, string reason, string json)
        {
            byte[] payload = Encoding.UTF8.GetBytes(json);
            string head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
            await stream.WriteAsync(payload).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }

        private static async Task WriteSseAsync(NetworkStream stream, string sseBody)
        {
            byte[] payload = Encoding.UTF8.GetBytes(sseBody);
            string head = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream; charset=utf-8\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
            await stream.WriteAsync(payload).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }

        private static int FindHeaderEnd(ReadOnlySpan<byte> span)
        {
            for (int i = 0; i <= span.Length - 4; i++)
            {
                if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
                    return i;
            }
            return -1;
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { /* ignore */ }
            try { _acceptLoop.Wait(TimeSpan.FromMilliseconds(500)); } catch { /* ignore */ }
            _cts.Dispose();
        }
    }
}
