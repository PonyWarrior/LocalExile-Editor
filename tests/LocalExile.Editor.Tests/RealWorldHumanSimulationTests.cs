using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Dds;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Editor.App.Controls;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using LocalExile.Editor.LiveMcp;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalExile.Editor.Tests;

/// <summary>
/// Deep, multi-step Real-World Human Simulation Test Suite exercising every human-facing
/// ViewModel, Control, and UX workflow in <c>LocalExile.Editor.App</c> end-to-end.
/// </summary>
public sealed class RealWorldHumanSimulationTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _workspaceDir;

    public RealWorldHumanSimulationTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "le-editor-human-sim-" + Guid.NewGuid().ToString("N"));
        _workspaceDir = Path.Combine(_rootDir, "workspace");
        Directory.CreateDirectory(_workspaceDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDir))
        {
            try { Directory.Delete(_rootDir, recursive: true); } catch { /* ignore */ }
        }
    }

    private const string RichStatDescriptions = """
        description
        	1 base_maximum_life
        	1
        		# "{0:+d} to maximum Life"

        description
        	1 maximum_life_+%
        	2
        		1|# "{0}% increased maximum Life"
        		#|-1 "{0}% reduced maximum Life" negate 1

        description
        	1 spell_damage_+%
        	2
        		1|# "{0}% increased Spell Damage"
        		#|-1 "{0}% reduced Spell Damage" negate 1

        description
        	1 cast_speed_+%
        	2
        		1|# "{0}% increased Cast Speed"
        		#|-1 "{0}% reduced Cast Speed" negate 1

        description
        	1 base_maximum_mana
        	1
        		# "{0:+d} to maximum Mana"
        """;

    // =========================================================================
    // JOURNEY H1 — Full Passive & Atlas Tree Modding
    // =========================================================================

    [Fact]
    public void JourneyH1_FullPassiveTreeModding_Preview_InlineEdit_UndoRedo_ServerSync_Snapshot_RoundTrip()
    {
        // 1. Seed realistic Passive Tree PSG (multi-group, same-orbit curved edges, keystone, notable,
        //    mastery, jewel socket, anoint-only & proxy hidden nodes), PassiveSkills.datc64, Stats.datc64,
        //    stat descriptions, uiimages1.txt + DDS icons, and live server client.db.
        byte[] statsDat = BuildStatsDatBytes(["base_maximum_life", "maximum_life_+%", "spell_damage_+%", "cast_speed_+%", "base_maximum_mana"]);
        byte[] passivesDat = BuildPassiveSkillsDatBytes(
        [
            new PassiveSeed(50459, "witch_start", "Witch", Icon: "Art/2DArt/SkillIcons/passives/int.dds"),
            new PassiveSeed(100, "small_life_1", "Life", Icon: "Art/2DArt/SkillIcons/passives/life.dds", Stats: [(0, 12)]),
            new PassiveSeed(101, "notable_blood", "Cruel Preparation", IsNotable: true, Icon: "Art/2DArt/SkillIcons/passives/notable_life.dds", Stats: [(1, 10), (0, 20)]),
            new PassiveSeed(102, "keystone_eb", "Eldritch Battery", IsKeystone: true, Icon: "Art/2DArt/SkillIcons/passives/eb.dds", Stats: [(4, 50)]),
            new PassiveSeed(103, "mastery_life", "Life Mastery", IsMastery: true),
            new PassiveSeed(104, "jewel_1", "Jewel Socket", IsJewelSocket: true),
            new PassiveSeed(105, "anoint_only", "Tranquility", IsNotable: true, IsAnointmentOnly: true),
            new PassiveSeed(106, "proxy_node", "Cluster Proxy", IsProxy: true),
        ]);

        var stockPsg = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 16, 16, 40, 72, 72],
            Roots: [50459u],
            Groups:
            [
                new PassiveSkillGraphGroup(0f, 0f, 0u, 0u, 0,
                [
                    new PassiveSkillGraphNode(50459u, 0u, 0u, [100u]),
                    new PassiveSkillGraphNode(100u, 2u, 0u, [101u]),
                    new PassiveSkillGraphNode(101u, 2u, 2u, [102u, 103u]),
                    new PassiveSkillGraphNode(103u, 0u, 0u, []),
                ]),
                new PassiveSkillGraphGroup(600f, -200f, 2u, 0u, 0,
                [
                    new PassiveSkillGraphNode(102u, 1u, 0u, [104u]),
                    new PassiveSkillGraphNode(104u, 2u, 4u, [105u, 106u]),
                    new PassiveSkillGraphNode(105u, 2u, 5u, []),
                    new PassiveSkillGraphNode(106u, 2u, 6u, []),
                ]),
            ]);
        byte[] stockPsgBytes = PassiveSkillGraphCodec.Instance.Write(stockPsg);

        byte[] iconDds = BuildMinimalRgbaDds(8, 8, 220, 60, 60, 255);
        byte[] atlasDds = BuildMinimalRgbaDds(16, 16, 180, 140, 60, 255);
        string uiIndexText =
            "\"Art/2DArt/UIImages/InGame/PassiveSkillScreenNotableFrameActive\" \"Art/Textures/Interface/UIAtlas.dds\" 0 0 7 7\n" +
            "\"Art/2DArt/UIImages/InGame/PassiveSkillScreenGroupBackgroundMedium\" \"Art/Textures/Interface/UIAtlas.dds\" 8 0 15 7\n";
        byte[] uiIndexBytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(uiIndexText)).ToArray();

        string dbPath = Path.Combine(_rootDir, "client.db");
        CreateRealSchemaClientDb(
            dbPath,
            stats: [(0, "base_maximum_life"), (1, "maximum_life_+%"), (2, "spell_damage_+%"), (3, "cast_speed_+%"), (4, "base_maximum_mana")],
            passives:
            [
                (0, 50459, "witch_start", "Witch", "[]", 0, 0, 0, 0, 0),
                (1, 100, "small_life_1", "Life", "[0]", 12, 0, 0, 0, 0),
                (2, 101, "notable_blood", "Cruel Preparation", "[1,0]", 10, 20, 0, 0, 0),
                (3, 102, "keystone_eb", "Eldritch Battery", "[4]", 50, 0, 0, 0, 0),
            ],
            normalNodes: [(50459, "[100]"), (100, "[50459,101]"), (101, "[100,102,103]"), (102, "[101,104]"), (103, "[101]"), (104, "[102]")]);

        using var archive = new InMemoryArchive
        {
            ["metadata/passiveskillgraph.psg"] = stockPsgBytes,
            [DataTableService.StatsDatPath] = statsDat,
            [DataTableService.PassiveSkillsDatPath] = passivesDat,
            [StatDescriptionService.DefaultStatDescriptionsPath] = Encoding.UTF8.GetBytes(RichStatDescriptions),
            ["art/uiimages1.txt"] = uiIndexBytes,
            ["Art/Textures/Interface/UIAtlas.dds"] = atlasDds,
            ["Art/2DArt/SkillIcons/passives/notable_life.dds"] = iconDds,
        };

        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        using var mainVm = new MainWindowViewModel(assets, serverDbPath: dbPath);

        // 2. Open Passive Trees section -> verify graph loaded
        mainVm.OpenPassiveTreesCommand.Execute(null);
        GraphViewModel graph = mainVm.GraphEditor;
        Assert.True(graph.IsPsgLoaded);
        Assert.False(graph.IsAtlasPsg);
        Assert.Equal(8, graph.Nodes.Count);
        Assert.Equal(2, graph.Groups.Count);
        Assert.Equal(7, graph.PsgOrbits.Count);

        // 3. Search & cycle matches, select Notable #101
        GraphNodeViewModel? match = graph.SearchNodes("Cruel");
        Assert.NotNull(match);
        Assert.Equal("101", match!.Id);
        Assert.Same(match, graph.SelectedNode);
        Assert.True(match.IsNotable);
        Assert.Equal("Art/2DArt/SkillIcons/passives/notable_life.dds", match.IconPath);

        // 4. Toggle 1:1 In-Game Preview mode & verify PsgArcGeometry, PsgPreviewRules, GameTextureCache
        Assert.False(graph.IsInGamePreviewActive);
        graph.ToggleInGamePreviewCommand.Execute(null);
        Assert.True(graph.IsInGamePreviewActive);
        Assert.True(graph.IsPassivePreviewClassVisible);
        graph.PreviewClass = "Marauder";
        Assert.Equal("Str", PsgPreviewRules.MapPreviewClassToKey(graph.PreviewClass));
        graph.ToggleAlignmentGuidesCommand.Execute(null);
        Assert.True(graph.ShowAlignmentGuides);

        // Same-group same-orbit edge (100 -> 101 both in group 0, orbit 2) produces curved arc
        GraphNodeViewModel n100 = graph.Nodes.Single(n => n.Id == "100");
        GraphNodeViewModel n101 = graph.Nodes.Single(n => n.Id == "101");
        GraphNodeViewModel n102 = graph.Nodes.Single(n => n.Id == "102");
        GraphNodeViewModel n103 = graph.Nodes.Single(n => n.Id == "103");
        GraphNodeViewModel n105 = graph.Nodes.Single(n => n.Id == "105");
        GraphNodeViewModel n106 = graph.Nodes.Single(n => n.Id == "106");
        GraphGroupViewModel g0 = graph.Groups[0];

        Assert.True(PsgArcGeometry.TryComputeOrbitArc(
            n100.GroupIndex, n100.Orbit, n100.X, n100.Y,
            n101.GroupIndex, n101.Orbit, n101.X, n101.Y,
            g0.X, g0.Y, out PsgOrbitArc orbitArc));
        Assert.True(orbitArc.Radius > 10.0);
        // Cross-group edge (101 -> 102) is a straight connector (no orbit arc)
        Assert.False(PsgArcGeometry.TryComputeOrbitArc(
            n101.GroupIndex, n101.Orbit, n101.X, n101.Y,
            n102.GroupIndex, n102.Orbit, n102.X, n102.Y,
            g0.X, g0.Y, out _));

        // Preview visibility & connector rules
        Assert.True(PsgPreviewRules.ShouldShowNodeInGamePreview(n101));
        Assert.False(PsgPreviewRules.ShouldShowNodeInGamePreview(n105)); // anoint-only hidden
        Assert.False(PsgPreviewRules.ShouldShowNodeInGamePreview(n106)); // proxy hidden
        Assert.True(PsgPreviewRules.ShouldDrawConnectorInGamePreview(n100, n101));
        Assert.False(PsgPreviewRules.ShouldDrawConnectorInGamePreview(n101, n103)); // no connector into mastery center
        Assert.Equal(PsgPreviewRules.PassiveFrameNotableActive, PsgPreviewRules.ResolveNodeFrameSpriteName(n101, isAtlas: false));
        Assert.Equal(2, PsgPreviewRules.ResolveGroupBackgroundTier(graph.Groups[1], graph.Nodes.Where(n => n.GroupIndex == 1).ToList()));

        // GameTextureCache backed by GraphViewModel.TryReadAssetBytes decodes icon DDS & crops UI sprite
        using (var texCache = new GameTextureCache(
            graph.TryReadAssetBytes,
            maxEntries: 16,
            bitmapFactory: img => new DisposableSizeStub(img.Width, img.Height)))
        {
            var iconStub = Assert.IsType<DisposableSizeStub>(texCache.GetOrLoadSync(n101.IconPath!));
            Assert.Equal((8, 8), (iconStub.Width, iconStub.Height));

            var frameStub = Assert.IsType<DisposableSizeStub>(
                texCache.GetOrLoadSync(PsgPreviewRules.PassiveFrameNotableActive, isUiSprite: true));
            Assert.Equal((8, 8), (frameStub.Width, frameStub.Height));
        }

        // 5. Add new node -> connect edge -> select edge -> disconnect via DeleteSelection -> re-connect
        int initialNodeCount = graph.Nodes.Count;
        string? newNodeId = graph.AddNodeAt(320.0, -140.0);
        Assert.False(string.IsNullOrWhiteSpace(newNodeId));
        Assert.Equal(initialNodeCount + 1, graph.Nodes.Count);

        graph.ConnectNodes("101", newNodeId!);
        GraphEdgeViewModel? addedEdge = graph.Edges.FirstOrDefault(e =>
            (e.SourceId == "101" && e.TargetId == newNodeId) || (e.SourceId == newNodeId && e.TargetId == "101"));
        Assert.NotNull(addedEdge);

        graph.SelectedEdge = addedEdge;
        Assert.True(graph.CanDisconnectContextEdge);
        Assert.True(graph.DeleteSelection());
        Assert.Null(graph.SelectedEdge);
        Assert.DoesNotContain(graph.Edges, e =>
            (e.SourceId == "101" && e.TargetId == newNodeId) || (e.SourceId == newNodeId && e.TargetId == "101"));

        // Re-connect edge so topology includes the new node
        graph.ConnectNodes("101", newNodeId!);
        Assert.Contains(graph.Edges, e =>
            (e.SourceId == "101" && e.TargetId == newNodeId) || (e.SourceId == newNodeId && e.TargetId == "101"));

        // 6. Edit passive name & stats inline (Plain-English Stat Picker + Live PoE Tooltip update)
        Assert.True(graph.SelectNode("101"));
        Assert.True(graph.HasPassiveEffect);
        Assert.Equal("Cruel Preparation", graph.EditablePassiveName);

        graph.StatSearchQuery = "cast speed";
        Assert.Contains(graph.FilteredStatSearchResults, r => r.StatId == "cast_speed_+%");

        graph.EditablePassiveName = "Sanguine Mastery";
        graph.PassiveStatEntries[0].ValueText = "25"; // 25% increased maximum Life
        graph.NewStatIdInput = "cast_speed_+%";
        graph.NewStatValueInput = "14";
        graph.AddPassiveStatCommand.Execute(null);

        // Live PoE tooltip updates immediately before saving
        Assert.Equal("Sanguine Mastery", graph.PassiveTooltip.DisplayTitle);
        Assert.Contains(graph.PassiveTooltip.StatLines, l => l.Contains("25% increased maximum Life"));
        Assert.Contains(graph.PassiveTooltip.StatLines, l => l.Contains("14% increased Cast Speed"));

        // Save Passive Effect -> persists to PassiveSkills.datc64 + syncs server client.db
        graph.SavePassiveEffectCommand.Execute(null);
        Assert.Contains("synced server", graph.PassiveEffectStatusMessage, StringComparison.OrdinalIgnoreCase);

        (string dbName, string dbStats, int s1, int s2, int s3) = ReadPassiveRow(dbPath, 101);
        Assert.Equal("Sanguine Mastery", dbName);
        Assert.Equal("[1,0,3]", dbStats);
        Assert.Equal((25, 20, 14), (s1, s2, s3));

        // 7. Multi-step Undo/Redo via MainWindowViewModel
        Assert.True(mainVm.UndoCount >= 3);
        int countBeforeUndo = graph.Nodes.Count;
        mainVm.ExecuteUndo(); // undo PassiveSkills.datc64 edit
        mainVm.ExecuteUndo(); // undo connect_edge
        Assert.DoesNotContain(graph.Edges, e =>
            (e.SourceId == "101" && e.TargetId == newNodeId) || (e.SourceId == newNodeId && e.TargetId == "101"));

        mainVm.ExecuteRedo(); // redo connect_edge
        mainVm.ExecuteRedo(); // redo PassiveSkills.datc64 edit
        Assert.Equal(countBeforeUndo, graph.Nodes.Count);
        Assert.Contains(graph.Edges, e =>
            (e.SourceId == "101" && e.TargetId == newNodeId) || (e.SourceId == newNodeId && e.TargetId == "101"));

        // 8. Save PSG -> verify server client.db topology sync
        graph.SaveToWorkspaceCommand.Execute(null);
        Assert.Contains("synced passive graph", graph.StatusMessage, StringComparison.OrdinalIgnoreCase);
        int parsedNewId = int.Parse(newNodeId!);
        Dictionary<int, int[]> syncedNodes = ReadGraphNodes(dbPath, graphIndex: 0);
        Assert.True(syncedNodes.ContainsKey(parsedNewId));
        Assert.Contains(101, syncedNodes[parsedNewId]);
        Assert.Contains(parsedNewId, syncedNodes[101]);

        // 9. Create named snapshot -> modify again -> Restore snapshot -> verify round-trip fidelity
        mainVm.ChangesSummary.NewSnapshotName = "After Sanguine Build";
        mainVm.ChangesSummary.CreateSnapshotCommand.Execute(null);
        Assert.Single(mainVm.ChangesSummary.Snapshots);
        string snapId = mainVm.ChangesSummary.Snapshots[0].Id;

        // Modify again after snapshot
        Assert.True(graph.SelectNode("101"));
        graph.EditablePassiveName = "Temporary Throwaway Name";
        graph.SavePassiveEffectCommand.Execute(null);
        Assert.Equal("Temporary Throwaway Name", assets.Data.GetPassiveSkillEffect(101u)!.Name);

        // Restore snapshot -> Sanguine Mastery & added node must be restored faithfully
        mainVm.ChangesSummary.RestoreSnapshot(snapId);
        graph.ReloadCurrentGraphPreservingView("101");
        Assert.Equal("Sanguine Mastery", assets.Data.GetPassiveSkillEffect(101u)!.Name);
        Assert.Contains(graph.Nodes, n => n.Id == newNodeId);

        // 10. Reset to stock default -> workspace & server DB restored to stock
        graph.ResetToDefaultCommand.Execute(null);
        Assert.Equal(8, graph.Nodes.Count);
        Assert.Equal("Cruel Preparation", assets.Data.GetPassiveSkillEffect(101u)!.Name);
        Assert.Equal("Cruel Preparation", ReadPassiveRow(dbPath, 101).Name);
        Assert.False(ReadGraphNodes(dbPath, graphIndex: 0).ContainsKey(parsedNewId));
    }

    [Fact]
    public void JourneyH1b_AtlasTreePreviewRules_AndGraphCanvasControlLifecycle()
    {
        var atlasPsg = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 16, 16, 40],
            Roots: [29045u],
            Groups:
            [
                new PassiveSkillGraphGroup(0f, 0f, 5u, 0u, 0,
                [
                    new PassiveSkillGraphNode(29045u, 0u, 0u, [29046u]),
                    new PassiveSkillGraphNode(29046u, 2u, 0u, [29047u]),
                    new PassiveSkillGraphNode(29047u, 2u, 3u, []),
                ]),
            ]);

        byte[] passivesDat = BuildPassiveSkillsDatBytes(
        [
            new PassiveSeed(29045, "atlas_start", "Atlas Start"),
            new PassiveSeed(29046, "atlas_notable", "Shaping the Skies", IsNotable: true),
            new PassiveSeed(29047, "atlas_keystone", "Wandering Path", IsKeystone: true),
        ]);

        using var archive = new InMemoryArchive
        {
            ["metadata/atlasskillgraphs/atlasskillgraph.psg"] = PassiveSkillGraphCodec.Instance.Write(atlasPsg),
            [DataTableService.PassiveSkillsDatPath] = passivesDat,
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        var graphVm = new GraphViewModel(assets, static () => { });

        graphVm.LoadGraphByPath("metadata/atlasskillgraphs/atlasskillgraph.psg");
        Assert.True(graphVm.IsPsgLoaded);
        Assert.True(graphVm.IsAtlasPsg);

        graphVm.IsInGamePreview = true;
        Assert.True(graphVm.IsInGamePreviewActive);
        Assert.False(graphVm.IsPassivePreviewClassVisible); // Class portrait selector hidden for Atlas

        // Verify Atlas background tiers 1..6 & Atlas frame sprites
        (string? bgSprite, bool mirror) = PsgPreviewRules.ResolveGroupBackgroundSpriteSpec(5, isAtlas: true);
        Assert.Equal(PsgPreviewRules.AtlasGroupMediumBlankSprite, bgSprite);
        Assert.False(mirror);

        GraphNodeViewModel notable = graphVm.Nodes.Single(n => n.Id == "29046");
        GraphNodeViewModel keystone = graphVm.Nodes.Single(n => n.Id == "29047");
        Assert.Equal(PsgPreviewRules.AtlasFrameNotableNormal, PsgPreviewRules.ResolveNodeFrameSpriteName(notable, isAtlas: true));
        graphVm.SelectNode("29047");
        Assert.Equal(PsgPreviewRules.AtlasFrameKeystoneActive, PsgPreviewRules.ResolveNodeFrameSpriteName(keystone, isAtlas: true));

        // Verify GraphCanvasControl attaches, reacts to DataContext/property changes, and detaches cleanly
        var canvas = new GraphCanvasControl { DataContext = graphVm };
        graphVm.Zoom = 0.85;
        graphVm.PanBy(25, -40);
        graphVm.IsMiniMapVisible = false;
        graphVm.SelectNode("29046");
        canvas.DataContext = null;
    }

    // =========================================================================
    // JOURNEY H2 — Data Table, Item Card, Live Tooltip, Ctrl+K Palette & Tabs
    // =========================================================================

    [Fact]
    public void JourneyH2_CommandPalette_DataTables_ItemCard_Tooltip_Tabs_ChangesSummary()
    {
        byte[] statsDat = BuildStatsDatBytes(["base_maximum_life", "fire_damage_+%"]);
        byte[] passivesDat = BuildPassiveSkillsDatBytes(
        [
            new PassiveSeed(100, "crimson_fortitude", "Crimson Fortitude", IsNotable: true, Stats: [(0, 40)]),
        ]);
        byte[] baseItemsDat = BuildBaseItemTypesDat(
        [
            ("Metadata/Items/Weapons/TwoHandSwords/TwoHandSword1", "Corroded Blade", 5),
            ("Metadata/Items/Rings/Ring1", "Iron Ring", 1),
        ]);
        byte[] modsDat = BuildModsDat(
        [
            ("LocalAddedPhysicalDamage1", "Glinting", 2),
            ("MaximumLifeIncreasePercent1", "Vigorous", 12),
        ]);
        byte[] wordsDat = BuildWordsDat(["Bramble", "Vortex"]);
        byte[] monstersDat = BuildMonsterVarietiesDat(
        [
            ("Metadata/Monsters/Hillock/Hillock", "Hillock"),
        ]);
        byte[] psgBytes = PassiveSkillGraphCodec.Instance.Write(new PassiveSkillGraphDocument(
            3, 0, [1, 6], [100u], [new PassiveSkillGraphGroup(0, 0, 0, 0, 0, [new PassiveSkillGraphNode(100u, 0, 0, [])])]));

        // Also seed a workspace SQLite world.db for DataTableEditorViewModel row editing + SQL staging
        string worldDbPath = Path.Combine(_workspaceDir, "world.db");
        CreateSampleWorldDb(worldDbPath);

        using var archive = new InMemoryArchive
        {
            [DataTableService.StatsDatPath] = statsDat,
            [DataTableService.PassiveSkillsDatPath] = passivesDat,
            [StatDescriptionService.DefaultStatDescriptionsPath] = Encoding.UTF8.GetBytes(RichStatDescriptions),
            ["data/baseitemtypes.datc64"] = baseItemsDat,
            ["data/mods.datc64"] = modsDat,
            ["data/words.datc64"] = wordsDat,
            ["data/monstervarieties.datc64"] = monstersDat,
            ["metadata/passiveskillgraph.psg"] = psgBytes,
            ["metadata/notes.txt"] = Encoding.UTF8.GetBytes("Initial modder notes\n"),
        };

        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        using var mainVm = new MainWindowViewModel(assets);

        // 1. Ctrl+K Command Palette: open, empty query, no-match, fuzzy match, keyboard nav, execute actions
        CommandPaletteViewModel palette = mainVm.CommandPalette;
        palette.Open();
        Assert.True(palette.IsOpen);
        Assert.True(palette.IsEntityIndexBuilt);
        Assert.NotEmpty(palette.Results);

        // No-match query
        palette.Query = "zzzz_nonexistent_token_999";
        Assert.True(palette.HasNoResults);
        Assert.False(palette.ExecuteSelected());

        // Fuzzy subsequence search ("crfort" -> "Crimson Fortitude")
        palette.Query = "crfort";
        Assert.Contains(palette.Results, r => r.Category == "Passive" && r.Title == "Crimson Fortitude");

        // Keyboard navigation wraps around cleanly
        palette.Query = string.Empty;
        CommandPaletteItem? first = palette.SelectedItem;
        palette.MoveSelectionDown();
        Assert.NotSame(first, palette.SelectedItem);
        palette.MoveSelectionUp();
        Assert.Same(first, palette.SelectedItem);

        // Search and open Monster in Data Table via Command Palette
        palette.Query = "Hillock";
        Assert.Contains(palette.Results, r => r.Category == "Monster" && r.Title == "Hillock");
        Assert.True(palette.ExecuteSelected());
        Assert.False(palette.IsOpen);
        Assert.Equal(EditorWorkspaceSection.DataSqlite, mainVm.ActiveSection);
        Assert.Contains("Hillock", mainVm.DataTableEditor.SqlResultText);

        // 2. Data Table Editor: inspect DAT64 + filter & edit SQLite world.db rows
        DataTableEditorViewModel dt = mainVm.DataTableEditor;
        dt.LoadDatTable("data/baseitemtypes.datc64", filter: "Corroded");
        Assert.Single(dt.FilteredRows);
        Assert.Contains("Corroded Blade", dt.SqlResultText);

        dt.RefreshDatabases();
        Assert.Contains("world.db", dt.Databases);
        dt.SelectedDatabase = "world.db";
        dt.TableFilterText = "npc";
        Assert.Single(dt.FilteredTables);
        dt.SelectedTable = dt.FilteredTables[0];
        Assert.Equal(2, dt.FilteredRows.Count);

        dt.RowFilterText = "Tarkleigh";
        Assert.Single(dt.FilteredRows);
        dt.SelectedRow = dt.FilteredRows[0];
        DataTableRowField titleField = dt.SelectedRowFields.Single(f => f.Column == "title");
        titleField.Value = "Master Armoursmith";
        Assert.True(dt.HasModifiedRowFields);
        Assert.True(dt.StageRowEditCommand.CanExecute(null));

        dt.StageRowEditCommand.Execute(null);
        Assert.Contains("UPDATE", dt.StagedSqlText, StringComparison.OrdinalIgnoreCase);
        dt.ExecuteStageSql(dryRun: true);
        Assert.Contains("Dry-run OK", dt.StatusMessage);

        dt.ApplyRowChangesCommand.Execute(null);
        Assert.Contains("Applied 1 field change", dt.StatusMessage);
        Assert.Equal("Master Armoursmith", dt.SelectedRow!.Values["title"]);

        // 3. Item Card Editor + Live PoeTooltipViewModel across BaseItemTypes, Mods, Words, PassiveSkills
        palette.Open();
        palette.Query = "Iron Ring";
        Assert.Contains(palette.Results, r => r.Category == "Item" && r.Title == "Iron Ring");
        Assert.True(palette.ExecuteSelected());
        Assert.Equal(EditorWorkspaceSection.ItemsUniques, mainVm.ActiveSection);

        ItemCardEditorViewModel card = mainVm.ItemCardEditor;
        Assert.True(card.IsBaseItemTypesCategory);
        Assert.Equal("Iron Ring", card.EditableName);
        Assert.Equal("#8A8A8A", card.LiveTooltip.BorderHex); // Normal base item border

        card.EditableName = "Gilded Iron Ring";
        card.EditableSecondaryField = "12";
        card.EditableFlavorText = "Forged in Lioneye's Watch.";
        Assert.Equal("Gilded Iron Ring", card.LiveTooltip.DisplayTitle);
        Assert.Contains(card.LiveTooltip.StatLines, l => l.Contains("Requires Level 12"));
        Assert.True(card.LiveTooltip.HasFlavorText);
        card.SaveCommand.Execute(null);
        Assert.Contains("Saved BaseItemTypes", card.StatusMessage);

        // Switch to Mods category
        card.SelectCategoryCommand.Execute("Mods");
        Assert.True(card.IsModsCategory);
        card.SearchQuery = "Glinting";
        Assert.NotNull(card.SelectedEntity);
        Assert.Equal("#6C7BFF", card.LiveTooltip.BorderHex); // Magic/Mod border
        card.EditableName = "Gleaming";
        card.EditableSecondaryField = "8";
        card.SaveCommand.Execute(null);
        Assert.Contains("Saved Mods", card.StatusMessage);

        // Switch to PassiveSkills category & edit stats with live tooltip update
        card.SelectCategoryCommand.Execute("PassiveSkills");
        card.SearchQuery = "Crimson";
        Assert.NotNull(card.SelectedEntity);
        Assert.Equal("#C8A253", card.LiveTooltip.BorderHex); // Notable border
        card.EditableStats[0].NumericValue = 75;
        Assert.Contains(card.LiveTooltip.StatLines, l => l.Contains("+75 to maximum Life"));
        card.SaveCommand.Execute(null);
        Assert.Contains("Saved Passive", card.StatusMessage);

        // 4. Open multiple tabs, edit text -> dirty indicator ("*"), switch tabs, save, inspect ChangesSummary & revert
        WorkspaceTabItem notesTab = mainVm.OpenAssetTab("metadata/notes.txt");
        WorkspaceTabItem psgTab = mainVm.OpenAssetTab("metadata/passiveskillgraph.psg");
        Assert.Contains(notesTab, mainVm.OpenTabs);
        Assert.Contains(psgTab, mainVm.OpenTabs);

        mainVm.SelectTab(notesTab);
        Assert.False(notesTab.IsDirty);
        mainVm.DocumentText = "Initial modder notes\nAdded custom ring balance notes.\n";
        Assert.True(notesTab.IsDirty);
        Assert.EndsWith(" *", notesTab.DisplayTitle);

        // Stage & commit document edit
        mainVm.StageDocumentEditCommand.Execute(null);
        mainVm.CommitStagedCommand.Execute(null);
        Assert.False(notesTab.IsDirty);

        // Switch to ChangesSummary -> inspect semantic diffs -> revert single file
        mainVm.OpenChangesSummaryCommand.Execute(null);
        Assert.True(mainVm.ChangesSummary.ChangedFiles.Count >= 3);
        ChangedFileItemViewModel? notesChange = mainVm.ChangesSummary.ChangedFiles
            .FirstOrDefault(f => f.VirtualPath == "metadata/notes.txt");
        Assert.NotNull(notesChange);
        Assert.True(notesChange!.CanRevertToStock);
        notesChange.RevertCommand.Execute(null);
        Assert.DoesNotContain(mainVm.ChangesSummary.ChangedFiles, f => f.VirtualPath == "metadata/notes.txt");
    }

    // =========================================================================
    // JOURNEY H3 — Structured Asset Inspector & Modder Tools M5
    // =========================================================================

    [Fact]
    public async Task JourneyH3_StructuredAssetInspector_FindUsages_ConflictChecker_DatPatch_ModPackager()
    {
        byte[] stockBaseItems = BuildBaseItemTypesDat(
        [
            ("Metadata/Items/Weapons/AetherSword", "Aether Sword", 10),
            ("Metadata/Items/Weapons/IronAxe", "Iron Axe", 15),
        ]);
        byte[] stockPsg = PassiveSkillGraphCodec.Instance.Write(new PassiveSkillGraphDocument(
            3, 0, [1, 6], [26725u], [new PassiveSkillGraphGroup(0, 0, 0, 0, 0, [new PassiveSkillGraphNode(26725u, 0, 0, [])])]));

        string otContent = "version 2\nextends \"Metadata/Items/Weapons/AbstractWeapon\"\n\nBase\n{\n\ttag = \"aether_weapon\"\n}\n";
        string aoContent = "version 2\nextends \"Metadata/Monsters/AbstractMonster\"\n\nAnimated\n{\n\tanimation_controller = \"Art/Models/aether.ast\"\n}\n";
        string uiContent = "<LAYOUT>\nbegin Standard::Frame\n\tid = \"AetherPanel\";\n\twidth = 320;\nend\n";
        string envContent = "{\n  \"version\": 1,\n  \"fog\": {\n    \"density\": 0.25\n  }\n}\n";
        string matContent = "{\n  \"version\": 2,\n  \"defaultgraphinstance\": {\n    \"parent\": \"Art/Materials/aether_base.fxgraph\"\n  }\n}\n";
        byte[] fxGraphBytes = FxGraphParser.Write(new FxGraphDocument(
            Version: 2,
            ShaderGroup: ["Default"],
            Nodes: [new FxGraphNode("ConstantFloat", 0, "pixel", [40, 40])],
            Links: []));
        string dgrContent = "version 18\nSize: 2 2\nResolution: 23 23\nMasterFile: \"Metadata/Terrain/test.tsi\"\nNodes: 1\n0 0 1 1 0 0 \"aether_room\"\nEdges: 0\n";
        string ffxContent = "// Aether shader fragment\nfloat4 main() : SV_Target { return float4(1,1,1,1); }\n";

        using var archive = new InMemoryArchive
        {
            ["data/baseitemtypes.datc64"] = stockBaseItems,
            ["metadata/passiveskillgraph.psg"] = stockPsg,
            ["metadata/items/weapons/aethersword.ot"] = Encoding.UTF8.GetBytes(otContent),
            ["metadata/monsters/aether.ao"] = Encoding.UTF8.GetBytes(aoContent),
            ["metadata/ui/aether.ui"] = AssetTextEncoding.EncodeUtf16LeCrlf(uiContent, includeBom: true),
            ["metadata/environment/aether.env"] = Encoding.UTF8.GetBytes(envContent),
            ["art/materials/aether.mat"] = Encoding.UTF8.GetBytes(matContent),
            ["art/materials/aether_base.fxgraph"] = fxGraphBytes,
            ["metadata/terrain/aether.dgr"] = Encoding.UTF8.GetBytes(dgrContent),
            ["shaders/aether.ffx"] = Encoding.UTF8.GetBytes(ffxContent),
        };

        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        using var mainVm = new MainWindowViewModel(assets);

        // 1. Inspect every structured asset type and edit properties in .ot, .ao, .ui, .env, .mat
        StructuredAssetInspectorViewModel inspector = mainVm.StructuredInspector;

        inspector.LoadAssetByPath("metadata/items/weapons/aethersword.ot");
        Assert.NotEmpty(inspector.FilteredFields);
        inspector.TargetScopeInput = "Base";
        inspector.EditKeyInput = "tag";
        inspector.EditValueInput = "\"aether_blade_v2\"";
        inspector.ApplyStructuredEditCommand.Execute(null);
        Assert.Contains("Updated 'tag'", inspector.StatusMessage);
        inspector.ValidateAssetCommand.Execute(null);
        Assert.Contains("VALID", inspector.StatusMessage);

        inspector.LoadAssetByPath("metadata/monsters/aether.ao");
        Assert.NotEmpty(inspector.FilteredFields);
        inspector.TargetScopeInput = "Animated";
        inspector.EditKeyInput = "animation_controller";
        inspector.EditValueInput = "\"Art/Models/aether_v2.ast\"";
        inspector.ApplyStructuredEditCommand.Execute(null);
        Assert.Contains("Updated 'animation_controller'", inspector.StatusMessage);

        inspector.LoadAssetByPath("metadata/ui/aether.ui");
        inspector.FieldFilterText = "width";
        Assert.Single(inspector.FilteredFields);
        inspector.SelectedField = inspector.FilteredFields[0];
        inspector.EditValueInput = "480";
        inspector.ApplyStructuredEditCommand.Execute(null);
        Assert.Contains("Updated 'width'", inspector.StatusMessage);
        inspector.FieldFilterText = string.Empty;

        inspector.LoadAssetByPath("metadata/environment/aether.env");
        inspector.TargetScopeInput = "fog";
        inspector.EditKeyInput = "density";
        inspector.EditValueInput = "0.5";
        inspector.ApplyStructuredEditCommand.Execute(null);
        Assert.Contains("Updated 'density'", inspector.StatusMessage);

        inspector.LoadAssetByPath("art/materials/aether.mat");
        Assert.NotEmpty(inspector.FilteredFields);
        inspector.TargetScopeInput = string.Empty;
        inspector.EditKeyInput = "version";
        inspector.EditValueInput = "3";
        inspector.ApplyStructuredEditCommand.Execute(null);
        Assert.Contains("Updated 'version'", inspector.StatusMessage);

        // Inspect .fxgraph and .ffx read-only views cleanly
        inspector.LoadAssetByPath("art/materials/aether_base.fxgraph");
        Assert.Contains("ConstantFloat", inspector.StructuredJsonText);
        inspector.LoadAssetByPath("shaders/aether.ffx");
        Assert.Contains("SV_Target", inspector.StructuredJsonText);

        // Also edit a DAT64 row so DatPatch export & Conflict Checker have a real DAT64 diff
        AssetOperationResult<DatCellEditResult> datEdit = assets.Data.EditDatCell(
            "data/baseitemtypes.datc64", 0, "Name", "Ascended Aether Sword", tableName: "BaseItemTypes");
        Assert.True(datEdit.Ok, datEdit.ErrorMessage);

        // 2. Find All Usages across DAT64, OT, UI, PSG + verify navigation callback
        ModPackagerViewModel modTools = mainVm.ModPackager;
        modTools.UsageQuery = "Aether";
        AssetUsageReport usageReport = await modTools.RunFindUsagesAsync();
        Assert.False(usageReport.Cancelled);
        Assert.True(modTools.UsageHits.Count >= 3);
        Assert.Contains(modTools.UsageHits, h => h.VirtualPath == "data/baseitemtypes.datc64");
        Assert.Contains(modTools.UsageHits, h => h.VirtualPath == "metadata/items/weapons/aethersword.ot");

        // Click Navigate on a usage hit -> routes MainWindowViewModel
        UsageHitItemViewModel otHit = modTools.UsageHits.First(h => h.VirtualPath == "metadata/items/weapons/aethersword.ot");
        otHit.NavigateCommand.Execute(null);

        // 3. Conflict & Stock Drift Checker against a competing mod folder
        string otherModDir = Path.Combine(_rootDir, "other-mod");
        Directory.CreateDirectory(Path.Combine(otherModDir, "metadata", "ui"));
        File.WriteAllText(Path.Combine(otherModDir, "metadata", "ui", "aether.ui"), "const OTHER = 1\n");

        modTools.CompareModFolder = otherModDir;
        ModConflictReport conflictReport = modTools.RunConflictCheck();
        Assert.True(conflictReport.ConflictCount >= 1);
        Assert.Contains(modTools.ConflictItems, c => c.IsConflict && c.VirtualPath == "metadata/ui/aether.ui");

        // 4. Export minimal DatPatch JSON & verify round-trip parse
        modTools.ModId = "aether-overhaul";
        DatPatchBundleExportResult patchExport = modTools.ExportDatPatchJson();
        Assert.Equal(1, patchExport.TableCount);
        Assert.Equal(1, patchExport.TotalModifiedRows);
        DatPatchDocument parsedPatch = DatPatchDocument.Parse(patchExport.Json);
        Assert.Equal("aether-overhaul", parsedPatch.ModId);
        Assert.Equal("Ascended Aether Sword", parsedPatch.Tables["BaseItemTypes"].Modify[0].Fields["Name"].GetString());

        // 5. Package mod.json + zip & verify exported files + manifest on disk
        string outDir = Path.Combine(_rootDir, "mod-out");
        Directory.CreateDirectory(outDir);
        modTools.ModName = "Aether Overhaul";
        modTools.ModVersion = "2.1.0";
        modTools.ModAuthor = "HumanSim";
        modTools.ModDescription = "Comprehensive Aether rework.";
        modTools.OutputDirectory = outDir;
        modTools.CreateZip = true;
        modTools.ConvertDatToPatchJson = true;

        ModPackageResult pkg = modTools.PackageMod();
        Assert.True(pkg.Ok, pkg.Summary);
        Assert.False(modTools.IsBlockedByPreflight);
        Assert.NotNull(pkg.OutputFolderPath);
        Assert.NotNull(pkg.ZipFilePath);
        Assert.True(File.Exists(pkg.ZipFilePath));

        string modJsonPath = Path.Combine(pkg.OutputFolderPath!, "mod.json");
        Assert.True(File.Exists(modJsonPath));
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(modJsonPath));
        Assert.Equal("aether-overhaul", manifest.RootElement.GetProperty("id").GetString());
        Assert.Equal("2.1.0", manifest.RootElement.GetProperty("version").GetString());
        Assert.Equal("client", manifest.RootElement.GetProperty("nativeClient").GetProperty("payloadDir").GetString());

        using ZipArchive zip = ZipFile.OpenRead(pkg.ZipFilePath!);
        List<string> zipEntries = zip.Entries.Select(static e => e.FullName.Replace('\\', '/')).ToList();
        Assert.Contains(zipEntries, e => e.EndsWith("/mod.json", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(zipEntries, e => e.EndsWith("/client/patches/aether-overhaul.datpatch.json", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(zipEntries, e => e.EndsWith("/client/metadata/ui/aether.ui", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(zipEntries, e => e.Contains("/client/overlay/", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(zipEntries, e => e.Contains(EditorWorkspace.HistoryDirectoryName, StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    // JOURNEY H4 — Live Sandbox & Telemetry Console M4 (Real Loopback HTTP/SSE)
    // =========================================================================

    [Fact]
    public async Task JourneyH4_LiveSandbox_Recipes_RealLoopbackHttpSse_Restarts_AndOfflineGracefulUx()
    {
        byte[] statsDat = BuildStatsDatBytes(["base_maximum_life", "fire_damage_+%"]);
        byte[] passivesDat = BuildPassiveSkillsDatBytes(
        [
            new PassiveSeed(100, "small_life_1", "Life", Stats: [(0, 20)]),
        ]);
        byte[] psgBytes = PassiveSkillGraphCodec.Instance.Write(new PassiveSkillGraphDocument(
            3, 0, [1, 6, 16], [100u], [new PassiveSkillGraphGroup(0, 0, 0, 0, 0, [new PassiveSkillGraphNode(100u, 0, 0, [])])]));

        string dbPath = Path.Combine(_rootDir, "live-client.db");
        CreateRealSchemaClientDb(
            dbPath,
            stats: [(0, "base_maximum_life"), (1, "fire_damage_+%")],
            passives: [(0, 100, "small_life_1", "Life", "[0]", 20, 0, 0, 0, 0)],
            normalNodes: [(100, "[]")]);

        using var archive = new InMemoryArchive
        {
            [DataTableService.StatsDatPath] = statsDat,
            [DataTableService.PassiveSkillsDatPath] = passivesDat,
            [StatDescriptionService.DefaultStatDescriptionsPath] = Encoding.UTF8.GetBytes(RichStatDescriptions),
            ["metadata/passiveskillgraph.psg"] = psgBytes,
        };

        // Start two real loopback HTTP/SSE servers (LECE Client + Gateway Server)
        using var clientServer = new MockLoopbackLiveServer("lece-human-sim-token-0123456789");
        using var gatewayServer = new MockLoopbackLiveServer("gw-human-sim-token-fedcba987654");

        var fakeClientRunner = new FakeClientProcessRunner();
        string fakeClientExe = Path.Combine(_rootDir, "PathOfExile.exe");
        string fakePidFile = Path.Combine(_rootDir, "client.pid");
        fakeClientRunner.ExistingFiles.Add(fakeClientExe);

        var fakeServerRunner = new FakeServerRestartRunner();
        string fakeRestartScript = Path.Combine(_rootDir, "restart-server.ps1");
        fakeServerRunner.ExistingFiles.Add(fakeRestartScript);

        var liveOpts = new LiveMcpOptions(
            ClientUrl: clientServer.BaseUrl,
            ClientToken: clientServer.BearerToken,
            ServerUrl: gatewayServer.BaseUrl,
            ServerToken: gatewayServer.BearerToken,
            AllowWrites: true);

        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        using var mainVm = new MainWindowViewModel(
            assets,
            liveOptions: liveOpts,
            clientRestartConfig: new ClientRestartConfig(fakeClientExe, _rootDir, "--sandbox", fakePidFile, clientServer.Port, _workspaceDir),
            clientProcessRunner: fakeClientRunner,
            serverDbPath: dbPath,
            serverRestartConfig: new ServerRestartConfig(fakeRestartScript, _rootDir, gatewayServer.Port),
            serverRestartRunner: fakeServerRunner);

        // 1. Execute all 3 Sandbox Recipes + check ReloadImpact classification
        SandboxRecipesViewModel recipes = mainVm.SandboxRecipes;
        recipes.EnsureInitialized();
        recipes.KeystoneName = "Solar Bastion";
        recipes.KeystoneStatSearch = "maximum life";
        recipes.KeystoneStatValue = "150";
        recipes.KeystoneConnectNodeId = "100";
        Assert.Equal("Solar Bastion", recipes.KeystonePreview.DisplayTitle);
        recipes.CreateKeystoneCommand.Execute(null);
        Assert.Contains("Solar Bastion", recipes.StatusMessage);

        recipes.BuffPassiveGraphId = "100";
        recipes.BuffMultiplier = "2.5";
        recipes.BuffFlatBonus = "10";
        recipes.BuffPassiveCommand.Execute(null);
        Assert.Equal(60, assets.Data.GetPassiveSkillEffect(100u)!.Stats[0].Value); // 20 * 2.5 + 10

        recipes.SwapLoadingScreenCommand.Execute(null);
        Assert.True(ws.WorkspaceFileExists("mod.json"));
        SandboxRecipeResult ddsSwap = assets.Recipes.SwapLoadingScreen(
            new SwapLoadingScreenRequest(recipes.LoadingScreenTargetPath, BuildMinimalRgbaDds(4, 4, 30, 60, 120, 255), "HumanSim"));
        Assert.True(ddsSwap.Ok, ddsSwap.Summary);
        Assert.True(ws.WorkspaceFileExists(recipes.LoadingScreenTargetPath));

        // ReloadImpact tracks both hot-reloadable (.dds) and restart-required (.psg/.datc64)
        LiveConsoleViewModel console = mainVm.LiveConsole;
        console.RefreshReloadImpact();
        Assert.True(console.ReloadImpact.HotReloadableCount >= 1);
        Assert.True(console.ReloadImpact.ClientRestartCount >= 1);

        // 2. Connect LiveBridge & LiveConsole to real loopback HTTP/SSE servers
        await console.ReconnectAsync();
        Assert.True(console.IsConnected);
        Assert.True(console.IsClientConnected);
        Assert.True(console.IsServerConnected);
        Assert.Equal("1_1_town", console.CurrentZone);
        Assert.True(console.CanSendGmCommand);

        // 3. Tail real SSE streams from client & server + filter & copy
        console.SseTopicsFilter = string.Empty;
        await console.TailClientEventsAsync(limit: 10, timeoutMs: 500);
        await console.TailServerPacketsAsync(limit: 10, timeoutMs: 500);
        Assert.Contains(console.FilteredEntries, e => e.Severity == LiveLogSeverity.Error && e.Message.Contains("HLSL"));
        Assert.Contains(console.FilteredEntries, e => e.Source == "Core");

        console.SeverityFilter = "Error";
        Assert.All(console.FilteredEntries, e => Assert.Equal(LiveLogSeverity.Error, e.Severity));
        console.SeverityFilter = "All";
        console.SearchQuery = "HLSL";
        Assert.NotEmpty(console.FilteredEntries);
        Assert.Contains("HLSL", console.BuildFilteredCopyText());
        console.SearchQuery = string.Empty;

        // 4. Dispatch GM commands over real HTTP POST /cmd + verify Up/Down history
        LiveCommandResult gm1 = await console.SendGmCommandAsync("/god");
        LiveCommandResult gm2 = await console.SendGmCommandAsync("/level 95");
        Assert.True(gm1.Ok);
        Assert.True(gm2.Ok);
        Assert.Contains(gatewayServer.Requests, r => r.Method == "POST" && r.RawPath == "/cmd" && r.Body.Contains("/god"));
        Assert.Contains(gatewayServer.Requests, r => r.Method == "POST" && r.RawPath == "/cmd" && r.Body.Contains("/level 95"));

        console.NavigateCommandHistoryUp();
        Assert.Equal("/level 95", console.GmCommandInput);
        console.NavigateCommandHistoryUp();
        Assert.Equal("/god", console.GmCommandInput);

        // 5. Push/Delete overlay memory-file & Hot-Reload + ApplyAndTest (triggers client restart runner)
        await mainVm.LiveBridge.PushMemoryFileAsync();
        Assert.True(clientServer.MemoryFiles.ContainsKey(mainVm.LiveBridge.OverlayVirtualPath));
        await mainVm.LiveBridge.DeleteMemoryFileAsync();
        Assert.False(clientServer.MemoryFiles.ContainsKey(mainVm.LiveBridge.OverlayVirtualPath));

        ApplyAndTestResult applyRes = await console.ApplyAndTestAsync();
        Assert.True(applyRes.PreflightOk);
        Assert.True(applyRes.HotReloadAttempted);
        Assert.True(applyRes.HotReloadSucceeded);
        Assert.True(applyRes.ClientRestartRequired);
        Assert.True(applyRes.ClientRestartTriggered);
        Assert.Equal(1, fakeClientRunner.StartCalls);

        // Test ServerRestartConfig via LiveBridge.RestartServerAsync
        int serverCallsBefore = fakeServerRunner.RunCalls;
        bool serverRestarted = await mainVm.LiveBridge.RestartServerAsync(TimeSpan.FromMilliseconds(500));
        Assert.True(serverRestarted);
        Assert.Equal(serverCallsBefore + 1, fakeServerRunner.RunCalls);

        // Test ClientRestartGuard PID mismatch refuses to kill unrelated process
        ClientRestartGuard.WritePidFile(fakePidFile, 99999);
        fakeClientRunner.RunningProcessPaths[99999] = @"C:\Windows\System32\notepad.exe";
        bool blockedRestart = await mainVm.LiveBridge.RestartClientAsync(TimeSpan.FromMilliseconds(300));
        Assert.False(blockedRestart);
        Assert.Contains("mismatch", mainVm.LiveBridge.StatusMessage, StringComparison.OrdinalIgnoreCase);

        // 6. Graceful offline / disconnect / unreachable server UX
        console.Disconnect();
        Assert.True(console.IsDisconnected);
        Assert.False(console.CanSendGmCommand);

        // Point to an unused closed loopback port -> Reconnect & operations must fail cleanly without throwing
        int closedPort = GetUnusedLoopbackPort();
        mainVm.LiveBridge.ClientUrlText = $"http://127.0.0.1:{closedPort}";
        mainVm.LiveBridge.ServerUrlText = $"http://127.0.0.1:{closedPort}";

        await console.ReconnectAsync();
        Assert.False(console.IsConnected);
        Assert.True(console.IsToastWarning);

        HotReloadOutcome offlineReload = await console.HotReloadOverlaysAsync();
        Assert.False(offlineReload.Ok);

        LiveCommandResult offlineGm = await console.SendGmCommandAsync("/god");
        Assert.False(offlineGm.Ok);

        // Wrong bearer token against live server reports unauthorized cleanly
        mainVm.LiveBridge.ClientUrlText = clientServer.BaseUrl;
        mainVm.LiveBridge.ClientTokenText = "wrong-token";
        await mainVm.LiveBridge.ConnectAsync();
        Assert.False(mainVm.LiveBridge.IsClientConnected);
        Assert.Contains("LIVE_UNAUTHORIZED", mainVm.LiveBridge.ClientStatus, StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // JOURNEY H5 — Adversarial / Messy Human Inputs
    // =========================================================================

    [Fact]
    public void JourneyH5a_Rapid20StepUndoRedoSpam_AndDeleteSelectedMidEdit()
    {
        byte[] statsDat = BuildStatsDatBytes(["base_maximum_life"]);
        byte[] passivesDat = BuildPassiveSkillsDatBytes(
        [
            new PassiveSeed(100, "life_node", "Life Node", Stats: [(0, 10)]),
            new PassiveSeed(101, "life_node_2", "Second Life", Stats: [(0, 15)]),
        ]);
        byte[] psgBytes = PassiveSkillGraphCodec.Instance.Write(new PassiveSkillGraphDocument(
            3, 0, [1, 6, 16], [100u],
            [
                new PassiveSkillGraphGroup(0, 0, 0, 0, 0,
                [
                    new PassiveSkillGraphNode(100u, 0, 0, [101u]),
                    new PassiveSkillGraphNode(101u, 1, 0, []),
                ]),
            ]));

        using var archive = new InMemoryArchive
        {
            [DataTableService.StatsDatPath] = statsDat,
            [DataTableService.PassiveSkillsDatPath] = passivesDat,
            ["metadata/passiveskillgraph.psg"] = psgBytes,
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        using var mainVm = new MainWindowViewModel(assets);

        mainVm.OpenPassiveTrees();
        GraphViewModel graph = mainVm.GraphEditor;

        // 1. Perform 10 rapid mutations, then spam 20 Undos (past 0) and 20 Redos (past max)
        var addedIds = new List<string>();
        for (int i = 0; i < 10; i++)
        {
            string? id = graph.AddNodeAt(100 + (i * 50), 50);
            Assert.NotNull(id);
            addedIds.Add(id!);
        }

        Assert.Equal(12, graph.Nodes.Count);
        Assert.True(mainVm.UndoCount >= 10);

        for (int i = 0; i < 20; i++)
        {
            mainVm.ExecuteUndo();
        }

        Assert.Equal(0, mainVm.UndoCount);
        Assert.Equal(2, graph.Nodes.Count);

        for (int i = 0; i < 20; i++)
        {
            mainVm.ExecuteRedo();
        }

        Assert.Equal(0, mainVm.RedoCount);
        Assert.Equal(12, graph.Nodes.Count);

        // 2. Delete currently selected node & edge mid-edit (regression test for stale SelectedEdge)
        Assert.True(graph.SelectNode("101"));
        graph.EditablePassiveName = "Half-typed name";
        graph.EditPropertyKey = "orbit";
        graph.EditPropertyValue = "2";

        GraphEdgeViewModel edge = graph.Edges.First(e =>
            (e.SourceId == "100" && e.TargetId == "101") || (e.SourceId == "101" && e.TargetId == "100"));
        graph.SelectedEdge = edge;
        Assert.True(graph.CanDisconnectContextEdge);

        // Remove node 101 directly while SelectedEdge is active
        graph.RemoveNodeById("101");
        Assert.Null(graph.SelectedNode);
        Assert.Null(graph.SelectedEdge);
        Assert.False(graph.CanDisconnectContextEdge);

        // Subsequent mid-edit actions must fail gracefully without throwing
        graph.SavePassiveEffectCommand.Execute(null);
        graph.ApplyNodePropertyCommand.Execute(null);
        graph.DisconnectContextEdgeCommand.Execute(null);
        Assert.False(graph.DeleteSelection());
    }

    [Fact]
    public void JourneyH5b_InvalidNumericInputs_NaN_Infinity_Unicode_LongStrings_DoubleSave_CorruptFiles_DirtyTabs()
    {
        byte[] statsDat = BuildStatsDatBytes(["base_maximum_life"]);
        byte[] passivesDat = BuildPassiveSkillsDatBytes(
        [
            new PassiveSeed(100, "life_node", "Life Node", Stats: [(0, 10)]),
        ]);
        byte[] psgBytes = PassiveSkillGraphCodec.Instance.Write(new PassiveSkillGraphDocument(
            3, 0, [1, 6], [100u], [new PassiveSkillGraphGroup(0, 0, 0, 0, 0, [new PassiveSkillGraphNode(100u, 0, 0, [])])]));

        using var archive = new InMemoryArchive
        {
            [DataTableService.StatsDatPath] = statsDat,
            [DataTableService.PassiveSkillsDatPath] = passivesDat,
            ["metadata/passiveskillgraph.psg"] = psgBytes,
            ["metadata/draft.txt"] = Encoding.UTF8.GetBytes("hello\n"),
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        using var mainVm = new MainWindowViewModel(assets);

        // 1. Regression test: EditableCardStatItem rejects NaN/Infinity without corrupting value to int.MinValue
        int changeCount = 0;
        var cardStat = new EditableCardStatItem("base_maximum_life", "+# to Life", 42, () => changeCount++, _ => { });
        cardStat.NumericValue = double.NaN;
        cardStat.NumericValue = double.PositiveInfinity;
        cardStat.NumericValue = double.NegativeInfinity;
        Assert.Equal(42.0, cardStat.NumericValue);
        Assert.Equal("42", cardStat.ValueText);
        Assert.Equal(42, cardStat.ParsedIntValue);
        Assert.Equal(0, changeCount);

        cardStat.NumericValue = int.MaxValue;
        Assert.Equal(int.MaxValue, cardStat.ParsedIntValue);
        cardStat.NumericValue = -500;
        Assert.Equal(-500, cardStat.ParsedIntValue);

        // 2. Regression test: GraphViewModel ignores NaN/Infinity/negative zoom & coordinates
        mainVm.OpenPassiveTrees();
        GraphViewModel graph = mainVm.GraphEditor;
        double origZoom = graph.Zoom;
        double origPanX = graph.PanX;
        double origPanY = graph.PanY;
        GraphNodeViewModel node100 = graph.Nodes.Single(n => n.Id == "100");
        double origX = node100.X;
        double origY = node100.Y;

        graph.Zoom = double.NaN;
        graph.Zoom = double.PositiveInfinity;
        Assert.Equal(origZoom, graph.Zoom);

        graph.PanX = double.NaN;
        graph.PanY = double.NegativeInfinity;
        Assert.Equal(origPanX, graph.PanX);
        Assert.Equal(origPanY, graph.PanY);

        graph.PanBy(double.NaN, 10);
        graph.ZoomAt(double.NaN, 100, 1.5);
        graph.ZoomAt(100, 100, -2.0);
        graph.ZoomAt(100, 100, 0.0);
        Assert.Equal(origZoom, graph.Zoom);

        graph.DragNodeTo(node100, double.NaN, double.PositiveInfinity);
        Assert.Equal((origX, origY), (node100.X, node100.Y));
        Assert.Null(graph.AddNodeAt(double.NaN, 0));

        // 3. Messy strings: NUL char rejected, Unicode/emoji/very-long strings handled cleanly
        Assert.True(graph.SelectNode("100"));
        graph.EditablePassiveName = "Bad\0Name";
        graph.SavePassiveEffectCommand.Execute(null);
        Assert.Contains("NUL", graph.PassiveEffectStatusMessage, StringComparison.OrdinalIgnoreCase);

        string unicodeName = "🔥 生命力 — Ελληνικά";
        graph.EditablePassiveName = unicodeName;
        graph.NewStatIdInput = "base_maximum_life";
        graph.NewStatValueInput = "999999999999999999"; // overflow Int32
        graph.AddPassiveStatCommand.Execute(null);
        Assert.Contains("Invalid stat value", graph.PassiveEffectStatusMessage, StringComparison.OrdinalIgnoreCase);

        // Double-clicking Save is idempotent and safe
        graph.SavePassiveEffectCommand.Execute(null);
        graph.SavePassiveEffectCommand.Execute(null);
        graph.SaveToWorkspaceCommand.Execute(null);
        graph.SaveToWorkspaceCommand.Execute(null);
        Assert.Equal(unicodeName, assets.Data.GetPassiveSkillEffect(100u)!.Name);

        // Very long string in CommandPalette & SandboxRecipes invalid numeric inputs
        string longQuery = new('x', 5000);
        mainVm.CommandPalette.Open();
        mainVm.CommandPalette.Query = longQuery;
        Assert.True(mainVm.CommandPalette.HasNoResults);
        mainVm.CommandPalette.Query = "   ";
        Assert.NotEmpty(mainVm.CommandPalette.Results);
        mainVm.CommandPalette.Close();

        SandboxRecipesViewModel recipes = mainVm.SandboxRecipes;
        recipes.BuffPassiveGraphId = "-1";
        recipes.BuffPassiveCommand.Execute(null);
        Assert.Contains("valid PassiveSkillGraphId", recipes.StatusMessage, StringComparison.OrdinalIgnoreCase);

        recipes.BuffPassiveGraphId = "100";
        recipes.BuffMultiplier = "NaN";
        recipes.BuffPassiveCommand.Execute(null);
        Assert.Contains("valid multiplier", recipes.StatusMessage, StringComparison.OrdinalIgnoreCase);

        recipes.BuffMultiplier = "Infinity";
        recipes.BuffPassiveCommand.Execute(null);
        Assert.Contains("valid multiplier", recipes.StatusMessage, StringComparison.OrdinalIgnoreCase);

        // 4. Corrupt / truncated / missing files handled gracefully + Preflight detects & reverts
        ws.WriteAtomic("metadata/corrupt.psg", [0xDE, 0xAD, 0xBE]);
        ws.WriteAtomic("metadata/corrupt.env", Encoding.UTF8.GetBytes("{ invalid json"));
        ws.WriteAtomic("corrupt.db", Encoding.UTF8.GetBytes("not a sqlite file"));

        graph.LoadGraphByPath("metadata/corrupt.psg");
        Assert.Contains("Failed to load graph", graph.StatusMessage, StringComparison.OrdinalIgnoreCase);
        graph.LoadGraphByPath("metadata/does_not_exist.psg");
        Assert.Contains("Failed to load graph", graph.StatusMessage, StringComparison.OrdinalIgnoreCase);

        mainVm.StructuredInspector.LoadAssetByPath("metadata/corrupt.env");
        Assert.NotEmpty(mainVm.StructuredInspector.StatusMessage);

        mainVm.DataTableEditor.SelectedDatabase = "corrupt.db";
        Assert.Contains("error", mainVm.DataTableEditor.SqlResultText, StringComparison.OrdinalIgnoreCase);

        PreflightReport preflight = mainVm.RunWorkspacePreflight();
        Assert.False(preflight.Ok);
        Assert.True(mainVm.HasPreflightErrors);
        mainVm.RevertBrokenFilesCommand.Execute(null);
        Assert.False(ws.WorkspaceFileExists("metadata/corrupt.psg"));

        // 5. Closing / switching tabs with unsaved edits & protecting non-closable Explorer tab
        WorkspaceTabItem explorerTab = mainVm.OpenTabs[0];
        Assert.False(explorerTab.CanClose);
        mainVm.CloseTab(explorerTab);
        Assert.Contains(explorerTab, mainVm.OpenTabs);

        WorkspaceTabItem draftTab = mainVm.OpenAssetTab("metadata/draft.txt");
        mainVm.DocumentText = "unsaved draft edit";
        Assert.True(draftTab.IsDirty);
        mainVm.SelectTab(explorerTab);
        mainVm.SelectTab(draftTab);
        mainVm.CloseTab(draftTab);
        Assert.DoesNotContain(draftTab, mainVm.OpenTabs);
        Assert.Same(explorerTab, mainVm.ActiveTab);
    }

    // =========================================================================
    // Test Fixtures & Helpers
    // =========================================================================

    private sealed record PassiveSeed(
        ushort GraphId,
        string Id,
        string Name,
        bool IsKeystone = false,
        bool IsNotable = false,
        bool IsJewelSocket = false,
        bool IsMastery = false,
        bool IsAnointmentOnly = false,
        bool IsProxy = false,
        string? Icon = null,
        IReadOnlyList<(int StatRow, int Value)>? Stats = null);

    private sealed class DisposableSizeStub(int width, int height) : IDisposable
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
        public void Dispose() { }
    }

    private sealed class FakeClientProcessRunner : IClientProcessRunner
    {
        public HashSet<string> ExistingFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<int, string> RunningProcessPaths { get; } = [];
        public int StartCalls { get; private set; }
        public int NextPid { get; set; } = 7777;

        public bool FileExists(string path) => ExistingFiles.Contains(path);
        public string? TryGetProcessExecutablePath(int pid) => RunningProcessPaths.TryGetValue(pid, out string? p) ? p : null;
        public bool TryStopProcess(int pid, int gracefulTimeoutMs = 3000, int killTimeoutMs = 5000) => RunningProcessPaths.Remove(pid);

        public int StartProcess(string exePath, string? workingDirectory, string? arguments, IReadOnlyDictionary<string, string> environmentVariables)
        {
            StartCalls++;
            int pid = NextPid++;
            RunningProcessPaths[pid] = exePath;
            return pid;
        }
    }

    private sealed class FakeServerRestartRunner : IServerRestartRunner
    {
        public HashSet<string> ExistingFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int RunCalls { get; private set; }

        public bool FileExists(string path) => ExistingFiles.Contains(path);

        public Task<ServerRestartRunResult> RunRestartScriptAsync(string scriptPath, string? workingDirectory, CancellationToken ct = default)
        {
            RunCalls++;
            return Task.FromResult(new ServerRestartRunResult(0, "Server restarted cleanly."));
        }

        public Task<bool> IsLoopbackPortListeningAsync(int port, CancellationToken ct = default)
            => Task.FromResult(true);
    }

    private static int GetUnusedLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static byte[] BuildMinimalRgbaDds(int width, int height, byte r, byte g, byte b, byte a)
    {
        byte[] dds = new byte[128 + (width * height * 4)];
        dds[0] = (byte)'D'; dds[1] = (byte)'D'; dds[2] = (byte)'S'; dds[3] = (byte)' ';
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(4, 4), 124u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(8, 4), 0x1007u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(12, 4), (uint)height);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(16, 4), (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(20, 4), (uint)(width * 4));
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(28, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(76, 4), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(80, 4), 0x41u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(88, 4), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(92, 4), 0x000000FFu);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(96, 4), 0x0000FF00u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(100, 4), 0x00FF0000u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(104, 4), 0xFF000000u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(108, 4), 0x1000u);
        for (int i = 0; i < width * height; i++)
        {
            int o = 128 + (i * 4);
            dds[o] = r; dds[o + 1] = g; dds[o + 2] = b; dds[o + 3] = a;
        }

        return dds;
    }

    private static byte[] BuildStatsDatBytes(IReadOnlyList<string> statIds)
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["Stats"];
        Dat64ColumnSchema idCol = schema.Columns.Single(static c => c.Name == "Id");
        var patcher = CreateEmptyPatcher(schema);
        foreach (string statId in statIds)
        {
            byte[] row = patcher.CreateBlankRow(schema);
            patcher.SetStringFresh(row, idCol.Offset, statId);
            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] BuildPassiveSkillsDatBytes(IReadOnlyList<PassiveSeed> rows)
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["PassiveSkills"];
        Dat64ColumnSchema idCol = schema.Columns.Single(static c => c.Name == "Id");
        Dat64ColumnSchema nameCol = schema.Columns.Single(static c => c.Name == "Name");
        Dat64ColumnSchema gidCol = schema.Columns.Single(static c => c.Name == "PassiveSkillGraphId");
        Dat64ColumnSchema statsCol = schema.Columns.Single(static c => c.Name == "Stats");
        schema.TryResolveColumn("Icon_DDSFile", out Dat64ColumnSchema? iconCol);
        schema.TryResolveColumn("IsKeystone", out Dat64ColumnSchema? ksCol);
        schema.TryResolveColumn("IsNotable", out Dat64ColumnSchema? notCol);
        schema.TryResolveColumn("IsJewelSocket", out Dat64ColumnSchema? jwCol);
        schema.TryResolveColumn("IsJustIcon", out Dat64ColumnSchema? masteryCol);
        schema.TryResolveColumn("IsAnointmentOnly", out Dat64ColumnSchema? anointCol);
        schema.TryResolveColumn("IsProxyPassive", out Dat64ColumnSchema? proxyCol);
        Dat64ColumnSchema[] valCols =
        [
            schema.Columns.Single(static c => c.Name == "Stat1Value"),
            schema.Columns.Single(static c => c.Name == "Stat2Value"),
            schema.Columns.Single(static c => c.Name == "Stat3Value"),
            schema.Columns.Single(static c => c.Name == "Stat4Value"),
            schema.Columns.Single(static c => c.Name == "Stat5Value"),
        ];

        var patcher = CreateEmptyPatcher(schema);
        foreach (PassiveSeed item in rows)
        {
            byte[] row = patcher.CreateBlankRow(schema);
            patcher.SetStringFresh(row, idCol.Offset, item.Id);
            patcher.SetStringFresh(row, nameCol.Offset, item.Name);
            Dat64TablePatcher.WriteUInt16(row, gidCol.Offset, item.GraphId);
            if (iconCol is not null && !string.IsNullOrEmpty(item.Icon))
            {
                patcher.SetStringFresh(row, iconCol.Offset, item.Icon);
            }

            if (ksCol is not null) row[ksCol.Offset] = item.IsKeystone ? (byte)1 : (byte)0;
            if (notCol is not null) row[notCol.Offset] = item.IsNotable ? (byte)1 : (byte)0;
            if (jwCol is not null) row[jwCol.Offset] = item.IsJewelSocket ? (byte)1 : (byte)0;
            if (masteryCol is not null) row[masteryCol.Offset] = item.IsMastery ? (byte)1 : (byte)0;
            if (anointCol is not null) row[anointCol.Offset] = item.IsAnointmentOnly ? (byte)1 : (byte)0;
            if (proxyCol is not null) row[proxyCol.Offset] = item.IsProxy ? (byte)1 : (byte)0;

            if (item.Stats is { Count: > 0 })
            {
                patcher.SetForeignRowArray(row, statsCol.Offset, item.Stats.Select(static s => (ulong)s.StatRow).ToArray());
                for (int i = 0; i < item.Stats.Count && i < valCols.Length; i++)
                {
                    Dat64TablePatcher.WriteInt32(row, valCols[i].Offset, item.Stats[i].Value);
                }
            }

            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] BuildBaseItemTypesDat(IReadOnlyList<(string Id, string Name, int DropLevel)> items)
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["BaseItemTypes"];
        schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol);
        schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol);
        schema.TryResolveColumn("DropLevel", out Dat64ColumnSchema? dropCol);
        var patcher = CreateEmptyPatcher(schema);
        foreach ((string id, string name, int dropLevel) in items)
        {
            byte[] row = patcher.CreateBlankRow(schema);
            patcher.SetStringFresh(row, idCol!.Offset, id);
            patcher.SetStringFresh(row, nameCol!.Offset, name);
            Dat64TablePatcher.WriteInt32(row, dropCol!.Offset, dropLevel);
            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] BuildModsDat(IReadOnlyList<(string Id, string Name, int Level)> mods)
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["Mods"];
        schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol);
        schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol);
        schema.TryResolveColumn("Level", out Dat64ColumnSchema? lvlCol);
        var patcher = CreateEmptyPatcher(schema);
        foreach ((string id, string name, int level) in mods)
        {
            byte[] row = patcher.CreateBlankRow(schema);
            patcher.SetStringFresh(row, idCol!.Offset, id);
            patcher.SetStringFresh(row, nameCol!.Offset, name);
            Dat64TablePatcher.WriteInt32(row, lvlCol!.Offset, level);
            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] BuildWordsDat(IReadOnlyList<string> words)
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["Words"];
        schema.TryResolveColumn("Text2", out Dat64ColumnSchema? text2Col);
        schema.TryResolveColumn("Text", out Dat64ColumnSchema? textCol);
        Dat64ColumnSchema col = text2Col ?? textCol!;
        var patcher = CreateEmptyPatcher(schema);
        foreach (string w in words)
        {
            byte[] row = patcher.CreateBlankRow(schema);
            patcher.SetStringFresh(row, col.Offset, w);
            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] BuildMonsterVarietiesDat(IReadOnlyList<(string Id, string Name)> monsters)
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["MonsterVarieties"];
        schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol);
        schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol);
        var patcher = CreateEmptyPatcher(schema);
        foreach ((string id, string name) in monsters)
        {
            byte[] row = patcher.CreateBlankRow(schema);
            patcher.SetStringFresh(row, idCol!.Offset, id);
            patcher.SetStringFresh(row, nameCol!.Offset, name);
            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    private static Dat64TablePatcher CreateEmptyPatcher(Dat64TableSchema schema)
    {
        byte[] sentinel = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(sentinel, Dat64Table.Sentinel);
        var emptyTable = new Dat64Table(0, schema.RowStride, [], sentinel, utf32Strings: false);
        return new Dat64TablePatcher(emptyTable);
    }

    private static void CreateSampleWorldDb(string dbPath)
    {
        var csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE "npcs" (
                "id" INTEGER PRIMARY KEY,
                "name" TEXT NOT NULL,
                "title" TEXT NOT NULL
            );
            INSERT INTO "npcs" VALUES (1, 'Tarkleigh', 'Armoursmith'), (2, 'Nessa', 'Merchant');
            """;
        cmd.ExecuteNonQuery();
    }

    private static void CreateRealSchemaClientDb(
        string dbPath,
        IReadOnlyList<(int Row, string Id)> stats,
        IReadOnlyList<(int Row, int GraphId, string Id, string Name, string StatsJson, int S1, int S2, int S3, int S4, int S5)> passives,
        IReadOnlyList<(int Id, string AdjacentJson)> normalNodes)
    {
        var csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE "Stats" ("_row" INTEGER PRIMARY KEY, "Id" TEXT);
            CREATE TABLE "PassiveSkills" (
                "_row" INTEGER PRIMARY KEY, "Id" TEXT, "Stats" JSON,
                "Stat1Value" INTEGER, "Stat2Value" INTEGER, "Stat3Value" INTEGER, "Stat4Value" INTEGER, "Stat5Value" INTEGER,
                "PassiveSkillGraphId" INTEGER, "Name" TEXT, "Characters" JSON,
                "IsKeystone" BOOLEAN, "IsNotable" BOOLEAN, "IsJustIcon" BOOLEAN, "IsJewelSocket" BOOLEAN,
                "AscendancyKey" INTEGER, "IsAscendancyStartingNode" BOOLEAN, "SkillPointsGranted" INTEGER,
                "IsMultipleChoice" BOOLEAN, "IsMultipleChoiceOption" BOOLEAN, "IsAnointmentOnly" BOOLEAN,
                "__col26" INTEGER, "IsExpansion" BOOLEAN, "IsProxyPassive" BOOLEAN,
                "MasteryGroup" INTEGER, "HasHardmodeAlternate" BOOLEAN, "DescendancyKey" INTEGER
            );
            CREATE TABLE "passive_graphs" ("_row" INTEGER PRIMARY KEY, "graph" TEXT, "source" TEXT, "sha256" TEXT, "roots" JSON, "orbits" JSON);
            INSERT INTO "passive_graphs" VALUES
                (0, 'normal', 'metadata/passiveskillgraph.psg', 'STOCK_SHA', '[50459]', '[1,6,16,16,40,72,72]');
            CREATE TABLE "passive_graph_nodes" ("_row" INTEGER PRIMARY KEY, "graph" INTEGER, "ord" INTEGER, "id" INTEGER, "adjacent" JSON);
            CREATE TABLE "passive_graph_groups" ("_row" INTEGER PRIMARY KEY, "graph" INTEGER, "ord" INTEGER, "x" REAL, "y" REAL);
            INSERT INTO "passive_graph_groups" VALUES (0, 0, 0, 0.0, 0.0);
            CREATE TABLE "passive_graph_group_nodes" ("_row" INTEGER PRIMARY KEY, "grp" INTEGER, "ord" INTEGER, "id" INTEGER, "orbit" INTEGER, "orbitIndex" INTEGER);
            """;
        cmd.ExecuteNonQuery();

        foreach ((int row, string id) in stats)
        {
            using SqliteCommand ins = conn.CreateCommand();
            ins.CommandText = "INSERT INTO \"Stats\" VALUES ($r, $id);";
            ins.Parameters.AddWithValue("$r", row);
            ins.Parameters.AddWithValue("$id", id);
            ins.ExecuteNonQuery();
        }

        foreach (var p in passives)
        {
            using SqliteCommand ins = conn.CreateCommand();
            ins.CommandText = """
                INSERT INTO "PassiveSkills"
                    ("_row", "Id", "Stats", "Stat1Value", "Stat2Value", "Stat3Value", "Stat4Value", "Stat5Value",
                     "PassiveSkillGraphId", "Name", "Characters", "IsKeystone", "IsNotable", "IsJustIcon", "IsJewelSocket",
                     "AscendancyKey", "IsAscendancyStartingNode", "SkillPointsGranted", "IsMultipleChoice", "IsMultipleChoiceOption",
                     "IsAnointmentOnly", "__col26", "IsExpansion", "IsProxyPassive", "MasteryGroup", "HasHardmodeAlternate", "DescendancyKey")
                VALUES
                    ($r, $id, $st, $s1, $s2, $s3, $s4, $s5, $gid, $nm, '[]', 0, 0, 0, 0, NULL, 0, 0, 0, 0, 0, 0, 0, 0, NULL, 0, NULL);
                """;
            ins.Parameters.AddWithValue("$r", p.Row);
            ins.Parameters.AddWithValue("$id", p.Id);
            ins.Parameters.AddWithValue("$st", p.StatsJson);
            ins.Parameters.AddWithValue("$s1", p.S1);
            ins.Parameters.AddWithValue("$s2", p.S2);
            ins.Parameters.AddWithValue("$s3", p.S3);
            ins.Parameters.AddWithValue("$s4", p.S4);
            ins.Parameters.AddWithValue("$s5", p.S5);
            ins.Parameters.AddWithValue("$gid", p.GraphId);
            ins.Parameters.AddWithValue("$nm", p.Name);
            ins.ExecuteNonQuery();
        }

        for (int i = 0; i < normalNodes.Count; i++)
        {
            using SqliteCommand ins = conn.CreateCommand();
            ins.CommandText = "INSERT INTO \"passive_graph_nodes\" VALUES ($r, 0, $ord, $id, $adj);";
            ins.Parameters.AddWithValue("$r", i);
            ins.Parameters.AddWithValue("$ord", i);
            ins.Parameters.AddWithValue("$id", normalNodes[i].Id);
            ins.Parameters.AddWithValue("$adj", normalNodes[i].AdjacentJson);
            ins.ExecuteNonQuery();

            using SqliteCommand insGrp = conn.CreateCommand();
            insGrp.CommandText = "INSERT INTO \"passive_graph_group_nodes\" VALUES ($r, 0, $ord, $id, 0, 0);";
            insGrp.Parameters.AddWithValue("$r", i);
            insGrp.Parameters.AddWithValue("$ord", i);
            insGrp.Parameters.AddWithValue("$id", normalNodes[i].Id);
            insGrp.ExecuteNonQuery();
        }
    }

    private static (string Name, string Stats, int S1, int S2, int S3) ReadPassiveRow(string dbPath, int graphId)
    {
        var csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT \"Name\", \"Stats\", \"Stat1Value\", \"Stat2Value\", \"Stat3Value\" FROM \"PassiveSkills\" WHERE \"PassiveSkillGraphId\" = $g;";
        cmd.Parameters.AddWithValue("$g", graphId);
        using SqliteDataReader r = cmd.ExecuteReader();
        Assert.True(r.Read());
        return (r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4));
    }

    private static Dictionary<int, int[]> ReadGraphNodes(string dbPath, int graphIndex)
    {
        var csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        var map = new Dictionary<int, int[]>();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT \"id\", \"adjacent\" FROM \"passive_graph_nodes\" WHERE \"graph\" = $g ORDER BY \"_row\";";
        cmd.Parameters.AddWithValue("$g", graphIndex);
        using SqliteDataReader r = cmd.ExecuteReader();
        while (r.Read())
        {
            map[r.GetInt32(0)] = JsonSerializer.Deserialize<int[]>(r.GetString(1)) ?? [];
        }

        return map;
    }

    private sealed class InMemoryArchive : IGameArchiveReader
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
            => TryReadFile(virtualPath, out byte[] data)
                ? data
                : throw new FileNotFoundException($"File not found: '{virtualPath}'.");

        public IReadOnlyList<string> ListPaths(string? prefix = null)
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                return _files.Keys.ToList();
            }

            string norm = prefix.Replace('\\', '/').TrimStart('/');
            return _files.Keys.Where(k => k.StartsWith(norm, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        public void Dispose() { }
    }
}
