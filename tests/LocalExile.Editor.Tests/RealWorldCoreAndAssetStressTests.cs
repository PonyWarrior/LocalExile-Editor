using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Client.AssetPipeline.Objects;
using LocalExile.Client.AssetPipeline.Terrain;
using LocalExile.Client.AssetPipeline.UI;
using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Diff;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Tools;
using LocalExile.Editor.Core.Transactions;
using LocalExile.Editor.Core.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalExile.Editor.Tests;

/// <summary>
/// Comprehensive real-world stress, codec round-trip, concurrency, crash/corruption recovery,
/// and 3.29.3d PoE asset verification suite covering all 25 services in <c>LocalExile.Editor.Core</c>.
/// </summary>
public sealed class RealWorldCoreAndAssetStressTests : IDisposable
{
    private const string RealGameFilesZipPath = @"H:\AI\Work\work-area-16\server\data\game-files.zip";
    private const string RealServerClientDbPath = @"H:\AI\Work\work-area-16\server\data\client.db";

    private readonly string _rootDir;
    private readonly string _workspaceDir;
    private readonly string _outputDir;

    public RealWorldCoreAndAssetStressTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "le-editor-core-stress-" + Guid.NewGuid().ToString("N"));
        _workspaceDir = Path.Combine(_rootDir, "workspace");
        _outputDir = Path.Combine(_rootDir, "output");
        Directory.CreateDirectory(_workspaceDir);
        Directory.CreateDirectory(_outputDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_rootDir))
        {
            try
            {
                // Clear any ReadOnly attributes left by read-only file tests before deleting.
                foreach (string file in Directory.EnumerateFiles(_rootDir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        FileAttributes attrs = File.GetAttributes(file);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                        {
                            File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                        }
                    }
                    catch
                    {
                        // best-effort
                    }
                }

                Directory.Delete(_rootDir, recursive: true);
            }
            catch
            {
                // best-effort cleanup
            }
        }
    }

    // =========================================================================
    // 1. Real 3.29.3d PoE Asset Round-Trip Verification (graceful when absent)
    // =========================================================================

    [Fact]
    public void Real329GameFiles_Psg_Datc64_Ot_Ao_Terrain_LoadEditSaveReloadRoundTrip()
    {
        if (!File.Exists(RealGameFilesZipPath))
        {
            // Gracefully pass on CI machines without external PoE 3.29.3d game-files.zip.
            return;
        }

        string[] targetEntries =
        [
            "metadata/passiveskillgraph.psg",
            "metadata/alternateskillgraphs/customascendancypassiveskillgraph.psg",
            "data/labyrinths.datc64",
            "data/betrayaljobs.datc64",
            "data/hideouts.datc64",
            "data/worldareas.datc64",
            "metadata/utility/emptygameobject.ot",
            "metadata/monsters/leaguehellscape/hellscapeelitebase.ot",
            "metadata/utility/emptyanimatedobject.ao",
            "metadata/terrain/doodads/jungle/chimeralplant_single/exoticplants04.ao",
            "metadata/terrain/endgame/mapacidcaverns/graphs/acid_caverns_01.dgr",
            "metadata/terrain/endgame/mapacidlakes/graphs/acidlakes_1.tgr",
            "metadata/shrines/forest_01.arm",
            "metadata/terrain/ruinedcity/sceptre/master.tsi",
            "metadata/terrain/blank.tdt",
        ];

        var extracted = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        using (ZipArchive zip = ZipFile.OpenRead(RealGameFilesZipPath))
        {
            foreach (string path in targetEntries)
            {
                ZipArchiveEntry? entry = zip.GetEntry(path);
                if (entry is null)
                {
                    continue;
                }

                using Stream s = entry.Open();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                extracted[path] = ms.ToArray();
            }
        }

        Assert.True(extracted.Count >= 10, $"Expected real 3.29.3d entries in {RealGameFilesZipPath}, found {extracted.Count}.");

        using var archive = new InMemoryArchive();
        foreach (KeyValuePair<string, byte[]> kv in extracted)
        {
            archive[kv.Key] = kv.Value;
        }

        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);

        // 1a. Verify CodecRoundTripGate passes cleanly on EVERY real 3.29.3d extracted asset.
        foreach (KeyValuePair<string, byte[]> kv in extracted)
        {
            IReadOnlyList<EditorDiagnostic> rtErrors = CodecRoundTripGate.Verify(kv.Key, kv.Value);
            Assert.True(
                rtErrors.Count == 0,
                $"CodecRoundTripGate failed on real 3.29.3d asset '{kv.Key}': {string.Join("; ", rtErrors.Select(e => e.Message))}");
        }

        // 1b. Real .psg (78KB PassiveSkillGraph.psg): Inspect -> Edit (add_group + move_group) -> Save -> Reload
        if (extracted.ContainsKey("metadata/passiveskillgraph.psg"))
        {
            PsgInspectResult beforePsg = assets.Psg.Inspect("metadata/passiveskillgraph.psg", limit: 10);
            Assert.True(beforePsg.TotalGroups > 100);
            Assert.True(beforePsg.TotalNodes > 1000);

            GraphAssetPreviewSummary? preview = AssetPreviewMetadataService.TryBuildGraphPreviewSummary(ws, "metadata/passiveskillgraph.psg");
            Assert.NotNull(preview);
            Assert.Equal(beforePsg.TotalNodes, preview!.NodeCount);

            AssetOperationResult<PsgInspectResult> addGrp = assets.Psg.Edit(
                "metadata/passiveskillgraph.psg",
                new PsgEditRequest("add_group", X: 1234.5f, Y: -678.25f));
            Assert.True(addGrp.Ok, addGrp.ErrorMessage);
            Assert.Equal(beforePsg.TotalGroups + 1, addGrp.Data!.TotalGroups);

            // Reload from disk and verify exact round-trip preservation of all groups/nodes + new group.
            PsgInspectResult reloadedPsg = assets.Psg.Inspect("metadata/passiveskillgraph.psg", groupIndex: beforePsg.TotalGroups);
            Assert.Equal("workspace", reloadedPsg.Source);
            Assert.Equal(beforePsg.TotalNodes, reloadedPsg.TotalNodes);
            Assert.Single(reloadedPsg.Groups);
            Assert.Equal(1234.5f, reloadedPsg.Groups[0].X);
            Assert.Equal(-678.25f, reloadedPsg.Groups[0].Y);

            // GraphService inspect on real .psg
            GraphDocumentResult graphView = assets.Graph.Inspect("metadata/passiveskillgraph.psg");
            Assert.Equal("psg", graphView.Format);
            Assert.Equal(beforePsg.TotalNodes, graphView.Nodes.Count);
        }

        // 1c. Real .datc64 tables: Inspect -> EditDatCell -> Save -> Reload
        foreach (string datPath in new[] { "data/labyrinths.datc64", "data/betrayaljobs.datc64", "data/hideouts.datc64", "data/worldareas.datc64" })
        {
            if (!extracted.ContainsKey(datPath))
            {
                continue;
            }

            DatInspectResult inspected = assets.Data.InspectDat(datPath, limit: 5);
            Assert.True(inspected.RowCount > 0, $"Expected rows in real '{datPath}'.");

            if (inspected.SchemaMatched)
            {
                DatColumnInfo? strCol = inspected.Columns.FirstOrDefault(
                    c => !c.IsArray && c.Type == "String" && !c.IsUnique && !c.Name.Equals("Id", StringComparison.OrdinalIgnoreCase))
                    ?? inspected.Columns.FirstOrDefault(c => !c.IsArray && c.Type == "String");
                if (strCol is not null)
                {
                    AssetOperationResult<DatCellEditResult> editRes = assets.Data.EditDatCell(
                        datPath,
                        rowIndex: 0,
                        columnName: strCol.Name,
                        rawValue: "StressTest_329_Edited",
                        force: strCol.IsUnique || strCol.Name.Equals("Id", StringComparison.OrdinalIgnoreCase));
                    Assert.True(editRes.Ok, $"EditDatCell failed on '{datPath}.{strCol.Name}': {editRes.ErrorMessage}");

                    DatInspectResult reloaded = assets.Data.InspectDat(datPath, offset: 0, limit: 1);
                    Assert.Equal("workspace", reloaded.Source);
                    Assert.Equal(inspected.RowCount, reloaded.RowCount);
                    Assert.Equal("StressTest_329_Edited", reloaded.Rows[0][strCol.Name]?.ToString());
                }
            }
        }

        // 1d. Real .ot & .ao: Inspect -> Edit -> Save -> Reload
        foreach (string objPath in new[] { "metadata/utility/emptygameobject.ot", "metadata/utility/emptyanimatedobject.ao" })
        {
            if (!extracted.ContainsKey(objPath))
            {
                continue;
            }

            ObjInspectResult before = assets.Obj.Inspect(objPath);
            AssetOperationResult<ObjInspectResult> edited = assets.Obj.Edit(
                objPath,
                new ObjEditRequest("set_key", Section: "StressSection", Key: "test_flag", Value: "true"));
            Assert.True(edited.Ok, edited.ErrorMessage);

            ObjInspectResult reloaded = assets.Obj.Inspect(objPath);
            Assert.Equal("workspace", reloaded.Source);
            Assert.Contains(reloaded.Entries, e => e.Kind == "section" && e.Name == "StressSection");
        }

        // 1e. Real .dgr / .tgr / .arm / .tsi / .tdt: Inspect -> Edit -> Save -> Reload
        if (extracted.ContainsKey("metadata/terrain/endgame/mapacidcaverns/graphs/acid_caverns_01.dgr"))
        {
            TerrainInspectResult dgr = assets.Terrain.Inspect("metadata/terrain/endgame/mapacidcaverns/graphs/acid_caverns_01.dgr");
            Assert.Equal("dgr", dgr.Format);
            AssetOperationResult<TerrainInspectResult> dgrEdit = assets.Terrain.Edit(
                "metadata/terrain/endgame/mapacidcaverns/graphs/acid_caverns_01.dgr",
                new TerrainEditRequest("set_node_tag", NodeIndex: 0, Tag: "stress_room"));
            Assert.True(dgrEdit.Ok, dgrEdit.ErrorMessage);

            GraphDocumentResult dgrGraph = assets.Graph.Inspect("metadata/terrain/endgame/mapacidcaverns/graphs/acid_caverns_01.dgr");
            Assert.Equal("dgr", dgrGraph.Format);
            Assert.True(dgrGraph.Nodes.Count > 0);
        }

        if (extracted.ContainsKey("metadata/terrain/endgame/mapacidlakes/graphs/acidlakes_1.tgr"))
        {
            TerrainInspectResult tgr = assets.Terrain.Inspect("metadata/terrain/endgame/mapacidlakes/graphs/acidlakes_1.tgr");
            Assert.Equal("tgr", tgr.Format);
            AssetOperationResult<TerrainInspectResult> tgrEdit = assets.Terrain.Edit(
                "metadata/terrain/endgame/mapacidlakes/graphs/acidlakes_1.tgr",
                new TerrainEditRequest("move_node", NodeIndex: 0, X: 42, Y: 24));
            Assert.True(tgrEdit.Ok, tgrEdit.ErrorMessage);
        }

        if (extracted.ContainsKey("metadata/shrines/forest_01.arm"))
        {
            TerrainInspectResult arm = assets.Terrain.Inspect("metadata/shrines/forest_01.arm");
            Assert.Equal("arm", arm.Format);
            AssetOperationResult<TerrainInspectResult> armEdit = assets.Terrain.Edit(
                "metadata/shrines/forest_01.arm",
                new TerrainEditRequest("add_dictionary_entry", StringValue: "stress_tile_entry"));
            Assert.True(armEdit.Ok, armEdit.ErrorMessage);
        }

        if (extracted.ContainsKey("metadata/terrain/ruinedcity/sceptre/master.tsi"))
        {
            TerrainInspectResult tsi = assets.Terrain.Inspect("metadata/terrain/ruinedcity/sceptre/master.tsi");
            Assert.Equal("tsi", tsi.Format);
            AssetOperationResult<TerrainInspectResult> tsiEdit = assets.Terrain.Edit(
                "metadata/terrain/ruinedcity/sceptre/master.tsi",
                new TerrainEditRequest("set_entry", Key: "StressKey", StringValue: "\"stress_val\""));
            Assert.True(tsiEdit.Ok, tsiEdit.ErrorMessage);
        }

        if (extracted.ContainsKey("metadata/terrain/blank.tdt"))
        {
            // .tdt is a binary tile-data format; verify lossless binary read + write round-trip via AssetService.
            AssetReadResult tdtRead = assets.ReadAsset("metadata/terrain/blank.tdt");
            Assert.True(tdtRead.IsBinary);
            Assert.True(tdtRead.SizeBytes > 0);
            ws.WriteAtomic("metadata/terrain/blank.tdt", extracted["metadata/terrain/blank.tdt"]);
            Assert.Equal(extracted["metadata/terrain/blank.tdt"], ws.ReadBytes("metadata/terrain/blank.tdt", out _));
        }

        // 1f. Full preflight across all edited real 3.29.3d assets must pass with 0 errors.
        PreflightReport preflight = assets.Preflight.ValidateWorkspace();
        Assert.True(preflight.Ok, string.Join("; ", preflight.Errors.Select(e => $"{e.VirtualPath}: {e.Message}")));
    }

    [Fact]
    public void SyntheticStructuredAssets_AllCodecsAndServices_RoundTripAndValidation()
    {
        using var archive = CreateSyntheticStockArchive();
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);

        // 1. UiService: set_const, add_control, set_property, remove_property, remove_control
        UiInspectResult uiBefore = assets.Ui.Inspect("metadata/ui/hud.ui");
        Assert.NotEmpty(uiBefore.Items);
        Assert.True(assets.Ui.Edit("metadata/ui/hud.ui", new UiEditRequest("set_const", ConstName: "HUD_SCALE", Value: "1.25")).Ok);
        Assert.True(assets.Ui.Edit("metadata/ui/hud.ui", new UiEditRequest("add_control", ControlType: "Button", ControlId: "stress_btn", ParentControlId: "root_panel")).Ok);
        Assert.True(assets.Ui.Edit("metadata/ui/hud.ui", new UiEditRequest("set_property", ControlId: "stress_btn", Key: "width", Value: "120")).Ok);
        Assert.True(assets.Ui.Edit("metadata/ui/hud.ui", new UiEditRequest("remove_property", ControlId: "stress_btn", Key: "width")).Ok);
        Assert.True(assets.Ui.Edit("metadata/ui/hud.ui", new UiEditRequest("remove_control", ControlId: "stress_btn")).Ok);

        // 2. ShaderEnvService & ShaderAndModValidator: .mat, .fxgraph, .ffx, .env, mod.json
        MaterialInspectResult matBefore = assets.ShaderEnv.InspectMaterial("art/materials/hero.mat");
        Assert.True(matBefore.IsJson);
        Assert.Contains("shaders/hero.fxgraph", matBefore.ReferencedFxGraphs);
        Assert.Contains("art/textures/hero.dds", matBefore.ReferencedTextures);

        AssetOperationResult<MaterialInspectResult> matEdit = assets.ShaderEnv.EditMaterial(
            "art/materials/hero.mat",
            action: "set_graph",
            stringValue: "shaders/hero_v2.fxgraph");
        Assert.True(matEdit.Ok, matEdit.ErrorMessage);
        Assert.Equal("shaders/hero_v2.fxgraph", assets.ShaderEnv.InspectMaterial("art/materials/hero.mat").DefaultGraphInstance);

        FxGraphInspectResult fxBefore = assets.ShaderEnv.InspectFxGraph("shaders/hero.fxgraph");
        Assert.True(fxBefore.NodeCount >= 2);
        Assert.True(assets.ShaderEnv.ValidateFxGraph("shaders/hero.fxgraph").Valid);

        EnvInspectResult envBefore = assets.ShaderEnv.InspectEnv("metadata/environmentsettings/default.env");
        Assert.NotEmpty(envBefore.TopLevelKeys);
        Assert.True(assets.ShaderEnv.PatchEnv("metadata/environmentsettings/default.env", "lighting.exposure", stringValue: "1.5").Ok);
        Assert.True(assets.ShaderEnv.PatchEnv("metadata/environmentsettings/default.env", "lighting.exposure", remove: true).Ok);

        Assert.Empty(ShaderAndModValidator.ValidateFfx(Encoding.UTF8.GetBytes("FRAGMENT TestFrag\n{{\n  return float4(1,1,1,1);\n}}\n"), "shaders/test.ffx"));
        Assert.Contains(
            ShaderAndModValidator.ValidateJsonModAsset(Encoding.UTF8.GetBytes("{\"version\":\"1.0.0\"}"), "mod.json"),
            d => d.Code == "MOD003" && d.Severity == "error");

        // 3. GraphService on .fxgraph and .mat
        GraphDocumentResult matGraph = assets.Graph.Inspect("art/materials/hero.mat");
        Assert.Equal("mat", matGraph.Format);
        Assert.True(matGraph.Nodes.Count >= 2);
        GraphDocumentResult fxGraph = assets.Graph.Inspect("shaders/hero.fxgraph");
        Assert.Equal("fxgraph", fxGraph.Format);
        Assert.Equal(fxBefore.NodeCount, fxGraph.Nodes.Count);

        // 4. AssetService unified ReadAsset / ValidateAsset / DiffAsset / PatchAsset / Undo / Redo on .pet and .geal
        AssetReadResult petRead = assets.ReadAsset("metadata/particles/fireball.pet");
        Assert.False(petRead.IsBinary);
        Assert.True(assets.PatchAsset("metadata/particles/fireball.pet", new AssetPatchRequest(Find: "rate = 10", Replace: "rate = 25")).Ok);
        Assert.Contains("rate = 25", assets.ReadAsset("metadata/particles/fireball.pet").Text);
        Assert.True(assets.DiffAsset("metadata/particles/fireball.pet").Changes.Count > 0);
        Assert.True(assets.Undo().Ok);
        Assert.Contains("rate = 10", assets.ReadAsset("metadata/particles/fireball.pet").Text);
        Assert.True(assets.Redo().Ok);
        Assert.Contains("rate = 25", assets.ReadAsset("metadata/particles/fireball.pet").Text);

        GealValidateResult gealVal = assets.Obj.ValidateGeal(scriptSource: "local x = 1;\nplay_effect(\"fire\", x);\n");
        Assert.True(gealVal.Valid);
        Assert.Equal(1, gealVal.ScriptCount);

        // 5. AssetPreviewMetadataService: DDS (DXT5 + DX10), PNG, line numbers
        byte[] ddsDx10 = BuildDdsHeaderBytes(width: 512, height: 256, mips: 4, dxgiFormat: 98, arraySize: 2);
        DdsHeaderInfo ddsInfo = AssetPreviewMetadataService.ParseDdsHeader(ddsDx10);
        Assert.True(ddsInfo.IsValid);
        Assert.Equal(512u, ddsInfo.Width);
        Assert.Equal(256u, ddsInfo.Height);
        Assert.Equal(98u, ddsInfo.DxgiFormat);
        Assert.Contains("BC7_UNORM", ddsInfo.FormatName);
        Assert.Contains("Array: 2", AssetPreviewMetadataService.FormatDdsSummary(ddsInfo, "workspace"));

        byte[] pngHeader = BuildPngHeaderBytes(width: 128, height: 64, bitDepth: 8, colorType: 6);
        PngHeaderInfo pngInfo = AssetPreviewMetadataService.ParsePngHeader(pngHeader);
        Assert.True(pngInfo.IsValid);
        Assert.Equal(128u, pngInfo.Width);
        Assert.Equal(64u, pngInfo.Height);
        Assert.Contains("RGBA", pngInfo.FormatName);
        Assert.Equal("  1 | alpha\n  2 | beta", AssetPreviewMetadataService.FormatWithLineNumbers("alpha\r\nbeta"));

        // 6. ReloadImpactClassifier
        WorkspaceReloadImpactSummary impact = ReloadImpactClassifier.Summarize([
            "art/textures/hero.dds",
            "metadata/passiveskillgraph.psg",
            "data/passiveskills.datc64",
            "data/client.db",
            "shaders/include/common.hlsl",
        ]);
        Assert.Equal(5, impact.TotalFiles);
        Assert.Equal(1, impact.HotReloadableCount);
        Assert.Equal(3, impact.ClientRestartCount);
        Assert.Equal(3, impact.ServerRestartCount);
        Assert.Equal("Client + Server Restart", impact.SummaryBadgeText);

        // 7. SandboxRecipeService: CreateCustomKeystone, BuffPassiveSkill, SwapLoadingScreen
        SandboxRecipeResult ksRes = assets.Recipes.CreateCustomKeystone(new CustomKeystoneRequest(
            Name: "Aegis of Stress",
            StatId: "base_maximum_life",
            StatValue: 250,
            ConnectToNodeId: 10u));
        Assert.True(ksRes.Ok, ksRes.ErrorMessage);
        Assert.NotNull(ksRes.AllocatedPassiveSkillGraphId);

        SandboxRecipeResult buffRes = assets.Recipes.BuffPassiveSkill(new BuffPassiveSkillRequest(
            PassiveSkillGraphId: ksRes.AllocatedPassiveSkillGraphId!.Value,
            Multiplier: 2.0,
            FlatBonus: 50,
            ExtraStatId: "fire_damage_+%",
            ExtraStatValue: 40));
        Assert.True(buffRes.Ok, buffRes.ErrorMessage);

        PassiveSkillEffectInfo? buffed = assets.Data.GetPassiveSkillEffect(ksRes.AllocatedPassiveSkillGraphId.Value);
        Assert.NotNull(buffed);
        Assert.Equal(2, buffed!.Stats.Count);
        Assert.Equal(550, buffed.Stats[0].Value);
        Assert.Equal(40, buffed.Stats[1].Value);

        SandboxRecipeResult loadScreenRes = assets.Recipes.SwapLoadingScreen(new SwapLoadingScreenRequest(
            ImageBytes: ddsDx10,
            ModName: "Stress Loading Screen"));
        Assert.True(loadScreenRes.Ok, loadScreenRes.ErrorMessage);

        // 8. Final preflight check on all synthetic mutations
        PreflightReport preflight = assets.Preflight.ValidateWorkspace();
        Assert.True(preflight.Ok, string.Join("; ", preflight.Errors.Select(e => $"{e.VirtualPath}: {e.Message}")));
    }

    [Fact]
    public void ObjFileService_InheritanceChain_DetectsCyclesAndMissingParents()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);

        ws.WriteAtomic("metadata/obj/a.ot", Encoding.UTF8.GetBytes("version 2\nextends \"metadata/obj/b\"\nextends \"metadata/obj/missing_parent\"\nBase\n{\n\talpha = 1\n}\n"));
        ws.WriteAtomic("metadata/obj/b.ot", Encoding.UTF8.GetBytes("version 2\nextends \"metadata/obj/a\"\nBase\n{\n\tbeta = 2\n}\n"));

        ObjInheritanceChainResult chain = assets.Obj.ResolveInheritanceChain("metadata/obj/a.ot");
        Assert.True(chain.CycleDetected);
        Assert.Contains("metadata/obj/missing_parent.ot", chain.MissingParents, StringComparer.OrdinalIgnoreCase);
        Assert.True(chain.Chain.Count >= 3);
    }

    [Fact]
    public void StatDescriptionService_MultiStatHandlersSearchAndFallback()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        var svc = new StatDescriptionService(ws);
        svc.LoadFromText("""
            description
            	1 base_maximum_life
            	1
            		# "{0:+d} to maximum Life"

            description
            	1 fire_damage_+%
            	2
            		1|# "{0}% increased Fire Damage"
            		#|0 "{0}% reduced Fire Damage" negate 1

            description
            	2 attack_minimum_added_fire_damage attack_maximum_added_fire_damage
            	1
            		# # "Adds {0} to {1} Fire Damage to Attacks"

            description
            	1 base_life_regeneration_rate_per_minute
            	1
            		1|# "Regenerate {0} Life per second" per_minute_to_per_second 1

            description
            	1 skill_effect_duration_ms
            	1
            		1|# "Base duration is {0} seconds" milliseconds_to_seconds 1
            """);

        Assert.Equal("+120 to maximum Life", svc.FormatStat("base_maximum_life", 120));
        Assert.Equal("25% reduced Fire Damage", svc.FormatStat("fire_damage_+%", -25));
        Assert.Equal("Regenerate 15 Life per second", svc.FormatStat("base_life_regeneration_rate_per_minute", 900));
        Assert.Equal("Base duration is 2.5 seconds", svc.FormatStat("skill_effect_duration_ms", 2500));

        IReadOnlyList<string> combined = svc.FormatStats([
            ("attack_minimum_added_fire_damage", 12),
            ("attack_maximum_added_fire_damage", 34),
            ("unmapped_cold_resistance_%", 18),
        ]);
        Assert.Equal(2, combined.Count);
        Assert.Equal("Adds 12 to 34 Fire Damage to Attacks", combined[0]);
        Assert.Equal("+18% to Unmapped Cold Resistance", combined[1]);

        IReadOnlyList<StatSearchResult> search = svc.SearchStats("maximum life", [
            new StatCatalogEntry(0, "base_maximum_life", "Life"),
            new StatCatalogEntry(1, "fire_damage_+%", "Fire"),
        ]);
        Assert.Single(search);
        Assert.Equal("base_maximum_life", search[0].StatId);
    }

    // =========================================================================
    // 2. Large-Scale 150+ File Multi-Asset Stress
    // =========================================================================

    [Fact]
    public void LargeScale160PlusFileWorkspace_ReferenceIndex_Packager_DatPatchExport_Preflight()
    {
        using var archive = CreateSyntheticStockArchive();
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);

        const string sharedToken = "STRESS_TOKEN_PHOENIX_99";

        // Modify BaseItemTypes.datc64 (modify row 1, append row 2) so DatPatchExportService emits a real patch.
        Dat64TableSchema baseItemSchema = Dat64SchemaRegistry.LoadDefault329().Tables["BaseItemTypes"];
        byte[] stockBaseItems = archive.ReadFile("data/baseitemtypes.datc64");
        byte[] modBaseItems = ModifyAndAppendBaseItemTypes(baseItemSchema, stockBaseItems, row1NewName: $"Phoenix Blade {sharedToken}", appendId: "Metadata/Items/Weapons/PhoenixSword", appendName: "Phoenix Relic", appendDropLevel: 72);
        ws.WriteAtomic("data/baseitemtypes.datc64", modBaseItems);

        // Copy PassiveSkills.datc64 & Stats.datc64 + PSG into workspace as overrides.
        ws.WriteAtomic("data/stats.datc64", archive.ReadFile("data/stats.datc64"));
        ws.WriteAtomic("data/passiveskills.datc64", archive.ReadFile("data/passiveskills.datc64"));
        ws.WriteAtomic("metadata/passiveskillgraph.psg", archive.ReadFile("metadata/passiveskillgraph.psg"));
        ws.WriteAtomic("metadata/atlaspassiveskillgraph.psg", BuildPsgBytes([10u, 20u]));

        // Generate 160+ realistic multi-asset files:
        // 40 .ot (including circular extends), 40 .ao, 20 .pet/.mat/.fxgraph/.env, 20 .tdt/.dgr/.tgr/.arm/.tsi, 20 .ui, 20 .txt/.json
        for (int i = 0; i < 40; i++)
        {
            string nextOt = $"metadata/stress/ot/obj_{(i + 1) % 40:D3}";
            string otBody = $"version 2\nextends \"{nextOt}\"\nStress\n{{\n\tid = \"ot_{i:D3}\"\n\ttoken = \"{(i % 4 == 0 ? sharedToken : "none")}\"\n}}\n";
            ws.WriteAtomic($"metadata/stress/ot/obj_{i:D3}.ot", Encoding.UTF8.GetBytes(otBody));

            string aoBody = $"version 2\nAnimated\n{{\n\tmesh = \"art/models/m_{i:D3}.smd\"\n\tref = \"{(i % 5 == 0 ? sharedToken : "std")}\"\n}}\n";
            ws.WriteAtomic($"metadata/stress/ao/anim_{i:D3}.ao", Encoding.UTF8.GetBytes(aoBody));
        }

        for (int i = 0; i < 5; i++)
        {
            ws.WriteAtomic($"metadata/stress/pet/fx_{i:D2}.pet", Encoding.UTF8.GetBytes($"rate = {10 + i}\ntag = \"{sharedToken}\"\n"));
            ws.WriteAtomic($"art/stress/mat/m_{i:D2}.mat", Encoding.UTF8.GetBytes($"{{\"version\":1,\"defaultgraphinstance\":{{\"parent\":\"shaders/stress/g_{i:D2}.fxgraph\"}},\"tag\":\"{sharedToken}\"}}"));
            ws.WriteAtomic($"shaders/stress/g_{i:D2}.fxgraph", Encoding.UTF8.GetBytes(BuildValidFxGraphJson(sharedToken)));
            ws.WriteAtomic($"metadata/stress/env/e_{i:D2}.env", Encoding.UTF8.GetBytes($"{{\"name\":\"env_{i:D2}\",\"note\":\"{sharedToken}\"}}"));
        }

        for (int i = 0; i < 4; i++)
        {
            ws.WriteAtomic($"metadata/stress/terrain/tile_{i:D2}.tgt", AssetTextEncoding.EncodeUtf16LeCrlf($"version 3\nTileMesh \"Art/tile_{i:D2}_{sharedToken}.sm\"\n", includeBom: false));
            ws.WriteAtomic($"metadata/stress/terrain/room_{i:D2}.dgr", Encoding.UTF8.GetBytes(BuildValidDgrText($"room_{i:D2}_{sharedToken}")));
            ws.WriteAtomic($"metadata/stress/terrain/topo_{i:D2}.tgr", Encoding.UTF8.GetBytes(BuildValidDgrText($"topo_{i:D2}")));
            ws.WriteAtomic($"metadata/stress/terrain/layout_{i:D2}.arm", Encoding.UTF8.GetBytes(BuildValidArmText()));
            ws.WriteAtomic($"metadata/stress/terrain/set_{i:D2}.tsi", Encoding.UTF8.GetBytes($"version 1\nTileSet \"set_{i:D2}\"\n"));
        }

        for (int i = 0; i < 20; i++)
        {
            string uiText = $"begin Panel\n\tid = \"panel_{i:D2}\";\n\ttext = \"{(i % 2 == 0 ? sharedToken : "label")}\";\nend\n";
            ws.WriteAtomic($"metadata/stress/ui/panel_{i:D2}.ui", Encoding.UTF8.GetBytes(uiText));
        }

        for (int i = 0; i < 20; i++)
        {
            ws.WriteAtomic($"metadata/stress/stats/desc_{i:D2}.txt", Encoding.UTF8.GetBytes($"description\n\t1 stress_stat_{i:D2}\n\t1\n\t\t# \"+{i} {sharedToken}\"\n"));
        }

        // Plant internal history/snapshot/bak/tmp decoys that MUST be ignored by preflight & packager.
        Directory.CreateDirectory(Path.Combine(_workspaceDir, EditorWorkspace.HistoryDirectoryName, "decoy"));
        Directory.CreateDirectory(Path.Combine(_workspaceDir, EditorWorkspace.SnapshotsDirectoryName, "decoy"));
        File.WriteAllText(Path.Combine(_workspaceDir, EditorWorkspace.HistoryDirectoryName, "decoy", "secret.bin"), "DO_NOT_PACKAGE");
        File.WriteAllText(Path.Combine(_workspaceDir, EditorWorkspace.SnapshotsDirectoryName, "decoy", "manifest.json"), "{}");
        File.WriteAllText(Path.Combine(_workspaceDir, "metadata", "stress", "orphan.tmp.9999"), "TEMP_FILE");
        File.WriteAllText(Path.Combine(_workspaceDir, "metadata", "stress", "old.ot.bak"), "BAK_FILE");

        IReadOnlyList<WorkspaceFileEntry> allWorkspaceFiles = ws.ListFiles(limit: 5000, includeStock: false);
        Assert.True(allWorkspaceFiles.Count >= 160, $"Expected >= 160 workspace files, got {allWorkspaceFiles.Count}.");

        // 1. Stress AssetReferenceIndexService.FindUsages across all 160+ files
        AssetUsageReport tokenReport = assets.ReferenceIndex.FindUsages(sharedToken, includeStock: true, maxResults: 500);
        Assert.False(tokenReport.Cancelled);
        Assert.True(tokenReport.FilesScanned >= 150, $"Expected >= 150 files scanned, got {tokenReport.FilesScanned}.");
        Assert.Contains(tokenReport.Hits, h => h.VirtualPath.Equals("data/baseitemtypes.datc64", StringComparison.OrdinalIgnoreCase) && h.NavigationKind == UsageNavigationKind.DataTable);
        Assert.Contains(tokenReport.Hits, h => h.VirtualPath.EndsWith(".ot", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(tokenReport.Hits, h => h.VirtualPath.EndsWith(".ao", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(tokenReport.Hits, h => h.VirtualPath.EndsWith(".ui", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(tokenReport.Hits, h => h.VirtualPath.EndsWith(".mat", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(tokenReport.Hits, h => h.VirtualPath.EndsWith(".fxgraph", StringComparison.OrdinalIgnoreCase));

        // Foreign-key Stat usage lookup + PSG node ID lookup
        AssetUsageReport statReport = assets.ReferenceIndex.FindUsages("base_maximum_life", includeStock: true);
        Assert.Contains(statReport.Hits, h => h.VirtualPath.Equals("data/passiveskills.datc64", StringComparison.OrdinalIgnoreCase));

        AssetUsageReport psgReport = assets.ReferenceIndex.FindUsages("10", includeStock: true);
        Assert.Contains(psgReport.Hits, h => h.NavigationKind == UsageNavigationKind.GraphNode);

        // Renamed/deleted target disappears on re-scan
        ws.DeleteAtomic("metadata/stress/ot/obj_000.ot");
        AssetUsageReport afterDelete = assets.ReferenceIndex.FindUsages("ot_000", includeStock: false);
        Assert.Empty(afterDelete.Hits);

        // Missing reference returns 0 hits cleanly
        AssetUsageReport missingReport = assets.ReferenceIndex.FindUsages("NON_EXISTENT_SYMBOL_XYZ_404", includeStock: true);
        Assert.Empty(missingReport.Hits);

        // Truncation cap and cancellation token
        AssetUsageReport cappedReport = assets.ReferenceIndex.FindUsages(sharedToken, includeStock: false, maxResults: 5);
        Assert.True(cappedReport.Truncated);
        Assert.Equal(5, cappedReport.Hits.Count);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        AssetUsageReport cancelledReport = assets.ReferenceIndex.FindUsages(sharedToken, includeStock: false, cancellationToken: cts.Token);
        Assert.True(cancelledReport.Cancelled);

        // 2. Preflight across all 160+ files must pass cleanly
        PreflightReport preflight = assets.Preflight.ValidateWorkspace();
        Assert.True(preflight.Ok, string.Join("; ", preflight.Errors.Select(e => $"{e.VirtualPath}: {e.Message}")));
        Assert.True(preflight.FilesScanned >= 160);

        // 3. DatPatchExportService: export & round-trip parse
        DatPatchBundleExportResult patchBundle = assets.DatPatchExport.ExportAllModifiedTables("phoenix-stress");
        Assert.Equal(1, patchBundle.TableCount);
        Assert.Equal(1, patchBundle.TotalModifiedRows);
        Assert.Equal(1, patchBundle.TotalAppendedRows);
        DatPatchDocument reparsedPatch = DatPatchDocument.Parse(patchBundle.Json);
        Assert.Equal("phoenix-stress", reparsedPatch.ModId);
        Assert.True(reparsedPatch.Tables.ContainsKey("BaseItemTypes"));

        // 4. ModPackagerService: package folder + zip, verify zero leaked local paths or temp/history/bak files
        ModPackageResult pkg = assets.ModPackager.PackageMod(new ModPackageRequest(
            Id: "phoenix-stress",
            Name: "Phoenix Stress Pack",
            Version: "2.1.0",
            Author: "StressSuite",
            Description: "160+ asset stress mod.",
            MinClientVersion: "0.5.0",
            OutputDirectory: _outputDir,
            CreateZip: true,
            ConvertDatToPatchJson: true));

        Assert.True(pkg.Ok, pkg.Summary);
        Assert.False(pkg.BlockedByPreflight);
        Assert.Equal(1, pkg.DatPatchTableCount);
        Assert.True(pkg.PackagedAssetCount >= 155);
        Assert.NotNull(pkg.ZipFilePath);
        Assert.True(File.Exists(pkg.ZipFilePath!));

        // Verify zero leaked local paths in mod.json
        Assert.NotNull(pkg.ModJson);
        Assert.DoesNotContain(_rootDir, pkg.ModJson!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(":\\", pkg.ModJson!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(EditorWorkspace.HistoryDirectoryName, pkg.ModJson!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(EditorWorkspace.SnapshotsDirectoryName, pkg.ModJson!, StringComparison.OrdinalIgnoreCase);

        // Inspect every zip entry
        using (ZipArchive zip = ZipFile.OpenRead(pkg.ZipFilePath!))
        {
            var entryNames = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
            Assert.Contains(entryNames, n => n.EndsWith("/mod.json", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(entryNames, n => n.EndsWith("/client/patches/phoenix-stress.datpatch.json", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entryNames, n => n.Contains(EditorWorkspace.HistoryDirectoryName, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entryNames, n => n.Contains(EditorWorkspace.SnapshotsDirectoryName, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entryNames, n => n.EndsWith(".bak", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entryNames, n => n.Contains(".tmp.", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entryNames, n => n.Contains(":\\", StringComparison.OrdinalIgnoreCase));
        }

        // Introducing a corrupt .psg MUST block packaging via preflight
        ws.WriteAtomic("metadata/broken.psg", [0xDE, 0xAD, 0xBE, 0xEF]);
        ModPackageResult blocked = assets.ModPackager.PackageMod(new ModPackageRequest(
            Id: "phoenix-stress-blocked",
            Name: "Blocked",
            Version: "1.0.0",
            Author: "StressSuite",
            Description: "Should be blocked",
            MinClientVersion: "0.5.0",
            OutputDirectory: _outputDir));
        Assert.False(blocked.Ok);
        Assert.True(blocked.BlockedByPreflight);
        Assert.NotEmpty(blocked.PreflightErrors);
    }

    [Fact]
    public void ModConflictService_OverlappingEdits_UpstreamDrift_AndCleanMergeableDat()
    {
        Dat64TableSchema baseItemSchema = Dat64SchemaRegistry.LoadDefault329().Tables["BaseItemTypes"];
        byte[] stockBaseItems = BuildBaseItemTypesDat(baseItemSchema,
        [
            ("Metadata/Items/Weapons/Sword1", "Rusted Sword", 1),
            ("Metadata/Items/Weapons/Sword2", "Copper Sword", 5),
            ("Metadata/Items/Weapons/Sword3", "Sabre", 10),
        ]);

        using var archive = new InMemoryArchive
        {
            ["data/baseitemtypes.datc64"] = stockBaseItems,
            ["metadata/ui/hud.ui"] = Encoding.UTF8.GetBytes("begin Panel\n\tid = \"hud\";\nend\n"),
            ["metadata/obj/shared.ot"] = Encoding.UTF8.GetBytes("version 2\nBase\n{\n\tx = 1\n}\n"),
            ["metadata/obj/redundant.ot"] = Encoding.UTF8.GetBytes("version 2\nBase\n{\n\tsame = true\n}\n"),
        };

        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);

        string otherModDir = Path.Combine(_rootDir, "other-mod");
        Directory.CreateDirectory(Path.Combine(otherModDir, "client", "overlay", "data"));
        Directory.CreateDirectory(Path.Combine(otherModDir, "client", "overlay", "metadata", "ui"));
        Directory.CreateDirectory(Path.Combine(otherModDir, "client", "overlay", "metadata", "obj"));

        // 1. Disjoint DAT edits -> Clean ("Mergeable DAT")
        byte[] wsRow0Edit = ModifyBaseItemName(baseItemSchema, stockBaseItems, rowIndex: 0, newName: "Workspace Sword 1");
        byte[] otherRow1Edit = ModifyBaseItemName(baseItemSchema, stockBaseItems, rowIndex: 1, newName: "OtherMod Sword 2");
        ws.WriteAtomic("data/baseitemtypes.datc64", wsRow0Edit);
        File.WriteAllBytes(Path.Combine(otherModDir, "client", "overlay", "data", "baseitemtypes.datc64"), otherRow1Edit);

        // 2. Overlay collision on hud.ui (different bytes) -> Conflict
        ws.WriteAtomic("metadata/ui/hud.ui", Encoding.UTF8.GetBytes("begin Panel\n\tid = \"hud\";\n\twidth = 100;\nend\n"));
        File.WriteAllBytes(Path.Combine(otherModDir, "client", "overlay", "metadata", "ui", "hud.ui"), Encoding.UTF8.GetBytes("begin Panel\n\tid = \"hud\";\n\twidth = 200;\nend\n"));

        // 3. Identical overlap on shared.ot -> Clean
        byte[] identicalOt = Encoding.UTF8.GetBytes("version 2\nBase\n{\n\tx = 99\n}\n");
        ws.WriteAtomic("metadata/obj/shared.ot", identicalOt);
        File.WriteAllBytes(Path.Combine(otherModDir, "client", "overlay", "metadata", "obj", "shared.ot"), identicalOt);

        // 4. Redundant override identical to stock -> Drift
        ws.WriteAtomic("metadata/obj/redundant.ot", archive.ReadFile("metadata/obj/redundant.ot"));

        // 5. Stale .datpatch.json targeting out-of-bounds rowIndex 999 -> Drift
        string stalePatchJson = """
            {
              "schemaVersion": 1,
              "modId": "stale-test",
              "tables": {
                "BaseItemTypes": {
                  "modify": [
                    { "rowIndex": 999, "fields": { "Name": "Ghost" } }
                  ]
                }
              }
            }
            """;
        ws.WriteAtomic("client/patches/stale.datpatch.json", Encoding.UTF8.GetBytes(stalePatchJson));

        ModConflictReport report = assets.ModConflicts.Analyze(otherModDir);
        Assert.Contains(report.Items, i => i.VirtualPath == "data/baseitemtypes.datc64" && i.Severity == ModConflictSeverity.Clean && i.Category == "Mergeable DAT");
        Assert.Contains(report.Items, i => i.VirtualPath == "metadata/ui/hud.ui" && i.Severity == ModConflictSeverity.Conflict && i.Category == "Overlay Collision");
        Assert.Contains(report.Items, i => i.VirtualPath == "metadata/obj/shared.ot" && i.Severity == ModConflictSeverity.Clean && i.Category == "Identical Overlap");
        Assert.Contains(report.Items, i => i.VirtualPath == "metadata/obj/redundant.ot" && i.Severity == ModConflictSeverity.Drift && i.Category == "Redundant Override");
        Assert.Contains(report.Items, i => i.VirtualPath == "client/patches/stale.datpatch.json" && i.Severity == ModConflictSeverity.Drift && i.Category == "Stale Patch Target");

        // 6. Overlapping DAT edit on SAME row 0 -> Conflict with ConflictingRows populated
        byte[] otherRow0Edit = ModifyBaseItemName(baseItemSchema, stockBaseItems, rowIndex: 0, newName: "Conflicting Sword 1");
        File.WriteAllBytes(Path.Combine(otherModDir, "client", "overlay", "data", "baseitemtypes.datc64"), otherRow0Edit);

        ModConflictReport conflictReport = assets.ModConflicts.Analyze(otherModDir);
        ModConflictItem datConflict = Assert.Single(conflictReport.Items, i => i.VirtualPath == "data/baseitemtypes.datc64" && i.Severity == ModConflictSeverity.Conflict);
        Assert.Equal("DAT Row Conflict", datConflict.Category);
        Assert.Contains("id:Metadata/Items/Weapons/Sword1", datConflict.ConflictingRows);
    }

    [Fact]
    public void SemanticDiffEngine_TextAndBinaryDiff_CoversAllTransitions()
    {
        SemanticDiff noTextChange = SemanticDiffEngine.ComputeTextDiff("a.txt", "line1\nline2", "line1\nline2");
        Assert.Empty(noTextChange.Changes);

        SemanticDiff textDiff = SemanticDiffEngine.ComputeTextDiff("a.txt", "line1\r\nline2", "line1\nline2_mod\nline3");
        Assert.Equal(2, textDiff.Changes.Count);
        Assert.Equal("modified", textDiff.Changes[0].Kind);
        Assert.Equal("added", textDiff.Changes[1].Kind);

        SemanticDiff binSame = SemanticDiffEngine.ComputeBinaryDiff("b.bin", [1, 2, 3], [1, 2, 3]);
        Assert.Empty(binSame.Changes);

        SemanticDiff binMod = SemanticDiffEngine.ComputeBinaryDiff("b.bin", [1, 2], [1, 2, 3, 4]);
        Assert.Single(binMod.Changes);
        Assert.Equal("modified", binMod.Changes[0].Kind);

        SemanticDiff binAdd = SemanticDiffEngine.ComputeBinaryDiff("c.bin", null, [9]);
        Assert.Equal("added", binAdd.Changes[0].Kind);

        SemanticDiff binRem = SemanticDiffEngine.ComputeBinaryDiff("c.bin", [9], null);
        Assert.Equal("removed", binRem.Changes[0].Kind);
    }

    // =========================================================================
    // 3. Transactions, Snapshots, Revision History, Concurrency & Crash Recovery
    // =========================================================================

    [Fact]
    public void WorkspaceTransactionLog_MultiFileCommit_And_AtomicRollbackOnMidBatchFailure()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var session = new DocumentSession(ws);
        WorkspaceTransactionLog log = session.WorkspaceLog;

        byte[] origA = Encoding.UTF8.GetBytes("A_ORIGINAL");
        byte[] origB = Encoding.UTF8.GetBytes("B_ORIGINAL");
        ws.WriteAtomic("metadata/tx/a.txt", origA);
        ws.WriteAtomic("metadata/tx/b.txt", origB);

        // 1. Pre-write CodecRoundTripGate failure must abort BEFORE touching any file on disk.
        log.StageTextEdit("metadata/tx/a.txt", "A_SHOULD_NOT_WRITE");
        log.StageEdit("metadata/tx/bad.psg", [0x01, 0x02, 0x03]); // truncated binary .psg
        EditorException gateEx = Assert.Throws<EditorException>(() => log.CommitAll("bad batch"));
        Assert.Equal(EditorErrorCodes.ValidationFailed, gateEx.ErrorCode);
        Assert.Equal(origA, ws.ReadBytes("metadata/tx/a.txt", out _));
        Assert.False(ws.WorkspaceFileExists("metadata/tx/bad.psg"));
        log.DiscardAll();

        // 2. Mid-transaction disk write failure (exclusive lock on file B) must atomically roll back file A!
        log.StageTextEdit("metadata/tx/a.txt", "A_PARTIAL");
        log.StageTextEdit("metadata/tx/b.txt", "B_LOCKED");
        log.StageTextEdit("metadata/tx/c.txt", "C_NEW");

        string bFullPath = ws.ResolveWorkspaceFullPath("metadata/tx/b.txt");
        using (var lockStream = new FileStream(bFullPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => log.CommitAll("mid-tx fail"));
        }

        // Verify ZERO partial writes: A restored to exact original bytes, B untouched, C never created.
        Assert.Equal(origA, ws.ReadBytes("metadata/tx/a.txt", out _));
        Assert.Equal(origB, ws.ReadBytes("metadata/tx/b.txt", out _));
        Assert.False(ws.WorkspaceFileExists("metadata/tx/c.txt"));
        Assert.Equal(0, log.UndoCount);

        // 3. Once lock is released, CommitAll succeeds atomically, and Undo/Redo round-trips cleanly.
        WorkspaceCommitResult committed = log.CommitAll("atomic-3-files");
        Assert.Equal(3, committed.CommittedPaths.Count);
        Assert.Equal("A_PARTIAL", AssetTextEncoding.Decode(ws.ReadBytes("metadata/tx/a.txt", out _)));
        Assert.Equal("B_LOCKED", AssetTextEncoding.Decode(ws.ReadBytes("metadata/tx/b.txt", out _)));
        Assert.Equal("C_NEW", AssetTextEncoding.Decode(ws.ReadBytes("metadata/tx/c.txt", out _)));

        log.Undo();
        Assert.Equal(origA, ws.ReadBytes("metadata/tx/a.txt", out _));
        Assert.Equal(origB, ws.ReadBytes("metadata/tx/b.txt", out _));
        Assert.False(ws.WorkspaceFileExists("metadata/tx/c.txt"));

        log.Redo();
        Assert.Equal("A_PARTIAL", AssetTextEncoding.Decode(ws.ReadBytes("metadata/tx/a.txt", out _)));
        Assert.Equal("C_NEW", AssetTextEncoding.Decode(ws.ReadBytes("metadata/tx/c.txt", out _)));
    }

    [Fact]
    public void CrashAndCorruptionRecovery_History_Snapshots_Binaries_AndReadOnlyFiles()
    {
        using var archive = CreateSyntheticStockArchive();
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);

        // 1. RevisionHistoryService: pruning at MaxRevisionsPerPath + corrupted manifest.json recovery
        var smallHistory = new RevisionHistoryService(ws, maxRevisionsPerPath: 3);
        for (int i = 1; i <= 5; i++)
        {
            smallHistory.RecordSnapshot("metadata/rev/test.txt", Encoding.UTF8.GetBytes($"rev-{i}"), $"Save {i}");
        }

        IReadOnlyList<RevisionEntry> revs = smallHistory.ListRevisions("metadata/rev/test.txt");
        Assert.Equal(3, revs.Count);
        Assert.Equal("rev-5", Encoding.UTF8.GetString(smallHistory.ReadRevision("metadata/rev/test.txt", revs[0].Id)));

        // Corrupt manifest.json on disk -> service must recover without throwing and allow new snapshots.
        string manifestPath = Directory.EnumerateFiles(smallHistory.HistoryRoot, "manifest.json", SearchOption.AllDirectories).First();
        File.WriteAllText(manifestPath, "{ truncated-corrupt-json!!!");
        Assert.Empty(smallHistory.ListRevisions("metadata/rev/test.txt"));
        RevisionEntry recoveredRev = smallHistory.RecordSnapshot("metadata/rev/test.txt", Encoding.UTF8.GetBytes("recovered"), "Post-crash");
        Assert.Equal("recovered", Encoding.UTF8.GetString(smallHistory.ReadRevision("metadata/rev/test.txt", recoveredRev.Id)));

        // 2. WorkspaceSnapshotService: create, corrupt one snapshot manifest, restore healthy snapshot, reset to stock
        ws.WriteAtomic("metadata/ui/hud.ui", Encoding.UTF8.GetBytes("begin Panel\n\tid = \"v1\";\nend\n"));
        WorkspaceSnapshotInfo snap1 = assets.Snapshots.CreateSnapshot("Snap One", "First healthy snapshot");
        Assert.Equal(1, snap1.FileCount);

        // Plant a corrupted/truncated snapshot directory alongside healthy snapshot
        string corruptSnapDir = Path.Combine(assets.Snapshots.SnapshotsRoot, "corrupt-snap-001");
        Directory.CreateDirectory(corruptSnapDir);
        File.WriteAllText(Path.Combine(corruptSnapDir, "manifest.json"), "{ invalid-json");

        IReadOnlyList<WorkspaceSnapshotInfo> listedSnaps = assets.Snapshots.ListSnapshots();
        Assert.Contains(listedSnaps, s => s.Id == snap1.Id);

        // Mutate workspace and verify BuildChangesSummary + RestoreSnapshot (with auto-backup)
        ws.WriteAtomic("metadata/ui/hud.ui", Encoding.UTF8.GetBytes("begin Panel\n\tid = \"v2\";\nend\n"));
        ws.WriteAtomic("metadata/extra.txt", Encoding.UTF8.GetBytes("extra"));
        WorkspaceChangesReport changes = assets.Snapshots.BuildChangesSummary();
        Assert.True(changes.TotalModifiedFiles >= 2);

        SnapshotRestoreResult restored = assets.Snapshots.RestoreSnapshot(snap1.Id);
        Assert.NotNull(restored.PreRestoreSnapshotId);
        Assert.Equal(1, restored.FilesRestored);
        Assert.Equal(1, restored.FilesRemoved);
        Assert.False(ws.WorkspaceFileExists("metadata/extra.txt"));
        Assert.Contains("v1", Encoding.UTF8.GetString(ws.ReadBytes("metadata/ui/hud.ui", out _)));

        ResetAllToStockResult resetAll = assets.Snapshots.ResetAllToStock();
        Assert.True(resetAll.FilesReset >= 1);
        Assert.NotNull(resetAll.PreResetSnapshotId);
        Assert.False(ws.WorkspaceFileExists("metadata/ui/hud.ui"));

        // 3. Corrupted/truncated binary PSG & DAT64 caught by CodecRoundTripGate + Preflight + reverted by RevertBrokenOverrides
        ws.WriteAtomic("metadata/passiveskillgraph.psg", [0x03, 0x00, 0xFF]); // truncated PSG
        ws.WriteAtomic("data/baseitemtypes.datc64", [0x05, 0x00, 0x00, 0x00, 0x01, 0x02]); // truncated DAT64 without sentinel
        Assert.NotEmpty(CodecRoundTripGate.Verify("metadata/passiveskillgraph.psg", ws.ReadBytes("metadata/passiveskillgraph.psg", out _)));
        Assert.NotEmpty(CodecRoundTripGate.Verify("data/baseitemtypes.datc64", ws.ReadBytes("data/baseitemtypes.datc64", out _)));

        PreflightReport brokenReport = assets.Preflight.ValidateWorkspace();
        Assert.False(brokenReport.Ok);
        Assert.Contains("metadata/passiveskillgraph.psg", brokenReport.BrokenVirtualPaths);
        Assert.Contains("data/baseitemtypes.datc64", brokenReport.BrokenVirtualPaths);

        IReadOnlyList<string> reverted = assets.Preflight.RevertBrokenOverrides(brokenReport.BrokenVirtualPaths, assets.Revisions);
        Assert.Equal(2, reverted.Count);
        Assert.True(assets.Preflight.ValidateWorkspace().Ok);

        // 4. Read-only / locked file handling leaves zero stray .tmp.* files
        ws.WriteAtomic("metadata/locked/file.txt", Encoding.UTF8.GetBytes("initial"));
        string lockedFullPath = ws.ResolveWorkspaceFullPath("metadata/locked/file.txt");
        File.SetAttributes(lockedFullPath, FileAttributes.ReadOnly);
        try
        {
            Assert.ThrowsAny<UnauthorizedAccessException>(() =>
                ws.WriteAtomic("metadata/locked/file.txt", Encoding.UTF8.GetBytes("overwrite")));
            string[] strayTemps = Directory.GetFiles(Path.GetDirectoryName(lockedFullPath)!, "*.tmp.*");
            Assert.Empty(strayTemps);
        }
        finally
        {
            File.SetAttributes(lockedFullPath, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task EditorWorkspace_ConcurrentMultiThreadReadAccess_IsThreadSafeAndDeterministic()
    {
        using var archive = CreateSyntheticStockArchive();
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        var refIndex = new AssetReferenceIndexService(ws);

        var expected = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 40; i++)
        {
            string path = $"metadata/concurrent/item_{i:D2}.txt";
            byte[] payload = Encoding.UTF8.GetBytes($"CONCURRENT_PAYLOAD_{i:D2}_{new string('X', 256)}");
            ws.WriteAtomic(path, payload);
            expected[path] = payload;
        }

        Task[] workers = Enumerable.Range(0, 16).Select(workerId => Task.Run(() =>
        {
            for (int iter = 0; iter < 15; iter++)
            {
                string path = $"metadata/concurrent/item_{(workerId + iter) % 40:D2}.txt";
                Assert.True(ws.Exists(path));
                byte[] actual = ws.ReadBytes(path, out string source);
                Assert.Equal("workspace", source);
                Assert.Equal(expected[path], actual);

                Assert.True(ws.TryReadBytes("metadata/ui/hud.ui", out byte[] stockBytes, out string stockSource));
                Assert.Equal("stock", stockSource);
                Assert.NotEmpty(stockBytes);

                if (iter % 5 == 0)
                {
                    IReadOnlyList<WorkspaceFileEntry> list = ws.ListFiles(prefix: "metadata/concurrent", includeStock: false);
                    Assert.Equal(40, list.Count);
                    AssetUsageReport usage = refIndex.FindUsages($"CONCURRENT_PAYLOAD_{workerId:D2}", includeStock: false);
                    Assert.Single(usage.Hits);
                }
            }
        })).ToArray();

        await Task.WhenAll(workers);
    }

    [Theory]
    // Null bytes and ASCII control characters
    [InlineData("data/bad\0file.txt")]
    [InlineData("data/\x01ctrl.txt")]
    [InlineData("data/\x1Funit.txt")]
    [InlineData("data/new\nline.txt")]
    [InlineData("data/cr\rchar.txt")]
    [InlineData("data/tab\tchar.txt")]
    // Path traversal variants
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("../secret.txt")]
    [InlineData("..\\secret.txt")]
    [InlineData("a/b/../../../escape.txt")]
    [InlineData("a/./b.txt")]
    // Rooted, drive-qualified, and UNC paths
    [InlineData("/etc/passwd")]
    [InlineData("\\Windows\\win.ini")]
    [InlineData("\\\\server\\share\\file.txt")]
    [InlineData("//server/share/file.txt")]
    [InlineData("C:\\Windows\\System32\\cmd.exe")]
    [InlineData("C:relative_drive.txt")]
    // Windows reserved device names (bare, with extensions, nested, mixed case)
    [InlineData("CON")]
    [InlineData("PRN")]
    [InlineData("AUX")]
    [InlineData("NUL")]
    [InlineData("COM1")]
    [InlineData("COM9")]
    [InlineData("LPT1")]
    [InlineData("LPT9")]
    [InlineData("con.txt")]
    [InlineData("data/Nul.datc64")]
    [InlineData("metadata/Prn.tar.gz")]
    [InlineData("metadata/aux.psg")]
    [InlineData("metadata/com4.ao")]
    [InlineData("metadata/lpt7.ot")]
    // Internal metadata directories
    [InlineData(".git/config")]
    [InlineData(".le-editor/state.json")]
    [InlineData(".le-editor-history/foo.bin")]
    [InlineData(".le-editor-snapshots/snap/manifest.json")]
    [InlineData("metadata/file.ot.bak")]
    [InlineData("metadata/file.tmp.1234")]
    // Trailing dots & spaces (rejected on Windows)
    [InlineData("metadata/trailingdot.")]
    [InlineData("metadata/trailingspace ")]
    [InlineData("metadata/dir./file.txt")]
    [InlineData("metadata/dir /file.txt")]
    public void InputSanitizer_And_EditorWorkspace_FuzzMatrix_RejectsDangerousPaths(string fuzzPath)
    {
        if (!OperatingSystem.IsWindows() && (fuzzPath.EndsWith('.') || fuzzPath.EndsWith(' ') || fuzzPath.Contains("./") || fuzzPath.Contains(" /")))
        {
            return;
        }

        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        EditorException ex = Assert.Throws<EditorException>(() => ws.NormalizeVirtualPath(fuzzPath));
        Assert.Equal(EditorErrorCodes.PathOutsideWorkspace, ex.ErrorCode);
    }

    [Fact]
    public void InputSanitizer_UnicodeNormalization_ControlChars_And_NumericGuards()
    {
        // NFC vs NFD Unicode text values are allowed (no control chars), while NUL / C0 controls are rejected.
        string nfc = "caf\u00E9";
        string nfd = "cafe\u0301";
        Assert.False(InputSanitizer.ContainsUnexpectedControlChars(nfc));
        Assert.False(InputSanitizer.ContainsUnexpectedControlChars(nfd));
        Assert.Equal(nfc, InputSanitizer.EnsureRequiredId($"  {nfc}  ", "name"));
        Assert.Equal(nfd, InputSanitizer.EnsureRequiredId(nfd, "name"));

        // Allowed whitespace controls (\r, \n, \t) vs rejected controls (\0, \x07, \x0B, \x1B)
        Assert.False(InputSanitizer.ContainsUnexpectedControlChars("line1\r\n\tline2"));
        Assert.True(InputSanitizer.ContainsUnexpectedControlChars("bad\0null"));
        Assert.True(InputSanitizer.ContainsUnexpectedControlChars("bad\u0007bell"));
        Assert.True(InputSanitizer.ContainsUnexpectedControlChars("bad\u001Besc"));

        Assert.Throws<EditorException>(() => InputSanitizer.EnsureRequiredId("   ", "id"));
        Assert.Throws<EditorException>(() => InputSanitizer.EnsureValidTextValue("x\0y", "text"));
        Assert.Throws<EditorException>(() => InputSanitizer.EnsureFinite(double.NaN, "x"));
        Assert.Throws<EditorException>(() => InputSanitizer.EnsureFinite(double.PositiveInfinity, "x"));
        Assert.Throws<EditorException>(() => InputSanitizer.EnsureFinite(float.NegativeInfinity, "y"));

        // Reserved Windows device name edge cases
        Assert.True(InputSanitizer.IsReservedWindowsDeviceName("CON"));
        Assert.True(InputSanitizer.IsReservedWindowsDeviceName("nul.txt"));
        Assert.True(InputSanitizer.IsReservedWindowsDeviceName("COM1."));
        Assert.True(InputSanitizer.IsReservedWindowsDeviceName("LPT9 "));
        Assert.False(InputSanitizer.IsReservedWindowsDeviceName("CON1"));
        Assert.False(InputSanitizer.IsReservedWindowsDeviceName("COM0"));
        Assert.False(InputSanitizer.IsReservedWindowsDeviceName("console.txt"));
    }

    [Fact]
    public void ExternalToolRegistry_DetectionAndCliInjectionGuards()
    {
        string binDir = Path.Combine(_rootDir, "fake-bin");
        Directory.CreateDirectory(binDir);
        string ext = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        File.WriteAllBytes(Path.Combine(binDir, "blender" + ext), [0x4D, 0x5A]);
        File.WriteAllBytes(Path.Combine(binDir, "ffprobe" + ext), [0x4D, 0x5A]);

        var registry = new ExternalToolRegistry([binDir]);
        ExternalToolsReport report = registry.DetectAll();
        Assert.Equal(4, report.TotalCount);
        Assert.Equal(2, report.AvailableCount);
        Assert.True(registry.Detect("blender")!.Available);
        Assert.True(registry.Detect("ffprobe")!.Available);
        Assert.False(registry.Detect("ffmpeg")!.Available);
        Assert.Null(registry.Detect("unknown-tool"));

        IReadOnlyList<string> blenderArgs = ExternalToolRegistry.BuildBlenderGlbArgs("model.glb", background: true);
        Assert.Contains("--background", blenderArgs);
        IReadOnlyList<string> vgmArgs = ExternalToolRegistry.BuildVgmstreamDecodeArgs("sound.bank", "out.wav", subsongIndex: 3);
        Assert.Equal(["-s", "3", "-o", "out.wav", "sound.bank"], vgmArgs);
        IReadOnlyList<string> ffArgs = ExternalToolRegistry.BuildFfmpegTranscodeToOggArgs("in.wav", "out.ogg", quality: 99);
        Assert.Contains("10", ffArgs); // clamped to 10
        Assert.Contains("-protocol_whitelist", ffArgs);

        // Option injection, NUL/newline injection, and protocol URL injection guards
        Assert.Throws<ArgumentException>(() => ExternalToolRegistry.BuildBlenderGlbArgs("--evil.glb"));
        Assert.Throws<ArgumentException>(() => ExternalToolRegistry.BuildVgmstreamDecodeArgs("a\nb.bank", "out.wav"));
        Assert.Throws<ArgumentException>(() => ExternalToolRegistry.BuildFfprobeInspectArgs("http://evil.example/a.ogg"));
        Assert.Throws<ArgumentException>(() => ExternalToolRegistry.BuildFfmpegTranscodeToOggArgs("concat:a.wav|b.wav", "out.ogg"));
    }

    [Fact]
    public void ServerPassiveSyncService_RealClientDbSchema_AddRemoveRelinkAtlasAndNormal_AndRollback()
    {
        // If real 3.29.3d server client.db exists, verify read-only integrity check (never mutating server\).
        if (File.Exists(RealServerClientDbPath))
        {
            Assert.True(ServerPassiveSyncService.QuickCheckDatabase(RealServerClientDbPath, out string realMsg), realMsg);
        }

        string dbPath = Path.Combine(_rootDir, "client.db");
        CreateRealSchemaClientDb(dbPath);
        var sync = new ServerPassiveSyncService(dbPath, _workspaceDir);

        Assert.True(sync.IsConfigured);
        Assert.True(sync.CheckIntegrity(out _));

        // 1. Add custom normal node 65501 + relink 50459 <-> 65501
        var normalDoc = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 16, 16, 40],
            Roots: [50459u],
            Groups:
            [
                new PassiveSkillGraphGroup(0f, 0f, 0u, 0u, 0,
                [
                    new PassiveSkillGraphNode(50459u, 0u, 0u, [100u, 65501u]),
                    new PassiveSkillGraphNode(100u, 1u, 0u, []),
                ]),
                new PassiveSkillGraphGroup(500f, -200f, 0u, 0u, 0,
                [
                    new PassiveSkillGraphNode(65501u, 1u, 2u, [50459u]),
                ]),
            ]);

        var customNormal = new PassiveSkillEffectInfo(
            RowIndex: 10,
            PassiveSkillGraphId: 65501,
            Id: "custom_passive_65501",
            Name: "Stress Normal Keystone",
            Role: "Keystone",
            Stats: [new PassiveStatValue("base_maximum_life", 0, 150)],
            MaxStatSlots: 5);

        ServerPassiveGraphSyncResult normalSync = sync.SyncGraphToServerDb(
            "metadata/passiveskillgraph.psg",
            normalDoc,
            passiveLookup: id => id == 65501u ? customNormal : null);
        Assert.True(normalSync.Synced, normalSync.Message);
        Assert.Equal("normal", normalSync.GraphName);
        Assert.Equal(3, normalSync.NodesWritten);

        // 2. Add custom atlas node 65502 + relink 29045 <-> 65502
        var atlasDoc = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 16],
            Roots: [29045u],
            Groups:
            [
                new PassiveSkillGraphGroup(10f, 20f, 0u, 0u, 0,
                [
                    new PassiveSkillGraphNode(29045u, 0u, 0u, [29046u, 65502u]),
                    new PassiveSkillGraphNode(29046u, 1u, 1u, []),
                    new PassiveSkillGraphNode(65502u, 1u, 3u, [29045u]),
                ]),
            ]);

        var customAtlas = new PassiveSkillEffectInfo(
            RowIndex: 11,
            PassiveSkillGraphId: 65502,
            Id: "atlas_custom_passive_65502",
            Name: "Stress Atlas Node",
            Role: "Notable",
            Stats: [new PassiveStatValue("fire_damage_+%", 1, 30)],
            MaxStatSlots: 5);

        ServerPassiveGraphSyncResult atlasSync = sync.SyncGraphToServerDb(
            "metadata/atlaspassiveskillgraph.psg",
            atlasDoc,
            passiveLookup: id => id == 65502u ? customAtlas : null);
        Assert.True(atlasSync.Synced, atlasSync.Message);
        Assert.Equal("atlas", atlasSync.GraphName);
        Assert.Equal(3, atlasSync.NodesWritten);

        // 3. Edit an existing stock passive row (50459) via SyncPassiveSkillEffect
        ServerPassiveSyncResult effectSync = sync.SyncPassiveSkillEffect(new PassiveSkillEffectInfo(
            RowIndex: 0,
            PassiveSkillGraphId: 50459,
            Id: "root_node",
            Name: "Edited Root",
            Role: "Small",
            Stats: [new PassiveStatValue("base_maximum_life", 0, 999)],
            MaxStatSlots: 5));
        Assert.True(effectSync.Synced, effectSync.Message);
        Assert.Equal(1, effectSync.RowsUpdated);

        // Verify DataTableService SQLite schema & read-only query + dangerous SQL rejection on client.db
        string wsDbRelPath = "data/stress_client.db";
        string wsDbFullPath = Path.Combine(_workspaceDir, "data", "stress_client.db");
        Directory.CreateDirectory(Path.GetDirectoryName(wsDbFullPath)!);
        File.Copy(dbPath, wsDbFullPath, overwrite: true);

        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        SqliteSchemaResult schema = assets.Data.GetSqliteSchema(wsDbRelPath);
        Assert.Contains(schema.Tables, t => t.Name == "PassiveSkills");
        Assert.Contains(schema.Tables, t => t.Name == "passive_graphs");

        SqliteQueryResult q = assets.Data.QuerySqlite(wsDbRelPath, "SELECT PassiveSkillGraphId, Name FROM PassiveSkills WHERE PassiveSkillGraphId IN (50459, 65501, 65502) ORDER BY PassiveSkillGraphId;");
        Assert.Equal(3, q.Rows.Count);
        Assert.Throws<EditorException>(() => assets.Data.QuerySqlite(wsDbRelPath, "DROP TABLE PassiveSkills;"));

        // 4. Full rollback/reset of both graphs and PassiveSkills rows
        ServerPassiveResetResult graphReset = sync.RestoreStockGraphs();
        Assert.True(graphReset.Restored, graphReset.Message);
        ServerPassiveResetResult rowReset = sync.RestoreStockRows();
        Assert.True(rowReset.Restored, rowReset.Message);

        Assert.False(sync.HasBackups);
        Assert.True(sync.CheckIntegrity(out _));

        // Verify restored DB state: custom rows 65501/65502 deleted, root row 50459 restored to "Root"
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            conn.Open();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM PassiveSkills WHERE PassiveSkillGraphId IN (65501, 65502);";
            Assert.Equal(0L, (long)cmd.ExecuteScalar()!);

            cmd.CommandText = "SELECT Name FROM PassiveSkills WHERE PassiveSkillGraphId = 50459;";
            Assert.Equal("Root", (string)cmd.ExecuteScalar()!);

            cmd.CommandText = "SELECT COUNT(*) FROM passive_graph_nodes WHERE graph = 0;";
            Assert.Equal(2L, (long)cmd.ExecuteScalar()!);
        }

        // 5. Corrupted SQLite file is caught by QuickCheckDatabase
        string corruptDbPath = Path.Combine(_rootDir, "corrupt.db");
        File.WriteAllBytes(corruptDbPath, Encoding.UTF8.GetBytes("NOT_A_SQLITE_DATABASE_HEADER_AT_ALL"));
        Assert.False(ServerPassiveSyncService.QuickCheckDatabase(corruptDbPath, out _));
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static InMemoryArchive CreateSyntheticStockArchive()
    {
        Dat64SchemaRegistry reg = Dat64SchemaRegistry.LoadDefault329();
        byte[] statsDat = BuildStatsDat(reg.Tables["Stats"],
        [
            ("base_maximum_life", "Maximum Life"),
            ("fire_damage_+%", "Fire Damage"),
        ]);
        byte[] passiveSkillsDat = BuildPassiveSkillsDat(reg.Tables["PassiveSkills"],
        [
            (10, "node_10", "Small Life", [0UL], [20, 0, 0, 0, 0]),
            (20, "node_20", "Small Fire", [1UL], [10, 0, 0, 0, 0]),
        ]);
        byte[] baseItemsDat = BuildBaseItemTypesDat(reg.Tables["BaseItemTypes"],
        [
            ("Metadata/Items/Weapons/Sword1", "Rusted Sword", 1),
            ("Metadata/Items/Weapons/Sword2", "Copper Sword", 5),
        ]);

        return new InMemoryArchive
        {
            ["data/stats.datc64"] = statsDat,
            ["data/passiveskills.datc64"] = passiveSkillsDat,
            ["data/baseitemtypes.datc64"] = baseItemsDat,
            ["metadata/passiveskillgraph.psg"] = BuildPsgBytes([10u, 20u]),
            ["metadata/ui/hud.ui"] = Encoding.UTF8.GetBytes("begin Panel\n\tid = \"root_panel\";\n\twidth = 320;\nend\n"),
            ["art/materials/hero.mat"] = Encoding.UTF8.GetBytes("{\"version\":1,\"defaultgraphinstance\":{\"parent\":\"shaders/hero.fxgraph\"},\"albedo\":\"art/textures/hero.dds\"}\n"),
            ["shaders/hero.fxgraph"] = Encoding.UTF8.GetBytes(BuildValidFxGraphJson("hero")),
            ["metadata/environmentsettings/default.env"] = Encoding.UTF8.GetBytes("{\"name\":\"default\",\"lighting\":{\"exposure\":1.0}}\n"),
            ["metadata/particles/fireball.pet"] = Encoding.UTF8.GetBytes("emitter fireball\nrate = 10\n"),
            ["metadata/statdescriptions/stat_descriptions.txt"] = Encoding.UTF8.GetBytes("description\n\t1 base_maximum_life\n\t1\n\t\t# \"{0:+d} to maximum Life\"\n"),
        };
    }

    private static string BuildValidFxGraphJson(string tag) => $$"""
        {
          "version": 1,
          "shader_group": ["default", "{{tag}}"],
          "nodes": [
            { "type": "Input", "index": 0, "stage": "pixel", "ui_position": [10, 20], "parameters": [] },
            { "type": "Output", "index": 1, "stage": "pixel", "ui_position": [260, 20], "parameters": [] }
          ],
          "links": [
            { "src": { "type": "Input", "index": 0, "variable": "out" }, "dst": { "type": "Output", "index": 1, "variable": "in" } }
          ]
        }
        """;

    private static string BuildValidDgrText(string tag) => $"""
        version 18
        Size 2 2
        Resolution 23 23
        MasterFile "Metadata/Terrain/master.tsi"
        Nodes 2
        Edges 1
        0 0 0 "{tag}"
        1 1 0 "end"
        0 1 0 0
        """;

    private static string BuildValidArmText() => """
        version 28
        "Metadata/Terrain/master.tsi"
        1
        "base_tile"
        2 2
        n n
        n s
        """;

    private static byte[] BuildStatsDat(Dat64TableSchema schema, (string Id, string Text)[] rows)
    {
        schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol);
        schema.TryResolveColumn("Text", out Dat64ColumnSchema? textCol);

        byte[] emptyVar = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(emptyVar, Dat64Table.Sentinel);
        var patcher = new Dat64TablePatcher(new Dat64Table(0, schema.RowStride, [], emptyVar));

        foreach ((string id, string text) in rows)
        {
            byte[] row = new byte[schema.RowStride];
            patcher.SetStringFresh(row, idCol!.Offset, id);
            if (textCol is not null)
            {
                patcher.SetStringFresh(row, textCol.Offset, text);
            }

            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] BuildPassiveSkillsDat(
        Dat64TableSchema schema,
        (ushort GraphId, string Id, string Name, ulong[] StatRows, int[] StatVals)[] rows)
    {
        schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol);
        schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol);
        schema.TryResolveColumn("PassiveSkillGraphId", out Dat64ColumnSchema? gidCol);
        schema.TryResolveColumn("Stats", out Dat64ColumnSchema? statsCol);
        string[] valCols = ["Stat1Value", "Stat2Value", "Stat3Value", "Stat4Value", "Stat5Value"];

        byte[] emptyVar = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(emptyVar, Dat64Table.Sentinel);
        var patcher = new Dat64TablePatcher(new Dat64Table(0, schema.RowStride, [], emptyVar));

        foreach (var item in rows)
        {
            byte[] row = new byte[schema.RowStride];
            patcher.SetStringFresh(row, idCol!.Offset, item.Id);
            patcher.SetStringFresh(row, nameCol!.Offset, item.Name);
            Dat64TablePatcher.WriteUInt16(row, gidCol!.Offset, item.GraphId);
            patcher.SetForeignRowArray(row, statsCol!.Offset, item.StatRows);
            for (int i = 0; i < valCols.Length && i < item.StatVals.Length; i++)
            {
                if (schema.TryResolveColumn(valCols[i], out Dat64ColumnSchema? vc) && vc is not null)
                {
                    Dat64TablePatcher.WriteInt32(row, vc.Offset, item.StatVals[i]);
                }
            }

            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] BuildBaseItemTypesDat(Dat64TableSchema schema, (string Id, string Name, int DropLevel)[] rows)
    {
        schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol);
        schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol);
        schema.TryResolveColumn("DropLevel", out Dat64ColumnSchema? dropCol);

        byte[] emptyVar = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(emptyVar, Dat64Table.Sentinel);
        var patcher = new Dat64TablePatcher(new Dat64Table(0, schema.RowStride, [], emptyVar));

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

    private static byte[] ModifyBaseItemName(Dat64TableSchema schema, byte[] stockBytes, int rowIndex, string newName)
    {
        schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol);
        var patcher = new Dat64TablePatcher(Dat64Table.Parse(stockBytes, utf32Strings: false));
        byte[] row = patcher.CloneRow(rowIndex);
        patcher.SetStringFresh(row, nameCol!.Offset, newName);
        patcher.UpdateRow(rowIndex, row);
        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] ModifyAndAppendBaseItemTypes(
        Dat64TableSchema schema,
        byte[] stockBytes,
        string row1NewName,
        string appendId,
        string appendName,
        int appendDropLevel)
    {
        schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol);
        schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol);
        schema.TryResolveColumn("DropLevel", out Dat64ColumnSchema? dropCol);

        var patcher = new Dat64TablePatcher(Dat64Table.Parse(stockBytes, utf32Strings: false));
        byte[] row1 = patcher.CloneRow(1);
        patcher.SetStringFresh(row1, nameCol!.Offset, row1NewName);
        patcher.UpdateRow(1, row1);

        byte[] newRow = patcher.CloneRow(0);
        patcher.SetStringFresh(newRow, idCol!.Offset, appendId);
        patcher.SetStringFresh(newRow, nameCol.Offset, appendName);
        Dat64TablePatcher.WriteInt32(newRow, dropCol!.Offset, appendDropLevel);
        patcher.AppendRow(newRow);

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
            Roots: nodeIds.Length > 0 ? [nodeIds[0]] : [],
            Groups: [new PassiveSkillGraphGroup(120f, -80f, 0u, 0u, 0, nodes)]);
        return PassiveSkillGraphCodec.Instance.Write(doc);
    }

    private static byte[] BuildDdsHeaderBytes(uint width, uint height, uint mips, uint dxgiFormat, uint arraySize)
    {
        byte[] buf = new byte[148];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), AssetPreviewMetadataService.DdsMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), height);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), width);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), mips);
        Encoding.ASCII.GetBytes("DX10").CopyTo(buf, 84);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(128, 4), dxgiFormat);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(140, 4), arraySize);
        return buf;
    }

    private static byte[] BuildPngHeaderBytes(uint width, uint height, byte bitDepth, byte colorType)
    {
        byte[] buf = new byte[32];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        sig.CopyTo(buf, 0);
        Encoding.ASCII.GetBytes("IHDR").CopyTo(buf, 12);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(16, 4), width);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(20, 4), height);
        buf[24] = bitDepth;
        buf[25] = colorType;
        return buf;
    }

    private static void CreateRealSchemaClientDb(string dbPath)
    {
        var csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE "Stats" (
                "_row" INTEGER PRIMARY KEY,
                "Id" TEXT
            );
            INSERT INTO "Stats" VALUES (0, 'base_maximum_life'), (1, 'fire_damage_+%');

            CREATE TABLE "PassiveSkills" (
                "_row" INTEGER PRIMARY KEY,
                "Id" TEXT,
                "Name" TEXT,
                "PassiveSkillGraphId" INTEGER,
                "Stats" TEXT,
                "Stat1Value" INTEGER,
                "Stat2Value" INTEGER,
                "Stat3Value" INTEGER,
                "Stat4Value" INTEGER,
                "Stat5Value" INTEGER,
                "IsKeystone" INTEGER,
                "IsNotable" INTEGER,
                "IsJewelSocket" INTEGER,
                "IsJustIcon" INTEGER,
                "IsAtlasSkill" INTEGER
            );
            INSERT INTO "PassiveSkills" VALUES
                (0, 'root_node', 'Root', 50459, '[0]', 10, 0, 0, 0, 0, 0, 0, 0, 0, 0),
                (1, 'small_100', 'Small 100', 100, '[0]', 5, 0, 0, 0, 0, 0, 0, 0, 0, 0),
                (2, 'atlas_root', 'Atlas Root', 29045, '[1]', 5, 0, 0, 0, 0, 0, 0, 0, 0, 1),
                (3, 'atlas_29046', 'Atlas 29046', 29046, '[1]', 5, 0, 0, 0, 0, 0, 0, 0, 0, 1);

            CREATE TABLE "passive_graphs" (
                "_row" INTEGER PRIMARY KEY,
                "graph" TEXT,
                "source" TEXT,
                "sha256" TEXT,
                "roots" JSON,
                "orbits" JSON
            );
            INSERT INTO "passive_graphs" VALUES
                (0, 'normal', 'Metadata/PassiveSkillGraph.psg', 'STOCK_NORMAL_SHA', '[50459]', '[1,6,16,16,40]'),
                (1, 'atlas', 'Metadata/AtlasPassiveSkillGraph.psg', 'STOCK_ATLAS_SHA', '[29045]', '[1,6,16]');

            CREATE TABLE "passive_graph_nodes" (
                "_row" INTEGER PRIMARY KEY,
                "graph" INTEGER,
                "ord" INTEGER,
                "id" INTEGER,
                "adjacent" JSON
            );
            INSERT INTO "passive_graph_nodes" VALUES
                (0, 0, 0, 50459, '[100]'),
                (1, 0, 1, 100, '[50459]'),
                (2, 1, 0, 29045, '[29046]'),
                (3, 1, 1, 29046, '[29045]');

            CREATE TABLE "passive_graph_groups" (
                "_row" INTEGER PRIMARY KEY,
                "graph" INTEGER,
                "ord" INTEGER,
                "x" REAL,
                "y" REAL
            );
            INSERT INTO "passive_graph_groups" VALUES
                (0, 0, 0, 0.0, 0.0),
                (1, 1, 0, 10.0, 20.0);

            CREATE TABLE "passive_graph_group_nodes" (
                "_row" INTEGER PRIMARY KEY,
                "grp" INTEGER,
                "ord" INTEGER,
                "id" INTEGER,
                "orbit" INTEGER,
                "orbitIndex" INTEGER
            );
            INSERT INTO "passive_graph_group_nodes" VALUES
                (0, 0, 0, 50459, 0, 0),
                (1, 0, 1, 100, 1, 0),
                (2, 1, 0, 29045, 0, 0),
                (3, 1, 1, 29046, 1, 1);
            """;
        cmd.ExecuteNonQuery();
    }

    private sealed class InMemoryArchive : IGameArchiveReader
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);

        public byte[] this[string path]
        {
            set => _files[path.Replace('\\', '/')] = value;
        }

        public int FileCount => _files.Count;

        public bool FileExists(string virtualPath)
            => _files.ContainsKey(virtualPath.Replace('\\', '/'));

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

        public void Dispose()
        {
        }
    }
}
