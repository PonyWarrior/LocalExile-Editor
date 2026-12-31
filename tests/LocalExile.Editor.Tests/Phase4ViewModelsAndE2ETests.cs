using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Graphs;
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

        // Row inspector populates inline fields (PK read-only, non-PK editable, none modified initially)
        dataVm.SelectedRow = dataVm.FilteredRows[0];
        DataTableRowField idField = Assert.Single(dataVm.SelectedRowFields, f => f.Column == "id");
        DataTableRowField nameField = Assert.Single(dataVm.SelectedRowFields, f => f.Column == "name");
        Assert.True(idField.IsReadOnly);
        Assert.False(nameField.IsReadOnly);
        Assert.Equal("Exalted Orb", nameField.Value);
        Assert.False(dataVm.HasModifiedRowFields);
        Assert.False(dataVm.StageRowEditCommand.CanExecute(null));

        // Inline edit + Stage SQL generates UPDATE SQL
        nameField.Value = "Divine Orb";
        Assert.True(nameField.IsModified);
        Assert.True(dataVm.HasModifiedRowFields);
        Assert.True(dataVm.StageRowEditCommand.CanExecute(null));
        dataVm.StageRowEditCommand.Execute(null);
        Assert.Equal("UPDATE \"items\" SET \"name\" = 'Divine Orb' WHERE \"id\" = 2;", dataVm.StagedSqlText);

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

    [Fact]
    public void DataTableEditorViewModel_InlineEditMultipleFieldsResetAndApplyRowChanges()
    {
        string dbPath = Path.Combine(_workspaceDir, "world.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE stats_test (id INTEGER PRIMARY KEY, label TEXT, power INTEGER, note TEXT);
                INSERT INTO stats_test VALUES (10, 'Alpha', 100, 'keep');
                INSERT INTO stats_test VALUES (20, 'Beta', 200, NULL);
                """;
            cmd.ExecuteNonQuery();
        }

        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir, allowWrites: true);
        DataTableEditorViewModel dataVm = vm.DataTableEditor;

        // Verify no hardcoded "Life"/"224" defaults exist on initial state
        Assert.DoesNotContain("Life", dataVm.StagedSqlText, StringComparison.Ordinal);
        Assert.DoesNotContain("224", dataVm.StagedSqlText, StringComparison.Ordinal);
        Assert.False(dataVm.HasModifiedRowFields);

        dataVm.SelectedTable = Assert.Single(dataVm.FilteredTables, t => t.Name == "stats_test");
        dataVm.SelectedRow = Assert.Single(dataVm.FilteredRows, r => r.Values["id"] == "10");

        DataTableRowField idField = Assert.Single(dataVm.SelectedRowFields, f => f.Column == "id");
        DataTableRowField labelField = Assert.Single(dataVm.SelectedRowFields, f => f.Column == "label");
        DataTableRowField powerField = Assert.Single(dataVm.SelectedRowFields, f => f.Column == "power");
        DataTableRowField noteField = Assert.Single(dataVm.SelectedRowFields, f => f.Column == "note");

        // Primary key column is read-only and ignores writes
        Assert.True(idField.IsReadOnly);
        idField.Value = "999";
        Assert.Equal("10", idField.Value);
        Assert.False(idField.IsModified);

        // Edit multiple fields and verify Reset reverts them cleanly
        labelField.Value = "Alpha's Prime";
        powerField.Value = "350";
        Assert.True(dataVm.HasModifiedRowFields);
        Assert.True(dataVm.ResetRowEditsCommand.CanExecute(null));
        Assert.True(dataVm.ApplyRowChangesCommand.CanExecute(null));

        dataVm.ResetRowEditsCommand.Execute(null);
        Assert.Equal("Alpha", labelField.Value);
        Assert.Equal("100", powerField.Value);
        Assert.False(dataVm.HasModifiedRowFields);
        Assert.False(dataVm.ResetRowEditsCommand.CanExecute(null));
        Assert.False(dataVm.ApplyRowChangesCommand.CanExecute(null));

        // Edit 2 fields (leaving 'note' untouched) and verify Stage SQL includes ONLY modified columns with proper SQLite quoting
        labelField.Value = "Alpha's Prime";
        powerField.Value = "350";
        dataVm.StageRowEditCommand.Execute(null);
        Assert.Equal(
            "UPDATE \"stats_test\" SET \"label\" = 'Alpha''s Prime', \"power\" = 350 WHERE \"id\" = 10;",
            dataVm.StagedSqlText);
        Assert.DoesNotContain("\"note\"", dataVm.StagedSqlText, StringComparison.Ordinal);

        // Also test setting a nullable field to NULL and applying directly via ApplyRowChangesCommand
        noteField.Value = "NULL";
        dataVm.ApplyRowChangesCommand.Execute(null);
        Assert.Contains("Applied 3 field change(s)", dataVm.StatusMessage);
        Assert.Equal(
            "UPDATE \"stats_test\" SET \"label\" = 'Alpha''s Prime', \"power\" = 350, \"note\" = NULL WHERE \"id\" = 10;",
            dataVm.StagedSqlText);

        // Table refreshed and edited row remains selected with clean unmodified values
        Assert.NotNull(dataVm.SelectedRow);
        Assert.Equal("10", dataVm.SelectedRow!.Values["id"]);
        Assert.Equal("Alpha's Prime", dataVm.SelectedRow.Values["label"]);
        Assert.Equal("350", dataVm.SelectedRow.Values["power"]);
        Assert.Equal("NULL", dataVm.SelectedRow.Values["note"]);
        Assert.False(dataVm.HasModifiedRowFields);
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
        Assert.Equal(GraphViewModel.MaxZoom, graphVm.Zoom);
        graphVm.Zoom = 0.001;
        Assert.Equal(GraphViewModel.MinZoom, graphVm.Zoom);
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

    [Fact]
    public void GraphViewModel_PsgDiscoveryNeverTruncatedByMatFiles_AndOpenPassiveTreesSelectsDefault()
    {
        string isolatedDir = Path.Combine(Path.GetTempPath(), $"le-psg-discovery-{Guid.NewGuid():N}");
        Directory.CreateDirectory(isolatedDir);
        try
        {
            // Seed 225 .mat files alphabetically before metadata/*.psg to prove limit:200 never hides .psg files.
            string artDir = Path.Combine(isolatedDir, "art", "materials");
            Directory.CreateDirectory(artDir);
            for (int i = 0; i < 225; i++)
            {
                File.WriteAllText(Path.Combine(artDir, $"aaa_{i:D3}.mat"), "{\"version\":1,\"defaultgraphinstance\":{}}");
            }

            string metaDir = Path.Combine(isolatedDir, "metadata");
            string altDir = Path.Combine(metaDir, "alternateskillgraphs");
            string atlasDir = Path.Combine(metaDir, "atlasskillgraphs");
            Directory.CreateDirectory(metaDir);
            Directory.CreateDirectory(altDir);
            Directory.CreateDirectory(atlasDir);
            var psgDoc = new PassiveSkillGraphDocument(
                Version: 3,
                Kind: 0,
                Orbits: [1, 6, 16, 16, 40],
                Roots: [100],
                Groups:
                [
                    new PassiveSkillGraphGroup(0f, 0f, 0, 0, 0,
                    [
                        new PassiveSkillGraphNode(100, 0, 0, [101, 102]),
                        new PassiveSkillGraphNode(101, 1, 0, [102]),
                        new PassiveSkillGraphNode(102, 1, 3, []),
                    ]),
                ]);
            byte[] psgBytes = PassiveSkillGraphCodec.Instance.Write(psgDoc);
            File.WriteAllBytes(Path.Combine(altDir, "customascendancypassiveskillgraph.psg"), psgBytes);
            File.WriteAllBytes(Path.Combine(atlasDir, "atlasskillgraph.psg"), psgBytes);
            File.WriteAllBytes(Path.Combine(metaDir, "passiveskillgraph.psg"), psgBytes);

            using var vm = MainWindowViewModel.CreateDefault(isolatedDir, allowWrites: true);
            GraphViewModel graphVm = vm.GraphEditor;

            // Under "All" filter, .psg files MUST appear first (never truncated by 225 .mat files)
            // with passiveskillgraph.psg pinned #1 and atlasskillgraph.psg pinned #2 ahead of alternate graphs.
            Assert.Equal("metadata/passiveskillgraph.psg", graphVm.GraphAssets[0].VirtualPath);
            Assert.Equal("metadata/atlasskillgraphs/atlasskillgraph.psg", graphVm.GraphAssets[1].VirtualPath);
            Assert.Equal("metadata/alternateskillgraphs/customascendancypassiveskillgraph.psg", graphVm.GraphAssets[2].VirtualPath);
            Assert.Equal("metadata/passiveskillgraph.psg", graphVm.SelectedGraphAsset!.VirtualPath);

            // Extension filter + path search filter work accurately.
            graphVm.ActiveExtensionFilter = ".psg";
            Assert.Equal(3, graphVm.GraphAssets.Count);
            Assert.Equal("metadata/passiveskillgraph.psg", graphVm.GraphAssets[0].VirtualPath);
            Assert.Equal("metadata/atlasskillgraphs/atlasskillgraph.psg", graphVm.GraphAssets[1].VirtualPath);
            graphVm.AssetSearchQuery = "atlas";
            Assert.Single(graphVm.GraphAssets);
            Assert.Equal("metadata/atlasskillgraphs/atlasskillgraph.psg", graphVm.GraphAssets[0].VirtualPath);

            // Dedicated nav command resets to .psg and auto-selects metadata/passiveskillgraph.psg when non-psg active.
            graphVm.AssetSearchQuery = string.Empty;
            graphVm.ActiveExtensionFilter = ".mat";
            Assert.Equal(".mat", Path.GetExtension(graphVm.SelectedGraphAsset!.VirtualPath));

            vm.OpenPassiveTrees();
            Assert.Equal(EditorWorkspaceSection.GraphsLayouts, vm.ActiveSection);
            Assert.True(graphVm.IsFilterPsg);
            Assert.Equal("metadata/passiveskillgraph.psg", graphVm.SelectedGraphAsset!.VirtualPath);
            Assert.True(vm.IsPassiveTreesNavSelected);
        }
        finally
        {
            try { Directory.Delete(isolatedDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void GraphService_PsgOrbitPositioningSeparatesNodesInSameGroup_AndRoundTripsEdits()
    {
        string isolatedDir = Path.Combine(Path.GetTempPath(), $"le-psg-orbits-{Guid.NewGuid():N}");
        Directory.CreateDirectory(isolatedDir);
        try
        {
            var doc = new PassiveSkillGraphDocument(
                Version: 3,
                Kind: 0,
                Orbits: [1, 6, 16, 16, 40],
                Roots: [10],
                Groups:
                [
                    new PassiveSkillGraphGroup(-2500f, 1800f, 0, 0, 0,
                    [
                        new PassiveSkillGraphNode(10, 0, 0, [11, 12, 13]),
                        new PassiveSkillGraphNode(11, 1, 0, [12]),
                        new PassiveSkillGraphNode(12, 1, 2, [13]),
                        new PassiveSkillGraphNode(13, 2, 4, []),
                    ]),
                ]);
            File.WriteAllBytes(Path.Combine(isolatedDir, "cluster.psg"), PassiveSkillGraphCodec.Instance.Write(doc));

            using var ws = new EditorWorkspace(isolatedDir, allowWrites: true);
            using var assets = new AssetService(ws);

            GraphDocumentResult inspected = assets.Graph.Inspect("cluster.psg");
            Assert.Equal(4, inspected.Nodes.Count);
            Assert.Equal(5, inspected.Edges.Count);

            // All 4 nodes in the same group must have distinct visual (X, Y) coordinates (no stacking).
            var distinctCoords = inspected.Nodes.Select(n => (n.X, n.Y)).Distinct().ToList();
            Assert.Equal(4, distinctCoords.Count);

            // Orbit 0 is at group center (-2500, 1800); orbit 1 nodes are ~82 units away.
            GraphNodeDto n10 = inspected.Nodes.Single(n => n.Id == "10");
            GraphNodeDto n11 = inspected.Nodes.Single(n => n.Id == "11");
            Assert.Equal(-2500.0, n10.X);
            Assert.Equal(1800.0, n10.Y);
            double dist11 = Math.Sqrt(Math.Pow(n11.X - n10.X, 2) + Math.Pow(n11.Y - n10.Y, 2));
            Assert.InRange(dist11, 80.0, 84.0);

            // Round-trip edit: add node + connect + validate PSG.
            AssetOperationResult<GraphDocumentResult> addRes = assets.Graph.Edit("cluster.psg", new GraphEditRequest("add_node", NodeId: "14", GroupIndex: 0, Orbit: 2, OrbitIndex: 8));
            Assert.True(addRes.Ok);
            AssetOperationResult<GraphDocumentResult> connRes = assets.Graph.Edit("cluster.psg", new GraphEditRequest("connect_edge", NodeId: "13", TargetNodeId: "14"));
            Assert.True(connRes.Ok);

            PsgValidateResult val = assets.Psg.Validate("cluster.psg");
            Assert.True(val.Valid);
            Assert.Equal(5, val.NodeCount);
            Assert.Equal(6, val.EdgeCount);
        }
        finally
        {
            try { Directory.Delete(isolatedDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void GraphViewModel_NodeSearchByIdAndLabel_SelectsAndCentersCamera()
    {
        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir, allowWrites: true);
        GraphViewModel graphVm = vm.GraphEditor;
        graphVm.UpdateViewportSize(1000, 800);

        graphVm.LoadGraphByPath("zone.dgr");
        Assert.Equal(2, graphVm.Nodes.Count);

        // Search by ID
        GraphNodeViewModel? byId = graphVm.SearchNodes("1");
        Assert.NotNull(byId);
        Assert.Equal("1", byId.Id);
        Assert.Same(byId, graphVm.SelectedNode);
        Assert.True(byId.IsSearchMatch);

        // Search by label
        string targetLabel = graphVm.Nodes[0].Label;
        GraphNodeViewModel? byLabel = graphVm.SearchNodes(targetLabel);
        Assert.NotNull(byLabel);
        Assert.Equal(targetLabel, byLabel.Label);
        Assert.Same(byLabel, graphVm.SelectedNode);

        // Validate + Save to Workspace commands succeed without error
        graphVm.ValidateGraphCommand.Execute(null);
        Assert.Contains("VALID", graphVm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        graphVm.SaveToWorkspaceCommand.Execute(null);
        Assert.Contains("Saved", graphVm.StatusMessage, StringComparison.OrdinalIgnoreCase);

        // Workspace Explorer Open in Graph Editor jumps straight to Graph Editor with that exact file
        vm.ActiveSection = EditorWorkspaceSection.AssetsVfs;
        vm.SelectedAsset = vm.AssetEntries.First(a => a.VirtualPath.EndsWith(".psg", StringComparison.OrdinalIgnoreCase));
        Assert.True(vm.CanOpenInGraphEditor);
        vm.OpenSelectedInGraphEditorCommand.Execute(null);
        Assert.Equal(EditorWorkspaceSection.GraphsLayouts, vm.ActiveSection);
        Assert.Equal(vm.SelectedAsset.VirtualPath, graphVm.SelectedGraphAsset!.VirtualPath);
    }

    [Fact]
    public void GraphViewModel_UndoRedo_RefreshesActiveGraphViewAndPreservesState()
    {
        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir, allowWrites: true);
        GraphViewModel graphVm = vm.GraphEditor;
        vm.ActiveSection = EditorWorkspaceSection.GraphsLayouts;
        graphVm.LoadGraphByPath("zone.dgr");
        Assert.Equal(2, graphVm.Nodes.Count);
        string originalLabel = graphVm.Nodes[0].Label;

        // Add node -> Undo -> Redo must immediately update GraphEditor.Nodes
        graphVm.NewNodeIdInput = "crypt_room";
        graphVm.AddNodeCommand.Execute(null);
        Assert.Equal(3, graphVm.Nodes.Count);
        Assert.Equal(1, vm.UndoCount);

        vm.UndoCommand.Execute(null);
        Assert.Equal(2, graphVm.Nodes.Count);
        Assert.Equal(0, vm.UndoCount);
        Assert.Equal(1, vm.RedoCount);

        vm.RedoCommand.Execute(null);
        Assert.Equal(3, graphVm.Nodes.Count);
        Assert.Equal(1, vm.UndoCount);
        Assert.Equal(0, vm.RedoCount);

        // Edit property -> Undo -> Redo must immediately update node label
        graphVm.SelectedNode = graphVm.Nodes[0];
        graphVm.EditPropertyKey = "tag";
        graphVm.EditPropertyValue = "renamed_hub";
        graphVm.ApplyNodePropertyCommand.Execute(null);
        Assert.Equal("renamed_hub", graphVm.Nodes[0].Label);

        vm.UndoCommand.Execute(null);
        Assert.Equal(originalLabel, graphVm.Nodes[0].Label);

        vm.RedoCommand.Execute(null);
        Assert.Equal("renamed_hub", graphVm.Nodes[0].Label);

        // SaveActiveView (Ctrl+S) saves active graph and updates shell status bar
        vm.SaveActiveView();
        Assert.Contains("Saved", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GraphViewModel_SpatialTerrainGraph_NormalizesDisplayScaleAndPreservesExactRawCoords()
    {
        string dgrContent =
            "version 19\n" +
            "Size: 5 4\n" +
            "MasterFile: \"Metadata/Terrain/Act1/Area3a/master.tsi\"\n" +
            "Nodes: 4\n" +
            "Edges: 3\n" +
            "\"\"\n" +
            "Default%: 0 0 0\n" +
            "105 61 1 0 \"miniboss\" R270 0 100 0 N\n" +
            "8 28 2 0 1 \"transition\" R270 0 100 0 N\n" +
            "12 80 1 1 \"sidecave\" (any) 0 100 0 V\n" +
            "107 6 1 2 \"\" (any) 0 100 0 V\n" +
            "0 1 0 100 0 \"\" 0 0 \"\" 0 100 0 I N 1\n" +
            "1 2 0 100 0 \"\" 0 0 \"\" 0 100 0 I N 1\n" +
            "0 3 0 100 0 \"\" 0 0 \"\" 0 100 0 I N 1\n";

        string tgrContent =
            "version 19\n" +
            "Size: 10 10\n" +
            "MasterFile: \"Metadata/Terrain/master.tsi\"\n" +
            "Nodes: 3\n" +
            "Edges: 2\n" +
            "\"\"\n" +
            "Default%: 0 0 0\n" +
            "100 200 1 0 \"start\" I 0 100 0 N\n" +
            "9500 4200 2 0 1 \"mid\" I 0 100 0 N\n" +
            "18000 12000 1 1 \"end\" I 0 100 0 N\n" +
            "0 1 0 100 0 \"\" 0 0 \"\" 0 100 0 I N 1\n" +
            "1 2 0 100 0 \"\" 0 0 \"\" 0 100 0 I N 1\n";

        File.WriteAllText(Path.Combine(_workspaceDir, "fetid_sample.dgr"), dgrContent, Encoding.Unicode);
        File.WriteAllText(Path.Combine(_workspaceDir, "huge_sample.tgr"), tgrContent, Encoding.Unicode);

        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir, allowWrites: true);
        GraphViewModel graphVm = vm.GraphEditor;

        // 1. .dgr: FitToView lands in readable 50%-120% range (not 4%!), preserves exact raw coords
        graphVm.LoadGraphByPath("fetid_sample.dgr");
        Assert.True(graphVm.IsSpatialGraphLoaded);
        Assert.False(graphVm.IsPsgLoaded);
        Assert.False(graphVm.IsFxGraphLoaded);
        graphVm.FitToView(860, 680, padding: 40.0);
        Assert.InRange(graphVm.Zoom, 0.50, 1.25);

        GraphNodeViewModel miniboss = graphVm.Nodes[0];
        Assert.Equal(105.0, miniboss.RawX);
        Assert.Equal(61.0, miniboss.RawY);

        // Drag-move node 0 by (+10, -5) in world units -> CommitNodeMove -> exact integer coords saved
        double targetDisplayX = miniboss.X + (10.0 * graphVm.SpatialDisplayScale);
        double targetDisplayY = miniboss.Y - (5.0 * graphVm.SpatialDisplayScale);
        graphVm.DragNodeTo(miniboss, targetDisplayX, targetDisplayY);
        graphVm.CommitNodeMove(miniboss);

        string savedDgr = AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(_workspaceDir, "fetid_sample.dgr")));
        Assert.Contains("115 56 1 0 \"miniboss\"", savedDgr);
        Assert.Contains("8 28 2 0 1 \"transition\"", savedDgr);
        Assert.Contains("12 80 1 1 \"sidecave\"", savedDgr);
        Assert.Contains("107 6 1 2 \"\"", savedDgr);

        // 2. .tgr with 18000x12000 world span: FitToView STILL lands in readable 50%-120% range
        graphVm.LoadGraphByPath("huge_sample.tgr");
        Assert.True(graphVm.IsSpatialGraphLoaded);
        graphVm.FitToView(860, 680, padding: 40.0);
        Assert.InRange(graphVm.Zoom, 0.50, 1.25);
        Assert.Equal(18000.0, graphVm.Nodes[2].RawX);
        Assert.Equal(12000.0, graphVm.Nodes[2].RawY);

        // Lossless save preserves exact raw .tgr coordinates
        graphVm.SaveToWorkspaceCommand.Execute(null);
        string savedTgr = AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(_workspaceDir, "huge_sample.tgr")));
        Assert.Contains("100 200 1 0 \"start\"", savedTgr);
        Assert.Contains("9500 4200 2 0 1 \"mid\"", savedTgr);
        Assert.Contains("18000 12000 1 1 \"end\"", savedTgr);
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
            Assert.Equal(McpToolCatalog.All.Count, names.Count);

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

            // 3. POST /overlay/memory-file via le-live-mcp
            JsonObject putResp = await CallLiveMcpToolAsync(liveMcp, "live_client_memory_file_put", new JsonObject
            {
                ["virtualPath"] = "Art/Materials/e2e.mat",
                ["text"] = "{\"version\":1,\"roughness\":0.2}",
                ["invalidate"] = true,
            });
            Assert.True(putResp["ok"]!.GetValue<bool>());
            Assert.Contains(leceServer.Requests, r => r.Method == "POST" && r.RawPath == "/overlay/memory-file");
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
        using var liveVm = new LiveBridgeViewModel(new LiveMcpOptions(), allowWrites: true)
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

    // -------------------------------------------------------------------------
    // 7. Phase 4 Diff + Hardening Regression Tests
    // -------------------------------------------------------------------------

    [Fact]
    public void TerrainGraph_ConnectAndDisconnect_MaintainsEdgesHeaderAndPassesDgrValidation()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);

        // Initial zone.dgr has Nodes: 2, Edges: 1 (0 -> 1); must NOT report a bogus 0->0 self-loop.
        GraphDocumentResult initial = assets.Graph.Inspect("zone.dgr");
        Assert.Empty(initial.Diagnostics);
        Assert.Equal(2, initial.Nodes.Count);
        Assert.Single(initial.Edges);
        Assert.Equal("0", initial.Edges[0].SourceId);
        Assert.Equal("1", initial.Edges[0].TargetId);

        // Add node 2 and connect 1 -> 2 (targetNodeIndex 2 >= old Edges.Count 1).
        AssetOperationResult<GraphDocumentResult> added = assets.Graph.Edit(
            "zone.dgr",
            new GraphEditRequest("add_node", Label: "boss_room", X: 280.0, Y: 220.0));
        Assert.True(added.Ok);
        Assert.Empty(added.Diagnostics ?? []);

        AssetOperationResult<GraphDocumentResult> connected = assets.Graph.Edit(
            "zone.dgr",
            new GraphEditRequest("connect_edge", NodeId: "1", TargetNodeId: "2"));
        Assert.True(connected.Ok);
        Assert.Empty(connected.Diagnostics ?? []);
        Assert.Equal(2, connected.Data!.Edges.Count);
        Assert.Contains(connected.Data.Edges, e => e.SourceId == "0" && e.TargetId == "1");
        Assert.Contains(connected.Data.Edges, e => e.SourceId == "1" && e.TargetId == "2");

        string diskText = AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.dgr")));
        Assert.Contains("Edges: 2", diskText);

        // Disconnect 0 -> 1: remaining edge 1 -> 2 must be remapped cleanly and pass DGR003/DGR004.
        AssetOperationResult<GraphDocumentResult> disconnected = assets.Graph.Edit(
            "zone.dgr",
            new GraphEditRequest("disconnect_edge", NodeId: "0", TargetNodeId: "1"));
        Assert.True(disconnected.Ok);
        Assert.Empty(disconnected.Diagnostics ?? []);
        Assert.Single(disconnected.Data!.Edges);
        Assert.Equal("1", disconnected.Data.Edges[0].SourceId);
        Assert.Equal("2", disconnected.Data.Edges[0].TargetId);

        string afterDisconnectText = AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.dgr")));
        Assert.Contains("Edges: 1", afterDisconnectText);
    }

    [Fact]
    public void GraphEdit_DryRun_ReturnsEditedInMemoryGraphWithoutMutatingDisk()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);

        // .psg dryRun
        byte[] psgBefore = File.ReadAllBytes(Path.Combine(_workspaceDir, "tree.psg"));
        AssetOperationResult<GraphDocumentResult> psgDry = assets.Graph.Edit(
            "tree.psg",
            new GraphEditRequest("add_node", NodeId: "999", GroupIndex: 0),
            dryRun: true);
        Assert.True(psgDry.Ok);
        Assert.True(psgDry.DryRun);
        Assert.Contains(psgDry.Data!.Nodes, n => n.Id == "999");
        Assert.Equal(psgBefore, File.ReadAllBytes(Path.Combine(_workspaceDir, "tree.psg")));

        // .dgr dryRun
        byte[] dgrBefore = File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.dgr"));
        AssetOperationResult<GraphDocumentResult> dgrDry = assets.Graph.Edit(
            "zone.dgr",
            new GraphEditRequest("add_node", Label: "dry_room", X: 420.0, Y: 330.0),
            dryRun: true);
        Assert.True(dgrDry.Ok);
        Assert.True(dgrDry.DryRun);
        Assert.Equal(3, dgrDry.Data!.Nodes.Count);
        Assert.Contains(dgrDry.Data.Nodes, n => n.Label == "dry_room");
        Assert.Equal(dgrBefore, File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.dgr")));

        // .mat dryRun
        byte[] matBefore = File.ReadAllBytes(Path.Combine(_workspaceDir, "sample.mat"));
        AssetOperationResult<GraphDocumentResult> matDry = assets.Graph.Edit(
            "sample.mat",
            new GraphEditRequest("set_node_property", NodeId: "mat:root", PropertyKey: "defaultgraphinstance.parent", PropertyValue: "Art/Shaders/dry.fxgraph"),
            dryRun: true);
        Assert.True(matDry.Ok);
        Assert.True(matDry.DryRun);
        Assert.Contains(matDry.Data!.Nodes, n => n.Properties.TryGetValue("path", out string? p) && p == "Art/Shaders/dry.fxgraph");
        Assert.Equal(matBefore, File.ReadAllBytes(Path.Combine(_workspaceDir, "sample.mat")));
    }

    [Fact]
    public void GraphEdit_FxGraphTypeRenameUpdatesLinks_AndTerrainRejectsInvalidNumbers()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);

        // Reject empty type on .fxgraph
        Assert.Throws<EditorException>(() => assets.Graph.Edit(
            "sample.fxgraph",
            new GraphEditRequest("set_node_property", NodeId: "ConstantFloat4:0", PropertyKey: "type", PropertyValue: "   ")));

        // Rename type on linked .fxgraph node updates incident links with 0 errors
        AssetOperationResult<GraphDocumentResult> renamed = assets.Graph.Edit(
            "sample.fxgraph",
            new GraphEditRequest("set_node_property", NodeId: "ConstantFloat4:0", PropertyKey: "type", PropertyValue: "ConstantFloat3"));
        Assert.True(renamed.Ok);
        Assert.DoesNotContain(renamed.Diagnostics ?? [], d => d.Severity == "error");
        Assert.Contains(renamed.Data!.Nodes, n => n.Id == "ConstantFloat3:0");
        Assert.Contains(renamed.Data.Edges, e => e.SourceId == "ConstantFloat3:0" && e.TargetId == "AlbedoColor:1");

        // Reject NaN, Infinity, and int overflow in EditTerrainGraph
        foreach (double bad in new[] { double.NaN, double.PositiveInfinity, 1e15 })
        {
            EditorException exAdd = Assert.Throws<EditorException>(() => assets.Graph.Edit(
                "zone.dgr",
                new GraphEditRequest("add_node", Label: "bad", X: bad, Y: 0.0)));
            Assert.Equal(EditorErrorCodes.InvalidArgument, exAdd.ErrorCode);

            EditorException exMove = Assert.Throws<EditorException>(() => assets.Graph.Edit(
                "zone.dgr",
                new GraphEditRequest("move_node", NodeId: "0", X: bad, Y: 0.0)));
            Assert.Equal(EditorErrorCodes.InvalidArgument, exMove.ErrorCode);
        }
    }

    [Fact]
    public async Task ReadOnlyMode_BlocksTransactionLogLiveBridgeAndRollsBackFailedGuiActions()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: false);
        using var assets = new AssetService(ws);
        using var vm = new MainWindowViewModel(assets, new LiveMcpOptions());

        // WorkspaceTransactionLog blocks StageEdit, StageTextEdit, DiscardAll
        Assert.Equal(EditorErrorCodes.ReadOnlyMode, Assert.Throws<EditorException>(() => assets.TransactionLog.StageEdit("zone.env", [1, 2])).ErrorCode);
        Assert.Equal(EditorErrorCodes.ReadOnlyMode, Assert.Throws<EditorException>(() => assets.TransactionLog.StageTextEdit("zone.env", "{}")).ErrorCode);
        Assert.Equal(EditorErrorCodes.ReadOnlyMode, Assert.Throws<EditorException>(() => assets.TransactionLog.DiscardAll()).ErrorCode);

        // LiveBridgeViewModel refuses live mutations in --read-only mode without sending HTTP requests
        using var leceServer = new MockLoopbackLiveServer("ro-test-token-0123456789abcdef");
        vm.LiveBridge.ClientUrlText = leceServer.BaseUrl;
        vm.LiveBridge.ClientTokenText = leceServer.BearerToken;
        Assert.False(vm.LiveBridge.AllowWrites);
        Assert.False(vm.LiveBridge.PushMemoryFileCommand.CanExecute(null));
        Assert.False(vm.LiveBridge.DeleteMemoryFileCommand.CanExecute(null));
        Assert.False(vm.LiveBridge.HotReloadAllCommand.CanExecute(null));

        await vm.LiveBridge.PushMemoryFileAsync();
        Assert.Contains(EditorErrorCodes.ReadOnlyMode, vm.LiveBridge.StatusMessage);
        await vm.LiveBridge.DeleteMemoryFileAsync();
        Assert.Contains(EditorErrorCodes.ReadOnlyMode, vm.LiveBridge.StatusMessage);
        await vm.LiveBridge.TriggerHotReloadAsync(scopeAll: true);
        Assert.Contains(EditorErrorCodes.ReadOnlyMode, vm.LiveBridge.StatusMessage);
        Assert.Empty(leceServer.Requests);

        // GraphViewModel.CommitNodeMove rolls back coordinates when edit fails in read-only mode
        vm.GraphEditor.LoadGraphByPath("zone.dgr");
        GraphNodeViewModel node0 = vm.GraphEditor.Nodes[0];
        double origX = node0.X;
        double origY = node0.Y;
        vm.GraphEditor.DragNodeTo(node0, origX + 300.0, origY + 200.0);
        vm.GraphEditor.CommitNodeMove(node0);
        Assert.Equal(origX, vm.GraphEditor.Nodes[0].X);
        Assert.Equal(origY, vm.GraphEditor.Nodes[0].Y);
        Assert.Contains("Move node error", vm.GraphEditor.StatusMessage);

        // StructuredAssetInspectorViewModel resets TargetScopeInput when selecting a top-level field
        vm.StructuredInspector.LoadAssetByPath("sample.mat");
        StructuredFieldItem nested = vm.StructuredInspector.FilteredFields.First(f => f.Path.Contains('.'));
        StructuredFieldItem topLevel = vm.StructuredInspector.FilteredFields.First(f => !f.Path.Contains('.'));
        vm.StructuredInspector.SelectedField = nested;
        Assert.NotEmpty(vm.StructuredInspector.TargetScopeInput);
        vm.StructuredInspector.SelectedField = topLevel;
        Assert.Equal(string.Empty, vm.StructuredInspector.TargetScopeInput);

        // DataTableEditorViewModel.StageSelectedRowEdit catches read-only error cleanly without throwing
        vm.DataTableEditor.SelectedTable = vm.DataTableEditor.FilteredTables[0];
        vm.DataTableEditor.SelectedRow = vm.DataTableEditor.FilteredRows[0];
        vm.DataTableEditor.SelectedRowFields.First(f => f.Column == "name").Value = "Blocked";
        vm.DataTableEditor.StageSelectedRowEdit();
        Assert.Contains("Stage row edit error", vm.DataTableEditor.StatusMessage);
    }

    [Fact]
    public void SqliteStage_RejectsEscapingSidecarSymlink_AndReleasesHandleForAtomicWrite()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);

        // StageSqlite(dryRun: false) must not keep a pooled OS handle blocking WriteAtomic
        AssetOperationResult<SqliteStageResult> applied = assets.Data.StageSqlite(
            "world.db",
            "UPDATE items SET name='Vaal Orb' WHERE id=1;",
            dryRun: false);
        Assert.True(applied.Ok);

        byte[] dbBytes = File.ReadAllBytes(Path.Combine(_workspaceDir, "world.db"));
        ws.WriteAtomic("world.db", dbBytes);

        // Hostile symlink at world.db-wal pointing outside workspace must be rejected in both dryRun and apply
        string outsideDir = Path.Combine(Path.GetTempPath(), "le-editor-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outsideDir);
        string outsideTarget = Path.Combine(outsideDir, "secret.txt");
        File.WriteAllText(outsideTarget, "outside");
        string walSymlink = Path.Combine(_workspaceDir, "world.db-wal");

        try
        {
            bool symlinkCreated = false;
            try
            {
                File.CreateSymbolicLink(walSymlink, outsideTarget);
                symlinkCreated = true;
            }
            catch (IOException)
            {
                // Windows without Developer Mode / admin privilege cannot create file symlinks; skip symlink sub-check.
            }
            catch (UnauthorizedAccessException)
            {
                // Same as above.
            }

            if (symlinkCreated)
            {
                EditorException dryEx = Assert.Throws<EditorException>(() => assets.Data.StageSqlite(
                    "world.db",
                    "UPDATE items SET name='X' WHERE id=1;",
                    dryRun: true));
                Assert.Equal(EditorErrorCodes.PathOutsideWorkspace, dryEx.ErrorCode);

                EditorException applyEx = Assert.Throws<EditorException>(() => assets.Data.StageSqlite(
                    "world.db",
                    "UPDATE items SET name='X' WHERE id=1;",
                    dryRun: false));
                Assert.Equal(EditorErrorCodes.PathOutsideWorkspace, applyEx.ErrorCode);
            }
        }
        finally
        {
            if (File.Exists(walSymlink))
            {
                try { File.Delete(walSymlink); } catch { /* ignore */ }
            }

            if (Directory.Exists(outsideDir))
            {
                try { Directory.Delete(outsideDir, recursive: true); } catch { /* ignore */ }
            }
        }
    }

    [Fact]
    public async Task LiveBridgeClient_HandlesNonObjectJsonErrorBodies_And401BeforeLargeBody()
    {
        using var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/array-err")
            {
                return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("[\"bad request\"]", Encoding.UTF8, "application/json"),
                };
            }

            if (req.RequestUri.AbsolutePath == "/string-err")
            {
                return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("\"boom\"", Encoding.UTF8, "application/json"),
                };
            }

            if (req.RequestUri.AbsolutePath == "/unauth-huge")
            {
                return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent(new string('A', LiveBridgeClient.MaxErrorBodyBytes + 1024), Encoding.UTF8, "text/plain"),
                };
            }

            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        var ep = new LiveEndpointConfig(new Uri("http://127.0.0.1:18999"), "tok");
        using var client = new LiveBridgeClient(ep, null, httpClient: http);

        EditorException exArray = await Assert.ThrowsAsync<EditorException>(() =>
            client.PutClientJsonAsync("/array-err", new JsonObject { ["virtualPath"] = "a.mat" }));
        Assert.Equal(LiveErrorCodes.LiveRemoteError, exArray.ErrorCode);
        Assert.Contains("bad request", exArray.Message);

        EditorException exStr = await Assert.ThrowsAsync<EditorException>(() =>
            client.PutClientJsonAsync("/string-err", new JsonObject { ["virtualPath"] = "a.mat" }));
        Assert.Equal(LiveErrorCodes.LiveRemoteError, exStr.ErrorCode);
        Assert.Contains("boom", exStr.Message);

        EditorException ex401 = await Assert.ThrowsAsync<EditorException>(() =>
            client.GetClientJsonAsync("/unauth-huge"));
        Assert.Equal(LiveErrorCodes.LiveUnauthorized, ex401.ErrorCode);
    }

    [Fact]
    public async Task LiveBridgeViewModel_ClearsStaleInvalidUrl_AndCapsEventLog()
    {
        using var liveVm = new LiveBridgeViewModel(new LiveMcpOptions(), allowWrites: true)
        {
            ClientUrlText = "http://example.com:8080",
        };

        await liveVm.ConnectAsync();
        Assert.StartsWith("Invalid URL", liveVm.ClientStatus);

        // Clearing URL must transition away from stale "Invalid URL"
        liveVm.ClientUrlText = string.Empty;
        await liveVm.ConnectAsync();
        Assert.Equal("Not Configured", liveVm.ClientStatus);

        // >MaxEventLogEntries (500) SSE frames across two tails must cap SseEventLog at 500 (FIFO eviction)
        int batch = 0;
        const int perBatch = 300;
        using var sseServer = new CustomLoopbackHttpServer(async (stream, _) =>
        {
            int start = Interlocked.Increment(ref batch) == 1 ? 1 : perBatch + 1;
            var sb = new StringBuilder();
            for (int i = start; i < start + perBatch; i++)
            {
                sb.Append("id: ").Append(i).Append("\nevent: tick\ndata: ").Append(i).Append("\n\n");
            }

            byte[] payload = Encoding.UTF8.GetBytes(sb.ToString());
            string head = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream; charset=utf-8\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
            await stream.WriteAsync(payload).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        });

        liveVm.ClientUrlText = sseServer.BaseUrl;
        liveVm.ClientTokenText = "cap-test-token";
        liveVm.SseTopicsFilter = string.Empty;

        await liveVm.TailClientSseAsync(limit: perBatch, timeoutMs: 2000);
        Assert.Equal(perBatch, liveVm.SseEventLog.Count);

        await liveVm.TailClientSseAsync(limit: perBatch, timeoutMs: 2000);
        Assert.Equal(LiveBridgeViewModel.MaxEventLogEntries, liveVm.SseEventLog.Count);
        Assert.Contains("#101]", liveVm.SseEventLog[0]);
        Assert.Contains($"#{perBatch * 2}]", liveVm.SseEventLog[^1]);
    }

    [Fact]
    public async Task LiveBridgeViewModel_DisconnectAndDispose_CancelInFlightOperations_AndAsyncRelayCommandSurfacesErrors()
    {
        // 1. Disconnect() cancels an in-flight ConnectAsync without overwriting IsConnected or ClientStatus
        var connectEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConnect = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var hangingConnectServer = new CustomLoopbackHttpServer(async (_, ct) =>
        {
            connectEntered.TrySetResult(true);
            try { await releaseConnect.Task.WaitAsync(ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
        }))
        using (var liveVm = new LiveBridgeViewModel(new LiveMcpOptions(), allowWrites: true)
        {
            ClientUrlText = hangingConnectServer.BaseUrl,
            ClientTokenText = "cancel-token",
        })
        {
            Task connectTask = liveVm.ConnectAsync();
            await connectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            liveVm.Disconnect();
            await connectTask.WaitAsync(TimeSpan.FromSeconds(5));
            releaseConnect.TrySetResult(true);

            Assert.False(liveVm.IsConnected);
            Assert.Equal("Disconnected", liveVm.ClientStatus);
            Assert.Empty(liveVm.SseEventLog);
        }

        // 2. Dispose() cancels an in-flight TailClientSseAsync and prevents subsequent operations from mutating state
        var tailEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTail = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var hangingSseServer = new CustomLoopbackHttpServer(async (_, ct) =>
        {
            tailEntered.TrySetResult(true);
            try { await releaseTail.Task.WaitAsync(ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
        }))
        {
            var liveVm = new LiveBridgeViewModel(new LiveMcpOptions(), allowWrites: true)
            {
                ClientUrlText = hangingSseServer.BaseUrl,
                ClientTokenText = "dispose-token",
                SseTopicsFilter = string.Empty,
            };

            Task tailTask = liveVm.TailClientSseAsync(limit: 10, timeoutMs: 5000);
            await tailEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            liveVm.Dispose();
            await tailTask.WaitAsync(TimeSpan.FromSeconds(5));
            releaseTail.TrySetResult(true);

            Assert.Empty(liveVm.SseEventLog);

            // Post-Dispose ConnectAsync must exit immediately without connecting
            await liveVm.ConnectAsync();
            Assert.False(liveVm.IsConnected);
        }

        // 3. AsyncRelayCommand surfaces non-EditorException failures via onError and restores CanExecute
        var surfaced = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var canExecuteRestored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        AsyncRelayCommand? cmd = null;
        cmd = new AsyncRelayCommand(
            async () =>
            {
                await Task.Yield();
                throw new InvalidOperationException("unexpected non-editor failure");
            },
            onError: ex => surfaced.TrySetResult(ex));
        cmd.CanExecuteChanged += (_, _) =>
        {
            if (surfaced.Task.IsCompleted && cmd.CanExecute(null))
            {
                canExecuteRestored.TrySetResult(true);
            }
        };

        cmd.Execute(null);
        Exception caught = await surfaced.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsType<InvalidOperationException>(caught);
        Assert.Equal("unexpected non-editor failure", caught.Message);
        Assert.True(await canExecuteRestored.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(cmd.CanExecute(null));
    }

    [Fact]
    public void InputValidation_EditMaterial_WorkspaceStageEmptyBase64_AndLiveCatalogVerb()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var mcp = new McpServer(assets);

        // EditMaterial rejects omitted value & stringValue
        EditorException matEx = Assert.Throws<EditorException>(() =>
            assets.ShaderEnv.EditMaterial("sample.mat", "set_graph"));
        Assert.Equal(EditorErrorCodes.InvalidArgument, matEx.ErrorCode);

        // workspace_stage allows empty base64 "" -> 0-byte file
        JsonObject emptyBin = CallMcpTool(mcp, "workspace_stage", new JsonObject
        {
            ["path"] = "empty.bin",
            ["base64"] = "",
        });
        Assert.True(emptyBin["ok"]!.GetValue<bool>());
        Assert.Equal(1, emptyBin["data"]!["stagedCount"]!.GetValue<int>());

        // workspace_stage rejects supplying both text and base64
        JsonObject bothErr = CallMcpTool(mcp, "workspace_stage", new JsonObject
        {
            ["path"] = "both.bin",
            ["text"] = "hi",
            ["base64"] = "aGk=",
        }, expectError: true);
        Assert.Equal(EditorErrorCodes.InvalidArgument, bothErr["errorCode"]!.GetValue<string>());

        // LiveMcpToolCatalog advertises POST /overlay/memory-file
        LiveMcpToolDefinition putTool = LiveMcpToolCatalog.All.Single(t => t.Name == "live_client_memory_file_put");
        Assert.Contains("POST /overlay/memory-file", putTool.Description);
    }

    private sealed class CustomLoopbackHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<NetworkStream, CancellationToken, Task> _handler;
        private readonly Task _acceptLoop;

        public CustomLoopbackHttpServer(Func<NetworkStream, CancellationToken, Task> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{Port}";
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }
        public string BaseUrl { get; }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    using (NetworkStream stream = client.GetStream())
                    {
                        try
                        {
                            byte[] buf = new byte[4096];
                            _ = await stream.ReadAsync(buf, _cts.Token).ConfigureAwait(false);
                            await _handler(stream, _cts.Token).ConfigureAwait(false);
                        }
                        catch
                        {
                            // Ignore disconnect/cancellation during test teardown.
                        }
                    }
                });
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { /* ignore */ }
            try { _acceptLoop.Wait(TimeSpan.FromMilliseconds(500)); } catch { /* ignore */ }
            _cts.Dispose();
        }
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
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

    [Fact]
    public async Task SaveAndHotReload_PushesLeceAssetAndCoreWorldDbAndReportsHonestCaveats()
    {
        var recordedRequests = new System.Collections.Concurrent.ConcurrentQueue<(string Method, string Path, string Body)>();

        using var leceServer = StartLoopbackMockServer(recordedRequests, (method, path) => path switch
        {
            "/health" => """{"ok":true,"version":"1.9.0","capabilities":["overlay/memory-file","overlay/hot-reload","events/stream"]}""",
            "/overlay/memory-file" => """{"ok":true,"invalidated":true}""",
            "/overlay/hot-reload" => """{"ok":true,"reloaded":1}""",
            _ => """{"ok":true}""",
        });

        using var coreServer = StartLoopbackMockServer(recordedRequests, (method, path) => path switch
        {
            "/health" => """{"ok":true,"version":"1.0.0","mutationsEnabled":true,"capabilities":["health","world.reload","world-db.stage-sql","mods.reload"]}""",
            "/world-db/stage-sql" => """{"ok":true,"dryRun":false,"reloaded":true}""",
            "/world/reload" => """{"ok":true}""",
            _ => """{"ok":true}""",
        });

        var liveOpts = new LiveMcpOptions(
            ClientUrl: leceServer.BaseUrl,
            ClientToken: "test-lece-token",
            ServerUrl: coreServer.BaseUrl,
            ServerToken: "test-core-token",
            SearchDirectory: _workspaceDir,
            AllowWrites: true);

        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir, allowWrites: true, liveOptions: liveOpts);
        Assert.True(vm.LiveBridge.HasConfiguredEndpoints);

        await vm.LiveBridge.ConnectAsync();
        Assert.True(vm.LiveBridge.IsClientConnected);
        Assert.True(vm.LiveBridge.IsServerConnected);
        Assert.Contains("overlay/hot-reload", vm.LiveBridge.ClientCapabilitiesText, StringComparison.Ordinal);
        Assert.Contains("world-db.stage-sql", vm.LiveBridge.ServerCapabilitiesText, StringComparison.Ordinal);

        // 1. Asset Document edit (.mat) -> saves + PUT /overlay/memory-file + POST /overlay/hot-reload
        vm.OpenAssetTab("sample.mat");
        vm.DocumentText = "{\n  \"version\": 2\n}\n";
        await vm.SaveAndHotReloadActiveViewAsync();
        Assert.Contains("hot-reloaded", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(recordedRequests, r => r.Method == "POST" && r.Path == "/overlay/memory-file" && r.Body.Contains("sample.mat", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(recordedRequests, r => r.Method == "POST" && r.Path == "/overlay/hot-reload" && r.Body.Contains("sample.mat", StringComparison.OrdinalIgnoreCase));

        // 2. Honest reload caveats for startup/zone-cached formats
        (bool datCaveat, string datMsg) = LiveBridgeViewModel.ClassifyClientAssetReloadCaveat("Data/PassiveSkills.datc64");
        Assert.True(datCaveat);
        Assert.Contains("client restart", datMsg, StringComparison.OrdinalIgnoreCase);

        (bool dgrCaveat, string dgrMsg) = LiveBridgeViewModel.ClassifyClientAssetReloadCaveat("Metadata/Terrain/test.dgr");
        Assert.True(dgrCaveat);
        Assert.Contains("zone", dgrMsg, StringComparison.OrdinalIgnoreCase);

        (bool psgCaveat, string psgMsg) = LiveBridgeViewModel.ClassifyClientAssetReloadCaveat("Metadata/PassiveSkillGraph.psg");
        Assert.True(psgCaveat);
        Assert.Contains("client restart", psgMsg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("tree", psgMsg, StringComparison.OrdinalIgnoreCase);

        (bool ffxCaveat, string ffxMsg) = LiveBridgeViewModel.ClassifyClientAssetReloadCaveat("Shaders/Include/test.hlsl");
        Assert.True(ffxCaveat);
        Assert.Contains("client restart", ffxMsg, StringComparison.OrdinalIgnoreCase);

        // 3. Data / SQLite Tables (world.db) -> applies locally + POST /world-db/stage-sql with reload=true
        vm.ActiveSection = EditorWorkspaceSection.DataSqlite;
        vm.DataTableEditor.SelectedDatabase = vm.DataTableEditor.Databases.First(d => d.EndsWith("world.db", StringComparison.OrdinalIgnoreCase));
        vm.DataTableEditor.StagedSqlText = "UPDATE items SET name = 'Mirror of Kalandra' WHERE id = 1;";
        await vm.SaveAndHotReloadActiveViewAsync();
        Assert.Contains("reloaded Core server live", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(recordedRequests, r => r.Method == "POST" && r.Path == "/world-db/stage-sql" && r.Body.Contains("\"reload\":true", StringComparison.Ordinal));

        // 4. Non-world.db (client.db) -> honest restart caveat, never fakes a live reload
        HotReloadOutcome clientDbOutcome = await vm.LiveBridge.ApplySqlAndHotReloadCoreAsync("data/client.db", "UPDATE foo SET a = 1;");
        Assert.True(clientDbOutcome.Ok);
        Assert.False(clientDbOutcome.ReloadedLive);
        Assert.True(clientDbOutcome.RequiresRestartOrZoneReload);
        Assert.Contains("restart", clientDbOutcome.Message, StringComparison.OrdinalIgnoreCase);

        // 5. Explicit Core /world/reload action
        HotReloadOutcome worldReload = await vm.LiveBridge.TriggerCoreReloadAsync("/world/reload", "world.db");
        Assert.True(worldReload.Ok);
        Assert.True(worldReload.ReloadedLive);
        Assert.Contains(recordedRequests, r => r.Method == "POST" && r.Path == "/world/reload");
    }

    [Fact]
    public void GraphViewModel_NodeSelection_ClickReclickSwitchAndDeselectSemantics()
    {
        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir, allowWrites: true);
        GraphViewModel graphVm = vm.GraphEditor;
        graphVm.LoadGraphByPath("tree.psg");
        Assert.True(graphVm.Nodes.Count >= 2);

        GraphNodeViewModel nodeA = graphVm.Nodes[0];
        GraphNodeViewModel nodeB = graphVm.Nodes[1];

        // 1. Initial click selects nodeA cleanly.
        graphVm.SelectedNode = nodeA;
        Assert.Same(nodeA, graphVm.SelectedNode);
        Assert.True(nodeA.IsSelected);
        Assert.False(nodeB.IsSelected);
        Assert.True(graphVm.CanJumpToPassiveSkills);
        Assert.Contains(nodeA.Id, graphVm.SelectedNodeSummary, StringComparison.Ordinal);

        // 2. Re-clicking the SAME node keeps it selected (both SelectedNode and IsSelected stay true).
        graphVm.SelectedNode = nodeA;
        Assert.Same(nodeA, graphVm.SelectedNode);
        Assert.True(nodeA.IsSelected);
        Assert.True(graphVm.CanJumpToPassiveSkills);

        // 3. Clicking a 3rd time still keeps it selected without glitching.
        graphVm.SelectedNode = nodeA;
        Assert.Same(nodeA, graphVm.SelectedNode);
        Assert.True(nodeA.IsSelected);

        // 4. Switching selection to nodeB cleanly clears nodeA and selects nodeB.
        graphVm.SelectedNode = nodeB;
        Assert.Same(nodeB, graphVm.SelectedNode);
        Assert.False(nodeA.IsSelected);
        Assert.True(nodeB.IsSelected);
        Assert.Contains(nodeB.Id, graphVm.SelectedNodeSummary, StringComparison.Ordinal);

        // 5. Clicking empty canvas (ClearSelection) deselects cleanly (ring, edges, inspector).
        graphVm.EditPropertyKey = "tag";
        graphVm.EditPropertyValue = "test";
        graphVm.ClearSelection();
        Assert.Null(graphVm.SelectedNode);
        Assert.False(nodeA.IsSelected);
        Assert.False(nodeB.IsSelected);
        Assert.False(graphVm.CanJumpToPassiveSkills);
        Assert.Equal("No node selected", graphVm.SelectedNodeSummary);
        Assert.Equal(string.Empty, graphVm.EditPropertyKey);
        Assert.Equal(string.Empty, graphVm.EditPropertyValue);

        // 6. Removing a selected node does not leave a stale SelectedNode reference.
        graphVm.SelectedNode = nodeB;
        graphVm.RemoveSelectedNode();
        Assert.Null(graphVm.SelectedNode);
    }

    [Fact]
    public async Task LiveBridgeViewModel_PushAndHotReloadAsset_SurfacesLeceRefusalHonestly()
    {
        var log = new System.Collections.Concurrent.ConcurrentQueue<(string Method, string Path, string Body)>();
        using var mockLece = new MockLoopbackHttpServer(log, (method, path) =>
        {
            if (path == "/overlay/memory-file")
            {
                return """{"ok":true,"virtualPath":"art/materials/test.mat","bytes":2,"invalidated":false}""";
            }

            if (path == "/overlay/hot-reload")
            {
                return """{"ok":false,"scope":"paths","reloadedCount":0,"status":"NotSupportedOnPlatform","refusedPaths":[{"virtualPath":"art/materials/test.mat","status":"NotSupportedOnPlatform"}]}""";
            }

            return """{"ok":true}""";
        });

        using var liveVm = new LiveBridgeViewModel(
            new LiveMcpOptions(ClientUrl: mockLece.BaseUrl, ClientToken: "test-token", AllowWrites: true),
            allowWrites: true);

        HotReloadOutcome outcome = await liveVm.PushAndHotReloadAssetAsync("art/materials/test.mat", "{}"u8.ToArray());
        Assert.True(outcome.Ok);
        Assert.False(outcome.ReloadedLive);
        Assert.True(outcome.RequiresRestartOrZoneReload);
        Assert.Contains("refused", outcome.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class MockLoopbackHttpServer : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();

        public string BaseUrl { get; }

        public MockLoopbackHttpServer(
            System.Collections.Concurrent.ConcurrentQueue<(string Method, string Path, string Body)> log,
            Func<string, string, string> responder)
        {
            _listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";

            _ = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    System.Net.Sockets.TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                    catch { break; }

                    _ = Task.Run(async () =>
                    {
                        using (client)
                        using (var stream = client.GetStream())
                        using (var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true))
                        {
                            string? reqLine = await reader.ReadLineAsync();
                            if (string.IsNullOrEmpty(reqLine)) return;
                            string[] parts = reqLine.Split(' ');
                            string method = parts.Length > 0 ? parts[0] : "GET";
                            string path = parts.Length > 1 ? parts[1] : "/";
                            int contentLength = 0;
                            while (true)
                            {
                                string? header = await reader.ReadLineAsync();
                                if (string.IsNullOrEmpty(header)) break;
                                if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                                    && int.TryParse(header["Content-Length:".Length..].Trim(), out int len))
                                {
                                    contentLength = len;
                                }
                            }

                            string body = string.Empty;
                            if (contentLength > 0)
                            {
                                char[] buf = new char[contentLength];
                                int read = 0;
                                while (read < contentLength)
                                {
                                    int n = await reader.ReadAsync(buf, read, contentLength - read);
                                    if (n <= 0) break;
                                    read += n;
                                }
                                body = new string(buf, 0, read);
                            }

                            log.Enqueue((method, path, body));
                            string json = responder(method, path);
                            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
                            string resp = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {jsonBytes.Length}\r\nConnection: close\r\n\r\n";
                            byte[] headBytes = Encoding.ASCII.GetBytes(resp);
                            await stream.WriteAsync(headBytes);
                            await stream.WriteAsync(jsonBytes);
                            await stream.FlushAsync();
                        }
                    });
                }
            });
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }
    }

    private static MockLoopbackHttpServer StartLoopbackMockServer(
        System.Collections.Concurrent.ConcurrentQueue<(string Method, string Path, string Body)> log,
        Func<string, string, string> responder)
        => new(log, responder);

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
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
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
