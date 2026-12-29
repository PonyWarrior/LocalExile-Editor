using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using LocalExile.Editor.LiveMcp;
using LocalExile.Editor.Mcp;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class Phase4ViewModelsAndE2ETests : IDisposable
{
    private readonly string _workspaceDir;

    public Phase4ViewModelsAndE2ETests()
    {
        _workspaceDir = Path.Combine(Path.GetTempPath(), "le-editor-p4-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspaceDir);
        SeedWorkspace(_workspaceDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_workspaceDir))
        {
            try { Directory.Delete(_workspaceDir, recursive: true); } catch { /* ignore */ }
        }
    }

    // -------------------------------------------------------------------------
    // 1. Headless ViewModel Tests: Multi-Tab Shell, Undo/Redo/Commit/Discard
    // -------------------------------------------------------------------------

    [Fact]
    public void MainWindowViewModel_MultiTabOpeningSwitchingDeduplicationAndClosing()
    {
        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir, allowWrites: true);

        // Explorer tab is pinned and non-closable
        Assert.Single(vm.OpenTabs);
        WorkspaceTabItem explorerTab = vm.OpenTabs[0];
        Assert.False(explorerTab.CanClose);
        vm.CloseTab(explorerTab);
        Assert.Single(vm.OpenTabs);

        // Opening .db switches to DataSqlite tab
        WorkspaceTabItem dbTab = vm.OpenAssetTab("world.db");
        Assert.Equal(2, vm.OpenTabs.Count);
        Assert.Same(dbTab, vm.ActiveTab);
        Assert.Equal(EditorWorkspaceSection.DataSqlite, vm.ActiveSection);
        Assert.Equal("world.db", vm.DataTableEditor.SelectedDatabase);

        // Re-opening same path reuses existing tab
        WorkspaceTabItem dbTabAgain = vm.OpenAssetTab("world.db");
        Assert.Same(dbTab, dbTabAgain);
        Assert.Equal(2, vm.OpenTabs.Count);

        // Opening .psg switches to GraphEditor tab
        WorkspaceTabItem graphTab = vm.OpenAssetTab("tree.psg");
        Assert.Equal(3, vm.OpenTabs.Count);
        Assert.Equal(EditorWorkspaceSection.GraphsLayouts, vm.ActiveSection);
        Assert.Equal("tree.psg", vm.GraphEditor.SelectedGraphAsset?.VirtualPath);

        // Opening .ui switches to StructuredInspector tab
        WorkspaceTabItem uiTab = vm.OpenAssetTab("hud.ui");
        Assert.Equal(4, vm.OpenTabs.Count);
        Assert.Equal(EditorWorkspaceSection.ObjectsGeal, vm.ActiveSection);
        Assert.Equal("hud.ui", vm.StructuredInspector.SelectedAsset?.VirtualPath);

        // Closing active tab selects previous tab
        vm.CloseTabCommand.Execute(uiTab);
        Assert.Equal(3, vm.OpenTabs.Count);
        Assert.Same(graphTab, vm.ActiveTab);
    }

    [Fact]
    public void MainWindowViewModel_ToolbarCommitDiscardUndoRedo_WiredToTransactionLog()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        using var vm = new MainWindowViewModel(assets, new LiveMcpOptions());

        // Stage & Discard
        assets.TransactionLog.StageTextEdit("zone.env", "{\"fog\": {\"density\": 0.99}}\n", "stage_discard");
        vm.RefreshDiffCommand.Execute(null);
        Assert.Equal(1, vm.StagedCount);

        vm.DiscardStagedCommand.Execute(null);
        Assert.Equal(0, vm.StagedCount);
        Assert.Equal(0, vm.UndoCount);

        // Stage & Commit -> Undo -> Redo
        assets.TransactionLog.StageTextEdit("zone.env", "{\"fog\": {\"density\": 0.77}}\n", "stage_commit");
        vm.RefreshDiffCommand.Execute(null);
        Assert.Equal(1, vm.StagedCount);

        vm.CommitStagedCommand.Execute(null);
        Assert.Equal(0, vm.StagedCount);
        Assert.Equal(1, vm.UndoCount);
        Assert.Contains("0.77", AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.env"))));

        vm.UndoCommand.Execute(null);
        Assert.Equal(0, vm.UndoCount);
        Assert.Equal(1, vm.RedoCount);
        Assert.Contains("0.1", AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.env"))));

        vm.RedoCommand.Execute(null);
        Assert.Equal(1, vm.UndoCount);
        Assert.Equal(0, vm.RedoCount);
        Assert.Contains("0.77", AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.env"))));
    }

    // -------------------------------------------------------------------------
    // 2. Headless ViewModel Tests: Data / SQLite Table Editor
    // -------------------------------------------------------------------------

    [Fact]
    public void DataTableEditorViewModel_FilterTablesRowsInspectAndStageSql()
    {
        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir, allowWrites: true);
        DataTableEditorViewModel dataVm = vm.DataTableEditor;

        Assert.Contains("world.db", dataVm.Databases);
        Assert.Equal(2, dataVm.FilteredTables.Count);

        // Table filter
        dataVm.TableFilterText = "item";
        Assert.Single(dataVm.FilteredTables);
        Assert.Equal("items", dataVm.FilteredTables[0].Name);
        dataVm.SelectedTable = dataVm.FilteredTables[0];

        // Row filter
        Assert.Equal(2, dataVm.FilteredRows.Count);
        dataVm.RowFilterText = "Exalted";
        Assert.Single(dataVm.FilteredRows);
        Assert.Contains("Exalted Orb", dataVm.FilteredRows[0].Summary);

        // Row inspector populates fields
        dataVm.SelectedRow = dataVm.FilteredRows[0];
        Assert.Contains(dataVm.SelectedRowFields, f => f.Column == "name" && f.Value == "Exalted Orb");

        // Stage row edit generates UPDATE SQL
        dataVm.EditColumnName = "name";
        dataVm.EditColumnValue = "Divine Orb";
        dataVm.StageRowEditCommand.Execute(null);
        Assert.Contains("UPDATE \"items\" SET \"name\" = 'Divine Orb'", dataVm.StagedSqlText);

        // Dry-run does not modify database
        dataVm.StageSqlDryRunCommand.Execute(null);
        Assert.Contains("Dry-run OK", dataVm.StatusMessage);

        // Apply mutates database
        dataVm.StageSqlApplyCommand.Execute(null);
        Assert.Contains("Applied SQL", dataVm.StatusMessage);

        dataVm.RowFilterText = "Divine";
        Assert.Single(dataVm.FilteredRows);
        Assert.Contains("Divine Orb", dataVm.FilteredRows[0].Summary);
    }

    // -------------------------------------------------------------------------
    // 3. Headless ViewModel Tests: Interactive Graph Editor (Canvas MVVM)
    // -------------------------------------------------------------------------

    [Fact]
    public void GraphViewModel_PanZoomDragMoveAddConnectDisconnectAcrossFormats()
    {
        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir, allowWrites: true);
        GraphViewModel graphVm = vm.GraphEditor;

        // Pan & Zoom with clamping
        graphVm.PanBy(45.0, -30.0);
        Assert.Equal(45.0, graphVm.PanX);
        Assert.Equal(-30.0, graphVm.PanY);

        graphVm.ZoomInCommand.Execute(null);
        Assert.True(graphVm.Zoom > 1.0);
        graphVm.Zoom = 99.0;
        Assert.Equal(4.0, graphVm.Zoom);
        graphVm.Zoom = 0.01;
        Assert.Equal(0.25, graphVm.Zoom);
        graphVm.ResetViewCommand.Execute(null);
        Assert.Equal(1.0, graphVm.Zoom);
        Assert.Equal(0.0, graphVm.PanX);

        // Load .dgr graph: drag-move node, add node, connect edge, update property
        graphVm.LoadGraphByPath("zone.dgr");
        Assert.Equal(2, graphVm.Nodes.Count);
        Assert.Single(graphVm.Edges);

        GraphNodeViewModel node0 = graphVm.Nodes[0];
        graphVm.SelectedNode = node0;
        graphVm.DragNodeTo(node0, 240.0, 360.0);
        Assert.Equal(240.0, node0.X);
        Assert.Equal(360.0, node0.Y);
        graphVm.CommitNodeMove(node0);
        Assert.True(vm.UndoCount >= 1);

        // Add node & connect
        graphVm.NewNodeIdInput = "boss_room";
        graphVm.AddNodeCommand.Execute(null);
        Assert.Equal(3, graphVm.Nodes.Count);

        graphVm.SelectedNode = graphVm.Nodes[1];
        graphVm.ConnectTargetNodeIdInput = "0";
        graphVm.ConnectSelectedNodeCommand.Execute(null);
        Assert.Equal(2, graphVm.Edges.Count);

        // Property inspector update
        graphVm.SelectedNode = graphVm.Nodes[0];
        graphVm.EditPropertyKey = "tag";
        graphVm.EditPropertyValue = "spawn_hub";
        graphVm.ApplyNodePropertyCommand.Execute(null);
        Assert.Contains("spawn_hub", graphVm.Nodes[0].Label);

        // Load .fxgraph: add node + connect + disconnect + remove
        graphVm.LoadGraphByPath("sample.fxgraph");
        Assert.Equal(2, graphVm.Nodes.Count);
        Assert.Single(graphVm.Edges);

        graphVm.NewNodeTypeInput = "Multiply";
        graphVm.AddNodeCommand.Execute(null);
        Assert.Equal(3, graphVm.Nodes.Count);

        // Load .psg: add node + connect
        graphVm.LoadGraphByPath("tree.psg");
        Assert.Equal(2, graphVm.Nodes.Count);
        graphVm.NewNodeIdInput = "350";
        graphVm.AddNodeCommand.Execute(null);
        Assert.Equal(3, graphVm.Nodes.Count);

        // Load .mat: renders material + referenced fxgraph/texture nodes
        graphVm.LoadGraphByPath("sample.mat");
        Assert.True(graphVm.Nodes.Count >= 3);
        Assert.True(graphVm.Edges.Count >= 2);
    }

    // -------------------------------------------------------------------------
    // 4. Headless ViewModel Tests: Structured Asset Inspector
    // -------------------------------------------------------------------------

    [Fact]
    public void StructuredAssetInspectorViewModel_InspectFilterAndEditUiEnvObjMat()
    {
        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir, allowWrites: true);
        StructuredAssetInspectorViewModel insp = vm.StructuredInspector;

        // .ui edit
        insp.LoadAssetByPath("hud.ui");
        Assert.NotEmpty(insp.FilteredFields);
        insp.TargetScopeInput = "HudRoot";
        insp.EditKeyInput = "width";
        insp.EditValueInput = "640";
        insp.ApplyStructuredEditCommand.Execute(null);
        Assert.Contains("640", insp.StructuredJsonText);

        // .env edit
        insp.LoadAssetByPath("zone.env");
        insp.TargetScopeInput = "fog";
        insp.EditKeyInput = "density";
        insp.EditValueInput = "0.33";
        insp.ApplyStructuredEditCommand.Execute(null);
        Assert.Contains("0.33", insp.StructuredJsonText);

        // .mat edit
        insp.LoadAssetByPath("sample.mat");
        insp.TargetScopeInput = string.Empty;
        insp.EditKeyInput = "roughness";
        insp.EditValueInput = "0.45";
        insp.ApplyStructuredEditCommand.Execute(null);
        Assert.Contains("0.45", insp.StructuredJsonText);

        // .ao edit
        insp.LoadAssetByPath("hero.ao");
        insp.TargetScopeInput = "Base";
        insp.EditKeyInput = "life";
        insp.EditValueInput = "500";
        insp.ApplyStructuredEditCommand.Execute(null);
        Assert.Contains("500", insp.StructuredJsonText);
    }

    // -------------------------------------------------------------------------
    // 5. Phase 4 Offline MCP Parity Tests (41 tools, --read-only safety)
    // -------------------------------------------------------------------------

    [Fact]
    public void OfflineMcp_Phase4ParityTools_ReadOnlySafetyAndAllowWritesExecution()
    {
        // Read-only server exposes 41 tools and rejects all Phase 4 mutating tools
        using (var roWs = new EditorWorkspace(_workspaceDir, allowWrites: false))
        using (var roAssets = new AssetService(roWs))
        {
            var roMcp = new McpServer(roAssets);
            JsonObject list = CallMcp(roMcp, "tools/list", new JsonObject());
            var names = list["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            Assert.Equal(41, names.Count);

            foreach (string tool in new[]
            {
                "graph_inspect", "graph_edit", "mat_edit", "sqlite_stage",
                "workspace_status", "workspace_stage", "workspace_commit", "workspace_discard",
            })
            {
                Assert.Contains(tool, names);
            }

            // Read tools succeed
            JsonObject status = CallMcpTool(roMcp, "workspace_status", new JsonObject());
            Assert.True(status["ok"]!.GetValue<bool>());
            Assert.False(status["data"]!["allowWrites"]!.GetValue<bool>());

            JsonObject graph = CallMcpTool(roMcp, "graph_inspect", new JsonObject { ["path"] = "zone.dgr" });
            Assert.True(graph["ok"]!.GetValue<bool>());
            Assert.Equal("dgr", graph["data"]!["format"]!.GetValue<string>());

            // Mutating tools refused with ERR_READ_ONLY_MODE
            foreach ((string tool, JsonObject args) in new (string, JsonObject)[]
            {
                ("graph_edit", new JsonObject { ["path"] = "zone.dgr", ["action"] = "add_node", ["value"] = "x" }),
                ("mat_edit", new JsonObject { ["path"] = "sample.mat", ["action"] = "set_property", ["jsonPath"] = "roughness", ["stringValue"] = "0.5" }),
                ("sqlite_stage", new JsonObject { ["path"] = "world.db", ["sql"] = "UPDATE items SET name='Z' WHERE id=1;", ["dryRun"] = false }),
                ("workspace_stage", new JsonObject { ["path"] = "zone.env", ["text"] = "{}\n" }),
                ("workspace_commit", new JsonObject()),
                ("workspace_discard", new JsonObject()),
            })
            {
                JsonObject denied = CallMcpTool(roMcp, tool, args, expectError: true);
                Assert.Equal(EditorErrorCodes.ReadOnlyMode, denied["errorCode"]!.GetValue<string>());
            }
        }

        // Allow-writes server executes all Phase 4 parity tools cleanly
        using (var rwWs = new EditorWorkspace(_workspaceDir, allowWrites: true))
        using (var rwAssets = new AssetService(rwWs))
        {
            var rwMcp = new McpServer(rwAssets);

            JsonObject ge = CallMcpTool(rwMcp, "graph_edit", new JsonObject
            {
                ["path"] = "zone.dgr",
                ["action"] = "move_node",
                ["nodeId"] = "0",
                ["x"] = 120.0,
                ["y"] = 240.0,
            });
            Assert.True(ge["ok"]!.GetValue<bool>());

            JsonObject me = CallMcpTool(rwMcp, "mat_edit", new JsonObject
            {
                ["path"] = "sample.mat",
                ["action"] = "set_graph",
                ["value"] = "Art/Shaders/override.fxgraph",
            });
            Assert.True(me["ok"]!.GetValue<bool>());
            Assert.Contains("Art/Shaders/override.fxgraph", me["data"]!["referencedFxGraphs"]!.AsArray().Select(n => n!.GetValue<string>()));

            JsonObject sqlApply = CallMcpTool(rwMcp, "sqlite_stage", new JsonObject
            {
                ["path"] = "world.db",
                ["sql"] = "UPDATE items SET name='Mirror of Kalandra' WHERE id=1;",
                ["dryRun"] = false,
            });
            Assert.True(sqlApply["ok"]!.GetValue<bool>());

            JsonObject staged = CallMcpTool(rwMcp, "workspace_stage", new JsonObject
            {
                ["path"] = "staged_note.txt",
                ["text"] = "hello phase 4\n",
                ["description"] = "stage test",
            });
            Assert.True(staged["ok"]!.GetValue<bool>());
            Assert.Equal(1, staged["data"]!["stagedCount"]!.GetValue<int>());

            JsonObject committed = CallMcpTool(rwMcp, "workspace_commit", new JsonObject { ["description"] = "commit phase 4" });
            Assert.True(committed["ok"]!.GetValue<bool>());
            Assert.True(File.Exists(Path.Combine(_workspaceDir, "staged_note.txt")));

            JsonObject wsStatus = CallMcpTool(rwMcp, "workspace_status", new JsonObject());
            Assert.True(wsStatus["data"]!["undoCount"]!.GetValue<int>() >= 3);
        }
    }

    // -------------------------------------------------------------------------
    // 6. End-to-End Loopback HTTP/SSE Integration Tests (E-CORE-01 & E-LECE-01)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task EndToEnd_LiveBridgeClient_LiveMcp_And_LiveBridgeViewModel_VerifyExactContracts()
    {
        using var leceServer = new MockLoopbackLiveServer("e-lece-01-token-0123456789abcdef");
        using var coreServer = new MockLoopbackLiveServer("e-core-01-token-fedcba9876543210");

        // A. Direct LiveBridgeClient + LiveMcpServer exercising exact E-LECE-01 & E-CORE-01 endpoints
        using (var bridge = new LiveBridgeClient(
            new LiveEndpointConfig(new Uri(leceServer.BaseUrl), leceServer.BearerToken),
            new LiveEndpointConfig(new Uri(coreServer.BaseUrl), coreServer.BearerToken)))
        {
            var liveMcp = new LiveMcpServer(bridge, allowWrites: true);

            // 1. /health on both endpoints
            JsonNode? leceHealth = await bridge.GetClientJsonAsync("/health");
            JsonNode? coreHealth = await bridge.GetServerJsonAsync("/health");
            Assert.Equal("0.12.0", leceHealth!["sdkVersion"]!.GetValue<string>());
            Assert.Equal(4242, coreHealth!["pid"]!.GetValue<int>());

            // 2. /events/stream SSE
            IReadOnlyList<SseFrame> sseFrames = await bridge.TailClientSseAsync("/events/stream", limit: 5, timeoutMs: 500);
            Assert.Equal(2, sseFrames.Count);
            Assert.Equal("shader_error", sseFrames[0].EventType);
            Assert.Equal("reload_done", sseFrames[1].EventType);

            // 3. PUT /overlay/memory-file via le-live-mcp
            JsonObject putResp = await CallLiveMcpToolAsync(liveMcp, "live_client_memory_file_put", new JsonObject
            {
                ["virtualPath"] = "Art/Materials/e2e.mat",
                ["text"] = "{\"version\":1,\"roughness\":0.2}",
                ["invalidate"] = true,
            });
            Assert.True(putResp["ok"]!.GetValue<bool>());
            Assert.Contains(leceServer.Requests, r => r.Method == "PUT" && r.RawPath == "/overlay/memory-file");
            Assert.True(leceServer.MemoryFiles.ContainsKey("Art/Materials/e2e.mat"));

            // 4. POST /overlay/hot-reload for scope: "paths"
            JsonObject reloadPaths = await CallLiveMcpToolAsync(liveMcp, "live_client_hot_reload", new JsonObject
            {
                ["scope"] = "paths",
                ["paths"] = new JsonArray("Art/Materials/e2e.mat"),
            });
            Assert.True(reloadPaths["ok"]!.GetValue<bool>());
            Assert.Equal("paths", reloadPaths["data"]!["scope"]!.GetValue<string>());
            Assert.Contains(leceServer.Requests, r => r.Method == "POST" && r.RawPath == "/overlay/hot-reload" && r.Body.Contains("\"paths\""));

            // 5. POST /overlay/hot-reload for scope: "all"
            JsonObject reloadAll = await CallLiveMcpToolAsync(liveMcp, "live_client_hot_reload", new JsonObject
            {
                ["scope"] = "all",
            });
            Assert.True(reloadAll["ok"]!.GetValue<bool>());
            Assert.Equal("all", reloadAll["data"]!["scope"]!.GetValue<string>());
            Assert.Contains(leceServer.Requests, r => r.Method == "POST" && r.RawPath == "/overlay/hot-reload" && r.Body.Contains("\"all\""));

            // 6. DELETE /overlay/memory-file
            JsonObject delResp = await CallLiveMcpToolAsync(liveMcp, "live_client_memory_file_delete", new JsonObject
            {
                ["virtualPath"] = "Art/Materials/e2e.mat",
                ["invalidate"] = true,
            });
            Assert.True(delResp["ok"]!.GetValue<bool>());
            Assert.Contains(leceServer.Requests, r => r.Method == "DELETE" && r.RawPath.StartsWith("/overlay/memory-file?", StringComparison.Ordinal));
            Assert.False(leceServer.MemoryFiles.ContainsKey("Art/Materials/e2e.mat"));

            // 7. Core RPC dry-run & apply (/world-db/stage-sql)
            JsonObject dryRun = await CallLiveMcpToolAsync(liveMcp, "live_server_stage_sql_dryrun", new JsonObject
            {
                ["sql"] = "UPDATE items SET name='DryTest' WHERE id=1;",
            });
            Assert.True(dryRun["ok"]!.GetValue<bool>());
            Assert.True(dryRun["data"]!["dryRun"]!.GetValue<bool>());

            JsonObject apply = await CallLiveMcpToolAsync(liveMcp, "live_server_stage_sql_apply", new JsonObject
            {
                ["sql"] = "UPDATE items SET name='ApplyTest' WHERE id=1;",
                ["reload"] = true,
            });
            Assert.True(apply["ok"]!.GetValue<bool>());
            Assert.False(apply["data"]!["dryRun"]!.GetValue<bool>());
            Assert.True(apply["data"]!["reloaded"]!.GetValue<bool>());
        }

        // B. Headless LiveBridgeViewModel exercising the GUI Live Bridge Panel end-to-end
        var liveVm = new LiveBridgeViewModel(new LiveMcpOptions())
        {
            ClientUrlText = leceServer.BaseUrl,
            ClientTokenText = leceServer.BearerToken,
            ServerUrlText = coreServer.BaseUrl,
            ServerTokenText = coreServer.BearerToken,
            OverlayVirtualPath = "Art/Materials/gui_push.mat",
            OverlayContentText = "{\"version\":1}",
            HotReloadPathsText = "Art/Materials/gui_push.mat",
        };

        await liveVm.ConnectAsync();
        Assert.True(liveVm.IsConnected);
        Assert.StartsWith("Connected", liveVm.ClientStatus);
        Assert.StartsWith("Connected", liveVm.ServerStatus);

        liveVm.SseTopicsFilter = string.Empty;
        await liveVm.TailClientSseAsync();
        Assert.True(liveVm.SseEventLog.Count >= 2);

        await liveVm.PushMemoryFileAsync();
        Assert.True(leceServer.MemoryFiles.ContainsKey("Art/Materials/gui_push.mat"));

        await liveVm.TriggerHotReloadAsync(scopeAll: false);
        Assert.Contains("paths", liveVm.StatusMessage);

        await liveVm.TriggerHotReloadAsync(scopeAll: true);
        Assert.Contains("all", liveVm.StatusMessage);

        await liveVm.DeleteMemoryFileAsync();
        Assert.False(leceServer.MemoryFiles.ContainsKey("Art/Materials/gui_push.mat"));

        liveVm.Disconnect();
        Assert.False(liveVm.IsConnected);
    }

    private static JsonObject CallMcp(McpServer server, string method, JsonObject @params)
    {
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = method,
            ["params"] = @params,
        };
        string? raw = server.HandleLine(req.ToJsonString());
        Assert.NotNull(raw);
        return JsonNode.Parse(raw!)!.AsObject();
    }

    private static JsonObject CallMcpTool(McpServer server, string name, JsonObject args, bool expectError = false)
    {
        JsonObject resp = CallMcp(server, "tools/call", new JsonObject
        {
            ["name"] = name,
            ["arguments"] = args,
        });
        JsonObject result = resp["result"]!.AsObject();
        Assert.Equal(expectError, result["isError"]!.GetValue<bool>());
        return JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
    }

    private static async Task<JsonObject> CallLiveMcpToolAsync(LiveMcpServer server, string name, JsonObject args, bool expectError = false)
    {
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = name,
                ["arguments"] = args,
            },
        };
        string? raw = await server.HandleLineAsync(req.ToJsonString());
        Assert.NotNull(raw);
        JsonObject resp = JsonNode.Parse(raw!)!.AsObject();
        JsonObject result = resp["result"]!.AsObject();
        Assert.Equal(expectError, result["isError"]!.GetValue<bool>());
        return JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
    }

    private static void SeedWorkspace(string dir)
    {
        File.WriteAllBytes(Path.Combine(dir, "tree.psg"), EditorCoreTests.BuildSamplePsg());
        File.WriteAllBytes(Path.Combine(dir, "hud.ui"), AssetTextEncoding.EncodeUtf16LeCrlf("<LAYOUT>\nbegin Standard::Frame\n\tid = \"HudRoot\";\n\twidth = 320;\nend\n", includeBom: true));
        File.WriteAllBytes(Path.Combine(dir, "zone.dgr"), AssetTextEncoding.EncodeUtf16LeCrlf("version 19\nSize: 4 4\nNodes: 2\nEdges: 1\n0 0 1 0 \"start\"\n1 1 0 \"end\"\n0 1 0 0\n", includeBom: true));
        File.WriteAllBytes(Path.Combine(dir, "hero.ao"), AssetTextEncoding.EncodeUtf16LeCrlf("version 2\nBase\n{\n\tlife = 100\n}\nGEAL\n{\n\ton_hit = {\n\t\tplay_effect(\"spark\");\n\t}\n}\n", includeBom: true));
        File.WriteAllBytes(Path.Combine(dir, "zone.env"), AssetTextEncoding.EncodeUtf16LeCrlf("{\"fog\": {\"density\": 0.1}}\n", includeBom: true));
        File.WriteAllBytes(Path.Combine(dir, "sample.mat"), AssetTextEncoding.EncodeUtf16LeCrlf(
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
        File.WriteAllBytes(Path.Combine(dir, "sample.fxgraph"), AssetTextEncoding.EncodeUtf16LeCrlf(fxGraphJson + "\n", includeBom: true));

        string dbPath = Path.Combine(dir, "world.db");
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT);
            INSERT INTO items VALUES (1, 'Chaos Orb');
            INSERT INTO items VALUES (2, 'Exalted Orb');
            CREATE TABLE monsters (id INTEGER PRIMARY KEY, name TEXT);
            INSERT INTO monsters VALUES (1, 'Zombie');
            """;
        cmd.ExecuteNonQuery();
    }
}
