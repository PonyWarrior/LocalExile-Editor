using System.Buffers.Binary;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Client.AssetPipeline.Terrain;
using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class GraphCanvasUxAndAddNodeTests : IDisposable
{
    private readonly string _workspaceDir;

    public GraphCanvasUxAndAddNodeTests()
    {
        _workspaceDir = Path.Combine(Path.GetTempPath(), "le-editor-graph-ux-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspaceDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceDir))
        {
            try { Directory.Delete(_workspaceDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void AddPsgNode_WithXYAndNullGroupIndex_CreatesNewGroupAtCursor_AndExplicitGroupIndexPreservesLegacy()
    {
        SeedBasicGraphFixtures(_workspaceDir);
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);

        // 1. GroupIndex: null + finite (X, Y) -> creates a brand-new group at (X, Y)
        var resAtPos = assets.Graph.Edit("tree.psg", new GraphEditRequest("add_node", X: 345.5, Y: -210.25, GroupIndex: null));
        Assert.True(resAtPos.Ok);

        PassiveSkillGraphDocument afterPos = PassiveSkillGraphCodec.Instance.Parse(
            File.ReadAllBytes(Path.Combine(_workspaceDir, "tree.psg")), "tree.psg");
        Assert.Equal(2, afterPos.Groups.Count);
        PassiveSkillGraphGroup createdGroup = afterPos.Groups[1];
        Assert.Equal(345.5f, createdGroup.X);
        Assert.Equal(-210.25f, createdGroup.Y);
        PassiveSkillGraphNode createdNode = Assert.Single(createdGroup.Nodes);
        Assert.Equal(0u, createdNode.Orbit);
        Assert.Equal(0u, createdNode.OrbitIndex);
        Assert.InRange(createdNode.Id, 1u, 65534u);

        // 2. Explicit GroupIndex: 0 -> preserves legacy behavior (adds into existing group 0)
        var resLegacy = assets.Graph.Edit("tree.psg", new GraphEditRequest("add_node", X: 999, Y: 999, GroupIndex: 0, Orbit: 1, OrbitIndex: 3));
        Assert.True(resLegacy.Ok);

        PassiveSkillGraphDocument afterLegacy = PassiveSkillGraphCodec.Instance.Parse(
            File.ReadAllBytes(Path.Combine(_workspaceDir, "tree.psg")), "tree.psg");
        Assert.Equal(2, afterLegacy.Groups.Count);
        Assert.Equal(3, afterLegacy.Groups[0].Nodes.Count);
        PassiveSkillGraphNode legacyNode = afterLegacy.Groups[0].Nodes[^1];
        Assert.Equal(1u, legacyNode.Orbit);
        Assert.Equal(3u, legacyNode.OrbitIndex);
    }

    [Fact]
    public void AddPsgNode_WithPassiveSkillsDatPresent_CreatesMatchingDatRow_RespectsUInt16Limit_AndSyncsServerDb()
    {
        // Seed a PSG that already contains node 65534 (top of valid u16 range) so allocator must find a valid gap <= 65534.
        var psgDoc = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 12, 12, 40],
            Roots: [10u],
            Groups:
            [
                new PassiveSkillGraphGroup(0f, 0f, 0u, 0u, 0,
                [
                    new PassiveSkillGraphNode(10u, 0u, 0u, [65534u]),
                    new PassiveSkillGraphNode(65534u, 1u, 0u, []),
                ]),
            ]);
        File.WriteAllBytes(Path.Combine(_workspaceDir, "metadata_passiveskillgraph.psg"), PassiveSkillGraphCodec.Instance.Write(psgDoc));

        byte[] passivesDat = BuildPassiveSkillsDatBytes(
        [
            (10, "life_small_1", "Life", false),
            (65534, "edge_node", "Edge Passive", false),
            (500, "unplaced_notable", "Arcane Might", true),
        ]);
        string datPath = Path.Combine(_workspaceDir, "data", "passiveskills.datc64");
        Directory.CreateDirectory(Path.GetDirectoryName(datPath)!);
        File.WriteAllBytes(datPath, passivesDat);

        // Seed a minimal SQLite server DB with PassiveSkills table
        string serverDbPath = Path.Combine(_workspaceDir, "client.db");
        SeedServerDb(serverDbPath);

        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var serverSync = new ServerPassiveSyncService(serverDbPath, _workspaceDir);
        var vm = new GraphViewModel(assets, static () => { }, serverPassiveSync: serverSync);

        vm.LoadGraphByPath("metadata_passiveskillgraph.psg");
        string? newId = vm.AddNodeAt(420.0, -180.0);

        Assert.NotNull(newId);
        Assert.Equal(newId, vm.SelectedNode?.Id);
        Assert.True(ushort.TryParse(newId, out ushort parsedU16));
        Assert.InRange(parsedU16, (ushort)1, (ushort)65534);
        Assert.NotEqual((ushort)10, parsedU16);
        Assert.NotEqual((ushort)65534, parsedU16);
        Assert.NotEqual((ushort)500, parsedU16);

        // Matching row MUST exist in Data/PassiveSkills.datc64 so PoE never crashes on unknown skill
        PassiveSkillEffectInfo? datRow = assets.Data.GetPassiveSkillEffect(parsedU16);
        Assert.NotNull(datRow);
        Assert.Equal(parsedU16, datRow.PassiveSkillGraphId);
        Assert.Equal($"Custom Node {parsedU16}", datRow.Name);
        Assert.Equal($"custom_passive_{parsedU16}", datRow.Id);

        // Matching row MUST exist in server SQLite DB and be cleanly removed on RestoreStockRows
        Assert.Equal(1, CountServerDbRows(serverDbPath, parsedU16));
        ServerPassiveResetResult resetRes = serverSync.RestoreStockRows();
        Assert.True(resetRes.Restored);
        Assert.Equal(1, resetRes.RowsRestored);
        Assert.Equal(0, CountServerDbRows(serverDbPath, parsedU16));
    }

    [Fact]
    public void GraphViewModel_AddNodeAt_PlacesAtCursorAndSelectsNewNode_AcrossFormats()
    {
        SeedBasicGraphFixtures(_workspaceDir);
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });

        // 1. PSG
        vm.LoadGraphByPath("tree.psg");
        string? psgNewId = vm.AddNodeAt(612.0, -320.0);
        Assert.NotNull(psgNewId);
        Assert.Equal(psgNewId, vm.SelectedNode?.Id);
        Assert.Equal(612.0, vm.SelectedNode!.X, precision: 1);
        Assert.Equal(-320.0, vm.SelectedNode!.Y, precision: 1);

        // 2. FXGRAPH
        vm.LoadGraphByPath("effect.fxgraph");
        string? fxNewId = vm.AddNodeAt(480.0, 220.0, nodeTypeOverride: "Multiply");
        Assert.NotNull(fxNewId);
        Assert.Equal(fxNewId, vm.SelectedNode?.Id);
        Assert.StartsWith("Multiply:", fxNewId);
        Assert.Equal(480.0, vm.SelectedNode!.X, precision: 1);
        Assert.Equal(220.0, vm.SelectedNode!.Y, precision: 1);

        // 3. DGR
        vm.LoadGraphByPath("room.dgr");
        string? dgrNewId = vm.AddNodeAt(260.0, 140.0, labelOverride: "treasure_vault");
        Assert.NotNull(dgrNewId);
        Assert.Equal(dgrNewId, vm.SelectedNode?.Id);
        Assert.Equal("treasure_vault", vm.SelectedNode!.Label);
    }

    [Fact]
    public void GraphViewModel_CreateAndConnectNodeAt_SpawnsAndLinksFromSourceNode()
    {
        SeedBasicGraphFixtures(_workspaceDir);
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });

        // PSG drop-on-empty-canvas
        vm.LoadGraphByPath("tree.psg");
        string? spawnedPsg = vm.CreateAndConnectNodeAt("10", 300.0, 150.0);
        Assert.NotNull(spawnedPsg);
        Assert.Equal(spawnedPsg, vm.SelectedNode?.Id);
        Assert.Contains(vm.Edges, e => e.SourceId == "10" && e.TargetId == spawnedPsg);

        // FXGRAPH drop-on-empty-canvas
        vm.LoadGraphByPath("effect.fxgraph");
        string? spawnedFx = vm.CreateAndConnectNodeAt("ConstantFloat4:0", 520.0, 160.0);
        Assert.NotNull(spawnedFx);
        Assert.Equal(spawnedFx, vm.SelectedNode?.Id);
        Assert.Contains(vm.Edges, e => e.SourceId == "ConstantFloat4:0" && e.TargetId == spawnedFx);
    }

    [Fact]
    public void GraphViewModel_QuickAddSearchFiltering_AndCommit_WorksForFxGraphPsgAndDgr()
    {
        SeedBasicGraphFixtures(_workspaceDir);
        byte[] passivesDat = BuildPassiveSkillsDatBytes(
        [
            (10, "root_node", "Start", false),
            (20, "small_life", "Life", false),
            (777, "arcane_surge_notable", "Arcane Surge", true),
        ]);
        string datPath = Path.Combine(_workspaceDir, "data", "passiveskills.datc64");
        Directory.CreateDirectory(Path.GetDirectoryName(datPath)!);
        File.WriteAllBytes(datPath, passivesDat);

        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });

        // 1. FXGRAPH search + custom type
        vm.LoadGraphByPath("effect.fxgraph");
        vm.OpenQuickAddAt(100, 100, 410, 190);
        Assert.True(vm.IsQuickAddOpen);
        vm.QuickAddQuery = "Mult";
        Assert.Contains(vm.QuickAddItems, i => i.NodeType == "Multiply");
        vm.QuickAddQuery = "MyCustomShaderOp";
        Assert.Contains(vm.QuickAddItems, i => i.NodeType == "MyCustomShaderOp");
        string? createdFx = vm.CommitQuickAdd();
        Assert.False(vm.IsQuickAddOpen);
        Assert.NotNull(createdFx);
        Assert.StartsWith("MyCustomShaderOp:", createdFx);

        // 2. PSG search finds unplaced PassiveSkill candidate and spawns with its GraphId
        vm.LoadGraphByPath("tree.psg");
        vm.OpenQuickAddAt(120, 120, 280, -90);
        vm.QuickAddQuery = "Arcane";
        QuickAddItem arcaneItem = Assert.Single(vm.QuickAddItems, i => i.NodeId == "777");
        string? createdPsg = vm.CommitQuickAdd(arcaneItem);
        Assert.Equal("777", createdPsg);
        Assert.Equal("777", vm.SelectedNode?.Id);

        // 3. DGR tag quick-add
        vm.LoadGraphByPath("room.dgr");
        vm.OpenQuickAddAt(100, 100, 200, 120);
        vm.QuickAddQuery = "shrine_room";
        string? createdDgr = vm.CommitQuickAdd();
        Assert.NotNull(createdDgr);
        Assert.Equal("shrine_room", vm.SelectedNode?.Label);
    }

    [Fact]
    public void GraphViewModel_MultiSelect_FrameSelection_AndEdgeContextDisconnect()
    {
        SeedBasicGraphFixtures(_workspaceDir);
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });

        vm.LoadGraphByPath("tree.psg");
        vm.SelectNodes(["10", "20"]);
        Assert.Equal(2, vm.SelectedNodeCount);
        Assert.True(vm.Nodes.Single(n => n.Id == "10").IsSelected);
        Assert.True(vm.Nodes.Single(n => n.Id == "20").IsSelected);

        vm.FrameSelection(800, 600);
        Assert.True(vm.Zoom >= GraphViewModel.MinZoom && vm.Zoom <= 1.5);

        // Edge context menu disconnect
        GraphEdgeViewModel edge = Assert.Single(vm.Edges);
        vm.PrepareContextMenu(targetNode: null, worldX: 0, worldY: 0, targetEdge: edge);
        Assert.True(vm.CanDisconnectContextEdge);
        Assert.True(vm.DisconnectContextEdgeCommand.CanExecute(null));
        vm.DisconnectContextEdgeCommand.Execute(null);
        Assert.Empty(vm.Edges);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static void SeedBasicGraphFixtures(string dir)
    {
        var psgDoc = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 12, 12, 40],
            Roots: [10u],
            Groups:
            [
                new PassiveSkillGraphGroup(0f, 0f, 0u, 0u, 0,
                [
                    new PassiveSkillGraphNode(10u, 0u, 0u, [20u]),
                    new PassiveSkillGraphNode(20u, 1u, 2u, []),
                ]),
            ]);
        File.WriteAllBytes(Path.Combine(dir, "tree.psg"), PassiveSkillGraphCodec.Instance.Write(psgDoc));

        string dgrText = "version 19\r\nNodes: 2\r\nEdges: 1\r\n1 2 0 \"start\"\r\n3 4 0 \"end\"\r\n0 1 0 0\r\n";
        File.WriteAllBytes(Path.Combine(dir, "room.dgr"), AssetTextEncoding.EncodeForPath("room.dgr", dgrText));

        var fxDoc = new FxGraphDocument(
            Version: 2,
            ShaderGroup: ["Default"],
            Nodes:
            [
                new FxGraphNode("ConstantFloat4", 0, "pixel", [40, 40]),
                new FxGraphNode("AlbedoColor", 1, "pixel", [280, 40]),
            ],
            Links:
            [
                new FxGraphLink(
                    new FxGraphEndpoint("ConstantFloat4", 0, "pixel", "value"),
                    new FxGraphEndpoint("AlbedoColor", 1, "pixel", "color")),
            ]);
        File.WriteAllBytes(Path.Combine(dir, "effect.fxgraph"), FxGraphParser.Write(fxDoc));
    }

    private static byte[] BuildPassiveSkillsDatBytes(IReadOnlyList<(ushort GraphId, string Id, string Name, bool IsNotable)> rows)
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["PassiveSkills"];
        Dat64ColumnSchema idCol = schema.Columns.Single(static c => c.Name == "Id");
        Dat64ColumnSchema nameCol = schema.Columns.Single(static c => c.Name == "Name");
        Dat64ColumnSchema gidCol = schema.Columns.Single(static c => c.Name == "PassiveSkillGraphId");
        Dat64ColumnSchema notableCol = schema.Columns.Single(static c => c.Name == "IsNotable");

        byte[] sentinel = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(sentinel, Dat64Table.Sentinel);
        var emptyTable = new Dat64Table(0, schema.RowStride, [], sentinel, utf32Strings: false);
        var patcher = new Dat64TablePatcher(emptyTable);

        foreach ((ushort graphId, string id, string name, bool isNotable) in rows)
        {
            byte[] row = patcher.CreateBlankRow(schema);
            patcher.SetStringFresh(row, idCol.Offset, id);
            patcher.SetStringFresh(row, nameCol.Offset, name);
            Dat64TablePatcher.WriteUInt16(row, gidCol.Offset, graphId);
            Dat64TablePatcher.WriteBool(row, notableCol.Offset, isNotable);
            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    private static void SeedServerDb(string dbPath)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        conn.Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE "PassiveSkills" (
                "_row" INTEGER PRIMARY KEY,
                "Id" TEXT,
                "PassiveSkillGraphId" INTEGER,
                "Name" TEXT,
                "Stats" TEXT,
                "Stat1Value" INTEGER,
                "Stat2Value" INTEGER,
                "Stat3Value" INTEGER,
                "Stat4Value" INTEGER,
                "Stat5Value" INTEGER,
                "IsKeystone" INTEGER,
                "IsNotable" INTEGER
            );
            INSERT INTO "PassiveSkills" ("_row", "Id", "PassiveSkillGraphId", "Name", "Stats", "Stat1Value", "Stat2Value", "Stat3Value", "Stat4Value", "Stat5Value", "IsKeystone", "IsNotable")
            VALUES (0, 'life_small_1', 10, 'Life', '[]', 0, 0, 0, 0, 0, 0, 0);
            """;
        cmd.ExecuteNonQuery();
    }

    private static int CountServerDbRows(string dbPath, int graphId)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        conn.Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM \"PassiveSkills\" WHERE \"PassiveSkillGraphId\" = $gid;";
        cmd.Parameters.AddWithValue("$gid", graphId);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
}
